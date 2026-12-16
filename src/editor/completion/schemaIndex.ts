// O(1) lookups over one (profile, database) SchemaSnapshot for tier-1 completion (§9).
import type { Dialect, ObjectKind, SchemaSnapshot, SnapFk, SnapObject } from "../../ipc/contract";
import type { NameMatch, SchemaIndex, TableInScope } from "./types";
import { DIALECTS, foldIdentifier, grammarDialect, knownDialect, nameKey } from "../../engines";

/**
 * `loginSchema`: the signed-in user's schema, for a dialect where unqualified names resolve to it (Oracle,
 * DialectTraits.loginSchema); ignored elsewhere.
 */
export function buildSchemaIndex(snapshot: SchemaSnapshot, dialect: Dialect, databases: string[], loginSchema?: string | null): SchemaIndex {
  // Triggers, database links and foreign servers are not named as schema objects in queries, so completion skips them.
  const objects = (snapshot?.objects ?? []).filter(
    (o): o is SnapObject => !!o && typeof o.name === "string" && o.kind !== "trigger" && o.kind !== "dbLink" && o.kind !== "foreignServer",
  );
  const byName = new Map<string, SnapObject[]>();
  const byQualified = new Map<string, SnapObject>();
  const byId = new Map<number, SnapObject>();
  const schemaSet = new Map<string, string>();
  const nameMatch: NameMatch = DIALECTS[knownDialect(dialect)].identifierFold ? "exact"
    : knownDialect(dialect) === "mySql" && snapshot?.nameRules?.tableNamesCaseSensitive === true ? "exactTables" : "ignoreCase";
  // Two schemas (or databases) whose names differ only in case are two where the server tells them apart.
  const schemaKey = (s: string) => (nameMatch === "ignoreCase" ? s.toLowerCase() : s);
  for (const o of objects) {
    const n = o.name.toLowerCase();
    const list = byName.get(n);
    if (list) list.push(o); else byName.set(n, [o]);
    const schema = o.schema ?? "";
    byQualified.set(`${schema.toLowerCase()}.${n}`, o);
    byId.set(o.id, o);
    if (!schemaSet.has(schemaKey(schema))) schemaSet.set(schemaKey(schema), schema);
  }
  // Where the database is the schema (MySQL), the snapshot's own database is what unqualified names resolve to; where the
  // user is the schema (Oracle), the signed-in user's.
  const traits = DIALECTS[knownDialect(dialect)];
  // M6: where the server resolves by a login's default schema (SQL Server) or search path (PostgreSQL), what the last
  // refresh read; the engine's default otherwise.
  const d = grammarDialect(knownDialect(dialect));
  const serverPath = d === "tsql" || d === "pg" ? (snapshot?.searchPath ?? []).filter((s): s is string => typeof s === "string" && s !== "") : [];
  const defaultSchema = serverPath[0] ?? traits.defaultSchema ?? (traits.loginSchema && loginSchema ? loginSchema : null)
    // Oracle without a known user: the service's name is the only guess, spelled as a schema of that name is.
    ?? (traits.loginSchema ? foldIdentifier(snapshot?.database ?? "", false, knownDialect(dialect)) : snapshot?.database) ?? "";
  const searchPath = d === "pg" ? serverPath.slice(1) : d === "tsql" && !ignoringCase(defaultSchema, "dbo") ? ["dbo"] : [];
  // MySQL's ANSI_QUOTES, as the last refresh read it: tier 1 then lexes "…" as a name (lexer.ts withLexOptions).
  const ansiQuotes = d === "mySql" && snapshot?.nameRules?.ansiQuotes === true;
  const dbs: string[] = [];
  const seen = new Set<string>();
  for (const d of databases ?? []) {
    if (typeof d !== "string" || !d || seen.has(schemaKey(d))) continue;
    seen.add(schemaKey(d));
    dbs.push(d);
  }
  return {
    profileId: snapshot?.profileId ?? "",
    database: snapshot?.database ?? "",
    dialect,
    objects,
    byName,
    byQualified,
    byId,
    nameMatch,
    schemas: [...schemaSet.values()].filter((s) => s !== "").sort((a, b) => a.localeCompare(b)),
    fks: snapshot?.fks ?? [],
    databases: dbs,
    defaultSchema,
    searchPath,
    ...(ansiQuotes ? { ansiQuotes } : {}),
  };
}

const ignoringCase = (a: string, b: string): boolean => a === b || a.toLowerCase() === b.toLowerCase();

/** The one database MySQL reads in any case under lower_case_table_names = 0, its tables too (measured on 8.4). */
const isInformationSchema = (s: string): boolean => s.toLowerCase() === "information_schema";

/**
 * Whether two schema (or database) names are one to the server, both as it reads them (foldIdentifier): a schema stored
 * as `Sales` is not PostgreSQL's unquoted `sales`.
 */
export function sameSchema(idx: SchemaIndex, a: string | undefined, b: string | undefined): boolean {
  const x = a ?? "", y = b ?? "";
  if (idx.nameMatch === "ignoreCase") return ignoringCase(x, y);
  return x === y || (idx.nameMatch === "exactTables" && isInformationSchema(x) && isInformationSchema(y));
}

/** Whether the server finds `o` under `name`, as it reads it; the two already agree ignoring case (the byName key). */
function isNamed(idx: SchemaIndex, o: SnapObject, name: string): boolean {
  if (idx.nameMatch === "ignoreCase" || o.name === name) return true;
  // lower_case_table_names = 0 (MySQL, MariaDB): the names of routines ignore case all the same.
  return idx.nameMatch === "exactTables" && (!TABLE_LIKE.has(o.kind) || isInformationSchema(o.schema));
}

const TABLE_LIKE: ReadonlySet<ObjectKind> = new Set<ObjectKind>(["table", "view", "sequence"]);
const RELATION_KINDS: ReadonlySet<ObjectKind> = new Set<ObjectKind>(["table", "view", "tvf", "synonym"]);

/**
 * Look up an object by optional schema + name, each as the server reads it (foldIdentifier); without a schema prefer the
 * default schema. A name the server would refuse for its case or missing quotes finds nothing (completion Phase 2 C4):
 * PostgreSQL's unquoted `Orders` is not the table `"Orders"`, ClickHouse's `SAAS.T` not `saas.t`.
 */
export function findObject(
  idx: SchemaIndex, name: string, schema?: string, kinds: ReadonlySet<ObjectKind> = RELATION_KINDS,
): SnapObject | undefined {
  if (!name) return undefined;
  const n = name.toLowerCase();
  if (schema !== undefined && schema !== "") {
    const o = idx.byQualified.get(`${schema.toLowerCase()}.${n}`);
    if (o && kinds.has(o.kind) && isNamed(idx, o, name) && sameSchema(idx, o.schema, schema)) return o;
    // byQualified keeps one object per schema.name: a function and a table of the same name (PostgreSQL, MySQL allow
    // both) left only the later one, so `public.foo` as a table resolved to nothing (completion audit, low item). Two
    // names that differ only in case share its key too.
    return idx.byName.get(n)?.find((x) => kinds.has(x.kind) && isNamed(idx, x, name) && sameSchema(idx, x.schema, schema));
  }
  const list = idx.byName.get(n);
  if (!list) return undefined;
  // The default schema, then the rest of the search path in order (M6), then any schema.
  let best: SnapObject | undefined;
  let bestRank = Infinity;
  for (const o of list) {
    if (!kinds.has(o.kind) || !isNamed(idx, o, name)) continue;
    const rank = schemaRank(idx, o.schema);
    if (rank === 0) return o;
    if (best === undefined || rank < bestRank) { best = o; bestRank = rank; }
  }
  return best;
}

/** 0 for the default schema, 1… for the rest of the search path in order, Infinity for any other. */
function schemaRank(idx: SchemaIndex, schema: string): number {
  if (sameSchema(idx, schema, idx.defaultSchema)) return 0;
  const i = idx.searchPath?.findIndex((s) => sameSchema(idx, s, schema)) ?? -1;
  return i >= 0 ? i + 1 : Infinity;
}

/**
 * Whether `o` is reached by its bare name (M6): it is in the default schema, or in a later search-path schema with no
 * object of that name in an earlier one (a SQL Server login with its own default schema still reaches dbo that way).
 */
export function reachedUnqualified(idx: SchemaIndex, o: SnapObject): boolean {
  const rank = schemaRank(idx, o.schema);
  if (rank === 0) return true;
  if (rank === Infinity) return false;
  return !(idx.byName.get(o.name.toLowerCase()) ?? []).some((x) => x !== o && isNamed(idx, x, o.name) && schemaRank(idx, x.schema) < rank);
}

/**
 * Resolve a table reference from the scanner to a snapshot object (real tables/views/TVFs only), as the server does (D4
 * S12, completion Phase 2 C4): an unquoted name folded, then the object stored under exactly that name or none.
 */
export function resolveTable(idx: SchemaIndex | null, t: TableInScope, kinds: ReadonlySet<ObjectKind> = RELATION_KINDS): SnapObject | undefined {
  if (!idx || t.isCte || t.isDerived || t.remote) return undefined;
  if (t.database && !sameSchema(idx, foldIdentifier(t.database, !!t.databaseQuoted, idx.dialect), idx.database)) return undefined;
  return findObject(idx, foldIdentifier(t.name, !!t.quoted, idx.dialect), t.schema && foldIdentifier(t.schema, !!t.schemaQuoted, idx.dialect), kinds);
}

/** An object and the index that holds it: the statement's own database, or another one the reference names. */
export interface TableHit { obj: SnapObject; idx: SchemaIndex }
/** The reference names a table of a database of the connection whose schema is not read yet. */
export interface Unread { unread: string }

/** Databases whose relations come with the sidecar's bundled catalog (tier 2), so no snapshot of them is ever read. */
const BUNDLED_DATABASES = new Set(["information_schema", "performance_schema", "sys"]);

/**
 * Resolve a table reference in the statement's own database, or in the other database it names (completion Phase 2 C6),
 * as the server reads the name: `db.t` on MySQL / MariaDB, TiDB and ClickHouse, `db.schema.t` and `db..t` on SQL Server,
 * `db.schema.t` on CockroachDB, where `x.t` is the schema x's table first and then x.public.t (measured on v26.2.13).
 * PostgreSQL refuses a name in another database, Oracle has database links, and SQLite and DuckDB attach files the
 * snapshot does not list: there such a name resolves to nothing. `other` defaults to the index's own (SchemaIndex).
 */
export function tableOf(
  idx: SchemaIndex | null, t: TableInScope, kinds: ReadonlySet<ObjectKind> = RELATION_KINDS, other = idx?.otherDatabase,
): TableHit | Unread | undefined {
  if (!idx || t.isCte || t.isDerived || t.remote) return undefined;
  const d = knownDialect(idx.dialect);
  const name = foldIdentifier(t.name, !!t.quoted, d), schema = t.schema && foldIdentifier(t.schema, !!t.schemaQuoted, d);
  const inOther = (database: string, schemaThere: string | undefined): TableHit | Unread | undefined => {
    const db = idx.databases.find((x) => sameSchema(idx, x, database));
    const there = db === undefined || !other ? undefined : other(db);
    if (there === null) return { unread: db! };
    const obj = there && findObject(there, name, schemaThere, kinds);
    return obj && { obj, idx: there };
  };
  if (t.database) {
    const database = foldIdentifier(t.database, !!t.databaseQuoted, d);
    if (!sameSchema(idx, database, idx.database)) return d === "tsql" || d === "cockroachDb" ? inOther(database, schema) : undefined;
  }
  const obj = findObject(idx, name, schema, kinds);
  if (obj) return { obj, idx };
  if (!schema || t.database) return undefined;
  if (d === "mySql" || d === "clickHouse") {
    return sameSchema(idx, schema, idx.database) || (d === "mySql" && BUNDLED_DATABASES.has(schema.toLowerCase())) ? undefined : inOther(schema, schema);
  }
  if (d !== "cockroachDb") return undefined;
  if (!sameSchema(idx, schema, idx.database)) return inOther(schema, "public");
  const own = findObject(idx, name, "public", kinds);
  return own && { obj: own, idx };
}

/** tableOf's hit, where a schema not read yet says nothing (hover, the column picker, `*` expansion). */
export function tableHit(idx: SchemaIndex | null, t: TableInScope, kinds?: ReadonlySet<ObjectKind>): TableHit | undefined {
  const r = tableOf(idx, t, kinds);
  return r && "obj" in r ? r : undefined;
}

/** How an object of `at` is named for a reader of `idx`: `schema.name`, with its database where the schema does not say it. */
export function objectPath(idx: SchemaIndex | null, at: SchemaIndex, o: SnapObject): string {
  return `${at !== idx && o.schema !== at.database ? `${at.database}.` : ""}${o.schema}.${o.name}`;
}

/**
 * The full names, in parts, of the unaliased tables whose short name does not mean them: another table of the name stands
 * at their query level (`orders, crm.orders`: `orders.id` is ambiguous) or at one further in, which hides it. Their
 * columns are written `shop.orders.id` and `crm.orders.id` and never mix (each engine takes them; measured on MySQL,
 * MariaDB and CockroachDB). The same table in a subquery and around it is one name for one table: it stays short.
 */
export function sharedNames(idx: SchemaIndex | null, tables: TableInScope[], hitOf: (t: TableInScope) => TableHit | undefined): Map<TableInScope, string[]> {
  const out = new Map<TableInScope, string[]>();
  if (!idx || tables.length < 2) return out;
  const byName = new Map<string, TableInScope[]>();
  for (const t of tables) {
    if (t.alias !== undefined || t.isCte || t.isDerived) continue;
    const k = nameKey(t.name, !!t.quoted, idx.dialect, idx.nameMatch === "exactTables");
    const list = byName.get(k);
    if (list) list.push(t); else byName.set(k, [t]);
  }
  for (const list of byName.values()) {
    if (list.length < 2) continue;
    const hits = list.map(hitOf);
    const apart = hits.some((h) => h && h.idx !== idx);
    // Not known (a database not read yet): another table unless it is written the same.
    const written = (t: TableInScope) => `${t.database ?? ""}.${t.schema ?? ""}`;
    const differs = (i: number, j: number) => (hits[i] && hits[j] ? hits[i].obj !== hits[j].obj : written(list[i]) !== written(list[j]));
    list.forEach((t, i) => {
      const h = hits[i];
      if (h && list.some((u, j) => j !== i && (u.depth ?? 0) >= (t.depth ?? 0) && differs(i, j))) out.set(t, [...(apart && h.obj.schema !== h.idx.database ? [h.idx.database] : []), h.obj.schema, h.obj.name]);
    });
  }
  return out;
}

/** A synonym's target object when the snapshot has it (its columns are the synonym's), else the object itself. */
export function synonymTarget(idx: SchemaIndex | null, o: SnapObject): SnapObject {
  if (!idx || o.kind !== "synonym" || o.targetObjectId == null) return o;
  return idx.byId.get(o.targetObjectId) ?? o;
}

export function isDefaultSchema(idx: SchemaIndex, schema: string): boolean {
  return sameSchema(idx, schema, idx.defaultSchema);
}

export const ALL_KINDS: ReadonlySet<ObjectKind> = new Set<ObjectKind>(["table", "view", "proc", "func", "tvf", "type", "sequence", "synonym"]);
export { RELATION_KINDS };

/** An index's foreign keys by the table that holds them and by the table they reference. */
export interface FkLookup { byParent: Map<number, SnapFk[]>; byReferenced: Map<number, SnapFk[]> }

/**
 * The foreign keys of an index by table, built once per SchemaIndex (a schema change builds a new index; `fks` is never
 * changed in place): column details and JOIN items asked every FK of the schema for each column or table (completion audit H9).
 */
const FK_LOOKUP = new WeakMap<SchemaIndex, FkLookup>();
export function fkLookup(idx: SchemaIndex): FkLookup {
  let l = FK_LOOKUP.get(idx);
  if (!l) {
    l = { byParent: new Map(), byReferenced: new Map() };
    for (const fk of idx.fks ?? []) {
      if (!fk) continue;
      let p = l.byParent.get(fk.parent);
      if (!p) l.byParent.set(fk.parent, (p = []));
      p.push(fk);
      let r = l.byReferenced.get(fk.referenced);
      if (!r) l.byReferenced.set(fk.referenced, (r = []));
      r.push(fk);
    }
    FK_LOOKUP.set(idx, l);
  }
  return l;
}

/**
 * What a column references through a foreign key: `schema.table.column` (`schema.table` when the referenced column is not
 * known), or undefined when it is not an FK column.
 */
export function fkReference(idx: SchemaIndex | null, objectId: number, column: string): string | undefined {
  if (!idx) return undefined;
  // A stored column's name: one that differs only in case is another column where the server tells them apart.
  const key = nameKey(column, true, idx.dialect);
  for (const fk of fkLookup(idx).byParent.get(objectId) ?? []) {
    if (fk.parent !== objectId) continue;
    const pair = fk.columns?.find((p) => nameKey(p.parent, true, idx.dialect) === key);
    if (!pair) continue;
    const ref = idx.byId.get(fk.referenced);
    // SQLite's `REFERENCES customers` without a column list may come without the referenced column: the table alone,
    // not `main.customers.` (code audit 2026-11-26, L10).
    if (!ref) return undefined;
    return pair.referenced ? `${ref.schema}.${ref.name}.${pair.referenced}` : `${ref.schema}.${ref.name}`;
  }
  return undefined;
}
