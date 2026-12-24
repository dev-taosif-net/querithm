// The benchmark's data files are valid: every name in every query exists in its schema.
import { describe, expect, it } from "vitest";
import path from "node:path";
import { readCorpus } from "../corpus";
import { readStatement } from "../statement";

const { engines } = readCorpus(path.resolve(__dirname, ".."));

describe("completion benchmark corpus", () => {
  it("has the ten engines, a schema of 60 to 150 tables and at least 25 queries each", () => {
    expect(engines.map((e) => e.schema.engine).sort()).toEqual(["cassandra", "clickHouse", "cockroachDb", "duckDb", "mssql", "mySql", "oracle", "pg", "sqlite", "tiDb"]);
    for (const e of engines) {
      const tables = e.schema.snapshot.objects.filter((o) => o.kind === "table").length;
      expect(tables, e.file).toBeGreaterThanOrEqual(60);
      expect(tables, e.file).toBeLessThanOrEqual(150);
      expect(e.queries.length, e.file).toBeGreaterThanOrEqual(25);
      expect(new Set(e.queries.map((q) => q.sql)).size, e.file).toBe(e.queries.length);
    }
  });

  for (const e of engines) {
    it(`${e.file}: every name in every query exists in its schema`, () => {
      const bad = e.queries.flatMap((q) => readStatement(q.sql, e.dialect, e.schema).errors.map((x) => `${q.id} ${q.title}: ${x}`));
      expect(bad).toEqual([]);
    });
  }
});
