// Completion Phase 2 slice C6, tier 1: the columns of a table in another database of the connection, from that database's
// index, in every place that reads a table's columns; never this database's table of the same name. Tier 2:
// OtherDatabaseCompletionTests.cs, the same cases.
import { describe, expect, it } from "vitest";
import type { Dialect, SnapColumn, SnapFk, SnapObject } from "../../../ipc/contract";
import { columnChoices } from "../../columnPicker";
import { expandWildcardAtOffset } from "../../expandWildcard";
import { tier1SignatureHelp } from "../../signature";
import { readPending } from "../../statementDetails";
import { complete } from "../complete";
import { buildSchemaIndex } from "../schemaIndex";
import { resolveObjectAt } from "../sqlText";
import type { SchemaIndex } from "../types";
import { at } from "./fixture";

const col = (name: string, ordinal: number): SnapColumn => ({ name, type: "int", nullable: ordinal > 1, identity: false, computed: false, pk: ordinal === 1, ordinal });
const N = (d: Dialect, s: string) => (d === "oracle" ? s.toUpperCase() : s);
const schemaOf = (d: Dialect, db: string) => (d === "tsql" ? "dbo" : d === "mySql" || d === "clickHouse" ? db : d === "oracle" ? "APP" : d === "pg" || d === "cockroachDb" ? "public" : "main");

/** shop.orders (id, total) and crm.orders (id, region), crm.leads (lead_id, score) → crm.orders; `read` false: crm is not read yet. */
function shop(d: Dialect, read = true): { idx: SchemaIndex; crm: SchemaIndex; asked: string[] } {
  const asked: string[] = [];
  const build = (db: string, tables: Record<string, string[]>, fks: SnapFk[] = []) => {
    const objects: SnapObject[] = Object.entries(tables).map(([name, cols], i) => ({ id: i + 1, schema: schemaOf(d, db), name: N(d, name), kind: "table", columns: cols.map((c, k) => col(N(d, c), k + 1)) }));
    const idx = buildSchemaIndex({ profileId: "p", database: db, status: "fresh", objects, fks }, d, ["shop", "crm"], "APP");
    idx.otherDatabase = (name) => { asked.push(name); return name === "crm" ? (read ? crm : null) : undefined; };
    return idx;
  };
  // Object ids are per database: crm's 1 and 2 are not shop's.
  const crm: SchemaIndex = build("crm", { orders: ["id", "region"], leads: ["lead_id", "score"] }, [{ name: "fk_leads", parent: 2, referenced: 1, columns: [{ parent: "score", referenced: "id" }] }]);
  return { idx: build("shop", { orders: ["id", "total"], invoices: ["inv_id", "order_id"] }, [{ name: "fk_inv", parent: 2, referenced: 1, columns: [{ parent: "order_id", referenced: "id" }] }]), crm, asked };
}

const run = (d: Dialect, sql: string, idx: SchemaIndex, usage?: Map<string, number>) => {
  const { text, offset } = at(sql);
  return complete({ text, offset, dialect: d, schema: idx, autoAlias: false, usage });
};
const columns = (d: Dialect, sql: string, idx = shop(d).idx) => run(d, sql, idx).items.filter((i) => i.kind === "column").map((i) => i.label).sort();

/** crm's tables as each engine writes them from shop. */
const WRITTEN: [Dialect, string][] = [
  ["tsql", "crm.dbo."], ["tsql", "crm.."], ["tsql", "CRM.[dbo]."], ["mySql", "crm."], ["mySql", "`crm`."], ["clickHouse", "crm."], ["cockroachDb", "crm.public."], ["cockroachDb", "crm."], ["cockroachDb", "CRM."],
];

describe("columns of a table in another database", () => {
  it.each(WRITTEN)("%s: %sleads", (d, q) => {
    const leads = ["lead_id", "score"];
    expect(columns(d, `SELECT a.| FROM ${q}leads a`)).toEqual(leads);
    expect(columns(d, `SELECT * FROM ${q}leads a WHERE |`)).toEqual(["a.lead_id", "a.score"]);
    expect(columns(d, `SELECT * FROM ${q}leads WHERE |`)).toEqual(leads);
    expect(columns(d, `SELECT ${q}leads.| FROM ${q}leads`)).toEqual(leads);
    expect(columns(d, `SELECT ${q}leads.|`)).toEqual(leads);
    expect(columns(d, `SELECT * FROM orders o JOIN ${q}leads a ON |`)).toEqual(["a.lead_id", "a.score", "o.id", "o.total"]);
    expect(columns(d, `INSERT INTO ${q}leads (|`)).toEqual(leads);
    expect(columns(d, `UPDATE ${q}leads SET |`)).toEqual(leads);
    // The name this database has too.
    expect(columns(d, `SELECT a.| FROM ${q}orders a`)).toEqual(["id", "region"]);
    expect(columns(d, `INSERT INTO ${q}orders (|`)).toEqual(["id", "region"]);

    const { idx, crm } = shop(d);
    const sql = (s: string) => at(s);
    const hover = sql(`SELECT a.sco|re FROM ${q}leads a`);
    expect(resolveObjectAt(hover.text, hover.offset, d, idx)).toMatchObject({ column: { name: "score" }, elsewhere: crm });
    const table = sql(`SELECT * FROM ${q}ord|ers`);
    const r = resolveObjectAt(table.text, table.offset, d, idx);
    expect(r?.object?.columns?.map((c) => c.name)).toEqual(["id", "region"]);
    expect(r?.elsewhere).toBe(crm);
    const local = sql("SELECT * FROM ord|ers");
    expect(resolveObjectAt(local.text, local.offset, d, idx)?.elsewhere).toBeUndefined();
    const pick = sql(`SELECT | FROM ${q}leads`), pickInto = sql(`INSERT INTO ${q}leads (|`), hint = sql(`INSERT INTO ${q}leads VALUES (|`);
    expect(columnChoices(pick.text, pick.offset, d, idx)?.groups.map((g) => [g.label, g.columns.length])).toEqual([[d === "tsql" ? "crm.dbo.leads" : d === "cockroachDb" ? "crm.public.leads" : "crm.leads", 2]]);
    expect(columnChoices(pickInto.text, pickInto.offset, d, idx)?.groups[0].columns).toHaveLength(2);
    expect(tier1SignatureHelp(hint.text, hint.offset, d, idx)?.parameters).toHaveLength(2);
    expect(expandWildcardAtOffset(`SELECT * FROM ${q}leads`, 7, d, idx)?.text.toLowerCase()).toContain("score");
  });

  it.each([["tsql", "crm.dbo.orders", "shop.dbo.orders", "crm.dbo.orders"], ["mySql", "crm.orders", "shop.orders", "crm.orders"], ["clickHouse", "crm.orders", "shop.orders", "crm.orders"],
    ["cockroachDb", "crm.orders", "shop.public.orders", "crm.public.orders"]] as const)("%s: two tables of one name never mix", (d, other, mine, theirs) => {
    const { idx } = shop(d);
    // CockroachDB: the longer name is the first table's where that one is written with fewer names before it.
    const both = (joined: string) => (d === "cockroachDb" ? `${other}${joined}orders` : `orders${joined}${other}`);
    const items = run(d, `SELECT * FROM ${both(" JOIN ")} ON |`, idx).items.filter((i) => i.kind === "column");
    expect(items.map((i) => i.label).sort()).toEqual([`${mine}.id`, `${mine}.total`, `${theirs}.id`, `${theirs}.region`].sort());
    for (const i of items) expect(i.insertText ?? i.label).toBe(i.label);
    expect(columns(d, `SELECT ${other}.| FROM ${both(", ")}`)).toEqual(["id", "region"]);
    const pick = at(`SELECT | FROM ${both(", ")}`);
    expect(columnChoices(pick.text, pick.offset, d, idx)?.groups.flatMap((g) => g.columns.map((c) => c.insert)).sort()).toEqual([`${mine}.id`, `${mine}.total`, `${theirs}.id`, `${theirs}.region`].sort());
    expect(expandWildcardAtOffset(`SELECT * FROM ${both(", ")}`, 7, d, idx)).toBeNull(); // `orders.id` would be ambiguous
  });

  it("CockroachDB: a table named as one before it in the list, written longer, is offered no columns: they would be the first one's", () => {
    const { idx } = shop("cockroachDb");
    const listed = (from: string) => run("cockroachDb", `SELECT | FROM ${from}`, idx).items.filter((i) => i.kind === "column" && i.label.includes(".")).map((i) => i.label).sort();
    expect(listed("orders, crm.orders")).toEqual(["shop.public.orders.id", "shop.public.orders.total"]);
    expect(listed("shop.public.orders, crm.public.orders")).toHaveLength(4);
    expect(listed("orders o, crm.orders")).toEqual(["o.id", "o.total", "orders.id", "orders.region"]);
    // Also where the first one is read again further in.
    const inner = run("cockroachDb", "SELECT 1 FROM orders, crm.orders WHERE 1 IN (SELECT 1 FROM orders WHERE |)", idx).items.filter((i) => i.kind === "column").map((i) => i.label);
    expect(inner.filter((l) => l.startsWith("crm"))).toEqual([]);
  });

  it("MySQL: a full name past a CTE or a derived table of its last name is that one's, and is not offered", () => {
    const { idx } = shop("mySql");
    for (const sql of ["WITH orders AS (SELECT 1 AS n) SELECT 1 FROM crm.orders WHERE EXISTS (SELECT 1 FROM orders WHERE |)", "SELECT 1 FROM crm.orders WHERE EXISTS (SELECT 1 FROM (SELECT 1 AS n) orders WHERE |)",
      "SELECT 1 FROM crm.orders WHERE EXISTS (SELECT 1 FROM (SELECT 1 AS n) orders WHERE EXISTS (SELECT 1 FROM leads orders WHERE |))"])
      expect(run("mySql", sql, idx).items.filter((i) => i.kind === "column" && /id|region/.test(i.label)), sql).toEqual([]);
  });

  it("JOIN … ON writes a foreign key only between tables of one database", () => {
    const fk = (sql: string) => run("mySql", sql, shop("mySql").idx).items.filter((i) => i.detail?.startsWith("FK ")).map((i) => i.label);
    expect(fk("SELECT * FROM crm.orders o JOIN crm.leads l ON |")).toEqual(["l.score = o.id"]);
    expect(fk("SELECT * FROM orders o JOIN invoices i ON |")).toEqual(["i.order_id = o.id"]);
    // Ids 1 and 2 exist in both: shop.orders and crm.leads have no key between them.
    expect(fk("SELECT * FROM orders o JOIN crm.leads l ON |")).toEqual([]);
  });

  it("a use counts for the database's own table and column, so neither raises the other's rank", () => {
    const { idx } = shop("mySql");
    const key = (sql: string, label: string) => { const i = run("mySql", sql, idx).items.find((x) => x.label === label)!; return i.usageKey ?? i.label.toLowerCase(); };
    expect(key("SELECT a.| FROM crm.orders a", "id")).toBe("crm.orders.id");
    expect(key("SELECT a.| FROM orders a", "id")).toBe("id");
    expect(key("SELECT * FROM crm.|", "orders")).toBe("crm.orders");
    expect(key("SELECT * FROM |", "orders")).toBe("orders");
    const first = (usage: Map<string, number>) => run("mySql", "SELECT * FROM crm.|", idx, usage).items.filter((i) => i.kind === "table")[0].label;
    expect(first(new Map([["orders", 50]]))).toBe("leads"); // a use of shop's orders
    expect(first(new Map([["crm.orders", 50]]))).toBe("orders");
  });

  it("ClickHouse and CockroachDB list another database's tables after its name", () => {
    expect(run("clickHouse", "SELECT * FROM crm.|", shop("clickHouse").idx).items.map((i) => i.label)).toEqual(expect.arrayContaining(["orders", "leads"]));
    const crdb = run("cockroachDb", "SELECT * FROM crm.|", shop("cockroachDb").idx).items;
    expect(crdb.map((i) => i.label)).toEqual(expect.arrayContaining(["public", "leads"]));
    expect(run("cockroachDb", "SELECT * FROM crm.public.|", shop("cockroachDb").idx).items.map((i) => i.label)).toContain("leads");
  });
});

describe("a database not read yet", () => {
  it.each([["tsql", "crm.dbo."], ["mySql", "crm."], ["clickHouse", "crm."], ["cockroachDb", "crm.public."], ["cockroachDb", "crm."]] as const)("%s: %s is named as unread, and nothing is offered for it", (d, q) => {
    const { idx } = shop(d, false);
    for (const sql of [`SELECT a.| FROM ${q}orders a`, `SELECT * FROM ${q}orders WHERE |`, `INSERT INTO ${q}orders (|`, `UPDATE ${q}orders SET |`, `SELECT ${q}orders.|`]) {
      const r = run(d, sql, idx);
      expect(r.unread, sql).toEqual(["crm"]);
      expect(r.items.filter((i) => i.kind === "column"), sql).toEqual([]);
    }
    // Beside a table of this database: its columns, and the note.
    const both = run(d, `SELECT * FROM orders o JOIN ${q}leads a ON |`, idx);
    expect(both.unread).toEqual(["crm"]);
    expect(both.items.filter((i) => i.kind === "column").map((i) => i.label).sort()).toEqual(["o.id", "o.total"]);
    expect(run(d, "SELECT * FROM crm.|", idx).unread).toEqual(["crm"]); // its tables
    // Where no column belongs, or another alias is meant: no note.
    expect(run(d, `SELECT o.| FROM orders o JOIN ${q}leads a ON 1 = 1`, idx).unread).toBeUndefined();
    expect(run(d, `SELECT * FROM ${q}leads a JOIN |`, idx).unread).toBeUndefined();
  });

  it("a name that is no database of the connection is none: no note, and nothing is asked for", () => {
    for (const [d, q] of [["tsql", "nowhere.dbo."], ["mySql", "nowhere."], ["clickHouse", "nowhere."], ["cockroachDb", "nowhere."], ["cockroachDb", "nowhere.public."]] as const) {
      const { idx, asked } = shop(d, false);
      const r = run(d, `SELECT * FROM ${q}orders a WHERE |`, idx);
      expect(r.unread, d).toBeUndefined();
      expect(r.items.some((i) => i.kind === "column"), d).toBe(false);
      expect(asked, d).toEqual([]);
    }
  });

  it("MySQL's information_schema, performance_schema and sys come with tier 2's catalog: never read as a database", () => {
    const { idx, asked } = shop("mySql", false);
    idx.databases.push("information_schema", "performance_schema", "sys");
    for (const db of ["information_schema", "INFORMATION_SCHEMA", "performance_schema", "sys"]) expect(run("mySql", `SELECT t.| FROM ${db}.tables t`, idx).unread, db).toBeUndefined();
    expect(asked).toEqual([]);
  });
});

describe("engines without cross-database names offer nothing wrong", () => {
  // PostgreSQL refuses the name ("cross-database references are not implemented"), Oracle has schemas and database links,
  // and what SQLite and DuckDB attach is in no snapshot.
  it.each([["pg", "crm.public.orders"], ["pg", "crm.orders"], ["oracle", "crm.app.orders"], ["sqlite", "crm.orders"], ["duckDb", "crm.main.orders"], ["duckDb", "crm.orders"]] as const)("%s: %s", (d, name) => {
    const { idx, asked } = shop(d);
    for (const sql of [`SELECT a.| FROM ${name} a`, `SELECT * FROM ${name} a WHERE |`, `INSERT INTO ${name} (|`]) {
      const r = run(d, sql, idx);
      expect(r.items.filter((i) => i.kind === "column"), sql).toEqual([]);
      expect(r.unread, sql).toBeUndefined();
    }
    const { text, offset } = at(`SELECT * FROM ${name.slice(0, -2)}|${name.slice(-2)}`);
    expect(resolveObjectAt(text, offset, d, idx)).toBeNull();
    expect(expandWildcardAtOffset(`SELECT * FROM ${name}`, 7, d, idx)).toBeNull();
    expect(asked).toEqual([]);
  });
});

// The review of C6 (2026-12-16): each case failed before its fix, but for those that say "still".
describe("review fixes", () => {
  const ENGINES: [Dialect, string][] = [["tsql", "crm.dbo."], ["mySql", "crm."], ["clickHouse", "crm."], ["cockroachDb", "crm."], ["pg", ""], ["oracle", ""], ["sqlite", ""], ["duckDb", ""]];
  const lower = (xs: string[]) => xs.map((x) => x.toLowerCase());

  it.each(ENGINES)("%s: the same table in a subquery and around it keeps its short names", (d, q) => {
    for (const sql of ["SELECT * FROM orders WHERE id IN (SELECT | FROM orders)", "UPDATE orders SET total = (SELECT | FROM orders)", "SELECT * FROM invoices WHERE EXISTS (SELECT 1 FROM orders WHERE |)"]) {
      const got = lower(columns(d, sql));
      expect(got.filter((c) => c.split(".").length > 2), sql).toEqual([]);
      expect(got.some((c) => c === "id" || c === "orders.id"), sql).toBe(true);
    }
    for (const sql of ["SELECT * FROM orders WHERE id IN (SELECT | FROM orders)", `SELECT * FROM ${schemaOf(d, "shop")}.orders WHERE id IN (SELECT | FROM orders)`, "SELECT * FROM orders WHERE id = (SELECT MIN(|) FROM orders)", "DELETE FROM orders WHERE id IN (SELECT | FROM orders)"])
      expect(lower(columns(d, sql)), sql).toEqual(["id", "total"]);
    expect(lower(columns(d, "WITH c AS (SELECT 1 AS a, 2 AS b FROM orders) SELECT * FROM c WHERE a IN (SELECT | FROM c)"))).toEqual(["a", "b"]);
    if (!q) return;
    // Another database's table of the name around it: the inner one is meant by the short name, the outer one only by its full one.
    const got = columns(d, `SELECT * FROM ${q}orders WHERE id IN (SELECT | FROM orders)`);
    expect(got).toEqual([...(d === "tsql" ? ["crm.dbo.orders.id", "crm.dbo.orders.region"] : d === "cockroachDb" ? ["crm.public.orders.id", "crm.public.orders.region"] : ["crm.orders.id", "crm.orders.region"]), "orders.id", "orders.total"]);
    // Side by side: still each by its full name.
    expect(columns(d, `SELECT | FROM orders, ${q}orders`).every((c) => c.split(".").length > 2)).toBe(true);
  });

  it("SQL Server: a linked server's table is never this server's, and starts no read", () => {
    const { idx, asked } = shop("tsql");
    for (const t of ["LINK.crm.dbo.leads", "LINK.shop.dbo.orders", "LINK.crm..leads", "LINK...orders", "[LINK].[crm].[dbo].[leads]"]) {
      for (const sql of [`SELECT a.| FROM ${t} a`, `SELECT * FROM ${t} a WHERE |`, `INSERT INTO ${t} (|`, `SELECT ${t}.|`, `SELECT ${t}.| FROM ${t}`, `CREATE INDEX ix ON ${t} (|`]) {
        const r = run("tsql", sql, idx);
        expect(r.items.filter((i) => i.kind === "column").map((i) => i.label), sql).toEqual([]);
        expect(r.unread, sql).toBeUndefined();
      }
      expect(expandWildcardAtOffset(`SELECT * FROM ${t}`, 7, "tsql", idx), t).toBeNull();
      const pick = at(`SELECT | FROM ${t}`), hint = at(`INSERT INTO ${t} VALUES (|`), hover = at(`SELECT * FROM ${t.slice(0, -2)}|${t.slice(-2)}`), col5 = at(`SELECT LINK.crm.dbo.leads.sco|re FROM orders`);
      expect(columnChoices(pick.text, pick.offset, "tsql", idx), t).toBeNull();
      expect(tier1SignatureHelp(hint.text, hint.offset, "tsql", idx), t).toBeNull();
      expect(resolveObjectAt(hover.text, hover.offset, "tsql", idx), t).toBeNull();
      expect(resolveObjectAt(col5.text, col5.offset, "tsql", idx)).toBeNull();
    }
    expect(asked).toEqual([]);
    // Beside a table here: that one's columns.
    expect(columns("tsql", "SELECT * FROM orders o JOIN LINK.crm.dbo.leads a ON |", idx)).toEqual(["o.id", "o.total"]);
  });

  it.each([["tsql", "crm.dbo."], ["mySql", "crm."], ["clickHouse", "crm."], ["cockroachDb", "crm."]] as const)("%s: `*` over a UNION reads its first branch alone", (d, q) => {
    const { idx, asked } = shop(d);
    const union = `SELECT * FROM orders UNION ALL SELECT * FROM ${q}leads UNION ALL SELECT * FROM ${q}orders`;
    expect(columns(d, `SELECT d.| FROM (${union}) d`, idx)).toEqual(["id", "total"]);
    expect(columns(d, `WITH d AS (${union}) SELECT d.| FROM d`, idx)).toEqual(["id", "total"]);
    expect(asked).toEqual([]);
  });

  it("CockroachDB: * of `shop.orders` in the database shop is shop.public.orders", () => {
    const { idx } = shop("cockroachDb");
    expect(expandWildcardAtOffset("SELECT * FROM shop.orders", 7, "cockroachDb", idx)?.text).toBe("id, total");
    expect(expandWildcardAtOffset("SELECT * FROM shop.public.orders", 7, "cockroachDb", idx)?.text).toBe("id, total");
  });

  it("* of one table expands beside two others that share a name", () => {
    const { idx } = shop("mySql");
    const sql = "SELECT i.* FROM orders, crm.orders, invoices i";
    expect(expandWildcardAtOffset(sql, sql.indexOf("*"), "mySql", idx)?.text).toBe("i.inv_id, i.order_id");
    const both = "SELECT orders.* FROM orders, crm.orders, invoices i";
    expect(expandWildcardAtOffset(both, both.indexOf("*"), "mySql", idx)).toBeNull(); // still: either one
  });
});

// Review round 2 (2026-12-16). What each name in a nested statement means is nestedNames.test.ts.
describe("review fixes, round 2", () => {
  /** SQL Server, the same cases as OtherDatabaseCompletionTests.Targets_and_linked_servers. */
  const BOTH = ["crm.dbo.orders.id", "crm.dbo.orders.region", "shop.dbo.orders.id", "shop.dbo.orders.total"];
  it.each<[string, string[]]>([
    // A target's bare name is this database's table, whatever its FROM names.
    ["UPDATE orders SET | FROM crm.dbo.orders", ["id", "total"]],
    ["UPDATE orders SET total = | FROM crm.dbo.orders", BOTH],
    ["DELETE orders FROM crm.dbo.orders WHERE |", BOTH],
    ["UPDATE o SET | FROM crm.dbo.orders o", ["id", "region"]],
    ["UPDATE orders SET | FROM dbo.orders", ["id", "total"]],
    ["UPDATE orders SET | FROM LINK.shop.dbo.orders", ["id", "total"]],
    ["UPDATE orders SET total = | FROM LINK.shop.dbo.orders", ["dbo.orders.id", "dbo.orders.total"]],
    // A linked server's table beside, around and inside this server's one of the name.
    ["SELECT * FROM orders JOIN LINK.shop.dbo.orders ON |", ["dbo.orders.id", "dbo.orders.total"]],
    ["SELECT * FROM LINK.shop.dbo.orders WHERE EXISTS (SELECT 1 FROM orders WHERE |)", ["orders.id", "orders.total"]],
    ["SELECT * FROM orders WHERE EXISTS (SELECT 1 FROM LINK.shop.dbo.orders WHERE |)", ["dbo.orders.id", "dbo.orders.total"]],
    ["SELECT shop.dbo.orders.| FROM orders, LINK.shop.dbo.orders", ["id", "total"]],
    ["SELECT LINK.shop.dbo.orders.| FROM orders, LINK.shop.dbo.orders", []],
    ["SELECT LINK.shop.dbo.orders.| FROM orders", []],
  ])("SQL Server: %s", (sql, want) => expect(columns("tsql", sql)).toEqual(want));

  it("a statement's databases are all named before the first is asked for", () => {
    const { idx } = shop("mySql");
    const calls: string[] = [];
    idx.databases.push("third");
    idx.namesDatabases = (dbs) => calls.push(`names ${dbs.join(" ")}`);
    idx.otherDatabase = (db) => { calls.push(db); return null; };
    run("mySql", "SELECT | FROM orders, crm.orders, third.t, shop.invoices", idx);
    expect(calls[0]).toBe("names crm third");
    expect(calls.slice(1).sort().filter((c, i, a) => a.indexOf(c) === i)).toEqual(["crm", "third"]);
  });
});

describe("another database sent by name (completion Phase 2 slice 7b)", () => {
  it.each(WRITTEN)("%s: %sleads waits for that database's columns, and lists them when they are in", async (d, q) => {
    const { idx, crm } = shop(d);
    const whole = new Map(crm.objects.map((o) => [o, o.columns!]));
    const asked = new Set<SnapObject>();
    for (const o of crm.objects) Object.assign(o, { detailCount: o.columns!.length, columns: undefined });
    const fill = () => { for (const o of asked) o.columns = whole.get(o); asked.clear(); };
    crm.details = { want: (objects) => { for (const o of objects) asked.add(o); }, error: () => undefined, load: async (objects) => { for (const o of objects) asked.add(o); fill(); return undefined; } };
    for (const sql of [`SELECT a.| FROM ${q}leads a`, `SELECT * FROM ${q}leads WHERE |`, `INSERT INTO ${q}leads (|`, `UPDATE ${q}leads SET |`]) {
      for (const o of crm.objects) o.columns = undefined;
      const first = run(d, sql, idx);
      expect(first.pending, sql).toMatchObject([{ what: "columns" }]);
      expect(first.pending![0].name).toContain("crm.");
      expect([...asked].map((o) => o.name)).toEqual(["leads"]);
      fill();
      expect(columns(d, sql, idx).map((c) => c.split(".").pop()), sql).toEqual(["lead_id", "score"]);
      expect(run(d, sql, idx).pending).toBeUndefined();
    }
    // * expansion, the column picker and hover read them first.
    for (const o of crm.objects) o.columns = undefined;
    const text = `SELECT * FROM ${q}leads`;
    expect(expandWildcardAtOffset(text, 7, d, idx)).toBeNull();
    expect(await readPending(text, [7], d, () => idx)).toBeUndefined();
    expect(expandWildcardAtOffset(text, 7, d, idx)?.text).toBe("lead_id, score");
    expect(columnChoices(text, 7, d, idx)!.groups[0].columns.map((c) => c.name)).toEqual(["lead_id", "score"]);
  });
});
