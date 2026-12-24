import { describe, expect, it } from "vitest";
import {
  mapModeTextLineSegments,
  type ResultTextLine,
} from "./resultTextModes";

const line = (text: string): ResultTextLine => ({
  text,
  score: 0.9,
  bbox: null,
});

/** 片段拼接恒等于原文；仅返回可悬停片段对应的宿主行下标。 */
function mapped(modeText: string, lines: readonly ResultTextLine[]) {
  const segments = mapModeTextLineSegments(modeText, lines);
  expect(segments.map((segment) => segment.text).join("")).toBe(modeText);
  return segments.flatMap((segment) =>
    segment.lineIndex === undefined ? [] : [segment.lineIndex],
  );
}

describe("mapModeTextLineSegments", () => {
  it("同序整行序列按位置映射，重复行也按同序绑定（raw 常规形态）", () => {
    const lines = [line("甲"), line("乙"), line("甲"), line("丙")];
    expect(mapped("甲\n乙\n甲\n丙", lines)).toEqual([0, 1, 2, 3]);
  });

  it("非同序时仅两侧都唯一的完整行作锚点，重复文本任一侧重复都不绑定", () => {
    const lines = [line("甲"), line("乙"), line("甲"), line("丙")];
    // 原文逆序：乙、丙唯一可锚定；甲在行侧重复，不精顺序。
    expect(mapped("丙\n乙\n甲", lines)).toEqual([3, 1]);
    // 文本侧重复、行侧唯一：同样无法证明对应。
    expect(mapped("乙\n乙\n丙", lines)).toEqual([3]);
  });

  it("CRLF：匹配键忽略行尾 \\r，输出片段保留原字节", () => {
    const lines = [line("甲"), line("乙\r"), line("丙")];
    const segments = mapModeTextLineSegments("丙\r\n乙\r\n甲\r\n", lines);
    expect(segments.map((segment) => segment.text).join("")).toBe(
      "丙\r\n乙\r\n甲\r\n",
    );
    expect(
      segments.flatMap((s) => (s.lineIndex === undefined ? [] : [s.lineIndex])),
    ).toEqual([2, 1, 0]);
  });

  it("拼接或改写后的行找不到完整行：保留原文不高亮；空行不作锚点", () => {
    const lines = [line("甲"), line("乙")];
    expect(mapped("甲乙\n甲\n", lines)).toEqual([0]);
    expect(mapped("\n\n甲", lines)).toEqual([0]);
  });
});
