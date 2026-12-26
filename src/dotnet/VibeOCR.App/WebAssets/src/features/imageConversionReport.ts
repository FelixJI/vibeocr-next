import { createContext, type Dispatch, type SetStateAction } from "react";
import type { AppCommandReceipt } from "../app/types";

export interface QueueSnapshot {
  count: number;
  revision?: number;
  connection: number;
}

export type Outcome = AppCommandReceipt | "pending";

export interface ConversionReport extends QueueSnapshot {
  outcomes: ReadonlyMap<number, Outcome>;
  failed: readonly number[];
  unconfirmed: readonly number[];
  pending: boolean;
  summary: string;
}

// 路由切换会卸载转换页。仅在本工作台内保留已结算的序号与结果，不缓存文件。
export const ConversionReportContext = createContext<
  | readonly [
      ConversionReport | undefined,
      Dispatch<SetStateAction<ConversionReport | undefined>>,
    ]
  | undefined
>(undefined);
