"""验证 Next Velopack Portable 与单产品 identity 资产。"""

from __future__ import annotations

import hashlib
import json
import os
import subprocess
import sys
import tempfile
import zipfile
from collections.abc import Iterable
from pathlib import Path

try:
    from scripts.verify_release_assets import verify_release_assets
except ModuleNotFoundError:  # 直接执行 scripts/release_smoke.py
    from verify_release_assets import verify_release_assets

# 新产品不携带任何模型权重。下面是精确清单：命中的是模型身份目录名或
# 权重文件名，而不是按扩展名一刀切——运行库自带的 magika/onnxruntime 样例
# *.onnx 属于合法运行库资源，不得被误拒。
_MODEL_PACK_ARCHIVE_PREFIX = "vibeocr-paddle-models-"
_PADDLE_ONNX_NAMESPACE = "paddlex-onnx-3.7.2"
# 任务点名的非 Paddle 资产，以及 MinerU 按需下载的模型仓库名。
_EXTERNAL_MODEL_SEGMENTS = frozenset(
    {
        "PP-DocLayoutV4_onnx",
        "PaddleOCR-VL-1.8-GGUF",
        "PP-DocLayoutV2",
        "MinerU-4_models_onnx",
        "MinerU-4_models_torch",
        "MinerU2.5-Pro-2605-1.2B",
        "MinerU2.5-Pro-2605-1.2B-GGUF",
    }
)
_EXTERNAL_MODEL_WEIGHTS = frozenset(
    {
        "PaddleOCR-VL-1.8-GGUF.gguf",
        "PaddleOCR-VL-1.8-GGUF-mmproj.gguf",
        "ch_PP-OCRv6_tiny_det_infer.onnx",
        "ch_PP-OCRv6_small_rec_infer.onnx",
        "seal_PP-OCRv4_det_infer.onnx",
        "PP-FormulaNet_plus-M.onnx",
        "PP-FormulaNet_plus-M.pth",
        "slanet-plus.onnx",
        "unet.onnx",
        "MinerU2.5-Pro-2605-1.2B-Q8_0.gguf",
        "mmproj-MinerU2.5-Pro-2605-1.2B-Q8_0.gguf",
    }
)


def _model_asset_identities() -> tuple[frozenset[str], frozenset[str]]:
    """模型身份目录名与权重文件名；Paddle 部分派生自冻结清单（单一真值）。"""
    from importlib.resources import files

    catalog = json.loads(
        files("vibeocr.runtime.environments")
        .joinpath("paddle_onnx_models.json")
        .read_text(encoding="utf-8")
    )["models"]
    segments = {segment.casefold() for segment in _EXTERNAL_MODEL_SEGMENTS} | {
        _PADDLE_ONNX_NAMESPACE.casefold()
    }
    weights = {weight.casefold() for weight in _EXTERNAL_MODEL_WEIGHTS}
    for name, entry in catalog.items():
        segments.add(name.casefold())
        segments.add(str(entry["repo_id"]).rsplit("/", 1)[-1].casefold())
        for scope in entry["sources"].values():
            for file_entry in scope["files"]:
                if str(file_entry["path"]).lower().endswith(".onnx"):
                    # 配套 yml/json 是配置而非权重，不计入。
                    weights.add(str(file_entry["path"]).rsplit("/", 1)[-1].casefold())
    return frozenset(segments), frozenset(weights)


def _bundled_model_assets(members: Iterable[str]) -> list[str]:
    """返回归档内命中的随包模型资产（精确清单，不按扩展名一刀切）。"""
    segments, weights = _model_asset_identities()
    hits: list[str] = []
    for member in members:
        posix = member.replace("\\", "/").casefold()
        name = posix.rsplit("/", 1)[-1]
        if (
            set(part for part in posix.split("/") if part) & segments
            or name in weights
            or (name.startswith(_MODEL_PACK_ARCHIVE_PREFIX) and name.endswith(".zip"))
        ):
            hits.append(member)
    return sorted(hits)


def _verify_no_bundled_models(archives: dict[str, Path]) -> None:
    for label, path in archives.items():
        with zipfile.ZipFile(path) as package:
            hits = _bundled_model_assets(package.namelist())
        if hits:
            raise ValueError(
                f"{label} bundles model assets that must be resolved on demand "
                f"at runtime: {hits}"
            )


def _extract_product(archive: Path, destination: Path) -> Path:
    root = destination.resolve()
    with zipfile.ZipFile(archive) as package:
        for member in package.infolist():
            target = (root / member.filename).resolve()
            try:
                target.relative_to(root)
            except ValueError as error:
                raise ValueError(
                    f"release archive entry escapes the product root: {member.filename}"
                ) from error
            package.extract(member, root)
    roots = [path for path in root.iterdir() if path.is_dir()]
    return roots[0] if len(roots) == 1 else root


def _digest(path: Path, algorithm: str) -> str:
    digest = hashlib.new(algorithm)
    with path.open("rb") as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest().upper()


def _verify_velopack_feed(artifacts: Path, version: str) -> tuple[Path, Path | None]:
    full = artifacts / f"VibeOCRNext-{version}-full.nupkg"
    delta = artifacts / f"VibeOCRNext-{version}-delta.nupkg"
    document = json.loads((artifacts / "releases.win.json").read_text(encoding="utf-8"))
    assets = document.get("Assets") if isinstance(document, dict) else None
    if not isinstance(assets, list) or not all(
        isinstance(asset, dict) for asset in assets
    ):
        raise ValueError("Velopack feed assets are invalid")
    current = [
        asset
        for asset in assets
        if asset.get("PackageId") == "VibeOCRNext" and asset.get("Version") == version
    ]
    expected_paths = {"Full": full}
    if delta.is_file():
        expected_paths["Delta"] = delta
    if {asset.get("Type") for asset in current} != set(expected_paths) or len(
        current
    ) != len(expected_paths):
        raise ValueError("Velopack feed must bind the current full and optional delta")
    for asset in current:
        path = expected_paths[asset["Type"]]
        expected = {
            "FileName": path.name,
            "SHA1": _digest(path, "sha1"),
            "SHA256": _digest(path, "sha256"),
            "Size": path.stat().st_size,
        }
        if any(asset.get(field) != value for field, value in expected.items()):
            raise ValueError(f"Velopack feed does not bind {asset['Type']} package")
    historical = [asset for asset in assets if asset not in current]
    if historical:
        raise ValueError("published Velopack feed must not contain historical assets")
    return full, delta if delta.is_file() else None


def _verify_runtime_code(product_root: Path, version: str, python_version: str) -> None:
    tree_python = product_root / "runtime" / "env" / "runtime-env" / "python.exe"
    if not tree_python.is_file():
        raise ValueError("product runtime is missing its bound python.exe")
    tree_script = (
        "import importlib.metadata, platform, sys\n"
        "assert importlib.metadata.version('vibeocr-next-runtime')=="
        "sys.argv[1]\n"
        "import vibeocr.runtime.host.main\n"
        "import vibeocr.runtime_contracts\n"
        "from pathlib import Path\n"
        "from mineru.kit.vlm_server.llama_cpp_server import llama_server_binary\n"
        "binary = llama_server_binary().resolve(strict=True)\n"
        "assert binary.is_file() and binary.is_relative_to(Path(sys.prefix).resolve()), binary\n"
        "assert platform.python_version() == sys.argv[2], platform.python_version()\n"
    )
    subprocess.run(
        [str(tree_python), "-I", "-B", "-c", tree_script, version, python_version],
        check=True,
        timeout=120,
        cwd=product_root,
    )


def _verify_bootstrapper(product_root: Path) -> None:
    command = [str(product_root / "VibeOCR.exe"), "--self-test-prerequisites"]
    environment = os.environ.copy()
    environment.pop("VIBEOCR_NEXT_TEST_MODE", None)
    subprocess.run(command, check=True, timeout=30, cwd=product_root, env=environment)

    def expect_failure(exit_code: int, diagnostic: bytes) -> None:
        result = subprocess.run(
            command, capture_output=True, timeout=30, cwd=product_root, env=environment
        )
        if result.returncode != exit_code or diagnostic not in result.stderr:
            raise ValueError(
                f"Bootstrapper failure should report {diagnostic!r} and exit {exit_code}; "
                f"got exit {result.returncode}: {result.stderr!r}"
            )

    # Move originals within the temporary extraction. A root-level extra file
    # would fail the layout check before reaching the WebView2 version check.
    velopack = product_root / "Velopack.dll"
    backup = product_root / "app/Velopack.dll.smoke-backup"
    velopack.rename(backup)
    try:
        expect_failure(5, b"Velopack.dll")
        velopack.write_bytes(b"invalid managed assembly")
        expect_failure(5, b"Velopack.dll")
    finally:
        backup.replace(velopack)

    # 系统 Evergreen WebView2 检测 seam：注入非四段版本必须按未安装
    # 报修（exit 2 + webview2.evergreen-missing），注入合法版本时该项
    # 通过（后续检查继续）；不再随包分发运行库，无随包缺损路径。
    evergreen_env = dict(environment)
    evergreen_env["VIBEOCR_TEST_EVERGREEN_WEBVIEW2_VERSION"] = "not-a-version"
    result = subprocess.run(
        command, capture_output=True, timeout=30, cwd=product_root, env=evergreen_env
    )
    if result.returncode != 2 or b"webview2.evergreen-missing" not in result.stderr:
        raise ValueError(
            "Bootstrapper failure should report webview2.evergreen-missing and "
            f"exit 2; got exit {result.returncode}: {result.stderr!r}"
        )

    # #321：UI.Xaml 缺失时必须显式报修（exit 2），不能放行后让
    # apphost 异步退出且无报修。
    xaml = product_root / "app/Microsoft.UI.Xaml.dll"
    backup = xaml.with_suffix(".dll.smoke-backup")
    xaml.rename(backup)
    try:
        expect_failure(2, b"Microsoft.UI.Xaml.dll")
    finally:
        backup.replace(xaml)

    # CoreLib 是 CLR 启动必需；缺失必须报修。
    corelib = product_root / "app/System.Private.CoreLib.dll"
    backup = corelib.with_suffix(".dll.smoke-backup")
    corelib.rename(backup)
    try:
        expect_failure(2, b"System.Private.CoreLib.dll")
    finally:
        backup.replace(corelib)

    # runtimeconfig 缺失或语法/结构损坏都必须报修，不能放行。
    runtime_config = product_root / "app/VibeOCR.WinUI.runtimeconfig.json"
    backup = runtime_config.with_suffix(".json.smoke-backup")
    runtime_config.rename(backup)
    try:
        expect_failure(2, b"VibeOCR.WinUI.runtimeconfig.json")
        runtime_config.write_bytes(b"{")
        expect_failure(2, b"VibeOCR.WinUI.runtimeconfig.json")
        for field, value in (("framework", {}), ("frameworks", [])):
            conflicting = json.loads(backup.read_text(encoding="utf-8"))
            conflicting["runtimeOptions"][field] = value
            runtime_config.write_text(json.dumps(conflicting), encoding="utf-8")
            expect_failure(2, b"VibeOCR.WinUI.runtimeconfig.json")
    finally:
        backup.replace(runtime_config)

    application = product_root / "app/VibeOCR.WinUI.exe"
    backup = application.with_suffix(".exe.smoke-backup")
    application.rename(backup)
    try:
        application.write_bytes(b"invalid app image")
        expect_failure(3, b"app.invalid-image")
    finally:
        backup.replace(application)


def verify(artifacts: Path, version: str) -> None:
    portable_name = f"VibeOCRNext-v{version}-win-x64.zip"
    names = verify_release_assets(
        artifacts,
        required=(
            portable_name,
            "releases.win.json",
            "product-identity.json",
            "SBOM.spdx.json",
        ),
        require_one=("VibeOCRNext-*-full.nupkg",),
        require_index=False,
    )
    identity = json.loads(
        (artifacts / "product-identity.json").read_text(encoding="utf-8")
    )
    project = identity.get("project", {})
    if (
        project.get("component") != "next"
        or project.get("repository") != "FelixJI/vibeocr-next"
        or project.get("version") != version
        or len(str(project.get("source_sha", ""))) != 40
    ):
        raise ValueError("Next product identity does not bind this candidate")
    full, delta = _verify_velopack_feed(artifacts, version)
    expected_names = {
        full.name,
        portable_name,
        "releases.win.json",
        "product-identity.json",
        "SBOM.spdx.json",
    }
    if delta is not None:
        expected_names.add(delta.name)
    if set(names) != expected_names:
        raise ValueError(
            "release asset set mismatch; "
            f"expected={sorted(expected_names)}, actual={sorted(names)}"
        )
    # 在任何解包/子进程之前先审查两个正式归档的成员清单。
    _verify_no_bundled_models(
        {portable_name: artifacts / portable_name, full.name: full}
    )
    root = Path(os.environ.get("AUTOMATION_PROJECT_ROOT", Path(__file__).parents[1]))
    with tempfile.TemporaryDirectory(prefix="vibeocr-release-smoke-") as temporary:
        extracted = Path(temporary)
        product_root = _extract_product(artifacts / portable_name, extracted)
        embedded_identity = json.loads(
            (product_root / "app/metadata/component-identities.json").read_text(
                encoding="utf-8"
            )
        )
        if embedded_identity != identity:
            raise ValueError("Portable product identity differs from release asset")
        python_lock = json.loads(
            (root / "config/runtime/python-runtime.lock.json").read_bytes()
        )
        _verify_runtime_code(product_root, version, python_lock["version"])
        _verify_bootstrapper(product_root)
        # Run the real Supervisor against the extracted portable product before
        # WebView initializes any mutable state. The copy gets a separate root.
        with tempfile.TemporaryDirectory(prefix="vibeocr-ocr-") as work:
            subprocess.run(
                [
                    sys.executable,
                    str(root / "scripts/run_ci_command.py"),
                    "--label",
                    "runtime-candidate-smoke",
                    "--timeout-seconds",
                    "900",
                    "--",
                    "pwsh",
                    "-File",
                    str(root / "scripts/smoke_runtime_candidate.ps1"),
                    "-ProductRoot",
                    str(product_root),
                    "-WorkRoot",
                    work,
                ],
                check=True,
                # Exercise one pinned provider consistently on hosted runners.
                # Only the isolated test process inherits this selection.
                env={**os.environ, "PADDLE_PDX_MODEL_SOURCE": "huggingface"},
            )
        # pwsh 的有效 TEMP 必须与本进程实际解包目录一致（TMPDIR/TEMP
        # 可能指向不同根）；smoke 据此逐层校验复用树的精确归属。
        temp_parent = str(extracted.resolve().parent)
        subprocess.run(
            [
                "pwsh",
                "-File",
                str(root / "scripts/smoke_web_workbench.ps1"),
                "-ProductRoot",
                str(product_root),
                # 复用上方已完整解包并校验过的 current 树,避免对预构建
                # Runtime 再做一次整树复制。
                "-ReuseUnpackedProduct",
            ],
            check=True,
            # 预构建树冷启动（解释器树首启 + WebView2 初始化）实测可超
            # 120s。WebView 启动预算与上面的模型准备预算独立。
            timeout=300,
            env=os.environ
            | {
                "TEMP": temp_parent,
                "TMP": temp_parent,
                "HTTP_PROXY": "http://127.0.0.1:1",
                "HTTPS_PROXY": "http://127.0.0.1:1",
                "NO_PROXY": "localhost,127.0.0.1,::1",
                "HF_HUB_OFFLINE": "1",
            },
        )


if __name__ == "__main__":
    try:
        verify(
            Path(os.environ["AUTOMATION_ARTIFACTS_DIR"]).resolve(),
            os.environ["AUTOMATION_VERSION"],
        )
    except (
        KeyError,
        OSError,
        ValueError,
        json.JSONDecodeError,
        subprocess.CalledProcessError,
        subprocess.TimeoutExpired,
    ) as exc:
        print(f"::error::{exc}", file=sys.stderr)
        raise SystemExit(1)
