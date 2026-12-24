import { useContext, useLayoutEffect, useState } from "react";
import type { AppActions } from "../app/types";
import { isCount, isRecord } from "../app/valueGuards";
import { hasPreview, type BatchItem } from "./fileQueues";
import {
  BatchSelectionContext,
  type BatchSelection,
  type LocateStatus,
  type QueueTarget,
} from "./batchSelection";

/** 宿主只公布当前组外的下一个目标；旧宿主或畸形字段视为没有目标。 */
export function queueTarget(
  value: unknown,
  count: number,
): QueueTarget | undefined {
  return isRecord(value) &&
    isCount(value.index) &&
    value.index < count &&
    value.index <= 1_000_000 && // WorkbenchBridgeCodec.ParseWindowStart
    typeof value.id === "string" &&
    value.id
    ? { index: value.index, id: value.id }
    : undefined;
}

const notices = {
  draft: "页码尚未保存，请先保存或恢复后再定位其他分组。",
  unavailable: "没有可定位的目标。",
  changed: "队列已变化，未定位到目标。",
  rejected: "未能定位到目标，请重试。",
};

/** 组内直接定位。跨组复用已有分组命令，回执和快照都到达后才选择目标。 */
export function useBatchLocate({
  items,
  start,
  count,
  active,
  updatingQueue,
  connection,
  hasChanges,
  targets,
  run,
}: {
  items: readonly BatchItem[];
  start: number;
  count: number;
  active: boolean;
  updatingQueue: boolean;
  connection: number;
  hasChanges: boolean;
  targets: Partial<Record<LocateStatus, QueueTarget | undefined>>;
  run: AppActions["run"];
}) {
  const local = useState<BatchSelection>({});
  const [selection, setSelection] = useContext(BatchSelectionContext) ?? local;
  const { current, pending, note } = selection;
  const failed = note === "changed" || note === "rejected";
  // 之前手动翻组的快照也可能在途。切到中间组后隐藏旧预览，
  // 仍要等到目标下标所在组，或由原组/队列长度确认目标已失效。
  const outside = pending && targets[pending.status];
  const confirming =
    !!pending &&
    (start !== pending.from ||
      outside?.id !== pending.id ||
      outside.index !== pending.index);
  const resolved =
    pending &&
    ((pending.index >= start && pending.index < start + items.length) ||
      (start === pending.from && confirming) ||
      pending.index >= count ||
      // 完整恢复后旧连接不会再补发目标组。以新快照中的实际 ID 作最终判定。
      pending.connection !== connection);
  const inspected = confirming
    ? undefined
    : (items.find((item) => item.id === current?.id) ??
      (failed || pending ? undefined : items.find(hasPreview)));

  useLayoutEffect(() => {
    if (!count && (current || pending || note)) {
      setSelection({});
    } else if (!active && pending) {
      // 开始识别会清除待核对统计。迟到的切组不能自动选中邻项。
      setSelection({ note: "changed" });
    } else if (
      (!active && note && !failed) ||
      (note === "draft" && !hasChanges)
    ) {
      setSelection({ current });
    } else if (pending?.accepted && !updatingQueue && resolved) {
      const item = items[pending.index - start];
      setSelection(
        item?.id === pending.id && item.statusCode === pending.status
          ? { current: { id: item.id, reveal: true } }
          : { current, note: "changed" },
      );
    }
  }, [
    active,
    count,
    current,
    failed,
    resolved,
    hasChanges,
    items,
    note,
    pending,
    setSelection,
    start,
    updatingQueue,
  ]);

  async function locate(status: LocateStatus) {
    if (!active || updatingQueue || pending) return;
    const target = targets[status];
    // 换类别从本组首个匹配项开始。同类先向后找，组外也没有才回到组首。
    const cursor = items.findIndex(
      (item) => item.id === current?.id && item.statusCode === status,
    );
    const next =
      items.find(
        (item, index) => index > cursor && item.statusCode === status,
      ) ??
      (!target && items.find((item) => item.statusCode === status));
    if (next) {
      setSelection({ current: { id: next.id, reveal: true } });
      return;
    }
    if (
      !target ||
      (target.index >= start && target.index < start + items.length)
    ) {
      setSelection({ current, note: "unavailable" });
      return;
    }
    if (hasChanges) {
      setSelection({ current, note: "draft" });
      return;
    }

    const request = { ...target, status, from: start, connection };
    // 手动翻组后，历史选择可能已不在当前组。失败时只能恢复此刻实际
    // 看到的文件；等待期间也不能自动选取新组的首个成功项。
    const previousItem =
      inspected &&
      (inspected.id === current?.id
        ? current
        : { id: inspected.id, reveal: false });
    setSelection({ current: previousItem, pending: request });
    const accepted = await run({
      type: "batch.setWindow",
      start: request.index,
    }).catch(() => false);
    setSelection((previous) => {
      if (previous.pending !== request) return previous;
      return accepted
        ? { ...previous, pending: { ...request, accepted } }
        : { current: previous.current, note: "rejected" };
    });
  }

  return {
    current,
    pending,
    note: note && notices[note],
    failed,
    confirming,
    inspected,
    locate,
    inspect: (id: string) => setSelection({ current: { id, reveal: false } }),
  };
}
