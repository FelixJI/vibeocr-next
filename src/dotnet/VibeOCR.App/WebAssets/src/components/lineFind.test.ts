import { describe, expect, it } from "vitest";
import {
  hasLineFindCondition,
  matchingLineIndexes,
  type LineFindValue,
} from "./lineFind";
import { nextLowConfidenceIndex } from "./lowConfidenceReview";
import type { ResultTextLine } from "./resultTextModes";

const line = (text: string, score: number | null = null): ResultTextLine => ({
  text,
  score,
  bbox: null,
});
const find = (query: string): LineFindValue => ({ query, digitsOnly: false });
const digits: LineFindValue = { query: "", digitsOnly: true };

describe("hasLineFindCondition", () => {
  it("仅空白文字视为无条件", () => {
    expect(hasLineFindCondition(find(" 　"))).toBe(false);
    expect(hasLineFindCondition(find(" 字"))).toBe(true);
    expect(hasLineFindCondition(digits)).toBe(true);
  });
});

describe("matchingLineIndexes", () => {
  it("无条件返回空；未知分数的行同样参加，重复命中按宿主顺序给出下标", () => {
    const lines = [line("甲", 0.9), line("甲", null), line("乙", 0.5)];
    expect(matchingLineIndexes(lines, find("  "))).toEqual([]);
    expect(matchingLineIndexes(lines, find("甲"))).toEqual([0, 1]);
    expect(matchingLineIndexes([], digits)).toEqual([]);
  });

  it("按字面量子串匹配：标点与中英混排不当正则，忽略前后空白与大小写", () => {
    const lines = [
      line("备注（Note）: 见 a.b 与 x?y\r\n"),
      line("见 axb 与 xy"),
      line("Hello 世界"),
    ];
    expect(matchingLineIndexes(lines, find("a.b"))).toEqual([0]);
    expect(matchingLineIndexes(lines, find("x?y"))).toEqual([0]);
    expect(matchingLineIndexes(lines, find("note:"))).toEqual([]);
    expect(matchingLineIndexes(lines, find("  （note）："))).toEqual([0]);
    expect(matchingLineIndexes(lines, find("（Note）: "))).toEqual([0]);
    expect(matchingLineIndexes(lines, find("hello 世"))).toEqual([2]);
    expect(matchingLineIndexes(lines, find("hello世"))).toEqual([]);
  });

  it("兼容全半角（含全角数字与全角空格），内部空白不折叠", () => {
    const lines = [line("ＡＢＣ　２０２４ 年"), line("a  bc"), line("ab c")];
    expect(matchingLineIndexes(lines, find("abc 2024"))).toEqual([0]);
    expect(matchingLineIndexes(lines, find("ＡＢＣ 2024"))).toEqual([0]);
    expect(matchingLineIndexes(lines, find("a  b"))).toEqual([1]);
    expect(matchingLineIndexes(lines, find("a b"))).toEqual([]);
    expect(matchingLineIndexes(lines, find(" b c"))).toEqual([2]);
  });

  it("含数字行：半角与全角数字均计；与文字条件取交集", () => {
    const lines = [
      line("共 12 项"),
      line("第３页"),
      line("无数字"),
      line("Page 7 of 12"),
    ];
    expect(matchingLineIndexes(lines, digits)).toEqual([0, 1, 3]);
    expect(
      matchingLineIndexes(lines, { query: "page", digitsOnly: true }),
    ).toEqual([3]);
    expect(
      matchingLineIndexes(lines, { query: "无", digitsOnly: true }),
    ).toEqual([]);
  });

  it("结果直接交给既有循环定位：首尾循环、锚点失效仍以行为界", () => {
    const indexes = matchingLineIndexes(
      [line("甲"), line("乙"), line("甲"), line("丙"), line("甲")],
      find("甲"),
    );
    expect(nextLowConfidenceIndex(indexes, undefined, 1)).toBe(0);
    expect(nextLowConfidenceIndex(indexes, 0, 1)).toBe(2);
    expect(nextLowConfidenceIndex(indexes, 4, 1)).toBe(0);
    expect(nextLowConfidenceIndex(indexes, 4, -1)).toBe(2);
    expect(nextLowConfidenceIndex(indexes, 3, 1)).toBe(4);
  });
});
