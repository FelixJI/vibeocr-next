import type { CaptureScene, CapturePixelFailure } from "../bridge/captureScene";
import type { AppRoute } from "../bridge/client";
import type {
  AppAction,
  PdfActionIntent,
  SetPaddleOptionsAction,
  SetTaskEngineAction,
  SetTaskModelPresetAction,
  TaskScope,
} from "./actions";

import type { EditorProjectInstall } from "../components/ImageCanvasEditor";
import type { ProjectOpenWire } from "../components/project/projectWire";

export interface ProjectOpenHandoffState {
  readonly pendingId: string;
  readonly sourceUrl: string;
  readonly phase: "confirming" | "awaitingState" | "uncertain" | "installing";
  readonly sessionId?: string;
  readonly install?: EditorProjectInstall;
}

export type ThemePreference = "system" | "light" | "dark";

export interface AppViewState {
  readonly connected: boolean;
  readonly captureScene?: CaptureScene | null;
  readonly revision: number;
  readonly route: AppRoute;
  readonly theme: ThemePreference;
  readonly capabilities: readonly string[];
  readonly features: Readonly<Record<string, unknown>>;
  readonly runtimeLabel: string;
  readonly commandProblem?: string;
  /** 成功重新同步后更新。跨页面的待处理请求可据此识别完整恢复。 */
  readonly recoveryGeneration?: number;
  /** 批量命令可能先回执、后到状态。仅保存当前连接内的计数和修订号。 */
  readonly batchQueueSync?: {
    readonly pending: number;
    readonly revision: number;
    readonly observed: number;
  };
  /** 仅当前 Web runtime 内存交接，不进入宿主 wire 或持久化。 */
  readonly projectOpenHandoff?: ProjectOpenHandoffState;
}

export type { AppAction } from "./actions";

export type AppCommandReceipt =
  "succeeded" | "rejected" | "unconfirmed" | "decodeUnavailable";

export interface AppActions {
  readonly reportCapturePixels?: (
    scene: CaptureScene,
    failure?: CapturePixelFailure,
  ) => void;
  readonly recoverFeatureAssets?: () => Promise<boolean>;
  readonly recover?: () => void;
  readonly registerPdfPreviewFlush?: (
    documentId: string,
    flush: () => Promise<void>,
  ) => () => void;
  readonly commitProjectOpen?: (
    descriptor: ProjectOpenWire,
    install: EditorProjectInstall,
  ) => boolean;
  readonly consumeProjectOpen?: (
    token: string,
    sessionId: string,
    revision: number,
    install: () => void,
  ) => boolean;
  readonly run: (action: AppAction) => Promise<boolean>;
  readonly runWithReceipt?: (action: AppAction) => Promise<AppCommandReceipt>;
  readonly navigate: (route: AppRoute) => void;
  readonly setTheme: (theme: ThemePreference) => void;
}

export type PdfPageActions = Omit<AppActions, "run" | "runWithReceipt"> & {
  readonly run: (action: PdfActionIntent) => Promise<boolean>;
  readonly runWithReceipt?: (
    action: PdfActionIntent,
  ) => Promise<AppCommandReceipt>;
};

export type TaskControls<Scope extends TaskScope> = {
  readonly run: (
    action:
      | SetTaskEngineAction<Scope>
      | SetTaskModelPresetAction<Scope>
      | SetPaddleOptionsAction,
  ) => Promise<boolean>;
  readonly navigate: AppActions["navigate"];
};
