import { useEffect, useMemo, useState } from "react";
import { isCount, isRecord } from "../app/valueGuards";
import type { ScreenshotTextLayerState } from "../components/ImageCanvasEditor";
import { resource, type ResourceReference } from "./FeatureValues";
import {
  screenshotTextLayer,
  textLayerLines,
  type ScreenshotSessionState,
  type TextLayerLineState,
} from "./ScreenshotSession";

// 与 WorkbenchImageOwner.ProjectTextLayerLines 一致。资源损坏时整层停用，
// 避免部分可选的文字让用户误以为整张图已经读完。
async function readLines(
  file: ResourceReference,
  count: number,
  signal: AbortSignal,
): Promise<readonly TextLayerLineState[]> {
  const prefix = window.location.origin + "/__resource/";
  if (
    !file.url.startsWith(prefix) ||
    !/^[0-9a-f]{32}$/.test(file.url.slice(prefix.length)) ||
    file.mediaType !== "application/json" ||
    file.byteLength <= 0 ||
    file.byteLength > 2 * 1024 * 1024 ||
    count <= 0 ||
    count > 2000
  )
    throw new Error("Invalid text layer reference");
  const response = await fetch(file.url, {
    mode: "same-origin",
    redirect: "error",
    cache: "no-store",
    credentials: "omit",
    signal,
  });
  if (!response.ok) throw new Error("Text layer unavailable");
  const bytes = await response.arrayBuffer();
  if (bytes.byteLength !== file.byteLength)
    throw new Error("Incomplete text layer");
  const data: unknown = JSON.parse(
    new TextDecoder("utf-8", { fatal: true }).decode(bytes),
  );
  const lines = textLayerLines(data);
  if (!Array.isArray(data) || data.length !== count || lines.length !== count)
    throw new Error("Incomplete text layer");
  let characters = 0;
  for (const { text, x1, y1, x2, y2, order, score } of lines) {
    characters += text.length;
    if (
      !text.trim() ||
      characters > 100000 ||
      x1 < 0 ||
      y1 < 0 ||
      x2 > 1000 ||
      y2 > 1000 ||
      x1 >= x2 ||
      y1 >= y2 ||
      // 本机行资源对未知读序和分数写入 null，丢失字段不能当作未知。
      (order !== null && !isCount(order)) ||
      (score !== null &&
        (score === undefined ||
          !Number.isFinite(score) ||
          score < 0 ||
          score > 1))
    )
      throw new Error("Invalid text layer line");
  }
  return lines;
}

export function useScreenshotTextLayer(
  value: unknown,
  session: ScreenshotSessionState | undefined,
): ScreenshotTextLayerState | undefined {
  const layer = screenshotTextLayer(value);
  const external =
    layer?.status === "textlayer.ready" &&
    isRecord(value) &&
    value.linesResource != null
      ? value
      : undefined;
  const matches =
    session &&
    layer?.binding?.sessionId === session.sessionId &&
    layer.binding.revision === session.revision;
  const file = resource(external?.linesResource);
  const url = matches ? file?.url : undefined;
  const byteLength = file?.byteLength;
  const mediaType = file?.mediaType;
  const count = external?.lineCount;
  const id = session?.sessionId;
  const revision = session?.revision;
  const [attempt, setAttempt] = useState(0);
  // 同一帧重发复用读取。切图或重新请求时，第一帧也不能展示上一次的内容。
  const request = useMemo(
    () =>
      url && mediaType && byteLength && isCount(count)
        ? { file: { url, mediaType, byteLength }, count, id, revision, attempt }
        : undefined,
    [url, mediaType, byteLength, count, id, revision, attempt],
  );
  const [loaded, setLoaded] = useState<{
    request: NonNullable<typeof request>;
    lines: readonly TextLayerLineState[] | null;
  }>();
  useEffect(() => {
    if (!request) return;
    const controller = new AbortController();
    const complete = (lines: readonly TextLayerLineState[] | null) => {
      if (!controller.signal.aborted) setLoaded({ request, lines });
    };
    void readLines(request.file, request.count, controller.signal).then(
      complete,
      () => complete(null),
    );
    return () => controller.abort();
  }, [request]);
  if (!external || !layer) return layer;
  if (!matches) return undefined;
  if (request && loaded?.request !== request)
    return { ...layer, status: "textlayer.reading", lines: null };
  if (request && loaded?.lines) return { ...layer, lines: loaded.lines };
  return {
    ...layer,
    status: "textlayer.readFailed",
    lines: null,
    retryRead: () => setAttempt((previous) => previous + 1),
  };
}
