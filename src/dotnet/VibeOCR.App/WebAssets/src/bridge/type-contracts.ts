import type { PdfBoundAction } from "../app/actions";
import type { AppAction } from "../app/types";
import type { AppRoute, BridgeEnvelope } from "./client";

// tsc 编译期契约：放宽桥接版本、路由或动作类型会使反例约束失败。
type Assert<T extends true> = T;
export type ValidVersion = Assert<
  2 extends BridgeEnvelope["version"] ? true : false
>;
export type InvalidVersion = Assert<
  1 extends BridgeEnvelope["version"] ? false : true
>;
export type ValidRoute = Assert<"settings" extends AppRoute ? true : false>;
export type InvalidRoute = Assert<"admin" extends AppRoute ? false : true>;
export type ValidAction = Assert<
  "recognition.copy" extends AppAction["type"] ? true : false
>;
export type InvalidAction = Assert<
  "recognition.deleteAll" extends AppAction["type"] ? false : true
>;

export function checkActionArguments(run: (action: AppAction) => void): void {
  run({ type: "qrcode.generate", text: "hello" });
  run({
    type: "qrcode.generate",
    text: "hello",
    format: "qrcode",
    captionMode: "off",
    captionText: "",
  });
  run({
    type: "settings.setMineruConnection",
    mode: "remote",
    apiUrl: "https://example.com",
  });
  run({
    type: "settings.setMineruConnection",
    mode: "remote",
    apiUrl: "https://example.com",
    apiKey: "",
  });
  run({ type: "settings.setFloatingToolbarPreferences", theme: "light" });
  run({ type: "pdf.rotate" });
  run({ type: "pdf.rotate", degrees: 90, range: "all" });

  // @ts-expect-error text is required
  run({ type: "qrcode.generate" });
  // @ts-expect-error caption options must be supplied as a group
  run({ type: "qrcode.generate", text: "hello", format: "qrcode" });
  // @ts-expect-error remote mode requires apiUrl
  run({ type: "settings.setMineruConnection", mode: "remote" });
  // @ts-expect-error local mode accepts only mode
  run({ type: "settings.setMineruConnection", mode: "local", apiKey: "" });
  // @ts-expect-error the enabled flag is boolean
  run({ type: "settings.setStartup", enabled: "true" });
  run({
    type: "settings.setFloatingToolbarPreferences",
    lingerMs: 500,
    // @ts-expect-error the preference name is peekPixels
    peekPixel: 2,
  });
  // @ts-expect-error refresh has no arguments
  run({ type: "diagnostics.refresh", force: true });
  // @ts-expect-error pin editing has no recognition command
  run({ type: "pinEdit.recognizeScreenshotImage" });
  // @ts-expect-error range requires degrees
  run({ type: "pdf.rotate", range: "all" });
}

export function checkPdfDocumentBinding(
  run: (action: PdfBoundAction) => void,
): void {
  run({ type: "pdf.save", documentId: "active", documentRevision: 8 });
  run({
    type: "pdf.activateDocument",
    documentId: "target",
    documentRevision: 8,
  });
  // @ts-expect-error a document command needs its revision
  run({ type: "pdf.save", documentId: "active" });
  // @ts-expect-error a misspelled revision field cannot replace documentRevision
  run({ type: "pdf.save", documentId: "active", documentRevsion: 8 });
  // @ts-expect-error documentRevision must be numeric
  run({ type: "pdf.save", documentId: "active", documentRevision: "8" });
  // @ts-expect-error opening a document has no existing document binding
  run({ type: "pdf.open", documentId: "active", documentRevision: 8 });
}

export function checkConditionalArguments(
  run: (action: AppAction) => void,
  include: boolean,
): void {
  const exportCommand = {
    type: "recognition.export",
    format: "docx",
  } satisfies AppAction;
  run(include ? { ...exportCommand, textMode: "smart" } : exportCommand);
  run(
    include
      ? // @ts-expect-error a conditional export variant must use textMode
        { ...exportCommand, texMode: "smart" }
      : exportCommand,
  );

  type PdfDemandAction = Extract<AppAction, { type: "pdf.setDemand" }>;
  run({
    type: "pdf.setDemand",
    page: 0,
    visiblePages: [],
    ...(include
      ? ({ thumbnailSize: 120 } satisfies Pick<
          PdfDemandAction,
          "thumbnailSize"
        >)
      : {}),
    ...(include
      ? // @ts-expect-error a spread fragment must use the declared dimension name
        ({ thumbailSize: 120 } satisfies Pick<PdfDemandAction, "thumbnailSize">)
      : {}),
  });
}
