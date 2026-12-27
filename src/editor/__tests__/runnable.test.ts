// What a run would send: code, nothing but comments, or nothing at all (S0 of the two-row top bar plan). Read from each
// engine's lexer tokens, as smartComment reads comments, never a regex over SQL.
import { describe, expect, it } from "vitest";
import { tokenize } from "../completion/lexer";
import { runnableKind } from "../runnable";
import { dialectOf, ENGINE_LIST } from "../../engines";
import type { Engine } from "../../ipc/contract";

type Case = [text: string, kind: "code" | "commentsOnly" | "blank"];

/** Every engine: line and block comments, blank text, and a real statement beside comments. */
const shared: Case[] = [
  ["-- select 1\n-- select 2", "commentsOnly"],
  ["/* select 1;\n   select 2; */", "commentsOnly"],
  ["\t-- a\r\n\r\n  /* b */  \r\n", "commentsOnly"],
  ["/* never closed select 1", "commentsOnly"],
  ["-- select 1;\n;", "commentsOnly"], // a statement terminator alone runs nothing
  ["", "blank"],
  [" \n\t ", "blank"],
  [";", "blank"],
  ["-- the total\nselect 1", "code"],
  ["select 1 /* a */", "code"],
  ["/* a */ select 1 -- b", "code"],
  ["'-- in a string'", "code"],
];

/** Per engine: `#`, `--` without a space, nested block comments, and the hint / executable comments that run as code. */
const byEngine: Record<Engine, Case[]> = {
  cassandra: [
    ["// select 1", "commentsOnly"], // CQL's second line comment
    ["// select 1\r\n-- select 2", "commentsOnly"],
    ["--select 1", "commentsOnly"],
    ["// a\nselect 1", "code"],
    ["select 1 // a", "code"],
    ["'// in a string'", "code"],
    ["$$ // in a string $$", "code"],
    ["# select 1", "code"], // the server refuses it
    ["/* a /* b */ c */", "code"], // CQL's comments do not nest
    ["/*+ no hint comments on Cassandra */", "commentsOnly"],
  ],
  mssql: [
    ["# select 1", "code"], // #temp names: never a comment
    ["--select 1", "commentsOnly"],
    ["/* a /* nested */ still a comment */", "commentsOnly"],
    ["-- x\nGO", "commentsOnly"], // a batch separator alone runs nothing
    ["/*+ no hint comments on SQL Server */", "commentsOnly"],
    ["/*+ x */ select 1", "code"],
  ],
  pg: [
    ["# select 1", "code"], // an operator on PostgreSQL
    ["--select 1", "commentsOnly"],
    ["/* a /* nested */ still a comment */", "commentsOnly"],
    ["/*+ SeqScan(t) */", "code"], // pg_hint_plan
  ],
  cockroachDb: [
    ["# select 1", "code"],
    ["--select 1", "commentsOnly"],
    ["/* a /* nested */ still a comment */", "commentsOnly"],
    ["/*+ no hint comments on CockroachDB */", "commentsOnly"],
  ],
  sqlite: [
    ["# select 1", "code"],
    ["--select 1", "commentsOnly"],
    ["/* a /* b */ c */", "code"], // SQLite's comments do not nest: " c */" is left over
    ["/*+ no hint comments on SQLite */", "commentsOnly"],
  ],
  mySql: [
    ["# select 1", "commentsOnly"],
    ["-- select 1\n# select 2", "commentsOnly"],
    ["--select 1", "code"], // MySQL needs whitespace after --
    ["-- select 1", "commentsOnly"],
    ["--\tselect 1", "commentsOnly"],
    ["--", "commentsOnly"],
    ["/* a /* b */ c */", "code"], // MySQL's comments do not nest
    ["/*+ BKA(t) */", "code"], // optimizer hint
    ["/*!50000 select 1 */", "code"], // version-gated: runs
    ["/*M! select 1 */", "code"], // MariaDB's executable comment
  ],
  tiDb: [
    ["# select 1", "commentsOnly"],
    ["--select 1", "code"],
    ["-- select 1", "commentsOnly"],
    ["/*+ HASH_JOIN(t) */", "code"],
    ["/*T![clustered_index] select 1 */", "code"], // TiDB's executable comment
    ["/*!50000 select 1 */", "code"],
  ],
  oracle: [
    ["# select 1", "code"],
    ["--select 1", "commentsOnly"],
    ["/* a /* b */ c */", "code"], // Oracle's comments do not nest
    ["/*+ FULL(t) */", "code"], // optimizer hint
    ["--+ FULL(t)", "code"], // line hint
    ["-- BEGIN\n--   NULL;\n-- END;\n/", "commentsOnly"], // the / terminator line runs nothing on its own
    ["/* a */\n/\n/", "commentsOnly"],
  ],
  duckDb: [
    ["# select 1", "code"], // #1 is a positional column on DuckDB
    ["--select 1", "commentsOnly"],
    ["/* a /* nested */ still a comment */", "commentsOnly"],
    ["/*+ no hint comments on DuckDB */", "commentsOnly"],
  ],
  clickHouse: [
    ["# select 1", "commentsOnly"],
    ["#! select 1", "commentsOnly"],
    ["--select 1", "commentsOnly"], // ClickHouse needs no space after --
    ["/* a /* nested */ still a comment */", "commentsOnly"],
    ["/*+ no hint comments on ClickHouse */", "commentsOnly"],
    ["select 1 # a note", "code"],
    ["#select 1", "code"], // the server reads # as a comment only before a space or !
    ["-- a\n#", "code"],
  ],
};

describe("runnableKind", () => {
  it("covers every active engine", () => {
    expect(Object.keys(byEngine).sort()).toEqual([...ENGINE_LIST].sort());
  });
  it.each(ENGINE_LIST)("%s", (engine) => {
    const dialect = dialectOf(engine);
    for (const [text, kind] of [...shared, ...byEngine[engine]]) expect(runnableKind(text, dialect), `${engine}: ${JSON.stringify(text)}`).toBe(kind);
  });
  // A look ahead of a run (`cache: false`) reads a long text's first lines before all of it.
  it.each(ENGINE_LIST)("%s: a long selection reads the same with and without the cache, wherever its first lines are cut", (engine) => {
    const dialect = dialectOf(engine);
    const pad = "-- it's a note; delete from t\n".repeat(200);
    const long: Case[] = [
      [pad.repeat(2), "commentsOnly"],
      [`/* it's one "comment"\n${"delete from t; select 'a\n".repeat(600)}*/`, "commentsOnly"],
      [`/* never closed\n${"delete from t;\n".repeat(900)}`, "commentsOnly"],
      [`${pad}select '${"a\n".repeat(6_000)}';`, "code"],
      [`${pad.repeat(2)}select 1`, "code"],
      [`${"\n ;\n".repeat(4_000)}`, "blank"],
      [`${";\n".repeat(6_000)}select 1`, "code"],
      [`select 1;\n${pad.repeat(2)}`, "code"],
      ["x".repeat(20_000), "code"], // no line break to cut at
    ];
    for (const [text, kind] of long) {
      expect(runnableKind(text, dialect, { cache: false }), JSON.stringify(text.slice(0, 40))).toBe(kind);
      expect(runnableKind(text, dialect), JSON.stringify(text.slice(0, 40))).toBe(kind);
    }
  });
  // ARCHITECTURE §14 #3sel: letting go of the mouse over most of a 12,000-line script reads it on the main thread.
  it.each(ENGINE_LIST)("%s: a selection of code is not read to its end", (engine) => {
    const dialect = dialectOf(engine);
    const text = "SELECT o.id, o.total FROM orders o WHERE o.customer = 42 AND o.note <> 'none';\n".repeat(12_000);
    const p95 = (f: () => void) => {
      const xs = Array.from({ length: 20 }, () => { const from = performance.now(); f(); return performance.now() - from; }).sort((a, b) => a - b);
      return { least: xs[0], p95: xs[18] };
    };
    const read = p95(() => runnableKind(text, dialect, { cache: false }));
    const from = performance.now();
    tokenize(text, dialect);
    const all = performance.now() - from;
    // Measured against a read of all of it, so other processes do not decide the test; the budget itself on a quiet machine.
    expect(read.least).toBeLessThan(all / 10);
    if (process.env.QUERITHM_PERF_STRICT === "1") expect(read.p95).toBeLessThan(5);
  });
  it("reads the shared token stream: the editor's text is lexed once, not again for the check", async () => {
    const { getStream, clearTokenCache, tokenCacheSize } = await import("../completion/lexer");
    clearTokenCache();
    const text = "-- note\n".repeat(20_000) + "select 1";
    const stream = getStream(text, "tsql");
    expect(runnableKind(text, "tsql")).toBe("code");
    expect(tokenCacheSize()).toBe(1);
    expect(getStream(text, "tsql")).toBe(stream);
    expect(runnableKind("-- note\n".repeat(20_000), "tsql")).toBe("commentsOnly");
  });
});
