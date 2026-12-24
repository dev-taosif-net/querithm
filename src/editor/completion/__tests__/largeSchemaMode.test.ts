// Completion Phase 2 slice 7: a schema sent by name (SchemaSnapshot.namesOnly), every engine. What reads an object's columns,
// parameters or indexes says they are not there yet and asks for them, and lists them once they came; never "no columns".
import { describe, expect, it } from "vitest";
import type { Dialect, SnapColumn, SnapFk, SnapObject } from "../../../ipc/contract";
import { detailsPending } from "../../../ipc/snapObject";
import { DIALECT_LIST } from "../../../engines";
import { columnChoices } from "../../columnPicker";
import { expandAllWildcards, expandWildcardAtOffset } from "../../expandWildcard";
import { tier1SignatureHelp } from "../../signature";
import { pendingAt, readPending } from "../../statementDetails";
import { complete, objectDescription } from "../complete";
import { buildSchemaIndex } from "../schemaIndex";
import { resolveObjectAt } from "../sqlText";
import type { SchemaIndex } from "../types";
import { at } from "./fixture";

const N = (d: Dialect, s: string) => (d === "oracle" ? s.toUpperCase() : s);
const schemaOf = (d: Dialect) => (d === "tsql" ? "dbo" : d === "mySql" || d === "clickHouse" || d === "cql" ? "shop" : d === "oracle" ? "APP" : d === "pg" || d === "cockroachDb" ? "public" : "main");
const DETAILS = ["columns", "params", "indexes", "members", "comment"] as const;

/** orders (id, customer_id, total), customers (id, name), big (a view), pay(a, b): by name, and how their details arrive. */
function byName(d: Dialect) {
  const col = (name: string, i: number): SnapColumn => ({ name: N(d, name), type: "int", nullable: i > 0, identity: false, computed: false, pk: i === 0, ordinal: i + 1 });
  const table = (id: number, name: string, cols: string[], kind: SnapObject["kind"] = "table"): SnapObject => ({
    id, schema: schemaOf(d), name: N(d, name), kind, columns: cols.map(col), params: [], indexes: kind === "table" ? [{ name: N(d, `ix_${name}`), columns: [N(d, cols[1])], isPrimary: false, isUnique: false }] : [], comment: `about ${name}`,
  });
  const prm = (name: string, ordinal: number) => ({ name: N(d, d === "tsql" ? `@${name}` : name), type: "int", ordinal, output: false, hasDefault: false });
  const full: SnapObject[] = [
    table(1, "orders", ["id", "customer_id", "total"]), table(2, "customers", ["id", "name"]), table(3, "big", ["id", "total"], "view"),
    { id: 4, schema: schemaOf(d), name: N(d, "pay"), kind: "proc", columns: [], params: [prm("a", 1), prm("b", 2)], indexes: [] },
    { id: 5, schema: schemaOf(d), name: N(d, "bare"), kind: "sequence" },
  ];
  const fks: SnapFk[] = [{ name: "fk_orders", parent: 1, referenced: 2, columns: [{ parent: N(d, "customer_id"), referenced: N(d, "id") }] }];
  const sent = full.map((o): SnapObject => {
    const { id, schema, name, kind } = o;
    return { id, schema, name, kind, ...(o.columns ? { detailCount: o.columns.length || o.params!.length } : {}) };
  });
  const idx = buildSchemaIndex({ profileId: "p", database: "shop", status: "fresh", namesOnly: true, objects: sent, fks }, d, ["shop"], "APP");
  const asked = new Set<SnapObject>();
  let failure: string | undefined;
  const fill = () => { for (const o of asked) for (const k of DETAILS) Object.assign(o, { [k]: full.find((f) => f.id === o.id)![k] }); asked.clear(); };
  idx.details = {
    want: (objects) => { for (const o of objects) if (detailsPending(o)) asked.add(o); },
    error: () => failure,
    load: async (objects) => { idx.details!.want(objects); if (failure === undefined) fill(); return failure; },
  };
  return { idx, whole: buildSchemaIndex({ profileId: "p", database: "shop", status: "fresh", objects: full, fks }, d, ["shop"], "APP"), asked, fill, fail: (e: string) => { failure = e; } };
}
const run = (d: Dialect, sql: string, idx: SchemaIndex) => {
  const { text, offset } = at(sql);
  return complete({ text, offset, dialect: d, schema: idx, autoAlias: false });
};
const labels = (r: ReturnType<typeof run>) => r.items.map((i) => `${i.kind}:${i.label}`);
const path = (d: Dialect, name: string) => `${schemaOf(d)}.${N(d, name)}`;

const COLUMN_SLOTS = ["SELECT o.| FROM orders o", "SELECT | FROM orders o", "SELECT * FROM orders WHERE |", "SELECT * FROM orders o ORDER BY |", "UPDATE orders SET |", "INSERT INTO orders (|", "SELECT * FROM big b WHERE b.|"];
/** CQL has no alias (nor a join, below). */
const slotsOf = (d: Dialect) => (d === "cql" ? [...COLUMN_SLOTS.filter((s) => !/ [ob]\b/.test(s)), "SELECT * FROM big WHERE |"] : COLUMN_SLOTS);
const c = (d: Dialect, aliased: string) => (d === "cql" ? aliased.replace("c.", "").replace(/ [oc]$/, "") : aliased);

describe.each(DIALECT_LIST)("%s: a schema sent by name", (d) => {
  it.each(slotsOf(d))("%s waits for the table's columns, and lists them when they are in", (sql) => {
    const { idx, whole, asked, fill } = byName(d);
    const name = sql.includes("big") ? "big" : "orders";
    const first = run(d, sql, idx);
    expect(first.pending).toEqual([{ name: path(d, name), what: "columns" }]);
    expect(first.items.filter((i) => i.kind === "column")).toEqual([]);
    expect([...asked].map((o) => o.name)).toEqual([N(d, name)]);
    fill();
    const then = run(d, sql, idx);
    expect(then.pending).toBeUndefined();
    expect(then.items.filter((i) => i.kind === "column").length).toBeGreaterThan(1);
    // The list, its order and its texts are those of a schema sent whole.
    expect(then.items.map(({ loadDocumentation: _l, resolveDocumentation: _r, ...i }) => i)).toEqual(run(d, sql, whole).items.map(({ resolveDocumentation: _r, ...i }) => i));
  });

  it("names tables with their column counts at once, and reads nothing for a list of names", async () => {
    const { idx, whole, asked } = byName(d);
    const list = run(d, "SELECT * FROM |", idx);
    expect(labels(list)).toEqual(labels(run(d, "SELECT * FROM |", whole)));
    expect(list.items.map((i) => i.detail)).toEqual(run(d, "SELECT * FROM |", whole).items.map((i) => i.detail));
    expect(objectDescription(idx.byId.get(1)!)).toContain("3 cols");
    expect([list.pending, asked.size]).toEqual([undefined, 0]);
    // Its documentation reads the columns when it is shown.
    const orders = list.items.find((i) => i.label.endsWith(N(d, "orders")))!;
    expect(orders.documentation).toBeUndefined();
    const doc = await orders.loadDocumentation!();
    expect(doc).toContain(N(d, "customer_id").replace("_", "\\_"));
    expect(doc).toContain("about orders");
  });

  it.skipIf(d === "cql")("joins by foreign key at once, and by column name once both tables are read", () => {
    const { idx, asked, fill } = byName(d);
    let held: SchemaIndex = idx;
    const joins = () => run(d, "SELECT * FROM orders o JOIN |", held).items.filter((i) => i.kind === "snippet").map((i) => i.label);
    expect(joins().some((l) => l.startsWith(`${N(d, "customers")} ON`))).toBe(true);
    idx.fks = [];
    expect(joins()).toEqual([]);
    // orders first, then the table its customer_id names; each answer is a new copy of the index (store/objectDetails.ts).
    for (const name of ["orders", "customers"]) {
      expect([...asked].map((o) => o.name)).toEqual([N(d, name)]);
      fill();
      held = { ...held };
      joins();
    }
    expect(joins().some((l) => l.startsWith(`${N(d, "customers")} ON`))).toBe(true);
  });

  it("says why when they cannot be read", () => {
    const { idx, fail } = byName(d);
    fail("the store is locked");
    expect(run(d, slotsOf(d)[0], idx).pending).toEqual([{ name: path(d, "orders"), what: "columns", error: "the store is locked" }]);
  });

  it("the column picker, * expansion, hover and parameter hints read what the statement names first", async () => {
    const { idx, whole, asked } = byName(d);
    const text = c(d, "SELECT * FROM orders o");
    const star = text.indexOf("*");
    expect(expandWildcardAtOffset(text, star, d, idx)).toBeNull();
    expect(columnChoices(text, star, d, idx)).toBeNull();
    expect([...pendingAt(text, star, d, idx).values()].flatMap((s) => [...s].map((o) => o.name))).toEqual([N(d, "orders")]);
    expect(asked.size).toBe(0); // pendingAt looks, readPending reads
    expect(await readPending(text, [star], d, () => idx)).toBeUndefined();
    expect(expandWildcardAtOffset(text, star, d, idx)).toEqual(expandWildcardAtOffset(text, star, d, whole));
    expect(expandAllWildcards(text, d, idx)).toHaveLength(1);
    expect(columnChoices(text, star, d, idx)).toEqual(columnChoices(text, star, d, whole));
    expect(readPending(text, [star], d, () => idx)).toBeUndefined(); // nothing left: no promise

    const join = c(d, "SELECT c.name FROM customers c");
    const on = join.indexOf("name") + 2;
    expect(resolveObjectAt(join, on, d, idx)).toBeNull();
    await readPending(join, [on], d, () => idx);
    expect(resolveObjectAt(join, on, d, idx)?.column?.name).toBe(N(d, "name"));

    const insert = "INSERT INTO big VALUES (1, ";
    await readPending(insert, [insert.length], d, () => idx);
    expect(tier1SignatureHelp(insert, insert.length, d, idx)).toEqual(tier1SignatureHelp(insert, insert.length, d, whole));
    // The name itself, the cursor in it.
    const named = "SELECT 1 FROM pay";
    expect([...pendingAt(named, named.length - 1, d, idx).values()].flatMap((s) => [...s].map((o) => o.name))).toEqual([N(d, "pay")]);
  });

  it("nothing is read for a schema sent whole", () => {
    const { whole } = byName(d);
    for (const sql of COLUMN_SLOTS) {
      const { text, offset } = at(sql);
      expect(readPending(text, [offset], d, () => whole)).toBeUndefined();
      expect(run(d, sql, whole).pending).toBeUndefined();
    }
  });
});

describe("parameters and indexes of a schema sent by name", () => {
  it.each([["tsql", "EXEC pay |", "@a"], ["pg", "CALL pay(|", "a"], ["oracle", "CALL pay(|", "A"]] as const)("%s: %s", (d, sql, want) => {
    const { idx, fill } = byName(d);
    expect(run(d, sql, idx).pending).toEqual([{ name: path(d, "pay"), what: "parameters" }]);
    fill();
    expect(labels(run(d, sql, idx))).toContain(`parameter:${want}`);
  });

  it("the indexes of the table the statement names", () => {
    const { idx, fill } = byName("mySql");
    const sql = "SELECT * FROM orders USE INDEX (|";
    expect(run("mySql", sql, idx).pending).toEqual([{ name: "shop.orders", what: "indexes" }]);
    fill();
    expect(labels(run("mySql", sql, idx))).toContain("index:ix_orders");
  });
});

describe("DROP INDEX without a table in a schema sent by name", () => {
  it.each([["pg", "DROP INDEX |"], ["cockroachDb", "DROP INDEX |"], ["sqlite", "DROP INDEX |"], ["oracle", "DROP INDEX |"], ["duckDb", "DROP INDEX |"], ["tsql", "DROP INDEX |"], ["mySql", "DROP INDEX |"]] as const)("%s says the list is partial until every table is read", (d, sql) => {
    const { idx, whole, asked, fill } = byName(d);
    expect(run(d, sql, idx)).toMatchObject({ partial: "indexes" });
    expect(asked.size).toBe(0); // not every table of 100,000
    idx.details!.want([...idx.objects]);
    fill();
    expect(run(d, sql, idx).partial).toBeUndefined();
    expect(labels(run(d, sql, idx))).toEqual(labels(run(d, sql, whole)));
    expect(run(d, sql, whole).partial).toBeUndefined();
  });
});
