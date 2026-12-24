import {
  Button,
  Dialog,
  DialogActions,
  DialogBody,
  DialogContent,
  DialogSurface,
  DialogTitle,
  Switch,
  useRestoreFocusTarget,
} from "@fluentui/react-components";
import { useEffect, useEffectEvent, useRef, useState } from "react";

import type { AppActions } from "../app/types";

import {
  useResourceText,
  type ResourceReference,
} from "../features/FeatureValues";
import type { PinHistory, PinHistoryEntry } from "./pinHistoryState";

function formatBytes(bytes: number): string {
  if (bytes < 1024) return `${bytes} B`;
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KiB`;
  return `${(bytes / 1024 / 1024).toFixed(1)} MiB`;
}

/** 宿主 WorkbenchBridgeCodec.MaxHistoryQueryLength 同源预算：超长查询会被
 * 协议拒收且无回执，输入与提交两路统一限制。 */
const maximumHistoryQueryLength = 128;

/** 与宿主 EntryName/检索同一固定本地格式（yyyy-MM-dd HH:mm:ss），
 * 用户按界面看到的日期输入检索才能命中。 */
function formatHistoryTimestamp(createdAt: string): string {
  const date = new Date(createdAt);
  if (Number.isNaN(date.getTime())) return createdAt;
  const pad = (value: number) => String(value).padStart(2, "0");
  return `${date.getFullYear()}-${pad(date.getMonth() + 1)}-${pad(date.getDate())} ${pad(date.getHours())}:${pad(date.getMinutes())}:${pad(date.getSeconds())}`;
}

function entryName(createdAt: string): string {
  return formatHistoryTimestamp(createdAt);
}

// 打开操作与发起它的列表项一起挂载。删除、换页和断线会卸载旧会话，
// 即使之后又收到其回执或资源，也不会重新打开它。
function HistoryTextButton({
  entry,
  preview,
  actions,
}: {
  readonly entry: PinHistoryEntry;
  readonly preview: PinHistory["textPreview"];
  readonly actions: AppActions;
}) {
  const restoreFocus = useRestoreFocusTarget();
  const [request, setRequest] = useState<{
    previous: string | undefined;
    phase: "pending" | "accepted" | "failed";
  }>();
  function read() {
    const next = { previous: preview?.resource.url, phase: "pending" as const };
    setRequest(next);
    void actions
      .run({ type: "pinEdit.previewHistoryText", entryId: entry.entryId })
      .then((accepted) =>
        setRequest((current) =>
          current === next
            ? { ...next, phase: accepted ? "accepted" : "failed" }
            : current,
        ),
      );
  }
  function close() {
    setRequest(undefined);
    void actions.run({ type: "pinEdit.previewHistoryText", entryId: null });
  }
  const reference =
    request?.phase === "accepted" && request.previous !== preview?.resource.url
      ? preview?.resource
      : undefined;
  return (
    <>
      <Button
        size="small"
        {...restoreFocus}
        onClick={read}
        aria-haspopup="dialog"
      >
        查看文字
      </Button>
      {request && (
        <Dialog
          open
          onOpenChange={(_, data) => {
            if (!data.open) close();
          }}
        >
          <DialogSurface>
            <DialogBody>
              <DialogTitle>截图文字</DialogTitle>
              <HistoryTextContent
                key={reference?.url ?? request.phase}
                timestamp={entryName(entry.createdAt)}
                actions={actions}
                failed={request.phase === "failed"}
                waiting={request.phase === "pending"}
                reference={reference}
                match={preview?.match}
                read={read}
                close={close}
              />
            </DialogBody>
          </DialogSurface>
        </Dialog>
      )}
    </>
  );
}

function HistoryTextContent({
  timestamp,
  actions,
  reference,
  match,
  read,
  close,
  failed,
  waiting,
}: {
  readonly timestamp: string;
  readonly actions: AppActions;
  readonly reference: ResourceReference | undefined;
  readonly match: string | undefined;
  readonly read: () => void;
  readonly close: () => void;
  readonly failed: boolean;
  readonly waiting: boolean;
}) {
  const content = useResourceText(reference);
  const [copy, setCopy] = useState<"copying" | "copied" | "failed">();
  const unavailable =
    failed ||
    content.status === "failed" ||
    (content.status === "ready" && !content.text.trim());
  const ready = reference && !unavailable && content.status === "ready";
  const original = useRef<HTMLTextAreaElement>(null);
  useEffect(() => {
    const field = original.current;
    if (!ready || !field) return;
    // textarea 将 CRLF 规范成 LF，按宿主命中原文在可见内容中定位。
    const needle = match?.replace(/\r\n?/g, "\n");
    const hit = needle ? field.value.indexOf(needle) : -1;
    field.focus();
    if (!needle || hit < 0) return;
    const end = hit + needle.length;
    field.setSelectionRange(hit, end);
    if (field.scrollHeight <= field.clientHeight) return;

    // WebView2 设置选区不会滚动到命中处。用同宽的副本测量换行后
    // 的高度，避免按字符比例估算长行和短行混排的位置。
    const measure = field.cloneNode(false) as HTMLTextAreaElement;
    measure.value = field.value.slice(0, end);
    measure.style.cssText = `position:absolute;visibility:hidden;height:0;width:${field.offsetWidth}px;overflow-y:scroll`;
    field.after(measure);
    field.scrollTop = measure.scrollHeight - field.clientHeight / 2;
    measure.remove();
  }, [ready, match]);

  async function copyAll() {
    if (!reference || !ready || copy === "copying") return;
    setCopy("copying");
    const ok = await actions.run({
      type: "pinEdit.copyHistoryText",
      resourceUri: reference.url,
    });
    setCopy(ok ? "copied" : "failed");
  }
  return (
    <>
      <DialogContent>
        <p className="pin-history-caption">
          {timestamp} · 首次记录的识别文字，可能与后续校对结果不同。
        </p>
        {unavailable ? (
          <p role="alert">
            无法读取这条记录的文字。请重新读取，或关闭后检查记录是否仍在。
          </p>
        ) : ready ? (
          <textarea
            ref={original}
            className="pin-history-original"
            aria-label="已记录的完整文字"
            value={content.text}
            readOnly
            spellCheck={false}
          />
        ) : (
          <p role="status">正在读取文字…</p>
        )}
        {copy === "copied" && <p role="status">已复制全部文字。</p>}
        {copy === "failed" && (
          <p role="alert">复制未完成。请重试，或重新读取文字后再复制。</p>
        )}
      </DialogContent>
      <DialogActions>
        {(unavailable || copy === "failed" || (!waiting && !reference)) && (
          <Button onClick={read}>重新读取</Button>
        )}
        {ready && (
          <Button
            appearance="primary"
            onClick={() => void copyAll()}
            disabled={copy === "copying"}
          >
            {copy === "copying" ? "正在复制…" : "复制全部文字"}
          </Button>
        )}
        <Button onClick={close}>关闭</Button>
      </DialogActions>
    </>
  );
}

/** #238 截图历史管理面板：开关/检索/重开/删除/清空（仅 pinEdit.* 命令；
 * 关闭默认值、容量双上限与最旧淘汰由宿主持有）。 */
export function PinHistoryPanel({
  history,
  actions,
  connected,
}: {
  readonly history: PinHistory | undefined;
  readonly actions: AppActions;
  readonly connected: boolean;
}) {
  const [query, setQuery] = useState("");
  const submittedQuery = useRef<string | null>(null);
  const ready = connected && history !== undefined;
  const refreshHistory = useEffectEvent(() => {
    void actions.run({
      type: "pinEdit.listHistory",
      query: submittedQuery.current,
    });
  });
  useEffect(() => {
    if (ready) refreshHistory();
  }, [ready]);
  const submitSearch = () => {
    submittedQuery.current =
      query.trim().slice(0, maximumHistoryQueryLength) || null;
    void actions.run({
      type: "pinEdit.listHistory",
      query: submittedQuery.current,
    });
  };
  if (history === undefined) return null;
  return (
    <div className="pin-history">
      <Button
        disabled={!connected}
        onClick={() => void actions.run({ type: "pinEdit.showManager" })}
      >
        钉图管理
      </Button>
      <details>
        <summary aria-label="截图历史" title="截图历史">
          截图历史（{history.count}/{history.maximumEntries} 条 ·{" "}
          {formatBytes(history.totalBytes)}/{formatBytes(history.maximumBytes)}
          ）
        </summary>
        <div className="pin-history-panel">
          <div className="pin-history-toolbar">
            <Switch
              aria-label="启用截图历史"
              checked={history.enabled}
              disabled={!connected}
              onChange={(_, data) =>
                void actions.run({
                  type: "pinEdit.setHistoryEnabled",
                  enabled: data.checked,
                })
              }
              label={
                history.enabled
                  ? "已启用：接收的成功截图（含未钉图）将记录，最旧先淘汰"
                  : "已停用：新截图不记录；此前已接收截图按当时开关录入，既有条目保留"
              }
            />
            <input
              className="pin-history-search"
              type="search"
              placeholder="按日期或已识别文本检索"
              aria-label="检索截图历史"
              value={query}
              maxLength={maximumHistoryQueryLength}
              disabled={!connected}
              onChange={(event) => setQuery(event.target.value)}
              onKeyDown={(event) => {
                if (event.key !== "Enter") return;
                event.preventDefault();
                submitSearch();
              }}
            />
            <Button size="small" disabled={!connected} onClick={submitSearch}>
              检索
            </Button>
            <Button
              size="small"
              disabled={!connected || history.count === 0}
              onClick={() => {
                if (
                  window.confirm(
                    `将删除全部 ${history.count} 条截图历史（仅本应用拥有的记录），不可恢复。`,
                  )
                )
                  void actions.run({ type: "pinEdit.clearHistory" });
              }}
            >
              清空
            </Button>
          </div>
          {history.error && <p role="alert">{history.error}</p>}
          {history.entries.length === 0 ? (
            <p className="form-note">
              {history.enabled
                ? "暂无匹配的截图记录。"
                : "截图历史默认关闭；启用后记录成功截图会话（含未钉图）。"}
            </p>
          ) : (
            <ul className="pin-history-list">
              {history.entries.map((entry) => (
                <li key={entry.entryId} className="pin-history-entry">
                  <span className="pin-history-name">
                    {entryName(entry.createdAt)}
                    {entry.width > 0 && entry.height > 0
                      ? ` · ${entry.width}×${entry.height}`
                      : ""}{" "}
                    · {formatBytes(entry.bytes)}
                  </span>
                  {entry.recognizedText ? (
                    <span
                      className="pin-history-text"
                      title={entry.recognizedText}
                    >
                      {entry.recognizedText.slice(0, 80)}
                    </span>
                  ) : null}
                  <span className="pin-history-actions">
                    {connected &&
                      history.canReadText &&
                      entry.recognizedText && (
                        <HistoryTextButton
                          entry={entry}
                          preview={
                            history.textPreview?.entryId === entry.entryId
                              ? history.textPreview
                              : undefined
                          }
                          actions={actions}
                        />
                      )}
                    <Button
                      size="small"
                      disabled={!connected}
                      onClick={() =>
                        void actions.run({
                          type: "pinEdit.reopenHistoryEntry",
                          entryId: entry.entryId,
                        })
                      }
                    >
                      重开
                    </Button>
                    <Button
                      size="small"
                      disabled={!connected}
                      onClick={() =>
                        void actions.run({
                          type: "pinEdit.deleteHistoryEntry",
                          entryId: entry.entryId,
                        })
                      }
                    >
                      删除
                    </Button>
                  </span>
                </li>
              ))}
            </ul>
          )}
        </div>
      </details>
    </div>
  );
}
