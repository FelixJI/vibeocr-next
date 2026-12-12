"""Goal #110 五模式冒烟合成样本生成器。

只依赖仓库既有 Pillow（可选 pymupdf 生成 PDF fixture），不新增依赖。
所有内容为确定性绘制（无随机数）：文字、中英文合并单元格有线/无线
表格、分式/根式/上下标多公式、含合成图像(图表/印章)的图文混排页与
可选 PDF。输出目录只写入调用方指定的隔离目录，不触碰用户状态。

用法：
    python scripts/paddle_smoke_fixtures.py --out <dir> [--skip-pdf]
"""

from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path

from PIL import Image, ImageDraw, ImageFont

FONT_PRIORITY = (
    r"C:\Windows\Fonts\msyh.ttc",
    r"C:\Windows\Fonts\msyhbd.ttc",
    r"C:\Windows\Fonts\simhei.ttf",
    r"C:\Windows\Fonts\simsun.ttc",
)

SYMBOL_FONT_PRIORITY = (
    r"C:\Windows\Fonts\seguisym.ttf",
    r"C:\Windows\Fonts\msyh.ttc",
    r"C:\Windows\Fonts\simhei.ttf",
)

# 数学字形：优先专业数学字体，回退 Cambria/Times；斜体变量单独一链。
MATH_FONT_PRIORITY = (
    r"C:\Windows\Fonts\DejaVuMathTeXGyre.ttf",
    r"C:\Windows\Fonts\cambria.ttc",
    r"C:\Windows\Fonts\times.ttf",
    r"C:\Windows\Fonts\msyh.ttc",
)
MATH_ITALIC_PRIORITY = (
    r"C:\Windows\Fonts\DejaVuSerif-Italic.ttf",
    r"C:\Windows\Fonts\timesi.ttf",
    r"C:\Windows\Fonts\cambriai.ttf",
    r"C:\Windows\Fonts\msyh.ttc",
)


def load_font(size: int, symbol: bool = False) -> ImageFont.FreeTypeFont:
    for candidate in SYMBOL_FONT_PRIORITY if symbol else FONT_PRIORITY:
        path = Path(candidate)
        if path.is_file():
            return ImageFont.truetype(str(path), size)
    raise SystemExit(f"未找到可用字体（CJK/符号）：{candidate}")


def new_page(width: int, height: int) -> tuple[Image.Image, ImageDraw.ImageDraw]:
    image = Image.new("RGB", (width, height), "white")
    return image, ImageDraw.Draw(image)


def write_manifest(out: Path, entries: dict[str, object]) -> None:
    (out / "manifest.json").write_text(
        json.dumps(entries, ensure_ascii=False, indent=2), encoding="utf-8"
    )


def draw_text_page(out: Path) -> dict[str, object]:
    """paddle_text：中英文混排大字号文字页。"""
    image, draw = new_page(1600, 900)
    font = load_font(64)
    lines = [
        "VibeOCR GOAL103 Smoke",
        "Paddle 通用文字识别 1120",
        "中英文混合 Five Modes 验收",
        "END LINE 2244",
    ]
    for index, line in enumerate(lines):
        draw.text((120, 120 + index * 140), line, fill="black", font=font)
    path = out / "text_zh_en.png"
    image.save(path)
    return {
        "purpose": "paddle_text 中英文通用文字",
        "size": image.size,
        "tokens": ["GOAL103", "1120", "2244"],
    }


def _table_grid() -> list[list[str]]:
    """4 列网格；空串表示被上方/左侧合并吞掉的单元格。"""
    return [
        ["Paddle 表格验收 GOAL103", "", "", ""],
        ["项目 Item", "数量 Qty", "单价 Price", "备注 Note"],
        ["合并单元 Merged", "3", "12.50", "English mix"],
        ["", "7", "0.99", "中文备注\n第二行"],
        ["合计 Total", "10", "45.47", "END 1120"],
    ]


def draw_table(out: Path, wireless: bool) -> dict[str, object]:
    """paddle_table：表头跨 4 列、首列跨 2 行的中英文合并单元格表格。"""
    width, height = 1800, 1000
    image, draw = new_page(width, height)
    font = load_font(48)
    header_font = load_font(54)
    grid = _table_grid()
    margin_x, top, row_height = 100, 80, 160
    columns = [680, 1020, 1380, 1780]
    for row, cells in enumerate(grid):
        y = top + row * row_height
        for col, text in enumerate(cells):
            if not text:
                continue
            x = margin_x if col == 0 else columns[col - 1]
            # 表头整行合并：按整行宽度居中绘制。
            if row == 0:
                draw.text(
                    (margin_x + 440, y + 40), text, fill="black", font=header_font
                )
                break
            draw.text((x + 16, y + 28), text, fill="black", font=font)
    if not wireless:
        line = {"fill": "black", "width": 4}
        for row in range(len(grid) + 1):
            y = top + row * row_height
            draw.line([(margin_x, y), (columns[-1], y)], **line)
        for x in [margin_x, *columns]:
            draw.line([(x, top), (x, top + len(grid) * row_height)], **line)
        # 合并单元格：只擦除被合并跨越的内部线段（细矩形对准线条本身，
        # 不碰单元格内容）：表头跨 4 列 → 擦除行内 3 条竖线；首列第 3-4
        # 行跨 2 行 → 仅擦除中间横线段，保留列边界。
        for x in columns[:-1]:
            draw.rectangle((x - 3, top + 3, x + 3, top + row_height - 3), fill="white")
        draw.rectangle(
            (
                margin_x + 3,
                top + 3 * row_height - 3,
                columns[0] - 3,
                top + 3 * row_height + 3,
            ),
            fill="white",
        )
    name = "table_wireless.png" if wireless else "table_merged_zh_en.png"
    path = out / name
    image.save(path)
    return {
        "purpose": "paddle_table " + ("无线表格" if wireless else "有线合并单元格表格"),
        "size": image.size,
        "rows": 5,
        "columns": 4,
        "merges": ["表头跨 4 列", "第 1 列第 3-4 行跨 2 行"],
        "tokens": ["GOAL103", "1120", "Merged", "合计"],
    }


def load_math_font(size: int, italic: bool = False) -> ImageFont.FreeTypeFont:
    """数学字形：优先专业数学字体，回退 Cambria/Times；斜体变量单独一链。"""
    priority = MATH_ITALIC_PRIORITY if italic else MATH_FONT_PRIORITY
    for candidate in priority:
        if Path(candidate).is_file():
            return ImageFont.truetype(candidate, size)
    raise SystemExit(f"未找到可用数学字体：{candidate}")


def draw_formulas(out: Path) -> dict[str, object]:
    """paddle_formula：正常排版数学页（分式、根式+上标、上下标求和 3 式）。

    A4 竖版固定坐标 + Pillow 原生基线锚点（anchor="ls"）直绘：标题、
    正文与居中显示公式（编号 (1)-(3)）交替。
    """
    page_w, page_h = 1240, 1754  # A4 @150dpi
    image = Image.new("RGB", (page_w, page_h), "white")
    draw = ImageDraw.Draw(image)
    margin, axis_x, size = 100, page_w // 2, 60
    sup_size = size * 66 // 100  # 脚本字号（TeX 风格 66%）
    title_font = load_font(58)
    body_font = load_font(46)
    num_font = load_math_font(44)
    math = load_math_font(size)
    var = load_math_font(size, italic=True)
    sup = load_math_font(sup_size)
    sup_var = load_math_font(sup_size, italic=True)
    big = load_math_font(size * 2)

    def cjk_line(text: str, font: ImageFont.FreeTypeFont, y: int, center: bool) -> int:
        width = int(font.getlength(text))
        x = axis_x - width // 2 if center else margin
        draw.text((x, y), text, font=font, fill="black")
        return y + font.size + 14

    def formula_number(y_center: int, number: str) -> None:
        width = int(num_font.getlength(number))
        draw.text(
            (page_w - margin - width, y_center - 22),
            number,
            font=num_font,
            fill="black",
        )

    def run_width(pieces: list[tuple[str, ImageFont.FreeTypeFont, int]]) -> float:
        return sum(font.getlength(text) for text, font, _ in pieces)

    def draw_run(pieces, x: float, baseline: int) -> float:
        """基线锚点顺序绘制 (text, font, dy) 片段，返回游标终点。"""
        for text, font, dy in pieces:
            draw.text((x, baseline + dy), text, font=font, fill="black", anchor="ls")
            x += font.getlength(text)
        return x

    def draw_fraction(numer, denom, axis_y: int, center_x: float) -> tuple[int, int]:
        """分子/分数线/分母围绕 axis_y 水平居中；返回块顶/底 y。"""
        rule, gap = 5, 12
        width = max(run_width(numer), run_width(denom)) + 8
        ascent, descent = math.getmetrics()
        draw_run(numer, center_x - run_width(numer) / 2, axis_y - rule // 2 - gap)
        draw.line(
            [(center_x - width / 2, axis_y), (center_x + width / 2, axis_y)],
            fill="black",
            width=rule,
        )
        draw_run(
            denom, center_x - run_width(denom) / 2, axis_y + rule // 2 + gap + ascent
        )
        return (
            axis_y - rule // 2 - gap - ascent,
            axis_y + rule // 2 + gap + ascent + descent,
        )

    y = 96
    y = cjk_line("数学公式识别样例", title_font, y, center=True) + 42
    y = (
        cjk_line("下列公式包含分式、根式与上下标求和结构。", body_font, y, center=False)
        + 58
    )

    # (1) 分式：(a + b) / (c − d)。
    top, bottom = draw_fraction(
        [("a", var, 0), (" + ", math, 0), ("b", var, 0)],
        [("c", var, 0), (" \u2212 ", math, 0), ("d", var, 0)],
        axis_y=380,
        center_x=axis_x,
    )
    formula_number((top + bottom) // 2, "(1)")

    y = cjk_line("第二式含根式与平方上标：", body_font, bottom + 46, center=False) + 40

    # (2) x = √(b² − 4ac)：大根号 + 原生锚点上标（基线上移 0.40em）。
    y2 = 700
    pieces = [
        ("b", var, 0),
        ("2", sup, -size * 40 // 100),
        ("\u2212", math, 0),
        ("4", math, 0),
        ("a", var, 0),
        ("c", var, 0),
    ]
    prefix = [("x", var, 0), (" = ", math, 0)]
    rad = "\u221a"
    total = run_width(prefix) + big.getlength(rad) + 4 + run_width(pieces)
    x = axis_x - total / 2
    x = draw_run(prefix, x, y2)
    rad_box = draw.textbbox((x, y2), rad, font=big, anchor="ls")
    draw.text((x, y2), rad, font=big, fill="black", anchor="ls")
    x += big.getlength(rad)
    end = draw_run(pieces, x + 4, y2)
    draw.line(
        [(x - 4, rad_box[1] + 2), (end + 2, rad_box[1] + 2)], fill="black", width=5
    )
    formula_number((rad_box[1] + y2 + math.getmetrics()[1]) // 2, "(2)")

    y = cjk_line("第三式为带上下限的求和：", body_font, y2 + 96, center=False) + 46

    # (3) Σ(i=1..n) i² = n(n+1)(2n+1)/6：Σ 上下限 + 分式右端。
    y3 = 1060
    sigma = "\u2211"
    upper = [("n", sup_var, 0)]
    lower = [("i", sup_var, 0), (" = 1", sup, 0)]
    body = [("i", var, 0), ("2", sup, -size * 40 // 100), (" = ", math, 0)]
    numer = [
        ("n", var, 0),
        ("(", math, 0),
        ("n", var, 0),
        (" + 1)", math, 0),
        ("(", math, 0),
        ("2", math, 0),
        ("n", var, 0),
        (" + 1)", math, 0),
    ]
    denom = [("6", math, 0)]
    sig_box = draw.textbbox((0, y3), sigma, font=big, anchor="ls")
    sig_w = big.getlength(sigma)
    sig_block = max(sig_w, run_width(upper), run_width(lower))
    frac_w = max(run_width(numer), run_width(denom)) + 8
    total = sig_block + 18 + run_width(body) + 12 + frac_w
    x = axis_x - total / 2
    draw.text(
        (x + (sig_block - sig_w) / 2, y3), sigma, font=big, fill="black", anchor="ls"
    )
    draw_run(upper, x + (sig_block - run_width(upper)) / 2, sig_box[1] - 8)
    draw_run(
        lower,
        x + (sig_block - run_width(lower)) / 2,
        sig_box[3] + 8 + sup.getmetrics()[0],
    )
    x += sig_block + 18
    x = draw_run(body, x, y3)
    top, bottom = draw_fraction(
        numer, denom, axis_y=y3 - size // 3, center_x=x + 12 + frac_w / 2
    )
    formula_number((sig_box[1] - 8 - sup_var.getmetrics()[0] + bottom) // 2, "(3)")

    cjk_line(
        "样例公式页完 END OF SHEET",
        body_font,
        min(bottom + 60, page_h - 120),
        center=False,
    )

    path = out / "formulas_multi.png"
    image.save(path)
    return {
        "purpose": "paddle_formula 分式/根式上标/上下标求和正常排版数学页",
        "size": image.size,
        "formula_count": 3,
        "tokens": [],
    }


def _draw_chart(draw: ImageDraw.ImageDraw, x: int, y: int) -> None:
    """合成柱状图图像区块（非真实数据图表，仅用于版面/图表模块验证）。"""
    draw.rectangle((x, y, x + 360, y + 260), outline="black", width=3)
    for index, (bar, color) in enumerate(
        zip([90, 150, 210], ["#2f6fb3", "#b3452f", "#3f8f4f"])
    ):
        bar_x = x + 50 + index * 100
        draw.rectangle((bar_x, y + 250 - bar, bar_x + 60, y + 250), fill=color)
    draw.line((x + 20, y + 250, x + 350, y + 250), fill="black", width=3)
    draw.line((x + 20, y + 20, x + 20, y + 250), fill="black", width=3)


def _draw_seal(draw: ImageDraw.ImageDraw, x: int, y: int) -> None:
    """合成红色圆形印章区块（配合 use_seal_recognition 非默认选项）。"""
    draw.ellipse((x, y, x + 180, y + 180), outline="#c02020", width=8)
    font = load_font(64)
    draw.text((x + 58, y + 52), "验", fill="#c02020", font=font)


def draw_document_mixed(out: Path) -> dict[str, object]:
    """paddle_structure / paddle_document_vl：标题+段落+表格+公式+图表+印章。"""
    image, draw = new_page(1700, 2200)
    title = load_font(72)
    body = load_font(48)
    draw.text((120, 100), "混合文档验收 GOAL103", fill="black", font=title)
    for index, line in enumerate(
        [
            "本页包含正文段落、表格、公式与合成图像。",
            "Paragraph text with English words 1120 mixed in Chinese.",
            "版面顺序依次为：正文、表格、公式、图表、印章。",
        ]
    ):
        draw.text((120, 240 + index * 90), line, fill="black", font=body)

    grid = _table_grid()
    table_font = load_font(36)
    top = 560
    for row, cells in enumerate(grid[:4]):
        y = top + row * 110
        for col, text in enumerate(cells):
            if not text:
                continue
            draw.text((140 + col * 360, y + 20), text, fill="black", font=table_font)
    for row in range(5):
        y = top + row * 110
        draw.line([(480 if row == 3 else 120, y), (1560, y)], fill="black", width=3)
    for gx in (120, 480, 840, 1200, 1560):
        draw.line(
            [(gx, top if gx in (120, 1560) else top + 110), (gx, top + 4 * 110)],
            fill="black",
            width=3,
        )

    # 正常居中的数学字形与紧邻分数线，避免把宽松的正文排版当作公式。
    math_font = load_math_font(80, italic=True)
    center, axis_y = 850, 1220
    numerator, denominator = "a + b", "c − d"
    width = max(math_font.getlength(numerator), math_font.getlength(denominator))
    for text, baseline in ((numerator, axis_y - 15), (denominator, axis_y + 95)):
        draw.text(
            (center - math_font.getlength(text) / 2, baseline),
            text,
            fill="black",
            font=math_font,
            anchor="ls",
        )
    draw.line(
        [(center - width / 2, axis_y), (center + width / 2, axis_y)],
        fill="black",
        width=5,
    )
    draw.text((1480, axis_y - 20), "(1)", fill="black", font=body)

    _draw_chart(draw, 120, 1420)
    _draw_seal(draw, 1200, 1500)
    draw.text((120, 2000), "MIXED PAGE END 2244", fill="black", font=body)

    path = out / "document_mixed.png"
    image.save(path)
    return {
        "purpose": "paddle_structure / paddle_document_vl 图文混排页",
        "size": image.size,
        "blocks": ["title", "paragraphs", "table", "formula", "chart-image", "seal"],
        "tokens": ["GOAL103", "1120", "2244"],
    }


def draw_document_pdf(out: Path) -> dict[str, object] | None:
    """可选 PDF fixture：pymupdf 缺失时跳过并如实说明。

    中文用内置 CID 字体 china-s（不嵌入字体文件，仅作合成输入裁体）。
    """
    try:
        import pymupdf  # noqa: PLC0415 — 可选依赖按需导入
    except ImportError:
        return None
    doc = pymupdf.open()
    page = doc.new_page(width=595, height=842)
    page.insert_text((60, 80), "混合文档验收 GOAL103", fontsize=22, fontname="china-s")
    for index, line in enumerate(
        [
            "本 PDF 含中英文正文与 1120 等验收标记。",
            "Second paragraph with English 2244 tokens.",
        ]
    ):
        page.insert_text((60, 130 + index * 30), line, fontsize=12, fontname="china-s")
    table = _table_grid()[:4]
    for row, cells in enumerate(table):
        for col, text in enumerate(cells):
            if text:
                page.insert_text(
                    (60 + col * 120, 220 + row * 24),
                    text,
                    fontsize=10,
                    fontname="china-s",
                )
    for row in range(5):
        page.draw_line(
            pymupdf.Point(55, 200 + row * 24), pymupdf.Point(540, 200 + row * 24)
        )
    page.insert_text((60, 380), "MIXED PDF END 2244", fontsize=12, fontname="china-s")
    path = out / "document_mixed.pdf"
    doc.save(str(path))
    with pymupdf.open() as scanned:
        raster_page = scanned.new_page(width=page.rect.width, height=page.rect.height)
        raster_page.insert_image(
            raster_page.rect,
            stream=page.get_pixmap(matrix=pymupdf.Matrix(3, 3)).tobytes("png"),
        )
        scanned.save(str(out / "document_scan.pdf"), deflate=True)
    doc.close()
    return {
        "purpose": "可选 PDF 输入（Goal 组合验证用；本冒烟不自动消费）",
        "font": "builtin-china-s",
        "pages": 1,
        "tokens": ["GOAL103", "1120", "2244"],
    }


def draw_structure_pdfs(out: Path) -> dict[str, object]:
    """Two distinct frozen raster pages per retained mode, at native 216 DPI."""
    import pymupdf

    entries = {}
    for name, sources in {
        "document_table_pages.pdf": ["table_merged_zh_en.png", "wireless_dispatch.png"],
        "document_structure_pages.pdf": [
            "document_mixed.png",
            "document_columns_90.png",
        ],
    }.items():
        with pymupdf.open() as document:
            for source in sources:
                with Image.open(out / source) as image:
                    page = document.new_page(
                        width=image.width / 3, height=image.height / 3
                    )
                    page.insert_image(page.rect, filename=str(out / source))
            document.save(out / name, deflate=True)
        entries[name] = {"pages": 2, "source_images": sources, "dpi": 216}
    return entries


def draw_orientation_pdf(out: Path) -> dict[str, object]:
    """八个扫描页：四个内容朝向分别叠加现有 /Rotate=0/90。"""
    import io

    import pymupdf

    rotations: list[dict[str, int]] = []
    with Image.open(out / "text_zh_en.png") as upright, pymupdf.open() as doc:
        for angle in (0, 90, 180, 270):
            for existing in (0, 90):
                image = upright.rotate(-angle, expand=True)
                buffer = io.BytesIO()
                image.save(buffer, format="PNG")
                page = doc.new_page(width=image.width / 3, height=image.height / 3)
                page.insert_image(page.rect, stream=buffer.getvalue())
                page.set_rotation(existing)
                rotations.append(
                    {
                        "content_clockwise": angle,
                        "existing_rotate": existing,
                        "expected_rotate": (-angle) % 360,
                    }
                )
        doc.save(out / "document_orientation.pdf", deflate=True)
    return {
        "purpose": "T2 四方向及既有 Rotate 的真实文字朝向 UI 纠正",
        "pages": 8,
        "rotations": rotations,
        "upright_image": "text_zh_en.png",
    }


def draw_workspace_pdfs(out: Path) -> dict[str, object]:
    """同名不同目录；A 超过 64 页，B 三页，均含扫描、原生文字和空白页。"""
    import pymupdf

    entries = {}
    for folder, count in (("workspace-a", 75), ("workspace-b", 3)):
        destination = out / folder / "same.pdf"
        destination.parent.mkdir(exist_ok=True)
        with (
            pymupdf.open(out / "document_scan.pdf") as scan,
            pymupdf.open() as document,
        ):
            document.insert_pdf(scan)
            native = document.new_page(width=595, height=842)
            native.insert_text((60, 80), "WORKSPACE NATIVE TAIL202", fontsize=18)
            native.draw_rect(
                pymupdf.Rect(40, 120, 220, 200),
                color=(0, 0.4, 0.8),
                fill=(0.2, 0.7, 0.3),
            )
            for _ in range(count - 2):
                document.new_page(width=595, height=842)
            document.save(destination, deflate=True)
        entries[f"{folder}/same.pdf"] = {
            "pages": count,
            "scan_page": 0,
            "native_page": 1,
            "blank_pages_from": 2,
            "synthetic_only": True,
        }
    return entries


def _pdf_baseline_background(size: tuple[int, int], index: int) -> Image.Image:
    """T2 基线共享扫描背景：确定性线条/图形 + 默认字体文字（无系统字体依赖）。"""
    width, height = size
    image = Image.new("RGB", (width, height), "#f7f7f4")
    draw = ImageDraw.Draw(image)
    font = ImageFont.load_default()
    draw.rectangle((0, 0, width - 1, height - 1), outline="#202020", width=3)
    draw.text((60, 48), f"T2 BASELINE SCAN SHEET {index:03d}", fill="black", font=font)
    for row in range(18):
        y = 140 + row * 78
        draw.line((60, y, width - 60, y), fill="#303030", width=2)
        draw.text(
            (60, y + 18),
            f"line {row:02d} synthetic scan row page {index:03d}",
            fill="black",
            spacing=4,
        )
    for column, color in ((0, "#3f6fb3"), (1, "#b3452f"), (2, "#3f8f4f")):
        x = 90 + column * 210
        draw.rectangle((x, height - 320, x + 150, height - 120), fill=color)
    draw.ellipse((width - 420, 60, width - 80, 200), outline="#a02020", width=6)
    return image


def _pdf_baseline_badge(page_number: int) -> bytes:
    """每页唯一的小栅格页码章：保证长扫描件逐页可区分且仍是纯栅格页。"""
    import io

    image = Image.new("RGB", (300, 110), "white")
    draw = ImageDraw.Draw(image)
    draw.rectangle((2, 2, 297, 107), outline="black", width=4)
    draw.text(
        (24, 40),
        f"PAGE {page_number:03d}/BASE",
        fill="black",
        font=ImageFont.load_default(),
    )
    buffer = io.BytesIO()
    image.save(buffer, format="PNG", optimize=True)
    return buffer.getvalue()


def draw_pdf_baseline_fixtures(out: Path) -> dict[str, object]:
    """Goal #325/#327 T2 优化前原生基线观测件（仅合成内容）。

    scan_short：短扫描件；scan_long：≥120 页长扫描件，每页都有真实栅格
    （共享背景 + 每页唯一页码章，无任何原生文字层）；mixed：扫描/原生/
    空白混合件。页码章保证页归属可核，不允许把主要空白页冒充长扫描证据。
    """
    import io

    import pymupdf

    destination = out / "t2-baseline"
    destination.mkdir(exist_ok=True)
    page_size = (1240, 1754)  # A4 @150dpi 栅格背景
    backgrounds = {
        index: _pdf_baseline_background(page_size, index) for index in range(4)
    }

    def add_scan_page(document: pymupdf.Document, number: int) -> None:
        page = document.new_page(
            width=page_size[0] / 3, height=page_size[1] / 3
        )  # 216 DPI 原生尺寸
        buffer = io.BytesIO()
        backgrounds[number % len(backgrounds)].save(buffer, format="PNG")
        page.insert_image(page.rect, stream=buffer.getvalue())
        page.insert_image(
            pymupdf.Rect(page.rect.width - 110, 8, page.rect.width - 10, 46),
            stream=_pdf_baseline_badge(number),
        )

    entries: dict[str, object] = {}
    long_pages = 120
    for name, count in (("scan_short.pdf", 6), ("scan_long.pdf", long_pages)):
        with pymupdf.open() as document:
            for number in range(1, count + 1):
                add_scan_page(document, number)
            document.save(destination / name, deflate=True)
        entries[f"t2-baseline/{name}"] = {
            "purpose": "T2 基线长扫描件（每页真实栅格）"
            if count == long_pages
            else "T2 基线短扫描件",
            "pages": count,
            "raster_pages": list(range(count)),
            "native_text_pages": [],
            "blank_pages": [],
            "shared_backgrounds": len(backgrounds),
            "unique_page_badges": count,
            "synthetic_only": True,
        }
    # 受控浏览独立样本：后台尚未到达的横向页，正式基线文件保持不变。
    with pymupdf.open(destination / "scan_long.pdf") as document:
        document[55].set_rotation(90)
        document.save(destination / "scan_long_landscape.pdf", deflate=True)
    entries["t2-baseline/scan_long_landscape.pdf"] = {
        **entries["t2-baseline/scan_long.pdf"],
        "purpose": "T2 受控浏览：未检测的横向页几何与清晰度",
        "landscape_page": 55,
        "performance_eligible": False,
    }
    mixed_scan, mixed_native, mixed_blank = 10, 10, 10
    with pymupdf.open() as document:
        for number in range(1, mixed_scan + 1):
            add_scan_page(document, number)
        for index in range(mixed_native):
            page = document.new_page(width=595, height=842)
            page.insert_text(
                (60, 90),
                f"T2 MIXED NATIVE PAGE {index + 1:02d}",
                fontsize=20,
                fontname="helv",
            )
            page.insert_text(
                (60, 130),
                "Mixed synthetic document with a real native text layer.",
                fontsize=12,
                fontname="helv",
            )
            page.draw_rect(
                pymupdf.Rect(50, 170, 260, 260),
                color=(0, 0.4, 0.8),
                fill=(0.2, 0.7, 0.3),
            )
        for _ in range(mixed_blank):
            document.new_page(width=595, height=842)
        document.save(destination / "mixed.pdf", deflate=True)
    entries["t2-baseline/mixed.pdf"] = {
        "purpose": "T2 基线扫描/原生文字/空白混合件",
        "pages": mixed_scan + mixed_native + mixed_blank,
        "raster_pages": list(range(mixed_scan)),
        "native_text_pages": list(range(mixed_scan, mixed_scan + mixed_native)),
        "blank_pages": list(
            range(mixed_scan + mixed_native, mixed_scan + mixed_native + mixed_blank)
        ),
        "synthetic_only": True,
    }
    return entries


def draw_multicolumn(out: Path, *, skip_pdf: bool = False) -> dict[str, object]:
    """Frozen before ORT inference: title, left column, right column, spanning footer."""
    image, draw = new_page(1800, 2400)
    heading, body = load_font(60), load_font(38)
    draw.text((100, 100), "DOCUMENT COLUMN ORDER", font=heading, fill="black")
    for x, y, title in (
        (100, 350, "LEFT FIRST"),
        (100, 1000, "LEFT SECOND"),
        (980, 350, "RIGHT FIRST"),
        (980, 1000, "RIGHT SECOND"),
    ):
        draw.text((x, y), title, font=heading, fill="black")
        for line, text in enumerate(
            (
                "Document reading order matters.",
                "This paragraph belongs to one",
                "column. Preserve all its words.",
                "The next paragraph follows below.",
            )
        ):
            draw.text((x, y + 100 + line * 65), text, font=body, fill="black")
    draw.text((100, 2100), "SPANNING FOOTER END OF DOCUMENT", font=body, fill="black")
    image.save(out / "document_columns.png")
    image.rotate(90, expand=True).save(out / "document_columns_90.png")
    pdf_created = False
    if not skip_pdf:
        try:
            import pymupdf
        except ImportError:
            pymupdf = None
        if pymupdf is not None:
            pdf_created = True
    if pdf_created:
        with pymupdf.open() as pdf:
            for filename in ("document_columns.png", "document_columns_90.png"):
                with Image.open(out / filename) as raster:
                    page = pdf.new_page(width=raster.width, height=raster.height)
                    page.insert_image(page.rect, filename=str(out / filename))
            pdf.save(out / "document_columns.pdf")
    return {
        "width": 1800,
        "height": 2400,
        "columns": [[100, 820], [980, 1700]],
        "reading_order": [
            "DOCUMENT COLUMN ORDER",
            "LEFT FIRST",
            "LEFT SECOND",
            "RIGHT FIRST",
            "RIGHT SECOND",
            "SPANNING FOOTER END OF DOCUMENT",
        ],
        "derived": ["document_columns_90.png"]
        + (["document_columns.pdf"] if pdf_created else []),
        "pdf_pages": 2 if pdf_created else 0,
    }


def draw_layout_validation(out: Path) -> dict[str, object]:
    """Diagnostic samples frozen before threshold/cell-path adaptation."""
    entries = {}
    image, draw = new_page(1400, 1100)
    rows = [
        ["Product", "Units", "Amount"],
        ["Notebook", "4", "28.00"],
        ["Pencil", "12", "6.00"],
        ["Folder", "3", "15.00"],
    ]
    for row, cells in enumerate(rows):
        for column, value in enumerate(cells):
            draw.text(
                (130 + column * 390, 180 + row * 135),
                value,
                font=load_font(46),
                fill="black",
            )
    image.save(out / "table_wireless_holdout.png")
    entries["table_wireless_holdout.png"] = {"rows": 4, "columns": 3, "cells": rows}
    for illustrated in (False, True):
        image, draw = new_page(1400, 1600)
        draw.text(
            (100, 100), "DOCUMENT WITHOUT TABLES", font=load_font(54), fill="black"
        )
        for paragraph in range(3):
            for line, value in enumerate(
                (
                    "This is a regular paragraph with flowing text.",
                    "The document describes a journey through town.",
                    "Its sentences have no row or column meaning.",
                )
            ):
                draw.text(
                    (100, 260 + paragraph * 300 + line * 65),
                    value,
                    font=load_font(40),
                    fill="black",
                )
        if illustrated:
            draw.ellipse(
                (300, 1190, 1050, 1450), fill="#7da8d3", outline="#123456", width=8
            )
        name = "document_no_table.png" if illustrated else "text_no_table.png"
        image.save(out / name)
        entries[name] = {
            "tables": 0,
            "purpose": "paragraph/image false-positive holdout",
        }
    return entries


def draw_final_wireless_validation(out: Path) -> dict[str, object]:
    """Frozen after choosing threshold/NMS/cell path; no tuning on this sample."""
    image, draw = new_page(1600, 1500)
    draw.text((140, 100), "OFFICE STOCK REPORT", font=load_font(62), fill="black")
    rows = [
        ["Item", "Count"],
        ["Screws", "24"],
        ["Clips", "18"],
        ["Pins", "36"],
        ["Boxes", "5"],
    ]
    for row, cells in enumerate(rows):
        draw.text((350, 330 + row * 155), cells[0], font=load_font(52), fill="black")
        draw.text((1080, 330 + row * 155), cells[1], font=load_font(52), fill="black")
    draw.text(
        (140, 1280),
        "Stock checked at the end of October.",
        font=load_font(38),
        fill="black",
    )
    name = "table_wireless_final.png"
    image.save(out / name)
    return {
        name: {
            "rows": 5,
            "columns": 2,
            "cells": rows,
            "purpose": "final unseen layout after adaptation freeze",
        }
    }


def draw_wireless_acceptance(out: Path) -> dict[str, object]:
    """Final layout frozen after selecting cell-to-HTML; no further parameter tuning."""
    image, draw = new_page(1800, 1100)
    draw.text((120, 80), "MONTHLY PARTS ORDER", font=load_font(56), fill="black")
    rows = [
        ["Code", "Count", "Price", "Total"],
        ["A100", "2", "8.50", "17.00"],
        ["B200", "6", "3.00", "18.00"],
        ["C300", "4", "5.25", "21.00"],
        ["D400", "1", "9.00", "9.00"],
    ]
    for row, cells in enumerate(rows):
        for column, value in enumerate(cells):
            draw.text(
                (120 + column * 390, 270 + row * 140),
                value,
                font=load_font(48),
                fill="black",
            )
    name = "table_wireless_acceptance.png"
    image.save(out / name)
    return {
        name: {
            "rows": 5,
            "columns": 4,
            "cells": rows,
            "purpose": "final unseen cell-to-HTML acceptance",
        }
    }


def draw_rotated_table_document(out: Path) -> dict[str, object]:
    """An upright document with a sideways table exercises nested table OCR."""
    image, draw = new_page(2200, 2400)
    draw.text(
        (150, 120), "DOCUMENT WITH ROTATED TABLE", font=load_font(68), fill="black"
    )
    draw.text(
        (150, 250),
        "The document heading and footer remain upright.",
        font=load_font(42),
        fill="black",
    )
    with Image.open(out / "table_merged_zh_en.png") as source:
        table = source.rotate(90, expand=True)
        image.paste(table, ((2200 - table.width) // 2, 500))
    draw.text((150, 2200), "DOCUMENT END", font=load_font(48), fill="black")
    name = "document_table_merged_rotated.png"
    image.save(out / name)
    return {
        name: {
            "rows": 5,
            "columns": 4,
            "table_angle": 90,
            "purpose": "nested table orientation/OCR execution",
        }
    }


def draw_geometry_holdout(out: Path) -> dict[str, object]:
    """Unseen layout frozen after bounded topology/NMS design, before inference."""
    image, draw = new_page(1800, 1550)
    draw.text((150, 100), "WAREHOUSE MATERIAL LIST", font=load_font(60), fill="black")
    rows = [
        ["Material", "Qty", "Shelf"],
        ["Copper wire", "12", "A3"],
        ["Steel bolts", "48", "B2"],
        ["Rubber pads", "16", "C5"],
        ["Glass tubes", "9", "D1"],
        ["Paper rolls", "25", "E4"],
    ]
    for row, cells in enumerate(rows):
        for column, value in enumerate(cells):
            draw.text(
                ([180, 1160, 1470][column], 330 + row * 150),
                value,
                font=load_font(48),
                fill="black",
            )
    draw.text(
        (150, 1380),
        "Inventory verified by the warehouse team.",
        font=load_font(38),
        fill="black",
    )
    name = "table_wireless_geometry_holdout.png"
    image.save(out / name)
    return {
        name: {
            "rows": 6,
            "columns": 3,
            "cells": rows,
            "purpose": "unseen unequal-width columns after geometry/NMS freeze",
        }
    }


def draw_wireless_dispatch(out: Path) -> dict[str, object]:
    """Independent five-column contract, frozen before its first inference."""

    def font(size: int, *, bold: bool = False):
        try:
            return ImageFont.truetype(
                "C:/Windows/Fonts/arialbd.ttf"
                if bold
                else "C:/Windows/Fonts/arial.ttf",
                size,
            )
        except OSError:
            return load_font(size)

    image, draw = new_page(1600, 1280)
    draw.text((85, 80), "WAREHOUSE DISPATCH", font=font(60, bold=True), fill="black")
    rows = [
        ["Code", "Item", "Qty", "Unit", "Total"],
        ["A17", "Bolts", "6", "2.25", "13.50"],
        ["B23", "Washers", "12", "0.40", "4.80"],
        ["C08", "Hinges", "3", "8.50", "25.50"],
        ["D42", "Cable", "8", "1.75", "14.00"],
    ]
    for row, values in enumerate(rows):
        for column, value in enumerate(values):
            draw.text(
                (
                    [85, 315, 855, 1005, 1245][column] + 18,
                    [270, 410, 580, 730, 920][row],
                ),
                value,
                font=font(42, bold=True) if row == 0 else font(48),
                fill="black",
            )
    draw.text(
        (85, 1140),
        "Prepared for synthetic regression testing",
        font=font(32),
        fill="black",
    )
    name = "wireless_dispatch.png"
    image.save(out / name)
    return {
        name: {
            "rows": 5,
            "columns": 5,
            "cells": rows,
            "title": "WAREHOUSE DISPATCH",
            "title_may_be_separate_text": True,
            "purpose": "independent unequal-row-height and narrow-quantity-column holdout",
        }
    }


def draw_rotated_table_pages(out: Path) -> dict[str, object]:
    entries = {}
    with Image.open(out / "table_merged_zh_en.png") as original:
        for angle in (90, 270):
            name = f"table_merged_zh_en_{angle}.png"
            original.rotate(angle, expand=True).save(out / name)
            entries[name] = {
                "rows": 5,
                "columns": 4,
                "input_rotation": angle,
                "purpose": "non-square full-page table preprocessor coordinates",
            }
    return entries


def _pipeline_font(size: int):
    # Pillow≥10 内置可缩放默认字体：确定性状、无系统字体依赖（与 T2 件一致）。
    return ImageFont.load_default(size=size)


def _pipeline_background(size: tuple[int, int], index: int) -> Image.Image:
    """T3 管线扫描背景：跨页共享（共享资源样例）+ OCR 可读大字号行文。"""
    width, height = size
    image = Image.new("RGB", (width, height), "#f7f7f4")
    draw = ImageDraw.Draw(image)
    draw.rectangle((0, 0, width - 1, height - 1), outline="#202020", width=3)
    draw.text(
        (60, 40),
        f"PIPELINE SCAN SHEET {index:03d}",
        fill="black",
        font=_pipeline_font(56),
    )
    for row in range(11):
        y = 150 + row * 130
        draw.line((60, y, width - 60, y), fill="#303030", width=2)
        draw.text(
            (60, y + 30),
            f"pipeline row {row:02d} shared background {index + 1}",
            fill="black",
            font=_pipeline_font(40),
        )
    for column, color in ((0, "#3f6fb3"), (1, "#b3452f"), (2, "#3f8f4f")):
        x = 90 + column * 210
        draw.rectangle((x, height - 320, x + 150, height - 120), fill=color)
    draw.ellipse((width - 420, 60, width - 80, 200), outline="#a02020", width=6)
    return image


def _pipeline_badge(page_number: int) -> bytes:
    """每页唯一页码章：页归属与页序可核，仍为纯栅格页。"""
    import io

    image = Image.new("RGB", (430, 150), "white")
    draw = ImageDraw.Draw(image)
    draw.rectangle((2, 2, 427, 147), outline="black", width=4)
    draw.text(
        (28, 52),
        f"PAGE {page_number:03d}",
        fill="black",
        font=_pipeline_font(48),
    )
    buffer = io.BytesIO()
    image.save(buffer, format="PNG", optimize=True)
    return buffer.getvalue()


def draw_pdf_pipeline_fixtures(out: Path) -> dict[str, object]:
    """Goal #325/#328 T3 串行阶段测量件（仅合成内容；不改动 T2 件语义）。

    与 t2-baseline 件同构（共享背景+唯一页码章），但行文使用 OCR 可读的
    大字号内置字体供真实 paddle_text 添加文字层；仅独立页码章包含页码。
    scan_long 提供跨批共享资源。mixed 保留一个未选扫描页和未选空白页，
    并请求已有原生文字层的页面以验证实际跳过。
    """
    import io

    import pymupdf

    destination = out / "t3-pipeline"
    destination.mkdir(exist_ok=True)
    page_size = (1240, 1754)  # A4@150dpi 栅格背景，216 DPI 原生尺寸插入
    backgrounds = {index: _pipeline_background(page_size, index) for index in range(4)}

    def add_scan_page(document: pymupdf.Document, number: int) -> None:
        page = document.new_page(width=page_size[0] / 3, height=page_size[1] / 3)
        buffer = io.BytesIO()
        backgrounds[number % len(backgrounds)].save(buffer, format="PNG")
        page.insert_image(page.rect, stream=buffer.getvalue())
        page.insert_image(
            pymupdf.Rect(page.rect.width - 118, 8, page.rect.width - 10, 48),
            stream=_pipeline_badge(number),
        )

    entries: dict[str, object] = {}
    long_pages = 120
    for name, count in (("scan_short.pdf", 6), ("scan_long.pdf", long_pages)):
        with pymupdf.open() as document:
            for number in range(1, count + 1):
                add_scan_page(document, number)
            document.save(destination / name, deflate=True)
        entries[f"t3-pipeline/{name}"] = {
            "purpose": "T3 管线长扫描件（每页真实栅格，OCR 可读）"
            if count == long_pages
            else "T3 管线短扫描件",
            "pages": count,
            "raster_pages": list(range(count)),
            "native_text_pages": [],
            "blank_pages": [],
            "shared_backgrounds": len(backgrounds),
            "unique_page_badges": count,
            "requested_pages": list(range(count)),
            "badge_format": "PAGE {number:03d}",
            "synthetic_only": True,
        }
    mixed_scan, mixed_native, mixed_blank = 10, 10, 10
    with pymupdf.open() as document:
        for number in range(1, mixed_scan + 1):
            add_scan_page(document, number)
        for index in range(mixed_native):
            page = document.new_page(width=595, height=842)
            page.insert_text(
                (60, 90),
                f"PIPELINE NATIVE PAGE {index + 1:02d}",
                fontsize=20,
                fontname="helv",
            )
            page.insert_text(
                (60, 130),
                "Mixed pipeline document with a real native text layer.",
                fontsize=12,
                fontname="helv",
            )
            page.draw_rect(
                pymupdf.Rect(50, 170, 260, 260),
                color=(0, 0.4, 0.8),
                fill=(0.2, 0.7, 0.3),
            )
        for _ in range(mixed_blank):
            document.new_page(width=595, height=842)
        document.save(destination / "mixed.pdf", deflate=True)
    entries["t3-pipeline/mixed.pdf"] = {
        "purpose": "T3 管线混合件：扫描/原生文字层/空白",
        "pages": mixed_scan + mixed_native + mixed_blank,
        "raster_pages": list(range(mixed_scan)),
        "native_text_pages": list(range(mixed_scan, mixed_scan + mixed_native)),
        "blank_pages": list(
            range(mixed_scan + mixed_native, mixed_scan + mixed_native + mixed_blank)
        ),
        "shared_backgrounds": len(backgrounds),
        "unique_page_badges": mixed_scan,
        "requested_pages": [
            *range(mixed_scan - 1),
            *range(mixed_scan, mixed_scan + mixed_native),
        ],
        "badge_format": "PAGE {number:03d}",
        "synthetic_only": True,
    }
    return entries


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--out", required=True, type=Path, help="隔离输出目录")
    parser.add_argument("--skip-pdf", action="store_true", help="跳过可选 PDF fixture")
    parser.add_argument(
        "--pdf-baseline",
        action="store_true",
        help="额外生成 Goal #325/#327 T2 基线观测件（t2-baseline/ 目录）",
    )
    parser.add_argument(
        "--pdf-pipeline",
        action="store_true",
        help="额外生成 Goal #325/#328 T3 串行阶段测量件（t3-pipeline/ 目录）",
    )
    args = parser.parse_args()
    args.out.mkdir(parents=True, exist_ok=True)
    entries: dict[str, object] = {
        "schema_version": 1,
        "generator": "scripts/paddle_smoke_fixtures.py",
        "synthetic_only": True,
    }
    entries["text_zh_en.png"] = draw_text_page(args.out)
    entries["table_merged_zh_en.png"] = draw_table(args.out, wireless=False)
    entries["table_wireless.png"] = draw_table(args.out, wireless=True)
    entries["formulas_multi.png"] = draw_formulas(args.out)
    entries["document_mixed.png"] = draw_document_mixed(args.out)
    with Image.open(args.out / "document_mixed.png") as captioned:
        ImageDraw.Draw(captioned).text(
            (120, 1720), "Figure 1: SALES BY MONTH", fill="black", font=load_font(36)
        )
        captioned.save(args.out / "document_caption.png")
    entries["document_caption.png"] = {
        "purpose": "Mixed content reading order with a figure caption",
        "tokens": ["GOAL103", "SALES BY MONTH", "2244"],
    }
    entries["document_columns.png"] = draw_multicolumn(args.out, skip_pdf=args.skip_pdf)
    entries.update(draw_layout_validation(args.out))
    entries.update(draw_final_wireless_validation(args.out))
    entries.update(draw_wireless_acceptance(args.out))
    entries.update(draw_rotated_table_document(args.out))
    entries.update(draw_geometry_holdout(args.out))
    entries.update(draw_wireless_dispatch(args.out))
    entries.update(draw_rotated_table_pages(args.out))
    if not args.skip_pdf:
        pdf = draw_document_pdf(args.out)
        if pdf is None:
            entries["document_mixed.pdf"] = {
                "state": "skipped",
                "reason": "pymupdf 未安装（可选依赖）",
            }
        else:
            entries["document_mixed.pdf"] = pdf
            entries["document_scan.pdf"] = {
                **pdf,
                "purpose": "纯扫描 PDF 文字层添加/保存验证",
                "font": "raster-image",
            }
            entries["document_orientation.pdf"] = draw_orientation_pdf(args.out)
            entries.update(draw_workspace_pdfs(args.out))
            entries.update(draw_structure_pdfs(args.out))
    if args.pdf_baseline:
        entries.update(draw_pdf_baseline_fixtures(args.out))
    if args.pdf_pipeline:
        entries.update(draw_pdf_pipeline_fixtures(args.out))
    write_manifest(args.out, entries)
    print(json.dumps(entries, ensure_ascii=False, indent=2))
    return 0


if __name__ == "__main__":
    sys.exit(main())
