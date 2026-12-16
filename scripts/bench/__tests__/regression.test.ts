// The benchmark's regression rule (scripts/bench/regression.mjs, ARCHITECTURE §14).
import { describe, expect, it } from "vitest";
// @ts-expect-error -- a plain .mjs script without type declarations.
import { findRegressions } from "../regression.mjs";
// @ts-expect-error -- as above.
import { baselineOf, benchHash, compareHoldout, compareWithBaseline, holdoutOf, readBaseline, readHoldoutFile } from "../completion/baseline.mjs";

const here = { cpu: "A", cores: 8 };
const ms = (value: number, target = 100) => ({ metric: "m", unit: "ms", target, value });
const ids = (results: object, ...earlier: object[]) => findRegressions(results, here, earlier).map((r: { id: string }) => r.id);

describe("findRegressions (times)", () => {
  it("holds a time against the latest run on the same hardware, over 20 % and over half its target", () => {
    const run = (value: number, cpu = "A") => ({ cpu, cores: 8, results: { 1: ms(value) } });
    expect(ids({ 1: ms(61) }, run(50))).toEqual(["1"]);
    expect(ids({ 1: ms(60) }, run(50))).toEqual([]);
    expect(ids({ 1: ms(49) }, run(10))).toEqual([]); // under half the target: noise
    expect(ids({ 1: ms(90) }, run(50, "B"))).toEqual([]);
    expect(ids({ 1: ms(61) }, run(50), run(60))).toEqual([]); // the latest one
    expect(ids({ 1: ms(61) }, run(50), { ...here, results: { 2: ms(1) } })).toEqual(["1"]); // a partial run hides nothing
  });

  it("leaves out metrics without a value", () => {
    expect(ids({ 1: { ...ms(1), value: null }, appLaunchToSampleMs: 5 }, { ...here, results: { 1: ms(1), appLaunchToSampleMs: 1 } })).toEqual([]);
  });
});

describe("the completion baseline", () => {
  const metric = (value: number, parts: Record<string, number>, rule: "share" | "count" | "perThousand" = "share") => ({ metric: "m", unit: "%", target: 0, value, exact: rule, parts });
  const hash = { corpus: "c", scorer: "s" };
  const baseline = baselineOf({ a: metric(86, { pg: 90, tidb: 80 }), n: metric(5, { pg: 5, tidb: 0 }, "count"), 4: ms(3) }, hash);
  const worse = (results: object) => compareWithBaseline(results, baseline, hash).worse.map((r: { id: string }) => r.id);

  it("keeps the exact metrics per engine, and no time", () => {
    expect(baseline).toEqual({ ...hash, metrics: { a: { value: 86, parts: { pg: 90, tidb: 80 } }, n: { value: 5, parts: { pg: 5, tidb: 0 } } } });
  });

  it("lets a share of misses grow by half a point, and by one and a half on one engine", () => {
    expect(worse({ a: metric(86.5, { pg: 91.5, tidb: 80 }) })).toEqual([]);
    expect(worse({ a: metric(86.6, { pg: 90, tidb: 80 }) })).toEqual(["a"]);
    expect(worse({ a: metric(86, { pg: 91.6, tidb: 78 }) })).toEqual(["a pg"]);
    expect(worse({ a: metric(100, { pg: 100, tidb: 100 }) })).toEqual(["a", "a pg", "a tidb"]);
  });

  it("lets no count of wrong insertions grow", () => {
    expect(worse({ n: metric(5, { pg: 4, tidb: 1 }, "count") })).toEqual(["n tidb"]);
    expect(worse({ n: metric(6, { pg: 6, tidb: 0 }, "count") })).toEqual(["n", "n pg"]);
    expect(worse({ n: metric(0, { pg: 0, tidb: 0 }, "count") })).toEqual([]);
  });

  it("lets requests per 1,000 characters grow by five, and by fifteen on one engine", () => {
    const r = (value: number, pg: number) => metric(value, { pg }, "perThousand");
    const held = (value: number, pg: number) => compareWithBaseline({ r: r(value, pg) }, baselineOf({ r: r(165, 160) }, hash), hash).worse.map((x: { id: string }) => x.id);
    expect([held(170, 175), held(171, 176)]).toEqual([[], ["r", "r pg"]]);
  });

  it("names what got worse within the tolerance too, so it is not taken over unseen", () => {
    const c = compareWithBaseline({ a: metric(86.2, { pg: 91, tidb: 79 }), n: metric(5, { pg: 5, tidb: 0 }, "count") }, baseline, hash);
    const names = (l: { id: string }[]) => l.map((r) => r.id);
    expect([names(c.worse), names(c.slipped), names(c.better)]).toEqual([[], ["a", "a pg"], ["a tidb"]]);
    expect(c.slipped[0]).toMatchObject({ from: 86, to: 86.2 });
    // Against another scorer the differences are still listed, as no regression.
    const other = compareWithBaseline({ a: metric(90, { pg: 90.5, tidb: 80 }) }, baseline, { ...hash, scorer: "other" });
    expect([other.compared, names(other.worse), names(other.slipped)]).toEqual([false, ["a"], ["a pg"]]);
  });

  it("holds nothing to a missing baseline, or one of another corpus or scorer, and says so", () => {
    const run = { a: metric(100, {}) };
    expect(compareWithBaseline(run, null, hash)).toMatchObject({ compared: false, why: expect.stringMatching(/no baseline/) });
    expect(compareWithBaseline(run, baseline, { ...hash, corpus: "other" })).toMatchObject({ compared: false, why: expect.stringMatching(/corpus/) });
    expect(compareWithBaseline(run, baseline, { ...hash, scorer: "other" })).toMatchObject({ compared: false, why: expect.stringMatching(/scorer/) });
  });

  it("is committed for the committed corpus and scorer (else: pnpm bench -- --completion --update-baseline)", () => {
    const { corpus, scorer } = readBaseline();
    expect({ corpus, scorer }).toEqual(benchHash());
    const holdout = readHoldoutFile();
    expect({ corpus: holdout.corpus, scorer: holdout.scorer }).toEqual(benchHash());
  });
});

describe("the hold-out set's file", () => {
  const hash = { corpus: "c", scorer: "s" };
  const run = (missing: Record<string, number>) => ({ pg: { statements: 2, words: 9, missing, where: Object.fromEntries(Object.keys(missing).map((k) => [k, `at ${k}`])) } });
  const file = holdoutOf(run({ "common#1:2": 3, "common#1:7e": 1, "pg#4:1": 2 }), hash);
  const lost = (missing: Record<string, number>) => compareHoldout(run(missing), file, hash).lost.map((l: { id: string }) => l.id);

  it("keeps the words some list lacks, a statement a line", () => {
    expect(file).toEqual({ ...hash, engines: { pg: { "common#1": "2:3 7e:1", "pg#4": "1:2" } } });
  });

  it("names every word lost, also when as many were gained", () => {
    expect(lost({ "common#1:2": 3, "common#1:7e": 1, "pg#4:1": 2 })).toEqual([]);
    expect(lost({ "pg#4:1": 2 })).toEqual([]);
    expect(lost({ "common#1:3": 1 })).toEqual(["common#1:3"]); // three words found, one lost
    expect(lost({ "common#1:2": 4 })).toEqual(["common#1:2"]); // at one more of its lengths
    expect(compareHoldout(run({ "common#1:3": 1 }), file, hash)).toMatchObject({ compared: true, found: 3, lost: [{ engine: "pg", where: "at common#1:3" }] });
  });

  it("compares nothing without a file of the same corpus and scorer", () => {
    expect(compareHoldout(run({ a: 1 }), null, hash)).toMatchObject({ compared: false, lost: [] });
    expect(compareHoldout(run({ a: 1 }), file, { ...hash, scorer: "other" })).toMatchObject({ compared: false, lost: [] });
  });
});
