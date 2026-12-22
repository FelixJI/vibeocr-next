"""Tests for OCRService registry integration.

Verifies that:
- get_or_create_pipeline() caches pipeline instances
- get_or_create_pipeline() uses registry's spec.create_pipeline when available
- get_or_create_pipeline() rejects unregistered names
- recognize() dispatches to registered pipeline specs via registry
- recognize() falls back to spec.recognize (逐张) for pipelines without recognize_batch
- 表格/公式等无 recognize_batch 的管道走对应 spec.recognize，而非被当 OCR
- Old OCROptions (enum pipeline) still works end-to-end
"""

from unittest.mock import MagicMock, patch

import pytest
from vibeocr.runtime.recognition.core.pipelines import OCRPipeline
from vibeocr.runtime.recognition.models.ocr_options import OCROptions
from vibeocr.runtime.recognition.models.ocr_result import OCRResult
from vibeocr.runtime.recognition.ocr_service import OCRService
from vibeocr.runtime.recognition.pipeline_cache_manager import PipelineCacheManager

# ---------------------------------------------------------------------------
# Helpers
# ---------------------------------------------------------------------------


@pytest.fixture(autouse=True)
def _isolate_constructor_snapshot(monkeypatch):
    # 此处验证 registry/cache；真实 ORT 快照准入由 paddle_onnx 合同测试覆盖。
    monkeypatch.setattr(
        "vibeocr.runtime.recognition.paddle_onnx.constructor_kwargs", lambda options: {}
    )


def _make_ocr_result(**overrides) -> OCRResult:
    """Create a minimal OCRResult suitable for tests."""
    defaults = {
        "raw_text": "hello",
        "markdown_text": "hello",
        "html_text": "hello",
        "text_with_scores": [("hello", 0.95)],
        "avg_score": 0.95,
        "low_confidence_items": [],
        "pipeline_type": "OCR",
        "images": {},
        "text_blocks": [],
        "content_list": [],
        "image_width": 100,
        "image_height": 50,
        "preproc_angle": 0,
        "preprocessed_image": None,
        "preproc_img_w": 0,
        "preproc_img_h": 0,
    }
    defaults.update(overrides)
    return OCRResult(**defaults)


def _known_onednn_pir_error() -> NotImplementedError:
    return NotImplementedError(
        "ConvertPirAttribute2RuntimeAttribute not support "
        "[pir::ArrayAttribute<pir::DoubleAttribute>] "
        "(at ..\\instruction\\onednn\\onednn_instruction.cc:118)"
    )


# ---------------------------------------------------------------------------
# get_or_create_pipeline
# ---------------------------------------------------------------------------


class TestGetOrCreatePipeline:
    """Tests for OCRService.get_or_create_pipeline()."""

    def setup_method(self):
        """Reset singleton state before each test."""
        OCRService._reset()

    def teardown_method(self):
        """Reset singleton state after each test."""
        OCRService._reset()

    def test_cached_warmup_preserves_each_live_paddle_pipeline(self, monkeypatch):
        from vibeocr.runtime.recognition.paddle_onnx import request_snapshot

        monkeypatch.setenv("VIBEOCR_PRODUCT_RUNTIME", "1")
        service = OCRService()
        with (
            patch(
                "vibeocr.runtime.recognition.paddle_onnx.constructor_kwargs",
                lambda options: {"_onnx_request": options.model_preset},
            ),
            patch(
                "vibeocr.runtime.recognition.core.pipelines.pipeline_table._check_table_deps"
            ),
            patch("vibeocr.runtime.recognition.paddle_onnx.create_pipeline") as create,
        ):
            create.side_effect = lambda *args, **kwargs: MagicMock()
            active = OCROptions(model_preset="tiny")
            text = service.get_or_create_pipeline("OCR", active)
            for pipeline in (OCRPipeline.OCR, OCRPipeline.TABLE_RECOGNITION):
                with request_snapshot(
                    {"pipeline_id": pipeline.value, "_cache_only": True}
                ):
                    assert service.preload_pipeline(pipeline)
            table = service.get_pipeline(OCRPipeline.TABLE_RECOGNITION)
            assert service.get_or_create_pipeline("OCR", active) is text
            assert service.get_pipeline(OCRPipeline.TABLE_RECOGNITION) is table
            assert create.call_count == 2

    def test_caches_pipeline_instance(self):
        """Pipeline instances are cached and returned on subsequent calls."""
        service = OCRService()
        mock_pipeline = MagicMock(name="cached_ocr_pipeline")
        service._pipelines = {"OCR": mock_pipeline}
        # OCR 是纯 predict 参数管道：真实签名为空元组。生产写入点总会同时
        # 记录签名；直接种入私有缓存的测试必须同步种入真实签名，否则
        # fail-closed 重建。
        service._pipeline_signatures = {"OCR": ()}

        result = service.get_or_create_pipeline("OCR")
        assert result is mock_pipeline

    def _signature_registry(self, options_a, options_b):
        """构造带 constructor_kwargs 的 mock registry（PP-StructureV3 语义）。"""
        mock_spec = MagicMock()
        mock_spec.options_class.return_value = options_a.__class__()
        mock_spec.constructor_kwargs = lambda options: dict(vars(options))
        mock_registry = MagicMock()
        mock_registry.has.return_value = True
        mock_registry.get.return_value = mock_spec
        return mock_registry, mock_spec

    def test_constructor_options_change_rebuilds_pipeline(self):
        """构造参数变化必须释放并重建，不得复用旧实例（旧实现会失败）。"""
        from types import SimpleNamespace

        service = OCRService()
        service._pipelines = {}
        service._cache_manager = PipelineCacheManager(service, {}, max_heavy=1)

        options_a = SimpleNamespace(use_seal_recognition=False)
        options_b = SimpleNamespace(use_seal_recognition=True)
        mock_registry, mock_spec = self._signature_registry(options_a, options_b)
        mock_spec.create_pipeline.side_effect = [
            MagicMock(name="pp_no_seal"),
            MagicMock(name="pp_with_seal"),
        ]

        with (
            patch(
                "vibeocr.runtime.recognition.ocr_service.OCRService._get_device",
                return_value="cpu",
            ),
            patch(
                "vibeocr.runtime.recognition.core.pipelines.get_registry",
                return_value=mock_registry,
            ),
        ):
            first = service.get_or_create_pipeline("PP-StructureV3", options_a)
            second = service.get_or_create_pipeline("PP-StructureV3", options_b)

        assert first is not second
        assert mock_spec.create_pipeline.call_count == 2
        # 第二次构造收到新构造参数
        _, kwargs = mock_spec.create_pipeline.call_args
        assert kwargs["use_seal_recognition"] is True
        assert service._pipeline_signatures["PP-StructureV3"] == (
            ("use_seal_recognition", True),
        )

    def test_local_only_and_normal_requests_share_loaded_onnx_session(self):
        from types import SimpleNamespace

        service = OCRService()
        service._pipelines = {}
        service._cache_manager = PipelineCacheManager(service, {}, max_heavy=1)
        options = SimpleNamespace(_onnx_request="cpu", local_models_only=True)
        registry, spec = self._signature_registry(options, options)
        with (
            patch.object(OCRService, "_get_device", return_value="cpu"),
            patch(
                "vibeocr.runtime.recognition.core.pipelines.get_registry",
                return_value=registry,
            ),
        ):
            service.get_or_create_pipeline("OCR", options)
            assert spec.create_pipeline.call_args.kwargs["local_models_only"] is True
            options.local_models_only = False
            service.get_or_create_pipeline("OCR", options)
            spec.create_pipeline.assert_called_once()
            options._onnx_request = "gpu"
            service.get_or_create_pipeline("OCR", options)
            assert spec.create_pipeline.call_count == 2

    def test_same_constructor_options_reuse_pipeline(self):
        """构造参数不变时复用同一实例（不重建）。"""
        from types import SimpleNamespace

        service = OCRService()
        service._pipelines = {}
        service._cache_manager = PipelineCacheManager(service, {}, max_heavy=1)

        options_a = SimpleNamespace(use_seal_recognition=False)
        mock_registry, mock_spec = self._signature_registry(options_a, options_a)
        mock_spec.create_pipeline.return_value = MagicMock(name="pp_pipeline")

        with (
            patch(
                "vibeocr.runtime.recognition.ocr_service.OCRService._get_device",
                return_value="cpu",
            ),
            patch(
                "vibeocr.runtime.recognition.core.pipelines.get_registry",
                return_value=mock_registry,
            ),
        ):
            first = service.get_or_create_pipeline("PP-StructureV3", options_a)
            second = service.get_or_create_pipeline(
                "PP-StructureV3", SimpleNamespace(use_seal_recognition=False)
            )

        assert first is second
        mock_spec.create_pipeline.assert_called_once()

    def test_unsigned_seeded_instance_is_fail_closed_rebuilt(self):
        """无签名记录的种入实例来源不明：fail-closed 重建，不猜测复用。"""
        from types import SimpleNamespace

        service = OCRService()
        service._pipelines = {"PP-StructureV3": MagicMock(name="seeded")}
        service._cache_manager = PipelineCacheManager(service, {}, max_heavy=1)

        options_a = SimpleNamespace(use_seal_recognition=False)
        mock_registry, mock_spec = self._signature_registry(options_a, options_a)
        fresh = MagicMock(name="rebuilt")
        mock_spec.create_pipeline.return_value = fresh

        with (
            patch(
                "vibeocr.runtime.recognition.ocr_service.OCRService._get_device",
                return_value="cpu",
            ),
            patch(
                "vibeocr.runtime.recognition.core.pipelines.get_registry",
                return_value=mock_registry,
            ),
        ):
            result = service.get_or_create_pipeline("PP-StructureV3", options_a)

        assert result is fresh

    def test_creates_pipeline_via_registry(self):
        """Uses spec.create_pipeline from registry when pipeline is registered."""
        service = OCRService()
        service._pipelines = {}

        mock_pipeline = MagicMock(name="ocr_pipeline_from_registry")
        mock_spec = MagicMock()
        mock_spec.create_pipeline.return_value = mock_pipeline

        mock_registry = MagicMock()
        mock_registry.has.return_value = True
        mock_registry.get.return_value = mock_spec

        with (
            patch(
                "vibeocr.runtime.recognition.ocr_service.OCRService._get_device",
                return_value="cpu",
            ),
            patch(
                "vibeocr.runtime.recognition.core.pipelines.get_registry",
                return_value=mock_registry,
            ),
        ):
            result = service.get_or_create_pipeline("OCR")

        # Constructs through the registered factory.
        mock_spec.create_pipeline.assert_called_once_with("cpu")
        assert result is mock_pipeline
        assert "OCR" in service._pipelines

    def test_gpu_device_omits_enable_mkldnn(self):
        """On GPU the factory is called with device only — no enable_mkldnn kwarg."""
        service = OCRService()
        service._pipelines = {}

        mock_pipeline = MagicMock(name="gpu_pipeline")
        mock_spec = MagicMock()
        mock_spec.create_pipeline.return_value = mock_pipeline

        mock_registry = MagicMock()
        mock_registry.has.return_value = True
        mock_registry.get.return_value = mock_spec

        with (
            patch(
                "vibeocr.runtime.recognition.ocr_service.OCRService._get_device",
                return_value="gpu",
            ),
            patch(
                "vibeocr.runtime.recognition.core.pipelines.get_registry",
                return_value=mock_registry,
            ),
        ):
            service.get_or_create_pipeline("OCR")

        mock_spec.create_pipeline.assert_called_once_with("gpu")

    def test_raises_for_unknown_pipeline_name(self):
        """Raises ValueError for a pipeline name not in registry or OCRPipeline enum."""
        service = OCRService()
        service._pipelines = {}

        mock_registry = MagicMock()
        mock_registry.has.return_value = False

        with (
            patch(
                "vibeocr.runtime.recognition.core.pipelines.get_registry",
                return_value=mock_registry,
            ),
            pytest.raises(ValueError, match="不支持的管道类型"),
        ):
            service.get_or_create_pipeline("NONEXISTENT_PIPELINE")

    def test_thread_safety_double_check(self):
        """Double-checked locking: only creates once even under contention."""
        service = OCRService()
        service._pipelines = {}

        mock_pipeline = MagicMock(name="pipeline")
        mock_spec = MagicMock()
        mock_spec.create_pipeline.return_value = mock_pipeline

        mock_registry = MagicMock()
        mock_registry.has.return_value = True
        mock_registry.get.return_value = mock_spec

        with (
            patch(
                "vibeocr.runtime.recognition.ocr_service.OCRService._get_device",
                return_value="cpu",
            ),
            patch(
                "vibeocr.runtime.recognition.core.pipelines.get_registry",
                return_value=mock_registry,
            ),
        ):
            # Call twice — second should return cached instance
            result1 = service.get_or_create_pipeline("OCR")
            result2 = service.get_or_create_pipeline("OCR")

        assert result1 is result2
        assert mock_spec.create_pipeline.call_count == 1


# ---------------------------------------------------------------------------
# get_pipeline backward compat
# ---------------------------------------------------------------------------


class TestGetPipelineBackwardCompat:
    """Tests that get_pipeline(OCRPipeline) still works."""

    def setup_method(self):
        OCRService._reset()

    def teardown_method(self):
        OCRService._reset()

    def test_get_pipeline_delegates_to_get_or_create(self):
        """get_pipeline delegates to get_or_create_pipeline."""
        service = OCRService()
        mock_pipeline = MagicMock(name="ocr_pipeline")
        service._pipelines = {"OCR": mock_pipeline}
        service._pipeline_signatures = {"OCR": ()}

        result = service.get_pipeline(OCRPipeline.OCR)
        assert result is mock_pipeline

    def test_get_pipeline_pp_structure(self):
        """get_pipeline works for PP-StructureV3."""
        service = OCRService()
        mock_pipeline = MagicMock(name="pp_structure_pipeline")
        service._pipelines = {"PP-StructureV3": mock_pipeline}
        # 种入与默认构造参数一致的签名，否则签名感知缓存会保守重建
        from vibeocr.runtime.recognition.core.pipelines import (
            PP_STRUCTURE_V3_SPEC,
        )

        service._pipeline_signatures = {
            "PP-StructureV3": tuple(
                sorted(
                    PP_STRUCTURE_V3_SPEC.constructor_kwargs(
                        PP_STRUCTURE_V3_SPEC.options_class()
                    ).items()
                )
            )
        }

        result = service.get_pipeline(OCRPipeline.PP_STRUCTURE_V3)
        assert result is mock_pipeline


# ---------------------------------------------------------------------------
# recognize() registry dispatch
# ---------------------------------------------------------------------------


class TestRecognizeRegistryDispatch:
    """Tests for recognize() dispatching via registry."""

    def setup_method(self):
        OCRService._reset()

    def teardown_method(self):
        OCRService._reset()

    def test_dispatches_to_registered_spec(self):
        """recognize() dispatches to spec.recognize_batch for registered pipelines."""
        service = OCRService()

        mock_result = _make_ocr_result()

        mock_spec = MagicMock()
        mock_spec.recognize_batch.return_value = [mock_result]

        mock_registry = MagicMock()
        mock_registry.has.return_value = True
        mock_registry.get.return_value = mock_spec

        with patch(
            "vibeocr.runtime.recognition.core.pipelines.get_registry",
            return_value=mock_registry,
        ):
            import numpy as np

            img = np.zeros((50, 100, 3), dtype=np.uint8)
            opts = OCROptions(pipeline=OCRPipeline.OCR)
            result = service.recognize(img, opts)

        mock_spec.recognize_batch.assert_called_once()
        # First arg is service, second is images list, third is options
        call_args = mock_spec.recognize_batch.call_args
        assert call_args[0][0] is service
        assert len(call_args[0][1]) == 1
        assert result.raw_text == "hello"

    def test_dispatches_to_spec_recognize_when_no_batch(self):
        """管道注册了但无 recognize_batch 时，逐张走 spec.recognize（统一分发）。

        这覆盖 OCR / PP-StructureV3 / PaddleOCR-VL / 表格 / 公式 等所有
        未提供 recognize_batch 的管道——它们都应通过 spec.recognize 分发，
        而非硬编码的私有方法（曾导致表格/公式被当 OCR 处理）。
        """
        service = OCRService()

        mock_result = _make_ocr_result()
        mock_spec = MagicMock()
        mock_spec.recognize_batch = None  # 该管道无批量接口
        mock_spec.recognize.return_value = mock_result

        mock_registry = MagicMock()
        mock_registry.has.return_value = True
        mock_registry.get.return_value = mock_spec

        with patch(
            "vibeocr.runtime.recognition.core.pipelines.get_registry",
            return_value=mock_registry,
        ):
            import numpy as np

            img = np.zeros((50, 100, 3), dtype=np.uint8)
            opts = OCROptions(pipeline=OCRPipeline.OCR)
            result = service.recognize(img, opts)

        mock_spec.recognize.assert_called_once()
        assert result.raw_text == "hello"

    def test_table_pipeline_dispatches_to_table_spec(self):
        """表格管道走 TABLE_RECOGNITION spec.recognize，不被当 OCR 处理。

        回归测试：修复前 dispatch 的 else 兜底分支硬编码 if/elif 漏掉表格，
        导致点表格按钮实际走 _recognize_ocr（纯文字识别）。
        """
        service = OCRService()

        table_result = _make_ocr_result(
            raw_text="<table>", pipeline_type="TABLE_RECOGNITION"
        )
        mock_table_spec = MagicMock()
        mock_table_spec.recognize_batch = None
        mock_table_spec.recognize.return_value = table_result

        mock_registry = MagicMock()
        mock_registry.has.return_value = True
        mock_registry.get.return_value = mock_table_spec

        with patch(
            "vibeocr.runtime.recognition.core.pipelines.get_registry",
            return_value=mock_registry,
        ):
            import numpy as np

            img = np.zeros((50, 100, 3), dtype=np.uint8)
            opts = OCROptions(pipeline=OCRPipeline.TABLE_RECOGNITION)
            result = service.recognize(img, opts)

        # 必须调用表格 spec 的 recognize，而非 OCR
        mock_table_spec.recognize.assert_called_once()
        call_args = mock_table_spec.recognize.call_args[0]
        assert call_args[0] is service  # service
        assert opts.pipeline == OCRPipeline.TABLE_RECOGNITION
        assert result.pipeline_type == "TABLE_RECOGNITION"

    def test_formula_pipeline_dispatches_to_formula_spec(self):
        """公式管道走 FORMULA_RECOGNITION spec.recognize（同根因回归测试）。"""
        service = OCRService()

        formula_result = _make_ocr_result(
            raw_text="E=mc^2", pipeline_type="FORMULA_RECOGNITION"
        )
        mock_formula_spec = MagicMock()
        mock_formula_spec.recognize_batch = None
        mock_formula_spec.recognize.return_value = formula_result

        mock_registry = MagicMock()
        mock_registry.has.return_value = True
        mock_registry.get.return_value = mock_formula_spec

        with patch(
            "vibeocr.runtime.recognition.core.pipelines.get_registry",
            return_value=mock_registry,
        ):
            import numpy as np

            img = np.zeros((50, 100, 3), dtype=np.uint8)
            opts = OCROptions(pipeline=OCRPipeline.FORMULA_RECOGNITION)
            result = service.recognize(img, opts)

        mock_formula_spec.recognize.assert_called_once()
        assert result.pipeline_type == "FORMULA_RECOGNITION"

    def test_bytes_input_converted_before_dispatch(self):
        """bytes input is converted to numpy before dispatching to registry."""
        service = OCRService()

        mock_result = _make_ocr_result()
        mock_spec = MagicMock()
        mock_spec.recognize_batch.return_value = [mock_result]

        mock_registry = MagicMock()
        mock_registry.has.return_value = True
        mock_registry.get.return_value = mock_spec

        with patch(
            "vibeocr.runtime.recognition.core.pipelines.get_registry",
            return_value=mock_registry,
        ):
            # Use a valid PNG bytes input
            import io

            from PIL import Image

            img = Image.new("RGB", (100, 50), color="white")
            buf = io.BytesIO()
            img.save(buf, format="PNG")
            png_bytes = buf.getvalue()

            opts = OCROptions(pipeline=OCRPipeline.OCR)
            service.recognize(png_bytes, opts)

        # The dispatched image should be numpy array, not bytes
        call_args = mock_spec.recognize_batch.call_args
        dispatched_images = call_args[0][1]
        assert len(dispatched_images) == 1
        assert hasattr(dispatched_images[0], "shape")  # numpy array

    def test_bbox_normalization_preserved_with_registry(self):
        """Bbox normalization in recognize() still works with registry dispatch."""
        from vibeocr.runtime.recognition.models.ocr_result import TextBlock

        service = OCRService()

        # Result with pixel-space bbox
        tb = TextBlock(text="hello", score=0.9, bbox=(10.0, 20.0, 90.0, 40.0))
        mock_result = _make_ocr_result(
            text_blocks=[tb],
            preproc_img_w=100,
            preproc_img_h=50,
        )

        mock_spec = MagicMock()
        mock_spec.recognize_batch.return_value = [mock_result]

        mock_registry = MagicMock()
        mock_registry.has.return_value = True
        mock_registry.get.return_value = mock_spec

        with patch(
            "vibeocr.runtime.recognition.core.pipelines.get_registry",
            return_value=mock_registry,
        ):
            import numpy as np

            img = np.zeros((50, 100, 3), dtype=np.uint8)
            opts = OCROptions(pipeline=OCRPipeline.OCR)
            result = service.recognize(img, opts)

        # Bbox should be normalized to [0-1000]
        assert result.text_blocks[0].bbox is not None
        x0, y0, x1, y1 = result.text_blocks[0].bbox
        assert 0 <= x0 <= 1000
        assert 0 <= y0 <= 1000
        assert 0 <= x1 <= 1000
        assert 0 <= y1 <= 1000


# ---------------------------------------------------------------------------
# recognize_batch()
# ---------------------------------------------------------------------------


class TestRecognizeBatch:
    """Tests for OCRService.recognize_batch() — batched predict(list) path."""

    def setup_method(self):
        OCRService._reset()

    def teardown_method(self):
        OCRService._reset()

    def test_dispatches_to_spec_recognize_batch(self):
        """recognize_batch() dispatches to spec.recognize_batch for OCR pipeline."""
        service = OCRService()

        results = [_make_ocr_result(raw_text=f"img{i}") for i in range(3)]
        mock_spec = MagicMock()
        mock_spec.recognize_batch.return_value = results

        mock_registry = MagicMock()
        mock_registry.has.return_value = True
        mock_registry.get.return_value = mock_spec

        with patch(
            "vibeocr.runtime.recognition.core.pipelines.get_registry",
            return_value=mock_registry,
        ):
            import numpy as np

            images = [np.zeros((50, 100, 3), dtype=np.uint8) for _ in range(3)]
            opts = OCROptions(pipeline=OCRPipeline.OCR)
            got = service.recognize_batch(images, opts)

        # 单次批量调用，传入整个列表
        mock_spec.recognize_batch.assert_called_once()
        call_args = mock_spec.recognize_batch.call_args[0]
        assert call_args[0] is service
        assert len(call_args[1]) == 3  # images list
        assert [r.raw_text for r in got] == ["img0", "img1", "img2"]

    def test_returns_empty_for_empty_input(self):
        """空输入返回空列表，不调用管道。"""
        service = OCRService()
        mock_spec = MagicMock()
        mock_registry = MagicMock()
        mock_registry.has.return_value = True
        mock_registry.get.return_value = mock_spec

        with patch(
            "vibeocr.runtime.recognition.core.pipelines.get_registry",
            return_value=mock_registry,
        ):
            got = service.recognize_batch([], OCROptions(pipeline=OCRPipeline.OCR))

        assert got == []
        mock_spec.recognize_batch.assert_not_called()

    def test_falls_back_to_per_image_when_no_batch_spec(self):
        """管道未注册 recognize_batch 时，逐张走 spec.recognize 并保持顺序与数量。"""
        service = OCRService()
        mock_spec = MagicMock()
        mock_spec.recognize_batch = None  # 该管道无批量接口
        mock_spec.recognize.side_effect = [
            _make_ocr_result(raw_text="a"),
            _make_ocr_result(raw_text="b"),
        ]

        mock_registry = MagicMock()
        mock_registry.has.return_value = True
        mock_registry.get.return_value = mock_spec

        with patch(
            "vibeocr.runtime.recognition.core.pipelines.get_registry",
            return_value=mock_registry,
        ):
            import numpy as np

            images = [np.zeros((50, 100, 3), dtype=np.uint8) for _ in range(2)]
            got = service.recognize_batch(images, OCROptions(pipeline=OCRPipeline.OCR))

        assert [r.raw_text for r in got] == ["a", "b"]
        assert mock_spec.recognize.call_count == 2

    def test_bbox_normalization_per_image_in_batch(self):
        """批量结果中每张图的 bbox 按各自预处理图尺寸独立归一化到 [0,1000]。

        模拟两张图：图 A 预处理尺寸 100x50（bbox 像素 50,25）；图 B 200x100
        （bbox 像素 100,50）。归一化后两者都应落在 [0,1000] 中点附近。
        """
        from vibeocr.runtime.recognition.models.ocr_result import TextBlock

        service = OCRService()

        tb_a = TextBlock(text="A", score=1.0, bbox=(50.0, 25.0, 50.0, 25.0))
        tb_b = TextBlock(text="B", score=1.0, bbox=(100.0, 50.0, 100.0, 50.0))
        res_a = _make_ocr_result(
            raw_text="A",
            text_blocks=[tb_a],
            preproc_img_w=100,
            preproc_img_h=50,
        )
        res_b = _make_ocr_result(
            raw_text="B",
            text_blocks=[tb_b],
            preproc_img_w=200,
            preproc_img_h=100,
        )

        mock_spec = MagicMock()
        mock_spec.recognize_batch.return_value = [res_a, res_b]
        mock_registry = MagicMock()
        mock_registry.has.return_value = True
        mock_registry.get.return_value = mock_spec

        with patch(
            "vibeocr.runtime.recognition.core.pipelines.get_registry",
            return_value=mock_registry,
        ):
            import numpy as np

            images = [
                np.zeros((50, 100, 3), dtype=np.uint8),
                np.zeros((100, 200, 3), dtype=np.uint8),
            ]
            got = service.recognize_batch(images, OCROptions(pipeline=OCRPipeline.OCR))

        # 两张图各自归一化：50/100*1000=500, 25/50*1000=500
        bbox_a = got[0].text_blocks[0].bbox
        bbox_b = got[1].text_blocks[0].bbox
        assert bbox_a is not None and bbox_b is not None
        assert abs(bbox_a[0] - 500) < 1 and abs(bbox_a[1] - 500) < 1
        assert abs(bbox_b[0] - 500) < 1 and abs(bbox_b[1] - 500) < 1
        # 归一化后记录的图像尺寸为预处理尺寸
        assert got[0].image_width == 100 and got[0].image_height == 50
        assert got[1].image_width == 200 and got[1].image_height == 100

    def test_single_recognize_routes_through_batch(self):
        """单图 recognize() 内部走 recognize_batch([img])，行为等价。"""
        service = OCRService()
        res = _make_ocr_result(raw_text="single")
        mock_spec = MagicMock()
        mock_spec.recognize_batch.return_value = [res]
        mock_registry = MagicMock()
        mock_registry.has.return_value = True
        mock_registry.get.return_value = mock_spec

        with patch(
            "vibeocr.runtime.recognition.core.pipelines.get_registry",
            return_value=mock_registry,
        ):
            import numpy as np

            img = np.zeros((50, 100, 3), dtype=np.uint8)
            got = service.recognize(img, OCROptions(pipeline=OCRPipeline.OCR))

        assert got.raw_text == "single"
        mock_spec.recognize_batch.assert_called_once()
        assert len(mock_spec.recognize_batch.call_args[0][1]) == 1

    def test_non_onednn_failure_is_not_retried(self):
        """普通业务异常不触发兼容回退，也不改变 oneDNN 决策。"""
        import numpy as np

        service = OCRService()
        mock_spec = MagicMock()
        mock_spec.recognize_batch.side_effect = ValueError("bad input")
        mock_registry = MagicMock()
        mock_registry.has.return_value = True
        mock_registry.get.return_value = mock_spec

        with (
            patch(
                "vibeocr.runtime.recognition.core.pipelines.get_registry",
                return_value=mock_registry,
            ),
            pytest.raises(ValueError, match="bad input"),
        ):
            service.recognize_batch(
                [np.zeros((50, 100, 3), dtype=np.uint8)],
                OCROptions(pipeline=OCRPipeline.OCR),
            )

        assert mock_spec.recognize_batch.call_count == 1

    def test_generator_failure_from_real_ocr_spec_is_propagated(self):
        """模型 generator 中途失败不能伪装成空识别成功。"""
        import numpy as np

        class FailingPipeline:
            def predict(self, **_kwargs):
                def results():
                    yield {"rec_texts": ["partial"], "rec_scores": [1.0]}
                    raise RuntimeError("generator decode failed")

                return results()

        service = OCRService()
        service._pipelines = {"OCR": FailingPipeline()}
        service._pipeline_signatures = {"OCR": ()}

        with pytest.raises(RuntimeError, match="generator decode failed"):
            service.recognize_batch(
                [np.zeros((50, 100, 3), dtype=np.uint8)],
                OCROptions(pipeline=OCRPipeline.OCR),
            )

    def test_generator_failure_from_real_structure_spec_is_propagated(self):
        """结构识别 generator 中途失败也必须作为请求失败传播。"""
        import numpy as np

        class FailingPipeline:
            def predict(self, **_kwargs):
                def results():
                    yield {"parsing_res_list": []}
                    raise RuntimeError("structure generator failed")

                return results()

        service = OCRService()
        service._pipelines = {"PP-StructureV3": FailingPipeline()}
        from vibeocr.runtime.recognition.core.pipelines import (
            PP_STRUCTURE_V3_SPEC,
        )

        request_options = OCROptions(pipeline=OCRPipeline.PP_STRUCTURE_V3)
        service._pipeline_signatures = {
            "PP-StructureV3": tuple(
                sorted(PP_STRUCTURE_V3_SPEC.constructor_kwargs(request_options).items())
            )
        }

        with pytest.raises(RuntimeError, match="structure generator failed"):
            service.recognize_batch(
                [np.zeros((50, 100, 3), dtype=np.uint8)],
                OCROptions(pipeline=OCRPipeline.PP_STRUCTURE_V3),
            )

    def test_real_specs_report_pipeline_type_through_service(self):
        """真实注册表端到端：单图 OCR（经 recognize_batch）、批量 OCR 与
        PP-Structure（无 recognize_batch，回退 spec.recognize）产出的结果必须
        携带各自 pipeline_type，并经过 service 层 bbox 归一化。"""
        import numpy as np
        from vibeocr.runtime.recognition.core.pipelines import PP_STRUCTURE_V3_SPEC

        img = np.zeros((100, 200, 3), dtype=np.uint8)

        class OcrPipeline:
            def predict(self, input, **_kwargs):  # noqa: A002
                return iter(
                    {
                        "rec_texts": ["a"],
                        "rec_scores": [0.0],
                        "rec_boxes": [[0, 0, 200, 100]],
                    }
                    for _ in input
                )

        service = OCRService()
        service._pipelines = {"OCR": OcrPipeline()}
        service._pipeline_signatures = {"OCR": ()}

        ocr_options = OCROptions(pipeline=OCRPipeline.OCR)
        single = service.recognize(img, ocr_options)
        batch = service.recognize_batch([img, img], ocr_options)

        assert single.pipeline_type == "OCR"
        assert [r.pipeline_type for r in batch] == ["OCR", "OCR"]
        # 0.0 是真实低置信度（区别于 unknown None）
        assert single.low_confidence_items == [("a", 0.0)]
        assert single.text_blocks[0].bbox == (0.0, 0.0, 1000.0, 1000.0)

        class _Block:
            label = "text"
            content = "t"
            bbox = [0, 0, 200, 100]
            order_index = 0
            image = None

        class StructurePipeline:
            def predict(self, input, **_kwargs):  # noqa: A002
                return [{"parsing_res_list": [_Block()]}]

        service._pipelines["PP-StructureV3"] = StructurePipeline()
        structure_options = OCROptions(pipeline=OCRPipeline.PP_STRUCTURE_V3)
        service._pipeline_signatures["PP-StructureV3"] = tuple(
            sorted(PP_STRUCTURE_V3_SPEC.constructor_kwargs(structure_options).items())
        )
        structure = service.recognize_batch([img], structure_options)[0]

        assert structure.pipeline_type == "PP-StructureV3"
        assert structure.avg_score == 0.0
        assert structure.low_confidence_items == []
        assert structure.text_blocks[0].bbox == (0.0, 0.0, 1000.0, 1000.0)

    def test_gpu_path_does_not_apply_cpu_onednn_fallback(self):
        """未启用 CPU oneDNN 的路径即使出现同文案异常也不执行重建。"""
        import numpy as np

        service = OCRService()
        mock_spec = MagicMock()
        mock_spec.recognize_batch.side_effect = _known_onednn_pir_error()
        mock_registry = MagicMock()
        mock_registry.has.return_value = True
        mock_registry.get.return_value = mock_spec

        with (
            patch(
                "vibeocr.runtime.recognition.core.pipelines.get_registry",
                return_value=mock_registry,
            ),
            pytest.raises(NotImplementedError, match="ConvertPirAttribute"),
        ):
            service.recognize_batch(
                [np.zeros((50, 100, 3), dtype=np.uint8)],
                OCROptions(pipeline=OCRPipeline.OCR),
            )

        assert mock_spec.recognize_batch.call_count == 1
