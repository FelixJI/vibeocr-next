import { cleanup, render, screen, within } from "@testing-library/react";
import { afterEach, expect, it } from "vitest";
import type { AppViewState } from "../app/types";
import { DiagnosticsPage } from "../features/DiagnosticsPage";
import { ImageEditPage } from "../features/ImageEditPage";
import { RecognitionPage } from "../features/RecognitionPage";
import { SettingsPage } from "../features/SettingsPage";
import { BridgeClient, type BridgeEnvelope } from "./client";
import fixture from "./fixtures/host-workbench-state.json";
import { WorkbenchWebRuntime } from "./runtime";

afterEach(cleanup);

function startRuntime() {
  let receive: (data: unknown) => void = () => undefined;
  const posted: BridgeEnvelope[] = [];
  const bridge = new BridgeClient({
    postMessage: (message) => posted.push(message),
    subscribe(listener) {
      receive = listener;
      return () => undefined;
    },
  });
  const runtime = new WorkbenchWebRuntime(bridge);
  const states: AppViewState[] = [];
  const started = runtime.start((state) => states.push(state));

  function bootstrap(payload: BridgeEnvelope["payload"]) {
    receive({
      version: 2,
      kind: "response",
      type: "app.bootstrap",
      id: posted[0]?.id,
      payload,
    });
  }

  function frame(
    revision: number,
    scope: string,
    change: "replace" | "reset" | "ready",
    state: unknown,
  ) {
    receive({
      version: 2,
      kind: "event",
      type: "app.state",
      id: crypto.randomUUID(),
      payload: { sessionId: "fixture", revision, scope, change, state },
    });
  }

  function dispose() {
    runtime.stop();
    bridge.dispose();
  }
  return { runtime, states, started, bootstrap, frame, dispose };
}

it.each(["inline", "snapshot"] as const)(
  "renders C# diagnostics and settings through %s bootstrap, replace, and recovery",
  async (transfer) => {
    const { runtime, states, started, bootstrap, frame, dispose } =
      startRuntime();

    function pages() {
      const viewState = states.at(-1);
      expect.assert(viewState);
      return (
        <>
          <DiagnosticsPage viewState={viewState} actions={runtime.actions} />
          <SettingsPage viewState={viewState} actions={runtime.actions} />
        </>
      );
    }

    function snapshot(revision: number, diagnostics: typeof fixture.initial) {
      frame(revision, "shell", "reset", null);
      frame(revision, "shell", "replace", { route: "diagnostics" });
      frame(revision, "diagnostics", "replace", diagnostics);
      frame(revision, "settings", "replace", fixture.settings);
    }

    try {
      bootstrap({
        sessionId: "fixture",
        revision: 1,
        route: "diagnostics",
        theme: fixture.settings.theme,
        capabilities: [],
        ...(transfer === "snapshot"
          ? {
              stateTransfer: "snapshot",
              stateScopes: ["shell", "diagnostics", "settings"],
            }
          : {
              features: {
                diagnostics: fixture.initial,
                settings: fixture.settings,
              },
            }),
      });
      if (transfer === "snapshot") {
        await Promise.resolve();
        snapshot(1, fixture.initial);
        expect(states).toHaveLength(0);
        frame(1, "shell", "ready", null);
      }
      await started;

      const { rerender } = render(pages());
      expect(screen.getByLabelText("区域类型")).toHaveValue("table");
      for (const label of ["VL 计算设备", "VL 文档计算设备"]) {
        const device = screen.getByLabelText(label);
        expect(
          within(device).getByRole("option", { name: "Vulkan" }),
        ).toBeDisabled();
      }
      expect(
        screen.getByText(/当前 PaddleOCR 来源的 VL 模型尚未准备/),
      ).toBeVisible();
      expect(
        screen.getByText(/当前来源的布局或 VL 模型尚未准备/),
      ).toBeVisible();
      expect(screen.getByText(/"generation": 7/)).toHaveTextContent(
        '"state": "idle"',
      );
      expect(
        screen.getByRole("spinbutton", { name: "PaddleOCR 空闲秒数" }),
      ).toHaveValue(360);
      expect(screen.getByText("使用中")).toBeInTheDocument();

      frame(2, "diagnostics", "replace", fixture.refreshed);
      rerender(pages());
      const refreshed = screen.getByText(/"generation": 8/);
      expect(refreshed).toHaveTextContent('"state": "busy"');
      expect(refreshed).toHaveTextContent('"activeLeases": 2');

      const delivered = states.length;
      snapshot(3, fixture.refreshed);
      expect(states).toHaveLength(delivered);
      frame(3, "shell", "ready", null);
      rerender(pages());
      expect(states.at(-1)?.revision).toBe(3);
      expect(screen.getByText(/"generation": 8/)).toHaveTextContent(
        '"activeLeases": 2',
      );
      expect(screen.getByText("使用中")).toBeInTheDocument();

      frame(4, "diagnostics", "replace", fixture.empty);
      rerender(pages());
      expect(
        screen.getByText("尚无工作进程快照，请刷新。"),
      ).toBeInTheDocument();
    } finally {
      dispose();
    }
  },
);

it.each(["inline", "snapshot", "replace"] as const)(
  "renders C# recognition ownership identities delivered by %s",
  async (transfer) => {
    const { runtime, states, started, bootstrap, frame, dispose } =
      startRuntime();
    const statesFromHost = {
      recognition: fixture.recognition,
      imageEdit: fixture.imageEdit,
    };
    try {
      bootstrap({
        sessionId: "fixture",
        revision: 1,
        route: "recognition",
        theme: "system",
        capabilities: [],
        ...(transfer === "snapshot"
          ? {
              stateTransfer: "snapshot",
              stateScopes: ["shell", "recognition", "imageEdit"],
            }
          : {
              features:
                transfer === "inline"
                  ? statesFromHost
                  : { recognition: null, imageEdit: null },
            }),
      });
      if (transfer === "snapshot") {
        await Promise.resolve();
        frame(1, "shell", "reset", null);
        frame(1, "shell", "replace", { route: "recognition" });
        frame(1, "recognition", "replace", statesFromHost.recognition);
        frame(1, "imageEdit", "replace", statesFromHost.imageEdit);
        expect(states).toHaveLength(0);
        frame(1, "shell", "ready", null);
      }
      await started;
      if (transfer === "replace") {
        frame(2, "recognition", "replace", statesFromHost.recognition);
        frame(3, "imageEdit", "replace", statesFromHost.imageEdit);
        expect(states.at(-1)?.revision).toBe(3);
      }

      const viewState = states.at(-1);
      expect.assert(viewState);
      render(
        <>
          <RecognitionPage actions={runtime.actions} viewState={viewState} />
          <ImageEditPage actions={runtime.actions} viewState={viewState} />
        </>,
      );

      expect(
        screen.getByText(
          "作业 recognition-job 的取消结果未确认（请求 recognition-request）",
        ),
      ).toBeVisible();
      const warning = screen.getByText(fixture.recognition.exportWarning);
      expect(warning).toBeVisible();
      expect(warning).toHaveAttribute("role", "alert");
      expect(
        screen.getByText("无法确认识别请求是否已受理（请求 capture-request）"),
      ).toBeVisible();
      expect(
        screen.getByText(
          "作业 editor-job 的取消结果未确认（请求 editor-request）",
        ),
      ).toBeVisible();
    } finally {
      dispose();
    }
  },
);
