// What can come next (follow.ts) and what a place can see, per engine: the wrong insertions the completion benchmark found
// on 2026-12-16 (ARCHITECTURE §14 #43), with shapes its corpus does not have. Tier 2's half: Tier2ScopeTests.cs.
import { describe, expect, it } from "vitest";
import type { CompletionItem, Dialect, Engine, SchemaSnapshot, SnapObject } from "../../../ipc/contract";
import { complete } from "../complete";
import { keywordFit, missingWords } from "../follow";
import { asksTier2, mergeTiers, offersSnippets, wordRange } from "../list";
import { buildSchemaIndex } from "../schemaIndex";

type E = { name: string; dialect: Dialect; engine: Engine; schema: string };
const ENGINES: E[] = [
  { name: "SQL Server", dialect: "tsql", engine: "mssql", schema: "dbo" },
  { name: "PostgreSQL", dialect: "pg", engine: "pg", schema: "public" },
  { name: "MySQL", dialect: "mySql", engine: "mySql", schema: "shop" },
  { name: "Oracle", dialect: "oracle", engine: "oracle", schema: "APP" },
  { name: "SQLite", dialect: "sqlite", engine: "sqlite", schema: "main" },
  { name: "DuckDB", dialect: "duckDb", engine: "duckDb", schema: "main" },
  { name: "ClickHouse", dialect: "clickHouse", engine: "clickHouse", schema: "shop" },
  { name: "CockroachDB", dialect: "cockroachDb", engine: "cockroachDb", schema: "public" },
  { name: "TiDB", dialect: "mySql", engine: "tiDb", schema: "shop" },
];
const by = (...names: string[]) => ENGINES.filter((e) => names.includes(e.name));
const but = (...names: string[]) => ENGINES.filter((e) => !names.includes(e.name));

const index = (e: E) => {
  const N = (s: string) => (e.dialect === "oracle" ? s.toUpperCase() : s);
  const table = (id: number, name: string, ...cols: string[]): SnapObject => ({
    id, schema: e.schema, name: N(name), kind: "table", columns: cols.map((c, i) => ({ name: N(c), type: "int", nullable: true, identity: false, computed: false, pk: i === 0, ordinal: i + 1 })),
  });
  const snap: SchemaSnapshot = {
    profileId: "p", database: "shop", status: "fresh", fks: [],
    objects: [table(1, "orders", "id", "status", "total"), table(2, "customers", "id", "email"), table(3, "tags", "id", "label"), table(4, "warehouses", "id", "city")],
  };
  return buildSchemaIndex(snap, e.dialect, ["shop"], e.dialect === "oracle" ? "APP" : null);
};

/** Tier 1's items at the `|`, as they are ranked. */
function items(e: E, marked: string) {
  const at = marked.indexOf("|");
  return complete({ text: marked.slice(0, at) + marked.slice(at + 1), offset: at, dialect: e.dialect, engine: e.engine, schema: index(e) });
}
/** Those that suit the place: what does not is ranked below them (followRank 4 and more); names are left out where it is certain, keywords never. */
const suiting = (e: E, marked: string) => items(e, marked).items.filter((i) => i.sortText! < "4");
const labels = (e: E, marked: string) => suiting(e, marked).map((i) => i.label);
const keywords = (e: E, marked: string) => suiting(e, marked).filter((i) => i.kind === "keyword").map((i) => i.label);
/** Every item the list has, the unsuited ones too. */
const all = (e: E, marked: string) => items(e, marked).items.map((i) => i.label);
/** Values and names: what cannot follow a finished one. */
const values = (e: E, marked: string) => suiting(e, marked).filter((i) => ["column", "func", "table", "alias", "variable", "cte"].includes(i.kind)).map((i) => i.label);

describe("the rest of a keyword whose first word is written", () => {
  for (const e of ENGINES) {
    it(`${e.name}: only what is missing, and nothing else`, () => {
      expect(labels(e, "SELECT status FROM orders GROUP |")[0]).toBe("BY");
      expect(labels(e, "SELECT status FROM orders GROUP B|")).toEqual(e.dialect === "duckDb" ? ["BY", "BY ALL"] : ["BY"]);
      expect(labels(e, "SELECT status FROM orders o ORDER B|")[0]).toBe("BY");
      const is = keywords(e, "SELECT status FROM orders o WHERE o.status IS N|");
      expect(is).toEqual(expect.arrayContaining(["NULL"]));
      expect(is.filter((l) => l.startsWith("IS"))).toEqual([]);
      expect(keywords(e, "SELECT status FROM orders o WHERE o.status IS NOT NU|")).toEqual(["NULL"]);
      // SQLite's IS takes any value, so its columns stay.
      if (e.dialect !== "sqlite") expect(labels(e, "SELECT status FROM orders o WHERE o.status IS NU|")).toEqual(["NULL", "NOT NULL"]);
      expect(labels(e, "SELECT 1 FROM orders o LEFT J|")[0]).toBe("JOIN");
      expect(labels(e, "SELECT 1 FROM orders o LEFT |")).toContain("OUTER JOIN");
      expect(labels(e, "SELECT 1 FROM orders o LEFT OUTER |")).toEqual(["JOIN"]);
      expect(labels(e, "SELECT 1 FROM orders o INNER |")).toEqual(["JOIN"]);
      expect(labels(e, "SELECT id FROM orders UNION A|")[0]).toBe("ALL");
      expect(labels(e, "SELECT id FROM orders\nUNION ALL\nS|")[0]).toBe("SELECT");
      expect(labels(e, "SELECT sum(total) OVER (PARTITION B|")).toEqual(["BY"]);
      expect(labels(e, "SELECT sum(total) OVER (PARTITION BY status ORDER |")[0]).toBe("BY");
      expect(labels(e, "SELECT id FROM orders o WHERE o.id NOT |")).toEqual(expect.arrayContaining(["IN", "LIKE", "BETWEEN"]));
      expect(values(e, "SELECT id FROM orders o WHERE o.id NOT |")).toEqual([]);
      // LEFT is a function where a value goes, and a name in quotes is no keyword.
      expect(labels(e, "SELECT id, LEFT|")).not.toEqual(["JOIN"]);
    });
    it(`${e.name}: the accepted text is never a word written twice`, () => {
      const heads = ["SELECT 1 FROM orders o WHERE o.id IS |", "SELECT 1 FROM orders o CROSS |", "SELECT 1 FROM orders ORDER |", "INSERT |", "DELETE |", "CREATE |", "SELECT id FROM orders UNION |", "SELECT 1 FROM orders o FULL |"];
      for (const sql of heads) {
        const written = sql.slice(0, -2).split(" ").pop()!;
        for (const i of items(e, sql).items) expect((i.insertText ?? i.label).split(" ")[0], `${sql}: ${i.label}`).not.toBe(written);
      }
    });
  }
  it("what each engine has", () => {
    for (const e of by("PostgreSQL", "SQLite", "DuckDB", "ClickHouse", "CockroachDB")) expect(labels(e, "SELECT id FROM orders ORDER BY id DESC NULLS L|"), e.name).toEqual(["LAST"]);
    for (const e of by("Oracle")) {
      expect(labels(e, "SELECT id FROM orders START W|")).toEqual(["WITH"]);
      expect(labels(e, "SELECT id FROM orders START WITH id = 1 CONNECT B|")).toEqual(["BY"]);
      expect(labels(e, "SELECT id FROM orders ORDER S|")).toEqual(["SIBLINGS BY"]);
      expect(labels(e, "MERGE IN|")).toEqual(["INTO"]);
    }
    for (const e of by("SQL Server", "Oracle")) expect(labels(e, "SELECT 1 FROM orders o CROSS A|")).toEqual(["APPLY"]);
    for (const e of by("MySQL", "TiDB")) {
      expect(labels(e, "INSERT INTO orders (id) VALUES (1) ON |")).toEqual(["DUPLICATE KEY UPDATE"]);
      expect(labels(e, "INSERT INTO orders (id) VALUES (1) ON DUPLICATE |")).toEqual(["KEY UPDATE"]);
      expect(labels(e, "SELECT status FROM orders GROUP BY status WITH R|")).toEqual(["ROLLUP"]);
    }
    for (const e of by("PostgreSQL", "SQLite", "DuckDB", "CockroachDB")) expect(labels(e, "INSERT INTO orders (id) SELECT id FROM customers WHERE id = 1 ON |"), e.name).toEqual(["CONFLICT"]);
    for (const e of by("ClickHouse")) {
      expect(labels(e, "SELECT status FROM orders GROUP BY status WITH T|")).toEqual(["TOTALS"]);
      expect(labels(e, "SELECT id FROM orders ORDER BY id WITH F|")).toEqual(["FILL"]);
      expect(labels(e, "ALTER T|")[0]).toBe("TABLE");
    }
    for (const e of by("DuckDB")) {
      expect(labels(e, "CREATE OR REPLACE T|")[0]).toBe("TABLE");
      expect(labels(e, "SELECT 1 FROM orders o ASOF L|")).toEqual(["LEFT JOIN"]);
    }
    for (const e of by("SQLite")) expect(labels(e, "WITH REC|")).toEqual(["RECURSIVE"]);
    // The table right after the verb, where the engine lets INTO or FROM out.
    for (const e of by("SQL Server", "Oracle", "MySQL", "TiDB")) expect(values(e, "DELETE |").map((l) => l.toLowerCase()), e.name).toContain("orders");
    for (const e of by("PostgreSQL", "SQLite", "DuckDB", "ClickHouse", "CockroachDB")) expect(labels(e, "DELETE |"), e.name).toEqual(["FROM"]);
    for (const e of but("SQL Server", "MySQL", "TiDB")) expect(values(e, "INSERT |"), e.name).toEqual([]);
  });
});

describe("after a finished value, name or table", () => {
  for (const e of ENGINES) {
    it(`${e.name}: only words that can follow it`, () => {
      for (const sql of ["SELECT o.id |", "SELECT count(*) |", "SELECT * |", "SELECT o.* |", "SELECT 1 FROM orders o WHERE o.id = 1 |", "SELECT 1 FROM orders o WHERE o.status = 'x' |", "SELECT 1 FROM orders o ORDER BY o.id |",
        "SELECT 1 FROM orders o ORDER BY o.id DESC |", "SELECT 1 FROM orders o GROUP BY o.id |", "SELECT 1 FROM orders o JOIN customers c ON c.id = o.id |", "SELECT 1 FROM orders o WHERE o.id IN (1, 2) |",
        "SELECT 1 FROM orders o WHERE (o.id = 1 |", "SELECT CASE WHEN o.id = 1 |", "UPDATE orders SET status = 1 |", "DELETE FROM orders WHERE id = 1 |", "SELECT 1 FROM orders o WHERE o.status IS NULL |"]) {
        expect(values(e, sql), sql).toEqual([]);
      }
      const where = keywords(e, "SELECT 1 FROM orders o WHERE o.id = 1\n|");
      expect(where).toEqual(expect.arrayContaining(["AND", "OR", "GROUP BY", "ORDER BY"]));
      const here = (sql: string) => keywords(e, sql);
      for (const k of ["WHEN", "THEN", "ELSE", "END", "FROM", "WHERE", "NULL", "EXISTS", "CASE"]) expect(here("SELECT 1 FROM orders o WHERE o.id = 1 |"), k).not.toContain(k);
      expect(here("SELECT 1 FROM orders o |")).toEqual(expect.arrayContaining(["WHERE", "LEFT JOIN", "ORDER BY"]));
      for (const k of ["ON", "AND", "AS"]) expect(here("SELECT 1 FROM orders o |"), k).not.toContain(k);
      expect(here("SELECT 1 FROM orders o JOIN customers c |")).toContain("ON");
      // MySQL and SQLite let a CROSS JOIN have a condition (review 2026-12-16).
      if (["mySql", "sqlite"].includes(e.dialect)) expect(here("SELECT 1 FROM orders o CROSS JOIN customers c |")).toEqual(expect.arrayContaining(["ON", "USING"]));
      else expect(here("SELECT 1 FROM orders o CROSS JOIN customers c |")).not.toContain("ON");
      expect(here("SELECT 1 FROM orders o ORDER BY o.id |")).toContain("DESC");
      expect(here("SELECT 1 FROM orders o ORDER BY o.id DESC |")).not.toContain("ASC");
      expect(here("SELECT CASE WHEN o.id = 1 |")).toContain("THEN");
      expect(here("SELECT CASE WHEN o.id = 1 |")).not.toContain("FROM");
      expect(here("SELECT CASE WHEN o.id = 1 THEN 2 |")).toEqual(expect.arrayContaining(["ELSE", "END", "WHEN"]));
      expect(here("SELECT CASE WHEN o.id = 1 THEN 2 END |")).toContain("FROM");
      expect(here("SELECT CAST(o.id |")).toEqual(expect.arrayContaining(["AS"]));
      expect(here("SELECT sum(o.id) OVER (PARTITION BY o.id |")).toContain("ORDER BY");
      expect(here("SELECT sum(o.id) OVER (PARTITION BY o.id |")).not.toContain("HAVING");
    });
    it(`${e.name}: another statement only on a new line, below what can follow`, () => {
      const at = labels(e, "SELECT 1 FROM orders o ORDER BY o.id\nD|");
      expect(at[0]).toBe("DESC");
      expect(at).toContain("DELETE FROM");
      if (e.dialect !== "tsql") expect(labels(e, "SELECT 1 FROM orders o ORDER BY o.id DE|")).toEqual(["DESC"]);
      expect(labels(e, "SELECT 1 FROM orders o\nSEL|")).toContain("SELECT");
      const word = items(e, "SELECT 1 FROM orders o ORDER BY o.id d|").context;
      expect(offersSnippets(word, { start: 0, end: 0, open: "" })).toBe(e.dialect === "tsql");
    });
    it(`${e.name}: tier 2 is not asked, and its values and repeated words are not shown`, () => {
      const at = (marked: string, tier2: CompletionItem[]) => {
        const result = items(e, marked);
        const offset = marked.indexOf("|"), text = marked.slice(0, offset) + marked.slice(offset + 1);
        const { rows } = mergeTiers({ text, offset, result, range: wordRange(text, offset, e.dialect, result.context), tier2, schema: index(e), keywordText: (l) => l });
        return { asks: asksTier2(result.context), rows: [...rows.values()].map((r) => r.insertText) };
      };
      const t2 = (label: string, kind: CompletionItem["kind"]): CompletionItem => ({ label, kind, isSnippet: false });
      const after = at("SELECT 1 FROM orders o WHERE o.id = 1 |", [t2("o.total", "column"), t2("abs", "func")]);
      expect(after.asks).toBe(false);
      expect(after.rows).not.toContain("o.total");
      const rest = at("SELECT 1 FROM orders o WHERE o.id IS |", [t2("IS NULL", "keyword"), t2("id", "column")]);
      expect(rest.rows.filter((r) => r.includes("NULL")).sort()).toEqual(["NOT NULL", "NULL"]);
      expect(at("SELECT 1 FROM orders o WHERE |", [t2("o.total2", "column")])).toMatchObject({ asks: true, rows: expect.arrayContaining(["o.total2"]) });
    });
  }
  it("a product's star is no select list's", () => {
    for (const e of ENGINES) expect(values(e, "SELECT o.id * | FROM orders o").length, e.name).toBeGreaterThan(0);
  });
});

describe("where a value starts", () => {
  for (const e of ENGINES) {
    it(`${e.name}: no clause word`, () => {
      for (const sql of ["SELECT 1 FROM orders o WHERE |", "SELECT 1 FROM orders o WHERE o.id = |", "SELECT o.id, |", "SELECT 1 FROM orders o WHERE o.id = 1 AND |", "SELECT upper(|", "SELECT 1 FROM orders o JOIN customers c ON |", "SELECT sum(o.id) FROM orders o HAVING |"]) {
        const k = keywords(e, sql);
        for (const w of ["WHERE", "GROUP BY", "ORDER BY", "AND", "OR", "IN", "LIKE", "BETWEEN", "WHEN", "THEN", "END", "UNION", "IS NULL", "LEFT JOIN"]) expect(k, `${sql} ${w}`).not.toContain(w);
      }
      expect(keywords(e, "SELECT 1 FROM orders o WHERE |")).toEqual(expect.arrayContaining(["NOT", "EXISTS", "CASE", "NULL"]));
      expect(keywords(e, "SELECT |")).toEqual(expect.arrayContaining(["DISTINCT", "FROM"])); // the columns may come last
      // DuckDB and ClickHouse let a list end with a `,`.
      expect(keywords(e, "SELECT o.id, |").includes("FROM")).toBe(["duckDb", "clickHouse"].includes(e.dialect));
      expect(labels(e, "SELECT 1 FROM orders o WHERE o.id > o.total - INT|").filter((l) => l === "INTERSECT")).toEqual([]);
    });
  }
  it("INTERVAL where the engine has it, FILTER's WHERE and a window's words", () => {
    for (const e of but("SQL Server", "SQLite")) expect(labels(e, "SELECT 1 FROM orders o WHERE o.id < 1 - INT|"), e.name).toContain("INTERVAL");
    for (const e of by("PostgreSQL", "SQLite", "CockroachDB")) expect(labels(e, "SELECT count(*) FILTER (|"), e.name).toEqual(["WHERE"]);
    // DuckDB takes the condition without WHERE.
    expect(labels(by("DuckDB")[0], "SELECT count(*) FILTER (|) FROM orders")).toEqual(expect.arrayContaining(["WHERE", "status"]));
    for (const e of ENGINES) expect(labels(e, "SELECT sum(total) OVER (|"), e.name).toEqual(expect.arrayContaining(["PARTITION BY", "ORDER BY"]));
    for (const e of ENGINES) expect(labels(e, "SELECT sum(total) OVER (OR|")[0], e.name).toBe("ORDER BY");
  });
});

describe("what a place can see", () => {
  it("a CTE in its own body: only where it is recursive", () => {
    for (const e of ENGINES) {
      const always = ["tsql", "oracle", "sqlite"].includes(e.dialect);
      expect(labels(e, "WITH recent AS (SELECT id FROM |) SELECT 1 FROM recent").includes("recent"), e.name).toBe(always);
      expect(labels(e, "WITH recent AS (SELECT id FROM orders) SELECT 1 FROM |"), e.name).toContain("recent");
      expect(labels(e, "WITH recent AS (SELECT id FROM orders), old AS (SELECT id FROM |"), e.name).toContain("recent");
      expect(labels(e, "WITH old AS (SELECT id FROM |), recent AS (SELECT id FROM orders) SELECT 1 FROM old"), e.name).not.toContain("recent");
      if (e.dialect !== "tsql" && e.dialect !== "oracle") expect(labels(e, "WITH RECURSIVE recent AS (SELECT id FROM orders UNION ALL SELECT id FROM |"), e.name).toContain("recent");
      // A CTE named as a table reads that table in its body.
      if (!always) expect(values(e, "WITH orders AS (SELECT o.| FROM orders o) SELECT 1 FROM orders"), e.name).toContain("total");
    }
  });

  it("a read of the past is no alias (CockroachDB, TiDB, Oracle)", () => {
    const cases: [E, string][] = [
      ...by("CockroachDB").flatMap((e) => ["SYSTEM TIME '-10s'", "SYSTEM TIME follower_read_timestamp()", "SYSTEM TIME now() - INTERVAL '1 minute'"].map((w): [E, string] => [e, w])),
      ...by("TiDB").flatMap((e) => ["TIMESTAMP '2026-01-01 00:00:00'", "TIMESTAMP NOW() - INTERVAL 5 SECOND"].map((w): [E, string] => [e, w])),
      ...by("Oracle").flatMap((e) => ["TIMESTAMP SYSTIMESTAMP - 1", "SCN 123456"].map((w): [E, string] => [e, w])),
    ];
    for (const [e, when] of cases) {
      const bare = values(e, `SELECT * FROM orders AS OF ${when} WHERE |`).map((l) => l.toLowerCase());
      expect(bare, when).toContain("status");
      expect(bare.filter((l) => l.startsWith("of.")), when).toEqual([]);
      expect(values(e, `SELECT o.| FROM orders AS OF ${when} o`).map((l) => l.toLowerCase()), when).toContain("status");
      expect(values(e, `SELECT c.| FROM orders AS OF ${when} o JOIN customers c ON c.id = o.id`).map((l) => l.toLowerCase()), when).toContain("email");
    }
    expect(values(by("PostgreSQL")[0], "SELECT of.| FROM orders AS of")).toContain("status");
    expect(labels(by("CockroachDB")[0], "SELECT * FROM orders AS OF |")).toEqual(["SYSTEM TIME"]);
    expect(labels(by("TiDB")[0], "SELECT * FROM orders AS OF T|")).toEqual(["TIMESTAMP"]);
  });

  it("MySQL's VALUES(col) is a value of the SET list", () => {
    for (const e of by("MySQL", "TiDB")) {
      const at = items(e, "INSERT INTO orders (id, total) VALUES (1, 2) ON DUPLICATE KEY UPDATE status = VALUES(status), total = V|");
      expect(at.context.clause).toBe("set");
      expect(at.items.filter((i) => i.kind === "snippet")).toEqual([]);
      expect(at.items.map((i) => i.label)).toContain("VALUES");
      expect(labels(e, "INSERT INTO orders (id, total) VALUES (1, 2) ON DUPLICATE KEY UPDATE status = VALUES(status), |")).toContain("total");
    }
    // VALUES(|: a column of the written table, never of the query's tables.
    for (const e of by("MySQL", "TiDB")) for (const at of ["total = VALUES(|", "id = 1, total = VALUES(|", "total = total + VALUES(|", "total = IF(id > 1, VALUES(|"]) {
      expect(values(e, `INSERT INTO orders (id, total) SELECT c.id, 1 FROM customers c ON DUPLICATE KEY UPDATE ${at}`), `${e.name} ${at}`).toEqual(expect.arrayContaining(["id", "status", "total"]));
      expect(values(e, `INSERT INTO orders (id, total) SELECT c.id, 1 FROM customers c ON DUPLICATE KEY UPDATE ${at}`).filter((l) => l.startsWith("c.") || l === "c"), `${e.name} ${at}`).toEqual([]);
    }
    for (const e of ENGINES) expect(labels(e, "INSERT INTO orders (id) V|").some((l) => l.startsWith("VALUES")), e.name).toBe(true);
  });

  it("a function's arguments do not see its rows", () => {
    for (const e of by("PostgreSQL", "DuckDB", "CockroachDB")) {
      expect(values(e, "SELECT * FROM generate_series(1, |) g").filter((l) => l.startsWith("g")).filter((l) => l === "g" || l.startsWith("g.")), e.name).toEqual([]);
      expect(values(e, "SELECT * FROM orders o, generate_series(1, |) g"), e.name).toContain("o.id");
      expect(values(e, "SELECT | FROM generate_series(1, 3) g"), e.name).toContain("g");
    }
  });

  it("ClickHouse ARRAY JOIN takes an array of the tables before it and names a column", () => {
    const [e] = by("ClickHouse");
    expect(values(e, "SELECT 1 FROM orders ARRAY JOIN |")).toContain("status");
    expect(values(e, "SELECT 1 FROM orders ARRAY JOIN |")).not.toContain("customers");
    const where = values(e, "SELECT 1 FROM orders LEFT ARRAY JOIN status AS tags, [1, 2] AS n WHERE |");
    expect(where).toEqual(expect.arrayContaining(["tags", "n", "status"]));
    expect(where.filter((l) => l.startsWith("tags."))).toEqual([]);
    expect(values(e, "SELECT 1 FROM orders o JOIN |")).toContain("customers");
  });

  it("a PIVOT's parentheses hold the source's columns, then new names", () => {
    for (const e of by("SQL Server", "Oracle")) {
      const cols = values(e, "SELECT * FROM orders PIVOT (sum(|").map((l) => l.toLowerCase());
      expect(cols, e.name).toContain("total");
      expect(cols, e.name).not.toContain("customers");
      expect(values(e, "SELECT * FROM orders PIVOT (|").map((l) => l.toLowerCase()), e.name).not.toContain("customers");
      expect(labels(e, "SELECT * FROM orders PIVOT (sum(total) FOR status IN (|"), e.name).toEqual([]);
    }
    const [duck] = by("DuckDB");
    expect(labels(duck, "PIVOT |")).toContain("orders");
    for (const sql of ["PIVOT orders ON |", "PIVOT orders ON status USING |", "PIVOT orders ON status USING sum(|", "PIVOT orders ON status USING sum(total) GROUP BY |"]) {
      expect(values(duck, sql), sql).toContain("total");
      expect(values(duck, sql), sql).not.toContain("customers");
    }
  });

  it("CREATE TABLE … AS SELECT holds a query, not column definitions", () => {
    for (const e of by("PostgreSQL", "MySQL", "SQLite", "DuckDB", "Oracle", "CockroachDB", "TiDB")) {
      expect(values(e, "CREATE TABLE t AS SELECT upper(|) FROM orders").map((l) => l.toLowerCase()), e.name).toContain("status");
      expect(items(e, "CREATE TABLE t (a |").context.clause, e.name).toBe("declare");
    }
  });
});

// The rules leave out what cannot follow; leaving out what can would be worse than the noise they remove. `allows` asks the
// rule itself, for keywords no list has yet.
describe("no word an engine takes is left out", () => {
  const follow = (e: E, marked: string) => items(e, marked).context.follow;
  const allows = (e: E, marked: string, keyword: string) => {
    const f = follow(e, marked);
    return !f || keywordFit(f, missingWords(f, keyword.split(" "))) === "fits";
  };
  /** The place asks for exactly some words, or only for keywords: a name typed there would find no list. */
  const closed = (e: E, marked: string) => ["words", "after"].includes(follow(e, marked)?.state ?? "");
  const one = (name: string) => by(name)[0];

  it("SQLite's IS compares any two values; MySQL has no IS DISTINCT FROM", () => {
    expect(values(one("SQLite"), "SELECT 1 FROM orders o WHERE o.id IS |")).toContain("o.total");
    expect(labels(one("SQLite"), "SELECT 1 FROM orders o WHERE o.id IS N|")[0]).toBe("NULL");
    expect(labels(one("SQLite"), "SELECT 1 FROM orders o WHERE o.id IS NOT N|")[0]).toBe("NULL");
    for (const e of by("MySQL", "TiDB")) expect(allows(e, "SELECT 1 FROM orders o WHERE o.id IS |", "DISTINCT FROM"), e.name).toBe(false);
    for (const e of by("PostgreSQL", "MySQL", "DuckDB", "CockroachDB", "TiDB")) expect(allows(e, "SELECT 1 FROM orders o WHERE o.id IS |", "TRUE"), e.name).toBe(true);
  });

  it("the clauses of one engine", () => {
    const ch = one("ClickHouse"), duck = one("DuckDB"), crdb = one("CockroachDB"), pg = one("PostgreSQL"), my = one("MySQL"), ora = one("Oracle"), ms = one("SQL Server");
    expect(allows(ch, "SELECT 1 FROM orders WHERE id + 1 |", "AS")).toBe(true);
    expect(allows(ch, "SELECT 1 FROM orders GROUP BY toDate(id) |", "AS")).toBe(true);
    expect(allows(pg, "SELECT 1 FROM orders WHERE id + 1 |", "AS")).toBe(false);
    expect(allows(crdb, "SELECT 1 FROM orders o |", "AS OF SYSTEM TIME")).toBe(true);
    expect(allows(crdb, "SELECT 1 FROM orders o JOIN customers c ON c.id = o.id |", "AS OF SYSTEM TIME")).toBe(true);
    expect(allows(crdb, "SELECT 1 FROM orders o |", "AS")).toBe(false);
    for (const e of [duck, ch]) {
      expect(allows(e, "SELECT 1 FROM orders WINDOW w AS (ORDER BY id) |", "QUALIFY"), e.name).toBe(true);
      expect(allows(e, "FROM orders |", "SELECT"), e.name).toBe(true);
    }
    for (const e of [pg, my, duck]) expect(allows(e, "SELECT sum(id) OVER w FROM orders WINDOW w |", "AS"), e.name).toBe(true);
    expect(allows(my, "INSERT INTO orders |", "SET")).toBe(true);
    expect(allows(my, "INSERT INTO orders (id) VALUES (1) ON DUPLICATE KEY UPDATE total = total |", "IS NULL")).toBe(true);
    expect(allows(my, "INSERT INTO orders (id) VALUES (1) |", "AS")).toBe(true);
    expect(allows(my, "UPDATE orders o LEFT |", "JOIN")).toBe(true);
    expect(allows(my, "UPDATE orders o LEFT |", "WHERE")).toBe(false);
    expect(allows(ms, "SELECT id INTO #t |", "FROM")).toBe(true);
    expect(allows(ms, "INSERT INTO orders (id) OUTPUT inserted.id |", "VALUES")).toBe(true);
    expect(allows(ms, "INSERT INTO orders (id) OUTPUT inserted.id |", "INTO")).toBe(true);
    expect(allows(ora, "SELECT 1 FROM orders FETCH FIRST 5 ROWS |", "WITH TIES")).toBe(true);
    expect(allows(pg, "SELECT 1 FROM orders FOR |", "NO KEY UPDATE")).toBe(true);
    for (const e of by("SQL Server", "Oracle")) expect(allows(e, "MERGE INTO orders t USING tags s ON (t.id = s.id) WHEN MATCHED THEN UPDATE SET t.total = 1 |", "WHERE"), e.name).toBe(true);
    expect(allows(ms, "MERGE INTO orders t USING tags s ON t.id = s.id WHEN NOT MATCHED |", "BY SOURCE")).toBe(true);
    expect(labels(ms, "MERGE INTO orders t USING tags s ON t.id = s.id WHEN NOT |")).toEqual(["MATCHED"]);
  });

  it("a query in parentheses, and a CTE that writes", () => {
    for (const e of by("PostgreSQL", "CockroachDB")) {
      expect(allows(e, "WITH d AS (DELETE FROM orders |", "WHERE"), e.name).toBe(true);
      expect(allows(e, "WITH d AS (UPDATE orders |", "SET"), e.name).toBe(true);
      expect(allows(e, "WITH d AS ((SELECT 1) |", "UNION ALL"), e.name).toBe(true);
      expect(values(e, "WITH d AS (SELECT 1) DELETE FROM orders USING |"), e.name).toContain("customers");
    }
    for (const e of ENGINES) for (const sql of ["SELECT 1 FROM orders o WHERE o.id IN (|", "SELECT 1 FROM orders o WHERE o.id > (|", "SELECT (|", "SELECT 1 FROM orders o WHERE (|", "SELECT 1 FROM orders o WHERE EXISTS (|"]) expect(allows(e, sql, "SELECT"), `${e.name}: ${sql}`).toBe(true);
    for (const e of ENGINES) expect(allows(e, "SELECT id FROM orders UNION ALL (|", "SELECT"), e.name).toBe(true);
  });

  it("words that begin a clause in a query are names or other statements' words elsewhere", () => {
    const ms = one("SQL Server"), ora = one("Oracle"), pg = one("PostgreSQL"), lite = one("SQLite"), my = one("MySQL"), ch = one("ClickHouse");
    expect(closed(ms, "ALTER AVAILABILITY GROUP |")).toBe(false);
    expect(closed(ora, "GRANT CONNECT |")).toBe(false);
    expect(closed(pg, "WITH a AS (SELECT 1 AS matched) SELECT matched |") && !allows(pg, "WITH a AS (SELECT 1 AS matched) SELECT matched |", "FROM")).toBe(false);
    expect(allows(lite, "CREATE TABLE t (id int UNIQUE ON CONFLICT |", "REPLACE")).toBe(true);
    expect(closed(my, "CREATE PROCEDURE p() BEGIN WHILE f(1) DO |")).toBe(false);
    expect(closed(ch, "SELECT * EXCEPT (id) REPLACE |")).toBe(false);
    expect(closed(ch, "WITH |")).toBe(false); // WITH today() AS d
    for (const sql of ["DECLARE c CURSOR FOR SELECT 1 OPEN c FETCH |", "FETCH |"]) expect(closed(ms, sql), sql).toBe(false);
    expect(allows(one("DuckDB"), "SELECT 1 FROM orders USING SAMPLE 10 ROWS |", "WHERE")).toBe(true);
    // A function's name is no INSERT: the ON after it is a join's.
    expect(values(my, "SELECT REPLACE(o.status, 'a', 'b') FROM orders o JOIN customers c ON |").length).toBeGreaterThan(0);
  });

  it("words that were offered before these rules (the corpus, word by word, 2026-12-16)", () => {
    for (const e of by("PostgreSQL", "CockroachDB", "DuckDB")) expect(labels(e, "SELECT DISTINCT ON (o.status) o.id, o.total F|"), e.name).toContain("FROM");
    const duck = one("DuckDB"), ch = one("ClickHouse");
    expect(labels(duck, "SELECT status, count(*) FROM orders GROUP BY ALL H|")).toContain("HAVING");
    expect(labels(duck, "SELECT status FROM orders ORDER BY ALL D|")).toContain("DESC");
    expect(labels(duck, "SELECT * REPLACE (lower(status) A|")).toContain("AS");
    expect(labels(duck, "FROM orders o S|")[0]).toBe("SELECT");
    expect(labels(duck, "SELECT id FROM orders UNION BY NAME S|")[0]).toBe("SELECT");
    expect(allows(duck, "SELECT 1 FROM orders o |", "SELECT")).toBe(false);
    for (const e of by("SQL Server", "Oracle")) {
      expect(labels(e, "SELECT * FROM orders PIVOT (max(total) F|"), e.name).toContain("FOR");
      expect(labels(e, "SELECT * FROM orders UNPIVOT (v F|"), e.name).toContain("FOR");
    }
    expect(labels(one("Oracle"), "SELECT * FROM orders PIVOT (sum(total) FOR status IN (1 A|")).toContain("AS");
    expect(allows(one("Oracle"), "SELECT 1 FROM orders WHERE id IN (1 |", "AS")).toBe(false);
    expect(labels(ch, "ALTER TABLE orders DELETE W|")).toEqual(["WHERE"]);
    expect(labels(ch, "DELETE F|")).toEqual(["FROM"]);
  });

  it("a clause being typed at the end of a query is not another statement (Oracle, PostgreSQL)", () => {
    for (const e of by("Oracle", "PostgreSQL")) for (const gap of [" ", "\n"]) {
      expect(labels(e, `SELECT id FROM orders ORDER BY id DESC${gap}FETCH F|`), e.name).toEqual(["FIRST"]);
      expect(labels(e, `SELECT id FROM orders WHERE id = 1${gap}FOR U|`)[0], e.name).toBe("UPDATE");
    }
    expect(labels(one("Oracle"), "BEGIN\n  FOR r I|")).toEqual(["IN"]);
    expect(items(one("Oracle"), "BEGIN\n  SELECT id INTO v FROM orders;\n  FETCH c INTO |").context.clause).not.toBe("orderBy");
    expect(labels(one("DuckDB"), "SELECT id FROM orders UNION ALL BY N|")).toEqual(["NAME"]);
  });

  it("a statement starts after IF, ELSE, THEN and BEGIN", () => {
    for (const sql of ["IF @a = 1 SELECT 1 ELSE |", "IF @a = 1 SEL|", "IF EXISTS (SELECT 1) SEL|", "BEGIN |", "WHILE @a < 3 SEL|"]) expect(labels(one("SQL Server"), sql), sql).toContain("SELECT");
    expect(allows(one("Oracle"), "BEGIN IF 1 = 1 THEN |", "UPDATE")).toBe(true);
    expect(allows(one("Oracle"), "BEGIN IF a = 1 |", "THEN")).toBe(true);
  });
});

// A fresh reviewer's 512 statements (2026-12-16) had 134 contexts where the right word was gone. An item may be left out
// only where every token before it was recognised and it cannot parse there; anywhere else it may be ranked lower at most.
describe("an unknown or unfinished statement hides nothing", () => {
  const certain = (e: E, marked: string) => items(e, marked).context.follow?.certain === true;
  const TABLE = (e: E) => (e.dialect === "oracle" ? "ORDERS" : "orders");

  for (const e of ENGINES) {
    it(`${e.name}: leaves items out in a statement it knows, and only there`, () => {
      for (const sql of ["SELECT o.id |", "SELECT o.id, count(*) |", "SELECT 1 FROM orders o |", "SELECT 1 FROM orders o WHERE o.id = 1 |", "SELECT id FROM orders o WHERE o.id IN (1, 2) AND o.total BETWEEN 1 AND 2 |",
        "SELECT 1 FROM orders o JOIN customers c ON c.id = o.id |", "SELECT 1 FROM orders o GROUP |", "SELECT 1 FROM orders o LEFT |", "WITH a AS (SELECT 1 AS x) SELECT a.x FROM a WHERE a.x = 1 |",
        "SELECT CASE WHEN o.id = 1 THEN 2 ELSE 3 END |", "UPDATE orders SET status = 1 WHERE orders.id = 1 |", "DELETE FROM orders WHERE orders.id = 1 |", "INSERT INTO tags (id) SELECT o.id FROM orders o |"]) {
        expect(certain(e, sql), sql).toBe(true);
        expect(items(e, sql).items.filter((i) => i.sortText! >= "4" && i.kind === "column"), sql).toEqual([]);
      }
      // A bare name is a column when a table in scope has it; else it may be a word of the engine we do not know.
      expect(certain(e, "SELECT status | FROM orders")).toBe(true);
      for (const sql of ["SELECT FROBNICATE | FROM orders", "SELECT FROBNICATE status | FROM orders", "SELECT status |", "SELECT 1 FROM orders o WHERE o.id FROBNICATES 1 |", "SELECT 1 FROM orders o FROBNICATE (1) |",
        "SELECT SUM(o.id FROM orders o |", "SELECT CASE WHEN o.id = 1 THEN 2 FROM orders o |", "SELECT 1 FROM orders ORDER BY offset |"]) {
        expect(certain(e, sql), sql).toBe(false);
      }
      const names = all(e, "SELECT FROBNICATE | FROM orders").map((l) => l.toLowerCase());
      expect(names).toEqual(expect.arrayContaining(["status", "from", "as"]));
    });

    it(`${e.name}: the star and AS after the words between SELECT and its list`, () => {
      const heads = ["SELECT ", "SELECT DISTINCT ",
        ...(e.dialect === "tsql" ? ["SELECT TOP 10 ", "SELECT TOP (10) PERCENT ", "SELECT TOP 10 WITH TIES "] : []),
        ...(e.dialect === "mySql" ? ["SELECT SQL_NO_CACHE ", "SELECT SQL_CALC_FOUND_ROWS ", "SELECT HIGH_PRIORITY ", "SELECT STRAIGHT_JOIN "] : []),
        ...(e.dialect === "oracle" ? ["SELECT UNIQUE ", "SELECT CONNECT_BY_ROOT "] : []),
        ...(["pg", "cockroachDb", "duckDb", "clickHouse"].includes(e.dialect) ? ["SELECT DISTINCT ON (id) "] : [])];
      for (const h of heads) {
        if (!h.includes("ROOT")) expect(labels(e, `${h}* F|`), h).toContain("FROM");
        expect(labels(e, `${h}status A|`)[0], h).toBe("AS");
        expect(labels(e, `${h}status F|`), h).toContain("FROM");
        expect(values(e, `${h}s| FROM orders`).map((l) => l.toLowerCase()), h).toContain("status");
      }
    });

    it(`${e.name}: a window after a call`, () => {
      const calls = ["sum(total)", "count (*)", ...(["pg", "cockroachDb", "duckDb", "sqlite"].includes(e.dialect) ? ["count(*) FILTER (WHERE id > 1)"] : []),
        ...(["tsql", "oracle"].includes(e.dialect) ? ["first_value(id) IGNORE NULLS", "percentile_cont(0.5) WITHIN GROUP (ORDER BY id)"] : []),
        ...(e.dialect === "oracle" ? ["max(id) KEEP (DENSE_RANK LAST ORDER BY id)"] : [])];
      for (const c of calls) {
        expect(labels(e, `SELECT ${c} O|`), c).toContain("OVER");
        expect(labels(e, `SELECT ${c} O|`)[0], c).toMatch(/^O(VER|R)/);
      }
    });

    it(`${e.name}: a column named like a clause's word`, () => {
      for (const name of ["offset", "window", "rows", "range", "first", "last"]) {
        expect(all(e, `SELECT id, ${name}, status F|`), name).toContain("FROM");
        expect(labels(e, `SELECT id FROM orders ORDER BY ${name} D|`), name).toContain("DESC");
        expect(labels(e, `SELECT id FROM orders ORDER BY id DESC, ${name} A|`), name).toContain("ASC");
        for (const k of ["ORDER BY", "AND"]) expect(all(e, `SELECT id FROM orders WHERE ${name} > 1 ${k.slice(0, 2)}|`), `${name} ${k}`).toContain(k);
        expect(all(e, `SELECT ${name} FROM o|`), name).toContain(TABLE(e));
      }
    });

    it(`${e.name}: an unclosed parenthesis or CASE leaves the later clauses`, () => {
      for (const open of ["SELECT sum(total", "SELECT (id + 1", "SELECT CASE WHEN id = 1 THEN 2"]) {
        expect(all(e, `${open} FROM orders W|`), open).toContain("WHERE");
        expect(all(e, `${open}\nFROM orders\nWHERE status = 1\nG|`), open).toContain("GROUP BY");
        expect(all(e, `${open}\nFROM orders\nWHERE status = 1\nO|`), open).toContain("ORDER BY");
      }
    });

    it(`${e.name}: NOT after a value`, () => {
      const more: Partial<Record<Dialect, string[]>> = { mySql: ["REGEXP", "RLIKE"], sqlite: ["GLOB", "REGEXP", "MATCH", "NULL"], pg: ["ILIKE", "SIMILAR TO"], cockroachDb: ["ILIKE", "SIMILAR TO"], duckDb: ["ILIKE", "SIMILAR TO", "GLOB"], clickHouse: ["ILIKE"] };
      expect(labels(e, "SELECT id FROM orders o WHERE o.status NOT |")).toEqual(expect.arrayContaining(["IN", "LIKE", "BETWEEN", ...(more[e.dialect] ?? [])]));
    });

    it(`${e.name}: UPDATE and DELETE have no GROUP BY, HAVING or UNION`, () => {
      for (const sql of ["UPDATE orders SET status = 1 WHERE orders.id = 1 |", "DELETE FROM orders WHERE orders.id = 1 |"]) for (const k of ["GROUP BY", "HAVING", "UNION", "UNION ALL", "WINDOW", "FOR UPDATE"]) expect(keywords(e, sql), `${sql} ${k}`).not.toContain(k);
    });
  }

  it("SQL Server: the next statement on a new line, without a ;", () => {
    const [ms] = by("SQL Server");
    for (const before of ["DECLARE @a INT = 1", "DECLARE @a INT", "SET NOCOUNT ON", "SET ANSI_NULLS OFF", "PRINT 'x'", "EXEC p", "SET @a = 1", "SELECT id FROM orders WHERE id = 1", "UPDATE orders SET status = 1 WHERE id = 1", "INSERT INTO orders (id) VALUES (1)", "IF @a = 1", "COMMIT"]) {
      expect(all(ms, `${before}\nSEL|`)[0], before).toMatch(/^SELECT/);
      expect(all(ms, `${before}\nS|`)[0], before).toMatch(/^SELECT/);
      for (const k of ["IF", "PRINT", "WHILE", "DECLARE", "UPDATE"]) expect(all(ms, `${before}\n${k.slice(0, 2)}|`).slice(0, 5), `${before} ${k}`).toContain(k);
    }
    // What continues the statement and starts the same stays first.
    expect(all(ms, "SELECT id FROM orders WHERE id = 1\nU|")[0]).toBe("UNION");
  });

  it("a block's words on the same line", () => {
    expect(all(one("PostgreSQL"), "DO $$ BEGIN WHILE v < 10 L|")).toContain("LOOP");
    expect(all(one("PostgreSQL"), "DO $$ BEGIN FOR r IN SELECT id FROM orders L|")).toContain("LOOP");
    expect(all(one("SQLite"), "CREATE TRIGGER t AFTER INSERT ON orders W|")).toContain("WHEN");
    expect(all(one("SQLite"), "CREATE TRIGGER t AFTER INSERT ON orders WHEN NEW.id > 1 B|")).toContain("BEGIN");
    expect(all(one("Oracle"), "INSERT ALL INTO tags (id) VALUES (1) INTO customers (id) VALUES (2) S|")[0]).toBe("SELECT");
  });

  it("AS after a type of two words, a time zone, a unit; AND after them", () => {
    for (const e of by("PostgreSQL", "CockroachDB")) for (const v of ["id::double precision", "id::timestamp with time zone", "id AT TIME ZONE tz", "sum(id)::double precision"]) expect(labels(e, `SELECT ${v} A|`)[0], v).toBe("AS");
    for (const e of by("MySQL", "TiDB")) expect(labels(e, "SELECT NOW() + INTERVAL (id) HOUR A|")[0], e.name).toBe("AS");
    for (const e of by("PostgreSQL", "CockroachDB")) expect(labels(e, "SELECT 1 FROM orders o WHERE o.id::double precision A|"), e.name).toContain("AND");
    expect(labels(one("DuckDB"), "SELECT {'a': 1} A|")[0]).toBe("AS");
  });

  it("WITH at a query's end", () => {
    const [pg] = by("PostgreSQL");
    expect(all(pg, "CREATE VIEW v AS SELECT id FROM orders W|")).toContain("WITH");
    expect(labels(pg, "CREATE VIEW v AS SELECT id FROM orders WITH C|")[0]).toBe("CHECK OPTION");
    expect(labels(pg, "CREATE TABLE t AS SELECT id FROM orders WITH N|")[0]).toBe("NO DATA");
    expect(labels(pg, "SELECT 1 FROM unnest(a) WITH O|")[0]).toBe("ORDINALITY");
    expect(labels(one("ClickHouse"), "SELECT id FROM orders LIMIT 5 WITH T|")[0]).toBe("TIES");
  });

  it("the rest of the review", () => {
    const [ch] = by("ClickHouse"), [pg] = by("PostgreSQL");
    expect(labels(ch, "DELETE FROM orders O|")[0]).toBe("ON CLUSTER");
    expect(labels(ch, "ALTER TABLE orders UPDATE status = 'x' W|")[0]).toBe("WHERE");
    expect(values(pg, "SELECT substring(status FROM 1 FOR i|) FROM orders")).toContain("id");
    for (const e of by("SQL Server", "Oracle", "PostgreSQL", "DuckDB")) expect(all(e, "MERGE INTO orders t\nU|")[0], e.name).toBe("USING");
    expect(labels(pg, "MERGE INTO orders t USING tags s ON t.id = s.id WHEN MATCHED THEN DO|")).toContain("DO NOTHING");
    for (const e of by("PostgreSQL", "SQLite", "DuckDB", "MySQL", "CockroachDB", "TiDB")) expect(labels(e, "SELECT id FROM orders UNION ALL V|"), e.name).toContain("VALUES");
    // AS OF whose value is still to come.
    for (const [e, as] of [[one("TiDB"), "TIMESTAMP"], [one("Oracle"), "TIMESTAMP"], [one("CockroachDB"), "SYSTEM TIME"]] as const) {
      expect(values(e, `SELECT s| FROM orders AS OF ${as}  WHERE id = 1`).map((l) => l.toLowerCase()), e.name).toContain("status");
      expect(items(e, `SELECT id FROM orders AS OF ${as} n|`).items.some((i) => i.kind === "func"), e.name).toBe(true);
    }
    expect(labels(one("CockroachDB"), "SELECT id FROM orders o A|")[0]).toBe("AS OF SYSTEM TIME");
  });

  const one = (name: string) => by(name)[0];
});

// A second fresh reviewer's 392 statements (2026-12-16): the rules were wrong about a valid word once more. So a keyword is
// never left out, only ranked, and one that cannot come there stands at the very bottom, below every name.
describe("a keyword is ranked, never left out", () => {
  const one = (name: string) => by(name)[0];
  const top = (e: E, marked: string, n = 5) => all(e, marked).slice(0, n);

  for (const e of ENGINES) {
    it(`${e.name}: the clause's words stay wherever names may go, below all of them`, () => {
      // [the place, a word that cannot come there by the rules, whether its names are left out]
      for (const [sql, word, names] of [
        ["SELECT o.id FROM orders o WHERE o.id = 1 |", "WHEN", false], ["SELECT 1 FROM orders o |", "ON", false], ["SELECT 1 FROM orders o ORDER BY o.id DESC |", "ASC", false],
        ["UPDATE orders SET status = 1 WHERE orders.id = 1 |", "GROUP BY", false], ["SELECT 1 FROM orders o GROUP |", "HAVING", false], ["SELECT 1 FROM orders o LEFT |", "WHERE", false],
        ["SELECT 1 FROM orders o WHERE |", "GROUP BY", true], ["SELECT 1 FROM orders o WHERE o.id = |", "ORDER BY", true],
      ] as const) {
        const rows = items(e, sql).items, at = rows.findIndex((i) => i.label === word);
        expect(at, `${sql} ${word}`).toBeGreaterThanOrEqual(0);
        expect(rows[at].sortText![0], sql).toBe("6");
        expect(rows.slice(at).filter((i) => i.kind !== "keyword").map((i) => i.label), sql).toEqual([]);
        expect(rows.some((i) => i.kind === "column"), sql).toBe(names);
      }
      // The whole list of the clause is there, however much of the statement is understood.
      const anywhere = (sql: string) => all(e, sql);
      for (const k of ["WHERE", "GROUP BY", "ORDER BY", "HAVING", "UNION ALL"]) expect(anywhere("SELECT 1 FROM orders o JOIN customers c ON c.id = o.id GROUP BY o.id ORDER BY o.id |").concat(anywhere("SELECT 1 FROM orders o |")), k).toContain(k);
    });

    it(`${e.name}: the condition of the other join, after the first one's`, () => {
      for (const sql of ["SELECT 1 FROM orders o JOIN customers c JOIN tags t ON t.id = c.id O|", "SELECT 1 FROM orders o LEFT JOIN customers c INNER JOIN tags t ON t.id = c.id O|"]) expect(top(e, sql, 4), sql).toContain("ON");
      expect(values(e, "SELECT 1 FROM orders o JOIN customers c JOIN tags t ON t.id = c.id ON |").map((l) => l.toLowerCase())).toContain("c.id");
      // Every join has its condition: no third ON.
      expect(keywords(e, "SELECT 1 FROM orders o JOIN customers c JOIN tags t ON t.id = c.id ON c.id = o.id |")).not.toContain("ON");
    });

    it(`${e.name}: one comparison is a whole condition`, () => {
      for (const sql of ["SELECT 1 FROM orders o WHERE o.id = 1 |", "SELECT 1 FROM orders o JOIN customers c ON c.id = o.id |", "SELECT 1 FROM orders o WHERE o.id = 1 AND o.status LIKE 'x' |"]) {
        expect(keywords(e, sql), sql).toEqual(expect.arrayContaining(["AND", "OR"]));
        for (const k of ["IN", "LIKE", "BETWEEN", "IS NULL"]) expect([keywords(e, sql).includes(k), all(e, sql).includes(k)], `${sql} ${k}`).toEqual([false, true]);
      }
      for (const sql of ["SELECT 1 FROM orders o WHERE o.id = 1 AND o.status |", "SELECT 1 FROM orders o WHERE o.status |"]) expect(keywords(e, sql), sql).toEqual(expect.arrayContaining(["IN", "LIKE", "IS NULL"]));
    });
  }

  it("the upsert after an INSERT's query", () => {
    const heads = ["INSERT INTO tags (id, label) SELECT c.id, c.email FROM customers c ", "INSERT INTO tags (id, label) SELECT id, email FROM customers ", "INSERT INTO tags (id, label) SELECT c.id, c.email FROM customers c JOIN orders o ON o.id = c.id ", "INSERT INTO tags (id, label) SELECT c.id, c.email FROM customers c WHERE c.id = 1 "];
    for (const [names, word, next] of [[["PostgreSQL", "CockroachDB", "SQLite", "DuckDB"], "ON CONFLICT", "CONFLICT"], [["MySQL", "TiDB"], "ON DUPLICATE KEY UPDATE", "DUPLICATE KEY UPDATE"]] as const) for (const e of by(...names)) for (const h of heads) {
      expect(top(e, `${h}O|`), `${e.name} ${h}`).toContain(word);
      expect(top(e, `${h}ON|`, 1), `${e.name} ${h}`).toEqual([word]);
      expect(top(e, `${h}ON |`, 1), `${e.name} ${h}`).toEqual([next]);
    }
    // Where the join still wants its condition, that is the ON.
    for (const e of by("PostgreSQL", "MySQL")) expect(keywords(e, "INSERT INTO tags (id) SELECT c.id FROM customers c JOIN orders o |").filter((l) => l.startsWith("ON")), e.name).toEqual(["ON"]);
    for (const e of by("SQL Server", "Oracle", "ClickHouse")) expect(all(e, `${heads[0]}O|`).filter((l) => /CONFLICT|DUPLICATE/.test(l)), e.name).toEqual([]);
  });

  it("ON and USING after a CROSS JOIN (MySQL, TiDB, SQLite)", () => {
    for (const e of by("MySQL", "TiDB", "SQLite")) {
      for (const t of ["customers c", "customers AS c"]) {
        expect(top(e, `SELECT 1 FROM orders o CROSS JOIN ${t} O|`, 2), e.name).toContain("ON");
        expect(top(e, `SELECT 1 FROM orders o CROSS JOIN ${t} U|`, 3), e.name).toContain("USING");
      }
      expect(values(e, "SELECT 1 FROM orders o CROSS JOIN customers c ON |"), e.name).toContain("c.id");
    }
  });

  it("ON after a JOIN in a DELETE's or a MERGE's USING", () => {
    for (const e of by("MySQL", "TiDB")) {
      expect(top(e, "DELETE FROM o USING orders o JOIN customers c O|", 2), e.name).toContain("ON");
      expect(keywords(e, "DELETE FROM o USING orders o JOIN customers c ON c.id = o.id |"), e.name).not.toContain("ON");
      // A join's own USING closes it.
      expect(keywords(e, "SELECT 1 FROM orders o JOIN customers c USING (id) |"), e.name).not.toContain("ON");
    }
    for (const e of by("PostgreSQL", "CockroachDB", "DuckDB")) expect(top(e, "DELETE FROM orders USING customers c JOIN tags t O|", 2), e.name).toContain("ON");
  });

  it("SQL Server's DELETE has a second FROM", () => {
    const ms = one("SQL Server");
    for (const sql of ["DELETE FROM orders F|", "DELETE FROM o F|", "DELETE orders F|", "DELETE FROM orders OUTPUT deleted.id F|"]) expect(top(ms, sql, 2), sql).toContain("FROM");
    expect(keywords(ms, "DELETE FROM orders FROM orders o |")).not.toContain("FROM");
    expect(values(ms, "DELETE FROM orders FROM |")).toContain("customers");
  });

  it("the clause after a list that ends with a comma (DuckDB, ClickHouse)", () => {
    for (const e of by("DuckDB", "ClickHouse")) {
      expect(top(e, "SELECT o.id, o.status, F|", 2), e.name).toContain("FROM");
      expect(top(e, "WITH a AS (SELECT id, status, F|", 2), e.name).toContain("FROM");
      for (const k of ["HAVING", "ORDER BY", "LIMIT", "QUALIFY"]) if (k !== "QUALIFY" || e.dialect === "duckDb") expect(top(e, `SELECT status FROM orders GROUP BY status, ${k[0]}|`), `${e.name} ${k}`).toContain(k);
      // Another column is still what a comma promises first, so nothing typed puts no clause on top (Tab takes the first row).
      for (const sql of ["SELECT o.id, | FROM orders o", "SELECT 1, |", "SELECT id, |", "SELECT DISTINCT |"]) expect(items(e, sql).items[0].kind, `${e.name} ${sql}`).not.toBe("keyword");
      expect(values(e, "SELECT o.s| FROM orders o"), e.name).toContain("status");
      expect(all(e, "SELECT id, s| FROM orders")[0], e.name).toBe("status");
    }
    for (const e of but("DuckDB", "ClickHouse")) expect(keywords(e, "SELECT o.id, F|"), e.name).not.toContain("FROM");
  });

  it("what a PL/pgSQL RETURN QUERY returns", () => {
    for (const e of by("PostgreSQL", "CockroachDB")) for (const at of ["S|", "SEL|", "\n  S|"]) expect(all(e, `CREATE FUNCTION f() RETURNS SETOF int LANGUAGE plpgsql AS $$ BEGIN\n  RETURN QUERY ${at}`)[0], e.name).toBe("SELECT");
    expect(all(one("PostgreSQL"), "CREATE FUNCTION f() RETURNS SETOF int LANGUAGE plpgsql AS $$ BEGIN\n  RETURN QUERY |")[0]).toBe("SELECT");
  });

  it("SQL Server: across a blank line another statement is likelier than UNION or IN, not than WHERE", () => {
    const ms = one("SQL Server");
    const before = (sql: string, first: string, second: string) => { const l = all(ms, sql); expect(l.indexOf(first), `${sql} ${first}`).toBeGreaterThanOrEqual(0); if (l.includes(second)) expect(l.indexOf(first), `${sql} ${first} < ${second}`).toBeLessThan(l.indexOf(second)); };
    for (const [typed, first, second] of [["I", "INSERT INTO", "IN"], ["I", "IF", "IS NULL"], ["U", "UPDATE", "UNION"], ["U", "UPDATE", "UNION ALL"], ["E", "EXEC", "EXCEPT"], ["I", "INSERT INTO", "INTERSECT"]]) for (const q of ["SELECT id FROM orders WHERE id = 1", "SELECT id FROM orders"]) before(`${q}\n\n${typed}|`, first, second);
    before("SELECT id FROM orders\n\nW|", "WHERE", "WHILE");
    before("SELECT id FROM orders\nU|", "UNION", "UPDATE"); // the next line goes on
  });

  it("MySQL's SOUNDS LIKE, DISTINCT ON, Oracle's GROUP BY after HAVING", () => {
    const my = one("MySQL"), tidb = one("TiDB"), ora = one("Oracle");
    for (const sql of ["SELECT o.status SO|", "SELECT 1 FROM orders o WHERE o.status SO|"]) {
      expect(all(my, sql)[0], sql).toBe("SOUNDS LIKE");
      expect(all(tidb, sql), sql).not.toContain("SOUNDS LIKE"); // it has none
    }
    expect(all(my, "SELECT o.status SOUNDS L|")[0]).toBe("LIKE");
    for (const e of by("PostgreSQL", "CockroachDB", "DuckDB", "ClickHouse")) expect(all(e, "SELECT DISTINCT O|")[0], e.name).toBe("ON");
    for (const e of by("SQL Server", "MySQL", "Oracle", "SQLite", "TiDB")) expect(keywords(e, "SELECT DISTINCT O|"), e.name).not.toContain("ON");
    expect(all(ora, "SELECT status FROM orders HAVING COUNT(*) > 1 G|")[0]).toBe("GROUP BY");
    expect(keywords(ora, "SELECT status FROM orders GROUP BY status HAVING COUNT(*) > 1 |")).not.toContain("GROUP BY");
    for (const e of but("Oracle")) expect(keywords(e, "SELECT status FROM orders HAVING COUNT(*) > 1 |"), e.name).not.toContain("GROUP BY");
  });
});
