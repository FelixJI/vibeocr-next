import { useEffect, useRef, useState } from "react";
import { Button } from "@fluentui/react-components";
import type { AppAction, AppActions, AppCommandReceipt } from "../app/types";
import { EditorPreferencesPanel } from "../components/EditorPreferencesPanel";
import { editorPreferences } from "../components/editorPreferences";
import { encodeImagePreset } from "../components/imagePresetEncoding";
import {
  discardAnnotatedImage,
  uploadAnnotatedImage,
} from "../components/annotationHandoff";
import { resource } from "./FeatureValues";

type ImageReady = { url: string; id: string } | { unavailable: true };

interface ConversionRun {
  batchId: string;
  controller: AbortController;
  observed: boolean;
  finished: boolean;
  pending?: {
    requestId: string;
    resolve: (image: ImageReady) => void;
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
    const pending = run.pending;
    if (!pending || state.prepareRequestId !== pending.requestId) return;
    const id = state.exportImageId;
    if (typeof id !== "string") return;
    const image = resource(state.exportImage);
    if (state.exportImageError === "decode_unavailable")
      pending.resolve({ unavailable: true });
    else if (image) pending.resolve({ url: image.url, id });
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
    if (busy || count === 0 || (active.current && !active.current.finished))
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
      else if (receipt === "rejected") failed++;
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
        const requestId = crypto.randomUUID();
        let timer: ReturnType<typeof setTimeout> | undefined;
        try {
          const ready = new Promise<ImageReady>((resolve) => {
            run.pending = { requestId, resolve };
          });
          const deadline = new Promise<undefined>((resolve) => {
            timer = setTimeout(() => resolve(undefined), 15_000);
          });
          const prepared = actions
            .run({
              type: "imageConversion.prepareImageExport",
              batchId,
              requestId,
              index,
            })
            .then((ok) => (ok ? ready : undefined));
          const next = await untilStopped(
            signal,
            Promise.race([prepared, deadline]),
          );
          if (signal.aborted) break;
          if (!next) throw new Error("队列图片未准备完成");
          if ("unavailable" in next) {
            unavailable++;
            throw new Error("格式解码不可用或图片内容损坏");
          }
          const blob = await untilStopped(
            signal,
            encodeImagePreset(next.url, preferences.output),
          );
          if (!blob || signal.aborted) break;
          const uploaded = uploadAnnotatedImage(blob).then(async (uri) => {
            if (!signal.aborted) return uri;
            // 上传请求可能已到达宿主；迟到的租约仍由这一次上传释放。
            try {
              await discardAnnotatedImage(uri);
            } catch {
              if (active.current === run)
                setProgress((text) => `${text}取消上传后的图片租约释放失败。`);
            }
            return undefined;
          });
          const resourceUri = await untilStopped(signal, uploaded);
          if (!resourceUri) break;
          if (signal.aborted) {
            await discardAnnotatedImage(resourceUri);
            break;
          }
          const exportAction: AppAction = {
            type: "imageConversion.exportImage",
            batchId,
            requestId,
            itemId: next.id,
            resourceUri,
            presetId: preferences.output.id,
            presetBinding: {
              preset: preferences.output,
              directory:
                typeof settings.imageOutputDirectory === "string"
                  ? settings.imageOutputDirectory
                  : "",
            },
          };
          const exported =
            actions.runWithReceipt?.(exportAction) ??
            actions
              .run(exportAction)
              .then((ok) => (ok ? "succeeded" : "rejected"));
          pendingExport = true;
          await untilStopped(
            signal,
            exported.then(settleExport, () => settleExport("unconfirmed")),
          );
        } catch {
          if (!signal.aborted) failed++;
        } finally {
          clearTimeout(timer);
          run.pending = undefined;
        }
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
