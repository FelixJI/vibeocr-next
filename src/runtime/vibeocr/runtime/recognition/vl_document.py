"""Plan and finish a single page within the private Paddle worker.

The supervisor runs each planned region through its leased VL service.
This module owns V4 inference and document geometry, and never starts VL.
"""

from __future__ import annotations

import base64
import io
import logging
import math
from dataclasses import replace
from pathlib import Path
from time import perf_counter

from vibeocr.runtime.documents.tables.blocks import (
    canonicalize_table_block,
    table_model_from_block,
)
from vibeocr.runtime.documents.tables.contracts import TableProvenanceV1
from vibeocr.runtime.documents.tables.projections import table_model_to_plain_text
from vibeocr.runtime.documents.tables.reducer import rebuild_result_projections
from vibeocr.runtime.recognition.models.ocr_result import OCRResult, TextBlock
from vibeocr.runtime.recognition.models.ocr_result_serializer import (
    ocr_result_to_payload,
)
from vibeocr.runtime.recognition.paddle_onnx import (
    PaddleOnnxError,
    create_layout_predictor,
)
from vibeocr.runtime.recognition.result_assets import (
    REASON_STORE_UNAVAILABLE,
    ResultAssetBudget,
    ResultAssetSink,
    unavailable_asset,
)
from vibeocr.runtime.recognition.vl_document_layout import PageRegion, layout_regions
from vibeocr.runtime.recognition.vl_region import (
    prepare_region_image,
    strip_formula_delimiters,
)

PIPELINE = "PaddleOCR-VL-Document"
_LOG = logging.getLogger(__name__)
_TITLE_LEVELS = {"doc_title": 1, "paragraph_title": 2}
_ASSET_LABELS = frozenset({"image", "chart"})
# Staging limits encoded input size. Bound decoded pixels independently.
_MAX_PAGE_PIXELS = 64_000_000
_MAX_REGION_IPC_BYTES = 64 * 1024 * 1024
_layout_cache = None


def _predictor_for(model_dir: Path, snapshot: dict):
    global _layout_cache

    key = (model_dir, snapshot)
    if _layout_cache is None or _layout_cache[0] != key:
        _drop_layout_predictor()
        _layout_cache = (key, create_layout_predictor(model_dir, snapshot))
    return _layout_cache[1]


def _drop_layout_predictor() -> None:
    global _layout_cache

    if _layout_cache is not None:
        _, old = _layout_cache
        _layout_cache = None
        old.runner.session = None
        old.close()


def _decode_page(data: bytes):
    import numpy as np
    from PIL import Image

    with Image.open(io.BytesIO(data)) as source:
        if source.width * source.height > _MAX_PAGE_PIXELS:
            raise ValueError("VL 文档页像素过多，请先缩小图像")
        # Keep the original pixel axes for geometry. V4 estimates the quarter turn
        # separately. PaddleX receives contiguous BGR pixels for ONNX inference.
        if source.has_transparency_data:
            rgba = source.convert("RGBA")
            page = Image.new("RGB", rgba.size, "white")
            page.paste(rgba, mask=rgba.getchannel("A"))
        else:
            page = source.convert("RGB")
        return np.ascontiguousarray(np.asarray(page)[:, :, ::-1])


def _crop_region(cropper, image, region: PageRegion, turns: int):
    x0, y0, x1, y1 = region.box
    crop_box = {
        "cls_id": region.class_id,
        "label": region.label,
        "coordinate": [math.floor(x0), math.floor(y0), math.ceil(x1), math.ceil(y1)],
    }
    if region.polygon is not None:
        crop_box["polygon_points"] = list(
            zip(region.polygon[::2], region.polygon[1::2], strict=True)
        )
    (cropped,) = cropper(image, [crop_box], rot90_k=turns)
    return cropped["img"]


def _normalize(points: tuple[float, ...], width: int, height: int) -> list[float]:
    return [
        point * 1000 / (width if i % 2 == 0 else height)
        for i, point in enumerate(points)
    ]


def plan_document(
    data: bytes, layout_dir: Path, snapshot: dict, asset_dir: str
) -> dict:
    """Return ordered, typed regions for exactly one original image."""
    started = perf_counter()
    image = _decode_page(data)
    height, width = image.shape[:2]
    layout_started = perf_counter()
    predictor = _predictor_for(layout_dir, snapshot["layout"])
    try:
        regions, turns, strips = layout_regions(image, predictor)
    except Exception as exc:
        if (
            isinstance(exc, MemoryError)
            or type(exc).__module__.startswith("onnxruntime")
            and type(exc).__name__ != "InvalidArgument"
        ):
            _drop_layout_predictor()
        raise

    from paddlex.inference.pipelines.components.common.crop_image_regions import (
        CropByBoxes,
    )
    from paddlex.inference.pipelines.paddleocr_vl.utils import crop_margin
    from PIL import Image

    crop_started = perf_counter()
    budget = ResultAssetBudget(Path(asset_dir)) if asset_dir else None
    sink = ResultAssetSink(asset_dir, snapshot["item_id"], budget)
    cropper = CropByBoxes()
    plan_regions: list[dict] = []
    assets = []
    png_bytes = 0
    base64_bytes = 0
    for order, region in enumerate(regions):
        block = {
            "label": region.label,
            "v4_raw_label": region.raw_label,
            "order_source": region.order_source,
            "bbox": _normalize(region.box, width, height),
        }
        if region.polygon is not None:
            block["polygon"] = _normalize(region.polygon, width, height)

        plan_regions.append(block)
        if region.label in _ASSET_LABELS:
            # Save images after all recognition crops have been built so an invalid
            # crop doesn't spend the job's asset budget.
            assets.append((block, region))
            continue
        pixels = _crop_region(cropper, image, region, turns or 0)
        if pixels.size == 0:
            raise PaddleOnnxError(f"VL 文档第 {order + 1} 个区域的裁图为空")
        task = region.label if region.label in {"table", "formula"} else "text"
        if task == "formula":
            trimmed = crop_margin(pixels)
            if min(trimmed.shape[:2]) > 2:
                pixels = trimmed
        png = prepare_region_image(Image.fromarray(pixels[:, :, ::-1]))
        encoded = base64.b64encode(png).decode("ascii")
        png_bytes += len(png)
        base64_bytes += len(encoded)
        if base64_bytes > _MAX_REGION_IPC_BYTES:
            raise ValueError("VL 文档页的识别区域数据过大，请缩小图像")
        block.update(task=task, png=encoded)
    for block, region in assets:
        if sink.available:
            pixels = _crop_region(cropper, image, region, turns or 0)
            block["image"] = sink.save(Image.fromarray(pixels[:, :, ::-1]))
        else:
            block["image"] = unavailable_asset(REASON_STORE_UNAVAILABLE)

    ended = perf_counter()
    metrics = {
        "decode_ms": round((layout_started - started) * 1000, 1),
        "layout_ms": round((crop_started - layout_started) * 1000, 1),
        "crop_ms": round((ended - crop_started) * 1000, 1),
        "strip_count": strips,
        "region_png_bytes": png_bytes,
        "region_base64_bytes": base64_bytes,
    }
    _LOG.info(
        "VL document page size=%sx%s regions=%d metrics=%s",
        width,
        height,
        len(regions),
        metrics,
    )
    return {
        "image_width": width,
        "image_height": height,
        "orientation_angle": None if turns is None else turns * 90,
        "regions": plan_regions,
        "metrics": metrics,
    }


def _table_block(block: dict, answer: str) -> tuple[dict, str]:
    from paddlex.inference.pipelines.paddleocr_vl.utils import convert_otsl_to_html

    table = canonicalize_table_block(
        {**block, "table_body": convert_otsl_to_html(answer)},
        table_id=block["block_id"],
        pipeline=PIPELINE,
    )
    model = replace(
        table_model_from_block(table),
        provenance=TableProvenanceV1(
            pipeline=PIPELINE, provider_schema="paddlex-vl-otsl"
        ),
    )
    table["table"] = model.to_payload()
    return table, table_model_to_plain_text(model)


def _project_region(region: dict, order: int) -> tuple[dict, str]:
    label = region["label"]
    block = {
        "type": label,
        "block_id": f"vl-doc-{order}",
        "order": order,
        "order_source": region["order_source"],
        "bbox": region["bbox"],
        "v4_raw_label": region["v4_raw_label"],
    }
    if "polygon" in region:
        block["polygon"] = region["polygon"]
    if label in _ASSET_LABELS:
        block["image"] = region["image"]
        return block, ""

    from paddlex.inference.pipelines.paddleocr_vl.utils import (
        truncate_repetitive_content,
    )

    answer = region.get("answer")
    if not isinstance(answer, str) or not answer.strip():
        raise ValueError(f"VL 文档第 {order + 1} 个区域未返回识别结果")
    answer = truncate_repetitive_content(
        answer.strip(), min_count=5000 if label == "table" else 50
    )
    if label == "table":
        try:
            return _table_block(block, answer)
        except (ValueError, IndexError, AssertionError) as exc:
            raise ValueError(f"VL 文档第 {order + 1} 个区域的表格结构无法解析") from exc
    if label == "formula":
        answer = strip_formula_delimiters(answer)
        if not answer:
            raise ValueError(f"VL 文档第 {order + 1} 个区域没有有效公式")
    elif label in _TITLE_LEVELS:
        block.update(type="title", level=_TITLE_LEVELS[label])
    elif label == "algorithm":
        block["type"] = "code"
    elif label == "number":
        block["type"] = "page_number"
    elif label == "footnote":
        block["type"] = "page_footnote"
    elif label not in {"header", "footer", "aside_text"}:
        block["type"] = "text"
    block["text"] = answer
    return block, answer


def finish_document(plan: dict) -> dict:
    """Project raw VL answers and V4 regions through the existing result contract."""
    result = OCRResult(
        pipeline_type=PIPELINE,
        image_width=plan["image_width"],
        image_height=plan["image_height"],
        doc_orientation_angle=plan["orientation_angle"],
    )
    for order, region in enumerate(plan["regions"]):
        block, text = _project_region(region, order)
        result.content_list.append(block)
        # Regions locate structure on the page. Generated text has no line
        # coordinates or recognition confidence.
        if text:
            result.text_blocks.append(
                TextBlock(
                    text=text,
                    score=None,
                    bbox=None,
                    content_index=order,
                    content_id=block["block_id"],
                    label=block["type"],
                    order=order,
                )
            )
    rebuild_result_projections(result)
    return ocr_result_to_payload(result)
