import {
  cleanup,
  fireEvent,
  render,
  screen,
  waitFor,
  within,
} from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { AppActions, AppViewState } from "../app/types";
import { feature } from "./FeatureValues";
import { RecognitionPage } from "./RecognitionPage";

// jsdom 未实现滚动：同源保存后的续读定位会调用它，默认记录不报错。
beforeEach(() => {
  Element.prototype.scrollIntoView = vi.fn();
});

afterEach(() => {
  cleanup();
  localStorage.removeItem("recognition.previewCollapsed");
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
});

const structuredPayload = {
  type: "lines",
  schema_version: 1,
  lines: [
    { text: "第一段行一", score: 0.9, bbox: [10, 10, 400, 40] },
    { text: "第一段行二", score: 0.61, bbox: [10, 50, 400, 80] },
  ],
  modes: {
    raw: "第一段行一\n第一段行二",
    line: "第一段行一\n第一段行二",
    merged: "第一段行一第一段行二",
    smart: "第一段行一\n\n第一段行二",
  },
};

function setup(
  withResultImage: boolean,
  blocks: readonly unknown[] = [structuredPayload],
) {
  // jsdom 无真实焦点：文档级命令前置需要 hasFocus() 为真。
  vi.spyOn(document, "hasFocus").mockReturnValue(true);
  const run = vi.fn().mockResolvedValue(true);
  const actions: AppActions = {
    run,
    navigate: vi.fn(),
    setTheme: vi.fn(),
  };
  const viewState: AppViewState = {
    connected: true,
    revision: 1,
    route: "recognition",
    theme: "light",
    capabilities: [
      "recognition.file",
      "recognition.clipboard",
      "recognition.results",
    ],
    runtimeLabel: "host",
    features: {
      recognition: {
        isBusy: false,
        statusCode: "recognition.completed",
        input: {
          url: "https://resource.vibeocr/input.png",
          mediaType: "image/png",
          byteLength: 4,
        },
        result: {
          url: "https://resource.vibeocr/result.txt",
          mediaType: "text/plain",
          byteLength: 4,
        },
        structuredResult: {
          url: "https://resource.vibeocr/structured.json",
          mediaType: "application/json",
          byteLength: 4,
        },
        ...(withResultImage
          ? {
              resultImage: {
                url: "https://resource.vibeocr/result-image.png",
                mediaType: "image/png",
                byteLength: 4,
              },
            }
          : {}),
      },
    },
  };
  vi.stubGlobal(
    "fetch",
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      if (url.includes("structured"))
        return new Response(JSON.stringify(blocks), {
          status: 200,
        });
      return new Response("第一段行一\n第一段行二", { status: 200 });
    }),
  );
  return { run, viewState, actions };
}

describe("recognition page result actions", () => {
  it("keeps the saved-file warning through import progress and errors until the next successful export", async () => {
    const { actions, viewState } = setup(true);
    const initial = feature(viewState, "recognition");
    const exportWarning =
      "上次导出的文件有图片缺失或格式不支持图片，请检查文件。";
    const view = render(
      <RecognitionPage actions={actions} viewState={viewState} />,
    );
    const update = (state: Readonly<Record<string, unknown>>) =>
      view.rerender(
        <RecognitionPage
          actions={actions}
          viewState={{
            ...viewState,
            features: { recognition: { ...initial, exportWarning, ...state } },
          }}
        />,
      );
    update({ isBusy: true, statusMessage: "正在导入图片或文字…" });
    expect(screen.getByRole("alert")).toHaveTextContent(exportWarning);
    expect(screen.getByRole("button", { name: "取消" })).toBeEnabled();
    update({ statusCode: "recognition.completed", importError: "cancelled" });
    expect(screen.getByText(/导入已取消/)).toBeInTheDocument();
    expect(screen.queryByText("识别完成")).toBeNull();
    expect(screen.getByRole("alert")).toHaveTextContent(exportWarning);
    expect(screen.queryByRole("button", { name: "取消" })).toBeNull();
    update({
      statusCode: "recognition.exportedIncomplete",
      statusMessage: exportWarning,
    });
    expect(screen.getAllByText(exportWarning)).toHaveLength(1);
    update({ statusCode: "recognition.exported", exportWarning: null });
    expect(screen.queryByText(exportWarning)).toBeNull();
    expect(await screen.findByText("第一段行一")).toBeVisible();
  });

  it.each([
    {
      blocks: [
        { ...structuredPayload, lines: [null, ...structuredPayload.lines] },
      ],
    },
    { blocks: [{ ...structuredPayload, lines: [] }] },
    { blocks: [structuredPayload, structuredPayload] },
  ])(
    "uses the original text when line indices cannot be trusted (%#)",
    async ({ blocks }) => {
      const { actions, viewState } = setup(true, blocks);
      render(<RecognitionPage actions={actions} viewState={viewState} />);
      expect(await screen.findByRole("alert")).toHaveTextContent("结构化结果");
      expect(document.querySelector("[data-result-line]")).toBeNull();
      expect(await screen.findByText("第一段行一 第一段行二")).toBeVisible();
    },
  );

  it("keeps the cell draft after a resource expires and only edits when the host offers that capability", async () => {
    const { actions, viewState, run } = setup(false, [
      {
        type: "table",
        table: {
          schema_version: 1,
          row_count: 1,
          column_count: 2,
          cells: [
            { row: 0, column: 0, rowspan: 1, colspan: 2, text: "合并值" },
          ],
        },
      },
    ]);
    const initial = feature(viewState, "recognition");
    const view = render(
      <RecognitionPage actions={actions} viewState={viewState} />,
    );
    const cell = await screen.findByRole("cell", { name: "合并值" });
    fireEvent.dblClick(cell);
    expect(
      screen.queryByRole("textbox", { name: "编辑第 1 行第 1 列" }),
    ).toBeNull();
    const update = (recognition: Readonly<Record<string, unknown>>) =>
      view.rerender(
        <RecognitionPage
          actions={actions}
          viewState={{ ...viewState, features: { recognition } }}
        />,
      );
    update({ ...initial, canEditTableCells: true });
    fireEvent.keyDown(cell, { key: "F2" });
    const editor = screen.getByRole("textbox", { name: "编辑第 1 行第 1 列" });
    fireEvent.change(editor, { target: { value: "留存\n草稿" } });
    update({
      ...initial,
      canEditTableCells: true,
      structuredResult: {
        url: "https://resource.vibeocr/structured-next.json",
        mediaType: "application/json",
        byteLength: 4,
      },
    });
    expect(screen.getByText(/取消编辑后显示最新结果/)).toBeVisible();
    fireEvent.blur(editor);
    expect(await screen.findByRole("alert")).toHaveTextContent("草稿已保留");
    expect(editor).toHaveValue("留存\n草稿");
    expect(run).not.toHaveBeenCalled();
    fireEvent.keyDown(editor, { key: "Escape" });
    expect(screen.queryByText(/取消编辑后显示最新结果/)).toBeNull();
    const current = await screen.findByRole("cell", { name: "合并值" });
    fireEvent.dblClick(current);
    expect(
      screen.getByRole("textbox", { name: "编辑第 1 行第 1 列" }),
    ).toHaveValue("合并值");
  });

  it.each([
    ["复制表格 HTML / TSV", "recognition.copyStructured", ""],
    ["复制所选单元格", "recognition.copyStructuredCells", ""],
    ["导出", "recognition.export", "Excel"],
    ["导出", "recognition.export", "Excel（原文＋数值）"],
  ])("%s %s %s 等保存后再使用新资源", async (label, expected, option) => {
    const sourceCell = {
      row: 0,
      column: 0,
      rowspan: 1,
      colspan: 1,
      text: "原值",
    };
    const { actions, viewState, run } = setup(false, [
      {
        type: "table",
        table: {
          schema_version: 1,
          row_count: 1,
          column_count: 1,
          cells: [sourceCell],
        },
      },
    ]);
    const initial = {
      ...feature(viewState, "recognition"),
      canEditTableCells: true,
      canExportNumericTables: option === "Excel（原文＋数值）",
    };
    const page = (recognition: Readonly<Record<string, unknown>>) => (
      <RecognitionPage
        actions={actions}
        viewState={{ ...viewState, features: { recognition } }}
      />
    );
    const view = render(page(initial));
    const cell = await screen.findByRole("cell", { name: "原值" });
    fireEvent.click(cell);
    fireEvent.dblClick(cell);
    const editor = screen.getByRole("textbox", {
      name: "编辑第 1 行第 1 列",
    });
    fireEvent.change(editor, { target: { value: "更正" } });
    let acknowledge!: (value: boolean) => void;
    run.mockReturnValueOnce(
      new Promise<boolean>((resolve) => {
        acknowledge = resolve;
      }),
    );
    fireEvent.blur(editor);
    expect(run).toHaveBeenCalledWith({
      type: "recognition.updateTableCell",
      resourceUri: "https://resource.vibeocr/structured.json",
      blockIndex: 0,
      row: 0,
      column: 0,
      expectedOldText: "原值",
      newText: "更正",
    });
    fireEvent.click(screen.getByRole("button", { name: label }));
    if (option) {
      const item = await screen.findByRole("menuitem", { name: option });
      if (option === "Excel")
        expect(
          screen.queryByRole("menuitem", { name: "Excel（原文＋数值）" }),
        ).toBeNull();
      fireEvent.click(item);
    }
    expect(run).toHaveBeenCalledTimes(1);
    function publishCell(text: string, revision: string) {
      sourceCell.text = text;
      view.rerender(
        page({
          ...initial,
          resultEditOrigin: "https://resource.vibeocr/structured.json",
          structuredResult: {
            url: `https://resource.vibeocr/structured-${revision}.json`,
            mediaType: "application/json",
            byteLength: 4,
          },
        }),
      );
    }
    publishCell("更正", "saved");
    expect(editor).toBeDisabled();
    acknowledge(true);
    await waitFor(() =>
      expect(
        screen.queryByRole("textbox", { name: "编辑第 1 行第 1 列" }),
      ).toBeNull(),
    );
    expect(await screen.findByRole("cell", { name: "更正" })).toBeVisible();
    expect(run).toHaveBeenLastCalledWith(
      option === "Excel（原文＋数值）"
        ? {
            type: expected,
            format: "xlsx_numeric",
            resourceUri: "https://resource.vibeocr/structured-saved.json",
          }
        : expected === "recognition.export"
          ? { type: expected, format: "xlsx" }
          : expect.objectContaining({
              type: expected,
              resourceUri: "https://resource.vibeocr/structured-saved.json",
              blockIndex: 0,
            }),
    );
    const tools = within(screen.getByRole("toolbar", { name: "识别结果操作" }));
    const undo = tools.getByRole("button", { name: "撤销" });
    const redo = tools.getByRole("button", { name: "重做" });
    await waitFor(() => expect(undo).toBeEnabled());
    expect(redo).toBeDisabled();
    fireEvent.click(undo);
    expect(run).toHaveBeenLastCalledWith({
      type: "recognition.updateTableCell",
      resourceUri: "https://resource.vibeocr/structured-saved.json",
      blockIndex: 0,
      row: 0,
      column: 0,
      expectedOldText: "更正",
      newText: "原值",
    });
    publishCell("原值", "undo");
    await screen.findByRole("cell", { name: "原值" });
    await waitFor(() => expect(redo).toBeEnabled());
    fireEvent.click(redo);
    expect(run).toHaveBeenLastCalledWith(
      expect.objectContaining({
        resourceUri: "https://resource.vibeocr/structured-undo.json",
        expectedOldText: "原值",
        newText: "更正",
      }),
    );
    publishCell("更正", "redo");
    await screen.findByRole("cell", { name: "更正" });
    await waitFor(() => expect(undo).toBeEnabled());
    fireEvent.click(
      screen.getByRole("button", { name: "复制表格 HTML / TSV" }),
    );
    expect(run).toHaveBeenCalledWith({
      type: "recognition.copyStructured",
      resourceUri: "https://resource.vibeocr/structured-redo.json",
      blockIndex: 0,
      format: "table",
    });
    fireEvent.click(screen.getByRole("button", { name: "导出" }));
    fireEvent.click(await screen.findByRole("menuitem", { name: "Excel" }));
    expect(run).toHaveBeenCalledWith({
      type: "recognition.export",
      format: "xlsx",
    });
  });

  it("shows the pending cancellation and the request reference when terminal is unknown", () => {
    const { actions, viewState } = setup(false);
    const pending = {
      ...viewState,
      features: {
        recognition: { isBusy: true, statusCode: "recognition.cancelling" },
      },
    };
    const view = render(
      <RecognitionPage actions={actions} viewState={pending} />,
    );
    expect(screen.getByText("正在等待识别任务结束")).toBeInTheDocument();
    const message = "作业 job-1 的取消结果未确认（请求 request-1）";
    view.rerender(
      <RecognitionPage
        actions={actions}
        viewState={{
          ...pending,
          features: {
            recognition: {
              isBusy: false,
              statusCode: "recognition.ownershipUnknown",
              statusMessage: message,
            },
          },
        }}
      />,
    );
    expect(screen.getByText(message)).toBeInTheDocument();
    view.rerender(
      <RecognitionPage
        actions={actions}
        viewState={{
          ...pending,
          features: {
            recognition: {
              isBusy: false,
              statusCode: "recognition.ownershipUnknown",
              statusMessage: message,
              importError: "cancelled",
            },
          },
        }}
      />,
    );
    expect(screen.getByText(message)).toBeInTheDocument();
    expect(screen.getByText(/导入已取消/)).toBeInTheDocument();
  });

  it("shows the asynchronous retired-mode terminal with a reselect instruction", () => {
    const { viewState, actions, run } = setup(false);
    render(
      <RecognitionPage
        actions={actions}
        viewState={{
          ...viewState,
          features: {
            recognition: {
              isBusy: false,
              statusCode: "recognition.modeRetired",
              taskEngine: "paddle_formula",
            },
          },
        }}
      />,
    );
    expect(
      screen.getByText("所选识别模式已退役，请在任务面板重新选择可用模式。"),
    ).toBeVisible();
    expect(run).not.toHaveBeenCalled();
  });

  it.each(["选图编辑", "粘贴编辑"])(
    "%s succeeds into expanded editor; cancellation preserves preview",
    async (label) => {
      const { run, viewState, actions } = setup(false);
      const { rerender } = render(
        <RecognitionPage viewState={viewState} actions={actions} />,
      );
      const update = (recognition: Readonly<Record<string, unknown>>) =>
        rerender(
          <RecognitionPage
            viewState={{ ...viewState, features: { recognition } }}
            actions={actions}
          />,
        );
      const initial = feature(viewState, "recognition");
      // 编辑导入收纳在图片面板的“编辑导入”菜单：先展开菜单再触发命令；
      // 预览折叠后面板隐藏，导入入口随面板一起收起（展开按钮回到顶栏）。
      const importForEdit = () => {
        fireEvent.click(screen.getByRole("button", { name: "编辑导入" }));
        fireEvent.click(screen.getByRole("menuitem", { name: label }));
      };
      importForEdit();
      await waitFor(() => expect(run).toHaveBeenCalledTimes(1));
      update({ ...initial, isBusy: true, statusCode: "recognition.running" });
      fireEvent.click(screen.getByRole("button", { name: "收起图片预览" }));
      expect(
        screen.getByRole("button", { name: "展开图片预览" }),
      ).toBeInTheDocument();
      update({ ...initial, isBusy: false });
      expect(
        screen.getByRole("button", { name: "展开图片预览" }),
      ).toBeInTheDocument();
      fireEvent.click(screen.getByRole("button", { name: "展开图片预览" }));
      importForEdit();
      await waitFor(() => expect(run).toHaveBeenCalledTimes(2));
      update({ ...initial, isBusy: true, statusCode: "recognition.running" });
      update({
        ...initial,
        isBusy: false,
        statusCode: "recognition.session",
        screenshotSession: {
          sessionId: "0123456789abcdef0123456789abcdef",
          revision: 0,
        },
      });
      await waitFor(() =>
        expect(
          screen.getByRole("button", { name: "收起图片预览" }),
        ).toBeInTheDocument(),
      );
      expect(screen.getByRole("button", { name: "编辑图片" })).toHaveAttribute(
        "aria-pressed",
        "true",
      );
      expect(localStorage.getItem("recognition.previewCollapsed")).toBe(
        "false",
      );
    },
  );

  it("uses the frozen result image for proofreading, never the session input", async () => {
    const { viewState, actions } = setup(true);
    render(<RecognitionPage viewState={viewState} actions={actions} />);
    const image = await screen.findByRole("img", {
      name: "识别结果参考图",
    });
    expect(image).toHaveAttribute(
      "src",
      "https://resource.vibeocr/result-image.png",
    );
  });

  it("默认 raw 结果与 bbox 双向悬停高亮，新结果不残留旧 hover", async () => {
    const { viewState, actions } = setup(true);
    const { rerender } = render(
      <RecognitionPage viewState={viewState} actions={actions} />,
    );
    // 默认 raw 模式：原文整段保留，可映射行是可悬停 span。
    const rawSpan = await screen.findByText("第一段行二");
    // jsdom 不解码图片：注入自然尺寸并触发 load，行框才会投影。
    const image = screen.getByRole("img", { name: "识别结果参考图" });
    Object.defineProperties(image, {
      naturalWidth: { value: 800, configurable: true },
      naturalHeight: { value: 400, configurable: true },
    });
    fireEvent.load(image);
    await fireEvent.mouseEnter(rawSpan);
    expect(rawSpan).toHaveClass("line-hovered");
    // 图上对应 bbox 行框同步加亮（同一宿主行下标 1）。
    const overlayLine = screen.getByLabelText("第一段行二");
    expect(overlayLine).toHaveClass("hovered");
    await fireEvent.mouseLeave(rawSpan);
    expect(rawSpan).not.toHaveClass("line-hovered");
    expect(overlayLine).not.toHaveClass("hovered");
    // 图上悬停 → 右侧 raw 原文对应片段同步加亮。
    await fireEvent.mouseEnter(overlayLine);
    expect(rawSpan).toHaveClass("line-hovered");
    // 新结果（structured 身份变化）：悬停状态清空，不残留旧高亮。
    const nextViewState: AppViewState = {
      ...viewState,
      features: {
        ...viewState.features,
        recognition: {
          ...(viewState.features.recognition as Record<string, unknown>),
          structuredResult: {
            url: "https://resource.vibeocr/structured-2.json",
            mediaType: "application/json",
            byteLength: 4,
          },
        },
      },
    };
    rerender(<RecognitionPage viewState={nextViewState} actions={actions} />);
    const nextSpan = await screen.findByText("第一段行二");
    expect(nextSpan).not.toHaveClass("line-hovered");
    // 校对层随绑定键重挂：新图重新触发 load 后行框无残留高亮。
    const nextImage = screen.getByRole("img", { name: "识别结果参考图" });
    Object.defineProperties(nextImage, {
      naturalWidth: { value: 800, configurable: true },
      naturalHeight: { value: 400, configurable: true },
    });
    fireEvent.load(nextImage);
    expect(screen.getByLabelText("第一段行二")).not.toHaveClass("hovered");
  });

  it("双击 bbox 跳转结果区对应行编辑：切每行模式且图上不开原位编辑器", async () => {
    // jsdom 未实现 scrollIntoView：跳转滚动用 stub 兜底。
    Element.prototype.scrollIntoView = vi.fn();
    const { viewState, actions } = setup(true);
    render(<RecognitionPage viewState={viewState} actions={actions} />);
    const image = await screen.findByRole("img", {
      name: "识别结果参考图",
    });
    Object.defineProperties(image, {
      naturalWidth: { value: 800, configurable: true },
      naturalHeight: { value: 400, configurable: true },
    });
    fireEvent.load(image);

    // 原文校对期间，切换 bbox 或排版不能卸载未保存的草稿。
    const rawLine = document.querySelector<HTMLElement>(".result-raw-line")!;
    fireEvent.dblClick(rawLine);
    const draft = screen.getByRole("textbox", { name: "编辑第 1 行" });
    fireEvent.change(draft, { target: { value: "未保存的校对" } });
    expect(screen.getByRole("combobox", { name: "排版模式" })).toBeDisabled();
    fireEvent.dblClick(screen.getByLabelText("第一段行二"));
    expect(draft).toHaveValue("未保存的校对");
    expect(draft).toBeInTheDocument();
    fireEvent.keyDown(draft, { key: "Escape" });
    expect(screen.getByRole("combobox", { name: "排版模式" })).toBeEnabled();

    // 默认 raw：结果区是整段原文；双击第二行 bbox 后切每行模式，
    // 对应行（宿主下标 1）直接进入编辑。
    expect(document.querySelector(".result-document")).not.toBeNull();
    await fireEvent.dblClick(screen.getByLabelText("第一段行二"));
    const list = document.querySelector(".result-lines-list");
    expect(list).not.toBeNull();
    const editor = screen.getByRole("textbox", { name: "编辑第 2 行" });
    expect(list!.contains(editor)).toBe(true);
    // 图上不再打开原位编辑器（跳转语义由结果区承载）。
    expect(document.querySelector(".overlay-line-editor")).toBeNull();
  });

  it("hides the bbox proofreading view when resultImage is absent", async () => {
    const { viewState, actions } = setup(false);
    render(<RecognitionPage viewState={viewState} actions={actions} />);
    await screen.findByText(/共 2 行/);
    expect(
      screen.queryByRole("img", { name: "识别结果参考图" }),
    ).not.toBeInTheDocument();
  });

  it("切换结果后用键盘核对并提交，不重放旧结果中未保存的鼠标落点", async () => {
    Element.prototype.scrollIntoView = vi.fn();
    const user = userEvent.setup();
    const { viewState, actions, run } = setup(false);
    const page = (suffix: string, origin?: string) => (
      <RecognitionPage
        actions={actions}
        viewState={{
          ...viewState,
          features: {
            recognition: {
              ...feature(viewState, "recognition"),
              resultEditOrigin: origin,
              structuredResult: {
                url: "https://resource.vibeocr/structured" + suffix + ".json",
                mediaType: "application/json",
                byteLength: 4,
              },
            },
          },
        }}
      />
    );
    const view = render(page(""));
    await user.click(await screen.findByText("第一段行二"));
    await user.click(screen.getByText("第一段行一"));
    expect(screen.getByRole("textbox", { name: "编辑第 1 行" })).toHaveFocus();
    await user.keyboard("{Escape}");
    expect(run).not.toHaveBeenCalled();
    view.rerender(page("-new"));
    const next = () => screen.getByRole("button", { name: "下一个低置信行" });
    await screen.findByText(/共 2 行/);
    await user.click(next());
    await user.keyboard("{Enter}");
    const editor = screen.getByRole("textbox", { name: "编辑第 2 行" });
    await user.keyboard("修订");
    await user.keyboard("{Control>}{Enter}{/Control}");
    await waitFor(() => expect(editor).not.toBeInTheDocument());
    expect(run).toHaveBeenCalledTimes(1);
    view.rerender(
      page("-edited", "https://resource.vibeocr/structured-new.json"),
    );
    await screen.findByText(/共 2 行/);
    expect(screen.queryByRole("textbox", { name: /编辑第/ })).toBeNull();
    expect(next()).toBeEnabled();
  });

  it.each([true, false])(
    "跨行跳转只触发一次，下一次保存后不重开编辑器（回执先到 %s）",
    async (receiptFirst) => {
      const { viewState, actions, run } = setup(false);
      const page = (suffix: string) => (
        <RecognitionPage
          actions={actions}
          viewState={{
            ...viewState,
            features: {
              recognition: {
                ...feature(viewState, "recognition"),
                resultEditOrigin: "https://resource.vibeocr/structured.json",
                structuredResult: {
                  url: "https://resource.vibeocr/structured" + suffix + ".json",
                  mediaType: "application/json",
                  byteLength: 4,
                },
              },
            },
          }}
        />
      );
      const view = render(page(""));
      fireEvent.click(await screen.findByText("第一段行一"));
      const editor = screen.getByRole("textbox", { name: "编辑第 1 行" });
      fireEvent.change(editor, { target: { value: "第一行修改" } });
      const row = screen.getByText("第一段行二");
      fireEvent.mouseDown(row, { button: 0 });
      fireEvent.blur(editor);
      if (receiptFirst) {
        await waitFor(() => expect(editor).not.toBeInTheDocument());
        expect(
          screen.queryByRole("textbox", { name: "编辑第 2 行" }),
        ).toBeNull();
      }
      view.rerender(page("-1"));
      const second = await screen.findByRole("textbox", {
        name: "编辑第 2 行",
      });
      fireEvent.change(second, { target: { value: "第二行修改" } });
      fireEvent.blur(second);
      await waitFor(() => expect(second).not.toBeInTheDocument());
      expect(run).toHaveBeenCalledTimes(2);
      view.rerender(page("-2"));
      await screen.findByText(/共 2 行/);
      expect(screen.queryByRole("textbox", { name: /编辑第/ })).toBeNull();
    },
  );

  it("失焦后立即复制会等待保存成功和同一结果的新资源", async () => {
    const { viewState, actions, run } = setup(false);
    let finish!: (ok: boolean) => void;
    const saved = new Promise<boolean>((resolve) => {
      finish = resolve;
    });
    run.mockReturnValueOnce(saved);
    const view = render(
      <RecognitionPage viewState={viewState} actions={actions} />,
    );
    fireEvent.click(await screen.findByText("第一段行一"));
    const editor = screen.getByRole("textbox", { name: "编辑第 1 行" });
    fireEvent.change(editor, { target: { value: "校对结果" } });
    fireEvent.blur(editor);
    fireEvent.click(screen.getByRole("button", { name: "复制文本" }));
    expect(run).toHaveBeenCalledTimes(1);
    finish(true);
    await waitFor(() => expect(editor).not.toBeInTheDocument());
    expect(run).toHaveBeenCalledTimes(1);
    const undo = within(
      screen.getByRole("toolbar", { name: "识别结果操作" }),
    ).getByRole("button", { name: "撤销" });
    expect(undo).toBeDisabled();
    fireEvent.click(undo);
    expect(run).toHaveBeenCalledTimes(1);
    const url = "https://resource.vibeocr/next-structured.json";
    view.rerender(
      <RecognitionPage
        viewState={{
          ...viewState,
          features: {
            recognition: {
              ...feature(viewState, "recognition"),
              resultEditOrigin: "https://resource.vibeocr/structured.json",
              structuredResult: {
                url,
                mediaType: "application/json",
                byteLength: 4,
              },
            },
          },
        }}
        actions={actions}
      />,
    );
    await waitFor(() =>
      expect(run).toHaveBeenLastCalledWith({
        type: "recognition.copyLines",
        resourceUri: url,
        mode: "raw",
      }),
    );
    await waitFor(() => expect(undo).toBeEnabled());
  });

  it("copies through the current layout mode with Ctrl+C when nothing is selected", async () => {
    const { viewState, actions } = setup(true);
    render(<RecognitionPage viewState={viewState} actions={actions} />);
    await screen.findByText(/共 2 行/);
    await fireEvent.change(screen.getByRole("combobox", { name: "排版模式" }), {
      target: { value: "merged" },
    });
    await fireEvent.keyDown(window, { key: "c", ctrlKey: true });
    expect(actions.run).toHaveBeenCalledWith({
      type: "recognition.copyLines",
      resourceUri: "https://resource.vibeocr/structured.json",
      mode: "merged",
    });
  });

  it("omits textMode for raw export and sends it for a selected layout", async () => {
    const { viewState, actions, run } = setup(false);
    render(<RecognitionPage viewState={viewState} actions={actions} />);
    await screen.findByText(/共 2 行/);

    async function exportMarkdown() {
      fireEvent.click(screen.getByRole("button", { name: "导出" }));
      fireEvent.click(
        await screen.findByRole("menuitem", { name: "Markdown" }),
      );
      return run.mock.lastCall?.[0];
    }

    expect(await exportMarkdown()).toStrictEqual({
      type: "recognition.export",
      format: "markdown",
    });
    fireEvent.change(screen.getByRole("combobox", { name: "排版模式" }), {
      target: { value: "merged" },
    });
    expect(await exportMarkdown()).toStrictEqual({
      type: "recognition.export",
      format: "markdown",
      textMode: "merged",
    });
  });

  it("does not hijack Ctrl+C when the user has a text selection", async () => {
    const { viewState, actions } = setup(true);
    render(<RecognitionPage viewState={viewState} actions={actions} />);
    const target = await screen.findByText(/共 2 行/);
    const range = document.createRange();
    range.selectNode(target);
    const selection = document.getSelection()!;
    selection.removeAllRanges();
    selection.addRange(range);
    await fireEvent.keyDown(window, { key: "c", ctrlKey: true });
    expect(actions.run).not.toHaveBeenCalled();
    selection.removeAllRanges();
  });

  it("左侧单一图片区承载校对：绑定冻结结果图、无第二张图、右侧不重复渲染", async () => {
    const { viewState, actions } = setup(true);
    render(<RecognitionPage viewState={viewState} actions={actions} />);
    const inputPanel = screen.getByRole("region", { name: "输入图像" });
    // 校对层默认展示在左侧输入面板，图源是冻结结果图而非会话基准图。
    const image = await within(inputPanel).findByRole("img", {
      name: "识别结果参考图",
    });
    expect(image).toHaveAttribute(
      "src",
      "https://resource.vibeocr/result-image.png",
    );
    expect(screen.getAllByRole("img", { name: "识别结果参考图" })).toHaveLength(
      1,
    );
    const resultPanel = screen.getByRole("region", {
      name: /^识别结果$/,
    });
    expect(
      within(resultPanel).queryByRole("img", { name: "识别结果参考图" }),
    ).toBeNull();
  });

  it("模式切换不丢编辑状态；校对模式不消费文档级 Ctrl+S", async () => {
    const { viewState, actions } = setup(true);
    const viewStateWithAnnotation = {
      ...viewState,
      capabilities: [...viewState.capabilities, "recognition.annotation"],
    };
    render(
      <RecognitionPage viewState={viewStateWithAnnotation} actions={actions} />,
    );
    await screen.findByRole("img", { name: "识别结果参考图" });
    const ctrlS = () => {
      const event = new KeyboardEvent("keydown", {
        key: "s",
        ctrlKey: true,
        bubbles: true,
        cancelable: true,
      });
      window.dispatchEvent(event);
      return event.defaultPrevented;
    };
    // 校对模式：编辑器仅隐藏，文档级 Ctrl+S 挂起（不 preventDefault）。
    expect(ctrlS()).toBe(false);
    // 本地编辑手势同步挂起：Space 不进入平移（滚动默认行为保留）。
    const viewport = screen.getByLabelText("图片视口");
    fireEvent.keyDown(viewport, { code: "Space", key: " " });
    expect(viewport).not.toHaveClass("is-panning");
    fireEvent.keyUp(viewport, { code: "Space", key: " " });
    // 切到编辑：校对层卸载，工具栏可达，旋转产生可撤销历史。
    fireEvent.click(screen.getByRole("button", { name: "编辑图片" }));
    expect(screen.queryByRole("img", { name: "识别结果参考图" })).toBeNull();
    const toolbar = () =>
      within(screen.getByRole("toolbar", { name: "图片编辑工具" }));
    fireEvent.click(toolbar().getByRole("button", { name: "旋转 90°" }));
    expect(toolbar().getByRole("button", { name: "撤销" })).toBeEnabled();
    // 编辑模式 Ctrl+S 被编辑器接管。
    expect(ctrlS()).toBe(true);
    // 编辑模式本地手势恢复：Space 进入平移，抬起退出。
    fireEvent.keyDown(viewport, { code: "Space", key: " " });
    expect(viewport).toHaveClass("is-panning");
    fireEvent.keyUp(viewport, { code: "Space", key: " " });
    expect(viewport).not.toHaveClass("is-panning");
    // 往返校对/编辑：编辑器不卸载，历史保留。
    fireEvent.click(screen.getByRole("button", { name: "图像校对" }));
    expect(
      screen.getByRole("img", { name: "识别结果参考图" }),
    ).toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: "编辑图片" }));
    expect(toolbar().getByRole("button", { name: "撤销" })).toBeEnabled();
  });

  it.each(["resultImage", "structuredResult"] as const)(
    "新结果的 %s 变化恢复校对，同一结果更新保留编辑模式",
    async (changedResource) => {
      const { viewState, actions } = setup(true);
      const { rerender } = render(
        <RecognitionPage viewState={viewState} actions={actions} />,
      );
      await screen.findByRole("img", { name: "识别结果参考图" });
      fireEvent.click(screen.getByRole("button", { name: "编辑图片" }));
      rerender(
        <RecognitionPage
          viewState={{ ...viewState, revision: 2 }}
          actions={actions}
        />,
      );
      expect(screen.getByRole("button", { name: "编辑图片" })).toHaveAttribute(
        "aria-pressed",
        "true",
      );
      const url =
        changedResource === "resultImage"
          ? "https://resource.vibeocr/next-result-image.png"
          : "https://resource.vibeocr/next-structured.json";
      rerender(
        <RecognitionPage
          viewState={{
            ...viewState,
            revision: 3,
            features: {
              ...viewState.features,
              recognition: {
                ...feature(viewState, "recognition"),
                [changedResource]: {
                  url,
                  mediaType:
                    changedResource === "resultImage"
                      ? "image/png"
                      : "application/json",
                  byteLength: 4,
                },
              },
            },
          }}
          actions={actions}
        />,
      );
      const image = await screen.findByRole("img", {
        name: "识别结果参考图",
      });
      expect(image).toHaveAttribute(
        "src",
        changedResource === "resultImage"
          ? url
          : "https://resource.vibeocr/result-image.png",
      );
      expect(screen.getByRole("button", { name: "图像校对" })).toHaveAttribute(
        "aria-pressed",
        "true",
      );
    },
  );

  it("falls back to plain copy for non-lines results", async () => {
    const { viewState, actions } = setup(false);
    // 结构化资源不可读（fetch 抛错）→ 无 lines：Ctrl+C 走 plain。
    vi.stubGlobal(
      "fetch",
      vi.fn(async () => {
        throw new Error("offline");
      }),
    );
    render(<RecognitionPage viewState={viewState} actions={actions} />);
    await waitFor(() =>
      expect(
        screen.queryByRole("combobox", { name: "排版模式" }),
      ).not.toBeInTheDocument(),
    );
    await fireEvent.keyDown(window, { key: "c", ctrlKey: true });
    expect(actions.run).toHaveBeenCalledWith({
      type: "recognition.copy",
      format: "plain",
    });
  });

  it("keeps empty mode strings as legitimate values", async () => {
    const { viewState, actions } = setup(true);
    // 契约：所有 string 都是合法值（raw/merged 可为空串）；仅缺失才禁用。
    const payload = {
      ...structuredPayload,
      modes: {
        raw: "第一段行一\n第一段行二",
        line: "第一段行一\n第一段行二",
        merged: "",
        smart: undefined,
      },
    };
    vi.stubGlobal(
      "fetch",
      vi.fn(async (input: RequestInfo | URL) => {
        const url = String(input);
        if (url.endsWith("structured.json"))
          return new Response(JSON.stringify([payload]), { status: 200 });
        return new Response("第一段行一\n第一段行二", { status: 200 });
      }),
    );
    render(<RecognitionPage viewState={viewState} actions={actions} />);
    await screen.findByText(/共 2 行/);
    expect(
      (screen.getByRole("option", { name: "一段" }) as HTMLOptionElement)
        .disabled,
    ).toBe(false);
    expect(
      (screen.getByRole("option", { name: "智能分段" }) as HTMLOptionElement)
        .disabled,
    ).toBe(true);
    // 选空串模式：原样展示空文本，复制提交该模式（宿主决定语义）。
    await fireEvent.change(screen.getByRole("combobox", { name: "排版模式" }), {
      target: { value: "merged" },
    });
    await fireEvent.keyDown(window, { key: "c", ctrlKey: true });
    expect(actions.run).toHaveBeenCalledWith({
      type: "recognition.copyLines",
      resourceUri: "https://resource.vibeocr/structured.json",
      mode: "merged",
    });
  });
});

it("低置信行连续核对：循环定位、Enter 就地校正，同源保存保留进度，新结果清空", async () => {
  // jsdom 未实现 scrollIntoView：stub 记录调用以断言滚动定位发生。
  Element.prototype.scrollIntoView = vi.fn();
  const lines = Array.from({ length: 12 }, (_, index) => ({
    text: `核对行${index + 1}`,
    // 恰好 80% 与缺分数不计；低置信行为宿主下标 1、5、10。
    score:
      index === 0
        ? 0.8
        : index === 3
          ? null
          : [1, 5, 10].includes(index)
            ? 0.5
            : 0.9,
    bbox: [10, index * 20, 400, index * 20 + 15],
  }));
  const raw = lines.map((line) => line.text).join("\n");
  const block = {
    ...structuredPayload,
    lines,
    modes: {
      raw,
      line: raw,
      merged: lines.map((line) => line.text).join(""),
      smart: raw,
    },
  };
  const { viewState, actions, run } = setup(true, [block]);
  const page = (recognition: Readonly<Record<string, unknown>>) => (
    <RecognitionPage
      actions={actions}
      viewState={{ ...viewState, features: { recognition } }}
    />
  );
  const initial = feature(viewState, "recognition");
  const structured = (suffix: string, extra: Record<string, unknown> = {}) => ({
    ...initial,
    ...extra,
    structuredResult: {
      url: `https://resource.vibeocr/structured${suffix}.json`,
      mediaType: "application/json",
      byteLength: 4,
    },
  });
  const view = render(page(initial));
  await screen.findByText(/共 12 行/);
  // jsdom 不解码图片：注入自然尺寸并触发 load，行框才会投影（校对层随
  // 结果 URL 重挂，需重新触发）。
  const decodeImage = () => {
    const image = screen.getByRole("img", { name: "识别结果参考图" });
    Object.defineProperties(image, {
      naturalWidth: { value: 800, configurable: true },
      naturalHeight: { value: 400, configurable: true },
    });
    fireEvent.load(image);
  };
  decodeImage();
  const nav = () => screen.getByRole("group", { name: "低置信行核对" });
  const next = () =>
    within(nav()).getByRole("button", { name: "下一个低置信行" });
  const previous = () =>
    within(nav()).getByRole("button", { name: "上一个低置信行" });
  const located = (index: number) =>
    document.querySelector<HTMLElement>(`[data-line-index="${index}"]`);
  const mode = () => screen.getByRole("combobox", { name: "排版模式" });
  // 默认原文下即可发现低置信数量。
  expect(nav()).toHaveTextContent("低置信 3");

  // 下一个 → 第 2 行：同序原文片段滚入视野并获得焦点，不进入编辑、不提交；
  // 左侧原图框与右侧片段同步标示。
  fireEvent.click(next());
  expect(Element.prototype.scrollIntoView).toHaveBeenCalledWith({
    block: "nearest",
  });
  expect(document.activeElement).toBe(located(1));
  expect(screen.queryByRole("textbox")).toBeNull();
  expect(run).not.toHaveBeenCalled();
  expect(nav()).toHaveTextContent("低置信 1/3 · 第 2 行");
  expect(located(1)).toHaveClass("line-hovered");
  expect(screen.getByLabelText("核对行2")).toHaveClass("hovered");
  // 定位滚动也会触发 mouseenter。静止时保留目标，主动悬停让位，移开后恢复。
  fireEvent.mouseEnter(located(4)!);
  expect(located(1)).toHaveClass("line-hovered");
  fireEvent.pointerMove(located(4)!);
  expect(located(4)).toHaveClass("line-hovered");
  expect(located(1)).not.toHaveClass("line-hovered");
  fireEvent.mouseLeave(located(4)!);
  expect(located(1)).toHaveClass("line-hovered");

  // 焦点已在目标行：Enter 就地校正；编辑期间导航禁用，不丢草稿。
  fireEvent.keyDown(located(1)!, { key: "Enter" });
  const editor = screen.getByRole("textbox", { name: "编辑第 2 行" });
  expect(next()).toBeDisabled();
  fireEvent.change(editor, { target: { value: "校正后的第二行" } });
  fireEvent.blur(editor);
  expect(run).toHaveBeenCalledWith({
    type: "recognition.updateLine",
    resourceUri: "https://resource.vibeocr/structured.json",
    lineIndex: 1,
    expectedOldText: "核对行2",
    newText: "校正后的第二行",
  });
  await waitFor(() => expect(editor).not.toBeInTheDocument());
  // 成功回执先到、同源新 URL 尚未发布：此刻开始下一行会随结果重挂丢稿，
  // 导航禁用且锚点保留。
  expect(next()).toBeDisabled();
  expect(previous()).toBeDisabled();
  expect(nav()).toHaveTextContent("低置信 1/3 · 第 2 行");
  fireEvent.keyDown(located(5)!, { key: "Enter" });
  expect(screen.queryByRole("textbox", { name: "编辑第 6 行" })).toBeNull();
  fireEvent.click(located(5)!);
  expect(screen.queryByRole("textbox", { name: "编辑第 6 行" })).toBeNull();
  // 同源校对换 URL：进度保留，重挂的结果树不重复定位夺焦。
  view.rerender(
    page(
      structured("-2", {
        resultEditOrigin: "https://resource.vibeocr/structured.json",
      }),
    ),
  );
  await screen.findByText(/共 12 行/);
  decodeImage();
  expect(nav()).toHaveTextContent("低置信 1/3 · 第 2 行");
  // 导航定位一次，再由失焦保存把校正行滚回一次，焦点不回到行上。
  expect(Element.prototype.scrollIntoView).toHaveBeenCalledTimes(2);
  expect(
    vi.mocked(Element.prototype.scrollIntoView).mock.instances.at(-1),
  ).toBe(located(1));
  expect(located(1)).not.toHaveFocus();
  expect(next()).toBeEnabled();

  // 下一个 → 第 6 行：按宿主下标定位，缺框/重复文字不影响。
  fireEvent.click(next());
  expect(document.activeElement).toBe(located(5));
  expect(nav()).toHaveTextContent("低置信 2/3 · 第 6 行");

  // 一段模式无法精确对应目标行：定位时切换到每行模式并明示，不误跳。
  fireEvent.change(mode(), { target: { value: "merged" } });
  fireEvent.click(next());
  expect(mode()).toHaveValue("line");
  expect(nav()).toHaveTextContent("低置信 3/3 · 第 11 行");
  expect(screen.getByText("已切换到每行模式")).toBeVisible();
  expect(document.activeElement).toBe(located(10));
  expect(located(10)).toHaveClass("line-low-confidence");
  // 手动改回原文（尚未再次跳转）：切换提示清除，定位锚点保留；目标可
  // 对应，原图框继续标示第 11 行。
  fireEvent.change(mode(), { target: { value: "raw" } });
  expect(screen.queryByText("已切换到每行模式")).toBeNull();
  expect(nav()).toHaveTextContent("低置信 3/3 · 第 11 行");
  expect(located(10)).toHaveClass("line-hovered");
  expect(screen.getByLabelText("核对行11")).toHaveClass("hovered");
  // 手动改回一段：锚点仍保留，但当前排版无法对应 —— 两侧都不高亮，不误导。
  fireEvent.change(mode(), { target: { value: "merged" } });
  expect(nav()).toHaveTextContent("低置信 3/3 · 第 11 行");
  expect(document.querySelectorAll(".line-hovered")).toHaveLength(0);
  expect(screen.getByLabelText("核对行11")).not.toHaveClass("hovered");
  // 仍从锚点继续：上一个 → 第 6 行，再次自动切换并明示；随后末尾循环。
  fireEvent.click(previous());
  expect(mode()).toHaveValue("line");
  expect(screen.getByText("已切换到每行模式")).toBeVisible();
  expect(nav()).toHaveTextContent("低置信 2/3 · 第 6 行");
  expect(document.activeElement).toBe(located(5));
  fireEvent.click(next());
  expect(nav()).toHaveTextContent("低置信 3/3 · 第 11 行");
  fireEvent.click(next());
  expect(nav()).toHaveTextContent("低置信 1/3 · 第 2 行");
  fireEvent.click(previous());
  expect(nav()).toHaveTextContent("低置信 3/3 · 第 11 行");
  expect(run).toHaveBeenCalledTimes(1);

  // 新结果（非同源）：定位进度清空，不跨结果沿用下标。
  view.rerender(page(structured("-next")));
  await screen.findByText(/共 12 行/);
  expect(nav()).toHaveTextContent("低置信 3");
  expect(nav()).not.toHaveTextContent("第");
  expect(next()).toBeEnabled();
});

it.each([
  ["smart", true],
  ["smart", false],
  ["raw", true],
  ["raw", false],
] as const)(
  "%s 改成多行后仍可跨行继续校对（回执先到 %s）",
  async (layout, receiptFirst) => {
    // 原文中新增的 b 与目标重名，必须切每行。智能分段的独立段仍可精确证明。
    const corrected = layout === "smart" ? "A\nX" : "A\nb";
    Element.prototype.scrollIntoView = vi.fn();
    const block = (first: string) => {
      const text = [first, "b", "c"];
      return {
        ...structuredPayload,
        lines: text.map((value, i) => ({
          text: value,
          score: 0.4,
          bbox: [0, i * 80, 90, i * 80 + 10],
        })),
        modes: {
          raw: text.join("\n"),
          line: text.join("\n"),
          smart: text.join("\n\n"),
        },
      };
    };
    const blocks = [block("a")];
    const { viewState, actions, run } = setup(false, blocks);
    let confirm!: (ok: boolean) => void;
    run.mockReturnValueOnce(
      new Promise<boolean>((resolve) => {
        confirm = resolve;
      }),
    );
    const view = render(
      <RecognitionPage viewState={viewState} actions={actions} />,
    );
    await screen.findByText(/共 3 行/);
    const mode = screen.getByRole("combobox", { name: "排版模式" });
    fireEvent.change(mode, { target: { value: layout } });
    fireEvent.click(screen.getByRole("button", { name: "下一个低置信行" }));
    fireEvent.keyDown(screen.getByText("a"), { key: "Enter" });
    const first = screen.getByRole("textbox", { name: "编辑第 1 行" });
    fireEvent.change(first, { target: { value: corrected } });
    fireEvent.mouseDown(screen.getByText("b"), { button: 0 });
    fireEvent.blur(first);
    if (receiptFirst) {
      confirm(true);
      await waitFor(() => expect(first).not.toBeInTheDocument());
    }
    blocks[0] = block(corrected);
    view.rerender(
      <RecognitionPage
        actions={actions}
        viewState={{
          ...viewState,
          features: {
            recognition: {
              ...feature(viewState, "recognition"),
              resultEditOrigin: "https://resource.vibeocr/structured.json",
              structuredResult: {
                url: "https://resource.vibeocr/structured-new.json",
                mediaType: "application/json",
                byteLength: 80,
              },
            },
          },
        }}
      />,
    );
    if (!receiptFirst) {
      await screen.findByText(/共 3 行/);
      confirm(true);
    }
    const second = await screen.findByRole("textbox", { name: "编辑第 2 行" });
    expect(second).toHaveValue("b");
    expect(second).toHaveFocus();
    fireEvent.keyDown(second, { key: "Escape" });
    expect(second).not.toBeInTheDocument();
    const refreshed = screen.getByRole("combobox", { name: "排版模式" });
    expect(refreshed).toHaveValue(layout === "smart" ? "smart" : "line");
    expect(refreshed).toBeEnabled();
    expect(
      screen.getByRole("button", { name: "下一个低置信行" }),
    ).toBeEnabled();
    expect(run).toHaveBeenCalledTimes(1);
  },
);

it.each(["raw", "smart"])(
  "%s 退出行内编辑后定位，旧悬停不会盖住核对目标",
  async (mode) => {
    const user = userEvent.setup();
    Element.prototype.scrollIntoView = vi.fn();
    const { viewState, actions, run } = setup(true);
    render(<RecognitionPage viewState={viewState} actions={actions} />);
    await screen.findByText("第一段行一");
    const image = screen.getByRole("img", { name: "识别结果参考图" });
    Object.defineProperties(image, {
      naturalWidth: { value: 800 },
      naturalHeight: { value: 400 },
    });
    fireEvent.load(image);
    if (mode === "smart")
      await user.selectOptions(
        screen.getByRole("combobox", { name: "排版模式" }),
        mode,
      );
    const next = screen.getByRole("button", { name: "下一个低置信行" });
    await user.click(screen.getByText("第一段行一"));
    expect(screen.getByRole("textbox", { name: "编辑第 1 行" })).toHaveFocus();
    await user.hover(next);
    await user.keyboard("{Escape}");
    await user.click(next);
    const target = screen.getByText("第一段行二");
    expect(target).toHaveFocus();
    expect(target).toHaveClass("line-hovered");
    expect(screen.getByLabelText("第一段行二")).toHaveClass("hovered");
    expect(screen.getByLabelText("第一段行一")).not.toHaveClass("hovered");
    expect(run).not.toHaveBeenCalled();
  },
);

it("核对中改点其他图框，移开鼠标和保存失败后仍对应实际编辑行", async () => {
  Element.prototype.scrollIntoView = vi.fn();
  const user = userEvent.setup();
  const { viewState, actions, run } = setup(true);
  run.mockResolvedValue(false);
  render(<RecognitionPage viewState={viewState} actions={actions} />);
  await screen.findByText(/共 2 行/);
  const image = screen.getByRole("img", { name: "识别结果参考图" });
  Object.defineProperties(image, {
    naturalWidth: { value: 800 },
    naturalHeight: { value: 400 },
  });
  fireEvent.load(image);
  const next = screen.getByRole("button", { name: "下一个低置信行" });
  await user.click(next);
  const first = screen.getByLabelText("第一段行一");
  const second = screen.getByLabelText("第一段行二");
  expect(second).toHaveClass("hovered");
  await user.dblClick(first);
  await user.hover(next);
  const editor = screen.getByRole("textbox", { name: "编辑第 1 行" });
  expect(editor).toHaveFocus();
  expect(first).toHaveClass("hovered");
  expect(second).not.toHaveClass("hovered");
  await user.keyboard("修订{Control>}{Enter}{/Control}");
  await screen.findByRole("alert");
  expect(first).toHaveClass("hovered");
  expect(editor).toHaveValue("修订");
  await user.keyboard("{Escape}");
  expect(second).toHaveClass("hovered");
});

it("智能分段中的一行改成多行并发布后，仍能手动校正下一独立段", async () => {
  const user = userEvent.setup();
  const blocks = [structuredPayload];
  const { viewState, actions } = setup(false, blocks);
  const view = render(
    <RecognitionPage viewState={viewState} actions={actions} />,
  );
  await screen.findByText(/共 2 行/);
  await user.selectOptions(
    screen.getByRole("combobox", { name: "排版模式" }),
    "smart",
  );
  await user.click(screen.getByText("第一段行一"));
  const editor = screen.getByRole("textbox", { name: "编辑第 1 行" });
  fireEvent.change(editor, { target: { value: "A\nX" } });
  await user.keyboard("{Control>}{Enter}{/Control}");
  await waitFor(() => expect(editor).not.toBeInTheDocument());
  blocks[0] = {
    ...structuredPayload,
    lines: structuredPayload.lines.map((line, i) =>
      i === 0 ? { ...line, text: "A\nX" } : line,
    ),
    modes: {
      raw: "A\nX\n第一段行二",
      smart: "A\nX\n\n第一段行二",
      line: "A\nX\n第一段行二",
      merged: "A\nX第一段行二",
    },
  };
  view.rerender(
    <RecognitionPage
      actions={actions}
      viewState={{
        ...viewState,
        features: {
          recognition: {
            ...feature(viewState, "recognition"),
            resultEditOrigin: "https://resource.vibeocr/structured.json",
            structuredResult: {
              url: "https://resource.vibeocr/structured-edit.json",
              mediaType: "application/json",
              byteLength: 80,
            },
          },
        },
      }}
    />,
  );
  await screen.findByText(/共 2 行/);
  const second = document.querySelector<HTMLElement>('[data-line-index="1"]');
  expect(second).toHaveTextContent("第一段行二");
  await user.click(second!);
  expect(screen.getByRole("textbox", { name: "编辑第 2 行" })).toHaveFocus();
});

it("无低置信行时不提供可误用的核对跳转", async () => {
  const { viewState, actions } = setup(true, [
    {
      ...structuredPayload,
      lines: [
        { text: "第一段行一", score: 0.8, bbox: [10, 10, 400, 40] },
        { text: "第一段行二", score: null, bbox: null },
      ],
      modes: { raw: "第一段行一\n第一段行二", line: "第一段行一\n第一段行二" },
    },
  ]);
  render(<RecognitionPage actions={actions} viewState={viewState} />);
  await screen.findByText(/共 2 行/);
  expect(screen.queryByRole("group", { name: "低置信行核对" })).toBeNull();
  expect(screen.queryByRole("button", { name: "下一个低置信行" })).toBeNull();
});

it("智能分段的拼接段与低置信行文本相同时不误定位，改切每行模式", async () => {
  Element.prototype.scrollIntoView = vi.fn();
  const tops = [0, 12, 80, 92];
  const lines = ["甲", "乙", "甲乙", "丙"].map((text, index) => ({
    text,
    score: index === 2 ? 0.5 : 0.9,
    bbox: [0, tops[index]!, 100, tops[index]! + 10],
  }));
  const { viewState, actions } = setup(true, [
    {
      ...structuredPayload,
      lines,
      // 宿主智能分段把第 1、2 行拼成首段：文本与低置信的第 3 行相同。
      modes: { line: "甲\n乙\n甲乙\n丙", smart: "甲乙\n\n甲乙丙" },
    },
  ]);
  render(<RecognitionPage actions={actions} viewState={viewState} />);
  await screen.findByText(/共 4 行/);
  const mode = screen.getByRole("combobox", { name: "排版模式" });
  fireEvent.change(mode, { target: { value: "smart" } });
  fireEvent.click(screen.getByRole("button", { name: "下一个低置信行" }));
  expect(mode).toHaveValue("line");
  expect(screen.getByText("已切换到每行模式")).toBeVisible();
  expect(document.activeElement).toBe(
    document.querySelector('[data-line-index="2"]'),
  );
});

it("loads raw text only on demand when structured content is available", async () => {
  const { actions, viewState } = setup(false);
  render(<RecognitionPage actions={actions} viewState={viewState} />);
  await screen.findByText("第一段行一");
  expect(fetch).toHaveBeenCalledTimes(1);
  const summary = screen.getByText("原始文本");
  fireEvent.click(summary);
  await waitFor(() => expect(fetch).toHaveBeenCalledTimes(2));
  await waitFor(() =>
    expect(summary.parentElement).toHaveTextContent("第一段行一 第一段行二"),
  );
  fireEvent.click(summary);
  fireEvent.click(summary);
  expect(fetch).toHaveBeenCalledTimes(2);
});

it("shows raw text and an actionable warning when the structured preview fails", async () => {
  const { actions, viewState } = setup(false);
  vi.mocked(fetch).mockImplementation(async (url) =>
    String(url).endsWith(".json")
      ? new Response("", { status: 410 })
      : new Response("文字仍可读取"),
  );
  render(<RecognitionPage actions={actions} viewState={viewState} />);
  expect(await screen.findByRole("alert")).toHaveTextContent("无法读取");
  expect(await screen.findByText("文字仍可读取")).toBeVisible();
});

it.each(["行", "合并单元格"])(
  "恢复后保留%s草稿并向新地址提交",
  async (kind) => {
    const table = kind !== "行";
    const source = table ? "1250.00" : "第一段行二";
    const { actions, viewState, run } = setup(
      false,
      table
        ? [
            {
              type: "table",
              table: {
                schema_version: 1,
                row_count: 1,
                column_count: 2,
                cells: [
                  { row: 0, column: 0, rowspan: 1, colspan: 2, text: source },
                ],
              },
            },
          ]
        : [structuredPayload],
    );
    const user = userEvent.setup();
    const old = "https://resource.vibeocr/structured.json";
    const fresh = "https://resource.vibeocr/structured-new.json";
    const page = (renewed: boolean) => (
      <RecognitionPage
        actions={actions}
        viewState={{
          ...viewState,
          capabilities: [...viewState.capabilities, "recognition.renewResult"],
          features: {
            recognition: {
              ...feature(viewState, "recognition"),
              canEditTableCells: table,
              structuredResult: {
                url: renewed ? fresh : old,
                displayKey: renewed ? old : undefined,
                mediaType: "application/json",
                byteLength: 4,
              },
            },
          },
        }}
      />
    );
    const view = render(page(false));
    const field = await screen.findByText(source);
    if (table) await user.dblClick(field);
    else {
      await user.selectOptions(
        screen.getByRole("combobox", { name: "排版模式" }),
        "line",
      );
      await user.click(screen.getByText(source));
    }
    const editor = screen.getByRole("textbox", {
      name: table ? "编辑第 1 行第 1 列" : "编辑第 2 行",
    });
    fireEvent.change(editor, { target: { value: "1324.52" } });
    await user.click(screen.getByRole("button", { name: "恢复校对" }));
    expect(run).toHaveBeenCalledTimes(1);
    expect(run).toHaveBeenCalledWith({
      type: "recognition.renewResult",
      resourceUri: "https://resource.vibeocr/result.txt",
    });
    view.rerender(page(true));
    expect(editor).toHaveFocus();
    expect(editor).toHaveValue("1324.52");
    expect(fetch).toHaveBeenCalledTimes(1);
    await user.keyboard("{Control>}{Enter}{/Control}");
    expect(run).toHaveBeenLastCalledWith({
      ...(table
        ? {
            type: "recognition.updateTableCell",
            blockIndex: 0,
            row: 0,
            column: 0,
          }
        : { type: "recognition.updateLine", lineIndex: 1 }),
      resourceUri: fresh,
      expectedOldText: source,
      newText: "1324.52",
    });
  },
);

it("整份校对恢复失败时，仅重读原文仍可用", async () => {
  const { actions, viewState, run } = setup(false);
  const state = {
    ...viewState,
    capabilities: [
      ...viewState.capabilities,
      "recognition.renewText",
      "recognition.renewResult",
    ],
  };
  run.mockImplementation(
    async ({ type }) => type !== "recognition.renewResult",
  );
  vi.mocked(fetch).mockImplementation(async (url) =>
    String(url).endsWith("fresh.txt")
      ? new Response("金额 1250.00")
      : new Response("", { status: 410 }),
  );
  const view = render(<RecognitionPage actions={actions} viewState={state} />);
  await screen.findByText(/原文暂时无法读取/);
  expect(screen.getAllByText(/“恢复校对”/)).toHaveLength(1);
  expect(screen.queryByRole("button", { name: "重新读取" })).toBeNull();
  fireEvent.click(screen.getByRole("button", { name: "恢复校对" }));
  await screen.findByText(/恢复失败/);
  expect(screen.queryByText(/校对内容暂时无法读取/)).toBeNull();
  const resourceUri = "https://resource.vibeocr/result.txt";
  expect(run).toHaveBeenCalledWith({
    type: "recognition.renewResult",
    resourceUri,
  });
  fireEvent.click(await screen.findByRole("button", { name: "重新读取" }));
  expect(run).toHaveBeenCalledWith({
    type: "recognition.renewText",
    resourceUri,
  });
  view.rerender(
    <RecognitionPage
      actions={actions}
      viewState={{
        ...state,
        features: {
          recognition: {
            ...feature(state, "recognition"),
            result: {
              url: "https://resource.vibeocr/fresh.txt",
              byteLength: 15,
              mediaType: "text/plain",
            },
          },
        },
      }}
    />,
  );
  expect(await screen.findByText("金额 1250.00")).toBeVisible();
  expect(screen.getByText(/校对内容暂时无法读取/)).toBeVisible();
});

it("续发图片只更换读取地址，换图才清空编辑上下文", async () => {
  const { viewState, actions } = setup(true);
  const state = {
    ...viewState,
    capabilities: [
      ...viewState.capabilities,
      "recognition.annotation",
      "recognition.renewResult",
    ],
  };
  const view = render(<RecognitionPage actions={actions} viewState={state} />);
  await screen.findByRole("img", { name: "识别结果参考图" });
  fireEvent.click(screen.getByRole("button", { name: "编辑图片" }));
  const toolbar = () =>
    within(screen.getByRole("toolbar", { name: "图片编辑工具" }));
  fireEvent.click(toolbar().getByRole("button", { name: "旋转 90°" }));
  const undo = () => toolbar().getByRole("button", { name: "撤销" });
  expect(undo()).toBeEnabled();
  const update = (same: boolean) => {
    const ref = (name: string, mediaType: string) => ({
      url: "https://resource.vibeocr/" + (same ? "renewed-" : "other-") + name,
      mediaType,
      byteLength: 4,
      displayKey: same ? "https://resource.vibeocr/" + name : undefined,
    });
    view.rerender(
      <RecognitionPage
        actions={actions}
        viewState={{
          ...state,
          features: {
            recognition: {
              ...feature(state, "recognition"),
              input: ref("input.png", "image/png"),
              resultImage: ref("result-image.png", "image/png"),
              result: ref("result.txt", "text/plain"),
              structuredResult: ref("structured.json", "application/json"),
            },
          },
        }}
      />,
    );
  };
  update(true);
  expect(undo()).toBeEnabled();
  fireEvent.click(screen.getByRole("button", { name: "图像校对" }));
  expect(screen.getByRole("img", { name: "识别结果参考图" })).toHaveAttribute(
    "src",
    "https://resource.vibeocr/renewed-result-image.png",
  );
  update(false);
  await screen.findByRole("img", { name: "识别结果参考图" });
  fireEvent.click(screen.getByRole("button", { name: "编辑图片" }));
  expect(undo()).toBeDisabled();
});

it("keeps the original text expanded when the host renews an expired lease", async () => {
  const { actions, viewState, run } = setup(false);
  const state = {
    ...viewState,
    capabilities: [...viewState.capabilities, "recognition.renewText"],
  };
  vi.mocked(fetch).mockImplementation(async (url) =>
    String(url).endsWith(".json")
      ? new Response(JSON.stringify([structuredPayload]))
      : String(url).endsWith("fresh.txt")
        ? new Response("恢复的原文")
        : new Response("", { status: 410 }),
  );
  const view = render(<RecognitionPage actions={actions} viewState={state} />);
  await screen.findByText("第一段行一");
  fireEvent.click(screen.getByText("原始文本"));
  fireEvent.click(await screen.findByRole("button", { name: "重新读取" }));
  await waitFor(() =>
    expect(run).toHaveBeenCalledWith({
      type: "recognition.renewText",
      resourceUri: "https://resource.vibeocr/result.txt",
    }),
  );
  view.rerender(
    <RecognitionPage
      actions={actions}
      viewState={{
        ...state,
        features: {
          recognition: {
            ...feature(state, "recognition"),
            result: {
              url: "https://resource.vibeocr/fresh.txt",
              byteLength: 15,
              mediaType: "text/plain",
            },
          },
        },
      }}
    />,
  );
  expect(await screen.findByText("恢复的原文")).toBeVisible();
  expect(screen.getByText("原始文本").parentElement).toHaveAttribute("open");
  expect(screen.getByText("第一段行一")).toBeVisible();
});
