import { expect, test } from "@playwright/test";
import {
  deferCommand,
  expectCommand,
  mountHost,
  releaseCommand,
  snapshot,
} from "./workbench-host";

test("a partially successful PDF stays editable, exportable and retryable", async ({
  page,
}) => {
  const url = "/batch-partial-pdf.json";
  await page.route("**" + url, (route) =>
    route.fulfill({
      json: [
        {
          type: "table",
          page_idx: 0,
          table: {
            schema_version: 1,
            row_count: 1,
            column_count: 1,
            cells: [
              { row: 0, column: 0, rowspan: 1, colspan: 1, text: "第一物理页" },
            ],
          },
        },
      ],
    }),
  );
  await mountHost(page, {
    ...snapshot,
    route: "batch",
    capabilities: ["batch.add", "batch.run", "batch.export"],
    features: {
      batch: {
        itemCount: 1,
        completedCount: 0,
        failedCount: 1,
        hasExportableResults: true,
        items: [
          {
            id: "first",
            name: "合成.pdf",
            statusCode: "batch.item.failed",
            selectedPageCount: 3,
            completedPageCount: 1,
            problem: "第 2 页识别失败",
            structuredResult: {
              url,
              mediaType: "application/json",
              byteLength: 200,
            },
            canEditTableCells: true,
          },
        ],
      },
    },
  });
  await expect(page.getByText("已识别 1/3 页")).toBeVisible();
  await expect(page.getByText("第 2 页识别失败")).toBeVisible();
  await page
    .getByRole("button", { name: "查看 合成.pdf 的结构化结果" })
    .click();
  await page.getByRole("cell", { name: "第一物理页" }).dblclick();
  const editor = page.getByRole("textbox", { name: "编辑第 1 行第 1 列" });
  await editor.fill("已校对");
  const locate = page.getByRole("button", { name: /定位下一个失败项/ });
  await expect(locate).toBeDisabled();
  // 点击禁用入口也不能让单元格失焦并保存。
  const box = await locate.boundingBox();
  if (!box) throw new Error("未显示失败项入口");
  await page.mouse.click(box.x + box.width / 2, box.y + box.height / 2);
  await expect(editor).toBeFocused();
  await expect(editor).toHaveValue("已校对");
  await expect(page.getByRole("button", { name: "清空队列" })).toBeDisabled();
  await expect(page.getByRole("button", { name: "开始识别" })).toBeDisabled();
  await expect(page.getByRole("button", { name: "导出全部" })).toBeDisabled();
  await expect(
    page.getByRole("textbox", { name: "合成.pdf 的页码范围" }),
  ).toBeDisabled();
  await editor.press("Control+Enter");
  await expectCommand(page, {
    scope: "batch",
    action: "updateStructureCell",
    arguments: {
      resourceUri: url,
      blockIndex: 0,
      row: 0,
      column: 0,
      expectedOldText: "第一物理页",
      newText: "已校对",
    },
  });
  await page.getByRole("button", { name: "导出全部" }).click();
  await page.getByRole("menuitem", { name: "Markdown" }).click();
  await expectCommand(page, {
    scope: "batch",
    action: "exportAll",
    arguments: { format: "markdown" },
  });
  await page.getByRole("button", { name: "开始识别" }).click();
  await expectCommand(page, { scope: "batch", action: "start", arguments: {} });
});

test("each file keeps an independent page range across recognition pipelines", async ({
  page,
}) => {
  await mountHost(page, {
    ...snapshot,
    route: "batch",
    capabilities: ["batch.add", "batch.run", "recognition.engine"],
    features: {
      batch: {
        isRunning: false,
        itemCount: 3,
        completedCount: 0,
        failedCount: 0,
        items: [
          {
            id: "first",
            name: "第一份.pdf",
            statusCode: "batch.item.pending",
            pageRange: "1-3",
          },
          {
            id: "second",
            name: "第二份.pdf",
            statusCode: "batch.item.pending",
            pageRange: "2",
          },
          {
            id: "office",
            name: "表格.xlsx",
            statusCode: "batch.item.pending",
            supportsPageRange: false,
          },
        ],
      },
    },
  });
  const first = page.getByRole("textbox", { name: "第一份.pdf 的页码范围" });
  await first.fill("2,r1");
  await first.press("Tab");
  await expectCommand(page, {
    scope: "batch",
    action: "setItemPageRange",
    arguments: {
      itemId: "first",
      pageRange: "2,r1",
    },
  });
  await expect(
    page.getByRole("textbox", { name: "第二份.pdf 的页码范围" }),
  ).toHaveValue("2");
  await expect(
    page.getByText("整篇解析；按页识别请先转换为 PDF"),
  ).toBeVisible();
  await expect(
    page.getByRole("textbox", { name: "表格.xlsx 的页码范围" }),
  ).toHaveCount(0);
});

test("batch review keeps the selected file and uses the host receipt before retrying", async ({
  page,
}, testInfo) => {
  await page.setViewportSize({ width: 1024, height: 720 });
  const items = [
    {
      id: "expense",
      name: "差旅报销单.png",
      inputKind: "image",
      statusCode: "batch.item.completed",
      resultSummary:
        "差旅报销单\n\n出差地点　上海\n交通费　　¥ 836.00\n住宿费　　¥ 520.00\n\n合计　　　¥ 1,356.00",
    },
    {
      id: "contract",
      name: "采购合同.pdf",
      inputKind: "pdf",
      statusCode: "batch.item.failed",
      selectedPageCount: 4,
      completedPageCount: 3,
      pageRange: "1-4",
      problem: "第 4 页预览渲染失败",
      resultSummary: "采购合同（前 3 页）",
    },
    {
      id: "receipt",
      name: "火车票.jpg",
      inputKind: "image",
      statusCode: "batch.item.completed",
      resultSummary: "出发站　杭州东",
    },
    {
      id: "bill",
      name: "结算清单.pdf",
      inputKind: "pdf",
      statusCode: "batch.item.cancelled",
    },
  ];
  const batch = {
    itemCount: items.length,
    completedCount: 2,
    failedCount: 1,
    cancelledCount: 1,
    hasExportableResults: true,
    items,
  };
  await mountHost(page, {
    ...snapshot,
    route: "batch",
    capabilities: ["batch.add", "batch.run", "batch.export"],
    features: { batch },
  });
  const preview = page.getByRole("region", { name: "结果预览" });
  await expect(preview).toContainText("1,356.00");
  await expect(page.getByRole("textbox")).toHaveCount(2);
  await page.screenshot({ path: testInfo.outputPath("batch-review.png") });
  await page
    .getByRole("button", { name: "查看 采购合同.pdf 的文本结果" })
    .click();
  await expect(preview).toContainText("采购合同（前 3 页）");
  const input = page.getByRole("textbox", { name: "采购合同.pdf 的页码范围" });
  await deferCommand(page, "setItemPageRange");
  await input.fill("2,r1");
  await page.getByRole("button", { name: "开始识别" }).click();
  await expectCommand(page, {
    scope: "batch",
    action: "setItemPageRange",
    arguments: { itemId: "contract", pageRange: "2,r1" },
  });
  await expect(page.getByRole("button", { name: "开始识别" })).toBeDisabled();
  await releaseCommand(page, false, "batch_page_range_invalid");
  await expect(input).toBeFocused();
  await expect(input).toHaveValue("2,r1");
  await expect(input).toHaveAttribute("aria-invalid", "true");
  await input.press("Escape");
  await expect(input).toHaveValue("1-4");
  await page.getByRole("button", { name: "导出全部" }).click();
  await page.getByRole("menuitem", { name: "纯文本" }).click();
  await expectCommand(page, {
    scope: "batch",
    action: "exportAll",
    arguments: { format: "text" },
  });
});
