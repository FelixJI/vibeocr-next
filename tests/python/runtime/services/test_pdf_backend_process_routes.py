"""pdf_backend_process FastAPI 路由覆盖。

用 TestClient 直接打 app，覆盖所有路由 + _lifespan + mirror/diff 构造 +
_render_page_pixels 错误路径。不启动真实子进程。
"""

from __future__ import annotations

import sys
from contextlib import contextmanager
from typing import TYPE_CHECKING
from unittest.mock import MagicMock

import numpy as np
import pymupdf as fitz
import pytest
from fastapi.testclient import TestClient

if TYPE_CHECKING:
    from pathlib import Path


@pytest.fixture
def app_client(tmp_path):
    """TestClient + 隔离的全局 registry。

    用 TestClient context manager 触发 _lifespan startup/shutdown。
    """
    from vibeocr.runtime.documents import pdf_backend_process as backend

    # 重置全局 registry
    backend._REGISTRY = None

    with TestClient(backend.app) as client:
        yield client, backend

    # 重置
    backend._REGISTRY = None


def _create_test_pdf(path: Path, num_pages: int = 2) -> Path:
    doc = fitz.open()
    for i in range(num_pages):
        page = doc.new_page(width=612, height=792)
        page.insert_text((72, 72), f"Page {i + 1}", fontsize=12)
    doc.save(str(path))
    doc.close()
    return path


def _create_scanned_pdf(path: Path) -> Path:
    doc = fitz.open()
    page = doc.new_page(width=612, height=792)
    img = np.ones((792, 612, 3), dtype=np.uint8) * 240
    cs = fitz.Colorspace(fitz.CS_RGB)
    pixmap = fitz.Pixmap(cs, 612, 792, img.tobytes(), 0)
    page.insert_image(fitz.Rect(0, 0, 612, 792), pixmap=pixmap)
    doc.save(str(path))
    doc.close()
    return path


@pytest.fixture
def opened_session(app_client, tmp_path):
    """打开一个 session 并返回 (client, backend, sid, path)。"""
    client, backend = app_client
    path = _create_test_pdf(tmp_path / "test.pdf", num_pages=3)
    resp = client.post("/session/open", json={"path": str(path)})
    assert resp.status_code == 200, resp.text
    sid = resp.json()["session_id"]
    return client, backend, sid, str(path)


@pytest.fixture
def opened_scanned_session(app_client, tmp_path):
    """打开无原生文字的扫描页 session（可信 OCR 层的标准 provenance）。"""
    client, backend = app_client
    path = _create_scanned_pdf(tmp_path / "scanned.pdf")
    resp = client.post("/session/open", json={"path": str(path)})
    assert resp.status_code == 200, resp.text
    sid = resp.json()["session_id"]
    return client, backend, sid, str(path)


def _add_layer(client, sid, blocks=None, preproc_angle=0, page=0):
    """经 add_text_layer 写入可信 OCR 块并返回响应。"""
    payload = {
        "preproc_angle": preproc_angle,
        "text_blocks": blocks
        or [
            {"text": "hello", "score": 0.9, "bbox": [50, 50, 200, 100]},
            {"text": "world", "score": None, "bbox": [50, 150, 200, 200]},
        ],
    }
    resp = client.post(
        f"/session/{sid}/add_text_layer",
        json={"page": page, "ocr_result": payload},
    )
    assert resp.status_code == 200, resp.text
    return resp


# ---- 基础路由 ----------------------------------------------------------


class TestHealthAndOpen:
    def test_health(self, app_client):
        client, _ = app_client
        resp = client.get("/health")
        assert resp.status_code == 200
        body = resp.json()
        assert body["status"] == "ok"
        assert "pid" in body
        assert body["sessions"] == 0

    def test_open_success(self, app_client, tmp_path):
        client, _ = app_client
        path = _create_test_pdf(tmp_path / "t.pdf", num_pages=2)
        resp = client.post("/session/open", json={"path": str(path)})
        assert resp.status_code == 200
        body = resp.json()
        assert "session_id" in body
        assert body["model"]["file_path"] == str(path)
        assert len(body["model"]["pages"]) == 2

    def test_open_file_not_found_returns_400(self, app_client):
        client, _ = app_client
        resp = client.post("/session/open", json={"path": "/nonexistent/x.pdf"})
        assert resp.status_code == 400

    def test_open_internal_error_returns_500(self, app_client, tmp_path, monkeypatch):
        client, backend = app_client
        path = _create_test_pdf(tmp_path / "t.pdf")

        def _boom(file_path):
            raise RuntimeError("boom")

        monkeypatch.setattr(backend.PdfService, "open_doc", _boom)
        resp = client.post("/session/open", json={"path": str(path)})
        assert resp.status_code == 500

    def test_get_registry_singleton(self):
        """_get_registry 懒初始化单例（lines 80-84）。"""
        from vibeocr.runtime.documents import pdf_backend_process as backend

        backend._REGISTRY = None
        r1 = backend._get_registry()
        r2 = backend._get_registry()
        assert r1 is r2
        backend._REGISTRY = None


class TestSessionLifecycle:
    def test_close_session(self, opened_session):
        client, _, sid, _ = opened_session
        resp = client.post(f"/session/{sid}/close")
        assert resp.status_code == 200
        assert resp.json()["ok"] is True

    def test_close_unknown_session_silent(self, app_client):
        """remove 对未知 session 静默处理（返回 200）。"""
        client, _ = app_client
        resp = client.post("/session/unknown/close")
        assert resp.status_code == 200

    def test_model_refresh(self, opened_session):
        client, _, sid, _ = opened_session
        resp = client.post(f"/session/{sid}/model")
        assert resp.status_code == 200
        assert "pages" in resp.json()

    def test_model_unknown_session_404(self, app_client):
        client, _ = app_client
        resp = client.post("/session/unknown/model")
        assert resp.status_code == 404


class TestLoadStream:
    def test_load_streams_pages(self, opened_session):
        client, _, sid, _ = opened_session
        resp = client.post(f"/session/{sid}/load")
        assert resp.status_code == 200
        # NDJSON：多行 JSON
        lines = [line for line in resp.text.strip().split("\n") if line]
        assert len(lines) >= 2  # 至少每页一条 + 结束哨兵
        last = __import__("json").loads(lines[-1])
        assert last["message"] == "done"
        assert last["current"] == 3

    def test_load_unknown_session_404(self, app_client):
        client, _ = app_client
        resp = client.post("/session/unknown/load")
        assert resp.status_code == 404


# ---- 渲染 --------------------------------------------------------------


class TestRenderRoutes:
    def test_render_thumbnail(self, opened_session):
        client, _, sid, _ = opened_session
        resp = client.post(
            f"/session/{sid}/render_thumbnail", json={"page": 0, "size": 128}
        )
        assert resp.status_code == 200
        assert int(resp.headers["content-length"]) == len(resp.content)
        assert resp.headers["content-type"] == "image/png"
        assert resp.content[:8] == b"\x89PNG\r\n\x1a\n"

    def test_render_preview(self, opened_session):
        client, _, sid, _ = opened_session
        resp = client.post(
            f"/session/{sid}/render_preview", json={"page": 0, "dpi": 72}
        )
        assert resp.status_code == 200
        assert int(resp.headers["content-length"]) == len(resp.content)
        assert resp.content[:8] == b"\x89PNG\r\n\x1a\n"

    def test_render_thumbnail_invalid_page_400(self, opened_session):
        client, _, sid, _ = opened_session
        resp = client.post(
            f"/session/{sid}/render_thumbnail", json={"page": 999, "size": 128}
        )
        assert resp.status_code == 400

    def test_render_preview_invalid_page_400(self, opened_session):
        client, _, sid, _ = opened_session
        resp = client.post(
            f"/session/{sid}/render_preview", json={"page": 999, "dpi": 72}
        )
        assert resp.status_code == 400

    def test_render_thumbnail_internal_error_500(self, opened_session, monkeypatch):
        client, backend, sid, _ = opened_session

        def _boom(file_path, page_index, dpi):
            raise RuntimeError("render boom")

        monkeypatch.setattr(backend, "_render_page_pixels", _boom)
        resp = client.post(
            f"/session/{sid}/render_thumbnail", json={"page": 0, "size": 128}
        )
        assert resp.status_code == 500

    def test_render_page_pixels_keeps_current_document_open(
        self, tmp_path, monkeypatch
    ):
        """渲染读取当前 doc，不能关闭会话持有的文档。"""
        from vibeocr.runtime.documents import pdf_backend_process as backend

        path = _create_test_pdf(tmp_path / "rp.pdf", num_pages=1)
        doc = fitz.open(path)
        original_close = fitz.Document.close

        def _fail_close(self):
            raise RuntimeError("close boom")

        monkeypatch.setattr(fitz.Document, "close", _fail_close)
        try:
            samples, w, h = backend._render_page_pixels(doc, 0, 72.0)
            assert isinstance(samples, bytes)
            assert w > 0 and h > 0
        finally:
            monkeypatch.setattr(fitz.Document, "close", original_close)
            assert not doc.is_closed
            doc.close()


# ---- detect_text_layers ------------------------------------------------


class TestDetectRoute:
    def test_detect_text_layers(self, opened_session):
        client, _, sid, _ = opened_session
        resp = client.post(f"/session/{sid}/detect_text_layers", json={"page": 0})
        assert resp.status_code == 200
        body = resp.json()
        assert "text_layers" in body

    def test_detect_text_layers_internal_error_500(self, opened_session, monkeypatch):
        client, backend, sid, _ = opened_session

        def _boom(doc, page):
            raise RuntimeError("detect boom")

        monkeypatch.setattr(backend.PdfService, "detect_text_layers", _boom)
        resp = client.post(f"/session/{sid}/detect_text_layers", json={"page": 0})
        assert resp.status_code == 500


# ---- 变更操作 ----------------------------------------------------------


class TestMutateRoutes:
    def test_rotate(self, opened_session):
        client, _, sid, _ = opened_session
        resp = client.post(f"/session/{sid}/rotate", json={"pages": [0], "angle": 90})
        assert resp.status_code == 200
        diff = resp.json()["diff"]
        assert "replaced_pages" in diff

    def test_rotate_internal_error_500(self, opened_session, monkeypatch):
        client, backend, sid, _ = opened_session

        def _boom(*a, **k):
            raise RuntimeError("rot boom")

        monkeypatch.setattr(backend.PdfService, "rotate_pages", _boom)
        resp = client.post(f"/session/{sid}/rotate", json={"pages": [0], "angle": 90})
        assert resp.status_code == 500

    def test_delete_pages(self, opened_session):
        client, _, sid, _ = opened_session
        resp = client.post(f"/session/{sid}/delete_pages", json={"pages": [1]})
        assert resp.status_code == 200
        assert resp.json()["diff"]["structural_change"] is True

    def test_insert_blank(self, opened_session):
        client, _, sid, _ = opened_session
        resp = client.post(
            f"/session/{sid}/insert_blank",
            json={"after_index": 0, "width": 612, "height": 792},
        )
        assert resp.status_code == 200

    def test_insert_from(self, opened_session, tmp_path):
        client, _, sid, _ = opened_session
        other = _create_test_pdf(tmp_path / "other.pdf", num_pages=1)
        resp = client.post(
            f"/session/{sid}/insert_from",
            json={"source_path": str(other), "after_index": 0},
        )
        assert resp.status_code == 200

    def test_move_page(self, opened_session):
        client, _, sid, _ = opened_session
        resp = client.post(
            f"/session/{sid}/move_page", json={"from_index": 0, "to_index": 2}
        )
        assert resp.status_code == 200

    def test_reorder(self, opened_session):
        client, _, sid, _ = opened_session
        resp = client.post(f"/session/{sid}/reorder", json={"new_order": [2, 1, 0]})
        assert resp.status_code == 200

    def test_insert_blank_internal_error_500(self, opened_session, monkeypatch):
        client, backend, sid, _ = opened_session
        monkeypatch.setattr(
            backend.PdfService,
            "insert_blank_page",
            lambda *a, **k: (_ for _ in ()).throw(RuntimeError("x")),
        )
        resp = client.post(
            f"/session/{sid}/insert_blank",
            json={"after_index": 0, "width": 612, "height": 792},
        )
        assert resp.status_code == 500

    def test_insert_from_internal_error_500(self, opened_session, monkeypatch):
        client, backend, sid, _ = opened_session
        monkeypatch.setattr(
            backend.PdfService,
            "insert_pages_from",
            lambda *a, **k: (_ for _ in ()).throw(RuntimeError("x")),
        )
        resp = client.post(
            f"/session/{sid}/insert_from",
            json={"source_path": "x", "after_index": 0},
        )
        assert resp.status_code == 500

    def test_move_page_internal_error_500(self, opened_session, monkeypatch):
        client, backend, sid, _ = opened_session
        monkeypatch.setattr(
            backend.PdfService,
            "move_page",
            lambda *a, **k: (_ for _ in ()).throw(RuntimeError("x")),
        )
        resp = client.post(
            f"/session/{sid}/move_page", json={"from_index": 0, "to_index": 1}
        )
        assert resp.status_code == 500

    def test_reorder_internal_error_500(self, opened_session, monkeypatch):
        client, backend, sid, _ = opened_session
        monkeypatch.setattr(
            backend.PdfService,
            "reorder_pages",
            lambda *a, **k: (_ for _ in ()).throw(RuntimeError("x")),
        )
        resp = client.post(f"/session/{sid}/reorder", json={"new_order": [0, 1, 2]})
        assert resp.status_code == 500

    def test_delete_pages_internal_error_500(self, opened_session, monkeypatch):
        client, backend, sid, _ = opened_session
        monkeypatch.setattr(
            backend.PdfService,
            "delete_pages",
            lambda *a, **k: (_ for _ in ()).throw(RuntimeError("x")),
        )
        resp = client.post(f"/session/{sid}/delete_pages", json={"pages": [0]})
        assert resp.status_code == 500


# ---- 文字层操作 --------------------------------------------------------


class TestTextLayerRoutes:
    def _ocr_result_dict(self):
        return {
            "preproc_angle": 0,
            "text_blocks": [
                {
                    "text": "hello",
                    "score": 0.9,
                    "bbox": [50, 50, 200, 100],
                    "page_idx": 0,
                    "label": "text",
                    "order": 0,
                }
            ],
        }

    @pytest.mark.parametrize(
        "pipeline", ["PaddleOCR-VL-Document", "PaddleOCR-VL", "PaddleOCR-VL-Region"]
    )
    def test_layout_coordinates_never_replace_pdf_text(self, opened_session, pipeline):
        from pathlib import Path

        client, backend, sid, path = opened_session
        session = backend._get_registry().get(sid)
        original = Path(path).read_bytes()
        before = [page.get_text() for page in session.doc]
        assert before[0]
        base = f"/session/{sid}"
        result = {**self._ocr_result_dict(), "pipeline_type": pipeline}
        bad = {"page": 1, "ocr_result": result}
        good = {"page": 0, "ocr_result": self._ocr_result_dict()}
        for operation, data in (
            ("add_text_layer", {**bad, "overwrite": True}),
            (
                "add_text_layer_batch",
                {"pages": [good, bad], "overwrite": True, "save": True},
            ),
            (
                "rewrite_text_layer",
                {
                    "page": 0,
                    "text_blocks": [
                        {**result["text_blocks"][0], "content_id": "vl-doc-1"}
                    ],
                },
            ),
        ):
            response = client.post(f"{base}/{operation}", json=data)
            assert response.status_code == 422
            assert "VL" in response.text
            assert [page.get_text() for page in session.doc] == before
            assert Path(path).read_bytes() == original

        response = client.post(
            f"{base}/add_text_layer_batch", json={"pages": [good], "overwrite": True}
        )
        assert response.status_code == 200
        assert "hello" in session.doc[0].get_text()

    def test_legacy_page_prefixed_blocks_cannot_replace_existing_text(
        self, opened_session
    ):
        from pathlib import Path

        client, backend, sid, path = opened_session
        session = backend._get_registry().get(sid)
        original = Path(path).read_bytes()
        before = session.doc[0].get_text()
        assert before
        url = f"/session/{sid}/add_text_layer"
        block = {"text": "layout", "bbox": None, "score": None, "page_idx": 0}
        payload = {"page": 0, "overwrite": True, "ocr_result": {"text_blocks": [block]}}
        for box in (None, [15, 10, 500, 900]):
            block.update(content_id="page-0-vl-doc-3", bbox=box)
            response = client.post(url, json=payload)
            assert response.status_code == 422 and "VL" in response.text
            assert session.doc[0].get_text() == before
        # A legacy projection may have lost both pipeline and block IDs.
        del block["content_id"]
        for box in (None, [15, 10, 15, 900]):
            block["bbox"] = box
            response = client.post(url, json=payload)
            assert response.status_code == 422
            assert session.doc[0].get_text() == before
            assert Path(path).read_bytes() == original
        payload["ocr_result"] = self._ocr_result_dict()
        response = client.post(url, json=payload)
        assert response.status_code == 200 and "hello" in session.doc[0].get_text()

    def test_historical_vl_ids_survive_page_projection_without_pipeline(
        self, opened_session
    ):
        from pathlib import Path

        client, backend, sid, path = opened_session
        session = backend._get_registry().get(sid)
        original = Path(path).read_bytes()
        before = session.doc[0].get_text()
        for projection in (
            {"content_id": "paddlocr-vl-block-0"},
            {"content_id": "page-0-paddlocr-vl-table-1"},
            # Legacy providers could supply opaque IDs for both text and tables.
            {
                "content_id": "page-0-provider-table-1",
                "score": None,
                "bbox": [15, 100, 850, 450],
                "label": "table",
                "text": "A\tB",
            },
            {"content_id": "42", "label": "text"},
            {"content_index": 0},
            {"label": "table", "score": None},
        ):
            result = self._ocr_result_dict()
            result["text_blocks"][0].update(projection)
            page = {"page": 0, "ocr_result": result}
            for route, payload in (
                ("add_text_layer", {**page, "overwrite": True}),
                ("rewrite_text_layer", {"page": 0, **result}),
                (
                    "add_text_layer_batch",
                    {"pages": [page], "overwrite": True, "save": True},
                ),
            ):
                response = client.post(f"/session/{sid}/{route}", json=payload)
                assert response.status_code == 422 and "VL" in response.text
                assert session.doc[0].get_text() == before
                assert Path(path).read_bytes() == original

    def test_zero_write_batch_does_not_checkpoint_pending_changes(self, opened_session):
        from pathlib import Path

        client, backend, sid, path = opened_session
        session = backend._get_registry().get(sid)
        original = Path(path).read_bytes()
        valid = {"page": 0, "ocr_result": self._ocr_result_dict(), "overwrite": True}
        assert (
            client.post(f"/session/{sid}/add_text_layer", json=valid).status_code == 200
        )
        assert session.pdf_document.is_modified
        invalid = self._ocr_result_dict()
        invalid["text_blocks"][0]["bbox"] = [15, 10, 15, 900]
        response = client.post(
            f"/session/{sid}/add_text_layer_batch",
            json={
                "pages": [{"page": 0, "ocr_result": invalid}],
                "overwrite": True,
                "save": True,
            },
        )
        assert response.status_code == 200
        assert response.json()["extra"]["results"]["0"][0] == 0
        assert response.json()["extra"]["saved"] is False
        assert session.pdf_document.is_modified
        assert "hello" in session.doc[0].get_text()
        assert Path(path).read_bytes() == original

    @pytest.mark.parametrize("identifier", ["vl-doc-1", "paddlocr-vl-block-1"])
    def test_save_rejects_cached_layout_even_with_bbox(
        self, opened_session, identifier
    ):
        from pathlib import Path

        from vibeocr.runtime.recognition.models.ocr_result import TextBlock

        client, backend, sid, path = opened_session
        session = backend._get_registry().get(sid)
        original = Path(path).read_bytes()
        before = session.doc[0].get_text()
        session.pdf_document.pages[0].ocr_text_blocks = [
            TextBlock(
                text="layout", score=None, bbox=(5, 5, 500, 300), content_id=identifier
            )
        ]
        response = client.post(
            f"/session/{sid}/save", json={"rewrite_text_layers": True}
        )
        assert response.status_code == 422
        assert "VL" in response.text
        assert session.doc[0].get_text() == before
        assert Path(path).read_bytes() == original

    def test_add_text_layer(self, opened_session):
        client, _, sid, _ = opened_session
        resp = client.post(
            f"/session/{sid}/add_text_layer",
            json={
                "page": 0,
                "ocr_result": self._ocr_result_dict(),
                "overwrite": False,
                "pdf_settings": None,
            },
        )
        assert resp.status_code == 200
        assert resp.json()["diff"]["modified_flag"] is True

    def test_add_text_layer_internal_error_500(self, opened_session, monkeypatch):
        client, backend, sid, _ = opened_session
        monkeypatch.setattr(
            backend.PdfService,
            "add_text_layer",
            lambda *a, **k: (_ for _ in ()).throw(RuntimeError("x")),
        )
        resp = client.post(
            f"/session/{sid}/add_text_layer",
            json={"page": 0, "ocr_result": self._ocr_result_dict()},
        )
        assert resp.status_code == 500

    def test_add_text_layer_batch_no_save(self, opened_session):
        client, _, sid, _ = opened_session
        resp = client.post(
            f"/session/{sid}/add_text_layer_batch",
            json={
                "pages": [{"page": 0, "ocr_result": self._ocr_result_dict()}],
                "overwrite": False,
                "save": False,
                "pdf_settings": None,
            },
        )
        assert resp.status_code == 200
        body = resp.json()
        assert "diff" in body
        assert body["extra"]["results"] == {"0": [0, 1]}
        assert "saved" not in body["extra"]

    def test_add_text_layer_batch_with_save(self, opened_session):
        client, _, sid, _path = opened_session
        resp = client.post(
            f"/session/{sid}/add_text_layer_batch",
            json={
                "pages": [{"page": 0, "ocr_result": self._ocr_result_dict()}],
                "overwrite": True,
                "save": True,
                "pdf_settings": None,
            },
        )
        assert resp.status_code == 200
        body = resp.json()
        assert body["extra"]["saved"] is True

    def test_add_text_layer_batch_internal_error_500(self, opened_session, monkeypatch):
        client, backend, sid, _ = opened_session
        monkeypatch.setattr(
            backend.PdfService,
            "add_text_layer_batch",
            lambda *a, **k: (_ for _ in ()).throw(RuntimeError("x")),
        )
        resp = client.post(
            f"/session/{sid}/add_text_layer_batch",
            json={
                "pages": [{"page": 0, "ocr_result": self._ocr_result_dict()}],
            },
        )
        assert resp.status_code == 500

    def test_add_text_layer_batch_save_falls_back_to_compress(
        self, app_client, tmp_path, monkeypatch
    ):
        """save_incremental 失败 → _compress_in_place 回退（lines 644-671）。"""
        from vibeocr.runtime.documents import pdf_backend_process as backend

        backend._REGISTRY = None
        client, _ = app_client
        path = _create_scanned_pdf(tmp_path / "batch_compress.pdf")
        resp = client.post("/session/open", json={"path": str(path)})
        sid = resp.json()["session_id"]

        # save_incremental 返回 False → 走 _compress_in_place
        monkeypatch.setattr(
            backend.PdfService, "save_incremental", lambda *a, **k: False
        )
        # 不 mock _compress_in_place，让它真正跑（单页扫描件可成功）

        resp = client.post(
            f"/session/{sid}/add_text_layer_batch",
            json={
                "pages": [{"page": 0, "ocr_result": self._ocr_result_dict()}],
                "save": True,
            },
        )
        assert resp.status_code == 200
        assert resp.json()["extra"]["saved"] is True

    def test_add_text_layer_batch_save_compress_fail_reopens(
        self, app_client, tmp_path, monkeypatch
    ):
        """save_incremental 失败 + _compress_in_place 也失败 → 重开 doc（lines 657-671）。"""
        from vibeocr.runtime.documents import pdf_backend_process as backend

        backend._REGISTRY = None
        client, _ = app_client
        path = _create_scanned_pdf(tmp_path / "batch_fail.pdf")
        resp = client.post("/session/open", json={"path": str(path)})
        sid = resp.json()["session_id"]

        monkeypatch.setattr(
            backend.PdfService, "save_incremental", lambda *a, **k: False
        )

        def _compress_fail(doc, save_path, clean=False):
            # 模拟 _compress_in_place 失败：close doc + 抛异常
            try:
                doc.close()
            except Exception:
                pass
            raise RuntimeError("compress boom")

        monkeypatch.setattr(backend.PdfService, "_compress_in_place", _compress_fail)

        resp = client.post(
            f"/session/{sid}/add_text_layer_batch",
            json={
                "pages": [{"page": 0, "ocr_result": self._ocr_result_dict()}],
                "save": True,
            },
        )
        assert resp.status_code == 200
        assert resp.json()["extra"]["saved"] is False

    def test_rewrite_text_layer(self, opened_session):
        client, _, sid, _ = opened_session
        # 先加一层
        client.post(
            f"/session/{sid}/add_text_layer",
            json={"page": 0, "ocr_result": self._ocr_result_dict()},
        )
        resp = client.post(
            f"/session/{sid}/rewrite_text_layer",
            json={
                "page": 0,
                "preproc_angle": 0,
                "text_blocks": [
                    {
                        "text": "rewritten",
                        "score": 0.9,
                        "bbox": [50, 50, 200, 100],
                        "page_idx": 0,
                        "label": "text",
                        "order": 0,
                    }
                ],
                "pdf_settings": None,
            },
        )
        assert resp.status_code == 200

    def test_rewrite_text_layer_internal_error_500(self, opened_session, monkeypatch):
        client, backend, sid, _ = opened_session
        monkeypatch.setattr(
            backend.PdfService,
            "rewrite_text_layer",
            lambda *a, **k: (_ for _ in ()).throw(RuntimeError("x")),
        )
        resp = client.post(
            f"/session/{sid}/rewrite_text_layer",
            json={"page": 0, "preproc_angle": 0, "text_blocks": []},
        )
        assert resp.status_code == 500

    def test_rewrite_text_layer_strict_reject_returns_422_preserves_original(
        self, opened_scanned_session
    ):
        """含人工编辑块且无法容纳 → 服务层整页不提交（(0, n)）；路由必须
        明确 422（沿 update_block_text 模式），doc 内容/模型块/dirty 全部
        原状，不得返回无条件 modified=True 的假成功。"""
        client, backend, sid, _ = opened_scanned_session
        _add_layer(client, sid)
        session = backend._get_registry().get(sid)
        text_before = session.doc[0].get_text()
        blocks_before = [b.text for b in session.pdf_document.pages[0].ocr_text_blocks]
        modified_before = session.pdf_document.is_modified
        huge = "放不下的超长编辑" * 200
        resp = client.post(
            f"/session/{sid}/rewrite_text_layer",
            json={
                "page": 0,
                "preproc_angle": 0,
                "text_blocks": [
                    {
                        "text": huge,
                        "score": 0.9,
                        "bbox": [60, 60, 160, 130],
                        "page_idx": 0,
                        "is_manually_edited": True,
                    },
                    {
                        "text": "world",
                        "score": 0.0,
                        "score_unknown": True,
                        "bbox": [50, 150, 300, 220],
                        "page_idx": 0,
                    },
                ],
            },
        )
        assert resp.status_code == 422, resp.text
        assert session.doc[0].get_text() == text_before
        assert [
            b.text for b in session.pdf_document.pages[0].ocr_text_blocks
        ] == blocks_before
        assert session.pdf_document.is_modified == modified_before

    def test_rewrite_text_layer_no_writable_block_returns_422_not_fake_success(
        self, opened_scanned_session
    ):
        """空文本块被服务层反序列化过滤后 written=0 → 整页未提交：明确 422，
        不改变空块被静默过滤的既有语义，也不得返回 modified=True 假成功。"""
        client, backend, sid, _ = opened_scanned_session
        _add_layer(client, sid)
        session = backend._get_registry().get(sid)
        text_before = session.doc[0].get_text()
        blocks_before = [b.text for b in session.pdf_document.pages[0].ocr_text_blocks]
        modified_before = session.pdf_document.is_modified
        resp = client.post(
            f"/session/{sid}/rewrite_text_layer",
            json={
                "page": 0,
                "preproc_angle": 0,
                "text_blocks": [
                    {
                        "text": "   ",
                        "score": 0.9,
                        "bbox": [50, 50, 200, 100],
                        "page_idx": 0,
                    }
                ],
            },
        )
        assert resp.status_code == 422, resp.text
        assert session.doc[0].get_text() == text_before
        assert [
            b.text for b in session.pdf_document.pages[0].ocr_text_blocks
        ] == blocks_before
        assert session.pdf_document.is_modified == modified_before

    def test_rewrite_text_layer_partial_non_manual_write_stays_success(
        self, opened_scanned_session, monkeypatch
    ):
        """纯 OCR 块（无人工编辑）部分写入仍允许部分提交：written>0 即成功，
        不因 skipped>0 被升级为全拒绝；实际 PDF 保留已写块、被跳块未写入。"""
        client, backend, sid, _ = opened_scanned_session
        _add_layer(client, sid)
        real_write = backend.PdfService._write_blocks_to_page

        def _drop_one(doc, page_index, text_blocks, preproc_angle, settings, **kw):
            kept = text_blocks[:1]
            written, skipped = real_write(
                doc, page_index, kept, preproc_angle, settings, **kw
            )
            return written, skipped + len(text_blocks) - len(kept)

        monkeypatch.setattr(backend.PdfService, "_write_blocks_to_page", _drop_one)
        resp = client.post(
            f"/session/{sid}/rewrite_text_layer",
            json={
                "page": 0,
                "preproc_angle": 0,
                "text_blocks": [
                    {
                        "text": "hello",
                        "score": 0.9,
                        "bbox": [50, 50, 700, 120],
                        "page_idx": 0,
                    },
                    {
                        "text": "world",
                        "score": 0.0,
                        "score_unknown": True,
                        "bbox": [50, 150, 300, 220],
                        "page_idx": 0,
                    },
                ],
            },
        )
        assert resp.status_code == 200, resp.text
        assert resp.json()["diff"]["modified_flag"] is True
        session = backend._get_registry().get(sid)
        assert session.pdf_document.is_modified is True
        page_text = session.doc[0].get_text()
        assert "hello" in page_text
        assert "world" not in page_text

    def test_rewrite_text_layer_success_reports_is_modified_truth_and_model(
        self, opened_scanned_session
    ):
        """成功重写：diff.modified 取 pdf_document.is_modified 真值，模型块被
        整页替换（含人工编辑标记），doc 内可提取新文本。"""
        client, backend, sid, _ = opened_scanned_session
        _add_layer(client, sid)
        resp = client.post(
            f"/session/{sid}/rewrite_text_layer",
            json={
                "page": 0,
                "preproc_angle": 0,
                "text_blocks": [
                    {
                        "text": "改后的完整长句文本TAIL77",
                        "score": 0.9,
                        "bbox": [50, 50, 700, 120],
                        "page_idx": 0,
                        "is_manually_edited": True,
                    },
                    {
                        "text": "world",
                        "score": 0.0,
                        "score_unknown": True,
                        "bbox": [50, 150, 300, 220],
                        "page_idx": 0,
                    },
                ],
            },
        )
        assert resp.status_code == 200, resp.text
        body = resp.json()
        assert body["diff"]["modified_flag"] is True
        session = backend._get_registry().get(sid)
        assert session.pdf_document.is_modified is True
        texts = [b.text for b in session.pdf_document.pages[0].ocr_text_blocks]
        assert texts == ["改后的完整长句文本TAIL77", "world"]
        assert "改后的完整长句文本TAIL77" in session.doc[0].get_text()
        assert "hello" not in session.doc[0].get_text()

    def test_update_block_text(self, opened_scanned_session):
        """成功编辑：doc 内文字真实替换，模型/dirty 同步，未改块保留。"""
        client, backend, sid, _ = opened_scanned_session
        _add_layer(
            client,
            sid,
            blocks=[
                {"text": "hello", "score": 0.9, "bbox": [50, 50, 700, 120]},
                {"text": "world", "score": None, "bbox": [50, 150, 300, 220]},
            ],
        )
        new_text = "改后的中文长句 mixed with English words 123"
        resp = client.post(
            f"/session/{sid}/update_block_text",
            json={
                "page": 0,
                "block_index": 0,
                "new_text": new_text,
                "expected_old_text": "hello",
            },
        )
        assert resp.status_code == 200, resp.text
        body = resp.json()
        assert body["extra"]["changed"] is True
        assert body["diff"]["modified_flag"] is True
        page_mirror = body["diff"]["replaced_pages"][0]
        assert page_mirror["ocr_text_blocks"][0]["text"] == new_text
        assert page_mirror["ocr_text_blocks"][0]["is_manually_edited"] is True
        assert page_mirror["ocr_text_blocks"][1]["text"] == "world"
        session = backend._get_registry().get(sid)
        assert session.pdf_document.is_modified is True
        page_text = session.doc[0].get_text()
        assert new_text in page_text
        assert "hello" not in page_text
        assert "world" in page_text

    def test_update_block_text_out_of_range_rejected(self, opened_scanned_session):
        client, _, sid, _ = opened_scanned_session
        resp = client.post(
            f"/session/{sid}/update_block_text",
            json={"page": 0, "block_index": 999, "new_text": "x"},
        )
        assert resp.status_code == 400

    def test_update_block_text_page_index_fail_closed(self, opened_scanned_session):
        """负索引不得回绕改错页；越界页 400。"""
        client, _, sid, _ = opened_scanned_session
        _add_layer(client, sid)
        for page in (-1, 999):
            resp = client.post(
                f"/session/{sid}/update_block_text",
                json={"page": page, "block_index": 0, "new_text": "x"},
            )
            assert resp.status_code == 400

    def test_update_block_text_blank_text_rejected(self, opened_scanned_session):
        client, _, sid, _ = opened_scanned_session
        _add_layer(client, sid)
        for new_text in ("", "   "):
            resp = client.post(
                f"/session/{sid}/update_block_text",
                json={"page": 0, "block_index": 0, "new_text": new_text},
            )
            assert resp.status_code == 400

    def test_update_block_text_expected_old_text_mismatch(self, opened_scanned_session):
        client, _, sid, _ = opened_scanned_session
        _add_layer(client, sid)
        resp = client.post(
            f"/session/{sid}/update_block_text",
            json={
                "page": 0,
                "block_index": 0,
                "new_text": "x",
                "expected_old_text": "stale",
            },
        )
        assert resp.status_code == 409

    def test_update_block_text_missing_geometry_rejected(self, opened_scanned_session):
        """目标页存在缺 bbox 的块 → 422，doc/模型保持原状。"""
        client, backend, sid, _ = opened_scanned_session
        _add_layer(client, sid)
        session = backend._get_registry().get(sid)
        session.pdf_document.pages[0].ocr_text_blocks[1].bbox = None
        text_before = session.doc[0].get_text()
        resp = client.post(
            f"/session/{sid}/update_block_text",
            json={"page": 0, "block_index": 0, "new_text": "x"},
        )
        assert resp.status_code == 422
        assert session.doc[0].get_text() == text_before
        assert session.pdf_document.pages[0].ocr_text_blocks[0].text == "hello"

    def test_update_block_text_partial_skip_preserves_original(
        self, opened_scanned_session, monkeypatch
    ):
        """require_all：目标块被跳过 → 提交前拒绝，原内容/模型不变。"""
        client, backend, sid, _ = opened_scanned_session
        _add_layer(client, sid)
        session = backend._get_registry().get(sid)
        text_before = session.doc[0].get_text()
        modified_before = session.pdf_document.is_modified

        real_write = backend.PdfService._write_blocks_to_page

        def _skip_one(doc, page_index, text_blocks, preproc_angle, settings, **kw):
            written, skipped = real_write(
                doc, page_index, text_blocks, preproc_angle, settings, **kw
            )
            return written - 1, skipped + 1

        monkeypatch.setattr(backend.PdfService, "_write_blocks_to_page", _skip_one)
        resp = client.post(
            f"/session/{sid}/update_block_text",
            json={"page": 0, "block_index": 0, "new_text": "x"},
        )
        assert resp.status_code == 422
        assert session.doc[0].get_text() == text_before
        assert session.pdf_document.is_modified == modified_before
        assert session.pdf_document.pages[0].ocr_text_blocks[0].text == "hello"

    def test_update_block_text_internal_error_500(self, opened_session, monkeypatch):
        client, backend, sid, _ = opened_session
        # 让 pages[req.page] 访问抛异常
        session = backend._get_registry().get(sid)
        original_pages = session.pdf_document.pages

        class _BoomList:
            def __getitem__(self, idx):
                raise RuntimeError("pages boom")

            def __len__(self):
                return 1

        session.pdf_document.pages = _BoomList()
        try:
            resp = client.post(
                f"/session/{sid}/update_block_text",
                json={"page": 0, "block_index": 0, "new_text": "x"},
            )
            assert resp.status_code == 500
        finally:
            session.pdf_document.pages = original_pages


# ---- 流式删除文字层 ----------------------------------------------------


class TestDeleteLayersStream:
    def test_delete_text_layers_stream(self, opened_session):
        client, _, sid, _ = opened_session
        # 先加层
        client.post(
            f"/session/{sid}/add_text_layer",
            json={
                "page": 0,
                "ocr_result": {
                    "preproc_angle": 0,
                    "text_blocks": [
                        {"text": "hi", "score": 0.9, "bbox": [50, 50, 200, 100]}
                    ],
                },
            },
        )
        resp = client.post(f"/session/{sid}/delete_text_layers", json={"pages": [0]})
        assert resp.status_code == 200
        lines = [line for line in resp.text.strip().split("\n") if line]
        assert len(lines) >= 2
        last = __import__("json").loads(lines[-1])
        assert last["message"] == "done"

    def test_delete_text_layers_no_text_page(self, opened_session):
        """无文字页删除应正常返回（payload=(0,0,False)）。"""
        client, _, sid, _ = opened_session
        resp = client.post(f"/session/{sid}/delete_text_layers", json={"pages": [0]})
        assert resp.status_code == 200

    def test_delete_text_layers_page_error_continues(self, opened_session, monkeypatch):
        """单页异常应被捕获、继续（lines 783-788）。"""
        client, backend, sid, _ = opened_session

        def _boom(doc, pdf_document, page):
            raise RuntimeError("delete boom")

        monkeypatch.setattr(backend.PdfService, "delete_text_layers", _boom)
        # page_has_text 也抛，使异常在锁内发生
        monkeypatch.setattr(
            backend.PdfService,
            "page_has_text",
            lambda *a, **k: (_ for _ in ()).throw(RuntimeError("ph boom")),
        )
        resp = client.post(f"/session/{sid}/delete_text_layers", json={"pages": [0]})
        assert resp.status_code == 200
        lines = [line for line in resp.text.strip().split("\n") if line]
        # 第一行 payload 应为 None（异常路径）
        first = __import__("json").loads(lines[0])
        assert first["page_payload"] is None


# ---- save 路由 ---------------------------------------------------------


class TestSaveRoute:
    def test_save_in_place(self, opened_session):
        client, _, sid, _ = opened_session
        # 改动一下
        client.post(f"/session/{sid}/rotate", json={"pages": [0], "angle": 90})
        resp = client.post(
            f"/session/{sid}/save",
            json={"path": None, "pdf_settings": None, "rewrite_text_layers": False},
        )
        assert resp.status_code == 200
        body = resp.json()
        assert body["path"]

    def test_save_to_new_path(self, opened_session, tmp_path):
        client, _, sid, _ = opened_session
        new_path = str(tmp_path / "saved.pdf")
        resp = client.post(
            f"/session/{sid}/save",
            json={"path": new_path, "pdf_settings": None, "rewrite_text_layers": False},
        )
        assert resp.status_code == 200
        assert resp.json()["path"] == new_path

    def test_save_internal_error_500(self, opened_session, monkeypatch):
        client, backend, sid, _ = opened_session
        monkeypatch.setattr(
            backend.PdfService,
            "save_with_rewrite",
            lambda *a, **k: (_ for _ in ()).throw(RuntimeError("x")),
        )
        resp = client.post(
            f"/session/{sid}/save",
            json={"path": None, "pdf_settings": None, "rewrite_text_layers": False},
        )
        assert resp.status_code == 500


# ---- 其它路由 ----------------------------------------------------------


class TestOtherRoutes:
    def test_deskew_returns_501(self, opened_session):
        client, _, sid, _ = opened_session
        resp = client.post(f"/session/{sid}/deskew", json={"pages": [0]})
        assert resp.status_code == 501

    def test_cancel(self, opened_session):
        client, _, sid, _ = opened_session
        resp = client.post(f"/session/{sid}/cancel")
        assert resp.status_code == 200
        assert resp.json()["ok"] is True

    def test_reset_cancel(self, opened_session):
        client, _, sid, _ = opened_session
        resp = client.post(f"/session/{sid}/reset_cancel")
        assert resp.status_code == 200
        assert resp.json()["ok"] is True


# ---- mirror/diff 构造函数 ---------------------------------------------


class TestMirrorBuilders:
    def test_text_layer_to_mirror(self):
        from vibeocr.runtime.documents.models.pdf_document import TextLayerInfo
        from vibeocr.runtime.documents.pdf_backend_process import _text_layer_to_mirror

        tl = TextLayerInfo(
            index=0, text_preview="hi", char_count=2, bbox=(1, 2, 3, 4), color_id=0
        )
        m = _text_layer_to_mirror(tl)
        assert m.text_preview == "hi"
        assert m.char_count == 2

    def test_text_block_to_mirror(self):
        from vibeocr.runtime.documents.pdf_backend_process import _text_block_to_mirror
        from vibeocr.runtime.recognition.models.ocr_result import TextBlock

        b = TextBlock(text="x", score=0.5, bbox=(1, 2, 3, 4), page_idx=0)
        m = _text_block_to_mirror(b)
        assert m.text == "x"
        assert m.score == 0.5

    def test_page_to_mirror(self):
        from vibeocr.runtime.documents.models.pdf_document import PdfPageInfo
        from vibeocr.runtime.documents.pdf_backend_process import _page_to_mirror

        info = PdfPageInfo(page_index=0, rotation=90)
        m = _page_to_mirror(info)
        assert m.page_index == 0
        assert m.rotation == 90

    def test_doc_to_mirror(self):
        from vibeocr.runtime.documents.models.pdf_document import PdfDocument
        from vibeocr.runtime.documents.pdf_backend_process import _doc_to_mirror

        d = PdfDocument(file_path="x.pdf")
        d.pages = []
        m = _doc_to_mirror(d)
        assert m.file_path == "x.pdf"

    def test_diff_full(self):
        from vibeocr.runtime.documents.models.pdf_document import PdfDocument
        from vibeocr.runtime.documents.pdf_backend_process import _diff_full

        d = PdfDocument(file_path="x.pdf")
        d.pages = []
        diff = _diff_full(d)
        assert diff.structural_change is True
        assert diff.full_model is not None

    def test_diff_pages_with_invalidate(self):
        from vibeocr.runtime.documents.models.pdf_document import PdfDocument
        from vibeocr.runtime.documents.pdf_backend_process import _diff_pages

        d = PdfDocument(file_path="x.pdf")
        from vibeocr.runtime.documents.models.pdf_document import PdfPageInfo

        d.pages = [PdfPageInfo(page_index=0), PdfPageInfo(page_index=1)]
        diff = _diff_pages(d, [0, 1], invalidate_thumbnails=[0], modified=True)
        assert len(diff.replaced_pages) == 2
        assert diff.invalidated_thumbnails == [0]
        assert diff.modified_flag is True

    def test_diff_pages_out_of_range_filtered(self):
        """_diff_pages 中越界页索引应被过滤（line 151 条件）。"""
        from vibeocr.runtime.documents.models.pdf_document import (
            PdfDocument,
            PdfPageInfo,
        )
        from vibeocr.runtime.documents.pdf_backend_process import _diff_pages

        d = PdfDocument(file_path="x.pdf")
        d.pages = [PdfPageInfo(page_index=0)]
        diff = _diff_pages(d, [0, 999])  # 999 越界
        assert len(diff.replaced_pages) == 1


# ---- registry 边界 ----------------------------------------------------


class TestRegistryEdges:
    def test_get_unknown_raises_404(self):
        from fastapi import HTTPException
        from vibeocr.runtime.documents.pdf_backend_process import SessionRegistry

        reg = SessionRegistry()
        with pytest.raises(HTTPException) as exc:
            reg.get("unknown")
        assert exc.value.status_code == 404

    def test_count(self):
        from vibeocr.runtime.documents.pdf_backend_process import SessionRegistry

        reg = SessionRegistry()
        assert reg.count() == 0

    def test_fitz_op_rejects_closing_session(self):
        """_fitz_op 对非 OPEN 状态抛 409（lines 285-286）。"""
        from fastapi import HTTPException
        from vibeocr.runtime.documents.pdf_backend_process import (
            BackendSession,
            _fitz_op,
        )

        s = BackendSession(
            session_id="x",
            file_path="x",
            doc=MagicMock(),
            pdf_document=MagicMock(),
        )
        s.state = "CLOSING"
        with pytest.raises(HTTPException) as exc:
            with _fitz_op(s):
                pass
        assert exc.value.status_code == 409


# ---- _settings_from_dict ---------------------------------------------


class TestSettingsFromDict:
    def test_none_returns_none(self):
        from vibeocr.runtime.documents.pdf_backend_process import _settings_from_dict

        assert _settings_from_dict(None) is None

    def test_dict_returns_settings(self):
        from vibeocr.runtime.documents.models.pdf_ocr_options import PdfGlobalSettings
        from vibeocr.runtime.documents.pdf_backend_process import _settings_from_dict

        s = _settings_from_dict({"compress_on_save": False})
        assert isinstance(s, PdfGlobalSettings)
        assert s.compress_on_save is False


# ---- load 异常路径 ----------------------------------------------------


class TestLoadEdgeCases:
    def test_load_page_exception_continues(self, opened_session, monkeypatch):
        """load 单页异常应被捕获、继续；哨兵如实标记 incomplete 与完成页数。"""
        client, backend, sid, _ = opened_session

        call = {"n": 0}
        real_detect = backend._detect_one_page

        def _boom(session, i):
            call["n"] += 1
            if call["n"] == 1:
                raise RuntimeError("load page boom")
            # 后续页正常（先取真实函数，避免回调自身无限递归）
            return real_detect(session, i)

        monkeypatch.setattr(backend, "_detect_one_page", _boom)
        resp = client.post(f"/session/{sid}/load")
        assert resp.status_code == 200
        # 2 页成功 + 结束哨兵；失败页不得被伪装成全量完成。
        lines = [line for line in resp.text.strip().split("\n") if line]
        assert len(lines) == 3
        last = __import__("json").loads(lines[-1])
        assert last["message"] == "incomplete"
        assert last["current"] == 2
        assert last["total"] == 3

    def test_load_cancelled_breaks_early(self, opened_session):
        """load 中 cancel_event 被 set → 提前 break；哨兵标记 cancelled/0 页。"""
        client, backend, sid, _ = opened_session
        # 先设置 cancel
        session = backend._get_registry().get(sid)
        session.cancel_event.set()
        resp = client.post(f"/session/{sid}/load")
        assert resp.status_code == 200
        lines = [line for line in resp.text.strip().split("\n") if line]
        # 第一页就 break → 只有结束哨兵
        assert len(lines) == 1
        last = __import__("json").loads(lines[-1])
        assert last["message"] == "cancelled"
        assert last["current"] == 0
        assert last["total"] == 3


class TestRenderPreviewError:
    def test_render_preview_internal_error_500(self, opened_session, monkeypatch):
        """render_preview 非 HTTPException → 500（lines 466-467）。"""
        client, backend, sid, _ = opened_session

        def _boom(file_path, page_index, dpi):
            raise RuntimeError("preview boom")

        monkeypatch.setattr(backend, "_render_page_pixels", _boom)
        resp = client.post(
            f"/session/{sid}/render_preview", json={"page": 0, "dpi": 72}
        )
        assert resp.status_code == 500


class TestRegistryRemoveCloseException:
    def test_remove_propagates_close_failure_and_keeps_retryable_entry(self):
        """remove() 中 doc.close 抛异常必须传播；条目保留 CLOSING 供重试。"""
        from vibeocr.runtime.documents.pdf_backend_process import (
            BackendSession,
            SessionRegistry,
        )

        reg = SessionRegistry()
        mock_doc = MagicMock()
        mock_doc.close.side_effect = RuntimeError("close boom")
        session = BackendSession(
            session_id="x",
            file_path="x.pdf",
            doc=mock_doc,
            pdf_document=MagicMock(),
        )
        reg._sessions["x"] = session
        # 不吞异常：关闭失败必须传播，且登记保留（不能假 CLOSED 移除）。
        with pytest.raises(RuntimeError, match="close boom"):
            reg.remove("x")
        assert session.state == "CLOSING"
        assert reg.count() == 1
        assert reg._sessions["x"] is session
        # 只有真实关闭成功后才移除登记；重试会再次进入 doc.close。
        mock_doc.close.side_effect = None
        reg.remove("x")
        assert session.state == "CLOSED"
        assert reg.count() == 0
        assert mock_doc.close.call_count == 2


class TestBatchSaveEdgeCases:
    def test_batch_save_no_file_path_skips_save(self, app_client, tmp_path):
        """save=True 但 file_path=None → 跳过 save（branch 633->672）。"""
        from vibeocr.runtime.documents import pdf_backend_process as backend

        backend._REGISTRY = None
        client, _ = app_client
        path = _create_scanned_pdf(tmp_path / "no_fp.pdf")
        resp = client.post("/session/open", json={"path": str(path)})
        sid = resp.json()["session_id"]
        # 清空 file_path
        session = backend._get_registry().get(sid)
        session.pdf_document.file_path = None

        resp = client.post(
            f"/session/{sid}/add_text_layer_batch",
            json={
                "pages": [
                    {
                        "page": 0,
                        "ocr_result": {
                            "preproc_angle": 0,
                            "text_blocks": [
                                {"text": "x", "score": 0.9, "bbox": [50, 50, 200, 100]}
                            ],
                        },
                    }
                ],
                "save": True,
            },
        )
        assert resp.status_code == 200
        # extra.saved 保持默认 True（未落盘但无失败标记）
        assert resp.json()["extra"]["saved"] is True

    def test_batch_save_incremental_exception(self, app_client, tmp_path, monkeypatch):
        """save_incremental 抛异常 → saved=False + 走 compress 回退（lines 637-643）。"""
        from vibeocr.runtime.documents import pdf_backend_process as backend

        backend._REGISTRY = None
        client, _ = app_client
        path = _create_scanned_pdf(tmp_path / "exc.pdf")
        resp = client.post("/session/open", json={"path": str(path)})
        sid = resp.json()["session_id"]

        def _boom(doc, save_path):
            raise RuntimeError("incr boom")

        monkeypatch.setattr(backend.PdfService, "save_incremental", _boom)
        # _compress_in_place 成功（真实单页）
        resp = client.post(
            f"/session/{sid}/add_text_layer_batch",
            json={
                "pages": [
                    {
                        "page": 0,
                        "ocr_result": {
                            "preproc_angle": 0,
                            "text_blocks": [
                                {"text": "x", "score": 0.9, "bbox": [50, 50, 200, 100]}
                            ],
                        },
                    }
                ],
                "save": True,
            },
        )
        assert resp.status_code == 200
        assert resp.json()["extra"]["saved"] is True

    def test_batch_compress_fail_reopen_fail(self, app_client, tmp_path, monkeypatch):
        """compress 失败 + 重开 doc 也失败（lines 666-667）。"""
        from vibeocr.runtime.documents import pdf_backend_process as backend

        backend._REGISTRY = None
        client, _ = app_client
        path = _create_scanned_pdf(tmp_path / "reopen_fail.pdf")
        resp = client.post("/session/open", json={"path": str(path)})
        sid = resp.json()["session_id"]

        monkeypatch.setattr(
            backend.PdfService, "save_incremental", lambda *a, **k: False
        )

        def _compress_fail(doc, save_path, clean=False):
            try:
                doc.close()
            except Exception:
                pass
            raise RuntimeError("compress boom")

        monkeypatch.setattr(backend.PdfService, "_compress_in_place", _compress_fail)
        # 重开也失败。fitz.open() 无参调用是写层的空候选文档，需放行；
        # 仅带参调用（从备份回滚后的磁盘重开）模拟失败。
        _real_open = fitz.open

        def _fail_reopen(*args, **kwargs):
            if args or kwargs:
                raise RuntimeError("reopen boom")
            return _real_open()

        monkeypatch.setattr(fitz, "open", _fail_reopen)
        resp = client.post(
            f"/session/{sid}/add_text_layer_batch",
            json={
                "pages": [
                    {
                        "page": 0,
                        "ocr_result": {
                            "preproc_angle": 0,
                            "text_blocks": [
                                {"text": "x", "score": 0.9, "bbox": [50, 50, 200, 100]}
                            ],
                        },
                    }
                ],
                "save": True,
            },
        )
        assert resp.status_code == 200
        assert resp.json()["extra"]["saved"] is False


class TestDeleteLayersCancelAndPayloads:
    def test_delete_text_layers_cancelled_breaks(self, opened_session):
        """delete_text_layers 中 cancel_event 被 set → break（line 760）。"""
        client, backend, sid, _ = opened_session
        session = backend._get_registry().get(sid)
        session.cancel_event.set()
        resp = client.post(f"/session/{sid}/delete_text_layers", json={"pages": [0, 1]})
        assert resp.status_code == 200
        lines = [line for line in resp.text.strip().split("\n") if line]
        # 立即 break → 只有 done 哨兵
        assert len(lines) == 1

    def test_delete_text_layers_residual_page_recorded(
        self, opened_session, monkeypatch
    ):
        """有残留的页应被记录到 residual_pages（line 778）。"""
        client, backend, sid, _ = opened_session
        # 先加文字层
        client.post(
            f"/session/{sid}/add_text_layer",
            json={
                "page": 0,
                "ocr_result": {
                    "preproc_angle": 0,
                    "text_blocks": [
                        {"text": "hi", "score": 0.9, "bbox": [50, 50, 200, 100]}
                    ],
                },
            },
        )
        # 让 delete_text_layers 返回 residual=True
        monkeypatch.setattr(
            backend.PdfService,
            "delete_text_layers",
            lambda doc, pdf_doc, page: (5, 1, True),
        )
        resp = client.post(f"/session/{sid}/delete_text_layers", json={"pages": [0]})
        assert resp.status_code == 200
        lines = [line for line in resp.text.strip().split("\n") if line]
        last = __import__("json").loads(lines[-1])
        assert last["page_payload"]["residual_pages"] == [0]

    def test_delete_text_layers_no_text_payload(self, app_client, tmp_path):
        """无文字页（扫描件）payload=(0,0,False)（line 769-770）。"""
        from vibeocr.runtime.documents import pdf_backend_process as backend

        backend._REGISTRY = None
        client, _ = app_client
        path = _create_scanned_pdf(tmp_path / "notext.pdf")
        resp = client.post("/session/open", json={"path": str(path)})
        sid = resp.json()["session_id"]
        resp = client.post(f"/session/{sid}/delete_text_layers", json={"pages": [0]})
        assert resp.status_code == 200
        lines = [line for line in resp.text.strip().split("\n") if line]
        first = __import__("json").loads(lines[0])
        assert first["page_payload"] == [0, 0, False]


class TestSettingsFromDictNoFromDict:
    def test_settings_from_dict_via_delattr(self, monkeypatch):
        """真正删除 from_dict 让 hasattr 返回 False（lines 867-869）。"""
        from vibeocr.runtime.documents.models import pdf_ocr_options
        from vibeocr.runtime.documents.pdf_backend_process import _settings_from_dict

        cls = pdf_ocr_options.PdfGlobalSettings
        original_from_dict = cls.from_dict
        try:
            delattr(cls, "from_dict")
            s = _settings_from_dict({"compress_on_save": True})
            assert s.compress_on_save is True
        finally:
            cls.from_dict = original_from_dict


class TestMainEntry:
    def test_find_free_port(self):
        """_find_free_port 返回有效端口（lines 866-869）。"""
        from vibeocr.runtime.documents.pdf_backend_process import _find_free_port

        port = _find_free_port()
        assert isinstance(port, int)
        assert 1024 <= port <= 65535 or port > 0

    def test_main_with_explicit_port(self, monkeypatch, capsys):
        """main() 用 --port 启动 uvicorn（lines 873-890）。"""
        import vibeocr.runtime.documents.pdf_backend_process as backend

        called = {}

        def _fake_run(app, host, port, log_level):
            called["host"] = host
            called["port"] = port
            called["log_level"] = log_level

        monkeypatch.setattr(backend.uvicorn, "run", _fake_run)
        monkeypatch.setattr(
            sys, "argv", ["prog", "--port", "9999", "--host", "0.0.0.0"]
        )
        backend.main()
        captured = capsys.readouterr()
        assert "VIBEOCR_PDF_BACKEND_PORT=9999" in captured.out
        assert called["port"] == 9999
        assert called["host"] == "0.0.0.0"

    def test_main_with_auto_port(self, monkeypatch, capsys):
        """main() --port 0 → 自动选端口（lines 887-889）。"""
        import vibeocr.runtime.documents.pdf_backend_process as backend

        called = {}

        def _fake_run(app, host, port, log_level):
            called["port"] = port

        monkeypatch.setattr(backend.uvicorn, "run", _fake_run)
        monkeypatch.setattr(backend, "_find_free_port", lambda: 12345)
        monkeypatch.setattr(sys, "argv", ["prog"])
        backend.main()
        captured = capsys.readouterr()
        assert "VIBEOCR_PDF_BACKEND_PORT=12345" in captured.out
        assert called["port"] == 12345


class TestRemainingBranches:
    def test_detect_text_layers_page_out_of_range(self, opened_session, monkeypatch):
        """detect_text_layers route 页越界但无异常 → 跳过 model 更新（branch 477->480）。"""
        client, backend, sid, _ = opened_session
        # 让 PdfService.detect_text_layers 对越界页返回空（不抛）
        monkeypatch.setattr(
            backend.PdfService, "detect_text_layers", lambda doc, page: []
        )
        resp = client.post(f"/session/{sid}/detect_text_layers", json={"page": 999})
        assert resp.status_code == 200
        # 仍返回空 layers
        assert resp.json()["text_layers"] == []

    def test_update_block_text_same_text_noop(self, opened_scanned_session):
        """新旧 text 相同 → changed=False，不推进 dirty，模型不变。"""
        client, backend, sid, _ = opened_scanned_session
        _add_layer(client, sid)
        session = backend._get_registry().get(sid)
        modified_before = session.pdf_document.is_modified
        resp = client.post(
            f"/session/{sid}/update_block_text",
            json={"page": 0, "block_index": 0, "new_text": "hello"},
        )
        assert resp.status_code == 200
        body = resp.json()
        assert body["extra"]["changed"] is False
        assert body["diff"]["modified_flag"] == modified_before
        assert session.pdf_document.is_modified == modified_before
        block = session.pdf_document.pages[0].ocr_text_blocks[0]
        assert block.text == "hello"
        assert block.is_manually_edited is False

    def test_page_inspect_sources_and_geometry(self, opened_scanned_session):
        """有 OCR 层页：OCR 块投影可用且 native_lines 为空（来源区分）。"""
        client, _, sid, _ = opened_scanned_session
        _add_layer(client, sid)
        resp = client.post(f"/session/{sid}/page_inspect", json={"page": 0})
        assert resp.status_code == 200, resp.text
        payload = resp.json()
        assert payload["page"] == 0
        assert payload["rotation"] == 0
        assert len(payload["rect"]) == 4
        assert len(payload["ocr_blocks"]) == 2
        first = payload["ocr_blocks"][0]
        assert first["index"] == 0
        assert first["text"] == "hello"
        assert first["score_unknown"] is False
        assert payload["ocr_blocks"][1]["score_unknown"] is True
        assert payload["native_lines"] == []
        bbox = first["bbox"]
        assert all(0 <= v <= 1000 for v in bbox)
        assert bbox[2] > bbox[0] and bbox[3] > bbox[1]

    def test_page_inspect_native_lines(self, opened_session):
        """无 OCR 层页：原生文字层只读投影可用。"""
        client, _, sid, _ = opened_session
        resp = client.post(f"/session/{sid}/page_inspect", json={"page": 0})
        assert resp.status_code == 200, resp.text
        payload = resp.json()
        assert payload["ocr_blocks"] == []
        assert payload["native_lines"]
        line = payload["native_lines"][0]
        assert "Page 1" in line["text_preview"]
        assert all(0 <= v <= 1000 for v in line["bbox"])

    def test_page_inspect_invalid_page_rejected(self, opened_scanned_session):
        client, _, sid, _ = opened_scanned_session
        for page in (-1, 999):
            resp = client.post(f"/session/{sid}/page_inspect", json={"page": page})
            assert resp.status_code == 400

    def test_update_block_text_long_text_saved_and_reopened(
        self, opened_scanned_session, tmp_path
    ):
        """长中英编辑：收缩写入成功，保存重开后末尾 token 完整、旧文字不重复。"""
        import pymupdf as _fitz

        client, backend, sid, _ = opened_scanned_session
        _add_layer(
            client,
            sid,
            blocks=[
                {"text": "hello", "score": 0.9, "bbox": [50, 50, 700, 120]},
                {"text": "world", "score": None, "bbox": [50, 150, 300, 220]},
            ],
        )
        end_token = "ENDTOKEN8877"
        long_text = (
            "长文本编辑路由校验，中English混排456，"
            + "句子semantic padding sentence. " * 2
            + end_token
        )
        resp = client.post(
            f"/session/{sid}/update_block_text",
            json={"page": 0, "block_index": 0, "new_text": long_text},
        )
        assert resp.status_code == 200, resp.text
        memory_text = backend._get_registry().get(sid).doc[0].get_text()
        assert "".join(long_text.split()) in "".join(memory_text.split())
        saved = tmp_path / "edited.pdf"
        resp = client.post(f"/session/{sid}/save", json={"path": str(saved)})
        assert resp.status_code == 200, resp.text
        with _fitz.open(str(saved)) as reopened:
            text = reopened[0].get_text()
        assert end_token in text
        assert "".join(long_text.split()) in "".join(text.split())
        assert "hello" not in text
        assert "world" in text

    def test_update_block_text_over_limit_rejected(self, opened_scanned_session):
        """超限文本：收缩策略也无法容纳 → 422，doc/模型保持原内容。"""
        client, backend, sid, _ = opened_scanned_session
        _add_layer(client, sid)
        session = backend._get_registry().get(sid)
        text_before = session.doc[0].get_text()
        resp = client.post(
            f"/session/{sid}/update_block_text",
            json={"page": 0, "block_index": 0, "new_text": "超" * 1200},
        )
        assert resp.status_code == 422
        assert session.doc[0].get_text() == text_before
        assert session.pdf_document.pages[0].ocr_text_blocks[0].text == "hello"


class TestEditedBlockRectangle:
    @pytest.mark.parametrize(
        ("bbox", "new_text", "accepted"),
        [
            (
                [100, 700, 900, 950],
                "第一行中文\nLINE2 English\nLINE3\nLINE4\nTAIL201",
                True,
            ),
            ([100, 950, 900, 980], "LINE1\nLINE2\nLINE3\nLINE4\nTAIL201", False),
            ([100, 990, 900, 993], "TAIL201", False),
        ],
        ids=["multiline-fits", "bottom-multiline-rejected", "minimum-font-too-thick"],
    )
    def test_edit_rectangle_saved_and_reopened(
        self, opened_scanned_session, tmp_path, bbox, new_text, accepted
    ):
        client, backend, sid, _ = opened_scanned_session
        _add_layer(
            client,
            sid,
            blocks=[
                {"text": "ORIGINAL201", "score": 0.9, "bbox": bbox},
                {"text": "KEEP201", "score": 0.9, "bbox": [100, 100, 700, 200]},
            ],
        )
        session = backend._get_registry().get(sid)
        model = session.pdf_document
        model.is_modified = False
        blocks_before = model.pages[0].ocr_text_blocks
        text_before = session.doc[0].get_text()
        response = client.post(
            f"/session/{sid}/update_block_text",
            json={"page": 0, "block_index": 0, "new_text": new_text},
        )
        assert response.status_code == (200 if accepted else 422), response.text
        if accepted:
            assert response.json()["extra"]["changed"] is True
            assert model.is_modified is True
            assert model.pages[0].ocr_text_blocks[0].text == new_text
            memory_text = session.doc[0].get_text()
            for line in new_text.splitlines():
                assert line in memory_text
            assert "ORIGINAL201" not in memory_text
            bounds = fitz.Rect(
                bbox[0] * 612 / 1000,
                bbox[1] * 792 / 1000,
                bbox[2] * 612 / 1000,
                bbox[3] * 792 / 1000,
            )
            for word in session.doc[0].get_text("words"):
                if word[4] != "KEEP201":
                    assert bounds.contains(fitz.Rect(word[:4]))
        else:
            assert model.is_modified is False
            assert model.pages[0].ocr_text_blocks is blocks_before
            assert model.pages[0].ocr_text_blocks[0].text == "ORIGINAL201"
            assert session.doc[0].get_text() == text_before
        saved = tmp_path / "rectangle.pdf"
        response = client.post(
            f"/session/{sid}/save",
            json={"path": str(saved), "rewrite_text_layers": False},
        )
        assert response.status_code == 200, response.text
        with fitz.open(saved) as reopened:
            saved_text = reopened[0].get_text()
        assert "KEEP201" in saved_text
        if accepted:
            for line in new_text.splitlines():
                assert line in saved_text
            assert "ORIGINAL201" not in saved_text
        else:
            assert saved_text == text_before
            assert "TAIL201" not in saved_text


def _after_first_native_operation(backend, monkeypatch, run_next):
    native_operation = backend._fitz_op
    waiting = True

    @contextmanager
    def handoff(session):
        nonlocal waiting
        with native_operation(session):
            yield
        # Another request can take the same session as soon as this lease ends.
        if waiting:
            waiting = False
            run_next()

    monkeypatch.setattr(backend, "_fitz_op", handoff)


def test_rotate_snapshot_survives_concurrent_page_deletion(opened_session, monkeypatch):
    client, backend, sid, _ = opened_session
    _after_first_native_operation(
        backend,
        monkeypatch,
        lambda: backend.delete_pages(sid, backend.DeletePagesRequest(pages=[0])),
    )

    response = client.post(f"/session/{sid}/rotate", json={"pages": [0], "angle": 90})
    response.raise_for_status()
    assert response.json()["diff"]["replaced_pages"][0]["rotation"] == 90
    model = client.post(f"/session/{sid}/model").json()
    assert len(model["pages"]) == 2 and model["pages"][0]["rotation"] == 0


def test_copy_save_snapshot_survives_concurrent_page_deletion(
    opened_session, tmp_path, monkeypatch
):
    client, backend, sid, _ = opened_session
    _after_first_native_operation(
        backend,
        monkeypatch,
        lambda: backend.delete_pages(sid, backend.DeletePagesRequest(pages=[0])),
    )
    copy_path = tmp_path / "copy.pdf"

    response = client.post(
        f"/session/{sid}/save",
        json={
            "path": str(copy_path),
            "copy_export": True,
            "rewrite_text_layers": False,
        },
    )
    response.raise_for_status()
    assert response.json()["diff"]["modified_flag"] is False
    assert response.json()["diff"]["structural_flag"] is False
    model = client.post(f"/session/{sid}/model").json()
    assert model["is_modified"] and model["has_structural_change"]
    with fitz.open(copy_path) as exported:
        assert exported.page_count == 3


def test_batch_checkpoints_committed_pages_before_concurrent_close(
    opened_session, monkeypatch
):
    client, backend, sid, source = opened_session
    _after_first_native_operation(
        backend, monkeypatch, lambda: backend.session_close(sid)
    )

    response = client.post(
        f"/session/{sid}/add_text_layer_batch",
        json={
            "pages": [
                {
                    "page": 0,
                    "ocr_result": {
                        "preproc_angle": 0,
                        "text_blocks": [
                            {
                                "text": "CHECKPOINT",
                                "score": 1,
                                "bbox": [50, 50, 200, 100],
                            }
                        ],
                    },
                }
            ],
            "overwrite": True,
            "save": True,
        },
    )
    response.raise_for_status()
    assert response.json()["extra"] == {"results": {"0": [1, 0]}, "saved": True}
    assert client.post(f"/session/{sid}/model").status_code == 404
    with fitz.open(source) as saved:
        assert "CHECKPOINT" in saved[0].get_text()
