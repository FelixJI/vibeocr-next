import { useEffect, useRef, useState } from "react";
import { Button } from "@fluentui/react-components";
import type { AppAction, AppActions, AppCommandReceipt } from "../app/types";
import { EditorPreferencesPanel } from "../components/EditorPreferencesPanel";
import { editorPreferences } from "../components/editorPreferences";
interface ConversionRun {
  batchId: string;
  controller: AbortController;
  observed: boolean;
  finished: boolean;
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

export function ImageConversionExport({
  state,
  settings,
  count,
  actions,
  busy,
  onBusy,
}: {
  readonly state: Readonly<Record<string, unknown>>;
  readonly settings: Readonly<Record<string, unknown>>;
  readonly count: number;
  readonly actions: AppActions;
  readonly busy: boolean;
  readonly onBusy: (value: boolean) => void;
}) {
  const preferences = editorPreferences(settings.editorPreferences);
  const active = useRef<ConversionRun | undefined>(undefined);
  const [executing, setExecuting] = useState(false);
  const [progress, setProgress] = useState("");

  useEffect(() => {
    const run = active.current;
    if (!run || run.finished) return;
    if (state.batchId === null && run.observed) {
      run.controller.abort();
      return;
    }
    if (state.batchId !== run.batchId) return;
    run.observed = true;
  }, [state]);

  useEffect(
    () => () => {
      const previous = active.current;
      active.current = undefined;
      previous?.controller.abort();
    },
    [],
  );

  async function start() {
    const directory = settings.imageOutputDirectory;
    if (
      busy ||
      count === 0 ||
      typeof directory !== "string" ||
      !directory ||
      (active.current && !active.current.finished)
    )
      return;
    const run: ConversionRun = {
      batchId: crypto.randomUUID(),
      controller: new AbortController(),
      observed: false,
      finished: false,
    };
    active.current = run;
    const { batchId, controller } = run;
    const { signal } = controller;
    onBusy(true);
    setExecuting(true);
    setProgress("正在准备转换队列…");
    let succeeded = 0;
    let failed = 0;
    let unavailable = 0;
    let unconfirmed = 0;
    let pendingExport = false;
    let startupFailed = false;

    function showSummary() {
      if (active.current !== run) return;
      setProgress(
        startupFailed
          ? "无法开始转换，请检查队列后重试。"
          : `${signal.aborted ? "已停止" : "输出完成"}：成功 ${succeeded}，失败/非图片 ${failed}。${pendingExport ? "1 项输出等待宿主确认。" : ""}${unconfirmed ? `${unconfirmed} 项输出结果未确认。` : ""}${unavailable ? `其中 ${unavailable} 项格式解码不可用或图片内容损坏。` : ""}已成功文件保留；原图与已有文件未覆盖。`,
      );
    }

    function settleExport(receipt: AppCommandReceipt) {
      pendingExport = false;
      if (receipt === "succeeded") succeeded++;
      else if (receipt === "decodeUnavailable") {
        unavailable++;
        failed++;
      } else if (receipt === "rejected") failed++;
      else unconfirmed++;
      // 停止可以先解锁界面；已经发出的保存由原批次的回执结算。
      if (run.finished) showSummary();
    }

    try {
      const started = await untilStopped(
        signal,
        actions.run({
          type: "imageConversion.start",
          batchId,
          itemCount: count,
          presetBinding: { preset: preferences.output, directory },
        }),
      );
      if (!started) {
        startupFailed = !signal.aborted;
        return;
      }
      for (let index = 0; index < count && !signal.aborted; index++) {
        setProgress(
          `正在输出图片 ${index + 1}/${count}；已成功 ${succeeded}，失败/非图片 ${failed}`,
        );
        const action: AppAction = {
          type: "imageConversion.convertItem",
          batchId,
          requestId: crypto.randomUUID(),
          index,
        };
        const conversion =
          actions.runWithReceipt?.(action) ??
          actions.run(action).then((ok) => (ok ? "succeeded" : "rejected"));
        pendingExport = true;
        await untilStopped(
          signal,
          conversion.then(settleExport, () => settleExport("unconfirmed")),
        );
      }
    } catch {
      startupFailed = !signal.aborted;
    } finally {
      if (active.current === run) {
        run.finished = true;
        void actions.run({ type: "imageConversion.cancel", batchId });
        showSummary();
        onBusy(false);
        setExecuting(false);
      }
    }
  }
  return (
    <section aria-label="批量图片预设输出">
      <Button
        disabled={busy || count === 0 || !settings.imageOutputDirectory}
        onClick={() => void start()}
      >
        开始转换
      </Button>
      {executing && (
        <Button onClick={() => active.current?.controller.abort()}>
          停止图片导出
        </Button>
      )}
      <p>
        逐张转换格式、质量与尺寸；沿用输出目录/文件名模板，不套用编辑器排版。JPEG
        透明区域合成白底。输出为静态图片，动画/多帧仅取首帧，多页图片仅取第一页；原文件保持不变。缺少格式解码器时明确报错。
      </p>
      {progress && <p role="status">{progress}</p>}
      <fieldset className="editor-preferences-lock" disabled={executing}>
        <EditorPreferencesPanel
          outputOnly
          key={JSON.stringify(preferences)}
          value={preferences}
          actions={actions}
          directory={
            typeof settings.imageOutputDirectory === "string"
              ? settings.imageOutputDirectory
              : undefined
          }
          error={
            typeof settings.editorPreferencesError === "string"
              ? settings.editorPreferencesError
              : undefined
          }
        />
      </fieldset>
    </section>
  );
}
