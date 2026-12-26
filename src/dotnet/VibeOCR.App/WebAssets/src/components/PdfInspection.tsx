import type { PdfPreviewPosition } from "../app/actions";
import {
  Button,
  Checkbox,
  Input,
  Textarea,
  Tooltip,
} from "@fluentui/react-components";
import {
  useCallback,
  useEffect,
  useLayoutEffect,
  useRef,
  useState,
  useSyncExternalStore,
} from "react";
import type { AppActions, PdfPageActions } from "../app/types";

import { progressivePreviewDecoder } from "./progressivePreviewDecoder";

import { isImeCompositionEvent } from "../app/keyboard";
import { ChevronDown, ChevronUp, Layers } from "lucide-react";
import { isLowConfidence, LOW_CONFIDENCE_THRESHOLD } from "./resultTextModes";
import { nextReviewIndex } from "./lowConfidenceReview";

interface Resource {
  readonly url: string;
}
interface Block {
  readonly index: number;
  readonly text: string;
  readonly bbox: readonly [number, number, number, number];
  readonly source: "ocr" | "native";
  readonly confidence?: number;
  readonly edited: boolean;
  readonly textTruncated: boolean;
}

interface Inspection {
  readonly blocks: readonly Block[];
  readonly truncated: boolean;
}
function blocksFrom(value: unknown, page: number): Inspection {
  if (
    !value ||
    typeof value !== "object" ||
    !("page" in value) ||
    value.page !== page
  )
    throw new Error("页面资源与当前页不一致");
  const payload = value as Record<string, unknown>;
  const result: Block[] = [];
  let truncated = payload.truncated === true;
  for (const source of ["ocr", "native"] as const) {
    const entries = payload[source === "ocr" ? "ocr_blocks" : "native_lines"];
    if (!Array.isArray(entries)) continue;
    if (entries.length > 1000 - result.length) truncated = true;
    entries
      .slice(0, 1000 - result.length)
      .forEach((entry: unknown, index: number) => {
        if (!entry || typeof entry !== "object") return;
        const item = entry as Record<string, unknown>;
        const bbox: unknown = item.bbox;
        const text = source === "ocr" ? item.text : item.text_preview;
        if (
          typeof text !== "string" ||
          !Array.isArray(bbox) ||
          bbox.length !== 4 ||
          !bbox.every(
            (n: unknown) => typeof n === "number" && Number.isFinite(n),
          ) ||
          bbox[2] <= bbox[0] ||
          bbox[3] <= bbox[1]
        )
          return;
        if (
          source === "ocr" &&
          (!Number.isInteger(item.index) || Number(item.index) < 0)
        )
          return;
        result.push({
          index: source === "ocr" ? Number(item.index) : index,
          text: text.slice(0, 2000),
          textTruncated: item.text_truncated === true || text.length > 2000,
          bbox: bbox as [number, number, number, number],
          source,
          edited: item.is_manually_edited === true,
          confidence:
            source === "ocr" &&
            item.score_unknown === false &&
            typeof item.score === "number" &&
            Number.isFinite(item.score) &&
            item.score >= 0 &&
            item.score <= 1
              ? item.score
              : undefined,
        });
      });
  }
  return {
    blocks: result,
    truncated: truncated || result.some((block) => block.textTruncated),
  };
}

// 低于阈值的块不能在原图或列表中被舍入成阈值本身。
function confidenceLabel(score: number, decimals: 0 | 1) {
  const percent = score * 100;
  const rounded = decimals === 0 ? Math.round(percent) : percent.toFixed(1);
  const threshold = LOW_CONFIDENCE_THRESHOLD * 100;
  return isLowConfidence(score) && Number(rounded) >= threshold
    ? `低于 ${threshold}%`
    : `${rounded}%`;
}

function blockLabel(block: Block): string {
  return `${block.source === "ocr" ? "OCR" : "已有 PDF 文字层 / 来源未知"} · ${
    block.confidence === undefined
      ? "置信度未知"
      : `置信度 ${confidenceLabel(block.confidence, 1)}`
  }${block.edited ? " · 人工修改" : ""} · ${block.text}`;
}

// 预览位置（纯预览状态）：高频滚动/击键只保留单个在途命令与最新待发送值。
type PreviewPositionUpdate = Required<PdfPreviewPosition>;

export function PdfInspection({
  position,
  page,
  count,
  revision,
  sessionId,
  preview,
  inspect,
  status,
  busy,
  canEdit,
  actions,
  registerPositionFlush,
  registerNativePositionFlush,
  documentId,
  canDemandPages,
  logicalSize,
  demandIdentity,
  reportPreviewDemand,
  focusSignal,
  layerInfoOpen: layerInfoOpenProp,
  onLayerInfoToggle,
}: {
  readonly position?: Readonly<Record<string, unknown>>;
  readonly page: number;
  readonly count: number;
  readonly revision: number;
  readonly sessionId: string;
  readonly preview?: Resource;
  readonly inspect?: Resource;
  readonly status: string;
  readonly busy: boolean;
  readonly canEdit: boolean;
  readonly actions: PdfPageActions;
  readonly documentId?: string;
  readonly registerNativePositionFlush?: AppActions["registerPdfPreviewFlush"];
  readonly registerPositionFlush?: (
    flush: (() => Promise<void>) | null,
  ) => void;
  /** 严格 true 时启用按需预览：逻辑尺寸来自页面 points，渐进资源经共享
   * decoder decode 完成后再替换旧图；缺字段走 legacy 自然像素语义。 */
  readonly canDemandPages?: boolean;
  /** 当前页 PDF points（width/height），仅 canDemandPages 时作为缩放权威。 */
  readonly logicalSize?: {
    readonly width: number;
    readonly height: number;
  };
  /** 当前检查身份（doc/session/pageKey/gen）：共享 decoder 的所有权 token。 */
  readonly demandIdentity?: string;
  /** 当前页按 CSS 显示几何×DPR 需要的最长像素边（正整数），携带 identity
   * 供父级配对，避免迟到旧页尺寸绑定到新选中页。 */
  readonly reportPreviewDemand?: (identity: string, maxEdge: number) => void;
  /** 每次递增都把焦点移到检查视口：页详情进入后翻页/平移键立即可用。 */
  readonly focusSignal?: number;
  /** 受控的「文字层信息」面板开关（父级持有以跨翻页保持）；缺省用内部状态。 */
  readonly layerInfoOpen?: boolean;
  readonly onLayerInfoToggle?: () => void;
}) {
  const viewport = useRef<HTMLDivElement>(null);
  const drag = useRef<{
    x: number;
    y: number;
    left: number;
    top: number;
  } | null>(null);
  const [inspection, setInspection] = useState<Inspection | null>(null);
  const blocks = inspection?.blocks ?? [];
  const truncated = inspection?.truncated;
  const [error, setError] = useState("");
  const url = inspect?.url;
  const [inspectionUrl, setInspectionUrl] = useState(url);
  const [imageFailed, setImageFailed] = useState(false);
  const [imageDimensions, setImageDimensions] = useState({
    width: 612,
    height: 792,
  });
  const [space, setSpace] = useState({ width: 600, height: 480 });
  const [zoom, setZoom] = useState<number | null>(
    typeof position?.zoom === "number" ? position.zoom : null,
  );
  const [showBoxes, setShowBoxes] = useState(position?.showBoxes !== false);
  const [selection, setSelection] = useState<{
    source: Block["source"];
    index: number;
    review?: boolean;
    originalText?: string;
  } | null>(
    position?.revision === revision &&
      position?.page === page &&
      typeof position.block === "number"
      ? {
          source: "ocr",
          index: position.block,
          originalText:
            typeof position.originalText === "string"
              ? position.originalText
              : undefined,
        }
      : null,
  );
  const matched =
    blocks.find(
      (block) =>
        block.source === selection?.source && block.index === selection.index,
    ) ?? null;
  const [draft, setDraft] = useState(
    position?.revision === revision &&
      position?.page === page &&
      typeof position.draft === "string"
      ? position.draft
      : "",
  );
  const [submitting, setSubmitting] = useState(false);
  // 同页选块守卫被触发后的提示；草稿恢复原文、取消或真正切换后清除。
  const [switchNotice, setSwitchNotice] = useState(false);
  // 校正基准属于草稿，刷新期间不能丢失，也不能拿复用同一编号的新文字替换。
  const originalText =
    selection?.source === "ocr"
      ? (selection.originalText ??
        (matched && !matched.textTruncated ? matched.text : null))
      : null;
  const draftPending = originalText !== null && draft !== originalText;
  const draftConflict =
    inspection !== null &&
    originalText !== null &&
    (!matched || matched.textTruncated || matched.text !== originalText);
  const selected = draftConflict ? null : matched;
  if (inspectionUrl !== url) {
    setInspectionUrl(url);
    setInspection(null);
    setError("");
    // 刷新可复用宿主编号。未编辑的定位仅属于旧检查结果，不能被当成新块的草稿。
    if (selected && !draftPending) {
      setSelection(null);
      setDraft("");
      setSwitchNotice(false);
    } else if (
      selection &&
      originalText !== null &&
      selection.originalText === undefined
    ) {
      setSelection({ ...selection, originalText });
    }
  }
  const noticeRef = useRef<HTMLParagraphElement>(null);
  const alive = useRef(true);
  const actionsRef = useRef(actions);
  useEffect(() => {
    actionsRef.current = actions;
  }, [actions]);
  const initialPosition = useRef(position);
  const restoredPosition = useRef(
    !position || !(Number(position.left) || Number(position.top)),
  );
  const restoredImage = useRef(false);
  const pendingPosition = useRef<PreviewPositionUpdate | null>(null);
  const drainingPosition = useRef<Promise<void> | null>(null);
  // 单个在途 + 最新 pending：同一时刻至多一个排空任务，重复调度直接复用同一
  // promise，不追加链；只有 run 确认成功才视为提交完成，未确认时保留待发送
  // 值并使排空失败，切换/关闭命令因此不发出。
  const drainPosition = useCallback((): Promise<void> => {
    const existing = drainingPosition.current;
    if (existing) return existing;
    // 无待发送值时直接完成：不能登记空任务，否则其同步结束时序会把已完
    // 成的 promise 留在唯一任务槽里，后续最新值永远不会被发送。
    if (!pendingPosition.current) return Promise.resolve();
    const task = (async () => {
      try {
        while (pendingPosition.current) {
          const current = pendingPosition.current;
          pendingPosition.current = null;
          let confirmed = false;
          try {
            confirmed = await actionsRef.current.run({
              type: "pdf.setPreviewPosition",
              position: current,
            });
          } catch {
            confirmed = false;
          }
          if (!confirmed) {
            // 未确认提交：保留待发送值（较新的值优先）供重试，排空以失败结束。
            pendingPosition.current ??= current;
            throw new Error("preview position update was not confirmed");
          }
        }
      } finally {
        drainingPosition.current = null;
      }
    })();
    drainingPosition.current = task;
    return task;
  }, []);
  const schedulePosition = useCallback(
    (update: PreviewPositionUpdate) => {
      pendingPosition.current = update;
      void drainPosition().catch(() => undefined);
    },
    [drainPosition],
  );
  // 切换/卸载前的排空：可等待，返回即表示最后位置/草稿已被宿主确认提交；
  // 关闭可能被用户取消或远端失败，同样只补发不丢弃。
  const flushPosition = drainPosition;
  useEffect(() => {
    registerPositionFlush?.(flushPosition);
    const unregisterNative = documentId
      ? registerNativePositionFlush?.(documentId, flushPosition)
      : undefined;
    return () => {
      unregisterNative?.();
      registerPositionFlush?.(null);
      // 非切换路径的卸载（翻页/修订/路由变化）也排空最后状态；后续任何
      // 激活/关闭命令都会先 await 同一排空任务。
      void flushPosition().catch(() => undefined);
    };
  }, [
    registerPositionFlush,
    registerNativePositionFlush,
    documentId,
    flushPosition,
  ]);
  const rememberPosition = () => {
    const node = viewport.current;
    schedulePosition({
      zoom,
      left: restoredPosition.current
        ? (node?.scrollLeft ?? 0)
        : Number(initialPosition.current?.left) || 0,
      top: restoredPosition.current
        ? (node?.scrollTop ?? 0)
        : Number(initialPosition.current?.top) || 0,
      showBoxes,
      block: selection?.index ?? null,
      draft,
      originalText,
      revision,
      page,
    });
  };
  useEffect(() => {
    schedulePosition({
      zoom,
      left: restoredPosition.current
        ? (viewport.current?.scrollLeft ?? 0)
        : Number(initialPosition.current?.left) || 0,
      top: restoredPosition.current
        ? (viewport.current?.scrollTop ?? 0)
        : Number(initialPosition.current?.top) || 0,
      showBoxes,
      block: selection?.index ?? null,
      draft,
      originalText,
      revision,
      page,
    });
  }, [
    schedulePosition,
    zoom,
    showBoxes,
    selection?.index,
    draft,
    originalText,
    revision,
    page,
  ]);
  useEffect(() => {
    alive.current = true;
    return () => {
      alive.current = false;
    };
  }, []);
  // 按需预览（canDemandPages 严格 true）：缩放/坐标权威固定来自页面 points
  // （96/72 转 CSS 像素）；legacy 路径保持 onLoad naturalWidth 语义。
  const demandMode = canDemandPages === true;
  const previewUrl = preview?.url ?? "";
  const logicalDimensions =
    demandMode && logicalSize && logicalSize.width > 0 && logicalSize.height > 0
      ? {
          width: (logicalSize.width * 96) / 72,
          height: (logicalSize.height * 96) / 72,
        }
      : undefined;
  // 拿不到有效逻辑 geometry 时仅显示基础图，但不用自然像素当缩放权威：
  // demand 模式下 imageDimensions 永不更新，保持默认几何。
  const dimensions = demandMode
    ? (logicalDimensions ?? imageDimensions)
    : imageDimensions;
  const [devicePixelRatio, setDevicePixelRatio] = useState(
    () => window.devicePixelRatio || 1,
  );
  // 每次变化后重绑当前 resolution 查询：1→1.5 触发后再 1.5→2 也能触发。
  useEffect(() => {
    if (!demandMode) return;
    const media = window.matchMedia?.(`(resolution: ${devicePixelRatio}dppx)`);
    if (!media || typeof media.addEventListener !== "function") return;
    const onChange = () => setDevicePixelRatio(window.devicePixelRatio || 1);
    media.addEventListener("change", onChange);
    return () => media.removeEventListener("change", onChange);
  }, [demandMode, devicePixelRatio]);
  // 渐进预览：共享 decoder（跨页/文档/路由卸载唯一 issued decode）；首图与
  // 升级同一路径，空 committed 不回退最新 URL，展示只依赖已提交图。
  const progressive = useSyncExternalStore(
    progressivePreviewDecoder.subscribe,
    progressivePreviewDecoder.getSnapshot,
  );
  const [previewOwner] = useState(() => Symbol());
  useLayoutEffect(() => {
    if (!demandMode) return;
    return () => progressivePreviewDecoder.release(previewOwner);
  }, [demandMode, previewOwner]);
  useLayoutEffect(() => {
    if (demandMode) progressivePreviewDecoder.request(previewOwner, previewUrl);
  }, [demandMode, previewOwner, previewUrl]);
  const ownsPreview = demandMode && progressive.owner === previewOwner;
  const decodeFailed = ownsPreview && progressive.failed;
  const committedImage = ownsPreview ? progressive.committed : null;
  const previewAlt = `当前第 ${page + 1} 页高清预览`;
  const restoreImagePosition = useCallback(() => {
    if (restoredImage.current) return;
    restoredImage.current = true;
    requestAnimationFrame(() => {
      const node = viewport.current;
      const saved = initialPosition.current;
      if (alive.current && node && saved && !restoredPosition.current) {
        node.scrollLeft = typeof saved.left === "number" ? saved.left : 0;
        node.scrollTop = typeof saved.top === "number" ? saved.top : 0;
        restoredPosition.current = true;
      }
    });
  }, []);
  const mountDecodedImage = useCallback(
    (sheet: HTMLDivElement | null) => {
      if (!sheet || !committedImage) return;
      const detach = progressivePreviewDecoder.attach(
        previewOwner,
        sheet,
        previewAlt,
      );
      if (detach) restoreImagePosition();
      return detach;
    },
    [committedImage, previewOwner, previewAlt, restoreImagePosition],
  );
  useEffect(() => {
    const element = viewport.current;
    if (!element || typeof ResizeObserver === "undefined") return;
    const observer = new ResizeObserver(() =>
      setSpace({ width: element.clientWidth, height: element.clientHeight }),
    );
    observer.observe(element);
    return () => observer.disconnect();
  }, []);
  useEffect(() => {
    // 宿主撤下检查资源（显式刷新、修订切换）时立即清掉旧文字框，不让旧框
    // 叠在新预览上等待重新下发。
    if (!url) return;
    const cancellation = new AbortController();
    void fetch(url, {
      cache: "no-store",
      credentials: "omit",
      signal: cancellation.signal,
    })
      .then(async (response) => {
        if (!response.ok) throw new Error(`HTTP ${response.status}`);
        const value: unknown = await response.json();
        return blocksFrom(value, page);
      })
      .then((value) => {
        if (!cancellation.signal.aborted) {
          setInspection(value);
          setError("");
        }
      })
      .catch(() => {
        if (!cancellation.signal.aborted)
          setError("文字框读取失败，请重试当前页。");
      });
    return () => cancellation.abort();
  }, [url, page, sessionId, documentId, demandIdentity]);
  const fit = Math.min(
    (space.width - 24) / dimensions.width,
    (space.height - 24) / dimensions.height,
  );
  const scale = zoom ?? Math.max(0.01, fit);
  // 缩放/fit/viewport resize/DPR 变化重新报告当前页需要的最长像素边；携带
  // 检查身份供父级配对；缺页尺寸时先按实测视口请求基础预览。
  const logicalWidth = logicalDimensions?.width ?? 0;
  const logicalHeight = logicalDimensions?.height ?? 0;
  useEffect(() => {
    if (!demandMode || !reportPreviewDemand) return;
    const cssEdge =
      logicalWidth > 0 && logicalHeight > 0
        ? Math.max(logicalWidth, logicalHeight) * scale
        : Math.max(
            viewport.current?.clientWidth ?? 0,
            viewport.current?.clientHeight ?? 0,
          );
    const maxEdge = Math.ceil(cssEdge * devicePixelRatio);
    if (maxEdge > 0) reportPreviewDemand(demandIdentity ?? "", maxEdge);
  }, [
    demandMode,
    reportPreviewDemand,
    demandIdentity,
    logicalWidth,
    logicalHeight,
    space,
    scale,
    devicePixelRatio,
  ]);
  const changeZoom = (factor: number) =>
    setZoom(Math.max(0.05, Math.min(8, scale * factor)));
  const flip = (target: number) => {
    if (target >= 0 && target < count)
      void actions.run({ type: "pdf.setCurrentPage", page: target });
  };
  // 返回是否真的取消了内容：有待取消的选择/草稿/提交时 Esc 被这里消费，
  // 否则交给页详情层（Esc 返回总览）。
  const cancel = (): boolean => {
    const consumed =
      selection !== null || draft !== "" || error !== "" || submitting;
    setSelection(null);
    setDraft("");
    setError("");
    setSwitchNotice(false);
    if (submitting) void actions.run({ type: "pdf.cancel" });
    return consumed;
  };
  const submit = async () => {
    if (
      !selected ||
      selected.source !== "ocr" ||
      !draft.trim() ||
      !sessionId ||
      submitting ||
      busy
    )
      return;
    setSubmitting(true);
    setError("");
    try {
      const ok = await actions.run({
        type: "pdf.updateBlockText",
        sessionId,
        revision,
        page,
        blockIndex: selected.index,
        expectedOldText: selected.text,
        newText: draft,
      });
      if (alive.current) {
        if (ok) {
          setSelection(null);
          setDraft("");
          setSwitchNotice(false);
        } else
          setError("校正未确认，请查看操作反馈；原稿保留。失联时请重开复检。");
      }
    } catch {
      if (alive.current) setError("校正未确认，请重开文档复检。");
    } finally {
      if (alive.current) setSubmitting(false);
    }
  };
  // 显式刷新：清除失败态，检查资源替换时再清除归属旧 URL 的文字框。
  // 宿主读取当前页高清预览与检查
  // 数据（legacy 释放后重拉；按需模式驱逐当前页缓存后重新下发）。
  const refresh = () => {
    setError("");
    setImageFailed(false);
    progressivePreviewDecoder.retry(previewOwner);
    void actions.run({ type: "pdf.retryPageInspect" });
  };
  // 进入页详情（focusSignal 递增）时聚焦视口，键盘翻页/平移无需再点一次。
  useEffect(() => {
    if (!focusSignal) return;
    viewport.current?.focus();
  }, [focusSignal]);
  // 跳页：输入 1..count 的整数后回车或「跳转」；越界/非整数不发出命令。
  const [jump, setJump] = useState("");
  const jumpTarget = Number(jump);
  const jumpValid =
    jump.trim() !== "" &&
    Number.isInteger(jumpTarget) &&
    jumpTarget >= 1 &&
    jumpTarget <= count;
  const jumpTo = () => {
    if (!jumpValid) return;
    flip(jumpTarget - 1);
    setJump("");
  };
  const [internalLayerInfo, setInternalLayerInfo] = useState(false);
  const layerInfoOpen = layerInfoOpenProp ?? internalLayerInfo;
  const showSide = layerInfoOpen || selected !== null || draftConflict;
  const toggleLayerInfo = () => {
    if (onLayerInfoToggle) onLayerInfoToggle();
    else setInternalLayerInfo((value) => !value);
  };
  const layerInfoId = `pdf-layer-info-${page}`;
  const ocrCount = blocks.filter((block) => block.source === "ocr").length;
  const nativeCount = blocks.length - ocrCount;
  const editedCount = blocks.filter((block) => block.edited).length;
  const confidences = blocks.flatMap((block) =>
    block.confidence === undefined ? [] : [block.confidence],
  );
  const averageConfidence =
    confidences.length === 0
      ? null
      : Math.round(
          (confidences.reduce((sum, value) => sum + value, 0) /
            confidences.length) *
            100,
        );
  // 数组位置仅用于遍历。选中、恢复与校正始终使用宿主块编号。
  const targets = blocks.flatMap((block, index) =>
    block.source === "ocr" &&
    !block.edited &&
    isLowConfidence(block.confidence ?? null)
      ? [index]
      : [],
  );
  const anchor = selected ? blocks.indexOf(selected) : undefined;
  const ordinal = anchor === undefined ? -1 : targets.indexOf(anchor);
  const activeItem = useRef<HTMLButtonElement>(null);
  const editor = useRef<HTMLTextAreaElement>(null);
  // 列表可在定位后才展开。只滚动列表自身，避免窄屏下把原图和导航挤出视野。
  useLayoutEffect(() => {
    const row = activeItem.current;
    const list = row?.closest("ol");
    if (!row || !list) return;
    const delta =
      row.getBoundingClientRect().top - list.getBoundingClientRect().top;
    if (delta < 0 || delta + row.offsetHeight > list.clientHeight)
      list.scrollTop += delta - (list.clientHeight - row.offsetHeight) / 2;
  }, [layerInfoOpen, selected, selection]);
  // 定位后即使首图稍后才到达，或缩放改变了几何，也要能看到对应原文。
  // 不改动宿主恢复的滚动位置，也不在输入草稿时反复滚动。
  const hasSheet = demandMode ? !!committedImage : !!previewUrl;
  useLayoutEffect(() => {
    if (!selection?.review || !selected || !showBoxes || !hasSheet) return;
    const frame = requestAnimationFrame(() => {
      viewport.current
        ?.querySelector(".pdf-text-box.selected")
        ?.scrollIntoView?.({ block: "nearest", inline: "start" });
    });
    return () => cancelAnimationFrame(frame);
  }, [
    selection,
    selected,
    showBoxes,
    hasSheet,
    scale,
    dimensions.width,
    dimensions.height,
  ]);
  // 同页选块守卫：当前 OCR 块草稿已偏离原文（含清空）时，切到其他块会丢稿。
  // 图框、列表与低置信导航共用：此时保留选择、草稿与提交身份，只提示先提交或取消；同一
  // 块重复点击不丢稿，草稿恢复原文或显式取消后可直接切换。
  const selectBlock = (block: Block, review = false) => {
    if (submitting) return;
    const same =
      selection?.source === block.source && selection.index === block.index;
    if (draftConflict || (!same && draftPending)) {
      setSwitchNotice(true);
      // 窄屏下编辑器位于原图下方，提示可能在屏幕之外。
      requestAnimationFrame(() =>
        noticeRef.current?.scrollIntoView?.({ block: "nearest" }),
      );
      return;
    }
    setSelection({
      source: block.source,
      index: block.index,
      review,
      originalText:
        block.source === "ocr" && !block.textTruncated ? block.text : undefined,
    });
    if (!same) setDraft(block.text);
    setSwitchNotice(false);
    setError("");
    if (review) {
      restoredPosition.current = true;
      setShowBoxes(true);
      return;
    }
    requestAnimationFrame(() => {
      viewport.current
        ?.querySelector(
          `.pdf-text-box.${block.source}[data-block-index="${block.index}"]`,
        )
        ?.scrollIntoView?.({ block: "nearest" });
    });
  };
  const reviewBlock = (direction: 1 | -1) => {
    const index = nextReviewIndex(targets, anchor, direction);
    if (index !== undefined) selectBlock(blocks[index]!, true);
  };
  return (
    <div
      className={`pdf-inspection${showSide ? " has-side" : ""}`}
      aria-busy={busy || submitting}
      onKeyDown={(event) => {
        // 组件内任意位置的 Esc 先取消校正选择/草稿/在途提交；只有真的取消
        // 了内容才消费按键，否则继续冒泡到页详情（返回总览）。输入法组合中
        // 的 Esc 只关候选。
        if (event.key !== "Escape" || event.defaultPrevented) return;
        if (isImeCompositionEvent(event.nativeEvent)) return;
        if (!cancel()) return;
        event.preventDefault();
        event.stopPropagation();
      }}
    >
      <div className="pdf-inspection-tools" aria-label="高清页面操作">
        <Button
          size="small"
          disabled={page <= 0}
          onClick={() => flip(page - 1)}
          aria-label="上一页"
        >
          ‹
        </Button>
        <span className="pdf-page-position">
          第 {page + 1} / {count} 页
        </span>
        <Button
          size="small"
          disabled={page + 1 >= count}
          onClick={() => flip(page + 1)}
          aria-label="下一页"
        >
          ›
        </Button>
        {/* 跳页框里是临时数字：Esc 直接返回总览（其余文本控件里的 Esc 不离开详情）。 */}
        <span className="pdf-jump" data-pdf-escape-through="">
          <span aria-hidden="true">跳至</span>
          <Input
            className="pdf-jump-input"
            size="small"
            type="number"
            min={1}
            max={count}
            inputMode="numeric"
            aria-label="跳转到第几页"
            value={jump}
            onChange={(_, data) => setJump(data.value)}
            onKeyDown={(event) => {
              if (event.key === "Enter") {
                event.preventDefault();
                jumpTo();
              }
            }}
          />
          <Button size="small" disabled={!jumpValid} onClick={jumpTo}>
            跳转
          </Button>
        </span>
        <Button
          size="small"
          onClick={() => changeZoom(1 / 1.25)}
          aria-label="缩小页面"
        >
          −
        </Button>
        <span className="pdf-zoom-value">{Math.round(scale * 100)}%</span>
        <Button
          size="small"
          onClick={() => changeZoom(1.25)}
          aria-label="放大页面"
        >
          +
        </Button>
        <Button size="small" onClick={() => setZoom(null)}>
          适应页面
        </Button>
        <Button size="small" onClick={() => setZoom(1)}>
          100%
        </Button>
        <Button
          size="small"
          appearance="subtle"
          disabled={busy || submitting}
          onClick={refresh}
        >
          刷新预览
        </Button>
        <Checkbox
          label="显示文字框"
          checked={showBoxes}
          onChange={(_, data) => setShowBoxes(data.checked === true)}
        />
        <Button
          size="small"
          appearance="subtle"
          aria-expanded={layerInfoOpen}
          aria-controls={layerInfoOpen ? layerInfoId : undefined}
          onClick={toggleLayerInfo}
          icon={<Layers aria-hidden="true" size={14} />}
        >
          文字层信息
        </Button>
        <Tooltip
          content="拖动空白区域平移；方向键平移，PageUp / PageDown 翻页，+ / − 缩放，0 适页。Esc 先取消校正选择与草稿，没有待取消内容时返回总览。"
          relationship="description"
        >
          <Button appearance="subtle" size="small" aria-label="页面操作帮助">
            ?
          </Button>
        </Tooltip>
      </div>
      <div className="pdf-inspection-hint">
        {inspection && (
          <div
            className="pdf-block-review"
            role="group"
            aria-label="本页低置信核对"
          >
            <span
              aria-live="polite"
              title={`仅统计已加载且未经人工修改、置信度低于 ${LOW_CONFIDENCE_THRESHOLD * 100}% 的 OCR 文字块`}
            >
              {ocrCount === 0
                ? "本页无可检查的 OCR 文字块"
                : confidences.length === 0
                  ? "本页 OCR 置信度未知"
                  : `本页${truncated ? "已加载 · " : ""}未修订低置信 ${targets.length} 块`}
              {truncated && "（已截断）"}
            </span>
            {targets.length > 0 && (
              <>
                <Button
                  size="small"
                  aria-label="上一个低置信文字块"
                  title="上一个低置信文字块"
                  disabled={submitting}
                  icon={<ChevronUp size={16} aria-hidden="true" />}
                  onClick={() => reviewBlock(-1)}
                />
                <Button
                  size="small"
                  aria-label="下一个低置信文字块"
                  title="下一个低置信文字块"
                  disabled={submitting}
                  icon={<ChevronDown size={16} aria-hidden="true" />}
                  onClick={() => reviewBlock(1)}
                />
                <span aria-live="polite">
                  {ordinal >= 0 && `第 ${ordinal + 1} 块`}
                </span>
                {ordinal >= 0 && canEdit && !selected?.textTruncated && (
                  <Button
                    size="small"
                    disabled={busy || submitting}
                    onClick={() => editor.current?.focus()}
                  >
                    校正此块
                  </Button>
                )}
              </>
            )}
          </div>
        )}
        <span>
          {canEdit && "换文字块前请先提交或取消校正。"}
          切页或修订变化会丢弃未提交的草稿。
        </span>
      </div>
      {(status === "pdf.inspect.failed" ||
        error ||
        imageFailed ||
        decodeFailed) && (
        <div role="alert">
          <p>{error || "高清页面读取失败，请重试当前页。"}</p>
          <Button
            onClick={() => {
              setError("");
              setImageFailed(false);
              progressivePreviewDecoder.retry(previewOwner);
              void actions.run({ type: "pdf.retryPageInspect" });
            }}
          >
            重试当前页
          </Button>
        </div>
      )}
      <div
        ref={viewport}
        className="pdf-inspection-viewport"
        role="region"
        tabIndex={0}
        aria-label="高清 PDF 页面"
        onKeyDown={(event) => {
          if (event.target !== event.currentTarget) return;
          // IME 组合中的任何键（含 Esc）先交给输入法消费。
          if (isImeCompositionEvent(event.nativeEvent)) return;
          const node = viewport.current;
          if (event.key === "PageUp") flip(page - 1);
          else if (event.key === "PageDown") flip(page + 1);
          else if (event.key === "+" || event.key === "=") changeZoom(1.25);
          else if (event.key === "-") changeZoom(1 / 1.25);
          else if (event.key === "0") setZoom(null);
          else if (
            node &&
            ["ArrowLeft", "ArrowRight", "ArrowUp", "ArrowDown"].includes(
              event.key,
            )
          ) {
            restoredPosition.current = true;
            node.scrollLeft +=
              event.key === "ArrowRight"
                ? 60
                : event.key === "ArrowLeft"
                  ? -60
                  : 0;
            node.scrollTop +=
              event.key === "ArrowDown"
                ? 60
                : event.key === "ArrowUp"
                  ? -60
                  : 0;
          } else return;
          event.preventDefault();
        }}
        onScroll={() => {
          if (restoredPosition.current) rememberPosition();
        }}
        onWheel={() => {
          restoredPosition.current = true;
        }}
        onPointerDown={(event) => {
          if (
            event.button !== 0 ||
            (event.target instanceof Element && event.target.closest("button"))
          )
            return;
          restoredPosition.current = true;
          const node = event.currentTarget;
          drag.current = {
            x: event.clientX,
            y: event.clientY,
            left: node.scrollLeft,
            top: node.scrollTop,
          };
          node.setPointerCapture(event.pointerId);
        }}
        onPointerMove={(event) => {
          if (!drag.current) return;
          event.currentTarget.scrollLeft =
            drag.current.left - (event.clientX - drag.current.x);
          event.currentTarget.scrollTop =
            drag.current.top - (event.clientY - drag.current.y);
        }}
        onPointerUp={() => {
          drag.current = null;
        }}
        onPointerCancel={() => {
          drag.current = null;
        }}
      >
        {(demandMode ? committedImage : previewUrl) ? (
          <div
            className="pdf-inspection-sheet"
            ref={mountDecodedImage}
            style={{
              width: dimensions.width * scale,
              height: dimensions.height * scale,
            }}
          >
            {!demandMode && (
              <img
                src={previewUrl}
                alt={previewAlt}
                draggable={false}
                onError={() => setImageFailed(true)}
                onLoad={(event) => {
                  setImageDimensions({
                    width: event.currentTarget.naturalWidth || 612,
                    height: event.currentTarget.naturalHeight || 792,
                  });
                  restoreImagePosition();
                }}
              />
            )}
            {showBoxes &&
              blocks.map((block) => (
                <button
                  key={`${block.source}:${block.index}`}
                  type="button"
                  data-block-index={block.index}
                  className={`pdf-text-box ${block.source}${selected === block ? " selected" : ""}`}
                  style={{
                    left: `${block.bbox[0] / 10}%`,
                    top: `${block.bbox[1] / 10}%`,
                    width: `${(block.bbox[2] - block.bbox[0]) / 10}%`,
                    height: `${(block.bbox[3] - block.bbox[1]) / 10}%`,
                  }}
                  title={blockLabel(block)}
                  aria-label={blockLabel(block)}
                  onClick={() => selectBlock(block)}
                />
              ))}
          </div>
        ) : !decodeFailed && status !== "pdf.inspect.failed" ? (
          <p aria-live="polite">
            {count > 0 ? "正在读取当前页高清预览…" : "打开文档后检查文字层。"}
          </p>
        ) : null}
      </div>
      {truncated && (
        <p role="status">
          当前页检查已截断（最多 1000 个框、每框 2000 字、全页 128000 字）。PDF
          内容完整保留；截断的文字块仅供检查。
        </p>
      )}
      {/* 宽屏下原图占满左侧剩余高度，文字层列表与校正编辑器收在右侧栏并各自
       滚动，展开列表与选块都不再挤占原图高度（样式见 PdfPage.css）；窄屏
       退回纵向流。 */}
      {showSide && (
        <div className="pdf-inspection-side">
          {layerInfoOpen && (
            <section
              className="pdf-layer-info"
              id={layerInfoId}
              aria-label="文字层信息"
            >
              <p className="pdf-layer-info-summary">
                {blocks.length === 0
                  ? "当前页没有可检查的文字块。"
                  : `共 ${blocks.length} 块 · OCR ${ocrCount} · 已有文字层 ${nativeCount}${
                      editedCount ? ` · 人工修改 ${editedCount}` : ""
                    }${
                      averageConfidence === null
                        ? ""
                        : ` · 平均置信度 ${averageConfidence}%`
                    }`}
              </p>
              {blocks.length > 0 && (
                <ol className="pdf-layer-list">
                  {blocks.map((block) => (
                    <li key={`${block.source}:${block.index}`}>
                      <button
                        type="button"
                        className={`pdf-layer-item ${block.source}${
                          selected === block ? " is-active" : ""
                        }`}
                        ref={selected === block ? activeItem : undefined}
                        aria-current={selected === block ? "true" : undefined}
                        title={blockLabel(block)}
                        onClick={() => selectBlock(block)}
                      >
                        <span className="pdf-layer-item-source">
                          {block.source === "ocr" ? "OCR" : "已有文字层"}
                        </span>
                        {block.confidence !== undefined && (
                          <span className="pdf-layer-item-confidence">
                            {confidenceLabel(block.confidence, 0)}
                          </span>
                        )}
                        {block.edited && (
                          <span className="pdf-layer-item-edited">
                            人工修改
                          </span>
                        )}
                        <span className="pdf-layer-item-text">
                          {block.text}
                        </span>
                      </button>
                    </li>
                  ))}
                </ol>
              )}
            </section>
          )}
          {draftConflict && (
            <div className="pdf-block-editor">
              <p
                ref={noticeRef}
                role="alert"
                className="pdf-block-switch-notice"
              >
                刷新后无法确认原文字块。草稿已保留，请先记录草稿，再取消校正并重新选块。
              </p>
              <Textarea aria-label="校正文字" value={draft} readOnly />
              <Button onClick={cancel}>取消校正</Button>
            </div>
          )}
          {selected && (
            <div className="pdf-block-editor" aria-label="文字块检查">
              {switchNotice && draftPending && (
                <p
                  ref={noticeRef}
                  className="pdf-block-switch-notice"
                  role="status"
                >
                  {canEdit
                    ? "草稿已保留。请先「提交校正」或「取消校正」，再选择其他文字块。"
                    : "草稿已保留。当前无法提交，按 Esc 取消校正后可选择其他文字块。"}
                </p>
              )}
              <p className="pdf-block-editor-label">{blockLabel(selected)}</p>
              {selected.source === "ocr" &&
              canEdit &&
              !selected.textTruncated ? (
                <>
                  <Textarea
                    ref={editor}
                    aria-label="校正文字"
                    value={draft}
                    resize="vertical"
                    disabled={busy || submitting}
                    onChange={(_, data) => {
                      setDraft(data.value);
                      if (data.value === selected.text) setSwitchNotice(false);
                    }}
                    // Esc 由组件根统一处理：先取消草稿，输入法组合中的 Esc
                    // 只关候选，不与输入法一次按键关闭两层。
                  />
                  <div className="pdf-inspection-tools">
                    <Button
                      appearance="primary"
                      disabled={
                        busy ||
                        submitting ||
                        !draft.trim() ||
                        draft === selected.text ||
                        !sessionId
                      }
                      onClick={() => void submit()}
                    >
                      提交校正
                    </Button>
                    <Button onClick={cancel}>取消校正</Button>
                  </div>
                  <p className="pdf-block-editor-note">
                    提交写入当前文档，点击保存后才落盘。取消不能撤销已经完成的写入。
                  </p>
                </>
              ) : (
                <p>
                  {selected.textTruncated
                    ? "仅检查：文字预览已截断，不能用预览提交校正。"
                    : selected.source === "ocr"
                      ? "仅检查：当前 Runtime 不支持原子文字校正。"
                      : "仅检查：已有 PDF 文字层没有可信 OCR 块身份。"}
                </p>
              )}
            </div>
          )}
        </div>
      )}
    </div>
  );
}
