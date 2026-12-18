import { createContext, useRef, useState } from "react";
import type { AppAction } from "../app/actions";
import type { AppActions } from "../app/types";

export const InlineResultEditing = createContext(false);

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
  const busy = useRef(false);
  const [pending, setPending] = useState(false);
  async function submit(edit: Edit, direction?: "undo" | "redo") {
    if (!url || busy.current) return false;
    busy.current = true;
    setPending(true);
    try {
      const applied = await actions.run({ ...edit, resourceUri: url });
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
      busy.current = false;
      setPending(false);
    }
  }
  return {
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
