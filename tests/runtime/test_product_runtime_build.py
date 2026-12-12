from importlib.resources import files
from pathlib import Path


def _internal_runtime_script() -> str:
    return (
        Path(__file__).resolve().parents[2] / "scripts/build_internal_runtime.ps1"
    ).read_text(encoding="utf-8")


def test_product_build_stages_the_prebuilt_tree_without_downloading_models():
    script = _internal_runtime_script()
    # 保留解释器、原生库、锁与 source 绑定：整树随包，零解包。
    assert "--runtime-env-tree" in script and "--runtime-env-manifest" in script
    assert "runtime-installer" not in script
    assert (files("vibeocr.runtime.environments") / "paddle_onnx_models.json").is_file()


def test_product_build_never_generates_or_bundles_a_model_pack():
    # 产品构建完全不下载模型权重；旧模型包 profile 与 manifest 参数已移除。
    script = _internal_runtime_script()
    for removed in ("--paddle-model-pack", "paddle-onnx-models", "paddle-models"):
        assert removed not in script
    assert "prebuilt-runtime-env" in script
