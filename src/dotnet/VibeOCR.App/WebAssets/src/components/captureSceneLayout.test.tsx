import type { CaptureScene } from "../bridge/captureScene";
import { fireEvent, render, screen, within } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";
import { ImageCanvasEditor } from "./ImageCanvasEditor";
import {
  CAPTURE_TOOLS_MARGIN,
  captureSceneStyle,
  measureCaptureTools,
} from "./captureSceneLayout";
import { openToolbarMenu } from "../test/toolSelection";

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

describe("截图原位编辑", () => {
  it("Esc 先退出当前工具、再次退出现场，输入框的 Esc 不丢失截图", () => {
    const run = vi.fn().mockResolvedValue(true);
    const { unmount } = render(
      <ImageCanvasEditor
        actions={{ run, navigate: vi.fn(), setTheme: vi.fn() }}
        canExport
        canRecognize
        source="https://app.vibeocr/__resource/screenshot.bmp"
        captureScene={scene}
        session={{ sessionId: "capture", revision: 0 }}
      />,
    );
    fireEvent.click(screen.getByRole("button", { name: "文字" }));
    fireEvent.keyDown(screen.getByRole("textbox", { name: "标注文字" }), {
      key: "Escape",
    });
    expect(run).not.toHaveBeenCalled();
    const canvas = screen.getByLabelText("图片检查画布");
    fireEvent.keyDown(canvas, { key: "Escape" });
    expect(run).not.toHaveBeenCalled();
    fireEvent.keyDown(canvas, { key: "Escape" });
    expect(run).toHaveBeenCalledWith({
      type: "recognition.closeScreenshotSession",
    });
    unmount();
  });
  it("工具栏和空白区域可取消，IME 与按键重复不关闭截图", () => {
    const run = vi.fn().mockResolvedValue(true);
    const { unmount } = render(
      <ImageCanvasEditor
        actions={{ run, navigate: vi.fn(), setTheme: vi.fn() }}
        canExport
        canRecognize
        source={scene.inputUrl}
        captureScene={scene}
        session={{ sessionId: "capture", revision: 0 }}
      />,
    );
    const rectangle = screen.getByRole("button", { name: "矩形" });
    fireEvent.click(rectangle);
    fireEvent.keyDown(rectangle, { key: "Escape", isComposing: true });
    expect(rectangle).toHaveAttribute("aria-pressed", "true");
    fireEvent.keyDown(rectangle, { key: "Escape" });
    expect(screen.getByRole("button", { name: "选择" })).toHaveAttribute(
      "aria-pressed",
      "true",
    );
    expect(run).not.toHaveBeenCalled();
    fireEvent.keyDown(document.body, { key: "Escape", repeat: true });
    expect(run).not.toHaveBeenCalled();
    fireEvent.contextMenu(document.body);
    expect(run).toHaveBeenCalledWith({
      type: "recognition.closeScreenshotSession",
    });
    unmount();
  });
  it("把画布放回框选屏幕位置且保持 DPI 后的选区尺寸", async () => {
    const { unmount } = render(
      <ImageCanvasEditor
        actions={{
          run: vi.fn().mockResolvedValue(true),
          navigate: vi.fn(),
          setTheme: vi.fn(),
        }}
        canExport
        canRecognize
        source="https://app.vibeocr/__resource/screenshot.bmp"
        captureScene={scene}
        session={{ sessionId: "capture", revision: 0 }}
      />,
    );
    const editor = screen.getByLabelText("图片视口").parentElement!;
    expect(editor).toHaveClass("capture-scene-editor");
    expect(screen.getByLabelText("图片检查画布")).toHaveAttribute(
      "width",
      "900",
    );
    expect(screen.getByLabelText("图片检查画布")).toHaveAttribute(
      "height",
      "400",
    );
    expect(editor.style.getPropertyValue("--capture-x")).toBe(
      `${(400 * window.innerWidth) / 2560}px`,
    );
    expect(editor.style.getPropertyValue("--capture-width")).toBe(
      `${(900 * window.innerWidth) / 2560}px`,
    );
    expect(
      screen.getByRole("button", { name: "输出操作" }),
    ).toBeInTheDocument();
    expect(
      within(await openToolbarMenu("输出操作")).getByRole("menuitem", {
        name: "保存标注图",
      }),
    ).toBeInTheDocument();
    expect(
      screen.getByRole("button", { name: "识别文字" }),
    ).toBeInTheDocument();
    unmount();
  });
  it("多屏负坐标先由 native 转为桌面局部坐标，工具靠屏幕边缘时仍可见", () => {
    const style = captureSceneStyle(
      { ...scene, x: 2000, y: 1000, width: 500, height: 400 },
      1280,
      720,
    )!;
    expect(style["--capture-x"]).toBe("1000px");
    expect(style["--capture-y"]).toBe("500px");
    expect(style["--capture-tools-left"]).toBe("80px");
    // 单排工具栏高度预算 64px：优先放在选区下方，放不下时改到选区上方
    // （y - 64 - 8）；宽度预算 1200px 保证内容自然宽至视口上限。
    expect(style["--capture-tools-height"]).toBe("64px");
    expect(style["--capture-tools-top"]).toBe("428px");
  });
  it("单排工具栏预算不高于视口，窄视口也不放大", () => {
    // 预算始终钳到视口高；过宽内容由容器内水平滚动兑底，不再换行。
    expect(captureSceneStyle(scene, 1280, 90)!["--capture-tools-height"]).toBe(
      "64px",
    );
    expect(captureSceneStyle(scene, 640, 720)!["--capture-tools-height"]).toBe(
      "64px",
    );
  });
  it("选区几乎全屏、工具栏钉底时输出设置翻转到覆盖层上方且完整在视口内", () => {
    // y=0、height=1360（桌面 1440）→ 视口 720 下选区高 680，下方放不下
    // 单排工具栏，回退到底部钉住（720-64=656）。
    const style = captureSceneStyle(
      { ...scene, y: 0, height: 1360 },
      1280,
      720,
    )!;
    expect(style["--capture-tools-top"]).toBe("656px");
    // 656+64+4+132 放不下 → 翻转到覆盖层上方：520 + 132 = 652 ≤ 720。
    expect(style["--capture-settings-top"]).toBe("520px");
    expect(style["--capture-settings-max-height"]).toBe("132px");
  });
  it("现场工具栏单排无设置入口：必要导出参数收入输出菜单", async () => {
    const { unmount } = render(
      <ImageCanvasEditor
        actions={{
          run: vi.fn().mockResolvedValue(true),
          navigate: vi.fn(),
          setTheme: vi.fn(),
        }}
        canExport
        canRecognize
        source={scene.inputUrl}
        captureScene={scene}
        session={{ sessionId: "capture", revision: 0 }}
      />,
    );
    // 无独立“输出设置”入口（齿轮/文字 summary 均不渲染）。
    expect(screen.queryByLabelText("输出设置")).not.toBeInTheDocument();
    // 格式/JPEG 质量/圆角随「输出 ▾」菜单收纳；PNG 默认不显示质量项。
    const outputMenu = await openToolbarMenu("输出操作");
    expect(
      within(outputMenu).getByRole("menuitem", {
        name: "输出格式 PNG（无损）",
      }),
    ).toBeInTheDocument();
    expect(
      within(outputMenu).queryByRole("menuitem", { name: /JPEG 质量/ }),
    ).toBeNull();
    expect(
      within(outputMenu).getByRole("menuitem", { name: "切换为圆角截图" }),
    ).toBeInTheDocument();
    unmount();
  });
  it("普通图片编辑不使用截图屏幕几何，拒绝超出冻结桌面的选区", () => {
    expect(captureSceneStyle(undefined, 1280, 720)).toBeUndefined();
    expect(captureSceneStyle({ ...scene, x: -1 }, 1280, 720)).toBeUndefined();
    expect(
      captureSceneStyle({ ...scene, width: 3000 }, 1280, 720),
    ).toBeUndefined();
  });
  it("主排实测自然宽超过预算时放大预算：容器整体左移而不是主排内滚动", () => {
    // 1280 视口、选区靠右：未实测沿用 1200 预算 → 左缘 80px。
    expect(
      captureSceneStyle({ ...scene, x: 1200 }, 1280, 720)![
        "--capture-tools-left"
      ],
    ).toBe("80px");
    // 实测 1289 + 右缘留白 8 = 1297 > 视口：左缘钳到 0，主排不再被预算截断。
    expect(
      captureSceneStyle({ ...scene, x: 1200 }, 1280, 720, 64, 1289)![
        "--capture-tools-left"
      ],
    ).toBe("0px");
    // 1920 视口：左缘 = 1920 - 1289 - 8 = 623，容器 max-width 恰好容纳主排；
    // 选区更靠左时仍贴选区左缘。
    expect(
      captureSceneStyle({ ...scene, x: 1500 }, 1920, 1080, 64, 1289)![
        "--capture-tools-left"
      ],
    ).toBe("623px");
    expect(
      captureSceneStyle({ ...scene, x: 400 }, 1920, 1080, 64, 1289)![
        "--capture-tools-left"
      ],
    ).toBe("300px");
    // 实测小于预算、未知或非法值时不收缩预算，也不产生 NaN。
    for (const measured of [900, undefined, Number.NaN]) {
      expect(
        captureSceneStyle(scene, 1280, 720, 64, measured)![
          "--capture-tools-left"
        ],
      ).toBe("80px");
    }
    expect(CAPTURE_TOOLS_MARGIN).toBe(8);
  });
  it("实测主排自然宽按子项累加并加上核心区、间距与容器 chrome", () => {
    const editor = document.createElement("div");
    editor.innerHTML = `
      <div class="editor-toolbar-main">
        <div class="editor-scene-scroll">
          <div class="editor-tools-group"><span data-w="100"></span><span data-w="80"></span></div>
          <div class="editor-tools-group"><span data-w="60"></span></div>
        </div>
        <div class="editor-scene-core"></div>
      </div>`;
    document.body.append(editor);
    // 间距/内边距/边框用内联样式表达（jsdom 会解析进 getComputedStyle）。
    editor.style.padding = "6px";
    editor.style.border = "1px solid";
    const toolbar = editor.querySelector<HTMLElement>(".editor-toolbar-main")!;
    toolbar.style.columnGap = "6px";
    toolbar.style.padding = "0 2px";
    editor.querySelector<HTMLElement>(".editor-scene-scroll")!.style.columnGap =
      "4px";
    editor.querySelector<HTMLElement>(".editor-scene-core")!.style.marginLeft =
      "4px";
    const rects = vi
      .spyOn(Element.prototype, "getBoundingClientRect")
      .mockImplementation(function (this: Element) {
        const width = this.classList.contains("editor-scene-core")
          ? 240
          : Number(this.getAttribute("data-w") ?? "0");
        return {
          width,
          height: 0,
          top: 0,
          left: 0,
          right: width,
          bottom: 0,
          x: 0,
          y: 0,
          toJSON: () => ({}),
        } as DOMRect;
      });
    // 子项 100+80+60 + 子项间距 4×2 + 核心区间距 6 + 核心区外边距 4
    // + 核心区 240 = 498；主排工具栏内边距 4 + 容器内边距/边框 14 → 516，
    // 向上取整并留 1px。
    expect(measureCaptureTools(editor)).toEqual({ height: 2, width: 517 });
    rects.mockRestore();
    editor.remove();
  });
  it("无布局环境或非现场结构时不回报宽度（组件沿用 1200 预算）", () => {
    const editor = document.createElement("div");
    editor.innerHTML =
      '<div class="editor-scene-scroll"><div><span></span></div></div><div class="editor-scene-core"></div>';
    document.body.append(editor);
    // jsdom 无布局：子项宽度为 0，视为未测得。
    expect(measureCaptureTools(editor)).toEqual({
      height: 2,
      width: undefined,
    });
    editor.remove();
    expect(measureCaptureTools(document.createElement("div"))).toEqual({
      height: 2,
      width: undefined,
    });
  });
  it("现场不渲染显示缩放与工具栏定制面板，属性排保留颜色选择器入口", () => {
    const { unmount } = render(
      <ImageCanvasEditor
        actions={{
          run: vi.fn().mockResolvedValue(true),
          navigate: vi.fn(),
          setTheme: vi.fn(),
        }}
        canExport
        canRecognize
        source={scene.inputUrl}
        captureScene={scene}
        session={{ sessionId: "capture", revision: 0 }}
      />,
    );
    // 显示缩放会破坏原位几何（画布宽 = 选区宽 × zoom），定制面板只会撑高浮层。
    expect(screen.queryByLabelText("显示缩放")).toBeNull();
    expect(screen.queryByText("输出预设与工具栏定制")).toBeNull();
    expect(document.querySelector(".editor-preferences-lock")).toBeNull();
    // 颜色选择器入口（EditorColorPicker）与常用颜色色块在属性排可用。
    fireEvent.click(screen.getByRole("button", { name: "矩形" }));
    const settings = within(
      screen.getByRole("toolbar", { name: "当前工具设置" }),
    );
    expect(
      settings.getByRole("button", { name: "自定义颜色" }),
    ).toBeInTheDocument();
    expect(
      settings.getByRole("button", { name: "常用颜色 #1f6feb" }),
    ).toBeInTheDocument();
    unmount();
  });
});
