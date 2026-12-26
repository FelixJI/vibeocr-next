import { expect, test, type Page } from "@playwright/test";
import { recordAnnotationUploads } from "./annotation-uploads";
import { clickToolbarAction } from "./toolSelection";

import {
  expectCommand,
  mountHost,
  readyImageRecognitionModes,
  sendState,
} from "./workbench-host";

/** 工具/操作同排（与原生 ScreenRegionPicker 对齐），内容高度决定浮层位置；
 * 宽视口单行，1024/窄屏与高 DPI 由主排响应式换行承接（不横向滚动），
 * 低频动作经「更多操作」菜单可达。 */

test.beforeEach(async ({ page }) => {
  await page.route("**/__annotation/*", (route) =>
    route.fulfill({ status: 204 }),
  );
});

const sceneGeometry = {
  surfaceId: "surface",
  captureSessionId: "toolbar-layout",
  inputUrl: "/capture-scene.svg",
  inputRevision: 0,
  documentGeneration: 1,
  bootstrapGeneration: 1,
  initialTool: "rectangle",
  x: 300,
  y: 200,
  width: 900,
  height: 400,
  desktopWidth: 2560,
  desktopHeight: 1440,
};

async function mountScene(
  page: Page,
  width: number,
  height: number,
  geometry?: Partial<typeof sceneGeometry> & { scrolling?: boolean },
  ready = true,
  excludeBoxes: { x: number; y: number; width: number; height: number }[] = [],
) {
  await page.setViewportSize({ width, height });
  await page.route("**/__capture_background", (route) =>
    route.fulfill({
      contentType: "image/svg+xml",
      body: '<svg xmlns="http://www.w3.org/2000/svg" width="2560" height="1440"><rect width="2560" height="1440" fill="#e9eef4"/></svg>',
    }),
  );
  await page.route("**/capture-scene.svg", (route) =>
    route.fulfill({
      contentType: "image/svg+xml",
      body: `<svg xmlns="http://www.w3.org/2000/svg" width="${geometry?.width ?? 900}" height="${geometry?.height ?? 400}"><rect width="100%" height="100%" fill="#d5e5f4"/></svg>`,
    }),
  );
  await page.route("**/__annotation", (route) =>
    route.fulfill({
      status: 201,
      contentType: "application/json",
      body: JSON.stringify({
        resourceUri:
          "https://app.vibeocr/__annotation/0123456789abcdef0123456789abcdef",
      }),
    }),
  );
  await mountHost(
    page,
    {
      sessionId: "toolbar-layout-e2e",
      captureScene: { ...sceneGeometry, ...geometry },
      revision: 1,
      route: "imageEdit",
      theme: "light",
      capabilities: ["recognition.annotation", "recognition.screenshotSession"],
      features: {
        recognition: {
          recognitionModes: ready ? readyImageRecognitionModes : [],
          isBusy: false,
          statusCode: "recognition.session",
          input: {
            url: "/capture-scene.svg",
            mediaType: "image/png",
            byteLength: 4096,
          },
          screenshotSession: {
            sessionId: "toolbar-layout",
            revision: 0,
            sceneEditing: true,
            excludeBoxes,
          },
        },
      },
    },
    "/#/imageEdit?scene=1",
  );
  // initialTool=rectangle：主排与属性下排（当前工具设置）同时就绪。
  if (geometry?.initialTool !== "select")
    await expect(
      page.getByRole("toolbar", { name: "当前工具设置" }),
    ).toBeVisible();
}

test("长截图现场保留原图画布，缩略图可定位且工具栏不随正文滚动", async ({
  page,
}) => {
  await mountScene(page, 1280, 720, {
    x: 0,
    y: 0,
    width: 800,
    height: 3200,
    scrolling: true,
  });
  const view = page.getByLabel("图片视口", { exact: true });
  const canvas = page.getByLabel("图片检查画布");
  await expect(canvas).toHaveAttribute("data-frame-ready", "true");
  await expect(canvas).toHaveAttribute("height", "3200");
  const toolbar = page.getByRole("toolbar", { name: "图片编辑工具" });
  const before = await toolbar.boundingBox();
  const map = page.getByRole("button", { name: "长截图导航" });
  const box = (await map.boundingBox())!;
  await map.click({ position: { x: box.width / 2, y: box.height * 0.9 } });
  await expect
    .poll(() => view.evaluate((el) => el.scrollTop))
    .toBeGreaterThan(2000);
  await expect(toolbar).toBeVisible();
  expect(await toolbar.boundingBox()).toEqual(before);
  await view.hover();
  await page.mouse.wheel(0, -600);
  await expect
    .poll(() => view.evaluate((el) => el.scrollTop))
    .toBeLessThan(2200);
});

for (const motion of ["reduce", "no-preference"] as const) {
  test(`长截图工具栏首帧完整且不跳动（${motion}）`, async ({ page }) => {
    await page.emulateMedia({ reducedMotion: motion });
    await page.addInitScript(() => {
      const observer = new MutationObserver(() => {
        const tools = document.querySelector(".capture-scene-editor");
        if (!tools?.querySelector(".editor-scene-core")) return;
        observer.disconnect();
        requestAnimationFrame(() => {
          const rect = tools.getBoundingClientRect();
          Object.assign(window, {
            firstTools: {
              top: rect.top,
              left: rect.left,
              clipped: tools.scrollHeight > tools.clientHeight,
              stageBottom: tools
                .querySelector(".canvas-stage")!
                .getBoundingClientRect().bottom,
              maskBottom: document
                .querySelector(".capture-scene-mask")!
                .getBoundingClientRect().bottom,
              overviewBottom: document
                .querySelector(".scroll-overview")!
                .getBoundingClientRect().bottom,
            },
          });
        });
      });
      observer.observe(document, { childList: true, subtree: true });
    });
    await mountScene(page, 1280, 720, {
      x: 0,
      y: 0,
      width: 800,
      height: 3200,
      scrolling: true,
    });
    const toolbar = page.locator(".capture-scene-editor");
    await page.getByRole("button", { name: "长截图导航" }).click();
    const first = await page.evaluate(
      () =>
        (
          window as Window & {
            firstTools: {
              top: number;
              left: number;
              clipped: boolean;
              stageBottom: number;
              maskBottom: number;
              overviewBottom: number;
            };
          }
        ).firstTools,
    );
    const settled = (await toolbar.boundingBox())!;
    expect(first.clipped).toBe(false);
    expect(first.stageBottom).toBeLessThanOrEqual(first.top);
    expect(first.maskBottom).toBe(first.stageBottom);
    expect(first.overviewBottom).toBeLessThanOrEqual(first.stageBottom);
    expect(Math.abs(settled.y - first.top)).toBeLessThanOrEqual(1);
    expect(Math.abs(settled.x - first.left)).toBeLessThanOrEqual(1);
  });
}

interface SceneLayout {
  readonly rows: number;
  readonly overlayLeft: number;
  readonly overlayRight: number;
  readonly overlayTop: number;
  readonly overlayBottom: number;
  readonly overlayScrollWidth: number;
  readonly overlayClientWidth: number;
  readonly boxes: Record<
    "主排" | "工具区" | "核心区" | "属性排",
    { scrollWidth: number; clientWidth: number; overflowX: string } | null
  >;
}

/** 真实几何（getBoundingClientRect/scrollWidth）：覆盖层位置、主排行数与
 *  各容器的横向溢出量，用于断言“不横向滚动且内容完整可见”。 */
async function sceneLayout(page: Page): Promise<SceneLayout> {
  return page.evaluate(() => {
    const measure = (selector: string) => {
      const element = document.querySelector<HTMLElement>(selector);
      return element
        ? {
            scrollWidth: element.scrollWidth,
            clientWidth: element.clientWidth,
            overflowX: getComputedStyle(element).overflowX,
          }
        : null;
    };
    const overlay = document.querySelector<HTMLElement>(
      ".capture-scene-editor",
    );
    const box = overlay?.getBoundingClientRect();
    const rows = new Set(
      Array.from(
        document.querySelectorAll<HTMLElement>(".editor-toolbar-main button"),
      ).map((button) => {
        const rect = button.getBoundingClientRect();
        return Math.round(rect.top + rect.height / 2);
      }),
    ).size;
    return {
      rows,
      overlayLeft: box?.left ?? Number.NaN,
      overlayRight: box?.right ?? Number.NaN,
      overlayTop: box?.top ?? Number.NaN,
      overlayBottom: box?.bottom ?? Number.NaN,
      overlayScrollWidth: overlay?.scrollWidth ?? Number.NaN,
      overlayClientWidth: overlay?.clientWidth ?? Number.NaN,
      boxes: {
        主排: measure(".editor-toolbar-main"),
        工具区: measure(".editor-scene-scroll"),
        核心区: measure(".editor-scene-core"),
        属性排: measure(".editor-toolbar-settings"),
      },
    };
  });
}

/** 不横向滚动：各容器 scrollWidth 不超过 clientWidth，且 overflow-x 不是
 *  auto/scroll（global.css 的容器内滚动已被组件样式覆盖）。 */
function expectNoHorizontalScroll(layout: SceneLayout) {
  for (const [name, box] of Object.entries(layout.boxes)) {
    if (!box) continue;
    expect(box.scrollWidth, `${name} scrollWidth`).toBeLessThanOrEqual(
      box.clientWidth + 1,
    );
    expect(box.overflowX, `${name} overflow-x`).not.toBe("auto");
    expect(box.overflowX, `${name} overflow-x`).not.toBe("scroll");
  }
  expect(layout.overlayScrollWidth).toBeLessThanOrEqual(
    layout.overlayClientWidth + 1,
  );
}

/** 工具栏盒自身是否越出视口（换行后仍不得撑破页面）。 */
async function toolbarWithinViewport(page: Page): Promise<boolean> {
  return page.evaluate(() => {
    const toolbars = Array.from(
      document.querySelectorAll<HTMLElement>(
        ".editor-toolbar-stack .editor-toolbar",
      ),
    );
    return toolbars.every((toolbar) => {
      const box = toolbar.getBoundingClientRect();
      return box.right <= window.innerWidth + 0.5 && box.left >= -0.5;
    });
  });
}

test("宽视口：工具与操作单排同列，属性下排位于背景内", async ({ page }) => {
  await mountScene(page, 1280, 720);
  const main = page.getByRole("toolbar", { name: "图片编辑工具" });
  const settings = page.getByRole("toolbar", { name: "当前工具设置" });
  await expect(main).toBeVisible();
  await expect(settings).toBeVisible();
  const mainTop = await main.evaluate(
    (element: HTMLElement) => element.getBoundingClientRect().top,
  );
  const settingsTop = await settings.evaluate(
    (element: HTMLElement) => element.getBoundingClientRect().top,
  );
  // 主排在上、属性下排在下。
  expect(mainTop).toBeLessThan(settingsTop);
  // 主排全部按钮单行（工具+核心动作同排，低频动作已收进「更多操作」），
  // 且任何容器都不横向滚动。
  const mainWidth = await main.evaluate(
    (element: HTMLElement) => element.getBoundingClientRect().width,
  );
  test.info().annotations.push({
    type: "main-row-width",
    description: `${mainWidth.toFixed(1)}px`,
  });
  const layout = await sceneLayout(page);
  test.info().annotations.push({
    type: "scene-layout",
    description: JSON.stringify(layout),
  });
  expect(layout.rows).toBe(1);
  expect(layout.overlayRight).toBeLessThanOrEqual(1280 + 0.5);
  expect(layout.overlayLeft).toBeGreaterThanOrEqual(-0.5);
  expectNoHorizontalScroll(layout);
  // 低频动作不在主排占位：整图旋转/画布排版经「更多操作」菜单可达。
  await expect(
    main.getByRole("button", { name: "旋转 90°", exact: true }),
  ).toHaveCount(0);
  await page.getByRole("button", { name: "更多操作", exact: true }).click();
  await expect(page.getByRole("menuitem", { name: "旋转 90°" })).toBeVisible();
  await expect(
    page.getByRole("menuitemcheckbox", { name: "画布排版" }),
  ).toBeVisible();
  // 再次点击触发器关闭菜单（不走 Esc：Esc 在现场另有“退工具”语义）。
  await page.getByRole("button", { name: "更多操作", exact: true }).click();
  await expect(page.getByRole("menu")).toBeHidden();
  // 按钮尺寸与原生 ScreenRegionPicker token 对齐（高 32/字号 14/圆角 6）。
  const token = await main
    .getByRole("button", { name: "矩形", exact: true })
    .evaluate((element) => {
      const style = getComputedStyle(element);
      return {
        height: Math.round(element.getBoundingClientRect().height),
        fontSize: style.fontSize,
        radius: style.borderRadius,
      };
    });
  expect(token.height).toBeGreaterThanOrEqual(30);
  expect(token.height).toBeLessThanOrEqual(34);
  expect(token.fontSize).toBe("14px");
  // 核心动作可见性：primary 按钮不得白字配透明/白底（root 实测回归）。
  const blankCoreButtons = await page
    .locator(".editor-scene-core")
    .evaluate((core) =>
      Array.from(core.querySelectorAll("button"))
        .filter((button) => {
          const style = getComputedStyle(button);
          return (
            style.color === "rgb(255, 255, 255)" &&
            (style.backgroundColor === "rgba(0, 0, 0, 0)" ||
              style.backgroundColor === "rgb(255, 255, 255)")
          );
        })
        .map((button) => button.getAttribute("aria-label")),
    );
  expect(blankCoreButtons).toEqual([]);
  expect(
    await page.evaluate(
      () => document.documentElement.scrollWidth <= window.innerWidth,
    ),
  ).toBe(true);
  expect(await toolbarWithinViewport(page)).toBe(true);
  await expectContentsContained(page);
  await page.screenshot({
    path: test.info().outputPath("capture-toolbar-ready.png"),
  });
});

// 真实几何契约：1280 单行；1024/640 两行（工具区 + 核心动作区整体换行）；
// 360 四五行（区内再按项换行）。任何宽度都不横向滚动，所有按钮完整可见。
for (const [width, maxRows] of [
  [1024, 2],
  [640, 2],
  [360, 5],
] as const) {
  test(`视口 ${width}px：主排响应式换行不横向滚动，识别与下排属性可见可交互`, async ({
    page,
  }) => {
    await mountScene(page, width, 720);
    const layout = await sceneLayout(page);
    test.info().annotations.push({
      type: `scene-layout-${width}`,
      description: JSON.stringify(layout),
    });
    // 覆盖层自身不超出视口左右缘，也不横向滚动。
    expect(layout.overlayLeft).toBeGreaterThanOrEqual(-0.5);
    expect(layout.overlayRight).toBeLessThanOrEqual(width + 0.5);
    expectNoHorizontalScroll(layout);
    // 换行后的行数上限（1280 契约见宽视口用例）。
    expect(layout.rows).toBeGreaterThanOrEqual(1);
    expect(layout.rows).toBeLessThanOrEqual(maxRows);
    expect(
      await page.evaluate(
        () => document.documentElement.scrollWidth <= window.innerWidth,
      ),
    ).toBe(true);
    expect(await toolbarWithinViewport(page)).toBe(true);
    await expectContentsContained(page);
    // 末尾按钮（更多操作）与主动作（识别文字）无需滚动即可完整点到。
    await expect(
      page.getByRole("button", { name: "更多操作", exact: true }),
    ).toBeInViewport({ ratio: 1 });
    await expect(
      page.getByRole("button", { name: "识别文字", exact: true }),
    ).toBeInViewport({ ratio: 1 });
    await page.getByRole("button", { name: "更多操作", exact: true }).click();
    await expect(
      page.getByRole("menuitem", { name: "旋转 90°" }),
    ).toBeVisible();
    await page.getByRole("button", { name: "更多操作", exact: true }).click();
    await expect(page.getByRole("menu")).toBeHidden();
    // 下排可见且可交互：点选常用色；线宽选择器在属性排且不出视口。
    const settings = page.getByRole("toolbar", { name: "当前工具设置" });
    await expect(
      settings.getByRole("group", { name: "标注颜色" }),
    ).toBeVisible();
    await page.getByRole("button", { name: "常用颜色 #1f6feb" }).click();
    const widthSelect = settings.getByLabel("线条宽度");
    await expect(widthSelect).toBeVisible();
    const selectBox = await widthSelect.boundingBox();
    expect(selectBox!.x + selectBox!.width).toBeLessThanOrEqual(width + 0.5);
    await page.screenshot({
      path: test.info().outputPath(`capture-toolbar-${width}.png`),
    });
  });
}

test("无属性工具收起下排；切换工具后属性排重新出现", async ({ page }) => {
  await mountScene(page, 1280, 720);
  // 选择工具无属性：下排收起，只剩主排。
  await page.getByRole("button", { name: "选择", exact: true }).click();
  await expect(
    page.getByRole("toolbar", { name: "当前工具设置" }),
  ).toBeHidden();
  // 切回绘图工具：颜色/线宽属性排重新出现。
  await page.getByRole("button", { name: "矩形", exact: true }).click();
  const settings = page.getByRole("toolbar", { name: "当前工具设置" });
  await expect(settings.getByRole("group", { name: "标注颜色" })).toBeVisible();
  await expect(settings.getByLabel("线条宽度")).toBeVisible();
});

test("导出参数内联主排可达：格式/JPEG 质量可直接操作、Tab 可达", async ({
  page,
}) => {
  await mountScene(page, 1280, 720);
  // 色板：真实可点击（不 force），选中后仍在视口内。
  const swatch = page.getByRole("button", { name: "常用颜色 #1f6feb" });
  await swatch.click();
  // Tab 可达：从首个工具按钮出发，焦点能推进到下一个工具按钮。
  await page.getByRole("button", { name: "选择", exact: true }).focus();
  await page.keyboard.press("Tab");
  const focused = await page.evaluate(() => ({
    label: document.activeElement?.getAttribute("aria-label"),
    tag: document.activeElement?.tagName,
  }));
  expect(focused.tag).toBe("BUTTON");
  expect(focused.label).not.toBe("选择");
  // 无独立设置入口：格式/质量在「输出 ▾」菜单，JPEG 时质量项出现；
  // 切回 PNG 后质量项不再列出。
  await expect(page.locator(".editor-output-settings")).toHaveCount(0);
  await clickToolbarAction(page, "输出格式 JPEG（白底）");
  await page.getByRole("button", { name: "输出操作", exact: true }).click();
  await expect(
    page.getByRole("menuitem", { name: "JPEG 质量 95%" }),
  ).toBeVisible();
  await page.keyboard.press("Escape");
  await clickToolbarAction(page, "JPEG 质量 95%");
  await clickToolbarAction(page, "输出格式 PNG（无损）");
  await page.getByRole("button", { name: "输出操作", exact: true }).click();
  await expect(page.getByRole("menuitem", { name: /JPEG 质量/ })).toHaveCount(
    0,
  );
  await page.keyboard.press("Escape");
});

test("大选区（y=0、高接近视口）时工具栏钉底，内联导出参数仍完整可达", async ({
  page,
}) => {
  // 桌面 y=0/height=1360 → 视口 720 下选区高 680：下方放不下单排工具栏，
  // 回退钉底（720-64=656），内联格式/质量仍可操作且在视口内。
  await mountScene(page, 1280, 720, { y: 0, height: 1360 });
  const overlay = page.locator(".capture-scene-editor");
  const overlayBox = await overlay.boundingBox();
  expect(overlayBox!.y).toBeGreaterThanOrEqual(0);
  expect(overlayBox!.y + overlayBox!.height).toBeLessThanOrEqual(720);
  // 输出触发钮在视口内可达；参数经「输出 ▾」菜单操作（JPEG + 质量）。
  const trigger = page.getByRole("button", { name: "输出操作", exact: true });
  const triggerBox = await trigger.boundingBox();
  expect(triggerBox!.x).toBeGreaterThanOrEqual(0);
  expect(triggerBox!.x + triggerBox!.width).toBeLessThanOrEqual(1280);
  await clickToolbarAction(page, "输出格式 JPEG（白底）");
  await clickToolbarAction(page, "JPEG 质量 85%");
  await page.getByRole("button", { name: "输出操作", exact: true }).click();
  await expect(
    page.getByRole("menuitem", { name: "JPEG 质量 85%" }),
  ).toBeDisabled();
  await page.keyboard.press("Escape");
});

test("选区覆盖工具栏时前景有实色背景，颜色面板在窄屏底部仍可操作", async ({
  page,
}) => {
  await mountScene(page, 360, 480, { x: 0, y: 0, width: 2560, height: 1440 });
  const stack = page.locator(".editor-toolbar-stack");
  await expect(stack).toHaveCSS("background-color", "rgb(255, 255, 255)");
  await page.getByRole("button", { name: "自定义颜色", exact: true }).click();
  const popup = page.getByRole("dialog", { name: "自定义颜色", exact: true });
  await expect(popup).toBeVisible();
  const box = (await popup.boundingBox())!;
  expect(box.x).toBeGreaterThanOrEqual(0);
  expect(box.y).toBeGreaterThanOrEqual(0);
  expect(box.x + box.width).toBeLessThanOrEqual(360);
  expect(box.y + box.height).toBeLessThanOrEqual(480);
  // 面板内可见色盘：一键选色即应用到工具属性（无需原生颜色窗口）。
  await popup.getByRole("button", { name: "色盘 #12a150" }).click();
  await expect(
    page.getByRole("button", { name: "常用颜色 #12a150" }),
  ).toHaveAttribute("aria-pressed", "true");
  await expect(popup).toBeVisible();
  await popup.getByLabel("十六进制颜色").fill("#123456");
  await expect(
    popup.getByRole("slider", { name: "红", exact: true }),
  ).toHaveValue("18");
  await page.screenshot({
    path: test.info().outputPath("capture-color-panel.png"),
  });
  await page.keyboard.press("Escape");
  await expect(popup).toBeHidden();
  await expect(
    page.getByRole("button", { name: "矩形", exact: true }),
  ).toHaveAttribute("aria-pressed", "true");
});

test("工具栏焦点的 Esc 先退工具，再退出现场", async ({ page }) => {
  await mountScene(page, 1280, 720);
  await page.getByLabel("线条宽度").focus();
  await page.keyboard.press("Escape");
  await expect(
    page.getByRole("button", { name: "矩形", exact: true }),
  ).toHaveAttribute("aria-pressed", "true");
  await expect(page.getByLabel("图片检查画布")).toBeFocused();
  await page.getByRole("button", { name: "矩形", exact: true }).focus();
  await page.keyboard.press("Escape");
  await expect(
    page.getByRole("button", { name: "选择", exact: true }),
  ).toHaveAttribute("aria-pressed", "true");
  await page.keyboard.press("Escape");
  await expectCommand(page, {
    scope: "recognition",
    action: "closeScreenshotSession",
    arguments: {},
  });
});

test("空白区域右键先退工具再退出现场", async ({ page }) => {
  await mountScene(page, 1280, 720);
  await page.mouse.click(10, 10, { button: "right" });
  await expect(
    page.getByRole("button", { name: "选择", exact: true }),
  ).toHaveAttribute("aria-pressed", "true");
  await page.mouse.click(10, 10, { button: "right" });
  await expectCommand(page, {
    scope: "recognition",
    action: "closeScreenshotSession",
    arguments: {},
  });
});

for (const [action, format] of [
  ["复制标注图", "image/png"],
  ["保存标注图", "image/png"],
  ["保存标注图", "image/jpeg"],
] as const) {
  test(`圆角截图 ${action} ${format} 导出正确角落并支持撤销`, async ({
    page,
  }) => {
    await mountScene(page, 1280, 720);
    const uploads = await recordAnnotationUploads(page);
    // 圆角状态经输出菜单切换项标签判读：开启后项变为“切换为直角截图”，
    // 撤销回到圆角关闭、重做恢复，最终以导出角落像素验证。
    const cornerState = async () => {
      await page.getByRole("button", { name: "输出操作", exact: true }).click();
      const item = page.getByRole("menuitem", {
        name: /切换为(直角|圆角)截图/,
      });
      const label = (await item.textContent())?.trim();
      await page.keyboard.press("Escape");
      return label;
    };
    await clickToolbarAction(page, "切换为圆角截图");
    await expect.poll(cornerState).toBe("切换为直角截图");
    await page.getByRole("button", { name: "撤销", exact: true }).click();
    await expect.poll(cornerState).toBe("切换为圆角截图");
    await page.getByRole("button", { name: "重做", exact: true }).click();
    await expect.poll(cornerState).toBe("切换为直角截图");
    if (format === "image/jpeg") {
      await clickToolbarAction(page, "输出格式 JPEG（白底）");
    }
    await clickToolbarAction(page, action);
    const exported = await uploads.submitted(
      action === "复制标注图" ? "copyScreenshotImage" : "saveScreenshotImage",
    );
    const samples = await page.evaluate(async (base64) => {
      const bytes = Uint8Array.from(atob(base64), (c) => c.charCodeAt(0));
      const image = await createImageBitmap(new Blob([bytes]));
      const canvas = document.createElement("canvas");
      canvas.width = image.width;
      canvas.height = image.height;
      const context = canvas.getContext("2d")!;
      context.drawImage(image, 0, 0);
      image.close();
      return {
        width: canvas.width,
        height: canvas.height,
        corner: Array.from(context.getImageData(0, 0, 1, 1).data),
        center: Array.from(
          context.getImageData(canvas.width / 2, canvas.height / 2, 1, 1).data,
        ),
      };
    }, exported.body.toString("base64"));
    expect(samples.width).toBe(900);
    expect(samples.height).toBe(400);
    if (format === "image/png") expect(samples.corner[3]).toBe(0);
    else {
      expect(samples.corner[3]).toBe(255);
      for (const channel of samples.corner.slice(0, 3))
        expect(channel).toBeGreaterThanOrEqual(250);
    }
    for (const [index, value] of [213, 229, 244, 255].entries())
      expect(Math.abs(samples.center[index]! - value)).toBeLessThanOrEqual(3);
  });
}

/** 工具栏内全部按钮/输入/选择器完整落在覆盖层盒与视口内（无裁剪、无需滚动）。 */
async function expectContentsContained(page: Page) {
  await expect(
    page.getByRole("button", { name: "识别文字", exact: true }),
  ).toBeInViewport();
  const escaped = () =>
    page.locator(".capture-scene-editor").evaluate((editor) => {
      const box = editor.getBoundingClientRect();
      const viewport = {
        left: 0,
        top: 0,
        right: window.innerWidth,
        bottom: window.innerHeight,
      };
      return [
        ...editor.querySelectorAll<HTMLElement>(
          ".editor-toolbar-stack button, .editor-toolbar-settings input, .editor-toolbar-settings select",
        ),
      ]
        .filter((child) => {
          const rect = child.getBoundingClientRect();
          // 无尺寸的隐藏输入（如透明 checkbox 覆层）不参与几何判定。
          if (rect.width < 1 || rect.height < 1) return false;
          const inside = (
            left: number,
            top: number,
            right: number,
            bottom: number,
          ) =>
            rect.top >= top - 0.5 &&
            rect.bottom <= bottom + 0.5 &&
            rect.left >= left - 0.5 &&
            rect.right <= right + 0.5;
          return !(
            inside(box.left, box.top, box.right, box.bottom) &&
            inside(viewport.left, viewport.top, viewport.right, viewport.bottom)
          );
        })
        .map(
          (child) =>
            child.getAttribute("aria-label") ??
            child.textContent?.trim() ??
            child.tagName,
        );
    });
  // 换行后不再有滚动裁剪：任何控件越出浮层盒或视口都算失败。
  await expect.poll(escaped).toEqual([]);
}

test("未就绪时保留明确文字识别按钮与可展开原因", async ({ page }) => {
  await mountScene(page, 1280, 720, undefined, false);
  await expect(
    page.getByRole("button", { name: "识别文字", exact: true }),
  ).toBeDisabled();
  await expectContentsContained(page);
  await page.screenshot({
    path: test.info().outputPath("capture-toolbar-unavailable.png"),
  });
  await page.getByText("识别未就绪", { exact: true }).click();
  await expect(page.getByText(/识别目录未就绪/)).toBeVisible();
  await expectContentsContained(page);
});

test.describe("高 DPI", () => {
  test.use({ deviceScaleFactor: 2 });
  test("短屏工具栏随内容高度翻转且所有动作仍可达", async ({ page }) => {
    await mountScene(page, 640, 480, { y: 0, height: 1360 });
    const layout = await sceneLayout(page);
    test.info().annotations.push({
      type: "scene-layout-dpi2",
      description: JSON.stringify(layout),
    });
    expectNoHorizontalScroll(layout);
    expect(layout.overlayTop).toBeGreaterThanOrEqual(-0.5);
    expect(layout.overlayBottom).toBeLessThanOrEqual(480 + 0.5);
    await expectContentsContained(page);
    await page.screenshot({
      path: test.info().outputPath("capture-toolbar-dpi2.png"),
    });
  });
});

function textLayerState(
  revision: number,
  lines: { text: string; x1: number; x2: number; y1: number; y2: number }[],
) {
  return {
    isBusy: false,
    recognitionModes: readyImageRecognitionModes,
    input: {
      url: "/capture-scene.svg",
      mediaType: "image/png",
      byteLength: 4096,
    },
    screenshotSession: {
      sessionId: "toolbar-layout",
      revision,
      sceneEditing: true,
    },
    textLayer: {
      status: "textlayer.ready",
      binding: { sessionId: "toolbar-layout", revision },
      image: {
        url: "/capture-scene.svg",
        mediaType: "image/png",
        byteLength: 4096,
      },
      lines,
    },
  };
}

const textRows = ["项目验收第一组", "预算 000921, A-101", "验收结束"];
function captureTextRows(columns: number, firstRight = 360) {
  return textLayerState(
    0,
    textRows.flatMap((text, index) =>
      Array.from({ length: columns }, (_, col) => ({
        text: col ? "右侧 " + (index + 1) + " 元" : text,
        x1: 90 + 480 * col,
        x2: col ? 840 : firstRight,
        y1: 135 + 175 * index,
        y2: 235 + 175 * index,
      })),
    ),
  );
}

async function mountTextRows(
  page: Page,
  columns: number,
  width = 1280,
  firstRight = 360,
) {
  await mountScene(page, width, (width * 9) / 16, { initialTool: "select" });
  await expect(page.getByLabel("图片检查画布")).toHaveAttribute(
    "data-frame-ready",
    "true",
  );
  await sendState(page, "recognition", captureTextRows(columns, firstRight));
  // 用排版后的字形边界拖选，越界时则以整行框为准。
  return async (row: number, offset: number | "left" | "right") => {
    const glyphs = page
      .locator(".editor-selectable-text")
      .getByText(textRows[row]!, { exact: true });
    await expect(glyphs).toBeVisible();
    // 首帧就应能按当前行框取点，不能拖到被裁掉的字形上。
    expect(
      await glyphs.evaluate(
        (el) =>
          el.getBoundingClientRect().width -
          el.parentElement!.getBoundingClientRect().width,
      ),
    ).toBeLessThanOrEqual(0.5);
    return glyphs.evaluate((el, at) => {
      const rect = el.parentElement!.getBoundingClientRect();
      const y = rect.top + rect.height / 2;
      if (typeof at !== "number")
        return { x: at === "left" ? rect.left - 4 : rect.right + 4, y };
      const range = document.createRange();
      range.setStart(el.firstChild!, at);
      range.collapse(true);
      return {
        x:
          range.getBoundingClientRect().x +
          (at === 0 ? 2 : at === el.textContent!.length ? -2 : 0),
        y,
      };
    }, offset);
  };
}

async function selectText(
  page: Page,
  from: { x: number; y: number },
  ...path: { x: number; y: number; steps?: number }[]
) {
  await page.mouse.move(from.x, from.y);
  await page.mouse.down();
  for (const p of path)
    await page.mouse.move(p.x, p.y, { steps: p.steps ?? 8 });
  await page.mouse.up();
}

async function expectTextCopy(
  page: Page,
  expected: string,
  menuAt?: { x: number; y: number },
) {
  expect(await page.evaluate(() => document.getSelection()?.toString())).toBe(
    expected,
  );
  // 观察原生复制事件，测试不写系统剪贴板。
  await page.evaluate(() =>
    window.addEventListener(
      "copy",
      (ev) => {
        if (!ev.defaultPrevented)
          document.body.dataset.copied =
            document.getSelection()?.toString() ?? "";
        ev.preventDefault();
      },
      { once: true },
    ),
  );
  await page.keyboard.press("Control+c");
  await expect(page.locator("body")).toHaveAttribute("data-copied", expected);
  if (menuAt) await page.mouse.click(menuAt.x, menuAt.y, { button: "right" });
  const buttons = page.getByRole("button", { name: "复制所选", exact: true });
  await expect(buttons).toHaveCount(menuAt ? 2 : 1);
  await buttons.last().click();
  await expectCommand(page, {
    scope: "recognition",
    action: "copyScreenshotSelection",
    arguments: { sessionId: "toolbar-layout", revision: 0, text: expected },
  });
}

async function dragText(
  page: Page,
  expected: string,
  from: { x: number; y: number },
  ...path: { x: number; y: number }[]
) {
  await selectText(page, from, ...path);
  await expectTextCopy(page, expected);
}

for (const reverse of [false, true]) {
  test(`截图取字${reverse ? "反" : "正"}向只选本列，保留首尾子串与复制内容`, async ({
    page,
  }) => {
    const point = await mountTextRows(page, 2, reverse ? 1024 : 1280);
    const start = await point(0, 4);
    const end = await point(2, 2);
    const selected = () =>
      page.evaluate(() => document.getSelection()?.toString());
    const cross = "第一组\n右侧 1 元\n预算 000921, A-101\n右侧 2 元\n验收";
    await selectText(page, reverse ? end : start, reverse ? start : end);
    expect(await selected()).toBe(cross);
    const restrict = page.getByRole("button", { name: "只选本列（3 行）" });
    await restrict.click();
    const expected = "第一组\n预算 000921, A-101\n验收";
    expect(await selected()).toBe(expected);
    await page.getByRole("button", { name: "还原选区（5 行）" }).click();
    expect(await selected()).toBe(cross);
    await restrict.click();
    await sendState(page, "recognition", captureTextRows(2));
    await expect(page.getByRole("button", { name: /还原选区/ })).toBeVisible();
    if (!reverse) {
      await page.keyboard.press("Shift+ArrowLeft");
      await expectTextCopy(page, expected.slice(0, -1));
    } else {
      await expectTextCopy(page, expected, await point(1, 5));
    }
  });
}

test("在复制按钮外松开，恢复选区后键盘复制使用当前文字", async ({ page }) => {
  const point = await mountTextRows(page, 2);
  await selectText(page, await point(0, 4), await point(2, 2));
  await page.getByRole("button", { name: /只选本列/ }).click();
  const copy = page.getByRole("button", { name: "复制所选", exact: true });
  await copy.hover();
  await page.mouse.down();
  await page.mouse.move(1, 1);
  await page.mouse.up();
  await page.getByRole("button", { name: /还原选区/ }).click();
  await copy.focus();
  await page.keyboard.press("Enter");
  const expected = "第一组\n右侧 1 元\n预算 000921, A-101\n右侧 2 元\n验收";
  await expectCommand(page, {
    scope: "recognition",
    action: "copyScreenshotSelection",
    arguments: { sessionId: "toolbar-layout", revision: 0, text: expected },
  });
});

test("列选区之外的同排文字提示首行跨列，保留普通选区", async ({ page }) => {
  await mountScene(page, 1280, 720, { initialTool: "select" });
  await expect(page.getByLabel("图片检查画布")).toHaveAttribute(
    "data-frame-ready",
    "true",
  );
  const line = (text: string, x1: number, x2: number, y1: number) => ({
    text,
    x1,
    x2,
    y1,
    y2: y1 + 120,
  });
  await sendState(
    page,
    "recognition",
    textLayerState(0, [
      line("合并甲乙", 40, 520, 120),
      line("上丙", 600, 790, 120),
      line("下甲", 40, 220, 350),
      line("下乙", 280, 520, 350),
      line("下丙", 600, 790, 350),
    ]),
  );
  const glyphs = page.locator(".editor-selectable-text .image-text-glyphs");
  await expect(glyphs).toHaveCount(5);
  const from = (await glyphs.first().boundingBox())!;
  const to = (await glyphs.nth(2).boundingBox())!;
  await selectText(
    page,
    { x: from.x + 2, y: from.y + from.height / 2 },
    { x: to.x + to.width - 2, y: to.y + to.height / 2 },
  );
  await expect(page.getByRole("button", { name: "复制所选" })).toBeVisible();
  await expect(page.getByRole("button", { name: /只选本列/ })).toHaveCount(0);
  await expectTextCopy(page, "合并甲乙\n上丙\n下甲");
});

for (const clear of [false, true])
  test(`选列后打开右键菜单再${clear ? "清空" : "缩短"}选区不复制旧文本`, async ({
    page,
  }) => {
    const point = await mountTextRows(page, 2);
    await selectText(page, await point(0, 4), await point(2, 2));
    await page.getByRole("button", { name: /只选本列/ }).click();
    const inside = await point(1, 5);
    await page.mouse.click(inside.x, inside.y, { button: "right" });
    const buttons = page.getByRole("button", { name: "复制所选", exact: true });
    await expect(buttons).toHaveCount(2);
    if (clear)
      await page.evaluate(() => document.getSelection()?.removeAllRanges());
    else await page.keyboard.press("Shift+ArrowLeft");
    await expect(buttons).toHaveCount(clear ? 0 : 1);
    if (!clear) await expectTextCopy(page, "第一组\n预算 000921, A-101\n验");
  });

test("按列选取后可以直接拖选刚才排除的旁栏，再换一张图", async ({ page }) => {
  const point = await mountTextRows(page, 2);
  const select = async () => {
    await selectText(page, await point(0, 0), await point(2, 4));
    await page.getByRole("button", { name: /只选本列/ }).click();
    await expect(page.getByRole("button", { name: /还原选区/ })).toBeVisible();
  };
  await select();
  const b = (await page
    .locator(".editor-selectable-text")
    .getByText("右侧 1 元", { exact: true })
    .boundingBox())!;
  const y = b.y + b.height / 2;
  await dragText(
    page,
    "右侧 1 元",
    { x: b.x + 2, y },
    { x: b.x + b.width - 2, y },
  );
  await expect(
    page.getByRole("button", { name: /只选本列|还原选区/ }),
  ).toHaveCount(0);
  await select();
  await sendState(
    page,
    "recognition",
    textLayerState(1, [
      { text: "另一份文件", x1: 50, y1: 100, x2: 300, y2: 200 },
    ]),
  );
  await expect(page.getByText("项目验收第一组", { exact: true })).toHaveCount(
    0,
  );
  await expect(
    page.getByRole("button", { name: /复制所选|只选本列|还原选区/ }),
  ).toHaveCount(0);
  expect(await page.evaluate(() => document.getSelection()?.toString())).toBe(
    "",
  );
});

for (const columns of [1, 2])
  for (const reverse of [false, true]) {
    test(
      "截图取字在" +
        columns +
        "栏行尾留白内" +
        (reverse ? "反向" : "正向") +
        "停止",
      async ({ page }) => {
        const point = await mountTextRows(page, columns);
        await dragText(
          page,
          "项目验收第一组",
          await point(0, reverse ? 7 : 0),
          await point(0, reverse ? "left" : "right"),
        );
      },
    );
  }

test("截图取字缩放后保留行内空格、前导零与标点", async ({ page }) => {
  const point = await mountTextRows(page, 2, 1024);
  await dragText(
    page,
    "000921, A-101",
    await point(1, 3),
    await point(1, "right"),
  );
});

test("从金额反向快速拖至编号时跨过中间的跨行文字", async ({ page }) => {
  await checkSpanningLabel(page, false);
});

test("引擎给出完整读序时，跨排文字旁的留白不会选中另一排", async ({ page }) => {
  await checkSpanningLabel(page, true);
});

async function checkSpanningLabel(page: Page, ordered: boolean) {
  await mountScene(page, 1280, 720, { initialTool: "select" });
  await expect(page.getByLabel("图片检查画布")).toHaveAttribute(
    "data-frame-ready",
    "true",
  );
  const rows = [
    { text: "跨两行", x1: 340, x2: 490, y1: 101, y2: 158 },
    { text: "编号甲", x1: 80, x2: 230, y1: 100, y2: 140 },
    { text: "金额甲", x1: 640, x2: 790, y1: 100, y2: 140 },
    { text: "编号乙", x1: 80, x2: 230, y1: 141, y2: 158 },
    { text: "金额乙", x1: 640, x2: 790, y1: 141, y2: 158 },
  ];
  const lines = ordered
    ? rows.map((line, order) => ({ ...line, order }))
    : rows;
  await sendState(page, "recognition", textLayerState(0, lines));
  const point = async (text: string, end: boolean) => {
    const glyphs = page
      .locator(".editor-selectable-text")
      .getByText(text, { exact: true });
    await expect(glyphs).toBeVisible();
    const box = (await glyphs.boundingBox())!;
    return {
      x: end ? box.x + box.width - 1 : box.x + 1,
      y: box.y + box.height / 2,
    };
  };
  // 快速拖动时，首个移动事件已越过起点的行框。
  await dragText(
    page,
    "编号甲\n金额甲",
    await point("金额甲", true),
    await point("编号甲", false),
  );
  // 跨排框排在两行之前。在框外空隙松手，不应把首排内容带进次排。
  const start = await point("编号乙", false);
  const span = await point("跨两行", true);
  const gap = { x: span.x + 5, y: start.y };
  await dragText(page, "编号乙", start, gap);
  const right = await page
    .locator(".editor-selectable-text")
    .getByText("跨两行", { exact: true })
    .evaluate((el) => el.parentElement!.getBoundingClientRect().right);
  await dragText(page, "编号乙", start, await point("金额乙", true), {
    x: right + 4,
    y: start.y,
  });
  await dragText(page, "跨两行", await point("跨两行", false), span);
  if (ordered) {
    // 切到另一份按列阅读的样本前先收起刚才的选区。
    await page.mouse.click(right + 4, start.y);
    // 引擎按列给出读序。选区跨到右上角必须保留 DOM 中间的左下角。
    const columns = [rows[1]!, rows[3]!, rows[2]!, rows[4]!];
    // 编号甲排到首位，框的位置应保持不变。在文字被替换的同一帧
    // 取点，避免等到下一次绘制才测量，漏掉沿用旧位置的过渡。
    const before = await point("编号甲", false);
    const firstFrame = await page
      .locator(".editor-selectable-text")
      .evaluateHandle((root) => ({
        left: new Promise<number>((resolve) => {
          const observer = new MutationObserver(() => {
            const first = root.querySelector(".image-text-glyphs");
            if (first?.textContent !== "编号甲") return;
            observer.disconnect();
            resolve(first.getBoundingClientRect().left);
          });
          observer.observe(root, {
            subtree: true,
            childList: true,
            characterData: true,
          });
        }),
      }));
    await sendState(
      page,
      "recognition",
      textLayerState(
        0,
        columns.map((line, order) => ({ ...line, order })),
      ),
    );
    await expect(page.getByText("跨两行", { exact: true })).toHaveCount(0);
    expect(await firstFrame.evaluate((frame) => frame.left)).toBeCloseTo(
      before.x - 1,
      1,
    );
    await firstFrame.dispose();
    const end = await point("金额甲", true);
    await dragText(
      page,
      "编号甲\n编号乙\n金额甲",
      await point("编号甲", false),
      end,
      {
        x: end.x + 100,
        y: end.y,
      },
    );
  }
}

test("紧排小字拖出斜排金额框仍复制整条记录", async ({ page }) => {
  await mountScene(page, 1280, 720, { initialTool: "select" });
  await expect(page.getByLabel("图片检查画布")).toHaveAttribute(
    "data-frame-ready",
    "true",
  );
  const rows = [
    { text: "编号甲", x1: 160, x2: 310, y1: 100, y2: 140 },
    { text: "金额甲", x1: 575, x2: 725, y1: 109, y2: 149 },
    { text: "编号乙", x1: 160, x2: 310, y1: 141, y2: 157, parallelRow: 2 },
    { text: "金额乙", x1: 575, x2: 725, y1: 150, y2: 166, parallelRow: 2 },
    { text: "编号丙", x1: 160, x2: 310, y1: 156, y2: 172, parallelRow: 4 },
    { text: "金额丙", x1: 575, x2: 725, y1: 165, y2: 181, parallelRow: 4 },
  ];
  await sendState(page, "recognition", textLayerState(0, rows));
  const layer = page.locator(".editor-selectable-text");
  const id = layer.getByText("编号乙", { exact: true });
  const amount = layer.getByText("金额乙", { exact: true });
  await expect(id).toBeVisible();
  const start = (await id.boundingBox())!;
  const end = (await amount.boundingBox())!;
  const box = await amount.evaluate((el) => {
    const rect = el.parentElement!.getBoundingClientRect();
    return { right: rect.right, top: rect.top };
  });
  await dragText(
    page,
    "编号乙\n金额乙",
    { x: Math.floor(start.x + 1), y: start.y + start.height / 2 },
    { x: Math.ceil(end.x + end.width - 1), y: end.y + end.height / 2 },
    { x: box.right + 4, y: Math.ceil(box.top) },
  );
});

test("只选本列沿用小字斜排的编号与金额配对", async ({ page }) => {
  await mountScene(page, 2560, 1440, { initialTool: "select" });
  await expect(page.getByLabel("图片检查画布")).toHaveAttribute(
    "data-frame-ready",
    "true",
  );
  const rows = [
    { text: "编号甲", x1: 160, x2: 310, y1: 110, y2: 150 },
    { text: "金额甲", x1: 575, x2: 725, y1: 100, y2: 140 },
    { text: "编号乙", x1: 160, x2: 310, y1: 151, y2: 167, parallelRow: 2 },
    { text: "金额乙", x1: 575, x2: 725, y1: 141, y2: 157, parallelRow: 2 },
    { text: "编号丙", x1: 160, x2: 310, y1: 168, y2: 184, parallelRow: 4 },
    { text: "金额丙", x1: 575, x2: 725, y1: 158, y2: 174, parallelRow: 4 },
  ];
  await sendState(page, "recognition", textLayerState(0, rows));
  const layer = page.locator(".editor-selectable-text");
  const start = (await layer
    .getByText("编号乙", { exact: true })
    .boundingBox())!;
  const end = (await layer.getByText("编号丙", { exact: true }).boundingBox())!;
  await selectText(
    page,
    { x: Math.floor(start.x + 1), y: start.y + start.height / 2 },
    { x: Math.ceil(end.x + end.width - 1), y: end.y + end.height / 2 },
  );
  await page.getByRole("button", { name: "只选本列（2 行）" }).click();
  await expectTextCopy(page, "编号乙\n编号丙");
  await page.getByRole("button", { name: "还原选区（3 行）" }).click();
  expect(await page.evaluate(() => document.getSelection()?.toString())).toBe(
    "编号乙\n金额乙\n编号丙",
  );
});

test("截图取字反向拖到另一行时保留换行和首尾子串", async ({ page }) => {
  const point = await mountTextRows(page, 1);
  await dragText(
    page,
    "第一组\n预算 000921, A-101\n验收",
    await point(2, 2),
    await point(2, "left"),
    await point(0, 4),
  );
});

for (const [move, firstRight] of [
  ["正向", 360],
  ["反向", 360],
  ["折回栏间", 360],
  ["正向", 571],
  ["反向", 571],
] as const) {
  test(`横跨同排两栏后${move}，按越过的文字边界结束（${firstRight > 570 ? "行框重叠" : "行框分离"}）`, async ({
    page,
  }) => {
    const point = await mountTextRows(page, 2, 1280, firstRight);
    const other = page
      .locator(".editor-selectable-text")
      .getByText("右侧 1 元", { exact: true });
    const right = await other.evaluate((el) => {
      const glyphs = el.getBoundingClientRect();
      const box = el.parentElement!.getBoundingClientRect();
      const y = box.top + box.height / 2;
      return {
        end: { x: glyphs.right - 2, y },
        outside: { x: box.right + 4, y },
      };
    });
    const start = await point(0, 0);
    const both = "项目验收第一组\n右侧 1 元";
    if (move === "反向") {
      await dragText(page, both, right.end, start, await point(0, "left"));
    } else if (move === "正向") {
      await dragText(page, both, start, right.end, right.outside);
    } else {
      await dragText(
        page,
        "项目验收第一组",
        start,
        right.end,
        right.outside,
        await point(0, "right"),
      );
    }
  });
}

for (const reverse of [false, true]) {
  test(`上下行轻微重叠时在首行外侧${reverse ? "反" : "正"}向微调仍只选中首行`, async ({
    page,
  }) => {
    await mountScene(page, 1280, 720, { initialTool: "select" });
    await expect(page.getByLabel("图片检查画布")).toHaveAttribute(
      "data-frame-ready",
      "true",
    );
    const shift = reverse ? -5 : 5;
    await sendState(
      page,
      "recognition",
      textLayerState(0, [
        { text: "项目验收第一组", x1: 90, x2: 360, y1: 135, y2: 235 },
        { text: "右侧 1 元", x1: 570, x2: 840, y1: 135, y2: 235 },
        {
          text: "预算组 A-101",
          x1: 90 + shift,
          x2: 360 + shift,
          y1: 225,
          y2: 325,
        },
      ]),
    );
    const first = page
      .locator(".editor-selectable-text")
      .getByText("项目验收第一组", { exact: true });
    await expect(first).toBeVisible();
    const { start, edge, bottom } = await first.evaluate((el, reverse) => {
      const box = el.parentElement!.getBoundingClientRect();
      const glyphs = el.getBoundingClientRect();
      const y = box.top + box.height / 2;
      return {
        start: { x: reverse ? glyphs.right - 2 : glyphs.left + 2, y },
        edge: { x: reverse ? box.left - 4 : box.right + 4, y },
        bottom: box.bottom - 1,
      };
    }, reverse);
    await dragText(page, "项目验收第一组", start, edge, {
      x: edge.x,
      y: bottom,
    });
  });
}

for (const [third, quantityX] of [
  [false, null],
  [true, null],
  [true, 340],
  [true, 229],
  [true, 491],
] as const)
  for (const masked of [false, true]) {
    test(`${quantityX ? "三栏件数位于" + quantityX : "双栏"}斜拍金额越过下排中线${third ? "且第三排金额增高" : ""}${masked ? "且下方金额已遮挡" : ""}，拖到外侧仍复制同排`, async ({
      page,
    }) => {
      const excludeBoxes = masked
        ? [{ x: 655, y: 156, width: 120, height: 8 }]
        : [];
      await mountScene(
        page,
        1280,
        720,
        { initialTool: "select" },
        true,
        excludeBoxes,
      );
      const fields = [
        { text: "编号甲", x1: 80, x2: 230, y1: 100, y2: 140 },
        { text: "金额甲", x1: 640, x2: 790, y1: 109, y2: 151 },
        { text: "编号乙", x1: 80, x2: 230, y1: 141, y2: 157 },
        { text: "金额乙", x1: 640, x2: 790, y1: 152, y2: 168 },
        ...(third
          ? [
              { text: "编号丙", x1: 80, x2: 230, y1: 158, y2: 174 },
              { text: "金额丙", x1: 640, x2: 790, y1: 169, y2: 190 },
            ]
          : []),
      ]
        .flatMap((line) =>
          quantityX !== null && line.text.startsWith("编号")
            ? [
                line,
                {
                  ...line,
                  text: line.text.replace("编号", "件数"),
                  x1: quantityX,
                  x2: quantityX + 150,
                },
              ]
            : [line],
        )
        .map((line, order) => ({ ...line, order }));
      const state = textLayerState(0, fields);
      await sendState(page, "recognition", {
        ...state,
        screenshotSession: { ...state.screenshotSession, excludeBoxes },
      });
      const glyphs = page.locator(".editor-selectable-text .image-text-glyphs");
      await expect(glyphs).toHaveCount(fields.length - excludeBoxes.length);
      if (masked)
        await expect(page.getByText("金额乙", { exact: true })).toHaveCount(0);
      const { start, end, out } = await glyphs.evaluateAll(
        (items, amount) => {
          const a = items[0]!.getBoundingClientRect();
          const b = items[amount]!.getBoundingClientRect();
          const y = a.top + a.height / 2;
          return {
            start: { x: a.left + 1, y },
            end: { x: b.right - 1, y: b.top + b.height / 2 },
            out: {
              x:
                items[amount]!.parentElement!.getBoundingClientRect().right + 4,
              y,
            },
          };
        },
        quantityX ? 2 : 1,
      );
      await dragText(
        page,
        quantityX ? "编号甲\n件数甲\n金额甲" : "编号甲\n金额甲",
        start,
        end,
        out,
      );
    });
  }

for (const { title, top, footer, hideSecond } of [
  { title: "跨排标签下的小计与次排仅重叠一个像素", top: 110 },
  { title: "跨排标签与首排等高", top: 116 },
  { title: "小计下方还有独立合计", top: 110, footer: 190 },
  { title: "合计与第三排仅边缘相擦", top: 110, footer: 175 },
  {
    title: "遮挡起点下方的金额后仍可按对侧编号识别跨排标签",
    top: 116,
    hideSecond: true,
  },
]) {
  test(`${title}，回拖留白不选入编号`, async ({ page }) => {
    const excludeBoxes = hideSecond
      ? [{ x: 655, y: 144, width: 120, height: 10 }]
      : [];
    await mountScene(
      page,
      1280,
      720,
      { initialTool: "select" },
      true,
      excludeBoxes,
    );
    const fields = [
      { text: "跨两行", x1: 340, x2: 490, y1: top, y2: 156 },
      { text: "编号甲", x1: 80, x2: 230, y1: 100, y2: 140 },
      { text: "金额甲", x1: 640, x2: 790, y1: 100, y2: 140 },
      { text: "编号乙", x1: 80, x2: 230, y1: 141, y2: 158 },
      { text: "金额乙", x1: 640, x2: 790, y1: 141, y2: 158 },
      { text: "编号丙", x1: 80, x2: 230, y1: 159, y2: 176 },
      { text: "小计", x1: 340, x2: 490, y1: 157, y2: 174 },
      { text: "金额丙", x1: 640, x2: 790, y1: 159, y2: 176 },
      ...(footer
        ? [{ text: "合计", x1: 340, x2: 490, y1: footer, y2: footer + 32 }]
        : []),
    ].map((line, order) => ({ ...line, order }));
    const projection = textLayerState(0, fields);
    await sendState(page, "recognition", {
      ...projection,
      screenshotSession: { ...projection.screenshotSession, excludeBoxes },
    });
    const glyphs = page.locator(".editor-selectable-text .image-text-glyphs");
    await expect(glyphs).toHaveCount(fields.length - excludeBoxes.length);
    if (hideSecond)
      await expect(page.getByText("金额乙", { exact: true })).toHaveCount(0);
    const { start, end, gap } = await glyphs.evaluateAll((items) => {
      const a = items[1]!.getBoundingClientRect();
      const b = items[2]!.getBoundingClientRect();
      const y = a.top + a.height / 2;
      return {
        start: { x: b.right - 1, y },
        end: { x: a.left + 1, y },
        gap: {
          x: items[0]!.parentElement!.getBoundingClientRect().left - 4,
          y,
        },
      };
    });
    await dragText(page, "金额甲", start, end, gap);
  });
}
test("完整读序的细字栏上下错开时，拖过金额再到外侧仍保留实选的两栏", async ({
  page,
}) => {
  await mountScene(page, 2560, 1440, { initialTool: "select" });
  const fields = [
    { text: "编号甲", x1: 80, x2: 230, y1: 100, y2: 140 },
    { text: "金额甲", x1: 640, x2: 790, y1: 109, y2: 149 },
    { text: "编号乙", x1: 80, x2: 230, y1: 141, y2: 157 },
    { text: "金额乙", x1: 640, x2: 790, y1: 150, y2: 166 },
  ].map((line, order) => ({ ...line, order }));
  await sendState(page, "recognition", textLayerState(0, fields));
  const glyphs = page.locator(".editor-selectable-text .image-text-glyphs");
  await expect(glyphs).toHaveCount(4);
  const { left, right, out, back } = await glyphs.evaluateAll((items) => {
    const a = items[2]!.getBoundingClientRect();
    const b = items[3]!.getBoundingClientRect();
    const y = Math.ceil(b.top);
    return {
      left: { x: a.left + 1, y: a.top + a.height / 2 },
      right: { x: b.right - 1, y: b.top + b.height / 2 },
      out: { x: items[3]!.parentElement!.getBoundingClientRect().right + 4, y },
      back: { x: a.left - 4, y },
    };
  });
  const expected = "编号乙\n金额乙";
  await dragText(page, expected, left, right, out);
  // 从仍高亮的文字拖起会触发浏览器原生拖放。校准留白不能改写载荷。
  await page.evaluate(() =>
    document.addEventListener(
      "dragstart",
      (event) => {
        document.body.dataset.draggedText = event.dataTransfer
          ?.getData("text/plain")
          .replaceAll("\r\n", "\n");
        event.preventDefault();
      },
      { once: true },
    ),
  );
  await selectText(page, right, left, back);
  await expect(page.locator("body")).toHaveAttribute(
    "data-dragged-text",
    expected,
  );
  // 点一下收起旧选区，再从金额反向框选。
  await page.mouse.click(out.x, out.y);
  await dragText(page, expected, right, left, back);
});

for (const scenario of [
  {
    title: "按给定顺序跨过较低的件数栏，拖出金额右端不丢字段",
    columns: [80, 340, 640],
    fields: ["编号", "件数", "金额"],
    lowered: true,
  },
  {
    title: "引擎指定的中间两列交换位置，拖出末栏仍保留完整选区",
    columns: [80, 480, 280, 680],
    fields: ["编号", "件数", "说明", "金额"],
    lowered: false,
  },
]) {
  test(scenario.title, async ({ page }) => {
    await mountScene(page, 2560, 1440, { initialTool: "select" });
    const fields = scenario.fields.map((text, order) => {
      const x1 = scenario.columns[order]!;
      const y1 = scenario.lowered && order === 1 ? 151 : 140;
      return {
        text,
        order,
        x1,
        x2: x1 + 150,
        y1,
        y2: y1 + (scenario.lowered && order === 2 ? 32 : 20),
      };
    });
    await sendState(page, "recognition", textLayerState(0, fields));
    const glyphs = page.locator(".editor-selectable-text .image-text-glyphs");
    await expect(glyphs).toHaveCount(fields.length);
    const { start, amount, out } = await glyphs.evaluateAll((items) => {
      const first = items[0]!.getBoundingClientRect();
      const last = items[items.length - 1]!.getBoundingClientRect();
      const end =
        items[items.length - 1]!.parentElement!.getBoundingClientRect();
      const y = first.top + first.height / 2;
      return {
        start: { x: first.left + 1, y },
        amount: { x: last.right - 1, y },
        out: { x: end.right + 4, y },
      };
    });
    await dragText(page, scenario.fields.join("\n"), start, amount, out);
  });
}

test("快速跨过矮栏再退回栏间时仍保留中间字段", async ({ page }) => {
  await mountScene(page, 1280, 720, { initialTool: "select" });
  const fields = ["项目验收第一组", "件数 002", "合计 17 元"];
  await sendState(
    page,
    "recognition",
    textLayerState(
      0,
      fields.map((text, index) => ({
        text,
        x1: 70 + index * 290,
        x2: 340 + index * 290,
        y1: 135,
        y2: index ? 225 : 235,
      })),
    ),
  );
  const glyphs = page.locator(".editor-selectable-text .image-text-glyphs");
  await expect(glyphs).toHaveCount(3);
  const points = await glyphs.evaluateAll((items) => {
    const [first, middle, last] = items.map((el) =>
      el.parentElement!.getBoundingClientRect(),
    );
    const y = first.top + first.height / 2;
    return {
      start: { x: first.left + 2, y },
      jump: { x: items[2]!.getBoundingClientRect().right - 2, y, steps: 1 },
      out: { x: last.right + 4, y: first.bottom - 1, steps: 1 },
      back: { x: middle.right + 4, y: first.bottom - 1, steps: 1 },
    };
  });
  await dragText(
    page,
    "项目验收第一组\n件数 002",
    points.start,
    points.jump,
    points.out,
    points.back,
  );
});

for (const [reverse, finish] of [
  [false, "外侧"],
  [true, "外侧"],
  [false, "字尾留白"],
  [false, "子串"],
  [true, "子串"],
  [false, "未触及旁栏"],
  [true, "未触及旁栏"],
  [false, "折回零字"],
  [true, "折回零字"],
] as const) {
  test(`同排字框高度不同时，${reverse ? "反" : "正"}向拖选至${finish}`, async ({
    page,
  }) => {
    await mountScene(page, 1280, 720, { initialTool: "select" });
    await sendState(
      page,
      "recognition",
      textLayerState(0, [
        {
          text: "项目验收第一组",
          x1: 90,
          x2: 360,
          y1: 135,
          y2: reverse ? 225 : 235,
        },
        {
          text: "右侧 1 元",
          x1: finish === "未触及旁栏" ? 361 : 570,
          x2: finish === "未触及旁栏" ? 631 : 840,
          y1: 135,
          y2: reverse ? 235 : 225,
        },
        { text: "预算组 A-101", x1: 90, x2: 360, y1: 310, y2: 410 },
      ]),
    );
    const layer = page.locator(".editor-selectable-text");
    const endpoint = async (right: boolean) => {
      const line = layer.getByText(right ? "右侧 1 元" : "项目验收第一组", {
        exact: true,
      });
      await expect(line).toBeVisible();
      return line.evaluate((el, right) => {
        const box = el.parentElement!.getBoundingClientRect();
        const glyphs = el.getBoundingClientRect();
        const prefix = document.createRange();
        prefix.setStart(el.firstChild!, 2);
        prefix.collapse(true);
        const y = box.top + box.height / 2;
        return {
          second: prefix.getBoundingClientRect().x,
          innerEdge: right ? box.left : box.right,
          padding: box.right - 4,
          inside: { x: right ? glyphs.right - 2 : glyphs.left + 2, y },
          outside: { x: right ? box.right + 4 : box.left - 4, y },
          bottom: box.bottom,
        };
      }, right);
    };
    const start = await endpoint(reverse);
    const end = await endpoint(!reverse);
    const y = start.bottom - 1;
    if (finish === "未触及旁栏") {
      const sign = reverse ? -1 : 1;
      await dragText(
        page,
        reverse ? "右侧 1 元" : "项目验收第一组",
        start.inside,
        { x: start.innerEdge - 8 * sign, y },
        { x: start.innerEdge + 4 * sign, y },
      );
      return;
    }
    const path = [
      end.inside,
      end.outside,
      { x: end.outside.x, y: start.bottom - 1 },
    ];
    let expected = "项目验收第一组\n右侧 1 元";
    if (finish === "折回零字") {
      path.push({ x: end.innerEdge + (reverse ? -2 : 2), y });
      expected = reverse ? "右侧 1 元" : "项目验收第一组";
    }
    if (finish === "字尾留白")
      path.push({ x: end.padding, y: start.bottom - 1 });
    if (finish === "子串") {
      path.push(
        { x: end.second, y: end.inside.y },
        { x: end.second, y: start.bottom - 1 },
      );
      expected = reverse ? "验收第一组\n右侧 1 元" : "项目验收第一组\n右侧";
    }
    await dragText(page, expected, start.inside, ...path);
  });
}

test("截图取字在空隙中取消拖动后不会重新建立已清除的选区", async ({ page }) => {
  const point = await mountTextRows(page, 2);
  const a = await point(0, 0);
  const b = await point(0, "right");
  await page.mouse.move(a.x, a.y);
  await page.mouse.down();
  await page.mouse.move(b.x, b.y, { steps: 8 });
  const selection = () =>
    page.evaluate(() => document.getSelection()?.toString());
  await expect.poll(selection).toBe("项目验收第一组");
  await page.evaluate(() => {
    window.dispatchEvent(new PointerEvent("pointercancel"));
    document.getSelection()?.removeAllRanges();
  });
  await page.mouse.up();
  expect(await selection()).toBe("");
  await expect(
    page.getByRole("button", { name: "复制所选", exact: true }),
  ).toHaveCount(0);
});

test("默认文字可拖选，绘图和对象拖动优先，修订变化立即移除旧层", async ({
  page,
}) => {
  await mountScene(page, 1280, 720, { initialTool: "select" });
  const layerState = (revision: number) =>
    textLayerState(revision, [
      { text: "可选文字测试", x1: 100, y1: 100, x2: 500, y2: 200 },
      { text: "另一行文字", x1: 100, y1: 700, x2: 500, y2: 800 },
    ]);
  await sendState(page, "recognition", layerState(0));
  const first = page
    .locator(".editor-selectable-text")
    .getByText("可选文字测试", { exact: true });
  await expect(first).toBeVisible();
  await expect.poll(async () => (await first.boundingBox())?.y).toBe(120);
  const line = (await first.boundingBox())!;
  await page.mouse.move(line.x + 1, line.y + line.height / 2);
  await page.mouse.down();
  await page.mouse.move(line.x + line.width - 1, line.y + line.height / 2, {
    steps: 8,
  });
  await page.mouse.up();
  await expect
    .poll(() => page.evaluate(() => document.getSelection()?.toString()))
    .not.toBe("");
  const canvas = page.getByLabel("图片检查画布");
  await expect(canvas).toBeVisible();
  const box = (await canvas.boundingBox())!;
  await page.getByRole("button", { name: "矩形", exact: true }).click();
  await expect(page.locator(".image-text-layer")).toHaveCount(0);
  await page.mouse.move(box.x + 40, box.y + 10);
  await page.mouse.down();
  await page.mouse.move(box.x + 260, box.y + 60, { steps: 4 });
  await page.mouse.up();
  await expectCommand(page, {
    scope: "recognition",
    action: "notifyScreenshotRevision",
    arguments: { sessionId: "toolbar-layout", revision: 1 },
  });
  await page.getByRole("button", { name: "选择", exact: true }).click();
  await sendState(page, "recognition", layerState(1));
  await expect(first).toHaveCount(0);
  await expect(page.getByText("另一行文字", { exact: true })).toBeVisible();
  await page.mouse.move(box.x + 80, box.y + 10);
  await page.mouse.down();
  await page.mouse.move(box.x + 100, box.y + 20, { steps: 4 });
  await page.mouse.up();
  await expectCommand(page, {
    scope: "recognition",
    action: "notifyScreenshotRevision",
    arguments: { sessionId: "toolbar-layout", revision: 2 },
  });
  await expect(page.locator(".image-text-layer")).toHaveCount(0);
});

for (const inset of [10, 12]) {
  test(`就绪文字层避让初始裁剪顶边，${inset}px 命中处允许真实拖动`, async ({
    page,
  }) => {
    await mountScene(page, 1280, 720, { initialTool: "select", width: 800 });
    await sendState(page, "recognition", {
      isBusy: false,
      recognitionModes: readyImageRecognitionModes,
      input: {
        url: "/capture-scene.svg",
        mediaType: "image/png",
        byteLength: 4096,
      },
      screenshotSession: {
        sessionId: "toolbar-layout",
        revision: 0,
        sceneEditing: true,
      },
      textLayer: {
        status: "textlayer.ready",
        binding: { sessionId: "toolbar-layout", revision: 0 },
        image: {
          url: "/capture-scene.svg",
          mediaType: "image/png",
          byteLength: 4096,
        },
        lines: [
          { text: "顶边中央文字", x1: 450, y1: 20, x2: 550, y2: 70 },
          { text: "中部可选文字", x1: 100, y1: 300, x2: 400, y2: 400 },
        ],
      },
    });
    await expect(page.getByText("中部可选文字", { exact: true })).toBeVisible();
    await expect(page.getByText("顶边中央文字", { exact: true })).toHaveCount(
      0,
    );
    const canvas = page.getByLabel("图片检查画布");
    await expect
      .poll(() =>
        canvas.evaluate((element: HTMLCanvasElement) => {
          const data = element
            .getContext("2d")!
            .getImageData(element.width / 2 - 5, 0, 10, 6).data;
          let orange = 0;
          for (let i = 0; i < data.length; i += 4)
            if (
              data[i]! > 180 &&
              data[i + 1]! > 70 &&
              data[i + 1]! < 200 &&
              data[i + 2]! < 100
            )
              orange++;
          return orange;
        }),
      )
      .toBeGreaterThan(0);
    const box = (await canvas.boundingBox())!;
    const logicalHeight = await canvas.evaluate(
      (element: HTMLCanvasElement) => element.height,
    );
    const startY = box.y + (inset * box.height) / logicalHeight;
    await page.mouse.move(box.x + box.width / 2, startY);
    await page.mouse.down();
    await page.mouse.move(box.x + box.width / 2, startY + 30, { steps: 6 });
    await page.mouse.up();
    await expectCommand(page, {
      scope: "recognition",
      action: "notifyScreenshotRevision",
      arguments: { sessionId: "toolbar-layout", revision: 1 },
    });
    await expect(page.locator(".image-text-layer")).toHaveCount(0);
  });
}
