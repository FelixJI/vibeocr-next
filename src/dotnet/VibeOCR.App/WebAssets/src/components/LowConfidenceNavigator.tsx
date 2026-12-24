import { Button, Tooltip } from "@fluentui/react-components";
import { ChevronDown, ChevronUp } from "lucide-react";
import "./LowConfidenceNavigator.css";

/**
 * 低置信行连续核对入口：常驻结果面板标题（不随长列表滚走），显示低置信
 * 数量与当前定位位置。无低置信行时由调用方不渲染，避免可误用的跳转。
 * 导航本身只定位（滚入视野、焦点交给目标行），不提交修改。
 */
export function LowConfidenceNavigator({
  total,
  position,
  line,
  switchedToLines,
  disabled,
  onPrevious,
  onNext,
}: {
  readonly total: number;
  /** 当前定位目标在低置信行中的序号（1 起）；尚未定位时为 undefined。 */
  readonly position?: number;
  /** 当前定位目标的行号（1 起，宿主顺序）。 */
  readonly line?: number;
  /** 本次定位因当前排版无法精确对应而切换到了每行模式。 */
  readonly switchedToLines?: boolean;
  readonly disabled?: boolean;
  readonly onPrevious: () => void;
  readonly onNext: () => void;
}) {
  const summary =
    line === undefined
      ? `低置信 ${total}`
      : position === undefined
        ? `低置信 ${total} · 第 ${line} 行`
        : `低置信 ${position}/${total} · 第 ${line} 行`;
  return (
    <div
      className="low-confidence-nav"
      role="group"
      aria-label="低置信行核对"
      onPointerDownCapture={(event) => {
        // 禁用按钮只挡 click，按下时仍可能让草稿失焦并自动提交。
        if (disabled) event.preventDefault();
      }}
    >
      <span className="low-confidence-nav-status" role="status">
        {summary}
        {switchedToLines && (
          <span className="low-confidence-nav-notice">已切换到每行模式</span>
        )}
      </span>
      <Tooltip content="上一个低置信行" relationship="label">
        <Button
          appearance="subtle"
          size="small"
          aria-label="上一个低置信行"
          disabled={disabled}
          icon={<ChevronUp aria-hidden="true" size={16} />}
          onClick={onPrevious}
        />
      </Tooltip>
      <Tooltip content="下一个低置信行" relationship="label">
        <Button
          appearance="subtle"
          size="small"
          aria-label="下一个低置信行"
          disabled={disabled}
          icon={<ChevronDown aria-hidden="true" size={16} />}
          onClick={onNext}
        />
      </Tooltip>
    </div>
  );
}
