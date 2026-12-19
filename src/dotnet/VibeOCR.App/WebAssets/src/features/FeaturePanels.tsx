import { Button } from "@fluentui/react-components";
import type { ReactNode } from "react";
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

export function ResultNotice({
  content,
  refresh,
}: {
  readonly content: ResourceText;
  readonly refresh?: () => Promise<boolean>;
}) {
  if (content.status === "failed")
    return (
      <p className="form-note" role="alert">
        无法读取识别结果，预览可能已过期。
        <Button
          size="small"
          onClick={async () => {
            if (refresh && !(await refresh())) return;
            content.retry();
          }}
        >
          重新读取
        </Button>
      </p>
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
