import { Button } from "@fluentui/react-components";
import { useState, type ReactNode } from "react";
import type { ResourceText } from "./FeatureValues";

export function Panel({
  title,
  className,
  actions,
  children,
}: {
  readonly title: string;
  readonly className?: string;
  readonly actions?: ReactNode;
  readonly children: ReactNode;
}) {
  return (
    <section
      className={`work-panel${className ? ` ${className}` : ""}`}
      aria-label={title}
    >
      <header className="panel-heading">
        <h2>{title}</h2>
        {actions ? <div className="panel-actions">{actions}</div> : null}
      </header>
      <div className="panel-content">{children}</div>
    </section>
  );
}

export function StatusLine({ children }: { readonly children: ReactNode }) {
  return (
    <output className="status-line" aria-live="polite">
      {children}
    </output>
  );
}

export function PreviewError({
  retry,
  children,
}: {
  readonly retry?: () => Promise<boolean | void>;
  readonly children: ReactNode;
}) {
  const [pending, setPending] = useState(false);
  const [failed, setFailed] = useState(false);
  async function reload() {
    if (!retry || pending) return;
    setPending(true);
    try {
      setFailed((await retry()) === false);
    } catch {
      setFailed(true);
    } finally {
      setPending(false);
    }
  }
  return (
    <p className="form-note" role="alert">
      {children}
      {failed && "重新读取失败，请稍后再试。"}
      {retry && (
        <Button size="small" disabled={pending} onClick={reload}>
          {pending ? "正在读取…" : "重新读取"}
        </Button>
      )}
    </p>
  );
}

export function ResultNotice({
  content,
  refresh,
}: {
  readonly content: ResourceText;
  readonly refresh?: () => Promise<boolean>;
}) {
  if (content.status === "failed")
    return (
      <PreviewError
        retry={async () => {
          if (refresh && !(await refresh())) return false;
          content.retry();
        }}
      >
        无法读取识别结果，预览可能已过期。
      </PreviewError>
    );
  if (content.status === "loading")
    return (
      <p className="form-note" role="status">
        正在读取结果…
      </p>
    );
  if (content.status === "ready" && !content.text)
    return (
      <p className="form-note" role="status">
        该结果没有可显示的内容。
      </p>
    );
  return null;
}
