import { describe, expect, it } from "vitest";
import { fillCells, fillCount } from "../fill";

const r = (x: number, y: number, width: number, height: number) => ({ x, y, width, height });

describe("fillCells", () => {
  it("one cell dragged down: every cell below copies it", () => {
    expect(fillCells(r(2, 1, 1, 1), r(2, 1, 1, 4))).toEqual([
      { x: 2, y: 2, from: [2, 1] },
      { x: 2, y: 3, from: [2, 1] },
      { x: 2, y: 4, from: [2, 1] },
    ]);
  });

  it("a pattern of two rows repeats in order", () => {
    expect(fillCells(r(0, 0, 1, 2), r(0, 0, 1, 5)).map((c) => c.from[1])).toEqual([0, 1, 0]);
  });

  it("dragging up continues the pattern backwards, ending on the source's last row next to it", () => {
    // Source rows 4 and 5; rows 1–3 are filled: 3 → 5, 2 → 4, 1 → 5.
    expect(fillCells(r(0, 4, 1, 2), r(0, 1, 1, 5)).map((c) => [c.y, c.from[1]])).toEqual([[1, 5], [2, 4], [3, 5]]);
  });

  it("several columns dragged right copy column by column; the source cells are never in the list", () => {
    const cells = fillCells(r(1, 0, 2, 1), r(1, 0, 5, 1));
    expect(cells.map((c) => [c.x, c.from[0]])).toEqual([[3, 1], [4, 2], [5, 1]]);
    expect(cells.every((c) => c.y === 0 && c.from[1] === 0)).toBe(true);
  });

  it("a huge source dragged one row further fills only that row (the source is not walked cell by cell)", () => {
    const cells = fillCells(r(0, 0, 3, 2_000_000), r(0, 0, 3, 2_000_001));
    expect(cells).toEqual([0, 1, 2].map((x) => ({ x, y: 2_000_000, from: [x, 0] })));
  });

  it("a source in the middle of a wider fill: columns on both sides", () => {
    expect(fillCells(r(2, 0, 1, 1), r(0, 0, 5, 1)).map((c) => c.x)).toEqual([0, 1, 3, 4]);
  });

  it("an empty source fills nothing", () => {
    expect(fillCells(r(0, 0, 0, 0), r(0, 0, 1, 3))).toEqual([]);
  });

  it("fillCount matches the cells built", () => {
    for (const [s, d] of [[r(2, 1, 1, 1), r(2, 1, 1, 4)], [r(0, 4, 1, 2), r(0, 1, 1, 5)], [r(1, 0, 2, 1), r(1, 0, 5, 1)], [r(1, 1, 2, 2), r(0, 0, 4, 4)]] as const) {
      expect(fillCount(s, d)).toBe(fillCells(s, d).length);
    }
  });
});
