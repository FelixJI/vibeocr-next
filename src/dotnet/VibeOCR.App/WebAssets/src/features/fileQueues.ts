import { isCount, isRecord } from "../app/valueGuards";
import { resource, stringValue, type ResourceReference } from "./FeatureValues";

export interface QueueFile {
  readonly id: string;
  readonly name: string;
}

export function queueFiles(value: unknown) {
  if (!Array.isArray(value)) return [];
  return value.filter(
    (entry: unknown): entry is QueueFile & Record<string, unknown> =>
      isRecord(entry) && !!stringValue(entry.id) && !!stringValue(entry.name),
  );
}

export function countValue(value: unknown) {
  return isCount(value) ? value : 0;
}

const statuses = {
  "batch.item.pending": "等待中",
  "batch.item.running": "处理中",
  "batch.item.completed": "已完成",
  "batch.item.failed": "失败",
  "batch.item.ownershipunknown": "未确认",
  "batch.item.cancelled": "已取消",
} as const;

function knownStatus(value: unknown): value is keyof typeof statuses {
  return typeof value === "string" && Object.hasOwn(statuses, value);
}

export interface BatchItem extends QueueFile {
  readonly kind: "image" | "pdf" | "office" | "unsupported";
  readonly pageRange?: string;
  readonly statusCode: keyof typeof statuses;
  readonly status: string;
  readonly resultSummary?: string;
  readonly selectedPageCount: number;
  readonly completedPageCount: number;
  readonly previewUnavailable: boolean;
  readonly problem?: string;
  readonly canEditTableCells: boolean;
  readonly canEditTableRanges: boolean;
  readonly textResult?: ResourceReference;
  readonly structuredResult?: ResourceReference;
}

export function hasPreview(item: BatchItem) {
  return !!(
    item.structuredResult ||
    item.textResult ||
    item.resultSummary ||
    item.previewUnavailable ||
    item.statusCode === "batch.item.completed"
  );
}

export function batchItems(value: unknown): BatchItem[] {
  const items: BatchItem[] = [];
  for (const item of queueFiles(value)) {
    if (!knownStatus(item.statusCode)) continue;
    const kind =
      item.inputKind ?? (item.supportsPageRange === false ? "office" : "pdf");
    if (
      kind !== "image" &&
      kind !== "pdf" &&
      kind !== "office" &&
      kind !== "unsupported"
    )
      continue;
    items.push({
      id: item.id,
      name: item.name,
      kind,
      pageRange: stringValue(item.pageRange),
      statusCode: item.statusCode,
      status: statuses[item.statusCode],
      resultSummary: stringValue(item.resultSummary),
      selectedPageCount: countValue(item.selectedPageCount),
      completedPageCount: countValue(item.completedPageCount),
      previewUnavailable: item.previewUnavailable === true,
      problem: stringValue(item.problem),
      canEditTableCells: item.canEditTableCells === true,
      canEditTableRanges: item.canEditTableRanges === true,
      textResult: resource(item.textResult),
      structuredResult: resource(item.structuredResult),
    });
  }
  return items;
}
