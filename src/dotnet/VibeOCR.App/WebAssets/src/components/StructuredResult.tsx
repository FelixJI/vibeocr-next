import { Button } from "@fluentui/react-components";
import katex from "katex";
import {
  useContext,
  useEffect,
  useLayoutEffect,
  useMemo,
  useRef,
  useState,
  type MouseEvent,
  type ReactNode,
} from "react";
import { flushSync } from "react-dom";
import "katex/dist/katex.min.css";
import "./StructuredResult.css";
import { hasTextSelection, shouldRunDocumentCommand } from "../app/keyboard";
import { InlineResultEditing, canRestoreLineFocus } from "./resultHistory";
import { LineEditor } from "./LineEditor";
import { prepareTablePaste, type TableCellEdit } from "./tableClipboardPaste";
import { startEditOnEnterOrDoubleActivate } from "./lineEditorTrigger";
import { renderWorkEnd, renderWorkStart } from "./renderWorkProbe";
import {
  projectStructuredResult,
  type Block,
  type Cell,
  type StructuredResultModel,
} from "./structuredResultModel";
import {
  confidenceLabel,
  isLowConfidence,
  mapModeTextLineSegments,
  type ResultTextLine,
  type ResultTextMode,
  type ResultTextModes,
} from "./resultTextModes";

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
 * trigger 区分显式保存与失焦保存：后者不得在发布后夺回焦点。
 */
export type LineEditHandler = (
  lineIndex: number,
  expectedOldText: string,
  newText: string,
  trigger?: "save" | "blur",
) => Promise<boolean>;

export interface LocateLineRequest {
  readonly index: number;
  /** 导航默认聚焦。保存后仅在焦点空闲时恢复，失焦保存则只滚动。 */
  readonly focus?: "restore" | "preserve";
}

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
  const markup = useMemo(() => {
    const started = renderWorkStart();
    try {
      return katex.renderToString(text, {
        displayMode: true,
        output: "mathml",
        throwOnError: true,
        trust: false,
        maxExpand: 100,
        macros: {},
      });
    } catch {
      // 原始 LaTeX 仍可复制。
      return undefined;
    } finally {
      renderWorkEnd("result.formula", started);
    }
  }, [text]);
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

/** 覆盖位指向同一锚点，渲染、稀疏跳转和跨合并格导航共享一份网格。 */
function buildTableGrid(
  cells: readonly Cell[],
  rowCount: number,
  columnCount: number,
) {
  const grid: (Cell | null)[][] = Array.from({ length: rowCount }, () =>
    Array.from({ length: columnCount }, () => null),
  );
  let first: Cell | undefined;
  for (const cell of cells) {
    if (
      !first ||
      cell.row < first.row ||
      (cell.row === first.row && cell.column < first.column)
    )
      first = cell;
    for (let row = cell.row; row < cell.row + cell.rowspan; row += 1) {
      const target = grid[row]!;
      for (
        let column = cell.column;
        column < cell.column + cell.colspan;
        column += 1
      ) {
        if (target[column]) return undefined;
        target[column] = cell;
      }
    }
  }
  return { grid, first };
}

type CellGrid = readonly (readonly (Cell | null)[])[];

// 先沿同一列跨过空位。整列无后续内容时才转到相邻行，跳过从其他行延伸过来的合并格。
function verticalTarget(grid: CellGrid, cell: Cell, step: number) {
  const start = cell.row + (step > 0 ? cell.rowspan : -1);
  let fallback: Cell | undefined;
  for (let at = start; at >= 0 && at < grid.length; at += step) {
    const row = grid[at]!;
    const sameColumn = row[cell.column];
    if (sameColumn) return sameColumn;
    for (let delta = 1; !fallback && delta < row.length; delta++) {
      const left = row[cell.column - delta];
      const right = row[cell.column + delta];
      if (left?.row === at) fallback = left;
      else if (right?.row === at) fallback = right;
    }
  }
  return fallback;
}

function horizontalTarget(
  grid: CellGrid,
  cell: Cell,
  step: number,
  extend: boolean,
) {
  const row = grid[cell.row]!;
  const start = cell.column + (step > 0 ? cell.colspan : -1);
  for (let at = start; at >= 0 && at < row.length; at += step) {
    if (row[at]) return row[at];
  }
  // 合并格可能覆盖下一行的起点，导致该行无法从上方进入。仅移动焦点时按阅读顺序换行。
  if (extend) return;
  for (let at = cell.row + step; at >= 0 && at < grid.length; at += step) {
    const cells = grid[at]!;
    const anchoredHere = (candidate: Cell | null) => candidate?.row === at;
    const target =
      step > 0 ? cells.find(anchoredHere) : cells.findLast(anchoredHere);
    if (target) return target;
  }
}

// 取同一逻辑边界观测区间的中点。只有每条边界都有依据且相邻区间不重叠时
// 才应用原图列宽比例；未映射的表格继续使用浏览器自然排版。
function tableColumnWidths(
  table: NonNullable<Block["table"]>,
  cells: readonly Cell[],
): number[] | undefined {
  if (
    !table.coordinate_space ||
    !["pixel", "normalized_1", "normalized_1000"].includes(
      table.coordinate_space,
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
  table,
  cells,
  blockIndex,
  ordinal,
  onCopy,
  onCopyCells,
  onStartEdit,
  onUpdateTableCells,
  activeEditor,
}: {
  readonly table: NonNullable<Block["table"]>;
  readonly cells: readonly Cell[];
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
  const drag = useRef<AbortController | null>(null);
  useEffect(() => () => drag.current?.abort(), []);
  const dimensionsTooLarge =
    table.row_count > 1000 || table.column_count > 1000;
  const gridTooLarge =
    dimensionsTooLarge ||
    table.row_count * table.column_count > MAX_TABLE_GRID_AREA;
  const supportedBlock = blockIndex <= MAX_STRUCTURED_BLOCK_INDEX;
  const layout = useMemo(() => {
    if (gridTooLarge) return undefined;
    const started = renderWorkStart();
    const grid = buildTableGrid(cells, table.row_count, table.column_count);
    const widths = grid ? tableColumnWidths(table, cells) : undefined;
    renderWorkEnd("result.grid", started);
    return grid ? { ...grid, widths } : undefined;
  }, [cells, gridTooLarge, table]);
  const widths = layout?.widths;
  const hostActionsAvailable = supportedBlock && !!layout;
  const focus = range?.focus;
  const tabStop =
    (focus && layout?.grid[focus.row]?.[focus.column]) ?? layout?.first;
  const selection = range && selectionRect(range.anchor, range.focus);
  const selectCell = (cell: Cell, shiftKey: boolean) =>
    setRange({ anchor: (shiftKey && range?.anchor) || cell, focus: cell });
  // 拖选：按住左键划过单元格时以锚点矩形扩展（与 Shift+单击同语义）。
  const beginDrag = () => {
    // 多张表可各自保留选区，只有本次按下的表能扩选。松手可能发生在表外。
    const controller = new AbortController();
    drag.current = controller;
    const stop = () => controller.abort();
    const options = { signal: controller.signal, capture: true };
    window.addEventListener("mouseup", stop, options);
    window.addEventListener("mousedown", stop, options);
    window.addEventListener("blur", stop, { signal: controller.signal });
  };
  const dragOver = (cell: Cell, buttons: number) => {
    if ((buttons & 1) !== 0 && range && drag.current?.signal.aborted === false)
      setRange({ ...range, focus: cell });
  };
  // 键盘选择：Enter/空格设锚点，方向键移动焦点，Shift+方向扩展选择。
  const moveFocus = (
    cell: Cell,
    rowDelta: number,
    columnDelta: number,
    shiftKey: boolean,
  ) => {
    if (!layout || (!rowDelta && !columnDelta)) return;
    const target = rowDelta
      ? verticalTarget(layout.grid, cell, rowDelta)
      : horizontalTarget(layout.grid, cell, columnDelta, shiftKey);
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
      onClick: (event: MouseEvent) => {
        // 鼠标已在按下时选中，键盘或辅助技术触发的 click 仍可独立操作。
        if (event.detail === 0) selectCell(cell, event.shiftKey);
      },
      onMouseDown: (event: MouseEvent<HTMLTableCellElement>) => {
        // 阻止拖选时的原生文本选中，保持矩形选择语义。
        if (event.button !== 0) return;
        event.preventDefault();
        event.currentTarget.focus();
        beginDrag();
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
        if (delta && !event.altKey && !event.ctrlKey && !event.metaKey) {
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
          <Button
            size="small"
            aria-label="复制表格 HTML / TSV"
            title="复制表格 HTML / TSV"
            onClick={() => void onCopy(blockIndex, "table")}
          >
            {onCopyCells ? "复制表格" : "复制表格 HTML / TSV"}
          </Button>
        )}
        {/* 首次按下时保持表格位置，避免拖选或双击落到新出现的按钮。 */}
        {onCopyCells && hostActionsAvailable && (
          <Button
            size="small"
            aria-label="复制所选单元格"
            title="复制所选单元格"
            disabled={!selection}
            onClick={() => {
              if (selection) void copyCells(selection);
            }}
          >
            复制所选
          </Button>
        )}
      </header>
      {gridTooLarge ? (
        <p className="form-note" role="note">
          {dimensionsTooLarge
            ? "表格超过 1000 行或 1000 列，请使用导出获取完整内容。"
            : `表格较大（超过 ${MAX_TABLE_GRID_AREA} 格），暂不支持预览与剪贴板复制，请使用导出获取完整内容。`}
        </p>
      ) : !layout ? (
        <p role="note" className="form-note">
          表格单元格有重叠，无法确定编辑位置。请检查原始文件。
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
              {layout.grid.map((row, rowNumber) => (
                <tr key={rowNumber}>
                  {row.map((placed, columnNumber) => {
                    if (
                      placed &&
                      (placed.row !== rowNumber ||
                        placed.column !== columnNumber)
                    )
                      return null;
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
                        tabIndex={
                          supportedBlock
                            ? tabStop === cell
                              ? 0
                              : -1
                            : undefined
                        }
                        {...(editor || !supportedBlock
                          ? {}
                          : cellHandlers(cell))}
                      >
                        {editor ?? cell.text}
                      </CellTag>
                    );
                  })}
                </tr>
              ))}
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
  onEditingLineChange,
  highlightLineIndex,
  onHoverLine,
  activateLineRequest,
  locateLineRequest,
  onLocateLineHandled,
}: {
  readonly lines: readonly ResultTextLine[];
  readonly modes: ResultTextModes;
  readonly mode: ResultTextMode;
  readonly onUpdateLine?: LineEditHandler;
  readonly onEditingLineChange?: (index: number | undefined) => void;
  /** 双向高亮：左侧图上行框悬停时对应行加亮（同一宿主行下标）。 */
  readonly highlightLineIndex?: number;
  readonly onHoverLine?: (index: number | undefined) => void;
  /** 左侧 bbox 双击的跳转编辑请求（宿主行下标）：每次新对象触发一次，
   * 对应行滚动到视野并直接进入编辑；行下标越界时忽略。 */
  readonly activateLineRequest?: { index: number; caret?: number };
  /** 按宿主行下标滚入视野，Enter 可就地编辑。当前排版无法映射时
   * 忽略，不猜行、不改排版。 */
  readonly locateLineRequest?: LocateLineRequest;
  /** 结果区消费定位请求后回调，页面据此归还请求（每次只生效一次）。 */
  readonly onLocateLineHandled?: () => void;
}) {
  const inline = useContext(InlineResultEditing);
  const [caret, setCaret] = useState<number>();
  function lineTrigger(index: number) {
    const trigger = startEditOnEnterOrDoubleActivate(() => {
      if (editing !== undefined) return;
      setCaret(undefined);
      setEditing(index);
    });
    if (!inline) return trigger;
    return {
      ...trigger,
      "data-result-line": index,
      onClick(event: MouseEvent<HTMLElement>) {
        const selection = document.getSelection();
        if (editing !== undefined || (selection && !selection.isCollapsed))
          return;
        const text = event.currentTarget.firstChild;
        setCaret(
          selection?.anchorNode === text
            ? selection.anchorOffset
            : lines[index]!.text.length,
        );
        setEditing(index);
      },
    };
  }
  const [editing, setEditing] = useState<number | undefined>(undefined);
  const [consumedRequest, setConsumedRequest] = useState<
    { index: number } | undefined
  >(undefined);
  const listRef = useRef<HTMLOListElement | null>(null);
  // 编辑器移除时必须在同一帧撤下待发布结果的编辑入口，避免下一次
  // Enter 在旧资源上开启随重挂丢失的草稿。
  useLayoutEffect(() => {
    if (editing === undefined) return;
    onEditingLineChange?.(editing);
    return () => onEditingLineChange?.(undefined);
  }, [editing, onEditingLineChange]);
  const scores = useMemo(
    () => ({
      known: lines.some((line) => line.score !== null),
      lowCount: lines.filter((line) => isLowConfidence(line.score)).length,
    }),
    [lines],
  );
  // 展示用宿主预计算的模式文本（拼接权威）；缺失时由页级选择器禁用，
  // 这里仅回退基础逐行内容。
  const modeText = modes[mode];
  const segments = useMemo(
    () =>
      mode === "line" || modeText === undefined
        ? []
        : mapModeTextLineSegments(modeText, lines, mode),
    [lines, mode, modeText],
  );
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
      setCaret(activateLineRequest.caret);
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
  // 新 URL 发布和实际呈现可能相隔一次异步读取。到目标挂载时再判断
  // 能否恢复键盘焦点，避免打断用户在这段时间转去的其他控件。
  const sectionRef = useRef<HTMLElement | null>(null);
  const seenLocate = useRef<LocateLineRequest | undefined>(undefined);
  useLayoutEffect(() => {
    if (!locateLineRequest || locateLineRequest === seenLocate.current) return;
    seenLocate.current = locateLineRequest;
    const { index, focus } = locateLineRequest;
    const target = sectionRef.current?.querySelector<HTMLElement>(
      `[data-line-index="${index}"]`,
    );
    if (target) {
      target.scrollIntoView({ block: "nearest" });
      if (
        editing === undefined &&
        (focus === undefined || (focus === "restore" && canRestoreLineFocus()))
      )
        target.focus({ preventScroll: true });
    }
    onLocateLineHandled?.();
  }, [locateLineRequest, editing, onLocateLineHandled]);
  const renderLineEditor = (index: number, line: ResultTextLine) => (
    <LineEditor
      label={`编辑第 ${index + 1} 行`}
      initialText={line.text}
      caret={caret}
      shouldRefocusOnError={canRestoreLineFocus}
      onSubmit={async (newText, trigger) => {
        const applied = await onUpdateLine!(index, line.text, newText, trigger);
        if (applied) setEditing(undefined);
        return applied;
      }}
      onCancel={() => setEditing(undefined)}
    />
  );
  return (
    <section
      ref={sectionRef}
      className="structured-block"
      aria-label="识别行文本"
    >
      <p className="result-lines-summary">
        共 {lines.length} 行
        {scores.known
          ? `，低置信（<80%）${scores.lowCount} 个`
          : "，本引擎未提供置信度"}
      </p>
      {mode === "line" || modeText === undefined ? (
        <ol className="result-lines-list" ref={listRef}>
          {lines.map((line, index) => {
            const editable = onUpdateLine !== undefined;
            // 正在编辑的行不装触发器：编辑框事件不经父级 li。
            const trigger =
              editable && editing !== index ? lineTrigger(index) : undefined;
            return (
              <li
                key={index}
                data-line-index={index}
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
                        {inline ? "单击或 Enter 编辑" : "双击或 Enter 编辑"}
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
          {segments.map((segment, position) =>
            segment.lineIndex === undefined ? (
              segment.text
            ) : editing === segment.lineIndex && onUpdateLine ? (
              <span
                key={position}
                onMouseLeave={() => onHoverLine?.(undefined)}
              >
                {renderLineEditor(segment.lineIndex, lines[segment.lineIndex]!)}
              </span>
            ) : (
              <span
                key={position}
                data-line-index={segment.lineIndex}
                {...(onUpdateLine && (inline || editing === undefined)
                  ? lineTrigger(segment.lineIndex)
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

function DeferredResultImage({ src }: { readonly src: string }) {
  const [state, setState] = useState<"loading" | "ready" | "failed">("loading");
  return (
    <>
      {state === "loading" && <p className="form-note">正在加载图片…</p>}
      {state === "failed" && (
        <p className="form-note">图片不可用：无法读取或超出预览预算</p>
      )}
      {state !== "failed" && (
        <img
          className="structured-image"
          hidden={state === "loading"}
          src={src}
          alt="文档图像区块"
          onLoad={() => setState("ready")}
          onError={() => setState("failed")}
        />
      )}
    </>
  );
}

/**
 * 阅读顺序统一渲染：按宿主原始 blocks 顺序展示实际文本/公式/表格/
 * 图片/行列表内容，专属剪贴板动作在块旁；全局复制/导出与排版模式
 * 选择在页级工具栏（RecognitionPage），不在此重复堆叠。
 */
export function StructuredResult({
  source,
  model,
  onCopy,
  onCopyCells,
  onUpdateLine,
  onUpdateTableCell,
  onUpdateTableCells,
  onTableEditingChange,
  onEditingLineChange,
  highlightLineIndex,
  onHoverLine,
  activateLineRequest,
  locateLineRequest,
  onLocateLineHandled,
  mode = "raw",
}: {
  readonly onCopy: StructuredCopyHandler;
  readonly onCopyCells?: CellsCopyHandler;
  readonly onUpdateLine?: LineEditHandler;
  readonly onUpdateTableCell?: TableCellEditHandler;
  readonly onUpdateTableCells?: RangeEditHandler;
  readonly onTableEditingChange?: (editing: boolean) => void;
  readonly onEditingLineChange?: (index: number | undefined) => void;
  /** 双向高亮：与左侧校对图共享的悬停行下标（仅 lines 块消费）。 */
  readonly highlightLineIndex?: number;
  readonly onHoverLine?: (index: number | undefined) => void;
  /** 左侧 bbox 双击的跳转编辑请求（仅 lines 块消费，见 LinesBlock）。 */
  readonly activateLineRequest?: { index: number; caret?: number };
  /** 低置信核对与保存后续读的定位请求（仅 lines 块消费，见 LinesBlock）。 */
  readonly locateLineRequest?: LocateLineRequest;
  readonly onLocateLineHandled?: () => void;
  /** 页级排版模式（lines 块展示形态；非 lines 块不受影响）。 */
  readonly mode?: ResultTextMode;
} & (
  | { readonly source: string; readonly model?: never }
  | { readonly model: StructuredResultModel; readonly source?: never }
)) {
  const {
    valid,
    entries,
    linesInfo: { lines, modes: lineModes },
  } = useMemo(
    () => model ?? projectStructuredResult(source ?? ""),
    [model, source],
  );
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
  if (!valid)
    return (
      <p className="form-note" role="alert">
        无法解析结构化结果，请检查原始内容或重新识别。
      </p>
    );
  if (!entries.length)
    return (
      <p className="form-note" role="status">
        该结果没有可显示的区块。
      </p>
    );
  return (
    <div className="structured-result">
      {entries.map(({ block, index, ordinal }) => {
        if (block.type === "lines" && Array.isArray(block.lines)) {
          return lines.length > 0 ? (
            <LinesBlock
              key={index}
              lines={lines}
              modes={lineModes}
              mode={mode}
              onUpdateLine={cellEdit || pasting ? undefined : onUpdateLine}
              onEditingLineChange={onEditingLineChange}
              highlightLineIndex={highlightLineIndex}
              onHoverLine={onHoverLine}
              activateLineRequest={activateLineRequest}
              locateLineRequest={locateLineRequest}
              onLocateLineHandled={onLocateLineHandled}
            />
          ) : null;
        }
        if (block.table && ordinal) {
          return (
            <TableBlock
              key={index}
              table={block.table}
              cells={block.table.cells}
              blockIndex={index}
              ordinal={ordinal}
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
        if (block.type === "table")
          return (
            <p key={index} role="note" className="form-note">
              表格数据不完整，无法预览。{block.text}
            </p>
          );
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
              {block.image?.resource?.byteLength === 0 ? (
                <DeferredResultImage
                  key={block.image.resource.url}
                  src={block.image.resource.url}
                />
              ) : block.image?.resource ? (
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
