"""ORT ownership and admission snapshots; native outputs are checked by smoke."""

from __future__ import annotations

import json
import threading
import time
from types import SimpleNamespace

import pytest
from vibeocr.runtime.recognition import paddle_onnx as onnx
from vibeocr.runtime.recognition.layout_v4 import install_reading_order, visible_polygon


@pytest.fixture(autouse=True)
def runner_constructor_seam(monkeypatch):
    import sys

    # This suite supplies fake sessions. Do not launch the product-only
    # ONNX probe from the lightweight development interpreter.
    from vibeocr.runtime.recognition import directml_devices

    monkeypatch.setattr(
        directml_devices, "hardware_adapters", lambda: [{"device_id": 0}]
    )

    class Runner:
        def __init__(self):
            pass

    monkeypatch.setitem(
        sys.modules,
        "paddlex.inference.models.runners.onnxruntime_runner",
        SimpleNamespace(ONNXRuntimeRunner=Runner),
    )


def _device_options(device_option):
    """None 表示省略 device 键（与显式 auto 等价）；否则为显式值。"""
    return {} if device_option is None else {"device": device_option}


@pytest.mark.parametrize(
    "shape, regions, expected",
    [
        ((52, 550), [(0, 0.729), (180, 0.543)], 0),
        ((1080, 960), [(0, 0.9)] * 4, 0),
        ((1080, 960), [(180, 0.9)] * 4, 180),
        ((550, 52), [(90, 0.8), (180, 0.9)], 180),
    ],
)
def test_document_half_turn_checks_other_regions(shape, regions, expected):
    import numpy as np

    def result(angle, score):
        return {"label_names": [str(angle)], "scores": [score]}

    images = [np.zeros((*shape, 3), dtype=np.uint8)] * 3
    calls = []

    def classify(batch):
        calls.append(len(batch))
        if batch is images:
            return iter([result(angle, 0.62) for angle in (0, 180, 90)])
        assert all(tile.size and tile.size < images[0].size for tile in batch)
        return iter(result(*item) for item in regions)

    node = SimpleNamespace(doc_ori_classify_model=classify)
    pipeline = SimpleNamespace(
        paddlex_pipeline=SimpleNamespace(doc_preprocessor_pipeline=node)
    )
    onnx._materialize_table_nodes(pipeline, {"pipeline_id": "OCR"})
    predictions = list(node.doc_ori_classify_model(images))
    assert [int(p["label_names"][0]) for p in predictions] == [0, expected, 90]
    assert calls == [3, len(regions)]


@pytest.mark.parametrize(
    "shape, initial, expected",
    [
        ((14_584, 720), 180, 0),
        ((660, 12_064), 270, 180),
        ((48, 9450), 90, 0),
    ],
)
def test_long_ocr_corroborates_direction_with_local_print(shape, initial, expected):
    import numpy as np

    image = np.zeros((*shape, 3), dtype=np.uint8)
    # Small print only near the far end. Blank regions must not outvote it.
    image[-25:-10, -18:-12] = 255
    images = [image]
    calls = []

    def classify(batch):
        calls.append(len(batch))
        if batch is images:
            return iter([{"label_names": [str(initial)], "scores": [0.69]}])
        assert all(
            tile.any() and min(tile.shape[:2]) >= min(224, *shape) for tile in batch
        )
        return iter({"label_names": [str(expected)], "scores": [0.92]} for _ in batch)

    node = SimpleNamespace(doc_ori_classify_model=classify)
    pipeline = SimpleNamespace(
        paddlex_pipeline=SimpleNamespace(doc_preprocessor_pipeline=node)
    )
    onnx._materialize_table_nodes(pipeline, {"pipeline_id": "OCR"})
    result = list(node.doc_ori_classify_model(images))
    assert int(result[0]["label_names"][0]) == expected
    assert calls == [1, 1]


def test_long_direction_finds_sparse_text_between_rulers_on_a_dark_background():
    import numpy as np

    image = np.zeros((9_400, 328, 3), dtype=np.uint8)
    image[::24] = 35
    image[1050:1210:3, 10:246:4] = 210
    original = image.copy()
    tiles = list(onnx._long_orientation_tiles(image))
    assert tiles and all(tile.mean() > 128 and tile.min() < 64 for tile in tiles)
    np.testing.assert_array_equal(image, original)


def test_admission_snapshot_keeps_source_models_environment_and_device(monkeypatch):
    from vibeocr.runtime.recognition import directml_devices

    monkeypatch.setenv("VIBEOCR_PRODUCT_RUNTIME", "1")
    monkeypatch.setenv("VIBEOCR_RECOGNITION_DEVICE", "auto")
    # auto 解析依赖真实硬件可用性：夹具钉住适配器存在，保证确定性 DML。
    monkeypatch.setattr(
        directml_devices, "hardware_adapters", lambda: [{"device_id": 0}]
    )
    snapshot = onnx.freeze_request(
        {"model_preset": "tiny", "use_doc_orientation_classify": False},
        ("paddleocr-modelscope",),
    )
    monkeypatch.setenv("PADDLE_PDX_MODEL_SOURCE", "huggingface")
    monkeypatch.setenv("VIBEOCR_RECOGNITION_DEVICE", "cpu")
    with onnx.request_snapshot(snapshot):
        current = onnx.current_snapshot({"model_preset": "medium"})
        assert current["model_preset"] == "tiny"
        assert current["source"] == "modelscope"
        assert current["device"] == "directml"
        assert set(current["models"]) == {"PP-OCRv6_tiny_det", "PP-OCRv6_tiny_rec"}
        assert current["provider"] == "DmlExecutionProvider"
        assert current["auto_device_fallback"] is False
    assert onnx.current_snapshot()["device"] == "cpu"


def test_directml_activation_distinguishes_cpu_substitution_from_probe_failure(
    monkeypatch,
):
    import subprocess
    from unittest.mock import Mock

    from vibeocr.runtime.recognition import device_probe

    run = Mock(
        side_effect=[
            subprocess.CompletedProcess([], device_probe._CPU_ONLY),
            subprocess.CompletedProcess([], 0),
            subprocess.CompletedProcess([], 1, stderr="probe failed"),
        ]
    )
    monkeypatch.setattr(subprocess, "run", run)
    device_probe.directml_activated.cache_clear()
    try:
        assert not device_probe.directml_activated(0, b"virtual")
        assert not device_probe.directml_activated(0, b"virtual")
        assert device_probe.directml_activated(0, b"replacement")
        with pytest.raises(ValueError, match="probe failed"):
            device_probe.directml_activated(1, b"broken")
    finally:
        device_probe.directml_activated.cache_clear()


def test_display_only_adapter_is_not_a_directml_device(monkeypatch):
    import ctypes
    from unittest.mock import Mock

    from vibeocr.runtime.recognition import directml_devices

    d3d = Mock()
    d3d.D3D12CreateDevice.side_effect = [ctypes.c_int32(0x887A0004).value, 1, -1]
    monkeypatch.setattr(ctypes, "WinDLL", lambda _name: d3d, raising=False)
    adapter = ctypes.c_void_p(1)
    assert not directml_devices._supports_d3d12(adapter)
    assert directml_devices._supports_d3d12(adapter)
    with pytest.raises(RuntimeError, match="D3D12 adapter probe failed"):
        directml_devices._supports_d3d12(adapter)


@pytest.mark.parametrize("device_option", [None, "auto"])
def test_auto_resolves_to_cpu_without_dml_hardware_and_is_observable(
    monkeypatch, device_option
):
    """F2 回归：省略与显式 auto 等价——无 DirectML 硬件时回退 CPU 且在
    快照可观察（auto_device_fallback），不得静默；已有 CPU provider 被选用。"""
    from vibeocr.runtime.recognition import directml_devices

    monkeypatch.setenv("VIBEOCR_PRODUCT_RUNTIME", "1")
    monkeypatch.setattr(directml_devices, "hardware_adapters", lambda: [])
    snapshot = onnx.freeze_request(_device_options(device_option))
    assert snapshot["device"] == "cpu"
    assert snapshot["provider"] == "CPUExecutionProvider"
    assert snapshot["auto_device_fallback"] is True
    assert snapshot["intra_op_num_threads"] == 4


@pytest.mark.parametrize("device_option", [None, "auto"])
def test_auto_prefers_dml_when_hardware_present(monkeypatch, device_option):
    from vibeocr.runtime.recognition import directml_devices

    monkeypatch.setenv("VIBEOCR_PRODUCT_RUNTIME", "1")
    monkeypatch.setattr(
        directml_devices, "hardware_adapters", lambda: [{"device_id": 2}]
    )
    snapshot = onnx.freeze_request(_device_options(device_option))
    assert snapshot["device"] == "directml"
    assert snapshot["provider"] == "DmlExecutionProvider"
    assert snapshot["auto_device_fallback"] is False


@pytest.mark.parametrize("device_option", [None, "auto"])
def test_auto_cpu_default_stays_cpu_without_hardware_probe(monkeypatch, device_option):
    """生效默认已是 CPU（设备切换快照）时省略/auto 直接跟随，不探测硬件。"""
    from vibeocr.runtime.recognition import directml_devices

    monkeypatch.setenv("VIBEOCR_PRODUCT_RUNTIME", "1")
    monkeypatch.setenv("VIBEOCR_RECOGNITION_DEVICE", "cpu")
    probed: list[int] = []
    monkeypatch.setattr(
        directml_devices,
        "hardware_adapters",
        lambda: probed.append(1) or [{"device_id": 0}],
    )
    snapshot = onnx.freeze_request(_device_options(device_option))
    assert snapshot["device"] == "cpu"
    assert snapshot["auto_device_fallback"] is False
    assert snapshot["intra_op_num_threads"] == 4
    assert probed == []


@pytest.mark.parametrize("device_option", [None, "auto"])
def test_auto_does_not_swallow_hardware_probe_errors(monkeypatch, device_option):
    """F2：闭包/系统级探测失败不得伪装“无硬件”的静默 CPU 回退。"""
    from vibeocr.runtime.recognition import directml_devices

    monkeypatch.setenv("VIBEOCR_PRODUCT_RUNTIME", "1")

    def _boom():
        raise RuntimeError("DXGI factory unavailable")

    monkeypatch.setattr(directml_devices, "hardware_adapters", _boom)
    with pytest.raises(RuntimeError, match="DXGI factory unavailable"):
        onnx.freeze_request(_device_options(device_option))


def test_directml_uses_dxgi_hardware_ordinal_without_cuda(monkeypatch):
    from vibeocr.runtime.recognition import directml_devices

    monkeypatch.setenv("VIBEOCR_PRODUCT_RUNTIME", "1")
    monkeypatch.setattr(
        directml_devices,
        "hardware_adapters",
        lambda: [{"device_id": 2, "name": "hardware"}],
    )
    snapshot = onnx.freeze_request({})
    assert snapshot["device_id"] == 2
    assert snapshot["provider"] == "DmlExecutionProvider"
    assert snapshot["adapter"]["name"] == "hardware"


@pytest.mark.parametrize(
    "options,sources",
    [({"device": "cuda"}, ()), ({"model_preset": "v5"}, ()), ({}, ("paddleocr-bos",))],
)
def test_wrong_closure_or_source_fails_before_model_preparation(
    monkeypatch, options, sources
):
    monkeypatch.setenv("VIBEOCR_PRODUCT_RUNTIME", "1")
    with pytest.raises(onnx.PaddleOnnxError):
        onnx.freeze_request(options, sources)


def test_constructor_signature_changes_with_real_model_and_auxiliary_selection(
    monkeypatch,
):
    monkeypatch.setenv("VIBEOCR_PRODUCT_RUNTIME", "1")
    tiny = onnx.constructor_kwargs(
        SimpleNamespace(model_preset="tiny", use_doc_orientation_classify=False)
    )
    medium = onnx.constructor_kwargs(
        SimpleNamespace(model_preset="medium", use_doc_orientation_classify=True)
    )
    assert tiny != medium
    assert len(json.loads(tiny["_onnx_request"])["models"]) == 2
    assert len(json.loads(medium["_onnx_request"])["models"]) == 3


class Session:
    def __init__(self, provider="DmlExecutionProvider"):
        self.provider = provider
        self.fallback_disabled = False

    def get_providers(self):
        return [self.provider, "CPUExecutionProvider"]

    def get_provider_options(self):
        return {self.provider: {"device_id": "2"}}

    def get_session_options(self):
        return SimpleNamespace(enable_mem_pattern=False, execution_mode="sequential")

    def disable_fallback(self):
        self.fallback_disabled = True


def make_pipeline(provider="DmlExecutionProvider", count=5):
    runners = [
        SimpleNamespace(session=Session(provider), model_dir=f"model-{i}")
        for i in range(count)
    ]
    node = SimpleNamespace(
        text_det_model=SimpleNamespace(runner=runners[0]),
        text_rec_model=SimpleNamespace(runner=runners[1]),
    )
    if count == 5:
        node.textline_orientation_model = SimpleNamespace(runner=runners[2])
        node.doc_preprocessor_pipeline = SimpleNamespace(
            doc_ori_classify_model=SimpleNamespace(runner=runners[3]),
            doc_unwarping_model=SimpleNamespace(runner=runners[4]),
        )
    native = SimpleNamespace(
        paddlex_pipeline=SimpleNamespace(_pipeline=node), close=lambda: None
    )
    return native, runners


def test_all_auxiliary_sessions_disable_fallback_and_release(monkeypatch):
    monkeypatch.setitem(
        __import__("sys").modules,
        "onnxruntime",
        SimpleNamespace(
            get_available_providers=lambda: ["DmlExecutionProvider"],
            ExecutionMode=SimpleNamespace(ORT_SEQUENTIAL="sequential"),
        ),
    )
    native, runners = make_pipeline()
    pipeline = onnx.PaddleOnnxPipeline(
        native, {"provider": "DmlExecutionProvider", "models": dict.fromkeys(range(5))}
    )
    assert len(pipeline.sessions) == 5
    assert all(runner.session.fallback_disabled for runner in runners)
    pipeline.close()
    pipeline.close()
    assert all(runner.session is None for runner in runners)


def test_entirely_cpu_session_cannot_masquerade_as_gpu():
    native, runners = make_pipeline("CPUExecutionProvider")
    with pytest.raises(onnx.PaddleOnnxError, match="not activated"):
        onnx.PaddleOnnxPipeline(
            native,
            {"provider": "DmlExecutionProvider", "models": dict.fromkeys(range(5))},
        )
    assert all(runner.session is None for runner in runners)


@pytest.fixture
def text_pipeline(monkeypatch):
    monkeypatch.setitem(
        __import__("sys").modules,
        "onnxruntime",
        SimpleNamespace(
            get_available_providers=lambda: ["DmlExecutionProvider"],
            ExecutionMode=SimpleNamespace(ORT_SEQUENTIAL="sequential"),
        ),
    )
    native, _ = make_pipeline(count=2)
    calls = []
    sizes = []

    def resize(*, imgs, max_side_limit, limit_type):
        assert limit_type == "min"
        sizes.extend((image.shape[:2], max_side_limit) for image in imgs)
        return list(imgs), [image.shape for image in imgs]

    transforms = {"Resize": resize}
    native.paddlex_pipeline._pipeline.text_det_model.pre_tfs = transforms

    def predict(*, input, **options):
        batch = input if isinstance(input, list) else [input]
        calls.append((batch, options))
        resized, shapes = transforms["Resize"](
            imgs=batch, max_side_limit=4000, limit_type="min"
        )
        assert [image.shape for image in resized] == shapes
        return [image.shape[:2] for image in batch]

    native.predict = predict
    native.paddlex_pipeline.predict = predict
    wrapper = onnx.PaddleOnnxPipeline(
        native,
        {
            "pipeline_id": "OCR",
            "models": {"det": {}, "rec": {}},
            "provider": "DmlExecutionProvider",
            "selections": {"use_doc_unwarping": False},
        },
    )
    return wrapper, calls, sizes, transforms, resize


def test_long_screenshot_batch_preserves_native_call_and_per_image_limits(
    text_pipeline,
):
    pipeline, calls, sizes, transforms, resize = text_pipeline
    images = [
        SimpleNamespace(shape=shape)
        for shape in [
            (1080, 720, 3),
            (23544, 336, 3),
            (14584, 2500, 3),
            (248, 30824, 3),
        ]
    ]
    images.append(images[0])
    options = {"use_doc_orientation_classify": True, "use_textline_orientation": False}
    assert list(pipeline.predict(input=images, **options)) == [
        image.shape[:2] for image in images
    ]
    assert calls == [(images, options)]
    assert [limit for _, limit in sizes] == [4000, 9600, 4000, 12288, 4000]
    assert transforms["Resize"] is resize
    list(pipeline.predict(input=images[:1]))
    assert calls[-1] == (images[:1], {})
    assert sizes[-1][1] == 4000


def test_dense_screenshots_keep_small_print_at_least_half_size(
    text_pipeline,
):
    pipeline, calls, sizes, _, _ = text_pipeline
    images = [
        SimpleNamespace(shape=(height, 336, 3))
        for height in (7976, 8984, 10020, 11980, 12008, 14584)
    ]
    list(pipeline.predict(input=images))
    assert len(calls) == 1
    assert sizes[0][1] == 4000
    for (height, _), limit in sizes[1:]:
        assert height <= 2 * limit <= 2 * 9600


@pytest.mark.parametrize("shape", [(32767, 240, 3), (240, 32768, 3)])
def test_opencv_crop_boundary_keeps_both_ends_and_the_original(text_pipeline, shape):
    import numpy as np

    pipeline, calls, sizes, _, _ = text_pipeline
    image = np.zeros(shape, dtype=np.uint8)
    pixels = image if shape[0] > shape[1] else image.transpose(1, 0, 2)
    pixels[:4] = 42
    pixels[-4:] = 233
    batch = [image]
    output = list(pipeline.predict(input=batch))
    assert len(output) == 1
    assert sizes == [((32766, 240) if shape[0] > shape[1] else (240, 32766), 13056)]
    assert batch[0] is image and image.shape == shape
    prepared = calls[0][0][0]
    assert prepared[0, 0].tolist() == [42] * 3
    assert prepared[-1, -1].tolist() == [233] * 3


def test_long_image_only_affects_plain_ocr_without_unwarping(text_pipeline):
    pipeline, _, sizes, _, _ = text_pipeline
    receipt = SimpleNamespace(shape=(23544, 720, 3))
    pipeline.snapshot["selections"]["use_doc_unwarping"] = True
    list(pipeline.predict(input=receipt, use_doc_unwarping=True))
    pipeline.snapshot.update(pipeline_id="TABLE_RECOGNITION", selections={})
    list(pipeline.predict(input=receipt))
    assert [limit for _, limit in sizes] == [4000, 4000]


@pytest.mark.parametrize("output", [[], [1], [{"error": "bad image"}, 2]])
def test_long_image_batch_rejects_incomplete_results_and_restores_resize(
    text_pipeline, output
):
    pipeline, _, _, transforms, resize = text_pipeline
    receipt = SimpleNamespace(shape=(23544, 720, 3))
    page = SimpleNamespace(shape=(1000, 720, 3))
    pipeline.pipeline.predict = lambda **kwargs: iter(output)
    with pytest.raises(onnx.PaddleOnnxError, match="result"):
        list(pipeline.predict(input=[receipt, page]))
    assert transforms["Resize"] is resize


def test_long_image_batch_observes_cancellation_between_inputs(text_pipeline):
    pipeline, calls, sizes, transforms, resize = text_pipeline
    receipt = SimpleNamespace(shape=(23544, 720, 3))
    with onnx.request_snapshot(pipeline.snapshot, cancelled=lambda: bool(sizes)):
        with pytest.raises(onnx.PaddleOnnxCancelled):
            list(pipeline.predict(input=[receipt, receipt]))
    assert len(calls) == len(sizes) == 1
    assert transforms["Resize"] is resize


def test_dml_run_is_serialized_until_generator_is_consumed(monkeypatch):
    monkeypatch.setitem(
        __import__("sys").modules,
        "onnxruntime",
        SimpleNamespace(
            get_available_providers=lambda: ["DmlExecutionProvider"],
            ExecutionMode=SimpleNamespace(ORT_SEQUENTIAL="sequential"),
        ),
    )
    native, _ = make_pipeline(count=2)
    active = 0
    maximum = 0

    def predict():
        nonlocal active, maximum
        active += 1
        maximum = max(maximum, active)
        time.sleep(0.02)
        yield "text"
        active -= 1

    native.predict = predict
    pipeline = onnx.PaddleOnnxPipeline(
        native, {"provider": "DmlExecutionProvider", "models": {"det": {}, "rec": {}}}
    )
    workers = [
        threading.Thread(target=lambda: list(pipeline.predict())) for _ in range(3)
    ]
    for worker in workers:
        worker.start()
    for worker in workers:
        worker.join(timeout=2)
        assert not worker.is_alive()
    assert maximum == 1
    pipeline.close()


@pytest.mark.parametrize("invalid_product", [True, False])
def test_invalid_product_or_device_snapshot_rejects_before_preparing_models(
    monkeypatch, invalid_product
):
    monkeypatch.setenv("VIBEOCR_PRODUCT_RUNTIME", "1")
    snapshot = onnx.freeze_request({"device": "cpu"})
    if invalid_product:
        monkeypatch.delenv("VIBEOCR_PRODUCT_RUNTIME")
    else:
        snapshot["provider"] = "DmlExecutionProvider"
    monkeypatch.setattr(
        onnx,
        "prepare_models",
        lambda *_args, **_kwargs: pytest.fail("must reject before preparation"),
    )
    with pytest.raises(onnx.PaddleOnnxError, match="invalid product device snapshot"):
        onnx.create_pipeline(json.dumps(snapshot))


def test_local_only_onnx_missing_model_never_downloads_or_replaces_view(
    tmp_path, monkeypatch
):
    from vibeocr.runtime.environments import model_cache

    monkeypatch.setenv("VIBEOCR_PRODUCT_RUNTIME", "1")
    monkeypatch.setenv("PADDLE_PDX_CACHE_HOME", str(tmp_path / "private"))
    monkeypatch.setenv("VIBEOCR_SHARED_MODEL_CACHE", str(tmp_path / "shared"))
    snapshot = onnx.freeze_request(
        {"device": "cpu", "use_doc_orientation_classify": False}
    )
    current = tmp_path / "private/onnx/small" / snapshot["source"] / "current.json"
    current.parent.mkdir(parents=True)
    current.write_text('{"generation":"old-view"}', encoding="utf-8")
    monkeypatch.setattr(
        model_cache,
        "_download",
        lambda *_a, **_kw: pytest.fail("local-only must not download"),
    )
    with pytest.raises(model_cache.LocalModelsNotPrepared):
        onnx.create_pipeline(json.dumps(snapshot), local_models_only=True)
    assert current.read_text(encoding="utf-8") == '{"generation":"old-view"}'


def test_auxiliary_constructor_settings_follow_admission_snapshot(monkeypatch):
    monkeypatch.setenv("VIBEOCR_PRODUCT_RUNTIME", "1")
    snapshot = onnx.freeze_request(
        {"use_doc_orientation_classify": False, "use_doc_unwarping": True}
    )
    with onnx.request_snapshot(snapshot):
        kwargs = onnx.constructor_kwargs(
            SimpleNamespace(use_doc_orientation_classify=True, use_doc_unwarping=False)
        )
    assert not kwargs["use_doc_orientation_classify"]
    assert kwargs["use_doc_unwarping"]
    monkeypatch.setattr(
        onnx,
        "prepare_models",
        lambda *_a, **_kw: pytest.fail("must not prepare changed auxiliary models"),
    )
    with pytest.raises(
        onnx.PaddleOnnxError, match="auxiliary selection snapshot changed"
    ):
        onnx.create_pipeline(json.dumps(snapshot), use_doc_orientation_classify=True)


def test_cpu_ocr_thread_policy_changes_the_pipeline_cache_key(monkeypatch):
    from vibeocr.runtime.recognition.ocr_service import OCRService

    monkeypatch.setenv("VIBEOCR_PRODUCT_RUNTIME", "1")
    options = SimpleNamespace(device="cpu")
    snapshot = onnx.freeze_request({"device": "cpu"})
    service = OCRService()
    with onnx.request_snapshot(snapshot):
        current = service._pipeline_constructor_signature("OCR", options)
    legacy = snapshot.copy()
    del legacy["intra_op_num_threads"]
    with onnx.request_snapshot(legacy):
        assert service._pipeline_constructor_signature("OCR", options) != current


@pytest.mark.parametrize("legacy", [False, True])
def test_cpu_ocr_factory_preserves_frozen_threads_and_auxiliary_selection(
    tmp_path, monkeypatch, legacy
):
    import sys

    monkeypatch.setenv("VIBEOCR_PRODUCT_RUNTIME", "1")
    monkeypatch.setenv("PADDLE_PDX_CACHE_HOME", str(tmp_path))
    snapshot = onnx.freeze_request(
        {"device": "cpu", "use_doc_orientation_classify": False}
    )
    monkeypatch.setattr(
        onnx, "prepare_models", lambda *_a, **_kw: SimpleNamespace(root=tmp_path)
    )
    monkeypatch.setitem(
        sys.modules,
        "onnxruntime",
        SimpleNamespace(
            get_available_providers=lambda: [
                "CPUExecutionProvider",
                "DmlExecutionProvider",
            ],
            ExecutionMode=SimpleNamespace(ORT_SEQUENTIAL="sequential"),
        ),
    )
    native, _ = make_pipeline("CPUExecutionProvider", count=2)
    observed = {}

    def factory(**kwargs):
        observed.update(kwargs)
        return native

    monkeypatch.setitem(sys.modules, "paddleocr", SimpleNamespace(PaddleOCR=factory))
    if legacy:
        del snapshot["intra_op_num_threads"]
    pipeline = onnx.create_pipeline(json.dumps(snapshot))
    assert observed["engine_config"].get("intra_op_num_threads") == (
        None if legacy else 4
    )
    assert observed["engine"] == "onnxruntime"
    assert not observed["use_doc_orientation_classify"]
    assert not observed["use_doc_unwarping"]
    assert not observed["use_textline_orientation"]
    assert observed["engine_config"]["providers"] == ["CPUExecutionProvider"]
    pipeline.close()


@pytest.mark.parametrize(
    "device",
    ["directml", "cpu"],
)
def test_factory_layout_is_shared_by_all_models_and_isolated_from_other_devices(
    tmp_path, monkeypatch, device
):
    import sys

    from vibeocr.runtime.recognition import directml_devices

    monkeypatch.setenv("VIBEOCR_PRODUCT_RUNTIME", "1")
    monkeypatch.setenv("PADDLE_PDX_CACHE_HOME", str(tmp_path))
    monkeypatch.setattr(
        directml_devices, "hardware_adapters", lambda: [{"device_id": 2}]
    )
    snapshot = onnx.freeze_request(
        {"device": device, "use_doc_unwarping": True, "use_textline_orientation": True}
    )
    provider = snapshot["provider"]
    monkeypatch.setattr(
        onnx, "prepare_models", lambda *_a, **_kw: SimpleNamespace(root=tmp_path)
    )
    monkeypatch.setitem(
        sys.modules,
        "onnxruntime",
        SimpleNamespace(
            get_available_providers=lambda: [provider],
            ExecutionMode=SimpleNamespace(ORT_SEQUENTIAL="sequential"),
        ),
    )
    native, runners = make_pipeline(provider)
    observed = {}

    def factory(**kwargs):
        observed.update(kwargs)
        return native

    monkeypatch.setitem(sys.modules, "paddleocr", SimpleNamespace(PaddleOCR=factory))
    pipeline = onnx.create_pipeline(json.dumps(snapshot))
    config = observed["engine_config"]
    expected = {} if device == "cpu" else {"device_id": str(snapshot["device_id"])}
    assert config["provider_options"] == [expected]
    assert len(pipeline.sessions) == 5
    assert all(runner.session.fallback_disabled for runner in runners)
    if device == "directml":
        assert "intra_op_num_threads" not in config
        assert config["enable_mem_pattern"] is False
        assert config["execution_mode"] == "sequential"
    pipeline.close()
    assert all(runner.session is None for runner in runners)


@pytest.mark.parametrize("pinned", [False, True])
@pytest.mark.parametrize(
    "changed", [dict(model_preset="medium"), dict(use_textline_orientation=True)]
)
def test_real_cache_replacement_closes_old_sessions_and_preserves_current_lease(
    monkeypatch, pinned, changed
):
    from dataclasses import replace

    from vibeocr.runtime.recognition import core
    from vibeocr.runtime.recognition.core.pipelines import get_registry
    from vibeocr.runtime.recognition.core.pipelines.registry import PipelineRegistry
    from vibeocr.runtime.recognition.models.ocr_options import OCROptions
    from vibeocr.runtime.recognition.ocr_service import OCRService
    from vibeocr.runtime.recognition.pipeline_cache_manager import PipelineCacheManager

    monkeypatch.setenv("VIBEOCR_PRODUCT_RUNTIME", "1")
    monkeypatch.setitem(
        __import__("sys").modules,
        "onnxruntime",
        SimpleNamespace(
            get_available_providers=lambda: [
                "CPUExecutionProvider",
                "DmlExecutionProvider",
            ],
            ExecutionMode=SimpleNamespace(ORT_SEQUENTIAL="sequential"),
        ),
    )
    service = object.__new__(OCRService)
    service._pipelines = {}
    service._pipeline_signatures = {}
    service._lock = threading.Lock()
    manager = PipelineCacheManager(service, {"OCR": 1}, max_heavy=1, tick_interval=0.01)
    service._cache_manager = manager
    if pinned:
        manager.configure_residency(
            default_ttl_seconds=1,
            pipelines=[SimpleNamespace(name="OCR", pinned=True, ttl_seconds=1)],
        )
    created = []
    previous_runners = []
    predicting = threading.Event()
    finish = threading.Event()

    def factory(_device, **kwargs):
        if previous_runners:
            assert all(runner.session is None for runner in previous_runners[-1])
        assert manager.status()["pinned_pipelines"] == (["OCR"] if pinned else [])
        assert manager._active_counts == {"OCR": 1}
        snapshot = json.loads(kwargs["_onnx_request"])
        native, runners = make_pipeline("DmlExecutionProvider", count=2)
        # The current snapshots use 2/3/4 runners, so model exactly their selected owners.
        nodes = native.paddlex_pipeline._pipeline
        if "PP-LCNet_x1_0_doc_ori" in snapshot["models"]:
            runner = SimpleNamespace(
                session=Session(snapshot["provider"]), model_dir="docori"
            )
            runners.append(runner)
            nodes.doc_preprocessor_pipeline = SimpleNamespace(
                doc_ori_classify_model=SimpleNamespace(runner=runner)
            )
        if "PP-LCNet_x0_25_textline_ori" in snapshot["models"]:
            runner = SimpleNamespace(
                session=Session(snapshot["provider"]), model_dir="lineori"
            )
            runners.append(runner)
            nodes.textline_orientation_model = SimpleNamespace(runner=runner)

        def predict():
            predicting.set()
            assert finish.wait(2)
            yield "text"

        native.predict = predict
        wrapped = onnx.PaddleOnnxPipeline(native, snapshot)
        created.append(wrapped)
        previous_runners.append(runners)
        return wrapped

    registry = PipelineRegistry()
    registry.register(replace(get_registry().get("OCR"), create_pipeline=factory))
    monkeypatch.setattr(core.pipelines, "get_registry", lambda: registry)
    try:
        with manager.lease("OCR"):
            service.get_or_create_pipeline(
                "OCR", OCROptions(use_doc_orientation_classify=False)
            )
        with manager.lease("OCR"):
            options = OCROptions(use_doc_orientation_classify=False, **changed)
            current = service.get_or_create_pipeline("OCR", options)
            assert created[0].pipeline is None
            assert manager.status()["active_counts"] == {"OCR": 1}
            # Force an expired idle timestamp while the actual generator holds its run lock.
            manager.touch("OCR", now=time.time() - 60)
            worker = threading.Thread(target=lambda: list(current.predict()))
            worker.start()
            assert predicting.wait(1)
            evicted = []
            eviction = threading.Thread(
                target=lambda: evicted.extend(manager.evict_idle(now=time.time() + 60))
            )
            eviction.start()
            eviction.join(timeout=0.5)
            assert not eviction.is_alive(), "TTL attempted to close an active session"
            status = []
            query = threading.Thread(target=lambda: status.append(manager.status()))
            query.start()
            query.join(timeout=0.5)
            assert not query.is_alive(), (
                "status blocked behind active prediction disposal"
            )
            assert status[0]["active_counts"] == {"OCR": 1}
            assert not evicted
            assert current.pipeline is not None
            finish.set()
            worker.join(timeout=1)
            assert not worker.is_alive()
        completed_at = manager.get_last_used("OCR")
        assert completed_at is not None and completed_at >= time.time() - 1
        assert manager.evict_idle(now=completed_at + 0.5) == []
        if pinned:
            assert manager.evict_idle(now=completed_at + 2) == []
            assert manager.status()["pinned_pipelines"] == ["OCR"]
        else:
            assert manager.evict_idle(now=completed_at + 2) == ["OCR"]
    finally:
        finish.set()
        manager.shutdown()
        manager.release(heavy_only=False, force=True)


def test_directml_absent_hardware_rejects_admission_before_model_preparation(
    monkeypatch,
):
    from vibeocr.runtime.recognition import directml_devices

    monkeypatch.setenv("VIBEOCR_PRODUCT_RUNTIME", "1")
    monkeypatch.setattr(directml_devices, "hardware_adapters", lambda: [])
    monkeypatch.setattr(
        onnx,
        "prepare_models",
        lambda *_a, **_kw: pytest.fail("missing hardware must not prepare models"),
    )
    with pytest.raises(onnx.PaddleOnnxError, match="hardware adapter unavailable"):
        onnx.freeze_request({"device": "directml"})


@pytest.mark.parametrize(
    "pipeline_id,wireless",
    [("TABLE_RECOGNITION", "SLANeXt_wireless"), ("PP-StructureV3", "SLANeXt_wireless")],
)
def test_retained_graph_prepares_every_role_without_retired_assets(
    monkeypatch, pipeline_id, wireless
):
    monkeypatch.setenv("VIBEOCR_PRODUCT_RUNTIME", "1")
    from vibeocr.runtime.environments.document_models import document_models

    snapshot = onnx.freeze_request(
        {
            "use_doc_orientation_classify": False,
            "use_textline_orientation": pipeline_id == "PP-StructureV3",
            "device": "cpu",
        },
        pipeline_id=pipeline_id,
    )
    (layout_asset,) = document_models("layout", snapshot["source"])
    assert "intra_op_num_threads" not in snapshot
    assert {
        layout_asset.local_name,
        "PP-LCNet_x1_0_doc_ori",
        "PP-LCNet_x1_0_table_cls",
        "SLANeXt_wired",
        wireless,
        "RT-DETR-L_wired_table_cell_det",
        "RT-DETR-L_wireless_table_cell_det",
    } <= snapshot["models"].keys()
    assert "PP-DocLayout_plus-L" not in snapshot["models"]
    assert snapshot["layout_model"] == {
        "model_name": "PP-DocLayoutV4",
        "asset_name": layout_asset.local_name,
        "namespace": layout_asset.namespace,
        "repo_id": layout_asset.repo_id,
        "revision": layout_asset.revision,
    }
    assert (
        snapshot["models"][layout_asset.local_name]["revision"] == layout_asset.revision
    )
    assert snapshot["models"][layout_asset.local_name]["model_name"] == "PP-DocLayoutV4"
    if pipeline_id == "PP-StructureV3":
        assert {"PP-DocBlockLayout", "PP-LCNet_x1_0_textline_ori"} <= snapshot[
            "models"
        ].keys()
    else:
        assert "PP-DocBlockLayout" not in snapshot["models"]
    assert not any(
        "seal" in name.lower() or "formula" in name.lower() or "chart" in name.lower()
        for name in snapshot["models"]
    )
    with onnx.request_snapshot(snapshot):
        kwargs = onnx.constructor_kwargs(SimpleNamespace(pipeline=pipeline_id))
    assert kwargs["use_doc_orientation_classify"] is False
    frozen = json.loads(kwargs["_onnx_request"])
    assert "PP-LCNet_x1_0_doc_ori" in frozen["models"]
    assert frozen["layout_model"]["model_name"] == "PP-DocLayoutV4"


def test_failed_partial_constructor_releases_only_its_thread_owned_sessions(
    tmp_path, monkeypatch
):
    import sys

    monkeypatch.setenv("VIBEOCR_PRODUCT_RUNTIME", "1")
    monkeypatch.setenv("PADDLE_PDX_CACHE_HOME", str(tmp_path))
    monkeypatch.setattr(
        onnx, "prepare_models", lambda *_a, **_kw: SimpleNamespace(root=tmp_path)
    )
    monkeypatch.setitem(
        sys.modules,
        "onnxruntime",
        SimpleNamespace(
            get_available_providers=lambda: [
                "CPUExecutionProvider",
                "DmlExecutionProvider",
            ],
            ExecutionMode=SimpleNamespace(ORT_SEQUENTIAL="sequential"),
        ),
    )

    class Runner:
        def __init__(self):
            self.session = object()

    monkeypatch.setitem(
        sys.modules,
        "paddlex.inference.models.runners.onnxruntime_runner",
        SimpleNamespace(ONNXRuntimeRunner=Runner),
    )
    own, foreign = [], []

    def factory(**_kwargs):
        own.append(Runner())
        thread = threading.Thread(target=lambda: foreign.append(Runner()))
        thread.start()
        thread.join(timeout=2)
        assert not thread.is_alive()
        raise MemoryError("partial graph allocation")

    monkeypatch.setitem(sys.modules, "paddleocr", SimpleNamespace(PaddleOCR=factory))
    original = Runner.__init__
    with pytest.raises(onnx.PaddleOnnxError, match="partial graph"):
        onnx.create_pipeline(json.dumps(onnx.freeze_request({})))
    assert own[0].session is None
    assert foreign[0].session is not None
    assert Runner.__init__ is original


def test_graph_validation_counts_duplicate_model_sessions_and_closes_all_on_mismatch(
    monkeypatch,
):
    import sys

    monkeypatch.setitem(
        sys.modules,
        "onnxruntime",
        SimpleNamespace(
            get_available_providers=lambda: [
                "CPUExecutionProvider",
                "DmlExecutionProvider",
            ],
            ExecutionMode=SimpleNamespace(ORT_SEQUENTIAL="sequential"),
        ),
    )
    native, runners = make_pipeline("CPUExecutionProvider", count=2)
    runners[0].model_dir = runners[1].model_dir = "shared-asset"
    owned = onnx.PaddleOnnxPipeline(
        native,
        {"models": {"shared-asset": {}}, "provider": "CPUExecutionProvider"},
        ["shared-asset", "shared-asset"],
    )
    assert len(owned.sessions) == 2
    owned.close()
    assert all(r.session is None for r in runners)
    native, runners = make_pipeline("CPUExecutionProvider", count=2)
    with pytest.raises(onnx.PaddleOnnxError, match="count mismatch"):
        onnx.PaddleOnnxPipeline(
            native, {"models": {}, "provider": "CPUExecutionProvider"}, ["model-0"]
        )
    assert all(r.session is None for r in runners)


def test_missing_table_layout_keeps_baseline_table_and_non_table_outputs():
    import numpy as np

    table = {
        "cls_id": 21,
        "label": "table",
        "score": 0.9,
        "coordinate": [10, 20, 90, 80],
    }
    image = {
        "cls_id": 14,
        "label": "image",
        "score": 0.8,
        "coordinate": [0, 90, 100, 150],
    }
    original = [[table, image]]
    calls = []

    class Upstream:
        labels = list(onnx._PP_DOCLAYOUT_V4_LABELS)

        def __call__(self, *args, **kwargs):
            calls.append(kwargs)
            return original

    wrapper = onnx._MissingTableLayoutPostprocess(Upstream())
    assert wrapper([{"boxes": np.array([[21, 0.9, 10, 20, 90, 80]])}], [{}]) is original
    assert len(calls) == 1


def test_missing_table_layout_preserves_non_table_and_only_uses_v4_table_candidates():
    """V4 中 cls_id=8 为 footer、cls_id=21 为 table：footer 绝不被误判为表格，
    缺表恢复必须同步切片 boxes/quad/qi 且不篡改原始数组。"""
    import numpy as np

    footer = {
        "cls_id": 8,
        "label": "footer",
        "score": 0.85,
        "coordinate": [0, 90, 100, 100],
    }
    text = {"cls_id": 22, "label": "text", "score": 0.6, "coordinate": [0, 0, 10, 10]}
    table = {
        "cls_id": 21,
        "label": "table",
        "score": 0.15,
        "coordinate": [5, 20, 80, 70],
    }
    calls = []
    seen_outputs = []

    class Upstream:
        labels = list(onnx._PP_DOCLAYOUT_V4_LABELS)

        def __call__(self, outputs, datas, **kwargs):
            calls.append(kwargs)
            seen_outputs.append(outputs)
            return [[footer, text]] if len(calls) == 1 else [[table]]

    raw = np.array(
        [
            [8, 0.85, 0, 90, 100, 100],
            [22, 0.6, 0, 0, 10, 10],
            # Different query and quad, despite sharing the text AABB.
            [21, 0.15, 0, 0, 10, 10],
            # Same proposal as the stronger text prediction, as on text_no_table.png.
            [21, 0.1212, 0, 0, 10, 10],
        ],
        dtype=np.float32,
    )
    quad = np.arange(4 * 8, dtype=np.float32).reshape(4, 8)
    qi = np.array([0, 1, 2, 1], dtype=np.int64)
    quad[1] = quad[3] = [0, 0, 10, 9, 10, 10, 0, 1]
    quad[2] = [0, 9, 10, 0, 10, 1, 0, 10]
    saved_raw = raw.copy()
    saved_quad = quad.copy()
    saved_qi = qi.copy()
    result = onnx._MissingTableLayoutPostprocess(Upstream())(
        [{"boxes": raw, "quad": quad, "qi": qi}],
        [{}],
        threshold=0.3,
        layout_nms=True,
    )
    assert result == [[footer, text, table]] and result[0][0] is footer
    assert calls[0]["threshold"] == 0.3
    assert calls[1]["threshold"] == 0.1
    assert calls[1]["layout_merge_bboxes_mode"] == "large"
    # 恢复阶段仅筛选 V4 的 table (cls_id=21)，并同步切片 quad 与 qi，绝不把 footer(8) 当表。
    recovery_input = seen_outputs[1][0]
    assert recovery_input["boxes"].shape == (1, 6)
    assert int(recovery_input["boxes"][0, 0]) == 21
    assert recovery_input["quad"].shape == (1, 8)
    np.testing.assert_array_equal(recovery_input["quad"][0], saved_quad[2])
    np.testing.assert_array_equal(recovery_input["qi"], np.array([2], dtype=np.int64))
    np.testing.assert_array_equal(raw, saved_raw)
    np.testing.assert_array_equal(quad, saved_quad)
    np.testing.assert_array_equal(qi, saved_qi)


def test_missing_table_layout_handles_empty_boxes_without_crash():
    import numpy as np

    class Upstream:
        labels = list(onnx._PP_DOCLAYOUT_V4_LABELS)

        def __call__(self, outputs, datas, **kwargs):
            return [[] for _ in outputs]

    empty_boxes = np.zeros((0, 6), dtype=np.float32)
    empty_quad = np.zeros((0, 8), dtype=np.float32)
    empty_qi = np.zeros((0,), dtype=np.int64)
    wrapper = onnx._MissingTableLayoutPostprocess(
        Upstream(), normalize_v4_labels=True, track_v4_order=True
    )
    assert wrapper(
        [{"boxes": empty_boxes, "quad": empty_quad, "qi": empty_qi}], [{}]
    ) == [[]]


def test_table_materialization_injects_v4_predictor_options_despite_upstream_config_gap():
    layout = SimpleNamespace(
        post_op=lambda *args, **kwargs: [],
        threshold=None,
        layout_nms=None,
        layout_unclip_ratio=None,
        layout_merge_bboxes_mode=None,
    )
    root = SimpleNamespace(
        layout_det_model=layout,
        trans_cells_det_results_to_html=lambda cells: cells,
        general_ocr_pipeline=object(),
    )
    onnx._materialize_table_nodes(
        SimpleNamespace(paddlex_pipeline=root),
        {
            "pipeline_id": "TABLE_RECOGNITION",
            "selections": {"use_table_orientation_classify": False},
        },
    )
    assert layout.threshold == 0.3
    assert layout.layout_nms is True
    assert layout.layout_unclip_ratio == [1.0, 1.0]
    assert layout.layout_merge_bboxes_mode == dict(
        onnx._PP_DOCLAYOUT_V4_MERGE_BBOXES_MODE
    )
    assert isinstance(layout.post_op, onnx._MissingTableLayoutPostprocess)
    assert layout.post_op.normalize_v4_labels is True
    assert layout.post_op.track_v4_order is True
    assert layout.post_op.table_cls_id == 21


@pytest.mark.parametrize("angle", [0, 90, 180, 270, 13])
def test_doc_rotation_is_lossless_scoped_and_keeps_single_preprocessing(
    monkeypatch, angle
):
    import functools
    import sys

    import numpy as np

    calls = []

    def upstream_rotate(image, rotation):
        calls.append(("upstream_rotate", rotation))
        return image + 1

    def orientation(value):
        calls.append(("orientation", value))
        return value

    def unwarp(image):
        calls.append(("unwarp", image.shape))
        return image

    namespace = {
        "rotate_image": upstream_rotate,
        "orientation": orientation,
        "unwarp": unwarp,
    }
    exec(
        "class Preprocessor:\n"
        " def predict(self, image, angle=0, *, source='original'):\n"
        "  angle = orientation(angle)\n"
        "  rotated = rotate_image(image, angle)\n"
        "  yield {'angle': angle, 'input_img': image, 'output_img': unwarp(rotated), 'source': source}\n",
        namespace,
    )
    cls = namespace["Preprocessor"]
    wrapped = []

    def timeit(function):
        wrapped.append(function)

        @functools.wraps(function)
        def measured(*args, **kwargs):
            calls.append(("timer", True))
            yield from function(*args, **kwargs)

        return measured

    cls.predict = timeit(cls.predict)
    method_before = cls.predict
    monkeypatch.setitem(
        sys.modules,
        "paddlex.inference.pipelines.doc_preprocessor.pipeline",
        SimpleNamespace(_DocPreprocessorPipeline=cls, rotate_image=upstream_rotate),
    )
    monkeypatch.setitem(
        sys.modules,
        "paddlex.inference.utils.benchmark",
        SimpleNamespace(benchmark=SimpleNamespace(timeit=timeit)),
    )
    owned, other = cls(), cls()
    onnx._install_lossless_doc_rotation(owned)
    image = np.arange(2 * 5 * 3, dtype=np.uint8).reshape(2, 5, 3)
    result = next(owned.predict(image, angle, source="page-2"))
    assert result["source"] == "page-2" and result["angle"] == angle
    assert result["input_img"] is image
    expected = np.rot90(image, angle // 90) if angle % 90 == 0 else image + 1
    np.testing.assert_array_equal(result["output_img"], expected)
    assert result["output_img"].flags.c_contiguous
    assert [name for name, _ in calls].count("orientation") == 1
    assert [name for name, _ in calls].count("unwarp") == 1
    assert [name for name, _ in calls].count("timer") == 1
    assert len(wrapped) == 2
    assert namespace["rotate_image"] is upstream_rotate
    assert cls.predict is method_before and other.predict.__func__ is method_before
    np.testing.assert_array_equal(
        next(other.predict(image, angle))["output_img"], image + 1
    )

    # Plain OCR retains its ordinary-image path, even after a long screenshot.
    ocr = cls()
    ocr.doc_ori_classify_model = orientation
    onnx._materialize_table_nodes(
        SimpleNamespace(
            paddlex_pipeline=SimpleNamespace(doc_preprocessor_pipeline=ocr)
        ),
        {"pipeline_id": "OCR", "selections": {"use_doc_orientation_classify": True}},
    )
    tall = np.arange(8200 * 32 * 3, dtype=np.uint8).reshape(8200, 32, 3)
    rotated = next(ocr.predict(tall, angle))["output_img"]
    expected = np.rot90(tall, angle // 90) if angle % 90 == 0 else tall + 1
    np.testing.assert_array_equal(rotated, expected)
    np.testing.assert_array_equal(
        next(ocr.predict(image, angle))["output_img"], image + 1
    )

    with pytest.raises(onnx.PaddleOnnxError, match="Unsupported PaddleX"):
        onnx._install_lossless_doc_rotation(SimpleNamespace(predict=lambda: None))


def test_structure_config_replaces_wireless_weight_before_model_admission(
    monkeypatch, tmp_path
):
    import sys

    monkeypatch.setenv("VIBEOCR_PRODUCT_RUNTIME", "1")
    snapshot = onnx.freeze_request({"device": "cpu"}, pipeline_id="PP-StructureV3")
    monkeypatch.setitem(
        sys.modules,
        "paddlex.inference",
        SimpleNamespace(
            load_pipeline_config=lambda _name: {
                "pipeline_name": "PP-StructureV3",
                "SubModules": {
                    "WirelessTableStructureRecognition": {"model_name": "SLANet_plus"},
                    "WiredTableStructureRecognition": {"model_name": "SLANeXt_wired"},
                },
            }
        ),
    )
    config, expected = onnx._structure_config(snapshot, tmp_path)
    assert expected == ["SLANeXt_wireless", "SLANeXt_wired"]
    assert config["SubModules"]["WirelessTableStructureRecognition"][
        "model_dir"
    ] == str(tmp_path / "SLANeXt_wireless")
    assert "SLANet_plus" not in snapshot["models"]
    assert "SLANet_plus" not in onnx.model_catalog()
    assert len(onnx.model_catalog()) == 17


def test_structure_predict_uses_both_official_wireless_models_by_default(monkeypatch):
    import sys

    monkeypatch.setitem(
        sys.modules,
        "onnxruntime",
        SimpleNamespace(
            get_available_providers=lambda: [
                "CPUExecutionProvider",
                "DmlExecutionProvider",
            ],
            ExecutionMode=SimpleNamespace(ORT_SEQUENTIAL="sequential"),
        ),
    )
    native, _runners = make_pipeline("CPUExecutionProvider", count=2)
    native.predict = lambda **kwargs: iter((kwargs,))
    pipeline = onnx.PaddleOnnxPipeline(
        native,
        {
            "provider": "CPUExecutionProvider",
            "models": {"det": {}, "rec": {}},
            "pipeline_id": "PP-StructureV3",
        },
    )
    try:
        options = next(pipeline.predict(input="fixture.png"))
        assert options["use_e2e_wireless_table_rec_model"] is False
        assert options["use_wireless_table_cells_trans_to_html"] is False
    finally:
        pipeline.close()


@pytest.mark.parametrize("pipeline_id", ["PP-StructureV3", "TABLE_RECOGNITION"])
def test_structure_and_table_config_bind_v4_layout_and_keep_region_for_structure_only(
    monkeypatch, tmp_path, pipeline_id
):
    import sys

    monkeypatch.setenv("VIBEOCR_PRODUCT_RUNTIME", "1")
    snapshot = onnx.freeze_request({"device": "cpu"}, pipeline_id=pipeline_id)
    submodules = {
        "LayoutDetection": {
            "module_name": "layout_detection",
            "model_name": "PP-DocLayout_plus-L",
            "threshold": {0: 0.3, 8: 0.5},
            "layout_merge_bboxes_mode": {0: "large", 8: "union"},
        },
    }
    if pipeline_id == "PP-StructureV3":
        submodules["RegionDetection"] = {
            "module_name": "layout_detection",
            "model_name": "PP-DocBlockLayout",
            "layout_nms": True,
            "layout_merge_bboxes_mode": "small",
        }
    monkeypatch.setitem(
        sys.modules,
        "paddlex.inference",
        SimpleNamespace(
            load_pipeline_config=lambda _name: {
                "pipeline_name": (
                    "table_recognition_v2"
                    if pipeline_id == "TABLE_RECOGNITION"
                    else "PP-StructureV3"
                ),
                "SubModules": submodules,
            }
        ),
    )
    config, expected = onnx._structure_config(snapshot, tmp_path)
    layout = config["SubModules"]["LayoutDetection"]
    assert layout["model_name"] == "PP-DocLayoutV4"
    assert layout["model_dir"] == str(tmp_path / "PP-DocLayoutV4_onnx")
    assert layout["threshold"] == 0.3
    assert layout["layout_nms"] is True
    assert layout["layout_unclip_ratio"] == [1.0, 1.0]
    assert layout["layout_merge_bboxes_mode"] == dict(
        onnx._PP_DOCLAYOUT_V4_MERGE_BBOXES_MODE
    )
    assert len(layout["layout_merge_bboxes_mode"]) == 25
    assert layout["layout_merge_bboxes_mode"][8] == "union"  # footer
    assert layout["layout_merge_bboxes_mode"][21] == "union"  # table
    assert layout["layout_merge_bboxes_mode"][5] == "large"  # display_formula
    assert layout["layout_merge_bboxes_mode"][15] == "large"  # inline_formula
    if pipeline_id == "PP-StructureV3":
        assert expected == ["PP-DocLayoutV4_onnx", "PP-DocBlockLayout"]
        region = config["SubModules"]["RegionDetection"]
        assert region["model_name"] == "PP-DocBlockLayout"
        assert region["model_dir"] == str(tmp_path / "PP-DocBlockLayout")
    else:
        assert expected == ["PP-DocLayoutV4_onnx"]
        assert "RegionDetection" not in config["SubModules"]


@pytest.mark.parametrize("pipeline_id", ["PP-StructureV3", "TABLE_RECOGNITION"])
@pytest.mark.parametrize("device", ["directml", "cpu"])
def test_create_pipeline_loads_v4_layout_asset_on_directml_and_cpu_and_rejects_tampering(
    tmp_path, monkeypatch, pipeline_id, device
):
    import sys

    from vibeocr.runtime.environments.document_models import document_models

    monkeypatch.setenv("VIBEOCR_PRODUCT_RUNTIME", "1")
    monkeypatch.setenv("PADDLE_PDX_CACHE_HOME", str(tmp_path))
    snapshot = onnx.freeze_request(
        {
            "device": device,
            "use_doc_orientation_classify": False,
            "use_table_recognition": False,
            "use_table_orientation_classify": False,
        },
        pipeline_id=pipeline_id,
    )
    (layout_asset,) = document_models("layout", snapshot["source"])
    prepared_assets = []

    def fake_prepare(assets, _private, **_kwargs):
        prepared_assets.extend(assets)
        return SimpleNamespace(root=tmp_path)

    monkeypatch.setattr(onnx, "prepare_models", fake_prepare)
    provider = snapshot["provider"]
    monkeypatch.setitem(
        sys.modules,
        "onnxruntime",
        SimpleNamespace(
            get_available_providers=lambda: [provider],
            ExecutionMode=SimpleNamespace(ORT_SEQUENTIAL="sequential"),
        ),
    )

    submodules = {
        "LayoutDetection": {"model_name": "PP-DocLayout_plus-L"},
    }
    if pipeline_id == "PP-StructureV3":
        submodules["RegionDetection"] = {"model_name": "PP-DocBlockLayout"}
    monkeypatch.setitem(
        sys.modules,
        "paddlex.inference",
        SimpleNamespace(
            load_pipeline_config=lambda _name: {
                "pipeline_name": (
                    "table_recognition_v2"
                    if pipeline_id == "TABLE_RECOGNITION"
                    else "PP-StructureV3"
                ),
                "SubModules": submodules,
            }
        ),
    )

    def make_factory(**kwargs):
        cfg = kwargs["paddlex_config"]["SubModules"]
        layout_runner = SimpleNamespace(
            session=Session(provider), model_dir=cfg["LayoutDetection"]["model_dir"]
        )
        root = SimpleNamespace(
            layout_det_model=SimpleNamespace(
                runner=layout_runner,
                post_op=lambda *a, **kw: [],
                threshold=None,
                layout_nms=None,
                layout_unclip_ratio=None,
                layout_merge_bboxes_mode=None,
            ),
            general_ocr_pipeline=object(),
        )
        if pipeline_id == "PP-StructureV3":
            region_runner = SimpleNamespace(
                session=Session(provider), model_dir=cfg["RegionDetection"]["model_dir"]
            )
            root.region_detection_model = SimpleNamespace(runner=region_runner)
            root.get_layout_parsing_objects = lambda **kwargs: None
            root.sort_layout_parsing_blocks = lambda page: []
        return SimpleNamespace(
            paddlex_pipeline=SimpleNamespace(_pipeline=root),
            close=lambda: None,
        )

    monkeypatch.setitem(
        sys.modules,
        "paddleocr",
        SimpleNamespace(
            PPStructureV3=make_factory, TableRecognitionPipelineV2=make_factory
        ),
    )
    pipeline = onnx.create_pipeline(json.dumps(snapshot))
    try:
        assert layout_asset in prepared_assets
        assert any(
            item["model"].endswith("PP-DocLayoutV4_onnx")
            and item["providers"][0] == provider
            for item in pipeline.sessions
        )
        if pipeline_id == "PP-StructureV3":
            assert any(
                item["model"].endswith("PP-DocBlockLayout")
                for item in pipeline.sessions
            )
        else:
            assert not any(
                item["model"].endswith("PP-DocBlockLayout")
                for item in pipeline.sessions
            )
    finally:
        pipeline.close()

    tampered = json.loads(json.dumps(snapshot))
    tampered["layout_model"]["revision"] = "0" * 40
    with pytest.raises(onnx.PaddleOnnxError, match="layout model snapshot changed"):
        onnx.create_pipeline(json.dumps(tampered))
    missing = json.loads(json.dumps(snapshot))
    del missing["models"]["PP-DocLayoutV4_onnx"]
    with pytest.raises(onnx.PaddleOnnxError, match="layout model snapshot changed"):
        onnx.create_pipeline(json.dumps(missing))


@pytest.mark.parametrize("preset", ["tiny", "small", "medium"])
def test_ocr_pipeline_never_freezes_or_prepares_layout_models(
    tmp_path, monkeypatch, preset
):
    import sys

    monkeypatch.setenv("VIBEOCR_PRODUCT_RUNTIME", "1")
    monkeypatch.setenv("PADDLE_PDX_CACHE_HOME", str(tmp_path))
    snapshot = onnx.freeze_request(
        {
            "model_preset": preset,
            "device": "cpu",
            "use_doc_orientation_classify": True,
            "use_doc_unwarping": True,
            "use_textline_orientation": True,
        },
        pipeline_id="OCR",
    )
    assert "layout_model" not in snapshot
    assert not any(
        "DocLayout" in name or "DocBlock" in name for name in snapshot["models"]
    )

    prepared_assets = []
    monkeypatch.setattr(
        onnx,
        "prepare_models",
        lambda assets, *_a, **_kw: (
            prepared_assets.extend(assets) or SimpleNamespace(root=tmp_path)
        ),
    )
    monkeypatch.setitem(
        sys.modules,
        "onnxruntime",
        SimpleNamespace(
            get_available_providers=lambda: ["CPUExecutionProvider"],
            ExecutionMode=SimpleNamespace(ORT_SEQUENTIAL="sequential"),
        ),
    )
    native, _ = make_pipeline("CPUExecutionProvider", count=5)
    monkeypatch.setitem(
        sys.modules, "paddleocr", SimpleNamespace(PaddleOCR=lambda **_kw: native)
    )
    pipeline = onnx.create_pipeline(json.dumps(snapshot))
    pipeline.close()
    assert all(asset.namespace == "paddlex-onnx-3.7.2" for asset in prepared_assets)
    assert not any(
        "DocLayout" in asset.local_name or "DocBlock" in asset.local_name
        for asset in prepared_assets
    )


@pytest.mark.parametrize(
    "columns,expected", [(6, [None, None]), (7, [0, 1]), (8, [0, 1])]
)
def test_postprocess_numbering_alone_does_not_prove_reading_order(columns, expected):
    import numpy as np

    def postprocess(outputs, datas, **kwargs):
        # PaddleX assigns sequential order even for plain detections.
        return [[{"label": "text", "order": 1}, {"label": "text", "order": 2}]]

    layout = onnx._MissingTableLayoutPostprocess(postprocess, track_v4_order=True)
    (boxes,) = layout([{"boxes": np.zeros((2, columns))}], [{}])
    assert [box["_v4_order_rank"] for box in boxes] == expected


def test_v4_quad_offsets_are_bounded_after_nms_for_each_page():
    import numpy as np

    raw_quad = [[-4, 3], [6, 0], [8, 5], [1, 8]]

    def postprocess(outputs, datas, **kwargs):
        return [[{"label": "table", "quad": raw_quad}] for _ in datas]

    layout = onnx._MissingTableLayoutPostprocess(postprocess, track_v4_order=True)
    wide, tall = layout(
        [{"boxes": np.zeros((1, 6))} for _ in range(2)],
        [{"ori_img_size": (10, 8)}, {"ori_img_size": (6, 10)}],
    )
    assert wide[0]["quad"] == tall[0]["quad"] == raw_quad
    assert visible_polygon(wide[0]) == pytest.approx((0, 7, 0, 1.8, 6, 0, 8, 5, 1, 8))
    assert visible_polygon(tall[0]) == pytest.approx(
        (0, 7, 0, 1.8, 6, 0, 6, 41 / 7, 1, 8)
    )
    assert (
        visible_polygon({"_v4_image_size": (10, 8), "quad": [-4, 3, 0, 0, 0, 5, -4, 8]})
        is None
    )


@pytest.mark.parametrize("end", [20, 25])
def test_crossing_v4_corners_are_repaired_before_display_clipping(end):
    raw = [20, 20, 120, 60, 20, 60, 120, end]
    polygon = visible_polygon({"_v4_image_size": (140, 100), "quad": raw})
    assert polygon == (20, 20, 20, 60, 120, 60, 120, end)


def test_v4_official_label_normalization_covers_all_25_classes_and_preserves_coordinates():
    import numpy as np

    expected_map = {
        "display_formula": "formula",
        "inline_formula": "formula",
        "vertical_text": "text",
        "header_image": "image",
        "footer_image": "image",
    }
    raw_boxes = []
    for cls_id, label in enumerate(onnx._PP_DOCLAYOUT_V4_LABELS):
        coord = [10.0 + cls_id, 20.0 + cls_id, 110.0 + cls_id, 60.0 + cls_id]
        quad = [
            [coord[0], coord[1]],
            [coord[2], coord[1]],
            [coord[2], coord[3]],
            [coord[0], coord[3]],
        ]
        raw_boxes.append(
            {
                "cls_id": cls_id,
                "label": label,
                "score": 0.9,
                "coordinate": list(coord),
                "quad": quad,
                "order": cls_id + 1,
            }
        )

    class Upstream:
        labels = list(onnx._PP_DOCLAYOUT_V4_LABELS)

        def __call__(self, outputs, datas, **kwargs):
            return [raw_boxes]

    wrapper = onnx._MissingTableLayoutPostprocess(
        Upstream(), normalize_v4_labels=True, track_v4_order=True
    )
    (out,) = wrapper(
        [{"boxes": np.zeros((25, 6)), "qi": np.arange(25, dtype=np.int64)}], [{}]
    )
    assert len(out) == 25
    for idx, (box, raw_label) in enumerate(
        zip(out, onnx._PP_DOCLAYOUT_V4_LABELS, strict=True)
    ):
        assert box["label"] == expected_map.get(raw_label, raw_label)
        assert box["_v4_raw_label"] == raw_label
        assert box["_v4_order_rank"] == idx
        assert box["_v4_order_source"] == "pp_doclayout_v4"
        assert box["coordinate"] == [10.0 + idx, 20.0 + idx, 110.0 + idx, 60.0 + idx]
        assert box["quad"] == raw_boxes[idx]["quad"]


def remove_overlap_blocks(layout, **kwargs):
    # Legacy AABB filtering would suppress the first of these two disjoint quads.
    return {"boxes": layout["boxes"][1:]}


def test_v4_preserves_disjoint_slanted_tables_and_original_crop_indices():
    class Structure:
        def standardized_data(self, layout):
            return remove_overlap_blocks(layout, threshold=0.5, smaller=True)

        def get_layout_parsing_objects(self, **kwargs):
            return None

        def sort_layout_parsing_blocks(self, page):
            return []

    layout = {
        "boxes": [
            {
                "label": "table",
                "quad": [10, y, 110, 100 + y, 110, 110 + y, 10, 10 + y],
                "coordinate": [10, y, 110, 110 + y],
            }
            for y in (0, 20)
        ]
    }
    root = Structure()
    install_reading_order(root)
    assert root.standardized_data(layout)["boxes"] == layout["boxes"]
    assert Structure().standardized_data(layout)["boxes"] == layout["boxes"][1:]


def test_v4_reading_order_bridge_handles_real_layout_region_det_result_ndarray_and_quad():
    """忠实模拟真实 PaddleX 对象：
    - LayoutRegion 只有 block_map（有序 dict），没有 .blocks；
    - DetResult 不是 dict 子类，仅支持 __getitem__；
    - region_to_block_map 支持 range 与 list；
    - bbox 与 quad 为 np.ndarray（禁止对 ndarray 做布尔真值判断）；
    - get_layout_parsing_objects 外层有 @benchmark.timeit 风格的 (*args, **kwargs) 包装器。
    """
    import numpy as np

    class FakeDetResult:
        def __init__(self, data):
            self._data = data

        def __getitem__(self, key):
            return self._data[key]

    class FakeLayoutRegion:
        def __init__(self, bbox, items):
            self.bbox = np.array(bbox, dtype=np.int64)
            self.block_map = {idx: item for idx, item in enumerate(items)}

    class FakeLayoutBlock:
        def __init__(self, name, label, bbox):
            self.name = name
            self.label = label
            self.bbox = np.array(bbox, dtype=np.int64)

    layout_boxes = [
        {
            "label": "text",
            "coordinate": [50, 300, 400, 380],
            "quad": np.array(
                [[50, 300], [400, 302], [398, 380], [52, 378]], dtype=np.float32
            ),
            "_v4_order_rank": 0,
            "_v4_order_source": "pp_doclayout_v4",
            "_v4_raw_label": "text",
        },
        {
            "label": "text",
            "coordinate": [50, 100, 400, 180],
            "quad": np.array([50, 100, 400, 100, 400, 180, 50, 180], dtype=np.float32),
            "_v4_order_rank": 1,
            "_v4_order_source": "pp_doclayout_v4",
            "_v4_raw_label": "vertical_text",
        },
        {
            "label": "table",
            "coordinate": [50, 20, 400, 80],
            "quad": None,
            "_v4_order_rank": None,
            "_v4_order_source": "recovered_table",
            "_v4_raw_label": "table",
        },
        {
            "label": "formula",
            "coordinate": [450, 200, 750, 280],
            "quad": [[450, 200], [750, 200], [750, 280], [450, 280]],
            "_v4_order_rank": 2,
            "_v4_order_source": "pp_doclayout_v4",
            "_v4_raw_label": "display_formula",
        },
        {
            "label": "formula_number",
            "coordinate": [780, 220, 830, 260],
            "quad": [780, 220, 830, 220, 830, 260, 780, 260],
            "_v4_order_rank": 3,
            "_v4_order_source": "pp_doclayout_v4",
            "_v4_raw_label": "formula_number",
        },
    ]

    class FakeRoot:
        def __init__(self):
            self.layout_det_model = SimpleNamespace(
                post_op=lambda *a, **kw: [],
                config={"label_list": list(onnx._PP_DOCLAYOUT_V4_LABELS)},
            )
            self.table_recognition_pipeline = None

            def inner_get_objects(
                image,
                region_block_ocr_idx_map,
                region_det_res,
                overall_ocr_res,
                layout_det_res,
            ):
                blocks = [
                    FakeLayoutBlock(f"b{idx}", item["label"], item["coordinate"])
                    for idx, item in enumerate(layout_det_res["boxes"])
                ]
                regions = []
                for r_idx, r_info in enumerate(region_det_res["boxes"]):
                    r_blocks = [
                        blocks[i]
                        for i in region_block_ocr_idx_map["region_to_block_map"][r_idx]
                    ]
                    if r_blocks:
                        regions.append(FakeLayoutRegion(r_info["coordinate"], r_blocks))
                return FakeLayoutRegion([0, 0, 900, 500], regions)

            # 模拟 PaddleX @benchmark.timeit 包装为 (*args, **kwargs)
            def benchmark_wrapped(*args, **kwargs):
                return inner_get_objects(*args, **kwargs)

            self.get_layout_parsing_objects = benchmark_wrapped

        def sort_layout_parsing_blocks(self, page):
            r0, r1 = page.block_map.values()
            b0, b1, b2_table = r0.block_map.values()
            b3, b4 = r1.block_map.values()
            # 故意颠倒顺序并原地破坏 bbox / label
            b0.bbox = np.array([0, 0, 1, 1], dtype=np.int64)
            b3.label = "vision_footnote"
            return [b4, b3, b2_table, b1, b0]

    root = FakeRoot()
    onnx._materialize_table_nodes(
        SimpleNamespace(paddlex_pipeline=root),
        {
            "pipeline_id": "PP-StructureV3",
            "selections": {"use_table_orientation_classify": False},
        },
    )
    page = root.get_layout_parsing_objects(
        image=None,
        region_block_ocr_idx_map={"region_to_block_map": {0: range(0, 3), 1: [3, 4]}},
        region_det_res=FakeDetResult(
            {
                "boxes": [
                    {"coordinate": [40, 10, 410, 400]},
                    {"coordinate": [440, 190, 840, 300]},
                ]
            }
        ),
        overall_ocr_res=None,
        layout_det_res=FakeDetResult({"boxes": layout_boxes}),
    )
    assert not hasattr(page, "blocks")
    ordered = root.sort_layout_parsing_blocks(page)
    assert [b.name for b in ordered] == ["b2", "b0", "b1", "b3", "b4"]
    assert [b.order_source for b in ordered] == [
        "xycut_fallback",
        "pp_doclayout_v4",
        "pp_doclayout_v4",
        "pp_doclayout_v4",
        "pp_doclayout_v4",
    ]
    by_name = {b.name: b for b in ordered}
    assert by_name["b0"].v4_order_rank == 0
    assert by_name["b0"].bbox == [50.0, 300.0, 400.0, 380.0]
    assert by_name["b0"].v4_quad == (
        50.0,
        300.0,
        400.0,
        302.0,
        398.0,
        380.0,
        52.0,
        378.0,
    )
    assert by_name["b1"].v4_quad == (
        50.0,
        100.0,
        400.0,
        100.0,
        400.0,
        180.0,
        50.0,
        180.0,
    )
    assert getattr(by_name["b2"], "v4_quad", None) is None
    assert by_name["b3"].label == "formula"
    assert by_name["b3"].v4_raw_label == "display_formula"


def test_v4_two_column_guard_prevents_ping_pong_interleaving_without_hurting_single_column():
    """基于合成页的实测坐标验证：
    1) document_columns.png 双栏 V4 原始顺序 L1 R1 L2 R2 收敛为 L1 L2 R1 R2；
    2) 单栏图文+公式+公式编号 100% 保持 V4 原顺序（formula -> formula_number）。
    """
    import numpy as np

    class FakeLayoutRegion:
        def __init__(self, bbox, items):
            self.bbox = np.array(bbox, dtype=np.int64)
            self.block_map = {idx: item for idx, item in enumerate(items)}

    class FakeLayoutBlock:
        def __init__(self, name, label, bbox, rank):
            self.name = name
            self.label = label
            self.bbox = np.array(bbox, dtype=np.int64)
            self.v4_original_bbox = [float(x) for x in bbox]
            self.v4_order_rank = rank

    # 1) 真实 document_columns.png 坐标（单 region 内包含通栏标题 + 双栏 L1/R1/L2/R2 + 页脚）
    col_blocks = [
        FakeLayoutBlock("title", "paragraph_title", [95, 106, 975, 175], 0),
        FakeLayoutBlock("L1_h", "paragraph_title", [93, 356, 410, 424], 1),
        FakeLayoutBlock("L1_t", "text", [91, 452, 726, 702], 2),
        FakeLayoutBlock("R1_h", "paragraph_title", [975, 356, 1344, 424], 3),
        FakeLayoutBlock("R1_t", "text", [971, 452, 1609, 702], 4),
        FakeLayoutBlock("L2_h", "paragraph_title", [93, 1007, 503, 1074], 5),
        FakeLayoutBlock("L2_t", "text", [91, 1103, 724, 1349], 6),
        FakeLayoutBlock("R2_h", "paragraph_title", [975, 1007, 1436, 1075], 7),
        FakeLayoutBlock("R2_t", "text", [972, 1103, 1608, 1349], 8),
        FakeLayoutBlock("footer", "footer", [93, 2102, 856, 2149], 9),
    ]

    class ColRoot:
        def get_layout_parsing_objects(self, *args, **kwargs):
            return FakeLayoutRegion([0, 0, 1700, 2200], [])

        def sort_layout_parsing_blocks(self, page):
            return [b for r in page.block_map.values() for b in r.block_map.values()]

    root = ColRoot()
    install_reading_order(root)
    page = FakeLayoutRegion(
        [0, 0, 1700, 2200], [FakeLayoutRegion([91, 106, 1609, 2149], col_blocks)]
    )
    ordered = root.sort_layout_parsing_blocks(page)
    assert [b.name for b in ordered] == [
        "title",
        "L1_h",
        "L1_t",
        "L2_h",
        "L2_t",
        "R1_h",
        "R1_t",
        "R2_h",
        "R2_t",
        "footer",
    ]
    by_name = {b.name: b for b in ordered}
    assert by_name["title"].order_source == "pp_doclayout_v4"
    assert by_name["L1_h"].order_source == "pp_doclayout_v4_column_guarded"
    assert by_name["R2_t"].order_source == "pp_doclayout_v4_column_guarded"
    assert by_name["footer"].order_source == "pp_doclayout_v4"

    # 1b) 如果 PP-DocBlockLayout 把 L1/R1/L2/R2 各自划为独立 region，region 级保护同样收敛为 L1 L2 R1 R2
    split_regions = [
        FakeLayoutRegion(
            [95, 106, 975, 175],
            [FakeLayoutBlock("title", "paragraph_title", [95, 106, 975, 175], 0)],
        ),
        FakeLayoutRegion(
            [91, 356, 726, 702], [FakeLayoutBlock("L1", "text", [91, 356, 726, 702], 1)]
        ),
        FakeLayoutRegion(
            [971, 356, 1609, 702],
            [FakeLayoutBlock("R1", "text", [971, 356, 1609, 702], 2)],
        ),
        FakeLayoutRegion(
            [91, 1007, 724, 1349],
            [FakeLayoutBlock("L2", "text", [91, 1007, 724, 1349], 3)],
        ),
        FakeLayoutRegion(
            [972, 1007, 1608, 1349],
            [FakeLayoutBlock("R2", "text", [972, 1007, 1608, 1349], 4)],
        ),
    ]
    split_ordered = root.sort_layout_parsing_blocks(
        FakeLayoutRegion([0, 0, 1700, 2200], split_regions)
    )
    assert [b.name for b in split_ordered] == ["title", "L1", "L2", "R1", "R2"]
    assert split_ordered[1].order_source == "pp_doclayout_v4_column_guarded"

    # Some books start on the right. Keep that direction when V4 interleaves.
    for region, rank in zip(split_regions, (0, 2, 1, 4, 3), strict=True):
        region.block_map[0].v4_order_rank = rank
    right_first = root.sort_layout_parsing_blocks(
        FakeLayoutRegion([0, 0, 1700, 2200], split_regions)
    )
    assert [b.name for b in right_first] == ["title", "R1", "R2", "L1", "L2"]

    # 2) 真实单栏图文+公式+公式编号样本：绝不触发双栏保护，100% 保持 V4 顺序
    single_blocks = [
        FakeLayoutBlock("h1", "paragraph_title", [112, 106, 903, 193], 0),
        FakeLayoutBlock("p1", "text", [110, 241, 1053, 307], 1),
        FakeLayoutBlock("p2", "text", [111, 330, 1450, 489], 2),
        FakeLayoutBlock("tbl", "table", [119, 555, 1564, 1003], 3),
        FakeLayoutBlock("eq", "formula", [728, 1135, 966, 1328], 4),
        FakeLayoutBlock("eq_no", "formula_number", [1477, 1201, 1540, 1266], 5),
        FakeLayoutBlock("img1", "image", [116, 1414, 484, 1682], 6),
        FakeLayoutBlock("txt_r", "text", [1242, 1554, 1329, 1637], 7),
        FakeLayoutBlock("foot", "footer", [114, 2001, 661, 2061], 8),
    ]
    single_page = FakeLayoutRegion(
        [0, 0, 1700, 2200], [FakeLayoutRegion([110, 106, 1564, 2061], single_blocks)]
    )
    single_ordered = root.sort_layout_parsing_blocks(single_page)
    assert [b.name for b in single_ordered] == [
        "h1",
        "p1",
        "p2",
        "tbl",
        "eq",
        "eq_no",
        "img1",
        "txt_r",
        "foot",
    ]
    assert all(b.order_source == "pp_doclayout_v4" for b in single_ordered)


def test_v4_reading_order_falls_back_stably_when_v4_absent_or_xycut_crashes():
    import numpy as np

    class FakeLayoutRegion:
        def __init__(self, items):
            self.block_map = {idx: item for idx, item in enumerate(items)}

    class FakeBlock:
        def __init__(self, name, label, bbox, rank=None):
            self.name = name
            self.label = label
            self.bbox = np.array(bbox, dtype=np.int64)
            self.v4_order_rank = rank
            self.v4_original_bbox = list(bbox)

    b_low = FakeBlock("low", "text", [10, 200, 100, 250], rank=None)
    b_top = FakeBlock("top", "text", [10, 20, 100, 60], rank=None)

    class FallbackRoot:
        def get_layout_parsing_objects(self, *args, **kwargs):
            return FakeLayoutRegion([])

        def sort_layout_parsing_blocks(self, page):
            b_top.bbox = np.array([999, 999, 999, 999], dtype=np.int64)
            return [b_top, b_low]

    root = FallbackRoot()
    install_reading_order(root)
    page = FakeLayoutRegion([FakeLayoutRegion([b_low, b_top])])
    ordered = root.sort_layout_parsing_blocks(page)
    assert [b.name for b in ordered] == ["top", "low"]
    assert [b.order_source for b in ordered] == ["xycut_fallback", "xycut_fallback"]
    assert b_top.bbox == [10.0, 20.0, 100.0, 60.0]

    # xycut 异常时稳定回退几何排序，不崩溃
    class BrokenSortRoot:
        def get_layout_parsing_objects(self, *args, **kwargs):
            return FakeLayoutRegion([])

        def sort_layout_parsing_blocks(self, page):
            raise RuntimeError("synthetic xycut failure")

    broken = BrokenSortRoot()
    install_reading_order(broken)
    b_second = FakeBlock("second", "text", [10, 120, 100, 160], rank=None)
    b_first = FakeBlock("first", "text", [10, 10, 100, 40], rank=None)
    recovered = broken.sort_layout_parsing_blocks(
        FakeLayoutRegion([FakeLayoutRegion([b_second, b_first])])
    )
    assert [b.name for b in recovered] == ["first", "second"]
    assert [b.order_source for b in recovered] == [
        "geometry_fallback",
        "geometry_fallback",
    ]


@pytest.mark.parametrize("raw_label", ["header_image", "footer_image"])
def test_v4_margin_image_is_preserved_without_ocr_text(raw_label):
    from vibeocr.runtime.recognition.core.pipelines.pipeline_pp_structure import (
        PPStructureV3Options,
        _recognize_pp_structure,
    )

    logo = object()
    block = SimpleNamespace(
        label=onnx.normalize_layout_label(raw_label),
        v4_raw_label=raw_label,
        content="",
        image={"img": logo},
        bbox=[0, 0, 40, 20],
    )
    pipeline = SimpleNamespace(predict=lambda **kw: [{"parsing_res_list": [block]}])
    service = SimpleNamespace(get_or_create_pipeline=lambda *a, **kw: pipeline)

    def save(image, *, name):
        assert image is logo
        return {"asset_id": "logo"}

    result = _recognize_pp_structure(
        service,
        image=None,
        options=PPStructureV3Options(),
        asset_sink=SimpleNamespace(save=save),
    )
    (entry,) = result.content_list
    assert entry["type"] == "image"
    assert entry["image"]["asset_id"] == "logo"
    assert entry["v4_raw_label"] == raw_label


def test_pp_structure_recognize_normalizes_v4_labels_projects_quad_and_order_source():
    import numpy as np
    from vibeocr.runtime.recognition.core.pipelines.pipeline_pp_structure import (
        PPStructureV3Options,
        _recognize_pp_structure,
    )
    from vibeocr.runtime.recognition.models.ocr_result_serializer import (
        ocr_result_to_payload,
    )

    blocks = [
        SimpleNamespace(
            label="vertical_text",
            bbox=np.array([0, 0, 10, 60], dtype=np.int64),
            v4_quad=(-20.0, 10.0, -10.0, 0.0, 10.0, 40.0, 5.0, 60.0),
            v4_polygon=(0.0, 50.0, 0.0, 20.0, 10.0, 40.0, 5.0, 60.0),
            content="竖排正文",
            order_index=1,
            order_source="pp_doclayout_v4",
            v4_order_rank=0,
            image=None,
        ),
        SimpleNamespace(
            label="display_formula",
            bbox=np.array([100, 40, 300, 90], dtype=np.int64),
            quad=np.array(
                [[100, 40], [300, 40], [300, 90], [100, 90]], dtype=np.float32
            ),
            content="E = mc^2",
            order_index=2,
            order_source="pp_doclayout_v4_column_guarded",
            v4_order_rank=1,
            image=None,
        ),
        SimpleNamespace(
            label="table",
            bbox=np.array([20, 220, 400, 380], dtype=np.int64),
            v4_quad=(20.0, 220.0, 400.0, 220.0, 400.0, 380.0, 20.0, 380.0),
            content="<table><tr><td>A</td><td>1</td></tr></table>",
            order_index=3,
            order_source="xycut_fallback",
            v4_order_rank=None,
            image=None,
        ),
        SimpleNamespace(
            label="footer",
            bbox=[10, 500, 300, 530],
            content="第 1 页",
            order_index=None,
            order_source="pp_doclayout_v4",
            v4_order_rank=3,
            image=None,
        ),
    ]

    class Pipeline:
        def predict(self, **_kwargs):
            return [{"parsing_res_list": blocks}]

    class Service:
        def get_or_create_pipeline(self, _name, options=None):
            return Pipeline()

    result = _recognize_pp_structure(
        Service(), image=None, options=PPStructureV3Options()
    )
    assert [b.label for b in result.text_blocks] == [
        "text",
        "formula",
        "table",
        "footer",
    ]
    assert [b.order for b in result.text_blocks] == [1, 2, 3, -1]
    assert result.text_blocks[0].bbox == (0.0, 20.0, 10.0, 60.0)
    assert result.text_blocks[0].polygon == (
        0.0,
        50.0,
        0.0,
        20.0,
        10.0,
        40.0,
        5.0,
        60.0,
    )
    assert result.text_blocks[1].polygon == (
        100.0,
        40.0,
        300.0,
        40.0,
        300.0,
        90.0,
        100.0,
        90.0,
    )
    assert result.text_blocks[2].polygon == (
        20.0,
        220.0,
        400.0,
        220.0,
        400.0,
        380.0,
        20.0,
        380.0,
    )
    assert result.text_blocks[3].polygon is None
    assert [c["order_source"] for c in result.content_list] == [
        "pp_doclayout_v4",
        "pp_doclayout_v4_column_guarded",
        "xycut_fallback",
        "pp_doclayout_v4",
    ]
    assert result.content_list[0]["v4_order_rank"] == 0
    assert result.content_list[1]["v4_order_rank"] == 1
    assert "v4_order_rank" not in result.content_list[2]
    assert "$$E = mc^2$$" in result.markdown_text

    # 确认序列化 wire 载荷无损保留 polygon 与 content_list[].order_source
    payload = ocr_result_to_payload(result)
    assert payload["text_blocks"][0]["polygon"] == [
        0.0,
        50.0,
        0.0,
        20.0,
        10.0,
        40.0,
        5.0,
        60.0,
    ]
    assert payload["content_list"][0]["order_source"] == "pp_doclayout_v4"
    assert payload["content_list"][2]["order_source"] == "xycut_fallback"
