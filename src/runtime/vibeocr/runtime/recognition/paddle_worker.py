"""Private stdio worker isolating Paddle ORT pipelines and their cv2."""

from __future__ import annotations

import base64
import json
import logging
import os
import sys
from dataclasses import asdict


def _prepare_vl(snapshot: dict) -> str:
    from pathlib import Path

    from vibeocr.runtime.environments.document_models import document_models
    from vibeocr.runtime.environments.model_cache import (
        ModelCacheError,
        prepare_models,
        report_model_progress,
    )
    from vibeocr.runtime.recognition.paddle_onnx import VLModelError, VLProjectorError

    source = snapshot["source"]
    assets = document_models("region", source)
    (asset,) = assets
    if snapshot["models"].get(asset.local_name) != asset.revision:
        raise VLModelError("VL model revision changed")
    try:
        prepared = prepare_models(
            assets,
            Path(os.environ["PADDLE_PDX_CACHE_HOME"]) / "vl" / source,
            local_only=snapshot["local_only"],
        )
    except ModelCacheError as exc:
        if exc.file_path == asset.required_paths[1]:
            raise VLProjectorError("VL projector missing or invalid") from exc
        raise VLModelError("VL model preparation failed") from exc
    except Exception as exc:
        raise VLModelError("VL model preparation failed") from exc
    report_model_progress("ready", asset.local_name)
    return str(prepared.root / asset.local_name)


def _prepare_vl_layout(snapshot: dict) -> str:
    from pathlib import Path

    from vibeocr.runtime.environments.document_models import document_models
    from vibeocr.runtime.environments.model_cache import (
        prepare_models,
        report_model_progress,
    )
    from vibeocr.runtime.recognition.paddle_onnx import PaddleModelPreparationError

    source = snapshot["source"]
    (asset,) = document_models("layout", source)
    if snapshot["models"].get(asset.local_name) != asset.revision:
        raise PaddleModelPreparationError("VL layout revision changed")
    try:
        view = prepare_models(
            (asset,),
            Path(os.environ["PADDLE_PDX_CACHE_HOME"]) / "vl-layout" / source,
            local_only=snapshot["local_only"],
        )
    except Exception as exc:
        raise PaddleModelPreparationError("VL layout preparation failed") from exc
    report_model_progress("ready", asset.local_name)
    return str(view.root / asset.local_name)


def main() -> None:
    # Native libraries also print to fd 1. Reserve a duplicate for framed JSON
    # before redirecting stdout to stderr, so model logs cannot corrupt replies.
    replies = os.fdopen(os.dup(sys.stdout.fileno()), "w", encoding="utf-8", buffering=1)
    os.dup2(sys.stderr.fileno(), sys.stdout.fileno())
    logging.basicConfig(
        level=logging.INFO,
        format="%(asctime)s [%(levelname)s] %(name)s: %(message)s",
        stream=sys.stderr,
    )
    from vibeocr.runtime.environments.model_cache import model_progress
    from vibeocr.runtime.jobs.budgets import InputItem
    from vibeocr.runtime.recognition.ocr_service import OCRService
    from vibeocr.runtime.recognition.paddle_adapter import PaddlePipelineAdapter
    from vibeocr.runtime.recognition.paddle_onnx import request_snapshot
    from vibeocr.runtime_contracts import (
        SettingsSnapshot,
        parse_pipeline_selection,
        parse_pipeline_spec,
    )

    def progress(stage: str, name: str) -> None:
        replies.write(json.dumps({"model_progress": stage, "model": name}) + "\n")
        replies.flush()
        if stage == "committing" and sys.stdin.readline().strip() != "commit":
            raise InterruptedError("model publication not authorized")

    adapter = PaddlePipelineAdapter(service=OCRService())
    try:
        for line in sys.stdin:
            try:
                request = json.loads(line)
                operation = request["operation"]
                if operation == "recognize":
                    items = [
                        InputItem(
                            **{
                                **item,
                                "data": base64.b64decode(item["data"], validate=True),
                            }
                        )
                        for item in request["items"]
                    ]
                    options = parse_pipeline_selection(request["options"])

                    with (
                        request_snapshot(request.get("snapshot")),
                        model_progress(progress),
                    ):
                        result = adapter.recognize_many(items, options=options)
                elif operation == "prepare_vl_layout":
                    with model_progress(progress):
                        result = _prepare_vl_layout(request["snapshot"])
                elif operation == "plan_document":
                    from pathlib import Path

                    from vibeocr.runtime.recognition.vl_document import plan_document

                    result = plan_document(
                        base64.b64decode(request["data"], validate=True),
                        Path(request["layout_dir"]),
                        request["snapshot"],
                        request["asset_dir"],
                    )
                elif operation == "finish_document":
                    from vibeocr.runtime.recognition.vl_document import finish_document

                    result = finish_document(request["plan"])
                elif operation == "prepare_vl":
                    with model_progress(progress):
                        result = _prepare_vl(request["snapshot"])
                elif operation == "vl_table_html":
                    from paddlex.inference.pipelines.paddleocr_vl.utils import (
                        convert_otsl_to_html,
                    )

                    result = convert_otsl_to_html(request["otsl"])
                elif operation == "capabilities":
                    result = asdict(
                        adapter.capabilities(
                            parse_pipeline_selection(request["options"])
                        )
                    )
                elif operation == "settings":
                    raw = request["settings"]
                    residency = raw["residency"]
                    adapter.configure_settings(
                        SettingsSnapshot(
                            schema_version=raw["schema_version"],
                            default_ttl_seconds=residency["default_ttl_seconds"],
                            paddle_idle_seconds=raw.get("paddle_idle_seconds", 600),
                            mineru_idle_seconds=raw.get("mineru_idle_seconds", 600),
                            pipelines=tuple(
                                parse_pipeline_spec(p) for p in residency["pipelines"]
                            ),
                            extra=raw.get("extra", {}),
                            download_source_ids=tuple(
                                raw.get("download_source_ids", [])
                            ),
                        )
                    )
                    result = adapter.residency_status().to_payload()
                elif operation == "preload":
                    result = adapter.residency_status().to_payload()
                    for pipeline in request["pipelines"]:
                        with (
                            request_snapshot(
                                request.get("snapshots", {}).get(pipeline)
                            ),
                            model_progress(progress),
                        ):
                            result = adapter.preload((pipeline,)).to_payload()
                elif operation == "release":
                    result = adapter.release_idle(request.get("pipeline")).to_payload()
                elif operation == "status":
                    result = adapter.residency_status().to_payload()
                else:
                    raise ValueError("Unknown Paddle worker operation")
                response = {"result": result}
            except Exception as exc:
                response = {"error": str(exc), "error_type": type(exc).__name__}
            replies.write(json.dumps(response, ensure_ascii=True) + "\n")
            replies.flush()
    finally:
        adapter.close()
        replies.close()


if __name__ == "__main__":
    main()
