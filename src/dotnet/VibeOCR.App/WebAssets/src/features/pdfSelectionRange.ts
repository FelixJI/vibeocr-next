// 与 WorkbenchBridgeCodec.ParsePageIndexes 对齐。输入按用户页码，返回从零开始的下标。
const selectionLimit = 512;
const lastPage = 4096;
const tooMany = "一次最多选择 512 页。若需整份文档，请用“全选页面”。";

type Selection = { pages: readonly number[] } | { error: string };

function pageNumber(token: string, count: number): number {
  const reverse = token.startsWith("r");
  const n = Number(reverse ? token.slice(1) : token);
  return reverse ? count + 1 - n : n;
}

export function parsePdfSelection(input: string, count: number): Selection {
  if (!Number.isSafeInteger(count) || count < 1)
    return { error: "请先打开有效的 PDF 文档。" };
  // 保留粘贴的完整内容。避免截断后把原本无效的表达式当作有效选页。
  if (input.length > 8192)
    return { error: "页码内容过长，请用连续范围简写到 8192 个字符以内。" };
  const text = input.trim().toLowerCase();
  if (text === "all") {
    if (count > selectionLimit) return { error: tooMany };
    return { pages: Array.from({ length: count }, (_, i) => i) };
  }
  const pages = new Set<number>();
  for (const [index, raw] of text.split(/[,，]/).entries()) {
    const part = raw.trim();
    const label = `第 ${index + 1} 段`;
    if (!part) return { error: `${label}为空，请填写页码或去掉多余的逗号。` };
    const match = /^(r?[1-9]\d*)(?:\s*-\s*(r?[1-9]\d*))?$/.exec(part);
    if (!match)
      return { error: `${label}格式有误。页码从 1 开始，例如 1, 3-5, r1。` };
    const first = pageNumber(match[1]!, count);
    const last = match[2] ? pageNumber(match[2], count) : first;
    if (first < 1 || first > count || last < 1 || last > count)
      return {
        error: `${label}超出文档范围，请输入 1 至 ${count} 之间的页码。`,
      };
    if (last < first) return { error: `${label}的起始页不能大于结束页。` };
    if (last > lastPage)
      return {
        error: `${label}超出按页码选择的范围，请选择前 ${lastPage} 页内的页码。`,
      };
    if (last - first + 1 > selectionLimit) return { error: tooMany };
    for (let n = first; n <= last; n++) pages.add(n - 1);
    if (pages.size > selectionLimit) return { error: tooMany };
  }
  return { pages: [...pages].sort((a, b) => a - b) };
}
