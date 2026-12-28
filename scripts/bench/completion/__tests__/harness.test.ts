// The completion benchmark's own rules: what counts as the right row, how the keys are counted, what a wrong insertion is,
// when a list opens, and that the same input gives the same numbers.
// @vitest-environment jsdom
import path from "node:path";
import { describe, expect, it } from "vitest";
// @ts-expect-error -- Monaco's internal ESM module ships no type declarations.
import { getSuggestionComparator } from "monaco-editor/esm/vs/editor/contrib/suggest/browser/suggest.js";
import type { ListRow } from "../../../../src/editor/completion/list";
import type { CompletionItem, Dialect } from "../../../../src/ipc/contract";
import { complete } from "../../../../src/editor/completion/complete";
import { readCorpus, type EngineCorpus } from "../corpus";
import { parseQueries } from "../corpusFile";
import { following, keywordProblem } from "../grammar";
import { Judge, expandSnippet } from "../judge";
import { plan, score, summarize, typedCharacters, writeQuery, type Offer, type Tier2Answers } from "../measure";
import { answerFor, compareItems, monacoOrder, replayEngine, trigger } from "../replay";
import { buildSchema, splitTop } from "../schemaFile";
import { codeTokens, readStatement } from "../statement";

const COMMON = `
sales.orders: id pk identity, order_no text(20), customer_id -> customers, status text(20), total_amount
sales.customers: id pk identity, email text(200), status text(20)
sales.order_items: key(order_id, line_no), order_id -> orders, line_no int, quantity
sales.shipment_items: shipment_id, order_id, line_no int, fk(order_id, line_no) -> order_items(order_id, line_no)
`;
const PG = `
engine pg
database shop
use common
schema sales -> public
type bigint -> bigint, int -> integer, text -> varchar(N), money -> numeric(14,2)
legacy."Account": "AccountId" int pk, "Order" text(20)
func public.order_total(order_id bigint) -> numeric(14,2)
`;
const corpus = (sql: string): EngineCorpus => ({ file: "pg", label: "PostgreSQL", dialect: "pg", schema: buildSchema(PG, COMMON), queries: parseQueries("pg", `-- q\n${sql}\n`) });

/** The judge of a query, and its word: the nth (from 0) spelled so. */
function at(sql: string, word: string, nth = 0) {
  const c = corpus(sql);
  const st = readStatement(sql, "pg", c.schema);
  expect(st.errors).toEqual([]);
  const w = st.words.filter((x) => sql.slice(x.start, x.end) === word)[nth];
  return { judge: new Judge(st, c.schema), w, sql };
}
const row = (kind: ListRow["kind"], label: string, insertText = label, isSnippet = false): ListRow => ({ kind, label, insertText, isSnippet, usageKey: label });

describe("schema files", () => {
  it("reads types, keys and references, and spells the common names as the engine does", () => {
    const pg = buildSchema(PG, COMMON).snapshot;
    const orders = pg.objects.find((o) => o.name === "orders")!;
    expect(orders.columns!.map((c) => `${c.name} ${c.type}${c.pk ? " pk" : ""}`)).toEqual(["id bigint pk", "order_no varchar(20)", "customer_id bigint", "status varchar(20)", "total_amount numeric(14,2)"]);
    expect(pg.fks.find((f) => f.columns.length === 2)!.columns).toEqual([{ parent: "order_id", referenced: "order_id" }, { parent: "line_no", referenced: "line_no" }]);
    expect(pg.objects.find((o) => o.schema === "legacy")!.columns!.map((c) => c.name)).toEqual(["AccountId", "Order"]);
    expect(pg.objects.find((o) => o.kind === "func")).toMatchObject({ name: "order_total", returnType: "numeric(14,2)", params: [{ name: "order_id", type: "bigint" }] });
    const pascal = buildSchema("engine mssql\ndatabase S\nnames pascal\nuse common\nschema * -> dbo\n", COMMON).snapshot;
    expect(pascal.objects.find((o) => o.name === "OrderItems")!.columns!.map((c) => c.name)).toEqual(["OrderId", "LineNo", "Quantity"]);
    expect(splitTop('a Array(String), "b, c" int, key(x, y)')).toEqual(["a Array(String)", '"b, c" int', "key(x, y)"]);
  });

  it("refuses a reference to a table or column that is not there", () => {
    expect(() => buildSchema("engine pg\npublic.a: b_id -> nowhere\n", "")).toThrow(/nowhere/);
    expect(() => buildSchema("engine pg\npublic.a: id pk\npublic.b: a_id -> a.nope\n", "")).toThrow(/a\.nope/);
  });
});

describe("the benchmark's reading of a query", () => {
  it("names each word's kind", () => {
    const sql = "SELECT o.status, count(*) AS n FROM orders o JOIN customers c ON c.id = o.customer_id WHERE o.id IN (SELECT order_id FROM order_items) GROUP BY o.status";
    const st = readStatement(sql, "pg", corpus(sql).schema);
    expect(st.errors).toEqual([]);
    expect(st.words.filter((w) => w.kind !== "keyword").map((w) => `${sql.slice(w.start, w.end)}:${w.kind}`)).toEqual([
      "o:alias", "status:qualifiedColumn", "count:function", "n:name", "orders:table", "o:name", "customers:joinTarget", "c:name",
      "c:joinCondition", "id:joinCondition", "o:joinCondition", "customer_id:joinCondition", "o:alias", "id:qualifiedColumn",
      "order_id:column", "order_items:table", "o:alias", "status:qualifiedColumn",
    ]);
  });

  it("reports a name the schema does not have", () => {
    const errors = (sql: string) => readStatement(sql, "pg", corpus(sql).schema).errors;
    expect(errors("SELECT o.nope FROM orders o")).toEqual(["no column o.nope"]);
    expect(errors("SELECT id FROM nowhere")).toEqual(["no table nowhere"]);
    expect(errors("SELECT x.id FROM orders o")).toEqual(["no alias x", "no x.id"]);
    expect(errors('SELECT "order" FROM legacy."Account"')).toEqual(["no column order"]);
    expect(errors("WITH r AS (SELECT status AS s FROM orders) SELECT r.status FROM r")).toEqual(["no column r.status"]);
  });
});

describe("the right row", () => {
  const JOIN = "SELECT 1 FROM orders o JOIN customers c ON o.customer_id = c.id";

  it("is the one whose text the query goes on with, and says how far it writes", () => {
    const { judge, w, sql } = at("SELECT o.status FROM orders o GROUP BY o.status", "o");
    expect(sql.slice(w.start, judge.match(row("column", "o.status"), w)!.end)).toBe("o.status");
    expect(sql.slice(w.start, judge.match(row("alias", "o"), w)!.end)).toBe("o");
    expect(judge.match(row("column", "o.id"), w)).toBeNull();
    const group = at(sql, "GROUP");
    expect(sql.slice(group.w.start, group.judge.match(row("keyword", "GROUP BY"), group.w)!.end)).toBe("GROUP BY");
  });

  it("takes a table with the generated alias, and counts taking another alias back", () => {
    const own = at("SELECT 1 FROM orders ord", "orders");
    expect(own.judge.match(row("table", "orders", "orders ord"), own.w)).toEqual({ end: own.sql.length, repair: 0, alias: false });
    expect(own.judge.match(row("table", "orders", "orders o"), own.w)).toEqual({ end: own.sql.indexOf("ord", 20), repair: 1, alias: true });
    const none = at("SELECT id FROM orders", "orders");
    expect(none.judge.match(row("table", "orders", "orders ord"), none.w)).toEqual({ end: none.sql.length, repair: 4, alias: true });
    const as = at("SELECT 1 FROM orders AS ord", "orders");
    expect(as.judge.match(row("table", "orders", "orders ord"), as.w)!.end).toBe(as.sql.length);
  });

  it("takes a JOIN with its condition in either order, and its alias typed over", () => {
    const t = at(JOIN, "customers");
    const join = (alias: string, cond: string) => row("snippet", "customers ON …", `customers \${1:${alias}} ON ${cond}`, true);
    expect(t.judge.match(join("c", "o.customer_id = ${1:c}.id"), t.w)).toEqual({ end: JOIN.length, repair: 1, alias: false });
    expect(t.judge.match(join("c", "${1:c}.id = o.customer_id"), t.w)).toEqual({ end: JOIN.length, repair: 1, alias: false });
    expect(t.judge.match(join("cus", "o.customer_id = ${1:cus}.id"), t.w)).toEqual({ end: JOIN.length, repair: 2, alias: true });
    expect(t.judge.match(join("c", "o.id = ${1:c}.id"), t.w)).toBeNull();
    const on = at(JOIN, "o", 1);
    expect(on.judge.match(row("snippet", "c.id = o.customer_id"), on.w)!.end).toBe(JOIN.length);
  });

  it("takes a row of two joins only when the query's next join is that one, and none that rewrites what stands before", () => {
    const sql = "SELECT 1 FROM customers c LEFT JOIN orders o ON o.customer_id = c.id LEFT JOIN order_items oi ON oi.order_id = o.id WHERE c.id = 1";
    const t = at(sql, "orders");
    const two = (join: string, cond: string, alias = "oi") => row("snippet", "order_items through orders", `orders \${1:o} ON c.id = \${1:o}.customer_id\n${join} order_items \${2:${alias}} ON ${cond}`, true);
    const end = sql.indexOf(" WHERE");
    expect(t.judge.match(two("LEFT JOIN", "${1:o}.id = ${2:oi}.order_id"), t.w)).toEqual({ end, repair: 2, alias: false });
    expect(t.judge.match(two("LEFT JOIN", "${1:o}.id = ${2:item}.order_id", "item"), t.w)).toEqual({ end, repair: 4, alias: true });
    expect(t.judge.match(two("JOIN", "${1:o}.id = ${2:oi}.order_id"), t.w)).toBeNull();
    expect(t.judge.match(two("LEFT JOIN", "${1:o}.id = ${2:oi}.id"), t.w)).toBeNull();
    const before = { ...row("snippet", "customers ON …", "customers ${1:c} ON o.customer_id = ${1:c}.id", true), replaceFrom: 3 };
    const j = at(JOIN, "customers");
    expect([j.judge.match(before, j.w), j.judge.problem(before, j.w, true)]).toEqual([null, null]);
    // None of them is wrong as a top row: the names each brings are its own.
    expect(t.judge.problem(two("LEFT JOIN", "${1:o}.id = ${2:item}.order_id", "item"), t.w, true)).toBeNull();
    expect(j.judge.problem(row("snippet", "customers ON …", "customers ON o.customer_id = customers.id", true), j.w, true)).toBeNull();
    expect(j.judge.problem(row("snippet", "customers ON …", "customers ON o.customer_id = cus.id", true), j.w, true)).toBe("no source cus");
  });

  it("takes a column that brings its table only when the query reads it from that table, and what it adds can stand", () => {
    const sql = "SELECT c.email, o.total_amount FROM customers c JOIN orders o ON o.customer_id = c.id";
    const adds = (insertText: string, text: string): ListRow => ({ ...row("column", "x", insertText), adds: { at: 0, text, here: true, leads: true } });
    const q = at(sql, "email");
    expect(q.judge.match(adds("email", " FROM customers c"), q.w)).toEqual({ end: sql.indexOf(","), repair: 0, alias: false });
    expect(q.judge.match(adds("email", " FROM orders c"), q.w)).toBeNull(); // no such column there
    expect(q.judge.match(adds("email", " FROM customers x"), q.w)).toBeNull(); // c.email would name nothing
    const id = at("SELECT status FROM orders o", "status");
    expect(id.judge.match(adds("o.status", " FROM orders o"), id.w)).toMatchObject({ alias: false });
    expect(id.judge.match(adds("cus.status", " FROM customers cus"), id.w)).toBeNull(); // another table's
    const total = at(sql, "total_amount");
    const joined = (on: string) => adds("total_amount", `\nJOIN orders o ON ${on}`);
    expect(total.judge.match(joined("c.id = o.customer_id"), total.w)).toMatchObject({ repair: 0 });
    for (const [bad, why] of [[joined("c.id = o.nothing"), "no column o.nothing in its condition"], [adds("total_amount", " FROM nowhere o"), "adds no table nowhere"], [adds("nothing", " FROM orders o"), "no column nothing in what it adds"], [adds("total_amount", " x"), "adds no table"]] as const) {
      expect([total.judge.match(bad, total.w), total.judge.problem(bad, total.w, true)], why).toEqual([null, why]);
    }
  });

  it("takes a function up to its first argument, and a column named with its table", () => {
    const f = at("SELECT count(*) FROM orders o", "count");
    expect(f.judge.match(row("func", "COUNT", "COUNT($0)", true), f.w)!.end).toBe("SELECT count(".length);
    const c = at("SELECT status FROM orders o", "status");
    expect(c.judge.match(row("column", "o.status"), c.w)!.end).toBe("SELECT status".length);
    const q = at('SELECT "Order" FROM legacy."Account" a', '"Order"');
    expect(q.judge.match(row("column", "Order", '"Order"'), q.w)).not.toBeNull();
    expect(q.judge.match(row("column", "Order", "Order"), q.w)).toBeNull(); // unquoted it is another name
  });

  it("is not a template whose other words the query does not have", () => {
    const { judge, w } = at("SELECT o.id FROM orders o", "SELECT");
    expect(judge.match(row("snippet", "SELECT … FROM …", "SELECT * FROM $0", true), w)).toBeNull();
    expect(judge.match(row("keyword", "SELECT"), w)).not.toBeNull();
  });

  it("is not a statement template, also where the query starts as it does", () => {
    const { judge, w } = at("SELECT * FROM orders", "SELECT");
    const offered = complete({ text: "sele", offset: 4, dialect: "pg", engine: "pg", schema: null }).items.find((i) => i.label === "SELECT … FROM …")!;
    expect(judge.match({ ...row("snippet", offered.label, offered.insertText, true), detail: offered.detail }, w)).toBeNull();
    expect(judge.match(row("keyword", "SELECT"), w)).not.toBeNull();
  });
});

describe("wrong insertions", () => {
  it("finds the intended row that inserts another text", () => {
    const q = at('SELECT "Order" FROM legacy."Account" a', '"Order"');
    expect(q.judge.intends(row("column", "Order", "Order"), q.w)).toBe(true);
    const n = at("SELECT 1 FROM orders o WHERE o.status IS NULL", "NULL");
    const isNull = row("keyword", "IS NULL");
    expect([n.judge.intends(isNull, n.w), n.judge.match(isNull, n.w)]).toEqual([true, null]); // IS IS NULL
    expect(n.judge.intends(row("keyword", "NULL"), n.w)).toBe(false); // right, so never a wrong one
    const two = at("SELECT o.id FROM orders o JOIN customers c ON c.id = o.customer_id WHERE c.status = 'x'", "status");
    expect(two.judge.intends(row("column", "o.status"), two.w)).toBe(false); // another table's column
  });

  it("finds a keyword that cannot follow what is written", () => {
    const why = (sql: string, word: string, keyword: string, nth = 0) => { const t = at(sql, word, nth); return t.judge.problem(row("keyword", keyword), t.w, true); };
    const bad = /cannot stand here/;
    const JOIN = "SELECT o.id FROM orders o LEFT JOIN customers c ON c.id = o.customer_id WHERE o.id = 1 GROUP BY o.id ORDER BY o.id";
    for (const k of ["WHEN", "THEN", "END", "FROM", "DESC"]) expect(why(JOIN, "WHERE", k), k).toMatch(bad);
    for (const k of ["WHERE", "AND", "OR", "IS NULL", "LEFT JOIN", "GROUP BY", "LIMIT", "UNION ALL"]) expect(why(JOIN, "WHERE", k), k).toBeNull();
    expect(why(JOIN, "JOIN", "JSON_TABLE")).toMatch(/^LEFT must be followed by/);
    expect(why(JOIN, "JOIN", "JOIN")).toBeNull();
    for (const k of ["OR", "AND", "IN", "BETWEEN", "WHEN", "DESC"]) expect(why(JOIN, "LEFT", k), k).toMatch(bad); // after a table
    for (const k of ["WHERE", "LEFT JOIN", "ORDER BY", "TABLESAMPLE"]) expect(why(JOIN, "LEFT", k), k).toBeNull();
    expect(why(JOIN, "LEFT", "AS")).toMatch(bad); // `o` is the alias
    for (const k of ["WHERE", "FROM", "JOIN", "ON"]) expect(why(JOIN, "GROUP", k), k).toMatch(bad); // after WHERE
    expect(why(JOIN, "ORDER", "WHERE")).toMatch(bad);
    expect(why(JOIN, "ORDER", "HAVING")).toBeNull();
    const CASE = "SELECT CASE WHEN o.id = 1 THEN 2 ELSE 3 END FROM orders o ORDER BY o.id DESC LIMIT 5";
    expect(why(CASE, "THEN", "THEN")).toBeNull();
    expect(why(CASE, "THEN", "FROM")).toMatch(bad);
    expect(why(CASE, "ELSE", "END")).toBeNull();
    expect(why(CASE, "FROM", "ELSE")).toMatch(bad);
    expect(why(CASE, "DESC", "DESC")).toBeNull();
    expect(why(CASE, "LIMIT", "OR")).toMatch(bad); // DESC OR
    const OVER = "SELECT sum(o.id) OVER (PARTITION BY o.id ORDER BY o.id) FROM orders o";
    expect(why(OVER, "ORDER", "ORDER BY")).toBeNull();
    expect(why(OVER, "ORDER", "FROM")).toMatch(bad);
    expect(why("INSERT INTO orders (id) VALUES (1) ON CONFLICT (id) DO NOTHING", "ON", "ON CONFLICT")).toBeNull();
    expect(why("UPDATE orders SET status = 'x' WHERE id = 1", "WHERE", "FROM")).toBeNull();
    expect(why("SELECT count(*) FILTER (WHERE o.id = 1) FROM orders o", "FROM", "JOIN")).toMatch(bad);
  });

  it("calls no keyword impossible that the engine takes (review of 2026-12-16)", () => {
    const why = (dialect: Dialect, marked: string, keyword: string, named = false) => {
      const T = codeTokens(marked.slice(0, marked.indexOf("|")), dialect);
      return keywordProblem(T, T.length, keyword.split(" "), dialect, named);
    };
    const bad = /cannot stand here/;
    expect([following("IS", "sqlite"), following("IS", "pg")?.includes("NULL")]).toEqual([undefined, true]); // a IS b
    // ClickHouse names any expression; elsewhere only a select item or a table takes AS.
    for (const sql of ["SELECT 1 FROM t WHERE a + 1 |", "SELECT 1 FROM t GROUP BY toDate(a) |"]) {
      expect(why("clickHouse", sql, "AS"), sql).toBeNull();
      expect(why("pg", sql, "AS"), sql).toMatch(bad);
    }
    for (const sql of ["SELECT 1 FROM t x |", "SELECT 1 FROM t x JOIN u y ON y.a = x.a |"]) {
      expect(why("cockroachDb", sql, "AS OF SYSTEM TIME", true), sql).toBeNull();
      expect(why("pg", sql, "AS", true), sql).toMatch(bad);
    }
    for (const d of ["duckDb", "clickHouse"] as const) {
      expect(why(d, "SELECT 1 FROM t WINDOW w AS (ORDER BY a) |", "QUALIFY")).toBeNull();
      expect(why(d, "SELECT 1 FROM t QUALIFY a = 1 |", "WINDOW")).toMatch(bad);
    }
    expect(why("pg", "SELECT 1 FROM t WINDOW w |", "AS")).toBeNull();
    expect(why("pg", "WITH d AS (DELETE FROM t |", "WHERE")).toBeNull();
    expect(why("pg", "WITH d AS (UPDATE t |", "SET")).toBeNull();
    expect(why("pg", "WITH d AS (DELETE FROM t |", "SET")).toMatch(bad);
    expect(why("pg", "WITH d AS ((SELECT 1) |", "UNION ALL")).toBeNull();
    expect(why("pg", "SELECT upper((a) |", "UNION ALL")).toMatch(bad);
    expect(why("mySql", "INSERT INTO t |", "SET")).toBeNull();
    expect(why("pg", "INSERT INTO t |", "SET")).toMatch(bad);
    expect(why("mySql", "INSERT INTO t (a) VALUES (1) ON DUPLICATE KEY UPDATE a = b |", "IS NULL")).toBeNull();
    expect(why("mySql", "UPDATE t |", "IS NULL")).toMatch(bad);
    expect(why("tsql", "SELECT a INTO #t |", "FROM")).toBeNull();
    expect(why("tsql", "INSERT INTO t |", "FROM")).toMatch(bad);
    expect(why("oracle", "SELECT JSON_VALUE(d, '$.a' NULL |", "ON ERROR")).toBeNull();
    expect(why("oracle", "SELECT upper(d |", "ON ERROR")).toMatch(bad);
  });

  it("knows a window's own words, and DELETE's FROM", () => {
    const over = at("SELECT sum(o.id) OVER (ORDER BY o.id) FROM orders o", "ORDER");
    expect(over.judge.problem(row("keyword", "PARTITION BY"), over.w, true)).toBeNull();
    expect(over.judge.problem(row("column", "o.id"), over.w, true)).toBe("an operand after an operand");
    const named = at("SELECT sum(o.id) OVER w FROM orders o WINDOW w AS (ORDER BY o.id)", "ORDER");
    expect(named.judge.problem(row("keyword", "PARTITION BY"), named.w, true)).toBeNull();
    const lite = buildSchema("engine sqlite\ndatabase S\nuse common\nschema * -> main\n", COMMON);
    const is = readStatement("SELECT o.id FROM orders o WHERE o.status IS NULL", "sqlite", lite);
    expect(new Judge(is, lite).problem(row("column", "o.order_no"), is.words.at(-1)!, true)).toBeNull();
    const schema = buildSchema("engine mySql\ndatabase S\nuse common\nschema * -> S\n", COMMON);
    const st = readStatement("DELETE o FROM orders o WHERE o.id = 1", "mySql", schema);
    expect(new Judge(st, schema).problem(row("keyword", "FROM"), st.words.find((w) => w.start === 7)!, true)).toBeNull();
  });

  it("knows the words an engine leaves out", () => {
    const why = (sql: string, word: string, r: ListRow, engine: "mssql" | "mySql" | "pg") => {
      const schema = buildSchema(engine === "pg" ? PG : `engine ${engine}\ndatabase S\nuse common\nschema * -> ${engine === "mssql" ? "dbo" : "S"}\n`, COMMON);
      const st = readStatement(sql, engine === "mssql" ? "tsql" : engine, schema);
      return new Judge(st, schema).problem(r, st.words.find((w) => sql.slice(w.start, w.end) === word)!, true);
    };
    const orders = row("table", "orders");
    expect(why("INSERT INTO orders (id) VALUES (1)", "INTO", orders, "mssql")).toBeNull();
    expect(why("INSERT INTO orders (id) VALUES (1)", "INTO", orders, "mySql")).toBeNull();
    expect(why("INSERT INTO orders (id) VALUES (1)", "INTO", orders, "pg")).not.toBeNull();
    expect(why("DELETE FROM orders WHERE id = 1", "FROM", orders, "mssql")).toBeNull();
    expect(why("DELETE FROM orders WHERE id = 1", "FROM", orders, "pg")).not.toBeNull();
    expect(why("INSERT INTO orders (id) VALUES (1)", "INTO", row("table", "orders", "orders ord"), "mssql")).toBe("an alias where the statement takes none");
    // `FROM (customers c JOIN …)`: a join may be in parentheses.
    const nested = at("SELECT x.id FROM (SELECT id FROM orders) x", "SELECT", 1);
    expect(nested.judge.problem(row("table", "customers", "customers cus"), nested.w, true)).toBeNull();
    const body = at("WITH gone AS (DELETE FROM orders RETURNING id) SELECT count(*) FROM gone", "DELETE");
    expect(body.judge.problem(row("snippet", "DELETE FROM …", "DELETE FROM ${1:t} WHERE $0", true), body.w, true)).toBeNull();
    expect(body.judge.problem(row("func", "date", "date($0)", true), body.w, true)).toBe("a name where a statement starts");
    const lateral = at("SELECT x.id FROM orders o, LATERAL (SELECT id FROM customers) x", "SELECT", 1);
    expect(lateral.judge.problem(row("table", "customers", "customers cus"), lateral.w, true)).toBe("a table where a query goes");
  });

  it("finds a VALUES list of another size, and takes a type whose size is a field", () => {
    const schema = buildSchema("engine mySql\ndatabase S\nuse common\nschema * -> S\n", COMMON);
    const values = row("snippet", "VALUES (…)", "VALUES (${1:id}, ${2:quantity})", true);
    const sql = "INSERT INTO orders (id, status) VALUES (1, 'x') ON DUPLICATE KEY UPDATE status = VALUES(status)";
    const st = readStatement(sql, "mySql", schema);
    const judge = new Judge(st, schema);
    const [list, one] = st.words.filter((w) => sql.slice(w.start, w.end) === "VALUES");
    expect([judge.match(values, list) !== null, judge.intends(values, list) && !judge.match(values, list)]).toEqual([true, false]);
    expect([judge.match(values, one), judge.intends(values, one)]).toEqual([null, true]);
    expect(judge.problem(values, one, true)).toBe("a list of values where one value goes");
    const cast = at("SELECT o.total_amount::numeric FROM orders o", "numeric");
    expect(cast.judge.match(row("type", "numeric", "numeric(${1:18}, ${2:2})", true), cast.w)).toMatchObject({ end: "SELECT o.total_amount::numeric".length, alias: false });
  });

  it("finds a top row that names nothing or cannot stand there", () => {
    const why = (sql: string, word: string, r: ListRow, nth = 0) => { const t = at(sql, word, nth); return t.judge.problem(r, t.w, true); };
    const SQL = "SELECT o.id FROM orders o JOIN customers c ON c.id = o.customer_id WHERE o.status IS NULL ORDER BY o.id";
    expect(why(SQL, "o", row("column", "o.status"))).toBeNull();
    expect(why(SQL, "o", row("column", "x.status"))).toBe("no source x");
    expect(why(SQL, "o", row("column", "status"), 4)).toBe("the column status is ambiguous");
    expect(why(SQL, "o", row("keyword", "FROM"))).toBe("a clause word where a value goes");
    expect(why(SQL, "customers", row("table", "orders", "orders o"))).toBe("the alias o is taken");
    expect(why(SQL, "customers", row("table", "invoices"))).toBe("no table invoices");
    expect(why(SQL, "customers", row("table", "Account", "Account"))).toBe("no table Account"); // in legacy, and quoted
    expect(why(SQL, "WHERE", row("func", "width_bucket", "width_bucket($0)", true))).toBe("an operand after an operand");
    expect(why(SQL, "WHERE", row("snippet", "DELETE", "DELETE FROM ${1:t};", true))).toBe("a new statement without a ';' before it");
    expect(why(SQL, "IS", row("column", "o.id"))).toBe("an operand after an operand");
    expect(why(SQL, "NULL", row("func", "nullif", "nullif($0)", true))).toMatch(/^IS must be followed by/);
    expect(why(SQL, "BY", row("func", "btrim", "btrim($0)", true))).toMatch(/^ORDER must be followed by/);
    expect(why("INSERT INTO orders (order_no) SELECT 'x'", "orders", row("table", "orders", "orders ord"))).toBe("an alias where the statement takes none");
    expect(why("INSERT INTO orders (order_no) SELECT 'x'", "order_no", row("column", "email"))).toBe("no column email in the written table");
    // The template of a whole SET list, at a column and after its `=`.
    const all = row("snippet", "(all columns) = …", "status = ${1:status},\n\torder_no = ${2:order_no}", true);
    expect(why("UPDATE orders SET status = order_no", "order_no", all)).toBe("assignments where a value goes");
    expect(why("UPDATE orders SET status = order_no", "status", all)).toBeNull();
  });
});

describe("Cassandra's corpus: one table a statement, whose key decides", () => {
  const CASSANDRA = `
engine cassandra
database shop
use common
schema sales -> shop
nofk
type bigint -> bigint, int -> int, text -> text, money -> decimal
shop.readings: sensor_id uuid, day date, at timestamp, value double null, note text static null, tags map<text, frozen<set<text>>> null, place frozen<address> null, key((sensor_id, day), at desc)
shop."Mixed": "Id" int pk, "State" text
udt shop.address: city text, zip text
`;
  const schema = buildSchema(CASSANDRA, COMMON);
  const read = (sql: string) => { const st = readStatement(sql, "cql", schema); expect(st.errors, sql).toEqual([]); return st; };
  const words = (sql: string) => { const st = read(sql); return st.words.filter((w) => w.kind !== "keyword").map((w) => `${sql.slice(w.start, w.end)}:${w.kind}`); };
  const problem = (sql: string, word: string, r: ListRow, nth = 0) => {
    const st = read(sql);
    return new Judge(st, schema).problem(r, st.words.filter((x) => sql.slice(x.start, x.end) === word)[nth], true);
  };

  it("reads the key of a table, its static columns and a user's type as the driver gives them", () => {
    const of = (name: string) => schema.snapshot.objects.find((o) => o.name === name)!;
    expect(of("readings").columns!.map((c) => [c.name, c.type, c.pk, c.keyRole, c.keyPosition, c.keyDescending])).toEqual([
      ["sensor_id", "uuid", true, "partition", 1, undefined], ["day", "date", true, "partition", 2, undefined], ["at", "timestamp", true, "clustering", 1, true],
      ["value", "double", false, undefined, undefined, undefined], ["note", "text", false, "static", undefined, undefined],
      ["tags", "map<text, frozen<set<text>>>", false, undefined, undefined, undefined], ["place", "frozen<address>", false, undefined, undefined, undefined],
    ]);
    // A common table's first key column is the partition key; nothing there is an identity.
    expect(of("order_items").columns!.map((c) => c.keyRole)).toEqual(["partition", "clustering", undefined]);
    expect(of("orders").columns![0]).toMatchObject({ identity: false, nullable: false, keyRole: "partition", keyPosition: 1 });
    expect(of("address")).toMatchObject({ kind: "type", columns: [{ name: "city", nullable: true, pk: false }, { name: "zip" }] });
    // No other engine's snapshot says a role.
    expect(buildSchema(PG, COMMON).snapshot.objects.flatMap((o) => o.columns ?? []).filter((c) => "keyRole" in c)).toEqual([]);
  });

  it("names each word's kind, a field and a column to empty too", () => {
    expect(words("SELECT place.city, MAX(value) AS top FROM readings WHERE sensor_id = ? AND token(day) > 1")).toEqual(["place:column", "city:qualifiedColumn", "MAX:function", "value:column", "top:name", "readings:table", "sensor_id:column", "token:function", "day:column"]);
    expect(words("DELETE value, tags['a'] FROM readings USING TIMESTAMP 5 WHERE sensor_id = ? IF note = 'x'")).toEqual(["value:column", "tags:column", "readings:table", "sensor_id:column", "note:column"]);
    expect(words("BEGIN UNLOGGED BATCH INSERT INTO readings (at) VALUES (?); UPDATE readings USING TTL 5 SET value = 1 WHERE day = ?; APPLY BATCH;")).toEqual(["readings:table", "at:column", "readings:table", "value:column", "day:column"]);
    expect(words('SELECT "State" FROM "Mixed" WHERE "Id" = 1')).toEqual(['"State":column', '"Mixed":table', '"Id":column']);
    // Unquoted: lower case. A table that is not there says nothing of its columns.
    expect(readStatement("SELECT 1 FROM Mixed", "cql", schema).errors).toEqual(["no table Mixed"]);
    expect(readStatement('SELECT State FROM "Mixed"', "cql", schema).errors).toEqual(["no column State"]);
  });

  it("finds what a statement of CQL cannot take", () => {
    const S = "SELECT value FROM readings WHERE sensor_id = ? ORDER BY at";
    expect(problem(S, "readings", row("table", "readings", "readings r"))).toBe("an alias where the statement takes none");
    expect(problem(S, "readings", row("table", "readings"))).toBeNull();
    expect(problem(S, "at", row("column", "value"))).toMatch(/clustering columns/);
    expect(problem(S, "at", row("column", "at"))).toBeNull();
    expect(problem(S, "sensor_id", row("table", "readings"))).toBe("a table where a value goes");
    const U = "UPDATE readings SET value = 1 WHERE sensor_id = ?";
    expect(problem(U, "value", row("column", "day"))).toMatch(/part of the key/);
    expect(problem(U, "value", row("column", "note"))).toBeNull();
    expect(problem("SELECT place.city FROM readings", "city", row("column", "zip"))).toBeNull();
    expect(problem("SELECT place.city FROM readings", "city", row("column", "value"))).toBe("no such field");
    // DELETE names its columns or goes straight on.
    expect(problem("DELETE value FROM readings WHERE sensor_id = ?", "value", row("keyword", "FROM"))).toBeNull();
    expect(problem("SELECT value FROM readings", "value", row("keyword", "FROM"))).toBe("a clause word where a value goes");
    // `SELECT note, set|` takes the column and its table; SETTINGS is ClickHouse's clause, and a name here.
    const own = buildSchema(CASSANDRA + "shop.sensors: id int pk, note text, settings map<text, text>\n", COMMON);
    const sql = "SELECT note, settings FROM sensors", st = readStatement(sql, "cql", own), typed = "SELECT note, set";
    const taken: ListRow = { ...row("column", "settings"), adds: { at: typed.length, text: " FROM sensors", here: true, leads: true } };
    expect(new Judge(st, own).problem(taken, st.words.find((w) => sql.slice(w.start, w.end) === "settings")!, true, { text: typed, start: 13, offset: typed.length })).toBeNull();
    // A batch's next write needs no ';' before it.
    expect(problem("BEGIN BATCH UPDATE readings SET value = 1 WHERE sensor_id = ? APPLY BATCH", "UPDATE", row("snippet", "INSERT", "INSERT INTO t (a) VALUES (1)"))).toBeNull();
  });

  it("knows which words CQL lacks, and how its own go on", () => {
    const why = (marked: string, keyword: string, dialect: Dialect = "cql") => { const T = codeTokens(marked.slice(0, marked.indexOf("|")), dialect); return keywordProblem(T, T.length, keyword.split(" "), dialect, false); };
    for (const k of ["OR", "BETWEEN", "HAVING", "UNION", "JOIN", "OFFSET", "WHEN"]) expect(why("SELECT a FROM t WHERE a = 1 |", k), k).toMatch(/cannot stand here/);
    for (const k of ["AND", "GROUP BY", "ORDER BY", "PER PARTITION LIMIT", "LIMIT", "ALLOW FILTERING"]) expect(why("SELECT a FROM t WHERE a = 1 |", k), k).toBeNull();
    expect(why("SELECT a FROM t |", "AS")).toMatch(/cannot stand here/);
    expect(why("SELECT a FROM t |", "AS", "pg")).toBeNull();
    expect(why("SELECT a FROM t WHERE a = 1 |", "OR", "pg")).toBeNull();
    expect([following("PARTITION", "cql"), following("PARTITION", "pg"), following("ALLOW", "cql"), following("ALLOW", "pg")]).toEqual([["LIMIT"], ["BY"], ["FILTERING"], undefined]);
  });
});

describe("SQLite's PRAGMAs as tables", () => {
  it("are relations though no schema lists them, each its own", () => {
    const sqlite = readCorpus(path.resolve(__dirname, "..")).engines.find((e) => e.dialect === "sqlite")!;
    const sql = "SELECT ti.name FROM pragma_table_info('orders') ti", st = readStatement(sql, "sqlite", sqlite.schema), judge = new Judge(st, sqlite.schema);
    const w = st.words.find((x) => x.start === sql.indexOf("pragma"))!;
    const pragma = (name: string) => row("tableFunction", name, `${name}($0)`, true);
    expect([judge.problem(pragma("pragma_table_info"), w, true), judge.problem(pragma("pragma_threads"), w, true)]).toEqual([null, null]);
    expect(judge.match(pragma("pragma_table_info"), w)).not.toBeNull();
    expect(judge.match(pragma("pragma_threads"), w)).toBeNull();
  });
});

describe("the keys", () => {
  const offer = (rank: number, end: number, repair = 0): Offer => ({ rank, match: { end, repair, alias: repair > 0 } });
  const word = (text: string, ...offers: Offer[][]) => writeQuery(text, [{ start: 0, end: text.length, offers }]);

  it("are the fewest that write the text: Tab on the first row, arrows to one of the first five, or the letters", () => {
    // "customer_id": typed "cu", then Tab.
    expect(word("customer_id", [], [], [offer(0, 11)])).toEqual({ characters: 11, keys: 3, accepted: 1, aliasRepairs: 0 });
    // The third row at once: three times Down and Tab.
    expect(word("customer_id", [offer(2, 11)]).keys).toBe(4);
    // Not when it is no fewer keys than typing on.
    expect(word("id", [], [offer(0, 2)])).toMatchObject({ keys: 2, accepted: 0 });
    expect(word("orders o", [offer(0, 7, 3)])).toMatchObject({ keys: 5, accepted: 1, aliasRepairs: 1 });
  });

  it("never rise when a list gets better", () => {
    const first = [offer(0, 11)];
    expect(word("customer_id", [], first).keys).toBe(2);
    // The same, and the row is the fifth before a letter is typed: taking it there would cost six keys.
    expect(word("customer_id", [offer(4, 11)], first).keys).toBe(2);
    // A short row first hides no longer one below it, and a row that ends early is not taken when a later one writes more.
    expect(word("customers c ON c.id = x", [offer(0, 9), offer(1, 23)]).keys).toBe(3);
    expect(word("GROUP BY", [], [offer(0, 5)], [offer(0, 8)]).keys).toBe(3);
  });

  it("count a line break with its indentation as one key, and not what a row wrote", () => {
    expect(typedCharacters("a,\n    b", 0, 8)).toBe(4);
    expect(writeQuery("a,\n    b", [])).toMatchObject({ characters: 4, keys: 4 });
    const sql = "GROUP BY a";
    expect(writeQuery(sql, [{ start: 0, end: 5, offers: [[], [offer(0, 8)]] }, { start: 6, end: 8, offers: [[]] }, { start: 9, end: 10, offers: [[]] }])).toEqual({ characters: 10, keys: 4, accepted: 1, aliasRepairs: 0 });
  });

  it("expands a snippet as Monaco writes it", () => {
    expect(expandSnippet("COUNT($0)")).toEqual({ text: "COUNT()", stop: 6, closersOnly: true, fields: 0 });
    expect(expandSnippet("t ${1:a} ON ${1:a}.x = \\$b")).toEqual({ text: "t a ON a.x = $b", stop: 2, closersOnly: false, fields: 1 });
    expect(expandSnippet("f(${1:a\\}b}, ${2:c})")).toEqual({ text: "f(a}b, c)", stop: 2, closersOnly: true, fields: 2 });
  });
});

describe("the list", () => {
  it("opens on what the product's providers open it on", () => {
    const e = replayEngine(corpus("SELECT 1"));
    const t = (head: string, typed = "") => trigger(e, { head, typed, tail: "" });
    expect(t("SELECT ")).toEqual({ character: " " });
    expect(t("SELECT o.")).toEqual({ character: "." });
    expect(t("SELECT ", "o")).toEqual({ character: undefined });
    expect(t("SELECT a,\n       ")).toBeNull(); // the editor's indentation
    expect(t("SELECT a=")).toBeNull();
    expect(t("SELECT ", '"')).toBeNull(); // no trigger character on PostgreSQL; the next letter opens it
  });

  it("is ordered by Monaco: its comparator, then its score", () => {
    const monaco = getSuggestionComparator(1) as (a: unknown, b: unknown) => number;
    const item = (sort: string | undefined, label: string, kind = 0) => ({ row: row("column", label), completion: { kind }, textLabel: label, labelLow: label.toLowerCase(), sortTextLow: sort, position: { column: 1 }, editStart: { column: 1 }, provider: {} });
    const items = [item("2", "b"), item("1", "c"), item("2", "a"), item(undefined, "a"), item("2", "a", 5), item("1", "C"), item("", "z")];
    for (const a of items) for (const b of items) expect(Math.sign(compareItems(a, b))).toBe(Math.sign(monaco(a, b)));
    // A row whose filter text does not hold the typed word is gone; equal scores keep the sort order.
    const rows = [{ ...row("column", "status"), sortText: "2", filterText: "stastatus" }, { ...row("column", "start"), sortText: "1", filterText: "stastart" }, row("keyword", "ORDER BY")];
    expect(monacoOrder(rows, "sta").map((r) => r.label)).toEqual(["start", "status"]);
  });

  it("serves a longer word from an uncapped answer only", () => {
    const item = (label: string): CompletionItem => ({ label, kind: "column", isSnippet: false });
    const full = Array.from({ length: 500 }, (_, i) => item(`c${i}`));
    expect(answerFor([{ length: 0, items: [item("a")] }], "cust", 3)!.map((i) => i.label)).toEqual(["a"]);
    expect(answerFor([{ length: 0, items: full }, { length: 1, items: [item("b")] }], "cust", 3)!.map((i) => i.label)).toEqual(["b"]);
    expect(answerFor([{ length: 0, items: full }], "cust", 3)).toBeUndefined();
    // No name of a short word's answer matches the longer one: the names one typo away are asked for, once.
    expect(answerFor([{ length: 1, items: [] }], "custmer", 3)).toEqual([]);
    expect(answerFor([{ length: 1, items: [] }], "custmer", 4)).toBeUndefined();
    expect(answerFor([{ length: 1, items: [item("customers")] }], "custmer", 5)).toBeUndefined();
    expect(answerFor([{ length: 1, items: [item("customers")] }], "custome", 5)).toHaveLength(1);
    expect(answerFor([{ length: 4, items: [] }], "custmer", 6)).toEqual([]);
    // An opened quote is no letter of the name.
    expect(answerFor([{ length: 1, items: [item("ShippedAt")] }], "[shipped", 5)).toHaveLength(1);
    expect(answerFor([{ length: 1, items: [item("ShippedAt")] }], "[shippde", 6)).toHaveLength(1);
    expect(answerFor([{ length: 1, items: [item("ShippedAt")] }], "[shippde", 7)).toBeUndefined();
  });
});

describe("a run", () => {
  it("gives the same numbers for the same input, and fails on answers that are not the plan's", () => {
    const c = corpus("SELECT o.status, count(*)\nFROM orders o\nJOIN customers c ON c.id = o.customer_id\nWHERE o.status IS NULL\nGROUP BY o.status;");
    const p = plan(c);
    expect(plan(c)).toEqual(p);
    const answers: Tier2Answers = { items: [], answers: p.requests.map((r) => [{ length: r.from, items: [] }]), ms: [] };
    const run = () => { const s = score(c, p.from, answers, []); return { ...s, tier1Ms: [], listMs: [] }; };
    const first = run();
    expect(run()).toEqual(first);
    expect(first.keys.keys).toBeLessThan(first.keys.characters);
    expect(first.requests.characters).toBe(first.keys.characters);
    expect(first.requests.slow).toBeGreaterThan(0);
    const s = summarize([first]);
    // `o.status` is typed before FROM names `o`: outside the headline shares, the alias outside both.
    expect(Object.keys(first.modes.before).sort()).toEqual(["alias", "qualifiedColumn"]);
    expect(first.modes.typing.qualifiedColumn!.typed.positions).toBe(2 * ("status".length - 1)); // WHERE and GROUP BY
    expect(first.modes.before.qualifiedColumn!.typed.positions).toBe("status".length - 1);
    expect(s.beforeFirst).toBe(20); // `o.st` finds the column and its FROM; after one letter nothing is guessed yet
    expect(summarize([{ ...first, modes: { ...first.modes, before: {} } }])).toMatchObject({ typedFirst: s.typedFirst, startFirst: s.startFirst, beforeFirst: 0 });
    expect(s.startFirst).toBeGreaterThanOrEqual(s.startTop5);
    expect(s.typedFirst).toBeGreaterThanOrEqual(s.typedTop5);
    // A row for the right column that writes another name reaches the run's list of wrong insertions.
    expect(first.wrongIntended).toEqual([]);
    const misread = { items: [{ label: "of.status", kind: "column" as const, isSnippet: false }], answers: p.requests.map((r) => [{ length: r.from, items: [0] }]), ms: [] };
    expect(score(c, p.from, misread, []).wrongIntended.map((x) => x.row)).toContain('column of.status → "of.status"');
    expect(() => score(c, p.from, { ...answers, answers: answers.answers.slice(1) }, [])).toThrow(/tier-2 answers/);
  });
});
