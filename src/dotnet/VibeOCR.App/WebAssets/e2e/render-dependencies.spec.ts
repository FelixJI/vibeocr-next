import { expect, test, type Page } from "@playwright/test";
import { recordAnnotationUploads } from "./annotation-uploads";
import { clickToolbarAction } from "./toolSelection";
import { mountHost, snapshot } from "./workbench-host";

type Counts = {
  composite: number;
  sourceDraw: number;
  resultParse: number;
  fullSizeCopy: number;
  phases: Record<string, { count: number; totalMs: number }>;
};
type ProbeWindow = Window & {
  __renderCanary: Counts;
  __VIBEOCR_RENDER_WORK__: (phase: string, elapsedMs: number) => void;
  __testHost: { state(scope: string, state: unknown): void };
};

async function observeWork(page: Page) {
  await page.addInitScript(() => {
    const counts: Counts = {
      composite: 0,
      sourceDraw: 0,
      resultParse: 0,
      fullSizeCopy: 0,
      phases: {},
    };
    const observer = window as ProbeWindow;
    observer.__renderCanary = counts;
    observer.__VIBEOCR_RENDER_WORK__ = (phase, elapsedMs) => {
      const prior = counts.phases[phase] ?? { count: 0, totalMs: 0 };
      counts.phases[phase] = {
        count: prior.count + 1,
        totalMs: prior.totalMs + elapsedMs,
      };
    };
    const clear = CanvasRenderingContext2D.prototype.clearRect;
    CanvasRenderingContext2D.prototype.clearRect = function (...args) {
      if (this.canvas.getAttribute("aria-label") === "图片检查画布")
        counts.composite += 1;
      clear.apply(this, args);
    };
    const draw = CanvasRenderingContext2D.prototype.drawImage;
    CanvasRenderingContext2D.prototype.drawImage = function (
      ...args: unknown[]
    ) {
      if (
        args[0] instanceof HTMLImageElement &&
        args[0].src.endsWith("/canary-input.svg")
      )
        counts.sourceDraw += 1;
      const [source, sx, sy, sw, sh, dx, dy, dw, dh] = args;
      if (
        source instanceof HTMLCanvasElement &&
        sx === 0 &&
        sy === 0 &&
        sw === source.width &&
        sh === source.height &&
        dx === 0 &&
        dy === 0 &&
        dw === source.width &&
        dh === source.height &&
        dw === this.canvas.width &&
        dh === this.canvas.height
      )
        counts.fullSizeCopy += 1;
      Reflect.apply(draw, this, args);
    };
    const parse = JSON.parse;
    JSON.parse = (text, reviver) => {
      if (
        typeof text === "string" &&
        text.startsWith("[") &&
        text.includes("重复工作 Canary 甲")
      )
        counts.resultParse += 1;
      return parse(text, reviver);
    };
  });
  await page.route("**/canary-input.svg", (route) =>
    route.fulfill({
      contentType: "image/svg+xml",
      body: '<svg xmlns="http://www.w3.org/2000/svg" width="900" height="600"><rect width="450" height="600" fill="#12a150" fill-opacity="0.5"/></svg>',
    }),
  );
}

async function readCounts(page: Page): Promise<Counts> {
  return page.evaluate(async () => {
    await new Promise<void>((resolve) =>
      requestAnimationFrame(() => requestAnimationFrame(() => resolve())),
    );
    return { ...(window as ProbeWindow).__renderCanary };
  });
}

const input = {
  url: "/canary-input.svg",
  mediaType: "image/png",
  byteLength: 512,
};
const readingBaseline = process.env.VIBEOCR_RENDER_CANARY_BEFORE === "1";

async function mountEditor(page: Page) {
  await mountHost(page, {
    ...snapshot,
    route: "imageEdit",
    capabilities: ["recognition.annotation"],
    features: {
      imageEdit: { isBusy: false, statusCode: "recognition.completed", input },
    },
  });
  const canvas = page.getByLabel("图片检查画布");
  await expect(canvas).toHaveAttribute("data-frame-ready", "true");
}

test("unrelated wire scopes leave an unchanged editor canvas untouched", async ({
  page,
}, testInfo) => {
  await observeWork(page);
  await mountEditor(page);
  const before = await readCounts(page);
  for (const scope of ["batch", "diagnostics", "batch", "diagnostics"]) {
    await page.evaluate(
      ({ scope, json }) => {
        (window as ProbeWindow).__testHost.state(scope, JSON.parse(json));
      },
      {
        scope,
        json: JSON.stringify({
          isBusy: false,
          statusCode: "canary.changed",
          supervisorStatus: "连接失败",
        }),
      },
    );
    await readCounts(page);
  }
  const after = await readCounts(page);
  await expect(
    page.getByText("识别服务连接失败", { exact: true }),
  ).toBeVisible();
  await testInfo.attach("canvas-unrelated-scopes", {
    body: JSON.stringify({
      mode: readingBaseline ? "before" : "after",
      before,
      after,
    }),
    contentType: "application/json",
  });
  expect(before.sourceDraw).toBeGreaterThan(0);
  if (readingBaseline)
    expect(after.composite).toBeGreaterThan(before.composite);
  else expect(after).toEqual(before);
});

test("result hover retains line highlighting without reparsing unchanged content", async ({
  page,
}, testInfo) => {
  await observeWork(page);
  await page.route("**/canary-result.json", (route) =>
    route.fulfill({
      contentType: "application/json",
      body: JSON.stringify([
        { type: "formula", text: "x^2" },
        {
          type: "table",
          table: {
            schema_version: 1,
            row_count: 1,
            column_count: 1,
            cells: [
              { row: 0, column: 0, rowspan: 1, colspan: 1, text: "单元格" },
            ],
          },
        },
        {
          type: "lines",
          lines: [{ text: "重复工作 Canary 甲", score: 0.98 }],
          modes: { raw: "重复工作 Canary 甲", line: "重复工作 Canary 甲" },
        },
      ]),
    }),
  );
  await mountHost(page, {
    ...snapshot,
    features: {
      recognition: {
        isBusy: false,
        statusCode: "recognition.completed",
        input,
        structuredResult: {
          url: "/canary-result.json",
          mediaType: "application/json",
          byteLength: 1024,
        },
      },
    },
  });
  const line = page
    .locator(".result-raw-line")
    .filter({ hasText: "重复工作 Canary 甲" });
  await expect(line).toBeVisible();
  const before = await readCounts(page);
  for (let i = 0; i < 3; i += 1) {
    await line.hover();
    await expect(line).toHaveClass(/line-hovered/);
    await page.getByRole("button", { name: "复制 LaTeX" }).hover();
    await expect(line).not.toHaveClass(/line-hovered/);
  }
  const after = await readCounts(page);
  await testInfo.attach("structured-result-hover", {
    body: JSON.stringify({
      mode: readingBaseline ? "before" : "after",
      before,
      after,
    }),
    contentType: "application/json",
  });
  expect(before.resultParse).toBeGreaterThan(0);
  if (readingBaseline)
    expect(after.resultParse).toBeGreaterThan(before.resultParse);
  else {
    expect(after.resultParse).toEqual(before.resultParse);
    for (const phase of ["result.parse", "result.formula", "result.grid"]) {
      expect(before.phases[phase]?.count).toBeGreaterThan(0);
      expect(after.phases[phase]).toEqual(before.phases[phase]);
    }
  }
});

test("full-size PNG export preserves alpha while skipping the 1:1 copy", async ({
  page,
}, testInfo) => {
  await observeWork(page);
  const uploads = await recordAnnotationUploads(page, "imageEdit");
  await mountEditor(page);
  const before = await readCounts(page);
  await clickToolbarAction(page, "保存标注图");
  const upload = await uploads.submitted("saveAnnotatedImage");
  const after = await readCounts(page);
  const decoded = await page.evaluate(async (base64) => {
    const bytes = Uint8Array.from(atob(base64), (letter) =>
      letter.charCodeAt(0),
    );
    const image = await createImageBitmap(
      new Blob([bytes], { type: "image/png" }),
    );
    const canvas = document.createElement("canvas");
    canvas.width = image.width;
    canvas.height = image.height;
    const context = canvas.getContext("2d")!;
    context.drawImage(image, 0, 0);
    return {
      width: image.width,
      height: image.height,
      painted: Array.from(context.getImageData(100, 100, 1, 1).data),
      clear: Array.from(context.getImageData(800, 100, 1, 1).data),
    };
  }, upload.body.toString("base64"));
  await testInfo.attach("full-size-export", {
    body: JSON.stringify({
      mode: readingBaseline ? "before" : "after",
      before,
      after,
      decoded,
    }),
    contentType: "application/json",
  });
  expect(decoded).toMatchObject({
    width: 900,
    height: 600,
    clear: [0, 0, 0, 0],
  });
  expect(decoded.painted[3]).toBe(128);
  expect(decoded.painted[1]).toBeGreaterThan(150);
  expect(after.fullSizeCopy - before.fullSizeCopy).toBe(
    readingBaseline ? 1 : 0,
  );
  if (!readingBaseline)
    for (const phase of ["export.draw", "export.compose", "export.encode"])
      expect(after.phases[phase]?.count).toBe(1);
});
