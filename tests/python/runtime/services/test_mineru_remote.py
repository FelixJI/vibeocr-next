"""远程自部署 MinerU 4 连接（Backend #113）回归。

旧实现会在以下场景失败：直接构造 MinerUService 会启动本地子进程、
连接配置无解析与门禁。官方 SDK 4.1.3 起 Bearer/错误脱敏/取消等传输
安全合同由 ``mineru_sdk_contract/``（真实 SDK + 受控服务器）覆盖；本
文件聚焦连接解析 fail-closed、repr 不泄漏、观察集、语言门禁与远程
构造不启动本地 API，以及远程服务端门禁（/v1/health 版本范围与客户端
契约，#378）在服务层的接线：探测先于 SDK 客户端、拒绝时不触达客户端、
不回退本地。门禁本身的契约由 ``test_mineru_server_contract.py`` 覆盖。
"""

from __future__ import annotations

from unittest.mock import patch

import pytest
from vibeocr.runtime.recognition import mineru_readiness as readiness
from vibeocr.runtime.recognition import mineru_service
from vibeocr.runtime.recognition.mineru_api import (
    MineruApiError,
    MineruDocument,
)
from vibeocr.runtime.recognition.mineru_config import MineruConfigError
from vibeocr.runtime.recognition.mineru_service import MinerUService
from vibeocr.runtime_contracts import (
    ErrorCode,
    MineruConfig,
    MineruOcrMode,
    MineruTier,
)


@pytest.fixture(autouse=True)
def sdk_client_installed(monkeypatch: pytest.MonkeyPatch):
    """默认按“官方 SDK 客户端已安装”运行（4.1 起为 local/remote 共同前提）。

    根环境不装 mineru；观察集/prepare 流程测试关心的是连接归属语义，
    不是包探测。依赖缺失语义由 TestTierCatalogGating 显式覆盖（其内部
    的 setattr 覆盖本夹具）。
    """
    monkeypatch.setattr(readiness, "_mineru4_installed", lambda: True)


@pytest.fixture()
def isolated_connection(monkeypatch: pytest.MonkeyPatch):
    """重置模块级连接与观察集，测试间互不污染。"""
    monkeypatch.setattr(readiness, "_connection", readiness.MineruConnection())
    monkeypatch.setattr(readiness, "_observations", {})
    yield readiness
    monkeypatch.setattr(readiness, "_connection", readiness.MineruConnection())


REMOTE_URL = "https://mineru.example.com/selfhosted"
REMOTE_KEY = "secret-token-1"


def _remote_connection(url: str = REMOTE_URL, key: str = REMOTE_KEY):
    return readiness.connection_from_extra(
        {"mineru_connection": {"mode": "remote", "api_url": url, "api_key": key}}
    )


_LOCAL = readiness.MineruConnection()
_REMOTE = _remote_connection()


def _non_ch(tier: MineruTier, mode: MineruOcrMode) -> MineruConfig:
    return MineruConfig(tier=tier, ocr_mode=mode, language="korean")


# ---------------------------------------------------------------------------
# connection_from_extra：解析与 fail-closed 校验
# ---------------------------------------------------------------------------


class TestConnectionParsing:
    def test_default_is_local(self, isolated_connection):
        assert readiness.connection_from_extra(None) == readiness.MineruConnection()
        assert readiness.connection_from_extra({}) == readiness.MineruConnection()
        assert readiness.connection_from_extra({"other": 1}).mode == "local"

    def test_remote_with_reverse_proxy_path_and_trailing_slash(self):
        connection = _remote_connection("https://host.example/internal/mineru/")
        assert connection.mode == "remote"
        assert connection.api_url == "https://host.example/internal/mineru"
        assert connection.api_key == REMOTE_KEY

    def test_remote_without_key_is_allowed(self):
        connection = readiness.connection_from_extra(
            {"mineru_connection": {"mode": "remote", "api_url": REMOTE_URL}}
        )
        assert connection.api_key == ""

    @pytest.mark.parametrize(
        "value",
        [
            {"mode": "remote"},  # 缺 api_url
            {"mode": "remote", "api_url": "ftp://host"},  # 非 http(s)
            {"mode": "remote", "api_url": "file:///etc/passwd"},
            {"mode": "remote", "api_url": "https://user:pw@host"},
            {"mode": "remote", "api_url": "https://user@host"},
            {"mode": "remote", "api_url": f"{REMOTE_URL}?token=1"},
            {"mode": "remote", "api_url": f"{REMOTE_URL}#frag"},
            {"mode": "remote", "api_url": "https:///path"},
            {"mode": "remote", "api_url": ""},
            {"mode": "remote", "api_url": 42},
            {"mode": "remote", "api_url": REMOTE_URL, "api_key": "x\r\nHost: evil"},
            {"mode": "remote", "api_url": REMOTE_URL, "api_key": "x\n"},
            {"mode": "remote", "api_url": REMOTE_URL, "api_key": 7},
            {"mode": "wan"},  # 未知 mode
            {"mode": "local", "api_url": REMOTE_URL},  # local 携带远程字段
            {"mode": "local", "api_key": "x"},
            {"mode": "remote", "api_url": REMOTE_URL, "extra_field": 1},  # 未知字段
        ],
    )
    def test_invalid_config_fails_closed(self, value):
        with pytest.raises(MineruConfigError) as caught:
            readiness.connection_from_extra({"mineru_connection": value})
        assert caught.value.code == ErrorCode.VALIDATION_ERROR
        # 错误原因不得回显 URL/key。
        assert REMOTE_URL not in str(caught.value)
        assert REMOTE_KEY not in str(caught.value)

    def test_non_object_connection_fails_closed(self):
        with pytest.raises(MineruConfigError):
            readiness.connection_from_extra({"mineru_connection": "remote"})

    @pytest.mark.parametrize(
        "url",
        [
            "http://[::1",  # 无效 IPv6 字面量：urlsplit 自身抛 ValueError
            "https://host.example:notaport",  # 无效端口
        ],
    )
    def test_invalid_ipv6_or_port_uses_sanitized_error_code(self, url):
        with pytest.raises(MineruConfigError) as caught:
            readiness.connection_from_extra(
                {"mineru_connection": {"mode": "remote", "api_url": url}}
            )
        assert caught.value.reason == "mineru_connection_api_url_invalid"
        assert url not in str(caught.value)

    def test_api_key_never_appears_in_connection_repr(self):
        connection = _remote_connection()
        assert connection.api_key == REMOTE_KEY
        assert REMOTE_KEY not in repr(connection)
        explicit = readiness.MineruConnection(mode="remote", api_key=REMOTE_KEY)
        assert REMOTE_KEY not in repr(explicit)


# ---------------------------------------------------------------------------
# configure_connection：变更清观察集
# ---------------------------------------------------------------------------


class TestConnectionChangeClearsObservations:
    def test_change_clears_ready_set(self, isolated_connection):
        remote = _remote_connection()
        readiness.configure_connection(remote)
        readiness.mark_executed(MineruTier.BASIC)
        assert readiness.require_ready(MineruTier.BASIC) is None
        # 切回 local：观察集被清空，重新需要准备。
        readiness.configure_connection(readiness.MineruConnection())
        with pytest.raises(MineruConfigError):
            readiness.require_ready(MineruTier.BASIC)

    def test_same_connection_keeps_observations(self, isolated_connection):
        remote = _remote_connection()
        readiness.configure_connection(remote)
        readiness.mark_executed(MineruTier.BASIC)
        readiness.configure_connection(remote)
        readiness.require_ready(MineruTier.BASIC)  # 不抛


class TestObservationIdentity:
    """观察归属实际服务解析的连接：迟到的旧结果不得污染新连接。"""

    @staticmethod
    def _remote(url: str):
        return readiness.connection_from_extra(
            {"mineru_connection": {"mode": "remote", "api_url": url}}
        )

    def test_stale_mark_executed_after_switch_does_not_pollute(
        self, isolated_connection
    ):
        remote_a = self._remote("https://a.example.com")
        remote_b = self._remote("https://b.example.com")
        readiness.configure_connection(remote_a)
        readiness.mark_executed(MineruTier.BASIC, connection=remote_a)
        readiness.require_ready(MineruTier.BASIC)  # A 端观察对 A 生效

        readiness.configure_connection(remote_b)  # 变更清观察集
        with pytest.raises(MineruConfigError):
            readiness.require_ready(MineruTier.BASIC)
        # 清空后才落地的旧 A 端结果（无租约直接服务路径的竞态）不计入 B。
        readiness.mark_executed(MineruTier.BASIC, connection=remote_a)
        with pytest.raises(MineruConfigError):
            readiness.require_ready(MineruTier.BASIC)
        # B 端自己的观察立即生效。
        readiness.mark_executed(MineruTier.BASIC, connection=remote_b)
        readiness.require_ready(MineruTier.BASIC)

    def test_default_connection_argument_uses_current(self, isolated_connection):
        remote = _remote_connection()
        readiness.configure_connection(remote)
        readiness.mark_executed(MineruTier.FLASH)
        assert readiness._observations[MineruTier.FLASH] == remote


# ---------------------------------------------------------------------------
# tier 目录门禁：SDK 客户端是 local/remote 共同前提，本地无依赖仍拦截
# ---------------------------------------------------------------------------


class TestTierCatalogGating:
    @pytest.mark.parametrize("sdk_installed", [True, False])
    def test_remote_catalog_gates_on_sdk_client_availability(
        self, isolated_connection, monkeypatch, sdk_installed
    ):
        """4.1 语义：remote 解析由远端承担，但官方传输 SDK 必须本地可导入。

        缺 SDK（Base Runtime 未装统一推理闭包）时 remote 目录同样停留在
        ``mineru_dependencies_required``，执行观察也不得宣告就绪。
        """
        monkeypatch.setattr(readiness, "_mineru4_installed", lambda: sdk_installed)
        readiness.configure_connection(_remote_connection())
        payload = readiness.catalog_payload()
        assert all(
            tier["availability"] == "preparation_required" for tier in payload["tiers"]
        )
        expected_reason = (
            "mineru_execution_preparation_required"
            if sdk_installed
            else "mineru_dependencies_required"
        )
        assert all(tier["reason_code"] == expected_reason for tier in payload["tiers"])
        readiness.mark_executed(MineruTier.BASIC)
        basic = next(
            tier
            for tier in readiness.catalog_payload()["tiers"]
            if tier["id"] == "basic"
        )
        assert basic["availability"] == (
            "ready" if sdk_installed else "preparation_required"
        )

    def test_local_catalog_without_sdk_stays_blocked(
        self, isolated_connection, monkeypatch
    ):
        monkeypatch.setattr(readiness, "_mineru4_installed", lambda: False)
        readiness.configure_connection(_remote_connection())
        readiness.mark_executed(MineruTier.BASIC)
        # 切回 local：观察集被清空，且本地无 SDK 仍拦截。
        readiness.configure_connection(readiness.MineruConnection())
        payload = readiness.catalog_payload()
        assert all(
            tier["availability"] == "preparation_required" for tier in payload["tiers"]
        )
        assert all(
            tier["reason_code"] == "mineru_dependencies_required"
            for tier in payload["tiers"]
        )
        with pytest.raises(MineruConfigError) as caught:
            readiness.require_ready(MineruTier.BASIC)
        assert caught.value.code == ErrorCode.MINERU_TIER_PREPARATION_REQUIRED

    def test_local_catalog_advertises_only_honorable_ch(self, isolated_connection):
        readiness.configure_connection(readiness.MineruConnection())
        assert readiness.catalog_payload()["languages"] == ["ch"]

    def test_remote_catalog_keeps_full_language_list(self, isolated_connection):
        readiness.configure_connection(_remote_connection())
        assert readiness.catalog_payload()["languages"] == list(readiness.LANGUAGES)


# ---------------------------------------------------------------------------
# MinerUService：remote 不启动本地、失败不回退
# ---------------------------------------------------------------------------


class _RecordingClient:
    def __init__(self, result=None, error=None):
        self.result = result
        self.error = error
        self.url = ""
        self.api_key = None
        self.calls = []

    def parse(self, files, config, *, cancelled=lambda: False):
        self.calls.append((self.url, self.api_key, tuple(name for name, _ in files)))
        if self.error is not None:
            raise self.error
        return {name: self.result for name, _ in files}


class _ServerProbe:
    """``verify_remote_server`` 假件：记录调用，可按需以配置错误拒绝。"""

    def __init__(self, events: list) -> None:
        self.events = events
        self.calls: list[tuple[str, str]] = []
        self.reject_with: Exception | None = None

    def __call__(self, api_url: str, *, api_key: str = "") -> dict:
        self.calls.append((api_url, api_key))
        self.events.append(("probe", api_url))
        if self.reject_with is not None:
            raise self.reject_with
        return {"status": "ok", "version": "4.2.3"}


class TestMinerUServiceRemote:
    @pytest.fixture(autouse=True)
    def _server_probe(self, monkeypatch: pytest.MonkeyPatch) -> _ServerProbe:
        """远程门禁默认按“服务端已验证”运行：记录调用，不联网、不导入 SDK。"""
        probe = _ServerProbe(events=[])
        monkeypatch.setattr(mineru_service, "verify_remote_server", probe)
        return probe

    @pytest.fixture(autouse=True)
    def _reset_singleton(self):
        from vibeocr.runtime.recognition.core.singleton_meta import SingletonMeta

        SingletonMeta._instances.pop(MinerUService, None)
        MinerUService._initialized = False
        MinerUService._api_process = None
        MinerUService._api_url = ""
        MinerUService._job_guard = None
        MinerUService._server_tier = "basic"
        MinerUService._model_root = None
        yield
        SingletonMeta._instances.pop(MinerUService, None)
        MinerUService._initialized = False
        MinerUService._api_process = None
        MinerUService._api_url = ""
        MinerUService._job_guard = None
        MinerUService._server_tier = "basic"
        MinerUService._model_root = None

    def test_remote_init_does_not_start_local_api(self, isolated_connection):
        readiness.configure_connection(_remote_connection())
        with (
            patch.object(MinerUService, "_ensure_api_running") as ensure,
            patch.object(MinerUService, "_start_api") as start,
        ):
            MinerUService()
        ensure.assert_not_called()
        start.assert_not_called()

    def test_remote_call_uses_configured_endpoint_and_key(
        self, isolated_connection, monkeypatch
    ):
        middle = {"schema": "docvortex.middle", "schema_version": "2.0", "pages": []}
        recording = _RecordingClient(
            result=MineruDocument(
                markdown="",
                structured_content={"pages": []},
                middle_json=middle,
            )
        )
        created = []

        def fake_client(url, *, timeout, api_key=None):
            recording.url, recording.api_key = url, api_key
            created.append((url, api_key))
            return recording

        monkeypatch.setattr(
            "vibeocr.runtime.recognition.mineru_service.MineruApiClient", fake_client
        )
        readiness.configure_connection(_remote_connection())
        service = MinerUService.__new__(MinerUService)
        service._call_api(b"pdf", "input.pdf", MineruConfig(tier=MineruTier.BASIC))
        assert created == [(REMOTE_URL, REMOTE_KEY)]
        assert recording.api_key == REMOTE_KEY

    def test_remote_failure_never_falls_back_to_local(
        self, isolated_connection, monkeypatch
    ):
        error = MineruApiError("mineru_transport_error_task_polling")
        recording = _RecordingClient(error=error)

        def fake_client(url, *, timeout, api_key=None):
            return recording

        monkeypatch.setattr(
            "vibeocr.runtime.recognition.mineru_service.MineruApiClient", fake_client
        )
        readiness.configure_connection(_remote_connection())
        service = MinerUService.__new__(MinerUService)
        with (
            patch.object(MinerUService, "_ensure_api_running") as ensure,
            patch.object(MinerUService, "shutdown") as shutdown,
            pytest.raises(MineruApiError),
        ):
            service._call_api(b"pdf", "input.pdf", MineruConfig(tier=MineruTier.BASIC))
        ensure.assert_not_called()
        shutdown.assert_not_called()
        assert recording.calls  # 远程端点确实被调用过一次后失败

    # ------------------------------------------------------------------
    # 服务端门禁接线：探测先于 SDK 客户端，越界/无法验证即拒绝
    # ------------------------------------------------------------------

    def test_remote_call_verifies_server_before_sdk_client(
        self, isolated_connection, monkeypatch, _server_probe
    ):
        recording = _RecordingClient(result=self._readiness_document())

        def fake_client(url, *, timeout, api_key=None):
            _server_probe.events.append(("client", url))
            recording.url, recording.api_key = url, api_key
            return recording

        monkeypatch.setattr(mineru_service, "MineruApiClient", fake_client)
        readiness.configure_connection(_remote_connection())
        service = MinerUService.__new__(MinerUService)
        service._call_api(b"pdf", "input.pdf", MineruConfig(tier=MineruTier.BASIC))
        # 门禁拿到同一根地址与 key（经鉴权网关部署时只有携带 Bearer 才能验证）。
        assert _server_probe.calls == [(REMOTE_URL, REMOTE_KEY)]
        assert _server_probe.events == [("probe", REMOTE_URL), ("client", REMOTE_URL)]
        assert len(recording.calls) == 1

    @pytest.mark.parametrize(
        "reason",
        [
            "mineru_server_version_unsupported",
            "mineru_server_contract_unsupported",
            "mineru_server_unreachable",
            "mineru_server_not_ready",
        ],
    )
    def test_remote_call_rejects_unverified_server_before_sdk_client(
        self, isolated_connection, monkeypatch, _server_probe, reason
    ):
        """门禁拒绝 → 原样上抛稳定 reason；不构造客户端，也不回退本地。"""
        _server_probe.reject_with = MineruConfigError(
            ErrorCode.VALIDATION_ERROR, reason
        )
        created = []
        monkeypatch.setattr(
            mineru_service,
            "MineruApiClient",
            lambda url, **kwargs: created.append(url),
        )
        readiness.configure_connection(_remote_connection())
        service = MinerUService.__new__(MinerUService)
        with (
            patch.object(MinerUService, "_ensure_api_running") as ensure,
            patch.object(MinerUService, "shutdown") as shutdown,
            pytest.raises(MineruConfigError) as caught,
        ):
            service._call_api(b"pdf", "input.pdf", MineruConfig(tier=MineruTier.BASIC))
        assert (caught.value.code, caught.value.reason) == (
            ErrorCode.VALIDATION_ERROR,
            reason,
        )
        # 异常消息只是 reason 码：不回显 URL/key。
        assert REMOTE_URL not in str(caught.value)
        assert REMOTE_KEY not in str(caught.value)
        assert created == []
        ensure.assert_not_called()
        shutdown.assert_not_called()

    def test_remote_prepare_rejects_unverified_server_and_leaves_tiers_unready(
        self, isolated_connection, monkeypatch, _server_probe
    ):
        """设置页“验证并准备”走同一门禁：首个 tier 即拒绝，零解析、零就绪。"""
        _server_probe.reject_with = MineruConfigError(
            ErrorCode.VALIDATION_ERROR, "mineru_server_version_unsupported"
        )

        def fail_if_constructed(url, **kwargs):
            raise AssertionError(
                "SDK client must not be constructed for an unverified server"
            )

        monkeypatch.setattr(mineru_service, "MineruApiClient", fail_if_constructed)
        readiness.configure_connection(_remote_connection())
        service = MinerUService.__new__(MinerUService)
        with pytest.raises(MineruConfigError) as caught:
            service.prepare()
        assert caught.value.reason == "mineru_server_version_unsupported"
        assert _server_probe.calls == [(REMOTE_URL, REMOTE_KEY)]
        for tier in MineruTier:
            with pytest.raises(MineruConfigError) as not_ready:
                readiness.require_ready(tier)
            assert not_ready.value.code == ErrorCode.MINERU_TIER_PREPARATION_REQUIRED

    def test_local_call_does_not_probe_remote_server(
        self, isolated_connection, monkeypatch, _server_probe
    ):
        """本地子进程不经过远程门禁（本地就绪轮询按同一契约校验 health）。"""
        recording = _RecordingClient(result=self._readiness_document())
        monkeypatch.setattr(
            mineru_service, "MineruApiClient", lambda url, **kwargs: recording
        )
        readiness.configure_connection(readiness.MineruConnection())
        MinerUService._api_url = "http://127.0.0.1:9999"
        service = MinerUService.__new__(MinerUService)
        with patch.object(MinerUService, "_check_api_running", return_value=True):
            service._call_api(
                b"pdf",
                "input.pdf",
                MineruConfig(tier=MineruTier.FLASH, ocr_mode=MineruOcrMode.TXT),
            )
        assert _server_probe.calls == []
        assert len(recording.calls) == 1

    @pytest.mark.parametrize(
        ("connection", "config", "reaches_client"),
        [
            (_LOCAL, _non_ch(MineruTier.BASIC, MineruOcrMode.AUTO), False),
            (_LOCAL, _non_ch(MineruTier.FLASH, MineruOcrMode.OCR), True),
            (_LOCAL, _non_ch(MineruTier.BASIC, MineruOcrMode.TXT), True),
            (_REMOTE, _non_ch(MineruTier.BASIC, MineruOcrMode.AUTO), True),
        ],
        ids=[
            "local-ocr-rejected",
            "local-flash-passes",
            "local-txt-passes",
            "remote-unchanged",
        ],
    )
    def test_non_ch_language_gate_scopes_to_local_ocr_combos(
        self, isolated_connection, monkeypatch, connection, config, reaches_client
    ):
        """本地 MinerU 4 无 language 通道：仅可能 OCR 的本地组合拒绝非 ch。"""
        readiness.configure_connection(connection)
        recording = _RecordingClient(result=self._readiness_document())
        monkeypatch.setattr(
            "vibeocr.runtime.recognition.mineru_service.MineruApiClient",
            lambda url, **kwargs: recording,
        )
        service = MinerUService.__new__(MinerUService)
        if connection.mode == readiness.CONNECTION_LOCAL:
            MinerUService._api_url = "http://127.0.0.1:9999"
        with patch.object(MinerUService, "_check_api_running", return_value=True):
            if reaches_client:
                service._call_api(b"pdf", "input.pdf", config)
            else:
                with pytest.raises(MineruConfigError) as caught:
                    service._call_api(b"pdf", "input.pdf", config)
                assert caught.value.code == ErrorCode.MINERU_CONFIG_UNAVAILABLE
                assert caught.value.reason == "unsupported_language"
        assert bool(recording.calls) == reaches_client

    def test_local_mode_still_ensures_local_api(self, isolated_connection):
        with patch.object(MinerUService, "_ensure_api_running") as ensure:
            MinerUService()
        ensure.assert_called_once()

    @staticmethod
    def _readiness_document() -> MineruDocument:
        """构造能通过 project_document 页/块身份校验的最小真实输出。

        middle（source）与 structured 两侧的 page_idx、block 数量、
        block type 必须一一对应；text 块正文取自 middle 的 content。
        """
        structured = {
            "pages": [
                {
                    "page_idx": 0,
                    "blocks": [
                        {
                            "type": "text",
                            "bbox": [0.1, 0.1, 0.9, 0.2],
                            "content": "remote readiness text",
                        }
                    ],
                }
            ]
        }
        middle = {
            "schema": "docvortex.middle",
            "schema_version": "2.0",
            "pages": [
                {
                    "page_idx": 0,
                    "blocks": [{"type": "text", "content": "remote readiness text"}],
                }
            ],
        }
        return MineruDocument("", structured, middle)

    def test_remote_prepare_validates_each_tier_through_remote(
        self, isolated_connection, monkeypatch
    ):
        document = self._readiness_document()
        calls = []

        def fake_call_api(
            data, filename, options=None, *, files=None, cancelled=lambda: False
        ):
            calls.append((options.tier, options.ocr_mode))
            return {filename: document}

        readiness.configure_connection(_remote_connection())
        service = MinerUService.__new__(MinerUService)
        monkeypatch.setattr(service, "_call_api", fake_call_api)
        service.prepare()
        assert {tier for tier, _ in calls} == set(MineruTier)
        # prepare 只验证真实解析，不能仅凭 health 200 宣称就绪。
        for tier in MineruTier:
            readiness.require_ready(tier)

    def test_remote_prepare_failure_marks_only_failing_tier(
        self, isolated_connection, monkeypatch
    ):
        document = self._readiness_document()

        def fake_call_api(
            data, filename, options=None, *, files=None, cancelled=lambda: False
        ):
            if options.tier is MineruTier.BASIC:
                raise MineruApiError("mineru_sdk_internal_error")
            return {filename: document}

        readiness.configure_connection(_remote_connection())
        service = MinerUService.__new__(MinerUService)
        monkeypatch.setattr(service, "_call_api", fake_call_api)
        with pytest.raises(MineruApiError):
            service.prepare()
        readiness.require_ready(MineruTier.FLASH)
        with pytest.raises(MineruConfigError):
            readiness.require_ready(MineruTier.BASIC)

    def test_prepare_attributes_observations_to_parsing_connection(
        self, isolated_connection, monkeypatch
    ):
        """无租约直接服务路径下的中途切换：观察只归属旧端点，不污染新连接。

        生产路径由 adapter 租约拒绝切换期间的连接变更；本回归锁定即使
        缺少租约（直接调用 prepare），迟到的旧结果也不得记入新连接。
        """
        remote_a = readiness.connection_from_extra(
            {
                "mineru_connection": {
                    "mode": "remote",
                    "api_url": "https://a.example.com",
                }
            }
        )
        remote_b = readiness.connection_from_extra(
            {
                "mineru_connection": {
                    "mode": "remote",
                    "api_url": "https://b.example.com",
                }
            }
        )
        document = self._readiness_document()
        real_mark = readiness.mark_executed

        def flip_on_flash(tier, *, connection=None):
            if tier is MineruTier.FLASH:
                # 模拟 FLASH 观察落地前连接被切到 B。
                readiness.configure_connection(remote_b)
            real_mark(tier, connection=connection)

        readiness.configure_connection(remote_a)
        monkeypatch.setattr(readiness, "mark_executed", flip_on_flash)
        service = MinerUService.__new__(MinerUService)
        monkeypatch.setattr(
            service,
            "_call_api",
            lambda data, filename, options=None, **kwargs: {filename: document},
        )
        service.prepare()
        # FLASH 的观察归属 A（解析时的入口快照），对当前 B 不生效。
        with pytest.raises(MineruConfigError):
            readiness.require_ready(MineruTier.FLASH)
        # 切换之后开始解析的 tier 归属 B，正常计入。
        readiness.require_ready(MineruTier.BASIC)
        readiness.require_ready(MineruTier.STANDARD)
