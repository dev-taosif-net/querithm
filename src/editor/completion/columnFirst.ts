// Column-first completion (completion Phase 2 slice 4): in a select list, a column of a table the statement does not read
// yet. Accepting it writes the column and adds its table: the FROM where there is none, else a join the join graph knows.
// Where the table goes is read on the lexer's tokens (CLAUDE.md §2); where that is not certain, nothing is offered.
import type { Dialect, SnapColumn, SnapObject } from "../../ipc/contract";
import { nameKey } from "../../engines";
import { detailsPending } from "../../ipc/snapObject";
import { isAliasKeyword } from "./alias";
import { columnIndex, columnNamed, ownWord } from "./columnIndex";
import { isWord, startsExpressionAfter } from "./expressionStart";
import { aliasReads, joinWords, tableJoins, type Wanted } from "./joins";
import { fkLookup } from "./schemaIndex";
import { W, isPunct, lastStartingBefore } from "./scanner";
import { endsOperand, isId, type Source, type SourceEnv } from "./joinSources";
import type { Token } from "./lexer";
import type { ColumnHit, ColumnQuery, SchemaIndex, TableInScope } from "./types";

// ---- where the table goes ----

/** Where a table is added to the query the cursor is in: right after the token at `after`, on a line of its own or not. */
export interface Place {
  /** `from`: the query has none, the select list ends at `after`. `join`: its FROM does. */
  kind: "from" | "join";
  after: number;
  /** What stands between that token and what is added: a space, or a line break and the indentation. */
  gap: string;
  /** The parentheses that are still open at the word, which is the last thing written: they are closed first. */
  close: string;
  /** The SELECT's token. */
  select: number;
  /** The FROM's token (`join`), else -1. */
  from: number;
  /** The last comma of the FROM: only what stands after it can be named in a join's condition. */
  comma: number;
}

const LIST_ENDS = new Set([
  "FROM", "WHERE", "GROUP", "HAVING", "ORDER", "UNION", "EXCEPT", "INTERSECT", "MINUS", "LIMIT", "WINDOW", "QUALIFY", "PREWHERE", "OFFSET", "FETCH", "FOR",
  "OPTION", "SETTINGS", "FORMAT", "CONNECT", "START", "USING",
]);
/** What makes the end of a FROM something this reader does not place a join after. */
const NOT_SURE = new Set(["INTO", "ARRAY", "PIVOT", "UNPIVOT", "MATCH_RECOGNIZE", "LATERAL", "MODEL", "VALUES"]);
const SETS = new Set(["UNION", "EXCEPT", "INTERSECT", "MINUS", "ALL"]);
const NO_ON = new Set(["CROSS", "NATURAL", "POSITIONAL"]);
/** The last token of a select list or of a FROM: an operand, or the star. */
const closes = (t: Token | undefined): boolean => endsOperand(t) || (t?.kind === "operator" && t.value === "*");

/**
 * The place for the query whose select list the token at `at` is the last of, before the word typed (`word`, -1 when none
 * is), in a statement between the offsets `start` and `end`. Undefined where the cursor is in no select list, or the place is not certain.
 */
export function placeFor(text: string, T: readonly Token[], at: number, word: number, start: number, end: number): Place | undefined {
  // Back to this query's SELECT, out of the calls and groups the word is in.
  let select = -1, past = false;
  for (let i = at, depth = 0, n = 0; i >= 0 && n < 4096; i--, n++) {
    const t = T[i];
    if (isPunct(t, ")")) depth++;
    else if (isPunct(t, "(")) {
      // `OVER (ORDER BY |`, `FILTER (WHERE |`, `EXTRACT(YEAR FROM |`: a clause of the call's own.
      if (depth > 0) depth--; else past = false;
    } else if (isPunct(t, ";") || t.kind === "go") return undefined;
    else if (depth === 0 && isWord(T, i)) {
      if (t.upper === "SELECT") { select = i; break; }
      if (LIST_ENDS.has(t.upper) || NOT_SURE.has(t.upper)) past = true;
    }
  }
  if (select < 0 || past) return undefined;
  // DuckDB's `FROM t SELECT a`: the FROM comes first.
  for (let i = select - 1, depth = 0; i >= 0 && T[i].start >= start; i--) {
    if (isPunct(T[i], ")")) depth++;
    else if (isPunct(T[i], "(")) { if (depth-- === 0) break; } else if (depth === 0 && isWord(T, i)) {
      if (T[i].upper === "FROM") return undefined;
      if (SETS.has(T[i].upper)) break;
    }
  }
  // On to the end of the list, then of the FROM.
  let from = -1, comma = -1, last = select, open = 0, next = -1, depth = 0;
  for (let i = select + 1; i < T.length; i++) {
    const t = T[i];
    if (t.start >= end && i !== word) { next = i; break; }
    if (isPunct(t, "(")) depth++;
    else if (isPunct(t, ")")) { if (depth === 0) { next = i; break; } depth--; } else if (depth === 0 && (isPunct(t, ";") || t.kind === "go")) { next = i; break; } else if (depth === 0 && i !== word && isWord(T, i)) {
      const w = t.upper;
      // `FOR SYSTEM_TIME AS OF …` is of the table before it, `USE INDEX FOR JOIN (…)` of a hint.
      if (w === "FOR" && W(T[i + 1]) === "SYSTEM_TIME") { last = i; continue; }
      if (NOT_SURE.has(w) || (w === "FOR" && W(T[i + 1]) === "JOIN") || (w === "SELECT" && i > select + 1)) return undefined;
      if (from < 0 && w === "FROM" && W(T[i - 1]) !== "DISTINCT") { from = i; last = i; continue; }
      if (from >= 0 && w === "FROM" && W(T[i - 1]) !== "DISTINCT") return undefined;
      // `JOIN … ON …` and `JOIN … USING (…)` pair up; CROSS JOIN, NATURAL JOIN and APPLY take neither.
      if (from >= 0 && w === "USING") { open--; } else if (LIST_ENDS.has(w) && w !== "FROM") { next = i; break; }
      if (from >= 0 && (w === "JOIN" || w === "STRAIGHT_JOIN") && !joinWords(T, i).some((x) => NO_ON.has(x))) open++;
      if (from >= 0 && w === "ON") open--;
    } else if (depth === 0 && from >= 0 && isPunct(t, ",")) comma = i;
    last = i;
  }
  // Calls and groups still open: closed right after the word, when it is the last thing written.
  if (depth > 0 && (last !== word || next >= 0)) return undefined;
  if (last <= select || last === from || open !== 0 || (last !== word && !closes(T[last]))) return undefined;
  const line = (i: number) => text.lastIndexOf("\n", T[i].start - 1) + 1;
  const indent = (i: number) => { const from = line(i); let to = from; while (text[to] === " " || text[to] === "\t") to++; return text.slice(from, to); };
  const breaks = (a: number, b: number) => text.slice(a, b).includes("\n");
  const broken = (next >= 0 && T[next].start < end && !isPunct(T[next], ")") && !isPunct(T[next], ";") && breaks(T[last].end, T[next].start)) || breaks(T[select].start, T[from < 0 ? last : from].start);
  return { kind: from < 0 ? "from" : "join", after: last, gap: broken ? `\n${indent(select)}` : " ", close: ")".repeat(depth), select, from, comma };
}

// ---- which columns ----

export interface ForeignColumn {
  obj: SnapObject;
  column: SnapColumn;
  /** The column as it is written. */
  text: string;
  /**
   * Something says it is this table: the alias; or a name in the statement, a use before, the column's own name or that no
   * other has it, where the table has the list's other columns too and those are written without an alias, as this one is.
   */
  sure: boolean;
  /** What is added at the place, without the gap: `FROM customers c`, `JOIN customers c ON o.customer_id = c.id`. */
  adds: string;
}

export interface ForeignPlace {
  /** Set when columns are still being looked for (SchemaIndex.searchColumns). */
  searching?: boolean;
  env: SourceEnv;
  place: Place;
  /** The word typed, and the qualifier before it when the statement does not know it (`c.full|`). */
  prefix: string;
  alias?: { name: string; quoted: boolean };
  /** What the statement takes from that qualifier already, and its columns without one (name keys). */
  wanted: readonly Wanted[];
  bare: ReadonlySet<string>;
  /** The sources a join can start from, first to last, with their references; and the query's other names. */
  sources: readonly (Source & { ref: string })[];
  /** Per source: it came by a LEFT or FULL join, so what hangs on it does too. */
  outer: readonly boolean[];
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

/** Rows at most, and tables per column name. */
const MAX_ROWS = 40, MAX_TABLES = 4;
/** Column names looked at for a word, and tables of one of them. */
const MAX_NAMES = 400, MAX_HOLDERS = 60;
/** Other columns of the statement a table is asked to have (MetadataService.MaxHaving takes 100). */
const MAX_HAVING = 50;
/** Linked tables asked about at once (MetadataService.MaxDetailIds takes 1,000). */
const MAX_ASKED = 1_000;
/** A column this many tables have says nothing of which one is meant (`id`, `status`, `created_at`). */
const COMMON = 8;

/** The letters that must be typed before columns of other tables are guessed at. */
export const FOREIGN_LETTERS = 2;

interface Guess {
  obj: SnapObject;
  column: SnapColumn;
  /** How it ranks, the least first: how the alias reads, then the link or how common the name is. */
  key: number[];
  /** No other table has it. */
  only?: boolean;
  /** ForeignColumn.sure. */
  sure?: boolean;
  /** How many of the statement's other columns its table has, where its own are not read (SchemaIndex.searchColumns). */
  having?: number;
  adds?: (alias: string | undefined) => { ref: string; text: string } }

export function foreignColumns(p: ForeignPlace): ForeignColumn[] {
  const { idx, dialect } = p.env;
  const low = p.prefix.toLowerCase();
  const own = p.alias && p.wanted.find((w) => nameKey(w.alias, w.quoted, dialect) === nameKey(p.alias!.name, p.alias!.quoted, dialect));
  const other = [...(own?.columns ?? p.bare)].slice(0, MAX_HAVING);
  const guesses = p.place.kind === "from" ? unlinked(p, low, other, own?.columns) : linked(p, low, other);
  // Of the statement's other columns: those of its alias must all be there, those without a table count for one that has them.
  const has = (g: Guess, keys: ReadonlySet<string>) => {
    if (!g.obj.columns) return g.having ?? 0;
    let n = 0;
    for (const c of g.obj.columns) if (keys.has(nameKey(c.name, true, dialect))) n++;
    return n;
  };
  const hub = fkLookup(idx).byReferenced;
  const used = (o: SnapObject, c: SnapColumn) => (p.usage?.size ? (p.usage.get(`${o.schema}.${o.name}`.toLowerCase()) ?? p.usage.get(o.name.toLowerCase()) ?? 0) + (p.usage.get(c.name.toLowerCase()) ?? 0) : 0);
  for (const g of guesses) {
    const { obj: o, column: c } = g;
    if (own && has(g, own.columns) < own.columns.size) { g.key = []; continue; }
    const missing = p.bare.size - has(g, p.bare);
    g.sure = !!p.alias || (!p.wanted.length && missing === 0 && (!!g.only || p.named.has(o) || used(o, c) > 0 || ownWord(o, c.name)));
    g.key = [
      ...g.key, // how the alias reads, the link
      p.named.has(o) ? 0 : 1,
      missing, // the columns the list names without a table: of one that has them too
      -Math.min(9999, Math.floor(used(o, c))),
      c.name.length === low.length ? 0 : 1,
      ownWord(o, c.name) ? 0 : 1,
      o.kind === "table" ? 0 : 1,
      -(hub.get(o.id)?.length ?? 0),
      c.name.length, o.name.length,
    ];
  }
  const ranked = guesses.filter((g) => g.key.length).sort((a, b) => {
    for (let i = 0; i < a.key.length; i++) if (a.key[i] !== b.key[i]) return a.key[i] - b.key[i];
    return a.column.name < b.column.name ? -1 : a.column.name > b.column.name ? 1 : a.obj.name < b.obj.name ? -1 : 1;
  });
  const out: ForeignColumn[] = [];
  const per = new Map<string, number>();
  for (const g of ranked) {
    if (out.length >= MAX_ROWS) break;
    const n = per.get(g.column.name.toLowerCase()) ?? 0;
    if (n >= MAX_TABLES) continue;
    per.set(g.column.name.toLowerCase(), n + 1);
    const alias = p.alias ? p.env.written(p.alias.name, p.alias.quoted) : p.aliasFor(g.obj, p.taken);
    const target = p.table(g.obj);
    const name = p.column(g.obj, g.column);
    const added = g.adds?.(alias) ?? { ref: alias ?? "", text: `FROM ${target}${alias ? ` ${alias}` : ""}` };
    out.push({ obj: g.obj, column: g.column, sure: !!g.sure, text: p.alias || !added.ref ? name : `${added.ref}.${name}`, adds: added.text });
  }
  return out;
}

/** The sidecar's answer, or what is known until it comes. */
function search(p: ForeignPlace, query: ColumnQuery): readonly ColumnHit[] {
  const hits = p.env.idx.searchColumns?.(query);
  if (!hits && p.env.idx.searchColumns) p.searching = true;
  return hits ?? [];
}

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
function unlinked(p: ForeignPlace, low: string, having: readonly string[], must: ReadonlySet<string> = new Set()): Guess[] {
  const { idx } = p.env;
  const index = columnIndex(idx);
  const out: Guess[] = [];
  for (const o of p.ctes) {
    const reads = p.alias ? aliasReads(p.alias.name, o.name) : 0;
    if (p.alias && !reads) continue;
    for (const column of o.columns!) if (column.name.toLowerCase().startsWith(low)) out.push({ obj: o, column, key: [-reads - (p.alias ? 0.5 : 1), 0], only: true });
  }
  if (!index) {
    if (!idx.details) return out; // still being worked out: no keystroke does it
    const hits = search(p, { prefix: low, ...(p.alias ? { alias: p.alias.name } : {}), ...(having.length ? { having } : {}) });
    // No answer (yet, or the sidecar is not there): the tables read so far.
    for (const h of hits.length ? hits : readColumns(idx, low)) {
      const reads = p.alias ? aliasReads(p.alias.name, h.obj.name) : 0;
      if (p.alias && !reads) continue;
      out.push({ obj: h.obj, column: h.column, key: [-reads, h.tables > COMMON ? 1 : 0], only: h.tables === 1, having: h.having });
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
      for (const column of columns) out.push({ obj: o, column, key: [-reads, 0] });
      if (++n >= MAX_HOLDERS) break; // the best readings come first
    }
    return out;
  }
  // Of a name that hundreds of tables have, those that something speaks for.
  let spoken: Set<SnapObject> | undefined;
  const likely = () => {
    if (spoken) return spoken;
    const others = [...p.bare].map((b) => index.tablesOf(b.toLowerCase())).filter((t) => t.length > 0 && t.length <= MAX_HOLDERS);
    spoken = new Set([...p.named, ...others.flat()]);
    for (const key of p.usage?.keys() ?? []) for (const o of idx.byName.get(key) ?? []) spoken.add(o);
    return spoken;
  };
  for (const { name, tables, own } of index.starting(low, MAX_NAMES)) {
    const best = tables.length <= MAX_HOLDERS ? tables : [...new Set([...own, ...[...likely()].filter((o) => columnNamed(o, name))])].slice(0, MAX_HOLDERS);
    for (const o of best) out.push({ obj: o, column: columnNamed(o, name)!, key: [0, tables.length > COMMON ? 1 : 0], only: tables.length === 1 });
  }
  return out;
}

/** The query reads tables: the columns of those that join to them, by one link or over a link table. */
function linked(p: ForeignPlace, low: string, having: readonly string[]): Guess[] {
  const out: Guess[] = [];
  const seen = new Set<SnapObject>();
  const joins = tableJoins(p.env, p.sources);
  // A large schema's tables whose columns are not read: the sidecar has them.
  const unread = [...new Set(joins.map((j) => j.to.obj!).filter(detailsPending))].slice(0, MAX_ASKED);
  const hits = new Map<SnapObject, ColumnHit[]>();
  if (unread.length) for (const h of search(p, { prefix: low, ...(p.alias ? { alias: p.alias.name } : {}), ids: unread.map((o) => o.id), ...(having.length ? { having } : {}) })) hits.set(h.obj, [...(hits.get(h.obj) ?? []), h]);
  for (const j of joins) {
    const o = j.to.obj!;
    if (seen.has(o) || p.sources.some((s) => s.obj === o)) continue;
    const reads = p.alias ? aliasReads(p.alias.name, o.name) : 0;
    if (p.alias && !reads) continue;
    const found = hits.get(o);
    const columns = found?.map((h) => h.column) ?? (o.columns ?? []).filter((c) => c.name.toLowerCase().startsWith(low));
    if (!columns.length) continue;
    seen.add(o);
    const join = p.outer[p.sources.indexOf(j.from)] ? "LEFT JOIN" : "JOIN";
    const adds = (alias: string | undefined) => {
      const ref = alias ?? p.env.stored(o.name);
      const named = (t: SnapObject, a: string | undefined) => `${p.table(t)}${a ? ` ${a}` : ""}`;
      const on = (c: (typeof j)["condition"], l: string, r: string) => c.pairs.map(([x, y]) => `${l}.${x.text} = ${r}.${y.text}`).join(" AND ");
      if (!j.via) return { ref, text: `${join} ${named(o, alias)} ON ${on(j.condition, j.from.ref, ref)}` };
      const between = j.via.source.obj!;
      const mid = p.aliasFor(between, new Set([...p.taken, ref.toLowerCase()])), m = mid ?? p.env.stored(between.name);
      return { ref, text: `${join} ${named(between, mid)} ON ${on(j.condition, j.from.ref, m)}${p.place.gap}${join} ${named(o, alias)} ON ${on(j.via.condition, m, ref)}` };
    };
    for (const column of columns) out.push({ obj: o, column, adds, having: found?.[0].having, key: [-reads, (j.via ? 2 : 0) + (j.condition.kind === "name" ? 1 : 0)] });
  }
  return out;
}

/** Functions and words most statements hold: the letters that begin one mean it before any column is guessed at. */
const COMMON_WORDS = [
  "COUNT", "SUM", "AVG", "MIN", "MAX", "COALESCE", "CAST", "CASE", "CONVERT", "CONCAT", "DISTINCT", "TOP", "ROUND", "ROW_NUMBER", "RANK", "DENSE_RANK", "NULL", "NULLIF", "NOT", "EXISTS",
  "FROM", "ISNULL", "IFNULL", "NVL", "DATEADD", "DATEDIFF", "DATE_TRUNC", "DATE_PART", "GETDATE", "NOW", "SUBSTRING", "SUBSTR", "UPPER", "LOWER", "TRIM", "LENGTH", "LEN", "REPLACE", "EXTRACT",
  "TO_CHAR", "TO_DATE", "CURRENT_DATE", "CURRENT_TIMESTAMP", "SYSDATE", "YEAR", "MONTH", "DAY", "STRING_AGG", "GROUP_CONCAT", "LISTAGG", "LAG", "LEAD", "ALL", "INTERVAL",
];
export function startsCommonWord(letters: string, functions: Iterable<string>): boolean {
  const up = letters.toUpperCase();
  if (COMMON_WORDS.some((w) => w.startsWith(up))) return true;
  // Any other function typed all but its last letter.
  for (const f of functions) if (f.length - up.length <= 1 && f.toUpperCase().startsWith(up)) return true;
  return false;
}

/** A name that can stand as a new alias as it is written. */
export const plainAlias = (name: string): boolean => !isAliasKeyword(name);

// ---- what the select list says already ----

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

/** A value starts after the token at `at`, in a select list: also after a product's `*` and PostgreSQL's `DISTINCT ON (…)`. */
export function valueStarts(T: Token[], at: number, dialect: Dialect): boolean {
  if (startsExpressionAfter(T, at, dialect)) return true;
  const t = T[at], before = T[at - 1];
  if (W(t) === "TIES" && W(before) === "WITH") return true; // SQL Server `SELECT TOP (5) WITH TIES a`
  if (t?.kind === "operator" && t.value === "*") return endsOperand(before);
  if (!isPunct(t, ")")) return false;
  let i = at;
  for (let depth = 0; i >= 0; i--) if (isPunct(T[i], ")")) depth++; else if (isPunct(T[i], "(") && --depth === 0) break;
  return W(T[i - 1]) === "ON" && W(T[i - 2]) === "DISTINCT";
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

/** Whether a table of the query came by an outer join: the words of the join before its reference. */
export function cameOuter(T: readonly Token[], t: TableInScope, base: number, before: (offset: number) => number): boolean {
  return t.offset !== undefined && joinWords(T, before(t.offset - base)).some((w) => w === "LEFT" || w === "FULL");
}
