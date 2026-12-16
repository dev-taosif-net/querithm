// What kind of value the place being typed wants, read back over the tokens before it (never a regex over SQL): the column
// it is compared with (`o.customer_id = |`, `BETWEEN |`, `IN (|`), the one it is assigned to (`SET total = |`), or the
// argument of which function (`SUM(|`). A list ranks by it and hides nothing: where nothing is recognised, nothing is said.
import type { Token } from "./lexer";

export interface ColumnRef {
  name: string;
  quoted: boolean;
  qualifier?: string;
  qualifierQuoted?: boolean;
}

export interface Expected {
  /** The column on the other side of the comparison, or the one a value is assigned to. */
  column?: ColumnRef;
  /** The value is assigned to it (`SET a = |`), not compared. */
  assigned?: boolean;
  /** In the parentheses of IN: a query or a list of values. */
  inList?: boolean;
  /** An upsert's SET list: how the row that was to be inserted is named (`excluded`, MySQL's alias or `VALUES(…)`). */
  upsert?: "excluded" | "values" | { alias: string };
  /** The call the place is an argument of, by its name in upper case, and which argument (from 0). */
  call?: { name: string; argument: number };
}

const COMPARISONS = new Set(["=", "==", "<>", "!=", "<", ">", "<=", ">=", "<=>", "^=", "!<", "!>"]);
const LIKE = new Set(["LIKE", "ILIKE", "RLIKE", "REGEXP", "GLOB"]);
/** Tokens read back at most. */
const LOOK_BACK = 400;

const sign = (t: Token | undefined, v: string): boolean => !!t && (t.kind === "punct" || t.kind === "operator") && t.value === v;
const isName = (t: Token | undefined): boolean => !!t && (t.kind === "ident" || t.kind === "qident" || t.kind === "keyword");
const word = (T: readonly Token[], i: number): string => { const t = T[i]; return t && (t.kind === "ident" || t.kind === "keyword") && !sign(T[i - 1], ".") ? t.upper : ""; };

/** The column a name ending at token `i` is, when it stands alone: `o.total` in `o.total = |`, never in `o.tax + o.total = |`. */
function columnAt(T: readonly Token[], i: number): { ref: ColumnRef; first: number } | undefined {
  const t = T[i];
  if (!t || (t.kind !== "ident" && t.kind !== "qident" && !(t.kind === "keyword" && sign(T[i - 1], ".")))) return undefined;
  const ref: ColumnRef = { name: t.value, quoted: t.kind === "qident" };
  let first = i;
  if (sign(T[i - 1], ".") && isName(T[i - 2])) {
    ref.qualifier = T[i - 2].value;
    ref.qualifierQuoted = T[i - 2].kind === "qident";
    first = i - 2;
    while (sign(T[first - 1], ".") && isName(T[first - 2])) first -= 2; // schema.table.column: the table is what names it
  }
  const before = T[first - 1];
  // Part of a larger value: its own type says nothing about the whole.
  if (before?.kind === "operator" && !COMPARISONS.has(before.value)) return undefined;
  return { ref, first };
}

/** The `(` that is open before token `k`, and how many commas of its own stand after it; -1 when none is. */
function openParen(T: readonly Token[], k: number, start: number): { at: number; commas: number } {
  let depth = 0, commas = 0;
  for (let i = k, n = 0; i >= start && n < LOOK_BACK; i--, n++) {
    if (sign(T[i], ")")) depth++;
    else if (sign(T[i], "(")) { if (depth === 0) return { at: i, commas }; depth--; } else if (depth === 0 && sign(T[i], ",")) commas++;
  }
  return { at: -1, commas: 0 };
}

/** The SET list token `k` is in belongs to an upsert: how it names the row that was to be inserted. */
function upsertAt(T: readonly Token[], k: number, start: number): Expected["upsert"] {
  for (let i = k, depth = 0; i > start; i--) {
    if (sign(T[i], ")")) depth++;
    else if (sign(T[i], "(")) { if (depth === 0) return undefined; depth--; }
    if (depth > 0) continue;
    const w = word(T, i), p = word(T, i - 1);
    if (w === "UPDATE" && p === "DO") return "excluded";
    if (w === "UPDATE" && p === "KEY") {
      // INSERT … VALUES (…) AS new ON DUPLICATE KEY UPDATE (MySQL 8.0.19).
      const on = i - 3;
      return word(T, on) === "ON" && word(T, on - 2) === "AS" && isName(T[on - 1]) ? { alias: T[on - 1].value } : "values";
    }
    if (w === "SELECT" || w === "WHERE") return undefined;
  }
  return undefined;
}

/** What the place after token `k` of the statement that starts at `start` wants. `setList`: the place is in a SET list. */
export function expectedAt(T: readonly Token[], start: number, k: number, setList: boolean): Expected | undefined {
  const t = T[k];
  if (!t || k <= start) return undefined;
  const compared = (end: number): Expected | undefined => { const c = columnAt(T, end); return c && { column: c.ref }; };
  if (t.kind === "operator" && COMPARISONS.has(t.value)) {
    const c = columnAt(T, k - 1);
    if (!c) return undefined;
    const before = T[c.first - 1];
    const assigned = setList && t.value === "=" && (sign(before, ",") || word(T, c.first - 1) === "SET" || word(T, c.first - 1) === "UPDATE");
    if (!assigned) return { column: c.ref };
    const upsert = upsertAt(T, k, start);
    return { column: c.ref, assigned, ...(upsert ? { upsert } : {}) };
  }
  const w = word(T, k);
  if (LIKE.has(w) || w === "BETWEEN") return compared(word(T, k - 1) === "NOT" ? k - 2 : k - 1);
  if (w === "AND") {
    // `a BETWEEN 1 AND |`: the same column's other end.
    for (let i = k - 1, depth = 0; i > start && k - i < 40; i--) {
      if (sign(T[i], ")")) depth++;
      else if (sign(T[i], "(")) { if (depth-- === 0) return undefined; }
      if (depth > 0) continue;
      const x = word(T, i);
      if (x === "BETWEEN") return compared(word(T, i - 1) === "NOT" ? i - 2 : i - 1);
      if (x === "AND" || x === "OR" || x === "WHERE" || x === "ON" || x === "WHEN" || x === "HAVING") return undefined;
    }
    return undefined;
  }
  const opens = sign(t, "("), next = sign(t, ",");
  if (!opens && !next && w !== "DISTINCT" && w !== "FROM") return undefined;
  const { at, commas } = openParen(T, k, start);
  if (at <= start) return undefined;
  const owner = word(T, at - 1);
  if (owner === "IN") { const c = compared(word(T, at - 2) === "NOT" ? at - 3 : at - 2); return { ...c, inList: true }; }
  if (owner === "VALUES" && setList) {
    // MySQL `total = VALUES(|`: the same column of the row that was to be inserted.
    const c = sign(T[at - 2], "=") ? columnAt(T, at - 3) : undefined;
    return c && { column: c.ref, assigned: true, upsert: "values" };
  }
  const f = T[at - 1];
  if (!f || (f.kind !== "ident" && f.kind !== "keyword")) return undefined;
  if (w === "FROM") return f.upper === "EXTRACT" ? { call: { name: f.upper, argument: 1 } } : undefined; // EXTRACT(YEAR FROM |)
  return { call: { name: f.upper, argument: commas } };
}
