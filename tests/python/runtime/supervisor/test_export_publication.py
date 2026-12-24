"""OCR 导出经真实 HTTP 路由写入合成目标。"""

import asyncio
import threading
from pathlib import Path

import httpx
import pytest
from vibeocr.runtime.documents import export_service
from vibeocr.runtime.documents.export_service import ExportService
from vibeocr.runtime_contracts import JobKind, JobPriority, JobState


@pytest.fixture
async def client(pdf_app, supervisor_token):
    async with httpx.AsyncClient(
        transport=httpx.ASGITransport(app=pdf_app),
        base_url="http://127.0.0.1",
        headers={"Authorization": f"Bearer {supervisor_token}"},
    ) as http:
        yield http


def payload(path, text, **options):
    return {"output_path": str(path), "format": "txt", "raw_text": text, **options}


@pytest.mark.parametrize("options", [{}, {"overwrite": False}])
async def test_existing_target_requires_overwrite(client, tmp_path, options):
    target = tmp_path / "result.txt"
    target.write_bytes(b"original")
    response = await client.post(
        "/v2/export", json=payload(target, "changed", **options)
    )
    assert target.read_bytes() == b"original"
    assert response.status_code == 400
    assert response.json()["detail"]["reason"] == "target_exists"


async def test_numeric_xlsx_keeps_the_original_and_only_converts_decimal_cells(
    client, tmp_path
):
    from contextlib import closing

    from openpyxl import load_workbook
    from vibeocr.runtime.documents.tables.html_adapter import table_model_from_html

    table = table_model_from_html(
        '<table><tr><th colspan="3">2026</th></tr>'
        "<tr><td>000075</td><td>-2</td><td>1,155.00</td></tr>"
        "<tr><td>621098765432109876</td><td>0</td><td>12.50</td></tr>"
        "</table>",
        table_id="receipt",
    ).to_payload()
    # 校对过的结构化单元格优先于旧 HTML。
    table["cells"][-1]["text"] = "-16.50"
    protected = [
        "=1+2",
        "+1",
        "-1+2",
        "@SUM(A1)",
        "#N/A",
        "04-05",
        "1E3",
        "1,234",
        "1,23.00",
        "1O0",
        "0.1234567890123456",
        "https://example.org",
        "多行\n12",
    ]
    from html import escape

    cells = "".join(f"<td>{escape(value)}</td>" for value in protected)
    blocks = [
        {"type": "text", "text": "仓库清单"},
        {
            "type": "table",
            "block_id": "receipt",
            "table": table,
            "table_body": "<table><tr><td>12.50</td></tr></table>",
        },
        {"type": "table", "table_body": f"<table><tr>{cells}</tr></table>"},
    ]
    for fmt in ("xlsx", "xlsx_numeric"):
        target = tmp_path / f"{fmt}.xlsx"
        response = await client.post(
            "/v2/export", json=payload(target, "", format=fmt, raw_blocks=blocks)
        )
        assert response.status_code == 200, response.text
        with closing(load_workbook(target)) as book:
            assert book["文本汇总"]["A1"].value == "仓库清单"
            sheet = book["表格 1"]
            assert sheet["B2"].value == "-2"
            assert sheet["C2"].value == "1,155.00"
            assert sheet["C3"].value == "-16.50"
            if fmt == "xlsx":
                assert book.sheetnames == ["文本汇总", "表格 1", "表格 2"]
                continue
            values = book["数值 1"]
            assert book.active is values
            assert values["A1"].value == "2026" and "A1:C1" in values.merged_cells
            assert values["A2"].value == "000075"
            assert values["A3"].value == "621098765432109876"
            assert [values[pos].value for pos in ("B2", "B3", "C2", "C3")] == [
                -2,
                0,
                1155,
                -16.5,
            ]
            assert values["C2"].number_format == "#,##0.00"
            assert values["C3"].number_format == "0.00"
            for name in ("表格 2", "数值 2"):
                row = book[name][1]
                assert [c.value for c in row] == protected
                assert all(c.data_type == "s" and c.hyperlink is None for c in row)


async def test_numeric_xlsx_no_table_or_overlong_value_keeps_target(client, tmp_path):
    target = tmp_path / "receipt.xlsx"
    target.write_bytes(b"previous")
    for blocks in (
        [],
        [{"type": "table", "table_body": "<table><tr></tr></table>"}],
        [{"type": "table", "table_body": "<tr><td>" + "字" * 32768 + "</td></tr>"}],
    ):
        response = await client.post(
            "/v2/export",
            json=payload(
                target,
                "无表格",
                html_text="<table><tr><td>旧的 HTML</td></tr></table>",
                format="xlsx_numeric",
                raw_blocks=blocks,
                overwrite=True,
            ),
        )
        assert response.status_code == 400
        assert target.read_bytes() == b"previous"


async def test_numeric_xlsx_skips_empty_rows_before_the_first_real_table(
    client, tmp_path
):
    from contextlib import closing

    from openpyxl import load_workbook

    target = tmp_path / "first.xlsx"
    response = await client.post(
        "/v2/export",
        json=payload(
            target,
            "",
            format="xlsx_numeric",
            raw_blocks=[
                {"type": "table", "table_body": "<table><tr></tr></table>"},
                {"type": "table", "table_body": "<tr><td>42.50</td></tr>"},
            ],
        ),
    )
    assert response.status_code == 200
    with closing(load_workbook(target)) as book:
        assert book.sheetnames == ["表格 1", "数值 1"]
        assert book["表格 1"]["A1"].value == "42.50"
        assert book.active["A1"].value == 42.5


async def test_xlsx_overlong_cell_preserves_existing_workbook(client, tmp_path):
    from contextlib import closing

    from openpyxl import load_workbook

    target = tmp_path / "result.xlsx"
    text = "字" * 32_767
    response = await client.post(
        "/v2/export", json=payload(target, text, format="xlsx")
    )
    assert response.status_code == 200
    with closing(load_workbook(target, read_only=True)) as workbook:
        assert workbook.active["A1"].value == text
    original = target.read_bytes()

    response = await client.post(
        "/v2/export",
        json=payload(target, text + "尾", format="xlsx", overwrite=True),
    )

    assert response.status_code == 400
    assert response.json()["detail"]["reason"] == "xlsx_cell_text_too_long"
    assert target.read_bytes() == original
    assert not list(tmp_path.glob(".vibeocr-export-*"))


async def test_late_target_creation_wins(client, tmp_path, monkeypatch):
    target = tmp_path / "result.txt"
    export_txt = ExportService._export_txt

    def concurrent_create(result, stage):
        written = export_txt(result, stage)
        target.write_bytes(b"another writer")
        return written

    monkeypatch.setattr(ExportService, "_export_txt", concurrent_create)
    response = await client.post("/v2/export", json=payload(target, "new"))
    assert target.read_bytes() == b"another writer"
    assert response.status_code == 400
    assert response.json()["detail"]["reason"] == "target_exists"


async def test_partial_serialization_never_replaces_old_target(
    client, tmp_path, monkeypatch
):
    target = tmp_path / "result.txt"
    target.write_bytes(b"original")

    def partial(_result, stage):
        stage.write_bytes(b"partial")
        raise OSError("synthetic disk full")

    monkeypatch.setattr(ExportService, "_export_txt", partial)
    response = await client.post(
        "/v2/export", json=payload(target, "new", overwrite=True)
    )
    assert response.status_code == 500
    assert target.read_bytes() == b"original"
    assert not list(tmp_path.glob(".vibeocr-export-*"))


async def test_simultaneous_no_clobber_has_one_owner(client, tmp_path, monkeypatch):
    target = tmp_path / "result.txt"
    writing = threading.Barrier(2, timeout=8)
    export_txt = ExportService._export_txt

    def rendezvous(result, stage):
        written = export_txt(result, stage)
        writing.wait()
        return written

    monkeypatch.setattr(ExportService, "_export_txt", rendezvous)
    first, second = await asyncio.gather(
        *(
            client.post("/v2/export", json=payload(target, text))
            for text in ("first", "second")
        )
    )
    assert sorted((first.status_code, second.status_code)) == [200, 400]
    assert target.read_text() == ("first" if first.status_code == 200 else "second")


def image_request(path, names):
    return {
        "output_path": str(path),
        "format": "markdown",
        "overwrite": True,
        "markdown_text": "\n".join(f"![figure]({name})" for name in names),
        "raw_blocks": [
            {
                "type": "image",
                "image": {
                    "job_id": "job",
                    "item_id": "item",
                    "asset_id": f"a{i}",
                    "name": name,
                },
            }
            for i, name in enumerate(names)
        ],
    }


@pytest.mark.parametrize(
    "failure", ["existing", "image", "commit", "invalid", "duplicate", None]
)
async def test_markdown_preserves_prior_assets(
    client, pdf_module, tmp_path, monkeypatch, failure
):
    folder = tmp_path / "outputs"
    folder.mkdir()
    target = folder / "report.md"
    old_asset = folder / "report_images" / "figure.png"
    old_asset.parent.mkdir()
    old_asset.write_bytes(b"old image")
    original = b"![old](report_images/figure.png)"
    target.write_bytes(original)
    data = image_request(target, ["figure.png", "items/detail.png"])
    data["overwrite"] = failure != "existing"
    pdf_module.resolve_result_asset = lambda job, item, asset: (
        asset.encode(),
        "image/png",
    )
    if failure == "image":
        open_path = Path.open

        def deny(path, *args, **kwargs):
            if path.name == "detail.png":
                raise PermissionError(13, "synthetic denial")
            return open_path(path, *args, **kwargs)

        monkeypatch.setattr(Path, "open", deny)
    if failure == "commit":

        def fail_replace(*_args):
            raise OSError(28, "synthetic commit failure")

        monkeypatch.setattr(export_service.os, "replace", fail_replace)
    if failure == "invalid":
        data["raw_blocks"][1]["image"]["name"] = "items/NUL.png"
    if failure == "duplicate":
        data["raw_blocks"][1]["image"]["name"] = "figure.png"
    response = await client.post("/v2/export", json=data)
    assert old_asset.read_bytes() == b"old image"
    if failure:
        assert response.status_code == (400 if failure == "existing" else 500)
        assert target.read_bytes() == original
        assert set(folder.iterdir()) == {target, old_asset.parent}
        if failure == "image":
            assert response.json()["detail"]["errno"] == 13
    else:
        assert response.status_code == 200
        assert response.json()["bytes_written"] == target.stat().st_size
        assert not response.json()["incomplete"]
        links = target.read_text(encoding="utf-8").splitlines()
        assert [
            (folder / link.removeprefix("![figure](").removesuffix(")")).read_bytes()
            for link in links
        ] == [b"a0", b"a1"]


async def test_markdown_rewrites_only_rendered_image_destinations(
    client, pdf_module, tmp_path
):
    target = tmp_path / "markup.md"
    data = image_request(target, ["figure.png"])
    template = (
        "![figure](<@figure.png>)\n"
        "![title](  @figure.png 'the title')\n"
        '![nested [label]](<@figure.png> "the title")\n'
        '![ref][diagram]\n\n[diagram]: <@figure.png> "reference title"\n\n'
        "普通链接 [figure](figure.png) 和字面量 ](figure.png)\n"
        "转义 \\![figure](figure.png) 与 `![code](figure.png)`\n\n"
        "    ![indented](figure.png)\n\n"
        "```markdown\n![example](figure.png)\n```\n"
    )
    data["markdown_text"] = template.replace("@", "")
    pdf_module.resolve_result_asset = lambda *_: (b"synthetic", "image/png")
    response = await client.post("/v2/export", json=data)
    assert response.status_code == 200 and not response.json()["incomplete"]
    (asset,) = tmp_path.glob("vibeocr-images-*/figure.png")
    assert asset.read_bytes() == b"synthetic"
    assert target.read_text(encoding="utf-8") == template.replace(
        "@", asset.parent.name + "/"
    )


async def test_missing_source_image_commits_incomplete(client, pdf_module, tmp_path):
    data = image_request(tmp_path / "missing.md", ["missing.png"])
    data["raw_blocks"][0]["img_path"] = "missing.png"
    pdf_module.resolve_result_asset = lambda *_: None
    response = await client.post("/v2/export", json=data)
    assert response.status_code == 200
    assert response.json()["incomplete"] and response.json()["images_missing"] == 1
    assert (tmp_path / "missing.md").read_text() == "![figure](missing.png)"


@pytest.mark.parametrize("fmt", ["markdown", "docx"])
async def test_path_only_figure_marks_export_incomplete(client, tmp_path, fmt):
    target = tmp_path / ("result.md" if fmt == "markdown" else "result.docx")
    response = await client.post(
        "/v2/export",
        json=payload(
            target,
            "Caption",
            format=fmt,
            markdown_text="![Caption](images/figure.png)",
            raw_blocks=[
                {
                    "type": "image",
                    "img_path": "images/figure.png",
                    "image_caption": ["Caption"],
                },
                {"type": "equation", "text": "x=1", "img_path": "preview.png"},
            ],
        ),
    )

    assert response.status_code == 200
    assert response.json()["incomplete"] is True
    assert response.json()["images_missing"] == 1
    if fmt == "docx":
        from docx import Document

        document = Document(target)
        assert not document.inline_shapes
        assert "[图片: Caption]" in [p.text for p in document.paragraphs]
    else:
        assert target.read_text(encoding="utf-8") == "![Caption](images/figure.png)"


async def test_path_only_figure_can_share_a_resolved_asset(
    client, pdf_module, tmp_path
):
    target = tmp_path / "shared.md"
    data = image_request(target, ["figure.png"])
    data["raw_blocks"].insert(0, {"type": "image", "img_path": "figure.png"})
    pdf_module.resolve_result_asset = lambda *_: (b"shared image", "image/png")

    response = await client.post("/v2/export", json=data)

    assert response.status_code == 200
    assert response.json()["images_missing"] == 0
    assert response.json()["incomplete"] is False
    assert (
        next(tmp_path.glob("vibeocr-images-*/figure.png")).read_bytes()
        == b"shared image"
    )


async def test_html_plain_text_fallback_remains_literal(client, tmp_path):
    from xml.etree import ElementTree

    literal = " 甲<text> &amp;\n\n=乙 "
    target = tmp_path / "report.html"
    response = await client.post(
        "/v2/export", json=payload(target, literal, format="html")
    )
    assert response.status_code == 200
    body = (
        target.read_text(encoding="utf-8").split("<body>", 1)[1].split("</body>", 1)[0]
    )
    assert ElementTree.fromstring(body.strip()).text == literal


async def test_invalid_office_preparation_preserves_file(
    client, tmp_path, monkeypatch, caplog
):
    target = tmp_path / "document.docx"
    target.write_bytes(b"previous")

    def invalid_docx(result, path):
        path.write_text(result.raw_text)
        return True

    monkeypatch.setattr(ExportService, "_export_docx", invalid_docx)
    secret_text = "private synthetic OCR"
    response = await client.post(
        "/v2/export", json=payload(target, secret_text, format="docx", overwrite=True)
    )
    assert response.status_code == 500
    assert response.json()["detail"]["error_type"] == "BadZipFile"
    assert secret_text not in caplog.text and secret_text not in response.text
    assert target.read_bytes() == b"previous"


@pytest.mark.parametrize(
    ("fmt", "member"),
    [("docx", "word/document.xml"), ("xlsx", "xl/worksheets/sheet1.xml")],
)
async def test_corrupt_office_xml_never_replaces_readable_document(
    client, tmp_path, monkeypatch, fmt, member
):
    from zipfile import ZipFile

    target = tmp_path / f"result.{fmt}"
    first = await client.post(
        "/v2/export", json=payload(target, "original", format=fmt)
    )
    assert first.status_code == 200
    original = target.read_bytes()

    def malformed_xml(_result, stage):
        with ZipFile(target) as source, ZipFile(stage, "w") as dest:
            for name in source.namelist():
                data = source.read(name)
                if name == member:
                    data = data.removesuffix(b">")
                dest.writestr(name, data)
        return True

    monkeypatch.setattr(ExportService, f"_export_{fmt}", malformed_xml)
    response = await client.post(
        "/v2/export", json=payload(target, "new", format=fmt, overwrite=True)
    )
    assert response.status_code == 500 and target.read_bytes() == original
    assert not list(tmp_path.glob(".vibeocr-export-*"))


@pytest.mark.parametrize("broken_kind", ["unknown", "png_pixels"])
async def test_docx_damaged_image_adds_to_missing_count(
    client, pdf_module, tmp_path, broken_kind
):
    import io
    import zlib

    from docx import Document
    from PIL import Image

    broken = b"not an image"
    if broken_kind == "png_pixels":
        stream = io.BytesIO()
        Image.new("RGB", (2, 2)).save(stream, format="PNG")
        # 保留头部、尺寸和合法的块 CRC，仅破坏 IDAT 的压缩像素流。
        png = bytearray(stream.getvalue())
        chunk = png.index(b"IDAT")
        end = chunk + 4 + int.from_bytes(png[chunk - 4 : chunk], "big")
        png[chunk + 4 : chunk + 6] = b"\x00\x00"
        png[end : end + 4] = zlib.crc32(png[chunk:end]).to_bytes(4, "big")
        broken = bytes(png)

    target = tmp_path / "report.docx"
    data = image_request(target, ["broken.png", "unavailable.png"])
    data["format"] = "docx"
    data["raw_blocks"][0]["image_caption"] = ["retained caption"]
    pdf_module.resolve_result_asset = lambda job, item, asset: (
        (broken, "image/png") if asset == "a0" else None
    )
    response = await client.post("/v2/export", json=data)
    assert response.status_code == 200
    assert response.json()["images_missing"] == 2 and response.json()["incomplete"]
    saved = Document(target)
    assert not saved.inline_shapes
    assert "[图片: retained caption]" in [p.text for p in saved.paragraphs]


async def test_docx_picture_io_error_aborts_publication(
    client, pdf_module, tmp_path, monkeypatch
):
    import io

    from docx.document import Document
    from PIL import Image

    target = tmp_path / "report.docx"
    initial = await client.post(
        "/v2/export", json=payload(target, "original", format="docx")
    )
    assert initial.status_code == 200
    original = target.read_bytes()
    image = io.BytesIO()
    Image.new("RGB", (2, 2)).save(image, format="PNG")
    pdf_module.resolve_result_asset = lambda *_: (image.getvalue(), "image/png")

    def fail_add(*_args, **_kwargs):
        raise OSError(28, "synthetic I/O failure")

    monkeypatch.setattr(Document, "add_picture", fail_add)
    data = image_request(target, ["figure.png"])
    data["format"] = "docx"
    response = await client.post("/v2/export", json=data)
    assert response.status_code == 500
    assert response.json()["detail"]["errno"] == 28
    assert target.read_bytes() == original


async def test_existing_target_precedes_conflicting_image_references(
    client, pdf_module, tmp_path
):
    target = tmp_path / "report.md"
    target.write_bytes(b"original")
    data = image_request(target, ["figure.png", "figure.png"])
    data["overwrite"] = False
    resolved = []

    def resolve(job, item, asset):
        resolved.append(asset)
        return asset.encode(), "image/png"

    pdf_module.resolve_result_asset = resolve
    response = await client.post("/v2/export", json=data)
    assert response.status_code == 400
    assert response.json()["detail"]["reason_code"] == "target_exists"
    assert not resolved and target.read_bytes() == b"original"


async def test_delivery_failure_keeps_published_markdown_and_images(
    pdf_app, pdf_module, supervisor_token, tmp_path
):
    async def disconnect_after_commit(scope, receive, send):
        async def drop(message):
            if message["type"] == "http.response.start":
                raise ConnectionError("lost receipt")
            await send(message)

        await pdf_app(scope, receive, drop)

    target = tmp_path / "receipt.md"
    pdf_module.resolve_result_asset = lambda *_: (b"image", "image/png")
    async with httpx.AsyncClient(
        transport=httpx.ASGITransport(app=disconnect_after_commit),
        base_url="http://127.0.0.1",
        headers={"Authorization": f"Bearer {supervisor_token}"},
    ) as http:
        with pytest.raises(ConnectionError, match="lost receipt"):
            await http.post("/v2/export", json=image_request(target, ["figure.png"]))
    link = target.read_text().removeprefix("![figure](").removesuffix(")")
    assert (tmp_path / link).read_bytes() == b"image"


async def test_cancelled_wait_keeps_worker_slot_until_exit(
    client, pdf_module, tmp_path, monkeypatch
):
    job = pdf_module.registry.create(
        kind=JobKind.RECOGNITION,
        priority=JobPriority.INTERACTIVE,
        items=[],
        progress_total=0,
    )
    job.transition(JobState.QUEUED)
    job.transition(JobState.RUNNING)
    loop = asyncio.get_running_loop()
    entered = {name: asyncio.Event() for name in ("a", "b", "c")}
    release = {name: threading.Event() for name in entered}
    export_txt = ExportService._export_txt

    def block(result, stage):
        name = result.raw_text
        loop.call_soon_threadsafe(entered[name].set)
        if not release[name].wait(10):
            raise RuntimeError("worker was never released")
        return export_txt(result, stage)

    monkeypatch.setattr(ExportService, "_export_txt", block)

    def post(name):
        return asyncio.create_task(
            client.post("/v2/export", json=payload(tmp_path / name, name))
        )

    first, second = post("a"), post("b")
    pending = [first, second]
    try:
        async with asyncio.timeout(8):
            await asyncio.gather(entered["a"].wait(), entered["b"].wait())
            first.cancel()
            with pytest.raises(asyncio.CancelledError):
                await first
            third = post("c")
            pending.append(third)
            health = await client.get("/v2/health")
            assert health.status_code == 200
            observe = await client.get(f"/v2/jobs/{job.job_id}/observe")
            assert observe.status_code == 200
            cancel = await client.post(
                "/v2/jobs/command",
                json={
                    "command_id": "cancel-observed-job",
                    "kind": "cancel",
                    "job_id": job.job_id,
                },
            )
            assert cancel.status_code == 200 and job.state is JobState.CANCEL_REQUESTED
            with pytest.raises(TimeoutError):
                await asyncio.wait_for(entered["c"].wait(), 0.1)
            release["a"].set()
            await entered["c"].wait()
            assert not (tmp_path / "a").exists()
            release["b"].set()
            release["c"].set()
            assert all(
                r.status_code == 200 for r in await asyncio.gather(second, third)
            )
    finally:
        for event in release.values():
            event.set()
        await asyncio.gather(*pending, return_exceptions=True)
