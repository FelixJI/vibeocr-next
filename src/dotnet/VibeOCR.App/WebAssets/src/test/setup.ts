import "@testing-library/jest-dom/vitest";
import { afterEach, vi } from "vitest";

Object.defineProperty(HTMLCanvasElement.prototype, "getContext", {
  configurable: true,
  value: vi.fn(() => null),
});

// jsdom 31.2 只识别鼠标指针 1。画布和视口测试会合成多个指针，按实际按下、
// 松开与取消事件维护捕获状态，未激活的指针仍须报错。
const pointers = new Map<number, HTMLElement | null>();
document.addEventListener(
  "pointerdown",
  (event) => pointers.set(event.pointerId, null),
  true,
);
for (const type of ["pointerup", "pointercancel"] as const) {
  document.addEventListener(type, (event) => pointers.delete(event.pointerId));
}
afterEach(() => pointers.clear());

HTMLElement.prototype.setPointerCapture = function (id) {
  if (!pointers.has(id)) {
    throw new DOMException("Inactive pointer", "NotFoundError");
  }
  pointers.set(id, this);
};
HTMLElement.prototype.hasPointerCapture = function (id) {
  return pointers.get(id) === this;
};
HTMLElement.prototype.releasePointerCapture = function (id) {
  if (this.hasPointerCapture(id)) pointers.set(id, null);
};
