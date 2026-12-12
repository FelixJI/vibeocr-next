import { Button, Select } from "@fluentui/react-components";
import { useState } from "react";

import type { AppActions } from "../app/types";

export function VlRegionOptionsEditor({
  id,
  savedTask,
  documentMode = false,
  savedDevice,
  supportsVulkan,
  disabled,
  save,
}: {
  readonly id: string;
  readonly savedTask?: unknown;
  readonly documentMode?: boolean;
  readonly savedDevice: unknown;
  readonly supportsVulkan: boolean;
  readonly disabled?: boolean;
  readonly save: AppActions["run"];
}) {
  const [task, setTask] = useState(savedTask);
  const [device, setDevice] = useState(savedDevice);
  const [saving, setSaving] = useState(false);
  const validTask = task === "text" || task === "table" || task === "formula";
  const validDevice = device === "cpu" || device === "vulkan";
  const canSave =
    (documentMode || validTask) &&
    (device === "cpu" || (device === "vulkan" && supportsVulkan));
  const vulkanUnavailable = device === "vulkan" && !supportsVulkan;

  async function submit() {
    if (!validDevice || !canSave) return;
    setSaving(true);
    try {
      if (documentMode) await save({ type: "settings.setVlDevice", device });
      else if (validTask)
        await save({ type: "settings.setVlRegion", task, device });
    } finally {
      setSaving(false);
    }
  }

  return (
    <>
      {!documentMode && (
        <div className="setting-row">
          <label htmlFor={id + "-vl_task"}>区域类型</label>
          <Select
            id={id + "-vl_task"}
            value={validTask ? task : ""}
            disabled={disabled || saving}
            onChange={(_, data) => setTask(data.value)}
          >
            {!validTask && (
              <option value="" disabled>
                请选择
              </option>
            )}
            <option value="text">文字</option>
            <option value="table">表格</option>
            <option value="formula">公式</option>
          </Select>
        </div>
      )}
      <div className="setting-row">
        <label htmlFor={id + "-vl_device"}>
          {documentMode ? "VL 文档计算设备" : "VL 计算设备"}
        </label>
        <Select
          id={id + "-vl_device"}
          value={validDevice ? device : ""}
          disabled={disabled || saving}
          onChange={(_, data) => setDevice(data.value)}
        >
          {!validDevice && (
            <option value="" disabled>
              请选择
            </option>
          )}
          <option value="cpu">CPU</option>
          <option value="vulkan" disabled={!supportsVulkan}>
            Vulkan
          </option>
        </Select>
      </div>
      {!supportsVulkan && (
        <p className="form-note" role={vulkanUnavailable ? "alert" : undefined}>
          {vulkanUnavailable
            ? "当前运行环境未检测到 Vulkan0。请选择并保存 CPU 后继续使用 VL 识别。"
            : "当前运行环境未检测到 Vulkan0，Vulkan 不可用。"}
        </p>
      )}
      <Button
        disabled={disabled || saving || !canSave}
        onClick={() => void submit()}
      >
        {documentMode ? "保存 VL 文档设备" : "保存参数"}
      </Button>
      {canSave && (
        <output>
          {task === savedTask && device === savedDevice
            ? "参数已保存"
            : "参数尚未保存"}
        </output>
      )}
    </>
  );
}
