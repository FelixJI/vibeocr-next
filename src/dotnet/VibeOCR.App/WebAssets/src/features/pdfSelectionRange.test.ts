import { expect, it } from "vitest";
import { parsePdfSelection } from "./pdfSelectionRange";

it("把末页与正向页码按文档顺序去重，支持中英文逗号和区间两侧空白", () => {
  expect(parsePdfSelection(" R2 - r1 ，1, 3-5, 3-6, 6-r3 ", 10)).toEqual({
    pages: [0, 2, 3, 4, 5, 6, 7, 8, 9],
  });
  expect(parsePdfSelection("all", 2)).toEqual({ pages: [0, 1] });
});

it.each([
  "",
  ",2",
  "1,,4",
  "1，",
  "1 2",
  "0",
  "03",
  "3.0",
  "2e1",
  "1-",
  "-2",
  "1-2-3",
  "4-2",
  "r1-r2",
  "130",
  "r130",
  "r0",
  "all,1",
  "1" + " ".repeat(8192) + ",3",
])("拒绝整个无效范围（用例 %#）", (input) => {
  expect(parsePdfSelection(input, 129)).toHaveProperty("error");
});

it("按不同页数与实际页码分别检查消息桥上限，不拆单或截断", () => {
  const max = Array.from({ length: 512 }, (_, i) => i);
  expect(parsePdfSelection("1-512, 3-5", 4097)).toEqual({ pages: max });
  expect(parsePdfSelection("1-512,514", 4097)).toHaveProperty("error");
  expect(parsePdfSelection("1-513", 4097)).toHaveProperty("error");
  expect(parsePdfSelection("all", 513)).toHaveProperty("error");
  expect(parsePdfSelection("4096,r2", 4097)).toEqual({ pages: [4095] });
  expect(parsePdfSelection("1,r1", 4097)).toHaveProperty("error");
});
