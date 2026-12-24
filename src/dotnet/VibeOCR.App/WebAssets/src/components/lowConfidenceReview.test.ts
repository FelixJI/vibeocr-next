import { describe, expect, it } from "vitest";
import {
  canLocateLineInMode,
  lowConfidenceIndexes,
  nextLowConfidenceIndex,
} from "./lowConfidenceReview";
import {
  mapModeTextLineSegments,
  type ResultTextLine,
} from "./resultTextModes";

const line = (text: string, score: number | null): ResultTextLine => ({
  text,
  score,
  bbox: null,
});

describe("lowConfidenceIndexes", () => {
  it("只计入低于 80% 的行：缺分数与恰好 80% 不计", () => {
    expect(
      lowConfidenceIndexes([
        line("a", 0.8),
        line("b", null),
        line("c", 0.79),
        line("d", 0.1),
      ]),
    ).toEqual([2, 3]);
    expect(lowConfidenceIndexes([])).toEqual([]);
  });
});

describe("nextLowConfidenceIndex", () => {
  it("以定位行为锚按宿主顺序前进/后退，首尾循环；未定位时从头/尾开始", () => {
    const indexes = [9, 140, 157];
    expect(nextLowConfidenceIndex(indexes, undefined, 1)).toBe(9);
    expect(nextLowConfidenceIndex(indexes, 9, 1)).toBe(140);
    expect(nextLowConfidenceIndex(indexes, 157, 1)).toBe(9);
    expect(nextLowConfidenceIndex(indexes, undefined, -1)).toBe(157);
    expect(nextLowConfidenceIndex(indexes, 9, -1)).toBe(157);
    expect(nextLowConfidenceIndex(indexes, 140, -1)).toBe(9);
  });

  it("锚点行不再低置信时仍以其为界取相邻目标；无目标或单目标不误跳", () => {
    expect(nextLowConfidenceIndex([140, 157], 10, 1)).toBe(140);
    expect(nextLowConfidenceIndex([9, 140], 150, 1)).toBe(9);
    expect(nextLowConfidenceIndex([140, 157], 10, -1)).toBe(157);
    expect(nextLowConfidenceIndex([9, 140], 150, -1)).toBe(140);
    expect(nextLowConfidenceIndex([], undefined, 1)).toBeUndefined();
    expect(nextLowConfidenceIndex([5], 5, -1)).toBe(5);
  });
});

describe("canLocateLineInMode", () => {
  // 片段映射语义（同序、重复、CRLF、唯一锚点）由 resultTextModes 测试锁定。
  const lines = [line("重复", 0.5), line("重复", 0.5), line("末行", 0.5)];

  it("每行模式恒可定位；其余模式仅当目标行有无歧义片段", () => {
    expect(canLocateLineInMode(1, "line", undefined)).toBe(true);
    const raw = mapModeTextLineSegments("重复\n重复\n末行", lines);
    expect(canLocateLineInMode(1, "raw", raw)).toBe(true);
    const merged = mapModeTextLineSegments("重复重复末行", lines, "merged");
    expect(canLocateLineInMode(2, "merged", merged)).toBe(false);
    expect(canLocateLineInMode(2, "smart", undefined)).toBe(false);
  });
});
