import { useState } from "react";
import { FilePlus2, Trash2 } from "lucide-react";
import { CapabilityGate } from "../components/CapabilityGate";
import { EmptyStage, Workspace } from "../components/Workspace";
import { ImageConversionExport } from "./ImageConversionExport";
import { Panel } from "./FeaturePanels";
import { feature, type FeatureProps } from "./FeatureValues";
import { countValue, queueFiles } from "./fileQueues";
import { FileActions, QueuePagination } from "./QueueControls";

export function ImageConversionPage({ viewState, actions }: FeatureProps) {
  const state = feature(viewState, "imageConversion");
  const count = countValue(state.itemCount);
  const windowStart = countValue(state.windowStart);
  const items = queueFiles(state.items);
  const [exporting, setExporting] = useState(false);
  const available = viewState.capabilities.includes("imageConversion.convert");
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
        <Panel title="转换队列">
          <p>{count} 张图片</p>
          {count === 0 ? (
            <EmptyStage
              title="队列为空"
              detail="添加或拖入图片，选择输出目录与预设后开始转换。"
            />
          ) : (
            <>
              <ol className="batch-queue" aria-label="图像转换队列">
                {items.map((item, index) => (
                  <li className="batch-item" key={item.id}>
                    <span className="batch-position">
                      {windowStart + index + 1}
                    </span>
                    <span className="batch-item-copy">
                      <strong>{item.name}</strong>
                    </span>
                    <FileActions
                      scope="imageConversion"
                      item={item}
                      position={windowStart + index}
                      count={count}
                      run={actions.run}
                      disabled={exporting || !available}
                    />
                  </li>
                ))}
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
            state={state}
            settings={feature(viewState, "settings")}
            count={count}
            actions={actions}
            busy={exporting || !available}
            onBusy={setExporting}
          />
        </Panel>
      </div>
    </Workspace>
  );
}
