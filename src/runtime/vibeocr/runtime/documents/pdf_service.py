"""PDF 操作服务（无状态工具层）

所有方法为 @staticmethod，接收 fitz.Document / PdfDocument 参数，不持有任何实例状态。
"""

from __future__ import annotations

import logging
import math
import os
import tempfile
from pathlib import Path
from typing import TYPE_CHECKING, Any, Literal, NamedTuple

import numpy as np
import pymupdf as fitz

if TYPE_CHECKING:
    from collections.abc import Callable

from vibeocr.runtime.documents.models.pdf_document import (
    PdfDocument,
    PdfPageInfo,
    TextLayerInfo,
)
from vibeocr.runtime.documents.page_copy import insert_copy_pages, require_page_copy
from vibeocr.runtime.documents.pdf_resource_graft import PageResourceGraft
from vibeocr.runtime.documents.text_layer_policy import require_line_geometry
from vibeocr.runtime.documents.utils.cjk_font_resolver import _CJK_RESOLVER
from vibeocr.runtime.recognition.models.ocr_result import TextBlock

if TYPE_CHECKING:
    from vibeocr.runtime.documents.wire_schemas import PageInspectResponse

logger = logging.getLogger(__name__)


class TextLayerBatchError(RuntimeError):
    """A page commit failed after earlier pages may have committed."""

    def __init__(self, message: str, results: dict[int, tuple[int, int]]) -> None:
        super().__init__(message)
        self.results = dict(results)


# insert_textbox 单行所需的最小矩形高度系数（实测：CJK≈1.58，Helvetica≈1.67，
# 含行距/上下内边距）。fontsize × LINE_LEADING ≤ rect.height 才能在首次
# insert_textbox 调用就放下文本（rc≥0 才真正写入；rc<0 时不写入任何字符，
# 只触发后续字号重试或 insert_text 兜底）。此前的 font_size_ratio=0.8 算出
# fontsize=height×0.8，恒满足不了 height ≥ fontsize×1.6，导致几乎每个块都
# 走重试缩字号（写入字号偏小、选中框与可见文字不匹配）甚至兜底 insert_text
# （窄/高块文字横向大幅溢出到无关区域 → 「严重偏离」）。
_LINE_LEADING = 1.6

# insert_text 单点写入的 ink（实际墨迹像素）回退几何系数（CJK 字体实测）：
#   ink_height / fontsize ≈ 0.955  （墨迹高度，OCR bbox 检测的就是这个）
#   (baseline_y - ink_top) / fontsize ≈ 0.83   （基线在墨迹顶部下方 0.83×fs）
#   (ink_bottom - baseline_y) / fontsize ≈ 0.125（基线下方少许下伸部分）
# 仅在无法取得真实字体时使用；正常子集字体必须按 glyph bbox 计算。拉丁大写字母的
# ink_height / fontsize 约为 0.78，若误用 CJK 的 0.955，实际字形只会覆盖 OCR 框约 82%。
_FALLBACK_INK_RATIO = 0.955
_FALLBACK_ASCENT_RATIO = 0.83


class PdfSaveError(RuntimeError):
    """A save failure with an explicit disk commit and editable recovery handle."""

    def __init__(
        self,
        message: str,
        *,
        path: str,
        committed: bool,
        new_doc: fitz.Document | None = None,
        recovery_path: str | None = None,
    ) -> None:
        state = (
            "saved to disk; session recovery failed" if committed else "not committed"
        )
        super().__init__(f"{state}: {message}; target={path}; recovery={recovery_path}")
        self.path = path
        self.committed = committed
        self.new_doc = new_doc
        self.recovery_path = recovery_path


class SaveResult(NamedTuple):
    rewritten_pages: list[int]
    path: str | None
    # 全量压缩覆盖原文件时，doc 必须关闭重开（Windows 锁），新 doc 通过此字段
    # 返回，由调用方更新 session.doc 引用。增量保存同样刷新句柄。
    new_doc: fitz.Document | None = None


class PdfService:
    # 词级 redact 的最大循环轮数。绝大多数页 1 轮清零；仅嵌套/合并异常的
    # 文本结构需多轮。内部常量，不暴露为用户配置。
    _DELETE_LAYER_MAX_ROUNDS = 5
    _INCREMENTAL_MARKER_SUFFIX = ".vibeocr-incremental"

    # ---- open / save ------------------------------------------------

    @staticmethod
    def open_doc(file_path: str) -> tuple[fitz.Document, PdfDocument]:
        """打开 PDF 并返回 (fitz.Document, PdfDocument)。

        只做 fitz.open + 创建轻量占位页(rotation=0,不逐页读 doc[i])。
        真实 rotation 及文字层信息由 PDF 后端子进程在 /load 路由逐页填充,
        避免打开大 PDF 时遍历每页阻塞。
        """
        if not Path(file_path).exists():
            raise FileNotFoundError(f"文件不存在: {file_path}")

        PdfService._recover_interrupted_incremental(file_path)
        doc = fitz.open(file_path)
        if doc.is_encrypted:
            doc.close()
            raise RuntimeError("不支持加密 PDF 文件")

        pdf_document = PdfDocument(file_path=file_path)
        # 创建轻量占位页面(rotation=0),避免逐页读 doc[i] 解析页对象。
        # 详细的页面信息(rotation / 文字层 / is_scanned)由 PDF 后端 /load 路由逐页填充。
        pdf_document.pages = [PdfPageInfo(page_index=i) for i in range(doc.page_count)]
        return doc, pdf_document

    @staticmethod
    def save(
        doc: fitz.Document,
        pdf_document: PdfDocument,
        path: str | None = None,
        pdf_settings: object | None = None,
    ) -> fitz.Document | None:
        """Save the current content; callers must adopt a returned fresh handle."""
        return PdfService.save_with_rewrite(
            doc, pdf_document, path, pdf_settings, rewrite_text_layers=False
        ).new_doc

    @staticmethod
    def _check_target_recovery(doc: fitz.Document, path: str) -> None:
        marker = Path(os.path.abspath(path) + PdfService._INCREMENTAL_MARKER_SUFFIX)
        try:
            pending = marker.exists()
        except OSError as error:
            raise PdfSaveError(
                str(error), path=os.path.abspath(path), committed=False, new_doc=doc
            ) from error
        if pending:
            raise PdfSaveError(
                "Target has an interrupted save; open it to recover or choose another path",
                path=os.path.abspath(path),
                committed=False,
                new_doc=doc,
                recovery_path=str(marker),
            )

    @staticmethod
    def _save_full(
        doc: fitz.Document, path: str, *, compress: bool, clean: bool
    ) -> None:
        # MuPDF clears incremental bookkeeping even on copy-export/full-save attempts.
        doc._vibeocr_incremental_unsafe = True
        doc.save(
            path,
            garbage=3,
            deflate=compress,
            clean=clean,
            encryption=0,
            use_objstms=1 if compress else 0,
            compression_effort=1,
        )
        with open(path, "r+b") as stream:
            os.fsync(stream.fileno())

    @staticmethod
    def _reopen_saved(doc: fitz.Document, path: str) -> fitz.Document:
        try:
            fresh = fitz.open(path)
        except Exception as error:
            recovered = doc if not doc.is_closed else None
            if recovered is None:
                try:
                    recovered = fitz.open(
                        stream=Path(path).read_bytes(), filetype="pdf"
                    )
                except Exception:
                    logger.exception("Cannot recover committed PDF handle: %s", path)
            raise PdfSaveError(
                str(error),
                path=path,
                committed=True,
                new_doc=recovered,
                recovery_path=path,
            ) from error
        try:
            if not doc.is_closed:
                doc.close()
        except Exception as error:
            if doc.is_closed:
                return fresh
            fresh.close()
            raise PdfSaveError(
                str(error), path=path, committed=True, new_doc=doc, recovery_path=path
            ) from error
        return fresh

    @staticmethod
    def _compress_in_place(
        doc: fitz.Document,
        save_path: str,
        clean: bool = False,
        *,
        compress: bool = True,
    ) -> fitz.Document:
        """Stage, close, atomically replace, reopen; never undo a completed commit."""
        PdfService._check_target_recovery(doc, save_path)
        target = Path(save_path)
        fd, temporary = tempfile.mkstemp(
            prefix=f".{target.name}.", suffix=".tmp", dir=target.parent
        )
        os.close(fd)
        keep_stage = False
        try:
            PdfService._save_full(doc, temporary, compress=compress, clean=clean)
            try:
                PdfService._check_target_recovery(doc, save_path)
                doc.close()
                Path(temporary).replace(target)
            except PdfSaveError:
                raise
            except Exception as error:
                recovered = doc if not doc.is_closed else None
                if recovered is None:
                    try:
                        # A memory handle releases the stage and cannot incrementally
                        # append against the old source's now unrelated xref table.
                        recovered = fitz.open(
                            stream=Path(temporary).read_bytes(), filetype="pdf"
                        )
                    except Exception:
                        keep_stage = True
                        logger.exception("Editable PDF retained at %s", temporary)
                raise PdfSaveError(
                    str(error),
                    path=save_path,
                    committed=False,
                    new_doc=recovered,
                    recovery_path=temporary if keep_stage else None,
                ) from error
            return PdfService._reopen_saved(doc, save_path)
        finally:
            if not keep_stage:
                try:
                    Path(temporary).unlink(missing_ok=True)
                except OSError:
                    logger.warning(
                        "Cannot remove PDF stage: %s", temporary, exc_info=True
                    )

    @staticmethod
    def save_with_rewrite(
        doc: fitz.Document,
        pdf_document: PdfDocument,
        path: str | None = None,
        pdf_settings: object | None = None,
        *,
        rewrite_text_layers: bool = True,
        copy_export: bool = False,
        overwrite: bool = True,
        rebind_target: bool = False,
        copy_pages: list[int] | None = None,
    ) -> SaveResult:
        """Optionally rewrite OCR text, then save using the shared full-save profile.

        Compression-off appends only through a safe file-backed handle. Full saves
        stage beside the target; copy preserves the application's binding and dirty
        state. A successful append or rebind returns a replacement live handle.
        """
        from vibeocr.runtime.documents.models.pdf_ocr_options import PdfGlobalSettings

        settings = pdf_settings if pdf_settings is not None else PdfGlobalSettings()
        compress = getattr(settings, "compress_on_save", True)
        if copy_pages is not None:
            require_page_copy(
                copy_pages,
                path=path,
                copy_export=copy_export,
                overwrite=overwrite,
                rewrite_text_layers=rewrite_text_layers,
                rebind_target=rebind_target,
            )
            copy_pages = sorted(copy_pages)
            if copy_pages[-1] >= doc.page_count:
                raise ValueError("Page copy selection exceeds current document")
        if copy_export and rebind_target:
            raise ValueError("copy export cannot rebind the target")
        if rewrite_text_layers:
            for info in pdf_document.pages:
                require_line_geometry(blocks=info.ocr_text_blocks)
        if not overwrite and path is None:
            raise ValueError("no-clobber requires an explicit new target")
        if copy_export and (path is None or rewrite_text_layers):
            raise ValueError("copy export requires a target and the current text layer")
        if (
            copy_export
            and pdf_document.file_path
            and os.path.normcase(os.path.abspath(path))
            == os.path.normcase(os.path.abspath(pdf_document.file_path))
        ):
            raise ValueError("copy export cannot replace the document target")
        # The model owns the logical target; the live handle may still name an
        # older source after a committed Save As whose reopen failed.
        target_path = path or pdf_document.file_path
        same_binding = bool(
            target_path
            and pdf_document.file_path
            and os.path.normcase(os.path.abspath(target_path))
            == os.path.normcase(os.path.abspath(pdf_document.file_path))
        )
        same_handle = bool(
            target_path
            and doc.name
            and os.path.normcase(os.path.abspath(target_path))
            == os.path.normcase(os.path.abspath(doc.name))
        )
        if same_handle and not overwrite:
            raise FileExistsError(target_path)
        if target_path:
            PdfService._check_target_recovery(doc, target_path)

        # clean_on_save 决定全量压缩时是否深度清理内容流。默认 False：加文字层
        # 是纯增量场景，clean=True 会解压并重写扫描件内容流，叠加 MuPDF 无法保留
        # ObjStm/CrossRefStream 压缩，可使 1.6MB 扫描件膨胀到 3MB+。
        clean = getattr(settings, "clean_on_save", False)

        try:
            # 整文档一次聚合子集字体：把所有有 OCR 块的页字符汇成一个子集，
            # 全文档共享单一字体对象，避免每页一份独立子集放大体积。
            # （探测失败为 None → rewrite_text_layer 内部回退 china-s。）
            target_pages = (
                [info for info in pdf_document.pages if info.ocr_text_blocks]
                if rewrite_text_layers
                else []
            )
            shared_font_path: str | None = None
            if target_pages:
                all_chars = "".join(
                    b.text
                    for info in target_pages
                    for b in info.ocr_text_blocks
                    if b.text
                )
                shared_font_path = _CJK_RESOLVER.resolve(all_chars)

            from vibeocr.runtime.recognition.models.ocr_result_serializer import (
                text_block_to_dict,
            )

            rewritten: list[int] = []
            for offset in range(0, len(target_pages), 16):
                data = [
                    {
                        "page": info.page_index,
                        "ocr_result": {
                            "preproc_angle": info.ocr_preproc_angle,
                            "text_blocks": [
                                text_block_to_dict(block)
                                for block in info.ocr_text_blocks
                            ],
                        },
                    }
                    for info in target_pages[offset : offset + 16]
                ]
                results = PdfService.add_text_layer_batch(
                    doc,
                    pdf_document,
                    data,
                    pdf_settings=settings,
                    overwrite=True,
                    font_path=shared_font_path,
                )
                if any(not count[0] for count in results.values()):
                    raise RuntimeError("文字层重写未成功，保留未提交页原层")
                rewritten.extend(page for page, count in results.items() if count[0])

            new_doc: fitz.Document | None = None
            if target_path is None:
                return SaveResult(rewritten, None)
            need_full = pdf_document.has_structural_change or compress or clean
            if same_binding and not copy_export and overwrite and not need_full:
                incremental = PdfService.save_incremental(doc, target_path)
                if incremental is not False:
                    new_doc = incremental
            if new_doc is None and same_handle:
                # Only the actual live handle determines Windows file locking.
                new_doc = PdfService._compress_in_place(
                    doc, target_path, clean=clean, compress=compress
                )
            elif new_doc is None:
                # 另存也先写相邻临时文件，再提交；失败时编辑模型仍 dirty。
                target = Path(target_path)
                fd, temporary = tempfile.mkstemp(
                    prefix=f".{target.name}.", suffix=".tmp", dir=target.parent
                )
                os.close(fd)
                try:
                    if copy_pages is None:
                        PdfService._save_full(
                            doc, temporary, compress=compress, clean=clean
                        )
                    else:
                        with fitz.open() as subset:
                            insert_copy_pages(subset, doc, copy_pages)
                            if subset.page_count != len(copy_pages):
                                raise RuntimeError("Incomplete page copy")
                            PdfService._save_full(
                                subset, temporary, compress=compress, clean=clean
                            )
                    PdfService._check_target_recovery(doc, str(target))
                    if overwrite:
                        Path(temporary).replace(target)
                    elif os.name == "nt":
                        # Windows rename is atomic and refuses an existing destination.
                        os.rename(temporary, target)
                    else:
                        # Both names are on the same filesystem; link is a no-clobber commit.
                        os.link(temporary, target)
                    if not copy_export and (rebind_target or same_binding):
                        # Open the committed PDF before releasing the old source handle.
                        # Subsequent saves/another entry opening the old source remain safe.
                        new_doc = PdfService._reopen_saved(doc, str(target))
                finally:
                    try:
                        Path(temporary).unlink(missing_ok=True)
                    except OSError:
                        logger.warning(
                            "Cannot remove PDF stage: %s", temporary, exc_info=True
                        )

            if not copy_export:
                if rebind_target and path is not None:
                    pdf_document.file_path = str(Path(path).absolute())
                pdf_document.is_modified = False
                pdf_document.has_structural_change = False
            return SaveResult(rewritten, target_path, new_doc)
        except (PdfSaveError, FileExistsError):
            raise
        except Exception as error:
            raise PdfSaveError(
                str(error),
                path=os.path.abspath(target_path or ""),
                committed=False,
                new_doc=doc if not doc.is_closed else None,
            ) from error

    @staticmethod
    def save_incremental(
        doc: fitz.Document, save_path: str
    ) -> fitz.Document | Literal[False]:
        """Append once and return a fresh handle; False means disk was not committed."""
        PdfService._check_target_recovery(doc, save_path)
        path = Path(save_path)
        marker = Path(save_path + PdfService._INCREMENTAL_MARKER_SUFFIX)
        try:
            if (
                not doc.name
                or os.path.normcase(os.path.abspath(doc.name))
                != os.path.normcase(os.path.abspath(save_path))
                or getattr(doc, "_vibeocr_incremental_unsafe", False) is True
                or not doc.can_save_incrementally()
            ):
                logger.error(
                    "不支持增量保存 (is_encrypted=%s, is_form_pdf=%s, is_dirty=%s)",
                    doc.is_encrypted,
                    doc.is_form_pdf,
                    doc.is_dirty,
                )
                return False
            original_size = path.stat().st_size
            with marker.open("w", encoding="ascii") as stream:
                stream.write(str(original_size))
                stream.flush()
                os.fsync(stream.fileno())
        except Exception:
            logger.exception("Cannot create incremental recovery marker")
            return False
        # Both a full save and an earlier append make this handle unsafe to append again.
        doc._vibeocr_incremental_unsafe = True
        try:
            doc.save(save_path, incremental=True, encryption=0)
            marker.unlink()
        except Exception:
            logger.exception("Incremental save failed; rolling back appended bytes")
            try:
                PdfService._truncate_incremental(path, marker, original_size)
            except Exception as error:
                # Do not attempt another save while a pending marker could truncate it.
                raise PdfSaveError(
                    str(error),
                    path=save_path,
                    committed=False,
                    new_doc=doc,
                    recovery_path=str(marker),
                ) from error
            return False
        # The marker is gone: a reopen error must never truncate the committed file.
        return PdfService._reopen_saved(doc, save_path)

    @staticmethod
    def _truncate_incremental(path: Path, marker: Path, original_size: int) -> None:
        current_size = path.stat().st_size
        if current_size < original_size:
            raise RuntimeError(
                f"incremental target shrank unexpectedly: {current_size} < {original_size}"
            )
        if current_size != original_size:
            with path.open("r+b") as stream:
                stream.truncate(original_size)
                stream.flush()
                os.fsync(stream.fileno())
        marker.unlink(missing_ok=True)

    @staticmethod
    def _recover_interrupted_incremental(save_path: str) -> bool:
        """Recover an append interrupted after its marker reached disk."""
        path = Path(save_path)
        marker = Path(save_path + PdfService._INCREMENTAL_MARKER_SUFFIX)
        if not marker.exists():
            return False
        try:
            original_size = int(marker.read_text(encoding="ascii").strip())
            if original_size < 0:
                raise ValueError("negative original size")
            PdfService._truncate_incremental(path, marker, original_size)
            logger.warning("已恢复中断的 PDF 增量保存: %s", save_path)
            return True
        except Exception:
            logger.error("恢复中断的 PDF 增量保存失败: %s", save_path, exc_info=True)
            raise

    @staticmethod
    def render_page_as_array(
        doc: fitz.Document, page_index: int, dpi: int = 300
    ) -> np.ndarray:
        page = doc[page_index]
        zoom = dpi / 72.0
        mat = fitz.Matrix(zoom, zoom)
        pixmap = page.get_pixmap(matrix=mat)
        return (
            np.frombuffer(pixmap.samples, dtype=np.uint8)
            .reshape(pixmap.height, pixmap.width, 3)
            .copy()
        )

    # ---- text layer detection ---------------------------------------

    @staticmethod
    def detect_text_layers(
        doc: fitz.Document, page_index: int, *, limit: int | None = None
    ) -> list[TextLayerInfo]:
        page = doc[page_index]
        if limit is not None and limit <= 0:
            return []
        # 在同一页复用文字布局，排除图像。
        textpage = page.get_textpage(flags=fitz.TEXTFLAGS_TEXT)
        if limit is not None:
            return PdfService._bounded_text_layers(textpage, limit)
        if not textpage.extractTEXT().strip():
            return []
        blocks: list[dict[str, Any]] = textpage.extractDICT()["blocks"]

        # 用 **line 级** bbox（而非 block 级）：PyMuPDF 的 block 会把同一文本列里
        # 纵向相邻但实际相距很远的行合并成一个超大 bbox（实测可跨 300pt+），
        # 导致预览高亮把不相邻的文字框在一起。line 级每个 bbox 是一条连续文本，
        # 与 OCR 行级粒度一致，高亮更精确、不误合并。
        layers: list[TextLayerInfo] = []
        layer_index = 0
        for block in blocks:
            if block["type"] != 0:
                continue
            for line in block.get("lines", []):
                text_parts = []
                for span in line.get("spans", []):
                    text_parts.append(span.get("text", ""))
                line_text = "".join(text_parts).strip()
                if not line_text:
                    continue
                bbox = line["bbox"]
                layers.append(
                    TextLayerInfo(
                        index=layer_index,
                        text_preview=line_text[:30],
                        char_count=len(line_text),
                        bbox=(
                            float(bbox[0]),
                            float(bbox[1]),
                            float(bbox[2]),
                            float(bbox[3]),
                        ),
                        color_id=layer_index % 8,
                    )
                )
                layer_index += 1
        return layers

    @staticmethod
    def _bounded_text_layers(
        textpage: fitz.TextPage, limit: int
    ) -> list[TextLayerInfo]:
        """Copy bounded line previews from the native layout.

        TextPage creation still parses the page in MuPDF. The projection
        retains at most 30 characters per line, even for an oversized span.
        """
        mupdf = fitz.mupdf
        native = textpage.this
        clip = native.m_internal.mediabox
        infinite = mupdf.ll_fz_is_infinite_rect(clip)
        layers: list[TextLayerInfo] = []
        for block in native:
            if block.m_internal.type != mupdf.FZ_STEXT_BLOCK_TEXT:
                continue
            for line in block:
                if not infinite and mupdf.ll_fz_is_empty_rect(
                    mupdf.ll_fz_intersect_rect(clip, line.m_internal.bbox)
                ):
                    continue
                bbox = mupdf.fz_empty_rect
                preview: list[str] = []
                chars = trimmed_count = 0
                for glyph in line:
                    # Match extractDICT's crop filter and corrected glyph bounds.
                    rect = fitz.extra.JM_char_bbox(line, glyph)
                    if not infinite and not fitz.JM_rects_overlap(clip, rect):
                        continue
                    bbox = mupdf.ll_fz_union_rect(bbox, rect)
                    code = glyph.m_internal.c
                    char = (
                        chr(code)
                        if 0 <= code <= 0x10FFFF and not 0xD800 <= code <= 0xDFFF
                        else "\ufffd"
                    )
                    if not chars and char.isspace():
                        continue
                    chars += 1
                    if len(preview) < 30:
                        preview.append(char)
                    if not char.isspace():
                        trimmed_count = chars
                if not trimmed_count or mupdf.ll_fz_is_empty_rect(bbox):
                    continue
                index = len(layers)
                layers.append(
                    TextLayerInfo(
                        index=index,
                        text_preview="".join(preview[:trimmed_count]),
                        char_count=trimmed_count,
                        bbox=(bbox.x0, bbox.y0, bbox.x1, bbox.y1),
                        color_id=index % 8,
                    )
                )
                if len(layers) == limit:
                    return layers
        return layers

    @staticmethod
    def is_page_scanned(doc: fitz.Document, page_index: int) -> bool:
        page = doc[page_index]
        images = page.get_images(full=True)
        if not images:
            return False
        page_rect = page.rect
        for img_info in images:
            xref = img_info[0]
            for rect in page.get_image_rects(xref):
                coverage = (rect.width * rect.height) / (
                    page_rect.width * page_rect.height
                )
                if coverage > 0.5:
                    return True
        return False

    # ---- geometry helpers（避免调用方直接访问 fitz 对象）-------------

    @staticmethod
    def page_rect(
        doc: fitz.Document, page_index: int
    ) -> tuple[float, float, float, float]:
        """返回页面 rect（x0, y0, x1, y1），单位 PDF point。

        供主进程预览 highlight 几何计算用——下沉子进程后主进程不再持 doc，
        此方法在子进程内调用，结果序列化回主进程。
        """
        r = doc[page_index].rect
        return (r.x0, r.y0, r.x1, r.y1)

    @staticmethod
    def page_rotation(doc: fitz.Document, page_index: int) -> int:
        """返回页面旋转角（0/90/180/270）。"""
        return int(doc[page_index].rotation)

    @staticmethod
    def page_has_text(doc: fitz.Document, page_index: int) -> bool:
        """页面是否含可见文字（get_text("text") 快速判断，~3ms）。

        供删除文字层前的预检查用——无文字直接跳过 redact 循环。
        """
        return bool(doc[page_index].get_text("text").strip())

    # ---- page infos -------------------------------------------------

    @staticmethod
    def build_page_infos(doc: fitz.Document, pdf_document: PdfDocument) -> None:
        pages: list[PdfPageInfo] = []
        for i in range(doc.page_count):
            text_layers = PdfService.detect_text_layers(doc, i)
            page = doc[i]
            pages.append(
                PdfPageInfo(
                    page_index=i,
                    rotation=page.rotation,
                    has_text_layer=len(text_layers) > 0,
                    text_layers=text_layers,
                    is_scanned=len(text_layers) == 0
                    and PdfService.is_page_scanned(doc, i),
                    scan_checked=True,
                    rect=PdfService.page_rect(doc, i),
                )
            )
        pdf_document.pages = pages

    @staticmethod
    def update_page_info(
        doc: fitz.Document,
        pdf_document: PdfDocument,
        page_index: int,
        *,
        full_detection: bool = False,
    ) -> None:
        """刷新页面几何和文字存在性；显式完整检测时才读取覆盖率。"""
        if not 0 <= page_index < len(pdf_document.pages):
            return
        page = doc[page_index]
        info = pdf_document.pages[page_index]
        info.rotation = page.rotation
        info.rect = tuple(page.rect)
        info.thumbnail = None
        info.invalidate_text_detection()
        if full_detection:
            info.text_layers = PdfService.detect_text_layers(doc, page_index)
            info.has_text_layer = bool(info.text_layers)
            info.is_scanned = not info.has_text_layer and PdfService.is_page_scanned(
                doc, page_index
            )
            info.scan_checked = True
        else:
            info.has_text_layer = PdfService.page_has_text(doc, page_index)

    # ---- page mutations ---------------------------------------------

    @staticmethod
    def rotate_pages(
        doc: fitz.Document,
        pdf_document: PdfDocument,
        page_indices: list[int],
        angle: int,
    ) -> None:
        if angle % 90 or any(i < 0 or i >= doc.page_count for i in page_indices):
            raise ValueError("Invalid page rotation")
        if not page_indices or angle % 360 == 0:
            return
        for idx in dict.fromkeys(page_indices):
            page = doc[idx]
            page.set_rotation((page.rotation + angle) % 360)
            info = pdf_document.pages[idx]
            info.rotation = page.rotation
            info.rect = tuple(page.rect)
            if info.ocr_text_blocks:
                info.ocr_preproc_angle = (info.ocr_preproc_angle + angle) % 360
        pdf_document.is_modified = True
        PdfService.invalidate_thumbnails(pdf_document, page_indices)

    @staticmethod
    def delete_pages(
        doc: fitz.Document,
        pdf_document: PdfDocument,
        page_indices: list[int],
    ) -> None:
        removed = set(page_indices)
        if any(i < 0 or i >= doc.page_count for i in removed):
            raise ValueError("Invalid page index")
        if len(removed) == doc.page_count:
            raise ValueError("A PDF must retain at least one page")
        if not removed:
            return
        mapping = [i for i in range(doc.page_count) if i not in removed]
        for idx in sorted(removed, reverse=True):
            doc.delete_page(idx)
        PdfService._map_page_infos(doc, pdf_document, mapping)

    @staticmethod
    def insert_blank_page(
        doc: fitz.Document,
        pdf_document: PdfDocument,
        after_index: int,
        width: float = 612,
        height: float = 792,
    ) -> None:
        insert_at = after_index + 1
        if not -1 <= after_index < doc.page_count or not (
            math.isfinite(width) and math.isfinite(height) and width > 0 and height > 0
        ):
            raise ValueError("Invalid insertion position or page size")
        mapping: list[int | None] = list(range(doc.page_count))
        mapping.insert(insert_at, None)
        old_pages = list(pdf_document.pages)
        old_count = doc.page_count
        try:
            doc.new_page(pno=insert_at, width=width, height=height)
            PdfService._map_page_infos(doc, pdf_document, mapping)
        except BaseException:
            if doc.page_count > old_count:
                doc.delete_page(insert_at)
            pdf_document.pages = old_pages
            for index, info in enumerate(old_pages):
                info.page_index = index
            raise

    @staticmethod
    def insert_pages_from(
        doc: fitz.Document,
        pdf_document: PdfDocument,
        source_path: str,
        after_index: int,
    ) -> None:
        if not -1 <= after_index < doc.page_count:
            raise ValueError("Invalid insertion position")
        insert_at = after_index + 1
        old_count = doc.page_count
        old_pages = list(pdf_document.pages)
        with fitz.open(source_path) as src:
            if not src.is_pdf or src.needs_pass or src.page_count == 0:
                raise ValueError("Source PDF is unavailable")
            mapping: list[int | None] = list(range(doc.page_count))
            mapping[insert_at:insert_at] = [None] * src.page_count
            try:
                doc.insert_pdf(src, start_at=insert_at)
                PdfService._map_page_infos(doc, pdf_document, mapping)
            except BaseException:
                # insert_pdf 可能已插入部分页；只回退该连续插入区，保留原页对象。
                inserted = doc.page_count - old_count
                if inserted > 0:
                    doc.delete_pages(
                        from_page=insert_at, to_page=insert_at + inserted - 1
                    )
                pdf_document.pages = old_pages
                for index, info in enumerate(old_pages):
                    info.page_index = index
                raise

    @staticmethod
    def move_page(
        doc: fitz.Document,
        pdf_document: PdfDocument,
        from_index: int,
        to_index: int,
    ) -> None:
        if not (0 <= from_index < doc.page_count and 0 <= to_index < doc.page_count):
            raise ValueError("Invalid page index")
        mapping = list(range(doc.page_count))
        mapping.insert(to_index, mapping.pop(from_index))
        PdfService.reorder_pages(doc, pdf_document, mapping)

    @staticmethod
    def reorder_pages(
        doc: fitz.Document,
        pdf_document: PdfDocument,
        new_order: list[int],
    ) -> None:
        """按 new_order 指定的顺序重排页面。

        new_order[i] = j 表示新位置 i 应放原索引 j 的页面。
        """
        n = len(new_order)
        if (
            n != doc.page_count
            or n != len(pdf_document.pages)
            or sorted(new_order) != list(range(n))
        ):
            raise ValueError("Page order must be a permutation")
        if new_order == list(range(n)):
            return

        doc.select(new_order)
        PdfService._map_page_infos(doc, pdf_document, new_order)

    @staticmethod
    def _map_page_infos(
        doc: fitz.Document, pdf_document: PdfDocument, mapping: list[int | None]
    ) -> None:
        """保留原页 OCR 元数据，仅检测新插入的页面。"""
        old_pages = pdf_document.pages
        pdf_document.pages = [
            old_pages[old] if old is not None else PdfPageInfo(page_index=index)
            for index, old in enumerate(mapping)
        ]
        for index, old in enumerate(mapping):
            info = pdf_document.pages[index]
            info.page_index = index
            info.thumbnail = None
            if old is None:
                PdfService.update_page_info(doc, pdf_document, index)
        pdf_document.is_modified = True
        pdf_document.has_structural_change = True

    # ---- text layer mutations ---------------------------------------

    @staticmethod
    def add_text_layer(
        doc: fitz.Document,
        pdf_document: PdfDocument,
        page_index: int,
        ocr_result: object,
        pdf_settings: object | None = None,
        overwrite: bool = False,
    ) -> tuple[int, int]:
        """将 OCR 结果作为隐形文字层写入 PDF 页面。

        使用内置 china-s CJK CID 字体，确保中文等字符可被写入并被阅读器提取。

        写入完成后，OCR 原始块（归一化 bbox）缓存到 PdfPageInfo.ocr_text_blocks，
        作为预览/编辑/重写的唯一信源。不再用 detect_text_layers 重读（PyMuPDF 会
        把细粒度块合并成粗块，导致预览显示合并后的错误块）。

        Args:
            doc: fitz.Document 实例。
            pdf_document: PdfDocument 状态对象。
            page_index: 页码索引。
            ocr_result: OCRResult 实例。
            pdf_settings: PdfGlobalSettings 实例（None 则使用默认值）。
            overwrite: 若为 True 且该页已有文字层，先删除再写入；若为 False 且
                该页已有文字层，直接跳过返回 (0, 1)，绝不叠加。

        Returns:
            (written, skipped) 成功写入与被跳过的文本块数量。
        """
        from vibeocr.runtime.documents.models.pdf_ocr_options import PdfGlobalSettings

        settings = pdf_settings if pdf_settings is not None else PdfGlobalSettings()
        require_line_geometry(ocr_result)
        preproc_angle = getattr(ocr_result, "preproc_angle", 0)
        text_blocks = list(getattr(ocr_result, "text_blocks", []))

        # 旧入口可能只保留无来源的文字块。复用候选页事务，仅在写入成功后替换。
        if overwrite:
            return PdfService.rewrite_text_layer(
                doc, pdf_document, page_index, text_blocks, preproc_angle, settings
            )
        if pdf_document.pages[page_index].has_text_layer:
            logger.info("page %d 已有文字层，跳过（overwrite=False）", page_index)
            return 0, 1

        written, skipped = PdfService._write_blocks_to_page(
            doc, page_index, text_blocks, preproc_angle, settings
        )

        # 缓存 OCR 原始块（预览/编辑/重写的唯一信源），替代旧的 detect_text_layers 重读
        pdf_document.is_modified = True
        info = pdf_document.pages[page_index]
        info.ocr_text_blocks = text_blocks
        info.ocr_preproc_angle = preproc_angle
        info.has_text_layer = written > 0
        if written:
            info.invalidate_text_detection()
        info.thumbnail = None
        return written, skipped

    @staticmethod
    def add_text_layer_batch(
        doc: fitz.Document,
        pdf_document: PdfDocument,
        pages_data: list[dict],
        pdf_settings: object | None = None,
        overwrite: bool = False,
        cancel_check: Callable[[], bool] | None = None,
        font_path: str | None = None,
        require_all: bool = False,
    ) -> dict[int, tuple[int, int]]:
        """批量写 OCR 文字层，一批页共享单一聚合子集字体。

        复用 save_with_rewrite 已验证的"整文档一次子集"模式：先把本批所有页
        的文本块字符聚合，一次 _CJK_RESOLVER.resolve 得到共享子集字体路径，
        再循环调 _write_blocks_to_page(font_path=shared)。避免逐页 add_text_layer
        每页各解析一份独立子集字体（每页一份字体对象会放大 PDF 体积）。

        Args:
            doc: fitz.Document 实例。
            pdf_document: PdfDocument 状态对象。
            pages_data: [{page, ocr_result}] 列表，ocr_result 为序列化 OCRResult dict。
            pdf_settings: PdfGlobalSettings 实例（None 则使用默认值）。
            overwrite: 同 add_text_layer，控制已有文字层页的跳过/重写。
            cancel_check: 可选取消回调；在逐页写层循环每页开头调用，返回 True 时
                立即停止写后续页（已写页保留）。供后端协作式取消使用。
            font_path: 调用方预先解析的共享子集字体路径。
            require_all: True 时以每页原始 ocr_result.text_blocks 数量为契约：
                任一块被反序列化过滤丢弃或写入跳过，即把该页标记为未写入
                (0, n)——页不进入 candidate 提交，原内容与模型保持不变。供块
                编辑原子提交使用：不能在提交后才发现目标块被跳过。

        Returns:
            {page_index: (written, skipped)} 每页写入/跳过块数。
            已有文字层且 overwrite=False 的页不在返回值中（调用方据此判 skipped）。
        """
        from vibeocr.runtime.documents.models.pdf_ocr_options import PdfGlobalSettings

        settings = pdf_settings if pdf_settings is not None else PdfGlobalSettings()

        if len(pages_data) > 16:
            raise ValueError("文字层写入批次最多 16 页")
        if len({item["page"] for item in pages_data}) != len(pages_data):
            raise ValueError("文字层批次页码重复")
        invalid_pages: dict[int, tuple[int, int]] = {}
        # 预处理：反序列化、应用防重复守卫，收集实际要写的页
        to_write: list[
            tuple[int, list, int, bool]
        ] = []  # (page_index, text_blocks, preproc_angle, has_text_layer)
        skipped_pages: list[int] = []  # 因已有文字层而跳过的页
        for item in pages_data:
            page_index = item["page"]
            if not isinstance(page_index, int) or not 0 <= page_index < doc.page_count:
                raise ValueError("文字层页码越界")
            ocr_result_data = item["ocr_result"]
            require_line_geometry(ocr_result_data)
            angle = ocr_result_data.get("preproc_angle")
            if type(angle) is not int or angle not in (0, 90, 180, 270):
                invalid_pages[page_index] = (
                    0,
                    len(ocr_result_data.get("text_blocks", [])),
                )
                continue
            text_blocks = [
                TextBlock(
                    text=b["text"],
                    score=b["score"],
                    bbox=tuple(b["bbox"]) if b.get("bbox") else None,
                    polygon=tuple(b["polygon"]) if b.get("polygon") else None,
                    page_idx=b.get("page_idx"),
                    is_manually_edited=b.get("is_manually_edited", False),
                    label=b.get("label", "text"),
                    order=b.get("order", -1),
                )
                for b in ocr_result_data.get("text_blocks", [])
                if isinstance(b.get("text"), str)
                and b["text"].strip()
                and isinstance(b.get("bbox"), (list, tuple))
                and len(b["bbox"]) == 4
                and all(
                    isinstance(v, (int, float)) and math.isfinite(v) and 0 <= v <= 1000
                    for v in b["bbox"]
                )
                and b["bbox"][2] > b["bbox"][0]
                and b["bbox"][3] > b["bbox"][1]
            ]
            preproc_angle = angle

            if require_all and len(text_blocks) != len(
                ocr_result_data.get("text_blocks", [])
            ):
                # strict：反序列化过滤丢弃了原始待保留块 → 提交前整页拒绝。
                invalid_pages[page_index] = (
                    0,
                    len(ocr_result_data.get("text_blocks", [])),
                )
                continue

            has_text_layer = PdfService.page_has_text(doc, page_index)
            if has_text_layer and not overwrite:
                skipped_pages.append(page_index)
                continue
            to_write.append((page_index, text_blocks, preproc_angle, has_text_layer))

        results: dict[int, tuple[int, int]] = {
            **invalid_pages,
            **dict.fromkeys(skipped_pages, (0, 1)),
        }

        if not to_write:
            return results

        # 聚合本批所有页的字符 → 一次解析共享子集字体
        all_chars = "".join(
            b.text for _, blocks, _, _ in to_write for b in blocks if b.text
        )
        shared_font_path = font_path or (
            _CJK_RESOLVER.resolve(all_chars) if all_chars else None
        )

        if len(to_write) > 16:
            raise ValueError("文字层写入批次最多 16 页")
        # 有界候选文档共享字体/CID 映射。原页内容直到提交成功前均未改变。
        with fitz.open() as candidate:
            graft = PageResourceGraft(doc, candidate)
            prepared: list[tuple[int, int, list, int, int, int]] = []
            for page_index, text_blocks, preproc_angle, has_text_layer in to_write:
                local_index = candidate.page_count
                candidate.insert_pdf(
                    doc, from_page=page_index, to_page=page_index, final=False
                )
                graft.remember_resources(
                    doc,
                    page_index,
                    redacting=has_text_layer,
                )
                local_model = PdfDocument(
                    pages=[
                        PdfPageInfo(page_index=i) for i in range(candidate.page_count)
                    ]
                )
                if has_text_layer:
                    PdfService.delete_text_layers(candidate, local_model, local_index)
                    if candidate[local_index].get_text().strip():
                        results[page_index] = (0, len(text_blocks))
                        continue
                if preproc_angle not in (0, 90, 180, 270):
                    results[page_index] = (0, len(text_blocks))
                    continue
                written, skipped = PdfService._write_blocks_to_page(
                    candidate,
                    local_index,
                    text_blocks,
                    preproc_angle,
                    settings,
                    font_path=shared_font_path,
                )
                if not written:
                    results[page_index] = (0, skipped)
                    continue
                has_edited = any(
                    getattr(block, "is_manually_edited", False) for block in text_blocks
                )
                if (require_all or has_edited) and (
                    skipped > 0 or written != len(text_blocks)
                ):
                    # strict：存在被跳过的块 → 整页不进入提交，原内容/模型不变。
                    # 含人工编辑块的页在任何调用方都保持整页严格（含保存重写）。
                    results[page_index] = (0, skipped + len(text_blocks) - written)
                    continue
                prepared.append(
                    (
                        page_index,
                        local_index,
                        text_blocks,
                        preproc_angle,
                        written,
                        skipped,
                    )
                )

            for (
                page_index,
                local_index,
                text_blocks,
                preproc_angle,
                written,
                skipped,
            ) in prepared:
                if cancel_check is not None and cancel_check():
                    break
                target = doc.page_xref(page_index)
                old_contents = doc.xref_get_key(target, "Contents")[1]
                old_resources = doc.xref_get_key(target, "Resources")[1]
                try:
                    contents, resources = graft.page_keys(local_index)
                    # Keep page identity, geometry, annotations and incoming links.
                    doc.xref_set_key(target, "Contents", contents)
                    doc.xref_set_key(target, "Resources", resources)
                except Exception as error:
                    doc.xref_set_key(target, "Contents", old_contents)
                    doc.xref_set_key(target, "Resources", old_resources)
                    raise TextLayerBatchError(str(error), results) from error
                pdf_document.is_modified = True
                info = pdf_document.pages[page_index]
                info.ocr_text_blocks = text_blocks
                info.ocr_preproc_angle = preproc_angle
                info.has_text_layer = True
                info.invalidate_text_detection()
                info.thumbnail = None
                results[page_index] = (written, skipped)

        return results

    @staticmethod
    def _write_blocks_to_page(
        doc: fitz.Document,
        page_index: int,
        text_blocks: list,
        preproc_angle: int,
        settings: object,
        font_path: str | None = None,
    ) -> tuple[int, int]:
        """将文本块逐个写入指定页面（纯写入，不修改 PdfPageInfo 元信息）。

        add_text_layer（首次写入）与 rewrite_text_layer（编辑后重写）共用此方法，
        保证两条路径的字号策略、字体、兜底逻辑完全一致。

        Args:
            doc: fitz.Document 实例。
            page_index: 页码索引。
            text_blocks: TextBlock 列表（归一化 [0,1000] bbox）。
            preproc_angle: OCR 预处理旋转角度（用于坐标逆旋转）。
            settings: PdfGlobalSettings 实例。
            font_path: 调用方预先解析的共享子集字体路径。None 时按本页字符内部
                解析子集（逐页 OCR 用）；非 None 时直接复用（保存时整文档共享
                单一子集字体，避免每页一份字体对象放大体积）。

        Returns:
            (written, skipped) 成功写入与被跳过的文本块数量。
        """
        page = doc[page_index]
        page_rect = page.rect

        # 页面 /Rotate 处理：OCR 渲染图（get_pixmap 自动应用 /Rotate）与归一化
        # bbox 都在『显示空间』，但 insert_textbox 写入的是『mediabox（未旋转）
        # 空间』。当 page.rotation != 0 时，必须把『显示空间』的 rect 经
        # derotation_matrix 映射到 mediabox 空间，否则会出现『上面的字写到了
        # 右面』（90° 旋转时宽高互换 + 旋转未补偿）。
        # _denormalize_and_unrotate_bbox 用 page_rect（显示尺寸）归一化，产出
        # 仍在『显示空间』；下面 derotate_to_mediabox 把它转到 mediabox 空间。
        page_rotation = int(page.rotation or 0) % 360
        if page_rotation != 0:
            dm = page.derotation_matrix  # 显示空间 → mediabox 空间

            def _derotate_to_mediabox(rect: fitz.Rect) -> fitz.Rect:
                a, b, c, d, e, f = (
                    dm.a,
                    dm.b,
                    dm.c,
                    dm.d,
                    dm.e,
                    dm.f,
                )

                def _tr(x, y):
                    return a * x + c * y + e, b * x + d * y + f

                pts = [
                    _tr(rect.x0, rect.y0),
                    _tr(rect.x1, rect.y0),
                    _tr(rect.x0, rect.y1),
                    _tr(rect.x1, rect.y1),
                ]
                xs = [p[0] for p in pts]
                ys = [p[1] for p in pts]
                return fitz.Rect(min(xs), min(ys), max(xs), max(ys))
        else:

            def _derotate_to_mediabox(rect: fitz.Rect) -> fitz.Rect:
                return rect

        # PyMuPDF 的插入坐标与 get_text 坐标都以未旋转的可见页面（CropBox）
        # 左上角为原点，而不是以 MediaBox 原点为基准。page.rect 和 OCR 渲染图
        # 同样使用归零后的 CropBox，因此这里只需消除 /Rotate；若再加
        # page.cropbox.x0/y0，会把文字层整体重复平移一个 CropBox 原点距离。
        def _to_page_space(rect: fitz.Rect) -> fitz.Rect:
            """显示空间（旋转后的 CropBox）→ PyMuPDF 未旋转页面空间。"""
            return _derotate_to_mediabox(rect)

        # 字形方向（rotate 参数）：页面 /Rotate=90/270 时，derotate 后的 mediabox
        # 矩形宽高互换（宽框→瘦高框），若仍以默认 0°（横向）写入，insert_textbox
        # 会把字排进瘦高框 → 字竖排堆叠 → 外部阅读器渲染 /Rotate 时看起来旋转 90°
        # （程序内预览对，因预览直接在显示空间映射 bbox，不经此写入路径）。
        # 实测（见 tests/services/test_pdf_service.py::test_*_page_rotation_*）：
        # page.rotation ∈ {90,270} 时给 insert_textbox/insert_text 传 rotate=90，
        # 字形即按显示方向正确排布（渲染后长宽比与 rotation=0 基准一致）。
        # 180° 字形仍正向（宽高不互换），rotate=0 即可。
        text_rotate = (page_rotation - preproc_angle) % 360

        # 收集本页所有字符，解析子集字体（探测失败则 None，回退 china-s）。
        # 子集字体嵌入后 PyMuPDF 自动生成 ToUnicode CMap，使文字层在所有
        # 主流阅读器可搜索/复制（china-s 依赖阅读器自带 Adobe GB1 CMap，脆弱）。
        #
        # fontname 必须随子集字体变化：PyMuPDF 按名字缓存字体资源，同一页用
        # 相同名字插入不同 fontfile 时会复用第一个（缺字写入 \x00）。用路径
        # 的 md5 前 4 字节派生名字，保证同页两次写入（add→rewrite）不同字符集
        # 的子集不冲突。子集路径是 tempfile 随机名，fontname 随之每进程不同，
        # 但本进程内同子集（同路径）名字稳定即可。
        #
        # font_path 参数非 None 时（保存路径整文档共享子集），直接复用调用方
        # 传入的子集，跳过本页解析——避免每页一份独立子集放大体积。
        import hashlib

        if font_path is None:
            all_chars = "".join(b.text for b in text_blocks if b.text)
            font_path = _CJK_RESOLVER.resolve(all_chars)
        if font_path is not None:
            fontname = "F" + hashlib.md5(font_path.encode()).hexdigest()[:4]
        else:
            fontname = "china-s"

        # 真实字形宽度测量：用子集字体的实际 advance width 计算文本自然宽度，
        # 替代『CJK=1.0/其余=0.5×fontsize』硬编码启发式。后者把数字（实测≈0.586×fs）
        # 和拉丁字母（0.37–0.79×fs）一律按 0.5×fs 估算，导致 natural_w 偏小、
        # scale_x 偏大，数字/拉丁块的 ink 被 morph 过度横向拉伸——位置错位、bbox 偏大。
        _measure_font = fitz.Font(fontfile=font_path) if font_path else None

        def _natural_width(text: str, fs: float) -> float:
            """返回 text 在 fontsize=fs 下的自然渲染宽度（advance width 之和）。

            有子集字体时用真实字形度量；无（china-s 回退）时退回启发式估算。
            """
            if _measure_font is not None:
                return _measure_font.text_length(text, fontsize=fs)  # type: ignore[arg-type]
            units = 0.0
            for ch in text:
                code = ord(ch)
                if (
                    0x2E80 <= code <= 0x9FFF
                    or 0xF900 <= code <= 0xFAFF
                    or 0xFF00 <= code <= 0xFF60
                    or 0x3000 <= code <= 0x303F
                ):
                    units += 1.0
                else:
                    units += 0.5
            return units * fs

        def _vertical_ink_metrics(text: str) -> tuple[float, float]:
            """返回 ``(ink_height_ratio, baseline_from_top_ratio)``。

            PyMuPDF 的 glyph bbox 使用字体单位：y1 是基线上方高度，y0 为负时
            表示基线下方的下伸量。合并本段所有非空白字形后，可以同时得到让
            实际墨迹覆盖 OCR bbox 所需的字号和基线，而不是套用 CJK 固定比例。
            """
            if _measure_font is None:
                return _FALLBACK_INK_RATIO, _FALLBACK_ASCENT_RATIO

            glyph_boxes = [
                _measure_font.glyph_bbox(ord(ch))
                for ch in text
                if not ch.isspace() and _measure_font.has_glyph(ord(ch))
            ]
            if not glyph_boxes:
                return _FALLBACK_INK_RATIO, _FALLBACK_ASCENT_RATIO

            ink_bottom = min(box.y0 for box in glyph_boxes)
            ink_top = max(box.y1 for box in glyph_boxes)
            ink_height = ink_top - ink_bottom
            if ink_height <= 0:
                return _FALLBACK_INK_RATIO, _FALLBACK_ASCENT_RATIO
            return ink_height, ink_top

        written = 0
        skipped = 0
        for block in text_blocks:
            if block.text is None or not block.text.strip():
                continue
            bbox = block.bbox
            if bbox is None:
                logger.warning(
                    "page %d block skipped (bbox is None): text=%r",
                    page_index,
                    block.text[:30],
                )
                skipped += 1
                continue

            # 逆旋转(OCR 预处理) + 归一化到『显示空间』坐标，
            # 再补偿页面 /Rotate 转到 mediabox（写入）空间。
            disp_rect = PdfService._denormalize_and_unrotate_bbox(
                bbox, preproc_angle, page_rect
            )
            rect = _to_page_space(disp_rect)
            # 仅当矩形退化（宽或高 ≤ 0）才整体跳过；
            # 矮行/窄框不丢弃：字号由 min_font_size 兜底，再交给下方
            # insert_textbox 重试 + insert_text 兜底，保证文字进入文字层。
            if disp_rect.is_empty or disp_rect.width <= 0 or disp_rect.height <= 0:
                logger.warning(
                    "page %d block skipped (rect empty): rect=%s text=%r",
                    page_index,
                    disp_rect,
                    block.text[:30],
                )
                skipped += 1
                continue

            # 字号与写入策略：
            # OCR bbox 检测的是『墨迹像素高度』。不同字体/字符的 ink height 比例
            # 差异明显（拉丁大写约 0.78×fs，CJK 约 0.98×fs），因此必须用当前
            # 子集字体的 glyph bbox 求字号和基线，不能套用单一 CJK 常量。
            #
            # 水平页（page_rotation ∈ {0,180}，最常见扫描件）：用 insert_text 单点写入，
            # fontsize = height / ink_ratio，基线 y = rect.y0 + ascent_ratio×fontsize，
            # 使 ink 顶部对齐 bbox 顶部、ink 高度 ≈ bbox 高度。insert_textbox 因行距开销
            # (1.319×fs) 会把字号压到 bbox 的 ~73%（『区域太小』），故不作为主路径。
            #
            # 旋转页（90/270）：mediabox 矩形宽高互换、几何复杂，沿用 insert_textbox
            # (带 text_rotate=90) 由矩形约束排版；字号仍按 ink 比例放大但受行距上限夹紧。
            # 窄/高块（width < height，竖排文字误检）：同样走 insert_textbox 自动换行。
            text = block.text
            render_mode = 0 if settings.text_layer_visible else 3
            if getattr(block, "is_manually_edited", False):
                # 人工编辑必须整段装入原框与可见页面的交集。单点写入只约束
                # 首行基线，不能保证换行或最小字号的字形厚度仍在框内。
                rect = rect & _to_page_space(page_rect)
                length, thickness = (
                    (rect.height, rect.width)
                    if text_rotate in (90, 270)
                    else (rect.width, rect.height)
                )
                lines = text.splitlines() or [text]
                unit_width = max(
                    _natural_width(line.expandtabs(), 1.0) for line in lines
                )
                fontsize = max(
                    min(
                        thickness / (len(lines) * _LINE_LEADING),
                        # 留出浮点边界余量，避免恰好等宽的末词被另起一行。
                        max(length - 0.01, 0.0) / max(unit_width, 0.5),
                    )
                    * settings.font_size_ratio
                    / 0.8,
                    settings.min_font_size,
                )
                inserted = False
                if not rect.is_empty:
                    for retry in range(max(1, settings.font_size_retry_count) + 1):
                        try:
                            rc = page.insert_textbox(
                                rect,
                                text,
                                fontsize=fontsize,
                                fontname=fontname,
                                fontfile=font_path,
                                color=(0, 0, 0),
                                render_mode=render_mode,
                                rotate=text_rotate,
                            )
                        except Exception as exc:
                            logger.warning(
                                "page %d edited block insert_textbox failed: %s",
                                page_index,
                                exc,
                            )
                            break
                        if rc >= 0:
                            inserted = True
                            break
                        if fontsize <= settings.min_font_size:
                            break
                        # 重试预算耗尽前仍试一次最小字号，但绝不低于它。
                        fontsize = (
                            settings.min_font_size
                            if retry >= settings.font_size_retry_count - 1
                            else max(
                                settings.min_font_size,
                                fontsize * settings.font_size_shrink_factor,
                            )
                        )
                if inserted:
                    written += 1
                else:
                    skipped += 1
                    logger.warning(
                        "page %d edited block skipped (text does not fit rect): "
                        "rect=%s text_len=%d",
                        page_index,
                        rect,
                        len(text),
                    )
                continue

            # insert_text 主路径覆盖 page_rotation ∈ {0, 90}（扫描件最常见的两种：
            # 竖向页与横向页）。180/270 几何（上下/左右翻转）基线放置复杂，仍用
            # insert_textbox 矩形约束排版。竖排文本行（多字符）走 insert_textbox
            # 自动换行。
            #
            # 方向判据优先级（用真实阅读方向替代 bbox 长宽比启发式）：
            #   1) 多边形顶点排序（PaddleOCR DB 检测 4 点，长边方向编码阅读方向）；
            #   2) 单字符 → 永远横排（排版公理：竖排至少 2 字；单字符字形天生高瘦，
            #      多边形长边落在垂直方向会误判成竖排）；
            #   3) 无多边形（旧 OCR 结果/其它管道）→ 回退 disp_rect 长宽比，绝不回归。
            polygon = getattr(block, "polygon", None)
            poly_pts = (
                PdfService._denormalize_and_unrotate_polygon(
                    polygon,
                    0,
                    fitz.Rect(0, 0, page_rect.height, page_rect.width)
                    if preproc_angle in (90, 270)
                    else page_rect,
                )
                if polygon
                else None
            )
            orient = PdfService._poly_orientation(poly_pts, text)
            if orient == "unknown":
                # 无多边形兜底：保留长宽比启发式（多字符竖排误检检测）。
                is_horizontal = len(text.strip()) <= 1 or (
                    disp_rect.height >= disp_rect.width
                    if preproc_angle in (90, 270)
                    else disp_rect.width >= disp_rect.height
                )
            else:
                is_horizontal = orient == "horizontal"
            use_insert_text = is_horizontal

            if use_insert_text:
                # 在『显示空间』按真实 glyph bbox 算字号和基线，使 ink 顶部 =
                # disp_rect.y0、ink 底部 = disp_rect.y1，再经 derotation_matrix
                # 转到 PyMuPDF 未旋转页面空间。
                ink_ratio, ascent_ratio = _vertical_ink_metrics(text)
                thickness = (
                    disp_rect.width if preproc_angle in (90, 270) else disp_rect.height
                )
                length = (
                    disp_rect.height if preproc_angle in (90, 270) else disp_rect.width
                )
                fontsize = max(
                    thickness / ink_ratio * settings.font_size_ratio / 0.8,
                    settings.min_font_size,
                )
                ascent = ascent_ratio * fontsize
                # 预处理反变换同时改变字形方向和基线，不把横排文字塞进竖框。
                baseline_disp_x, baseline_disp_y = {
                    0: (disp_rect.x0, disp_rect.y0 + ascent),
                    90: (disp_rect.x1 - ascent, disp_rect.y0),
                    180: (disp_rect.x1, disp_rect.y1 - ascent),
                    270: (disp_rect.x0 + ascent, disp_rect.y1),
                }[preproc_angle]
                # 经 _to_page_space 同款变换（derotate）到未旋转页面空间。
                dpt = _to_page_space(
                    fitz.Rect(
                        baseline_disp_x,
                        baseline_disp_y,
                        baseline_disp_x,
                        baseline_disp_y,
                    )
                )
                baseline = fitz.Point(dpt.x0, dpt.y0)
                text_rotate = (page_rotation - preproc_angle) % 360

                # 宽度匹配：用子集字体真实 advance width 计算自然宽度，再算 morph
                # 水平缩放把 ink 拉伸到 bbox 宽度（隐形层 render_mode=3 下字形拉伸
                # 不可见，选中框覆盖 bbox 才是目标）。此前用『CJK=1.0/其余=0.5×fs』
                # 硬编码，数字真实宽度≈0.586×fs 被低估，scale_x 偏大导致 ink 过度拉伸、
                # 位置错位与 bbox 偏大。
                # 缩放系数夹在 [0.5, 3.0]：避免过度拉伸（稀疏 OCR 框）或过度压缩
                # （文本溢出 bbox）。scale_x=1.0 时不传 morph（与原行为一致）。
                natural_w = max(_natural_width(text, fontsize), fontsize * 0.5)
                scale_x = length / natural_w
                scale_x = max(0.5, min(3.0, scale_x))

                try:
                    morph = None
                    if abs(scale_x - 1.0) > 0.05:
                        # rot=0: mediabox x 缩放；rot=90: mediabox y 缩放
                        # （显示水平方向 = mediabox 竖直方向，因 derotation 旋 90°）
                        if text_rotate in (90, 270):
                            morph = (baseline, fitz.Matrix(1.0, scale_x))
                        else:
                            morph = (baseline, fitz.Matrix(scale_x, 1.0))
                    page.insert_text(
                        baseline,
                        text,
                        fontsize=fontsize,
                        fontname=fontname,
                        fontfile=font_path,
                        color=(0, 0, 0),
                        render_mode=render_mode,
                        rotate=text_rotate,
                        morph=morph,
                    )
                    written += 1
                    continue
                except Exception as e:
                    logger.warning(
                        "page %d block insert_text 失败，回退 insert_textbox: "
                        "rect=%s fs=%.1f err=%s",
                        page_index,
                        rect,
                        fontsize,
                        e,
                    )
                    # 落到下方 insert_textbox 路径

            # insert_textbox 路径（旋转页 / 窄高块 / insert_text 失败回退）：
            # 字号受行距预算夹紧（rect.height ≥ fontsize × _LINE_LEADING），
            # 同时受宽度约束。缩字号重试确保装入。
            height_based = rect.height / _LINE_LEADING
            # 用真实字形宽度算 width_based：避免把数字（0.586×fs）按 0.5×fs
            # 估算导致的字号偏大/文字溢出 bbox。
            natural_w = _natural_width(text, 1.0)  # 单位 fontsize 宽度
            width_based = rect.width / max(natural_w, 0.5)
            fontsize = max(
                min(height_based, width_based) * settings.font_size_ratio / 0.8,
                settings.min_font_size,
            )

            inserted = False
            last_fontsize = fontsize
            for _retry_idx in range(settings.font_size_retry_count):
                rc = page.insert_textbox(
                    rect,
                    text,
                    fontsize=fontsize,
                    fontname=fontname,
                    fontfile=font_path,
                    color=(0, 0, 0),
                    render_mode=render_mode,
                    rotate=text_rotate,
                )
                if rc >= 0:
                    inserted = True
                    break
                last_fontsize = fontsize
                fontsize *= settings.font_size_shrink_factor
                if fontsize < 1:
                    break

            if inserted:
                written += 1
            else:
                # 兜底：insert_textbox 装不下时降级 insert_text 单点写入。
                # 用 min_font_size 限制溢出，基线放矩形左下，保证文字进入文字层。
                fallback_fs = max(
                    min(last_fontsize, settings.min_font_size * 1.5),
                    settings.min_font_size,
                )
                try:
                    baseline = fitz.Point(rect.x0, rect.y1 - fallback_fs * 0.2)
                    page.insert_text(
                        baseline,
                        text,
                        fontsize=fallback_fs,
                        fontname=fontname,
                        fontfile=font_path,
                        color=(0, 0, 0),
                        render_mode=render_mode,
                        rotate=text_rotate,
                    )
                    written += 1
                    logger.debug(
                        "page %d block 写入文字层（insert_text 兜底）: rect=%s "
                        "fs=%.1f text=%r",
                        page_index,
                        rect,
                        fallback_fs,
                        text[:30],
                    )
                except Exception as e:
                    logger.warning(
                        "page %d block skipped (font retry exhausted + "
                        "fallback failed): rect=%s text=%r err=%s",
                        page_index,
                        rect,
                        text[:30],
                        e,
                    )
                    skipped += 1

        return written, skipped

    @staticmethod
    def rewrite_text_layer(
        doc: fitz.Document,
        pdf_document: PdfDocument,
        page_index: int,
        text_blocks: list,
        preproc_angle: int,
        pdf_settings: object | None = None,
        font_path: str | None = None,
        require_all: bool = False,
    ) -> tuple[int, int]:
        """删除整页文字层后，按 text_blocks 全量重写。

        供"保存"时把用户编辑后的块写回 PDF。先 redact 清空旧文字层，
        再逐块写入（复用 _write_blocks_to_page，与首次写入逻辑一致）。

        Args:
            doc: fitz.Document 实例。
            pdf_document: PdfDocument 状态对象。
            page_index: 页码索引。
            text_blocks: 编辑后的 TextBlock 列表（归一化 [0,1000] bbox）。
            preproc_angle: OCR 预处理旋转角度。
            pdf_settings: PdfGlobalSettings 实例（None 则使用默认值）。
            font_path: 调用方预先解析的共享子集字体路径（保存时整文档共享单一
                子集）。None 时按本页字符内部解析子集。
            require_all: 透传 add_text_layer_batch；True 时任一块被跳过即整页
                不提交（返回 (0, n)），原内容/模型保持不变。

        Returns:
            (written, skipped) 成功写入与被跳过的文本块数量。
        """
        from vibeocr.runtime.documents.models.pdf_ocr_options import PdfGlobalSettings

        settings = pdf_settings if pdf_settings is not None else PdfGlobalSettings()

        from vibeocr.runtime.recognition.models.ocr_result_serializer import (
            text_block_to_dict,
        )

        results = PdfService.add_text_layer_batch(
            doc,
            pdf_document,
            [
                {
                    "page": page_index,
                    "ocr_result": {
                        "preproc_angle": preproc_angle,
                        "text_blocks": [
                            text_block_to_dict(block) for block in text_blocks
                        ],
                    },
                }
            ],
            pdf_settings=settings,
            overwrite=True,
            font_path=font_path,
            require_all=require_all,
        )
        return results.get(page_index, (0, len(text_blocks)))

    @staticmethod
    def delete_text_layers(
        doc: fitz.Document,
        pdf_document: PdfDocument,
        page_index: int,
    ) -> tuple[int, int, bool]:
        """删除整页文字层（词级 redact + 循环验证至清零）。

        用 get_text("words") 取词级 bbox 建 redact（比 block 级精确，避免
        嵌套/合并文本块遗漏）。每轮 redact 后重新检测残留，仅当仍有文字才
        继续下一轮，最多 _DELETE_LAYER_MAX_ROUNDS 轮（防死循环）。

        Returns:
            (initial_word_count, rounds_used, has_residual)
            initial_word_count: 初始词数（删除前）；rounds_used: 实际执行轮数；
            has_residual: 多轮后是否仍有残留（True 需 UI 提示用户）。
        """
        page = doc[page_index]
        words = page.get_text("words")
        if not words:
            # 无文字 → 不做 redact，直接清状态
            PdfService._clear_page_layer_info(
                pdf_document, page_index, content_changed=False
            )
            return 0, 0, False

        initial_word_count = len(words)
        rounds_used = 0
        for round_idx in range(PdfService._DELETE_LAYER_MAX_ROUNDS):
            current_words = page.get_text("words")
            if not current_words:
                break
            for w in current_words:
                page.add_redact_annot(fitz.Rect(w[:4]), fill=None)
            page.apply_redactions(images=fitz.PDF_REDACT_IMAGE_NONE, graphics=0)  # type: ignore[attr-defined]
            rounds_used = round_idx + 1

        has_residual = bool(page.get_text().strip())
        if has_residual:
            logger.warning(
                "page %d 经 %d 轮 redact 仍有残留: %r",
                page_index,
                rounds_used,
                page.get_text()[:50],
            )

        pdf_document.is_modified = True
        PdfService._clear_page_layer_info(pdf_document, page_index)
        pdf_document.pages[page_index].has_text_layer = has_residual
        return initial_word_count, rounds_used, has_residual

    @staticmethod
    def _clear_page_layer_info(
        pdf_document: PdfDocument, page_index: int, *, content_changed: bool = True
    ) -> None:
        """删除文字层后清空页状态（替代旧的 update_page_info 冗余重检）。"""
        if page_index >= len(pdf_document.pages):
            return
        info = pdf_document.pages[page_index]
        if content_changed or info.has_text_layer:
            info.invalidate_text_detection()
        info.has_text_layer = False
        info.ocr_text_blocks = []
        info.ocr_preproc_angle = 0

    # ---- 当前页检查投影 -------------------------------------------------

    @staticmethod
    def _normalize_display_rect(
        rect: fitz.Rect, page_rect: fitz.Rect
    ) -> tuple[float, float, float, float]:
        """显示空间矩形 → [0,1000] 归一化（除以显示宽高）。"""
        return (
            rect.x0 / page_rect.width * 1000,
            rect.y0 / page_rect.height * 1000,
            rect.x1 / page_rect.width * 1000,
            rect.y1 / page_rect.height * 1000,
        )

    @staticmethod
    def page_inspect(
        doc: fitz.Document, pdf_document: PdfDocument, page_index: int
    ) -> "PageInspectResponse":
        """构造单页检查 payload：OCR 块与原生文字层的显示空间归一化投影。

        坐标合同（与预览渲染同一参考系）：
        - 预览 PNG 是 get_pixmap 显示空间（自动应用 /Rotate，CropBox 归零）。
        - raw OCR bbox/polygon 在预处理后的归一化空间，先经
          _denormalize_and_unrotate_bbox/polygon(raw, ocr_preproc_angle, page.rect)
          逆旋转到当前显示空间，再按显示宽高归一到 [0,1000]。
        - 普通原生文字层 get_text 行框在未旋转 CropBox 原点空间，经
          page.rotation_matrix 转到显示空间后同口径归一化。
        - 页面存在可信 OCR 块时 native_lines 为空（该页可编辑文字即该层）。

        Args:
            doc: fitz.Document 实例（调用方持有锁）。
            pdf_document: PdfDocument 状态对象（权威模型）。
            page_index: 页码索引；越界拋 ValueError。
        """
        from vibeocr.runtime.documents.wire_schemas import (
            PageInspectNativeLine,
            PageInspectOcrBlock,
            PageInspectResponse,
        )

        if not isinstance(page_index, int) or not 0 <= page_index < doc.page_count:
            raise ValueError("页索引越界")
        info = pdf_document.pages[page_index]
        page = doc[page_index]
        rect = page.rect
        if rect.width <= 0 or rect.height <= 0:
            raise ValueError("页面几何退化，无法投影检查框")

        # Bound serialized text, geometry and the resulting WebView DOM per page.
        max_boxes, remaining_text = 1000, 128000
        truncated = len(info.ocr_text_blocks) > max_boxes
        ocr_blocks: list[PageInspectOcrBlock] = []
        for index, block in enumerate(info.ocr_text_blocks[:max_boxes]):
            text = block.text[: min(2000, remaining_text)]
            text_truncated = len(text) != len(block.text)
            truncated |= (
                text_truncated
                or len(block.label) > 128
                or bool(block.polygon and len(block.polygon) > 64)
            )
            remaining_text -= len(text)
            bbox = None
            if block.bbox is not None:
                display = PdfService._denormalize_and_unrotate_bbox(
                    block.bbox, info.ocr_preproc_angle, rect
                )
                bbox = PdfService._normalize_display_rect(display, rect)
            polygon: tuple[float, ...] | None = None
            if block.polygon and len(block.polygon) <= 64:
                points = PdfService._denormalize_and_unrotate_polygon(
                    block.polygon, info.ocr_preproc_angle, rect
                )
                polygon = tuple(
                    value
                    for point in points
                    for value in (
                        point.x / rect.width * 1000,
                        point.y / rect.height * 1000,
                    )
                )
            ocr_blocks.append(
                PageInspectOcrBlock(
                    index=index,
                    text=text,
                    text_truncated=text_truncated,
                    score=0.0 if block.score is None else block.score,
                    score_unknown=block.score is None,
                    is_manually_edited=block.is_manually_edited,
                    label=block.label[:128],
                    bbox=bbox,
                    polygon=polygon,
                )
            )

        native_lines: list[PageInspectNativeLine] = []
        if not info.ocr_text_blocks:
            layers = PdfService.detect_text_layers(doc, page_index, limit=max_boxes + 1)
            truncated = len(layers) > max_boxes
            rotation_matrix = page.rotation_matrix
            for layer in layers[:max_boxes]:
                corners = [
                    fitz.Point(layer.bbox[0], layer.bbox[1]) * rotation_matrix,
                    fitz.Point(layer.bbox[2], layer.bbox[1]) * rotation_matrix,
                    fitz.Point(layer.bbox[2], layer.bbox[3]) * rotation_matrix,
                    fitz.Point(layer.bbox[0], layer.bbox[3]) * rotation_matrix,
                ]
                xs = [point.x for point in corners]
                ys = [point.y for point in corners]
                bbox = PdfService._normalize_display_rect(
                    fitz.Rect(min(xs), min(ys), max(xs), max(ys)), rect
                )
                native_lines.append(
                    PageInspectNativeLine(
                        bbox=bbox,
                        text_preview=layer.text_preview,
                        char_count=layer.char_count,
                    )
                )
            # Inspection is a bounded projection; never replace the full model cache.

        return PageInspectResponse(
            page=page_index,
            rotation=int(page.rotation or 0) % 360,
            rect=(rect.x0, rect.y0, rect.x1, rect.y1),
            preproc_angle=info.ocr_preproc_angle,
            truncated=truncated,
            ocr_blocks=ocr_blocks,
            native_lines=native_lines,
        )

    # ---- bbox coordinate transforms --------------------------------

    @staticmethod
    def _denormalize_and_unrotate_bbox(
        bbox: tuple[float, float, float, float],
        preproc_angle: int,
        page_rect: fitz.Rect,
    ) -> fitz.Rect:
        """将 [0, 1000] 归一化 bbox 逆旋转后映射到 PDF 页面坐标。

        当 OCR 预处理旋转了图像（preproc_angle），bbox 坐标在旋转后的空间中。
        此方法执行逆变换，将坐标映射回原始页面坐标。

        Args:
            bbox: 归一化坐标 (x0, y0, x1, y1)，范围 [0, 1000]。
            preproc_angle: 预处理旋转角度 (0, 90, 180, 270)。
            page_rect: PDF 页面矩形 (points)。

        Returns:
            映射后的 fitz.Rect。
        """
        nx0, ny0, nx1, ny1 = (
            bbox[0] / 1000,
            bbox[1] / 1000,
            bbox[2] / 1000,
            bbox[3] / 1000,
        )
        pw, ph = page_rect.width, page_rect.height

        if preproc_angle == 90:
            # PaddleOCR 实测约定（scripts/verify_orient_roundtrip2/3.py）：
            # reported angle == 内容相对正向「顺时针」偏转度数；output_img 是把图
            # 「逆时针」旋转 angle 度得到的正向图，bbox 在 output(正向)空间。
            # 还原回「显示空间」(= 顺时针偏转 angle 度)：把 output bbox「顺时针 90°」。
            # 顺时针 90°: (1-y)→x, x→y
            x0 = (1 - ny1) * pw
            y0 = nx0 * ph
            x1 = (1 - ny0) * pw
            y1 = nx1 * ph
        elif preproc_angle == 180:
            # 中心对称
            x0 = (1 - nx1) * pw
            y0 = (1 - ny1) * ph
            x1 = (1 - nx0) * pw
            y1 = (1 - ny0) * ph
        elif preproc_angle == 270:
            # 顺时针 270° = 逆时针 90°: y→x, (1-x)→y
            x0 = ny0 * pw
            y0 = (1 - nx1) * ph
            x1 = ny1 * pw
            y1 = (1 - nx0) * ph
        else:
            # 0° 或未知角度：直接映射
            x0 = nx0 * pw
            y0 = ny0 * ph
            x1 = nx1 * pw
            y1 = ny1 * ph

        return fitz.Rect(x0, y0, x1, y1)

    @staticmethod
    def _denormalize_and_unrotate_polygon(
        polygon: tuple[float, ...],
        preproc_angle: int,
        page_rect: fitz.Rect,
    ) -> list[fitz.Point]:
        """将 [0,1000] 归一化的 4 点多边形逆旋转到 PDF 页面坐标（不塌缩成 AABB）。

        与 _denormalize_and_unrotate_bbox 同一套象限旋转逻辑，但作用于 4 个点，
        保留多边形的顶点排序（编码阅读方向），不取 min/max 外接矩形。
        返回显示空间的 4 个 Point，顺序与输入多边形一致（PaddleOCR 顺时针 TL,TR,BR,BL）。
        """
        pw, ph = page_rect.width, page_rect.height
        pts: list[fitz.Point] = []
        for i in range(0, len(polygon) - 1, 2):
            nx, ny = polygon[i] / 1000, polygon[i + 1] / 1000
            if preproc_angle == 90:
                x, y = (1 - ny) * pw, nx * ph
            elif preproc_angle == 180:
                x, y = (1 - nx) * pw, (1 - ny) * ph
            elif preproc_angle == 270:
                x, y = ny * pw, (1 - nx) * ph
            else:
                x, y = nx * pw, ny * ph
            pts.append(fitz.Point(x, y))
        return pts

    @staticmethod
    def _poly_orientation(polygon_pts: list[fitz.Point] | None, text: str) -> str:
        """判断文本行方向（horizontal/vertical）。

        - 单字符：永远 horizontal（排版公理——竖排至少 2 字；单字符字形天生高瘦，
          多边形长边落在垂直方向，会误判成 vertical，故单字符不看几何）。
        - 多字符 + 有多边形：按顶点排序判——PaddleOCR 顺时针 TL,TR,BR,BL，
          顶边(TL→TR)为长边则横排，左边(TL→BL)为长边则竖排（实测横排顶边角≈0°、
          竖排左边角≈90°）。这是用真实阅读方向替代 bbox 长宽比启发式的核心。
        - 多字符 + 无多边形：返回 unknown（调用方回退长宽比，绝不回归）。
        """
        if len(text.strip()) <= 1:
            return "horizontal"
        if polygon_pts is None or len(polygon_pts) < 4:
            return "unknown"
        import math

        tl, tr, _br, bl = polygon_pts[0], polygon_pts[1], polygon_pts[2], polygon_pts[3]
        top_len = math.hypot(tr.x - tl.x, tr.y - tl.y)
        left_len = math.hypot(bl.x - tl.x, bl.y - tl.y)
        # 顶边明显比左边长 → 横排（含等长容差，抗多边形轻微倾斜）。
        return "horizontal" if top_len >= left_len * 0.9 else "vertical"

    # bbox_to_pixel 已抽到 vibeocr.runtime.documents.utils.pdf_coords(纯数学,无 fitz 依赖),
    # 供主进程 PDF 预览窗口使用。保留 PdfService 入口以兼容旧调用方和测试。
    @staticmethod
    def bbox_to_pixel(
        bbox: tuple[float, float, float, float],
        page_rect: fitz.Rect | tuple[float, float, float, float],
        render_dpi: int,
        source: str = "pdf",
        rotation: int = 0,
        mediabox: tuple[float, float, float, float] | None = None,
    ) -> tuple[float, float, float, float]:
        from vibeocr.runtime.documents.utils.pdf_coords import bbox_to_pixel

        coordinates = (
            (page_rect.x0, page_rect.y0, page_rect.x1, page_rect.y1)
            if isinstance(page_rect, fitz.Rect)
            else page_rect
        )
        return bbox_to_pixel(
            bbox,
            coordinates,
            render_dpi,
            source=source,
            rotation=rotation,
            mediabox=mediabox,
        )

    # ---- helpers ----------------------------------------------------

    @staticmethod
    def invalidate_thumbnails(
        pdf_document: PdfDocument, page_indices: list[int]
    ) -> None:
        for idx in page_indices:
            if 0 <= idx < len(pdf_document.pages):
                pdf_document.pages[idx].thumbnail = None
