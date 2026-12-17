// What a statement can join (completion Phase 2 slice 3): its tables, and the CTEs, derived and temporary tables whose
// columns count as the table columns they come from (`WITH recent AS (SELECT o.customer_id …)`: the customers' key). The
// select lists are read on the lexer's tokens (CLAUDE.md §2); what they read from is the scanner's answer inside them.
import type { Dialect, SnapObject } from "../../ipc/contract";
import { nameKey } from "../../engines";
import { detailsPending } from "../../ipc/snapObject";
import { isWord } from "./expressionStart";
import { getStream, type Token, type TokenStream } from "./lexer";
import { W, isPunct, lastStartingBefore, scan } from "./scanner";
import { joinGraph, linkedColumns, tableColumnsOf } from "./joinGraph";
import type { TableHit } from "./schemaIndex";
import type { SchemaIndex, TableInScope } from "./types";

/** The table column a source's column shows. */
export interface Origin { idx: SchemaIndex; obj: SnapObject; column: string }

export interface SourceColumn {
  name: string;
  /** As it is written after the source's name. */
  text: string;
  /** The name is exact: a stored one, or written quoted. */
  exact: boolean;
  type?: string;
  origin?: Origin;
}

/** The key its name is compared by. */
export const columnKey = (c: SourceColumn, dialect: Dialect): string => nameKey(c.name, c.exact, dialect);

/** A table, CTE, derived or temporary table, with the columns known of it. */
export interface Source {
  /** What its columns are qualified with, as written; "" for one not joined yet. */
  ref: string;
  columns: readonly SourceColumn[];
  /** The table itself, when it is one. */
  obj?: SnapObject;
}

export interface SourceEnv {
  /** The text the cursor's code is in (a `$$` body's own), as `TableInScope.bodyOpen` counts. */
  text: string;
  dialect: Dialect;
  idx: SchemaIndex;
  resolve(t: TableInScope): TableHit | undefined;
  /** A name of the statement as it must be written. */
  written(name: string, quoted: boolean): string;
  /** A stored name as it must be written. */
  stored(name: string): string;
  /** The queries' columns worked out for this list (queryColumns). */
  memo?: Map<string, Known>;
}

/** A query's columns, and whether they may be others at the next look at the same text (a table that is not read yet). */
interface Known { columns?: SourceColumn[]; unsure: boolean }

/** A table's columns, each its own origin; while a large schema's are not read, those its foreign keys name. */
export function ownColumns(hit: TableHit, env: Pick<SourceEnv, "stored">): SourceColumn[] {
  if (detailsPending(hit.obj)) {
    return linkedColumns(joinGraph(hit.idx), hit.obj).map((name) => ({ name, text: env.stored(name), exact: true, origin: { idx: hit.idx, obj: hit.obj, column: name } }));
  }
  return tableColumnsOf(hit.obj).map((c) => ({ name: c.name, text: env.stored(c.name), exact: true, type: c.type, origin: { idx: hit.idx, obj: hit.obj, column: c.name } }));
}

/** CTEs read through CTEs: as far as this. */
const MAX_DEPTH = 60;
/** Queries remembered from one keystroke to the next per schema, and the longest text before a query's end that is. */
const MAX_KEPT = 400, MAX_KEPT_TEXT = 50_000;
const KEPT = new WeakMap<SchemaIndex, Map<string, SourceColumn[] | undefined>>();

/**
 * The columns of a CTE, a derived or a temporary table, each with the table column it shows when it is one as it is.
 * Undefined where no query of its own is known. Each query is read once per list, and not again while the text up to its
 * end stays: forty CTEs that read one another took seconds at every key (review 2026-12-16).
 */
export function queryColumns(t: TableInScope, env: SourceEnv, depth = 0): SourceColumn[] | undefined {
  return once(named(t, known(t, env, depth).columns, env), env.dialect);
}

function known(t: TableInScope, env: SourceEnv, depth: number): Known {
  const memo = (env.memo ??= new Map());
  const key = t.bodyOpen !== undefined ? String(t.bodyOpen) : `t${nameKey(t.name, !!t.quoted, env.dialect)}`;
  const hit = memo.get(key);
  if (hit) return hit;
  if (depth > MAX_DEPTH) return { unsure: true };
  // A query that reads itself (a recursive CTE): nothing more is known of it there.
  memo.set(key, { unsure: true });
  let kept: Map<string, SourceColumn[] | undefined> | undefined, text = "";
  if (t.bodyOpen !== undefined) {
    const T = getStream(env.text, env.dialect).code;
    const end = closing(T, lastStartingBefore(T, t.bodyOpen + 1));
    if (end >= 0 && T[end].end <= MAX_KEPT_TEXT) {
      kept = KEPT.get(env.idx);
      if (!kept) KEPT.set(env.idx, (kept = new Map()));
      text = `${t.bodyOpen}\u0001${env.text.slice(0, T[end].end)}`;
    }
  }
  let out: Known;
  if (kept?.has(text)) out = { columns: kept.get(text), unsure: false };
  else {
    out = { unsure: false };
    out.columns = read(t, env, depth, out);
    if (kept && !out.unsure) {
      if (kept.size >= MAX_KEPT) kept.delete(kept.keys().next().value!);
      kept.set(text, out.columns);
    }
  }
  memo.set(key, out);
  return out;
}

/** The token that closes the parenthesis at `open`; -1 for none. */
function closing(T: readonly Token[], open: number): number {
  for (let i = open, depth = 0; i >= 0 && i < T.length; i++) {
    if (isPunct(T[i], "(")) depth++;
    else if (isPunct(T[i], ")") && --depth === 0) return i;
  }
  return -1;
}

/** `WITH c (a, b) AS (SELECT x, y …)`: the names are the list's, in its order. */
function named(t: TableInScope, columns: SourceColumn[] | undefined, env: SourceEnv): SourceColumn[] | undefined {
  const names = t.columns;
  if (!columns || !names || names.length !== columns.length) return columns;
  return columns.map((c, i) => {
    const quoted = !!t.quotedColumns?.includes(names[i]);
    return c.name === names[i] ? c : { ...c, name: names[i], exact: quoted, text: env.written(names[i], quoted) };
  });
}

/** Without the columns that have no name, and those two of which have one: written after the query's name, it means neither. */
function once(columns: SourceColumn[] | undefined, dialect: Dialect): SourceColumn[] | undefined {
  if (!columns) return undefined;
  const n = new Map<string, number>();
  for (const c of columns) n.set(columnKey(c, dialect), (n.get(columnKey(c, dialect)) ?? 0) + 1);
  return n.size === columns.length && columns.every((c) => c.name) ? columns : columns.filter((c) => c.name && n.get(columnKey(c, dialect)) === 1);
}

function read(t: TableInScope, env: SourceEnv, depth: number, as: Known): SourceColumn[] | undefined {
  const stream = getStream(env.text, env.dialect), T = stream.code;
  let select = -1;
  if (t.bodyOpen !== undefined) {
    const open = lastStartingBefore(T, t.bodyOpen + 1);
    if (isPunct(T[open], "(")) select = firstSelect(T, open + 1);
  } else if (!t.isCte && !t.isDerived) {
    const made = temporary(stream, t, env);
    if (typeof made !== "number") return made;
    select = made;
  }
  return select < 0 ? undefined : selectColumns(T, select, env, depth, as);
}

/**
 * Whether the query at the token `at` can read the CTE whose body opens at `bodyOpen`: not one written further on, and its
 * own only after a UNION in it (a recursive CTE's second part).
 */
export function cteReadable(T: readonly Token[], bodyOpen: number | undefined, at: number): boolean {
  if (bodyOpen === undefined) return true;
  if (at < 0 || bodyOpen > T[at].start) return false;
  for (let i = at, depth = 0, union = false; i >= 0 && T[i].start >= bodyOpen; i--) {
    if (isPunct(T[i], ")")) depth++;
    else if (isPunct(T[i], "(") && depth-- === 0) {
      if (T[i].start === bodyOpen) return union;
      depth = 0;
      union = false;
    } else if (depth === 0 && W(T[i]) === "UNION") union = true;
  }
  return true;
}

/** The first SELECT at this level from `i` on; -1 when the level ends before one. */
function firstSelect(T: readonly Token[], i: number): number {
  for (let depth = 0; i < T.length; i++) {
    if (isPunct(T[i], "(")) depth++;
    else if (isPunct(T[i], ")")) { if (depth-- === 0) return -1; } else if (depth === 0 && W(T[i]) === "SELECT") return i;
  }
  return -1;
}

/** How far back the statement that makes a temporary table is looked for (tokens). */
const LOOK_BACK = 50_000;

/**
 * The names that follow INTO, TABLE or EXISTS, last first: all that can make a table. Found once for each version of the text:
 * kept by the stream, never by its `code`, which the next keystroke changes in place.
 */
const MADE = new WeakMap<TokenStream, number[]>();
function madeNames(stream: TokenStream): number[] {
  let at = MADE.get(stream);
  if (!at) {
    MADE.set(stream, (at = []));
    const T = stream.code;
    for (let i = T.length - 1, end = Math.max(0, i - LOOK_BACK); i > end; i--) {
      const before = T[i - 1].upper;
      if ((before === "INTO" || before === "TABLE" || before === "EXISTS") && (T[i].kind === "ident" || T[i].kind === "qident")) at.push(i);
    }
  }
  return at;
}

/** Where an earlier statement of the script makes the table: its SELECT's token, or its columns from CREATE TABLE. */
function temporary(stream: TokenStream, t: TableInScope, env: SourceEnv): number | SourceColumn[] | undefined {
  if (t.schema !== undefined) return undefined;
  const T = stream.code;
  const key = nameKey(t.name, !!t.quoted, env.dialect);
  // Comparing every name of the script took 11 ms a key for a table nobody knows (12,000-line package, 2026-12-17).
  for (const at of madeNames(stream)) {
    if (nameKey(T[at].value, T[at].kind === "qident", env.dialect) !== key) continue;
    const before = W(T[at - 1]);
    if (before === "INTO") {
      // SQL Server, PostgreSQL `SELECT … INTO t`; `INSERT INTO t SELECT …` makes no table.
      for (let j = at - 2, depth = 0; j >= 0 && !isPunct(T[j], ";"); j--) {
        if (isPunct(T[j], ")")) depth++;
        else if (isPunct(T[j], "(")) { if (depth-- === 0) break; } else if (depth === 0 && W(T[j]) === "SELECT") return j;
        else if (depth === 0 && W(T[j]) === "INSERT") break;
      }
    } else if (before === "TABLE" || before === "EXISTS") {
      if (W(T[at + 1]) === "AS") return firstSelect(T, isPunct(T[at + 2], "(") ? at + 3 : at + 2);
      // MySQL takes the query without AS.
      if (isPunct(T[at + 1], "(")) return W(T[at + 2]) === "SELECT" ? at + 2 : declaredColumns(T, at + 1, env);
    }
  }
  return undefined;
}

const NO_COLUMN = new Set(["CONSTRAINT", "PRIMARY", "UNIQUE", "FOREIGN", "CHECK", "KEY", "INDEX", "EXCLUDE", "LIKE", "PERIOD"]);

/** The columns of a CREATE TABLE list that opens at `open`: names and types. */
function declaredColumns(T: readonly Token[], open: number, env: SourceEnv): SourceColumn[] {
  const out: SourceColumn[] = [];
  let starts = true;
  for (let i = open + 1, depth = 0; i < T.length; i++) {
    const t = T[i];
    if (isPunct(t, "(")) { depth++; continue; }
    if (isPunct(t, ")")) { if (depth-- === 0) break; continue; }
    if (depth > 0) continue;
    if (isPunct(t, ",")) { starts = true; continue; }
    if (starts && isId(t) && (t.kind === "qident" || !NO_COLUMN.has(t.upper))) out.push({ name: t.value, text: env.written(t.value, t.kind === "qident"), exact: t.kind === "qident", type: T[i + 1]?.value });
    starts = false;
  }
  return out;
}

/** A column without a name: it keeps its place for a column list (`WITH c (a, b)`). */
const NAMELESS: SourceColumn = { name: "", text: "", exact: true };

const LIST_ENDS = new Set(["FROM", "INTO", "WHERE", "GROUP", "HAVING", "ORDER", "UNION", "EXCEPT", "INTERSECT", "MINUS", "LIMIT", "WINDOW", "QUALIFY", "PREWHERE", "OFFSET", "FETCH", "FOR"]);

/** The columns the SELECT at `s` gives. */
function selectColumns(T: readonly Token[], s: number, env: SourceEnv, depth: number, as: Known): SourceColumn[] {
  if (!T[s + 1]) return [];
  let i = s + 1;
  if (W(T[i]) === "DISTINCT" || W(T[i]) === "ALL") i++;
  if (W(T[i]) === "TOP") i += isPunct(T[i + 1], "(") ? 4 : 2;
  const items: [number, number][] = [];
  for (let d = 0, from = i; ; i++) {
    const t = T[i];
    if (!t || (d === 0 && (isPunct(t, ")") || isPunct(t, ";") || (isWord(T, i) && LIST_ENDS.has(t.upper) && W(T[i - 1]) !== "AS")))) { items.push([from, i]); break; }
    if (isPunct(t, "(")) d++;
    else if (isPunct(t, ")")) d--;
    else if (d === 0 && isPunct(t, ",")) { items.push([from, i]); from = i + 1; }
  }
  const scope = scan(env.text, T[s + 1].start, env.dialect, env.idx).tablesInScope;
  const level = Math.max(0, ...scope.map((t) => t.depth ?? 0));
  const inner = scope.filter((t) => (t.depth ?? 0) === level);
  const found = new Map<TableInScope, readonly SourceColumn[]>();
  const columnsOf = (t: TableInScope): readonly SourceColumn[] => {
    let c = found.get(t);
    if (!c) {
      const hit = t.isCte || t.isDerived ? undefined : env.resolve(t);
      // Of this schema, and read: the same at the next look. A table nobody knows may be one of a database not read yet.
      if (hit) as.unsure ||= hit.idx !== env.idx || detailsPending(hit.obj);
      else {
        const query = known(t, env, depth + 1);
        as.unsure ||= query.unsure || (!t.isCte && !t.isDerived);
        c = named(t, query.columns, env);
      }
      found.set(t, (c = hit ? ownColumns(hit, env) : c ?? []));
    }
    return c;
  };
  const key = (t: Token) => nameKey(t.value, t.kind === "qident", env.dialect);
  const called = (t: TableInScope, x: Token) => nameKey(t.alias ?? t.name, !!(t.alias !== undefined ? t.aliasQuoted : t.quoted), env.dialect) === key(x);
  const find = (parts: readonly Token[]): SourceColumn | undefined => {
    const want = key(parts[parts.length - 1]);
    const from = parts.length > 1 ? inner.filter((t) => called(t, parts[parts.length - 2])) : inner;
    const hits = from.flatMap((t) => columnsOf(t).filter((c) => columnKey(c, env.dialect) === want));
    return hits.length === 1 ? hits[0] : undefined;
  };
  const out: SourceColumn[] = [];
  for (const [x, y] of items) {
    if (y <= x) continue;
    const end = T[y - 1];
    if (end.kind === "operator" && end.value === "*" && (y - x === 1 || isPunct(T[y - 2], "."))) {
      for (const t of y - x === 1 ? inner : inner.filter((t) => called(t, T[y - 3]))) out.push(...columnsOf(t));
      continue;
    }
    // `name = expression` (SQL Server), `expression [AS] name`, or a column by its own name.
    let a = x, b = y, name = end;
    if (env.dialect === "tsql" && y - x > 2 && T[x + 1].kind === "operator" && T[x + 1].value === "=") { name = T[x]; a = x + 2; }
    else if (y - x > 2 && W(T[y - 2]) === "AS") b = y - 2;
    else if (y - x > 1 && isId(end) && !isPunct(T[y - 2], ".")) {
      // `total / customer_id` has no name of its own.
      if (!endsOperand(T[y - 2])) { out.push(NAMELESS); continue; }
      b = y - 1;
    }
    if (!isId(name)) { out.push(NAMELESS); continue; }
    const parts = chainAt(T, a, b);
    const from = parts && find(parts);
    out.push({ ...(from ? { type: from.type, origin: from.origin } : {}), name: name.value, exact: name.kind === "qident", text: env.written(name.value, name.kind === "qident") });
  }
  return out;
}

/** Words that may end an operand or a table's reference. */
const ENDS_OPERAND = new Set(["END", "NULL", "TRUE", "FALSE", "CURRENT_DATE", "CURRENT_TIMESTAMP", "CURRENT_USER", "FINAL"]);

/** An operand or a table's reference may end with this token. */
export const endsOperand = (t: Token | undefined): boolean =>
  !!t && !t.open && (t.kind === "ident" || t.kind === "qident" || t.kind === "number" || t.kind === "string" || t.kind === "variable" || t.kind === "param" || isPunct(t, ")")
    || (t.kind === "keyword" && ENDS_OPERAND.has(t.upper)));

export const isId = (t: Token | undefined): t is Token => t !== undefined && (t.kind === "ident" || t.kind === "qident" || t.kind === "keyword");

/** The parts of the dotted name that the tokens [a, b) are; undefined when they are anything else. */
export function chainAt(T: readonly Token[], a: number, b: number): Token[] | undefined {
  if (b <= a || (b - a) % 2 === 0) return undefined;
  const parts: Token[] = [];
  for (let i = a; i < b; i++) {
    if ((i - a) % 2 !== 0) { if (!isPunct(T[i], ".")) return undefined; } else if (isId(T[i])) parts.push(T[i]); else return undefined;
  }
  return parts;
}
