import { expect, test } from "@playwright/test";
import type { Page } from "@playwright/test";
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

// #471：800×540 测试页，6 个 OCR 块 + 1 行已有文字层；最后一块贴近页底，
// 放大到 100% 后必须滚动才能看到。
const landscapeBlocks = [
  { index: 0, text: "合计 328.50", bbox: [80, 80, 560, 160], score: 0.93 },
  { index: 1, text: "售计328.50", bbox: [80, 180, 560, 260], score: 0.91 },
  { index: 2, text: "日期 2024-01-15", bbox: [80, 280, 560, 340], score: 0.95 },
  { index: 3, text: "品名 规格胶带", bbox: [80, 360, 560, 420], score: 0.92 },
  { index: 4, text: "数量 12 卷", bbox: [80, 440, 560, 500], score: 0.9 },
  {
    index: 5,
    text: "备注 此行文字较长用于检查换行与滚动行为 LONGTAIL-005",
    bbox: [80, 880, 560, 970],
    score: 0.88,
  },
];

async function hostCommands(page: Page) {
  return page.evaluate(
    () =>
      (
        window as unknown as {
          __testHost: { commands: { action: string }[] };
        }
      ).__testHost.commands,
  );
}

for (const viewport of [
  { width: 1120, height: 765 },
  { width: 1366, height: 660 },
  { width: 640, height: 768 },
]) {
  test(`PDF 本页低置信文字块逐项核对 ${viewport.width}x${viewport.height}`, async ({
    page,
  }) => {
    await page.setViewportSize(viewport);
    const targets = new Map([
      [2, "售计328.50"],
      [46, "订单 K88I"],
      [78, "合计 278.S0"],
    ]);
    const blocks = Array.from({ length: 80 }, (_, i) => {
      const x = 25 + (i % 2) * 487;
      const y = 8 + Math.floor(i / 2) * 24;
      return {
        index: 100 + i,
        text: targets.get(i) ?? `明细 ${i + 1}`,
        score:
          i === 29
            ? 0
            : i === 15
              ? 0.56
              : i === 34
                ? 0.8
                : targets.has(i)
                  ? 0.79
                  : 0.995,
        score_unknown: i === 29,
        is_manually_edited: i === 15,
        bbox: [x, y, x + 429, y + 20],
      };
    });
    const inject = (updated: boolean) => ({
      page: 0,
      ocr_blocks: blocks.map((b, i) =>
        updated && i === 78
          ? { ...b, text: "合计 278.50", is_manually_edited: true }
          : b,
      ),
      native_lines: [{ text_preview: "已有文字层", bbox: [25, 968, 415, 992] }],
    });
    await page.route("**/proof*.json", (route) =>
      route.fulfill({
        json: inject(route.request().url().endsWith("proof-edited.json")),
      }),
    );
    await page.route("**/proof.svg", (route) =>
      route.fulfill({
        contentType: "image/svg+xml",
        body:
          '<svg xmlns="http://www.w3.org/2000/svg" width="1830" height="2410"><rect width="100%" height="100%" fill="white"/>' +
          blocks
            .map(
              (b) =>
                `<text x="${b.bbox[0]! * 1.83}" y="${(b.bbox[3]! - 3) * 2.41}" font-size="36">${b.text.replace("售", "合").replace("8.S", "8.5").replace("K88I", "K881")}</text>`,
            )
            .join("") +
          "</svg>",
      }),
    );
    const pdf = {
      documentId: "abcdef0123456789abcdef0123456789",
      sessionId: "scan-session",
      revision: 9,
      pageCount: 120,
      selectedPage: 0,
      selectedPages: [0],
      canInspectPage: true,
      canCorrectText: true,
      canDemandPages: true,
      pageInspectStatusCode: "pdf.inspect.ready",
      pagePreview: {
        url: "/proof.svg",
        mediaType: "image/png",
        byteLength: 100,
      },
      pageInspect: {
        url: "/proof.json",
        mediaType: "application/json",
        byteLength: 300,
      },
      pages: Array.from({ length: 120 }, (_, index) => ({
        index,
        statusCode: "pdf.page.done",
        detected: true,
        hasTextLayer: true,
        width: 1830,
        height: 2410,
        contentGeneration: 1,
      })),
    };
    await mountHost(page, { ...snapshot, route: "pdf", features: { pdf } });
    await openPdfDetail(page, 0);
    await expect(page.getByAltText("当前第 1 页高清预览")).toBeVisible();
    const button = (name: string) =>
      page.getByRole("button", { name, exact: true });
    const next = button("下一个低置信文字块");
    const previous = button("上一个低置信文字块");
    const editor = page.getByLabel("校正文字");
    const selected = page.locator(".pdf-text-box.selected");
    await expect(page.getByText(/本页未修订低置信 3 块/)).toBeInViewport({
      ratio: 0.95,
    });
    await expect(next).toBeInViewport();
    const check = async (i: number) => {
      await expect(editor).toHaveValue(targets.get(i)!);
      await expect(selected).toHaveAttribute(
        "data-block-index",
        String(100 + i),
      );
      await expect(selected).toBeInViewport();
      await expect(button("校正此块")).toBeInViewport();
    };
    await next.focus();
    for (const i of targets.keys()) {
      await page.keyboard.press("Enter");
      await check(i);
      await expect(next).toBeFocused();
    }
    await page.keyboard.press("Escape");
    await expect(editor).toHaveCount(0);
    await previous.click();
    await check(78);
    await button("文字层信息").click();
    const active = page.locator('.pdf-layer-item[aria-current="true"]');
    await expect(active).toContainText("合计 278.S0");
    await button("100%").click();
    await check(78);
    await next.click();
    await check(2);
    await expect(active).toContainText("售计328.50");
    await previous.click();
    await check(78);
    await expect(active).toContainText("合计 278.S0");
    await expect
      .poll(() =>
        active.evaluate((node) => {
          const bounds = node.getBoundingClientRect();
          const list = node.closest("ol")!.getBoundingClientRect();
          return bounds.top >= list.top - 1 && bounds.bottom <= list.bottom + 1;
        }),
      )
      .toBe(true);
    await button("校正此块").click();
    await expect(editor).toBeFocused();
    await expect(editor).toBeInViewport();
    await editor.fill("合计 278.50");
    await next.click();
    await expect(page.getByText(/草稿已保留/)).toBeInViewport();
    await expect(editor).toHaveValue("合计 278.50");
    expect(
      (await hostCommands(page)).filter(
        ({ action }) => action === "updateBlockText",
      ),
    ).toHaveLength(0);
    await button("提交校正").click();
    await expectCommand(page, {
      scope: "pdf",
      action: "updateBlockText",
      arguments: {
        documentId: pdf.documentId,
        documentRevision: 9,
        sessionId: pdf.sessionId,
        revision: 9,
        page: 0,
        blockIndex: 178,
        expectedOldText: "合计 278.S0",
        newText: "合计 278.50",
      },
    });
    await sendState(page, "pdf", {
      ...pdf,
      revision: 10,
      pageInspect: { ...pdf.pageInspect, url: "/proof-edited.json" },
      pages: pdf.pages.map((p) =>
        p.index === 0 ? { ...p, contentGeneration: 2 } : p,
      ),
    });
    await expect(page.getByText(/本页未修订低置信 2 块/)).toBeVisible();
    await expect(selected).toHaveCount(0);
    expect(
      await page.evaluate(
        () => document.documentElement.scrollWidth > innerWidth,
      ),
    ).toBe(false);
  });

  test(`PDF 详情展开列表后原图仍可用且同页切块保护草稿 ${viewport.width}x${viewport.height}`, async ({
    page,
  }) => {
    await page.setViewportSize(viewport);
    await page.route("**/landscape-inspect.json", (route) =>
      route.fulfill({
        contentType: "application/json",
        body: JSON.stringify({
          page: 0,
          ocr_blocks: landscapeBlocks,
          native_lines: [
            {
              text_preview: "已有文字层行 NATIVE-1",
              bbox: [80, 600, 560, 680],
            },
          ],
        }),
      }),
    );
    await page.route("**/landscape-hd.svg", (route) =>
      route.fulfill({
        contentType: "image/svg+xml",
        body: '<svg xmlns="http://www.w3.org/2000/svg" width="1600" height="1080"><rect width="1600" height="1080" fill="white"/><text x="160" y="1010" font-size="52">合成 PDF LONGTAIL-005</text></svg>',
      }),
    );
    const documentId = "abcdef0123456789abcdef0123456789";
    const pdfState = {
      documentId,
      sessionId: "landscape-session",
      pageCount: 1,
      selectedPage: 0,
      selectedPages: [0],
      revision: 3,
      isModified: true,
      pageInspectStatusCode: "pdf.inspect.ready",
      canInspectPage: true,
      canCorrectText: true,
      canDemandPages: true,
      pagePreview: {
        url: "/landscape-hd.svg",
        mediaType: "image/png",
        byteLength: 100,
      },
      pageInspect: {
        url: "/landscape-inspect.json",
        mediaType: "application/json",
        byteLength: 300,
      },
      pages: [
        {
          index: 0,
          statusCode: "pdf.page.done",
          detected: true,
          hasTextLayer: true,
          width: 800,
          height: 540,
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
    // 展开文字层列表后再选块：适页模式下原图仍有足够的实际显示高度。
    await page.getByRole("button", { name: "文字层信息" }).click();
    const region = page.getByRole("region", { name: "高清 PDF 页面" });
    const sheet = page.locator(".pdf-inspection-sheet");
    const items = page.locator(".pdf-layer-item");
    await items.nth(1).click();
    const input = page.getByLabel("校正文字");
    await expect(input).toHaveValue("售计328.50");
    const sheetBox = await sheet.boundingBox();
    expect(sheetBox!.height).toBeGreaterThanOrEqual(180);
    const regionBox = (await region.boundingBox())!;
    // 原图完整落在视口内，没有被列表或编辑器压成细条。
    expect(sheetBox!.y).toBeGreaterThanOrEqual(regionBox.y);
    expect(sheetBox!.y + sheetBox!.height).toBeLessThanOrEqual(
      regionBox.y + regionBox.height + 1,
    );
    expect(sheetBox!.x + sheetBox!.width).toBeLessThanOrEqual(
      regionBox.x + regionBox.width + 1,
    );
    // 输入、提交、取消都可达，原文标签可读；窄屏允许纵向滚动。
    const submit = page.getByRole("button", { name: "提交校正", exact: true });
    const cancel = page.getByRole("button", { name: "取消校正", exact: true });
    await submit.scrollIntoViewIfNeeded();
    await expect(input).toBeInViewport();
    await expect(submit).toBeInViewport();
    await expect(cancel).toBeInViewport();
    await expect(page.locator(".pdf-block-editor-label")).toHaveText(
      /售计328\.50/,
    );
    expect(
      await page.evaluate(
        () => document.documentElement.scrollWidth > innerWidth,
      ),
    ).toBe(false);
    // 放大到 100% 后选页底部的块：目标框仍在视口内可查看。
    await page.getByRole("button", { name: "100%", exact: true }).click();
    const bottom = page.locator('.pdf-text-box.ocr[data-block-index="5"]');
    await expect
      .poll(async () => {
        const box = (await bottom.boundingBox())!;
        const visible = (await region.boundingBox())!;
        return box.y >= visible.y + visible.height;
      })
      .toBe(true);
    await items.nth(5).click();
    await expect(input).toHaveValue(/LONGTAIL-005/);
    // 组件在下一帧把目标框滚进视口，轮询直到完整可见。
    await expect
      .poll(async () => {
        const box = (await bottom.boundingBox())!;
        const visible = (await region.boundingBox())!;
        return (
          box.y >= visible.y - 1 &&
          box.y + box.height <= visible.y + visible.height + 1
        );
      })
      .toBe(true);
    // 同页切块保护：改过草稿后点其他块（列表、图框、已有文字层）不重置、
    // 不暗中提交，并说明如何继续；取消后才能切换。
    await input.fill("未提交的修改 LONGTAIL");
    const before = (await hostCommands(page)).filter(
      (command) => command.action === "updateBlockText",
    ).length;
    await items.nth(4).click();
    const notice = page.getByText(/请先「提交校正」或「取消校正」/);
    await expect(notice).toBeInViewport({ ratio: 0.95 });
    await expect(input).toHaveValue("未提交的修改 LONGTAIL");
    await expect(items.nth(5)).toHaveAttribute("aria-current", "true");
    await page.locator(".pdf-layer-item.native").click();
    await page.locator('.pdf-text-box.ocr[data-block-index="4"]').click();
    await expect(notice).toBeInViewport({ ratio: 0.95 });
    await expect(input).toHaveValue("未提交的修改 LONGTAIL");
    await expect(submit).toBeEnabled();
    expect(
      (await hostCommands(page)).filter(
        (command) => command.action === "updateBlockText",
      ).length,
    ).toBe(before);
    await cancel.click();
    await expect(input).toHaveCount(0);
    await expect(page.getByText(/请先「提交校正」/)).toHaveCount(0);
    await items.nth(4).click();
    await expect(input).toHaveValue("数量 12 卷");
    expect(
      await page.evaluate(
        () => document.documentElement.scrollWidth > innerWidth,
      ),
    ).toBe(false);
  });
}
