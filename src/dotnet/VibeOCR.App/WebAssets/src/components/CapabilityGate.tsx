import { Button, Tooltip } from "@fluentui/react-components";
import { useId, type ReactElement, type ReactNode } from "react";

import type { AppAction, PdfActionIntent } from "../app/actions";

interface CapabilityGateProps<Command> {
  readonly capability: string;
  readonly capabilities: readonly string[];
  readonly action: NoInfer<Command>;
  readonly actions: { readonly run: (command: Command) => Promise<boolean> };
  readonly appearance?: "primary" | "secondary" | "subtle" | "transparent";
  readonly icon?: ReactElement;
  readonly children: ReactNode;
  readonly disabled?: boolean;
  readonly title?: string;
}

export function CapabilityGate<
  Command extends AppAction | PdfActionIntent = AppAction,
>({
  capability,
  capabilities,
  action,
  actions,
  children,
  disabled,
  ...buttonProps
}: CapabilityGateProps<Command>) {
  // 原因按需展示并保留键盘访问；同一能力的多个入口使用独立描述 id。
  const noteId = useId();
  const available = capabilities.includes(capability);
  const reason = `此功能需要宿主能力：${capability}`;
  const button = (
    <Button
      {...buttonProps}
      aria-describedby={available ? undefined : noteId}
      disabled={disabled || !available}
      disabledFocusable={!available}
      onClick={() => actions.run(action)}
    >
      {children}
    </Button>
  );

  if (available) return button;
  return (
    <>
      <Tooltip content={reason} relationship="description">
        {button}
      </Tooltip>
      <span className="capability-note" id={noteId}>
        {reason}
      </span>
    </>
  );
}
