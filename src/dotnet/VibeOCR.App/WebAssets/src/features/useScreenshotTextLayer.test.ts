import { act, cleanup, renderHook } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { useScreenshotTextLayer } from "./useScreenshotTextLayer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

const session = {
  sessionId: "sheet",
  revision: 1,
  textSelectionRequested: true,
  sceneEditing: false,
};
const path = window.location.origin + "/__resource/";
const line = {
  text: "总计0015",
  x1: 100,
  y1: 70,
  x2: 800,
  y2: 100,
  score: 0.96,
  order: 0,
};
const json = JSON.stringify([line]);
const size = new TextEncoder().encode(json).byteLength;
function layer(url: string, byteLength = size, lineCount = 1) {
  return {
    binding: session,
    status: "textlayer.ready",
    image: {
      url: path + "e".repeat(32),
      mediaType: "image/png",
      byteLength: 120,
    },
    lines: [],
    linesResource: { url, mediaType: "application/json", byteLength },
    lineCount,
  };
}
const first = path + "a".repeat(32);
const next = path + "b".repeat(32);
function useLayer(input: ReturnType<typeof layer>) {
  return useScreenshotTextLayer(input, session);
}

describe("截图文字层本机资源", () => {
  it("同一修订替换资源时撤销旧读取，迟到响应不能复活，重发仍只读一次", async () => {
    let finish!: (response: Response) => void;
    const pending = new Promise<Response>((resolve) => {
      finish = resolve;
    });
    const fetchLines = vi.fn<typeof fetch>().mockReturnValue(pending);
    vi.stubGlobal("fetch", fetchLines);
    const { result, rerender } = renderHook(useLayer, {
      initialProps: layer(first),
    });
    const signal = fetchLines.mock.calls[0]?.[1]?.signal;
    const newer = json.replace("0015", "0160");
    fetchLines.mockResolvedValueOnce(new Response(newer));
    rerender(layer(next));
    expect(signal?.aborted).toBe(true);
    expect(result.current?.lines).toBeNull();
    await act(async () => {});
    expect(result.current?.lines?.[0]?.text).toBe("总计0160");
    await act(async () => finish(new Response(json)));
    rerender(layer(next));
    expect(result.current?.lines?.[0]?.text).toBe("总计0160");
    expect(fetchLines).toHaveBeenCalledTimes(2);
    rerender({ ...layer(next), binding: { ...session, revision: 0 } });
    expect(result.current).toBeUndefined();
  });
  it.each([
    layer("https://external.invalid/__resource/" + "d".repeat(32)),
    layer(window.location.origin + "/image/" + "f".repeat(32)),
    layer(first, 2 * 1024 * 1024 + 1),
    layer(first, size, 2001),
  ])("无效地址或超限引用不发起请求 %#", async (input) => {
    const fetchLines = vi.fn();
    vi.stubGlobal("fetch", fetchLines);
    const { result } = renderHook(useLayer, { initialProps: input });
    await act(async () => {});
    expect(fetchLines).not.toHaveBeenCalled();
    expect(result.current?.status).toBe("textlayer.readFailed");
    expect(result.current?.lines).toBeNull();
  });
  it("显式空读序和分数保留原文", async () => {
    const content = JSON.stringify([{ ...line, order: null, score: null }]);
    vi.stubGlobal("fetch", vi.fn().mockResolvedValue(new Response(content)));
    const { result } = renderHook(useLayer, {
      initialProps: layer(first, new TextEncoder().encode(content).byteLength),
    });
    await act(async () => {});
    expect(result.current?.lines).toEqual([
      { ...line, order: null, score: null },
    ]);
  });
  it.each(["utf8", "bytes", "count", "order", "score"])(
    "数据损坏或不完整时停用整层 %s",
    async (part) => {
      const data =
        part === "order"
          ? json.replace('"order"', '"ordes"')
          : part === "score"
            ? json.replace('"score"', '"sc0re"')
            : json;
      const bytes = new TextEncoder().encode(data);
      if (part === "utf8") bytes[bytes.indexOf(0x30)] = 0xff;
      vi.stubGlobal("fetch", vi.fn().mockResolvedValue(new Response(bytes)));
      const { result } = renderHook(useLayer, {
        initialProps: layer(
          first,
          part === "bytes" ? size + 1 : size,
          part === "count" ? 2 : 1,
        ),
      });
      await act(async () => {});
      expect(result.current?.status).toBe("textlayer.readFailed");
      expect(result.current?.lines).toBeNull();
    },
  );
});
