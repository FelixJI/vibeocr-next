import {
  act,
  cleanup,
  fireEvent,
  render,
  screen,
  waitFor,
  within,
} from "@testing-library/react";
import {
  activateToolbarTool,
  clickToolbarMenuItem,
  openToolbarMenu,
  expectToolbarToolAvailable,
} from "../test/toolSelection";
import { afterEach, describe, expect, it, vi } from "vitest";

import type { AppActions } from "../app/types";
import type { CaptureScene } from "../bridge/captureScene";
import { ImageCanvasEditor } from "./ImageCanvasEditor";
import { DEFAULT_EDITOR_PREFERENCES } from "./editorPreferences";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

const scene: CaptureScene = {
  surfaceId: "surface",
  captureSessionId: "capture",
  inputUrl: "https://app.vibeocr/__resource/screenshot.bmp",
  inputRevision: 0,
  documentGeneration: 1,
  bootstrapGeneration: 1,
  initialTool: "select",
  x: 400,
  y: 200,
  width: 900,
  height: 400,
  desktopWidth: 2560,
  desktopHeight: 1440,
};

function createActions(): AppActions & { run: ReturnType<typeof vi.fn> } {
  return {
    run: vi.fn().mockResolvedValue(true),
    navigate: vi.fn(),
    setTheme: vi.fn(),
  };
}

/** 现场导出冒烟所需的最小画布/图像桩（与 interaction 测试同构）。 */
function stubCanvasStack() {
  Object.defineProperty(HTMLCanvasElement.prototype, "getContext", {
    configurable: true,
    value(this: HTMLCanvasElement) {
      const handler: ProxyHandler<object> = {
        // 箭头函数词法捕获方法 this（画布元素），不用局部别名。
        get: (_target, prop) => {
          if (typeof prop !== "string") return undefined;
          if (prop === "canvas") return this;
          if (prop === "getImageData")
            return () => ({ data: new Uint8ClampedArray(4) });
          return () => undefined;
        },
        set: () => true,
      };
      return new Proxy({}, handler) as CanvasRenderingContext2D;
    },
  });
  Object.defineProperty(HTMLCanvasElement.prototype, "toBlob", {
    configurable: true,
    value: (callback: (blob: Blob) => void) =>
      queueMicrotask(() =>
        callback(
          new Blob([new Uint8Array([137, 80, 78, 71, 13, 10, 26, 10])], {
            type: "image/png",
          }),
        ),
      ),
  });
  class FakeImage {
    decoding = "async";
    onload: (() => void) | null = null;
    naturalWidth = 900;
    naturalHeight = 400;
    private assigned = "";
    set src(value: string) {
      this.assigned = value;
      queueMicrotask(() => this.onload?.());
    }
    get src() {
      return this.assigned;
    }
  }
  vi.stubGlobal("Image", FakeImage);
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
}

describe("截图现场主排（全部工具+操作）与属性下排", () => {
  it.each([undefined, scene])(
    "常用预设保存收入输出菜单，属性行与输出设置不承载（现场=%s）",
    async (captureScene) => {
      const props = {
        actions: createActions(),
        canExport: true,
        canRecognize: true,
        source: "https://app.vibeocr/__resource/screenshot.bmp",
        captureScene,
        session: { sessionId: "capture", revision: 0 },
        showAutoTextPreference: false,
        editorSettings: { imageOutputDirectory: "C:/authorized-output" },
      };
      const { rerender } = render(<ImageCanvasEditor {...props} />);
      const mainRow = screen.getByRole("toolbar", { name: "图片编辑工具" });
      const main = within(mainRow);
      expect(main.getByRole("button", { name: "输出操作" })).toBeEnabled();
      const outputMenu = await openToolbarMenu("输出操作");
      const savePreset = within(outputMenu).getByRole("menuitem", {
        name: "按常用预设保存",
      });
      expect(savePreset).not.toHaveAttribute("aria-disabled", "true");
      const outputRow = document.querySelector(
        '.editor-output-settings [role="toolbar"]',
      );
      // 截图现场不渲染输出设置面板（参数在输出菜单）；普通编辑页保留
      // 面板，任一情形“按常用预设保存”都不落在面板或属性行。
      if (captureScene) {
        expect(outputRow).toBeNull();
        expect(screen.queryByLabelText("输出设置")).not.toBeInTheDocument();
      } else {
        expect(outputRow).not.toBeNull();
      }
      fireEvent.click(main.getByRole("button", { name: "矩形" }));
      const properties = within(
        screen.getByRole("toolbar", { name: "当前工具设置" }),
      );
      expect(
        properties.queryByRole("button", {
          name: "按常用预设保存",
        }),
      ).toBeNull();
      rerender(<ImageCanvasEditor {...props} canExport={false} />);
      const disabledMenu = await openToolbarMenu("输出操作");
      expect(
        within(disabledMenu).getByRole("menuitem", {
          name: "按常用预设保存",
        }),
      ).toHaveAttribute("aria-disabled", "true");
    },
  );

  it("pinEdit 预设保存发送会话绑定的 pinEdit 命令，不误落其他通道", async () => {
    stubCanvasStack();
    const actions = createActions();
    render(
      <ImageCanvasEditor
        actions={actions}
        canExport
        canRecognize
        commandScope="pinEdit"
        pinSnapshotApply
        source="https://app.vibeocr/__resource/screenshot.bmp"
        session={{ sessionId: "pin-session", revision: 4 }}
        showAutoTextPreference={false}
        editorSettings={{ imageOutputDirectory: "C:/authorized-output" }}
      />,
    );
    await waitFor(() =>
      expect(screen.getByText(/原图 900×400/)).toBeInTheDocument(),
    );
    await clickToolbarMenuItem("输出操作", "按常用预设保存");
    // pinEdit 通道必须携带当前会话/修订；宿主对缺失绑定 fail closed。
    await waitFor(() =>
      expect(actions.run).toHaveBeenCalledWith(
        expect.objectContaining({
          type: "pinEdit.savePresetImage",
          sessionId: "pin-session",
          revision: 4,
        }),
      ),
    );
    expect(
      actions.run.mock.calls.some(
        ([action]) =>
          action.type === "recognition.savePresetImage" ||
          action.type === "imageEdit.savePresetImage",
      ),
    ).toBe(false);
  });

  it("pinEdit 上下文取字快捷键不激活被过滤工具，其余隐藏工具仍可发现", async () => {
    render(
      <ImageCanvasEditor
        actions={createActions()}
        canExport
        canRecognize
        commandScope="pinEdit"
        pinSnapshotApply
        source="https://app.vibeocr/__resource/screenshot.bmp"
        session={{ sessionId: "pin-session", revision: 0 }}
        showAutoTextPreference={false}
        editorSettings={{
          editorPreferences: {
            ...DEFAULT_EDITOR_PREFERENCES,
            hidden: ["pen"],
            shortcuts: { textSelect: "t", pen: "p" },
          },
        }}
      />,
    );
    const mainRow = screen.getByRole("toolbar", { name: "图片编辑工具" });
    const rectangle = within(mainRow).getByRole("button", {
      name: "矩形",
    });
    fireEvent.click(rectangle);
    expect(rectangle.getAttribute("aria-pressed")).toBe("true");
    const editor = document.querySelector(".canvas-editor")!;
    // 自定义取字快捷键在 pinEdit 上下文被按钮同源过滤拦下，工具不切换。
    fireEvent.keyDown(editor, { key: "t" });
    expect(rectangle.getAttribute("aria-pressed")).toBe("true");
    // 隐藏菜单同样不提供取字，但被隐藏的画笔仍可发现。
    fireEvent.click(within(mainRow).getByRole("button", { name: "更多操作" }));
    const menu = await screen.findByRole("menu");
    expect(within(menu).queryByRole("menuitem", { name: "取字" })).toBeNull();
    expect(
      within(menu).getByRole("menuitem", { name: "画笔" }),
    ).toBeInTheDocument();
  });

  it("截图现场裁剪快捷键不激活被过滤的裁剪工具", async () => {
    render(
      <ImageCanvasEditor
        actions={createActions()}
        canExport
        canRecognize
        source="https://app.vibeocr/__resource/screenshot.bmp"
        captureScene={scene}
        session={{ sessionId: "capture", revision: 0 }}
        showAutoTextPreference={false}
        editorSettings={{
          editorPreferences: {
            ...DEFAULT_EDITOR_PREFERENCES,
            shortcuts: { crop: "c" },
          },
        }}
      />,
    );
    const mainRow = screen.getByRole("toolbar", { name: "图片编辑工具" });
    const main = within(mainRow);
    expect(main.queryByRole("button", { name: "裁剪" })).toBeNull();
    const rectangle = main.getByRole("button", { name: "矩形" });
    fireEvent.click(rectangle);
    expect(rectangle.getAttribute("aria-pressed")).toBe("true");
    const editor = document.querySelector(".canvas-editor")!;
    fireEvent.keyDown(editor, { key: "c" });
    expect(rectangle.getAttribute("aria-pressed")).toBe("true");
  });

  it("正常上下文隐藏工具仍可经快捷键激活（快捷键机制对照）", async () => {
    render(
      <ImageCanvasEditor
        actions={createActions()}
        canExport
        canRecognize
        source="https://app.vibeocr/__resource/screenshot.bmp"
        session={{ sessionId: "capture", revision: 0 }}
        showAutoTextPreference={false}
        editorSettings={{
          editorPreferences: {
            ...DEFAULT_EDITOR_PREFERENCES,
            hidden: ["pen"],
            shortcuts: { pen: "p" },
          },
        }}
      />,
    );
    const mainRow = screen.getByRole("toolbar", { name: "图片编辑工具" });
    const rectangle = within(mainRow).getByRole("button", {
      name: "矩形",
    });
    fireEvent.click(rectangle);
    expect(rectangle.getAttribute("aria-pressed")).toBe("true");
    const editor = document.querySelector(".canvas-editor")!;
    fireEvent.keyDown(editor, { key: "p" });
    expect(rectangle.getAttribute("aria-pressed")).toBe("false");
    // 隐藏工具激活后其属性仍可达，证明“仍可发现”语义未被快捷键破坏。
    expect(screen.getByLabelText("线条宽度")).toBeInTheDocument();
  });

  it("超预算排版保存工程被拒且原工作保留", async () => {
    // F239-R3-05：保存路径与恢复同一 compositionLayout 预算；拒绝时
    // 不上传贡献、排版/编辑保留可撤销。
    stubCanvasStack();
    vi.stubGlobal(
      "Image",
      class BigImage {
        decoding = "async";
        onload: (() => void) | null = null;
        naturalWidth = 20000;
        naturalHeight = 100;
        private assigned = "";
        set src(value: string) {
          this.assigned = value;
          queueMicrotask(() => this.onload?.());
        }
        get src() {
          return this.assigned;
        }
      },
    );
    const fetchCalls: string[] = [];
    vi.stubGlobal(
      "fetch",
      vi.fn().mockImplementation((input: RequestInfo | URL) => {
        fetchCalls.push(String(input));
        return Promise.resolve(
          new Response(
            JSON.stringify({
              resourceUri:
                "https://app.vibeocr/__annotation/0123456789abcdef0123456789abcdef",
            }),
            { status: 201, headers: { "Content-Type": "application/json" } },
          ),
        );
      }),
    );
    render(
      <ImageCanvasEditor
        actions={createActions()}
        canExport
        canRecognize
        source="https://app.vibeocr/__resource/big.png"
        session={{ sessionId: "capture", revision: 0 }}
        showAutoTextPreference={false}
      />,
    );
    await waitFor(() =>
      expect(screen.getByText(/原图 20000×100/)).toBeInTheDocument(),
    );
    const mainRow = screen.getByRole("toolbar", { name: "图片编辑工具" });
    const main = within(mainRow);
    fireEvent.click(main.getByRole("button", { name: "画布排版" }));
    fireEvent.change(screen.getByLabelText("排版边距", { exact: true }), {
      target: { value: "10" },
    });
    await clickToolbarMenuItem("输出操作", "保存工程");
    await waitFor(() =>
      expect(screen.getByText(/工程未保存：排版输出超限/)).toBeInTheDocument(),
    );
    expect(fetchCalls.some((url) => url.includes("/__project"))).toBe(false);
    // 原工作保留：排版面板仍在，可撤销。
    expect(
      screen.getByRole("region", { name: "画布排版属性" }),
    ).toBeInTheDocument();
    expect(main.getByRole("button", { name: "撤销" })).toBeEnabled();
  });

  it("composition-only edits clear and reset in the main row, with undo restoring properties", async () => {
    stubCanvasStack();
    render(
      <ImageCanvasEditor
        actions={createActions()}
        canExport
        canRecognize
        source="https://app.vibeocr/__resource/screenshot.bmp"
        session={{ sessionId: "capture", revision: 0 }}
        showAutoTextPreference={false}
      />,
    );
    const mainRow = screen.getByRole("toolbar", { name: "图片编辑工具" });
    const main = within(mainRow);
    expect(main.getByRole("button", { name: "清除编辑" })).toBeDisabled();
    fireEvent.click(main.getByRole("button", { name: "画布排版" }));
    const panel = within(screen.getByRole("region", { name: "画布排版属性" }));
    expect(panel.queryByRole("button", { name: "重置排版" })).toBeNull();
    const reset = main.getByRole("button", { name: "重置排版" });
    expect(reset.closest(".editor-toolbar-main")).toBe(mainRow);
    expect(reset).toBeDisabled();
    fireEvent.change(screen.getByLabelText("排版边距"), {
      target: { value: "10" },
    });
    expect(main.getByRole("button", { name: "清除编辑" })).toBeEnabled();
    expect(reset).toBeEnabled();
    fireEvent.click(main.getByRole("button", { name: "清除编辑" }));
    expect(screen.getByLabelText("排版边距")).toHaveValue(0);
    expect(reset).toBeDisabled();
    fireEvent.click(main.getByRole("button", { name: "撤销" }));
    expect(screen.getByLabelText("排版边距")).toHaveValue(10);
    fireEvent.click(reset);
    expect(screen.getByLabelText("排版边距")).toHaveValue(0);
    fireEvent.click(main.getByRole("button", { name: "撤销" }));
    expect(screen.getByLabelText("排版边距")).toHaveValue(10);
    await act(async () => {});
  });

  it("new tools respect custom order, hidden menu and local shortcuts", async () => {
    render(
      <ImageCanvasEditor
        actions={createActions()}
        canExport
        canRecognize
        source="https://app.vibeocr/__resource/screenshot.bmp"
        editorSettings={{
          editorPreferences: {
            ...DEFAULT_EDITOR_PREFERENCES,
            order: [
              "magnifier",
              ...DEFAULT_EDITOR_PREFERENCES.order.filter(
                (tool) => tool !== "magnifier",
              ),
            ],
            hidden: ["spotlight", "objectEraser"],
            shortcuts: { spotlight: "s", magnifier: "m", objectEraser: "e" },
          },
        }}
      />,
    );
    const mainRow = screen.getByRole("toolbar", { name: "图片编辑工具" });
    const main = within(mainRow);
    expect(main.getAllByRole("button")[0]).toHaveAccessibleName("放大镜");
    expect(main.queryByRole("button", { name: "聚光灯" })).toBeNull();
    expect(main.queryByRole("button", { name: "橡皮擦" })).toBeNull();
    fireEvent.keyDown(mainRow, { key: "m" });
    expect(main.getByRole("button", { name: "放大镜" })).toHaveAttribute(
      "aria-pressed",
      "true",
    );
    fireEvent.keyDown(mainRow, { key: "s" });
    expect(screen.getByLabelText("聚光灯暗度")).toBeInTheDocument();
    fireEvent.keyDown(mainRow, { key: "e" });
    expect(screen.getByText(/拖动擦除命中的未锁定对象/)).toBeInTheDocument();
    fireEvent.click(main.getByRole("button", { name: "更多操作" }));
    expect(
      screen.getByRole("menuitem", { name: "聚光灯" }),
    ).toBeInTheDocument();
    expect(
      screen.getByRole("menuitem", { name: "橡皮擦" }),
    ).toBeInTheDocument();
  });

  it("主排承载全部工具与操作；下排仅当前工具属性，无属性时收起", async () => {
    const actions = createActions();
    render(
      <ImageCanvasEditor
        actions={actions}
        canExport
        canRecognize
        source="https://app.vibeocr/__resource/screenshot.bmp"
        captureScene={scene}
        session={{ sessionId: "capture", revision: 0 }}
        showAutoTextPreference={false}
      />,
    );
    expect(document.querySelector(".editor-toolbar-stack")).not.toBeNull();
    // 主排（图片编辑工具）：全部工具家族与核心操作同排，不把工具挪去下排；
    // 族主按钮展示当前子工具，其余成员经族内菜单可达。低频动作（旋转/
    // 排版）在现场收进「更多操作」，不占主排宽度（避免横向滚动）。
    const main = within(screen.getByRole("toolbar", { name: "图片编辑工具" }));
    for (const name of [
      "选择",
      "矩形",
      "画笔",
      "文字",
      "马赛克",
      "聚光灯",
      "橡皮擦",
      "去水印",
      "形状工具选项",
      "画笔工具选项",
      "文字工具选项",
      "遮挡工具选项",
      "强调工具选项",
      "修补工具选项",
      "撤销",
      "重做",
      "复制标注图",
      "识别文字",
      "结束会话",
      "更多操作",
    ]) {
      expect(main.getByRole("button", { name })).toBeInTheDocument();
    }
    expect(main.queryByRole("button", { name: "旋转 90°" })).toBeNull();
    expect(main.queryByRole("button", { name: "画布排版" })).toBeNull();
    for (const name of ["椭圆", "箭头", "屏蔽", "遮挡", "放大镜", "重复匹配"]) {
      await expectToolbarToolAvailable(name);
    }
    // 选择工具无属性：下排收起，主排无样式控件。
    expect(screen.queryByRole("toolbar", { name: "当前工具设置" })).toBeNull();
    expect(main.queryByRole("group", { name: "标注颜色" })).toBeNull();
    // 切到矩形：下排只出现颜色/线宽等当前工具属性。
    fireEvent.click(main.getByRole("button", { name: "矩形" }));
    const settings = within(
      screen.getByRole("toolbar", { name: "当前工具设置" }),
    );
    expect(
      settings.getByRole("group", { name: "标注颜色" }),
    ).toBeInTheDocument();
    expect(settings.getByLabelText("线条宽度")).toBeInTheDocument();
    expect(main.queryByLabelText("线条宽度")).toBeNull();
    // 手形无属性：下排整体收起（截图现场手形经「更多操作」进入）。
    fireEvent.click(main.getByRole("button", { name: "更多操作" }));
    fireEvent.click(screen.getByRole("menuitem", { name: "手形" }));
    expect(screen.queryByRole("toolbar", { name: "当前工具设置" })).toBeNull();
    // 去水印：修补操作（预览）在主排且未选区时禁用；掩膜绘制方式属于
    // 当前工具属性，出现在下排而不是主排。
    fireEvent.click(main.getByRole("button", { name: "去水印" }));
    expect(screen.getByRole("button", { name: "预览修补" })).toBeDisabled();
    const inpaintSettings = within(
      screen.getByRole("toolbar", { name: "当前工具设置" }),
    );
    expect(
      inpaintSettings.getByLabelText("修补掩膜绘制方式"),
    ).toBeInTheDocument();
    expect(main.queryByLabelText("修补掩膜绘制方式")).toBeNull();
    // 低频动作经「更多操作」可达：整图旋转、画布排版（勾选项）与重置排版。
    fireEvent.click(main.getByRole("button", { name: "更多操作" }));
    expect(
      screen.getByRole("menuitem", { name: "旋转 90°" }),
    ).toBeInTheDocument();
    expect(screen.queryByRole("menuitem", { name: "重置排版" })).toBeNull();
    fireEvent.click(screen.getByRole("menuitemcheckbox", { name: "画布排版" }));
    expect(
      screen.getByRole("region", { name: "画布排版属性" }),
    ).toBeInTheDocument();
    // 菜单项点击后若菜单未自动关闭（jsdom 事件差异）则保持；已关闭则重新打开。
    if (!screen.queryByRole("menuitemcheckbox", { name: "画布排版" })) {
      fireEvent.click(main.getByRole("button", { name: "更多操作" }));
    }
    expect(
      screen.getByRole("menuitemcheckbox", { name: "画布排版" }),
    ).toHaveAttribute("aria-checked", "true");
    expect(screen.getByRole("menuitem", { name: "重置排版" })).toHaveAttribute(
      "aria-disabled",
      "true",
    );
  });

  it("截图现场主排为纯中文文字（无 SVG 图标）；更多菜单按可用状态收纳低频操作", async () => {
    render(
      <ImageCanvasEditor
        actions={createActions()}
        canExport
        canRecognize
        source="https://app.vibeocr/__resource/screenshot.bmp"
        captureScene={scene}
        session={{ sessionId: "capture", revision: 0 }}
        showAutoTextPreference={false}
      />,
    );
    const main = within(screen.getByRole("toolbar", { name: "图片编辑工具" }));
    // 现场主排按用户要求全部为简短中文文字：不渲染任何 SVG 图标，
    // 可见文字与可访问名一致，不再依赖图标形状区分语义。
    for (const name of [
      "选择",
      "矩形",
      "画笔",
      "撤销",
      "重做",
      "复制标注图",
      "识别文字",
      "结束会话",
      "更多操作",
    ]) {
      const button = main.getByRole("button", { name });
      expect(button.querySelector("svg"), name).toBeNull();
      expect(button.textContent?.trim(), name).toBe(name);
    }
    // 族 ▾ 展开钮同样纯文字（“▾”），不渲染图标；输出/识别菜单触发钮
    // 可见文字带菜单前缀。
    for (const [name, label] of [
      ["形状工具选项", "▾"],
      ["遮挡工具选项", "▾"],
      ["输出操作", "输出 ▾"],
    ] as const) {
      const button = main.getByRole("button", { name });
      expect(button.querySelector("svg"), name).toBeNull();
      expect(button.textContent?.trim(), name).toBe(label);
    }
    // 打开更多菜单：无屏蔽/无编辑时清空屏蔽与清除编辑禁用，屏蔽副本不出现。
    fireEvent.click(main.getByRole("button", { name: "更多操作" }));
    const clearExclusionsItem = screen.getByRole("menuitem", {
      name: "清空屏蔽",
    });
    expect(clearExclusionsItem).toHaveAttribute("aria-disabled", "true");
    expect(screen.getByRole("menuitem", { name: "清除编辑" })).toHaveAttribute(
      "aria-disabled",
      "true",
    );
    expect(screen.queryByRole("menuitem", { name: "复制屏蔽副本" })).toBeNull();
    expect(screen.queryByRole("menuitem", { name: "保存屏蔽副本" })).toBeNull();
    // 现场菜单项同样不渲染图标，仅文字。
    expect(clearExclusionsItem.querySelector("svg")).toBeNull();
    // 再次点击触发器关闭菜单：菜单项从无障碍树移除。
    fireEvent.click(main.getByRole("button", { name: "更多操作" }));
    expect(
      screen.queryByRole("menuitem", { name: "清空屏蔽" }),
    ).not.toBeInTheDocument();
    // 低频动作（整图旋转/画布排版）同样经此菜单可达，菜单项纯文字。
    fireEvent.click(main.getByRole("button", { name: "更多操作" }));
    const rotateItem = screen.getByRole("menuitem", { name: "旋转 90°" });
    expect(rotateItem.querySelector("svg")).toBeNull();
    expect(
      screen.getByRole("menuitemcheckbox", { name: "画布排版" }),
    ).toBeInTheDocument();
  });

  it("屏蔽分支：屏蔽副本收入更多菜单并走会话命令；主排按钮为纯文字标签", async () => {
    stubCanvasStack();
    const actions = createActions();
    const { unmount } = render(
      <ImageCanvasEditor
        actions={actions}
        canExport
        canRecognize
        source="https://app.vibeocr/__resource/screenshot.bmp"
        captureScene={scene}
        session={{
          sessionId: "capture",
          revision: 0,
          excludeBoxes: [{ x: 0, y: 0, width: 100, height: 100 }],
        }}
        showAutoTextPreference={false}
      />,
    );
    await act(async () => {});
    const main = within(screen.getByRole("toolbar", { name: "图片编辑工具" }));
    // 现场主排以文字呈现：可见文字即标签，无 SVG 图标，入口可访问名可达。
    const copyAnnotated = main.getByRole("button", { name: "复制标注图" });
    expect(copyAnnotated.textContent).toBe("复制标注图");
    expect(copyAnnotated.querySelector("svg")).toBeNull();
    fireEvent.click(main.getByRole("button", { name: "更多操作" }));
    // 冻结基准回显屏蔽区后：清空屏蔽可用，屏蔽副本入口出现并可发起命令。
    expect(
      screen.getByRole("menuitem", { name: "清空屏蔽" }),
    ).not.toHaveAttribute("aria-disabled", "true");
    fireEvent.click(screen.getByRole("menuitem", { name: "复制屏蔽副本" }));
    await waitFor(() =>
      expect(actions.run).toHaveBeenCalledWith(
        expect.objectContaining({
          type: "recognition.copyScreenshotImage",
          sessionId: "capture",
        }),
      ),
    );
    await act(async () => {});
    unmount();
  });

  it("默认准备文字层，工具栏不再提供取字工具或自动取字开关", async () => {
    render(
      <ImageCanvasEditor
        actions={createActions()}
        canExport
        canRecognize
        source={scene.inputUrl}
        captureScene={scene}
        session={{ sessionId: "capture", revision: 0 }}
      />,
    );
    expect(screen.queryByRole("button", { name: "取字" })).toBeNull();
    expect(screen.queryByLabelText("自动取字")).toBeNull();
    expect(screen.getByRole("button", { name: "识别文字" })).toBeVisible();
    expect(screen.queryByRole("toolbar", { name: "当前工具设置" })).toBeNull();
  });

  it("本地引擎未就绪时不循环自动提交，显式重试可重新准备同一修订", async () => {
    stubCanvasStack();
    const actions = createActions();
    render(
      <ImageCanvasEditor
        actions={actions}
        canExport
        canRecognize
        source={scene.inputUrl}
        session={{ sessionId: "capture", revision: 0 }}
        textLayer={{
          status: "textlayer.unavailable",
          binding: { sessionId: "capture", revision: 0 },
        }}
      />,
    );
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 450));
    });
    expect(actions.run).not.toHaveBeenCalled();
    fireEvent.click(screen.getByRole("button", { name: "重新准备文字层" }));
    await waitFor(() =>
      expect(actions.run).toHaveBeenCalledWith(
        expect.objectContaining({
          type: "recognition.prepareScreenshotTextLayer",
          revision: 0,
        }),
      ),
    );
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 450));
    });
    expect(
      actions.run.mock.calls.filter(
        ([command]) =>
          command.type === "recognition.prepareScreenshotTextLayer",
      ),
    ).toHaveLength(1);
  });

  it("两排中的所有按钮均有可访问名称（图标按钮不裸露）", async () => {
    render(
      <ImageCanvasEditor
        actions={createActions()}
        canExport
        canRecognize
        source="https://app.vibeocr/__resource/screenshot.bmp"
        captureScene={scene}
        session={{ sessionId: "capture", revision: 0 }}
      />,
    );
    const rows = document.querySelectorAll<HTMLElement>(
      ".editor-toolbar-stack button",
    );
    expect(rows.length).toBeGreaterThan(0);
    for (const button of rows) {
      const name =
        button.getAttribute("aria-label") ?? button.textContent?.trim();
      expect(name, button.outerHTML).toBeTruthy();
    }
  });

  it("取消与导出行为保留：Esc 先退工具再关会话，主排导出走会话命令", async () => {
    stubCanvasStack();
    const actions = createActions();
    const { unmount } = render(
      <ImageCanvasEditor
        actions={actions}
        canExport
        canRecognize
        source="https://app.vibeocr/__resource/screenshot.bmp"
        captureScene={scene}
        session={{ sessionId: "capture", revision: 0 }}
        showAutoTextPreference={false}
      />,
    );
    const main = within(screen.getByRole("toolbar", { name: "图片编辑工具" }));
    // 撤销在空历史上禁用；结束会话仍可直达。
    expect(main.getByRole("button", { name: "撤销" })).toBeDisabled();
    const canvas = screen.getByLabelText("图片检查画布");
    fireEvent.click(main.getByRole("button", { name: "画笔" }));
    fireEvent.keyDown(canvas, { key: "Escape" });
    expect(actions.run).not.toHaveBeenCalled();
    fireEvent.keyDown(canvas, { key: "Escape" });
    expect(actions.run).toHaveBeenCalledWith({
      type: "recognition.closeScreenshotSession",
    });
    // 从主排发起复制：先等图解码，再真实编码 + 会话复制命令（不改导出协议）。
    await act(async () => {});
    fireEvent.click(main.getByRole("button", { name: "复制标注图" }));
    await waitFor(() =>
      expect(actions.run).toHaveBeenCalledWith(
        expect.objectContaining({
          type: "recognition.copyScreenshotImage",
          sessionId: "capture",
        }),
      ),
    );
    await act(async () => {});
    unmount();
  });
});

describe("普通编辑页同构：工具+操作上排、属性下排", () => {
  it("导出操作并入主排，footer 不再承载按钮；属性排按工具收起", async () => {
    render(
      <ImageCanvasEditor
        actions={createActions()}
        canExport
        canRecognize
        source="https://app.vibeocr/__resource/capture.png"
        session={{ sessionId: "s", revision: 0 }}
        showAutoTextPreference={false}
      />,
    );
    // 单一主排工具栏：工具与全部操作同排。
    expect(
      screen.getAllByRole("toolbar", { name: "图片编辑工具" }),
    ).toHaveLength(1);
    const main = within(screen.getByRole("toolbar", { name: "图片编辑工具" }));
    for (const name of [
      "选择",
      "矩形",
      "裁剪",
      "旋转 90°",
      "清空屏蔽",
      "撤销",
      "重做",
      "复制标注图",
      "识别文字",
      "结束会话",
      "清除编辑",
    ]) {
      expect(main.getByRole("button", { name })).toBeInTheDocument();
    }
    expect(
      main.getByRole("button", { name: "复制标注图" }).querySelector("svg"),
    ).not.toBeNull();
    // footer 只承载状态提示，不再有导出按钮。
    expect(document.querySelector(".editor-footer button")).toBeNull();
    // 选择工具无属性：下排收起；切矩形后颜色/线宽出现在属性排。
    expect(screen.queryByRole("toolbar", { name: "当前工具设置" })).toBeNull();
    fireEvent.click(main.getByRole("button", { name: "矩形" }));
    const settings = within(
      screen.getByRole("toolbar", { name: "当前工具设置" }),
    );
    expect(
      settings.getByRole("group", { name: "标注颜色" }),
    ).toBeInTheDocument();
    expect(settings.getByLabelText("线条宽度")).toBeInTheDocument();
    expect(main.queryByLabelText("线条宽度")).toBeNull();
    // 普通页保留文本标签（图标+文字）。
    expect(main.getByRole("button", { name: "矩形" })).toHaveTextContent(
      "矩形",
    );
  });
});

describe("形状边框/填充属性排（按工具 gating，保留全工具主排）", () => {
  it("边框不透明度随描边工具；填充开关仅矩形/椭圆；透明度 0% 为有效档位", async () => {
    render(
      <ImageCanvasEditor
        actions={createActions()}
        canExport
        canRecognize
        source="https://app.vibeocr/__resource/capture.png"
        session={{ sessionId: "s", revision: 0 }}
        showAutoTextPreference={false}
      />,
    );
    const main = within(screen.getByRole("toolbar", { name: "图片编辑工具" }));
    // 主排仍承载全部工具：新增属性只进下排，不挤占主排；家族分组的
    // 非当前子工具经族内菜单可达。
    for (const name of ["选择", "矩形", "文字", "画笔", "裁剪"]) {
      expect(main.getByRole("button", { name })).toBeInTheDocument();
    }
    for (const name of ["椭圆", "箭头", "荧光笔"]) {
      await expectToolbarToolAvailable(name);
    }

    fireEvent.click(main.getByRole("button", { name: "矩形" }));
    let settings = within(
      screen.getByRole("toolbar", { name: "当前工具设置" }),
    );
    const opacity = settings.getByLabelText("边框不透明度");
    expect(opacity).toHaveValue(100);
    // 0/100 边界与任意整数：0 有效提交；空值/越界不写回（不意外写 0）。
    fireEvent.change(opacity, { target: { value: "0" } });
    fireEvent.blur(opacity);
    expect(opacity).toHaveValue(0);
    fireEvent.change(opacity, { target: { value: "" } });
    fireEvent.blur(opacity);
    expect(opacity).toHaveValue(0);
    fireEvent.change(opacity, { target: { value: "150" } });
    fireEvent.blur(opacity);
    expect(opacity).toHaveValue(0);
    fireEvent.change(opacity, { target: { value: "100" } });
    fireEvent.blur(opacity);
    expect(opacity).toHaveValue(100);
    fireEvent.change(opacity, { target: { value: "37" } });
    fireEvent.blur(opacity);
    expect(opacity).toHaveValue(37);
    // 填充默认关闭（旧空心默认）：颜色/不透明度输入不出现；开启后可达。
    expect(settings.getByLabelText("填充")).not.toBeChecked();
    expect(settings.queryByLabelText("填充颜色")).toBeNull();
    fireEvent.click(settings.getByLabelText("填充"));
    settings = within(screen.getByRole("toolbar", { name: "当前工具设置" }));
    expect(settings.getByLabelText("填充颜色")).toBeInTheDocument();
    expect(settings.getByLabelText("填充不透明度")).toHaveValue(50);

    // 椭圆同构：独立边框不透明度 + 填充三件套。
    await activateToolbarTool("椭圆");
    settings = within(screen.getByRole("toolbar", { name: "当前工具设置" }));
    expect(settings.getByLabelText("边框不透明度")).toBeInTheDocument();
    expect(settings.getByLabelText("填充")).toBeInTheDocument();

    // 箭头/画笔/荧光笔复用边框不透明度但不提供填充；文字无描边属性。
    for (const name of ["箭头", "画笔", "荧光笔"]) {
      await activateToolbarTool(name);
      settings = within(screen.getByRole("toolbar", { name: "当前工具设置" }));
      expect(settings.getByLabelText("边框不透明度")).toBeInTheDocument();
      expect(settings.queryByLabelText("填充")).toBeNull();
    }
    fireEvent.click(main.getByRole("button", { name: "文字" }));
    settings = within(screen.getByRole("toolbar", { name: "当前工具设置" }));
    expect(settings.queryByLabelText("边框不透明度")).toBeNull();
    expect(settings.queryByLabelText("填充")).toBeNull();
  });
});
