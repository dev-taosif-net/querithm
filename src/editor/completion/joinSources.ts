// What a statement can join (completion Phase 2 slice 3): its tables, and the CTEs, derived and temporary tables whose
// columns count as the table columns they come from (`WITH recent AS (SELECT o.customer_id …)`: the customers' key). The
// select lists are read on the lexer's tokens (CLAUDE.md §2); what they read from is the scanner's answer inside them.
import type { Dialect, SnapObject } from "../../ipc/contract";
import { nameKey } from "../../engines";
import { detailsPending } from "../../ipc/snapObject";
import { isWord } from "./expressionStart";
import { getStream, type Token } from "./lexer";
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
}

/** A table's columns, each its own origin; while a large schema's are not read, those its foreign keys name. */
export function ownColumns(hit: TableHit, env: Pick<SourceEnv, "stored">): SourceColumn[] {
  if (detailsPending(hit.obj)) {
    return linkedColumns(joinGraph(hit.idx), hit.obj).map((name) => ({ name, text: env.stored(name), exact: true, origin: { idx: hit.idx, obj: hit.obj, column: name } }));
  }
  return tableColumnsOf(hit.obj).map((c) => ({ name: c.name, text: env.stored(c.name), exact: true, type: c.type, origin: { idx: hit.idx, obj: hit.obj, column: c.name } }));
}

/** CTEs read through CTEs: as far as this. */
const MAX_DEPTH = 6;

/**
 * The columns of a CTE, a derived or a temporary table, each with the table column it shows when it is one as it is.
 * Undefined where no query of its own is known.
 */
export function queryColumns(t: TableInScope, env: SourceEnv, depth = 0): SourceColumn[] | undefined {
  if (depth > MAX_DEPTH) return undefined;
  const T = getStream(env.text, env.dialect).code;
  let select = -1;
  if (t.bodyOpen !== undefined) {
    const open = lastStartingBefore(T, t.bodyOpen + 1);
    if (isPunct(T[open], "(")) select = firstSelect(T, open + 1);
  } else if (!t.isCte && !t.isDerived) {
    const made = temporary(T, t, env);
    if (typeof made !== "number") return made;
    select = made;
  }
  if (select < 0) return undefined;
  const columns = selectColumns(T, select, env, depth);
  // `WITH c (a, b) AS (SELECT x, y …)`: the names are the list's, in its order.
  const names = t.columns;
  if (!names || names.length !== columns.length) return columns;
  return columns.map((c, i) => {
    const quoted = !!t.quotedColumns?.includes(names[i]);
    return c.name === names[i] ? c : { ...c, name: names[i], exact: quoted, text: env.written(names[i], quoted) };
  });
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

/** Where an earlier statement of the script makes the table: its SELECT's token, or its columns from CREATE TABLE. */
function temporary(T: readonly Token[], t: TableInScope, env: SourceEnv): number | SourceColumn[] | undefined {
  if (t.schema !== undefined) return undefined;
  const key = nameKey(t.name, !!t.quoted, env.dialect);
  const is = (x: Token) => (x.kind === "ident" || x.kind === "qident") && nameKey(x.value, x.kind === "qident", env.dialect) === key;
  for (let at = T.length - 1, n = 0; at > 0 && n < LOOK_BACK; at--, n++) {
    if (!is(T[at])) continue;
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

const LIST_ENDS = new Set(["FROM", "INTO", "WHERE", "GROUP", "HAVING", "ORDER", "UNION", "EXCEPT", "INTERSECT", "MINUS", "LIMIT", "WINDOW", "QUALIFY", "PREWHERE", "OFFSET", "FETCH", "FOR"]);

/** The columns the SELECT at `s` gives. */
function selectColumns(T: readonly Token[], s: number, env: SourceEnv, depth: number): SourceColumn[] {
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
  const known = new Map<TableInScope, readonly SourceColumn[]>();
  const columnsOf = (t: TableInScope): readonly SourceColumn[] => {
    let c = known.get(t);
    if (!c) {
      const hit = t.isCte || t.isDerived ? undefined : env.resolve(t);
      known.set(t, (c = hit ? ownColumns(hit, env) : queryColumns(t, env, depth + 1) ?? []));
    }
    return c;
  };
  const key = (t: Token) => nameKey(t.value, t.kind === "qident", env.dialect);
  const called = (t: TableInScope, x: Token) => nameKey(t.alias ?? t.name, !!(t.alias !== undefined ? t.aliasQuoted : t.quoted), env.dialect) === key(x);
  const find = (parts: readonly Token[]): SourceColumn | undefined => {
    const want = key(parts[parts.length - 1]);
    const from = parts.length > 1 ? inner.filter((t) => called(t, parts[parts.length - 2])) : inner;
    const hits = from.flatMap((t) => columnsOf(t).filter((c) => columnKey(c, env.dialect) === want).slice(0, 1));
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
    else if (y - x > 1 && isId(end) && !isPunct(T[y - 2], ".")) b = y - 1;
    if (!isId(name)) continue;
    const parts = chainAt(T, a, b);
    const from = parts && find(parts);
    out.push({ ...(from ? { type: from.type, origin: from.origin } : {}), name: name.value, exact: name.kind === "qident", text: env.written(name.value, name.kind === "qident") });
  }
  return out;
}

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
