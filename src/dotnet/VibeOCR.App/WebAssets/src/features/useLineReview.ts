import { useCallback, useMemo, useState } from "react";
import {
  matchingLineIndexes,
  type LineFindValue,
} from "../components/lineFind";
import {
  lowConfidenceIndexes,
  nextReviewIndex,
} from "../components/lowConfidenceReview";
import type { ResultTextLine } from "../components/resultTextModes";

import type { LocateLineRequest } from "../components/StructuredResult";

interface Review {
  readonly origin?: string;
  readonly imageUrl?: string;
  readonly lineCount?: number;
  readonly lowIndex?: number;
  readonly find?: { readonly value: LineFindValue; readonly index?: number };
  readonly switchedToLines?: boolean;
}

/** 同源校正后保留两种核对进度；换结果或换冻结图时不沿用旧下标。 */
export function useLineReview(
  origin: string | undefined,
  imageUrl: string | undefined,
  lines: readonly ResultTextLine[] | undefined,
) {
  const [review, setReview] = useState<Review>({ origin, imageUrl });
  const [request, setRequest] = useState<LocateLineRequest>();
  const handled = useCallback(() => setRequest(undefined), []);
  if (review.origin !== origin || review.imageUrl !== imageUrl) {
    setReview({ origin, imageUrl });
    setRequest(undefined);
  } else if (
    lines &&
    review.lineCount !== undefined &&
    review.lineCount !== lines.length
  ) {
    // 校正不增删行。异常资源即使下标仍在范围内，也不能把邻行算作已核对。
    setReview({
      origin,
      imageUrl,
      find: review.find && { value: review.find.value },
    });
    setRequest(undefined);
  }

  const query = review.find?.value;
  const targets = useMemo(() => {
    if (!lines) return [];
    return query
      ? matchingLineIndexes(lines, query)
      : lowConfidenceIndexes(lines);
  }, [lines, query]);
  const cursor = review.find ? review.find.index : review.lowIndex;
  const at = cursor === undefined ? -1 : targets.indexOf(cursor);
  // 校正后不再命中的行只作下一步的锚点，不把它显示为匹配结果。
  const index = query && at < 0 ? undefined : cursor;

  const changeFind = useCallback((value?: LineFindValue) => {
    setRequest(undefined);
    setReview((current) => ({
      ...current,
      find: value ? { value } : undefined,
      switchedToLines: false,
    }));
  }, []);
  function locate(
    index: number,
    switchedToLines: boolean,
    keepInputFocus: boolean,
  ) {
    const next = review.find
      ? { find: { value: review.find.value, index } }
      : { lowIndex: index };
    setReview({
      ...review,
      ...next,
      lineCount: lines?.length,
      switchedToLines,
    });
    setRequest({ index, focus: keepInputFocus ? "preserve" : undefined });
  }
  return {
    query,
    matches: query ? targets : [],
    changeFind,
    index,
    request,
    handled,
    locate,
    next: (direction: 1 | -1) => nextReviewIndex(targets, cursor, direction),
    total: targets.length,
    position: at < 0 ? undefined : at + 1,
    switchedToLines: !!review.switchedToLines,
    clearNotice: () => {
      if (review.switchedToLines)
        setReview({ ...review, switchedToLines: false });
    },
  };
}
