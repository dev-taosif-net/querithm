// Join intelligence (completion Phase 2 slice 3): what JOIN and ON offer on every engine, from declared keys, the user's
// own links, the names, a link table between two, and the columns of CTEs, derived and temporary tables.
import { describe, expect, it } from "vitest";
import type { Dialect, IndexInfo, SnapFk, SnapObject } from "../../../ipc/contract";
import { expandSnippet } from "../../../../scripts/bench/completion/judge";
import { complete } from "../complete";
import { joinGraph, singular, typeFamily, warmJoins, wordsOf } from "../joinGraph";
import { aliasReads } from "../joins";
import { buildSchemaIndex } from "../schemaIndex";
import type { DeclaredJoin, SchemaIndex } from "../types";
import { at } from "./fixture";

const DIALECTS: Dialect[] = ["tsql", "pg", "mySql", "oracle", "sqlite", "duckDb", "clickHouse", "cockroachDb"];
const SCHEMA: Record<Dialect, string> = { tsql: "dbo", pg: "public", mySql: "shop", oracle: "APP", sqlite: "main", duckDb: "main", clickHouse: "shop", cockroachDb: "public" };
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
      "order_lines ol ON o.id = ol.order_id\nJOIN products pro ON ol.product_id = pro.id",
    ]);
    expect(texts(d, "SELECT * FROM shipments s JOIN |", shop)).toEqual(["order_lines ol ON s.order_id = ol.order_id AND s.line_no = ol.line_no"]);
  });

  it("JOIN: a self reference in both directions, and the one the alias reads as first", () => {
    expect(texts(d, "SELECT * FROM employees e JOIN |", shop)).toEqual(["employees emp ON e.manager_id = emp.id", "employees emp ON e.id = emp.manager_id"]);
    expect(texts(d, "SELECT e.name FROM employees m JOIN |", shop)[0]).toBe("employees e ON m.id = e.manager_id");
    expect(texts(d, "SELECT * FROM employees e JOIN employees m ON |", shop)[0]).toBe("m.id = e.manager_id");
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
  it("a table with thousands of children lists a bounded number, and the statement's own first", () => {
    const tables: Tables = { customers: "id*" }, fks: Fk[] = [];
    for (let i = 0; i < 3000; i++) { tables[`t${i}`] = "id* customer_id amount"; fks.push([`t${i}`, "customer_id", "customers", "id"]); }
    const idx = schema("pg", tables, fks);
    const t0 = performance.now();
    const rows = texts("pg", "SELECT t2999.amount FROM customers c JOIN |", idx);
    expect(rows).toHaveLength(120);
    expect(rows[0]).toBe("t2999 ON c.id = t2999.customer_id");
    expect(performance.now() - t0).toBeLessThan(2000);
  });
});
