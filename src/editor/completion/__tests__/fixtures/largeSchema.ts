// The §14 #4b schema: 5,000 tables of 21 columns and 3,000 foreign keys, per engine (Oracle folds names to upper case;
// ClickHouse matches names exactly; TiDB completes with the MySQL dialect, so mySql covers it; Cassandra folds names to lower
// case, keeps them all in one keyspace and has no foreign keys and no procedures).
// Shared by perf.test.ts and the bench's tier-1 metrics (scripts/bench/run.mjs --tier1), so both time the same thing.
import type { Dialect, SchemaSnapshot, SnapObject } from "../../../../ipc/contract";

export const LARGE_SCHEMA_ENGINES = ["tsql", "pg", "mySql", "sqlite", "duckDb", "oracle", "clickHouse", "cockroachDb", "cql"] as const satisfies readonly Dialect[];

const DEFAULT_SCHEMA: Record<(typeof LARGE_SCHEMA_ENGINES)[number], string> = {
  tsql: "dbo", pg: "public", mySql: "db", sqlite: "main", duckDb: "main", oracle: "APP", clickHouse: "default", cockroachDb: "public", cql: "db",
};
const folded = (d: Dialect) => (s: string) => (d === "oracle" ? s.toUpperCase() : d === "cql" ? s.toLowerCase() : s);

/** The snapshot, and the login schema to build its index with (Oracle). */
export function largeSchema(d: (typeof LARGE_SCHEMA_ENGINES)[number]): { snapshot: SchemaSnapshot; loginSchema: string | null } {
  const N = folded(d);
  const schema = DEFAULT_SCHEMA[d];
  const name = (t: number) => N(`Table${String(t % 5000).padStart(4, "0")}`);
  const objects = Array.from({ length: 5000 }, (_, t) => ({
    id: t + 1, schema, name: name(t), kind: "table" as const,
    columns: Array.from({ length: 21 }, (_, c) => ({
      name: N(c === 0 ? "Id" : c === 1 ? `${name(t + 1)}Id` : `Col${c}`), type: "int", nullable: true, identity: false, computed: false, pk: c === 0, ordinal: c + 1,
      ...(d === "cql" && c === 0 ? { keyRole: "partition" as const, keyPosition: 1 } : {}),
    })),
  }));
  const fks = d === "cql" ? [] : Array.from({ length: 3000 }, (_, i) => ({ name: `fk${i}`, parent: i + 1, referenced: ((i + 1) % 5000) + 1, columns: [{ parent: N(`${name(i + 1)}Id`), referenced: N("Id") }] }));
  return { snapshot: { profileId: "p", database: "db", status: "fresh", objects, fks }, loginSchema: d === "oracle" ? "APP" : null };
}

/** The statements #4b completes at their end: object names after FROM (with and without a prefix) and after JOIN, which CQL has not. */
export const largeSchemaStatements = (d: Dialect): readonly string[] =>
  ["SELECT * FROM ", "SELECT * FROM Tab", d === "cql" ? "INSERT INTO " : "SELECT * FROM Table0001 a JOIN "];

const FIRST = ["customer", "order", "invoice", "payment", "shipment", "product", "supplier", "employee", "account", "ledger", "asset", "region", "store", "campaign", "ticket", "contract", "vendor", "stock", "budget", "audit"];
const SECOND = ["header", "line", "detail", "history", "status", "type", "address", "contact", "note", "log", "map", "summary", "archive", "staging", "snapshot"];

/**
 * The §14 #4f schema: 100,000 objects in eight schemas (90,000 tables, 3,000 views, 5,000 procedures, 2,000 functions) and
 * 30,000 foreign keys, as a schema of that size reaches the webview: names only, `detailCount` in place of the columns.
 * Cassandra: 7,000 functions, and everything in one keyspace.
 */
export function hugeSchema(d: (typeof LARGE_SCHEMA_ENGINES)[number], objects = 100_000): { snapshot: SchemaSnapshot; loginSchema: string | null } {
  const N = folded(d);
  const tables = objects * 0.9;
  const schemas = [DEFAULT_SCHEMA[d], ...["sales", "hr", "finance", "ops", "archive", "staging", "ref"].map((s) => (d === "cql" ? DEFAULT_SCHEMA[d] : N(s)))];
  const name = (i: number, kind = "") => N(`${kind}${FIRST[i % 20]}_${SECOND[Math.floor(i / 20) % 15]}_${String(i).padStart(5, "0")}`);
  const list: SnapObject[] = [];
  for (let t = 0; t < tables; t++) list.push({ id: t + 1, schema: schemas[t % 10 < 3 ? 0 : t % 8], name: name(t), kind: "table" });
  for (let o = 0; o < objects - tables; o++) {
    const kind = o % 10 < 3 ? "view" : o % 10 < 8 && d !== "cql" ? "proc" : "func";
    list.push({ id: tables + o + 1, schema: schemas[o % 8], name: name(o, kind === "view" ? "v_" : kind === "proc" ? "usp_" : "fn_"), kind, ...(kind === "func" ? { returnType: "int" } : {}) });
  }
  const fks = d === "cql" ? [] : Array.from({ length: objects * 0.3 }, (_, i) => ({ name: N(`fk_${i}`), parent: ((i * 3) % tables) + 1, referenced: ((i * 7 + 5) % tables) + 1, columns: [{ parent: N("customer_id"), referenced: N("id") }] }));
  return { snapshot: { profileId: "p", database: "db", status: "fresh", objects: list, fks }, loginSchema: d === "oracle" ? "APP" : null };
}

/** The statements #4f completes at their end; `t` is the schema's first table. Lists of names, a JOIN, an expression, a schema's names. */
export const hugeSchemaStatements = (d: Dialect, t: string): string[] => [
  "SELECT * FROM ", "SELECT * FROM c", "SELECT * FROM cust", "SELECT * FROM cud",
  // No join in CQL, and no function before a WHERE's column: its functions stand in the select list.
  ...(d === "cql" ? ["INSERT INTO ", "SELECT ", "SELECT * FROM db."] : [`SELECT * FROM ${t} a JOIN `, `SELECT * FROM ${t} a WHERE `, "SELECT * FROM sales."]),
];
