import { act, cleanup, render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, expect, it, vi } from "vitest";
import type { AppAction, AppActions, AppViewState } from "../app/types";
import { BatchPage } from "./BatchPage";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

const pdf = {
  id: "contract",
  name: "合同.pdf",
  statusCode: "batch.item.pending",
  pageRange: "1-3",
  supportsPageRange: true,
};

function queue(
  batch: Record<string, unknown>,
  run: AppActions["run"] = vi.fn(async () => true),
  capabilities = ["batch.add", "batch.run", "batch.export"],
  recover = vi.fn(),
) {
  const viewState: AppViewState = {
    connected: true,
    revision: 1,
    route: "batch",
    theme: "light",
    runtimeLabel: "已连接",
    capabilities,
    features: { batch: { itemCount: 1, items: [pdf], ...batch } },
  };
  return (
    <BatchPage
      viewState={viewState}
      actions={{ run, navigate: vi.fn(), setTheme: vi.fn(), recover }}
    />
  );
}

it("keeps the current draft when an earlier file gains a preview and an older receipt resolves", async () => {
  const cell = { row: 0, column: 0, rowspan: 1, colspan: 1, text: "原单元格" };
  const table = {
    schema_version: 1,
    row_count: 1,
    column_count: 1,
    cells: [cell],
  };
  vi.stubGlobal(
    "fetch",
    vi.fn(async () => new Response(JSON.stringify([{ type: "table", table }]))),
  );
  let settle!: (ok: boolean) => void;
  const save = new Promise<boolean>((resolve) => {
    settle = resolve;
  });
  const run = vi.fn(async (action: AppAction) =>
    action.type === "batch.updateStructureCell" ? save : true,
  );
  const user = userEvent.setup();
  const target = (version: number) => ({
    ...pdf,
    statusCode: "batch.item.completed",
    canEditTableCells: true,
    structuredResult: {
      url: `https://resource.vibeocr/contract-${version}.json`,
      mediaType: "application/json",
      byteLength: 16,
    },
  });
  const prior = {
    id: "prior",
    name: "前一份.png",
    inputKind: "image",
    statusCode: "batch.item.pending",
  };
  const snapshot = (version: number, ready: boolean) =>
    queue(
      {
        itemCount: 2,
        completedCount: ready ? 2 : 1,
        items: [
          ready
            ? {
                ...prior,
                statusCode: "batch.item.completed",
                resultSummary: "前一份结果",
              }
            : prior,
          target(version),
        ],
      },
      run,
    );
  const view = render(snapshot(1, false));
  await user.dblClick(await screen.findByRole("cell", { name: "原单元格" }));
  const editor = () => screen.getByDisplayValue("原单元格");
  await user.type(editor(), "修订");
  view.rerender(snapshot(1, true));
  const draft = screen.getByDisplayValue(/修订/);
  expect(draft).toBeVisible();
  await user.click(draft);
  await user.keyboard("{Control>}{Enter}{/Control}");
  expect(run).toHaveBeenCalledWith(
    expect.objectContaining({ type: "batch.updateStructureCell" }),
  );
  view.rerender(snapshot(2, true));
  await user.dblClick(await screen.findByRole("cell", { name: "原单元格" }));
  expect(editor()).toBeVisible();
  await act(async () => settle(true));
  expect(screen.getByRole("button", { name: "清空队列" })).toBeDisabled();
});

const start = () => screen.getByRole("button", { name: "开始识别" });
const range = () =>
  screen.getByRole("textbox", { name: "合同.pdf 的页码范围" });

it.each([true, false])(
  "waits for the last page range before starting and preserves rejected input (accepted=%s)",
  async (accepted) => {
    const user = userEvent.setup();
    let resolve!: (value: boolean) => void;
    const save = new Promise<boolean>((done) => {
      resolve = done;
    });
    const run = vi.fn(async (action: AppAction) =>
      action.type === "batch.setItemPageRange" ? save : true,
    );
    render(queue({}, run));
    await user.clear(range());
    await user.type(range(), accepted ? "2,r1" : "1,,3");
    await user.click(start());
    expect(run).toHaveBeenCalledWith({
      type: "batch.setItemPageRange",
      itemId: pdf.id,
      pageRange: accepted ? "2,r1" : "1,,3",
    });
    expect(run).not.toHaveBeenCalledWith({ type: "batch.start" });
    await act(async () => resolve(accepted));
    if (accepted) {
      expect(run).toHaveBeenLastCalledWith({ type: "batch.start" });
      expect(range()).toHaveValue("2,r1");
    } else {
      expect(screen.getByRole("alert")).toHaveTextContent("页码未保存");
      expect(range()).toHaveValue("1,,3");
      expect(range()).toHaveAttribute("aria-invalid", "true");
      await user.click(start());
      expect(run).not.toHaveBeenCalledWith({ type: "batch.start" });
      await user.click(range());
      await user.keyboard("{Escape}");
      expect(range()).toHaveValue("1-3");
      expect(screen.queryByRole("alert")).toBeNull();
      await user.click(start());
      expect(run).toHaveBeenLastCalledWith({ type: "batch.start" });
    }
  },
);

it("reports processed files across the entire queue and locks conflicting actions during cancellation", () => {
  const { rerender } = render(
    queue({
      itemCount: 50,
      completedCount: 26,
      failedCount: 4,
      isRunning: true,
      isCancelling: true,
      items: [{ ...pdf, statusCode: "batch.item.running" }],
    }),
  );
  expect(
    screen.getByRole("progressbar", { name: "批量识别进度" }),
  ).toHaveAttribute("aria-valuetext", "已处理 30/50，成功 26，失败 4");
  expect(screen.getByRole("button", { name: "正在取消" })).toBeDisabled();
  expect(screen.getByRole("button", { name: "添加文件" })).toBeDisabled();
  expect(screen.getByRole("button", { name: "导出全部" })).toBeDisabled();
  expect(start()).toBeDisabled();

  rerender(
    queue({
      itemCount: 50,
      completedCount: 49,
      unconfirmedCount: 1,
      items: [{ ...pdf, statusCode: "batch.item.ownershipunknown" }],
    }),
  );
  expect(screen.getByText(/1 项未确认/)).toBeVisible();
  expect(start()).toBeDisabled();

  rerender(
    queue({
      itemCount: 50,
      completedCount: 50,
      items: [
        {
          id: "img",
          name: "发票.png",
          inputKind: "image",
          supportsPageRange: false,
          statusCode: "batch.item.completed",
          resultSummary: "应付金额 128.00 元",
        },
      ],
    }),
  );
  expect(screen.getByText("全部完成")).toBeVisible();
  expect(start()).toBeDisabled();
  expect(screen.queryByRole("textbox")).toBeNull();
  expect(screen.queryByText(/转换为 PDF/)).toBeNull();
  const preview = screen.getByRole("region", { name: "结果预览" });
  expect(preview).toHaveTextContent("应付金额 128.00 元");
  expect(preview).not.toHaveTextContent("尚无结果");
  expect(screen.getByRole("button", { name: "导出全部" })).toBeEnabled();
});

it("shows a failed preview without swallowing it as an empty structured result", async () => {
  const user = userEvent.setup();
  vi.stubGlobal(
    "fetch",
    vi.fn(async () => new Response("", { status: 410 })),
  );
  render(
    queue({
      completedCount: 1,
      items: [
        {
          ...pdf,
          statusCode: "batch.item.completed",
          structuredResult: {
            url: "/gone",
            mediaType: "application/json",
            byteLength: 100,
          },
        },
      ],
    }),
  );
  await user.click(
    screen.getByRole("button", { name: "查看 合同.pdf 的结构化结果" }),
  );
  expect(await screen.findByRole("alert")).toHaveTextContent("无法读取");
  expect(screen.getByRole("button", { name: "导出全部" })).toBeEnabled();
});

it("preserves page changes until a receipt, including when the host snapshot arrives first", async () => {
  const user = userEvent.setup();
  let settle!: (ok: boolean) => void;
  const saved = new Promise<boolean>((resolve) => {
    settle = resolve;
  });
  const run = vi.fn(async (action: AppAction) =>
    action.type === "batch.setItemPageRange" ? saved : true,
  );
  const { rerender } = render(queue({}, run));
  await user.clear(range());
  await user.type(range(), "2");
  await user.tab();
  rerender(queue({ items: [{ ...pdf, pageRange: "2" }] }, run));
  await user.click(start());
  expect(run).not.toHaveBeenCalledWith({ type: "batch.start" });
  await act(async () => settle(true));
  expect(
    run.mock.calls.filter(([action]) => action.type === "batch.start"),
  ).toHaveLength(1);
});

it("keeps a rejected range retryable and allows recognition of a changed completed PDF", async () => {
  const user = userEvent.setup();
  const run = vi
    .fn<AppActions["run"]>(async () => true)
    .mockResolvedValueOnce(false);
  render(
    queue(
      {
        completedCount: 1,
        items: [
          {
            ...pdf,
            statusCode: "batch.item.completed",
            resultSummary: "旧结果",
          },
        ],
      },
      run,
    ),
  );
  expect(start()).toBeDisabled();
  await user.clear(range());
  await user.type(range(), "3");
  expect(start()).toBeEnabled();
  await user.click(start());
  expect(range()).toHaveFocus();
  expect(screen.getByRole("button", { name: "导出全部" })).toBeDisabled();
  await user.click(screen.getByRole("button", { name: "重试保存页码" }));
  expect(run).toHaveBeenLastCalledWith({
    type: "batch.setItemPageRange",
    itemId: pdf.id,
    pageRange: "3",
  });
  expect(run).toHaveBeenCalledTimes(2);
  expect(screen.queryByRole("alert")).toBeNull();
});

it("never starts from a delayed page-range receipt after leaving the queue", async () => {
  const user = userEvent.setup();
  let settle!: (ok: boolean) => void;
  const saved = new Promise<boolean>((resolve) => {
    settle = resolve;
  });
  const run = vi.fn(async (action: AppAction) =>
    action.type === "batch.setItemPageRange" ? saved : true,
  );
  const { unmount } = render(queue({}, run));
  await user.clear(range());
  await user.type(range(), "2");
  await user.click(start());
  unmount();
  await act(async () => settle(true));
  expect(run).not.toHaveBeenCalledWith({ type: "batch.start" });
});

it("fetches only the selected long text and discards its preview on selection change", async () => {
  const user = userEvent.setup();
  const fetchText = vi.fn(
    async (url: string) =>
      new Response(url.endsWith("/1") ? "第一份全文" : "第二份全文"),
  );
  vi.stubGlobal("fetch", fetchText);
  const items = [1, 2].map((id) => ({
    id: String(id),
    name: `收据${id}.png`,
    inputKind: "image",
    statusCode: "batch.item.completed",
    textResult: { url: "/text/" + id, mediaType: "text/plain", byteLength: 0 },
    canEditTableCells: "true",
    problem: { detail: "invalid" },
    selectedPageCount: [],
  }));
  render(queue({ itemCount: 2, completedCount: 2, items }));
  expect(await screen.findByText("第一份全文")).toBeVisible();
  expect(fetchText).toHaveBeenCalledTimes(1);
  await user.click(
    screen.getByRole("button", { name: "查看 收据2.png 的文本结果" }),
  );
  expect(await screen.findByText("第二份全文")).toBeVisible();
  expect(screen.queryByText("第一份全文")).toBeNull();
  expect(fetchText).toHaveBeenCalledTimes(2);
});

it("uses the host window size on short final pages in both directions", async () => {
  const user = userEvent.setup();
  const run = vi.fn<AppActions["run"]>(async () => true);
  const group = { itemCount: 41, windowSize: 20 };
  const { rerender } = render(queue({ ...group, windowStart: 40 }, run));
  await user.click(screen.getByRole("button", { name: "上一组" }));
  expect(run).toHaveBeenLastCalledWith({ type: "batch.setWindow", start: 20 });
  rerender(queue({ ...group, windowStart: 20 }, run));
  await user.click(screen.getByRole("button", { name: "下一组" }));
  expect(run).toHaveBeenLastCalledWith({ type: "batch.setWindow", start: 40 });
});

it("shows partial export scope and only reports host-confirmed files, retaining missing-image warnings", () => {
  const result = {
    ...pdf,
    statusCode: "batch.item.failed",
    selectedPageCount: 3,
    completedPageCount: 2,
    resultSummary: "部分内容",
  };
  const state = {
    itemCount: 2,
    failedCount: 1,
    hasExportableResults: true,
    items: [result],
  };
  const { rerender } = render(queue(state));
  const preview = screen.getByRole("region", { name: "结果预览" });
  expect(preview).toHaveTextContent("只导出已识别的页面");
  rerender(
    queue({
      ...state,
      exportedCount: 1,
      exportIncomplete: true,
      problem: "导出中断",
    }),
  );
  expect(preview).toHaveTextContent("已确认导出 1 个文件");
  expect(preview).toHaveTextContent("部分图片缺失");
  expect(screen.getByText("导出中断")).toBeVisible();
  rerender(queue({ itemCount: 0, items: [] }));
  expect(preview).not.toHaveTextContent("已确认导出");
});

it("lets the user explicitly retry an unavailable preview without resubmitting OCR", async () => {
  const user = userEvent.setup();
  const run = vi.fn<AppActions["run"]>(async () => true);
  const fetchText = vi
    .fn()
    .mockResolvedValueOnce(new Response("", { status: 503 }))
    .mockResolvedValueOnce(new Response("重新读取的结果"));
  vi.stubGlobal("fetch", fetchText);
  render(
    queue(
      {
        completedCount: 1,
        items: [
          {
            ...pdf,
            statusCode: "batch.item.completed",
            textResult: {
              url: "/text",
              byteLength: 0,
              mediaType: "text/plain",
            },
          },
        ],
      },
      run,
    ),
  );
  await user.click(await screen.findByRole("button", { name: "重新读取" }));
  expect(await screen.findByText("重新读取的结果")).toBeVisible();
  expect(fetchText).toHaveBeenCalledTimes(2);
  expect(run).not.toHaveBeenCalledWith({ type: "batch.start" });
});

it("keeps a failed range in view when a move would cross a group boundary", async () => {
  const user = userEvent.setup();
  const run = vi.fn<AppActions["run"]>(
    async ({ type }) => type !== "batch.setItemPageRange",
  );
  render(queue({ itemCount: 21, windowStart: 19 }, run));
  await user.clear(range());
  await user.type(range(), "1,,3");
  await user.click(screen.getByRole("button", { name: "下移 合同.pdf" }));
  expect(await screen.findByRole("alert")).toHaveTextContent("页码未保存");
  expect(run).not.toHaveBeenCalledWith(
    expect.objectContaining({ type: "batch.moveItem" }),
  );
  expect(range()).toHaveFocus();
  await user.keyboard("{Escape}");
  await user.click(screen.getByRole("button", { name: "下移 合同.pdf" }));
  expect(run).toHaveBeenLastCalledWith({
    type: "batch.moveItem",
    itemId: pdf.id,
    delta: 1,
  });
});

it("uses the previous group boundary when mixed files occupy different space", async () => {
  const user = userEvent.setup();
  const run = vi.fn<AppActions["run"]>(async () => true);
  render(
    queue(
      {
        itemCount: 51,
        windowStart: 50,
        previousWindowStart: 30,
        windowSize: 1,
      },
      run,
    ),
  );
  await user.click(screen.getByRole("button", { name: "上一组" }));
  expect(run).toHaveBeenLastCalledWith({ type: "batch.setWindow", start: 30 });
});

it("labels truncated content when creating the preview failed and offers a manual retry", async () => {
  const user = userEvent.setup();
  const run = vi.fn<AppActions["run"]>(async () => true);
  render(
    queue(
      {
        completedCount: 1,
        hasExportableResults: true,
        items: [
          {
            ...pdf,
            statusCode: "batch.item.completed",
            resultSummary: "截取的开头…",
            previewUnavailable: true,
          },
        ],
      },
      run,
    ),
  );
  expect(screen.getByRole("alert")).toHaveTextContent("预览");
  expect(screen.getByText("截取的开头…")).toBeVisible();
  expect(screen.getByRole("button", { name: "导出全部" })).toBeEnabled();
  await user.click(screen.getByRole("button", { name: "重新读取" }));
  expect(run).toHaveBeenCalledWith({ type: "batch.setWindow", start: 0 });
});

const failedFile = (id: string) => ({
  id,
  name: "重名.png",
  inputKind: "image",
  statusCode: "batch.item.failed",
});
const firstGroup = {
  itemCount: 41,
  failedCount: 3,
  nextFailed: { id: "last", index: 40 },
  items: Array.from({ length: 40 }, (_, index) =>
    index === 0 || index === 39
      ? failedFile(String(index))
      : {
          id: String(index),
          name: "其他.png",
          inputKind: "image",
          statusCode: "batch.item.pending",
        },
  ),
};
const finalGroup = {
  itemCount: 41,
  failedCount: 3,
  nextFailed: { id: "0", index: 0 },
  windowStart: 40,
  windowSize: 1,
  items: [failedFile("last")],
};
const failedLink = () =>
  screen.getByRole("button", { name: /定位下一个失败项/ });
const selectedRow = () =>
  document.querySelector('li.batch-item[aria-current="true"]');

it("starts with this group, distinguishes duplicate names and cycles over the last file", async () => {
  const user = userEvent.setup();
  const run = vi.fn<AppActions["run"]>(async () => true);
  const { rerender } = render(queue(firstGroup, run));
  failedLink().focus();
  await user.keyboard("{Enter}");
  expect(selectedRow()).toHaveFocus();
  expect(selectedRow()).toHaveTextContent("01重名.png");
  await user.click(failedLink());
  expect(selectedRow()).toHaveTextContent("40重名.png");
  expect(run).not.toHaveBeenCalled();
  await user.click(failedLink());
  expect(run).toHaveBeenCalledWith({ type: "batch.setWindow", start: 40 });
  expect(failedLink()).toBeDisabled();
  rerender(queue(finalGroup, run));
  expect(selectedRow()).toHaveTextContent("41重名.png");
  await user.click(failedLink());
  expect(run).toHaveBeenLastCalledWith({ type: "batch.setWindow", start: 0 });
  rerender(queue(firstGroup, run));
  expect(selectedRow()).toHaveTextContent("01重名.png");
  expect(run).toHaveBeenCalledTimes(2);
});

it("wraps within the group, re-locates a sole cancellation and keeps a partial result distinct", async () => {
  const user = userEvent.setup();
  const run = vi.fn<AppActions["run"]>(async () => true);
  render(
    queue(
      {
        itemCount: 3,
        failedCount: 2,
        cancelledCount: 1,
        items: [
          {
            ...pdf,
            statusCode: "batch.item.failed",
            selectedPageCount: 3,
            completedPageCount: 2,
            problem: "第 2 页无法解码",
            resultSummary: "部分内容",
          },
          { ...failedFile("c"), statusCode: "batch.item.cancelled" },
          failedFile("b"),
        ],
      },
      run,
    ),
  );
  for (const n of ["01", "03", "01"]) {
    await user.click(failedLink());
    expect(selectedRow()).toHaveTextContent(n);
  }
  const preview = screen.getByRole("region", { name: "结果预览" });
  expect(preview).toHaveTextContent(
    "失败 · 已完成 2 页，共选 3 页 · 第 2 页无法解码",
  );
  expect(preview).toHaveTextContent("部分内容");
  expect(
    screen.getByRole("button", { name: "查看 合同.pdf 的文本结果" }),
  ).toHaveFocus();
  const cancel = screen.getByRole("button", { name: /定位下一个已取消项/ });
  for (let i = 0; i < 2; i++) {
    cancel.focus();
    await user.keyboard(" ");
    expect(selectedRow()).toHaveFocus();
    expect(selectedRow()).toHaveTextContent("02重名.png");
  }
  expect(preview).not.toHaveTextContent("部分内容");
  expect(preview).toHaveTextContent("任务已取消，没有可预览的结果。");
  expect(run).not.toHaveBeenCalled();
});

it("does not borrow another item's preview or offer a retry for unconfirmed ownership", async () => {
  const user = userEvent.setup();
  const run = vi.fn<AppActions["run"]>(async () => true);
  render(
    queue(
      {
        itemCount: 2,
        completedCount: 1,
        unconfirmedCount: 1,
        items: [
          {
            ...failedFile("good"),
            statusCode: "batch.item.completed",
            resultSummary: "别的结果",
          },
          {
            ...failedFile("unknown"),
            statusCode: "batch.item.ownershipunknown",
          },
        ],
      },
      run,
    ),
  );
  const preview = screen.getByRole("region", { name: "结果预览" });
  expect(preview).toHaveTextContent("别的结果");
  await user.click(screen.getByRole("button", { name: /定位下一个未确认项/ }));
  expect(selectedRow()).toHaveFocus();
  expect(selectedRow()).not.toHaveTextContent("重试");
  expect(preview).toHaveTextContent("状态未确认，没有可预览的结果。");
  expect(preview).not.toHaveTextContent("别的结果");
  expect(screen.getByRole("button", { name: "开始识别" })).toBeDisabled();
  expect(run).not.toHaveBeenCalled();
});

it("drops a rejected or obsolete receipt even when a target snapshot arrives first", async () => {
  const user = userEvent.setup();
  let settle!: (ok: boolean) => void;
  const run = vi.fn<AppActions["run"]>(
    () =>
      new Promise<boolean>((resolve) => {
        settle = resolve;
      }),
  );
  const { rerender } = render(queue(finalGroup, run));
  await user.click(failedLink());
  await user.click(failedLink());
  await user.click(failedLink());
  expect(run).toHaveBeenCalledTimes(1);
  rerender(queue(firstGroup, run));
  expect(selectedRow()).toBeNull();
  await act(async () => settle(false));
  expect(selectedRow()).toBeNull();
  expect(screen.getByText("未能定位到目标，请重试。")).toBeVisible();
  expect(failedLink()).toBeEnabled();
  rerender(queue(finalGroup, run));
  await user.click(failedLink());
  rerender(queue({ ...finalGroup, isRunning: true }, run));
  expect(failedLink()).toBeDisabled();
  await act(async () => settle(true));
  rerender(queue(firstGroup, run));
  expect(selectedRow()).toBeNull();
  expect(failedLink()).toBeEnabled();
});

it("does not jump to a replacement file or wait indefinitely for a missing snapshot", async () => {
  const user = userEvent.setup();
  const run = vi.fn<AppActions["run"]>(async () => true);
  const recover = vi.fn();
  const { rerender } = render(queue(finalGroup, run, undefined, recover));
  await user.click(failedLink());
  await user.click(failedLink());
  await user.click(screen.getByRole("button", { name: "重新同步队列" }));
  expect(recover).toHaveBeenCalledTimes(1);
  expect(failedLink()).toBeDisabled();
  expect(run).toHaveBeenCalledTimes(1);
  rerender(queue({ ...firstGroup, items: [failedFile("replacement")] }, run));
  expect(selectedRow()).toBeNull();
  expect(screen.getByText("队列已变化，未定位到目标。")).toBeVisible();
  expect(failedLink()).toBeEnabled();
  await user.click(failedLink());
  await user.click(failedLink());
  rerender(
    queue(
      {
        ...finalGroup,
        items: [{ ...failedFile("last"), statusCode: "batch.item.completed" }],
      },
      run,
    ),
  );
  expect(screen.getByText("队列已变化，未定位到目标。")).toBeVisible();
  expect(selectedRow()).toBeNull();
  expect(screen.getByRole("listitem").contains(document.activeElement)).toBe(
    false,
  );
});

it("keeps draft focus within a group and refuses a cross-group move while editing pages", async () => {
  const user = userEvent.setup();
  const run = vi.fn<AppActions["run"]>(async () => true);
  render(queue({ ...firstGroup, items: [pdf, failedFile("a")] }, run));
  await user.type(range(), "2");
  await user.click(failedLink());
  expect(selectedRow()).toHaveTextContent("02重名.png");
  expect(range()).toHaveFocus();
  await user.click(failedLink());
  expect(
    screen.getByText("页码尚未保存，请先保存或恢复后再定位其他分组。"),
  ).toBeVisible();
  expect(range()).toHaveValue("1-32");
  expect(range()).toHaveFocus();
  await user.keyboard("{Escape}");
  expect(range()).toHaveValue("1-3");
  expect(screen.queryByText(/页码尚未保存/)).toBeNull();
  expect(run).not.toHaveBeenCalled();
});

it("hides zero counts and handles an unavailable target without sending a command", async () => {
  const user = userEvent.setup();
  const run = vi.fn<AppActions["run"]>(async () => true);
  const done = {
    completedCount: 1,
    items: [{ ...pdf, statusCode: "batch.item.completed" }],
  };
  const { rerender } = render(queue(done, run));
  expect(screen.queryByRole("button", { name: /定位下一个/ })).toBeNull();
  for (const nextFailed of [{ index: -2 }, { index: 41, id: "missing" }]) {
    rerender(
      queue({ ...done, itemCount: 41, failedCount: 1, nextFailed }, run),
    );
    await user.click(failedLink());
    expect(screen.getByText("没有可定位的目标。")).toBeVisible();
  }
  expect(run).not.toHaveBeenCalled();
});

it("uses the bridge's inclusive upper limit when locating a file", async () => {
  const user = userEvent.setup();
  const run = vi.fn<AppActions["run"]>(async () => true);
  const group = (index: number) =>
    queue(
      {
        itemCount: 1_000_002,
        failedCount: 1,
        nextFailed: { index, id: "target" },
        items: [pdf],
      },
      run,
    );
  const { rerender } = render(group(1_000_001));
  await user.click(failedLink());
  expect(screen.getByText("没有可定位的目标。")).toBeVisible();
  expect(run).not.toHaveBeenCalled();
  rerender(group(1_000_000));
  await user.click(failedLink());
  expect(run).toHaveBeenCalledWith({
    type: "batch.setWindow",
    start: 1_000_000,
  });
});
