// Completion audit M6 (the rest of Phase 1 item 4) in tier 1: a SQL Server login's default schema and a PostgreSQL
// login's search path (SchemaSnapshot.searchPath) decide which objects an unqualified name reaches and which are offered
// without their schema; `useBefore` finds the database a T-SQL USE above the cursor switched to.
import { describe, expect, it } from "vitest";
import type { SchemaSnapshot, SnapObject } from "../../../ipc/contract";
import { buildSchemaIndex, findObject, reachedUnqualified, resolveTable } from "../schemaIndex";
import { complete } from "../complete";
import { detectUse, useBefore } from "../sqlText";
import type { TableInScope } from "../types";

const table = (id: number, schema: string, name: string, col: string): SnapObject => ({
  id, schema, name, kind: "table", columns: [{ name: col, type: "int", nullable: true, identity: false, computed: false, pk: false, ordinal: 1 }],
});

const snap = (searchPath: string[] | undefined, ...objects: SnapObject[]): SchemaSnapshot => ({
  profileId: "p", database: "Sales", status: "fresh", objects, fks: [], ...(searchPath ? { searchPath } : {}),
});

function labels(idx: ReturnType<typeof buildSchemaIndex>, sql: string, dialect: "tsql" | "pg"): string[] {
  const at = sql.indexOf("|");
  // The name as inserted, without the automatic alias (`Orders o`).
  return complete({ text: sql.slice(0, at) + sql.slice(at + 1), offset: at, dialect, schema: idx, autoAlias: false }).items.map((i) => i.insertText ?? i.label);
}

describe("a login's default schema (SQL Server)", () => {
  const objects = [table(1, "app", "Orders", "AppOrderId"), table(2, "dbo", "Orders", "DboOrderId"), table(3, "dbo", "Customers", "CustomerId"), table(4, "hr", "Staff", "StaffId")];

  it("resolves an unqualified name in the login's schema, then dbo", () => {
    const idx = buildSchemaIndex(snap(["app"], ...objects), "tsql", ["Sales"]);
    expect(idx.defaultSchema).toBe("app");
    expect(idx.searchPath).toEqual(["dbo"]);
    expect(findObject(idx, "Orders")?.id).toBe(1);
    expect(findObject(idx, "Customers")?.id).toBe(3);
    expect(reachedUnqualified(idx, objects[0])).toBe(true);
    expect(reachedUnqualified(idx, objects[1])).toBe(false); // app.Orders hides it
    expect(reachedUnqualified(idx, objects[2])).toBe(true);
    expect(reachedUnqualified(idx, objects[3])).toBe(false);
    const items = labels(idx, "SELECT * FROM |", "tsql");
    expect(items).toContain("Orders");
    expect(items).toContain("dbo.Orders");
    expect(items).toContain("Customers");
    expect(items).toContain("hr.Staff");
    expect(labels(idx, "SELECT o.| FROM Orders o", "tsql")).toContain("AppOrderId");
  });

  it("keeps dbo without a search path", () => {
    const idx = buildSchemaIndex(snap(undefined, ...objects), "tsql", ["Sales"]);
    expect(idx.defaultSchema).toBe("dbo");
    expect(idx.searchPath).toEqual([]);
    expect(findObject(idx, "Orders")?.id).toBe(2);
  });
});

describe("a login's search path (PostgreSQL)", () => {
  it("reaches every schema of the path in order, later ones only where no earlier one has the name", () => {
    const objects = [table(1, "app", "orders", "app_id"), table(2, "public", "orders", "pub_id"), table(3, "public", "customers", "customer_id"), table(4, "hr", "staff", "staff_id")];
    const idx = buildSchemaIndex(snap(["app", "public"], ...objects), "pg", ["shop"]);
    expect(idx.defaultSchema).toBe("app");
    expect(findObject(idx, "orders")?.id).toBe(1);
    expect(findObject(idx, "customers")?.id).toBe(3);
    const items = labels(idx, "SELECT * FROM |", "pg");
    expect(items).toContain("orders");
    expect(items).toContain("public.orders");
    expect(items).toContain("customers");
    expect(items).toContain("hr.staff");
  });

  it("resolves a table reference through the search path, not the first schema that has the name (review 2026-12-03 H6)", () => {
    const idx = buildSchemaIndex(snap(["app", "public"], table(1, "hr", "customers", "hr_id"), table(2, "public", "customers", "pub_id")), "pg", ["shop"]);
    expect(resolveTable(idx, { name: "customers" } as TableInScope)?.schema).toBe("public");
    expect(labels(idx, "SELECT c.| FROM customers c", "pg")).toContain("pub_id");
    expect(labels(idx, "SELECT c.| FROM customers c", "pg")).not.toContain("hr_id");
    expect(resolveTable(idx, { name: "customers", schema: "hr" } as TableInScope)?.schema).toBe("hr");
  });

  it("ignores a search path on an engine that has none, and blank entries", () => {
    expect(buildSchemaIndex(snap(["x"], table(1, "main", "t", "a")), "sqlite", ["main"]).defaultSchema).toBe("main");
    expect(buildSchemaIndex(snap(["", "app"] as string[], table(1, "app", "t", "a")), "pg", ["shop"]).defaultSchema).toBe("app");
  });
});

describe("useBefore (T-SQL USE above the cursor)", () => {
  const at = (sql: string) => { const i = sql.indexOf("|"); return useBefore(sql.slice(0, i) + sql.slice(i + 1), i, "tsql"); };

  it("finds the last USE that ended before the cursor", () => {
    expect(at("USE Archive;\nSELECT * FROM |")).toBe("Archive");
    expect(at("USE [Archive]\nGO\nSELECT 1; SELECT * FROM |")).toBe("Archive");
    expect(at("USE Archive; USE Sales\nSELECT |")).toBe("Sales");
  });

  it("ignores a USE being typed, below the cursor, inside a hint, or on another engine", () => {
    expect(at("USE Arch|")).toBeUndefined();
    expect(at("USE |")).toBeUndefined();
    expect(at("SELECT * FROM |\nUSE Archive")).toBeUndefined();
    expect(at("SELECT * FROM t OPTION (USE PLAN N'x');\nSELECT |")).toBeUndefined();
    expect(useBefore("USE x;\nSELECT ", 13, "pg")).toBeUndefined();
  });

  it("MySQL: an index hint is no USE db (review 2026-12-02)", () => {
    const mysql = (sql: string) => { const i = sql.indexOf("|"); return useBefore(sql.slice(0, i) + sql.slice(i + 1), i, "mySql"); };
    expect(mysql("SELECT * FROM orders USE INDEX (ix_a) WHERE |")).toBeUndefined();
    expect(mysql("SELECT * FROM orders USE KEY (ix_a);\nSELECT |")).toBeUndefined();
    expect(mysql("USE crm;\nSELECT * FROM t USE INDEX (ix) WHERE |")).toBe("crm");
  });

  it("a column or alias spelled use is no USE db (review 2026-12-03 H3)", () => {
    const mysql = (sql: string) => { const i = sql.indexOf("|"); return useBefore(sql.slice(0, i) + sql.slice(i + 1), i, "mySql"); };
    expect(mysql("SELECT t.use FROM t;\nSELECT |")).toBeUndefined();
    expect(mysql("USE crm;\nSELECT t.use FROM t;\nSELECT |")).toBe("crm");
    expect(at("SELECT a.use AS u FROM a;\nSELECT |")).toBeUndefined();
    expect(at("SELECT use FROM dbo.Items;\nSELECT |")).toBeUndefined();
    expect(at("USE [Set];\nSELECT |")).toBe("Set");
    expect(detectUse("SELECT t.use FROM t", "mySql")).toBeUndefined();
    expect(detectUse("USE crm;\nSELECT t.use FROM t", "mySql")).toBe("crm");
  });
});

describe("another database's objects on their qualifier (Phase 1 item 4)", () => {
  const sales = buildSchemaIndex(snap(undefined, table(1, "dbo", "Orders", "OrderId")), "tsql", ["Sales", "Archive"]);
  const archive = buildSchemaIndex({ ...snap(undefined, table(10, "dbo", "OldOrders", "OldOrderId"), table(11, "hist", "Log", "LogId")), database: "Archive" }, "tsql", ["Sales", "Archive"]);
  const run = (sql: string, other: typeof archive | null) =>
    complete({ text: sql, offset: sql.length, dialect: "tsql", schema: sales, autoAlias: false, otherDatabase: (db) => (db === "Archive" ? other : null) }).items.map((i) => i.label);

  it("lists that database's schemas and objects, never this one's", () => {
    expect(run("SELECT * FROM Archive.", archive)).toEqual(expect.arrayContaining(["dbo", "hist"]));
    const objects = run("SELECT * FROM Archive.dbo.", archive);
    expect(objects).toContain("OldOrders");
    expect(objects).not.toContain("Orders");
    expect(run("SELECT * FROM Archive.hist.", archive)).toContain("Log");
    expect(run("SELECT * FROM Archive..", archive)).toContain("OldOrders");
  });

  it("lists nothing while that database's snapshot loads, and nothing for a linked server's", () => {
    expect(run("SELECT * FROM Archive.dbo.", null)).toEqual([]);
    expect(run("SELECT * FROM Srv.Archive.dbo.", archive)).toEqual([]);
  });

  it("MySQL / MariaDB: another database's tables after its name", () => {
    const shop = buildSchemaIndex({ ...snap(undefined, table(1, "shop", "orders", "id")), database: "shop" }, "mySql", ["shop", "crm"]);
    const crm = buildSchemaIndex({ ...snap(undefined, table(2, "crm", "region", "code")), database: "crm" }, "mySql", ["shop", "crm"]);
    const sql = "SELECT * FROM crm.";
    const labels = complete({ text: sql, offset: sql.length, dialect: "mySql", schema: shop, autoAlias: false, otherDatabase: (db) => (db === "crm" ? crm : null) }).items.map((i) => i.label);
    expect(labels).toContain("region");
    expect(labels).not.toContain("orders");
  });
});

describe("useSchemaAt keeps the server's databases while the USE'd one has no index (review 2026-12-02)", () => {
  it("lists no objects of the tab's, and still the databases", () => {
    const sales = buildSchemaIndex(snap(undefined, table(1, "dbo", "Orders", "OrderId")), "tsql", ["Sales", "Archive"]);
    const empty = { ...sales, database: "Nowhere", objects: [], byName: new Map(), byQualified: new Map(), byId: new Map(), schemas: [], fks: [] };
    const sql = "USE Nowhere;\nUSE ";
    const items = complete({ text: sql, offset: sql.length, dialect: "tsql", schema: empty }).items.map((i) => i.label);
    expect(items).toContain("Archive");
    const from = "USE Nowhere;\nSELECT * FROM ";
    expect(complete({ text: from, offset: from.length, dialect: "tsql", schema: empty }).items.map((i) => i.label)).not.toContain("Orders");
  });
});

describe("useBefore on a long script edited in place (review 2026-12-02)", () => {
  it("reads the new text after a line is added above the USE", () => {
    const filler = Array.from({ length: 120 }, (_, i) => `SELECT ${i} AS n;`).join("\n"); // over 2,000 characters: the incremental lexer path
    const before = `USE Archive;\n${filler}\nSELECT `;
    expect(useBefore(before, before.length, "tsql")).toBe("Archive");
    const after = `SET NOCOUNT ON;\n${before}`;
    expect(useBefore(after, after.length, "tsql")).toBe("Archive");
    const removed = `${filler}\nSELECT `;
    expect(useBefore(removed, removed.length, "tsql")).toBeUndefined();
    const added = `${filler}\nUSE Sales;\nSELECT `;
    expect(useBefore(added, added.length, "tsql")).toBe("Sales");
  });
});
