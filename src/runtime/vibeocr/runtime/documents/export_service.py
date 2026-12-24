"""导出服务

支持将 OCR 结果导出为 Markdown、HTML、Word、Excel、纯文本格式。
"""

import io
import logging
import math
import ntpath
import os
import re
import shutil
import tempfile
from collections.abc import Callable
from contextlib import closing
from copy import copy
from dataclasses import dataclass
from functools import partial
from html import escape
from itertools import pairwise
from pathlib import Path
from statistics import median

from vibeocr.runtime.documents.tables.blocks import table_model_from_block
from vibeocr.runtime.documents.tables.contracts import CoordinateSpace, TableModelV1
from vibeocr.runtime.documents.tables.reducer import (
    build_result_projections,
    figure_body_text,
)
from vibeocr.runtime.documents.utils.html_images import embed_html_images
from vibeocr.runtime.documents.utils.html_tables import tables_from_result
from vibeocr.runtime.documents.utils.markdown_converter import (
    HTML_STYLE,
    relocate_markdown_images,
)
from vibeocr.runtime.recognition.models.ocr_result import (
    DISCARDED_BLOCK_TYPES,
    OCRResult,
)

logger = logging.getLogger(__name__)


def _office_fallback_tables(result: OCRResult) -> list[str]:
    # 两条版面管线在结构块中明确标识表格。原文和 Markdown 也可能只是
    # 代码示例，不能把其中的 HTML 字面量再导出为一张表。
    if result.content_list and result.pipeline_type in {
        "PP-StructureV3",
        "PaddleOCR-VL-Document",
    }:
        return []
    return tables_from_result(result)


def _relative_column_widths(table: TableModelV1) -> list[float]:
    """按逻辑列边界还原宽度。合并格只提供外边界，不均分内部列。"""
    if table.coordinate_space == CoordinateSpace.UNKNOWN or not table.column_count:
        return []
    edges: list[list[float]] = [[] for _ in range(table.column_count + 1)]
    for cell in table.cells:
        if cell.bbox is not None:
            edges[cell.column].append(cell.bbox[0])
            edges[cell.column + cell.colspan].append(cell.bbox[2])
    # 缺失或交叠的边界没有可靠比例，沿用 Office 原始布局。
    if not all(edges) or any(max(a) >= min(b) for a, b in pairwise(edges)):
        return []
    boundaries = [median(edge) for edge in edges]
    total = boundaries[-1] - boundaries[0]
    if not math.isfinite(total) or total <= 0:
        return []
    return [(b - a) / total for a, b in pairwise(boundaries)]


def _add_docx_picture(doc, data: bytes) -> bool:
    """仅损坏或无法识别的输入图片可降级；写 Word 文档时的 I/O 错误向上传递。"""
    from docx.image.exceptions import (
        InvalidImageStreamError,
        UnexpectedEndOfFileError,
        UnrecognizedImageError,
    )
    from docx.shared import Inches

    if data.startswith(b"\x89PNG\r\n\x1a\n"):
        from PIL import Image

        try:
            with Image.open(io.BytesIO(data), formats=["PNG"]) as image:
                image.load()
        except (OSError, SyntaxError, ValueError):
            return False

    try:
        doc.add_picture(io.BytesIO(data), width=Inches(5))
    except (InvalidImageStreamError, UnexpectedEndOfFileError, UnrecognizedImageError):
        return False
    return True


class XlsxCellTextTooLong(ValueError):
    """单元格文本超过 XLSX 写入器可完整保留的上限。"""

    MAX_LENGTH = 32_767


class XlsxTableRequired(ValueError):
    """请求生成数值副表，但结果中没有可写入的表格。"""


# 不推断货币、日期、指数、百分比或只有逗号的区域性小数。
_XLSX_DECIMAL = re.compile(
    r"-?(?:(?:0|[1-9][0-9]*)(?:\.[0-9]+)?|[1-9][0-9]{0,2}(?:,[0-9]{3})+\.[0-9]+)"
)


def _xlsx_add_numeric_sheet(wb, original, model: TableModelV1, index: int) -> None:
    """只修改副本，复用原表的合并、行高、相对列宽和文本保护。"""
    sheet = wb.copy_worksheet(original)
    sheet.title = f"数值 {index}"
    for anchor in model.cells:
        text = anchor.text
        if anchor.is_header or len(text) > 21 or not _XLSX_DECIMAL.fullmatch(text):
            continue
        plain = text.replace(",", "")
        whole, _, fraction = plain.partition(".")
        if len(whole.lstrip("-")) + len(fraction) > 15:
            continue
        number = float(plain) if fraction else int(plain)
        # Excel 数值有精度上限，不静默改变原值或负零。
        if (
            number == 0 and text.startswith("-")
        ) or f"{number:.{len(fraction)}f}" != plain:
            continue
        cell = sheet.cell(row=anchor.row + 1, column=anchor.column + 1)
        cell.value = number
        pattern = "#,##0" if "," in text else "0"
        cell.number_format = pattern + ("." + "0" * len(fraction) if fraction else "")


def _xlsx_set_text(cell, value: str) -> None:
    # openpyxl 会截断超长文本，并推断公式及错误值；保留 OCR 字面值。
    if isinstance(value, str) and len(value) > XlsxCellTextTooLong.MAX_LENGTH:
        raise XlsxCellTextTooLong("XLSX cell text exceeds the character limit")
    cell.value = value
    if isinstance(value, str):
        cell.data_type = "s"


def _xlsx_append_row(ws, values: list[str]) -> None:
    """以 OCR 原文追加一行。"""
    from openpyxl.cell import Cell

    cells = []
    for value in values:
        cell = Cell(ws)
        _xlsx_set_text(cell, value)
        cells.append(cell)
    ws.append(cells)


@dataclass(slots=True)
class ExportImageReport:
    """计入资产解析和格式写入阶段未能导出的图片。"""

    missing: int = 0


class ExportTargetExists(FileExistsError):
    """目标存在，调用方未授权覆盖。"""


class ExportCancelled(Exception):
    """准备工作已取消，尚未发布主文件。"""


def _publish_file(prepared: Path, target: Path, overwrite: bool) -> None:
    if overwrite:
        os.replace(prepared, target)
        return
    try:
        if os.name == "nt":
            os.rename(prepared, target)
        else:
            os.link(prepared, target)
    except FileExistsError as exc:
        raise ExportTargetExists() from exc


def _validate_office_document(prepared: Path, fmt: str) -> None:
    with prepared.open("rb") as stream:
        if fmt == "docx":
            from docx import Document

            if Document(stream).element.body is None:
                raise ValueError("prepared Word document has no body")
        else:
            from openpyxl import load_workbook

            with closing(load_workbook(stream, read_only=True)) as workbook:
                if not workbook.worksheets:
                    raise ValueError("prepared workbook has no worksheets")
                # 只读工作表延迟解析；读取所有行才能发现工作表尾部的损坏。
                for sheet in workbook.worksheets:
                    for _ in sheet.values:
                        pass


def _remove_export_dir(directory: Path) -> None:
    try:
        shutil.rmtree(directory)
    except OSError as exc:
        logger.warning(
            "无法清理导出临时目录: %s (errno=%s)", type(exc).__name__, exc.errno
        )


class ExportService:
    """OCR 结果导出服务"""

    SUPPORTED_FORMATS = ["markdown", "html", "txt", "docx", "xlsx", "xlsx_numeric"]

    @staticmethod
    def export(
        result: OCRResult, output_path: Path, fmt: str, *, overwrite: bool = False
    ) -> bool:
        """保留直接调用方的布尔返回约定。HTTP 用例使用 publish 的精确结果。"""
        try:
            ExportService.publish(result, output_path, fmt, overwrite=overwrite)
        except Exception as exc:
            logger.error("导出失败 [%s]: %s", fmt, type(exc).__name__)
            return False
        return True

    @staticmethod
    def publish(
        result: OCRResult,
        output_path: Path,
        fmt: str,
        *,
        overwrite: bool,
        cancelled: Callable[[], bool] | None = None,
        image_report: ExportImageReport | None = None,
    ) -> int:
        """同卷准备主文件和独立配图，仅在主文件发布的一刻提交。"""
        ExportService.check_target(output_path, fmt, overwrite)

        if any(
            isinstance(block, dict) and str(block.get("type", "")).lower() == "seal"
            for block in result.content_list
        ) or any(block.label.lower() == "seal" for block in result.text_blocks):
            from vibeocr.runtime.recognition.models.ocr_result_serializer import (
                ocr_result_from_payload,
                ocr_result_to_payload,
            )

            payload = ocr_result_to_payload(result)
            projected = ocr_result_from_payload(payload)
            result = copy(result)
            for field in (
                "content_list",
                "text_blocks",
                "raw_text",
                "markdown_text",
                "html_text",
                "text_with_scores",
                "low_confidence_items",
                "avg_score",
            ):
                setattr(result, field, getattr(projected, field))
            result.images = {
                name: value
                for name, value in result.images.items()
                if name in payload["images"]
            }

        output_path.parent.mkdir(parents=True, exist_ok=True)
        stage = Path(
            tempfile.mkdtemp(prefix=".vibeocr-export-", dir=output_path.parent)
        )
        assets: Path | None = None
        committed = False
        try:
            prepared = stage / output_path.name
            if fmt == "markdown":
                if any(isinstance(value, bytes) for value in result.images.values()):
                    assets = Path(
                        tempfile.mkdtemp(
                            prefix="vibeocr-images-", dir=output_path.parent
                        )
                    )
                ExportService._export_markdown(result, prepared, assets)
            elif fmt == "docx":
                skipped = ExportService._export_docx(result, prepared)
                if image_report is not None:
                    image_report.missing += skipped
            else:
                writer = {
                    "html": ExportService._export_html,
                    "txt": ExportService._export_txt,
                    "xlsx": ExportService._export_xlsx,
                    "xlsx_numeric": partial(
                        ExportService._export_xlsx, numeric_tables=True
                    ),
                }[fmt]
                if not writer(result, prepared):
                    raise ValueError("export writer did not finish")
            if fmt in {"docx", "xlsx", "xlsx_numeric"}:
                _validate_office_document(prepared, fmt)
            # 回执大小取自本次准备文件；提交之后目标可能已再次被替换。
            size = prepared.stat().st_size
            if cancelled is not None and cancelled():
                raise ExportCancelled()
            _publish_file(prepared, output_path, overwrite)
            committed = True
            return size
        finally:
            if assets is not None and not committed:
                _remove_export_dir(assets)
            _remove_export_dir(stage)

    @staticmethod
    def check_target(output_path: Path, fmt: str, overwrite: bool) -> None:
        if fmt not in ExportService.SUPPORTED_FORMATS:
            raise ValueError("unsupported export format")
        if output_path.name in {"", ".", ".."} or ntpath.isreserved(output_path.name):
            raise ValueError("invalid export filename")
        if not overwrite and output_path.exists():
            raise ExportTargetExists()

    @staticmethod
    def get_output_filename(source_name: str, fmt: str) -> str:
        """根据源文件名和格式生成输出文件名"""
        stem = Path(source_name).stem
        ext_map = {
            "markdown": ".md",
            "html": ".html",
            "txt": ".txt",
            "docx": ".docx",
            "xlsx": ".xlsx",
            "xlsx_numeric": ".xlsx",
        }
        return stem + ext_map.get(fmt, ".txt")

    @staticmethod
    def get_unique_output_path(output_path: Path) -> Path:
        """如果文件已存在，自动追加 _1, _2 ... 后缀避免覆盖"""
        if not output_path.exists():
            return output_path
        stem = output_path.stem
        suffix = output_path.suffix
        parent = output_path.parent
        counter = 1
        while True:
            candidate = parent / f"{stem}_{counter}{suffix}"
            if not candidate.exists():
                return candidate
            counter += 1

    @staticmethod
    def _export_markdown(
        result: OCRResult, output_path: Path, assets: Path | None
    ) -> None:
        """图片在本次独占目录完整写入后，把引用写入待发布的 Markdown。"""
        content = result.markdown_text or result.raw_text
        if assets is not None:
            written_names: set[str] = set()
            for name, data in result.images.items():
                if not isinstance(data, bytes):
                    continue
                parts = name.split("/")
                if any(
                    part in {"", ".", ".."} or ntpath.isreserved(part) or "\\" in part
                    for part in parts
                ):
                    raise ValueError("invalid export image name")
                dest = assets.joinpath(*parts)
                dest.parent.mkdir(parents=True, exist_ok=True)
                with dest.open("xb") as stream:
                    stream.write(data)
                written_names.add(name)
            content = relocate_markdown_images(content, assets.name, written_names)
        output_path.write_text(content, encoding="utf-8")

    @staticmethod
    def _export_html(result: OCRResult, output_path: Path) -> bool:
        """导出为 HTML（内嵌 base64 图片）"""
        html_body = result.html_text or f"<pre>{escape(result.raw_text)}</pre>"
        content_list = list(getattr(result, "content_list", []) or [])
        has_structured_table = any(
            isinstance(block, dict)
            and block.get("type") == "table"
            and (
                block.get("table")
                or block.get("table_body")
                or block.get("html")
                or (block.get("source") or {}).get("source_html")
            )
            for block in content_list
        )
        if has_structured_table or any(
            isinstance(block, dict) and block.get("type") == "seal"
            for block in content_list
        ):
            projections = build_result_projections(
                result,
                include_raw=False,
                include_markdown=False,
            )
            if projections is None:
                raise RuntimeError("structured HTML projection was cancelled")
            html_body = projections[2]

        html_body = embed_html_images(html_body, result.images)

        full_html = (
            "<!DOCTYPE html>\n<html lang='zh-CN'>\n<head>\n"
            "<meta charset='utf-8'>\n"
            "<meta name='viewport' content='width=device-width, initial-scale=1'>\n"
            f"<title>{escape(output_path.stem)}</title>\n"
            f"{HTML_STYLE}\n"
            f"</head>\n<body>\n{html_body}\n</body>\n</html>"
        )

        output_path.write_text(full_html, encoding="utf-8")
        logger.debug("导出 HTML: %s", output_path)
        return True

    @staticmethod
    def _export_txt(result: OCRResult, output_path: Path) -> bool:
        """导出为纯文本"""
        content = result.raw_text or result.markdown_text
        output_path.write_text(content, encoding="utf-8")
        logger.debug("导出纯文本: %s", output_path)
        return True

    @staticmethod
    def _office_blocks(result: OCRResult) -> list[dict]:
        """把扩展结果块映射到两种 Office 写入器共同支持的正文与图片。"""
        blocks: list[dict] = []
        for block in getattr(result, "content_list", []) or []:
            kind = block.get("type", "text")
            if kind in {"doc_title", "paragraph_title"}:
                blocks.append({**block, "type": "title"})
            elif kind == "formula":
                blocks.append({**block, "type": "equation"})
            elif result.pipeline_type == "PP-StructureV3" and kind in {
                "abstract",
                "algorithm",
                "content",
                "figure_title",
                "footnote",
                "formula_number",
                "number",
                "reference",
                "reference_content",
                "vision_footnote",
            }:
                # PP-DocLayoutV4 保留版面标签，文字仍在 text 字段中。
                blocks.append({**block, "type": "text"})
            elif kind == "index" or (
                result.pipeline_type in {"PP-StructureV3", "PaddleOCR-VL-Document"}
                and kind in DISCARDED_BLOCK_TYPES - {"seal"}
            ):
                blocks.append({**block, "type": "text"})
            elif (
                kind in {"chart", "seal", "table_unparsed"}
                or (
                    kind == "image"
                    and ("image_body" in block or "image_footnote" in block)
                )
                or (
                    kind == "code"
                    and (
                        "code_caption" in block
                        or "code_footnote" in block
                        or result.pipeline_type == "PaddleOCR-VL-Document"
                    )
                )
            ):
                prefix = "table" if kind == "table_unparsed" else kind
                for caption in block.get(f"{prefix}_caption") or []:
                    if caption:
                        blocks.append({"type": "text", "text": caption})
                if block.get("img_path"):
                    blocks.append(
                        {
                            "type": "image",
                            "img_path": block["img_path"],
                            "text": "表格图片" if prefix == "table" else "图片",
                        }
                    )
                if kind in {"image", "chart"}:
                    body = figure_body_text(block)
                elif kind == "table_unparsed":
                    body = block.get("text", "")
                else:
                    body = block.get(f"{kind}_body") or block.get("text", "")
                if body:
                    blocks.append(
                        {"type": "code", "code_body": body}
                        if kind == "code"
                        else {"type": "text", "text": body}
                    )
                for footnote in block.get(f"{prefix}_footnote") or []:
                    if footnote:
                        blocks.append({"type": "text", "text": footnote})
            elif kind == "equation" and not block.get("text") and block.get("img_path"):
                blocks.append(
                    {"type": "image", "img_path": block["img_path"], "text": "公式图片"}
                )
            else:
                blocks.append(block)
        return blocks

    @staticmethod
    def _export_docx(result: OCRResult, output_path: Path) -> int:
        """写入 Word 文档，返回无法嵌入的图像引用数。"""
        from docx import Document  # type: ignore[import-untyped]
        from docx.shared import Pt  # type: ignore[import-untyped]

        doc = Document()
        skipped_images = 0
        content_list = ExportService._office_blocks(result)
        table_written = False
        written_table_htmls: set[str] = set()

        if content_list:
            for block in content_list:
                block_type = block.get("type", "text")
                text = block.get("text", "")

                if block_type == "seal" or (
                    result.pipeline_type
                    not in {"PP-StructureV3", "PaddleOCR-VL-Document"}
                    and block_type in DISCARDED_BLOCK_TYPES
                ):
                    continue
                if block_type == "title":
                    level = min(block.get("level", 1), 6)
                    doc.add_heading(text, level=level)
                elif block_type == "text":
                    text_level = block.get("text_level")
                    if text_level and 1 <= text_level <= 6:
                        doc.add_heading(text, level=text_level)
                    elif text:
                        doc.add_paragraph(text)
                elif block_type == "table":
                    table_captions = block.get("table_caption") or []
                    if table_captions:
                        doc.add_paragraph(" ".join(table_captions), style="Caption")
                    html = block.get("table_body", "") or block.get("html", "")
                    if block.get("table") or html:
                        written_table_htmls.add(html)
                        table_written = (
                            ExportService._add_table_model_to_docx(
                                doc,
                                ExportService._table_model_from_block(
                                    block,
                                    fallback_table_id=f"table-{len(written_table_htmls)}",
                                ),
                            )
                            or table_written
                        )
                    table_footnotes = block.get("table_footnote") or []
                    for fn in table_footnotes:
                        if fn:
                            p = doc.add_paragraph(fn)
                            for run in p.runs:
                                run.font.size = Pt(9)
                elif block_type in ("image", "figure"):
                    img_path = block.get("img_path", "")
                    caption = (
                        block.get("image_caption") or block.get("chart_caption") or []
                    )
                    images = result.images or {}
                    img_added = False
                    if img_path and img_path in images:
                        data = images[img_path]
                        if isinstance(data, bytes):
                            img_added = _add_docx_picture(doc, data)
                            if not img_added:
                                skipped_images += 1
                    if not img_added:
                        label = " ".join(caption) if caption else text
                        if label:
                            doc.add_paragraph(f"[图片: {label}]")
                elif block_type in (
                    "equation",
                    "interline_equation",
                    "inline_equation",
                ):
                    if text:
                        p = doc.add_paragraph()
                        run = p.add_run(text)
                        run.font.name = "Consolas"
                        run.font.size = Pt(11)
                elif block_type == "list":
                    items = block.get("list_items", [])
                    for item in items:
                        doc.add_paragraph(item, style="List Bullet")
                elif block_type == "code":
                    body = block.get("code_body", "")
                    if body:
                        doc.add_paragraph(body, style="No Spacing")

        # 兜底：content_list 无 table 块时，从 html_text/markdown_text/text_blocks/
        # raw_text 提取表格 HTML 补写为 Word 表格。
        if not table_written:
            for html in _office_fallback_tables(result):
                if html in written_table_htmls:
                    continue
                written_table_htmls.add(html)
                ExportService._add_table_model_to_docx(
                    doc,
                    ExportService._table_model_from_block(
                        {"type": "table", "table_body": html},
                        fallback_table_id=f"table-{len(written_table_htmls)}",
                    ),
                )

        if not content_list and not written_table_htmls:
            # 无结构化内容时，原始文字与空白必须原样保留。
            text = result.raw_text or result.markdown_text
            for line in text.split("\n"):
                doc.add_paragraph(line)

        doc.save(str(output_path))
        logger.debug("导出 Word: %s", output_path)
        return skipped_images

    @staticmethod
    def _add_table_model_to_docx(doc, table_model: TableModelV1) -> bool:
        """把 canonical 表格写成带原生合并单元格的 docx 表格。

        Returns:
            是否成功写入了至少一个表格（无有效行时返回 False）。
        """
        if table_model.row_count == 0 or table_model.column_count == 0:
            return False

        table = doc.add_table(
            rows=table_model.row_count,
            cols=table_model.column_count,
        )
        table.style = "Table Grid"

        # Table.cell() 每次都会遍历整张表。合并区域互不重叠，可先按原坐标定位。
        rows = [row.cells for row in table.rows]
        widths = _relative_column_widths(table_model)
        if widths:
            available = sum(column.width or 0 for column in table.columns)
            table.autofit = False
            for index, ratio in enumerate(widths):
                width = round(available * ratio)
                table.columns[index].width = width
                for row_cells in rows:
                    row_cells[index].width = width
        for cell in table_model.cells:
            anchor = rows[cell.row][cell.column]
            if cell.rowspan > 1 or cell.colspan > 1:
                anchor = anchor.merge(
                    rows[cell.row + cell.rowspan - 1][cell.column + cell.colspan - 1]
                )
            anchor.text = cell.text
        return True

    @staticmethod
    def _export_xlsx(
        result: OCRResult, output_path: Path, *, numeric_tables: bool = False
    ) -> bool:
        """导出为 Excel"""
        from openpyxl import Workbook

        wb = Workbook()
        ws_text = wb.active
        if ws_text is None:
            ws_text = wb.create_sheet("Sheet")
        content_list = ExportService._office_blocks(result)

        table_count = 0
        has_text = False
        written_table_htmls: set[str] = set()

        if content_list:
            for block in content_list:
                block_type = block.get("type", "text")
                text = block.get("text", "")

                if block_type == "seal" or (
                    result.pipeline_type
                    not in {"PP-StructureV3", "PaddleOCR-VL-Document"}
                    and block_type in DISCARDED_BLOCK_TYPES
                ):
                    continue
                if block_type == "table":
                    table_captions = block.get("table_caption") or []
                    if table_captions:
                        if not has_text:
                            has_text = True
                            ws_text.title = "文本汇总"
                        _xlsx_append_row(
                            ws_text, [f"[表格标题] {' '.join(table_captions)}"]
                        )
                    html = block.get("table_body", "") or block.get("html", "")
                    if block.get("table") or html:
                        written_table_htmls.add(html)
                        table_count = ExportService._write_xlsx_table_sheet(
                            wb,
                            ExportService._table_model_from_block(
                                block,
                                fallback_table_id=f"table-{table_count + 1}",
                            ),
                            table_count,
                            numeric_tables=numeric_tables,
                        )
                    table_footnotes = block.get("table_footnote") or []
                    if table_footnotes:
                        if not has_text:
                            has_text = True
                            ws_text.title = "文本汇总"
                        _xlsx_append_row(
                            ws_text, [f"[表格脚注] {' '.join(table_footnotes)}"]
                        )

                elif block_type == "title" and text:
                    if not has_text:
                        has_text = True
                        ws_text.title = "文本汇总"
                    _xlsx_append_row(ws_text, [f"[标题] {text}"])

                elif block_type == "text" and text:
                    if not has_text:
                        has_text = True
                        ws_text.title = "文本汇总"
                    text_level = block.get("text_level")
                    if text_level:
                        _xlsx_append_row(ws_text, [f"{'#' * text_level} {text}"])
                    else:
                        _xlsx_append_row(ws_text, [text])

                elif block_type in ("image", "figure"):
                    if not has_text:
                        has_text = True
                        ws_text.title = "文本汇总"
                    caption = (
                        block.get("image_caption") or block.get("chart_caption") or []
                    )
                    label = " ".join(caption) if caption else text
                    if label:
                        _xlsx_append_row(ws_text, [f"[图片: {label}"])

                elif block_type == "equation" and text:
                    if not has_text:
                        has_text = True
                        ws_text.title = "文本汇总"
                    _xlsx_append_row(ws_text, [f"[公式] {text}"])

                elif block_type == "list":
                    items = block.get("list_items", [])
                    if items:
                        if not has_text:
                            has_text = True
                            ws_text.title = "文本汇总"
                        for item in items:
                            _xlsx_append_row(ws_text, [f"• {item}"])

                elif block_type == "code":
                    body = block.get("code_body", "")
                    if body:
                        if not has_text:
                            has_text = True
                            ws_text.title = "文本汇总"
                        _xlsx_append_row(ws_text, [f"[代码] {body}"])

        # 数值副表必须与用户看到的结构化表格一一对应。正文中的 HTML 不能代替空表。
        if numeric_tables and not table_count:
            raise XlsxTableRequired("No table for numeric Excel export")

        # 兜底：content_list 无 table 块时，从 html_text/markdown_text/text_blocks
        # 提取表格 HTML，补写为工作表（前后端分离下表格可能只存活在 html_text）。
        if table_count == 0:
            for html in _office_fallback_tables(result):
                if html in written_table_htmls:
                    continue
                written_table_htmls.add(html)
                table_count = ExportService._write_xlsx_table_sheet(
                    wb,
                    ExportService._table_model_from_block(
                        {"type": "table", "table_body": html},
                        fallback_table_id=f"table-{table_count + 1}",
                    ),
                    table_count,
                )

        if not content_list and table_count == 0:
            # 表格已在上方解析；纯文本中的尖括号不是 HTML 标记。
            ws_text.title = "文本"
            text = result.raw_text or result.markdown_text
            for line in text.split("\n"):
                _xlsx_append_row(ws_text, [line])

        if not has_text and table_count > 0:
            if "Sheet" in wb.sheetnames:
                del wb["Sheet"]

        if numeric_tables:
            wb.active = wb["数值 1"]
        wb.save(str(output_path))
        logger.debug("导出 Excel: %s", output_path)
        return True

    @staticmethod
    def _write_xlsx_table_sheet(
        wb, table_model: TableModelV1, table_count: int, *, numeric_tables: bool = False
    ) -> int:
        """把 canonical 表格写成一个「表格 N」工作表，返回新的 table_count。

        无有效行时计数不变（也不创建空工作表）。
        """
        from openpyxl.styles import Alignment
        from openpyxl.utils import get_column_letter

        if not table_model.row_count or (numeric_tables and not table_model.cells):
            return table_count
        table_count += 1
        ws = wb.create_sheet(title=f"表格 {table_count}")
        # 比例映射到平均 15 字符的列宽，窄序号列与极宽备注列保留可读范围。
        for index, ratio in enumerate(_relative_column_widths(table_model), 1):
            ws.column_dimensions[get_column_letter(index)].width = min(
                80, max(5, 15 * table_model.column_count * ratio)
            )
        wrap = Alignment(wrap_text=True)
        multiline: dict[tuple[int, int], int] = {}
        for anchor in table_model.cells:
            row = anchor.row + 1
            cell = ws.cell(row=row, column=anchor.column + 1)
            _xlsx_set_text(cell, anchor.text)
            if "\n" in anchor.text or "\r" in anchor.text:
                cell.alignment = wrap
                lines = (
                    anchor.text.replace("\r\n", "\n").replace("\r", "\n").count("\n")
                    + 1
                )
                region = (anchor.rowspan, row)
                multiline[region] = max(lines, multiline.get(region, 0))
        # 先给普通行足够的高度。纵向合并区域仅补足各行已有高度之和的差额。
        line_height = ws.sheet_format.defaultRowHeight
        heights: dict[int, float] = {}
        for (span, first_row), lines in sorted(multiline.items()):
            rows = range(first_row, first_row + span)
            missing = line_height * lines - sum(
                heights.get(r, line_height) for r in rows
            )
            for r in reversed(rows):
                if missing <= 0:
                    break
                height = heights.get(r, line_height)
                growth = min(missing, 409 - height)  # Excel 单行最高 409 磅。
                if growth > 0:
                    heights[r] = height + growth
                    ws.row_dimensions[r].height = heights[r]
                    missing -= growth
        for min_row, min_col, max_row, max_col in table_model.merged_ranges():
            ws.merge_cells(
                start_row=min_row + 1,
                start_column=min_col + 1,
                end_row=max_row + 1,
                end_column=max_col + 1,
            )
        if numeric_tables:
            _xlsx_add_numeric_sheet(wb, ws, table_model, table_count)
        return table_count

    @staticmethod
    def _table_model_from_block(block: dict, *, fallback_table_id: str) -> TableModelV1:
        if isinstance(block.get("table"), dict):
            return table_model_from_block(
                block,
                fallback_table_id=fallback_table_id,
            )

        html = (
            block.get("table_body")
            or block.get("html")
            or (block.get("source") or {}).get("source_html")
        )
        if isinstance(html, str) and "<table" not in html.lower():
            normalized_block = dict(block)
            normalized_block["table_body"] = f"<table>{html}</table>"
            block = normalized_block
        return table_model_from_block(
            block,
            fallback_table_id=fallback_table_id,
        )
