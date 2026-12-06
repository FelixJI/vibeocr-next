"""随包 MinerU SDK 配置面合同：真实包行为与本仓直接入口一致。"""

from __future__ import annotations

import json
import os
import subprocess
import sys
from pathlib import Path

import yaml
from vibeocr.runtime.recognition.mineru_service import MinerUService

_CHILD = """
import json, os
from pathlib import Path
from vibeocr.runtime.environments.model_cache import prepare_mineru
root = prepare_mineru('basic')
assert root == Path(os.environ['MINERU_HOME']) / 'models', root
print(json.dumps({'root': str(root)}))
"""


def test_prepare_mineru_local_source_runs_in_locked_sdk(tmp_path: Path) -> None:
    """真实行为回归：source=local 时 prepare_mineru 直接返回声明本地模型根。

    旧实现 ``from mineru.config import config`` 在锁定包中 ImportError，本
    子进程会以非零退出；不做任何上游 API mock，无网络与模型下载。
    """
    home = tmp_path / "mineru-home"
    home.mkdir(parents=True, exist_ok=True)
    (home / "config.yaml").write_text("model:\n  source: local\n", encoding="utf-8")
    env = os.environ.copy()
    env.pop("PYTHONPATH", None)
    env["MINERU_HOME"] = str(home)
    env["MINERU_CONFIG"] = str(home / "config.yaml")
    env["MINERU_MODEL_SOURCE"] = "local"
    result = subprocess.run(
        [sys.executable, "-I", "-B", "-c", _CHILD],
        capture_output=True,
        text=True,
        env=env,
        cwd=str(tmp_path),
        creationflags=subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0,
        timeout=120,
    )
    assert result.returncode == 0, result.stderr
    assert json.loads(result.stdout)["root"] == str(home / "models")


def test_managed_device_env_binds_locked_config_surface(
    tmp_path: Path, monkeypatch
) -> None:
    """F3：MINERU_MODEL_ONNX_DEVICE（cpu/gpu）经真实 load_config 生效且
    来源为 env；仅投射 child env，不回写 Config 文件。"""
    from mineru.config import load_config

    home = tmp_path / "home"
    home.mkdir()
    config = home / "config.yaml"
    original = "model:\n  onnx_device: auto\n"
    config.write_text(original, encoding="utf-8")
    monkeypatch.setenv("MINERU_HOME", str(home))
    monkeypatch.setenv("MINERU_CONFIG", str(config))
    for projected, expected in (("cpu", "cpu"), ("gpu", "gpu")):
        monkeypatch.setenv("MINERU_MODEL_ONNX_DEVICE", projected)
        loaded = load_config()
        assert loaded.config.model.onnx_device == expected
        assert loaded.sources[("model", "onnx_device")] == "env"
    monkeypatch.delenv("MINERU_MODEL_ONNX_DEVICE")
    loaded = load_config()
    assert loaded.config.model.onnx_device == "auto"
    assert config.read_text(encoding="utf-8") == original


def test_local_environment_config_validates_under_locked_schema(
    tmp_path: Path, monkeypatch
) -> None:
    """_local_environment 生成的 yaml 必须通过真实 Config 校验并保留意图。

    旧顶层 ``vlm`` 写法会被 ``Config`` 静默忽略，``model.vlm.engine``
    退回 ``auto``。
    """
    from mineru.config import Config

    monkeypatch.setenv("MINERU_HOME", str(tmp_path / "mineru-home"))
    monkeypatch.delenv("MINERU_CONFIG", raising=False)
    env = MinerUService._local_environment()
    data = yaml.safe_load(Path(env["MINERU_CONFIG"]).read_text(encoding="utf-8"))
    assert "vlm" not in data
    config = Config(**data)
    assert config.model.small_backend == "onnx"
    assert config.model.vlm.engine == "llama-cpp"


def test_local_flash_disables_pdf_layout_model_for_existing_config(
    tmp_path: Path, monkeypatch
) -> None:
    from mineru.config import load_config

    config_path = tmp_path / "custom.yaml"
    original = "flash:\n  layout_confidence_threshold: 0.9\n"
    config_path.write_text(original, encoding="utf-8")
    monkeypatch.setenv("MINERU_HOME", str(tmp_path))
    monkeypatch.setenv("MINERU_CONFIG", str(config_path))

    env = MinerUService._local_environment()
    key = "MINERU_FLASH_LAYOUT_CONFIDENCE_THRESHOLD"
    monkeypatch.setenv(key, env[key])
    loaded = load_config()

    assert loaded.config.flash.layout_confidence_threshold == 0
    assert loaded.sources[("flash", "layout_confidence_threshold")] == "env"
    assert config_path.read_text(encoding="utf-8") == original
