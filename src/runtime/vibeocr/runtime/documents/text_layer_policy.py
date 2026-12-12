"""Keep layout-only results out of PDF text-layer writes, including old imports."""

from collections.abc import Iterable, Mapping

_MESSAGE = "VL 等结构区域不能写入 PDF 文字层，请使用文字识别获取行定位"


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
            raise ValueError(_MESSAGE)

    # Plain OCR emits lines with no link to a structural content list.
    # Legacy VL projections can carry arbitrary provider IDs, even for text.
    for group in (
        blocks,
        _field(result, "text_blocks"),
        _field(result, "content_list"),
    ):
        if not isinstance(group, Iterable):
            continue
        for block in group:
            if _field(block, "label") not in (None, "", "text") or any(
                _field(block, key) not in (None, "")
                for key in ("content_id", "content_index", "block_id")
            ):
                raise ValueError(_MESSAGE)
