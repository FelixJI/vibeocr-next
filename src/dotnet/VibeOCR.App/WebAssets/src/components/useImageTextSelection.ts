import { type RefObject, useLayoutEffect, useMemo, useState } from "react";

import { columnExclusions } from "./imageTextColumn";
import type { ImageTextLine } from "./imageTextLayerGeometry";

function selectedRange(editor: HTMLElement | null) {
  const current = document.getSelection();
  if (!current || current.rangeCount !== 1 || current.isCollapsed) return;
  const range = current.getRangeAt(0);
  const ancestor = range.commonAncestorContainer;
  const element =
    ancestor instanceof Element ? ancestor : ancestor.parentElement;
  const layer = element?.closest(".image-text-layer");
  if (layer && editor?.contains(layer)) return range;
}

function* outsideBoxes(first: Element, last: Element) {
  for (
    let row = first.previousElementSibling;
    row;
    row = row.previousElementSibling
  )
    yield row.getBoundingClientRect();
  for (let row = last.nextElementSibling; row; row = row.nextElementSibling)
    yield row.getBoundingClientRect();
}

function columnFor(range: Range) {
  const { startContainer, endContainer, startOffset, endOffset } = range;
  if (
    !(startContainer instanceof Text && endContainer instanceof Text) ||
    startOffset === startContainer.length ||
    endOffset === 0
  )
    return;
  if (
    !startContainer.parentElement?.matches(".image-text-glyphs") ||
    !endContainer.parentElement?.matches(".image-text-glyphs")
  )
    return;
  const first = startContainer.parentElement.closest(".image-text-line");
  const last = endContainer.parentElement.closest(".image-text-line");
  if (
    !first ||
    !last ||
    first === last ||
    first.parentElement !== last.parentElement
  )
    return;

  const rows = [first];
  for (let row = first.nextElementSibling; row; row = row.nextElementSibling) {
    rows.push(row);
    if (row === last) break;
  }
  const excluded = columnExclusions(
    rows.map((row) => {
      const { top, bottom, left, right } = row.getBoundingClientRect();
      return {
        top,
        bottom,
        left,
        right,
        parallelRow: row.getAttribute("data-parallel-row"),
      };
    }),
    outsideBoxes(first, last),
  );
  if (!excluded) return;
  const indices = new Set(excluded);
  const side = rows.filter((_, index) => indices.has(index));
  return {
    count: rows.length - side.length,
    total: rows.length,
    // 键盘微调首尾子串时仍然属于同一列。
    matches: (other?: Range) =>
      other?.startContainer === startContainer &&
      other.startOffset < startContainer.length &&
      other.endContainer === endContainer &&
      other.endOffset > 0,
    restrict(active: boolean) {
      for (const row of side)
        row.toggleAttribute("data-outside-column", active);
    },
  };
}

interface ColumnAction {
  count: number;
  total: number;
  active: boolean;
  toggle: () => void;
}

export function useImageTextSelection(
  editor: RefObject<HTMLElement | null>,
  key: string,
  lines: readonly ImageTextLine[],
) {
  // 宿主可重复投影同一张图。只在可选原文、顺序、行框或绑定确实改变
  // 时使选区与菜单失效，分数更新不影响复制。
  const [source, setSource] = useState({ key, lines });
  const changed = useMemo(
    () =>
      source.key !== key ||
      (!!key &&
        source.lines !== lines &&
        (source.lines.length !== lines.length ||
          lines.some(({ text, bbox }, index) => {
            const previous = source.lines[index];
            return (
              previous?.text !== text ||
              bbox.some((value, i) => previous.bbox[i] !== value)
            );
          }))),
    [key, lines, source],
  );
  if (changed) setSource({ key, lines });

  const [selection, setSelection] = useState<{
    source: typeof source;
    column?: ColumnAction;
  }>();

  useLayoutEffect(() => {
    const root = editor.current;
    if (!source.key || !root) return;
    const controller = new AbortController();
    const options = { signal: controller.signal };
    let column: ReturnType<typeof columnFor>;
    let active = false;
    let dragging = false;
    const clear = () => {
      if (active) column?.restrict(false);
      column = undefined;
      active = false;
    };
    const toggle = () => {
      if (controller.signal.aborted || !column?.matches(selectedRange(root)))
        return;
      active = !active;
      column.restrict(active);
      show();
    };
    function show() {
      setSelection({
        source,
        column: column && {
          count: column.count,
          total: column.total,
          active,
          toggle,
        },
      });
    }
    const sync = () => {
      const range = selectedRange(root);
      if (column?.matches(range)) return;
      clear();
      if (!range || !range.toString()) {
        setSelection(undefined);
        return;
      }
      // 原生拖选过程中不逐帧测量全部框。仅在松开指针后判断是否能限定列。
      if (!dragging) column = columnFor(range);
      show();
    };
    const finish = () => {
      if (!dragging) return;
      dragging = false;
      sync();
    };
    document.addEventListener("selectionchange", sync, options);
    window.addEventListener(
      "pointerdown",
      (event) => {
        if (
          event.button !== 0 ||
          !(event.target instanceof Element) ||
          !root.contains(event.target) ||
          !event.target.closest(".image-text-layer")
        )
          return;
        // 下一手势的原生命中测试之前还原旁栏，右键菜单沿用已选的列。
        // CSS 排除的旁栏仍在 DOM Range 内，不收起旧选区会被当作拖动文本。
        if (active && !event.shiftKey && column?.matches(selectedRange(root)))
          document.getSelection()?.removeAllRanges();
        clear();
        dragging = true;
      },
      { ...options, capture: true },
    );
    window.addEventListener("pointerup", finish, options);
    window.addEventListener("pointercancel", finish, options);
    window.addEventListener("blur", finish, options);
    return () => {
      controller.abort();
      if (selectedRange(root)) document.getSelection()?.removeAllRanges();
      clear();
    };
  }, [editor, source]);

  const visible = selection?.source === source ? selection : undefined;
  return {
    source,
    hasSelection: !!visible,
    column: visible?.column,
    readLayerSelection() {
      const range = key ? selectedRange(editor.current) : undefined;
      if (!range) return "";
      // Range 包含被排除的 DOM 节点。列模式与 Chromium 原生复制一起
      // 读取可选的文字，普通模式继续逐字保留原 Range。
      return visible?.column?.active
        ? (document.getSelection()?.toString() ?? "")
        : range.toString();
    },
  };
}
