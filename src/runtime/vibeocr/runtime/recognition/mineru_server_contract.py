"""MinerU 服务端版本范围与 ``GET /v1/health`` 契约（本地子进程与远程自部署共用）。

范围 ``4.1.3 <= version < 5``：随包 SDK 锁定 ``mineru==4.2.3``，其
``MineruApiClient`` 只讲 Tasks 协议（``/v1/tasks``、upload、default 输出），
该协议与 ``HealthResponse`` 自 4.1.3 起提供；4.0.x 只有旧 uploads/jobs 协议，
5.x 未经本产品验证。版本按 PEP 440 真实语义比较：下界前的预发行
（4.1.3rc1）与 5.x 预发行（5.0.0rc1）一律拒绝。探测（设置页“验证并准备”）
与运行时解析共用同一门禁；错误与日志只含 reason / 状态码 / 版本号，不回显
URL、API Key 或服务端正文。
"""

from __future__ import annotations

import logging

import httpx
from packaging.version import InvalidVersion, Version
from vibeocr.runtime.recognition.mineru_config import MineruConfigError
from vibeocr.runtime_contracts import ErrorCode

_logger = logging.getLogger(__name__)

MIN_SUPPORTED_VERSION = Version("4.1.3")
MAX_EXCLUSIVE_MAJOR = 5
SUPPORTED_VERSION_RANGE = ">=4.1.3,<5"

HEALTH_PATH = "/v1/health"
#: 健康探测超时（秒）：独立于解析用的 MINERU_HTTP_TOTAL，门禁不得久等。
HEALTH_TIMEOUT_SECONDS = 10.0

# 客户端契约：SDK 建任务恒请求 default 输出格式、经 upload source 上传字节。
REQUIRED_SOURCES = ("upload",)
REQUIRED_TASK_OUTPUT_FORMATS = ("default",)

# 稳定 reason 码（C# 白名单按同名键本地化）。
REASON_UNREACHABLE = "mineru_server_unreachable"
REASON_NOT_READY = "mineru_server_not_ready"
REASON_VERSION_UNSUPPORTED = "mineru_server_version_unsupported"
REASON_CONTRACT_UNSUPPORTED = "mineru_server_contract_unsupported"
# 复用既有远程配置 reason（与 mineru_api._classify_sdk_exception 同义）。
REASON_AUTHENTICATION_FAILED = "mineru_api_authentication_failed"
REASON_ENDPOINT_INCOMPATIBLE = "mineru_api_endpoint_incompatible"


def parse_version(raw: object) -> Version | None:
    """PEP 440 解析；非字符串或无法解析返回 ``None``（视为无法验证）。"""
    if not isinstance(raw, str):
        return None
    try:
        return Version(raw.strip())
    except InvalidVersion:
        return None


def format_version(version: Version) -> str:
    return str(version)


def is_supported_version(version: Version) -> bool:
    # 4.1.3rc1 < 4.1.3 落在下界前；5.0.0rc1 < 5.0.0 不能借 ``< 5`` 混入。
    return version >= MIN_SUPPORTED_VERSION and version.major < MAX_EXCLUSIVE_MAJOR


def _declares_all(value: object, required: tuple[str, ...]) -> bool:
    return isinstance(value, list) and all(item in value for item in required)


def check_health_payload(payload: object) -> str | None:
    """校验 ``/v1/health`` 正文；满足返回 ``None``，否则返回稳定 reason。

    非对象 / 版本无法解析 / 未声明 upload source 与 default 输出格式 →
    ``mineru_server_contract_unsupported``；版本越界 →
    ``mineru_server_version_unsupported``。
    """
    if not isinstance(payload, dict):
        return REASON_CONTRACT_UNSUPPORTED
    version = parse_version(payload.get("version"))
    if version is None:
        return REASON_CONTRACT_UNSUPPORTED
    if not is_supported_version(version):
        return REASON_VERSION_UNSUPPORTED
    features = payload.get("features")
    if not isinstance(features, dict):
        return REASON_CONTRACT_UNSUPPORTED
    if not _declares_all(features.get("sources"), REQUIRED_SOURCES):
        return REASON_CONTRACT_UNSUPPORTED
    if not _declares_all(
        features.get("task_output_formats"), REQUIRED_TASK_OUTPUT_FORMATS
    ):
        return REASON_CONTRACT_UNSUPPORTED
    return None


def sdk_trust_env_for(url: str) -> bool:
    """与官方 SDK 相同的代理决策（公开 ``should_trust_env_for_url``）：探测与
    解析必须走同一网络路径，否则仅经代理可达的服务器会被误判为不可达。"""
    from mineru.parser.api_client import should_trust_env_for_url

    return bool(should_trust_env_for_url(url))


def health_url(api_url: str) -> str:
    """与 SDK 相同的根地址拼接：去尾斜杠后追加 ``/v1/health``（反代前缀保留）。"""
    return f"{api_url.rstrip('/')}{HEALTH_PATH}"


def classify_health_response(status_code: int, payload: object) -> dict:
    """把 ``/v1/health`` 的状态码与正文映射为契约结论；不满足即抛脱敏配置错误。"""
    if status_code in (401, 403):
        raise MineruConfigError(
            ErrorCode.VALIDATION_ERROR, REASON_AUTHENTICATION_FAILED
        )
    if status_code in (404, 405):
        raise MineruConfigError(
            ErrorCode.VALIDATION_ERROR, REASON_ENDPOINT_INCOMPATIBLE
        )
    if status_code == 503:
        # 4.1.3+ 服务端模型预载失败/未完成时 health 回 503（ErrorResponse）。
        raise MineruConfigError(ErrorCode.VALIDATION_ERROR, REASON_NOT_READY)
    if status_code != 200:
        # 重定向、网关/5xx 等：端点未按契约回应健康检查。
        raise MineruConfigError(ErrorCode.VALIDATION_ERROR, REASON_UNREACHABLE)
    reason = check_health_payload(payload)
    if reason is not None:
        raise MineruConfigError(ErrorCode.VALIDATION_ERROR, reason)
    assert isinstance(payload, dict)
    return payload


def _decode_json(response: httpx.Response) -> object:
    try:
        return response.json()
    except ValueError:
        return None


def verify_remote_server(
    api_url: str,
    *,
    api_key: str = "",
    trust_env: bool | None = None,
    transport: httpx.BaseTransport | None = None,
) -> dict:
    """远程门禁：``GET {api_url}/v1/health`` 并按契约校验，返回通过的 health 正文。

    代理决策缺省与 SDK 对齐（``trust_env=None`` → :func:`sdk_trust_env_for`）；
    ``transport`` 仅供测试注入。鉴权头与 SDK 同格式（同源 Bearer）：经强制
    鉴权的网关部署时只有携带 key 才能完成验证；不跟随重定向。失败抛
    :class:`MineruConfigError`，异常消息只是 reason 码。
    """
    url = health_url(api_url)
    headers = {"Authorization": f"Bearer {api_key}"} if api_key else {}
    if trust_env is None:
        trust_env = sdk_trust_env_for(api_url)
    try:
        with httpx.Client(
            timeout=HEALTH_TIMEOUT_SECONDS,
            trust_env=trust_env,
            follow_redirects=False,
            transport=transport,
        ) as client:
            response = client.get(url, headers=headers)
    except httpx.HTTPError:
        _logger.warning("[MinerU] remote health probe: %s", REASON_UNREACHABLE)
        # httpx 异常消息携带 URL：不链接异常链，避免 URL 进入日志/异常树。
        raise MineruConfigError(
            ErrorCode.VALIDATION_ERROR, REASON_UNREACHABLE
        ) from None
    payload = _decode_json(response)
    try:
        return classify_health_response(response.status_code, payload)
    except MineruConfigError as exc:
        version = (
            parse_version(payload.get("version")) if isinstance(payload, dict) else None
        )
        _logger.warning(
            "[MinerU] remote health rejected: reason=%s status=%s version=%s",
            exc.reason,
            response.status_code,
            format_version(version) if version is not None else "unparsed",
        )
        raise
