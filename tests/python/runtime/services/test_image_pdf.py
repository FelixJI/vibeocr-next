import struct
import zlib
from contextlib import nullcontext
from pathlib import Path

import pymupdf as fitz
import pytest
from PIL import Image, ImageDraw
from PIL.PngImagePlugin import putchunk
from PIL.TiffImagePlugin import TiffImageFile
from vibeocr.runtime.documents.image_pdf import build_image_pdf
from vibeocr.runtime.documents.wire_schemas import ImagePdfError


def test_book_keeps_queue_order_exif_alpha_and_long_screenshot(tmp_path: Path):
    photo = tmp_path / "照片.jpg"
    camera = Image.new("RGB", (80, 160), (20, 20, 220))
    ImageDraw.Draw(camera).rectangle((0, 0, 79, 79), fill=(220, 20, 20))
    exif = camera.getexif()
    exif[274] = 6
    exif[270] = "CAMERA-COMMENT-TEST"
    camera.save(photo, quality=95, exif=exif)

    overlay = tmp_path / "透明图.png"
    source = Image.new("RGBA", (180, 100), (255, 0, 0, 0))
    ImageDraw.Draw(source).rectangle((100, 0, 179, 99), fill=(12, 224, 16, 255))
    source.save(overlay)

    strip = tmp_path / "长图.png"
    source = Image.new("RGB", (140, 26000), "white")
    draw = ImageDraw.Draw(source)
    draw.rectangle((0, 0, 139, 150), fill="#cd2371")
    draw.rectangle((0, 25850, 139, 25999), fill="#126ac2")
    source.save(strip)

    data = build_image_pdf(
        [str(path) for path in (overlay, photo, strip, overlay)], native=nullcontext
    )
    with fitz.open(stream=data, filetype="pdf") as book:
        assert len(book) == 4
        assert [page.get_images()[0][2:4] for page in book] == [
            (180, 100),
            (160, 80),
            (140, 26000),
            (180, 100),
        ]
        for number in (0, 3):
            bitmap = book[number].get_pixmap()
            assert bitmap.pixel(12, 10) == (255, 255, 255)
            assert bitmap.pixel(bitmap.width - 12, 10) == (12, 224, 16)
        rotated = book[1].get_pixmap()
        assert rotated.width == 2 * rotated.height
        left, right = rotated.pixel(12, 10), rotated.pixel(rotated.width - 12, 10)
        assert left[2] > 200 and left[0] < 40
        assert right[0] > 200 and right[2] < 40
        image = book.extract_image(book[1].get_images()[0][0])
        assert b"CAMERA-COMMENT-TEST" not in image["image"]
        long_page = book[2].get_pixmap()
        assert long_page.height <= 14400
        assert long_page.pixel(12, 15) == (205, 35, 113)
        assert long_page.pixel(12, long_page.height - 15) == (18, 106, 194)
    with Image.open(photo) as original:
        assert original.size == (80, 160) and original.getexif()[274] == 6


@pytest.mark.parametrize("name", ["scan.png", "transparent.png", "scan.tiff"])
def test_scanned_page_preserves_16_bit_gray_levels_on_white(tmp_path, name):
    source = tmp_path / name
    big_endian = name.endswith(".tiff")
    row = b"".join(
        value.to_bytes(2, "big" if big_endian else "little") * 40
        for value in (65535, 8192, 32768, 8193)
    )
    scan = Image.frombytes("I;16B" if big_endian else "I;16", (160, 48), row * 48)
    if name == "transparent.png":
        # 8192 和 8193 缩到 8 位后同为 32，透明色只能匹配原始采样值。
        scan.save(source, transparency=8193)
    else:
        scan.save(source)
    data = build_image_pdf([str(source)], native=nullcontext)
    with fitz.open(stream=data, filetype="pdf") as book:
        bitmap = book[0].get_pixmap(dpi=96)
        assert (bitmap.width, bitmap.height) == (160, 48)
        assert bitmap.pixel(20, 24) == (255, 255, 255)
        assert bitmap.pixel(60, 24) == (32, 32, 32)
        assert bitmap.pixel(100, 24) == (128, 128, 128)
        last = 255 if name == "transparent.png" else 32
        assert bitmap.pixel(140, 24) == (last, last, last)


@pytest.mark.parametrize(("depth", "shade"), [(16, 32), (4, 34), (2, 170)])
def test_png_color_key_keeps_black_ink_and_opaque_neighbor(tmp_path, depth, shade):
    # 依次写入透明背景、黑字和非透明灰色。16 位 RGB 的 8192 和 8193
    # 缩为 8 位后都是 32，只有原值 8192 应当变成白色。
    path = tmp_path / "透明色.png"
    if depth == 16:
        color_type = 2
        key = struct.pack(">3H", 8192, 8192, 8192)
        row = b"".join(struct.pack(">3H", n, n, n) * 32 for n in (8192, 0, 8193))
    else:
        color_type = 0
        key = struct.pack(">H", 1)
        # 灰度 PNG 的 2/4 位采样按高位在前打包，每段 32 个像素。
        unit = 0x55 if depth == 2 else 0x11
        row = b"".join(bytes([n * unit]) * (4 * depth) for n in (1, 0, 2))
    with path.open("wb") as out:
        out.write(b"\x89PNG\r\n\x1a\n")
        putchunk(
            out, b"IHDR", struct.pack(">IIBBBBB", 96, 32, depth, color_type, 0, 0, 0)
        )
        putchunk(out, b"tRNS", key)
        putchunk(out, b"IDAT", zlib.compress((b"\0" + row) * 32))
        putchunk(out, b"IEND")
    data = build_image_pdf([str(path)], native=nullcontext)
    with fitz.open(stream=data, filetype="pdf") as book:
        bitmap = book[0].get_pixmap(dpi=96)
        assert [bitmap.pixel(x, 16) for x in (16, 48, 80)] == [
            (255, 255, 255),
            (0, 0, 0),
            (shade, shade, shade),
        ]


def test_equal_pixel_sequences_keep_distinct_row_widths(tmp_path: Path):
    wide = tmp_path / "wide.png"
    narrow = tmp_path / "narrow.png"
    stripes = Image.new("RGB", (120, 40), "white")
    ImageDraw.Draw(stripes).rectangle((0, 0, 39, 39), fill="red")
    stripes.save(wide)
    Image.frombytes("RGB", (40, 120), stripes.tobytes()).save(narrow)
    with fitz.open(
        stream=build_image_pdf([str(wide), str(narrow)], native=nullcontext),
        filetype="pdf",
    ) as book:
        # 第一页是左侧红色竖条，同一串像素按 40 像素断行后应为水平条纹。
        assert book[0].get_pixmap(dpi=96).pixel(60, 0) == (255, 255, 255)
        assert book[1].get_pixmap(dpi=96).pixel(20, 0) == (255, 0, 0)
        assert book[1].get_pixmap(dpi=96).pixel(20, 1) == (255, 255, 255)


def test_image_pdf_respects_whole_document_limits(tmp_path: Path, monkeypatch):
    source = tmp_path / "one.png"
    Image.new("RGB", (20, 20), "blue").save(source)
    paths = [str(source)]
    with pytest.raises(ImagePdfError, match="image_pdf_count"):
        build_image_pdf(paths * 513, native=nullcontext)
    monkeypatch.setattr("vibeocr.runtime.documents.image_pdf._MAX_TOTAL_PIXELS", 600)
    with pytest.raises(ImagePdfError, match="image_pdf_pixels") as pixels:
        build_image_pdf(paths * 2, native=nullcontext)
    assert pixels.value.position == 2
    other = tmp_path / "striped.png"
    Image.frombytes("RGB", (10, 10), bytes(range(100)) * 3).save(other)
    monkeypatch.setattr("vibeocr.runtime.documents.image_pdf.MAX_PDF_BYTES", 64)
    with pytest.raises(ImagePdfError, match="image_pdf_size") as cumulative:
        build_image_pdf([str(source), str(other)], native=nullcontext)
    assert cumulative.value.position == 2
    with pytest.raises(ImagePdfError, match="image_pdf_size") as final:
        build_image_pdf(paths, native=nullcontext)
    assert final.value.position is None


@pytest.mark.parametrize("descriptor_bytes", [1, 8])
def test_truncated_second_gif_frame_identifies_the_input(tmp_path, descriptor_bytes):
    first = tmp_path / "first.png"
    partial = tmp_path / "partial.gif"
    Image.new("RGB", (8, 8), "red").save(first)
    Image.new("RGB", (8, 8), "blue").save(partial)
    # 保留完整首帧，在第二帧描述符的尺寸或标志位前截断。
    frame = partial.read_bytes().removesuffix(b";")
    partial.write_bytes(frame + b"," + bytes(descriptor_bytes))
    with pytest.raises(ImagePdfError, match="image_pdf_decode") as error:
        build_image_pdf([str(first), str(partial)], native=nullcontext)
    assert error.value.position == 2
    assert str(tmp_path) not in str(error.value)


def test_image_after_first_queue_window_is_not_ignored(tmp_path: Path):
    regular = tmp_path / "start.png"
    last = tmp_path / "end.png"
    Image.new("RGB", (24, 20), "black").save(regular)
    Image.new("RGB", (36, 20), "green").save(last)
    data = build_image_pdf([str(regular)] * 70 + [str(last)], native=nullcontext)
    with fitz.open(stream=data, filetype="pdf") as book:
        assert len(book) == 71
        assert book[69].get_pixmap().pixel(2, 2) == (0, 0, 0)
        assert book[70].get_pixmap().pixel(2, 2) == (0, 128, 0)


@pytest.mark.parametrize(
    ("case", "reason"),
    [
        ("missing", "image_pdf_missing"),
        ("broken", "image_pdf_decode"),
        ("truncated_tiff", "image_pdf_decode"),
        ("animated", "image_pdf_frames"),
        ("large", "image_pdf_limit"),
    ],
)
def test_image_error_identifies_queue_position_without_leaking_paths(
    tmp_path, case, reason
):
    first = tmp_path / "first.png"
    other = tmp_path / "personal-note.png"
    Image.new("RGB", (10, 10), "green").save(first)
    if case == "broken":
        other.write_bytes(b"not an image")
    if case == "truncated_tiff":
        other = other.with_suffix(".tiff")
        Image.new("RGB", (8, 8), "red").save(
            other, save_all=True, append_images=[Image.new("RGB", (8, 8), "blue")]
        )
        # 第一页仍完整并指向第二页，但第二页的图像目录已丢失。
        with Image.open(other) as scan:
            assert isinstance(scan, TiffImageFile)
            second_ifd = scan.tag_v2.next
        with other.open("r+b") as stream:
            stream.truncate(second_ifd)
    if case == "animated":
        Image.new("RGBA", (8, 8), "red").save(
            other, save_all=True, append_images=[Image.new("RGBA", (8, 8), "blue")]
        )
    if case == "large":
        Image.new("RGB", (1, 32769), "white").save(other)
    with pytest.raises(ImagePdfError) as error:
        build_image_pdf([str(first), str(other), str(first)], native=nullcontext)
    assert error.value.position == 2 and error.value.reason_code == reason
    assert str(tmp_path) not in str(error.value)
    assert "personal-note" not in str(error.value)
    assert not list(tmp_path.glob("*.pdf"))
