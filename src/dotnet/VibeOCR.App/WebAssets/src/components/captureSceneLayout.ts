/** 仅截图覆盖层的 typed bootstrap 提供，数值均为相对冻结虚拟桌面的物理像素。 */
export interface CaptureSceneGeometry {
  readonly x: number;
  readonly y: number;
  readonly width: number;
  readonly height: number;
  readonly desktopWidth: number;
  readonly desktopHeight: number;
  readonly initialTool?: string;
  readonly scrolling?: boolean;
}

/** 现场浮动工具的最小宽度预算（DIP，含右缘留白）：未实测前的左缘钳制
 *  依据。实测主排自然宽（measureCaptureTools）更大时以实测为准，
 *  保证常规/宽视口下主排整体单行可见、不出现水平滚动条；窄视口由主排
 *  响应式换行兜底（所有按钮仍完整可见可点）。 */
const TOOLS_WIDTH_BUDGET = 1200;
/** 工具栏右缘与视口的留白（与 CSS max-width 的 8px 一致）。 */
export const CAPTURE_TOOLS_MARGIN = 8;
/** 输出设置面板的翻转决策预算（换行后约 3 行控件的估算高度）。 */
const SETTINGS_PANEL_BUDGET = 132;

export function captureSceneStyle(
  geometry: CaptureSceneGeometry | undefined,
  viewportWidth: number,
  viewportHeight: number,
  measuredToolsHeight = 64,
  measuredToolsWidth?: number,
): Record<string, string> | undefined {
  if (!geometry) return undefined;
  if (geometry.scrolling && viewportWidth > 0 && viewportHeight > 0) {
    // Reserve space for the floating toolbar and a full-document navigator.
    const horizontal = geometry.width > geometry.height;
    const availableWidth = Math.max(1, viewportWidth - 32);
    const availableHeight = Math.max(
      1,
      viewportHeight - measuredToolsHeight - 40,
    );
    const overviewScale = Math.min(
      (horizontal ? availableWidth : Math.min(144, availableWidth / 5)) /
        geometry.width,
      (horizontal ? Math.min(88, availableHeight / 5) : availableHeight) /
        geometry.height,
    );
    const mapWidth = geometry.width * overviewScale;
    const mapHeight = geometry.height * overviewScale;
    const dx = horizontal ? 0 : mapWidth + 16;
    const dy = horizontal ? mapHeight + 16 : 0;
    const scale = Math.min(
      1,
      (horizontal ? availableHeight - dy : availableWidth - dx) /
        (horizontal ? geometry.height : geometry.width),
    );
    const width = Math.min(availableWidth - dx, geometry.width * scale);
    const height = Math.min(availableHeight - dy, geometry.height * scale);
    const x = (viewportWidth - width - dx) / 2;
    const y = 16 + (availableHeight - height - dy) / 2;
    return {
      ...captureSceneStyle(
        {
          x,
          y: y + dy,
          width,
          height,
          desktopWidth: viewportWidth,
          desktopHeight: viewportHeight,
        },
        viewportWidth,
        viewportHeight,
        measuredToolsHeight,
        measuredToolsWidth,
      ),
      "--overview-left": `${horizontal ? (viewportWidth - mapWidth) / 2 : x + width + 16}px`,
      "--overview-top": `${horizontal ? y : y + (height - mapHeight) / 2}px`,
      "--overview-width": `${mapWidth}px`,
      "--overview-height": `${mapHeight}px`,
      "--document-width": `${geometry.width * scale}px`,
    };
  }
  const values = [
    geometry.x,
    geometry.y,
    geometry.width,
    geometry.height,
    geometry.desktopWidth,
    geometry.desktopHeight,
  ];
  if (
    values.length !== 6 ||
    !values.every(Number.isFinite) ||
    geometry.x < 0 ||
    geometry.y < 0 ||
    geometry.width <= 0 ||
    geometry.height <= 0 ||
    geometry.desktopWidth <= 0 ||
    geometry.desktopHeight <= 0 ||
    geometry.x + geometry.width > geometry.desktopWidth ||
    geometry.y + geometry.height > geometry.desktopHeight ||
    viewportWidth <= 0 ||
    viewportHeight <= 0
  )
    return undefined;
  const sx = viewportWidth / geometry.desktopWidth;
  const sy = viewportHeight / geometry.desktopHeight;
  const x = geometry.x * sx,
    y = geometry.y * sy;
  const width = geometry.width * sx,
    height = geometry.height * sy;
  // 使用实际内容高度决定上下翻转；初帧预算在 ResizeObserver 回报后收敛。
  const toolHeight = Math.min(measuredToolsHeight, viewportHeight);
  const below = y + height + 8;
  const toolTop =
    below + toolHeight <= viewportHeight
      ? below
      : y >= toolHeight + 8
        ? y - toolHeight - 8
        : Math.max(0, viewportHeight - toolHeight);
  // 输出设置下拉：优先在覆盖层下方；选区几乎全屏、工具栏钉在视口底部时
  // 下方放不下，翻转到覆盖层上方；实际高度由 CSS max-height+滚动兑底。
  const settingsBelowTop = toolTop + toolHeight + 4;
  const settingsBelowFits =
    settingsBelowTop + SETTINGS_PANEL_BUDGET <= viewportHeight;
  const settingsTop = settingsBelowFits
    ? settingsBelowTop
    : Math.max(4, toolTop - 4 - SETTINGS_PANEL_BUDGET);
  const settingsMaxHeight = Math.max(
    48,
    settingsBelowFits
      ? viewportHeight - settingsTop - 8
      : toolTop - 4 - settingsTop,
  );
  // 左缘钳制：容器 max-width = 视口宽 - left - 留白，至少给足预算宽度；
  // 主排实测更宽时同步放大预算，让容器整体左移、主排保持单行；视口
  // 放不下时由主排响应式换行承接（不横向滚动）。
  const widthBudget = Math.max(
    TOOLS_WIDTH_BUDGET,
    (Number.isFinite(measuredToolsWidth) ? measuredToolsWidth! : 0) +
      CAPTURE_TOOLS_MARGIN,
  );
  return {
    "--capture-x": `${x}px`,
    "--capture-y": `${y}px`,
    "--capture-width": `${width}px`,
    "--capture-height": `${height}px`,
    "--capture-tools-left": `${Math.min(x, Math.max(0, viewportWidth - widthBudget))}px`,
    "--capture-tools-top": `${toolTop}px`,
    "--capture-tools-height": `${toolHeight}px`,
    "--capture-settings-top": `${settingsTop}px`,
    "--capture-settings-max-height": `${settingsMaxHeight}px`,
  };
}

function cssLength(value: string | undefined): number {
  const parsed = Number.parseFloat(value ?? "");
  return Number.isFinite(parsed) ? parsed : 0;
}

/** 元素的横向内边距与边框合计（DIP）。 */
function horizontalChrome(element: HTMLElement): number {
  const style = getComputedStyle(element);
  return (
    cssLength(style.paddingLeft) +
    cssLength(style.paddingRight) +
    cssLength(style.borderLeftWidth) +
    cssLength(style.borderRightWidth)
  );
}

/** 主排自然宽（含主排工具栏自身的内边距/边框）：换行/被拉伸后
 *  scrollWidth 只反映可视宽，故按其子项逐个累加，再加固定核心区与间距。 */
function measureSceneRowWidth(editor: HTMLElement): number | undefined {
  const scroll = editor.querySelector<HTMLElement>(".editor-scene-scroll");
  const core = editor.querySelector<HTMLElement>(".editor-scene-core");
  if (!scroll || !core) return undefined;
  let itemsWidth = 0;
  let count = 0;
  for (const group of scroll.children) {
    for (const item of group.children) {
      itemsWidth += item.getBoundingClientRect().width;
      count += 1;
    }
  }
  if (count === 0) return undefined;
  const itemsGap = cssLength(getComputedStyle(scroll).columnGap);
  const toolbar = scroll.parentElement;
  const toolbarGap = toolbar
    ? cssLength(getComputedStyle(toolbar).columnGap)
    : 0;
  const coreMargin = cssLength(getComputedStyle(core).marginLeft);
  const rowWidth =
    itemsWidth +
    itemsGap * Math.max(0, count - 1) +
    toolbarGap +
    coreMargin +
    core.getBoundingClientRect().width +
    (toolbar ? horizontalChrome(toolbar) : 0);
  return rowWidth > 0 ? rowWidth : undefined;
}

export interface CaptureToolsMeasure {
  /** 容器内容高（含溢出）加安全余量，供 --capture-tools-height 收敛。 */
  readonly height: number;
  /** 容器自然宽（DIP，含内边距/边框）；布局环境缺失时为 undefined。 */
  readonly width: number | undefined;
}

/** 现场工具栏容器实测：ResizeObserver 回调与提交后同步测量共用。 */
export function measureCaptureTools(editor: HTMLElement): CaptureToolsMeasure {
  const height = editor.scrollHeight + 2;
  const rowWidth = measureSceneRowWidth(editor);
  if (rowWidth === undefined) return { height, width: undefined };
  // 向上取整并留 1px：容器 max-content 与逐项累加存在亚像素差，宁可略宽
  // 也不要把本可单行的主排压回换行。
  return { height, width: Math.ceil(rowWidth + horizontalChrome(editor)) + 1 };
}
