import { expect, test, type Page, type TestInfo } from "@playwright/test";
import {
  expectCommand,
  mountHost,
  readCommands,
  rejectNextCommand,
  sendState,
  snapshot,
} from "./workbench-host";

const STRUCTURED_URL = "/structured.json";
const RESULT_URL = "/result.txt";
const INPUT_URL = "/input.png";
const RESULT_IMAGE_URL = "/result-image.png";
const DOC_IMAGE_URL = "/doc-image.png";

/** 记录默认行为是否被取消的页面内探针（见行编辑测试）。 */
type Pr225EventsWindow = Window & {
  __pr225Events?: Array<[string, boolean]>;
};

const structuredPayload = [
  { type: "text", text: "前置文本块" },
  { type: "formula", text: "a^2+b^2=c^2" },
  {
    type: "table",
    table: {
      schema_version: 1,
      row_count: 2,
      column_count: 2,
      coordinate_space: "pixel",
      cells: [
        {
          row: 0,
          column: 0,
          rowspan: 1,
          colspan: 1,
          text: "甲",
          is_header: true,
          bbox: [0, 0, 160, 20],
        },
        {
          row: 0,
          column: 1,
          rowspan: 1,
          colspan: 1,
          text: "乙",
          bbox: [160, 0, 240, 20],
        },
        { row: 1, column: 0, rowspan: 1, colspan: 1, text: "丙" },
        { row: 1, column: 1, rowspan: 1, colspan: 1, text: "丁" },
      ],
    },
  },
  {
    type: "lines",
    schema_version: 1,
    lines: [
      { text: "第一段行一", score: 0.93, bbox: [20, 20, 700, 120] },
      { text: "低置信行", score: 0.58, bbox: [20, 150, 700, 250] },
    ],
    modes: {
      raw: "第一段行一\n低置信行",
      line: "第一段行一\n低置信行",
      merged: "第一段行一低置信行",
      smart: "第一段行一\n\n低置信行",
    },
  },
  {
    // 稀疏 + 合并混合：验证列对齐与选择高亮交集。
    type: "table",
    table: {
      schema_version: 1,
      row_count: 3,
      column_count: 3,
      cells: [
        {
          row: 0,
          column: 0,
          rowspan: 2,
          colspan: 2,
          text: "合并块",
          is_header: true,
        },
        { row: 0, column: 2, rowspan: 1, colspan: 1, text: "右上" },
        { row: 2, column: 2, rowspan: 1, colspan: 1, text: "右下" },
      ],
    },
  },
  {
    // 携带识别文本的图片区块（MinerU 风格）：预览与文字并列呈现。
    type: "image",
    text: "插图说明文字",
    image: {
      resource: { url: DOC_IMAGE_URL, mediaType: "image/png" },
    },
  },
  {
    // 超限稀疏大表（101×101=10201 格）：降级为提示 + 导出替代，不提供
    // 剪贴板复制（宿主同样拒绝超限网格，旧实现会冻结 UI）。
    type: "table",
    table: {
      schema_version: 1,
      row_count: 101,
      column_count: 101,
      cells: [{ row: 0, column: 0, rowspan: 1, colspan: 1, text: "唯一值" }],
    },
  },
  { type: "chart", text: "无预览的图表内容", img_path: "chart.png" },
  { type: "seal", text: "无预览的印章文字" },
];

// 真实 1000×500 PNG（浏览器可解码）：校对视图行框可实际操作。
const PROOF_PNG = Buffer.from(
  "iVBORw0KGgoAAAANSUhEUgAAA+gAAAH0CAYAAACuKActAAAAAXNSR0IArs4c6QAAAARnQU1BAACxjwv8YQUAAAAJcEhZcwAAGdYAABnWARjRyu0AAAwRSURBVHhe7dcxAQAgDMCw+TcN/wRAj+Ssg84BAAAAvpsdAAAAgPcMOgAAAAQYdAAAAAgw6AAAABBg0AEAACDAoAMAAECAQQcAAIAAgw4AAAABBh0AAAACDDoAAAAEGHQAAAAIMOgAAAAQYNABAAAgwKADAABAgEEHAACAAIMOAAAAAQYdAAAAAgw6AAAABBh0AAAACDDoAAAAEGDQAQAAIMCgAwAAQIBBBwAAgACDDgAAAAEGHQAAAAIMOgAAAAQYdAAAAAgw6AAAABBg0AEAACDAoAMAAECAQQcAAIAAgw4AAAABBh0AAAACDDoAAAAEGHQAAAAIMOgAAAAQYNABAAAgwKADAABAgEEHAACAAIMOAAAAAQYdAAAAAgw6AAAABBh0AAAACDDoAAAAEGDQAQAAIMCgAwAAQIBBBwAAgACDDgAAAAEGHQAAAAIMOgAAAAQYdAAAAAgw6AAAABBg0AEAACDAoAMAAECAQQcAAIAAgw4AAAABBh0AAAACDDoAAAAEGHQAAAAIMOgAAAAQYNABAAAgwKADAABAgEEHAACAAIMOAAAAAQYdAAAAAgw6AAAABBh0AAAACDDoAAAAEGDQAQAAIMCgAwAAQIBBBwAAgACDDgAAAAEGHQAAAAIMOgAAAAQYdAAAAAgw6AAAABBg0AEAACDAoAMAAECAQQcAAIAAgw4AAAABBh0AAAACDDoAAAAEGHQAAAAIMOgAAAAQYNABAAAgwKADAABAgEEHAACAAIMOAAAAAQYdAAAAAgw6AAAABBh0AAAACDDoAAAAEGDQAQAAIMCgAwAAQIBBBwAAgACDDgAAAAEGHQAAAAIMOgAAAAQYdAAAAAgw6AAAABBg0AEAACDAoAMAAECAQQcAAIAAgw4AAAABBh0AAAACDDoAAAAEGHQAAAAIMOgAAAAQYNABAAAgwKADAABAgEEHAACAAIMOAAAAAQYdAAAAAgw6AAAABBh0AAAACDDoAAAAEGDQAQAAIMCgAwAAQIBBBwAAgACDDgAAAAEGHQAAAAIMOgAAAAQYdAAAAAgw6AAAABBg0AEAACDAoAMAAECAQQcAAIAAgw4AAAABBh0AAAACDDoAAAAEGHQAAAAIMOgAAAAQYNABAAAgwKADAABAgEEHAACAAIMOAAAAAQYdAAAAAgw6AAAABBh0AAAACDDoAAAAEGDQAQAAIMCgAwAAQIBBBwAAgACDDgAAAAEGHQAAAAIMOgAAAAQYdAAAAAgw6AAAABBg0AEAACDAoAMAAECAQQcAAIAAgw4AAAABBh0AAAACDDoAAAAEGHQAAAAIMOgAAAAQYNABAAAgwKADAABAgEEHAACAAIMOAAAAAQYdAAAAAgw6AAAABBh0AAAACDDoAAAAEGDQAQAAIMCgAwAAQIBBBwAAgACDDgAAAAEGHQAAAAIMOgAAAAQYdAAAAAgw6AAAABBg0AEAACDAoAMAAECAQQcAAIAAgw4AAAABBh0AAAACDDoAAAAEGHQAAAAIMOgAAAAQYNABAAAgwKADAABAgEEHAACAAIMOAAAAAQYdAAAAAgw6AAAABBh0AAAACDDoAAAAEGDQAQAAIMCgAwAAQIBBBwAAgACDDgAAAAEGHQAAAAIMOgAAAAQYdAAAAAgw6AAAABBg0AEAACDAoAMAAECAQQcAAIAAgw4AAAABBh0AAAACDDoAAAAEGHQAAAAIMOgAAAAQYNABAAAgwKADAABAgEEHAACAAIMOAAAAAQYdAAAAAgw6AAAABBh0AAAACDDoAAAAEGDQAQAAIMCgAwAAQIBBBwAAgACDDgAAAAEGHQAAAAIMOgAAAAQYdAAAAAgw6AAAABBg0AEAACDAoAMAAECAQQcAAIAAgw4AAAABBh0AAAACDDoAAAAEGHQAAAAIMOgAAAAQYNABAAAgwKADAABAgEEHAACAAIMOAAAAAQYdAAAAAgw6AAAABBh0AAAACDDoAAAAEGDQAQAAIMCgAwAAQIBBBwAAgACDDgAAAAEGHQAAAAIMOgAAAAQYdAAAAAgw6AAAABBg0AEAACDAoAMAAECAQQcAAIAAgw4AAAABBh0AAAACDDoAAAAEGHQAAAAIMOgAAAAQYNABAAAgwKADAABAgEEHAACAAIMOAAAAAQYdAAAAAgw6AAAABBh0AAAACDDoAAAAEGDQAQAAIMCgAwAAQIBBBwAAgACDDgAAAAEGHQAAAAIMOgAAAAQYdAAAAAgw6AAAABBg0AEAACDAoAMAAECAQQcAAIAAgw4AAAABBh0AAAACDDoAAAAEGHQAAAAIMOgAAAAQYNABAAAgwKADAABAgEEHAACAAIMOAAAAAQYdAAAAAgw6AAAABBh0AAAACDDoAAAAEGDQAQAAIMCgAwAAQIBBBwAAgACDDgAAAAEGHQAAAAIMOgAAAAQYdAAAAAgw6AAAABBg0AEAACDAoAMAAECAQQcAAIAAgw4AAAABBh0AAAACDDoAAAAEGHQAAAAIMOgAAAAQYNABAAAgwKADAABAgEEHAACAAIMOAAAAAQYdAAAAAgw6AAAABBh0AAAACDDoAAAAEGDQAQAAIMCgAwAAQIBBBwAAgACDDgAAAAEGHQAAAAIMOgAAAAQYdAAAAAgw6AAAABBg0AEAACDAoAMAAECAQQcAAIAAgw4AAAABBh0AAAACDDoAAAAEGHQAAAAIMOgAAAAQYNABAAAgwKADAABAgEEHAACAAIMOAAAAAQYdAAAAAgw6AAAABBh0AAAACDDoAAAAEGDQAQAAIMCgAwAAQIBBBwAAgACDDgAAAAEGHQAAAAIMOgAAAAQYdAAAAAgw6AAAABBg0AEAACDAoAMAAECAQQcAAIAAgw4AAAABBh0AAAACDDoAAAAEGHQAAAAIMOgAAAAQYNABAAAgwKADAABAgEEHAACAAIMOAAAAAQYdAAAAAgw6AAAABBh0AAAACDDoAAAAEGDQAQAAIMCgAwAAQIBBBwAAgACDDgAAAAEGHQAAAAIMOgAAAAQYdAAAAAgw6AAAABBg0AEAACDAoAMAAECAQQcAAIAAgw4AAAABBh0AAAACDDoAAAAEGHQAAAAIMOgAAAAQYNABAAAgwKADAABAgEEHAACAAIMOAAAAAQYdAAAAAgw6AAAABBh0AAAACDDoAAAAEGDQAQAAIMCgAwAAQIBBBwAAgACDDgAAAAEGHQAAAAIMOgAAAAQYdAAAAAgw6AAAABBg0AEAACDAoAMAAECAQQcAAIAAgw4AAAABBh0AAAACDDoAAAAEGHQAAAAIMOgAAAAQYNABAAAgwKADAABAgEEHAACAAIMOAAAAAQYdAAAAAgw6AAAABBh0AAAACDDoAAAAEGDQAQAAIMCgAwAAQIBBBwAAgACDDgAAAAEGHQAAAAIMOgAAAAQYdAAAAAgw6AAAABBg0AEAACDAoAMAAECAQQcAAIAAgw4AAAABBh0AAAACDDoAAAAEGHQAAAAIMOgAAAAQYNABAAAgwKADAABAgEEHAACAAIMOAAAAAQYdAAAAAgw6AAAABBh0AAAACDDoAAAAEGDQAQAAIMCgAwAAQIBBBwAAgACDDgAAAAEGHQAAAAIMOgAAAAQYdAAAAAgw6AAAABBg0AEAACDAoAMAAECAQQcAAIAAgw4AAAABBh0AAAACDDoAAAAEGHQAAAAIMOgAAAAQYNABAAAgwKADAABAgEEHAACAAIMOAAAAAQYdAAAAAgw6AAAABBh0AAAACDDoAAAAEGDQAQAAIMCgAwAAQIBBBwAAgACDDgAAAAEGHQAAAAIMOgAAAAQYdAAAAAgw6AAAABBg0AEAACDAoAMAAECAQQcAAIAAgw4AAAABBh0AAAACDDoAAAAEGHQAAAAIMOgAAAAQYNABAAAgwKADAABAgEEHAACAAIMOAAAAAQYdAAAAAgw6AAAABBh0AAAACDDoAAAAEGDQAQAAIMCgAwAAQIBBBwAAgACDDgAAAAEGHQAAAAIMOgAAAAQYdAAAAAgw6AAAABBg0AEAACDAoAMAAECAQQcAAIAAgw4AAAABBh0AAAACDDoAAAAEGHQAAAAIMOgAAAAQYNABAAAgwKADAABAgEEHAACAAIMOAAAAAQYdAAAAAgw6AAAABBh0AAAACLiYIcOKw6EvYQAAAABJRU5ErkJggg==",
  "base64",
);

async function mountRecognitionResults(page: Page): Promise<void> {
  await page.route(STRUCTURED_URL, (route) =>
    route.fulfill({
      contentType: "application/json",
      body: JSON.stringify(structuredPayload),
    }),
  );
  await page.route(RESULT_URL, (route) =>
    route.fulfill({ contentType: "text/plain", body: "第一段行一\n低置信行" }),
  );
  await page.route(INPUT_URL, (route) =>
    route.fulfill({ contentType: "image/png", body: PROOF_PNG }),
  );
  await page.route(RESULT_IMAGE_URL, (route) =>
    route.fulfill({ contentType: "image/png", body: PROOF_PNG }),
  );
  await page.route(DOC_IMAGE_URL, (route) =>
    route.fulfill({ contentType: "image/png", body: PROOF_PNG }),
  );
  await mountHost(page, {
    ...snapshot,
    features: {
      recognition: {
        isBusy: false,
        statusCode: "recognition.completed",
        canEditTableCells: true,
        canEditTableRanges: true,
        canExportNumericTables: true,
        input: {
          url: INPUT_URL,
          mediaType: "image/png",
          byteLength: PROOF_PNG.byteLength,
        },
        result: {
          url: RESULT_URL,
          mediaType: "text/plain",
          byteLength: 8,
        },
        structuredResult: {
          url: STRUCTURED_URL,
          mediaType: "application/json",
          byteLength: 8,
        },
        resultImage: {
          url: RESULT_IMAGE_URL,
          mediaType: "image/png",
          byteLength: PROOF_PNG.byteLength,
        },
      },
    },
  });
}

test("reading order renders real content and block actions use original indexes", async ({
  page,
}, testInfo) => {
  await mountRecognitionResults(page);

  // 阅读顺序：文本段 → 公式（KaTeX）→ 表格 → 行列表，无英文 type 列表。
  // th 角色在 Playwright ARIA 引擎下不稳定，用文本定位器断言。
  await expect(page.getByText("前置文本块")).toBeVisible();
  await expect(page.locator(".formula-preview math")).toBeVisible();
  await expect(page.locator("th").filter({ hasText: "甲" })).toBeVisible();
  await expect(page.getByText(/共 2 行，低置信（<80%）1 个/)).toBeVisible();

  // 混排原始 blockIndex：table=2、formula=1（多表格时按区域作用域定位）。
  await page
    .getByRole("region", { name: "表格 1" })
    .getByRole("button", { name: "复制表格 HTML / TSV" })
    .click();
  await expectCommand(page, {
    scope: "recognition",
    action: "copyStructured",
    arguments: { resourceUri: STRUCTURED_URL, blockIndex: 2, format: "table" },
  });
  await page.getByRole("button", { name: "复制 LaTeX" }).click();
  await expectCommand(page, {
    scope: "recognition",
    action: "copyStructured",
    arguments: { resourceUri: STRUCTURED_URL, blockIndex: 1, format: "latex" },
  });

  // 模式复制/导出按宿主权威 modes 提交。
  await page.getByRole("combobox", { name: "排版模式" }).selectOption("smart");
  await expect(
    page
      .getByRole("region", { name: "识别行文本" })
      .locator(".result-document"),
  ).toContainText("第一段行一\n\n低置信行");
  await page.getByRole("button", { name: "复制文本" }).click();
  await expectCommand(page, {
    scope: "recognition",
    action: "copyLines",
    arguments: { resourceUri: STRUCTURED_URL, mode: "smart" },
  });
  const resultPanel = page.getByRole("region", {
    name: "识别结果",
    exact: true,
  });
  const panelBox = await resultPanel.boundingBox();
  // 多格式导出收纳进“导出”菜单：触发器常驻结果面板内，条目展开后可达。
  const exportTrigger = page.getByRole("button", { name: "导出", exact: true });
  await expect(exportTrigger).toBeVisible();
  const triggerBox = await exportTrigger.boundingBox();
  expect(triggerBox!.x).toBeGreaterThanOrEqual(panelBox!.x);
  expect(triggerBox!.x + triggerBox!.width).toBeLessThanOrEqual(
    panelBox!.x + panelBox!.width,
  );
  expect(triggerBox!.height).toBeLessThanOrEqual(36);
  await exportTrigger.click();
  for (const format of ["Markdown", "Word", "Excel"]) {
    await expect(
      page.getByRole("menuitem", { name: format, exact: true }),
    ).toBeVisible();
  }
  await page.getByRole("menuitem", { name: "Excel（原文＋数值）" }).click();
  await expectCommand(page, {
    scope: "recognition",
    action: "export",
    arguments: { format: "xlsx_numeric", resourceUri: STRUCTURED_URL },
  });
  await exportTrigger.click();
  await page.getByRole("menuitem", { name: "Word", exact: true }).click();
  await expectCommand(page, {
    scope: "recognition",
    action: "export",
    arguments: { format: "docx", textMode: "smart" },
  });
  await page.screenshot({
    path: testInfo.outputPath("reading-order.png"),
  });
});

test("窄栏首次双击仍编辑原格，不移动表格或触发复制", async ({ page }) => {
  await page.setViewportSize({ width: 680, height: 860 });
  await mountRecognitionResults(page);
  const table = page.getByRole("region", { name: "表格 1" });
  const amount = table.getByRole("cell", { name: "乙" });
  await amount.scrollIntoViewIfNeeded();
  const box = await amount.boundingBox();
  expect(box).not.toBeNull();
  // 同一坐标连续按下。若首次选中挤开表格，后一次可能落在复制按钮。
  await page.mouse.dblclick(box!.x + box!.width / 2, box!.y + box!.height / 2);
  const editor = table.getByRole("textbox", { name: "编辑第 1 行第 2 列" });
  await expect(editor).toBeFocused();
  await expect(editor).toHaveValue("乙");
  expect(
    (await readCommands(page)).filter((command) =>
      command.action.startsWith("copy"),
    ),
  ).toEqual([]);
  await editor.fill("1250.00");
  await editor.press("Control+Enter");
  await expectCommand(page, {
    scope: "recognition",
    action: "updateTableCell",
    arguments: {
      resourceUri: STRUCTURED_URL,
      blockIndex: 2,
      row: 0,
      column: 1,
      expectedOldText: "乙",
      newText: "1250.00",
    },
  });
});

test("table cell selection via drag, shift-click and keyboard", async ({
  page,
}, testInfo) => {
  await exerciseCellSelection(page, testInfo);
});

test("窄栏首次拖选与键盘复制不偏移或串表", async ({ page }, testInfo) => {
  await page.setViewportSize({ width: 680, height: 860 });
  await exerciseCellSelection(page, testInfo);
});

async function exerciseCellSelection(page: Page, testInfo: TestInfo) {
  await mountRecognitionResults(page);

  const table = page.getByRole("region", { name: "表格 1" });
  const selected = table.getByRole("button", { name: "复制所选单元格" });
  const other = page
    .getByRole("region", { name: "表格 2" })
    .getByRole("button", { name: "复制所选单元格" });
  await expect(selected).toBeDisabled();
  await expect(other).toBeDisabled();
  // 拖选：甲（th）→ 乙；th 角色在 Playwright ARIA 引擎下不稳定，用文本定位。
  const first = page.locator("th").filter({ hasText: "甲" });
  const second = page.getByRole("cell", { name: "乙" });
  await first.scrollIntoViewIfNeeded();
  const firstBox = await first.boundingBox();
  const secondBox = await second.boundingBox();
  expect(firstBox).not.toBeNull();
  expect(secondBox).not.toBeNull();
  // 列宽由识别到的几何确定，首列应为次列的两倍。
  expect(firstBox!.width / secondBox!.width).toBeCloseTo(2, 1);
  await page.mouse.move(
    firstBox!.x + firstBox!.width / 2,
    firstBox!.y + firstBox!.height / 2,
  );
  await page.mouse.down();
  const pressed = await first.boundingBox();
  expect(pressed).not.toBeNull();
  expect(Math.abs(pressed!.x - firstBox!.x)).toBeLessThanOrEqual(1);
  expect(Math.abs(pressed!.y - firstBox!.y)).toBeLessThanOrEqual(1);
  await page.mouse.move(
    secondBox!.x + secondBox!.width / 2,
    secondBox!.y + secondBox!.height / 2,
    { steps: 4 },
  );
  await page.mouse.up();
  await expect(first).toHaveClass(/cell-selected/);
  await expect(second).toHaveClass(/cell-selected/);
  await expect(selected).toBeEnabled();
  await expect(other).toBeDisabled();
  await selected.click();
  await expectCommand(page, {
    scope: "recognition",
    action: "copyStructuredCells",
    arguments: {
      resourceUri: STRUCTURED_URL,
      blockIndex: 2,
      rowStart: 0,
      rowEnd: 0,
      columnStart: 0,
      columnEnd: 1,
    },
  });

  // 键盘：聚焦甲后 Shift+ArrowDown 扩展到整列。
  await first.click();
  await expect(first).toBeFocused();
  await page.keyboard.press("Shift+ArrowDown");
  await expect(page.getByRole("cell", { name: "丙" })).toHaveClass(
    /cell-selected/,
  );
  await page.keyboard.press("Shift+Tab");
  await expect(selected).toBeFocused();
  await page.keyboard.press("Enter");
  await expectCommand(page, {
    scope: "recognition",
    action: "copyStructuredCells",
    arguments: {
      resourceUri: STRUCTURED_URL,
      blockIndex: 2,
      rowStart: 0,
      rowEnd: 1,
      columnStart: 0,
      columnEnd: 0,
    },
  });

  // 失败不静默：宿主拒绝时展示错误。
  await rejectNextCommand(page);
  await selected.click();
  await expect(page.getByText(/复制所选单元格失败/)).toBeVisible();

  // 稀疏 + 合并：第 2 行只有 col2 单元格，col0 为空占位；合并块跨入
  // 选择矩形时高亮（与宿主交集语义一致）。
  await expect(
    page.locator('[data-row="2"][data-column="0"].cell-empty'),
  ).toHaveCount(1);
  await expect(page.locator('[data-row="2"][data-column="2"]')).toHaveText(
    "右下",
  );
  const merged = page.locator("th").filter({ hasText: "合并块" });
  await expect(merged).toHaveAttribute("rowspan", "2");
  await merged.click();
  await expect(merged).toBeFocused();
  await page.keyboard.press("Control+c");
  await expectCommand(page, {
    scope: "recognition",
    action: "copyStructuredCells",
    arguments: {
      resourceUri: STRUCTURED_URL,
      blockIndex: 4,
      rowStart: 0,
      rowEnd: 1,
      columnStart: 0,
      columnEnd: 1,
    },
  });
  await page.keyboard.press("ArrowRight");
  await expect(
    page.getByRole("cell", { name: "右上", exact: true }),
  ).toBeFocused();
  await page.keyboard.press("ArrowDown");
  await expect(
    page.getByRole("cell", { name: "右下", exact: true }),
  ).toBeFocused();
  await merged.click();
  await page
    .locator('[data-row="0"][data-column="2"]')
    .click({ modifiers: ["Shift"] });
  await expect(merged).toHaveClass(/cell-selected/);
  await page.keyboard.press("Control+c");
  await expectCommand(page, {
    scope: "recognition",
    action: "copyStructuredCells",
    arguments: {
      resourceUri: STRUCTURED_URL,
      blockIndex: 4,
      rowStart: 0,
      rowEnd: 1,
      columnStart: 0,
      columnEnd: 2,
    },
  });
  await expect(other).toBeEnabled();
  await selected.click();
  await expect
    .poll(async () => (await readCommands(page)).at(-1))
    .toMatchObject({
      action: "copyStructuredCells",
      arguments: {
        blockIndex: 2,
        rowStart: 0,
        rowEnd: 1,
        columnStart: 0,
        columnEnd: 0,
      },
    });
  await other.click();
  await expect
    .poll(async () => (await readCommands(page)).at(-1))
    .toMatchObject({
      action: "copyStructuredCells",
      arguments: {
        blockIndex: 4,
        rowStart: 0,
        rowEnd: 1,
        columnStart: 0,
        columnEnd: 2,
      },
    });
  await page.screenshot({
    path: testInfo.outputPath("cell-selection.png"),
  });
}

test("从其他表拖入不会扩大已有选区", async ({ page }) => {
  await page.setViewportSize({ width: 680, height: 1320 });
  await mountRecognitionResults(page);
  const other = page.getByRole("region", { name: "表格 2" });
  const merged = other.locator("th").filter({ hasText: "合并块" });
  await merged.click();
  const start = page.locator("th").filter({ hasText: "甲" });
  const end = other.getByRole("cell", { name: "右下" });
  await start.dragTo(end);
  await expect(merged).toHaveClass(/cell-selected/);
  await expect(end).not.toHaveClass(/cell-selected/);
  await other.getByRole("button", { name: "复制所选单元格" }).click();
  await expectCommand(page, {
    scope: "recognition",
    action: "copyStructuredCells",
    arguments: {
      resourceUri: STRUCTURED_URL,
      blockIndex: 4,
      rowStart: 0,
      rowEnd: 1,
      columnStart: 0,
      columnEnd: 1,
    },
  });
});

test("edits a merged anchor with multiline text and preserves a rejected draft", async ({
  page,
}) => {
  await mountRecognitionResults(page);
  const merged = page.locator("th").filter({ hasText: "合并块" });
  await merged.dblclick();
  const editor = page.getByRole("textbox", { name: "编辑第 1 行第 1 列" });
  await expect(editor).toBeFocused();
  await expect(merged).toHaveAttribute("rowspan", "2");
  await editor.fill("修正");
  await editor.press("End");
  await editor.press("Enter");
  await page.keyboard.insertText("次行");
  await rejectNextCommand(page);
  await editor.press("Control+Enter");
  await expect(page.getByText(/保存失败.*草稿已保留/)).toBeVisible();
  await expect(editor).toHaveValue("修正\n次行");
  await editor.blur();
  await expectCommand(page, {
    scope: "recognition",
    action: "updateTableCell",
    arguments: {
      resourceUri: STRUCTURED_URL,
      blockIndex: 4,
      row: 0,
      column: 0,
      expectedOldText: "合并块",
      newText: "修正\n次行",
    },
  });
  await expect(editor).toHaveCount(0);
  await expect(merged).toBeFocused();
  await merged.press("F2");
  await editor.fill("取消的修改");
  await editor.press("Escape");
  await expect(merged).toHaveText("合并块");
});

test("pastes multiline text into a single cell as an editable draft with native undo", async ({
  page,
}) => {
  await mountRecognitionResults(page);
  const right = page.getByRole("cell", { name: "右上", exact: true });
  const merged = page.locator("th").filter({ hasText: "合并块" });
  const editor = page.getByRole("textbox", { name: "编辑第 1 行第 1 列" });
  // 通过编辑框标准复制准备测试数据；不读取任何原有剪贴板内容。
  await right.dblclick();
  const source = page.getByRole("textbox", { name: "编辑第 1 行第 3 列" });
  await source.fill("单元格\n第二行");
  await source.press("Control+a");
  await source.press("Control+c");
  await source.press("Escape");

  await merged.click();
  await merged.press("Control+v");
  await expect(editor).toHaveValue("单元格\n第二行");
  await editor.press("Control+z");
  await expect(editor).toHaveValue("合并块");
  await editor.press("Control+v");
  await expect(editor).toHaveValue("单元格\n第二行");
  await editor.press("Escape");
  await expect(merged).toHaveText("合并块");

  await right.click({ modifiers: ["Shift"] });
  await right.press("Control+v");
  await expect(page.getByRole("textbox", { name: /编辑第.*列/ })).toHaveCount(
    0,
  );
  await merged.click();
  await merged.press("Control+v");
  await editor.press("Control+Enter");
  await expectCommand(page, {
    scope: "recognition",
    action: "updateTableCell",
    arguments: {
      resourceUri: STRUCTURED_URL,
      blockIndex: 4,
      row: 0,
      column: 0,
      expectedOldText: "合并块",
      newText: "单元格\n第二行",
    },
  });
});

test("pastes an Office fragment into the matching table and emits one atomic bridge command", async ({
  page,
}) => {
  await mountRecognitionResults(page);
  const table = page.getByRole("region", { name: "表格 1", exact: true });
  const first = table.locator("th").first();
  const paste = async (text: string) => {
    await first.evaluate((td, text) => {
      const data = new DataTransfer();
      data.setData(
        "text/html",
        "<tr><td>修正<br>次行</td><td>乙</td></tr><tr><td>丙</td><td>末值</td></tr>",
      );
      data.setData("text/plain", text);
      td.dispatchEvent(
        new ClipboardEvent("paste", {
          clipboardData: data,
          bubbles: true,
          cancelable: true,
        }),
      );
    }, text);
  };
  await first.click();
  await paste('"修正\n次行"\t乙\r\n丙\t末值\r\n');
  await expectCommand(page, {
    scope: "recognition",
    action: "updateTableCells",
    arguments: {
      resourceUri: STRUCTURED_URL,
      blockIndex: 2,
      edits: [
        { row: 0, column: 0, expectedOldText: "甲", newText: "修正\n次行" },
        { row: 1, column: 1, expectedOldText: "丁", newText: "末值" },
      ],
    },
  });
  await first.click();
  await paste("不相容\t范围");
  await expect(table.getByRole("alert")).toHaveText(/范围不一致/);
});

test("oversized sparse tables degrade to export guidance without clipboard copy", async ({
  page,
}, testInfo) => {
  await mountRecognitionResults(page);

  // 降级契约与宿主面积上限一致：不物化网格、不提供整表/范围剪贴板
  // 复制，明确引导导出替代。
  const region = page.getByRole("region", { name: "表格 3" });
  await expect(region).toBeVisible();
  await expect(region.locator(".structured-table-scroll table")).toHaveCount(0);
  await expect(
    region.getByRole("button", { name: "复制表格 HTML / TSV" }),
  ).toHaveCount(0);
  await expect(
    region.getByRole("button", { name: "复制所选单元格" }),
  ).toHaveCount(0);
  await expect(region.getByText(/表格较大（超过 10000 格）/)).toBeVisible();
  await region.screenshot({
    path: testInfo.outputPath("large-table-export.png"),
  });
});

test("单击下一行提交当前草稿并继续编辑", async ({ page }) => {
  await mountRecognitionResults(page);
  await page.getByRole("combobox", { name: "排版模式" }).selectOption("line");
  const rows = page.locator(".result-lines-list .result-line");
  await rows.first().click();
  await page.getByRole("textbox", { name: "编辑第 1 行" }).fill("第一行校对");
  await rows.nth(1).click();
  await expect(page.getByRole("textbox", { name: "编辑第 1 行" })).toHaveCount(
    0,
  );
  await page.route("/corrected.json", (route) =>
    route.fulfill({ json: structuredPayload }),
  );
  await sendState(page, "recognition", {
    isBusy: false,
    statusCode: "recognition.completed",
    resultEditOrigin: STRUCTURED_URL,
    result: { url: RESULT_URL, mediaType: "text/plain", byteLength: 8 },
    structuredResult: {
      url: "/corrected.json",
      mediaType: "application/json",
      byteLength: 8,
    },
  });
  await expect(
    page.getByRole("textbox", { name: "编辑第 2 行" }),
  ).toBeFocused();
});

test("image block keeps text within panel bounds; line editor keeps native Enter", async ({
  page,
}, testInfo) => {
  await mountRecognitionResults(page);

  // 高分辨率图片区块（1000×500）：预览不得按固有尺寸撞破结果面板。
  const image = page.getByRole("img", { name: "文档图像区块" });
  await expect(image).toBeVisible();
  await expect(page.getByText("插图说明文字")).toBeVisible();
  await expect(page.getByText("无预览的图表内容")).toBeVisible();
  await expect(page.getByText("无预览的印章文字")).toHaveCount(0);
  const resultPanel = page.getByRole("region", {
    name: "识别结果",
    exact: true,
  });
  const panelBox = await resultPanel.boundingBox();
  const imageBox = await image.boundingBox();
  expect(panelBox).not.toBeNull();
  expect(imageBox).not.toBeNull();
  expect(imageBox!.width).toBeLessThanOrEqual(panelBox!.width);
  expect(imageBox!.x).toBeGreaterThanOrEqual(panelBox!.x);
  expect(imageBox!.x + imageBox!.width).toBeLessThanOrEqual(
    panelBox!.x + panelBox!.width,
  );
  expect(imageBox!.height).toBeLessThanOrEqual(384); // max-height: 24rem。
  await page.screenshot({ path: testInfo.outputPath("image-bounds.png") });

  // 每行模式：真实键盘下编辑框内 Enter 换行、双击默认行为不被行
  // 触发器取消（修复前 Enter 被 li 冒泡层 preventDefault 吞掉）。
  await page.getByRole("combobox", { name: "排版模式" }).selectOption("line");
  const line = page
    .locator(".result-lines-list .result-line")
    .filter({ hasText: "第一段行一" });
  await line.click();
  const editor = page.getByRole("textbox", { name: "编辑第 1 行" });
  await expect(editor).toBeFocused();
  await expect(
    page.getByRole("button", { name: "保存", exact: true }),
  ).toHaveCount(0);
  await editor.press("End");
  await editor.press("a");
  const toolbar = page.getByRole("toolbar", { name: "识别结果操作" });
  await toolbar.getByRole("button", { name: "撤销" }).click();
  await expect(editor).toHaveValue("第一段行一");
  await toolbar.getByRole("button", { name: "重做" }).click();
  await expect(editor).toHaveValue("第一段行一a");
  await editor.selectText();
  await page.evaluate(() => {
    const scope = window as Pr225EventsWindow;
    scope.__pr225Events = [];
    for (const type of ["keydown", "dblclick"] as const)
      window.addEventListener(type, (event) =>
        scope.__pr225Events!.push([type, event.defaultPrevented]),
      );
  });
  await page.keyboard.press("Enter");
  await editor.dblclick();
  const events = await page.evaluate(
    () => (window as Pr225EventsWindow).__pr225Events,
  );
  expect(events).toEqual([
    ["keydown", false],
    ["dblclick", false],
  ]);
  // 显式全选：Enter 默认行为把选区替换为换行符。
  await expect(editor).toHaveValue("\n");
});

// 160 行合成长列表：低置信行为宿主下标 9、140、157（首尾相隔多屏），前两行
// 文字重复，缺分数与恰好 80% 的行不计；所有行带 bbox 以验证原图框同步。
const LONG_LINES = Array.from({ length: 160 }, (_, index) => ({
  text: index < 2 ? "重复的首行" : `第 ${index + 1} 行文本`,
  score: [9, 140, 157].includes(index) ? 0.5 : index === 3 ? 0.8 : 0.92,
  bbox: [10, Math.round(index * 6.25), 990, Math.round(index * 6.25) + 5],
}));
const LONG_RAW = LONG_LINES.map((line) => line.text).join("\n");
const longLinesPayload = (lines: typeof LONG_LINES) => [
  {
    type: "lines",
    schema_version: 1,
    lines,
    modes: {
      raw: lines.map((line) => line.text).join("\n"),
      line: lines.map((line) => line.text).join("\n"),
      merged: lines.map((line) => line.text).join(""),
      smart: lines.map((line) => line.text).join("\n"),
    },
  },
];

async function mountLongLines(page: Page): Promise<() => void> {
  await page.route(STRUCTURED_URL, (route) =>
    route.fulfill({ json: longLinesPayload(LONG_LINES) }),
  );
  await page.route(RESULT_URL, (route) =>
    route.fulfill({ contentType: "text/plain", body: LONG_RAW }),
  );
  await page.route(INPUT_URL, (route) =>
    route.fulfill({ contentType: "image/png", body: PROOF_PNG }),
  );
  await page.route(RESULT_IMAGE_URL, (route) =>
    route.fulfill({ contentType: "image/png", body: PROOF_PNG }),
  );
  await mountHost(page, {
    ...snapshot,
    features: {
      recognition: {
        isBusy: false,
        statusCode: "recognition.completed",
        input: {
          url: INPUT_URL,
          mediaType: "image/png",
          byteLength: PROOF_PNG.byteLength,
        },
        result: { url: RESULT_URL, mediaType: "text/plain", byteLength: 8 },
        structuredResult: {
          url: STRUCTURED_URL,
          mediaType: "application/json",
          byteLength: 8,
        },
        resultImage: {
          url: RESULT_IMAGE_URL,
          mediaType: "image/png",
          byteLength: PROOF_PNG.byteLength,
        },
      },
    },
  });
}

/** 目标元素完整落在滚动容器（结果面板可见区）内。 */
async function expectInsideScroller(
  target: ReturnType<Page["locator"]>,
  scroller: ReturnType<Page["locator"]>,
): Promise<void> {
  const [box, viewport] = await Promise.all([
    target.boundingBox(),
    scroller.boundingBox(),
  ]);
  expect(box).not.toBeNull();
  expect(viewport).not.toBeNull();
  expect(box!.y).toBeGreaterThanOrEqual(viewport!.y - 1);
  expect(box!.y + box!.height).toBeLessThanOrEqual(
    viewport!.y + viewport!.height + 1,
  );
}

test("低置信行核对：长列表循环定位、滚入视野并可就地校正", async ({
  page,
}, testInfo) => {
  await page.setViewportSize({ width: 1100, height: 700 });
  await mountLongLines(page);
  const nav = page.getByRole("group", { name: "低置信行核对" });
  const next = nav.getByRole("button", { name: "下一个低置信行" });
  const previous = nav.getByRole("button", { name: "上一个低置信行" });
  const panel = page.getByRole("region", { name: "识别结果", exact: true });
  const scroller = panel.locator(".inline-result");
  const overlayLine = (index: number) =>
    page.locator(".overlay-line").nth(index);
  await expect(page.getByText(/共 160 行，低置信（<80%）3 个/)).toBeVisible();
  // 默认原文：入口常驻面板标题，直接可发现低置信数量。
  await expect(nav).toContainText("低置信 3");
  // 同序原文：160 行均可精确映射为可定位片段（含前两行重复文字）。
  await expect(panel.locator(".result-raw-line")).toHaveCount(160);
  // 先把结果滚到底：入口仍可用，无需滚回顶部。
  await scroller.hover();
  await page.mouse.wheel(0, 100000);
  await expect(next).toBeInViewport();
  await next.click();
  const first = panel.locator('[data-line-index="9"]');
  await expect(first).toBeFocused();
  await expectInsideScroller(first, scroller);
  await expect(nav).toContainText("低置信 1/3 · 第 10 行");
  await expect(first).toHaveClass(/line-hovered/);
  await expect(overlayLine(9)).toHaveClass(/hovered/);
  await page.screenshot({ path: testInfo.outputPath("review-first.png") });
  // 临时悬停其他行后移开：定位保留并重新标示。
  await panel.locator('[data-line-index="60"]').hover();
  await expect(first).not.toHaveClass(/line-hovered/);
  await page.mouse.move(4, 4);
  await expect(first).toHaveClass(/line-hovered/);
  // 焦点已在目标行：Enter 就地校正，Escape 取消不改文字。
  await first.focus();
  await page.keyboard.press("Enter");
  let editor = page.getByRole("textbox", { name: "编辑第 10 行" });
  await expect(editor).toBeFocused();
  await expect(next).toBeDisabled();
  await expect(previous).toBeDisabled();
  await editor.fill("不会保存的草稿");
  // 直接按坐标点击禁用按钮，避免定位器的可操作性检查替用户挡住误触。
  for (const control of [next, previous, nav.getByRole("status")]) {
    const box = (await control.boundingBox())!;
    await page.mouse.click(box.x + box.width / 2, box.y + box.height / 2);
    await expect(editor).toBeFocused();
    await expect(editor).toHaveValue("不会保存的草稿");
  }
  await page.keyboard.press("Escape");
  await expect(editor).toHaveCount(0);
  await expect(first).toHaveText("第 10 行文本");
  // 下一个 → 第 141 行：相隔多屏，滚入视野并同步原图框。
  await next.click();
  const second = panel.locator('[data-line-index="140"]');
  await expect(second).toBeFocused();
  await expectInsideScroller(second, scroller);
  await expect(nav).toContainText("低置信 2/3 · 第 141 行");
  await expect(overlayLine(140)).toHaveClass(/hovered/);
  await expect(overlayLine(9)).not.toHaveClass(/hovered/);
  // 末尾循环：第 158 行 → 下一个回到第 10 行；上一个回到第 158 行。
  await next.click();
  const third = panel.locator('[data-line-index="157"]');
  await expect(third).toBeFocused();
  await expect(nav).toContainText("低置信 3/3 · 第 158 行");
  await next.click();
  await expect(first).toBeFocused();
  await expect(nav).toContainText("低置信 1/3 · 第 10 行");
  await previous.click();
  await expect(third).toBeFocused();
  // 一段模式无法精确对应目标行：定位时自动切到每行模式并明示，不误跳。
  await page.getByRole("combobox", { name: "排版模式" }).selectOption("merged");
  await expect(panel.locator(".result-document")).toContainText("重复的首行");
  await next.click();
  await expect(page.getByRole("combobox", { name: "排版模式" })).toHaveValue(
    "line",
  );
  await expect(nav).toContainText("已切换到每行模式");
  await expect(nav).toContainText("低置信 1/3 · 第 10 行");
  const row = panel.locator(
    '.result-lines-list .result-line[data-line-index="9"]',
  );
  await expect(row).toBeFocused();
  await expectInsideScroller(row, scroller);
  await expect(row).toHaveClass(/line-low-confidence/);
  // 校正并保存：按行下标提交到正确行；同源发布新 URL 后进度保留，重挂
  // 的结果树不重复夺焦。等待发布期间用户已经转到复制按钮。
  await page.keyboard.press("Enter");
  editor = page.getByRole("textbox", { name: "编辑第 10 行" });
  await expect(editor).toBeFocused();
  await expect(next).toBeDisabled();
  await editor.fill("校正后的第十行");
  const corrected = LONG_LINES.map((line, index) =>
    index === 9 ? { ...line, text: "校正后的第十行" } : line,
  );
  await page.route("/corrected.json", (route) =>
    route.fulfill({ json: longLinesPayload(corrected) }),
  );
  await editor.press("Control+Enter");
  await expectCommand(page, {
    scope: "recognition",
    action: "updateLine",
    arguments: {
      resourceUri: STRUCTURED_URL,
      lineIndex: 9,
      expectedOldText: "第 10 行文本",
      newText: "校正后的第十行",
    },
  });
  const copy = page.getByRole("button", { name: "复制文本", exact: true });
  await copy.focus();
  await sendState(page, "recognition", {
    isBusy: false,
    statusCode: "recognition.completed",
    resultEditOrigin: STRUCTURED_URL,
    input: {
      url: INPUT_URL,
      mediaType: "image/png",
      byteLength: PROOF_PNG.byteLength,
    },
    result: { url: RESULT_URL, mediaType: "text/plain", byteLength: 8 },
    structuredResult: {
      url: "/corrected.json",
      mediaType: "application/json",
      byteLength: 8,
    },
    resultImage: {
      url: RESULT_IMAGE_URL,
      mediaType: "image/png",
      byteLength: PROOF_PNG.byteLength,
    },
  });
  await expect(row).toContainText("校正后的第十行");
  await expect(nav).toContainText("低置信 1/3 · 第 10 行");
  await expect(next).toBeEnabled();
  await expect(row).not.toBeFocused();
  await expect(copy).toBeFocused();
  await expectInsideScroller(row, scroller);
  // 新结果（重新识别，非同源）：进度清空，不沿用旧下标。
  await page.route("/next.json", (route) =>
    route.fulfill({ json: longLinesPayload(LONG_LINES) }),
  );
  await sendState(page, "recognition", {
    isBusy: false,
    statusCode: "recognition.completed",
    input: {
      url: INPUT_URL,
      mediaType: "image/png",
      byteLength: PROOF_PNG.byteLength,
    },
    result: { url: RESULT_URL, mediaType: "text/plain", byteLength: 8 },
    structuredResult: {
      url: "/next.json",
      mediaType: "application/json",
      byteLength: 8,
    },
    resultImage: {
      url: RESULT_IMAGE_URL,
      mediaType: "image/png",
      byteLength: PROOF_PNG.byteLength,
    },
  });
  await expect(nav).toContainText("低置信 3");
  await expect(nav).not.toContainText("第");
  await expect(overlayLine(9)).not.toHaveClass(/hovered/);
  // 窄屏：入口仍在标题栏可见、可键盘触达。
  await page.setViewportSize({ width: 480, height: 900 });
  await expect(next).toBeInViewport();
  await next.focus();
  await page.keyboard.press("Enter");
  await expect(nav).toContainText("低置信 1/3 · 第 10 行");
  await page.screenshot({ path: testInfo.outputPath("review-narrow.png") });
});

test("bbox proofreading edits through the frozen result image", async ({
  page,
}, testInfo) => {
  await mountRecognitionResults(page);

  // 校对视图使用 resultImage（非会话基准图）。
  const image = page
    .getByRole("region", { name: "输入图像", exact: true })
    .getByRole("img", { name: "识别结果参考图" });
  await expect(image).toHaveAttribute("src", RESULT_IMAGE_URL);
  await expect(
    page
      .getByRole("region", { name: "识别结果", exact: true })
      .getByRole("img", { name: "识别结果参考图" }),
  ).toHaveCount(0);

  // 双击行框编辑；宿主拒绝时保留草稿，重试成功后收起。
  const line = page.getByLabel("第一段行一", { exact: true });
  await expect(line).toBeVisible();
  await expect(line).toHaveText("");
  await expect(line).toHaveCSS("background-color", "rgba(0, 0, 0, 0)");

  // 双向悬停高亮：默认 raw 原文可精确映射行文本，图上/右侧任一侧
  // 悬停时两侧同步加亮，移开后同步熄灭。
  const rawSpan = page
    .locator(".result-document .result-raw-line", { hasText: "第一段行一" })
    .first();
  await expect(rawSpan).toBeVisible();
  await line.hover();
  await expect(rawSpan).toHaveClass(/line-hovered/);
  await page.screenshot({
    path: testInfo.outputPath("hover-bbox-to-result.png"),
  });
  await rawSpan.hover();
  await expect(line).toHaveClass(/hovered/);
  await page.screenshot({
    path: testInfo.outputPath("hover-result-to-bbox.png"),
  });
  await page.mouse.move(4, 4);
  await expect(rawSpan).not.toHaveClass(/line-hovered/);
  await expect(line).not.toHaveClass(/hovered/);
  await line.dblclick();
  // 跳转语义：双击 bbox 不在图上打开原位编辑器，而是切到每行模式、
  // 结果区对应行直接进入编辑。
  const lineList = page.locator(".result-lines-list");
  await expect(lineList).toBeVisible();
  const editor = page.getByRole("textbox", { name: "编辑第 1 行" });
  await expect(editor).toBeVisible();
  await expect(lineList.filter({ has: editor })).not.toHaveCount(0);
  await expect(page.locator(".overlay-line-editor")).toHaveCount(0);
  await editor.fill("改后的行文本");
  await rejectNextCommand(page);
  await editor.blur();
  await expect(page.getByText(/保存失败/)).toBeVisible();
  await editor.blur();
  await expectCommand(page, {
    scope: "recognition",
    action: "updateLine",
    arguments: {
      resourceUri: STRUCTURED_URL,
      lineIndex: 0,
      expectedOldText: "第一段行一",
      newText: "改后的行文本",
    },
  });
  await expect(page.getByRole("textbox", { name: "编辑第 1 行" })).toBeHidden();

  // 回执先于新资源到达时，图框也不能打开即将被重挂的旧编辑器。
  const lowLine = page.getByLabel("低置信行", { exact: true });
  await lowLine.focus();
  await page.keyboard.press("Enter");
  await expect(page.getByRole("textbox", { name: "编辑第 2 行" })).toBeHidden();
  await page.route("/proofread.json", (route) =>
    route.fulfill({
      contentType: "application/json",
      body: JSON.stringify(structuredPayload).replaceAll(
        "第一段行一",
        "改后的行文本",
      ),
    }),
  );
  await sendState(page, "recognition", {
    isBusy: false,
    statusCode: "recognition.completed",
    resultEditOrigin: STRUCTURED_URL,
    input: {
      url: INPUT_URL,
      mediaType: "image/png",
      byteLength: PROOF_PNG.byteLength,
    },
    result: { url: RESULT_URL, mediaType: "text/plain", byteLength: 8 },
    structuredResult: {
      url: "/proofread.json",
      mediaType: "application/json",
      byteLength: 8,
    },
    resultImage: {
      url: RESULT_IMAGE_URL,
      mediaType: "image/png",
      byteLength: PROOF_PNG.byteLength,
    },
  });
  const corrected = page.getByLabel("改后的行文本", { exact: true });
  await expect(corrected).toBeVisible();
  // 键盘路径：聚焦低置信行 + Enter 编辑，Escape 取消。
  await expect(lowLine).toHaveClass(/low-confidence/);
  await lowLine.focus();
  await page.keyboard.press("Enter");
  await expect(
    page.getByRole("textbox", { name: "编辑第 2 行" }),
  ).toBeVisible();
  await page.keyboard.press("Escape");
  await expect(page.getByRole("textbox", { name: "编辑第 2 行" })).toBeHidden();

  // 窄屏 resize：行框随舞台缩放，不溢出视口。
  const before = await corrected.boundingBox();
  await page.screenshot({ path: testInfo.outputPath("bbox-left-preview.png") });
  await page.setViewportSize({ width: 480, height: 900 });
  await expect
    .poll(async () => (await corrected.boundingBox())?.width ?? Infinity)
    .toBeLessThan(before!.width);
  const after = await corrected.boundingBox();
  expect(before).not.toBeNull();
  expect(after).not.toBeNull();
  expect(after!.width).toBeLessThan(before!.width);
  expect(after!.x).toBeGreaterThanOrEqual(0);
  expect(after!.x + after!.width).toBeLessThanOrEqual(480);
  await page.screenshot({
    path: testInfo.outputPath("bbox-resize.png"),
  });
});
