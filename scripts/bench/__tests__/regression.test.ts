// The benchmark's regression rule (scripts/bench/regression.mjs, ARCHITECTURE §14).
import { describe, expect, it } from "vitest";
// @ts-expect-error -- a plain .mjs script without type declarations.
import { findRegressions } from "../regression.mjs";

const here = { cpu: "A", cores: 8 };
const ms = (value: number, target = 100) => ({ metric: "m", unit: "ms", target, value });
const share = (value: number, corpus = "c1", parts: Record<string, number> = {}) => ({ metric: "s", unit: "%", target: 0, value, exact: true, corpus, parts });
const ids = (results: object, ...earlier: object[]) => findRegressions(results, here, earlier).map((r: { id: string }) => r.id);

describe("findRegressions", () => {
  it("holds a time against the latest run on the same hardware, over 20 % and over half its target", () => {
    const run = (value: number, cpu = "A") => ({ cpu, cores: 8, results: { 1: ms(value) } });
    expect(ids({ 1: ms(61) }, run(50))).toEqual(["1"]);
    expect(ids({ 1: ms(60) }, run(50))).toEqual([]);
    expect(ids({ 1: ms(49) }, run(10))).toEqual([]); // under half the target: noise
    expect(ids({ 1: ms(90) }, run(50, "B"))).toEqual([]);
    expect(ids({ 1: ms(61) }, run(50), run(60))).toEqual([]); // the latest one
    expect(ids({ 1: ms(61) }, run(50), { ...here, results: { 2: ms(1) } })).toEqual(["1"]); // a partial run hides nothing
  });

  it("holds an exact share of misses against the same corpus on any machine, part by part", () => {
    const run = (r: object, cpu = "B") => ({ cpu, cores: 2, results: { s: r } });
    expect(ids({ s: share(12.1) }, run(share(10)))).toEqual(["s"]);
    expect(ids({ s: share(12) }, run(share(10)))).toEqual([]);
    expect(ids({ s: share(99, "c2") }, run(share(10)))).toEqual([]); // another corpus is no comparison
    expect(ids({ s: share(10, "c1", { pg: 13, tidb: 5 }) }, run(share(10, "c1", { pg: 10, tidb: 9 })))).toEqual(["s pg"]);
  });

  it("fails any growth from nothing", () => {
    const run = { cpu: "B", cores: 2, results: { s: share(0, "c1", { pg: 0 }) } };
    expect(ids({ s: share(1, "c1", { pg: 1 }) }, run)).toEqual(["s", "s pg"]);
    expect(ids({ s: share(0, "c1", { pg: 0 }) }, run)).toEqual([]);
  });

  it("leaves out metrics without a value", () => {
    expect(ids({ 1: { ...ms(1), value: null }, appLaunchToSampleMs: 5 }, { ...here, results: { 1: ms(1), appLaunchToSampleMs: 1 } })).toEqual([]);
  });
});
