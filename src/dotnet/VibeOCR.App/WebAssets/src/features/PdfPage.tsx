import {
  Button,
  Checkbox,
  Input,
  Popover,
  PopoverSurface,
  PopoverTrigger,
  ProgressBar,
  Select,
  Toolbar,
  ToolbarDivider,
} from "@fluentui/react-components";

import {
  ArrowDown,
  ArrowLeft,
  ArrowUp,
  Check,
  ChevronUp,
  FolderOpen,
  Images,
  LayoutGrid,
  RotateCcw,
  RotateCw,
  Save,
  ScanText,
  Trash2,
  X,
} from "lucide-react";

import {
  useCallback,
  useEffect,
  useLayoutEffect,
  useRef,
  useState,
  type KeyboardEvent as ReactKeyboardEvent,
} from "react";

import type { PdfActionIntent, PdfRange } from "../app/actions";
import type { AppAction, PdfPageActions } from "../app/types";

import { isEditableTarget, shouldRunDocumentCommand } from "../app/keyboard";

import { CapabilityGate } from "../components/CapabilityGate";

import { PdfInspection } from "../components/PdfInspection";
import { PdfPageRange } from "./PdfPageRange";

import { DocumentResult } from "./DocumentResult";
import { PdfPageCopy } from "./PdfPageCopy";

import { EmptyStage, Workspace } from "../components/Workspace";

import type { ResourceReference } from "./FeatureValues";

import { resource } from "./FeatureValues";

import type { FeatureProps } from "./FeatureValues";

import { feature, booleanValue } from "./FeatureValues";

import { stringValue } from "./FeatureValues";

import { numberValue } from "./FeatureValues";

import { Panel } from "./FeaturePanels";

import { StatusLine } from "./FeaturePanels";

import { statusLabel } from "./FeatureValues";

import { recognitionEngines } from "./TaskEngineValues";

import { TaskEngineSelector } from "./TaskEngineSelection";

type PdfDemandAction = Extract<PdfActionIntent, { type: "pdf.setDemand" }>;

interface PdfPageState {
  readonly recognitionRevision?: number;
  readonly correctedAfterRecognition?: boolean;
  readonly detected?: boolean;
  readonly hasTextLayer?: boolean;
  readonly addedThisSession?: boolean;
  readonly rotation?: number;
  readonly width?: number;
  readonly height?: number;
  /** Host 指定的页生命周期稳定键；缺省回退页码。 */
  readonly pageKey?: number;
  /** 仅受影响内容/几何变化时递增，不是全局 UI revision。 */
  readonly contentGeneration?: number;
  readonly detectionState?: "unknown" | "detecting" | "known" | "failed";
  readonly index: number;
  readonly statusCode: string;
  readonly thumbnail?: ResourceReference | null;
  readonly structuredResult?: ResourceReference | null;
  readonly structuredResultUnavailable?: boolean;
  readonly canExportStructure?: boolean;
  readonly canEditStructureCells?: boolean;
  readonly canEditStructureRanges?: boolean;
  readonly structureEdited?: boolean;
}

function pdfPages(value: unknown): readonly PdfPageState[] {
  if (!Array.isArray(value)) return [];
  return value.filter((entry): entry is PdfPageState => {
    if (entry === null || typeof entry !== "object" || Array.isArray(entry))
      return false;
    const page = entry as Partial<PdfPageState>;
    return (
      typeof page.index === "number" &&
      typeof page.statusCode === "string" &&
      (page.structuredResult === undefined ||
        page.structuredResult === null ||
        resource(page.structuredResult) !== undefined)
    );
  });
}

// detectionState 仅在严格 canDemandPages 且字段存在时生效：unknown/detecting/
// failed 不冒充确认无文字层；缺字段维持 legacy detected 语义。
function pageDetectionLabel(
  page: PdfPageState,
  canDemandPages: boolean,
): string {
  if (canDemandPages && page.detectionState !== undefined)
    switch (page.detectionState) {
      case "unknown":
        return "待检测";
      case "detecting":
        return "检测中";
      case "failed":
        return "检测失败";
      case "known":
        return page.hasTextLayer
          ? page.addedThisSession
            ? "本次 OCR 文字层"
            : "已有文字层 / 来源未知"
          : "无文字层";
    }
  return page.detected
    ? page.hasTextLayer
      ? page.addedThisSession
        ? "本次 OCR 文字层"
        : "已有文字层 / 来源未知"
      : "无文字层"
    : "检测中";
}

type OverviewMode = "thumbnails" | "grid";

/** 文字层状态色格的着色种类：与 pageDetectionLabel 同一判定，只取可着色
 * 的状态族；页处理失败优先于文字层状态。 */
function pageTone(
  page: PdfPageState,
  canDemandPages: boolean,
): "native" | "ocr" | "none" | "pending" | "failed" {
  if (page.statusCode === "pdf.page.failed") return "failed";
  if (canDemandPages && page.detectionState !== undefined)
    switch (page.detectionState) {
      case "failed":
        return "failed";
      case "known":
        return page.hasTextLayer
          ? page.addedThisSession
            ? "ocr"
            : "native"
          : "none";
      default:
        return "pending";
    }
  if (!page.detected) return "pending";
  return page.hasTextLayer
    ? page.addedThisSession
      ? "ocr"
      : "native"
    : "none";
}

const toneLabels: Readonly<Record<ReturnType<typeof pageTone>, string>> = {
  native: "已有文字层 / 来源未知",
  ocr: "本次 OCR 文字层",
  none: "无文字层",
  pending: "待检测",
  failed: "失败",
};

/** 按页面 points 与旋转给出显示宽高比：横向页（含旋转 90°/270°）因此
 * 占用更少的竖向空间；缺几何时回退样式表默认的竖向比例。 */
function pageAspect(
  page: PdfPageState,
): { width: number; height: number } | undefined {
  const width = page.width;
  const height = page.height;
  if (
    typeof width !== "number" ||
    typeof height !== "number" ||
    !(width > 0) ||
    !(height > 0)
  )
    return undefined;
  // 宿主传入的 PDF page.rect 已包含页面旋转。
  return { width, height };
}

function pageStatusText(page: PdfPageState): string {
  return statusLabel(page.statusCode, "待处理");
}

function pageTitle(page: PdfPageState, canDemandPages: boolean): string {
  const size = pageAspect(page)
    ? ` · ${Math.round(page.width ?? 0)} × ${Math.round(page.height ?? 0)} pt · ${page.rotation ?? 0}°`
    : "";
  return `第 ${page.index + 1} 页 · ${pageDetectionLabel(page, canDemandPages)} · ${pageStatusText(page)}${size}`;
}

function PdfParameters({
  state,
  actions,
  busy,
}: {
  readonly state: Readonly<Record<string, unknown>>;
  readonly actions: PdfPageActions;
  readonly busy: boolean;
}) {
  const settings =
    state.processingSettings !== null &&
    typeof state.processingSettings === "object"
      ? (state.processingSettings as Record<string, unknown>)
      : {};
  const parameters = [
    ["renderDpi", "渲染 DPI", 300, 72, 600, 1],
    ["maxPixels", "单页像素预算", 16000000, 100000, 16000000, 1],
    ["fontSizeRatio", "字号比例", 0.8, 0.1, 2, 0.1],
    ["fontSizeRetryCount", "溢出重试次数", 5, 0, 10, 1],
    ["fontSizeShrinkFactor", "字号缩小比例", 0.75, 0.01, 0.99, 0.01],
    ["minFontSize", "最小字号（pt）", 4, 1, 72, 0.5],
  ] as const;
  return (
    <div className="pdf-parameters">
      <form
        key={JSON.stringify(settings)}
        onSubmit={(event) => {
          event.preventDefault();
          const values = new FormData(event.currentTarget);
          actions.run({
            type: "pdf.setProcessingSettings",
            settings: {
              renderDpi: Number(values.get("renderDpi")),
              maxPixels: Number(values.get("maxPixels")),
              fontSizeRatio: Number(values.get("fontSizeRatio")),
              fontSizeRetryCount: Number(values.get("fontSizeRetryCount")),
              fontSizeShrinkFactor: Number(values.get("fontSizeShrinkFactor")),
              minFontSize: Number(values.get("minFontSize")),
              compressOnSave: values.has("compressOnSave"),
              cleanOnSave: values.has("cleanOnSave"),
            },
          });
        }}
      >
        <fieldset disabled={busy}>
          {parameters.map(([name, label, value, min, max, step]) => (
            <label key={name}>
              {label}
              <input
                name={name}
                type="number"
                min={min}
                max={max}
                step={step}
                required
                defaultValue={
                  typeof settings[name] === "number"
                    ? (settings[name] as number)
                    : value
                }
              />
            </label>
          ))}
          <label>
            <input
              name="compressOnSave"
              type="checkbox"
              defaultChecked={settings.compressOnSave !== false}
            />
            保存时压缩
          </label>
          <label>
            <input
              name="cleanOnSave"
              type="checkbox"
              defaultChecked={settings.cleanOnSave === true}
            />
            保存时深度清理内容流
          </label>
          <Button type="submit">保存 PDF 参数</Button>
        </fieldset>
      </form>
    </div>
  );
}

export function PdfPage(props: FeatureProps) {
  return (
    <PdfDocumentPage
      key={stringValue(feature(props.viewState, "pdf").documentId)}
      {...props}
    />
  );
}

function PdfDocumentPage({ viewState, actions: parentActions }: FeatureProps) {
  const [operationRange, setOperationRange] = useState<PdfRange>("selected");
  const [insertAfter, setInsertAfter] = useState(1);
  const [pageWidth, setPageWidth] = useState(612);
  const [pageHeight, setPageHeight] = useState(792);
  const draggingPage = useRef<number | null>(null);
  const [replaceLayers, setReplaceLayers] = useState(false);
  // 文档总览两种模式：紧凑缩略图 / 每页文字层状态色格；双击任一模式的页
  // 进入页详情（总览收起，检查区占满宽度并获得键盘焦点）。
  const [overviewMode, setOverviewMode] = useState<OverviewMode>("thumbnails");
  const [detailOpen, setDetailOpen] = useState(false);
  const [layerInfoOpen, setLayerInfoOpen] = useState(false);
  const state = feature(viewState, "pdf");
  const documentId =
    typeof state.documentId === "string" ? state.documentId : undefined;
  const documentRevision =
    typeof state.revision === "number" ? state.revision : undefined;
  // 当前检查组件的预览状态排空接缝：切换/关闭前 await 最后位置/草稿在宿主
  // 完成提交，再发送后续命令（关闭可能取消/失败，文档保留时草稿不丢）。
  const positionFlush = useRef<(() => Promise<void>) | null>(null);
  const registerPositionFlush = useCallback(
    (flush: (() => Promise<void>) | null) => {
      positionFlush.current = flush;
    },
    [],
  );
  const registerNativePreviewFlush = parentActions.registerPdfPreviewFlush;
  const bind = (action: PdfActionIntent): AppAction | undefined => {
    if (
      action.type === "pdf.open" ||
      action.type === "recognition.setOptions" ||
      action.type === "recognition.copyStructured"
    )
      return action;
    const target =
      action.type === "pdf.activateDocument" ? action.documentId : documentId;
    if (!target || documentRevision === undefined) return undefined;
    return {
      ...action,
      documentId: target,
      documentRevision,
    };
  };

  function send<Result>(
    action: PdfActionIntent,
    run: (command: AppAction) => Promise<Result>,
    unavailable: Result,
  ): Promise<Result> {
    const bound = bind(action);
    if (!bound) return Promise.resolve(unavailable);
    const flush =
      documentId &&
      documentRevision !== undefined &&
      (action.type === "pdf.activateDocument" ||
        action.type === "pdf.close" ||
        action.type === "pdf.exportPages" ||
        action.type === "pdf.retryPageInspect" ||
        action.type === "pdf.open")
        ? positionFlush.current
        : null;
    // 切换/关闭前等待最后位置与草稿提交。失败时保留检查组件的待发送值。
    return flush
      ? flush().then(
          () => run(bound),
          () => unavailable,
        )
      : run(bound);
  }

  const runWithReceipt = parentActions.runWithReceipt;
  const actions: PdfPageActions = {
    ...parentActions,
    run: (action) => send(action, parentActions.run, false),
    runWithReceipt: runWithReceipt
      ? (action) => send(action, runWithReceipt, "unconfirmed")
      : undefined,
  };
  const documents = Array.isArray(state.documents)
    ? state.documents.filter(
        (value): value is Record<string, unknown> & { documentId: string } =>
          !!value &&
          typeof value === "object" &&
          typeof value.documentId === "string",
      )
    : [];
  const exports = Array.isArray(state.exportItems)
    ? state.exportItems.filter(
        (value): value is Record<string, unknown> =>
          !!value && typeof value === "object",
      )
    : [];
  // 关闭入口对准当前活动文档：远端会话未释放（关闭失败可重试）的条目即使
  // 页数为 0 也保持可用，避免只能退出应用才能释放会话。
  const activeDocument = documents.find(
    (document) => stringValue(document.documentId) === documentId,
  );
  const [modifiedOnly, setModifiedOnly] = useState(true);
  const busy = booleanValue(state.isBusy);
  const detected = numberValue(state.detectedCount);
  const layers = numberValue(state.textLayerCount);
  const canDemandPages = state.canDemandPages === true;
  // 按需模式下少量选页添加文字层不因全书 detectedCount 不足禁用；宿主仍做
  // 必要检查。legacy 无 capability 保留全部检测保护。
  const canAdd =
    state.canAddTextLayer === true &&
    (canDemandPages || detected === numberValue(state.pageCount));
  const engines = recognitionEngines(state.engines);
  const pageCount = numberValue(state.pageCount);
  // 删除选中页文字层同样不要求全书检测完成：宿主删除前会对选中页按需
  // presence 检测并跳过无文字层页，检测失败页不再永久卡住按钮。
  const canDeleteLayers = canDemandPages || detected === pageCount;
  // “页面工具与导出”是页脚入口弹出的面板：常驻只占页脚一行，展开时覆盖在预览
  // 上方而不挤压页面检查高度；点面板外、Esc 或再次点击入口即收起。
  const [toolsOpen, setToolsOpen] = useState(false);
  const [sheetWidth, setSheetWidth] = useState<number>();
  const footerRef = useRef<HTMLDivElement>(null);
  const showDetail = detailOpen && pageCount > 0;
  const overviewRef = useRef<HTMLDivElement>(null);
  const selectedPage = numberValue(state.selectedPage);
  const hasCurrentPage =
    stringValue(state.sessionId) !== undefined &&
    selectedPage >= 0 &&
    selectedPage < pageCount;
  // 包装 run 每次渲染都新建：用 ref 持有最新包装（自动绑定当前
  // documentId/revision），监听器不随其重建。
  const wrappedActionsRef = useRef(actions);
  useLayoutEffect(() => {
    wrappedActionsRef.current = actions;
  });
  // Windows 文档命令快捷键：与工具栏按钮同一包装 run 入口（自动绑定当前
  // documentId/revision，并在关闭/打开前等待检查草稿排空），可用条件逐条
  // 镜像对应按钮；IME 组合、隐藏/失焦页面与未支持场景不触发任何命令。
  useEffect(() => {
    const onKeyDown = (event: KeyboardEvent) => {
      if (
        !shouldRunDocumentCommand(event) ||
        event.repeat ||
        event.altKey ||
        !(event.ctrlKey || event.metaKey)
      )
        return;
      const key = event.key.toLowerCase();
      const closeEnabled =
        pageCount > 0 || busy || activeDocument?.closeFailed === true;
      const command: PdfActionIntent | null =
        key === "o" &&
        !event.shiftKey &&
        viewState.capabilities.includes("pdf.open")
          ? { type: "pdf.open" }
          : key === "s" &&
              !event.shiftKey &&
              viewState.capabilities.includes("pdf.save") &&
              pageCount > 0 &&
              !busy
            ? { type: "pdf.save" }
            : key === "s" &&
                event.shiftKey &&
                state.canCopyExport === true &&
                pageCount > 0 &&
                !busy
              ? { type: "pdf.saveAs" }
              : key === "w" &&
                  !event.shiftKey &&
                  viewState.capabilities.includes("pdf.open") &&
                  closeEnabled
                ? { type: "pdf.close" }
                : null;
      if (!command) return;
      event.preventDefault();
      void wrappedActionsRef.current.run(command);
    };
    window.addEventListener("keydown", onKeyDown);
    return () => window.removeEventListener("keydown", onKeyDown);
  }, [
    viewState.capabilities,
    pageCount,
    busy,
    state.canCopyExport,
    activeDocument?.closeFailed,
  ]);
  useEffect(() => {
    if (
      !documentId ||
      (showDetail && hasCurrentPage && state.canInspectPage === true)
    )
      return;
    return registerNativePreviewFlush?.(documentId, () => Promise.resolve());
  }, [
    documentId,
    hasCurrentPage,
    state.canInspectPage,
    showDetail,
    registerNativePreviewFlush,
  ]);
  const pages = pdfPages(state.pages);
  const windowStart = Math.max(0, numberValue(state.windowStart));
  const selectedPages = Array.isArray(state.selectedPages)
    ? state.selectedPages.filter(
        (page): page is number => typeof page === "number" && page >= 0,
      )
    : [];
  const selected = new Set(selectedPages);
  const operationDisabled =
    busy ||
    pageCount === 0 ||
    (operationRange === "selected" && selectedPages.length === 0);
  const insertionDisabled =
    busy ||
    pageCount === 0 ||
    !Number.isInteger(insertAfter) ||
    insertAfter < 0 ||
    insertAfter > pageCount ||
    !Number.isFinite(pageWidth) ||
    !Number.isFinite(pageHeight) ||
    pageWidth <= 0 ||
    pageHeight <= 0;
  const movePage = (fromIndex: number, toIndex: number) =>
    actions.run({
      type: "pdf.movePage",
      fromIndex,
      toIndex,
      revision: numberValue(state.revision),
    });
  const activePage =
    pages.find((page) => page.index === selectedPage) ??
    (canDemandPages
      ? pdfPages([state.currentPage]).find(
          (page) => page.index === selectedPage,
        )
      : undefined);
  const activeStructured = showDetail
    ? resource(activePage?.structuredResult)
    : undefined;
  const activeWidth = activePage?.width;
  const activeHeight = activePage?.height;
  const activeLogicalSize =
    canDemandPages &&
    typeof activeWidth === "number" &&
    activeWidth > 0 &&
    typeof activeHeight === "number" &&
    activeHeight > 0
      ? { width: activeWidth, height: activeHeight }
      : undefined;
  const activePageKey =
    typeof activePage?.pageKey === "number" &&
    Number.isFinite(activePage.pageKey)
      ? activePage.pageKey
      : selectedPage;
  const activeContentGeneration =
    typeof activePage?.contentGeneration === "number" &&
    Number.isFinite(activePage.contentGeneration)
      ? activePage.contentGeneration
      : "";
  // 检查组件 key 与预览尺寸采用相同的页内容身份。
  const demandIdentity = canDemandPages
    ? `${documentId}:${stringValue(state.sessionId)}:${activePageKey}:${activeContentGeneration}`
    : "";
  // 按需页面需求上报（canDemandPages 严格 true 才启用）：合并缩略图可见性与
  // 检查页预览几何，100ms 量级 debounce + 内容去重；单个在途命令 + 一个最新
  // pending，响应未确认不自动重试同内容。沿 wrappedActionsRef 自动绑定
  // documentId/documentRevision，不等待旧整批资源。
  const pageListRef = useRef<HTMLOListElement>(null);
  const demandVisibleRef = useRef<ReadonlySet<number>>(new Set());
  const demandObserverRef = useRef<IntersectionObserver | null>(null);
  const demandThumbnailEdgeRef = useRef(0);
  const demandPreviewEdgeRef = useRef<{
    readonly identity: string;
    readonly maxEdge: number;
  } | null>(null);
  const demandPageRef = useRef(-1);
  const demandIdentityRef = useRef("");
  const demandRevisionRef = useRef(0);
  const demandPendingRef = useRef<{
    readonly signature: string;
    readonly page: number;
    readonly visiblePages: readonly number[];
    readonly thumbnailSize?: number;
    readonly previewMaxEdge?: number;
  } | null>(null);
  const demandSignatureRef = useRef<string | null>(null);
  const demandInFlightRef = useRef(false);
  const demandTimerRef = useRef<number | undefined>(undefined);
  const demandDispatchRef = useRef<() => void>(() => undefined);
  const demandAliveRef = useRef(true);
  const computeDemand = useCallback(() => {
    const page = demandPageRef.current;
    const visiblePages = Array.from(demandVisibleRef.current)
      .filter((index) => Number.isInteger(index) && index >= 0)
      .sort((a, b) => a - b)
      .slice(0, 64);
    // 初始 observer 未回调时可见集为空，不把整个 64 页传输窗当可见。
    const thumbnailSize =
      demandThumbnailEdgeRef.current > 0
        ? Math.max(
            1,
            Math.ceil(
              demandThumbnailEdgeRef.current * (window.devicePixelRatio || 1),
            ),
          )
        : undefined;
    const previewMaxEdge =
      page >= 0 &&
      demandPreviewEdgeRef.current?.identity === demandIdentityRef.current
        ? Math.max(1, Math.ceil(demandPreviewEdgeRef.current.maxEdge))
        : undefined;
    const payload = {
      page,
      visiblePages,
      thumbnailSize,
      previewMaxEdge,
    } satisfies Omit<PdfDemandAction, "type">;
    return {
      ...payload,
      signature: JSON.stringify([
        demandRevisionRef.current,
        demandIdentityRef.current,
        payload,
      ]),
    };
  }, []);
  const scheduleDemand = useCallback(() => {
    demandPendingRef.current = computeDemand();
    if (demandTimerRef.current !== undefined) return;
    demandTimerRef.current = window.setTimeout(() => {
      demandTimerRef.current = undefined;
      demandDispatchRef.current();
    }, 100);
  }, [computeDemand]);
  const dispatchDemand = useCallback(() => {
    if (demandInFlightRef.current) return;
    const current = demandPendingRef.current;
    if (!current) return;
    const { signature } = current;
    if (signature === demandSignatureRef.current) return;
    demandInFlightRef.current = true;
    demandSignatureRef.current = signature;
    void wrappedActionsRef.current
      .run({
        type: "pdf.setDemand",
        page: current.page,
        visiblePages: [...current.visiblePages],
        ...(current.thumbnailSize !== undefined
          ? ({ thumbnailSize: current.thumbnailSize } satisfies Pick<
              PdfDemandAction,
              "thumbnailSize"
            >)
          : {}),
        ...(current.previewMaxEdge !== undefined
          ? ({ previewMaxEdge: current.previewMaxEdge } satisfies Pick<
              PdfDemandAction,
              "previewMaxEdge"
            >)
          : {}),
      })
      .catch(() => false)
      .then(() => {
        demandInFlightRef.current = false;
        // 未确认不自动重试同内容；仅在内容更新后派发最新值。
        if (!demandAliveRef.current) return;
        const pending = demandPendingRef.current;
        if (pending && pending.signature !== signature) scheduleDemand();
      });
  }, [scheduleDemand]);
  useEffect(() => {
    demandDispatchRef.current = dispatchDemand;
    demandAliveRef.current = true;
    return () => {
      demandAliveRef.current = false;
      if (demandTimerRef.current !== undefined) {
        window.clearTimeout(demandTimerRef.current);
        demandTimerRef.current = undefined;
      }
    };
  }, [dispatchDemand]);
  const measureThumbnailEdge = useCallback(() => {
    const thumbnail = pageListRef.current?.querySelector(
      ".pdf-thumbnail-button",
    );
    if (!thumbnail) return false;
    const rect = thumbnail.getBoundingClientRect();
    const edge = Math.max(rect.width, rect.height);
    if (!(edge > 0) || edge === demandThumbnailEdgeRef.current) return false;
    demandThumbnailEdgeRef.current = edge;
    return true;
  }, []);
  // 传输窗内容变化（翻窗/增删页）时重建 observer；旧 observer 回调不再投递。
  const windowSignature = pages.map((page) => page.index).join(",");
  useEffect(() => {
    if (!canDemandPages) return;
    // 状态格模式不显示缩略图：可见集清空，不为整窗色格请求缩略图。
    if (windowSignature === "" || overviewMode !== "thumbnails" || showDetail) {
      demandVisibleRef.current = new Set();
      demandThumbnailEdgeRef.current = 0;
      scheduleDemand();
      return;
    }
    scheduleDemand();
    if (typeof IntersectionObserver === "undefined") return;
    const visible = new Set<number>();
    const observer = new IntersectionObserver((entries) => {
      if (demandObserverRef.current !== observer) return;
      let changed = false;
      for (const entry of entries) {
        const index = Number((entry.target as HTMLElement).dataset.pageIndex);
        if (!Number.isInteger(index) || index < 0) continue;
        if (entry.isIntersecting) {
          if (!visible.has(index)) {
            visible.add(index);
            changed = true;
          }
        } else if (visible.delete(index)) changed = true;
      }
      if (measureThumbnailEdge()) changed = true;
      if (changed) scheduleDemand();
    });
    demandObserverRef.current = observer;
    demandVisibleRef.current = visible;
    const list = pageListRef.current;
    if (list)
      list
        .querySelectorAll("li[data-page-index]")
        .forEach((item) => observer.observe(item));
    let resize: ResizeObserver | undefined;
    if (typeof ResizeObserver !== "undefined" && list) {
      resize = new ResizeObserver(() => {
        if (measureThumbnailEdge()) scheduleDemand();
      });
      resize.observe(list);
    }
    return () => {
      if (demandObserverRef.current === observer)
        demandObserverRef.current = null;
      if (demandVisibleRef.current === visible)
        demandVisibleRef.current = new Set();
      observer.disconnect();
      resize?.disconnect();
    };
  }, [
    canDemandPages,
    windowSignature,
    overviewMode,
    showDetail,
    scheduleDemand,
    measureThumbnailEdge,
  ]);
  // DPR 变化重新计算 thumbnailSize（CSS 目标边×DPR）；每次变化后重绑当前
  // resolution 查询，1→1.5 触发后再 1.5→2 也能触发。
  const [thumbnailDpr, setThumbnailDpr] = useState(
    () => window.devicePixelRatio || 1,
  );
  useEffect(() => {
    if (!canDemandPages) return;
    const query = window.matchMedia?.(`(resolution: ${thumbnailDpr}dppx)`);
    if (!query || typeof query.addEventListener !== "function") return;
    const onChange = () => {
      setThumbnailDpr(window.devicePixelRatio || 1);
      scheduleDemand();
    };
    query.addEventListener("change", onChange);
    return () => query.removeEventListener("change", onChange);
  }, [canDemandPages, scheduleDemand, thumbnailDpr]);
  const inspectionMounted =
    showDetail && hasCurrentPage && state.canInspectPage === true;
  const revisionValue = numberValue(state.revision);
  useLayoutEffect(() => {
    demandPageRef.current = hasCurrentPage ? selectedPage : -1;
    demandIdentityRef.current = demandIdentity;
    demandRevisionRef.current = revisionValue;
    if (
      !inspectionMounted ||
      demandPreviewEdgeRef.current?.identity !== demandIdentity
    )
      demandPreviewEdgeRef.current = null;
    if (!canDemandPages) demandPendingRef.current = null;
    if (canDemandPages) scheduleDemand();
  }, [
    canDemandPages,
    hasCurrentPage,
    inspectionMounted,
    selectedPage,
    demandIdentity,
    revisionValue,
    scheduleDemand,
  ]);
  const handlePreviewDemand = useCallback(
    (identity: string, maxEdge: number) => {
      if (identity !== demandIdentityRef.current || maxEdge <= 0) return;
      demandPreviewEdgeRef.current = { identity, maxEdge };
      scheduleDemand();
    },
    [scheduleDemand],
  );
  // 新能力 key：document/session/pageKey（缺省页码）/contentGeneration，禁止
  // preview/inspect URL 入 key，渐进资源不重挂检查组件；legacy 保留原 key。
  const inspectionKey = canDemandPages
    ? `demand:${demandIdentity}`
    : `${documentId}:${stringValue(state.sessionId)}:${numberValue(state.revision)}:${selectedPage}:${resource(state.pagePreview)?.url ?? ""}:${resource(state.pageInspect)?.url ?? ""}`;
  // 文档关闭（页数为 0）时页详情自然失效，总览不会被永久收起。

  // 进入页详情时让检查视口获得焦点：方向键/翻页键立即可用；每进入一次
  // 递增信号，重复进入同一页也会重新聚焦。
  const [detailFocusSignal, setDetailFocusSignal] = useState(0);
  const returnFocusPage = useRef<number | null>(null);
  const flipPage = (target: number) => {
    if (target >= 0 && target < pageCount)
      void actions.run({ type: "pdf.setCurrentPage", page: target });
  };
  const enterDetail = (index: number) => {
    returnFocusPage.current = index;
    flipPage(index);
    setDetailFocusSignal((value) => value + 1);
    setDetailOpen(true);
  };
  const returnToOverview = useCallback(async () => {
    try {
      await positionFlush.current?.();
      if (
        selectedPage >= 0 &&
        (selectedPage < windowStart || selectedPage >= windowStart + 64)
      ) {
        await wrappedActionsRef.current.run({
          type: "pdf.setWindow",
          start: Math.floor(selectedPage / 64) * 64,
        });
      }
    } catch {
      // 宿主没有确认草稿，保留详情供用户重试。
      return;
    }
    setDetailOpen(false);
    requestAnimationFrame(() => {
      const index = selectedPage >= 0 ? selectedPage : returnFocusPage.current;
      overviewRef.current
        ?.querySelector<HTMLButtonElement>(
          `[data-page-index="${index}"] > button`,
        )
        ?.focus();
    });
  }, [selectedPage, windowStart]);
  const toggleSelect = (index: number, checked: boolean) =>
    actions.run({ type: "pdf.selectPage", page: index, selected: checked });
  // 总览键盘：方向键按网格列数移动焦点，Enter 进入详情。
  // 状态格支持空格或 Ctrl+单击勾选。
  const moveOverviewFocus = (container: HTMLElement, key: string) => {
    const columns =
      getComputedStyle(container).gridTemplateColumns.split(" ").filter(Boolean)
        .length || 1;
    const items = Array.from(
      container.querySelectorAll<HTMLElement>("li[data-page-index] > button"),
    );
    const current = items.indexOf(document.activeElement as HTMLElement);
    const step =
      key === "ArrowRight"
        ? 1
        : key === "ArrowLeft"
          ? -1
          : key === "ArrowDown"
            ? columns
            : key === "ArrowUp"
              ? -columns
              : 0;
    if (!step || current < 0) return;
    items[current + step]?.focus();
  };
  const onOverviewKeyDown = (event: ReactKeyboardEvent<HTMLOListElement>) => {
    if (
      !["ArrowLeft", "ArrowRight", "ArrowUp", "ArrowDown"].includes(event.key)
    )
      return;
    if (event.target !== event.currentTarget) {
      event.preventDefault();
      moveOverviewFocus(event.currentTarget, event.key);
    }
  };
  const onPageKeyDown = (
    event: ReactKeyboardEvent<HTMLButtonElement>,
    index: number,
  ) => {
    if (event.key === "Enter") {
      event.preventDefault();
      enterDetail(index);
    }
  };
  const onCellKeyDown = (
    event: ReactKeyboardEvent<HTMLButtonElement>,
    page: PdfPageState,
  ) => {
    if (event.key === " ") {
      event.preventDefault();
      toggleSelect(page.index, !selected.has(page.index));
    } else onPageKeyDown(event, page.index);
  };
  // 页详情键盘：焦点不在文本控件/检查视口时 PageUp/PageDown 翻页，Esc
  // 返回总览；检查视口自己消费的翻页键已 preventDefault，不重复处理。
  useEffect(() => {
    if (!showDetail) return;
    const onKeyDown = (event: KeyboardEvent) => {
      if (!shouldRunDocumentCommand(event)) return;
      if (event.key === "PageUp" || event.key === "PageDown") {
        if (isEditableTarget(event.target)) return;
        event.preventDefault();
        const target = selectedPage + (event.key === "PageDown" ? 1 : -1);
        if (target >= 0 && target < pageCount)
          void wrappedActionsRef.current.run({
            type: "pdf.setCurrentPage",
            page: target,
          });
      } else if (
        event.key === "Escape" &&
        !event.repeat &&
        (!isEditableTarget(event.target) ||
          (event.target instanceof HTMLElement &&
            event.target.hasAttribute("data-pdf-escape-through")))
      ) {
        event.preventDefault();
        void returnToOverview();
      }
    };
    window.addEventListener("keydown", onKeyDown);
    return () => window.removeEventListener("keydown", onKeyDown);
  }, [showDetail, pageCount, selectedPage, returnToOverview]);
  // 进度只呈现宿主真实值：仅当宿主给出分母（progressTotal>0）时才显示
  // 比值与定长进度条；total=0 表示宿主未计数，不能伪装成 0/0，save 等
  // 阶段若宿主上报了真实计数也照常呈现，不再强制为不确定进度。
  const progressCurrent = numberValue(state.progressCurrent);
  const progressTotal = numberValue(state.progressTotal);
  const hasProgress = progressTotal > 0;
  const progressRatio = hasProgress
    ? Math.min(1, Math.max(0, progressCurrent / progressTotal))
    : undefined;
  const progressLabel =
    (
      {
        open: "打开 PDF",
        close: "关闭 PDF",
        load: "检测文字层",
        render: "渲染",
        ocr: "识别",
        rotate: "旋转",
        write: "写入文字层",
        delete: "删除文字层",
        save: "保存",
        idle: "等待后台收尾",
      } as Record<string, string>
    )[stringValue(state.phase) ?? "idle"] ?? "处理中";
  const progressText = hasProgress
    ? `${progressLabel} · ${progressCurrent}/${progressTotal}（${Math.round(
        (progressRatio ?? 0) * 100,
      )}%）`
    : progressLabel;
  // 宿主 Summary（如朝向纠正的逐项统计）与进度同区呈现。
  const progressSummary = stringValue(state.summary);
  return (
    <Workspace
      className="pdf-page"
      title="PDF 工作台"
      actions={
        <>
          <CapabilityGate
            appearance="primary"
            capability="pdf.open"
            capabilities={viewState.capabilities}
            action={{ type: "pdf.open" }}
            actions={actions}
            icon={<FolderOpen aria-hidden="true" size={16} />}
          >
            {documents.length > 0 ? "添加 PDF" : "打开 PDF"}
          </CapabilityGate>
          {pageCount > 0 && (
            <CapabilityGate
              capability="pdf.save"
              capabilities={viewState.capabilities}
              action={{ type: "pdf.save" }}
              actions={actions}
              disabled={pageCount === 0 || busy}
              icon={<Save aria-hidden="true" size={16} />}
            >
              保存
            </CapabilityGate>
          )}
          {(pageCount > 0 || busy || activeDocument?.closeFailed === true) && (
            <CapabilityGate
              capability="pdf.open"
              capabilities={viewState.capabilities}
              action={{ type: "pdf.close" }}
              actions={actions}
              disabled={
                pageCount === 0 && !busy && activeDocument?.closeFailed !== true
              }
              icon={<X aria-hidden="true" size={16} />}
            >
              关闭文档
            </CapabilityGate>
          )}
        </>
      }
    >
      {documents.length > 0 && (
        <div className="pdf-documents" aria-label="PDF 文档列表">
          {documents.map((document) => (
            <Button
              key={stringValue(document.documentId)}
              appearance={
                document.documentId === documentId ? "primary" : "secondary"
              }
              aria-pressed={document.documentId === documentId}
              onClick={() =>
                void actions.run({
                  type: "pdf.activateDocument",
                  documentId: document.documentId,
                })
              }
            >
              {stringValue(document.name) ?? "PDF"}
              {document.isModified === true ? " · 未保存" : ""}
              {document.isBusy === true ? " · 处理中" : ""}
              {document.closeFailed === true ? " · 关闭失败，可重试" : ""}
            </Button>
          ))}
        </div>
      )}
      {pageCount > 0 && (
        <TaskEngineSelector
          engines={engines}
          taskEngine={stringValue(state.taskEngine)}
          enabled={
            viewState.capabilities.includes("recognition.engine") &&
            !booleanValue(state.isBusy)
          }
          actions={actions}
          scope="pdf"
        />
      )}
      <div
        className={`pdf-workspace${pageCount === 0 ? " is-empty" : ""}${
          showDetail ? " is-detail" : ""
        }`}
      >
        <div className="pdf-main">
          {pageCount === 0 ? (
            <EmptyStage
              title="尚未打开文档"
              detail="打开 PDF 后在此检查页面、提取结果并添加文字层。"
            />
          ) : (
            <>
              {/* 常用命令单行：范围下拉与旋转/删除/提取/文字层同排，页面检查紧随。 */}
              <Toolbar aria-label="PDF 页面命令" className="pdf-command-bar">
                <div className="pdf-command-scope">
                  <label htmlFor="pdf-operation-range">方向操作范围</label>
                  <Select
                    id="pdf-operation-range"
                    value={operationRange}
                    disabled={busy}
                    onChange={(_, { value }) => {
                      if (value === "selected" || value === "all")
                        setOperationRange(value);
                    }}
                  >
                    <option value="selected">选中页</option>
                    <option value="all">全文件</option>
                  </Select>
                </div>
                <ToolbarDivider />
                <CapabilityGate
                  capability="pdf.rotate"
                  capabilities={viewState.capabilities}
                  action={{
                    type: "pdf.rotate",
                    degrees: 90,
                    range: operationRange,
                  }}
                  actions={actions}
                  icon={<RotateCw aria-hidden="true" size={16} />}
                  disabled={operationDisabled}
                >
                  顺时针 90°
                </CapabilityGate>
                <CapabilityGate
                  capability="pdf.rotate"
                  capabilities={viewState.capabilities}
                  action={{
                    type: "pdf.rotate",
                    degrees: -90,
                    range: operationRange,
                  }}
                  actions={actions}
                  disabled={operationDisabled}
                  icon={<RotateCcw size={16} aria-hidden="true" />}
                >
                  逆时针 90°
                </CapabilityGate>
                <CapabilityGate
                  capability="pdf.edit"
                  capabilities={viewState.capabilities}
                  action={{ type: "pdf.deletePages" }}
                  actions={actions}
                  disabled={selectedPages.length === 0 || busy}
                  icon={<Trash2 aria-hidden="true" size={16} />}
                >
                  删除选中页
                </CapabilityGate>
                <CapabilityGate
                  capability="pdf.edit"
                  capabilities={viewState.capabilities}
                  action={{ type: "pdf.ocrPages" }}
                  actions={actions}
                  disabled={selectedPages.length === 0 || busy}
                  icon={<ScanText aria-hidden="true" size={16} />}
                >
                  识别选中页内容
                </CapabilityGate>
                <ToolbarDivider />
                <CapabilityGate
                  capability="pdf.edit"
                  capabilities={viewState.capabilities}
                  action={{
                    type: "pdf.addTextLayers",
                    range: "selected",
                    overwrite: replaceLayers,
                  }}
                  actions={actions}
                  disabled={busy || !canAdd || selectedPages.length === 0}
                >
                  添加选中页文字层
                </CapabilityGate>
                {state.canCopyExport === true && (
                  <Button
                    data-document-id={documentId}
                    data-revision={numberValue(state.revision)}
                    disabled={busy || pageCount === 0}
                    onClick={() => void actions.run({ type: "pdf.saveAs" })}
                  >
                    另存为并切换保存目标
                  </Button>
                )}
              </Toolbar>
              {/* 主预览优先：页面检查紧跟常用命令；导出进行中/有问题时状态与
               * 停止、重试入口直接可见，不藏在高级区。 */}
              {stringValue(state.pageCopyNotice) && (
                <div
                  className="pdf-export-status pdf-copy-status"
                  role="status"
                >
                  {stringValue(state.pageCopyNotice)}
                </div>
              )}
              {(state.exporting === true || exports.length > 0) && (
                <div className="pdf-export-status" aria-live="polite">
                  {state.exporting === true ? (
                    <>
                      <span>正在批量导出副本…</span>
                      <Button
                        onClick={() =>
                          void actions.run({ type: "pdf.cancelExport" })
                        }
                      >
                        停止后续导出
                      </Button>
                    </>
                  ) : (
                    <>
                      <span>
                        批量导出：
                        {
                          exports.filter((i) => i.status === "saved").length
                        }{" "}
                        项成功，
                        {exports.filter((i) => i.status !== "saved").length}
                        项未完成或未确认
                      </span>
                      <Button
                        disabled={
                          // 与宿主 CreateExportPlan(retry) 一致：仅真正失败/取消/未开始项
                          // 可重试；saved 与 unconfirmed（结果未确认，不自动重试）不重发。
                          state.exportingPages === true ||
                          !exports.some(
                            (item) =>
                              item.status === "failed" ||
                              item.status === "cancelled" ||
                              item.status === "not_started",
                          )
                        }
                        onClick={() =>
                          void actions.run({
                            type: "pdf.exportDocuments",
                            modifiedOnly,
                            retry: true,
                          })
                        }
                      >
                        重试未完成项
                      </Button>
                    </>
                  )}
                </div>
              )}
              {showDetail && (
                <Panel
                  title={`第 ${selectedPage + 1} 页 · 页面详情`}
                  className="pdf-inspection-panel"
                  actions={
                    <Button
                      size="small"
                      icon={<ArrowLeft size={14} aria-hidden="true" />}
                      onClick={() => void returnToOverview()}
                    >
                      返回总览
                    </Button>
                  }
                >
                  {hasCurrentPage && state.canInspectPage === true ? (
                    <PdfInspection
                      key={inspectionKey}
                      position={
                        state.previewPosition &&
                        typeof state.previewPosition === "object"
                          ? (state.previewPosition as Record<string, unknown>)
                          : undefined
                      }
                      page={selectedPage}
                      count={pageCount}
                      revision={numberValue(state.revision)}
                      sessionId={stringValue(state.sessionId) ?? ""}
                      preview={resource(state.pagePreview)}
                      inspect={resource(state.pageInspect)}
                      status={stringValue(state.pageInspectStatusCode) ?? ""}
                      busy={busy}
                      canEdit={state.canCorrectText === true}
                      actions={actions}
                      registerPositionFlush={registerPositionFlush}
                      documentId={documentId}
                      registerNativePositionFlush={registerNativePreviewFlush}
                      canDemandPages={canDemandPages || undefined}
                      logicalSize={activeLogicalSize}
                      demandIdentity={demandIdentity || undefined}
                      reportPreviewDemand={
                        canDemandPages ? handlePreviewDemand : undefined
                      }
                      focusSignal={detailFocusSignal}
                      layerInfoOpen={layerInfoOpen}
                      onLayerInfoToggle={() =>
                        setLayerInfoOpen((value) => !value)
                      }
                    />
                  ) : hasCurrentPage && activePage?.thumbnail ? (
                    <img
                      className="pdf-resource-preview"
                      src={activePage.thumbnail.url}
                      alt={`第 ${selectedPage + 1} 页预览`}
                    />
                  ) : (
                    <p>选择页面后查看预览。</p>
                  )}
                  {!inspectionMounted && (
                    <form
                      className="pdf-fallback-navigation"
                      onSubmit={(event) => {
                        event.preventDefault();
                        const target =
                          Number(
                            new FormData(event.currentTarget).get("page"),
                          ) - 1;
                        if (Number.isInteger(target)) flipPage(target);
                      }}
                    >
                      <Button
                        type="button"
                        disabled={selectedPage <= 0}
                        onClick={() => flipPage(selectedPage - 1)}
                      >
                        上一页
                      </Button>
                      <input
                        key={selectedPage}
                        name="page"
                        aria-label="跳转到第几页"
                        type="number"
                        min={1}
                        max={pageCount}
                        defaultValue={selectedPage + 1}
                        required
                      />
                      <Button type="submit">跳转</Button>
                      <Button
                        type="button"
                        disabled={selectedPage >= pageCount - 1}
                        onClick={() => flipPage(selectedPage + 1)}
                      >
                        下一页
                      </Button>
                      {activePage && (
                        <span>
                          {pageDetectionLabel(activePage, canDemandPages)}
                        </span>
                      )}
                    </form>
                  )}
                  {!activeStructured &&
                    activePage?.structuredResultUnavailable === true && (
                      <p className="form-note" role="status">
                        {activePage?.structureEdited
                          ? "已校对的页面结构"
                          : activePage?.canExportStructure
                            ? "页面结构"
                            : "原始识别结果"}
                        不可用，运行时记录可能已过期。
                      </p>
                    )}
                  {activeStructured && (
                    <>
                      <p>
                        {activePage?.structureEdited
                          ? "已校对的页面结构"
                          : activePage?.canExportStructure
                            ? "页面结构"
                            : "原始识别结果"}
                        {typeof activePage?.recognitionRevision === "number"
                          ? `（修订 ${activePage.recognitionRevision}）`
                          : ""}
                        {activePage?.canExportStructure !== true &&
                          (activePage?.correctedAfterRecognition === true
                            ? " · 校正前，复制内容保留原始识别文本"
                            : " · 复制内容保留原始识别文本")}
                      </p>
                      <DocumentResult
                        scope="pdf"
                        resource={activeStructured}
                        run={actions.run}
                        canEditCells={
                          !busy && activePage?.canEditStructureCells === true
                        }
                        canEditRanges={
                          !busy && activePage?.canEditStructureRanges === true
                        }
                      />
                      {activePage?.canExportStructure === true && (
                        <details>
                          <summary>导出页面结构</summary>
                          <div className="button-row">
                            {(
                              [
                                ["markdown", "Markdown"],
                                ["html", "HTML"],
                                ["docx", "Word"],
                                ["xlsx", "Excel"],
                                ["text", "纯文本"],
                              ] as const
                            ).map(([format, label]) => (
                              <Button
                                key={format}
                                disabled={busy}
                                onClick={() =>
                                  void actions.run({
                                    type: "pdf.exportStructure",
                                    resourceUri: activeStructured.url,
                                    format,
                                  })
                                }
                              >
                                导出 {label}
                              </Button>
                            ))}
                          </div>
                        </details>
                      )}
                    </>
                  )}
                </Panel>
              )}
            </>
          )}
          {pageCount > 0 && (
            <div
              className="pdf-overview-shell"
              ref={overviewRef}
              hidden={showDetail}
            >
              <Panel
                title="文档总览"
                className="pdf-overview"
                actions={
                  pages.length > 0 ? (
                    <div
                      className="pdf-overview-modes"
                      role="group"
                      aria-label="总览模式"
                    >
                      <Button
                        size="small"
                        appearance="subtle"
                        aria-pressed={overviewMode === "thumbnails"}
                        onClick={() => setOverviewMode("thumbnails")}
                        icon={<Images aria-hidden="true" size={14} />}
                      >
                        缩略图
                      </Button>
                      <Button
                        size="small"
                        appearance="subtle"
                        aria-pressed={overviewMode === "grid"}
                        onClick={() => setOverviewMode("grid")}
                        icon={<LayoutGrid aria-hidden="true" size={14} />}
                      >
                        状态格
                      </Button>
                    </div>
                  ) : undefined
                }
              >
                {pages.length === 0 ? (
                  <EmptyStage
                    title="尚未打开文档"
                    detail="打开 PDF 后显示页面状态与多选项。"
                  />
                ) : (
                  <>
                    <div className="pdf-selection-actions">
                      <Button
                        size="small"
                        disabled={busy}
                        onClick={() =>
                          actions.run({
                            type: "pdf.selectAll",
                            selected: true,
                          })
                        }
                      >
                        全选页面
                      </Button>
                      <Button
                        size="small"
                        disabled={busy || selectedPages.length === 0}
                        onClick={() =>
                          actions.run({
                            type: "pdf.selectAll",
                            selected: false,
                          })
                        }
                      >
                        取消选择
                      </Button>
                      {!showDetail && (
                        <PdfPageRange
                          key={`${documentRevision}:${pageCount}:${viewState.recoveryGeneration ?? 0}`}
                          pageCount={pageCount}
                          selectedCount={selectedPages.length}
                          disabled={
                            busy ||
                            !viewState.connected ||
                            !documentId ||
                            documentRevision === undefined
                          }
                          run={actions.run}
                        />
                      )}
                      {!showDetail &&
                        state.canExportPages === true &&
                        state.canCopyExport === true &&
                        viewState.capabilities.includes("pdf.save") && (
                          <PdfPageCopy
                            key={`${documentRevision}:${pageCount}:${viewState.recoveryGeneration ?? 0}:${selectedPages.join(",")}`}
                            name={
                              stringValue(activeDocument?.name) ?? "当前 PDF"
                            }
                            pages={selectedPages}
                            disabled={
                              busy ||
                              state.exporting === true ||
                              state.exportingPages === true ||
                              !viewState.connected ||
                              !documentId ||
                              documentRevision === undefined ||
                              !Number.isInteger(pageCount) ||
                              !Array.isArray(state.selectedPages) ||
                              state.selectedPages.length !==
                                selectedPages.length ||
                              selectedPages.some(
                                (page, i) =>
                                  !Number.isInteger(page) ||
                                  page >= pageCount ||
                                  (i > 0 && page <= selectedPages[i - 1]!),
                              )
                            }
                            actions={actions}
                          />
                        )}
                      <span>
                        已选 {selectedPages.length} / {pageCount} 页
                      </span>
                    </div>
                    {overviewMode === "thumbnails" ? (
                      <ol
                        ref={pageListRef}
                        className="pdf-page-list"
                        aria-label="PDF 页面缩略图"
                        onKeyDown={onOverviewKeyDown}
                      >
                        {pages.map((page) => {
                          const thumbnail = resource(page.thumbnail);
                          const aspect = pageAspect(page);
                          return (
                            <li
                              className={[
                                "pdf-page-card",
                                selected.has(page.index) ? "is-selected" : "",
                                page.index === selectedPage ? "is-current" : "",
                                page.statusCode === "pdf.page.processing"
                                  ? "is-processing"
                                  : "",
                                page.statusCode === "pdf.page.failed"
                                  ? "is-failed"
                                  : "",
                              ]
                                .filter(Boolean)
                                .join(" ")}
                              key={page.index}
                              data-page-index={page.index}
                              draggable={!busy}
                              onDragStart={() => {
                                draggingPage.current = page.index;
                              }}
                              onDragEnd={() => {
                                draggingPage.current = null;
                              }}
                              onDragOver={(event) => {
                                if (!busy) event.preventDefault();
                              }}
                              onDrop={(event) => {
                                event.preventDefault();
                                if (
                                  !busy &&
                                  draggingPage.current !== null &&
                                  draggingPage.current !== page.index
                                )
                                  void movePage(
                                    draggingPage.current,
                                    page.index,
                                  );
                                draggingPage.current = null;
                              }}
                            >
                              <Checkbox
                                aria-label={`选择第 ${page.index + 1} 页`}
                                checked={selected.has(page.index)}
                                onChange={(_, data) => {
                                  toggleSelect(
                                    page.index,
                                    data.checked === true,
                                  );
                                }}
                              />
                              {/* 检查页按钮始终存在：缩略图缺失时用占位内容作
                               * 按钮，不等缩略图即可选页；宽高比取自页面几何，
                               * 横向页因此只占更少的竖向空间。 */}
                              <button
                                type="button"
                                className="pdf-thumbnail-button"
                                aria-label={`检查第 ${page.index + 1} 页`}
                                title={pageTitle(page, canDemandPages)}
                                style={
                                  aspect
                                    ? {
                                        aspectRatio: `${aspect.width} / ${aspect.height}`,
                                      }
                                    : undefined
                                }
                                onClick={() => flipPage(page.index)}
                                onDoubleClick={() => enterDetail(page.index)}
                                onKeyDown={(event) =>
                                  onPageKeyDown(event, page.index)
                                }
                              >
                                {thumbnail ? (
                                  <img
                                    alt={`第 ${page.index + 1} 页缩略图`}
                                    src={thumbnail.url}
                                    draggable={false}
                                  />
                                ) : (
                                  <span
                                    className="pdf-thumbnail-placeholder"
                                    aria-hidden="true"
                                  >
                                    PDF
                                  </span>
                                )}
                              </button>
                              <span
                                className="pdf-page-caption"
                                aria-hidden="true"
                              >
                                {page.index + 1}
                              </span>
                              <span
                                className={`pdf-page-tone tone-${pageTone(page, canDemandPages)}`}
                              >
                                <i aria-hidden="true" />
                                <span className="pdf-page-tone-text">
                                  {pageDetectionLabel(page, canDemandPages)}
                                </span>
                                {page.statusCode === "pdf.page.failed" && (
                                  <b className="pdf-page-flag">失败</b>
                                )}
                              </span>
                              <div className="pdf-page-move">
                                <Button
                                  size="small"
                                  aria-label={`第 ${page.index + 1} 页向前移动`}
                                  disabled={busy || page.index === 0}
                                  onClick={() =>
                                    movePage(page.index, page.index - 1)
                                  }
                                  icon={<ArrowUp size={14} />}
                                />
                                <Button
                                  size="small"
                                  aria-label={`第 ${page.index + 1} 页向后移动`}
                                  disabled={
                                    busy || page.index === pageCount - 1
                                  }
                                  onClick={() =>
                                    movePage(page.index, page.index + 1)
                                  }
                                  icon={<ArrowDown size={14} />}
                                />
                              </div>
                            </li>
                          );
                        })}
                      </ol>
                    ) : (
                      <ol
                        className="pdf-status-grid"
                        aria-label="PDF 页面文字层状态"
                        onKeyDown={onOverviewKeyDown}
                      >
                        {pages.map((page) => {
                          const tone = pageTone(page, canDemandPages);
                          const isSelected = selected.has(page.index);
                          const label = `第 ${page.index + 1} 页，${
                            isSelected ? "已勾选，" : ""
                          }${pageDetectionLabel(page, canDemandPages)}，${pageStatusText(
                            page,
                          )}`;
                          return (
                            <li key={page.index} data-page-index={page.index}>
                              <button
                                type="button"
                                className={`pdf-status-cell tone-${tone}${
                                  isSelected ? " is-selected" : ""
                                }${page.index === selectedPage ? " is-current" : ""}${
                                  page.statusCode === "pdf.page.processing"
                                    ? " is-processing"
                                    : ""
                                }`}
                                aria-label={label}
                                aria-current={
                                  page.index === selectedPage
                                    ? "true"
                                    : undefined
                                }
                                title={label}
                                onClick={(event) => {
                                  if (event.ctrlKey || event.metaKey) {
                                    toggleSelect(page.index, !isSelected);
                                    return;
                                  }
                                  flipPage(page.index);
                                }}
                                onDoubleClick={() => enterDetail(page.index)}
                                onKeyDown={(event) =>
                                  onCellKeyDown(event, page)
                                }
                                onKeyUp={(event) => {
                                  if (event.key === " ") event.preventDefault();
                                }}
                              >
                                {page.index + 1}
                                {isSelected && (
                                  <Check
                                    className="pdf-status-check"
                                    aria-hidden="true"
                                    size={12}
                                  />
                                )}
                              </button>
                            </li>
                          );
                        })}
                      </ol>
                    )}
                    {overviewMode === "grid" && (
                      <div className="pdf-tone-legend" aria-label="状态格图例">
                        {(
                          [
                            "native",
                            "ocr",
                            "none",
                            "pending",
                            "failed",
                          ] as const
                        ).map((tone) => (
                          <span key={tone} className={`pdf-tone tone-${tone}`}>
                            <i aria-hidden="true" />
                            {toneLabels[tone]}
                          </span>
                        ))}
                      </div>
                    )}
                    <p className="pdf-overview-hint">
                      {overviewMode === "grid"
                        ? "双击或按 Enter 查看页面，空格勾选。"
                        : "双击或按 Enter 查看页面。"}
                    </p>
                    {pageCount > pages.length && (
                      <div
                        className="collection-pagination"
                        aria-label="PDF 页面分页"
                      >
                        <Button
                          disabled={windowStart === 0}
                          onClick={() =>
                            actions.run({
                              type: "pdf.setWindow",
                              start: Math.max(0, windowStart - 64),
                            })
                          }
                        >
                          上一组
                        </Button>
                        <span>
                          {windowStart + 1}–
                          {Math.min(pageCount, windowStart + pages.length)} /{" "}
                          {pageCount}
                        </span>
                        <Button
                          disabled={windowStart + pages.length >= pageCount}
                          onClick={() =>
                            actions.run({
                              type: "pdf.setWindow",
                              start: windowStart + 64,
                            })
                          }
                        >
                          下一组
                        </Button>
                      </div>
                    )}
                  </>
                )}
              </Panel>
            </div>
          )}
          {busy && (
            <div className="pdf-busy" aria-live="polite">
              <p>
                <span>{progressText}</span>
              </p>
              <ProgressBar value={progressRatio} aria-label={progressText} />
              {progressSummary !== "" && (
                <p className="pdf-progress-summary">{progressSummary}</p>
              )}
              <Button onClick={() => actions.run({ type: "pdf.cancel" })}>
                取消 PDF 操作
              </Button>
              <p>取消不会撤销已完成写入；后台实际收尾后才可继续操作。</p>
            </div>
          )}
          {/* 低频页操作/插入/导出/参数收在页脚入口弹出的面板里：常驻只占
           * 页脚一行，展开时覆盖在预览上方，不挤压页面检查高度。 */}
          <div className="pdf-footer" ref={footerRef}>
            {pageCount > 0 && (
              <Popover
                open={toolsOpen}
                onOpenChange={(_, data) => {
                  if (data.open) {
                    // 面板宽度跟随页脚（右栏宽度）；无布局信息时交给内容自适应。
                    const width =
                      footerRef.current?.getBoundingClientRect().width;
                    setSheetWidth(width ? width : undefined);
                  }
                  setToolsOpen(data.open);
                }}
                positioning={{
                  position: "above",
                  align: "start",
                  offset: 6,
                  autoSize: "height",
                }}
                size="small"
              >
                <PopoverTrigger disableButtonEnhancement>
                  <Button
                    appearance="subtle"
                    size="small"
                    className="pdf-tools-toggle"
                    icon={<ChevronUp aria-hidden="true" size={14} />}
                    iconPosition="after"
                  >
                    页面工具与导出
                  </Button>
                </PopoverTrigger>
                <PopoverSurface
                  role="dialog"
                  aria-label="页面工具与导出"
                  className="pdf-tools-sheet"
                  style={{ width: sheetWidth }}
                >
                  <div className="pdf-tools-sheet-header">
                    <Button
                      appearance="subtle"
                      size="small"
                      onClick={() => actions.navigate("settings")}
                    >
                      打开组件设置
                    </Button>
                  </div>
                  <div className="pdf-tool-groups">
                    <section
                      className="pdf-tool-group"
                      aria-label="方向与文字层"
                    >
                      <h3>方向 / 文字层</h3>
                      <div className="pdf-tool-body">
                        <div
                          className="pdf-tool-controls"
                          role="group"
                          aria-label="方向"
                        >
                          <CapabilityGate
                            capability="pdf.rotate"
                            capabilities={viewState.capabilities}
                            action={{
                              type: "pdf.orient",
                              landscape: true,
                              range: operationRange,
                            }}
                            actions={actions}
                            disabled={operationDisabled}
                          >
                            横放
                          </CapabilityGate>
                          <CapabilityGate
                            capability="pdf.rotate"
                            capabilities={viewState.capabilities}
                            action={{
                              type: "pdf.orient",
                              landscape: false,
                              range: operationRange,
                            }}
                            actions={actions}
                            disabled={operationDisabled}
                          >
                            纵放
                          </CapabilityGate>
                          <CapabilityGate
                            capability="pdf.rotate"
                            capabilities={viewState.capabilities}
                            action={{
                              type: "pdf.correctOrientation",
                              range: operationRange,
                            }}
                            actions={actions}
                            disabled={operationDisabled}
                          >
                            自动文字朝向
                          </CapabilityGate>
                        </div>
                        <div
                          className="pdf-tool-controls"
                          role="group"
                          aria-label="整本文字层"
                        >
                          <CapabilityGate
                            capability="pdf.edit"
                            capabilities={viewState.capabilities}
                            action={{
                              type: "pdf.addTextLayers",
                              range: "unlayered",
                              overwrite: false,
                            }}
                            actions={actions}
                            disabled={
                              busy ||
                              !canAdd ||
                              layers === pageCount ||
                              pageCount === 0
                            }
                          >
                            为全部无层页添加
                          </CapabilityGate>
                          <CapabilityGate
                            capability="pdf.edit"
                            capabilities={viewState.capabilities}
                            action={{
                              type: "pdf.addTextLayers",
                              range: "all",
                              overwrite: replaceLayers,
                            }}
                            actions={actions}
                            disabled={busy || !canAdd || pageCount === 0}
                          >
                            添加整本文字层
                          </CapabilityGate>
                          <Button
                            disabled={
                              busy ||
                              selectedPages.length === 0 ||
                              !canDeleteLayers
                            }
                            onClick={() =>
                              void actions.run({
                                type: "pdf.deleteTextLayers",
                                pages: [...selectedPages],
                                revision: numberValue(state.revision),
                                confirmed: true,
                              })
                            }
                          >
                            删除选中文字层
                          </Button>
                          <Checkbox
                            checked={replaceLayers}
                            disabled={busy}
                            label="显式覆盖已有文字层（默认跳过）"
                            onChange={(_, data) =>
                              setReplaceLayers(data.checked === true)
                            }
                          />
                        </div>
                        <p className="form-note">
                          删除文字层会移除选中页的全部文字（含原有可见文字），不是安全脱敏工具；保存后生效。
                        </p>
                        <p className="form-note">
                          自动文字朝向需要已就绪的 Paddle 通用文字
                          OCR；缺少能力或模型时请在组件设置中检查。
                        </p>
                        {!canAdd && pageCount > 0 && (
                          <p className="form-note">
                            {canDemandPages
                              ? "添加文字层需要使用具有可逆页坐标的文字 OCR 模式并关闭文档去扭曲；提取/解析仍可使用。"
                              : "添加文字层需要全部页检测完成，并使用具有可逆页坐标的文字 OCR 模式，关闭文档去扭曲。提取/解析仍可使用。"}
                          </p>
                        )}
                      </div>
                    </section>
                    <section className="pdf-tool-group" aria-label="插入页面">
                      <h3>插入页面</h3>
                      <div className="pdf-tool-body">
                        <div
                          className="pdf-tool-controls pdf-insertion"
                          role="group"
                          aria-label="插入位置与空白页尺寸"
                        >
                          <label htmlFor="pdf-insert-after">
                            插入到第几页后（0 为开头）
                          </label>
                          <Input
                            id="pdf-insert-after"
                            type="number"
                            min={0}
                            max={pageCount}
                            value={String(insertAfter)}
                            disabled={busy}
                            onChange={(_, data) =>
                              setInsertAfter(Number(data.value))
                            }
                          />
                          <label htmlFor="pdf-blank-width">空白页宽度 pt</label>
                          <Input
                            id="pdf-blank-width"
                            type="number"
                            min={1}
                            value={String(pageWidth)}
                            disabled={busy}
                            onChange={(_, data) =>
                              setPageWidth(Number(data.value))
                            }
                          />
                          <label htmlFor="pdf-blank-height">
                            空白页高度 pt
                          </label>
                          <Input
                            id="pdf-blank-height"
                            type="number"
                            min={1}
                            value={String(pageHeight)}
                            disabled={busy}
                            onChange={(_, data) =>
                              setPageHeight(Number(data.value))
                            }
                          />
                        </div>
                        <div className="pdf-tool-controls">
                          <CapabilityGate
                            capability="pdf.edit"
                            capabilities={viewState.capabilities}
                            actions={actions}
                            action={{
                              type: "pdf.insertBlank",
                              afterIndex: insertAfter - 1,
                              width: pageWidth,
                              height: pageHeight,
                              revision: numberValue(state.revision),
                            }}
                            disabled={insertionDisabled}
                          >
                            插入空白页
                          </CapabilityGate>
                          <CapabilityGate
                            capability="pdf.edit"
                            capabilities={viewState.capabilities}
                            actions={actions}
                            action={{
                              type: "pdf.insertFrom",
                              afterIndex: insertAfter - 1,
                              revision: numberValue(state.revision),
                            }}
                            disabled={
                              busy ||
                              pageCount === 0 ||
                              !Number.isInteger(insertAfter) ||
                              insertAfter < 0 ||
                              insertAfter > pageCount
                            }
                          >
                            插入其他 PDF
                          </CapabilityGate>
                        </div>
                      </div>
                    </section>
                    <section className="pdf-tool-group" aria-label="导出副本">
                      <h3>导出副本</h3>
                      <div className="pdf-tool-body">
                        <div className="pdf-tool-controls">
                          <label>
                            <input
                              type="checkbox"
                              checked={modifiedOnly}
                              onChange={(event) =>
                                setModifiedOnly(event.target.checked)
                              }
                            />
                            仅已修改文档
                          </label>
                          <Button
                            disabled={
                              state.canCopyExport !== true ||
                              state.exportingPages === true ||
                              state.exporting === true
                            }
                            onClick={() =>
                              void actions.run({
                                type: "pdf.exportDocuments",
                                modifiedOnly,
                                retry: false,
                              })
                            }
                          >
                            选择目录并导出
                          </Button>
                        </div>
                        <p className="form-note">
                          导出副本保留原文档修改状态和保存目标。默认避让同名文件；目标竞争导致的失败可重试。
                        </p>
                        {exports.length > 0 && (
                          <ul className="pdf-export-items">
                            {exports.map((item) => (
                              <li key={stringValue(item.documentId)}>
                                {stringValue(item.name)} ·{" "}
                                {item.status === "saved"
                                  ? "成功"
                                  : item.status === "saving"
                                    ? "提交中"
                                    : item.status === "unconfirmed"
                                      ? "结果未确认"
                                      : item.status === "failed"
                                        ? "失败"
                                        : item.status === "cancelled"
                                          ? "取消"
                                          : "未开始"}
                                {stringValue(item.output)
                                  ? ` · ${stringValue(item.output)}`
                                  : ""}
                                {stringValue(item.error)
                                  ? ` · ${stringValue(item.error)}`
                                  : ""}
                              </li>
                            ))}
                          </ul>
                        )}
                      </div>
                    </section>
                    <section className="pdf-tool-group" aria-label="PDF 参数">
                      <h3>PDF 参数</h3>
                      <PdfParameters
                        state={state}
                        actions={actions}
                        busy={busy}
                      />
                    </section>
                  </div>
                  <p className="form-note" aria-live="polite">
                    已检测 {detected}/{pageCount} 页 · 有文字层 {layers} 页 ·
                    无文字层 {Math.max(0, detected - layers)} 页 ·{" "}
                    {state.isModified === true
                      ? "当前修订尚未保存"
                      : "当前修订已保存"}
                  </p>
                </PopoverSurface>
              </Popover>
            )}
            <StatusLine>
              {statusLabel(state.statusCode, "尚未建立 PDF 会话。")}{" "}
              {stringValue(state.summary)}
            </StatusLine>
          </div>
        </div>
      </div>
    </Workspace>
  );
}
