import { cleanup, render, screen } from "@testing-library/react";
import { afterEach, expect, it } from "vitest";
import type { AppViewState } from "../app/types";
import { DiagnosticsPage } from "../features/DiagnosticsPage";
import { SettingsPage } from "../features/SettingsPage";
import { BridgeClient, type BridgeEnvelope } from "./client";
import fixture from "./fixtures/host-workbench-state.json";
import { WorkbenchWebRuntime } from "./runtime";

afterEach(cleanup);

it.each(["inline", "snapshot"] as const)(
  "renders C# diagnostics and settings through %s bootstrap, replace, and recovery",
  async (transfer) => {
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

    function snapshot(revision: number, diagnostics: typeof fixture.initial) {
      frame(revision, "shell", "reset", null);
      frame(revision, "shell", "replace", { route: "diagnostics" });
      frame(revision, "diagnostics", "replace", diagnostics);
      frame(revision, "settings", "replace", fixture.settings);
    }

    try {
      const started = runtime.start((state) => states.push(state));
      receive({
        version: 2,
        kind: "response",
        type: "app.bootstrap",
        id: posted[0]?.id,
        payload: {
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
        },
      });
      if (transfer === "snapshot") {
        await Promise.resolve();
        snapshot(1, fixture.initial);
        expect(states).toHaveLength(0);
        frame(1, "shell", "ready", null);
      }
      await started;

      const { rerender } = render(pages());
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
      runtime.stop();
      bridge.dispose();
    }
  },
);
