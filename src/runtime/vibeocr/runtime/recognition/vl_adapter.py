"""Own the single local VL server independently of Paddle ONNX and MinerU."""

from __future__ import annotations

import base64
import logging
import sys
import threading
import time
from collections.abc import Callable
from contextlib import contextmanager
from contextvars import ContextVar
from dataclasses import replace
from pathlib import Path

from vibeocr.runtime.environments.document_models import document_models
from vibeocr.runtime.environments.model_cache import (
    LocalModelsNotPrepared,
    report_model_progress,
)
from vibeocr.runtime.jobs.budgets import AdapterCapability, InputItem
from vibeocr.runtime.jobs.scheduler import DeviceScheduler
from vibeocr.runtime.recognition.models import ocr_result_to_payload
from vibeocr.runtime.recognition.paddle_onnx import (
    PaddleModelPreparationError,
    PaddleOnnxCancelled,
    PaddleOnnxError,
    UnsupportedPaddleSource,
    VLModelError,
    cancelled,
    current_snapshot,
    is_ort_environment,
    paddle_model_source,
    request_snapshot,
)
from vibeocr.runtime.recognition.pipeline_contracts import VL_MODES, OCRPipeline
from vibeocr.runtime.recognition.vl_region import (
    MAX_TOKENS,
    PIPELINE,
    PROMPTS,
    region_png,
    region_result,
)
from vibeocr.runtime.recognition.worker_idle import WorkerIdleOwner
from vibeocr.runtime_contracts import (
    JobPriority,
    RecognitionResourceKind,
    ResidencyEntry,
    ResidencyKind,
    ResidencyStatus,
    SettingsSnapshot,
)


class VulkanUnavailable(PaddleOnnxError):
    """The explicit region device is no longer available."""


class VulkanStartError(PaddleOnnxError):
    reason = "vl_vulkan_start_failed"


DOCUMENT = OCRPipeline.VL_DOCUMENT.value


def freeze_document(
    options: dict,
    settings: SettingsSnapshot,
    *,
    check_active: Callable[[], None] | None = None,
) -> dict:
    from vibeocr.runtime.recognition.paddle_onnx import freeze_layout

    # A desktop PDF selection may span several jobs. Keep the original
    # selection even when the next group is submitted after a settings change.
    if "vl_source" in options:
        source = options["vl_source"]
        settings = replace(
            settings, download_source_ids=() if source == "default" else (source,)
        )
    # A page determines its prompts from its blocks, never the saved region task.
    snap = freeze_region(
        {**options, "vl_task": "text"}, settings, check_active=check_active
    )
    del snap["task"]
    snap["pipeline_id"] = DOCUMENT
    snap["layout"] = freeze_layout(
        settings.download_source_ids,
        options.get("layout_device", settings.recognition_device),
    )
    if snap["layout"]["source"] != snap["source"]:
        raise PaddleModelPreparationError("VL 布局与识别来源不一致")
    snap["models"] = {
        a.local_name: a.revision for a in document_models("document", snap["source"])
    }
    return snap


def freeze_region(
    options: dict,
    settings: SettingsSnapshot,
    *,
    check_active: Callable[[], None] | None = None,
) -> dict:
    source = paddle_model_source(settings.download_source_ids)
    if source not in {"modelscope", "huggingface"}:
        raise UnsupportedPaddleSource("VL 仅支持 ModelScope 或 Hugging Face")
    task = options.get("vl_task", settings.extra.get("vl_task", "text"))
    device = options.get("vl_device", settings.extra.get("vl_device", "cpu"))
    if (
        not isinstance(task, str)
        or task not in PROMPTS
        or device not in ("cpu", "vulkan")
    ):
        raise PaddleOnnxError("VL 区域类型或设备无效")
    if not is_ort_environment():
        raise PaddleOnnxError("VL 需要随包本地运行时")
    if device == "vulkan":
        from vibeocr.runtime.recognition.vl_server import vulkan_available

        if not vulkan_available(check_active=check_active):
            raise VulkanUnavailable("VL 未检测到 Vulkan0，请切换为 CPU")
    (asset,) = document_models("region", source)
    return {
        "pipeline_id": PIPELINE,
        "source": source,
        "device": device,
        "task": task,
        "models": {asset.local_name: asset.revision},
        "local_only": options.get("local_models_only", False),
    }


_job: ContextVar[tuple[DeviceScheduler, str, JobPriority] | None] = ContextVar(
    "vl_job", default=None
)


@contextmanager
def vl_job(scheduler: DeviceScheduler, job_id: str, priority: JobPriority):
    """Defer the executor lease until the VL files and operation lock are ready."""
    token = _job.set((scheduler, job_id, priority))
    try:
        yield
    finally:
        _job.reset(token)


@contextmanager
def vl_device(
    device: str, is_cancelled: Callable[[], bool], *, accelerated_layout: bool = False
):
    job = _job.get()
    if job is None:
        yield
        return
    scheduler, job_id, priority = job
    lease = scheduler.acquire(
        job_id=job_id,
        device="gpu:0" if device == "vulkan" or accelerated_layout else "cpu",
        priority=priority,
        cancelled=is_cancelled,
    )
    if lease is None:
        raise PaddleOnnxCancelled("VL 已取消")
    try:
        yield
    finally:
        scheduler.release(lease)


class VLAdapter:
    def __init__(self) -> None:
        from vibeocr.runtime.recognition.paddle_process_adapter import (
            PaddleProcessAdapter,
        )
        from vibeocr.runtime.recognition.vl_server import VLServer

        self._server = VLServer()
        self._layout_dir: Path | None = None
        self._pipeline = PIPELINE
        self._last_consumer: str | None = None
        # Keep blocking hub I/O and the optional PaddleX imports out of the
        # supervisor. This worker is private to VL, never the user's OCR worker.
        self._worker = PaddleProcessAdapter(Path(sys.executable))
        self._key: tuple[str, str, str] | None = None
        self._owner = WorkerIdleOwner(
            "PaddleOCR-VL", self._stop, lock=threading.RLock()
        )

    def _stop(self) -> None:
        try:
            self._server.stop()
            self._key = None
            self._layout_dir = None
        finally:
            self._worker.release_idle()

    def reserve(self):
        return self._owner.reserve()

    def retire_cancelled(self, job_id: str) -> None:
        # Cancellation can win after inference returns but before result commit.
        # A later successful consumer owns the idle policy in that case.
        with self._owner.lock:
            if self._last_consumer == job_id:
                self._owner.retire_when_idle(True)

    def configure_settings(self, settings: SettingsSnapshot) -> None:
        self._owner.configure(settings.paddle_idle_seconds)

    def settings_guard(self):
        return self._owner.lock

    def close(self) -> None:
        try:
            self._owner.close()
        finally:
            self._worker.close()

    def release_idle(self) -> None:
        self._owner.stop("explicit_release")

    def residency_status(self) -> ResidencyStatus:
        worker = self._owner.snapshot()
        return ResidencyStatus(
            entries=(
                ResidencyEntry(
                    pipeline=self._pipeline,
                    recognition_mode=VL_MODES[self._pipeline],
                    resource_kind=RecognitionResourceKind.PROCESS,
                    resource_id="paddle-vl",
                    kind=ResidencyKind.IDLE
                    if self._owner.running and self._server.running
                    else ResidencyKind.EVICTED,
                    active_leases=worker["active_leases"],
                    remaining_ttl_seconds=worker["remaining_seconds"],
                    worker=worker,
                ),
            )
        )

    def capabilities(self, pipeline: str = PIPELINE) -> AdapterCapability:
        return AdapterCapability(name=pipeline, real_batch=False, max_compute_batch=1)

    def _cancelled(self) -> bool:
        return self._owner.closed or cancelled()

    def _check(self) -> None:
        if self._cancelled():
            raise InterruptedError("VL 已取消")

    @contextmanager
    def _ready(self, snapshot: dict):
        source, device = snapshot["source"], snapshot["device"]
        document = snapshot["pipeline_id"] == DOCUMENT
        assets = document_models("document" if document else "region", source)
        asset = assets[-1]
        if snapshot["models"] != {a.local_name: a.revision for a in assets}:
            raise PaddleModelPreparationError("VL 模型版本与任务快照不符")
        key = (source, device, asset.revision)
        model_dir = None
        needs_server = self._key != key or not self._server.running
        layout_dir = self._layout_dir
        needs_layout = document and (
            needs_server or layout_dir is None or not layout_dir.is_dir()
        )
        if needs_server or needs_layout:
            try:
                if needs_layout:
                    layout_dir = self._worker.prepare_vl_layout(snapshot)
                if needs_server:
                    model_dir = self._worker.prepare_vl(snapshot)
            finally:
                self._worker.release_idle()
        self._check()
        accelerated_layout = document and snapshot["layout"]["device"] == "directml"
        with vl_device(device, self._cancelled, accelerated_layout=accelerated_layout):
            self._check()
            if model_dir is not None:
                self._start(model_dir, device, key)
            if document:
                self._layout_dir = layout_dir
            self._pipeline = snapshot["pipeline_id"]
            yield

    def _start(self, model_dir: Path, device: str, key: tuple[str, str, str]) -> None:
        if self._key is not None:
            self._owner.stop("configuration_changed", force=True)
        self._owner.starting()
        try:
            self._server.start(model_dir, device, self._cancelled)
        except RuntimeError as exc:
            if device != "vulkan":
                raise
            self._owner.stop("failed", force=True)
            self._owner.record_error(exc, "failed")
            raise VulkanStartError(
                "VL 无法在 Vulkan 上启动，请检查显存和驱动或改用 CPU"
            ) from exc
        self._key = key
        self._owner.started()

    @contextmanager
    def _worker_cancellation(self, snapshot: dict):
        from vibeocr.runtime.recognition.paddle_onnx import cancellation_callback

        task_cancelled = cancellation_callback()
        with request_snapshot(
            snapshot, cancelled=lambda: self._owner.closed or task_cancelled()
        ):
            yield

    @contextmanager
    def _operation(self, pipeline: str = PIPELINE):
        owner = self._owner
        acquired = False
        try:
            while not acquired:
                self._check()
                acquired = owner.operation_lock.acquire(timeout=0.1)
            owner.working()
            self._check()
            snapshot = current_snapshot({"pipeline": pipeline})
            with self._worker_cancellation(snapshot), self._ready(snapshot):
                with owner.lock:
                    job = _job.get()
                    self._last_consumer = job[1] if job is not None else None
                    owner.retire_when_idle(False)
                yield snapshot
            self._check()
        except (InterruptedError, PaddleOnnxCancelled) as exc:
            if acquired:
                # Queued leases protect a shared model. Retire it when the last
                # lease leaves unless a later operation actually reuses it.
                owner.retire_when_idle(True)
                if not self._server.running:
                    owner.stop("cancelled", force=True)
            raise PaddleOnnxCancelled("VL 已取消") from exc
        except (PaddleOnnxError, LocalModelsNotPrepared):
            raise
        except Exception as exc:
            if acquired and not self._server.running:
                owner.stop("failed", force=True)
            owner.record_error(exc, "failed")
            raise PaddleOnnxError(f"VL 识别失败：{exc}") from exc
        finally:
            if acquired:
                owner.operation_lock.release()

    def preload(self, pipeline: str = PIPELINE) -> None:
        release = self.reserve()
        try:
            with self._operation(pipeline):
                pass
        except (VulkanStartError, VLModelError) as exc:
            from vibeocr.runtime.recognition.recognition_modes import (
                RecognitionModeError,
            )

            raise RecognitionModeError(
                "BACKEND_UNAVAILABLE",
                recognition_mode=VL_MODES[pipeline],
                reason_code=exc.reason,
                detail={"reason": exc.reason},
            ) from exc
        finally:
            release()

    def _document(self, item: InputItem, snapshot: dict) -> dict:
        if self._layout_dir is None:
            raise PaddleModelPreparationError("VL 布局模型未准备")
        from vibeocr.runtime.recognition.result_assets import rollback_item_assets

        with rollback_item_assets(item.asset_dir, item.item_id):
            started = time.monotonic()
            plan = self._worker.plan_document(item, self._layout_dir, snapshot)
            planned = time.monotonic()
            regions = [region for region in plan["regions"] if region.get("png")]
            size = 0
            for index, region in enumerate(regions, 1):
                self._check()
                report_model_progress("vl_region", f"{index}/{len(regions)}")
                png = base64.b64decode(region.pop("png"), validate=True)
                size += len(png)
                region["answer"] = self._server.recognize(
                    png, PROMPTS[region["task"]], MAX_TOKENS, self._cancelled
                )
            self._check()
            recognized = time.monotonic()
            result = self._worker.finish_document(plan)
            self._check()
            logging.getLogger(__name__).info(
                "VL document regions=%d png_bytes=%d plan_s=%.3f recognition_s=%.3f projection_s=%.3f",
                len(regions),
                size,
                planned - started,
                recognized - planned,
                time.monotonic() - recognized,
            )
            return result

    def recognize_many(
        self, items: list[InputItem], pipeline: str = PIPELINE
    ) -> list[dict]:
        if len(items) != 1:
            raise PaddleOnnxError("VL 每次推理只接受一张图片")
        with self._operation(pipeline) as snapshot:
            if pipeline == DOCUMENT:
                return [self._document(items[0], snapshot)]
            png, size = region_png(items[0].data)
            task = snapshot["task"]
            answer = self._server.recognize(
                png, PROMPTS[task], MAX_TOKENS, self._cancelled
            )
            self._check()
            if task == "table":
                answer = self._worker.vl_table_html(answer)
            return [ocr_result_to_payload(region_result(task, answer, size))]
