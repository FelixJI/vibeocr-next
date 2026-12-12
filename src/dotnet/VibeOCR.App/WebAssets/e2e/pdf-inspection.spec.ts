import { expect, test } from "@playwright/test";
import {
  ensurePdfDetail,
  expectCommand,
  mountHost,
  openPdfDetail,
  rejectNextCommand,
  sendState,
  snapshot,
} from "./workbench-host";

test("VL document PDF result opens canonical table editing and structure export", async ({
  page,
}) => {
  const structureUrl = "/vl-document-page-2.json";
  await page.route("**" + structureUrl, (route) =>
    route.fulfill({
      json: [
        { type: "title", text: "合成物理第 2 页" },
        {
          type: "table",
          table: {
            schema_version: 1,
            row_count: 1,
            column_count: 1,
            cells: [
              { row: 0, column: 0, rowspan: 1, colspan: 1, text: "旧值" },
            ],
          },
        },
        { type: "formula", text: "x^2" },
      ],
    }),
  );
  const documentId = "abcdef0123456789abcdef0123456789";
  const documentRevision = 9;
  await mountHost(page, {
    ...snapshot,
    route: "pdf",
    features: {
      pdf: {
        documentId,
        sessionId: "vl-document-session",
        revision: documentRevision,
        pageCount: 2,
        selectedPage: 1,
        selectedPages: [1],
        canAddTextLayer: false,
        pages: [
          {
            index: 1,
            statusCode: "pdf.page.done",
            detected: true,
            structuredResult: {
              url: structureUrl,
              mediaType: "application/json",
              byteLength: 300,
            },
            canExportStructure: true,
            canEditStructureCells: true,
          },
        ],
      },
    },
  });
  await expect(
    page.getByRole("button", { name: "添加选中页文字层" }),
  ).toBeDisabled();
  await openPdfDetail(page, 1);
  await expect(page.getByText("合成物理第 2 页")).toBeVisible();
  await expect(page.getByRole("region", { name: "公式" })).toBeVisible();
  await page.getByRole("cell", { name: "旧值" }).dblclick();
  const editor = page.getByRole("textbox", { name: "编辑第 1 行第 1 列" });
  await editor.fill("校对值");
  await editor.press("Control+Enter");
  await expectCommand(page, {
    scope: "pdf",
    action: "updateStructureCell",
    arguments: {
      documentId,
      documentRevision,
      resourceUri: structureUrl,
      blockIndex: 1,
      row: 0,
      column: 0,
      expectedOldText: "旧值",
      newText: "校对值",
    },
  });
  await page.getByText("导出页面结构").click();
  await page.getByRole("button", { name: "导出 HTML" }).click();
  await expectCommand(page, {
    scope: "pdf",
    action: "exportStructure",
    arguments: {
      documentId,
      documentRevision,
      resourceUri: structureUrl,
      format: "html",
    },
  });
});

test("PDF HD inspection and correction remain reachable at 640px", async ({
  page,
}, testInfo) => {
  await page.setViewportSize({ width: 640, height: 768 });
  await page.route("**/pdf-test-inspect.json", (route) =>
    route.fulfill({
      contentType: "application/json",
      body: JSON.stringify({
        page: 0,
        ocr_blocks: [
          {
            index: 2,
            text: "原文 OLD201",
            score: 0,
            score_unknown: true,
            is_manually_edited: false,
            bbox: [100, 200, 900, 300],
          },
        ],
      }),
    }),
  );
  await page.route("**/pdf-test-hd.svg", (route) =>
    route.fulfill({
      contentType: "image/svg+xml",
      body: '<svg xmlns="http://www.w3.org/2000/svg" width="1800" height="2400"><rect width="1800" height="2400" fill="white"/><text x="180" y="600" font-size="72">合成 PDF OLD201</text></svg>',
    }),
  );
  const documentId = "abcdef0123456789abcdef0123456789";
  const pdfState = {
    documentId,
    sessionId: "pdf-real-session",
    pageCount: 2,
    selectedPage: 0,
    selectedPages: [0],
    revision: 9,
    isModified: true,
    pageInspectStatusCode: "pdf.inspect.ready",
    canInspectPage: true,
    canCorrectText: true,
    pagePreview: {
      url: "/pdf-test-hd.svg",
      mediaType: "image/png",
      byteLength: 100,
    },
    pageInspect: {
      url: "/pdf-test-inspect.json",
      mediaType: "application/json",
      byteLength: 300,
    },
    pages: [
      {
        index: 0,
        statusCode: "pdf.page.done",
        detected: true,
        hasTextLayer: true,
        addedThisSession: true,
      },
    ],
  };
  await mountHost(page, {
    ...snapshot,
    route: "pdf",
    features: { pdf: pdfState },
  });
  // 总览默认不挂载高清检查；双击缩略图进入详情，当前页再入也会发送
  // setCurrentPage。
  await expect(page.getByRole("region", { name: "高清 PDF 页面" })).toHaveCount(
    0,
  );
  await openPdfDetail(page, 0);
  await expectCommand(page, {
    scope: "pdf",
    action: "setCurrentPage",
    arguments: { documentId, documentRevision: 9, page: 0 },
  });
  const region = page.getByRole("region", { name: "高清 PDF 页面" });
  await expect(page.getByAltText("当前第 1 页高清预览")).toBeVisible();
  await region.focus();
  await region.press("PageDown");
  await expectCommand(page, {
    scope: "pdf",
    action: "setCurrentPage",
    arguments: { documentId, documentRevision: 9, page: 1 },
  });
  await page.getByRole("button", { name: "100%", exact: true }).click();
  await region.focus();
  await region.press("+");
  await expect(page.getByText("125%", { exact: true })).toBeVisible();
  await page.getByRole("button", { name: "适应页面" }).click();
  const block = page.getByRole("button", {
    name: /OCR · 置信度未知 · 原文 OLD201/,
  });
  await block.click();
  const input = page.getByLabel("校正文字");
  await input.fill("中文与 English 长句校正尾部 NEW201");
  await rejectNextCommand(page);
  await page.getByRole("button", { name: "提交校正", exact: true }).click();
  await expect(input).toHaveValue("中文与 English 长句校正尾部 NEW201");
  await expect(page.getByText(/校正未确认，请查看操作反馈/)).toBeVisible();
  await page.getByRole("button", { name: "提交校正", exact: true }).focus();
  await page.keyboard.press("Enter");
  await expectCommand(page, {
    scope: "pdf",
    action: "updateBlockText",
    arguments: {
      documentId,
      documentRevision: 9,
      sessionId: "pdf-real-session",
      revision: 9,
      page: 0,
      blockIndex: 2,
      expectedOldText: "原文 OLD201",
      newText: "中文与 English 长句校正尾部 NEW201",
    },
  });
  await block.click();
  await input.fill("未提交草稿");
  await input.press("Escape");
  await expect(input).toHaveCount(0);
  await block.click();
  await input.fill("换页时丢弃");
  await sendState(page, "pdf", {
    ...pdfState,
    selectedPage: 1,
    pagePreview: null,
    pageInspect: null,
    pageInspectStatusCode: "pdf.inspect.loading",
  });
  await expect(input).toHaveCount(0);
  await expect(block).toHaveCount(0);
  const save = page.getByRole("button", { name: "保存", exact: true });
  await save.focus();
  await save.press("Enter");
  await expectCommand(page, {
    scope: "pdf",
    action: "save",
    arguments: { documentId, documentRevision: 9 },
  });
  expect(
    await page.evaluate(
      () => document.documentElement.scrollWidth > window.innerWidth,
    ),
  ).toBe(false);
  await sendState(page, "pdf", pdfState);
  await block.click();
  await page.screenshot({
    path: testInfo.outputPath("pdf-editing-640.png"),
    fullPage: true,
  });
  await page
    .getByRole("button", { name: "提交校正", exact: true })
    .scrollIntoViewIfNeeded();
  await page.screenshot({
    path: testInfo.outputPath("pdf-editing-controls-640.png"),
    fullPage: true,
  });
});

test("same named PDF documents bind commands and restore only their own draft at 640px", async ({
  page,
}, testInfo) => {
  await page.setViewportSize({ width: 640, height: 768 });
  const a = "11111111111111111111111111111111";
  const b = "22222222222222222222222222222222";
  await page.route("**/workspace-inspect.json", (route) =>
    route.fulfill({
      contentType: "application/json",
      body: JSON.stringify({
        page: 0,
        ocr_blocks: [
          { index: 2, text: "OWNED TEXT202", bbox: [100, 200, 900, 300] },
        ],
      }),
    }),
  );
  await page.route("**/workspace-hd.svg", (route) =>
    route.fulfill({
      contentType: "image/svg+xml",
      body: '<svg xmlns="http://www.w3.org/2000/svg" width="1800" height="2400"><rect width="1800" height="2400" fill="white"/></svg>',
    }),
  );
  const state = {
    documentId: a,
    sessionId: "worker-a",
    revision: 8,
    pageCount: 75,
    selectedPage: 0,
    selectedPages: [0],
    windowStart: 0,
    isModified: true,
    canCopyExport: true,
    canInspectPage: true,
    canCorrectText: true,
    pageInspectStatusCode: "pdf.inspect.ready",
    documents: [
      { documentId: a, name: "same.pdf", isModified: true },
      { documentId: b, name: "same.pdf", isModified: false },
    ],
    pagePreview: {
      url: "/workspace-hd.svg",
      mediaType: "image/svg+xml",
      byteLength: 130,
    },
    pageInspect: {
      url: "/workspace-inspect.json",
      mediaType: "application/json",
      byteLength: 120,
    },
    pages: Array.from({ length: 64 }, (_, index) => ({
      index,
      statusCode: "pdf.page.done",
      detected: true,
      hasTextLayer: index === 0,
      addedThisSession: index === 0,
    })),
  };
  await mountHost(page, {
    ...snapshot,
    route: "pdf",
    features: { ...snapshot.features, pdf: state },
  });
  await openPdfDetail(page, 0);
  await page.getByRole("button", { name: /OCR.*OWNED TEXT202/ }).click();
  await page.getByLabel("校正文字").fill("ONLY A DRAFT202");
  await page.locator(".pdf-documents button").nth(1).click();
  await expectCommand(page, {
    scope: "pdf",
    action: "activateDocument",
    arguments: { documentId: b, documentRevision: 8 },
  });
  await sendState(page, "pdf", {
    ...state,
    documentId: b,
    sessionId: "worker-b",
    revision: 3,
    pageCount: 2,
    pages: state.pages.slice(0, 2),
    isModified: false,
  });
  await expect(page.getByLabel("校正文字")).toHaveCount(0);
  await page.getByRole("button", { name: "保存", exact: true }).click();
  await expectCommand(page, {
    scope: "pdf",
    action: "save",
    arguments: { documentId: b, documentRevision: 3 },
  });
  await sendState(page, "pdf", {
    ...state,
    previewPosition: {
      revision: 8,
      page: 0,
      block: 2,
      draft: "ONLY A DRAFT202",
      zoom: 1.5,
    },
  });
  // 切换文档会回到总览：重新进入 A 的详情后只恢复 A 自己的草稿。
  await ensurePdfDetail(page, 0);
  await expect(page.getByLabel("校正文字")).toHaveValue("ONLY A DRAFT202");
  await page.getByText("页面工具与导出", { exact: true }).click();
  await expect(
    page.getByText(/导出副本保留原文档修改状态和保存目标/),
  ).toBeVisible();
  await page.getByRole("button", { name: "选择目录并导出" }).click();
  await expectCommand(page, {
    scope: "pdf",
    action: "exportDocuments",
    arguments: {
      documentId: a,
      documentRevision: 8,
      modifiedOnly: true,
      retry: false,
    },
  });
  expect(
    await page.evaluate(
      () => document.documentElement.scrollWidth > innerWidth,
    ),
  ).toBe(false);
  await page.locator(".pdf-documents").scrollIntoViewIfNeeded();
  await page.screenshot({
    path: testInfo.outputPath("pdf-workspace-640.png"),
    fullPage: true,
  });
});

test("forced-colors keeps PDF text boxes from painting over the preview", async ({
  page,
}) => {
  // 回归（#217 review P2）：forced-colors 下普通/native/悬停/选中文字框的
  // 最终 computed 背景必须保持透明，边框用系统色（CanvasText/Highlight），
  // 不再用品牌蓝/棕。旧实现把 forced-colors 规则放在普通规则之前，同特异性
  // 时被后面的 #157aca18/#157aca35 半透明背景覆盖，此测试失败。
  await page.emulateMedia({ forcedColors: "active" });
  await page.route("**/pdf-test-inspect.json", (route) =>
    route.fulfill({
      contentType: "application/json",
      body: JSON.stringify({
        page: 0,
        ocr_blocks: [
          {
            index: 2,
            text: "HC-OCR-BOX",
            score: 0,
            score_unknown: true,
            bbox: [100, 200, 900, 300],
          },
        ],
        native_lines: [
          { text_preview: "HC-NATIVE-BOX", bbox: [100, 400, 900, 500] },
        ],
      }),
    }),
  );
  await page.route("**/pdf-test-hd.svg", (route) =>
    route.fulfill({
      contentType: "image/svg+xml",
      body: '<svg xmlns="http://www.w3.org/2000/svg" width="1800" height="2400"><rect width="1800" height="2400" fill="white"/><text x="180" y="600" font-size="72">HC forced colors preview</text></svg>',
    }),
  );
  const pdfState = {
    sessionId: "pdf-real-session",
    pageCount: 1,
    selectedPage: 0,
    selectedPages: [0],
    revision: 3,
    isModified: true,
    pageInspectStatusCode: "pdf.inspect.ready",
    canInspectPage: true,
    canCorrectText: true,
    pagePreview: {
      url: "/pdf-test-hd.svg",
      mediaType: "image/png",
      byteLength: 100,
    },
    pageInspect: {
      url: "/pdf-test-inspect.json",
      mediaType: "application/json",
      byteLength: 300,
    },
    pages: [
      {
        index: 0,
        statusCode: "pdf.page.done",
        detected: true,
        hasTextLayer: true,
        addedThisSession: true,
      },
    ],
  };
  await mountHost(page, {
    ...snapshot,
    route: "pdf",
    features: { pdf: pdfState },
  });
  await openPdfDetail(page, 0);
  await expect(page.getByAltText("当前第 1 页高清预览")).toBeVisible();
  const ocrBox = page.getByRole("button", {
    name: /OCR · 置信度未知 · HC-OCR-BOX/,
  });
  const nativeBox = page.getByRole("button", {
    name: /已有 PDF 文字层 \/ 来源未知 · 置信度未知 · HC-NATIVE-BOX/,
  });
  await expect(ocrBox).toBeVisible();
  await expect(nativeBox).toBeVisible();
  const read = (locator: ReturnType<typeof page.locator>) =>
    locator.evaluate((node) => {
      const style = getComputedStyle(node);
      return {
        background: style.backgroundColor,
        borderColor: style.borderColor,
        borderWidth: style.borderTopWidth,
      };
    });
  // 普通与 native：背景 alpha 为 0（forced-colors 下 Chromium 会把
  // transparent 序列化为画布色+0 透明度；旧实现是半透明品牌色，
  // alpha 不为 0，此断言失败），边框不再是品牌蓝/棕。
  const fullyTransparent = (value: string) =>
    /^rgba\(\d+, \d+, \d+, 0\)$/.test(value);
  const normal = await read(ocrBox);
  expect(fullyTransparent(normal.background)).toBe(true);
  expect(normal.borderColor).not.toBe("rgb(21, 122, 202)");
  const native = await read(nativeBox);
  expect(fullyTransparent(native.background)).toBe(true);
  expect(native.borderColor).not.toBe("rgb(152, 102, 20)");
  // 悬停：forced 覆盖组包含 :hover，背景保持全透明。
  await ocrBox.hover();
  expect(fullyTransparent((await read(ocrBox)).background)).toBe(true);
  // 选中：背景仍全透明，边框为 Highlight 系统色且 2px，可区分普通框。
  await ocrBox.click();
  const selected = await read(ocrBox);
  expect(fullyTransparent(selected.background)).toBe(true);
  expect(selected.borderColor).not.toBe("rgb(21, 122, 202)");
  expect(selected.borderWidth).toBe("2px");
});

test("横向缩略图按页面比例展示，状态格整格可双击进入详情", async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 800 });
  await mountHost(page, {
    ...snapshot,
    route: "pdf",
    features: {
      pdf: {
        documentId: "1234567890abcdef1234567890abcdef",
        sessionId: "page-layout",
        pageCount: 2,
        selectedPage: 0,
        selectedPages: [],
        revision: 1,
        pages: [
          {
            index: 0,
            statusCode: "pdf.page.done",
            width: 800,
            height: 480,
            rotation: 90,
            detected: true,
            hasTextLayer: true,
          },
          {
            index: 1,
            statusCode: "pdf.page.none",
            width: 480,
            height: 800,
            detected: true,
            hasTextLayer: false,
          },
        ],
      },
    },
  });
  const thumbnails = page.locator(".pdf-thumbnail-button");
  const landscape = await thumbnails.nth(0).boundingBox();
  const portrait = await thumbnails.nth(1).boundingBox();
  expect(landscape!.height).toBeLessThan(portrait!.height);
  await page.getByRole("button", { name: "状态格" }).click();
  const grid = page.getByRole("list", { name: "PDF 页面文字层状态" });
  const cell = grid.getByRole("button").first();
  const square = await cell.boundingBox();
  expect(square!.width).toBeGreaterThanOrEqual(32);
  expect(Math.abs(square!.width - square!.height)).toBeLessThanOrEqual(1);
  await cell.dblclick();
  await expect(page.getByRole("button", { name: "返回总览" })).toBeVisible();
  await page.getByRole("button", { name: "返回总览" }).click();
  await expect(grid).toBeVisible();
});
