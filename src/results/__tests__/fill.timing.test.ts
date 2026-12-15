// §14 #40fill: the fill handle's largest fill (MAX_FILL_CELLS) stages synchronously on the UI thread: the source values
// (`copyable`), then one `setCells` with its lock checks, validation and undo snapshot. This times that work in Node.
// QUERITHM_TIMING_OUT=<file> writes the numbers there (Vitest swallows console output here).
import { appendFileSync } from "node:fs";
import { describe, expect, it } from "vitest";
import { Int32, Utf8 } from "apache-arrow";
import { ArrowResultSet } from "../model";
import { GridStaging, type Cell, type RowRef } from "../staging";
import { fillCells, MAX_FILL_CELLS } from "../fill";
import { editInfo, makeBatch } from "./fixtures";

const ROWS = MAX_FILL_CELLS / 2 + 1;
/** Upper bound for the test: 10 × the §14 target (100 ms), so a loaded machine does not fail it but an order-of-magnitude regression does. */
const CEILING_MS = 1_000;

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
  it("one fill of MAX_FILL_CELLS stages in one setCells, within the ceiling (the §14 target is 100 ms)", () => {
    const rs = bigSet();
    // Row 0's name and qty dragged down over every other row: 2 × (ROWS - 1) = MAX_FILL_CELLS cells.
    const source = { x: 1, y: 0, width: 2, height: 1 };
    const dest = { x: 1, y: 0, width: 2, height: ROWS };
    const whole: number[] = [];
    const set: number[] = [];
    for (let run = 0; run < 7; run++) {
      const staging = new GridStaging(editInfo(), rs, "mssql");
      const t0 = performance.now();
      const changes: { ref: RowRef; ordinal: number; cell: Cell }[] = [];
      for (const c of fillCells(source, dest)) {
        const value = staging.copyable({ kind: "existing", row: c.from[1] }, rs.columns[c.from[0]].ordinal)!;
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
      }
    }
    const out = process.env.QUERITHM_TIMING_OUT;
    if (out) appendFileSync(out, `fill ${MAX_FILL_CELLS} cells: whole median ${median(whole).toFixed(1)} ms (min ${Math.min(...whole).toFixed(1)}, max ${Math.max(...whole).toFixed(1)}); setCells median ${median(set).toFixed(1)} ms (min ${Math.min(...set).toFixed(1)}, max ${Math.max(...set).toFixed(1)})\n`);
    expect(median(whole)).toBeLessThan(CEILING_MS);
    // Seven fills of 100,000 cells and a 50,000-row set: past the default 5 s when the suite runs in parallel.
  }, 30_000);
});
