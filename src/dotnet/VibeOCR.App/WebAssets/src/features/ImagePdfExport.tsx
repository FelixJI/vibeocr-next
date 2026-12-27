import {
  Button,
  Popover,
  PopoverSurface,
  PopoverTrigger,
} from "@fluentui/react-components";
import { Files } from "lucide-react";
import { useState } from "react";
import type { AppActions } from "../app/types";
import type { useImageConversion } from "./useImageConversion";
import "./ImagePdfExport.css";

export function ImagePdfExport({
  state,
  count,
  busy,
  disabled,
  actions,
}: {
  readonly state: NonNullable<ReturnType<typeof useImageConversion>["pdf"]>;
  readonly count: number;
  readonly busy: boolean;
  readonly disabled: boolean;
  readonly actions: AppActions;
}) {
  const [open, setOpen] = useState(false);
  const [pending, setPending] = useState(false);
  const [problem, setProblem] = useState("");
  const blocked =
    disabled ||
    pending ||
    state.phase === "cancelling" ||
    (!busy && (count === 0 || count > 512));
  const message =
    problem ||
    (pending
      ? "正在等待桌面确认…"
      : count > 512 && !busy
        ? "每份 PDF 最多 512 张，请分批合并。"
        : state.message);

  async function send() {
    if (blocked) return;
    setOpen(false);
    setPending(true);
    setProblem("");
    const action = busy
      ? ({
          type: "imageConversion.cancelPdf",
          generation: state.generation,
        } as const)
      : ({
          type: "imageConversion.createPdf",
          generation: state.generation,
          queueRevision: state.revision,
          itemCount: count,
        } as const);
    const result = actions.runWithReceipt
      ? await actions.runWithReceipt(action)
      : (await actions.run(action))
        ? "succeeded"
        : "unconfirmed";
    // 回执可能先于状态。新一代任务或新阶段由桌面投影替换这个组件。
    if (result === "succeeded") return;
    setPending(false);
    setProblem(
      result === "rejected" && !busy
        ? "未开始合并，请核对队列后重试。"
        : "结果未确认，请先核对输出目录。",
    );
  }

  return (
    <div className="image-pdf-export">
      {busy ? (
        <Button size="small" disabled={blocked} onClick={() => void send()}>
          取消合并
        </Button>
      ) : (
        <Popover
          size="small"
          open={open}
          onOpenChange={(_, data) => setOpen(data.open && !blocked)}
          positioning={{
            position: "below",
            align: "start",
            offset: 6,
            autoSize: "height",
          }}
        >
          <PopoverTrigger disableButtonEnhancement>
            <Button
              size="small"
              icon={<Files size={15} aria-hidden="true" />}
              disabled={blocked}
            >
              合并为 PDF
            </Button>
          </PopoverTrigger>
          <PopoverSurface
            className="image-pdf-sheet"
            aria-label="按队列顺序合并为 PDF"
          >
            <strong>合并全部 {count} 张图片</strong>
            <p>
              按队列顺序每张一页，输出为“合并图片.pdf”。重名时自动编号，不覆盖已有文件。
            </p>
            <p>
              不使用转换预设。保留原分辨率，透明区域填白，JPEG
              会重新编码。仅支持静态图片，不自动识别文字。
            </p>
            <p>
              单张最多 64 MiB、6400 万像素，单边最长 32768 像素。合计最多 1.28
              亿像素，PDF 不超过 128 MiB。
            </p>
            <div className="conversion-actions">
              <Button size="small" onClick={() => setOpen(false)}>
                取消
              </Button>
              <Button
                size="small"
                appearance="primary"
                disabled={blocked}
                onClick={() => void send()}
              >
                选择目录并合并 {count} 页
              </Button>
            </div>
          </PopoverSurface>
        </Popover>
      )}
      {message ? (
        <span
          role="status"
          className={
            problem || state.phase === "failed" ? "image-pdf-error" : undefined
          }
        >
          {message}
        </span>
      ) : (
        <span>按队列顺序，每张一页</span>
      )}
    </div>
  );
}
