import { Button } from "@fluentui/react-components";
import { ArrowDown, ArrowUp, Trash2 } from "lucide-react";
import type { AppActions } from "../app/types";
import type { QueueFile } from "./fileQueues";

type QueueControls = {
  scope: "batch" | "imageConversion";
  disabled: boolean;
  count: number;
  run: AppActions["run"];
};

export function FileActions({
  scope,
  item,
  position,
  disabled,
  count,
  run,
}: QueueControls & { item: QueueFile; position: number }) {
  const move = (delta: -1 | 1) =>
    run({ type: `${scope}.moveItem`, itemId: item.id, delta });
  return (
    <span className="batch-item-actions">
      <Button
        size="small"
        appearance="subtle"
        aria-label={`上移 ${item.name}`}
        title="上移"
        disabled={disabled || position === 0}
        icon={<ArrowUp aria-hidden="true" size={15} />}
        onClick={() => move(-1)}
      />
      <Button
        size="small"
        appearance="subtle"
        aria-label={`下移 ${item.name}`}
        title="下移"
        disabled={disabled || position + 1 >= count}
        icon={<ArrowDown aria-hidden="true" size={15} />}
        onClick={() => move(1)}
      />
      <Button
        size="small"
        appearance="subtle"
        aria-label={`移除 ${item.name}`}
        title="从队列移除"
        disabled={disabled}
        icon={<Trash2 aria-hidden="true" size={15} />}
        onClick={() => run({ type: `${scope}.removeItem`, itemId: item.id })}
      />
    </span>
  );
}

export function QueuePagination({
  scope,
  disabled,
  count,
  run,
  start,
  visible,
  windowSize,
  previousStart,
}: QueueControls & {
  start: number;
  visible: number;
  windowSize: number;
  previousStart?: number;
}) {
  if (count <= visible) return null;
  // 早期 v2 快照没有 windowSize，沿用原分组以兼容旧宿主。
  const size = windowSize || (scope === "batch" ? 40 : 50);
  const show = (start: number) => run({ type: `${scope}.setWindow`, start });
  return (
    <nav
      className="collection-pagination"
      aria-label={scope === "batch" ? "批量队列分页" : "转换队列分页"}
    >
      <Button
        size="small"
        disabled={disabled || start === 0}
        onClick={() => show(previousStart ?? Math.max(0, start - size))}
      >
        上一组
      </Button>
      <span>
        {start + 1}–{Math.min(count, start + visible)} / {count}
      </span>
      <Button
        size="small"
        disabled={disabled || start + visible >= count}
        onClick={() => show(start + size)}
      >
        下一组
      </Button>
    </nav>
  );
}
