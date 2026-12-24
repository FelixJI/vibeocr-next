import { expect, test, type Page } from "@playwright/test";
import {
  expectCommand,
  mountHost,
  sendState,
  snapshot,
} from "./workbench-host";

async function mountLongResult(page: Page, width = 336, height = 23544) {
  const pitch = (height - 24) / 840;
  // 相邻两行的识别文字相同。中间缺框，图层的显示顺序与宿主行号不同。
  const lines = Array.from({ length: 840 }, (_, index) => {
    const y = Math.round(index * pitch) + 10;
    return {
      text:
        index === 830 || index === 831
          ? "发货单号 88001"
          : `第 ${index + 1} 行`,
      score: index === 831 ? 0.63 : 0.94,
      bbox:
        index === 1
          ? null
          : [
              (24 / width) * 1000,
              (y / height) * 1000,
              (210 / width) * 1000,
              ((y + 17) / height) * 1000,
            ],
    };
  });
  const raw = lines.map(({ text }) => text).join("\n");
  const result = lines.map((_, index) => {
    const y = Math.round(index * pitch) + 10;
    return `<g transform="translate(24 ${y})"><rect width="17" height="17" fill="rgb(${index % 256},${Math.floor(index / 256) * 64},80)"/><text x="24" y="14" font-size="16">${index + 1} · ID ${index === 831 ? "88OO1" : "88001"}</text></g>`;
  });
  await page.route("/input.svg", (route) =>
    route.fulfill({
      contentType: "image/svg+xml",
      body: '<svg xmlns="http://www.w3.org/2000/svg" width="120" height="90"/>',
    }),
  );
  await page.route(/\/(frozen|replacement)\.svg$/, (route) =>
    route.fulfill({
      contentType: "image/svg+xml",
      body: `<svg xmlns="http://www.w3.org/2000/svg" width="${width}" height="${height}"><rect width="100%" height="100%" fill="white"/>${result.join("")}</svg>`,
    }),
  );
  await page.route("/lines.json", (route) =>
    route.fulfill({
      json: [
        { type: "lines", schema_version: 1, lines, modes: { raw, line: raw } },
      ],
    }),
  );
  await page.route("/raw.txt", (route) =>
    route.fulfill({ contentType: "text/plain", body: raw }),
  );
  const recognition = {
    isBusy: false,
    statusCode: "recognition.completed",
    input: { url: "/input.svg", mediaType: "image/png", byteLength: 128 },
    resultImage: {
      url: "/frozen.svg",
      mediaType: "image/png",
      byteLength: 200,
    },
    result: {
      url: "/raw.txt",
      mediaType: "text/plain",
      byteLength: raw.length,
    },
    structuredResult: {
      url: "/lines.json",
      mediaType: "application/json",
      byteLength: 200,
    },
  };
  await mountHost(page, { ...snapshot, features: { recognition } });
  await expect(
    page.getByRole("img", { name: "识别结果参考图" }),
  ).toHaveAttribute("src", "/frozen.svg");
  async function save(number: number, newText: string) {
    const draft = page.getByRole("textbox", { name: `编辑第 ${number} 行` });
    const changed = lines.map((line, i) =>
      i === number - 1 ? { ...line, text: newText } : line,
    );
    const raw = changed.map((l) => l.text).join("\n");
    await page.route("/corrected.json", (r) =>
      r.fulfill({
        json: [
          {
            type: "lines",
            schema_version: 1,
            lines: changed,
            modes: { raw, line: raw },
          },
        ],
      }),
    );
    await draft.press("Control+Enter");
    await expectCommand(page, {
      scope: "recognition",
      action: "updateLine",
      arguments: {
        resourceUri: "/lines.json",
        lineIndex: number - 1,
        expectedOldText: `第 ${number} 行`,
        newText,
      },
    });
    const update = {
      ...recognition,
      resultEditOrigin: recognition.structuredResult.url,
      structuredResult: {
        ...recognition.structuredResult,
        url: "/corrected.json",
      },
    };
    await sendState(page, "recognition", update);
    return update;
  }
  return {
    recognition,
    save,
    rawLine: (line: number) => page.locator(".result-raw-line").nth(line - 1),
    box: (line: number) =>
      page.locator(".overlay-line").nth(line > 1 ? line - 2 : 0),
  };
}

// 从屏幕行框反算到冻结图，读取行首唯一色块，能发现长图亚像素舍入引发的跨行偏移。
async function expectVisibleLine(page: Page, line: number) {
  const box = page.locator(".overlay-line.hovered");
  await expect(box).toBeInViewport({ ratio: 1 });
  const bounds = await box.boundingBox();
  expect(bounds!.width).toBeGreaterThanOrEqual(150);
  expect(bounds!.height).toBeGreaterThanOrEqual(14);
  const color = await box.evaluate((element) => {
    const image = document.querySelector<HTMLImageElement>(
      ".result-image-stage img",
    )!;
    const rect = image.getBoundingClientRect();
    const target = element.getBoundingClientRect();
    const x =
      ((target.x + target.height / 2 - rect.x) / rect.width) *
      image.naturalWidth;
    const y =
      ((target.y + target.height / 2 - rect.y) / rect.height) *
      image.naturalHeight;
    const canvas = document.createElement("canvas");
    canvas.width = canvas.height = 1;
    const context = canvas.getContext("2d")!;
    context.drawImage(image, Math.floor(x), Math.floor(y), 1, 1, 0, 0, 1, 1);
    return [...context.getImageData(0, 0, 1, 1).data];
  });
  expect(color).toEqual([
    (line - 1) % 256,
    Math.floor((line - 1) / 256) * 64,
    80,
    255,
  ]);
}

for (const width of [1100, 1440]) {
  test(`长图局部校对定位原图行与邻行，切换全图后恢复位置 · ${width}px`, async ({
    page,
  }, testInfo) => {
    await page.setViewportSize({ width, height: 740 });
    const { rawLine, box } = await mountLongResult(page);
    for (const line of [1, 749, 831, 832, 840]) {
      await rawLine(line).hover();
      await expectVisibleLine(page, line);
      if (line === 832)
        await page.screenshot({
          path: testInfo.outputPath("long-proof-832.png"),
        });
      if (line > 2) await expect(box(line - 1)).toBeInViewport({ ratio: 1 });
      if (line < 840 && line > 1)
        await expect(box(line + 1)).toBeInViewport({ ratio: 1 });
    }
    await page.getByRole("button", { name: "查看全图" }).click();
    await expect(
      page.getByRole("img", { name: "识别结果参考图" }),
    ).toBeInViewport({ ratio: 1 });
    await expect(
      page.locator("figcaption").filter({ hasText: /查看局部.+低置信/ }),
    ).toBeVisible();
    await page.getByRole("button", { name: "查看局部" }).click();
    await expect(box(840)).toBeInViewport({ ratio: 1 });
    await rawLine(2).hover();
    await expect(page.locator(".overlay-line.hovered")).toHaveCount(0);
  });
}

for (const mode of ["悬停", "低置信定位"]) {
  test(`仅更换长图时清除旧${mode}，保留相同的文字资源`, async ({ page }) => {
    const { rawLine, box, recognition } = await mountLongResult(page);
    if (mode === "低置信定位") {
      await page.getByRole("button", { name: "下一个低置信行" }).click();
      await expect(rawLine(832)).toBeFocused();
    } else {
      await rawLine(832).hover();
    }
    await expectVisibleLine(page, 832);
    await sendState(page, "recognition", {
      ...recognition,
      resultImage: { ...recognition.resultImage, url: "/replacement.svg" },
    });
    await expect(
      page.getByRole("img", { name: "识别结果参考图" }),
    ).toHaveAttribute("src", "/replacement.svg");
    await expect(
      page.getByRole("region", { name: "长图局部校对" }),
    ).toBeVisible();
    await expect(page.locator(".overlay-line.hovered")).toHaveCount(0);
    await expect(rawLine(832)).not.toHaveClass(/line-hovered/);
    await expect(box(1)).toBeInViewport({ ratio: 1 });
    if (mode === "低置信定位") {
      await page.getByRole("button", { name: "下一个低置信行" }).click();
      await expectVisibleLine(page, 832);
    }
  });
}

for (const mode of ["再次定位", "右侧悬停"]) {
  test(`手动滚动后${mode}同一行可回到原图`, async ({ page }) => {
    await page.setViewportSize({ width: 1100, height: 740 });
    const { rawLine, box } = await mountLongResult(page);
    const next = page.getByRole("button", { name: "下一个低置信行" });
    await next.click();
    await expectVisibleLine(page, 832);
    const view = page.getByRole("region", { name: "长图局部校对" });
    const bounds = await view.boundingBox();
    if (!bounds) throw new Error("没有原图视口");
    const before = await view.evaluate((el) => el.scrollTop);
    await page.mouse.move(bounds.x + bounds.width - 40, bounds.y + 90);
    await page.mouse.wheel(0, -1200);
    await expect
      .poll(() => view.evaluate((el) => el.scrollTop))
      .toBe(before - 1200);
    await page.mouse.move(bounds.x + bounds.width - 40, bounds.y - 12);
    await expect(box(832)).not.toBeInViewport();
    if (mode === "再次定位") await next.click();
    else await rawLine(832).hover();
    await expectVisibleLine(page, 832);
  });
}

test("光标在原图上也能用键盘定位低置信行", async ({ page }) => {
  const { rawLine, box } = await mountLongResult(page);
  const view = page.getByRole("region", { name: "长图局部校对" });
  const next = page.getByRole("button", { name: "下一个低置信行" });
  await next.focus();
  await view.hover({
    position: {
      x: Math.floor((await view.evaluate((el) => el.clientWidth)) * 0.85),
      y: 30,
    },
  });
  await page.keyboard.press("Enter");
  await expect(rawLine(832)).toBeFocused();
  await expectVisibleLine(page, 832);
  await page.mouse.wheel(0, -1200);
  await expect(box(832)).not.toBeInViewport();
  await page.keyboard.press("Enter");
  await expectVisibleLine(page, 832);
});

test("图上滚动、双击与键盘激活按宿主行号，不提交右侧草稿", async ({ page }) => {
  await page.setViewportSize({ width: 1100, height: 740 });
  const { rawLine, box } = await mountLongResult(page);
  await rawLine(832).hover();
  const viewport = page.getByRole("region", { name: "长图局部校对" });
  const readTop = () => viewport.evaluate((el) => el.scrollTop);
  await expect(box(831)).toBeInViewport({ ratio: 1 });
  const top = await readTop();
  await box(831).hover();
  await expect(rawLine(831)).toHaveClass(/line-hovered/);
  await box(832).hover();
  await expect(rawLine(832)).toHaveClass(/line-hovered/);
  expect(await readTop()).toBe(top);
  await page.mouse.wheel(0, -84);
  await expect.poll(readTop).toBe(top - 84);
  await page.mouse.move(4, 4);
  await expect(page.locator(".overlay-line.hovered")).toHaveCount(0);
  expect(await readTop()).toBe(top - 84);

  await box(832).dblclick();
  const draft = page.getByRole("textbox", { name: "编辑第 832 行" });
  await expect(draft).toBeFocused();
  await draft.fill("核对中的草稿");
  await page.getByRole("button", { name: "查看全图" }).click();
  await page.getByRole("button", { name: "查看局部" }).click();
  await expect(box(831)).toBeInViewport({ ratio: 1 });
  await box(831).dblclick();
  await expect(draft).toBeFocused();
  await expect(draft).toHaveValue("核对中的草稿");
  await draft.press("Escape");
  await box(831).focus();
  await page.keyboard.press("Enter");
  const editor = page.getByRole("textbox", { name: "编辑第 831 行" });
  await expect(editor).toBeFocused();
  await editor.fill("发货单号 88OO1");
  await editor.press("Control+Enter");
  await expectCommand(page, {
    scope: "recognition",
    action: "updateLine",
    arguments: {
      resourceUri: "/lines.json",
      lineIndex: 830,
      expectedOldText: "发货单号 88001",
      newText: "发货单号 88OO1",
    },
  });
  const updates = await page.evaluate(() =>
    (
      window as Window & { __testHost: { commands: { action: string }[] } }
    ).__testHost.commands.filter((c) => c.action === "updateLine"),
  );
  expect(updates).toHaveLength(1);
});

for (const side of ["原图", "文字结果"]) {
  test("按键定位后静止指针在" + side, async ({ page }) => {
    await page.setViewportSize({ width: 1100, height: 740 });
    const { box, rawLine } = await mountLongResult(page);
    const view = page.getByRole("region", { name: "长图局部校对" });
    const next = page.getByRole("button", { name: "下一个低置信行" });
    await next.focus();
    const bounds = await view.boundingBox();
    if (!bounds) throw Error("无视口");
    if (side === "原图")
      await page.mouse.move(bounds.x + 75, bounds.y + bounds.height / 2 + 28);
    else await rawLine(5).hover();
    await page.keyboard.press("Enter");
    await expect(rawLine(832)).toBeFocused();
    await expect(box(832)).toBeInViewport({ ratio: 1 });
    await page.evaluate(
      () =>
        new Promise<void>((resolve) =>
          requestAnimationFrame(() => requestAnimationFrame(() => resolve())),
        ),
    );
    await expect(rawLine(832)).toHaveClass(/line-hovered/);
    await expectVisibleLine(page, 832);
    // 即使仍在被动进入的同一行框内，主动移动也应能立刻查看它。
    if (side === "原图") {
      await page.mouse.move(bounds.x + 78, bounds.y + bounds.height / 2 + 28);
      await expect(box(833)).toHaveClass(/hovered/);
      await page.mouse.move(4, 4);
      await expectVisibleLine(page, 832);
    } else {
      await rawLine(830).hover();
      await expectVisibleLine(page, 830);
    }
  });
}

test("保存中段行后静止鼠标不让原图跳到另一行，主动悬停仍可查看", async ({
  page,
}) => {
  await page.setViewportSize({ width: 1100, height: 740 });
  const { rawLine, box, save } = await mountLongResult(page);
  const view = page.getByRole("region", { name: "长图局部校对" });
  const top = () => view.evaluate((el) => el.scrollTop);
  const target = rawLine(400);
  await target.evaluate((el) => el.scrollIntoView({ block: "center" }));
  await target.click();
  const draft = page.getByRole("textbox", { name: "编辑第 400 行" });
  await draft.fill("金额 127.35");
  await expectVisibleLine(page, 400);
  const before = await top();
  await save(400, "金额 127.35");
  await expect(target).toBeFocused();
  await expect(target).toBeInViewport({ ratio: 1 });
  await expect(box(400)).toHaveAttribute("aria-label", "金额 127.35");
  // 等待滚动后浏览器为指针下方的新行发出 mouseenter。
  await page.evaluate(
    () =>
      new Promise<void>((resolve) =>
        requestAnimationFrame(() => requestAnimationFrame(() => resolve())),
      ),
  );
  await expect(box(400)).toBeInViewport({ ratio: 1 });
  expect(await top()).toBe(before);
  await rawLine(393).hover();
  await expectVisibleLine(page, 393);
});

for (const overview of [false, true]) {
  test(`同源校正回执保留长图${overview ? "全览" : "局部"}和手动滚动位置`, async ({
    page,
  }) => {
    await page.setViewportSize({ width: 1100, height: 740 });
    const { recognition, save, box } = await mountLongResult(page);
    const view = page.getByRole("region", { name: "长图局部校对" });
    const top = () => view.evaluate((el) => el.scrollTop);
    await box(840).dblclick();
    const draft = page.getByRole("textbox", { name: "编辑第 840 行" });
    await expect(draft).toBeFocused();
    await draft.fill("更新后的末行");
    await page.mouse.move(4, 4);
    if (overview) await page.getByRole("button", { name: "查看全图" }).click();
    if (!overview) expect(await top()).toBeGreaterThan(20000);
    const update = await save(840, "更新后的末行");
    await expect(box(840)).toHaveAttribute("aria-label", "更新后的末行");
    if (overview) await page.getByRole("button", { name: "查看局部" }).click();
    await expect(box(840)).toBeInViewport({ ratio: 1 });
    await sendState(page, "recognition", {
      ...update,
      resultImage: { ...recognition.resultImage, url: "/replacement.svg" },
    });
    await expect(
      page.getByRole("img", { name: "识别结果参考图" }),
    ).toHaveAttribute("src", "/replacement.svg");
    await expect(box(1)).toBeInViewport({ ratio: 1 });
  });
}
for (const action of ["取消", "保存"]) {
  test(`低置信定位后${action}另一行不拉回旧位置`, async ({ page }) => {
    await page.setViewportSize({ width: 1100, height: 740 });
    const { box, save } = await mountLongResult(page);
    const view = page.getByRole("region", { name: "长图局部校对" });
    const top = () => view.evaluate((el) => el.scrollTop);
    const next = page.getByRole("button", { name: "下一个低置信行" });
    await next.click();
    await expectVisibleLine(page, 832);
    const before = await top();
    await view.hover({ position: { x: 285, y: 76 } });
    await page.mouse.wheel(0, -1200);
    await expect.poll(top).toBe(before - 1200);
    await expect(box(790)).toBeInViewport({ ratio: 1 });
    await box(790).dblclick();
    const draft = page.getByRole("textbox", { name: "编辑第 790 行" });
    await expect(draft).toBeFocused();
    await draft.fill("校正第 790 行");
    await page.mouse.move(4, 4);
    if (action === "保存") {
      await save(790, "校正第 790 行");
      await expect(box(790)).toHaveAttribute("aria-label", "校正第 790 行");
    } else await draft.press("Escape");
    await expect(draft).toHaveCount(0);
    await expect(box(790)).toBeInViewport({ ratio: 1 });
    expect(await top()).toBe(before - 1200);
    await next.click();
    await expectVisibleLine(page, 832);
  });
}

test("低置信定位后从文字移向原图可继续核对另一行", async ({ page }) => {
  await page.setViewportSize({ width: 1100, height: 740 });
  const { rawLine, box } = await mountLongResult(page);
  const next = page.getByRole("button", { name: "下一个低置信行" });
  await next.click();
  await expectVisibleLine(page, 832);
  await rawLine(790).hover();
  await expectVisibleLine(page, 790);
  await page.getByRole("region", { name: "长图局部校对" }).hover({
    position: { x: 285, y: 76 },
  });
  await expect(box(790)).toBeInViewport({ ratio: 1 });
  await next.click();
  await expectVisibleLine(page, 832);
});

test("指针停在全览时键盘编辑，切回局部仍显示编辑行", async ({ page }) => {
  await page.setViewportSize({ width: 1100, height: 740 });
  const { rawLine } = await mountLongResult(page);
  await page.getByRole("button", { name: "查看全图" }).click();
  await rawLine(832).focus();
  const overview = page.locator(".result-image-viewport.overview");
  await overview.hover({ position: { x: 285, y: 30 } });
  await page.keyboard.press("Enter");
  const editor = page.getByRole("textbox", { name: "编辑第 832 行" });
  await expect(editor).toBeFocused();
  await page.getByRole("button", { name: "查看局部" }).click();
  await expectVisibleLine(page, 832);
  await expect(editor).toBeFocused();
});

test("指针停在原图空白时直接用键盘编辑末行", async ({ page }) => {
  const { rawLine, box } = await mountLongResult(page);
  const view = page.getByRole("region", { name: "长图局部校对" });
  await rawLine(832).focus();
  await view.hover({
    position: {
      x: Math.floor((await view.evaluate((el) => el.clientWidth)) * 0.85),
      y: 30,
    },
  });
  await page.keyboard.press("Enter");
  await expect(
    page.getByRole("textbox", { name: "编辑第 832 行" }),
  ).toBeFocused();
  await expect(box(832)).toHaveClass(/hovered/);
  await expectVisibleLine(page, 832);
  await page.mouse.wheel(0, -1200);
  await expect(box(832)).not.toBeInViewport();
  await page.keyboard.press("Escape");
  await rawLine(832).focus();
  await page.keyboard.press("Enter");
  await expectVisibleLine(page, 832);
});

test("编辑开头一行后手动滚动离开原图不跳回", async ({ page }) => {
  await page.setViewportSize({ width: 1100, height: 740 });
  const { box } = await mountLongResult(page);
  const view = page.getByRole("region", { name: "长图局部校对" });
  const readTop = () => view.evaluate((el) => el.scrollTop);
  await box(4).dblclick();
  const draft = page.getByRole("textbox", { name: "编辑第 4 行" });
  await expect(draft).toBeFocused();
  await draft.fill("尚未核完");
  const before = await readTop();
  await page.mouse.wheel(0, 1200);
  await expect.poll(readTop).toBe(before + 1200);
  await box(48).hover();
  await expect(box(48)).toHaveClass(/hovered/);
  const after = await readTop();
  await page.mouse.move(4, 4);
  await expect(box(4)).toHaveClass(/hovered/);
  await expect(draft).toBeFocused();
  await expect(draft).toHaveValue("尚未核完");
  expect(await readTop()).toBe(after);
  await page.getByRole("button", { name: "查看全图" }).click();
  await page.getByRole("button", { name: "查看局部" }).click();
  await expect(box(48)).toBeInViewport({ ratio: 1 });
  expect(await readTop()).toBe(after);
  await expect(draft).toBeFocused();
  await expect(draft).toHaveValue("尚未核完");
  const commands = await page.evaluate(
    () =>
      (window as Window & { __testHost: { commands: { action: string }[] } })
        .__testHost.commands,
  );
  expect(commands.filter((c) => c.action === "updateLine")).toHaveLength(0);
});

test("240×32768 长图在窄窗、改变高度及收起展开后保留末行", async ({ page }) => {
  await page.setViewportSize({ width: 800, height: 600 });
  const { rawLine, box } = await mountLongResult(page, 240, 32768);
  await rawLine(840).hover();
  await expectVisibleLine(page, 840);
  await page.mouse.move(4, 4);
  for (const size of [
    { width: 800, height: 480 },
    { width: 640, height: 710 },
  ]) {
    await page.setViewportSize(size);
    await expect(box(840)).toBeInViewport({ ratio: 1 });
    expect(
      await page.evaluate(() => document.documentElement.scrollWidth),
    ).toBeLessThanOrEqual(size.width);
  }
  await page.getByRole("button", { name: "收起图片预览" }).click();
  await expect(box(840)).toBeHidden();
  await page.getByRole("button", { name: "展开图片预览" }).click();
  await expect(box(840)).toBeInViewport({ ratio: 1 });
  await expect(page.locator(".result-image-stage img")).toHaveCount(1);
});
