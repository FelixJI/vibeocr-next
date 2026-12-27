"""选页导出约束。宿主在写入前校验请求，渲染与复制只在 PDF worker 内执行。"""

from __future__ import annotations

from contextlib import contextmanager
from typing import TYPE_CHECKING

if TYPE_CHECKING:
    from collections.abc import Iterator

    import pymupdf as fitz


def require_page_copy(
    pages: list[int] | None,
    *,
    path: str | None,
    copy_export: bool,
    overwrite: bool,
    rewrite_text_layers: bool,
    rebind_target: bool,
) -> None:
    """选页不能变为覆盖原件、改变保存目标或重写整份文档。"""
    if (
        not path
        or not path.strip()
        or not copy_export
        or overwrite
        or rewrite_text_layers
        or rebind_target
    ):
        raise ValueError("Page copy requires a new target and no-clobber copy export")
    if (
        not pages
        or len(pages) > 512
        or any(type(p) is not int or not 0 <= p <= 4095 for p in pages)
        or len(set(pages)) != len(pages)
    ):
        raise ValueError("Invalid page copy selection")


def _has_cross_range_links(source: fitz.Document, pages: list[int]) -> bool:
    import pymupdf as fitz

    if pages[-1] - pages[0] + 1 == len(pages):
        return False
    # 连续区间内，各页在副本中的下标与原下标的差相等。
    shift = {page: index - page for index, page in enumerate(pages)}
    return any(
        link["kind"] == fitz.LINK_GOTO
        and link["page"] in shift
        and shift[link["page"]] != shift[page]
        for page in pages
        for link in source[page].get_links()
    )


@contextmanager
def selected_page_copy(
    source: fitz.Document, pages: list[int]
) -> Iterator[fitz.Document]:
    """只在此上下文中使用独立选页文档，调用者已校验并排序。"""
    import pymupdf as fitz

    # 重排后表单目录可能消失，但页面仍有控件。只在私有副本上固定可见值，
    # 避免默认 insert_pdf 修补活动表单，或携带未选中页的字段。
    # insert_pdf 会丢弃指向区间外的链接，跨段互链需要一次性重映射页码。
    has_forms = any(source[index].first_widget is not None for index in pages)
    # insert_pdf 会从输入批注和副本移除 /P 和 /Popup。直接保存私有快照
    # 的选页结果，保留原件和副本中批注的所属页与弹注。
    has_annotations = any(source[index].first_annot is not None for index in pages)
    if has_forms or has_annotations or _has_cross_range_links(source, pages):
        # 和 _save_full 相同，MuPDF 序列化后不能再依赖旧的增量记录。
        source._vibeocr_incremental_unsafe = True
        with fitz.open(
            stream=source.tobytes(no_new_id=True), filetype="pdf"
        ) as private:
            private.select(pages)
            if has_forms:
                private.bake(annots=False, widgets=True)
            yield private
        return

    # 普通文档只复制选中的连续区间，跨区间共享资源，避免逐段扫描全书表单。
    with fitz.open() as target:
        first = pages[0]
        for offset, last in enumerate(pages):
            final = offset == len(pages) - 1
            if not final and pages[offset + 1] == last + 1:
                continue
            target.insert_pdf(
                source, from_page=first, to_page=last, widgets=False, final=final
            )
            if not final:
                first = pages[offset + 1]
        yield target
