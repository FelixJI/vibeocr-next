import { useContext, useEffect, useRef, useState } from "react";
import type { AppAction, AppCommandReceipt } from "../app/types";
import { isCount, isRecord } from "../app/valueGuards";
import { editorPreferences } from "../components/editorPreferences";
import { feature, type FeatureProps } from "./FeatureValues";
import { countValue } from "./fileQueues";
import {
  ConversionReportContext,
  type QueueSnapshot,
  type ConversionReport,
  type Outcome,
} from "./imageConversionReport";

interface ConversionRun extends QueueSnapshot {
  batchId: string;
  controller: AbortController;
  observed: boolean;
  finished: boolean;
  submitted: boolean;
  retry: boolean;
  outcomes: Map<number, Outcome>;
}

const startError = "无法开始转换，请检查队列和输出预设后重试。";

function summarize(
  run: ConversionRun,
  mode: "normal" | "detached" | "refused" = "normal",
): ConversionReport {
  const outcomes = new Map(run.outcomes);
  let succeeded = 0;
  let unavailable = 0;
  let pending = false;
  const failed: number[] = [];
  const unconfirmed: number[] = [];
  for (const [index, result] of outcomes) {
    if (result === "pending" && mode === "detached") {
      outcomes.set(index, "unconfirmed");
      unconfirmed.push(index);
      continue;
    }
    if (result === "succeeded") succeeded++;
    else if (result === "pending") pending = true;
    else if (result === "unconfirmed") unconfirmed.push(index);
    else {
      failed.push(index);
      if (result === "decodeUnavailable") unavailable++;
    }
  }
  const title = run.controller.signal.aborted
    ? "已停止"
    : run.retry
      ? "重试完成（累计）"
      : "输出完成";
  const summary =
    mode === "refused"
      ? startError
      : [
          `${title}：成功 ${succeeded}，失败/非图片 ${failed.length}。`,
          pending && "1 项输出等待宿主确认。",
          unconfirmed.length &&
            `${unconfirmed.length} 项输出结果未确认，请先核对输出目录。`,
          outcomes.size < run.count &&
            `${run.count - outcomes.size} 项尚未处理。`,
          unavailable && `其中 ${unavailable} 项格式解码不可用或图片内容损坏。`,
          "已成功文件保留，原图与已有文件未覆盖。",
        ]
          .filter(Boolean)
          .join("");
  return {
    count: run.count,
    revision: run.revision,
    connection: run.connection,
    outcomes,
    failed,
    unconfirmed,
    pending,
    summary,
  };
}

async function untilStopped<T>(
  signal: AbortSignal,
  operation: Promise<T>,
): Promise<T | undefined> {
  let stop!: () => void;
  const cancelled = new Promise<undefined>((resolve) => {
    stop = () => resolve(undefined);
    if (signal.aborted) stop();
    else signal.addEventListener("abort", stop, { once: true });
  });
  try {
    return await Promise.race([cancelled, operation]);
  } finally {
    signal.removeEventListener("abort", stop);
  }
}

export function useImageConversion({ viewState, actions }: FeatureProps) {
  const state = feature(viewState, "imageConversion");
  const settings = feature(viewState, "settings");
  const available = viewState.capabilities.includes("imageConversion.convert");
  const connection = viewState.recoveryGeneration ?? 0;
  const preferences = editorPreferences(settings.editorPreferences);
  const directory = settings.imageOutputDirectory;
  const count = countValue(state.itemCount);
  const revision = isCount(state.queueRevision)
    ? state.queueRevision
    : undefined;
  const active = useRef<ConversionRun | undefined>(undefined);
  const [progress, setProgress] = useState("");
  const [settled, setSettled] = useContext(ConversionReportContext) ?? [];
  const [transient, setTransient] = useState<ConversionReport>();
  const last = transient ?? settled;
  const executing = !!progress;
  const book = state.pdfExport;
  const pdf =
    viewState.capabilities.includes("imageConversion.createPdf") &&
    isRecord(book) &&
    isCount(book.generation) &&
    typeof book.phase === "string" &&
    ["idle", "running", "cancelling", "saved", "failed", "cancelled"].includes(
      book.phase,
    ) &&
    revision !== undefined
      ? {
          generation: book.generation,
          phase: book.phase,
          revision,
          message: typeof book.message === "string" ? book.message : "",
        }
      : undefined;
  const pdfBusy = pdf?.phase === "running" || pdf?.phase === "cancelling";
  const current =
    last?.count === count &&
    last.revision === revision &&
    last.connection === connection;
  // 旧宿主没有队列修订。保留原有整批输出，不能把旧序号关联到新文件。
  const report =
    current && !executing && revision !== undefined ? last : undefined;
  const canStart =
    available &&
    !pdfBusy &&
    !executing &&
    count > 0 &&
    typeof directory === "string" &&
    !!directory;
  const canRetry = canStart && !!report?.failed.length && !report.pending;

  useEffect(() => {
    const run = active.current;
    if (!run || run.finished) return;
    if (
      run.connection !== connection ||
      run.count !== count ||
      run.revision !== revision ||
      (run.observed && state.batchId !== run.batchId)
    ) {
      run.controller.abort();
      return;
    }
    if (state.batchId === run.batchId) run.observed = true;
  }, [connection, count, revision, state.batchId]);

  useEffect(
    () => () => {
      const previous = active.current;
      active.current = undefined;
      previous?.controller.abort();
      if (
        previous?.submitted &&
        !previous.finished &&
        previous.revision !== undefined
      ) {
        setSettled?.(summarize(previous, "detached"));
      }
    },
    [setSettled],
  );

  async function start(retry = false) {
    if (
      !canStart ||
      typeof directory !== "string" ||
      (retry && !canRetry) ||
      (active.current && !active.current.finished)
    )
      return;
    const run: ConversionRun = {
      batchId: crypto.randomUUID(),
      controller: new AbortController(),
      count,
      revision,
      connection,
      observed: false,
      finished: false,
      submitted: false,
      retry,
      outcomes: new Map(retry ? report?.outcomes : undefined),
    };
    active.current = run;
    const { batchId, controller } = run;
    const { signal } = controller;
    const indexes = retry ? report?.failed : undefined;
    const total = indexes?.length ?? count;
    const { outcomes } = run;
    const previous = report?.pending ? settled : report;
    setProgress("正在准备转换队列…");
    let succeeded = 0;
    let failed = 0;
    let startupFailed = false;

    function showSummary() {
      if (active.current !== run) return;
      if (!run.submitted && previous?.outcomes.size) {
        const reason = startupFailed ? startError : "已停止，未提交新文件。";
        setTransient({ ...previous, summary: reason + "已保留上次转换结果。" });
        return;
      }
      const value = summarize(run, startupFailed ? "refused" : "normal");
      if (!setSettled || revision === undefined || startupFailed) {
        setTransient(value);
      } else if (value.pending) {
        setTransient(value);
        setSettled(summarize(run, "detached"));
      } else {
        setTransient(undefined);
        setSettled(value);
      }
    }

    function settleExport(index: number, receipt: AppCommandReceipt) {
      if (active.current !== run) return;
      outcomes.set(index, receipt);
      if (receipt === "succeeded") succeeded++;
      else if (receipt === "decodeUnavailable" || receipt === "rejected")
        failed++;
      // 停止先解锁界面，已经发出的保存只由原批次的回执结算。
      if (run.finished) showSummary();
    }

    try {
      const started = await untilStopped(
        signal,
        actions.run({
          type: "imageConversion.start",
          batchId,
          itemCount: count,
          ...(revision === undefined ? {} : { queueRevision: revision }),
          presetBinding: { preset: preferences.output, directory },
        }),
      );
      if (!started) {
        startupFailed = !signal.aborted;
        return;
      }
      for (let step = 0; step < total && !signal.aborted; step++) {
        const index = indexes ? indexes[step]! : step;
        const label = retry
          ? `正在重试第 ${index + 1} 项（${step + 1}/${total}）`
          : `正在输出图片 ${step + 1}/${total}`;
        setProgress(`${label}，已成功 ${succeeded}，失败/非图片 ${failed}`);
        const action: AppAction = {
          type: "imageConversion.convertItem",
          batchId,
          requestId: crypto.randomUUID(),
          index,
        };
        if (!run.submitted) {
          run.submitted = true;
          setTransient(undefined);
          setSettled?.(undefined);
        }
        outcomes.set(index, "pending");
        const conversion =
          actions.runWithReceipt?.(action) ??
          actions.run(action).then((ok) => (ok ? "succeeded" : "unconfirmed"));
        await untilStopped(
          signal,
          conversion.then(
            (receipt) => settleExport(index, receipt),
            () => settleExport(index, "unconfirmed"),
          ),
        );
      }
    } catch {
      startupFailed = !signal.aborted;
    } finally {
      if (active.current === run) {
        run.finished = true;
        void actions.run({ type: "imageConversion.cancel", batchId });
        showSummary();
        setProgress("");
      }
    }
  }

  let status = progress;
  if (!status && current) status = last.summary;
  else if (!status && last && count) {
    status =
      last.connection === connection
        ? "队列已更改，请重新开始转换。已输出的文件仍保留。"
        : "工作台已重新同步，请先核对输出目录。再次开始会重新输出整个队列。";
  }

  return {
    count,
    state,
    settings,
    available,
    preferences,
    report,
    executing,
    pdf,
    pdfBusy,
    canStart,
    canRetry,
    status,
    start,
    stop: () => active.current?.controller.abort(),
  };
}
