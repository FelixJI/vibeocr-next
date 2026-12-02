import {
  cleanup,
  fireEvent,
  render,
  screen,
  waitFor,
  within,
} from "@testing-library/react";
import {
  expectToolbarToolAvailable,
  openToolbarMenu,
} from "../test/toolSelection";
import { afterEach, describe, expect, it, vi } from "vitest";

import type { AppActions, AppViewState } from "../app/types";
import { ImageEditPage, RecognitionPage } from "./Pages";

afterEach(() => {
  cleanup();
  window.location.hash = "";
  vi.restoreAllMocks();
});

function actions(): AppActions & { run: ReturnType<typeof vi.fn> } {
  return {
    run: vi.fn().mockResolvedValue(true),
    navigate: vi.fn(),
    setTheme: vi.fn(),
  };
}

function viewState(
  features: Record<string, unknown>,
  capabilities: readonly string[],
): AppViewState {
  return {
    connected: true,
    revision: 1,
    route: "imageEdit",
    theme: "light",
    capabilities,
    features,
    runtimeLabel: "原生宿主已连接",
  };
}

const recognitionWithResult = {
  input: {
    url: "https://app.vibeocr/__resource/capture.png",
    mediaType: "image/png",
    byteLength: 2048,
  },
  result: {
    url: "https://app.vibeocr/__resource/result.txt",
    mediaType: "text/plain",
    byteLength: 32,
  },
  structuredResult: {
    url: "https://app.vibeocr/__resource/result.json",
    mediaType: "application/json",
    byteLength: 64,
  },
  screenshotSession: {
    sessionId: "session-a",
    revision: 0,
    textSelectionRequested: false,
    sceneEditing: false,
  },
};

// 宿主分离后的独立编辑状态：ImageEditPage 只读 imageEdit feature。
const imageEditWithInput = {
  input: {
    url: "https://app.vibeocr/__resource/edit-capture.png",
    mediaType: "image/png",
    byteLength: 1024,
  },
  screenshotSession: {
    sessionId: "edit-a",
    revision: 0,
    textSelectionRequested: false,
    sceneEditing: false,
  },
};

const editorCapabilities = [
  "recognition.annotation",
  "recognition.screenshotSession",
  "recognition.file",
  "recognition.clipboard",
];

describe("retained screenshot recognition actions", () => {
  it.each(["imageEdit", "recognition"] as const)(
    "%s enables both actions from the host's two-entry projection",
    async (featureName) => {
      window.location.hash = `#/${featureName}`;
      const Page =
        featureName === "imageEdit" ? ImageEditPage : RecognitionPage;
      render(
        <Page
          actions={actions()}
          viewState={viewState(
            {
              [featureName]: {
                ...(featureName === "imageEdit"
                  ? imageEditWithInput
                  : recognitionWithResult),
                recognitionModes: [
                  {
                    modeId: "paddle_text",
                    displayName: "文字识别",
                    availability: "ready",
                  },
                  {
                    modeId: "paddle_table",
                    displayName: "表格识别",
                    availability: "ready",
                  },
                ],
              },
            },
            editorCapabilities,
          )}
        />,
      );
      expect(screen.getByRole("button", { name: "识别文字" })).toBeEnabled();
      expect(
        within(await openToolbarMenu("识别模式")).getByRole("menuitem", {
          name: "表格识别",
        }),
      ).not.toHaveAttribute("aria-disabled", "true");
      expect(screen.queryByRole("button", { name: "公式识别" })).toBeNull();
    },
  );
});

describe("ImageEditPage result isolation", () => {
  it("renders the edit canvas from the imageEdit feature without projecting a shared recognition result", async () => {
    // 独立状态接线：编辑页输入来自 imageEdit feature；共享 recognition
    // 的旧结果绝不投影到纯编辑页（AC1 回归 + 状态分离契约）。
    window.location.hash = "#/imageEdit";
    const fetchMock = vi.fn();
    vi.stubGlobal("fetch", fetchMock);
    const { unmount } = render(
      <ImageEditPage
        actions={actions()}
        viewState={viewState(
          { recognition: recognitionWithResult, imageEdit: imageEditWithInput },
          editorCapabilities,
        )}
      />,
    );
    expect(
      screen.getByRole("heading", { name: "图片编辑" }),
    ).toBeInTheDocument();
    expect(screen.getByLabelText("图片检查画布")).toBeInTheDocument();
    expect(screen.queryByRole("region", { name: "识别结果" })).toBeNull();
    expect(screen.queryByText("正在读取结果…")).toBeNull();
    expect(fetchMock).not.toHaveBeenCalled();
    unmount();
    vi.unstubAllGlobals();
  });

  it("keeps the single recognition page as the result host", async () => {
    // 对照：识别承载面仍渲染结果面板（由 RecognitionPage 负责）。
    vi.stubGlobal("fetch", vi.fn().mockResolvedValue(new Response("识别文本")));
    const { unmount } = render(
      <RecognitionPage
        actions={actions()}
        viewState={viewState({ recognition: recognitionWithResult }, [
          "recognition.annotation",
          "recognition.results",
        ])}
      />,
    );
    expect(
      screen.getByRole("region", { name: "识别结果" }),
    ).toBeInTheDocument();
    unmount();
    vi.unstubAllGlobals();
  });
});

describe("ImageEditPage keeps the full tool palette", () => {
  it("still offers the complete annotation tool set", async () => {
    window.location.hash = "#/imageEdit";
    const { unmount } = render(
      <ImageEditPage
        actions={actions()}
        viewState={viewState(
          { imageEdit: imageEditWithInput },
          editorCapabilities,
        )}
      />,
    );
    // 完整图片编辑页面保留原工具：绘制/遮盖/裁剪等全部可用。
    for (const tool of [
      "选择",
      "手形",
      "矩形",
      "椭圆",
      "箭头",
      "文字",
      "马赛克",
      "模糊",
      "画笔",
      "荧光笔",
      "序号",
      "屏蔽",
      "裁剪",
      "去水印",
    ]) {
      // 家族分组成员（椭圆/箭头/模糊/荧光笔/序号/屏蔽）经族内菜单可达。
      await expectToolbarToolAvailable(tool);
    }
    unmount();
  });
});

describe("editor command scope wiring", () => {
  it("sends imageEdit-scoped editor commands from the dedicated edit page", async () => {
    // 宿主约定：非 scene 图片编辑页读 imageEdit feature，编辑器会话命令
    // 全部改发 imageEdit.*（与 recognition 同形命令）。
    window.location.hash = "#/imageEdit";
    const run = vi.fn().mockResolvedValue(true);
    const { unmount } = render(
      <ImageEditPage
        actions={{ run, navigate: vi.fn(), setTheme: vi.fn() }}
        viewState={viewState(
          { imageEdit: imageEditWithInput },
          editorCapabilities,
        )}
      />,
    );
    fireEvent.click(screen.getByRole("button", { name: "旋转 90°" }));
    await waitFor(() =>
      expect(run).toHaveBeenCalledWith({
        type: "imageEdit.notifyScreenshotRevision",
        sessionId: "edit-a",
        revision: 1,
      }),
    );
    unmount();
  });

  it("keeps recognition-scoped state and commands for the scene editor", async () => {
    // scene（#/imageEdit?scene=1）仍由 recognition feature 承载并发
    // recognition.* 命令（宿主命令约定）。
    window.location.hash = "#/imageEdit?scene=1";
    const run = vi.fn().mockResolvedValue(true);
    const { unmount } = render(
      <ImageEditPage
        actions={{ run, navigate: vi.fn(), setTheme: vi.fn() }}
        viewState={viewState(
          {
            recognition: {
              ...recognitionWithResult,
              screenshotSession: {
                sessionId: "session-a",
                revision: 0,
                textSelectionRequested: false,
                sceneEditing: true,
              },
            },
          },
          editorCapabilities,
        )}
      />,
    );
    expect(screen.getByLabelText("图片检查画布")).toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: "旋转 90°" }));
    await waitFor(() =>
      expect(run).toHaveBeenCalledWith({
        type: "recognition.notifyScreenshotRevision",
        sessionId: "session-a",
        revision: 1,
      }),
    );
    unmount();
  });
});

describe("RecognitionPage lean editor", () => {
  it("keeps only the inpaint, rotate and exclude processing tools", async () => {
    // 用户项2：单次识别只保留去水印、旋转、屏蔽三类图片处理工具；
    // 其余绘制/遮盖/裁剪工具不进入识别面（选择/取字是必要的交互与
    // 结果复制入口，不是图片处理工具）。
    const { unmount } = render(
      <RecognitionPage
        actions={actions()}
        viewState={viewState({ recognition: recognitionWithResult }, [
          ...editorCapabilities,
          "recognition.results",
        ])}
      />,
    );
    expect(screen.getByRole("button", { name: "去水印" })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "屏蔽" })).toBeInTheDocument();
    expect(
      screen.getByRole("button", { name: "旋转 90°" }),
    ).toBeInTheDocument();
    for (const hidden of [
      "手形",
      "矩形",
      "椭圆",
      "箭头",
      "文字",
      "马赛克",
      "模糊",
      "画笔",
      "荧光笔",
      "序号",
      "裁剪",
    ]) {
      expect(
        screen.queryByRole("button", { name: hidden }),
        `工具 ${hidden} 不应出现在单次识别面`,
      ).toBeNull();
    }
    // 输出变换控件（格式/等比输出缩放/尺寸/大小检查）不进入识别面；
    // 识别/复制/保存默认原始 PNG。
    expect(screen.queryByRole("combobox", { name: "输出格式" })).toBeNull();
    expect(screen.queryByRole("combobox", { name: "等比缩放" })).toBeNull();
    expect(screen.queryByLabelText("输出宽度")).toBeNull();
    expect(screen.queryByRole("button", { name: "检查文件大小" })).toBeNull();
    // 必要的识别面功能保留：显示缩放（不改像素）与显式识别入口。
    expect(screen.getByLabelText("显示缩放")).toBeInTheDocument();
    // #270：独立公式识别已退役，不再提供公式入口。
    expect(screen.getByRole("button", { name: "识别文字" })).toBeDisabled();
    expect(
      within(await openToolbarMenu("识别模式")).getByRole("menuitem", {
        name: "表格识别",
      }),
    ).toHaveAttribute("aria-disabled", "true");
    expect(screen.queryByRole("button", { name: "公式识别" })).toBeNull();
    expect(screen.getByText(/识别目录未就绪/)).toBeInTheDocument();
    unmount();
  });

  it("lays the editor out to fill the image panel in edit mode", () => {
    // #378-8：编辑图片态不再用 69vh 画布 + 多行 chrome（竖图会出滚动条），
    // 编辑器填满面板剩余高度，帮助入口与显示缩放合并为一行。
    const { unmount } = render(
      <RecognitionPage
        actions={actions()}
        viewState={viewState({ recognition: recognitionWithResult }, [
          ...editorCapabilities,
          "recognition.results",
        ])}
      />,
    );
    // 默认校对模式；切到「编辑图片」后编辑器以填充布局展示。
    fireEvent.click(screen.getByRole("button", { name: "编辑图片" }));
    const stage = screen.getByLabelText("图片视口");
    const editor = stage.closest(".canvas-editor")!;
    expect(editor).toHaveClass("is-recognition-edit");
    expect(editor).not.toHaveClass("is-proofreading");
    // 帮助与显示缩放同在 meta 行：普通编辑页透传为独立行，识别态合并。
    const metaRow = screen
      .getByLabelText("显示缩放")
      .closest(".editor-meta-row");
    expect(metaRow).not.toBeNull();
    expect(
      editor.querySelector(".editor-help")!.closest(".editor-meta-row"),
    ).toBe(metaRow);
    // 图片视口声明画布宽高比（默认 900×600 → 1.5）与缩放变量，供按剩余高度
    // 等比适配；缩放初值仍为 1（e2e 契约）。
    expect(stage.style.getPropertyValue("--canvas-aspect")).toBe("1.5");
    expect(stage.style.getPropertyValue("--editor-zoom")).toBe("1");
    unmount();
  });

  it("dispatches recognition-scoped edit entry commands", async () => {
    // 移除单次识别对 imageEdit.selectImage/readClipboard 的耦合：
    // 编辑入口改发 recognition scope 专用命令（宿主命令约定分离）。
    const run = vi.fn().mockResolvedValue(true);
    const { unmount } = render(
      <RecognitionPage
        actions={{ run, navigate: vi.fn(), setTheme: vi.fn() }}
        viewState={viewState({ recognition: recognitionWithResult }, [
          ...editorCapabilities,
          "recognition.results",
        ])}
      />,
    );
    // 编辑导入收纳在图片面板的“编辑导入”菜单：展开后触发同一命令。
    fireEvent.click(screen.getByRole("button", { name: "编辑导入" }));
    fireEvent.click(screen.getByRole("menuitem", { name: "选图编辑" }));
    expect(run).toHaveBeenCalledWith({
      type: "recognition.openImageForEdit",
    });
    fireEvent.click(screen.getByRole("button", { name: "编辑导入" }));
    fireEvent.click(screen.getByRole("menuitem", { name: "粘贴编辑" }));
    expect(run).toHaveBeenCalledWith({
      type: "recognition.pasteImageForEdit",
    });
    // 不再向 imageEdit scope 发送旧命令。
    expect(
      run.mock.calls.filter(
        (call) =>
          typeof (call[0] as { type?: string }).type === "string" &&
          (call[0] as { type: string }).type.startsWith("imageEdit."),
      ),
    ).toHaveLength(0);
    unmount();
  });
});

describe("Windows document commands (Ctrl+O / Ctrl+C)", () => {
  function focusDocument(focused: boolean) {
    Object.defineProperty(document, "hasFocus", {
      configurable: true,
      value: () => focused,
    });
  }
  const shortcut = (key: string, init: Record<string, unknown> = {}) =>
    fireEvent.keyDown(window, { key, ctrlKey: true, bubbles: true, ...init });

  afterEach(() => {
    delete (document as { hasFocus?: () => boolean }).hasFocus;
    document.getSelection()?.removeAllRanges();
  });

  it("imageEdit opens an image with the same entry and skips the capture scene window", async () => {
    focusDocument(true);
    const run = vi.fn().mockResolvedValue(true);
    const actions = { run, navigate: vi.fn(), setTheme: vi.fn() };
    const { unmount } = render(
      <ImageEditPage
        viewState={viewState(
          { imageEdit: imageEditWithInput },
          editorCapabilities,
        )}
        actions={actions}
      />,
    );
    shortcut("o");
    expect(run).toHaveBeenLastCalledWith({ type: "imageEdit.selectImage" });
    unmount();

    // scene=1 截图现场窗由编辑器会话命令承载，不接收文档级打开。
    window.location.hash = "#/imageEdit?scene=1";
    const sceneRun = vi.fn().mockResolvedValue(true);
    const sceneView = render(
      <ImageEditPage
        viewState={viewState(
          { imageEdit: imageEditWithInput },
          editorCapabilities,
        )}
        actions={{ run: sceneRun, navigate: vi.fn(), setTheme: vi.fn() }}
      />,
    );
    shortcut("o");
    expect(sceneRun).not.toHaveBeenCalled();
    sceneView.unmount();
  });

  it("recognition Ctrl+C yields when no result exists (copy toolbar mirror)", async () => {
    // 回归：旧代码只看 capability，无结果时 Ctrl+C 仍发 recognition.copy，
    // 宿主端无果可复制只能走异常恢复；镜像工具栏渲染条件后不再接管。
    focusDocument(true);
    const run = vi.fn().mockResolvedValue(true);
    const view = render(
      <RecognitionPage
        viewState={viewState({ recognition: {} }, [
          ...editorCapabilities,
          "recognition.results",
        ])}
        actions={{ run, navigate: vi.fn(), setTheme: vi.fn() }}
      />,
    );
    shortcut("c");
    expect(run).not.toHaveBeenCalledWith(
      expect.objectContaining({ type: "recognition.copy" }),
    );
    // 无结果不影响打开入口。
    shortcut("o");
    expect(run).toHaveBeenLastCalledWith({ type: "recognition.selectImage" });
    view.unmount();
  });

  it("recognition copies text without a selection and yields to real text selections or editable targets", async () => {
    focusDocument(true);
    const run = vi.fn().mockResolvedValue(true);
    const view = render(
      <RecognitionPage
        viewState={viewState({ recognition: recognitionWithResult }, [
          ...editorCapabilities,
          "recognition.results",
        ])}
        actions={{ run, navigate: vi.fn(), setTheme: vi.fn() }}
      />,
    );
    shortcut("o");
    expect(run).toHaveBeenLastCalledWith({ type: "recognition.selectImage" });
    shortcut("c");
    expect(run).toHaveBeenLastCalledWith({
      type: "recognition.copy",
      format: "plain",
    });

    // 结果文本存在可见选择：Ctrl+C 交回原生复制，不发文档命令。
    const selection = document.getSelection();
    const range = document.createRange();
    range.selectNodeContents(screen.getByText("识别结果"));
    selection?.addRange(range);
    run.mockClear();
    shortcut("c");
    expect(run).not.toHaveBeenCalled();

    // 目标本身是输入控件（显示缩放下拉）：同样交回默认行为。
    fireEvent.keyDown(screen.getByLabelText("显示缩放"), {
      key: "c",
      ctrlKey: true,
      bubbles: true,
    });
    expect(run).not.toHaveBeenCalled();
    view.unmount();
  });
});
