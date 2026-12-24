import { createContext, useEffect, useRef, useState } from "react";
import type { AppAction } from "../app/actions";
import type { AppActions } from "../app/types";

export const InlineResultEditing = createContext(false);

export function canRestoreLineFocus() {
  return !document.hidden && document.activeElement === document.body;
}

type Edit = Extract<
  AppAction,
  {
    type:
      | "recognition.updateLine"
      | "recognition.updateTableCell"
      | "recognition.updateTableCells";
  }
>;

function reverse(edit: Edit): Edit {
  if (edit.type === "recognition.updateTableCells")
    return {
      ...edit,
      edits: edit.edits.map((cell) => ({
        ...cell,
        expectedOldText: cell.newText,
        newText: cell.expectedOldText,
      })),
    };
  return {
    ...edit,
    expectedOldText: edit.newText,
    newText: edit.expectedOldText,
  };
}

interface History {
  origin?: string;
  undo: Edit[];
  redo: Edit[];
}

// 历史只记录宿主确认过的更改。撤销同样走当前资源和旧值校验，不复用旧资源。
export function useResultHistory(
  actions: AppActions,
  url: string | undefined,
  editOrigin: unknown,
) {
  const origin = typeof editOrigin === "string" && url ? editOrigin : url;
  const [history, setHistory] = useState<History>({
    origin,
    undo: [],
    redo: [],
  });
  if (history.origin !== origin) setHistory({ origin, undo: [], redo: [] });
  // 失焦提交与宿主发布新资源可按任意顺序完成。两者到齐前保留复制和导出请求。
  const saving = useRef<
    | {
        origin: string;
        previousUrl: string;
        onPublished?: (url: string) => void;
        copy?: AppAction;
        exportCommand?: Extract<AppAction, { type: "recognition.export" }>;
      }
    | undefined
  >(undefined);
  const [phase, setPhase] = useState<"idle" | "saving" | "publishing">("idle");
  const pending = phase !== "idle";
  async function submit(
    edit: Edit,
    direction?: "undo" | "redo",
    onPublished?: (url: string) => void,
  ) {
    if (!url || !origin || pending || saving.current) return false;
    const request = { origin, previousUrl: url, onPublished };
    saving.current = request;
    setPhase("saving");
    let applied = false;
    try {
      applied = await actions.run({ ...edit, resourceUri: url });
      if (applied)
        setHistory((current) => {
          if (current.origin !== origin) return current;
          return {
            origin,
            undo:
              direction === "undo"
                ? current.undo.slice(0, -1)
                : [...current.undo.slice(-49), reverse(edit)],
            redo:
              direction === "undo"
                ? [...current.redo, reverse(edit)]
                : direction === "redo"
                  ? current.redo.slice(0, -1)
                  : [],
          };
        });
      return applied;
    } finally {
      if (saving.current === request) {
        if (!applied) saving.current = undefined;
        setPhase(applied ? "publishing" : "idle");
      }
    }
  }
  useEffect(() => {
    const request = saving.current;
    if (!request || phase !== "publishing") return;
    if (request.origin !== origin || !url) {
      saving.current = undefined;
      setPhase("idle");
      return;
    }
    if (request.previousUrl === url) return;
    saving.current = undefined;
    setPhase("idle");
    request.onPublished?.(url);
    const copy = request.copy;
    if (copy)
      void actions.run(
        copy.type === "recognition.copyLines" ||
          copy.type === "recognition.copyStructured" ||
          copy.type === "recognition.copyStructuredCells"
          ? { ...copy, resourceUri: url }
          : copy,
      );
    const exportCommand = request.exportCommand;
    if (exportCommand)
      void actions.run(
        exportCommand.format === "xlsx_numeric"
          ? { ...exportCommand, resourceUri: url }
          : exportCommand,
      );
  }, [actions, origin, phase, url]);

  return {
    runAfterSave(command: AppAction) {
      const request = saving.current;
      if (request && request.origin === origin) {
        if (command.type === "recognition.export")
          request.exportCommand = command;
        else request.copy = command;
        return Promise.resolve(true);
      }
      return actions.run(command);
    },
    submit,
    pending,
    canUndo: !pending && !!history.undo.length,
    canRedo: !pending && !!history.redo.length,
    apply(direction: "undo" | "redo") {
      const edit = history[direction].at(-1);
      if (edit) void submit(edit, direction);
    },
  };
}
