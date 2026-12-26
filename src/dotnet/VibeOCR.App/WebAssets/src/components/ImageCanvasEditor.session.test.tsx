import {
  act,
  cleanup,
  fireEvent,
  render,
  screen,
  waitFor,
} from "@testing-library/react";
import {
  activateToolbarTool,
  clickToolbarMenuItem,
} from "../test/toolSelection";
import { afterEach, describe, expect, it, vi } from "vitest";

import type { AppActions } from "../app/types";
import { ImageCanvasEditor } from "./ImageCanvasEditor";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

function createActions(): AppActions & { run: ReturnType<typeof vi.fn> } {
  return {
    run: vi.fn().mockResolvedValue(true),
    navigate: vi.fn(),
    setTheme: vi.fn(),
  };
}

describe("screenshot session editor wiring", () => {
  it("describes an empty local text result without offering retry", async () => {
    const { unmount } = render(
      <ImageCanvasEditor
        actions={createActions()}
        canExport={true}
        canRecognize={true}
        source="https://app.vibeocr/__resource/capture.png"
        session={{ sessionId: "session-empty", revision: 0 }}
        textLayer={{
          status: "textlayer.empty",
          reason: "textlayer.noLines",
          binding: { sessionId: "session-empty", revision: 0 },
        }}
      />,
    );
    fireEvent.click(screen.getByRole("button", { name: "选择" }));
    expect(screen.getByText("图片中没有可选择的文字。")).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "重新准备文字层" })).toBeNull();
    unmount();
  });
  it("keeps hand and Space panning separate from content edits", async () => {
    const actions = createActions();
    const { unmount } = render(
      <ImageCanvasEditor
        actions={actions}
        canExport={false}
        canRecognize={false}
        source="https://app.vibeocr/__resource/capture.png"
        session={{ sessionId: "session-a", revision: 0 }}
      />,
    );
    const canvas = screen.getByLabelText("图片检查画布");
    const stage = screen.getByLabelText("图片视口");
    fireEvent.click(screen.getByRole("button", { name: "手形" }));
    fireEvent.pointerDown(canvas, { pointerId: 1, clientX: 10, clientY: 10 });
    fireEvent.pointerUp(canvas, { pointerId: 1, clientX: 100, clientY: 100 });
    fireEvent.change(screen.getByLabelText("显示缩放"), {
      target: { value: "2" },
    });
    expect(actions.run).not.toHaveBeenCalled();

    fireEvent.click(screen.getByRole("button", { name: "矩形" }));
    fireEvent.keyDown(stage, { code: "Space" });
    fireEvent.pointerDown(canvas, { pointerId: 2, clientX: 10, clientY: 10 });
    fireEvent.pointerUp(canvas, { pointerId: 2, clientX: 100, clientY: 100 });
    expect(actions.run).not.toHaveBeenCalled();
    fireEvent.keyUp(stage, { code: "Space" });
    fireEvent.pointerDown(canvas, { pointerId: 3, clientX: 10, clientY: 10 });
    fireEvent.pointerUp(canvas, { pointerId: 3, clientX: 100, clientY: 100 });
    expect(actions.run).toHaveBeenCalledWith({
      type: "recognition.notifyScreenshotRevision",
      sessionId: "session-a",
      revision: 1,
    });
    unmount();
  });

  it("notifies the host with increasing content revisions and resets per session", async () => {
    const actions = createActions();
    const { rerender, unmount } = render(
      <ImageCanvasEditor
        actions={actions}
        canExport={false}
        canRecognize={false}
        source="https://app.vibeocr/__resource/capture.png"
        session={{ sessionId: "session-a", revision: 0 }}
      />,
    );

    const canvas = screen.getByLabelText("图片检查画布");
    fireEvent.click(screen.getByRole("button", { name: "矩形" }));
    fireEvent.pointerDown(canvas, { pointerId: 1, clientX: 100, clientY: 100 });
    fireEvent.pointerUp(canvas, { pointerId: 1, clientX: 400, clientY: 300 });
    expect(actions.run).toHaveBeenCalledWith({
      type: "recognition.notifyScreenshotRevision",
      sessionId: "session-a",
      revision: 1,
    });

    fireEvent.click(screen.getByRole("button", { name: "撤销" }));
    expect(actions.run).toHaveBeenCalledWith({
      type: "recognition.notifyScreenshotRevision",
      sessionId: "session-a",
      revision: 2,
    });

    // 换图/新会话：修订从宿主回显值重新计数，旧会话 id 不再出现更高修订。
    rerender(
      <ImageCanvasEditor
        actions={actions}
        canExport={false}
        canRecognize={false}
        source="https://app.vibeocr/__resource/capture-2.png"
        session={{ sessionId: "session-b", revision: 0 }}
      />,
    );
    await activateToolbarTool("序号");
    const freshCanvas = screen.getByLabelText("图片检查画布");
    fireEvent.pointerDown(freshCanvas, {
      pointerId: 2,
      clientX: 200,
      clientY: 200,
    });
    fireEvent.pointerUp(freshCanvas, {
      pointerId: 2,
      clientX: 210,
      clientY: 210,
    });
    expect(actions.run).toHaveBeenCalledWith({
      type: "recognition.notifyScreenshotRevision",
      sessionId: "session-b",
      revision: 1,
    });
    expect(
      actions.run.mock.calls.every(
        ([action]) =>
          (action as { sessionId?: string }).sessionId !== "session-a" ||
          (action as { revision?: number }).revision !== 3,
      ),
    ).toBe(true);
    unmount();
  });

  it("exposes session-only explicit recognition and close actions", async () => {
    const actions = createActions();
    const { unmount } = render(
      <ImageCanvasEditor
        actions={actions}
        canExport={true}
        canRecognize={true}
        source="https://app.vibeocr/__resource/capture.png"
        session={{ sessionId: "session-a", revision: 4 }}
      />,
    );

    expect(screen.getByRole("button", { name: "识别文字" })).toBeEnabled();
    fireEvent.click(screen.getByRole("button", { name: "结束会话" }));
    expect(actions.run).toHaveBeenCalledWith({
      type: "recognition.closeScreenshotSession",
    });
    unmount();
  });

  it("prepares the in-place text layer from the exported final PNG", async () => {
    class FakeImage {
      readonly naturalWidth = 1600;
      readonly naturalHeight = 900;
      decoding = "";
      src = "";
      onload: (() => void) | null = null;

      constructor() {
        setTimeout(() => this.onload?.(), 0);
      }
    }
    vi.stubGlobal("Image", FakeImage);
    const fakeContext = () =>
      new Proxy<Record<string | symbol, unknown>>(
        {},
        {
          get: (target, property) =>
            property in target ? target[property] : () => undefined,
          set: () => true,
        },
      );
    const getContextDescriptor = Object.getOwnPropertyDescriptor(
      HTMLCanvasElement.prototype,
      "getContext",
    )!;
    const toBlobDescriptor = Object.getOwnPropertyDescriptor(
      HTMLCanvasElement.prototype,
      "toBlob",
    );
    Object.defineProperty(HTMLCanvasElement.prototype, "getContext", {
      configurable: true,
      value: vi.fn(() => fakeContext()),
    });
    Object.defineProperty(HTMLCanvasElement.prototype, "toBlob", {
      configurable: true,
      value: (callback: (blob: Blob | null) => void) =>
        callback(
          new Blob([new Uint8Array([137, 80, 78, 71, 13, 10, 26, 10])], {
            type: "image/png",
          }),
        ),
    });
    vi.stubGlobal(
      "fetch",
      vi.fn().mockResolvedValue(
        new Response(
          JSON.stringify({
            resourceUri:
              "https://app.vibeocr/__annotation/0123456789abcdef0123456789abcdef",
          }),
          { status: 201, headers: { "Content-Type": "application/json" } },
        ),
      ),
    );

    const actions = createActions();
    const { rerender, unmount } = render(
      <ImageCanvasEditor
        actions={actions}
        autoText={false}
        canExport={true}
        canRecognize={true}
        source="https://app.vibeocr/__resource/capture.png"
        session={{ sessionId: "session-a", revision: 0 }}
      />,
    );
    try {
      await act(async () => {
        await new Promise((resolve) => setTimeout(resolve, 550));
      });
      expect(actions.run).not.toHaveBeenCalledWith(
        expect.objectContaining({
          type: "recognition.prepareScreenshotTextLayer",
        }),
      );
      rerender(
        <ImageCanvasEditor
          actions={actions}
          autoText={true}
          canExport={true}
          canRecognize={true}
          source="https://app.vibeocr/__resource/capture.png"
          session={{ sessionId: "session-a", revision: 0 }}
        />,
      );
      await waitFor(
        () =>
          expect(actions.run).toHaveBeenCalledWith(
            expect.objectContaining({
              type: "recognition.prepareScreenshotTextLayer",
              sessionId: "session-a",
              revision: 0,
            }),
          ),
        { timeout: 2500, interval: 50 },
      );
      expect(vi.mocked(fetch)).toHaveBeenCalledWith(
        "/__annotation",
        expect.objectContaining({ method: "POST" }),
      );
      await waitFor(() =>
        expect(vi.mocked(fetch)).toHaveBeenCalledWith(
          "/__annotation/0123456789abcdef0123456789abcdef",
          { method: "DELETE" },
        ),
      );
      unmount();
    } finally {
      Object.defineProperty(
        HTMLCanvasElement.prototype,
        "getContext",
        getContextDescriptor,
      );
      if (toBlobDescriptor) {
        Object.defineProperty(
          HTMLCanvasElement.prototype,
          "toBlob",
          toBlobDescriptor,
        );
      }
    }
  });

  it("shows the ready layer over the final PNG and copies only the selection", async () => {
    class FakeImage {
      readonly naturalWidth = 1600;
      readonly naturalHeight = 900;
      decoding = "";
      src = "";
      onload: (() => void) | null = null;

      constructor() {
        setTimeout(() => this.onload?.(), 0);
      }
    }
    vi.stubGlobal("Image", FakeImage);
    const onResize = new Set<() => void>();
    vi.stubGlobal(
      "ResizeObserver",
      class {
        private readonly measure: () => void;
        constructor(measure: () => void) {
          this.measure = measure;
        }
        observe(element: Element) {
          if (element instanceof HTMLCanvasElement) onResize.add(this.measure);
        }
        disconnect() {
          onResize.delete(this.measure);
        }
      },
    );

    const actions = createActions();
    const { unmount } = render(
      <ImageCanvasEditor
        actions={actions}
        canExport={true}
        canRecognize={true}
        source="https://app.vibeocr/__resource/capture.png"
        session={{ sessionId: "session-a", revision: 0 }}
        textLayer={{
          status: "textlayer.ready",
          binding: { sessionId: "session-a", revision: 0 },
          modeId: "paddle_text",
          image: {
            url: "https://app.vibeocr/__resource/final.png",
            mediaType: "image/png",
            byteLength: 100,
          },
          lines: [
            {
              text: "你好世界",
              x1: 0,
              y1: 0,
              x2: 500,
              y2: 100,
              order: 0,
              score: 0.65,
            },
            {
              text: "second line",
              x1: 100,
              y1: 200,
              x2: 900,
              y2: 300,
              order: 1,
            },
          ],
        }}
      />,
    );
    try {
      fireEvent.click(screen.getByRole("button", { name: "选择" }));
      await waitFor(() =>
        expect(
          document.querySelector(".editor-selectable-text"),
        ).not.toBeNull(),
      );
      // 已解码但尚无布局的画布不能在错误位置显示或接受选择。
      expect(document.querySelector(".image-text-layer")).toBeNull();
      const canvas = screen.getByLabelText("图片检查画布");
      vi.spyOn(canvas, "clientWidth", "get").mockReturnValue(900);
      vi.spyOn(canvas, "clientHeight", "get").mockReturnValue(600);
      act(() => onResize.forEach((measure) => measure()));
      await waitFor(() =>
        expect(document.querySelector(".image-text-layer")).not.toBeNull(),
      );
      // 画布退让：标注手势不与选字手势叠在同一个表面上。
      expect(screen.getByLabelText("图片检查画布")).toHaveStyle({
        display: "block",
      });
      await waitFor(() =>
        expect(screen.getByText("你好世界")).toBeInTheDocument(),
      );

      expect(screen.getByTitle("置信度: 65.0%")).toHaveClass("low-confidence");
      const firstText = screen.getByText("你好世界").firstChild!;
      const range = document.createRange();
      range.setStart(firstText, 1);
      range.setEnd(firstText, 3);
      const selection = document.getSelection()!;
      selection.removeAllRanges();
      selection.addRange(range);
      document.dispatchEvent(new Event("selectionchange"));

      const copyButton = await screen.findByRole("button", {
        name: "复制所选",
      });
      fireEvent.click(copyButton);
      expect(actions.run).toHaveBeenCalledWith({
        type: "recognition.copyScreenshotSelection",
        sessionId: "session-a",
        revision: 0,
        text: "好世",
      });
      // 复制浮层卸载后焦点回到可见可聚焦的图片视口容器（layerReady 时画布
      // display:none 不可聚焦；回归：不得落到 body 或隐藏画布）。
      expect(screen.getByLabelText("图片视口")).toHaveFocus();
      // Native selection has advanced, but React has not processed selectionchange yet.
      // The context menu must freeze the new DOM substring, not the previous state.
      range.setStart(firstText, 0);
      range.setEnd(firstText, 1);
      selection.removeAllRanges();
      selection.addRange(range);
      fireEvent.contextMenu(firstText.parentElement!, {
        clientX: 20,
        clientY: 30,
      });
      const menuButton = screen.getAllByRole("button", { name: "复制所选" })[1];
      expect(menuButton).toBeDefined();
      fireEvent.pointerDown(menuButton!);
      fireEvent.click(menuButton!);
      expect(actions.run).toHaveBeenCalledTimes(2);
      expect(actions.run).toHaveBeenLastCalledWith({
        type: "recognition.copyScreenshotSelection",
        sessionId: "session-a",
        revision: 0,
        text: "你",
      });
      actions.run.mockResolvedValueOnce(false);
      fireEvent.click(copyButton);
      await waitFor(() =>
        expect(screen.getByText(/复制所选文字失败/)).toBeInTheDocument(),
      );
      selection.removeAllRanges();
      fireEvent.click(copyButton);
      expect(actions.run).toHaveBeenCalledTimes(3);
      unmount();
    } finally {
      document.getSelection()?.removeAllRanges();
    }
  });

  it("invalidates the layer on local revision advance and re-prepares", async () => {
    class FakeImage {
      readonly naturalWidth = 1600;
      readonly naturalHeight = 900;
      decoding = "";
      src = "";
      onload: (() => void) | null = null;

      constructor() {
        setTimeout(() => this.onload?.(), 0);
      }
    }
    vi.stubGlobal("Image", FakeImage);
    const fakeContext = () =>
      new Proxy<Record<string | symbol, unknown>>(
        {},
        {
          get: (target, property) =>
            property in target ? target[property] : () => undefined,
          set: () => true,
        },
      );
    const getContextDescriptor = Object.getOwnPropertyDescriptor(
      HTMLCanvasElement.prototype,
      "getContext",
    )!;
    const toBlobDescriptor = Object.getOwnPropertyDescriptor(
      HTMLCanvasElement.prototype,
      "toBlob",
    );
    Object.defineProperty(HTMLCanvasElement.prototype, "getContext", {
      configurable: true,
      value: vi.fn(() => fakeContext()),
    });
    Object.defineProperty(HTMLCanvasElement.prototype, "toBlob", {
      configurable: true,
      value: (callback: (blob: Blob | null) => void) =>
        callback(
          new Blob([new Uint8Array([137, 80, 78, 71, 13, 10, 26, 10])], {
            type: "image/png",
          }),
        ),
    });
    vi.stubGlobal(
      "fetch",
      vi.fn().mockResolvedValue(
        new Response(
          JSON.stringify({
            resourceUri:
              "https://app.vibeocr/__annotation/0123456789abcdef0123456789abcdef",
          }),
          { status: 201, headers: { "Content-Type": "application/json" } },
        ),
      ),
    );

    const actions = createActions();
    const { unmount } = render(
      <ImageCanvasEditor
        actions={actions}
        canExport={true}
        canRecognize={true}
        source="https://app.vibeocr/__resource/capture.png"
        session={{ sessionId: "session-a", revision: 0 }}
        textLayer={{
          status: "textlayer.ready",
          binding: { sessionId: "session-a", revision: 0 },
          modeId: "paddle_text",
          image: {
            url: "https://app.vibeocr/__resource/final.png",
            mediaType: "image/png",
            byteLength: 100,
          },
          lines: [
            {
              text: "你好世界",
              x1: 0,
              y1: 0,
              x2: 500,
              y2: 100,
              order: 0,
              score: 0.65,
            },
          ],
        }}
      />,
    );
    try {
      fireEvent.click(screen.getByRole("button", { name: "矩形" }));
      await act(async () => {
        await new Promise((resolve) => setTimeout(resolve, 1));
      });
      const canvas = screen.getByLabelText("图片检查画布");
      fireEvent.pointerDown(canvas, {
        pointerId: 1,
        clientX: 100,
        clientY: 100,
      });
      fireEvent.pointerUp(canvas, { pointerId: 1, clientX: 400, clientY: 300 });
      expect(actions.run).toHaveBeenCalledWith({
        type: "recognition.notifyScreenshotRevision",
        sessionId: "session-a",
        revision: 1,
      });
      // 本地修订即时失效：最终 PNG 视图立即退场，不亮旧层冒充。
      await waitFor(() =>
        expect(document.querySelector(".image-text-layer")).toBeNull(),
      );
      // 自动取字：新修订重新导出并准备（同修订只一次）。
      await waitFor(
        () =>
          expect(actions.run).toHaveBeenCalledWith(
            expect.objectContaining({
              type: "recognition.prepareScreenshotTextLayer",
              sessionId: "session-a",
              revision: 1,
            }),
          ),
        { timeout: 2500, interval: 50 },
      );
      unmount();
    } finally {
      Object.defineProperty(
        HTMLCanvasElement.prototype,
        "getContext",
        getContextDescriptor,
      );
      if (toBlobDescriptor) {
        Object.defineProperty(
          HTMLCanvasElement.prototype,
          "toBlob",
          toBlobDescriptor,
        );
      }
    }
  });

  it("applies scaling with revision history and format-driven invalidation", async () => {
    class FakeImage {
      readonly naturalWidth = 1600;
      readonly naturalHeight = 900;
      decoding = "";
      src = "";
      onload: (() => void) | null = null;

      constructor() {
        setTimeout(() => this.onload?.(), 0);
      }
    }
    vi.stubGlobal("Image", FakeImage);

    const actions = createActions();
    const { unmount } = render(
      <ImageCanvasEditor
        actions={actions}
        canExport={false}
        canRecognize={false}
        source="https://app.vibeocr/__resource/capture.png"
        session={{ sessionId: "session-a", revision: 0 }}
      />,
    );

    await waitFor(() =>
      expect(screen.getByText(/原图 1600×900/)).toBeInTheDocument(),
    );
    fireEvent.change(screen.getByLabelText("等比缩放"), {
      target: { value: "50" },
    });
    expect(actions.run).toHaveBeenCalledWith({
      type: "recognition.notifyScreenshotRevision",
      sessionId: "session-a",
      revision: 1,
    });
    await waitFor(() =>
      expect(screen.getByText(/输出 800×450/)).toBeInTheDocument(),
    );

    fireEvent.click(screen.getByRole("button", { name: "撤销" }));
    expect(actions.run).toHaveBeenCalledWith({
      type: "recognition.notifyScreenshotRevision",
      sessionId: "session-a",
      revision: 2,
    });
    await waitFor(() =>
      expect(screen.getByText(/输出 1600×900/)).toBeInTheDocument(),
    );

    fireEvent.change(screen.getByLabelText("输出格式"), {
      target: { value: "image/jpeg" },
    });
    expect(actions.run).toHaveBeenCalledWith({
      type: "recognition.notifyScreenshotRevision",
      sessionId: "session-a",
      revision: 3,
    });
    expect(screen.getByText(/透明区域将合成白色背景/)).toBeInTheDocument();
    unmount();
  });

  it("keeps the current state when a resize target exceeds the output limits", async () => {
    class FakeImage {
      readonly naturalWidth = 1600;
      readonly naturalHeight = 900;
      decoding = "";
      src = "";
      onload: (() => void) | null = null;

      constructor() {
        setTimeout(() => this.onload?.(), 0);
      }
    }
    vi.stubGlobal("Image", FakeImage);

    const actions = createActions();
    const { unmount } = render(
      <ImageCanvasEditor
        actions={actions}
        canExport={true}
        canRecognize={false}
        source="https://app.vibeocr/__resource/capture.png"
        session={{ sessionId: "session-a", revision: 0 }}
      />,
    );

    await waitFor(() =>
      expect(screen.getByText(/原图 1600×900/)).toBeInTheDocument(),
    );
    fireEvent.change(screen.getByLabelText("输出宽度"), {
      target: { value: "99999" },
    });
    fireEvent.click(screen.getByRole("button", { name: "应用尺寸" }));
    expect(screen.getByText(/输出尺寸超出上限/)).toBeInTheDocument();
    expect(actions.run).not.toHaveBeenCalled();
    unmount();
  });

  it("rejects stale file-session exports after format or geometry changes", async () => {
    // jsdom 无 2d 上下文/图片解码：用最小 fake 驱动真实导出→上传路径；
    // toBlob 按请求类型返回对应签名，模拟真实编码器行为。
    class FakeImage {
      readonly naturalWidth = 1600;
      readonly naturalHeight = 900;
      decoding = "";
      src = "";
      onload: (() => void) | null = null;

      constructor() {
        setTimeout(() => this.onload?.(), 0);
      }
    }
    vi.stubGlobal("Image", FakeImage);
    const fakeContext = () =>
      new Proxy<Record<string | symbol, unknown>>(
        {},
        {
          get: (target, property) =>
            property in target ? target[property] : () => undefined,
          set: () => true,
        },
      );
    const getContextDescriptor = Object.getOwnPropertyDescriptor(
      HTMLCanvasElement.prototype,
      "getContext",
    )!;
    const toBlobDescriptor = Object.getOwnPropertyDescriptor(
      HTMLCanvasElement.prototype,
      "toBlob",
    );
    Object.defineProperty(HTMLCanvasElement.prototype, "getContext", {
      configurable: true,
      value: vi.fn(() => fakeContext()),
    });
    Object.defineProperty(HTMLCanvasElement.prototype, "toBlob", {
      configurable: true,
      value: (callback: (blob: Blob | null) => void, type?: string) => {
        const jpeg = type === "image/jpeg";
        callback(
          new Blob(
            [
              new Uint8Array(
                jpeg
                  ? [0xff, 0xd8, 0xff, 0xe0, 0, 16, 74, 70]
                  : [137, 80, 78, 71, 13, 10, 26, 10],
              ),
            ],
            { type: jpeg ? "image/jpeg" : "image/png" },
          ),
        );
      },
    });
    const pendingUploads: {
      resolve: (response: Response) => void;
    }[] = [];
    vi.stubGlobal(
      "fetch",
      vi.fn((input: unknown, init?: RequestInit) => {
        if (init?.method === "DELETE") {
          expect(input).toBe("/__annotation/0123456789abcdef0123456789abcdef");
          return Promise.resolve(new Response(null, { status: 204 }));
        }
        return new Promise<Response>((resolve) => {
          pendingUploads.push({ resolve });
        });
      }),
    );
    const okUpload = () =>
      new Response(
        JSON.stringify({
          resourceUri:
            "https://app.vibeocr/__annotation/0123456789abcdef0123456789abcdef",
        }),
        { status: 201, headers: { "Content-Type": "application/json" } },
      );

    const actions = createActions();
    const { unmount } = render(
      <ImageCanvasEditor
        actions={actions}
        canExport={true}
        canRecognize={false}
        source="https://app.vibeocr/__resource/capture.png"
      />,
    );
    try {
      await act(async () => {
        await new Promise((resolve) => setTimeout(resolve, 1));
      });

      // 阶段一：上传在途时切换输出格式，旧 PNG 不得贴新设置发出。
      await act(async () => {
        fireEvent.click(screen.getByRole("button", { name: "复制标注图" }));
        await Promise.resolve();
      });
      expect(vi.mocked(fetch)).toHaveBeenCalledTimes(1);
      await act(async () => {
        fireEvent.change(screen.getByLabelText("输出格式"), {
          target: { value: "image/jpeg" },
        });
        pendingUploads[0]!.resolve(okUpload());
        await new Promise((resolve) => setTimeout(resolve, 1));
      });
      expect(actions.run).not.toHaveBeenCalledWith(
        expect.objectContaining({ type: "recognition.copyAnnotatedImage" }),
      );
      await waitFor(() =>
        expect(
          screen.getByText(/导出期间内容或会话已变化，本次未发送/),
        ).toBeVisible(),
      );

      // 阶段二：几何编辑（无会话）同样拒绝迟到导出。
      await act(async () => {
        await clickToolbarMenuItem("输出操作", "保存标注图");
      });
      await waitFor(() => expect(pendingUploads.length).toBe(2));
      fireEvent.click(screen.getByRole("button", { name: "矩形" }));
      const canvas = screen.getByLabelText("图片检查画布");
      fireEvent.pointerDown(canvas, {
        pointerId: 1,
        clientX: 100,
        clientY: 100,
      });
      fireEvent.pointerUp(canvas, {
        pointerId: 1,
        clientX: 400,
        clientY: 300,
      });
      await act(async () => {
        pendingUploads[1]!.resolve(okUpload());
        await new Promise((resolve) => setTimeout(resolve, 1));
      });
      expect(actions.run).not.toHaveBeenCalledWith(
        expect.objectContaining({ type: "recognition.saveAnnotatedImage" }),
      );

      // 无变更的干净重试可以发出。
      await act(async () => {
        await clickToolbarMenuItem("输出操作", "保存标注图");
      });
      await waitFor(() => expect(pendingUploads.length).toBe(3));
      await act(async () => {
        pendingUploads[2]!.resolve(okUpload());
        await new Promise((resolve) => setTimeout(resolve, 1));
      });
      expect(actions.run).toHaveBeenCalledWith({
        type: "recognition.saveAnnotatedImage",
        resourceUri:
          "https://app.vibeocr/__annotation/0123456789abcdef0123456789abcdef",
      });
      unmount();
    } finally {
      Object.defineProperty(
        HTMLCanvasElement.prototype,
        "getContext",
        getContextDescriptor,
      );
      if (toBlobDescriptor) {
        Object.defineProperty(
          HTMLCanvasElement.prototype,
          "toBlob",
          toBlobDescriptor,
        );
      }
    }
  });

  it("does not send the exported PNG when the session changes during a delayed upload", async () => {
    // jsdom 无 2d 上下文/图片解码：用最小 fake 驱动真实导出→上传路径。
    class FakeImage {
      readonly naturalWidth = 1600;
      readonly naturalHeight = 900;
      decoding = "";
      src = "";
      onload: (() => void) | null = null;

      constructor() {
        setTimeout(() => this.onload?.(), 0);
      }
    }
    vi.stubGlobal("Image", FakeImage);
    const fakeContext = () =>
      new Proxy<Record<string | symbol, unknown>>(
        {},
        {
          get: (target, property) =>
            property in target ? target[property] : () => undefined,
          set: () => true,
        },
      );
    const getContextDescriptor = Object.getOwnPropertyDescriptor(
      HTMLCanvasElement.prototype,
      "getContext",
    )!;
    const toBlobDescriptor = Object.getOwnPropertyDescriptor(
      HTMLCanvasElement.prototype,
      "toBlob",
    );
    Object.defineProperty(HTMLCanvasElement.prototype, "getContext", {
      configurable: true,
      value: vi.fn(() => fakeContext()),
    });
    Object.defineProperty(HTMLCanvasElement.prototype, "toBlob", {
      configurable: true,
      value: (callback: (blob: Blob | null) => void) =>
        callback(
          new Blob([new Uint8Array([137, 80, 78, 71, 13, 10, 26, 10])], {
            type: "image/png",
          }),
        ),
    });
    let releaseUpload!: (response: Response) => void;
    const uploadGate = new Promise<Response>((resolve) => {
      releaseUpload = resolve;
    });
    vi.stubGlobal(
      "fetch",
      vi.fn((input: unknown, init?: RequestInit) => {
        if (init?.method === "DELETE") {
          expect(input).toBe("/__annotation/0123456789abcdef0123456789abcdef");
          return Promise.resolve(new Response(null, { status: 204 }));
        }
        return uploadGate;
      }),
    );

    const actions = createActions();
    const { rerender, unmount } = render(
      <ImageCanvasEditor
        actions={actions}
        canExport={true}
        canRecognize={false}
        source="https://app.vibeocr/__resource/capture.png"
        session={{ sessionId: "session-a", revision: 0 }}
      />,
    );
    try {
      // 等 fake 解码完成，imageRef 就绪后开始导出。
      await act(async () => {
        await new Promise((resolve) => setTimeout(resolve, 1));
      });
      await act(async () => {
        fireEvent.click(screen.getByRole("button", { name: "复制标注图" }));
        await Promise.resolve();
      });
      expect(vi.mocked(fetch)).toHaveBeenCalled();

      // 上传在途时换图/换会话：旧 PNG 不得贴上新会话发出。
      rerender(
        <ImageCanvasEditor
          actions={actions}
          canExport={true}
          canRecognize={false}
          source="https://app.vibeocr/__resource/capture-2.png"
          session={{ sessionId: "session-b", revision: 0 }}
        />,
      );
      await act(async () => {
        releaseUpload(
          new Response(
            JSON.stringify({
              resourceUri:
                "https://app.vibeocr/__annotation/0123456789abcdef0123456789abcdef",
            }),
            { status: 201, headers: { "Content-Type": "application/json" } },
          ),
        );
        await new Promise((resolve) => setTimeout(resolve, 1));
      });

      expect(actions.run).not.toHaveBeenCalledWith(
        expect.objectContaining({
          type: "recognition.copyScreenshotImage",
        }),
      );
      expect(actions.run).not.toHaveBeenCalledWith(
        expect.objectContaining({
          type: "recognition.copyAnnotatedImage",
        }),
      );
      await waitFor(() =>
        expect(
          screen.getByText(/导出期间内容或会话已变化，本次未发送/),
        ).toBeVisible(),
      );
      unmount();
    } finally {
      Object.defineProperty(
        HTMLCanvasElement.prototype,
        "getContext",
        getContextDescriptor,
      );
      if (toBlobDescriptor) {
        Object.defineProperty(
          HTMLCanvasElement.prototype,
          "toBlob",
          toBlobDescriptor,
        );
      }
    }
  });
});
