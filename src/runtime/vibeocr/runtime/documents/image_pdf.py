"""在独立 PDF 进程中按图像队列顺序生成一份新文档，不负责选择或写入用户目录。"""

from __future__ import annotations

import io
import os
import struct
import zlib
from collections.abc import Callable
from contextlib import AbstractContextManager

import pymupdf as fitz
from PIL import Image, ImageOps
from vibeocr.runtime.documents.wire_schemas import ImagePdfError

# 单张限制与 WorkbenchImageConversionCodec 一致，整份文档另限总像素和返回体积。
MAX_IMAGES = 512
MAX_PDF_BYTES = 128 * 1024 * 1024
_MAX_IMAGE_BYTES = 64 * 1024 * 1024
_MAX_IMAGE_SIDE = 32768
_MAX_IMAGE_PIXELS = 64_000_000
_MAX_TOTAL_PIXELS = 128_000_000
_FORMATS = ("PNG", "JPEG", "BMP", "WEBP", "GIF", "TIFF", "JPEG2000")


def _on_white(image: Image.Image) -> Image.Image:
    if image.mode in ("I;16", "I;16L", "I;16B", "I;16N"):
        # 直接转 RGB 会把大于 255 的灰度截为白色。先按 16 位原值匹配
        # 透明色，再将 0–65535 线性映射到 0–255，保留扫描件的明暗。
        levels = [(value + 128) // 257 for value in range(65536)]
        transparent = image.info.get("transparency")
        if isinstance(transparent, int) and 0 <= transparent < len(levels):
            levels[transparent] = 255
        gray = image.convert("I").point(levels, "L")
        gray.info.pop("transparency", None)
        return gray.convert("RGB")
    if not image.has_transparency_data:
        return image if image.mode == "RGB" else image.convert("RGB")
    rgba = image if image.mode == "RGBA" else image.convert("RGBA")
    result = Image.new("RGB", image.size, "white")
    result.paste(rgba, mask=rgba.getchannel("A"))
    return result


def _apply_png_color_key(
    image: Image.Image,
    data: bytes,
    native: Callable[[], AbstractContextManager[None]],
) -> None:
    # Pillow 会展开 2/4 位灰度、截取 16 位 RGB 的高字节，却保留原始
    # tRNS。只取原始精度下匹配出的二值遮罩，转正前填白以对齐源像素。
    image.load()
    with native():
        try:
            alpha = fitz.Pixmap(None, fitz.Pixmap(data)).samples
        except (fitz.mupdf.FzErrorBase, RuntimeError) as error:
            raise ImagePdfError("image_pdf_decode") from error
    mask = Image.frombytes("L", image.size, alpha)
    image.paste("white", mask=ImageOps.invert(mask))
    image.info.pop("transparency", None)


def _encode_image(
    path: str,
    remaining: int,
    budget: int,
    native: Callable[[], AbstractContextManager[None]],
) -> tuple[int, int, str, bytes]:
    with open(path, "rb") as stream:
        if os.fstat(stream.fileno()).st_size > _MAX_IMAGE_BYTES:
            raise ImagePdfError("image_pdf_limit")
        # PNG 的 IHDR 在偏移 24、25 记录位深和颜色类型。只有会改变
        # 透明色采样精度的组合需要让画面和遮罩共用一份有界的输入。
        header = stream.read(26)
        stream.seek(0)
        png = None
        if header.startswith(b"\x89PNG\r\n\x1a\n") and tuple(header[24:26]) in (
            (2, 0),
            (4, 0),
            (16, 2),
        ):
            png = stream.read(_MAX_IMAGE_BYTES + 1)
            if len(png) > _MAX_IMAGE_BYTES:
                raise ImagePdfError("image_pdf_limit")
        with Image.open(
            io.BytesIO(png) if png is not None else stream, formats=_FORMATS
        ) as source:
            pixels = source.width * source.height
            if max(source.size) > _MAX_IMAGE_SIDE or pixels > _MAX_IMAGE_PIXELS:
                raise ImagePdfError("image_pdf_limit")
            if pixels > remaining:
                raise ImagePdfError("image_pdf_pixels")
            # GIF 或 TIFF 首帧可能完整，统计帧数时才会发现后续帧描述符或图像目录损坏。
            try:
                frames = getattr(source, "n_frames", 1)
            except (struct.error, IndexError, TypeError) as error:
                raise ImagePdfError("image_pdf_decode") from error
            if frames != 1:
                raise ImagePdfError("image_pdf_frames")
            if png is not None and "transparency" in source.info:
                _apply_png_color_key(source, png, native)
            ImageOps.exif_transpose(source, in_place=True)
            image = _on_white(source)
            # 只携带校正后的 RGB 画面。合成和压缩不占 PDF 原生锁。
            image.info.clear()
            with io.BytesIO() as data:
                if source.format == "JPEG":
                    image.save(data, "JPEG", quality=95, subsampling=0)
                    codec = "/DCTDecode"
                else:
                    # 逐条带压缩，避免大截图为 tobytes 再分配一整张 RGB 缓冲。
                    codec = "/FlateDecode"
                    encoder = zlib.compressobj(level=3)
                    rows = max(1, (4 * 1024 * 1024) // (3 * image.width))
                    for y in range(0, image.height, rows):
                        with image.crop(
                            (0, y, image.width, min(y + rows, image.height))
                        ) as band:
                            data.write(encoder.compress(band.tobytes()))
                        if data.tell() > budget:
                            raise ImagePdfError("image_pdf_size")
                    data.write(encoder.flush())
                if data.tell() > budget:
                    raise ImagePdfError("image_pdf_size")
                return image.width, image.height, codec, data.getvalue()


def build_image_pdf(
    paths: list[str], *, native: Callable[[], AbstractContextManager[None]]
) -> bytes:
    """整组成功才返回 PDF，任一输入失败则释放文档，不产生部分文件。"""
    if not 1 <= len(paths) <= MAX_IMAGES:
        raise ImagePdfError("image_pdf_count")
    remaining = _MAX_TOTAL_PIXELS
    budget = MAX_PDF_BYTES
    with native():
        doc = fitz.open()
    try:
        for position, path in enumerate(paths, start=1):
            try:
                # 文件读写和 Pillow 编解码保持在原生锁外，让出入场机会给预览等操作。
                width, height, codec, data = _encode_image(
                    path, remaining, budget, native
                )
                budget -= len(data)
                remaining -= width * height
                # 96 DPI。长截图仅缩小页面物理尺寸，嵌入图保留所有像素。
                scale = min(72 / 96, 14400 / max(width, height))
                with native():
                    page = doc.new_page(
                        width=max(1, width * scale),
                        height=max(1, height * scale),
                    )
                    # 直接复用锁外压缩的图像流，写入各自的尺寸，不按裸像素复用。
                    xref = doc.get_new_xref()
                    doc.update_object(
                        xref,
                        f"<< /Type /XObject /Subtype /Image /Width {width} /Height {height} "
                        "/ColorSpace /DeviceRGB /BitsPerComponent 8 >>",
                    )
                    doc.update_stream(xref, data, compress=False)
                    doc.xref_set_key(xref, "Filter", codec)
                    page.insert_image(page.rect, xref=xref)
                del data
            except ImagePdfError as error:
                raise ImagePdfError(error.reason_code, position) from error
            except FileNotFoundError as error:
                raise ImagePdfError("image_pdf_missing", position) from error
            except Image.DecompressionBombError as error:
                raise ImagePdfError("image_pdf_limit", position) from error
            except (OSError, ValueError, SyntaxError) as error:
                raise ImagePdfError("image_pdf_decode", position) from error
        with native():
            result = doc.tobytes()
    finally:
        with native():
            doc.close()
    if len(result) > MAX_PDF_BYTES:
        raise ImagePdfError("image_pdf_size")
    return result
