import { readyImageRecognitionModes } from "./workbench-host";
import { expect, test, type Locator, type Page } from "@playwright/test";

import {
  expectCommand,
  mountHost,
  snapshot,
  sendState,
} from "./workbench-host";
import {
  activateToolbarTool,
  clickToolbarAction,
  clickToolbarControl,
} from "./toolSelection";
import { recordAnnotationUploads } from "./annotation-uploads";

interface DecodedImage {
  width: number;
  height: number;
  pixels: number[];
}

/** 在页面内用真实浏览器解码器展开上传的编码字节，供像素断言使用。 */
async function decodeUpload(
  page: Page,
  body: Buffer,
  mediaType: string,
): Promise<DecodedImage> {
  return page.evaluate(
    async ({ base64, mediaType }) => {
      const binary = atob(base64);
      const bytes = new Uint8Array(binary.length);
      for (let index = 0; index < binary.length; index += 1) {
        bytes[index] = binary.charCodeAt(index);
      }
      const bitmap = await createImageBitmap(
        new Blob([bytes], { type: mediaType }),
      );
      const canvas = document.createElement("canvas");
      canvas.width = bitmap.width;
      canvas.height = bitmap.height;
      const context = canvas.getContext("2d");
      if (!context) throw new Error("2d context unavailable");
      context.drawImage(bitmap, 0, 0);
      const data = context.getImageData(0, 0, canvas.width, canvas.height).data;
      return {
        width: bitmap.width,
        height: bitmap.height,
        pixels: Array.from(data),
      };
    },
    { base64: body.toString("base64"), mediaType },
  );
}

function pixelAt(
  image: DecodedImage,
  x: number,
  y: number,
): [number, number, number] {
  const offset = (y * image.width + x) * 4;
  return [
    image.pixels[offset] ?? -1,
    image.pixels[offset + 1] ?? -1,
    image.pixels[offset + 2] ?? -1,
  ];
}

/** 把 160×80 原图坐标换算为页面 client 坐标（画布 900×600 内等比居中）。 */
async function naturalToClient(
  canvas: Locator,
  x: number,
  y: number,
): Promise<{ x: number; y: number }> {
  const box = await canvas.boundingBox();
  if (!box) throw new Error("canvas is not laid out");
  const scale = Math.min(900 / 160, 600 / 80);
  // 画布内部坐标（900×600 参考系）→ client 坐标按布局盒等比换算。
  const innerX = x * scale;
  const innerY = (600 - 80 * scale) / 2 + y * scale;
  return {
    x: box.x + (innerX / 900) * box.width,
    y: box.y + (innerY / 600) * box.height,
  };
}

const SOURCE_SVG = `<svg xmlns="http://www.w3.org/2000/svg" width="160" height="80">
  <rect width="160" height="80" fill="#ffffff"/>
  <rect x="0" y="0" width="80" height="80" fill="#101010"/>
  <rect x="100" y="20" width="40" height="40" fill="#e02020"/>
  <text x="12" y="46" font-family="Arial" font-size="14" fill="#eeeeee">机密123</text>
  <text x="104" y="14" font-family="Arial" font-size="10" fill="#202020">A1</text>
</svg>`;

test("恢复同一张图后仍可粘贴画布上的屏蔽框，换图后不可粘贴", async ({
  page,
}) => {
  await page.setViewportSize({ width: 1280, height: 900 });
  await page.route("**/exclusion-*.svg", (route) =>
    route.fulfill({
      contentType: "image/svg+xml",
      body: SOURCE_SVG,
    }),
  );
  await page.route("**/exclusion-result.txt", (route) =>
    route.fulfill({
      contentType: "text/plain",
      body: "A1",
    }),
  );
  const input = {
    url: "/exclusion-before.svg",
    mediaType: "image/png",
    byteLength: 4096,
  };
  const state = {
    isBusy: false,
    statusCode: "recognition.completed",
    recognitionModes: readyImageRecognitionModes,
    input,
    result: {
      url: "/exclusion-result.txt",
      mediaType: "text/plain",
      byteLength: 2,
    },
    screenshotSession: {
      sessionId: "paste-after-restore",
      revision: 0,
      excludeBoxes: [{ x: 100, y: 100, width: 220, height: 230 }],
    },
  };
  await mountHost(page, {
    ...snapshot,
    capabilities: [
      "recognition.results",
      "recognition.annotation",
      "recognition.screenshotSession",
      "recognition.renewResult",
    ],
    features: { recognition: state },
  });
  const canvas = page.getByLabel("图片检查画布");
  const edit = async () => {
    await page.getByRole("button", { name: "编辑图片", exact: true }).click();
    await expect(canvas).toBeVisible();
    await clickToolbarControl(page, "选择");
    await expect(page.getByText(/原图 160×80/)).toBeAttached();
    await canvas.focus();
  };
  await edit();
  await canvas.press("Control+a");
  await canvas.press("Control+c");
  await expect(page.getByText(/已复制 1 个对象到编辑器剪贴板/)).toBeAttached();
  await page.getByRole("button", { name: "恢复校对", exact: true }).click();
  await expectCommand(page, {
    scope: "recognition",
    action: "renewResult",
    arguments: { resourceUri: state.result.url },
  });
  await sendState(page, "recognition", {
    ...state,
    input: { ...input, url: "/exclusion-after.svg", displayKey: input.url },
  });
  await edit();
  await canvas.press("Control+v");
  await expect(page.getByText(/已粘贴 1 个对象副本/)).toBeAttached();
  await canvas.press("Control+a");
  await canvas.press("Control+c");
  await expect(page.getByText(/已复制 2 个对象到编辑器剪贴板/)).toBeAttached();
  await sendState(page, "recognition", {
    ...state,
    input: { ...input, url: "/exclusion-another.svg" },
  });
  await edit();
  await canvas.press("Control+v");
  await canvas.press("Control+a");
  await canvas.press("Control+c");
  await expect(page.getByText(/已复制 1 个对象到编辑器剪贴板/)).toBeAttached();
});

test("exclusion regions bake opaque white pixels into the recognition upload only", async ({
  page,
}) => {
  await page.setViewportSize({ width: 1280, height: 900 });
  const uploads = await recordAnnotationUploads(page);
  await page.route("**/recognition-exclusion-source.svg", (route) =>
    route.fulfill({
      status: 200,
      contentType: "image/svg+xml",
      body: SOURCE_SVG,
    }),
  );
  await mountHost(page, {
    ...snapshot,
    capabilities: [
      "recognition.file",
      "recognition.clipboard",
      "recognition.results",
      "recognition.annotation",
      "recognition.screenshotSession",
    ],
    features: {
      recognition: {
        recognitionModes: readyImageRecognitionModes,
        isBusy: false,
        statusCode: "recognition.session",
        input: {
          url: "/recognition-exclusion-source.svg",
          mediaType: "image/png",
          byteLength: 4096,
        },
        screenshotSession: {
          sessionId: "exclusion-e2e",
          revision: 0,
          textSelectionRequested: false,
          sceneEditing: false,
        },
      },
    },
  });

  await page.getByRole("button", { name: "编辑图片", exact: true }).click();
  const canvas = page.locator('canvas[aria-label="图片检查画布"]');
  await expect(canvas).toBeVisible();
  // 图像信息收进“使用帮助与图像信息”：展开后断言尺寸。
  await page.getByText("使用帮助与图像信息").click();
  await expect(page.getByText(/原图 160×80/)).toBeVisible();
  // 固定自动准备先完成，再验证显式识别/保存各自的上传。
  const initialText = await uploads.forRevision(
    "prepareScreenshotTextLayer",
    0,
  );
  expect(initialText.command.arguments).toEqual({
    resourceUri: initialText.resourceUri,
    sessionId: "exclusion-e2e",
    revision: 0,
  });
  await uploads.waitForDiscard(initialText.resourceUri);

  // 先编辑后识别入口：识别面专用 recognition 命令（宿主在 recognition
  // scope 创建同一会话/修订），不再借用 imageEdit scope；直接识别入口
  // 不变。入口收在图片面板的“编辑导入”菜单里，展开后触发。
  await page.getByRole("button", { name: "编辑导入" }).click();
  await page.getByRole("menuitem", { name: "选图编辑" }).click();
  await expectCommand(page, {
    scope: "recognition",
    action: "openImageForEdit",
    arguments: {},
  });
  await page.getByRole("button", { name: "编辑导入" }).click();
  await page.getByRole("menuitem", { name: "粘贴编辑" }).click();
  await expectCommand(page, {
    scope: "recognition",
    action: "pasteImageForEdit",
    arguments: {},
  });

  // 框选左半（敏感文字区）为排除区。
  await activateToolbarTool(page, "屏蔽");
  await canvas.scrollIntoViewIfNeeded();
  const start = await naturalToClient(canvas, 0, 0);
  const end = await naturalToClient(canvas, 80, 80);
  await page.mouse.move(start.x, start.y);
  await page.mouse.down();
  await page.mouse.move(end.x, end.y, { steps: 6 });
  await page.mouse.up();
  await expectCommand(page, {
    scope: "recognition",
    action: "notifyScreenshotRevision",
    arguments: { sessionId: "exclusion-e2e", revision: 1 },
  });

  // 屏蔽副本入口出现；掩膜/普通像素正确性由下方识别输入与两份保存
  // 副本的上传字节断言（不再依赖已移除的常驻预览图）。
  await page.getByRole("button", { name: "输出操作", exact: true }).click();
  await expect(
    page.getByRole("menuitem", { name: "保存屏蔽副本", exact: true }),
  ).toBeVisible();
  await page.keyboard.press("Escape");
  // 默认文字层也遵守屏蔽语义，且完成租约释放后再做显式操作。
  const maskedText = await uploads.forRevision("prepareScreenshotTextLayer", 1);
  await uploads.waitForDiscard(maskedText.resourceUri);
  const textInput = await decodeUpload(
    page,
    maskedText.body,
    maskedText.contentType,
  );
  expect(pixelAt(textInput, 40, 40)).toEqual([255, 255, 255]);
  expect(textInput.pixels[(40 * textInput.width + 40) * 4 + 3]).toBe(255);
  expect(pixelAt(textInput, 120, 40)).toEqual([224, 32, 32]);

  // 识别当前图：上传的是未烘焙遮罩的普通最终像素；白色遮罩 OCR 输入
  // 由宿主按 excludeBoxes 生成（C# 单测覆盖），不在上传副本里烧白。
  await page.getByRole("button", { name: "识别文字" }).click();
  const recognized = await uploads.submitted("recognizeScreenshotImage");
  expect(recognized.contentType).toBe("image/png");
  const recognitionInput = await decodeUpload(
    page,
    recognized.body,
    "image/png",
  );
  expect(recognitionInput.width).toBe(160);
  expect(recognitionInput.height).toBe(80);
  // 屏蔽区在普通上传中保持原像素（与普通保存一致）。
  expect(pixelAt(recognitionInput, 40, 40)).toEqual([16, 16, 16]);
  expect(pixelAt(recognitionInput, 79, 79)).toEqual([16, 16, 16]);
  // 屏蔽区之外不发生非预期变更：红块与右半白底保持。
  expect(pixelAt(recognitionInput, 120, 40)).toEqual([224, 32, 32]);
  expect(pixelAt(recognitionInput, 150, 70)).toEqual([255, 255, 255]);
  // 命令携带归一化排除框：宿主自行生成遮罩 OCR 输入，上传保持普通像素。
  await expect
    .poll(() =>
      page.evaluate(() =>
        (
          window as unknown as {
            __testHost: {
              commands: {
                scope: string;
                action: string;
                arguments: Record<string, unknown>;
              }[];
            };
          }
        ).__testHost.commands.filter(
          (command) => command.action === "recognizeScreenshotImage",
        ),
      ),
    )
    .toEqual([
      {
        scope: "recognition",
        action: "recognizeScreenshotImage",
        arguments: expect.objectContaining({
          modeId: "paddle_text",
          resourceUri: recognized.resourceUri,
          sessionId: "exclusion-e2e",
          revision: 1,
          excludeBoxes: [expect.any(Object)],
        }),
      },
    ]);
  await expect(page.getByText(/已提交识别当前图（image\/png/)).toBeVisible();

  // 普通保存：原图像素保留，屏蔽区不写入。
  await clickToolbarAction(page, "保存标注图");
  const saved = await uploads.submitted("saveScreenshotImage");
  const normalSave = await decodeUpload(page, saved.body, "image/png");
  expect(pixelAt(normalSave, 40, 40)).toEqual([16, 16, 16]);
  expect(pixelAt(normalSave, 120, 40)).toEqual([224, 32, 32]);

  // 显式屏蔽副本导出：真实白色像素，与识别输入一致。
  await clickToolbarAction(page, "保存屏蔽副本");
  const masked = await uploads.submitted("saveScreenshotImage", 1);
  const maskedSave = await decodeUpload(page, masked.body, "image/png");
  expect(pixelAt(maskedSave, 40, 40)).toEqual([255, 255, 255]);
  expect(maskedSave.pixels[(40 * maskedSave.width + 40) * 4 + 3]).toBe(255);
  expect(pixelAt(maskedSave, 120, 40)).toEqual([224, 32, 32]);

  // 补第二个排除区覆盖剩余区域：整图被屏蔽时拒绝识别且不产生新上传。
  await canvas.scrollIntoViewIfNeeded();
  const rest = await naturalToClient(canvas, 80, 0);
  const restEnd = await naturalToClient(canvas, 160, 80);
  await page.mouse.move(rest.x, rest.y);
  await page.mouse.down();
  await page.mouse.move(restEnd.x, restEnd.y, { steps: 6 });
  await page.mouse.up();
  await expectCommand(page, {
    scope: "recognition",
    action: "notifyScreenshotRevision",
    arguments: { sessionId: "exclusion-e2e", revision: 2 },
  });
  // 等自动准备的整图屏蔽终态：前面所有上传/DELETE 已完成，无在途请求混入。
  await expect(
    page.getByText(
      "整张图都在屏蔽区内：没有可取文字，已取消文字层准备；可撤销后重试。",
    ),
  ).toBeVisible();
  expect(
    new Set(
      (await uploads.commands("prepareScreenshotTextLayer")).map(
        (command) => command.arguments.revision,
      ),
    ),
  ).toEqual(new Set([0, 1]));
  const beforeRefusedRecognition = uploads.count();
  await page.getByRole("button", { name: "识别文字" }).click();
  await expect(
    page.getByText(
      "整张图都在屏蔽区内：没有可识别内容，已取消本次识别；原图与屏蔽区保持不变，可撤销后重试。",
    ),
  ).toBeVisible();
  expect(uploads.count()).toBe(beforeRefusedRecognition);
  expect(await uploads.commands("recognizeScreenshotImage")).toHaveLength(1);

  // 撤销第二个排除区后可再次识别（新修订）。
  await page.getByRole("button", { name: "撤销" }).click();
  await expectCommand(page, {
    scope: "recognition",
    action: "notifyScreenshotRevision",
    arguments: { sessionId: "exclusion-e2e", revision: 3 },
  });
  const restoredText = await uploads.forRevision(
    "prepareScreenshotTextLayer",
    3,
  );
  await uploads.waitForDiscard(restoredText.resourceUri);
  await page.getByRole("button", { name: "识别文字" }).click();
  const retried = await uploads.submitted("recognizeScreenshotImage", 1);
  expect(retried.command.arguments.revision).toBe(3);
  const retryInput = await decodeUpload(page, retried.body, "image/png");
  expect(pixelAt(retryInput, 120, 40)).toEqual([224, 32, 32]);
  expect(
    new Set(
      (await uploads.commands("prepareScreenshotTextLayer")).map(
        (command) => command.arguments.revision,
      ),
    ),
  ).toEqual(new Set([0, 1, 3]));
});
