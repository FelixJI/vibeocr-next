import { cleanup, fireEvent, render, screen } from "@testing-library/react";
import type { ComponentProps } from "react";
import { afterEach, expect, it, vi } from "vitest";
import { LineFindBar } from "./LineFindBar";

afterEach(cleanup);

function renderBar(
  overrides: Partial<ComponentProps<typeof LineFindBar>> = {},
) {
  const onChange = vi.fn();
  const onLocate = vi.fn();
  const onClose = vi.fn();
  const outer = vi.fn();
  const view = render(
    // 外层代表结果区的 Enter/Esc 层级与文档命令。
    <div onKeyDown={outer}>
      <LineFindBar
        value={{ query: "注", digitsOnly: false }}
        total={5}
        disabled={false}
        onChange={onChange}
        onLocate={onLocate}
        onClose={onClose}
        {...overrides}
      />
    </div>,
  );
  const input = screen.getByRole("searchbox", { name: "查找文字" });
  return { ...view, input, onChange, onLocate, onClose, outer };
}

it("显示序号与行号；挂载即聚焦；无匹配与无条件时提示不同且不能定位", () => {
  const bar = renderBar({ position: 2, line: 14, switchedToLines: true });
  expect(screen.getByRole("status")).toHaveTextContent(
    "匹配 2/5 · 第 14 行已切换到每行模式",
  );
  expect(bar.input).toHaveFocus();
  bar.rerender(
    <LineFindBar
      value={{ query: "注", digitsOnly: false }}
      total={0}
      disabled={false}
      onChange={bar.onChange}
      onLocate={bar.onLocate}
      onClose={bar.onClose}
    />,
  );
  expect(screen.getByRole("status")).toHaveTextContent("无匹配");
  expect(screen.getByRole("button", { name: "下一个匹配" })).toBeDisabled();
  fireEvent.keyDown(screen.getByRole("searchbox"), { key: "Enter" });
  expect(bar.onLocate).not.toHaveBeenCalled();
  bar.rerender(
    <LineFindBar
      value={{ query: "", digitsOnly: false }}
      total={0}
      disabled={false}
      onChange={bar.onChange}
      onLocate={bar.onLocate}
      onClose={bar.onClose}
    />,
  );
  expect(screen.getByRole("status").textContent).toBe("");
});

it("Enter/Shift+Enter 定位并保持输入焦点，IME 合成中不触发；Esc 关闭不交给外层", () => {
  const bar = renderBar();
  expect(fireEvent.keyDown(bar.input, { key: "Enter" })).toBe(false);
  expect(fireEvent.keyDown(bar.input, { key: "Enter", shiftKey: true })).toBe(
    false,
  );
  fireEvent.keyDown(bar.input, { key: "Enter", isComposing: true });
  fireEvent.keyDown(bar.input, { key: "Escape", isComposing: true });
  expect(bar.onLocate.mock.calls).toEqual([
    [1, true],
    [-1, true],
  ]);
  expect(bar.onClose).not.toHaveBeenCalled();
  // 合成中的按键交给输入法与外层自身的 IME 守卫，查找栏不拦截。
  expect(bar.outer).toHaveBeenCalledTimes(2);
  bar.outer.mockClear();
  expect(fireEvent.keyDown(bar.input, { key: "Escape" })).toBe(false);
  expect(bar.onClose).toHaveBeenCalledTimes(1);
  expect(bar.outer).not.toHaveBeenCalled();
});

it("按钮触发不保持输入焦点；输入与勾选只改条件；关闭按钮直接关闭", () => {
  const bar = renderBar();
  fireEvent.click(screen.getByRole("button", { name: "上一个匹配" }));
  fireEvent.click(screen.getByRole("button", { name: "下一个匹配" }));
  expect(bar.onLocate.mock.calls).toEqual([
    [-1, false],
    [1, false],
  ]);
  fireEvent.change(bar.input, { target: { value: "备注" } });
  fireEvent.click(screen.getByRole("checkbox", { name: "含数字行" }));
  expect(bar.onChange.mock.calls).toEqual([
    [{ query: "备注", digitsOnly: false }],
    [{ query: "注", digitsOnly: true }],
  ]);
  fireEvent.click(screen.getByRole("button", { name: "关闭查找" }));
  expect(bar.onClose).toHaveBeenCalledTimes(1);
});

it("禁用时控件不可用，按下不会夺走行内编辑的焦点", () => {
  renderBar({ disabled: true });
  expect(screen.getByRole("searchbox")).toBeDisabled();
  expect(screen.getByRole("button", { name: "关闭查找" })).toBeDisabled();
  // 禁用按钮只挡 click；按下仍须阻止默认的聚焦转移。
  expect(
    fireEvent.pointerDown(screen.getByRole("button", { name: "关闭查找" })),
  ).toBe(false);
  expect(fireEvent.pointerDown(screen.getByRole("searchbox"))).toBe(false);
});
