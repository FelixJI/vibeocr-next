import { useState } from "react";
import type { AppActions } from "../app/types";
import { isCount, isRecord } from "../app/valueGuards";
import type { BatchItem } from "./fileQueues";

export type LocateStatus =
  "batch.item.failed" | "batch.item.cancelled" | "batch.item.ownershipunknown";

interface QueueTarget {
  readonly index: number;
  readonly id: string;
}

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

interface Request extends QueueTarget {
  readonly status: LocateStatus;
  readonly from: number;
  readonly accepted?: boolean;
}

const notices = {
  draft: "页码尚未保存，请先保存或恢复后再定位其他分组。",
  unavailable: "没有可定位的目标。",
  changed: "队列已变化，未定位到目标。",
  rejected: "未能定位到目标，请重试。",
};

interface Selection {
  readonly current?: { id: string; reveal: boolean };
  readonly pending?: Request;
  readonly note?: keyof typeof notices;
}

/** 组内直接定位。跨组复用已有分组命令，回执和快照都到达后才选择目标。 */
export function useBatchLocate(
  items: readonly BatchItem[],
  start: number,
  active: boolean,
  hasChanges: boolean,
  targets: Partial<Record<LocateStatus, QueueTarget | undefined>>,
  run: AppActions["run"],
) {
  const [selection, setSelection] = useState<Selection>({});
  const { current, pending, note } = selection;

  // 其他状态更新也会重发当前组。只要窗口和下一目标未变，就继续等待。
  const outside = pending && targets[pending.status];
  if ((!active && (pending || note)) || (note === "draft" && !hasChanges)) {
    setSelection({ current });
  } else if (
    pending?.accepted &&
    (start !== pending.from ||
      outside?.id !== pending.id ||
      outside.index !== pending.index)
  ) {
    const item = items[pending.index - start];
    setSelection(
      item?.id === pending.id && item.statusCode === pending.status
        ? { current: { id: item.id, reveal: true } }
        : { current, note: "changed" },
    );
  }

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
    setSelection({ current, pending: request });
    const accepted = await run({
      type: "batch.setWindow",
      start: request.index,
    }).catch(() => false);
    setSelection((previous) => {
      if (previous.pending !== request) return previous;
      return accepted
        ? { current, pending: { ...request, accepted } }
        : { current, note: "rejected" };
    });
  }

  return {
    current,
    pending,
    note: note && notices[note],
    failed: note === "changed" || note === "rejected",
    locate,
    inspect: (id: string) => setSelection({ current: { id, reveal: false } }),
  };
}
