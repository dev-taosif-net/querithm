// Every single-column foreign key of the corpus' schemas, from both ends, on every engine: after `a.x = ` the other end
// comes first (review 2026-12-16: a member of a composite key was taken for a table's own key, and `ON i.order_id = o.|`
// listed `id` eighth).
import { describe, expect, it } from "vitest";
import path from "node:path";
import { readCorpus } from "../corpus";
import { ask, listAt, replayEngine } from "../replay";

describe("the other end of a foreign key", () => {
  // Cassandra has neither foreign keys nor joins.
  for (const e of readCorpus(path.resolve(__dirname, "..")).engines.filter((x) => x.dialect !== "cql")) {
    it(`${e.schema.engine}: comes first`, () => {
      const engine = replayEngine(e), { objects, fks } = e.schema.snapshot;
      const byId = new Map(objects.map((o) => [o.id, o]));
      const key = (id: number, name?: string | null) => name || byId.get(id)!.columns!.find((c) => c.pk)!.name;
      const single = fks.filter((fk) => fk.columns.length === 1 && fk.parent !== fk.referenced);
      const name = (id: number) => { const o = byId.get(id)!; return `${o.schema}.${o.name}`; };
      const wrong: string[] = [];
      let places = 0;
      for (const fk of single) {
        const [c, p] = [name(fk.parent), name(fk.referenced)], x = fk.columns[0].parent, y = key(fk.referenced, fk.columns[0].referenced);
        // Two columns of one table that refer to the same key are as good as each other.
        const same = single.filter((f) => f.parent === fk.parent && f.referenced === fk.referenced && key(f.referenced, f.columns[0].referenced) === y).length;
        const at = (head: string, want: string, upTo: number) => {
          const a = ask(engine, { head, typed: "", tail: "" });
          if (!a.open) return;
          places++;
          const rows = listAt(engine, a, undefined).map((r) => r.label.toLowerCase()), i = rows.indexOf(want.toLowerCase());
          if (i < 0 || i >= upTo) wrong.push(`${head}| ${want} is ${i + 1}: ${rows.slice(0, 3).join(", ")}`);
        };
        at(`SELECT * FROM ${p} p JOIN ${c} c ON p.${y} = c.`, x, same);
        at(`SELECT * FROM ${c} c JOIN ${p} p ON c.${x} = p.`, y, 1);
        at(`SELECT * FROM ${p} p JOIN ${c} c ON p.${y} = `, `c.${x}`, same);
        at(`SELECT * FROM ${c} c JOIN ${p} p ON c.${x} = `, `p.${y}`, 1);
        at(`SELECT * FROM ${p} p WHERE EXISTS (SELECT 1 FROM ${c} c WHERE c.${x} = `, `p.${y}`, 1);
        at(`SELECT * FROM ${p} p WHERE EXISTS (SELECT 1 FROM ${c} c WHERE p.${y} = c.`, x, same);
      }
      // ClickHouse has no foreign keys; what names say there: ranking.test.ts.
      if (e.dialect !== "clickHouse") expect(single.length).toBeGreaterThan(50);
      expect(places).toBe(single.length * 6);
      expect(wrong).toEqual([]);
    });
  }
});
