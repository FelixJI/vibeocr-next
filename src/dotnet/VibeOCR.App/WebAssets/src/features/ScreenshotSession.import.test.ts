import { describe, expect, it } from "vitest";

import { imageEditImport } from "./ScreenshotSession";

const IMAGE = {
  kind: "image",
  assetId: "asset-1",
  resourceUri: "https://app.vibeocr/__resource/import-image",
  byteLength: 16,
  pixelWidth: 4,
  pixelHeight: 4,
} as const;
const TEXT = {
  kind: "text",
  assetId: "asset-2",
  resourceUri: "https://app.vibeocr/__resource/import-text",
  byteLength: 12,
  textLength: 4,
  textLines: 1,
} as const;

function envelope(items: unknown, extra: Record<string, unknown> = {}) {
  return {
    requestId: "req-1",
    sessionId: "session-a",
    revision: 2,
    items,
    ...extra,
  };
}

describe("imageEditImport whole-batch handoff", () => {
  it("hands off a fully valid batch unchanged", () => {
    expect(imageEditImport(envelope([IMAGE, TEXT]))).toEqual({
      requestId: "req-1",
      sessionId: "session-a",
      revision: 2,
      items: [IMAGE, TEXT],
    });
  });

  it.each([
    [
      "a foreign resource uri",
      { ...TEXT, resourceUri: "file:///C:/Windows/win.ini" },
    ],
    ["an empty asset id", { ...TEXT, assetId: "" }],
    ["an unknown kind", { ...TEXT, kind: "video" }],
    ["a non-finite byte length", { ...TEXT, byteLength: Number.NaN }],
    ["a null item", null],
  ])("rejects the whole locatable batch when one item is %s", (_, bad) => {
    // 部分批次 + 全量 ack 会让被过滤项目的宿主资源在 ack 后永远无人回收。
    expect(imageEditImport(envelope([IMAGE, bad]))).toEqual({
      requestId: "req-1",
      sessionId: "session-a",
      revision: 2,
      rejected: "malformed",
    });
  });

  it.each([
    ["an empty item list", []],
    ["a non-array item list", "image"],
    ["more items than the host quota", Array.from({ length: 17 }, () => IMAGE)],
  ])(
    "rejects a locatable batch with %s instead of leaving it unconfirmed",
    (_, items) => {
      expect(imageEditImport(envelope(items))).toEqual({
        requestId: "req-1",
        sessionId: "session-a",
        revision: 2,
        rejected: "malformed",
      });
    },
  );

  it.each([
    ["no request id", { requestId: "" }],
    ["no session id", { sessionId: undefined }],
    ["a fractional revision", { revision: 1.5 }],
    ["a negative revision", { revision: -1 }],
  ])(
    "ignores an envelope with %s because the host cannot be answered",
    (_, extra) => {
      expect(imageEditImport(envelope([IMAGE], extra))).toBeUndefined();
      expect(imageEditImport(null)).toBeUndefined();
    },
  );
});
