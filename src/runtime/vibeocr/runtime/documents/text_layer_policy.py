"""Keep layout-only results out of PDF text-layer writes, including old imports."""

import re
from collections.abc import Iterable, Mapping

# Batch PDF projection namespaces each original block by physical page.
_VL_BLOCK = re.compile(
    # The retired pipeline used the literal spelling "paddlocr".
    r"(?:page-[0-9]+-)*(?:vl-(?:doc|text|table|formula)|paddlocr-vl-(?:block|table))-",
    re.IGNORECASE,
)


def _field(obj: object, key: str) -> object:
    return obj.get(key) if isinstance(obj, Mapping) else getattr(obj, key, None)


def require_line_geometry(
    result: object = None, *, blocks: Iterable[object] = ()
) -> None:
    """Check provenance before projecting to PDF blocks or mutating any page.

    Confidence is independent of location. In particular, a layout bbox may
    be perfectly valid geometry for reading order but cannot locate a line.
    """
    for key in (
        "pipeline_type",
        "pipeline_id",
        "recognition_mode",
        "mode_id",
        "pipeline",
    ):
        name = _field(result, key)
        if isinstance(name, Mapping):
            name = name.get("pipeline_id")
        if isinstance(name, str) and name.casefold().startswith(
            (
                "paddleocr-vl",
                "paddle_document_vl",
                "paddle_vl_document",
                "paddle_region_vl",
            )
        ):
            raise ValueError("VL 结构区域不能写入 PDF 文字层，请使用文字识别获取行定位")

    for group in (
        blocks,
        _field(result, "text_blocks"),
        _field(result, "content_list"),
    ):
        if isinstance(group, Iterable):
            for block in group:
                for key in ("content_id", "block_id"):
                    identifier = _field(block, key)
                    if isinstance(identifier, str) and _VL_BLOCK.match(identifier):
                        raise ValueError(
                            "VL 结构区域不能写入 PDF 文字层，请使用文字识别获取行定位"
                        )
