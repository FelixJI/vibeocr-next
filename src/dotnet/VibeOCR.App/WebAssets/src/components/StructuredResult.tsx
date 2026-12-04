import { Button } from "@fluentui/react-components";
import katex from "katex";
import {
  useEffect,
  useRef,
  useState,
  type MouseEvent,
  type ReactNode,
} from "react";
import { flushSync } from "react-dom";
import "katex/dist/katex.min.css";
import "./StructuredResult.css";
import { hasTextSelection, shouldRunDocumentCommand } from "../app/keyboard";
import { LineEditor } from "./LineEditor";
import { prepareTablePaste, type TableCellEdit } from "./tableClipboardPaste";
import { startEditOnEnterOrDoubleActivate } from "./lineEditorTrigger";
import {
  confidenceLabel,
  isLowConfidence,
  mapModeTextLineSegments,
  parseResultLines,
  parseResultModes,
  type ResultTextLine,
  type ResultTextMode,
  type ResultTextModes,
} from "./resultTextModes";

/** 宿主发布的结构化区块（形状宽松：type/text/table/lines/modes/image）。 */
interface Block {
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
    resource?: { url: string; mediaType: string };
  };
}

export type StructuredCopyFormat = "table" | "latex";

/**
 * 结构化区块的原生剪贴板复制：由宿主重读权威资源构建 TSV/HTML/LaTeX
 * 后写入平台剪贴板。blockIndex 必须是宿主原始数组下标（混排不漂移）。
 */
export type StructuredCopyHandler = (
  blockIndex: number,
  format: StructuredCopyFormat,
) => Promise<boolean>;

/** 表格子范围（含合并单元格交集裁剪）的原生复制，粘贴 Word/Excel。 */
export type CellsCopyHandler = (
  blockIndex: number,
  rowStart: number,
  rowEnd: number,
  columnStart: number,
  columnEnd: number,
) => Promise<boolean>;

/**
 * 行内联编辑提交：宿主校验资源仍为当前结果且旧行文本一致后改写权威
 * 行数据并重建 raw/markdown。返回 false 表示结果过期或文本漂移。
 */
export type LineEditHandler = (
  lineIndex: number,
  expectedOldText: string,
  newText: string,
) => Promise<boolean>;

type RangeEditHandler = (
  blockIndex: number,
  edits: readonly TableCellEdit[],
) => Promise<boolean>;

export type TableCellEditHandler = (
  blockIndex: number,
  row: number,
  column: number,
  expectedOldText: string,
  newText: string,
) => Promise<boolean>;

interface BlockEntry {
  readonly block: Block;
  /** 宿主原始数组下标：所有剪贴板/编辑命令的稳定标识。 */
  readonly index: number;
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

interface Cell {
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

function isTextBlock(block: Block): block is Block & { text: string } {
  return (
    typeof block.type === "string" &&
    !["table", "formula", "lines", "image", "chart"].includes(block.type) &&
    typeof block.text === "string"
  );
}

function Formula({
  text,
  onCopyLaTeX,
}: {
  readonly text: string;
  readonly onCopyLaTeX: () => void;
}) {
  let markup: string | undefined;
  try {
    markup = katex.renderToString(text, {
      displayMode: true,
      output: "mathml",
      throwOnError: true,
      trust: false,
      maxExpand: 100,
      macros: {},
    });
  } catch {
    /* Raw LaTeX remains visible below. */
  }
  return (
    <div className="structured-formula">
      {markup ? (
        <div
          className="formula-preview"
          dangerouslySetInnerHTML={{ __html: markup }}
        />
      ) : (
        <p className="form-note">公式无法渲染，原始 LaTeX 仍可复制。</p>
      )}
      <code>{text}</code>
      <Button size="small" onClick={onCopyLaTeX}>
        复制 LaTeX
      </Button>
    </div>
  );
}

/** 网格选区包括起止单元格的完整跨度；中途相交的单元格由宿主裁剪。 */
interface CellSelection {
  readonly rowStart: number;
  readonly rowEnd: number;
  readonly columnStart: number;
  readonly columnEnd: number;
}

function selectionRect(anchor: Cell, focus: Cell): CellSelection {
  return {
    rowStart: Math.min(anchor.row, focus.row),
    rowEnd:
      Math.max(anchor.row + anchor.rowspan, focus.row + focus.rowspan) - 1,
    columnStart: Math.min(anchor.column, focus.column),
    columnEnd:
      Math.max(anchor.column + anchor.colspan, focus.column + focus.colspan) -
      1,
  };
}

/** 语义与宿主范围复制一致：cell 矩形与选择矩形有交集即参与高亮。 */
function cellIntersectsSelection(
  cell: Cell,
  selection: CellSelection,
): boolean {
  return (
    cell.row <= selection.rowEnd &&
    cell.row + cell.rowspan - 1 >= selection.rowStart &&
    cell.column <= selection.columnEnd &&
    cell.column + cell.colspan - 1 >= selection.columnStart
  );
}

// shortcut: 超过宿主 MaxGridArea 的表格仅导出；有界预览/复制实现后再开放。
const MAX_TABLE_GRID_AREA = 10_000;
// 与 WorkbenchBridgeCodec 的结构化命令及单元格编辑参数上限一致。
const MAX_STRUCTURED_BLOCK_INDEX = 4095;
const MAX_CELL_EDIT_LENGTH = 10_000;

/** 表格网格放置：锚点单元格 + span 覆盖位 + 稀疏空位，保持列对齐。 */
function buildTableGrid(
  cells: readonly Cell[],
  rowCount: number,
  columnCount: number,
): (Cell | "covered" | null)[][] {
  const grid: (Cell | "covered" | null)[][] = Array.from(
    { length: rowCount },
    () => Array.from({ length: columnCount }, () => null),
  );
  for (const cell of cells) {
    for (let row = cell.row; row < cell.row + cell.rowspan; row += 1)
      for (
        let column = cell.column;
        column < cell.column + cell.colspan;
        column += 1
      )
        grid[row]![column] = "covered";
    grid[cell.row]![cell.column] = cell;
  }
  return grid;
}

// 取同一逻辑边界观测区间的中点。只有每条边界都有依据且相邻区间不重叠时
// 才应用原图列宽比例；未映射的表格继续使用浏览器自然排版。
function tableColumnWidths(
  table: NonNullable<Block["table"]>,
  cells: readonly Cell[],
): number[] | undefined {
  if (
    !["pixel", "normalized_1", "normalized_1000"].includes(
      String(table.coordinate_space),
    )
  )
    return;
  const edges = Array.from({ length: table.column_count + 1 }, () => ({
    min: Infinity,
    max: -Infinity,
  }));
  const observe = (index: number, x: number) => {
    const edge = edges[index]!;
    edge.min = Math.min(edge.min, x);
    edge.max = Math.max(edge.max, x);
  };
  for (const cell of cells) {
    const box = cell.bbox;
    if (
      !Array.isArray(box) ||
      box.length !== 4 ||
      !box.every((v: unknown) => typeof v === "number" && Number.isFinite(v)) ||
      box[0] >= box[2] ||
      box[1] >= box[3]
    )
      continue;
    observe(cell.column, box[0]);
    observe(cell.column + cell.colspan, box[2]);
  }
  if (
    edges.some(
      (edge, i) =>
        !Number.isFinite(edge.min) || (i > 0 && edge.min <= edges[i - 1]!.max),
    )
  )
    return;
  const positions = edges.map((edge) => (edge.min + edge.max) / 2);
  const total = positions[positions.length - 1]! - positions[0]!;
  if (!Number.isFinite(total) || total <= 0) return;
  const widths = positions
    .slice(1)
    .map((position, i) => ((position - positions[i]!) / total) * 100);
  return widths.every((width) => width > 0) ? widths : undefined;
}

function TableBlock({
  block,
  blockIndex,
  ordinal,
  onCopy,
  onCopyCells,
  onStartEdit,
  onUpdateTableCells,
  activeEditor,
}: {
  readonly block: Block;
  readonly blockIndex: number;
  readonly ordinal: number;
  readonly onCopy: StructuredCopyHandler;
  readonly onCopyCells?: CellsCopyHandler;
  readonly onStartEdit?: (
    cell: Cell,
    trigger: HTMLTableCellElement,
    initialDraft?: string,
  ) => void;
  readonly onUpdateTableCells?: RangeEditHandler;
  readonly activeEditor?: { cell: Cell; content: ReactNode };
}) {
  const [range, setRange] = useState<{ anchor: Cell; focus: Cell }>();
  const [cellsError, setCellsError] = useState(false);
  const [pasteNotice, setPasteNotice] = useState<{
    text: string;
    error: boolean;
  }>();
  const tableRef = useRef<HTMLTableElement>(null);
  const cells = tableCells(block);
  const table = block.table!;
  const dimensionsTooLarge =
    table.row_count > 1000 || table.column_count > 1000;
  const gridTooLarge =
    dimensionsTooLarge ||
    table.row_count * table.column_count > MAX_TABLE_GRID_AREA;
  const supportedBlock = blockIndex <= MAX_STRUCTURED_BLOCK_INDEX;
  const hostActionsAvailable = supportedBlock && !gridTooLarge;
  const widths = gridTooLarge ? undefined : tableColumnWidths(table, cells);
  const selection = range && selectionRect(range.anchor, range.focus);
  const selectCell = (cell: Cell, shiftKey: boolean) =>
    setRange({ anchor: (shiftKey && range?.anchor) || cell, focus: cell });
  // 拖选：按住左键划过单元格时以锚点矩形扩展（与 Shift+单击同语义）。
  const dragOver = (cell: Cell, buttons: number) => {
    if ((buttons & 1) !== 0 && range) setRange({ ...range, focus: cell });
  };
  // 键盘选择：Enter/空格设锚点，方向键移动焦点，Shift+方向扩展选择。
  const moveFocus = (
    cell: Cell,
    rowDelta: number,
    columnDelta: number,
    shiftKey: boolean,
  ) => {
    let row = cell.row + rowDelta * (rowDelta > 0 ? cell.rowspan : 1);
    let column =
      cell.column + columnDelta * (columnDelta > 0 ? cell.colspan : 1);
    let target: Cell | undefined;
    while (
      row >= 0 &&
      row < block.table!.row_count &&
      column >= 0 &&
      column < block.table!.column_count
    ) {
      target = cells.find(
        (candidate) =>
          row >= candidate.row &&
          row < candidate.row + candidate.rowspan &&
          column >= candidate.column &&
          column < candidate.column + candidate.colspan,
      );
      if (target) break;
      row += rowDelta;
      column += columnDelta;
    }
    if (!target) return;
    setRange({
      anchor: shiftKey ? (range?.anchor ?? cell) : target,
      focus: target,
    });
    tableRef.current
      ?.querySelector<HTMLTableCellElement>(
        `[data-row="${target.row}"][data-column="${target.column}"]`,
      )
      ?.focus();
  };
  const copyCells = async (rect: CellSelection) => {
    if (!onCopyCells) return;
    setCellsError(false);
    const copied = await onCopyCells(
      blockIndex,
      rect.rowStart,
      rect.rowEnd,
      rect.columnStart,
      rect.columnEnd,
    );
    // 失败不静默：与整表复制同一可见错误边界。
    setCellsError(!copied);
  };
  const cellHandlers = (cell: Cell) => {
    const startEdit =
      cell.text.length <= MAX_CELL_EDIT_LENGTH ? onStartEdit : undefined;
    return {
      onDoubleClick: (event: MouseEvent<HTMLTableCellElement>) =>
        startEdit?.(cell, event.currentTarget),
      onPaste: (event: React.ClipboardEvent<HTMLTableCellElement>) => {
        if (!onStartEdit && !onUpdateTableCells) return;
        const multi =
          !!range &&
          (range.anchor.row !== range.focus.row ||
            range.anchor.column !== range.focus.column);
        const rect = multi && selection ? selection : selectionRect(cell, cell);
        const plan = prepareTablePaste(
          event.clipboardData.getData("text/html"),
          event.clipboardData.getData("text/plain"),
          {
            row_count: table.row_count,
            column_count: table.column_count,
            cells,
          },
          rect,
          multi,
        );
        setPasteNotice(undefined);
        if (plan.kind !== "text") {
          event.preventDefault();
          if (plan.kind === "error")
            setPasteNotice({ text: plan.message, error: true });
          else if (!plan.edits.length)
            setPasteNotice({ text: "粘贴内容与当前表格相同。", error: false });
          else if (!onUpdateTableCells && plan.singleCell && startEdit)
            startEdit(cell, event.currentTarget, plan.edits[0]!.newText);
          else if (!onUpdateTableCells)
            setPasteNotice({
              text: "当前无法粘贴表格区域，请结束编辑并确认宿主支持范围编辑。",
              error: true,
            });
          else {
            const failed = () =>
              setPasteNotice({
                text: "表格粘贴失败，请确认结果仍有效，并按需缩小范围后重试。",
                error: true,
              });
            void onUpdateTableCells(blockIndex, plan.edits).then((applied) => {
              if (!applied) failed();
            }, failed);
          }
          return;
        }
        if (multi && event.clipboardData.types.includes("text/plain")) {
          setPasteNotice({
            text: "多格选区需要相同尺寸的表格内容。",
            error: true,
          });
          return;
        }
        if (!startEdit || !event.clipboardData.types.includes("text/plain"))
          return;
        const trigger = event.currentTarget;
        // 在浏览器执行默认粘贴前聚焦编辑框，让文本替换和撤销归原生输入控件。
        flushSync(() => startEdit(cell, trigger));
      },
      onClick: (event: MouseEvent) => selectCell(cell, event.shiftKey),
      onMouseDown: (event: MouseEvent<HTMLTableCellElement>) => {
        // 阻止拖选时的原生文本选中，保持矩形选择语义。
        if (event.button !== 0) return;
        event.preventDefault();
        event.currentTarget.focus();
        selectCell(cell, event.shiftKey);
      },
      onMouseEnter: (event: MouseEvent) => dragOver(cell, event.buttons),
      onKeyDown: (event: React.KeyboardEvent<HTMLTableCellElement>) => {
        if (event.key === "F2" && startEdit) {
          event.preventDefault();
          startEdit(cell, event.currentTarget);
          return;
        }
        if (
          event.key.toLowerCase() === "c" &&
          (event.ctrlKey || event.metaKey) &&
          !event.shiftKey &&
          !event.altKey &&
          !event.repeat &&
          onCopyCells &&
          shouldRunDocumentCommand(event.nativeEvent) &&
          !hasTextSelection()
        ) {
          event.preventDefault();
          void copyCells(
            selection && cellIntersectsSelection(cell, selection)
              ? selection
              : selectionRect(cell, cell),
          );
          return;
        }
        if (event.key === "Enter" || event.key === " ") {
          event.preventDefault();
          selectCell(cell, event.shiftKey);
          return;
        }
        const deltas: Record<string, [number, number]> = {
          ArrowUp: [-1, 0],
          ArrowDown: [1, 0],
          ArrowLeft: [0, -1],
          ArrowRight: [0, 1],
        };
        const delta = deltas[event.key];
        if (delta && onCopyCells) {
          event.preventDefault();
          moveFocus(cell, delta[0], delta[1], event.shiftKey);
        }
      },
    };
  };
  return (
    <section className="structured-block" aria-label={`表格 ${ordinal}`}>
      <header className="structured-block-header">
        <strong>表格 {ordinal}</strong>
        {hostActionsAvailable && (
          <Button size="small" onClick={() => void onCopy(blockIndex, "table")}>
            复制表格 HTML / TSV
          </Button>
        )}
        {onCopyCells && hostActionsAvailable && selection && (
          <Button size="small" onClick={() => void copyCells(selection)}>
            复制所选单元格
          </Button>
        )}
      </header>
      {gridTooLarge ? (
        <p className="form-note" role="note">
          {dimensionsTooLarge
            ? "表格超过 1000 行或 1000 列，请使用导出获取完整内容。"
            : `表格较大（超过 ${MAX_TABLE_GRID_AREA} 格），暂不支持预览与剪贴板复制，请使用导出获取完整内容。`}
        </p>
      ) : (
        <div className="structured-table-scroll">
          <table
            ref={tableRef}
            className={widths ? "table-source-widths" : undefined}
            style={
              widths ? { minWidth: `${table.column_count * 3}rem` } : undefined
            }
          >
            {widths && (
              <colgroup>
                {widths.map((width, column) => (
                  <col key={column} style={{ width: `${width}%` }} />
                ))}
              </colgroup>
            )}
            <tbody>
              {buildTableGrid(cells, table.row_count, table.column_count).map(
                (row, rowNumber) => (
                  <tr key={rowNumber}>
                    {row.map((placed, columnNumber) => {
                      if (placed === "covered") return null; // 由锚点 span 覆盖。
                      if (placed === null)
                        // 稀疏空位：非交互占位保持列对齐。
                        return (
                          <td
                            key={columnNumber}
                            className="cell-empty"
                            data-row={rowNumber}
                            data-column={columnNumber}
                          />
                        );
                      const cell = placed;
                      const selected =
                        selection && cellIntersectsSelection(cell, selection);
                      const editor =
                        activeEditor?.cell.row === cell.row &&
                        activeEditor.cell.column === cell.column
                          ? activeEditor.content
                          : undefined;
                      const CellTag = cell.is_header ? "th" : "td";
                      return (
                        <CellTag
                          key={columnNumber}
                          rowSpan={cell.rowspan}
                          colSpan={cell.colspan}
                          className={selected ? "cell-selected" : undefined}
                          data-row={cell.row}
                          data-column={cell.column}
                          tabIndex={supportedBlock ? 0 : undefined}
                          {...(editor || !supportedBlock
                            ? {}
                            : cellHandlers(cell))}
                        >
                          {editor ?? cell.text}
                        </CellTag>
                      );
                    })}
                  </tr>
                ),
              )}
            </tbody>
          </table>
        </div>
      )}
      {!gridTooLarge && !supportedBlock && (
        <p className="form-note" role="note">
          桌面端仅支持编辑和结构化复制前 {MAX_STRUCTURED_BLOCK_INDEX + 1}{" "}
          个结果区块。可选中文字复制，或导出完整表格。
        </p>
      )}
      {hostActionsAvailable &&
        onStartEdit &&
        cells.some((cell) => cell.text.length > MAX_CELL_EDIT_LENGTH) && (
          <p className="form-note" role="note">
            原文超过 {MAX_CELL_EDIT_LENGTH} 个 UTF-16
            代码单元的单元格只读，仍可复制或导出。
          </p>
        )}
      {hostActionsAvailable && (onCopyCells || onStartEdit) && (
        <p className="form-note">
          {onCopyCells &&
            "单击、拖选或方向键选择范围，Shift 扩展选择，Ctrl+C 复制。"}
          {(onStartEdit || activeEditor) &&
            "双击或按 F2 编辑，选中单格可直接粘贴文本。"}
          {onUpdateTableCells && "可从表格软件粘贴到起始单元格或同尺寸选区。"}
        </p>
      )}
      {pasteNotice && (
        <p className="form-note" role={pasteNotice.error ? "alert" : "status"}>
          {pasteNotice.text}
        </p>
      )}
      {cellsError && (
        <p role="alert" className="form-note">
          复制所选单元格失败：系统剪贴板暂不可用或结果已失效，请重试。
        </p>
      )}
    </section>
  );
}

function LinesBlock({
  lines,
  modes,
  mode,
  onUpdateLine,
  onEditingChange,
  highlightLineIndex,
  onHoverLine,
  activateLineRequest,
}: {
  readonly lines: readonly ResultTextLine[];
  readonly modes: ResultTextModes;
  readonly mode: ResultTextMode;
  readonly onUpdateLine?: LineEditHandler;
  readonly onEditingChange?: (editing: boolean) => void;
  /** 双向高亮：左侧图上行框悬停时对应行加亮（同一宿主行下标）。 */
  readonly highlightLineIndex?: number;
  readonly onHoverLine?: (index: number | undefined) => void;
  /** 左侧 bbox 双击的跳转编辑请求（宿主行下标）：每次新对象触发一次，
   * 对应行滚动到视野并直接进入编辑；行下标越界时忽略。 */
  readonly activateLineRequest?: { index: number };
}) {
  const [editing, setEditing] = useState<number | undefined>(undefined);
  const [consumedRequest, setConsumedRequest] = useState<
    { index: number } | undefined
  >(undefined);
  const listRef = useRef<HTMLOListElement | null>(null);
  useEffect(() => {
    if (editing === undefined) return;
    onEditingChange?.(true);
    return () => onEditingChange?.(false);
  }, [editing, onEditingChange]);
  const knownScores = lines.filter((line) => line.score !== null);
  const lowCount = lines.filter((line) => isLowConfidence(line.score)).length;
  // 展示用宿主预计算的模式文本（拼接权威）；缺失时由页级选择器禁用，
  // 这里仅回退基础逐行内容。
  const modeText = modes[mode];
  // 跳转请求消费在 render 期派生调整（同页级 hover 绑定先例）：新对象
  // 即新请求，越界下标忽略；编辑框由 LineEditor 自行聚焦全选。
  // 与行内双击/Enter 入口同一编辑保护：正在编辑（含保存请求进行中）
  // 时不切换目标行，静默保留当前草稿；请求仍消费并滚动定位目标行。
  if (activateLineRequest && activateLineRequest !== consumedRequest) {
    setConsumedRequest(activateLineRequest);
    if (
      editing === undefined &&
      activateLineRequest.index >= 0 &&
      activateLineRequest.index < lines.length
    ) {
      setEditing(activateLineRequest.index);
    }
  }
  // 滚动定位是副作用：待行列表按新状态真实挂载后滚动目标行进视野。
  useEffect(() => {
    if (!consumedRequest) return;
    listRef.current?.children
      .item(consumedRequest.index)
      ?.scrollIntoView({ block: "nearest" });
  }, [consumedRequest]);
  const renderLineEditor = (index: number, line: ResultTextLine) => (
    <LineEditor
      label={`编辑第 ${index + 1} 行`}
      initialText={line.text}
      onSubmit={async (newText) => {
        const applied = await onUpdateLine!(index, line.text, newText);
        if (applied) setEditing(undefined);
        return applied;
      }}
      onCancel={() => setEditing(undefined)}
    />
  );
  return (
    <section className="structured-block" aria-label="识别行文本">
      <p className="result-lines-summary">
        共 {lines.length} 行
        {knownScores.length > 0
          ? `，低置信（<80%）${lowCount} 个`
          : "，本引擎未提供置信度"}
      </p>
      {mode === "line" || modeText === undefined ? (
        <ol className="result-lines-list" ref={listRef}>
          {lines.map((line, index) => {
            const editable = onUpdateLine !== undefined;
            // 正在编辑的行不装触发器：编辑框事件不经父级 li。
            const trigger =
              editable && editing !== index
                ? startEditOnEnterOrDoubleActivate(() => {
                    if (editing === undefined) setEditing(index);
                  })
                : undefined;
            return (
              <li
                key={index}
                className={[
                  "result-line",
                  isLowConfidence(line.score) ? "line-low-confidence" : "",
                  line.manuallyEdited ? "line-edited" : "",
                  highlightLineIndex === index ? "line-hovered" : "",
                ]
                  .filter(Boolean)
                  .join(" ")}
                title={confidenceLabel(line.score)}
                onMouseEnter={() => onHoverLine?.(index)}
                onMouseLeave={() => onHoverLine?.(undefined)}
                {...trigger}
              >
                {editing === index && editable ? (
                  renderLineEditor(index, line)
                ) : (
                  <>
                    {line.text}
                    {editable && (
                      <span className="result-line-hint">
                        双击或 Enter 编辑
                      </span>
                    )}
                  </>
                )}
              </li>
            );
          })}
        </ol>
      ) : (
        <pre className="result-document">
          {/* 原文（宿主拼接权威）整段保留：仅能精确映射的行文本拆为
              可悬停 span；无法精确对应（改写/重排）的行不高亮不误亮。 */}
          {mapModeTextLineSegments(modeText, lines).map((segment, position) =>
            segment.lineIndex === undefined ? (
              segment.text
            ) : editing === segment.lineIndex && onUpdateLine ? (
              <span key={position}>
                {renderLineEditor(segment.lineIndex, lines[segment.lineIndex]!)}
              </span>
            ) : (
              <span
                key={position}
                {...(onUpdateLine && editing === undefined
                  ? startEditOnEnterOrDoubleActivate(() =>
                      setEditing(segment.lineIndex),
                    )
                  : undefined)}
                className={
                  highlightLineIndex === segment.lineIndex
                    ? "result-raw-line line-hovered"
                    : "result-raw-line"
                }
                onMouseEnter={() => onHoverLine?.(segment.lineIndex)}
                onMouseLeave={() => onHoverLine?.(undefined)}
              >
                {segment.text}
              </span>
            ),
          )}
        </pre>
      )}
    </section>
  );
}

/**
 * 阅读顺序统一渲染：按宿主原始 blocks 顺序展示实际文本/公式/表格/
 * 图片/行列表内容，专属剪贴板动作在块旁；全局复制/导出与排版模式
 * 选择在页级工具栏（RecognitionPage），不在此重复堆叠。
 */
export function StructuredResult({
  source,
  onCopy,
  onCopyCells,
  onUpdateLine,
  onUpdateTableCell,
  onUpdateTableCells,
  onTableEditingChange,
  onEditingChange,
  highlightLineIndex,
  onHoverLine,
  activateLineRequest,
  mode = "raw",
}: {
  readonly source: string;
  readonly onCopy: StructuredCopyHandler;
  readonly onCopyCells?: CellsCopyHandler;
  readonly onUpdateLine?: LineEditHandler;
  readonly onUpdateTableCell?: TableCellEditHandler;
  readonly onUpdateTableCells?: RangeEditHandler;
  readonly onTableEditingChange?: (editing: boolean) => void;
  readonly onEditingChange?: (editing: boolean) => void;
  /** 双向高亮：与左侧校对图共享的悬停行下标（仅 lines 块消费）。 */
  readonly highlightLineIndex?: number;
  readonly onHoverLine?: (index: number | undefined) => void;
  /** 左侧 bbox 双击的跳转编辑请求（仅 lines 块消费，见 LinesBlock）。 */
  readonly activateLineRequest?: { index: number };
  /** 页级排版模式（lines 块展示形态；非 lines 块不受影响）。 */
  readonly mode?: ResultTextMode;
}) {
  const entries = blocksFrom(source);
  const linesEntry = entries.find(
    (entry) => entry.block.type === "lines" && Array.isArray(entry.block.lines),
  );
  const lines = parseResultLines(linesEntry?.block.lines);
  const lineModes = parseResultModes(linesEntry?.block.modes);
  const [copyFailed, setCopyFailed] = useState(false);
  const [cellEdit, setCellEdit] = useState<{
    blockIndex: number;
    cell: Cell;
    trigger: HTMLTableCellElement;
    initialDraft?: string;
  }>();
  const [pasting, setPasting] = useState(false);
  const submitRange: RangeEditHandler | undefined =
    !onUpdateTableCells || cellEdit || pasting
      ? undefined
      : async (block, edits) => {
          setPasting(true);
          try {
            return await onUpdateTableCells(block, edits);
          } finally {
            setPasting(false);
          }
        };
  const closeCell = () => {
    cellEdit?.trigger.focus();
    setCellEdit(undefined);
    onTableEditingChange?.(false);
  };
  const copy = async (
    blockIndex: number,
    format: StructuredCopyFormat,
  ): Promise<boolean> => {
    setCopyFailed(false);
    const copied = await onCopy(blockIndex, format);
    setCopyFailed(!copied);
    return copied;
  };
  let tableOrdinal = 0;
  // 表格显示序号与宿主 blockIndex 分离：序号仅用于标签，命令一律用
  // 原始下标。预计算映射避免渲染循环内可变量。
  const tableOrdinals = new Map<number, number>();
  for (const { block, index } of entries) {
    if (block.type === "table" && tableCells(block).length > 0) {
      tableOrdinal += 1;
      tableOrdinals.set(index, tableOrdinal);
    }
  }
  return (
    <div className="structured-result">
      {entries.map(({ block, index }) => {
        if (block.type === "lines" && Array.isArray(block.lines)) {
          return lines.length > 0 ? (
            <LinesBlock
              key={index}
              lines={lines}
              modes={lineModes}
              mode={mode}
              onUpdateLine={cellEdit || pasting ? undefined : onUpdateLine}
              onEditingChange={onEditingChange}
              highlightLineIndex={highlightLineIndex}
              onHoverLine={onHoverLine}
              activateLineRequest={activateLineRequest}
            />
          ) : null;
        }
        if (block.type === "table" && tableOrdinals.has(index)) {
          return (
            <TableBlock
              key={index}
              block={block}
              blockIndex={index}
              ordinal={tableOrdinals.get(index)!}
              onCopy={copy}
              onCopyCells={onCopyCells}
              onUpdateTableCells={submitRange}
              onStartEdit={
                onUpdateTableCell && !cellEdit && !pasting
                  ? (cell, trigger, initialDraft) => {
                      setCellEdit({
                        blockIndex: index,
                        cell,
                        trigger,
                        initialDraft,
                      });
                      onTableEditingChange?.(true);
                    }
                  : undefined
              }
              activeEditor={
                cellEdit?.blockIndex === index && onUpdateTableCell
                  ? {
                      cell: cellEdit.cell,
                      content: (
                        <LineEditor
                          label={`编辑第 ${cellEdit.cell.row + 1} 行第 ${cellEdit.cell.column + 1} 列`}
                          initialText={cellEdit.cell.text}
                          initialDraft={cellEdit.initialDraft}
                          lengthLimit={MAX_CELL_EDIT_LENGTH}
                          errorMessage="保存失败，请确认识别结果仍有效。草稿已保留。"
                          onSubmit={async (newText) => {
                            const { row, column, text } = cellEdit.cell;
                            const applied = await onUpdateTableCell(
                              index,
                              row,
                              column,
                              text,
                              newText,
                            );
                            if (applied) closeCell();
                            return applied;
                          }}
                          onCancel={closeCell}
                        />
                      ),
                    }
                  : undefined
              }
            />
          );
        }
        if (block.type === "formula" && typeof block.text === "string") {
          return (
            <section key={index} className="structured-block" aria-label="公式">
              <Formula
                text={block.text}
                onCopyLaTeX={() => void copy(index, "latex")}
              />
            </section>
          );
        }
        if (block.type === "image" || block.type === "chart" || block.image) {
          // 图片预览旁保留非空识别文本（图表内容/图片说明/印章文字），资产失效也不丢。
          const imageText =
            typeof block.text === "string" && block.text.length > 0
              ? block.text
              : undefined;
          return (
            <section key={index} className="structured-block">
              {block.image?.resource ? (
                <img
                  className="structured-image"
                  src={block.image.resource.url}
                  alt="文档图像区块"
                />
              ) : (
                <p className="form-note">
                  图片不可用：{block.image?.reason ?? "资源缺失"}
                </p>
              )}
              {imageText !== undefined && (
                <p className="structured-text">{imageText}</p>
              )}
            </section>
          );
        }
        if (isTextBlock(block)) {
          return (
            <p key={index} className="structured-text">
              {block.text}
            </p>
          );
        }
        return null;
      })}
      {copyFailed && (
        <p role="alert" className="form-note">
          复制失败：系统剪贴板暂不可用或结果已失效，请重试。
        </p>
      )}
    </div>
  );
}
