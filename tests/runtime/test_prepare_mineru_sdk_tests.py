"""Verify the dependency versions used on repeated SDK contract runs."""

import pytest

from scripts import prepare_mineru_sdk_tests as prepare


@pytest.mark.parametrize("cached_docvortex", ["0.6.25", "0.6.26"])
def test_cached_sdk_uses_current_dependency_pins(
    tmp_path, monkeypatch, cached_docvortex
):
    env = tmp_path / "sdk-venv"
    monkeypatch.setattr(prepare, "VENV_DIR", env)
    python = prepare.venv_python()
    python.parent.mkdir(parents=True)
    python.touch()
    (env / "constraints.txt").write_text(
        f"docvortex=={cached_docvortex}\nmineru==4.2.3\n", encoding="utf-8"
    )

    installed_with = []
    test_tools = {"pytest==9.2.0", "pytest-asyncio==1.5.0"}
    test_tools_installed = []

    def run(command):
        if command[1] == "venv":
            env.mkdir()
        if "--constraints" in command and "docvortex" in command:
            installed_with.append((env / "constraints.txt").read_text(encoding="utf-8"))
        if test_tools <= set(command):
            test_tools_installed.append(command)

    monkeypatch.setattr(prepare.shutil, "which", lambda _: "uv")
    monkeypatch.setattr(prepare, "installed_version", lambda *_: "4.2.3")
    monkeypatch.setattr(
        prepare, "version", {"pytest": "9.2.0", "pytest-asyncio": "1.5.0"}.__getitem__
    )
    monkeypatch.setattr(prepare, "probe_imports", lambda _: True)
    monkeypatch.setattr(prepare, "run", run)

    prepare.assemble({"mineru": "4.2.3", "docvortex": "0.6.26"}, "4.2.3", force=False)

    expected_install = ["docvortex==0.6.26\nmineru==4.2.3\n"]
    assert installed_with == ([] if cached_docvortex == "0.6.26" else expected_install)
    assert len(test_tools_installed) == 1
