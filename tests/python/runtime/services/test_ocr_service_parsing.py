"""ocr_service 纯解析逻辑单元测试。

覆盖 OCRService 仍被生产调用的归一化静态方法，使用合成 fixtures，
不依赖真实 PaddleOCR 模型加载：
- _normalize_result_bbox: 像素坐标归一化到 [0,1000]
- OCRPreset.display_name

PaddleOCR 输出解析（_extract_bbox / _parse_single_result 等）已只存在于
core/pipelines/pipeline_ocr.py，对应测试见 test_pipeline_ocr_parsing.py。
"""

from __future__ import annotations

from vibeocr.runtime.recognition.models.ocr_result import OCRResult, TextBlock
from vibeocr.runtime.recognition.ocr_service import OCRPreset, OCRService

# ---------------------------------------------------------------------------
# OCRPreset
# ---------------------------------------------------------------------------


class TestOCRPreset:
    def test_general_display_name(self):
        assert OCRPreset.GENERAL.display_name == "通用"

    def test_scanned_display_name(self):
        assert OCRPreset.SCANNED.display_name == "扫描件"


# ---------------------------------------------------------------------------
# _normalize_result_bbox
# ---------------------------------------------------------------------------


class TestNormalizeResultBbox:
    def test_preproc_dims_used(self):
        """优先用 preproc_img_w/h 归一化。"""
        result = OCRResult(
            raw_text="x",
            text_blocks=[TextBlock(text="x", score=1.0, bbox=(100, 200, 300, 400))],
        )
        result.preproc_img_w = 1000
        result.preproc_img_h = 2000
        OCRService._normalize_result_bbox(result, image=None)
        assert result.text_blocks[0].bbox == (100.0, 100.0, 300.0, 200.0)

    def test_numpy_image_shape_fallback(self):
        """无 preproc 尺寸时回退到 image.shape。"""

        class _FakeImg:
            shape = (400, 800, 3)  # (h, w)

        result = OCRResult(
            raw_text="x",
            text_blocks=[TextBlock(text="x", score=1.0, bbox=(100, 100, 200, 200))],
        )
        OCRService._normalize_result_bbox(result, image=_FakeImg())
        # img_w=800, img_h=400
        assert result.text_blocks[0].bbox == (125.0, 250.0, 250.0, 500.0)

    def test_pil_image_size_fallback(self):
        """回退到 image.size (w, h)。"""

        class _FakeImg:
            size = (500, 1000)

        result = OCRResult(
            raw_text="x",
            text_blocks=[TextBlock(text="x", score=1.0, bbox=(50, 100, 100, 200))],
        )
        OCRService._normalize_result_bbox(result, image=_FakeImg())
        assert result.text_blocks[0].bbox == (100.0, 100.0, 200.0, 200.0)

    def test_rotation_swaps_dims(self):
        """90°/270° 旋转时宽高互换。"""

        class _FakeImg:
            shape = (100, 200, 3)  # h=100, w=200

        result = OCRResult(
            raw_text="x",
            text_blocks=[TextBlock(text="x", score=1.0, bbox=(100, 50, 200, 100))],
        )
        result.preproc_angle = 90
        OCRService._normalize_result_bbox(result, image=_FakeImg())
        # 旋转后 img_w=100, img_h=200（互换）
        assert result.text_blocks[0].bbox == (1000.0, 250.0, 2000.0, 500.0)

    def test_no_image_returns_unchanged(self):
        """无尺寸信息时不修改。"""
        result = OCRResult(
            raw_text="x",
            text_blocks=[TextBlock(text="x", score=1.0, bbox=(1, 2, 3, 4))],
        )
        OCRService._normalize_result_bbox(result, image=None)
        assert result.text_blocks[0].bbox == (1, 2, 3, 4)

    def test_small_image_polygon_uses_same_coordinate_space_as_bbox(self):
        result = OCRResult(
            raw_text="x",
            text_blocks=[
                TextBlock(
                    text="x",
                    score=1.0,
                    bbox=(40, 20, 200, 60),
                    polygon=(40, 20, 200, 20, 200, 60, 40, 60),
                )
            ],
        )
        result.preproc_img_w, result.preproc_img_h = 400, 100
        OCRService._normalize_result_bbox(result, image=None)
        block = result.text_blocks[0]
        assert block.bbox == (100, 200, 500, 600)
        assert block.polygon == (100, 200, 500, 200, 500, 600, 100, 600)

    def test_polygon_normalized_when_large(self):
        """polygon 像素坐标 > 1001 时归一化到 [0,1000]。"""
        result = OCRResult(
            raw_text="x",
            text_blocks=[
                TextBlock(
                    text="x",
                    score=1.0,
                    bbox=(10, 10, 20, 20),
                    # 像素在图像尺寸内但 > 1001（y 用 1500/1800，img_h=2000）
                    polygon=(800, 1500, 900, 1800),
                )
            ],
        )
        result.preproc_img_w = 1000
        result.preproc_img_h = 2000
        OCRService._normalize_result_bbox(result, image=None)
        poly = result.text_blocks[0].polygon
        assert poly is not None
        assert max(poly) <= 1001
