// The queries column-first completion is tried on (completion Phase 2 slice 4): the tables, their keys and the shapes of a
// query, for the file engines (addedJoins.test.ts) and the server ones (serverQueries.test.ts).
import type { Dialect, SnapFk, SnapObject } from "../../../../ipc/contract";
import { buildSchemaIndex } from "../../schemaIndex";
import type { CompletionRequest, SchemaIndex, Tier1Item } from "../../types";

/** Nearly every name is a column of several tables. `*` key, `?` may be NULL, `:d` a date, `:t` text. */
export const TABLES: Record<string, string> = {
  cities: "id* name:t region:t status:t",
  customers: "id* made_on:d name:t email:t status:t total city_id? rate",
  orders: "id* made_on:d customer_id order_no total status:t name:t agent_id? rate",
  agents: "id* nickname:t name:t total grade",
  order_lines: "id* order_id product_id? qty total",
  products: "id* title:t price status:t name:t total",
  receipts: "order_id* paid_on:d total",
  tags: "id* label:t region:t",
  notes: "id* agents_id remark:t total", // no key is declared: rows of it have no agent
  "odd table": "id* order_id Shelf~No", // names to be quoted on every engine; `~` is a blank
};
export const KEYS: [child: string, column: string, parent: string][] = [
  ["customers", "city_id", "cities"], ["orders", "customer_id", "customers"], ["orders", "agent_id", "agents"], ["order_lines", "order_id", "orders"], ["order_lines", "product_id", "products"], ["receipts", "order_id", "orders"], ["odd table", "order_id", "orders"],
];

/** `#` is the word typed, `T` its table, which has `id` and `total`. */
export const ANY = [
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
  "SELECT id, # FROM (SELECT * FROM T) x WHERE total > 0", "SELECT id, # FROM (SELECT * FROM T WHERE id > 1) AS x ORDER BY id", "WITH c AS (SELECT * FROM T) SELECT id, # FROM c WHERE total > 0", "SELECT id, # FROM T UNION ALL SELECT id + 100, NULL FROM T ORDER BY id", "SELECT id, NULL FROM tags UNION SELECT total, # FROM T ORDER BY id",
  "SELECT -total, +id, ~id, total * id, total - id, id % 2, COALESCE(total, id), NULLIF(total, 10), # FROM T", "SELECT *, total * 2, # FROM T", "SELECT total * id, # FROM T ORDER BY total * id, id", "SELECT #, total FROM T", "SELECT # IS NULL, total, id FROM T", "SELECT CASE WHEN # IS NULL THEN total ELSE id END, id FROM T",
  "SELECT id, \"total\", # FROM T ORDER BY \"total\", \"id\"", "SELECT id, total -- total\n, # FROM T /* id */ WHERE id > 1", "SELECT (total), ((id)), # FROM T", "SELECT id, # FROM T WHERE total = total AND id = id",
  "SELECT rowid, id, # FROM T", "SELECT id, # FROM T ORDER BY rowid",
];
/** What reads the query, what it reads, and its names where they stand twice (from the review of slices 2 to 4). */
export const AROUND = [
  "SELECT DISTINCT id, # FROM T ORDER BY id", "SELECT id x, total y, # FROM T ORDER BY y DESC, x", "SELECT total AS id, id AS total, # FROM T ORDER BY T.id", "SELECT id, total AS zz, # FROM T ORDER BY zz, id", "SELECT MAX(id), MAX(#), MAX(total) AS id FROM T", "SELECT id, T.total, # FROM T ORDER BY T.total, id",
  "SELECT (SELECT MAX(b.total) FROM T b WHERE b.id <= T.id) AS m, # FROM T ORDER BY id", "SELECT (SELECT MAX(cus.total) FROM customers cus WHERE cus.id <= T.id) AS m, # FROM T ORDER BY id", "SELECT (SELECT MAX(agn.total) FROM agents agn WHERE agn.id <= T.id) AS m, # FROM T ORDER BY id", "SELECT id, # FROM T WHERE EXISTS (SELECT 1 FROM customers cus WHERE cus.id = T.id) AND total > 5",
  "SELECT x.id, # FROM T x JOIN (SELECT id, MAX(total) AS m FROM T GROUP BY id) y ON y.id = x.id AND y.m = total", "SELECT x.id, m, # FROM T x JOIN (SELECT id AS yid, MAX(total) AS m FROM T GROUP BY id) y ON yid = x.id WHERE m > 10 ORDER BY m, x.id", "SELECT x.id, # FROM (T x JOIN tags g ON g.id = x.id)", "SELECT x.id, # FROM (T x LEFT JOIN tags g ON g.id = x.id) LEFT JOIN agents a ON a.id = g.id",
  "SELECT x.id, # FROM tags g LEFT JOIN (T x JOIN agents a ON a.id = x.id) ON g.id = x.id", "SELECT x.id, # FROM tags g RIGHT JOIN T x ON g.id = x.id LEFT JOIN agents a ON a.id = g.id", "SELECT x.id, total, # FROM T x LEFT JOIN tags g ON g.id = x.id WHERE total > 10 AND label IS NULL", "SELECT x.id, # FROM tags g, agents a JOIN T x ON a.id = x.id WHERE g.id = x.id",
  "WITH c AS (SELECT id, total FROM T) SELECT id, # FROM T WHERE total IN (SELECT total FROM c)", "WITH c AS (SELECT id, # AS zz FROM T) SELECT id FROM c ORDER BY id", "WITH c AS (SELECT id, total, # AS zz FROM T WHERE total > 10) SELECT COUNT(*), SUM(total) FROM c", "WITH c AS (SELECT T.id, # AS zz FROM T), d AS (SELECT id FROM c) SELECT id FROM d ORDER BY id", "WITH cus AS (SELECT id AS total FROM T) SELECT T.id, # FROM T JOIN cus ON cus.total = T.id",
  "SELECT s.id, s.zz FROM (SELECT id, # AS zz FROM T WHERE total > 10) s ORDER BY s.id", "SELECT COUNT(*) FROM (SELECT id, # AS zz FROM T WHERE total > 10) s", "SELECT SUM(s.total) FROM (SELECT total, # AS zz FROM T) s", "SELECT COUNT(*) FROM tags g JOIN (SELECT id, # AS zz FROM T) s ON s.id = g.id", "SELECT g.id, (SELECT COUNT(*) FROM (SELECT x.id, # AS zz FROM T x) s) AS n FROM tags g ORDER BY g.id",
  "SELECT s.total, s.label FROM (SELECT o.total, label, # AS zz FROM T o INNER JOIN tags t ON o.id = t.id) s ORDER BY s.total, s.label", "SELECT id FROM tags WHERE id IN (SELECT id FROM (SELECT id, # AS zz FROM T) s) ORDER BY id", "SELECT id, total, # FROM T UNION ALL SELECT id, total, NULL FROM T", "SELECT total, # FROM T UNION SELECT id, NULL FROM T", "SELECT id, # FROM T EXCEPT SELECT 1, NULL FROM tags", "SELECT id, # FROM T INTERSECT SELECT id, NULL FROM T",
  "SELECT id, total, ROW_NUMBER() OVER (ORDER BY total DESC, id) AS rn, # FROM T ORDER BY rn", "SELECT id, RANK() OVER (PARTITION BY total ORDER BY id DESC) AS total, # FROM T ORDER BY id", "SELECT id, # FROM T WHERE (total > 10 OR (id < 3 AND total IS NOT NULL)) AND NOT (id = 2)", "SELECT id /* total */, -- region\n # -- name\n FROM T -- id\n WHERE /* email */ total > 10 -- x\n ORDER BY id", "SELECT\n  #,\n  id\nFROM T\nWHERE id > 1",
];
/** The same without aliases wanted: a table goes by its own name, unless the statement has it. */
export const WITHOUT_ALIAS = [
  "SELECT id, # FROM T WHERE total > 10", "SELECT *, # FROM T", "SELECT customers.id, (SELECT MAX(#) FROM T WHERE T.total = customers.total) AS m FROM customers ORDER BY customers.id", "SELECT agents.id, (SELECT MAX(#) FROM T WHERE T.total = agents.total) AS m FROM agents ORDER BY agents.id", "SELECT receipts.order_id, (SELECT MAX(#) FROM T WHERE T.total >= receipts.total) AS m FROM receipts ORDER BY receipts.order_id",
  "WITH receipts AS (SELECT id AS total FROM tags) SELECT x.id, # FROM T x WHERE id IN (SELECT total FROM receipts)", "WITH agents AS (SELECT 1 AS id) SELECT T.id, # FROM T JOIN agents ON agents.id = T.id", "SELECT s.id FROM (SELECT T.id, # AS zz FROM T) s ORDER BY s.id",
];
/** A query that reads itself: no outer join on SQL Server. `R`: WITH RECURSIVE, or the engine's own words. */
export const RECURSIVE = "R r (id, n) AS (SELECT id, 1 FROM T WHERE id = 1 UNION ALL SELECT x.id, CASE WHEN # IS NULL THEN 1 ELSE 2 END FROM T x JOIN r ON x.id = r.id + 1) SELECT id, n FROM r ORDER BY id";
/** Of `orders` alone. */
export const ORDERS = [
  "SELECT id, status, name, # FROM T WHERE status = 'os1' ORDER BY name, id", "SELECT status || name AS name, # FROM T ORDER BY name", "SELECT made_on, id, # FROM T ORDER BY made_on, id", "SELECT customer_id, order_no, # FROM T", "SELECT SUM(rate) AS rate, status, MAX(#) FROM T GROUP BY status ORDER BY rate, status",
  "SELECT UPPER(status), LOWER(name), REPLACE(name, 'o', 'x'), # FROM T", "SELECT TRIM(name), LENGTH(status), # FROM T",
];
export const DUCKDB = [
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
export const SQLITE = [
  "SELECT oid, id, # FROM T", "SELECT _rowid_, # FROM T", "SELECT id, # FROM T NOT INDEXED WHERE total > 10", "SELECT id, # FROM T ORDER BY status COLLATE NOCASE, id", "SELECT id, # FROM T WHERE total IS id", "SELECT id, # FROM T WHERE total IS NOT id", "SELECT id, # FROM T WHERE name GLOB 'o*' AND total NOTNULL",
  "SELECT id % 2 AS total, MAX(#) FROM T GROUP BY total ORDER BY total", "SELECT MAX(total), id, MAX(#) FROM T", "SELECT id, # FROM T ORDER BY id LIMIT 2, 3", "SELECT IIF(total > 10, id, 0), # FROM T", "SELECT id, group_concat(total, '-') OVER (ORDER BY id), # FROM T", "SELECT id, [total], `status`, # FROM T ORDER BY [total], `id`", "SELECT id, total 'n', # FROM T", "SELECT id, total AS 'total', # FROM T ORDER BY total, id",
  "SELECT id, json_object('a', total) -> 'a', # FROM T", "SELECT id, STRFTIME('%Y', made_on), # FROM T ORDER BY STRFTIME('%Y', made_on), id", "SELECT id, # FROM T NATURAL JOIN tags", "SELECT id, total << 1, total & 2, # FROM T WHERE total <> 10",
];
/** The table, and the letters of a column of one that links to it. */
export const WORDS: [table: string, typed: string][] = [["orders", "emai"], ["orders", "nickn"], ["orders", "paid_"], ["orders", "qt"], ["orders", "shel"], ["order_lines", "titl"], ["order_lines", "order_n"], ["customers", "regio"], ["notes", "nickn"]];

const SCHEMA: Record<Dialect, string> = { tsql: "dbo", pg: "public", mySql: "shop", oracle: "APP", sqlite: "main", duckDb: "main", clickHouse: "shop", cockroachDb: "public", cql: "shop" };
/** Oracle keeps a name written without quotes in upper case. */
const stored = (d: Dialect, name: string) => (d === "oracle" && /^[a-z_]+$/.test(name) ? name.toUpperCase() : name.replace("~", " "));

export function index(d: Dialect): SchemaIndex {
  const names = Object.keys(TABLES), id = (t: string) => names.indexOf(t) + 1;
  const type = { t: "varchar", d: "date" } as Record<string, string>;
  const objects: SnapObject[] = names.map((name) => ({
    id: id(name), schema: SCHEMA[d], name: stored(d, name), kind: "table" as const,
    columns: TABLES[name].split(" ").map((c, i) => { const [n, t] = c.split(":"); return { name: stored(d, n.replace(/[*?]/, "")), type: type[t] ?? "bigint", nullable: n.endsWith("?"), identity: false, computed: false, pk: n.endsWith("*") && d !== "clickHouse", ordinal: i + 1 }; }),
  }));
  const fks = KEYS.map(([c, col, p], i): SnapFk => ({ name: `fk${i}`, parent: id(c), referenced: id(p), columns: [{ parent: stored(d, col), referenced: stored(d, "id") }] }));
  const idx = buildSchemaIndex({ profileId: "p", database: "shop", status: "fresh", objects, fks: d === "clickHouse" ? [] : fks }, d, ["shop"], "APP");
  // ClickHouse has no keys, neither these nor those the names are linked by: its joins are the ones the user has remembered.
  if (d === "clickHouse") idx.declaredJoins = () => [...KEYS, ["notes", "agents_id", "agents"] as const].map(([c, col, p]) => ({ schema: "shop", table: c, columns: [col], refSchema: "shop", refTable: p, refColumns: ["id"] }));
  return idx;
}

/** Functions of one row, beside which a column of a child table stands (addPlace.ts OF_ONE_ROW): on `orders`, each engine its own. */
export const FUNCTIONS: Record<Dialect, string> = {
  tsql: "CHARINDEX('o', name), STUFF(name, 1, 1, 'x'), EOMONTH(made_on), DATEFROMPARTS(2020, 1, id), CONVERT(varchar(10), total), CAST(total AS decimal(10, 2)), LOG10(total), REPLICATE('a', id)",
  pg: "SPLIT_PART(name, 'n', 1), AGE(made_on, DATE '2020-01-01')::TEXT, INITCAP(name), STRPOS(name, 'n'), CAST(total AS NUMERIC(10, 2)), CHR(65), REPEAT(name, 2), SIN(id) > 0",
  cockroachDb: "SPLIT_PART(name, 'n', 1), INITCAP(name), STRPOS(name, 'n'), CAST(total AS NUMERIC(10, 2)), CHR(65), REPEAT(name, 2), TRANSLATE(name, 'o', 'x')",
  mySql: "SUBSTRING_INDEX(name, 'n', 1), LOCATE('n', name), LAST_DAY(made_on), DATE_ADD(made_on, INTERVAL 1 DAY), TIMESTAMPDIFF(DAY, '2020-01-01', made_on), CONVERT(total, CHAR(10)), DAYOFWEEK(made_on), HEX(id)",
  oracle: "INSTR(name, 'n'), ADD_MONTHS(made_on, 1), ROUND(MONTHS_BETWEEN(made_on, DATE '2020-01-01'), 4), LAST_DAY(made_on), INITCAP(name), CAST(total AS VARCHAR2(20)), ROUND(LN(total), 4)",
  sqlite: "INSTR(name, 'n'), HEX(name), JULIANDAY(made_on), UNICODE(name), TYPEOF(total), PRINTF('%d', id), CAST(total AS VARCHAR(10))",
  duckDb: "SPLIT_PART(name, 'n', 1), DATE_DIFF('day', DATE '2020-01-01', made_on), LAST_DAY(made_on), DAYOFWEEK(made_on), CAST(total AS DECIMAL(10, 2)), CHR(65), REPEAT(name, 2), QUARTER(made_on)",
  clickHouse: "toYear(made_on), toStartOfMonth(made_on), toString(id), position(name, 'n'), multiIf(id > 1, 1, 0), formatDateTime(made_on, '%Y'), CAST(id AS Nullable(Int64)), lengthUTF8(name)",
  // CQL has no joins, so no test adds a column to these.
  cql: "WRITETIME(name), TTL(name), TOUNIXTIMESTAMP(made_on), CAST(total AS text)",
};
export const withFunctions = (d: Dialect): string => `SELECT id, ${FUNCTIONS[d]}, # FROM T ORDER BY T.id`;

/** The shapes of a query with what each is completed with. */
export const shapes = (d: Dialect, own: readonly string[], orders: boolean, recursive: string | undefined): { shape: string; options: Partial<CompletionRequest> }[] => [
  ...[...ANY, ...AROUND, ...(recursive ? [RECURSIVE.replace("R ", `${recursive} `)] : []), ...(orders ? [...ORDERS, withFunctions(d), ...own] : [])].map((shape) => ({ shape, options: {} })),
  ...WITHOUT_ALIAS.map((shape) => ({ shape, options: { autoAlias: false } })),
];

/** The text after accepting a row, the new column between two marks. */
export function accepted(text: string, start: number, offset: number, item: Tier1Item): string {
  const ins = `\u0001${item.insertText ?? item.label}\u0002`, put = item.adds!.at;
  let out = `${text.slice(0, start)}${ins}${text.slice(offset, put)}${item.adds!.text}${text.slice(put)}`;
  for (const x of [...(item.adds!.also ?? [])].reverse()) {
    const to = x.at < start ? x.at : x.at + ins.length - (offset - start) + (x.at >= put ? item.adds!.text.length : 0);
    out = out.slice(0, to) + x.text + out.slice(to);
  }
  return `${/several rows per/.test(item.detail ?? "") ? "several " : ""}${out}`;
}
