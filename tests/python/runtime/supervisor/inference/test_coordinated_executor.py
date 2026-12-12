"""Production execution wiring: scheduling, microbatching and recovery."""

from __future__ import annotations

import threading
import time
from typing import TYPE_CHECKING, Any

from vibeocr.runtime.jobs.budgets import (
    AdapterCapability,
    BudgetPlanner,
)
from vibeocr.runtime.jobs.registry import JobRegistry
from vibeocr.runtime.jobs.scheduler import DeviceScheduler
from vibeocr.runtime.jobs.staging import StagedInput
from vibeocr.runtime.recognition.paddle_executor import AdapterExecutor
from vibeocr.runtime_contracts import (
    ItemState,
    JobItem,
    JobKind,
    JobPriority,
    JobState,
)

if TYPE_CHECKING:
    from pathlib import Path


def _record(
    registry: JobRegistry,
    job_id: str,
    names: list[str],
    *,
    priority: JobPriority = JobPriority.INTERACTIVE,
) -> Any:
    record = registry.create(
        job_id=job_id,
        kind=JobKind.RECOGNITION,
        priority=priority,
        items=[
            JobItem(
                item_id=f"{job_id}-{index}",
                display_name=name,
                state=ItemState.QUEUED,
                ordinal=index,
            )
            for index, name in enumerate(names)
        ],
        progress_total=len(names),
    )
    record.transition(JobState.QUEUED)
    return record


def _staged(record: Any, root: Path) -> list[StagedInput]:
    staged: list[StagedInput] = []
    for item in record.items:
        path = root / f"{item.item_id}.bin"
        path.write_bytes(item.display_name.encode())
        staged.append(
            StagedInput(
                item_id=item.item_id,
                display_name=item.display_name,
                path=path,
                size_bytes=path.stat().st_size,
            )
        )
    return staged


class _BatchAdapter:
    def __init__(self, *, max_batch: int = 8) -> None:
        self.max_batch = max_batch
        self.calls: list[list[str]] = []

    def capabilities(self, options=None):
        del options
        return AdapterCapability(
            name="test", real_batch=True, max_compute_batch=self.max_batch
        )

    def recognize_many(self, items, *, options=None):
        del options
        self.calls.append([item.item_id for item in items])
        return [{"raw_text": item.display_name} for item in items]

    def residency_status(self):
        from vibeocr.runtime_contracts import ResidencyStatus

        return ResidencyStatus()

    def release_idle(self, pipeline=None):
        del pipeline
        return self.residency_status()


def test_vl_cpu_leaves_mineru_slot_free_but_vulkan_shares_it(tmp_path: Path) -> None:
    scheduler = DeviceScheduler(devices=["gpu:0", "cpu"])
    occupied = []

    class InspectingAdapter(_BatchAdapter):
        def recognize_many(self, items, *, options=None):
            from vibeocr.runtime.recognition.vl_adapter import vl_device

            assert not scheduler.busy_devices
            with vl_device(device, lambda: False):
                occupied.append(scheduler.busy_devices)
                return super().recognize_many(items, options=options)

    executor = AdapterExecutor(adapter_factory=InspectingAdapter, scheduler=scheduler)
    registry = JobRegistry("test")
    for device in ("cpu", "vulkan"):
        record = _record(registry, device, ["region.png"])
        record.paddle_snapshot = {
            "pipeline_id": "PaddleOCR-VL-Region",
            "device": device,
        }
        executor.execute(record, _staged(record, tmp_path))
        assert record.state is JobState.COMPLETED
        assert not scheduler.busy_devices
    assert occupied == [["cpu"], ["gpu:0"]]


def test_last_vl_cancel_after_inference_retires_only_its_own_server(monkeypatch):
    import io
    from unittest.mock import Mock

    from PIL import Image
    from vibeocr.runtime.jobs.budgets import InputItem
    from vibeocr.runtime.recognition.ocr_engine_router import OcrEngineRoutingAdapter
    from vibeocr.runtime.recognition.paddle_onnx import request_snapshot
    from vibeocr.runtime.recognition.vl_adapter import freeze_region
    from vibeocr.runtime_contracts import (
        CancelMode,
        PipelineSelection,
        SettingsSnapshot,
    )

    monkeypatch.setenv("VIBEOCR_PRODUCT_RUNTIME", "1")
    router = OcrEngineRoutingAdapter(fallback_factory=Mock(), resolver=Mock())
    router.resolver.registry.engines.return_value = ()
    executor = AdapterExecutor(adapter_factory=lambda: router)
    server = Mock(running=False)
    server.start.side_effect = lambda *_: setattr(server, "running", True)
    server.stop.side_effect = lambda: setattr(server, "running", False)
    server.recognize.return_value = "合成文字"
    monkeypatch.setattr(router.vl, "_server", server)
    monkeypatch.setattr(router.vl, "_worker", Mock())
    cfg = SettingsSnapshot(
        download_source_ids=("paddleocr-modelscope",), paddle_idle_seconds=0
    )
    snapshot = freeze_region({}, cfg)
    selection = PipelineSelection("PaddleOCR-VL-Region")
    image = io.BytesIO()
    Image.new("RGB", (60, 90)).save(image, "PNG")
    item = InputItem("item", len(image.getvalue()), 5400, data=image.getvalue())
    registry = JobRegistry("test")

    def infer(name):
        record = _record(registry, name, ["region.png"])
        record.pipeline = selection
        record.paddle_snapshot = snapshot
        record.begin_dispatch()
        release = executor.reserve(record)
        assert record.try_start()
        with executor._batch_device(record), request_snapshot(snapshot):
            router.recognize_many([item], options=selection)
        return record, release

    try:
        previous, release_previous = infer("previous")
        router.vl.configure_settings(cfg)
        current, release_current = infer("current")
        previous.request_cancel(CancelMode.COOPERATIVE)
        release_previous()
        previous.end_dispatch()
        release_current()
        router.vl._owner.check_idle()
        assert server.running
        current.request_cancel(CancelMode.COOPERATIVE)
        current.end_dispatch()
        assert current.state is JobState.CANCELLED
        router.vl._owner.check_idle()
        assert not server.running
    finally:
        executor.close()


def test_shared_scheduler_serializes_two_executor_threads(tmp_path: Path) -> None:
    scheduler = DeviceScheduler(devices=["gpu:0"])
    entered = threading.Event()
    allow_exit = threading.Event()
    lock = threading.Lock()
    active = 0
    max_active = 0

    class BlockingAdapter(_BatchAdapter):
        def recognize_many(self, items, *, options=None):
            nonlocal active, max_active
            with lock:
                active += 1
                max_active = max(max_active, active)
            entered.set()
            allow_exit.wait(timeout=2)
            try:
                return super().recognize_many(items, options=options)
            finally:
                with lock:
                    active -= 1

    adapter = BlockingAdapter(max_batch=1)
    executor = AdapterExecutor(
        adapter_factory=lambda: adapter,
        scheduler=scheduler,
    )
    registry = JobRegistry("test")
    first = _record(registry, "first", ["a"])
    second = _record(registry, "second", ["b"])
    threads = [
        threading.Thread(
            target=executor.execute, args=(first, _staged(first, tmp_path))
        ),
        threading.Thread(
            target=executor.execute, args=(second, _staged(second, tmp_path))
        ),
    ]
    threads[0].start()
    assert entered.wait(timeout=1)
    threads[1].start()
    time.sleep(0.05)
    assert max_active == 1
    allow_exit.set()
    for thread in threads:
        thread.join(timeout=2)
        assert not thread.is_alive()
    assert max_active == 1
    assert first.state is JobState.COMPLETED
    assert second.state is JobState.COMPLETED


def test_oom_shrinks_microbatch_and_preserves_all_items(tmp_path: Path) -> None:
    class OomAdapter(_BatchAdapter):
        def recognize_many(self, items, *, options=None):
            self.calls.append([item.item_id for item in items])
            if len(items) > 2:
                raise RuntimeError("CUDA out of memory")
            return [{"raw_text": item.display_name} for item in items]

    clears: list[None] = []
    adapter = OomAdapter(max_batch=8)
    executor = AdapterExecutor(
        adapter_factory=lambda: adapter,
        clear_cache=lambda: clears.append(None),
    )
    record = _record(JobRegistry("test"), "oom", ["a", "b", "c", "d"])

    executor.execute(record, _staged(record, tmp_path))

    assert [len(call) for call in adapter.calls] == [4, 2, 2]
    assert len(clears) == 1
    assert record.state is JobState.COMPLETED
    assert record.degraded is True
    assert all(item.state is ItemState.SUCCEEDED for item in record.items)


def test_bad_input_bisection_fails_only_corrupt_item(tmp_path: Path) -> None:
    class IsolatingAdapter(_BatchAdapter):
        def recognize_many(self, items, *, options=None):
            self.calls.append([item.item_id for item in items])
            if any(item.display_name == "bad" for item in items):
                raise ValueError("invalid image: corrupt")
            return [{"raw_text": item.display_name} for item in items]

    adapter = IsolatingAdapter(max_batch=8)
    executor = AdapterExecutor(adapter_factory=lambda: adapter)
    record = _record(JobRegistry("test"), "bad", ["a", "bad", "c", "d"])

    executor.execute(record, _staged(record, tmp_path))

    assert record.state is JobState.COMPLETED_WITH_ERRORS
    assert record.degraded is True
    assert [item.state for item in record.items] == [
        ItemState.SUCCEEDED,
        ItemState.FAILED,
        ItemState.SUCCEEDED,
        ItemState.SUCCEEDED,
    ]
    assert record.item_errors["bad-1"] == "BAD_INPUT"


def test_transient_retry_budget_is_local_to_each_compute_batch(
    tmp_path: Path,
) -> None:
    class TransientAdapter(_BatchAdapter):
        def __init__(self) -> None:
            super().__init__(max_batch=2)
            self.failures_left = 2

        def recognize_many(self, items, *, options=None):
            self.calls.append([item.item_id for item in items])
            if self.failures_left:
                self.failures_left -= 1
                raise RuntimeError("backend temporarily unavailable")
            return [{"raw_text": item.display_name} for item in items]

    delays: list[float] = []
    adapter = TransientAdapter()
    executor = AdapterExecutor(
        adapter_factory=lambda: adapter,
        sleeper=delays.append,
        budget_planner=BudgetPlanner(max_file_count=2),
    )
    record = _record(JobRegistry("test"), "transient", ["a", "b"])

    executor.execute(record, _staged(record, tmp_path))

    assert delays == [0.25, 0.5]
    assert record.state is JobState.COMPLETED
    assert record.degraded is True
