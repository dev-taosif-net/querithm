// Join intelligence (completion Phase 2 slice 3): what JOIN and ON offer on every engine, from declared keys, the user's
// own links, the names, a link table between two, and the columns of CTEs, derived and temporary tables.
import { describe, expect, it } from "vitest";
import type { Dialect, IndexInfo, SnapFk, SnapObject } from "../../../ipc/contract";
import { expandSnippet } from "../../../../scripts/bench/completion/judge";
import { complete } from "../complete";
import { JoinGraph, joinGraph, singular, typeFamily, warmJoins, wordsOf } from "../joinGraph";
import { aliasReads } from "../joins";
import { mergeTiers } from "../list";
import { buildSchemaIndex } from "../schemaIndex";
import type { DeclaredJoin, SchemaIndex } from "../types";
import { getStream } from "../lexer";
import { at } from "./fixture";
import { countReads } from "./fixtures/countReads";

const DIALECTS: Dialect[] = ["tsql", "pg", "mySql", "oracle", "sqlite", "duckDb", "clickHouse", "cockroachDb"];
const SCHEMA: Record<Dialect, string> = { tsql: "dbo", pg: "public", mySql: "shop", oracle: "APP", sqlite: "main", duckDb: "main", clickHouse: "shop", cockroachDb: "public", cql: "shop" };
const N = (d: Dialect, s: string) => (d === "oracle" ? s.toUpperCase() : s);

/** `name: "id* customer_id:text"`: `*` marks the key, `:` a type other than bigint. */
type Tables = Record<string, string>;
type Fk = [child: string, columns: string, parent: string, refs: string];
function schema(d: Dialect, tables: Tables, fks: Fk[] = [], o: { indexes?: Record<string, IndexInfo[]>; declared?: DeclaredJoin[]; schemas?: Record<string, string> } = {}): SchemaIndex {
  const names = Object.keys(tables), id = (t: string) => names.indexOf(t) + 1;
  const objects: SnapObject[] = names.map((name) => ({
    id: id(name), schema: N(d, o.schemas?.[name] ?? SCHEMA[d]), name: N(d, name), kind: "table" as const, ...(o.indexes?.[name] ? { indexes: o.indexes[name] } : {}),
    columns: tables[name].split(" ").map((c, i) => {
      const [n, type] = c.split(":");
      return { name: N(d, n.replace("*", "")), type: type ?? "bigint", nullable: true, identity: false, computed: false, pk: n.endsWith("*"), ordinal: i + 1 };
    }),
  }));
  const pairs = fks.map(([child, columns, parent, refs], i): SnapFk => ({
    name: `fk${i + 1}`, parent: id(child), referenced: id(parent), columns: columns.split(" ").map((c, k) => ({ parent: N(d, c), referenced: N(d, refs.split(" ")[k]) })),
  }));
  const idx = buildSchemaIndex({ profileId: "p", database: "shop", status: "fresh", objects, fks: pairs }, d, ["shop"], "APP");
  if (o.declared) idx.declaredJoins = () => o.declared!;
  return idx;
}

const SHOP: Tables = {
  customers: "id* name:text", orders: "id* customer_id billing_customer_id total", order_lines: "order_id* line_no* product_id quantity",
  shipments: "id* order_id line_no", products: "id* name:text", employees: "id* manager_id name:text",
};
const SHOP_FKS: Fk[] = [
  ["orders", "customer_id", "customers", "id"], ["orders", "billing_customer_id", "customers", "id"], ["order_lines", "order_id", "orders", "id"], ["order_lines", "product_id", "products", "id"],
  ["shipments", "order_id line_no", "order_lines", "order_id line_no"], ["employees", "manager_id", "employees", "id"],
];
const USERS: Tables = { users: "id* name:text", user_roles: "user_id* role_id*", roles: "id* title:text" };
const USERS_FKS: Fk[] = [["user_roles", "user_id", "users", "id"], ["user_roles", "role_id", "roles", "id"]];

/** The join rows offered: the text each one leaves, its names in lower case on Oracle (its catalog's are upper case). */
function texts(d: Dialect, sql: string, idx: SchemaIndex): string[] {
  const { text, offset } = at(sql);
  const r = complete({ text, offset, dialect: d, schema: idx });
  const out = r.items.filter((i) => i.kind === "snippet" && / ON | = |^through/.test(i.label) || i.label.includes(" through ")).map((i) => {
    const ins = i.insertText ?? i.label;
    return (i.replaceFrom !== undefined ? `«${text.slice(i.replaceFrom, r.context.prefixStart)}» ` : "") + (i.isSnippet ? expandSnippet(ins).text : ins);
  });
  const words = new Map(["on", "and", "join", "left"].map((w) => [w, w.toUpperCase()]));
  return d === "oracle" ? out.map((x) => x.toLowerCase().split(/(\s)/).map((w) => words.get(w) ?? w).join("")) : out;
}
/** The columns in the order listed. */
const columns = (d: Dialect, sql: string, idx: SchemaIndex): string[] => {
  const { text, offset } = at(sql);
  return complete({ text, offset, dialect: d, schema: idx }).items.filter((i) => i.kind === "column").map((i) => i.label.toLowerCase());
};

describe.each(DIALECTS)("%s", (d) => {
  const shop = schema(d, SHOP, SHOP_FKS), users = schema(d, USERS, USERS_FKS);

  it("JOIN: each foreign key is a row of its own, both ways, a composite one whole", () => {
    expect(texts(d, "SELECT * FROM orders o JOIN |", shop)).toEqual([
      "customers cus ON o.customer_id = cus.id", "customers cus ON o.billing_customer_id = cus.id", "order_lines ol ON o.id = ol.order_id",
      // A column of shipments' composite key is named as another table's own key is: that link stays too.
      "shipments shi ON o.id = shi.order_id",
      "order_lines ol ON o.id = ol.order_id\nJOIN products pro ON ol.product_id = pro.id",
    ]);
    expect(texts(d, "SELECT * FROM shipments s JOIN |", shop)).toEqual(["order_lines ol ON s.order_id = ol.order_id AND s.line_no = ol.line_no", "orders ord ON s.order_id = ord.id"]);
  });

  it("only what the JOIN sees is in its condition: after a comma, an opened parenthesis, DELETE's and MERGE's USING", () => {
    const refs = (sql: string) => new Set(texts(d, sql, shop).flatMap((t) => [...t.matchAll(/\b(c|o|p)\.\w+ =/g)].map((m) => m[1])));
    // SQLite alone takes a comma as a join like the others.
    expect(refs("SELECT * FROM customers c, orders o JOIN |")).toEqual(new Set(d === "sqlite" ? ["o", "c"] : ["o"]));
    expect(refs("SELECT * FROM products p JOIN (orders o JOIN |) ON 1 = 1")).toEqual(new Set(["o"]));
    expect(refs("DELETE FROM orders o USING customers c JOIN |")).toEqual(new Set(["c"]));
    expect(texts(d, "SELECT * FROM customers c, employees e JOIN orders o ON |", shop)).toEqual(d === "sqlite" ? ["o.customer_id = c.id", "o.billing_customer_id = c.id"] : []);
    // The second ON belongs to the first JOIN: what it joins is all of the parentheses.
    expect(texts(d, "SELECT * FROM customers c JOIN (orders o JOIN order_lines l ON l.order_id = o.id) ON |", shop)).toEqual(["o.customer_id = c.id", "o.billing_customer_id = c.id"]);
    expect(texts(d, "SELECT * FROM customers c JOIN orders o JOIN order_lines l ON l.order_id = o.id ON |", shop)).toEqual(["o.customer_id = c.id", "o.billing_customer_id = c.id"]);
  });

  it("the join over a link table is put in only where the one written is a plain JOIN of one table", () => {
    expect(texts(d, "SELECT * FROM users u JOIN (roles r JOIN roles q ON q.id = r.id) ON |", users)).toEqual([]);
    expect(texts(d, "MERGE INTO users u USING roles r ON |", users)).toEqual([]);
    expect(texts(d, "SELECT * FROM users u JOIN LATERAL roles r ON |", users)).toEqual([]);
    for (const join of ["SEMI JOIN", "LEFT ANTI JOIN"]) if (d === "duckDb" || d === "clickHouse") {
      expect(texts(d, `SELECT * FROM users u ${join} |`, users), join).toEqual(["user_roles ur ON u.id = ur.user_id"]);
      expect(texts(d, `SELECT * FROM users u ${join} roles r ON |`, users), join).toEqual([]);
    }
  });

  it("no join row where it cannot stand: after LATERAL, and an ASOF join's", () => {
    expect(texts(d, "SELECT * FROM orders o JOIN LATERAL |", shop)).toEqual([]);
    if (d === "duckDb" || d === "clickHouse") expect(texts(d, "SELECT * FROM orders o ASOF JOIN |", shop)).toEqual([]);
  });

  it("ON: a whole condition only where one can start", () => {
    const sql = "SELECT * FROM orders o JOIN customers c ON ", whole = ["c.id = o.customer_id", "c.id = o.billing_customer_id"];
    for (const start of ["|", "(|", "NOT |", "o.total > 5 AND |", "o.total > 5 AND (|", "o.total BETWEEN 1 AND 5 AND |"]) expect(texts(d, sql + start, shop), start).toEqual(whole);
    for (const inside of ["o.customer_id <> |", "o.customer_id = COALESCE(|", "o.customer_id = 1 + |", "o.customer_id |", "o.total BETWEEN 1 AND |", "| = c.id"]) expect(texts(d, sql + inside, shop), inside).toEqual([]);
    // The columns still come, the linked ones first.
    expect(columns(d, `${sql}o.customer_id <> |`, shop)[0]).toBe("c.id");
  });

  it("two ways to one table over the same link table are two rows, and say their columns", () => {
    const tables: Tables = { users: "id*", messages: "id* sender receiver channel", channels: "id*" };
    const link = (c: string, p: string): DeclaredJoin => ({ schema: SCHEMA[d], table: N(d, "messages"), columns: [N(d, c)], refSchema: SCHEMA[d], refTable: N(d, p), refColumns: [N(d, "id")] });
    const keys: Fk[] = [["messages", "sender", "users", "id"], ["messages", "receiver", "users", "id"], ["messages", "channel", "channels", "id"]];
    for (const idx of [schema(d, tables, keys), schema(d, tables, [], { declared: [link("sender", "users"), link("receiver", "users"), link("channel", "channels")] })]) {
      const { text, offset } = at("SELECT * FROM channels c JOIN |");
      const result = complete({ text, offset, dialect: d, schema: idx });
      const merged = [...mergeTiers({ text, offset, result, range: "", tier2: undefined, schema: idx, rowCounts: undefined, keywordText: (x: string) => x } as never).rows.values()];
      expect(merged.map((r) => r.label.toLowerCase()).filter((l) => l.includes(" through "))).toEqual(["users through messages (channel, sender)", "users through messages (channel, receiver)"]);
      expect(texts(d, "SELECT * FROM users u JOIN channels c ON |", idx).map((t) => /ur?\.id = mes\.(\w+)/.exec(t)?.[1])).toEqual(["sender", "receiver"]);
    }
  });

  it("a CTE is no join in its own body before its UNION, nor in an earlier one's", () => {
    const named = (sql: string, name: string) => texts(d, sql, shop).some((t) => t.startsWith(`${name} ON`));
    expect(named("WITH t AS (SELECT o.id, o.customer_id FROM orders o JOIN |) SELECT * FROM t", "t")).toBe(false);
    // PostgreSQL, MySQL, DuckDB, ClickHouse and CockroachDB want the word for it.
    expect(named(`WITH ${["tsql", "oracle"].includes(d) ? "" : "RECURSIVE "}t AS (SELECT id, customer_id FROM orders UNION ALL SELECT o.id, o.customer_id FROM orders o JOIN |) SELECT * FROM t`, "t")).toBe(true);
    expect(named("WITH a AS (SELECT o.id FROM orders o JOIN |), b AS (SELECT customer_id FROM orders) SELECT * FROM a", "b")).toBe(false);
    expect(named("WITH b AS (SELECT customer_id FROM orders), a AS (SELECT o.id FROM orders o JOIN |) SELECT * FROM a", "b")).toBe(true);
  });

  it("a query's column that has no name of its own, or shares one, is in no condition", () => {
    expect(texts(d, "SELECT * FROM (SELECT o.total / customer_id, o.id FROM orders o) x JOIN |", shop).some((t) => t.includes("x.customer_id"))).toBe(false);
    expect(texts(d, "SELECT * FROM (SELECT c.id, o.id FROM orders o JOIN customers c ON c.id = o.customer_id) x JOIN |", shop)).toEqual([]);
    // A column list gives both a name.
    expect(texts(d, "WITH x (c, o) AS (SELECT c.id, o.id FROM orders o JOIN customers c ON c.id = o.customer_id) SELECT * FROM x JOIN |", shop)).toEqual(expect.arrayContaining(["orders ord ON x.c = ord.customer_id", "order_lines ol ON x.o = ol.order_id"]));
  });

  it("a name written quoted in the statement, and a stored one that needs quotes, keep them on both sides", () => {
    const { stored, quote } = { stored: "Customers", quote: (s: string) => (d === "tsql" ? `[${s}]` : d === "mySql" || d === "clickHouse" ? `\`${s}\`` : `"${s}"`) };
    const idx = buildSchemaIndex({ profileId: "p", database: "shop", status: "fresh", fks: [{ name: "fk", parent: 2, referenced: 1, columns: [{ parent: "CustomerId", referenced: "Id" }] }],
      objects: [[1, stored, "Id"], [2, "Orders", "Id CustomerId"]].map(([id, name, cols]) => ({ id: id as number, schema: SCHEMA[d], name: name as string, kind: "table" as const,
        columns: (cols as string).split(" ").map((c, i) => ({ name: c, type: "bigint", nullable: true, identity: false, computed: false, pk: i === 0, ordinal: i + 1 })) })) }, d, ["shop"], "APP");
    const sides = (sql: string) => { const { text, offset } = at(sql); const row = complete({ text, offset, dialect: d, schema: idx }).items.find((i) => i.kind === "snippet")!.insertText!; const name = row.slice(0, row.indexOf(" ON")); return [name, row.includes(`= ${name}.`)]; };
    const needs = ["pg", "cockroachDb", "oracle"].includes(d);
    expect(sides(`SELECT ${quote("Customers")}.${quote("Id")} FROM ${quote("Orders")} o JOIN |`)).toEqual([needs ? quote(stored) : stored, true]);
    expect(sides(`WITH ${quote("My Recent")} AS (SELECT ${quote("CustomerId")} FROM ${quote("Orders")}) SELECT * FROM ${quote("Customers")} c JOIN My|`)).toEqual([quote("My Recent"), true]);
  });

  it("JOIN: a self reference in both directions, and the one the alias reads as first", () => {
    expect(texts(d, "SELECT * FROM employees e JOIN |", shop)).toEqual(["employees emp ON e.manager_id = emp.id", "employees emp ON e.id = emp.manager_id"]);
    expect(texts(d, "SELECT e.name FROM employees m JOIN |", shop)[0]).toBe("employees e ON m.id = e.manager_id");
    expect(texts(d, "SELECT * FROM employees e JOIN employees m ON |", shop)[0]).toBe("m.id = e.manager_id");
  });

  it("JOIN: a key named after its table before one named after a role, and the table itself last, also when the alias could be either's", () => {
    const tree = schema(d, { product_categories: "id* parent_id name:text", products: "id* category_id name:text" }, [["product_categories", "parent_id", "product_categories", "id"], ["products", "category_id", "product_categories", "id"]]);
    expect(texts(d, "SELECT pc.name, COUNT(p.id) FROM product_categories pc JOIN | GROUP BY pc.name", tree)[0]).toBe("products p ON pc.id = p.category_id");
    const staff = schema(d, { departments: "id* manager_id parent_id", employees: "id* department_id manager_id" }, [["departments", "manager_id", "employees", "id"], ["departments", "parent_id", "departments", "id"], ["employees", "department_id", "departments", "id"], ["employees", "manager_id", "employees", "id"]]);
    expect(texts(d, "SELECT * FROM departments d JOIN |", staff).slice(0, 2)).toEqual(["employees emp ON d.id = emp.department_id", "employees emp ON d.manager_id = emp.id"]);
    expect(texts(d, "SELECT * FROM employees e JOIN departments d ON |", staff).slice(0, 2)).toEqual(["d.id = e.department_id", "d.manager_id = e.id"]);
  });
  it("ON: a table joined to itself is not linked by what every column of it shares with itself", () => {
    const plain = schema(d, { departments: "id* name:text", offices: "id* city:text", employees: "id* department_id office_id manager_id" });
    expect(texts(d, "SELECT * FROM employees e JOIN employees m ON |", plain)).toEqual([]);
    expect(columns(d, "SELECT * FROM employees e JOIN employees m ON |", plain)[0]).toBe("m.id");
    expect(texts(d, "SELECT * FROM employees e JOIN (SELECT * FROM employees) m ON |", plain).length).toBeLessThanOrEqual(1);
  });
  it("JOIN: the table one link table away, with the same kind of join for both, below the direct ones", () => {
    const rows = texts(d, "SELECT * FROM users u LEFT JOIN |", users);
    expect(rows).toEqual(["user_roles ur ON u.id = ur.user_id", "user_roles ur ON u.id = ur.user_id\nLEFT JOIN roles rol ON ur.role_id = rol.id"]);
    const { text, offset } = at("SELECT * FROM users u JOIN |");
    const row = complete({ text, offset, dialect: d, schema: users }).items.find((i) => i.label.includes("through"))!;
    expect(row.label.toLowerCase()).toBe("roles through user_roles");
    expect(row.detail).toContain("2 JOINs");
  });

  it("ON: between two tables only a link table joins, its join goes before the one being written", () => {
    expect(texts(d, "SELECT * FROM users u LEFT JOIN roles r ON |", users)).toEqual(["«roles r ON » user_roles ur ON u.id = ur.user_id\nLEFT JOIN roles r ON ur.role_id = r.id"]);
    expect(texts(d, "SELECT * FROM users u JOIN roles r ON u.id = |", users)).toEqual([]);
  });

  it("JOIN: the alias and the columns the statement uses already say which table, and what to call it", () => {
    expect(texts(d, "SELECT o.total, bc.name FROM orders o JOIN |", shop)[0]).toBe("customers bc ON o.billing_customer_id = bc.id");
    expect(texts(d, "SELECT l.quantity FROM orders o JOIN |", shop)[0]).toBe("order_lines l ON o.id = l.order_id");
    // Its own name: no alias. A name whose columns are not the table's says nothing.
    expect(texts(d, "SELECT customers.name FROM orders o JOIN |", shop)[0]).toBe("customers ON o.customer_id = customers.id");
    expect(texts(d, "SELECT c.nothing FROM orders o JOIN |", shop)[0]).toBe("customers cus ON o.customer_id = cus.id");
  });

  it("JOIN: no generated alias is a name in scope, a CTE's or one the statement waits for", () => {
    expect(texts(d, "SELECT * FROM customers cus JOIN orders ord ON ord.customer_id = cus.id JOIN |", shop).filter((t) => / (cus|ord) ON /.test(t))).toEqual([]);
    const cte = `WITH ol AS (SELECT 1 AS x${d === "oracle" ? " FROM dual" : ""}) SELECT * FROM orders o JOIN |`;
    expect(texts(d, cte, shop).some((t) => t.startsWith("order_lines ol "))).toBe(false);
  });

  it("JOIN: a CTE, a derived table and their own columns stand for the table columns they show", () => {
    const recent = "WITH recent AS (SELECT o.customer_id AS who, o.id, o.total * 2 AS twice FROM orders o) ";
    expect(texts(d, `${recent}SELECT * FROM recent r JOIN |`, shop)).toEqual(expect.arrayContaining(["customers cus ON r.who = cus.id", "order_lines ol ON r.id = ol.order_id", "orders ord ON r.id = ord.id"]));
    expect(texts(d, `${recent}SELECT * FROM customers c JOIN |`, shop)).toContain("recent ON c.id = recent.who");
    expect(texts(d, `${recent}SELECT * FROM customers c JOIN recent r ON |`, shop)).toEqual(["r.who = c.id"]);
    expect(texts(d, "SELECT * FROM (SELECT customer_id, SUM(total) AS t FROM orders GROUP BY customer_id) x JOIN customers c ON |", shop)).toEqual(["c.id = x.customer_id"]);
    // Through a second CTE, `*` and a column list.
    const twice = "WITH a AS (SELECT * FROM orders), b (k, v) AS (SELECT customer_id, total FROM a) SELECT * FROM b JOIN |";
    expect(texts(d, twice, shop)).toContain("customers cus ON b.k = cus.id");
  });

  it("two queries that hold the same keys join on all of them", () => {
    const idx = schema(d, { warehouses: "id*", products: "id*", stock: "warehouse_id* product_id* on_hand", counts: "warehouse_id* product_id* counted" },
      [["stock", "warehouse_id", "warehouses", "id"], ["stock", "product_id", "products", "id"], ["counts", "warehouse_id", "warehouses", "id"], ["counts", "product_id", "products", "id"]]);
    expect(texts(d, "SELECT * FROM stock s JOIN (SELECT warehouse_id, product_id, SUM(counted) AS n FROM counts GROUP BY warehouse_id, product_id) c ON |", idx))
      .toEqual(["c.warehouse_id = s.warehouse_id AND c.product_id = s.product_id"]);
    expect(texts(d, "SELECT * FROM stock s JOIN counts c ON c.warehouse_id = s.warehouse_id AND |", idx)).toEqual(["c.product_id = s.product_id"]);
  });

  it("ON: after `a.x =` the column it is equal to comes first, and no whole condition", () => {
    const sql = "SELECT * FROM orders o JOIN customers c ON ";
    expect(texts(d, `${sql}o.customer_id = |`, shop)).toEqual([]);
    expect(columns(d, `${sql}o.customer_id = |`, shop)[0]).toBe("c.id");
    expect(columns(d, `${sql}c.id = |`, shop).slice(0, 2)).toEqual(["o.customer_id", "o.billing_customer_id"]);
    expect(columns(d, `${sql}c.id = o.|`, shop)[0]).toBe("customer_id");
    expect(columns(d, `${sql}o.|`, shop).slice(0, 2)).toEqual(["customer_id", "billing_customer_id"]);
    // Nothing links them: the column of the same name.
    expect(columns(d, "SELECT * FROM customers c JOIN products p ON p.name = |", shop)[0]).toBe("c.name");
  });

  it("ON: a condition written already is not offered again", () => {
    const sql = "SELECT * FROM orders o JOIN customers c ON c.id = o.customer_id";
    expect(texts(d, `${sql} AND |`, shop)).toEqual([]);
    expect(texts(d, "SELECT * FROM shipments s JOIN order_lines l ON l.order_id = s.order_id AND |", shop)).toEqual(["l.line_no = s.line_no"]);
  });

  it("only what the FROM holds joins: not an INSERT's table, nor an outer query's", () => {
    expect(texts(d, "INSERT INTO orders (customer_id) SELECT c.id FROM customers c JOIN |", shop).some((t) => t.includes("orders."))).toBe(false);
    expect(texts(d, "SELECT * FROM products p WHERE EXISTS (SELECT 1 FROM orders o JOIN |)", shop).some((t) => t.includes("p.id"))).toBe(false);
  });

  it("a join that takes no condition offers none", () => {
    for (const join of ["CROSS JOIN", "NATURAL JOIN"]) expect(texts(d, `SELECT * FROM orders o ${join} |`, shop), join).toEqual([]);
  });

  it("after a typed schema: that schema's tables, without it again", () => {
    const idx = schema(d, SHOP, SHOP_FKS, d === "mySql" || d === "clickHouse" ? {} : { schemas: { customers: "sales" } });
    const q = d === "mySql" || d === "clickHouse" ? "shop" : "sales";
    const rows = texts(d, `SELECT * FROM orders o JOIN ${q}.|`, idx);
    expect(rows[0]).toBe("customers cus ON o.customer_id = cus.id");
    if (q === "sales") {
      expect(rows.some((t) => t.startsWith("order_lines"))).toBe(false);
      expect(texts(d, "SELECT * FROM orders o JOIN |", idx)[0]).toBe("sales.customers cus ON o.customer_id = cus.id");
    }
  });

  it("without foreign keys the names say it, marked so, and only where the types agree", () => {
    const idx = schema(d, { customers: "id* code:text", countries: "code*:text", orders: "id* customer_id:bigint country_code:text product_id:uuid note_id", products: "id*:bigint", categories: "id* parent_id" });
    expect(texts(d, "SELECT * FROM orders o JOIN |", idx)).toEqual(["customers cus ON o.customer_id = cus.id", "countries cou ON o.country_code = cou.code"]);
    expect(texts(d, "SELECT * FROM categories c JOIN |", idx)[0]).toBe("categories cat ON c.parent_id = cat.id");
    const { text, offset } = at("SELECT * FROM orders o JOIN |");
    expect(complete({ text, offset, dialect: d, schema: idx }).items[0].detail).toContain("by column name");
  });

  it("the user's own link counts as a key, and stands for the column's name", () => {
    const declared: DeclaredJoin = { schema: N(d, SCHEMA[d]), table: N(d, "tickets"), columns: [N(d, "opened_by")], refSchema: N(d, SCHEMA[d]), refTable: N(d, "employees"), refColumns: [N(d, "id")] };
    const idx = schema(d, { employees: "id*", tickets: "id* opened_by" }, [], { declared: [declared] });
    const { text, offset } = at("SELECT * FROM tickets t JOIN |");
    const row = complete({ text, offset, dialect: d, schema: idx }).items[0];
    expect(row.detail).toBe("JOIN · your join");
    expect(texts(d, "SELECT * FROM tickets t JOIN employees e ON |", idx)).toEqual(["e.id = t.opened_by"]);
    // A table or a column that is gone: the link waits, and nothing is offered for it.
    const gone = schema(d, { employees: "id*", tickets: "id*" }, [], { declared: [declared] });
    expect(texts(d, "SELECT * FROM tickets t JOIN |", gone)).toEqual([]);
  });
});

describe("temporary tables", () => {
  const shop = (d: Dialect) => schema(d, SHOP, SHOP_FKS);
  it.each<[Dialect, string]>([
    ["tsql", "SELECT o.customer_id, MAX(o.id) AS last INTO #recent FROM orders o GROUP BY o.customer_id;\nSELECT * FROM #recent r JOIN |"],
    ["pg", "CREATE TEMP TABLE recent AS SELECT customer_id FROM orders;\nSELECT * FROM recent r JOIN |"],
    ["mySql", "CREATE TEMPORARY TABLE recent (SELECT customer_id FROM orders);\nSELECT * FROM recent r JOIN |"],
    ["sqlite", "CREATE TEMP TABLE recent AS SELECT customer_id FROM orders;\nSELECT * FROM recent r JOIN |"],
    ["duckDb", "CREATE TEMP TABLE recent AS (SELECT customer_id FROM orders);\nSELECT * FROM recent r JOIN |"],
    // Its columns declared one by one: their names.
    ["tsql", "CREATE TABLE #recent (customer_id bigint NOT NULL, n int);\nSELECT * FROM #recent r JOIN |"],
    ["cockroachDb", "CREATE TEMP TABLE recent (customer_id INT8, CONSTRAINT x CHECK (customer_id > 0));\nSELECT * FROM recent r JOIN |"],
  ])("%s: %s", (d, sql) => expect(texts(d, sql, shop(d))).toContain("customers cus ON r.customer_id = cus.id"));

  it("are found where they stand now, after the text above them has changed", () => {
    // The lexer moves a long script's tokens in place: a position kept for the text before is another token's in this one.
    const idx = shop("pg"), join = "customers cus ON r.customer_id = cus.id";
    const filler = Array.from({ length: 60 }, (_, i) => `SELECT id, total FROM orders WHERE customer_id = ${i};`).join("\n");
    const make = "CREATE TEMP TABLE recent AS SELECT customer_id FROM orders;\n", ask = "\nSELECT * FROM recent r JOIN |;\n", tail = `${filler}\nINSERT INTO archive VALUES (1);`;
    expect(texts("pg", filler + ask + tail, idx)).not.toContain(join);
    expect(texts("pg", make + filler + ask + tail, idx)).toContain(join); // written above
    expect(texts("pg", `SELECT 1;\n${make}${filler}${ask}${tail}`, idx)).toContain(join); // and moved down
    expect(texts("pg", filler + ask + tail, idx)).not.toContain(join); // and deleted: the script ends before the last position kept
    expect(texts("pg", ask + tail, idx)).not.toContain(join);
  });

  it("an INSERT INTO … SELECT makes no table", () => {
    expect(texts("pg", "INSERT INTO archive SELECT customer_id FROM orders;\nSELECT * FROM archive a JOIN |", shop("pg"))).toEqual([]);
  });
});

describe("what the names say", () => {
  const link = (tables: Tables, o: Parameters<typeof schema>[3] = {}) => {
    const idx = schema("pg", tables, [], o), g = joinGraph(idx);
    return idx.objects.flatMap((t) => g.from(t)).map((l) => `${l.child.name}.${l.pairs[0][0]} → ${l.parent.name}.${l.pairs[0][1]}`).sort();
  };
  it("words of a name", () => {
    expect(["customer_id", "CustomerID", "SLAPolicyId", "orderNo2", "CUSTOMER_ID", "order-id"].map(wordsOf)).toEqual([["customer", "id"], ["customer", "id"], ["sla", "policy", "id"], ["order", "no2"], ["customer", "id"], ["order", "id"]]);
    expect(["customers", "categories", "addresses", "boxes", "status", "analysis", "news", "gas"].map(singular)).toEqual(["customer", "category", "address", "box", "status", "analysis", "new", "gas"]);
  });
  it("singular, plural, camel and snake case, prefixes and the key's own name", () => {
    expect(link({ Category: "Id*", Products: "Id* CategoryId" })).toEqual(["Products.CategoryId → Category.Id"]);
    expect(link({ categories: "id*", products: "id* category_id" })).toEqual(["products.category_id → categories.id"]);
    expect(link({ tblCustomer: "CustID*", tblOrder: "OrderID* CustID" })).toEqual(["tblOrder.CustID → tblCustomer.CustID"]);
    expect(link({ dim_customer: "customer_key*", fct_sales: "sale_id* customer_key" })).toEqual(["fct_sales.customer_key → dim_customer.customer_key"]);
    expect(link({ wp_posts: "ID*", wp_users: "ID*", wp_postmeta: "meta_id* post_id user_id" })).toEqual(["wp_postmeta.post_id → wp_posts.ID", "wp_postmeta.user_id → wp_users.ID"]);
    expect(link({ customers: "id*", orders: "id* billing_customer_id" })).toEqual(["orders.billing_customer_id → customers.id"]);
    expect(link({ customer_addresses: "id*", orders: "id* shipping_address_id" })).toEqual(["orders.shipping_address_id → customer_addresses.id"]);
  });
  it("a unique index of one column is a key too; a composite key is none", () => {
    const unique = (columns: string[], isUnique = true): IndexInfo[] => [{ name: "u", isUnique, isPrimary: false, columns }];
    const tables = { countries: "id* code:text", cities: "id* country_code:text" };
    expect(link(tables)).toEqual([]);
    expect(link(tables, { indexes: { countries: unique(["code"]) } })).toEqual(["cities.country_code → countries.code"]);
    expect(link(tables, { indexes: { countries: unique(["code"], false) } })).toEqual([]);
    expect(link({ rooms: "house_id* id*", beds: "id* room_id" })).toEqual([]);
  });
  it("plurals whose ending does not tell the singular", () => {
    for (const [one, many] of [["status", "statuses"], ["movie", "movies"], ["size", "sizes"], ["cache", "caches"], ["bus", "buses"], ["cookie", "cookies"], ["prize", "prizes"], ["bonus", "bonuses"], ["campus", "campuses"],
      ["virus", "viruses"], ["lens", "lenses"], ["gas", "gases"], ["tie", "ties"], ["axis", "axes"], ["analysis", "analyses"], ["category", "categories"], ["box", "boxes"], ["house", "houses"], ["person", "people"], ["news", "news"], ["series", "series"]])
      expect(link({ [many]: "id*", t: `x* ${one}_id` }), many).toEqual([`t.${one}_id → ${many}.id`]);
  });
  it("a side table whose key has the column's name hides no entity: the one the words name is first", () => {
    const idx = schema("pg", { customer_profiles: "customer_id* bio:text", customers: "id*", orders: "id* customer_id" });
    expect(texts("pg", "SELECT * FROM orders o JOIN |", idx)).toEqual(["customers cus ON o.customer_id = cus.id", "customer_profiles cp ON o.customer_id = cp.customer_id"]);
  });
  it("the table's own schema wins, then the default one; a table of another schema is listed with it", () => {
    const build = (schemas: string[], own: string) => {
      const objects = schemas.flatMap((s, i) => [["customers", "id"], ...(s === own ? [["orders", "id customer_id"]] : [])].map(([name, cols], k): SnapObject => ({ id: i * 2 + k + 1, schema: s, name, kind: "table",
        columns: cols.split(" ").map((c, n) => ({ name: c, type: "bigint", nullable: true, identity: false, computed: false, pk: n === 0, ordinal: n + 1 })) })));
      return buildSchemaIndex({ profileId: "p", database: "shop", status: "fresh", objects, fks: [] }, "pg", ["shop"]);
    };
    const rows = (idx: SchemaIndex) => { const { text, offset } = at("SELECT * FROM sales.orders o JOIN |"); return complete({ text, offset, dialect: "pg", schema: idx }).items.filter((i) => i.kind === "snippet").map((i) => i.label); };
    expect(rows(build(["archive", "sales"], "sales"))).toEqual(["customers ON o.customer_id = cus.id"]);
    expect(rows(build(["t1", "t2", "t4", "t5", "t6", "sales"], "sales"))).toEqual(["customers ON o.customer_id = cus.id"]);
    const other = build(["archive", "public", "sales"], "sales");
    other.objects.splice(2, 1); // sales has no customers
    const left = buildSchemaIndex({ profileId: "p", database: "shop", status: "fresh", objects: [...other.objects], fks: [] }, "pg", ["shop"]);
    expect(rows(left)).toEqual(["public.customers ON o.customer_id = cus.id"]);
  });
  it("nothing for a plain word, a name several tables could hold, or other types", () => {
    expect(link({ statuses: "id*", orders: "id* status total" })).toEqual([]);
    expect(link({ a: "site_id*", b: "site_id*", c: "site_id*", d: "site_id*", e: "id* site_id" }).filter((l) => l.startsWith("e."))).toEqual([]);
    expect(link({ customers: "id*:uuid", orders: "id* customer_id:bigint" })).toEqual([]);
  });
  it("types are compared by what they hold", () => {
    expect(["bigint", "Nullable(UInt64)", "decimal(18,2)", "NUMBER(10)", "character varying(20)", "LowCardinality(Nullable(String))", "uniqueidentifier", "timestamp with time zone", "bytea", undefined].map(typeFamily))
      .toEqual(["number", "number", "number", "number", "text", "text", "uuid", "time", "other", undefined]);
  });
  it("how an alias reads for a table", () => {
    expect([aliasReads("orders", "Orders"), aliasReads("ol", "order_lines"), aliasReads("cust", "customers"), aliasReads("lin", "order_lines"), aliasReads("cmr", "customers"), aliasReads("x", "customers"), aliasReads("m", "employees", ["manager"])]).toEqual([4, 3, 2, 2, 1, 0, 3]);
  });
});

describe("a large schema (slice 7)", () => {
  /** `tables` sent by name: their columns come when `read` is called with their names, in a copy of the index. */
  function byName(d: Dialect, tables: Tables, fks: Fk[] = []) {
    const whole = schema(d, tables, fks), full = new Map(whole.objects.map((o) => [o.name, o.columns!]));
    for (const o of whole.objects) { o.detailCount = o.columns!.length; o.columns = undefined; }
    const asked = new Set<string>();
    whole.details = { want: (os) => { for (const o of os) if (!o.columns) asked.add(o.name.toLowerCase()); }, error: () => undefined, load: async () => undefined };
    const read = (...names: string[]) => { for (const o of whole.objects) if (names.includes(o.name.toLowerCase())) o.columns = full.get(o.name); asked.clear(); return { ...whole }; };
    return { idx: whole, asked, read };
  }
  it.each(DIALECTS)("%s: foreign keys join at once, through a link table too, with no column read", (d) => {
    const { idx } = byName(d, USERS, USERS_FKS);
    expect(texts(d, "SELECT * FROM users u JOIN |", idx)).toEqual(["user_roles ur ON u.id = ur.user_id", "user_roles ur ON u.id = ur.user_id\nJOIN roles rol ON ur.role_id = rol.id"]);
    expect(texts(d, "SELECT * FROM users u JOIN user_roles x ON |", idx)).toEqual(["x.user_id = u.id"]);
    const { idx: shop } = byName(d, SHOP, SHOP_FKS);
    expect(texts(d, "SELECT cust.name FROM orders o JOIN |", shop)[0]).toBe("customers cust ON o.customer_id = cust.id"); // the alias alone says it
  });
  it.each(DIALECTS)("%s: by name between the tables read, and only the ones a statement's table needs are read", (d) => {
    const { idx, asked, read } = byName(d, { orders: "id* customer_id shop_id", customers: "id* region_id", regions: "id*", shops: "id*", visits: "id* customer_id" });
    expect(texts(d, "SELECT * FROM orders o JOIN |", idx)).toEqual([]);
    expect([...asked]).toEqual(["orders"]);
    let now = read("orders");
    expect(texts(d, "SELECT * FROM orders o JOIN |", now)).toEqual([]);
    expect([...asked].sort()).toEqual(["customers", "shops"]); // not regions: that is what customers would need
    now = read("customers", "shops", "visits");
    expect(texts(d, "SELECT * FROM orders o JOIN |", now)).toEqual(["customers cus ON o.customer_id = cus.id", "shops sho ON o.shop_id = sho.id"]);
    expect(texts(d, "SELECT * FROM customers c JOIN |", now)).toEqual(["orders ord ON c.id = ord.customer_id", "visits vis ON c.id = vis.customer_id"]);
  });
  it("a key read later joins the tables read before it", () => {
    const { idx, read } = byName("pg", { fct_sales: "id* customer_key", dim_customer: "customer_key* name:text" });
    texts("pg", "SELECT * FROM fct_sales s JOIN |", idx);
    texts("pg", "SELECT * FROM fct_sales s JOIN |", read("fct_sales"));
    expect(texts("pg", "SELECT * FROM fct_sales s JOIN |", read("dim_customer"))).toEqual(["dim_customer dc ON s.customer_key = dc.customer_key"]);
  });
  it("no keystroke works the names of thousands of tables out: they say nothing until the slices are done", async () => {
    const tables: Tables = { customers: "id*", orders: "id* customer_id" };
    for (let i = 0; i < 2500; i++) tables[`t${i}`] = "id* a b c";
    const idx = schema("pg", tables, [["t1", "a", "customers", "id"]]);
    expect(texts("pg", "SELECT * FROM customers c JOIN |", idx)).toEqual([expect.stringContaining("ON c.id = ")]);
    await warmJoins(idx);
    expect(texts("pg", "SELECT * FROM customers c JOIN |", idx)).toHaveLength(2);
    // A schema that was replaced meanwhile is left alone.
    const other = schema("pg", tables);
    await warmJoins(other, () => false);
    expect(joinGraph(other).targets("customer_id", "bigint")).toEqual([]);
  });
});

describe("where it stops", () => {
  it("MySQL's STRAIGHT_JOIN is a join after a table, and a modifier after SELECT", () => {
    const idx = schema("mySql", SHOP, SHOP_FKS);
    expect(texts("mySql", "SELECT * FROM orders o STRAIGHT_JOIN |", idx)[0]).toBe("customers cus ON o.customer_id = cus.id");
    expect(columns("mySql", "SELECT STRAIGHT_JOIN | FROM orders o", idx)).toContain("o.customer_id");
  });
  it("MERGE and UPDATE join their own table", () => {
    const idx = schema("tsql", SHOP, SHOP_FKS);
    expect(texts("tsql", "MERGE INTO order_lines AS t USING products AS s ON |", idx)).toEqual(["s.id = t.product_id"]);
    expect(texts("mySql", "UPDATE orders o JOIN |", schema("mySql", SHOP, SHOP_FKS))[0]).toBe("customers cus ON o.customer_id = cus.id");
  });
  it("SQL Server: the MERGE of a join hint starts no statement, and FOR SYSTEM_TIME FROM no list of tables", () => {
    const idx = schema("tsql", SHOP, SHOP_FKS);
    for (const join of ["INNER MERGE JOIN", "LEFT MERGE JOIN", "INNER HASH JOIN", "LEFT OUTER LOOP JOIN"]) {
      expect(texts("tsql", `SELECT * FROM orders o ${join} |`, idx)[0], join).toBe("customers cus ON o.customer_id = cus.id");
      expect(texts("tsql", `SELECT * FROM orders o ${join} customers c ON |`, idx)[0], join).toBe("c.id = o.customer_id");
    }
    expect(texts("tsql", "SELECT * FROM orders FOR SYSTEM_TIME FROM '2020' TO '2021' o JOIN |", idx)[0]).toBe("customers cus ON o.customer_id = cus.id");
  });
  it("a schema whose every key has one name is worked out with a few looks at each table", () => {
    // 6-13 s for 5,000 tables before (review 2026-12-16): every table's column was compared with every table's key.
    const reads = (n: number, columns: (i: number) => string) => {
      const tables: Tables = {};
      for (let i = 0; i < n; i++) tables[`entity${i}_rec`] = columns(i);
      const idx = schema("pg", tables), count = countReads(idx.objects, "columns"), g = new JoinGraph(idx);
      g.finish();
      return count.reads;
    };
    for (const columns of [() => "row_id* parent_row_id a b", (i: number) => `row_id${i}* parent_x a b`]) expect(reads(5000, columns)).toBeLessThan(10 * 5000); // 4; 5,003 before
  }, 30_000);
  it.each([1, 2, 3])("forty CTEs that read one another %s times over are each read once", (refs) => {
    const ctes = ["c0 AS (SELECT o.id, o.customer_id FROM orders o)"];
    for (let i = 1; i < 40; i++) ctes.push(`c${i} AS (SELECT x0.id, x${Math.min(1, refs - 1)}.customer_id FROM ${Array.from({ length: refs }, (_, k) => `c${i - 1} x${k}${k ? " ON x0.id = x0.id" : ""}`).join(" JOIN ")})`);
    // Seconds for forty before: each was read again for every one that names it. Twelve cost 3.6 times six here, 6 to 124 then.
    const reads = (n: number) => {
      const idx = schema("pg", SHOP, SHOP_FKS); // its own: what a query shows is kept with the schema
      const sql = `WITH ${ctes.slice(0, n).join(",\n")}\nSELECT * FROM c${n - 1} x JOIN `;
      const count = countReads(getStream(sql, "pg").code, "kind");
      expect(texts("pg", `${sql}|`, idx)).toContain("customers cus ON x.customer_id = cus.id"); // through all of them
      return count.reads;
    };
    expect(reads(12)).toBeLessThan(4.5 * reads(6));
    reads(40);
  });
  it("of a table with ten thousand children a JOIN reads the columns of some", () => {
    const tables: Tables = { customers: "id*" }, fks: Fk[] = [];
    for (let i = 0; i < 10_000; i++) { tables[`t${i}`] = "id* customer_id amount x y"; fks.push([`t${i}`, "customer_id", "customers", "id"]); }
    const idx = schema("pg", tables, fks);
    const sql = "SELECT q.amount, z.x FROM t5 c JOIN t6 b ON b.customer_id = c.customer_id JOIN t7 g ON true JOIN |";
    texts("pg", sql, idx);
    const count = countReads(idx.objects, "columns");
    texts("pg", `${sql} `, idx);
    expect(count.reads).toBeLessThan(1_500); // 1,092; 11,092 before, 160-180 ms
  }, 30_000);
  it("a table with thousands of children lists a bounded number, and the statement's own first", () => {
    const tables: Tables = { customers: "id*" }, fks: Fk[] = [];
    for (let i = 0; i < 3000; i++) { tables[`t${i}`] = "id* customer_id amount"; fks.push([`t${i}`, "customer_id", "customers", "id"]); }
    const idx = schema("pg", tables, fks);
    const count = countReads(idx.objects, "columns");
    const rows = texts("pg", "SELECT t2999.amount FROM customers c JOIN |", idx);
    expect(rows).toHaveLength(120);
    expect(rows[0]).toBe("t2999 ON c.id = t2999.customer_id");
    expect(count.reads).toBeLessThan(1_500); // 962
  });
});
