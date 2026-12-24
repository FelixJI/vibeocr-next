import { expect, type Page, type Request } from "@playwright/test";
import type {
  AppSnapshot,
  BridgeEnvelope,
  HostCommand,
} from "../src/bridge/client";

// Only the native boundary is simulated. Tests exercise the production React,
// router, BridgeClient and WorkbenchWebRuntime through real browser clicks.
export async function mountHost(
  page: Page,
  snapshot: AppSnapshot,
  entryPath = "/",
  waitForFeature = true,
): Promise<void> {
  await page.addInitScript((initial) => {
    let revision = initial.revision;
    const listeners = new Set<(event: { data: unknown }) => void>();
    const commands: HostCommand[] = [];
    const captureReports: BridgeEnvelope[] = [];
    const pinReports: BridgeEnvelope[] = [];
    let rejectNext = false;
    let deferredAction: string | undefined;
    let windowRevision: number | undefined;
    let clearPinEditorOnCommit = false;
    let deferredResponse:
      | ((ok: boolean, problemCode?: string, beforeState?: boolean) => void)
      | undefined;
    const commandProblem = {
      code: "desktop_command_failed",
      category: "Internal",
      retryable: true,
      messageKey: "workbench.error.commandFailed",
    };
    const emit = (data: unknown) =>
      listeners.forEach((listener) => listener({ data }));
    const state = (scope: string, value: unknown, coalesced = 0) => {
      revision += coalesced;
      // WorkbenchApplication 在同一把锁下发布切组帧并生成回执，
      // 之后的导航只会延迟回执送达，不能改变它所指向的修订。
      if (scope === "batch" && deferredResponse)
        windowRevision ??= revision + 1;
      emit({
        version: 2,
        kind: "event",
        id: `event-${++revision}`,
        type: "app.state",
        payload: {
          sessionId: initial.sessionId,
          revision,
          scope,
          change: "replace",
          state: value,
        },
      });
    };
    Object.assign(window, {
      __testHost: {
        commands,
        captureReports,
        pinReports,
        requestPinSnapshot: (sourceSession: string) => {
          const id = crypto.randomUUID();
          emit({
            version: 2,
            kind: "request",
            id,
            type: "pinEdit.requestSnapshot",
            payload: { sessionId: sourceSession },
          });
          return id;
        },
        state,
        deferCommand: (action: string, clearPinEditor = false) => {
          deferredAction = action;
          clearPinEditorOnCommit = clearPinEditor;
        },
        releaseCommand: (
          ok: boolean,
          problemCode?: string,
          beforeState = false,
        ) => {
          if (!deferredResponse) throw new Error("No deferred command");
          deferredResponse(ok, problemCode, beforeState);
          deferredResponse = undefined;
        },
        rejectNext: () => {
          rejectNext = true;
        },
      },
      chrome: {
        webview: {
          addEventListener: (
            _type: string,
            listener: (event: { data: unknown }) => void,
          ) => listeners.add(listener),
          removeEventListener: (
            _type: string,
            listener: (event: { data: unknown }) => void,
          ) => listeners.delete(listener),
          postMessage: (request: BridgeEnvelope) =>
            queueMicrotask(() => {
              if (request.type === "app.bootstrap") {
                emit({ ...request, kind: "response", payload: initial });
                return;
              }
              if (
                request.type === "capture.pixelReady" ||
                request.type === "capture.pixelFailed"
              ) {
                captureReports.push(request);
                return;
              }
              if (
                request.type === "pinEdit.snapshotResult" ||
                request.type.startsWith("formula.")
              ) {
                pinReports.push(request);
                return;
              }
              const command = request.payload.command as unknown as HostCommand;
              commands.push(command);
              if (command.action === deferredAction) {
                deferredAction = undefined;
                windowRevision = undefined;
                deferredResponse = (ok, problemCode, beforeState) =>
                  emit({
                    ...request,
                    kind: "response",
                    payload: {
                      revision: beforeState
                        ? revision + 1
                        : command.scope === "batch" &&
                            command.action === "setWindow"
                          ? (windowRevision ?? revision)
                          : revision,
                      ok,
                      problem: ok
                        ? null
                        : {
                            ...commandProblem,
                            code: problemCode ?? commandProblem.code,
                          },
                    },
                  });
                if (clearPinEditorOnCommit) {
                  clearPinEditorOnCommit = false;
                  state("pinEdit", {
                    isBusy: false,
                    statusCode: "pinEdit.applied",
                    input: null,
                    screenshotSession: null,
                  });
                }
                return;
              }
              if (rejectNext) {
                rejectNext = false;
                emit({
                  ...request,
                  kind: "response",
                  payload: {
                    revision,
                    ok: false,
                    problem: commandProblem,
                  },
                });
                return;
              }
              emit({
                ...request,
                kind: "response",
                payload: { revision, ok: true, problem: null },
              });
              if (command.scope === "shell" && command.action === "navigate")
                state("shell", command.arguments);
              if (command.scope === "settings" && command.action === "setTheme")
                state("settings", command.arguments);
            }),
        },
      },
    });
  }, snapshot);
  const pageErrors: string[] = [];
  const requests: Request[] = [];
  const onPageError = (error: Error) => pageErrors.push(error.message);
  const onRequest = (request: Request) => {
    if (["document", "script", "stylesheet"].includes(request.resourceType()))
      requests.push(request);
  };
  page.on("pageerror", onPageError);
  page.on("request", onRequest);
  try {
    await page.goto(entryPath);
    if (!waitForFeature) return;
    if (entryPath.includes("?scene=1"))
      await expect(
        page.getByRole("toolbar", { name: "图片编辑工具" }),
      ).toBeVisible();
    else await expect(page.getByRole("heading", { level: 1 })).toBeVisible();
  } catch (error) {
    const nodeState = {
      url: page.url(),
      pageErrors: [...pageErrors],
      requests: requests.map((request) => ({
        url: request.url(),
        failure: request.failure()?.errorText,
        timing: request.timing(),
      })),
    };
    let documentState: Record<string, unknown>;
    let diagnosticTimer: ReturnType<typeof setTimeout> | undefined;
    try {
      documentState = await Promise.race([
        page.evaluate(() => ({
          readyState: document.readyState,
          rootText: document
            .getElementById("root")
            ?.textContent?.slice(0, 8000),
          featureLoading: !!document.querySelector('[aria-label="页面加载中"]'),
        })),
        new Promise<never>((_, reject) => {
          diagnosticTimer = setTimeout(
            () => reject(new Error("DOM snapshot timed out after 1000ms")),
            1000,
          );
        }),
      ]);
    } catch (diagnosticError) {
      documentState = { documentError: String(diagnosticError) };
    } finally {
      clearTimeout(diagnosticTimer);
    }
    console.error(
      "[mountHost]",
      JSON.stringify({ ...nodeState, ...documentState }),
    );
    throw error;
  } finally {
    page.off("pageerror", onPageError);
    page.off("request", onRequest);
  }
}

type TestHostWindow = Window & {
  __testHost: {
    commands: HostCommand[];
    pinReports: BridgeEnvelope[];
    requestPinSnapshot(sourceSession: string): string;
    rejectNext(): void;
    deferCommand(action: string, clearPinEditor?: boolean): void;
    releaseCommand(
      ok: boolean,
      problemCode?: string,
      beforeState?: boolean,
    ): void;
    state(scope: string, value: unknown, coalesced?: number): void;
  };
};

export async function requestPinSnapshot(
  page: Page,
  sourceSession: string,
): Promise<string> {
  return page.evaluate(
    (source) =>
      (window as TestHostWindow).__testHost.requestPinSnapshot(source),
    sourceSession,
  );
}

export async function readPinReports(page: Page): Promise<BridgeEnvelope[]> {
  return page.evaluate(() => (window as TestHostWindow).__testHost.pinReports);
}

export async function deferCommand(
  page: Page,
  action: string,
  clearPinEditor = false,
): Promise<void> {
  await page.evaluate(
    ([action, clearPinEditor]) =>
      (window as TestHostWindow).__testHost.deferCommand(
        action,
        clearPinEditor,
      ),
    [action, clearPinEditor] as const,
  );
}

export async function releaseCommand(
  page: Page,
  ok = true,
  problemCode?: string,
): Promise<void> {
  await page.evaluate(
    ([result, code]) =>
      (window as TestHostWindow).__testHost.releaseCommand(result, code),
    [ok, problemCode] as const,
  );
}

// WorkbenchApplication 可在已发布状态仍排队时先返回它的修订号。
export async function releaseBeforeState(page: Page): Promise<void> {
  await page.evaluate(() =>
    (window as TestHostWindow).__testHost.releaseCommand(true, undefined, true),
  );
}

export async function rejectNextCommand(page: Page): Promise<void> {
  await page.evaluate(() => (window as TestHostWindow).__testHost.rejectNext());
}

export async function sendState(
  page: Page,
  scope: string,
  state: unknown,
  coalesced = 0,
): Promise<void> {
  await page.evaluate(
    ({ scope, state, coalesced }) => {
      (window as TestHostWindow).__testHost.state(scope, state, coalesced);
    },
    { scope, state, coalesced },
  );
}

export function readCommands(page: Page): Promise<HostCommand[]> {
  return page.evaluate(() => (window as TestHostWindow).__testHost.commands);
}

export async function expectCommand(
  page: Page,
  expected: HostCommand,
): Promise<void> {
  await expect.poll(() => readCommands(page)).toContainEqual(expected);
}

/** 进入页详情：总览默认不挂载高清检查，双击缩略图（或状态格）才进入；
 * 进入时总会发送 setCurrentPage（当前页再入也不例外）。 */
export async function openPdfDetail(page: Page, pageIndex = 0): Promise<void> {
  await page
    .getByRole("button", { name: `检查第 ${pageIndex + 1} 页`, exact: true })
    .dblclick();
  await expect(page.getByRole("button", { name: "返回总览" })).toBeVisible();
}

/** 已在详情里则不动（文档切换会回到总览），否则重新进入。 */
export async function ensurePdfDetail(
  page: Page,
  pageIndex = 0,
): Promise<void> {
  const back = page.getByRole("button", { name: "返回总览" });
  await expect(
    back.or(
      page.getByRole("button", {
        name: `检查第 ${pageIndex + 1} 页`,
        exact: true,
      }),
    ),
  ).toBeVisible();
  if ((await back.count()) === 0) await openPdfDetail(page, pageIndex);
}

/** 返回总览：详情独有的高清区域卸载，总览重新可见。 */
export async function closePdfDetail(page: Page): Promise<void> {
  await page.getByRole("button", { name: "返回总览" }).click();
  await expect(page.getByRole("button", { name: "返回总览" })).toHaveCount(0);
}

// 模拟原生边界已加载的权威文字/表格目录；无目录用例应显式省略。
export const readyImageRecognitionModes = [
  { modeId: "paddle_text", displayName: "文字识别", availability: "ready" },
  { modeId: "paddle_table", displayName: "表格识别", availability: "ready" },
];

export const snapshot: AppSnapshot = {
  sessionId: "layout-e2e",
  revision: 1,
  route: "recognition",
  theme: "light",
  capabilities: [
    "recognition.file",
    "recognition.capture",
    "recognition.clipboard",
    "recognition.results",
    "pdf.open",
    "pdf.edit",
    "pdf.rotate",
    "pdf.save",
  ],
  features: { recognition: { isBusy: false, statusCode: "recognition.ready" } },
};
