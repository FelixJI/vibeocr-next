import { expect, test, type Page } from "@playwright/test";
import { mountHost, readCommands, sendState, snapshot } from "./workbench-host";

// #505 空白工作区 Ctrl+V：与“从剪贴板”/“粘贴图片”按钮同一宿主命令。
// 只模拟原生边界；生产 React/路由/BridgeClient/runtime 在真实浏览器里跑。

const png = Buffer.from(
  "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=",
  "base64",
);

const ready = { isBusy: false, statusCode: "recognition.ready" };
const readClipboard = (scope: "recognition" | "imageEdit") => ({
  scope,
  action: "readClipboard",
  arguments: {},
});
const delivered = async (page: Page) =>
  (await readCommands(page)).map((command) => command.action);

const entries = [
  {
    scope: "recognition",
    entry: "/",
    width: 720,
    height: 576,
    button: "从剪贴板",
  },
  {
    scope: "recognition",
    entry: "/",
    width: 1380,
    height: 768,
    button: "从剪贴板",
  },
  {
    scope: "imageEdit",
    entry: "/#/imageEdit",
    width: 1100,
    height: 768,
    button: "粘贴图片",
  },
] as const;

for (const { scope, entry, width, height, button } of entries) {
  test(`${scope} 空舞台 ${width}×${height} Ctrl+V 只发一次读取，按钮与 Ctrl+O 照旧`, async ({
    page,
  }) => {
    await page.setViewportSize({ width, height });
    await mountHost(
      page,
      {
        ...snapshot,
        route: scope,
        features: { [scope]: ready },
      },
      entry,
    );
    await expect(page.getByText("等待图片")).toBeVisible();
    // 初始焦点在文档上：无需先定位按钮；快捷键提示挂在按钮 title。
    const paste = page.getByRole("button", { name: button, exact: true });
    await expect(paste).toBeInViewport();
    await expect(paste).toHaveAttribute("title", `${button} (Ctrl+V)`);
    // 按住不放：首个 keydown 读取一次，自动重复不再发第二条。
    await page.keyboard.down("Control");
    await page.keyboard.down("v");
    await page.keyboard.down("v");
    await page.keyboard.up("v");
    await page.keyboard.up("Control");
    await expect.poll(() => delivered(page)).toEqual(["readClipboard"]);
    expect(await readCommands(page)).toEqual([readClipboard(scope)]);
    expect(await page.evaluate(() => document.activeElement?.tagName)).toBe(
      "BODY",
    );
    // 按钮与 Ctrl+O 打开入口照旧（也作为“没有多发命令”的同步点）。
    await paste.click();
    await page.keyboard.press("Control+o");
    await expect
      .poll(() => delivered(page))
      .toEqual(["readClipboard", "readClipboard", "selectImage"]);
  });
}

test("忙碌时不读取，读取失败后空舞台仍在可再次按键", async ({ page }) => {
  await mountHost(page, { ...snapshot, features: { recognition: ready } });
  await page.keyboard.press("Control+v");
  await expect.poll(() => delivered(page)).toEqual(["readClipboard"]);
  await sendState(page, "recognition", {
    isBusy: true,
    statusCode: "recognition.running",
  });
  await expect(
    page.getByRole("button", { name: "取消", exact: true }),
  ).toBeEnabled();
  await page.keyboard.press("Control+v");
  // 剪贴板没有图片：宿主报导入失败，空舞台保持，再次按键照常重试。
  await sendState(page, "recognition", {
    isBusy: false,
    statusCode: "recognition.inputFailed",
    importError: "empty",
  });
  await expect(page.getByText(/没有可导入的图片或文字/)).toBeVisible();
  await expect(page.getByText("等待图片")).toBeVisible();
  await page.keyboard.press("Control+v");
  await expect
    .poll(() => delivered(page))
    .toEqual(["readClipboard", "readClipboard"]);
});

test("缺少剪贴板能力时不读取", async ({ page }) => {
  await mountHost(page, {
    ...snapshot,
    capabilities: snapshot.capabilities.filter(
      (capability) => capability !== "recognition.clipboard",
    ),
    features: { recognition: ready },
  });
  await expect(
    page.getByRole("button", { name: "从剪贴板", exact: true }),
  ).toBeDisabled();
  await page.keyboard.press("Control+v");
  await page.keyboard.press("Control+o");
  await expect.poll(() => delivered(page)).toEqual(["selectImage"]);
});

test("已载入图片的编辑页：文档焦点与画布焦点的 Ctrl+V 都不换图", async ({
  page,
}) => {
  await page.route("**/edit-input.png", (route) =>
    route.fulfill({ contentType: "image/png", body: png }),
  );
  await mountHost(
    page,
    {
      ...snapshot,
      route: "imageEdit",
      features: {
        imageEdit: {
          isBusy: false,
          statusCode: "recognition.completed",
          input: {
            url: "/edit-input.png",
            mediaType: "image/png",
            byteLength: png.length,
          },
        },
      },
    },
    "/#/imageEdit",
  );
  const canvas = page.getByLabel("图片检查画布");
  await expect(canvas).toBeVisible();
  await expect(
    page.getByRole("button", { name: "粘贴图片", exact: true }),
  ).toHaveAttribute("title", "粘贴图片");
  // 已载入图片、焦点在文档：不隐式换图。
  await page.keyboard.press("Control+v");
  // 画布持有焦点：编辑器自己的对象粘贴先消费按键。
  await canvas.focus();
  await page.keyboard.press("Control+v");
  // Ctrl+O 打开入口照旧（也作为“没有发出读取”的同步点）。
  await page.keyboard.press("Control+o");
  await expect.poll(() => delivered(page)).toEqual(["selectImage"]);
});

test("输入控件、输入法与弹出菜单让路，菜单关闭后空舞台恢复读取", async ({
  page,
}) => {
  await mountHost(page, { ...snapshot, features: { recognition: ready } });
  await expect(page.getByText("等待图片")).toBeVisible();
  // 文字粘贴交回输入控件与可编辑区域。
  await page.evaluate(() => {
    const input = document.createElement("input");
    input.id = "paste-probe";
    const rich = document.createElement("div");
    rich.id = "paste-probe-rich";
    rich.contentEditable = "true";
    document.body.append(input, rich);
    input.focus();
  });
  await page.keyboard.press("Control+v");
  await page.locator("#paste-probe-rich").focus();
  await page.keyboard.press("Control+v");
  await page.evaluate(() => {
    document.querySelector("#paste-probe")?.remove();
    document.querySelector("#paste-probe-rich")?.remove();
  });
  // 输入法组合中的 Ctrl+V 不触发。
  await page.locator("body").dispatchEvent("keydown", {
    key: "v",
    ctrlKey: true,
    isComposing: true,
    bubbles: true,
    cancelable: true,
  });
  // 弹出菜单打开时键盘交给菜单；关闭后空舞台恢复读取。
  await page.getByRole("button", { name: "编辑导入", exact: true }).click();
  const item = page.getByRole("menuitem", { name: "粘贴编辑" });
  await expect(item).toBeVisible();
  await page.keyboard.press("Control+v");
  await page.keyboard.press("Escape");
  await expect(item).toHaveCount(0);
  await page.keyboard.press("Control+v");
  await expect.poll(() => delivered(page)).toEqual(["readClipboard"]);
  expect(await readCommands(page)).toEqual([readClipboard("recognition")]);
});

test("截图现场窗与钉图窗的空舞台不读取", async ({ page }) => {
  await page.route("https://app.vibeocr/**", async (route) => {
    const url = new URL(route.request().url());
    const response = await page.request.get(url.pathname);
    await route.fulfill({ response });
  });
  for (const entry of [
    "https://app.vibeocr/#/imageEdit?scene=1",
    "https://app.vibeocr/#/imageEdit?pin=1",
  ]) {
    await mountHost(
      page,
      {
        ...snapshot,
        route: "imageEdit",
        capabilities: [
          "recognition.annotation",
          "recognition.screenshotSession",
        ],
        features: {
          recognition: ready,
          imageEdit: {
            isBusy: false,
            statusCode: "recognition.session",
            input: null,
          },
          pinEdit: {
            isBusy: false,
            statusCode: "pinEdit.applied",
            input: null,
          },
        },
      },
      entry,
      false,
    );
    await expect(page.getByText("等待图片")).toBeVisible();
    await page.keyboard.press("Control+v");
    // 这两类窗口没有文档级读取入口：按两帧后命令列表仍为空。
    await page.evaluate(
      () =>
        new Promise<void>((resolve) =>
          requestAnimationFrame(() => requestAnimationFrame(() => resolve())),
        ),
    );
    expect(await delivered(page)).toEqual([]);
  }
});
