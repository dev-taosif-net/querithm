// Tier-1 regressions from the completion audit of 2026-11-25, every engine.
// Each case returned no columns (or the wrong statement) before its fix; the "still" cases pin what the fixes keep.
import { describe, expect, it } from "vitest";
import type { Dialect, SchemaSnapshot, SnapColumn, SnapObject } from "../../../ipc/contract";
import { buildSchemaIndex } from "../schemaIndex";
import { complete } from "../complete";
import { scan } from "../scanner";
import type { SchemaIndex, Tier1Item } from "../types";

const ENGINES = ["tsql", "pg", "mySql", "sqlite", "duckDb", "oracle"] as const satisfies readonly Dialect[];
type Engine = (typeof ENGINES)[number];
const DEFAULT_SCHEMA: Record<Engine, string> = { tsql: "dbo", pg: "public", mySql: "shop", sqlite: "main", duckDb: "main", oracle: "APP" };
const N = (d: Engine, name: string) => (d === "oracle" ? name.toUpperCase() : name);
const col = (name: string, ordinal: number): SnapColumn => ({ name, type: "int", nullable: true, identity: false, computed: false, pk: ordinal === 1, ordinal });

function indexFor(d: Engine): SchemaIndex {
  const s = DEFAULT_SCHEMA[d];
  const objects: SnapObject[] = [
    // Columns named like statement verbs of some dialect: COMMENT (pg, DuckDB, Oracle), OPEN / CLOSE (pg, MySQL, T-SQL, Oracle).
    { id: 1, schema: s, name: N(d, "posts"), kind: "table", columns: ["id", "comment", "open", "title"].map((c, k) => col(N(d, c), k + 1)) },
    { id: 2, schema: s, name: N(d, "orders"), kind: "table", columns: ["order_id", "customer_id", "total", "status"].map((c, k) => col(N(d, c), k + 1)) },
  ];
  const snap: SchemaSnapshot = { profileId: "p", database: d === "mySql" ? "shop" : "app", status: "fresh", objects, fks: [] };
  return buildSchemaIndex(snap, d, d === "mySql" ? ["shop"] : ["app"]);
}
const IDX = Object.fromEntries(ENGINES.map((d) => [d, indexFor(d)])) as Record<Engine, SchemaIndex>;

function run(sql: string, d: Engine): Tier1Item[] {
  const i = sql.indexOf("|");
  return complete({ text: sql.slice(0, i) + sql.slice(i + 1), offset: i, dialect: d, schema: IDX[d] }).items;
}
const has = (items: Tier1Item[], label: string) => items.some((i) => i.label === label);
const labels = (items: Tier1Item[]) => items.map((i) => i.label).slice(0, 30).join(", ");

describe("H6: a name spelled like a statement verb never splits the statement", () => {
  for (const d of ENGINES) {
    const p = (c: string) => `p.${N(d, c)}`;
    it(`${d}: a qualified verb-named column keeps the WHERE`, () => {
      const items = run("SELECT * FROM posts p WHERE p.comment LIKE 'x' AND p.open = 1 AND |", d);
      expect(has(items, p("title")), labels(items)).toBe(true);
    });
    it(`${d}: a verb-named column in the select list keeps the FROM after it`, () => {
      const items = run("SELECT p.comment, | FROM posts p", d);
      expect(has(items, p("title")), labels(items)).toBe(true);
      const bare = run("SELECT comment, | FROM posts", d);
      expect(has(bare, N(d, "title")), labels(bare)).toBe(true);
    });
    it(`${d}: a verb-named column after SET or an operator is a column`, () => {
      const set = run("UPDATE posts SET comment = 'x', | WHERE id = 1", d);
      expect(has(set, N(d, "title")), labels(set)).toBe(true);
      const cmp = run("SELECT * FROM posts p WHERE p.id = open AND |", d);
      expect(has(cmp, p("title")), labels(cmp)).toBe(true);
    });
  }
  it("mySql: ORDER BY … DESC, | stays in the ORDER BY", () => {
    const items = run("SELECT * FROM orders o ORDER BY o.total DESC, |", "mySql");
    expect(has(items, "o.status"), labels(items)).toBe(true);
  });
  for (const [d, fn] of [["mySql", "REPLACE"], ["mySql", "IF"], ["mySql", "TRUNCATE"], ["mySql", "INSERT"], ["mySql", "REPEAT"], ["sqlite", "REPLACE"]] as const) {
    it(`${d}: ${fn}( is a function call, its arguments see the FROM`, () => {
      const items = run(`SELECT ${fn}(|, 1) FROM orders`, d);
      expect(has(items, "total"), labels(items)).toBe(true);
    });
  }
  it("pg: CALL refresh( is the routine's argument list, not a REFRESH statement", () => {
    const sql = "CALL refresh(";
    expect(scan(sql, sql.length, "pg").clause).toBe("execArgs");
  });
  it("still: a statement after an unfinished qualified name on the next line starts there", () => {
    const sql = "SELECT a.\nUPDATE ";
    expect(scan(sql, sql.length, "tsql").clause).toBe("update");
  });
  it("still: T-SQL SET NOCOUNT ON then SELECT on the next line are two statements", () => {
    const sql = "CREATE PROCEDURE p AS\nBEGIN\n  SET NOCOUNT ON\n  SELECT * FROM posts WHERE ";
    expect(scan(sql, sql.length, "tsql").clause).toBe("where");
  });
  it("still: MySQL IF ( … ) THEN inside a stored program starts a statement", () => {
    const sql = "CREATE PROCEDURE p() BEGIN IF (1 = 1) THEN UPDATE ";
    expect(scan(sql, sql.length, "mySql").clause).toBe("update");
  });
});

describe("H7: columns the statement itself names are inserted as written there", () => {
  const ins = (items: Tier1Item[], label: string) => { const i = items.find((x) => x.label === label); return i?.insertText ?? i?.label; };
  it("oracle: a CTE's unquoted columns are not re-quoted (ORA-00904)", () => {
    const items = run("WITH x AS (SELECT id, title FROM posts) SELECT | FROM x", "oracle");
    expect(ins(items, "id"), labels(items)).toBe("id");
    expect(ins(items, "title")).toBe("title");
  });
  it("pg: a derived table's mixed-case unquoted column is inserted bare (it folds like the column)", () => {
    const items = run("SELECT | FROM (SELECT CustomerId FROM orders) d", "pg");
    expect(ins(items, "d.CustomerId"), labels(items)).toBe("d.CustomerId");
  });
  it("pg / oracle: a column written quoted stays quoted, exactly", () => {
    const pg = run('SELECT | FROM (SELECT 1 AS "MixedCase") d', "pg");
    expect(ins(pg, "d.MixedCase"), labels(pg)).toBe('d."MixedCase"');
    const ora = run('WITH x AS (SELECT 1 AS "lower" FROM dual) SELECT | FROM x', "oracle");
    expect(ins(ora, "lower"), labels(ora)).toBe('"lower"');
    const list = run('WITH x ("Total", n) AS (SELECT 1, 2 FROM dual) SELECT | FROM x', "oracle");
    expect(ins(list, "Total")).toBe('"Total"');
    expect(ins(list, "n")).toBe("n");
  });
  it("pg: a reserved word used as a select-list label is quoted", () => {
    const items = run("WITH x AS (SELECT 1 AS order) SELECT | FROM x", "pg");
    expect(ins(items, "order"), labels(items)).toBe('"order"');
  });
  it("still: catalog columns follow the catalog rules on every engine", () => {
    for (const d of ENGINES) {
      const items = run("SELECT | FROM posts", d);
      expect(ins(items, N(d, "title")), `${d}: ${labels(items)}`).toBe(N(d, "title"));
    }
  });
});

describe("M18: niladic built-ins are inserted without parentheses", () => {
  const ins = (items: Tier1Item[], label: string) => { const i = items.find((x) => x.label === label); return i?.insertText ?? i?.label; };
  for (const [d, fn] of [["oracle", "SYSDATE"], ["oracle", "SYSTIMESTAMP"], ["oracle", "CURRENT_DATE"], ["pg", "current_date"], ["pg", "current_timestamp"], ["duckDb", "current_date"]] as const) {
    it(`${d}: ${fn} has no ()`, () => expect(ins(run("SELECT | FROM orders", d), fn)).toBe(fn));
  }
  it("still: functions that take arguments keep their () snippet, MySQL's SYSDATE() too", () => {
    expect(ins(run("SELECT | FROM orders", "pg"), "now")).toBe("now($0)");
    expect(ins(run("SELECT | FROM orders", "mySql"), "SYSDATE")).toBe("SYSDATE($0)");
    expect(ins(run("SELECT | FROM orders", "oracle"), "TO_CHAR")).toBe("TO_CHAR($0)");
  });
});

describe("H6 still: a select list's star is no operator", () => {
  it("SELECT * then a statement on the next line are two statements", () => {
    const sql = "SELECT *\nUPDATE ";
    expect(scan(sql, sql.length, "tsql").clause).toBe("update");
  });
  it("a multiplication's right side is an operand", () => {
    const items = run("SELECT p.id * open, | FROM posts p", "pg");
    expect(has(items, "p.title"), labels(items)).toBe(true);
  });
});

describe("Oracle: a table over a database link is not the local table (audit low item)", () => {
  // Before: `emp@remote` stopped the reference at `@`, so ORDERS resolved locally and the alias `o` was lost.
  it("the remote table's alias offers no local columns", () => {
    const items = run("SELECT o.| FROM orders@remote o", "oracle");
    expect(has(items, "ORDER_ID"), labels(items)).toBe(false);
    expect(has(items, "TOTAL"), labels(items)).toBe(false);
  });
  it("a link with a domain, and an unqualified list beside a local table", () => {
    expect(has(run("SELECT o.| FROM app.orders@remote.example.com o", "oracle"), "ORDER_ID")).toBe(false);
    const items = run("SELECT | FROM orders@remote o, posts p", "oracle");
    expect(has(items, "p.TITLE") || has(items, "TITLE"), labels(items)).toBe(true);
    expect(has(items, "o.ORDER_ID") || has(items, "ORDER_ID"), labels(items)).toBe(false);
  });
  it("still: the local table resolves", () => {
    expect(has(run("SELECT o.| FROM orders o", "oracle"), "ORDER_ID")).toBe(true);
  });
  // OPEN-ITEMS 2026-12-08: two places still read `emp@remote` as the local table.
  it("INSERT INTO a remote table lists no local column, and neither does the column picker", async () => {
    for (const sql of ["INSERT INTO orders@remote (|", "INSERT INTO app.orders@remote.example.com (|", "INSERT INTO orders@remote (order_id, |"]) {
      const items = run(sql, "oracle");
      expect(has(items, "TOTAL"), `${sql}: ${labels(items)}`).toBe(false);
      expect(has(items, "(all columns)"), sql).toBe(false);
    }
    expect(scan("INSERT INTO orders@remote (", 26, "oracle").insertTarget?.remote).toBe(true);
    const { columnChoices } = await import("../../columnPicker");
    expect(columnChoices("INSERT INTO orders@remote (", 26, "oracle", IDX.oracle)).toBeNull();
    // Still: the local table's list.
    expect(has(run("INSERT INTO orders (|", "oracle"), "TOTAL")).toBe(true);
    expect(columnChoices("INSERT INTO orders (", 19, "oracle", IDX.oracle)).not.toBeNull();
  });
  it("hover and go-to-definition do not take a remote name for the local table", async () => {
    const { resolveObjectAt } = await import("../sqlText");
    const at = (sql: string) => {
      const i = sql.indexOf("|");
      return resolveObjectAt(sql.slice(0, i) + sql.slice(i + 1), i, "oracle", IDX.oracle);
    };
    expect(at("SELECT * FROM ord|ers@remote")).toBeNull();
    expect(at("SELECT * FROM app.ord|ers@remote")).toBeNull();
    expect(at("SELECT * FROM orders@remote WHERE tot|al = 1")).toBeNull();
    expect(at("SELECT o.tot|al FROM orders@remote o")).toBeNull();
    expect(at("SELECT orders.tot|al FROM orders@remote")).toBeNull();
    // Still: the local table and its columns.
    expect(at("SELECT * FROM ord|ers")?.object?.name).toBe("ORDERS");
    expect(at("SELECT o.tot|al FROM orders o")?.column?.name).toBe("TOTAL");
  });
  it("scan keeps the alias after the link and marks the reference remote", () => {
    const text = "SELECT o.x FROM orders@remote o WHERE ";
    const s = scan(text, text.length, "oracle");
    const ref = s.tablesInScope.find((t) => t.name.toUpperCase() === "ORDERS");
    expect(ref?.alias).toBe("o");
    expect(ref?.remote).toBe(true);
  });
});

describe("DuckDB: star modifiers in a CTE or derived table (audit low item)", () => {
  // Before: `* EXCLUDE (…)` read as no column at all, so the CTE offered nothing.
  const cases: [string, string[], string[]][] = [
    ["WITH x AS (SELECT * EXCLUDE (status) FROM orders) SELECT x.| FROM x", ["order_id", "customer_id", "total"], ["status"]],
    ["WITH x AS (SELECT * EXCLUDE status FROM orders) SELECT x.| FROM x", ["order_id", "total"], ["status"]],
    ["WITH x AS (SELECT o.* EXCLUDE (o.status, total) FROM orders o) SELECT x.| FROM x", ["order_id", "customer_id"], ["status", "total"]],
    ["WITH x AS (SELECT * REPLACE (upper(status) AS status) FROM orders) SELECT x.| FROM x", ["order_id", "status", "total"], []],
    ["WITH x AS (SELECT * RENAME (status AS state) FROM orders) SELECT x.| FROM x", ["order_id", "state", "total"], ["status"]],
    ["SELECT d.| FROM (SELECT * EXCLUDE (order_id) REPLACE (total * 2 AS total) FROM orders) d", ["customer_id", "status", "total"], ["order_id"]],
    // Two star items: the modifiers of one never drop the other's columns (tier 2 lists that case).
    ["WITH x AS (SELECT o.* EXCLUDE (status), p.* FROM orders o, posts p) SELECT x.| FROM x", [], ["status", "title"]],
    // Gemini review 2026-12-08: a qualified RENAME reads; an empty EXCLUDE () and a modifier with nothing after it read as none.
    ["WITH x AS (SELECT o.* RENAME (o.status AS state) FROM orders o) SELECT x.| FROM x", ["order_id", "state"], ["status"]],
    ["WITH x AS (SELECT * EXCLUDE () FROM orders) SELECT x.| FROM x", [], ["status", "order_id"]],
    ["WITH x AS (SELECT * EXCLUDE FROM orders) SELECT x.| FROM x", [], ["status", "order_id"]],
    // A form the reader cannot follow gives no column rather than a wrong one.
    ["WITH x AS (SELECT * EXCLUDE (status) FOO (bar) FROM orders) SELECT x.| FROM x", [], ["status", "order_id"]],
  ];
  for (const [sql, must, mustNot] of cases) {
    it(sql, () => {
      const items = run(sql, "duckDb");
      for (const m of must) expect(has(items, m), `${m} in ${labels(items)}`).toBe(true);
      for (const m of mustNot) expect(has(items, m), `${m} in ${labels(items)}`).toBe(false);
    });
  }
  it("still: a plain star gives every column", () => {
    const items = run("WITH x AS (SELECT * FROM orders) SELECT x.| FROM x", "duckDb");
    for (const m of ["order_id", "customer_id", "total", "status"]) expect(has(items, m), labels(items)).toBe(true);
  });
  // OPEN-ITEMS 2026-12-08 (3): a named item beside the star was lost, so only the star's columns were offered.
  it.each([
    ["WITH x AS (SELECT total * 2 AS y, * EXCLUDE (status) FROM orders) SELECT x.| FROM x", ["y", "order_id", "total"], ["status"]],
    ["WITH x AS (SELECT * EXCLUDE (status), total * 2 AS y FROM orders) SELECT x.| FROM x", ["y", "order_id"], ["status"]],
    ["SELECT d.| FROM (SELECT upper(status) AS s, * EXCLUDE (status) FROM orders) d", ["s", "order_id"], ["status"]],
  ])("a named item beside a modified star keeps its column: %s", (sql, must, mustNot) => {
    const items = run(sql, "duckDb");
    for (const m of must) expect(has(items, m), `${m} in ${labels(items)}`).toBe(true);
    for (const m of mustNot) expect(has(items, m), `${m} in ${labels(items)}`).toBe(false);
  });
});

describe("a named select item beside the star keeps its column in a CTE or derived table, every engine", () => {
  for (const d of ENGINES) {
    it(d, () => {
      const cte = run("WITH x AS (SELECT total AS y, * FROM orders) SELECT x.| FROM x", d);
      for (const m of ["y", N(d, "order_id"), N(d, "status")]) expect(has(cte, m), `${m} in ${labels(cte)}`).toBe(true);
      const derived = run("SELECT q.| FROM (SELECT *, total AS y FROM orders) q", d);
      for (const m of ["y", N(d, "order_id")]) expect(has(derived, m), `${m} in ${labels(derived)}`).toBe(true);
    });
  }
});

// OPEN-ITEMS 2026-12-08: tier 1 lexed MySQL by dialect alone, so under the server's ANSI_QUOTES `"o"` read as a string
// and no list opened inside or after a double-quoted name (tier 2 lexes by the snapshot's NameRules).
describe("MySQL ANSI_QUOTES: tier 1 reads \"…\" as a name when the snapshot says so", () => {
  const snapOf = (ansiQuotes: boolean): SchemaIndex => {
    const base = indexFor("mySql");
    const snap: SchemaSnapshot = { profileId: "p", database: "shop", status: "fresh", objects: base.objects, fks: [], nameRules: { ansiQuotes, tableNamesCaseSensitive: false } };
    return buildSchemaIndex(snap, "mySql", ["shop"]);
  };
  const at = (sql: string, schema: SchemaIndex) => {
    const i = sql.indexOf("|");
    return complete({ text: sql.slice(0, i) + sql.slice(i + 1), offset: i, dialect: "mySql", schema });
  };
  it('"o".| lists the alias\'s columns under ANSI_QUOTES', () => {
    const r = at('SELECT "o".| FROM orders "o"', snapOf(true));
    expect(r.context.inStringOrComment).toBe(false);
    for (const c of ["order_id", "total", "status"]) expect(has(r.items, c), labels(r.items)).toBe(true);
    const unquoted = at('SELECT "o".| FROM orders o', snapOf(true));
    expect(has(unquoted.items, "order_id"), labels(unquoted.items)).toBe(true);
  });
  it("still: without ANSI_QUOTES \"o\" is a string, and the same text lexes as before", () => {
    const r = at('SELECT "o".| FROM orders o', snapOf(false));
    expect(has(r.items, "order_id")).toBe(false);
    expect(at('SELECT x FROM orders WHERE status = "o|"', snapOf(false)).context.inStringOrComment).toBe(true);
    // The ANSI streams have their own cache key: the same text read both ways in a row keeps each answer.
    const sql = 'SELECT "o".| FROM orders o';
    expect(has(at(sql, snapOf(true)).items, "order_id")).toBe(true);
    expect(has(at(sql, snapOf(false)).items, "order_id")).toBe(false);
    expect(has(at(sql, snapOf(true)).items, "order_id")).toBe(true);
  });
  it("lexer: getStream reads the option per call, with its own cache entry", async () => {
    const { getStream } = await import("../lexer");
    const text = 'SELECT "a" FROM t';
    expect(getStream(text, "mySql").code[1].kind).toBe("string");
    expect(getStream(text, "mySql", { ansiQuotes: true }).code[1].kind).toBe("qident");
    expect(getStream(text, "mySql").code[1].kind).toBe("string");
    // Another dialect ignores it.
    expect(getStream(text, "pg", { ansiQuotes: true }).code[1].kind).toBe("qident");
    expect(getStream("SELECT 'a'", "pg", { ansiQuotes: true }).code[1].kind).toBe("string");
  });
  // Review: completion lexes the ANSI variant, highlighting and the rest the default one, on the same keystroke. With
  // one character cap for the cache, a script over half of it evicted the other variant each time: two full lexes.
  it("lexer: the newest stream of each variant stays cached, whatever its size (no full re-lex per keystroke)", async () => {
    const { clearTokenCache, getStream, tokenCacheSize, CACHE_MAX_CHARS } = await import("../lexer");
    clearTokenCache();
    const big = "SELECT \"a\", b FROM t WHERE c = 1;\n".repeat(Math.ceil((CACHE_MAX_CHARS * 0.6) / 34));
    const plain = getStream(big, "mySql");
    const ansi = getStream(big, "mySql", { ansiQuotes: true });
    expect(tokenCacheSize()).toBe(2);
    expect(getStream(big, "mySql")).toBe(plain); // a cache hit, not a fresh lex
    expect(getStream(big, "mySql", { ansiQuotes: true })).toBe(ansi);
    // Still: a third large text of the default variant evicts the older default one.
    getStream(big + "x", "mySql");
    expect(getStream(big, "mySql", { ansiQuotes: true })).toBe(ansi);
    expect(tokenCacheSize()).toBeLessThanOrEqual(2);
    clearTokenCache();
  });
});
