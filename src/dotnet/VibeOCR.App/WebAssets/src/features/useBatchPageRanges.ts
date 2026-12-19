import { useCallback, useEffect, useRef, useState } from "react";
import type { AppAction, AppActions } from "../app/types";

type Save = Promise<boolean> | "editing" | "failed";

/** 失焦早于按钮 click，宿主快照与命令回执可先后到达。只拦截依赖页码的操作。 */
export function useBatchPageRanges(actions: AppActions) {
  const saves = useRef(new Map<string, Save>());
  const waiting = useRef(false);
  const [activeAction, setActiveAction] = useState<AppAction["type"]>();
  const [hasChanges, setHasChanges] = useState(false);
  const [blocked, setBlocked] = useState<{ id: string }>();
  useEffect(
    () => () => {
      waiting.current = false;
    },
    [],
  );

  const discard = useCallback((id: string) => {
    if (saves.current.delete(id)) setHasChanges(saves.current.size > 0);
  }, []);

  function change(id: string) {
    saves.current.set(id, "editing");
    setHasChanges(true);
  }

  async function save(itemId: string, pageRange: string) {
    const request = actions
      .run({ type: "batch.setItemPageRange", itemId, pageRange })
      .catch(() => false);
    saves.current.set(itemId, request);
    const accepted = await request;
    if (saves.current.get(itemId) === request) {
      if (accepted) discard(itemId);
      else saves.current.set(itemId, "failed");
    }
    return accepted;
  }

  async function run(action: AppAction) {
    if (waiting.current) return false;
    waiting.current = true;
    setActiveAction(action.type);
    try {
      // 移动或移除可能改变分组。仅在明确移除当前文件时允许丢弃它自己的失败草稿。
      const pending = [...saves.current].filter(
        ([id, state]) =>
          !(
            action.type === "batch.removeItem" &&
            action.itemId === id &&
            state === "failed"
          ),
      );
      if (pending.length) {
        const results = await Promise.all(pending.map(([, save]) => save));
        if (!waiting.current) return false;
        const invalid = pending.find((_, index) => results[index] !== true);
        if (invalid) {
          setBlocked({ id: invalid[0] });
          return false;
        }
      }
      return await actions.run(action);
    } finally {
      waiting.current = false;
      setActiveAction(undefined);
    }
  }
  return {
    change,
    save,
    discard,
    run,
    submitting: activeAction !== undefined,
    exporting: activeAction === "batch.exportAll",
    hasChanges,
    blocked,
  };
}
