// Random nested statements over same-named tables, CTEs and aliases, and a small resolver that says which table each column
// text means to the server: the check of completion's names that does not depend on hand-picked cases (review of completion
// Phase 2 C6: naming by nested levels failed in three rounds of those). Tier 1: nestedNames.test.ts. Tier 2 reads the same
// cases from nestedNames.json (NestedNameTests.cs), which also runs the SQLite and DuckDB ones on the engines themselves.
import type { Dialect, SchemaSnapshot } from "../../../../ipc/contract";

/** Where a table lives: its database and schema (the same word where the database is the schema). */
interface Place { database: string; schema: string }
interface Table { place: Place; name: string; columns: string[]; /** The type of all its columns, its own: what tells an offered column's table. */ type: string }
interface Source { exposed: string; aliased: boolean; cte: boolean; table?: Table; columns: string[]; type: string; text: string }

// The rules below are the servers' own: CompletionOnServersTests runs the cases' probes on the fixture (read 2026-12-16 on
// SQL Server 2022, PostgreSQL 16, CockroachDB 26.2, MySQL 8.4, MariaDB 11.8, TiDB 8.5, Oracle 26ai, ClickHouse 26.8).

export interface NestedCase {
  id: string;
  /** The statement, `|` at the cursor. */
  sql: string;
  /** The same sources with `|` in a WHERE of the innermost query, to be replaced by a condition; only of a SELECT. */
  probe?: string;
  /**
   * The type of each table a column text can mean at the cursor ("CTE" for a CTE's) → every text that means one of its
   * columns, and no other table's. Of each column that has a text with a qualifier the list must hold one.
   */
  means: Record<string, string[]>;
  /**
   * Texts that mean a column of an aliased table by another name than its alias: `crm.x.id` for the alias x of a table of crm
   * (MySQL), the table's own name (ClickHouse). Right when offered, never asked for.
   */
  also?: Record<string, string[]>;
  /** Texts that mean a source outside the derived table the cursor is in: MariaDB knows none there, ClickHouse none where that table is joined to another. */
  outside?: string[];
}

const DIALECTS = ["tsql", "pg", "mySql", "oracle", "sqlite", "duckDb", "clickHouse", "cockroachDb"] as const satisfies readonly Dialect[];
/** TiDB runs MySQL's dialect: `tidb` has cases of its own for the sidecar's own service. */
export const NESTED_ENGINES = [...DIALECTS, "tidb"] as const;
export type NestedEngine = (typeof NESTED_ENGINES)[number];
export const dialectOfNested = (e: NestedEngine): Dialect => (e === "tidb" ? "mySql" : e);

const PLACES: Record<Dialect, Place[]> = {
  tsql: [{ database: "shop", schema: "dbo" }, { database: "shop", schema: "sales" }, { database: "crm", schema: "dbo" }],
  pg: [{ database: "shop", schema: "public" }, { database: "shop", schema: "sales" }],
  cockroachDb: [{ database: "shop", schema: "public" }, { database: "shop", schema: "sales" }, { database: "crm", schema: "public" }],
  mySql: [{ database: "shop", schema: "shop" }, { database: "crm", schema: "crm" }],
  clickHouse: [{ database: "shop", schema: "shop" }, { database: "crm", schema: "crm" }],
  oracle: [{ database: "shop", schema: "APP" }, { database: "shop", schema: "SALES" }],
  sqlite: [{ database: "shop", schema: "main" }, { database: "shop", schema: "crm" }],
  duckDb: [{ database: "shop", schema: "main" }, { database: "shop", schema: "crm" }],
  cql: [{ database: "shop", schema: "shop" }, { database: "crm", schema: "crm" }], // no nested queries: not in DIALECTS
};
const NAMES = ["orders", "leads", "items"];

/**
 * Engines whose `schema.name.column` also means a table whose alias is `name` (in that schema): all of these, run on each
 * (SQLite in NestedNameTests).
 */
const ALIAS_HAS_SCHEMA: ReadonlySet<Dialect> = new Set<Dialect>(["mySql", "sqlite", "oracle"]);
/** ClickHouse: a table or a CTE keeps its own name beside its alias. */
const KEEPS_NAME: ReadonlySet<Dialect> = new Set<Dialect>(["clickHouse"]);
const ownName = (s: Source): string => s.table?.name ?? (s.text.startsWith("(") ? s.exposed : s.text.split(" ")[0]);

const upper = (d: Dialect, s: string) => (d === "oracle" ? s.toUpperCase() : s);

export function nestedTables(d: Dialect): Table[] {
  return PLACES[d].flatMap((place, p) => NAMES.map((name, n) => ({
    place, name: upper(d, name), type: `t_${place.database}_${place.schema}_${name}`.toLowerCase(),
    columns: ["id", "total", `own${p}${n}`].map((c) => upper(d, c)),
  })));
}

/** The snapshots of the connection: `shop`, the tab's database, and what a script can name beside it. */
export function nestedSnapshots(d: Dialect): SchemaSnapshot[] {
  const tables = nestedTables(d);
  return [...new Set(tables.map((t) => t.place.database))].map((database) => ({
    profileId: "p", database, status: "fresh" as const, fks: [],
    objects: tables.filter((t) => t.place.database === database).map((t, i) => ({
      id: i + 1, schema: t.place.schema, name: t.name, kind: "table" as const,
      columns: t.columns.map((name, k) => ({ name, type: t.type, nullable: true, identity: false, computed: false, pk: false, ordinal: k + 1 })),
    })),
  }));
}

/** A small seeded generator (mulberry32): the same cases on every machine. */
export function random(seed: number): () => number {
  let a = seed >>> 0;
  return () => {
    a = (a + 0x6d2b79f5) >>> 0;
    let t = Math.imul(a ^ (a >>> 15), 1 | a);
    t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t;
    return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
  };
}

/** The full name of a table as a script may write it, its database where the engine has one above the schema. */
function fullNames(d: Dialect, t: Table): string[] {
  const { database, schema } = t.place;
  if (d === "tsql" || d === "cockroachDb") return [`${database}.${schema}.${t.name}`, ...(database === "shop" ? [`${schema}.${t.name}`] : [])];
  return [`${schema}.${t.name}`];
}

/** CockroachDB: the names a table is written with say nothing against its being the other one. */
const answersTo = (s: Source, other: Source): boolean => {
  const written = s.text.split(".").slice(0, -1), { schema } = other.table!.place;
  return written.length === 0 || (written.length === 1 && written[0] === schema);
};

/**
 * What a column text means among the sources the cursor sees, innermost query level first: the first level where something
 * answers to it, if one thing does. Written from the SQL rules, without a look at the completion's code.
 */
function meaning(d: Dialect, levels: Source[][], text: string): Source | "ambiguous" | undefined {
  const parts = text.split(".");
  const column = parts.pop()!;
  for (const [n, level] of levels.entries()) {
    // ClickHouse: a table whose own name is another one's alias beside it cannot be named at all, not even its columns alone
    // (with the other one further in it can; completion does not tell the two apart).
    const lost = (s: Source) => KEEPS_NAME.has(d) && s.aliased && levels.slice(0, n + 1).flat().some((o) => o !== s && o.exposed === ownName(s) && (o.table !== s.table || o.cte !== s.cte || o.text[0] === "("));
    // MySQL: a CTE answers to its name under every database (TiDB: under the current one, MariaDB: under none).
    if (d === "mySql" && parts.length === 2 && level.some((s) => s.cte && s.exposed === parts[1])) return "ambiguous";
    const hits = level.filter((s) => {
      if (parts.length === 0) return s.columns.includes(column);
      if (parts.length === 1) return s.exposed === parts[0] || (KEEPS_NAME.has(d) && ownName(s) === parts[0]);
      if (!s.table) return false;
      const name = parts[parts.length - 1], { database, schema } = s.table.place;
      if (schema !== parts[parts.length - 2] || (parts.length === 3 && database !== parts[0])) return false;
      // `schema.name` without its database is the current one's on SQL Server, the one of either on CockroachDB.
      if (d === "tsql" && parts.length === 2 && database !== "shop") return false;
      return !s.aliased || KEEPS_NAME.has(d) ? s.table.name === name : ALIAS_HAS_SCHEMA.has(d) && s.exposed === name;
    });
    if (hits.length > 1 || hits.some(lost)) return "ambiguous";
    // CockroachDB: a table written with fewer names before it in the list answers to the longer name of another one too.
    if (d === "cockroachDb" && hits.length === 1 && parts.length > 1 && level.slice(0, level.indexOf(hits[0])).some((s) => !s.aliased && s.table && s.table !== hits[0].table && s.table.name === hits[0].table!.name && answersTo(s, hits[0]))) return "ambiguous";
    if (hits.length === 1) return hits[0].columns.includes(column) ? hits[0] : undefined;
  }
  return undefined;
}

export function nestedCase(engine: NestedEngine, seed: number): NestedCase {
  const d = dialectOfNested(engine);
  const next = random(seed * 7919 + NESTED_ENGINES.indexOf(engine));
  const pick = <T,>(xs: readonly T[]): T => xs[Math.floor(next() * xs.length)];
  const chance = (p: number) => next() < p;
  const tables = nestedTables(d);
  const ctes = [...new Set(Array.from({ length: pick([0, 0, 1, 1, 2]) }, () => upper(d, pick([...NAMES, "recent"]))))];
  const from = d === "oracle" ? " FROM DUAL" : "";
  const cteColumns = (name: string) => [upper(d, "id"), upper(d, `c_${name.toLowerCase()}`)];

  /** A table or CTE of a level written before this one, perhaps in another of its spellings: the same name for one thing. */
  const again: Source[] = [];
  const source = (): Source => {
    if (again.length && chance(0.4)) {
      const s = pick(again);
      if (s.cte || s.aliased) return { ...s };
      return { ...s, text: chance(0.5) ? s.text : pick(fullNames(d, s.table!)) };
    }
    if (ctes.length && chance(0.3)) {
      const name = pick(ctes), alias = chance(0.2) ? upper(d, pick([...NAMES, "x"])) : undefined;
      return { exposed: alias ?? name, aliased: !!alias, cte: true, columns: cteColumns(name), type: "CTE", text: alias ? `${name} ${alias}` : name };
    }
    if (chance(0.15)) {
      const name = upper(d, pick([...NAMES, "x"])), columns = [upper(d, "id"), upper(d, `q_${name.toLowerCase()}`)];
      return { exposed: name, aliased: true, cte: true, columns, type: "CTE", text: `(SELECT 1 AS ${columns[0]}, 2 AS ${columns[1]}${from}) ${name}` };
    }
    const table = pick(tables);
    const bare = table.place === PLACES[d][0] && !ctes.includes(table.name) && chance(0.7);
    // `db.t` is db.public.t on CockroachDB; SQL Server's `db..t` its default schema's.
    const forms = [...fullNames(d, table), ...(d === "cockroachDb" && table.place.database === "crm" ? [`crm.${table.name}`] : []), ...(d === "tsql" && table.place.schema === "dbo" ? [`${table.place.database}..${table.name}`] : [])];
    const alias = chance(0.3) ? upper(d, pick([...NAMES, "x", "y"])) : undefined;
    const text = bare ? table.name : pick(forms);
    return { exposed: alias ?? table.name, aliased: !!alias, cte: false, table, columns: table.columns, type: table.type, text: alias ? `${text} ${alias}` : text };
  };
  /** A FROM list a server takes: two sources share a name only as two different tables without aliases. */
  const list = (): Source[] => {
    const out = [source()];
    for (let tries = 0; tries < 6 && out.length < 3 && chance(0.6); tries++) {
      const s = source();
      const clashes = out.filter((o) => o.exposed === s.exposed || (KEEPS_NAME.has(d) && ownName(o) === ownName(s)));
      // SQL Server takes no two tables of one name in a FROM list, whatever their schemas and databases.
      if (clashes.length && d === "tsql") continue;
      if (clashes.every((c) => c.table && s.table && c.table !== s.table && !c.aliased && !s.aliased && !KEEPS_NAME.has(d))) out.push(s);
    }
    return out;
  };

  const depth = pick([1, 2, 2, 2, 3, 3]);
  const levels = Array.from({ length: depth }, () => { const l = list(); again.push(...l); return l; }); // outermost first
  const inSelect = chance(0.5);
  // A level may hold the next one as a derived table of its own FROM, which does not see its siblings (DuckDB's does).
  const derived = levels.map((_, i) => i < depth - 1 && chance(0.2));
  const nest = chance(0.5) || d === "clickHouse" ? "WHERE EXISTS (SELECT 1 FROM " : "WHERE 1 IN (SELECT 1 FROM "; // ClickHouse: no IN over an outer column
  const froms = levels.map((l) => l.map((s) => s.text).join(", "));
  const write = (select: boolean): string => {
    let sql = "", close = "";
    for (let i = 0; i < depth; i++) {
      const last = i === depth - 1;
      const head = i === 0 ? `SELECT ${last && select ? "|" : "1 AS n"} FROM ` : "";
      sql += `${head}${froms[i]}`;
      if (last) { sql += select ? "" : " WHERE |"; break; }
      const open = derived[i] ? ", (SELECT 1 AS one FROM " : ` ${nest}`;
      close = `${derived[i] ? ") d" + i : ")"}${close}`;
      sql += last && select ? "" : i + 1 === depth - 1 && select ? open.replace(/SELECT 1( AS one)?/, "SELECT |") : open;
    }
    return `${ctes.length ? `WITH ${ctes.map((c) => `${c} AS (SELECT 1 AS ${cteColumns(c)[0]}, 2 AS ${cteColumns(c)[1]}${from})`).join(", ")} ` : ""}${sql}${close}`;
  };

  // What the cursor sees, innermost first: every level but one that holds the next as a derived table.
  const visible = levels.filter((_, i) => !derived[i] || d === "duckDb").reverse();
  const inner = levels.slice(derived.lastIndexOf(true) + 1);
  const means: Record<string, string[]> = {}, also: Record<string, string[]> = {};
  const texts = (s: Source, c: string) => [c, `${s.exposed}.${c}`, ...(s.table && !s.aliased ? fullNames(d, s.table).map((f) => `${f}.${c}`) : [])];
  const outside: string[] = [];
  for (const t of new Set(visible.flat().flatMap((s) => s.columns.flatMap((c) => texts(s, c))))) {
    const m = meaning(d, visible, t);
    if (typeof m !== "object") continue;
    if (inner.length < levels.length && !inner.some((l) => l.includes(m))) outside.push(t);
    const parts = t.split(".");
    const odd = m.aliased && (parts.length > 2 || (parts.length === 2 && parts[0] !== m.exposed));
    ((odd ? also : means)[m.type] ??= []).push(t);
  }
  return { id: `${engine}-${seed}`, sql: write(inSelect), probe: write(false), means, ...(Object.keys(also).length ? { also } : {}), ...(outside.length ? { outside } : {}) };
}

/** The cases the sidecar reads: a fixed number per engine (the webview's own test runs more). */
export const NESTED_FILE_CASES = 50;
export const nestedFile = () => ({
  about: "Generated by fixtures/nestedNames.ts; nestedNames.test.ts fails when it is not up to date and says how to write it.",
  engines: NESTED_ENGINES.map((engine) => ({
    engine, snapshots: nestedSnapshots(dialectOfNested(engine)),
    cases: Array.from({ length: NESTED_FILE_CASES }, (_, i) => nestedCase(engine, i + 1)),
  })),
});
