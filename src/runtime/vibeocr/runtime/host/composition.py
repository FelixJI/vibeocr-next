"""Composition root: assemble the SupervisorModule with its adapters.

In Phase 2 the only executor is a fake used by tests. Phase 4/5/6 will plug
the real Paddle/MinerU/PDF adapters here without changing the module or app
shape. The default staging directory is owned by the supervisor instance.
"""

from __future__ import annotations

import logging
import os
import tempfile
from collections.abc import Callable
from pathlib import Path
from typing import TYPE_CHECKING, Any

from vibeocr.runtime.environments.product_job_leases import ProductJobLeases
from vibeocr.runtime.environments.settings_store import RuntimeSettings
from vibeocr.runtime.host.bootstrap import (
    BootstrapHandle,
    generate_session_token,
    new_instance_id,
)
from vibeocr.runtime.jobs.module import Executor, SupervisorModule, SupervisorOptions
from vibeocr.runtime.jobs.staging import ManagedStaging

if TYPE_CHECKING:
    from vibeocr.runtime.jobs.registry import JobRecord
    from vibeocr.runtime.recognition.ocr_engines import (
        EngineDescriptor,
        OcrEngineRegistry,
        OcrEngineResolver,
    )
    from vibeocr.runtime.recognition.recognition_modes import RecognitionModeRegistry
    from vibeocr.runtime_contracts import CancelMode, ResidencyStatus


class _NullExecutor:
    """Default no-op executor used until real adapters are plugged.

    Real Phase 4/5/6 work replaces this; keeping a null default lets the
    bootstrap/app smoke tests run without OCR dependencies.
    """

    def execute(self, record, staged) -> None:  # type: ignore[no-untyped-def]
        # Immediately mark the job failed with a typed error: no backend.
        record.fail_execution("inference backend unavailable", event="no_backend")

    def cancel_mode_for(self, record: JobRecord) -> CancelMode:
        from vibeocr.runtime_contracts import CancelMode

        return CancelMode.COOPERATIVE

    def residency_status(self) -> ResidencyStatus:
        from vibeocr.runtime_contracts import ResidencyStatus

        return ResidencyStatus()

    def release_idle(self, pipeline: str | None = None) -> ResidencyStatus:
        from vibeocr.runtime_contracts import ResidencyStatus

        return ResidencyStatus()

    def preload(self, pipelines: tuple[str, ...]) -> ResidencyStatus:
        from vibeocr.runtime_contracts import ResidencyStatus

        del pipelines
        return ResidencyStatus()

    def configure_settings(self, snapshot) -> ResidencyStatus:  # type: ignore[no-untyped-def]
        from vibeocr.runtime_contracts import ResidencyStatus

        return ResidencyStatus(
            default_ttl_seconds=snapshot.default_ttl_seconds,
            pipelines=snapshot.pipelines,
        )

    def close(self) -> None:
        return


def _paddle_adapter_factory() -> Any:
    """惰性构建 Paddle adapter：导入 OCRService 延迟到首次使用。"""
    from vibeocr.runtime.recognition.paddle_process_adapter import (
        PaddleProcessAdapter,
        paddle_python,
    )

    python = paddle_python()
    if python is not None:
        return PaddleProcessAdapter(python)
    from vibeocr.runtime.recognition.ocr_service import OCRService
    from vibeocr.runtime.recognition.paddle_adapter import PaddlePipelineAdapter

    return PaddlePipelineAdapter(service=OCRService())


def _build_ocr_engine_registry(
    paddle_adapter_factory: Callable[[], Any],
) -> OcrEngineRegistry:
    """构建引擎 registry：windows / paddleocr 全部注册。

    目录探测来自实际探针（importability/语言包），未安装的稳定 id 以
    unavailable descriptor 占位。Paddle 以 LazyEngineHandle 注册，保持
    重依赖导入惰性；Paddle CPU/DirectML 随基础运行时离线提供。
    """
    from vibeocr.runtime.recognition.native_runtime import (
        prepare_windows_ocr_native_runtime,
    )
    from vibeocr.runtime.recognition.ocr_engines import (
        LazyEngineHandle,
        OcrEngineRegistry,
    )
    from vibeocr.runtime.recognition.windows_ocr_engine import WindowsMediaOcrEngine
    from vibeocr.runtime_contracts.dtos import OcrEngine

    prepare_windows_ocr_native_runtime()

    def paddle_descriptor() -> Any:
        from vibeocr.runtime.recognition.paddle_adapter import PaddlePipelineAdapter
        from vibeocr.runtime.recognition.paddle_process_adapter import (
            PaddleProcessAdapter,
            paddle_python,
        )

        if paddle_python() is not None:
            return PaddleProcessAdapter.probe_descriptor()
        return PaddlePipelineAdapter._probe_descriptor()

    return OcrEngineRegistry(
        [
            WindowsMediaOcrEngine(),
            LazyEngineHandle(
                engine_id=OcrEngine.PADDLEOCR,
                descriptor_probe=paddle_descriptor,
                factory=paddle_adapter_factory,
            ),
        ]
    )


def _build_paddle_executor(
    *,
    scheduler: Any = None,
    engine_registry: OcrEngineRegistry | None = None,
    engine_resolver: OcrEngineResolver | None = None,
    paddle_fallback: bool = True,
) -> Executor:
    """Construct the RECOGNITION executor backed by real OCR engines.

    The heavy model load is deferred: adapter factories are lazy, so the
    first ``recognize_many`` call (not import) pays the model-load cost.
    When ``engine_registry`` is provided the paddle adapter is wrapped in an
    :class:`OcrEngineRoutingAdapter`: plain-text ``OCR`` jobs route through
    the engine resolver (default paddleocr, fail closed), while every other
    Paddle pipeline keeps the direct adapter path.
    """
    from vibeocr.runtime.recognition.ocr_engine_router import OcrEngineRoutingAdapter
    from vibeocr.runtime.recognition.ocr_engines import OcrEngineResolver
    from vibeocr.runtime.recognition.paddle_executor import PaddleExecutor
    from vibeocr.runtime_contracts import OcrEngine

    # #270：原生 Paddle allocator（paddle.device.cuda.empty_cache）已随原生
    # 后端退役；PaddleExecutor 的 clear_cache 默认无操作，隔离 worker 自行
    # 释放 ORT 会话。

    adapter_factory: Any = _paddle_adapter_factory
    if engine_registry is not None:
        resolver = engine_resolver or OcrEngineResolver(registry=engine_registry)

        def routing_factory() -> Any:
            return OcrEngineRoutingAdapter(
                fallback_factory=(
                    lambda: engine_registry.get(OcrEngine.PADDLEOCR).instance()
                )
                if paddle_fallback
                else None,
                resolver=resolver,
            )

        adapter_factory = routing_factory
    return PaddleExecutor(
        adapter_factory=adapter_factory,
        scheduler=scheduler,
    )


def _paddle_mode_required_component(descriptor: EngineDescriptor) -> str | None:
    """#321：模式目录的组件提示从 descriptor 派生。

    READY 或产品闭包损坏（product_runtime_damaged）时不携带组件
    （损坏不得引导在线准备）；开发环境待准备保持统一配方提示，
    descriptor 已声明的组件优先。
    """
    from vibeocr.runtime.recognition.ocr_engines import (
        REASON_PRODUCT_RUNTIME_DAMAGED,
        EngineAvailability,
    )

    if descriptor.availability is EngineAvailability.READY:
        return None
    if descriptor.reason_code == REASON_PRODUCT_RUNTIME_DAMAGED:
        return None
    return descriptor.required_component or "paddleocr-ort-directml"


def _paddle_available() -> bool:
    """Return True if a Paddle ONNX backend is usable in this environment.

    #270：不再以 ``import paddle`` 原生探测；只在产品的 Paddle ONNX 运行时中
    的 ORT/进程探针算可用（隔离 worker / onnxruntime 导入）。
    """
    from vibeocr.runtime.recognition.ocr_engines import EngineAvailability
    from vibeocr.runtime.recognition.paddle_process_adapter import (
        PaddleProcessAdapter,
        paddle_python,
    )

    if paddle_python() is not None:
        return (
            PaddleProcessAdapter.probe_descriptor().availability
            is EngineAvailability.READY
        )
    from vibeocr.runtime.recognition.paddle_onnx import is_ort_environment

    if not is_ort_environment():
        return False
    try:
        __import__("onnxruntime")
    except Exception:
        return False
    return True


def _build_pdf_adapter() -> Any:
    """Construct a PdfProcessAdapter backed by the legacy PdfBackendClient.

    The child factory returns ``PdfBackendClient.instance()`` so the supervisor
    reuses the existing FastAPI PDF child process (``pdf_backend_process.py``)
    rather than reimplementing PyMuPDF. The supervisor becomes the sole owner
    of that child; the GUI no longer holds a ``PdfBackendClient`` reference.
    Import is lazy: the backend client pulls httpx + the process launcher, so
    we defer it to first use (see ``PdfProcessAdapter.ensure_started``).
    """
    from vibeocr.runtime.documents.adapter import PdfProcessAdapter

    def factory() -> Any:
        from vibeocr.runtime.documents.pdf_backend_client import PdfBackendClient

        return PdfBackendClient.instance()

    return PdfProcessAdapter(child_factory=factory)


class _MinerUServiceLifecycle:
    """Drives the mineru-api subprocess behind the MinerU singleton.

    ``MinerUService`` is a lazy singleton: its ``__init__`` blocks until the
    API is reachable, and ``shutdown()`` tears it down. The adapter's
    lifecycle seam calls these so the supervisor owns start/stop of the API
    subprocess exactly like it owns the Paddle model residency.
    """

    def __init__(self) -> None:
        import threading

        self._state_lock = threading.Lock()
        self._model_source = "modelscope"
        self._closed = False
        self._startup_cancel = threading.Event()

    def prepare_start(self) -> None:
        import threading

        with self._state_lock:
            if self._closed:
                raise RuntimeError("MinerU owner is closed")
            # A fresh Event binds cancellation to this generation; never clear an old close.
            self._startup_cancel = threading.Event()

    def cancel_start(self) -> None:
        with self._state_lock:
            self._closed = True
            self._startup_cancel.set()

    def set_model_sources(self, source_ids: tuple[str, ...]) -> None:
        from vibeocr.runtime.environments.runtime_selection import (
            model_source_environment,
        )

        with self._state_lock:
            self._model_source = model_source_environment(source_ids)[
                "MINERU_MODEL_SOURCE"
            ]

    def start(self) -> None:
        from vibeocr.runtime.recognition.mineru_service import MinerUService

        with self._state_lock:
            if self._closed:
                raise RuntimeError("MinerU owner is closed")
            cancel = self._startup_cancel
            model_source = self._model_source
        MinerUService.bind_owner(cancel, model_source=model_source)
        service = MinerUService()
        service._ensure_api_running()  # Singleton reuse must also restart after idle exit.

    def generation(self) -> int:
        from vibeocr.runtime.recognition.mineru_service import MinerUService

        return MinerUService._process_generation

    def owns_resources(self) -> bool:
        from vibeocr.runtime.recognition.mineru_service import MinerUService

        owner = self._startup_cancel
        with MinerUService._ownership_lock:
            return (
                MinerUService._api_owner is owner
                and (
                    MinerUService._api_process is not None
                    or MinerUService._job_guard is not None
                )
            ) or (
                MinerUService._prepare_owner is owner
                and (
                    MinerUService._prepare_process is not None
                    or MinerUService._prepare_guard is not None
                )
            )

    def stop(self) -> None:
        from vibeocr.runtime.recognition.mineru_service import MinerUService

        # Bypass lazy construction: stopping owned resources cannot start a server.
        MinerUService.shutdown_owned(owner=self._startup_cancel)


def _build_mineru_executor(*, scheduler: Any = None) -> Executor:
    """Construct a real MinerUExecutor owning the MinerU transport.

    The ``client_factory`` returns the singleton ``MinerUService``, whose
    ``file_parse`` issues one budgeted multi-file MinerU 4 job and
    returns ``{stem: payload}``. The lifecycle wrapper starts/stops the
    local mineru-api subprocess; a remote ``mineru_connection`` never
    spawns it and the heavy model download only happens on first local
    parse.
    """
    from vibeocr.runtime.recognition.mineru_adapter import MinerUProcessAdapter
    from vibeocr.runtime.recognition.mineru_executor import MinerUExecutor

    def adapter_factory() -> MinerUProcessAdapter:
        from vibeocr.runtime.recognition.mineru_service import MinerUService

        return MinerUProcessAdapter(
            client_factory=lambda: MinerUService(),
            lifecycle=_MinerUServiceLifecycle(),
        )

    return MinerUExecutor(adapter_factory=adapter_factory, scheduler=scheduler)


def _build_recognition_mode_registry(
    *,
    engine_resolver: OcrEngineResolver,
    use_paddle: bool,
    use_mineru: bool,
) -> RecognitionModeRegistry:
    """把实时 engine/component 探针投影成单一 Recognition Mode 目录。"""
    from vibeocr.runtime.recognition.recognition_modes import (
        ModeAvailability,
        RecognitionModeAvailability,
        RecognitionModeId,
        RecognitionModeRegistry,
    )

    def mineru_document_ready() -> bool:
        """MinerU 文档模式可用性在读取时动态判定。

        远程连接的自部署服务器承担解析，本地无需模型，但官方传输 SDK
        （mineru.parser.api_client）仍必须在本进程可导入——客户端依赖
        与本地推理就绪分开判定；local 连接同样以 SDK 可导入为门禁。"""
        if not use_mineru:
            return False
        from vibeocr.runtime.recognition.mineru_readiness import (
            CONNECTION_REMOTE,
            _mineru4_installed,
            current_connection,
        )

        if current_connection().mode == CONNECTION_REMOTE:
            return _mineru4_installed()
        return _mineru_available()

    from vibeocr.runtime.recognition.paddle_onnx import is_ort_environment
    from vibeocr.runtime.recognition.pipeline_contracts import (
        RETIRED_RECOGNITION_MODES,
    )

    def availability(definition) -> ModeAvailability:  # type: ignore[no-untyped-def]
        if definition.mode_id in RETIRED_RECOGNITION_MODES:
            # #270：paddle_document_vl / paddle_formula 已退役（目录不再
            # 暴露；此处仅防御性投影，历史请求走 RECOGNITION_MODE_RETIRED）。
            return ModeAvailability(
                RecognitionModeAvailability.UNAVAILABLE,
                reason_code="recognition_mode_retired",
            )
        if definition.mode_id in (
            RecognitionModeId.PADDLE_REGION_VL,
            RecognitionModeId.PADDLE_VL_DOCUMENT,
        ):
            from vibeocr.runtime.recognition.vl_server import server_available

            if is_ort_environment() and use_paddle and server_available():
                return ModeAvailability(RecognitionModeAvailability.READY)
            return ModeAvailability(
                RecognitionModeAvailability.UNAVAILABLE,
                reason_code="vl_server_unavailable",
            )
        if not is_ort_environment() and definition.mode_id.value.startswith("paddle_"):
            # #270：保留的 Paddle 模式不再有原生 PaddlePaddle 后端；
            # 旧原生环境不再作为可执行后端，提示准备统一推理闭包环境。
            return ModeAvailability(
                RecognitionModeAvailability.PREPARATION_REQUIRED,
                reason_code="mode_requires_paddle_onnx_environment",
                required_component="paddleocr-ort-directml",
            )
        if definition.engine is not None:
            descriptors = {
                descriptor.engine_id.value: descriptor
                for descriptor in engine_resolver.probe_descriptors()
            }
            descriptor = descriptors[definition.engine]
            # #321 F8：只有 Paddle 投影随 descriptor 的组件语义
            # （产品损坏→None；开发待准备→统一配方）；WindowsOCR 等
            # 其它引擎保持 None，不引入在线准备语义。
            required_component = (
                _paddle_mode_required_component(descriptor)
                if descriptor.engine_id.value == "paddleocr"
                else None
            )
            return ModeAvailability(
                descriptor.availability.value,
                reason_code=descriptor.reason_code,
                required_component=required_component,
            )
        if is_ort_environment() and definition.mode_id in {
            RecognitionModeId.PADDLE_TABLE,
            RecognitionModeId.PADDLE_STRUCTURE,
        }:
            descriptor = next(
                descriptor
                for descriptor in engine_resolver.probe_descriptors()
                if descriptor.engine_id.value == "paddleocr"
            )
            return ModeAvailability(
                descriptor.availability.value,
                reason_code=descriptor.reason_code,
                required_component=_paddle_mode_required_component(descriptor),
            )
        if is_ort_environment() and definition.mode_id.value.startswith("paddle_"):
            return ModeAvailability(
                RecognitionModeAvailability.PREPARATION_REQUIRED,
                reason_code="mode_requires_legacy_environment",
                required_component="paddleocr-ort-directml",
            )
        is_mineru = definition.mode_id is RecognitionModeId.MINERU_DOCUMENT
        if is_mineru:
            # #321 R3-2：产品模式下官方 SDK（mineru.parser.api_client）缺损
            # 是产品闭包损坏：unavailable + product_runtime_damaged，不携带
            # 组件（不引导在线准备）。SDK 存在但模型未准备/开发环境保持
            # 既有待准备语义。
            from vibeocr.runtime.recognition.mineru_readiness import (
                _mineru4_installed,
            )
            from vibeocr.runtime.recognition.ocr_engines import (
                REASON_PRODUCT_RUNTIME_DAMAGED,
            )
            from vibeocr.runtime.recognition.paddle_adapter import _product_runtime

            if not _mineru4_installed() and _product_runtime():
                return ModeAvailability(
                    RecognitionModeAvailability.UNAVAILABLE,
                    reason_code=REASON_PRODUCT_RUNTIME_DAMAGED,
                )
        ready = mineru_document_ready() if is_mineru else use_paddle
        # 组件档位（mineru-cpu/cuda、原生 paddleocr-*）已随统一推理闭包
        # 退役：待准备提示统一指向唯一可安装配方。
        component = "paddleocr-ort-directml"
        return ModeAvailability(
            RecognitionModeAvailability.READY
            if ready
            else RecognitionModeAvailability.PREPARATION_REQUIRED,
            reason_code=None if ready else "runtime_component_missing",
            required_component=None if ready else component,
        )

    from dataclasses import replace

    defaults = RecognitionModeRegistry()
    definitions = tuple(defaults.definition(mode) for mode in RecognitionModeId)
    if not is_ort_environment():
        definitions = tuple(
            replace(
                definition,
                supported_options=tuple(
                    option
                    for option in definition.supported_options
                    if option not in {"device", "model_preset"}
                ),
            )
            if definition.mode_id
            in {
                RecognitionModeId.PADDLE_TEXT,
                RecognitionModeId.PADDLE_TABLE,
                RecognitionModeId.PADDLE_STRUCTURE,
            }
            else definition
            for definition in definitions
        )
    return RecognitionModeRegistry(definitions, availability_probe=availability)


def _mineru_available() -> bool:
    """Return True if the official MinerU SDK client is importable here."""
    try:
        import mineru.parser.api_client  # type: ignore  # noqa: F401
    except Exception:
        return False
    return True


def _build_composite_executor(
    *,
    use_paddle: bool,
    use_mineru: bool,
    engine_registry: OcrEngineRegistry | None = None,
    engine_resolver: OcrEngineResolver | None = None,
) -> Executor:
    """Build a CompositeExecutor over whichever real backends are available.

    Paddle handles ``RECOGNITION`` jobs (optionally behind the OCR engine
    router); MinerU handles ``MINERU_PARSE`` jobs. The MinerU executor is
    built lazily by default even without a local ``mineru`` package: a
    remote self-hosted connection needs no local dependency, and the local
    path is still gated by the mode/tier catalogs at read time. Only an
    explicit ``use_mineru=False`` opts out (tests).
    """
    from vibeocr.runtime.jobs.scheduler import DeviceScheduler
    from vibeocr.runtime.recognition.composite_executor import CompositeExecutor
    from vibeocr.runtime_contracts import JobKind

    scheduler = DeviceScheduler(devices=["gpu:0", "cpu"])
    children: list[tuple[Executor, frozenset]] = []
    # Paddle owns RECOGNITION by default (offline text OCR in the base
    # runtime); Windows OCR stays an optional engine selection.
    children.append(
        (
            _build_paddle_executor(
                scheduler=scheduler,
                engine_registry=engine_registry,
                engine_resolver=engine_resolver,
                paddle_fallback=use_paddle,
            ),
            frozenset({JobKind.RECOGNITION}),
        )
    )
    if use_mineru:
        children.append(
            (
                _build_mineru_executor(scheduler=scheduler),
                frozenset({JobKind.MINERU_PARSE}),
            )
        )
    return CompositeExecutor(children)


def build_supervisor(
    *,
    instance_id: str | None = None,
    stager_root: Path | None = None,
    executor: Executor | None = None,
    options: SupervisorOptions | None = None,
    bootstrap_handle: BootstrapHandle | None = None,
    use_real_paddle: bool | None = None,
    use_mineru: bool | None = None,
    with_pdf_adapter: bool = False,
    engine_registry: OcrEngineRegistry | None = None,
    settings_store: RuntimeSettings | None = None,
) -> tuple[SupervisorModule, BootstrapHandle]:
    """Assemble a supervisor module + bootstrap handle (token out of band).

    When ``use_real_paddle`` is True (or left as None and a Paddle backend is
    importable), the supervisor is wired with a real
    :class:`~vibeocr.runtime.recognition.paddle_executor.PaddleExecutor`
    backed by the singleton :class:`~vibeocr.runtime.recognition.ocr_service.OCRService`,
    so recognition jobs actually run Paddle OCR.

    When ``use_mineru`` is not False (the default), a real
    :class:`~vibeocr.runtime.recognition.mineru_executor.MinerUExecutor`
    is added alongside Paddle behind a
    :class:`~vibeocr.runtime.recognition.composite_executor.CompositeExecutor`
    that routes by ``JobKind`` (RECOGNITION → Paddle, MINERU_PARSE → MinerU).
    The MinerU executor is lazy: without a local ``mineru`` package it only
    serves a remote ``mineru_connection`` (Settings extra); local execution
    stays gated by the dynamic mode/tier catalogs. An explicit
    ``use_mineru=False`` opts out entirely for tests.

    Otherwise (or in lightweight test environments without paddle) the null
    executor is used so the job engine stays importable and unit-testable
    without model dependencies.

    When ``with_pdf_adapter`` is True, the module owns a
    :class:`~vibeocr.runtime.documents.adapter.PdfProcessAdapter` whose
    ``child_factory`` returns the legacy
    :class:`~vibeocr.runtime.documents.pdf_backend_client.PdfBackendClient` singleton.
    The v2 PDF session routes then proxy through it instead of the GUI holding
    the client directly (plan §6 / ADR §"Transport"). The PDF child subprocess
    is spawned lazily on first ``open_session``; no cost at import.
    """
    iid = instance_id or new_instance_id()
    opts = options or SupervisorOptions(instance_id=iid)
    if executor is not None:
        exec_impl = executor
        engine_resolver = None
        recognition_mode_registry = None
    else:
        want_paddle = use_real_paddle is True or (
            use_real_paddle is None and _paddle_available()
        )
        # 默认总是惰性构建 MinerU executor：远程自部署连接无需本地 mineru
        # 包；显式 use_mineru=False 保留测试 opt-out。local 连接的门禁由
        # mode/tier 目录在读取时动态判定。
        want_mineru = use_mineru is not False
        if engine_registry is None:
            engine_registry = _build_ocr_engine_registry(_paddle_adapter_factory)
        from vibeocr.runtime.recognition.ocr_engines import OcrEngineResolver

        engine_resolver = OcrEngineResolver(registry=engine_registry)
        recognition_mode_registry = _build_recognition_mode_registry(
            engine_resolver=engine_resolver,
            use_paddle=want_paddle,
            use_mineru=want_mineru,
        )
        exec_impl = _build_composite_executor(
            use_paddle=want_paddle,
            use_mineru=want_mineru,
            engine_registry=engine_registry,
            engine_resolver=engine_resolver,
        )
    pdf_adapter = _build_pdf_adapter() if with_pdf_adapter else None
    state_root = (
        Path(os.environ["VIBEOCR_RUNTIME_STATE_ROOT"])
        if os.environ.get("VIBEOCR_PRODUCT_RUNTIME") == "1"
        else None
    )
    product_job_leases = (
        ProductJobLeases(
            state_root / "locks", getattr(settings_store, "require_current", None)
        )
        if state_root is not None
        else None
    )
    handle = bootstrap_handle or BootstrapHandle()
    # Always generate a new token unless the handle already has one set.
    # BootstrapHandle.token raises if unset, so we use a safe check.
    try:
        _ = handle.token  # type: ignore[attr-defined]
    except RuntimeError:
        handle.set_token(generate_session_token())

    managed_staging = None
    if stager_root is None:
        parent = (state_root or Path(tempfile.gettempdir())) / (
            "vibeocr-next-supervisor-staging"
        )
        managed_staging = ManagedStaging.create(parent, instance_id=iid)
        stager_root = managed_staging.root
    try:
        module = SupervisorModule(
            options=opts,
            stager_root=stager_root,
            executor=exec_impl,
            pdf_adapter=pdf_adapter,
            engine_registry=engine_registry,
            engine_resolver=engine_resolver,
            recognition_mode_registry=recognition_mode_registry,
            settings_store=settings_store,
            product_job_leases=product_job_leases,
            managed_staging=managed_staging,
        )
    except BaseException:
        if managed_staging is not None:
            try:
                managed_staging.close()
            except (OSError, ValueError):
                logging.getLogger(__name__).exception(
                    "Could not clean up staging after supervisor initialization failed"
                )
        raise
    if managed_staging is None:
        module.stager.cleanup_stale(set())
    return module, handle


__all__ = ["build_supervisor"]
