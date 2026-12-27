import type { Rect } from "../components/annotationGeometry";
import type {
  EditorPreferences,
  ImageOutputPreset,
} from "../components/editorPreferences";
import type { ResultTextMode } from "../components/resultTextModes";
import type { TableCellEdit } from "../components/tableClipboardPaste";
import type { AppRoute } from "../bridge/client";
import type { ThemePreference } from "./types";

type Action<Name extends string, Arguments = object> = {
  readonly type: Name;
} & Readonly<Arguments>;

type ImageScope = "recognition" | "imageEdit";
type EditorScope = ImageScope | "pinEdit";
export type TaskScope = "recognition" | "batch" | "pdf";
type ExportFormat = "text" | "markdown" | "html" | "docx" | "xlsx";
export type PdfRange = "selected" | "all";
type SessionRevision = { sessionId: string; revision: number };
type Resource = { resourceUri: string };
type SessionResource = SessionRevision & Resource;
type ProjectContribution = SessionRevision & { contributeId: string };
type ProjectOpen = SessionRevision & { pendingId: string };
type Exclusions = { excludeBoxes: readonly Rect[] };
type PresetBinding = {
  presetBinding: { preset: ImageOutputPreset; directory: string };
};
type PresetResource = Resource &
  PresetBinding & { presetId: ImageOutputPreset["id"] };
type OptionalSessionRevision =
  SessionRevision | { sessionId?: never; revision?: never };
type RecognitionSelection =
  { modeId?: string; intent?: never } | { modeId?: never; intent: 0 | 1 };

export type VlRegionTask = "text" | "table" | "formula";
export type VlRegionDevice = "cpu" | "vulkan";

export type PaddleModeId = "paddle_text" | "paddle_table" | "paddle_structure";
export type ModelPreset = "tiny" | "small" | "medium";
export type PaddleOptions = {
  use_doc_orientation_classify?: boolean;
  use_doc_unwarping?: boolean;
  use_textline_orientation?: boolean;
  use_table_recognition?: boolean;
  use_table_orientation_classify?: boolean;
  use_ocr_results_with_table_cells?: boolean;
  model_preset?: string;
  device?: string;
};
export type PdfPreviewPosition = {
  readonly zoom: number | null;
  readonly left: number;
  readonly top: number;
  readonly showBoxes: boolean;
  readonly block: number | null;
  readonly draft: string;
  readonly originalText?: string | null;
  readonly revision: number;
  readonly page: number;
};
export type PdfProcessingSettings = {
  renderDpi: number;
  maxPixels: number;
  fontSizeRatio: number;
  fontSizeRetryCount: number;
  fontSizeShrinkFactor: number;
  minFontSize: number;
  compressOnSave: boolean;
  cleanOnSave: boolean;
};
export type MineruOcrMode = "auto" | "txt" | "ocr";
export type QrFormat = "qrcode" | "code128" | "ean13";
export type QrCaptionMode = "off" | "payload" | "custom";
type QrGenerate =
  | { text: string; format?: never; captionMode?: never; captionText?: never }
  | {
      text: string;
      format: QrFormat;
      captionMode: QrCaptionMode;
      captionText: string;
    };
export type ToolbarEdge = "top" | "bottom" | "left" | "right";
type ToolbarPreferences = {
  lingerMs?: number;
  theme?: ThemePreference;
  peekPixels?: number;
};
type ToolbarPreferenceUpdate = ToolbarPreferences &
  ({ lingerMs: number } | { theme: ThemePreference } | { peekPixels: number });

export type SetTaskEngineAction<Scope extends TaskScope> = Action<
  `${Scope}.setTaskEngine`,
  { engine?: string }
>;
export type SetTaskModelPresetAction<Scope extends TaskScope> = Action<
  `${Scope}.setTaskModelPreset`,
  { preset?: ModelPreset }
>;
export type SetPaddleOptionsAction = Action<
  "recognition.setOptions",
  { modeId: PaddleModeId; options: Readonly<PaddleOptions> }
>;

type PdfOpenAction = Action<"pdf.open">;

type NonDocumentAction =
  | Action<"shell.navigate", { route: AppRoute }>
  | Action<"settings.setTheme", { theme: ThemePreference }>
  | Action<`${ImageScope}.${"selectImage" | "readClipboard" | "pasteSystemContent"}`>
  | Action<`${EditorScope}.closeScreenshotSession`>
  | Action<
      | `${EditorScope}.notifyScreenshotRevision`
      | `${ImageScope}.cancelScreenshotTextLayer`,
      SessionRevision
    >
  | Action<
      | `${EditorScope}.${"copyScreenshotImage" | "saveScreenshotImage"}`
      | `${ImageScope}.prepareScreenshotTextLayer`,
      SessionResource
    >
  | Action<
      `${ImageScope}.pinScreenshotImage`,
      SessionResource & Partial<Exclusions>
    >
  | Action<
      `${ImageScope}.recognizeScreenshotImage`,
      SessionResource & Exclusions & RecognitionSelection
    >
  | Action<
      `${ImageScope}.copyScreenshotSelection`,
      SessionRevision & { text: string }
    >
  | Action<
      `${EditorScope}.${"copyAnnotatedImage" | "saveAnnotatedImage"}`,
      Resource
    >
  | Action<
      `${EditorScope}.${"ackImport" | "rejectImport"}`,
      SessionRevision & { requestId: string }
    >
  | Action<
      `${EditorScope}.releaseAssets`,
      { sessionId: string; resourceUris: readonly string[] }
    >
  | Action<
      `${ImageScope}.savePresetImage`,
      PresetResource & OptionalSessionRevision
    >
  | Action<"pinEdit.savePresetImage", PresetResource & SessionRevision>
  | Action<`${ImageScope}.saveProject`, ProjectContribution>
  | Action<"imageEdit.openProject">
  | Action<"imageEdit.ackProjectOpen", ProjectOpen & { generation: number }>
  | Action<
      "imageEdit.rejectProjectOpen" | "pinEdit.rejectProjectRestore",
      ProjectOpen
    >
  | Action<"pinEdit.applySnapshot", ProjectContribution & Resource & Exclusions>
  | Action<"pinEdit.showManager" | "pinEdit.clearHistory">
  | Action<"pinEdit.setHistoryEnabled", { enabled: boolean }>
  | Action<"pinEdit.listHistory", { query: string | null }>
  | Action<"pinEdit.previewHistoryText", { entryId: string | null }>
  | Action<"pinEdit.copyHistoryText", Resource>
  | Action<
      "pinEdit.reopenHistoryEntry" | "pinEdit.deleteHistoryEntry",
      { entryId: string }
    >
  | Action<`recognition.${"openImageForEdit" | "pasteImageForEdit" | "captureScreen" | "captureScreenshotSession" | "captureScreenshotTextSession" | "captureScrollingScreenshot" | "cancel"}`>
  | Action<"recognition.copy", { format: "plain" | "markdown" | "rich" }>
  | Action<
      "recognition.copyStructured",
      Resource & { blockIndex: number; format: "table" | "latex" }
    >
  | Action<"recognition.renewText", Resource>
  | Action<"recognition.renewResult", Resource>
  | Action<"recognition.copyLines", Resource & { mode: ResultTextMode }>
  | Action<
      "recognition.copyMatchingLines",
      Resource & { lineIndexes: readonly number[] }
    >
  | Action<
      "recognition.copyStructuredCells",
      Resource & {
        blockIndex: number;
        rowStart: number;
        rowEnd: number;
        columnStart: number;
        columnEnd: number;
      }
    >
  | Action<
      "recognition.updateTableCells",
      Resource & { blockIndex: number; edits: readonly TableCellEdit[] }
    >
  | Action<
      "recognition.updateTableCell",
      Resource & {
        blockIndex: number;
        row: number;
        column: number;
        expectedOldText: string;
        newText: string;
      }
    >
  | Action<
      "recognition.updateLine",
      Resource & { lineIndex: number; expectedOldText: string; newText: string }
    >
  | Action<
      "recognition.export",
      | { format: ExportFormat; textMode?: ResultTextMode }
      | (Resource & { format: "xlsx_numeric" })
    >
  | SetPaddleOptionsAction
  | SetTaskEngineAction<Exclude<TaskScope, "pdf">>
  | SetTaskModelPresetAction<Exclude<TaskScope, "pdf">>
  | Action<`${"batch" | "imageConversion"}.${"addFiles" | "clear"}`>
  | Action<
      "imageConversion.start",
      PresetBinding & {
        batchId: string;
        itemCount: number;
        queueRevision?: number;
      }
    >
  | Action<
      "imageConversion.createPdf",
      { generation: number; queueRevision: number; itemCount: number }
    >
  | Action<"imageConversion.cancelPdf", { generation: number }>
  | Action<"imageConversion.cancel", { batchId: string }>
  | Action<
      "imageConversion.convertItem",
      { batchId: string; requestId: string; index: number }
    >
  | Action<
      `${"batch" | "imageConversion"}.moveItem`,
      { itemId: string; delta: -1 | 1 }
    >
  | Action<`${"batch" | "imageConversion"}.removeItem`, { itemId: string }>
  | Action<`${"batch" | "imageConversion"}.setWindow`, { start: number }>
  | Action<"batch.start" | "batch.cancel">
  | Action<"batch.exportAll", { format: ExportFormat }>
  | Action<
      "batch.updateStructureCells",
      Resource & { blockIndex: number; edits: readonly TableCellEdit[] }
    >
  | Action<
      "batch.updateStructureCell",
      Resource & TableCellEdit & { blockIndex: number }
    >
  | Action<
      "batch.setItemPageRange",
      { itemId: string; pageRange: string | null }
    >
  | Action<"qrcode.generate", QrGenerate>
  | Action<"qrcode.decodeCurrent", { force: boolean }>
  | Action<`qrcode.${"copyImage" | "decode" | "decodeClipboard" | "cancel" | "clear" | "save"}`>
  | Action<"qrcode.openUrl", { url: string }>
  | Action<"about.openProject">
  | Action<`settings.${"pickImageOutputDirectory" | "refreshRuntime" | "showFloatingToolbar" | "hideFloatingToolbar" | "prepareMineruConnection" | "preparePaddleText" | "cancelPaddleText" | "prepareVlRegion" | "cancelVlRegion" | "releaseVlRegion" | "prepareVlDocument" | "cancelVlDocument" | "releaseVlDocument"}`>
  | Action<"settings.setEditorPreferences", { preferences: EditorPreferences }>
  | Action<"settings.setSelectionToolbar", { tools: readonly string[] }>
  | Action<
      "settings.setRecognitionDevice",
      { device: "auto" | "cpu" | "directml" }
    >
  | Action<
      `settings.${"setStartup" | "setMinimizeToTray" | "setFloatingToolbarEnabled"}`,
      { enabled: boolean }
    >
  | Action<
      "settings.beginHotkeyRecording" | "settings.endHotkeyRecording",
      { recordingId: string }
    >
  | Action<
      "settings.setActionHotkey",
      { actionId: string; hotkey?: string | null }
    >
  | Action<"settings.resetActionHotkey", { actionId: string }>
  | Action<
      "settings.setFloatingToolbarLayout",
      { edge: ToolbarEdge; autoHide: boolean }
    >
  | Action<"settings.setFloatingToolbarPreferences", ToolbarPreferenceUpdate>
  | Action<"settings.setSource", { kind: string; sourceId?: string | null }>
  | Action<
      "settings.setWorkerIdle",
      { paddleSeconds: number; mineruSeconds: number }
    >
  | Action<
      "settings.setMineruConnection",
      | { mode: "local"; apiUrl?: never; apiKey?: never }
      | { mode: "remote"; apiUrl: string; apiKey?: string }
    >
  | Action<
      "settings.setMineruRecognition",
      {
        tier: string;
        ocrMode: MineruOcrMode;
        pageRange: string;
        language: string;
      }
    >
  | Action<"settings.setVlDevice", { device: VlRegionDevice }>
  | Action<
      "settings.setVlRegion",
      { task: VlRegionTask; device: VlRegionDevice }
    >
  | Action<"settings.setDefaultRecognitionMode", { mode: string }>
  | Action<"update.check" | "update.download" | "update.cancel">
  | Action<
      "update.setSource",
      | { sourceId: "auto" | "direct"; kind?: never; url?: never }
      | {
          sourceId: "custom";
          kind: "url_prefix" | "forward_proxy";
          url: string;
        }
    >
  | Action<"diagnostics.refresh" | "diagnostics.export" | "diagnostics.copy">;

export type PdfDocumentAction =
  | Action<"pdf.activateDocument", { documentId: string }>
  | Action<`pdf.${"saveAs" | "cancelExport" | "close" | "deletePages" | "ocrPages" | "cancel" | "save" | "retryPageInspect"}`>
  | Action<"pdf.exportDocuments", { modifiedOnly: boolean; retry: boolean }>
  | Action<"pdf.exportPages", { pages: readonly number[] }>
  | Action<"pdf.setPreviewPosition", { position: PdfPreviewPosition }>
  | Action<
      "pdf.rotate",
      | { degrees: 90 | -90; range?: PdfRange }
      | { degrees?: never; range?: never }
    >
  | Action<"pdf.orient", { range: PdfRange; landscape: boolean }>
  | Action<"pdf.correctOrientation", { range: PdfRange }>
  | Action<
      "pdf.insertBlank",
      { afterIndex: number; revision: number; width: number; height: number }
    >
  | Action<"pdf.insertFrom", { afterIndex: number; revision: number }>
  | Action<
      "pdf.movePage",
      { fromIndex: number; toIndex: number; revision: number }
    >
  | Action<
      "pdf.addTextLayers",
      { range: PdfRange | "unlayered"; overwrite: boolean }
    >
  | Action<
      "pdf.deleteTextLayers",
      { pages: readonly number[]; revision: number; confirmed: true }
    >
  | Action<
      "pdf.setProcessingSettings",
      { settings: Readonly<PdfProcessingSettings> }
    >
  | Action<"pdf.selectPages", { pages: readonly number[] }>
  | Action<"pdf.selectAll", { selected: boolean }>
  | Action<"pdf.selectPage", { page: number; selected: boolean }>
  | Action<"pdf.setCurrentPage", { page: number }>
  | Action<
      "pdf.setDemand",
      {
        page: number;
        visiblePages: readonly number[];
        thumbnailSize?: number | null;
        previewMaxEdge?: number | null;
      }
    >
  | Action<
      "pdf.updateBlockText",
      SessionRevision & {
        page: number;
        blockIndex: number;
        newText: string;
        expectedOldText: string;
      }
    >
  | SetTaskEngineAction<"pdf">
  | SetTaskModelPresetAction<"pdf">
  | Action<"pdf.exportStructure", Resource & { format: ExportFormat }>
  | Action<
      "pdf.updateStructureCells",
      Resource & { blockIndex: number; edits: readonly TableCellEdit[] }
    >
  | Action<
      "pdf.updateStructureCell",
      Resource & TableCellEdit & { blockIndex: number }
    >
  | Action<"pdf.setWindow", { start: number }>;

export type PdfBoundAction = PdfDocumentAction & {
  readonly documentId: string;
  readonly documentRevision: number;
};

// PDF 页面先处理本地意图，再补上宿主所需的文档身份和修订。
export type PdfActionIntent =
  | PdfOpenAction
  | PdfDocumentAction
  | SetPaddleOptionsAction
  | Extract<NonDocumentAction, { type: "recognition.copyStructured" }>;

export type AppAction = NonDocumentAction | PdfOpenAction | PdfBoundAction;
