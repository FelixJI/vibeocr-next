import { useEffect, useMemo, useState } from "react";
import { isRecord, isCount } from "../app/valueGuards";

import type { AppActions, AppViewState } from "../app/types";

export interface FeatureProps {
  readonly viewState: AppViewState;
  readonly actions: AppActions;
}

export function feature(
  viewState: AppViewState,
  scope: string,
): Readonly<Record<string, unknown>> {
  const value = viewState.features[scope];
  return isRecord(value) ? value : {};
}

export function booleanValue(value: unknown): boolean {
  return value === true;
}

export interface ResourceReference {
  readonly url: string;
  readonly mediaType: string;
  readonly byteLength: number;
  readonly displayKey?: string;
  readonly imageUrls?: Readonly<Record<string, unknown>>;
}

export function resource(value: unknown): ResourceReference | undefined {
  if (!isRecord(value)) return undefined;
  const { url, mediaType, byteLength } = value;
  if (
    typeof url !== "string" ||
    !url ||
    typeof mediaType !== "string" ||
    !mediaType ||
    !isCount(byteLength)
  )
    return undefined;
  return {
    url,
    mediaType,
    byteLength,
    displayKey: stringValue(value.displayKey),
    imageUrls: isRecord(value.imageUrls) ? value.imageUrls : undefined,
  };
}

export function numberValue(value: unknown): number {
  return typeof value === "number" && Number.isFinite(value) ? value : 0;
}

export function stringValue(value: unknown): string | undefined {
  return typeof value === "string" && value.length > 0 ? value : undefined;
}

export function availabilityLabel(availability: string): string {
  const labels: Readonly<Record<string, string>> = {
    ready: "可用",
    preparation_required: "需准备依赖",
    unavailable: "不可用",
  };
  return labels[availability] ?? availability;
}

/** #321：随包 Runtime 闭包损坏（product_runtime_damaged）是产品损坏，
 * 不是可切换/可准备的依赖状态；不引导在线准备。 */
export const PRODUCT_RUNTIME_DAMAGED_REASON = "product_runtime_damaged";

export const PRODUCT_RUNTIME_DAMAGED_LABEL =
  "VibeOCR 随包运行组件损坏；请通过应用内更新或重新获取完整安装包修复。应用不会在线安装依赖。";

export function isProductRuntimeDamaged(
  reasonCode: string | undefined | null,
): boolean {
  return reasonCode === PRODUCT_RUNTIME_DAMAGED_REASON;
}

/** 模式/引擎可用性文案；产品损坏优先于通用可用性文案。 */
export function modeAvailabilityLabel(
  availability: string,
  reasonCode: string | undefined | null,
): string {
  return isProductRuntimeDamaged(reasonCode)
    ? PRODUCT_RUNTIME_DAMAGED_LABEL
    : availabilityLabel(availability);
}

export function statusLabel(value: unknown, fallback: string): string {
  const labels: Readonly<Record<string, string>> = {
    "recognition.running": "正在识别",
    "recognition.completed": "识别完成",
    "recognition.ready": "等待输入",
    "recognition.session": "已捕获截图；可编辑标注、复制保存或显式识别当前图",
    "recognition.expired": "内容已修改，旧识别结果已失效；请重新识别当前图",
    "recognition.failed": "识别失败，请检查运行时状态后重试",
    "recognition.cancelled": "识别已取消，可重新选择输入",
    "recognition.cancelling": "正在等待识别任务结束",
    "recognition.ownershipUnknown": "识别后台状态未确认",
    "recognition.modeRetired":
      "所选识别模式已退役，请在任务面板重新选择可用模式。",
    "recognition.modeUnavailable":
      "所选识别模式在当前环境不可用；请检查模型、设备与运行环境",
    "recognition.productRuntimeDamaged": PRODUCT_RUNTIME_DAMAGED_LABEL,
    "recognition.captureRefused.missingFixedRegion":
      "尚未设置固定截图区域；请打开截图选项设置后重试",
    "recognition.captureRefused.regionUnavailable":
      "固定/上次截图区域当前不可用（布局变化或越界）；请重新框选或在截图选项中调整",
    "recognition.captureRefused.windowUnavailable":
      "目标活动窗口已不可用（消失或最小化）；请在其置顶后重试",
    "recognition.captureRefused.monitorUnavailable":
      "所选显示器当前不可用或未选择；请从截图模式菜单重新选择",
    "recognition.captureRefused.layoutChanged":
      "截图期间显示器布局发生变化；请重新截图",
    "recognition.captureRefused.tooLarge":
      "截图区域超出 256 MiB 上限；请缩小目标后重试",
    "recognition.exported": "结果已导出",
    "recognition.exportCancelled": "已取消导出，识别结果仍保留",
    "recognition.exportedIncomplete":
      "文件已保存，但部分图片缺失或该格式无法容纳图片；请检查原始结果",
    "pdf.open": "PDF 会话已建立",
    "pdf.structureExportCancelled": "已取消导出页面结构",
    "pdf.structureExportIncomplete": "已导出可用结构，部分内容未能转换",
    "pdf.structureExported": "已导出页面结构",
    "pdf.page.none": "未处理",
    "pdf.page.processing": "处理中",
    "pdf.page.done": "已完成",
    "pdf.page.failed": "失败",
    "pdf.empty": "尚未建立 PDF 会话",
    "pdf.failed": "PDF 操作失败，请检查文件或重试",
    "pdf.pageCopyUnconfirmed": "选页导出结果未确认，请先核对输出目录",
    "pdf.backendUnavailable": "识别服务暂不可用，请检查运行时状态后重试",
    "pdf.outOfMemory": "内存或显存不足，请减少页数或关闭其他任务后重试",
    "pdf.cancelled": "PDF 操作已取消",
    "pdf.cancelling": "正在等待 PDF 识别任务结束",
    "pdf.ownershipUnknown": "PDF 识别后台状态未确认",
    "qrcode.decoded": "识别完成",
    "qrcode.ready": "等待输入",
    "qrcode.running": "正在处理二维码…",
    "qrcode.failed": "图片识别失败，请检查输入图片后重试",
    "qrcode.generateFailed": "二维码生成失败，请重试",
    "qrcode.invalidInput": "内容不符合所选编码格式，请检查下方提示。",
    "qrcode.copied": "已复制当前预览图片",
    "qrcode.noCodes": "当前预览中未识别到支持的二维码或条码",
    "qrcode.decodeUnavailable": "图片识别暂不可用，请稍后重试",
    "qrcode.cancelled": "二维码处理已取消",
    "settings.ready": "运行环境设置已同步",
    "settings.restartRequired": "更改将在重启后生效",
    "update.unchecked": "尚未检查更新",
    "update.checking": "正在检查更新",
    "update.available": "发现可用更新",
    "update.current": "已是最新版本",
    "update.error": "更新检查或下载失败",
    "update.cancelled": "更新已取消",
    "update.downloading": "正在下载更新",
    "update.downloaded": "更新已下载",
    "update.applying": "更新器已就绪，应用即将退出",
    "update.runtimeBusy": "运行时维护进行中，暂不能更新",
    "update.waitingRuntime": "正在等待运行时维护退出",
    "update.runtimeReleased": "运行时维护已退出，可继续更新",
  };
  return typeof value === "string" ? (labels[value] ?? fallback) : fallback;
}

export function stringValues(value: unknown): readonly string[] {
  return Array.isArray(value) &&
    value.every((entry) => typeof entry === "string")
    ? value
    : [];
}

export type ResourceText =
  | { status: "idle" | "loading"; text: "" }
  | { status: "failed"; text: ""; retry: () => void }
  | { status: "ready"; text: string };

export function useResourceText(
  reference: ResourceReference | undefined,
  recoveryAttempt?: number,
): ResourceText {
  // 文本与来源 URL 绑定。切换后的首帧也不显示旧内容，迟到响应不能覆盖新资源。
  const url = reference?.url;
  const displayKey = reference?.displayKey ?? url;
  const identity = useMemo(() => ({ displayKey }), [displayKey]);
  const [attempt, setAttempt] = useState(0);
  const resource = useMemo(
    () => (url ? { url, attempt, identity, recoveryAttempt } : undefined),
    [url, attempt, identity, recoveryAttempt],
  );
  const [entry, setEntry] = useState<{
    resource: { url: string; identity: typeof identity };
    content: ResourceText;
  }>();
  // 续发只改变读取地址。同一内容已载入时保留编辑器，读取失败则用新地址重试。
  const retained =
    resource &&
    entry?.resource.identity === identity &&
    entry.resource !== resource &&
    entry.content.status === "ready"
      ? entry.content
      : undefined;
  useEffect(() => {
    if (!resource || retained) return undefined;
    const cancellation = new AbortController();
    void fetch(resource.url, {
      cache: "no-store",
      credentials: "omit",
      signal: cancellation.signal,
    })
      .then((response) => {
        if (!response.ok) throw new Error(`HTTP ${response.status}`);
        return response.text();
      })
      .then((text) => {
        if (!cancellation.signal.aborted)
          setEntry({ resource, content: { status: "ready", text } });
      })
      .catch(() => {
        if (!cancellation.signal.aborted)
          setEntry({
            resource,
            content: {
              status: "failed",
              text: "",
              retry: () => {
                if (!cancellation.signal.aborted)
                  setAttempt((current) => current + 1);
              },
            },
          });
      });
    return () => cancellation.abort();
  }, [resource, retained]);
  if (retained) return retained;
  if (!resource) return { status: "idle", text: "" };
  return entry?.resource === resource
    ? entry.content
    : { status: "loading", text: "" };
}
