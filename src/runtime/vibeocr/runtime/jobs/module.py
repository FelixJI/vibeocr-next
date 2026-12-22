"""SupervisorModule: the in-process orchestrator.

The module owns the :class:`JobRegistry`, :class:`InputStager`,
:class:`RetentionPolicy` and a pluggable :class:`Executor`. It exposes the
observable behaviour the HTTP layer and tests interact with — submit,
status, events, result, cancel, retry, runtime, shutdown — without knowing
anything about Paddle/MinerU/PDF.

The executor seam is deliberately abstract so Phase 2 can complete a full
happy-path/partial/cancel/retry flow with a fake; Phase 4/5/6 plug real
adapters behind the same interface.
"""

from __future__ import annotations

import logging
import os
import re
import threading
from collections.abc import Callable
from contextlib import contextmanager, nullcontext
from dataclasses import dataclass, replace
from typing import TYPE_CHECKING, Any, Protocol

from vibeocr.runtime.environments.model_cache import model_progress
from vibeocr.runtime.environments.product_job_leases import ProductJobLeases
from vibeocr.runtime.environments.runtime_selection import (
    model_source_environment,
    normalize_download_source_ids,
)
from vibeocr.runtime.environments.settings_store import (
    RuntimeSettings,
    RuntimeSettingsStoreError,
)
from vibeocr.runtime.jobs.registry import (
    JobBusyError,
    JobNotFoundError,
    JobRecord,
    JobRegistry,
)
from vibeocr.runtime.jobs.retention import RetentionPolicy
from vibeocr.runtime.jobs.staging import (
    InputExpiredError,
    InputStager,
    OversizedUpload,
    StagedInput,
    StagingQuotaError,
)
from vibeocr.runtime.recognition.pipeline_contracts import VL_MODES, OCRPipeline
from vibeocr.runtime_contracts import (
    TERMINAL_JOB_STATES,
    CancelMode,
    ContractError,
    JobKind,
    JobPriority,
    JobRef,
    JobSnapshot,
    JobState,
    JobUpdate,
    PipelineSelection,
    RecognitionResourceKind,
    ResidencyEntry,
    ResidencyKind,
    ResidencyStatus,
    ResultEntry,
    SettingsSnapshot,
    StageEvent,
    SubmitItem,
    SubmitRequest,
    new_job_id,
)

if TYPE_CHECKING:
    from collections.abc import Iterable, Iterator
    from pathlib import Path

    from vibeocr.runtime.jobs.staging import ManagedStaging
    from vibeocr.runtime.recognition.ocr_engines import (
        OcrEngineRegistry,
        OcrEngineResolver,
    )
    from vibeocr.runtime.recognition.recognition_modes import RecognitionModeRegistry


class Executor(Protocol):
    """The seam real adapters (Paddle/MinerU/PDF) implement.

    Implementations run item processing in the background; they report
    progress by mutating the :class:`JobRecord` (thread-safe via the
    record lock) and must respect ``record.cancel_mode`` at microbatch
    boundaries.
    """

    def execute(
        self, record: JobRecord, staged: Iterable[StagedInput]
    ) -> None:  # pragma: no cover - protocol
        ...

    def cancel_mode_for(
        self, record: JobRecord
    ) -> CancelMode:  # pragma: no cover - protocol
        ...

    def residency_status(self) -> ResidencyStatus:  # pragma: no cover - protocol
        ...

    def release_idle(
        self, pipeline: str | None = None
    ) -> ResidencyStatus:  # pragma: no cover - protocol
        ...

    def preload(
        self, pipelines: tuple[str, ...]
    ) -> ResidencyStatus:  # pragma: no cover - protocol
        ...

    def configure_settings(
        self, snapshot: SettingsSnapshot
    ) -> ResidencyStatus:  # pragma: no cover - protocol
        ...

    def close(self) -> None:  # pragma: no cover - protocol
        ...


@dataclass
class SupervisorOptions:
    """Configuration for a supervisor instance."""

    instance_id: str
    max_file_count: int = 64
    max_total_bytes: int = 256 * 1024 * 1024
    max_per_file_bytes: int = 64 * 1024 * 1024
    retention_seconds: float = 3600.0
    draining_grace_seconds: float = 5.0
    # Busy records are visited again on the next scheduled pass.
    retention_sweep_interval_seconds: float = 30.0


class ShutdownRequested(Exception):
    """Raised when an operation is attempted on a draining/shutdown module."""


def _require_request_active(cancelled: Callable[[], bool] | None) -> None:
    if cancelled is not None and cancelled():
        raise ValueError("请求已取消。")


def _freeze_paddle_request(
    options: dict,
    settings: SettingsSnapshot,
    pipeline_id: str,
    *,
    cancelled: Callable[[], bool] | None = None,
) -> dict:
    from vibeocr.runtime.recognition.paddle_onnx import (
        PaddleOnnxError,
        UnsupportedPaddleSource,
        freeze_request,
    )
    from vibeocr.runtime.recognition.recognition_modes import RecognitionModeError

    try:
        if pipeline_id in VL_MODES:
            from vibeocr.runtime.recognition.vl_adapter import (
                VulkanUnavailable,
                freeze_document,
                freeze_region,
            )

            try:
                freeze = (
                    freeze_document
                    if pipeline_id == OCRPipeline.VL_DOCUMENT.value
                    else freeze_region
                )
                return freeze(
                    options,
                    settings,
                    check_active=lambda: _require_request_active(cancelled),
                )
            except VulkanUnavailable as exc:
                raise RecognitionModeError(
                    "VALIDATION_ERROR",
                    recognition_mode=VL_MODES[pipeline_id],
                    reason_code="vl_vulkan_unavailable",
                    detail={"reason": "vl_vulkan_unavailable"},
                ) from exc
        return freeze_request(
            options,
            settings.download_source_ids,
            pipeline_id=pipeline_id,
            default_device=settings.recognition_device,
        )
    except UnsupportedPaddleSource as exc:
        raise RecognitionModeError(
            "VALIDATION_ERROR",
            recognition_mode=None,
            reason_code="paddle_model_source_unsupported",
        ) from exc
    except PaddleOnnxError as exc:
        raise ContractError(str(exc)) from exc


class SupervisorModule:
    """Process-wide supervisor orchestrator (UI-free)."""

    def __init__(
        self,
        *,
        options: SupervisorOptions,
        stager_root: Path,
        executor: Executor,
        pdf_adapter: Any = None,
        engine_registry: OcrEngineRegistry | None = None,
        engine_resolver: OcrEngineResolver | None = None,
        recognition_mode_registry: RecognitionModeRegistry | None = None,
        settings_store: RuntimeSettings | None = None,
        product_job_leases: ProductJobLeases | None = None,
        managed_staging: ManagedStaging | None = None,
    ) -> None:
        self.options = options
        self.registry = JobRegistry(
            options.instance_id,
        )
        self.stager = InputStager(
            root=stager_root,
            max_file_count=options.max_file_count,
            max_total_bytes=options.max_total_bytes,
            max_per_file_bytes=options.max_per_file_bytes,
            managed=managed_staging,
        )
        self.retention = RetentionPolicy(retention_seconds=options.retention_seconds)
        # Wire the registry so every terminal transition records its
        # timestamp for the retention policy — executors do not need to know.
        self._product_job_leases = product_job_leases

        def on_terminal(record: JobRecord) -> None:
            self.retention.mark_terminal(record)
            if (
                self._product_job_leases is not None
                and record.state in TERMINAL_JOB_STATES
            ):
                self._product_job_leases.release(record.job_id)

        self.registry.set_terminal_hook(on_terminal)
        self._executor = executor
        # Optional PDF child-process adapter (Phase 6). When present, the v2
        # PDF session routes proxy through it instead of the legacy
        # PdfBackendClient singleton. Tests / supervisor builds without PDF
        # support pass None and the routes return 503.
        self.pdf_adapter = pdf_adapter
        # Optional OCR engine registry (plan §3.2). When present, submit-time
        # engine validation and the ready-envelope engine catalog come from
        # its live probes; None means this module has no real recognition
        # backend (tests/fakes) and engine validation stays value-only.
        self.engine_registry = engine_registry
        if engine_resolver is None and engine_registry is not None:
            from vibeocr.runtime.recognition.ocr_engines import OcrEngineResolver

            engine_resolver = OcrEngineResolver(registry=engine_registry)
        self.engine_resolver = engine_resolver
        if recognition_mode_registry is None:
            from vibeocr.runtime.recognition.recognition_modes import (
                RecognitionModeRegistry,
            )

            recognition_mode_registry = RecognitionModeRegistry()
        self.recognition_mode_registry = recognition_mode_registry
        self._lock = threading.RLock()
        self._warmup_idle = threading.Condition(self._lock)
        self._draining = False
        self._shutdown = False
        self._settings_store = settings_store
        default_settings = SettingsSnapshot(default_ttl_seconds=300, pipelines=())
        recovery_connection_valid: bool | None = None
        try:
            self._settings = (
                settings_store.load(default_settings)
                if settings_store is not None
                else default_settings
            )
        except RuntimeSettingsStoreError as settings_error:
            # Invalid lifecycle preferences must not block unrelated basic tools.
            # The store preserves and refuses to overwrite the original file.
            logging.getLogger(__name__).warning(
                "Worker settings could not be loaded; original file preserved"
            )
            recovery_connection_valid = settings_error.connection_valid
            recovered = settings_error.recovered or default_settings
            self._settings = replace(
                recovered,
                extra={
                    **recovered.extra,
                    "worker_mineru_connection_unavailable": not settings_error.connection_valid,
                    "worker_settings_error": "旧资源设置无法迁移；原文件已保留，请修复配置后重启。",
                },
            )
        if self._settings.download_source_ids:
            normalize_download_source_ids(self._settings.download_source_ids)
        # Runtime status is observational and must remain available while a
        # heavy preload owns executor-internal locks. Keep the latest immutable
        # snapshot at the module boundary instead of forcing every status read
        # back through the active loader.
        self._residency_snapshot = ResidencyStatus(
            default_ttl_seconds=self._settings.default_ttl_seconds,
            pipelines=self._settings.pipelines,
        )
        self._preload_count = 0
        self._paddle_progress: tuple[object, str, str, str] | None = None
        configure = getattr(self._executor, "configure_settings", None)
        recover = getattr(self._executor, "configure_recovered_settings", None)
        if recovery_connection_valid is not None and callable(recover):
            status = recover(self._settings, connection_valid=recovery_connection_valid)
            if isinstance(status, ResidencyStatus):
                self._residency_snapshot = status
        elif callable(configure):
            status = configure(self._settings)
            if isinstance(status, ResidencyStatus):
                self._residency_snapshot = status

    # ------------------------------------------------------------------
    # Lifecycle
    # ------------------------------------------------------------------

    @property
    def draining(self) -> bool:
        return self._draining

    @property
    def shutdown(self) -> bool:
        return self._shutdown

    def begin_drain(self) -> None:
        """Reject new jobs; queued jobs are cancelled; running jobs get grace."""
        with self._lock:
            self._draining = True
        for record in list(self.registry):
            try:
                record.request_cancel(
                    CancelMode.QUEUED_ONLY, expected_state=JobState.QUEUED
                )
            except JobNotFoundError:
                pass  # A retention sweep may have removed the record.

    def shutdown_now(self) -> None:
        """Final shutdown: cancel queued, wait bounded for running, release staging."""
        self.begin_drain()
        with self._lock:
            self._shutdown = True
        # Wait a bounded window for running jobs to reach a terminal state
        # before tearing down staging out from under executor threads. The
        # plan requires "等待 bounded running, 再清理子进程"; we never block
        # forever — past the grace window we release regardless.
        import time as _time

        deadline = _time.monotonic() + self.options.draining_grace_seconds
        while _time.monotonic() < deadline:
            running = [r for r in self.registry if r.state not in TERMINAL_JOB_STATES]
            if not running:
                break
            _time.sleep(0.02)
        try:
            close = getattr(self._executor, "close", None)
            if callable(close):
                close()
        except Exception:  # pragma: no cover - defensive
            pass
        # Tear down the PDF child if we own it.
        try:
            if self.pdf_adapter is not None:
                self.pdf_adapter.stop()
        except Exception:  # pragma: no cover - defensive
            pass
        finally:
            self.stager.close()

    # ------------------------------------------------------------------
    # Submit
    # ------------------------------------------------------------------

    def submit(
        self,
        *,
        kind: JobKind,
        priority: JobPriority,
        uploads: list[tuple[str, str | None, bytes | OversizedUpload]],
        request_id: str | None = None,
        pipeline: PipelineSelection | None = None,
        client_items: tuple[SubmitItem, ...] | None = None,
        cancelled: Callable[[], bool] | None = None,
    ) -> JobRef:
        # Vulkan probing may launch a short-lived process. Keep it outside
        # the registry lock so unrelated jobs can cancel or shut down.
        vl_settings = None
        paddle_snapshot = None
        if pipeline is not None and pipeline.pipeline_id in VL_MODES:
            _require_request_active(cancelled)
            if (
                pipeline.pipeline_id == OCRPipeline.VL_REGION.value
                and len(uploads) != 1
            ):
                raise ContractError("VL 区域识别每次只接受一张图片")
            vl_settings = self.settings()
            paddle_snapshot = _freeze_paddle_request(
                dict(pipeline.options),
                vl_settings,
                pipeline.pipeline_id,
                cancelled=cancelled,
            )
        with self._lock:
            _require_request_active(cancelled)
            if self._draining or self._shutdown:
                raise ShutdownRequested("supervisor is draining")
            from vibeocr.runtime.recognition.paddle_onnx import (
                is_ort_environment,
            )

            if vl_settings is not None and vl_settings is not self._settings:
                raise ContractError("VL 设置已变更，请重新提交")
            is_paddle_mode = pipeline is not None and (
                pipeline.pipeline_id in {"TABLE_RECOGNITION", "PP-StructureV3"}
                or pipeline.pipeline_id == "OCR"
                and getattr(pipeline.engine, "value", pipeline.engine) == "paddleocr"
            )
            if (
                is_paddle_mode
                and not is_ort_environment()
                and {"model_preset", "device"} & pipeline.options.keys()
            ):
                raise ContractError(
                    "Paddle ONNX options require the product ONNX runtime"
                )
            if is_ort_environment() and pipeline is not None and is_paddle_mode:
                paddle_snapshot = _freeze_paddle_request(
                    dict(pipeline.options), self._settings, pipeline.pipeline_id
                )
            _require_request_active(cancelled)
            # Allocate a job id first so staging lives under the real job dir.
            job_id = new_job_id()
            staged, items = self.stager.stage_job_with_item_errors(job_id, uploads)
            if client_items is not None:
                if len(client_items) != len(items):
                    self.stager.release(job_id)
                    raise StagingQuotaError(
                        "client item manifest does not match uploads"
                    )
                items = [
                    replace(
                        item,
                        client_item_key=client_items[index].client_item_key,
                        ordinal=client_items[index].ordinal,
                    )
                    for index, item in enumerate(items)
                ]
            if self._product_job_leases is not None:
                try:
                    _require_request_active(cancelled)
                    self._product_job_leases.admit(job_id)
                except BaseException:
                    self.stager.release(job_id)
                    raise
            try:
                _require_request_active(cancelled)
                record = self.registry.create(
                    kind=kind,
                    priority=priority,
                    items=items,
                    progress_total=len(items),
                    stage="queued",
                    job_id=job_id,
                    request_id=request_id,
                    pipeline=pipeline,
                    paddle_snapshot=paddle_snapshot,
                )
            except BaseException:
                if self._product_job_leases is not None:
                    self._product_job_leases.release(job_id)
                self.stager.release(job_id)
                raise
            try:
                record.transition(JobState.QUEUED)
                record.append_event("queued", detail={"item_count": len(items)})
                if paddle_snapshot is not None:
                    record.append_event(
                        "vl_snapshot"
                        if paddle_snapshot.get("pipeline_id") in VL_MODES
                        else "paddle_onnx_snapshot",
                        detail=paddle_snapshot,
                    )
                for item in items:
                    if item.state is not None and item.state.value == "failed":
                        record.commit_item_failure(
                            item.item_id,
                            error_code="QUOTA_EXCEEDED",
                            error=item.error or "staging failed",
                        )
                # The executor owns the record only after dispatch succeeds.
                self._dispatch(record, staged)
            except BaseException as exc:
                self._fail_before_dispatch(record, str(exc))
                raise
            # Desktop-generated request identifiers are safe to log for receipt recovery.
            if record.request_id and re.fullmatch("[0-9a-f]{32}", record.request_id):
                logging.getLogger("uvicorn.error").info(
                    "Recognition submitted: request_id=%s job_id=%s",
                    record.request_id,
                    record.job_id,
                )
            snapshot = record.snapshot()
            return JobRef(
                job_id=record.job_id,
                instance_id=self.options.instance_id,
                state=snapshot.state,
                items=snapshot.items,
            )

    def submit_request(
        self,
        request: SubmitRequest,
        attachments: dict[str, tuple[str | None, bytes | OversizedUpload]],
        *,
        cancelled: Callable[[], bool] | None = None,
    ) -> JobRef:
        """Submit a strict logical manifest through the deep job interface."""
        uploads: list[tuple[str, str | None, bytes | OversizedUpload]] = []
        referenced: set[str] = set()
        for item in request.items:
            source_type = item.source.get("type")
            if source_type != "upload.v1":
                raise StagingQuotaError(f"source type is not wired yet: {source_type}")
            attachment = str(item.source["attachment"])
            if attachment not in attachments:
                raise StagingQuotaError(f"manifest attachment is missing: {attachment}")
            referenced.add(attachment)
            content_type, data = attachments[attachment]
            uploads.append((item.display_name, content_type, data))
        extras = sorted(set(attachments).difference(referenced))
        if extras:
            raise StagingQuotaError(
                "unreferenced multipart attachment(s): " + ", ".join(extras)
            )
        return self.submit(
            kind=request.kind,
            priority=request.priority,
            uploads=uploads,
            request_id=request.request_id,
            pipeline=request.pipeline,
            client_items=request.items,
            cancelled=cancelled,
        )

    def _dispatch(self, record: JobRecord, staged: list[StagedInput]) -> None:
        """Run the executor in a worker thread.

        Phase 2's fake executor is synchronous; real adapters (Phase 4/5/6)
        may run async work internally but must still return promptly so the
        HTTP handler is not blocked.
        """

        executor = self._executor
        record.begin_dispatch()
        reserve = getattr(executor, "reserve", None)
        try:
            release = reserve(record) if callable(reserve) else lambda: None
        except BaseException as exc:
            record.end_dispatch(error=str(exc))
            if not isinstance(exc, Exception):
                raise
            return

        def _run() -> None:
            error = None
            try:
                if record.try_start():
                    executor.execute(record, list(staged))
            except Exception as exc:
                error = str(exc)
            finally:
                release()
                record.end_dispatch(error=error)
                with self._warmup_idle:
                    self._warmup_idle.notify_all()

        try:
            thread = threading.Thread(
                target=_run, name=f"sup-job-{record.job_id[:8]}", daemon=True
            )
            thread.start()
        except BaseException:
            release()
            record.end_dispatch()
            raise

    # ------------------------------------------------------------------
    # Status / events / result
    # ------------------------------------------------------------------

    @contextmanager
    def _read_job(self, job_id: str) -> Iterator[JobRecord]:
        with self.registry.locked(job_id) as record:
            if self.retention.is_retiring(job_id):
                raise JobNotFoundError(job_id)
            yield record

    def status(self, job_id: str) -> JobSnapshot:
        with self._read_job(job_id) as record:
            return record.snapshot()

    def events(self, job_id: str, after_sequence: int = 0) -> list[StageEvent]:
        with self._read_job(job_id) as record:
            return record.events_after(after_sequence)

    def observe(self, job_id: str, after_sequence: int = 0) -> JobUpdate:
        with self._read_job(job_id) as record:
            return record.observe(after_sequence)

    def result(self, job_id: str) -> list[ResultEntry]:
        from vibeocr.runtime.recognition.models.ocr_result_serializer import (
            project_retired_seals,
        )

        with self._read_job(job_id) as record:
            return [
                ResultEntry(
                    item_id=item.item_id,
                    display_name=item.display_name,
                    payload=project_retired_seals(record.results.get(item.item_id, {})),
                    error_code=record.item_errors.get(item.item_id),
                )
                for item in record.items
            ]

    def resolve_result_asset(
        self, job_id: str, item_id: str, asset_id: str
    ) -> tuple[bytes, str] | None:
        """读取一条已完成结果的图像资产（受控目录 + 权威引用校验）。

        校验链：job 存在 → item 存在且 SUCCEEDED → 资产 id 出现在该 item
        成功结果 payload 的授权引用中（``content_list[].image`` 或顶层
        ``reference_image``，不可猜测、不跨 job）→
        文件位于本 job staging 目录固定 results/ 子目录且真实存在。
        任一环不满足返回 None（调用方映射 RESOURCE_NOT_FOUND）；job 不
        存在抛 JobNotFoundError。
        """
        with self._read_job(job_id) as record:
            return self._read_result_asset(record, item_id, asset_id)

    def _read_result_asset(
        self, record: JobRecord, item_id: str, asset_id: str
    ) -> tuple[bytes, str] | None:
        from vibeocr.runtime.recognition.result_assets import is_safe_asset_id

        job_id = record.job_id
        if not is_safe_asset_id(item_id) or not is_safe_asset_id(asset_id):
            return None
        item = next((entry for entry in record.items if entry.item_id == item_id), None)
        from vibeocr.runtime_contracts import ItemState

        if item is None or item.state is not ItemState.SUCCEEDED:
            return None
        from vibeocr.runtime.recognition.models.ocr_result_serializer import (
            project_retired_seals,
        )

        stored_payload = record.results.get(item_id)
        payload = (
            project_retired_seals(stored_payload)
            if isinstance(stored_payload, dict)
            else stored_payload
        )
        if not isinstance(payload, dict):
            return None

        def _match(ref: object) -> bool:
            return (
                isinstance(ref, dict)
                and ref.get("asset_id") == asset_id
                and ref.get("job_id") == job_id
                and ref.get("item_id") == item_id
                and ref.get("available") is not False
            )

        ref = None
        for block in payload.get("content_list") or []:
            if not isinstance(block, dict):
                continue
            if _match(block.get("image")):
                ref = block["image"]
                break
        if ref is None and _match(payload.get("reference_image")):
            ref = payload["reference_image"]
        if ref is None:
            return None
        job_dir = self.stager.job_dir(job_id)
        if job_dir is None:
            return None
        if (job_dir / "results").is_symlink():
            return None
        results_dir = (job_dir / "results").resolve()
        target = (results_dir / f"{item_id}-{asset_id}.png").resolve()
        if results_dir not in target.parents:
            return None
        if not target.is_file():
            return None
        try:
            from vibeocr.runtime.recognition.result_assets import MAX_ASSET_IMAGE_BYTES

            if target.stat().st_size > MAX_ASSET_IMAGE_BYTES:
                return None
            data = target.read_bytes()
        except OSError:
            return None
        media_type = str(ref.get("media_type") or "image/png")
        return data, media_type

    # ------------------------------------------------------------------
    # Cancel / retry / delete
    # ------------------------------------------------------------------

    def request_cancel(self, job_id: str) -> CancelMode:
        while True:
            with self._read_job(job_id) as record:
                snapshot = record.snapshot()
                if snapshot.cancel_mode is not None:
                    return snapshot.cancel_mode
                if snapshot.state in TERMINAL_JOB_STATES:
                    raise ShutdownRequested("job is already terminal")
            # Re-evaluate the provider policy if the worker started while it ran.
            mode = record.request_cancel(
                self._executor.cancel_mode_for(record), expected_state=snapshot.state
            )
            if mode is not None:
                return mode

    def retry(
        self, job_id: str, *, cancelled: Callable[[], bool] | None = None
    ) -> JobRef:
        with self._read_job(job_id) as source, self._lock:
            _require_request_active(cancelled)
            if self._draining or self._shutdown:
                raise ShutdownRequested("supervisor is draining")
            if source.state not in TERMINAL_JOB_STATES:
                raise ContractError("source job must be terminal before retry")
            retryable_source_ids = [
                item.item_id
                for item in source.items
                if item.state.value in {"failed", "cancelled"}
            ]
            if not retryable_source_ids:
                raise ValueError("source job has no failed/cancelled items to retry")
            missing = [
                item_id
                for item_id in retryable_source_ids
                if not self.stager.has_staged_item(job_id, item_id)
            ]
            if missing:
                raise InputExpiredError(
                    "retry input expired or unavailable: " + ", ".join(missing)
                )
            _require_request_active(cancelled)
            retry_job_id = new_job_id()
            if self._product_job_leases is not None:
                self._product_job_leases.admit(retry_job_id)
            try:
                _require_request_active(cancelled)
                new_record = self.registry.create_retry(job_id, job_id=retry_job_id)
            except BaseException:
                if self._product_job_leases is not None:
                    self._product_job_leases.release(retry_job_id)
                raise
            try:
                staged = self.stager.clone_for_retry(
                    source_job_id=job_id,
                    retry_job_id=new_record.job_id,
                    source_to_retry_item_ids=list(
                        zip(
                            new_record.source_item_ids,
                            [item.item_id for item in new_record.items],
                        )
                    ),
                )
                _require_request_active(cancelled)
                new_record.transition(JobState.QUEUED)
                new_record.append_event("retry_queued", detail={"source": job_id})
                self._dispatch(new_record, staged)
            except BaseException as exc:
                self._fail_before_dispatch(new_record, str(exc))
                raise
            snapshot = new_record.snapshot()
            return JobRef(
                job_id=new_record.job_id,
                instance_id=self.options.instance_id,
                state=snapshot.state,
                items=snapshot.items,
            )

    def _fail_before_dispatch(self, record: JobRecord, error: str) -> None:
        try:
            self.stager.release(record.job_id)
        finally:
            record.fail_execution(error)

    def delete(self, job_id: str) -> None:
        with self.registry.locked(job_id) as record:
            self._retire_job(record)

    def _retire_job(self, record: JobRecord) -> None:
        if record.state not in TERMINAL_JOB_STATES:
            raise ShutdownRequested("cannot delete a non-terminal job")
        job_id = record.job_id
        # A failed recursive delete can already have removed some files.
        self.retention.mark_retiring(job_id)
        try:
            self.stager.release(job_id)
        except OSError:
            logging.getLogger(__name__).exception(
                "Could not retire staging for job %s; cleanup will retry", job_id
            )
            raise
        self.registry.purge(job_id)
        self.retention.forget(job_id)

    def purge_expired_jobs(self) -> None:
        for job_id in self.retention.due():
            try:
                with self.registry.locked(job_id, blocking=False) as record:
                    self._retire_job(record)
            except (JobBusyError, JobNotFoundError):
                continue  # A request owns the job, or a delete already retired it.
            except OSError:
                continue  # The job stays on the cleanup ledger.

    # ------------------------------------------------------------------
    # Runtime / settings
    # ------------------------------------------------------------------

    def residency(self) -> ResidencyStatus:
        with self._lock:
            if self._preload_count > 0:
                status = self._residency_snapshot
                if self._paddle_progress is None:
                    return status
                _, stage, name, target = self._paddle_progress
                is_vl = target in VL_MODES
                resource = "paddle-vl" if is_vl else "paddle"
                others = tuple(e for e in status.entries if e.resource_id != resource)
                active = ResidencyEntry(
                    pipeline=target if is_vl else "PaddleOCR",
                    resource_id=resource,
                    recognition_mode=VL_MODES.get(target),
                    resource_kind=RecognitionResourceKind.PROCESS,
                    kind=ResidencyKind.IDLE,
                    active_leases=1,
                    worker={
                        "owner": "PaddleOCR-VL" if is_vl else "PaddleOCR",
                        "state": "busy",
                        "model_stage": stage,
                        "model_name": name,
                    },
                )
                return replace(status, entries=(*others, active))
        status = self._executor.residency_status()
        return self._remember_residency(status)

    def release_idle(
        self,
        pipeline: str | None = None,
        *,
        recognition_mode: str | None = None,
    ) -> ResidencyStatus:
        if recognition_mode is not None:
            definition = self.recognition_mode_registry.definition(recognition_mode)
            if pipeline is not None and pipeline != definition.pipeline_id:
                from vibeocr.runtime.recognition.recognition_modes import (
                    RecognitionModeError,
                )

                raise RecognitionModeError(
                    "RECOGNITION_MODE_PIPELINE_MISMATCH",
                    recognition_mode=recognition_mode,
                    reason_code="recognition_mode_pipeline_mismatch",
                    detail={
                        "expected_pipeline": definition.pipeline_id,
                        "actual_pipeline": pipeline,
                    },
                )
            self.recognition_mode_registry.validate_lifecycle(
                recognition_mode, "release"
            )
            pipeline = definition.pipeline_id
        status = self._executor.release_idle(pipeline)
        return self._remember_residency(status)

    def warm_resident_models(self, stopped: Callable[[], bool]) -> None:
        """Warm only cached default models when process residency was opted into."""
        from vibeocr.runtime.environments.model_cache import missing_paddle_models
        from vibeocr.runtime.recognition.paddle_onnx import (
            is_ort_environment,
            paddle_model_source,
            request_snapshot,
        )

        settings = self.settings()
        if settings.paddle_idle_seconds != 0 or not is_ort_environment():
            return
        try:
            source = paddle_model_source(settings.download_source_ids)
            missing = missing_paddle_models(source)
        except Exception:
            logging.getLogger(__name__).exception(
                "Cannot inspect cached models for warmup"
            )
            return
        roles = {"small", "doc_orientation", "layout", "tables", "table_orientation"}
        for mode, pipeline in (
            ("paddle_text", "OCR"),
            ("paddle_table", "TABLE_RECOGNITION"),
        ):
            if any(name == mode and role in roles for name, _, role in missing):
                continue
            with self._warmup_idle:
                while True:
                    current = self._settings
                    if (
                        stopped()
                        or self._draining
                        or current.paddle_idle_seconds != 0
                        or current.recognition_device != settings.recognition_device
                        or current.download_source_ids != settings.download_source_ids
                    ):
                        return
                    if not self._preload_count and all(
                        job.state in TERMINAL_JOB_STATES for job in self.registry
                    ):
                        break
                    # Completion wakes us immediately. Bound shutdown latency
                    # when the host stops before a foreground task completes.
                    self._warmup_idle.wait(timeout=0.5)
            try:
                with request_snapshot(None, cancelled=stopped):
                    self.preload(
                        (pipeline,), recognition_modes=(mode,), cache_only=True
                    )
            except Exception:
                logging.getLogger(__name__).exception(
                    "Cached warmup unavailable for %s", mode
                )

    def preload(
        self,
        pipelines: tuple[str, ...],
        *,
        recognition_modes: tuple[str, ...] | None = None,
        cache_only: bool = False,
    ) -> ResidencyStatus:
        from vibeocr.runtime.recognition.paddle_onnx import (
            PIPELINES,
            cancellation_callback,
            is_ort_environment,
            request_snapshot,
        )

        pipelines = self.recognition_mode_registry.resolve_preload(
            recognition_modes, pipelines
        )
        owner = object()

        def progress(stage: str, name: str) -> None:
            with self._lock:
                self._paddle_progress = (owner, stage, name, pipeline)

        with self._lock:
            settings = self._settings
            self._preload_count += 1
            status = self._residency_snapshot
        try:
            # Preserve the existing sequential-loading contract at the module
            # boundary so every completed pipeline becomes observable while a
            # later heavy pipeline is still downloading or constructing.
            for pipeline in dict.fromkeys(pipelines):
                snapshot = (
                    _freeze_paddle_request(
                        {}, settings, pipeline, cancelled=cancellation_callback()
                    )
                    if (pipeline in PIPELINES or pipeline in VL_MODES)
                    and is_ort_environment()
                    else None
                )
                if cache_only:
                    if snapshot is None or pipeline not in PIPELINES:
                        raise ValueError(
                            "Cached warmup requires a Paddle ONNX snapshot"
                        )
                    snapshot["_cache_only"] = True
                with (
                    request_snapshot(snapshot),
                    model_progress(progress)
                    if snapshot is not None or pipeline == "OCR"
                    else nullcontext(),
                ):
                    status = self._executor.preload((pipeline,))
                with self._lock:
                    self._residency_snapshot = status
                    if self._paddle_progress and self._paddle_progress[0] is owner:
                        self._paddle_progress = None
            return status
        finally:
            with self._lock:
                self._preload_count -= 1
                self._warmup_idle.notify_all()
                if self._paddle_progress and self._paddle_progress[0] is owner:
                    self._paddle_progress = None

    def residency_payload(self) -> dict[str, Any]:
        """返回带 Recognition Mode/物理资源身份的兼容 residency payload。"""
        payload = self.recognition_mode_registry.annotate_residency_payload(
            self.residency().to_payload()
        )
        if os.environ.get("VIBEOCR_PRODUCT_RUNTIME") == "1":
            from vibeocr.runtime.environments.model_cache import missing_paddle_models
            from vibeocr.runtime.recognition.paddle_onnx import paddle_model_source

            source = paddle_model_source(self.settings().download_source_ids)
            for mode, pipeline, role in missing_paddle_models(source):
                payload["entries"].append(
                    ResidencyEntry(
                        pipeline=pipeline,
                        recognition_mode=mode,
                        resource_id=f"{mode}_{role}",
                        resource_kind=RecognitionResourceKind.MODEL,
                        kind=ResidencyKind.EVICTED,
                        models_prepared=False,
                    ).to_payload()
                )
        return payload

    def settings(self) -> SettingsSnapshot:
        # A writer replaces this snapshot only after its durable commit. Readers
        # can observe the previous value while that writer stops an idle worker.
        return self._settings

    def _require_idle_for_device(self) -> None:
        if self._preload_count or any(
            job.state not in TERMINAL_JOB_STATES for job in self.registry
        ):
            raise ValueError("识别任务或预加载仍在进行，请在完成后更改计算设备。")

    def prepare_recognition_device(
        self, snapshot: SettingsSnapshot
    ) -> tuple[SettingsSnapshot, str]:
        from vibeocr.runtime.recognition.device_probe import prepare_device

        with self._lock:
            previous = self._settings
            if snapshot.revision != previous.revision:
                raise ValueError("设置已更新，请刷新后重试。")
            if snapshot.recognition_device == previous.recognition_device:
                return previous, snapshot.recognition_device
            self._require_idle_for_device()
        prepare_device(snapshot.recognition_device)
        return previous, snapshot.recognition_device

    def update_settings(
        self,
        snapshot: SettingsSnapshot,
        *,
        prepared: tuple[SettingsSnapshot, str] | None = None,
        cancelled: Callable[[], bool] | None = None,
    ) -> SettingsSnapshot:
        from vibeocr.runtime.recognition.recognition_modes import (
            DEFAULT_RECOGNITION_MODE_EXTRA_KEY,
            LEGACY_RECOGNITION_MODE_ALIASES,
            RecognitionModeError,
            resolve_default_recognition_mode,
        )

        if snapshot.extra.get("vl_task", "text") not in ("text", "formula", "table"):
            raise ValueError("VL 区域类型无效")
        if snapshot.extra.get("vl_device", "cpu") not in ("cpu", "vulkan"):
            raise ValueError("VL 设备无效")
        if snapshot.download_source_ids:
            normalize_download_source_ids(snapshot.download_source_ids)
        prepared = prepared or self.prepare_recognition_device(snapshot)
        with self._lock:
            previous = self._settings
            if (
                previous is not prepared[0]
                or snapshot.recognition_device != prepared[1]
                or snapshot.revision != previous.revision
            ):
                raise ValueError("设置已更新，请刷新后重试。")
            if any(
                snapshot.extra.get(key) != previous.extra.get(key)
                for key in ("legacy_cache_profile", "legacy_cache_at_state_root")
            ):
                raise ValueError("旧模型缓存路径不能通过设置更改。")
            device_changed = snapshot.recognition_device != previous.recognition_device
            if (
                snapshot.default_ttl_seconds != previous.default_ttl_seconds
                or snapshot.pipelines != previous.pipelines
            ):
                raise ValueError(
                    "model residency writes are retired; use worker idle settings"
                )

            # 未变默认不阻断其他设置；新默认仍须通过类型、known id 与可用性校验。
            # “是否变更”的判定：
            # * 旧值缺键（raw None）时显式写入任何默认均视为变更（#270 语义：
            #   不可用模式不得被首次保存绕过门禁）；
            # * 旧值存在时按迁移后的规范模式值比较：GET 回显已把旧 rapid 值
            #   迁移为 Paddle 模式，客户端原样回传回显值（仅改无关字段）时
            #   不得误判为切换默认，否则 Paddle 未就绪会阻断无关设置保存。
            # 已提交持久值无法解析时容忍为 None；新值解析仍恒定执行类型/
            # 未知 id 校验。
            def _canonical_default(extra: dict[str, Any]) -> Any:
                try:
                    return resolve_default_recognition_mode(
                        extra,
                        self.recognition_mode_registry,
                        require_available=False,
                    )
                except RecognitionModeError:
                    return None

            old_raw = previous.extra.get(DEFAULT_RECOGNITION_MODE_EXTRA_KEY)
            new_raw = snapshot.extra.get(DEFAULT_RECOGNITION_MODE_EXTRA_KEY)
            require_available = new_raw is not None and (
                old_raw is None
                or _canonical_default(snapshot.extra)
                != _canonical_default(previous.extra)
            )
            resolve_default_recognition_mode(
                snapshot.extra,
                self.recognition_mode_registry,
                require_available=require_available,
            )
            legacy_alias = LEGACY_RECOGNITION_MODE_ALIASES.get(
                snapshot.extra.get(DEFAULT_RECOGNITION_MODE_EXTRA_KEY)
            )
            if legacy_alias is not None:
                # 保存 seam 的安全迁移：旧 rapid 值按别名解析通过后，落盘
                # 与回显一律写入对应 Paddle 模式，不再持久化退役字符串。
                snapshot = replace(
                    snapshot,
                    extra={
                        **snapshot.extra,
                        DEFAULT_RECOGNITION_MODE_EXTRA_KEY: legacy_alias.value,
                    },
                )
            mineru_source_changed = model_source_environment(
                snapshot.download_source_ids
            ).get("MINERU_MODEL_SOURCE") != model_source_environment(
                previous.download_source_ids
            ).get("MINERU_MODEL_SOURCE")
            restart_worker = device_changed or mineru_source_changed
            if restart_worker:
                # 探测期间允许正常提交；在与 submit 共用的锁内重新检查，再释放空闲 worker。
                self._require_idle_for_device()
            snapshot = replace(snapshot, revision=previous.revision + 1)
            device_guard = (
                self._product_job_leases.device_change()
                if restart_worker and self._product_job_leases
                else nullcontext()
            )
            guard = getattr(self._executor, "settings_guard", nullcontext)
            with device_guard:
                if restart_worker:
                    # WorkerIdleOwner acquires operation_lock before its short settings lock.
                    # Never hold the short lock while stopping a worker.
                    self._executor.release_idle(None if device_changed else "MinerU")
                with guard():
                    validate = getattr(self._executor, "validate_settings", None)
                    if callable(validate):
                        validate(snapshot)
                    if cancelled is not None and cancelled():
                        raise ValueError("设置保存已取消。")
                    # Persist first: applying a shorter policy cannot precede durable commit.
                    if self._settings_store is not None:
                        self._settings_store.replace(snapshot)
                    configure = getattr(self._executor, "configure_settings", None)
                    status: ResidencyStatus | None = None
                    # A device-only write changes the admission snapshot and child
                    # process environment. It does not reconfigure the worker TTL.
                    settings_changed = (
                        replace(
                            snapshot,
                            revision=previous.revision,
                            recognition_device=previous.recognition_device,
                        )
                        != previous
                    )
                    if callable(configure) and (not device_changed or settings_changed):
                        configured = configure(snapshot)
                        if isinstance(configured, ResidencyStatus):
                            status = configured
                    self._settings = snapshot
                    if device_changed:
                        os.environ["VIBEOCR_RECOGNITION_DEVICE"] = (
                            snapshot.recognition_device
                        )
                    if status is not None:
                        self._residency_snapshot = status
        return snapshot

    def _remember_residency(self, status: ResidencyStatus) -> ResidencyStatus:
        with self._lock:
            self._residency_snapshot = status
        return status


def _staging_key_placeholder() -> str:  # pragma: no cover - retained for back-compat
    return f"staging-placeholder-{threading.get_ident()}-{id(object())}"


__all__ = ["Executor", "ShutdownRequested", "SupervisorModule", "SupervisorOptions"]
