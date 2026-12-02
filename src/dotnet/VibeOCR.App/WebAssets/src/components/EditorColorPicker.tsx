import {
  Button,
  Popover,
  PopoverSurface,
  PopoverTrigger,
  Slider,
} from "@fluentui/react-components";
import { useState } from "react";
import "./EditorColorPicker.css";

/** 面板内一键选用的常用色盘（与工具栏常用色同族，补齐紫/黑/白）。 */
const PALETTE = [
  "#e02020",
  "#f38b35",
  "#f2c94c",
  "#12a150",
  "#1f6feb",
  "#8250df",
  "#000000",
  "#ffffff",
] as const;

/** 页面内颜色面板由 Fluent 翻转定位，避免原生颜色窗口越出截图视口。面板
 *  是纯 DOM（可见色盘 + 十六进制 + RGB 滑块），不依赖 <input type=color>，
 *  在截图现场的原生覆盖窗（WebView2 透明窗）内与普通页面行为一致。 */
export function EditorColorPicker({
  label,
  value,
  onChange,
}: {
  readonly label: string;
  readonly value: string;
  readonly onChange: (value: string) => void;
}) {
  const [draft, setDraft] = useState<string>();
  const channels = [1, 3, 5].map((offset) =>
    parseInt(value.slice(offset, offset + 2), 16),
  );
  const current = value.toLowerCase();
  return (
    <Popover
      positioning={{
        position: "below",
        align: "start",
        offset: 8,
        // 上下都放不下时（短屏窄视口）限制面板高度，面板内部滚动，不越出视口。
        autoSize: true,
      }}
      onOpenChange={() => setDraft(undefined)}
    >
      <PopoverTrigger disableButtonEnhancement>
        <Button
          aria-label={label}
          title={label}
          size="small"
          style={{
            background: value,
            minWidth: 24,
            width: 24,
            height: 24,
            padding: 0,
          }}
        />
      </PopoverTrigger>
      <PopoverSurface
        role="dialog"
        aria-label={label}
        className="editor-color-popup"
      >
        {/* 内联可见色盘：点选即用，不需要键入十六进制或拖动滑块。 */}
        <div
          className="editor-color-palette"
          role="group"
          aria-label="常用色盘"
        >
          {PALETTE.map((color) => (
            <button
              key={color}
              type="button"
              className="editor-color-palette-swatch"
              aria-label={`色盘 ${color}`}
              aria-pressed={current === color}
              title={color}
              style={{ background: color }}
              onClick={() => {
                setDraft(undefined);
                onChange(color);
              }}
            />
          ))}
        </div>
        <label className="editor-color-field">
          十六进制颜色
          <input
            aria-label="十六进制颜色"
            value={draft ?? value}
            maxLength={7}
            onChange={(event) => {
              const next = event.target.value;
              setDraft(next);
              if (/^#[0-9a-f]{6}$/i.test(next)) onChange(next.toLowerCase());
            }}
            onBlur={() => setDraft(undefined)}
          />
        </label>
        {["红", "绿", "蓝"].map((name, index) => (
          <label key={name} className="editor-color-channel">
            <span>
              {name} {channels[index]}
            </span>
            <Slider
              aria-label={name}
              min={0}
              max={255}
              value={channels[index]}
              onChange={(_, data) => {
                setDraft(undefined);
                const next = channels.map((channel, at) =>
                  (at === index ? data.value : channel)
                    .toString(16)
                    .padStart(2, "0"),
                );
                onChange(`#${next.join("")}`);
              }}
            />
          </label>
        ))}
      </PopoverSurface>
    </Popover>
  );
}
