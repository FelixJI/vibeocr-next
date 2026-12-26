import {
  Button,
  Popover,
  PopoverSurface,
  PopoverTrigger,
  Textarea,
} from "@fluentui/react-components";
import { useId, useState } from "react";
import { isImeCompositionEvent } from "../app/keyboard";
import type { PdfPageActions } from "../app/types";
import { parsePdfSelection } from "./pdfSelectionRange";

export function PdfPageRange({
  pageCount,
  selectedCount,
  disabled,
  run,
}: {
  readonly pageCount: number;
  readonly selectedCount: number;
  readonly disabled: boolean;
  readonly run: PdfPageActions["run"];
}) {
  const id = useId();
  const [draft, setDraft] = useState<string>();
  const [request, setRequest] = useState<"idle" | "waiting" | "failed">("idle");
  const preview = draft?.trim()
    ? parsePdfSelection(draft, pageCount)
    : undefined;
  const error = preview && "error" in preview ? preview.error : undefined;
  const pages = preview && "pages" in preview ? preview.pages : undefined;
  const waiting = request === "waiting";

  async function apply() {
    if (disabled || waiting || !pages) return;
    setRequest("waiting");
    const ok = await run({ type: "pdf.selectPages", pages });
    setRequest(ok ? "idle" : "failed");
    if (ok) setDraft(undefined);
  }

  return (
    <Popover
      size="small"
      open={draft !== undefined}
      onOpenChange={(_, data) => {
        if (data.open && (waiting || disabled)) return;
        if (!waiting) setRequest("idle");
        setDraft(data.open ? "" : undefined);
      }}
      positioning={{
        position: "below",
        align: "start",
        offset: 6,
        autoSize: "height",
      }}
    >
      <PopoverTrigger disableButtonEnhancement>
        <Button size="small" disabled={disabled || waiting}>
          按页码选择
        </Button>
      </PopoverTrigger>
      <PopoverSurface className="pdf-range-sheet" aria-label="按页码选择">
        <div className="pdf-range-heading">
          <label htmlFor={id}>页码范围</label>
          <span>共 {pageCount} 页</span>
        </div>
        <Textarea
          id={id}
          aria-describedby={`${id}-hint ${id}-preview`}
          aria-invalid={!!error}
          rows={2}
          value={draft ?? ""}
          placeholder="例如 1, 3-5, r1"
          disabled={disabled}
          readOnly={waiting}
          onChange={(_, data) => {
            setDraft(data.value);
            setRequest("idle");
          }}
          onKeyDown={(event) => {
            if (isImeCompositionEvent(event.nativeEvent)) {
              event.stopPropagation();
              return;
            }
            if (event.key === "Enter" && !event.shiftKey) {
              event.preventDefault();
              if (!event.repeat) void apply();
            }
          }}
        />
        <p id={`${id}-hint`}>
          用逗号分隔多段，r1 表示最后一页。按 Enter 应用。
        </p>
        <p
          id={`${id}-preview`}
          role="status"
          className={
            error || request === "failed" ? "is-error" : "pdf-range-preview"
          }
        >
          {error ??
            (waiting
              ? "正在提交勾选…"
              : request === "failed"
                ? "未确认新的勾选，请核对总览后重试。"
                : pages
                  ? `将选中 ${pages.length} 页，替换当前勾选的 ${selectedCount} 页。`
                  : "应用后会替换当前勾选。")}
        </p>
        <div className="pdf-range-actions">
          <Button
            size="small"
            onClick={() => setDraft(undefined)}
            disabled={waiting}
          >
            取消
          </Button>
          <Button
            size="small"
            appearance="primary"
            disabled={!pages || disabled || waiting}
            onClick={() => void apply()}
          >
            替换勾选
          </Button>
        </div>
      </PopoverSurface>
    </Popover>
  );
}
