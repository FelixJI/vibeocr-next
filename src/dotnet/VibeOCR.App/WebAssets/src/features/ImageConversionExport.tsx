import { Button } from "@fluentui/react-components";
import { LocateFixed, RotateCw } from "lucide-react";
import type { AppActions } from "../app/types";
import { EditorPreferencesPanel } from "../components/EditorPreferencesPanel";
import type { useImageConversion } from "./useImageConversion";

export function ImageConversionExport({
  actions,
  conversion,
  selected,
  onLocate,
}: {
  readonly actions: AppActions;
  readonly conversion: ReturnType<typeof useImageConversion>;
  readonly selected?: number;
  readonly onLocate: (index: number) => void;
}) {
  const {
    settings,
    available,
    preferences,
    executing,
    canStart,
    canRetry,
    start,
    stop,
    report,
    status,
  } = conversion;
  function nextItem(indexes?: readonly number[]) {
    if (!available || !indexes?.length) return undefined;
    return indexes.find((index) => index > (selected ?? -1)) ?? indexes[0];
  }
  const nextFailure = nextItem(report?.failed);
  const nextUnconfirmed = nextItem(report?.unconfirmed);
  return (
    <section className="conversion-output" aria-label="批量图片预设输出">
      <div className="conversion-actions">
        <Button
          appearance={canRetry ? "secondary" : "primary"}
          disabled={!canStart}
          onClick={() => void start()}
        >
          开始转换
        </Button>
        {executing && <Button onClick={stop}>停止图片导出</Button>}
        {report && nextFailure !== undefined && (
          <>
            <Button
              appearance="primary"
              icon={<RotateCw size={16} />}
              disabled={!canRetry}
              onClick={() => void start(true)}
            >
              仅重试失败项（{report.failed.length}）
            </Button>
            <Button
              icon={<LocateFixed size={16} />}
              onClick={() => onLocate(nextFailure)}
            >
              定位失败项 #{nextFailure + 1}
            </Button>
          </>
        )}
        {nextUnconfirmed !== undefined && (
          <Button
            icon={<LocateFixed size={16} />}
            onClick={() => onLocate(nextUnconfirmed)}
          >
            定位未确认项 #{nextUnconfirmed + 1}
          </Button>
        )}
      </div>
      {status && (
        <p role="status" className="status-line">
          {status}
        </p>
      )}
      <p className="conversion-hint">
        {report?.failed.length
          ? "重试使用已保存的预设和当前输出目录。点击“开始转换”会重新输出整个队列。"
          : report?.unconfirmed.length
            ? "定位只会跳到对应文件。点击“开始转换”会重新输出整个队列。"
            : "按预设逐张转换，沿用输出目录和文件名模板，不套用编辑器排版。JPEG 透明区域合成白底。动画和多页图片仅取首帧或第一页，保留原图。"}
      </p>
      <fieldset className="editor-preferences-lock" disabled={executing}>
        <EditorPreferencesPanel
          outputOnly
          key={JSON.stringify(preferences)}
          value={preferences}
          actions={actions}
          directory={
            typeof settings.imageOutputDirectory === "string"
              ? settings.imageOutputDirectory
              : undefined
          }
          error={
            typeof settings.editorPreferencesError === "string"
              ? settings.editorPreferencesError
              : undefined
          }
        />
      </fieldset>
    </section>
  );
}
