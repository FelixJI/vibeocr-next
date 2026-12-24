type Box = Pick<DOMRect, "left" | "right" | "top" | "bottom">;

// 返回值仅指已经选中的可见行，顺序沿用引擎/宿主。只有所有本列行共用
// 一条竖线，且与旁栏之间存在贯通的空隙时，才提供缩小选区的操作。
export function columnExclusions(
  boxes: readonly Box[],
  outside: Iterable<Box> = [],
): number[] | undefined {
  const first = boxes[0];
  const last = boxes.at(-1);
  if (!first || !last || boxes.length < 3) return;
  let left = Math.max(first.left, last.left);
  let right = Math.min(first.right, last.right);
  if (left >= right || first.bottom > last.top) return;

  const kept: Box[] = [];
  const skipped: number[] = [];
  let minX = first.left;
  let maxX = first.right;
  for (const [index, box] of boxes.entries()) {
    if (!(box.left < box.right && box.top < box.bottom)) return;
    if (box.right <= left || box.left >= right) {
      skipped.push(index);
      continue;
    }
    const previous = kept.at(-1);
    if (previous && previous.bottom > box.top) return;
    kept.push(box);
    left = Math.max(left, box.left);
    right = Math.min(right, box.right);
    minX = Math.min(minX, box.left);
    maxX = Math.max(maxX, box.right);
  }
  if (!skipped.length) return;
  // 合并行会占用旁栏的水平空间。遇到不与任何本列行并排的零散
  // 段落也放弃，不把缩进或浮动的文字当成应当丢弃的另一列。
  let row = 0;
  for (const index of skipped) {
    const box = boxes[index];
    if (!box || (box.right > minX && box.left < maxX)) return;
    while (row < kept.length && kept[row]!.bottom <= box.top) row++;
    // 轻微擦到上一行的缩进段落不能当作旁栏。相交的行可能不止一个，
    // 只要其中一行与它重叠至少半个较小框的高度，就存在同排文字。
    let aligned = false;
    for (let i = row; i < kept.length; i++) {
      const peer = kept[i]!;
      if (peer.top >= box.bottom) break;
      const overlap =
        Math.min(peer.bottom, box.bottom) - Math.max(peer.top, box.top);
      if (
        overlap >=
        Math.min(peer.bottom - peer.top, box.bottom - box.top) / 2
      ) {
        aligned = true;
        break;
      }
    }
    if (!aligned) return;
  }
  // 首行或末行合并了多列时，拆开的相邻框可能刚好在原选区之外。
  // 这些框只用于排除歧义，不扩展原生选区。
  for (const box of outside) {
    if (
      box.top < last.bottom &&
      box.bottom > first.top &&
      box.left < maxX &&
      box.right > minX
    )
      return;
  }
  return skipped;
}
