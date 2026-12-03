import { defineConfig } from "@playwright/test";

const previewPort = Number(process.env.VIBEOCR_WEB_E2E_PORT ?? 4174);
if (!Number.isInteger(previewPort) || previewPort < 1 || previewPort > 65535) {
  throw new Error("VIBEOCR_WEB_E2E_PORT must be an integer from 1 to 65535");
}
const previewURL = `http://127.0.0.1:${previewPort}`;

export default defineConfig({
  testDir: "./e2e",
  fullyParallel: true,
  forbidOnly: true,
  retries: 0,
  workers: 2,
  reporter: "line",
  expect: {
    toHaveScreenshot: { animations: "disabled", maxDiffPixelRatio: 0.002 },
  },
  use: {
    baseURL: previewURL,
    // 视觉快照必须可复现：系统 Edge 会在开发机与 runner 之间自动分叉
    // （基线由 Edge 155 生成、CI runner 是 Edge 154，文字光栅化差异导致
    // 快照 13% 假差异），因此使用随 npm 锁定版本的 bundled Chromium。
    launchOptions: {
      // shortcut: 绕过 Chromium 153 Windows 端口随机化缺陷，上游修复后移除：https://issues.chromium.org/issues/572515601
      args:
        process.platform === "win32"
          ? [
              // 同名参数会覆盖 Playwright 1.65 的默认值；保留它们并由浏览器契约检查漂移。
              `--disable-features=${[
                "AvoidUnnecessaryBeforeUnloadCheckSync",
                "DestroyProfileOnBrowserClose",
                "HttpsUpgrades",
                "HttpsFirstBalancedModeAutoEnable",
                "LensOverlay",
                "MediaRouter",
                "PaintHolding",
                "ThirdPartyStoragePartitioning",
                "AvoidCorsURLLoaderRestartOnRedirect",
                "TcpPortRandomizationWin",
                "OptimizationHints",
                "NetworkTimeServiceQuerying",
                "AimEnabled",
                "PreconnectToSearch",
                "msForceBrowserSignIn",
                "msEdgeUpdateLaunchServicesPreferredVersion",
              ].join(",")}`,
            ]
          : [],
    },
    colorScheme: "light",
    reducedMotion: "reduce",
    screenshot: "only-on-failure",
    trace: "retain-on-failure",
  },
  webServer: {
    // e2e 运行预构建生产资产；构建在 npm script 层完成（fail-closed），
    // webServer 30s 预算只覆盖静态 preview 服务就绪，不掩盖构建/启动故障。
    command: `npm run preview -- --host 127.0.0.1 --port ${previewPort} --strictPort`,
    url: previewURL,
    reuseExistingServer: false,
    timeout: 30_000,
  },
});
