// What a column of another table does to the query it is added to (completion Phase 2 slice 4), as whole queries: every row
// offered for the shapes below goes into one committed file, which the sidecar's AddedJoinsTests runs before and after on
// SQLite and DuckDB with seeded data (the same rows, the same values, the same order). This test owns the file: where the
// texts change it fails, and `UPDATE_ADDED_JOINS=1` writes them, for the .NET test to judge.
import { existsSync, readFileSync, writeFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";
import type { Dialect, SnapFk, SnapObject } from "../../../ipc/contract";
import { complete } from "../complete";
import { buildSchemaIndex } from "../schemaIndex";
import type { Tier1Item } from "../types";
import { at } from "./fixture";

const FILE = fileURLToPath(new URL("../../../../sidecar/Querithm.Tests/FileEngines/added-joins.json", import.meta.url));

/** Nearly every name is a column of several tables. `*` key, `?` may be NULL, `:d` a date, `:t` text. */
const TABLES: Record<string, string> = {
  cities: "id* name:t region:t status:t",
  customers: "id* made_on:d name:t email:t status:t total city_id? rate",
  orders: "id* made_on:d customer_id order_no total status:t name:t agent_id? rate",
  agents: "id* nickname:t name:t total level",
  order_lines: "id* order_id product_id? qty total",
  products: "id* title:t price status:t name:t total",
  receipts: "order_id* paid_on:d total",
  tags: "id* label:t region:t",
  notes: "id* agents_id remark:t total", // no key is declared: rows of it have no agent
};
const KEYS: [child: string, column: string, parent: string][] = [
  ["customers", "city_id", "cities"], ["orders", "customer_id", "customers"], ["orders", "agent_id", "agents"], ["order_lines", "order_id", "orders"], ["order_lines", "product_id", "products"], ["receipts", "order_id", "orders"],
];

/** `#` is the word typed, `T` its table, which has `id` and `total`. */
const ANY = [
  "SELECT id, total, # FROM T", "SELECT ALL id, # FROM T", "SELECT DISTINCT total, # FROM T", "SELECT id, # FROM T WHERE total > 10", "SELECT id, # FROM T x ORDER BY total, id", "SELECT id, # FROM T ORDER BY total DESC NULLS LAST, id",
  "SELECT *, # FROM T", "SELECT x.*, # FROM T x WHERE id > 2", "SELECT T.id, total, # FROM T", "SELECT id, # FROM T ORDER BY 1",
  "SELECT total AS id, # FROM T ORDER BY id", "SELECT total + 1 AS total, id, # FROM T ORDER BY total, id", "SELECT total AS t, # FROM T ORDER BY t", "SELECT total region, # FROM T ORDER BY region", "SELECT id AS total, # FROM T ORDER BY total + 1, T.id",
  "SELECT id AS total, # FROM T ORDER BY -total, T.id", "SELECT id AS i, # FROM T WHERE i > 1", "SELECT id AS total, # FROM T WHERE total > 1", "SELECT -id AS total, # FROM T ORDER BY ABS(total), T.id", "SELECT id, total AS status, # FROM T ORDER BY status, id",
  "SELECT total, COUNT(*), MAX(#) FROM T GROUP BY total", "SELECT total, MAX(#) FROM T GROUP BY total HAVING COUNT(id) > 1 ORDER BY total", "SELECT MAX(id) AS total, MAX(#) FROM T GROUP BY id % 3 HAVING total > 1 ORDER BY total",
  "SELECT COUNT(DISTINCT total), COUNT(total), SUM(id), MAX(#) FROM T", "SELECT COUNT(*), MAX(#) FROM T", "SELECT id, # FROM T WHERE id IN (SELECT id FROM tags)", "SELECT id, # FROM T WHERE total > (SELECT MIN(total) FROM agents)",
  "SELECT id, # FROM T WHERE EXISTS (SELECT 1 FROM tags g WHERE g.id = T.id)", "SELECT id, # FROM T WHERE id IN (SELECT g.id FROM tags g)", "SELECT x.id, # FROM T x WHERE EXISTS (SELECT 1 FROM tags WHERE tags.id = total / 10)", "SELECT x.id, # FROM T x WHERE (id, total) IN (SELECT y.id, y.total FROM T y)",
  "SELECT id, (SELECT label AS total FROM tags ORDER BY total DESC LIMIT 1), # FROM T", "SELECT id, (SELECT MAX(l.qty) AS total FROM order_lines l GROUP BY l.order_id HAVING total > 0 ORDER BY total LIMIT 1), # FROM T ORDER BY id",
  "SELECT id, (SELECT COUNT(*) FROM tags g GROUP BY g.region || '' ORDER BY COUNT(*) DESC LIMIT 1) AS n, # FROM T ORDER BY id", "SELECT x.id, (SELECT l.qty AS total FROM order_lines l ORDER BY total, l.id LIMIT 1) AS n, # FROM T x",
  "SELECT CASE WHEN total IS NULL THEN 0 ELSE total END, # FROM T", "SELECT CASE total WHEN 10 THEN id WHEN 20 THEN 0 ELSE -id END, # FROM T", "SELECT id, # FROM T ORDER BY id LIMIT 3", "SELECT id, # FROM T ORDER BY total, id LIMIT 3 OFFSET 1",
  "SELECT id, # FROM T WHERE total IS DISTINCT FROM id", "SELECT id, # FROM T WHERE total IS NOT NULL AND NOT id = 2", "SELECT id, # FROM T WHERE total BETWEEN 10 AND 30 OR id IN (1, total)", "SELECT id, # FROM T WHERE total NOT IN (10, 20) AND id NOT BETWEEN 3 AND 4",
  "SELECT id, CAST(total AS VARCHAR), # FROM T ORDER BY CAST(total AS VARCHAR), id", "SELECT CAST(total AS VARCHAR) || 'a' AS total, # FROM T ORDER BY total", "SELECT id, # FROM T WHERE CAST(id AS VARCHAR) LIKE '%1%' OR CAST(total AS VARCHAR) NOT LIKE '%1%'",
  "SELECT id, ROW_NUMBER() OVER (PARTITION BY total ORDER BY id), # FROM T", "SELECT id, SUM(total) OVER (ORDER BY id), # FROM T", "SELECT id, SUM(total) OVER (ORDER BY id ROWS BETWEEN 1 PRECEDING AND CURRENT ROW), # FROM T", "SELECT id, COUNT(*) FILTER (WHERE total > 10) OVER (), # FROM T",
  "SELECT id, SUM(total) OVER w, # FROM T WINDOW w AS (ORDER BY id)", "SELECT x.id, y.total, # FROM T x LEFT JOIN T y ON y.id = x.total / 10", "SELECT y.id, # FROM T y LEFT JOIN T x ON x.id = y.total / 10", "SELECT x.id, # FROM tags g LEFT JOIN T x ON x.id = g.id + 1",
  "SELECT x.id, # FROM tags g, T x", "SELECT x.id, # FROM tags g CROSS JOIN T x WHERE total > 10", "SELECT x.id, # FROM T x INNER JOIN tags g ON total > 10 AND g.id = 1", "SELECT x.id, # FROM T x RIGHT JOIN tags g ON x.id = g.id", "SELECT x.id, g.label, # FROM T x FULL JOIN tags g ON x.id = g.id + 2",
  "SELECT id, # FROM (SELECT * FROM T) x WHERE total > 0", "SELECT id, # FROM (SELECT * FROM T WHERE id > 1) AS x ORDER BY id", "WITH c AS (SELECT * FROM T) SELECT id, # FROM c WHERE total > 0", "SELECT id, # FROM T UNION ALL SELECT id, NULL FROM T ORDER BY id", "SELECT id, NULL FROM tags UNION SELECT total, # FROM T ORDER BY id",
  "SELECT -total, +id, ~id, total * id, total - id, id % 2, COALESCE(total, id), NULLIF(total, 10), # FROM T", "SELECT *, total * 2, # FROM T", "SELECT total * id, # FROM T ORDER BY total * id, id", "SELECT #, total FROM T", "SELECT # IS NULL, total, id FROM T", "SELECT CASE WHEN # IS NULL THEN total ELSE id END, id FROM T",
  "SELECT id, \"total\", # FROM T ORDER BY \"total\", \"id\"", "SELECT id, total -- total\n, # FROM T /* id */ WHERE id > 1", "SELECT (total), ((id)), # FROM T", "SELECT id, # FROM T WHERE total = total AND id = id",
  "SELECT rowid, id, # FROM T", "SELECT id, # FROM T ORDER BY rowid",
];
/** Of `orders` alone. */
const ORDERS = [
  "SELECT id, status, name, # FROM T WHERE status = 'os1' ORDER BY name, id", "SELECT status || name AS name, # FROM T ORDER BY name", "SELECT made_on, id, # FROM T ORDER BY made_on, id", "SELECT customer_id, order_no, # FROM T", "SELECT SUM(rate) AS rate, status, MAX(#) FROM T GROUP BY status ORDER BY rate, status",
  "SELECT UPPER(status), LOWER(name), REPLACE(name, 'o', 'x'), # FROM T", "SELECT TRIM(name), LENGTH(status), # FROM T",
];
const DUCKDB = [
  "SELECT EXTRACT(YEAR FROM made_on), # FROM T", "SELECT EXTRACT(YEAR FROM made_on) AS y, MAX(#) FROM T GROUP BY EXTRACT(YEAR FROM made_on)", "SELECT # FROM T WHERE EXTRACT(YEAR FROM made_on) = 2020", "SELECT id, # FROM T ORDER BY EXTRACT(DAY FROM made_on), id", "SELECT #, DATE_TRUNC('month', made_on) FROM T",
  "SELECT #, SUBSTRING(status FROM 2) FROM T", "SELECT #, SUBSTRING(status FROM rate::INT FOR id::INT) FROM T", "SELECT #, POSITION(name IN status) FROM T", "SELECT #, TRIM(BOTH 'o' FROM status) FROM T", "SELECT #, made_on + INTERVAL (total) DAY FROM T", "SELECT #, made_on + INTERVAL 1 DAY FROM T",
  "SELECT #, made_on + INTERVAL '1 day' FROM T", "SELECT #, made_on::TIMESTAMP AT TIME ZONE 'UTC' FROM T", "SELECT #, name SIMILAR TO status FROM T", "SELECT id, # FROM T WHERE name ILIKE 'O%' OR total == 10", "SELECT #, DATE '2020-01-01' - made_on FROM T",
  "SELECT DISTINCT ON (customer_id) id, # FROM T ORDER BY customer_id, id", "SELECT DISTINCT ON (total) total, id, # FROM T ORDER BY total, id", "SELECT DISTINCT ON (status) * , # FROM T ORDER BY status, id", "SELECT total::VARCHAR, id, # FROM T ORDER BY total, id", "SELECT total::DECIMAL(10, 2), # FROM T ORDER BY total::VARCHAR, id",
  "SELECT * EXCLUDE (total), # FROM T", "SELECT * EXCLUDE (total, id), # FROM T ORDER BY total, id", "SELECT * EXCLUDE total, # FROM T", "SELECT * REPLACE (total + 1 AS total), # FROM T", "SELECT * RENAME (total AS n), # FROM T", "SELECT COLUMNS('t.*'), # FROM T", "SELECT COLUMNS(*), # FROM T", "SELECT COLUMNS(c -> c LIKE 't%'), # FROM T",
  "SELECT id, list_transform([1, 2], x -> x + total), # FROM T", "SELECT id, list_transform([1, 2], total -> total + 1), # FROM T", "SELECT id, list_transform([1, 2], lambda total : total + 1), # FROM T", "SELECT id, [x + total FOR x IN [1, 2]], # FROM T", "SELECT id, [total FOR total IN [1, 2]], # FROM T", "SELECT [total, id][1], # FROM T",
  "SELECT id, # FROM T o(id, total)", "SELECT total, # FROM T AS o(total) ORDER BY total", "SELECT struct_pack(total := id), # FROM T", "SELECT {'total': total}, # FROM T", "SELECT total, COUNT(*), MAX(#) FROM T GROUP BY ALL", "SELECT id, total, # FROM T ORDER BY ALL", "SELECT id, # FROM T QUALIFY ROW_NUMBER() OVER (ORDER BY total, id) < 3",
  "SELECT id AS total, # FROM T QUALIFY ROW_NUMBER() OVER (ORDER BY total) < 3", "SELECT total AS t, t + 1, # FROM T", "SELECT id + 1 AS total, total + 1 AS n, # FROM T", "SELECT id, # FROM T LIMIT 50 PERCENT", "SELECT list(total ORDER BY id), MAX(#) FROM T", "SELECT string_agg(name, ',' ORDER BY total, id), MAX(#) FROM T",
  "SELECT total, GROUPING(total), MAX(#) FROM T GROUP BY ROLLUP (total)", "SELECT total, status, COUNT(*), MAX(#) FROM T GROUP BY GROUPING SETS ((total), (status))", "SELECT id, # FROM T WHERE total = ANY (SELECT a.total FROM agents a)", "SELECT id, # FROM T WHERE total = ANY ([10, 20])", "SELECT id, total // 3, id ** 2, # FROM T", "SELECT id, # FROM T ORDER BY status COLLATE NOCASE, id",
  "SELECT id, # FROM T ANTI JOIN tags g ON T.id = g.id", "SELECT id, # FROM T POSITIONAL JOIN (SELECT 1 AS q) g", "SELECT id, # FROM T, LATERAL (SELECT total + 1 AS q) g", "SELECT id, status, # FROM T NATURAL JOIN (SELECT 1 AS id) g",
];
const SQLITE = [
  "SELECT oid, id, # FROM T", "SELECT _rowid_, # FROM T", "SELECT id, # FROM T NOT INDEXED WHERE total > 10", "SELECT id, # FROM T ORDER BY status COLLATE NOCASE, id", "SELECT id, # FROM T WHERE total IS id", "SELECT id, # FROM T WHERE total IS NOT id", "SELECT id, # FROM T WHERE name GLOB 'o*' AND total NOTNULL",
  "SELECT id % 2 AS total, MAX(#) FROM T GROUP BY total ORDER BY total", "SELECT MAX(total), id, MAX(#) FROM T", "SELECT id, # FROM T ORDER BY id LIMIT 2, 3", "SELECT IIF(total > 10, id, 0), # FROM T", "SELECT id, group_concat(total, '-') OVER (ORDER BY id), # FROM T", "SELECT id, [total], `status`, # FROM T ORDER BY [total], `id`", "SELECT id, total 'n', # FROM T", "SELECT id, total AS 'total', # FROM T ORDER BY total, id",
  "SELECT id, json_object('a', total) -> 'a', # FROM T", "SELECT id, STRFTIME('%Y', made_on), # FROM T ORDER BY STRFTIME('%Y', made_on), id", "SELECT id, # FROM T NATURAL JOIN tags", "SELECT id, total << 1, total & 2, # FROM T WHERE total <> 10",
];
/** The table, and the letters of a column of one that links to it. */
const WORDS: [table: string, typed: string][] = [["orders", "emai"], ["orders", "nickn"], ["orders", "paid_"], ["orders", "qt"], ["order_lines", "titl"], ["order_lines", "order_n"], ["customers", "regio"], ["notes", "nickn"]];

function index(d: Dialect) {
  const names = Object.keys(TABLES), id = (t: string) => names.indexOf(t) + 1;
  const type = { t: "varchar", d: "date" } as Record<string, string>;
  const objects: SnapObject[] = names.map((name) => ({
    id: id(name), schema: "main", name, kind: "table" as const,
    columns: TABLES[name].split(" ").map((c, i) => { const [n, t] = c.split(":"); return { name: n.replace(/[*?]/, ""), type: type[t] ?? "bigint", nullable: n.endsWith("?"), identity: false, computed: false, pk: n.endsWith("*"), ordinal: i + 1 }; }),
  }));
  const fks = KEYS.map(([c, col, p], i): SnapFk => ({ name: `fk${i}`, parent: id(c), referenced: id(p), columns: [{ parent: col, referenced: "id" }] }));
  return buildSchemaIndex({ profileId: "p", database: "main", status: "fresh", objects, fks }, d, ["main"], "main");
}

interface Case { engine: "sqlite" | "duckDb"; query: string; after: string[] }
/** The text after accepting a row, the new column between two marks. */
function accepted(text: string, start: number, offset: number, item: Tier1Item): string {
  const ins = `\u0001${item.insertText ?? item.label}\u0002`, put = item.adds!.at;
  let out = `${text.slice(0, start)}${ins}${text.slice(offset, put)}${item.adds!.text}${text.slice(put)}`;
  for (const x of [...(item.adds!.also ?? [])].reverse()) {
    const to = x.at < start ? x.at : x.at + ins.length - (offset - start) + (x.at >= put ? item.adds!.text.length : 0);
    out = out.slice(0, to) + x.text + out.slice(to);
  }
  return `${/several rows per/.test(item.detail ?? "") ? "several " : ""}${out}`;
}
function cases(): Case[] {
  const out: Case[] = [];
  for (const [engine, own] of [["sqlite", SQLITE], ["duckDb", DUCKDB]] as const) {
    const idx = index(engine);
    for (const [table, word] of WORDS) for (const shape of [...ANY, ...(table === "orders" ? [...ORDERS, ...own] : [])]) {
      const { text, offset } = at(shape.replace(/\bT\b/g, table).replace("#", `${word}|`));
      const rows = complete({ text, offset, dialect: engine, schema: idx }).items.filter((i) => i.adds);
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
