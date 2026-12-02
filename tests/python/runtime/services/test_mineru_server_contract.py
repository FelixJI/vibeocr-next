"""远程 MinerU 服务端版本门禁与 ``/v1/health`` 契约（#378 第 15 项）回归。

旧实现：远程连接完全无版本校验，4.0.x 服务端只在逐文件 staging 与建任务之后
才以 404 映射为 ``mineru_api_endpoint_incompatible``；本地就绪轮询只查主版本
== 4，会放行 4.0.x 的旧 uploads/jobs 协议 health。本文件在根环境（无 SDK）
锁定：有依据的版本范围（4.1.3 <= v < 5）、真实 4.1.3 health 形状、旧 4.0
health 拒绝、features 覆盖客户端契约、状态码映射、探测脱敏、同源 Bearer、
不跟随重定向，以及代理决策与 SDK 对齐（假 SDK 模块注入）。真实 SDK 与真实
api_server 的实证由 ``mineru_sdk_contract/`` 承担。
"""

from __future__ import annotations

import json
import sys
import types
from pathlib import Path

import httpx
import pytest
from packaging.version import Version
from vibeocr.runtime.recognition import mineru_server_contract as contract
from vibeocr.runtime.recognition.mineru_config import MineruConfigError
from vibeocr.runtime_contracts import ErrorCode

# 真实 4.1.3 api_server 的 /v1/health 正文（HealthResponse/HealthFeatures 缺省）。
REAL_4_1_3_HEALTH = {
    "status": "ok",
    "version": "4.1.3",
    "features": {
        "webhook": False,
        "task_output_formats": ["default", "docx", "html", "latex"],
        "sources": ["upload", "url"],
    },
}
# 旧 4.0.x health：features 是另一套键（无 upload source / 无 default 任务输出）。
LEGACY_4_0_HEALTH = {
    "status": "ok",
    "version": "4.0.2",
    "features": {
        "webhook": False,
        "output_formats": ["markdown", "middle_json", "structured_content", "zip"],
        "sources": ["file_id", "url", "inline"],
    },
}
FIXTURES = Path(__file__).parent / "fixtures" / "mineru4"

REMOTE_URL = "https://mineru.example.com/selfhosted"
REMOTE_KEY = "secret-token-1"


def _health(version: str = "4.2.3", **feature_overrides) -> dict:
    features = {**REAL_4_1_3_HEALTH["features"], **feature_overrides}
    return {"status": "ok", "version": version, "features": features}


def _reject(error: MineruConfigError, reason: str) -> None:
    assert error.code == ErrorCode.VALIDATION_ERROR
    assert error.reason == reason
    assert str(error) == reason


# ---------------------------------------------------------------------------
# 版本范围：依据 Tasks 协议/HealthResponse 首发（4.1.3）与 SDK 主版本 4 锁定
# ---------------------------------------------------------------------------


class TestVersionRange:
    def test_range_constants_state_the_evidence_backed_bounds(self):
        assert contract.MIN_SUPPORTED_VERSION == Version("4.1.3")
        assert contract.MAX_EXCLUSIVE_MAJOR == 5
        assert contract.SUPPORTED_VERSION_RANGE == ">=4.1.3,<5"

    @pytest.mark.parametrize(
        ("version", "supported"),
        [
            ("3.9.9", False),
            ("4.0.2", False),  # 旧 uploads/jobs/files 协议
            ("4.1.2", False),
            ("4.1.3rc1", False),  # 下界前的预发行（4.1.3rc1 < 4.1.3）
            ("4.1.3.dev2", False),
            ("4.1.3", True),  # Tasks 协议/HealthResponse 首发
            ("4.2.3", True),  # 随包锁定版本
            ("4.2.4rc1", True),  # 范围内的预发行按真实版本比较
            ("4.2.3+cpu", True),
            ("4.9.9", True),
            ("5.0.0rc1", False),  # 5.x 预发行（< 5.0.0）不得借 < 5 混入
            ("5.0.0", False),  # 未验证的新主版本
        ],
    )
    def test_bounds(self, version, supported):
        parsed = contract.parse_version(version)
        assert parsed is not None
        assert contract.is_supported_version(parsed) is supported
        assert (contract.check_health_payload(_health(version)) is None) is supported

    @pytest.mark.parametrize(
        "raw",
        [
            None,
            4.2,
            "",
            "four.two.three",
            "4.2.x",
            "4.2.3-",
            "4.2.3-local",
            "4.2.3rc1extra??",
        ],
    )
    def test_unparsable_version_shapes_cannot_be_verified(self, raw):
        assert contract.parse_version(raw) is None

    @pytest.mark.parametrize(
        ("raw", "expected"),
        [
            (" 4.2.3 ", "4.2.3"),
            ("v4.2.3", "4.2.3"),
            ("4.2", "4.2"),
            ("4.3.0rc1", "4.3.0rc1"),
            ("4.2.3.post1", "4.2.3.post1"),
            ("4.2.3+cpu", "4.2.3+cpu"),
            ("4.2.3_dev0", "4.2.3.dev0"),
        ],
    )
    def test_parse_version_keeps_pep440_semantics(self, raw, expected):
        # 预发行/后缀不被截断：按真实版本参与比较，日志回显规范化后的字符串。
        parsed = contract.parse_version(raw)
        assert parsed == Version(expected)
        assert contract.format_version(parsed) == expected


# ---------------------------------------------------------------------------
# health 正文契约：真实形状通过；旧 4.0 / 越界 / 功能缺失拒绝
# ---------------------------------------------------------------------------


class TestHealthPayloadContract:
    def test_real_4_1_3_health_passes(self):
        assert contract.check_health_payload(REAL_4_1_3_HEALTH) is None

    def test_locked_4_2_3_health_passes(self):
        assert contract.check_health_payload(_health("4.2.3")) is None

    def test_legacy_4_0_fixture_is_rejected_as_unsupported_version(self):
        """fixtures/mineru4/health.json 是 4.0.2 时代产物：主版本 4 但无 Tasks 协议。"""
        payload = json.loads((FIXTURES / "health.json").read_text(encoding="utf-8"))
        assert payload["version"].startswith("4.0.")
        assert (
            contract.check_health_payload(payload)
            == contract.REASON_VERSION_UNSUPPORTED
        )
        # 旧实现（仅主版本 == 4）会放行它。
        assert payload["version"].split(".")[0] == "4"

    def test_legacy_feature_keys_cannot_prove_client_contract(self):
        """版本号合法但 features 是旧键：无法证明 upload/default 契约。"""
        payload = {**LEGACY_4_0_HEALTH, "version": "4.2.3"}
        assert (
            contract.check_health_payload(payload)
            == contract.REASON_CONTRACT_UNSUPPORTED
        )

    @pytest.mark.parametrize(
        ("payload", "reason"),
        [
            (None, contract.REASON_CONTRACT_UNSUPPORTED),
            ([], contract.REASON_CONTRACT_UNSUPPORTED),
            ("ok", contract.REASON_CONTRACT_UNSUPPORTED),
            ({}, contract.REASON_CONTRACT_UNSUPPORTED),
            ({"status": "ok"}, contract.REASON_CONTRACT_UNSUPPORTED),
            ({"version": "4.2.x"}, contract.REASON_CONTRACT_UNSUPPORTED),
            ({"version": "4.2.3"}, contract.REASON_CONTRACT_UNSUPPORTED),
            (
                {"version": "4.2.3", "features": None},
                contract.REASON_CONTRACT_UNSUPPORTED,
            ),
            (
                {"version": "4.2.3", "features": "upload"},
                contract.REASON_CONTRACT_UNSUPPORTED,
            ),
            (_health(sources=[]), contract.REASON_CONTRACT_UNSUPPORTED),
            (_health(sources=["url"]), contract.REASON_CONTRACT_UNSUPPORTED),
            (_health(sources="upload"), contract.REASON_CONTRACT_UNSUPPORTED),
            (_health(task_output_formats=[]), contract.REASON_CONTRACT_UNSUPPORTED),
            (
                _health(task_output_formats=["docx", "html"]),
                contract.REASON_CONTRACT_UNSUPPORTED,
            ),
            (
                _health(task_output_formats="default"),
                contract.REASON_CONTRACT_UNSUPPORTED,
            ),
            (_health("5.0.0"), contract.REASON_VERSION_UNSUPPORTED),
            (_health("4.0.2"), contract.REASON_VERSION_UNSUPPORTED),
            (_health("4.1.2"), contract.REASON_VERSION_UNSUPPORTED),
        ],
        ids=[
            "none",
            "list",
            "string",
            "empty",
            "no-version",
            "unparsable-version",
            "missing-features",
            "null-features",
            "string-features",
            "empty-sources",
            "url-only-sources",
            "string-sources",
            "empty-formats",
            "no-default-format",
            "string-formats",
            "major-5",
            "legacy-4-0",
            "below-floor",
        ],
    )
    def test_rejections(self, payload, reason):
        assert contract.check_health_payload(payload) == reason


# ---------------------------------------------------------------------------
# 状态码映射：404/405 复用接口不兼容，401/403 复用鉴权失败，503 未就绪
# ---------------------------------------------------------------------------


class TestClassifyHealthResponse:
    @pytest.mark.parametrize(
        ("status", "reason"),
        [
            (401, contract.REASON_AUTHENTICATION_FAILED),
            (403, contract.REASON_AUTHENTICATION_FAILED),
            (404, contract.REASON_ENDPOINT_INCOMPATIBLE),
            (405, contract.REASON_ENDPOINT_INCOMPATIBLE),
            (503, contract.REASON_NOT_READY),
            (301, contract.REASON_UNREACHABLE),
            (302, contract.REASON_UNREACHABLE),
            (307, contract.REASON_UNREACHABLE),
            (500, contract.REASON_UNREACHABLE),
            (502, contract.REASON_UNREACHABLE),
            (204, contract.REASON_UNREACHABLE),
        ],
    )
    def test_non_200_statuses_map_to_stable_reasons(self, status, reason):
        # 状态码判定先于正文：网关错误页即使带 version 也不改变结论。
        with pytest.raises(MineruConfigError) as caught:
            contract.classify_health_response(status, _health("4.2.3"))
        _reject(caught.value, reason)

    def test_200_with_contract_health_returns_payload(self):
        assert (
            contract.classify_health_response(200, REAL_4_1_3_HEALTH)
            == REAL_4_1_3_HEALTH
        )

    def test_200_with_unverified_body_is_rejected(self):
        with pytest.raises(MineruConfigError) as caught:
            contract.classify_health_response(200, LEGACY_4_0_HEALTH)
        _reject(caught.value, contract.REASON_VERSION_UNSUPPORTED)
        with pytest.raises(MineruConfigError) as caught:
            contract.classify_health_response(200, None)
        _reject(caught.value, contract.REASON_CONTRACT_UNSUPPORTED)


# ---------------------------------------------------------------------------
# verify_remote_server：URL 拼接、同源 Bearer、脱敏、不跟随重定向、代理决策
# ---------------------------------------------------------------------------


def _serve(monkeypatch, handler, captured: dict | None = None) -> None:
    """让生产 verify_remote_server 走 MockTransport，并记录 httpx.Client 构造参数。"""
    real_client = httpx.Client

    def recording_client(**kwargs):
        if captured is not None:
            captured.update(kwargs)
        kwargs["transport"] = httpx.MockTransport(handler)
        return real_client(**kwargs)

    monkeypatch.setattr(contract.httpx, "Client", recording_client)


def _install_fake_sdk(monkeypatch, decision: bool) -> list[str]:
    """注入只含 should_trust_env_for_url 的假 SDK 模块，记录被查询的 URL。"""
    asked: list[str] = []
    api_client = types.ModuleType("mineru.parser.api_client")
    api_client.should_trust_env_for_url = lambda url: asked.append(url) or decision
    parser = types.ModuleType("mineru.parser")
    parser.api_client = api_client
    mineru = types.ModuleType("mineru")
    mineru.parser = parser
    monkeypatch.setitem(sys.modules, "mineru", mineru)
    monkeypatch.setitem(sys.modules, "mineru.parser", parser)
    monkeypatch.setitem(sys.modules, "mineru.parser.api_client", api_client)
    return asked


class TestVerifyRemoteServer:
    def test_passes_and_returns_real_health(self, monkeypatch):
        seen: list[httpx.Request] = []

        def handler(request: httpx.Request) -> httpx.Response:
            seen.append(request)
            return httpx.Response(200, json=REAL_4_1_3_HEALTH)

        _serve(monkeypatch, handler)
        payload = contract.verify_remote_server(
            REMOTE_URL, api_key=REMOTE_KEY, trust_env=False
        )
        assert payload == REAL_4_1_3_HEALTH
        assert len(seen) == 1
        assert str(seen[0].url) == f"{REMOTE_URL}/v1/health"
        assert seen[0].method == "GET"
        # 与 SDK 相同格式的同源 Bearer。
        assert seen[0].headers["Authorization"] == f"Bearer {REMOTE_KEY}"

    @pytest.mark.parametrize(
        ("api_url", "expected"),
        [
            ("https://mineru.example.com", "https://mineru.example.com/v1/health"),
            ("https://mineru.example.com/", "https://mineru.example.com/v1/health"),
            (
                "https://host.example/internal/mineru/",
                "https://host.example/internal/mineru/v1/health",
            ),
        ],
        ids=["root", "trailing-slash", "reverse-proxy-prefix"],
    )
    def test_health_path_matches_sdk_root_composition(
        self, monkeypatch, api_url, expected
    ):
        seen: list[str] = []

        def handler(request: httpx.Request) -> httpx.Response:
            seen.append(str(request.url))
            return httpx.Response(200, json=_health("4.2.3"))

        _serve(monkeypatch, handler)
        contract.verify_remote_server(api_url, trust_env=False)
        assert seen == [expected]
        assert contract.health_url(api_url) == expected

    def test_no_authorization_header_without_key(self, monkeypatch):
        seen: list[httpx.Request] = []

        def handler(request: httpx.Request) -> httpx.Response:
            seen.append(request)
            return httpx.Response(200, json=_health("4.2.3"))

        _serve(monkeypatch, handler)
        contract.verify_remote_server(REMOTE_URL, api_key="", trust_env=False)
        assert "Authorization" not in seen[0].headers

    def test_transport_failure_is_unreachable_without_echoing_url(self, monkeypatch):
        def handler(request: httpx.Request) -> httpx.Response:
            raise httpx.ConnectError(
                f"cannot connect to {request.url}", request=request
            )

        _serve(monkeypatch, handler)
        with pytest.raises(MineruConfigError) as caught:
            contract.verify_remote_server(
                REMOTE_URL, api_key=REMOTE_KEY, trust_env=False
            )
        _reject(caught.value, contract.REASON_UNREACHABLE)
        assert REMOTE_URL not in str(caught.value)
        assert REMOTE_KEY not in str(caught.value)
        # httpx 异常消息携带 URL：不链接异常链。
        assert caught.value.__cause__ is None
        assert caught.value.__suppress_context__ is True

    @pytest.mark.parametrize(
        ("status", "body", "reason"),
        [
            (200, LEGACY_4_0_HEALTH, contract.REASON_VERSION_UNSUPPORTED),
            (200, _health("5.0.0"), contract.REASON_VERSION_UNSUPPORTED),
            (
                200,
                {**_health("4.2.3"), "features": {"sources": ["url"]}},
                contract.REASON_CONTRACT_UNSUPPORTED,
            ),
            (200, b"<html>gateway login</html>", contract.REASON_CONTRACT_UNSUPPORTED),
            (
                503,
                {"error": {"code": "model_not_ready", "message": "secret"}},
                contract.REASON_NOT_READY,
            ),
            (404, {"detail": REMOTE_URL}, contract.REASON_ENDPOINT_INCOMPATIBLE),
            (
                401,
                {"error": {"code": "invalid_api_key", "message": REMOTE_KEY}},
                contract.REASON_AUTHENTICATION_FAILED,
            ),
        ],
        ids=[
            "legacy-4-0",
            "major-5",
            "no-upload",
            "non-json",
            "not-ready",
            "not-found",
            "unauthorized",
        ],
    )
    def test_rejections_never_echo_url_key_or_server_body(
        self, monkeypatch, status, body, reason
    ):
        def handler(request: httpx.Request) -> httpx.Response:
            if isinstance(body, bytes):
                return httpx.Response(
                    status, content=body, headers={"Content-Type": "text/html"}
                )
            return httpx.Response(status, json=body)

        _serve(monkeypatch, handler)
        with pytest.raises(MineruConfigError) as caught:
            contract.verify_remote_server(
                REMOTE_URL, api_key=REMOTE_KEY, trust_env=False
            )
        _reject(caught.value, reason)
        for secret in (REMOTE_URL, REMOTE_KEY, "secret", "gateway login"):
            assert secret not in str(caught.value)

    def test_redirect_is_not_followed(self, monkeypatch):
        seen: list[str] = []

        def handler(request: httpx.Request) -> httpx.Response:
            seen.append(str(request.url))
            return httpx.Response(
                301, headers={"Location": "https://other.example.com/v1/health"}
            )

        captured: dict = {}
        _serve(monkeypatch, handler, captured)
        with pytest.raises(MineruConfigError) as caught:
            contract.verify_remote_server(
                REMOTE_URL, api_key=REMOTE_KEY, trust_env=False
            )
        _reject(caught.value, contract.REASON_UNREACHABLE)
        # 只探测了配置的根地址；Bearer 不会随重定向发往其它 origin。
        assert seen == [f"{REMOTE_URL}/v1/health"]
        assert captured["follow_redirects"] is False
        assert captured["timeout"] == contract.HEALTH_TIMEOUT_SECONDS

    def test_logs_only_reason_status_and_parsed_version(self, monkeypatch, caplog):
        def handler(request: httpx.Request) -> httpx.Response:
            return httpx.Response(
                200, json={**_health("4.0.2"), "echo": f"{REMOTE_URL} {REMOTE_KEY}"}
            )

        _serve(monkeypatch, handler)
        with caplog.at_level("WARNING", logger=contract.__name__):
            with pytest.raises(MineruConfigError):
                contract.verify_remote_server(
                    REMOTE_URL, api_key=REMOTE_KEY, trust_env=False
                )
        messages = [record.getMessage() for record in caplog.records]
        assert any(
            "mineru_server_version_unsupported" in message and "4.0.2" in message
            for message in messages
        )
        assert not any(
            REMOTE_URL in message or REMOTE_KEY in message for message in messages
        )

    @pytest.mark.parametrize("decision", [True, False])
    def test_trust_env_defaults_to_the_sdk_decision(self, monkeypatch, decision):
        """探测与 SDK 客户端走同一代理路径：由 SDK 的 should_trust_env_for_url 决定。"""
        asked = _install_fake_sdk(monkeypatch, decision)
        captured: dict = {}
        _serve(
            monkeypatch,
            lambda request: httpx.Response(200, json=_health("4.2.3")),
            captured,
        )
        contract.verify_remote_server(REMOTE_URL, api_key=REMOTE_KEY)
        assert asked == [REMOTE_URL]
        assert captured["trust_env"] is decision

    def test_explicit_trust_env_does_not_import_the_sdk(self, monkeypatch):
        def explode(url: str) -> bool:
            raise AssertionError("SDK proxy decision must not be consulted")

        monkeypatch.setattr(contract, "sdk_trust_env_for", explode)
        captured: dict = {}
        _serve(
            monkeypatch,
            lambda request: httpx.Response(200, json=_health("4.2.3")),
            captured,
        )
        contract.verify_remote_server("http://127.0.0.1:8000", trust_env=False)
        assert captured["trust_env"] is False
