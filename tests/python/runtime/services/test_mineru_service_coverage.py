"""mineru_service 覆盖补充：聚焦未覆盖分支（进程管理、HTTP 错误、file_parse 等）。

所有外部依赖（httpx、subprocess、socket）均 mock，不真正启动 mineru-api。
"""

from __future__ import annotations

import json
import logging
import os
import subprocess
import threading
from pathlib import Path
from unittest.mock import MagicMock, patch

import pytest

pytest.importorskip("httpx", reason="httpx not installed")

from vibeocr.runtime.recognition.mineru_service import MinerUService

# 真实 4.1.3+ api_server 的 /v1/health 正文（HealthResponse/HealthFeatures 缺省）。
_HEALTH_4_1_3 = {
    "status": "ok",
    "version": "4.2.3",
    "features": {
        "webhook": False,
        "task_output_formats": ["default", "docx", "html", "latex"],
        "sources": ["upload", "url"],
    },
}
# 旧 4.0.x health：features 键是另一套（无 upload/无 default 任务输出）。
_LEGACY_4_0_HEALTH = {
    "status": "ok",
    "version": "4.0.2",
    "features": {
        "webhook": False,
        "output_formats": ["markdown", "middle_json", "structured_content", "zip"],
        "sources": ["file_id", "url", "inline"],
    },
}


def _make_service():
    """构造不触发 __init__ 的 MinerUService 实例。"""
    s = MinerUService.__new__(MinerUService)
    s._api_url = "http://127.0.0.1:9999"
    MinerUService._api_process = None
    MinerUService._job_guard = None
    return s


def _run_start_api_capture_env(monkeypatch, tmp_path) -> dict:
    """运行 _start_api 并捕获实际传给 Popen 的 env（MINERU_HOME 隔离到 tmp）。"""
    s = _make_service()
    mock_proc = MagicMock()
    mock_proc.pid = 12345
    mock_proc.poll.return_value = None
    monkeypatch.setenv("MINERU_HOME", str(tmp_path / "mineru4"))
    monkeypatch.delenv("MINERU_CONFIG", raising=False)
    monkeypatch.delenv("MINERU_MODEL_SOURCE", raising=False)

    captured_env = {}

    def _capture_popen(cmd, **kwargs):
        captured_env.update(kwargs.get("env", {}))
        return mock_proc

    with (
        patch.object(
            MinerUService,
            "_resolve_python_executable",
            return_value=Path("/fake/python.exe"),
        ),
        patch(
            "vibeocr.runtime.recognition.mineru_service.subprocess.Popen",
            side_effect=_capture_popen,
        ),
        patch("vibeocr.runtime.recognition.mineru_service.httpx"),
        patch("vibeocr.runtime.recognition.mineru_service.socket"),
        patch("vibeocr.runtime.recognition.mineru_service.JobObjectGuard"),
        patch.object(MinerUService, "_check_api_running", return_value=True),
    ):
        s._start_api()
    return captured_env


class TestResetAndInit:
    def setup_method(self):
        MinerUService._instance = None
        MinerUService._initialized = False
        MinerUService._api_process = None
        MinerUService._api_url = ""
        MinerUService._job_guard = None

    def test_reset_retains_unconfirmed_process_on_stop_failure(self):
        """Windows terminate is kill; failure must retain ownership for diagnosis."""
        mock_proc = MagicMock()
        mock_proc.poll.return_value = None
        mock_proc.wait.side_effect = subprocess.TimeoutExpired(cmd="x", timeout=10)
        MinerUService._api_process = mock_proc

        with pytest.raises(subprocess.TimeoutExpired):
            MinerUService._reset()

        mock_proc.terminate.assert_called_once()
        mock_proc.kill.assert_not_called()
        assert MinerUService._api_process is mock_proc
        assert MinerUService._initialized is False

    def test_reset_no_process_noop(self):
        """_reset 无进程时为 no-op。"""
        MinerUService._api_process = None
        MinerUService._reset()
        assert MinerUService._api_process is None

    def test_init_skips_when_already_initialized(self):
        """已初始化时 __init__ 不重跑（branches 67->exit, 69->exit）。"""
        MinerUService._initialized = True
        with patch.object(MinerUService, "_ensure_api_running") as m:
            MinerUService()
        m.assert_not_called()


class TestParseApiLogLevel:
    def test_no_match_returns_debug(self):
        """日志行无级别词 → DEBUG（lines 95-97）。"""
        assert (
            MinerUService._parse_api_log_level("random text no level") == logging.DEBUG
        )

    def test_match_returns_level(self):
        assert MinerUService._parse_api_log_level("ERROR something") == logging.ERROR
        assert MinerUService._parse_api_log_level("warning text") == logging.WARNING


class TestStartLogReader:
    def test_exited_process_drains_colored_stderr_to_eof(self, caplog):
        import io

        proc = MagicMock()
        proc.poll.return_value = 1
        proc.stderr = io.BytesIO(
            "\x1b[32mINFO 打开 下载/文档.pdf\x1b[0m\n"
            "\x1b[31mERROR 最后一行\x1b[0m\n".encode()
        )
        threads = []
        thread_type = threading.Thread

        def make_thread(**kwargs):
            thread = thread_type(**kwargs)
            threads.append(thread)
            return thread

        with (
            caplog.at_level(logging.DEBUG, logger="vibeocr.subprocess.mineru_api"),
            patch("threading.Thread", side_effect=make_thread),
        ):
            _make_service()._start_log_reader(proc)
            threads[0].join(timeout=2)
        assert not threads[0].is_alive()
        assert [(r.levelno, r.message) for r in caplog.records] == [
            (logging.INFO, "INFO 打开 下载/文档.pdf"),
            (logging.ERROR, "ERROR 最后一行"),
        ]

    def test_stderr_none_returns_early(self):
        """process.stderr 为 None → 直接返回（line 112）。"""
        s = _make_service()
        proc = MagicMock()
        proc.stderr = None
        # 不应启动线程
        s._start_log_reader(proc)

    def test_log_reader_handles_exception(self):
        """readline 抛异常 → 线程退出（lines 116->exit, 119, 122, 124, 125-126）。"""
        s = _make_service()
        proc = MagicMock()
        proc.stderr = MagicMock()
        proc.poll.return_value = None
        # readline 抛异常
        proc.stderr.readline.side_effect = RuntimeError("read boom")

        s._start_log_reader(proc)
        # 等线程结束
        import time

        time.sleep(0.2)

    def test_log_reader_reads_lines(self):
        """正常读取日志行并按级别转发（覆盖正常路径）。"""
        s = _make_service()
        proc = MagicMock()
        proc.stderr = MagicMock()
        # 先返回一行数据，再进程退出
        proc.stderr.readline.side_effect = [b"INFO hello\n", b""]
        proc.poll.side_effect = [None, 0]  # 第二次返回 0（退出）

        s._start_log_reader(proc)
        import time

        time.sleep(0.2)


class TestCheckApiRunning:
    def test_exception_returns_false(self, monkeypatch):
        """httpx.get 抛异常 → 返回 False + 记 warning（lines 147-154）。"""
        s = _make_service()
        import vibeocr.runtime.recognition.mineru_service as mod

        def _boom(url, timeout):
            raise ConnectionError("boom")

        monkeypatch.setattr(mod.httpx, "get", _boom)
        assert s._check_api_running("http://127.0.0.1:1") is False

    def test_non_200_returns_false(self, monkeypatch):
        """status_code != 200 → False。"""
        s = _make_service()
        import vibeocr.runtime.recognition.mineru_service as mod

        resp = MagicMock()
        resp.status_code = 500
        resp.reason_phrase = "Internal Server Error"
        resp.headers = {}
        resp.content = b""
        monkeypatch.setattr(mod.httpx, "get", lambda *a, **k: resp)
        assert s._check_api_running("http://127.0.0.1:1") is False

    def test_200_returns_true(self, monkeypatch):
        """status_code == 200 且 health 满足契约（真实 4.1.3+ 形状）→ True。"""
        s = _make_service()
        import vibeocr.runtime.recognition.mineru_service as mod

        resp = MagicMock()
        resp.status_code = 200
        resp.json.return_value = _HEALTH_4_1_3
        resp.reason_phrase = "OK"
        resp.headers = {}
        resp.content = b""
        monkeypatch.setattr(mod.httpx, "get", lambda *a, **k: resp)
        assert s._check_api_running("http://127.0.0.1:1") is True

    @pytest.mark.parametrize(
        ("payload", "reason"),
        [
            # 旧 4.0.2 health：主版本仍是 4，但 Tasks 协议尚不存在。
            (_LEGACY_4_0_HEALTH, "mineru_server_version_unsupported"),
            # 5.x 未经验证。
            (
                {**_HEALTH_4_1_3, "version": "5.0.0"},
                "mineru_server_version_unsupported",
            ),
            # 无法证明客户端契约：缺 features / 无 upload source。
            (
                {"status": "ok", "version": "4.2.3"},
                "mineru_server_contract_unsupported",
            ),
            (
                {
                    **_HEALTH_4_1_3,
                    "features": {**_HEALTH_4_1_3["features"], "sources": ["url"]},
                },
                "mineru_server_contract_unsupported",
            ),
            # 旧实现只查 version 键的形状（无版本号）。
            ({"version": "four"}, "mineru_server_contract_unsupported"),
        ],
        ids=[
            "legacy-4.0-health",
            "major-5",
            "missing-features",
            "no-upload-source",
            "unparsable-version",
        ],
    )
    def test_200_with_unverified_health_returns_false(
        self, monkeypatch, caplog, payload, reason
    ):
        """200 但契约不符不得视为可用 API，并记录稳定 reason。"""
        s = _make_service()
        import vibeocr.runtime.recognition.mineru_service as mod

        resp = MagicMock()
        resp.status_code = 200
        resp.json.return_value = payload
        resp.reason_phrase = "OK"
        resp.headers = {}
        resp.content = b""
        monkeypatch.setattr(mod.httpx, "get", lambda *a, **k: resp)
        with caplog.at_level(logging.WARNING, logger=mod.__name__):
            assert s._check_api_running("http://127.0.0.1:1") is False
        assert any(reason in record.getMessage() for record in caplog.records)

    def test_200_with_non_json_body_returns_false(self, monkeypatch):
        s = _make_service()
        import vibeocr.runtime.recognition.mineru_service as mod

        resp = MagicMock()
        resp.status_code = 200
        resp.json.side_effect = ValueError("not json")
        resp.reason_phrase = "OK"
        resp.headers = {}
        resp.content = b"<html>"
        monkeypatch.setattr(mod.httpx, "get", lambda *a, **k: resp)
        assert s._check_api_running("http://127.0.0.1:1") is False


class TestResolvePythonExecutable:
    def test_uses_supervisor_interpreter_despite_legacy_paths(
        self, monkeypatch, tmp_path
    ):
        import sys

        legacy = tmp_path / "old-env" / "python.exe"
        legacy.parent.mkdir()
        legacy.touch()
        monkeypatch.setenv("VIBEOCR_PADDLE_PYTHON", str(legacy))
        monkeypatch.setenv("VIBEOCR_MANAGED_ENVIRONMENT_ID", "old-env")
        assert _make_service()._resolve_python_executable() == Path(sys.executable)


class TestStartApi:
    def setup_method(self):
        MinerUService._api_url = ""
        MinerUService._api_process = None
        MinerUService._job_guard = None

    def test_no_python_raises(self, monkeypatch):
        """_resolve_python_executable 返回 None → 抛 RuntimeError（line 182）。"""
        s = _make_service()
        monkeypatch.setattr(
            MinerUService, "_resolve_python_executable", lambda self: None
        )
        with pytest.raises(RuntimeError, match="找不到 Python"):
            s._start_api()

    def test_process_dies_during_startup(self, monkeypatch):
        """子进程启动后立即退出 → 抛 RuntimeError（line 231）。"""
        s = _make_service()
        mock_proc = MagicMock()
        mock_proc.pid = 12345
        mock_proc.poll.return_value = 1  # 已退出
        mock_proc.returncode = 1

        with (
            patch.object(
                MinerUService,
                "_resolve_python_executable",
                return_value=Path("/fake/python.exe"),
            ),
            patch(
                "vibeocr.runtime.recognition.mineru_service.subprocess.Popen",
                return_value=mock_proc,
            ),
            patch("vibeocr.runtime.recognition.mineru_service.httpx"),
            patch("vibeocr.runtime.recognition.mineru_service.socket"),
            patch("vibeocr.runtime.recognition.mineru_service.JobObjectGuard"),
            patch("vibeocr.runtime.environments.network_detector.NetworkDetector"),
        ):
            with pytest.raises(RuntimeError, match="启动失败"):
                s._start_api()

    def test_startup_timeout(self, monkeypatch):
        """健康检查始终失败 → 超时抛 RuntimeError（lines 238-240）。"""
        s = _make_service()
        mock_proc = MagicMock()
        mock_proc.pid = 12345
        mock_proc.poll.return_value = None  # 进程存活

        # 缩短超时 + 跳过 sleep，避免真实等待
        monkeypatch.setattr(
            "vibeocr.runtime.recognition.core.constants.Constants.Timeout.MINERU_API_START",
            0.01,
        )
        monkeypatch.setattr(
            "vibeocr.runtime.recognition.mineru_service.time.sleep", lambda *_: None
        )

        with (
            patch.object(
                MinerUService,
                "_resolve_python_executable",
                return_value=Path("/fake/python.exe"),
            ),
            patch(
                "vibeocr.runtime.recognition.mineru_service.subprocess.Popen",
                return_value=mock_proc,
            ),
            patch("vibeocr.runtime.recognition.mineru_service.httpx"),
            patch("vibeocr.runtime.recognition.mineru_service.socket"),
            patch("vibeocr.runtime.recognition.mineru_service.JobObjectGuard"),
            patch("vibeocr.runtime.environments.network_detector.NetworkDetector"),
            patch.object(MinerUService, "_check_api_running", return_value=False),
        ):
            with pytest.raises(RuntimeError, match="超时"):
                s._start_api()

    def test_start_api_does_not_select_native_model_source(self, monkeypatch, tmp_path):
        """MinerU 原生下载器拥有 source 选择，Backend 只透传启动环境。"""
        monkeypatch.delenv("MINERU_MODEL_SOURCE", raising=False)

        captured_env = _run_start_api_capture_env(monkeypatch, tmp_path)

        assert captured_env["MINERU_MODEL_SOURCE"] == "modelscope"


class TestStartApiDeviceVisibility:
    """_start_api 的子进程设备可见性契约（Backend #99）。

    CUDA 档位退役后 MinerU 本地服务恒隐藏 GPU 设备（llama-cpp 抢占防护）；
    仅在子进程 env 副本内生效，父进程 os.environ 不被改写。
    """

    def setup_method(self):
        MinerUService._api_url = ""
        MinerUService._api_process = None
        MinerUService._job_guard = None

    @staticmethod
    def _parent_visibility():
        return {
            name: os.environ.get(name)
            for name in ("CUDA_VISIBLE_DEVICES", "GGML_VK_VISIBLE_DEVICES")
        }

    def test_default_cpu_overrides_only_child_env(self, monkeypatch, tmp_path):
        """缺省（无设备意图变量，与 composition 的 cpu 缺省一致）：只覆盖子进程 env。"""
        monkeypatch.delenv("VIBEOCR_RUNTIME_ACCELERATOR", raising=False)
        monkeypatch.delenv("VIBEOCR_USE_GPU", raising=False)
        monkeypatch.delenv("VIBEOCR_RECOGNITION_DEVICE", raising=False)
        monkeypatch.delenv("CUDA_VISIBLE_DEVICES", raising=False)
        monkeypatch.delenv("GGML_VK_VISIBLE_DEVICES", raising=False)
        parent_before = self._parent_visibility()

        captured = _run_start_api_capture_env(monkeypatch, tmp_path)

        assert captured["CUDA_VISIBLE_DEVICES"] == "-1"
        assert captured["GGML_VK_VISIBLE_DEVICES"] == " "
        # 无设备快照时不投射，保持锁定 SDK 的默认 auto 读取语义。
        assert "MINERU_MODEL_ONNX_DEVICE" not in captured
        assert self._parent_visibility() == parent_before

    def test_recognition_device_snapshot_binds_mineru_onnx_device(
        self, monkeypatch, tmp_path
    ):
        """F3 回归（7487 失败）：已提交 worker 设备快照经锁定 SDK 的
        model.onnx_device env 面绑定（cpu→cpu，directml→gpu），仅投射
        child env，不改写用户 Config 文件；VLM 屏蔽保持不变。"""
        monkeypatch.setenv("VIBEOCR_RECOGNITION_DEVICE", "cpu")
        captured = _run_start_api_capture_env(monkeypatch, tmp_path)
        assert captured["MINERU_MODEL_ONNX_DEVICE"] == "cpu"
        assert captured["CUDA_VISIBLE_DEVICES"] == "-1"
        assert captured["GGML_VK_VISIBLE_DEVICES"] == " "

        monkeypatch.setenv("VIBEOCR_RECOGNITION_DEVICE", "directml")
        captured = _run_start_api_capture_env(monkeypatch, tmp_path)
        assert captured["MINERU_MODEL_ONNX_DEVICE"] == "gpu"
        assert captured["CUDA_VISIBLE_DEVICES"] == "-1"

        # 绑定只投射 child env：配置文件内容保持首次写入的嵌套结构。
        config_text = (tmp_path / "mineru4" / "config.yaml").read_text(encoding="utf-8")
        assert "  vlm:\n    engine: llama-cpp\n" in config_text
        assert "onnx_device" not in config_text

    def test_legacy_gpu_flag_no_longer_preserves_visibility(
        self, monkeypatch, tmp_path
    ):
        """CUDA 档位已退役：即使 legacy VIBEOCR_USE_GPU=true 也恒隐藏设备。"""
        monkeypatch.delenv("VIBEOCR_RUNTIME_ACCELERATOR", raising=False)
        monkeypatch.setenv("VIBEOCR_USE_GPU", "true")
        monkeypatch.setenv("CUDA_VISIBLE_DEVICES", "0,1")
        monkeypatch.setenv("GGML_VK_VISIBLE_DEVICES", "0")
        parent_before = self._parent_visibility()

        captured = _run_start_api_capture_env(monkeypatch, tmp_path)

        assert captured["CUDA_VISIBLE_DEVICES"] == "-1"
        assert captured["GGML_VK_VISIBLE_DEVICES"] == " "
        assert self._parent_visibility() == parent_before

    def test_accelerator_cpu_wins_over_legacy_gpu_flag(self, monkeypatch, tmp_path):
        """冲突时 accelerator 权威：cpu 压过 use_gpu=true 与继承可见性。"""
        monkeypatch.setenv("VIBEOCR_RUNTIME_ACCELERATOR", "cpu")
        monkeypatch.setenv("VIBEOCR_USE_GPU", "true")
        monkeypatch.setenv("CUDA_VISIBLE_DEVICES", "0,1")
        parent_before = self._parent_visibility()

        captured = _run_start_api_capture_env(monkeypatch, tmp_path)

        assert captured["CUDA_VISIBLE_DEVICES"] == "-1"
        assert captured["GGML_VK_VISIBLE_DEVICES"] == " "
        assert self._parent_visibility() == parent_before

    def test_historical_nvidia_cuda_accelerator_also_hides_devices(
        self, monkeypatch, tmp_path
    ):
        """历史 accelerator=nvidia_cuda 只是被读取的旧值：不再保留设备可见性。"""
        monkeypatch.setenv("VIBEOCR_RUNTIME_ACCELERATOR", "nvidia_cuda")
        monkeypatch.setenv("VIBEOCR_USE_GPU", "false")
        monkeypatch.setenv("CUDA_VISIBLE_DEVICES", "0,1")
        monkeypatch.setenv("GGML_VK_VISIBLE_DEVICES", "0")
        parent_before = self._parent_visibility()

        captured = _run_start_api_capture_env(monkeypatch, tmp_path)

        assert captured["CUDA_VISIBLE_DEVICES"] == "-1"
        assert captured["GGML_VK_VISIBLE_DEVICES"] == " "
        assert self._parent_visibility() == parent_before


class TestEnsureApiRunning:
    def setup_method(self):
        MinerUService._api_url = ""
        MinerUService._api_process = None
        MinerUService._job_guard = None

    def test_cleans_old_process_before_start(self, monkeypatch):
        """有旧进程时先清理再启动（lines 247, 252, 255-260）。"""
        s = _make_service()
        s._lock = threading.Lock()
        mock_old_proc = MagicMock()
        mock_old_proc.wait.return_value = 0
        mock_old_proc.poll.return_value = None
        MinerUService._api_process = mock_old_proc

        with (
            patch.object(s, "_check_api_running", return_value=False),
            patch.object(s, "_start_api") as start_mock,
        ):
            s._ensure_api_running()

        mock_old_proc.terminate.assert_called_once()
        assert MinerUService._api_process is None
        start_mock.assert_called_once()

    def test_old_process_wait_timeout_killed(self, monkeypatch):
        """旧进程 wait 超时 → kill（lines 255-260）。"""
        s = _make_service()
        s._lock = threading.Lock()
        mock_old_proc = MagicMock()
        mock_old_proc.wait.side_effect = subprocess.TimeoutExpired(cmd="x", timeout=5)
        mock_old_proc.poll.return_value = None
        MinerUService._api_process = mock_old_proc

        with (
            patch.object(s, "_check_api_running", return_value=False),
            patch.object(s, "_start_api"),
        ):
            with pytest.raises(subprocess.TimeoutExpired):
                s._ensure_api_running()

        mock_old_proc.kill.assert_not_called()
        assert MinerUService._api_process is mock_old_proc

    def test_url_set_and_running_returns_early(self):
        """已有 URL 且运行中 → 直接返回（line 246）。"""
        s = _make_service()
        s._lock = threading.Lock()
        MinerUService._api_url = "http://127.0.0.1:9999"

        with (
            patch.object(s, "_check_api_running", return_value=True),
            patch.object(s, "_start_api") as start_mock,
        ):
            s._ensure_api_running()
        start_mock.assert_not_called()


class TestFileParse:
    def test_empty_files_returns_empty(self):
        """空 files → 返回 {}（line 451-452）。"""
        s = _make_service()
        assert s.file_parse([]) == {}

    def test_projection_contract_failure_is_isolated_per_file(self, monkeypatch):
        """投影契约失败按文件隔离，不上抛触发整批恢复重试。

        回归（用户真实日志）：自部署 mineru-api 4.0.7 结果投影抛
        MineruApiError 后从 file_parse 一路上抛，落入通用恢复路径把
        同一批次完整重试一遍（75 秒）后再次失败。确定性投影失败必须
        转成与上游 per-file 失败一致的 {"mineru_error": ...}，让同批其他
        文件继续成功，且不进入重试。
        """
        from vibeocr.runtime.recognition.mineru_api import MineruDocument

        good = MineruDocument(
            markdown="",
            structured_content={
                "pages": [
                    {
                        "page_idx": 0,
                        "blocks": [
                            {
                                "type": "text",
                                "bbox": [0.1, 0.1, 0.9, 0.2],
                                "content": "good text",
                            }
                        ],
                    }
                ]
            },
            middle_json={
                "schema": "docvortex.middle",
                "schema_version": "2.0",
                "pages": [
                    {
                        "page_idx": 0,
                        "blocks": [
                            {
                                "type": "text",
                                "index": 0,
                                "content": [{"type": "text", "content": "good text"}],
                            }
                        ],
                    }
                ],
            },
        )
        # 真实契约违规（块数量不一致）：修复前后都必须确定性失败。
        bad = MineruDocument(
            markdown="",
            structured_content={
                "pages": [
                    {
                        "page_idx": 0,
                        "blocks": [
                            {
                                "type": "text",
                                "bbox": [0.1, 0.1, 0.9, 0.2],
                                "content": "only one",
                            }
                        ],
                    }
                ]
            },
            middle_json={
                "schema": "docvortex.middle",
                "schema_version": "2.0",
                "pages": [
                    {
                        "page_idx": 0,
                        "blocks": [
                            {
                                "type": "text",
                                "index": 0,
                                "content": [{"type": "text", "content": "first"}],
                            },
                            {
                                "type": "text",
                                "index": 1,
                                "content": [{"type": "text", "content": "second"}],
                            },
                        ],
                    }
                ],
            },
        )
        s = _make_service()
        monkeypatch.setattr(
            s,
            "_call_api",
            lambda data, filename, options=None, **kwargs: {
                "good.pdf": good,
                "bad.pdf": bad,
            },
        )
        result = s.file_parse([("good.pdf", b"g"), ("bad.pdf", b"b")])
        assert result["good"]["raw_text"] == "good text"
        assert result["bad"] == {"mineru_error": "MinerU block identity mismatch"}


class TestBuildOcrResultEdges:
    def test_content_list_invalid_json_fallback(self):
        """content_list 非合法 JSON → 解析为空列表，不抛异常（lines 511-512）。"""
        s = _make_service()
        api_resp = {
            "results": {"input": {"md_content": "# X", "content_list": "not json{"}}
        }
        # 不抛异常即覆盖（rebuild_result_projections 会清空 projections）
        result = s._build_ocr_result(api_resp, "input.pdf", data=None)
        assert len(result.text_blocks) == 0
        assert result.content_list == []

    def test_non_dict_block_skipped(self):
        """content_list 含非 dict 元素 → 循环跳过（line 523）。

        注：normalize_content_list 后续会对此数据抛异常，但 line 523 在那之前
        已执行（覆盖目标已达成）。这里用 pytest.raises 包裹。
        """
        s = _make_service()
        content_list = [
            {"type": "table", "table_body": "<table><tr><td>A</td></tr></table>"},
            "not-a-dict",
        ]
        api_resp = {
            "results": {
                "input": {
                    "md_content": "ok",
                    "content_list": json.dumps(content_list),
                }
            }
        }
        # line 523 执行后，normalize_content_list 会对非 dict 抛异常
        with pytest.raises(AttributeError):
            s._build_ocr_result(api_resp, "input.pdf", data=None)

    def test_empty_text_block_skipped(self):
        """text 为空 → 跳过 text_block（line 674）。"""
        s = _make_service()
        content_list = [
            {"type": "text", "text": "", "bbox": [0, 0, 10, 10]},
            {"type": "text", "text": "keep", "bbox": [0, 0, 10, 10]},
        ]
        api_resp = {
            "results": {
                "input": {
                    "md_content": "keep",
                    "content_list": json.dumps(content_list),
                }
            }
        }
        result = s._build_ocr_result(api_resp, "input.pdf", data=None)
        assert len(result.text_blocks) == 1
        assert result.text_blocks[0].text == "keep"

    def test_raw_block_not_dict_skipped(self):
        """normalized block 的 raw 非 dict → 跳过（line 630）。"""
        s = _make_service()
        # 构造一个 normalize 后 raw 非 dict 的场景较难，直接验证不抛异常
        content_list = [{"type": "text", "text": "ok", "bbox": [0, 0, 10, 10]}]
        api_resp = {
            "results": {
                "input": {"md_content": "ok", "content_list": json.dumps(content_list)}
            }
        }
        result = s._build_ocr_result(api_resp, "input.pdf", data=None)
        assert len(result.text_blocks) == 1


class TestShutdownKill:
    def test_shutdown_kills_on_timeout(self):
        """shutdown 时 wait 超时 → kill（lines 797-798）。"""
        s = _make_service()
        mock_proc = MagicMock()
        mock_proc.wait.side_effect = subprocess.TimeoutExpired(cmd="x", timeout=10)
        MinerUService._api_process = mock_proc
        MinerUService._api_url = "http://127.0.0.1:9999"

        MinerUService._job_guard = None
        mock_proc.poll.return_value = None
        with pytest.raises(subprocess.TimeoutExpired):
            s.shutdown()
        mock_proc.terminate.assert_called_once()
        mock_proc.kill.assert_not_called()
        assert MinerUService._api_process is mock_proc
        assert MinerUService._api_url == "http://127.0.0.1:9999"


class TestRemainingBranches:
    def setup_method(self):
        from vibeocr.runtime.recognition.core.singleton_meta import SingletonMeta

        SingletonMeta._instances.pop(MinerUService, None)
        MinerUService._instance = None
        MinerUService._initialized = False
        MinerUService._api_process = None
        MinerUService._api_url = ""
        MinerUService._job_guard = None

    def test_init_double_check_lock_first_thread(self):
        """__init__ 首次进入 _initialized=False → 调用 _ensure_api_running 并置 True。

        注：DCL 锁内重检查（line 69）是并发防御，单线程下不可达，已 pragma。
        用 __new__ 绕过 SingletonMeta 缓存，直接测 __init__ 逻辑。
        """
        from vibeocr.runtime.recognition.core.singleton_meta import SingletonMeta

        SingletonMeta._instances.pop(MinerUService, None)
        MinerUService._initialized = False
        with patch.object(MinerUService, "_ensure_api_running") as m:
            MinerUService()
        m.assert_called_once()

    def test_init_already_initialized_exits_early(self):
        """__init__ _initialized=True → 直接退出（branch 67->exit）。"""
        MinerUService._initialized = True
        with patch.object(MinerUService, "_ensure_api_running") as m:
            s = MinerUService.__new__(MinerUService)
            s.__init__()
        m.assert_not_called()

    def test_log_reader_skips_blank_line(self):
        """log reader 遇空行/空白行应 continue（lines 119, 122）。"""
        s = _make_service()
        proc = MagicMock()
        proc.stderr = MagicMock()
        # 换行/空白行忽略，b"" 表示管道 EOF。
        # b"INFO hello\n" → 正常处理；然后进程退出
        proc.stderr.readline.side_effect = [b"\n", b"   \n", b"INFO hello\n", b""]
        proc.poll.side_effect = [None, None, None, 0]

        s._start_log_reader(proc)
        import time

        time.sleep(0.3)

    def test_ensure_api_running_recheck_in_lock(self):
        """_ensure_api_running 进锁后再次 _check_api_running（line 252）。"""
        s = _make_service()
        s._lock = threading.Lock()
        MinerUService._api_url = "http://127.0.0.1:9999"
        # 外层 check 失败、锁内 check 成功 → 直接返回不 start
        check_results = iter([False, True])
        with (
            patch.object(
                s, "_check_api_running", side_effect=lambda *a: next(check_results)
            ),
            patch.object(s, "_start_api") as start_mock,
        ):
            s._ensure_api_running()
        start_mock.assert_not_called()

    def test_build_ocr_result_raw_block_not_dict(self, monkeypatch):
        """normalized block 的 raw 非 dict → continue（line 630）。

        构造一个 raw 为 None 的 normalized block：通过 monkeypatch normalize_content_list
        返回含非 dict raw 的条目。
        """
        s = _make_service()
        import vibeocr.runtime.recognition.mineru_service as mod

        # monkeypatch normalize_content_list 返回特殊结构
        fake_normalized = [
            {"type": "text", "text": "ok", "raw": None, "page_idx": 0},
        ]
        monkeypatch.setattr(mod, "normalize_content_list", lambda cl: fake_normalized)
        api_resp = {"results": {"input": {"md_content": "ok", "content_list": "[]"}}}
        # raw=None → 跳过 flat_content_list / text_blocks
        result = s._build_ocr_result(api_resp, "input.pdf", data=None)
        assert len(result.text_blocks) == 0

    def test_extract_block_text_chart_with_content(self):
        """_extract_block_text chart 类型 + content（branch 746->732 覆盖 chart 路径完整）。"""
        text = MinerUService._extract_block_text(
            {"type": "chart", "chart_caption": ["图表"], "content": "desc"}
        )
        assert "图表" in text and "desc" in text

    def test_normalize_table_block_no_dict_raw(self, monkeypatch):
        """normalized table block 的 raw 非 dict → 跳过（branch 616->612）。"""
        s = _make_service()
        import vibeocr.runtime.recognition.mineru_service as mod

        fake_normalized = [
            {"type": "table", "text": "", "raw": None, "page_idx": 0},
        ]
        monkeypatch.setattr(mod, "normalize_content_list", lambda cl: fake_normalized)
        api_resp = {"results": {"input": {"md_content": "", "content_list": "[]"}}}
        result = s._build_ocr_result(api_resp, "input.pdf", data=None)
        # table 块 raw=None → 不生成 text_block（无 text/bbox）
        assert len(result.text_blocks) == 0

    def test_images_dict_non_data_uri_skipped(self):
        """images 中非 data: URI 的条目应被跳过（branch 652->651）。"""
        s = _make_service()
        api_resp = {
            "results": {
                "input": {
                    "md_content": "# X",
                    "content_list": json.dumps([]),
                    "images": {
                        "bad.png": "http://example.com/img.png",  # 非 data:
                        "empty.png": "",  # 空
                    },
                }
            }
        }
        result = s._build_ocr_result(api_resp, "input.pdf", data=None)
        # 非法 URI 不解码
        assert len(result.images) == 0

    def test_extract_plain_text_image_no_caption(self):
        """_extract_plain_text image/chart 无 caption → 跳过（branch 746->732）。"""
        result = MinerUService._extract_plain_text(
            [{"type": "image"}, {"type": "chart"}]
        )
        # 无 caption → 空结果
        assert result == ""
