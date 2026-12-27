import {
  Button,
  Popover,
  PopoverSurface,
  PopoverTrigger,
} from "@fluentui/react-components";
import { useState } from "react";
import type { PdfPageActions } from "../app/types";

// 页码来自宿主的有序勾选集合。仅合并显示，提交原下标供宿主复核。
function pageRanges(pages: readonly number[]): string {
  const ranges: string[] = [];
  for (let i = 0; i < pages.length; i++) {
    const start = pages[i]! + 1;
    while (i + 1 < pages.length && pages[i + 1] === pages[i]! + 1) i++;
    const end = pages[i]! + 1;
    ranges.push(start === end ? String(start) : `${start}–${end}`);
  }
  return ranges.join("、");
}

export function PdfPageCopy({
  name,
  pages,
  disabled,
  actions,
}: {
  readonly name: string;
  readonly pages: readonly number[];
  readonly disabled: boolean;
  readonly actions: PdfPageActions;
}) {
  const [open, setOpen] = useState(false);
  const [waiting, setWaiting] = useState(false);
  const [notice, setNotice] = useState("");
  const limit =
    pages.length > 512
      ? "单次导出最多 512 页，请减少勾选。"
      : pages.some((page) => page > 4095)
        ? "请在前 4096 页内勾选。"
        : undefined;
  const blocked = disabled || waiting || !!limit || !pages.length;

  async function submit() {
    if (blocked) return;
    setWaiting(true);
    setNotice("");
    const command = { type: "pdf.exportPages", pages } as const;
    const result = actions.runWithReceipt
      ? await actions.runWithReceipt(command)
      : (await actions.run(command))
        ? "succeeded"
        : "unconfirmed";
    setWaiting(false);
    if (result === "succeeded") setOpen(false);
    else
      setNotice(
        result === "rejected"
          ? "未提交导出，请核对当前勾选和文字草稿。"
          : "未收到确认，请先核对输出目录。",
      );
  }

  return (
    <>
      <Popover
        size="small"
        open={open}
        onOpenChange={(_, data) => {
          if (waiting || (data.open && blocked)) return;
          setOpen(data.open);
          if (data.open) setNotice("");
        }}
        positioning={{
          position: "below",
          align: "start",
          offset: 6,
          autoSize: "height",
        }}
      >
        <PopoverTrigger disableButtonEnhancement>
          <Button size="small" disabled={blocked}>
            导出勾选页
          </Button>
        </PopoverTrigger>
        <PopoverSurface
          className="pdf-range-sheet pdf-copy-sheet"
          aria-label="导出勾选页"
        >
          <strong>{name}</strong>
          <p className="pdf-range-preview">第 {pageRanges(pages)} 页</p>
          <p>
            按页码顺序另存为新
            PDF，原件和保存目标不变。表单保留当前外观，不可编辑。签名失效，分享前请核对敏感信息。
          </p>
          {notice && (
            <p role="alert" className="is-error">
              {notice}
            </p>
          )}
          <div className="pdf-range-actions">
            <Button
              size="small"
              disabled={waiting}
              onClick={() => setOpen(false)}
            >
              取消
            </Button>
            <Button
              size="small"
              appearance="primary"
              disabled={blocked}
              onClick={() => void submit()}
            >
              {waiting ? "正在等待确认…" : `选择目录并导出 ${pages.length} 页`}
            </Button>
          </div>
        </PopoverSurface>
      </Popover>
      {limit && <span role="status">{limit}</span>}
    </>
  );
}
