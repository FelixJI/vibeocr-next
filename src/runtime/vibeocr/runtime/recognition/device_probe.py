"""Exercise the requested local provider before committing a device change."""

from __future__ import annotations

import os
import subprocess
import sys
from functools import lru_cache

_CPU_ONLY = 42


def _probe(device: str, ordinal: int | None, *, activation_only: bool = False) -> bool:
    try:
        probe = subprocess.run(
            [
                sys.executable,
                "-I",
                "-B",
                "-X",
                "utf8",
                "-m",
                "vibeocr.runtime.recognition.device_probe",
                device,
                str(ordinal) if ordinal is not None else "",
                "activation" if activation_only else "strict",
            ],
            creationflags=subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0,
            stdin=subprocess.DEVNULL,
            capture_output=True,
            text=True,
            encoding="utf-8",
            timeout=30,
        )
    except (OSError, subprocess.TimeoutExpired) as exc:
        raise ValueError(f"无法准备计算设备 {device}：{exc}") from exc
    if activation_only and probe.returncode == _CPU_ONLY:
        return False
    if probe.returncode:
        raise ValueError(f"无法准备计算设备 {device}：{probe.stderr[-1200:]}")
    return True


def prepare_device(device: str) -> None:
    from vibeocr.runtime.recognition.directml_devices import hardware_adapters

    adapters = hardware_adapters() if device in {"auto", "directml"} else []
    if device == "auto":
        device = "directml" if adapters else "cpu"
    if device == "directml" and not adapters:
        raise ValueError("没有可用的 DirectML 硬件适配器。")
    _probe(device, int(adapters[0]["device_id"]) if adapters else None)


@lru_cache(maxsize=8)
def directml_activated(ordinal: int, luid: bytes) -> bool:
    """Cache per adapter lifetime, not just the reusable DXGI ordinal."""
    return _probe("directml", ordinal, activation_only=True)


def _run(device: str, ordinal: int | None, *, checking_activation: bool) -> None:
    import numpy as np
    import onnx
    import onnxruntime as ort
    from onnx import helper
    from vibeocr.runtime.recognition.paddle_onnx import PROVIDERS

    provider = PROVIDERS[device]
    if provider not in ort.get_available_providers():
        raise ValueError(f"缺少执行提供程序 {provider}。")

    def tensor(name: str):
        return helper.make_tensor_value_info(name, onnx.TensorProto.FLOAT, [1, 2])

    graph = helper.make_graph(
        [helper.make_node("Add", ["a", "b"], ["sum"])],
        "device_probe",
        [tensor("a"), tensor("b")],
        [tensor("sum")],
    )
    model = helper.make_model(
        graph, opset_imports=[helper.make_opsetid("", 17)], ir_version=9
    )
    options = ort.SessionOptions()
    options.enable_mem_pattern = False
    options.execution_mode = ort.ExecutionMode.ORT_SEQUENTIAL
    # The activation query needs to observe ORT's CPU-only substitution.
    # Explicit device validation still forbids CPU operators.
    if device == "directml" and not checking_activation:
        options.add_session_config_entry("session.disable_cpu_ep_fallback", "1")
    session = ort.InferenceSession(
        model.SerializeToString(),
        sess_options=options,
        providers=[(provider, {"device_id": str(ordinal)})]
        if device == "directml"
        else [provider],
    )
    actual_providers = session.get_providers()
    if checking_activation and actual_providers == ["CPUExecutionProvider"]:
        raise SystemExit(_CPU_ONLY)
    if actual_providers[0] != provider:
        raise ValueError(f"{provider} 未生效。")
    session.disable_fallback()
    values = np.array([[1.0, 2.0]], dtype=np.float32)
    actual = session.run(["sum"], {"a": values, "b": values})[0]
    if not np.array_equal(actual, values * 2):
        raise ValueError(f"{provider} 计算结果异常。")


if __name__ == "__main__":
    if len(sys.argv) == 2:
        prepare_device(sys.argv[1])
    else:
        _run(
            sys.argv[1],
            int(sys.argv[2]) if sys.argv[2] else None,
            checking_activation=sys.argv[3] == "activation",
        )
