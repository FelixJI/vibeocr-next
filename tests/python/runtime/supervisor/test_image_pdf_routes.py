from __future__ import annotations

import httpx
import pymupdf as fitz
from PIL import Image
from vibeocr.runtime.documents.adapter import PdfProcessAdapter
from vibeocr.runtime.documents.pdf_backend_client import PdfBackendClient


async def test_image_pdf_rejects_destinations_and_invalid_source_lists(
    pdf_app, supervisor_token, tmp_path
):
    target = tmp_path / "do-not-write.pdf"
    async with httpx.AsyncClient(
        transport=httpx.ASGITransport(app=pdf_app),
        base_url="http://127.0.0.1",
        headers={"Authorization": f"Bearer {supervisor_token}"},
    ) as http:
        for payload in (
            {"paths": ["one.png"], "target": str(target)},
            {"paths": []},
            {"paths": ["one.png"] * 513},
            {"paths": [""]},
            {"paths": [9]},
        ):
            response = await http.post("/v2/pdf/from_images", json=payload)
            assert response.status_code == 400
            assert str(tmp_path) not in response.text
    assert not target.exists()


async def test_image_pdf_busy_is_distinct_from_invalid_input(
    pdf_app, pdf_module, supervisor_token, tmp_path, monkeypatch
):
    from fastapi.testclient import TestClient
    from vibeocr.runtime.documents import pdf_backend_process as worker

    source = tmp_path / "private.png"
    Image.new("RGB", (16, 16), "green").save(source)
    payload = {"paths": [str(source)]}
    with TestClient(worker.app) as worker_http:
        child = PdfBackendClient()
        monkeypatch.setattr(child, "_ensure_started", lambda: worker_http)
        pdf_module.pdf_adapter = PdfProcessAdapter(lambda: child, _child=child)
        async with httpx.AsyncClient(
            transport=httpx.ASGITransport(app=pdf_app),
            base_url="http://127.0.0.1",
            headers={"Authorization": f"Bearer {supervisor_token}"},
        ) as http:
            with worker._IMAGE_PDF_SLOT:
                busy = await http.post("/v2/pdf/from_images", json=payload)
            assert busy.status_code == 423
            assert busy.json()["code"] == "RUNTIME_BUSY"
            assert busy.json()["detail"] == {"reason_code": "image_pdf_busy"}
            assert "private.png" not in busy.text
            retry = await http.post("/v2/pdf/from_images", json=payload)
            assert retry.status_code == 200
            assert retry.headers["content-type"] == "application/pdf"


async def test_image_pdf_worker_builds_one_document_and_reports_failed_index(
    pdf_app, pdf_module, supervisor_token, tmp_path
):
    first, last = tmp_path / "front.png", tmp_path / "背面.png"
    Image.new("RGB", (40, 80), "red").save(first)
    Image.new("RGBA", (100, 60), (0, 0, 255, 255)).save(last)
    broken = tmp_path / "personal-note.png"
    broken.write_bytes(b"not an image")
    child = PdfBackendClient()
    pdf_module.pdf_adapter = PdfProcessAdapter(lambda: child, _child=child)
    try:
        async with httpx.AsyncClient(
            transport=httpx.ASGITransport(app=pdf_app),
            base_url="http://127.0.0.1",
            headers={"Authorization": f"Bearer {supervisor_token}"},
        ) as http:
            response = await http.post(
                "/v2/pdf/from_images",
                json={"paths": [str(first), str(broken), str(last)]},
            )
            assert response.status_code == 400
            assert response.json()["detail"] == {
                "reason_code": "image_pdf_decode",
                "position": 2,
            }
            assert "personal-note" not in response.text
            response = await http.post(
                "/v2/pdf/from_images",
                json={"paths": [str(last), str(first)]},
            )
            assert response.status_code == 200
            assert response.headers["content-type"] == "application/pdf"
            assert int(response.headers["content-length"]) == len(response.content)
            with fitz.open(stream=response.content, filetype="pdf") as pdf:
                assert len(pdf) == 2
                assert pdf[0].get_pixmap().pixel(15, 10) == (0, 0, 255)
                assert pdf[1].get_pixmap().pixel(15, 10) == (255, 0, 0)
            assert not list(tmp_path.glob("*.pdf"))
    finally:
        child.stop()
