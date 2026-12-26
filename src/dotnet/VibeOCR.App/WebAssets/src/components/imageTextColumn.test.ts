import { describe, expect, it } from "vitest";

import { columnExclusions } from "./imageTextColumn";

function box(left: number, right: number, top: number) {
  return { left, right, top, bottom: top + 10 };
}

describe("columnExclusions", () => {
  it("recognizes a sloping peer only when its projected row is in the selected column", () => {
    const first = { ...box(0, 30, 10), parallelRow: "2" };
    const last = { ...box(0, 30, 21), parallelRow: "4" };
    const price = { ...box(45, 80, 4), parallelRow: "2" };
    expect(columnExclusions([first, price, last])).toEqual([1]);
    expect(
      columnExclusions([first, { ...price, parallelRow: "0" }, last]),
    ).toBeUndefined();
  });

  it("keeps right-aligned amounts despite different digit counts and an offset neighbor", () => {
    expect(
      columnExclusions([
        box(68, 80, 0),
        box(82, 140, 4),
        box(2, 40, 19),
        box(42, 80, 20),
        box(82, 140, 24),
        box(54, 79, 40),
      ]),
    ).toEqual([1, 2, 4]);
  });

  it("rejects an endpoint spanning an unselected neighbor but ignores other rows", () => {
    const selected = [box(0, 80, 0), box(90, 120, 0), box(0, 30, 20)];
    expect(columnExclusions(selected, [box(40, 80, 20)])).toBeUndefined();
    expect(columnExclusions(selected, [box(40, 80, 40)])).toEqual([1]);
  });

  it("uses the aligned row even when the neighbor slightly overlaps the previous row", () => {
    expect(
      columnExclusions([box(0, 30, 0), box(45, 80, 9), box(0, 30, 12)]),
    ).toEqual([1]);
  });

  it.each([
    ["单栏", [box(0, 30, 0), box(0, 30, 20), box(0, 30, 40)]],
    ["首尾跨列", [box(0, 30, 0), box(45, 80, 0), box(45, 80, 20)]],
    [
      "首尾相邻栏仅擦边，中间为合并行",
      [
        box(0, 30, 0),
        box(70, 110, 0),
        box(0, 59, 20),
        box(70, 110, 20),
        box(29, 59, 40),
      ],
    ],
    [
      "较窄的首尾字段不能掩盖中间两栏仅擦边",
      [
        box(29, 30, 0),
        box(70, 110, 0),
        box(0, 30, 20),
        box(29, 59, 40),
        box(29, 30, 60),
      ],
    ],
    [
      "中间合并两列",
      [box(0, 30, 0), box(45, 80, 0), box(0, 80, 20), box(0, 30, 40)],
    ],
    ["中间是单独缩进的段落", [box(0, 30, 0), box(45, 80, 20), box(0, 30, 40)]],
    ["缩进中行仅擦过上下两行", [box(0, 30, 0), box(45, 80, 9), box(0, 30, 18)]],
    ["行框交叠", [box(0, 30, 0), box(45, 80, 0), box(0, 30, 5)]],
    [
      "引擎读序回到上方",
      [box(0, 30, 20), box(45, 80, 20), box(0, 30, 0), box(0, 30, 40)],
    ],
    ["退化框", [box(0, 30, 0), box(45, 45, 0), box(0, 30, 20)]],
  ] as const)("does not offer a misleading column for %s", (_, boxes) => {
    expect(columnExclusions(boxes)).toBeUndefined();
  });
});
