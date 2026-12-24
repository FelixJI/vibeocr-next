import { expect, test, type Page } from "@playwright/test";
import {
  expectCommand,
  mountHost,
  sendState,
  snapshot,
} from "./workbench-host";

const ID = "订单[AB.０７]";
const rows = Array.from({ length: 145 }, (_, index) => ({
  text: [5, 70, 139].includes(index)
    ? ID
    : index === 8
      ? "金额 ￥12.00"
      : "备注",
  score: index === 70 ? null : 0.98,
  bbox: index === 70 ? null : [50, index * 6, 880, index * 6 + 5],
}));

async function open(page: Page, low = false) {
  const initial = rows.map((row, index) =>
    low && [1, 144].includes(index) ? { ...row, score: 0.61 } : row,
  );
  const recognition = {
    isBusy: false,
    statusCode: "recognition.completed",
    input: { url: "/invoice.svg", mediaType: "image/png", byteLength: 300 },
    structuredResult: {
      url: "/invoice.json",
      mediaType: "application/json",
      byteLength: 7000,
    },
    result: { url: "/invoice.txt", mediaType: "text/plain", byteLength: 900 },
    resultImage: {
      url: "/invoice.svg",
      mediaType: "image/png",
      byteLength: 300,
    },
  };
  for (const url of ["/invoice.svg", "/second.svg"]) {
    await page.route(url, (r) =>
      r.fulfill({
        contentType: "image/svg+xml",
        body: '<svg xmlns="http://www.w3.org/2000/svg" width="320" height="2600"/>',
      }),
    );
  }
  await page.route("/invoice.txt", (r) =>
    r.fulfill({
      contentType: "text/plain",
      body: initial.map((r) => r.text).join("\n"),
    }),
  );
  await page.route(/\/(invoice|saved)\.json$/, (r) => {
    const lines = r.request().url().endsWith("saved.json")
      ? initial.map((row, i) => (i === 70 ? { ...row, text: "已校正" } : row))
      : initial;
    const texts = lines.map((row) => row.text);
    return r.fulfill({
      json: [
        {
          type: "lines",
          schema_version: 1,
          lines,
          modes: {
            raw: texts.join("\n"),
            line: texts.join("\n"),
            merged: texts.join(""),
          },
        },
      ],
    });
  });
  await mountHost(page, { ...snapshot, features: { recognition } });
  const find = page.getByRole("button", { name: "查找", exact: true });
  await expect(find).toBeVisible();
  return {
    recognition,
    find,
    input: page.getByRole("searchbox", { name: "查找文字" }),
    search: page.getByRole("search", { name: "查找行" }),
    row: (index: number) => page.locator(`[data-line-index="${index}"]`),
    next: page.getByRole("button", { name: /下一个匹配/ }),
  };
}

test("无低分也可循环查找，缺框行不沿用邻行框，保留查找输入焦点", async ({
  page,
}) => {
  await page.setViewportSize({ width: 1100, height: 740 });
  const { find, search, input, row, recognition } = await open(page);
  await find.click();
  await expect(input).toBeFocused();
  await input.fill("[ab.07]");
  await expect(search).toContainText("匹配 3 行");
  for (const [i, key] of [
    [5, "Enter"],
    [70, "Enter"],
    [139, "Enter"],
    [5, "Enter"],
    [139, "Shift+Enter"],
  ] as const) {
    await input.press(key);
    await expect(input).toBeFocused();
    await expect(search).toContainText(
      `匹配 ${[5, 70, 139].indexOf(i) + 1}/3 · 第 ${i + 1} 行`,
    );
    await expect(row(i)).toBeInViewport({ ratio: 1 });
    await expect(row(i)).toHaveClass(/line-hovered/);
    const box = page.locator(".overlay-line.hovered");
    if (i === 70) await expect(box).toHaveCount(0);
    else
      await expect(
        page.locator(".overlay-line").nth(i > 70 ? i - 1 : i),
      ).toHaveClass(/hovered/);
  }
  await input.fill("不在原文中");
  await expect(search).toContainText("无匹配");
  await expect(page.locator(".line-hovered")).toHaveCount(0);
  await input.clear();
  await expect(search.getByRole("status")).toBeEmpty();
  await search.getByText("含数字行").click();
  await expect(search).toContainText("匹配 4 行");
  await input.fill("订单");
  await input.press("Enter");
  await expect(search).toContainText("1/3");
  await sendState(page, "recognition", {
    ...recognition,
    resultImage: { ...recognition.resultImage, url: "/second.svg" },
  });
  await expect(find).toBeVisible();
  await expect(page.locator(".line-hovered")).toHaveCount(0);
  await find.click();
  await expect(input).toHaveValue("");
  await expect(search.getByRole("checkbox")).not.toBeChecked();
});

test("校正命中使用宿主原行号，命中消失后继续核对与复制导出完整排版", async ({
  page,
}) => {
  const { find, input, search, next, row, recognition } = await open(page);
  await page.getByRole("combobox", { name: "排版模式" }).selectOption("line");
  await find.click();
  await input.fill("订单");
  await input.press("Enter");
  await next.click();
  await expect(row(70)).toBeFocused();
  await page.keyboard.press("Enter");
  const draft = page.getByRole("textbox", { name: "编辑第 71 行" });
  await draft.fill("已校正");
  await expect(next).toBeDisabled();
  const rect = await next.boundingBox();
  if (!rect) throw Error("找不到导航按钮");
  await page.mouse.click(rect.x + rect.width / 2, rect.y + rect.height / 2);
  await expect(draft).toBeFocused();
  await expect(draft).toHaveValue("已校正");
  await draft.press("Control+Enter");
  await expectCommand(page, {
    scope: "recognition",
    action: "updateLine",
    arguments: {
      resourceUri: "/invoice.json",
      lineIndex: 70,
      expectedOldText: ID,
      newText: "已校正",
    },
  });
  await sendState(page, "recognition", {
    ...recognition,
    resultEditOrigin: recognition.structuredResult.url,
    structuredResult: { ...recognition.structuredResult, url: "/saved.json" },
  });
  await expect(search).toContainText("匹配 2 行");
  await expect(row(70)).not.toHaveClass(/line-hovered/);
  await next.click();
  await expect(row(139)).toBeFocused();
  await expect(search).toContainText("2/2 · 第 140 行");
  await page.getByRole("button", { name: "复制文本", exact: true }).click();
  await expectCommand(page, {
    scope: "recognition",
    action: "copyLines",
    arguments: { resourceUri: "/saved.json", mode: "line" },
  });
  await page.getByRole("button", { name: "导出", exact: true }).click();
  await page.getByRole("menuitem", { name: "Markdown" }).click();
  await expectCommand(page, {
    scope: "recognition",
    action: "export",
    arguments: { format: "markdown", textMode: "line" },
  });
});

test("窄窗查找和低置信进度互不干扰，Esc 只关闭查找栏", async ({ page }) => {
  await page.setViewportSize({ width: 640, height: 820 });
  const { find, input, search, next, row } = await open(page, true);
  const low = page.getByRole("button", { name: "下一个低置信行" });
  await expect(low).toBeInViewport();
  await expect(find).toBeInViewport();
  await low.click();
  await expect(row(1)).toBeFocused();
  await page.keyboard.press("Control+f");
  await expect(input).toBeFocused();
  await input.fill("订单");
  await input.press("Shift+Enter");
  await expect(search).toContainText("3/3 · 第 140 行");
  await expect(next).toBeInViewport({ ratio: 1 });
  await expect(row(139)).toBeInViewport({ ratio: 1 });
  await input.press("Escape");
  await expect(search).toHaveCount(0);
  await expect(low).toBeVisible();
  await low.click();
  await expect(row(144)).toBeFocused();
  expect(
    await page.evaluate(() => document.documentElement.scrollWidth),
  ).toBeLessThanOrEqual(640);
});
