import { act, cleanup, renderHook } from "@testing-library/react";
import { afterEach, expect, it, vi } from "vitest";
import type { FeatureProps } from "./FeatureValues";
import { useImageConversion } from "./useImageConversion";

afterEach(cleanup);

it("完整重新同步后，同样的项数和队列修订也不能复用旧文件的重试序号", async () => {
  const convert = vi.fn(async () => "rejected" as const);
  const props: FeatureProps = {
    actions: {
      run: async () => true,
      runWithReceipt: convert,
      navigate: vi.fn(),
      setTheme: vi.fn(),
    },
    viewState: {
      connected: true,
      revision: 10,
      route: "imageConversion",
      theme: "light",
      runtimeLabel: "已连接",
      capabilities: ["imageConversion.convert"],
      features: {
        imageConversion: {
          itemCount: 1,
          queueRevision: 1,
          items: [{ id: "first", name: "同名.png" }],
        },
        settings: { imageOutputDirectory: "C:/synthetic" },
      },
    },
  };
  const { result, rerender } = renderHook(useImageConversion, {
    initialProps: props,
  });
  await act(() => result.current.start());
  expect(result.current.canRetry).toBe(true);

  rerender({
    ...props,
    viewState: {
      ...props.viewState,
      recoveryGeneration: 2,
      features: {
        ...props.viewState.features,
        imageConversion: {
          itemCount: 1,
          queueRevision: 1,
          items: [{ id: "replacement", name: "同名.png" }],
        },
      },
    },
  });
  expect(result.current.canRetry).toBe(false);
  expect(result.current.status).toContain("重新同步");
  await act(() => result.current.start(true));
  expect(convert).toHaveBeenCalledOnce();
});
