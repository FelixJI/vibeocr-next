"""VL leases, task snapshots and projections without downloading inference assets."""

from __future__ import annotations

import io
import threading
from unittest.mock import Mock

import pytest
from PIL import Image
from vibeocr.runtime.jobs.budgets import InputItem
from vibeocr.runtime.recognition import vl_server
from vibeocr.runtime.recognition.ocr_engine_router import OcrEngineRoutingAdapter
from vibeocr.runtime.recognition.paddle_onnx import (
    PaddleOnnxCancelled,
    PaddleOnnxError,
    UnsupportedPaddleSource,
    request_snapshot,
)
from vibeocr.runtime.recognition.vl_adapter import freeze_region
from vibeocr.runtime.recognition.vl_region import (
    MAX_PIXELS,
    PIPELINE,
    region_png,
    region_result,
)
from vibeocr.runtime.recognition.worker_idle import WorkerBusyError
from vibeocr.runtime_contracts import PipelineSelection, SettingsSnapshot


def test_region_snapshot_uses_paddle_source_and_independent_device(monkeypatch):
    monkeypatch.setenv("VIBEOCR_PRODUCT_RUNTIME", "1")
    monkeypatch.setattr(vl_server, "vulkan_available", lambda **kwargs: False)
    settings = SettingsSnapshot(
        download_source_ids=("mineru-modelscope", "paddleocr-huggingface"),
        recognition_device="directml",
        extra={"vl_task": "formula"},
    )
    frozen = freeze_region({}, settings)
    assert (frozen["source"], frozen["device"], frozen["task"]) == (
        "huggingface",
        "cpu",
        "formula",
    )
    assert set(frozen["models"]) == {"PaddleOCR-VL-1.8-GGUF"}
    with pytest.raises(PaddleOnnxError, match="Vulkan"):
        freeze_region({"vl_device": "vulkan"}, settings)
    with pytest.raises(UnsupportedPaddleSource):
        freeze_region({}, SettingsSnapshot(download_source_ids=("paddleocr-bos",)))


def test_vulkan_unavailable_provides_an_actionable_reason(monkeypatch):
    from vibeocr.runtime.jobs.module import _freeze_paddle_request
    from vibeocr.runtime.recognition.recognition_modes import RecognitionModeError

    monkeypatch.setenv("VIBEOCR_PRODUCT_RUNTIME", "1")
    monkeypatch.setattr(vl_server, "vulkan_available", lambda **kwargs: False)
    settings = SettingsSnapshot(
        download_source_ids=("paddleocr-modelscope",), extra={"vl_device": "vulkan"}
    )
    with pytest.raises(RecognitionModeError) as error:
        _freeze_paddle_request({}, settings, PIPELINE)
    assert error.value.code_name == "VALIDATION_ERROR"
    assert error.value.detail["reason"] == "vl_vulkan_unavailable"

    from vibeocr.runtime.recognition import recognition_modes as modes

    monkeypatch.setattr(modes, "_probe_result", None)
    registry = modes.RecognitionModeRegistry(
        availability_probe=lambda _: modes.ModeAvailability("ready")
    )
    region = next(
        m for m in registry.catalog_payload()["modes"] if m["pipeline_id"] == PIPELINE
    )
    assert "vl_device" in region["supported_options"]
    assert region["vl_vulkan_available"] is False
    assert (
        _freeze_paddle_request({"vl_device": "cpu"}, settings, PIPELINE)["device"]
        == "cpu"
    )


def test_vl_close_error_does_not_skip_other_workers(monkeypatch):
    engine, fallback, vl = Mock(), Mock(), Mock()
    router = OcrEngineRoutingAdapter(fallback_factory=lambda: fallback, resolver=Mock())
    router.resolver.registry.engines.return_value = (engine,)
    assert router.fallback is fallback
    monkeypatch.setattr(router, "_vl", vl)
    vl.close.side_effect = TimeoutError
    router.close()
    engine.close.assert_called_once()
    fallback.close.assert_called_once()


def test_vulkan_preload_waits_for_mineru_and_cancels_without_starting(
    monkeypatch, tmp_path
):
    from vibeocr.runtime.jobs.scheduler import DeviceScheduler
    from vibeocr.runtime.recognition.paddle_executor import PaddleExecutor
    from vibeocr.runtime_contracts import JobPriority

    monkeypatch.setenv("VIBEOCR_PRODUCT_RUNTIME", "1")
    monkeypatch.setattr(vl_server, "vulkan_available", lambda **kwargs: True)
    snapshot = freeze_region(
        {"vl_device": "vulkan"},
        SettingsSnapshot(download_source_ids=("paddleocr-modelscope",)),
    )
    scheduler = DeviceScheduler(devices=["gpu:0", "cpu"])
    router = OcrEngineRoutingAdapter(fallback_factory=Mock(), resolver=Mock())
    router.resolver.registry.engines.return_value = ()
    executor = PaddleExecutor(lambda: router, scheduler=scheduler)
    server = Mock(running=False)
    worker = Mock()
    monkeypatch.setattr(router.vl, "_server", server)
    monkeypatch.setattr(router.vl, "_worker", worker)
    mineru = scheduler.acquire(
        job_id="mineru", device="gpu:0", priority=JobPriority.INTERACTIVE
    )
    assert mineru is not None
    worker.prepare_vl.return_value = tmp_path
    try:
        with (
            request_snapshot(snapshot, cancelled=lambda: scheduler.queue_depth() == 1),
            pytest.raises(PaddleOnnxCancelled),
        ):
            executor.preload((PIPELINE,))
        server.start.assert_not_called()
        worker.prepare_vl.assert_called_once()
        assert scheduler.queue_depth() == 0
        assert scheduler.busy_devices == ["gpu:0"]
    finally:
        scheduler.release(mineru)

    def prepare(_snapshot):
        # A new MinerU request can enter during the download.
        assert not scheduler.busy_devices
        return tmp_path

    def start(*_args):
        assert scheduler.busy_devices == ["gpu:0"]
        server.running = True

    try:
        worker.prepare_vl.side_effect = prepare
        server.start.side_effect = start
        with request_snapshot(snapshot):
            executor.preload((PIPELINE,))
        server.start.assert_called_once()
        assert not scheduler.busy_devices
    finally:
        executor.close()


def test_vulkan_model_load_failure_does_not_fall_back(monkeypatch, tmp_path):
    from vibeocr.runtime.recognition.recognition_modes import RecognitionModeError
    from vibeocr.runtime.recognition.vl_adapter import VLAdapter, VulkanStartError

    monkeypatch.setenv("VIBEOCR_PRODUCT_RUNTIME", "1")
    monkeypatch.setattr(vl_server, "vulkan_available", lambda **kwargs: True)
    snapshot = freeze_region(
        {"vl_device": "vulkan"},
        SettingsSnapshot(download_source_ids=("paddleocr-modelscope",)),
    )
    adapter = VLAdapter()
    server = Mock(running=False)
    server.start.side_effect = RuntimeError("device removed after admission")
    monkeypatch.setattr(adapter, "_server", server)
    worker = Mock()
    worker.prepare_vl.return_value = tmp_path
    monkeypatch.setattr(adapter, "_worker", worker)
    try:
        with request_snapshot(snapshot), pytest.raises(RecognitionModeError) as prep:
            adapter.preload()
        assert prep.value.detail["reason"] == "vl_vulkan_start_failed"
        with request_snapshot(snapshot), pytest.raises(VulkanStartError):
            adapter.recognize_many([InputItem("one", 1, 1, data=b"x")])
        assert [call.args[1] for call in server.start.call_args_list] == [
            "vulkan",
            "vulkan",
        ]
    finally:
        adapter.close()


def test_vl_worker_reports_missing_projector_separately(tmp_path, monkeypatch):
    from vibeocr.runtime.environments import model_cache
    from vibeocr.runtime.environments.document_models import document_models
    from vibeocr.runtime.recognition.paddle_onnx import VLProjectorError
    from vibeocr.runtime.recognition.paddle_worker import _prepare_vl

    monkeypatch.setenv("PADDLE_PDX_CACHE_HOME", str(tmp_path))
    (asset,) = document_models("region", "modelscope")
    missing = model_cache.LocalModelsNotPrepared(
        "missing", file_path=asset.required_paths[1]
    )
    monkeypatch.setattr(model_cache, "prepare_models", Mock(side_effect=missing))
    with pytest.raises(VLProjectorError, match="projector"):
        _prepare_vl(
            {
                "local_only": True,
                "source": "modelscope",
                "models": {asset.local_name: asset.revision},
            }
        )


def test_region_pixels_and_unknown_location():
    buf = io.BytesIO()
    Image.new("RGBA", (1700, 1400)).save(buf, "PNG")
    png, size = region_png(buf.getvalue())
    with Image.open(io.BytesIO(png)) as decoded:
        assert decoded.width * decoded.height <= MAX_PIXELS
        assert decoded.getpixel((0, 0)) == (255, 255, 255)
    assert size == (1700, 1400)
    formula = region_result("formula", r"\[x^{2}\]", size)
    assert formula.markdown_text == "$$x^{2}$$"
    assert formula.text_blocks[0].bbox is None
    assert formula.text_blocks[0].score is None
    assert formula.text_with_scores == []


def test_region_table_uses_canonical_editable_cells():
    from vibeocr.runtime.documents.tables.blocks import table_model_from_block

    result = region_result(
        "table", "<table><tr><td>产品</td><td>数量</td></tr></table>", (640, 480)
    )
    (block,) = result.content_list
    assert table_model_from_block(block).table_id == result.text_blocks[0].content_id
    assert "产品\t数量" in result.raw_text and "| 产品 | 数量 |" in result.markdown_text


def test_region_cancel_preserves_queued_consumer_and_retires_last(
    monkeypatch, tmp_path
):
    monkeypatch.setenv("VIBEOCR_PRODUCT_RUNTIME", "1")
    fallback = Mock()
    router = OcrEngineRoutingAdapter(fallback_factory=fallback, resolver=Mock())
    router.resolver.registry.engines.return_value = ()
    selection = PipelineSelection(PIPELINE)
    server = Mock(running=False)
    server.start.side_effect = lambda *_: setattr(server, "running", True)
    server.stop.side_effect = lambda: setattr(server, "running", False)
    monkeypatch.setattr(vl_server, "VLServer", lambda: server)
    worker = Mock()
    worker.prepare_vl.return_value = tmp_path
    monkeypatch.setattr(router.vl, "_worker", worker)
    image = io.BytesIO()
    Image.new("RGB", (60, 90)).save(image, "PNG")
    item = InputItem("item", len(image.getvalue()), 5400, data=image.getvalue())
    snapshot = freeze_region(
        {}, SettingsSnapshot(download_source_ids=("paddleocr-modelscope",))
    )
    signal = threading.Event()

    def interrupted(_png, _prompt, _budget, cancelled):
        signal.set()
        assert cancelled()
        raise InterruptedError

    try:
        release = router.reserve(selection)
        queued = router.reserve(selection)
        with pytest.raises(WorkerBusyError):
            router.release_idle(PIPELINE)
        server.recognize.side_effect = interrupted
        with (
            request_snapshot(snapshot, cancelled=signal.is_set),
            pytest.raises(PaddleOnnxCancelled),
        ):
            router.recognize_many([item], options=selection)
        release()
        router.vl._owner.check_idle()
        assert server.running
        router.configure_settings(
            SettingsSnapshot(download_source_ids=("paddleocr-huggingface",))
        )
        server.recognize.side_effect = None
        server.recognize.return_value = "原始任务"
        with request_snapshot(snapshot):
            (result,) = router.recognize_many([item], options=selection)
        assert result["raw_text"] == "原始任务"
        assert result["text_blocks"][0]["score"] is None
        queued()
        server.start.assert_called_once()
        worker.prepare_vl.assert_called_once_with(snapshot)
        release = router.reserve(selection)
        signal.clear()
        server.recognize.side_effect = interrupted
        with (
            request_snapshot(snapshot, cancelled=signal.is_set),
            pytest.raises(PaddleOnnxCancelled),
        ):
            router.recognize_many([item], options=selection)
        release()
        router.vl._owner.check_idle()
        assert not server.running
        fallback.assert_not_called()
    finally:
        router.close()
