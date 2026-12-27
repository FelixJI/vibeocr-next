import { expect, test } from "@playwright/test";
import {
  deferCommand,
  expectCommand,
  mountHost,
  readCommands,
  releaseCommand,
  sendState,
  snapshot,
} from "./workbench-host";

const documentId = "abcdef0123456789abcdef0123456789";
const selection = {
  documentId,
  sessionId: "manual",
  documents: [{ documentId, name: "检查手册.pdf" }],
  revision: 8,
  isModified: true,
  pageCount: 129,
  windowStart: 64,
  selectedPage: 64,
  selectedPages: [0, 59, 60, 61, 128],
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
  canCopyExport: true,
  canExportPages: true,
};

test("narrow PDF overview confirms exact page numbers and keeps the existing batch separate", async ({
  page,
}) => {
  await page.setViewportSize({ width: 640, height: 560 });
  const pdf = {
    ...selection,
    exportItems: [
      { documentId, name: "检查手册.pdf", revision: 7, status: "failed" },
    ],
  };
  await mountHost(page, { ...snapshot, route: "pdf", features: { pdf } });
  const open = page.getByRole("button", { name: "导出勾选页" });
  await open.press("Enter");
  const confirm = page.getByRole("button", { name: "选择目录并导出 5 页" });
  await expect(page.getByText("第 1、60–62、129 页")).toBeVisible();
  await expect(confirm).toBeInViewport({ ratio: 1 });
  await confirm.press("Escape");
  await expect(confirm).not.toBeVisible();
  expect(
    (await readCommands(page)).filter((c) => c.action === "exportPages"),
  ).toHaveLength(0);
  await deferCommand(page, "exportPages");
  await open.click();
  await confirm.click();
  await expectCommand(page, {
    scope: "pdf",
    action: "exportPages",
    arguments: {
      documentId,
      documentRevision: 8,
      pages: selection.selectedPages,
    },
  });
  await expect(
    page.getByRole("button", { name: "正在等待确认…" }),
  ).toBeDisabled();
  await releaseCommand(page);
  await sendState(page, "pdf", { ...pdf, exportingPages: true, isBusy: true });
  await expect(open).toBeDisabled();
  const retry = page.getByRole("button", { name: "重试未完成项" });
  await expect(retry).toBeDisabled();
  await sendState(page, "pdf", {
    ...pdf,
    pageCopyNotice: "已导出 5 页到 检查手册_选页_1.pdf",
  });
  await expect(
    page.getByText("已导出 5 页到 检查手册_选页_1.pdf"),
  ).toBeVisible();
  await expect(retry).toBeEnabled();
  expect(
    (await readCommands(page)).filter((c) =>
      ["exportPages", "exportDocuments", "save", "saveAs"].includes(c.action),
    ),
  ).toHaveLength(1);
});

test("selection changed while confirming invalidates the old pages and late rejection", async ({
  page,
}) => {
  await mountHost(page, {
    ...snapshot,
    route: "pdf",
    features: { pdf: selection },
  });
  const open = page.getByRole("button", { name: "导出勾选页" });
  await open.click();
  await deferCommand(page, "exportPages");
  await page.getByRole("button", { name: "选择目录并导出 5 页" }).click();
  await expectCommand(page, {
    scope: "pdf",
    action: "exportPages",
    arguments: {
      documentId,
      documentRevision: 8,
      pages: selection.selectedPages,
    },
  });
  await sendState(page, "pdf", {
    ...selection,
    selectedPages: [2, 3, 4, 5, 6],
  });
  await expect(page.getByText("第 1、60–62、129 页")).not.toBeVisible();
  await open.click();
  await expect(page.getByText("第 3–7 页")).toBeVisible();
  await releaseCommand(page, false);
  await expect(page.getByText(/未提交导出/)).not.toBeVisible();
  await sendState(page, "pdf", { ...selection, canExportPages: false });
  await expect(open).not.toBeVisible();
  expect(
    (await readCommands(page)).filter((c) => c.action === "exportPages"),
  ).toHaveLength(1);
});
