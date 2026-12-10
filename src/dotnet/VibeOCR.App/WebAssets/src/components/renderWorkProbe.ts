type RenderWorkPhase =
  | "canvas.preview"
  | "result.parse"
  | "result.grid"
  | "result.formula"
  | "export.draw"
  | "export.compose"
  | "export.copy"
  | "export.encode";

type RenderProbeWindow = Window & {
  __VIBEOCR_RENDER_WORK__?: (phase: RenderWorkPhase, elapsedMs: number) => void;
};

// 浏览器/打包宿主只在隔离测量时安装记录器。常规交互不读时钟、不保留采样。
export function renderWorkStart(): number | undefined {
  if ((window as RenderProbeWindow).__VIBEOCR_RENDER_WORK__)
    return performance.now();
}

export function renderWorkEnd(
  phase: RenderWorkPhase,
  started: number | undefined,
): void {
  if (started !== undefined)
    (window as RenderProbeWindow).__VIBEOCR_RENDER_WORK__?.(
      phase,
      performance.now() - started,
    );
}
