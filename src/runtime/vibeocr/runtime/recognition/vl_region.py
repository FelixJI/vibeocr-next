"""Single-region PaddleOCR-VL projection, independent of layout and OCR lines."""

from __future__ import annotations

import io
from typing import TYPE_CHECKING

from vibeocr.runtime.documents.tables.blocks import (
    canonicalize_table_block,
    table_model_from_block,
)
from vibeocr.runtime.documents.tables.projections import table_model_to_plain_text
from vibeocr.runtime.documents.tables.reducer import rebuild_result_projections
from vibeocr.runtime.recognition.models.ocr_result import OCRResult, TextBlock

if TYPE_CHECKING:
    from PIL import Image

PIPELINE = "PaddleOCR-VL-Region"
PROMPTS = {
    "text": "OCR:",
    "table": "Table Recognition:",
    "formula": "Formula Recognition:",
}
# PaddleOCR-VL uses a 28x28 grid after spatial merging. Keep a separate
# server-side token bound because grid rounding can increase the tile count.
MAX_PIXELS = 1024 * 28 * 28
MAX_TOKENS = 2048


def region_png(data: bytes) -> tuple[bytes, tuple[int, int]]:
    from PIL import Image, ImageOps

    with Image.open(io.BytesIO(data)) as source:
        if source.width * source.height > 64_000_000:
            raise ValueError("VL 区域图像过大，请先裁剪选区")
        image = ImageOps.exif_transpose(source)
        return prepare_region_image(image), image.size


def prepare_region_image(image: Image.Image) -> bytes:
    """Encode an already oriented crop within the shared VL image budget."""
    from PIL import Image

    size = image.size
    scale = min(
        1.0, (MAX_PIXELS / (image.width * image.height)) ** 0.5, 4096 / max(size)
    )
    if scale < 1.0:
        image = image.copy()
        image.thumbnail(
            tuple(max(1, int(side * scale)) for side in size),
            Image.Resampling.LANCZOS,
        )
    if image.has_transparency_data:
        background = Image.new("RGB", image.size, "white")
        foreground = image.convert("RGBA")
        background.paste(foreground, mask=foreground.getchannel("A"))
        image = background
    output = io.BytesIO()
    rgb = image.convert("RGB")
    rgb.info.clear()
    rgb.save(output, format="PNG")
    return output.getvalue()


def strip_formula_delimiters(text: str) -> str:
    for left, right in (
        (r"\[", r"\]"),
        (r"\(", r"\)"),
        ("$$", "$$"),
        ("$", "$"),
    ):
        if text.startswith(left) and text.endswith(right):
            return text[len(left) : -len(right)].strip()
    return text


def region_result(task: str, answer: str, size: tuple[int, int]) -> OCRResult:
    text = answer.strip()
    block_id = f"vl-{task}-0"
    if task == "table":
        block = canonicalize_table_block(
            {"type": "table", "table_body": text},
            table_id=block_id,
            pipeline=PIPELINE,
        )
        text = table_model_to_plain_text(table_model_from_block(block))
    else:
        if task == "formula":
            text = strip_formula_delimiters(text)
        block = {"type": task, "text": text, "block_id": block_id}
    if not text:
        raise ValueError("VL 未返回有效的区域内容")
    # There is no CTC score or reliable line coordinate for a generated region.
    result = OCRResult(
        raw_text=text,
        pipeline_type=PIPELINE,
        image_width=size[0],
        image_height=size[1],
        text_blocks=[
            TextBlock(
                text,
                None,
                None,
                content_index=0,
                content_id=block_id,
                label=task,
                order=0,
            )
        ],
        content_list=[block],
    )
    rebuild_result_projections(result)
    return result
