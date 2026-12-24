import { expect, test, type Page } from "@playwright/test";
import {
  deferCommand,
  expectCommand,
  mountHost,
  releaseCommand,
  releaseBeforeState,
  sendState,
  snapshot,
} from "./workbench-host";

const target = (index: number) => ({ index, id: `file-${index + 1}` });
const queue = Array.from({ length: 120 }, (_, index) => {
  const n = index + 1;
  const status =
    n === 97 || n === 120
      ? "failed"
      : n === 113
        ? "cancelled"
        : n === 41
          ? "ownershipunknown"
          : "completed";
  return {
    id: target(index).id,
    name: n === 97 ? "分店.pdf" : "扫描.png",
    inputKind: n === 97 ? "pdf" : "image",
    statusCode: "batch.item." + status,
    ...(n === 97
      ? {
          selectedPageCount: 4,
          completedPageCount: 3,
          pageRange: "1-4",
          problem: "第 4 页识别失败",
          resultSummary: "分店合计 278.50",
        }
      : {}),
    ...(status === "completed" ? { resultSummary: "发票 " + n } : {}),
  };
});

// PDF 在宿主队列中占两个位置。这里只发布当前组的文件及组外的下一目标。
function group(start: number, end: number, back: number) {
  return {
    itemCount: 120,
    completedCount: 116,
    failedCount: 2,
    cancelledCount: 1,
    unconfirmedCount: 1,
    hasExportableResults: true,
    windowStart: start,
    windowSize: end - start,
    previousWindowStart: back,
    nextFailed: target(start === 80 ? 119 : 96),
    nextCancelled: start === 80 ? null : target(112),
    nextUnconfirmed: start === 40 ? null : target(40),
    items: queue.slice(start, end),
  };
}

async function readCommands(page: Page) {
  return page.evaluate(
    () =>
      (window as Window & { __testHost: { commands: unknown[] } }).__testHost
        .commands,
  );
}

async function openBatch(page: Page) {
  await mountHost(page, {
    ...snapshot,
    route: "batch",
    capabilities: ["batch.add", "batch.run", "batch.export"],
    features: { batch: group(0, 40, 0) },
  });
}

async function checkItem(page: Page, n: number) {
  const item = page.getByRole("listitem").filter({
    has: page.locator(".batch-position", {
      hasText: new RegExp("^" + n + "$"),
    }),
  });
  await expect(item).toBeInViewport({ ratio: 1 });
  await expect
    .poll(() => item.evaluate((el) => el.contains(document.activeElement)))
    .toBe(true);
}

test("按状态跨组核对部分结果，取消项不冒用上一个文件的预览", async ({
  page,
}) => {
  await page.setViewportSize({ width: 1100, height: 740 });
  await openBatch(page);
  const preview = page.getByRole("region", { name: "结果预览" });
  await expect(preview).toContainText("发票 1");
  const failed = page.getByRole("button", { name: /失败/ });
  await deferCommand(page, "setWindow");
  await failed.click();
  await expectCommand(page, {
    scope: "batch",
    action: "setWindow",
    arguments: { start: 96 },
  });
  await sendState(page, "batch", group(80, 119, 40));
  await releaseCommand(page, true);
  await checkItem(page, 97);
  await expect(page.getByText("已识别 3/4 页")).toBeVisible();
  await expect(preview).toContainText("已完成 3 页，共选 4 页");
  await expect(preview).toContainText("第 4 页识别失败");
  await expect(preview).toContainText("分店合计 278.50");

  const cancelled = page.getByRole("button", { name: /已取消/ });
  await cancelled.focus();
  await page.keyboard.press("Enter");
  await checkItem(page, 113);
  await expect(preview).not.toContainText(/分店合计|发票/);

  await failed.click();
  await checkItem(page, 97);
  await failed.click();
  await expectCommand(page, {
    scope: "batch",
    action: "setWindow",
    arguments: { start: 119 },
  });
  await sendState(page, "batch", group(119, 120, 80));
  await checkItem(page, 120);
  await failed.click();
  await expect.poll(async () => (await readCommands(page)).length).toBe(3);
  await sendState(page, "batch", group(80, 119, 40));
  await checkItem(page, 97);
  const commands = await readCommands(page);
  expect(commands).toEqual(
    [96, 119, 96].map((start) => ({
      scope: "batch",
      action: "setWindow",
      arguments: { start },
    })),
  );
});
for (const result of ["确认", "拒绝", "目标已替换"]) {
  test(`切组快照先到后${result}，不把同名成功文件当成未确认项`, async ({
    page,
  }) => {
    await openBatch(page);
    await deferCommand(page, "setWindow");
    await page.getByRole("button", { name: /未确认/ }).click();
    const second = group(40, 80, 0);
    if (result === "目标已替换")
      second.items[0] = { ...second.items[0], id: "replacement" };
    await sendState(page, "batch", second);
    const preview = page.getByRole("region", { name: "结果预览" });
    await expect(preview).toContainText("等待确认第 41 项");
    await expect(preview).not.toContainText(/当前文件|发票/);
    await expect(
      page.locator('li.batch-item[aria-current="true"]'),
    ).toHaveCount(0);
    await releaseCommand(page, result !== "拒绝");
    if (result === "确认") {
      await checkItem(page, 41);
      await expect(preview).not.toContainText("发票");
    } else {
      await expect(preview).toContainText("请在队列中选择要查看的文件");
      await expect(preview).not.toContainText(/当前文件|发票/);
      await expect(
        page.locator('li.batch-item[aria-current="true"]'),
      ).toHaveCount(0);
      await page
        .getByRole("button", { name: "查看 扫描.png 的文本结果" })
        .first()
        .click();
      await expect(preview).toContainText("发票 42");
    }
  });
}
test("回执先到时保护旧组页码，重新同步后才解锁", async ({ page }) => {
  // 宿主重新同步返回第二组。第三组为 WebView 当前的旧快照。
  await mountHost(page, {
    ...snapshot,
    route: "batch",
    capabilities: ["batch.add", "batch.run", "batch.export"],
    features: { batch: group(40, 80, 0) },
  });
  const previous = group(80, 119, 40);
  await sendState(page, "batch", previous);
  const range = page.getByRole("textbox", { name: "分店.pdf 的页码范围" });
  await expect(range).toBeEnabled();
  await page.getByRole("button", { name: /未确认/ }).click();
  await expect(
    page.getByRole("button", { name: "重新同步队列" }),
  ).toBeVisible();
  await sendState(page, "batch", previous);
  await expect(range).toBeDisabled();
  await page.getByRole("button", { name: "重新同步队列" }).click();
  await checkItem(page, 41);
  await expect(range).toHaveCount(0);
  await sendState(page, "batch", previous);
  await expect(range).toBeEnabled();
  await expect(range).toHaveValue("1-4");
  expect(await readCommands(page)).toEqual([
    { scope: "batch", action: "setWindow", arguments: { start: 40 } },
  ]);
});

test("定位未确认项可从被拒绝的切组恢复，点击统计不提交页码草稿", async ({
  page,
}) => {
  await page.setViewportSize({ width: 720, height: 730 });
  await openBatch(page);
  const unknown = page.getByRole("button", { name: /未确认/ });
  await deferCommand(page, "setWindow");
  await unknown.click();
  await expectCommand(page, {
    scope: "batch",
    action: "setWindow",
    arguments: { start: 40 },
  });
  await releaseCommand(page, false);
  await expect(unknown).toBeEnabled();
  await unknown.click();
  // 收到成功回执后队列仍可能先重发上一组，不能把它当作定位失败。
  await expect(
    page.getByRole("button", { name: "重新同步队列" }),
  ).toBeVisible();
  await sendState(page, "batch", {
    ...group(0, 40, 0),
    inputKindNotice: "状态更新",
  });
  await expect(page.getByText("状态更新")).toBeVisible();
  await expect(unknown).toBeDisabled();
  await sendState(page, "batch", group(40, 80, 0));
  await checkItem(page, 41);
  const preview = page.getByRole("region", { name: "结果预览" });
  await expect(preview).not.toContainText("发票");
  const failed = page.getByRole("button", { name: /失败/ });
  await failed.click();
  await expectCommand(page, {
    scope: "batch",
    action: "setWindow",
    arguments: { start: 96 },
  });
  await sendState(page, "batch", group(80, 119, 40));
  await checkItem(page, 97);
  const range = page.getByRole("textbox", { name: "分店.pdf 的页码范围" });
  await range.fill("2-");
  await unknown.scrollIntoViewIfNeeded();
  const loc = await unknown.boundingBox();
  if (!loc) throw new Error("未确认统计不可见");
  await page.mouse.click(loc.x + loc.width / 2, loc.y + loc.height / 2);
  await expect(range).toBeFocused();
  await expect(range).toHaveValue("2-");
  const commands = await readCommands(page);
  expect(commands).toEqual(
    [40, 40, 96].map((start) => ({
      scope: "batch",
      action: "setWindow",
      arguments: { start },
    })),
  );
});

for (const timing of ["返回后完成", "离页时完成", "先到快照"]) {
  test(`跨组定位期间切换页面（${timing}）时保护页码且不重复请求`, async ({
    page,
  }) => {
    await openBatch(page);
    await sendState(page, "batch", group(80, 119, 40));
    const range = page.getByRole("textbox", { name: "分店.pdf 的页码范围" });
    const unknown = page.getByRole("button", { name: /未确认/ });
    const preview = page.getByRole("region", { name: "结果预览" });
    await expect(range).toBeEnabled();
    await deferCommand(page, "setWindow");
    await unknown.click();
    const command = {
      scope: "batch",
      action: "setWindow",
      arguments: { start: 40 },
    };
    await expectCommand(page, command);
    await page.getByRole("link", { name: "二维码与条码" }).click();
    await expect(
      page.getByRole("heading", { name: "二维码与条码" }),
    ).toBeVisible();
    if (timing === "离页时完成") await releaseCommand(page, true);
    if (timing !== "返回后完成")
      await sendState(page, "batch", group(40, 80, 0));
    await page.getByRole("link", { name: "批量识别" }).click();
    if (timing !== "离页时完成") {
      await expect(unknown).toBeDisabled();
      if (timing === "返回后完成") {
        await expect(range).toBeDisabled();
        await expect(range).toHaveValue("1-4");
      } else {
        await expect(preview).toContainText("等待确认第 41 项");
        await expect(preview).not.toContainText("发票 42");
      }
      await releaseCommand(page, true);
      if (timing === "返回后完成")
        await sendState(page, "batch", group(40, 80, 0));
    }
    await checkItem(page, 41);
    await expect(preview).not.toContainText("发票 42");
    expect(
      (await readCommands(page)).filter(
        (c) => (c as { scope: string }).scope === "batch",
      ),
    ).toEqual([command]);
  });
}

test("定位被拒时不恢复手动翻组前的同名文件", async ({ page }) => {
  await openBatch(page);
  const second = group(40, 80, 0);
  const preview = page.getByRole("region", { name: "结果预览" });
  await sendState(page, "batch", second);
  await page
    .getByRole("button", { name: "查看 扫描.png 的文本结果" })
    .first()
    .click();
  await expect(preview).toContainText("发票 42");
  await page.getByRole("button", { name: "上一组" }).click();
  await sendState(page, "batch", group(0, 40, 0));
  await expect(preview).toContainText("发票 1");
  await deferCommand(page, "setWindow");
  await page.getByRole("button", { name: /未确认/ }).click();
  await sendState(page, "batch", second);
  await expect(preview).toContainText("等待确认第 41 项");
  await releaseCommand(page, false);
  await expect(page.getByText(/未能定位到目标/)).toBeVisible();
  await expect(preview).toContainText("请在队列中选择要查看的文件");
  await expect(preview).not.toContainText(/发票|当前文件/);
  await expect(page.locator('li.batch-item[aria-current="true"]')).toHaveCount(
    0,
  );
});

test("异起点新队列在重新同步后解除失效定位，不再误选", async ({ page }) => {
  const replacement = group(0, 40, 0);
  replacement.items = replacement.items.map((item) => ({
    ...item,
    id: "next-" + item.id,
    resultSummary: "替换发票",
  }));
  replacement.nextUnconfirmed = { id: "next-file-41", index: 40 };
  await mountHost(page, {
    ...snapshot,
    route: "batch",
    capabilities: ["batch.add", "batch.run", "batch.export"],
    features: { batch: replacement },
  });
  await sendState(page, "batch", group(80, 119, 40));
  await deferCommand(page, "setWindow");
  const unknown = page.getByRole("button", { name: /未确认/ });
  await unknown.click();
  await releaseBeforeState(page);
  await sendState(page, "batch", replacement);
  const resync = page.getByRole("button", { name: "重新同步队列" });
  await expect(unknown).toBeDisabled();
  await resync.click();
  await expect(page.getByText("队列已变化，未定位到目标。")).toBeVisible();
  await expect(unknown).toBeEnabled();
  await expect(page.getByRole("button", { name: "下一组" })).toBeEnabled();
  await expect(
    page.getByRole("region", { name: "结果预览" }),
  ).not.toContainText("替换发票");
  expect(await readCommands(page)).toEqual([
    { scope: "batch", action: "setWindow", arguments: { start: 40 } },
  ]);
});

test("手动翻组再返回批量页时不将历史定位的焦点移到默认预览", async ({
  page,
}) => {
  await openBatch(page);
  await sendState(page, "batch", group(80, 119, 40));
  await page.getByRole("button", { name: /已取消/ }).click();
  await checkItem(page, 113);
  await page.getByRole("button", { name: "上一组" }).click();
  await sendState(page, "batch", group(40, 80, 0));
  await page.getByRole("link", { name: "二维码与条码" }).click();
  await expect(
    page.getByRole("heading", { name: "二维码与条码" }),
  ).toBeVisible();
  await page.getByRole("link", { name: "批量识别" }).click();
  await expect(page.getByRole("region", { name: "结果预览" })).toContainText(
    "发票 42",
  );
  expect(
    await page.evaluate(
      () =>
        document.activeElement?.closest("li.batch-item")?.textContent ?? null,
    ),
  ).toBeNull();
});

test("同起点队列替换后，定位等待期间及确认后均不展示其他文件", async ({
  page,
}) => {
  await openBatch(page);
  const preview = page.getByRole("region", { name: "结果预览" });
  await deferCommand(page, "setWindow");
  await page.getByRole("button", { name: /未确认/ }).click();
  const replacement = group(0, 40, 0);
  replacement.items = replacement.items.map((item) => ({
    ...item,
    id: "fresh-" + item.id,
    resultSummary: "替换发票",
  }));
  replacement.nextUnconfirmed = { id: "fresh-41", index: 40 };
  await sendState(page, "batch", replacement);
  await expect(preview).toContainText("等待确认第 41 项");
  await expect(preview).not.toContainText("替换发票");
  await releaseCommand(page, true);
  await expect(page.getByText(/队列已变化/)).toBeVisible();
  await expect(preview).not.toContainText("替换发票");
});

for (const releaseFirst of [false, true])
  test(`手动翻组的快照${releaseFirst ? "晚于" : "早于"}定位回执时，仍保护旧组页码`, async ({
    page,
  }) => {
    await openBatch(page);
    await sendState(page, "batch", group(119, 120, 80));
    const unknown = page.getByRole("button", { name: /未确认/ });
    await page.getByRole("button", { name: "上一组" }).click();
    await expectCommand(page, {
      scope: "batch",
      action: "setWindow",
      arguments: { start: 80 },
    });
    await expect(unknown).toBeEnabled();
    await deferCommand(page, "setWindow");
    await unknown.click();
    await expectCommand(page, {
      scope: "batch",
      action: "setWindow",
      arguments: { start: 40 },
    });
    if (releaseFirst) await releaseCommand(page, true);
    await sendState(page, "batch", group(80, 119, 40));
    if (!releaseFirst) await releaseCommand(page, true);
    const range = page.getByRole("textbox", { name: "分店.pdf 的页码范围" });
    await expect(range).toBeVisible();
    await expect(range).toBeDisabled();
    await expect(unknown).toBeDisabled();
    await sendState(page, "batch", group(40, 80, 0));
    await checkItem(page, 41);
    const preview = page.getByRole("region", { name: "结果预览" });
    await expect(preview).not.toContainText("发票 42");
    expect(await readCommands(page)).toEqual(
      [80, 40].map((start) => ({
        scope: "batch",
        action: "setWindow",
        arguments: { start },
      })),
    );
  });

test("定位过程中识别启动不认领同名成功邻项，仍可取消识别", async ({ page }) => {
  await openBatch(page);
  const preview = page.getByRole("region", { name: "结果预览" });
  await page.getByRole("button", { name: "开始识别" }).click();
  const unknown = page.getByRole("button", { name: /未确认/ });
  await expect(unknown).toBeEnabled();
  await deferCommand(page, "setWindow");
  await unknown.click();
  await expectCommand(page, {
    scope: "batch",
    action: "setWindow",
    arguments: { start: 40 },
  });
  const running = (start: number) => ({
    ...group(start, start + 40, 0),
    isRunning: true,
    unconfirmedCount: 0,
    cancelledCount: 0,
    nextFailed: null,
    nextUnconfirmed: null,
    nextCancelled: null,
  });
  await sendState(page, "batch", running(0));
  await expect(page.getByRole("button", { name: "取消全部" })).toBeEnabled();
  await sendState(page, "batch", running(40));
  await expect(
    page.locator(".batch-position", { hasText: /^41$/ }),
  ).toBeVisible();
  await expect(preview).not.toContainText("发票 42");
  await releaseCommand(page, true);
  await expect(preview).not.toContainText("发票 42");
  await sendState(page, "batch", group(40, 80, 0));
  await expect(unknown).toBeEnabled();
  await expect(page.locator('li.batch-item[aria-current="true"]')).toHaveCount(
    0,
  );
  await expect(preview).not.toContainText("发票 42");
  await unknown.click();
  await checkItem(page, 41);
});

function firstDocuments(removed: boolean) {
  const before = group(0, 39, 0);
  const first = {
    ...before.items[0],
    inputKind: "pdf",
    name: "第一页.pdf",
    pageRange: "1-4",
    selectedPageCount: 4,
    completedPageCount: 4,
  };
  const shift = removed ? 1 : 0;
  return {
    ...before,
    itemCount: 120 - shift,
    completedCount: 116 - shift,
    nextFailed: { ...target(96), index: 96 - shift },
    nextUnconfirmed: { ...target(40), index: 40 - shift },
    nextCancelled: { ...target(112), index: 112 - shift },
    items: [first, ...queue.slice(1 + shift, 39 + shift)],
  };
}

test("移除回执先到时等待新下标，不让旧页码草稿与定位交错", async ({ page }) => {
  await openBatch(page);
  await sendState(page, "batch", firstDocuments(false));
  const pdf = page.getByRole("textbox", { name: "第一页.pdf 的页码范围" });
  const cancelled = page.getByRole("button", { name: /已取消/ });
  await deferCommand(page, "removeItem");
  await page.getByRole("button", { name: "移除 扫描.png" }).first().click();
  await expectCommand(page, {
    scope: "batch",
    action: "removeItem",
    arguments: { itemId: "file-2" },
  });
  await releaseBeforeState(page);
  await expect(
    page.getByRole("button", { name: "重新同步队列" }),
  ).toBeVisible();
  await expect(cancelled).toBeDisabled();
  await expect(pdf).toBeDisabled();
  await sendState(page, "batch", firstDocuments(true));
  await expect(pdf).toHaveValue("1-4");
  await expect(pdf).toBeEnabled();
  await cancelled.click();
  await expectCommand(page, {
    scope: "batch",
    action: "setWindow",
    arguments: { start: 111 },
  });
  await expect(pdf).toBeDisabled();
  await sendState(page, "batch", {
    ...group(80, 119, 39),
    windowStart: 79,
    itemCount: 119,
    completedCount: 115,
    nextUnconfirmed: { ...target(40), index: 39 },
    nextFailed: { ...target(119), index: 118 },
  });
  await checkItem(page, 112);
  await expect(page.getByRole("region", { name: "结果预览" })).toContainText(
    "任务已取消",
  );
  expect(await readCommands(page)).toHaveLength(2);
});

for (const merged of [false, true])
  test(`手动切组回执先到时不在旧组定位同名文件（${merged ? "合并投递" : "直接投递"}）`, async ({
    page,
  }) => {
    await openBatch(page);
    await sendState(page, "batch", group(80, 119, 40));
    const cancelled = page.getByRole("button", { name: /已取消/ });
    await deferCommand(page, "setWindow");
    await page.getByRole("button", { name: "上一组" }).click();
    await expectCommand(page, {
      scope: "batch",
      action: "setWindow",
      arguments: { start: 40 },
    });
    await releaseBeforeState(page);
    await expect(
      page.getByRole("button", { name: "重新同步队列" }),
    ).toBeVisible();
    if (merged) {
      // 先前的 batch 状态被更新的同类帧合并，图像与识别投影先到。
      await sendState(page, "imageEdit", {}, 1);
      await sendState(page, "recognition", {});
    }
    const range = page.getByRole("textbox", { name: "分店.pdf 的页码范围" });
    await expect(range).toBeDisabled();
    await expect(range).toHaveValue("1-4");
    await expect(cancelled).toBeDisabled();
    await sendState(page, "batch", group(40, 80, 0));
    await cancelled.click();
    await expectCommand(page, {
      scope: "batch",
      action: "setWindow",
      arguments: { start: 112 },
    });
    await sendState(page, "batch", group(80, 119, 40));
    await checkItem(page, 113);
    const preview = page.getByRole("region", { name: "结果预览" });
    await expect(preview).toContainText("任务已取消");
    await expect(preview).not.toContainText("发票 42");
    expect(await readCommands(page)).toHaveLength(2);
  });

test("开始识别先发布队列时不等待无关页面的修订", async ({ page }) => {
  await openBatch(page);
  await deferCommand(page, "start");
  await page.getByRole("button", { name: "开始识别" }).click();
  await expectCommand(page, { scope: "batch", action: "start", arguments: {} });
  await sendState(page, "batch", {
    ...group(0, 40, 0),
    isRunning: true,
    unconfirmedCount: 0,
    cancelledCount: 0,
    nextUnconfirmed: null,
    nextCancelled: null,
    nextFailed: null,
  });
  await sendState(page, "imageEdit", {});
  await releaseCommand(page, true);
  await expect(page.getByRole("button", { name: "下一组" })).toBeEnabled();
  await expect(page.getByRole("button", { name: "取消全部" })).toBeEnabled();
  await expect(page.getByRole("button", { name: "重新同步队列" })).toHaveCount(
    0,
  );
});
