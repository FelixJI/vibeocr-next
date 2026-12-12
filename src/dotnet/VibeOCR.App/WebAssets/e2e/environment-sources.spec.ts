import { expect, test } from "@playwright/test";
import { expectCommand, mountHost, snapshot } from "./workbench-host";

test("device setting uses the committed host value and keeps model sources independent", async ({
  page,
}) => {
  await mountHost(page, {
    ...snapshot,
    route: "settings",
    capabilities: [
      "settings.selection",
      "settings.recognition-device",
      "runtime.refresh",
    ],
    features: {
      settings: {
        recognitionDevice: "cpu",
        sources: [
          {
            kind: "paddleocr_model_registry",
            id: "paddleocr-modelscope",
            displayName: "ModelScope",
            selected: true,
          },
          {
            kind: "paddleocr_model_registry",
            id: "paddleocr-bos",
            displayName: "百度 BOS",
            selected: false,
          },
          {
            kind: "paddleocr_model_registry",
            id: "paddleocr-huggingface",
            displayName: "Hugging Face",
            selected: false,
          },
          {
            kind: "mineru_model_registry",
            id: "mineru-modelscope",
            displayName: "ModelScope",
            selected: true,
          },
        ],
      },
    },
  });
  await expect(page.getByLabel("计算设备")).toHaveValue("cpu");
  await page.getByLabel("计算设备").selectOption("directml");
  await expectCommand(page, {
    scope: "settings",
    action: "setRecognitionDevice",
    arguments: { device: "directml" },
  });
  const paddle = page.getByLabel("PaddleOCR 模型来源");
  await expect(paddle).toHaveValue("paddleocr-modelscope");
  await expect(paddle.locator('option[value="paddleocr-bos"]')).toBeDisabled();
  await paddle.selectOption("paddleocr-huggingface");
  await expectCommand(page, {
    scope: "settings",
    action: "setSource",
    arguments: {
      kind: "paddleocr_model_registry",
      sourceId: "paddleocr-huggingface",
    },
  });
  await expect(page.getByLabel("MinerU 模型来源")).toHaveValue(
    "mineru-modelscope",
  );
  await expect(page.getByRole("button", { name: "查看环境清单" })).toHaveCount(
    0,
  );
});

test("a saved BOS selection remains visible until the user switches source", async ({
  page,
}) => {
  await mountHost(page, {
    ...snapshot,
    route: "settings",
    capabilities: ["settings.selection"],
    features: {
      settings: {
        sources: [
          {
            kind: "paddleocr_model_registry",
            id: "paddleocr-bos",
            displayName: "百度 BOS",
            selected: true,
          },
          {
            kind: "paddleocr_model_registry",
            id: "paddleocr-modelscope",
            displayName: "ModelScope",
            selected: false,
          },
        ],
      },
    },
  });
  const paddle = page.getByLabel("PaddleOCR 模型来源");
  await expect(paddle).toHaveValue("paddleocr-bos");
  await expect(paddle.locator("option:checked")).toContainText("不支持");
  await paddle.selectOption("paddleocr-modelscope");
  await expectCommand(page, {
    scope: "settings",
    action: "setSource",
    arguments: {
      kind: "paddleocr_model_registry",
      sourceId: "paddleocr-modelscope",
    },
  });
});
