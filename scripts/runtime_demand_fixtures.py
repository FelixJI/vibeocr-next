"""Generate and validate the fixed synthetic PNG/PDF inputs for Task #214."""

from __future__ import annotations

import argparse
from pathlib import Path

import pymupdf
from PIL import Image, ImageDraw, ImageFont

TEXT = "VibeOCR 123"
SIZE = (960, 240)
FONT = Path(r"C:\Windows\Fonts\arial.ttf")
LONG_PDF_PAGES = 240


def generate(out: Path) -> None:
    out.mkdir(parents=True, exist_ok=False)
    font = ImageFont.truetype(str(FONT), 96)
    image = Image.new("RGB", SIZE, "white")
    draw = ImageDraw.Draw(image)
    left, top, right, bottom = draw.textbbox((0, 0), TEXT, font=font)
    draw.text(
        ((SIZE[0] - right + left) / 2 - left, (SIZE[1] - bottom + top) / 2 - top),
        TEXT,
        font=font,
        fill="black",
    )
    png = out / "vibeocr-123.png"
    image.save(png)
    with Image.open(png) as reopened:
        assert reopened.size == SIZE and reopened.format == "PNG"
        assert reopened.convert("L").getextrema() == (0, 255)

    pdf = out / "vibeocr-123.pdf"
    with pymupdf.open() as document:
        page = document.new_page(width=SIZE[0], height=SIZE[1])
        page.insert_font(fontname="arial", fontfile=str(FONT))
        page.insert_text(
            ((SIZE[0] - font.getlength(TEXT)) / 2, 152),
            TEXT,
            fontsize=96,
            fontname="arial",
        )
        document.save(pdf)
    with pymupdf.open(pdf) as document:
        assert document.page_count == 1
        assert " ".join(document[0].get_text().split()) == TEXT
        pixmap = document[0].get_pixmap()
        assert (pixmap.width, pixmap.height) == SIZE
        assert min(pixmap.samples) == 0 and max(pixmap.samples) == 255
    print(f"Validated {TEXT}: {SIZE[0]}x{SIZE[1]} Arial 96 PNG and one-page PDF")


def generate_long_pdf(out: Path) -> None:
    path = out / "render-inspection-long.pdf"
    with pymupdf.open() as document:
        for number in range(1, LONG_PDF_PAGES + 1):
            page = document.new_page(width=612, height=792)
            page.insert_text((40, 54), f"VibeOCR detail fixture {number}", fontsize=18)
            rows = 38 if number == 1 else 210
            detail = "Synthetic searchable text for native PDF detection. " * 4
            text = "\n".join(
                f"{number:03d}/{row + 1:03d}  {detail}" for row in range(rows)
            )
            page.insert_text((40, 86), text, fontsize=10 if number == 1 else 2.5)
        document.save(path, deflate=True)
    with pymupdf.open(path) as document:
        assert document.page_count == LONG_PDF_PAGES
        assert "VibeOCR detail fixture 1" in document[0].get_text()
    print(f"Validated {LONG_PDF_PAGES}-page synthetic inspection PDF")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--out", required=True, type=Path)
    parser.add_argument("--long-pdf", action="store_true")
    args = parser.parse_args()
    generate(args.out)
    if args.long_pdf:
        generate_long_pdf(args.out)
