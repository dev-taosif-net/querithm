// What a column's row says and where it stands (completion Phase 2 C5), per engine: type, NULL / NOT NULL, PK and the
// source, and in a subquery the columns of its own FROM above the outer query's. Tier 2 says the same: Tier2ColumnRowTests.cs.
import { describe, expect, it } from "vitest";
import type { CompletionItem, Dialect, Engine, SchemaSnapshot, SnapObject } from "../../../ipc/contract";
import { complete } from "../complete";
import { mergeTiers, wordRange } from "../list";
import { buildSchemaIndex } from "../schemaIndex";

const ENGINES: { name: string; dialect: Dialect; engine: Engine; schema: string }[] = [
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

for (const e of ENGINES) {
  const N = (s: string) => (e.dialect === "oracle" ? s.toUpperCase() : s);
  const table = (id: number, name: string, ...cols: [string, string, boolean][]): SnapObject => ({
    id, schema: e.schema, name: N(name), kind: "table", columns: cols.map(([c, type, nullable], i) => ({ name: N(c), type, nullable, identity: false, computed: false, pk: i === 0, ordinal: i + 1 })),
  });
  const snapshot: SchemaSnapshot = {
    profileId: "p", database: "shop", status: "fresh",
    fks: [{ name: "fk", parent: 1, referenced: 2, columns: [{ parent: N("customer_id"), referenced: N("id") }] }] as SchemaSnapshot["fks"],
    objects: [table(1, "orders", ["id", "int", false], ["customer_id", "int", false], ["status", "text", true]), table(2, "customers", ["id", "int", false], ["email", "text", true]), { ...table(3, "recent_orders", ["id", "int", true]), kind: "view" }],
  };
  const schema = buildSchemaIndex(snapshot, e.dialect, ["shop"], e.dialect === "oracle" ? "APP" : null);
  const run = (marked: string) => {
    const at = marked.indexOf("|");
    return complete({ text: marked.slice(0, at) + marked.slice(at + 1), offset: at, dialect: e.dialect, engine: e.engine, schema });
  };
  const detail = (marked: string, label: string) => run(marked).items.find((i) => i.label.toLowerCase() === label)?.detail;
  const orders = N(`${e.schema === "APP" ? "app" : e.schema}.orders`);

  describe(`${e.name}: a column's row`, () => {
    it("says type, NULL or NOT NULL, PK, the foreign key and the source", () => {
      expect(detail("SELECT | FROM orders o", "o.id")).toBe(`int NOT NULL PK · o: ${orders}`);
      expect(detail("SELECT | FROM orders o", "o.status")).toBe(`text NULL · o: ${orders}`);
      expect(detail("SELECT | FROM orders o", "o.customer_id")).toBe(`int NOT NULL FK→${N("customers")} · o: ${orders}`);
      expect(detail("SELECT | FROM orders", "status")).toBe(`text NULL · ${orders}`);
      expect(detail("SELECT o.| FROM orders o", "status")).toBe(`text NULL · o: ${orders}`);
    });

    it("says NULL of a view's column only where the catalog knows", () => {
      const view = `v: ${N(`${e.schema === "APP" ? "app" : e.schema}.recent_orders`)}`;
      // PostgreSQL and CockroachDB keep no NOT NULL for one.
      expect(detail("SELECT | FROM recent_orders v", "v.id")).toBe(`${["pg", "cockroachDb"].includes(e.dialect) ? "int" : "int NULL"} PK · ${view}`);
    });

    it("says no NULL or NOT NULL of a CTE's or a derived table's column", () => {
      expect(detail("WITH recent AS (SELECT id, status FROM orders) SELECT | FROM recent r", "r.status")).toBe("r: CTE recent");
      expect(detail("WITH recent AS (SELECT * FROM orders) SELECT | FROM recent", "status")).toBe("text · CTE recent");
      expect(detail("SELECT | FROM (SELECT * FROM orders) d", "d.id")).toBe("int · d: derived table");
    });

    it("keeps the foreign key when tier 2 says the rest, and takes what only tier 2 knows", () => {
      const merged = (marked: string, item: Partial<CompletionItem>) => {
        const at = marked.indexOf("|"), text = marked.slice(0, at) + marked.slice(at + 1), result = run(marked);
        const { rows } = mergeTiers({ text, offset: at, result, range: wordRange(text, at, e.dialect, result.context), schema, keywordText: (l) => l,
          tier2: [{ label: "", kind: "column", isSnippet: false, ...item } as CompletionItem] });
        return [...rows.values()].find((r) => r.label === item.label)?.detail;
      };
      const label = `o.${N("customer_id")}`;
      expect(merged("SELECT | FROM orders o", { label, detail: `int NOT NULL · o: ${orders}` })).toBe(`int NOT NULL FK→${N("customers")} · o: ${orders}`);
      // Oracle's tier 2 writes the alias as the server folds it.
      expect(merged("SELECT | FROM orders o", { label, detail: `int NOT NULL · O: ${orders}` })).toBe(`int NOT NULL FK→${N("customers")} · o: ${orders}`);
      // A type the script changed above is tier 2's to say.
      expect(merged("SELECT | FROM orders o", { label, detail: `bigint · o: ${orders}` })).toBe(`bigint · o: ${orders}`);
      expect(merged("WITH recent AS (SELECT id, status FROM orders) SELECT | FROM recent r", { label: "r.status", detail: "text · r: CTE recent" })).toBe("text · r: CTE recent");
    });
  });

  // Suggestion rows as a table: the same text in two cells, the type beside the name and the rest at the right.
  describe(`${e.name}: a column's row as a table`, () => {
    const cells = (marked: string, label: string) => run(marked).items.find((i) => i.label.toLowerCase() === label)?.cells;
    const view = `v: ${N(`${e.schema === "APP" ? "app" : e.schema}.recent_orders`)}`;

    it("puts the type in the first cell and the key, nulls, foreign key and source in the second", () => {
      expect(cells("SELECT | FROM orders o", "o.id")).toEqual({ mid: "int", end: `PK · o: ${orders}` });
      expect(cells("SELECT | FROM orders o", "o.status")).toEqual({ mid: "text", end: `null · o: ${orders}` });
      expect(cells("SELECT | FROM orders o", "o.customer_id")).toEqual({ mid: "int", end: `not null · FK→${N("customers")} · o: ${orders}` });
      expect(cells("SELECT | FROM recent_orders v", "v.id")).toEqual({ mid: "int", end: `${["pg", "cockroachDb"].includes(e.dialect) ? "PK" : "PK · null"} · ${view}` });
      expect(cells("WITH recent AS (SELECT * FROM orders) SELECT | FROM recent", "status")).toEqual({ mid: "text", end: "CTE recent" });
    });

    it("a column whose type is not known has no cells: its row shows the source alone, as before", () => {
      expect(cells("WITH recent AS (SELECT id, status FROM orders) SELECT | FROM recent r", "r.status")).toBeUndefined();
    });

    it("a table's row: its kind, then its schema and size", () => {
      const at = "SELECT * FROM ord|";
      const row = run(at).items.find((i) => i.label.toLowerCase().endsWith("orders") && i.kind === "table");
      expect(row?.cells?.mid).toBe("table");
      expect(row?.cells?.end).toMatch(/3 cols$/);
    });

    it("tier 2's text is split again into the type and the rest, as tier 1's", () => {
      const merged = (marked: string, item: Partial<CompletionItem>) => {
        const at = marked.indexOf("|"), text = marked.slice(0, at) + marked.slice(at + 1), result = run(marked);
        const { rows } = mergeTiers({ text, offset: at, result, range: wordRange(text, at, e.dialect, result.context), schema, keywordText: (l) => l,
          tier2: [{ label: "", kind: "column", isSnippet: false, ...item } as CompletionItem] });
        const r = [...rows.values()].find((x) => x.label === item.label);
        return r && { labelDetail: r.labelDetail, description: r.description, detail: r.detail };
      };
      const label = `o.${N("customer_id")}`;
      // Tier 1 says more (its foreign key): its own cells stay.
      expect(merged("SELECT | FROM orders o", { label, detail: `int NOT NULL · o: ${orders}` }))
        .toEqual({ labelDetail: "int", description: `not null · FK→${N("customers")} · o: ${orders}`, detail: `int NOT NULL FK→${N("customers")} · o: ${orders}` });
      // A type the script changed, nulls unknown (as a CTE's column): the type, then the source.
      expect(merged("SELECT | FROM orders o", { label, detail: `bigint · o: ${orders}` })).toEqual({ labelDetail: "bigint", description: `o: ${orders}`, detail: `bigint · o: ${orders}` });
      // A column only tier 2 knows, with its nulls and key: split.
      expect(merged("SELECT | FROM orders o", { label: "o.extra", detail: `nvarchar(20) NOT NULL PK · o: ${orders}` }))
        .toEqual({ labelDetail: "nvarchar(20)", description: `PK · o: ${orders}`, detail: `nvarchar(20) NOT NULL PK · o: ${orders}` });
    });
  });

  describe(`${e.name}: a subquery's own columns come first`, () => {
    const columns = (marked: string) => run(marked).items.filter((i) => i.kind === "column").map((i) => i.label.toLowerCase());
    const own = ["c.id", "c.email"], outer = ["o.id", "o.customer_id", "o.status"];

    it("above the outer query's, before its FROM is typed or after", () => {
      for (const sql of ["SELECT * FROM orders o WHERE o.customer_id IN (SELECT | FROM customers c)", "SELECT * FROM orders o WHERE EXISTS (SELECT 1 FROM customers c WHERE |)", "SELECT (SELECT | FROM customers c) FROM orders o",
        "SELECT * FROM orders o WHERE o.id IN (SELECT c.id FROM customers c WHERE c.id = 1 AND |)"]) {
        const at = columns(sql);
        expect(at.slice(0, 2).sort(), sql).toEqual([...own].sort());
        expect(at.slice(2).sort(), sql).toEqual([...outer].sort());
      }
    });

    it("with a letter typed, and above the outer query's names too", () => {
      expect(columns("SELECT * FROM orders o WHERE o.customer_id IN (SELECT i| FROM customers c)").slice(0, 2)).toEqual(["c.id", "o.id"]);
      const kinds = run("SELECT * FROM orders o WHERE EXISTS (SELECT 1 FROM customers c WHERE |)").items.map((i) => i.label.toLowerCase());
      expect(kinds.indexOf("c")).toBeLessThan(kinds.indexOf("o.id"));
      expect(kinds.indexOf("c")).toBeLessThan(kinds.indexOf("o"));
    });

    it("the outer query's alone where the subquery has no table yet, and as before without a subquery", () => {
      expect(columns("SELECT * FROM orders o WHERE o.customer_id IN (SELECT |)").slice(0, 1)).toEqual(["o.id"]);
      expect(columns("SELECT * FROM orders o JOIN customers c ON |").sort()).toEqual([...own, ...outer].sort());
    });

    it("functions keep their place above the column picker without a subquery", () => {
      const items = run("SELECT o.id, c| FROM orders o").items;
      expect(items.findIndex((i) => i.kind === "func")).toBeLessThan(items.findIndex((i) => i.label === "Pick columns…"));
    });

    it("the same two levels down", () => {
      const at = columns("SELECT * FROM orders a WHERE EXISTS (SELECT 1 FROM orders b WHERE b.id IN (SELECT | FROM customers c))");
      expect(at.slice(0, 2).sort()).toEqual([...own].sort());
    });
  });
}
