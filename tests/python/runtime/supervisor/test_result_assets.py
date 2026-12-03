"""结构图像从 worker 落盘到授权读取、导出的最小闭环。"""

from __future__ import annotations

import io
from contextlib import contextmanager
from pathlib import Path

import httpx
import pytest
from PIL import Image
from vibeocr.runtime.documents.export import (
    OcrExportRequest,
    resolve_export_images,
    write_export,
)
from vibeocr.runtime.jobs.registry import JobNotFoundError
from vibeocr.runtime.jobs.staging import InputStager, ManagedStaging
from vibeocr.runtime.recognition.paddle_executor import AdapterExecutor
from vibeocr.runtime.recognition.result_assets import (
    REASON_ENCODE_FAILED,
    ResultAssetBudget,
    ResultAssetSink,
    sanitize_asset_name,
)
from vibeocr.runtime_contracts import ItemState, JobItem, JobKind, JobPriority


def _store_result(module, payloads, job_id="job-a"):
    items = [
        JobItem(item_id=item_id, display_name="synthetic", state=ItemState.SUCCEEDED)
        for item_id in payloads
    ]
    record = module.registry.create(
        job_id=job_id,
        kind=JobKind.RECOGNITION,
        priority=JobPriority.INTERACTIVE,
        items=items,
        progress_total=len(items),
    )
    record.results.update(payloads)
    return record


def _stage_asset_dir(module, job_id="job-a"):
    staged = module.stager.stage_job(job_id, [("synthetic", None, b"input")])
    return staged[0].path.parent / "results"


@pytest.mark.parametrize("kind", ["image", "chart", "seal"])
def test_result_asset_binding_read_and_export(tmp_path, kind, pdf_module):
    results_dir = _stage_asset_dir(pdf_module)
    sink = ResultAssetSink(results_dir, "it-0000", ResultAssetBudget(results_dir))
    image = sink.save(Image.new("RGB", (2, 2), "red"), name="C:/private/fig.png")
    assert image["name"] == f"{image['asset_id']}.png"
    assert "C:" not in str(image)
    block = {"type": kind, "text": "结构内容", "image": image}
    payload = {"content_list": [block]}
    AdapterExecutor._bind_asset_refs(payload, "job-a", "it-0000")

    _store_result(pdf_module, {"it-0000": payload})
    resolve = pdf_module.resolve_result_asset

    asset_id = image["asset_id"]
    if kind == "seal":
        assert resolve("job-a", "it-0000", asset_id) is None
        assert payload["content_list"][0] == block
        assert (results_dir / f"it-0000-{asset_id}.png").is_file()
        return
    data, media_type = resolve("job-a", "it-0000", asset_id)
    assert media_type == "image/png" and data.startswith(b"\x89PNG")
    with pytest.raises(JobNotFoundError):
        resolve("job-b", "it-0000", asset_id)
    assert resolve("job-a", "it-9999", asset_id) is None

    images, missing = resolve_export_images([block], resolve)
    assert missing == 0 and images == {image["name"]: data}
    request = OcrExportRequest("", "", "", [block], tmp_path / "out.docx", "docx")
    assert write_export(request, images=images)
    from docx import Document

    assert len(Document(str(request.output_path)).inline_shapes) == 1
    block["image"] = {"available": False, "reason": "asset_too_large"}
    assert resolve_export_images([block], resolve) == ({}, 1)


def test_asset_name_rejects_traversal():
    assert sanitize_asset_name("a/../../secret", fallback="safe.png") == "safe.png"


@pytest.mark.parametrize("cleanup_blocked", [False, True])
def test_partial_asset_write_accounts_for_remaining_bytes(
    tmp_path, monkeypatch, cleanup_blocked
):
    image = Image.new("RGB", (4, 4), "green")
    with io.BytesIO() as buffer:
        image.save(buffer, format="PNG")
        limit = buffer.tell()
    budget = ResultAssetBudget(tmp_path, max_total_bytes=limit)
    sink = ResultAssetSink(tmp_path, "it-0000", budget)
    file_open = Path.open

    @contextmanager
    def fail_write(path, mode="r", *args, **kwargs):
        with file_open(path, mode, *args, **kwargs) as stream:

            class PartialWriter:
                def write(self, data):
                    stream.write(data[:8])
                    raise OSError("disk full")

            yield PartialWriter()

    with monkeypatch.context() as patch:
        patch.setattr(Path, "open", fail_write)
        if cleanup_blocked:

            def deny_cleanup(path, *, missing_ok):
                raise PermissionError("file is locked")

            patch.setattr(Path, "unlink", deny_cleanup)
        assert sink.save(image) == {"available": False, "reason": REASON_ENCODE_FAILED}

    # A later compute batch builds a new budget from the actual directory.
    fresh_budget = ResultAssetBudget(tmp_path, max_total_bytes=limit)
    if cleanup_blocked:
        (partial,) = tmp_path.iterdir()
        assert partial.stat().st_size == 8
        assert not budget.try_reserve(1)
        assert fresh_budget.try_reserve(limit - 8)
        assert not fresh_budget.try_reserve(1)
        return
    assert list(tmp_path.iterdir()) == []
    assert budget.try_reserve(limit)
    next_batch = ResultAssetSink(tmp_path, "it-0001", fresh_budget)
    assert next_batch.save(image)["size_bytes"] == limit


def test_reference_image_bind_and_authorized_fetch(pdf_module):
    """纯文本 reference_image：adapter 落盘 → executor 绑定 → 仅本 item 可取。"""
    results_dir = _stage_asset_dir(pdf_module)
    sink = ResultAssetSink(results_dir, "it-0000", ResultAssetBudget(results_dir))
    # 预处理图：6x3 横图旋转 90° 后的 3x6 竖图（真实旋转几何）。
    rotated = Image.new("RGB", (3, 6), (7, 77, 177))
    reference = sink.save(rotated)
    payload = {
        "raw_text": "文本",
        "text_blocks": [{"text": "文本", "score": 0.9, "bbox": [1, 2, 3, 4]}],
        "content_list": [],
        "reference_image": dict(reference),
    }
    AdapterExecutor._bind_asset_refs(payload, "job-a", "it-0000")
    assert payload["reference_image"]["job_id"] == "job-a"
    assert payload["reference_image"]["item_id"] == "it-0000"

    _store_result(pdf_module, {"it-0000": payload, "it-0001": {"raw_text": "other"}})
    resolve = pdf_module.resolve_result_asset

    asset_id = reference["asset_id"]
    data, media_type = resolve("job-a", "it-0000", asset_id)
    assert media_type == "image/png" and data.startswith(b"\x89PNG")
    with Image.open(io.BytesIO(data)) as fetched:
        assert fetched.size == (3, 6)
        assert fetched.convert("RGB").tobytes() == rotated.tobytes()
    # 跨 job / 跨 item / 未引用 id 一律拒绝。
    other_results = _stage_asset_dir(pdf_module, "job-b")
    other_results.mkdir()
    (other_results / f"it-0000-{asset_id}.png").write_bytes(data)
    _store_result(pdf_module, {"it-0000": payload}, "job-b")
    assert resolve("job-b", "it-0000", asset_id) is None
    assert resolve("job-a", "it-0001", asset_id) is None
    assert resolve("job-a", "it-0000", "deadbeef") is None


@pytest.mark.parametrize("writer", ["executor", "png_sink"])
def test_late_asset_writer_cannot_recreate_closed_staging(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch, writer: str
) -> None:
    managed = ManagedStaging.create(tmp_path / "managed")
    stager = InputStager(root=managed.root, managed=managed)
    staged = stager.stage_job("job", [("input.png", None, b"image")])
    results_dir = staged[0].path.parent / "results"
    mkdir = Path.mkdir

    def close_before_mkdir(
        path: Path,
        mode: int = 0o777,
        parents: bool = False,
        exist_ok: bool = False,
    ) -> None:
        if path == results_dir:
            stager.close()
        mkdir(path, mode=mode, parents=parents, exist_ok=exist_ok)

    # Let the writer read its input or encode the PNG before closing staging.
    monkeypatch.setattr(Path, "mkdir", close_before_mkdir)
    try:
        if writer == "executor":
            with pytest.raises(FileNotFoundError):
                AdapterExecutor._staged_to_items(staged)
        else:
            sink = ResultAssetSink(results_dir, "it-0000")
            assert sink.save(Image.new("RGB", (2, 2))) == {
                "available": False,
                "reason": REASON_ENCODE_FAILED,
            }
        assert not managed.root.exists()
        assert not managed.root.with_suffix(".lease").exists()
    finally:
        stager.close()


def test_reference_image_unavailable_marker_is_not_fetchable(pdf_module):
    payload = {
        "raw_text": "文本",
        "text_blocks": [{"text": "文本", "score": 0.9, "bbox": [1, 2, 3, 4]}],
        "reference_image": {"available": False, "reason": "asset_job_budget"},
    }
    AdapterExecutor._bind_asset_refs(payload, "job-a", "it-0000")
    assert payload["reference_image"] == {
        "available": False,
        "reason": "asset_job_budget",
    }
    _store_result(pdf_module, {"it-0000": payload})
    assert pdf_module.resolve_result_asset("job-a", "it-0000", "anyid") is None


async def test_result_asset_route_reuses_auth(pdf_app, pdf_module, supervisor_token):
    pdf_module.resolve_result_asset = lambda *_ids: (b"\x89PNG\r\nasset", "image/png")
    path = "/v2/jobs/job-a/items/it-0000/assets/opaque123"
    async with httpx.AsyncClient(
        transport=httpx.ASGITransport(app=pdf_app),
        base_url="http://127.0.0.1",
    ) as client:
        assert (await client.get(path)).status_code == 401
        response = await client.get(
            path, headers={"Authorization": f"Bearer {supervisor_token}"}
        )
        assert response.status_code == 200
        assert response.headers["content-type"] == "image/png"
        assert response.content == b"\x89PNG\r\nasset"
        invalid = await client.get(
            "/v2/jobs/job-a/items/it-0000/assets/bad.id",
            headers={"Authorization": f"Bearer {supervisor_token}"},
        )
        assert invalid.status_code == 400


def test_result_read_projects_legacy_mixed_payload_without_changing_record(pdf_module):
    from copy import deepcopy

    payload = {
        "pipeline_type": "PP-StructureV3",
        "raw_text": "stale-seal",
        "markdown_text": "stale-seal",
        "content_list": [
            {"type": "text", "text": "kept"},
            {"type": "Seal", "text": "stale-seal"},
        ],
    }
    saved = deepcopy(payload)
    record = _store_result(pdf_module, {"item": payload})
    first = pdf_module.result("job-a")[0].payload
    assert first == pdf_module.result("job-a")[0].payload
    assert first["raw_text"] == "kept" and "stale-seal" not in first["markdown_text"]
    assert record.results["item"] == saved
