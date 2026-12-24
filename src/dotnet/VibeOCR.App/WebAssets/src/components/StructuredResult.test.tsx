import {
  cleanup,
  fireEvent,
  render,
  screen,
  waitFor,
} from "@testing-library/react";
import { afterEach, expect, it, vi } from "vitest";
import { StructuredResult } from "./StructuredResult";
import { projectStructuredResult } from "./structuredResultModel";

afterEach(cleanup);

const singleTable = (text: string) => ({
  type: "table",
  table: {
    schema_version: 1,
    row_count: 1,
    column_count: 1,
    cells: [{ row: 0, column: 0, rowspan: 1, colspan: 1, text }],
  },
});

it("renders canonical merged cells and preserves raw LaTeX on render failure", () => {
  render(
    <StructuredResult
      source={JSON.stringify([
        {
          type: "table",
          table: {
            schema_version: 1,
            row_count: 2,
            column_count: 2,
            cells: [
              {
                row: 0,
                column: 0,
                rowspan: 2,
                colspan: 1,
                text: "中文",
                is_header: true,
              },
              { row: 0, column: 1, rowspan: 1, colspan: 1, text: "=2+2" },
              { row: 1, column: 1, rowspan: 1, colspan: 1, text: "下行" },
            ],
          },
        },
        { type: "formula", text: "\\invalidcommand{x}" },
      ])}
      onCopy={vi.fn(async () => true)}
    />,
  );
  expect(screen.getByRole("columnheader", { name: "中文" })).toHaveAttribute(
    "rowspan",
    "2",
  );
  expect(screen.getByRole("cell", { name: "=2+2" })).toHaveTextContent("=2+2");
  expect(screen.getAllByText("\\invalidcommand{x}").length).toBeGreaterThan(0);
  expect(
    screen.getByText("公式无法渲染，原始 LaTeX 仍可复制。"),
  ).toBeInTheDocument();
});

it("uses mapped column proportions from merged and single cells only when every boundary is known", () => {
  const table = {
    schema_version: 1,
    coordinate_space: "pixel",
    row_count: 2,
    column_count: 3,
    cells: [
      {
        row: 0,
        column: 0,
        rowspan: 1,
        colspan: 2,
        text: "合并表头",
        bbox: [10, 0, 70, 10],
      },
      {
        row: 0,
        column: 2,
        rowspan: 2,
        colspan: 1,
        text: "末列",
        bbox: [70, 0, 110, 20],
      },
      {
        row: 1,
        column: 1,
        rowspan: 1,
        colspan: 1,
        text: "次列",
        bbox: [30, 10, 70, 20],
      },
    ],
  };
  const content = (cells: typeof table.cells, space = "pixel") => (
    <StructuredResult
      source={JSON.stringify([
        { type: "table", table: { ...table, cells, coordinate_space: space } },
      ])}
      onCopy={vi.fn()}
    />
  );
  const view = render(content(table.cells));
  expect(
    Array.from(document.querySelectorAll("col"), (col) => col.style.width),
  ).toEqual(["20%", "40%", "40%"]);
  expect(screen.getByRole("cell", { name: "合并表头" })).toHaveAttribute(
    "colspan",
    "2",
  );
  view.rerender(content(table.cells.slice(0, 2)));
  expect(document.querySelector("colgroup")).toBeNull();
  view.rerender(content(table.cells, "unknown"));
  expect(document.querySelector("colgroup")).toBeNull();
  view.rerender(
    content([
      ...table.cells.slice(0, 2),
      { ...table.cells[2]!, bbox: [80, 10, 95, 20] },
    ]),
  );
  expect(document.querySelector("colgroup")).toBeNull();
});

it("enforces the edit length in UTF-16 units while keeping oversized cells copyable", async () => {
  const onUpdate = vi.fn(async () => true);
  const onCopyCells = vi.fn(async () => true);
  const limit = "😀".repeat(5000);
  const source = {
    ...singleTable(""),
    table: {
      schema_version: 1,
      row_count: 1,
      column_count: 2,
      cells: [
        { row: 0, column: 0, rowspan: 1, colspan: 1, text: limit },
        { row: 0, column: 1, rowspan: 1, colspan: 1, text: limit + "X" },
      ],
    },
  };
  render(
    <StructuredResult
      source={JSON.stringify([source])}
      onCopy={vi.fn()}
      onCopyCells={onCopyCells}
      onUpdateTableCell={onUpdate}
    />,
  );
  const [editable, readOnly] = screen.getAllByRole("cell");
  expect(screen.getByRole("note")).toHaveTextContent("10000");
  fireEvent.dblClick(readOnly!);
  fireEvent.keyDown(readOnly!, { key: "F2" });
  expect(screen.queryByRole("textbox")).toBeNull();
  fireEvent.click(readOnly!);
  fireEvent.click(screen.getByRole("button", { name: "复制所选单元格" }));
  expect(onCopyCells).toHaveBeenCalledWith(0, 0, 0, 1, 1);

  fireEvent.dblClick(editable!);
  const editor = screen.getByRole("textbox");
  fireEvent.change(editor, { target: { value: limit + "Y" } });
  expect(editor).toHaveValue(limit + "Y");
  expect(screen.getByRole("alert")).toHaveTextContent("10001");
  expect(screen.getByRole("button", { name: "保存" })).toBeDisabled();
  fireEvent.keyDown(editor, { key: "Enter", ctrlKey: true });
  expect(onUpdate).not.toHaveBeenCalled();
  fireEvent.change(editor, { target: { value: "" } });
  fireEvent.keyDown(editor, { key: "Enter", ctrlKey: true });
  await waitFor(() =>
    expect(onUpdate).toHaveBeenCalledWith(0, 0, 0, limit, ""),
  );
});

it("keeps blocks past the host index limit readable while the last supported block stays editable", () => {
  render(
    <StructuredResult
      source={JSON.stringify([
        ...Array(4095).fill(null),
        singleTable("末个可编辑块"),
        singleTable("超限块"),
      ])}
      onCopy={vi.fn()}
      onUpdateTableCell={vi.fn()}
    />,
  );
  // 仅传入整表复制能力，始终不展示单元格复制入口。
  fireEvent.click(screen.getByRole("cell", { name: "末个可编辑块" }));
  expect(screen.queryByRole("button", { name: "复制所选单元格" })).toBeNull();
  const readOnly = screen.getByRole("cell", { name: "超限块" });
  fireEvent.dblClick(readOnly);
  fireEvent.keyDown(readOnly, { key: "F2" });
  expect(screen.queryByRole("textbox")).toBeNull();
  expect(screen.getByRole("note")).toHaveTextContent("4096");
  expect(
    screen.getAllByRole("button", { name: "复制表格 HTML / TSV" }),
  ).toHaveLength(1);
  fireEvent.dblClick(screen.getByRole("cell", { name: "末个可编辑块" }));
  expect(screen.getByRole("textbox")).toHaveValue("末个可编辑块");
});

it("opens a decoded Office cell draft on single-edit hosts and rejects a larger footprint even with one change", async () => {
  const onUpdate = vi.fn(async () => true);
  const source = singleTable("原值");
  source.table.column_count = 2;
  source.table.cells.push({
    row: 0,
    column: 1,
    rowspan: 1,
    colspan: 1,
    text: "末",
  });
  render(
    <StructuredResult
      source={JSON.stringify([source])}
      onCopy={vi.fn()}
      onUpdateTableCell={onUpdate}
    />,
  );
  const first = screen.getByRole("cell", { name: "原值" });
  const paste = (html: string, plain: string) =>
    fireEvent.paste(first, {
      clipboardData: {
        types: ["text/html", "text/plain"],
        getData: (type: string) => (type === "text/html" ? html : plain),
      },
    });
  paste("<td>修正<br>次行</td>", '"修正\n次行"\r\n');
  const editor = screen.getByRole("textbox", { name: "编辑第 1 行第 1 列" });
  expect(editor).toHaveValue("修正\n次行");
  expect(onUpdate).not.toHaveBeenCalled();
  fireEvent.click(screen.getByRole("button", { name: "保存" }));
  await waitFor(() =>
    expect(onUpdate).toHaveBeenCalledWith(0, 0, 0, "原值", "修正\n次行"),
  );
  await waitFor(() => expect(screen.queryByRole("textbox")).toBeNull());
  paste("<tr><td>修正</td><td>末</td></tr>", "修正\t末\r\n");
  expect(screen.getByRole("alert")).toHaveTextContent("范围编辑");
  expect(screen.queryByRole("textbox")).toBeNull();
  expect(onUpdate).toHaveBeenCalledTimes(1);
});

it("copies tables and formulas through host block indexes in mixed blocks", async () => {
  // 混排：text(0)、formula(1)、table(2)、image(3)。表格/公式动作必须
  // 提交宿主原始数组下标，不得用显示序号漂移。
  const onCopy = vi.fn(async () => true);
  render(
    <StructuredResult
      source={JSON.stringify([
        { type: "text", text: "前置文本块" },
        { type: "formula", text: "a^2+b^2=c^2" },
        singleTable("数值"),
        { type: "text", text: "后置文本块" },
      ])}
      onCopy={onCopy}
    />,
  );
  expect(screen.getByText("前置文本块")).toBeInTheDocument();
  expect(screen.getByText("后置文本块")).toBeInTheDocument();
  expect(screen.getByText("表格 1")).toBeInTheDocument();

  await fireEvent.click(
    screen.getByRole("button", { name: "复制表格 HTML / TSV" }),
  );
  expect(onCopy).toHaveBeenLastCalledWith(2, "table");

  await fireEvent.click(screen.getByRole("button", { name: "复制 LaTeX" }));
  expect(onCopy).toHaveBeenLastCalledWith(1, "latex");
});

it("keeps an error state when the native copy fails", async () => {
  render(
    <StructuredResult
      source={JSON.stringify([{ type: "formula", text: "x+y" }])}
      onCopy={vi.fn(async () => false)}
    />,
  );

  await fireEvent.click(screen.getByRole("button", { name: "复制 LaTeX" }));

  await waitFor(() => expect(screen.getByText(/复制失败/)).toBeInTheDocument());
});

it("remounts per result so a stale cell selection cannot leak across results", async () => {
  const { rerender } = render(
    <StructuredResult
      key="first"
      source={JSON.stringify([singleTable("甲")])}
      onCopy={vi.fn(async () => true)}
      onCopyCells={vi.fn(async () => true)}
    />,
  );
  await fireEvent.click(screen.getByRole("cell", { name: "甲" }));
  expect(screen.getByRole("cell", { name: "甲" })).toHaveClass("cell-selected");

  // 换结果：调用方以资源 URL 为 key remount，选区复位。
  rerender(
    <StructuredResult
      key="second"
      source={JSON.stringify([singleTable("乙")])}
      onCopy={vi.fn(async () => true)}
      onCopyCells={vi.fn(async () => true)}
    />,
  );
  expect(screen.getByRole("cell", { name: "乙" })).not.toHaveClass(
    "cell-selected",
  );
});

it("keeps image/chart content while hiding retired seal history", () => {
  // 生产管线对 image/chart/seal 同时产出 text 与 image（图表内容、图片
  // 说明、印章文字）：预览资产失效时识别文本也不得丢失。
  render(
    <StructuredResult
      source={JSON.stringify([
        {
          type: "image",
          text: "图片说明文字",
          image: {
            resource: {
              url: "https://resource.vibeocr/image",
              mediaType: "image/png",
            },
          },
        },
        {
          type: "chart",
          text: "图表内容摘要",
          image: {
            resource: {
              url: "https://resource.vibeocr/chart",
              mediaType: "image/png",
            },
          },
        },
        {
          type: "seal",
          text: "印章文字",
          image: { available: false, reason: "资产已过期" },
        },
      ])}
      onCopy={vi.fn(async () => true)}
    />,
  );
  expect(screen.getByText("图片说明文字")).toBeInTheDocument();
  expect(screen.getByText("图表内容摘要")).toBeInTheDocument();
  expect(screen.queryByText("印章文字")).not.toBeInTheDocument();
  expect(screen.queryByText("图片不可用：资产已过期")).not.toBeInTheDocument();
});

it.each(["image", "chart"])(
  "keeps %s text when no image descriptor is provided",
  (type) => {
    render(
      <StructuredResult
        source={JSON.stringify([
          { type, text: "无预览的识别文字", img_path: "figure.png" },
        ])}
        onCopy={vi.fn(async () => true)}
      />,
    );
    expect(screen.getByText("无预览的识别文字")).toBeInTheDocument();
    expect(screen.queryByRole("img")).not.toBeInTheDocument();
  },
);

it("previews chart assets without retired seal assets", () => {
  render(
    <StructuredResult
      source={JSON.stringify([
        {
          type: "chart",
          image: {
            resource: {
              url: "https://resource.vibeocr/chart",
              mediaType: "image/png",
            },
          },
        },
        { type: "SEAL", image: { available: false, reason: "资产已过期" } },
        { type: "retired" },
      ])}
      onCopy={vi.fn(async () => true)}
    />,
  );
  expect(screen.getByRole("img", { name: "文档图像区块" })).toHaveAttribute(
    "src",
    "https://resource.vibeocr/chart",
  );
  expect(screen.queryByText("图片不可用：资产已过期")).not.toBeInTheDocument();
});

it("bounds sparse oversized tables to a note without clipboard copy", () => {
  // 101×101=10201 格仅 1 个单元格：刚超过 10000 格上限的合法稀疏输入。
  // 宿主对超限网格拒绝剪贴板构建（旧实现会物化整表矩阵冻结 UI），前端
  // 必须同步降级：不物化网格、不提供整表/范围复制，明确引导导出替代。
  const onCopy = vi.fn(async () => true);
  render(
    <StructuredResult
      source={JSON.stringify([
        { type: "text", text: "前置文本块" },
        {
          type: "table",
          table: {
            schema_version: 1,
            row_count: 101,
            column_count: 101,
            cells: [
              {
                row: 0,
                column: 0,
                rowspan: 1,
                colspan: 1,
                text: "唯一值",
                is_header: true,
              },
            ],
          },
        },
      ])}
      onCopy={onCopy}
      onCopyCells={vi.fn(async () => true)}
    />,
  );
  expect(screen.getByRole("region", { name: "表格 1" })).toBeInTheDocument();
  expect(document.querySelector(".structured-table-scroll table")).toBeNull();
  expect(
    screen.getByText(
      "表格较大（超过 10000 格），暂不支持预览与剪贴板复制，请使用导出获取完整内容。",
    ),
  ).toBeInTheDocument();
  // 降级态不展示范围选择提示与不可用交互，也不再引导整表复制。
  expect(screen.queryByText(/拖选或方向键/)).not.toBeInTheDocument();
  expect(
    screen.queryByRole("button", { name: "复制所选单元格" }),
  ).not.toBeInTheDocument();
  expect(
    screen.queryByRole("button", { name: "复制表格 HTML / TSV" }),
  ).not.toBeInTheDocument();
  expect(onCopy).not.toHaveBeenCalled();
});

it("keeps export guidance for valid narrow tables beyond the desktop dimension limit", () => {
  const source = singleTable("首格");
  source.table.column_count = 1001;
  render(
    <StructuredResult source={JSON.stringify([source])} onCopy={vi.fn()} />,
  );
  expect(screen.getByRole("note")).toHaveTextContent("超过 1000 行或 1000 列");
  expect(screen.queryByRole("table")).toBeNull();
});

it("renders tables within the grid area limit", () => {
  // 边界内（100×100=10000 格）仍完整物化网格，不提前降级。
  const cells = Array.from({ length: 100 }, (_, row) =>
    Array.from({ length: 100 }, (_, column) => ({
      row,
      column,
      rowspan: 1,
      colspan: 1,
      text: `${row}-${column}`,
    })),
  ).flat();
  render(
    <StructuredResult
      source={JSON.stringify([
        {
          type: "table",
          table: {
            schema_version: 1,
            row_count: 100,
            column_count: 100,
            cells,
          },
        },
      ])}
      onCopy={vi.fn(async () => true)}
    />,
  );
  expect(document.querySelectorAll(".structured-table-scroll td").length).toBe(
    10000,
  );
  expect(screen.queryByText(/表格较大/)).not.toBeInTheDocument();
  // 恰在上限内的表格仍提供整表剪贴板复制。
  expect(
    screen.getByRole("button", { name: "复制表格 HTML / TSV" }),
  ).toBeInTheDocument();
});

it("skips million-cell grids for 1000×1000 sparse tables", () => {
  // 1000×1000 少 cells：协议允许的极端稀疏表也不得物化百万格 DOM，
  // 也不得引导宿主物化超限剪贴板负载。
  render(
    <StructuredResult
      source={JSON.stringify([
        {
          type: "table",
          table: {
            schema_version: 1,
            row_count: 1000,
            column_count: 1000,
            cells: [
              { row: 0, column: 0, rowspan: 1, colspan: 1, text: "唯一值" },
            ],
          },
        },
      ])}
      onCopy={vi.fn(async () => true)}
    />,
  );
  expect(document.querySelector(".structured-table-scroll table")).toBeNull();
  expect(document.querySelectorAll("tr").length).toBe(0);
  expect(screen.getByText(/表格较大/)).toBeInTheDocument();
  expect(
    screen.queryByRole("button", { name: "复制表格 HTML / TSV" }),
  ).not.toBeInTheDocument();
});

it("keeps native Enter newline and double-click selection inside the line editor", async () => {
  // 每行模式下 LineEditor 嵌套在带触发器的 <li> 内：编辑框内的默认
  // 行为（Enter 换行、双击选词）不得被父级行触发器 preventDefault 取消。
  const onUpdateLine = vi.fn(async () => true);
  render(
    <StructuredResult
      source={JSON.stringify([
        linesBlock([{ text: "普通行文本", score: 0.9, bbox: null }]),
      ])}
      mode="line"
      onCopy={vi.fn(async () => true)}
      onUpdateLine={onUpdateLine}
    />,
  );
  const line = document.querySelector(".result-lines-list .result-line");
  if (!line) throw new Error("result line is missing");
  await fireEvent.dblClick(line);
  const editor = screen.getByRole("textbox", { name: "编辑第 1 行" });
  const defaults: Array<[string, boolean]> = [];
  const record = (event: Event) =>
    defaults.push([event.type, event.defaultPrevented]);
  document.addEventListener("keydown", record);
  document.addEventListener("dblclick", record);
  editor.focus();
  await fireEvent.keyDown(editor, { key: "Enter" });
  await fireEvent.dblClick(editor);
  document.removeEventListener("keydown", record);
  document.removeEventListener("dblclick", record);
  expect(defaults).toEqual([
    ["keydown", false],
    ["dblclick", false],
  ]);
  // Enter 只进入草稿：编辑器保持打开且未触发行激活或提交。
  expect(
    screen.getByRole("textbox", { name: "编辑第 1 行" }),
  ).toBeInTheDocument();
  expect(onUpdateLine).not.toHaveBeenCalled();
});

it("orders table cells by column and ignores malformed cell entries", () => {
  render(
    <StructuredResult
      source={JSON.stringify([
        {
          type: "table",
          table: {
            schema_version: 1,
            row_count: 1,
            column_count: 2,
            cells: [
              null,
              { row: 0, column: 1, rowspan: 1, colspan: 1, text: "right" },
              { row: 0, column: 0, rowspan: 1, colspan: 1, text: "left" },
            ],
          },
        },
      ])}
      onCopy={vi.fn(async () => true)}
    />,
  );
  expect(screen.getAllByRole("cell").map((cell) => cell.textContent)).toEqual([
    "left",
    "right",
  ]);
});

const linesBlock = (lines: unknown[], modes?: Record<string, string>) => ({
  type: "lines",
  schema_version: 1,
  lines,
  ...(modes ? { modes } : {}),
});

const fixtureModes: Record<string, string> = {
  raw: "第一段第一行\n第一段第二行\n第二段首行",
  line: "第一段第一行\n第一段第二行\n第二段首行",
  merged: "第一段第一行第一段第二行第二段首行",
  smart: "第一段第一行第一段第二行\n\n第二段首行",
};

const fixtureLines = [
  { text: "第一段第一行", score: 0.95, bbox: [10, 10, 200, 30] },
  { text: "第一段第二行", score: 0.62, bbox: [10, 34, 200, 54] },
  { text: "第二段首行", score: null, bbox: [10, 140, 200, 160] },
];

it("displays host-authored mode text and low-confidence marks", () => {
  const source = JSON.stringify([linesBlock(fixtureLines, fixtureModes)]);
  // 页级模式信息与可用性由同一解析派生（工具栏据此禁用缺失模式）。
  const info = projectStructuredResult(source).linesInfo;
  expect(info.hasLines).toBe(true);
  expect(info.modes).toEqual(fixtureModes);

  const { rerender } = render(
    <StructuredResult
      source={source}
      mode="smart"
      onCopy={vi.fn(async () => true)}
    />,
  );
  // 智能分段：直接展示宿主权威 modes.smart，Web 不重复拼接。
  expect(document.querySelector(".result-document")?.textContent).toBe(
    fixtureModes.smart,
  );
  expect(screen.getByText(/共 3 行，低置信（<80%）1 个/)).toBeInTheDocument();

  // 每行模式：逐行展示低置信标记（score<0.8）与 unknown（不标记）。
  rerender(
    <StructuredResult
      source={source}
      mode="line"
      onCopy={vi.fn(async () => true)}
    />,
  );
  const items = document.querySelectorAll(".result-lines-list .result-line");
  expect(items.length).toBe(3);
  expect(items[1]!).toHaveClass("line-low-confidence");
  expect(items[1]!).toHaveAttribute("title", "置信度: 62.0%");
  expect(items[2]!).not.toHaveClass("line-low-confidence");
  expect(items[2]!).toHaveAttribute("title", "置信度: 无置信度");
});

it("falls back to basic per-line rendering when host modes are missing", () => {
  // 宿主未发布 modes：缺失模式被页级禁用；组件只保留基础逐行内容，
  // 不实现拼接算法。
  render(
    <StructuredResult
      source={JSON.stringify([linesBlock(fixtureLines)])}
      mode="smart"
      onCopy={vi.fn(async () => true)}
    />,
  );
  const items = document.querySelectorAll(".result-lines-list .result-line");
  expect(items.length).toBe(3);
  expect(items[0]!).toHaveTextContent("第一段第一行");
});

it("悬停结果行上报行下标，左侧图上行框下标回传时同步加亮", () => {
  const onHoverLine = vi.fn();
  const { rerender } = render(
    <StructuredResult
      source={JSON.stringify([linesBlock(fixtureLines)])}
      mode="line"
      onCopy={vi.fn(async () => true)}
      onHoverLine={onHoverLine}
    />,
  );
  const items = document.querySelectorAll(".result-lines-list .result-line");
  // 结果行悬停 → 上报宿主行下标（左侧图上行框同步加亮）。
  fireEvent.mouseEnter(items[1]!);
  expect(onHoverLine).toHaveBeenCalledWith(1);
  fireEvent.mouseLeave(items[1]!);
  expect(onHoverLine).toHaveBeenCalledWith(undefined);
  // 左侧图上悬停回传的 highlightLineIndex 同步加亮结果行。
  rerender(
    <StructuredResult
      source={JSON.stringify([linesBlock(fixtureLines)])}
      mode="line"
      onCopy={vi.fn(async () => true)}
      onHoverLine={onHoverLine}
      highlightLineIndex={1}
    />,
  );
  const highlighted = document.querySelectorAll(
    ".result-lines-list .result-line",
  );
  expect(highlighted[1]!).toHaveClass("line-hovered");
  expect(highlighted[0]!).not.toHaveClass("line-hovered");
  expect(highlighted[2]!).not.toHaveClass("line-hovered");
});

it("raw 模式：原文整段保留，可精确映射的行可双向悬停高亮", () => {
  const onHoverLine = vi.fn();
  const raw = "引导语\n第一段第一行\n第一段第二行\n\n第二段首行";
  const source = JSON.stringify([
    linesBlock(fixtureLines, { ...fixtureModes, raw }),
  ]);
  const { rerender } = render(
    <StructuredResult
      source={source}
      mode="raw"
      onCopy={vi.fn(async () => true)}
      onHoverLine={onHoverLine}
    />,
  );
  // 原文完全保留：分隔/空白/引导语均为原文字节，不规范化。
  const pre = document.querySelector(".result-document")!;
  expect(pre.textContent).toBe(raw);
  // 结果侧悬停 → 上报宿主行下标（左侧图上行框同步加亮）。
  fireEvent.mouseEnter(screen.getByText("第一段第二行"));
  expect(onHoverLine).toHaveBeenCalledWith(1);
  fireEvent.mouseLeave(screen.getByText("第一段第二行"));
  expect(onHoverLine).toHaveBeenCalledWith(undefined);
  // 引导语/空白分隔是不可映射的纯文本节点：只有三行映射为可悬停 span。
  expect(document.querySelectorAll(".result-raw-line")).toHaveLength(3);
  // 左侧图上悬停回传的 highlightLineIndex 同步加亮对应片段。
  rerender(
    <StructuredResult
      source={source}
      mode="raw"
      onCopy={vi.fn(async () => true)}
      onHoverLine={onHoverLine}
      highlightLineIndex={2}
    />,
  );
  const highlighted = document.querySelector(".result-raw-line.line-hovered")!;
  expect(highlighted.textContent).toBe("第二段首行");
  // 无法映射的下标不误亮任何片段。
  rerender(
    <StructuredResult
      source={source}
      mode="raw"
      onCopy={vi.fn(async () => true)}
      onHoverLine={onHoverLine}
      highlightLineIndex={9}
    />,
  );
  expect(
    document.querySelectorAll(".result-raw-line.line-hovered"),
  ).toHaveLength(0);
});

it("重复行文本按出现顺序映射：高亮第二个重复行命中第二次出现", () => {
  const lines = [
    { text: "重复行", score: 0.9, bbox: [0, 0, 100, 20] },
    { text: "间隔", score: 0.9, bbox: [0, 30, 100, 50] },
    { text: "重复行", score: 0.9, bbox: [0, 60, 100, 80] },
  ];
  const raw = "重复行\n间隔\n重复行";
  const source = JSON.stringify([linesBlock(lines, { raw })]);
  const onHoverLine = vi.fn();
  const { rerender } = render(
    <StructuredResult
      source={source}
      mode="raw"
      onCopy={vi.fn(async () => true)}
      onHoverLine={onHoverLine}
    />,
  );
  expect(document.querySelector(".result-document")!.textContent).toBe(raw);
  // 第二个重复行（index=2）映射到第二次出现，而非第一次。
  rerender(
    <StructuredResult
      source={source}
      mode="raw"
      onCopy={vi.fn(async () => true)}
      onHoverLine={onHoverLine}
      highlightLineIndex={2}
    />,
  );
  const spans = document.querySelectorAll(".result-raw-line");
  expect(spans).toHaveLength(3);
  expect(spans[2]!.classList).toContain("line-hovered");
  expect(spans[0]!.classList).not.toContain("line-hovered");
  fireEvent.mouseEnter(spans[2]!);
  expect(onHoverLine).toHaveBeenCalledWith(2);
});

it("merged/smart 模式文本只做完整行映射，拼接/改写的行不误亮", () => {
  // smart 把两行拼接成段：非完整行（'第一段第一行' 只是首段子串）
  // 不再映射；仍是独立整行的 '第二段首行' 可唯一锚定。
  const source = JSON.stringify([linesBlock(fixtureLines, fixtureModes)]);
  const { rerender } = render(
    <StructuredResult
      source={source}
      mode="smart"
      onCopy={vi.fn(async () => true)}
      onHoverLine={vi.fn()}
      highlightLineIndex={0}
    />,
  );
  expect(
    document.querySelectorAll(".result-raw-line.line-hovered"),
  ).toHaveLength(0);
  rerender(
    <StructuredResult
      source={source}
      mode="smart"
      onCopy={vi.fn(async () => true)}
      onHoverLine={vi.fn()}
      highlightLineIndex={2}
    />,
  );
  expect(
    document.querySelector(".result-raw-line.line-hovered")!.textContent,
  ).toBe("第二段首行");
  // merged 整体拼接为一段：无完整行可映射，原文保留且不高亮。
  rerender(
    <StructuredResult
      source={source}
      mode="merged"
      onCopy={vi.fn(async () => true)}
      onHoverLine={vi.fn()}
      highlightLineIndex={1}
    />,
  );
  expect(document.querySelectorAll(".result-raw-line")).toHaveLength(0);
  expect(document.querySelector(".result-document")!.textContent).toBe(
    fixtureModes.merged,
  );
  // 宿主改写后的行（原文中找不到完整行）同样不映射、不误亮。
  const rewritten = {
    ...fixtureModes,
    merged: "宿主改写后的段落，与行文本不同",
  };
  rerender(
    <StructuredResult
      source={JSON.stringify([linesBlock(fixtureLines, rewritten)])}
      mode="merged"
      onCopy={vi.fn(async () => true)}
      onHoverLine={vi.fn()}
      highlightLineIndex={1}
    />,
  );
  expect(document.querySelectorAll(".result-raw-line")).toHaveLength(0);
  expect(document.querySelector(".result-document")!.textContent).toBe(
    rewritten.merged,
  );
});

it("重排+子串：短行不得绑进其他行的子串，按完整行唯一锚点映射", () => {
  // 宿主允许 raw 与 bbox 排序后的 lines 顺序不同（raw='123\n1'，
  // lines=['1','123']）：旧逐行 indexOf 会把 '1' 错绑到首行 '123' 内部。
  const lines = [
    { text: "1", score: 0.9, bbox: [0, 100, 50, 120] },
    { text: "123", score: 0.9, bbox: [0, 0, 150, 30] },
  ];
  const raw = "123\n1";
  const source = JSON.stringify([linesBlock(lines, { raw })]);
  const onHoverLine = vi.fn();
  const { rerender } = render(
    <StructuredResult
      source={source}
      mode="raw"
      onCopy={vi.fn(async () => true)}
      onHoverLine={onHoverLine}
    />,
  );
  // 原文完全保留，且完整行各自成段：'123' 与 '1' 都是独立 span。
  expect(document.querySelector(".result-document")!.textContent).toBe(raw);
  const spans = document.querySelectorAll(".result-raw-line");
  expect(spans).toHaveLength(2);
  expect(spans[0]!.textContent).toBe("123");
  expect(spans[1]!.textContent).toBe("1");
  // 高亮行下标 0（'1'）命中末段，而非首行 '123' 内部。
  rerender(
    <StructuredResult
      source={source}
      mode="raw"
      onCopy={vi.fn(async () => true)}
      onHoverLine={onHoverLine}
      highlightLineIndex={0}
    />,
  );
  expect(
    document.querySelector(".result-raw-line.line-hovered")!.textContent,
  ).toBe("1");
  fireEvent.mouseEnter(spans[0]!);
  expect(onHoverLine).toHaveBeenCalledWith(1);
});

it("重复行歧义：非同序且文本重复时保留原文不高亮，不猜顺序", () => {
  // lines=['1','x','1'] 而 raw='1\n1\nx'（宿主重排）：'1' 的两次出现
  // 无法证明对应关系；'x' 唯一可锚定，重复文本不高亮不误亮。
  const lines = [
    { text: "1", score: 0.9, bbox: [0, 0, 50, 20] },
    { text: "x", score: 0.9, bbox: [0, 30, 50, 50] },
    { text: "1", score: 0.9, bbox: [0, 60, 50, 80] },
  ];
  const raw = "1\n1\nx";
  const source = JSON.stringify([linesBlock(lines, { raw })]);
  const { rerender } = render(
    <StructuredResult
      source={source}
      mode="raw"
      onCopy={vi.fn(async () => true)}
      onHoverLine={vi.fn()}
    />,
  );
  expect(document.querySelector(".result-document")!.textContent).toBe(raw);
  // 仅唯一文本 'x' 映射；重复 '1' 保留纯文本。
  const spans = document.querySelectorAll(".result-raw-line");
  expect(spans).toHaveLength(1);
  expect(spans[0]!.textContent).toBe("x");
  for (const index of [0, 2]) {
    rerender(
      <StructuredResult
        source={source}
        mode="raw"
        onCopy={vi.fn(async () => true)}
        onHoverLine={vi.fn()}
        highlightLineIndex={index}
      />,
    );
    expect(
      document.querySelectorAll(".result-raw-line.line-hovered"),
    ).toHaveLength(0);
  }
});

it("CRLF 原文完整行匹配：同序/异序均不因行尾 \r 阻断，拼接原文不变", () => {
  // Windows 原文行含 \r：匹配键忽略行尾 \r，输出片段保留原字节。
  const lines = [
    { text: "甲行", score: 0.9, bbox: [0, 0, 100, 20] },
    { text: "乙行", score: 0.9, bbox: [0, 30, 100, 50] },
  ];
  const raw = "甲行\r\n乙行";
  const source = JSON.stringify([linesBlock(lines, { raw })]);
  const { rerender } = render(
    <StructuredResult
      source={source}
      mode="raw"
      onCopy={vi.fn(async () => true)}
      onHoverLine={vi.fn()}
      highlightLineIndex={1}
    />,
  );
  // 原文逐字节保留（含 \r），同序 CRLF 两行均可映射，高亮命中第二行。
  const pre = document.querySelector(".result-document")!;
  expect(pre.textContent).toBe(raw);
  const spans = document.querySelectorAll(".result-raw-line");
  expect(spans).toHaveLength(2);
  expect(spans[1]!.classList).toContain("line-hovered");
  // 异序（bbox 排序后 lines 顺序与原文不同）：唯一完整行锚点仍可绑定。
  const reordered = [lines[1]!, lines[0]!];
  rerender(
    <StructuredResult
      source={JSON.stringify([linesBlock(reordered, { raw })])}
      mode="raw"
      onCopy={vi.fn(async () => true)}
      onHoverLine={vi.fn()}
      highlightLineIndex={0}
    />,
  );
  expect(document.querySelector(".result-document")!.textContent).toBe(raw);
  const flipped = document.querySelectorAll(".result-raw-line");
  expect(flipped).toHaveLength(2);
  // 宿主行 0（乙行）→ 原文第二行片段加亮。
  expect(flipped[1]!.classList).toContain("line-hovered");
  expect(flipped[0]!.classList).not.toContain("line-hovered");
});

it("edits a line in place via double-click or Enter through the host handler", async () => {
  const onUpdateLine = vi.fn(async () => true);
  render(
    <StructuredResult
      source={JSON.stringify([
        linesBlock([{ text: "旧行文本", score: 0.9, bbox: null }]),
      ])}
      mode="line"
      onCopy={vi.fn(async () => true)}
      onUpdateLine={onUpdateLine}
    />,
  );
  const line = document.querySelector(".result-lines-list .result-line");
  if (!line) throw new Error("result line is missing");
  expect(screen.getByText("双击或 Enter 编辑")).toBeInTheDocument();

  await fireEvent.dblClick(line);
  const editor = screen.getByRole("textbox", { name: "编辑第 1 行" });
  await fireEvent.change(editor, { target: { value: "新行文本" } });
  await fireEvent.click(screen.getByRole("button", { name: "保存" }));
  expect(onUpdateLine).toHaveBeenCalledWith(0, "旧行文本", "新行文本", "save");
  await waitFor(() =>
    expect(
      screen.queryByRole("textbox", { name: "编辑第 1 行" }),
    ).not.toBeInTheDocument(),
  );

  // 键盘路径：聚焦后 Enter 开始编辑，Escape 取消。
  await fireEvent.keyDown(line, { key: "Enter" });
  const reopened = screen.getByRole("textbox", { name: "编辑第 1 行" });
  await fireEvent.keyDown(reopened, {
    key: "Escape",
  });
  expect(
    screen.queryByRole("textbox", { name: "编辑第 1 行" }),
  ).not.toBeInTheDocument();
});

it("在默认原文中双击映射行并保存到对应宿主行", async () => {
  const onUpdateLine = vi.fn(async () => true);
  render(
    <StructuredResult
      source={JSON.stringify([
        linesBlock(
          [
            { text: "第一行", score: 1, bbox: null },
            { text: "第二行", score: 1, bbox: null },
          ],
          { raw: "第一行\n第二行" },
        ),
      ])}
      onCopy={vi.fn(async () => true)}
      onUpdateLine={onUpdateLine}
    />,
  );
  fireEvent.dblClick(screen.getByText("第二行"));
  const editor = screen.getByRole("textbox", { name: "编辑第 2 行" });
  expect(editor.closest(".result-document")).not.toBeNull();
  fireEvent.change(editor, { target: { value: "更正" } });
  fireEvent.click(screen.getByRole("button", { name: "保存" }));
  await waitFor(() =>
    expect(onUpdateLine).toHaveBeenCalledWith(1, "第二行", "更正", "save"),
  );
});

it("跳转编辑请求让对应行滚动到位并直接进入编辑", async () => {
  // jsdom 未实现 scrollIntoView：stub 记录调用以断言滚动定位发生。
  const scrollIntoView = vi.fn();
  Element.prototype.scrollIntoView = scrollIntoView;
  const onUpdateLine = vi.fn(async () => true);
  const { rerender } = render(
    <StructuredResult
      source={JSON.stringify([linesBlock(fixtureLines, fixtureModes)])}
      mode="line"
      onCopy={vi.fn(async () => true)}
      onUpdateLine={onUpdateLine}
    />,
  );

  // 新对象即新请求：目标行（宿主下标 1）进入编辑并滚动到最近位置。
  rerender(
    <StructuredResult
      source={JSON.stringify([linesBlock(fixtureLines, fixtureModes)])}
      mode="line"
      onCopy={vi.fn(async () => true)}
      onUpdateLine={onUpdateLine}
      activateLineRequest={{ index: 1 }}
    />,
  );
  expect(
    screen.getByRole("textbox", { name: "编辑第 2 行" }),
  ).toBeInTheDocument();
  expect(scrollIntoView).toHaveBeenCalledWith({ block: "nearest" });

  // 行下标越界时忽略，不抛错不进入编辑。
  rerender(
    <StructuredResult
      source={JSON.stringify([linesBlock(fixtureLines, fixtureModes)])}
      mode="line"
      onCopy={vi.fn(async () => true)}
      onUpdateLine={onUpdateLine}
      activateLineRequest={{ index: 99 }}
    />,
  );
  expect(
    screen.queryByRole("textbox", { name: "编辑第 100 行" }),
  ).not.toBeInTheDocument();
});

it("跳转编辑请求不抢占进行中的行编辑与未保存草稿", async () => {
  // jsdom 未实现 scrollIntoView：stub 记录调用以断言滚动定位发生。
  const scrollIntoView = vi.fn();
  Element.prototype.scrollIntoView = scrollIntoView;
  // 保存请求可挂起：后段验证保存进行中同样受编辑保护。
  let resolveSave: (applied: boolean) => void = () => {};
  const onUpdateLine = vi.fn(
    () =>
      new Promise<boolean>((resolve) => {
        resolveSave = resolve;
      }),
  );
  const source = JSON.stringify([linesBlock(fixtureLines, fixtureModes)]);
  const { rerender } = render(
    <StructuredResult
      source={source}
      mode="line"
      onCopy={vi.fn(async () => true)}
      onUpdateLine={onUpdateLine}
    />,
  );

  // 打开第 1 行编辑并输入未保存草稿。
  await fireEvent.dblClick(
    document.querySelectorAll(".result-lines-list .result-line")[0]!,
  );
  await fireEvent.change(screen.getByRole("textbox", { name: "编辑第 1 行" }), {
    target: { value: "未保存草稿" },
  });

  // 双击其他 bbox 的跳转请求：与行内入口同一编辑保护——不切换目标
  // 行、草稿与编辑器原样保留；请求仍消费并滚动定位目标行。
  rerender(
    <StructuredResult
      source={source}
      mode="line"
      onCopy={vi.fn(async () => true)}
      onUpdateLine={onUpdateLine}
      activateLineRequest={{ index: 2 }}
    />,
  );
  const kept = screen.getByRole("textbox", {
    name: "编辑第 1 行",
  }) as HTMLTextAreaElement;
  expect(kept.value).toBe("未保存草稿");
  expect(
    screen.queryByRole("textbox", { name: "编辑第 3 行" }),
  ).not.toBeInTheDocument();
  expect(scrollIntoView).toHaveBeenCalledWith({ block: "nearest" });

  // 保存请求进行中：新跳转请求同样不切换；保存完成后 setEditing 只
  // 关闭本行编辑器，不误关目标行。
  await fireEvent.click(screen.getByRole("button", { name: "保存" }));
  rerender(
    <StructuredResult
      source={source}
      mode="line"
      onCopy={vi.fn(async () => true)}
      onUpdateLine={onUpdateLine}
      activateLineRequest={{ index: 1 }}
    />,
  );
  expect(
    screen.queryByRole("textbox", { name: "编辑第 2 行" }),
  ).not.toBeInTheDocument();
  resolveSave(true);
  await waitFor(() =>
    expect(
      screen.queryByRole("textbox", { name: "编辑第 1 行" }),
    ).not.toBeInTheDocument(),
  );
  expect(
    screen.queryByRole("textbox", { name: "编辑第 2 行" }),
  ).not.toBeInTheDocument();
});

it("定位请求只滚动并把焦点交给目标行触发器，不进入编辑也不提交", () => {
  // jsdom 未实现 scrollIntoView：stub 记录调用以断言滚动定位发生。
  const scrollIntoView = vi.fn();
  Element.prototype.scrollIntoView = scrollIntoView;
  const onUpdateLine = vi.fn(async () => true);
  const source = JSON.stringify([linesBlock(fixtureLines, fixtureModes)]);
  const props = {
    source,
    onCopy: vi.fn(async () => true),
    onUpdateLine,
  } as const;
  const { rerender } = render(<StructuredResult {...props} mode="raw" />);
  // 默认原文：低置信的宿主行 1 按同序映射为可定位片段。
  const rawTarget = document.querySelector('[data-line-index="1"]');
  expect(rawTarget?.textContent).toBe("第一段第二行");
  rerender(
    <StructuredResult {...props} mode="raw" locateLineRequest={{ index: 1 }} />,
  );
  expect(scrollIntoView).toHaveBeenCalledWith({ block: "nearest" });
  expect(document.activeElement).toBe(rawTarget);
  expect(screen.queryByRole("textbox")).toBeNull();
  expect(onUpdateLine).not.toHaveBeenCalled();

  // 每行模式：重复文字按行下标定位到第二个重复行，缺框行同样可定位。
  const duplicated = [
    { text: "重复", score: 0.9, bbox: null },
    { text: "重复", score: 0.5, bbox: null },
  ];
  rerender(
    <StructuredResult
      {...props}
      mode="line"
      source={JSON.stringify([linesBlock(duplicated)])}
      locateLineRequest={{ index: 1 }}
    />,
  );
  const item = document.querySelectorAll(".result-line")[1]!;
  expect(item).toHaveAttribute("data-line-index", "1");
  expect(document.activeElement).toBe(item);
  expect(scrollIntoView).toHaveBeenLastCalledWith({ block: "nearest" });

  // 越界下标忽略；同一目标再次请求（新对象）仍重新定位。
  rerender(
    <StructuredResult
      {...props}
      mode="line"
      source={JSON.stringify([linesBlock(duplicated)])}
      locateLineRequest={{ index: 99 }}
    />,
  );
  expect(document.activeElement).toBe(item);
  rerender(
    <StructuredResult
      {...props}
      mode="line"
      source={JSON.stringify([linesBlock(duplicated)])}
      locateLineRequest={{ index: 1 }}
    />,
  );
  expect(scrollIntoView).toHaveBeenCalledTimes(3);
  expect(onUpdateLine).not.toHaveBeenCalled();
});

it("定位请求在编辑期间只滚动不夺焦点，当前排版无法对应的行不误跳", () => {
  const scrollIntoView = vi.fn();
  Element.prototype.scrollIntoView = scrollIntoView;
  scrollIntoView.mockClear();
  const onUpdateLine = vi.fn(async () => true);
  const source = JSON.stringify([linesBlock(fixtureLines, fixtureModes)]);
  const { rerender } = render(
    <StructuredResult
      source={source}
      mode="line"
      onCopy={vi.fn(async () => true)}
      onUpdateLine={onUpdateLine}
    />,
  );
  // 打开第 1 行编辑并输入草稿：定位第 3 行不得把焦点移出编辑框（失焦会
  // 提交），草稿与编辑器原样保留。
  fireEvent.dblClick(document.querySelectorAll(".result-line")[0]!);
  const editor = screen.getByRole("textbox", { name: "编辑第 1 行" });
  fireEvent.change(editor, { target: { value: "未保存草稿" } });
  scrollIntoView.mockClear();
  rerender(
    <StructuredResult
      source={source}
      mode="line"
      onCopy={vi.fn(async () => true)}
      onUpdateLine={onUpdateLine}
      locateLineRequest={{ index: 2 }}
    />,
  );
  expect(scrollIntoView).toHaveBeenCalledWith({ block: "nearest" });
  expect(document.activeElement).toBe(editor);
  expect(editor).toHaveValue("未保存草稿");
  expect(screen.queryByRole("textbox", { name: "编辑第 3 行" })).toBeNull();

  // 一段模式整体拼接：宿主行 1 不再是完整行，没有可定位元素，请求忽略。
  fireEvent.keyDown(editor, { key: "Escape" });
  rerender(
    <StructuredResult
      source={source}
      mode="merged"
      onCopy={vi.fn(async () => true)}
      onUpdateLine={onUpdateLine}
      locateLineRequest={{ index: 1 }}
    />,
  );
  expect(document.querySelector('[data-line-index="1"]')).toBeNull();
  expect(scrollIntoView).toHaveBeenCalledTimes(1);
  expect(onUpdateLine).not.toHaveBeenCalled();
});

it("copies a selected cell range with merged cells by anchor through the host handler", async () => {
  const onCopyCells = vi.fn(async () => true);
  const onCopy = vi.fn(async () => true);
  render(
    <StructuredResult
      source={JSON.stringify([
        { type: "text", text: "前置文本块" },
        {
          type: "table",
          table: {
            schema_version: 1,
            row_count: 2,
            column_count: 2,
            cells: [
              { row: 0, column: 0, rowspan: 1, colspan: 1, text: "甲" },
              { row: 0, column: 1, rowspan: 1, colspan: 1, text: "乙" },
              { row: 1, column: 0, rowspan: 1, colspan: 1, text: "丙" },
              { row: 1, column: 1, rowspan: 1, colspan: 1, text: "丁" },
            ],
          },
        },
      ])}
      onCopy={onCopy}
      onCopyCells={onCopyCells}
    />,
  );

  await fireEvent.click(screen.getByRole("cell", { name: "甲" }));
  await fireEvent.click(screen.getByRole("cell", { name: "丁" }), {
    shiftKey: true,
  });

  // 锚点矩形内高亮；复制提交宿主原始 blockIndex（前置 text 块占位 0）。
  expect(screen.getByRole("cell", { name: "甲" })).toHaveClass("cell-selected");
  expect(screen.getByRole("cell", { name: "乙" })).toHaveClass("cell-selected");
  await fireEvent.click(screen.getByRole("button", { name: "复制所选单元格" }));
  expect(onCopyCells).toHaveBeenCalledWith(1, 0, 1, 0, 1);
});

it("reports cell copy failures instead of failing silently", async () => {
  render(
    <StructuredResult
      source={JSON.stringify([singleTable("值")])}
      onCopy={vi.fn(async () => true)}
      onCopyCells={vi.fn(async () => false)}
    />,
  );
  await fireEvent.click(screen.getByRole("cell", { name: "值" }));
  await fireEvent.click(screen.getByRole("button", { name: "复制所选单元格" }));
  await waitFor(() =>
    expect(screen.getByText(/复制所选单元格失败/)).toBeInTheDocument(),
  );
});

it("keeps sparse columns aligned with empty placeholders", () => {
  render(
    <StructuredResult
      source={JSON.stringify([
        {
          type: "table",
          table: {
            schema_version: 1,
            row_count: 2,
            column_count: 2,
            cells: [
              { row: 0, column: 0, rowspan: 1, colspan: 1, text: "左上" },
              { row: 0, column: 1, rowspan: 1, colspan: 1, text: "右上" },
              { row: 1, column: 1, rowspan: 1, colspan: 1, text: "右下" },
            ],
          },
        },
      ])}
      onCopy={vi.fn(async () => true)}
    />,
  );
  // 稀疏行：第 2 行缺 col0，先渲染非交互空占位再渲染 col1，列不移位。
  const rows = document.querySelectorAll(".structured-table-scroll tr");
  expect(rows.length).toBe(2);
  const secondRow = rows[1]!;
  const placeholder = secondRow.children[0]!;
  expect(placeholder).toHaveAttribute("data-column", "0");
  expect(placeholder).toHaveClass("cell-empty");
  expect(secondRow.children[1]!).toHaveAttribute("data-column", "1");
  expect(secondRow.children[1]!).toHaveTextContent("右下");
});

it("highlights merged cells intersecting the selection rectangle", async () => {
  render(
    <StructuredResult
      source={JSON.stringify([
        {
          type: "table",
          table: {
            schema_version: 1,
            row_count: 2,
            column_count: 2,
            cells: [
              {
                row: 0,
                column: 0,
                rowspan: 2,
                colspan: 1,
                text: "合并列",
                is_header: true,
              },
              { row: 0, column: 1, rowspan: 1, colspan: 1, text: "乙" },
              { row: 1, column: 1, rowspan: 1, colspan: 1, text: "丁" },
            ],
          },
        },
      ])}
      onCopy={vi.fn(async () => true)}
      onCopyCells={vi.fn(async () => true)}
    />,
  );
  // 仅选右列：合并列（col0，跨两行）不与选择矩形相交，不高亮。
  await fireEvent.click(screen.getByRole("cell", { name: "乙" }));
  await fireEvent.click(screen.getByRole("cell", { name: "丁" }), {
    shiftKey: true,
  });
  expect(screen.getByRole("columnheader", { name: "合并列" })).not.toHaveClass(
    "cell-selected",
  );
  // 选到左列锚点：合并列与选择矩形相交，高亮且保留跨行 span。
  await fireEvent.click(screen.getByRole("columnheader", { name: "合并列" }));
  await fireEvent.click(screen.getByRole("cell", { name: "丁" }), {
    shiftKey: true,
  });
  expect(screen.getByRole("columnheader", { name: "合并列" })).toHaveClass(
    "cell-selected",
  );
  expect(screen.getByRole("columnheader", { name: "合并列" })).toHaveAttribute(
    "rowspan",
    "2",
  );
});

it("scopes keyboard cell selection to the table containing focus", async () => {
  const twoCells = (name: string) => ({
    type: "table",
    table: {
      schema_version: 1,
      row_count: 2,
      column_count: 1,
      cells: [
        { row: 0, column: 0, rowspan: 1, colspan: 1, text: `${name}上` },
        { row: 1, column: 0, rowspan: 1, colspan: 1, text: `${name}下` },
      ],
    },
  });
  render(
    <StructuredResult
      source={JSON.stringify([twoCells("甲"), twoCells("乙")])}
      onCopy={vi.fn(async () => true)}
      onCopyCells={vi.fn(async () => true)}
    />,
  );
  // 聚焦第二个表格首行，Shift+ArrowDown 扩展：焦点只落在第二个表格。
  const secondTop = screen.getByRole("cell", { name: "乙上" });
  secondTop.focus();
  await fireEvent.keyDown(secondTop, {
    key: "ArrowDown",
    shiftKey: true,
  });
  expect(screen.getByRole("cell", { name: "乙下" })).toHaveClass(
    "cell-selected",
  );
  expect(document.activeElement).toBe(
    screen.getByRole("cell", { name: "乙下" }),
  );
  // 第一个表格不受跨表选择影响。
  expect(screen.getByRole("cell", { name: "甲上" })).not.toHaveClass(
    "cell-selected",
  );
});

it("provides a single tab stop and navigates across empty and merged cells without range-copy support", () => {
  const source = JSON.stringify([
    {
      type: "table",
      table: {
        schema_version: 1,
        row_count: 2,
        column_count: 4,
        cells: [
          { row: 1, column: 3, rowspan: 1, colspan: 1, text: "明细" },
          { row: 0, column: 0, rowspan: 2, colspan: 2, text: "合并" },
          { row: 0, column: 3, rowspan: 1, colspan: 1, text: "金额" },
        ],
      },
    },
  ]);
  render(
    <StructuredResult
      source={source}
      onCopy={vi.fn(async () => true)}
      onUpdateTableCell={vi.fn(async () => true)}
    />,
  );
  const first = screen.getByRole("cell", { name: "合并" });
  const last = screen.getByRole("cell", { name: "明细" });
  const right = screen.getByRole("cell", { name: "金额" });
  expect(first).toHaveAttribute("tabindex", "0");
  expect(right).toHaveAttribute("tabindex", "-1");
  first.focus();
  fireEvent.keyDown(first, { key: "ArrowRight" });
  expect(right).toHaveFocus();
  fireEvent.keyDown(right, { key: "ArrowDown" });
  expect(last).toHaveFocus();
  fireEvent.keyDown(last, { key: "ArrowLeft" });
  expect(first).toHaveFocus();
  expect(last).toHaveAttribute("tabindex", "-1");
  fireEvent.keyDown(first, { key: "F2" });
  expect(
    screen.getByRole("textbox", { name: "编辑第 1 行第 1 列" }),
  ).toHaveValue("合并");
});

it("keeps valid text, image captions and source positions when optional fields are malformed", () => {
  const onCopy = vi.fn(async () => true);
  render(
    <StructuredResult
      source={JSON.stringify([
        { type: { toString: null } },
        { type: "text", text: "仍可读取" },
        { type: "image", text: "图注", image: { reason: { message: "失效" } } },
        {
          type: "chart",
          image: { resource: { url: {}, mediaType: "image/png" } },
        },
        singleTable("内容"),
      ])}
      onCopy={onCopy}
    />,
  );
  expect(screen.getByText("仍可读取")).toBeVisible();
  expect(screen.getByText("图注")).toBeVisible();
  expect(screen.queryByRole("img")).toBeNull();
  fireEvent.click(screen.getByRole("button", { name: "复制表格 HTML / TSV" }));
  expect(onCopy).toHaveBeenCalledWith(4, "table");
});

it("keeps malformed and empty result streams distinct", () => {
  const onCopy = vi.fn(async () => true);
  const view = render(<StructuredResult source={"[{"} onCopy={onCopy} />);
  expect(screen.getByRole("alert")).toHaveTextContent("结构化结果");
  view.rerender(<StructuredResult source="[]" onCopy={onCopy} />);
  expect(screen.queryByRole("alert")).toBeNull();
  expect(screen.getByRole("status")).toHaveTextContent("没有可显示");
});

it("rejects overlapping table spans before exposing ambiguous edit targets", () => {
  const source = JSON.stringify([
    {
      type: "table",
      table: {
        schema_version: 1,
        row_count: 1,
        column_count: 2,
        cells: [
          { row: 0, column: 0, rowspan: 1, colspan: 2, text: "合并" },
          { row: 0, column: 1, rowspan: 1, colspan: 1, text: "重叠" },
        ],
      },
    },
  ]);
  render(<StructuredResult source={source} onCopy={vi.fn(async () => true)} />);
  expect(screen.getByRole("note")).toHaveTextContent("重叠");
  expect(screen.queryByRole("cell")).toBeNull();
  expect(screen.queryByRole("button", { name: /复制表格/ })).toBeNull();
});

it("reaches separated rows of a sparse table using only the keyboard", () => {
  const source = JSON.stringify([
    {
      type: "table",
      table: {
        schema_version: 1,
        row_count: 3,
        column_count: 4,
        cells: [
          { row: 0, column: 0, rowspan: 1, colspan: 1, text: "姓名" },
          { row: 2, column: 3, rowspan: 1, colspan: 1, text: "金额" },
        ],
      },
    },
  ]);
  render(
    <StructuredResult
      source={source}
      onCopy={vi.fn(async () => true)}
      onUpdateTableCell={vi.fn(async () => true)}
    />,
  );
  const first = screen.getByRole("cell", { name: "姓名" });
  const last = screen.getByRole("cell", { name: "金额" });
  first.focus();
  fireEvent.keyDown(first, { key: "ArrowDown" });
  expect(last).toHaveFocus();
  fireEvent.keyDown(last, { key: "ArrowUp" });
  expect(first).toHaveFocus();
  fireEvent.keyDown(first, { key: "ArrowDown" });
  fireEvent.keyDown(last, { key: "F2" });
  expect(
    screen.getByRole("textbox", { name: "编辑第 3 行第 4 列" }),
  ).toHaveValue("金额");
});

it("can leave a row-spanning cell to reach a disconnected row by keyboard", () => {
  const source = JSON.stringify([
    {
      type: "table",
      table: {
        schema_version: 1,
        row_count: 2,
        column_count: 2,
        cells: [
          { row: 0, column: 0, rowspan: 2, colspan: 1, text: "合并两行" },
          { row: 1, column: 1, rowspan: 1, colspan: 1, text: "下一项" },
        ],
      },
    },
  ]);
  render(<StructuredResult source={source} onCopy={vi.fn(async () => true)} />);
  const first = screen.getByRole("cell", { name: "合并两行" });
  const second = screen.getByRole("cell", { name: "下一项" });
  first.focus();
  fireEvent.keyDown(first, { key: "ArrowRight" });
  expect(second).toHaveFocus();
  fireEvent.keyDown(second, { key: "ArrowLeft" });
  expect(first).toHaveFocus();
});
