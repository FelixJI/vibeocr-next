"""Tests for SupervisorModule: submit/status/events/result/cancel/retry/lifecycle.

Uses a deterministic fake executor so we exercise the full observable
behaviour without any OCR/Paddle/MinerU dependency.
"""

from __future__ import annotations

import threading
import time
from dataclasses import replace
from typing import TYPE_CHECKING

import pytest
from vibeocr.runtime.environments.product_job_leases import ProductJobLeases
from vibeocr.runtime.environments.settings_store import (
    RuntimeSettingsStore,
    RuntimeSettingsStoreError,
)
from vibeocr.runtime.jobs.module import (
    ShutdownRequested,
    SupervisorModule,
    SupervisorOptions,
)
from vibeocr.runtime.recognition.paddle_executor import PaddleExecutor
from vibeocr.runtime_contracts import (
    TERMINAL_JOB_STATES,
    CancelMode,
    ContractError,
    ItemState,
    JobKind,
    JobPriority,
    JobState,
    ResidencyStatus,
    SettingsSnapshot,
)

if TYPE_CHECKING:
    from collections.abc import Iterable
    from pathlib import Path

    from vibeocr.runtime.jobs.registry import JobRecord
    from vibeocr.runtime.jobs.staging import StagedInput


class FakeExecutor:
    """Deterministic executor that succeeds every queued item.

    Honours cancel_mode_for and exposes residency/release stubs. A
    ``cancel_after`` callback (if set) is invoked when a cancel is requested
    so tests can simulate cooperative stop transitioning the job to
    cancelled.
    """

    def __init__(self) -> None:
        self.executed: list[str] = []
        self.cancel_calls: list[str] = []
        self.delay: float = 0.0
        self._lock = threading.Lock()

    def execute(self, record, staged: Iterable[StagedInput]) -> None:  # type: ignore[no-untyped-def]
        if self.delay:
            time.sleep(self.delay)
        with self._lock:
            self.executed.append(record.job_id)
        if record.state is JobState.QUEUED:
            record.transition(JobState.RUNNING)
            record.append_event("running")
        for item in list(record.items):
            if item.state is ItemState.QUEUED:
                record.transition_item(item.item_id, ItemState.RUNNING)
                record.set_item_result(item.item_id, {"text": f"ocr-{item.item_id}"})
                record.transition_item(item.item_id, ItemState.SUCCEEDED)
        terminal = JobState.COMPLETED
        # If a cancel was requested while running, follow the state machine:
        # running -> cancel_requested -> cancelled.
        if record.cancel_requested_at is not None:
            record.transition(JobState.CANCEL_REQUESTED)
            terminal = JobState.CANCELLED
        record.transition(terminal)
        record.append_event("done")

    def cancel_mode_for(self, record) -> CancelMode:  # type: ignore[no-untyped-def]
        with self._lock:
            self.cancel_calls.append(record.job_id)
        if record.state is JobState.QUEUED:
            return CancelMode.QUEUED_ONLY
        return CancelMode.COOPERATIVE

    def residency_status(self) -> ResidencyStatus:
        return ResidencyStatus(default_ttl_seconds=300)

    def release_idle(self, pipeline: str | None = None) -> ResidencyStatus:
        return ResidencyStatus(default_ttl_seconds=300)

    def preload(self, pipelines: tuple[str, ...]) -> ResidencyStatus:
        return ResidencyStatus(default_ttl_seconds=300)

    def configure_settings(self, snapshot: SettingsSnapshot) -> ResidencyStatus:
        return ResidencyStatus(
            default_ttl_seconds=snapshot.default_ttl_seconds,
            pipelines=snapshot.pipelines,
        )

    def close(self) -> None:
        return


@pytest.fixture()
def module(tmp_path: Path) -> SupervisorModule:
    opts = SupervisorOptions(instance_id="sup-test")
    return SupervisorModule(
        options=opts, stager_root=tmp_path / "staging", executor=FakeExecutor()
    )


def _wait_for_terminal(
    module: SupervisorModule, job_id: str, timeout: float = 2.0
) -> None:
    deadline = time.time() + timeout
    while time.time() < deadline:
        snap = module.status(job_id)
        if snap.state in {
            JobState.COMPLETED,
            JobState.COMPLETED_WITH_ERRORS,
            JobState.CANCELLED,
            JobState.FAILED,
        }:
            return
        time.sleep(0.005)
    raise AssertionError(f"job {job_id} did not reach terminal within {timeout}s")


# ---------------------------------------------------------------------------
# Submit / status / result
# ---------------------------------------------------------------------------


def test_submit_returns_accepted_then_completes(module: SupervisorModule) -> None:
    ref = module.submit(
        kind=JobKind.RECOGNITION,
        priority=JobPriority.INTERACTIVE,
        uploads=[("a.png", "image/png", b"x"), ("b.png", "image/png", b"y")],
    )
    assert ref.instance_id == "sup-test"
    _wait_for_terminal(module, ref.job_id)
    snap = module.status(ref.job_id)
    assert snap.state is JobState.COMPLETED
    assert snap.summary.succeeded == 2
    assert snap.summary.total == 2
    assert [it.display_name for it in snap.items] == ["a.png", "b.png"]


def test_product_job_holds_admission_until_terminal_and_rejects_stale_session(
    tmp_path: Path,
) -> None:
    store = RuntimeSettingsStore(tmp_path / "settings.json")
    store.load(SettingsSnapshot())
    refs = ProductJobLeases(tmp_path / "locks", store.require_current)
    maintenance = ProductJobLeases(tmp_path / "locks")
    started = threading.Event()
    finish = threading.Event()

    class HoldingExecutor(FakeExecutor):
        def execute(self, record, staged) -> None:  # type: ignore[no-untyped-def]
            started.set()
            assert finish.wait(5)
            super().execute(record, staged)

    executor = HoldingExecutor()
    managed = SupervisorModule(
        options=SupervisorOptions(instance_id="managed-sup"),
        stager_root=tmp_path / "staging",
        executor=executor,
        product_job_leases=refs,
    )
    job = managed.submit(
        kind=JobKind.RECOGNITION,
        priority=JobPriority.INTERACTIVE,
        uploads=[("page.png", "image/png", b"image")],
    )
    assert started.wait(2)
    try:
        with (
            pytest.raises(ValueError, match="识别任务仍在进行"),
            maintenance.device_change(),
        ):
            pytest.fail("in-flight job lost cross-process lease")
    finally:
        finish.set()
    _wait_for_terminal(managed, job.job_id)
    with maintenance.device_change():
        RuntimeSettingsStore(store.path).replace(
            SettingsSnapshot(recognition_device="cpu", revision=1)
        )
    with pytest.raises(RuntimeSettingsStoreError, match="另一进程"):
        managed.submit(
            kind=JobKind.RECOGNITION,
            priority=JobPriority.INTERACTIVE,
            uploads=[("next.png", "image/png", b"image")],
        )


def test_managed_admission_releases_lease_when_retry_clone_or_dispatch_fails(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    refs = ProductJobLeases(tmp_path / "locks")

    class FailingExecutor(FakeExecutor):
        def execute(self, record, staged) -> None:  # type: ignore[no-untyped-def]
            record.transition(JobState.RUNNING)
            for item in record.items:
                record.transition_item(item.item_id, ItemState.RUNNING)
                record.transition_item(item.item_id, ItemState.FAILED)
            record.transition(JobState.FAILED)

    managed = SupervisorModule(
        options=SupervisorOptions(instance_id="managed-sup"),
        stager_root=tmp_path / "staging",
        executor=FailingExecutor(),
        product_job_leases=refs,
    )
    source = managed.submit(
        kind=JobKind.RECOGNITION,
        priority=JobPriority.INTERACTIVE,
        uploads=[("page.png", "image/png", b"image")],
    )
    _wait_for_terminal(managed, source.job_id)

    def fail_clone(**_kwargs):  # type: ignore[no-untyped-def]
        raise OSError("synthetic clone failure")

    monkeypatch.setattr(managed.stager, "clone_for_retry", fail_clone)
    with pytest.raises(OSError, match="synthetic clone failure"):
        managed.retry(source.job_id)
    retry_id = next(
        item for item in managed.registry.all_job_ids() if item != source.job_id
    )
    assert managed.registry.get(retry_id).state is JobState.FAILED
    with ProductJobLeases(tmp_path / "locks").device_change():
        assert not refs._held

    def fail_dispatch(_record, _staged) -> None:  # type: ignore[no-untyped-def]
        raise OSError("synthetic dispatch failure")

    monkeypatch.setattr(managed, "_dispatch", fail_dispatch)
    with pytest.raises(OSError, match="synthetic dispatch failure"):
        managed.submit(
            kind=JobKind.RECOGNITION,
            priority=JobPriority.INTERACTIVE,
            uploads=[("next.png", "image/png", b"image")],
        )
    with ProductJobLeases(tmp_path / "locks").device_change():
        assert not refs._held
    assert all(
        managed.registry.get(job_id).state in TERMINAL_JOB_STATES
        for job_id in managed.registry.all_job_ids()
    )


@pytest.mark.parametrize("failure_stage", ["staging", "adapter", "after_success"])
def test_executor_failure_finishes_remaining_items_and_keeps_retry_inputs(
    tmp_path: Path, failure_stage: str
) -> None:
    def prepare():
        raise RuntimeError("adapter preparation failed")

    class FailingExecutor(PaddleExecutor):
        def reserve(self, record: JobRecord):
            if failure_stage == "adapter":
                return super().reserve(record)
            return lambda: None

        def execute(self, record: JobRecord, staged: Iterable[StagedInput]) -> None:
            entries = list(staged)
            if failure_stage == "staging":
                # The failure is in the read performed by the normal adapter executor.
                entries[0] = replace(entries[0], path=tmp_path / "missing.png")
                super().execute(record, entries)
                return
            record.commit_item_success(
                entries[0].item_id, payload_type="ocr", payload={"text": "persisted"}
            )
            record.transition_item(entries[1].item_id, ItemState.RUNNING)
            raise RuntimeError("executor failed after committing first item")

    class RetryExecutor(FakeExecutor):
        def execute(self, record: JobRecord, staged: Iterable[StagedInput]) -> None:
            for item in staged:
                record.commit_item_success(
                    item.item_id, payload_type="ocr", payload={"text": "retried"}
                )
            record.finish_recognition()

    module = SupervisorModule(
        options=SupervisorOptions(instance_id="executor-failure"),
        stager_root=tmp_path / "stage",
        executor=FailingExecutor(prepare),
    )
    ref = module.submit(
        kind=JobKind.RECOGNITION,
        priority=JobPriority.INTERACTIVE,
        uploads=[("one.png", "image/png", b"one"), ("two.png", "image/png", b"two")],
    )
    _wait_for_terminal(module, ref.job_id)
    observed = module.observe(ref.job_id)
    succeeded = int(failure_stage == "after_success")
    assert observed.snapshot.state is JobState.FAILED
    assert observed.snapshot.summary.succeeded == succeeded
    assert observed.snapshot.summary.failed == 2 - succeeded
    assert observed.snapshot.progress_current == observed.snapshot.progress_total == 2
    assert len(observed.outcomes) == 2
    for outcome in observed.outcomes[succeeded:]:
        assert outcome.state is ItemState.FAILED
        assert outcome.error_code == "INTERNAL_ERROR"
        assert outcome.error_detail and outcome.error_detail["message"]
    if succeeded:
        assert observed.outcomes[0].payload == {"text": "persisted"}
        assert module.result(ref.job_id)[0].payload == {"text": "persisted"}

    module._executor = RetryExecutor()
    retry = module.retry(ref.job_id)
    _wait_for_terminal(module, retry.job_id)
    assert tuple(item.source_item_id for item in retry.items) == tuple(
        item.item_id for item in ref.items[succeeded:]
    )
    assert module.status(retry.job_id).summary.succeeded == 2 - succeeded
    assert module.observe(ref.job_id) == observed


def test_result_preserves_input_order(module: SupervisorModule) -> None:
    ref = module.submit(
        kind=JobKind.RECOGNITION,
        priority=JobPriority.INTERACTIVE,
        uploads=[
            ("first.png", None, b"1"),
            ("second.png", None, b"2"),
            ("third.png", None, b"3"),
        ],
    )
    _wait_for_terminal(module, ref.job_id)
    results = module.result(ref.job_id)
    assert [r.display_name for r in results] == ["first.png", "second.png", "third.png"]
    assert results[0].payload["text"] == "ocr-it-0000"


def test_events_long_poll_reconnect_no_loss_no_dup(module: SupervisorModule) -> None:
    ref = module.submit(
        kind=JobKind.RECOGNITION,
        priority=JobPriority.INTERACTIVE,
        uploads=[("a.png", None, b"1")],
    )
    _wait_for_terminal(module, ref.job_id)
    first = module.events(ref.job_id, after_sequence=0)
    last_seq = first[-1].sequence
    # Simulate a reconnect: client asks for everything strictly after.
    second = module.events(ref.job_id, after_sequence=last_seq)
    assert second == []
    # And asking again from 0 returns the same set with no duplication.
    again = module.events(ref.job_id, after_sequence=0)
    seqs = [e.sequence for e in again]
    assert seqs == sorted(seqs)
    assert len(seqs) == len(set(seqs))


# ---------------------------------------------------------------------------
# Cancel / retry
# ---------------------------------------------------------------------------


def test_cancel_request_returns_mode_and_eventually_cancells(tmp_path: Path) -> None:
    class HangingExecutor(FakeExecutor):
        """Enters running, then blocks until released, then honours cancel."""

        def __init__(self) -> None:
            super().__init__()
            self._enter = threading.Event()
            self._proceed = threading.Event()

        def execute(self, record, staged):  # type: ignore[no-untyped-def]
            try:
                if record.state is JobState.QUEUED:
                    record.transition(JobState.RUNNING)
                    record.append_event("running")
                self._enter.set()
                # Block until released (by the test after request_cancel).
                self._proceed.wait(timeout=2.0)
                if record.cancel_requested_at is not None:
                    # State machine requires running -> cancel_requested -> cancelled.
                    if record.state is JobState.RUNNING:
                        record.transition(JobState.CANCEL_REQUESTED)
                    if record.state is JobState.CANCEL_REQUESTED:
                        record.transition(JobState.CANCELLED)
                else:
                    if record.state not in (
                        JobState.COMPLETED,
                        JobState.CANCELLED,
                        JobState.FAILED,
                    ):
                        record.transition(JobState.COMPLETED)
                record.append_event("done")
            except Exception as exc:  # pragma: no cover - debug aid
                record.append_event("executor_error", detail={"error": str(exc)})
                raise

    opts = SupervisorOptions(instance_id="sup-test")
    hanging = HangingExecutor()
    mod = SupervisorModule(
        options=opts, stager_root=tmp_path / "staging", executor=hanging
    )
    ref = mod.submit(
        kind=JobKind.RECOGNITION,
        priority=JobPriority.INTERACTIVE,
        uploads=[("a.png", None, b"1")],
    )
    # Wait until the job is running before cancelling.
    assert hanging._enter.wait(timeout=2.0)
    mode = mod.request_cancel(ref.job_id)
    assert mode is CancelMode.COOPERATIVE
    # Now release the executor to finish (cancel_requested_at is set).
    hanging._proceed.set()
    _wait_for_terminal(mod, ref.job_id)
    snap = mod.status(ref.job_id)
    assert snap.state is JobState.CANCELLED


def test_retry_creates_new_job_for_failed_items(tmp_path: Path) -> None:
    class FailingExecutor(FakeExecutor):
        def execute(self, record, staged):  # type: ignore[no-untyped-def]
            if record.state is JobState.QUEUED:
                record.transition(JobState.RUNNING)
                record.append_event("running")
            for item in list(record.items):
                if item.state is ItemState.QUEUED:
                    record.transition_item(item.item_id, ItemState.RUNNING)
                    record.record_item_error(item.item_id, "OOM")
                    record.transition_item(item.item_id, ItemState.FAILED, error="OOM")
            record.transition(JobState.COMPLETED_WITH_ERRORS)
            record.append_event("done")

    opts = SupervisorOptions(instance_id="sup-test")
    mod = SupervisorModule(
        options=opts, stager_root=tmp_path / "staging", executor=FailingExecutor()
    )
    ref = mod.submit(
        kind=JobKind.RECOGNITION,
        priority=JobPriority.INTERACTIVE,
        uploads=[("a.png", None, b"1")],
    )
    _wait_for_terminal(mod, ref.job_id)
    snap = mod.status(ref.job_id)
    assert snap.state is JobState.COMPLETED_WITH_ERRORS
    # Swap to a succeeding executor for the retry run.
    mod._executor = FakeExecutor()  # type: ignore[attr-defined]
    new_ref = mod.retry(ref.job_id)
    assert new_ref.job_id != ref.job_id
    _wait_for_terminal(mod, new_ref.job_id)
    new_snap = mod.status(new_ref.job_id)
    assert new_snap.state is JobState.COMPLETED
    assert new_snap.summary.succeeded == 1


def test_retry_cancelled_after_clone_releases_resources(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    class FailsSource(FakeExecutor):
        def execute(self, record: JobRecord, staged: Iterable[StagedInput]) -> None:
            if record.source_job_id is None:
                record.fail_execution("synthetic source failure")
            else:
                super().execute(record, staged)

    lease_root = tmp_path / "locks"
    mod = SupervisorModule(
        options=SupervisorOptions(instance_id="managed-sup"),
        stager_root=tmp_path / "staging",
        executor=FailsSource(),
        product_job_leases=ProductJobLeases(lease_root),
    )
    source = mod.submit(
        kind=JobKind.RECOGNITION,
        priority=JobPriority.INTERACTIVE,
        uploads=[("page.png", "image/png", b"image")],
    )
    _wait_for_terminal(mod, source.job_id)
    before = mod.observe(source.job_id)
    assert before.snapshot.state is JobState.FAILED

    cancelled = threading.Event()
    clone = mod.stager.clone_for_retry
    copied: list[StagedInput] = []

    def cancel_after_clone(
        *,
        source_job_id: str,
        retry_job_id: str,
        source_to_retry_item_ids: list[tuple[str, str]],
    ) -> list[StagedInput]:
        staged = clone(
            source_job_id=source_job_id,
            retry_job_id=retry_job_id,
            source_to_retry_item_ids=source_to_retry_item_ids,
        )
        assert staged[0].path.read_bytes() == b"image"
        copied.extend(staged)
        cancelled.set()
        return staged

    def unexpected_dispatch(_record: JobRecord, _staged: list[StagedInput]) -> None:
        pytest.fail("retry dispatched after its request was cancelled")

    with monkeypatch.context() as patch:
        patch.setattr(mod.stager, "clone_for_retry", cancel_after_clone)
        patch.setattr(mod, "_dispatch", unexpected_dispatch)
        with pytest.raises(ValueError, match="请求已取消"):
            mod.retry(source.job_id, cancelled=cancelled.is_set)

    [item] = copied
    retry_dir = item.path.parent
    assert not retry_dir.exists()
    assert mod.stager.job_dir(retry_dir.name) is None
    with ProductJobLeases(lease_root).device_change():
        assert mod.observe(source.job_id) == before

    retry = mod.retry(source.job_id)
    _wait_for_terminal(mod, retry.job_id)
    assert mod.status(retry.job_id).state is JobState.COMPLETED


def test_retry_rejects_non_terminal(tmp_path: Path) -> None:
    class BlockingExecutor(FakeExecutor):
        def __init__(self) -> None:
            super().__init__()
            self.entered = threading.Event()
            self.release = threading.Event()

        def execute(self, record, staged):  # type: ignore[no-untyped-def]
            if record.state is JobState.QUEUED:
                record.transition(JobState.RUNNING)
            self.entered.set()
            self.release.wait(timeout=2.0)
            if record.state is JobState.RUNNING:
                record.transition(JobState.COMPLETED)

    executor = BlockingExecutor()
    mod = SupervisorModule(
        options=SupervisorOptions(instance_id="sup-test"),
        stager_root=tmp_path / "staging",
        executor=executor,
    )
    ref = mod.submit(
        kind=JobKind.RECOGNITION,
        priority=JobPriority.INTERACTIVE,
        uploads=[("a.png", None, b"1")],
    )
    assert executor.entered.wait(timeout=2.0)
    try:
        with pytest.raises(ContractError):
            mod.retry(ref.job_id)
    finally:
        executor.release.set()


def test_delete_releases_terminal_job(module: SupervisorModule) -> None:
    ref = module.submit(
        kind=JobKind.RECOGNITION,
        priority=JobPriority.INTERACTIVE,
        uploads=[("a.png", None, b"1")],
    )
    _wait_for_terminal(module, ref.job_id)
    module.delete(ref.job_id)
    with pytest.raises(KeyError):
        module.status(ref.job_id)


def test_delete_rejects_non_terminal(tmp_path: Path) -> None:
    # Use an executor that never transitions the job, so it stays running.
    class StuckExecutor(FakeExecutor):
        def execute(self, record, staged):  # type: ignore[no-untyped-def]
            if record.state is JobState.QUEUED:
                record.transition(JobState.RUNNING)
            # deliberately do not finish

    opts = SupervisorOptions(instance_id="sup-test")
    mod = SupervisorModule(
        options=opts, stager_root=tmp_path / "staging", executor=StuckExecutor()
    )
    ref = mod.submit(
        kind=JobKind.RECOGNITION,
        priority=JobPriority.INTERACTIVE,
        uploads=[("a.png", None, b"1")],
    )
    # Wait until the job is running (non-terminal).
    deadline = time.time() + 2.0
    while time.time() < deadline:
        if mod.status(ref.job_id).state is JobState.RUNNING:
            break
        time.sleep(0.005)
    with pytest.raises(ShutdownRequested):
        mod.delete(ref.job_id)


# ---------------------------------------------------------------------------
# Drain / shutdown
# ---------------------------------------------------------------------------


def test_drain_rejects_new_jobs(module: SupervisorModule) -> None:
    module.begin_drain()
    assert module.draining is True
    with pytest.raises(ShutdownRequested):
        module.submit(
            kind=JobKind.RECOGNITION,
            priority=JobPriority.INTERACTIVE,
            uploads=[("a.png", None, b"1")],
        )


def test_shutdown_releases_all_staging(module: SupervisorModule) -> None:
    ref = module.submit(
        kind=JobKind.RECOGNITION,
        priority=JobPriority.INTERACTIVE,
        uploads=[("a.png", None, b"1")],
    )
    _wait_for_terminal(module, ref.job_id)
    module.shutdown_now()
    assert module.shutdown is True
    # staging root should be empty after release_all
    assert (
        not any(module.stager.root.iterdir()) if module.stager.root.exists() else True
    )


# ---------------------------------------------------------------------------
# Settings
# ---------------------------------------------------------------------------


def test_settings_roundtrip(module: SupervisorModule) -> None:
    snap = SettingsSnapshot(paddle_idle_seconds=600)
    out = module.update_settings(snap)
    assert out.paddle_idle_seconds == 600
    assert module.settings().paddle_idle_seconds == 600
