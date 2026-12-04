import httpx
from docx import Document
from openpyxl import load_workbook
from vibeocr.runtime.documents.tables.contracts import TableCellV1, TableModelV1


async def test_export_route_rejects_unknown_canonical_table_schema(
    pdf_app, supervisor_token, tmp_path
):
    invalid_table = {
        "schema_version": 999,
        "table_id": "future",
        "row_count": 0,
        "column_count": 0,
        "coordinate_space": "unknown",
        "cells": [],
        "provenance": None,
    }
    async with httpx.AsyncClient(
        transport=httpx.ASGITransport(app=pdf_app),
        base_url="http://127.0.0.1",
        headers={"Authorization": f"Bearer {supervisor_token}"},
    ) as client:
        response = await client.post(
            "/v2/export",
            json={
                "raw_text": "",
                "markdown_text": "",
                "html_text": "",
                "raw_blocks": [{"type": "table", "table": invalid_table}],
                "output_path": str(tmp_path / "invalid.html"),
                "format": "html",
            },
        )

    assert response.status_code == 400
    assert response.json()["code"] == "VALIDATION_ERROR"
    assert not (tmp_path / "invalid.html").exists()


async def test_table_cell_edit_rebuilds_mixed_snapshot_and_export_files(
    pdf_app, supervisor_token, tmp_path
):
    model = TableModelV1(
        table_id="second",
        row_count=2,
        column_count=3,
        cells=(
            TableCellV1("merged", 0, 0, "旧值", rowspan=2, is_header=True),
            TableCellV1("edge", 1, 2, "右"),
        ),
    )
    old_html = "<table><tr><td>已过期</td></tr></table>"
    table = {
        "type": "table",
        "block_id": "second",
        "table": model.to_payload(),
        "table_body": old_html,
        "html": old_html,
        "source": {"source_html": old_html},
        "table_caption": ["表题"],
    }
    body = {
        "pipeline_type": "PP-StructureV3",
        "content_list": [
            {"type": "text", "text": "旧值"},
            table,
            {"type": "formula", "text": "x^2"},
            {"type": "header", "text": "页眉"},
        ],
        "text_blocks": [{"label": "table", "content_id": "second", "text": "旧值"}],
        "block_index": 1,
        "row": 0,
        "column": 0,
        "expected_old_text": "旧值",
        "new_text": "新<&\n校对",
    }
    async with httpx.AsyncClient(
        transport=httpx.ASGITransport(app=pdf_app),
        base_url="http://127.0.0.1",
        headers={"Authorization": f"Bearer {supervisor_token}"},
    ) as client:
        for stale in ({"row": 1}, {"expected_old_text": "别的值"}, {"block_index": 0}):
            refused = await client.post("/v2/ocr/table-cell", json=body | stale)
            assert refused.status_code == 400
        large = TableModelV1("large", 1000, 1000, ()).to_payload()
        over_budget = body | {
            "content_list": [*body["content_list"], {"type": "table", "table": large}]
        }
        refused = await client.post("/v2/ocr/table-cell", json=over_budget)
        assert refused.status_code == 400
        response = await client.post("/v2/ocr/table-cell", json=body)
        assert response.status_code == 200, response.text
        result = response.json()
        block = result["block"]
        assert block["table"]["cells"][0] == model.cells[0].to_payload() | {
            "text": body["new_text"]
        }
        assert result["text_block_index"] == 0
        assert block["table_body"] == block["html"]
        assert block["source"]["source_html"] == old_html
        assert "<tr><td></td><td" in block["html"]
        assert "新&lt;&amp;<br>校对" in block["html"]
        assert result["raw_text"] == "旧值\n表题\n新<&\n校对\n右\nx^2\n页眉"
        assert (
            "旧值" in result["markdown_text"] and "$$x^2$$" in result["markdown_text"]
        )
        for fmt in ("txt", "markdown", "html", "docx", "xlsx"):
            path = tmp_path / f"mixed.{fmt}"
            exported = await client.post(
                "/v2/export",
                json={
                    **{
                        key: result[key]
                        for key in ("raw_text", "markdown_text", "html_text")
                    },
                    "raw_blocks": [
                        body["content_list"][0],
                        block,
                        *body["content_list"][2:],
                    ],
                    "pipeline_type": body["pipeline_type"],
                    "output_path": str(path),
                    "format": fmt,
                },
            )
            assert exported.status_code == 200, exported.text
            if fmt == "xlsx":
                book = load_workbook(path)
                sheet = book["表格 1"]
                assert (
                    sheet["A1"].value == body["new_text"] and sheet["C2"].value == "右"
                )
                assert "A1:A2" in sheet.merged_cells
                assert any(row[0] == "页眉" for row in book["文本汇总"].values)
                book.close()
            elif fmt == "docx":
                document = Document(path)
                assert any(
                    paragraph.text == "页眉" for paragraph in document.paragraphs
                )
                word_table = document.tables[0]
                assert word_table.cell(0, 0).text == body["new_text"]
                assert word_table.cell(1, 2).text == "右"
            else:
                content = path.read_text(encoding="utf-8")
                assert "页眉" in content
                assert (
                    "已过期" not in content and "旧值" in content and "校对" in content
                )
