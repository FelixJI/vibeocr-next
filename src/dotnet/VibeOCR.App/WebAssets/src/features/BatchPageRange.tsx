import { Button, Input } from "@fluentui/react-components";
import { useEffect, useId, useRef, useState } from "react";
import { isImeCompositionEvent } from "../app/keyboard";
import type { useBatchPageRanges } from "./useBatchPageRanges";

export const PAGE_RANGE_HINT =
  "页码从 1 开始；留空沿用 MinerU 默认范围，其他模式默认全部。填写 1,3-5 可指定多页，r1 表示最后一页。";

export function BatchPageRange({
  item,
  disabled,
  ranges,
}: {
  readonly item: { id: string; name: string; pageRange?: string };
  readonly disabled: boolean;
  readonly ranges: ReturnType<typeof useBatchPageRanges>;
}) {
  const original = item.pageRange ?? "";
  const input = useRef<HTMLInputElement>(null);
  // 回执先到时显示已接受的值，宿主快照先到时保留正在等待的提交。
  const [accepted, setAccepted] = useState<{
    previous: string;
    value: string;
  }>();
  const saved = accepted?.previous === original ? accepted.value : original;
  const [draft, setDraft] = useState<string>();
  const [state, setState] = useState<"idle" | "saving" | "failed">("idle");
  const failed = state === "failed";
  const errorId = useId();
  const { discard, blocked } = ranges;
  useEffect(() => () => discard(item.id), [discard, item.id]);
  useEffect(() => {
    if (failed && blocked?.id === item.id && !disabled) input.current?.focus();
  }, [blocked, disabled, failed, item.id]);

  function reset() {
    discard(item.id);
    setDraft(undefined);
    setState("idle");
  }

  async function commit() {
    if (state === "saving" || draft === undefined) return;
    const value = draft.trim().toLowerCase();
    if (value === saved) {
      reset();
      return;
    }
    setState("saving");
    if (await ranges.save(item.id, value)) {
      setAccepted({ previous: original, value });
      setDraft(undefined);
      setState("idle");
    } else setState("failed");
  }

  return (
    <>
      <span aria-hidden="true">页码</span>
      <Input
        size="small"
        ref={input}
        aria-label={`${item.name} 的页码范围`}
        aria-describedby={failed ? errorId : "batch-page-range-hint"}
        aria-invalid={failed || undefined}
        title={PAGE_RANGE_HINT}
        placeholder="默认范围或 1,3-5"
        value={draft ?? saved}
        disabled={disabled}
        readOnly={state === "saving"}
        onChange={(_, data) => {
          if (data.value.trim().toLowerCase() === saved) discard(item.id);
          else ranges.change(item.id);
          setDraft(data.value);
          setState("idle");
        }}
        onBlur={() => {
          if (!failed) void commit();
        }}
        onKeyDown={(event) => {
          if (state === "saving" || isImeCompositionEvent(event.nativeEvent))
            return;
          if (event.key === "Escape") {
            event.preventDefault();
            reset();
          } else if (event.key === "Enter") {
            event.preventDefault();
            if (failed) void commit();
            else event.currentTarget.blur();
          }
        }}
      />
      {state === "saving" && <small role="status">正在保存页码…</small>}
      {failed && (
        <small id={errorId} role="alert">
          页码未保存，请检查范围。按 Esc 恢复原值。
          <Button
            size="small"
            appearance="subtle"
            disabled={disabled}
            onClick={() => void commit()}
          >
            重试保存页码
          </Button>
        </small>
      )}
    </>
  );
}
