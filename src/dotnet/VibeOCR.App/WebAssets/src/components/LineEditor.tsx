import { Button } from "@fluentui/react-components";
import { InlineResultEditing } from "./resultHistory";
import { useContext, useEffect, useRef, useState } from "react";
import { isImeCompositionEvent } from "../app/keyboard";
export function LineEditor({
  label,
  initialText,
  initialDraft = initialText,
  caret,
  submitButtonText = "保存",
  lengthLimit,
  shouldRefocusOnError,
  errorMessage = "保存失败：结果已更新或该行内容已变化，请重试。",
  onSubmit,
  onCancel,
}: {
  readonly label: string;
  readonly initialText: string;
  readonly initialDraft?: string;
  readonly caret?: number;
  readonly submitButtonText?: string;
  readonly lengthLimit?: number;
  readonly shouldRefocusOnError?: () => boolean;
  readonly errorMessage?: string;
  readonly onSubmit: (
    newText: string,
    trigger: "save" | "blur",
  ) => Promise<boolean>;
  readonly onCancel: () => void;
}) {
  const inline = useContext(InlineResultEditing);
  const composing = useRef(false);
  const saving = useRef(false);
  const cancelled = useRef(false);
  const [draft, setDraft] = useState(initialDraft);
  const [pending, setPending] = useState(false);
  const [failed, setFailed] = useState(false);
  const tooLong = lengthLimit !== undefined && draft.length > lengthLimit;
  const textareaRef = useRef<HTMLTextAreaElement>(null);
  useEffect(() => {
    textareaRef.current?.focus();
    if (caret !== undefined)
      textareaRef.current?.setSelectionRange(caret, caret);
    else textareaRef.current?.select();
  }, [caret]);
  useEffect(() => {
    if (failed && !pending && (!shouldRefocusOnError || shouldRefocusOnError()))
      textareaRef.current?.focus();
  }, [failed, pending, shouldRefocusOnError]);
  const save = async (trigger: "save" | "blur") => {
    if (
      cancelled.current ||
      saving.current ||
      pending ||
      tooLong ||
      composing.current
    )
      return;
    if (draft === initialText) {
      onCancel();
      return;
    }
    saving.current = true;
    setPending(true);
    setFailed(false);
    try {
      // 提交期间不可取消/重复提交；拒绝或 false 都保留草稿可重试。
      const applied = await onSubmit(draft, trigger);
      if (!applied) setFailed(true);
    } catch {
      setFailed(true);
    } finally {
      saving.current = false;
      setPending(false);
    }
  };
  return (
    <span
      className="line-editor"
      onKeyDown={(event) => {
        if (isImeCompositionEvent(event.nativeEvent)) return;
        if (event.key === "Escape" && !pending) {
          event.stopPropagation();
          // 关闭单元格会将焦点还给表格，随之触发的失焦不能提交已取消的草稿。
          cancelled.current = true;
          onCancel();
        } else if (event.key === "Enter" && (event.ctrlKey || event.metaKey)) {
          event.preventDefault();
          void save("save");
        }
      }}
    >
      <textarea
        ref={textareaRef}
        aria-label={label}
        aria-invalid={tooLong || undefined}
        value={draft}
        disabled={pending}
        onCompositionStart={() => {
          composing.current = true;
        }}
        onCompositionEnd={() => {
          composing.current = false;
        }}
        onBlur={inline ? () => void save("blur") : undefined}
        onChange={(event) => setDraft(event.target.value)}
        rows={1}
      />
      {!inline && (
        <span className="result-line-actions">
          <Button
            size="small"
            disabled={pending || tooLong}
            onClick={() => void save("save")}
          >
            {submitButtonText}
          </Button>
          <Button
            size="small"
            appearance="secondary"
            disabled={pending}
            onClick={onCancel}
          >
            取消
          </Button>
        </span>
      )}
      {(tooLong || failed) && (
        <span role="alert" className="form-note">
          {tooLong
            ? `草稿长 ${draft.length} 个 UTF-16 代码单元，最多可保存 ${lengthLimit} 个。请缩短后保存。`
            : errorMessage}
        </span>
      )}
    </span>
  );
}
