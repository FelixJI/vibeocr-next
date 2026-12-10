"""Paddle 管线（OCR / PP-StructureV3）共享的输出解析原语。

只收纳有多个生产调用方的函数；单一管道私有的解析逻辑仍留在各自模块。
"""

from __future__ import annotations

import gc
from typing import TYPE_CHECKING, Any

from vibeocr.runtime.recognition.models.ocr_result import OCRResult

if TYPE_CHECKING:
    from vibeocr.runtime.recognition.models.ocr_result import TextBlock


def consume_generator_safely(output) -> list:
    """Consume model output while restoring the caller's GC state."""
    gc_was_enabled = gc.isenabled()
    gc.disable()
    try:
        return list(output)
    finally:
        if gc_was_enabled:
            gc.enable()


def build_ocr_result(
    raw_text: str,
    *,
    pipeline_type: str,
    markdown_text: str = "",
    html_text: str = "",
    text_with_scores: list[tuple[str, float | None]] | None = None,
    images: dict[str, Any] | None = None,
    text_blocks: list[TextBlock] | None = None,
    content_list: list[dict[str, Any]] | None = None,
) -> OCRResult:
    """构建 OCRResult 对象（OCR 与 PP-StructureV3 共用）。

    ``pipeline_type`` 是对外契约，必须显式给出，不设默认值。
    平均置信度与低置信度统计只计入已知置信度；``None``（上游未提供）
    不参与、不伪造，无任何已知值时 ``avg_score`` 为 0.0。
    """
    if text_with_scores is None:
        text_with_scores = []

    known_scores = [s for _, s in text_with_scores if s is not None]
    avg_score = 0.0
    if known_scores:
        avg_score = sum(known_scores) / len(known_scores)

    # 收集低置信度项（低于 80%；unknown 不参与）
    low_confidence_items = [
        (text, score)
        for text, score in text_with_scores
        if score is not None and score < 0.80
    ]

    return OCRResult(
        raw_text=raw_text,
        markdown_text=markdown_text or raw_text,
        html_text=html_text or raw_text,
        text_with_scores=text_with_scores,
        avg_score=avg_score,
        low_confidence_items=low_confidence_items,
        pipeline_type=pipeline_type,
        images=images or {},
        text_blocks=text_blocks or [],
        content_list=content_list or [],
    )
