import { expect, test, type Page } from "@playwright/test";
import {
  deferCommand,
  expectCommand,
  mountHost,
  readCommands,
  releaseCommand,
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

async function open(page: Page, low = false, loading?: Promise<void>) {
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
  await page.route(/\/(invoice|saved)\.json$/, async (r) => {
    if (loading && r.request().url().endsWith("saved.json")) await loading;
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
            // 延迟发布的样本原文和每行顺序不同，排版丢失会改变交付顺序。
            raw: (loading ? [...texts].reverse() : texts).join("\n"),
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

test("复制全部匹配原行，条件改变清除回执，拒绝时保留查找结果", async ({
  page,
}) => {
  await page.setViewportSize({ width: 640, height: 720 });
  const { find, input, search } = await open(page);
  await find.click();
  const copy = search.getByRole("button", { name: "复制匹配行" });
  await expect(copy).toBeDisabled();
  await input.fill("无此订单");
  await expect(copy).toBeDisabled();
  await input.fill("[ab.07]");
  await input.dispatchEvent("compositionstart");
  await expect(copy).toBeDisabled();
  await input.dispatchEvent("compositionend");
  await search.getByRole("checkbox", { name: "含数字行" }).check();
  await expect(search).toContainText("匹配 3 行");
  await expect(copy).toBeInViewport();
  await deferCommand(page, "copyMatchingLines");
  await copy.click();
  await expectCommand(page, {
    scope: "recognition",
    action: "copyMatchingLines",
    arguments: { resourceUri: "/invoice.json", lineIndexes: [5, 70, 139] },
  });
  await expect(copy).toBeDisabled();
  await expect(search).not.toContainText("已复制");
  await releaseCommand(page, true);
  await expect(search).toContainText("已复制 3 行");
  await input.fill("金额");
  await expect(search).not.toContainText("已复制");
  await deferCommand(page, "copyMatchingLines");
  await copy.press("Enter");
  await expectCommand(page, {
    scope: "recognition",
    action: "copyMatchingLines",
    arguments: { resourceUri: "/invoice.json", lineIndexes: [8] },
  });
  await releaseCommand(page, false);
  await expect(search).toContainText("未确认复制");
  await expect(search).not.toContainText("已复制");
  await expect(input).toHaveValue("金额");
  expect(
    (await readCommands(page)).filter(
      (command) =>
        command.scope === "recognition" && command.action.startsWith("copy"),
    ),
  ).toHaveLength(2);
});

test("查找条件已变时旧回执不替新匹配报成功", async ({ page }) => {
  const { find, input, search } = await open(page);
  await find.click();
  await search.getByRole("checkbox", { name: "含数字行" }).check();
  await expect(search).toContainText("匹配 4 行");
  const copy = search.getByRole("button", { name: "复制匹配行" });
  await deferCommand(page, "copyMatchingLines");
  await copy.click();
  await expectCommand(page, {
    scope: "recognition",
    action: "copyMatchingLines",
    arguments: { resourceUri: "/invoice.json", lineIndexes: [5, 8, 70, 139] },
  });
  await input.fill("订单");
  await expect(search).toContainText("匹配 3 行");
  await expect(copy).toBeDisabled();
  await releaseCommand(page, true);
  await expect(copy).toBeEnabled();
  await expect(search).not.toContainText("已复制");
});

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

for (const order of ["即时", "回执先到", "状态先到", "失败后重读"]) {
  test(`校正命中后继续核对与复制导出完整排版（${order}）`, async ({ page }) => {
    let finish!: () => void;
    const loading =
      order === "即时"
        ? undefined
        : new Promise<void>((resolve) => {
            finish = resolve;
          });
    const { find, input, search, row, next, recognition } = await open(
      page,
      false,
      loading,
    );
    await page.getByRole("combobox", { name: "排版模式" }).selectOption("line");
    await find.click();
    await input.fill("订单");
    await input.press("Enter");
    await next.click();
    await expect(row(70)).toBeFocused();
    await page.keyboard.press("Enter");
    const draft = page.getByRole("textbox", { name: "编辑第 71 行" });
    const matches = search.getByRole("button", { name: "复制匹配行" });
    await draft.fill("已校正");
    await expect(matches).toBeDisabled();
    await expect(next).toBeDisabled();
    const rect = await next.boundingBox();
    if (!rect) throw Error("找不到导航按钮");
    await page.mouse.click(rect.x + rect.width / 2, rect.y + rect.height / 2);
    await expect(draft).toBeFocused();
    await expect(draft).toHaveValue("已校正");
    if (loading) await deferCommand(page, "updateLine");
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
    if (order === "回执先到" || order === "失败后重读") {
      await releaseCommand(page, true);
      await expect(draft).toHaveCount(0);
    }
    if (order === "失败后重读")
      await page.route("/saved.json", (r) => r.fulfill({ status: 404 }), {
        times: 1,
      });
    const reading = page.waitForRequest((r) => r.url().endsWith("/saved.json"));
    await sendState(page, "recognition", {
      ...recognition,
      resultEditOrigin: recognition.structuredResult.url,
      structuredResult: { ...recognition.structuredResult, url: "/saved.json" },
    });
    await reading;
    if (order === "失败后重读") {
      await expect(page.getByText(/无法读取识别结果/)).toBeVisible();
      await expect(search).toHaveCount(0);
      const retry = page.waitForRequest((r) => r.url().endsWith("/saved.json"));
      await page.getByRole("button", { name: /重新读取/ }).click();
      await retry;
    }
    if (loading) {
      await expect(row(70)).toHaveCount(0);
      await expect(matches).toBeDisabled();
      await expect(next).toBeDisabled();
      await expect
        .soft(search.getByRole("status"))
        .toHaveText("正在更新", { timeout: 1500 });
      const delivered = () =>
        page.evaluate(() =>
          (
            window as Window & {
              __testHost: { commands: { action: string }[] };
            }
          ).__testHost.commands.filter((c) => c.action !== "updateLine"),
        );
      const copy = {
        scope: "recognition",
        action: "copyLines",
        arguments: { resourceUri: "/saved.json", mode: "line" },
      };
      await page.keyboard.press("Control+c");
      if (order === "状态先到") {
        expect(await delivered()).toEqual([]);
        await releaseCommand(page, true);
      }
      await expect.poll(delivered).toEqual([copy]);
      await page.getByRole("button", { name: "复制文本", exact: true }).click();
      await page.getByRole("button", { name: "导出", exact: true }).click();
      await page.getByRole("menuitem", { name: "Markdown" }).click();
      await expect.poll(delivered).toEqual([
        copy,
        copy,
        {
          scope: "recognition",
          action: "export",
          arguments: { format: "markdown", textMode: "line" },
        },
      ]);
      finish();
      await expect(row(70)).toContainText("已校正");
    }
    await expect(search).toContainText("匹配 2 行");
    await expect(row(70)).not.toHaveClass(/line-hovered/);
    await next.click();
    await expect(row(139)).toBeFocused();
    await expect(search).toContainText("2/2 · 第 140 行");
    await matches.click();
    await expectCommand(page, {
      scope: "recognition",
      action: "copyMatchingLines",
      arguments: { resourceUri: "/saved.json", lineIndexes: [5, 139] },
    });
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
}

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

for (const side of ["原图", "原文"]) {
  test("指针停在" + side + "键盘查找", async ({ page }) => {
    await page.setViewportSize({ width: 1100, height: 740 });
    const { find, input, row, search } = await open(page);
    await find.click();
    await input.fill("订单");
    const move =
      side === "原图" ? page.locator(".overlay-line").nth(4) : row(4);
    await move.hover();
    await input.press("Shift+Enter");
    await expect(input).toBeFocused();
    await expect(search).toContainText("第 140 行");
    await expect(row(139)).toBeInViewport({ ratio: 1 });
    await page.evaluate(
      () =>
        new Promise<void>((r) =>
          requestAnimationFrame(() => requestAnimationFrame(() => r())),
        ),
    );
    await expect(row(139)).toHaveClass(/line-hovered/);
    // 第 71 行没有框，原图中第 139 个框才对应第 140 行。
    const box = page.locator(".overlay-line").nth(138);
    await expect(box).toHaveClass(/hovered/);
    await expect(box).toBeInViewport({ ratio: 1 });
    await input.press("Enter");
    await expect(row(5)).toHaveClass(/line-hovered/);
  });
}
test("Ctrl+F 不干扰草稿与输入法", async ({ page }) => {
  const { find, input, row } = await open(page);
  await row(5).focus();
  await row(5).dispatchEvent("keydown", {
    key: "f",
    ctrlKey: true,
    isComposing: true,
    bubbles: true,
    cancelable: true,
  });
  await expect(input).toHaveCount(0);
  await page.keyboard.press("Enter");
  const draft = page.getByRole("textbox", { name: "编辑第 6 行" });
  await draft.fill("示例草稿");
  await draft.press("Control+f");
  await expect(draft).toBeFocused();
  await expect(draft).toHaveValue("示例草稿");
  const r = await find.boundingBox();
  if (!r) throw new Error("缺少查找按钮");
  await page.mouse.click(r.x + r.width / 2, r.y + r.height / 2);
  await expect(draft).toBeFocused();
  await expect(input).toHaveCount(0);
  await draft.press("Escape");
  await page.keyboard.press("Control+f");
  await expect(input).toBeFocused();
  await input.fill("订单");
  await input.dispatchEvent("keydown", {
    key: "Enter",
    isComposing: true,
    bubbles: true,
    cancelable: true,
  });
  await expect(page.locator(".line-hovered")).toHaveCount(0);
});

test("条件和命中行都能用 Esc 返回，草稿单独取消", async ({ page }) => {
  const { find, search, row, next } = await open(page);
  const digits = page.getByRole("checkbox", { name: "含数字行" });
  await find.click();
  await digits.focus();
  await page.keyboard.press("Escape");
  await expect(find).toBeFocused();
  await find.click();
  await digits.check();
  await next.click();
  await expect(row(5)).toBeFocused();
  await page.keyboard.press("Enter");
  const editor = page.getByRole("textbox", { name: "编辑第 6 行" });
  await editor.fill("未保存");
  await editor.press("Escape");
  await expect(editor).toHaveCount(0);
  await expect(search).toContainText("1/4");
  await next.click();
  await expect(row(8)).toBeFocused();
  await page.keyboard.press("Escape");
  await expect(find).toBeFocused();
  await expect(search).toHaveCount(0);
});

test("同源校正资源缺行时重新统计，查找和低置信都不把邻行标成已定位", async ({
  page,
}) => {
  const { recognition, row, find, next, input, search } = await open(page);
  async function replace(words: string[], url: string) {
    const lines = words.map((text, index) => ({
      text,
      bbox: [40, 10 + index * 20, 504, 25 + index * 20],
      score: 0.51,
    }));
    await page.route(url, (r) =>
      r.fulfill({
        json: [
          {
            type: "lines",
            schema_version: 1,
            lines,
            modes: { raw: words.join("\n"), line: words.join("\n") },
          },
        ],
      }),
    );
    await sendState(page, "recognition", {
      ...recognition,
      resultEditOrigin: "/invoice.json",
      structuredResult: { ...recognition.structuredResult, url },
    });
  }
  await replace(["甲1", "乙2", "丙3", "丁4"], "/all.json");
  await expect(row(1)).toHaveText("乙2");
  const low = page.getByRole("button", { name: "下一个低置信行" });
  await low.click();
  await expect(row(0)).toBeFocused();
  await find.click();
  await search.getByRole("checkbox").check();
  await next.click();
  await next.click();
  await expect(row(1)).toBeFocused();
  await page.keyboard.press("Enter");
  const editor = page.getByRole("textbox", { name: "编辑第 2 行" });
  await editor.fill("乙9");
  await editor.press("Control+Enter");
  await expectCommand(page, {
    scope: "recognition",
    action: "updateLine",
    arguments: {
      resourceUri: "/all.json",
      lineIndex: 1,
      expectedOldText: "乙2",
      newText: "乙9",
    },
  });
  await expect(editor).toHaveCount(0);
  await replace(["甲1", "丙3", "丁4"], "/short.json");
  await expect(row(1)).toHaveText("丙3");
  await expect(search.getByRole("checkbox")).toBeChecked();
  await expect(search.getByRole("status")).toHaveText("匹配 3 行");
  await next.click();
  await expect(row(0)).toBeFocused();
  await input.press("Escape");
  await low.click();
  await expect(row(0)).toBeFocused();
});

test("同源结果读取失败时不留下禁用的查找栏", async ({ page }) => {
  const { recognition, find, input, search } = await open(page);
  await find.click();
  await input.fill("发票");
  await page.route("/missing.json", (r) => r.fulfill({ status: 404 }));
  await sendState(page, "recognition", {
    ...recognition,
    resultEditOrigin: recognition.structuredResult.url,
    structuredResult: { ...recognition.structuredResult, url: "/missing.json" },
  });
  await expect(page.getByText(/无法读取识别结果/)).toBeVisible();
  await expect(search).toHaveCount(0);
});
