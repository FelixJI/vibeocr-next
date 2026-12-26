import {
  act,
  cleanup,
  fireEvent,
  render,
  screen,
  waitFor,
  within,
} from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { PdfActionIntent } from "../app/actions";
import type { PdfPageActions } from "../app/types";
import { PdfInspection } from "./PdfInspection";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});
const ocr = {
  index: 2,
  text: "原文",
  bbox: [100, 200, 700, 300],
  score: 0,
  score_unknown: true,
  is_manually_edited: true,
};
function props() {
  const actions: PdfPageActions & { run: ReturnType<typeof vi.fn> } = {
    run: vi.fn().mockResolvedValue(true),
    navigate: vi.fn(),
    setTheme: vi.fn(),
  };
  return {
    page: 0,
    count: 3,
    revision: 7,
    sessionId: "doc-7",
    preview: { url: "/hd.png" },
    inspect: { url: "/inspect.json" },
    status: "pdf.inspect.ready",
    busy: false,
    canEdit: true,
    actions,
  };
}
function resource(payload: unknown) {
  vi.stubGlobal(
    "fetch",
    vi.fn().mockResolvedValue({ ok: true, json: async () => payload }),
  );
}
describe("PDF HD inspection", () => {
  it("scales display coordinates once and submits the exact session/revision/block/old text", async () => {
    resource({ page: 0, ocr_blocks: [ocr] });
    const value = props();
    render(<PdfInspection {...value} />);
    const block = await screen.findByRole("button", {
      name: /OCR · 置信度未知 · 人工修改 · 原文/,
    });
    expect(block).toHaveStyle({
      left: "10%",
      top: "20%",
      width: "60%",
      height: "10%",
    });
    expect(screen.getByAltText("当前第 1 页高清预览")).toHaveAttribute(
      "src",
      "/hd.png",
    );
    fireEvent.click(block);
    fireEvent.change(screen.getByLabelText("校正文字"), {
      target: { value: "校正 English LONGTAIL" },
    });
    fireEvent.click(screen.getByRole("button", { name: "提交校正" }));
    expect(value.actions.run).toHaveBeenCalledWith({
      type: "pdf.updateBlockText",
      sessionId: "doc-7",
      revision: 7,
      page: 0,
      blockIndex: 2,
      expectedOldText: "原文",
      newText: "校正 English LONGTAIL",
    });
    await waitFor(() =>
      expect(screen.queryByLabelText("校正文字")).not.toBeInTheDocument(),
    );
  });
  it("keeps a rejected draft, cancels it without a write and hides only UI boxes", async () => {
    resource({ page: 0, ocr_blocks: [ocr] });
    const value = props();
    value.actions.run.mockResolvedValue(false);
    render(<PdfInspection {...value} />);
    fireEvent.click(
      await screen.findByRole("button", { name: /人工修改 · 原文/ }),
    );
    fireEvent.change(screen.getByLabelText("校正文字"), {
      target: { value: "新稿" },
    });
    fireEvent.click(screen.getByRole("button", { name: "提交校正" }));
    await screen.findByText(/校正未确认/);
    expect(screen.getByLabelText("校正文字")).toHaveValue("新稿");
    value.actions.run.mockClear();
    fireEvent.click(screen.getByRole("button", { name: "取消校正" }));
    await waitFor(() => expect(value.actions.run).toHaveBeenCalled());
    expect(
      value.actions.run.mock.calls.every(
        ([command]) => command.type === "pdf.setPreviewPosition",
      ),
    ).toBe(true);
    await waitFor(() =>
      expect(value.actions.run).toHaveBeenCalledWith(
        expect.objectContaining({
          type: "pdf.setPreviewPosition",
          position: expect.objectContaining({ draft: "" }),
        }),
      ),
    );
    fireEvent.click(screen.getByRole("checkbox", { name: "显示文字框" }));
    expect(
      screen.queryByRole("button", { name: /人工修改 · 原文/ }),
    ).not.toBeInTheDocument();
    expect(screen.getByAltText("当前第 1 页高清预览")).toBeInTheDocument();
  });
  it("shows native source and unknown confidence without allowing fake editing", async () => {
    resource({
      page: 0,
      native_lines: [{ text_preview: "native", bbox: [0, 0, 900, 100] }],
    });
    render(<PdfInspection {...props()} />);
    fireEvent.click(
      await screen.findByRole("button", {
        name: /已有 PDF 文字层 \/ 来源未知 · 置信度未知 · native/,
      }),
    );
    expect(screen.queryByLabelText("校正文字")).not.toBeInTheDocument();
    expect(screen.getByText(/仅检查/)).toBeInTheDocument();
  });
  it("retains confirmed boxes until refresh replaces the inspection resource", async () => {
    resource({ page: 0, ocr_blocks: [ocr] });
    const value = props();
    const view = render(<PdfInspection {...value} />);
    await screen.findByRole("button", {
      name: /OCR · 置信度未知 · 人工修改 · 原文/,
    });
    // 刷新入口常驻（不只在失败态出现），忙态禁用。
    expect(screen.getByRole("button", { name: "刷新预览" })).toBeEnabled();
    view.rerender(
      <PdfInspection {...value} inspect={{ ...value.inspect }} busy />,
    );
    expect(screen.getByRole("button", { name: "刷新预览" })).toBeDisabled();
    view.rerender(<PdfInspection {...value} />);
    expect(fetch).toHaveBeenCalledTimes(1);
    fireEvent.click(screen.getByRole("button", { name: "刷新预览" }));
    expect(value.actions.run).toHaveBeenLastCalledWith({
      type: "pdf.retryPageInspect",
    });
    // 请求仍在途或只修复预览时，保留当前有效文字框。宿主撤下旧检查资源才清框。
    expect(
      screen.queryByRole("button", {
        name: /OCR · 置信度未知 · 人工修改 · 原文/,
      }),
    ).toBeInTheDocument();
    view.rerender(<PdfInspection {...value} inspect={undefined} />);
    expect(
      screen.queryByRole("button", {
        name: /OCR · 置信度未知 · 人工修改 · 原文/,
      }),
    ).toBeNull();
    view.rerender(
      <PdfInspection {...value} inspect={{ url: "/inspect-2.json" }} />,
    );
    expect(
      await screen.findByRole("button", {
        name: /OCR · 置信度未知 · 人工修改 · 原文/,
      }),
    ).toBeInTheDocument();
  });
  it("rejects a mismatched page, retries resource failures and supports keyboard paging/zoom", async () => {
    resource({ page: 1, ocr_blocks: [ocr] });
    const value = props();
    render(<PdfInspection {...value} />);
    await screen.findByText("文字框读取失败，请重试当前页。");
    fireEvent.click(screen.getByRole("button", { name: "重试当前页" }));
    expect(value.actions.run).toHaveBeenLastCalledWith({
      type: "pdf.retryPageInspect",
    });
    const region = screen.getByRole("region", { name: "高清 PDF 页面" });
    fireEvent.keyDown(region, { key: "PageDown" });
    expect(value.actions.run).toHaveBeenLastCalledWith({
      type: "pdf.setCurrentPage",
      page: 1,
    });
    fireEvent.click(screen.getByRole("button", { name: "100%" }));
    fireEvent.keyDown(region, { key: "+" });
    expect(screen.getByText("125%")).toBeInTheDocument();
    fireEvent.keyDown(region, { key: "ArrowRight" });
    expect(region.scrollLeft).toBe(60);
  });
  it("ignores a late fetch after a page switch and discards the previous draft", async () => {
    let finish: (value: unknown) => void = () => undefined;
    vi.stubGlobal(
      "fetch",
      vi
        .fn()
        .mockImplementationOnce(
          () =>
            new Promise((resolve) => {
              finish = resolve;
            }),
        )
        .mockResolvedValue({
          ok: true,
          json: async () => ({ page: 1, native_lines: [] }),
        }),
    );
    const value = props();
    const view = render(<PdfInspection key="page0" {...value} />);
    view.rerender(
      <PdfInspection
        key="page1"
        {...value}
        page={1}
        inspect={{ url: "/inspect-1.json" }}
      />,
    );
    finish({ ok: true, json: async () => ({ page: 0, ocr_blocks: [ocr] }) });
    await waitFor(() =>
      expect(screen.getByAltText("当前第 2 页高清预览")).toBeInTheDocument(),
    );
    expect(
      screen.queryByRole("button", { name: /人工修改 · 原文/ }),
    ).not.toBeInTheDocument();
  });
});

describe("PDF 当前页低置信核对", () => {
  const low = { ...ocr, score_unknown: false, is_manually_edited: false };
  const first = { ...low, index: 71, score: 0.7999 };
  const next = "下一个低置信文字块";
  const previous = "上一个低置信文字块";
  const button = (name: string) => screen.getByRole("button", { name });
  const active = () => document.querySelector(".pdf-text-box.selected");

  it("临界低分在原图、列表和校正区都不会被舍入成阈值", async () => {
    resource({
      page: 0,
      ocr_blocks: [first, { ...low, index: 4, score: 0.8, text: "阈值" }],
    });
    render(<PdfInspection {...props()} layerInfoOpen />);
    fireEvent.click(await screen.findByRole("button", { name: next }));
    expect(active()).toHaveAccessibleName(/低于 80%/);
    expect(
      screen.getByText(/OCR · 置信度 低于 80% · 原文/),
    ).toBeInTheDocument();
    const list = within(screen.getByRole("region", { name: "文字层信息" }));
    expect(list.getByRole("button", { name: /原文/ })).toHaveTextContent(
      "低于 80%",
    );
    expect(list.getByRole("button", { name: /阈值/ })).toHaveTextContent("80%");
    expect(list.getByRole("button", { name: /阈值/ })).not.toHaveTextContent(
      "低于",
    );
  });

  it("按已加载顺序循环，手选为锚点，重复文本按宿主编号校正", async () => {
    resource({
      page: 0,
      ocr_blocks: [
        first,
        { ...low, index: 4, score: 0.8, text: "阈值" },
        { ...low, index: 8, score_unknown: true },
        { ...low, index: 1, score_unknown: undefined },
        { ...low, index: 6, is_manually_edited: true },
        low,
      ],
      native_lines: [
        {
          text_preview: "原文",
          bbox: low.bbox,
          score: 0,
          score_unknown: false,
        },
      ],
    });
    const value = props();
    render(<PdfInspection {...value} />);
    await screen.findByText(/本页未修订低置信 2 块/);
    fireEvent.click(button(previous));
    expect(active()).toHaveAttribute("data-block-index", "2");
    fireEvent.click(button(next));
    expect(active()).toHaveAttribute("data-block-index", "71");
    fireEvent.click(screen.getByRole("button", { name: /阈值/ }));
    fireEvent.click(button(previous));
    expect(active()).toHaveAttribute("data-block-index", "71");
    fireEvent.click(button(previous));
    expect(active()).toHaveAttribute("data-block-index", "2");
    fireEvent.change(screen.getByLabelText("校正文字"), {
      target: { value: "更正" },
    });
    fireEvent.click(button("提交校正"));
    await waitFor(() => expect(active()).toBeNull());
    expect(value.actions.run).toHaveBeenCalledWith({
      type: "pdf.updateBlockText",
      sessionId: "doc-7",
      revision: 7,
      page: 0,
      blockIndex: 2,
      expectedOldText: "原文",
      newText: "更正",
    });
  });

  it("刷新后不将旧目标带入复用编号的新块，截断文字只能核对", async () => {
    const value = props();
    resource({ page: 0, ocr_blocks: [low] });
    const view = render(
      <PdfInspection {...value} position={{ showBoxes: false }} />,
    );
    fireEvent.click(await screen.findByRole("button", { name: next }));
    expect(active()).toHaveAttribute("data-block-index", "2");
    resource({
      page: 0,
      ocr_blocks: [{ ...low, text: "新文本", text_truncated: true }],
    });
    view.rerender(<PdfInspection {...value} inspect={{ url: "/new.json" }} />);
    await screen.findByText(/本页已加载.*低置信 1 块/);
    expect(active()).toBeNull();
    fireEvent.click(button(next));
    expect(screen.getByText(/不能用预览提交校正/)).toBeInTheDocument();
    expect(
      screen.queryByRole("button", { name: "校正此块" }),
    ).not.toBeInTheDocument();
    expect(screen.queryByLabelText("校正文字")).not.toBeInTheDocument();
  });

  it("同页刷新复用块编号时保留草稿与原文，禁止用旧稿覆盖新块", async () => {
    const value = props();
    resource({ page: 0, ocr_blocks: [low] });
    const view = render(<PdfInspection {...value} />);
    fireEvent.click(await screen.findByRole("button", { name: next }));
    fireEvent.change(screen.getByLabelText("校正文字"), {
      target: { value: "未提交的旧稿" },
    });
    view.rerender(<PdfInspection {...value} inspect={undefined} />);
    await waitFor(() =>
      expect(value.actions.run).toHaveBeenLastCalledWith(
        expect.objectContaining({
          type: "pdf.setPreviewPosition",
          position: expect.objectContaining({
            block: 2,
            originalText: "原文",
            draft: "未提交的旧稿",
          }),
        }),
      ),
    );
    resource({ page: 0, ocr_blocks: [{ ...low, text: "同编号新块" }, first] });
    view.rerender(<PdfInspection {...value} inspect={{ url: "/new.json" }} />);
    await screen.findByText(/本页未修订低置信 2 块/);
    expect(active()).toBeNull();
    fireEvent.click(button(next));
    expect(screen.getByLabelText("校正文字")).toHaveValue("未提交的旧稿");
    expect(
      screen.queryByRole("button", { name: "提交校正" }),
    ).not.toBeInTheDocument();
    expect(screen.getByText(/无法确认原文字块/)).toBeInTheDocument();
    expect(
      value.actions.run.mock.calls.every(
        ([a]) => a.type === "pdf.setPreviewPosition",
      ),
    ).toBe(true);
    fireEvent.click(button("取消校正"));
    fireEvent.click(button(next));
    expect(screen.getByLabelText("校正文字")).toHaveValue("同编号新块");
  });

  it("不跨过已清空、提交中或被拒绝的草稿", async () => {
    resource({ page: 0, ocr_blocks: [first, low] });
    const value = props();
    let finish!: (ok: boolean) => void;
    value.actions.run.mockImplementation((action: PdfActionIntent) =>
      action.type === "pdf.updateBlockText"
        ? new Promise<boolean>((resolve) => {
            finish = resolve;
          })
        : Promise.resolve(true),
    );
    render(<PdfInspection {...value} />);
    fireEvent.click(await screen.findByRole("button", { name: next }));
    const draft = screen.getByLabelText("校正文字");
    fireEvent.change(draft, { target: { value: "" } });
    fireEvent.click(button(next));
    expect(draft).toHaveValue("");
    expect(screen.getByText(/草稿已保留/)).toBeInTheDocument();
    fireEvent.change(draft, { target: { value: "更正" } });
    fireEvent.click(button("提交校正"));
    expect(button(previous)).toBeDisabled();
    expect(active()).toHaveAttribute("data-block-index", "71");
    await act(async () => finish(false));
    fireEvent.click(button(previous));
    expect(screen.getByText(/校正未确认/)).toBeInTheDocument();
    expect(active()).toHaveAttribute("data-block-index", "71");
    expect(draft).toHaveValue("更正");
    expect(
      value.actions.run.mock.calls.filter(
        ([a]) => a.type === "pdf.updateBlockText",
      ),
    ).toHaveLength(1);
  });

  it("区分资源未就绪、截断和无目标，保留只读边界并忽略被替换的响应", async () => {
    const value = { ...props(), canEdit: false };
    let finish!: (response: unknown) => void;
    vi.stubGlobal(
      "fetch",
      vi
        .fn()
        .mockImplementationOnce(
          () =>
            new Promise((resolve) => {
              finish = resolve;
            }),
        )
        .mockResolvedValueOnce({
          ok: true,
          json: async () => ({ page: 0, truncated: true, ocr_blocks: [low] }),
        })
        .mockResolvedValueOnce({
          ok: true,
          json: async () => ({ page: 0, ocr_blocks: [] }),
        }),
    );
    const view = render(<PdfInspection {...value} />);
    expect(screen.queryByText(/低置信 0 块/)).not.toBeInTheDocument();
    view.rerender(<PdfInspection {...value} inspect={{ url: "/new.json" }} />);
    await screen.findByText(/本页已加载.*低置信 1 块/);
    fireEvent.click(button(next));
    expect(active()).toHaveAttribute("data-block-index", "2");
    expect(screen.queryByLabelText("校正文字")).not.toBeInTheDocument();
    expect(screen.getByText(/仅检查/)).toBeInTheDocument();
    view.rerender(<PdfInspection {...value} inspect={undefined} />);
    expect(
      screen.queryByRole("button", { name: next }),
    ).not.toBeInTheDocument();
    view.rerender(
      <PdfInspection {...value} inspect={{ url: "/empty.json" }} />,
    );
    await screen.findByText(/本页无可检查的 OCR 文字块/);
    await act(async () =>
      finish({
        ok: true,
        json: async () => ({ page: 0, ocr_blocks: [first] }),
      }),
    );
    expect(
      screen.queryByRole("button", { name: next }),
    ).not.toBeInTheDocument();
    expect(active()).toBeNull();
  });
});

describe("preview position update scheduling", () => {
  function deferredActions() {
    const actions: PdfPageActions & { run: ReturnType<typeof vi.fn> } = {
      run: vi
        .fn<(action: PdfActionIntent) => Promise<boolean>>()
        .mockImplementation(
          () =>
            new Promise<boolean>((resolve) => {
              resolveNext = (ok) => resolve(ok);
            }),
        ),
      navigate: vi.fn(),
      setTheme: vi.fn(),
    };
    let resolveNext: (ok: boolean) => void = () => undefined;
    return { actions, resolve: () => resolveNext(true) };
  }

  it("sends later updates after a first send completes and an empty flush runs", async () => {
    resource({ page: 0, ocr_blocks: [ocr] });
    const value = props();
    let registeredFlush: (() => Promise<void>) | null = null;
    render(
      <PdfInspection
        {...value}
        registerPositionFlush={(flush) => {
          registeredFlush = flush;
        }}
      />,
    );
    await waitFor(() => expect(value.actions.run).toHaveBeenCalledTimes(1));
    // 首次发送完成后进行一次空排空：不能把已完成任务留在唯一任务槽里。
    await act(async () => {
      await registeredFlush?.();
    });
    expect(value.actions.run).toHaveBeenCalledTimes(1);
    const region = screen.getByRole("region", { name: "高清 PDF 页面" });
    region.scrollLeft = 42;
    fireEvent.scroll(region);
    await waitFor(() => expect(value.actions.run).toHaveBeenCalledTimes(2));
    expect(value.actions.run).toHaveBeenLastCalledWith({
      type: "pdf.setPreviewPosition",
      position: expect.objectContaining({ left: 42 }),
    });
  });

  it("keeps an unconfirmed update pending and recovers on retry", async () => {
    resource({ page: 0, ocr_blocks: [ocr] });
    const value = props();
    value.actions.run.mockResolvedValueOnce(false).mockResolvedValue(true);
    let registeredFlush: (() => Promise<void>) | null = null;
    render(
      <PdfInspection
        {...value}
        registerPositionFlush={(flush) => {
          registeredFlush = flush;
        }}
      />,
    );
    // 首次发送未确认：值保留，不视为已提交。
    await waitFor(() => expect(value.actions.run).toHaveBeenCalledTimes(1));
    await act(async () => {
      await registeredFlush?.();
    });
    // 重试同值并确认成功。
    await waitFor(() => expect(value.actions.run).toHaveBeenCalledTimes(2));
    expect(value.actions.run).toHaveBeenNthCalledWith(2, {
      type: "pdf.setPreviewPosition",
      position: expect.objectContaining({ page: 0, revision: 7 }),
    });
    // 恢复后新交互继续正常发送。
    const region = screen.getByRole("region", { name: "高清 PDF 页面" });
    region.scrollTop = 21;
    fireEvent.scroll(region);
    await waitFor(() => expect(value.actions.run).toHaveBeenCalledTimes(3));
    expect(value.actions.run).toHaveBeenLastCalledWith({
      type: "pdf.setPreviewPosition",
      position: expect.objectContaining({ top: 21 }),
    });
  });

  it("coalesces high-frequency scroll and draft edits into one in-flight command with the last value", async () => {
    resource({ page: 0, ocr_blocks: [ocr] });
    const { actions, resolve } = deferredActions();
    const value = props();
    value.actions = actions;
    render(<PdfInspection {...value} />);
    await waitFor(() => expect(actions.run).toHaveBeenCalledTimes(1));
    const region = screen.getByRole("region", { name: "高清 PDF 页面" });
    region.scrollLeft = 120;
    fireEvent.scroll(region);
    region.scrollLeft = 240;
    region.scrollTop = 60;
    fireEvent.scroll(region);
    fireEvent.click(
      await screen.findByRole("button", { name: /人工修改 · 原文/ }),
    );
    const draft = screen.getByLabelText("校正文字");
    fireEvent.change(draft, { target: { value: "草稿A" } });
    fireEvent.change(draft, { target: { value: "草稿B" } });
    fireEvent.change(draft, { target: { value: "草稿A" } });
    await act(async () => {
      await Promise.resolve();
    });
    // 单个 in-flight：延迟的 bridge 响应期间不产生第二条命令。
    expect(actions.run).toHaveBeenCalledTimes(1);
    resolve();
    await waitFor(() => expect(actions.run).toHaveBeenCalledTimes(2));
    // 即刻 A→B→A 不丢状态：最后发送的一直是最新值。
    expect(actions.run).toHaveBeenLastCalledWith({
      type: "pdf.setPreviewPosition",
      position: expect.objectContaining({
        left: 240,
        top: 60,
        draft: "草稿A",
        revision: 7,
        page: 0,
      }),
    });
  });

  it("drains the final pending position after unmount once the in-flight reply lands", async () => {
    resource({ page: 0, ocr_blocks: [ocr] });
    const { actions, resolve } = deferredActions();
    const value = props();
    value.actions = actions;
    const view = render(<PdfInspection {...value} />);
    await waitFor(() => expect(actions.run).toHaveBeenCalledTimes(1));
    fireEvent.click(
      await screen.findByRole("button", { name: /人工修改 · 原文/ }),
    );
    fireEvent.change(screen.getByLabelText("校正文字"), {
      target: { value: "卸载前草稿" },
    });
    view.unmount();
    // 排空链串行：卸载时最后值仍在链上等待，不与在途命令并发。
    expect(actions.run).toHaveBeenCalledTimes(1);
    resolve();
    await waitFor(() => expect(actions.run).toHaveBeenCalledTimes(2));
    expect(actions.run).toHaveBeenLastCalledWith({
      type: "pdf.setPreviewPosition",
      position: expect.objectContaining({ draft: "卸载前草稿" }),
    });
    await act(async () => {
      await Promise.resolve();
    });
    // 不重发旧值，也不产生第三次发送。
    expect(actions.run).toHaveBeenCalledTimes(2);
  });
});

it("bounds overlay DOM and refuses truncated OCR preview editing", async () => {
  resource({
    page: 0,
    truncated: true,
    ocr_blocks: Array.from({ length: 12000 }, (_, index) => ({
      ...ocr,
      index,
      text_truncated: true,
    })),
  });
  render(<PdfInspection {...props()} />);
  await waitFor(() =>
    expect(document.querySelectorAll(".pdf-text-box")).toHaveLength(1000),
  );
  expect(screen.getByRole("status")).toHaveTextContent("检查已截断");
  fireEvent.click(document.querySelector(".pdf-text-box")!);
  expect(screen.queryByLabelText("校正文字")).not.toBeInTheDocument();
  expect(screen.getByText(/不能用预览提交校正/)).toBeInTheDocument();
});

it("restores the owning document draft and preview settings without submitting it", async () => {
  resource({ page: 0, ocr_blocks: [ocr] });
  const value = props();
  render(
    <PdfInspection
      {...value}
      position={{
        zoom: 1.5,
        left: 20,
        top: 40,
        showBoxes: true,
        block: 2,
        draft: "恢复草稿202",
        revision: 7,
        page: 0,
      }}
    />,
  );
  await waitFor(() =>
    expect(screen.getByLabelText("校正文字")).toHaveValue("恢复草稿202"),
  );
  expect(
    value.actions.run.mock.calls.every(
      ([command]) => command.type === "pdf.setPreviewPosition",
    ),
  ).toBe(true);
  await waitFor(() =>
    expect(value.actions.run).toHaveBeenCalledWith(
      expect.objectContaining({
        type: "pdf.setPreviewPosition",
        position: expect.objectContaining({
          zoom: 1.5,
          draft: "恢复草稿202",
          block: 2,
        }),
      }),
    ),
  );
});

it("keeps confirmed block and scroll while inspection and image restoration are deferred", async () => {
  let finish!: (response: unknown) => void;
  vi.stubGlobal(
    "fetch",
    vi.fn(
      () =>
        new Promise((resolve) => {
          finish = resolve;
        }),
    ),
  );
  const value = props();
  const position = {
    block: 2,
    draft: "确认草稿 R4TAIL",
    originalText: "原文",
    left: 120,
    top: 70,
    zoom: 1.5,
    revision: 7,
    page: 0,
  };
  let flush: (() => Promise<void>) | null = null;
  const view = render(
    <PdfInspection
      {...value}
      position={position}
      registerPositionFlush={(fn) => {
        flush = fn;
      }}
    />,
  );
  await act(async () => {
    await flush?.();
  });
  const updates = value.actions.run.mock.calls
    .map(([action]) => action)
    .filter((action) => action.type === "pdf.setPreviewPosition");
  expect(updates.length).toBeGreaterThan(0);
  expect(
    updates.every(
      (action) =>
        action.position.block === 2 &&
        action.position.draft === position.draft &&
        action.position.left === 120 &&
        action.position.top === 70 &&
        action.position.originalText === "原文",
    ),
  ).toBe(true);
  // inspect 成功但图片失败时仍允许真实编辑，并保留已确认草稿。
  await act(async () => {
    finish({ ok: true, json: async () => ({ page: 0, ocr_blocks: [ocr] }) });
  });
  fireEvent.error(screen.getByAltText("当前第 1 页高清预览"));
  expect(await screen.findByLabelText("校正文字")).toHaveValue(position.draft);
  fireEvent.change(screen.getByLabelText("校正文字"), {
    target: { value: "真实新稿 R4TAIL" },
  });
  await act(async () => {
    await flush?.();
  });
  expect(value.actions.run).toHaveBeenLastCalledWith(
    expect.objectContaining({
      position: expect.objectContaining({
        block: 2,
        draft: "真实新稿 R4TAIL",
        originalText: "原文",
        left: 120,
        top: 70,
      }),
    }),
  );
  view.unmount();
});

it("does not reuse a saved draft or block across revision changes", async () => {
  resource({ page: 0, ocr_blocks: [ocr] });
  const value = props();
  render(
    <PdfInspection
      {...value}
      position={{ block: 2, draft: "旧修订草稿", revision: 6, page: 0 }}
    />,
  );
  await screen.findByRole("button", { name: /人工修改 · 原文/ });
  expect(screen.queryByLabelText("校正文字")).not.toBeInTheDocument();
  fireEvent.click(screen.getByRole("button", { name: /人工修改 · 原文/ }));
  expect(screen.getByLabelText("校正文字")).toHaveValue("原文");
});

it("reports the original text relationship and clears it on explicit cancel", async () => {
  resource({ page: 0, ocr_blocks: [ocr] });
  const value = props();
  render(<PdfInspection {...value} />);
  fireEvent.click(
    await screen.findByRole("button", { name: /人工修改 · 原文/ }),
  );
  await waitFor(() =>
    expect(value.actions.run).toHaveBeenLastCalledWith(
      expect.objectContaining({
        position: expect.objectContaining({
          block: 2,
          draft: "原文",
          originalText: "原文",
        }),
      }),
    ),
  );
  fireEvent.change(screen.getByLabelText("校正文字"), {
    target: { value: "真的修改" },
  });
  await waitFor(() =>
    expect(value.actions.run).toHaveBeenLastCalledWith(
      expect.objectContaining({
        position: expect.objectContaining({
          block: 2,
          draft: "真的修改",
          originalText: "原文",
        }),
      }),
    ),
  );
  fireEvent.click(screen.getByRole("button", { name: "取消校正" }));
  await waitFor(() =>
    expect(value.actions.run).toHaveBeenLastCalledWith(
      expect.objectContaining({
        position: expect.objectContaining({
          block: null,
          draft: "",
          originalText: null,
        }),
      }),
    ),
  );
});

describe("same-page block switch draft guard", () => {
  const other = {
    index: 5,
    text: "另一块原文",
    bbox: [100, 400, 700, 500],
    score: 0.9,
  };
  const native = {
    text_preview: "已有文字层内容",
    bbox: [100, 50, 700, 150],
  };
  const currentBox = /^OCR · 置信度未知 · 人工修改 · 原文$/;
  const otherBox = /^OCR · [^·]+ · 另一块原文$/;
  function mount() {
    resource({
      page: 0,
      ocr_blocks: [ocr, other],
      native_lines: [native],
    });
    const value = props();
    render(<PdfInspection {...value} layerInfoOpen />);
    return value;
  }
  const list = () => screen.getByRole("region", { name: "文字层信息" });
  const notice = /请先「提交校正」或「取消校正」，再选择其他文字块/;

  it("keeps a modified draft and its submit identity when another block is clicked", async () => {
    const value = mount();
    fireEvent.click(await screen.findByRole("button", { name: currentBox }));
    fireEvent.change(screen.getByLabelText("校正文字"), {
      target: { value: "修改中的草稿" },
    });
    expect(
      screen.getByText(/换文字块前请先提交或取消校正/),
    ).toBeInTheDocument();
    // 列表与图框两条选块路径都只提示，不切换、不重置、不暗中提交。
    fireEvent.click(within(list()).getByRole("button", { name: /另一块原文/ }));
    expect(screen.getByLabelText("校正文字")).toHaveValue("修改中的草稿");
    expect(
      screen.getByText("OCR · 置信度未知 · 人工修改 · 原文"),
    ).toBeInTheDocument();
    expect(screen.getByText(notice)).toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: otherBox }));
    fireEvent.click(
      within(list()).getByRole("button", { name: /已有文字层内容/ }),
    );
    expect(screen.getByLabelText("校正文字")).toHaveValue("修改中的草稿");
    expect(
      within(list()).getByRole("button", { name: /人工修改/ }),
    ).toHaveAttribute("aria-current", "true");
    expect(
      value.actions.run.mock.calls.filter(
        ([command]) => command.type === "pdf.updateBlockText",
      ),
    ).toHaveLength(0);
    await waitFor(() => expect(value.actions.run).toHaveBeenCalled());
    // 没有把预览位置切到其他块（挂载时的空选择除外）。
    expect(
      value.actions.run.mock.calls
        .filter(([command]) => command.type === "pdf.setPreviewPosition")
        .every(([command]) => command.position.block !== 5),
    ).toBe(true);
    // 同一块重复点击不丢草稿；恢复原文后即可切换。
    fireEvent.click(screen.getByRole("button", { name: currentBox }));
    expect(screen.getByLabelText("校正文字")).toHaveValue("修改中的草稿");
    fireEvent.change(screen.getByLabelText("校正文字"), {
      target: { value: "原文" },
    });
    fireEvent.click(within(list()).getByRole("button", { name: /另一块原文/ }));
    expect(screen.getByLabelText("校正文字")).toHaveValue("另一块原文");
    expect(screen.queryByText(notice)).not.toBeInTheDocument();
  });

  it("explains how to leave a protected draft if editing becomes unavailable", async () => {
    resource({ page: 0, ocr_blocks: [ocr, other] });
    const value = props();
    const view = render(<PdfInspection {...value} />);
    fireEvent.click(await screen.findByRole("button", { name: currentBox }));
    fireEvent.change(screen.getByLabelText("校正文字"), {
      target: { value: "暂时不能提交的草稿" },
    });
    view.rerender(<PdfInspection {...value} canEdit={false} />);
    const target = screen.getByRole("button", { name: otherBox });
    fireEvent.click(target);
    expect(screen.getByText(/草稿已保留。当前无法提交/)).toHaveTextContent(
      "Esc",
    );
    expect(screen.queryByRole("button", { name: "提交校正" })).toBeNull();
    fireEvent.keyDown(target, { key: "Escape" });
    fireEvent.click(target);
    expect(screen.getByText(otherBox)).toBeInTheDocument();
    expect(value.actions.run).not.toHaveBeenCalledWith(
      expect.objectContaining({ type: "pdf.updateBlockText" }),
    );
  });

  it("protects a cleared draft and releases switching after explicit cancel", async () => {
    mount();
    fireEvent.click(await screen.findByRole("button", { name: currentBox }));
    fireEvent.change(screen.getByLabelText("校正文字"), {
      target: { value: "" },
    });
    fireEvent.click(within(list()).getByRole("button", { name: /另一块原文/ }));
    expect(screen.getByLabelText("校正文字")).toHaveValue("");
    expect(screen.getByText(notice)).toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: "取消校正" }));
    await waitFor(() =>
      expect(screen.queryByLabelText("校正文字")).not.toBeInTheDocument(),
    );
    fireEvent.click(within(list()).getByRole("button", { name: /另一块原文/ }));
    expect(screen.getByLabelText("校正文字")).toHaveValue("另一块原文");
    expect(screen.queryByText(notice)).not.toBeInTheDocument();
  });

  it("keeps protecting a rejected draft and preserves its submit identity for retry", async () => {
    const value = mount();
    value.actions.run.mockResolvedValue(false);
    fireEvent.click(await screen.findByRole("button", { name: currentBox }));
    fireEvent.change(screen.getByLabelText("校正文字"), {
      target: { value: "被拒的草稿" },
    });
    fireEvent.click(screen.getByRole("button", { name: "提交校正" }));
    await screen.findByText(/校正未确认/);
    fireEvent.click(within(list()).getByRole("button", { name: /另一块原文/ }));
    expect(screen.getByLabelText("校正文字")).toHaveValue("被拒的草稿");
    value.actions.run.mockResolvedValue(true);
    fireEvent.click(screen.getByRole("button", { name: "提交校正" }));
    expect(value.actions.run).toHaveBeenLastCalledWith({
      type: "pdf.updateBlockText",
      sessionId: "doc-7",
      revision: 7,
      page: 0,
      blockIndex: 2,
      expectedOldText: "原文",
      newText: "被拒的草稿",
    });
    await waitFor(() =>
      expect(screen.queryByLabelText("校正文字")).not.toBeInTheDocument(),
    );
    fireEvent.click(within(list()).getByRole("button", { name: /另一块原文/ }));
    expect(screen.getByLabelText("校正文字")).toHaveValue("另一块原文");
  });

  it("switches directly while the draft is untouched", async () => {
    mount();
    fireEvent.click(await screen.findByRole("button", { name: currentBox }));
    fireEvent.click(screen.getByRole("button", { name: otherBox }));
    expect(screen.getByLabelText("校正文字")).toHaveValue("另一块原文");
    expect(screen.queryByText(notice)).not.toBeInTheDocument();
  });
});

it("does not publish zero scroll between image load and its restoration frame", async () => {
  resource({ page: 0, ocr_blocks: [ocr] });
  let frame!: FrameRequestCallback;
  vi.stubGlobal(
    "requestAnimationFrame",
    vi.fn((callback) => {
      frame = callback;
      return 1;
    }),
  );
  const value = props();
  render(
    <PdfInspection
      {...value}
      position={{
        block: 2,
        originalText: "原文",
        draft: "保留坐标",
        left: 110,
        top: 45,
        revision: 7,
        page: 0,
      }}
    />,
  );
  await screen.findByLabelText("校正文字");
  fireEvent.load(screen.getByAltText("当前第 1 页高清预览"));
  fireEvent.change(screen.getByLabelText("校正文字"), {
    target: { value: "图像恢复期间继续编辑" },
  });
  await waitFor(() =>
    expect(value.actions.run).toHaveBeenLastCalledWith(
      expect.objectContaining({
        position: expect.objectContaining({
          left: 110,
          top: 45,
          draft: "图像恢复期间继续编辑",
        }),
      }),
    ),
  );
  act(() => frame(0));
  const region = screen.getByRole("region", { name: "高清 PDF 页面" });
  expect(region.scrollLeft).toBe(110);
  expect(region.scrollTop).toBe(45);
  region.scrollLeft = 140;
  fireEvent.scroll(region);
  await waitFor(() =>
    expect(value.actions.run).toHaveBeenLastCalledWith(
      expect.objectContaining({
        position: expect.objectContaining({ left: 140, top: 45 }),
      }),
    ),
  );
});

describe("PDF correction Escape composition boundary", () => {
  it("keeps the correction draft when Escape arrives during IME composition and only bare Escape cancels", async () => {
    resource({ page: 0, ocr_blocks: [ocr] });
    const value = props();
    render(<PdfInspection {...value} />);
    fireEvent.click(
      await screen.findByRole("button", { name: /人工修改 · 原文/ }),
    );
    const textarea = screen.getByLabelText("校正文字");
    fireEvent.change(textarea, { target: { value: "组合中的中文草稿" } });

    // IME 组合中的 Esc（isComposing 与 keyCode 229 两种形态）只取消输入法
    // 候选：校正框、草稿与选中块保持，不与输入法一次按键关闭两层。
    fireEvent.keyDown(textarea, {
      key: "Escape",
      isComposing: true,
      bubbles: true,
    });
    const imeEscape = new KeyboardEvent("keydown", {
      key: "Escape",
      bubbles: true,
    });
    Object.defineProperty(imeEscape, "keyCode", { value: 229 });
    fireEvent(textarea, imeEscape);
    expect(screen.getByLabelText("校正文字")).toHaveValue("组合中的中文草稿");
    expect(
      screen.getByRole("button", { name: "提交校正" }),
    ).toBeInTheDocument();

    // 组合结束后的裸 Esc 才取消校正草稿（原有行为保留）。
    value.actions.run.mockClear();
    fireEvent.keyDown(textarea, { key: "Escape" });
    await waitFor(() =>
      expect(screen.queryByLabelText("校正文字")).not.toBeInTheDocument(),
    );
  });

  it("keeps the viewport keyboard layer untouched during composition", async () => {
    resource({ page: 0, ocr_blocks: [ocr] });
    const value = props();
    render(<PdfInspection {...value} />);
    const region = await screen.findByRole("region", { name: "高清 PDF 页面" });
    const imeKey = new KeyboardEvent("keydown", {
      key: "PageDown",
      bubbles: true,
    });
    Object.defineProperty(imeKey, "keyCode", { value: 229 });
    Object.defineProperty(imeKey, "isComposing", { value: true });
    fireEvent(region, imeKey);
    expect(
      value.actions.run.mock.calls.filter(
        ([command]) =>
          (command as { type?: string }).type === "pdf.setCurrentPage",
      ),
    ).toHaveLength(0);
    fireEvent.keyDown(region, { key: "PageDown" });
    expect(value.actions.run).toHaveBeenCalledWith({
      type: "pdf.setCurrentPage",
      page: 1,
    });
  });
});

describe("on-demand preview geometry and progressive swap (canDemandPages)", () => {
  const identity = "doc-7/p0";
  let image: HTMLImageElement | undefined;
  let createImage: ReturnType<typeof vi.fn>;
  let decode: () => Promise<void>;
  beforeEach(() => {
    image = undefined;
    decode = vi.fn().mockResolvedValue(undefined);
    createImage = vi.fn(function () {
      image = document.createElement("img");
      image.decode = () => decode();
      return image;
    });
    vi.stubGlobal("Image", createImage);
  });
  afterEach(() => {
    cleanup();
    if (image?.onerror) fireEvent.error(image);
  });
  const currentPreviewDecodeVehicle = () => (image?.onload ? image : null);
  const currentPreviewDecodeUrl = () =>
    currentPreviewDecodeVehicle()?.getAttribute("src") ?? null;
  const finishPreviewDecode = () =>
    act(async () => {
      fireEvent.load(currentPreviewDecodeVehicle()!);
    });
  function installResolutionMedia() {
    const queries = new Map<string, EventTarget>();
    vi.stubGlobal("devicePixelRatio", 1);
    vi.stubGlobal("matchMedia", (query: string) => {
      const target = queries.get(query) ?? new EventTarget();
      queries.set(query, target);
      return target;
    });
    return (next: number) => {
      const previous = window.devicePixelRatio;
      act(() => {
        vi.stubGlobal("devicePixelRatio", next);
        queries
          .get(`(resolution: ${previous}dppx)`)!
          .dispatchEvent(new Event("change"));
      });
    };
  }

  it("uses page points as the scale authority, ignores natural pixels and re-reports the pixel edge on zoom", async () => {
    resource({ page: 0, ocr_blocks: [ocr] });
    const value = props();
    const reportPreviewDemand = vi.fn();
    render(
      <PdfInspection
        {...value}
        canDemandPages
        demandIdentity={identity}
        logicalSize={{ width: 612, height: 792 }}
        reportPreviewDemand={reportPreviewDemand}
      />,
    );
    // 612×792pt → 816×1056 CSS；默认适页 fit=456/1056，最长边需求 456px（DPR=1）。
    await waitFor(() =>
      expect(reportPreviewDemand).toHaveBeenCalledWith(identity, 456),
    );
    expect(screen.getByText("43%")).toBeInTheDocument();
    // 首图同样经共享 decoder：settle 前不显示。
    await finishPreviewDecode();
    expect(await screen.findByAltText("当前第 1 页高清预览")).toHaveAttribute(
      "src",
      "/hd.png",
    );
    fireEvent.click(screen.getByRole("button", { name: "100%" }));
    await waitFor(() =>
      expect(reportPreviewDemand).toHaveBeenLastCalledWith(identity, 1056),
    );
    // onLoad 携带的 naturalWidth 不改变缩放/坐标权威。
    fireEvent.load(screen.getByAltText("当前第 1 页高清预览"));
    expect(document.querySelector(".pdf-inspection-sheet")).toHaveStyle({
      width: "816px",
      height: "1056px",
    });
    // 无有效逻辑 geometry 时不报告虚构边缘。
    const missing = props();
    const missingReport = vi.fn();
    render(
      <PdfInspection
        {...missing}
        canDemandPages
        reportPreviewDemand={missingReport}
      />,
    );
    await finishPreviewDecode();
    expect(missingReport).not.toHaveBeenCalled();
  });

  it("keeps legacy natural-pixel semantics and no reports without the capability", async () => {
    resource({ page: 0, ocr_blocks: [ocr] });
    const value = props();
    const reportPreviewDemand = vi.fn();
    render(
      <PdfInspection
        {...value}
        logicalSize={{ width: 612, height: 792 }}
        reportPreviewDemand={reportPreviewDemand}
      />,
    );
    expect(reportPreviewDemand).not.toHaveBeenCalled();
    fireEvent.click(screen.getByRole("button", { name: "100%" }));
    fireEvent.load(screen.getByAltText("当前第 1 页高清预览"));
    expect(document.querySelector(".pdf-inspection-sheet")).toHaveStyle({
      width: "612px",
      height: "792px",
    });
  });

  it("swaps the decoded image without resetting zoom or the same-page draft", async () => {
    resource({ page: 0, ocr_blocks: [ocr] });
    const value = props();
    const view = render(
      <PdfInspection
        {...value}
        canDemandPages
        demandIdentity={identity}
        logicalSize={{ width: 612, height: 792 }}
      />,
    );
    await finishPreviewDecode();
    expect(await screen.findByAltText("当前第 1 页高清预览")).toHaveAttribute(
      "src",
      "/hd.png",
    );
    fireEvent.click(
      await screen.findByRole("button", { name: /人工修改 · 原文/ }),
    );
    fireEvent.change(screen.getByLabelText("校正文字"), {
      target: { value: "低清草稿" },
    });
    fireEvent.click(screen.getByRole("button", { name: "100%" }));
    view.rerender(
      <PdfInspection
        {...value}
        canDemandPages
        demandIdentity={identity}
        logicalSize={{ width: 612, height: 792 }}
        preview={{ url: "/hd2.png" }}
      />,
    );
    // decode 完成前不替换旧图；共享 decoder 是唯一在途解码。
    expect(screen.getByAltText("当前第 1 页高清预览")).toHaveAttribute(
      "src",
      "/hd.png",
    );
    expect(currentPreviewDecodeUrl()).toBe("/hd2.png");
    await finishPreviewDecode();
    expect(screen.getByAltText("当前第 1 页高清预览")).toBe(image);
    expect(image).toHaveAttribute("src", "/hd2.png");
    expect(currentPreviewDecodeVehicle()).toBeNull();
    // zoom 与正在编辑的同页草稿不丢：缩放权威仍是逻辑几何（816×1056）。
    expect(document.querySelector(".pdf-inspection-sheet")).toHaveStyle({
      width: "816px",
      height: "1056px",
    });
    expect(screen.getByLabelText("校正文字")).toHaveValue("低清草稿");
    view.rerender(
      <PdfInspection
        {...value}
        canDemandPages
        demandIdentity={identity}
        logicalSize={{ width: 612, height: 792 }}
        preview={undefined}
      />,
    );
    expect(screen.getByAltText("当前第 1 页高清预览")).toBe(image);
    expect(screen.getByLabelText("校正文字")).toHaveValue("低清草稿");
  });

  it("serializes rapid URL changes: one issued decode, latest wanted wins after it settles", async () => {
    resource({ page: 0, ocr_blocks: [ocr] });
    const value = props();
    const view = render(
      <PdfInspection {...value} canDemandPages demandIdentity={identity} />,
    );
    await finishPreviewDecode();
    await screen.findByAltText("当前第 1 页高清预览");
    view.rerender(
      <PdfInspection
        {...value}
        canDemandPages
        demandIdentity={identity}
        preview={{ url: "/mid.png" }}
      />,
    );
    expect(currentPreviewDecodeUrl()).toBe("/mid.png");
    // /mid.png decode 在途：最新 /high.png 只作为最新需求，不累积第二个在途解码。
    view.rerender(
      <PdfInspection
        {...value}
        canDemandPages
        demandIdentity={identity}
        preview={{ url: "/high.png" }}
      />,
    );
    expect(currentPreviewDecodeUrl()).toBe("/mid.png");
    // 在途 decode 安全结束：不提交被替换的 /mid.png，随后处理最新 /high.png。
    await finishPreviewDecode();
    expect(screen.getByAltText("当前第 1 页高清预览")).toHaveAttribute(
      "src",
      "/hd.png",
    );
    await waitFor(() => expect(currentPreviewDecodeUrl()).toBe("/high.png"));
    await finishPreviewDecode();
    expect(screen.getByAltText("当前第 1 页高清预览")).toHaveAttribute(
      "src",
      "/high.png",
    );
    expect(currentPreviewDecodeVehicle()).toBeNull();
  });

  it("drops the wrong-page image and stale decode callbacks after a page switch", async () => {
    resource({ page: 0, ocr_blocks: [ocr] });
    const value = props();
    const view = render(
      <PdfInspection
        key="page0"
        {...value}
        canDemandPages
        demandIdentity={`${identity}#0`}
      />,
    );
    await finishPreviewDecode();
    await screen.findByAltText("当前第 1 页高清预览");
    view.rerender(
      <PdfInspection
        key="page0"
        {...value}
        canDemandPages
        demandIdentity={`${identity}#0`}
        preview={{ url: "/hd-page0.png" }}
      />,
    );
    expect(currentPreviewDecodeUrl()).toBe("/hd-page0.png");
    view.rerender(
      <PdfInspection
        key="page1"
        {...value}
        page={1}
        inspect={{ url: "/inspect-1.json" }}
        preview={{ url: "/hd-page1.png" }}
        canDemandPages
        demandIdentity={`${identity}#1`}
      />,
    );
    // 换页换 owner：不保留错页图（回到读取占位），旧 issued decode 继续到 settle。
    expect(screen.getByText("正在读取当前页高清预览…")).toBeInTheDocument();
    expect(currentPreviewDecodeUrl()).toBe("/hd-page0.png");
    await finishPreviewDecode();
    expect(currentPreviewDecodeUrl()).toBe("/hd-page1.png");
    await finishPreviewDecode();
    await waitFor(() =>
      expect(screen.getByAltText("当前第 2 页高清预览")).toHaveAttribute(
        "src",
        "/hd-page1.png",
      ),
    );
  });

  it("keeps the previous image when a progressive decode fails and only retries via the explicit retry entry", async () => {
    resource({ page: 0, ocr_blocks: [ocr] });
    const value = props();
    const view = render(
      <PdfInspection {...value} canDemandPages demandIdentity={identity} />,
    );
    await finishPreviewDecode();
    await screen.findByAltText("当前第 1 页高清预览");
    view.rerender(
      <PdfInspection
        {...value}
        canDemandPages
        demandIdentity={identity}
        preview={{ url: "/broken.png" }}
      />,
    );
    const previousImage = screen.getByAltText("当前第 1 页高清预览");
    fireEvent.error(currentPreviewDecodeVehicle()!);
    expect(screen.getByAltText("当前第 1 页高清预览")).toBe(previousImage);
    expect(previousImage).toHaveAttribute("src", "/hd.png");
    expect(currentPreviewDecodeVehicle()).toBeNull();
    expect(
      await screen.findByText("高清页面读取失败，请重试当前页。"),
    ).toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: "重试当前页" }));
    expect(value.actions.run).toHaveBeenLastCalledWith({
      type: "pdf.retryPageInspect",
    });
    // 显式重试清除失败障碍后可再次发起同一 URL 的解码。
    expect(currentPreviewDecodeUrl()).toBe("/broken.png");
  });

  it("routes the first and later previews through one issued decode without falling back to the latest URL", async () => {
    resource({ page: 0, ocr_blocks: [ocr] });
    const value = props();
    const view = render(
      <PdfInspection
        {...value}
        preview={undefined}
        canDemandPages
        demandIdentity={identity}
      />,
    );
    expect(screen.getByText("正在读取当前页高清预览…")).toBeInTheDocument();
    expect(currentPreviewDecodeVehicle()).toBeNull();
    view.rerender(
      <PdfInspection
        {...value}
        preview={{ url: "/a.png" }}
        canDemandPages
        demandIdentity={identity}
      />,
    );
    expect(currentPreviewDecodeUrl()).toBe("/a.png");
    // A 未 settle：不显示任何图，也不把最新 URL 直接放进主图。
    expect(
      screen.queryByAltText("当前第 1 页高清预览"),
    ).not.toBeInTheDocument();
    view.rerender(
      <PdfInspection
        {...value}
        preview={{ url: "/b.png" }}
        canDemandPages
        demandIdentity={identity}
      />,
    );
    view.rerender(
      <PdfInspection
        {...value}
        preview={{ url: "/c.png" }}
        canDemandPages
        demandIdentity={identity}
      />,
    );
    // 快速 A/B/C：仍只有一个实际 issued decode（A），未 settle 不换图。
    expect(currentPreviewDecodeUrl()).toBe("/a.png");
    expect(
      screen.queryByAltText("当前第 1 页高清预览"),
    ).not.toBeInTheDocument();
    await finishPreviewDecode();
    // A 已被 B/C 取代：结果不提交，直接处理最新 C。
    await waitFor(() => expect(currentPreviewDecodeUrl()).toBe("/c.png"));
    expect(
      screen.queryByAltText("当前第 1 页高清预览"),
    ).not.toBeInTheDocument();
    await finishPreviewDecode();
    expect(await screen.findByAltText("当前第 1 页高清预览")).toHaveAttribute(
      "src",
      "/c.png",
    );
  });

  it("keeps a single issued decode across repeated remounts and never publishes the stale page", async () => {
    resource({ page: 0, ocr_blocks: [ocr] });
    const value = props();
    const view = render(
      <PdfInspection
        key="p0"
        {...value}
        canDemandPages
        demandIdentity="doc/remount#0"
        preview={{ url: "/a.png" }}
      />,
    );
    expect(currentPreviewDecodeUrl()).toBe("/a.png");
    let resolveDecode!: () => void;
    const pending = new Promise<void>((resolve) => {
      resolveDecode = resolve;
    });
    decode = vi.fn().mockReturnValueOnce(pending).mockResolvedValue(undefined);
    fireEvent.load(currentPreviewDecodeVehicle()!);
    expect(decode).toHaveBeenCalledTimes(1);
    view.unmount();
    const nextView = render(
      <PdfInspection
        key="p1"
        {...value}
        canDemandPages
        demandIdentity="doc/remount#1"
        preview={{ url: "/b.png" }}
      />,
    );
    nextView.rerender(
      <PdfInspection
        key="p2"
        {...value}
        page={2}
        inspect={{ url: "/inspect-2.json" }}
        canDemandPages
        demandIdentity="doc/remount#2"
        preview={{ url: "/c.png" }}
      />,
    );
    // 连续两次重挂、旧 decode 未 settle：唯一 issued 仍是 A，新页等待。
    expect(createImage).toHaveBeenCalledTimes(1);
    expect(
      screen.queryByAltText("当前第 3 页高清预览"),
    ).not.toBeInTheDocument();
    await act(async () => resolveDecode());
    // 旧 owner（p0）结果丢弃，不展示 /a.png 或 /b.png。
    await waitFor(() => expect(currentPreviewDecodeUrl()).toBe("/c.png"));
    expect(
      screen.queryByAltText("当前第 3 页高清预览"),
    ).not.toBeInTheDocument();
    await finishPreviewDecode();
    expect(await screen.findByAltText("当前第 3 页高清预览")).toHaveAttribute(
      "src",
      "/c.png",
    );
  });

  it("rebinds the resolution query after each DPR change and keeps CSS geometry stable", async () => {
    resource({ page: 0, ocr_blocks: [ocr] });
    const setDpr = installResolutionMedia();
    const value = props();
    const reportPreviewDemand = vi.fn();

    render(
      <PdfInspection
        {...value}
        canDemandPages
        demandIdentity={identity}
        logicalSize={{ width: 612, height: 792 }}
        reportPreviewDemand={reportPreviewDemand}
      />,
    );
    await waitFor(() =>
      expect(reportPreviewDemand).toHaveBeenCalledWith(identity, 456),
    );
    await finishPreviewDecode();
    fireEvent.click(await screen.findByRole("button", { name: "100%" }));
    await waitFor(() =>
      expect(reportPreviewDemand).toHaveBeenLastCalledWith(identity, 1056),
    );
    // 1→1.5 触发重报。
    setDpr(1.5);
    await waitFor(() =>
      expect(reportPreviewDemand).toHaveBeenLastCalledWith(identity, 1584),
    );
    // 重绑当前 resolution 后 1.5→2 仍触发；CSS 几何不随 DPR 漂移。
    setDpr(2);
    await waitFor(() =>
      expect(reportPreviewDemand).toHaveBeenLastCalledWith(identity, 2112),
    );
    expect(document.querySelector(".pdf-inspection-sheet")).toHaveStyle({
      width: "816px",
      height: "1056px",
    });
  });
});
