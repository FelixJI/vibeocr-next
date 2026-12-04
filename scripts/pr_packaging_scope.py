"""VibeOCR Next 中可将产品打包延后至 main 的改动范围。"""

from __future__ import annotations

import ast
import re
import subprocess
from collections import Counter
from dataclasses import dataclass
from pathlib import Path

RUNTIME = "src/runtime/vibeocr/runtime/"
EXPORT = RUNTIME + "documents/export_service.py"
QR = RUNTIME + "codes/qrcode_service.py"
PROFILE = "src/dotnet/VibeOCR.Platform/Migration/ProfileMigrationClient.cs"
EXPORT_TEST = "tests/python/runtime/services/test_export_service_extra.py"
TESTS = {
    "export": {
        EXPORT_TEST,
        "tests/python/runtime/services/test_mineru4_api.py",
        "tests/python/runtime/supervisor/test_export_publication.py",
    },
    "qr": {
        "tests/python/runtime/services/test_qrcode_service.py",
        "tests/python/runtime/supervisor/test_app_branches.py",
    },
    "profile": {"tests/dotnet/VibeOCR.Platform.Tests/ProfileMigrationClientTests.cs"},
}
FUNCTIONS = {
    EXPORT: {"ExportService._export_html", "ExportService._office_blocks"},
    RUNTIME + "documents/export.py": {"resolve_export_images"},
    RUNTIME + "documents/tables/reducer.py": {"build_result_projections"},
    RUNTIME + "documents/utils/markdown_converter.py": {"extract_plain_text"},
    QR: {"QrcodeService._generate_qr", "QrcodeService._generate_barcode"},
}
OPTIONAL_HELPERS = {
    RUNTIME + "documents/tables/reducer.py": "figure_body_text",
    RUNTIME + "documents/utils/markdown_converter.py": "_PlainTextParser",
}
SPEC = re.compile(r"src/dotnet/VibeOCR\.App/WebAssets/e2e/[^/\\]+\.spec\.ts")
NEW_HELPER = re.compile(RUNTIME + r"documents/utils/([a-z][a-z0-9_]*)\.py")
UTILS = "vibeocr.runtime.documents.utils."
SHA = re.compile(r"[0-9a-f]{40}")
EDIT = re.compile(rb":(100644|100755) \1 [0-9a-f]+ [0-9a-f]+ M")
ADD = re.compile(rb":000000 100644 0+ [0-9a-f]+ A")


@dataclass(frozen=True)
class DeferredPackaging:
    scope: str
    wheel_modules: tuple[str, ...] = ()


def git_output(root: Path, *args: str) -> bytes:
    return subprocess.run(
        ["git", *args], cwd=root, check=True, capture_output=True
    ).stdout


# 允许调整纯数据处理；文件/原生资源、动态装载等调用必须保留原有表达式。
# 新的操作可以先走全量，评审后再扩展。
DATA_CALLS = set(
    "all any bool bytes dict enumerate int isinstance len list max min next set str "
    "super tuple _PlainTextParser figure_body_text escape "
    "data.replace block.get images.get options.get parser.feed parser.close "
    "self.get_starttag_text self.getpos match.end re.finditer base64.b64encode "
    "data.strip text.strip line.strip original_tag.endswith str.join str.join().split "
    "self.parts.append blocks.append parts.append parts.extend base64.b64encode().decode "
    "Path().suffix.lstrip Path().suffix.lstrip().lower "
    "super().__init__ qrcode.QRCode qr.add_data qr.make ImageWriter barcode_class bc.render".split()
)
DATA_IMPORTS = {"base64", "re", "html", "html.parser", "pathlib"}


ImportName = tuple[str, str, str | None]


def import_name(node: ast.Import | ast.ImportFrom, alias: ast.alias) -> ImportName:
    if isinstance(node, ast.Import):
        return alias.name, "", alias.asname
    return "." * node.level + (node.module or ""), alias.name, alias.asname


def imports(tree: ast.AST) -> set[ImportName]:
    return {
        import_name(node, name)
        for node in ast.walk(tree)
        if isinstance(node, (ast.Import, ast.ImportFrom))
        for name in node.names
    }


def call_target(node: ast.expr) -> str:
    """保留调用者和方法名，用 () 表示中间调用，例如 str.join().split。"""
    if isinstance(node, ast.Name):
        return node.id
    if isinstance(node, ast.Constant) and isinstance(node.value, str):
        return "str"
    if isinstance(node, ast.Attribute):
        return f"{call_target(node.value)}.{node.attr}"
    if isinstance(node, ast.Call):
        return f"{call_target(node.func)}()"
    return ""


def other_calls(tree: ast.AST, helper_functions: set[str]) -> Counter[str]:
    calls: Counter[str] = Counter()
    # HTML 配图使用 Path(name).suffix 识别 MIME。构造路径以查找产品资源走全量。
    suffix_paths = {
        n.value
        for n in ast.walk(tree)
        if isinstance(n, ast.Attribute)
        and n.attr == "suffix"
        and isinstance(n.value, ast.Call)
        and isinstance(n.value.func, ast.Name)
        and n.value.func.id == "Path"
    }
    for node in ast.walk(tree):
        if not isinstance(node, ast.Call) or node in suffix_paths:
            continue
        target = call_target(node.func)
        if target not in DATA_CALLS and target not in helper_functions:
            calls[ast.dump(node)] += 1
    return calls


def packaging_references(tree: ast.AST) -> Counter[str]:
    # 拦住只改赋值而保留原 I/O 调用的情况，例如重新定位 HTML 输出文件。
    return Counter(
        ast.dump(n)
        for n in ast.walk(tree)
        if isinstance(n, ast.Name)
        and n.id in {"output_path", "__file__", "__loader__", "__spec__", "__package__"}
    )


def optional_helper(node: ast.stmt, path: str) -> bool:
    if not isinstance(node, (ast.FunctionDef, ast.ClassDef)):
        return False
    if node.name != OPTIONAL_HELPERS.get(path) or node.decorator_list:
        return False
    if isinstance(node, ast.FunctionDef):
        return node.name == "figure_body_text"
    return (
        node.name == "_PlainTextParser"
        and not node.keywords
        and [ast.unparse(base) for base in node.bases] == ["HTMLParser"]
        and all(
            isinstance(item, ast.FunctionDef) and not item.decorator_list
            for item in node.body
        )
    )


def outside_scope(tree: ast.Module, path: str, allowed_imports: set[ImportName]) -> str:
    """抹去登记的函数体和导入，其余 AST（含方法签名、修饰器）必须相同。"""
    keep = []
    for node in tree.body:
        if optional_helper(node, path):
            continue
        if isinstance(node, (ast.Import, ast.ImportFrom)):
            node.names = [
                a for a in node.names if import_name(node, a) not in allowed_imports
            ]
            if not node.names:
                continue
        if isinstance(node, ast.FunctionDef) and node.name in FUNCTIONS[path]:
            node.body = []
        if isinstance(node, ast.ClassDef):
            for method in node.body:
                if (
                    isinstance(method, ast.FunctionDef)
                    and f"{node.name}.{method.name}" in FUNCTIONS[path]
                ):
                    method.body = []
        keep.append(node)
    tree.body = keep
    return ast.dump(tree)


def python_edit(path: str, old: bytes, new: bytes, helpers: set[str]) -> bool:
    before, after = ast.parse(old), ast.parse(new)
    if packaging_references(before) != packaging_references(after):
        return False
    new_imports = imports(after) - imports(before)
    allowed = set()
    helper_functions = set()
    if path.endswith("/markdown_converter.py"):
        allowed.add(("html.parser", "HTMLParser", None))
    if path == EXPORT:
        allowed.update(
            {
                ("base64", "", None),
                ("vibeocr.runtime.documents.tables.reducer", "figure_body_text", None),
            }
        )
        used = {
            n.func.id
            for n in ast.walk(after)
            if isinstance(n, ast.Call) and isinstance(n.func, ast.Name)
        }
        for helper in helpers:
            imported = {
                item
                for item in new_imports
                if item[0] == UTILS + helper and item[1].isidentifier() and not item[2]
            }
            names = {name for _, name, _ in imported}
            if not used.intersection(names):
                return False
            allowed.update(imported)
            helper_functions.update(names)
    if new_imports - allowed or other_calls(after, helper_functions) - other_calls(
        before, helper_functions
    ):
        return False
    return outside_scope(before, path, allowed) == outside_scope(after, path, allowed)


def pure_helper(source: bytes) -> bool:
    tree = ast.parse(source)
    if packaging_references(tree):
        return False
    if any(
        module not in DATA_IMPORTS or name == "*" or alias
        for module, name, alias in imports(tree)
    ):
        return False
    if not all(
        isinstance(n, (ast.FunctionDef, ast.Import, ast.ImportFrom))
        or (
            isinstance(n, ast.Expr)
            and isinstance(n.value, ast.Constant)
            and isinstance(n.value.value, str)
        )
        for n in tree.body
    ):
        return False
    local_names = {
        n.name for n in ast.walk(tree) if isinstance(n, (ast.FunctionDef, ast.ClassDef))
    }
    return not other_calls(tree, local_names)


# 读取 config 的 try 块在同一方法内紧邻 schema/备份/写回逻辑。仅忽略
# 已审阅的读取和解码语句；路径、写操作、catch 过滤条件等余下文本必须相同。
READ_REGION = re.compile(
    r"(?<=    string text;\n    try\n    \{\n)(.*?)(?=    \}\n    catch \(Exception error\) when)",
    re.DOTALL,
)
DECODE_LINES = {
    "text = File.ReadAllText(path.FullName, Encoding.UTF8);",
    "using FileStream stream = File.OpenRead(path.FullName);",
    "using var detector = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);",
    "_ = detector.Peek();",
    "var encoding = (Encoding)detector.CurrentEncoding.Clone();",
    "encoding.DecoderFallback = DecoderFallback.ExceptionFallback;",
    "stream.Position = 0;",
    "using var reader = new StreamReader(stream, encoding, detectEncodingFromByteOrderMarks: false);",
    "text = reader.ReadToEnd();",
    "}",
    "catch (DecoderFallbackException)",
    "{",
    'return new MigrationResult("skipped", configPath, null, CurrentSchemaVersion, "invalid text encoding");',
}


def profile_edit(old: bytes, new: bytes) -> bool:
    remainders = []
    for data in (old, new):
        source = data.decode("utf-8").replace("\r\n", "\n")
        matches = list(READ_REGION.finditer(source))
        if len(matches) != 1:
            return False
        region = matches[0]
        for line in region.group().splitlines():
            line = line.strip()
            if line and not line.startswith("//") and line not in DECODE_LINES:
                return False
        remainders.append(source[: region.start()] + source[region.end() :])
    return remainders[0] == remainders[1]


def classify_changes(root: Path, base: str, tree: str) -> DeferredPackaging | None:
    """供 CI 和历史回放共用。按 Git 对象读取，分类失败时执行完整产品门禁。"""
    if not SHA.fullmatch(base) or not SHA.fullmatch(tree):
        return None
    try:
        raw = git_output(
            root,
            "diff",
            "--raw",
            "-z",
            "--no-renames",
            "--no-ext-diff",
            "--ignore-submodules=none",
            base,
            tree,
            "--",
        )
        fields = raw.split(b"\0")
        if fields[-1] or len(fields) < 3 or len(fields) % 2 != 1:
            return None
        edits = set()
        helpers = set()
        for meta, raw_path in zip(fields[:-1:2], fields[1::2], strict=True):
            path = raw_path.decode("utf-8")
            if EDIT.fullmatch(meta):
                edits.add(path)
            elif ADD.fullmatch(meta) and (match := NEW_HELPER.fullmatch(path)):
                if not pure_helper(git_output(root, "show", f"{tree}:{path}")):
                    return None
                helpers.add(match[1])
            else:
                return None
        if helpers and not {EXPORT, EXPORT_TEST} <= edits:
            return None
        if edits and all(SPEC.fullmatch(path) for path in edits):
            return DeferredPackaging("web-e2e")
        for scope, paths in (
            ("profile", {PROFILE}),
            ("qr", {QR}),
            ("export", FUNCTIONS.keys() - {QR}),
        ):
            sources = edits & paths
            if not sources or edits - sources - TESTS[scope]:
                continue
            for path in sources:
                old = git_output(root, "show", f"{base}:{path}")
                new = git_output(root, "show", f"{tree}:{path}")
                if not (
                    profile_edit(old, new)
                    if path == PROFILE
                    else python_edit(path, old, new, helpers)
                ):
                    return None
            return DeferredPackaging(scope, tuple(sorted(helpers)))
    except (
        OSError,
        ValueError,
        SyntaxError,
        RecursionError,
        subprocess.CalledProcessError,
    ):
        pass
    return None
