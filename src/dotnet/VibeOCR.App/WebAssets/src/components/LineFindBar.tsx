import { Button, Checkbox, Input, Tooltip } from "@fluentui/react-components";
import { ChevronDown, ChevronUp, X } from "lucide-react";
import { type RefObject, useEffect, useRef, useState } from "react";
import { isImeCompositionEvent } from "../app/keyboard";
import { hasLineFindCondition, type LineFindValue } from "./lineFind";
import "./LineFindBar.css";

function describeMatch(
  total: number | undefined,
  position: number | undefined,
  line: number | undefined,
): string {
  if (total === undefined) return "正在更新";
  if (total === 0) return "无匹配";
  const place = position === undefined ? `${total} 行` : `${position}/${total}`;
  return line === undefined ? `匹配 ${place}` : `匹配 ${place} · 第 ${line} 行`;
}

/**
 * 结果行查找栏：仅展开时由宿主挂载，本身不含打开按钮。按文字或含数字行
 * 连续核对命中行，复制匹配行只取原行，不改变全文排版、复制与导出。
 * Enter/Shift+Enter 定位并保持输入焦点，IME 合成中的按键不触发，Esc 关闭
 * 且不再交给外层；按钮触发则由宿主决定焦点。禁用（宿主编辑中或提交中）
 * 时按下不夺焦点，避免触发行内编辑的失焦提交。
 */
export function LineFindBar({
  inputRef: suppliedInputRef,
  value,
  total,
  position,
  line,
  switchedToLines,
  disabled,
  copy,
  onChange,
  onLocate,
  onClose,
}: {
  readonly inputRef?: RefObject<HTMLInputElement | null>;
  readonly value: LineFindValue;
  /** 同源更新尚未读取完成时，行数未知。 */
  readonly total: number | undefined;
  /** 当前定位目标在命中行中的序号（1 起）；尚未定位或已不在命中中为 undefined。 */
  readonly position?: number;
  /** 当前定位目标的行号（1 起，宿主顺序）。 */
  readonly line?: number;
  /** 本次定位因当前排版无法精确对应而切换到了每行模式。 */
  readonly switchedToLines?: boolean;
  readonly disabled: boolean;
  readonly copy?: {
    readonly resourceUri: string;
    readonly run: () => Promise<boolean>;
  };
  readonly onChange: (value: LineFindValue) => void;
  /** 定位上一个/下一个命中；keepInputFocus 为真时宿主只滚入视野、保持输入框焦点。 */
  readonly onLocate: (direction: 1 | -1, keepInputFocus: boolean) => void;
  readonly onClose: () => void;
}) {
  const localInput = useRef<HTMLInputElement>(null);
  const inputRef = suppliedInputRef ?? localInput;
  const [composing, setComposing] = useState(false);
  const [receipt, setReceipt] = useState<{
    resourceUri: string;
    condition: LineFindValue;
    status: "pending" | "copied" | "unconfirmed";
  }>();
  const pending = receipt?.status === "pending";
  const canCopy = copy && total && !disabled && !composing && !pending;
  // 回执只说明提交时的条件和原文。输入或结果已变时，不在新命中数旁宣称已复制。
  const status =
    receipt &&
    receipt.condition === value &&
    receipt.resourceUri === copy?.resourceUri
      ? receipt.status
      : undefined;
  async function copyMatches() {
    if (!canCopy) return;
    const request = { resourceUri: copy.resourceUri, condition: value };
    setReceipt({ ...request, status: "pending" });
    const copied = await copy.run();
    setReceipt({ ...request, status: copied ? "copied" : "unconfirmed" });
  }
  useEffect(() => {
    // 挂载即聚焦并全选已有条件，可直接替换输入或连续 Enter。
    inputRef.current?.focus();
    inputRef.current?.select();
  }, [inputRef]);
  const locate = (direction: 1 | -1, keepInputFocus: boolean) => {
    if (disabled || !total) return;
    onLocate(direction, keepInputFocus);
  };
  const summary = hasLineFindCondition(value)
    ? describeMatch(total, position, line)
    : "";
  return (
    <div
      className="line-find-bar"
      role="search"
      aria-label="查找行"
      onKeyDown={(event) => {
        if (
          event.key !== "Escape" ||
          event.defaultPrevented ||
          disabled ||
          isImeCompositionEvent(event.nativeEvent)
        )
          return;
        event.preventDefault();
        event.stopPropagation();
        onClose();
      }}
      onPointerDownCapture={(event) => {
        // 禁用控件只挡 click，按下仍可能让行内草稿失焦并自动提交。
        if (disabled) event.preventDefault();
      }}
    >
      <div className="line-find-conditions">
        <Input
          ref={inputRef}
          className="line-find-input"
          size="small"
          role="searchbox"
          aria-label="查找文字"
          placeholder="查找文字"
          onCompositionStart={() => setComposing(true)}
          onCompositionEnd={() => setComposing(false)}
          disabled={disabled}
          value={value.query}
          onChange={(_, data) => onChange({ ...value, query: data.value })}
          onKeyDown={(event) => {
            if (isImeCompositionEvent(event.nativeEvent)) return;
            if (event.key !== "Enter") return;
            event.preventDefault();
            event.stopPropagation();
            locate(event.shiftKey ? -1 : 1, true);
          }}
        />
        <Checkbox
          label="含数字行"
          checked={value.digitsOnly}
          disabled={disabled}
          onChange={(_, data) =>
            onChange({ ...value, digitsOnly: data.checked === true })
          }
        />
      </div>
      <div className="line-find-nav">
        <span className="line-find-bar-status" role="status">
          {summary}
          {switchedToLines && (
            <span className="line-find-bar-notice">已切换到每行模式</span>
          )}
          {status && (
            <span className="line-find-bar-notice">
              {status === "pending"
                ? "正在复制…"
                : status === "copied"
                  ? `已复制 ${total} 行`
                  : "未确认复制"}
            </span>
          )}
        </span>
        <Button
          size="small"
          title="按原顺序复制所有匹配行，每行一条"
          disabled={!canCopy}
          onClick={() => void copyMatches()}
        >
          复制匹配行
        </Button>
        <Tooltip content="上一个匹配（Shift+Enter）" relationship="label">
          <Button
            appearance="subtle"
            size="small"
            aria-label="上一个匹配"
            disabled={disabled || !total}
            icon={<ChevronUp aria-hidden="true" size={16} />}
            onClick={() => locate(-1, false)}
          />
        </Tooltip>
        <Tooltip content="下一个匹配（Enter）" relationship="label">
          <Button
            appearance="subtle"
            size="small"
            aria-label="下一个匹配"
            disabled={disabled || !total}
            icon={<ChevronDown aria-hidden="true" size={16} />}
            onClick={() => locate(1, false)}
          />
        </Tooltip>
        <Tooltip content="关闭查找（Esc）" relationship="label">
          <Button
            appearance="subtle"
            size="small"
            aria-label="关闭查找"
            disabled={disabled}
            icon={<X aria-hidden="true" size={16} />}
            onClick={onClose}
          />
        </Tooltip>
      </div>
    </div>
  );
}
