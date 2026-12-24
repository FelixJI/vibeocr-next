import {
  act,
  cleanup,
  fireEvent,
  render,
  screen,
  waitFor,
} from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";

import {
  ResultImageTextOverlay,
  type IndexedResultLine,
} from "./ResultImageTextOverlay";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

const loadWithSize = (
  image: HTMLImageElement,
  width: number,
  height: number,
) => {
  // jsdom 不解码图片：注入自然尺寸后触发 load（无 RO 时回退 1:1）。
  Object.defineProperties(image, {
    naturalWidth: { value: width, configurable: true },
    naturalHeight: { value: height, configurable: true },
  });
  fireEvent.load(image);
};

function stubResizeObserver() {
  const callbacks: (() => void)[] = [];
  class ResizeObserverStub {
    constructor(callback: () => void) {
      callbacks.push(callback);
    }
    observe(): void {}
    disconnect(): void {}
  }
  vi.stubGlobal("ResizeObserver", ResizeObserverStub);
  return {
    resize: () => callbacks.forEach((callback) => callback()),
  };
}

describe("result image text overlay", () => {
  it("projects result line boxes and low-confidence marks onto the image", () => {
    const lines: IndexedResultLine[] = [
      {
        index: 0,
        line: { text: "高置信行", score: 0.9, bbox: [0, 0, 500, 100] },
      },
      {
        index: 1,
        line: { text: "低置信行", score: 0.58, bbox: [0, 200, 500, 300] },
      },
    ];
    render(
      <ResultImageTextOverlay
        imageUrl="https://resource.vibeocr/result-image.png"
        lines={lines}
        onUpdateLine={vi.fn(async () => true)}
      />,
    );
    const image = screen.getByRole("img", {
      name: "识别结果参考图",
    }) as HTMLImageElement;
    loadWithSize(image, 1000, 600);

    const first = screen.getByLabelText("高置信行");
    expect(first).toHaveStyle({
      left: "0px",
      top: "0px",
      width: "500px",
      height: "60px",
    });
    expect(first).not.toHaveClass("low-confidence");
    expect(first).toBeEmptyDOMElement();
    const low = screen.getByLabelText("低置信行");
    expect(low).toHaveClass("low-confidence");
    expect(low).toHaveAttribute("title", "置信度: 58.0%");
  });

  it("reprojects boxes when the layout resizes through ResizeObserver", () => {
    const observer = stubResizeObserver();
    const lines: IndexedResultLine[] = [
      {
        index: 0,
        line: { text: "行文本", score: null, bbox: [0, 0, 500, 100] },
      },
    ];
    const { container } = render(
      <ResultImageTextOverlay
        imageUrl="https://resource.vibeocr/result-image.png"
        lines={lines}
        onUpdateLine={vi.fn(async () => true)}
      />,
    );
    const image = screen.getByRole("img", {
      name: "识别结果参考图",
    }) as HTMLImageElement;
    loadWithSize(image, 1000, 500);
    const stage = container.querySelector(".result-image-stage") as HTMLElement;
    const line = screen.getByLabelText("行文本");
    expect(line).toHaveStyle({ width: "500px", height: "50px" });

    // 面板/窗口缩放：舞台 1:1 → 1:2 缩小，行框即时重投影。
    Object.defineProperties(stage, {
      clientWidth: { value: 500, configurable: true },
      clientHeight: { value: 250, configurable: true },
    });
    act(() => observer.resize());
    expect(line).toHaveStyle({ width: "250px", height: "25px" });
  });

  it("悬停行框上报行下标，受侧高亮下标时对应行加亮", () => {
    const lines: IndexedResultLine[] = [
      {
        index: 0,
        line: { text: "第一行", score: 0.9, bbox: [0, 0, 500, 100] },
      },
      {
        index: 3,
        line: { text: "第四行", score: 0.9, bbox: [0, 200, 500, 300] },
      },
    ];
    const onHoverLine = vi.fn();
    const view = render(
      <ResultImageTextOverlay
        imageUrl="https://resource.vibeocr/result-image.png"
        lines={lines}
        onHoverLine={onHoverLine}
      />,
    );
    loadWithSize(
      screen.getByRole("img", { name: "识别结果参考图" }) as HTMLImageElement,
      1000,
      600,
    );
    // 图上悬停 → 上报宿主行下标（右侧结果行同步加亮）。
    fireEvent.mouseEnter(screen.getByLabelText("第四行"));
    expect(onHoverLine).toHaveBeenCalledWith(3);
    fireEvent.mouseLeave(screen.getByLabelText("第四行"));
    expect(onHoverLine).toHaveBeenCalledWith(undefined);
    // 右侧悬停回传的 highlightIndex 同步加亮图上对应行框。
    view.rerender(
      <ResultImageTextOverlay
        imageUrl="https://resource.vibeocr/result-image.png"
        lines={lines}
        onHoverLine={onHoverLine}
        highlightIndex={3}
      />,
    );
    expect(screen.getByLabelText("第四行")).toHaveClass("hovered");
    expect(screen.getByLabelText("第一行")).not.toHaveClass("hovered");
  });

  it("starts editing via Enter on a focused line and keeps drafts on failure", async () => {
    const lines: IndexedResultLine[] = [
      {
        index: 1,
        line: { text: "旧行文本", score: 0.8, bbox: [10, 10, 400, 80] },
      },
    ];
    const onUpdateLine = vi.fn(async () => false);
    render(
      <ResultImageTextOverlay
        imageUrl="https://resource.vibeocr/result-image.png"
        lines={lines}
        onUpdateLine={onUpdateLine}
      />,
    );
    loadWithSize(
      screen.getByRole("img", { name: "识别结果参考图" }) as HTMLImageElement,
      1000,
      500,
    );

    // 键盘可达：聚焦行框后 Enter 开始编辑（原索引随行携带，不因无 bbox 行漂移）。
    const trigger = screen.getByLabelText("旧行文本");
    trigger.focus();
    await fireEvent.keyDown(trigger, { key: "Enter" });
    const editor = screen.getByRole("textbox", { name: "编辑第 2 行" });
    await fireEvent.change(editor, { target: { value: "新行文本" } });
    await fireEvent.click(screen.getByRole("button", { name: "保存" }));
    expect(onUpdateLine).toHaveBeenCalledWith(1, "旧行文本", "新行文本");

    // 失败保留草稿可重试，Escape 取消。
    await waitFor(() =>
      expect(screen.getByText(/保存失败/)).toBeInTheDocument(),
    );
    expect(
      (
        screen.getByRole("textbox", {
          name: "编辑第 2 行",
        }) as HTMLTextAreaElement
      ).value,
    ).toBe("新行文本");
    await fireEvent.keyDown(editor, { key: "Escape" });
    expect(
      screen.queryByRole("textbox", { name: "编辑第 2 行" }),
    ).not.toBeInTheDocument();
  });

  it("commits a successful edit and hides the editor", async () => {
    const lines: IndexedResultLine[] = [
      {
        index: 0,
        line: { text: "旧行文本", score: null, bbox: [0, 0, 500, 100] },
      },
    ];
    const onUpdateLine = vi.fn(async () => true);
    render(
      <ResultImageTextOverlay
        imageUrl="https://resource.vibeocr/result-image.png"
        lines={lines}
        onUpdateLine={onUpdateLine}
      />,
    );
    loadWithSize(
      screen.getByRole("img", { name: "识别结果参考图" }) as HTMLImageElement,
      1000,
      500,
    );

    await fireEvent.dblClick(screen.getByLabelText("旧行文本"));
    await fireEvent.change(
      screen.getByRole("textbox", { name: "编辑第 1 行" }),
      {
        target: { value: "新行文本" },
      },
    );
    await fireEvent.click(screen.getByRole("button", { name: "保存" }));

    await waitFor(() =>
      expect(
        screen.queryByRole("textbox", { name: "编辑第 1 行" }),
      ).not.toBeInTheDocument(),
    );
    expect(onUpdateLine).toHaveBeenCalledWith(0, "旧行文本", "新行文本");
  });

  it("双击/Enter 上报跳转回调且不在图上打开编辑器", async () => {
    const lines: IndexedResultLine[] = [
      {
        index: 0,
        line: { text: "第一行", score: 0.9, bbox: [0, 0, 500, 100] },
      },
    ];
    const onActivateLine = vi.fn();
    render(
      <ResultImageTextOverlay
        imageUrl="https://resource.vibeocr/result-image.png"
        lines={lines}
        onUpdateLine={vi.fn(async () => true)}
        onActivateLine={onActivateLine}
      />,
    );
    loadWithSize(
      screen.getByRole("img", { name: "识别结果参考图" }) as HTMLImageElement,
      1000,
      500,
    );

    // 跳转模式：双击与键盘 Enter 都只上报宿主行下标，图上不再出现
    // 原位编辑器。
    await fireEvent.dblClick(screen.getByLabelText("第一行"));
    expect(onActivateLine).toHaveBeenCalledTimes(1);
    expect(onActivateLine).toHaveBeenCalledWith(0);
    expect(
      screen.queryByRole("textbox", { name: "编辑第 1 行" }),
    ).not.toBeInTheDocument();

    const trigger = screen.getByLabelText("第一行");
    trigger.focus();
    await fireEvent.keyDown(trigger, { key: "Enter" });
    expect(onActivateLine).toHaveBeenCalledTimes(2);
    expect(
      screen.queryByRole("textbox", { name: "编辑第 1 行" }),
    ).not.toBeInTheDocument();
  });
});

it("keeps valid bbox lines when another result line has no bbox", () => {
  render(
    <ResultImageTextOverlay
      imageUrl="/result.png"
      lines={[
        { index: 0, line: { text: "无位置", score: null, bbox: null } },
        {
          index: 1,
          line: { text: "有位置", score: 0.9, bbox: [0, 0, 100, 100] },
        },
      ]}
    />,
  );
  loadWithSize(
    screen.getByRole("img", { name: "识别结果参考图" }) as HTMLImageElement,
    1000,
    500,
  );
  expect(screen.queryByText("无位置")).not.toBeInTheDocument();
  expect(screen.getByLabelText("有位置")).toBeInTheDocument();
});

describe("长图校对", () => {
  const lines: IndexedResultLine[] = [
    { index: 0, line: { text: "缺框", score: null, bbox: null } },
    { index: 11, line: { text: "重复", score: 0.8, bbox: [10, 99, 500, 101] } },
    {
      index: 831,
      line: { text: "重复", score: 0.71, bbox: [10, 899, 500, 901] },
    },
  ];
  const props = { fit: true, imageUrl: "/long.png", lines };

  it("仅已解码且有框的长图允许在局部与全图间切换，结果替换或出错时清空", () => {
    const view = render(<ResultImageTextOverlay {...props} />);
    const toggle = () =>
      screen.queryByRole("button", { name: /查看全图|查看局部/ });
    expect(toggle()).toBeNull();
    const image = screen.getByRole("img") as HTMLImageElement;
    loadWithSize(image, 1000, 600);
    expect(toggle()).toBeNull();
    loadWithSize(image, 240, 32768);
    expect(toggle()).toHaveTextContent("查看全图");
    fireEvent.click(toggle()!);
    expect(toggle()).toHaveTextContent("查看局部");

    view.rerender(
      <ResultImageTextOverlay {...props} key="next" imageUrl="/next.png" />,
    );
    expect(toggle()).toBeNull();
    expect(screen.queryAllByLabelText("重复")).toHaveLength(0);
    const next = screen.getByRole("img") as HTMLImageElement;
    loadWithSize(next, 336, 23544);
    expect(toggle()).toHaveTextContent("查看全图");
    fireEvent.error(next);
    expect(screen.getByText("参考图不可用")).toBeInTheDocument();
    expect(screen.queryAllByLabelText("重复")).toHaveLength(0);
    expect(toggle()).toBeNull();

    view.rerender(<ResultImageTextOverlay {...props} key="empty" lines={[]} />);
    loadWithSize(screen.getByRole("img") as HTMLImageElement, 336, 23544);
    expect(screen.getByRole("img", { name: "图片预览" })).toBeInTheDocument();
    expect(toggle()).toBeNull();
  });

  it("依宿主原行号定位，图上悬停及恢复原高亮不抢走手动滚动位置", () => {
    const view = render(<ResultImageTextOverlay {...props} />);
    loadWithSize(screen.getByRole("img") as HTMLImageElement, 336, 23544);
    const viewport = screen.getByRole("region", { name: "长图局部校对" });
    Object.defineProperties(viewport, {
      clientHeight: { value: 400 },
      scrollHeight: { value: 20000 },
    });
    const highlight = (index: number) =>
      view.rerender(
        <ResultImageTextOverlay {...props} highlightIndex={index} />,
      );
    highlight(831);
    expect(viewport.scrollTop).toBe(17800);
    const [first, last] = screen.getAllByLabelText("重复");
    expect(last).toHaveClass("hovered");
    viewport.scrollTop = 1860;
    fireEvent.scroll(viewport);
    fireEvent.mouseEnter(first!);
    highlight(11);
    expect(viewport.scrollTop).toBe(1860);
    fireEvent.mouseLeave(first!);
    highlight(831);
    expect(viewport.scrollTop).toBe(1860);
    highlight(0);
    expect(last).not.toHaveClass("hovered");
    expect(viewport.scrollTop).toBe(1860);
    highlight(11);
    expect(viewport.scrollTop).toBe(1800);
  });
});
