import {
  Badge,
  Button,
  Menu,
  MenuItem,
  MenuList,
  MenuPopover,
  MenuTrigger,
  ProgressBar,
} from "@fluentui/react-components";
import {
  CheckCircle2,
  CircleAlert,
  CircleDashed,
  CircleHelp,
  CircleStop,
  Clock,
  Download,
  FilePlus2,
  Play,
  Square,
  Trash2,
} from "lucide-react";
import { useEffect, useMemo, useRef, useState } from "react";
import { isCount } from "../app/valueGuards";
import { CapabilityGate } from "../components/CapabilityGate";
import { EmptyStage, Workspace } from "../components/Workspace";
import { BatchPageRange, PAGE_RANGE_HINT } from "./BatchPageRange";
import { DocumentResult, TextResult } from "./DocumentResult";
import { Panel, PreviewError } from "./FeaturePanels";
import {
  booleanValue,
  feature,
  type FeatureProps,
  stringValue,
} from "./FeatureValues";
import {
  batchItems,
  type BatchItem,
  countValue,
  hasPreview,
} from "./fileQueues";
import { FileActions, QueuePagination } from "./QueueControls";
import { TaskEngineSelector } from "./TaskEngineSelection";
import { recognitionEngines } from "./TaskEngineValues";
import { useBatchPageRanges } from "./useBatchPageRanges";
import type { LocateStatus } from "./batchSelection";
import { queueTarget, useBatchLocate } from "./useBatchLocate";

const statusIcon = {
  "batch.item.pending": Clock,
  "batch.item.running": CircleDashed,
  "batch.item.completed": CheckCircle2,
  "batch.item.failed": CircleAlert,
  "batch.item.ownershipunknown": CircleHelp,
  "batch.item.cancelled": CircleStop,
};

function noResultText(status: BatchItem["statusCode"]) {
  switch (status) {
    case "batch.item.failed":
      return "识别失败，没有可预览的结果。";
    case "batch.item.cancelled":
      return "任务已取消，没有可预览的结果。";
    case "batch.item.ownershipunknown":
      return "状态未确认，没有可预览的结果。";
    default:
      return "该文件尚无可预览的结果。";
  }
}

const locateLabels = {
  "batch.item.failed": "失败",
  "batch.item.cancelled": "已取消",
  "batch.item.ownershipunknown": "未确认",
} as const satisfies Record<LocateStatus, string>;

function LocateCount({
  status,
  count,
  disabled,
  onLocate,
}: {
  status: LocateStatus;
  count: number;
  disabled: boolean;
  onLocate: (status: LocateStatus) => void;
}) {
  const label = locateLabels[status];
  return (
    <>
      {" · "}
      <button
        type="button"
        className="batch-count-link"
        aria-label={`${label} ${count}，定位下一个${label}项`}
        title={`定位下一个${label}项`}
        disabled={disabled}
        onClick={() => onLocate(status)}
      >
        {label} {count}
      </button>
    </>
  );
}

function BatchProgress({
  state,
  total,
  running,
  cancelling,
  locateDisabled,
  onLocate,
}: {
  state: Readonly<Record<string, unknown>>;
  total: number;
  running: boolean;
  cancelling: boolean;
  locateDisabled: boolean;
  onLocate: (status: LocateStatus) => void;
}) {
  const completed = countValue(state.completedCount);
  const failed = countValue(state.failedCount);
  const cancelled = countValue(state.cancelledCount);
  const unconfirmed = countValue(state.unconfirmedCount);
  const processed = Math.min(total, completed + failed);
  const done = total > 0 && completed === total;
  function statusLabel() {
    if (cancelling) return "取消中";
    if (running) return "正在识别";
    if (done) return "全部完成";
    if (unconfirmed) return `${unconfirmed} 项未确认`;
    if (failed) return failed === total ? "识别失败" : "部分失败";
    if (cancelled) return "已取消";
    return "等待开始";
  }
  return (
    <div className="batch-progress">
      <div className="queue-summary">
        <span>
          {processed || running || cancelled || unconfirmed ? (
            <>
              已处理{" "}
              <b>
                {processed}/{total}
              </b>
            </>
          ) : (
            <>{total} 个文件</>
          )}
        </span>
        <Badge
          color={
            done
              ? "success"
              : !running && (unconfirmed || failed)
                ? "warning"
                : "informative"
          }
          appearance="tint"
        >
          {statusLabel()}
        </Badge>
      </div>
      <ProgressBar
        aria-label="批量识别进度"
        value={processed / total}
        aria-valuetext={`已处理 ${processed}/${total}，成功 ${completed}，失败 ${failed}`}
        color={done ? "success" : failed && !running ? "warning" : "brand"}
      />
      {(failed > 0 || cancelled > 0 || unconfirmed > 0) && (
        // 统计不接受鼠标焦点：有页码草稿或正在编辑表格时点击不会触发失焦保存。
        <p
          className="batch-counts"
          onPointerDownCapture={(event) => event.preventDefault()}
        >
          成功 {completed}
          {failed > 0 && (
            <LocateCount
              status="batch.item.failed"
              count={failed}
              disabled={locateDisabled}
              onLocate={onLocate}
            />
          )}
          {cancelled > 0 && (
            <LocateCount
              status="batch.item.cancelled"
              count={cancelled}
              disabled={locateDisabled}
              onLocate={onLocate}
            />
          )}
          {unconfirmed > 0 && (
            <>
              <LocateCount
                status="batch.item.ownershipunknown"
                count={unconfirmed}
                disabled={locateDisabled}
                onLocate={onLocate}
              />
              。部分任务状态未确认，请先检查后台任务。
            </>
          )}
        </p>
      )}
    </div>
  );
}

export function BatchPage({ viewState, actions }: FeatureProps) {
  const state = feature(viewState, "batch");
  const count = countValue(state.itemCount);
  const completed = countValue(state.completedCount);
  const running = booleanValue(state.isRunning);
  const cancelling = booleanValue(state.isCancelling);
  const ranges = useBatchPageRanges(actions);
  const sync = viewState.batchQueueSync;
  const waitingForQueue = !!sync && sync.revision > sync.observed;
  const updatingQueue = !!sync?.pending || waitingForQueue;
  const canRun = viewState.capabilities.includes("batch.run");
  const targets = canRun
    ? {
        "batch.item.failed": queueTarget(state.nextFailed, count),
        "batch.item.cancelled": queueTarget(state.nextCancelled, count),
        "batch.item.ownershipunknown": queueTarget(
          state.nextUnconfirmed,
          count,
        ),
      }
    : {};
  const items = useMemo(() => batchItems(state.items), [state.items]);
  const start = countValue(state.windowStart);
  const queue = useRef<HTMLOListElement>(null);
  const {
    current,
    pending,
    note,
    failed,
    locate,
    inspect,
    confirming,
    inspected,
  } = useBatchLocate({
    items,
    start,
    count,
    active: count > 0 && !running && !cancelling && viewState.connected,
    connection: viewState.recoveryGeneration ?? 0,
    updatingQueue,
    hasChanges: ranges.hasChanges,
    targets,
    run: ranges.run,
  });
  const [editingUrl, setEditingUrl] = useState<string>();
  const editing =
    !!editingUrl && editingUrl === inspected?.structuredResult?.url;
  const queueLocked = ranges.submitting || updatingQueue || !!pending;
  const busy = running || cancelling || queueLocked || editing;
  const canExport =
    viewState.capabilities.includes("batch.export") &&
    (state.hasExportableResults === undefined
      ? completed > 0
      : booleanValue(state.hasExportableResults));
  const hasWork = count > completed + countValue(state.unconfirmedCount);
  const canEdit = canRun && !running && !ranges.hasChanges && !queueLocked;
  const refresh =
    canRun && !queueLocked
      ? () => ranges.run({ type: "batch.setWindow", start })
      : undefined;

  useEffect(() => {
    if (!current?.reveal || current.id !== inspected?.id) return;
    const row = queue.current?.querySelector<HTMLLIElement>(
      'li[aria-current="true"]',
    );
    if (!row) return;
    row.scrollIntoView?.({ block: "nearest" });
    // 不抢走输入焦点，防止失焦提交半截页码。
    if (
      !document.activeElement?.closest(
        "input, textarea, select, [contenteditable='true']",
      )
    ) {
      (row.querySelector<HTMLButtonElement>("[data-batch-name]") ?? row).focus({
        preventScroll: true,
      });
    }
  }, [current, inspected?.id]);
  const exported = countValue(state.exportedCount);
  const hasPdf = items.some((item) => item.kind === "pdf");
  const problem = stringValue(state.problem);
  const notice = stringValue(state.inputKindNotice);
  const modelProgress = running ? stringValue(state.modelProgress) : undefined;
  return (
    <Workspace
      className="batch-workspace"
      title="批量识别"
      actions={
        <>
          <CapabilityGate
            appearance="secondary"
            capability="batch.add"
            capabilities={viewState.capabilities}
            action={{ type: "batch.addFiles" }}
            actions={ranges}
            disabled={busy}
            icon={<FilePlus2 aria-hidden="true" size={16} />}
          >
            添加文件
          </CapabilityGate>
          <CapabilityGate
            appearance="primary"
            capability="batch.run"
            capabilities={viewState.capabilities}
            action={{ type: "batch.start" }}
            actions={ranges}
            disabled={busy || (!hasWork && !ranges.hasChanges)}
            icon={<Play aria-hidden="true" size={16} />}
          >
            开始识别
          </CapabilityGate>
          <CapabilityGate
            capability="batch.run"
            capabilities={viewState.capabilities}
            action={{ type: running ? "batch.cancel" : "batch.clear" }}
            actions={actions}
            disabled={
              !count || cancelling || editing || (!running && queueLocked)
            }
            icon={
              running ? (
                <Square aria-hidden="true" size={16} />
              ) : (
                <Trash2 aria-hidden="true" size={16} />
              )
            }
          >
            {cancelling ? "正在取消" : running ? "取消全部" : "清空队列"}
          </CapabilityGate>
        </>
      }
    >
      <TaskEngineSelector
        engines={recognitionEngines(state.engines)}
        taskEngine={stringValue(state.taskEngine)}
        enabled={viewState.capabilities.includes("recognition.engine") && !busy}
        actions={actions}
        scope="batch"
      />
      <div className="collection-workspace">
        <Panel title="文件队列">
          {count > 0 && (
            <BatchProgress
              state={state}
              total={count}
              running={running}
              cancelling={cancelling}
              locateDisabled={busy || !viewState.connected}
              onLocate={(status) => void locate(status)}
            />
          )}
          {pending || waitingForQueue ? (
            <p role="status" className="batch-scheduling-note">
              {pending
                ? `正在定位第 ${pending.index + 1} 项…`
                : "正在同步文件队列…"}
              {/* 回执成功后旧组不可再编辑。沿用宿主重新同步，不重复请求切组。 */}
              {(pending?.accepted || waitingForQueue) && actions.recover && (
                <button
                  type="button"
                  className="batch-count-link"
                  onClick={actions.recover}
                >
                  重新同步队列
                </button>
              )}
            </p>
          ) : (
            note && (
              <p role="status" className="batch-scheduling-note">
                {note}
              </p>
            )
          )}
          {problem && (
            <p role="alert" className="batch-problem">
              {problem}
            </p>
          )}
          {modelProgress && (
            <p role="status" className="batch-scheduling-note">
              {modelProgress}
            </p>
          )}
          {notice && (
            <p role="status" className="batch-scheduling-note">
              {notice}
            </p>
          )}
          {hasPdf && !running && (
            <p className="batch-range-hint" id="batch-page-range-hint">
              {PAGE_RANGE_HINT}
            </p>
          )}
          {!count ? (
            <EmptyStage
              title="队列为空"
              detail="添加或拖入图片和文档，确认顺序与页码后开始识别。"
            />
          ) : (
            <>
              <ol
                ref={queue}
                className="batch-queue"
                aria-label="批量文件队列"
                start={start + 1}
              >
                {items.map((item, index) => {
                  const Icon = statusIcon[item.statusCode];
                  const selected = inspected?.id === item.id;
                  const position = start + index;
                  const unknown =
                    item.statusCode === "batch.item.ownershipunknown";
                  return (
                    <li
                      className="batch-item"
                      key={item.id}
                      tabIndex={-1}
                      aria-current={selected ? "true" : undefined}
                      data-selected={selected}
                      data-status={item.statusCode}
                    >
                      <span className="batch-position" aria-hidden="true">
                        {String(position + 1).padStart(2, "0")}
                      </span>
                      <div className="batch-item-copy">
                        {hasPreview(item) ? (
                          <button
                            type="button"
                            data-batch-name="true"
                            aria-pressed={selected}
                            aria-label={`查看 ${item.name} 的${item.structuredResult ? "结构化" : "文本"}结果`}
                            title={`查看结果 · ${item.name}`}
                            disabled={editing || queueLocked}
                            onClick={() => inspect(item.id)}
                          >
                            {item.name}
                          </button>
                        ) : (
                          <strong title={item.name}>{item.name}</strong>
                        )}
                        <div className="batch-item-meta">
                          <small className="batch-status">
                            <Icon size={14} aria-hidden="true" />
                            {item.status}
                          </small>
                          {item.selectedPageCount > 0 && (
                            <small>
                              已识别 {item.completedPageCount}/
                              {item.selectedPageCount} 页
                            </small>
                          )}
                        </div>
                      </div>
                      {!running && (
                        <FileActions
                          scope="batch"
                          item={item}
                          position={position}
                          count={count}
                          run={ranges.run}
                          disabled={busy || !canRun}
                        />
                      )}
                      {item.kind === "pdf" && running && item.pageRange && (
                        <small className="batch-file-note">
                          页码 {item.pageRange}
                        </small>
                      )}
                      {item.kind === "pdf" && !running && (
                        <div className="batch-range">
                          <BatchPageRange
                            item={item}
                            ranges={ranges}
                            disabled={busy || !canRun || unknown}
                          />
                        </div>
                      )}
                      {item.kind === "office" && !running && (
                        <small className="batch-file-note">
                          整篇解析；按页识别请先转换为 PDF
                        </small>
                      )}
                      {item.problem && (
                        <small className="batch-problem">{item.problem}</small>
                      )}
                      {!running &&
                        item.completedPageCount > 0 &&
                        item.completedPageCount < item.selectedPageCount &&
                        !unknown && (
                          <small className="batch-file-note">
                            使用相同设置再次开始识别，仅处理剩余页。
                          </small>
                        )}
                    </li>
                  );
                })}
              </ol>
              <QueuePagination
                scope="batch"
                disabled={editing || queueLocked || !canRun}
                run={ranges.run}
                start={start}
                count={count}
                visible={items.length}
                windowSize={countValue(state.windowSize)}
                previousStart={
                  isCount(state.previousWindowStart)
                    ? state.previousWindowStart
                    : undefined
                }
              />
            </>
          )}
        </Panel>
        <Panel
          title="结果预览"
          className="batch-preview"
          actions={
            <Menu>
              <MenuTrigger disableButtonEnhancement>
                <Button
                  appearance="subtle"
                  size="small"
                  disabled={busy || !canExport || ranges.hasChanges}
                  icon={<Download aria-hidden="true" size={15} />}
                >
                  导出全部
                </Button>
              </MenuTrigger>
              <MenuPopover>
                <MenuList>
                  {(
                    [
                      ["markdown", "Markdown"],
                      ["docx", "Word"],
                      ["xlsx", "Excel"],
                      ["text", "纯文本"],
                      ["html", "HTML"],
                    ] as const
                  ).map(([format, label]) => (
                    <MenuItem
                      key={format}
                      onClick={() =>
                        void ranges.run({ type: "batch.exportAll", format })
                      }
                    >
                      {label}
                    </MenuItem>
                  ))}
                </MenuList>
              </MenuPopover>
            </Menu>
          }
        >
          {ranges.exporting ? (
            <p role="status" className="batch-scheduling-note">
              正在选择目录或导出文件…
            </p>
          ) : exported > 0 ? (
            <p role="status" className="batch-scheduling-note">
              已确认导出 {exported} 个文件。
            </p>
          ) : (
            !running &&
            canExport &&
            completed < count && (
              <p className="batch-scheduling-note">
                仅导出有结果的文件。未完成的 PDF 只导出已识别的页面。
              </p>
            )
          )}
          {!ranges.exporting && booleanValue(state.exportIncomplete) && (
            <p role="alert" className="form-note">
              文件已保存，部分图片缺失或目标格式无法保存图片。请检查导出文件。
            </p>
          )}
          {pending && confirming ? (
            <p className="form-note">等待确认第 {pending.index + 1} 项…</p>
          ) : inspected ? (
            <>
              <div className="batch-preview-title" title={inspected.name}>
                当前文件 · {inspected.name}
              </div>
              {current?.reveal &&
                current.id === inspected.id &&
                Object.hasOwn(locateLabels, inspected.statusCode) && (
                  <p className="batch-preview-status">
                    {inspected.status}
                    {inspected.selectedPageCount > 0 &&
                      ` · 已完成 ${inspected.completedPageCount} 页，共选 ${inspected.selectedPageCount} 页`}
                    {inspected.problem && ` · ${inspected.problem}`}
                  </p>
                )}
              {editing && (
                <p className="batch-scheduling-note" role="status">
                  请先保存或取消表格编辑，再切换文件或导出。
                </p>
              )}
              {inspected.previewUnavailable && (
                <PreviewError retry={refresh}>
                  完整预览暂不可用。
                  {inspected.resultSummary && "当前仅显示摘要。"}
                  {canExport && "仍可导出已有结果。"}
                </PreviewError>
              )}
              {!hasPreview(inspected) ? (
                <p role="status" className="form-note">
                  {noResultText(inspected.statusCode)}
                </p>
              ) : inspected.structuredResult ? (
                <DocumentResult
                  scope="batch"
                  resource={inspected.structuredResult}
                  refresh={refresh}
                  run={actions.run}
                  canEditCells={canEdit && inspected.canEditTableCells}
                  canEditRanges={canEdit && inspected.canEditTableRanges}
                  onEditingChange={(value) => {
                    const url = inspected.structuredResult?.url;
                    if (value) {
                      // 固定自动选中的文件，避免先前文件的预览晚到时切走草稿。
                      inspect(inspected.id);
                      setEditingUrl(url);
                    } else {
                      // 新结果可能先于旧保存回执到达，只有原编辑可以解除锁定。
                      setEditingUrl((current) =>
                        current === url ? undefined : current,
                      );
                    }
                  }}
                />
              ) : inspected.textResult ? (
                <TextResult resource={inspected.textResult} refresh={refresh} />
              ) : inspected.resultSummary ? (
                <pre className="result-document">{inspected.resultSummary}</pre>
              ) : inspected.previewUnavailable ? null : (
                <p role="status" className="form-note">
                  该文件未识别出文字。
                </p>
              )}
            </>
          ) : failed ? (
            <p className="form-note">
              未定位到目标，请在队列中选择要查看的文件。
            </p>
          ) : (
            <EmptyStage
              title={
                countValue(state.failedCount) > 0 && !running
                  ? "暂无可预览的结果"
                  : "等待识别结果"
              }
              detail={
                running
                  ? "文件识别完成后，结果会自动显示在这里。"
                  : countValue(state.failedCount) > 0
                    ? "请查看队列中的失败原因，检查文件或调整设置后重试。"
                    : "完成识别后，点击队列中的文件名查看文字、表格或公式。"
              }
            />
          )}
        </Panel>
      </div>
    </Workspace>
  );
}
