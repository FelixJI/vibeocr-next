import { describe, expect, it, vi } from "vitest";

import type {
  AppSnapshot,
  CommandResult,
  HostBridge,
  HostCommand,
  HostStateEvent,
} from "./client";
import { DEFAULT_EDITOR_PREFERENCES } from "../components/editorPreferences";
import type { EditorProjectInstall } from "../components/ImageCanvasEditor";
import type { ProjectOpenWire } from "../components/project/projectWire";
import type { AppAction, AppViewState } from "../app/types";
import { projectSnapshot, WorkbenchWebRuntime } from "./runtime";

class FakeHostBridge implements HostBridge {
  failure?: (error: Error) => void;
  subscribeStateFailure(listener: (error: Error) => void): () => void {
    this.failure = listener;
    return () => {
      if (this.failure === listener) this.failure = undefined;
    };
  }
  readonly commands: HostCommand[] = [];
  previewFlush?: (documentId: string) => Promise<boolean>;
  subscribePdfPreviewFlush(
    listener: (documentId: string) => Promise<boolean>,
  ): () => void {
    this.previewFlush = listener;
    return () => {
      this.previewFlush = undefined;
    };
  }
  nextResult: CommandResult = { revision: 8, ok: true, problem: null };
  // 模拟已修复的 BridgeClient 契约：新 bootstrap 按类型撤销并 reject 旧在途请求。
  deferBootstrap = false;
  private boot?: {
    resolve: (snapshot: AppSnapshot) => void;
    reject: (error: Error) => void;
  };
  private listener?: (event: HostStateEvent) => void;

  async bootstrap(): Promise<AppSnapshot> {
    if (!this.deferBootstrap)
      return {
        sessionId: "session-1",
        revision: 7,
        route: "recognition",
        theme: "dark",
        capabilities: ["recognition.capture"],
        features: { recognition: { status: "ready" } },
      };
    this.boot?.reject(new Error("Bootstrap was superseded."));
    return new Promise<AppSnapshot>((resolve, reject) => {
      this.boot = { resolve, reject };
    });
  }

  settleBootstrap(override: Partial<AppSnapshot> = {}): void {
    const boot = this.boot;
    this.boot = undefined;
    boot?.resolve({
      sessionId: "session-1",
      revision: 7,
      route: "recognition",
      theme: "dark",
      capabilities: ["recognition.capture"],
      features: { recognition: { status: "ready" } },
      ...override,
    });
  }

  async execute(command: HostCommand): Promise<CommandResult> {
    this.commands.push(command);
    return this.nextResult;
  }

  subscribe(listener: (event: HostStateEvent) => void): () => void {
    this.listener = listener;
    return () => {
      if (this.listener === listener) this.listener = undefined;
    };
  }

  emit(event: HostStateEvent): void {
    this.listener?.(event);
  }
}

describe("WorkbenchWebRuntime", () => {
  it("explicit feature recovery waits for active and retiring PDF drafts before reloading only its surface", async () => {
    const bridge = new FakeHostBridge();
    const order: string[] = [];
    const runtime = new WorkbenchWebRuntime(
      bridge,
      () => undefined,
      () => {
        order.push("reload");
      },
    );
    await runtime.start(() => undefined);
    let acknowledge!: () => void;
    const pending = new Promise<void>((resolve) => {
      acknowledge = resolve;
    });
    const unregister = runtime.actions.registerPdfPreviewFlush!(
      "first",
      async () => {
        order.push("first");
        await pending;
      },
    );
    unregister();
    runtime.actions.registerPdfPreviewFlush!("active", async () => {
      order.push("active");
    });
    const recovery = runtime.actions.recoverFeatureAssets!();
    expect(runtime.actions.recoverFeatureAssets!()).toBe(recovery);
    await Promise.resolve();
    await Promise.resolve();
    expect(order).toContain("active");
    expect(order).not.toContain("reload");
    const latest = runtime.actions.registerPdfPreviewFlush!(
      "first",
      async () => {
        order.push("latest");
      },
    );
    latest();
    acknowledge();
    expect(await recovery).toBe(true);
    expect(order.indexOf("latest")).toBeLessThan(order.indexOf("reload"));
    expect(order.at(-1)).toBe("reload");
    expect(bridge.commands).toEqual([]);
    runtime.stop();
  });

  it("failed or timed out draft confirmation keeps recovery available and never reloads", async () => {
    vi.useFakeTimers();
    try {
      const bridge = new FakeHostBridge();
      const errors: Error[] = [];
      const reload = vi.fn();
      const runtime = new WorkbenchWebRuntime(
        bridge,
        (error) => {
          errors.push(error);
        },
        reload,
      );
      await runtime.start(() => undefined);
      let fail = true;
      const unregister = runtime.actions.registerPdfPreviewFlush!(
        "draft",
        async () => {
          if (fail) throw new Error("not acknowledged");
        },
      );
      unregister();
      await Promise.resolve();
      expect(await runtime.actions.recoverFeatureAssets!()).toBe(false);
      expect(reload).not.toHaveBeenCalled();
      fail = false;
      expect(await runtime.actions.recoverFeatureAssets!()).toBe(true);
      expect(reload).toHaveBeenCalledOnce();
      reload.mockClear();
      runtime.actions.registerPdfPreviewFlush!(
        "active",
        () => new Promise<void>(() => undefined),
      );
      const pending = runtime.actions.recoverFeatureAssets!();
      await vi.advanceTimersByTimeAsync(10_000);
      expect(await pending).toBe(false);
      expect(reload).not.toHaveBeenCalled();
      expect(errors.map((error) => error.message)).toEqual([
        "not acknowledged",
        "Draft confirmation timed out",
      ]);
      runtime.stop();
    } finally {
      vi.useRealTimers();
    }
  });

  it("shows state failure and lets the user resynchronize without replaying commands", async () => {
    const bridge = new FakeHostBridge();
    const errors: Error[] = [];
    const runtime = new WorkbenchWebRuntime(bridge, (error) =>
      errors.push(error),
    );
    let latest: AppViewState | undefined;
    await runtime.start((state) => {
      latest = state;
    });
    bridge.failure?.(new Error("incomplete"));
    expect(latest?.commandProblem).toBe("workbench.error.stateSyncFailed");
    expect(errors).toHaveLength(1);
    runtime.actions.recover?.();
    await Promise.resolve();
    await Promise.resolve();
    expect(latest?.commandProblem).toBeUndefined();
    expect(bridge.commands).toHaveLength(0);
    runtime.stop();
  });
  it("keeps a superseded recovery bootstrap from polluting the newer session", async () => {
    const bridge = new FakeHostBridge();
    bridge.deferBootstrap = true;
    const errors: Error[] = [];
    const runtime = new WorkbenchWebRuntime(bridge, (error) =>
      errors.push(error),
    );
    const states: AppViewState[] = [];
    const starting = runtime.start((state) => states.push(state));
    bridge.settleBootstrap();
    await starting;
    runtime.actions.recover?.(); // 第一次恢复：bootstrap 在途。
    runtime.actions.recover?.(); // 第二次恢复 supersede 第一次。
    bridge.settleBootstrap({
      sessionId: "session-2",
      revision: 9,
      features: { recognition: { status: "ready" }, pdf: { fresh: true } },
    });
    await new Promise((flush) => setTimeout(flush, 0));
    expect(errors).toEqual([]);
    expect(states.filter((state) => state.commandProblem)).toHaveLength(0);
    expect(states.at(-1)?.features).toEqual({
      recognition: { status: "ready" },
      pdf: { fresh: true },
    });
    runtime.stop();
  });
  it("native preview flush matches the mounted PDF and succeeds with no PDF work outside that route", async () => {
    const bridge = new FakeHostBridge();
    const runtime = new WorkbenchWebRuntime(bridge);
    await runtime.start(() => undefined);
    const a = "11111111111111111111111111111111",
      b = "22222222222222222222222222222222";
    expect(await bridge.previewFlush!(a)).toBe(true);
    bridge.emit({
      sessionId: "session-1",
      revision: 8,
      scope: "shell",
      change: "replace",
      state: { route: "pdf" },
    });
    bridge.emit({
      sessionId: "session-1",
      revision: 9,
      scope: "pdf",
      change: "replace",
      state: { documentId: a },
    });
    expect(await bridge.previewFlush!(a)).toBe(false);
    let done!: () => void;
    const deferred = new Promise<void>((resolve) => {
      done = resolve;
    });
    const unregister = runtime.actions.registerPdfPreviewFlush!(
      a,
      () => deferred,
    );
    expect(await bridge.previewFlush!(b)).toBe(false);
    let completed = false;
    const pending = bridge.previewFlush!(a).then((ok) => {
      completed = ok;
    });
    await Promise.resolve();
    expect(completed).toBe(false);
    done();
    await pending;
    expect(completed).toBe(true);
    unregister();
    runtime.actions.registerPdfPreviewFlush!(a, async () => undefined);
    expect(await bridge.previewFlush!(a)).toBe(true); // 空文档/无待提交的预览也明确完成。
    runtime.stop();
    expect(bridge.previewFlush).toBeUndefined();
  });

  it("waits for the exact retiring drain outside PDF and before returning to that document", async () => {
    const bridge = new FakeHostBridge();
    const runtime = new WorkbenchWebRuntime(bridge);
    await runtime.start(() => undefined);
    const a = "11111111111111111111111111111111";
    bridge.emit({
      sessionId: "session-1",
      revision: 8,
      scope: "pdf",
      change: "replace",
      state: { documentId: a, documents: [{ documentId: a }] },
    });
    let done!: () => void;
    const pending = new Promise<void>((resolve) => {
      done = resolve;
    });
    const unregister = runtime.actions.registerPdfPreviewFlush!(
      a,
      () => pending,
    );
    unregister(); // 实际组件已卸载，当前注册为空；保留其确切 drain。
    let complete = false;
    const native = bridge.previewFlush!(a).then((ok) => {
      complete = ok;
    });
    const returning = runtime.actions.run({
      type: "pdf.activateDocument",
      documentId: a,
      documentRevision: 3,
    });
    await Promise.resolve();
    expect(complete).toBe(false);
    expect(bridge.commands).toHaveLength(0);
    expect(await bridge.previewFlush!("22222222222222222222222222222222")).toBe(
      false,
    );
    done();
    await native;
    expect(complete).toBe(true);
    expect(await returning).toBe(true);
    expect(bridge.commands[0]?.action).toBe("activateDocument");
    runtime.stop();
  });

  it("holds selected page export until a retired PDF draft is acknowledged", async () => {
    const bridge = new FakeHostBridge();
    const runtime = new WorkbenchWebRuntime(bridge);
    await runtime.start(() => undefined);
    const documentId = "11111111111111111111111111111111";
    const command = {
      type: "pdf.exportPages",
      documentId,
      documentRevision: 8,
      pages: [0, 2],
    } as const;
    let reject = true;
    const unregister = runtime.actions.registerPdfPreviewFlush!(
      documentId,
      async () => {
        if (reject) throw new Error("draft pending");
      },
    );
    unregister();
    expect(await runtime.actions.runWithReceipt!(command)).toBe("rejected");
    expect(bridge.commands).toHaveLength(0);
    reject = false;
    expect(await runtime.actions.runWithReceipt!(command)).toBe("succeeded");
    expect(bridge.commands).toHaveLength(1);
    expect(bridge.commands[0]?.action).toBe("exportPages");
    runtime.stop();
  });

  it("does not submit a selected page export after recovery retires its session", async () => {
    const bridge = new FakeHostBridge();
    const runtime = new WorkbenchWebRuntime(bridge);
    await runtime.start(() => undefined);
    const documentId = "11111111111111111111111111111111";
    let finish!: () => void;
    const pending = new Promise<void>((resolve) => {
      finish = resolve;
    });
    const unregister = runtime.actions.registerPdfPreviewFlush!(
      documentId,
      () => pending,
    );
    unregister();
    const submit = runtime.actions.runWithReceipt!({
      type: "pdf.exportPages",
      documentId,
      documentRevision: 8,
      pages: [0, 2],
    });
    runtime.stop();
    finish();
    expect(await submit).not.toBe("succeeded");
    expect(bridge.commands).toHaveLength(0);
  });

  it("failed retiring drain blocks navigation and can retry until authoritative close releases it", async () => {
    const bridge = new FakeHostBridge();
    const runtime = new WorkbenchWebRuntime(bridge);
    await runtime.start(() => undefined);
    const a = "11111111111111111111111111111111";
    bridge.emit({
      sessionId: "session-1",
      revision: 8,
      scope: "pdf",
      change: "replace",
      state: { documentId: a, documents: [{ documentId: a }] },
    });
    let reject = true;
    let calls = 0;
    const unregister = runtime.actions.registerPdfPreviewFlush!(a, async () => {
      calls++;
      if (reject) throw new Error("unconfirmed");
    });
    unregister();
    await expect(bridge.previewFlush!(a)).rejects.toThrow("unconfirmed");
    runtime.actions.navigate("pdf");
    expect(
      await runtime.actions.run({
        type: "pdf.activateDocument",
        documentId: a,
        documentRevision: 3,
      }),
    ).toBe(false);
    expect(bridge.commands).toHaveLength(0);
    reject = false;
    expect(await bridge.previewFlush!(a)).toBe(true);
    expect(calls).toBeGreaterThan(1);
    reject = true;
    const again = runtime.actions.registerPdfPreviewFlush!(a, async () => {
      calls++;
      throw new Error("unconfirmed");
    });
    again();
    await expect(bridge.previewFlush!(a)).rejects.toThrow("unconfirmed");
    bridge.emit({
      sessionId: "session-1",
      revision: 9,
      scope: "shell",
      change: "ready",
      snapshot: { pdf: { documents: [] }, shell: { route: "recognition" } },
    });
    const before = calls;
    expect(await bridge.previewFlush!(a)).toBe(true);
    expect(calls).toBe(before);
    runtime.stop();
  });

  it.each([
    [{ supervisorStatus: "未就绪", isReady: false }, "识别服务未就绪"],
    [{ supervisorStatus: "正在连接", isReady: false }, "应用启动中…"],
    [{ supervisorStatus: "已就绪", isReady: true }, "应用已就绪"],
    [{ supervisorStatus: "已就绪", isReady: false }, "识别服务未就绪"],
    [{ supervisorStatus: "连接失败", isReady: false }, "识别服务连接失败"],
    [{ supervisorStatus: "协议不兼容", isReady: false }, "识别服务版本不兼容"],
  ])(
    "projects application readiness from diagnostics %j",
    async (diagnostics, label) => {
      const snapshot = await new FakeHostBridge().bootstrap();
      const state = projectSnapshot({ ...snapshot, features: { diagnostics } });
      expect(state.runtimeLabel).toBe(label);
      // The bridge remains available for local editing and recovery settings.
      expect(state.connected).toBe(true);
    },
  );

  it("updates readiness on startup, failure and recovery without navigation", async () => {
    const bridge = new FakeHostBridge();
    const runtime = new WorkbenchWebRuntime(bridge);
    const states: AppViewState[] = [];
    await runtime.start((state) => states.push(state));
    for (const [index, state] of [
      { supervisorStatus: "正在连接", isReady: false },
      { supervisorStatus: "已就绪", isReady: true },
      { supervisorStatus: "连接失败", isReady: false },
      { supervisorStatus: "已就绪", isReady: true },
    ].entries()) {
      bridge.emit({
        sessionId: "session-1",
        revision: 8 + index,
        scope: "diagnostics",
        change: "replace",
        state,
      });
    }
    expect(states.map((state) => state.runtimeLabel)).toEqual([
      "应用启动中…",
      "应用启动中…",
      "应用已就绪",
      "识别服务连接失败",
      "应用已就绪",
    ]);
    bridge.emit({
      sessionId: "session-1",
      revision: 12,
      scope: "diagnostics",
      change: "remove",
      state: null,
    });
    expect(states.at(-1)?.runtimeLabel).toBe("应用启动中…");
  });

  it("projects bootstrap and newer host state into a connected AppViewState", async () => {
    const bridge = new FakeHostBridge();
    const runtime = new WorkbenchWebRuntime(bridge);
    const states: unknown[] = [];

    await runtime.start((state) => states.push(state));
    bridge.emit({
      sessionId: "session-old",
      revision: 99,
      scope: "shell",
      change: "replace",
      state: { route: "pdf" },
    });
    bridge.emit({
      sessionId: "session-1",
      revision: 8,
      scope: "shell",
      change: "replace",
      state: { route: "batch" },
    });

    expect(states).toEqual([
      {
        connected: true,
        revision: 7,
        route: "recognition",
        theme: "dark",
        capabilities: ["recognition.capture"],
        features: { recognition: { status: "ready" } },
        runtimeLabel: "应用启动中…",
      },
      {
        connected: true,
        revision: 8,
        route: "batch",
        theme: "dark",
        capabilities: ["recognition.capture"],
        features: {
          recognition: { status: "ready" },
          shell: { route: "batch" },
        },
        runtimeLabel: "应用启动中…",
      },
    ]);
  });

  it("reports navigation and serializes the required document binding and operation arguments", async () => {
    const bridge = new FakeHostBridge();
    const runtime = new WorkbenchWebRuntime(bridge);
    await runtime.start(() => undefined);

    runtime.actions.navigate("pdf");
    await runtime.actions.run({
      type: "pdf.rotate",
      degrees: 90,
      documentId: "11111111111111111111111111111111",
      documentRevision: 3,
    });

    expect(bridge.commands).toEqual([
      {
        scope: "shell",
        action: "navigate",
        arguments: { route: "pdf" },
      },
      {
        scope: "pdf",
        action: "rotate",
        arguments: {
          degrees: 90,
          documentId: "11111111111111111111111111111111",
          documentRevision: 3,
        },
      },
    ]);
  });

  it("projects rejected host receipts into visible application state", async () => {
    const bridge = new FakeHostBridge();
    bridge.nextResult = {
      revision: 8,
      ok: false,
      problem: {
        code: "desktop_command_failed",
        category: "Internal",
        retryable: true,
        messageKey: "workbench.error.desktopCommandFailed",
      },
    };
    const runtime = new WorkbenchWebRuntime(bridge);
    const states: AppViewState[] = [];
    await runtime.start((state) => states.push(state));

    await runtime.actions.run({ type: "recognition.captureScreen" });

    expect(states.at(-1)?.commandProblem).toBe(
      "workbench.error.desktopCommandFailed",
    );

    bridge.nextResult = { revision: 9, ok: true, problem: null };
    await runtime.actions.run({ type: "recognition.captureScreen" });

    expect(states.at(-1)?.commandProblem).toBeUndefined();
  });
});

it("runtime forwards only its committed capture bootstrap and stops on unmount", async () => {
  const bridge = new FakeHostBridge();
  const reportCapturePixels = vi.fn();
  const capturedBridge = Object.assign(bridge, { reportCapturePixels });
  capturedBridge.deferBootstrap = true;
  const scene = {
    surfaceId: "surface",
    captureSessionId: "capture",
    inputUrl: "/image.png",
    inputRevision: 0,
    documentGeneration: 2,
    bootstrapGeneration: 3,
    x: 10,
    y: 20,
    width: 100,
    height: 50,
    desktopWidth: 3840,
    desktopHeight: 2160,
    initialTool: "select",
  };
  const runtime = new WorkbenchWebRuntime(capturedBridge);
  const start = runtime.start(() => undefined);
  capturedBridge.settleBootstrap({ captureScene: scene });
  await start;
  runtime.actions.reportCapturePixels?.({ ...scene });
  expect(reportCapturePixels).not.toHaveBeenCalled();
  runtime.actions.reportCapturePixels?.(scene);
  expect(reportCapturePixels).toHaveBeenCalledWith(scene, undefined);
  runtime.stop();
  runtime.actions.reportCapturePixels?.(scene);
  expect(reportCapturePixels).toHaveBeenCalledTimes(1);
});

async function projectHandoffFixture() {
  const bridge = new FakeHostBridge();
  const errors: Error[] = [];
  const runtime = new WorkbenchWebRuntime(bridge, (error) =>
    errors.push(error),
  );
  const states: AppViewState[] = [];
  await runtime.start((state) => states.push(state));
  let revision = 7;
  const emit = (scope: string, state: unknown) =>
    bridge.emit({
      sessionId: "session-1",
      revision: ++revision,
      scope,
      change: "replace",
      state,
    });
  const descriptor: ProjectOpenWire = {
    pendingId: "a".repeat(32),
    sessionId: "1".repeat(32),
    revision: 2,
    generation: 4,
    manifest: {
      url: "/manifest",
      mediaType: "application/json",
      byteLength: 10,
    },
    source: { url: "/project-source", mediaType: "image/png", byteLength: 10 },
    assets: [],
    patches: [],
  };
  const oldState = {
    input: { url: "/old-source" },
    screenshotSession: { sessionId: descriptor.sessionId, revision: 2 },
    projectOpen: descriptor,
  };
  const committedState = {
    input: { url: descriptor.source.url },
    screenshotSession: { sessionId: "2".repeat(32), revision: 0 },
  };
  emit("shell", { route: "imageEdit" });
  emit("imageEdit", oldState);
  let receipt!: (result: CommandResult) => void;
  const pending = new Promise<CommandResult>((resolve) => {
    receipt = resolve;
  });
  bridge.execute = async (command) => {
    bridge.commands.push(command);
    return command.action === "ackProjectOpen" ? pending : bridge.nextResult;
  };
  const install: EditorProjectInstall = {
    token: descriptor.pendingId,
    sourceUrl: descriptor.source.url,
    sourceImage: new Image(),
    savedCanvas: { width: 900, height: 600 },
    state: { rotation: 0, marks: [], patches: [] },
    assets: new Map(),
    patches: new Map(),
  };
  return {
    bridge,
    runtime,
    states,
    emit,
    descriptor,
    oldState,
    committedState,
    install,
    receipt,
    errors,
  };
}

describe("project open runtime ownership", () => {
  for (const stateFirst of [false, true]) {
    it(
      "owns the prepared package across routes and consumes it once: " +
        (stateFirst ? "state first" : "receipt first"),
      async () => {
        const f = await projectHandoffFixture();
        expect(
          f.runtime.actions.commitProjectOpen!(f.descriptor, f.install),
        ).toBe(true);
        expect(
          await f.runtime.actions.run({ type: "imageEdit.selectImage" }),
        ).toBe(false);
        if (!stateFirst) {
          f.receipt({ revision: 10, ok: true, problem: null });
          await vi.waitFor(() =>
            expect(f.states.at(-1)?.projectOpenHandoff?.phase).toBe(
              "awaitingState",
            ),
          );
        }
        f.emit("shell", { route: "settings" });
        f.emit("imageEdit", f.committedState);
        expect(f.states.at(-1)?.route).toBe("settings");
        expect(f.states.at(-1)?.projectOpenHandoff?.install).toBe(f.install);
        const retiredEffect = vi.fn();
        expect(
          f.runtime.actions.consumeProjectOpen!(
            f.install.token,
            "2".repeat(32),
            0,
            retiredEffect,
          ),
        ).toBe(false);
        expect(retiredEffect).not.toHaveBeenCalled();
        f.emit("shell", { route: "imageEdit" });
        expect(
          f.runtime.actions.consumeProjectOpen!(
            f.install.token,
            "2".repeat(32),
            1,
            vi.fn(),
          ),
        ).toBe(false);
        expect(
          f.runtime.actions.consumeProjectOpen!(
            f.install.token,
            "2".repeat(32),
            0,
            vi.fn(),
          ),
        ).toBe(true);
        expect(
          f.runtime.actions.consumeProjectOpen!(
            f.install.token,
            "2".repeat(32),
            0,
            vi.fn(),
          ),
        ).toBe(false);
        expect(f.states.at(-1)?.projectOpenHandoff).toBeUndefined();
        if (stateFirst) {
          f.receipt({ revision: 11, ok: true, problem: null });
          await Promise.resolve();
        }
        expect(
          await f.runtime.actions.run({ type: "imageEdit.selectImage" }),
        ).toBe(true);
        expect(f.states.at(-1)?.projectOpenHandoff).toBeUndefined();
        f.runtime.stop();
      },
    );
  }

  it("consumes only after synchronous installation succeeds on the active route", async () => {
    const f = await projectHandoffFixture();
    f.runtime.actions.commitProjectOpen!(f.descriptor, f.install);
    f.emit("imageEdit", f.committedState);
    expect(() =>
      f.runtime.actions.consumeProjectOpen!(
        f.install.token,
        "2".repeat(32),
        0,
        () => {
          throw new Error("install failed");
        },
      ),
    ).toThrow("install failed");
    expect(f.states.at(-1)?.projectOpenHandoff?.install).toBe(f.install);
    const apply = vi.fn();
    expect(
      f.runtime.actions.consumeProjectOpen!(
        f.install.token,
        "2".repeat(32),
        0,
        apply,
      ),
    ).toBe(true);
    expect(apply).toHaveBeenCalledOnce();
    f.runtime.stop();
    f.receipt({ revision: 10, ok: true, problem: null });
    await Promise.resolve();
  });
  it("refuses an unsuccessful receipt before commit without replacing old content", async () => {
    const f = await projectHandoffFixture();
    f.runtime.actions.commitProjectOpen!(f.descriptor, f.install);
    f.receipt({ revision: 10, ok: false, problem: { messageKey: "refused" } });
    await vi.waitFor(() =>
      expect(f.states.at(-1)?.commandProblem).toBe("refused"),
    );
    expect(f.states.at(-1)?.projectOpenHandoff).toBeUndefined();
    expect(f.states.at(-1)?.features.imageEdit).toBe(f.oldState);
    f.runtime.stop();
  });

  it("keeps authoritative committed content when an unconsumed receipt conflicts", async () => {
    const f = await projectHandoffFixture();
    f.runtime.actions.commitProjectOpen!(f.descriptor, f.install);
    f.emit("imageEdit", f.committedState);
    f.receipt({ revision: 10, ok: false, problem: { messageKey: "refused" } });
    await vi.waitFor(() => expect(f.errors).toHaveLength(1));
    expect(f.states.at(-1)?.commandProblem).toBe(
      "workbench.error.stateSyncFailed",
    );
    expect(f.states.at(-1)?.projectOpenHandoff?.install).toBe(f.install);
    expect(
      f.runtime.actions.consumeProjectOpen!(
        f.install.token,
        "2".repeat(32),
        0,
        vi.fn(),
      ),
    ).toBe(true);
    f.runtime.stop();
  });

  for (const reason of ["timeout", "cancelled", "newInput", "revision"]) {
    it(
      "releases an unconsumed package on authoritative " + reason,
      async () => {
        const f = await projectHandoffFixture();
        f.runtime.actions.commitProjectOpen!(f.descriptor, f.install);
        const changed =
          reason === "newInput"
            ? {
                input: { url: "/other" },
                screenshotSession: { sessionId: "3".repeat(32), revision: 0 },
              }
            : reason === "revision"
              ? {
                  ...f.oldState,
                  screenshotSession: {
                    sessionId: f.descriptor.sessionId,
                    revision: 3,
                  },
                }
              : {
                  ...f.oldState,
                  projectOpen: null,
                  statusCode:
                    reason === "timeout"
                      ? "imageEdit.projectOpenTimeout"
                      : "imageEdit.projectOpenCancelled",
                };
        f.emit("imageEdit", changed);
        f.receipt({ revision: 10, ok: true, problem: null });
        await Promise.resolve();
        expect(f.states.at(-1)?.projectOpenHandoff).toBeUndefined();
        expect(f.states.at(-1)?.features.imageEdit).toBe(changed);
        expect(
          f.runtime.actions.consumeProjectOpen!(
            f.install.token,
            "2".repeat(32),
            0,
            vi.fn(),
          ),
        ).toBe(false);
        f.runtime.stop();
      },
    );
  }

  it("retains prepared content on transport failure until authoritative recovery", async () => {
    const f = await projectHandoffFixture();
    f.bridge.execute = async () => {
      throw new Error("transport failed");
    };
    f.runtime.actions.commitProjectOpen!(f.descriptor, f.install);
    await vi.waitFor(() =>
      expect(f.states.at(-1)?.projectOpenHandoff?.phase).toBe("uncertain"),
    );
    expect(f.states.at(-1)?.commandProblem).toBe(
      "workbench.error.bridgeUnavailable",
    );
    expect(await f.runtime.actions.recoverFeatureAssets!()).toBe(false);
    f.emit("imageEdit", f.committedState);
    expect(f.states.at(-1)?.projectOpenHandoff?.install).toBe(f.install);
    expect(
      f.runtime.actions.consumeProjectOpen!(
        f.install.token,
        "2".repeat(32),
        0,
        vi.fn(),
      ),
    ).toBe(true);
    f.runtime.stop();
  });

  it("never rebinds a committed package to another host session at the same URL", async () => {
    const f = await projectHandoffFixture();
    f.runtime.actions.commitProjectOpen!(f.descriptor, f.install);
    f.emit("imageEdit", f.committedState);
    f.emit("imageEdit", {
      ...f.committedState,
      screenshotSession: { sessionId: "3".repeat(32), revision: 0 },
    });
    expect(f.states.at(-1)?.projectOpenHandoff).toBeUndefined();
    f.receipt({ revision: 10, ok: true, problem: null });
    await Promise.resolve();
    expect(
      f.runtime.actions.consumeProjectOpen!(
        f.install.token,
        "3".repeat(32),
        0,
        vi.fn(),
      ),
    ).toBe(false);
    f.runtime.stop();
  });

  it("reconciles a retained handoff through bootstrap and clears it on stop", async () => {
    const f = await projectHandoffFixture();
    f.runtime.actions.commitProjectOpen!(f.descriptor, f.install);
    f.bridge.deferBootstrap = true;
    f.runtime.actions.recover?.();
    // WorkbenchApplication.BootstrapAsync 每次生成新的桥 session Guid。
    f.bridge.settleBootstrap({
      sessionId: "bootstrap-2",
      route: "settings",
      features: { imageEdit: f.committedState },
    });
    await vi.waitFor(() =>
      expect(f.states.at(-1)?.projectOpenHandoff?.phase).toBe("installing"),
    );
    expect(f.states.at(-1)?.projectOpenHandoff?.install).toBe(f.install);
    f.runtime.stop();
    expect(
      f.runtime.actions.consumeProjectOpen!(
        f.install.token,
        "2".repeat(32),
        0,
        vi.fn(),
      ),
    ).toBe(false);
    f.receipt({ revision: 10, ok: true, problem: null });
    await Promise.resolve();
  });
});

const savePreset: AppAction = {
  type: "imageEdit.savePresetImage",
  resourceUri:
    "https://app.vibeocr/__annotation/0123456789abcdef0123456789abcdef",
  presetId: "default",
  presetBinding: {
    preset: DEFAULT_EDITOR_PREFERENCES.output,
    directory: "fixture",
  },
};

describe("command receipt certainty", () => {
  it("keeps an explicit host rejection distinct while preserving boolean/error projection", async () => {
    const bridge = new FakeHostBridge();
    bridge.nextResult = {
      revision: 8,
      ok: false,
      problem: {
        code: "desktop_command_failed",
        category: "Internal",
        retryable: true,
        messageKey: "workbench.error.commandFailed",
      },
    };
    const states: AppViewState[] = [];
    const runtime = new WorkbenchWebRuntime(bridge);
    await runtime.start((state) => states.push(state));
    expect(await runtime.actions.runWithReceipt!(savePreset)).toBe("rejected");
    expect(states.at(-1)?.commandProblem).toBe("workbench.error.commandFailed");
    expect(await runtime.actions.run(savePreset)).toBe(false);
    bridge.nextResult = { revision: 9, ok: true, problem: null };
    expect(await runtime.actions.runWithReceipt!(savePreset)).toBe("succeeded");
    expect(states.at(-1)?.commandProblem).toBeUndefined();
    runtime.stop();
  });
  it("transport rejection is unconfirmed instead of a negative host receipt", async () => {
    const bridge = new FakeHostBridge();
    const error = new Error("transport disconnected");
    bridge.execute = async () => {
      throw error;
    };
    const onError = vi.fn();
    const states: AppViewState[] = [];
    const runtime = new WorkbenchWebRuntime(bridge, onError);
    await runtime.start((state) => states.push(state));
    expect(await runtime.actions.runWithReceipt!(savePreset)).toBe(
      "unconfirmed",
    );
    expect(onError).toHaveBeenCalledWith(error);
    expect(states.at(-1)?.commandProblem).toBe(
      "workbench.error.bridgeUnavailable",
    );
    expect(await runtime.actions.run(savePreset)).toBe(false);
    runtime.stop();
  });
  it("a receipt from the previous runtime generation cannot confirm the current operation", async () => {
    const bridge = new FakeHostBridge();
    let settle!: (result: CommandResult) => void;
    bridge.execute = () =>
      new Promise((resolve) => {
        settle = resolve;
      });
    const runtime = new WorkbenchWebRuntime(bridge);
    await runtime.start(() => undefined);
    const result = runtime.actions.runWithReceipt!(savePreset);
    runtime.stop();
    await runtime.start(() => undefined);
    settle({ revision: 8, ok: true, problem: null });
    expect(await result).toBe("unconfirmed");
    runtime.stop();
  });
});
