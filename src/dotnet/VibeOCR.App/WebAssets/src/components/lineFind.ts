import type { ResultTextLine } from "./resultTextModes";

/** 查找栏的当前条件：仅本地会话状态，不持久化，不改正文与导出。 */
export interface LineFindValue {
  /** 按字面量匹配的文字；去掉前后空白后为空则不构成条件。 */
  readonly query: string;
  /** 只核对含数字的行（半角与全角数字均计）。 */
  readonly digitsOnly: boolean;
}

/** 是否存在有效条件：仅空白文字视为无条件。 */
export function hasLineFindCondition(value: LineFindValue): boolean {
  return value.digitsOnly || value.query.trim() !== "";
}

// 仅在匹配时折叠全角 ASCII 和全角空格。保留 ① 等特殊字符和内部空白。
function foldWidthAndCase(text: string): string {
  return text
    .replace(/[\u3000\uFF01-\uFF5E]/g, (char) =>
      char === "\u3000"
        ? " "
        : String.fromCharCode(char.charCodeAt(0) - 0xfee0),
    )
    .toLowerCase();
}

/** 返回原始行下标。两项条件同时启用时取交集，分数不参与筛选。 */
export function matchingLineIndexes(
  lines: readonly ResultTextLine[],
  value: LineFindValue,
): readonly number[] {
  const query = foldWidthAndCase(value.query.trim());
  if (!query && !value.digitsOnly) return [];
  const indexes: number[] = [];
  for (const [index, line] of lines.entries()) {
    if (value.digitsOnly && !/[0-9０-９]/.test(line.text)) continue;
    if (query && !foldWidthAndCase(line.text).includes(query)) continue;
    indexes.push(index);
  }
  return indexes;
}
