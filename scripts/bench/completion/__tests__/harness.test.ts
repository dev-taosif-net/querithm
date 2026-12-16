// The completion benchmark's own rules: what counts as the right row, how the keys are counted, what a wrong insertion is,
// when a list opens, and that the same input gives the same numbers.
// @vitest-environment jsdom
import { describe, expect, it } from "vitest";
// @ts-expect-error -- Monaco's internal ESM module ships no type declarations.
import { getSuggestionComparator } from "monaco-editor/esm/vs/editor/contrib/suggest/browser/suggest.js";
import type { ListRow } from "../../../../src/editor/completion/list";
import type { CompletionItem } from "../../../../src/ipc/contract";
import type { EngineCorpus } from "../corpus";
import { parseQueries } from "../corpusFile";
import { Judge, expandSnippet } from "../judge";
import { plan, score, summarize, typedCharacters, writeQuery, writeWord, type Offer, type Tier2Answers } from "../measure";
import { answerFor, compareItems, monacoOrder, replayEngine, trigger } from "../replay";
import { buildSchema, splitTop } from "../schemaFile";
import { readStatement } from "../statement";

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
    expect(judge.match(row("snippet", "SELECT … FROM …", "SELECT * FROM $0;", true), w)).toBeNull();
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
  });
});

describe("the keys", () => {
  const offer = (rank: number, end: number, repair = 0): Offer => ({ rank, match: { end, repair, alias: repair > 0 } });
  const none: Offer = { rank: -1, match: null };

  it("takes the right row with Tab as soon as it is first, or with arrows among the first five", () => {
    // "customer_id": typed "cu", then Tab.
    expect(writeWord("customer_id", 0, 11, [none, none, offer(0, 11)])).toEqual({ end: 11, keys: 3, accepted: true, aliasRepair: false });
    // The third row at once: three times Down and Tab.
    expect(writeWord("customer_id", 0, 11, [offer(2, 11)])).toEqual({ end: 11, keys: 4, accepted: true, aliasRepair: false });
    // Not when it is no fewer keys than typing on.
    expect(writeWord("id", 0, 2, [none, offer(0, 2)])).toEqual({ end: 2, keys: 2, accepted: false, aliasRepair: false });
    expect(writeWord("orders o", 0, 6, [offer(0, 7, 3)])).toEqual({ end: 7, keys: 4, accepted: true, aliasRepair: true });
  });

  it("counts a line break with its indentation as one key, and skips what a row wrote", () => {
    expect(typedCharacters("a,\n    b", 0, 8)).toBe(4);
    const sql = "GROUP BY a";
    expect(writeQuery(sql, [{ start: 0, end: 5, offers: [none, offer(0, 8)] }, { start: 6, end: 8, offers: [none] }, { start: 9, end: 10, offers: [none] }])).toEqual({ characters: 10, keys: 4, accepted: 1, aliasRepairs: 0 });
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
    expect(s.startFirst).toBeGreaterThanOrEqual(s.startTop5);
    expect(s.typedFirst).toBeGreaterThanOrEqual(s.typedTop5);
    expect(first.wrongIntended.map((x) => x.row)).toContain('keyword IS NULL → "IS NULL"');
    expect(() => score(c, p.from, { ...answers, answers: answers.answers.slice(1) }, [])).toThrow(/tier-2 answers/);
  });
});
