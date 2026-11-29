"""Markdown 转 HTML 工具"""

import logging

from vibeocr.runtime.documents.utils.indent_processor import IndentProcessor

_logger = logging.getLogger(__name__)

# HTML 样式：用于 QTextEdit 显示
HTML_STYLE = """
<style>
    body {
        font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", Roboto, "Helvetica Neue", Arial, sans-serif;
        font-size: 14px;
        line-height: 1.6;
        color: #333;
    }
    table {
        border-collapse: collapse;
        width: 100%;
        margin: 10px 0;
    }
    th, td {
        border: 1px solid #ddd;
        padding: 8px;
        text-align: left;
    }
    th {
        background-color: #f5f5f5;
        font-weight: bold;
    }
    tr:nth-child(even) {
        background-color: #fafafa;
    }
    code {
        background-color: #f4f4f4;
        padding: 2px 6px;
        border-radius: 3px;
        font-family: "Consolas", "Monaco", monospace;
        font-size: 13px;
    }
    pre {
        background-color: #f4f4f4;
        padding: 10px;
        border-radius: 5px;
        overflow-x: auto;
    }
    pre code {
        background-color: transparent;
        padding: 0;
    }
    /* LaTeX 公式样式 */
    .latex-formula {
        background-color: #f8f9fa;
        padding: 10px 15px;
        border-radius: 5px;
        font-family: "Consolas", "Monaco", monospace;
        font-size: 13px;
        margin: 10px 0;
        border-left: 3px solid #0078d4;
    }
    .latex-inline {
        background-color: #f8f9fa;
        padding: 2px 6px;
        border-radius: 3px;
        font-family: "Consolas", "Monaco", monospace;
        font-size: 13px;
    }
    /* 中文段落首行缩进 */
    .zh-paragraph {
        text-indent: 2em;
    }
    .zh-paragraph p:first-child {
        text-indent: 2em;
    }
    /* 列表嵌套缩进 */
    ul, ol {
        margin-left: 1.5em;
        padding-left: 0.5em;
    }
    ul ul, ol ol, ul ol, ol ul {
        margin-left: 1.2em;
    }
    li {
        margin: 0.2em 0;
    }
    li p {
        text-indent: 0;
    }
</style>
"""


_DEFAULT_MARKDOWN_EXTENSIONS = ("tables", "fenced_code", "nl2br", "sane_lists")


def relocate_markdown_images(text: str, directory: str, names: set[str]) -> str:
    """仅在实际图片目标的源码位置插入目录，保留原有 Markdown 排版和转义。"""
    import re
    from urllib.parse import unquote

    from markdown import Markdown
    from markdown.treeprocessors import Treeprocessor

    # Python-Markdown 不提供源码范围。给内联目标和引用定义的位置临时加标记，
    # 由同一解析器判别哪些标记实际成为 img.src，再对原文做零长度插入。
    offsets: dict[str, int] = {}
    image_offsets: set[int] = set()

    def mark(match: re.Match[str]) -> str:
        marker = f"{directory}-{match.end()}"
        offsets[marker] = match.end()
        return match.group() + marker + "/"

    marked = re.sub(r"\](?:\(\s*|:[ \t]*(?:\r?\n[ \t]*)?)<?", mark, text)
    if not offsets:
        return text

    class CollectImageTargets(Treeprocessor):
        def run(self, root):
            for image in root.iter("img"):
                marker, _, target = image.get("src", "").partition("/")
                path = unquote(target.split("#", 1)[0].split("?", 1)[0]).removeprefix(
                    "./"
                )
                if marker in offsets and path in names:
                    image_offsets.add(offsets[marker])

    parser = Markdown(extensions=list(_DEFAULT_MARKDOWN_EXTENSIONS))
    parser.treeprocessors.register(
        CollectImageTargets(parser), "export_image_targets", -1
    )
    parser.convert(marked)
    result: list[str] = []
    start = 0
    for offset in sorted(image_offsets):
        result.extend((text[start:offset], directory + "/"))
        start = offset
    result.append(text[start:])
    return "".join(result)


def markdown_to_html(
    markdown_text: str,
    *,
    include_style: bool = True,
    extensions: list | None = None,
) -> str:
    """将 Markdown 转换为 HTML

    Args:
        markdown_text: Markdown 格式的文本
        include_style: 是否包含 CSS 样式
        extensions: 自定义扩展列表

    Returns:
        HTML 格式的文本
    """
    if not markdown_text:
        return ""

    # 普通文本/Office 导出也使用 HTML_STYLE，仅在实际解析 Markdown 时加载依赖。
    import markdown

    # 预处理：将 LaTeX 公式转换为 HTML span 标签
    processed_text = _process_latex_formulas(markdown_text)

    # 预处理：处理中文段落缩进
    indent_processor = IndentProcessor()
    processed_text = indent_processor.process_markdown(processed_text)

    # 默认扩展：支持表格等
    if extensions is None:
        extensions = list(_DEFAULT_MARKDOWN_EXTENSIONS)

    try:
        # 转换 Markdown 为 HTML
        html_body = markdown.markdown(
            processed_text,
            extensions=extensions,
        )

        # 组装完整 HTML
        if include_style:
            return f"{HTML_STYLE}<body>{html_body}</body>"
        return html_body

    except Exception as e:
        _logger.warning(f"Markdown 转换失败: {e}")
        # 转换失败时返回原文本（转义 HTML）
        escaped = (
            markdown_text.replace("&", "&amp;")
            .replace("<", "&lt;")
            .replace(">", "&gt;")
            .replace("\n", "<br>")
        )
        if include_style:
            return f"{HTML_STYLE}<body><pre>{escaped}</pre></body>"
        return f"<pre>{escaped}</pre>"


def _process_latex_formulas(text: str) -> str:
    """处理 LaTeX 公式，将其转换为带样式的 HTML

    将 $$...$$ 转换为 <div class="latex-formula">...</div>
    将 $...$ 转换为 <span class="latex-inline">...</span>
    """
    import re

    # 处理块级公式 $$...$$
    # 注意：Markdown 表格中可能包含 $ 符号，需要小心处理
    def replace_block_formula(match):
        formula = match.group(1).strip()
        # 转义 HTML 特殊字符
        formula = (
            formula.replace("&", "&amp;").replace("<", "&lt;").replace(">", "&gt;")
        )
        return f'<div class="latex-formula">{formula}</div>'

    # 处理行内公式 $...$
    # 只匹配非表格行的单行公式
    def replace_inline_formula(match):
        formula = match.group(1).strip()
        # 转义 HTML 特殊字符
        formula = (
            formula.replace("&", "&amp;").replace("<", "&lt;").replace(">", "&gt;")
        )
        return f'<span class="latex-inline">{formula}</span>'

    # 先处理块级公式 $$...$$（多行）
    result = re.sub(r"\$\$(.*?)\$\$", replace_block_formula, text, flags=re.DOTALL)

    # 再处理行内公式 $...$
    # 使用负向前瞻和后顾，避免匹配表格分隔符 |---|
    # 只匹配不包含换行的简单公式
    return re.sub(
        r"(?<![|\\])\$([^\$\n]+?)\$(?![|\\])",
        replace_inline_formula,
        result,
    )


def extract_plain_text(html_text: str) -> str:
    """从 HTML 中提取纯文本

    Args:
        html_text: HTML 格式的文本

    Returns:
        纯文本
    """
    if not html_text:
        return ""

    import re

    # 移除 style 标签
    text = re.sub(r"<style.*?</style>", "", html_text, flags=re.DOTALL | re.IGNORECASE)

    # 将块级元素替换为换行
    text = re.sub(r"<br\s*/?>", "\n", text, flags=re.IGNORECASE)
    text = re.sub(r"</p>", "\n", text, flags=re.IGNORECASE)
    text = re.sub(r"</div>", "\n", text, flags=re.IGNORECASE)
    text = re.sub(r"</tr>", "\n", text, flags=re.IGNORECASE)
    text = re.sub(r"</td>", "\t", text, flags=re.IGNORECASE)
    text = re.sub(r"</th>", "\t", text, flags=re.IGNORECASE)

    # 移除所有 HTML 标签
    text = re.sub(r"<[^>]+>", "", text)

    # 解码 HTML 实体
    text = text.replace("&amp;", "&")
    text = text.replace("&lt;", "<")
    text = text.replace("&gt;", ">")
    text = text.replace("&nbsp;", " ")
    text = text.replace("&quot;", '"')

    # 清理多余空白
    lines = [line.strip() for line in text.split("\n")]
    return "\n".join(line for line in lines if line)
