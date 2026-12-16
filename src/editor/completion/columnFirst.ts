// Column-first completion (completion Phase 2 slice 4): in a select list, a column of a table the query does not read yet.
// Accepting it writes the column and adds its table: the FROM where there is none, else a join the join graph knows, with
// the query's own names told apart from the new table's. The place is addPlace.ts's.
import type { Dialect, SnapColumn, SnapObject } from "../../ipc/contract";
import { nameKey } from "../../engines";
import { detailsPending } from "../../ipc/snapObject";
import { isAliasKeyword, suggestAlias } from "./alias";
import type { Place } from "./addPlace";
import { columnIndex, columnNamed, ownWord } from "./columnIndex";
import { isWord } from "./expressionStart";
import { wordsOf } from "./joinGraph";
import type { LevelNames } from "./levelNames";
import { aliasReads, tableJoins, type TableJoin, type Wanted } from "./joins";
import { fkLookup } from "./schemaIndex";
import { W, isPunct, lastStartingBefore } from "./scanner";
import { columnKey, endsOperand, isId, type Source, type SourceEnv } from "./joinSources";
import type { Token } from "./lexer";
import type { ColumnHit, ColumnQuery, SchemaIndex, TableInScope } from "./types";

export interface ForeignColumn {
  obj: SnapObject;
  column: SnapColumn;
  /** The column as it is written. */
  text: string;
  /** What is added at the place, without the gap: `FROM customers c`, `JOIN customers c ON o.customer_id = c.id`. */
  adds: string;
  /** What is written before the query's own names that the new table has too (`id` → `o.id`), by offset. */
  also: readonly { at: number; text: string }[];
  /** The table that gets several rows for one of its own by the join. */
  several?: string;
  /** The columns the join goes by, where there is another way to the same table. */
  by?: string;
}

/** A table of the query: what of it may be NULL, and whether its columns are all known. */
export interface LevelSource extends Source { nullable: boolean; known: boolean }

export interface ForeignPlace {
  /** Set when columns are still being looked for (SchemaIndex.searchColumns). */
  searching?: boolean;
  env: SourceEnv;
  place: Place;
  /** The word typed, and the qualifier before it when the statement does not know it (`c.full|`). */
  prefix: string;
  alias?: { name: string; quoted: boolean };
  /** What the statement takes from that qualifier already, and the select list's columns without one (name keys). */
  wanted: readonly Wanted[];
  bare: ReadonlySet<string>;
  /** The query's tables a join can start from, first to last, and all of them. */
  sources: readonly LevelSource[];
  all: readonly LevelSource[];
  /** The names the query writes without a table; none for a query without a FROM. */
  names?: LevelNames;
  /**
   * The engine holds its tables to their foreign keys (ClickHouse has none, SQLite and TiDB may keep rows that break one).
   * Not enough for a plain JOIN: the snapshot does not say whether a key was ever checked (OPEN-ITEMS 2026-12-16, slice 4).
   */
  keysHold: boolean;
  /** The query counts its rows: no join that repeats them. */
  counts: boolean;
  /** Tables the statement names in another of its queries (a UNION's other branch, a CTE). */
  named: ReadonlySet<SnapObject>;
  /** The statement's CTEs: what a query after them most often reads. */
  ctes: readonly SnapObject[];
  taken: ReadonlySet<string>;
  usage?: ReadonlyMap<string, number>;
  /** The generated alias of a table; undefined where the user wants none. */
  aliasFor(o: SnapObject, taken: ReadonlySet<string>): string | undefined;
  table(o: SnapObject): string;
  column(o: SnapObject, c: SnapColumn): string;
}

/** Rows at most, and tables (or ways to one) per column name. */
const MAX_ROWS = 40, MAX_TABLES = 4;
/** Column names looked at for a word, the shortest first, and tables of one of them. */
const MAX_NAMES = 80, MAX_HOLDERS = 8;
/** Tables something speaks for (a name in the statement, its other columns, a use before) that are looked at for their own sake. */
const MAX_LIKELY = 100;
/** Other columns of the statement a table is asked to have (MetadataService.MaxHaving takes 100), and the longest name sent. */
const MAX_HAVING = 50, MAX_SENT_NAME = 256;
/** Linked tables asked about at once (MetadataService.MaxDetailIds takes 1,000). */
const MAX_ASKED = 1_000;
/** A column this many tables have says nothing of which one is meant (`id`, `status`, `created_at`). */
const COMMON = 8;

/** The letters that must be typed before columns of other tables are guessed at, and before a guess may be the list's first row. */
export const FOREIGN_LETTERS = 2, LEAD_LETTERS = 3;

interface Guess {
  obj: SnapObject;
  column: SnapColumn;
  /** How it ranks, the least first: how the alias reads, then the link or how common the name is. */
  key: number[];
  /** How many of the statement's other columns its table has, where its own are not read (SchemaIndex.searchColumns). */
  having?: number;
  /** The column's name begins with what its table holds (ownWord). */
  own?: boolean;
  join?: TableJoin;
}

export function foreignColumns(p: ForeignPlace): ForeignColumn[] {
  const { idx, dialect } = p.env;
  const low = p.prefix.toLowerCase();
  const own = p.alias && p.wanted.find((w) => nameKey(w.alias, w.quoted, dialect) === nameKey(p.alias!.name, p.alias!.quoted, dialect));
  const guesses = p.place.kind === "from" ? unlinked(p, low, own?.columns) : linked(p, low);
  // Of the statement's other columns: those of its alias must all be there, those without a table count for one that has them.
  const has = (g: Guess, keys: ReadonlySet<string>) => {
    if (!g.obj.columns) return Math.min(keys.size, g.having ?? 0);
    let n = 0;
    for (const c of g.obj.columns) if (keys.has(nameKey(c.name, true, dialect))) n++;
    return n;
  };
  const hub = fkLookup(idx).byReferenced;
  const used = (o: SnapObject, c: SnapColumn) => (p.usage?.size ? (p.usage.get(`${o.schema}.${o.name}`.toLowerCase()) ?? p.usage.get(o.name.toLowerCase()) ?? 0) + (p.usage.get(c.name.toLowerCase()) ?? 0) : 0);
  const asked = p.place.kind === "from" ? p.bare : NONE;
  const kept = guesses.filter((g) => !own || !g.obj.columns || has(g, own.columns) === own.columns.size);
  for (const g of kept) {
    const { obj: o, column: c } = g;
    g.key = [
      ...g.key, // how the alias reads, the link
      p.named.has(o) ? 0 : 1,
      asked.size - has(g, asked), // the columns the list names without a table: of one that has them too
      -Math.min(9999, Math.floor(used(o, c))),
      c.name.length === low.length ? 0 : 1,
      g.own ?? ownWord(o, c.name) ? 0 : 1,
      o.kind === "table" ? 0 : 1,
      -(hub.get(o.id)?.length ?? 0),
      c.name.length, o.name.length,
    ];
  }
  kept.sort((a, b) => {
    for (let i = 0; i < a.key.length; i++) if (a.key[i] !== b.key[i]) return a.key[i] - b.key[i];
    return a.column.name < b.column.name ? -1 : a.column.name > b.column.name ? 1 : a.obj.name < b.obj.name ? -1 : 1;
  });
  const out: ForeignColumn[] = [];
  const per = new Map<string, number>();
  for (const g of kept) {
    if (out.length >= MAX_ROWS) break;
    const n = per.get(g.column.name.toLowerCase()) ?? 0;
    if (n >= MAX_TABLES) continue;
    const row = g.join ? joined(p, g, g.join, kept) : read(p, g);
    if (!row) continue;
    per.set(g.column.name.toLowerCase(), n + 1);
    out.push(row);
  }
  return out;
}
const NONE: ReadonlySet<string> = new Set();

/**
 * What a table added is called: the alias typed for it, the generated one, or its own name; undefined where that means
 * something in the statement already. Without aliases wanted one is written all the same where the name is taken: by a table
 * of the query, of one around it or between the two, whose columns the new table would hide.
 */
function nameFor(p: ForeignPlace, o: SnapObject, also: readonly string[] = [], typed: ForeignPlace["alias"] | null = p.alias): { alias?: string; ref: string } | undefined {
  if (typed) { const alias = p.env.written(typed.name, typed.quoted); return { alias, ref: alias }; }
  const own = o.name.toLowerCase();
  const taken = new Set([...p.taken, ...also, ...[...(p.names?.heads ?? [])].map((h) => h.toLowerCase())]);
  // A CTE's name is among them by its definition alone; read by the statement's own query, it hides nothing.
  if (o.id < 0 && p.place.alone) taken.delete(own);
  // ClickHouse: a table answers to its own name beside its alias, and takes it from another one's alias.
  if (p.env.dialect === "clickHouse") {
    for (const s of p.all) if (s.obj) taken.add(s.obj.name.toLowerCase());
    if (taken.has(own)) return undefined;
  }
  const alias = p.aliasFor(o, taken) ?? (taken.has(own) ? suggestAlias(o.name, taken) : undefined);
  if (alias === undefined) return { ref: p.env.stored(o.name) };
  return taken.has(alias.toLowerCase()) ? undefined : { alias, ref: alias };
}
const referred = (p: ForeignPlace, o: SnapObject, alias: string | undefined): string => `${p.table(o)}${alias ? ` ${alias}` : ""}`;

/** A row that gives the query its FROM. */
function read(p: ForeignPlace, g: Guess): ForeignColumn | undefined {
  const called = nameFor(p, g.obj), name = p.column(g.obj, g.column);
  if (!called) return undefined;
  const { alias } = called;
  return { obj: g.obj, column: g.column, text: p.alias || !alias ? name : `${alias}.${name}`, adds: `FROM ${referred(p, g.obj, alias)}`, also: [] };
}

/** A row that joins its table to the query's; undefined where the query's own names would then mean two things. */
function joined(p: ForeignPlace, g: Guess, j: TableJoin, guesses: readonly Guess[]): ForeignColumn | undefined {
  const between = j.via?.source.obj;
  const from = j.from as LevelSource;
  const also = told(p, between ? [between, g.obj] : [g.obj], g);
  const called = nameFor(p, g.obj);
  if (!also || !called) return undefined;
  const { alias, ref } = called;
  // Whether its key is the primary one is known once its columns are read: one row then, not several.
  if (j.several && j.condition.up && !j.via && detailsPending(g.obj)) p.env.idx.details?.want([g.obj]);
  // Every row of the query stays, also where its key points at nothing. ClickHouse holds no key to be one of its kind: of
  // several rows with it ANY takes one.
  const word = p.env.dialect === "clickHouse" && !j.several ? "LEFT ANY JOIN" : "LEFT JOIN";
  const on = (c: TableJoin["condition"], l: string, r: string) => c.pairs.map(([x, y]) => `${l}.${x.text} = ${r}.${y.text}`).join(" AND ");
  let adds: string;
  if (j.via) {
    const link = nameFor(p, between!, [ref.toLowerCase()], null);
    if (!link) return undefined;
    const { alias: mid, ref: m } = link;
    adds = `${word} ${referred(p, between!, mid)} ON ${on(j.condition, from.ref, m)}${p.place.gap}${word} ${referred(p, g.obj, alias)} ON ${on(j.via.condition, m, ref)}`;
  } else adds = `${word} ${referred(p, g.obj, alias)} ON ${on(j.condition, from.ref, ref)}`;
  const side = (x: TableJoin) => (x.via ? [...x.condition.pairs.map(([, y]) => y), ...x.via.condition.pairs.map(([y]) => y)] : x.condition.pairs.map(([a, b]) => (x.condition.up ? a : b))).map((c) => c.name).join(", ");
  const other = guesses.some((x) => x !== g && x.obj === g.obj && x.column === g.column);
  return {
    obj: g.obj, column: g.column, text: p.alias ? p.column(g.obj, g.column) : `${ref}.${p.column(g.obj, g.column)}`, adds, also,
    ...(j.several ? { several: oneOf(from.obj?.name ?? from.ref) } : {}), ...(other ? { by: side(j) } : {}),
  };
}

/** `orders` → `order`, where the ending is sure; else the name and `row`. */
function oneOf(table: string): string {
  const low = table.toLowerCase();
  return low.length > 3 && low.endsWith("s") && !"aeious".includes(low[low.length - 2]) ? table.slice(0, -1) : `${table} row`;
}

/**
 * What tells the query's own names from the same ones of the tables added: each name's table now, before it. Undefined when
 * the query is not understood (levelNames.ts), when one's table is not certain, or when a name is one of the new tables'
 * alone: it means something else today.
 */
function told(p: ForeignPlace, added: readonly SnapObject[], g: Guess): { at: number; text: string }[] | undefined {
  const { dialect } = p.env;
  if (!p.names) return undefined;
  const { names, stars, outputs, implied, understood, tables } = p.names;
  // A table of the query that is not among them (one no name reaches) has columns too.
  const all = p.all.length === tables && p.all.every((s) => s.known);
  if (stars.length && tables !== 1) return undefined;
  if (stars.length && !p.all.length) return undefined;
  const out = stars.map((at) => ({ at, text: `${p.all[0].ref}.` }));
  const unread = added.filter(detailsPending);
  if (unread.length && names.length) {
    // The sidecar said how many of these names the table has: none is enough.
    if (unread.length > 1 || unread[0] !== added[added.length - 1] || g.having !== 0) { p.env.idx.details?.want(unread); return undefined; }
  }
  const theirs = new Set(added.flatMap((o) => (o.columns ?? []).map((c) => nameKey(c.name, true, dialect))));
  for (const n of names) {
    if (!theirs.has(n.key)) continue;
    if (!understood || n.fixed) return undefined;
    // The select list's own name is what ORDER BY means, as long as the new column does not have it too.
    if (outputs.has(n.key)) { if (n.order && n.key !== nameKey(g.column.name, true, dialect)) continue; return undefined; }
    if (n.order && implied.has(n.key)) return undefined;
    const owners = p.all.filter((s) => s.columns.some((c) => columnKey(c, dialect) === n.key));
    if (owners.length !== 1 || !all) return undefined;
    out.push({ at: n.at, text: `${owners[0].ref}.` });
  }
  return out.sort((a, b) => a.at - b.at);
}

// ---- which tables ----

/** The sidecar's answer, or what is known until it comes. */
function search(p: ForeignPlace, query: ColumnQuery): readonly ColumnHit[] {
  if (query.prefix.length > MAX_SENT_NAME || (query.alias?.length ?? 0) > MAX_SENT_NAME) return [];
  const hits = p.env.idx.searchColumns?.(query);
  if (!hits && p.env.idx.searchColumns) p.searching = true;
  return hits ?? [];
}
/** The names asked about with it: those that can be a stored one's. */
const askable = (names: Iterable<string>): { having?: string[] } => {
  const having = [...new Set(names)].filter((n) => n.length > 0 && n.length <= MAX_SENT_NAME);
  return having.length ? { having: having.slice(0, MAX_HAVING) } : {};
};

/** The columns that start with `low` of the tables a schema sent by name has read so far; how many others have one is not known. */
function readColumns(idx: SchemaIndex, low: string): ColumnHit[] {
  const out: ColumnHit[] = [];
  for (const obj of idx.objects) {
    if (!obj.columns || (obj.kind !== "table" && obj.kind !== "view")) continue;
    for (const column of obj.columns) if (column.name.toLowerCase().startsWith(low)) out.push({ obj, column, tables: 2, having: 0 });
    if (out.length >= MAX_NAMES) break;
  }
  return out;
}

/** Nothing is read yet: every table that has such a column, or that the typed alias can stand for. */
function unlinked(p: ForeignPlace, low: string, must: ReadonlySet<string> = NONE): Guess[] {
  const { idx } = p.env;
  const index = columnIndex(idx);
  const out: Guess[] = [];
  for (const o of p.ctes) {
    const reads = p.alias ? aliasReads(p.alias.name, o.name) : 0;
    if (p.alias && !reads) continue;
    for (const column of o.columns!) if (column.name.toLowerCase().startsWith(low)) out.push({ obj: o, column, key: [-reads - (p.alias ? 0.5 : 1), 0] });
  }
  if (!index) {
    if (!idx.details) return out; // still being worked out: no keystroke does it
    const asked = askable(must.size ? must : p.bare);
    const hits = search(p, { prefix: low, ...(p.alias ? { alias: p.alias.name } : {}), ...asked });
    // No answer (yet, or the sidecar is not there): the tables read so far.
    for (const h of hits.length ? hits : readColumns(idx, low)) {
      const reads = p.alias ? aliasReads(p.alias.name, h.obj.name) : 0;
      if (p.alias && (!reads || (must.size && h.having < (asked.having?.length ?? 0)))) continue;
      out.push({ obj: h.obj, column: h.column, key: [-reads, h.tables > COMMON ? 1 : 0], having: h.having });
    }
    return out;
  }
  if (!low && !p.alias) return out;
  if (p.alias) {
    const names = [...must].map((n) => n.toLowerCase());
    let n = 0;
    for (const { obj: o, reads } of index.readAs(p.alias.name)) {
      const columns = (o.columns ?? []).filter((c) => c.name.toLowerCase().startsWith(low));
      if (!columns.length || !names.every((x) => columnNamed(o, x))) continue;
      for (const column of columns.slice(0, MAX_ROWS)) out.push({ obj: o, column, key: [-reads, 0] });
      if (++n >= MAX_HOLDERS) break; // the best readings come first
    }
    return out;
  }
  const add = (obj: SnapObject, column: SnapColumn, common: boolean, own?: boolean) => out.push({ obj, column, own, key: [0, common ? 1 : 0] });
  // What something speaks for, whatever its names' lengths; then the shortest names, a few tables of each.
  const likely = new Set(p.named);
  for (const b of p.bare) { const t = index.tablesOf(b.toLowerCase()); if (t.length <= MAX_LIKELY) for (const o of t) likely.add(o); }
  for (const key of p.usage?.keys() ?? []) { if (likely.size >= MAX_LIKELY) break; for (const o of idx.byName.get(key) ?? []) likely.add(o); }
  const seen = new Set<SnapObject>([...likely].slice(0, MAX_LIKELY));
  for (const o of seen) if (o.kind === "table" || o.kind === "view") for (const c of o.columns ?? []) if (c.name.toLowerCase().startsWith(low)) add(o, c, index.tablesOf(c.name.toLowerCase()).length > COMMON);
  for (const { name, tables, own } of index.starting(low, MAX_NAMES)) {
    const some = new Set([...own.slice(0, MAX_HOLDERS), ...(tables.length > COMMON * MAX_HOLDERS ? [] : tables.slice(0, MAX_HOLDERS))]);
    const theirs = new Set(own.slice(0, MAX_HOLDERS));
    for (const o of some) if (!seen.has(o)) add(o, columnNamed(o, name)!, tables.length > COMMON, theirs.has(o));
  }
  return out;
}

/** The query reads tables: the columns of those that join to them, by one link or over a link table, each way on its own. */
function linked(p: ForeignPlace, low: string): Guess[] {
  const out: Guess[] = [];
  const joins = tableJoins(p.env, p.sources, (o) => !o.columns || o.columns.some((c) => c.name.toLowerCase().startsWith(low))).filter((j) => !(p.counts && j.several) && !p.all.some((s) => s.obj === j.to.obj || (j.via && s.obj === j.via.source.obj)));
  // A large schema's tables whose columns are not read: the sidecar has them, and says whether the query's names are among them.
  const unread = [...new Set(joins.map((j) => j.to.obj!).filter(detailsPending))].slice(0, MAX_ASKED);
  const hits = new Map<SnapObject, ColumnHit[]>();
  if (unread.length) {
    const asked = askable((p.names?.names ?? []).map((n) => n.key));
    const all = new Set((p.names?.names ?? []).map((n) => n.key)).size === (asked.having?.length ?? 0);
    for (const h of search(p, { prefix: low, ...(p.alias ? { alias: p.alias.name } : {}), ids: unread.map((o) => o.id), ...asked })) {
      hits.set(h.obj, [...(hits.get(h.obj) ?? []), all ? h : { ...h, having: 1 }]);
    }
  }
  for (const j of joins) {
    const o = j.to.obj!;
    const role = j.condition.up && !j.via && j.condition.pairs.length === 1 ? wordsOf(j.condition.pairs[0][0].name).slice(0, -1) : [];
    const reads = p.alias ? aliasReads(p.alias.name, o.name, role) : 0;
    if (p.alias && !reads) continue;
    const found = hits.get(o);
    const columns = found?.map((h) => h.column) ?? (o.columns ?? []).filter((c) => c.name.toLowerCase().startsWith(low));
    for (const column of columns) out.push({ obj: o, column, join: j, having: found?.[0].having, key: [j.several ? 1 : 0, -reads, (j.via ? 2 : 0) + (j.condition.kind === "name" ? 1 : 0)] });
  }
  return out;
}

// ---- what the statement says already ----

/** Words most statements hold: the letters that begin one mean it before any column is guessed at. */
const COMMON_WORDS = ["CASE", "DISTINCT", "TOP", "NULL", "NOT", "EXISTS", "FROM", "ALL", "INTERVAL", "CAST", "CONVERT", "WHERE"];
/** The letters begin a common word or one of the dialect's functions. */
export function startsCommonWord(letters: string, functions: Iterable<string>): boolean {
  const up = letters.toUpperCase();
  if (COMMON_WORDS.some((w) => w.startsWith(up))) return true;
  for (const f of functions) if (f.toUpperCase().startsWith(up)) return true;
  return false;
}

/** A name that can stand as a new alias as it is written. */
export const plainAlias = (name: string): boolean => !isAliasKeyword(name);

/** The columns the select list of the word names without a table (name keys): what their table must have. */
export function bareColumns(T: readonly Token[], word: number, place: Place, dialect: Dialect): Set<string> {
  const out = new Set<string>();
  for (let i = place.select + 1; i <= place.after; i++) {
    const t = T[i];
    if (i === word || (t.kind !== "ident" && t.kind !== "qident") || isPunct(T[i - 1], ".") || isPunct(T[i + 1], ".") || isPunct(T[i + 1], "(")) continue;
    // `total AS x`, `total x`: the alias is no column.
    if (W(T[i - 1]) === "AS" || endsOperand(T[i - 1])) continue;
    out.add(nameKey(t.value, t.kind === "qident", dialect));
  }
  return out;
}

/** The tables the statement names between two offsets, whatever query they are in: after FROM, JOIN, INTO and UPDATE. */
export function namedTables(T: readonly Token[], from: number, to: number, resolve: (t: TableInScope) => SnapObject | undefined): Set<SnapObject> {
  const out = new Set<SnapObject>();
  for (let i = lastStartingBefore(T as Token[], from) + 1; i < T.length && T[i].start < to; i++) {
    if (!isWord(T, i) || !["FROM", "JOIN", "INTO", "UPDATE"].includes(T[i].upper)) continue;
    const parts: Token[] = [];
    for (let j = i + 1; isId(T[j]); j += 2) { parts.push(T[j]); if (!isPunct(T[j + 1], ".")) break; }
    const name = parts.pop(), schema = parts.pop(), database = parts.pop();
    const o = name && resolve({
      name: name.value, quoted: name.kind === "qident", isCte: false, isDerived: false, ...(schema ? { schema: schema.value, schemaQuoted: schema.kind === "qident" } : {}),
      ...(database ? { database: database.value, databaseQuoted: database.kind === "qident" } : {}),
    });
    if (o) out.add(o);
  }
  return out;
}
