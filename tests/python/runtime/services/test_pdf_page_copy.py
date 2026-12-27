"""选页副本只读当前页面，既不改保存目标，也不放弃后续编辑。"""

from types import SimpleNamespace

import pymupdf as fitz
import pytest
from vibeocr.runtime.documents.pdf_service import PdfSaveError, PdfService


def _copy(doc, model, target, pages, **overrides):
    options = dict(
        copy_export=True,
        overwrite=False,
        rewrite_text_layers=False,
        copy_pages=pages,
    )
    options.update(overrides)
    return PdfService.save_with_rewrite(doc, model, str(target), **options)


@pytest.mark.parametrize("form", [False, True])
def test_selected_copy_keeps_edits_and_original_save_target(tmp_path, form):
    original, target = tmp_path / "source.pdf", tmp_path / "pages.pdf"
    with fitz.open() as seed:
        for number in range(1, 5):
            page = seed.new_page(width=320 + number, height=480)
            page.insert_text((48, 72), f"PAGE-{number}")
            if form:
                field = fitz.Widget()
                field.field_type = fitz.PDF_WIDGET_TYPE_TEXT
                field.field_name = f"field-{number}"
                field.field_value = f"ANSWER-{number}"
                field.rect = fitz.Rect(48, 150, 240, 178)
                page.add_widget(field)
        seed.save(original)
    doc, model = PdfService.open_doc(str(original))
    try:
        doc[2].insert_text((48, 110), "EDIT-BEFORE")
        PdfService.rotate_pages(doc, model, [2], 90)
        result = _copy(doc, model, target, [2, 0])
        assert result.new_doc is None and not result.rewritten_pages
        assert result.path == str(target)
        assert model.file_path == str(original)
        assert model.is_modified and not model.has_structural_change
        assert len(doc) == 4 and "EDIT-BEFORE" in doc[2].get_text()
        with fitz.open(target) as copied:
            assert [(p.rect.width, p.rect.height, p.rotation) for p in copied] == [
                (321, 480, 0),
                (480, 323, 90),
            ]
            assert copied[0].get_text().splitlines() == (
                ["PAGE-1", "ANSWER-1"] if form else ["PAGE-1"]
            )
            assert copied[1].get_text().splitlines() == (
                ["PAGE-3", "EDIT-BEFORE", "ANSWER-3"]
                if form
                else ["PAGE-3", "EDIT-BEFORE"]
            )
            assert not any(p.first_widget for p in copied)
        with fitz.open(original) as disk:
            assert len(disk) == 4 and disk[2].rotation == 0
            assert "EDIT-BEFORE" not in disk[2].get_text()
        if form:
            assert [w.field_value for p in doc for w in p.widgets()] == [
                "ANSWER-1",
                "ANSWER-2",
                "ANSWER-3",
                "ANSWER-4",
            ]

        # 未压缩的后续保存也必须包含导出前的编辑。
        doc[1].insert_text((48, 110), "EDIT-AFTER")
        saved = PdfService.save_with_rewrite(
            doc,
            model,
            pdf_settings=SimpleNamespace(compress_on_save=False),
            rewrite_text_layers=False,
        )
        if saved.new_doc is not None:
            saved.new_doc.close()
        with fitz.open(original) as edited:
            assert len(edited) == 4 and edited[2].rotation == 90
            assert "EDIT-BEFORE" in edited[2].get_text()
            assert "EDIT-AFTER" in edited[1].get_text()
    finally:
        if not doc.is_closed:
            doc.close()


def test_page_copy_does_not_detach_source_annotations_before_later_save(tmp_path):
    source, target = tmp_path / "notes.pdf", tmp_path / "selected.pdf"
    with fitz.open() as seed:
        for number in range(1, 4):
            page = seed.new_page()
            page.add_text_annot((30, 40), f"NOTE-{number}")
        seed.save(source)

    def check_note(page):
        note = page.first_annot
        assert note.info["content"] == "NOTE-1"
        assert page.parent.xref_get_key(note.xref, "P") == ("xref", f"{page.xref} 0 R")
        assert page.parent.xref_get_key(note.xref, "Popup")[0] == "xref"

    doc, model = PdfService.open_doc(str(source))
    try:
        check_note(doc[0])
        doc[0].insert_text((110, 170), "BEFORE")
        PdfService.rotate_pages(doc, model, [2], 90)
        _copy(doc, model, target, [0, 2])
        check_note(doc[0])
        with fitz.open(target) as copied:
            check_note(copied[0])
            assert [p.first_annot.info["content"] for p in copied] == [
                "NOTE-1",
                "NOTE-3",
            ]
        doc[1].insert_text((110, 170), "AFTER")
        saved = PdfService.save_with_rewrite(
            doc,
            model,
            pdf_settings=SimpleNamespace(compress_on_save=False),
            rewrite_text_layers=False,
        )
        if saved.new_doc is not None:
            saved.new_doc.close()
        with fitz.open(source) as disk:
            check_note(disk[0])
            assert "BEFORE" in disk[0].get_text()
            assert "AFTER" in disk[1].get_text()
    finally:
        if not doc.is_closed:
            doc.close()


def test_page_copy_rejects_target_with_pending_recovery(tmp_path):
    source, target = tmp_path / "source.pdf", tmp_path / "source_选页.pdf"
    with fitz.open() as seed:
        seed.new_page()
        seed.save(source)
    marker = tmp_path / "source_选页.pdf.vibeocr-incremental"
    marker.write_bytes(b"pending")
    doc, model = PdfService.open_doc(str(source))
    with doc:
        with pytest.raises(PdfSaveError) as error:
            _copy(doc, model, target, [0])
        assert not error.value.committed and error.value.new_doc is doc
        assert error.value.recovery_path == str(marker)
        assert not target.exists() and marker.read_bytes() == b"pending"
        assert not list(tmp_path.glob(".*.tmp"))


def test_cross_group_copy_keeps_only_selected_page_text(tmp_path):
    original, target = tmp_path / "manual.pdf", tmp_path / "chapter.pdf"
    with fitz.open() as seed:
        for number in range(1, 130):
            seed.new_page().insert_text((48, 72), f"PAGE-{number}")
        seed.save(original)
    doc, model = PdfService.open_doc(str(original))
    with doc:
        _copy(doc, model, target, [128, *range(59, 69), 0])
        assert not model.is_modified and len(doc) == 129
    with fitz.open(target) as copied:
        assert [p.get_text().strip() for p in copied] == [
            f"PAGE-{n}" for n in (1, *range(60, 70), 129)
        ]


def test_contiguous_pages_keep_link_destination_on_a_taller_page(tmp_path):
    original, target = tmp_path / "manual.pdf", tmp_path / "excerpt.pdf"
    with fitz.open() as seed:
        for height in (300, 1200, 450):
            seed.new_page(width=480, height=height)
        seed[0].insert_link(
            {
                "kind": fitz.LINK_GOTO,
                "from": fitz.Rect(20, 20, 200, 50),
                "page": 1,
                "to": fitz.Point(10, 100),
            }
        )
        seed.save(original)

    def check_jump(document):
        (link,) = document[0].get_links()
        assert link["page"] == 1
        assert link["from"] == fitz.Rect(20, 20, 200, 50)
        assert link["to"] == fitz.Point(10, 100)

    doc, model = PdfService.open_doc(str(original))
    with doc:
        check_jump(doc)
        _copy(doc, model, target, [0, 1])
        check_jump(doc)
    with fitz.open(target) as copied:
        assert len(copied) == 2
        check_jump(copied)


def test_page_copy_remaps_links_between_disjoint_ranges_without_mutating_source(
    tmp_path,
):
    original, target = tmp_path / "manual.pdf", tmp_path / "excerpt.pdf"
    with fitz.open() as seed:
        for n in range(4):
            seed.new_page().insert_text((48, 180), f"PAGE-{n + 1}")
        for start, end in [(0, 1), (0, 2), (2, 0), (2, 3), (3, 2)]:
            seed[start].insert_link(
                {
                    "kind": fitz.LINK_GOTO,
                    "from": fitz.Rect(20, 20 + 25 * end, 130, 32 + 25 * end),
                    "page": end,
                }
            )
        seed.save(original)

    def destinations(document):
        return [sorted(link["page"] for link in p.get_links()) for p in document]

    doc, model = PdfService.open_doc(str(original))
    with doc:
        _copy(doc, model, target, [0, 2, 3])
        assert destinations(doc) == [[1, 2], [], [0, 3], [2]]
        assert not model.is_modified
    with fitz.open(target) as copied:
        assert destinations(copied) == [[1], [0, 2], [1]]


def test_reordered_form_keeps_visible_values_in_page_order(tmp_path):
    source, target = tmp_path / "form.pdf", tmp_path / "pages.pdf"
    with fitz.open() as seed:
        for number in range(1, 4):
            page = seed.new_page()
            field = fitz.Widget()
            field.field_type = fitz.PDF_WIDGET_TYPE_TEXT
            field.field_name = f"field-{number}"
            field.field_value = f"VALUE-{number}"
            field.rect = fitz.Rect(48, 50, 240, 88)
            page.add_widget(field)
        seed.save(source)
    doc, model = PdfService.open_doc(str(source))
    with doc:
        PdfService.reorder_pages(doc, model, [2, 1, 0])
        _copy(doc, model, target, [0, 2])
        assert model.is_modified and model.has_structural_change
        assert [w.field_value for p in doc for w in p.widgets()] == [
            "VALUE-3",
            "VALUE-2",
            "VALUE-1",
        ]
    with fitz.open(target) as copied:
        assert [p.get_text().strip() for p in copied] == ["VALUE-3", "VALUE-1"]


def test_invalid_page_copy_cannot_fall_back_to_whole_document(tmp_path):
    source, target = tmp_path / "source.pdf", tmp_path / "target.pdf"
    with fitz.open() as seed:
        seed.new_page()
        seed.save(source)
    doc, model = PdfService.open_doc(str(source))
    with doc:
        for pages in ([], [-1], [1], [0, 0], [False]):
            with pytest.raises(ValueError):
                _copy(doc, model, target, pages)
        for flags in (
            {"overwrite": True},
            {"copy_export": False},
            {"rewrite_text_layers": True},
            {"rebind_target": True},
        ):
            with pytest.raises(ValueError):
                _copy(doc, model, target, [0], **flags)
        assert model.file_path == str(source) and not target.exists()


def test_page_copy_write_failure_keeps_live_original(tmp_path, monkeypatch):
    source, target = tmp_path / "source.pdf", tmp_path / "target.pdf"
    with fitz.open() as seed:
        seed.new_page()
        seed.save(source)
    doc, model = PdfService.open_doc(str(source))
    with doc:
        PdfService.rotate_pages(doc, model, [0], 90)

        def fail_write(*args, **kwargs):
            raise OSError("no space")

        monkeypatch.setattr(PdfService, "_save_full", fail_write)
        with pytest.raises(PdfSaveError) as error:
            _copy(doc, model, target, [0])
        assert not error.value.committed and error.value.new_doc is doc
        assert model.is_modified and doc[0].rotation == 90
        assert not target.exists() and not list(tmp_path.glob(".*.tmp"))
