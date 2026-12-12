"""Page-space layout geometry for the private PaddleOCR-VL document worker."""

from __future__ import annotations

import math
from bisect import bisect_right
from collections import Counter
from dataclasses import dataclass

from vibeocr.runtime.recognition.layout_v4 import (
    _group_columns,
    flatten_quad,
    polygon_bounds,
    visible_polygon,
)


@dataclass(frozen=True, slots=True)
class PageStrip:
    axis: int
    start: int
    end: int

    def extract(self, image):
        if self.axis == 0:
            return image[:, self.start : self.end]
        return image[self.start : self.end]


@dataclass(slots=True)
class PageRegion:
    label: str
    raw_label: str
    box: tuple[float, float, float, float]
    polygon: tuple[float, ...] | None
    class_id: int
    score: float
    strip: PageStrip
    tiles: set[PageStrip]
    clipped_start: bool
    clipped_end: bool
    v4_order_rank: int | None
    order_source: str
    bbox: tuple[float, float, float, float]

    @classmethod
    def from_detection(cls, detection: dict, strip: PageStrip, size: tuple[int, int]):
        """Clip to actual strip pixels before translating to the physical page."""
        width, height = size
        axis = strip.axis
        end = size[axis]
        strip_size = (
            (strip.end - strip.start, height)
            if axis == 0
            else (width, strip.end - strip.start)
        )
        x_offset, y_offset = (strip.start, 0) if axis == 0 else (0, strip.start)
        offsets = (x_offset, y_offset)

        quad = flatten_quad(detection.get("quad"))
        if quad is not None:
            polygon = visible_polygon({"quad": quad, "_v4_image_size": strip_size})
            if polygon is None:
                return None
            geometry = polygon_bounds(polygon)
        else:
            polygon = None
            geometry = tuple(
                min(max(float(point), 0), strip_size[i % 2])
                for i, point in enumerate(detection["coordinate"])
            )
        x0, y0, x1, y1 = geometry
        if not all(math.isfinite(point) for point in geometry) or x1 <= x0 or y1 <= y0:
            return None
        box = (x0 + x_offset, y0 + y_offset, x1 + x_offset, y1 + y_offset)
        if polygon is not None:
            polygon = tuple(point + offsets[i % 2] for i, point in enumerate(polygon))

        # Only a cut at an internal edge is eligible for reconciling two fragments.
        tolerance = min(12, max(2, (strip.end - strip.start) * 0.01))
        return cls(
            label=detection["label"],
            raw_label=detection.get("_v4_raw_label") or detection["label"],
            box=box,
            polygon=polygon,
            class_id=int(detection["cls_id"]),
            score=float(detection["score"]),
            strip=strip,
            tiles={strip},
            clipped_start=strip.start > 0 and geometry[axis] <= tolerance,
            clipped_end=strip.end < end
            and geometry[axis + 2] >= strip_size[axis] - tolerance,
            v4_order_rank=detection.get("_v4_order_rank"),
            order_source=detection.get("_v4_order_source", "geometry_fallback"),
            bbox=box,
        )


def page_strips(size: tuple[int, int]) -> list[PageStrip]:
    width, height = size
    axis = int(height >= width)
    long, short = max(size), min(size)
    if long <= 2.5 * short:
        return [PageStrip(axis, 0, long)]
    # Each strip is close to a page's aspect ratio when V4 resizes it to 800².
    length, overlap = 2 * short, max(1, short // 2)
    starts = range(0, long - overlap, length - overlap)
    if len(starts) > 32:
        raise ValueError("VL 文档长页分片超出上限")
    return [PageStrip(axis, start, min(start + length, long)) for start in starts]


def _overlap(a: tuple[float, ...], b: tuple[float, ...], axis: int) -> float:
    return max(0.0, min(a[axis + 2], b[axis + 2]) - max(a[axis], b[axis]))


def _span(box: tuple[float, ...], axis: int) -> float:
    return box[axis + 2] - box[axis]


def _matching_region(previous: PageRegion, new: PageRegion) -> float:
    if (
        previous.tiles.intersection(new.tiles)
        or previous.label != new.label
        or max(tile.end for tile in previous.tiles) <= new.strip.start
    ):
        return 0.0
    axis = previous.strip.axis
    cross = 1 - axis
    cross_overlap = _overlap(previous.box, new.box, cross)
    cross_ratio = cross_overlap / max(_span(previous.box, cross), _span(new.box, cross))
    if cross_ratio < 0.75:
        return 0.0
    parallel = _overlap(previous.box, new.box, axis)
    shorter = min(_span(previous.box, axis), _span(new.box, axis))
    if parallel >= 0.65 * shorter:
        return cross_ratio * parallel / shorter

    # A region taller than the overlap can appear clipped in both adjacent
    # strips. Accept its continuation only when it covers the shared band.
    previous_end = max(tile.end for tile in previous.tiles)
    if previous.clipped_end and new.clipped_start and parallel > 0:
        seam = previous_end - new.strip.start
        if parallel >= 0.8 * seam:
            return cross_ratio * parallel / seam
    return 0.0


def _combine(previous: PageRegion, new: PageRegion) -> PageRegion:
    axis = previous.strip.axis
    if (
        previous.clipped_end
        and new.clipped_start
        and (
            previous.box[axis] < new.box[axis]
            and new.box[axis + 2] > previous.box[axis + 2]
        )
    ):
        # Each detection carries only part of the shape. Keep their shared
        # extent in the original coordinate system and use its bounding box.
        previous.box = (
            min(previous.box[0], new.box[0]),
            min(previous.box[1], new.box[1]),
            max(previous.box[2], new.box[2]),
            max(previous.box[3], new.box[3]),
        )
        previous.polygon = None
        previous.clipped_end = new.clipped_end
        previous.order_source = "pp_doclayout_v4_strip_overlap"
        previous.tiles.update(new.tiles)
        return previous

    def quality(region: PageRegion):
        return (
            -(region.clipped_start + region.clipped_end),
            _span(region.box, axis),
            region.score,
        )

    winner = max((previous, new), key=quality)
    winner.tiles.update(previous.tiles | new.tiles)
    return winner


def reconcile_strips(detections: list[PageRegion]) -> list[PageRegion]:
    regions: list[PageRegion] = []
    for candidate in detections:
        best = 0.0
        matching = None
        for i, region in enumerate(regions):
            match = _matching_region(region, candidate)
            if match > best:
                matching, best = i, match
        if matching is None:
            regions.append(candidate)
        else:
            regions[matching] = _combine(regions[matching], candidate)
    return regions


def _upright_box(box, size, turns):
    width, height = size
    x0, y0, x1, y1 = box
    if turns == 1:
        return y0, width - x1, y1, width - x0
    if turns == 2:
        return width - x1, height - y1, width - x0, height - y0
    if turns == 3:
        return height - y1, x0, height - y0, x1
    return box


def order_regions(
    regions: list[PageRegion],
    strips: list[PageStrip],
    size: tuple[int, int],
    turns: int,
) -> list[PageRegion]:
    for region in regions:
        # Reading-order heuristics run upright. Published geometry stays original.
        region.bbox = _upright_box(region.box, size, turns)

    def top_left(region):
        return region.bbox[1], region.bbox[0]

    def order_strip(items, strip):
        ranked = sorted(
            (
                item
                for item in items
                if item.v4_order_rank is not None and item.strip == strip
            ),
            key=lambda item: item.v4_order_rank,
        )
        for item in sorted(
            (
                item
                for item in items
                if item.v4_order_rank is None or item.strip != strip
            ),
            key=top_left,
        ):
            position = next(
                (
                    i
                    for i, other in enumerate(ranked)
                    if top_left(other) > top_left(item)
                ),
                len(ranked),
            )
            ranked.insert(position, item)
        return ranked

    if len(strips) == 1:
        ordered = order_strip(regions, strips[0])
    else:
        cuts = [(a.end + b.start) / 2 for a, b in zip(strips, strips[1:])]
        groups: list[list[PageRegion]] = [[] for _ in strips]
        axis = strips[0].axis
        for region in regions:
            center = (region.box[axis] + region.box[axis + 2]) / 2
            group = bisect_right(cuts, center)
            if region.strip != strips[group]:
                # Only ranks from the same inference are comparable.
                if region.order_source != "pp_doclayout_v4_strip_overlap":
                    region.order_source = "geometry_fallback"
            groups[group].append(region)
        # The original strip axis may point upwards in the upright page.
        reverse = turns == 2 or (axis == 0 and turns == 1) or (axis == 1 and turns == 3)
        paired = list(zip(groups, strips, strict=True))
        ordered = [
            region
            for group, strip in (reversed(paired) if reverse else paired)
            for region in order_strip(group, strip)
        ]
    _group_columns(ordered)
    return ordered


def layout_regions(image, predict) -> tuple[list[PageRegion], int | None, int]:
    from paddlex.inference.pipelines.components.common.page_rectify import (
        plan_page_correction,
    )

    height, width = image.shape[:2]
    size = (width, height)
    strips = page_strips(size)
    detections = []
    orientation_votes: Counter[int] = Counter()
    for strip in strips:
        part = strip.extract(image)
        (prediction,) = list(predict(part))
        new = [
            region
            for box in prediction["boxes"]
            if box["label"] != "seal"
            and (region := PageRegion.from_detection(box, strip, size)) is not None
        ]
        detections.extend(new)
        warp = prediction.get("warp_params")
        if (
            new
            and warp is not None
            and all(map(math.isfinite, warp))
            and warp[1] >= 0.9
        ):
            correction = plan_page_correction(
                part.shape,
                warp,
                min_roll=math.inf,
                min_shear=math.inf,
                min_keystone=math.inf,
            )
            orientation_votes[correction.rot90_k if correction is not None else 0] += 1
    turns = None
    if orientation_votes:
        largest, votes = orientation_votes.most_common(1)[0]
        if votes > sum(orientation_votes.values()) / 2:
            turns = largest
    regions = reconcile_strips(detections) if len(strips) > 1 else detections
    return order_regions(regions, strips, size, turns or 0), turns, len(strips)
