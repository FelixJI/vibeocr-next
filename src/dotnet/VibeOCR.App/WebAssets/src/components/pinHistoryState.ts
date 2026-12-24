import { isRecord } from "../app/valueGuards";
import { resource, type ResourceReference } from "../features/FeatureValues";

/** #238 宿主 pinEdit.history 投影的严格形状解析（camelCase）；
 * 畸形输入整体忽略（fail closed，不渲染半份列表）。 */

export interface PinHistoryEntry {
  readonly entryId: string;
  readonly createdAt: string;
  readonly width: number;
  readonly height: number;
  readonly bytes: number;
  readonly recognizedText?: string | null;
}

export interface PinHistory {
  readonly enabled: boolean;
  readonly canReadText?: boolean;
  readonly textPreview?: {
    readonly entryId: string;
    readonly resource: ResourceReference;
    readonly match?: string;
  };
  readonly error?: string | null;
  readonly count: number;
  readonly totalBytes: number;
  readonly maximumEntries: number;
  readonly maximumBytes: number;
  readonly entries: readonly PinHistoryEntry[];
}

export function parsePinHistory(value: unknown): PinHistory | undefined {
  if (!isRecord(value)) return undefined;
  const { enabled, count, totalBytes, maximumEntries, maximumBytes, entries } =
    value;
  if (
    typeof enabled !== "boolean" ||
    typeof count !== "number" ||
    !Number.isSafeInteger(count) ||
    typeof totalBytes !== "number" ||
    !Number.isSafeInteger(totalBytes) ||
    typeof maximumEntries !== "number" ||
    !Number.isSafeInteger(maximumEntries) ||
    typeof maximumBytes !== "number" ||
    !Number.isSafeInteger(maximumBytes) ||
    !Array.isArray(entries)
  )
    return undefined;
  if (
    value.compactEntries !== undefined &&
    typeof value.compactEntries !== "boolean"
  )
    return undefined;
  const parsed: PinHistoryEntry[] = [];
  for (const item of entries) {
    let entry: unknown = item;
    // 历史和大工程同时恢复时，宿主可省略每一行重复的字段名。
    // 两种格式必须经过同样的类型和身份校验。
    if (value.compactEntries) {
      if (!Array.isArray(item) || item.length !== 6) return undefined;
      const [
        entryId,
        createdAt,
        width,
        height,
        bytes,
        recognizedText,
      ]: unknown[] = item;
      entry = { entryId, createdAt, width, height, bytes, recognizedText };
    }
    if (!isRecord(entry)) return undefined;
    const { entryId, createdAt, width, height, bytes, recognizedText } = entry;
    if (
      typeof entryId !== "string" ||
      !/^[0-9a-f]{32}$/.test(entryId) ||
      typeof createdAt !== "string" ||
      typeof width !== "number" ||
      !Number.isSafeInteger(width) ||
      typeof height !== "number" ||
      !Number.isSafeInteger(height) ||
      typeof bytes !== "number" ||
      !Number.isSafeInteger(bytes) ||
      (recognizedText !== null &&
        recognizedText !== undefined &&
        typeof recognizedText !== "string")
    )
      return undefined;
    parsed.push({
      entryId,
      createdAt,
      width,
      height,
      bytes,
      recognizedText: recognizedText ?? null,
    });
  }
  let textPreview: PinHistory["textPreview"];
  if (value.canReadText === true && isRecord(value.textPreview)) {
    const { entryId } = value.textPreview;
    const reference = resource(value.textPreview.resource);
    if (
      typeof entryId === "string" &&
      parsed.some((e) => e.entryId === entryId && e.recognizedText) &&
      reference?.mediaType === "text/plain; charset=utf-8" &&
      /^https:\/\/app\.vibeocr\/__resource\/[0-9a-f]{32}$/.test(reference.url)
    ) {
      const { match } = value.textPreview;
      textPreview = {
        entryId,
        resource: reference,
        ...(typeof match === "string" && match.length <= 128 ? { match } : {}),
      };
    }
  }
  return {
    enabled,
    canReadText: value.canReadText === true,
    ...(textPreview ? { textPreview } : {}),
    error: typeof value.error === "string" ? value.error : null,
    count,
    totalBytes,
    maximumEntries,
    maximumBytes,
    entries: parsed,
  };
}
