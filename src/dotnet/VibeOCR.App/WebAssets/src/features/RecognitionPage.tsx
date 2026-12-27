import {
  Button,
  Menu,
  MenuItem,
  MenuList,
  MenuPopover,
  MenuTrigger,
  Toolbar,
  Tooltip,
} from "@fluentui/react-components";

import {
  ClipboardPaste,
  Copy,
  Download,
  ImagePlus,
  Search,
  Square,
  PanelLeftClose,
  PanelLeftOpen,
  Undo2,
  Redo2,
  PenLine,
} from "lucide-react";

import {
  InlineResultEditing,
  canRestoreLineFocus,
  useResultHistory,
} from "../components/resultHistory";
import {
  type CSSProperties,
  useRef,
  useCallback,
  useEffect,
  useMemo,
  useState,
} from "react";

import {
  hasTextSelection,
  isEditableTarget,
  isPasteImageShortcut,
  shouldRunDocumentCommand,
} from "../app/keyboard";

import { CaptureButton } from "../components/CaptureButton";

import { CapabilityGate } from "../components/CapabilityGate";

import { ImageCanvasEditor } from "../components/ImageCanvasEditor";

import {
  StructuredResult,
  type TableCellEditHandler,
  type LineEditHandler,
  type LocateLineRequest,
} from "../components/StructuredResult";
import {
  projectStructuredResult,
  type StructuredResultModel,
} from "../components/structuredResultModel";
import type { IndexedResultLine } from "../components/ResultImageTextOverlay";
import {
  RESULT_TEXT_MODES,
  mapModeTextLineSegments,
  type ResultTextMode,
} from "../components/resultTextModes";

import { EmptyStage, Workspace } from "../components/Workspace";

import type { AppAction, AppActions } from "../app/types";

import type { FeatureProps } from "./FeatureValues";

import { feature, booleanValue } from "./FeatureValues";

import { resource } from "./FeatureValues";

import { useResourceText } from "./FeatureValues";

import { TaskEngineSelector } from "./TaskEngineSelection";

import { recognitionEngines } from "./TaskEngineValues";

import { useScreenshotTextLayer } from "./useScreenshotTextLayer";
import {
  screenshotSession,
  imageEditImport,
  importErrorLabel,
  imageRecognitionModes,
} from "./ScreenshotSession";

import { RawTextDetails } from "./DocumentResult";
import { Panel, ResultNotice, StatusLine } from "./FeaturePanels";

import { LowConfidenceNavigator } from "../components/LowConfidenceNavigator";
import { LineFindBar } from "../components/LineFindBar";
import { canLocateLineInMode } from "../components/lowConfidenceReview";
import { useLineReview } from "./useLineReview";

import { statusLabel } from "./FeatureValues";

import { stringValue } from "./FeatureValues";

export function RecognitionPage({ viewState, actions }: FeatureProps) {
  // The host owns each capture's intent; this user preference survives keyed
  // editor remounts and only applies to sessions explicitly captured for text.
  const [previewCollapsed, setPreviewCollapsed] = useState(() => {
    try {
      return localStorage.getItem("recognition.previewCollapsed") === "true";
    } catch {
      return false;
    }
  });
  const [previewRatio, setPreviewRatio] = useState(1.2);
  useEffect(() => {
    try {
      localStorage.setItem(
        "recognition.previewCollapsed",
        String(previewCollapsed),
      );
    } catch {
      /* Storage may be disabled; retain the preference for this session. */
    }
  }, [previewCollapsed]);
  const [pendingEdit, setPendingEdit] = useState<{
    state: Readonly<Record<string, unknown>>;
    sessionId?: string;
  }>();
  // 左侧单一图片区承载编辑与校对：有带 bbox 的结果时默认展示校对层
  // （宿主 state.resultImage 冻结参考图，不用会话基准图冒充）；切换到
  // 编辑仅隐藏画布，编辑器不卸载，未提交编辑状态不丢失。
  const [leftImageMode, setLeftImageMode] = useState<"proofread" | "edit">(
    "proofread",
  );
  const [proofreadBindingKey, setProofreadBindingKey] = useState<string>();
  // 排版模式为结果单一状态：唯一的一组复制/导出按钮按它提交，避免
  // 结果区再叠一套全局输出按钮。
  const [editingLineIndex, setEditingLineIndex] = useState<number>();
  const editingLine = editingLineIndex !== undefined;
  // 锁住打开单元格时的资源。宿主可能在命令回执之前推送新结果，
  // 保留旧表及其草稿，直至提交成功或用户取消。
  const [editingTable, setEditingTable] = useState<{
    url: string;
    key: string;
    model: StructuredResultModel;
  }>();
  const editingResult = editingLine || !!editingTable;
  const [resultTextMode, setResultTextMode] = useState<ResultTextMode>("raw");
  // OCR 双向高亮：左侧图上行框与右侧结果行悬停任一侧，两侧同步加亮。
  const [pointerLine, setHoveredLine] = useState<{
    index: number;
    fromImage: boolean;
  }>();
  // 两侧定位滚动也会让静止指针触发 mouseenter。记下新指针下的行，
  // 等用户真正移动、按下或手动滚动时再让悬停接管高亮。
  const [holdLocation, setHoldLocation] = useState(false);
  const hoveredLine = holdLocation ? undefined : pointerLine;
  const resumeHover = holdLocation ? () => setHoldLocation(false) : undefined;
  // 双击左侧 bbox 的跳转编辑请求：每次双击生成新对象触发结果区行进入
  // 编辑并滚动到位；行编辑随后由结果区 LinesBlock 承载。
  const [activateLineRequest, setActivateLineRequest] = useState<
    { index: number; caret?: number; origin?: string } | undefined
  >(undefined);
  // 跳转只交给实际打开目标行的编辑器一次。后续校对会更换资源并重挂结果树。
  const nextLine = useRef<{ index: number; caret: number } | undefined>(
    undefined,
  );
  const editingChanged = useCallback((index: number | undefined) => {
    setEditingLineIndex(index);
    if (index !== undefined) {
      setHoldLocation(true);
      setHoveredLine(undefined);
      setActivateLineRequest(undefined);
    } else nextLine.current = undefined;
  }, []);
  const state = feature(viewState, "recognition");
  const input = resource(state.input);
  const result = resource(state.result);
  const structured = resource(state.structuredResult);
  const canRestore =
    !!result && viewState.capabilities.includes("recognition.renewResult");
  const [attempt, setAttempt] = useState(0);
  const [restoring, setRestoring] = useState(false);
  const [failedRestore, setFailedRestore] = useState<string>();
  const structuredText = useResourceText(
    structured,
    canRestore ? attempt : undefined,
  );
  const restoreFailed = !!result && failedRestore === result.url;
  const structuredUnavailable =
    canRestore && structuredText.status === "failed";
  const structuredUrl = structured?.url;
  const structuredKey = structured?.displayKey ?? structuredUrl;
  const history = useResultHistory(
    actions,
    structuredUrl,
    state.resultEditOrigin ?? structuredKey,
  );
  async function restoreReview() {
    if (
      !canRestore ||
      !result ||
      restoring ||
      history.pending ||
      booleanValue(state.isBusy)
    )
      return;
    setRestoring(true);
    setFailedRestore(undefined);
    try {
      if (
        await actions.run({
          type: "recognition.renewResult",
          resourceUri: result.url,
        })
      )
        setAttempt((value) => value + 1);
      else setFailedRestore(result.url);
    } catch {
      setFailedRestore(result.url);
    } finally {
      setRestoring(false);
    }
  }
  const resultArea = useRef<HTMLDivElement>(null);
  function applyHistory(direction: "undo" | "redo") {
    const draft = resultArea.current?.querySelector<HTMLTextAreaElement>(
      ".line-editor textarea",
    );
    if (draft) {
      // 与 WebView2 的原生输入法、选区及键盘撤销栈保持一致。
      draft.focus();
      document.execCommand(direction);
    } else history.apply(direction);
  }
  const imageUrls = structured?.imageUrls;
  const resultModel = useMemo(
    () =>
      structuredText.status === "ready" && structuredText.text
        ? projectStructuredResult(structuredText.text, imageUrls)
        : undefined,
    [structuredText.status, structuredText.text, imageUrls],
  );
  const staleTable = !!editingTable && editingTable.key !== structuredKey;
  const displayedTableResult =
    !staleTable && structuredUrl && structuredKey && resultModel
      ? { url: structuredUrl, key: structuredKey, model: resultModel }
      : editingTable;
  const canEditTableCells = state.canEditTableCells === true;
  const updateLine: LineEditHandler = (
    lineIndex,
    expectedOldText,
    newText,
    trigger,
  ) => {
    if (!displayedTableResult) return Promise.resolve(false);
    const target = nextLine.current;
    nextLine.current = undefined;
    setResumeLine({
      origin: reviewOrigin,
      lineCount: displayedTableResult.model.linesInfo?.lines.length ?? 0,
      index: target?.index ?? lineIndex,
      caret: target?.caret,
      focus: !target && trigger === "save" ? "restore" : "preserve",
    });
    return history.submit(
      {
        type: "recognition.updateLine",
        resourceUri: displayedTableResult.url,
        lineIndex,
        expectedOldText,
        newText,
      },
      undefined,
      (url) => setResumeLine((current) => current && { ...current, url }),
    );
  };
  const updateTableCell: TableCellEditHandler = (
    blockIndex,
    row,
    column,
    expectedOldText,
    newText,
  ) => {
    if (!displayedTableResult || staleTable || !canEditTableCells)
      return Promise.resolve(false);
    return history.submit({
      type: "recognition.updateTableCell",
      resourceUri: displayedTableResult.url,
      blockIndex,
      row,
      column,
      expectedOldText,
      newText,
    });
  };
  // 识别时真实冻结的参考图（随结果原子替换/失效）：校对视图唯一图源；
  // 缺失时不渲染 bbox，不用会话基准图冒充。
  const resultImage = resource(state.resultImage);
  const linesInfo = resultModel?.linesInfo;
  // 宿主未发布某模式（undefined；解析已排除空串）时禁用该项。
  const effectiveMode =
    linesInfo?.hasLines && linesInfo.modes[resultTextMode] === undefined
      ? "raw"
      : resultTextMode;
  // 低置信行连续核对：目标按宿主行下标定位并绑定结果身份（同源校对换 URL
  // 保留进度，重新识别清空，不跨结果沿用下标）；鼠标移开后仍标示。
  const reviewOrigin =
    typeof state.resultEditOrigin === "string" && structuredUrl
      ? state.resultEditOrigin
      : structuredKey;
  // 同源校正的新 URL 先于正文到达，读取失败后也可重试。只记已确认的
  // 排版，不保留旧正文或旧命令。复制和导出始终针对宿主当前的结果。
  const [publishedMode, setPublishedMode] = useState<{
    origin: string;
    mode: ResultTextMode;
  }>();
  const deliveryMode = linesInfo?.hasLines
    ? effectiveMode
    : (structuredText.status === "loading" ||
          structuredText.status === "failed") &&
        state.resultEditOrigin === reviewOrigin &&
        publishedMode?.origin === reviewOrigin
      ? publishedMode?.mode
      : undefined;
  if (reviewOrigin && deliveryMode) {
    if (
      publishedMode?.origin !== reviewOrigin ||
      publishedMode.mode !== deliveryMode
    )
      setPublishedMode({ origin: reviewOrigin, mode: deliveryMode });
  } else if (publishedMode) setPublishedMode(undefined);
  const copyResult = useMemo<AppAction>(
    () =>
      deliveryMode && structuredUrl
        ? {
            type: "recognition.copyLines",
            resourceUri: structuredUrl,
            mode: deliveryMode,
          }
        : { type: "recognition.copy", format: "plain" },
    [deliveryMode, structuredUrl],
  );
  // 先登记意图。新资源读取失败时即使回执未到也能取消，重读时不重放。
  const [resumeLine, setResumeLine] = useState<
    LocateLineRequest & {
      origin?: string;
      url?: string;
      caret?: number;
      lineCount: number;
    }
  >();
  if (
    resumeLine &&
    (resumeLine.origin !== reviewOrigin ||
      // 校正只改变行内文字。缺行时即使下标仍在范围内，也可能已指向另一行。
      (structuredText.status === "ready" &&
        linesInfo?.lines.length !== resumeLine.lineCount) ||
      (resumeLine.url ? resumeLine.url !== structuredUrl : !history.pending) ||
      structuredText.status === "failed")
  )
    setResumeLine(undefined);
  const publishedLine = resumeLine?.url ? resumeLine : undefined;

  // 图层重挂时旧框不一定触发 mouseleave。图或文字资源换掉都需清空悬停。
  const imageKey = resultImage?.displayKey ?? resultImage?.url;
  const hoverBindingKey = `${imageKey ?? ""}:${structuredKey ?? ""}`;
  const [hoverBinding, setHoverBinding] = useState(hoverBindingKey);
  if (hoverBinding !== hoverBindingKey) {
    setHoverBinding(hoverBindingKey);
    if (pointerLine !== undefined) setHoveredLine(undefined);
    // 同源校正会重排文字。刚恢复的行应保持可见，直到用户主动移动指针。
    setHoldLocation(!!resumeLine && resumeLine.origin === reviewOrigin);
    if (
      activateLineRequest &&
      (!activateLineRequest.origin ||
        activateLineRequest.origin !== state.resultEditOrigin)
    )
      setActivateLineRequest(undefined);
  }

  // 排版等控件可能因读取新结果而暂时卸载，届时 BODY 焦点并不代表
  // 用户还在等自动编辑。记住期间的主动移焦，只保留滚动定位。
  useEffect(() => {
    if (
      !resumeLine ||
      (resumeLine.focus === "preserve" && resumeLine.caret === undefined)
    )
      return;
    const moved = (event: FocusEvent) => {
      if (
        event.target === document.body ||
        (event.target instanceof HTMLElement &&
          event.target.dataset.lineIndex === String(resumeLine.index))
      )
        return;
      setResumeLine(
        (current) =>
          current && { ...current, caret: undefined, focus: "preserve" },
      );
    };
    document.addEventListener("focusin", moved);
    return () => document.removeEventListener("focusin", moved);
  }, [resumeLine]);
  const review = useLineReview(reviewOrigin, imageKey, linesInfo?.lines);
  const { request: locateLineRequest, handled } = review;
  const canFind = !!linesInfo?.hasLines && resultModel?.entries.length === 1;
  const reviewDisabled =
    editingResult || history.pending || !linesInfo?.hasLines;
  const findInput = useRef<HTMLInputElement>(null);
  const findButton = useRef<HTMLButtonElement>(null);
  const restoreFindFocus = useRef(false);
  useEffect(() => {
    if (!review.query && restoreFindFocus.current) {
      restoreFindFocus.current = false;
      findButton.current?.focus();
    }
  }, [review.query]);
  const needsLineMapping = review.total > 0 || !!activateLineRequest;
  const locateSegments = useMemo(() => {
    if (!linesInfo || effectiveMode === "line" || !needsLineMapping)
      return undefined;
    const modeText = linesInfo.modes[effectiveMode];
    return modeText === undefined
      ? undefined
      : mapModeTextLineSegments(modeText, linesInfo.lines, effectiveMode);
  }, [linesInfo, effectiveMode, needsLineMapping]);
  // 跨行保存会换结果。上一行新增换行后，原先能点的目标在新排版中
  // 可能已没有独立片段，必须先确定编辑器确实能挂载。
  if (
    activateLineRequest &&
    linesInfo?.hasLines &&
    (!activateLineRequest.origin ||
      activateLineRequest.origin === reviewOrigin) &&
    linesInfo.modes[effectiveMode] !== undefined &&
    !canLocateLineInMode(
      activateLineRequest.index,
      effectiveMode,
      locateSegments,
    )
  ) {
    if (linesInfo.modes.line !== undefined) setResultTextMode("line");
    else setActivateLineRequest(undefined);
  }
  // 定位行仅在当前排版可精确对应时标示；手动切到不可对应的排版时两侧都
  // 不亮，不误导。
  const locatedHighlight =
    review.index !== undefined &&
    canLocateLineInMode(review.index, effectiveMode, locateSegments)
      ? review.index
      : undefined;
  // 手动校正别的行时，原定位仅作下次导航的进度，不能盖住当前编辑行。
  const highlightedLine =
    hoveredLine?.index ?? editingLineIndex ?? locatedHighlight;
  const locateLineHandled = useCallback(() => {
    // 跨行点击也要等新文字真正挂载。其间改选其他控件时，只滚到
    // 用户选过的下一行，不再替用户打开编辑器。
    if (
      !locateLineRequest &&
      publishedLine?.caret !== undefined &&
      canRestoreLineFocus()
    )
      setActivateLineRequest({
        index: publishedLine.index,
        caret: publishedLine.caret,
        origin: reviewOrigin,
      });
    handled();
    setResumeLine(undefined);
  }, [handled, locateLineRequest, publishedLine, reviewOrigin]);
  const selectResultTextMode = (mode: ResultTextMode) => {
    setResultTextMode(mode);
    review.clearNotice();
  };
  const locate = (direction: 1 | -1, keepInputFocus = false) => {
    if (reviewDisabled) return;
    const index = review.next(direction);
    if (index === undefined) return;
    // 明确定位时清除旧悬停。只在当前排版无法对应目标行时切到每行模式。
    setHoveredLine(undefined);
    setHoldLocation(true);
    const switchedToLines = !canLocateLineInMode(
      index,
      effectiveMode,
      locateSegments,
    );
    if (switchedToLines) setResultTextMode("line");
    review.locate(index, switchedToLines, keepInputFocus);
  };
  const { changeFind } = review;
  const closeFind = () => {
    restoreFindFocus.current = true;
    changeFind();
  };
  const openFind = useCallback(() => {
    if (!canFind || reviewDisabled) return;
    if (findInput.current) {
      findInput.current.focus();
      findInput.current.select();
    } else changeFind({ query: "", digitsOnly: false });
  }, [canFind, reviewDisabled, changeFind]);
  const session = screenshotSession(state.screenshotSession);
  const textLayer = useScreenshotTextLayer(
    state.textLayer,
    session?.sceneEditing ? undefined : session,
  );
  const sessionCapable = viewState.capabilities.includes(
    "recognition.screenshotSession",
  );
  // 左侧校对面：行框投影到识别时真实冻结的参考图（state.resultImage，
  // 随结果原子替换/失效），绝不拿会话输入基准图冒充，避免裁剪/旋转后错位。
  // 有带 bbox 的行时才提供；右侧不再重复渲染第二张校对图。
  const proofreadLines = useMemo(
    () =>
      linesInfo?.hasLines
        ? linesInfo.lines.flatMap((line, index) =>
            line.bbox ? [{ line, index } satisfies IndexedResultLine] : [],
          )
        : undefined,
    [linesInfo],
  );
  // 同源校正会更换文字 URL。等待新文字时只保留原图和视口，旧框立即移除。
  const proofreadKey = JSON.stringify([imageKey, reviewOrigin]);
  const loadingLines =
    proofreadBindingKey === proofreadKey && structuredText.status === "loading";
  const proofread =
    resultImage && (proofreadLines?.length || loadingLines)
      ? {
          imageUrl: resultImage.url,
          bindingKey: proofreadKey,
          loadingLines,
          lines: proofreadLines ?? [],
          onUpdateLine: (
            lineIndex: number,
            expectedOldText: string,
            newText: string,
          ) =>
            structured
              ? actions.run({
                  type: "recognition.updateLine",
                  resourceUri: structured.url,
                  lineIndex,
                  expectedOldText,
                  newText,
                })
              : Promise.resolve(false),
          highlightIndex: highlightedLine,
          revealLine: {
            anchor: locatedHighlight,
            editingIndex: editingLineIndex,
            request:
              locateLineRequest ??
              (hoveredLine?.fromImage ? undefined : hoveredLine),
          },
          onHoverLine: (index: number | undefined) =>
            setHoveredLine(
              index === undefined ? undefined : { index, fromImage: true },
            ),
          // 双击 bbox → 结果区对应行承载编辑：先切“每行”模式（宿主合成
          // lines 区块时 line 模式必发布），再发起跳转请求；图上不再原位
          // 打开编辑器。
          onActivateLine: (index: number) => {
            if (editingResult || history.pending) return;
            setResultTextMode("line");
            setActivateLineRequest({ index });
          },
        }
      : undefined;
  // 仅结果身份变化时恢复默认校对；同一结果的宿主更新不打断编辑。
  if (proofreadBindingKey !== proofread?.bindingKey) {
    setProofreadBindingKey(proofread?.bindingKey);
    if (proofread) setLeftImageMode("proofread");
  }
  // 命令回执只表示已接收；新会话才表示图片实际载入成功。
  if (
    pendingEdit &&
    state !== pendingEdit.state &&
    !booleanValue(state.isBusy)
  ) {
    setPendingEdit(undefined);
    if (
      session &&
      session.sessionId !== pendingEdit.sessionId &&
      state.statusCode === "recognition.session"
    ) {
      setPreviewCollapsed(false);
      setLeftImageMode("edit");
    }
  }
  const editActions: AppActions = {
    ...actions,
    run: async (action) => {
      setPendingEdit({ state, sessionId: session?.sessionId });
      const accepted = await actions.run(action);
      if (!accepted) setPendingEdit(undefined);
      return accepted;
    },
  };
  // 空舞台 Ctrl+V：与“从剪贴板”按钮同一命令与启用条件（已连接、有剪贴板
  // 能力、不忙碌），仅在没有输入图、截图会话与任何在手结果/编辑时生效；
  // 已有内容时保留画布、表格与文本各自的粘贴语义，不隐式替换。
  const pasteReady =
    viewState.connected &&
    viewState.capabilities.includes("recognition.clipboard") &&
    !booleanValue(state.isBusy) &&
    !input &&
    !session &&
    result === undefined &&
    structured === undefined &&
    pendingEdit === undefined &&
    !editingResult;
  // Windows 常用命令：打开与工具栏按钮同一入口；Ctrl+C 仅在无文本选择、
  // 目标非输入控件且存在可复制结果时降级为复制识别结果（镜像页级唯一
  // 复制按钮：lines 结果按当前排版模式，其余 plain），不覆盖用户已有
  // 文本选区复制。
  useEffect(() => {
    const onKeyDown = (event: KeyboardEvent) => {
      if (isPasteImageShortcut(event) && pasteReady) {
        event.preventDefault();
        void actions.run({ type: "recognition.readClipboard" });
        return;
      }
      if (
        !shouldRunDocumentCommand(event) ||
        event.repeat ||
        event.altKey ||
        !(event.ctrlKey || event.metaKey)
      )
        return;
      const key = event.key.toLowerCase();
      if (
        key === "o" &&
        !event.shiftKey &&
        viewState.capabilities.includes("recognition.file")
      ) {
        event.preventDefault();
        void actions.run({ type: "recognition.selectImage" });
      } else if (
        key === "f" &&
        !event.shiftKey &&
        !isEditableTarget(event.target) &&
        !reviewDisabled &&
        canFind
      ) {
        event.preventDefault();
        openFind();
      } else if (
        key === "c" &&
        !staleTable &&
        !event.shiftKey &&
        !isEditableTarget(event.target) &&
        !hasTextSelection() &&
        (result !== undefined || structured !== undefined) &&
        viewState.capabilities.includes("recognition.results")
      ) {
        event.preventDefault();
        void history.runAfterSave(copyResult);
      }
    };
    window.addEventListener("keydown", onKeyDown);
    return () => window.removeEventListener("keydown", onKeyDown);
  }, [
    actions,
    viewState.capabilities,
    result,
    structured,
    staleTable,
    history,
    canFind,
    reviewDisabled,
    openFind,
    copyResult,
    pasteReady,
  ]);
  const importError = importErrorLabel(state.importError);
  const showTaskStatus =
    !importError ||
    (state.statusCode !== "recognition.completed" &&
      state.statusCode !== "recognition.session" &&
      state.statusCode !== "recognition.ready");
  return (
    <Workspace
      className="recognition-workspace"
      title="单次识别"
      actions={
        <>
          <CapabilityGate
            appearance="secondary"
            capability="recognition.file"
            capabilities={viewState.capabilities}
            action={{ type: "recognition.selectImage" }}
            actions={actions}
            icon={<ImagePlus aria-hidden="true" size={16} />}
          >
            选择图片
          </CapabilityGate>
          <CapabilityGate
            capability="recognition.clipboard"
            capabilities={viewState.capabilities}
            action={{ type: "recognition.readClipboard" }}
            actions={actions}
            title={pasteReady ? "从剪贴板 (Ctrl+V)" : "从剪贴板"}
            icon={<ClipboardPaste aria-hidden="true" size={16} />}
          >
            从剪贴板
          </CapabilityGate>
          <CaptureButton
            capabilities={viewState.capabilities}
            actions={actions}
          />
          {previewCollapsed && (
            <Button
              onClick={() => setPreviewCollapsed(false)}
              aria-expanded="false"
              aria-controls="recognition-preview"
              icon={<PanelLeftOpen size={16} />}
            >
              展开图片预览
            </Button>
          )}
          {booleanValue(state.isBusy) &&
            state.statusCode !== "recognition.cancelling" && (
              <CapabilityGate
                capability="recognition.capture"
                capabilities={viewState.capabilities}
                action={{ type: "recognition.cancel" }}
                actions={actions}
                icon={<Square aria-hidden="true" size={16} />}
              >
                取消
              </CapabilityGate>
            )}
        </>
      }
    >
      <StatusLine>
        {importError && showTaskStatus ? (
          <span>{importError} </span>
        ) : (
          importError
        )}
        {showTaskStatus &&
          (stringValue(state.statusMessage) ??
            statusLabel(
              state.statusCode,
              viewState.connected
                ? "等待宿主输入。"
                : "等待宿主输入。演示状态不会读取剪贴板、文件或屏幕。",
            ))}
        {state.statusCode !== "recognition.exportedIncomplete" &&
          stringValue(state.exportWarning) && (
            <span role="alert"> {stringValue(state.exportWarning)}</span>
          )}
      </StatusLine>
      <TaskEngineSelector
        scope="recognition"
        engines={recognitionEngines(state.engines)}
        taskEngine={stringValue(state.taskEngine)}
        enabled={viewState.capabilities.includes("recognition.engine")}
        actions={actions}
        saveVlRegion={actions.run}
      />
      <div
        className={`inspection-grid${previewCollapsed ? " preview-collapsed" : ""}`}
        style={{ "--preview-weight": `${previewRatio}fr` } as CSSProperties}
        onPointerMoveCapture={resumeHover}
        onPointerDownCapture={resumeHover}
        onWheelCapture={resumeHover}
        onLoadCapture={(event) => {
          const image = event.target;
          if (
            image instanceof HTMLImageElement &&
            image.closest("#recognition-preview") &&
            image.naturalHeight
          )
            setPreviewRatio(
              Math.max(
                0.55,
                Math.min(1.5, image.naturalWidth / image.naturalHeight),
              ),
            );
        }}
      >
        <div id="recognition-preview" hidden={previewCollapsed}>
          <Panel
            title="输入图像"
            actions={
              <>
                {/* 先编辑后识别：编辑导入入口就近放在图片面板，宿主在
                 * recognition scope 创建同一截图会话与修订，载入后在共享
                 * 画布中标注/屏蔽，再用“识别当前图”显式提交掩膜输入。
                 * 编辑入口不再借用 imageEdit scope 命令（命令约定已分离）。 */}
                <Menu>
                  <MenuTrigger disableButtonEnhancement>
                    <Button
                      appearance="subtle"
                      size="small"
                      disabled={
                        !viewState.capabilities.includes("recognition.file") &&
                        !viewState.capabilities.includes(
                          "recognition.clipboard",
                        )
                      }
                      icon={<PenLine aria-hidden="true" size={14} />}
                    >
                      编辑导入
                    </Button>
                  </MenuTrigger>
                  <MenuPopover>
                    <MenuList>
                      {(
                        [
                          [
                            "选图编辑",
                            "recognition.file",
                            { type: "recognition.openImageForEdit" },
                          ],
                          [
                            "粘贴编辑",
                            "recognition.clipboard",
                            { type: "recognition.pasteImageForEdit" },
                          ],
                        ] as const
                      ).map(([label, capability, action]) => {
                        const available =
                          viewState.capabilities.includes(capability);
                        const item = (
                          <MenuItem
                            disabled={!available}
                            key={label}
                            onClick={() => void editActions.run(action)}
                          >
                            {label}
                          </MenuItem>
                        );
                        return available ? (
                          item
                        ) : (
                          <Tooltip
                            content={`此功能需要宿主能力：${capability}`}
                            key={label}
                            relationship="description"
                          >
                            {item}
                          </Tooltip>
                        );
                      })}
                    </MenuList>
                  </MenuPopover>
                </Menu>
                <Tooltip content="收起图片预览" relationship="label">
                  <Button
                    appearance="subtle"
                    size="small"
                    onClick={() => setPreviewCollapsed(true)}
                    aria-expanded="true"
                    aria-controls="recognition-preview"
                    aria-label="收起图片预览"
                    icon={<PanelLeftClose size={14} />}
                  />
                </Tooltip>
              </>
            }
          >
            {session?.sceneEditing ? (
              <EmptyStage
                title="正在截图现场编辑"
                detail="请在截图现场窗口继续编辑当前图片。"
              />
            ) : input ? (
              <>
                {/* 单一左侧图片区的编辑/校对模式切换：明确当前视图；编辑器
                 * 始终挂载，切回编辑时未提交标注/历史原样恢复。 */}
                <div
                  aria-label="左侧视图模式"
                  className="left-view-switch"
                  role="group"
                >
                  <Button
                    appearance={
                      leftImageMode === "proofread" ? "primary" : "subtle"
                    }
                    aria-pressed={leftImageMode === "proofread"}
                    onClick={() => setLeftImageMode("proofread")}
                    size="small"
                  >
                    {proofread ? "图像校对" : "图片预览"}
                  </Button>
                  <Button
                    appearance={leftImageMode === "edit" ? "primary" : "subtle"}
                    aria-pressed={leftImageMode === "edit"}
                    onClick={() => setLeftImageMode("edit")}
                    size="small"
                  >
                    编辑图片
                  </Button>
                </div>
                <ImageCanvasEditor
                  editorSettings={feature(viewState, "settings")}
                  key={session ? `session-${session.sessionId}` : undefined}
                  actions={actions}
                  canExport={viewState.capabilities.includes(
                    "recognition.annotation",
                  )}
                  recognitionBusy={booleanValue(state.isBusy)}
                  canRecognize={sessionCapable}
                  recognitionModes={imageRecognitionModes(
                    state.recognitionModes,
                  )}
                  session={session}
                  source={input.url}
                  sourceKey={input.displayKey}
                  sourceByteLength={input.byteLength}
                  textLayer={textLayer}
                  systemImport={imageEditImport(state.import)}
                  toolset="recognition"
                  inactive={previewCollapsed}
                  proofread={proofread}
                  proofreadActive={leftImageMode === "proofread"}
                />
              </>
            ) : (
              <EmptyStage
                title="等待图片"
                detail="选择、粘贴、截图或直接拖入图片"
              />
            )}
          </Panel>
        </div>
        <Panel
          title="识别结果"
          actions={
            review.query && (canFind || structuredText.status === "loading") ? (
              <LineFindBar
                inputRef={findInput}
                value={review.query}
                total={canFind ? review.total : undefined}
                position={review.position}
                line={review.index === undefined ? undefined : review.index + 1}
                switchedToLines={review.switchedToLines}
                disabled={reviewDisabled}
                copy={
                  canFind &&
                  structuredUrl &&
                  viewState.connected &&
                  viewState.capabilities.includes("recognition.results") &&
                  !restoring &&
                  !booleanValue(state.isBusy)
                    ? {
                        resourceUri: structuredUrl,
                        run: () =>
                          actions.run({
                            type: "recognition.copyMatchingLines",
                            resourceUri: structuredUrl,
                            lineIndexes: review.matches,
                          }),
                      }
                    : undefined
                }
                onChange={review.changeFind}
                onLocate={locate}
                onClose={closeFind}
              />
            ) : (
              <>
                {review.total > 0 && (
                  <LowConfidenceNavigator
                    total={review.total}
                    position={review.position}
                    line={
                      review.index === undefined ? undefined : review.index + 1
                    }
                    switchedToLines={review.switchedToLines}
                    disabled={reviewDisabled}
                    onPrevious={() => locate(-1)}
                    onNext={() => locate(1)}
                  />
                )}
                {canFind && (
                  <span
                    onPointerDownCapture={(event) => {
                      if (reviewDisabled) event.preventDefault();
                    }}
                  >
                    <Button
                      ref={findButton}
                      size="small"
                      appearance="subtle"
                      icon={<Search size={16} aria-hidden="true" />}
                      disabled={reviewDisabled}
                      title="查找文字或含数字行（Ctrl+F）"
                      onClick={openFind}
                    >
                      查找
                    </Button>
                  </span>
                )}
              </>
            )
          }
        >
          {result || displayedTableResult ? (
            <>
              {staleTable && (
                <p className="form-note" role="status">
                  识别结果已更新。可复制当前单元格草稿，取消编辑后显示最新结果。
                </p>
              )}
              <Toolbar
                style={staleTable ? { display: "none" } : undefined}
                aria-label="识别结果操作"
                size="small"
                className="recognition-result-toolbar"
              >
                <div className="result-action-row">
                  {(structured || editingTable) && (
                    <>
                      <Button
                        aria-label="撤销"
                        title="撤销 (Ctrl+Z)"
                        appearance="subtle"
                        icon={<Undo2 size={16} />}
                        disabled={
                          editingResult ? history.pending : !history.canUndo
                        }
                        onMouseDown={(event) => event.preventDefault()}
                        onClick={() => applyHistory("undo")}
                      />
                      <Button
                        aria-label="重做"
                        title="重做 (Ctrl+Y)"
                        appearance="subtle"
                        icon={<Redo2 size={16} />}
                        disabled={
                          editingResult ? history.pending : !history.canRedo
                        }
                        onMouseDown={(event) => event.preventDefault()}
                        onClick={() => applyHistory("redo")}
                      />
                    </>
                  )}
                  {linesInfo?.hasLines && structured ? (
                    <label className="result-mode-select">
                      排版模式{" "}
                      <select
                        aria-label="排版模式"
                        disabled={editingResult}
                        value={effectiveMode}
                        onChange={(event) =>
                          selectResultTextMode(
                            event.target.value as ResultTextMode,
                          )
                        }
                      >
                        {RESULT_TEXT_MODES.map((entry) => (
                          <option
                            key={entry.value}
                            value={entry.value}
                            disabled={
                              linesInfo.modes[entry.value] === undefined
                            }
                          >
                            {entry.label}
                          </option>
                        ))}
                      </select>
                    </label>
                  ) : null}
                  <CapabilityGate
                    capability="recognition.results"
                    capabilities={viewState.capabilities}
                    action={copyResult}
                    actions={{ run: history.runAfterSave }}
                    icon={<Copy aria-hidden="true" size={16} />}
                  >
                    复制文本
                  </CapabilityGate>
                  {canRestore && (
                    <Button
                      size="small"
                      appearance="subtle"
                      title="校对或复制失效时，恢复当前图片、文字和表格，无需重新识别"
                      disabled={
                        restoring ||
                        history.pending ||
                        booleanValue(state.isBusy)
                      }
                      onMouseDown={(event) => event.preventDefault()}
                      onClick={restoreReview}
                    >
                      {restoring ? "正在恢复…" : "恢复校对"}
                    </Button>
                  )}
                  {/* 多个导出格式收纳进菜单：复制仍是最高频的直接按钮，
                   * 导出按当前排版模式提交，与原按钮同一命令与禁用边界。 */}
                  <Menu>
                    <MenuTrigger disableButtonEnhancement>
                      <Button
                        appearance="secondary"
                        disabled={
                          !viewState.capabilities.includes(
                            "recognition.results",
                          )
                        }
                        icon={<Download aria-hidden="true" size={16} />}
                      >
                        导出
                      </Button>
                    </MenuTrigger>
                    <MenuPopover>
                      <MenuList>
                        {(
                          [
                            ["markdown", "Markdown"],
                            ["docx", "Word"],
                            ["xlsx", "Excel"],
                          ] as const
                        ).map(([format, label]) => (
                          <MenuItem
                            key={format}
                            onClick={() => {
                              const command = {
                                type: "recognition.export",
                                format,
                              } satisfies AppAction;
                              void history.runAfterSave(
                                deliveryMode && deliveryMode !== "raw"
                                  ? { ...command, textMode: deliveryMode }
                                  : command,
                              );
                            }}
                          >
                            {label}
                          </MenuItem>
                        ))}
                        {state.canExportNumericTables === true &&
                          displayedTableResult && (
                            <MenuItem
                              title="保留原表，另附可求和的数值表。请核对小数点、编号和仍为文本的内容。"
                              onClick={() => {
                                void history.runAfterSave({
                                  type: "recognition.export",
                                  format: "xlsx_numeric",
                                  resourceUri: displayedTableResult.url,
                                });
                              }}
                            >
                              Excel（原文＋数值）
                            </MenuItem>
                          )}
                      </MenuList>
                    </MenuPopover>
                  </Menu>
                </div>
              </Toolbar>
              {restoreFailed && (
                <p className="form-note" role="alert">
                  恢复失败。请确认当前图片仍可用，然后重试。
                </p>
              )}
              {!displayedTableResult &&
                !restoreFailed &&
                (structuredUnavailable ? (
                  <p className="form-note" role="alert">
                    校对内容暂时无法读取，请选择“恢复校对”。
                  </p>
                ) : (
                  <ResultNotice content={structuredText} />
                ))}
              {displayedTableResult && (
                <InlineResultEditing.Provider value={true}>
                  <div
                    ref={resultArea}
                    className="inline-result"
                    onBlur={() => {
                      // 只有本次失焦触发的同步提交可以消费鼠标落点。
                      nextLine.current = undefined;
                    }}
                    onMouseDownCapture={(event) => {
                      // 失焦提交会轮换资源并重挂编辑器，先记下鼠标落点。
                      nextLine.current = undefined;
                      if (
                        !editingLine ||
                        history.pending ||
                        event.button !== 0 ||
                        !(event.target instanceof Element)
                      )
                        return;
                      const row =
                        event.target.closest<HTMLElement>("[data-result-line]");
                      if (!row) return;
                      const point = document.caretPositionFromPoint?.(
                        event.clientX,
                        event.clientY,
                      );
                      nextLine.current = {
                        index: Number(row.dataset.resultLine),
                        caret:
                          point?.offsetNode === row.firstChild
                            ? point.offset
                            : (row.firstChild?.textContent?.length ?? 0),
                      };
                    }}
                    onKeyDown={(event) => {
                      if (
                        editingResult ||
                        event.altKey ||
                        !shouldRunDocumentCommand(event.nativeEvent) ||
                        isEditableTarget(event.target)
                      )
                        return;
                      if (
                        event.key === "Escape" &&
                        review.query &&
                        !reviewDisabled
                      ) {
                        event.preventDefault();
                        event.stopPropagation();
                        closeFind();
                        return;
                      }
                      if (!(event.ctrlKey || event.metaKey)) return;
                      const key = event.key.toLowerCase();
                      if (key !== "z" && key !== "y") return;
                      event.preventDefault();
                      history.apply(
                        key === "y" || event.shiftKey ? "redo" : "undo",
                      );
                    }}
                  >
                    <StructuredResult
                      key={displayedTableResult.key}
                      onEditingLineChange={editingChanged}
                      onTableEditingChange={(editing) =>
                        setEditingTable(
                          editing ? displayedTableResult : undefined,
                        )
                      }
                      model={displayedTableResult.model}
                      mode={effectiveMode}
                      highlightLineIndex={highlightedLine}
                      onHoverLine={(index) =>
                        setHoveredLine(
                          index === undefined
                            ? undefined
                            : { index, fromImage: false },
                        )
                      }
                      activateLineRequest={activateLineRequest}
                      locateLineRequest={locateLineRequest ?? publishedLine}
                      onLocateLineHandled={locateLineHandled}
                      onCopy={(blockIndex, format) =>
                        history.runAfterSave({
                          type: "recognition.copyStructured",
                          resourceUri: displayedTableResult.url,
                          blockIndex,
                          format,
                        })
                      }
                      onCopyCells={(
                        blockIndex,
                        rowStart,
                        rowEnd,
                        columnStart,
                        columnEnd,
                      ) =>
                        history.runAfterSave({
                          type: "recognition.copyStructuredCells",
                          resourceUri: displayedTableResult.url,
                          blockIndex,
                          rowStart,
                          rowEnd,
                          columnStart,
                          columnEnd,
                        })
                      }
                      onUpdateTableCells={
                        !editingResult && state.canEditTableRanges === true
                          ? (blockIndex, edits) =>
                              history.submit({
                                type: "recognition.updateTableCells",
                                resourceUri: displayedTableResult.url,
                                blockIndex,
                                edits,
                              })
                          : undefined
                      }
                      onUpdateTableCell={
                        !editingLine && (editingTable || canEditTableCells)
                          ? updateTableCell
                          : undefined
                      }
                      onUpdateLine={
                        history.pending && !editingLine ? undefined : updateLine
                      }
                    />
                  </div>
                </InlineResultEditing.Provider>
              )}
              {result && !staleTable && (
                <RawTextDetails
                  key={structuredKey ?? result.displayKey ?? result.url}
                  recovery={
                    canRestore
                      ? {
                          attempt,
                          noticeShown: restoreFailed || structuredUnavailable,
                        }
                      : undefined
                  }
                  resource={result}
                  refresh={
                    (!canRestore || restoreFailed) &&
                    viewState.capabilities.includes("recognition.renewText")
                      ? () =>
                          actions.run({
                            type: "recognition.renewText",
                            resourceUri: result.url,
                          })
                      : undefined
                  }
                  expanded={
                    !structured ||
                    structuredText.status === "failed" ||
                    (structuredText.status === "ready" &&
                      !resultModel?.entries.length)
                  }
                />
              )}
            </>
          ) : (
            <EmptyStage
              title="尚无识别结果"
              detail="完成识别后，文本与结构化内容显示在这里。"
            />
          )}
        </Panel>
      </div>
    </Workspace>
  );
}
