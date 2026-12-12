"""Preserve PaddleX V4 reading order across PP-StructureV3 region assembly."""

from __future__ import annotations

import logging
from typing import Any


def flatten_quad(quad: Any) -> tuple[float, ...] | None:
    if quad is None:
        return None
    import numpy as np

    values = np.asarray(quad, dtype=float)
    if values.shape not in ((4, 2), (8,)) or not np.isfinite(values).all():
        return None
    return tuple(values.ravel().tolist())


def _uncross(points):
    """Restore the perimeter if opposite edges cross, preserving concave quads."""

    def side(a, b, p):
        return (b[0] - a[0]) * (p[1] - a[1]) - (b[1] - a[1]) * (p[0] - a[0])

    def crosses(a, b, c, d):
        return side(a, b, c) * side(a, b, d) < 0 and side(c, d, a) * side(c, d, b) < 0

    a, b, c, d = points
    if crosses(a, b, c, d):
        return [a, c, b, d]
    if crosses(b, c, d, a):
        return [a, b, d, c]
    return points


def visible_polygon(box: dict) -> tuple[float, ...] | None:
    """Intersect a V4 quad with the page without changing the detector geometry."""
    quad = flatten_quad(box.get("quad"))
    size = box.get("_v4_image_size")
    if quad is None or size is None:
        return quad
    width, height = size
    points = _uncross(list(zip(quad[::2], quad[1::2], strict=True)))
    # Sutherland-Hodgman clipping, one half-plane at a time.
    for axis, edge, direction in (
        (0, 0, 1),
        (0, width, -1),
        (1, 0, 1),
        (1, height, -1),
    ):
        clipped = []
        previous = points[-1]
        for current in points:
            start = direction * (previous[axis] - edge)
            end = direction * (current[axis] - edge)
            if start * end < 0:
                a, b = previous[1 - axis], current[1 - axis]
                cross = a + (b - a) * (start / (start - end))
                clipped.append((edge, cross) if axis == 0 else (cross, edge))
            if end >= 0:
                clipped.append(current)
            previous = current
        points = list(dict.fromkeys(clipped))
        if len(points) < 3:
            return None
    if not sum(
        points[i - 1][0] * y - points[i - 1][1] * x for i, (x, y) in enumerate(points)
    ):
        return None
    if len(points) == 3:
        # The wire requires four pairs. Split the closing edge exactly.
        points.append(
            ((points[0][0] + points[-1][0]) / 2, (points[0][1] + points[-1][1]) / 2)
        )
    return tuple(float(value) for point in points for value in point)


def polygon_bounds(
    polygon: tuple[float, ...] | None,
) -> tuple[float, float, float, float] | None:
    """Keep rectangular inspection highlights aligned with the visible footprint."""
    if not polygon:
        return None
    xs, ys = polygon[::2], polygon[1::2]
    return min(xs), min(ys), max(xs), max(ys)


def _group_columns(blocks: list[Any]) -> None:
    """Keep order within columns when V4 alternates between two parallel text runs.

    Only consecutive prose participates. Headers, tables, figures, formulas,
    spanning paragraphs and unranked blocks delimit independent runs.
    """
    if len(blocks) < 4:
        return
    left = min(b.bbox[0] for b in blocks)
    right = max(b.bbox[2] for b in blocks)
    middle = (left + right) / 2
    margin = (right - left) * 0.02
    start = 0
    for i in range(len(blocks) + 1):
        if i < len(blocks):
            block = blocks[i]
            x0, _, x1, _ = block.bbox
            if (
                block.label in ("text", "paragraph_title")
                and block.v4_order_rank is not None
                and (x1 <= middle - margin or x0 >= middle + margin)
            ):
                continue
        run = blocks[start:i]
        start = i + 1
        if len(run) < 4:
            continue
        lhs = [b for b in run if b.bbox[2] < middle]
        rhs = [b for b in run if b.bbox[0] > middle]
        if min(len(lhs), len(rhs)) < 2:
            continue

        # Exclude marginal notes and isolated side labels. Both text columns
        # must extend over the same vertical band with stacked paragraphs.
        def column_span(column):
            body = [
                b.bbox
                for b in column
                if b.label == "text" and b.bbox[2] - b.bbox[0] >= (right - left) / 4
            ]
            if len(body) < 2 or min(b[3] for b in body) > max(b[1] for b in body):
                return None
            return min(b[1] for b in body), max(b[3] for b in body)

        a, b = column_span(lhs), column_span(rhs)
        if not a or not b or min(a[1], b[1]) <= max(a[0], b[0]):
            continue
        sides = [item.bbox[0] > middle for item in run]
        if sum(x != y for x, y in zip(sides, sides[1:])) < 2:
            continue
        # Follow the model’s first column, including right-to-left pages.
        blocks[i - len(run) : i] = rhs + lhs if sides[0] else lhs + rhs
        for item in run:
            item.order_source = "pp_doclayout_v4_column_guarded"


def _retain_v4_detections(root: Any) -> None:
    """Leave V4 quad filtering as the single authority before table cropping.

    PaddleX 3.8 crops tables before standardized_data, then filters overlapping
    AABBs again, separating table_res_list from its boxes. Scope the override
    to this instance, like the document rotation adapter.
    """
    from types import FunctionType, MethodType

    method = root.standardized_data.__func__
    if "remove_overlap_blocks" not in method.__code__.co_names:
        raise RuntimeError("Unsupported PaddleX layout overlap boundary")

    def retain(layout, **_kwargs):
        return layout

    scoped = FunctionType(
        method.__code__,
        {**method.__globals__, "remove_overlap_blocks": retain},
        method.__name__,
        method.__defaults__,
        method.__closure__,
    )
    scoped.__kwdefaults__ = method.__kwdefaults__
    root.standardized_data = MethodType(scoped, root)


def install_reading_order(root: Any) -> None:
    """Adapt only this pipeline instance. PaddleX 3.8 supplies keyword arguments."""
    if hasattr(root, "standardized_data"):
        _retain_v4_detections(root)
    assemble = root.get_layout_parsing_objects
    xycut = root.sort_layout_parsing_blocks

    def assemble_with_layout(**kwargs):
        tables = kwargs.get("table_res_list")
        if tables and len(tables) != sum(
            box["label"] == "table" for box in kwargs["layout_det_res"]["boxes"]
        ):
            raise ValueError("PaddleX table regions no longer match layout detections")
        page = assemble(**kwargs)
        groups = kwargs["region_block_ocr_idx_map"]["region_to_block_map"]
        boxes = kwargs["layout_det_res"]["boxes"]
        # get_layout_parsing_objects skips empty regions in detection order.
        indices = (
            groups[i]
            for i in range(len(kwargs["region_det_res"]["boxes"]))
            if len(groups[i])
        )
        for region, group in zip(page.block_map.values(), indices, strict=True):
            for block, index in zip(region.block_map.values(), group, strict=True):
                box = boxes[index]
                block.v4_order_rank = box.get("_v4_order_rank")
                block.v4_raw_label = box.get("_v4_raw_label")
                block.v4_quad = flatten_quad(box.get("quad"))
                block.v4_polygon = visible_polygon(box)
        return page

    def sort_blocks(page):
        blocks = [
            block
            for region in page.block_map.values()
            for block in region.block_map.values()
        ]
        ranked = sorted(
            (block for block in blocks if block.v4_order_rank is not None),
            key=lambda block: block.v4_order_rank,
        )
        for block in ranked:
            block.order_source = "pp_doclayout_v4"
        if len(ranked) == len(blocks):
            _group_columns(ranked)
            return ranked

        # xycut can rewrite labels and boxes in place. Only borrow its positions
        # for unranked items (e.g. a recovered table), never its geometry.
        saved = [(block, list(block.bbox), block.label) for block in blocks]
        try:
            fallback = list(xycut(page))
        except (ValueError, IndexError, RuntimeError):
            logging.getLogger(__name__).warning("Layout xycut failed", exc_info=True)
            fallback = []
        finally:
            for block, bbox, label in saved:
                block.bbox, block.label = bbox, label
        source = "xycut_fallback"
        if len(fallback) != len(blocks) or set(map(id, fallback)) != set(
            map(id, blocks)
        ):
            fallback = sorted(blocks, key=lambda b: (b.bbox[1], b.bbox[0]))
            source = "geometry_fallback"
        # Anchor each unranked block to its neighbours in the same region.
        # Moving it to a global xycut index could split an unrelated figure.
        positions = {id(block): i for i, block in enumerate(fallback)}
        before: dict[int, list[Any]] = {}
        after: dict[int, list[Any]] = {}
        unanchored = []
        for region in page.block_map.values():
            group = sorted(region.block_map.values(), key=lambda b: positions[id(b)])
            local = iter(
                sorted(
                    (b for b in group if b.v4_order_rank is not None),
                    key=lambda b: b.v4_order_rank,
                )
            )
            previous = None
            pending = []
            for block in group:
                if block.v4_order_rank is None:
                    block.order_source = source
                    pending.append(block)
                else:
                    previous = next(local)
                    before[id(previous)] = pending
                    pending = []
            if previous is None:
                unanchored.extend(pending)
            else:
                after[id(previous)] = pending
        result = []
        for block in ranked:
            result.extend(before[id(block)])
            result.append(block)
            result.extend(after.get(id(block), ()))
        for block in sorted(unanchored, key=lambda b: positions[id(b)]):
            result.insert(positions[id(block)], block)
        _group_columns(result)
        return result

    root.get_layout_parsing_objects = assemble_with_layout
    root.sort_layout_parsing_blocks = sort_blocks
