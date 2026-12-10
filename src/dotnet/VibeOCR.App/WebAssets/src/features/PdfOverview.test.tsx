import {
  act,
  cleanup,
  fireEvent,
  render,
  screen,
  waitFor,
  within,
} from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { AppActions, AppViewState } from "../app/types";
import { PdfPage } from "./Pages";

const pdfBinding = {
  documentId: "abcdef0123456789abcdef0123456789",
  documentRevision: 8,
};

function setup(patch: Record<string, unknown> = {}) {
  const actions: AppActions & { run: ReturnType<typeof vi.fn> } = {
    registerPdfPreviewFlush: () => () => undefined,
    run: vi.fn().mockResolvedValue(true),
    navigate: vi.fn(),
    setTheme: vi.fn(),
  };
  const state: AppViewState = {
    connected: true,
    revision: 1,
    route: "pdf",
    theme: "light",
    capabilities: ["pdf.edit", "pdf.save", "pdf.rotate", "pdf.open"],
    runtimeLabel: "host",
    features: {
      pdf: {
        documentId: pdfBinding.documentId,
        sessionId: "doc-1",
        pageCount: 4,
        windowStart: 0,
        selectedPage: 0,
        selectedPages: [0],
        revision: 8,
        isModified: false,
        detectedCount: 4,
        textLayerCount: 1,
        canAddTextLayer: true,
        canInspectPage: true,
        canCorrectText: true,
        pages: [
          {
            index: 0,
            statusCode: "pdf.page.done",
            detected: true,
            hasTextLayer: true,
            addedThisSession: false,
            width: 612,
            height: 792,
            rotation: 0,
          },
          // 横向页：几何本身是横向，缩略图按真实比例变矮。
          {
            index: 1,
            statusCode: "pdf.page.done",
            detected: true,
            hasTextLayer: true,
            addedThisSession: true,
            width: 792,
            height: 612,
            rotation: 0,
          },
          // 竖向页旋转 90° 后显示为横向：宿主下发的 PDF width/height 是旋转后
          // 的展示尺寸，前端不再按 rotation 交换宽高。
          {
            index: 2,
            statusCode: "pdf.page.processing",
            detected: false,
            hasTextLayer: false,
            addedThisSession: false,
            width: 800,
            height: 600,
            rotation: 90,
          },
          { index: 3, statusCode: "pdf.page.none" },
        ],
        ...patch,
      },
    },
  };
  const view = render(<PdfPage viewState={state} actions={actions} />);
  return Object.assign(actions, {
    unmount: () => view.unmount(),
    updatePdf: (patch: Record<string, unknown>) =>
      view.rerender(
        <PdfPage
          viewState={{
            ...state,
            features: {
              ...state.features,
              pdf: {
                ...(state.features.pdf as Record<string, unknown>),
                ...patch,
              },
            },
          }}
          actions={actions}
        />,
      ),
  });
}

const pageButton = (index: number) =>
  document.querySelector<HTMLElement>(
    `li[data-page-index="${index}"] > button`,
  )!;
const overview = () =>
  document.querySelector<HTMLElement>(".pdf-overview-shell")!;
const workspace = () => document.querySelector<HTMLElement>(".pdf-workspace")!;
const viewport = () => screen.getByRole("region", { name: "高清 PDF 页面" });
const detailPanel = (page: number) =>
  screen.getByRole("region", { name: `第 ${page} 页 · 页面详情` });
const setCurrentPageCalls = (actions: { run: ReturnType<typeof vi.fn> }) =>
  actions.run.mock.calls
    .map(([command]) => command as Record<string, unknown>)
    .filter((command) => command.type === "pdf.setCurrentPage");
// 页详情挂载高清检查后，检查组件会自行上报 pdf.setPreviewPosition 等命令，
// 翻页断言只能看 pdf.setCurrentPage 的最后一次调用。
const lastCurrentPageCall = (actions: { run: ReturnType<typeof vi.fn> }) =>
  setCurrentPageCalls(actions).at(-1);

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  delete (document as { hasFocus?: () => boolean }).hasFocus;
});

describe("PDF overview compact thumbnails", () => {
  it("gives thumbnails the displayed page aspect so landscape pages take less vertical space", () => {
    setup();
    expect(pageButton(0).style.aspectRatio).toBe("612 / 792");
    expect(pageButton(1).style.aspectRatio).toBe("792 / 612");
    expect(pageButton(2).style.aspectRatio).toBe("800 / 600");
    // 缺几何时交给样式表默认竖向比例，不伪造尺寸。
    expect(pageButton(3).style.aspectRatio).toBe("");
    expect(pageButton(0).title).toBe(
      "第 1 页 · 已有文字层 / 来源未知 · 已完成 · 612 × 792 pt · 0°",
    );
    expect(pageButton(2).title).toBe(
      "第 3 页 · 检测中 · 处理中 · 800 × 600 pt · 90°",
    );
  });

  it("keeps the inspect/checkbox/move contracts and moves details out of the card text", () => {
    const actions = setup();
    const card = document.querySelector('li[data-page-index="0"]')!;
    expect(card).toHaveTextContent("已有文字层 / 来源未知");
    // 尺寸、页码前缀与处理状态文字退出卡片正文，只留在 title/aria 中。
    expect(card).not.toHaveTextContent("612 × 792");
    expect(card).not.toHaveTextContent("已完成");
    expect(
      within(card as HTMLElement).getByRole("button", { name: "检查第 1 页" }),
    ).toBeInTheDocument();
    within(card as HTMLElement).getByRole("button", {
      name: "第 1 页向后移动",
    });
    const checkbox = within(card as HTMLElement).getByLabelText("选择第 1 页");
    fireEvent.click(checkbox);
    expect(actions.run).toHaveBeenCalledWith({
      ...pdfBinding,
      type: "pdf.selectPage",
      page: 0,
      selected: false,
    });
    expect(document.querySelector('li[data-page-index="2"]')).toHaveClass(
      "is-processing",
    );
  });

  it("marks the page shown in the inspection as current", () => {
    setup();
    expect(document.querySelector('li[data-page-index="0"]')).toHaveClass(
      "is-current",
    );
    expect(document.querySelector('li[data-page-index="1"]')).not.toHaveClass(
      "is-current",
    );
  });
});

describe("PDF overview modes", () => {
  it("switches between thumbnails and the text-layer status grid with a legend", () => {
    const actions = setup();
    const thumbnails = screen.getByRole("button", { name: "缩略图" });
    const grid = screen.getByRole("button", { name: "状态格" });
    expect(thumbnails).toHaveAttribute("aria-pressed", "true");
    expect(
      screen.getByRole("list", { name: "PDF 页面缩略图" }),
    ).toBeInTheDocument();
    fireEvent.click(grid);
    expect(grid).toHaveAttribute("aria-pressed", "true");
    expect(thumbnails).toHaveAttribute("aria-pressed", "false");
    expect(
      screen.queryByRole("list", { name: "PDF 页面缩略图" }),
    ).not.toBeInTheDocument();
    const cells = screen.getByRole("list", { name: "PDF 页面文字层状态" });
    const first = within(cells).getByRole("button", {
      name: "第 1 页，已勾选，已有文字层 / 来源未知，已完成",
    });
    expect(first).toHaveClass("tone-native");
    expect(first).toHaveAttribute("aria-current", "true");
    expect(
      within(cells).getByRole("button", {
        name: "第 2 页，本次 OCR 文字层，已完成",
      }),
    ).toHaveClass("tone-ocr");
    expect(
      within(cells).getByRole("button", {
        name: "第 3 页，检测中，处理中",
      }),
    ).toHaveClass("tone-pending");
    expect(
      within(cells).getByRole("button", {
        name: "第 4 页，检测中，未处理",
      }),
    ).toHaveClass("tone-pending");
    const legend = screen.getByLabelText("状态格图例");
    for (const label of [
      "已有文字层 / 来源未知",
      "本次 OCR 文字层",
      "无文字层",
      "待检测",
      "失败",
    ])
      expect(legend).toHaveTextContent(label);
    // 单击仍是预览当前页；选中状态写进可访问名称。
    fireEvent.click(within(cells).getByRole("button", { name: /^第 3 页/ }));
    expect(lastCurrentPageCall(actions)).toEqual({
      ...pdfBinding,
      type: "pdf.setCurrentPage",
      page: 2,
    });
    fireEvent.click(thumbnails);
    expect(
      screen.getByRole("list", { name: "PDF 页面缩略图" }),
    ).toBeInTheDocument();
  });

  it("marks failed pages with the failed tone and label", () => {
    setup({
      pages: [
        {
          index: 0,
          statusCode: "pdf.page.failed",
          detected: true,
          hasTextLayer: false,
        },
      ],
    });
    fireEvent.click(screen.getByRole("button", { name: "状态格" }));
    const cell = within(
      screen.getByRole("list", { name: "PDF 页面文字层状态" }),
    ).getByRole("button", { name: /^第 1 页/ });
    expect(cell).toHaveClass("tone-failed");
  });

  it("selects pages from the grid with Space or Ctrl+click without changing the current page", () => {
    const actions = setup();
    fireEvent.click(screen.getByRole("button", { name: "状态格" }));
    const cell = within(
      screen.getByRole("list", { name: "PDF 页面文字层状态" }),
    ).getByRole("button", { name: /^第 2 页/ });
    fireEvent.keyDown(cell, { key: " " });
    fireEvent.keyUp(cell, { key: " " });
    expect(actions.run).toHaveBeenLastCalledWith({
      ...pdfBinding,
      type: "pdf.selectPage",
      page: 1,
      selected: true,
    });
    actions.updatePdf({ selectedPages: [0, 1] });
    fireEvent.click(cell, { ctrlKey: true });
    expect(actions.run).toHaveBeenLastCalledWith({
      ...pdfBinding,
      type: "pdf.selectPage",
      page: 1,
      selected: false,
    });
    expect(setCurrentPageCalls(actions)).toEqual([]);
    expect(
      within(
        screen.getByRole("list", { name: "PDF 页面文字层状态" }),
      ).getByRole("button", {
        name: "第 2 页，已勾选，本次 OCR 文字层，已完成",
      }),
    ).toBeInTheDocument();
  });

  it("does not request thumbnails while the status grid is shown", async () => {
    const observed: Element[] = [];
    let callback: ((entries: unknown[]) => void) | undefined;
    vi.stubGlobal(
      "IntersectionObserver",
      class {
        constructor(cb: (entries: unknown[]) => void) {
          callback = cb;
        }
        observe(element: Element) {
          observed.push(element);
        }
        unobserve() {}
        disconnect() {}
        takeRecords() {
          return [];
        }
      },
    );
    const actions = setup({ canDemandPages: true, documentId: "doc-1" });
    await waitFor(() => expect(observed.length).toBeGreaterThan(0));
    act(() => callback?.([{ target: observed[0], isIntersecting: true }]));
    await waitFor(() =>
      expect(
        actions.run.mock.calls
          .map(([command]) => command as Record<string, unknown>)
          .filter((command) => command.type === "pdf.setDemand")
          .at(-1)!.visiblePages,
      ).toEqual([0]),
    );
    fireEvent.click(screen.getByRole("button", { name: "状态格" }));
    await waitFor(() =>
      expect(
        actions.run.mock.calls
          .map(([command]) => command as Record<string, unknown>)
          .filter((command) => command.type === "pdf.setDemand")
          .at(-1)!.visiblePages,
      ).toEqual([]),
    );
  });
});

describe("PDF page detail", () => {
  it("enters from a double-click in either overview mode and returns to the overview", async () => {
    Object.defineProperty(document, "hasFocus", {
      configurable: true,
      value: () => true,
    });
    const actions = setup();
    // 高清检查只在页详情里挂载，总览模式下不存在视口。
    expect(
      screen.queryByRole("region", { name: "高清 PDF 页面" }),
    ).not.toBeInTheDocument();
    pageButton(1).focus();
    fireEvent.doubleClick(pageButton(1));
    expect(lastCurrentPageCall(actions)).toEqual({
      ...pdfBinding,
      type: "pdf.setCurrentPage",
      page: 1,
    });
    expect(workspace()).toHaveClass("is-detail");
    expect(overview()).toHaveAttribute("hidden");
    // 详情：总览不再占 Tab 顺序，视口获得焦点；返回入口在详情面板标题行
    // （面板内第一个按钮），高清操作行从翻页按钮开始。
    // 详情面板标题跟随宿主确认的当前页：双击只派发命令，宿主未回报前仍是第 1 页。
    expect(overview().hidden).toBe(true);
    expect(document.activeElement).toBe(viewport());
    const back = screen.getByRole("button", { name: "返回总览" });
    expect(within(detailPanel(1)).getAllByRole("button")[0]).toBe(back);
    const tools = screen.getByLabelText("高清页面操作");
    expect(
      within(tools).queryByRole("button", { name: "返回总览" }),
    ).toBeNull();
    expect(within(tools).getAllByRole("button")[0]).toHaveAccessibleName(
      "上一页",
    );
    // 详情内 PageUp/PageDown 以宿主当前页为基准翻页，Esc 返回总览。
    actions.updatePdf({ selectedPage: 1 });
    fireEvent.keyDown(window, { key: "PageDown" });
    expect(lastCurrentPageCall(actions)).toEqual({
      ...pdfBinding,
      type: "pdf.setCurrentPage",
      page: 2,
    });
    fireEvent.keyDown(window, { key: "Escape" });
    await waitFor(() => expect(workspace()).not.toHaveClass("is-detail"));
    expect(overview().hidden).toBe(false);
    expect(
      screen.queryByRole("button", { name: "返回总览" }),
    ).not.toBeInTheDocument();
    expect(
      screen.queryByRole("region", { name: "高清 PDF 页面" }),
    ).not.toBeInTheDocument();
    // 焦点回到总览里宿主确认的当前页（上面的 PageDown 只派发了命令，宿主仍报第 2 页）。
    await waitFor(() => expect(pageButton(1)).toHaveFocus());
    fireEvent.click(screen.getByRole("button", { name: "状态格" }));
    const cell = within(
      screen.getByRole("list", { name: "PDF 页面文字层状态" }),
    ).getByRole("button", { name: /^第 3 页/ });
    fireEvent.doubleClick(cell);
    expect(lastCurrentPageCall(actions)).toEqual({
      ...pdfBinding,
      type: "pdf.setCurrentPage",
      page: 2,
    });
    expect(workspace()).toHaveClass("is-detail");
    fireEvent.click(screen.getByRole("button", { name: "返回总览" }));
    await waitFor(() => expect(workspace()).not.toHaveClass("is-detail"));
    expect(overview().hidden).toBe(false);
  });

  it("enters with Shift+Enter and moves focus with arrow keys between pages", () => {
    const actions = setup();
    pageButton(0).focus();
    fireEvent.keyDown(pageButton(0), { key: "ArrowRight" });
    expect(document.activeElement).toBe(pageButton(1));
    fireEvent.keyDown(pageButton(1), { key: "Enter", shiftKey: true });
    expect(lastCurrentPageCall(actions)).toEqual({
      ...pdfBinding,
      type: "pdf.setCurrentPage",
      page: 1,
    });
    expect(workspace()).toHaveClass("is-detail");
    expect(viewport()).toHaveFocus();
  });

  it("ignores detail shortcuts without focus, in text controls and outside detail", () => {
    Object.defineProperty(document, "hasFocus", {
      configurable: true,
      value: () => false,
    });
    const actions = setup();
    // 总览模式下 PageDown 不触发文档级翻页。
    fireEvent.keyDown(window, { key: "PageDown" });
    expect(setCurrentPageCalls(actions)).toEqual([]);
    // 双击本身发送一次 setCurrentPage。
    fireEvent.doubleClick(pageButton(0));
    expect(setCurrentPageCalls(actions)).toHaveLength(1);
    // 页面未持有焦点（后台/最小化）时详情内的翻页键同样不触发。
    fireEvent.keyDown(window, { key: "PageDown" });
    expect(setCurrentPageCalls(actions)).toHaveLength(1);
    Object.defineProperty(document, "hasFocus", {
      configurable: true,
      value: () => true,
    });
    fireEvent.keyDown(window, { key: "PageDown" });
    expect(setCurrentPageCalls(actions)).toHaveLength(2);
    const input = screen.getByLabelText("跳转到第几页");
    fireEvent.keyDown(input, { key: "PageDown" });
    expect(setCurrentPageCalls(actions)).toHaveLength(2);
  });

  it("jumps to a typed page only when it is inside the document", () => {
    const actions = setup();
    // 跳页框位于页详情的高清操作行。
    fireEvent.doubleClick(pageButton(0));
    const input = screen.getByLabelText("跳转到第几页");
    const jump = screen.getByRole("button", { name: "跳转" });
    expect(jump).toBeDisabled();
    fireEvent.change(input, { target: { value: "3" } });
    expect(jump).toBeEnabled();
    fireEvent.click(jump);
    expect(lastCurrentPageCall(actions)).toEqual({
      ...pdfBinding,
      type: "pdf.setCurrentPage",
      page: 2,
    });
    expect((input as HTMLInputElement).value).toBe("");
    fireEvent.change(input, { target: { value: "99" } });
    expect(jump).toBeDisabled();
    fireEvent.keyDown(input, { key: "Enter" });
    // 双击进入详情一次 + 跳转一次；越界回车不发出命令。
    expect(setCurrentPageCalls(actions)).toHaveLength(2);
    // 页位标签跟随宿主确认的当前页，而不是输入框里的数字。
    expect(viewport().parentElement).toHaveTextContent("第 1 / 4 页");
    actions.updatePdf({ selectedPage: 2 });
    expect(viewport().parentElement).toHaveTextContent("第 3 / 4 页");
  });

  it("offers the same jump in the fallback navigation when page inspection is unavailable", () => {
    const actions = setup({ canInspectPage: false });
    fireEvent.doubleClick(pageButton(0));
    expect(
      screen.queryByRole("region", { name: "高清 PDF 页面" }),
    ).not.toBeInTheDocument();
    const form = document.querySelector<HTMLFormElement>(
      ".pdf-fallback-navigation",
    )!;
    const input = within(form).getByLabelText("跳转到第几页");
    expect(input).toHaveValue(1);
    expect(input).toHaveAttribute("min", "1");
    expect(input).toHaveAttribute("max", "4");
    fireEvent.change(input, { target: { value: "3" } });
    fireEvent.submit(form);
    expect(lastCurrentPageCall(actions)).toEqual({
      ...pdfBinding,
      type: "pdf.setCurrentPage",
      page: 2,
    });
    within(form).getByRole("button", { name: "上一页" });
    within(form).getByRole("button", { name: "下一页" });
  });
});

describe("PDF text layer information", () => {
  it("keeps current page blocks editable when the original result is unavailable", async () => {
    setup({
      pages: [
        {
          index: 0,
          statusCode: "pdf.page.done",
          detected: true,
          hasTextLayer: true,
          structuredResultUnavailable: true,
        },
      ],
      pageInspect: {
        url: "workbench://inspect/0",
        mediaType: "application/json",
        byteLength: 10,
      },
    });
    let finish!: (value: unknown) => void;
    const fetchMock = vi.fn().mockImplementation(async () => ({
      ok: true,
      json: () =>
        new Promise((resolve) => {
          finish = resolve;
        }),
    }));
    vi.stubGlobal("fetch", fetchMock);
    // 高清检查与「文字层信息」入口都只在页详情里。
    expect(
      screen.queryByRole("button", { name: "文字层信息" }),
    ).not.toBeInTheDocument();
    fireEvent.doubleClick(pageButton(0));
    expect(
      within(detailPanel(1)).getByText(
        "原始识别结果不可用，运行时记录可能已过期。",
      ),
    ).toBeVisible();
    expect(fetchMock).toHaveBeenCalledWith(
      "workbench://inspect/0",
      expect.objectContaining({ cache: "no-store" }),
    );
    fireEvent.click(screen.getByRole("button", { name: "文字层信息" }));
    expect(screen.getByRole("button", { name: "文字层信息" })).toHaveAttribute(
      "aria-expanded",
      "true",
    );
    await waitFor(() => expect(finish).toBeTypeOf("function"));
    await act(async () => {
      finish({
        page: 0,
        ocr_blocks: [
          {
            index: 0,
            text: "HELLO",
            bbox: [100, 100, 300, 200],
            score: 0.97,
            score_unknown: false,
            is_manually_edited: true,
          },
        ],
        native_lines: [{ text_preview: "NATIVE", bbox: [100, 300, 300, 400] }],
      });
    });
    const info = screen.getByRole("region", { name: "文字层信息" });
    expect(info).toHaveTextContent(
      "共 2 块 · OCR 1 · 已有文字层 1 · 人工修改 1 · 平均置信度 97%",
    );
    expect(
      within(info).getByRole("button", { name: /HELLO/ }),
    ).toHaveTextContent("OCR97%人工修改HELLO");
    fireEvent.click(within(info).getByRole("button", { name: /HELLO/ }));
    expect(screen.getByLabelText("校正文字")).toHaveValue("HELLO");
    expect(within(info).getByRole("button", { name: /HELLO/ })).toHaveAttribute(
      "aria-current",
      "true",
    );
    fireEvent.click(screen.getByRole("button", { name: "文字层信息" }));
    expect(
      screen.queryByRole("region", { name: "文字层信息" }),
    ).not.toBeInTheDocument();
  });
});

describe("PDF progress shows host values", () => {
  it("presents the real current/total ratio for save and the host summary", () => {
    setup({
      isBusy: true,
      phase: "save",
      progressCurrent: 3,
      progressTotal: 12,
      summary: "已纠正 3 页、无需处理 1 页、失败 0 页、未处理 0 页",
    });
    const banner = document.querySelector<HTMLElement>(".pdf-busy")!;
    expect(banner).toHaveTextContent("保存 · 3/12（25%）");
    expect(banner).toHaveTextContent(
      "已纠正 3 页、无需处理 1 页、失败 0 页、未处理 0 页",
    );
    const bar = within(banner).getByRole("progressbar");
    expect(bar).toHaveAttribute("aria-valuenow", "0.25");
    expect(bar).toHaveAttribute("aria-label", "保存 · 3/12（25%）");
  });

  it("never fabricates 0/0 when the host has no denominator and clamps only the bar", () => {
    setup({
      isBusy: true,
      phase: "write",
      progressCurrent: 0,
      progressTotal: 0,
    });
    const banner = document.querySelector<HTMLElement>(".pdf-busy")!;
    expect(banner).toHaveTextContent("写入文字层");
    expect(banner).not.toHaveTextContent("0/0");
    expect(within(banner).getByRole("progressbar")).not.toHaveAttribute(
      "aria-valuenow",
    );
    cleanup();
    // 宿主计数越界：文字仍是真实值，进度条被夹到范围内。
    setup({
      isBusy: true,
      phase: "ocr",
      progressCurrent: 130,
      progressTotal: 129,
    });
    expect(document.querySelector(".pdf-busy")).toHaveTextContent(
      "识别 · 130/129（100%）",
    );
    expect(
      within(document.querySelector<HTMLElement>(".pdf-busy")!).getByRole(
        "progressbar",
      ),
    ).toHaveAttribute("aria-valuenow", "1");
  });
});
