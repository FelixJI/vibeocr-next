/** OCR 表格剪贴板输入只提供值和几何，目标表格始终拥有自己的锚点和跨度。 */
export interface PasteCell {
  row: number;
  column: number;
  rowspan: number;
  colspan: number;
  text: string;
}

export interface TableCellEdit {
  row: number;
  column: number;
  expectedOldText: string;
  newText: string;
}

export interface PasteRect {
  rowStart: number;
  rowEnd: number;
  columnStart: number;
  columnEnd: number;
}

interface ClipboardGrid {
  rows: number;
  columns: number;
  anchors: Map<number, PasteCell>;
  hasSpans: boolean;
}

type PastePlan =
  | { kind: "text" }
  | { kind: "error"; message: string }
  | { kind: "table"; edits: TableCellEdit[]; singleCell?: true };
const MAX_DIMENSION = 1000;
const MAX_AREA = 10_000;
// Office HTML 包含样式与工作簿元数据，在交给 HTML 解析器前也要限制输入。
const MAX_CLIPBOARD_LENGTH = 1_000_000;
const shapeError = "剪贴板表格与目标选区或合并单元格形状不符。";
const key = (row: number, column: number) => row * MAX_DIMENSION + column;

function checkSize(rows: number, columns: number) {
  if (
    rows > MAX_DIMENSION ||
    columns > MAX_DIMENSION ||
    rows * columns > MAX_AREA
  )
    throw new Error("粘贴范围超过表格预览上限，请缩小范围。");
}

function parseTsv(input: string): string[][] {
  const text = input.replace(/\r\n?/g, "\n");
  const rows: string[][] = [];
  let fields: string[] = [];
  let value = "";
  let quoted = false;
  let closed = false;
  const field = () => {
    fields.push(value);
    checkSize(rows.length + 1, fields.length);
    value = "";
    closed = false;
  };
  for (let i = 0; i < text.length; i++) {
    const ch = text[i]!;
    if (quoted) {
      if (ch !== '"') value += ch;
      else if (text[i + 1] === '"') {
        value += '"';
        i++;
      } else {
        quoted = false;
        closed = true;
      }
    } else if (ch === "\t" || ch === "\n") {
      field();
      if (ch === "\n") {
        rows.push(fields);
        fields = [];
      }
    } else if (closed) throw new Error("剪贴板 TSV 引号格式不完整。");
    else if (ch === '"' && !value) quoted = true;
    else value += ch;
  }
  if (quoted) throw new Error("剪贴板 TSV 引号格式不完整。");
  if (
    fields.length ||
    value ||
    closed ||
    !rows.length ||
    !text.endsWith("\n")
  ) {
    field();
    rows.push(fields);
  }
  if (rows.some((row) => row.length !== rows[0]!.length))
    throw new Error("剪贴板各行列数不一致，请复制一个矩形区域。");
  return rows;
}

function tsvGrid(rows: string[][]): ClipboardGrid {
  const anchors = new Map<number, PasteCell>();
  rows.forEach((fields, row) =>
    fields.forEach((text, column) =>
      anchors.set(key(row, column), {
        row,
        column,
        rowspan: 1,
        colspan: 1,
        text,
      }),
    ),
  );
  return {
    rows: rows.length,
    columns: rows[0]!.length,
    anchors,
    hasSpans: false,
  };
}

function htmlCellText(cell: HTMLTableCellElement): string {
  // 在脱离文档的 template 内提取文本。Word 每个段落是 <p>，Excel 与本应用
  // 用 <br> 表达单元格内换行；不把排版用的 HTML 源码缩进当成单元格内容。
  const read = (node: Node): string => {
    if (node.nodeType === Node.TEXT_NODE) {
      let value = node.nodeValue ?? "";
      if (node.previousSibling?.nodeName === "BR")
        value = value.replace(/^[ \t]*[\r\n]+[ \t]*/, "");
      return value.replace(/[ \t]*[\r\n]+[ \t]*/g, " ");
    }
    if (!(node instanceof Element)) return "";
    const tag = node.localName;
    if (tag === "br") return "\n";
    if (
      ["script", "style", "xml"].includes(tag) ||
      (tag === "o:p" && !node.textContent?.trim())
    )
      return "";
    if (!Array.from(node.children).some((child) => child.matches("p,div")))
      return Array.from(node.childNodes, read).join("");
    const paragraphs: string[] = [];
    let inline = "";
    const flush = () => {
      if (inline.trim() || inline.includes("\n")) paragraphs.push(inline);
      inline = "";
    };
    for (const child of node.childNodes) {
      if (child instanceof Element && child.matches("p,div")) {
        flush();
        paragraphs.push(read(child));
      } else inline += read(child);
    }
    flush();
    return paragraphs.join("\n");
  };
  return read(cell);
}

function htmlGrid(table: HTMLTableElement): ClipboardGrid {
  const rows = Array.from(table.rows);
  if (!rows.length) throw new Error(shapeError);
  if (table.caption?.textContent?.trim())
    throw new Error("粘贴区域含表格标题，请只复制单元格。");
  const anchors = new Map<number, PasteCell>(),
    occupied = new Set<number>();
  let columns = 0;
  rows.forEach((tr, row) => {
    let column = 0;
    for (const td of Array.from(tr.cells)) {
      while (occupied.has(key(row, column)) && column < MAX_DIMENSION) column++;
      const span = (name: "rowspan" | "colspan") => {
        const attr = td.getAttribute(name) ?? "1";
        if (!/^\d+$/.test(attr) || Number(attr) < 1)
          throw new Error(shapeError);
        return Number(attr);
      };
      const rowspan = span("rowspan"),
        colspan = span("colspan");
      columns = Math.max(columns, column + colspan);
      checkSize(rows.length, columns);
      if (row + rowspan > rows.length) throw new Error(shapeError);
      for (let r = row; r < row + rowspan; r++)
        for (let c = column; c < column + colspan; c++) {
          if (occupied.has(key(r, c))) throw new Error(shapeError);
          occupied.add(key(r, c));
        }
      anchors.set(key(row, column), {
        row,
        column,
        rowspan,
        colspan,
        text: htmlCellText(td),
      });
      column += colspan;
    }
  });
  if (!columns) throw new Error(shapeError);
  return { rows: rows.length, columns, anchors, hasSpans: true };
}

function readClipboard(
  html: string,
  text: string,
  selectedRange: boolean,
): ClipboardGrid | undefined {
  const fragment =
    html.match(/<!--StartFragment-->([\s\S]*?)<!--EndFragment-->/i)?.[1] ??
    html;
  const cellFragment = /^\s*<t[dh][\s>]/i.test(fragment);
  const rowFragment = /^\s*<(?:col(?:group)?|tr|tbody|thead|tfoot)[\s>]/i.test(
    fragment,
  );
  const tableMarkup =
    cellFragment || rowFragment || /<table[\s>]/i.test(fragment);
  const looksLikeTsv =
    text.includes("\t") || (selectedRange && /[\r\n]/.test(text));
  if (!tableMarkup && !looksLikeTsv) return;
  if (
    text.length > MAX_CLIPBOARD_LENGTH ||
    (tableMarkup && html.length > MAX_CLIPBOARD_LENGTH)
  )
    throw new Error("剪贴板表格过大，请分段复制。");
  if (!tableMarkup) return tsvGrid(parseTsv(text));
  // template 的内容不会被插入页面，也不会加载剪贴板中的图片与链接。
  const template = document.createElement("template");
  template.innerHTML = cellFragment
    ? "<table><tr>" + fragment + "</tr></table>"
    : rowFragment
      ? "<table>" + fragment + "</table>"
      : fragment;
  if (
    template.content.querySelector(
      "img,svg,canvas,object,embed,iframe,input,textarea,select,video,audio",
    )
  )
    throw new Error("粘贴区域含有图片或嵌入对象，请先转换为文本。");
  const tables = template.content.querySelectorAll("table");
  if (tables.length !== 1) throw new Error("请一次复制一个表格区域。");
  const table = tables[0]!;
  const grid = htmlGrid(table);
  table.remove();
  for (const metadata of template.content.querySelectorAll(
    "style,title,script,xml",
  ))
    metadata.remove();
  if (template.content.textContent?.trim())
    throw new Error("剪贴板还含有表格以外的内容，请仅选中表格区域。");
  // Excel/WPS 同时提供的 UnicodeText 避免 HTML 缩进、NBSP 等展示细节
  // 改写原值；矩阵与 HTML 合并几何一致时才逐坐标取它的精确文本。
  if (text) {
    let fields: string[][] | undefined;
    try {
      fields = parseTsv(text);
    } catch {
      /* Word 等来源可仅由完整 HTML 表格表达。 */
    }
    if (fields) {
      // 个别来源省略末尾空覆盖位。只有每个非空值都能对应同一坐标时接受。
      // 换行缩进、NBSP 等 HTML 排版差异以 TSV 的精确文本为准。
      const displayText = (value: string) => value.replace(/\s+/gu, " ").trim();
      const mismatch =
        "剪贴板的 HTML 与 TSV 范围不一致或文本有冲突，请重新复制表格。";
      for (const cell of grid.anchors.values()) {
        const value = fields[cell.row]?.[cell.column] ?? "";
        if (displayText(value) !== displayText(cell.text))
          throw new Error(mismatch);
        cell.text = value;
      }
      fields.forEach((fieldsRow, r) =>
        fieldsRow.forEach((value, c) => {
          if (value !== "" && !grid.anchors.has(key(r, c)))
            throw new Error(mismatch);
        }),
      );
    }
  }
  return grid;
}

export function prepareTablePaste(
  html: string,
  text: string,
  target: {
    row_count: number;
    column_count: number;
    cells: readonly PasteCell[];
  },
  rect: PasteRect,
  selectedRange: boolean,
): PastePlan {
  try {
    const source = readClipboard(html, text, selectedRange);
    if (!source) return { kind: "text" };
    const { rowStart, columnStart } = rect;
    let rows = source.rows,
      columns = source.columns;
    // 单个值写入所选合并格的锚点；不让一个外来的合并格覆盖多个独立目标格。
    const singleValue = !selectedRange && rows === 1 && columns === 1;
    if (singleValue) {
      rows = rect.rowEnd - rowStart + 1;
      columns = rect.columnEnd - columnStart + 1;
    }
    if (
      (selectedRange &&
        (rows !== rect.rowEnd - rowStart + 1 ||
          columns !== rect.columnEnd - columnStart + 1)) ||
      rowStart + rows > target.row_count ||
      columnStart + columns > target.column_count
    )
      throw new Error(shapeError);
    const destinations = new Map<number, PasteCell>();
    for (const cell of target.cells) {
      if (
        cell.row + cell.rowspan <= rowStart ||
        cell.row >= rowStart + rows ||
        cell.column + cell.colspan <= columnStart ||
        cell.column >= columnStart + columns
      )
        continue;
      if (
        cell.row < rowStart ||
        cell.column < columnStart ||
        cell.row + cell.rowspan > rowStart + rows ||
        cell.column + cell.colspan > columnStart + columns
      )
        throw new Error(shapeError);
      destinations.set(
        key(cell.row - rowStart, cell.column - columnStart),
        cell,
      );
    }
    const edits: TableCellEdit[] = [];
    let textUnits = 0;
    for (let r = 0; r < source.rows; r++)
      for (let c = 0; c < source.columns; c++) {
        const pos = key(r, c),
          incoming = source.anchors.get(pos),
          dest = destinations.get(pos);
        if (!dest) {
          if (
            incoming &&
            (incoming.text !== "" ||
              incoming.rowspan !== 1 ||
              incoming.colspan !== 1)
          )
            throw new Error(
              "粘贴内容落在合并覆盖位或空缺位置，请核对表格结构。",
            );
          continue;
        }
        if (
          !incoming ||
          (!singleValue &&
            source.hasSpans &&
            (incoming.rowspan !== dest.rowspan ||
              incoming.colspan !== dest.colspan))
        )
          throw new Error(shapeError);
        const newText = incoming.text,
          expectedOldText = dest.text;
        if (
          newText === expectedOldText.replace(/\r\n?/g, "\n") ||
          (newText === "'" + expectedOldText.replace(/\r\n?/g, "\n") &&
            /^\s*[=+@-]/.test(expectedOldText))
        )
          continue;
        if (expectedOldText.length > 10000 || newText.length > 10000)
          throw new Error(
            "单元格超过 10000 个 UTF-16 代码单元，请缩短后粘贴。",
          );
        textUnits += newText.length + expectedOldText.length;
        if (edits.length >= 1024 || textUnits > 65536)
          throw new Error("修改超过单次提交上限，请分段粘贴。");
        edits.push({
          row: dest.row,
          column: dest.column,
          expectedOldText,
          newText,
        });
      }
    if (new TextEncoder().encode(JSON.stringify(edits)).length > 65536)
      throw new Error("修改超过单次提交上限，请分段粘贴。");
    const oneAnchor =
      !selectedRange &&
      source.anchors.size === 1 &&
      destinations.size === 1 &&
      edits.length === 1 &&
      rows === rect.rowEnd - rowStart + 1 &&
      columns === rect.columnEnd - columnStart + 1;
    return oneAnchor
      ? { kind: "table", edits, singleCell: true }
      : { kind: "table", edits };
  } catch (error) {
    return {
      kind: "error",
      message: error instanceof Error ? error.message : shapeError,
    };
  }
}
