"""MinerU 4.4 派生页在原始文档上的位置。"""

from __future__ import annotations

import json
import math
from dataclasses import dataclass


class PaginationError(ValueError):
    """只含已校验的原页号和产品定义的错误原因。"""


@dataclass(frozen=True)
class PageSlice:
    page: int
    top: float
    bottom: float
    height: float

    def restore(self, box: list[float]) -> list[float]:
        left, top, right, bottom = box
        scale = self.bottom - self.top
        return [
            left,
            (self.top + top * scale) / self.height,
            right,
            (self.top + bottom * scale) / self.height,
        ]


def page_slices(raw: str, page_range: str) -> tuple[PageSlice, ...]:
    """SDK 校验附件及页序，产品再核对选页、分片连续性和原页高度。"""
    from mineru.parser.page_range import expand_page_range, format_page_range
    from mineru.parser.pagination import PaginationPlan

    plan = PaginationPlan.from_json(raw)
    data = json.loads(raw)
    if plan.kind == "image":
        if page_range:
            raise PaginationError("Image pagination for a PDF")
        cuts = data["cuts"]
        return tuple(PageSlice(0, a, b, cuts[-1]) for a, b in zip(cuts, cuts[1:]))

    if not page_range or format_page_range(
        sorted(set(plan.source_pages))
    ) != expand_page_range(page_range, plan.source_count):
        raise PaginationError("Pagination does not cover the requested PDF pages")

    heights: dict[int, float] = {}
    slices = []
    for mapping in data["page_mappings"]:
        page = mapping["source_page_index"]
        interval = mapping.get("source_y_range_pt")
        if mapping.get("strategy") == "broken":
            raise PaginationError(f"Broken PDF page {page + 1}")
        if (
            not isinstance(interval, list)
            or len(interval) != 2
            or any(
                type(value) not in (int, float) or not math.isfinite(value)
                for value in interval
            )
        ):
            raise PaginationError("Invalid PDF slice interval")
        top, bottom = interval
        if top != heights.get(page, 0) or bottom <= top:
            raise PaginationError("Discontinuous PDF slices")
        heights[page] = bottom
        slices.append((page, top, bottom))
    return tuple(
        PageSlice(page, top, bottom, heights[page]) for page, top, bottom in slices
    )
