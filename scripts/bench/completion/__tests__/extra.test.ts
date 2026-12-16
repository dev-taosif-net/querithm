// The history replay and the seeded typos: deterministic, and a typo is one edit away.
// @vitest-environment jsdom
import { describe, expect, it } from "vitest";
import path from "node:path";
import { readCorpus } from "../corpus";
import { scoreExtra, withTypo } from "../extra";
import { plan } from "../measure";

/** Edits (insert, delete, replace, swap of neighbours) between two words, at most 2. */
function edits(a: string, b: string): number {
  if (a === b) return 0;
  let i = 0;
  while (i < a.length && i < b.length && a[i] === b[i]) i++;
  const x = a.slice(i), y = b.slice(i);
  return x.slice(1) === y || x === y.slice(1) || x.slice(1) === y.slice(1) || (x[0] === y[1] && x[1] === y[0] && x.slice(2) === y.slice(2)) ? 1 : 2;
}

describe("the bench's extra measures", () => {
  it("gives every word one typo, never in its first letter, the same one every time", () => {
    const { engines } = readCorpus(path.resolve(__dirname, ".."));
    const words = [...new Set(engines[1].schema.snapshot.objects.flatMap((o) => [o.name, ...(o.columns ?? []).map((c) => c.name)]))].filter((w) => w.length >= 4);
    const kinds = new Set<number>();
    for (const [i, w] of words.entries()) {
      const t = withTypo(w, i);
      expect([edits(t.text, w), t.text[0], withTypo(w, i).text], `${w} ${t.text}`).toEqual([1, w[0], t.text]);
      expect(t.text.slice(0, t.at), w).toBe(w.slice(0, t.at));
      kinds.add(t.text.length - w.length);
    }
    expect(kinds).toEqual(new Set([-1, 0, 1]));
  });

  it("counts history's uses from the queries before, never from the one being typed", () => {
    const { engines } = readCorpus(path.resolve(__dirname, ".."));
    const pg = engines.find((e) => e.file === "pg")!;
    const one = { ...pg, queries: pg.queries.slice(0, 1) };
    const run = (c: typeof pg) => { const p = plan(c); return scoreExtra(c, p.from, { items: [], answers: p.requests.map((r) => [{ length: r.from, items: [] }]), ms: [] }, []); };
    const first = run(one);
    expect(first.used).toEqual(first.unused); // nothing before it
    // The same query again: its own names were used, so they rank at least as high.
    const twice = run({ ...one, queries: [pg.queries[0], { ...pg.queries[0], id: "pg:again" }] });
    expect(twice.used.start.top5).toBeGreaterThan(twice.unused.start.top5);
    expect(twice.used.typed.first).toBeGreaterThanOrEqual(twice.unused.typed.first);
  });
});
