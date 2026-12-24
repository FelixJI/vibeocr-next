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
export function useBatchLocate(
  items: readonly BatchItem[],
  start: number,
  active: boolean,
  hasChanges: boolean,
  targets: Partial<Record<LocateStatus, QueueTarget | undefined>>,
  run: AppActions["run"],
) {
  const local = useState<BatchSelection>({});
  const [selection, setSelection] = useContext(BatchSelectionContext) ?? local;
  const { current, pending, note } = selection;
  const failed = note === "changed" || note === "rejected";
  // 其他状态也会重发旧组。只有组号或组外目标已变化，才能核对实际到达的项。
  const outside = pending && targets[pending.status];
  const confirming =
    !!pending &&
    (start !== pending.from ||
      outside?.id !== pending.id ||
      outside.index !== pending.index);
  const inspected = confirming
    ? undefined
    : (items.find((item) => item.id === current?.id) ??
      (failed || pending ? undefined : items.find(hasPreview)));

  useLayoutEffect(() => {
    if ((!active && (pending || note)) || (note === "draft" && !hasChanges)) {
      setSelection({ current });
    } else if (pending?.accepted && confirming) {
      const item = items[pending.index - start];
      setSelection(
        item?.id === pending.id && item.statusCode === pending.status
          ? { current: { id: item.id, reveal: true } }
          : { current, note: "changed" },
      );
    }
  }, [
    active,
    confirming,
    current,
    hasChanges,
    items,
    note,
    pending,
    setSelection,
    start,
  ]);

  async function locate(status: LocateStatus) {
    if (!active || pending) return;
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

    const request = { ...target, status, from: start };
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
