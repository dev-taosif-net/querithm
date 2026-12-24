// What completion writes, for the server engines to run (CompletionOnServersTests, QUERITHM_IT=1): the queries a column of
// another table is added to, each before and after, and statements finished with a row of JOIN, of ON or a postfix word.
// Written to sidecar/Querithm.Tests/Integration/server-queries.json by serverQueries.test.ts.
import type { Dialect } from "../../../../ipc/contract";
import { expandSnippet } from "../../../../../scripts/bench/completion/judge";
import { complete } from "../../complete";
import { postfixRows } from "../../list";
import { at } from "../fixture";
import { accepted, index, ORDERS, shapes, withFunctions, WORDS } from "./addedJoins";

/** TiDB runs MySQL's dialect, but keeps rows whose key points at nothing. */
export const SERVER_ENGINES = ["tsql", "pg", "cockroachDb", "mySql", "tidb", "oracle", "clickHouse"] as const;
export type ServerEngine = (typeof SERVER_ENGINES)[number];
const dialectOf = (e: ServerEngine): Dialect => (e === "tidb" ? "mySql" : e);

const TEXT: Record<Dialect, string> = { tsql: "VARCHAR(20)", pg: "VARCHAR", cockroachDb: "VARCHAR", mySql: "CHAR(20)", oracle: "VARCHAR2(20)", clickHouse: "String", sqlite: "VARCHAR", duckDb: "VARCHAR", cql: "text" };
/** What of the shared shapes is no statement there, by what it holds (a filter over these test texts, not a reading of SQL). */
const NOT_THERE: Partial<Record<Dialect, RegExp>> = {
  tsql: /NULLS LAST|WHERE i > 1|HAVING total|\(id, total\) IN|LIMIT|# IS NULL|LENGTH\(/,
  pg: /WHERE i > 1|HAVING total/, cockroachDb: /WHERE i > 1|HAVING total/,
  mySql: /NULLS LAST|WHERE i > 1|IS DISTINCT|FULL JOIN|"total"/,
  oracle: /^SELECT \*,|WHERE i > 1|IS DISTINCT|LIMIT 3|id %|\) AS x|"total"/,
  clickHouse: /total \/ 10|UNION|~id/, // the ORDER BY after a UNION ALL is its last query's there
};
/** A column of a table that points at `orders`: rows of them repeat. */
const CHILD: [string, string] = ["orders", "qt"];
/** TiDB: refused unless a setting is on. */
const TIDB_REFUSES = /LOCK IN/;

const PG = [
  "SELECT EXTRACT(YEAR FROM made_on), # FROM T", "SELECT #, SUBSTRING(status FROM 2) FROM T", "SELECT #, POSITION(name IN status) FROM T", "SELECT #, TRIM(BOTH 'o' FROM status) FROM T", "SELECT #, made_on + INTERVAL '1 day' FROM T", "SELECT #, made_on::TIMESTAMP AT TIME ZONE 'UTC' FROM T",
  "SELECT DISTINCT ON (customer_id) id, # FROM T ORDER BY customer_id, id", "SELECT DISTINCT ON (total) total, id, # FROM T ORDER BY total, id", "SELECT total::VARCHAR, id, # FROM T ORDER BY total, id", "SELECT total::NUMERIC(10, 2), # FROM T ORDER BY total::VARCHAR, id", "SELECT id, # FROM T WHERE name ILIKE 'O%' OR name ~ 'x'",
  "SELECT ARRAY[total, id], # FROM T", "SELECT (o).total, # FROM T o", "SELECT o::TEXT, # FROM T o", "SELECT id, # FROM T FOR UPDATE", "SELECT id, # FROM T, LATERAL (SELECT T.total + 1 AS q) g", "SELECT string_agg(name, ',' ORDER BY total, id), MAX(#) FROM T", "SELECT total, MAX(#) FROM T GROUP BY ROLLUP (total)",
  "SELECT id, # FROM T WHERE total = ANY (ARRAY[10, 20])", "SELECT id, # FROM T WHERE total = ANY (SELECT a.total FROM agents a)", "SELECT id, total AS n, # FROM T ORDER BY n, id OFFSET 1 ROWS FETCH FIRST 2 ROWS ONLY", "SELECT ctid, # FROM T", "SELECT tableoid, id, # FROM T",
];
const OWN: Record<Dialect, readonly string[]> = {
  tsql: [
    "SELECT TOP (3) id, # FROM T ORDER BY id", "SELECT TOP 3 total, id, # FROM T ORDER BY total, id", "SELECT TOP (50) PERCENT id, # FROM T ORDER BY id DESC", "SELECT TOP (2) WITH TIES total, # FROM T ORDER BY total", "SELECT DISTINCT TOP 5 total, # FROM T ORDER BY total", "SELECT TOP 9 *, # FROM T ORDER BY id", "SELECT x = total, total = id, # FROM T ORDER BY x, id",
    "SELECT CONVERT(varchar(10), total), # FROM T", "SELECT DATEDIFF(day, made_on, '2021-01-01'), DATEPART(year, made_on), DATEADD(month, 1, made_on), # FROM T", "SELECT id, # FROM T WITH (NOLOCK) WHERE total > 10 OPTION (RECOMPILE)", "SELECT id, # FROM T ORDER BY total, id OFFSET 1 ROWS FETCH NEXT 2 ROWS ONLY", "SELECT [total], [id], # FROM T ORDER BY [total], [id]",
    "SELECT id, # FROM T CROSS APPLY (SELECT total + 1 AS q) g", "SELECT id, # FROM T OUTER APPLY (SELECT TOP 1 qty FROM order_lines WHERE order_id = T.id ORDER BY order_lines.id) g", "SELECT IIF(total > 10, id, 0), ISNULL(total, 0), # FROM T", "SELECT total, MAX(#) FROM T GROUP BY total WITH ROLLUP", "SELECT total, MAX(#) FROM T GROUP BY ROLLUP (total)", "SELECT STRING_AGG(name, ',') WITHIN GROUP (ORDER BY id), MAX(#) FROM T",
    "SELECT id, # FROM T ORDER BY id FOR JSON PATH", "SELECT id, # FROM T WHERE name COLLATE Latin1_General_BIN = 'on1'", "SELECT id, # FROM T ORDER BY CASE WHEN total > 10 THEN 0 ELSE 1 END, id",
  ],
  pg: PG, cockroachDb: PG.filter((s) => !/ctid|tableoid|ROLLUP|POSITION/.test(s)),
  mySql: [
    "SELECT SQL_NO_CACHE id, # FROM T", "SELECT BINARY status, # FROM T", "SELECT made_on + INTERVAL total DAY, # FROM T", "SELECT made_on + INTERVAL 1 DAY, # FROM T", "SELECT TIMESTAMPDIFF(MONTH, made_on, '2021-01-01'), EXTRACT(YEAR FROM made_on), # FROM T", "SELECT TIMESTAMPDIFF(DAY, made_on, '2021-01-01'), # FROM T", "SELECT GROUP_CONCAT(name ORDER BY total, id SEPARATOR ','), MAX(#) FROM T",
    "SELECT total, MAX(#) FROM T GROUP BY total WITH ROLLUP", "SELECT CONVERT(total, CHAR), # FROM T", "SELECT CONVERT(name USING utf8mb4), # FROM T", "SELECT `total`, `id`, # FROM T ORDER BY `total`, `id`", "SELECT IF(total > 10, id, 0), IFNULL(total, 0), # FROM T", "SELECT id, # FROM T WHERE total <=> 10 OR total DIV 3 = 1 XOR id MOD 2 = 1", "SELECT id, # FROM T ORDER BY id LIMIT 1, 2",
    "SELECT total AS n, # FROM T HAVING n > 10", "SELECT id, # FROM T FOR UPDATE", "SELECT id, # FROM T LOCK IN SHARE MODE", "SELECT TRIM(BOTH 'o' FROM status), DATE '2020-01-01', # FROM T", "SELECT id, # FROM T WHERE status REGEXP 'o' OR name RLIKE 'x'", "SELECT STRAIGHT_JOIN id, # FROM T", "SELECT id, total \"n\", # FROM T",
  ],
  oracle: [
    "SELECT ROWNUM, id, # FROM T WHERE ROWNUM < 9", "SELECT ROWID, # FROM T", "SELECT id, # FROM T ORDER BY total, id FETCH FIRST 3 ROWS ONLY", "SELECT id, # FROM T ORDER BY id OFFSET 1 ROWS FETCH NEXT 2 ROWS ONLY", "SELECT EXTRACT(YEAR FROM made_on), # FROM T", "SELECT made_on + INTERVAL '1' DAY, made_on - DATE '2020-01-01', # FROM T", "SELECT TO_CHAR(made_on, 'YYYY'), NVL(total, 0), DECODE(total, 10, id, 0), # FROM T",
    "SELECT MAX(total) KEEP (DENSE_RANK LAST ORDER BY id), MAX(#) FROM T", "SELECT LISTAGG(name, ',') WITHIN GROUP (ORDER BY id), MAX(#) FROM T", "SELECT id, # FROM T, tags g WHERE g.id(+) = T.id", "SELECT id, LEVEL, # FROM T START WITH id = 1 CONNECT BY PRIOR id = id - 1 AND LEVEL < 3", "SELECT CONNECT_BY_ROOT name, # FROM T START WITH id = 1 CONNECT BY PRIOR id = id - 1",
    "SELECT total, MAX(#) FROM T GROUP BY ROLLUP (total)", "SELECT UNIQUE total, # FROM T", "SELECT id, \"TOTAL\", # FROM T ORDER BY \"TOTAL\", id", "SELECT id, # FROM T CROSS APPLY (SELECT T.total + 1 AS q FROM DUAL) g", "SELECT id, SYSDATE - SYSDATE, # FROM T", "SELECT id, # FROM T MINUS SELECT 1, NULL FROM DUAL",
  ],
  clickHouse: [
    "SELECT * EXCEPT (total), # FROM T", "SELECT arrayMap(x -> x + total, [1, 2]), # FROM T", "SELECT arrayMap(total -> total + 1, [1, 2]), # FROM T", "SELECT id, # FROM T ORDER BY id LIMIT 1 BY total", "SELECT quantileExact(0.5)(total), MAX(#) FROM T", "SELECT id, # FROM T FINAL WHERE total > 10 SETTINGS max_threads = 1", "SELECT id, # FROM T PREWHERE total > 10", "SELECT total, MAX(#) FROM T GROUP BY total WITH TOTALS",
    "WITH 5 AS total SELECT total, id, # FROM T", "SELECT total AS t, t + 1, # FROM T", "SELECT total + 1 AS total, id, total AS again, # FROM T", "SELECT (id, total).1, # FROM T", "SELECT toYear(made_on), made_on + INTERVAL 1 DAY, # FROM T", "SELECT if(total > 10, id, 0), # FROM T", "SELECT total AS id, id AS n, # FROM T ORDER BY n", "SELECT DISTINCT ON (total) total, # FROM T ORDER BY total",
    "SELECT id, # FROM T ORDER BY id WITH FILL FROM 1 TO 3", "SELECT COLUMNS('t.*'), # FROM T", "SELECT id, [total, 1][1], # FROM T", "SELECT id, # FROM T AS x WHERE x.total IN (10, 20)", "SELECT id, _part, # FROM T",
  ],
  sqlite: [], duckDb: [], cql: [],
};

export interface AddedQuery { query: string; after: string[] }
function addedTo(engine: ServerEngine): AddedQuery[] {
  const d = dialectOf(engine), idx = index(d), out: AddedQuery[] = [];
  const recursive = { tsql: "WITH", oracle: "WITH" }[d as string] ?? "WITH RECURSIVE";
  shapes(d, OWN[d], true, recursive).filter(({ shape }) => !shape.includes("rowid") && (OWN[d].includes(shape) || !NOT_THERE[d]?.test(shape))).forEach(({ shape: s, options }, n) => {
    if (engine === "tidb" && TIDB_REFUSES.test(s)) return;
    const own = OWN[d].includes(s) || s === withFunctions(d), orders = own || ORDERS.includes(s);
    // Each shape with the first pair, and with another one in turn.
    for (const [table, word] of [WORDS[0], s === withFunctions(d) ? CHILD : orders ? WORDS[1 + (n % 4)] : WORDS[1 + (n % (WORDS.length - 1))]]) {
      const shape = s.replace(/\bT\b/g, table).replace(/\bVARCHAR\b/g, own ? "VARCHAR" : TEXT[d]);
      const { text, offset } = at(shape.replace("#", `${word}|`));
      const rows = complete({ text, offset, dialect: d, schema: idx, ...options, ...(engine === "tidb" ? { engine: "tiDb" as const } : {}) }).items.filter((i) => i.adds);
      if (rows.length) out.push({ query: shape, after: rows.map((i) => accepted(text, offset - word.length, offset, i)) });
    }
  });
  return out;
}

const JOINS = [
  "SELECT COUNT(*) AS n FROM orders o JOIN |", "SELECT COUNT(*) AS n FROM order_lines ol LEFT JOIN |", "SELECT COUNT(*) AS n FROM customers c JOIN orders o ON o.customer_id = c.id JOIN |", "WITH w AS (SELECT id, customer_id FROM orders) SELECT COUNT(*) AS n FROM w JOIN |",
  "SELECT COUNT(*) AS n FROM (SELECT id, order_id FROM order_lines) q JOIN |", "SELECT COUNT(*) AS n FROM notes n JOIN |", "SELECT COUNT(*) AS n FROM agents a JOIN |", "SELECT COUNT(*) AS n FROM orders o JOIN cust|", "SELECT MAX(c.email) AS n FROM orders o JOIN |", "SELECT COUNT(*) AS n FROM Q JOIN |", "SELECT COUNT(*) AS n FROM cities JOIN |",
  // ON
  "SELECT COUNT(*) AS n FROM orders o JOIN customers c ON |", "SELECT COUNT(*) AS n FROM order_lines ol JOIN products p ON |", "SELECT COUNT(*) AS n FROM notes n LEFT JOIN agents a ON |", "SELECT COUNT(*) AS n FROM order_lines x JOIN receipts r ON |", "SELECT COUNT(*) AS n FROM orders o JOIN products p ON |", "SELECT COUNT(*) AS n FROM orders o JOIN Q ON |",
  "SELECT COUNT(*) AS n FROM (SELECT id AS oid, customer_id FROM orders) q JOIN customers c ON |", "SELECT COUNT(*) AS n FROM orders o JOIN customers c ON o.customer_id = |", "SELECT COUNT(*) AS n FROM orders o JOIN Q t ON t.order_id = |", "SELECT COUNT(*) AS n FROM products p JOIN order_lines ol ON ol.|",
];
/** The statements with a row of their list accepted: joins, whole conditions, and after `a.x =` or `ol.` the first column. */
function joined(engine: ServerEngine): string[] {
  const d = dialectOf(engine), idx = index(d), out = new Set<string>();
  const odd = d === "tsql" ? "[odd table]" : d === "mySql" || d === "clickHouse" ? "`odd table`" : '"odd table"';
  for (const s of JOINS) {
    const { text, offset } = at(s.replace(/\bQ\b/, odd));
    const r = complete({ text, offset, dialect: d, schema: idx });
    const rows = r.items.filter((i) => i.kind === "snippet" && (/ ON | = /.test(i.label) || i.label.includes(" through "))).slice(0, 12);
    // `MAX(c.email)`: the first row only, the table c is.
    for (const i of rows.length ? rows.slice(0, s.includes("c.email") ? 1 : 12) : r.items.filter((x) => x.kind === "column").slice(0, 1)) {
      const ins = i.insertText ?? i.label, from = i.replaceFrom ?? r.context.prefixStart;
      const whole = `${text.slice(0, from)}${i.isSnippet ? expandSnippet(ins).text : ins}`;
      out.add(/ ON \S+$/.test(whole) ? `${whole} = ${whole.split(" ").pop()}` : whole); // a column alone is no condition yet
    }
  }
  return [...out];
}

/** Postfix words by what they stand behind: a number, a text, a table. */
const POSTFIX: [sql: string, not: string[]][] = [
  ["SELECT total.| FROM orders", []], ["SELECT o.total.| FROM orders o", []], ["SELECT (total + id).| FROM orders", []], ["SELECT ABS(total).| FROM orders", []], ["SELECT id FROM orders o WHERE o.total.|", ["like", "coalesce", "cast"]], ["SELECT id FROM orders WHERE ABS(total).|", ["like", "coalesce", "cast"]], ["SELECT id FROM orders WHERE id = total.|", ["between", "in", "isnull", "notnull", "like"]],
  ["SELECT id FROM orders WHERE name.|", ["coalesce", "cast", "between", "in"]], ["SELECT name.| FROM orders", ["sum", "avg", "coalesce", "cast"]], ["SELECT status FROM orders GROUP BY status HAVING COUNT(*) > 0 ORDER BY total.|", ["desc", "coalesce", "cast"]], ["SELECT id FROM orders ORDER BY total.|", ["sum", "avg", "min", "max", "count"]], ["SELECT total FROM orders GROUP BY total.|", ["coalesce", "cast"]],
  ["orders.|", []], ["SELECT Q.| FROM W", []],
];
function postfixed(engine: ServerEngine): string[] {
  const d = dialectOf(engine), idx = index(d), out = new Set<string>();
  const q = (s: string) => (d === "tsql" ? `[${s}]` : d === "mySql" || d === "clickHouse" ? `\`${s}\`` : `"${s}"`);
  for (const [s, not] of POSTFIX) {
    const { text, offset } = at(s.replace(/\bQ\b/, q("Shelf No")).replace(/\bW\b/, q("odd table")));
    for (const row of postfixRows(complete({ text, offset, dialect: d, schema: idx }), d, (k) => k)) {
      if (not.includes(row.label)) continue;
      const filled = expandSnippet(row.insertText).text.replace("BETWEEN low AND high", "BETWEEN 1 AND 9").replace("IN ()", "IN (1)");
      out.add((text.slice(0, row.replaceFrom) + filled + text.slice(offset)).replace(/;$/, ""));
    }
  }
  return [...out];
}

export const serverQueries = () => SERVER_ENGINES.map((engine) => ({ engine, added: addedTo(engine), joins: joined(engine), postfix: postfixed(engine) }));
