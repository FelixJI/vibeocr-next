"""Pure reducers for table edits keyed by stable semantic IDs."""

from __future__ import annotations

import html
import re
from dataclasses import replace
from typing import TYPE_CHECKING, Any

if TYPE_CHECKING:
    from collections.abc import Callable

from vibeocr.runtime.documents.tables.blocks import table_model_from_block
from vibeocr.runtime.documents.tables.contracts import MAX_TABLE_GRID_AREA, TableModelV1
from vibeocr.runtime.documents.tables.html_adapter import table_model_to_html
from vibeocr.runtime.documents.tables.projections import (
    markdown_table_warnings,
    table_model_to_markdown,
    table_model_to_plain_text,
)
from vibeocr.runtime.recognition.models.ocr_result import DISCARDED_BLOCK_TYPES


def figure_body_text(block: dict[str, Any]) -> str:
    """An explicit empty body is distinct from legacy text-only figures."""
    for field in ("image_body", "chart_body"):
        body = block.get(field)
        if isinstance(body, str):
            return body
    return str(block.get("text") or "")


def update_table_cell(
    block: dict[str, Any],
    *,
    table_id: str,
    cell_id: str,
    new_text: str,
) -> dict[str, Any]:
    """Update one canonical cell and refresh compatibility projections."""

    table = table_model_from_block(block, fallback_table_id=table_id)
    if table.table_id != table_id:
        raise KeyError(f"table_id {table_id!r} does not match {table.table_id!r}")

    found = False
    updated_cells = []
    for cell in table.cells:
        if cell.cell_id == cell_id:
            updated_cells.append(replace(cell, text=new_text))
            found = True
        else:
            updated_cells.append(cell)
    if not found:
        raise KeyError(f"unknown cell_id {cell_id!r} in table {table_id!r}")

    return _project_table(block, replace(table, cells=tuple(updated_cells)))


def _project_table(
    block: dict[str, Any], updated_table: TableModelV1
) -> dict[str, Any]:
    updated = dict(block)
    updated["type"] = "table"
    updated["table"] = updated_table.to_payload()
    updated["table_body"] = table_model_to_html(updated_table)
    if "html" in updated:
        updated["html"] = updated["table_body"]
    updated["text"] = table_model_to_plain_text(updated_table)
    updated["projection_warnings"] = list(markdown_table_warnings(updated_table))
    return updated


def update_result_table_cell(
    result: Any,
    *,
    table_id: str,
    cell_id: str,
    new_text: str,
) -> int:
    """Atomically edit one table cell and rebuild all OCRResult projections."""

    content_list = getattr(result, "content_list", None)
    if not isinstance(content_list, list):
        raise KeyError(f"unknown table_id {table_id!r}")

    for index, block in enumerate(content_list):
        if not isinstance(block, dict) or block.get("type") != "table":
            continue
        payload = block.get("table")
        candidate_id = (
            payload.get("table_id")
            if isinstance(payload, dict)
            else block.get("table_id") or block.get("block_id")
        )
        if candidate_id != table_id:
            continue
        updated = update_table_cell(
            block, table_id=table_id, cell_id=cell_id, new_text=new_text
        )
        _adopt_edited_table(result, index, updated)
        return index
    raise KeyError(f"unknown table_id {table_id!r}")


def _adopt_edited_table(
    result: Any, content_index: int, block: dict[str, Any]
) -> int | None:
    result.content_list[content_index] = block
    block_id = block.get("block_id")
    matched_text_index = None
    text_blocks = getattr(result, "text_blocks", None)
    if isinstance(text_blocks, list):
        for index, text_block in enumerate(text_blocks):
            if (
                block_id is not None
                and getattr(text_block, "content_id", None) == block_id
                and getattr(text_block, "content_index", None) in (None, content_index)
            ):
                matched_text_index = index
                break
        if matched_text_index is None:
            for index, text_block in enumerate(text_blocks):
                if getattr(text_block, "content_index", None) == content_index:
                    matched_text_index = index
                    break
        if matched_text_index is None and content_index < len(text_blocks):
            candidate = text_blocks[content_index]
            if (
                getattr(candidate, "content_id", None) in (None, "")
                and getattr(candidate, "content_index", None) is None
                and getattr(candidate, "label", "") == "table"
            ):
                matched_text_index = content_index
        if matched_text_index is not None:
            text_block = text_blocks[matched_text_index]
            text_block.text = block["text"]
            text_block.is_manually_edited = True
            scores = getattr(result, "text_with_scores", None)
            if isinstance(scores, list) and matched_text_index < len(scores):
                score = scores[matched_text_index][1]
                scores[matched_text_index] = (text_block.text, score)

    rebuild_result_projections(result)
    return matched_text_index


def edit_table_cell_snapshot(body: dict[str, Any]) -> dict[str, Any]:
    """Apply a desktop edit to the supplied snapshot without touching a stored job."""
    from vibeocr.runtime.recognition.models.ocr_result_serializer import (
        ocr_result_from_payload,
    )

    block_index = body["block_index"]
    content = body["content_list"]
    if block_index >= len(content) or not isinstance(content[block_index], dict):
        raise ValueError("unknown table block")
    block = content[block_index]
    if block.get("type") != "table" or not isinstance(block.get("table"), dict):
        raise ValueError("expected a canonical table")
    # Preserve the source indices shared with the desktop when binding text blocks.
    if not all(isinstance(line, dict) for line in body["text_blocks"]):
        raise ValueError("invalid text blocks")
    # The dense Markdown projection covers every table, including untouched ones.
    # Admission is per snapshot, before constructing the OCR model or a dense grid.
    remaining_area = MAX_TABLE_GRID_AREA
    for item in content:
        if not isinstance(item, dict) or item.get("type") != "table":
            continue
        canonical = item.get("table")
        if isinstance(canonical, dict):
            rows, columns = canonical.get("row_count"), canonical.get("column_count")
            if (
                type(rows) is not int
                or type(columns) is not int
                or min(rows, columns) < 0
            ):
                raise ValueError("invalid table dimensions")
        else:
            legacy = table_model_from_block(item)
            rows, columns = legacy.row_count, legacy.column_count
        remaining_area -= rows * columns
        if remaining_area < 0:
            raise ValueError("table edit projection exceeds supported grid area")
    edits = body.get("edits", [body])
    requested = {(edit["row"], edit["column"]): edit for edit in edits}
    if not requested or len(requested) != len(edits):
        raise ValueError("expected distinct table anchors")
    if "edits" in body:
        texts = [
            edit[key] for edit in edits for key in ("expected_old_text", "new_text")
        ]
        if (
            len(edits) > 1024
            or any(len(text.encode("utf-16-le")) > 20_000 for text in texts)
            or sum(len(text.encode("utf-8")) for text in texts) > 64 * 1024
        ):
            raise ValueError("table edit exceeds the message limit")
    result = ocr_result_from_payload(body)
    table = table_model_from_block(block)
    cells = []
    for cell in table.cells:
        edit = requested.pop((cell.row, cell.column), None)
        if edit is not None:
            if cell.text != edit["expected_old_text"]:
                raise ValueError("table cell changed")
            cell = replace(cell, text=edit["new_text"])
        cells.append(cell)
    if requested:
        raise ValueError("unknown table anchor")
    updated = _project_table(block, replace(table, cells=tuple(cells)))
    text_index = _adopt_edited_table(result, block_index, updated)
    return {
        "block": updated,
        "text_block_index": text_index,
        "raw_text": result.raw_text,
        "markdown_text": result.markdown_text,
        "html_text": result.html_text,
    }


def build_result_projections(
    result: Any,
    *,
    is_cancelled: Callable[[], bool] | None = None,
    include_raw: bool = True,
    include_markdown: bool = True,
    discarded_types: frozenset[str] | None = None,
) -> tuple[str, str, str] | None:
    """Build selected raw/Markdown/HTML projections without mutating the result."""

    def cancelled(index: int, interval: int) -> bool:
        return is_cancelled is not None and index % interval == 0 and is_cancelled()

    if discarded_types is None:
        discarded_types = (
            frozenset({"seal"})
            if getattr(result, "pipeline_type", "")
            in {"PP-StructureV3", "PaddleOCR-VL-Document"}
            else DISCARDED_BLOCK_TYPES
        )
    text_blocks = getattr(result, "text_blocks", None)
    markdown_parts: list[str] = []
    html_parts: list[str] = []
    content_list = getattr(result, "content_list", None)
    if not isinstance(content_list, list):
        raw_parts: list[str] = []
        if include_raw and isinstance(text_blocks, list):
            for index, text_block in enumerate(text_blocks):
                if cancelled(index, 256):
                    return None
                if (
                    str(getattr(text_block, "label", "")).lower() not in discarded_types
                    and text_block.text
                ):
                    raw_parts.append(text_block.text)
        raw_text = "\n".join(raw_parts)
        return raw_text, "", ""

    if include_raw:
        projected_raw_parts = _raw_parts_from_content(
            content_list,
            text_blocks if isinstance(text_blocks, list) else [],
            cancelled=cancelled,
            discarded_types=discarded_types,
        )
        if projected_raw_parts is None:
            return None
        raw_text = "\n".join(projected_raw_parts)
    else:
        raw_text = ""
    for index, block in enumerate(content_list):
        if cancelled(index, 128):
            return None
        if not isinstance(block, dict):
            continue
        block_type = str(block.get("type", "text")).lower()
        if block_type in discarded_types:
            continue
        if block_type == "table":
            table = table_model_from_block(block)
            if include_markdown:
                markdown_projection = table_model_to_markdown(table)
                markdown_parts.extend(
                    map(_markdown_text, _text_items(block.get("table_caption")))
                )
                if markdown_projection.text:
                    markdown_parts.append(markdown_projection.text)
                markdown_parts.extend(
                    map(_markdown_text, _text_items(block.get("table_footnote")))
                )
            html_parts.extend(
                f'<p class="table-caption">{_escaped_text(caption)}</p>'
                for caption in _text_items(block.get("table_caption"))
            )
            html_parts.append(table_model_to_html(table))
            html_parts.extend(
                f'<p class="table-footnote">{_escaped_text(footnote)}</p>'
                for footnote in _text_items(block.get("table_footnote"))
            )
            continue
        if block_type in {"image", "figure", "chart", "seal", "table_unparsed"}:
            captions = _text_items(
                block.get("image_caption")
                or block.get("chart_caption")
                or block.get("table_caption")
            )
            footnotes = _text_items(
                block.get("image_footnote")
                or block.get("chart_footnote")
                or block.get("table_footnote")
            )
            body = str(
                block.get("text", "")
                if block_type == "table_unparsed"
                else figure_body_text(block)
            )
            image_ref = block.get("image")
            source = (
                image_ref.get("name")
                if isinstance(image_ref, dict)
                else block.get("img_path")
                or block.get("image_path")
                or block.get("src")
            )
            if include_markdown:
                caption_text = _markdown_text(" ".join(captions))
                if source:
                    markdown_parts.append(f"![{caption_text}]({source})")
                else:
                    markdown_parts.extend(map(_markdown_text, captions))
                if body:
                    markdown_parts.append(_markdown_text(body))
                markdown_parts.extend(map(_markdown_text, footnotes))
            html_parts.extend(
                f'<p class="image-caption">{_escaped_text(caption)}</p>'
                for caption in captions
            )
            if source:
                html_parts.append(
                    f'<img src="{html.escape(str(source), quote=True)}" alt="">'
                )
            if body:
                html_parts.append(f"<p>{_escaped_text(body)}</p>")
            html_parts.extend(
                f'<p class="image-footnote">{_escaped_text(note)}</p>'
                for note in footnotes
            )
            continue
        if block_type == "list":
            items = _text_items(block.get("list_items"))
            if items:
                if include_markdown:
                    markdown_parts.append(
                        "\n".join(f"- {_markdown_text(item)}" for item in items)
                    )
                html_parts.append(
                    "<ul>"
                    + "".join(f"<li>{_escaped_text(item)}</li>" for item in items)
                    + "</ul>"
                )
            continue

        text = str(
            block.get("text") or block.get("code_body") or block.get("content") or ""
        )
        if not text and block_type != "code":
            source = block.get("img_path")
            if source:
                if include_markdown:
                    markdown_parts.append(f"![]({source})")
                html_parts.append(
                    f'<img src="{html.escape(str(source), quote=True)}" alt="">'
                )
            continue
        escaped = _escaped_text(text)
        if block_type == "title":
            level = _heading_level(block.get("level", block.get("text_level")))
            if include_markdown:
                markdown_parts.append(f"{'#' * level} {_markdown_text(text)}")
            html_parts.append(f"<h{level}>{escaped}</h{level}>")
        elif block_type == "code":
            captions = _text_items(block.get("code_caption"))
            footnotes = _text_items(block.get("code_footnote"))
            if include_markdown:
                markdown_parts.extend(map(_markdown_text, captions))
                if text:
                    fence = "`" * max(
                        3, 1 + max(map(len, re.findall(r"`+", text)), default=0)
                    )
                    markdown_parts.append(f"{fence}\n{text}\n{fence}")
                markdown_parts.extend(map(_markdown_text, footnotes))
            html_parts.extend(f"<p>{_escaped_text(value)}</p>" for value in captions)
            if text:
                html_parts.append(f"<pre><code>{html.escape(text)}</code></pre>")
            html_parts.extend(f"<p>{_escaped_text(value)}</p>" for value in footnotes)
        elif block_type in {
            "equation",
            "formula",
            "interline_equation",
            "inline_equation",
        }:
            if include_markdown:
                markdown_parts.append(f"$${text}$$")
            html_parts.append(f'<div class="equation">{escaped}</div>')
        else:
            if include_markdown:
                markdown_parts.append(_markdown_text(text))
            html_parts.append(f"<p>{escaped}</p>")
    return raw_text, "\n\n".join(markdown_parts), "\n".join(html_parts)


def _raw_parts_from_content(
    content_list: list[Any],
    text_blocks: list[Any],
    *,
    cancelled: Callable[[int, int], bool],
    discarded_types: frozenset[str] = DISCARDED_BLOCK_TYPES,
) -> list[str] | None:
    by_content_id: dict[str, int] = {}
    by_content_index: dict[int, int] = {}
    for text_index, text_block in enumerate(text_blocks):
        if cancelled(text_index, 256):
            return None
        content_id = getattr(text_block, "content_id", None)
        content_index = getattr(text_block, "content_index", None)
        if isinstance(content_id, str) and content_id:
            by_content_id.setdefault(content_id, text_index)
        if isinstance(content_index, int):
            by_content_index.setdefault(content_index, text_index)

    used_text_indices: set[int] = set()
    raw_parts: list[str] = []
    for content_index, block in enumerate(content_list):
        if cancelled(content_index, 128):
            return None
        if not isinstance(block, dict):
            continue
        block_type = str(block.get("type", "text")).lower()
        block_id = block.get("block_id")
        text_index = by_content_id.get(block_id) if isinstance(block_id, str) else None
        if text_index is None:
            text_index = by_content_index.get(content_index)
        if (
            text_index is None
            and content_index < len(text_blocks)
            and content_index not in used_text_indices
            and getattr(text_blocks[content_index], "content_id", None) in {None, ""}
            and getattr(text_blocks[content_index], "content_index", None) is None
        ):
            text_index = content_index
        if text_index is not None:
            used_text_indices.add(text_index)
        if block_type in discarded_types:
            continue
        if block_type == "table":
            text = table_model_to_plain_text(table_model_from_block(block))
        elif text_index is not None:
            text = str(getattr(text_blocks[text_index], "text", "") or "")
        elif block_type == "list":
            text = "\n".join(_text_items(block.get("list_items")))
        elif block_type in {"image", "figure", "chart", "seal"}:
            text = str(block.get("text") or "") or "\n".join(
                _text_items(block.get("image_caption") or block.get("chart_caption"))
                + _text_items(block.get("image_body") or block.get("chart_body"))
                + _text_items(
                    block.get("image_footnote") or block.get("chart_footnote")
                )
            )
        else:
            text = str(
                block.get("text")
                or block.get("code_body")
                or block.get("content")
                or ""
            )
        annotation_type = "table" if block_type == "table_unparsed" else block_type
        if annotation_type in {"code", "table"}:
            raw_parts.extend(_text_items(block.get(f"{annotation_type}_caption")))
        if text:
            raw_parts.append(text)
        if annotation_type in {"code", "table"}:
            raw_parts.extend(_text_items(block.get(f"{annotation_type}_footnote")))

    for text_index, text_block in enumerate(text_blocks):
        if text_index in used_text_indices:
            continue
        if str(getattr(text_block, "label", "")).lower() in discarded_types:
            continue
        text = str(getattr(text_block, "text", "") or "")
        if text:
            raw_parts.append(text)
    return raw_parts


def rebuild_result_projections(result: Any) -> None:
    """Refresh raw/Markdown/HTML from content blocks and plain TextBlocks."""

    projections = build_result_projections(result)
    if projections is None:
        return
    result.raw_text, result.markdown_text, result.html_text = projections


def _text_items(value: Any) -> list[str]:
    if isinstance(value, str):
        return [value] if value else []
    if not isinstance(value, (list, tuple)):
        return []
    return [str(item) for item in value if str(item)]


def _markdown_text(value: str) -> str:
    """Escape semantic prose before adding Markdown structural syntax."""
    return re.sub(
        r"([\\`*_{}\[\]()#+\-.!|~])", r"\\\1", html.escape(value, quote=False)
    )


def _escaped_text(value: str) -> str:
    return html.escape(value).replace("\n", "<br>")


def _heading_level(value: Any) -> int:
    try:
        return min(max(int(value or 1), 1), 6)
    except (TypeError, ValueError):
        return 1


__all__ = [
    "build_result_projections",
    "rebuild_result_projections",
    "update_result_table_cell",
    "update_table_cell",
]
