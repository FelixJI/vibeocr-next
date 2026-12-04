import { describe, expect, it } from "vitest";
import {
  prepareTablePaste,
  type PasteCell,
  type PasteRect,
} from "./tableClipboardPaste";

const cell = (
  row: number,
  column: number,
  text: string,
  rowspan = 1,
  colspan = 1,
): PasteCell => ({ row, column, text, rowspan, colspan });
const target = {
  row_count: 3,
  column_count: 5,
  cells: [
    cell(0, 0, "表头\n第二行", 2, 2),
    cell(0, 3, "编号"),
    cell(0, 4, "备注"),
    cell(1, 3, "多行\n尾行"),
    cell(1, 4, "末"),
    cell(2, 0, "左"),
    cell(2, 1, "单元格"),
    cell(2, 3, "邻列"),
    cell(2, 4, "末列"),
  ],
};
const range = { rowStart: 0, rowEnd: 2, columnStart: 0, columnEnd: 4 };
const merged = { rowStart: 0, rowEnd: 1, columnStart: 0, columnEnd: 1 };
const single = { rowStart: 1, rowEnd: 1, columnStart: 3, columnEnd: 3 };
// 截自 Excel/WPS 剪贴板的结构：Excel 的选区从 col/tr 或 td 开始，
// WPS 提供完整 table 和十进制实体。空列、合并跨度与真实剪贴板一致。
const excelRows =
  "<col span=5><tr><td colspan=2 rowspan=2>复核<br>\r\n    第二行</td><td></td><td>编号</td><td>备注</td></tr><tr><td></td><td>修订<br>\r\n    尾行</td><td>末</td></tr><tr><td>左</td><td>单元格</td><td></td><td>邻列</td><td>末列改</td></tr>";
const wpsTable =
  "<table>" +
  excelRows
    .replaceAll("复核", "&#22797;&#26680;")
    .replaceAll("<br>\r\n    ", "<br>") +
  "</table>";
const tsv =
  '"复核\n第二行"\t\t\t编号\t备注\r\n\t\t\t"修订\n尾行"\t末\r\n左\t单元格\t\t邻列\t末列改\r\n';
const edits = [
  {
    row: 0,
    column: 0,
    expectedOldText: "表头\n第二行",
    newText: "复核\n第二行",
  },
  { row: 1, column: 3, expectedOldText: "多行\n尾行", newText: "修订\n尾行" },
  { row: 2, column: 4, expectedOldText: "末列", newText: "末列改" },
];
const plan = (
  html: string,
  text: string,
  rect: PasteRect = range,
  multi = true,
) => prepareTablePaste(html, text, target, rect, multi);

describe("Office 表格回粘", () => {
  it.each([
    [
      "Excel 完整 CF_HTML",
      "<html><table><!--StartFragment-->" +
        excelRows +
        "<!--EndFragment--></table></html>",
      tsv,
    ],
    ["Excel 行片段", excelRows, ""],
    ["WPS", wpsTable, tsv],
    ["纯 TSV", "", tsv],
  ])("%s 的合并表只产生三个变更", (_, html, text) => {
    expect(plan(html!, text!)).toEqual({ kind: "table", edits });
    expect(plan(html!, text!, merged, false)).toEqual({ kind: "table", edits });
  });
  it("认出单格片段和带引号的 Office 单格 TSV，保留真正的空白、引号和换行", () => {
    expect(
      plan("<td>修订<br>\r\n    尾行</td>", '"修订\n尾行"\r\n', single, false),
    ).toEqual({ kind: "table", edits: [edits[1]], singleCell: true });
    const newText = '  引号 "值"\t\n尾行  ';
    expect(plan("", '"  引号 ""值""\t\n尾行  "\r\n', single, false)).toEqual({
      kind: "table",
      edits: [{ ...edits[1], newText }],
      singleCell: true,
    });
    expect(plan("", "普通\n多行", single, false)).toEqual({ kind: "text" });
    expect(plan("", '"第一行\n第二行"', single, false)).toEqual({
      kind: "text",
    });
  });
  it("按文档顺序保留 Word 单元格内的行内文字和段落", () => {
    const mixed =
      "<td><span>项目号</span><p>说明</p><div><em>备注</em></div><strong>尾注</strong></td>";
    expect(plan(mixed, "", single, false)).toMatchObject({
      kind: "table",
      edits: [{ newText: "项目号\n说明\n备注\n尾注" }],
    });
    expect(
      plan("<td><p>第一段</p><p></p><p>第三段</p></td>", "", single, false),
    ).toMatchObject({
      kind: "table",
      edits: [{ newText: "第一段\n\n第三段" }],
    });
  });
  it("去除行记录的终止符，保留末行空字段和合法空文本", () => {
    const narrow = {
      row_count: 1,
      column_count: 2,
      cells: [cell(0, 0, "左"), cell(0, 1, "右")],
    };
    expect(
      prepareTablePaste(
        "",
        "左\t\r\n",
        narrow,
        { rowStart: 0, rowEnd: 0, columnStart: 0, columnEnd: 1 },
        true,
      ),
    ).toEqual({
      kind: "table",
      edits: [{ row: 0, column: 1, expectedOldText: "右", newText: "" }],
    });
  });
  it("读回原值时无需写入，回贴原有公式保护表示保持原文", () => {
    expect(
      prepareTablePaste(
        "<td>旧<br>值</td>",
        '"旧\n值"\r\n',
        { row_count: 1, column_count: 1, cells: [cell(0, 0, "旧\r\n值")] },
        { rowStart: 0, rowEnd: 0, columnStart: 0, columnEnd: 0 },
        false,
      ),
    ).toEqual({ kind: "table", edits: [] });
    expect(
      plan(
        "",
        tsv
          .replace("复核", "表头")
          .replace("修订", "多行")
          .replace("末列改", "末列"),
      ),
    ).toEqual({ kind: "table", edits: [] });
    expect(
      prepareTablePaste(
        "<td>'=1+2</td>",
        "'=1+2\r\n",
        { row_count: 1, column_count: 1, cells: [cell(0, 0, "=1+2")] },
        { rowStart: 0, rowEnd: 0, columnStart: 0, columnEnd: 0 },
        false,
      ),
    ).toEqual({ kind: "table", edits: [] });
  });
  it.each([
    ["越界", () => plan("", tsv, single, false)],
    ["选区尺寸", () => plan("", tsv, single, true)],
    [
      "稀疏空列的非空值",
      () => plan("", tsv.replace("单元格\t\t邻列", "单元格\t新值\t邻列")),
    ],
    [
      "合并覆盖位的非空值",
      () => plan("", tsv.replace('第二行"\t\t', '第二行"\t值\t')),
    ],
    [
      "HTML 合并跨度不同",
      () => plan(wpsTable.replace("colspan=2", "colspan=1"), ""),
    ],
    ["与目标仅部分相交", () => plan("", "甲\t乙", merged, false)],
    [
      "嵌套表格",
      () =>
        plan(
          "<table><tr><td><table><tr><td>嵌表</td></tr></table></td></tr></table>",
          "",
        ),
    ],
    [
      "包含图片",
      () =>
        plan(
          "<td><img alt=图 src='https://invalid.test/p.png'></td>",
          "",
          single,
          false,
        ),
    ],
    ["表格前有另外的用户内容", () => plan("<p>标题</p>" + wpsTable, "")],
    ["表格外部有图像", () => plan("<img alt='插图'>" + wpsTable, "")],
    ["字段个数不齐", () => plan("", "甲\t乙\n丙")],
    ["引号未闭合", () => plan("", '甲\t"乙\n丙')],
    [
      "超大跨度",
      () => plan("<td colspan='9999999'>甲</td>", "", single, false),
    ],
    ["两种格式给出互相冲突的非空列", () => plan(wpsTable, "X\tY")],
    [
      "相同尺寸的两种格式给出不同值",
      () => plan(wpsTable, tsv.replace("复核", "冲突")),
    ],
    [
      "两种格式以不同坐标放置相同文字",
      () => plan("<tr><td>甲</td><td>乙</td></tr>", "甲\n乙\r\n"),
    ],
  ])("整批拒绝%s", (_, run) => {
    expect(run().kind).toBe("error");
  });
  it("在桥的锚点数量、单格长度和总字节上限拒绝整个粘贴", () => {
    const count = 33,
      cells = Array.from({ length: count * count }, (_, i) =>
        cell(Math.floor(i / count), i % count, "旧值"),
      );
    const t = { row_count: count, column_count: count, cells };
    const area = {
      rowStart: 0,
      rowEnd: count - 1,
      columnStart: 0,
      columnEnd: count - 1,
    };
    const paste = (value: string) =>
      prepareTablePaste(
        "",
        Array(count).fill(Array(count).fill(value).join("\t")).join("\n"),
        t,
        area,
        true,
      );
    expect(paste("新值").kind).toBe("error");
    expect(
      plan("<td>" + "😀".repeat(5001) + "</td>", "", single, false).kind,
    ).toBe("error");
    const two = {
      row_count: 1,
      column_count: 2,
      cells: [cell(0, 0, "旧".repeat(9000)), cell(0, 1, "旧".repeat(9000))],
    };
    expect(
      prepareTablePaste(
        "",
        "新".repeat(9000) + "\t" + "新".repeat(9000),
        two,
        { rowStart: 0, rowEnd: 0, columnStart: 0, columnEnd: 1 },
        true,
      ).kind,
    ).toBe("error");
  });
});
