// The fill handle: drag the corner of a selection over more cells and the selected values repeat there, as in Excel.
// This works out which source cell each filled cell copies; ResultGrid stages the values.

export interface Rect {
  x: number;
  y: number;
  width: number;
  height: number;
}

/** Cells one drag fills at most; a larger drag is refused with a message instead of staging a huge undo step. */
export const MAX_FILL_CELLS = 100_000;

/** The remainder that is never negative, so a fill above or left of the source continues the pattern backwards. */
const mod = (a: number, n: number) => ((a % n) + n) % n;

/**
 * Every cell of `dest` that is outside `source`, with the source cell it copies. The source repeats in both
 * directions: two rows dragged six rows further are written three times, and a drag upwards ends on the row before the
 * source's first row. `dest` covers the source and the cells dragged over (Glide's fill destination).
 */
export function fillCells(source: Rect, dest: Rect): { x: number; y: number; from: [x: number, y: number] }[] {
  const out: { x: number; y: number; from: [number, number] }[] = [];
  if (source.width < 1 || source.height < 1) return out;
  const push = (x: number, y: number) => out.push({ x, y, from: [source.x + mod(x - source.x, source.width), source.y + mod(y - source.y, source.height)] });
  const sx0 = source.x, sx1 = source.x + source.width;
  for (let y = dest.y; y < dest.y + dest.height; y++) {
    // On the source's rows only the columns beside it are filled: the loop never walks over the source itself, which
    // can be far larger than the fill (whole rows selected with Shift+click, dragged one row further).
    if (y >= source.y && y < source.y + source.height) {
      for (let x = dest.x; x < Math.min(sx0, dest.x + dest.width); x++) push(x, y);
      for (let x = Math.max(sx1, dest.x); x < dest.x + dest.width; x++) push(x, y);
    } else {
      for (let x = dest.x; x < dest.x + dest.width; x++) push(x, y);
    }
  }
  return out;
}

/** The number of cells `fillCells` would return, without building them (the size check runs first). */
export function fillCount(source: Rect, dest: Rect): number {
  const ox = Math.max(0, Math.min(source.x + source.width, dest.x + dest.width) - Math.max(source.x, dest.x));
  const oy = Math.max(0, Math.min(source.y + source.height, dest.y + dest.height) - Math.max(source.y, dest.y));
  return dest.width * dest.height - ox * oy;
}
