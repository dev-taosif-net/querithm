// Column-first completion (completion Phase 2 slice 4): a column of a table the statement does not read yet, on every
// engine, with the FROM or JOIN it adds. Each case is the whole text after accepting the row, the cursor at `|`.
import { describe, expect, it } from "vitest";
import type { Dialect, SnapFk, SnapObject } from "../../../ipc/contract";
import { columnIndex, ownWord, warmColumns } from "../columnIndex";
import { complete } from "../complete";
import { buildSchemaIndex } from "../schemaIndex";
import type { ColumnHit, ColumnQuery, CompletionRequest, SchemaIndex, Tier1Item } from "../types";
import { at } from "./fixture";
import { largeSchema } from "./fixtures/largeSchema";

const DIALECTS: Dialect[] = ["tsql", "pg", "mySql", "oracle", "sqlite", "duckDb", "clickHouse", "cockroachDb"];
const SCHEMA: Record<Dialect, string> = { tsql: "dbo", pg: "public", mySql: "shop", oracle: "APP", sqlite: "main", duckDb: "main", clickHouse: "shop", cockroachDb: "public" };

type Tables = Record<string, string>;
type Fk = [child: string, column: string, parent: string, refs: string];
function schema(d: Dialect, tables: Tables, fks: Fk[] = [], schemas: Record<string, string> = {}): SchemaIndex {
  const N = (s: string) => (d === "oracle" ? s.toUpperCase() : s);
  const names = Object.keys(tables), id = (t: string) => names.indexOf(t) + 1;
  const objects: SnapObject[] = names.map((name) => ({
    id: id(name), schema: N(schemas[name] ?? SCHEMA[d]), name: N(name.split("@")[0]), kind: "table" as const,
    columns: tables[name].split(" ").map((c, i) => ({ name: N(c.replace("*", "").replace("~", " ")), type: "bigint", nullable: true, identity: false, computed: false, pk: c.endsWith("*"), ordinal: i + 1 })),
  }));
  const keys = fks.map(([c, col, p, ref], i): SnapFk => ({ name: `fk${i}`, parent: id(c), referenced: id(p), columns: [{ parent: N(col), referenced: N(ref) }] }));
  return buildSchemaIndex({ profileId: "p", database: "shop", status: "fresh", objects, fks: keys }, d, ["shop"], "APP");
}
const SHOP: Tables = {
  customers: "id* full_name email status", orders: "id* customer_id order_no total status", order_lines: "id* order_id product_id quantity", products: "id* title price status",
  users: "id* login", user_roles: "user_id* role_id*", roles: "id* role_title", notes: "id* remark status", audits: "id* happened_on status", bins: "id* shelf status", carts: "id* basket status", tills: "id* drawer status", depots: "id* gate status", vans: "id* plate status",
};
const FKS: Fk[] = [["orders", "customer_id", "customers", "id"], ["order_lines", "order_id", "orders", "id"], ["order_lines", "product_id", "products", "id"], ["user_roles", "user_id", "users", "id"], ["user_roles", "role_id", "roles", "id"]];

const list = (d: Dialect, sql: string, idx: SchemaIndex, o: Partial<CompletionRequest> = {}) => {
  const { text, offset } = at(sql);
  return { text, offset, items: complete({ text, offset, dialect: d, schema: idx, ...o }).items };
};
/** What accepting a row leaves, as providers.ts does it: the column in place of the word, the table at its place. */
function accepted(text: string, offset: number, item: Tier1Item, d: Dialect): string {
  const open = /["[`]?[\w$#@]*$/.exec(text.slice(0, offset))!.index;
  const rest = /^[\w$#@]*/.exec(text.slice(offset))![0].length;
  const start = item.adds!.here || item.adds!.at >= offset ? open : offset;
  const out = `${text.slice(0, start)}${item.insertText ?? item.label}|${text.slice(offset + rest, item.adds!.at)}${item.adds!.text}${text.slice(item.adds!.at)}`;
  return d === "oracle" ? out.replace(/\b[A-Z][A-Z_]*\b/g, (w) => (/^(SELECT|FROM|WHERE|JOIN|LEFT|ON|AND|ORDER|GROUP|BY|UNION|ALL|WITH|AS|INSERT|INTO|DISTINCT|SUM|TOP|CASE|WHEN|THEN|END|EXISTS|COUNT|OVER|IN|LIMIT|CROSS|NATURAL|FETCH|ROW_NUMBER|FIRST|ROWS|ONLY)$/.test(w) ? w : w.toLowerCase())) : out;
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
    expect(items[0].detail!.toLowerCase()).toBe(`${SCHEMA[d].toLowerCase()} · bigint · adds from customers cus`);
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
    expect(one("SELECT full_n| FROM orders o")).toBe("SELECT cus.full_name| FROM orders o JOIN customers cus ON o.customer_id = cus.id");
    expect(one("SELECT full_n| FROM orders o WHERE o.id = 1")).toBe("SELECT cus.full_name| FROM orders o JOIN customers cus ON o.customer_id = cus.id WHERE o.id = 1");
    expect(one("SELECT role_t| FROM users u")).toBe("SELECT rol.role_title| FROM users u JOIN user_roles ur ON u.id = ur.user_id JOIN roles rol ON ur.role_id = rol.id");
    expect(one("SELECT c.fu| FROM orders o")).toBe("SELECT c.full_name| FROM orders o JOIN customers c ON o.customer_id = c.id");
    expect(one("SELECT\n  full_n|\nFROM orders o\nWHERE o.id = 1")).toBe("SELECT\n  cus.full_name|\nFROM orders o\nJOIN customers cus ON o.customer_id = cus.id\nWHERE o.id = 1");
    expect(one("SELECT quant| FROM customers c LEFT JOIN orders o ON o.customer_id = c.id")).toBe("SELECT ol.quantity| FROM customers c LEFT JOIN orders o ON o.customer_id = c.id LEFT JOIN order_lines ol ON o.id = ol.order_id");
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
  expect(of("tsql", "SELECT full_n| FROM orders o WITH (NOLOCK) OPTION (RECOMPILE)")).toBe("SELECT cus.full_name| FROM orders o WITH (NOLOCK) JOIN customers cus ON o.customer_id = cus.id OPTION (RECOMPILE)");
  expect(of("tsql", "SELECT full_n| FROM orders FOR SYSTEM_TIME AS OF '2020-01-01' o WHERE 1 = 1")).toBe("SELECT cus.full_name| FROM orders FOR SYSTEM_TIME AS OF '2020-01-01' o JOIN customers cus ON o.customer_id = cus.id WHERE 1 = 1");
  expect(of("pg", "SELECT DISTINCT ON (1) full_n|")).toBe("SELECT DISTINCT ON (1) cus.full_name| FROM customers cus");
  expect(of("oracle", "SELECT full_n| FROM orders o START WITH o.id = 1 CONNECT BY o.id = 2")).toBe("SELECT cus.full_name| FROM orders o JOIN customers cus ON o.customer_id = cus.id start WITH o.id = 1 connect BY o.id = 2");
  expect(of("duckDb", "FROM orders o SELECT full_n|")).toBeUndefined();
  expect(of("clickHouse", "SELECT full_n| FROM orders AS o FINAL SETTINGS max_threads = 1")).toBe("SELECT cus.full_name| FROM orders AS o FINAL JOIN customers cus ON o.customer_id = cus.id SETTINGS max_threads = 1");
  expect(of("clickHouse", "SELECT full_n| FORMAT JSON")).toBe("SELECT cus.full_name| FROM customers cus FORMAT JSON");
});

it("no row of more than one table's comma list, but the last one's; SQLite's as the others'", () => {
  expect(foreign("pg", "SELECT full_n| FROM orders o, notes n", schema("pg", SHOP, FKS))).toEqual([]);
  expect(foreign("pg", "SELECT full_n| FROM notes n, orders o", schema("pg", SHOP, FKS))[0]).toBe("SELECT cus.full_name| FROM notes n, orders o JOIN customers cus ON o.customer_id = cus.id");
});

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
    expect(foreign("pg", "SELECT full_n| FROM orders o", idx)[0]).toBe("SELECT cus.full_name| FROM orders o JOIN customers cus ON o.customer_id = cus.id");
    expect(asked.map((q) => (q.ids ? { ...q, ids: [...q.ids].sort() } : q))).toEqual([{ prefix: "full_n" }, { prefix: "fu", alias: "c", having: ["email"] }, { prefix: "full_n", ids: [1, 3, 4] }]);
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
