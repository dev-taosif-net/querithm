// What a column of another table does to the query it is added to (completion Phase 2 slice 4), as whole queries: every row
// offered for the shapes below goes into one committed file, which the sidecar's AddedJoinsTests runs before and after on
// SQLite and DuckDB with seeded data (the same rows, the same values, the same order). This test owns the file: where the
// texts change it fails, and `UPDATE_ADDED_JOINS=1` writes them, for the .NET test to judge.
import { existsSync, readFileSync, writeFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";
import { complete } from "../complete";
import { at } from "./fixture";
import { accepted, DUCKDB, index, KEYS, shapes, SQLITE, TABLES, WORDS } from "./fixtures/addedJoins";

const FILE = fileURLToPath(new URL("../../../../sidecar/Querithm.Tests/FileEngines/added-joins.json", import.meta.url));

interface Case { engine: "sqlite" | "duckDb"; query: string; after: string[] }
function cases(): Case[] {
  const out: Case[] = [];
  for (const [engine, own] of [["sqlite", SQLITE], ["duckDb", DUCKDB]] as const) {
    const idx = index(engine);
    for (const [table, word] of WORDS) for (const { shape, options } of shapes(engine, own, table === "orders", "WITH RECURSIVE")) {
      const { text, offset } = at(shape.replace(/\bT\b/g, table).replace("#", `${word}|`));
      const rows = complete({ text, offset, dialect: engine, schema: idx, ...options }).items.filter((i) => i.adds);
      out.push({ engine, query: shape.replace(/\bT\b/g, table), after: rows.map((i) => accepted(text, offset - word.length, offset, i)) });
    }
  }
  return out;
}

describe("queries a column of another table is added to", () => {
  const all = cases();
  it("are the ones the sidecar runs on SQLite and DuckDB", () => {
    const text = `{"tables":${JSON.stringify(TABLES)},\n"keys":${JSON.stringify(KEYS)},\n"cases":[\n${all.map((c) => JSON.stringify(c)).join(",\n")}\n]}\n`;
    if (process.env.UPDATE_ADDED_JOINS) writeFileSync(FILE, text);
    expect(existsSync(FILE) && readFileSync(FILE, "utf8").replace(/\r\n/g, "\n") === text, "run `UPDATE_ADDED_JOINS=1 pnpm vitest run addedJoins`, then the .NET test AddedJoins").toBe(true);
  });
  it("are offered a row where the whole query is understood, and where no name of it is a column of the new table", () => {
    for (const engine of ["sqlite", "duckDb"] as const) {
      const of = (query: string) => all.find((c) => c.engine === engine && c.query === query)!.after.length;
      for (const q of ["SELECT id, # FROM orders WHERE total > 10", "SELECT total, COUNT(*), MAX(#) FROM orders GROUP BY total", "SELECT id, ROW_NUMBER() OVER (PARTITION BY total ORDER BY id), # FROM orders", "SELECT id, # FROM orders ORDER BY total, id LIMIT 3 OFFSET 1", "SELECT *, # FROM orders"]) expect(of(q), q).toBeGreaterThan(0);
      for (const q of ["SELECT id, # FROM orders WHERE id IN (SELECT id FROM tags)", "SELECT id AS total, # FROM orders ORDER BY total + 1, orders.id", "SELECT rowid, id, # FROM orders"]) expect(of(q), q).toBe(0);
    }
  });
});
