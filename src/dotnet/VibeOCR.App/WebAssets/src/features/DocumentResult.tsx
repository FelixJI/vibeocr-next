import { useState } from "react";
import type { PdfActionIntent } from "../app/actions";
import type { AppActions } from "../app/types";
import { StructuredResult } from "../components/StructuredResult";
import { PreviewError, ResultNotice } from "./FeaturePanels";
import { type ResourceReference, useResourceText } from "./FeatureValues";

// PDF 命令须交回当前页面绑定文档身份与修订，批量命令使用队列项的资源。
type DocumentProps = {
  readonly resource: ResourceReference;
  readonly refresh?: () => Promise<boolean>;
  readonly canEditCells: boolean;
  readonly canEditRanges: boolean;
  readonly onEditingChange?: (editing: boolean) => void;
} & (
  | { readonly scope: "batch"; readonly run: AppActions["run"] }
  | {
      readonly scope: "pdf";
      readonly run: (intent: PdfActionIntent) => Promise<boolean>;
    }
);

export function DocumentResult(props: DocumentProps) {
  const content = useResourceText(props.resource);
  const resourceUri = props.resource.url;
  if (content.status !== "ready" || !content.text)
    return <ResultNotice content={content} refresh={props.refresh} />;
  return (
    <StructuredResult
      key={resourceUri}
      source={content.text}
      onTableEditingChange={props.onEditingChange}
      onUpdateTableCell={
        props.canEditCells
          ? (blockIndex, row, column, expectedOldText, newText) => {
              const args = {
                resourceUri,
                blockIndex,
                row,
                column,
                expectedOldText,
                newText,
              };
              return props.scope === "pdf"
                ? props.run({ type: "pdf.updateStructureCell", ...args })
                : props.run({ type: "batch.updateStructureCell", ...args });
            }
          : undefined
      }
      onUpdateTableCells={
        props.canEditRanges
          ? async (blockIndex, edits) => {
              const args = { resourceUri, blockIndex, edits };
              props.onEditingChange?.(true);
              try {
                return await (props.scope === "pdf"
                  ? props.run({ type: "pdf.updateStructureCells", ...args })
                  : props.run({ type: "batch.updateStructureCells", ...args }));
              } finally {
                props.onEditingChange?.(false);
              }
            }
          : undefined
      }
      onCopy={(blockIndex, format) =>
        props.run({
          type: "recognition.copyStructured",
          resourceUri,
          blockIndex,
          format,
        })
      }
    />
  );
}

type ReviewRecovery = {
  readonly attempt: number;
  readonly noticeShown: boolean;
};

export function TextResult({
  resource,
  refresh,
  recovery,
}: {
  readonly resource: ResourceReference;
  readonly recovery?: ReviewRecovery;
  readonly refresh?: () => Promise<boolean>;
}) {
  const content = useResourceText(resource, recovery?.attempt);
  if (recovery && content.status === "failed") {
    if (refresh)
      return (
        <PreviewError
          retry={async () => {
            if (!(await refresh())) return false;
            content.retry();
          }}
        >
          可先单独取回原始文本。
        </PreviewError>
      );
    if (recovery.noticeShown)
      return <p className="form-note">原文暂时无法读取。</p>;
    return (
      <p className="form-note" role="alert">
        原文暂时无法读取，请使用“恢复校对”重试。
      </p>
    );
  }
  return content.status === "ready" && content.text ? (
    <pre className="result-document">{content.text}</pre>
  ) : (
    <ResultNotice content={content} refresh={refresh} />
  );
}

export function RawTextDetails({
  resource,
  expanded,
  refresh,
  recovery,
}: {
  readonly resource: ResourceReference;
  readonly recovery?: ReviewRecovery;
  readonly expanded: boolean;
  readonly refresh?: () => Promise<boolean>;
}) {
  const [requested, setRequested] = useState(false);
  return (
    <details
      open={expanded}
      onToggle={(event) => {
        if (event.currentTarget.open) setRequested(true);
      }}
    >
      <summary>原始文本</summary>
      {(expanded || requested) && (
        <TextResult resource={resource} refresh={refresh} recovery={recovery} />
      )}
    </details>
  );
}
