import { expect, test } from "@playwright/test";
import { expectCommand, mountHost, snapshot } from "./workbench-host";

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
