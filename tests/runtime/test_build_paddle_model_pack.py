"""The retired model archive profile must fail before creating output."""

from pathlib import Path

import pytest

from scripts import build_runtime_pack as builder


def test_model_pack_profile_is_rejected_before_build(
    tmp_path: Path, capsys: pytest.CaptureFixture[str]
) -> None:
    profile = "paddle-onnx-models"
    output = tmp_path / "out" / "models.zip"
    work = tmp_path / "work"

    code = builder.main(
        ["--profile", profile, "--work-dir", str(work), "--output", str(output)]
    )

    assert code == 1
    assert f"unsupported runtime pack profile: {profile}" in capsys.readouterr().err
    assert not output.exists() and not work.exists()
    assert list(tmp_path.iterdir()) == []
