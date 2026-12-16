// Every column completion offers in a nested statement means, to the server, the table it came from; every column that can
// be named is offered; and tier 2 offers the same texts, so no column is two rows (fixtures/nestedNames.ts).
import { readFileSync, writeFileSync } from "node:fs";
import path from "node:path";
import { describe, expect, it } from "vitest";
import { complete } from "../complete";
import { buildSchemaIndex } from "../schemaIndex";
import type { SchemaIndex } from "../types";
import { dialectOfNested, NESTED_ENGINES, nestedCase, nestedFile, nestedSnapshots, type NestedCase, type NestedEngine } from "./fixtures/nestedNames";

function index(engine: NestedEngine): SchemaIndex {
  const d = dialectOfNested(engine);
  const all = new Map(nestedSnapshots(d).map((s) => [s.database, buildSchemaIndex(s, d, ["shop", "crm"], "APP")]));
  for (const i of all.values()) i.otherDatabase = (db) => all.get(db);
  return all.get("shop")!;
}

/** What is wrong with the columns offered (text → type), one line each. */
function problems(c: NestedCase, offered: Map<string, string>): string[] {
  const out: string[] = [];
  const meant = new Map([...Object.entries(c.means), ...Object.entries(c.also ?? {})].flatMap(([type, texts]) => texts.map((t) => [t, type] as const)));
  for (const [text, type] of offered) if (meant.get(text) !== type) out.push(`${text} is offered for ${type}, and means ${meant.get(text) ?? "nothing, or either of two"}`);
  for (const texts of Object.values(c.means)) {
    const columns = new Map<string, string[]>();
    for (const t of texts) { const c = t.slice(t.lastIndexOf(".") + 1); columns.set(c, [...(columns.get(c) ?? []), t]); }
    for (const group of columns.values()) if (group.some((t) => t.includes(".")) && !group.some((t) => offered.has(t))) out.push(`no ${group.join(" / ")}`);
  }
  return out;
}

/** The columns tier 1 offers (text → type). A CTE's has none: its detail is `CTE column`, or where it comes from (`o: orders`). */
function columns(engine: NestedEngine, c: NestedCase, idx: SchemaIndex): Map<string, string> {
  const offset = c.sql.indexOf("|"), text = c.sql.replace("|", "");
  const items = complete({ text, offset, dialect: dialectOfNested(engine), schema: idx }).items.filter((i) => i.kind === "column");
  return new Map(items.map((i) => [i.insertText ?? i.label, i.detail === "CTE column" || i.detail!.split(" ")[0].endsWith(":") ? "CTE" : i.detail!.split(" ")[0]]));
}

/** What the columns are qualified with ("" for none): tier 2 has to write the same, or a column is two rows. */
const qualifiers = (texts: Iterable<string>): string[] => [...new Set([...texts].map((t) => t.slice(0, Math.max(0, t.lastIndexOf(".")))))].sort();

const FILE = path.resolve(__dirname, "fixtures/nestedNames.json");

describe("names in nested statements", () => {
  it.each(NESTED_ENGINES)("%s: 400 random statements", (engine) => {
    const idx = index(engine);
    const failures: string[] = [];
    for (let seed = 1; seed <= 400; seed++) {
      const c = nestedCase(engine, seed);
      const p = problems(c, columns(engine, c, idx));
      if (p.length) failures.push(`${c.id}: ${c.sql}\n    ${p.slice(0, 4).join("\n    ")}`);
    }
    expect(failures.length, `${failures.length} of 400:\n${failures.slice(0, 6).join("\n")}`).toBe(0);
  });

  it("the sidecar's cases are up to date (QUERITHM_WRITE_FIXTURES=1 writes them)", () => {
    const { engines, about } = nestedFile();
    // One case a line: a change shows as the cases it is about.
    const text = `{"about": ${JSON.stringify(about)},\n"engines": [\n${engines.map((e) => `{"engine": ${JSON.stringify(e.engine)}, "snapshots": ${JSON.stringify(e.snapshots)},\n"cases": [\n${e.cases.map((c) => JSON.stringify({ ...c, qualifiers: qualifiers(columns(e.engine, c, index(e.engine)).keys()) })).join(",\n")}]}`).join(",\n")}]}\n`;
    if (process.env.QUERITHM_WRITE_FIXTURES === "1") writeFileSync(FILE, text);
    expect(readFileSync(FILE, "utf8").replace(/\r\n/g, "\n") === text, "run QUERITHM_WRITE_FIXTURES=1 pnpm exec vitest run nestedNames and commit the file").toBe(true);
  });
});
