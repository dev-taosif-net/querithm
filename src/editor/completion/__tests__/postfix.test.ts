// Postfix completion (completion Phase 2 slice 6): `Total.sum` → `SUM(Total)`, on every engine, only for a name, variable,
// call or group that is an operand, only where the result can stand, and always below the list's real rows.
import { describe, expect, it } from "vitest";
import type { Dialect } from "../../../ipc/contract";
import { complete } from "../complete";
import { asksTier2, mergeTiers, offersSnippets, postfixRows, wordRange } from "../list";
import { buildSchemaIndex } from "../schemaIndex";
import type { SchemaIndex } from "../types";
import { monacoOrder } from "../../../../scripts/bench/completion/replay";
import { expandSnippet } from "../../../../scripts/bench/completion/judge";
import { at } from "./fixture";

const DIALECTS: Dialect[] = ["tsql", "pg", "mySql", "oracle", "sqlite", "duckDb", "clickHouse", "cockroachDb"];
const SCHEMA: Record<Dialect, string> = { tsql: "dbo", pg: "public", mySql: "shop", oracle: "APP", sqlite: "main", duckDb: "main", clickHouse: "shop", cockroachDb: "public", cql: "shop" };
const N = (d: Dialect, s: string) => (d === "oracle" ? s.toUpperCase() : s);

function index(d: Dialect): SchemaIndex {
  const table = (id: number, name: string, columns: string[]) => ({
    id, schema: SCHEMA[d], name: N(d, name), kind: "table" as const,
    columns: columns.map((c, i) => ({ name: N(d, c), type: "int", nullable: true, identity: false, computed: false, pk: false, ordinal: i + 1 })),
  });
  return buildSchemaIndex({ profileId: "p", database: "shop", status: "fresh", fks: [], objects: [table(1, "orders", ["id", "total", "status", "counted", "Odd Name"]), table(2, "status", ["code"])] }, d, ["shop"], "APP");
}

/** The postfix words offered, and each one's result put in the text. */
function words(d: Dialect, sql: string): Map<string, string> {
  const { text, offset } = at(sql);
  const r = complete({ text, offset, dialect: d, schema: index(d) });
  return new Map(postfixRows(r, d, (k) => k).map((row) => [row.label, text.slice(0, row.replaceFrom) + expandSnippet(row.insertText).text + text.slice(offset)]));
}
const VALUE = ["cast", "coalesce"], AGG = ["avg", "count", "max", "min", "sum"], COND = ["between", "in", "isnull", "like", "notnull"];
const offered = (d: Dialect, sql: string) => [...words(d, sql).keys()].sort();
const sorted = (...w: string[][]) => w.flat().sort();

describe.each(DIALECTS)("%s", (d) => {
  it("rewrites a column by the place it stands in", () => {
    expect(offered(d, "SELECT total.| FROM orders")).toEqual(sorted(VALUE, AGG));
    expect(offered(d, "SELECT id, o.total.| FROM orders o")).toEqual(sorted(VALUE, AGG));
    expect(offered(d, "SELECT id FROM orders WHERE total.|")).toEqual(sorted(VALUE, COND));
    expect(offered(d, "SELECT id FROM orders o WHERE id = 1 AND (o.total.|)")).toEqual(sorted(VALUE, COND));
    expect(offered(d, "SELECT id FROM orders GROUP BY total.|")).toEqual(VALUE);
    expect(offered(d, "SELECT id FROM orders ORDER BY id, total.|")).toEqual(sorted(VALUE, AGG, ["desc"]));
    expect(words(d, "SELECT total.su| FROM orders").get("sum")).toBe("SELECT SUM(total) FROM orders");
    expect(words(d, "SELECT * FROM orders o WHERE o.total.isn|").get("isnull")).toBe("SELECT * FROM orders o WHERE o.total IS NULL");
    expect(words(d, "SELECT * FROM orders ORDER BY total.desc|").get("desc")).toBe("SELECT * FROM orders ORDER BY total DESC");
    expect(words(d, "SELECT * FROM orders WHERE total.betw|").get("between")).toBe("SELECT * FROM orders WHERE total BETWEEN low AND high");
    expect(words(d, "SELECT * FROM orders WHERE id = total.coa|").get("coalesce")).toBe("SELECT * FROM orders WHERE id = COALESCE(total, 0)");
  });

  it("takes a whole call, nested or over two lines, and a group", () => {
    expect(words(d, "SELECT ROUND(ABS(total), 2).sum| FROM orders").get("sum")).toBe("SELECT SUM(ROUND(ABS(total), 2)) FROM orders");
    expect(words(d, "SELECT (total + id).sum| FROM orders").get("sum")).toBe("SELECT SUM((total + id)) FROM orders");
    expect(words(d, "SELECT ROUND(total,\n  2).sum| FROM orders").get("sum")).toBe("SELECT SUM(ROUND(total,\n  2)) FROM orders");
    expect(words(d, "SELECT * FROM orders WHERE ABS(total).in|").get("in")).toBe("SELECT * FROM orders WHERE ABS(total) IN ()");
    // An aggregate is not put in another one.
    expect(offered(d, "SELECT SUM(total).| FROM orders")).toEqual(VALUE);
    expect(offered(d, "SELECT SUM(total.|) FROM orders")).toEqual(VALUE);
  });

  it("takes a quoted name as it is written", () => {
    const q = d === "tsql" || d === "sqlite" ? "[Odd Name]" : d === "mySql" || d === "clickHouse" ? "`Odd Name`" : d === "oracle" ? "\"ODD NAME\"" : "\"Odd Name\"";
    expect(words(d, `SELECT ${q}.sum| FROM orders`).get("sum")).toBe(`SELECT SUM(${q}) FROM orders`);
    expect(words(d, `SELECT o.${q}.sum| FROM orders o`).get("sum")).toBe(`SELECT SUM(o.${q}) FROM orders o`);
  });

  it("a table's name that is the whole statement becomes a SELECT", () => {
    const name = `${SCHEMA[d].toLowerCase()}.orders`;
    expect(offered(d, "orders.|")).toEqual(["count", "select"]);
    expect(words(d, `SELECT 1;\n${name}.sel|`).get("select")).toBe(`SELECT 1;\nSELECT *\nFROM ${name};`);
    expect(words(d, `${name}.count|;\nSELECT 1`).get("count")).toBe(`SELECT COUNT(*)\nFROM ${name};\nSELECT 1`);
    expect(offered(d, "nowhere.|")).toEqual([]);
    expect(offered(d, "SELECT * FROM orders JOIN orders.|")).toEqual([]);
  });

  it("offers nothing where the dot means a name, or the result cannot stand", () => {
    for (const sql of [
      "SELECT o.| FROM orders o", "SELECT orders.| FROM orders", "SELECT nothing.| FROM orders", "SELECT status.| FROM status", // a table's columns
      "SELECT * FROM orders WHERE total.| = 1", "SELECT total.|(1) FROM orders", "SELECT id + 1 total.| FROM orders",
      "UPDATE orders SET total.| = 1", "UPDATE orders SET id = 1, total.|", "INSERT INTO orders (total.|", "SELECT * FROM orders AS total.|",
      "SELECT * FROM orders WHERE id IN (1, 2).|", "SELECT COUNT(*) OVER (ORDER BY id).| FROM orders", "SELECT * FROM orders WHERE (id = 1).|", "SELECT 'total.|' FROM orders", "SELECT 1.| FROM orders", "SELECT total.su|m FROM orders",
    ]) expect(offered(d, sql), sql).toEqual([]);
  });

  it("offers a condition only where one can stand, and an aggregate only where one can", () => {
    const cond = (sql: string) => offered(d, sql).includes("isnull"), agg = (sql: string) => offered(d, sql).includes("sum");
    for (const sql of ["SELECT CASE WHEN total.| THEN 1 END FROM orders", "SELECT * FROM orders o JOIN orders p ON o.total.|", "SELECT id FROM orders GROUP BY id HAVING total.|", "SELECT * FROM orders WHERE id BETWEEN 1 AND 2 AND total.|", "SELECT * FROM orders WHERE NOT total.|", "SELECT * FROM orders WHERE NOT (id = 1 OR total.|)"]) expect(cond(sql), sql).toBe(true);
    for (const sql of ["SELECT total.| FROM orders", "SELECT * FROM orders WHERE id BETWEEN 1 AND total.|", "SELECT * FROM orders WHERE id = total.|", "SELECT * FROM orders WHERE ABS(total.|)", "SELECT CASE id WHEN total.| THEN 1 END FROM orders", "SELECT * FROM orders WHERE id IN (total.|)"]) expect(cond(sql), sql).toBe(false);
    for (const sql of ["SELECT id, total.| FROM orders", "SELECT CASE WHEN id = 1 THEN total.| END FROM orders", "SELECT COALESCE(total.|, 0) FROM orders", "SELECT id FROM orders GROUP BY id HAVING total.|"]) expect(agg(sql), sql).toBe(true);
    for (const sql of ["SELECT * FROM orders WHERE total.|", "SELECT ROW_NUMBER() OVER (ORDER BY total.|) FROM orders", "SELECT id FROM orders GROUP BY total.|", "SELECT * FROM orders o JOIN orders p ON o.total.|"]) expect(agg(sql), sql).toBe(false);
    // `desc` once, and only on an item of its own; a select-list alias takes nothing else.
    expect(offered(d, "SELECT * FROM orders ORDER BY total.| DESC")).not.toContain("desc");
    expect(offered(d, "SELECT * FROM orders ORDER BY ABS(total.|)")).not.toContain("desc");
    expect(offered(d, "SELECT id AS n FROM orders ORDER BY n.|")).toEqual(["desc"]);
  });

  it("a real name is always above the postfix words, and an answer that is still out is waited for by the caller", () => {
    // In `orders o JOIN status …` the typed `status.co` is the table status' column code; here both fit: a qualifier.
    const { text, offset } = at("SELECT status.co| FROM orders, status");
    const result = complete({ text, offset, dialect: d, schema: index(d) });
    expect(postfixRows(result, d, (k) => k)).toEqual([]);
    // Tier 2's names for the same word (here: a composite's field) against the postfix words.
    const p = at("SELECT total.co| FROM orders");
    const r = complete({ text: p.text, offset: p.offset, dialect: d, schema: index(d) });
    const range = wordRange(p.text, p.offset, d, r.context);
    const { rows } = mergeTiers({ text: p.text, offset: p.offset, result: r, range, tier2: [{ label: "xcounter", kind: "column" }, { label: "cost", kind: "column" }] as never, schema: null, keywordText: (k) => k });
    const order = monacoOrder([...postfixRows(r, d, (k) => k), ...rows.values()], p.text.slice(range.start, p.offset)).map((x) => `${x.kind} ${x.label}`);
    expect(order).toEqual(["column cost", "column xcounter", "snippet count", "snippet coalesce"]);
  });
});

describe("postfix", () => {
  it("SQL Server: a table's name on a new line after a finished statement, which needs no `;`", () => {
    for (const before of ["SELECT 1\n", "SELECT * FROM orders\n", "SELECT * FROM orders o WHERE id = 1\n\n", "EXEC dbo.p 'x'\n", "SELECT COUNT(*) FROM orders WHERE id IN (1)\n", "SET @x = @y\n", "SELECT 1 AS [a]\n", "BEGIN\n"])
      expect(words("tsql", `${before}dbo.orders.sel|`).get("select"), before).toBe(`${before}SELECT *\nFROM dbo.orders;`);
    // Not certain: the statement goes on, or the name is on its line.
    for (const before of ["SELECT * FROM orders JOIN\n", "SELECT * FROM\n", "SELECT id,\n", "SELECT id +\n", "MERGE orders USING\n", "SELECT * FROM orders o CROSS APPLY\n", "SELECT 1 ", "SET NOCOUNT ON\n", "SELECT *\n"])
      expect(offered("tsql", `${before}dbo.orders.sel|`), before).not.toContain("select");
    for (const d of DIALECTS) if (d !== "tsql") expect(offered(d, "SELECT 1\norders.sel|"), d).toEqual([]);
  });

  it("SQL Server and MySQL variables", () => {
    expect(words("tsql", "DECLARE @x int = 1; IF @x.isn|").get("isnull")).toBe("DECLARE @x int = 1; IF @x IS NULL");
    expect(offered("tsql", "DECLARE @x int = 1; SELECT @x.|")).toEqual(VALUE);
    expect(words("mySql", "SELECT @x.coa|").get("coalesce")).toBe("SELECT COALESCE(@x, 0)");
  });

  it.each<[Dialect, string]>([["tsql", "int"], ["pg", "integer"], ["mySql", "SIGNED"], ["oracle", "NUMBER"], ["sqlite", "INTEGER"], ["duckDb", "INTEGER"], ["clickHouse", "Int64"], ["cockroachDb", "INT8"]])("%s: CAST to a type it has", (d, type) =>
    expect(words(d, "SELECT total.cast| FROM orders").get("cast")).toBe(`SELECT CAST(total AS ${type}) FROM orders`));

  it("a routine's body is read on its own tokens", () => {
    expect(words("pg", "CREATE FUNCTION f() RETURNS int LANGUAGE sql AS $$ SELECT total.sum| FROM orders $$").get("sum")).toContain("SELECT SUM(total) FROM orders");
  });

  it("text that holds snippet characters stays as it is", () => {
    expect(words("pg", "SELECT CONCAT('$1 }', total).max| FROM orders").get("max")).toBe("SELECT MAX(CONCAT('$1 }', total)) FROM orders");
  });

  it("after a call or a group no name of the schema, no snippet and no question to tier 2", () => {
    const { text, offset } = at("SELECT ABS(total).c| FROM orders");
    const r = complete({ text, offset, dialect: "tsql", schema: index("tsql") });
    expect(r.items).toEqual([]);
    expect(asksTier2(r.context)).toBe(false);
    expect(offersSnippets(r.context, wordRange(text, offset, "tsql", r.context))).toBe(false);
  });
});
