import { createPortal } from "react-dom";
import { useLayoutEffect, useRef, useState } from "react";
import { Button } from "@fluentui/react-components";
import "./ResultImageTextOverlay.css";
import { LineEditor } from "./LineEditor";
import { startEditOnEnterOrDoubleActivate } from "./lineEditorTrigger";
import { layoutTextBox } from "./imageTextLayerGeometry";
import {
  confidenceLabel,
  isLowConfidence,
  type ResultTextLine,
} from "./resultTextModes";

/** 带原始行下标的结果行：命令必须用宿主权威索引，不用显示序号。 */
export interface IndexedResultLine {
  readonly line: ResultTextLine;
  readonly index: number;
}

export type OverlayLineEditHandler = (
  lineIndex: number,
  expectedOldText: string,
  newText: string,
) => Promise<boolean>;

/** 图上临时悬停只影响高亮。定位跟随右侧正在核对的行或一次明确的跳转请求。 */
export interface OverlayLinePosition {
  readonly anchor?: number;
  readonly editingIndex?: number;
  readonly request?: { readonly index: number };
}

interface Stage {
  image: HTMLImageElement;
  width: number;
  height: number;
}

// 记住视口中心的归一化位置。缩放或看过全图后，仍能回到相同的原图内容。
interface ReadingPosition {
  center: number;
  height: number;
  top: number;
}

function restorePosition(view: HTMLDivElement, position: ReadingPosition) {
  if (!view.clientHeight || !view.scrollHeight) return;
  position.height = view.scrollHeight;
  view.scrollTop = position.center * position.height - view.clientHeight / 2;
  position.top = view.scrollTop;
}

/**
 * 结果绑定的图像校对视图：把当前识别结果 lines 的 [0,1000] bbox 投影到
 * 识别时真实冻结的参考图（宿主 state.resultImage，随结果原子替换/失效；
 * 调用方不得用会话基准图冒充）。低置信行提示；双击或聚焦后 Enter 开始
 * 行内联编辑，经宿主 recognition.updateLine 闭环，与结果区行编辑同一
 * 命令同一权威数据；Escape 取消、失败保留草稿可重试。绑定键由调用方提供，
 * 参考图或结果来源变化即整体重挂，同源文字校正保留浏览位置。
 * 布局尺寸经 ResizeObserver 跟踪（含 cleanup），面板缩放/折叠区展开后
 * 行框即时重投影；无 ResizeObserver 环境回退 load 时 1:1 测量。
 */
export function ResultImageTextOverlay({
  imageUrl,
  fit = false,
  lines,
  loadingLines = false,
  onUpdateLine,
  onActivateLine,
  highlightIndex,
  revealLine,
  onHoverLine,
}: {
  readonly imageUrl: string;
  readonly fit?: boolean;
  readonly lines: readonly IndexedResultLine[];
  readonly loadingLines?: boolean;
  readonly onUpdateLine?: OverlayLineEditHandler;
  /** 双击/Enter 的跳转回调：传入了即由结果区对应行承载编辑，不再
   * 在图上原位打开编辑器；未传入时保持图上原位编辑（组件层能力）。 */
  readonly onActivateLine?: (index: number) => void;
  /** 双向高亮：右侧结果行悬停时对应行框加亮（同一宿主行下标）。 */
  readonly highlightIndex?: number;
  readonly revealLine?: OverlayLinePosition;
  readonly onHoverLine?: (index: number | undefined) => void;
}) {
  const [figure, setFigure] = useState<HTMLElement | null>(null);
  const imageRef = useRef<HTMLImageElement>(null);
  const stageRef = useRef<HTMLDivElement>(null);
  const [decoded, setDecoded] = useState<Stage | undefined>();
  const [editing, setEditing] = useState<number | undefined>(undefined);
  const [failedUrl, setFailedUrl] = useState<string>();

  const [overview, setOverview] = useState(false);
  const viewport = useRef<HTMLDivElement>(null);
  const position = useRef<ReadingPosition>({ center: 0, height: 0, top: 0 });
  const overImage = useRef(false);
  const lastTarget = useRef<
    { center?: number; editingIndex?: number } | undefined
  >(undefined);

  const applyStage = (image: HTMLImageElement) => {
    // clientWidth 的整数舍入误差会被长图纵横比放大，使末端行框跨行。
    const parent = image.parentElement;
    const bounds = parent?.getBoundingClientRect();
    const width = bounds?.width || parent?.clientWidth || image.naturalWidth;
    const height =
      bounds?.height || parent?.clientHeight || image.naturalHeight;
    if (
      !image.naturalWidth ||
      !image.naturalHeight ||
      width <= 0 ||
      height <= 0
    )
      return;
    setDecoded((current) =>
      current &&
      current.image === image &&
      current.width === width &&
      current.height === height
        ? current
        : { image, width, height },
    );
  };

  const submit = async (
    entry: IndexedResultLine,
    newText: string,
  ): Promise<boolean> =>
    onUpdateLine ? onUpdateLine(entry.index, entry.line.text, newText) : false;

  const aspectRatio = decoded
    ? decoded.image.naturalWidth / decoded.image.naturalHeight
    : 1;
  // 仅对有框、图高至少为宽度四倍的校对图启用局部浏览。
  const longImage =
    fit &&
    !!decoded &&
    aspectRatio <= 1 / 4 &&
    (loadingLines || lines.some(({ line }) => line.bbox));
  const detail = longImage && !overview;
  const request = revealLine?.request;
  const editingIndex = revealLine?.editingIndex;
  const followIndex = revealLine
    ? (request?.index ?? editingIndex ?? revealLine.anchor)
    : highlightIndex;
  const targetBox =
    longImage && followIndex !== undefined
      ? lines.find(({ index }) => index === followIndex)?.line.bbox
      : undefined;
  const target = targetBox ? (targetBox[1] + targetBox[3]) / 2000 : undefined;

  // 在局部视图双击可见行时保留位置。全览中每一行都可见，
  // 仍须记住新的编辑目标，确保回到局部时能核对它。
  const highlightOnly = !revealLine;
  useLayoutEffect(() => {
    if (loadingLines || (highlightOnly && overImage.current)) return;
    const previous = lastTarget.current;
    lastTarget.current = longImage
      ? { center: target, editingIndex }
      : undefined;
    const enteringEditor =
      editingIndex !== undefined && editingIndex !== previous?.editingIndex;
    // 初次解码时补上先到的定位。之后恢复旧高亮只表示核对进度，
    // 移出右侧文字或结束另一行的编辑都不应拉走正在查看的原图。
    if (previous && !request && !enteringEditor) {
      if (!highlightOnly || target === previous.center) return;
    }
    if (target === undefined || !targetBox) return;
    const view = viewport.current;
    if (
      !request &&
      detail &&
      overImage.current &&
      view &&
      (targetBox[1] * view.scrollHeight) / 1000 >= view.scrollTop &&
      (targetBox[3] * view.scrollHeight) / 1000 <=
        view.scrollTop + view.clientHeight
    )
      return;
    position.current.center = target;
    // 视图切换交给下方重测，保留手动位置。
    if (view) restorePosition(view, position.current);
  }, [
    detail,
    editingIndex,
    highlightOnly,
    loadingLines,
    longImage,
    request,
    target,
    targetBox,
  ]);

  // 高度改变可能只影响视口。切换全图时也可能只有舞台在下一次布局变高。
  useLayoutEffect(() => {
    const stage = stageRef.current;
    const view = viewport.current;
    if (!stage || !view) return;
    const remeasure = () => {
      if (!imageRef.current) return;
      applyStage(imageRef.current);
      if (detail) restorePosition(view, position.current);
    };
    if (typeof ResizeObserver === "undefined") {
      if (detail) restorePosition(view, position.current);
      return;
    }
    const observer = new ResizeObserver(remeasure);
    observer.observe(stage);
    if (detail) observer.observe(view);
    remeasure();
    return () => observer.disconnect();
  }, [detail]);

  const fitHeight = longImage ? "100cqh" : "(100cqh - 48px)";
  const fitWidth = detail
    ? "100%"
    : `min(100cqw, calc(${fitHeight} * ${aspectRatio}))`;

  return (
    <figure
      className={`result-image-overlay${fit ? " fit-preview" : ""}`}
      ref={setFigure}
      aria-label="识别结果图像校对"
      onMouseDown={(event) => {
        // 结果行以失焦提交。图上浏览及切换视图不能抢走右侧草稿的焦点。
        if (
          longImage &&
          document.activeElement instanceof HTMLTextAreaElement &&
          !event.currentTarget.contains(document.activeElement)
        )
          event.preventDefault();
      }}
    >
      {longImage && (
        <div className="result-image-controls">
          <span className="form-note">
            {detail ? "滚动查看原图" : "长图全览"}
          </span>
          <Button size="small" onClick={() => setOverview(!overview)}>
            {detail ? "查看全图" : "查看局部"}
          </Button>
        </div>
      )}
      <div
        className={
          longImage
            ? `result-image-viewport ${detail ? "detail" : "overview"}`
            : "result-image-viewport"
        }
        ref={viewport}
        role={detail ? "region" : undefined}
        aria-label={detail ? "长图局部校对" : undefined}
        tabIndex={detail ? 0 : undefined}
        onMouseEnter={() => {
          overImage.current = true;
        }}
        onMouseLeave={() => {
          overImage.current = false;
        }}
        onScroll={(event) => {
          const view = event.currentTarget;
          const saved = position.current;
          // 忽略程序定位及折叠/缩放时浏览器自动钳位产生的滚动事件。
          if (
            !detail ||
            !view.clientHeight ||
            saved.height !== view.scrollHeight ||
            saved.top === view.scrollTop
          )
            return;
          saved.top = view.scrollTop;
          if (saved.top === 0) saved.center = 0;
          else if (saved.top + view.clientHeight >= saved.height)
            saved.center = 1;
          else
            saved.center = (saved.top + view.clientHeight / 2) / saved.height;
        }}
      >
        <div
          className="result-image-stage"
          ref={stageRef}
          style={fit ? { width: fitWidth } : undefined}
        >
          {failedUrl === imageUrl ? (
            <p className="form-note">参考图不可用</p>
          ) : (
            <img
              ref={imageRef}
              src={imageUrl}
              alt={lines.length ? "识别结果参考图" : "图片预览"}
              onError={() => {
                setDecoded(undefined);
                setFailedUrl(imageUrl);
              }}
              onLoad={(event) => applyStage(event.currentTarget)}
              style={{ width: "100%" }}
            />
          )}
          {decoded &&
            lines.map(({ line, index }) => {
              if (!line.bbox) return null;
              const box = layoutTextBox(line.bbox, decoded.image, {
                width: decoded.width,
                height: decoded.height,
              });
              if (!box) return null;
              const low = isLowConfidence(line.score);
              const editable = onUpdateLine !== undefined;
              const trigger = editable
                ? startEditOnEnterOrDoubleActivate(() => {
                    if (editing !== undefined) return;
                    if (onActivateLine) {
                      onActivateLine(index);
                      return;
                    }
                    setEditing(index);
                  })
                : undefined;
              const editingThis = editing === index;
              // 编辑面板锚定行框并钳位到舞台内，避免越过右/下边缘。
              const panelLeft = Math.max(
                0,
                Math.min(box.left, Math.max(0, decoded.width - 320)),
              );
              const panelTop = Math.max(
                0,
                Math.min(box.top, Math.max(0, decoded.height - 140)),
              );
              const editor =
                editingThis && editable ? (
                  <div
                    className="overlay-line-editor"
                    style={
                      fit
                        ? undefined
                        : { left: `${panelLeft}px`, top: `${panelTop}px` }
                    }
                  >
                    <LineEditor
                      label={`编辑第 ${index + 1} 行`}
                      initialText={line.text}
                      onSubmit={async (newText) => {
                        const applied = await submit({ line, index }, newText);
                        if (applied) setEditing(undefined);
                        return applied;
                      }}
                      onCancel={() => setEditing(undefined)}
                    />
                  </div>
                ) : null;
              return (
                <div key={index}>
                  <div
                    className={`overlay-line${
                      low ? " low-confidence" : ""
                    }${highlightIndex === index ? " hovered" : ""}`}
                    title={
                      line.score === null
                        ? undefined
                        : confidenceLabel(line.score)
                    }
                    style={{
                      left: `${box.left}px`,
                      top: `${box.top}px`,
                      width: `${box.width}px`,
                      height: `${box.height}px`,
                    }}
                    aria-label={line.text}
                    onMouseEnter={() => onHoverLine?.(index)}
                    onMouseLeave={() => onHoverLine?.(undefined)}
                    {...trigger}
                  />
                  {editor &&
                    (fit && figure ? createPortal(editor, figure) : editor)}
                </div>
              );
            })}
        </div>
      </div>
      {onUpdateLine && (
        <figcaption className="form-note">
          {longImage && overview
            ? "选择“查看局部”可放大原图，低置信行（<80%）会用红框标出。"
            : longImage
              ? "双击或按 Enter 校正。红框表示置信度低于 80%。"
              : onActivateLine
                ? "双击或聚焦后按 Enter 跳转到右侧识别结果对应行修改；低置信（<80%）行以红色标记。"
                : "双击或聚焦后按 Enter 在图上校对并修改文本；低置信（<80%）行以红色标记。"}
        </figcaption>
      )}
    </figure>
  );
}
