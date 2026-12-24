import {
  isLowConfidence,
  type ModeTextSegment,
  type ResultTextLine,
  type ResultTextMode,
} from "./resultTextModes";

/** 低置信行的宿主行下标（宿主顺序）；缺分数或恰好 80% 不计。 */
export function lowConfidenceIndexes(
  lines: readonly ResultTextLine[],
): readonly number[] {
  return lines.flatMap((line, index) =>
    isLowConfidence(line.score) ? [index] : [],
  );
}

/**
 * 连续核对的下一个目标：以当前定位行为锚点，按宿主顺序取上一个/下一个
 * 低置信行，首尾循环。尚未定位时“下一个”从首个开始、“上一个”从末个
 * 开始；锚点行已不再是低置信（如校正后分数变化）时仍以它为界，不漏掉
 * 其后的目标，也不按失效的位置序号推算。
 */
export function nextLowConfidenceIndex(
  indexes: readonly number[],
  current: number | undefined,
  direction: 1 | -1,
): number | undefined {
  const first = indexes[0];
  if (first === undefined) return undefined;
  const last = indexes.at(-1)!;
  if (current === undefined) return direction > 0 ? first : last;
  const position = indexes.indexOf(current);
  if (position >= 0)
    return indexes[(position + direction + indexes.length) % indexes.length];
  const ahead = indexes.filter((index) =>
    direction > 0 ? index > current : index < current,
  );
  return ahead.length
    ? direction > 0
      ? ahead[0]!
      : ahead.at(-1)!
    : direction > 0
      ? first
      : last;
}

/**
 * 当前排版能否把目标行精确对应到可定位元素：每行模式按行下标恒可定位；
 * 原文/一段/智能分段仅当该行的模式文本片段无歧义对应到它时才可定位
 * （非同序的重复行、拼接或改写后的行不可），否则由调用方切换到每行模式。
 * segments 为当前模式文本经 mapModeTextLineSegments 得到的片段（调用方
 * 按结果与模式缓存，导航点击不重复映射）；宿主未发布该模式时为 undefined。
 */
export function canLocateLineInMode(
  index: number,
  mode: ResultTextMode,
  segments: readonly ModeTextSegment[] | undefined,
): boolean {
  if (mode === "line") return true;
  return (
    segments !== undefined &&
    segments.some((segment) => segment.lineIndex === index)
  );
}
