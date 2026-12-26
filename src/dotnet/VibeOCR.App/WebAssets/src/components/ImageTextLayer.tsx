import { useEffect, useLayoutEffect, useRef, useMemo } from "react";

import type { CanvasSize } from "./annotationGeometry";
import "./ImageTextLayer.css";
import {
  isLineBindingActive,
  layoutTextBox,
  type ImageTextLine,
  type ImageTextLineBinding,
  type ImageTextBox,
} from "./imageTextLayerGeometry";
import { confidenceLabel, isLowConfidence } from "./resultTextModes";

export type {
  ImageTextLine,
  ImageTextLineBinding,
} from "./imageTextLayerGeometry";

/**
 * 显示视口：OCR 行框参考系冻结为与识别同一张最终 PNG。
 * `image` 是该最终 PNG 的解码图（0°，未再旋转/裁剪）；`size` 为显示画布
 * 像素尺寸，最终图按适应缩放居中显示。显示缩放只需重投影，不触发
 * 识别；旋转/裁剪后 root 必须重新导出并识别，旧层不得映射冒充。
 */
export interface ImageTextLayerViewport {
  readonly image: HTMLImageElement;
  readonly size: CanvasSize;
}

export interface ImageTextLayerProps {
  /** 预览折叠时保持文字节点，等再次可见再量字宽。 */
  readonly inactive?: boolean;
  /** OCR 结果绑定的会话+修订；与 activeSession 不一致即整体失效。 */
  readonly binding?: ImageTextLineBinding;
  /** 编辑器本地立即推进的当前会话+修订（root 直传本地值，不等宿主回显）。 */
  readonly activeSession?: ImageTextLineBinding;
  /** 已按阅读顺序整理的 OCR 行（root 用 toImageTextLines 解析宿主数据）。 */
  readonly lines: readonly ImageTextLine[];
  readonly maskedBoxes?: readonly ImageTextLine["bbox"][];
  readonly viewport: ImageTextLayerViewport;
  readonly layoutBox?: (
    bbox: ImageTextLine["bbox"],
  ) => ImageTextBox | undefined;
}

/**
 * 图片上的原生 DOM 可选文字层：每条 OCR 行渲染为真实文本节点，行框定位
 * 与画布 0° 绘制共享 annotationGeometry 变换；行内子串、跨行与正反
 * Selection、Ctrl+C/右键菜单复制使用原生 Range/Selection，仅在拖到同行
 * 留白时校准终点，不拦截 copy。行级对齐限制：OCR 只给整行框，字符水平
 * 位置是浏览器排版近似（字号取行框高）；整行按浏览器实测字形宽度压入
 * 行框，不假装拥有字符级识别坐标。
 * 失效（绑定/修订不一致，或旋转/裁剪后 root 重新导出识别）时行文本
 * 立即从 DOM 移除，并清除仍指向本层的文档 Selection；选择内容在层外
 * （如输入控件）时不被触碰。
 */
export function ImageTextLayer({
  inactive = false,
  activeSession,
  binding,
  lines,
  maskedBoxes,
  viewport,
  layoutBox,
}: ImageTextLayerProps) {
  // 行文本卸载后 Selection 节点可能游离出文档；保留最后一次挂载的
  // 容器引用，才能对游离树判定 contains 并清掉可复制的旧选区。
  const lastLinesRoot = useRef<HTMLDivElement | null>(null);
  const active = isLineBindingActive(binding, activeSession);
  const drag = useRef<AbortController | undefined>(undefined);
  useLayoutEffect(
    () => () => drag.current?.abort(),
    [active, binding?.sessionId, binding?.revision],
  );

  useEffect(() => {
    // 防御：主流引擎会在移除选中节点时折叠选区（复制为空），但若
    // 引擎保留指向游离旧 DOM 的 Range，则主动清除；层外选区不碰。
    const clearSelection = () => {
      const root = lastLinesRoot.current;
      const selection = root?.ownerDocument.getSelection();
      if (!root || !selection) return;
      for (let index = 0; index < selection.rangeCount; index += 1) {
        if (
          root.contains(selection.getRangeAt(index).commonAncestorContainer)
        ) {
          selection.removeAllRanges();
          return;
        }
      }
    };
    if (!active) clearSelection();
    return clearSelection;
  }, [active]);

  const { image, size } = viewport;
  const renderedLines = useMemo(
    () =>
      active
        ? lines.map((line, index) => {
            const box = layoutBox
              ? layoutBox(line.bbox)
              : layoutTextBox(line.bbox, image, size);
            return box ? (
              <FittedLine
                key={index}
                index={index}
                inactive={inactive}
                text={line.text}
                box={box}
                score={line.score}
                parallelRow={line.parallelRow}
              />
            ) : null;
          })
        : null,
    [active, inactive, lines, image, size, layoutBox],
  );
  if (!active) return null;
  return (
    <div
      className="image-text-layer"
      onMouseDown={(event) => {
        drag.current?.abort();
        drag.current = followLineEdge(
          event.nativeEvent,
          lines.every((line) => line.order !== undefined)
            ? { lines, maskedBoxes }
            : undefined,
        );
      }}
      ref={(node) => {
        if (node) lastLinesRoot.current = node;
      }}
    >
      {renderedLines}
    </div>
  );
}

// 鼠标在已选的矮栏上方或下方时，沿原横坐标取该栏中线的原生字符边界。
// 字形右侧的留白只算到末字，不包含 DOM 中的换行。
function columnOffset(target: Text, box: DOMRect, x: number) {
  if (x < box.left) return 0;
  if (x >= box.right) return target.length;
  const bounds = target.parentElement?.getBoundingClientRect();
  if (!bounds) return;
  if (x >= bounds.right) return target.length;
  if (x < bounds.left) return 0;
  const caret = document.caretPositionFromPoint(x, box.top + box.height / 2);
  return caret?.offsetNode === target ? caret.offset : undefined;
}

// 原生选区一定包含两个端点之间的所有文字。只沿阅读顺序连续的同排
// 字段寻找留白终点，跨行高框即使覆盖本行也不能让选区绕回上一排。
type OrderedLayout = Pick<ImageTextLayerProps, "lines" | "maskedBoxes">;
function adjacentColumns(
  line: Element,
  box: DOMRect,
  layout: OrderedLayout | undefined,
) {
  // 引擎可能交替排列不同列。此时只用起始框判断终点，不按界面左右
  // 顺序截断中间文字，原生 Selection 始终按 DOM 中的引擎读序取字。
  if (layout) {
    // 同列上下两排的中心限制留白可吸附的范围。跨排标签仍可直接选中，
    // 但从短行拖到其右侧的空隙时，不能以它为终点选进相邻行。
    // 在原图归一化坐标中判同行，不让缩放取整或遮挡改变可见栏的归属。
    // 被遮挡的框只参与几何判断，终点始终来自实际渲染的文字。
    const rectOf = ([x, y, right, bottom]: ImageTextLine["bbox"]) =>
      new DOMRect(x, y, right - x, bottom - y);
    const forItem = (item: Element) =>
      rectOf(layout.lines[Number(item.getAttribute("data-line-index"))]!.bbox);
    const source = forItem(line);
    const others = Array.from(line.parentElement?.children ?? [])
      .filter((item) => item !== line)
      .map((item) => ({ item, rect: forItem(item) }));
    const context = [
      ...others.map(({ rect }) => rect),
      ...(layout.maskedBoxes ?? []).map(rectOf),
    ];
    const center = (r: DOMRect) => r.top + r.height / 2;
    const overlap = (a: DOMRect, b: DOMRect) =>
      Math.min(a.bottom, b.bottom) - Math.max(a.top, b.top);
    const sameColumn = (a: DOMRect, b: DOMRect) =>
      Math.min(a.right, b.right) - Math.max(a.left, b.left) >=
      Math.min(a.width, b.width) / 2;
    const separate = (a: DOMRect, b: DOMRect) =>
      overlap(a, b) < Math.min(a.height, b.height) / 2;
    const candidates = others.filter(
      ({ rect }) => !sameColumn(source, rect) && overlap(source, rect) > 0,
    );
    function boundaries(origin: DOMRect) {
      let above: DOMRect | undefined;
      let below: DOMRect | undefined;
      for (const rect of context) {
        if (!sameColumn(origin, rect) || !separate(origin, rect)) continue;
        const y = center(rect);
        if (y < origin.top && (!above || y > center(above))) above = rect;
        if (y > origin.bottom && (!below || y < center(below))) below = rect;
      }
      return { origin, above, below };
    }

    // 斜拍时正常金额也可能稍高，越过另一栏的下排中线。若这栏有
    // 上下分明的一格与邻排对应，就不应把当前金额当成跨排标题。
    function hasPeer(cell: DOMRect, neighbor: DOMRect, origin: DOMRect) {
      const down = center(neighbor) > center(origin);
      const direction = down ? 1 : -1;
      const following = (column: DOMRect) =>
        context
          .filter(
            (rect) =>
              direction * (center(rect) - center(column)) > 0 &&
              sameColumn(column, rect) &&
              separate(column, rect),
          )
          .sort((a, b) => direction * (center(a) - center(b)));
      const peers = following(cell);
      const first = peers[0];
      if (!first || overlap(neighbor, first) <= 0) return false;
      if (!separate(neighbor, first)) return true;
      const gap = down
        ? neighbor.top - origin.bottom
        : origin.top - neighbor.bottom;
      const actual = down ? first.top - cell.bottom : cell.top - first.bottom;
      if (Math.abs(gap - actual) >= overlap(neighbor, first)) return false;

      // 只擦过邻排边缘时，合并栏后的小计也可能刚好等距。若小计
      // 与再下一排对齐且本列始终少一格，保留原来的跨排限制。
      const rest = following(neighbor);
      for (const [index, other] of rest.entries()) {
        const peer = peers[index];
        if (!peer || separate(other, peer)) break;
        const partner = peers[index + 1];
        if (!partner) return false;
        const prior = index === 0 ? neighbor : rest[index - 1]!;
        const shared = overlap(other, partner);
        if (
          Math.abs(other.top - prior.top - (partner.top - peer.top)) >=
            shared ||
          Math.abs(
            other.bottom - prior.bottom - (partner.bottom - peer.bottom),
          ) >= shared
        )
          return false;
      }
      return true;
    }
    function beside(
      rect: DOMRect,
      { origin, above, below }: ReturnType<typeof boundaries>,
    ) {
      return (
        (!above ||
          rect.top > center(above) ||
          rect.height <= Math.min(origin.height, above.height) ||
          hasPeer(rect, above, origin)) &&
        (!below ||
          rect.bottom < center(below) ||
          rect.height <= Math.min(origin.height, below.height) ||
          hasPeer(rect, below, origin))
      );
    }
    // 以起点为准，沿引擎读序找出同排字段。邻栏行框可局部重叠，
    // 沿用同列的半宽判定。折返或换行时再看周边各排。
    const aligned = new Set<Element>();
    for (const step of [
      "previousElementSibling",
      "nextElementSibling",
    ] as const) {
      let last = source;
      for (let current = line[step]; current; current = current[step]) {
        const rect = forItem(current);
        if (
          (step === "previousElementSibling"
            ? rect.left >= last.left
            : rect.left <= last.left) ||
          sameColumn(last, rect) ||
          separate(source, rect)
        )
          break;
        if (overlap(rect, source) >= Math.max(rect.height, source.height) / 2)
          aligned.add(current);
        last = rect;
      }
    }
    const start = boundaries(source);
    return candidates
      .filter(({ item, rect }) => {
        if (aligned.has(item)) return true;
        // 起点上、下某格可能为空或已遮挡。对夹在中间的框，也由另一侧
        // 同排的行框核对跨排范围，不能用隔了一排的格填补空位。
        const left = rect.left < source.left;
        let opposite: DOMRect | undefined;
        for (const other of context) {
          if (sameColumn(source, other)) continue;
          if (sameColumn(rect, other)) continue;
          if (left ? other.left >= rect.left : other.left <= rect.left)
            continue;
          if (separate(other, source)) continue;
          if (
            !opposite ||
            (left ? other.right > opposite.right : other.left < opposite.left)
          )
            opposite = other;
        }
        return (
          beside(rect, start) &&
          (!opposite || beside(rect, boundaries(opposite)))
        );
      })
      .map(({ item }) => item);
  }
  const columns: Element[] = [];
  const row = line.getAttribute("data-parallel-row");
  for (const step of [
    "previousElementSibling",
    "nextElementSibling",
  ] as const) {
    let previous = box;
    for (let item = line[step]; item; item = item[step]) {
      const rect = item.getBoundingClientRect();
      const overlapY =
        Math.min(rect.bottom, box.bottom) - Math.max(rect.top, box.top);
      const overlapX =
        step === "previousElementSibling"
          ? rect.right - previous.left
          : previous.right - rect.left;
      if (overlapX >= Math.min(rect.width, previous.width) / 2) break;
      const parallel =
        row !== null && row === item.getAttribute("data-parallel-row");
      if (!parallel && overlapY <= 0) break;
      // 中间一栏可能因字号或上下标偏移。仍须沿横向连续查找，只有与
      // 起始框同排的字段可作留白终点，中间文字由原生选区一并包含。
      if (parallel || overlapY >= Math.min(rect.height, box.height) / 2)
        columns.push(item);
      previous = rect;
    }
  }
  return columns;
}

// 字框外是不可选的画布。Chromium 会把同行的空白当作文档末尾，
// 连带选中另一列甚至整张截图。只校准普通拖选在起始行左右两侧的终点。
function followLineEdge(event: MouseEvent, layout: OrderedLayout | undefined) {
  if (
    event.button !== 0 ||
    event.detail !== 1 ||
    event.shiftKey ||
    event.altKey ||
    event.ctrlKey ||
    event.metaKey ||
    !(event.target instanceof Element)
  )
    return;
  const line = event.target.closest(".image-text-line");
  const node = line?.querySelector(".image-text-glyphs")?.firstChild;
  if (!line || !(node instanceof Text)) return;
  const position = document.caretPositionFromPoint?.(
    event.clientX,
    event.clientY,
  );
  if (position?.offsetNode !== node) return;
  // 在已有选区内按下会启动原生拖放。不能在 dragstart 前把原选区
  // 改成当前鼠标经过的半行，否则交给目标应用的文字也会被截断。
  const selected = document.getSelection();
  if (
    selected &&
    !selected.isCollapsed &&
    selected.containsNode(node, true) &&
    Array.from(selected.getRangeAt(0).getClientRects()).some(
      (rect) =>
        event.clientX >= rect.left &&
        event.clientX < rect.right &&
        event.clientY >= rect.top &&
        event.clientY < rect.bottom,
    )
  )
    return;

  const anchor = position.offset;
  const text = node.data;
  const controller = new AbortController();
  const options = { signal: controller.signal };
  const stop = () => controller.abort();
  let edge: { target: Text; offset: number } | undefined;
  let neighbors: Element[] | undefined;
  let reached: Element | undefined;
  const align = () => {
    if (edge === undefined) return;
    if (
      !node.isConnected ||
      node.data !== text ||
      !edge.target.isConnected ||
      edge.offset > edge.target.length
    )
      return stop();
    const selection = document.getSelection();
    if (
      selection &&
      (selection.anchorNode !== node ||
        selection.anchorOffset !== anchor ||
        selection.focusNode !== edge.target ||
        selection.focusOffset !== edge.offset)
    )
      selection.setBaseAndExtent(node, anchor, edge.target, edge.offset);
  };
  const move = (e: MouseEvent) => {
    edge = undefined;
    if (e.type === "mousemove" && e.buttons !== 1) return stop();
    const hit =
      e.target instanceof Element && e.target.closest(".image-text-line");
    const box = line.getBoundingClientRect();
    const inStart = e.clientY >= box.top && e.clientY < box.bottom;
    const previousColumn = reached;
    // 完整读序下，两端的细字可能错开半行以上。此时只保留鼠标确实
    // 拖到过的那一栏，不能凭很窄的重叠从留白吸到陌生的下一行。
    const canReach = (item: Element, rect: DOMRect) =>
      !layout ||
      item === previousColumn ||
      Math.min(rect.bottom, box.bottom) - Math.max(rect.top, box.top) >=
        Math.min(rect.height, box.height) / 2;
    if (hit) {
      // 跨排框的字尾留白仍会命中外层 div。只有命中文字、起始框、
      // 同排相邻栏，或已经拖离起始行时才交还原生选择。
      if (
        hit === line ||
        e.target !== hit ||
        !inStart ||
        ((neighbors ??= adjacentColumns(line, box, layout)).includes(hit) &&
          canReach(hit, hit.getBoundingClientRect()))
      ) {
        reached = hit;
        return;
      }
    }
    const left = e.clientX < box.left;
    if (!left && e.clientX < box.right) return;
    // 以鼠标横向到达的最远一栏为终点。按实际位置计算，浏览器合并
    // 中间的鼠标事件或指针折回两栏之间时也能正确命中。
    neighbors ??= adjacentColumns(line, box, layout);
    // 快速拖动可能只命中首尾两栏。向回微调时，中间的矮栏也已
    // 被跨过。指针从未到达的旁栏下方仍按空隙处理。
    const previous =
      reached && neighbors.includes(reached)
        ? reached.getBoundingClientRect()
        : undefined;
    reached = undefined;
    let target = node;
    let offset = left ? 0 : node.length;
    let last = box;
    for (const other of neighbors) {
      const rect = other.getBoundingClientRect();
      if (!canReach(other, rect)) continue;
      if (left ? e.clientX >= rect.right : e.clientX < rect.left) continue;
      if (left ? rect.left >= last.left : rect.right <= last.right) continue;
      if (e.clientY < rect.top || e.clientY >= rect.bottom) {
        if (
          !inStart ||
          !previous ||
          (left ? rect.left < previous.left : rect.right > previous.right)
        )
          continue;
      }
      reached = other;
      const glyphs = other.querySelector(".image-text-glyphs")?.firstChild;
      if (!(glyphs instanceof Text)) continue;
      const at = columnOffset(glyphs, rect, e.clientX);
      if (at === undefined || at === (left ? glyphs.length : 0)) continue;
      target = glyphs;
      offset = at;
      last = rect;
    }
    if (!inStart && target === node) return;
    edge = { target, offset };
    // 首次移动就越出起点时，先让浏览器开始原生拖选。提前扩展折叠的
    // 选区会把这次手势变成拖放文字，后续就收不到选择终点。
    if (e.type === "mouseup" || !document.getSelection()?.isCollapsed) align();
  };
  // 原生拖选的默认行为在 mousemove 之后更新选区。只在偏离目标时重设，
  // 向其他行移动时立即放回原生跨行选择。
  document.addEventListener("selectionchange", align, options);
  window.addEventListener("mousemove", move, options);
  window.addEventListener(
    "mouseup",
    (e) => {
      if (e.button === 0) move(e);
      stop();
    },
    options,
  );
  window.addEventListener("blur", stop, options);
  window.addEventListener("dragstart", stop, options);
  window.addEventListener("pointercancel", stop, options);
  window.addEventListener("keydown", stop, options);
  return controller;
}

function FittedLine({
  index,
  inactive,
  text,
  box,
  score,
  parallelRow,
}: {
  readonly index: number;
  readonly inactive: boolean;
  readonly text: string;
  readonly box: { left: number; top: number; width: number; height: number };
  readonly score?: number;
  readonly parallelRow?: number;
}) {
  const glyphs = useRef<HTMLSpanElement>(null);
  useLayoutEffect(() => {
    if (inactive) return;
    const measured = glyphs.current?.scrollWidth ?? 0;
    if (glyphs.current)
      glyphs.current.style.transform = `scaleX(${measured > box.width ? box.width / measured : 1})`;
  }, [inactive, text, box.width, box.height]);
  // 低置信提示：score 已知且 <80% 时加标记与悬停说明（Classic 阈值）；
  // unknown（score 缺失）不标记。仅提示，不提供编辑。
  const lowConfidence = isLowConfidence(score ?? null);
  return (
    <div
      className={
        lowConfidence ? "image-text-line low-confidence" : "image-text-line"
      }
      title={score === undefined ? undefined : confidenceLabel(score)}
      data-line-index={index}
      data-parallel-row={parallelRow}
      style={{
        left: `${box.left}px`,
        top: `${box.top}px`,
        width: `${box.width}px`,
        height: `${box.height}px`,
        fontSize: `${box.height}px`,
      }}
    >
      <span className="image-text-glyphs" ref={glyphs}>
        {text}
      </span>
      {"\n"}
    </div>
  );
}
