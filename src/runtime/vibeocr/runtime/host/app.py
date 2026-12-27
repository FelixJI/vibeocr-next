"""FastAPI application for the v2 supervisor.

Routes map 1:1 to plan §4.1. The app is constructed from a
:class:`~vibeocr.runtime.jobs.module.SupervisorModule` and a session token;
both are injected so tests can drive the full surface with a fake executor.
"""

from __future__ import annotations

import asyncio
import json
import threading
from collections.abc import Callable
from concurrent.futures import ThreadPoolExecutor
from contextlib import asynccontextmanager, suppress
from dataclasses import replace
from functools import cache, partial
from importlib.resources import files
from typing import TYPE_CHECKING, Any, Concatenate
from weakref import WeakValueDictionary

from fastapi import FastAPI, Request, Response
from fastapi.openapi.utils import get_openapi
from fastapi.responses import JSONResponse, StreamingResponse
from fastapi.routing import APIRoute
from jsonschema import Draft202012Validator
from jsonschema.exceptions import ValidationError as JsonSchemaValidationError
from pydantic import TypeAdapter, ValidationError
from starlette.formparsers import MultiPartException
from starlette.requests import ClientDisconnect
from vibeocr.runtime.documents.wire_schemas import ProgressEvent, ProgressPhase
from vibeocr.runtime.host.job_uploads import JobUploadParser
from vibeocr.runtime.recognition.mineru_config import (
    MineruConfigError,
    resolve_mineru_config,
)
from vibeocr.runtime_contracts.generated import (
    ALL_CAPABILITIES,
    OPERATION_IDS,
    REQUEST_JSON_SCHEMAS,
    ROUTE_CONTRACTS,
)
from vibeocr.runtime_contracts.generated import wire_types as wire

if TYPE_CHECKING:
    from collections.abc import AsyncIterator, Iterator

from vibeocr.runtime.environments.runtime_lock import RuntimeLockTimeout
from vibeocr.runtime.environments.runtime_maintenance import (
    runtime_status_from_environment,
)
from vibeocr.runtime.environments.runtime_selection import (
    RuntimeSelectionError,
    download_source_catalog_payload,
    normalize_download_source_ids,
)
from vibeocr.runtime.environments.settings_store import RuntimeSettingsStoreError
from vibeocr.runtime.host.auth import (
    check_bearer_token,
    check_loopback,
    is_bootstrap_path,
)
from vibeocr.runtime.jobs.module import ShutdownRequested, SupervisorModule
from vibeocr.runtime.jobs.registry import JobNotFoundError
from vibeocr.runtime.jobs.staging import InputExpiredError, StagingQuotaError
from vibeocr.runtime.recognition.ocr_engines import (
    REASON_ENGINE_NOT_INSTALLED,
    EngineAvailability,
    EngineDescriptor,
    OcrEngineError,
    ensure_engine_valid_for_pipeline,
    parse_wire_engine,
)
from vibeocr.runtime.recognition.recognition_modes import (
    DEFAULT_RECOGNITION_MODE_EXTRA_KEY,
    RecognitionModeError,
    resolve_default_recognition_mode,
)
from vibeocr.runtime_contracts import (
    SCHEMA_VERSION,
    ErrorCode,
    ErrorPayload,
    JobCommandKind,
    SettingsSnapshot,
    parse_job_command,
    parse_pipeline_spec,
    parse_submit_request,
)
from vibeocr.runtime_contracts.dtos import OcrEngine
from vibeocr.runtime_contracts.errors import error_registry
from vibeocr.runtime_contracts.generated.capabilities import (
    OCR_ENGINE_SELECTION_V1,
    OCR_RECOGNITION_MODES_V1,
    RUNTIME_DOWNLOAD_SOURCES_V1,
)

type JsonResult = dict[str, Any] | JSONResponse
type StreamResult = StreamingResponse | JSONResponse


@cache
def _wire_adapter(schema: type) -> TypeAdapter:
    return TypeAdapter(schema)


@cache
def _wire_json_validator(schema_name: str) -> Draft202012Validator:
    return Draft202012Validator(REQUEST_JSON_SCHEMAS[schema_name])


def _strict_wire_payload(payload: Any, schema: type) -> dict[str, Any]:
    if not isinstance(payload, dict):
        raise ValueError("body must be a JSON object")
    try:
        _wire_json_validator(schema.__name__).validate(payload)
        validated = _wire_adapter(schema).validate_python(payload, strict=True)
    except (JsonSchemaValidationError, ValidationError) as exc:
        raise ValueError(str(exc)) from exc
    if not isinstance(validated, dict):
        raise ValueError("validated body must be a JSON object")
    return validated


def _error_response(
    code: ErrorCode,
    instance_id: str,
    *,
    detail: dict | None = None,
    job_id: str | None = None,
    retry_after: int | None = None,
) -> JSONResponse:
    entry = error_registry[code]
    payload = ErrorPayload(
        schema_version=SCHEMA_VERSION,
        instance_id=instance_id,
        code=code,
        message=entry.message,
        category=entry.category,
        retryable=entry.retryable,
        retry_after=retry_after,
        detail=detail or {},
        job_id=job_id,
    )
    body = payload.to_payload()
    headers = {"Retry-After": str(retry_after)} if retry_after is not None else None
    return JSONResponse(status_code=entry.http_status, content=body, headers=headers)


@cache
def _capability_registry_json() -> dict[str, Any]:
    return json.loads(
        files("vibeocr.runtime_contracts")
        .joinpath("capabilities.json")
        .read_text(encoding="utf-8")
    )


def _fallback_engine_catalog() -> dict[str, Any]:
    """无真实推理后端（Null/fake executor）时的诚实目录：全部不可用。"""
    return {
        "engines": [
            EngineDescriptor(
                engine_id=engine,
                availability=EngineAvailability.UNAVAILABLE,
                reason_code=REASON_ENGINE_NOT_INSTALLED,
            ).to_payload()
            for engine in OcrEngine
        ]
    }


def _engine_catalog_for(module: SupervisorModule) -> dict[str, Any]:
    resolver = getattr(module, "engine_resolver", None)
    if resolver is None:
        return _fallback_engine_catalog()
    return resolver.catalog_payload()


def _recognition_mode_catalog_for(module: SupervisorModule) -> dict[str, Any]:
    return module.recognition_mode_registry.catalog_payload()


def _capability_descriptors(
    engine_catalog: dict[str, Any],
    recognition_mode_catalog: dict[str, Any],
) -> list[dict[str, Any]]:
    registry = _capability_registry_json()
    definitions = registry["definitions"]
    descriptors: list[dict[str, Any]] = []
    for name in registry["capabilities"]:
        descriptor = {
            "name": name,
            "lifecycle": definitions[name]["lifecycle"],
            "introduced_in": definitions[name]["introduced_in"],
            "deprecated_in": definitions[name]["deprecated_in"],
            "sunset_at": definitions[name]["sunset_at"],
            "replacement": definitions[name]["replacement"],
        }
        if name == OCR_ENGINE_SELECTION_V1:
            # 目录来自实际探针；协议要求 advertise 该 capability 时
            # 每个稳定 engine id 恰好一个 descriptor。
            descriptor["ocr_engine_catalog"] = engine_catalog or (
                _fallback_engine_catalog()
            )
        elif name == OCR_RECOGNITION_MODES_V1:
            descriptor["recognition_mode_catalog"] = recognition_mode_catalog
        elif name == RUNTIME_DOWNLOAD_SOURCES_V1:
            # 源目录来自 Backend 声明（release-wide、确定性）。
            descriptor["download_source_catalog"] = download_source_catalog_payload()
        elif name == "ocr.mineru-config.v1":
            from vibeocr.runtime.recognition.mineru_readiness import catalog_payload

            descriptor["mineru_config_catalog"] = catalog_payload()
        descriptors.append(descriptor)
    return descriptors


def _engine_error_response(exc: OcrEngineError, instance_id: str) -> JSONResponse:
    detail: dict[str, Any] = {"reason_code": exc.reason_code}
    if exc.engine is not None:
        detail["engine"] = exc.engine
    if exc.selectable_engines:
        detail["selectable_engines"] = list(exc.selectable_engines)
    detail.update(exc.detail)
    return _error_response(exc.code, instance_id, detail=detail)


def _recognition_mode_error_response(
    exc: RecognitionModeError, instance_id: str
) -> JSONResponse:
    return _error_response(
        ErrorCode(exc.code_name),
        instance_id,
        detail=exc.detail,
    )


def _extract_engine_selection(
    payload: dict[str, Any],
) -> tuple[dict[str, Any], OcrEngine | None]:
    """从 wire pipeline selection 中抽出 engine 字段并严格解析。

    保留 engine 的既有类型化错误映射；OCR 的 parser 同时需要已校验引擎，
    才能验证该引擎专属的模型和设备选项。非 OCR 的 engine 仍在路由处拒绝。
    """
    pipeline = payload.get("pipeline")
    if not isinstance(pipeline, dict) or "engine" not in pipeline:
        return payload, None
    engine = parse_wire_engine(pipeline.pop("engine"))
    if pipeline.get("pipeline_id") == "OCR":
        pipeline["engine"] = engine.value
    return payload, engine


class _PdfUnavailable(Exception):
    """Raised when the supervisor was built without a PDF adapter."""


class _PdfBadRequest(Exception):
    """Raised when a PDF route receives an unparseable/invalid body."""


@asynccontextmanager
async def _request_cancellation(request: Request):
    # The body has been consumed. Observe its peer until the work in the
    # thread reaches its own commit/admission fence.
    if await request.is_disconnected():
        raise ValueError("请求已取消。")
    cancelled = threading.Event()

    async def watch_disconnect() -> None:
        while (await request.receive())["type"] != "http.disconnect":
            pass
        cancelled.set()

    watcher = asyncio.create_task(watch_disconnect())
    try:
        yield cancelled.is_set
    finally:
        cancelled.set()
        watcher.cancel()
        with suppress(asyncio.CancelledError):
            await watcher


def create_app(
    module: SupervisorModule,
    session_token: str,
    *,
    runtime_status_provider: Callable[[str, str], dict[str, Any]] | None = None,
) -> FastAPI:
    """Build a FastAPI app bound to ``module`` guarded by ``session_token``."""
    instance_id = module.options.instance_id
    status_provider = runtime_status_provider or runtime_status_from_environment
    # 每个 app 实例复用同一个 resolver：探针缓存按引擎状态显式失效，
    # 而不是每个请求重建。
    engine_resolver = getattr(module, "engine_resolver", None)
    pdf_write_locks: WeakValueDictionary[str, asyncio.Lock] = WeakValueDictionary()
    pdf_writes: set[asyncio.Future[object]] = set()

    warm_requested = asyncio.Event()

    @asynccontextmanager
    async def lifespan(_app: FastAPI) -> AsyncIterator[None]:
        stop = asyncio.Event()

        async def warm_models() -> None:
            while not stop.is_set():
                await warm_requested.wait()
                warm_requested.clear()
                if not stop.is_set():
                    await asyncio.to_thread(module.warm_resident_models, stop.is_set)

        async def sweep(pool: ThreadPoolExecutor) -> None:
            loop = asyncio.get_running_loop()
            interval = module.options.retention_sweep_interval_seconds
            deadline = loop.time() + interval
            while not stop.is_set():
                try:
                    async with asyncio.timeout_at(deadline):
                        await stop.wait()
                except TimeoutError:
                    if stop.is_set():
                        return
                    # One pass covers all elapsed ticks. Disk I/O can delay a
                    # pass, but it never shifts the next scheduled deadline.
                    missed = max(0, (loop.time() - deadline) // interval)
                    deadline += (missed + 1) * interval
                    await loop.run_in_executor(pool, module.purge_expired_jobs)

        with ThreadPoolExecutor(
            max_workers=1, thread_name_prefix="sup-retention"
        ) as pool:
            cleanup = asyncio.create_task(sweep(pool))
            warm_requested.set()
            warmup = asyncio.create_task(warm_models())
            try:
                yield
            finally:
                stop.set()
                warm_requested.set()
                # The host stops the worker and closes staging after lifespan exits.
                if pdf_writes:
                    await asyncio.wait(pdf_writes)
                await asyncio.gather(cleanup, warmup)

    app = FastAPI(
        title="VibeOCR Inference Supervisor", version="2.0.0", lifespan=lifespan
    )

    @app.middleware("http")
    async def _guard(request: Request, call_next):  # type: ignore[no-untyped-def]
        path = request.url.path
        client_host = request.client.host if request.client else None
        loop = check_loopback(client_host, instance_id=instance_id)
        if not loop.ok:
            return _error_response(loop.error.code, instance_id)  # type: ignore[arg-type]
        if not is_bootstrap_path(path):
            auth = check_bearer_token(
                request.headers.get("authorization"),
                session_token,
                instance_id=instance_id,
            )
            if not auth.ok:
                return _error_response(auth.error.code, instance_id)  # type: ignore[arg-type]
        return await call_next(request)

    # ------------------------------------------------------------------
    # Health
    # ------------------------------------------------------------------

    @app.get("/v2/health", response_model=wire.Health)
    async def health() -> dict[str, Any]:
        return {
            "schema_version": SCHEMA_VERSION,
            "instance_id": instance_id,
            "protocol_version": 2,
            "ready": not module.shutdown,
            "draining": module.draining,
            "capabilities": list(ALL_CAPABILITIES),
            "capability_descriptors": _capability_descriptors(
                await asyncio.to_thread(_engine_catalog_for, module),
                await asyncio.to_thread(_recognition_mode_catalog_for, module),
            ),
        }

    @app.post("/v2/jobs", response_model=wire.JobRef)
    async def submit_job(request: Request) -> JsonResult:
        """Submit one strict logical job manifest plus named attachments."""
        content_type = request.headers.get("content-type", "")
        if content_type.partition(";")[0].strip().lower() != "multipart/form-data":
            return _error_response(
                ErrorCode.VALIDATION_ERROR,
                instance_id,
                detail={"field": "content-type"},
            )
        form = None
        try:
            parser = JobUploadParser(request, module.stager)
            form = await parser.parse()
            raw_manifest = form.get("manifest")
            if len(form.getlist("manifest")) != 1 or not isinstance(raw_manifest, str):
                raise ValueError("manifest must be a JSON form field")
            payload = json.loads(raw_manifest)
            if not isinstance(payload, dict):
                raise ValueError("manifest must be a JSON object")
            payload, engine = _extract_engine_selection(payload)
            manifest = parse_submit_request(payload)
            pipeline = manifest.pipeline
            if pipeline is not None and pipeline.pipeline_id == "OCR":
                # 显式 engine：先验 pipeline 合法性，再验可用性；
                # 缺省 engine：同样 fail closed 地校验默认引擎可用性。
                if engine is not None:
                    ensure_engine_valid_for_pipeline(engine, pipeline.pipeline_id)
                if engine_resolver is not None:
                    engine_resolver.validate(engine)
                effective_engine = (
                    engine
                    if engine is not None
                    else (
                        engine_resolver.registry.default_engine
                        if engine_resolver is not None
                        else OcrEngine.PADDLEOCR
                    )
                )
                module.recognition_mode_registry.resolve_execution_fields(
                    pipeline_id=pipeline.pipeline_id,
                    engine=effective_engine.value,
                )
                # 缺省 engine 在提交 seam 解析为 effective 默认（paddleocr）
                # 并写回 manifest：提交期冻结与门禁（Paddle 快照、settings
                # download sources、设备/选项校验）与显式 engine 完全一致，
                # 执行期不再重新解析选项。
                manifest = replace(
                    manifest, pipeline=replace(pipeline, engine=effective_engine)
                )
            elif engine is not None:
                # engine 来自 pipeline dict，理论上 pipeline 一定存在；
                # 防御性兜底仍然显式拒绝而不是静默丢弃。
                raise OcrEngineError(
                    ErrorCode.OCR_ENGINE_NOT_VALID_FOR_PIPELINE,
                    reason_code="engine_only_valid_for_ocr_pipeline",
                    engine=engine.value,
                )
            elif pipeline is not None:
                module.recognition_mode_registry.resolve_execution_fields(
                    pipeline_id=pipeline.pipeline_id,
                    engine=None,
                )
            if pipeline is not None and pipeline.pipeline_id == "MinerU":
                config = resolve_mineru_config(pipeline)
                from vibeocr.runtime.recognition.mineru_readiness import require_ready

                require_ready(config.tier)
                manifest = replace(
                    manifest, pipeline=replace(pipeline, options={}, mineru=config)
                )
            expected = {
                str(item.source["attachment"])
                for item in manifest.items
                if item.source.get("type") == "upload.v1"
            }
            attachments = await parser.attachments(form, expected)
            async with _request_cancellation(request) as cancelled:
                ref = await asyncio.to_thread(
                    module.submit_request, manifest, attachments, cancelled=cancelled
                )
        except ClientDisconnect:
            return _error_response(ErrorCode.CANCELLED, instance_id)
        except MultiPartException:
            return _error_response(
                ErrorCode.VALIDATION_ERROR,
                instance_id,
                detail={"reason": "invalid multipart form"},
            )
        except MineruConfigError as exc:
            # reason_code 同值补充：客户端按稳定 reason 键消费产品损坏等语义。
            return _error_response(
                exc.code,
                instance_id,
                detail={"reason": exc.reason, "reason_code": exc.reason},
            )
        except RecognitionModeError as exc:
            return _recognition_mode_error_response(exc, instance_id)
        except OcrEngineError as exc:
            return _engine_error_response(exc, instance_id)
        except StagingQuotaError as exc:
            return _error_response(
                ErrorCode.QUOTA_EXCEEDED,
                instance_id,
                detail={"reason": str(exc)},
            )
        except (ValueError, TypeError, json.JSONDecodeError) as exc:
            return _error_response(
                ErrorCode.VALIDATION_ERROR,
                instance_id,
                detail={"reason": str(exc)},
            )
        except ShutdownRequested:
            return _error_response(ErrorCode.SUPERVISOR_DRAINING, instance_id)
        except RuntimeLockTimeout:
            return _error_response(ErrorCode.SUPERVISOR_DRAINING, instance_id)
        except OSError as exc:
            return _error_response(
                ErrorCode.INTERNAL_ERROR,
                instance_id,
                detail={"reason": "upload_io_error", "errno": exc.errno},
            )
        finally:
            if form is not None:
                await form.close()
        return ref.to_payload()

    @app.get("/v2/jobs/{job_id}/observe", response_model=wire.JobUpdate)
    async def observe_job(job_id: str, after_sequence: int = 0) -> JsonResult:
        try:
            update = await asyncio.to_thread(module.observe, job_id, after_sequence)
            return update.to_payload()
        except JobNotFoundError:
            return _error_response(ErrorCode.JOB_NOT_FOUND, instance_id, job_id=job_id)
        except ValueError as exc:
            return _error_response(
                ErrorCode.VALIDATION_ERROR,
                instance_id,
                detail={"reason": str(exc)},
                job_id=job_id,
            )

    @app.get(
        "/v2/jobs/{job_id}/items/{item_id}/assets/{asset_id}",
    )
    async def get_job_item_asset(job_id: str, item_id: str, asset_id: str) -> Response:
        """读取一条已完成结果的图像资产（PNG 字节，opaque 引用）。

        权威链见 ``SupervisorModule.resolve_result_asset``：job 存在、item
        SUCCEEDED、asset id 出现在该 item 结果 content_list、文件位于本
        job staging 目录固定 results/ 子目录。复用全局 Bearer+loopback
        guard；不暴露任何本地路径。
        """
        from vibeocr.runtime.recognition.result_assets import is_safe_asset_id

        if not (is_safe_asset_id(item_id) and is_safe_asset_id(asset_id)):
            return _error_response(
                ErrorCode.VALIDATION_ERROR,
                instance_id,
                detail={"reason": "invalid item or asset id"},
                job_id=job_id,
            )
        try:
            resolved = await asyncio.to_thread(
                module.resolve_result_asset, job_id, item_id, asset_id
            )
        except JobNotFoundError:
            return _error_response(ErrorCode.JOB_NOT_FOUND, instance_id, job_id=job_id)
        except Exception:
            return _error_response(ErrorCode.INTERNAL_ERROR, instance_id, job_id=job_id)
        if resolved is None:
            return _error_response(
                ErrorCode.RESOURCE_NOT_FOUND,
                instance_id,
                detail={"reason": "result asset not found"},
                job_id=job_id,
            )
        data, media_type = resolved
        return Response(content=data, media_type=media_type)

    @app.post("/v2/jobs/command", response_model=wire.CommandResult)
    async def command_job(request: Request) -> JsonResult:
        try:
            body = await request.json()
            command = parse_job_command(body)
            if command.kind is JobCommandKind.CANCEL:
                mode = await asyncio.to_thread(module.request_cancel, command.job_id)
                return {
                    "schema_version": SCHEMA_VERSION,
                    "instance_id": instance_id,
                    "command_id": command.command_id,
                    "kind": command.kind.value,
                    "cancel_mode": mode.value,
                    "job_ref": None,
                }
            if command.kind is JobCommandKind.RETRY:
                async with _request_cancellation(request) as cancelled:
                    ref = await asyncio.to_thread(
                        module.retry, command.job_id, cancelled=cancelled
                    )
                return {
                    "schema_version": SCHEMA_VERSION,
                    "instance_id": instance_id,
                    "command_id": command.command_id,
                    "kind": command.kind.value,
                    "cancel_mode": None,
                    "job_ref": ref.to_payload(),
                }
            try:
                await asyncio.to_thread(module.delete, command.job_id)
            except OSError:
                return _error_response(ErrorCode.INTERNAL_ERROR, instance_id)
            return {
                "schema_version": SCHEMA_VERSION,
                "instance_id": instance_id,
                "command_id": command.command_id,
                "kind": command.kind.value,
                "cancel_mode": None,
                "job_ref": None,
            }
        except JobNotFoundError:
            return _error_response(ErrorCode.JOB_NOT_FOUND, instance_id)
        except InputExpiredError as exc:
            return _error_response(
                ErrorCode.INPUT_EXPIRED,
                instance_id,
                detail={"reason": str(exc)},
            )
        except ShutdownRequested:
            return _error_response(ErrorCode.JOB_NOT_CANCELLABLE, instance_id)
        except RuntimeLockTimeout:
            return _error_response(ErrorCode.SUPERVISOR_DRAINING, instance_id)
        except (ValueError, TypeError) as exc:
            return _error_response(
                ErrorCode.VALIDATION_ERROR,
                instance_id,
                detail={"reason": str(exc)},
            )

    # ------------------------------------------------------------------
    # Runtime / settings
    # ------------------------------------------------------------------

    @app.get("/v2/runtime/status", response_model=wire.RuntimeStatusSnapshot)
    async def runtime_status() -> dict[str, Any]:
        service_state = "degraded" if module.draining or module.shutdown else "ready"
        return status_provider(instance_id, service_state)

    @app.get("/v2/runtime/residency", response_model=wire.ResidencyStatus)
    async def residency() -> dict[str, Any]:
        return await asyncio.to_thread(module.residency_payload)

    @app.post("/v2/runtime/release", response_model=wire.ResidencyStatus)
    async def release_runtime(request: Request) -> JsonResult:
        from vibeocr.runtime.recognition.worker_idle import WorkerBusyError

        try:
            body = _strict_wire_payload(
                await request.json(),
                wire.RuntimeReleaseRequest,
            )
        except (ValueError, TypeError):
            return _error_response(ErrorCode.VALIDATION_ERROR, instance_id)
        pipeline = body.get("pipeline")
        recognition_mode = body.get("recognition_mode")
        try:
            status = await asyncio.to_thread(
                module.release_idle,
                pipeline,
                recognition_mode=recognition_mode,
            )
        except WorkerBusyError:
            return _error_response(
                ErrorCode.RUNTIME_BUSY,
                instance_id,
                detail={"reason": "worker_protected_by_accepted_work"},
            )
        except RecognitionModeError as exc:
            return _recognition_mode_error_response(exc, instance_id)
        return module.recognition_mode_registry.annotate_residency_payload(
            status.to_payload()
        )

    @app.post("/v2/runtime/preload", response_model=wire.ResidencyStatus)
    async def preload_runtime(request: Request) -> JsonResult:
        try:
            body = _strict_wire_payload(
                await request.json(),
                wire.RuntimePreloadRequest,
            )
        except (ValueError, TypeError):
            return _error_response(ErrorCode.VALIDATION_ERROR, instance_id)
        raw_pipelines = body["pipelines"]
        raw_recognition_modes = body.get("recognition_modes")
        if (
            not isinstance(raw_pipelines, list)
            or not raw_pipelines
            or any(not isinstance(name, str) for name in raw_pipelines)
        ):
            return _error_response(
                ErrorCode.VALIDATION_ERROR,
                instance_id,
                detail={"reason": "pipelines must be a non-empty string list"},
            )
        from vibeocr.runtime.recognition.pipeline_contracts import OCRPipeline

        known = {pipeline.value for pipeline in OCRPipeline}
        unknown = [name for name in raw_pipelines if name not in known]
        if unknown:
            return _error_response(
                ErrorCode.VALIDATION_ERROR,
                instance_id,
                detail={"reason": f"unknown pipelines: {', '.join(unknown)}"},
            )
        pipelines = tuple(dict.fromkeys(raw_pipelines))
        recognition_modes = (
            tuple(dict.fromkeys(raw_recognition_modes))
            if raw_recognition_modes is not None
            else None
        )
        try:
            from vibeocr.runtime.recognition.paddle_onnx import request_snapshot

            async with _request_cancellation(request) as cancelled:
                with request_snapshot(None, cancelled=cancelled):
                    status = await asyncio.to_thread(
                        module.preload,
                        pipelines,
                        recognition_modes=recognition_modes,
                    )
        except MineruConfigError as exc:
            # reason_code 同值补充：客户端按稳定 reason 键消费产品损坏等语义。
            return _error_response(
                exc.code,
                instance_id,
                detail={"reason": exc.reason, "reason_code": exc.reason},
            )
        except RuntimeLockTimeout as exc:
            return _error_response(
                ErrorCode.RUNTIME_BUSY,
                instance_id,
                detail={"reason": str(exc)},
                retry_after=1,
            )
        except RecognitionModeError as exc:
            return _recognition_mode_error_response(exc, instance_id)
        except OcrEngineError as exc:
            return _engine_error_response(exc, instance_id)
        except Exception as exc:
            return _error_response(
                ErrorCode.INTERNAL_ERROR,
                instance_id,
                detail={"reason": str(exc)},
            )
        return module.recognition_mode_registry.annotate_residency_payload(
            status.to_payload()
        )

    @app.get("/v2/settings", response_model=wire.SettingsSnapshot)
    async def get_settings() -> dict[str, Any]:
        payload = module.settings().to_payload()
        # 回显解析后的已提交默认（缺键注入兼容 paddle_text，历史 rapid
        # 值在解析 seam 迁移到对应 Paddle 模式）；无法解析的持久值原样
        # 回显，由客户端按目录标记并修复。校验只在保存 seam。
        extra = payload.get("extra")
        if isinstance(extra, dict):
            try:
                resolved = resolve_default_recognition_mode(
                    extra, module.recognition_mode_registry, require_available=False
                )
                payload["extra"] = {
                    **extra,
                    DEFAULT_RECOGNITION_MODE_EXTRA_KEY: resolved.value,
                }
            except RecognitionModeError:
                pass
        return payload

    @app.put("/v2/settings", response_model=wire.SettingsSnapshot)
    async def put_settings(request: Request) -> JsonResult:
        try:
            body = _strict_wire_payload(
                await request.json(),
                wire.SettingsSnapshot,
            )
        except (ValueError, TypeError):
            return _error_response(ErrorCode.VALIDATION_ERROR, instance_id)
        try:
            residency = body.get("residency", {})
            if not isinstance(residency, dict):
                raise ValueError("residency must be an object")
            default_ttl = int(residency.get("default_ttl_seconds", 300))
            if default_ttl < 0:
                raise ValueError("default_ttl_seconds must be >= 0")
            raw_pipelines = residency.get("pipelines", [])
            if not isinstance(raw_pipelines, list):
                raise ValueError("pipelines must be an array")
            pipelines = tuple(parse_pipeline_spec(p) for p in raw_pipelines)
            extra = body.get("extra", {})
            if not isinstance(extra, dict):
                raise ValueError("extra must be an object")
            # default_recognition_mode 的严格校验统一在 module.update_settings
            # （单一权威 seam），RecognitionModeError 在下方统一映射。
            # download_source_ids 持久化用户默认偏好：只存显式选择，
            # 未知 id/同 kind 多选 fail closed（RuntimeSelectionError 映射
            # 到 DOWNLOAD_SOURCE_UNKNOWN / VALIDATION_ERROR）。
            raw_sources = body.get("download_source_ids")
            source_ids = (
                normalize_download_source_ids(raw_sources) if raw_sources else ()
            )
            current = module.settings()
            snapshot = SettingsSnapshot(
                revision=body.get("revision", 0),
                recognition_device=body.get(
                    "recognition_device", current.recognition_device
                ),
                default_ttl_seconds=default_ttl,
                paddle_idle_seconds=body.get(
                    "paddle_idle_seconds", current.paddle_idle_seconds
                ),
                mineru_idle_seconds=body.get(
                    "mineru_idle_seconds", current.mineru_idle_seconds
                ),
                pipelines=pipelines,
                extra=extra,
                download_source_ids=source_ids,
            )
            prepared = await asyncio.to_thread(
                module.prepare_recognition_device, snapshot
            )
            async with _request_cancellation(request) as cancelled:
                committed = await asyncio.to_thread(
                    module.update_settings,
                    snapshot,
                    prepared=prepared,
                    cancelled=cancelled,
                )
                if committed.paddle_idle_seconds == 0 and (
                    current.paddle_idle_seconds != 0
                    or current.recognition_device != committed.recognition_device
                    or current.download_source_ids != committed.download_source_ids
                ):
                    warm_requested.set()
                return committed.to_payload()
        except RuntimeSettingsStoreError as exc:
            return _error_response(
                ErrorCode.VALIDATION_ERROR, instance_id, detail={"reason": str(exc)}
            )
        except RuntimeSelectionError as exc:
            return _error_response(exc.code, instance_id, detail={"reason": exc.reason})
        except RecognitionModeError as exc:
            return _recognition_mode_error_response(exc, instance_id)
        except (TypeError, ValueError) as exc:
            return _error_response(
                ErrorCode.VALIDATION_ERROR,
                instance_id,
                detail={"reason": str(exc)},
            )

    # ------------------------------------------------------------------
    # Export (plan §4.1 — bounded export capability)
    # ------------------------------------------------------------------

    def run_table_edit(
        data: bytes, cancelled: Callable[[], bool], *, schema: type
    ) -> JsonResult:
        from vibeocr.runtime.documents.tables.reducer import edit_table_cell_snapshot

        try:
            if cancelled():
                return _error_response(ErrorCode.CANCELLED, instance_id)
            body = _strict_wire_payload(json.loads(data), schema)
            return edit_table_cell_snapshot(body)
        except (KeyError, TypeError, ValueError, RecursionError):
            return _error_response(
                ErrorCode.VALIDATION_ERROR,
                instance_id,
                detail={"reason": "invalid_table_cell_edit"},
            )

    document_slots = asyncio.Semaphore(2)

    def run_export(data: bytes, cancelled: Callable[[], bool]) -> JsonResult:
        from vibeocr.runtime.documents.export import (
            parse_export_request,
            resolve_export_images,
            write_export,
        )
        from vibeocr.runtime.documents.export_service import (
            ExportCancelled,
            ExportImageReport,
            ExportService,
            ExportTargetExists,
            XlsxCellTextTooLong,
            XlsxTableRequired,
        )

        try:
            req = parse_export_request(
                _strict_wire_payload(json.loads(data), wire.ExportRequest)
            )
        except (KeyError, ValueError, TypeError, RecursionError):
            return _error_response(
                ErrorCode.VALIDATION_ERROR,
                instance_id,
                detail={"reason": "invalid export request"},
            )
        try:
            ExportService.check_target(req.output_path, req.format, req.overwrite)
            images, images_missing = resolve_export_images(
                req.raw_blocks, module.resolve_result_asset
            )
            if req.format in {"txt", "xlsx", "xlsx_numeric"}:
                images_missing += len(images)
            image_report = ExportImageReport(images_missing)
            bytes_written = write_export(
                req, images=images, cancelled=cancelled, image_report=image_report
            )
        except ExportTargetExists:
            return _error_response(
                ErrorCode.VALIDATION_ERROR,
                instance_id,
                detail={"reason": "target_exists", "reason_code": "target_exists"},
            )
        except XlsxTableRequired:
            return _error_response(
                ErrorCode.VALIDATION_ERROR,
                instance_id,
                detail={"reason": "xlsx_table_required"},
            )
        except XlsxCellTextTooLong:
            return _error_response(
                ErrorCode.VALIDATION_ERROR,
                instance_id,
                detail={
                    "reason": "xlsx_cell_text_too_long",
                    "max_length": XlsxCellTextTooLong.MAX_LENGTH,
                },
            )
        except ExportCancelled:
            return _error_response(ErrorCode.CANCELLED, instance_id)
        except Exception as exc:
            # 序列化库的异常文本可能携带 OCR 原文，仅报告异常类型和系统错误号。
            detail: dict[str, str | int] = {
                "reason": "export_failed",
                "error_type": type(exc).__name__,
            }
            if isinstance(exc, OSError) and exc.errno is not None:
                detail["errno"] = exc.errno
            return _error_response(ErrorCode.INTERNAL_ERROR, instance_id, detail=detail)
        return {
            "schema_version": SCHEMA_VERSION,
            "instance_id": instance_id,
            "output_path": str(req.output_path),
            "bytes_written": bytes_written,
            "incomplete": image_report.missing > 0,
            "images_missing": image_report.missing,
        }

    async def run_document_request(
        request: Request, operation: Callable[[bytes, Callable[[], bool]], JsonResult]
    ) -> JsonResult:
        await document_slots.acquire()
        worker = None
        try:
            data = await request.body()
            async with _request_cancellation(request) as cancelled:
                worker = asyncio.get_running_loop().run_in_executor(
                    None, operation, data, cancelled
                )
                # HTTP 等待取消时写盘线程仍可能持有文件；只在线程实际退出时归还配额。
                worker.add_done_callback(lambda _: document_slots.release())
                return await asyncio.shield(worker)
        except (ClientDisconnect, ValueError):
            return _error_response(ErrorCode.CANCELLED, instance_id)
        finally:
            if worker is None:
                document_slots.release()

    @app.post("/v2/export", response_model=wire.ExportResponse)
    async def export_ocr(request: Request) -> JsonResult:
        return await run_document_request(request, run_export)

    @app.post("/v2/ocr/table-cell", response_model=wire.TableCellEditResponse)
    async def edit_ocr_table_cell(request: Request) -> JsonResult:
        return await run_document_request(
            request, partial(run_table_edit, schema=wire.TableCellEditRequest)
        )

    @app.post("/v2/ocr/table-cells", response_model=wire.TableCellEditResponse)
    async def edit_ocr_table_cells(request: Request) -> JsonResult:
        return await run_document_request(
            request, partial(run_table_edit, schema=wire.TableRangeEditRequest)
        )

    # ------------------------------------------------------------------
    # PDF session operations (plan §6 — bounded proxy to PDF child)
    # The supervisor owns the PDF child process via ``module.pdf_adapter``;
    # these endpoints proxy the full PdfBackendClient surface so the UI
    # never talks to the PDF child directly. DTOs come from
    # ``vibeocr.runtime.documents.wire_schemas`` (shared with the legacy client) so the
    # GUI-side transport swap is a drop-in.
    # ------------------------------------------------------------------

    def _pdf_adapter() -> Any:
        """Return the PDF adapter or raise to produce a 503 error response."""
        adapter = module.pdf_adapter
        if adapter is None:
            raise _PdfUnavailable()
        return adapter

    async def _pdf_write[**P, T](
        operation: Callable[Concatenate[str, P], T],
        session_id: str,
        /,
        *args: P.args,
        **kwargs: P.kwargs,
    ) -> T:
        lock = pdf_write_locks.setdefault(session_id, asyncio.Lock())
        await lock.acquire()
        task = asyncio.create_task(
            asyncio.to_thread(operation, session_id, *args, **kwargs)
        )
        pdf_writes.add(task)

        def finish(completed: asyncio.Future[object]) -> None:
            lock.release()
            pdf_writes.discard(completed)
            if not completed.cancelled():
                completed.exception()

        task.add_done_callback(finish)
        # The transaction keeps its turn even when its HTTP task is cancelled.
        return await asyncio.shield(task)

    async def _pdf_body(request: Request, schema: type) -> dict[str, Any]:
        try:
            body = await request.json()
        except Exception as e:
            raise _PdfBadRequest(str(e)) from e
        try:
            payload = _strict_wire_payload(body, schema)
            if schema in (
                wire.AddTextLayerRequest,
                wire.BatchAddTextLayerRequest,
                wire.RewriteTextLayerRequest,
            ):
                from vibeocr.runtime.documents.text_layer_policy import (
                    require_line_geometry,
                )

                if schema is wire.RewriteTextLayerRequest:
                    require_line_geometry(payload)
                else:
                    for page in payload.get("pages", [payload]):
                        require_line_geometry(page["ocr_result"])
            return payload
        except ValueError as exc:
            raise _PdfBadRequest(str(exc)) from exc

    def _pdf_response(payload: Any) -> dict[str, Any]:
        """Serialise a pydantic DTO (or pass through a dict) with envelope."""
        if hasattr(payload, "model_dump"):
            data = payload.model_dump(mode="json")
        elif isinstance(payload, dict):
            data = payload
        else:
            data = {"value": payload}
        return {"schema_version": SCHEMA_VERSION, "instance_id": instance_id, **data}

    def _pdf_error(exc: Exception) -> JSONResponse:
        if isinstance(exc, _PdfUnavailable):
            return _error_response(
                ErrorCode.INTERNAL_ERROR,
                instance_id,
                detail={"reason": "pdf_adapter not configured"},
            )
        if isinstance(exc, _PdfBadRequest):
            return _error_response(
                ErrorCode.VALIDATION_ERROR, instance_id, detail={"reason": str(exc)}
            )
        from vibeocr.runtime.documents.pdf_backend_client import PdfBackendError

        if isinstance(exc, PdfBackendError) and exc.save_outcome is not None:
            return _error_response(
                ErrorCode.INTERNAL_ERROR, instance_id, detail=exc.save_outcome
            )
        backend_status = getattr(exc, "status", None)
        if isinstance(backend_status, int) and 400 <= backend_status < 500:
            # 后端 4xx 逐状态归类；未覆盖状态（如 409 session closing）无通用
            # registry 码，保守 INTERNAL_ERROR，不得误报为可修正的参数错误。
            if backend_status == 404:
                code = ErrorCode.RESOURCE_NOT_FOUND
            elif backend_status in (400, 422):
                code = ErrorCode.VALIDATION_ERROR
            else:
                code = ErrorCode.INTERNAL_ERROR
            return _error_response(code, instance_id, detail={"reason": str(exc)})
        return _error_response(
            ErrorCode.INTERNAL_ERROR, instance_id, detail={"error": str(exc)}
        )

    @app.post("/v2/pdf/from_images")
    async def create_image_pdf(request: Request) -> Response:
        from vibeocr.runtime.documents.wire_schemas import ImagePdfError

        try:
            body = await _pdf_body(request, wire.ImagePdfRequest)
            data = await asyncio.to_thread(
                _pdf_adapter().create_image_pdf, body["paths"]
            )
            return Response(content=data, media_type="application/pdf")
        except _PdfBadRequest:
            return _error_response(ErrorCode.VALIDATION_ERROR, instance_id)
        except ImagePdfError as exc:
            if exc.reason_code == "image_pdf_busy":
                return _error_response(
                    ErrorCode.RUNTIME_BUSY,
                    instance_id,
                    detail={"reason_code": exc.reason_code},
                )
            return _error_response(
                ErrorCode.VALIDATION_ERROR,
                instance_id,
                detail={"reason_code": exc.reason_code, "position": exc.position},
            )
        except Exception:
            # 不将文件名、输入路径和底层异常发到桌面。
            return _error_response(ErrorCode.INTERNAL_ERROR, instance_id)

    @app.post("/v2/pdf/sessions/open", response_model=wire.PdfOpenResponse)
    async def pdf_open(request: Request) -> JsonResult:
        try:
            body = await _pdf_body(request, wire.OpenRequest)
            path = body.get("path", "")
            if not path:
                raise _PdfBadRequest("missing path")
            adapter = _pdf_adapter()
            result = await asyncio.to_thread(adapter.open_session, path)
            return _pdf_response(result)
        except Exception as exc:
            return _pdf_error(exc)

    @app.post(
        "/v2/pdf/sessions/{session_id}/close",
        response_model=wire.PdfClosedResponse,
    )
    async def pdf_close(session_id: str) -> JsonResult:
        try:
            await asyncio.to_thread(_pdf_adapter().close_session, session_id)
            return _pdf_response({"closed": True})
        except Exception as exc:
            return _pdf_error(exc)

    @app.post(
        "/v2/pdf/sessions/{session_id}/model",
        response_model=wire.PdfDocumentResponse,
    )
    async def pdf_model(session_id: str) -> JsonResult:
        try:
            model = await asyncio.to_thread(_pdf_adapter().get_model, session_id)
            return _pdf_response(model)
        except Exception as exc:
            return _pdf_error(exc)

    @app.post("/v2/pdf/sessions/{session_id}/load", response_model=None)
    async def pdf_load(session_id: str, request: Request) -> StreamResult:
        """Stream per-page detection (NDJSON, one ProgressEvent per line).

        Optional body (pdf.demand.v1, PdfDemandLoadRequest) selects the
        presence-only demand form: explicit pages use foreground admission
        unless prefetch is requested; omitted pages is the single automatic
        background stream. No body keeps the legacy full detection.
        """
        try:
            adapter = _pdf_adapter()
        except Exception as exc:
            return _pdf_error(exc)
        payload: dict[str, Any] | None = None
        if await request.body():
            try:
                payload = await _pdf_body(request, wire.PdfDemandLoadRequest)
            except Exception as exc:
                return _pdf_error(exc)

        def gen() -> Iterator[bytes]:
            try:
                stream = (
                    adapter.load_demand_stream(session_id, payload)
                    if payload is not None
                    else adapter.load_stream(session_id)
                )
                for event in stream:
                    yield event.model_dump_json().encode("utf-8") + b"\n"
            except Exception as exc:
                # Emit a typed error line so the client can raise rather than hang.
                err = ProgressEvent(phase=ProgressPhase.LOAD, message=f"error: {exc}")
                yield err.model_dump_json().encode("utf-8") + b"\n"

        return StreamingResponse(gen(), media_type="application/x-ndjson")

    @app.post("/v2/pdf/sessions/{session_id}/render_thumbnail")
    async def pdf_render_thumbnail(session_id: str, request: Request) -> Response:
        try:
            body = await _pdf_body(request, wire.RenderThumbnailRequest)
            page = int(body.get("page", 0))
            size = int(body.get("size", 160))
            read = body.get("read")
            if read is not None:
                payload = {"page": page, "size": size, "read": read}
                data = await asyncio.to_thread(
                    _pdf_adapter().render_thumbnail_demand, session_id, payload
                )
            else:
                data = await asyncio.to_thread(
                    _pdf_adapter().render_thumbnail, session_id, page, size
                )
            return Response(content=data, media_type="image/png")
        except Exception as exc:
            return _pdf_error(exc)

    @app.post("/v2/pdf/sessions/{session_id}/render_preview")
    async def pdf_render_preview(session_id: str, request: Request) -> Response:
        try:
            body = await _pdf_body(request, wire.RenderPreviewRequest)
            page = int(body.get("page", 0))
            dpi = int(body.get("dpi", 150))
            max_edge = body.get("max_edge")
            max_pixels = body.get("max_pixels")
            read = body.get("read")
            payload: dict[str, Any] = {"page": page, "dpi": dpi}
            if max_edge is not None:
                payload["max_edge"] = int(max_edge)
            if max_pixels is not None:
                payload["max_pixels"] = int(max_pixels)
            if read is not None:
                payload["read"] = read
            if read is not None or max_edge is not None or max_pixels is not None:
                data = await asyncio.to_thread(
                    _pdf_adapter().render_preview_demand, session_id, payload
                )
            else:
                data = await asyncio.to_thread(
                    _pdf_adapter().render_preview, session_id, page, dpi
                )
            return Response(content=data, media_type="image/png")
        except Exception as exc:
            return _pdf_error(exc)

    @app.get("/v2/pdf/sessions/{session_id}/render")
    async def pdf_render(session_id: str, request: Request) -> Response:
        """Render a page thumbnail via GET (quick-preview contract).

        The .NET ``InferenceHttpClient.RenderPdfPageAsync`` issues a GET to
        ``/v2/pdf/sessions/{id}/render?page=&size=`` for fast page previews.
        This delegates to the adapter's ``render_thumbnail`` (same pixels as
        the POST ``render_thumbnail`` route); the GET form is for callers that
        embed the URL directly (e.g. an image source).
        """
        try:
            page = int(request.query_params.get("page", 0))
            size = int(request.query_params.get("size", 160))
            data = await asyncio.to_thread(
                _pdf_adapter().render_thumbnail, session_id, page, size
            )
            return Response(content=data, media_type="image/png")
        except Exception as exc:
            return _pdf_error(exc)

    @app.post(
        "/v2/pdf/sessions/{session_id}/detect_text_layers",
        response_model=wire.PdfDetectResponse,
    )
    async def pdf_detect_text_layers(session_id: str, request: Request) -> JsonResult:
        try:
            body = await _pdf_body(request, wire.DetectTextLayersRequest)
            page = int(body.get("page", 0))
            result = await asyncio.to_thread(
                _pdf_adapter().detect_text_layers, session_id, page
            )
            return _pdf_response(result)
        except Exception as exc:
            return _pdf_error(exc)

    @app.post(
        "/v2/pdf/sessions/{session_id}/rotate",
        response_model=wire.PdfMutationResponse,
    )
    async def pdf_rotate(session_id: str, request: Request) -> JsonResult:
        try:
            body = await _pdf_body(request, wire.RotateRequest)
            pages = body.get("pages", [])
            angle = int(body.get("angle", 90))
            return _pdf_response(
                await _pdf_write(_pdf_adapter().rotate, session_id, pages, angle)
            )
        except Exception as exc:
            return _pdf_error(exc)

    @app.post(
        "/v2/pdf/sessions/{session_id}/delete_pages",
        response_model=wire.PdfMutationResponse,
    )
    async def pdf_delete_pages(session_id: str, request: Request) -> JsonResult:
        try:
            body = await _pdf_body(request, wire.DeletePagesRequest)
            pages = body.get("pages", [])
            return _pdf_response(
                await _pdf_write(_pdf_adapter().delete_pages, session_id, pages)
            )
        except Exception as exc:
            return _pdf_error(exc)

    @app.post(
        "/v2/pdf/sessions/{session_id}/insert_blank",
        response_model=wire.PdfMutationResponse,
    )
    async def pdf_insert_blank(session_id: str, request: Request) -> JsonResult:
        try:
            body = await _pdf_body(request, wire.InsertBlankRequest)
            after_index = int(body.get("after_index", -1))
            width = float(body.get("width", 612.0))
            height = float(body.get("height", 792.0))
            return _pdf_response(
                await _pdf_write(
                    _pdf_adapter().insert_blank, session_id, after_index, width, height
                )
            )
        except Exception as exc:
            return _pdf_error(exc)

    @app.post(
        "/v2/pdf/sessions/{session_id}/insert_from",
        response_model=wire.PdfMutationResponse,
    )
    async def pdf_insert_from(session_id: str, request: Request) -> JsonResult:
        try:
            body = await _pdf_body(request, wire.InsertFromRequest)
            source_path = body.get("source_path", "")
            after_index = int(body.get("after_index", -1))
            if not source_path:
                raise _PdfBadRequest("missing source_path")
            return _pdf_response(
                await _pdf_write(
                    _pdf_adapter().insert_from, session_id, source_path, after_index
                )
            )
        except Exception as exc:
            return _pdf_error(exc)

    @app.post(
        "/v2/pdf/sessions/{session_id}/move_page",
        response_model=wire.PdfMutationResponse,
    )
    async def pdf_move_page(session_id: str, request: Request) -> JsonResult:
        try:
            body = await _pdf_body(request, wire.MovePageRequest)
            from_index = int(body.get("from_index", -1))
            to_index = int(body.get("to_index", -1))
            return _pdf_response(
                await _pdf_write(
                    _pdf_adapter().move_page, session_id, from_index, to_index
                )
            )
        except Exception as exc:
            return _pdf_error(exc)

    @app.post(
        "/v2/pdf/sessions/{session_id}/reorder",
        response_model=wire.PdfMutationResponse,
    )
    async def pdf_reorder(session_id: str, request: Request) -> JsonResult:
        try:
            body = await _pdf_body(request, wire.ReorderRequest)
            new_order = body.get("new_order", [])
            return _pdf_response(
                await _pdf_write(_pdf_adapter().reorder, session_id, new_order)
            )
        except Exception as exc:
            return _pdf_error(exc)

    @app.post(
        "/v2/pdf/sessions/{session_id}/add_text_layer",
        response_model=wire.PdfMutationResponse,
    )
    async def pdf_add_text_layer(session_id: str, request: Request) -> JsonResult:
        try:
            body = await _pdf_body(request, wire.AddTextLayerRequest)
            page = int(body.get("page", 0))
            ocr_result = body.get("ocr_result", {})
            pdf_settings = body.get("pdf_settings")
            overwrite = bool(body.get("overwrite", False))
            return _pdf_response(
                await _pdf_write(
                    _pdf_adapter().add_text_layer,
                    session_id,
                    page,
                    ocr_result,
                    pdf_settings,
                    overwrite,
                )
            )
        except Exception as exc:
            return _pdf_error(exc)

    @app.post(
        "/v2/pdf/sessions/{session_id}/add_text_layer_batch",
        response_model=wire.PdfMutationResponse,
    )
    async def pdf_add_text_layer_batch(session_id: str, request: Request) -> JsonResult:
        try:
            body = await _pdf_body(request, wire.BatchAddTextLayerRequest)
            pages_data = body.get("pages", [])
            pdf_settings = body.get("pdf_settings")
            overwrite = bool(body.get("overwrite", False))
            save = bool(body.get("save", False))
            return _pdf_response(
                await _pdf_write(
                    _pdf_adapter().add_text_layer_batch,
                    session_id,
                    pages_data,
                    pdf_settings,
                    overwrite,
                    save,
                )
            )
        except Exception as exc:
            return _pdf_error(exc)

    @app.post(
        "/v2/pdf/sessions/{session_id}/rewrite_text_layer",
        response_model=wire.PdfMutationResponse,
    )
    async def pdf_rewrite_text_layer(session_id: str, request: Request) -> JsonResult:
        try:
            body = await _pdf_body(request, wire.RewriteTextLayerRequest)
            page = int(body.get("page", 0))
            text_blocks = body.get("text_blocks", [])
            preproc_angle = int(body.get("preproc_angle", 0))
            pdf_settings = body.get("pdf_settings")
            return _pdf_response(
                await _pdf_write(
                    _pdf_adapter().rewrite_text_layer,
                    session_id,
                    page,
                    text_blocks,
                    preproc_angle,
                    pdf_settings,
                )
            )
        except Exception as exc:
            return _pdf_error(exc)

    @app.post(
        "/v2/pdf/sessions/{session_id}/update_block_text",
        response_model=wire.PdfMutationResponse,
    )
    async def pdf_update_block_text(session_id: str, request: Request) -> JsonResult:
        try:
            body = await _pdf_body(request, wire.UpdateBlockTextRequest)
            page = int(body.get("page", 0))
            block_index = int(body.get("block_index", 0))
            new_text = body.get("new_text", "")
            expected_old_text = body.get("expected_old_text")
            pdf_settings = body.get("pdf_settings")
            return _pdf_response(
                await _pdf_write(
                    _pdf_adapter().update_block_text,
                    session_id,
                    page,
                    block_index,
                    new_text,
                    expected_old_text=expected_old_text,
                    pdf_settings=pdf_settings,
                )
            )
        except Exception as exc:
            return _pdf_error(exc)

    @app.post(
        "/v2/pdf/sessions/{session_id}/page_inspect",
        response_model=wire.PageInspectResponse,
    )
    async def pdf_page_inspect(session_id: str, request: Request) -> JsonResult:
        try:
            body = await _pdf_body(request, wire.PageInspectRequest)
            page = int(body.get("page", 0))
            read = body.get("read")
            if read is not None:
                payload = {"page": page, "read": read}
                result = await asyncio.to_thread(
                    _pdf_adapter().inspect_page_demand, session_id, payload
                )
            else:
                result = await asyncio.to_thread(
                    _pdf_adapter().page_inspect, session_id, page
                )
            return _pdf_response(result)
        except Exception as exc:
            return _pdf_error(exc)

    @app.post(
        "/v2/pdf/sessions/{session_id}/delete_text_layers",
        response_model=None,
    )
    async def pdf_delete_text_layers(session_id: str, request: Request) -> StreamResult:
        """Stream per-page text-layer deletion (NDJSON)."""
        try:
            body = await _pdf_body(request, wire.PageListRequest)
            pages = body.get("pages", [])
            adapter = _pdf_adapter()
        except Exception as exc:
            return _pdf_error(exc)

        def gen() -> Iterator[bytes]:
            try:
                for event in adapter.delete_text_layers_stream(session_id, pages):
                    yield event.model_dump_json().encode("utf-8") + b"\n"
            except Exception as exc:
                err = ProgressEvent(phase=ProgressPhase.DELETE, message=f"error: {exc}")
                yield err.model_dump_json().encode("utf-8") + b"\n"

        return StreamingResponse(gen(), media_type="application/x-ndjson")

    @app.post(
        "/v2/pdf/sessions/{session_id}/save",
        response_model=wire.PdfSaveResponse,
    )
    async def pdf_save(session_id: str, request: Request) -> JsonResult:
        try:
            body = await _pdf_body(request, wire.SaveRequest)
            path = body.get("path")
            pdf_settings = body.get("pdf_settings")
            rewrite_text_layers = bool(body.get("rewrite_text_layers", True))
            return _pdf_response(
                await _pdf_write(
                    _pdf_adapter().save,
                    session_id,
                    path,
                    pdf_settings,
                    rewrite_text_layers=rewrite_text_layers,
                    **{
                        key: body[key]
                        for key in (
                            "copy_export",
                            "overwrite",
                            "rebind_target",
                            "copy_pages",
                        )
                        if key in body
                    },
                )
            )
        except Exception as exc:
            return _pdf_error(exc)

    @app.post(
        "/v2/pdf/sessions/{session_id}/save_transactional",
        response_model=wire.PdfPathResponse,
    )
    async def pdf_save_transactional(session_id: str, request: Request) -> JsonResult:
        """Atomic save: write to a temp file in the target's parent dir, fsync,
        then ``Path.replace`` onto the target path. Returns ``{path}``.

        This is the transactional publish path required by plan §6 ("PDF 最终
        save 使用临时文件 + fsync/replace 的事务式发布") so a crash mid-save
        never overwrites the original with a half-written file.
        """
        try:
            body = await _pdf_body(request, wire.PdfPathRequest)
            path = body.get("path")
            if not path:
                return _error_response(
                    ErrorCode.VALIDATION_ERROR,
                    instance_id,
                    detail={"field": "path"},
                )
            saved = await _pdf_write(
                _pdf_adapter().save_transactional, session_id, path
            )
            return _pdf_response({"path": saved})
        except Exception as exc:
            return _pdf_error(exc)

    @app.post(
        "/v2/pdf/sessions/{session_id}/cancel",
        response_model=wire.PdfCancelledResponse,
    )
    async def pdf_cancel(session_id: str, request: Request) -> JsonResult:
        """Cancel: no body keeps the T1 write cancel_event; a PdfReadCancelRequest
        body only advances read watermarks (scope/all_reads, monotonic) and never
        touches write cancellation. The response ACKs cancelled=true.
        """
        try:
            if await request.body():
                body = await _pdf_body(request, wire.PdfReadCancelRequest)
                await asyncio.to_thread(
                    _pdf_adapter().cancel_reads,
                    session_id,
                    body["scope"],
                    int(body["before_epoch"]),
                )
                return _pdf_response({"cancelled": True})
            await asyncio.to_thread(_pdf_adapter().cancel, session_id)
            return _pdf_response({"cancelled": True})
        except Exception as exc:
            return _pdf_error(exc)

    @app.post(
        "/v2/pdf/sessions/{session_id}/reset_cancel",
        response_model=wire.PdfResetResponse,
    )
    async def pdf_reset_cancel(session_id: str) -> JsonResult:
        try:
            # 只清写 cancel_event；读水位只增不减。
            await asyncio.to_thread(_pdf_adapter().reset_cancel, session_id)
            return _pdf_response({"reset": True})
        except Exception as exc:
            return _pdf_error(exc)

    # ------------------------------------------------------------------
    # QR decode / generate (plan §4.1 — bounded QR capability)
    # ------------------------------------------------------------------

    @app.post("/v2/qrcode/decode", response_model=wire.QrDecodeResponse)
    async def qrcode_decode(request: Request) -> JsonResult:
        try:
            body = _strict_wire_payload(
                await request.json(),
                wire.QrDecodeRequest,
            )
        except (ValueError, TypeError):
            return _error_response(
                ErrorCode.VALIDATION_ERROR, instance_id, detail={"field": "image"}
            )
        import base64
        import io

        from PIL import Image as PILImage

        try:
            raw = base64.b64decode(body["image"])
            img = PILImage.open(io.BytesIO(raw))
        except Exception:
            return _error_response(
                ErrorCode.VALIDATION_ERROR,
                instance_id,
                detail={"reason": "invalid image"},
            )
        try:
            from vibeocr.runtime.codes.qrcode_decode_service import (
                QrcodeDecodeService,
            )

            svc = QrcodeDecodeService()
            items = svc.decode(img)
            # DecodedItem exposes {data, type, is_url}. Surface the real fields
            # (type = symbology like "QR"/"CODE128"; is_url = strict http(s)
            # check computed by the service). Keep `format` as a backwards-
            # compatible alias for `type`.
            codes = [
                {
                    "data": it.data,
                    "type": getattr(it, "type", None) or "QR",
                    "format": getattr(it, "type", None) or "QR",
                    "is_url": bool(getattr(it, "is_url", False)),
                }
                for it in items
            ]
        except Exception as exc:
            return _error_response(
                ErrorCode.INTERNAL_ERROR, instance_id, detail={"error": str(exc)}
            )
        return {
            "schema_version": SCHEMA_VERSION,
            "instance_id": instance_id,
            "codes": codes,
        }

    @app.post("/v2/qrcode/generate", response_model=wire.QrGenerateResponse)
    async def qrcode_generate(request: Request) -> JsonResult:
        try:
            body = _strict_wire_payload(
                await request.json(),
                wire.QrGenerateRequest,
            )
        except (ValueError, TypeError):
            return _error_response(
                ErrorCode.VALIDATION_ERROR, instance_id, detail={"field": "data"}
            )
        text = body["data"]
        fmt = body.get("format", "qr")
        options = body.get("options", {})
        import base64
        import io

        from barcode.errors import BarcodeNotFoundError

        try:
            from vibeocr.runtime.codes.qrcode_service import QrcodeService

            svc = QrcodeService()
            if fmt == "svg":
                payload = svc.generate_svg(text, options).encode("utf-8")
                media_type = "image/svg+xml"
            else:
                pil_img = svc.generate(text, options)
                buf = io.BytesIO()
                pil_img.save(buf, format="PNG")
                payload = buf.getvalue()
                media_type = "image/png"
            image_b64 = base64.b64encode(payload).decode("ascii")
        except (BarcodeNotFoundError, ValueError) as exc:
            # 未知条形码格式 / 非法颜色等是请求侧问题：返回 400 而不是 500，
            # 让前端能区分"用户输错了"与"服务内部故障"。
            return _error_response(
                ErrorCode.VALIDATION_ERROR,
                instance_id,
                detail={"reason": str(exc)},
            )
        except Exception as exc:
            return _error_response(
                ErrorCode.INTERNAL_ERROR, instance_id, detail={"error": str(exc)}
            )
        return {
            "schema_version": SCHEMA_VERSION,
            "instance_id": instance_id,
            "image": image_b64,
            "format": fmt,
            "media_type": media_type,
        }

    formal_openapi = json.loads(
        files("vibeocr.runtime_contracts")
        .joinpath("openapi.yaml")
        .read_text(encoding="utf-8")
    )

    for route in app.routes:
        if not isinstance(route, APIRoute) or not route.path.startswith("/v2/"):
            continue
        methods = route.methods or set()
        matches = [
            (method, OPERATION_IDS[(method, route.path)])
            for method in methods
            if (method, route.path) in OPERATION_IDS
        ]
        if len(matches) != 1:
            raise RuntimeError(
                f"formal Protocol operationId missing or ambiguous: "
                f"{sorted(methods)} {route.path}"
            )
        method, operation_id = matches[0]
        route.operation_id = operation_id
        route.openapi_extra = ROUTE_CONTRACTS[(method, route.path)]

    app.state.generated_openapi = get_openapi(
        title=formal_openapi["info"]["title"],
        version=formal_openapi["info"]["version"],
        openapi_version=formal_openapi["openapi"],
        description=formal_openapi["info"].get("description"),
        routes=app.routes,
    )

    def _formal_openapi() -> dict[str, Any]:
        return formal_openapi

    app.openapi_schema = formal_openapi
    app.openapi = _formal_openapi  # type: ignore[method-assign]
    return app


__all__ = ["create_app"]
