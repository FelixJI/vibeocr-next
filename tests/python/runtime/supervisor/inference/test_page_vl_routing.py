"""End-to-end routing boundaries with no model downloads or native processes."""

import base64
from unittest.mock import Mock

import pytest
from vibeocr.runtime.jobs.budgets import InputItem
from vibeocr.runtime.recognition import vl_server
from vibeocr.runtime.recognition.ocr_engine_router import OcrEngineRoutingAdapter
from vibeocr.runtime.recognition.paddle_onnx import (
    PaddleModelPreparationError,
    PaddleOnnxCancelled,
    request_snapshot,
)
from vibeocr.runtime.recognition.vl_adapter import DOCUMENT, freeze_document
from vibeocr.runtime.recognition.vl_region import PROMPTS
from vibeocr.runtime_contracts import PipelineSelection, SettingsSnapshot


def _document():
    return freeze_document(
        {"local_models_only": True},
        SettingsSnapshot(
            download_source_ids=("mineru-huggingface", "paddleocr-modelscope"),
            recognition_device="cpu",
            extra={"vl_task": "formula"},
        ),
    )


def test_vl_catalog_advertises_only_supported_request_options():
    from vibeocr.runtime.recognition.pipeline_contracts import (
        OCRPipeline,
        get_pipeline_option_specs,
        get_pipeline_supported_options,
    )

    for pipeline in (OCRPipeline.VL_REGION, OCRPipeline.VL_DOCUMENT):
        assert set(get_pipeline_supported_options(pipeline)) == set(
            get_pipeline_option_specs(pipeline)
        )


def test_document_preserves_desktop_selection_between_pdf_submissions(monkeypatch):
    monkeypatch.setenv("VIBEOCR_PRODUCT_RUNTIME", "1")
    monkeypatch.setenv("PADDLE_PDX_MODEL_SOURCE", "modelscope")
    settings = SettingsSnapshot(
        download_source_ids=("paddleocr-bos",), recognition_device="directml"
    )
    for source, expected in (
        ("default", "modelscope"),
        ("paddleocr-huggingface", "huggingface"),
    ):
        frozen = freeze_document(
            {"vl_source": source, "layout_device": "cpu"}, settings
        )
        assert frozen["layout"]["device"] == "cpu"
        assert frozen["source"] == frozen["layout"]["source"] == expected
    assert settings.download_source_ids == ("paddleocr-bos",)


def test_document_routes_blocks_and_reuses_one_service(monkeypatch, tmp_path):
    monkeypatch.setenv("VIBEOCR_PRODUCT_RUNTIME", "1")
    snapshot = _document()
    assert snapshot["layout"]["source"] == snapshot["source"] == "modelscope"
    assert snapshot["layout"]["device"] == "cpu"
    assert "task" not in snapshot
    assert set(snapshot["models"]) == {"PaddleOCR-VL-1.8-GGUF", "PP-DocLayoutV4_onnx"}
    server = Mock(running=False)
    server.start.side_effect = lambda *_: setattr(server, "running", True)
    server.stop.side_effect = lambda: setattr(server, "running", False)
    monkeypatch.setattr(vl_server, "VLServer", lambda: server)
    router = OcrEngineRoutingAdapter(fallback_factory=Mock(), resolver=Mock())
    router.resolver.registry.engines.return_value = ()
    selection = PipelineSelection(DOCUMENT)
    worker = Mock()
    monkeypatch.setattr(router.vl, "_worker", worker)
    worker.prepare_vl_layout.return_value = tmp_path
    worker.prepare_vl.return_value = tmp_path
    tasks = ["text", "table", "formula"]

    def plan(item, layout_dir, frozen):
        assert frozen["local_only"]
        assert layout_dir == tmp_path
        return {
            "regions": [
                {"task": task, "png": base64.b64encode(item.data).decode()}
                for task in tasks
            ]
            + [{"image": "untouched"}]
        }

    worker.plan_document.side_effect = plan
    worker.finish_document.side_effect = lambda result: result
    server.recognize.side_effect = lambda png, prompt, *_: png.decode() + prompt
    try:
        for key in ("first", "second"):
            item = InputItem(key, len(key), 10, data=key.encode())
            release = router.reserve(selection)
            try:
                with request_snapshot(snapshot):
                    (result,) = router.recognize_many([item], options=selection)
                assert result["regions"] == [
                    {"task": t, "answer": key + PROMPTS[t]} for t in tasks
                ] + [{"image": "untouched"}]
            finally:
                release()
            router.configure_settings(
                SettingsSnapshot(download_source_ids=("paddleocr-huggingface",))
            )
        worker.prepare_vl.assert_called_once_with(snapshot)
        worker.prepare_vl_layout.assert_called_once_with(snapshot)
        server.start.assert_called_once()
        with (
            request_snapshot({**snapshot, "models": {}}),
            pytest.raises(PaddleModelPreparationError),
        ):
            router.recognize_many([item], options=selection)
        cancelled = False

        def cancel_after_first(*_):
            nonlocal cancelled
            cancelled = True
            return "unfinished"

        server.recognize.side_effect = cancel_after_first
        release = router.reserve(selection)
        try:
            with (
                request_snapshot(snapshot, cancelled=lambda: cancelled),
                pytest.raises(PaddleOnnxCancelled),
            ):
                router.recognize_many([item], options=selection)
        finally:
            release()
        assert worker.finish_document.call_count == 2
        assert server.recognize.call_count == 7
        router.vl._owner.check_idle()
        assert not server.running
    finally:
        router.close()
