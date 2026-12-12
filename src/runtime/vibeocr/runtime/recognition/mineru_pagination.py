"""MinerU 4.4 派生页在原始文档上的位置。"""

from __future__ import annotations

import hashlib
import json
import math
from dataclasses import dataclass
from itertools import groupby
from pathlib import Path


class PaginationError(ValueError):
    """只含已校验的原页号和产品定义的错误原因。"""


@dataclass(frozen=True)
class PageSlice:
    page: int
    top: float
    bottom: float
    height: float
    left: float = 0.0
    width: float = 1.0

    def restore(self, box: list[float]) -> list[float]:
        left, top, right, bottom = box
        scale = self.bottom - self.top
        return [
            self.left + left * self.width,
            (self.top + top * scale) / self.height,
            self.left + right * self.width,
            (self.top + bottom * scale) / self.height,
        ]


def page_slices(raw: str, page_range: str, path: Path) -> tuple[PageSlice, ...]:
    """SDK 校验附件及页序，产品再核对选页、分片连续性和原页高度。"""
    from mineru.parser.page_range import expand_page_range, format_page_range
    from mineru.parser.pagination import PaginationPlan

    plan = PaginationPlan.from_json(raw)
    # 跨进程返回的分片必须属于这份原件，即使另一份文件的页数和尺寸相同。
    with path.open("rb") as source:
        if hashlib.file_digest(source, "sha256").hexdigest() != plan.source_sha256:
            raise PaginationError("Pagination belongs to another input")
    data = json.loads(raw)
    if plan.kind == "image":
        if page_range not in ("", "all"):
            raise PaginationError("Page selection for a paginated image")
        cuts = data["cuts"]
        return tuple(PageSlice(0, a, b, cuts[-1]) for a, b in zip(cuts, cuts[1:]))

    # SDK 按文件内容识别 PDF，非 PDF 显示名传入的空选区仍表示全文。
    if format_page_range(sorted(set(plan.source_pages))) != expand_page_range(
        page_range, plan.source_count
    ):
        raise PaginationError("Pagination does not cover the requested PDF pages")

    import pymupdf

    slices: list[PageSlice] = []
    with pymupdf.open(path) as document:
        if document.page_count != plan.source_count:
            raise PaginationError("Incorrect PDF source page count")
        for page, group in groupby(
            data["page_mappings"], key=lambda item: item["source_page_index"]
        ):
            mappings = list(group)
            strategy = mappings[0].get("strategy")
            if strategy == "broken":
                raise PaginationError(f"Broken PDF page {page + 1}")
            original = document[page]
            frame = original.rect
            bounds = frame
            if strategy == "extract_image":
                # 普通纸张内嵌长图时，分片只有图像内容，不含纸张留白。
                images = original.get_image_info()
                if len(images) != 1:
                    raise PaginationError(f"Ambiguous PDF image on page {page + 1}")
                bounds = (
                    pymupdf.Rect(images[0]["bbox"]) * original.rotation_matrix
                ) & frame
            # 两个解析器的单精度坐标在平移、缩放后有舍入差异。
            # 仅跨解析器核对外边界时，按原始坐标量级预留四倍单精度误差。
            scale = max(frame.width, frame.height, *map(abs, original.mediabox))
            edge_tolerance = max(0.001, scale * 2**-21)
            if bounds.is_empty or frame.is_empty:
                raise PaginationError(f"Empty PDF bounds on page {page + 1}")
            expected = None
            for mapping in mappings:
                interval = mapping.get("source_y_range_pt")
                if (
                    strategy != mapping.get("strategy")
                    or not isinstance(interval, list)
                    or len(interval) != 2
                    or any(
                        type(v) not in (int, float) or not math.isfinite(v)
                        for v in interval
                    )
                ):
                    raise PaginationError(f"Invalid PDF slice on page {page + 1}")
                top, bottom = interval
                # 相邻分片共用附件内同一个切点，不涉及 PDF 坐标重算。
                if bottom <= top or (
                    abs(top - bounds.y0) > edge_tolerance
                    if expected is None
                    else top != expected
                ):
                    raise PaginationError(
                        f"Discontinuous PDF slices on page {page + 1}"
                    )
                expected = bottom
                if strategy == "passthrough":
                    if len(mappings) != 1:
                        raise PaginationError(f"Invalid passthrough page {page + 1}")
                    slices.append(PageSlice(page, 0, 1, 1))
                    continue
                slices.append(
                    PageSlice(
                        page,
                        top,
                        bottom,
                        frame.height,
                        bounds.x0 / frame.width,
                        bounds.width / frame.width,
                    )
                )
            if expected is None or abs(expected - bounds.y1) > edge_tolerance:
                raise PaginationError(f"Incomplete PDF page {page + 1}")
    return tuple(slices)
