import { createContext, type Dispatch, type SetStateAction } from "react";

export type LocateStatus =
  "batch.item.failed" | "batch.item.cancelled" | "batch.item.ownershipunknown";

export interface QueueTarget {
  readonly index: number;
  readonly id: string;
}

interface Request extends QueueTarget {
  readonly status: LocateStatus;
  readonly from: number;
  readonly connection: number;
  readonly accepted?: boolean;
}

export interface BatchSelection {
  readonly current?: { id: string; reveal: boolean };
  readonly pending?: Request;
  readonly note?: "draft" | "unavailable" | "changed" | "rejected";
}

// 路由切换会卸载批量页。只在当前工作台保留定位请求和选中 ID，
// 不缓存页面、队列、草稿或预览内容。
export const BatchSelectionContext = createContext<
  | readonly [BatchSelection, Dispatch<SetStateAction<BatchSelection>>]
  | undefined
>(undefined);
