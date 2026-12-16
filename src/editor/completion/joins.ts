// What the list offers for a join (completion Phase 2 slice 3): `JOIN |` the tables that link to the statement's, with
// their condition; `ON |` the conditions, and after `a.x =` the column it is equal to. The links are joinGraph.ts's, the
// columns of CTEs, derived and temporary tables joinSources.ts's; complete.ts makes candidates of the rows. Tier 1 alone
// offers joins, so no row of it meets another wording from tier 2.
import type { Dialect, SnapObject } from "../../ipc/contract";
import { nameKey } from "../../engines";
import { detailsPending } from "../../ipc/snapObject";
import { suggestAlias } from "./alias";
import { isWord } from "./expressionStart";
import type { Token } from "./lexer";
import { W, isPunct, lastStartingBefore } from "./scanner";
import { isLinkTable, joinGraph, singleKeys, singulars, tableColumnsOf, wordsOf, type JoinGraph, type Link, type LinkKind } from "./joinGraph";
import { chainAt, columnKey, isId, ownColumns, type Origin, type Source, type SourceColumn, type SourceEnv } from "./joinSources";
import { escapeSnippetText } from "./surround";
import type { SchemaIndex } from "./types";

// ---- how two sources join ----

/** A condition between two sources: pairs of their columns, the first's and the second's. */
export interface Condition {
  /** `key`: a query's column is the key of the table it joins back to; `same`: both hold one third table's key. */
  kind: LinkKind | "key" | "same";
  /** The foreign key's name. */
  name: string;
  pairs: readonly (readonly [SourceColumn, SourceColumn])[];
  /** The first source's columns point at the second's table. */
  up: boolean;
}

const RANK: Record<Condition["kind"], number> = { fk: 0, user: 0, key: 1, name: 2, same: 3 };

const originKey = (idx: SchemaIndex, o: SnapObject, column: string): string => `${idx.database}\u0001${o.id}\u0001${column}`;

/** A source's columns by the table column each shows; the first one where two show the same. */
function byOrigin(s: Source): Map<string, SourceColumn> {
  const m = new Map<string, SourceColumn>();
  for (const c of s.columns) {
    const k = c.origin && originKey(c.origin.idx, c.origin.obj, c.origin.column);
    if (k && !m.has(k)) m.set(k, c);
  }
  return m;
}

/** The tables whose columns a source shows. */
function shown(s: Source): Pick<Origin, "idx" | "obj">[] {
  const out = new Map<string, Origin>();
  for (const { origin: o } of s.columns) if (o) out.set(originKey(o.idx, o.obj, ""), o);
  return [...out.values()];
}

/** A source's columns by the key of another table that they hold (one-column links only). */
function pointing(s: Source): Map<string, SourceColumn[]> {
  const m = new Map<string, SourceColumn[]>();
  // A table's links, read once for its columns: they follow one another.
  let of: SnapObject | undefined, links: Link[] = [];
  for (const c of s.columns) {
    const o = c.origin;
    if (o && o.obj !== of) { of = o.obj; links = joinGraph(o.idx).from(of).filter((x) => x.pairs.length === 1); }
    const l = o && links.find((x) => x.pairs[0][0] === o.column);
    if (!l) continue;
    const k = originKey(o.idx, l.parent, l.pairs[0][1]), list = m.get(k);
    if (list) list.push(c); else m.set(k, [c]);
  }
  return m;
}

/**
 * The ways two sources join, best first: a declared key or the user's link, a query joined back to a table by its key, the
 * names; and where nothing of these links them, a key of a third table that both hold.
 */
export function conditions(a: Source, b: Source): Condition[] {
  // Worked out for the first link: two tables have none as often as not, and a wide one has hundreds of columns.
  let origins: [Map<string, SourceColumn>, Map<string, SourceColumn>] | undefined;
  const byColumn = () => (origins ??= [byOrigin(a), byOrigin(b)]);
  const out: Condition[] = [];
  const seen = new Set<string>();
  const add = (kind: Condition["kind"], name: string, pairs: [SourceColumn, SourceColumn][], up: boolean) => {
    const k = pairs.map(([x, y]) => `${x.text}=${y.text}`).sort().join("&");
    if (!pairs.length || seen.has(k)) return;
    seen.add(k);
    out.push({ kind, name, pairs, up });
  };
  const byLink = (l: Link, idx: SchemaIndex, up: boolean) => {
    const [A, B] = byColumn(), child = up ? A : B, parent = up ? B : A;
    const pairs: [SourceColumn, SourceColumn][] = [];
    for (const [c, p] of l.pairs) {
      const x = child.get(originKey(idx, l.child, c)), y = parent.get(originKey(idx, l.parent, p));
      if (!x || !y) return;
      pairs.push(up ? [x, y] : [y, x]);
    }
    add(l.kind, l.name, pairs, up);
  };
  // From the pointing side each time: a table has few links of its own, and may have thousands that point at it.
  const at = { a: shown(a), b: shown(b) };
  for (const [from, to, up] of [[at.a, at.b, true], [at.b, at.a, false]] as const) {
    for (const { idx, obj } of from) for (const l of joinGraph(idx).from(obj)) if (to.some((x) => x.idx === idx && x.obj === l.parent)) byLink(l, idx, up);
  }
  // A column that shows no table's (an expression, a temporary table's own) but is named as the other's key is.
  const byName = (s: Source, o: Source, up: boolean) => {
    const idx = o.obj && o.columns[0]?.origin?.idx;
    if (!idx) return;
    const g = joinGraph(idx);
    for (const c of s.columns) {
      const t = c.origin ? undefined : g.targets(c.name, c.type).find((x) => x.obj === o.obj);
      const key = t && o.columns.find((x) => x.name === t.key);
      if (key) add("name", "", [up ? [c, key] : [key, c]], up);
    }
  };
  byName(a, b, true);
  byName(b, a, false);
  if (!out.length && (!a.obj || !b.obj)) {
    const [A, B] = byColumn();
    for (const [k, x] of A) {
      const y = B.get(k), o = x.origin!;
      if (y && singleKeys(o.obj).some((c) => c.name === o.column)) { add("key", "", [[x, y]], !!b.obj); break; }
    }
  }
  // Not of a table with itself: every column of it is there twice, and that says nothing of how its rows belong together.
  if (!out.length && !(a.obj && a.obj === b.obj)) {
    // Every such pair, as one condition: `tgt.warehouse_id = src.warehouse_id AND tgt.product_id = src.product_id`.
    const theirs = pointing(b);
    const pairs: [SourceColumn, SourceColumn][] = [];
    for (const [k, xs] of pointing(a)) {
      const ys = theirs.get(k) ?? [];
      for (const x of xs) {
        const y = ys.find((c) => c.name.toLowerCase() === x.name.toLowerCase()) ?? (xs.length === 1 && ys.length === 1 ? ys[0] : undefined);
        if (y) pairs.push([x, y]);
      }
    }
    add("same", "", pairs, false);
  }
  return out.map((c, i) => ({ c, i })).sort((x, y) => RANK[x.c.kind] - RANK[y.c.kind] || named(x.c) - named(y.c) || Number(y.c.up) - Number(x.c.up) || x.i - y.i).map((x) => x.c);
}

/** 0 for a key called after the table it points at (`department_id`), 1 for one called after what that is to it (`manager_id`). */
function named(c: Condition): number {
  if (c.pairs.length !== 1) return 0;
  const [x, y] = c.up ? c.pairs[0] : [c.pairs[0][1], c.pairs[0][0]];
  const role = wordsOf(x.name), table = wordsOf(y.origin?.obj.name ?? "");
  return table.length && role.some((w) => singulars(table[table.length - 1]).includes(w)) ? 0 : 1;
}

// ---- what the statement says of a table it has not joined yet ----

/** A qualifier the statement uses that no source answers to (`c.first_name` before `JOIN customers c`), and its columns. */
export interface Wanted { alias: string; quoted: boolean; columns: ReadonlySet<string> }

/**
 * The statement's unanswered qualifiers between two offsets; `known`: the name keys something in scope answers to; `typing`:
 * the token of the word being typed, no column yet.
 */
export function wantedNames(T: Token[], from: number, to: number, dialect: Dialect, known: ReadonlySet<string>, typing = -1): Wanted[] {
  const out = new Map<string, { alias: string; quoted: boolean; columns: Set<string> }>();
  for (let i = Math.max(0, lastStartingBefore(T, from)); i < T.length && T[i].start < to; i++) {
    const t = T[i], c = T[i + 2];
    if (i + 2 === typing || (t.kind !== "ident" && t.kind !== "qident") || !isPunct(T[i + 1], ".") || !isId(c) || isPunct(T[i - 1], ".")) continue;
    if (isPunct(T[i + 3], ".") || isPunct(T[i + 3], "(")) continue;
    // A table written with its schema (`FROM sales.orders`), not a column.
    if (isWord(T, i - 1) && ["FROM", "JOIN", "INTO", "UPDATE", "TABLE", "APPLY", "STRAIGHT_JOIN", "USING"].includes(W(T[i - 1]))) continue;
    const key = nameKey(t.value, t.kind === "qident", dialect);
    if (known.has(key)) continue;
    let w = out.get(key);
    if (!w) out.set(key, (w = { alias: t.value, quoted: t.kind === "qident", columns: new Set() }));
    w.columns.add(nameKey(c.value, c.kind === "qident", dialect));
  }
  return [...out.values()];
}

/**
 * How an alias reads for a table: 4 its name, 3 its usual short form, 2 the beginning of one of its words, 1 its letters in
 * order, 0 none of these. `role`: the words of the column that points at it (`m` for employees, through `manager_id`).
 */
export function aliasReads(alias: string, name: string, role: readonly string[] = []): number {
  const a = alias.toLowerCase(), w = wordsOf(name), whole = w.join("");
  if (a === name.toLowerCase()) return 4;
  if (a === w.map((x) => x[0]).join("") || a === suggestAlias(name) || singulars(whole).includes(a) || (role.length && a === role.map((x) => x[0]).join(""))) return 3;
  if (whole.startsWith(a) || w.some((x) => x.startsWith(a)) || role.some((x) => x.startsWith(a))) return 2;
  if (!w.some((x) => x[0] === a[0])) return 0;
  let at = 0;
  for (const ch of a) {
    at = whole.indexOf(ch, at) + 1;
    if (!at) return 0;
  }
  return 1;
}

/** Whether an alias can read for a name at all (aliasReads): a word of the name starts with its first letter. For thousands of names. */
function mayRead(alias: string, name: string): boolean {
  const a = alias.charCodeAt(0) | 32;
  for (let i = 0; i < name.length; i++) {
    const c = name.charCodeAt(i);
    if ((c | 32) !== a) continue;
    const before = i ? name.charCodeAt(i - 1) : 0;
    const letter = (before | 32) >= 97 && (before | 32) <= 122;
    if (!letter || (c < 97 && before >= 97)) return true;
  }
  return alias.charCodeAt(0) > 127;
}

/**
 * Which way round a table joins itself: the alias that reads as the pointing column's role is the one pointed at
 * (`employees e JOIN employees m ON m.id = e.manager_id`). 0 as it reads, 2 the other way, 1 nothing said.
 */
function roleOrder(c: Condition, a: string, b: string): number {
  if (c.pairs.length !== 1) return 1;
  const [x, y] = c.pairs[0];
  const role = wordsOf((c.up ? x : y).name).slice(0, -1), [from, to] = c.up ? [a, b] : [b, a];
  const reads = (alias: string) => role.some((w) => w.startsWith(alias.toLowerCase()));
  return reads(to) ? (reads(from) ? 1 : 0) : reads(from) ? 2 : 1;
}

/** The `a.x = b.y` pairs written anywhere between two offsets, each side `qualifier.column` as name keys. */
export function writtenPairs(T: Token[], from: number, to: number, dialect: Dialect): [string, string][] {
  const out: [string, string][] = [];
  for (let i = Math.max(1, lastStartingBefore(T, from)); i < T.length && T[i].start < to; i++) {
    if (T[i].kind !== "operator" || T[i].value !== "=") continue;
    const a = chainAt(T, i - 3, i), b = chainAt(T, i + 1, i + 4);
    const key = (p: Token[]) => p.map((t) => nameKey(t.value, t.kind === "qident", dialect)).join(".");
    if (a && b) out.push([key(a), key(b)]);
  }
  return out;
}

/** A table that joins to one of the sources: its condition, or over the link table `via` (whose own comes first). */
export interface TableJoin {
  from: Source;
  to: Source;
  condition: Condition;
  via?: { source: Source; condition: Condition };
  /** A row of `from` may get several of `to`'s. */
  several: boolean;
}

/**
 * The columns tell a row of the table alone: they hold its whole primary key. A unique index does not say it here: the
 * snapshot does not tell one that leaves rows out (WHERE …) from one of them all.
 */
function tellsRow(o: SnapObject, columns: readonly string[]): boolean {
  const pk = tableColumnsOf(o).filter((c) => c.pk);
  return pk.length > 0 && pk.every((c) => columns.includes(c.name));
}

/**
 * Every way to a `wanted` table one link, or one link table, away from the sources: the direct ones first, the surest first;
 * of a table with thousands of children, some.
 */
export function tableJoins(env: SourceEnv, sources: readonly Source[], wanted: (o: SnapObject) => boolean): TableJoin[] {
  const { idx } = env, g = joinGraph(idx);
  const tables = new Map<SnapObject, Source>();
  const of = (o: SnapObject): Source => {
    let s = tables.get(o);
    if (!s) tables.set(o, (s = { ref: "", obj: o, columns: ownColumns({ obj: o, idx }, env) }));
    return s;
  };
  const found: TableJoin[] = [], over: TableJoin[] = [];
  for (const from of [...sources].reverse()) {
    const near = new Set(shown(from).flatMap(({ idx: at, obj }) => (at === idx ? [...g.from(obj).map((l) => l.parent), ...g.to(obj).slice(0, MAX_CHILDREN).map((l) => l.child)] : [])));
    let seen = 0;
    for (const o of near) {
      const link = !!from.obj && isLinkTable(o, g);
      if (!link && (!wanted(o) || ++seen > MAX_WAYS)) continue;
      const ways = conditions(from, of(o)).filter((c) => c.kind !== "same");
      for (const condition of ways) {
        // A foreign key points at one row, but on MariaDB, TiDB and SQLite, which let it point at any column, and ClickHouse.
        // There the join takes one of the rows it points at (LEFT ANY JOIN, columnFirst.ts).
        const sure = condition.up && (env.dialect === "clickHouse" || (condition.kind === "fk" && env.dialect !== "mySql" && env.dialect !== "sqlite"));
        found.push({ from, to: of(o), condition, several: !sure && !tellsRow(o, condition.pairs.map(([, y]) => y.origin?.column ?? y.name)) });
        if (condition.up || condition.kind === "name" || !link || over.length >= MAX_THROUGH * MAX_BETWEEN) continue;
        for (const l of g.from(o)) {
          if (l.kind === "name" || l.parent === from.obj || !wanted(l.parent)) continue;
          const end = of(l.parent), next = linkCondition(l, of(o), end, true);
          if (next) over.push({ from, to: end, condition, via: { source: of(o), condition: next }, several: true });
        }
      }
    }
  }
  found.sort((a, b) => RANK[a.condition.kind] - RANK[b.condition.kind]);
  return [...found, ...over];
}

// ---- after JOIN ----

/** A row for the list. */
export interface JoinRow {
  label: string;
  detail: string;
  insertText: string;
  isSnippet: boolean;
  match: string[];
  usageKeys?: string[];
  order: number;
  /** Where the text it replaces starts, when that is before the word typed (as the text the scanner read counts). */
  replaceFrom?: number;
}

export interface JoinPlace {
  env: SourceEnv;
  /** The sources of the query level the JOIN is in, as written, first to last. */
  sources: readonly OnSource[];
  /** The statement's pairs (writtenPairs): a table joined through one is not offered through it first again. */
  written: readonly [string, string][];
  /** The statement's CTEs that are not joined there yet, by name. */
  ctes: readonly { name: string; quoted: boolean; source: Source }[];
  /** Names (lower case) no generated alias may take. */
  taken: ReadonlySet<string>;
  wanted: readonly Wanted[];
  /** The words of the join before the target (joinWords). */
  words: readonly string[];
  /** Only this schema's tables: its name is typed already. */
  schema?: string;
  aliasMask: string;
  /** Whether the word typed so far may mean the table. */
  matches(o: SnapObject): boolean;
  /** How a table is written after JOIN. */
  target(o: SnapObject): string;
}

const JOIN_WORDS = new Set([
  "JOIN", "LEFT", "RIGHT", "FULL", "OUTER", "INNER", "CROSS", "NATURAL", "SEMI", "ANTI", "ASOF", "ANY", "ALL", "GLOBAL", "POSITIONAL", "STRAIGHT_JOIN", "APPLY",
  "HASH", "LOOP", "MERGE", "ARRAY", "PASTE",
]);
/** Joins that take no ON. */
const NO_CONDITION = new Set(["CROSS", "NATURAL", "POSITIONAL", "APPLY", "ARRAY", "PASTE"]);
/** Joins whose right table is not there for the next one: no second join hangs on it. */
const HIDES_RIGHT = new Set(["SEMI", "ANTI"]);

/** The words of the join that the token at `i` ends, first to last: `LEFT OUTER JOIN`, `ANY LEFT JOIN`. */
export function joinWords(T: readonly Token[], i: number): string[] {
  const out: string[] = [];
  for (; i >= 0 && isWord(T, i) && JOIN_WORDS.has(W(T[i])); i--) out.unshift(W(T[i]));
  return out;
}

/** `USING` before a table (MERGE, DELETE), not the columns of a join. */
function usingTables(T: readonly Token[], i: number): boolean {
  for (let j = i - 1, depth = 0, n = 0; j >= 0 && n < 4096; j--, n++) {
    if (isPunct(T[j], ")")) depth++;
    else if (isPunct(T[j], "(")) { if (depth-- === 0) return false; } else if (isPunct(T[j], ";")) return false;
    else if (depth === 0 && isWord(T, j)) {
      const w = W(T[j]);
      if (w === "DELETE" || (w === "MERGE" && W(T[j + 1]) !== "JOIN")) return true;
      if (w === "JOIN" || w === "STRAIGHT_JOIN" || w === "SELECT" || w === "ON") return false;
    }
  }
  return false;
}

/** What a join sees: the tables between `from` and `join` on its left, those between `join` and `to` on its right (offsets). */
export interface JoinReach {
  from: number;
  /** The token of the JOIN, or of the USING whose table a MERGE's ON is about. */
  join: number;
}

/**
 * The reach of the JOIN at `i` (a word after it, as LATERAL, counts as it). A comma, an opened parenthesis and a JOIN that
 * waits for its own ON each start anew: a table before them has no meaning in this one's condition. Not so in SQLite, where
 * a comma is a join like the others, nor for a JOIN without ON in MySQL, which takes it as CROSS JOIN.
 */
export function joinReach(T: readonly Token[], i: number, dialect: Dialect): JoinReach {
  const join = i, loose = dialect === "sqlite" || dialect === "mySql";
  while (i >= 0 && isWord(T, i) && (JOIN_WORDS.has(W(T[i])) || W(T[i]) === "LATERAL")) i--;
  for (let depth = 0, open = 0, n = 0; i >= 0 && n < 4096; i--, n++) {
    const t = T[i];
    if (isPunct(t, ")")) depth++;
    else if (isPunct(t, "(")) { if (depth-- === 0) return { from: t.end, join }; } else if (isPunct(t, ";")) break;
    else if (depth > 0) continue;
    else if (isPunct(t, ",")) { if (dialect !== "sqlite") return { from: t.end, join }; } else if (isWord(T, i)) {
      const w = W(t);
      if (w === "UPDATE" || (w === "MERGE" && W(T[i + 1]) !== "JOIN") || (w === "FROM" && W(T[i - 1]) !== "DISTINCT" && W(T[i - 1]) !== "SYSTEM_TIME")) return { from: t.end, join };
      if (w === "USING" && usingTables(T, i)) return { from: t.end, join };
      if (w === "ON" || w === "USING") open++;
      else if ((w === "JOIN" || w === "STRAIGHT_JOIN") && !joinWords(T, i).some((x) => NO_CONDITION.has(x))) {
        if (open > 0) open--; else if (!loose) return { from: t.end, join };
      }
    }
  }
  return { from: Infinity, join };
}

/** The reach of the join the ON at `on` belongs to: the nearest one before it that has no ON yet; undefined for none. */
export function onReach(T: readonly Token[], on: number, dialect: Dialect): JoinReach | undefined {
  for (let i = on - 1, depth = 0, open = 0, n = 0; i >= 0 && n < 4096; i--, n++) {
    const t = T[i];
    if (isPunct(t, ")")) depth++;
    else if (isPunct(t, "(")) { if (depth-- === 0) return undefined; } else if (isPunct(t, ";")) return undefined;
    else if (depth > 0) continue;
    else if (isPunct(t, ",")) { if (dialect !== "sqlite") return undefined; } else if (isWord(T, i)) {
      const w = W(t);
      // `MERGE INTO t USING s ON`: the source with the target.
      if (w === "USING" && open === 0 && usingTables(T, i)) return { from: 0, join: i };
      if (w === "FROM" && W(T[i - 1]) !== "DISTINCT" && W(T[i - 1]) !== "SYSTEM_TIME") return undefined;
      if (w === "ON" || w === "USING") open++;
      else if ((w === "JOIN" || w === "STRAIGHT_JOIN") && !joinWords(T, i).some((x) => NO_CONDITION.has(x)) && open-- === 0) return joinReach(T, i, dialect);
    }
  }
  return undefined;
}

/** Tables whose conditions with a JOIN's sources are worked out (shared by them, MIN_NEAR each at least), and rows. */
const MAX_NEAR = 200, MIN_NEAR = 40, MAX_ROWS = 120;
/** The same for one source of column-first completion, and how many of a table's children are read at all. */
const MAX_WAYS = 40, MAX_CHILDREN = 1_000;
/** Link tables looked at from one source, and rows over one of them. */
const MAX_BETWEEN = 12, MAX_THROUGH = 20;

const kindText = (c: Condition): string =>
  ({ fk: `FK ${c.name}`, user: "your join", key: "the same key", name: "by column name", same: "the same reference" })[c.kind];

/** The rows of `JOIN |`: each table, view or CTE that links to the statement's, its alias and its condition, best first. */
export function joinRows(p: JoinPlace): JoinRow[] {
  // An ASOF join's condition needs a `>=` no key tells; after LATERAL comes a query or a function (no words of a join).
  if (!p.sources.length || !p.words.length || p.words.some((w) => NO_CONDITION.has(w) || w === "ASOF")) return [];
  return new JoinList(p).rows();
}

interface Ranked {
  row: JoinRow;
  key: number[];
  /** The columns of the table between that a row of two joins takes. */
  over?: string;
}
interface Chosen { alias: string; quoted: boolean; reads: number }

class JoinList {
  private readonly graph: JoinGraph;
  private readonly idx: SchemaIndex;
  private readonly tables = new Map<SnapObject, Source>();
  private readonly joined: ReadonlySet<SnapObject>;
  private readonly ranked: Ranked[] = [];
  private readonly seen = new Set<string>();
  /** Every name an alias must not repeat: those in scope, and those the statement still waits for. */
  private readonly taken: ReadonlySet<string>;

  constructor(private readonly p: JoinPlace) {
    this.idx = p.env.idx;
    this.graph = joinGraph(this.idx);
    this.joined = new Set(p.sources.flatMap((s) => (s.obj ? [s.obj] : [])));
    this.taken = new Set([...p.taken, ...p.wanted.map((w) => w.alias.toLowerCase())]);
  }

  rows(): JoinRow[] {
    this.p.sources.forEach((from, at) => {
      for (const o of this.kept(this.near(from))) {
        const to = this.table(o);
        for (const c of conditions(from, to)) if (c.kind !== "same" || !from.obj || this.chosen(o.name, to, c)) this.direct(from, at, o.name, to, c, o);
      }
      if (this.p.schema === undefined) {
        for (const cte of this.p.ctes) for (const c of conditions(from, cte.source).slice(0, 2)) this.direct(from, at, cte.name, cte.source, c, undefined, cte.quoted);
        if (!this.p.words.some((w) => HIDES_RIGHT.has(w))) this.through(from, at);
      }
    });
    this.ranked.sort((a, b) => {
      for (let i = 0; i < a.key.length; i++) if (a.key[i] !== b.key[i]) return a.key[i] - b.key[i];
      return 0;
    });
    // The list shows one row of a label: two ways to the same table say which columns they take.
    const labels = new Map<string, number>();
    for (const { row } of this.ranked) labels.set(row.label, (labels.get(row.label) ?? 0) + 1);
    return this.ranked.slice(0, MAX_ROWS).map(({ row, over }, order) => ({ ...row, order, ...(over && labels.get(row.label)! > 1 ? { label: `${row.label} (${over})` } : {}) }));
  }

  /** The ones that may be listed: of the typed schema and for the typed word; of more than `most`, those the statement may mean. */
  private kept(near: Set<SnapObject>): SnapObject[] {
    const out = [...near].filter((o) => (this.p.schema === undefined || o.schema === this.p.schema) && this.p.matches(o));
    const most = Math.max(MIN_NEAR, Math.floor(MAX_NEAR / this.p.sources.length));
    if (out.length <= most) return out;
    const { dialect } = this.p.env;
    const meant = (o: SnapObject) => this.p.wanted.some((w) => mayRead(w.alias, o.name) && aliasReads(w.alias, o.name) > 0 && !detailsPending(o) && [...w.columns].every((k) => tableColumnsOf(o).some((c) => nameKey(c.name, true, dialect) === k)));
    const named = (o: SnapObject) => this.p.wanted.some((w) => w.alias.toLowerCase() === o.name.toLowerCase());
    const first = this.p.wanted.length ? out.filter(meant) : [];
    return [...new Set([...first.filter(named), ...first.slice(0, most), ...out.slice(0, most)])].slice(0, most);
  }

  private table(o: SnapObject): Source {
    let s = this.tables.get(o);
    if (!s) this.tables.set(o, (s = { ref: "", obj: o, columns: ownColumns({ obj: o, idx: this.idx }, this.p.env) }));
    return s;
  }

  /** The tables and views that may link to a source: its graph neighbours, never the whole schema. */
  private near(from: Source): Set<SnapObject> {
    const out = new Set<SnapObject>();
    for (const { idx, obj } of shown(from)) {
      if (idx !== this.idx) continue; // another database's: its tables are not offered from here (C6)
      for (const l of this.graph.from(obj)) out.add(l.parent);
      for (const l of this.graph.to(obj)) out.add(l.child);
      if (!from.obj) out.add(obj);
    }
    for (const c of from.columns) if (!c.origin) for (const t of this.graph.targets(c.name, c.type)) out.add(t.obj);
    // Tables the statement's own words ask for that only share a reference with this one.
    if (this.p.wanted.length) {
      for (const k of pointing(from).values()) for (const c of k) {
        const o = c.origin!;
        for (const l of this.graph.from(o.obj)) {
          if (o.idx !== this.idx || l.pairs[0][0] !== o.column) continue;
          let read = 0;
          for (const x of this.graph.to(l.parent)) {
            if (!this.p.wanted.some((w) => mayRead(w.alias, x.child.name))) continue;
            if (++read > MAX_CHILDREN) break;
            if (this.chosen(x.child.name, this.table(x.child))) out.add(x.child);
          }
        }
      }
    }
    return out;
  }

  /** The name the statement uses for a table it has not joined yet, when every column it takes from it is this one's. */
  private chosen(name: string, source: Source, c?: Condition): Chosen | undefined {
    let best: Chosen | undefined;
    if (!this.p.wanted.length) return undefined;
    const has = new Set(source.columns.map((x) => columnKey(x, this.p.env.dialect)));
    const pending = !!source.obj && detailsPending(source.obj); // its columns are not read: the alias alone says it
    const role = c?.up && c.pairs.length === 1 ? wordsOf(c.pairs[0][0].name).slice(0, -1) : [];
    for (const w of this.p.wanted) {
      if (!pending && ![...w.columns].every((x) => has.has(x))) continue;
      const reads = aliasReads(w.alias, name, role);
      if (reads > (pending ? 1 : 0) && (!best || reads > best.reads)) best = { alias: w.alias, quoted: w.quoted, reads };
    }
    return best;
  }

  private alias(name: string, chosen: Chosen | undefined, taken: ReadonlySet<string> = this.taken): string {
    return chosen ? this.p.env.written(chosen.alias, chosen.quoted) : suggestAlias(name, taken, this.p.aliasMask);
  }

  /** First what the statement asks for, then new tables before joined ones, then how sure the link is, then the order. */
  private key(chosen: Chosen | undefined, again: boolean, rank: number, c: Condition, at: number, turn = 1): number[] {
    // Two tables that only share a reference multiply each other's rows: last, also when the statement names one.
    const first = c.kind === "same" && rank < 9 && this.p.sources[at].obj ? 9 : chosen ? 4 - chosen.reads : 5;
    return [first, again ? 1 : 0, rank, turn, named(c), c.up ? 0 : 1, this.p.sources.length - at];
  }

  /** The statement joins this table to `from` by this very condition already. */
  private written(from: OnSource, c: Condition, o: SnapObject): boolean {
    const { dialect } = this.p.env;
    const others = this.p.sources.filter((s) => s.obj === o && s !== from);
    return others.some((s) => c.pairs.every(([x, y]) => {
      const l = `${from.key}.${columnKey(x, dialect)}`, r = `${s.key}.${columnKey(y, dialect)}`;
      return this.p.written.some(([a, b]) => (a === l && b === r) || (a === r && b === l));
    }));
  }

  /** `o`: the table itself; without it a CTE (`quoted`: its name is written so). */
  private direct(from: OnSource, at: number, name: string, to: Source, c: Condition, o?: SnapObject, quoted = false): void {
    const chosen = this.chosen(name, to, c);
    const own = o ? this.p.env.stored(name) : this.p.env.written(name, quoted);
    // A CTE, and a table the statement calls by its name, take no alias.
    const bare = chosen?.reads === 4 || (!o && !chosen);
    const alias = bare ? own : this.alias(name, chosen);
    const target = o ? this.p.target(o) : own;
    const label = `${this.called(o, from) ?? name} ON ${c.pairs.map(([x, y]) => `${from.ref}.${x.text} = ${alias}.${y.text}`).join(" AND ")}`;
    if (this.seen.has(`${target}|${label}`)) return;
    this.seen.add(`${target}|${label}`);
    const ph = bare ? escapeSnippetText(alias) : `\${1:${escapeSnippetText(alias)}}`;
    const again = !!o && this.joined.has(o);
    this.ranked.push({
      row: {
        label, detail: `JOIN · ${kindText(c)}${again ? " · already joined" : ""}`, isSnippet: true, order: 0,
        insertText: `${escapeSnippetText(target)}${bare ? "" : ` ${ph}`} ON ${condition(c, escapeSnippetText(from.ref), ph)}`,
        match: o ? [name, `${o.schema}.${name}`, label] : [name, label],
        // Accepting it counts for the joined table, which ranks it (and the table itself) higher next time.
        usageKeys: o ? [name.toLowerCase(), `${o.schema}.${name}`.toLowerCase()] : [name.toLowerCase()],
      },
      key: this.key(chosen, again, RANK[c.kind], c, at, (o && again && this.written(from, c, o) ? 4 : 0) + (from.obj === o ? roleOrder(c, from.ref, alias) : 1)),
    });
  }

  /** A table of another schema than the one it joins (or, to a query, not reached by its name) is listed with its schema. */
  private called(o: SnapObject | undefined, from: Source): string | undefined {
    if (!o || this.p.schema !== undefined) return o?.name;
    return (from.obj ? from.obj.schema !== o.schema : this.p.target(o) !== this.p.env.stored(o.name)) ? `${o.schema}.${o.name}` : o.name;
  }

  /** `JOIN user_roles ur ON … JOIN roles r ON …`: a table one link table away. */
  private through(from: Source, at: number): void {
    if (!from.obj) return;
    let rows = 0;
    const links = this.graph.to(from.obj).filter((l) => l.kind !== "name" && !this.joined.has(l.child) && isLinkTable(l.child, this.graph));
    for (const first of links.slice(0, MAX_BETWEEN)) {
      const mid = this.table(first.child);
      for (const second of this.graph.from(first.child)) {
        if (!this.p.matches(second.parent) || second === first || second.kind === "name" || second.parent === from.obj || rows >= MAX_THROUGH) continue;
        const end = this.table(second.parent);
        const chosen = this.chosen(second.parent.name, end);
        if (this.joined.has(second.parent) && !chosen) continue;
        const c1 = linkCondition(first, mid, from, false), c2 = linkCondition(second, mid, end, true);
        if (!c1 || !c2) continue;
        rows++;
        const m = this.alias(first.child.name, undefined);
        const e = this.alias(second.parent.name, chosen, new Set([...this.taken, m.toLowerCase()]));
        const pm = `\${1:${escapeSnippetText(m)}}`, pe = `\${2:${escapeSnippetText(e)}}`;
        const write = (a: string, b: string, esc: (s: string) => string) =>
          `${esc(this.p.target(first.child))} ${a} ON ${condition(c1, esc(from.ref), a, esc)}\n${this.p.words.join(" ") || "JOIN"} ${esc(this.p.target(second.parent))} ${b} ON ${condition(c2, a, b, esc)}`;
        this.ranked.push({
          row: {
            label: `${this.called(second.parent, from)} through ${this.called(first.child, from)}`, detail: `2 JOINs · ${write(m, e, (s) => s).replace("\n", " ")}`, isSnippet: true, order: 0,
            insertText: write(pm, pe, escapeSnippetText), match: [second.parent.name, `${second.parent.schema}.${second.parent.name}`], usageKeys: [second.parent.name.toLowerCase()],
          },
          key: this.key(chosen, false, 9, c1, at),
          over: over(first, second),
        });
      }
    }
  }
}

/** The condition a link says between two tables; `up`: the pointing one is the first. */
function linkCondition(l: Link, child: Source, parent: Source, up: boolean): Condition | undefined {
  const pairs: [SourceColumn, SourceColumn][] = [];
  for (const [c, p] of l.pairs) {
    const x = child.columns.find((k) => k.name === c), y = parent.columns.find((k) => k.name === p);
    if (!x || !y) return undefined;
    pairs.push(up ? [x, y] : [y, x]);
  }
  return { kind: l.kind, name: l.name, pairs, up };
}

/** The columns of a link table that two links take. */
const over = (first: Link, second: Link): string => [...first.pairs, ...second.pairs].map(([c]) => c).join(", ");

/** The condition as snippet text: `a` and `b` are written already, the column names are not. */
const condition = (c: Condition, a: string, b: string, esc: (s: string) => string = escapeSnippetText): string =>
  c.pairs.map(([x, y]) => `${a}.${esc(x.text)} = ${b}.${esc(y.text)}`).join(" AND ");

// ---- after ON ----

/** What stands in the ON condition before the cursor; names as keys (nameKey), `o.customer_id` as ["o", "customer_id"]. */
export interface OnPlace {
  /** The token index of the ON. */
  on: number;
  /** The pairs written already, each side `qualifier.column`. */
  written: [string, string][];
  /** The column before the `=` that ends the text before the cursor. */
  left?: string[];
  /** A whole condition can start at the cursor: after ON, AND, OR, NOT and their parentheses, not after an operator or a column. */
  starts: boolean;
}

/** A condition starts after the token at `i`, in the ON condition from `on`. */
function conditionStarts(T: readonly Token[], on: number, i: number): boolean {
  while (i > on && isPunct(T[i], "(")) i--;
  if (i === on) return true;
  if (!isWord(T, i)) return false;
  const w = W(T[i]);
  if (w !== "AND") return w === "OR" || w === "NOT";
  // `a BETWEEN 1 AND |`: the second bound.
  for (let j = i - 1, depth = 0; j > on; j--) {
    if (isPunct(T[j], ")")) depth++;
    else if (isPunct(T[j], "(")) { if (depth-- === 0) break; } else if (depth === 0 && isWord(T, j)) {
      if (W(T[j]) === "BETWEEN") return false;
      if (W(T[j]) === "AND" || W(T[j]) === "OR") break;
    }
  }
  return true;
}

/** The ON condition the token at `i` is the last of (`next`: what follows the cursor); undefined when it is in none. */
export function onPlace(T: readonly Token[], i: number, dialect: Dialect, next?: Token): OnPlace | undefined {
  let on = -1;
  for (let j = i, depth = 0, n = 0; j >= 0 && n < 512; j--, n++) {
    if (isPunct(T[j], ")")) depth++;
    else if (isPunct(T[j], "(")) depth = Math.max(0, depth - 1);
    else if (isPunct(T[j], ";")) break;
    else if (depth === 0 && isWord(T, j)) {
      const w = W(T[j]);
      if (w === "ON") { on = j; break; }
      if (w === "JOIN" || w === "STRAIGHT_JOIN" || w === "FROM" || w === "WHERE") break;
    }
  }
  if (on < 0) return undefined;
  const out: OnPlace = { on, written: [], starts: conditionStarts(T, on, i) && next?.kind !== "operator" && !isPunct(next, ".") };
  const keys = (parts: readonly Token[]) => parts.map((t) => nameKey(t.value, t.kind === "qident", dialect));
  for (let j = on + 1; j <= i; j++) {
    if (T[j].kind !== "operator" || T[j].value !== "=") continue;
    let s = j - 1, e = j + 1;
    while (s - 2 > on && isPunct(T[s - 1], ".")) s -= 2;
    while (e + 2 <= i && isPunct(T[e + 1], ".")) e += 2;
    const left = chainAt(T, s, j), right = chainAt(T, j + 1, Math.min(e, i) + 1);
    if (j === i) { if (left) out.left = keys(left); } else if (left && right && left.length > 1 && right.length > 1) {
      out.written.push([keys(left).slice(-2).join("."), keys(right).slice(-2).join(".")]);
    }
  }
  return out;
}

/**
 * `FROM users u JOIN roles r ON |` where only a third table links the two: that table's join, put before the one being
 * written, and both conditions. `target`: where the joined table's reference starts; `on`: where the ON after it does.
 */
export function betweenRows(
  last: OnSource, others: readonly OnSource[], p: { env: SourceEnv; taken: ReadonlySet<string>; aliasMask: string; words: readonly string[]; table(o: SnapObject): string; target: number; on: number },
): JoinRow[] {
  const { idx } = p.env, g = joinGraph(idx);
  const rows: (JoinRow & { over: string })[] = [];
  // Nothing hangs on the table between after a SEMI or ANTI join, and an ASOF join needs a condition no key tells.
  if (!last.obj || p.words.some((w) => HIDES_RIGHT.has(w) || w === "ASOF")) return [];
  const ends = g.to(last.obj).filter((l) => l.kind !== "name" && isLinkTable(l.child, g)).slice(0, MAX_BETWEEN);
  for (const other of [...others].reverse()) for (const second of ends) {
    const firsts = other.obj ? g.to(other.obj).filter((l) => l.child === second.child && l !== second && l.kind !== "name") : [];
    for (const first of firsts) {
      if (rows.length >= MAX_THROUGH) break;
      const mid: Source = { ref: "", obj: second.child, columns: ownColumns({ obj: second.child, idx }, p.env) };
      const c1 = linkCondition(first, mid, other, false), c2 = linkCondition(second, mid, last, true);
      if (!c1 || !c2) continue;
      const alias = suggestAlias(second.child.name, p.taken, p.aliasMask);
      const write = (a: string, esc: (s: string) => string) =>
        `${esc(p.table(second.child))} ${a} ON ${condition(c1, esc(other.ref), a, esc)}\n${p.words.join(" ") || "JOIN"} ${esc(p.env.text.slice(p.target, p.on))}ON ${condition(c2, a, esc(last.ref), esc)}`;
      const shownAs = write(alias, (s) => s).replace("\n", " ");
      rows.push({
        label: `through ${second.child.name}`, detail: `2 JOINs · ${shownAs}`, insertText: write(`\${1:${escapeSnippetText(alias)}}`, escapeSnippetText), isSnippet: true,
        match: [`through ${second.child.name}`, second.child.name], order: rows.length, replaceFrom: p.target, over: over(first, second),
      });
    }
  }
  return rows.map(({ over: columns, ...row }) => (rows.some((x) => x.over !== columns && x.label === row.label) ? { ...row, label: `${row.label} (${columns})` } : row));
}

/** A source of an ON, with the key its columns' qualifier is compared by. */
export type OnSource = Source & { key: string };

export interface OnAnswer {
  /** Whole conditions, best first. */
  rows: JoinRow[];
  /** The columns that come next there, best first, `qualifier.column` as written. */
  columns: string[];
}

/**
 * After ON: `right` are the tables being joined (several where the join is of a parenthesised one), `left` the ones before
 * them. Where a condition starts: those that are not written yet. Elsewhere only columns: after `a.x =` the ones it is equal
 * to.
 */
export function onAnswer(right: readonly OnSource[], left: readonly OnSource[], place: OnPlace, dialect: Dialect): OnAnswer {
  const key = (s: OnSource, c: SourceColumn) => `${s.key}.${columnKey(c, dialect)}`;
  const ways = [...right].reverse().flatMap((last) => left.flatMap((other, i) => conditions(last, other).map((c) => ({ c, last, other, at: left.length - i }))));
  const order = (w: (typeof ways)[number]) => (w.other.obj && w.other.obj === w.last.obj ? roleOrder(w.c, w.last.ref, w.other.ref) : 1);
  ways.sort((a, b) => RANK[a.c.kind] - RANK[b.c.kind] || a.at - b.at || order(a) - order(b));
  const columns = new Set<string>();
  if (place.left) {
    const name = place.left[place.left.length - 1];
    const is = (s: OnSource, c: SourceColumn) => columnKey(c, dialect) === name && (place.left!.length === 1 || s.key === place.left![place.left!.length - 2]);
    for (const { c, last, other } of ways) for (const [x, y] of c.pairs) {
      if (is(last, x)) columns.add(`${other.ref}.${y.text}`);
      else if (is(other, y)) columns.add(`${last.ref}.${x.text}`);
    }
    // Nothing links it: the column of its name on the other side, the table being joined first; but a column of another
    // reading of the same table is no pair of itself (`e.manager_id = m.manager_id`).
    const of = [...right, ...left].find((s) => s.columns.some((c) => is(s, c)));
    if (of) for (const s of [...(right.includes(of) ? left : right)].reverse()) {
      if (s.obj && s.obj === of.obj) continue;
      const c = s.columns.find((x) => x.name.toLowerCase() === name.toLowerCase());
      if (c) columns.add(`${s.ref}.${c.text}`);
    }
    return { rows: [], columns: [...columns] };
  }
  const written = new Set(place.written.flatMap(([a, b]) => [`${a}=${b}`, `${b}=${a}`]));
  const rows = new Map<string, JoinRow>();
  for (const { c, last, other } of ways) {
    const open = c.pairs.filter(([x, y]) => !written.has(`${key(last, x)}=${key(other, y)}`));
    // Another way to join the same two, once one is written, is no next condition.
    if (!open.length || (written.size && open.length === c.pairs.length)) continue;
    for (const [x, y] of open) { columns.add(`${last.ref}.${x.text}`); columns.add(`${other.ref}.${y.text}`); }
    const text = open.map(([x, y]) => `${last.ref}.${x.text} = ${other.ref}.${y.text}`).join(" AND ");
    if (!rows.has(text)) rows.set(text, { label: text, detail: kindText(c), insertText: text, isSnippet: false, match: [text, `${other.ref}.${text}`], order: rows.size });
  }
  return { rows: place.starts ? [...rows.values()] : [], columns: [...columns] };
}
