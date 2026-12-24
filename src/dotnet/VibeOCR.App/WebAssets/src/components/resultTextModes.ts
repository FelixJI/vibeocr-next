import { isRecord } from "../app/valueGuards";

/**
 * 纯文本行结果的排版模式（与 Classic keep/merge/smart 对齐）。各模式的
 * 拼接文本由宿主在发布 lines 区块时预计算（modes，拼接权威）：raw 为
 * Runtime raw_text 原样，其余由宿主 StructuredResultClipboard 计算。
 * Web 只按 modes 选择展示与提交复制/导出，不实现拼接算法，避免双实现
 * 漂移；宿主未发布某模式时该模式禁用并回退基础展示。
 */
export type ResultTextMode = "raw" | "line" | "merged" | "smart";

export const RESULT_TEXT_MODES: readonly {
  readonly value: ResultTextMode;
  readonly label: string;
}[] = [
  { value: "raw", label: "原始" },
  { value: "line", label: "每行" },
  { value: "merged", label: "一段" },
  { value: "smart", label: "智能分段" },
];

/** Classic 低置信度阈值（<80% 标记；score 缺失为 unknown，不标记）。 */
export const LOW_CONFIDENCE_THRESHOLD = 0.8;

export interface ResultTextLine {
  readonly text: string;
  readonly score: number | null;
  readonly bbox: readonly [number, number, number, number] | null;
  readonly manuallyEdited?: boolean;
}

/** 宿主预计算的各模式文本（展示/复制的拼接权威）。 */
export type ResultTextModes = Partial<Record<ResultTextMode, string>>;

function isFiniteNumber(value: unknown): value is number {
  return typeof value === "number" && Number.isFinite(value);
}

/** 解析宿主发布的 lines（宿主已按非空白过滤，TS 不重复过滤保行号一致）。 */
export function parseResultLines(value: unknown): readonly ResultTextLine[] {
  if (!Array.isArray(value)) return [];
  const lines: ResultTextLine[] = [];
  for (const candidate of value) {
    // 校对命令按宿主行号提交。跳过坏行会把后续修改写入错误的行。
    if (
      !isRecord(candidate) ||
      typeof candidate.text !== "string" ||
      !candidate.text
    )
      return [];
    const raw = candidate.bbox;
    const bbox =
      Array.isArray(raw) &&
      raw.length === 4 &&
      raw.every(isFiniteNumber) &&
      raw[0]! >= 0 &&
      raw[1]! >= 0 &&
      raw[2]! <= 1000 &&
      raw[3]! <= 1000 &&
      raw[0]! < raw[2]! &&
      raw[1]! < raw[3]!
        ? ([raw[0]!, raw[1]!, raw[2]!, raw[3]!] as const)
        : null;
    // 有效 score 需在 0..1；超范围视为 unknown，不伪装数值。
    const score =
      isFiniteNumber(candidate.score) &&
      candidate.score >= 0 &&
      candidate.score <= 1
        ? candidate.score
        : null;
    lines.push({
      text: candidate.text,
      score,
      bbox,
      manuallyEdited: candidate.is_manually_edited === true,
    });
  }
  return lines;
}

export function parseResultModes(value: unknown): ResultTextModes {
  if (value === null || typeof value !== "object" || Array.isArray(value))
    return {};
  const candidate = value as Record<string, unknown>;
  const modes: ResultTextModes = {};
  for (const mode of ["raw", "line", "merged", "smart"] as const) {
    // 与宿主契约：所有 string 都是合法值（raw 可为空串）；缺失只用
    // undefined 表达，禁用/回退判断不得用 falsy。
    if (typeof candidate[mode] === "string")
      modes[mode] = candidate[mode] as string;
  }
  return modes;
}

export function isLowConfidence(score: number | null): boolean {
  return score !== null && score < LOW_CONFIDENCE_THRESHOLD;
}

export function confidenceLabel(score: number | null): string {
  return score === null
    ? "置信度: 无置信度"
    : `置信度: ${(score * 100).toFixed(1)}%`;
}

/** 模式文本的可悬停片段：lineIndex 仅在能无歧义对应宿主行时存在。 */
export interface ModeTextSegment {
  readonly text: string;
  readonly lineIndex?: number;
}

/** 依次消耗宿主原行，核实每个片段的来源，不在行内换行处拆行。
 * 独占完整显示行的原行可编辑，换行也可能来自相邻行粘贴的文本。
 * 任一处与宿主顺序不符时保留整段原文，不按文本相似性猜测。 */
function mapParagraphs(
  text: string,
  lines: readonly ResultTextLine[],
  mode: "smart" | "merged",
): readonly ModeTextSegment[] {
  const parts: ModeTextSegment[] = [];
  let offset = 0;
  let plainStart = 0;
  for (const [index, line] of lines.entries()) {
    const value = line.text;
    if (
      mode === "smart" &&
      index > 0 &&
      text.startsWith("\n\n", offset) &&
      !text.startsWith(value, offset)
    )
      offset += 2;
    if (!value || !text.startsWith(value, offset)) return [{ text }];
    const end = offset + value.length;
    if (
      (offset === 0 || text[offset - 1] === "\n") &&
      (end === text.length ||
        text[end] === "\n" ||
        text.startsWith("\r\n", end))
    ) {
      if (plainStart < offset)
        parts.push({ text: text.slice(plainStart, offset) });
      parts.push({ text: value, lineIndex: index });
      plainStart = end;
    }
    offset = end;
  }
  if (offset !== text.length) return [{ text }];
  if (plainStart < offset) parts.push({ text: text.slice(plainStart, offset) });
  return parts;
}

/** 把宿主预计算的模式文本映射为可悬停片段（raw/merged/smart 共用）。
 *  只做可证实的完整行映射，不做子串模糊匹配：
 *  1) 行序列与模式文本按 '\n' 拆分的整行序列完全一致（raw 的常规
 *     形态）时同序整段映射，重复行也按同序绑定；
 *  2) raw/未指定模式：仅“两侧都恰好出现一次的完整行文本”作唯一锚点
 *     绑定（宿主允许 raw 与 bbox 排序后的 lines 顺序不同，唯一文本与
 *     顺序无关）；
 *  3) smart/merged：宿主按行序严格拼接，文本唯一不能证明来源（多行
 *     拼接可能恰与某行相同），改为按行序证明各段是连续整行的拼接，
 *     仅对边界完整的原行绑定；对不上时保守不绑定；
 *  4) 其余拼接/改写后的行找不到完整行 —— 保留原文不高亮，不误亮。
 *  片段拼接恒等于原文，原文不做任何规范化。线性一次遍历。 */
export function mapModeTextLineSegments(
  modeText: string,
  lines: readonly ResultTextLine[],
  mode?: ResultTextMode,
): readonly ModeTextSegment[] {
  const segments = modeText.split("\n");
  // CRLF：匹配键忽略行尾 \r（Windows 原文行内容含 \r，宿主行不含），
  // 输出片段仍保留原字节，拼接恒等于原文。
  const segmentKeys = segments.map((text) =>
    text.endsWith("\r") ? text.slice(0, -1) : text,
  );
  const lineKeys = lines.map((line) =>
    line.text.endsWith("\r") ? line.text.slice(0, -1) : line.text,
  );
  const sameOrder =
    lineKeys.length === segmentKeys.length &&
    lineKeys.every((text, index) => text === segmentKeys[index]);
  // 模式文本整行下标 → 宿主行下标（仅可证实映射写入）。
  const segmentToLine = new Map<number, number>();
  if (sameOrder) {
    lineKeys.forEach((_, index) => segmentToLine.set(index, index));
  } else if (mode === "smart" || mode === "merged") {
    return mapParagraphs(modeText, lines, mode);
  } else {
    // 一次遍历建立两侧的唯一锚点（文本 → 下标；重复出现即标歧义 -1），
    // 不再逐行 indexOf 扫描（万行逆序原文下为 O(n²)）。
    const anchorIndexes = (keys: readonly string[]) => {
      const anchors = new Map<string, number>();
      keys.forEach((text, index) =>
        anchors.set(text, anchors.has(text) ? -1 : index),
      );
      return anchors;
    };
    const lineAnchors = anchorIndexes(lineKeys);
    for (const [text, segmentIndex] of anchorIndexes(segmentKeys)) {
      // 空文本与任一侧重复的文本无法证明对应关系，不猜顺序。
      if (!text || segmentIndex < 0) continue;
      const lineIndex = lineAnchors.get(text);
      if (lineIndex !== undefined && lineIndex >= 0)
        segmentToLine.set(segmentIndex, lineIndex);
    }
  }
  const result: ModeTextSegment[] = [];
  segments.forEach((text, index) => {
    // 行分隔符作为独立纯文本片段回填，拼接恒等于原文。
    if (index > 0) result.push({ text: "\n" });
    const lineIndex = segmentToLine.get(index);
    result.push(lineIndex === undefined ? { text } : { text, lineIndex });
  });
  return result;
}
