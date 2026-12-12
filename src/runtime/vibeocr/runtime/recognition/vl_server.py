"""Managed Windows llama-server for local PaddleOCR-VL region recognition."""

from __future__ import annotations

import base64
import ctypes
import http.client
import importlib.util
import json
import os
import re
import secrets
import socket
import subprocess
import sys
import threading
import time
from collections.abc import Callable
from ctypes import wintypes
from pathlib import Path

from vibeocr.runtime.environments.document_models import document_models
from vibeocr.runtime.processes.utils.job_object import CREATE_SUSPENDED, JobObjectGuard

_HOST = "127.0.0.1"
_MODEL_ALIAS = "vl-region"
_START_TIMEOUT = 120.0
_REQUEST_TIMEOUT = 180.0
_PROBE_TIMEOUT = 10.0
_STOP_TIMEOUT = 5.0
_POLL_INTERVAL = 0.05
_MAX_RESPONSE_BYTES = 256 * 1024
_DEVICE_ARGS = {
    "cpu": ("--device", "none", "--no-mmproj-offload", "-ngl", "0"),
    "vulkan": ("--device", "Vulkan0", "--mmproj-device", "Vulkan0", "-ngl", "99"),
}


def _server_executable() -> Path:
    spec = importlib.util.find_spec("mineru_llama_cpp")
    if spec is not None and spec.origin is not None:
        executable = Path(spec.origin).resolve().parent / "bin" / "llama-server.exe"
        if executable.is_file():
            return executable
    raise RuntimeError("PaddleOCR-VL llama-server is unavailable in this runtime")


def server_available() -> bool:
    """Check for the bundled executable without spawning a process."""
    if sys.platform != "win32":
        return False
    try:
        _server_executable()
    except (OSError, RuntimeError):
        return False
    return True


def _native_environment() -> dict[str, str]:
    return {
        key: value
        for key, value in os.environ.items()
        if not key.upper().startswith(("LLAMA_", "GGML_"))
    }


class _NativeProcess:
    def __init__(self) -> None:
        self.guard = JobObjectGuard(allow_breakaway=False)
        self.process: subprocess.Popen[bytes] | None = None
        self._assigned = False

    def start(
        self,
        executable: Path,
        args: list[str],
        env: dict[str, str],
        *,
        capture: bool = False,
    ) -> subprocess.Popen[bytes]:
        self.process = subprocess.Popen(
            [str(executable), *args],
            cwd=executable.parent,
            env=env,
            stdin=subprocess.DEVNULL,
            stdout=subprocess.PIPE if capture else subprocess.DEVNULL,
            stderr=subprocess.STDOUT if capture else subprocess.DEVNULL,
            creationflags=subprocess.CREATE_NO_WINDOW | CREATE_SUSPENDED,
        )
        if not self.guard.assign_from_popen(self.process, suspended=True):
            raise RuntimeError(
                "PaddleOCR-VL process ownership could not be established"
            )
        self._assigned = True
        return self.process

    def stop(self) -> None:
        deadline = time.monotonic() + _STOP_TIMEOUT
        process = self.process
        if process is not None:
            # Capture the waitable handles before termination. Killing the
            # root separately can race Job accounting and leave descendants
            # running while the root consumes the entire shutdown budget.
            if self._assigned:
                self.guard.terminate_and_wait(timeout=_STOP_TIMEOUT)
            elif process.poll() is None:
                # Assignment failed with the root still suspended.
                process.kill()
            process.wait(timeout=max(0.0, deadline - time.monotonic()))
            if process.stdout is not None:
                process.stdout.close()
        self.guard.close()
        self.process = None


def vulkan_available(*, check_active: Callable[[], None] | None = None) -> bool:
    """Probe the installed binary without loading models or altering MinerU."""
    if sys.platform != "win32":
        return False
    native = _NativeProcess()
    try:
        try:
            process = native.start(
                _server_executable(),
                ["--list-devices"],
                _native_environment(),
                capture=True,
            )
            deadline = time.monotonic() + _PROBE_TIMEOUT
            while True:
                if check_active is not None:
                    check_active()
                remaining = deadline - time.monotonic()
                if remaining <= 0:
                    return False
                try:
                    output, _ = process.communicate(
                        timeout=min(_POLL_INTERVAL, remaining)
                        if check_active is not None
                        else remaining
                    )
                    break
                except subprocess.TimeoutExpired:
                    continue
            available = process.returncode == 0 and bool(
                re.search(rb"^\s*Vulkan0\s*:", output, re.MULTILINE)
            )
        finally:
            native.stop()
    except (OSError, RuntimeError, subprocess.SubprocessError):
        # KILL_ON_JOB_CLOSE also protects the one-shot probe if waiting failed.
        native.guard.close()
        return False
    return available


class _TcpOwnerRow(ctypes.Structure):
    _fields_ = [
        ("state", wintypes.DWORD),
        ("local_address", wintypes.DWORD),
        ("local_port", wintypes.DWORD),
        ("remote_address", wintypes.DWORD),
        ("remote_port", wintypes.DWORD),
        ("pid", wintypes.DWORD),
    ]


def _connection_owned_by(sock: socket.socket, pid: int) -> bool:
    # Match the server side of this established socket. Checking a listener's
    # owner before connecting would leave a window for another process to bind.
    get_table = ctypes.WinDLL("iphlpapi").GetExtendedTcpTable
    get_table.argtypes = [
        ctypes.c_void_p,
        ctypes.POINTER(wintypes.DWORD),
        wintypes.BOOL,
        wintypes.ULONG,
        ctypes.c_int,
        wintypes.ULONG,
    ]
    get_table.restype = wintypes.DWORD
    table_class = 4  # TCP_TABLE_OWNER_PID_CONNECTIONS
    insufficient_buffer = 122
    size = wintypes.DWORD()
    result = get_table(None, ctypes.byref(size), False, socket.AF_INET, table_class, 0)
    table = None
    # Connections elsewhere on the machine can grow the table between calls.
    for _ in range(4):
        if result != insufficient_buffer:
            break
        table = ctypes.create_string_buffer(size.value)
        result = get_table(
            table, ctypes.byref(size), False, socket.AF_INET, table_class, 0
        )
    if result != 0 or table is None:
        raise RuntimeError(
            "PaddleOCR-VL could not verify the loopback connection owner"
        )

    client_port = sock.getsockname()[1]
    server_port = sock.getpeername()[1]
    loopback = int.from_bytes(socket.inet_aton(_HOST), byteorder=sys.byteorder)
    count = wintypes.DWORD.from_buffer(table).value
    rows = (_TcpOwnerRow * count).from_buffer(table, ctypes.sizeof(wintypes.DWORD))
    return any(
        row.pid == pid
        and row.state == 5  # MIB_TCP_STATE_ESTAB
        and row.local_address == loopback
        and row.remote_address == loopback
        and socket.ntohs(row.local_port & 0xFFFF) == server_port
        and socket.ntohs(row.remote_port & 0xFFFF) == client_port
        for row in rows
    )


def _free_port() -> int:
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as sock:
        sock.bind((_HOST, 0))
        return sock.getsockname()[1]


def _check_cancelled(cancelled: Callable[[], bool]) -> None:
    if cancelled():
        raise InterruptedError("PaddleOCR-VL request cancelled")


def _http_exchange(
    pid: int,
    port: int,
    key: str,
    deadline: float,
    cancelled: Callable[[], bool],
    *,
    payload: bytes | None = None,
) -> tuple[int, bytes]:
    _check_cancelled(cancelled)
    remaining = deadline - time.monotonic()
    if remaining <= 0:
        raise TimeoutError
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as sock:
        sock.settimeout(min(remaining, 0.25))
        sock.connect((_HOST, port))
        if not _connection_owned_by(sock, pid):
            raise RuntimeError(
                "PaddleOCR-VL loopback connection belongs to another process"
            )
        _check_cancelled(cancelled)
        remaining = deadline - time.monotonic()
        if remaining <= 0:
            raise TimeoutError
        sock.settimeout(remaining)
        # http.client sends through this verified connection, without an implicit
        # reconnect, a proxy or redirect handling.
        connection = http.client.HTTPConnection(_HOST, port)
        connection.sock = sock
        connection.auto_open = 0
        connection.set_debuglevel(0)
        done = threading.Event()
        outcome: tuple[int, bytes] | None = None
        error: Exception | None = None

        def exchange() -> None:
            nonlocal outcome, error
            headers = {"Connection": "close", "Authorization": f"Bearer {key}"}
            if payload is not None:
                headers["Content-Type"] = "application/json"
            try:
                connection.request(
                    "POST" if payload is not None else "GET",
                    "/v1/chat/completions" if payload is not None else "/health",
                    body=payload,
                    headers=headers,
                )
                with connection.getresponse() as response:
                    body = response.read(_MAX_RESPONSE_BYTES + 1)
                    if len(body) > _MAX_RESPONSE_BYTES or response.length not in (
                        0,
                        None,
                    ):
                        raise RuntimeError("Invalid PaddleOCR-VL response size")
                    outcome = response.status, body
            except Exception as exc:
                error = exc
            finally:
                done.set()

        worker = threading.Thread(target=exchange, daemon=True)
        worker.start()
        try:
            while True:
                _check_cancelled(cancelled)
                remaining = deadline - time.monotonic()
                if remaining <= 0:
                    raise TimeoutError
                if done.wait(min(remaining, _POLL_INTERVAL)):
                    _check_cancelled(cancelled)
                    if time.monotonic() >= deadline:
                        raise TimeoutError
                    if error is not None:
                        raise error
                    if outcome is None:
                        raise RuntimeError("PaddleOCR-VL produced no response")
                    return outcome
        finally:
            if not done.is_set():
                try:
                    sock.shutdown(socket.SHUT_RDWR)
                except OSError:
                    pass  # The peer or the HTTP reader may have already disconnected.
            worker.join(timeout=0.25)


def _response_text(body: bytes) -> str:
    data = json.loads(body)
    choices = (
        data.get("choices") if isinstance(data, dict) and "error" not in data else None
    )
    if not isinstance(choices, list) or len(choices) != 1:
        raise RuntimeError("Invalid PaddleOCR-VL completion")
    choice = choices[0]
    if not isinstance(choice, dict) or choice.get("finish_reason") != "stop":
        raise RuntimeError("PaddleOCR-VL completion did not finish")
    message = choice.get("message")
    content = message.get("content") if isinstance(message, dict) else None
    if not isinstance(content, str):
        raise RuntimeError("Invalid PaddleOCR-VL completion content")
    return content


class VLServer:
    """One owned server used by a serialized recognition consumer."""

    def __init__(self) -> None:
        self._native: _NativeProcess | None = None
        self._selection: tuple[Path, str] | None = None
        self._port = 0
        self._key = ""

    @property
    def running(self) -> bool:
        process = self._native.process if self._native is not None else None
        return (
            self._selection is not None
            and process is not None
            and process.poll() is None
        )

    def start(
        self, model_dir: Path, device: str, cancelled: Callable[[], bool]
    ) -> None:
        _check_cancelled(cancelled)
        if sys.platform != "win32" or device not in _DEVICE_ARGS:
            raise RuntimeError("PaddleOCR-VL device is unsupported")
        selection = (model_dir.resolve(), device)
        if self.running and self._selection == selection:
            return
        self.stop()
        model_path, projector_path, template_path = document_models(
            "region", "huggingface"
        )[0].required_paths
        model = selection[0] / model_path
        projector = selection[0] / projector_path
        template = selection[0] / template_path
        if not model.is_file() or not projector.is_file() or not template.is_file():
            raise RuntimeError("PaddleOCR-VL model files are unavailable")

        try:
            executable = _server_executable()
            port = _free_port()
            key = secrets.token_urlsafe(32)
            self._native = _NativeProcess()
            process = self._native.start(
                executable,
                [
                    "-m",
                    str(model),
                    "--mmproj",
                    str(projector),
                    "--jinja",
                    "--chat-template-file",
                    str(template),
                    "--host",
                    _HOST,
                    "--port",
                    str(port),
                    "--offline",
                    "--no-webui",
                    "--parallel",
                    "1",
                    "-c",
                    "4096",
                    "--image-min-tokens",
                    "64",
                    "--image-max-tokens",
                    "1024",
                    "--threads",
                    "6",
                    "--alias",
                    _MODEL_ALIAS,
                    *_DEVICE_ARGS[device],
                ],
                dict(_native_environment(), LLAMA_API_KEY=key),
            )
            deadline = time.monotonic() + _START_TIMEOUT
            while time.monotonic() < deadline:
                _check_cancelled(cancelled)
                if process.poll() is not None:
                    raise RuntimeError("PaddleOCR-VL process exited before readiness")
                try:
                    status, _ = _http_exchange(
                        process.pid,
                        port,
                        key,
                        min(deadline, time.monotonic() + 0.5),
                        cancelled,
                    )
                except (ConnectionRefusedError, ConnectionResetError, TimeoutError):
                    status = 503
                if status == 200:
                    self._port = port
                    self._key = key
                    self._selection = selection
                    return
                if status != 503:
                    raise RuntimeError("PaddleOCR-VL readiness check failed")
                time.sleep(_POLL_INTERVAL)
            raise RuntimeError("PaddleOCR-VL start timed out")
        except InterruptedError:
            self.stop()
            raise
        except (OSError, http.client.HTTPException, subprocess.SubprocessError):
            self.stop()
            raise RuntimeError("PaddleOCR-VL server could not start") from None
        except RuntimeError:
            self.stop()
            raise

    def recognize(
        self, png: bytes, prompt: str, max_tokens: int, cancelled: Callable[[], bool]
    ) -> str:
        _check_cancelled(cancelled)
        process = self._native.process if self._native is not None else None
        if process is None or not self.running:
            self.stop()
            raise RuntimeError("PaddleOCR-VL server is unavailable")
        if max_tokens < 1:
            raise RuntimeError("PaddleOCR-VL requires a positive token budget")
        image_url = "data:image/png;base64," + base64.b64encode(png).decode("ascii")
        payload = json.dumps(
            {
                "model": _MODEL_ALIAS,
                "messages": [
                    {
                        "role": "user",
                        "content": [
                            {"type": "image_url", "image_url": {"url": image_url}},
                            {"type": "text", "text": prompt},
                        ],
                    }
                ],
                "temperature": 0,
                "max_tokens": max_tokens,
                "stream": False,
            }
        ).encode()
        try:
            status, body = _http_exchange(
                process.pid,
                self._port,
                self._key,
                time.monotonic() + _REQUEST_TIMEOUT,
                cancelled,
                payload=payload,
            )
            if status != 200:
                raise RuntimeError("PaddleOCR-VL request failed")
            return _response_text(body)
        except InterruptedError:
            # Closing the request socket aborts this call; the lease owner decides
            # whether other consumers still need the process.
            raise
        except TimeoutError:
            self.stop()
            raise RuntimeError("PaddleOCR-VL request timed out") from None
        except (OSError, http.client.HTTPException, ValueError):
            self.stop()
            raise RuntimeError("Invalid or interrupted PaddleOCR-VL response") from None
        except RuntimeError:
            self.stop()
            raise

    def stop(self) -> None:
        self._selection = None
        self._key = ""
        self._port = 0
        if self._native is not None:
            try:
                self._native.stop()
            except (OSError, subprocess.SubprocessError) as exc:
                raise RuntimeError(
                    f"PaddleOCR-VL process did not stop ({type(exc).__name__})"
                ) from exc
            self._native = None
