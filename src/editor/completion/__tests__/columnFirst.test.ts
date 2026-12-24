// Column-first completion (completion Phase 2 slice 4): a column of a table the statement does not read yet, on every
// engine, with the FROM or JOIN it adds. Each case is the whole text after accepting the row, the cursor at `|`.
import { describe, expect, it } from "vitest";
import type { Dialect, SnapFk, SnapObject } from "../../../ipc/contract";
import { columnIndex, ownWord, warmColumns } from "../columnIndex";
import { joinSides, placeFor } from "../addPlace";
import { complete } from "../complete";
import { getStream } from "../lexer";
import { mergeTiers, wordRange } from "../list";
import { buildSchemaIndex } from "../schemaIndex";
import type { ColumnHit, ColumnQuery, CompletionRequest, SchemaIndex, Tier1Item } from "../types";
import { at } from "./fixture";
import { FUNCTIONS } from "./fixtures/addedJoins";
import { countReads } from "./fixtures/countReads";
import { largeSchema } from "./fixtures/largeSchema";

const DIALECTS: Dialect[] = ["tsql", "pg", "mySql", "oracle", "sqlite", "duckDb", "clickHouse", "cockroachDb"];
const SCHEMA: Record<Dialect, string> = { tsql: "dbo", pg: "public", mySql: "shop", oracle: "APP", sqlite: "main", duckDb: "main", clickHouse: "shop", cockroachDb: "public", cql: "shop" };

/** `id* customer_id note?`: `*` marks the key, `?` a column that may be NULL. */
type Tables = Record<string, string>;
type Fk = [child: string, column: string, parent: string, refs: string];
function schema(d: Dialect, tables: Tables, fks: Fk[] = [], schemas: Record<string, string> = {}): SchemaIndex {
  const N = (s: string) => (d === "oracle" ? s.toUpperCase() : s);
  const names = Object.keys(tables), id = (t: string) => names.indexOf(t) + 1;
  const objects: SnapObject[] = names.map((name) => ({
    id: id(name), schema: N(schemas[name] ?? SCHEMA[d]), name: N(name.split("@")[0]), kind: "table" as const,
    columns: tables[name].split(" ").map((c, i) => ({ name: N(c.replace(/[*?]/, "").replace("~", " ")), type: "bigint", nullable: c.endsWith("?"), identity: false, computed: false, pk: c.endsWith("*"), ordinal: i + 1 })),
  }));
  const keys = fks.map(([c, col, p, ref], i): SnapFk => ({ name: `fk${i}`, parent: id(c), referenced: id(p), columns: [{ parent: N(col), referenced: N(ref) }] }));
  return buildSchemaIndex({ profileId: "p", database: "shop", status: "fresh", objects, fks: keys }, d, ["shop"], "APP");
}
const SHOP: Tables = {
  customers: "id* full_name email status", orders: "id* customer_id order_no total status", order_lines: "id* order_id product_id quantity", products: "id* title price status",
  users: "id* login", user_roles: "user_id* role_id*", roles: "id* role_title", notes: "id* remark status", audits: "id* happened_on status", bins: "id* shelf status", carts: "id* basket status", tills: "id* drawer status", depots: "id* gate status", vans: "id* plate status",
};
const FKS: Fk[] = [["orders", "customer_id", "customers", "id"], ["order_lines", "order_id", "orders", "id"], ["order_lines", "product_id", "products", "id"], ["user_roles", "user_id", "users", "id"], ["user_roles", "role_id", "roles", "id"]];

/** The join to the one row a key points at: never a plain one, which loses a row whose key was never checked; ClickHouse holds no key to be one of its kind. */
const JOIN = (d: Dialect): string => (d === "clickHouse" ? "LEFT ANY JOIN" : "LEFT JOIN");

const list = (d: Dialect, sql: string, idx: SchemaIndex, o: Partial<CompletionRequest> = {}) => {
  const { text, offset } = at(sql);
  return { text, offset, items: complete({ text, offset, dialect: d, schema: idx, ...o }).items };
};
/** What accepting a row leaves, as providers.ts does it: the column in place of the word, the table at its place. */
function accepted(text: string, offset: number, item: Tier1Item, d: Dialect): string {
  const open = /["[`]?[\w$#@]*$/.exec(text.slice(0, offset))!.index;
  const rest = /^[\w$#@]*/.exec(text.slice(offset))![0].length;
  const start = item.adds!.here || item.adds!.at >= offset ? open : offset;
  const ins = `${item.insertText ?? item.label}|`, put = item.adds!.at;
  let out = `${text.slice(0, start)}${ins}${text.slice(offset + rest, put)}${item.adds!.text}${text.slice(put)}`;
  for (const x of [...(item.adds!.also ?? [])].reverse()) {
    const to = x.at < start ? x.at : x.at + ins.length + start - offset - rest + (x.at >= put ? item.adds!.text.length : 0);
    out = out.slice(0, to) + x.text + out.slice(to);
  }
  return d === "oracle" ? out.replace(/\b[A-Z][A-Z_]*\b/g, (w) => (/^(SELECT|FROM|WHERE|JOIN|LEFT|ON|AND|ORDER|GROUP|BY|UNION|ALL|WITH|AS|INSERT|INTO|DISTINCT|SUM|TOP|CASE|WHEN|THEN|END|EXISTS|COUNT|OVER|IN|LIMIT|CROSS|NATURAL|FETCH|ROW_NUMBER|FIRST|ROWS|ONLY|MAX|DESC|HAVING|RIGHT|FULL)$/.test(w) ? w : w.toLowerCase())) : out;
}
const foreign = (d: Dialect, sql: string, idx: SchemaIndex, o: Partial<CompletionRequest> = {}) => {
  const { text, offset, items } = list(d, sql, idx, o);
  return items.filter((i) => i.adds).map((i) => accepted(text, offset, i, d));
};

describe.each(DIALECTS)("%s", (d) => {
  const shop = schema(d, SHOP, FKS);
  const one = (sql: string, o: Partial<CompletionRequest> = {}) => foreign(d, sql, shop, o)[0];

  it("nothing is read yet: the column's table goes into a FROM, the cursor stays behind the column", () => {
    expect(one("SELECT full_n|")).toBe("SELECT cus.full_name| FROM customers cus");
    expect(one("SELECT full_n|;")).toBe("SELECT cus.full_name| FROM customers cus;");
    expect(one("SELECT DISTINCT full_n|")).toBe("SELECT DISTINCT cus.full_name| FROM customers cus");
    expect(one("SELECT full_n|", { autoAlias: false })).toBe("SELECT full_name| FROM customers");
    const { items } = list(d, "SELECT full_n|", shop);
    expect(items[0]).toMatchObject({ kind: "column" });
    expect(items[0].label.toLowerCase()).toBe("full_name — customers");
    expect(items[0].detail!.toLowerCase()).toBe(`${SCHEMA[d].toLowerCase()}.customers · bigint · adds from customers cus`);
  });

  it("the alias typed is the table's, and the columns written under it are too", () => {
    expect(one("SELECT c.fu|")).toBe("SELECT c.full_name| FROM customers c");
    expect(one("SELECT c.email, c.fu|")).toBe("SELECT c.email, c.full_name| FROM customers c");
    expect(foreign(d, "SELECT c.quantity, c.fu|", shop)).toEqual([]);
    expect(one("SELECT id, email, sta|")).toBe("SELECT id, email, cus.status| FROM customers cus");
    expect(foreign(d, "SELECT x.fu|", shop)).toEqual([]); // stands for no table that has it
  });

  it("the FROM goes after the select list, before the clauses that are there", () => {
    expect(one("SELECT full_n| WHERE 1 = 1")).toBe("SELECT cus.full_name| FROM customers cus WHERE 1 = 1");
    expect(one("SELECT full_n|, 1 AS one ORDER BY 2")).toBe("SELECT cus.full_name|, 1 AS one FROM customers cus ORDER BY 2");
    expect(one("SELECT\n  full_n|,\n  1 AS one\nORDER BY 2")).toBe("SELECT\n  cus.full_name|,\n  1 AS one\nFROM customers cus\nORDER BY 2");
    expect(one("  SELECT 1,\n    full_n|")).toBe("  SELECT 1,\n    cus.full_name|\n  FROM customers cus");
    expect(one("SELECT full_n| -- the name\nWHERE 1 = 1")).toBe("SELECT cus.full_name|\nFROM customers cus -- the name\nWHERE 1 = 1");
    expect(one("SELECT full_n|;\nSELECT 2;")).toBe("SELECT cus.full_name| FROM customers cus;\nSELECT 2;");
  });

  it("in the query the cursor is in: a subquery, a UNION's branch, a CTE, INSERT … SELECT", () => {
    expect(one("SELECT * FROM orders o WHERE o.customer_id IN (SELECT full_n|)")).toBe("SELECT * FROM orders o WHERE o.customer_id IN (SELECT cus.full_name| FROM customers cus)");
    expect(one("SELECT o.id FROM orders o UNION ALL SELECT full_n|")).toBe("SELECT o.id FROM orders o UNION ALL SELECT cus.full_name| FROM customers cus");
    expect(one("SELECT full_n| UNION ALL SELECT o.id FROM orders o")).toBe("SELECT cus.full_name| FROM customers cus UNION ALL SELECT o.id FROM orders o");
    expect(one("WITH x AS (SELECT full_n|) SELECT * FROM x")).toBe("WITH x AS (SELECT cus.full_name| FROM customers cus) SELECT * FROM x");
    expect(one("INSERT INTO notes (remark) SELECT full_n|")).toBe("INSERT INTO notes (remark) SELECT cus.full_name| FROM customers cus");
    // A CTE's column, and not in its own body or an earlier one's.
    const cte = "WITH recent AS (SELECT o.order_no AS lately FROM orders o) ";
    expect(one(`${cte}SELECT late|`, { autoAlias: false })).toBe(`${cte}SELECT lately| FROM recent`);
    expect(one(`${cte}SELECT late|`)).toBe(`${cte}SELECT rec.lately| FROM recent rec`);
    expect(foreign(d, "WITH a AS (SELECT late|), b AS (SELECT o.order_no AS lately FROM orders o) SELECT 1 FROM b", shop)).toEqual([]);
  });

  it("inside a call still open, the call is closed first; inside a closed one it goes after the list", () => {
    expect(one("SELECT SUM(quant|")).toBe("SELECT SUM(ol.quantity|) FROM order_lines ol");
    expect(one("SELECT ROW_NUMBER() OVER (ORDER BY quant|")).toBe("SELECT ROW_NUMBER() OVER (ORDER BY ol.quantity|) FROM order_lines ol");
    expect(one("SELECT SUM(quant|) AS n")).toBe("SELECT SUM(ol.quantity|) AS n FROM order_lines ol");
    expect(one("SELECT CASE WHEN quant| THEN 1 END")).toBe("SELECT CASE WHEN ol.quantity| THEN 1 END FROM order_lines ol");
  });

  it("with a FROM: the join of a table that links to it, or over a link table, and no other", () => {
    expect(one("SELECT full_n| FROM orders o")).toBe(`SELECT cus.full_name| FROM orders o ${JOIN(d)} customers cus ON o.customer_id = cus.id`);
    expect(one("SELECT full_n| FROM orders o WHERE o.id = 1")).toBe(`SELECT cus.full_name| FROM orders o ${JOIN(d)} customers cus ON o.customer_id = cus.id WHERE o.id = 1`);
    expect(one("SELECT role_t| FROM users u")).toBe("SELECT rol.role_title| FROM users u LEFT JOIN user_roles ur ON u.id = ur.user_id LEFT JOIN roles rol ON ur.role_id = rol.id");
    expect(one("SELECT r.role_t| FROM users u")).toBe("SELECT r.role_title| FROM users u LEFT JOIN user_roles ur ON u.id = ur.user_id LEFT JOIN roles r ON ur.role_id = r.id");
    expect(one("SELECT c.fu| FROM orders o")).toBe(`SELECT c.full_name| FROM orders o ${JOIN(d)} customers c ON o.customer_id = c.id`);
    expect(one("SELECT\n  full_n|\nFROM orders o\nWHERE o.id = 1")).toBe(`SELECT\n  cus.full_name|\nFROM orders o\n${JOIN(d)} customers cus ON o.customer_id = cus.id\nWHERE o.id = 1`);
    if (d !== "clickHouse") expect(one("SELECT quant| FROM customers c LEFT JOIN orders o ON o.customer_id = c.id")).toBe("SELECT ol.quantity| FROM customers c LEFT JOIN orders o ON o.customer_id = c.id LEFT JOIN order_lines ol ON o.id = ol.order_id");
    expect(foreign(d, "SELECT remar| FROM orders o", shop)).toEqual([]); // notes link to nothing
    expect(foreign(d, "SELECT full_n| FROM customers c", shop)).toEqual([]); // in scope
  });

  it("a column in scope stands above every other table's", () => {
    const { items } = list(d, "SELECT sta| FROM orders o", shop);
    const first = items.findIndex((i) => i.adds), own = items.findIndex((i) => i.kind === "column" && !i.adds);
    expect(own).toBe(0);
    expect(first).toBeGreaterThan(own);
    // The select list of a query without a FROM, in one that has: the outer columns first.
    const inner = list(d, "SELECT * FROM orders o WHERE EXISTS (SELECT sta|)", shop).items;
    expect(inner[0].adds).toBeUndefined();
  });

  it("not where the place is not certain, nor for another kind of name", () => {
    for (const sql of [
      "SELECT full_n| FROM", "SELECT full_n| FROM orders o JOIN", "SELECT full_n| FROM orders o JOIN users u", "SELECT 1 AS full_n|", "SELECT id full_n|",
      "SELECT 1 FROM orders o WHERE full_n|", "UPDATE orders SET full_n|", "SELECT COUNT(full_n|, 1", "full_n|", "SELECT 'full_n|", "SELECT -- full_n|",
      "INSERT INTO orders (full_n|",
    ]) expect(foreign(d, sql, shop), sql).toEqual([]);
  });

  it("from two letters on, from one with Ctrl+Space, right after an alias's dot too; off by the setting", () => {
    expect(foreign(d, "SELECT f|", shop)).toEqual([]);
    expect(foreign(d, "SELECT c.|", shop)).toEqual([]);
    expect(foreign(d, "SELECT f|", shop, { manual: true })[0]).toBe("SELECT cus.full_name| FROM customers cus");
    expect(foreign(d, "SELECT |", shop, { manual: true })).toEqual([]);
    expect(foreign(d, "SELECT ol.|", shop, { manual: true })).toContain("SELECT ol.quantity| FROM order_lines ol");
    expect(foreign(d, "SELECT full_n|", shop, { foreignColumns: false })).toEqual([]);
  });

  it("the letters of a common function or word mean that, and a name that many tables have is no guess to take with Tab", () => {
    const counts = schema(d, { visits: "id* counted_on" });
    expect(list(d, "SELECT cou|", counts).items[0]).toMatchObject({ kind: "func" });
    const rows = list(d, "SELECT stat|", shop).items.filter((i) => i.adds);
    expect(rows.length).toBe(4); // capped per name
    expect(foreign(d, "SELECT stat|", shop, { usage: new Map([["audits", 3]]) })[0]).toContain("FROM audits ");
  });

  it("a list that names its columns with aliases is offered none without one, but for Ctrl+Space", () => {
    expect(foreign(d, "SELECT c.email, quant|", shop)).toEqual([]);
    expect(one("SELECT c.email, quant|", { manual: true })).toBe("SELECT c.email, ol.quantity| FROM order_lines ol");
    // A column of a table that lacks the others is listed below what the letters begin.
    const idx = schema(d, { lanes: "id* floor_no", spots: "id* remark" });
    const { items } = list(d, "SELECT remark, flo|", idx);
    expect(items[0].kind).toBe(d === "sqlite" ? "column" : "func"); // SQLite has no FLOOR
    expect(items.some((i) => i.adds)).toBe(true);
  });

  it("tables of one name in two schemas are two rows, each written with its own", () => {
    if (d === "mySql" || d === "clickHouse" || d === "sqlite") return; // one database is one schema there
    const idx = schema(d, { "people@a": "id* nickname", "people@b": "id* nickname" }, [], { "people@a": "crm", "people@b": "hr" });
    const items = list(d, "SELECT nick|", idx).items.filter((i) => i.adds);
    expect(items.map((i) => i.label.toLowerCase()).sort()).toEqual(["nickname — crm.people", "nickname — hr.people"]);
    expect(foreign(d, "SELECT nick|", idx).sort()).toEqual(["crm", "hr"].map((s) => `SELECT peo.nickname| FROM ${s}.people peo`));
  });

  it("a name that needs quotes is written with them, also inside an opened one", () => {
    const q = (s: string) => (d === "tsql" ? `[${s}]` : d === "mySql" || d === "clickHouse" ? `\`${s}\`` : `"${s}"`);
    const idx = schema(d, { crates: "id* Batch~No" }), N = (s: string) => (d === "oracle" ? s.toUpperCase() : s);
    expect(list(d, "SELECT batc|", idx).items.find((i) => i.adds)!.insertText).toBe(`cra.${q(N("Batch No"))}`);
    const open = list(d, `SELECT c.${q("x")[0]}Bat|`, idx).items.find((i) => i.adds)!;
    expect(open.insertText).toBe(q(N("Batch No")));
    expect(open.adds).toMatchObject({ here: true, text: ` FROM ${N("crates")} c` });
    const bare = list(d, `SELECT ${q("x")[0]}Bat|`, idx).items.find((i) => i.adds)!;
    expect(bare.insertText).toBe(`cra.${q(N("Batch No"))}`);
  });
});

it("engines' own clauses end the list or go with it", () => {
  const of = (d: Dialect, sql: string) => foreign(d, sql, schema(d, SHOP, FKS))[0];
  expect(of("tsql", "SELECT TOP 5 full_n|")).toBe("SELECT TOP 5 cus.full_name| FROM customers cus");
  expect(of("tsql", "SELECT TOP (5) WITH TIES full_n|")).toBe("SELECT TOP (5) WITH TIES cus.full_name| FROM customers cus");
  expect(of("tsql", "SELECT full_n|\nSELECT 2")).toBe("SELECT cus.full_name| FROM customers cus\nSELECT 2");
  expect(of("tsql", "SELECT full_n| INTO #t FROM orders o")).toBeUndefined();
  expect(of("tsql", "SELECT full_n| FROM orders o WITH (NOLOCK) OPTION (RECOMPILE)")).toBe("SELECT cus.full_name| FROM orders o WITH (NOLOCK) LEFT JOIN customers cus ON o.customer_id = cus.id OPTION (RECOMPILE)");
  expect(of("tsql", "SELECT full_n| FROM orders FOR SYSTEM_TIME AS OF '2020-01-01' o WHERE 1 = 1")).toBe("SELECT cus.full_name| FROM orders FOR SYSTEM_TIME AS OF '2020-01-01' o LEFT JOIN customers cus ON o.customer_id = cus.id WHERE 1 = 1");
  expect(of("pg", "SELECT DISTINCT ON (1) full_n|")).toBe("SELECT DISTINCT ON (1) cus.full_name| FROM customers cus");
  expect(of("oracle", "SELECT full_n| FROM orders o START WITH o.id = 1 CONNECT BY o.id = 2")).toBe("SELECT cus.full_name| FROM orders o LEFT JOIN customers cus ON o.customer_id = cus.id start WITH o.id = 1 connect BY o.id = 2");
  expect(of("duckDb", "FROM orders o SELECT full_n|")).toBeUndefined();
  expect(of("clickHouse", "SELECT full_n| FROM orders AS o FINAL SETTINGS max_threads = 1")).toBe("SELECT cus.full_name| FROM orders AS o FINAL LEFT ANY JOIN customers cus ON o.customer_id = cus.id SETTINGS max_threads = 1");
  expect(of("clickHouse", "SELECT full_n| FORMAT JSON")).toBe("SELECT cus.full_name| FROM customers cus FORMAT JSON");
});

it("no row of more than one table's comma list, but the last one's; SQLite's as the others'", () => {
  expect(foreign("pg", "SELECT full_n| FROM orders o, notes n", schema("pg", SHOP, FKS))).toEqual([]);
  expect(foreign("pg", "SELECT full_n| FROM notes n, orders o", schema("pg", SHOP, FKS))[0]).toBe("SELECT cus.full_name| FROM notes n, orders o LEFT JOIN customers cus ON o.customer_id = cus.id");
});

describe.each(DIALECTS)("%s: what the added join does to the query", (d) => {
  const idx = schema(d, {
    customers: "id* full_name status region", orders: "id* customer_id agent_id? order_no total status", order_lines: "id* order_id product_id quantity status", products: "id* title status",
    agents: "id* nickname status", receipts: "order_id* paid_on",
  }, [["orders", "customer_id", "customers", "id"], ["orders", "agent_id", "agents", "id"], ["order_lines", "order_id", "orders", "id"], ["order_lines", "product_id", "products", "id"], ["receipts", "order_id", "orders", "id"]]);
  const of = (sql: string) => foreign(d, sql, idx)[0];

  it("the query's own names that the new table has too get their table in the same edit", () => {
    expect(of("SELECT id, total, full_n| FROM orders WHERE status = 'x' ORDER BY id")).toBe(`SELECT orders.id, total, cus.full_name| FROM orders ${JOIN(d)} customers cus ON orders.customer_id = cus.id WHERE orders.status = 'x' ORDER BY orders.id`);
    expect(of("SELECT COUNT(id), full_n| FROM orders o GROUP BY status HAVING MAX(id) > 1")).toBe(`SELECT COUNT(o.id), cus.full_name| FROM orders o ${JOIN(d)} customers cus ON o.customer_id = cus.id GROUP BY o.status HAVING MAX(o.id) > 1`);
    expect(of("SELECT full_n|, o.id, total * id AS z FROM orders o")).toBe(`SELECT cus.full_name|, o.id, total * o.id AS z FROM orders o ${JOIN(d)} customers cus ON o.customer_id = cus.id`);
    if (d !== "oracle") expect(of("SELECT *, full_n| FROM orders o")).toBe(`SELECT o.*, cus.full_name| FROM orders o ${JOIN(d)} customers cus ON o.customer_id = cus.id`);
    // An alias of the list is what ORDER BY means; a subquery that mentions none of the new table's names is left alone.
    expect(of("SELECT total AS region, full_n| FROM orders o WHERE o.id IN (SELECT order_id FROM order_lines) ORDER BY region DESC"))
      .toBe(`SELECT total AS region, cus.full_name| FROM orders o ${JOIN(d)} customers cus ON o.customer_id = cus.id WHERE o.id IN (SELECT order_id FROM order_lines) ORDER BY region DESC`);
    expect(of("SELECT full_n| FROM (SELECT * FROM orders) o WHERE status = 1")).toBe(`SELECT cus.full_name| FROM (SELECT * FROM orders) o ${JOIN(d)} customers cus ON o.customer_id = cus.id WHERE o.status = 1`);
  });

  it("no row where a name's table cannot be told, or the new table would take it", () => {
    for (const sql of [
      "SELECT id, full_n| FROM orders o JOIN products p ON p.id = o.id", // either's
      "SELECT id, full_n| FROM orders o JOIN unknown_table u ON u.x = o.id",
      "SELECT total AS region, full_n| FROM orders o GROUP BY region", // the alias today
      "SELECT region, full_n| FROM orders o", // no column of orders
      "SELECT *, full_n| FROM orders o JOIN products p ON p.id = o.id",
    ]) expect(foreign(d, sql, idx), sql).toEqual([]);
  });

  it("no row of the query goes: LEFT JOIN where its table, or the key it holds, may be NULL", () => {
    expect(of("SELECT nickn| FROM orders o")).toBe(`SELECT agn.nickname| FROM orders o ${JOIN(d)} agents agn ON o.agent_id = agn.id`);
    // ClickHouse names the columns of two joins otherwise than those of one: no second one is added.
    if (d === "clickHouse") expect(of("SELECT full_n| FROM orders o LEFT JOIN products p ON p.id = o.id")).toBeUndefined();
    else for (const from of ["orders o LEFT JOIN products p ON p.id = o.id", "products p LEFT JOIN orders o ON o.id = p.id", "orders o RIGHT JOIN products p ON p.id = o.id", "orders o FULL JOIN products p ON p.id = o.id", "products p LEFT JOIN (orders o JOIN agents a ON a.id = o.agent_id) ON o.id = p.id"])
      expect(of(`SELECT full_n| FROM ${from}`), from).toBe(`SELECT cus.full_name| FROM ${from} LEFT JOIN customers cus ON o.customer_id = cus.id`);
    // A table that points at the query's may have no row for one of them, nor may what only the names or the user link.
    expect(of("SELECT quant| FROM orders o")).toBe("SELECT ol.quantity| FROM orders o LEFT JOIN order_lines ol ON o.id = ol.order_id");
    const loose = schema(d, { customers: "id* full_name", orders: "id* customer_id", tills: "id* keeper", staff: "id* nickname" });
    loose.declaredJoins = () => [{ schema: loose.objects[2].schema, table: loose.objects[2].name, columns: [loose.objects[2].columns![1].name], refSchema: loose.objects[3].schema, refTable: loose.objects[3].name, refColumns: [loose.objects[3].columns![0].name] }];
    expect(foreign(d, "SELECT full_n| FROM orders o", loose)).toEqual([`SELECT cus.full_name| FROM orders o ${JOIN(d)} customers cus ON o.customer_id = cus.id`]);
    expect(foreign(d, "SELECT nickn| FROM tills t", loose)).toEqual([`SELECT sta.nickname| FROM tills t ${JOIN(d)} staff sta ON t.keeper = sta.id`]);
    // At most one receipt an order, and maybe none.
    expect(of("SELECT paid_| FROM orders o")).toBe(`SELECT rec.paid_on| FROM orders o ${JOIN(d)} receipts rec ON o.id = rec.order_id`);
  });

  it("a join that repeats the query's rows says so, is never the first, and is not offered where rows are counted", () => {
    const { items } = list(d, "SELECT o.total, quant| FROM orders o", idx);
    const row = items.find((i) => i.adds)!;
    expect(row.detail!.toLowerCase()).toBe(`${SCHEMA[d].toLowerCase()}.order_lines · bigint · adds left join order_lines ol on o.id = ol.order_id · several rows per order`);
    expect(row.adds!.leads).toBe(false);
    expect(list(d, "SELECT ol.quant| FROM orders o", idx).items.find((i) => i.adds)!.adds!.leads).toBe(false);
    for (const sql of ["SELECT SUM(o.total), quant| FROM orders o", "SELECT SUM(quant|) FROM orders o", "SELECT o.status, quant| FROM orders o GROUP BY o.status", "SELECT ROW_NUMBER() OVER (ORDER BY o.id), quant| FROM orders o",
      "SELECT o.id, quant| FROM orders o LIMIT 5", "SELECT o.id, quant| FROM orders o ORDER BY o.id OFFSET 5 ROWS", "SELECT c.id, (SELECT quant| FROM orders o WHERE o.customer_id = c.id) FROM customers c"]) expect(foreign(d, sql, idx), sql).toEqual([]);
    // To a parent the rows stay as they are: aggregates do not matter. Over a link table every join is named.
    expect(of("SELECT COUNT(*), MAX(full_n|) FROM orders o")).toContain("JOIN customers cus");
    const over = list(d, "SELECT\n  titl|\nFROM orders o", idx).items.find((i) => i.adds)!;
    expect(over.detail!.toLowerCase()).toContain("adds left join order_lines ol on o.id = ol.order_id left join products pro on ol.product_id = pro.id · several rows per order");
  });

  it("each key to the same table is a row, named by its column", () => {
    const two = schema(d, { customers: "id* full_name", orders: "id* billing_id payer_id? total" }, [["orders", "billing_id", "customers", "id"], ["orders", "payer_id", "customers", "id"]]);
    const rows = list(d, "SELECT full_n| FROM orders o", two).items.filter((i) => i.adds);
    expect(rows.map((i) => i.label.toLowerCase()).sort()).toEqual(["full_name — customers (billing_id)", "full_name — customers (payer_id)"]);
    expect(rows.every((i) => !i.adds!.leads)).toBe(true);
    expect(foreign(d, "SELECT full_n| FROM orders o", two).sort()).toEqual([`SELECT cus.full_name| FROM orders o ${JOIN(d)} customers cus ON o.billing_id = cus.id`, `SELECT cus.full_name| FROM orders o ${JOIN(d)} customers cus ON o.payer_id = cus.id`]);
    // The alias that reads as the column's role takes its key.
    expect(foreign(d, "SELECT p.full_n| FROM orders o", two)[0]).toBe(`SELECT p.full_name| FROM orders o ${JOIN(d)} customers p ON o.payer_id = p.id`);
  });

  it("a table that a CTE's name hides is written with its schema", () => {
    const name = `${SCHEMA[d]}.customers`.toLowerCase();
    // ClickHouse: the table keeps its own name beside its alias, and the CTE has it.
    if (d === "clickHouse") expect(of("WITH customers AS (SELECT 1 AS a) SELECT full_n| FROM orders o")).toBeUndefined();
    else expect(of("WITH customers AS (SELECT 1 AS a) SELECT full_n| FROM orders o")).toBe(`WITH customers AS (SELECT 1 AS a) SELECT cus.full_name| FROM orders o ${JOIN(d)} ${name} cus ON o.customer_id = cus.id`);
  });

  it("first in the list: after an alias, or the only such column from three letters on that begins no function", () => {
    const leads = (sql: string, i = idx) => list(d, sql, i).items.filter((x) => x.adds).map((x) => x.adds!.leads);
    expect(leads("SELECT c.fu|")).toEqual([true]);
    expect(leads("SELECT ful|")).toEqual([true]);
    expect(leads("SELECT fu|")).toEqual([false]);
    expect(leads("SELECT order_i|")).toEqual([false, false]); // two tables'
    const floors = schema(d, { lanes: "id* round_no" });
    expect(leads("SELECT rou|", floors)).toEqual([false]);
    expect(list(d, "SELECT rou|", floors).items[0].kind).toBe("func");
  });
});

describe.each(DIALECTS)("%s: without aliases wanted", (d) => {
  const off = { autoAlias: false };
  const idx = schema(d, { agents: "id* nickname total grade", orders: "id* agent_id total", dept: "id* dept_name", emp: "id* boss_id dept_id emp_title", "orders@old": "id* agent_id shelf" },
    [["orders", "agent_id", "agents", "id"], ["emp", "dept_id", "dept", "id"], ["emp", "boss_id", "emp", "id"], ["orders@old", "agent_id", "agents", "id"]], { "orders@old": "old" });
  const all = (sql: string) => foreign(d, sql, idx, off), low = (xs: string[]) => xs.map((x) => x.toLowerCase());

  it("a table goes by its own name, but for one the statement has already: then it has an alias", () => {
    expect(all("SELECT orders.id, nickn| FROM orders")).toEqual([`SELECT orders.id, agents.nickname| FROM orders ${JOIN(d)} agents ON orders.agent_id = agents.id`]);
    // `agents.total` is the outer query's, and would be the new table's.
    for (const sql of ["SELECT agents.id, (SELECT MAX(nickn|) FROM orders WHERE orders.total = agents.total) AS m FROM agents", "SELECT agents.id, (SELECT MAX(nickn|)) AS m FROM agents"]) {
      const rows = all(sql);
      if (d === "clickHouse") expect(rows, sql).toEqual([]); // the new table would answer to its own name beside the alias
      else expect(rows[0], sql).toMatch(/MAX\(agn\.nickname\|\).* agents agn/i);
    }
    expect(all("SELECT agents.id FROM orders agents WHERE 1 = (SELECT grad|)")[0] ?? "agents agn").toContain("agents agn");
  });

  it("no name twice in the tables added, nor one of another schema", () => {
    for (const sql of ["SELECT emp_ti| FROM dept", "SELECT dept_name, emp_ti| FROM dept", "SELECT shel| FROM orders", "SELECT gra| FROM old.orders"]) for (const row of low(all(sql))) {
      const names = [...row.matchAll(/(?:from|join) ((?:\w+\.)?(\w+))(?: (?!on |left |any |join )(\w+))?/g)].map((m) => m[3] ?? m[2]);
      expect(new Set(names).size, row).toBe(names.length);
    }
  });
});

describe.each(DIALECTS)("%s: a join that repeats rows", (d) => {
  const idx = schema(d, { orders: "id* total", order_lines: "id* order_id quantity" }, [["order_lines", "order_id", "orders", "id"]]);
  it("only where the query is the whole statement and nothing in it may count them", () => {
    for (const sql of ["SELECT id, quant| FROM orders", "SELECT UPPER(total), quant| FROM orders ORDER BY total", "WITH x AS (SELECT 1 AS a) SELECT id, quant| FROM orders", "SELECT COALESCE(total, 0), CASE WHEN (total > 1) THEN 1 END, quant| FROM orders WHERE id IN (1, 2) AND (total > 1 OR NOT (id = 2))"])
      expect(foreign(d, sql, idx).length, sql).toBe(1);
    for (const sql of [
      "SELECT total(total), quant| FROM orders", "SELECT json_group_array(id), quant| FROM orders", "SELECT my_own_thing(id), quant| FROM orders", "SELECT x.my_own_thing(id), quant| FROM orders", "SELECT id, quant| FROM orders ORDER BY median(total)",
      "SELECT COUNT(*) FROM (SELECT id, quant| FROM orders) s", "WITH c AS (SELECT id, quant| FROM orders) SELECT SUM(id) FROM c", "SELECT id, quant| FROM orders UNION ALL SELECT id, total FROM orders LIMIT 5", "SELECT id, total FROM orders UNION ALL SELECT id, quant| FROM orders", "(SELECT id, quant| FROM orders) LIMIT 5",
      "SELECT id FROM orders WHERE id IN (SELECT quant| FROM orders)", "INSERT INTO orders (id, total) SELECT id, quant| FROM orders", "CREATE VIEW v AS SELECT id, quant| FROM orders", "CREATE TABLE t AS SELECT id, quant| FROM orders", "WITH x AS (SELECT 1 AS a) INSERT INTO orders SELECT id, quant| FROM orders", "EXPLAIN SELECT id, quant| FROM orders",
      ...(d === "tsql" ? ["SELECT @n = @n + 1, quant| FROM orders"] : d === "mySql" ? ["SELECT @n := @n + 1, quant| FROM orders"] : []),
    ]) expect(foreign(d, sql, idx), sql).toEqual([]);
  });
  it("a foreign key on a column that is no primary key may point at several rows where the engine allows it", () => {
    const loose = schema(d, { towns: "id* code town_name", people: "id* town_code" }, [["people", "town_code", "towns", "code"]]);
    const row = list(d, "SELECT town_n| FROM people p", loose).items.find((i) => i.adds)!;
    expect(/several rows per/.test(row.detail!)).toBe(["mySql", "sqlite"].includes(d)); // ClickHouse: LEFT ANY JOIN takes one
  });
});

it("joins in parentheses, however deep, are read a fixed number of times", () => {
  const reads = (levels: number) => {
    const { text, offset } = at(`SELECT full_n| FROM ${"(".repeat(levels)}orders o${Array.from({ length: levels }, (_, i) => ` LEFT JOIN notes n${i} ON n${i}.id = o.id)`).join("")}`);
    const T = getStream(text, "pg").code, word = T.findIndex((t) => t.end === offset);
    const place = placeFor(text, T, word - 1, word, 0, text.length, "pg")!, count = countReads(T, "kind");
    expect(joinSides(T, place)).toHaveLength(levels + 1);
    return count.reads;
  };
  expect(reads(400) / reads(100)).toBeLessThan(6); // 4 is linear; 15.6 before
});

it("SQL Server: nothing that needs an outer join in the recursive part of a CTE, at any depth; the other engines take it", () => {
  const recursive = (d: Dialect, member: string) => {
    const tables: Tables = { customers: "id* full_name", orders: "id* customer_id" }, fks: Fk[] = [["orders", "customer_id", "customers", "id"]];
    return foreign(d, `WITH ${["pg", "mySql", "duckDb", "cockroachDb"].includes(d) ? "RECURSIVE " : ""}r AS (SELECT id, 'a' AS n FROM orders WHERE id = 1 UNION ALL ${member}) SELECT * FROM r`, schema(d, tables, fks));
  };
  const members = ["SELECT x.id, full_n| FROM orders x JOIN r ON x.id = r.id + 1", "SELECT x.id, 'b' FROM orders x JOIN r ON x.id = r.id + 1 WHERE EXISTS (SELECT full_n| FROM orders y WHERE y.id = x.id)", "SELECT x.id, n FROM (SELECT o.id, full_n| FROM orders o) x, r WHERE x.id = r.id + 1"];
  for (const m of members) expect(recursive("tsql", m), m).toEqual([]);
  for (const d of ["pg", "oracle", "sqlite", "duckDb", "cockroachDb", "mySql"] as const) expect(recursive(d, members[0]).length, d).toBe(1);
  // A CTE that does not read itself is as ever.
  expect(foreign("tsql", "WITH r AS (SELECT id, full_n| FROM orders UNION ALL SELECT id, 'b' FROM orders) SELECT * FROM r", schema("tsql", { customers: "id* full_name", orders: "id* customer_id" }, [["orders", "customer_id", "customers", "id"]]))).toHaveLength(1);
  expect(foreign("tsql", "WITH q AS (SELECT o.id, full_n| FROM orders o) SELECT * FROM q", schema("tsql", SHOP, FKS))).toHaveLength(1);
});

it("SQL Server: a member of a CTE reads it where its FROM takes a table, in parentheses and behind a comma too, and nowhere else", () => {
  const idx = schema("tsql", { agents: "id* nickname", customers: "id* email", orders: "id* agent_id? customer_id total", tags: "id* label" }, [["orders", "agent_id", "agents", "id"], ["orders", "customer_id", "customers", "id"]]);
  const first = "SELECT id, 1 AS n FROM orders WHERE id = 1";
  const cte = (member: string, name = "r") => foreign("tsql", `WITH ${name} AS (${first} UNION ALL ${member}) SELECT id FROM ${name}`, idx);
  for (const from of [
    "orders x JOIN (r JOIN tags g ON g.id = r.id) ON x.id = r.id + 1", "orders x JOIN ((tags g JOIN r ON g.id = r.id) JOIN tags h ON h.id = g.id) ON x.id = r.id + 1", "orders x JOIN (tags g CROSS JOIN r) ON x.id = r.id + 1", "tags g, r, orders x", "tags g CROSS JOIN r, orders x", "tags g JOIN r ON g.id IN (r.id, 1), orders x",
    "orders x JOIN [R] q ON x.id = q.id + 1", "orders x JOIN\n -- the CTE\n r ON x.id = r.id", "orders FOR SYSTEM_TIME AS OF '2020-01-01' x, r", "orders x JOIN dbo.tags g ON g.id = x.id JOIN r ON x.id = r.id", "orders x WITH (NOLOCK) JOIN r WITH (NOLOCK) ON x.id = r.id", "tags g JOIN orders x ON g.id = ALL (SELECT 1) JOIN r ON r.id = x.id",
    "orders x WHERE EXISTS (SELECT 1 FROM (r JOIN tags g ON g.id = r.id) WHERE r.id = x.id)", "orders x WHERE x.id IN (SELECT r.id FROM r)", "orders x CROSS APPLY (SELECT r.id AS i FROM tags, r) a",
  ]) expect(cte(`SELECT x.id, nickn| FROM ${from}`), from).toEqual([]);
  // Not the CTE: a column, an alias, a table with its schema called like it; the first member; a CTE that reads another.
  for (const sql of [
    "WITH total AS (SELECT id, total, emai| FROM orders) SELECT * FROM total", "WITH total AS (SELECT o.id, total, emai| FROM orders o WHERE o.id IN (1, total) UNION ALL SELECT id, total, 'x' FROM orders) SELECT * FROM total", "WITH r AS (SELECT r.id, emai| FROM orders r) SELECT * FROM r", "WITH orders AS (SELECT id, emai| FROM dbo.orders) SELECT * FROM orders",
    "WITH r AS (SELECT o.id, emai| FROM orders o WHERE o.id = 1 UNION ALL SELECT x.id, 'b' FROM orders x JOIN r ON x.id = r.id + 1) SELECT * FROM r", "WITH r AS (SELECT id FROM orders), q AS (SELECT o.id, emai| FROM orders o JOIN r ON r.id = o.id) SELECT * FROM q",
  ]) expect(foreign("tsql", sql, idx).length, sql).toBe(1);
});

it("Oracle: a `/` alone on its line ends the statement", () => {
  const idx = schema("oracle", SHOP, FKS), of = (sql: string) => foreign("oracle", sql, idx).map((x) => x.toLowerCase());
  expect(of("SELECT full_n| FROM orders o\n/")).toEqual(["select cus.full_name| from orders o left join customers cus on o.customer_id = cus.id\n/"]);
  expect(of("SELECT full_n| FROM orders o WHERE o.id = 1\n  /  \nSELECT 1 FROM notes\n/\n")).toEqual(["select cus.full_name| from orders o left join customers cus on o.customer_id = cus.id where o.id = 1\n  /  \nselect 1 from notes\n/\n"]);
  expect(of("SELECT id, quant| FROM orders\n/")).toHaveLength(1);
  expect(of("SELECT full_n|\n/\nSELECT 1 FROM notes\n/")).toEqual(["select cus.full_name| from customers cus\n/\nselect 1 from notes\n/"]);
  expect(of("SELECT o.total / 2, full_n| FROM orders o WHERE o.total /\n 2 > 1")).toHaveLength(1);
});

it("rows that repeat: not where a clause, a function's RETURN or DuckDB's SUMMARIZE takes them, but beside functions of one row and types", () => {
  const tables: Tables = { orders: "id* total name made_on", order_lines: "id* order_id quantity" }, fks: Fk[] = [["order_lines", "order_id", "orders", "id"]];
  const rows = (d: Dialect, sql: string) => foreign(d, sql, schema(d, tables, fks));
  for (const [d, sql] of [
    ["oracle", "SELECT id, quant| FROM orders START WITH id = 1 CONNECT BY PRIOR id = total"], ["oracle", "SELECT id, quant| FROM orders CONNECT BY PRIOR id = total"], ["oracle", "SELECT id, quant| FROM orders WHERE id > 1 CONNECT BY PRIOR id = total"],
    ["tsql", "CREATE FUNCTION dbo.f() RETURNS TABLE AS RETURN SELECT id, quant| FROM orders"], ["tsql", "CREATE FUNCTION dbo.f() RETURNS TABLE AS RETURN\nSELECT id, quant| FROM orders"], ["tsql", "CREATE FUNCTION dbo.f() RETURNS TABLE AS RETURN (SELECT id, quant| FROM orders)"], ["tsql", "CREATE VIEW v AS\nSELECT id, quant| FROM orders"], ["tsql", "DECLARE c CURSOR FOR\nSELECT id, quant| FROM orders"],
    ["duckDb", "SUMMARIZE SELECT id, quant| FROM orders"], ["duckDb", "SELECT id, quant| FROM orders USING SAMPLE 2"], ["clickHouse", "SELECT id, quant| FROM orders LIMIT 1 BY total"], ["clickHouse", "SELECT id, quant| FROM orders SETTINGS limit = 2"], ["mySql", "SELECT id, quant| FROM orders HAVING id > 1"], ["pg", "SELECT id, quant| FROM orders WHERE id > 1 FETCH FIRST 2 ROWS ONLY"], ["pg", "COPY (SELECT id, quant| FROM orders) TO STDOUT"],
  ] as const) expect(rows(d, sql), `${d} ${sql}`).toEqual([]);
  for (const [d, sql] of [["tsql", "SET NOCOUNT ON\nSELECT id, quant| FROM orders"], ["tsql", "DECLARE @x int = 1\nSELECT id, quant| FROM orders WHERE id = @x OPTION (RECOMPILE)"], ["tsql", "SELECT 1\nGO\nSELECT id, quant| FROM orders"], ["pg", "SELECT 1; SELECT id, quant| FROM orders WHERE id > 1 ORDER BY id"], ["oracle", "SELECT 1 FROM DUAL\n/\nSELECT id, quant| FROM orders"]] as const)
    expect(rows(d, sql).length, `${d} ${sql}`).toBe(1);
  for (const d of DIALECTS) expect(rows(d, `SELECT id, ${FUNCTIONS[d]}, quant| FROM orders`).length, d).toBe(1);
});

it("ClickHouse: no second join, which calls the query's columns otherwise; nor another row's key for one row's", () => {
  const idx = schema("clickHouse", SHOP, FKS);
  for (const sql of ["SELECT id, full_n| FROM orders LEFT JOIN notes ON orders.id = notes.id", "SELECT o.total FROM (SELECT o.total, full_n| FROM orders o INNER JOIN notes n ON o.id = n.id) q", "SELECT full_n| FROM notes n, orders o"]) expect(foreign("clickHouse", sql, idx), sql).toEqual([]);
  expect(foreign("clickHouse", "SELECT full_n| FROM orders o", idx)).toEqual(["SELECT cus.full_name| FROM orders o LEFT ANY JOIN customers cus ON o.customer_id = cus.id"]);
});

it("what reads a query may call its columns by their text: an expression without a name is left as it is there", () => {
  const idx = schema("duckDb", { customers: "id* full_name total", orders: "id* customer_id total" }, [["orders", "customer_id", "customers", "id"]]);
  expect(foreign("duckDb", "SELECT total * 2, full_n| FROM orders", idx)).toHaveLength(1);
  expect(foreign("duckDb", "SELECT \"(total * 2)\" FROM (SELECT total * 2, full_n| FROM orders) q", idx)).toEqual([]);
  expect(foreign("duckDb", "SELECT x, id FROM (SELECT total * 2 AS x, id, full_n| FROM orders) q", idx)).toHaveLength(1);
});

describe.each(DIALECTS)("%s: only a query that is understood has its names told apart", (d) => {
  const idx = schema(d, { customers: "id* full_name status region total made_on", orders: "id* customer_id order_no total status made_on", tags: "id* label" }, [["orders", "customer_id", "customers", "id"]]);
  const of = (sql: string) => foreign(d, sql, idx)[0];
  const added = ` ${JOIN(d)} customers cus ON orders.customer_id = cus.id`;

  it("by the forms it reads", () => {
    for (const [sql, out] of [
      ["SELECT DISTINCT id, full_n| FROM orders", `SELECT DISTINCT orders.id, cus.full_name| FROM orders${added}`],
      ["SELECT CASE WHEN total IS NULL THEN 0 ELSE -total END, full_n| FROM orders", `SELECT CASE WHEN orders.total IS NULL THEN 0 ELSE -orders.total END, cus.full_name| FROM orders${added}`],
      ["SELECT full_n| FROM orders WHERE total IN (1, 2) AND NOT id BETWEEN 3 AND status OR COALESCE(total, 0) > 1", `SELECT cus.full_name| FROM orders${added} WHERE orders.total IN (1, 2) AND NOT orders.id BETWEEN 3 AND orders.status OR COALESCE(orders.total, 0) > 1`],
      ["SELECT COUNT(DISTINCT total), MAX(full_n|) FROM orders GROUP BY status ORDER BY status DESC", `SELECT COUNT(DISTINCT orders.total), MAX(cus.full_name|) FROM orders${added} GROUP BY orders.status ORDER BY orders.status DESC`],
      ["SELECT CAST(total AS INTEGER) AS n, full_n| FROM orders ORDER BY n", `SELECT CAST(orders.total AS INTEGER) AS n, cus.full_name| FROM orders${added} ORDER BY n`],
      ["SELECT ROW_NUMBER() OVER (PARTITION BY status ORDER BY id DESC) AS n, full_n| FROM orders", `SELECT ROW_NUMBER() OVER (PARTITION BY orders.status ORDER BY orders.id DESC) AS n, cus.full_name| FROM orders${added}`],
    ]) expect(of(sql).toLowerCase(), sql).toBe(out.toLowerCase());
  });

  it("no other form, as long as one of its words is a column of the new table; else the row stays", () => {
    const n = "quartz"; // no column of customers
    for (const [sql, clean] of [
      ["SELECT id, (SELECT MAX(label) AS total FROM tags HAVING MAX(label) > 1 ORDER BY total), full_n| FROM orders", false], ["SELECT o.id, (SELECT label AS total FROM tags t ORDER BY total), full_n| FROM orders o", false],
      ["SELECT full_n| FROM orders o WHERE o.id IN (SELECT id FROM tags)", false], ["SELECT order_no AS total, full_n| FROM orders ORDER BY total + 1", false], ["SELECT order_no total, full_n| FROM orders WHERE order_no > 1 ORDER BY ABS(total)", false],
      ["SELECT EXTRACT(YEAR FROM made_on), full_n| FROM orders", false], ["SELECT EXTRACT(YEAR FROM order_no), full_n| FROM orders", true], ["SELECT TRIM(status FROM order_no), full_n| FROM orders", false], ["SELECT SUM(order_no) OVER (ORDER BY id ROWS UNBOUNDED PRECEDING), full_n| FROM orders", false],
      ["SELECT something total, full_n| FROM orders", false], [`SELECT something ${n}, full_n| FROM orders`, true], ["SELECT full_n| FROM orders o(id, total)", false], ["SELECT CONVERT(order_no USING total), full_n| FROM orders", d === "mySql"],
      ["SELECT total.x, full_n| FROM orders", false], ["SELECT full_n| FROM orders GROUP BY total WITH ROLLUP HAVING status > 1", false], ["SELECT full_n| FROM orders WHERE order_no > 1 SOMETHING total", false],
    ] as const) {
      const row = of(sql);
      if (clean) expect(row, sql).toContain("customers"); else expect(row, sql).toBeUndefined();
    }
    for (const sql of ["SELECT order_no AS total, full_n| FROM orders ORDER BY total, order_no", "SELECT order_no AS total, full_n| FROM orders ORDER BY total DESC"]) expect(of(sql), sql).toContain(sql.slice(sql.indexOf("ORDER BY")));
    // The new column's own name: two of the result's columns would have it.
    expect(of("SELECT order_no AS full_name, full_n| FROM orders ORDER BY full_name")).toBeUndefined();
  });

  it("a column of the query whose name holds the word stands above every guess", () => {
    const orders = schema(d, { customers: "id* status", orders: "id* customer_id order_status", order_lines: "id* order_id line_total", totals: "id* total" }, [["orders", "customer_id", "customers", "id"], ["order_lines", "order_id", "orders", "id"]]);
    for (const sql of ["SELECT stat| FROM orders", "SELECT status| FROM orders o", "SELECT UPPER(statu|) FROM orders"]) {
      const { items } = list(d, sql, orders), rows = items.filter((i) => i.adds);
      expect([rows.length, rows[0].adds!.leads], sql).toEqual([1, false]);
      expect(items.findIndex((i) => i.kind === "column" && !i.adds), sql).toBeLessThan(items.indexOf(rows[0]));
    }
  });
});

it("a column that only the sidecar knows of the query's tables is above a guess too", () => {
  const idx = schema("pg", SHOP, FKS), { text, offset } = at("SELECT full| FROM orders o");
  const rows = (label: string) => {
    const result = complete({ text, offset, dialect: "pg", schema: idx });
    const tier2 = [{ label, kind: "column" as const, detail: "text", isSnippet: false }];
    const { rows } = mergeTiers({ text, offset, result, range: wordRange(text, offset, "pg", result.context), tier2, schema: idx, keywordText: (l) => l });
    return [...rows.values()].find((r) => r.adds)!;
  };
  expect(rows("is_full")).toMatchObject({ adds: { leads: false }, sortText: expect.stringMatching(/^:/) });
  expect(rows("weight")).toMatchObject({ adds: { leads: true } }); // another word's answer
});

it("each engine's own forms: read, or no row", () => {
  const of = (d: Dialect, sql: string) => foreign(d, sql, schema(d, { customers: "id* full_name total status made_on", orders: "id* customer_id order_no total status made_on agent_id?", agents: "id* nickname total" }, [["orders", "customer_id", "customers", "id"], ["orders", "agent_id", "agents", "id"]]))[0];
  const added = (d: Dialect) => ` ${JOIN(d)} customers cus ON orders.customer_id = cus.id`;
  for (const [d, sql, out] of [
    ["tsql", "SELECT TOP (5) id, full_n| FROM orders ORDER BY id", "SELECT TOP (5) orders.id, cus.full_name| FROM orders~ ORDER BY orders.id"],
    ["tsql", "SELECT DISTINCT TOP 5 PERCENT WITH TIES total, full_n| FROM orders ORDER BY total", "SELECT DISTINCT TOP 5 PERCENT WITH TIES orders.total, cus.full_name| FROM orders~ ORDER BY orders.total"],
    ["tsql", "SELECT TOP 5 *, full_n| FROM orders", "SELECT TOP 5 orders.*, cus.full_name| FROM orders~"],
    ["tsql", "SELECT DATEDIFF(day, made_on, 1), CONVERT(varchar(10), total), x = status, full_n| FROM orders", "SELECT DATEDIFF(day, orders.made_on, 1), CONVERT(varchar(10), orders.total), x = orders.status, cus.full_name| FROM orders~"],
    ["pg", "SELECT DISTINCT ON (status, order_no) id, total::int, full_n| FROM orders ORDER BY status", "SELECT DISTINCT ON (orders.status, order_no) orders.id, orders.total::int, cus.full_name| FROM orders~ ORDER BY orders.status"],
    ["pg", "SELECT id, full_n| FROM orders UNION ALL SELECT id + 1, NULL FROM orders ORDER BY id", "SELECT orders.id, cus.full_name| FROM orders~ UNION ALL SELECT id + 1, NULL FROM orders ORDER BY id"],
    ["duckDb", "SELECT * EXCLUDE (total), full_n| FROM orders", "SELECT orders.* EXCLUDE (total), cus.full_name| FROM orders~"],
    ["mySql", "SELECT TIMESTAMPDIFF(MONTH, made_on, 1), made_on + INTERVAL 1 DAY, full_n| FROM orders", "SELECT TIMESTAMPDIFF(MONTH, orders.made_on, 1), orders.made_on + INTERVAL 1 DAY, cus.full_name| FROM orders~"],
    ["mySql", "SELECT CONVERT(total, CHAR(10)), CONVERT(status USING utf8mb4), CONVERT(total, date), full_n| FROM orders", "SELECT CONVERT(orders.total, CHAR(10)), CONVERT(orders.status USING utf8mb4), CONVERT(orders.total, date), cus.full_name| FROM orders~"],
    ["pg", "SELECT id, full_n| FROM orders WHERE total IS DISTINCT FROM status", "SELECT orders.id, cus.full_name| FROM orders~ WHERE orders.total IS DISTINCT FROM orders.status"],
  ] as const) expect(of(d, sql), sql).toBe(out.replace("~", added(d)));
  for (const [d, sql] of [
    ["mySql", "SELECT SQL_NO_CACHE id, full_n| FROM orders"], ["mySql", "SELECT SQL_NO_CACHE *, full_n| FROM orders"], ["mySql", "SELECT BINARY status, full_n| FROM orders"], ["mySql", "SELECT made_on + INTERVAL total DAY, full_n| FROM orders"], ["mySql", "SELECT GROUP_CONCAT(status ORDER BY total SEPARATOR ','), full_n| FROM orders"],
    ["mySql", "SELECT id, full_n| FROM orders USE INDEX FOR JOIN (total)"], ["mySql", "INSERT INTO agents (id) SELECT full_n| FROM orders ON DUPLICATE KEY UPDATE total = total + 1"],
    ["pg", "SELECT nickn| FROM orders FOR UPDATE"], ["pg", "SELECT full_n| FROM orders FOR SHARE OF orders"], ["oracle", "SELECT id, full_n| FROM orders FOR UPDATE OF total"], ["oracle", "SELECT full_n| FROM orders FOR UPDATE NOWAIT"], ["mySql", "SELECT full_n| FROM orders FOR UPDATE"], ["mySql", "SELECT full_n| FROM orders LOCK IN SHARE MODE"], ["pg", "SELECT ctid, full_n| FROM orders"], ["pg", "SELECT total AT TIME ZONE 'UTC', full_n| FROM orders"], ["pg", "SELECT ARRAY[total], full_n| FROM orders"], ["pg", "SELECT total::int, full_n| FROM orders ORDER BY total"],
    ["pg", "SELECT f(total => id), full_n| FROM orders"], ["pg", "SELECT order_no, full_n| FROM orders o(order_no)"], ["duckDb", "SELECT n, full_n| FROM orders AS o(n)"], ["pg", "SELECT SUM(id) FILTER (WHERE total > 1), full_n| FROM orders"],
    ["tsql", "SELECT NEXT VALUE FOR total, full_n| FROM orders"], ["tsql", "SELECT full_n|, NEXT VALUE FOR s FROM orders"], ["tsql", "SELECT full_n|, NEXT VALUE FOR s"], ["tsql", "SELECT order_no, full_n| FROM orders FOR XML AUTO"], ["tsql", "SELECT order_no, full_n| FROM orders FOR JSON PATH"],
    ["oracle", "SELECT rowid, full_n| FROM orders"], ["oracle", "SELECT full_n| FROM orders WHERE customer_id = order_no(+)"], ["oracle", "SELECT PRIOR total, full_n| FROM orders START WITH id = 1 CONNECT BY PRIOR id = total"], ["oracle", "SELECT MAX(total) KEEP (DENSE_RANK LAST ORDER BY id), full_n| FROM orders"],
    ["sqlite", "SELECT rowid, full_n| FROM orders"], ["sqlite", "SELECT id, full_n| FROM orders UNION ALL SELECT id + 1, NULL FROM orders ORDER BY id"], ["sqlite", "SELECT \"total\" 'id', full_n| FROM orders ORDER BY id"], ["duckDb", "SELECT rowid, full_n| FROM orders"], ["duckDb", "SELECT * REPLACE (total + 1 AS total), full_n| FROM orders"], ["duckDb", "SELECT COLUMNS('t.*'), full_n| FROM orders"], ["duckDb", "SELECT COLUMNS(*), full_n| FROM orders"],
    ["duckDb", "SELECT list_transform([1], total -> total + 1), full_n| FROM orders"], ["duckDb", "SELECT [total for total in [1, 2]], full_n| FROM orders"], ["duckDb", "SELECT {'a': total}, full_n| FROM orders"], ["duckDb", "SELECT order_no, full_n| FROM orders NATURAL JOIN agents"],
    ["clickHouse", "SELECT arrayMap(total -> total + 1, [1]), full_n| FROM orders"], ["clickHouse", "SELECT quantile(0.5)(total), full_n| FROM orders"], ["clickHouse", "SELECT dictGet(total, 'a', 1), full_n| FROM orders"], ["clickHouse", "WITH 5 AS total SELECT total, full_n| FROM orders"], ["clickHouse", "SELECT total AS id, id + 1, full_n| FROM orders"],
    ["clickHouse", "SELECT id, full_n| FROM orders LIMIT 1 BY total"], ["clickHouse", "SELECT _part, full_n| FROM orders"], ["cockroachDb", "SELECT id, full_n| FROM orders@primary"],
  ] as const) expect(of(d, sql), `${d} ${sql}`).toBeUndefined();
});

it("a name that is a column of the query's own and stands before a dot is no alias of the new table", () => {
  const idx = schema("duckDb", { customers: "id* full_name", orders: "id* customer_id cus" }, [["orders", "customer_id", "customers", "id"]]);
  expect(foreign("duckDb", "SELECT cus.x, full_n| FROM orders", idx)[0]).toMatch(/^SELECT cus\.x, (?!cus\.)\w+\.full_name\| FROM orders LEFT JOIN customers (?!cus )/);
});

it("what follows the query's last table or column: its end, or no place", () => {
  const of = (d: Dialect, sql: string) => foreign(d, sql, schema(d, SHOP, FKS))[0];
  const from = " FROM customers cus", join = ` LEFT JOIN customers cus ON o.customer_id = cus.id`;
  for (const [d, tail] of [["pg", "RETURNING id"], ["sqlite", "RETURNING id"], ["duckDb", "RETURNING id"], ["cockroachDb", "RETURNING id"], ["pg", "ON CONFLICT (id) DO UPDATE SET remark = 1"], ["sqlite", "ON CONFLICT DO NOTHING"], ["mySql", "ON DUPLICATE KEY UPDATE remark = 1"]] as const) {
    expect(of(d, `INSERT INTO notes (remark) SELECT full_n| ${tail}`), `${d} ${tail}`).toBe(`INSERT INTO notes (remark) SELECT cus.full_name|${from} ${tail}`);
    const join = ` ${JOIN(d)} customers cus ON o.customer_id = cus.id`;
    expect(of(d, `INSERT INTO notes (remark) SELECT full_n| FROM orders o ${tail}`), `${d} ${tail}`).toBe(`INSERT INTO notes (remark) SELECT cus.full_name| FROM orders o${join} ${tail}`);
  }
  for (const [d, head, tail] of [["pg", "CREATE TABLE x AS", "WITH NO DATA"], ["pg", "CREATE MATERIALIZED VIEW x AS", "WITH DATA"], ["oracle", "CREATE VIEW x AS", "WITH READ ONLY"], ["cockroachDb", "CREATE TABLE x AS", "WITH NO DATA"]] as const)
    expect(of(d, `${head} SELECT full_n| FROM orders o ${tail}`)!.toUpperCase(), `${d} ${tail}`).toBe(`${head} SELECT cus.full_name| FROM orders o${join} ${tail}`.toUpperCase());
  expect(of("cockroachDb", "SELECT full_n| FROM orders o AS OF SYSTEM TIME '-10s'")).toBe(`SELECT cus.full_name| FROM orders o${join} AS OF SYSTEM TIME '-10s'`);
  // A clause that takes no outer join, or no second table, or code in a comment: no row, whatever its words are.
  for (const [d, sql] of [
    ["mySql", "SELECT full_n| FROM orders o LOCK IN SHARE MODE"], ["pg", "SELECT full_n| FROM orders o FOR NO KEY UPDATE"], ["tsql", "CREATE VIEW x AS SELECT full_n| FROM orders o WITH CHECK OPTION"], ["mySql", "CREATE VIEW x AS SELECT full_n| FROM orders o WITH CASCADED CHECK OPTION"], ["pg", "CREATE VIEW x AS SELECT full_n| FROM orders o WITH LOCAL CHECK OPTION"],
    ["tsql", "CREATE VIEW x WITH SCHEMABINDING AS SELECT full_n| FROM dbo.orders o"], ["tsql", "CREATE VIEW x WITH SCHEMABINDING AS SELECT full_n|"],
    ["mySql", "SELECT full_n| FROM orders o /*! WHERE o.id > 10 */"], ["mySql", "SELECT /*!80000 o.id, */ full_n| FROM orders o"], ["mySql", "SELECT full_n| FROM orders o /*M! WHERE o.id > 10 */"], ["mySql", "SELECT full_n| /*T! FROM orders o */"],
  ] as const) expect(foreign(d, sql, schema(d, SHOP, FKS)), `${d} ${sql}`).toEqual([]);
  expect(of("mySql", "SELECT full_n| FROM orders o /* no code */ -- nor this")).toContain(join);
  // A word nobody here knows, a star's own list, a clause between a table and its alias: no place.
  for (const [d, sql] of [
    ["mySql", "SELECT full_n| FROM orders o USE INDEX FOR ORDER BY (a)"], ["mySql", "SELECT full_n| FROM orders PARTITION (p0) o"], ["mySql", "SELECT full_n| PROCEDURE ANALYSE()"], ["clickHouse", "SELECT full_n| FROM orders o SAMPLE 1/10 OFFSET 1/2"],
    ["pg", "SELECT full_n| FROM orders o SOMETHING ELSE"], ["pg", "SELECT full_n| email nm FROM orders o"], ["duckDb", "SELECT * EXCLUDE (stat|)"], ["duckDb", "SELECT * EXCLUDE (stat|) FROM orders o"], ["duckDb", "SELECT * RENAME (full_n| AS x) FROM orders o"],
    ["duckDb", "SELECT COLUMNS(full_n|) FROM orders o"], ["clickHouse", "SELECT * EXCEPT (full_n|) FROM orders o"], ["pg", "SELECT full_n|(1)"], ["pg", "SELECT c.full_n|.x"],
    ["tsql", "SELECT full_n|\nsp_who2"], ["tsql", "SELECT full_n|\nretry: PRINT 'x'"], ["tsql", "SELECT full_n|\nENABLE TRIGGER a ON b"], ["tsql", "SELECT full_n| FROM orders o\nDISABLE TRIGGER a ON b"], ["tsql", "SELECT full_n| FROM orders\nsp_who"],
  ] as const) expect(foreign(d, sql, schema(d, SHOP, FKS)), sql).toEqual([]);
});

it("a wide schema of varied names: a bounded number of them is looked at, the shortest first", async () => {
  const W = ["order", "customer", "invoice", "payment", "stock", "ticket", "route", "price", "vendor", "asset"], S = ["id", "no", "date", "code", "name", "type", "status", "amount", "qty", "ref", "from", "to"];
  const tables: Tables = {};
  for (let i = 0; i < 10_000; i++) tables[`${W[i % 10]}_${W[Math.floor(i / 10) % 10]}_${i}`] = `id* ${Array.from({ length: 13 }, (_, k) => `or_${W[(i + k) % 10]}_${S[(Math.floor(i / 10) + k) % 12]}${(Math.floor(i / 120) + k) % 20}`).join(" ")}`;
  const idx = schema("pg", tables);
  await warmColumns(idx);
  for (const sql of ["SELECT or|", "SELECT id, or|", "SELECT o.or|"]) {
    foreign("pg", sql, idx);
    const ms = Array.from({ length: 21 }, (_, i) => { const t = performance.now(); list("pg", `${sql}${" ".repeat(i)}`, idx); return performance.now() - t; }).sort((a, b) => a - b);
    expect(ms[10], sql).toBeLessThan(25); // 24,000 candidates were ranked before: 47 ms (review 2026-12-16)
  }
}, 30_000);

describe("the column index", () => {
  it("finds names by their first letters, the shortest first, with every table", () => {
    const c = columnIndex(schema("pg", SHOP, FKS))!;
    expect(c.starting("st", 10).map((n) => [n.name, n.tables.length])).toEqual([["status", 10]]);
    expect(c.starting("or", 10).map((n) => n.name)).toEqual(["order_id", "order_no"]);
    expect(c.starting("zz", 10)).toEqual([]);
    expect(c.readAs("l").map((t) => t.obj.name)).toEqual(["order_lines"]);
    expect(c.readAs("c").map((t) => t.obj.name)).toEqual(["customers", "carts"]);
  });
  it("whose name a column carries", () => {
    const o = (name: string): SnapObject => ({ id: 1, schema: "s", name, kind: "table" });
    expect([ownWord(o("orders"), "order_no"), ownWord(o("tblCustomer"), "CustomerName"), ownWord(o("order_statuses"), "status_code"), ownWord(o("orders"), "customer_id"), ownWord(o("orders"), "orders")]).toEqual([true, true, true, false, false]);
  });
  it("of a large schema is worked out in slices, never by a keystroke", async () => {
    const { snapshot } = largeSchema("pg"), idx = buildSchemaIndex(snapshot, "pg", []);
    expect(columnIndex(idx)).toBeUndefined();
    expect(foreign("pg", "SELECT table0002|", idx)).toEqual([]);
    await warmColumns(idx);
    expect(foreign("pg", "SELECT table0002|", idx)[0]).toBe('SELECT tab."Table0002Id"| FROM "Table0001" tab');
    // Every table has a Col10: those the statement or the user's habits speak for, if any.
    expect(foreign("pg", "SELECT col10|", idx)).toEqual([]);
    expect(foreign("pg", 'SELECT "Table0002Id", col10|', idx)).toEqual(['SELECT "Table0002Id", tab."Col10"| FROM "Table0001" tab']);
    expect(foreign("pg", "SELECT col10|", idx, { usage: new Map([["table0007", 2]]) })).toEqual(['SELECT tab."Col10"| FROM "Table0007" tab']);
    const t0 = performance.now();
    for (let i = 0; i < 20; i++) foreign("pg", `SELECT co|${" ".repeat(i)}`, idx);
    expect((performance.now() - t0) / 20).toBeLessThan(50);
  });
});

describe("a schema sent by name", () => {
  function byName(tables: Tables, fks: Fk[] = []) {
    const idx = schema("pg", tables, fks), full = new Map(idx.objects.map((o) => [o, o.columns!]));
    for (const o of idx.objects) { o.detailCount = o.columns!.length; o.columns = undefined; }
    idx.details = { want: () => {}, error: () => undefined, load: async () => undefined };
    const asked: ColumnQuery[] = [];
    let answers = true;
    idx.searchColumns = (q) => {
      asked.push(q);
      if (!answers) return undefined;
      return [...full].flatMap(([obj, columns]): ColumnHit[] => columns.filter((c) => c.name.startsWith(q.prefix) && (!q.ids || q.ids.includes(obj.id)))
        .map((column) => ({ obj, column, tables: 1, having: columns.filter((c) => q.having?.includes(c.name)).length })));
    };
    return { idx, asked, silent: () => { answers = false; } };
  }
  it("the sidecar answers for the columns that were not sent", () => {
    const { idx, asked } = byName(SHOP, FKS);
    expect(foreign("pg", "SELECT full_n|", idx)[0]).toBe("SELECT cus.full_name| FROM customers cus");
    expect(foreign("pg", "SELECT c.email, c.fu|", idx)[0]).toBe("SELECT c.email, c.full_name| FROM customers c");
    // Whether the key may be NULL is not known until orders is read: no row of it may go.
    expect(foreign("pg", "SELECT full_n| FROM orders o", idx)[0]).toBe("SELECT cus.full_name| FROM orders o LEFT JOIN customers cus ON o.customer_id = cus.id");
    expect(asked.map((q) => (q.ids ? { ...q, ids: [...q.ids].sort() } : q))).toEqual([{ prefix: "full_n" }, { prefix: "fu", alias: "c", having: ["email"] }, { prefix: "full_n", ids: [1, 3, 4] }]);
  });
  it("a join's row waits for the names it could confuse: the sidecar says the table has none, or its columns are read", () => {
    const { idx, asked } = byName(SHOP, FKS);
    const wanted: string[] = [];
    idx.details!.want = (os) => { for (const o of os) if (!o.columns) wanted.push(o.name); };
    expect(foreign("pg", "SELECT order_no, full_n| FROM orders o", idx)[0]).toContain("JOIN customers cus");
    expect(asked.at(-1)).toMatchObject({ having: ["order_no"] });
    expect(foreign("pg", "SELECT id, full_n| FROM orders o", idx)).toEqual([]);
    expect(wanted).toContain("customers");
  });
  it("a name longer than any stored one asks nothing of the sidecar and refuses nothing", () => {
    const { idx, asked } = byName(SHOP, FKS);
    const long = "x".repeat(300);
    expect(foreign("pg", `SELECT "${long}", full_n|`, idx)[0]).toContain("FROM customers cus");
    expect(asked.at(-1)).toEqual({ prefix: "full_n" });
    expect(foreign("pg", `SELECT ${long}|`, idx)).toEqual([]);
    expect(asked).toHaveLength(1);
  });
  it("until it does, the list says more may come, and the keystroke does not wait", () => {
    const { idx, silent } = byName(SHOP, FKS);
    silent();
    const { text, offset } = at("SELECT full_n|");
    const result = complete({ text, offset, dialect: "pg", schema: idx });
    expect([result.searching, result.items.filter((i) => i.adds)]).toEqual([true, []]);
    // The tables read so far answer meanwhile.
    Object.assign(idx.objects[0], { columns: schema("pg", SHOP).objects[0].columns });
    expect(foreign("pg", "SELECT full_n|", idx)).toEqual(["SELECT cus.full_name| FROM customers cus"]);
  });
});
