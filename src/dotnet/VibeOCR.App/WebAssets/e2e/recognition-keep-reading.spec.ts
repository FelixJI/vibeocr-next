import { expect, test, type Page } from "@playwright/test";
import {
  deferCommand,
  expectCommand,
  mountHost,
  releaseCommand,
  sendState,
  snapshot,
} from "./workbench-host";

const original = "/structured.json";
const published = "/corrected.json";
const result = { url: "/result.txt", mediaType: "text/plain", byteLength: 8 };
const resource = (url: string) => ({
  url,
  mediaType: "application/json",
  byteLength: 8,
});
const state = {
  isBusy: false,
  statusCode: "recognition.completed",
  result,
  structuredResult: resource(original),
};
const lines = Array.from({ length: 1000 }, (_, index) => ({
  text: index === 499 || index === 500 ? "重复的行" : `第 ${index + 1} 行文本`,
  score: index === 839 ? 0.5 : 0.92,
  bbox: index === 500 ? null : [10, index * 20, 400, index * 20 + 15],
}));

function payload(values: typeof lines) {
  const raw = values.map((line) => line.text).join("\n");
  return [
    {
      type: "lines",
      schema_version: 1,
      lines: values,
      modes: { raw, line: raw },
    },
  ];
}

async function edit(
  page: Page,
  index: number,
  text: string,
  mode: "raw" | "line" = "raw",
  input = lines,
) {
  await page.route(original, (r) => r.fulfill({ json: payload(input) }));
  await page.route(result.url, (r) =>
    r.fulfill({
      contentType: "text/plain",
      body: input.map((l) => l.text).join("\n"),
    }),
  );
  await mountHost(page, { ...snapshot, features: { recognition: state } });
  const panel = page.getByRole("region", { name: "识别结果", exact: true });
  const layout = page.getByRole("combobox", { name: "排版模式" });
  if (mode === "line") await layout.selectOption("line");
  const target = panel.locator(`[data-line-index="${index}"]`);
  await target.click();
  const editor = page.getByRole("textbox", { name: `编辑第 ${index + 1} 行` });
  await expect(editor).toHaveValue(input[index]!.text);
  await editor.fill(text);
  const copy = page.getByRole("button", { name: "复制文本", exact: true });
  async function submit(blur = false) {
    if (blur) await copy.focus();
    else await editor.press("Control+Enter");
    await expectCommand(page, {
      scope: "recognition",
      action: "updateLine",
      arguments: {
        resourceUri: original,
        lineIndex: index,
        expectedOldText: input[index]!.text,
        newText: text,
      },
    });
  }
  async function publish({
    sameOrigin = true,
    delay,
  }: { sameOrigin?: boolean; delay?: Promise<void> } = {}) {
    const corrected = input.map((l, i) => (i === index ? { ...l, text } : l));
    await page.route(published, async (r) => {
      await delay;
      await r.fulfill({ json: payload(corrected) });
    });
    await sendState(page, "recognition", {
      ...state,
      structuredResult: resource(published),
      ...(sameOrigin ? { resultEditOrigin: original } : {}),
    });
  }
  return {
    submit,
    publish,
    target,
    editor,
    layout,
    copy,
    panel,
    scroller: panel.locator(".inline-result"),
  };
}

test.describe("同源校正后保持阅读连续性", () => {
  test.use({ viewport: { width: 1100, height: 740 } });
  for (const stateFirst of [false, true]) {
    test(`每行模式第 840 行变高，${stateFirst ? "新资源" : "回执"}先到，键盘直接继续核对`, async ({
      page,
    }) => {
      const text = "校正第八百四十行\n加高一行";
      const { submit, publish, target, editor, scroller } = await edit(
        page,
        839,
        text,
        "line",
      );
      await deferCommand(page, "updateLine");
      await submit();
      if (stateFirst) {
        await publish();
        await expect(target).toContainText(text);
        await expect(target).not.toBeFocused();
        await releaseCommand(page, true);
      } else {
        await releaseCommand(page, true);
        await expect(editor).toHaveCount(0);
        await publish();
      }
      await expect(target).toBeFocused();
      await expect(target).toBeInViewport({ ratio: 1 });
      expect(await scroller.evaluate((el) => el.scrollTop)).toBeGreaterThan(0);
      await page.keyboard.press("Enter");
      await expect(editor).toHaveValue(text);
      await page.keyboard.press("Escape");
      const commands = await page.evaluate(
        () => (window as TestWindow).__testHost.commands,
      );
      expect(commands.filter((c) => c.action === "updateLine")).toHaveLength(1);
    });
  }

  for (const mode of ["raw", "line"] as const) {
    test(`${mode} 排版按下标找回无框的重复行`, async ({ page }) => {
      const { submit, publish, target, editor, layout, panel } = await edit(
        page,
        500,
        "第五百零一行已校正",
        mode,
      );
      await submit();
      await publish();
      await expect(target).toBeFocused();
      await expect(target).toBeInViewport({ ratio: 1 });
      await expect(panel.locator('[data-line-index="499"]')).toContainText(
        "重复的行",
      );
      await expect(layout).toHaveValue(mode);
      await page.keyboard.press("Enter");
      await expect(editor).toHaveValue("第五百零一行已校正");
    });
  }

  for (const step of ["失焦保存", "新资源读取期间移焦", "点击下一行后移焦"]) {
    test(`${step}不打断用户复制`, async ({ page }) => {
      const { submit, publish, target, copy, panel } = await edit(
        page,
        839,
        "校正后",
      );
      const cross = step === "点击下一行后移焦";
      if (cross) {
        await panel.locator('[data-line-index="840"]').click();
        await expectCommand(page, {
          scope: "recognition",
          action: "updateLine",
          arguments: {
            resourceUri: original,
            lineIndex: 839,
            expectedOldText: lines[839]!.text,
            newText: "校正后",
          },
        });
      } else await submit(step === "失焦保存");
      let resolve!: () => void;
      const promise = new Promise<void>((done) => {
        resolve = done;
      });
      const reading = page.waitForRequest((r) => r.url().endsWith(published));
      await publish({ delay: promise });
      await reading;
      await expect(target).toHaveCount(0);
      if (step !== "失焦保存") await copy.focus();
      await expect(copy).toBeFocused();
      resolve();
      await expect(target).toHaveText("校正后");
      await expect(
        cross ? panel.locator('[data-line-index="840"]') : target,
      ).toBeInViewport({ ratio: 1 });
      await expect(copy).toBeFocused();
      await expect(panel.getByRole("textbox", { name: /编辑第/ })).toHaveCount(
        0,
      );
    });
  }

  for (const mode of ["raw", "line"] as const) {
    test(`${mode} 校正后继续阅读，已聚焦的复制按钮保持可见`, async ({
      page,
    }) => {
      const { submit, publish, target, copy, editor, panel, scroller } =
        await edit(page, 839, "金额 229.01", mode);
      await submit();
      await expect(editor).toHaveCount(0);
      await copy.focus();
      await publish();
      await expect(target).toContainText("金额 229.01");
      await expect(target).toBeInViewport({ ratio: 1 });
      await expect(copy).toBeFocused();
      await expect(copy).toBeInViewport({ ratio: 1 });
      expect(await scroller.evaluate((el) => el.scrollTop)).toBeGreaterThan(0);
      expect(
        await panel.locator(".panel-content").evaluate((el) => el.scrollTop),
      ).toBe(0);
    });
  }

  for (const blur of [true, false]) {
    test(`${blur ? "失焦" : "键盘"}保存被拒后保留草稿，不抢复制按钮的焦点`, async ({
      page,
    }) => {
      const { submit, editor, copy } = await edit(page, 500, "需核对的草稿");
      await deferCommand(page, "updateLine");
      await submit(blur);
      if (!blur) await copy.focus();
      await expect(copy).toBeFocused();
      await releaseCommand(page, false, "recognition.conflict");
      await expect(page.getByText(/保存失败/)).toBeVisible();
      await expect(editor).toHaveValue("需核对的草稿");
      await expect(copy).toBeFocused();
      await editor.focus();
      await editor.press("Control+Enter");
      await expect(editor).toHaveCount(0);
    });
  }

  for (const cross of [true, false]) {
    test(`${cross ? "点击下一行" : "键盘保存"}后移焦排版控件，控件短暂卸载不重启编辑`, async ({
      page,
    }) => {
      const { submit, editor, target, panel, layout, publish } = await edit(
        page,
        500,
        "原行校正",
      );
      if (cross) await panel.locator('[data-line-index="501"]').click();
      else await submit();
      await expect(editor).toHaveCount(0);
      await layout.focus();
      await expect(layout).toBeFocused();
      await publish();
      await expect(target).toHaveText("原行校正");
      await expect(
        cross ? panel.locator('[data-line-index="501"]') : target,
      ).toBeInViewport({ ratio: 1 });
      await expect(layout).toBeEnabled();
      await expect(target).not.toBeFocused();
      await expect(panel.getByRole("textbox", { name: /编辑第/ })).toHaveCount(
        0,
      );
    });
  }

  for (const late of [false, true]) {
    test(`失败资源重试${late ? "后才收到回执" : "前已收到回执"}，不重放定位或跨行编辑`, async ({
      page,
    }) => {
      const { target, panel, scroller, editor } = await edit(
        page,
        500,
        "原行校正",
      );
      if (late) await deferCommand(page, "updateLine");
      await panel.locator('[data-line-index="501"]').click();
      await expectCommand(page, {
        scope: "recognition",
        action: "updateLine",
        arguments: {
          resourceUri: original,
          lineIndex: 500,
          expectedOldText: lines[500]!.text,
          newText: "原行校正",
        },
      });
      if (!late) await expect(editor).toHaveCount(0);
      let failed = false;
      await page.route(published, (r) => {
        if (!failed) {
          failed = true;
          return r.fulfill({ status: 404 });
        }
        return r.fulfill({
          json: payload(
            lines.map((l, i) => (i === 500 ? { ...l, text: "原行校正" } : l)),
          ),
        });
      });
      await sendState(page, "recognition", {
        ...state,
        resultEditOrigin: original,
        structuredResult: resource(published),
      });
      await expect(page.getByText(/无法读取识别结果/)).toBeVisible();
      await panel.getByRole("button", { name: "重新读取" }).click();
      await expect(target).toHaveText("原行校正");
      if (late) await releaseCommand(page, true);
      await expect(
        page.getByRole("button", { name: "撤销", exact: true }),
      ).toBeEnabled();
      await expect(panel.getByRole("textbox", { name: /编辑第/ })).toHaveCount(
        0,
      );
      expect(await scroller.evaluate((el) => el.scrollTop)).toBe(0);
    });
  }
  for (const count of [2, 3]) {
    test(`新资源缺少${count === 2 ? "末" : "中间"}行时不再按旧下标编辑`, async ({
      page,
    }) => {
      const input = lines.slice(0, count);
      const text = "第一行校正";
      const { target, editor, panel, layout } = await edit(
        page,
        0,
        text,
        "raw",
        input,
      );
      await panel.locator('[data-line-index="1"]').click();
      await expect(editor).toHaveCount(0);
      const updated = input.map((line, i) =>
        i === 0 ? { ...line, text } : line,
      );
      async function show(url: string, rows: typeof lines) {
        await page.route(url, (r) => r.fulfill({ json: payload(rows) }));
        await sendState(page, "recognition", {
          ...state,
          resultEditOrigin: original,
          structuredResult: resource(url),
        });
        await expect(target).toContainText(rows[0]!.text);
        await expect(layout).toHaveValue("raw");
        await expect(
          panel.getByRole("textbox", { name: /编辑第/ }),
        ).toHaveCount(0);
      }
      await show(
        published,
        updated.filter((_, i) => i !== 1),
      );
      // 再发布完整资源。已失效的请求也不能在这里重新打开原下标。
      const restored = [
        { ...updated[0], text: text + "已同步" },
        ...updated.slice(1),
      ];
      await show("/complete.json", restored);
    });
  }

  test("同图重新识别不沿用旧行号", async ({ page }) => {
    const { submit, publish, scroller, target } = await edit(
      page,
      839,
      "新结果",
    );
    await submit();
    await publish({ sameOrigin: false });
    await expect(target).toHaveText("新结果");
    expect(await scroller.evaluate((el) => el.scrollTop)).toBe(0);
    await expect(target).not.toBeFocused();
    expect(await page.evaluate(() => document.activeElement?.tagName)).toBe(
      "BODY",
    );
  });

  test("原文中改成多行后无法映射时不猜行、不改排版", async ({ page }) => {
    const { submit, publish, scroller, target, panel, layout } = await edit(
      page,
      839,
      "A\nB",
    );
    await submit();
    await publish();
    await expect(panel.locator(".result-document")).toContainText("A\nB");
    await expect(target).toHaveCount(0);
    await expect(layout).toHaveValue("raw");
    expect(await scroller.evaluate((el) => el.scrollTop)).toBe(0);
    expect(await page.evaluate(() => document.activeElement?.tagName)).toBe(
      "BODY",
    );
  });

  test("窄屏短结果最后一行可继续校对", async ({ page }) => {
    await page.setViewportSize({ width: 480, height: 900 });
    const { submit, publish, editor, target } = await edit(
      page,
      4,
      "短结果校正",
      "line",
      lines.slice(0, 5),
    );
    await submit();
    await publish();
    await expect(target).toBeFocused();
    await expect(target).toBeInViewport({ ratio: 1 });
    await page.keyboard.press("Enter");
    await expect(editor).toHaveValue("短结果校正");
  });
});

type TestWindow = Window & {
  __testHost: { commands: { action: string }[] };
};
