// Postfix completion (completion Phase 2 slice 6): after a finished operand or a table's name, `.` and a word rewrite the
// expression before the dot (`Total.sum` → `SUM(Total)`). What stands before the dot and what may stand in its place are
// read on the lexer's tokens (CLAUDE.md §2: never a regex over SQL); the names are resolved by the list's builder
// (complete.ts), so only a column, a variable, a call or a group is rewritten, and a table only where a statement starts.
import type { Dialect } from "../../ipc/contract";
import { isWord, startsExpressionAfter } from "./expressionStart";
import type { Token } from "./lexer";
import { W, isPunct } from "./scanner";
import { escapeSnippetText } from "./surround";

/** What stands before the dot: the tokens `from` … the one before the dot. */
export interface Operand {
  from: number;
  kind: "name" | "variable" | "call" | "group";
  /** A name's parts, or a call's function name's. */
  parts: Token[];
}

/** What the list offers after the dot (CompletionResult.postfix): the operand's text and what it may become. */
export interface Postfix {
  /** Where the operand starts in the document. */
  start: number;
  operand: string;
  uses: PostfixWord[];
  /** The statement ends with its `;` after the cursor already. */
  ended?: boolean;
}

export type PostfixWord = "sum" | "avg" | "min" | "max" | "count" | "isnull" | "notnull" | "in" | "between" | "like" | "cast" | "coalesce" | "desc" | "select" | "countrows";

const AGGREGATE_USES: PostfixWord[] = ["sum", "count", "avg", "min", "max"];
const CONDITION_USES: PostfixWord[] = ["isnull", "notnull", "in", "between", "like"];

/** Words after which a `(` opens a group, not a call's arguments, also when glued to it (`WHERE(a)`). */
const GROUP_AFTER = new Set([
  "SELECT", "DISTINCT", "WHERE", "AND", "OR", "NOT", "ON", "HAVING", "BY", "WHEN", "THEN", "ELSE", "CASE", "BETWEEN", "LIKE", "PREWHERE", "QUALIFY",
  "IF", "WHILE", "RETURN",
]);
/** Words whose `(…)` is no operand: a list, a subquery's or a window's. */
const NO_OPERAND = new Set([
  "IN", "EXISTS", "VALUES", "ANY", "ALL", "SOME", "OVER", "FILTER", "WITHIN", "USING", "AS", "INTO", "FROM", "JOIN", "TABLE", "KEY", "INDEX", "UNIQUE",
  "CHECK", "REFERENCES", "TOP", "WITH", "LIMIT", "SET", "INCLUDE", "PARTITION",
]);
/** A group holding one of these between its parentheses is a condition or a row, not a value. */
const CONDITION_WORDS = new Set(["AND", "OR", "NOT", "IS", "IN", "LIKE", "BETWEEN", "EXISTS"]);
const COMPARISONS = new Set(["=", "==", "<>", "!=", "<", ">", "<=", ">=", "<=>", "!<", "!>", "^="]);
const AGGREGATES = new Set([
  "SUM", "COUNT", "COUNT_BIG", "AVG", "MIN", "MAX", "STRING_AGG", "GROUP_CONCAT", "LISTAGG", "ARRAY_AGG", "STDEV", "STDDEV", "VAR", "VARIANCE", "GROUPING",
]);
/** How far back a check reads before it gives up (tokens). */
const LOOK_BACK = 2048;

const isName = (t: Token | undefined): t is Token => t !== undefined && (t.kind === "ident" || t.kind === "qident" || t.kind === "keyword");

/** The index of the `(` that the `)` at `i` closes, or -1. */
function opening(T: readonly Token[], i: number): number {
  let depth = 0;
  for (let j = i, n = 0; j >= 0 && n < LOOK_BACK; j--, n++) {
    if (isPunct(T[j], ")")) depth++;
    else if (isPunct(T[j], "(") && --depth === 0) return j;
    else if (isPunct(T[j], ";")) return -1;
  }
  return -1;
}

/** The first token of the dotted name that ends at `i` (its parts glued to their dots). */
function nameStart(T: readonly Token[], i: number): number {
  while (isPunct(T[i - 1], ".") && T[i - 1].end === T[i].start && isName(T[i - 2]) && T[i - 2].end === T[i - 1].start) i -= 2;
  return i;
}

const partsOf = (T: readonly Token[], from: number, to: number): Token[] => T.slice(from, to + 1).filter((t) => !isPunct(t, "."));

/** The operand that ends right before the dot at `dot`; undefined when none does. */
export function operandBefore(T: readonly Token[], dot: number): Operand | undefined {
  const last = T[dot - 1];
  if (!last || last.end !== T[dot].start || last.open) return undefined;
  if (last.kind === "variable") return { from: dot - 1, kind: "variable", parts: [last] };
  if (isName(last)) {
    const from = nameStart(T, dot - 1);
    return isPunct(T[from - 1], ".") ? undefined : { from, kind: "name", parts: partsOf(T, from, dot - 1) };
  }
  if (!isPunct(last, ")")) return undefined;
  const open = opening(T, dot - 1);
  if (open < 0) return undefined;
  const callee = T[open - 1];
  if (isName(callee) && callee.end === T[open].start && !(callee.kind !== "qident" && GROUP_AFTER.has(callee.upper))) {
    if (callee.kind !== "qident" && NO_OPERAND.has(callee.upper)) return undefined;
    const from = nameStart(T, open - 1);
    return isPunct(T[from - 1], ".") ? undefined : { from, kind: "call", parts: partsOf(T, from, open - 1) };
  }
  if (open + 1 === dot - 1) return undefined; // `()`
  if (W(T[open + 1]) !== "SELECT" && W(T[open + 1]) !== "WITH") {
    for (let j = open + 1, depth = 0; j < dot - 1; j++) {
      const t = T[j];
      if (isPunct(t, "(")) depth++;
      else if (isPunct(t, ")")) depth--;
      else if (depth === 0 && (isPunct(t, ",") || (t.kind === "operator" && COMPARISONS.has(t.value)) || (isWord(T, j) && CONDITION_WORDS.has(t.upper)))) return undefined;
    }
  }
  return { from: open, kind: "group", parts: [] };
}

/** Walks back from `i`, out of every parenthesis that opens there, to the first token `visit` answers for. */
function outward<R>(T: readonly Token[], i: number, visit: (j: number, t: Token) => R | undefined): R | undefined {
  for (let j = i, n = 0; j >= 0 && n < LOOK_BACK; j--, n++) {
    if (isPunct(T[j], ")")) { j = opening(T, j); if (j < 0) return undefined; continue; }
    const r = visit(j, T[j]);
    if (r !== undefined) return r;
  }
  return undefined;
}

/** An aggregate may stand after the token at `i`: in a select list, HAVING or ORDER BY, and not inside another one or a window. */
function aggregateStands(T: readonly Token[], i: number): boolean {
  return outward(T, i, (j, t) => {
    if (isPunct(t, "(")) return AGGREGATES.has(W(T[j - 1])) || W(T[j - 1]) === "OVER" || W(T[j - 1]) === "FILTER" ? false : undefined;
    if (isPunct(t, ";")) return false;
    if (!isWord(T, j)) return undefined;
    switch (t.upper) {
      case "SELECT": case "HAVING": return true;
      case "BY": return W(T[j - 1]) === "ORDER" && ownOrderBy(T, j - 2);
      case "WHERE": case "ON": case "SET": case "VALUES": case "PREWHERE": case "QUALIFY": case "FROM": case "IF": case "WHILE": case "RETURN": return false;
      default: return undefined;
    }
  }) ?? false;
}

/** The ORDER BY after the token at `i` is a query's own, not a window's or an aggregate's (`OVER (ORDER BY …)`). */
function ownOrderBy(T: readonly Token[], i: number): boolean {
  return outward(T, i, (j, t) => (isPunct(t, "(") ? false : isWord(T, j) && (t.upper === "SELECT" || t.upper === "FROM") ? true : undefined)) ?? true;
}

/** A condition may stand after the token at `i` (`WHERE |`, `AND |`, `(|` there, a searched CASE's WHEN). */
function conditionStands(T: readonly Token[], i: number): boolean {
  while (isPunct(T[i], "(") && !(isName(T[i - 1]) && T[i - 1].end === T[i].start && !GROUP_AFTER.has(W(T[i - 1])))) i--;
  const w = isWord(T, i) ? W(T[i]) : "";
  switch (w) {
    case "WHERE": case "HAVING": case "PREWHERE": case "QUALIFY": case "ON": case "IF": case "WHILE": return true;
    case "WHEN":
      // `CASE x WHEN 1` compares x with a value.
      return outward(T, i - 1, (j, t) => (isPunct(t, "(") || isPunct(t, ";") ? false : isWord(T, j) && t.upper === "CASE" ? W(T[j + 1]) === "WHEN" : undefined)) ?? false;
    case "NOT": return conditionStands(T, i - 1);
    case "AND": case "OR": {
      let ands = w === "AND" ? 1 : 0;
      return outward(T, i - 1, (j, t) => {
        if (isPunct(t, ";")) return false;
        if (isPunct(t, "(")) return conditionStands(T, j);
        if (!isWord(T, j)) return undefined;
        switch (t.upper) {
          case "BETWEEN": return ands-- === 1 ? false : undefined; // this AND is the BETWEEN's
          case "AND": ands++; return undefined;
          case "OR": if (ands > 0) ands = -LOOK_BACK; return undefined;
          case "WHERE": case "HAVING": case "PREWHERE": case "QUALIFY": case "ON": case "WHEN": case "IF": case "WHILE": return conditionStands(T, j);
          case "SELECT": case "BY": case "SET": case "THEN": case "ELSE": case "RETURN": return false;
          default: return undefined;
        }
      }) ?? false;
    }
    default: return false;
  }
}

/** The operand after the token at `i` is a whole ORDER BY item so far. */
function orderItemStarts(T: readonly Token[], i: number): boolean {
  if (W(T[i]) !== "BY" && !isPunct(T[i], ",")) return false;
  return outward(T, i, (j, t) => {
    if (isPunct(t, "(") || isPunct(t, ";")) return false;
    if (!isWord(T, j)) return undefined;
    if (t.upper === "BY") return W(T[j - 1]) === "ORDER";
    return t.upper === "SELECT" || t.upper === "FROM" || t.upper === "SET" || t.upper === "VALUES" ? false : undefined;
  }) ?? false;
}

/** After a SET list's own comma a column is assigned to, not read (`SET a = 1, b|`); inside a call's arguments it is read. */
function assigned(T: readonly Token[], i: number): boolean {
  return isPunct(T[i], ",") && (outward(T, i - 1, (j, t) => (isPunct(t, "(") ? false : isWord(T, j) && t.upper === "SET" ? true : undefined)) ?? false);
}

/** Clauses that hold value expressions. */
const VALUE_CLAUSES = new Set(["select", "where", "on", "having", "groupBy", "orderBy", "set", "values"]);

/**
 * What the operand may become where it stands, given the token that follows the cursor (`next`, its index). `aliasOnly`:
 * the name is a select-list alias, which ORDER BY takes only by itself.
 */
export function usesOf(T: readonly Token[], o: Operand, next: number, clause: string, dialect: Dialect, aliasOnly = false): PostfixWord[] {
  const before = o.from - 1, after = T[next];
  const w = W(T[before]);
  const statement = o.kind === "variable" && (w === "IF" || w === "WHILE" || w === "RETURN" || (T[before]?.kind === "operator" && T[before].value === "="));
  if (!statement && (!VALUE_CLAUSES.has(clause) || !startsExpressionAfter(T as Token[], before, dialect) || assigned(T, before))) return [];
  // Glued or not, what follows must leave the rewritten operand whole: `Total.| (…)`, `Total.| + 1` are something else.
  if (after && (after.kind === "operator" || after.kind === "number" || after.kind === "string" || isPunct(after, "(") || isPunct(after, "."))) return [];
  const orders = orderItemStarts(T, before) && !(after && ["ASC", "DESC", "COLLATE"].includes(W(after)));
  if (aliasOnly) return orders ? ["desc"] : [];
  const out: PostfixWord[] = [];
  const aggregated = o.kind === "variable" || T.slice(o.from, next).some((t, i) => AGGREGATES.has(W(t)) && isPunct(T[o.from + i + 1], "("));
  if (!aggregated && aggregateStands(T, before)) out.push(...AGGREGATE_USES);
  if (conditionStands(T, before) && !(after && (isPunct(after, ",") || ["IS", "IN", "LIKE", "BETWEEN", "NOT"].includes(W(after))))) out.push(...CONDITION_USES);
  out.push("coalesce", "cast");
  if (orders) out.push("desc");
  return out;
}

/** An integer type CAST takes on each engine: the placeholder of `cast`. */
const CAST_TYPE: Record<Dialect, string> = {
  tsql: "int", pg: "integer", mySql: "SIGNED", oracle: "NUMBER", sqlite: "INTEGER", duckDb: "INTEGER", clickHouse: "Int64", cockroachDb: "INT8", cql: "int",
};

/** One postfix word's result as a Monaco snippet, the operand literal in it; keywords through `kw` (the user's case). */
export function postfixBody(word: PostfixWord, p: Postfix, dialect: Dialect, kw: (keyword: string) => string): string {
  const x = escapeSnippetText(p.operand), end = p.ended ? "" : ";";
  switch (word) {
    case "isnull": return `${x} ${kw("IS NULL")}`;
    case "notnull": return `${x} ${kw("IS NOT NULL")}`;
    case "in": return `${x} ${kw("IN")} (\${1})`;
    case "between": return `${x} ${kw("BETWEEN")} \${1:low} ${kw("AND")} \${2:high}`;
    case "like": return `${x} ${kw("LIKE")} '\${1:%}'`;
    case "cast": return `CAST(${x} ${kw("AS")} \${1:${CAST_TYPE[dialect]}})`;
    case "coalesce": return `COALESCE(${x}, \${1:0})`;
    case "desc": return `${x} ${kw("DESC")}`;
    case "select": return `${kw("SELECT")} \${1:*}\n${kw("FROM")} ${x}${end}`;
    case "countrows": return `${kw("SELECT")} COUNT(*)\n${kw("FROM")} ${x}${end}`;
    default: return `${word.toUpperCase()}(${x})`;
  }
}

/** What is typed for a word: a table's `count` counts its rows. */
export const postfixLabel = (word: PostfixWord): string => (word === "countrows" ? "count" : word);
