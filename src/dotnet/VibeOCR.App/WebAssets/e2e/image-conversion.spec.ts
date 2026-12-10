import { expect, test, type Page } from "@playwright/test";
import type { HostCommand } from "../src/bridge/client";
import { DEFAULT_EDITOR_PREFERENCES } from "../src/components/editorPreferences";
import {
  deferCommand,
  expectCommand,
  mountHost,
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

async function mountConversion(page: Page, itemCount: number) {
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
      imageConversion: { itemCount, batchId: null, items: [] },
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
