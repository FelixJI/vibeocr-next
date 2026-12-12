"""Document layout geometry and native VL-result projection contracts."""

from __future__ import annotations

import json
from pathlib import Path

import pytest
from vibeocr.runtime.recognition import paddle_onnx, vl_document
from vibeocr.runtime.recognition.vl_document_layout import (
    PageRegion,
    PageStrip,
    order_regions,
    page_strips,
    reconcile_strips,
)


def _region(
    strip: PageStrip,
    size: tuple[int, int],
    box: tuple[int, int, int, int],
    *,
    label: str = "text",
    rank: int = 0,
    quad: list[list[int]] | None = None,
) -> PageRegion:
    region = PageRegion.from_detection(
        {
            "label": label,
            "cls_id": 1,
            "score": 0.9,
            "coordinate": box,
            "_v4_order_rank": rank,
            "_v4_order_source": "pp_doclayout_v4",
            "quad": quad,
        },
        strip,
        size,
    )
    assert region is not None
    return region


def test_long_page_offsets_once_and_reconciles_only_overlapping_regions():
    size = (100, 440)
    top, middle, end = page_strips(size)
    assert (top.start, middle.start, end.start, end.end) == (0, 150, 300, 440)
    complete = _region(
        middle,
        size,
        (10, 20, 55, 86),
        quad=[[12, 20], [55, 22], [54, 86], [10, 84]],
    )
    duplicate = _region(top, size, (10, 170, 55, 200))
    nearby_table = _region(middle, size, (10, 20, 55, 86), label="table")
    last = _region(end, size, (4, 100, 50, 140))
    result = reconcile_strips([duplicate, complete, nearby_table, last])
    assert result == [complete, nearby_table, last]
    assert complete.polygon == (12, 170, 55, 172, 54, 236, 10, 234)
    assert complete.box == (10, 170, 55, 236)
    assert last.box == (4, 400, 50, 440)


def test_table_cut_on_both_sides_rejoins_without_changing_the_physical_page():
    size = (100, 440)
    top, middle, _ = page_strips(size)
    first = _region(top, size, (10, 105, 87, 200), label="table")
    second = _region(middle, size, (11, 0, 87, 115), label="table")
    regions = reconcile_strips([first, second])
    assert len(regions) == 1
    assert regions[0].box == (10, 105, 87, 265)
    assert regions[0].order_source == "pp_doclayout_v4_strip_overlap"


def test_column_order_uses_upright_axes_but_keeps_original_region_geometry():
    size = (120, 100)
    (strip,) = page_strips(size)
    boxes = [
        (4, 10, 12, 90),
        (20, 56, 40, 90),
        (20, 8, 40, 44),
        (50, 56, 70, 90),
        (50, 8, 70, 44),
        (92, 10, 105, 90),
    ]
    labels = ["doc_title", "text", "text", "text", "text", "footer"]
    regions = [
        _region(strip, size, box, label=label, rank=rank)
        for rank, (box, label) in enumerate(zip(boxes, labels, strict=True))
    ]
    ordered = order_regions(regions, [strip], size, 3)
    assert [r.v4_order_rank for r in ordered] == [0, 1, 3, 2, 4, 5]
    assert [r.box for r in ordered] == [boxes[i] for i in (0, 1, 3, 2, 4, 5)]
    assert ordered[1].bbox == (10, 20, 44, 40)


def test_freeze_layout_reuses_v4_model_and_cpu_provider_without_other_models(
    monkeypatch,
):
    monkeypatch.setenv("VIBEOCR_PRODUCT_RUNTIME", "1")
    source = ("paddleocr-modelscope",)
    layout = paddle_onnx.freeze_layout(source, "cpu")
    legacy = paddle_onnx.freeze_request(
        {}, source, default_device="cpu", pipeline_id="PP-StructureV3"
    )
    assert layout == {key: legacy[key] for key in layout}
    assert layout["provider"] == "CPUExecutionProvider"
    assert layout["layout_model"]["model_name"] == "PP-DocLayoutV4"
    assert "models" not in layout


def test_layout_cache_disposes_changed_provider_and_reuses_same_snapshot(monkeypatch):
    class Predictor:
        def __init__(self):
            self.runner = type("Runner", (), {"session": object()})()
            self.closed = False

        def close(self):
            self.closed = True

    monkeypatch.setattr(vl_document, "_layout_cache", None)
    monkeypatch.setattr(vl_document, "create_layout_predictor", lambda *_: Predictor())
    path = Path("v4")
    first = vl_document._predictor_for(path, {"provider": "cpu"})
    assert first is vl_document._predictor_for(path, {"provider": "cpu"})
    second = vl_document._predictor_for(path, {"provider": "dml"})
    assert second is not first and first.closed and first.runner.session is None


def test_native_document_projects_otsl_formula_and_assets_without_fabricated_lines():
    pytest.importorskip("paddlex", reason="native PaddleX is supplied by the product")
    plan = {
        "image_width": 300,
        "image_height": 1000,
        "orientation_angle": 90,
        "regions": [
            {
                "label": label,
                "v4_raw_label": label,
                "order_source": "pp_doclayout_v4",
                "bbox": [10, i * 100, 310, (i + 1) * 100],
                **value,
            }
            for i, (label, value) in enumerate(
                [
                    ("doc_title", {"answer": "Test title"}),
                    ("table", {"answer": "<fcel>Merged<lcel><nl><fcel>A<fcel>B<nl>"}),
                    ("formula", {"answer": r"\[ a^2+b^2 \]"}),
                    ("chart", {"image": {"name": "chart.png", "asset_id": "chart"}}),
                ]
            )
        ],
    }
    result = json.loads(json.dumps(vl_document.finish_document(plan)))
    blocks = result["content_list"]
    assert result["pipeline_type"] == "PaddleOCR-VL-Document"
    assert result["doc_orientation_angle"] == 90 and result["preproc_angle"] == 0
    assert [b["type"] for b in blocks] == ["title", "table", "formula", "chart"]
    assert blocks[1]["table"]["provenance"]["provider_schema"] == "paddlex-vl-otsl"
    assert blocks[1]["bbox"] == [10, 100, 310, 200]
    cells = blocks[1]["table"]["cells"]
    assert [(cell["text"], cell["colspan"]) for cell in cells] == [
        ("Merged", 2),
        ("A", 1),
        ("B", 1),
    ]
    assert 'colspan="2"' in result["html_text"]
    assert "$$a^2+b^2$$" in result["markdown_text"]
    assert "chart.png" in result["markdown_text"]
    assert result["text_with_scores"] == result["low_confidence_items"] == []
    assert [b["content_id"] for b in result["text_blocks"]] == [
        "vl-doc-0",
        "vl-doc-1",
        "vl-doc-2",
    ]
    for block in result["text_blocks"]:
        assert block["score"] is block["bbox"] is block["polygon"] is None

    plan["regions"][1]["answer"] = "malformed table"
    with pytest.raises(ValueError, match="第 2 个区域的表格结构无法解析"):
        vl_document.finish_document(plan)
    del plan["regions"][1]["answer"]
    with pytest.raises(ValueError, match="第 2 个区域未返回识别结果"):
        vl_document.finish_document(plan)
