"""将 OCR 结果中的配图嵌入独立 HTML 导出文件。"""

import base64
import re
from html import escape
from html.parser import HTMLParser
from pathlib import Path


def embed_html_images(source: str, images: dict[str, object]) -> str:
    if not images:
        return source

    line_starts = [0, *(match.end() for match in re.finditer("\n", source))]
    data_uris: dict[str, str] = {}
    parts: list[str] = []
    cursor = 0

    class ImageParser(HTMLParser):
        def handle_starttag(
            self, tag: str, attrs: list[tuple[str, str | None]]
        ) -> None:
            nonlocal cursor
            if tag != "img":
                return
            src = next((value for name, value in attrs if name == "src"), None)
            if src is None:
                return
            if src not in data_uris:
                data = images.get(src)
                if not isinstance(data, bytes):
                    return
                extension = Path(src).suffix.lstrip(".").lower() or "png"
                subtype = "jpeg" if extension == "jpg" else extension
                encoded = base64.b64encode(data).decode("ascii")
                data_uris[src] = f"data:image/{subtype};base64,{encoded}"

            line, column = self.getpos()
            start = line_starts[line - 1] + column
            parts.extend((source[cursor:start], "<img"))
            for name, value in attrs:
                if name == "src":
                    value = data_uris[src]
                parts.append(f" {name}")
                if value is not None:
                    parts.append(f'="{escape(value, quote=True)}"')
            original_tag = self.get_starttag_text()
            parts.append("/>" if original_tag.endswith("/>") else ">")
            cursor = start + len(original_tag)

    parser = ImageParser()
    parser.feed(source)
    parser.close()
    parts.append(source[cursor:])
    return "".join(parts)
