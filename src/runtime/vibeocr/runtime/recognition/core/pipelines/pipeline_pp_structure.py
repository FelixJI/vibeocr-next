# src/vibeocr/core/pipelines/pipeline_pp_structure.py
"""PP-StructureV3 管道选项与规格

定义 PP-StructureV3 管道的选项类和 PipelineSpec，
支持文档结构分析，包括表格、公式、印章、图表识别。
"""

from __future__ import annotations

import html
import io
import logging
from dataclasses import dataclass, replace
from typing import Any

from vibeocr.runtime.documents.tables.blocks import (
    canonicalize_table_block,
    table_model_from_block,
)
from vibeocr.runtime.documents.tables.contracts import TableProvenanceV1
from vibeocr.runtime.documents.tables.projections import (
    table_model_to_markdown,
    table_model_to_plain_text,
)
from vibeocr.runtime.documents.tables.reducer import rebuild_result_projections
from vibeocr.runtime.documents.utils.html_tables import extract_table_html
from vibeocr.runtime.recognition.core.pipelines.base_options import BasePipelineOptions
from vibeocr.runtime.recognition.core.pipelines.paddle_output import (
    build_ocr_result,
    consume_generator_safely,
)
from vibeocr.runtime.recognition.core.pipelines.registry import PipelineSpec

_logger = logging.getLogger(__name__)


@dataclass
class PPStructureV3Options(BasePipelineOptions):
    """PP-StructureV3 管道选项

    文档结构分析，支持正文、表格及普通图文区域识别。六个模块/预处理开关
    同时作为构造与 predict 参数：PaddleX 布局解析管线在构造期按这些
    开关初始化子模块（未初始化的模块在 predict 期开启会直接报错），
    因此它们参与构造签名，变更会重建管道。
    """

    pipeline: str = "PP-StructureV3"
    model_preset: str = "small"
    device: str = "auto"
    local_models_only: bool = False
    use_doc_orientation_classify: bool = True
    use_doc_unwarping: bool = False
    use_textline_orientation: bool = False
    use_table_recognition: bool = True
    use_formula_recognition: bool = False
    use_seal_recognition: bool = False
    use_chart_recognition: bool = False


def _pp_structure_constructor_kwargs(options: Any) -> dict[str, Any]:
    """把公开选项映射为 PPStructureV3 构造参数（模块初始化门槛）。

    行方向与模块开关同时约束构造和执行，选项变化必须重建。
    """
    from vibeocr.runtime.recognition.paddle_onnx import constructor_kwargs

    return {
        "use_textline_orientation": options.use_textline_orientation,
        "use_doc_orientation_classify": options.use_doc_orientation_classify,
        "use_doc_unwarping": options.use_doc_unwarping,
        "use_table_recognition": options.use_table_recognition,
        "use_formula_recognition": False,
        "use_seal_recognition": False,
        "use_chart_recognition": False,
        **constructor_kwargs(options),
    }


def _create_pp_structure_pipeline(device: str, **kwargs: Any) -> Any:
    """创建 PP-StructureV3 管道实例（仅 Paddle ONNX 环境）。

    #270：原生 PPStructureV3 构造已退役；缺 ``_onnx_request`` 时明确
    # 拒绝，不再回退原生后端。
    """
    kwargs.update(
        use_formula_recognition=False,
        use_seal_recognition=False,
        use_chart_recognition=False,
    )
    from vibeocr.runtime.recognition.paddle_onnx import PaddleOnnxError, create_pipeline

    if "_onnx_request" not in kwargs:
        raise PaddleOnnxError(
            "Paddle pipelines require a Paddle ONNX environment "
            "(paddleocr-ort-directml); prepare it and switch to it"
        )
    request = kwargs.pop("_onnx_request")
    kwargs.pop("enable_mkldnn", None)
    return create_pipeline(request, **kwargs)


def _recognize_pp_structure(
    service: Any,
    image: Any,
    options: PPStructureV3Options,
    asset_sink: Any | None = None,
) -> Any:
    """PP-StructureV3 文档结构分析

    构造与 predict 均消费同一组模块开关：构造期决定子模块初始化，predict 期按请求覆盖。
    块级图像（image/chart）经 asset_sink 写入 job 受控目录，
    content_list 携带 opaque 资产引用（不含本地路径）。
    """
    from vibeocr.runtime.recognition.layout_v4 import flatten_quad, polygon_bounds
    from vibeocr.runtime.recognition.models.ocr_result import TextBlock
    from vibeocr.runtime.recognition.paddle_onnx import normalize_layout_label
    from vibeocr.runtime.recognition.result_assets import (
        REASON_SOURCE_UNAVAILABLE,
        REASON_STORE_UNAVAILABLE,
        unavailable_asset,
    )

    pipeline = service.get_or_create_pipeline("PP-StructureV3", options=options)
    output = pipeline.predict(
        input=image,
        use_doc_orientation_classify=options.use_doc_orientation_classify,
        use_doc_unwarping=options.use_doc_unwarping,
        use_textline_orientation=options.use_textline_orientation,
        use_table_recognition=options.use_table_recognition,
        use_formula_recognition=False,
        use_seal_recognition=False,
        use_chart_recognition=False,
    )
    output_list = consume_generator_safely(output)
    _logger.info(
        "[Paddle consumed] predict PP-StructureV3 use_seal_recognition=%s use_chart_recognition=%s",
        options.use_seal_recognition,
        options.use_chart_recognition,
    )

    preproc_angle = 0
    preprocessed_png: bytes | None = None
    preproc_w = preproc_h = 0
    if output_list:
        res = output_list[0]
        dp_res = res.get("doc_preprocessor_res")
        if dp_res is not None:
            preproc_angle = dp_res.get("angle", 0)
            out_arr = dp_res.get("output_img")
            if out_arr is not None:
                from PIL import Image as _PILImage

                # output_img 已是 RGB，不可做 [::-1] 翻转（否则 R/B 对调）
                rgb = out_arr.copy()
                pil_img = _PILImage.fromarray(rgb)
                preproc_w, preproc_h = pil_img.size
                buf = io.BytesIO()
                pil_img.save(buf, format="PNG")
                preprocessed_png = buf.getvalue()

    text_blocks: list[TextBlock] = []
    text_with_scores: list[tuple[str, float]] = []
    content_list: list[dict[str, Any]] = []
    markdown_parts: list[str] = []
    images: dict[str, Any] = {}
    table_sequence = 0

    for res in output_list:
        # 提取内建 markdown 作为参考
        if hasattr(res, "markdown"):
            md_info = getattr(res, "markdown", None)
            if isinstance(md_info, dict):
                md_text = md_info.get("markdown_texts", "")
                if md_text:
                    markdown_parts.append(md_text)
                md_imgs = md_info.get("markdown_images", {})
                if md_imgs:
                    images.update(md_imgs)

        # 从 parsing_res_list 提取结构化结果
        parsing_res_list: list[Any] = []
        if hasattr(res, "__getitem__"):
            parsing_res_list = (
                res["parsing_res_list"]
                if "parsing_res_list" in (res.keys() if hasattr(res, "keys") else [])
                else []
            )
        if not parsing_res_list and hasattr(res, "parsing_res_list"):
            parsing_res_list = res.parsing_res_list

        for block in parsing_res_list:
            label = normalize_layout_label(getattr(block, "label", "text"))
            if label.lower() == "seal":
                continue
            bbox = getattr(block, "bbox", None)
            content = getattr(block, "content", "")
            order_index = getattr(block, "order_index", -1)
            block_image = getattr(block, "image", None)
            order_source = getattr(block, "order_source", None)
            v4_order_rank = getattr(block, "v4_order_rank", None)
            raw_quad = getattr(block, "v4_quad", None)
            if raw_quad is None:
                raw_quad = getattr(block, "quad", None)
            if raw_quad is None:
                raw_quad = getattr(block, "polygon_points", None)
            polygon_tuple = getattr(block, "v4_polygon", flatten_quad(raw_quad))

            if not content and label not in ("image", "chart", "formula"):
                continue

            cl_idx = len(content_list)
            bbox_tuple = (
                (float(bbox[0]), float(bbox[1]), float(bbox[2]), float(bbox[3]))
                if bbox is not None and len(bbox) >= 4
                else None
            )

            if getattr(block, "v4_quad", None) is not None:
                bbox_tuple = polygon_bounds(polygon_tuple)

            if label == "table":
                table_html = extract_table_html(content)
                table_id = f"pp-structure-v3-table-{table_sequence}"
                table_sequence += 1
                canonical_block = canonicalize_table_block(
                    {
                        "type": "table",
                        "table_body": table_html,
                        "bbox": bbox_tuple,
                    },
                    table_id=table_id,
                    pipeline="PP-StructureV3",
                )
                table_model = table_model_from_block(canonical_block)
                table_model = replace(
                    table_model,
                    provenance=TableProvenanceV1(
                        pipeline="PP-StructureV3",
                        provider_schema="paddlex-pp-structure-v3",
                    ),
                )
                canonical_block["table"] = table_model.to_payload()
                if order_source:
                    canonical_block["order_source"] = str(order_source)
                if v4_order_rank is not None:
                    canonical_block["v4_order_rank"] = int(v4_order_rank)
                table_plain_text = table_model_to_plain_text(table_model)
                table_md = table_model_to_markdown(table_model).text
                if table_md:
                    markdown_parts.append(table_md)
                text_blocks.append(
                    TextBlock(
                        text=table_plain_text,
                        score=None,
                        bbox=bbox_tuple,
                        polygon=polygon_tuple,
                        label=label,
                        order=order_index if order_index is not None else -1,
                        content_index=cl_idx,
                        content_id=table_id,
                    )
                )
                text_with_scores.append((table_plain_text, None))
                content_list.append(canonical_block)

            elif label == "formula":
                block_id = f"pp-structure-v3-block-{cl_idx}"
                formula_md = f"$${content}$$"
                markdown_parts.append(formula_md)
                text_blocks.append(
                    TextBlock(
                        text=content,
                        score=None,
                        bbox=bbox_tuple,
                        polygon=polygon_tuple,
                        label=label,
                        order=order_index if order_index is not None else -1,
                        content_index=cl_idx,
                        content_id=block_id,
                    )
                )
                text_with_scores.append((content, None))
                formula_entry: dict[str, Any] = {
                    "type": "formula",
                    "text": content,
                    "bbox": bbox_tuple,
                    "block_id": block_id,
                }
                if order_source:
                    formula_entry["order_source"] = str(order_source)
                if v4_order_rank is not None:
                    formula_entry["v4_order_rank"] = int(v4_order_rank)
                content_list.append(formula_entry)

            else:
                # text, doc_title, seal, chart, image, etc.
                block_id = f"pp-structure-v3-block-{cl_idx}"
                text_blocks.append(
                    TextBlock(
                        text=content,
                        score=None,
                        bbox=bbox_tuple,
                        polygon=polygon_tuple,
                        label=label,
                        order=order_index if order_index is not None else -1,
                        content_index=cl_idx,
                        content_id=block_id,
                    )
                )
                text_with_scores.append((content, None))
                content_entry: dict[str, Any] = {
                    "type": label,
                    "text": content,
                    "bbox": bbox_tuple,
                    "block_id": block_id,
                }
                if order_source:
                    content_entry["order_source"] = str(order_source)
                if v4_order_rank is not None:
                    content_entry["v4_order_rank"] = int(v4_order_rank)
                if label in ("image", "chart"):
                    provider_image = (
                        block_image.get("img")
                        if isinstance(block_image, dict)
                        else None
                    )
                    if asset_sink is not None and provider_image is not None:
                        content_entry["image"] = asset_sink.save(
                            provider_image,
                            name=(
                                block_image.get("path")
                                if isinstance(block_image, dict)
                                else None
                            ),
                        )
                    elif asset_sink is None:
                        content_entry["image"] = unavailable_asset(
                            REASON_STORE_UNAVAILABLE
                        )
                    else:
                        content_entry["image"] = unavailable_asset(
                            REASON_SOURCE_UNAVAILABLE
                        )
                content_list.append(content_entry)

            raw_label = getattr(block, "v4_raw_label", None)
            if raw_label and raw_label != label:
                content_list[-1]["v4_raw_label"] = raw_label

    raw_text = "\n".join(b.text for b in text_blocks if b.label not in ("table",))
    markdown_text = "\n\n".join(markdown_parts) if markdown_parts else raw_text

    html_parts = [
        (
            str(block.get("table_body") or "")
            if block.get("type") == "table"
            else f"<p>{html.escape(str(block.get('text') or ''))}</p>"
        )
        for block in content_list
    ]

    result = build_ocr_result(
        raw_text=raw_text,
        markdown_text=markdown_text,
        html_text="\n".join(part for part in html_parts if part),
        text_with_scores=text_with_scores,
        pipeline_type="PP-StructureV3",
        images=images if images and asset_sink is None else None,
        text_blocks=text_blocks,
        content_list=content_list,
    )
    rebuild_result_projections(result)
    result.preproc_angle = preproc_angle
    result.preprocessed_image = preprocessed_png
    result.preproc_img_w = preproc_w
    result.preproc_img_h = preproc_h
    return result


PP_STRUCTURE_V3_SPEC = PipelineSpec(
    name="PP-StructureV3",
    display_name="PP-StructureV3",
    description="文档结构分析，支持正文、表格及普通图文区域识别",
    options_class=PPStructureV3Options,
    create_pipeline=_create_pp_structure_pipeline,
    recognize=_recognize_pp_structure,
    constructor_kwargs=_pp_structure_constructor_kwargs,
)
