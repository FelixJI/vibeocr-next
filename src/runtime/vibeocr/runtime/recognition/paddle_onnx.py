"""Managed PaddleOCR ONNX models, request snapshots and owned sessions."""

from __future__ import annotations

import json
import logging
import os
import threading
from collections import Counter
from collections.abc import Callable
from contextlib import contextmanager
from contextvars import ContextVar
from dataclasses import asdict
from importlib.resources import files
from pathlib import Path
from typing import Any

from vibeocr.runtime.environments.document_models import document_models
from vibeocr.runtime.environments.model_cache import (
    LocalModelsNotPrepared,
    ModelAsset,
    ModelFile,
    paddle_model_groups,
    prepare_models,
    report_model_progress,
)
from vibeocr.runtime.recognition.layout_v4 import install_reading_order

logger = logging.getLogger(__name__)
# 统一推理闭包：directml 是唯一受管配方；设备层支持 DirectML EP 与
# CPU EP 的同闭包切换（#299 的 cpu/cuda 分设备配方已退役）。
PROVIDERS = {
    "cpu": "CPUExecutionProvider",
    "directml": "DmlExecutionProvider",
}
_CPU_OCR_INTRA_OP_THREADS = 4
PRESETS = ("tiny", "small", "medium")
PIPELINES = ("OCR", "TABLE_RECOGNITION", "PP-StructureV3")
_RETIRED = ("use_formula_recognition", "use_seal_recognition", "use_chart_recognition")
_PP_STRUCTURE_LAYOUT_MODEL_NAME = "PP-DocLayoutV4"
_PP_DOCLAYOUT_V4_THRESHOLD = 0.3
# 官方 PP-DocLayoutV4 25 类标签（inference.yml 字母序 0..24）对应的合并策略，
# 对齐 PaddleX 3.8 PaddleOCR-VL-1.8.yaml，避免复用 plus-L 的 0..19 类索引错位。
_PP_DOCLAYOUT_V4_LABELS: tuple[str, ...] = (
    "abstract",
    "algorithm",
    "aside_text",
    "chart",
    "content",
    "display_formula",
    "doc_title",
    "figure_title",
    "footer",
    "footer_image",
    "footnote",
    "formula_number",
    "header",
    "header_image",
    "image",
    "inline_formula",
    "number",
    "paragraph_title",
    "reference",
    "reference_content",
    "seal",
    "table",
    "text",
    "vertical_text",
    "vision_footnote",
)
_PP_DOCLAYOUT_V4_LARGE_MERGE_LABELS = frozenset(
    {"chart", "display_formula", "doc_title", "inline_formula", "paragraph_title"}
)
_PP_DOCLAYOUT_V4_MERGE_BBOXES_MODE: dict[int, str] = {
    idx: ("large" if label in _PP_DOCLAYOUT_V4_LARGE_MERGE_LABELS else "union")
    for idx, label in enumerate(_PP_DOCLAYOUT_V4_LABELS)
}
# V4 新增/细化标签归一化到 PP-StructureV3 消费契约，保留其余全部官方语义标签。
_V4_LABEL_NORMALIZATION: dict[str, str] = {
    "display_formula": "formula",
    "inline_formula": "formula",
    "vertical_text": "text",
    "header_image": "image",
    "footer_image": "image",
}
_CONSTRUCTION_LOCK = threading.RLock()
_SNAPSHOT: ContextVar[dict | None] = ContextVar("paddle_onnx_snapshot", default=None)
_CANCELLED: ContextVar[Callable[[], bool]] = ContextVar(
    "paddle_onnx_cancelled", default=lambda: False
)


class PaddleOnnxError(RuntimeError):
    """Deterministic native/model failure; the submitted task must not replay."""

    reason = "paddle_onnx_failed"


class UnsupportedPaddleSource(PaddleOnnxError):
    """The saved source has no pinned assets for this runtime."""


class PaddleModelPreparationError(PaddleOnnxError):
    """Model assets failed before provider or session initialization."""

    reason = "model_preparation_failed"


class VLModelError(PaddleModelPreparationError):
    reason = "vl_model_not_prepared"


class VLProjectorError(VLModelError):
    reason = "vl_projector_unavailable"


class PaddleOnnxCancelled(PaddleOnnxError):
    """The owning worker was stopped for an acknowledged task cancellation."""


def cancellation_callback() -> Callable[[], bool]:
    return _CANCELLED.get()


def cancelled() -> bool:
    return _CANCELLED.get()()


def is_ort_environment() -> bool:
    return os.environ.get("VIBEOCR_PRODUCT_RUNTIME") == "1"


def model_catalog() -> dict:
    return json.loads(
        files("vibeocr.runtime.environments")
        .joinpath("paddle_onnx_models.json")
        .read_text(encoding="utf-8")
    )["models"]


def normalize_layout_label(label: Any) -> str:
    """将 PP-DocLayoutV4 官方标签归一化为 PP-StructureV3 下游一致语义标签。"""
    text = str(label or "text").strip()
    if not text:
        return "text"
    return _V4_LABEL_NORMALIZATION.get(text, text)


def _layout_v4_asset(source: str) -> ModelAsset:
    """复用 #447 的 document_models('layout', source) 固定清单，禁止重复声明。"""
    (asset,) = document_models("layout", source)
    return asset


def _document_asset_listing(asset: ModelAsset, *, model_name: str) -> dict[str, Any]:
    return {
        "namespace": asset.namespace,
        "repo_id": asset.repo_id,
        "model_name": model_name,
        "revision": asset.revision,
        "files": [asdict(entry) for entry in asset.files],
    }


def _resolve_auto_device(default_device: str) -> tuple[str, bool]:
    """按真实可用性解析 auto 设备。

    只有生效默认是 DirectML 时才探测硬件（复用 DXGI ``hardware_adapters``，
    无 NVML/厂商专用栈）：存在硬件适配器→directml，否则回退 CPU。探测
    异常原样传播，不把闭包/系统故障伪装成“无硬件”的静默 CPU 回退；
    返回 (device, fallback) 供快照记录可观察的回退事实。
    """
    if default_device != "directml":
        return default_device, False
    from vibeocr.runtime.recognition.directml_devices import hardware_adapters

    if hardware_adapters():
        return "directml", False
    return "cpu", True


def paddle_model_source(source_ids: tuple[str, ...]) -> str:
    return next(
        (
            entry.removeprefix("paddleocr-")
            for entry in source_ids
            if entry.startswith("paddleocr-")
        ),
        os.environ.get("PADDLE_PDX_MODEL_SOURCE", "modelscope"),
    )


def _freeze_ort_device(requested_device: str, default_device: str | None) -> dict:
    default_device = default_device or os.environ.get(
        "VIBEOCR_RECOGNITION_DEVICE", "auto"
    )
    # 省略与显式 auto 等价（docs 契约）：一律经 auto resolver 按真实
    # 可用性解析（cpu 默认不探测；探测异常不吞）；显式 cpu/directml
    # 保持原值，显式 directml 缺硬件仍明确失败。
    if requested_device == "auto":
        device, auto_device_fallback = _resolve_auto_device(
            "directml" if default_device == "auto" else default_device
        )
        if auto_device_fallback:
            logger.info(
                "[PaddleOnnx] auto 设备回退 CPU：未发现可启用 DirectML 的硬件适配器"
            )
    else:
        device = requested_device
        auto_device_fallback = False
    if not is_ort_environment() or device not in PROVIDERS:
        raise PaddleOnnxError("Provider requires the product ONNX runtime")
    device_id = 0
    adapter = None
    if device == "directml":
        from vibeocr.runtime.recognition.directml_devices import hardware_adapters

        adapters = hardware_adapters()
        if not adapters:
            raise PaddleOnnxError("DirectML hardware adapter unavailable")
        adapter = adapters[0]
        device_id = adapter["device_id"]
    return {
        "device": device,
        "provider": PROVIDERS[device],
        "auto_device_fallback": auto_device_fallback,
        "device_id": device_id,
        "adapter": adapter,
    }


def _official_source(source_ids: tuple[str, ...]) -> str:
    source = paddle_model_source(source_ids)
    if source not in {"huggingface", "modelscope"}:
        raise UnsupportedPaddleSource(
            "Paddle ONNX requires official Hugging Face or ModelScope assets"
        )
    return source


def _layout_metadata(asset: ModelAsset) -> dict[str, str]:
    return {
        "model_name": _PP_STRUCTURE_LAYOUT_MODEL_NAME,
        "asset_name": asset.local_name,
        "namespace": asset.namespace,
        "repo_id": asset.repo_id,
        "revision": asset.revision,
    }


def freeze_layout(
    source_ids: tuple[str, ...] = (), default_device: str | None = None
) -> dict:
    device = _freeze_ort_device("auto", default_device)
    source = _official_source(source_ids)
    return {
        **device,
        "source": source,
        "layout_model": _layout_metadata(_layout_v4_asset(source)),
    }


def freeze_request(
    options: dict,
    source_ids: tuple[str, ...] = (),
    *,
    pipeline_id: str = "OCR",
    default_device: str | None = None,
) -> dict:
    if pipeline_id not in PIPELINES:
        raise PaddleOnnxError("Unsupported Paddle ONNX pipeline")
    if any(options.get(key) for key in _RETIRED):
        raise PaddleOnnxError("Formula, seal and chart recognition are retired")
    preset = options.get("model_preset", "small")
    if preset not in PRESETS:
        raise PaddleOnnxError("Unsupported Paddle ONNX model preset")
    device = _freeze_ort_device(options.get("device", "auto"), default_device)
    source = _official_source(source_ids)
    selections = {
        "use_doc_orientation_classify": options.get(
            "use_doc_orientation_classify", True
        ),
        "use_doc_unwarping": options.get("use_doc_unwarping", False),
        "use_textline_orientation": options.get("use_textline_orientation", False),
        "use_table_recognition": options.get("use_table_recognition", True),
        "use_table_orientation_classify": options.get(
            "use_table_orientation_classify", True
        ),
    }
    groups = paddle_model_groups(pipeline_id, preset)
    names = list(groups[preset])
    if selections["use_doc_orientation_classify"]:
        names.extend(groups["doc_orientation"])
    if selections["use_doc_unwarping"]:
        names.extend(groups["doc_unwarping"])
    if selections["use_textline_orientation"]:
        names.extend(groups["textline_orientation"])
    names.extend(groups.get("layout", ()))
    if pipeline_id == "TABLE_RECOGNITION" or selections["use_table_recognition"]:
        names.extend(groups.get("tables", ()))
        if selections["use_table_orientation_classify"]:
            names.extend(groups.get("table_orientation", ()))
    catalog = model_catalog()
    layout_v4 = _layout_v4_asset(source) if pipeline_id != "OCR" else None
    models_snapshot: dict[str, Any] = {}
    for name in names:
        if layout_v4 is not None and name == layout_v4.local_name:
            models_snapshot[name] = _document_asset_listing(
                layout_v4, model_name=_PP_STRUCTURE_LAYOUT_MODEL_NAME
            )
        else:
            models_snapshot[name] = catalog[name]["sources"][source]
    snapshot = {
        "pipeline_id": pipeline_id,
        "selections": selections,
        "model_preset": preset,
        **device,
        "source": source,
        "models": models_snapshot,
    }
    if layout_v4 is not None:
        snapshot["layout_model"] = _layout_metadata(layout_v4)
    if device["device"] == "cpu" and pipeline_id == "OCR":
        snapshot["intra_op_num_threads"] = _CPU_OCR_INTRA_OP_THREADS
    return snapshot


@contextmanager
def request_snapshot(
    snapshot: dict | None, *, cancelled: Callable[[], bool] | None = None
):
    token = _SNAPSHOT.set(snapshot)
    cancellation = _CANCELLED.set(cancelled or _CANCELLED.get())
    try:
        yield
    finally:
        _SNAPSHOT.reset(token)
        _CANCELLED.reset(cancellation)


def current_snapshot(options: dict | None = None) -> dict:
    snapshot = _SNAPSHOT.get()
    if snapshot is not None:
        if options and snapshot.get("pipeline_id", "OCR") != options.get(
            "pipeline", "OCR"
        ):
            raise PaddleOnnxError("Paddle ONNX pipeline snapshot changed")
        return snapshot
    values = options or {}
    return freeze_request(values, pipeline_id=values.get("pipeline", "OCR"))


def constructor_kwargs(options: Any) -> dict:
    if not is_ort_environment():
        # #270：保留的 Paddle 管道不再有原生 PaddlePaddle 后端。非 ORT 环境
        # 必须明确准备对应 Paddle ONNX 环境，而不是退回原生构造。
        raise PaddleOnnxError(
            "Paddle pipelines require a Paddle ONNX environment "
            "(paddleocr-ort-directml); prepare it and switch to it"
        )
    values = {
        key: getattr(options, key, default)
        for key, default in (
            ("pipeline", "OCR"),
            ("use_table_recognition", True),
            ("use_table_orientation_classify", True),
            ("model_preset", "small"),
            ("device", "auto"),
            ("use_doc_orientation_classify", True),
            ("use_doc_unwarping", False),
            ("use_textline_orientation", False),
        )
    }
    values["pipeline"] = getattr(values["pipeline"], "value", values["pipeline"])
    snapshot = current_snapshot(values).copy()
    # The supervisor may request a cache-only warmup via the private worker snapshot.
    cache_only = snapshot.pop("_cache_only", False)
    return {
        "_onnx_request": json.dumps(snapshot, sort_keys=True),
        **{
            key: snapshot["selections"][key]
            for key in (
                "use_doc_orientation_classify",
                "use_doc_unwarping",
                "use_textline_orientation",
            )
        },
        "local_models_only": cache_only or getattr(options, "local_models_only", False),
    }


def _unwrap(pipeline):
    while hasattr(pipeline, "_pipeline"):
        pipeline = pipeline._pipeline
    return pipeline


def owned_runners(pipeline) -> list:
    runners = []
    seen = set()

    def visit(node):
        node = _unwrap(node)
        if id(node) in seen:
            return
        seen.add(id(node))
        if getattr(node, "runner", None) is not None:
            runners.append(node.runner)
            return
        for name, child in vars(node).items():
            if hasattr(child, "__dict__") and (
                name.endswith("_model") or name.endswith("_pipeline")
            ):
                visit(child)

    visit(pipeline.paddlex_pipeline)
    return runners


def _resolve_table_class_id(
    original: Any,
    explicit: int | None = None,
    *,
    fallback_labels: Any = None,
) -> int | None:
    """从布局后处理器的官方 label_list 动态解析 'table' 类索引，禁止硬编码 cls_id=8。"""
    if explicit is not None:
        return int(explicit)
    for labels in (getattr(original, "labels", None), fallback_labels):
        if isinstance(labels, (list, tuple)):
            for idx, name in enumerate(labels):
                if str(name).strip().lower() == "table":
                    return idx
    return None


def _is_table_box(box: dict[str, Any], table_cls_id: int | None) -> bool:
    """优先依据语义标签判断表格，避免 V4 中 footer(cls_id=8) 误判为 table(cls_id=21)。"""
    label = box.get("label")
    if isinstance(label, str) and label.strip():
        return label.strip().lower() == "table"
    return table_cls_id is not None and box.get("cls_id") == table_cls_id


def _clone_batch_outputs(batch_outputs: list[dict[str, Any]]) -> list[dict[str, Any]]:
    cloned: list[dict[str, Any]] = []
    for output in batch_outputs:
        boxes = output.get("boxes")
        if hasattr(boxes, "copy"):
            cloned.append({**output, "boxes": boxes.copy()})
        else:
            cloned.append(dict(output))
    return cloned


def _filter_output_by_mask(output: dict[str, Any], mask: Any) -> dict[str, Any]:
    """按布尔掩码同步切片 boxes 及 V4 伴随数组（quad/qi/masks/polygon_points）。"""
    filtered = {**output, "boxes": output["boxes"][mask]}
    for key in ("quad", "qi", "masks"):
        values = output.get(key)
        if values is not None:
            filtered[key] = values[mask]
    polygon_points = output.get("polygon_points")
    if polygon_points is not None:
        filtered["polygon_points"] = [
            pt for pt, keep in zip(polygon_points, mask, strict=True) if keep
        ]
    return filtered


def _suppress_image_aliases(boxes):
    """Repeat PaddleX same-class quad NMS only for newly unified image labels."""
    images = [
        i
        for i, b in enumerate(boxes)
        if b.get("label") == "image" and b.get("quad") is not None
    ]
    if len({boxes[i]["_v4_raw_label"] for i in images}) < 2:
        return boxes
    import numpy as np
    from paddlex.inference.models.layout_analysis.processors import (
        _quad_geometry,
        nms_quad,
    )

    scores = np.array([(0, boxes[i]["score"]) for i in images])
    quads = np.array([np.asarray(boxes[i]["quad"]).reshape(8) for i in images])
    keep = nms_quad(scores, _quad_geometry(quads))
    removed = set(images).difference(images[i] for i in keep)
    return [box for i, box in enumerate(boxes) if i not in removed]


class _MissingTableLayoutPostprocess:
    """Only recover model table candidates when the normal layout has none.

    同时在 PP-StructureV3 V4 路径中：
    - 通过官方 label_list 动态识别 'table' 类 ID（V4=21, plus-L=8），杜绝 footer=8 误判；
    - 同步切片 V4 伴随数组（quad/qi/masks/polygon_points），防止多数组长度失配；
    - 可选标记 V4 阅读顺序 rank 并按官方标签表归一化，原图 coordinate/quad 保持不变。
    """

    def __init__(
        self,
        original: Any,
        *,
        normalize_v4_labels: bool = False,
        track_v4_order: bool = False,
        table_cls_id: int | None = None,
        fallback_labels: Any = None,
    ):
        self.original = original
        self.normalize_v4_labels = normalize_v4_labels
        self.track_v4_order = track_v4_order
        self._fallback_labels = fallback_labels
        self.table_cls_id = _resolve_table_class_id(
            original, table_cls_id, fallback_labels=fallback_labels
        )

    @property
    def labels(self):
        return getattr(self.original, "labels", self._fallback_labels)

    def _decorate_boxes(
        self,
        boxes: list[dict[str, Any]],
        *,
        v4_order: bool,
        recovered_table: bool = False,
    ) -> list[dict[str, Any]]:
        decorated: list[dict[str, Any]] = []
        for rank, box in enumerate(boxes):
            item = dict(box)
            if self.track_v4_order:
                if recovered_table:
                    item["_v4_order_rank"] = None
                    item["_v4_order_source"] = "recovered_table"
                elif v4_order:
                    item["_v4_order_rank"] = rank
                    item["_v4_order_source"] = "pp_doclayout_v4"
                else:
                    item["_v4_order_rank"] = None
                    item["_v4_order_source"] = "fallback"
            if self.normalize_v4_labels:
                raw_label = item.get("label")
                item["_v4_raw_label"] = raw_label
                if raw_label is not None:
                    item["label"] = normalize_layout_label(raw_label)
            decorated.append(item)
        return decorated

    def __call__(self, batch_outputs, datas, **kwargs):
        table_cls_id = _resolve_table_class_id(
            self.original, self.table_cls_id, fallback_labels=self._fallback_labels
        )
        baseline = self.original(_clone_batch_outputs(batch_outputs), datas, **kwargs)
        missing = [
            not any(_is_table_box(box, table_cls_id) for box in boxes)
            for boxes in baseline
        ]
        tables: list[list[dict[str, Any]]] | None = None
        if any(missing) and table_cls_id is not None:
            import numpy as np

            table_outputs = []
            for output in batch_outputs:
                raw_boxes = output["boxes"]
                if getattr(raw_boxes, "ndim", 0) == 2 and len(raw_boxes) > 0:
                    mask = raw_boxes[:, 0] == table_cls_id
                    # V4 emits multiple labels for one box. Filtering to tables
                    # before NMS must not resurrect a losing class on prose.
                    proposals = output.get("qi")
                    if proposals is None:
                        proposals = output.get("quad")
                    if proposals is None:
                        proposals = raw_boxes[:, 2:6]
                    proposals = np.asarray(proposals).reshape(len(raw_boxes), -1)
                    non_tables = ~mask
                    for index in np.flatnonzero(mask):
                        same = np.all(proposals == proposals[index], axis=1)
                        stronger = raw_boxes[:, 1] > raw_boxes[index, 1]
                        if np.any(non_tables & same & stronger):
                            mask[index] = False
                else:
                    mask = np.zeros(len(raw_boxes), dtype=bool)
                table_outputs.append(_filter_output_by_mask(output, mask))
            tables = self.original(
                table_outputs,
                datas,
                **{
                    **kwargs,
                    "threshold": 0.1,
                    "layout_nms": True,
                    # Containment filtering is restricted to the recovery table
                    # candidates. Existing layout and all non-table blocks stay intact.
                    "layout_merge_bboxes_mode": "large",
                },
            )
        if not self.normalize_v4_labels and not self.track_v4_order:
            if tables is None:
                return baseline
            return [
                list(original) + list(table) if recover else original
                for original, table, recover in zip(
                    baseline, tables, missing, strict=True
                )
            ]

        result: list[list[dict[str, Any]]] = []
        for idx, (output, original, recover) in enumerate(
            zip(batch_outputs, baseline, missing, strict=True)
        ):
            # PaddleX also numbers plain detections after NMS. Only the raw
            # query indices or a decoded order column prove model ordering.
            shape = output["boxes"].shape
            has_v4_order = output.get("qi") is not None or (
                len(shape) == 2 and shape[1] in (7, 8)
            )
            merged = self._decorate_boxes(original, v4_order=has_v4_order)
            if recover and tables is not None:
                merged.extend(
                    self._decorate_boxes(
                        tables[idx], v4_order=False, recovered_table=True
                    )
                )
            # PaddleX clips its AABB to ori_img_size but leaves the original
            # quad offsets unbounded. Keep the shape for NMS and clip only
            # the final display coordinates, including recovered tables.
            size = datas[idx].get("ori_img_size")
            if size is not None:
                if self.normalize_v4_labels:
                    merged = _suppress_image_aliases(merged)
                for item in merged:
                    if item.get("quad") is not None:
                        item["_v4_image_size"] = tuple(map(int, size))
            result.append(merged)
        return result


def _install_lossless_doc_rotation(preprocessor, *, long_images_only: bool = False):
    """Keep the pinned PaddleX preprocessing flow, replacing only right-angle resampling."""
    import inspect
    from types import FunctionType, MethodType

    import numpy as np
    from paddlex.inference.pipelines.doc_preprocessor.pipeline import (
        _DocPreprocessorPipeline,
        rotate_image,
    )
    from paddlex.inference.utils.benchmark import benchmark

    node = _unwrap(preprocessor)
    method = node.predict
    original = inspect.unwrap(_DocPreprocessorPipeline.predict)
    if (
        not inspect.ismethod(method)
        or inspect.unwrap(method.__func__) is not original
        or original.__globals__.get("rotate_image") is not rotate_image
        or "rotate_image" not in original.__code__.co_names
    ):
        raise PaddleOnnxError("Unsupported PaddleX document rotation boundary")

    def rotate(image, angle):
        if angle in (0, 90, 180, 270) and (
            not long_images_only or _long_image_detection_limit(image) is not None
        ):
            return np.ascontiguousarray(np.rot90(image, int(angle) // 90))
        return rotate_image(image, angle)

    # The official method has no rotation injection point. A private globals
    # mapping keeps its reader, batching, validation and single UVDoc invocation
    # unchanged without mutating the module, class, or any other pipeline owner.
    scoped = FunctionType(
        original.__code__,
        {**original.__globals__, "rotate_image": rotate},
        original.__name__,
        original.__defaults__,
        original.__closure__,
    )
    scoped.__kwdefaults__ = original.__kwdefaults__
    scoped.__qualname__ = original.__qualname__
    scoped.__annotations__ = original.__annotations__
    node.predict = MethodType(benchmark.timeit(scoped), node)


def _plain_ocr(snapshot: dict) -> bool:
    return snapshot.get("pipeline_id") == "OCR" and not snapshot.get(
        "selections", {}
    ).get("use_doc_unwarping")


def _long_orientation_tiles(image):
    import numpy as np

    height, width = image.shape[:2]
    short, long = sorted((height, width))
    # The classifier sees a 224px center crop. Keep narrow strips intact
    # across the short axis, otherwise inspect both sides at a larger scale.
    side = short // 2 if short >= 2 * 224 else short
    vertical = height > width
    view = image if vertical else image.swapaxes(0, 1)
    for across in (0, short - side) if side < short else (0,):
        strip = view[:, across : across + side]
        # Score detail across each line. A plain margin or a horizontal
        # ruler alone should not outvote text between the page landmarks.
        sample = strip[:, :: max(1, side // 96)]
        edges = np.count_nonzero(sample[:, 1:] != sample[:, :-1], axis=(1, 2))
        sums = np.cumsum(np.insert(edges, 0, 0))
        scores = sums[side:] - sums[:-side]
        offset = 0
        for section in np.array_split(scores, 5):
            start = offset + int(section.argmax())
            offset += len(section)
            if not scores[start]:
                continue
            tile = strip[start : start + side]
            # Normalize dark UI screenshots only for this orientation vote.
            if tile[::8, ::8].mean() < 128:
                tile = 255 - tile
            yield tile if vertical else tile.swapaxes(0, 1)


class _DocumentOrientation:
    """Check orientation outside the classifier's single center crop."""

    def __init__(self, predictor, *, long_ocr: bool):
        # Keep the same session visible to owned_runners and close().
        self._pipeline = predictor
        self._long_ocr = long_ocr

    def __call__(self, images):
        predictions = list(self._pipeline(images))
        for image, prediction in zip(images, predictions, strict=True):
            initial = int(prediction["label_names"][0])
            angle = initial
            if self._long_ocr and _long_image_detection_limit(image) is not None:
                angle = self._long_angle(image, initial, float(prediction["scores"][0]))
            elif initial == 180 and self._upright(image):
                angle = 0
            # The document preprocessor consumes only the winning label.
            yield prediction if angle == initial else {"label_names": [str(angle)]}

    def _long_angle(self, image, initial: int, score: float) -> int:
        tiles = list(_long_orientation_tiles(image))
        if not tiles:
            return initial
        evidence = {initial: score}
        for region in self._pipeline(tiles):
            if cancelled():
                raise PaddleOnnxCancelled("Paddle ONNX task cancelled")
            confidence = float(region["scores"][0])
            # A local vote must outweigh the other three directions combined.
            if confidence > 0.5:
                angle = int(region["label_names"][0])
                evidence[angle] = evidence.get(angle, 0.0) + confidence
        return max(evidence, key=evidence.__getitem__)

    def _upright(self, image):
        import numpy as np

        height, width = image.shape[:2]
        if min(height, width) < 2:
            return False
        # Keep single-line strips intact across their short axis. On pages,
        # quadrants also provide a closer view of small text.
        if max(height, width) >= 2 * min(height, width):
            tiles = np.array_split(image, 2, axis=int(width > height))
        else:
            tiles = [
                tile
                for half in np.array_split(image, 2)
                for tile in np.array_split(half, 2, axis=1)
            ]
        evidence = 0.0
        for region in self._pipeline(tiles):
            angle = int(region["label_names"][0])
            if angle in (0, 180):
                score = float(region["scores"][0])
                evidence += score if angle == 0 else -score
        return evidence > 0


def _materialize_table_nodes(pipeline, snapshot):
    root = _unwrap(pipeline.paddlex_pipeline)
    preprocessor = getattr(root, "doc_preprocessor_pipeline", None)
    if preprocessor is not None:
        node = _unwrap(preprocessor)
        classifier = getattr(node, "doc_ori_classify_model", None)
        if classifier is not None:
            node.doc_ori_classify_model = _DocumentOrientation(
                classifier, long_ocr=_plain_ocr(snapshot)
            )
    if snapshot["pipeline_id"] == "OCR":
        if (
            preprocessor is not None
            and _plain_ocr(snapshot)
            and snapshot.get("selections", {}).get("use_doc_orientation_classify")
        ):
            _install_lossless_doc_rotation(preprocessor, long_images_only=True)
        return
    if preprocessor is not None:
        _install_lossless_doc_rotation(preprocessor)
    is_v4_structure = snapshot["pipeline_id"] == "PP-StructureV3"
    if snapshot["pipeline_id"] == "TABLE_RECOGNITION":
        # Unlike PPStructure, table_v2 does not forward layout kwargs from its
        # config. Set the official PP-DocLayoutV4 predictor options on this instance only.
        root.layout_det_model.threshold = _PP_DOCLAYOUT_V4_THRESHOLD
        root.layout_det_model.layout_nms = True
        root.layout_det_model.layout_unclip_ratio = [1.0, 1.0]
        root.layout_det_model.layout_merge_bboxes_mode = dict(
            _PP_DOCLAYOUT_V4_MERGE_BBOXES_MODE
        )
    layout_config = getattr(root.layout_det_model, "config", None)
    fallback_labels = (
        layout_config.get("label_list")
        if isinstance(layout_config, dict)
        else _PP_DOCLAYOUT_V4_LABELS
    )
    root.layout_det_model.post_op = _MissingTableLayoutPostprocess(
        root.layout_det_model.post_op,
        normalize_v4_labels=True,
        track_v4_order=True,
        fallback_labels=fallback_labels,
    )
    if is_v4_structure:
        install_reading_order(root)
        root = getattr(root, "table_recognition_pipeline", None)
        if root is None:
            return
        root = _unwrap(root)
    if snapshot["selections"]["use_table_orientation_classify"]:
        root.table_orientation_classify_model = root.create_model(
            root.table_orientation_classify_config
        )
    if root.general_ocr_pipeline is None:
        # This distinct OCR has box_thresh=.4; sharing the top .6 OCR changes table text.
        root.general_ocr_pipeline = root.create_pipeline(root.general_ocr_config_bak)


def _structure_config(snapshot, prepared):
    from paddlex.inference import load_pipeline_config

    config = load_pipeline_config(
        "table_recognition_v2"
        if snapshot["pipeline_id"] == "TABLE_RECOGNITION"
        else "PP-StructureV3"
    )
    selection = snapshot["selections"]
    expected = []

    def configure(node, *, top=False):
        for flag in _RETIRED:
            node[flag] = False
        modules = node.setdefault("SubModules", {})
        pipelines = node.setdefault("SubPipelines", {})
        modules.pop("ChartRecognition", None)
        pipelines.pop("SealRecognition", None)
        pipelines.pop("FormulaRecognition", None)
        if top:
            node["use_doc_preprocessor"] = (
                selection["use_doc_orientation_classify"]
                or selection["use_doc_unwarping"]
            )
            if not node["use_doc_preprocessor"]:
                pipelines.pop("DocPreprocessor", None)
        if node.get("pipeline_name") == "PP-StructureV3":
            node["use_table_recognition"] = selection["use_table_recognition"]
            if not selection["use_table_recognition"]:
                pipelines.pop("TableRecognition", None)
        if node.get("pipeline_name") == "doc_preprocessor":
            for flag, role in (
                ("use_doc_orientation_classify", "DocOrientationClassify"),
                ("use_doc_unwarping", "DocUnwarping"),
            ):
                node[flag] = selection[flag]
                if not selection[flag]:
                    modules.pop(role, None)
        if node.get("pipeline_name") == "OCR":
            node["use_textline_orientation"] = selection["use_textline_orientation"]
            if not selection["use_textline_orientation"]:
                modules.pop("TextLineOrientation", None)
            elif "TextLineOrientation" not in modules:
                modules["TextLineOrientation"] = {
                    "module_name": "textline_orientation",
                    "model_name": "PP-LCNet_x0_25_textline_ori",
                }
        if not selection["use_table_orientation_classify"]:
            modules.pop("TableOrientationClassify", None)
        for role, model in modules.items():
            asset_name: str | None = None
            if role in ("TextDetection", "TextRecognition"):
                model["model_name"] = (
                    f"PP-OCRv6_{snapshot['model_preset']}_{'det' if role == 'TextDetection' else 'rec'}"
                )
            elif role == "LayoutDetection":
                layout_asset = _layout_v4_asset(snapshot["source"])
                model["model_name"] = _PP_STRUCTURE_LAYOUT_MODEL_NAME
                model["threshold"] = _PP_DOCLAYOUT_V4_THRESHOLD
                model["layout_nms"] = True
                model["layout_unclip_ratio"] = [1.0, 1.0]
                model["layout_merge_bboxes_mode"] = dict(
                    _PP_DOCLAYOUT_V4_MERGE_BBOXES_MODE
                )
                asset_name = layout_asset.local_name
            elif role == "WirelessTableStructureRecognition":
                model["model_name"] = "SLANeXt_wireless"
            name = asset_name or model["model_name"]
            if name not in snapshot["models"]:
                raise PaddleOnnxError(f"Unprepared model in Paddle ONNX graph: {name}")
            model["model_dir"] = str(prepared / name)
            expected.append(name)
        for child in pipelines.values():
            configure(child)

    configure(config, top=True)
    return config, expected


def _onnx_engine_config(snapshot: dict) -> dict:
    import onnxruntime as ort

    provider = snapshot["provider"]
    if provider not in ort.get_available_providers():
        raise PaddleOnnxError(f"Requested provider unavailable: {provider}")
    provider_options = (
        {"device_id": str(snapshot["device_id"])} if snapshot["device"] != "cpu" else {}
    )
    engine_config = {"providers": [provider], "provider_options": [provider_options]}
    # Older frozen requests retain the ORT default and their original cache key.
    if "intra_op_num_threads" in snapshot:
        engine_config["intra_op_num_threads"] = snapshot["intra_op_num_threads"]
    if snapshot["device"] == "directml":
        engine_config.update(enable_mem_pattern=False, execution_mode="sequential")
    return engine_config


def _validate_onnx_session(session, provider: str) -> list[str]:
    actual = session.get_providers()
    if not actual or actual[0] != provider:
        raise PaddleOnnxError(f"Requested provider was not activated: {actual}")
    if provider == "DmlExecutionProvider":
        options = session.get_session_options()
        import onnxruntime as ort

        if (
            options.enable_mem_pattern
            or options.execution_mode != ort.ExecutionMode.ORT_SEQUENTIAL
        ):
            raise PaddleOnnxError(
                "DirectML session options require sequential execution without memory patterns"
            )
    session.disable_fallback()
    return actual


@contextmanager
def _capture_onnx_construction():
    from paddlex.inference.models.runners.onnxruntime_runner import ONNXRuntimeRunner

    # The locked upstream close() is empty, including partially built graphs.
    # Capture runner ownership before initialization, including failures.
    captured = []
    with _CONSTRUCTION_LOCK:
        original = ONNXRuntimeRunner.__init__
        owner_thread = threading.get_ident()

        def initialize(runner, *args, **kwargs):
            if threading.get_ident() == owner_thread:
                captured.append(runner)
            original(runner, *args, **kwargs)

        ONNXRuntimeRunner.__init__ = initialize
        try:
            yield
        except Exception as exc:
            for runner in captured:
                runner.session = None
            if isinstance(exc, PaddleOnnxError):
                raise
            raise PaddleOnnxError(str(exc)) from exc
        finally:
            ONNXRuntimeRunner.__init__ = original


def create_layout_predictor(model_dir: Path, snapshot: dict):
    """Create one prepared V4 predictor in the private native worker."""
    if not is_ort_environment() or snapshot["provider"] != PROVIDERS.get(
        snapshot["device"]
    ):
        raise PaddleOnnxError(
            "Paddle worker received an invalid layout provider snapshot"
        )
    asset = _layout_v4_asset(snapshot["source"])
    if snapshot["layout_model"] != _layout_metadata(asset) or not all(
        (model_dir / filename).is_file() for filename in asset.required_paths
    ):
        raise PaddleOnnxError("Paddle worker received an invalid prepared layout model")
    engine_config = _onnx_engine_config(snapshot)
    os.environ["PADDLE_PDX_DISABLE_MODEL_SOURCE_CHECK"] = "True"

    from paddlex.inference.models import create_predictor

    with _capture_onnx_construction():
        predictor = create_predictor(
            model_name=_PP_STRUCTURE_LAYOUT_MODEL_NAME,
            model_dir=model_dir,
            engine="onnxruntime",
            device="cpu",
            engine_config=engine_config,
            threshold=_PP_DOCLAYOUT_V4_THRESHOLD,
            layout_nms=True,
            layout_unclip_ratio=[1.0, 1.0],
            layout_merge_bboxes_mode=dict(_PP_DOCLAYOUT_V4_MERGE_BBOXES_MODE),
        )
        providers = _validate_onnx_session(
            predictor.runner.session, snapshot["provider"]
        )
        predictor.post_op = _MissingTableLayoutPostprocess(
            predictor.post_op,
            normalize_v4_labels=True,
            track_v4_order=True,
            fallback_labels=predictor.config.get("label_list", _PP_DOCLAYOUT_V4_LABELS),
        )
    logger.info(
        "Paddle document layout provider=%s active=%s", snapshot["provider"], providers
    )
    return predictor


def _long_image_detection_limit(image: object) -> int | None:
    """只给极长窄图增加文字检测像素，避免普通照片和扫描件扩大工作集。"""
    shape = getattr(image, "shape", ())
    if len(shape) < 2:
        return None
    short, long = sorted(shape[:2])
    if short < 32 or long <= 8000 or long < 16 * short:
        return None
    # 默认长边 4000 会把 1.2 万像素截图的 14px 字压至不足 5px。
    # 尽可能保留半幅分辨率，按 1024 向上分档减少常驻会话的尺寸变化。
    # 2.4 万以上的极窄图保留约 40%，避免极小字漏行。检测图按 32
    # 对齐后至多 9600×608 或 13056×416，不扩大普通图的像素预算。
    if long > 24_000 and long >= 32 * short:
        return min(13_056, long * 2 // 5 // 128 * 128)
    return min(9_600, (long + 2047) // 2048 * 1024)


def _opencv_crop_input(image):
    # PaddleX 逐框透视裁剪仍把整张原图交给 cv2.remap，其源边必须小于
    # SHRT_MAX。滚动截图允许 32768px，仅缩放推理副本，不截掉首尾。
    # 归一化和校对参考图均使用同一预处理结果。
    height, width = image.shape[:2]
    longest = max(height, width)
    if longest < 32_767:
        return image

    import numpy as np
    from PIL import Image

    scale = 32_766 / longest
    size = (max(1, round(width * scale)), max(1, round(height * scale)))
    return np.array(Image.fromarray(image).resize(size, Image.Resampling.BILINEAR))


def _predict_ocr_images(pipeline, images, options):
    batch = images if isinstance(images, list) else [images]
    limits = [_long_image_detection_limit(image) for image in batch]
    if not any(limits):
        yield from pipeline.predict(input=images, **options)
        return

    # PaddleOCR 3.8 的检测上限由一批图片共享。仅在当前会话的推理锁内
    # 适配 PaddleX 的检测缩放，保持一次原生多图调用、排序与方向处理。
    detector = _unwrap(pipeline.paddlex_pipeline).text_det_model
    transforms = detector.pre_tfs
    original_resize = transforms["Resize"]

    def resize(imgs, **params):
        resized, shapes = [], []
        for image in imgs:
            if cancelled():
                raise PaddleOnnxCancelled("Paddle ONNX task cancelled")
            limit = _long_image_detection_limit(image)
            values, sizes = original_resize(
                imgs=[image],
                **(params if limit is None else {**params, "max_side_limit": limit}),
            )
            resized.extend(values)
            shapes.extend(sizes)
        return resized, shapes

    prepared = [
        _opencv_crop_input(image) if limit else image
        for image, limit in zip(batch, limits, strict=True)
    ]
    transforms["Resize"] = resize
    try:
        outputs = list(
            pipeline.predict(
                input=prepared if isinstance(images, list) else prepared[0], **options
            )
        )
    finally:
        transforms["Resize"] = original_resize
    if len(outputs) != len(batch) or any(
        isinstance(result, dict) and "error" in result for result in outputs
    ):
        raise PaddleOnnxError("Expected one OCR result per input image")
    yield from outputs


class PaddleOnnxPipeline:
    def __init__(
        self, pipeline, snapshot: dict, expected_models: list[str] | None = None
    ):
        self.pipeline = pipeline
        self.snapshot = snapshot
        self._lock = threading.RLock()
        self.sessions = []
        runners = owned_runners(pipeline)
        if (
            expected_models is not None
            and Counter(Path(r.model_dir).name for r in runners)
            != Counter(expected_models)
        ) or (expected_models is None and len(runners) != len(snapshot["models"])):
            self.close()
            raise PaddleOnnxError("Paddle ONNX session/model count mismatch")
        for runner in runners:
            session = runner.session
            try:
                actual = _validate_onnx_session(session, snapshot["provider"])
            except PaddleOnnxError:
                self.close()
                raise
            self.sessions.append(
                {
                    "model": str(runner.model_dir),
                    "providers": actual,
                    "provider_options": session.get_provider_options(),
                }
            )
        logger.info(
            "Paddle ONNX request=%s available=%s sessions=%s",
            snapshot,
            __import__("onnxruntime").get_available_providers(),
            self.sessions,
        )

    def predict(self, *args, **kwargs):
        # DML disallows concurrent Run on a session; hold through generator consumption.
        with self._lock:
            if self.pipeline is None:
                raise PaddleOnnxError("Paddle ONNX session already released")
            try:
                for key, value in self.snapshot.get("selections", {}).items():
                    if (
                        key in kwargs
                        and kwargs[key] is not None
                        and kwargs[key] != value
                    ):
                        raise PaddleOnnxError(
                            "Paddle ONNX prediction selection snapshot changed"
                        )
                if any(kwargs.get(key) for key in _RETIRED):
                    raise PaddleOnnxError(
                        "Formula, seal and chart recognition are retired"
                    )
                if self.snapshot.get("pipeline_id") == "PP-StructureV3":
                    kwargs.update(dict.fromkeys(_RETIRED, False))
                    kwargs.setdefault("use_e2e_wireless_table_rec_model", False)
                    kwargs.setdefault("use_wireless_table_cells_trans_to_html", False)
                if _plain_ocr(self.snapshot) and not args and "input" in kwargs:
                    images = kwargs.pop("input")
                    yield from _predict_ocr_images(self.pipeline, images, kwargs)
                    return
                yield from self.pipeline.predict(*args, **kwargs)
            except Exception as exc:
                if (
                    isinstance(exc, MemoryError)
                    or type(exc).__module__.startswith("onnxruntime")
                    and type(exc).__name__ != "InvalidArgument"
                ):
                    self.close()
                    raise PaddleOnnxError(str(exc)) from exc
                raise

    def close(self):
        with self._lock:
            pipeline, self.pipeline = self.pipeline, None
            if pipeline is not None:
                # PaddleX 3.7.2 ONNXRuntimeRunner.close() is empty; drop our session owners.
                for runner in owned_runners(pipeline):
                    runner.session = None
                pipeline.close()


def create_pipeline(request: str, *, local_models_only: bool = False, **flags):
    snapshot = json.loads(request)
    if not is_ort_environment() or snapshot["provider"] != PROVIDERS.get(
        snapshot["device"]
    ):
        raise PaddleOnnxError(
            "Paddle worker received an invalid product device snapshot"
        )
    if "intra_op_num_threads" in snapshot and (
        snapshot["device"] != "cpu"
        or snapshot["pipeline_id"] != "OCR"
        or snapshot["intra_op_num_threads"] != _CPU_OCR_INTRA_OP_THREADS
    ):
        raise PaddleOnnxError("Invalid CPU OCR thread configuration in snapshot")
    selections = snapshot["selections"]
    for option in (
        "use_doc_orientation_classify",
        "use_doc_unwarping",
        "use_textline_orientation",
    ):
        if flags.get(option, selections[option]) != selections[option]:
            raise PaddleOnnxError("Paddle ONNX auxiliary selection snapshot changed")
        flags[option] = selections[option]
    if any(flags.get(key) for key in _RETIRED):
        raise PaddleOnnxError("Formula, seal and chart recognition are retired")
    catalog = model_catalog()
    source = snapshot["source"]
    layout_v4 = (
        _layout_v4_asset(source) if snapshot.get("pipeline_id") != "OCR" else None
    )
    if layout_v4 is not None:
        if (
            snapshot.get("layout_model") != _layout_metadata(layout_v4)
            or layout_v4.local_name not in snapshot["models"]
            or "PP-DocLayout_plus-L" in snapshot["models"]
        ):
            raise PaddleOnnxError("Paddle ONNX layout model snapshot changed")
    assets = []
    for name, listing in snapshot["models"].items():
        if layout_v4 is not None and name == layout_v4.local_name:
            if listing != _document_asset_listing(
                layout_v4, model_name=_PP_STRUCTURE_LAYOUT_MODEL_NAME
            ):
                raise PaddleOnnxError("Paddle ONNX model snapshot changed")
            assets.append(layout_v4)
            continue
        if name not in catalog or listing != catalog[name]["sources"][source]:
            raise PaddleOnnxError("Paddle ONNX model snapshot changed")
        assets.append(
            ModelAsset(
                "paddlex-onnx-3.7.2",
                source,
                catalog[name]["repo_id"],
                name,
                tuple(entry["path"] for entry in listing["files"]),
                listing["revision"],
                tuple(ModelFile(**entry) for entry in listing["files"]),
            )
        )
    private = (
        Path(os.environ["PADDLE_PDX_CACHE_HOME"])
        / "onnx"
        / snapshot["model_preset"]
        / source
    )
    try:
        prepared = prepare_models(assets, private, local_only=local_models_only)
        for asset in assets:
            report_model_progress("ready", asset.local_name)
    except LocalModelsNotPrepared:
        raise
    except Exception as exc:
        from vibeocr.runtime.environments.runtime_maintenance import safe_runtime_detail

        raise PaddleModelPreparationError(safe_runtime_detail(str(exc))) from exc
    engine_config = _onnx_engine_config(snapshot)
    os.environ["PADDLE_PDX_DISABLE_MODEL_SOURCE_CHECK"] = "True"
    import paddleocr

    expected = None
    if snapshot["pipeline_id"] == "OCR":
        model_arguments = {}
        prefixes = {
            "PP-LCNet_x1_0_doc_ori": "doc_orientation_classify",
            "UVDoc": "doc_unwarping",
            "PP-LCNet_x0_25_textline_ori": "textline_orientation",
        }
        for name in snapshot["models"]:
            prefix = (
                "text_detection"
                if name.endswith("_det")
                else "text_recognition"
                if name.endswith("_rec")
                else prefixes[name]
            )
            model_arguments[prefix + "_model_name"] = name
            model_arguments[prefix + "_model_dir"] = str(prepared.root / name)
        factory = paddleocr.PaddleOCR
        arguments = {**model_arguments, **flags}
    else:
        config, expected = _structure_config(snapshot, prepared.root)
        factory = (
            paddleocr.TableRecognitionPipelineV2
            if snapshot["pipeline_id"] == "TABLE_RECOGNITION"
            else paddleocr.PPStructureV3
        )
        arguments = {"paddlex_config": config}
    with _capture_onnx_construction():
        pipeline = factory(
            engine="onnxruntime",
            device="cpu",
            engine_config=engine_config,
            **arguments,
        )
        _materialize_table_nodes(pipeline, snapshot)
        return PaddleOnnxPipeline(pipeline, snapshot, expected)
