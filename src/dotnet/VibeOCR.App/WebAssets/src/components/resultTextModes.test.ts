import { describe, expect, it } from "vitest";
import {
  mapModeTextLineSegments,
  type ResultTextLine,
  type ResultTextMode,
} from "./resultTextModes";

const line = (text: string): ResultTextLine => ({
  text,
  score: 0.9,
  bbox: null,
});

/** 片段拼接恒等于原文；仅返回可悬停片段对应的宿主行下标。 */
function mapped(
  modeText: string,
  lines: readonly ResultTextLine[],
  mode?: ResultTextMode,
) {
  const segments = mapModeTextLineSegments(modeText, lines, mode);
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
    // 原文逆序：乙、丙唯一可锚定；甲在行侧重复，不猜顺序。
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

describe("mapModeTextLineSegments 的模式约束", () => {
  it("智能/一段：文本唯一但来自多行拼接的段不绑定，仅按宿主顺序证明为独立行的段绑定", () => {
    const lines = [line("甲"), line("乙"), line("甲乙"), line("丙")];
    // 宿主按顺序把第 1、2 行与第 3、4 行各拼成一段：首段文本与第 3 行相同，
    // 但它并非第 3 行。
    expect(mapped("甲乙\n\n甲乙丙", lines, "smart")).toEqual([]);
    expect(mapped("甲乙甲乙丙", lines, "merged")).toEqual([]);
    // 独立成段的行按顺序证明，重复文本也绑定。
    expect(
      mapped("甲\n\n乙\n\n甲", [line("甲"), line("乙"), line("甲")], "smart"),
    ).toEqual([0, 1, 2]);
  });

  it.each(["smart", "merged"] as const)(
    "%s 中粘贴的换行能够隔开相邻完整行，不把拼接部分误当作同名行",
    (mode) => {
      const lines = [line("a"), line("B\n"), line("c")];
      expect(mapped("aB\nc", lines, mode)).toEqual([2]);
      expect(
        mapped("a\nBc", [line("a"), line("\nB"), line("c")], mode),
      ).toEqual([0]);
      expect(
        mapped(
          "aB\r\nc\nX\naB",
          [line("a"), line("B\r\n"), line("c"), line("\nX\n"), line("aB")],
          mode,
        ),
      ).toEqual([2, 4]);
      expect(mapped("aB\nc!", lines, mode)).toEqual([]);
    },
  );

  it("智能分段保留行内换行，只绑定有来源的独立段", () => {
    const lines = [line("a\nb"), line("c")];
    expect(mapped("a\nb\n\nc", lines, "smart")).toEqual([0, 1]);
    expect(mapped("a\nbc", lines, "smart")).toEqual([]);
    expect(mapped("a\nb\n\n不同", lines, "smart")).toEqual([]);
    expect(mapped("a\n\nb\n\nc", [line("a\n\nb"), line("c")], "smart")).toEqual(
      [0, 1],
    );
    expect(mapped("a\nb\n\nc", lines, "merged")).toEqual([]);
    // 原文保留唯一锚点语义。
    expect(mapped("a\nb\n\nc", lines, "raw")).toEqual([1]);
  });
});
