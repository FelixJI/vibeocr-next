"""Verify runtime job retirement over the listening Supervisor app."""

from __future__ import annotations

import asyncio
import json
import threading
import time
from concurrent.futures import ThreadPoolExecutor
from functools import partial
from queue import Queue
from typing import TYPE_CHECKING

import httpx
import pytest
import uvicorn
from PIL import Image
from vibeocr.runtime.host.app import create_app
from vibeocr.runtime.host.bootstrap import bind_loopback_socket
from vibeocr.runtime.host.composition import build_supervisor
from vibeocr.runtime.jobs import staging
from vibeocr.runtime.jobs.module import SupervisorOptions
from vibeocr.runtime.recognition.composite_executor import CompositeExecutor
from vibeocr.runtime.recognition.result_assets import ResultAssetSink
from vibeocr.runtime_contracts import CancelMode, JobKind, ResidencyStatus

if TYPE_CHECKING:
    from collections.abc import Callable, Iterable, Iterator
    from pathlib import Path
    from socket import socket

    from vibeocr.runtime.jobs.module import SupervisorModule
    from vibeocr.runtime.jobs.registry import JobRecord
    from vibeocr.runtime.jobs.staging import StagedInput
    from vibeocr.runtime_contracts import SettingsSnapshot

RETENTION_SECONDS = 10.0
SWEEP_SECONDS = 0.02


async def test_retention_deadlines_stay_fixed_and_coalesce_overdue_passes(
    pdf_module: SupervisorModule, supervisor_token: str, monkeypatch: pytest.MonkeyPatch
) -> None:
    loop = asyncio.get_running_loop()
    now = [1000.0]
    monkeypatch.setattr(loop, "time", lambda: now[0])
    deadlines: Queue[float] = Queue()
    passes: Queue[float] = Queue()
    timeout_at = asyncio.timeout_at

    def observe_deadline(deadline: float):
        deadlines.put(deadline)
        return timeout_at(deadline)

    first, second = threading.Event(), threading.Event()
    gates = iter((first, second))

    def sweep() -> None:
        gate = next(gates, None)
        passes.put(now[0])
        if gate is not None:
            assert gate.wait(5)

    monkeypatch.setattr(asyncio, "timeout_at", observe_deadline)
    monkeypatch.setattr(pdf_module, "purge_expired_jobs", sweep)
    pdf_module.options.retention_sweep_interval_seconds = 30
    app = create_app(pdf_module, supervisor_token)
    async with app.router.lifespan_context(app):
        try:
            assert await asyncio.to_thread(deadlines.get, True, 5) == 1030
            now[0] = 1030
            assert await asyncio.to_thread(passes.get, True, 5) == 1030
            now[0] = 1031
            first.set()
            assert await asyncio.to_thread(deadlines.get, True, 5) == 1060
            now[0] = 1060
            assert await asyncio.to_thread(passes.get, True, 5) == 1060
            now[0] = 1121
            second.set()
            assert await asyncio.to_thread(deadlines.get, True, 5) == 1090
            assert await asyncio.to_thread(passes.get, True, 5) == 1121
            assert await asyncio.to_thread(deadlines.get, True, 5) == 1150
            assert passes.empty()
        finally:
            first.set()
            second.set()


class SyntheticExecutor:
    def __init__(self) -> None:
        self.running = threading.Event()
        self.finish = threading.Event()

    def cancel_mode_for(self, _record: JobRecord) -> CancelMode:
        return CancelMode.COOPERATIVE

    def configure_settings(self, _snapshot: SettingsSnapshot) -> ResidencyStatus:
        return self.residency_status()

    def residency_status(self) -> ResidencyStatus:
        return ResidencyStatus()

    def execute(self, record: JobRecord, staged: Iterable[StagedInput]) -> None:
        for item in staged:
            data = item.path.read_bytes()
            if data == b"hold":
                self.running.set()
                assert self.finish.wait(5)
                break
            if data == b"retry" and record.source_job_id is None:
                record.commit_item_failure(
                    item.item_id, error_code="INTERNAL_ERROR", error="synthetic failure"
                )
                continue
            asset = ResultAssetSink(item.path.parent / "results", item.item_id).save(
                Image.new("RGB", (2, 2), "blue")
            )
            reference = {**asset, "job_id": record.job_id, "item_id": item.item_id}
            record.commit_item_success(
                item.item_id,
                payload_type="ocr",
                payload={"raw_text": data.decode(), "reference_image": reference},
            )
        record.finish_recognition()


@pytest.fixture
def supervisor(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> Iterator[tuple[SupervisorModule, httpx.Client, list[float], SyntheticExecutor]]:
    monkeypatch.setenv("VIBEOCR_PRODUCT_RUNTIME", "1")
    monkeypatch.setenv("VIBEOCR_RUNTIME_STATE_ROOT", str(tmp_path))
    # The synthetic host has no product ONNX installation or GPU.
    monkeypatch.setattr(
        "vibeocr.runtime.recognition.directml_devices.hardware_adapters", lambda: []
    )
    executor = SyntheticExecutor()
    options = SupervisorOptions(
        instance_id="sup-0000000000",
        retention_seconds=RETENTION_SECONDS,
        retention_sweep_interval_seconds=SWEEP_SECONDS,
    )
    module, handle = build_supervisor(
        instance_id=options.instance_id,
        options=options,
        executor=CompositeExecutor([(executor, frozenset({JobKind.RECOGNITION}))]),
    )
    now = [0.0]
    module.retention.clock = lambda: now[0]
    ready = threading.Event()

    class ReadyServer(uvicorn.Server):
        async def startup(self, sockets: list[socket] | None = None) -> None:
            asyncio.get_running_loop().set_default_executor(
                ThreadPoolExecutor(max_workers=1)
            )
            await super().startup(sockets=sockets)
            if self.started:
                ready.set()

    with bind_loopback_socket() as sock:
        server = ReadyServer(
            uvicorn.Config(create_app(module, handle.token), http="h11", ws="none")
        )
        worker = threading.Thread(
            target=server.run, kwargs={"sockets": [sock]}, daemon=True
        )
        worker.start()
        try:
            assert ready.wait(5)
            with httpx.Client(
                base_url=f"http://127.0.0.1:{sock.getsockname()[1]}",
                headers={"Authorization": f"Bearer {handle.token}"},
                trust_env=False,
            ) as client:
                yield module, client, now, executor
        finally:
            executor.finish.set()
            server.should_exit = True
            worker.join(timeout=5)
            assert not worker.is_alive()
            module.shutdown_now()
            assert not module.stager.root.exists()


def _submit(client: httpx.Client, *contents: bytes) -> str:
    files = {
        f"file{index}": (f"synthetic{index}.png", content, "image/png")
        for index, content in enumerate(contents)
    }
    manifest = {
        "schema_version": 2,
        "request_id": "a" * 32,
        "kind": "recognition",
        "priority": "interactive",
        "pipeline": {"pipeline_id": "OCR", "options_version": 1, "options": {}},
        "items": [
            {
                "client_item_key": name,
                "ordinal": index,
                "display_name": filename,
                "source": {"type": "upload.v1", "attachment": name},
            }
            for index, (name, (filename, _, _)) in enumerate(files.items())
        ],
    }
    response = client.post(
        "/v2/jobs", data={"manifest": json.dumps(manifest)}, files=files
    )
    return response.raise_for_status().json()["job_id"]


def _command(client: httpx.Client, kind: str, job_id: str) -> httpx.Response:
    return client.post(
        "/v2/jobs/command", json={"command_id": kind, "kind": kind, "job_id": job_id}
    )


def _observe(client: httpx.Client, job_id: str) -> httpx.Response:
    return client.get(f"/v2/jobs/{job_id}/observe")


def _await(check: Callable[[], bool]) -> None:
    deadline = time.monotonic() + 5
    while not check():
        assert time.monotonic() < deadline, "Supervisor condition did not settle"
        time.sleep(SWEEP_SECONDS)


def _asset_path(client: httpx.Client, job_id: str) -> str:
    _await(
        lambda: (
            _observe(client, job_id).json()["snapshot"]["state"]
            == "completed_with_errors"
        )
    )
    update = _observe(client, job_id).raise_for_status().json()
    reference = update["outcomes"][0]["payload"]["reference_image"]
    return (
        f"/v2/jobs/{job_id}/items/{reference['item_id']}/assets/{reference['asset_id']}"
    )


def _assert_not_found(response: httpx.Response) -> None:
    assert response.status_code == 404
    assert response.json()["code"] == "JOB_NOT_FOUND"


def test_running_host_retires_inputs_assets_and_retention_in_repeated_cycles(
    supervisor,
) -> None:
    module, client, now, _executor = supervisor
    for _ in range(3):
        source_id = _submit(client, b"completed", b"retry")
        asset_path = _asset_path(client, source_id)
        now[0] += RETENTION_SECONDS - 1
        assert client.get(asset_path).raise_for_status().content.startswith(b"\x89PNG")
        assert _observe(client, source_id).json()["snapshot"]["summary"]["failed"] == 1
        retry_id = (
            _command(client, "retry", source_id)
            .raise_for_status()
            .json()["job_ref"]["job_id"]
        )
        _await(
            lambda: (
                _observe(client, retry_id).json()["snapshot"]["state"] == "completed"
            )
        )
        now[0] += 1
        _await(lambda: _observe(client, source_id).status_code == 404)
        _assert_not_found(client.get(asset_path))
        _assert_not_found(_command(client, "retry", source_id))
        assert (
            _observe(client, retry_id).json()["outcomes"][0]["payload"]["raw_text"]
            == "retry"
        )
        assert list(module.stager.root.iterdir()) == [module.stager.job_dir(retry_id)]
        now[0] += RETENTION_SECONDS
        _await(lambda: not module.retention._terminal_at)
        assert not module.registry.all_job_ids()
        assert not list(module.stager.root.iterdir())
        assert not module.stager._staged_by_job
        assert not module.retention._retiring


@pytest.mark.parametrize("operation", ["observe", "asset", "retry"])
def test_request_that_owns_job_finishes_before_expiry(
    supervisor, monkeypatch: pytest.MonkeyPatch, operation: str
) -> None:
    module, client, now, _executor = supervisor
    job_id = _submit(client, b"completed", b"retry")
    asset_path = _asset_path(client, job_id)
    other_id = _submit(client, b"other")
    _await(
        lambda: _observe(client, other_id).json()["snapshot"]["state"] == "completed"
    )
    other_dir = module.stager.job_dir(other_id)
    assert other_dir is not None
    entered, finish = threading.Event(), threading.Event()

    def gate(func, predicate):
        def blocked(*args, **kwargs):
            if predicate(*args, **kwargs):
                entered.set()
                assert finish.wait(5)
            return func(*args, **kwargs)

        return blocked

    if operation == "observe":
        record = module.registry.get(job_id)
        monkeypatch.setattr(
            type(record),
            "observe",
            gate(type(record).observe, lambda current, *_args: current is record),
        )
        request = partial(_observe, client, job_id)
    elif operation == "asset":
        job_dir = module.stager.job_dir(job_id)
        assert job_dir is not None
        target = next((job_dir / "results").iterdir())
        monkeypatch.setattr(
            type(target),
            "read_bytes",
            gate(type(target).read_bytes, lambda p: p == target),
        )
        request = partial(client.get, asset_path)
    else:
        source_dir = module.stager.job_dir(job_id)
        assert source_dir is not None
        monkeypatch.setattr(
            staging.shutil,
            "copy2",
            gate(
                staging.shutil.copy2,
                lambda source, _target: source.parent == source_dir,
            ),
        )
        request = partial(_command, client, "retry", job_id)

    with ThreadPoolExecutor(max_workers=1) as pool:
        pending = pool.submit(request)
        try:
            assert entered.wait(5)
            now[0] += RETENTION_SECONDS
            # The only HTTP worker is blocked. The maintenance worker still
            # has to retire the unrelated job, including its staging index.
            _await(lambda: other_id not in module.registry.all_job_ids())
            assert not other_dir.exists()
            assert module.stager.job_dir(other_id) is None
            assert job_id in module.registry.all_job_ids()
        finally:
            finish.set()
        result = pending.result(timeout=5).raise_for_status()
    _assert_not_found(_observe(client, other_id))
    _await(lambda: _observe(client, job_id).status_code == 404)
    if operation == "observe":
        assert result.json()["snapshot"]["state"] == "completed_with_errors"
    elif operation == "asset":
        assert result.content.startswith(b"\x89PNG")
    else:
        retry_id = result.json()["job_ref"]["job_id"]
        _await(
            lambda: (
                _observe(client, retry_id).json()["snapshot"]["state"] == "completed"
            )
        )
        assert (
            _observe(client, retry_id).json()["outcomes"][0]["payload"]["raw_text"]
            == "retry"
        )


def test_failed_delete_is_hidden_and_retried_while_cancellation_is_unsettled(
    supervisor, monkeypatch: pytest.MonkeyPatch, caplog: pytest.LogCaptureFixture
) -> None:
    module, client, now, executor = supervisor
    job_id = _submit(client, b"completed", b"retry")
    asset_path = _asset_path(client, job_id)
    blocked_id = _submit(client, b"hold")
    assert executor.running.wait(5)
    _command(client, "cancel", blocked_id).raise_for_status()
    job_dir = module.stager.job_dir(job_id)
    blocked_dir = module.stager.job_dir(blocked_id)
    assert job_dir is not None and blocked_dir is not None
    asset_file = next((job_dir / "results").iterdir())
    allow_delete = threading.Event()
    rmtree = staging._safe_rmtree

    def fail_after_unlink(path: Path) -> None:
        if path == job_dir and not allow_delete.is_set():
            asset_file.unlink(missing_ok=True)
            raise PermissionError("synthetic sharing violation")
        rmtree(path)

    monkeypatch.setattr(staging, "_safe_rmtree", fail_after_unlink)
    response = _command(client, "forget", job_id)
    assert response.status_code == 500 and response.json()["code"] == "INTERNAL_ERROR"
    assert "cleanup will retry" in caplog.text and job_id in caplog.text
    assert job_dir.exists() and not asset_file.exists()
    assert module.stager.job_dir(job_id) == job_dir
    assert job_id in module.registry.all_job_ids()
    assert module.retention.due() == [job_id]
    _assert_not_found(_observe(client, job_id))
    _assert_not_found(client.get(asset_path))
    _assert_not_found(_command(client, "retry", job_id))
    allow_delete.set()
    _await(lambda: not module.retention.is_retiring(job_id))
    assert job_id not in module.registry.all_job_ids()
    assert not job_dir.exists()
    _assert_not_found(_command(client, "forget", job_id))

    now[0] += RETENTION_SECONDS
    assert (
        _observe(client, blocked_id).json()["snapshot"]["state"] == "cancel_requested"
    )
    assert (
        _command(client, "forget", blocked_id).json()["code"] == "JOB_NOT_CANCELLABLE"
    )
    assert _command(client, "retry", blocked_id).json()["code"] == "VALIDATION_ERROR"
    assert blocked_dir.exists() and blocked_id not in module.retention.due()
    executor.finish.set()
    _await(
        lambda: _observe(client, blocked_id).json()["snapshot"]["state"] == "cancelled"
    )
    assert blocked_dir.exists()
    now[0] += RETENTION_SECONDS
    _await(lambda: _observe(client, blocked_id).status_code == 404)
    assert not blocked_dir.exists()
