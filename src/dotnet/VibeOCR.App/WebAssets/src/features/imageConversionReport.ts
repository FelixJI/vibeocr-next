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

// 离页时在本工作台保留已结算项和待核对的序号，不缓存文件或继续接收旧回执。
export const ConversionReportContext = createContext<
  | readonly [
      ConversionReport | undefined,
      Dispatch<SetStateAction<ConversionReport | undefined>>,
    ]
  | undefined
>(undefined);
