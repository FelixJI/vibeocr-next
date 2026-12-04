"""Next PR 的项目门禁，在同一测试合并提交上判定并执行。"""

from __future__ import annotations

import os
import re
import subprocess
import time
from collections.abc import Mapping
from pathlib import Path

from scripts.automation_common import _write_json
from scripts.automation_core import Automation
from scripts.pr_packaging_scope import (
    SHA,
    DeferredPackaging,
    classify_changes,
    git_output,
)

GATES = ("bootstrap", "quality", "e2e")
PACKAGING = ("release_build", "release_smoke")


def pr_packaging_plan(root: Path, env: Mapping[str, str]) -> DeferredPackaging | None:
    if (
        env.get("GITHUB_EVENT_NAME") != "pull_request"
        or env.get("GITHUB_BASE_REF") != "main"
        or not env.get("GITHUB_HEAD_REF")
        or env["GITHUB_HEAD_REF"] == "automation/release"
        or not re.fullmatch(r"refs/pull/[1-9][0-9]*/merge", env.get("GITHUB_REF", ""))
    ):
        return None
    merge, base, head = (
        env.get(key, "")
        for key in ("GITHUB_SHA", "NEXT_PR_BASE_SHA", "NEXT_PR_HEAD_SHA")
    )
    if not all(SHA.fullmatch(sha) for sha in (merge, base, head)):
        return None
    try:
        ancestry = git_output(root, "rev-list", "-1", "--parents", "HEAD").split()
    except (OSError, subprocess.CalledProcessError):
        return None
    if ancestry != [sha.encode() for sha in (merge, base, head)]:
        return None
    return classify_changes(root, base, merge)


def run_ci(automation: Automation, env: Mapping[str, str]) -> None:
    event = env["GITHUB_EVENT_NAME"]
    source = env["GITHUB_SHA"]
    plan = None
    if automation.config.get("defer_low_risk_pr_packaging") is True:
        plan = pr_packaging_plan(automation.root, env)
    if plan is None:
        automation.ci(event=event, source_sha=source)
        return

    sha, version = automation._ci_context(event=event, source_sha=source)
    command_env = automation._command_env(event=event, source_sha=sha, version=version)
    message = (
        f"PR 范围 {plan.scope}。release_build、release_smoke 延后至合并后的 main CI。"
    )
    print(f"::notice::{message}", flush=True)
    if summary := env.get("GITHUB_STEP_SUMMARY"):
        with Path(summary).open("a", encoding="utf-8") as stream:
            print(message, file=stream)

    stages: list[dict[str, object]] = []
    failure = None
    try:
        gates = (*GATES, "export_wheel") if plan.wheel_modules else GATES
        for gate in gates:
            commands = automation.config["ci"][gate]
            if not commands:
                raise ValueError(f"CI gate has no declared commands: {gate}")
            stage: dict[str, object] = {"name": gate, "status": "failed"}
            stages.append(stage)
            started = time.monotonic()
            try:
                if gate == "export_wheel":
                    commands = [[*command, *plan.wheel_modules] for command in commands]
                automation._run_templates(commands, command_env)
                if gate == "bootstrap":
                    automation._activate_project_environment(command_env)
                stage["status"] = "passed"
            finally:
                stage["duration_seconds"] = round(time.monotonic() - started, 3)
    except BaseException as error:
        failure = str(error) or type(error).__name__
        raise
    finally:
        stages.extend(
            {"name": gate, "status": "deferred", "deferred_to": "main"}
            for gate in PACKAGING
        )
        _write_json(
            automation.root / "build/automation/report.json",
            {
                "schema_version": 1,
                "event": event,
                "source_sha": sha,
                "packaging_scope": plan.scope,
                "wheel_modules": list(plan.wheel_modules),
                "version": str(version),
                "status": "failed" if failure is not None else "passed",
                "error": failure,
                "stages": stages,
            },
        )


if __name__ == "__main__":
    run_ci(Automation.for_repository(), os.environ)
