import { describe, expect, it } from "vitest";
import type { Engine, KeyRole, Profile, SnapColumn, SnapObject } from "../../ipc/contract";
import { ENGINE_LIST } from "../../engines";
import { snapKey } from "../../store/snapshots";
import { keyRoleText, typeWithRole } from "../keyRole";
import { buildTree, catKey, dbKey, objKey, serverKey, type TreeInput, type TreeRow } from "../tree";

const col = (name: string, type: string, role?: KeyRole, position?: number, descending?: boolean): SnapColumn => ({
  name, type, ordinal: 1, nullable: role !== "partition" && role !== "clustering", identity: false, computed: false, pk: role === "partition" || role === "clustering",
  keyRole: role ?? null, keyPosition: position ?? null, keyDescending: descending ?? null,
});
const obj = (id: number, name: string, kind: SnapObject["kind"], over: Partial<SnapObject> = {}): SnapObject => ({ id, schema: "shop", name, kind, ...over });

const objects = [
  obj(1, "orders", "table", { columns: [col("customer", "uuid", "partition", 1), col("day", "date", "partition", 2), col("at", "timestamp", "clustering", 1, true), col("seq", "int", "clustering", 2, false), col("region", "text", "static"), col("amount", "decimal")] }),
  obj(2, "orders_by_day", "view", { note: "materialized view of orders", columns: [col("day", "date", "partition", 1), col("customer", "uuid", "clustering", 1, false)] }),
  obj(3, "addr", "type", { columns: [col("street", "text"), col("Zip code", "int")] }),
  obj(4, "add_to", "func", { returnType: "bigint", params: [{ name: "total", type: "bigint", ordinal: 1, output: false, hasDefault: false }] }),
  obj(5, "total_of", "func", { returnType: "bigint", note: "aggregate", params: [{ name: "", type: "int", ordinal: 1, output: false, hasDefault: false }] }),
];

/** The tree of one database with these objects open, and the part of each that is named. */
function tree(engine: Engine, open: [SnapObject, string][], objs = objects): TreeRow[] {
  const key = snapKey("p", "shop");
  const input: TreeInput = {
    profiles: [{ id: "p", name: "Srv", engine, environment: "dev", databaseDefault: "shop", groupName: null, color: null } as Profile],
    servers: { p: { profileId: "p", status: "connected", sessionId: "s", databases: [{ name: "shop", isSystem: false }] } }, order: ["p"], showAll: false, groupByEnv: false, collapsedEnvs: new Set(),
    expanded: new Set([serverKey("p"), dbKey("p", "shop"), ...(["tables", "views", "funcs", "types"] as const).map((c) => catKey("p", "shop", c)), ...open.flatMap(([o, sub]) => [objKey("p", "shop", o), `${objKey("p", "shop", o)}:${sub}`])]),
    entries: { [key]: { key, profileId: "p", database: "shop", status: "fresh", version: 1, snapshot: { profileId: "p", database: "shop", status: "fresh", objects: objs, fks: [] } } },
    details: {}, schemaGroups: [], kind: "all", folderFilters: {},
  };
  return buildTree(input).rows;
}
const leaves = (rows: TreeRow[]) => rows.flatMap((r) => (r.t === "leaf" ? [`${r.text}: ${r.detail}`] : []));

describe("Cassandra's objects in the tree", () => {
  it("a key column says its part in the key in words, and no NOT NULL", () => {
    expect(leaves(tree("cassandra", [[objects[0], "columns"]]))).toEqual([
      "customer: uuid · partition key 1", "day: date · partition key 2", "at: timestamp · clustering ↓", "seq: int · clustering ↑", "region: text · static", "amount: decimal",
    ]);
    const icons = tree("cassandra", [[objects[0], "columns"]]).flatMap((r) => (r.t === "leaf" ? [r.icon] : []));
    expect(icons).toEqual(["key", "key", "key", "key", "column", "column"]);
  });

  it("a view has its own key", () => {
    expect(leaves(tree("cassandra", [[objects[1], "columns"]]))).toEqual(["day: date · partition key 1", "customer: uuid · clustering ↑"]);
  });

  it("a type lists its fields, which are no columns: nothing renames them or finds their usages", () => {
    const rows = tree("cassandra", [[objects[2], "fields"]]);
    expect(leaves(rows)).toEqual(["street: text", "Zip code: int"]);
    expect(rows.flatMap((r) => (r.t === "leaf" ? [r.column] : []))).toEqual([undefined, undefined]);
    expect(rows.flatMap((r) => (r.t === "sub" ? [r.sub] : []))).toEqual(["fields"]);
  });

  it("a function's parameters by name, an aggregate's by number", () => {
    expect(leaves(tree("cassandra", [[objects[3], "params"]]))).toEqual(["total: bigint", "RETURNS: bigint"]);
    expect(leaves(tree("cassandra", [[objects[4], "params"]]))).toEqual(["$1: int", "RETURNS: bigint"]);
  });

  it("a type whose fields are not read yet asks for them once it is open", () => {
    const pending = { ...objects[2], columns: undefined, detailCount: 2 };
    const rows = tree("cassandra", [[pending, "fields"]], [pending]);
    expect(rows.flatMap((r) => (r.t === "note" ? [r.text] : []))).toContain("Loading…");
  });
});

it.each(ENGINE_LIST.filter((e) => e !== "cassandra"))("%s: columns read as before, and a type has nothing under it", (engine) => {
  const plain = obj(1, "orders", "table", { columns: [{ ...col("id", "int"), nullable: false, pk: true }, col("v", "text"), { ...col("n", "int"), keyRole: undefined, nullable: false }] });
  expect(leaves(tree(engine, [[plain, "columns"]], [plain]))).toEqual(["id: int NOT NULL", "v: text", "n: int NOT NULL"]);
  const type = tree(engine, [[objects[2], "fields"]], [objects[2]]).find((r) => r.t === "obj");
  expect(type).toMatchObject({ expandable: false, leaf: true });
});

it("the words of a column's part in the key", () => {
  expect(keyRoleText({ keyRole: "partition", keyPosition: 3 })).toBe("partition key 3");
  expect(keyRoleText({ keyRole: "partition" })).toBe("partition key");
  expect(keyRoleText({ keyRole: "clustering", keyPosition: 1, keyDescending: true })).toBe("clustering ↓");
  expect(keyRoleText({ keyRole: null })).toBeNull();
  expect(keyRoleText({ keyRole: "somethingNew" as KeyRole })).toBeNull();
  expect(typeWithRole({ type: "uuid", keyRole: "static" })).toBe("uuid · static");
  expect(typeWithRole({ type: "uuid" })).toBe("uuid");
});
