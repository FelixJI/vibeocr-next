"""验证内部 wheel 真实导出新增 documents/utils helper，并由既有套件覆盖其真实行为。

用法（以当前 cwd 为待验证仓库根）::

    uv run --frozen python scripts/check_export_wheel.py html_images [other_helper ...]

``uv build --wheel`` 后用 ``uv pip install --offline --no-deps`` 装进临时目录，再以
``-I -S`` 重新调用本脚本子模式：先确认每个 helper 只从安装目录的精确 ``.py`` 导入
（此时没有 editable 或项目依赖），再加入父环境 sysconfig 的 purelib/platlib（不加载
editable ``.pth``），在临时 cwd 运行 ``test_export_service_extra.py``，并用 call 事件
确认每个 helper 至少有一个函数在已安装文件内执行。任一步失败都显式非零退出。
"""

from __future__ import annotations

import importlib
import subprocess
import sys
import sysconfig
import tempfile
from pathlib import Path

PACKAGE = "vibeocr.runtime.documents.utils"
SUITE = "tests/python/runtime/services/test_export_service_extra.py"


def fail(message: str) -> int:
    print(f"::error::{message}", file=sys.stderr)
    return 1


def probe(site: str, paths: list[str], suite: str, names: list[str]) -> int:
    """子模式（``python -I -S check_export_wheel.py --probe ...``）的退出码。"""
    sys.path.insert(0, site)
    files = {}
    for name in names:
        try:
            module = importlib.import_module(f"{PACKAGE}.{name}")
        except ModuleNotFoundError as error:
            return fail(f"cannot import {PACKAGE}.{name} from the wheel: {error}")
        expected = (Path(site) / PACKAGE.replace(".", "/") / f"{name}.py").resolve()
        if Path(module.__file__).resolve() != expected:
            return fail(f"{name} imported from {module.__file__}, expected {expected}")
        files[module.__file__] = name
    sys.path += paths  # 父环境 purelib/platlib 作为普通目录加入，不处理 .pth
    import pytest

    hit: set[str] = set()

    def record(frame, event, arg):
        if event == "call" and frame.f_code.co_filename in files:
            hit.add(files[frame.f_code.co_filename])
            if hit == set(names):
                sys.setprofile(None)  # 全部命中后立即取消，避免拖慢套件

    sys.setprofile(record)
    code = pytest.main(["-p", "no:cacheprovider", suite])
    sys.setprofile(None)
    missing = sorted(set(names) - hit)
    return fail(f"{SUITE} never executed installed {missing}") if missing else code


def main() -> int:
    if sys.argv[1:2] == ["--probe"]:
        _, _, site, purelib, platlib, suite, *names = sys.argv
        return probe(site, [purelib, platlib], suite, names)
    names, root = sys.argv[1:], Path.cwd().resolve()
    suite = str(root / SUITE)
    if not names or not all(name.isidentifier() for name in names):
        return fail("expected plain helper names such as html_images")
    if not Path(suite).is_file():
        return fail(f"{root} is not a repository root: missing {SUITE}")
    with tempfile.TemporaryDirectory(
        prefix="vibeocr-export-wheel-", ignore_cleanup_errors=True
    ) as temporary:
        work = Path(temporary).resolve()
        dist, site, cwd = (str(work / part) for part in ("dist", "site", "cwd"))
        Path(dist).mkdir()
        Path(cwd).mkdir()
        try:
            subprocess.run(
                ["uv", "build", "--wheel", "--out-dir", dist], cwd=root, check=True
            )
            wheels = list(Path(dist).glob("vibeocr_next_runtime-*.whl"))
            if len(wheels) != 1:
                raise ValueError(f"expected one wheel, got {[w.name for w in wheels]}")
            subprocess.run(
                [
                    "uv",
                    "pip",
                    "install",
                    "--offline",
                    "--no-deps",
                    "--python",
                    sys.executable,
                    "--target",
                    site,
                    wheels[0],
                ],
                cwd=work,
                check=True,
            )
            result = subprocess.run(
                [
                    sys.executable,
                    "-I",
                    "-S",
                    "-B",
                    str(Path(__file__).resolve()),
                    "--probe",
                    site,
                    sysconfig.get_path("purelib"),
                    sysconfig.get_path("platlib"),
                    suite,
                    *names,
                ],
                cwd=cwd,
            )
        except (OSError, ValueError, subprocess.CalledProcessError) as error:
            return fail(str(error))
    if result.returncode:
        return fail(f"{wheels[0].name} failed the installed-wheel probe for {names}")
    print(f"PASS: {names} exported in {wheels[0].name}; executed by {SUITE}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
