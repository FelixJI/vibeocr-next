import { expect, test, type Page } from "@playwright/test";
import type { HostCommand } from "../src/bridge/client";
import { DEFAULT_EDITOR_PREFERENCES } from "../src/components/editorPreferences";
import {
  deferCommand,
  expectCommand,
  mountHost,
  readCommands,
  releaseCommand,
  sendState,
  snapshot,
} from "./workbench-host";

test("image conversion is a separate workspace without OCR or toolbar settings", async ({
  page,
}, testInfo) => {
  await mountHost(
    page,
    {
      ...snapshot,
      route: "batch",
      capabilities: [...snapshot.capabilities, "imageConversion.convert"],
      features: {
        batch: {
          itemCount: 1,
          items: [
            {
              id: "ocr-item",
              name: "识别文档.pdf",
              statusCode: "batch.item.pending",
            },
          ],
        },
        imageConversion: {
          itemCount: 1,
          items: [{ id: "convert-item", name: "转换图片.png" }],
          windowStart: 0,
        },
      },
    },
    "/#/batch",
  );
  await expect(
    page.getByRole("region", { name: "批量图片预设输出" }),
  ).toHaveCount(0);
  await expect(page.getByText("识别文档.pdf", { exact: true })).toBeVisible();
  await page.getByRole("link", { name: "图像转换", exact: true }).click();
  await expect(
    page.getByRole("heading", { name: "图像转换", exact: true }),
  ).toBeVisible();
  await expect(page.getByText("转换图片.png", { exact: true })).toBeVisible();
  await expect(page.getByText("识别文档.pdf", { exact: true })).toHaveCount(0);
  await expect(page.getByRole("button", { name: "开始识别" })).toHaveCount(0);
  await page.getByText("输出预设", { exact: true }).click();
  await expect(page.getByLabel("预设格式", { exact: true })).toBeVisible();
  await expect(
    page.getByText("复制成功后关闭编辑会话", { exact: true }),
  ).toHaveCount(0);
  await page.screenshot({
    path: testInfo.outputPath("image-conversion-workspace.png"),
  });
  await page.getByRole("button", { name: "清空队列", exact: true }).click();
  await expectCommand(page, {
    scope: "imageConversion",
    action: "clear",
    arguments: {},
  });
  await sendState(page, "imageConversion", { itemCount: 0, items: [] });
  await page.getByRole("link", { name: "批量识别", exact: true }).click();
  await expect(page.getByText("识别文档.pdf", { exact: true })).toBeVisible();
});

const directory = "C:/authorized-output";

const pdfQueue = {
  itemCount: 51,
  windowStart: 50,
  windowSize: 50,
  queueRevision: 3,
  items: [{ id: "last", name: "背面.png" }],
  pdfExport: { generation: 0, phase: "idle" },
};
async function mountPdfQueue(page: Page) {
  await mountHost(page, {
    ...snapshot,
    route: "imageConversion",
    capabilities: ["imageConversion.convert", "imageConversion.createPdf"],
    features: {
      imageConversion: pdfQueue,
      settings: { imageOutputDirectory: directory },
    },
  });
  return page.getByRole("button", { name: "合并为 PDF", exact: true });
}

test("image PDF includes the whole queue without forwarding preset, content or file paths", async ({
  page,
}) => {
  await page.setViewportSize({ width: 640, height: 520 });
  const open = await mountPdfQueue(page);
  await open.press("Enter");
  const submit = page.getByRole("button", { name: "选择目录并合并 51 页" });
  await expect(submit).toBeInViewport({ ratio: 1 });
  await expect(page.getByText(/不使用转换预设/)).toBeVisible();
  await submit.press("Escape");
  await expect(submit).not.toBeVisible();
  await deferCommand(page, "createPdf");
  await open.click();
  await submit.click();
  await expectCommand(page, {
    scope: "imageConversion",
    action: "createPdf",
    arguments: { queueRevision: 3, itemCount: 51, generation: 0 },
  });
  await releaseCommand(page);
  await expect(open).toBeDisabled();
  await sendState(page, "imageConversion", {
    ...pdfQueue,
    pdfExport: {
      generation: 1,
      phase: "running",
      message: "正在准备合并 51 张图片。",
    },
  });
  await expect(
    page.getByRole("button", { name: "开始转换", exact: true }),
  ).toBeDisabled();
  await expect(page.getByRole("button", { name: "清空队列" })).toBeDisabled();
  await page.getByRole("button", { name: "取消合并" }).click();
  await expectCommand(page, {
    scope: "imageConversion",
    action: "cancelPdf",
    arguments: { generation: 1 },
  });
  // 取消晚于实际提交时，只有桌面知道最终结果。
  await sendState(page, "imageConversion", {
    ...pdfQueue,
    pdfExport: {
      generation: 1,
      phase: "saved",
      message: "已将 51 张图片合并为 合并图片_1.pdf。",
    },
  });
  await expect(
    page.getByText("已将 51 张图片合并为 合并图片_1.pdf。"),
  ).toBeVisible();
  await expect(open).toBeEnabled();
  expect(
    (await readCommands(page))
      .filter((c) => c.scope === "imageConversion")
      .map((c) => c.action),
  ).toEqual(["createPdf", "cancelPdf"]);
});

test("image PDF invalidates a stale confirmation, reports rejection and hides on old hosts", async ({
  page,
}) => {
  const open = await mountPdfQueue(page);
  await open.click();
  const submit = page.getByRole("button", { name: "选择目录并合并 51 页" });
  await expect(submit).toBeVisible();
  await sendState(page, "imageConversion", { ...pdfQueue, queueRevision: 4 });
  await expect(submit).not.toBeVisible();
  await deferCommand(page, "createPdf");
  await open.click();
  await submit.click();
  await expectCommand(page, {
    scope: "imageConversion",
    action: "createPdf",
    arguments: { queueRevision: 4, itemCount: 51, generation: 0 },
  });
  await releaseCommand(page, false);
  await expect(page.getByText(/未开始合并/)).toBeVisible();
  await expect(open).toBeEnabled();
  await sendState(page, "imageConversion", {
    ...pdfQueue,
    itemCount: 513,
    queueRevision: 5,
  });
  await expect(open).toBeDisabled();
  await expect(page.getByText(/最多 512 张/)).toBeVisible();
  await sendState(page, "imageConversion", {
    ...pdfQueue,
    pdfExport: undefined,
  });
  await expect(open).toHaveCount(0);
  await expect(
    page.getByRole("button", { name: "开始转换", exact: true }),
  ).toBeEnabled();
  expect(
    (await readCommands(page)).filter((c) => c.action === "createPdf"),
  ).toHaveLength(1);
});

async function mountConversion(
  page: Page,
  itemCount: number,
  queue: Record<string, unknown> = {},
) {
  const preset = {
    ...DEFAULT_EDITOR_PREFERENCES.output,
    format: "image/jpeg",
    width: 40,
    height: 20,
  };
  await mountHost(page, {
    ...snapshot,
    route: "imageConversion",
    capabilities: ["imageConversion.convert"],
    features: {
      imageConversion: { itemCount, batchId: null, items: [], ...queue },
      settings: {
        editorPreferences: { ...DEFAULT_EDITOR_PREFERENCES, output: preset },
        imageOutputDirectory: directory,
      },
    },
  });
  return {
    preset,
    start: page.getByRole("button", { name: "开始转换", exact: true }),
    stop: page.getByRole("button", { name: "停止图片导出", exact: true }),
    status: page
      .getByRole("region", { name: "批量图片预设输出" })
      .getByRole("status"),
  };
}

async function conversionItem(page: Page, sequence: number, index: number) {
  const items = () =>
    page.evaluate(() =>
      (
        window as unknown as { __testHost: { commands: HostCommand[] } }
      ).__testHost.commands.filter(
        ({ scope, action }) =>
          scope === "imageConversion" && action === "convertItem",
      ),
    );
  await expect.poll(async () => (await items()).length).toBe(sequence + 1);
  const args = (await items())[sequence]!.arguments;
  expect(args).toEqual({
    batchId: expect.any(String),
    requestId: expect.any(String),
    index,
  });
  return { batchId: String(args.batchId), requestId: String(args.requestId) };
}

test("图像转换按预设提交条目并分类回执，无图片资源往返", async ({ page }) => {
  const imageRequests: string[] = [];
  page.on("request", (request) => {
    const pathname = new URL(request.url()).pathname;
    if (
      pathname.startsWith("/__resource/") ||
      pathname.startsWith("/__annotation")
    )
      imageRequests.push(pathname);
  });
  const { preset, start, status } = await mountConversion(page, 3);
  await page.getByText("输出预设", { exact: true }).click();
  await deferCommand(page, "convertItem");
  await start.click();
  const first = await conversionItem(page, 0, 0);
  await expectCommand(page, {
    scope: "imageConversion",
    action: "start",
    arguments: {
      batchId: first.batchId,
      itemCount: 3,
      presetBinding: { preset, directory },
    },
  });
  await expect(page.getByLabel("预设格式", { exact: true })).toBeDisabled();
  await expect(status).toContainText("正在输出图片 1/3");
  await deferCommand(page, "convertItem");
  await releaseCommand(page);
  const second = await conversionItem(page, 1, 1);
  await deferCommand(page, "convertItem");
  await releaseCommand(page, false);
  const last = await conversionItem(page, 2, 2);
  await releaseCommand(page, false, "image_conversion_decode_unavailable");
  await expect(status).toContainText("输出完成：成功 1，失败/非图片 2。");
  await expect(status).toContainText("其中 1 项格式解码不可用或图片内容损坏。");
  expect([second.batchId, last.batchId]).toEqual([
    first.batchId,
    first.batchId,
  ]);
  expect(
    new Set([first.requestId, second.requestId, last.requestId]).size,
  ).toBe(3);
  expect(imageRequests).toEqual([]);
});

test("停止图像转换会取消宿主批次并保留已提交文件的晚到回执", async ({
  page,
}) => {
  const { start, stop, status } = await mountConversion(page, 1);
  for (const [sequence, ok] of [true, false].entries()) {
    await deferCommand(page, "convertItem");
    await start.click();
    const { batchId } = await conversionItem(page, sequence, 0);
    await stop.click();
    await expect(start).toBeEnabled();
    await expect(status).toContainText(
      "已停止：成功 0，失败/非图片 0。1 项输出等待宿主确认。",
    );
    await expectCommand(page, {
      scope: "imageConversion",
      action: "cancel",
      arguments: { batchId },
    });
    await releaseCommand(page, ok);
    await expect(status).toContainText(
      `已停止：成功 ${ok ? 1 : 0}，失败/非图片 ${ok ? 0 : 1}。`,
    );
    await expect(status).not.toContainText("等待宿主确认");
  }
});

test("离开图像转换再启动后晚到回执不改变新批次进度", async ({ page }) => {
  const { start, status } = await mountConversion(page, 1);
  await deferCommand(page, "convertItem");
  await start.click();
  const old = await conversionItem(page, 0, 0);
  await sendState(page, "shell", { route: "settings" });
  await expect(
    page.getByRole("region", { name: "批量图片预设输出" }),
  ).toHaveCount(0);
  await sendState(page, "shell", { route: "imageConversion" });
  await start.click();
  const replacement = await conversionItem(page, 1, 0);
  expect(replacement.batchId).not.toBe(old.batchId);
  await expect(status).toContainText("输出完成：成功 1，失败/非图片 0。");
  await releaseCommand(page, false, "image_conversion_decode_unavailable");
  await expect(status).toContainText("输出完成：成功 1，失败/非图片 0。");
  await expect(status).not.toContainText("格式解码不可用");
});

function queueFrame(itemCount: number, windowStart = 0, queueRevision = 7) {
  const items = Array.from(
    { length: Math.min(itemCount - windowStart, 50) },
    (_, offset) => {
      const index = windowStart + offset;
      return {
        id: `file-${index}`,
        name: index % 50 === 0 ? "扫描.png" : `照片-${index + 1}.png`,
      };
    },
  );
  return {
    itemCount,
    items,
    windowStart,
    windowSize: 50,
    queueRevision,
    batchId: null,
  };
}

async function submittedIndexes(page: Page) {
  return (await readCommands(page))
    .filter(
      (command) =>
        command.scope === "imageConversion" && command.action === "convertItem",
    )
    .map((command) => command.arguments.index);
}

test("三张图片只补做解码失败的第二项，保留全队列与原始序号", async ({
  page,
}) => {
  const { start, status, preset } = await mountConversion(
    page,
    3,
    queueFrame(3),
  );
  await deferCommand(page, "convertItem");
  await start.click();
  const first = await conversionItem(page, 0, 0);
  await deferCommand(page, "convertItem");
  await releaseCommand(page);
  await conversionItem(page, 1, 1);
  await releaseCommand(page, false, "image_conversion_decode_unavailable");
  await expect(status).toContainText("成功 2，失败/非图片 1");
  const rows = page
    .getByRole("list", { name: "图像转换队列" })
    .getByRole("listitem");
  await expect(rows.nth(0)).toContainText("已输出");
  await expect(rows.nth(2)).toContainText("已输出");
  await page.getByRole("button", { name: "定位失败项 #2" }).click();
  await expect(rows.nth(1)).toBeFocused();
  await expect(rows.nth(1)).toContainText("照片-2.png");
  await expect(rows.nth(1)).toContainText("解码失败");

  await sendState(page, "shell", { route: "settings" });
  await expect(start).toHaveCount(0);
  const saved = {
    ...preset,
    format: "image/png",
    nameTemplate: "固定-{index}",
  };
  const newDirectory = "C:/second-authorized-output";
  await sendState(page, "settings", {
    editorPreferences: { ...DEFAULT_EDITOR_PREFERENCES, output: saved },
    imageOutputDirectory: newDirectory,
  });
  await sendState(page, "shell", { route: "imageConversion" });
  await expect(status).toContainText("成功 2，失败/非图片 1");
  await expect(rows.nth(1)).toContainText("解码失败");
  await page.getByText("输出预设", { exact: true }).click();
  await expect(page.getByLabel("预设文件名模板")).toHaveValue("固定-{index}");
  await deferCommand(page, "convertItem");
  const retry = page.getByRole("button", { name: /仅重试失败项/ });
  await retry.click();
  const second = await conversionItem(page, 3, 1);
  expect(second.batchId).not.toEqual(first.batchId);
  await expectCommand(page, {
    scope: "imageConversion",
    action: "start",
    arguments: {
      batchId: second.batchId,
      itemCount: 3,
      queueRevision: 7,
      presetBinding: { preset: saved, directory: newDirectory },
    },
  });
  await expect(start).toBeDisabled();
  await releaseCommand(page);
  await expect(status).toContainText("重试完成（累计）：成功 3，失败/非图片 0");
  expect(await submittedIndexes(page)).toEqual([0, 1, 2, 1]);
  await expect(retry).toHaveCount(0);
  await expect(rows.nth(1)).toContainText("已输出");
  await start.click();
  await expect(status).toContainText("输出完成：成功 3");
  expect(await submittedIndexes(page)).toEqual([0, 1, 2, 1, 0, 1, 2]);
});

test("启动被拒绝时保留已有结果，修复输出目录后仍可补做", async ({ page }) => {
  const { start, status, preset } = await mountConversion(
    page,
    3,
    queueFrame(3),
  );
  const retry = page.getByRole("button", { name: /仅重试失败项/ });
  const rows = page
    .getByRole("list", { name: "图像转换队列" })
    .getByRole("listitem");
  await deferCommand(page, "convertItem");
  await start.click();
  await conversionItem(page, 0, 0);
  await deferCommand(page, "convertItem");
  await releaseCommand(page);
  await conversionItem(page, 1, 1);
  await releaseCommand(page, false, "image_conversion_decode_unavailable");
  await expect(status).toContainText("成功 2，失败/非图片 1");
  for (const button of [retry, start]) {
    await deferCommand(page, "start");
    await button.click();
    await expect(start).toBeDisabled();
    await releaseCommand(page, false, "image_output_refused");
    await expect(status).toContainText("无法开始转换");
    await expect(rows.nth(0)).toContainText("已输出");
    await expect(rows.nth(1)).toContainText("解码失败");
    expect(await submittedIndexes(page)).toEqual([0, 1, 2]);
    await sendState(page, "shell", { route: "settings" });
    await expect(start).toHaveCount(0);
    await sendState(page, "settings", {
      editorPreferences: { ...DEFAULT_EDITOR_PREFERENCES, output: preset },
      imageOutputDirectory: button === retry ? "C:/moved" : "C:/restored",
    });
    await sendState(page, "shell", { route: "imageConversion" });
    await expect(status).toContainText("成功 2，失败/非图片 1");
    await expect(retry).toBeEnabled();
  }
  await page.getByRole("button", { name: "定位失败项 #2" }).click();
  await expect(rows.nth(1)).toBeFocused();
  await retry.click();
  await expect(status).toContainText("成功 3");
  expect(await submittedIndexes(page)).toEqual([0, 1, 2, 1]);
});

for (const stopFirst of [true, false]) {
  test(`混合批次${stopFirst ? "停止后" : "直接"}离页只保留明确失败作为重试范围`, async ({
    page,
  }) => {
    const { start, stop, status } = await mountConversion(
      page,
      4,
      queueFrame(4),
    );
    await deferCommand(page, "convertItem");
    await start.click();
    await conversionItem(page, 0, 0);
    await deferCommand(page, "convertItem");
    await releaseCommand(page);
    await conversionItem(page, 1, 1);
    await deferCommand(page, "convertItem");
    await releaseCommand(page, false, "image_conversion_decode_unavailable");
    await conversionItem(page, 2, 2);
    if (stopFirst) {
      await stop.click();
      await expect(status).toContainText("等待宿主确认");
    }
    await sendState(page, "shell", { route: "settings" });
    await expect(start).toHaveCount(0);
    await sendState(page, "shell", { route: "imageConversion" });
    await expect(status).toContainText(
      "成功 1，失败/非图片 1。1 项输出结果未确认",
    );
    const rows = page
      .getByRole("list", { name: "图像转换队列" })
      .getByRole("listitem");
    await expect(rows.nth(0)).toContainText("已输出");
    await expect(rows.nth(1)).toContainText("解码失败");
    await expect(rows.nth(2)).toContainText("结果未确认");
    await expect(rows.nth(3)).toContainText("尚未处理");
    await page.getByRole("button", { name: "仅重试失败项（1）" }).click();
    await expect(status).toContainText(
      "成功 2，失败/非图片 0。1 项输出结果未确认",
    );
    await releaseCommand(page, false, "image_conversion_decode_unavailable");
    await expect(rows.nth(2)).toContainText("结果未确认");
    await expect(
      page.getByRole("button", { name: /仅重试失败项/ }),
    ).toHaveCount(0);
    expect(await submittedIndexes(page)).toEqual([0, 1, 2, 1]);
  });
}

test("同名图片跨组定位后只重试第 1 项，重排和清空立即作废旧结果", async ({
  page,
}) => {
  await page.setViewportSize({ width: 640, height: 768 });
  const { start, status } = await mountConversion(page, 51, queueFrame(51, 50));
  await deferCommand(page, "convertItem");
  await start.click();
  await conversionItem(page, 0, 0);
  await releaseCommand(page, false);
  await expect(status).toContainText("成功 50，失败/非图片 1");
  const rows = page
    .getByRole("list", { name: "图像转换队列" })
    .getByRole("listitem");
  await expect(rows).toHaveCount(1);
  await expect(rows.first()).toContainText("扫描.png");
  await expect(rows.first()).toContainText("已输出");
  const locate = page.getByRole("button", {
    name: "定位失败项 #1",
    exact: true,
  });
  await locate.click();
  await expectCommand(page, {
    scope: "imageConversion",
    action: "setWindow",
    arguments: { start: 0 },
  });
  const firstGroup = queueFrame(51);
  await sendState(page, "imageConversion", firstGroup);
  await expect(rows.first()).toBeFocused();
  await expect(rows.first()).toBeInViewport();
  await expect(rows.first()).toContainText("扫描.png");
  await expect(rows.first()).toContainText("转换失败");
  await expect(start).toBeInViewport();
  const retry = page.getByRole("button", { name: /仅重试失败项/ });
  await deferCommand(page, "convertItem");
  await retry.click();
  await conversionItem(page, 51, 0);
  await releaseCommand(page, false);
  await expect(status).toContainText(
    "重试完成（累计）：成功 50，失败/非图片 1",
  );
  expect(await submittedIndexes(page)).toEqual([
    ...Array.from({ length: 51 }, (_, i) => i),
    0,
  ]);

  await rows.first().getByRole("button", { name: "下移 扫描.png" }).click();
  await expectCommand(page, {
    scope: "imageConversion",
    action: "moveItem",
    arguments: { itemId: "file-0", delta: 1 },
  });
  const changed = queueFrame(51, 0, 8);
  [changed.items[0], changed.items[1]] = [changed.items[1]!, changed.items[0]!];
  await sendState(page, "imageConversion", changed);
  await expect(retry).toHaveCount(0);
  await expect(locate).toHaveCount(0);
  await expect(status).toContainText("队列已更改");
  await expect(rows.nth(0)).not.toContainText("转换失败");
  await page.getByRole("button", { name: "清空队列" }).click();
  await sendState(page, "imageConversion", queueFrame(0, 0, 9));
  await expect(status).toHaveCount(0);
  await expect(start).toBeDisabled();
});

test("只补做两项明确拒绝的输出，未识别的回执保留为未确认", async ({ page }) => {
  const { start, status } = await mountConversion(page, 3, queueFrame(3));
  await deferCommand(page, "convertItem");
  await start.click();
  await conversionItem(page, 0, 0);
  await deferCommand(page, "convertItem");
  await releaseCommand(page, false, "image_output_refused");
  await conversionItem(page, 1, 1);
  await deferCommand(page, "convertItem");
  await releaseCommand(page, false, "desktop_command_failed");
  await conversionItem(page, 2, 2);
  await releaseCommand(page, false, "unknown_output_status");
  await expect(status).toContainText("失败/非图片 2。1 项输出结果未确认");
  await page.getByRole("button", { name: "定位失败项 #1" }).click();
  await page.getByRole("button", { name: "定位失败项 #2" }).click();
  await expect(
    page.getByRole("listitem").filter({ hasText: "照片-2.png" }),
  ).toBeFocused();
  await page.getByRole("button", { name: "仅重试失败项（2）" }).click();
  await expect(status).toContainText(
    "成功 2，失败/非图片 0。1 项输出结果未确认",
  );
  await page.getByRole("button", { name: "定位未确认项 #3" }).click();
  await expect(
    page.getByRole("listitem").filter({ hasText: "照片-3.png" }),
  ).toBeFocused();
  await expect(page.getByRole("button", { name: /仅重试失败项/ })).toHaveCount(
    0,
  );
  expect(await submittedIndexes(page)).toEqual([0, 1, 2, 0, 1]);
});

test("停止后等在途文件确认，退休和未确认的输出不进入重试", async ({ page }) => {
  const { start, stop, status } = await mountConversion(page, 3, queueFrame(3));
  await deferCommand(page, "convertItem");
  await start.click();
  await conversionItem(page, 0, 0);
  await deferCommand(page, "convertItem");
  await releaseCommand(page, false, "image_conversion_decode_unavailable");
  await conversionItem(page, 1, 1);
  await stop.click();
  await expect(status).toContainText("1 项输出等待宿主确认");
  const rows = page
    .getByRole("list", { name: "图像转换队列" })
    .getByRole("listitem");
  await expect(rows.nth(1)).toContainText("等待宿主确认");
  await expect(rows.nth(2)).toContainText("尚未处理");
  const retry = page.getByRole("button", { name: /仅重试失败项/ });
  await expect(retry).toBeDisabled();
  await releaseCommand(page, false, "image_conversion_retired");
  await expect(status).toContainText("1 项输出结果未确认");
  await expect(retry).toBeEnabled();
  await retry.click();
  await expect(status).toContainText("重试完成（累计）：成功 1，失败/非图片 0");
  await expect(status).toContainText("1 项输出结果未确认");
  await expect(status).toContainText("1 项尚未处理");
  expect(await submittedIndexes(page)).toEqual([0, 1, 0]);
  await expect(retry).toHaveCount(0);
  await expect(rows.nth(1)).toContainText("结果未确认");
  await expect(rows.nth(2)).toContainText("尚未处理");
});

for (const { count, stopFirst, lateSuccess } of [
  { count: 1, stopFirst: true, lateSuccess: false },
  { count: 2, stopFirst: true, lateSuccess: true },
  { count: 2, stopFirst: false, lateSuccess: false },
]) {
  test(`${count} 张首项在途时${stopFirst ? "停止后" : "直接"}离页，返回可定位且旧回执不再结算`, async ({
    page,
  }) => {
    const { start, stop, status } = await mountConversion(
      page,
      count,
      queueFrame(count),
    );
    await deferCommand(page, "convertItem");
    await start.click();
    await conversionItem(page, 0, 0);
    if (stopFirst) {
      await stop.click();
      await expect(status).toContainText("等待宿主确认");
    }
    await sendState(page, "shell", { route: "settings" });
    await expect(start).toHaveCount(0);
    await sendState(page, "shell", { route: "imageConversion" });
    await expect(start).toBeEnabled();
    await expect(status).toContainText("1 项输出结果未确认");
    const rows = page
      .getByRole("list", { name: "图像转换队列" })
      .getByRole("listitem");
    await page.getByRole("button", { name: "定位未确认项 #1" }).click();
    await expect(rows.first()).toBeFocused();
    if (count > 1) await expect(rows.nth(1)).toContainText("尚未处理");
    if (lateSuccess) await releaseCommand(page);
    else
      await releaseCommand(page, false, "image_conversion_decode_unavailable");
    await expect(rows.first()).toContainText("结果未确认");
    await expect(
      page.getByRole("button", { name: /仅重试失败项/ }),
    ).toHaveCount(0);
    expect(await submittedIndexes(page)).toEqual([0]);
  });
}

test("同页重新开始后，旧批次晚到的失败不会给新结果添加重试入口", async ({
  page,
}) => {
  const { start, stop, status } = await mountConversion(page, 1, queueFrame(1));
  await deferCommand(page, "convertItem");
  await start.click();
  await conversionItem(page, 0, 0);
  await stop.click();
  await expect(status).toContainText("等待宿主确认");
  await start.click();
  await expect(status).toContainText("输出完成：成功 1");
  await releaseCommand(page, false, "image_conversion_decode_unavailable");
  await expect(page.getByRole("button", { name: /仅重试失败项/ })).toHaveCount(
    0,
  );
  await expect(page.getByRole("list", { name: "图像转换队列" })).toContainText(
    "已输出",
  );
  await expect(status).not.toContainText("格式解码不可用");
});
