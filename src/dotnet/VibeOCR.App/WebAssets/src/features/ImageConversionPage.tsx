import { useLayoutEffect, useRef, useState } from "react";
import { FilePlus2, Trash2 } from "lucide-react";
import { CapabilityGate } from "../components/CapabilityGate";
import { EmptyStage, Workspace } from "../components/Workspace";
import { useImageConversion } from "./useImageConversion";
import { ImageConversionExport } from "./ImageConversionExport";
import { ImagePdfExport } from "./ImagePdfExport";
import { Panel } from "./FeaturePanels";
import type { FeatureProps } from "./FeatureValues";
import { countValue, queueFiles } from "./fileQueues";
import { FileActions, QueuePagination } from "./QueueControls";

const outcomeLabels = {
  succeeded: "已输出",
  decodeUnavailable: "解码失败，图片可能损坏或缺少解码器",
  rejected: "转换失败，请检查文件、预设和输出目录",
  pending: "等待宿主确认",
  unconfirmed: "结果未确认，请核对输出目录",
  untouched: "尚未处理",
};

export function ImageConversionPage({ viewState, actions }: FeatureProps) {
  const conversion = useImageConversion({ viewState, actions });
  const { state, available, count, report, pdf, pdfBusy, executing } =
    conversion;
  const exporting = executing || pdfBusy;
  const windowStart = countValue(state.windowStart);
  const items = queueFiles(state.items);
  const [target, setTarget] = useState<{
    report: NonNullable<typeof report>;
    index: number;
  }>();
  const selected = target?.report === report ? target?.index : undefined;
  const row = useRef<HTMLLIElement>(null);
  const pending = useRef<typeof target>(undefined);

  async function locate(index: number) {
    if (!report || !available) return;
    const request = { report, index };
    pending.current = request;
    if (index < windowStart || index >= windowStart + items.length) {
      const size = countValue(state.windowSize) || 50;
      const ok = await actions.run({
        type: "imageConversion.setWindow",
        start: Math.floor(index / size) * size,
      });
      if (!ok) return;
    }
    if (pending.current === request) setTarget(request);
  }

  // 回执与新分组帧可能先后到达。只在这次定位命中时移动一次焦点。
  useLayoutEffect(() => {
    if (!target || pending.current !== target || !row.current) return;
    pending.current = undefined;
    row.current.focus({ preventScroll: true });
    row.current.scrollIntoView({ block: "nearest" });
  }, [target, windowStart, items.length]);

  return (
    <Workspace
      title="图像转换"
      actions={
        <>
          <CapabilityGate
            capability="imageConversion.convert"
            capabilities={viewState.capabilities}
            action={{ type: "imageConversion.addFiles" }}
            actions={actions}
            disabled={exporting}
            icon={<FilePlus2 aria-hidden="true" size={16} />}
          >
            添加图片
          </CapabilityGate>
          <CapabilityGate
            capability="imageConversion.convert"
            capabilities={viewState.capabilities}
            action={{ type: "imageConversion.clear" }}
            actions={actions}
            disabled={exporting || count === 0}
            icon={<Trash2 aria-hidden="true" size={16} />}
          >
            清空队列
          </CapabilityGate>
        </>
      }
    >
      <div className="image-conversion-workspace">
        <Panel
          title="转换队列"
          actions={<span className="conversion-count">{count} 张图片</span>}
        >
          {pdf && (
            <ImagePdfExport
              key={`${viewState.recoveryGeneration ?? 0}:${pdf.revision}:${pdf.generation}:${pdf.phase}`}
              state={pdf}
              count={count}
              busy={pdfBusy}
              disabled={!viewState.connected || executing || !!state.batchId}
              actions={actions}
            />
          )}
          {count === 0 ? (
            <EmptyStage
              title="队列为空"
              detail={
                pdf
                  ? "添加或拖入图片，按顺序合并为 PDF，或选择预设逐张转换。"
                  : "添加或拖入图片，选择输出目录与预设后开始转换。"
              }
            />
          ) : (
            <>
              <ol className="batch-queue" aria-label="图像转换队列">
                {items.map((item, index) => {
                  const position = windowStart + index;
                  const result =
                    report && (report.outcomes.get(position) ?? "untouched");
                  const chosen = selected === position;
                  return (
                    <li
                      className="batch-item"
                      key={item.id}
                      data-selected={chosen}
                      data-outcome={result}
                      tabIndex={-1}
                      ref={chosen ? row : undefined}
                    >
                      <span className="batch-position">{position + 1}</span>
                      <span className="batch-item-copy">
                        <strong title={item.name}>{item.name}</strong>
                        {result && (
                          <small className="conversion-result">
                            {outcomeLabels[result]}
                          </small>
                        )}
                      </span>
                      <FileActions
                        scope="imageConversion"
                        item={item}
                        position={position}
                        count={count}
                        run={actions.run}
                        disabled={exporting || !available}
                      />
                    </li>
                  );
                })}
              </ol>
              <QueuePagination
                scope="imageConversion"
                start={windowStart}
                count={count}
                visible={items.length}
                windowSize={countValue(state.windowSize)}
                disabled={exporting || !available}
                run={actions.run}
              />
            </>
          )}
        </Panel>
        <Panel title="转换与输出">
          <ImageConversionExport
            actions={actions}
            conversion={conversion}
            selected={selected}
            onLocate={locate}
          />
        </Panel>
      </div>
    </Workspace>
  );
}
