"""OcrEngineRoutingAdapter：RECOGNITION 的通用引擎入口。

职责：

* ``OCR`` pipeline（纯文本）按请求的 engine ID 经 resolver 路由到对应
  引擎 adapter；请求缺省 engine 时使用 Backend 默认引擎（paddleocr）。
* VL 区域与文档共用独立 adapter，其他 Paddle pipeline（表格/版面）直达
  fallback adapter——这是显式的 pipeline 分流，不是引擎静默回退。
* 引擎不可用等确定性失败以 ``OcrEngineError`` 抛出，由 executor 映射为
  per-item 协议错误码，绝不落入恢复重试或切换引擎。
* 本 adapter 与既有 adapter seam（capabilities/recognize_many/residency/
  lifecycle）同形，``PaddleExecutor`` 无需感知引擎差异。
"""

from __future__ import annotations

import logging
import threading
from collections.abc import Callable
from contextlib import ExitStack, contextmanager, nullcontext
from typing import TYPE_CHECKING, Any

from vibeocr.runtime.recognition.ocr_engines import OCR_PIPELINE_ID, OcrEngineResolver
from vibeocr.runtime.recognition.pipeline_contracts import VL_MODES
from vibeocr.runtime.recognition.vl_adapter import VLAdapter
from vibeocr.runtime_contracts import PipelineSelection, ResidencyStatus

if TYPE_CHECKING:
    from vibeocr.runtime.jobs.registry import JobRecord

logger = logging.getLogger(__name__)


class OcrEngineRoutingAdapter:
    """RECOGNITION 通用入口：OCR pipeline 按 engine 路由，其余直达 fallback。"""

    def __init__(
        self,
        *,
        fallback_factory: Callable[[], Any] | None,
        resolver: OcrEngineResolver,
    ) -> None:
        self._fallback_factory = fallback_factory
        self._fallback: Any = None
        self._fallback_lock = threading.Lock()
        self.resolver = resolver
        self._settings = None
        self._vl: VLAdapter | None = None

    @property
    def vl(self) -> VLAdapter:
        with self._fallback_lock:
            if self._vl is None:
                self._vl = VLAdapter()
                if self._settings is not None:
                    self._vl.configure_settings(self._settings)
            return self._vl

    @property
    def fallback(self) -> Any:
        if self._fallback_factory is None:
            raise RuntimeError("optional Paddle pipeline runtime is not installed")
        if self._fallback is not None:
            return self._fallback
        with self._fallback_lock:
            if self._fallback is None:
                self._fallback = self._fallback_factory()
                if self._settings is not None:
                    self._fallback.configure_settings(self._settings)
        return self._fallback

    # ------------------------------------------------------------------
    # 路由判定
    # ------------------------------------------------------------------

    @staticmethod
    def _selection_parts(
        options: Any | None,
    ) -> tuple[str | None, Any]:
        """返回 (pipeline_id, engine)；非 PipelineSelection 时 (None, None)。"""
        if isinstance(options, PipelineSelection):
            return options.pipeline_id, getattr(options, "engine", None)
        return None, None

    def _engine_for(self, options: Any | None) -> Any:
        _, engine_id = self._selection_parts(options)
        return self.resolver.resolve(engine_id)

    # ------------------------------------------------------------------
    # Adapter seam
    # ------------------------------------------------------------------

    def reserve_job(self, record: JobRecord):
        if self._selection_parts(record.pipeline)[0] in VL_MODES:
            record.on_dispatch_cancelled = self.vl.retire_cancelled
        return self.reserve(record.pipeline)

    def reserve(self, options: Any | None = None):
        pipeline_id, _ = self._selection_parts(options)
        if pipeline_id in VL_MODES:
            return self.vl.reserve()
        target = (
            self._engine_for(options)
            if pipeline_id == OCR_PIPELINE_ID
            else self.fallback
        )
        reserve = getattr(target, "reserve", None)
        return reserve() if callable(reserve) else lambda: None

    def capabilities(self, options: Any | None = None) -> Any:
        pipeline_id, _ = self._selection_parts(options)
        if pipeline_id == OCR_PIPELINE_ID:
            return self._engine_for(options).capabilities(options)
        if pipeline_id in VL_MODES:
            return self.vl.capabilities(pipeline_id)
        return self.fallback.capabilities(options)

    def recognize_many(
        self,
        items: list[Any],
        *,
        options: Any | None = None,
        compute_batch: Any | None = None,
    ) -> list[dict[str, Any]]:
        pipeline_id, engine_id = self._selection_parts(options)
        if pipeline_id == OCR_PIPELINE_ID:
            engine = self.resolver.resolve(engine_id)
            logger.info(
                "[Supervisor][Recognize] route=pipeline-ocr engine=%s items=%d",
                engine.engine_id.value,
                len(items),
            )
            return engine.recognize_many(
                items, options=options, compute_batch=compute_batch
            )
        if pipeline_id in VL_MODES:
            return self.vl.recognize_many(items, pipeline_id)
        return self.fallback.recognize_many(
            items, options=options, compute_batch=compute_batch
        )

    # ------------------------------------------------------------------
    # Residency / lifecycle
    # ------------------------------------------------------------------

    def preload(self, pipelines: tuple[str, ...]) -> ResidencyStatus:
        """拆分预加载：OCR 走默认引擎，其余 Paddle 管道走 fallback。"""
        for pipeline in pipelines:
            if pipeline in VL_MODES:
                self.vl.preload(pipeline)
        wants_ocr = OCR_PIPELINE_ID in pipelines
        others = tuple(
            name
            for name in pipelines
            if name not in {OCR_PIPELINE_ID, "MinerU", *VL_MODES}
        )
        if others:
            self.fallback.preload(others)
        if wants_ocr:
            engine = self.resolver.resolve(None)
            if engine is not self._fallback:
                engine.preload((OCR_PIPELINE_ID,))
        return self.residency_status()

    def residency_status(self) -> ResidencyStatus:
        entries = {}
        for engine in self.resolver.registry.engines():
            for entry in engine.residency_status().entries:
                entries[entry.resource_id or entry.pipeline] = entry
        if self._fallback is not None:
            for entry in self._fallback.residency_status().entries:
                entries[entry.resource_id or entry.pipeline] = entry
        if self._vl is not None:
            for entry in self._vl.residency_status().entries:
                entries[entry.resource_id] = entry
        return ResidencyStatus(entries=tuple(entries.values()))

    def release_idle(self, pipeline: str | None = None) -> ResidencyStatus:
        if pipeline in (None, *VL_MODES) and self._vl is not None:
            self._vl.release_idle()
        if pipeline in VL_MODES:
            return self.residency_status()
        for engine in self.resolver.registry.engines():
            engine.release_idle(pipeline)
        if self._fallback is not None and self._fallback not in (
            self.resolver.registry.engines()
        ):
            self._fallback.release_idle(pipeline)
        return self.residency_status()

    @contextmanager
    def settings_guard(self):
        # Fallback construction takes this lock before the lazy engine lock too.
        with self._fallback_lock, ExitStack() as stack:
            for engine in self.resolver.registry.engines():
                guard = getattr(engine, "settings_guard", nullcontext)
                stack.enter_context(guard())
            if self._fallback is not None:
                guard = getattr(self._fallback, "settings_guard", nullcontext)
                stack.enter_context(guard())
            if self._vl is not None:
                stack.enter_context(self._vl.settings_guard())
            yield

    def configure_settings(self, snapshot: Any) -> None:
        self._settings = snapshot
        if self._vl is not None:
            self._vl.configure_settings(snapshot)
        for engine in self.resolver.registry.engines():
            engine.configure_settings(snapshot)
        if self._fallback is not None and self._fallback not in (
            self.resolver.registry.engines()
        ):
            self._fallback.configure_settings(snapshot)

    def close(self) -> None:
        if self._vl is not None:
            try:
                self._vl.close()
            except Exception:
                logger.exception("[Supervisor][OcrEngines] close failed for VL")
        for engine in self.resolver.registry.engines():
            try:
                engine.close()
            except Exception:  # pragma: no cover - defensive
                logger.exception(
                    "[Supervisor][OcrEngines] close failed engine=%s",
                    getattr(engine, "engine_id", "?"),
                )
        if self._fallback is not None and self._fallback not in (
            self.resolver.registry.engines()
        ):
            self._fallback.close()


__all__ = ["OcrEngineRoutingAdapter"]
