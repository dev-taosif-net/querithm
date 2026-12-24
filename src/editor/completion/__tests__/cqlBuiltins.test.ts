// Tier 1's lists for CQL are the sidecar's: the built-in functions by version (Data/cassandra.json) and the words a type or
// a function needs quotes for (CqlKeywords.cs). Both sides are read here, so neither can change alone.
import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";
import type { ObjectKind } from "../../../ipc/contract";
import { CQL_BUILTINS, CQL_SELECTION_ONLY, cqlBuiltins, hasVectors } from "../cqlBuiltins";
import { quotedAs } from "../keywords";

interface Entry { n: string; k: string; since: string; deprecated?: string; removed?: string; o: { p: string[] }[] }
const bundled: Entry[] = JSON.parse(readFileSync("sidecar/Querithm.Intelligence.Catalog/Data/cassandra.json", "utf8")).functions;
const keywords = readFileSync("sidecar/Querithm.Intelligence.Cassandra/CqlKeywords.cs", "utf8");

describe("the built-in functions", () => {
  it("are the bundled ones, each from its first version until another name takes its place", () => {
    const first = (e: Entry) => [e.deprecated, e.removed].filter((v) => v !== undefined).sort()[0];
    const want = bundled.map((e) => `${e.n}${e.o.every((o) => o.p.length === 0) ? "()" : ""} ${e.since}-${first(e) ?? ""}`).sort();
    const have = CQL_BUILTINS.flatMap((b) => b.names.split(/\s+/).map((n) => `${n} ${b.since}-${b.until ?? ""}`)).sort();
    expect(have).toEqual(want);
  });

  it("go by the server's version; an unknown one is taken for the newest and an older one for 4.0", () => {
    expect(cqlBuiltins("4.0.21")).toContain("toDate");
    expect(cqlBuiltins("4.0.21")).not.toContain("floor");
    expect(cqlBuiltins("4.1")).toContain("floor");
    expect(cqlBuiltins("3.11.19")).toEqual(cqlBuiltins("4.0"));
    for (const v of ["5.0.9", "Apache Cassandra 5.0.9", "5.1", undefined, "", "unknown"]) {
      expect(cqlBuiltins(v), v).toContain("to_date");
      expect(cqlBuiltins(v), v).not.toContain("toDate");
    }
    expect([hasVectors("4.1.12"), hasVectors("Apache Cassandra 5.0.9"), hasVectors(undefined)]).toEqual([false, true, true]);
  });

  it("the ones only a select list holds are among them", () => {
    for (const f of CQL_SELECTION_ONLY) expect(cqlBuiltins("5.0")).toContain(f);
    for (const e of bundled.filter((x) => x.k === "aggregate")) expect(CQL_SELECTION_ONLY.has(e.n), e.n).toBe(true);
  });
});

it.each<[ObjectKind, string]>([["type", "NotTypeNames"], ["func", "NotRoutineNames"]])("the words a %s needs quotes for", (kind, set) => {
  const at = keywords.indexOf(`${set} = Set(`), body = keywords.slice(at, keywords.indexOf(");", at));
  const words = [...body.matchAll(/"([^"]*)"/g)].map((m) => m[1]).join("").trim().split(" ");
  expect(words.length).toBeGreaterThan(5);
  for (const w of words) expect(quotedAs(kind, w, "cql"), w).toBe(true);
  const all = new Set((keywords.match(/[a-z_]+/g) ?? []).filter((w) => !words.includes(w)));
  for (const w of all) expect(quotedAs(kind, w, "cql"), w).toBe(false);
  expect(quotedAs(kind, words[0], "pg")).toBe(false);
  expect(quotedAs("table", words[0], "cql")).toBe(false);
});
