import { expect, test } from "@playwright/test";
import {
  monitorEventLoopDelay,
  performance as nodePerformance,
  PerformanceObserver,
  type PerformanceEntry,
} from "node:perf_hooks";
import type { HostCommand } from "../src/bridge/client";
import {
  expectCommand,
  rejectNextCommand,
  mountHost,
  sendState,
  snapshot,
} from "./workbench-host";

for (const size of [
  { width: 600, height: 400 },
  { width: 640, height: 480 },
  { width: 1024, height: 600 },
  { width: 2560, height: 1440 },
]) {
  test(`all routes stay reachable at ${size.width}x${size.height}`, async ({
    page,
  }) => {
    await page.setViewportSize(size);
    const errors: string[] = [];
    page.on("pageerror", (error) => errors.push(error.message));
    await page.addInitScript(() => {
      const events: { type: string; label: string | null }[] = [];
      const timing = {
        startedAt: 0,
        headingAppearedAt: null as number | null,
        label: "",
      };
      const recordHeadingAppearance = () => {
        if (!timing.startedAt || timing.headingAppearedAt !== null) return;
        if (
          Array.from(document.querySelectorAll("h1")).some((heading) =>
            heading.textContent?.includes(timing.label),
          )
        )
          timing.headingAppearedAt = performance.now();
      };
      new MutationObserver(recordHeadingAppearance).observe(document, {
        childList: true,
        characterData: true,
        subtree: true,
      });
      Object.assign(window, {
        __navigationEvents: events,
        __navigationTiming: timing,
      });
      for (const type of ["pointerdown", "pointerup", "click"]) {
        document.addEventListener(
          type,
          (event) => {
            const link = (event.target as Element | null)?.closest(
              ".navigation-rail a",
            );
            if (!link) return;
            if (type === "click") {
              timing.startedAt = performance.now();
              timing.headingAppearedAt = null;
              timing.label = link.getAttribute("aria-label") ?? "";
              recordHeadingAppearance();
            }
            events.push({ type, label: link.getAttribute("aria-label") });
            if (events.length > 8) events.shift();
          },
          true,
        );
      }
    });
    await mountHost(page, {
      ...snapshot,
      capabilities: [...snapshot.capabilities, "settings.floatingToolbar"],
      features: {
        ...snapshot.features,
        settings: {
          floatingToolbar: {
            enabled: true,
            edge: "top",
            autoHide: true,
            visibility: "visible",
            lingerMs: 300,
            theme: "system",
          },
        },
      },
    });
    for (const [route, name] of [
      ["recognition", "单次识别"],
      ["batch", "批量识别"],
      ["imageConversion", "图像转换"],
      ["qrcode", "二维码与条码"],
      ["pdf", "PDF"],
      ["settings", "设置"],
      ["diagnostics", "关于与诊断"],
    ] as const) {
      const gcEvents: { startedAt: number; durationMs: number }[] = [];
      const recordGc = (entries: readonly PerformanceEntry[]) => {
        for (const entry of entries) {
          gcEvents.push({
            startedAt: entry.startTime,
            durationMs: entry.duration,
          });
          gcEvents.sort((left, right) => right.durationMs - left.durationMs);
          gcEvents.splice(8);
        }
      };
      const gcObserver = new PerformanceObserver((list) =>
        recordGc(list.getEntries()),
      );
      const loopDelay = monitorEventLoopDelay({ resolution: 20 });
      const nodeTiming = {
        navigationStartedAt: nodePerformance.now(),
        assertionStartedAt: null as number | null,
        assertionEndedAt: null as number | null,
      };
      gcObserver.observe({ entryTypes: ["gc"] });
      loopDelay.enable();
      try {
        await page.getByRole("link", { name, exact: true }).click();
        nodeTiming.assertionStartedAt = nodePerformance.now();
        try {
          await expect(
            page.getByRole("heading", { level: 1, name, exact: false }),
          ).toBeVisible();
        } finally {
          nodeTiming.assertionEndedAt = nodePerformance.now();
        }
      } catch (error) {
        recordGc(gcObserver.takeRecords());
        const nodeEvidence = {
          ...nodeTiming,
          observedAt: nodePerformance.now(),
          eventLoopDelayMaxMs: loopDelay.max / 1_000_000,
          gcEvents: gcEvents.slice(),
        };
        try {
          const evidence = await page.evaluate((expectedRoute) => {
            const host = window as Window & {
              __testHost: { commands: readonly HostCommand[] };
              __navigationTiming: {
                startedAt: number;
                headingAppearedAt: number | null;
                label: string;
              };
              __navigationEvents: readonly {
                type: string;
                label: string | null;
              }[];
            };
            return {
              hash: location.hash,
              expectedRoute,
              timing: {
                ...host.__navigationTiming,
                observedAt: performance.now(),
              },
              resources: performance
                .getEntriesByType("resource")
                .filter((entry) =>
                  /\/assets\/[^/]+\.js$/.test(new URL(entry.name).pathname),
                )
                .slice(-8)
                .map((entry) => ({
                  path: new URL(entry.name).pathname,
                  startedAt: entry.startTime,
                  completedAt: entry.startTime + entry.duration,
                })),
              headings: Array.from(document.querySelectorAll("h1"))
                .slice(0, 8)
                .map((heading) => {
                  const ancestors = [];
                  for (
                    let element: Element | null = heading;
                    element && ancestors.length < 12;
                    element = element.parentElement
                  ) {
                    const style = getComputedStyle(element);
                    ancestors.push({
                      tag: element.tagName,
                      display: style.display,
                      visibility: style.visibility,
                      ariaHidden: element.getAttribute("aria-hidden"),
                      inert: element.hasAttribute("inert"),
                    });
                  }
                  return { text: heading.textContent?.trim(), ancestors };
                }),
              currentLinks: Array.from(
                document.querySelectorAll(".navigation-rail a[aria-current]"),
              )
                .slice(0, 8)
                .map((link) => ({
                  label: link.getAttribute("aria-label"),
                  current: link.getAttribute("aria-current"),
                })),
              commands: host.__testHost.commands
                .filter(
                  (command) =>
                    command.scope === "shell" && command.action === "navigate",
                )
                .slice(-8),
              pointerEvents: host.__navigationEvents.slice(-8),
            };
          }, route);
          const headingRoles = await page
            .locator(".page-region")
            .ariaSnapshot({ timeout: 500 })
            .then((value) =>
              value
                .split("\n")
                .filter((line) => /^\s*- (heading|status|alert)\b/.test(line))
                .slice(0, 8)
                .join("\n"),
            )
            .catch(() => "角色快照不可用");
          console.error(
            "[navigation-failure]",
            JSON.stringify({
              ...evidence,
              nodeTiming: nodeEvidence,
              headingRoles,
            }),
          );
        } catch (diagnosticError) {
          console.error(
            "[navigation-failure] evidence unavailable:",
            String(diagnosticError),
          );
        }
        throw error;
      } finally {
        loopDelay.disable();
        gcObserver.disconnect();
      }
      expect(
        await page.evaluate(() => document.documentElement.scrollWidth),
      ).toBeLessThanOrEqual(size.width);
      const main = page.getByRole("main");
      expect(
        await main.evaluate(
          (element) => element.scrollWidth - element.clientWidth,
        ),
        name,
      ).toBeLessThanOrEqual(1);
      expect(
        await page
          .locator(".workspace")
          .evaluate((element) => element.getBoundingClientRect().width),
        name,
      ).toBeLessThanOrEqual(size.width);
      if (name === "设置") {
        for (const label of ["收起时间（毫秒）", "工具栏主题"]) {
          const control = page.getByLabel(label, { exact: true });
          await control.scrollIntoViewIfNeeded();
          await expect(control).toBeInViewport();
          await expect(control).toBeEnabled();
        }
        await page.screenshot({
          path: `test-results/toolbar-settings-${size.width}x${size.height}.png`,
          fullPage: true,
        });
      }
      const lastControl = main
        .locator("button:visible, input:visible, a:visible")
        .last();
      if (await lastControl.count()) {
        await lastControl.scrollIntoViewIfNeeded();
        await expect(lastControl).toBeInViewport();
      }
    }
    expect(errors).toEqual([]);
  });
}

test("recognition survives navigation and resize, then exposes result actions", async ({
  page,
}) => {
  await page.setViewportSize({ width: 800, height: 600 });
  await page.route("**/ocr-result.txt", (route) =>
    route.fulfill({ contentType: "text/plain", body: "端到端识别结果" }),
  );
  await mountHost(page, snapshot);
  await page.getByRole("button", { name: "选择图片", exact: true }).click();
  await expectCommand(page, {
    scope: "recognition",
    action: "selectImage",
    arguments: {},
  });
  await sendState(page, "recognition", {
    isBusy: true,
    statusCode: "recognition.running",
  });
  await expect(
    page.getByRole("button", { name: "取消", exact: true }),
  ).toBeEnabled();
  await page.getByRole("link", { name: "设置", exact: true }).click();
  await page.setViewportSize({ width: 1920, height: 1080 });
  await sendState(page, "recognition", {
    isBusy: false,
    statusCode: "recognition.completed",
    result: { url: "/ocr-result.txt", mediaType: "text/plain", byteLength: 24 },
  });
  await page.getByRole("link", { name: "单次识别", exact: true }).click();
  await expect(page.getByText("端到端识别结果", { exact: true })).toBeVisible();
  await page.setViewportSize({ width: 640, height: 480 });
  await page.getByRole("button", { name: "复制文本", exact: true }).click();
  await expectCommand(page, {
    scope: "recognition",
    action: "copy",
    arguments: { format: "plain" },
  });
  await page.getByRole("button", { name: "导出", exact: true }).click();
  await page.getByRole("menuitem", { name: "Word", exact: true }).click();
  await expectCommand(page, {
    scope: "recognition",
    action: "export",
    arguments: { format: "docx" },
  });
  await page.screenshot({
    path: "test-results/recognition-compact.png",
    fullPage: true,
  });
});

test("failed command can be retried and running recognition can be cancelled", async ({
  page,
}) => {
  await page.setViewportSize({ width: 640, height: 480 });
  await mountHost(page, snapshot);
  await rejectNextCommand(page);
  await page.getByRole("button", { name: "选择图片", exact: true }).click();
  await expect(page.getByRole("alert")).toBeVisible();
  await page.getByRole("button", { name: "选择图片", exact: true }).click();
  await expect(page.getByRole("alert")).toHaveCount(0);
  await sendState(page, "recognition", {
    isBusy: true,
    statusCode: "recognition.running",
  });
  await page.getByRole("button", { name: "取消", exact: true }).click();
  await expectCommand(page, {
    scope: "recognition",
    action: "cancel",
    arguments: {},
  });
  await sendState(page, "recognition", {
    isBusy: false,
    statusCode: "recognition.ready",
  });
  // 取消按任务状态呈现：无进行中任务时不常驻占位。
  await expect(
    page.getByRole("button", { name: "取消", exact: true }),
  ).toHaveCount(0);
  await expect(
    page.getByRole("button", { name: "选择图片", exact: true }),
  ).toBeEnabled();
});

test("PDF selection, delete and save remain clickable in a compact workspace", async ({
  page,
}) => {
  await page.setViewportSize({ width: 640, height: 480 });
  await mountHost(page, snapshot);
  await page.getByRole("link", { name: "PDF", exact: true }).click();
  const documentId = "abcdef0123456789abcdef0123456789";
  const pdf = {
    documentId,
    revision: 9,
    isBusy: false,
    statusCode: "pdf.open",
    pageCount: 2,
    selectedPage: 0,
    selectedPages: [0],
    windowStart: 0,
    pages: [
      { index: 0, statusCode: "pdf.page.done" },
      { index: 1, statusCode: "pdf.page.none" },
    ],
  };
  await sendState(page, "pdf", pdf);
  await page.getByRole("checkbox", { name: "选择第 2 页" }).click();
  await expectCommand(page, {
    scope: "pdf",
    action: "selectPage",
    arguments: { documentId, documentRevision: 9, page: 1, selected: true },
  });
  await sendState(page, "pdf", { ...pdf, selectedPages: [0, 1] });
  await expect(
    page.getByRole("checkbox", { name: "选择第 2 页" }),
  ).toBeChecked();
  await page.getByRole("checkbox", { name: "选择第 1 页" }).click();
  await expectCommand(page, {
    scope: "pdf",
    action: "selectPage",
    arguments: { documentId, documentRevision: 9, page: 0, selected: false },
  });
  await sendState(page, "pdf", { ...pdf, selectedPage: 1, selectedPages: [1] });
  await page.getByRole("button", { name: "删除选中页" }).click();
  await expectCommand(page, {
    scope: "pdf",
    action: "deletePages",
    arguments: { documentId, documentRevision: 9 },
  });
  await sendState(page, "pdf", {
    ...pdf,
    pageCount: 1,
    selectedPages: [0],
    pages: [pdf.pages[0]],
  });
  await expect(page.getByRole("checkbox", { name: "选择第 2 页" })).toHaveCount(
    0,
  );
  await page.getByRole("button", { name: "保存", exact: true }).click();
  await expectCommand(page, {
    scope: "pdf",
    action: "save",
    arguments: { documentId, documentRevision: 9 },
  });
  expect(
    await page
      .getByRole("main")
      .evaluate((element) => element.scrollWidth - element.clientWidth),
  ).toBeLessThanOrEqual(1);
  await sendState(page, "pdf", {
    ...pdf,
    pageCount: 1,
    selectedPage: 0,
    selectedPages: [0],
    pages: [pdf.pages[0]],
    isBusy: true,
    phase: "write",
    progressCurrent: 1,
    progressTotal: 4,
  });
  await page
    .getByRole("button", { name: "取消 PDF 操作", exact: true })
    .click();
  await expectCommand(page, {
    scope: "pdf",
    action: "cancel",
    arguments: { documentId, documentRevision: 9 },
  });
  expect(
    await page
      .getByRole("main")
      .evaluate((element) => element.scrollWidth - element.clientWidth),
  ).toBeLessThanOrEqual(1);
  await page.screenshot({
    path: "test-results/pdf-compact.png",
    fullPage: true,
  });
});
