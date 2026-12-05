import { Button } from "@fluentui/react-components";
import { useEffect, useRef, useState } from "react";
import { isImeCompositionEvent } from "../app/keyboard";
export function LineEditor({
  label,
  initialText,
  initialDraft = initialText,
  submitButtonText = "保存",
  lengthLimit,
  errorMessage = "保存失败：结果已更新或该行内容已变化，请重试。",
  onSubmit,
  onCancel,
}: {
  readonly label: string;
  readonly initialText: string;
  readonly initialDraft?: string;
  readonly submitButtonText?: string;
  readonly lengthLimit?: number;
  readonly errorMessage?: string;
  readonly onSubmit: (newText: string) => Promise<boolean>;
  readonly onCancel: () => void;
}) {
  const [draft, setDraft] = useState(initialDraft);
  const [pending, setPending] = useState(false);
  const [failed, setFailed] = useState(false);
  const tooLong = lengthLimit !== undefined && draft.length > lengthLimit;
  const textareaRef = useRef<HTMLTextAreaElement>(null);
  useEffect(() => {
    textareaRef.current?.focus();
    textareaRef.current?.select();
  }, []);
  useEffect(() => {
    if (failed && !pending) textareaRef.current?.focus();
  }, [failed, pending]);
  const save = async () => {
    if (pending || tooLong) return;
    if (draft === initialText) {
      onCancel();
      return;
    }
    setPending(true);
    setFailed(false);
    try {
      // 提交期间不可取消/重复提交；拒绝或 false 都保留草稿可重试。
      const applied = await onSubmit(draft);
      if (!applied) setFailed(true);
    } catch {
      setFailed(true);
    } finally {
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
          onCancel();
        } else if (event.key === "Enter" && (event.ctrlKey || event.metaKey)) {
          event.preventDefault();
          void save();
        }
      }}
    >
      <textarea
        ref={textareaRef}
        aria-label={label}
        aria-invalid={tooLong || undefined}
        value={draft}
        disabled={pending}
        onChange={(event) => setDraft(event.target.value)}
        rows={1}
      />
      <span className="result-line-actions">
        <Button
          size="small"
          disabled={pending || tooLong}
          onClick={() => void save()}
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
