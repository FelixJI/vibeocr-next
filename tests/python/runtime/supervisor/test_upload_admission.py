"""Drive multipart through the production HTTP route using small synthetic quotas."""

import json
from pathlib import Path

import httpx
import pytest
from starlette.datastructures import UploadFile


def manifest(*names):
    return json.dumps(
        {
            "schema_version": 2,
            "request_id": "fixture",
            "kind": "recognition",
            "priority": "interactive",
            "pipeline": {"pipeline_id": "OCR", "options_version": 1, "options": {}},
            "items": [
                {
                    "client_item_key": name,
                    "ordinal": i,
                    "display_name": name,
                    "source": {"type": "upload.v1", "attachment": name},
                }
                for i, name in enumerate(names)
            ],
        }
    )


@pytest.fixture
async def client(pdf_app, supervisor_token):
    async with httpx.AsyncClient(
        transport=httpx.ASGITransport(app=pdf_app),
        base_url="http://127.0.0.1",
        headers={"Authorization": f"Bearer {supervisor_token}"},
    ) as http:
        yield http


async def test_oversized_item_skips_spool_and_valid_sibling_is_staged(
    client, pdf_module, monkeypatch
):
    stager = pdf_module.stager
    stager.max_per_file_bytes = 4
    stager.max_total_bytes = 32
    writes = []
    original = UploadFile.write

    async def record_write(self, data):
        writes.append((self, len(data)))
        return await original(self, data)

    monkeypatch.setattr(UploadFile, "write", record_write)
    response = await client.post(
        "/v2/jobs",
        data={"manifest": manifest("a", "b")},
        files={"a": ("a", b"12345"), "b": ("b", b"1234")},
    )
    assert response.is_success, response.text
    job_id = response.json()["job_id"]
    record = pdf_module.registry.get(job_id)
    assert record.items[0].error == "QUOTA_EXCEEDED: per-file limit"
    assert stager.has_staged_item(job_id, record.items[1].item_id)
    assert sum(size for upload, size in writes if upload.filename == "a") <= 4
    assert all(upload.file.closed for upload, _ in writes)


@pytest.mark.parametrize("limit", ["count", "total"])
async def test_request_quota_stops_consuming_body(client, pdf_module, limit):
    stager = pdf_module.stager
    if limit == "count":
        stager.max_file_count = 1
    else:
        stager.max_total_bytes = 8
    request = client.build_request(
        "POST",
        "/v2/jobs",
        data={"manifest": manifest("a", "b")},
        files={"a": ("a", b"1"), "b": ("b", b"x" * 512)},
    )
    body = request.read()
    consumed = 0

    async def chunks():
        nonlocal consumed
        for offset in range(0, len(body), 16):
            chunk = body[offset : offset + 16]
            consumed += len(chunk)
            yield chunk

    response = await client.post("/v2/jobs", headers=request.headers, content=chunks())
    assert response.json()["code"] == "QUOTA_EXCEEDED"
    assert consumed < len(body) - 400
    assert not list(stager.root.iterdir())


async def test_extra_attachment_and_first_stage_io_failure_leave_no_job(
    client, pdf_module, monkeypatch
):
    files = {"a": ("a", b"one"), "b": ("b", b"two")}
    response = await client.post(
        "/v2/jobs", data={"manifest": manifest("a")}, files=files
    )
    assert response.json()["code"] == "QUOTA_EXCEEDED"
    stager = pdf_module.stager
    original = Path.write_bytes

    def fail_second(path, data):
        if path.is_relative_to(stager.root) and data == b"two":
            raise OSError(28, "synthetic disk full")
        return original(path, data)

    with monkeypatch.context() as patch:
        patch.setattr(Path, "write_bytes", fail_second)
        response = await client.post(
            "/v2/jobs", data={"manifest": manifest("a", "b")}, files=files
        )
    assert response.json()["detail"] == {"reason": "upload_io_error", "errno": 28}
    assert not list(stager.root.iterdir())
    assert not pdf_module.registry.all_job_ids()
    response = await client.post(
        "/v2/jobs", data={"manifest": manifest("a", "b")}, files=files
    )
    assert response.is_success, response.text


async def test_disconnect_after_first_file_closes_spooled_upload(
    client, pdf_module, monkeypatch
):
    from starlette.requests import ClientDisconnect

    uploads = []
    original = UploadFile.write

    async def track(self, data):
        uploads.append(self)
        return await original(self, data)

    monkeypatch.setattr(UploadFile, "write", track)
    complete = client.build_request(
        "POST",
        "/v2/jobs",
        data={"manifest": manifest("a", "b")},
        files={"a": ("a", b"first"), "b": ("b", b"second")},
    )
    body = complete.read()

    async def interrupted():
        yield body[: body.index(b"second")]
        raise ClientDisconnect()

    response = await client.post(
        "/v2/jobs", headers=complete.headers, content=interrupted()
    )
    assert response.json()["code"] == "CANCELLED"
    assert uploads and all(upload.file.closed for upload in uploads)
    assert not list(pdf_module.stager.root.iterdir())


async def test_incomplete_multipart_is_rejected(client, pdf_module):
    request = client.build_request(
        "POST", "/v2/jobs", data={"manifest": manifest("a")}, files={"a": ("a", b"one")}
    )
    body = request.read()
    partial_body = body[: body.rindex(b"\r\n--")]
    response = await client.post(
        "/v2/jobs",
        headers={"content-type": request.headers["content-type"]},
        content=partial_body,
    )
    assert response.json()["code"] == "VALIDATION_ERROR"
    assert not pdf_module.registry.all_job_ids()


async def test_content_type_requires_multipart_media_type(client):
    response = await client.post(
        "/v2/jobs",
        headers={"content-type": 'text/plain; description="multipart/form-data"'},
        content=b"fixture",
    )
    assert response.json()["detail"] == {"field": "content-type"}
