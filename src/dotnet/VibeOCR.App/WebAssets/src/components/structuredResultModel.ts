import { isCount, isRecord } from "../app/valueGuards";
import { renderWorkEnd, renderWorkStart } from "./renderWorkProbe";
import {
  parseResultLines,
  parseResultModes,
  type ResultTextLine,
  type ResultTextModes,
} from "./resultTextModes";

export interface Cell {
  row: number;
  column: number;
  rowspan: number;
  colspan: number;
  text: string;
  is_header?: boolean;
  bbox?: unknown;
}

export interface Block {
  type: string;
  text?: string;
  table?: {
    row_count: number;
    column_count: number;
    coordinate_space?: string;
    cells: readonly Cell[];
  };
  lines?: unknown;
  modes?: unknown;
  image?: {
    reason?: string;
    resource?: { url: string; mediaType: string; byteLength?: number };
  };
}

interface BlockEntry {
  readonly block: Block;
  /** 原始下标供宿主复制与编辑，跳过无效区块不改变后续下标。 */
  readonly index: number;
  readonly ordinal?: number;
}

function parseTable(value: unknown): Block["table"] {
  if (!isRecord(value) || value.schema_version !== 1) return undefined;
  const { row_count, column_count, coordinate_space, cells } = value;
  if (
    !isCount(row_count) ||
    row_count === 0 ||
    !isCount(column_count) ||
    column_count === 0 ||
    !Array.isArray(cells)
  )
    return undefined;
  const valid: Cell[] = [];
  for (const item of cells) {
    if (!isRecord(item)) continue;
    const { row, column, rowspan, colspan, text, is_header, bbox } = item;
    if (
      !isCount(row) ||
      !isCount(column) ||
      !isCount(rowspan) ||
      !isCount(colspan) ||
      !rowspan ||
      !colspan ||
      row + rowspan > row_count ||
      column + colspan > column_count ||
      typeof text !== "string"
    )
      continue;
    valid.push({
      row,
      column,
      rowspan,
      colspan,
      text,
      is_header: is_header === true,
      bbox,
    });
  }
  if (!valid.length) return undefined;
  return {
    row_count,
    column_count,
    coordinate_space:
      typeof coordinate_space === "string" ? coordinate_space : undefined,
    cells: valid,
  };
}

type ImageUrls = Readonly<Record<string, unknown>>;

function parseImage(value: unknown, imageUrls?: ImageUrls): Block["image"] {
  if (!isRecord(value)) return undefined;
  const { resource, reason } = value;
  if (isRecord(resource)) {
    const { url, mediaType, byteLength } = resource;
    if (
      typeof url === "string" &&
      url &&
      typeof mediaType === "string" &&
      mediaType.startsWith("image/") &&
      (byteLength === undefined || isCount(byteLength))
    ) {
      const replacement = imageUrls?.[url];
      if (replacement === "") return { reason: "配图已失效，仍可核对文字。" };
      return {
        resource: {
          url: typeof replacement === "string" ? replacement : url,
          mediaType,
          byteLength,
        },
      };
    }
  }
  return { reason: typeof reason === "string" ? reason : undefined };
}

function blocksFrom(
  value: string,
  imageUrls?: ImageUrls,
): readonly BlockEntry[] | undefined {
  let parsed: unknown;
  try {
    parsed = JSON.parse(value);
  } catch {
    return undefined;
  }
  if (!Array.isArray(parsed)) return undefined;
  const entries: BlockEntry[] = [];
  let ordinal = 0;
  parsed.forEach((item: unknown, index) => {
    if (
      !isRecord(item) ||
      typeof item.type !== "string" ||
      ["seal", "retired"].includes(item.type.toLowerCase())
    )
      return;
    const { type, lines, modes } = item;
    const text = typeof item.text === "string" ? item.text : undefined;
    const table = type === "table" ? parseTable(item.table) : undefined;
    const image = parseImage(item.image, imageUrls);
    if (
      !table &&
      !image &&
      !text &&
      type !== "image" &&
      type !== "chart" &&
      type !== "lines" &&
      type !== "table"
    )
      return;
    entries.push({
      block: { type, text, lines, modes, image, table },
      index,
      ordinal: table ? ++ordinal : undefined,
    });
  });
  return entries;
}

export interface StructuredResultModel {
  readonly valid: boolean;
  readonly entries: readonly BlockEntry[];
  readonly linesInfo: {
    readonly hasLines: boolean;
    readonly lines: readonly ResultTextLine[];
    readonly modes: ResultTextModes;
  };
}

export function projectStructuredResult(
  source: string,
  imageUrls?: ImageUrls,
): StructuredResultModel {
  const started = renderWorkStart();
  const parsed = blocksFrom(source, imageUrls);
  // 行编辑没有区块下标，只有宿主发布的唯一、完整的行列表能安全参与校对。
  const lineBlocks =
    parsed?.filter(({ block }) => block.type === "lines") ?? [];
  const linesBlock = lineBlocks.length === 1 ? lineBlocks[0]?.block : undefined;
  const lines = parseResultLines(linesBlock?.lines);
  const valid =
    parsed !== undefined && (!lineBlocks.length || lines.length > 0);
  const linesInfo = {
    hasLines: lines.length > 0,
    lines,
    modes: parseResultModes(linesBlock?.modes),
  };
  renderWorkEnd("result.parse", started);
  return { valid, entries: valid ? parsed : [], linesInfo };
}
