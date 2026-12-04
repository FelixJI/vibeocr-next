from __future__ import annotations

import json
import subprocess
from pathlib import Path

import pytest

from scripts import next_pr_ci, pr_packaging_scope
from scripts.automation_core import Automation, AutomationError

SPEC = b"src/dotnet/VibeOCR.App/WebAssets/e2e/example.spec.ts"
BASE = "1" * 40
MERGE = "2" * 40
EDIT = b":100644 100644 1234567 89abcde M\0"


@pytest.fixture(scope="module")
def test_merge(tmp_path_factory: pytest.TempPathFactory):
    root = tmp_path_factory.mktemp("web-spec-pr")

    def git(*args: str) -> str:
        return subprocess.run(
            ["git", *args], cwd=root, check=True, capture_output=True, text=True
        ).stdout.strip()

    git("init", "-b", "main")
    git("config", "user.name", "Test")
    git("config", "user.email", "test@example.invalid")
    git("config", "commit.gpgsign", "false")
    spec = root / SPEC.decode()
    spec.parent.mkdir(parents=True)
    spec.write_text("before\n", encoding="utf-8")
    (root / "version.txt").write_text("0.1.0", encoding="utf-8")
    git("add", ".")
    git("commit", "-m", "base")
    base = git("rev-parse", "HEAD")
    git("switch", "-c", "visual")
    spec.write_text("after\n", encoding="utf-8")
    git("commit", "-am", "edit spec")
    head = git("rev-parse", "HEAD")
    git("switch", "main")
    git("merge", "--no-ff", "visual", "-m", "test merge")
    return root, {
        "GITHUB_EVENT_NAME": "pull_request",
        "GITHUB_REF": "refs/pull/123/merge",
        "GITHUB_BASE_REF": "main",
        "GITHUB_HEAD_REF": "visual",
        "GITHUB_SHA": git("rev-parse", "HEAD"),
        "NEXT_PR_BASE_SHA": base,
        "NEXT_PR_HEAD_SHA": head,
    }


@pytest.mark.parametrize(
    "changes",
    [
        b"",
        EDIT + SPEC + b"\0" + EDIT + b"README.md\0",
        EDIT + SPEC.replace(b"example", b"nested/example") + b"\0",
        EDIT + SPEC.replace(b".spec.ts", b".ts") + b"\0",
        b":000000 100644 0000000 1234567 A\0" + SPEC + b"\0",
        b":100644 000000 1234567 0000000 D\0" + SPEC + b"\0",
        b":120000 120000 1234567 89abcde M\0" + SPEC + b"\0",
        b":100644 100755 1234567 89abcde M\0" + SPEC + b"\0",
        b":100644 100644 1234567 1234567 R100\0old.spec.ts\0" + SPEC + b"\0",
        EDIT + SPEC,
    ],
)
def test_ineligible_or_incomplete_tree_diff(monkeypatch, tmp_path, changes):
    monkeypatch.setattr(pr_packaging_scope, "git_output", lambda *args: changes)
    assert not pr_packaging_scope.classify_changes(tmp_path, BASE, MERGE)


@pytest.mark.parametrize(
    ("key", "value"),
    [
        ("GITHUB_REF", "refs/pull/123/head"),
        ("GITHUB_BASE_REF", "release"),
        ("GITHUB_HEAD_REF", "automation/release"),
        ("GITHUB_EVENT_NAME", "push"),
        ("GITHUB_HEAD_REF", ""),
        ("GITHUB_SHA", BASE),
        ("NEXT_PR_HEAD_SHA", ""),
        ("NEXT_PR_HEAD_SHA", MERGE),
        ("NEXT_PR_BASE_SHA", BASE),
    ],
)
def test_event_and_both_parents_must_match(test_merge, key, value):
    root, env = test_merge
    assert not next_pr_ci.pr_packaging_plan(root, env | {key: value})


def test_unavailable_git_objects_select_full_ci(test_merge):
    root, env = test_merge
    assert not pr_packaging_scope.classify_changes(root, BASE, env["GITHUB_SHA"])


@pytest.mark.parametrize(
    "replacement",
    [
        'return Path("font.ttf").read_bytes()',
        "from ctypes import CDLL\n        return CDLL('codec.dll')",
        "return os.replace(source, target)",
        "return sys.path.append(text)",
        "return native_codec.decode(text)",
    ],
)
def test_rendering_edit_that_loads_resources_or_changes_io_uses_full_ci(replacement):
    template = "class QrcodeService:\n    def _generate_qr(self):\n        "
    before = (template + "return 4").encode()
    after = (template + replacement).encode()
    assert not pr_packaging_scope.python_edit(
        pr_packaging_scope.QR, before, after, set()
    )


def test_path_alone_does_not_qualify_unrelated_method_or_import_removal():
    old = b"import barcode\nclass QrcodeService:\n    def _load_font(self): return 1"
    for new in (
        old.replace(b"return 1", b"return 2"),
        old.replace(b"import barcode\n", b""),
    ):
        assert not pr_packaging_scope.python_edit(
            pr_packaging_scope.QR, old, new, set()
        )


def test_profile_edit_keeps_source_path_and_schema_outside_scope():
    source = (
        b"    string text;\n    try\n    {\n"
        b"      text = File.ReadAllText(path.FullName, Encoding.UTF8);\n"
        b"    }\n    catch (Exception error) when (...) {}\n"
        b'    data["schema_version"] = CurrentSchemaVersion;\n'
    )
    assert not pr_packaging_scope.profile_edit(
        source, source.replace(b"path.FullName", b"otherPath")
    )
    assert not pr_packaging_scope.profile_edit(
        source, source.replace(b"CurrentSchemaVersion", b"2")
    )


def test_new_pure_export_helper_requires_its_consumer_and_regression_suite(
    monkeypatch, tmp_path
):
    scope = pr_packaging_scope
    helper = scope.RUNTIME + "documents/utils/plain_title.py"
    before = b"class ExportService:\n    def _office_blocks(self): return []"
    after = (
        b"from vibeocr.runtime.documents.utils.plain_title import title\n"
        + before.replace(b"[]", b"title('abc')")
    )
    source = b"def title(text): return text.strip()"
    objects = {
        f"{BASE}:{scope.EXPORT}": before,
        f"{MERGE}:{scope.EXPORT}": after,
        f"{MERGE}:{helper}": source,
    }
    added = b":000000 100644 0000000 1234567 A\0" + helper.encode() + b"\0"
    edits = (
        EDIT + scope.EXPORT.encode() + b"\0" + EDIT + scope.EXPORT_TEST.encode() + b"\0"
    )
    changes = edits + added

    def git(root, command, *args):
        return changes if command == "diff" else objects[args[0]]

    monkeypatch.setattr(scope, "git_output", git)
    assert scope.classify_changes(tmp_path, BASE, MERGE) == scope.DeferredPackaging(
        "export", ("plain_title",)
    )
    for unsafe in (
        b"import third_party\n" + source,
        b"def title(text): return open(text).read()",
        b"from pathlib import Path\ndef title(text): return Path(__file__).parent / 'template.html'",
    ):
        objects[f"{MERGE}:{helper}"] = unsafe
        assert scope.classify_changes(tmp_path, BASE, MERGE) is None
    objects[f"{MERGE}:{helper}"] = source
    for changes in (
        added,
        added + EDIT + scope.EXPORT.encode() + b"\0",
        edits + added + EDIT + b"uv.lock\0",
    ):
        assert scope.classify_changes(tmp_path, BASE, MERGE) is None
    changes = edits + added
    objects[f"{MERGE}:{scope.EXPORT}"] = before
    assert scope.classify_changes(tmp_path, BASE, MERGE) is None


def test_export_cannot_change_output_location_and_reuse_the_existing_writer():
    old = b"class ExportService:\n    def _export_html(self, output_path):\n        output_path.write_text('html')"
    new = old.replace(
        b"        output_path.write",
        b"        output_path = 'another-dir' / output_path\n        output_path.write",
    )
    assert not pr_packaging_scope.python_edit(
        pr_packaging_scope.EXPORT, old, new, set()
    )


@pytest.mark.parametrize("fails", [False, True])
def test_installed_wheel_gate_blocks_required_on_failure(
    test_merge, monkeypatch, fails
):
    root, env = test_merge
    config = json.loads(
        (Path(__file__).resolve().parents[2] / ".ci/project.json").read_text("utf-8")
    )
    config["release"]["version_sources"] = [{"kind": "text", "path": "version.txt"}]
    automation = Automation(root, config)
    plan = pr_packaging_scope.DeferredPackaging("export", ("plain_title", "plain_text"))
    monkeypatch.setattr(next_pr_ci, "pr_packaging_plan", lambda *_: plan)
    calls = []

    def record(commands, _env):
        calls.append(commands)
        if commands[0][-1] == "plain_text" and fails:
            raise AutomationError("wheel verification failed")

    monkeypatch.setattr(automation, "_run_templates", record)
    if fails:
        with pytest.raises(AutomationError, match="wheel verification failed"):
            next_pr_ci.run_ci(automation, env)
    else:
        next_pr_ci.run_ci(automation, env)
    assert calls[:3] == [config["ci"][gate] for gate in ("bootstrap", "quality", "e2e")]
    assert calls[3:] == [
        [
            [
                "uv",
                "run",
                "--frozen",
                "python",
                "scripts/check_export_wheel.py",
                *plan.wheel_modules,
            ]
        ]
    ]
    report = json.loads((root / "build/automation/report.json").read_text("utf-8"))
    assert report["status"] == ("failed" if fails else "passed")
    assert {s["name"]: s["status"] for s in report["stages"]}["export_wheel"] == report[
        "status"
    ]


@pytest.mark.parametrize("setting", [None, False, "true"])
def test_absent_or_disabled_project_setting_runs_full_ci(
    test_merge, monkeypatch, setting
):
    root, env = test_merge
    config = {"schema_version": 1}
    if setting is not None:
        config["defer_low_risk_pr_packaging"] = setting
    automation = Automation(root, config)
    calls = []
    monkeypatch.setattr(automation, "ci", lambda **kwargs: calls.append(kwargs))
    next_pr_ci.run_ci(automation, env)
    assert calls == [{"event": "pull_request", "source_sha": env["GITHUB_SHA"]}]


@pytest.mark.parametrize(
    ("event", "head_ref", "failure", "deferred"),
    [
        ("pull_request", "visual", None, True),
        ("pull_request", "visual", "e2e", True),
        ("pull_request", "automation/release", None, False),
        ("pull_request", "automation/release", "release_build", False),
        ("push", "", None, False),
    ],
)
def test_required_dispatch_and_report(
    test_merge, monkeypatch, event, head_ref, failure, deferred
):
    root, env = test_merge
    gates = ["bootstrap", "quality", "e2e", "release_build", "release_smoke"]
    automation = Automation(
        root,
        {
            "schema_version": 1,
            "defer_low_risk_pr_packaging": True,
            "ci": {gate: [[gate]] for gate in gates},
            "release": {"version_sources": [{"kind": "text", "path": "version.txt"}]},
        },
    )
    calls = []
    run = automation.runner.run

    def record(argv, **kwargs):
        if argv[0] == "git":
            return run(argv, **kwargs)
        calls.append(argv[0])
        assert kwargs["env"]["AUTOMATION_SOURCE_SHA"] == env["GITHUB_SHA"]
        if argv[0] == failure:
            raise AutomationError(f"{failure} failed")

    candidates = []
    monkeypatch.setattr(automation.runner, "run", record)
    monkeypatch.setattr(
        automation,
        "_finalize_main_candidate",
        lambda **kwargs: candidates.append(kwargs["source_sha"]),
    )
    context = env | {"GITHUB_EVENT_NAME": event, "GITHUB_HEAD_REF": head_ref}
    if failure:
        with pytest.raises(AutomationError, match=f"{failure} failed"):
            next_pr_ci.run_ci(automation, context)
    else:
        next_pr_ci.run_ci(automation, context)

    expected = gates[:3] if deferred else gates
    if failure:
        expected = expected[: expected.index(failure) + 1]
    assert calls == expected
    assert candidates == ([env["GITHUB_SHA"]] if event == "push" else [])
    report = json.loads((root / "build/automation/report.json").read_text("utf-8"))
    assert report["source_sha"] == env["GITHUB_SHA"]
    assert report["status"] == ("failed" if failure else "passed")
    statuses = {stage["name"]: stage["status"] for stage in report["stages"]}
    if deferred:
        assert statuses["release_build"] == statuses["release_smoke"] == "deferred"
        if failure:
            assert statuses[failure] == "failed"
    elif not failure:
        assert statuses == dict.fromkeys(gates, "passed")
