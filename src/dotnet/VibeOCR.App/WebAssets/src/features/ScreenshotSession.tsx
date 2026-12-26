import type { ScreenshotTextLayerState } from "../components/ImageCanvasEditor";
import type {
  EditorImportDescriptor,
  EditorImportHandoff,
  EditorImportItem,
  EditorImportRejection,
} from "../components/ImageCanvasEditor";

import { resource } from "./FeatureValues";

// 原生拖放与 Web 按钮共用导入拒绝状态；不把宿主异常或文件路径写进 UI。
export function importErrorLabel(value: unknown): string | undefined {
  if (typeof value !== "string" || !value) return undefined;
  switch (value) {
    case "workbench.error.imageImportSingleBaseline":
      return "空画布请先导入一张图片；多图批次未导入。";
    case "workbench.error.imageImportOpenFirst":
      return "请先打开图片，再导入文字对象。";
    case "oversize":
    case "workbench.error.imageImportOversize":
      return "导入内容超出大小或尺寸上限；本批未导入，已有画布保持不变。";
    case "budget":
      return "导入资源超过画布预算；本批未导入，请先释放不再需要的对象。";
    case "inProgress":
      return "正在读取上一批导入内容，请稍后再试。";
    case "cancelled":
      return "导入已取消；已有画布与历史保持不变。";
    case "empty":
    case "workbench.error.imageImportEmpty":
      return "没有可导入的图片或文字；已有画布保持不变。";
    default:
      return "无法导入内容；请检查格式、尺寸和访问权限，已有画布保持不变。";
  }
}
export interface ImageRecognitionMode {
  readonly modeId: string;
  readonly intent?: 0 | 1 | null;
  readonly displayName: string;
  readonly availability: string;
  readonly reasonCode?: string | null;
  readonly hint?: string | null;
}

export function imageRecognitionModes(
  value: unknown,
): readonly ImageRecognitionMode[] {
  // 文字、表格为固定入口，目录就绪后可附加 VL 区域和临时文字模式。
  if (!Array.isArray(value) || value.length < 2) return [];
  return value.every((entry: unknown, index) => {
    if (entry === null || typeof entry !== "object") return false;
    const mode = entry as Partial<ImageRecognitionMode>;
    return (
      typeof mode.modeId === "string" &&
      typeof mode.displayName === "string" &&
      typeof mode.availability === "string" &&
      (index < 2 ||
        (mode.intent == null &&
          (mode.modeId === "paddle_region_vl" ||
            (mode.modeId !== "" &&
              mode.displayName.startsWith("本次 · ") &&
              mode.availability === "ready")))) &&
      (mode.reasonCode == null || typeof mode.reasonCode === "string") &&
      (mode.hint == null || typeof mode.hint === "string") &&
      (mode.intent == null ||
        ((mode.intent === 0 || mode.intent === 1) &&
          mode.modeId === "" &&
          mode.availability === "catalog_unavailable"))
    );
  })
    ? value
    : [];
}

export interface ScreenshotSessionState {
  readonly sessionId: string;
  readonly revision: number;
  readonly textSelectionRequested: boolean;
  readonly sceneEditing: boolean;
  /** 冻结显示基准附带的 [0,1000] 归一化排除框：仅初始化屏蔽标记。 */
  readonly excludeBoxes?: readonly {
    readonly x: number;
    readonly y: number;
    readonly width: number;
    readonly height: number;
  }[];
}

// 宿主回显的活动纯截图会话：会话 id + 当前内容修订。
export function screenshotSession(
  value: unknown,
): ScreenshotSessionState | undefined {
  if (value === null || typeof value !== "object" || Array.isArray(value))
    return undefined;
  const candidate = value as Partial<ScreenshotSessionState>;
  return typeof candidate.sessionId === "string" &&
    candidate.sessionId.length > 0 &&
    typeof candidate.revision === "number" &&
    Number.isSafeInteger(candidate.revision) &&
    candidate.revision >= 0
    ? {
        sessionId: candidate.sessionId,
        revision: candidate.revision,
        textSelectionRequested: candidate.textSelectionRequested === true,
        sceneEditing: candidate.sceneEditing === true,
        excludeBoxes: Array.isArray(candidate.excludeBoxes)
          ? candidate.excludeBoxes.filter(
              (
                box,
              ): box is {
                x: number;
                y: number;
                width: number;
                height: number;
              } =>
                typeof box === "object" &&
                box !== null &&
                ["x", "y", "width", "height"].every(
                  (key) =>
                    typeof (box as Record<string, unknown>)[key] === "number" &&
                    Number.isFinite((box as Record<string, unknown>)[key]),
                ),
            )
          : undefined,
      }
    : undefined;
}

// 宿主回发的 #232 对象导入批次。项目字段不完整时不能只挑合法项提交再
// 全量 ack：可定位（请求/会话/修订齐全）的坏批次整批转为拒收，由宿主回收
// 全部暂存资源；连定位键都缺失的信封无法回报宿主，按无导入处理。
export function imageEditImport(
  value: unknown,
): EditorImportHandoff | undefined {
  if (value === null || typeof value !== "object" || Array.isArray(value))
    return undefined;
  const candidate = value as Partial<EditorImportDescriptor>;
  if (
    typeof candidate.requestId !== "string" ||
    candidate.requestId.length === 0 ||
    typeof candidate.sessionId !== "string" ||
    candidate.sessionId.length === 0 ||
    typeof candidate.revision !== "number" ||
    !Number.isSafeInteger(candidate.revision) ||
    candidate.revision < 0
  )
    return undefined;
  const { requestId, sessionId, revision } = candidate;
  const rejected: EditorImportRejection = {
    requestId,
    sessionId,
    revision,
    rejected: "malformed",
  };
  const items = candidate.items;
  // 任一项目非法即整批不可导入（与宿主 MaximumImportItems 对齐）：不得提交
  // 部分对象后按请求全量确认。every 不复制，合法时直接沿用宿主数组。
  if (
    !Array.isArray(items) ||
    items.length === 0 ||
    items.length > 16 ||
    !items.every(isImportItem)
  )
    return rejected;
  return { requestId, sessionId, revision, items };
}

function isImportItem(item: unknown): item is EditorImportItem {
  if (typeof item !== "object" || item === null) return false;
  const entry = item as Partial<EditorImportItem>;
  return (
    (entry.kind === "image" || entry.kind === "text") &&
    typeof entry.assetId === "string" &&
    entry.assetId.length > 0 &&
    typeof entry.resourceUri === "string" &&
    entry.resourceUri.startsWith("https://app.vibeocr/__resource/") &&
    typeof entry.byteLength === "number" &&
    Number.isFinite(entry.byteLength) &&
    entry.byteLength >= 0
  );
}

export interface TextLayerLineState {
  readonly text: string;
  readonly x1: number;
  readonly y1: number;
  readonly x2: number;
  readonly y2: number;
  readonly order?: number | null;
  readonly parallelRow?: number;
  readonly score?: number | null;
}

export function textLayerLines(value: unknown): readonly TextLayerLineState[] {
  if (!Array.isArray(value)) return [];
  return value.filter((entry): entry is TextLayerLineState => {
    if (entry === null || typeof entry !== "object" || Array.isArray(entry))
      return false;
    const line = entry as Partial<TextLayerLineState>;
    return (
      typeof line.text === "string" &&
      line.text.length > 0 &&
      [line.x1, line.y1, line.x2, line.y2].every(
        (coordinate) =>
          typeof coordinate === "number" && Number.isFinite(coordinate),
      )
    );
  });
}

// 宿主回发的原位文字层状态；字段不完整时按无层处理。
export function screenshotTextLayer(
  value: unknown,
): ScreenshotTextLayerState | undefined {
  if (value === null || typeof value !== "object" || Array.isArray(value))
    return undefined;
  const candidate = value as Partial<ScreenshotTextLayerState>;
  if (typeof candidate.status !== "string" || candidate.status.length === 0)
    return undefined;
  const binding = screenshotSession(candidate.binding);
  const image = resource(candidate.image);
  return {
    status: candidate.status,
    reason: typeof candidate.reason === "string" ? candidate.reason : undefined,
    statusMessage:
      typeof candidate.statusMessage === "string"
        ? candidate.statusMessage
        : undefined,
    binding,
    modeId: typeof candidate.modeId === "string" ? candidate.modeId : null,
    image,
    lines: candidate.lines === null ? null : textLayerLines(candidate.lines),
  };
}
