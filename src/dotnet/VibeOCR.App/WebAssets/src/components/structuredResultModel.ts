import { renderWorkEnd, renderWorkStart } from "./renderWorkProbe";
import {
  parseResultLines,
  parseResultModes,
  type ResultTextLine,
  type ResultTextModes,
} from "./resultTextModes";

/** 宿主发布的结构化区块（形状宽松：type/text/table/lines/modes/image）。 */
export interface Block {
  type?: unknown;
  text?: unknown;
  table?: {
    schema_version: number;
    row_count: number;
    column_count: number;
    coordinate_space?: unknown;
    cells: Cell[];
  };
  lines?: unknown;
  modes?: unknown;
  image?: {
    available?: boolean;
    reason?: string;
    resource?: { url: string; mediaType: string; byteLength?: number };
  };
}

interface BlockEntry {
  readonly block: Block;
  /** 宿主原始数组下标：所有剪贴板/编辑命令的稳定标识。 */
  readonly index: number;
  readonly table?: {
    readonly cells: readonly Cell[];
    readonly ordinal: number;
  };
}

/**
 * 解析结构化结果并保留宿主原始下标：无效条目不渲染但仍占位，避免
 * table/formula/lines 的 blockIndex 相对宿主数组漂移。
 */
function blocksFrom(value: string): readonly BlockEntry[] {
  let parsed: unknown;
  try {
    parsed = JSON.parse(value);
  } catch {
    return [];
  }
  if (!Array.isArray(parsed)) return [];
  const entries: BlockEntry[] = [];
  parsed.forEach((item, index) => {
    if (item !== null && typeof item === "object" && !Array.isArray(item)) {
      if (
        !["seal", "retired"].includes(
          String((item as Block).type).toLowerCase(),
        )
      )
        entries.push({ block: item as Block, index });
    }
  });
  return entries;
}

export interface Cell {
  row: number;
  column: number;
  rowspan: number;
  colspan: number;
  text: string;
  is_header?: boolean;
  bbox?: unknown;
}

function tableCells(block: Block): Cell[] {
  const table = block.table;
  if (
    !table ||
    table.schema_version !== 1 ||
    !Number.isSafeInteger(table.row_count) ||
    !Number.isSafeInteger(table.column_count) ||
    table.row_count < 1 ||
    table.column_count < 1 ||
    !Array.isArray(table.cells)
  )
    return [];
  return table.cells.filter(
    (cell) =>
      cell !== null &&
      typeof cell === "object" &&
      Number.isSafeInteger(cell.row) &&
      Number.isSafeInteger(cell.column) &&
      Number.isSafeInteger(cell.rowspan) &&
      Number.isSafeInteger(cell.colspan) &&
      cell.row >= 0 &&
      cell.column >= 0 &&
      cell.rowspan >= 1 &&
      cell.colspan >= 1 &&
      cell.row + cell.rowspan <= table.row_count &&
      cell.column + cell.colspan <= table.column_count &&
      typeof cell.text === "string",
  );
}

export interface StructuredResultModel {
  readonly entries: readonly BlockEntry[];
  readonly linesInfo: {
    readonly hasLines: boolean;
    readonly lines: readonly ResultTextLine[];
    readonly modes: ResultTextModes;
  };
}

export function projectStructuredResult(source: string): StructuredResultModel {
  const started = renderWorkStart();
  let ordinal = 0;
  const entries = blocksFrom(source).map((entry): BlockEntry => {
    if (entry.block.type !== "table") return entry;
    const cells = tableCells(entry.block);
    return cells.length
      ? { ...entry, table: { cells, ordinal: ++ordinal } }
      : entry;
  });
  const linesBlock = entries.find(
    ({ block }) => block.type === "lines" && Array.isArray(block.lines),
  )?.block;
  const linesInfo = {
    hasLines: linesBlock !== undefined,
    lines: parseResultLines(linesBlock?.lines),
    modes: parseResultModes(linesBlock?.modes),
  };
  renderWorkEnd("result.parse", started);
  return { entries, linesInfo };
}
