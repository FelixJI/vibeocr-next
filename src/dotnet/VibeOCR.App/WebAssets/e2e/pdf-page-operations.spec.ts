import { expect, test } from "@playwright/test";
import {
  deferCommand,
  expectCommand,
  mountHost,
  readCommands,
  rejectNextCommand,
  releaseCommand,
  sendState,
  snapshot,
} from "./workbench-host";

const documentId = "abcdef0123456789abcdef0123456789";

function selectionFrame() {
  return {
    documentId,
    revision: 9,
    pageCount: 129,
    windowStart: 0,
    selectedPages: [1],
    selectedPage: 1,
    pages: Array.from({ length: 64 }, (_, index) => ({
      index,
      statusCode: "pdf.page.none",
      detected: true,
    })),
  };
}

test("PDF 总览按页码一次替换跨组的勾选，等待宿主返回后才更新", async ({
  page,
}) => {
  await page.setViewportSize({ width: 640, height: 768 });
  const pdf = selectionFrame();
  await mountHost(page, { ...snapshot, route: "pdf", features: { pdf } });
  const trigger = page.getByRole("button", { name: "按页码选择" });
  await expect(trigger).toBeInViewport();
  await trigger.click();
  const range = page.getByRole("textbox", { name: "页码范围" });
  await expect(range).toBeFocused();
  await expect(page.getByText("应用后会替换当前勾选。")).toBeVisible();
  await range.fill("  \n  ");
  await range.press("Enter");
  await expect(page.getByText(/第 1 段为空，请填写页码/)).toBeVisible();
  await expect(
    page.getByText("已选 1 / 129 页", { exact: true }),
  ).toBeVisible();
  expect(
    (await readCommands(page)).filter((c) => c.action === "selectPages"),
  ).toHaveLength(0);
  await range.fill("1，60 - 69, r1, 63-65");
  await expect(
    page.getByText("将选中 12 页，替换当前勾选的 1 页。"),
  ).toBeVisible();
  await expect(
    page.getByRole("button", { name: "替换勾选", exact: true }),
  ).toBeInViewport();
  await deferCommand(page, "selectPages");
  await range.press("Enter");
  const pages = [0, ...Array.from({ length: 10 }, (_, i) => 59 + i), 128];
  await expectCommand(page, {
    scope: "pdf",
    action: "selectPages",
    arguments: { documentId, documentRevision: 9, pages },
  });
  await expect(
    page.getByRole("button", { name: "替换勾选", exact: true }),
  ).toBeDisabled();
  await releaseCommand(page);
  await expect(range).toHaveCount(0);
  await expect(
    page.getByText("已选 1 / 129 页", { exact: true }),
  ).toBeVisible();
  const selected = { ...pdf, selectedPages: pages, selectedPage: 0 };
  await sendState(page, "pdf", selected);
  await expect(
    page.getByText("已选 12 / 129 页", { exact: true }),
  ).toBeVisible();
  await expect(
    page.getByRole("checkbox", { name: "选择第 1 页", exact: true }),
  ).toBeChecked();
  await expect(
    page.getByRole("checkbox", { name: "选择第 2 页", exact: true }),
  ).not.toBeChecked();
  const commands = (await readCommands(page)).filter(
    (c) =>
      c.scope === "pdf" &&
      ["selectPages", "selectPage", "selectAll", "setWindow"].includes(
        c.action,
      ),
  );
  expect(commands.map((c) => c.action)).toEqual(["selectPages"]);
  await page.getByRole("button", { name: "状态格", exact: true }).click();
  await expect(
    page.getByRole("button", { name: /^第 60 页，已勾选/ }),
  ).toBeVisible();
  await expect(page.getByRole("button", { name: "下一组" })).toBeInViewport();
  await trigger.click();
  await range.fill("1-5,,7");
  await expect(
    page.getByRole("button", { name: "替换勾选", exact: true }),
  ).toBeDisabled();
  await expect(page.getByText(/第 2 段为空/)).toBeVisible();
  await range.press("Escape");
  await expect(range).toHaveCount(0);
  await expect(trigger).toBeFocused();
  expect(
    (await readCommands(page)).filter((c) => c.action === "selectPages"),
  ).toHaveLength(1);
});

test("PDF 页码草稿不跨修订或文档，拒绝提交可修正，迟到回执不清空新文档", async ({
  page,
}) => {
  const pdf = selectionFrame();
  await mountHost(page, { ...snapshot, route: "pdf", features: { pdf } });
  const trigger = page.getByRole("button", { name: "按页码选择" });
  const range = page.getByRole("textbox", { name: "页码范围" });
  const apply = page.getByRole("button", { name: "替换勾选", exact: true });
  await page.getByRole("button", { name: "状态格", exact: true }).click();
  await trigger.click();
  await range.fill("1-4");
  await sendState(page, "pdf", { ...pdf, isBusy: true });
  await expect(apply).toBeDisabled();
  const reordered = { ...pdf, revision: 10 };
  await sendState(page, "pdf", reordered);
  await expect(range).toHaveCount(0);
  await trigger.click();
  await expect(range).toHaveValue("");
  await range.fill("1,130");
  await range.press("Enter");
  await expect(apply).toBeDisabled();
  expect(
    (await readCommands(page)).some((c) => c.action === "selectPages"),
  ).toBe(false);
  await range.fill("4-6");
  await rejectNextCommand(page);
  await apply.click();
  await expect(page.getByText(/未确认新的勾选/)).toBeVisible();
  await expect(range).toHaveValue("4-6");
  await expect(
    page.getByText("已选 1 / 129 页", { exact: true }),
  ).toBeVisible();
  await deferCommand(page, "selectPages");
  await range.fill("7-8");
  await apply.click();
  await expectCommand(page, {
    scope: "pdf",
    action: "selectPages",
    arguments: { documentId, documentRevision: 10, pages: [6, 7] },
  });
  await sendState(page, "pdf", {
    ...reordered,
    documentId: "fedcba0123456789abcdef0123456789",
  });
  await expect(range).toHaveCount(0);
  await trigger.click();
  await expect(range).toHaveValue("");
  await range.fill("11");
  await releaseCommand(page);
  await expect(range).toHaveValue("11");
  await expect(
    page.getByText("已选 1 / 129 页", { exact: true }),
  ).toBeVisible();
});

test("narrow PDF page operations remain keyboard reachable and keep explicit scope", async ({
  page,
}, testInfo) => {
  await page.setViewportSize({ width: 640, height: 768 });
  await mountHost(page, {
    ...snapshot,
    route: "pdf",
    features: {
      pdf: {
        documentId,
        pageCount: 129,
        selectedPages: [63, 128],
        selectedPage: 63,
        revision: 9,
        windowStart: 64,
        pages: [
          {
            index: 64,
            statusCode: "pdf.page.none",
            detected: true,
            width: 300,
            height: 500,
            rotation: 0,
          },
        ],
      },
    },
  });
  // “页面工具与导出”是页脚入口弹出的面板（不占常驻高度）；点工具栏等面板外区域会
  // 收起，面板内操作前需重新点入口。
  await page.getByText("页面工具与导出").click();
  await page.getByLabel("方向操作范围").selectOption("all");
  const reverse = page.getByRole("button", { name: "逆时针 90°" });
  await reverse.focus();
  await reverse.press("Enter");
  await expectCommand(page, {
    scope: "pdf",
    action: "rotate",
    arguments: { documentId, documentRevision: 9, degrees: -90, range: "all" },
  });
  const forward = page.getByRole("button", { name: "第 65 页向后移动" });
  await forward.focus();
  await forward.press("Enter");
  await expectCommand(page, {
    scope: "pdf",
    action: "movePage",
    arguments: {
      documentId,
      documentRevision: 9,
      fromIndex: 64,
      toIndex: 65,
      revision: 9,
    },
  });
  await page.getByRole("button", { name: "全选页面" }).click();
  await expectCommand(page, {
    scope: "pdf",
    action: "selectAll",
    arguments: { documentId, documentRevision: 9, selected: true },
  });
  // 插入输入在弹出面板内：上面的工具栏点击已把它收起，先重新展开。
  await page.getByText("页面工具与导出").click();
  await expect(page.getByLabel("插入到第几页后（0 为开头）")).toBeVisible();
  await page.getByLabel("插入到第几页后（0 为开头）").fill("129");
  await page.getByLabel("空白页宽度 pt").fill("640");
  await page.getByLabel("空白页高度 pt").fill("480");
  const insert = page.getByRole("button", { name: "插入空白页" });
  await insert.focus();
  await insert.press("Enter");
  await expectCommand(page, {
    scope: "pdf",
    action: "insertBlank",
    arguments: {
      documentId,
      documentRevision: 9,
      afterIndex: 128,
      width: 640,
      height: 480,
      revision: 9,
    },
  });
  const save = page.getByRole("button", { name: "保存", exact: true });
  await save.focus();
  await save.press("Enter");
  await expectCommand(page, {
    scope: "pdf",
    action: "save",
    arguments: { documentId, documentRevision: 9 },
  });
  const horizontalOverflow = await page.evaluate(
    () => document.documentElement.scrollWidth > window.innerWidth,
  );
  expect(horizontalOverflow).toBe(false);
  await page.screenshot({
    path: testInfo.outputPath("pdf-640-keyboard.png"),
    fullPage: true,
  });
  await sendState(page, "pdf", {
    documentId,
    revision: 9,
    pageCount: 129,
    isBusy: true,
    phase: "ocr",
    progressCurrent: 1,
    progressTotal: 129,
    summary: "已请求取消，等待后台实际收尾",
    pages: [{ index: 0, statusCode: "pdf.page.none" }],
    selectedPages: [0],
  });
  const cancel = page.getByRole("button", { name: "取消 PDF 操作" });
  await cancel.focus();
  await cancel.press("Enter");
  await expectCommand(page, {
    scope: "pdf",
    action: "cancel",
    arguments: { documentId, documentRevision: 9 },
  });
});

test("public drag reorders a PDF page with its revision", async ({ page }) => {
  await mountHost(page, {
    ...snapshot,
    route: "pdf",
    features: {
      pdf: {
        documentId,
        pageCount: 2,
        selectedPages: [0],
        selectedPage: 0,
        revision: 5,
        pages: [
          { index: 0, statusCode: "pdf.page.none", detected: true },
          { index: 1, statusCode: "pdf.page.none", detected: true },
        ],
      },
    },
  });
  const source = (await page.locator('[data-page-index="0"]').boundingBox())!;
  const target = (await page.locator('[data-page-index="1"]').boundingBox())!;
  const list = (await page.getByLabel("PDF 页面缩略图").boundingBox())!;
  // 侧栏内部滚动时第二页仅顶部可见：拖到可见区域，不滚动到卡片中心。
  expect(target.y + 8).toBeLessThan(list.y + list.height);
  await page.mouse.move(source.x + source.width / 2, source.y + 60);
  await page.mouse.down();
  await page.mouse.move(target.x + target.width / 2, target.y + 8, {
    steps: 10,
  });
  await page.mouse.up();
  await expectCommand(page, {
    scope: "pdf",
    action: "movePage",
    arguments: {
      documentId,
      documentRevision: 5,
      fromIndex: 0,
      toIndex: 1,
      revision: 5,
    },
  });
});
