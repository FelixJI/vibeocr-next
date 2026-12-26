import { expect, test, type Page } from "@playwright/test";
import {
  expectCommand,
  mountHost,
  readyImageRecognitionModes,
  sendState,
  snapshot,
} from "./workbench-host";

const binding = { sessionId: "tall-layer", revision: 0 };
const image = {
  url: "/tall-layer.svg",
  mediaType: "image/png",
  byteLength: 500,
};
const lines = Array.from({ length: 2000 }, (_, index) => ({
  text: "订单 ００" + String(index).padStart(4, "0"),
  x1: 30,
  x2: 540,
  y1: 0.5 * index,
  y2: 0.5 * index + 0.4,
  score: 0.92,
  order: index,
}));
const json = JSON.stringify(lines);
function stateFor(url: string, session = binding) {
  return {
    isBusy: false,
    recognitionModes: readyImageRecognitionModes,
    input: image,
    screenshotSession: session,
    textLayer: {
      status: "textlayer.ready",
      binding: session,
      image: { ...image, url: "/text-layer-preview.svg" },
      lines: [],
      lineCount: lines.length,
      linesResource: {
        url,
        mediaType: "application/json",
        byteLength: Buffer.byteLength(json),
      },
    },
  };
}
const preview =
  '<svg xmlns="http://www.w3.org/2000/svg" width="800" height="1600"><rect width="800" height="1600" fill="white"/></svg>';
async function open(
  page: Page,
  route: "recognition" | "imageEdit",
  url: string,
  ownPreview = false,
  picture = preview,
) {
  await page.route(
    ownPreview
      ? "**/tall-layer.svg"
      : /\/(tall-layer|text-layer-preview)\.svg$/,
    (route) =>
      route.fulfill({
        contentType: "image/svg+xml",
        body: picture,
      }),
  );
  await mountHost(page, {
    ...snapshot,
    route,
    capabilities: ["recognition.annotation", "recognition.screenshotSession"],
    features: { [route]: stateFor(url) },
  });
  if (route === "recognition")
    await page.getByRole("button", { name: "编辑图片", exact: true }).click();
}
const resourcePath = "/__resource/0123456789abcdef0123456789abcdef";

for (const scope of ["recognition", "imageEdit"] as const)
  test(
    scope + " 长截图从本机资源取全 2000 行并复制末尾两行",
    async ({ page, baseURL }) => {
      const url = new URL(resourcePath, baseURL).href;
      let reads = 0;
      await page.route(url, (route) => {
        reads++;
        return route.fulfill({ contentType: "application/json", body: json });
      });
      await open(page, scope, url);
      const glyphs = page.locator(".image-text-glyphs");
      await expect(glyphs).toHaveCount(lines.length);
      expect(await glyphs.allTextContents()).toEqual(
        lines.map((line) => line.text),
      );
      await sendState(page, scope, stateFor(url));
      const text = await glyphs.evaluateAll((nodes) => {
        const selection = window.getSelection()!;
        const end = nodes.at(-1)!.firstChild!;
        selection.setBaseAndExtent(
          nodes.at(-2)!.firstChild!,
          0,
          end,
          end.textContent!.length,
        );
        return selection.toString();
      });
      expect(text).toBe(
        lines
          .slice(-2)
          .map((line) => line.text)
          .join("\n"),
      );
      await page.getByRole("button", { name: "复制所选", exact: true }).click();
      await expectCommand(page, {
        scope,
        action: "copyScreenshotSelection",
        arguments: { ...binding, text },
      });
      expect(reads).toBe(1);
    },
  );

for (const scope of ["recognition", "imageEdit"] as const)
  test(scope + " 首次横拖取字时画布不移动也不带出下一排", async ({ page }) => {
    await page.setViewportSize({ width: 1080, height: 730 });
    await page.route("**/tall-layer.svg", (route) =>
      route.fulfill({
        contentType: "image/svg+xml",
        body: '<svg xmlns="http://www.w3.org/2000/svg" width="900" height="400"><rect width="900" height="400" fill="white"/></svg>',
      }),
    );
    const fields = ["编号007", "1250.00", "编号008", "120.30"].map(
      (text, index) => {
        const x1 = index % 2 === 0 ? 40 : 580;
        const y1 = index < 2 ? 100 : 160;
        return { text, x1, y1, x2: x1 + 120, y2: y1 + 25, score: 0.96 };
      },
    );
    await mountHost(page, {
      ...snapshot,
      route: scope,
      capabilities: ["recognition.annotation", "recognition.screenshotSession"],
      features: {
        [scope]: {
          isBusy: false,
          recognitionModes: readyImageRecognitionModes,
          input: image,
          screenshotSession: binding,
          textLayer: {
            status: "textlayer.ready",
            binding,
            image,
            lines: fields,
          },
        },
      },
    });
    if (scope === "recognition")
      await page.getByRole("button", { name: "编辑图片", exact: true }).click();
    const glyphs = page.locator(".editor-selectable-text .image-text-glyphs");
    await expect(glyphs).toHaveCount(4);
    const start = (await glyphs.first().boundingBox())!;
    const end = (await glyphs.nth(1).boundingBox())!;
    await page.mouse.move(start.x + 1, start.y + start.height / 2);
    await page.mouse.down();
    await page.mouse.move(end.x + end.width - 1, end.y + end.height / 2, {
      steps: 12,
    });
    await page.mouse.up();
    const text = "编号007\n1250.00";
    expect.soft(await glyphs.first().boundingBox()).toEqual(start);
    expect(await page.evaluate(() => getSelection()?.toString())).toBe(text);
    await page.getByRole("button", { name: "复制所选", exact: true }).click();
    await expectCommand(page, {
      scope,
      action: "copyScreenshotSelection",
      arguments: { ...binding, text },
    });
  });

test("过长选区切换为单列后可以复制且清除旧提示", async ({ page, baseURL }) => {
  const url = new URL(resourcePath, baseURL).href;
  const body = JSON.stringify(
    lines.map((line, i) => ({
      ...line,
      x1: 30 + 500 * (i % 2),
      x2: 440 + 500 * (i % 2),
      y1: Math.floor(i / 2),
      y2: Math.floor(i / 2) + 0.8,
    })),
  );
  await page.route(url, (route) =>
    route.fulfill({ contentType: "application/json", body }),
  );
  await page.route(/\/(tall-layer|text-layer-preview)\.svg$/, (route) =>
    route.fulfill({ contentType: "image/svg+xml", body: preview }),
  );
  const state = stateFor(url);
  state.textLayer.linesResource.byteLength = Buffer.byteLength(body);
  await mountHost(page, {
    ...snapshot,
    route: "imageEdit",
    capabilities: ["recognition.annotation", "recognition.screenshotSession"],
    features: { imageEdit: state },
  });
  const glyphs = page.locator(".image-text-glyphs");
  await expect(glyphs).toHaveCount(lines.length);
  await glyphs.evaluateAll((nodes) => {
    const end = nodes.at(-2)!.firstChild!;
    getSelection()!.setBaseAndExtent(
      nodes[0]!.firstChild!,
      0,
      end,
      end.textContent!.length,
    );
  });
  const copy = page.getByRole("button", { name: "复制所选", exact: true });
  const warning = page.getByText(/所选文字过长/);
  await copy.click();
  await expect(warning).toBeVisible();
  await page.getByRole("button", { name: "只选本列（1000 行）" }).click();
  await expect(warning).toHaveCount(0);
  await copy.click();
  const text = lines
    .filter((_, i) => i % 2 === 0)
    .map((line) => line.text)
    .join("\n");
  await expectCommand(page, {
    scope: "imageEdit",
    action: "copyScreenshotSelection",
    arguments: { ...binding, text },
  });
});

test("超过桌面复制上限时保留高亮，提示用 Ctrl+C 且不发送超限命令", async ({
  page,
  baseURL,
}) => {
  const url = new URL(resourcePath, baseURL).href;
  await page.route(url, (route) =>
    route.fulfill({ contentType: "application/json", body: json }),
  );
  await page.setViewportSize({ width: 1280, height: 840 });
  await open(
    page,
    "imageEdit",
    url,
    false,
    preview.replace('width="800" height="1600"', 'width="336" height="23544"'),
  );
  const glyphs = page.locator(".image-text-glyphs");
  await expect(glyphs).toHaveCount(lines.length);
  const expected = lines.map((line) => line.text).join("\n");
  // 这份选区仍放得进桥消息，宿主对单次复制的文字另有限制。
  expect(expected.length).toBeGreaterThan(16_384);
  expect(Buffer.byteLength(JSON.stringify(expected))).toBeLessThan(
    64 * 1024 - 1024,
  );
  await glyphs.evaluateAll((nodes) => {
    const end = nodes.at(-1)!.firstChild!;
    document
      .getSelection()!
      .setBaseAndExtent(nodes[0]!.firstChild!, 0, end, end.textContent!.length);
    window.addEventListener(
      "copy",
      (ev) => {
        if (!ev.defaultPrevented)
          document.body.dataset.copied =
            document.getSelection()?.toString() ?? "";
        ev.preventDefault();
      },
      { once: true },
    );
  });
  await page.getByRole("button", { name: "复制所选", exact: true }).click();
  const warning = page.getByText(/所选文字过长.*Ctrl\+C/);
  await expect(warning).toBeVisible();
  await expect(warning).toBeInViewport();
  expect(
    await page.evaluate(() =>
      (
        window as Window & { __testHost: { commands: { action: string }[] } }
      ).__testHost.commands.map((c) => c.action),
    ),
  ).not.toContain("copyScreenshotSelection");
  await page.keyboard.press("Control+c");
  await expect(page.locator("body")).toHaveAttribute("data-copied", expected);
  await page.evaluate(() => getSelection()?.removeAllRanges());
  await expect(warning).toHaveCount(0);
});

for (const scope of ["recognition", "imageEdit"] as const)
  test(
    scope + " 长图取字支持连续鼠标选行、平移和返回画布",
    async ({ page, baseURL }) => {
      const url = new URL(resourcePath, baseURL).href;
      const data = Array.from({ length: 840 }, (_, i) => ({
        text: "仓库清点 数量 " + (i + 1) + " 件",
        x1: 60,
        x2: i === 0 ? 410 : 705,
        y1: ((i + 0.2) * 1000) / 840,
        y2: ((i + 0.85) * 1000) / 840,
        order: null,
        score: 0.98,
      }));
      const body = JSON.stringify(data);
      const imageBody =
        '<svg xmlns="http://www.w3.org/2000/svg" width="336" height="23544"><rect width="336" height="23544" fill="white"/></svg>';
      let reads = 0,
        pictures = 0;
      let release!: () => void;
      const wait = new Promise<void>((resolve) => {
        release = resolve;
      });
      await page.route(url, async (route) => {
        reads++;
        if (scope === "recognition") await wait;
        return route.fulfill({ contentType: "application/json", body });
      });
      await page.route(/\/(tall-layer|text-layer-preview)\.svg$/, (route) => {
        pictures++;
        return route.fulfill({ contentType: "image/svg+xml", body: imageBody });
      });
      const state = stateFor(url);
      state.textLayer.lineCount = data.length;
      state.textLayer.linesResource.byteLength = Buffer.byteLength(body);
      await page.setViewportSize({ width: 800, height: 720 });
      await mountHost(page, {
        ...snapshot,
        route: scope,
        capabilities: [
          "recognition.annotation",
          "recognition.screenshotSession",
        ],
        features: { [scope]: state },
      });
      const glyphs = page.locator(".editor-selectable-text .image-text-glyphs");
      if (scope === "recognition") {
        await page
          .getByRole("button", { name: "编辑图片", exact: true })
          .click();
        await page.getByRole("button", { name: "收起图片预览" }).click();
        release();
        await expect(glyphs).toHaveCount(840);
        const results = page.getByRole("region", {
          name: "识别结果",
          exact: true,
        });
        const grid = page.locator(".inspection-grid");
        await expect.soft
          .poll(
            async () =>
              (await results.boundingBox())!.width /
              (await grid.boundingBox())!.width,
          )
          .toBeGreaterThan(0.95);
        await page.getByRole("button", { name: "展开图片预览" }).click();
      }
      await expect(glyphs).toHaveCount(840);
      const viewport = page.getByLabel("图片视口", { exact: true });
      const copy = page.getByRole("button", { name: "复制所选", exact: true });
      for (const index of [0, 831]) {
        const target = glyphs.nth(index);
        await target.scrollIntoViewIfNeeded();
        const box = (await target.boundingBox())!;
        expect(box.height).toBeGreaterThanOrEqual(12);
        const y = box.y + box.height / 2;
        await page.mouse.move(box.x + 1, y);
        await page.mouse.down();
        const lineWidth = await target.evaluate(
          (element) => element.parentElement!.getBoundingClientRect().width,
        );
        await page.mouse.move(box.x + Math.min(box.width, lineWidth) - 1, y, {
          steps: 9,
        });
        await page.mouse.up();
        expect(await page.evaluate(() => getSelection()?.toString())).toBe(
          data[index].text,
        );
        await copy.click();
        await expectCommand(page, {
          scope,
          action: "copyScreenshotSelection",
          arguments: { ...binding, text: data[index].text },
        });
      }
      const g = glyphs.nth(831);
      await g.scrollIntoViewIfNeeded();
      const z = page.getByLabel("显示缩放", { exact: true });
      const initialHeight = (await g.boundingBox())!.height;
      await z.selectOption("2");
      await expect
        .poll(async () => (await g.boundingBox())!.height)
        .toBeGreaterThan(initialHeight * 1.8);
      await expect(g).toBeInViewport({ ratio: 0.5 });
      await z.selectOption("1");
      await expect
        .poll(async () => (await g.boundingBox())!.height)
        .toBeCloseTo(initialHeight, 1);
      await expect(g).toBeInViewport({ ratio: 0.5 });
      const previous = await viewport.evaluate((el) => el.scrollTop);
      expect(previous).toBeGreaterThan(10000);
      await viewport.focus();
      await page.keyboard.down("Space");
      const bounds = (await viewport.boundingBox())!;
      await page.mouse.move(bounds.x + 60, bounds.y + 50);
      await page.mouse.down();
      await page.mouse.move(bounds.x + 60, bounds.y + 90, { steps: 4 });
      await page.mouse.up();
      await page.keyboard.up("Space");
      await expect
        .poll(() => viewport.evaluate((el) => el.scrollTop))
        .toBe(previous - 40);
      await page
        .getByRole("button", { name: "返回编辑画布", exact: true })
        .click();
      await expect(page.getByLabel("图片检查画布")).toBeVisible();
      await expect(copy).toHaveCount(0);
      await page.getByRole("button", { name: "长图取字", exact: true }).click();
      await expect(glyphs).toHaveCount(840);
      await expect(copy).toBeDisabled();
      expect([reads, pictures]).toEqual([1, 2]);
    },
  );

test("恢复取字时等候原图，读取失败后可以单独重读原图", async ({
  page,
  baseURL,
}) => {
  const url = new URL(resourcePath, baseURL).href;
  let reads = 0,
    previews = 0,
    originals = 0;
  await page.route(url, (route) => {
    reads++;
    return route.fulfill({ contentType: "application/json", body: json });
  });
  await page.route("**/text-layer-preview.svg", (route) => {
    previews++;
    return route.fulfill({ contentType: "image/svg+xml", body: preview });
  });
  let release!: () => void;
  const wait = new Promise<void>((resolve) => {
    release = resolve;
  });
  await page.route("**/tall-layer.svg", async (route) => {
    originals++;
    if (originals === 1) {
      await wait;
      return route.fulfill({ status: 404 });
    }
    return route.fulfill({ contentType: "image/svg+xml", body: preview });
  });
  const ready = page.waitForResponse("**/text-layer-preview.svg");
  await mountHost(page, {
    ...snapshot,
    route: "imageEdit",
    capabilities: ["recognition.annotation", "recognition.screenshotSession"],
    features: { imageEdit: stateFor(url) },
  });
  const glyphs = page.locator(".image-text-glyphs");
  try {
    await ready;
    await expect.poll(() => originals).toBe(1);
    await expect(
      page.getByText("正在读取文字层…", { exact: true }).first(),
    ).toBeVisible();
    await expect(page.getByText(/在图片上拖动选择文字/)).toHaveCount(0);
    await expect(glyphs).toHaveCount(0);
  } finally {
    release();
  }
  const retry = page.getByRole("button", { name: "重新读取原图" });
  await expect(retry).toBeVisible();
  await expect(
    page.getByText("原图读取失败。", { exact: true }).first(),
  ).toBeVisible();
  await expect(glyphs).toHaveCount(0);
  await sendState(page, "imageEdit", stateFor(url));
  await retry.click();
  await expect(glyphs).toHaveCount(2000);
  expect(await glyphs.allTextContents()).toEqual(
    lines.map((line) => line.text),
  );
  expect([originals, previews, reads]).toEqual([2, 1, 1]);
  await expect(retry).toHaveCount(0);
});

test("文字行已读取但配套图片失败时只重读图片", async ({ page, baseURL }) => {
  const url = new URL(resourcePath, baseURL).href;
  let reads = 0,
    loads = 0;
  await page.route(url, (route) => {
    reads++;
    return route.fulfill({ contentType: "application/json", body: json });
  });
  let release!: () => void;
  const wait = new Promise<void>((resolve) => {
    release = resolve;
  });
  await page.route("**/text-layer-preview.svg", async (route) => {
    loads++;
    if (loads === 1) {
      await wait;
      return route.fulfill({ status: 404 });
    }
    return route.fulfill({ contentType: "image/svg+xml", body: preview });
  });
  await open(page, "imageEdit", url, true);
  const retry = page.getByRole("button", { name: "重新读取文字层" });
  const glyphs = page.locator(".image-text-glyphs");
  await expect.poll(() => loads).toBe(1);
  try {
    await expect(
      page.getByText("正在读取文字层…", { exact: true }).first(),
    ).toBeVisible();
    await expect(page.getByText(/在图片上拖动选择文字/)).toHaveCount(0);
    await expect(glyphs).toHaveCount(0);
  } finally {
    release();
  }
  await expect(retry).toBeVisible();
  const stage = page.getByLabel("图片视口", { exact: true });
  await stage.focus();
  await page.keyboard.down("Space");
  await page.getByRole("button", { name: "切换主题" }).focus();
  await page.keyboard.up("Space");
  await expect(page.getByText(/在图片上拖动选择文字/)).toHaveCount(0);
  await expect(retry).toBeVisible();
  await expect(stage).not.toHaveClass(/is-panning/);
  await expect(glyphs).toHaveCount(0);
  await sendState(page, "imageEdit", stateFor(url));
  expect(loads).toBe(1);
  await retry.click();
  await expect(glyphs).toHaveCount(lines.length);
  expect(loads).toBe(2);
  expect(reads).toBe(1);
});

test("损坏的文字层整体拒绝，显式重读不会再识别", async ({ page, baseURL }) => {
  const url = new URL(resourcePath, baseURL).href;
  let reads = 0;
  await page.route(url, (route) => {
    reads++;
    if (reads === 1) return route.fulfill({ status: 404 });
    return route.fulfill({
      contentType: "application/json",
      body: reads === 2 ? json.replace('"x2":540', '"x2":0.5') : json,
    });
  });
  await open(page, "imageEdit", url);
  const retry = page.getByRole("button", { name: "重新读取文字层" });
  const glyphs = page.locator(".image-text-glyphs");
  for (const attempt of [1, 2]) {
    await expect(retry).toBeVisible();
    await expect(glyphs).toHaveCount(0);
    await sendState(page, "imageEdit", stateFor(url));
    expect(reads).toBe(attempt);
    await retry.click();
    await expect.poll(() => reads).toBe(attempt + 1);
  }
  await expect(glyphs).toHaveCount(lines.length);
  await expect(retry).toHaveCount(0);
  expect(
    await page.evaluate(() =>
      (
        window as Window & { __testHost: { commands: { action: string }[] } }
      ).__testHost.commands.map((c) => c.action),
    ),
  ).not.toContain("prepareScreenshotTextLayer");
});

test("读取长截图途中换图只保留新会话的短文字", async ({ page, baseURL }) => {
  const url = new URL(resourcePath, baseURL).href;
  let release!: () => void;
  const wait = new Promise<void>((resolve) => {
    release = resolve;
  });
  await page.route(url, async (route) => {
    await wait;
    await route.fulfill({ contentType: "application/json", body: json });
  });
  await open(page, "imageEdit", url);
  await expect(
    page.getByText("正在读取文字层…", { exact: true }).first(),
  ).toBeVisible();
  const session = { sessionId: "next-image", revision: 0 };
  await sendState(page, "imageEdit", {
    ...stateFor(url, session),
    textLayer: {
      binding: session,
      status: "textlayer.ready",
      image,
      lines: [{ text: "新图", x1: 10, x2: 250, y1: 60, y2: 100 }],
    },
  });
  const glyphs = page.locator(".image-text-glyphs");
  await expect(glyphs).toHaveText(["新图"]);
  release();
  await expect(glyphs).toHaveText(["新图"]);
});

test("遮挡唯一无读序的行后，复制保留桌面投影中的同行字段顺序", async ({
  page,
}) => {
  await page.route("**/tall-layer.svg", (route) =>
    route.fulfill({ contentType: "image/svg+xml", body: preview }),
  );
  // 原始批次缺少完整 order。桌面按几何排成编号、金额、备注。
  // 遮挡备注后其余两行恰好都有 order，不能再据此交换两列。
  const input = {
    isBusy: false,
    recognitionModes: readyImageRecognitionModes,
    input: image,
    screenshotSession: {
      ...binding,
      excludeBoxes: [{ x: 10, y: 480, width: 880, height: 160 }],
    },
    textLayer: {
      status: "textlayer.ready",
      binding,
      image,
      lines: [
        { text: "007", x1: 40, y1: 112.5, x2: 240, y2: 152.5, order: 3 },
        { text: "168.50", x1: 640, y1: 110, x2: 890, y2: 150, order: 1 },
        { text: "备注", x1: 40, y1: 500, x2: 250, y2: 580, order: null },
      ],
    },
  };
  await mountHost(page, {
    ...snapshot,
    route: "imageEdit",
    capabilities: ["recognition.annotation", "recognition.screenshotSession"],
    features: { imageEdit: input },
  });
  const glyphs = page.locator(".image-text-glyphs");
  await expect(glyphs).toHaveText(["007", "168.50"]);
  await glyphs.evaluateAll((nodes) => {
    const end = nodes[1]!.firstChild!;
    document
      .getSelection()!
      .setBaseAndExtent(nodes[0]!.firstChild!, 0, end, end.textContent!.length);
  });
  await page.getByRole("button", { name: "复制所选", exact: true }).click();
  await expectCommand(page, {
    scope: "imageEdit",
    action: "copyScreenshotSelection",
    arguments: { ...binding, text: "007\n168.50" },
  });
});
