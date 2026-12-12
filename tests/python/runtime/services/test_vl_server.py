from __future__ import annotations

import os
import socket
import subprocess
import sys
import time
from collections.abc import Iterator
from pathlib import Path

import pytest
from vibeocr.runtime.environments.document_models import document_models
from vibeocr.runtime.recognition import vl_server

pytestmark = pytest.mark.skipif(sys.platform != "win32", reason="Windows native server")

_FAKE_SERVER = """
import http.server
import json
import os
import sys
from pathlib import Path


class Handler(http.server.BaseHTTPRequestHandler):
    def do_GET(self):
        assert self.path == "/health"
        assert self.headers["Authorization"] == "Bearer " + os.environ["LLAMA_API_KEY"]
        loading_file = os.environ.get("VIBEOCR_TEST_VL_LOADING")
        if loading_file:
            Path(loading_file).touch()
        status = 503 if loading_file else 200
        self.send_response(status)
        self.send_header("Content-Length", "0")
        self.end_headers()

    def do_POST(self):
        assert self.path == "/v1/chat/completions"
        assert self.headers["Authorization"] == "Bearer " + os.environ["LLAMA_API_KEY"]
        assert self.headers["Content-Type"] == "application/json"
        request = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        assert request["model"] == "vl-region"
        assert request["temperature"] == 0
        assert request["max_tokens"] == 64
        assert request["stream"] is False
        [message] = request["messages"]
        assert message["role"] == "user"
        image, prompt = message["content"]
        assert image == {
            "type": "image_url",
            "image_url": {"url": "data:image/png;base64,c3ludGhldGlj"},
        }
        assert prompt["type"] == "text"
        instruction = prompt["text"]
        if instruction == "upstream-error":
            self.send_error(500, "test detail that must stay local")
            return
        result = json.dumps({
            "choices": [{
                "message": {"content": "合成 OCR 文本"},
                "finish_reason": "length" if instruction == "token-limit" else "stop",
            }]
        }).encode()
        self.send_response(200)
        if instruction == "short-http-body":
            self.send_header("Content-Length", str(len(result) + 1))
        else:
            self.send_header("Content-Length", str(len(result)))
        self.end_headers()
        if instruction == "stall":
            self.wfile.write(result[:1])
            self.wfile.flush()
            Path(os.environ["VIBEOCR_TEST_VL_STALLED"]).touch()
            self.connection.settimeout(60)
            assert self.connection.recv(1) == b""
        else:
            self.wfile.write(result)


with http.server.HTTPServer(("127.0.0.1", int(sys.argv[1])), Handler) as server:
    server.serve_forever()
"""


@pytest.fixture
def local_server(
    monkeypatch: pytest.MonkeyPatch, tmp_path: Path
) -> Iterator[
    tuple[vl_server.VLServer, Path, list[list[str]], list[subprocess.Popen[bytes]]]
]:
    arguments: list[list[str]] = []
    processes: list[subprocess.Popen[bytes]] = []
    start = vl_server._NativeProcess.start
    monkeypatch.setattr(
        vl_server, "_server_executable", lambda: Path("llama-server.exe")
    )
    monkeypatch.setenv("LLAMA_ARG_HOST", "0.0.0.0")
    monkeypatch.setenv("LLAMA_API_KEY", "inherited-completion-key")
    monkeypatch.setenv("GGML_VK_VISIBLE_DEVICES", "9")
    monkeypatch.setenv("VIBEOCR_TEST_VL_STALLED", str(tmp_path / "request-stalled"))

    def start_fixture(
        native: vl_server._NativeProcess,
        executable: Path,
        args: list[str],
        env: dict[str, str],
    ) -> subprocess.Popen[bytes]:
        assert executable == Path("llama-server.exe")
        assert not any(
            key in env for key in ("LLAMA_ARG_HOST", "GGML_VK_VISIBLE_DEVICES")
        )
        assert env["LLAMA_API_KEY"] != os.environ["LLAMA_API_KEY"]
        assert env["LLAMA_API_KEY"] not in args
        arguments.append(args)
        port = args[args.index("--port") + 1]
        process = start(
            native,
            Path(sys.base_prefix) / "python.exe",
            ["-c", _FAKE_SERVER, port],
            env,
        )
        processes.append(process)
        return process

    monkeypatch.setattr(vl_server._NativeProcess, "start", start_fixture)
    # The test owns only synthetic paths; the fake service never opens model files.
    model_name, projector_name, template_name = document_models(
        "region", "huggingface"
    )[0].required_paths
    (tmp_path / model_name).touch()
    (tmp_path / projector_name).touch()
    (tmp_path / template_name).touch()
    server = vl_server.VLServer()
    try:
        yield server, tmp_path, arguments, processes
    finally:
        server.stop()


def test_managed_server_reuses_same_selection_and_restarts_for_device_change(
    local_server: tuple[
        vl_server.VLServer, Path, list[list[str]], list[subprocess.Popen[bytes]]
    ],
) -> None:
    server, models, arguments, processes = local_server
    server.start(models, "cpu", lambda: False)
    assert server.running
    assert arguments[0][arguments[0].index("--chat-template-file") + 1] == str(
        models / "chat_template.jinja"
    )
    assert arguments[0][-5:] == ["--device", "none", "--no-mmproj-offload", "-ngl", "0"]
    assert server.recognize(b"synthetic", "read", 64, lambda: False) == "合成 OCR 文本"
    server.start(models, "cpu", lambda: False)
    assert len(processes) == 1
    server.start(models, "vulkan", lambda: False)
    assert processes[0].poll() is not None
    assert arguments[1][-6:] == [
        "--device",
        "Vulkan0",
        "--mmproj-device",
        "Vulkan0",
        "-ngl",
        "99",
    ]
    assert server.recognize(b"synthetic", "read", 64, lambda: False) == "合成 OCR 文本"
    server.stop()
    assert processes[1].poll() is not None
    assert not server.running


def test_port_owned_by_another_process_gets_no_request_bytes() -> None:
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as listener:
        listener.bind(("127.0.0.1", 0))
        listener.listen()
        listener.settimeout(2)
        # The listener belongs to the test process, never to PID 0.
        with pytest.raises(RuntimeError, match="another process"):
            vl_server._http_exchange(
                0,
                listener.getsockname()[1],
                "synthetic-test-key",
                time.monotonic() + 2,
                lambda: False,
                payload=b"synthetic-image",
            )
        peer, _ = listener.accept()
        with peer:
            peer.settimeout(2)
            assert peer.recv(1) == b""


@pytest.mark.parametrize(
    "instruction", ["short-http-body", "token-limit", "upstream-error"]
)
def test_incomplete_or_failed_completion_is_rejected_and_stopped(
    local_server: tuple[
        vl_server.VLServer, Path, list[list[str]], list[subprocess.Popen[bytes]]
    ],
    instruction: str,
) -> None:
    server, models, _, processes = local_server
    server.start(models, "cpu", lambda: False)
    with pytest.raises(RuntimeError) as raised:
        server.recognize(b"synthetic", instruction, 64, lambda: False)
    assert "test detail" not in str(raised.value)
    assert processes[0].poll() is not None
    assert not server.running


def test_in_flight_cancellation_closes_connection_and_keeps_process(
    local_server: tuple[
        vl_server.VLServer, Path, list[list[str]], list[subprocess.Popen[bytes]]
    ],
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    server, models, _, processes = local_server
    monkeypatch.setattr(vl_server, "_REQUEST_TIMEOUT", 3)
    server.start(models, "cpu", lambda: False)
    with pytest.raises(InterruptedError):
        server.recognize(
            b"synthetic", "stall", 64, (models / "request-stalled").is_file
        )
    assert processes[0].poll() is None
    assert server.running
    # The single-threaded fixture accepts another request once the cancelled
    # connection is closed. The process's identity is unchanged.
    assert server.recognize(b"synthetic", "read", 64, lambda: False) == "合成 OCR 文本"
    assert len(processes) == 1


def test_incomplete_http_body_observes_total_deadline(
    local_server: tuple[
        vl_server.VLServer, Path, list[list[str]], list[subprocess.Popen[bytes]]
    ],
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    server, models, _, processes = local_server
    monkeypatch.setattr(vl_server, "_REQUEST_TIMEOUT", 0.25)
    server.start(models, "cpu", lambda: False)
    with pytest.raises(RuntimeError, match="timed out"):
        server.recognize(b"synthetic", "stall", 64, lambda: False)
    assert processes[0].poll() is not None
    assert not server.running


def test_startup_cancellation_terminates_loading_process(
    local_server: tuple[
        vl_server.VLServer, Path, list[list[str]], list[subprocess.Popen[bytes]]
    ],
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    server, models, _, processes = local_server
    loading_file = models / "readiness-requested"
    monkeypatch.setenv("VIBEOCR_TEST_VL_LOADING", str(loading_file))
    monkeypatch.setattr(vl_server, "_START_TIMEOUT", 10)
    with pytest.raises(InterruptedError):
        server.start(models, "cpu", loading_file.is_file)
    assert processes[0].poll() is not None
    assert not server.running


@pytest.mark.parametrize(
    ("device", "available"), [("Vulkan0", True), ("Vulkan1", False)]
)
def test_vulkan_probe_uses_only_the_native_device_list(
    monkeypatch: pytest.MonkeyPatch, device: str, available: bool
) -> None:
    start = vl_server._NativeProcess.start
    monkeypatch.setattr(
        vl_server, "_server_executable", lambda: Path("llama-server.exe")
    )

    def probe(
        native: vl_server._NativeProcess,
        executable: Path,
        args: list[str],
        env: dict[str, str],
        *,
        capture: bool = False,
    ) -> subprocess.Popen[bytes]:
        assert args == ["--list-devices"]
        assert capture
        return start(
            native,
            Path(sys.base_prefix) / "python.exe",
            ["-c", f"print('Available devices:'); print('  {device}: Test device')"],
            env,
            capture=True,
        )

    monkeypatch.setattr(vl_server._NativeProcess, "start", probe)
    assert vl_server.vulkan_available() == available


def test_cancel_vulkan_probe_reaps_the_owned_process(monkeypatch):
    start = vl_server._NativeProcess.start
    monkeypatch.setattr(
        vl_server, "_server_executable", lambda: Path("llama-server.exe")
    )
    processes = []

    def slow_probe(native, executable, args, env, *, capture):
        process = start(
            native,
            Path(sys.base_prefix) / "python.exe",
            ["-c", "import time; time.sleep(60)"],
            env,
            capture=capture,
        )
        processes.append(process)
        return process

    def cancelled():
        raise ValueError("cancelled")

    monkeypatch.setattr(vl_server._NativeProcess, "start", slow_probe)
    with pytest.raises(ValueError, match="cancelled"):
        vl_server.vulkan_available(check_active=cancelled)
    assert len(processes) == 1 and processes[0].poll() is not None


def test_catalog_recovers_from_transient_vulkan_failure(monkeypatch):
    from vibeocr.runtime.recognition import recognition_modes as modes

    clock = iter((0, 1, 70, 71))
    probes = iter((False, True))
    monkeypatch.setattr(modes, "_probe_result", None)
    from types import SimpleNamespace

    monkeypatch.setattr(modes, "time", SimpleNamespace(monotonic=lambda: next(clock)))
    monkeypatch.setattr(vl_server, "vulkan_available", lambda: next(probes))
    assert not modes._catalog_has_vulkan()
    assert not modes._catalog_has_vulkan()
    assert modes._catalog_has_vulkan()
