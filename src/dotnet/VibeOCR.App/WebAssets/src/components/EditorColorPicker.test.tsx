import {
  cleanup,
  fireEvent,
  render,
  screen,
  within,
} from "@testing-library/react";
import { afterEach, expect, it, vi } from "vitest";
import { EditorColorPicker } from "./EditorColorPicker";

afterEach(cleanup);

it("颜色输入只提交完整十六进制值，RGB 滑块保留其他通道", () => {
  const change = vi.fn();
  render(
    <EditorColorPicker label="自定义颜色" value="#123456" onChange={change} />,
  );
  fireEvent.click(screen.getByRole("button", { name: "自定义颜色" }));
  const input = screen.getByRole("textbox", { name: "十六进制颜色" });
  fireEvent.change(input, { target: { value: "#zzzzzz" } });
  expect(change).not.toHaveBeenCalled();
  fireEvent.change(input, { target: { value: "#ABCDEF" } });
  expect(change).toHaveBeenLastCalledWith("#abcdef");
  fireEvent.change(screen.getByRole("slider", { name: "红" }), {
    target: { value: "255" },
  });
  expect(change).toHaveBeenLastCalledWith("#ff3456");
});

it("面板内可见色盘一键选色：当前色标记为已选，点选即提交", () => {
  const change = vi.fn();
  render(
    <EditorColorPicker label="自定义颜色" value="#1F6FEB" onChange={change} />,
  );
  fireEvent.click(screen.getByRole("button", { name: "自定义颜色" }));
  const palette = screen.getByRole("group", { name: "常用色盘" });
  expect(palette.querySelectorAll("button")).toHaveLength(8);
  expect(
    within(palette).getByRole("button", { name: "色盘 #1f6feb" }),
  ).toHaveAttribute("aria-pressed", "true");
  fireEvent.click(
    within(palette).getByRole("button", { name: "色盘 #12a150" }),
  );
  expect(change).toHaveBeenLastCalledWith("#12a150");
  // 不依赖原生颜色输入：面板内没有 <input type=color>。
  expect(document.querySelector('input[type="color"]')).toBeNull();
});
