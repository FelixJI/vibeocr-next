"""真实 SDK 分页、附件传输与产品投影，使用合成输入和受控识别结果。"""

import json
from io import BytesIO

import pytest
from mineru.parser.pagination import prepare_image_for_mineru, prepare_pdf_for_mineru
from PIL import Image, ImageDraw
from pypdf import PdfReader, PdfWriter, Transformation
from vibeocr.runtime.recognition.mineru_api import (
    MineruApiClient,
    MineruApiError,
    MineruDocument,
)
from vibeocr.runtime.recognition.mineru_result import project_document
from vibeocr.runtime_contracts import MineruConfig, MineruTier


@pytest.mark.parametrize("pdf", [False, True])
def test_long_input_preserves_physical_page_and_coordinates(
    tasks_server, pdf, image_middle, tiny_jpeg
):
    image = Image.new("RGB", (400, 5000), "white")
    draw = ImageDraw.Draw(image)
    for y in range(20, 5000, 100):
        draw.text((50, y), str(y), fill="black")
    source = BytesIO()
    if pdf:
        name = "selected.pdf"
        first = Image.new("RGB", (400, 500), "white")
        first.save(source, "PDF", save_all=True, append_images=[image], resolution=100)
        selected = BytesIO()
        image.save(selected, "PDF", resolution=100)
        prepared = prepare_pdf_for_mineru(
            selected.getvalue(), original_pdf=source.getvalue(), source_indices=[1]
        )
    else:
        name = "long.png"
        image.save(source, "PNG")
        prepared = prepare_image_for_mineru(source.getvalue())
    assert prepared.paginated and prepared.output_page_count > 1
    plan = json.loads(prepared.plan_json)
    tasks_server.sidecars = {
        "pagination/plan.json": prepared.plan_json.encode(),
        "pagination/source.pdf": prepared.pdf_bytes,
    }
    template = tasks_server.middle["pages"][0]
    tasks_server.middle["pages"] = [
        {**template, "page_idx": i} for i in range(prepared.output_page_count)
    ]
    visual = image_middle("images/figure.jpg")["pages"][0]["blocks"][2:]
    for index, item in enumerate(visual, 1):
        item.update(bbox=[0.1, 0.2 * index, 0.8, 0.2 * index + 0.1])
    tasks_server.middle["pages"][-1]["blocks"] = [*template["blocks"], *visual]
    tasks_server.sidecars["images/figure.jpg"] = tiny_jpeg
    client = MineruApiClient(tasks_server.base_url, timeout=60)
    config = MineruConfig(tier=MineruTier.BASIC, page_range="2" if pdf else "all")
    document = client.parse([(name, source.getvalue())], config)[name]
    assert isinstance(document, MineruDocument), document
    result = project_document(document)
    assert len([b for b in result.content_list if b["type"] == "table"]) == 1
    (figure,) = [b for b in result.content_list if b["type"] == "image"]
    assert result.images[figure["img_path"]] == tiny_jpeg
    assert {b["page_idx"] for b in result.content_list} == {1 if pdf else 0}
    blocks = [b for b in result.content_list if b["type"] == "text"]
    assert (
        len(blocks)
        == len({b["block_id"] for b in blocks})
        == prepared.output_page_count
    )

    assert {b.page_idx for b in result.text_blocks} == {1 if pdf else 0}
    if pdf:
        intervals = [m["source_y_range_pt"] for m in plan["page_mappings"]]
    else:
        intervals = list(zip(plan["cuts"], plan["cuts"][1:]))
    for block, (start, end) in zip(blocks, intervals, strict=True):
        expected = (start + (end - start) * 0.1) / intervals[-1][1]
        assert block["bbox"][1] == pytest.approx(expected * 1000)
    # 相同尺寸和选区的另一个原件不能复用当前任务的分页附件。
    draw.rectangle((10, 10, 100, 50), fill="black")
    changed = BytesIO()
    if pdf:
        first.save(changed, "PDF", save_all=True, append_images=[image], resolution=100)
    else:
        image.save(changed, "PNG")
    assert isinstance(
        client.parse([(name, changed.getvalue())], config)[name], MineruApiError
    )
    if not pdf:
        renamed = [("image.pdf", source.getvalue())]
        assert isinstance(client.parse(renamed, config)["image.pdf"], MineruDocument)
        selection = MineruConfig(tier=MineruTier.BASIC, page_range="2")
        assert isinstance(client.parse(renamed, selection)["image.pdf"], MineruApiError)
    if pdf:
        # 同一组分片不能回填到另一个物理页。
        other = MineruConfig(tier=MineruTier.BASIC, page_range="1")
        assert isinstance(
            client.parse([(name, source.getvalue())], other)[name], MineruApiError
        )


@pytest.mark.parametrize(
    ("name", "origin", "offset"),
    [("margin.pdf", 0, 50), ("margin.png", 23000.0004, 50.0008)],
)
def test_embedded_long_image_preserves_page_margins(tasks_server, name, origin, offset):
    image = Image.new("RGB", (400, 5000), "white")
    draw = ImageDraw.Draw(image)
    for y in range(20, 5000, 100):
        draw.text((50, y), str(y), fill="black")
    full = BytesIO()
    image.save(full, "PDF", resolution=72)
    writer = PdfWriter()
    page = writer.add_page(PdfReader(full).pages[0])
    page.add_transformation(
        Transformation().scale(0.16).translate(100, origin + offset)
    )
    page.mediabox.lower_left = (0, origin)
    page.mediabox.upper_right = (600, origin + 900)
    source = BytesIO()
    writer.write(source)
    prepared = prepare_pdf_for_mineru(source.getvalue())
    assert prepared.paginated and prepared.strategy == "extract_image"
    tasks_server.sidecars = {
        "pagination/plan.json": prepared.plan_json.encode(),
        "pagination/source.pdf": prepared.pdf_bytes,
    }
    template = tasks_server.middle["pages"][0]
    tasks_server.middle["pages"] = [
        {**template, "page_idx": i} for i in range(prepared.output_page_count)
    ]
    document = MineruApiClient(tasks_server.base_url, timeout=60).parse(
        [(name, source.getvalue())], MineruConfig(tier=MineruTier.BASIC)
    )[name]
    assert isinstance(document, MineruDocument), document
    block = project_document(document).content_list[0]
    start, end = json.loads(prepared.plan_json)["page_mappings"][0]["source_y_range_pt"]
    assert block["bbox"][0] == pytest.approx((100 + 0.1 * 64) / 600 * 1000)
    assert block["bbox"][1] == pytest.approx((start + 0.1 * (end - start)) / 900 * 1000)


def test_mixed_pdf_keeps_passthrough_coordinates_despite_user_unit_rounding(tmp_path):
    from pypdf.generic import FloatObject, NameObject
    from vibeocr.runtime.recognition.mineru_pagination import (
        PaginationError,
        page_slices,
    )

    image = Image.new("RGB", (400, 2400), "white")
    draw = ImageDraw.Draw(image)
    for y in range(20, 2400, 100):
        draw.text((50, y), str(y), fill="black")
    long_page = BytesIO()
    image.save(long_page, "PDF", resolution=72)
    writer = PdfWriter()
    first = writer.add_blank_page(width=800, height=841.89)
    first[NameObject("/UserUnit")] = FloatObject(50.8)
    writer.add_page(PdfReader(long_page).pages[0])
    path = tmp_path / "mixed.pdf"
    writer.write(path)
    prepared = prepare_pdf_for_mineru(path.read_bytes())
    assert prepared.paginated
    slices = page_slices(prepared.plan_json, "all", path)
    assert slices[0].page == 0 and {s.page for s in slices[1:]} == {1}
    box = [0.1, 0.1, 0.9, 0.9]
    assert slices[0].restore(box) == box

    plan = json.loads(prepared.plan_json)
    plan["page_mappings"][-1]["source_y_range_pt"][0] += 1
    with pytest.raises(PaginationError, match="Discontinuous"):
        page_slices(json.dumps(plan), "all", path)
