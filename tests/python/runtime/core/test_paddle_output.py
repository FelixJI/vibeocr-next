"""paddle_output 共享原语的边界契约测试。

锁定 OCR 与 PP-StructureV3 合并后必须保持的行为：
- pipeline_type 必须显式给出，且按管线透传
- 未知置信度（None）与已知零分（0.0）语义不同：None 不参与统计、不伪造；
  0.0 是真实低置信度
- 富文本（markdown/html/content_list/images）原样透传，空值回退 raw_text

两条管线经注册表真实入口的 pipeline_type 端到端验证见
tests/python/runtime/services/test_ocr_service_registry.py。
"""

from __future__ import annotations

import pytest
from vibeocr.runtime.recognition.core.pipelines.paddle_output import (
    build_ocr_result,
)
from vibeocr.runtime.recognition.models.ocr_result import TextBlock


def test_pipeline_type_is_required_and_transparent():
    with pytest.raises(TypeError):
        build_ocr_result("x")  # type: ignore[call-arg]
    assert build_ocr_result("x", pipeline_type="OCR").pipeline_type == "OCR"
    assert (
        build_ocr_result("x", pipeline_type="PP-StructureV3").pipeline_type
        == "PP-StructureV3"
    )


def test_unknown_scores_are_not_counted_but_zero_is():
    result = build_ocr_result(
        "raw",
        pipeline_type="PP-StructureV3",
        text_with_scores=[("table", None), ("text", None)],
    )
    assert result.avg_score == 0.0
    assert result.low_confidence_items == []
    assert result.text_with_scores == [("table", None), ("text", None)]

    mixed = build_ocr_result(
        "raw",
        pipeline_type="OCR",
        text_with_scores=[("unknown", None), ("zero", 0.0), ("good", 1.0)],
    )
    assert mixed.avg_score == pytest.approx(0.5)
    assert mixed.low_confidence_items == [("zero", 0.0)]


def test_rich_content_passthrough_and_fallback():
    rich = build_ocr_result(
        "raw",
        pipeline_type="PP-StructureV3",
        markdown_text="# md",
        html_text="<p>html</p>",
        images={"fig.png": b"png"},
        text_blocks=[TextBlock(text="t", score=None, bbox=None)],
        content_list=[{"type": "text", "text": "t"}],
    )
    assert rich.has_rich_content
    assert rich.markdown_text == "# md"
    assert rich.display_text == "<p>html</p>"
    assert rich.copy_text == "# md"
    assert rich.images == {"fig.png": b"png"}
    assert rich.content_list == [{"type": "text", "text": "t"}]

    plain = build_ocr_result("raw", pipeline_type="OCR")
    assert not plain.has_rich_content
    assert plain.markdown_text == plain.html_text == "raw"
    assert plain.images == {} and plain.content_list == [] and plain.text_blocks == []
