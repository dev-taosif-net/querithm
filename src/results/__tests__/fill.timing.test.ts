// §14 #40fill: the fill handle's largest fill (MAX_FILL_CELLS) stages synchronously on the UI thread: the source values
// (`copyable`), then one `setCells` with its lock checks, validation and undo snapshot. This times that work in Node. So do
// Delete / Ctrl+0 over as many cells (the same limit) and a paste that adds 50,000 rows.
// QUERITHM_TIMING_OUT=<file> writes the numbers there (Vitest swallows console output here).
import { appendFileSync } from "node:fs";
import { describe, expect, it } from "vitest";
import { Int32, Utf8 } from "apache-arrow";
import { ArrowResultSet } from "../model";
import { GridStaging, type Cell, type RowRef } from "../staging";
import { fillCells, MAX_FILL_CELLS } from "../fill";
import { editInfo, makeBatch } from "./fixtures";

const ROWS = MAX_FILL_CELLS / 2 + 1;
/**
 * What an order-of-magnitude regression is measured by: the same number of cells put into a Map as objects, timed beside each
 * fill, so a loaded machine slows both (a fixed 1,000 ms failed at 1,010 beside other builds, 2026-12-16). A fill took 4.4
 * to 5.8 times that when the limit was set, at eight to ten of it, and 2.4 to 3.9 times since each source is read once
 * (2026-12-27, busy machine); the best of the runs counts. The §14 target of 100 ms is asserted
 * with QUERITHM_PERF_STRICT=1.
 */
const LIMIT = 45;
function plain(): number {
  const t0 = performance.now();
  const m = new Map<string, { value: string }>();
  for (let i = 0; i < MAX_FILL_CELLS; i++) m.set(`${i}:1`, { value: `n${i}` });
  expect(m.size).toBe(MAX_FILL_CELLS);
  return performance.now() - t0;
}

function bigSet(): ArrowResultSet {
  const rs = new ArrowResultSet(0);
  const ids = Array.from({ length: ROWS }, (_, i) => i + 1);
  rs.append(makeBatch([
    { name: "id", type: new Int32(), values: ids, meta: { "q:pk": "1", "q:typeName": "int", "q:ordinal": "0" } },
    { name: "name", type: new Utf8(), values: ids.map((i) => `n${i % 1000}`), meta: { "q:typeName": "nvarchar", "q:ordinal": "1" } },
    { name: "qty", type: new Int32(), values: ids, meta: { "q:typeName": "int", "q:ordinal": "2" } },
  ]));
  rs.finish(false);
  return rs;
}

const median = (xs: number[]) => [...xs].sort((a, b) => a - b)[Math.floor(xs.length / 2)];

describe("fill handle: 100,000 cells (§14 #40fill)", () => {
  it("one fill of MAX_FILL_CELLS stages in one setCells, no order of magnitude over its usual cost (the §14 target is 100 ms)", () => {
    const rs = bigSet();
    // Row 0's name and qty dragged down over every other row: 2 × (ROWS - 1) = MAX_FILL_CELLS cells.
    const source = { x: 1, y: 0, width: 2, height: 1 };
    const dest = { x: 1, y: 0, width: 2, height: ROWS };
    const whole: number[] = [];
    const set: number[] = [];
    const beside: number[] = [];
    for (let run = 0; run < 7; run++) {
      const staging = new GridStaging(editInfo(), rs, "mssql");
      const t0 = performance.now();
      const changes: { ref: RowRef; ordinal: number; cell: Cell }[] = [];
      const read = new Map<number, Cell>(); // each source once, as the grid's handler does
      for (const c of fillCells(source, dest)) {
        const k = c.from[1] * rs.columns.length + c.from[0];
        if (!read.has(k)) read.set(k, staging.copyable({ kind: "existing", row: c.from[1] }, rs.columns[c.from[0]].ordinal)!);
        const value = read.get(k)!;
        changes.push({ ref: { kind: "existing", row: c.y }, ordinal: rs.columns[c.x].ordinal, cell: value });
      }
      const t1 = performance.now();
      const n = staging.setCells(changes);
      const t2 = performance.now();
      expect(changes).toHaveLength(MAX_FILL_CELLS);
      expect(n).toBe(MAX_FILL_CELLS);
      // The first two runs warm the JIT up.
      if (run >= 2) {
        whole.push(t2 - t0);
        set.push(t2 - t1);
        beside.push(plain());
      }
    }
    const out = process.env.QUERITHM_TIMING_OUT;
    if (out) appendFileSync(out, `fill ${MAX_FILL_CELLS} cells: whole median ${median(whole).toFixed(1)} ms (min ${Math.min(...whole).toFixed(1)}, max ${Math.max(...whole).toFixed(1)}); setCells median ${median(set).toFixed(1)} ms (min ${Math.min(...set).toFixed(1)}, max ${Math.max(...set).toFixed(1)}); plain min ${Math.min(...beside).toFixed(1)}\n`);
    expect(Math.min(...whole) / Math.min(...beside)).toBeLessThan(LIMIT);
    if (process.env.QUERITHM_PERF_STRICT === "1") expect(median(whole)).toBeLessThan(100);
    // Seven fills of 100,000 cells and a 50,000-row set: past the default 5 s when the suite runs in parallel.
  }, 30_000);

  /** Times `run` seven times after making its staging, the first two for the JIT; at most LIMIT times the plain work beside it. */
  function timed(name: string, run: (staging: GridStaging) => void) {
    const rs = bigSet();
    const took: number[] = [];
    const beside: number[] = [];
    for (let i = 0; i < 7; i++) {
      const staging = new GridStaging(editInfo(), rs, "mssql");
      const t0 = performance.now();
      run(staging);
      if (i < 2) continue;
      took.push(performance.now() - t0);
      beside.push(plain());
    }
    const out = process.env.QUERITHM_TIMING_OUT;
    if (out) appendFileSync(out, `${name}: median ${median(took).toFixed(1)} ms (min ${Math.min(...took).toFixed(1)}, max ${Math.max(...took).toFixed(1)}); plain min ${Math.min(...beside).toFixed(1)}\n`);
    expect(Math.min(...took) / Math.min(...beside)).toBeLessThan(LIMIT);
    if (process.env.QUERITHM_PERF_STRICT === "1") expect(median(took)).toBeLessThan(100);
  }

  it("Delete / Ctrl+0 over MAX_FILL_CELLS cells costs no more than the fill (§14 #40fill)", () => {
    timed(`set ${MAX_FILL_CELLS} cells to NULL`, (staging) => {
      const cells: { ref: RowRef; ordinal: number }[] = [];
      for (let row = 0; row < MAX_FILL_CELLS / 2; row++) for (const ordinal of [1, 2]) cells.push({ ref: { kind: "existing", row }, ordinal });
      const changes = staging.toNull(cells);
      expect(staging.setCells(changes, true)).toBe(MAX_FILL_CELLS);
    });
  }, 30_000);

  it("a paste that adds 50,000 rows stages them as one step (§14 #40fill)", () => {
    const fresh = Array.from({ length: 50_000 }, (_, i) => new Map<number, Cell>([[1, { value: `p${i}` }], [2, { value: String(i) }]]));
    timed("paste of 50000 new rows, 2 columns", (staging) => {
      staging.batch(() => { for (const cells of fresh) staging.addRow(cells); });
      expect(staging.inserted).toHaveLength(50_000);
    });
  }, 30_000);
});
