// Whether a value expression (a column, a function, a literal) starts at the caret, read on the lexer's tokens
// (CLAUDE.md §2: never a regex over SQL). The completion list opens by itself on a typed space there (`WHERE |`,
// `AND |`, `ON |`, `ORDER BY |`, `SELECT a, |`), so the columns of the tables in scope show without Ctrl+Space (owner
// report 2026-12-14). After an operand (`WHERE ebi.Id |`, `FROM t o |`) an operator or a keyword comes next: no list.
// Safe for Enter only because such a list has no focused row (editors.ts `suggest.selectionMode: "never"`).
import type { Dialect } from "../../ipc/contract";
import { getStream, type Token } from "./lexer";
import { W, isPunct, lastStartingBefore } from "./scanner";

/** Words after which an expression starts, in every dialect (a word another dialect lacks never appears there). */
const STARTS = new Set([
  "SELECT", "WHERE", "AND", "OR", "ON", "HAVING", "WHEN", "THEN", "ELSE", "CASE", "BETWEEN",
  // ClickHouse PREWHERE; DuckDB / ClickHouse QUALIFY.
  "PREWHERE", "QUALIFY",
]);

/** `BY` starts an expression after these (ORDER BY, GROUP BY, PARTITION BY, Oracle CONNECT BY). */
const BY_AFTER = new Set(["ORDER", "GROUP", "PARTITION", "CONNECT"]);

/** Words before NOT that leave NOT starting an expression (`WHERE NOT |`); after an operand NOT leads IN / LIKE / NULL. */
const NOT_AFTER = new Set(["WHERE", "AND", "OR", "ON", "HAVING", "WHEN", "THEN", "ELSE", "NOT", "PREWHERE", "QUALIFY"]);

/**
 * Operators after which an operand comes. Not `*`: `SELECT * |` is followed by FROM, and the lexer cannot tell the
 * star from a product there.
 */
const OPERATORS = new Set(["=", "==", "<>", "!=", "<", ">", "<=", ">=", "<=>", "+", "-", "/", "%", "||"]);

/**
 * A keyword, or a word the dialect's lexer reads as a name (Oracle's reserved list has no BY, WHEN or THEN), unless it
 * is the last part of a dotted name (`o.Case`: a column).
 */
function isWord(T: Token[], i: number): boolean {
  const t = T[i];
  if (t === undefined || (t.kind !== "keyword" && t.kind !== "ident")) return false;
  const before = T[i - 1];
  return !(before && before.end === t.start && (isPunct(before, ".") || (before.kind === "operator" && before.value === ".")));
}

/**
 * The caret is where the line's text ends: nothing but whitespace, comments or a closing `)` `,` `;` before the next
 * line. A space typed in the middle of a line (`SELECT a, |b`) opens no list: its replace range would cover the next
 * word, and Tab would replace it (review 2026-12-14).
 */
function lineEndsAt(text: string, T: Token[], next: number, offset: number): boolean {
  const t = T[next];
  if (t === undefined) return true;
  if (text.slice(offset, t.start).includes("\n")) return true;
  return isPunct(t, ")") || isPunct(t, ",") || isPunct(t, ";");
}

/**
 * Whether an expression starts at `offset` in `text` (the caret after a typed space, nothing typed yet, at the end of
 * the line's text). `text` is the text the tokens are read from: the document, or a PostgreSQL `$$` body's own text with
 * `offset` inside it.
 */
export function expressionStartsAt(text: string, offset: number, dialect: Dialect): boolean {
  const T = getStream(text, dialect).code;
  const i = lastStartingBefore(T, offset);
  const prev = T[i];
  if (!prev || prev.end > offset) return false;
  if (!lineEndsAt(text, T, i + 1, offset)) return false;
  if (prev.kind === "operator") return OPERATORS.has(prev.value);
  if (isPunct(prev, "(") || isPunct(prev, ",")) return true;
  const w = W(prev);
  if (isWord(T, i)) {
    if (STARTS.has(w)) return true;
    // SELECT DISTINCT |, COUNT(DISTINCT |); not IS [NOT] DISTINCT FROM.
    if (w === "DISTINCT") return W(T[i - 1]) === "SELECT" || isPunct(T[i - 1], "(");
    if (w === "BY") return BY_AFTER.has(W(T[i - 1]));
    if (w === "NOT") return NOT_AFTER.has(W(T[i - 1])) || isPunct(T[i - 1], "(");
    // Oracle START WITH: the condition after it.
    if (w === "WITH") return W(T[i - 1]) === "START";
    return false;
  }
  // T-SQL `SELECT TOP 10 |` / `TOP (10) |`: the select list starts.
  if (prev.kind === "number") return W(T[i - 1]) === "TOP";
  if (isPunct(prev, ")")) return isPunct(T[i - 2], "(") && T[i - 1]?.kind === "number" && W(T[i - 3]) === "TOP";
  return false;
}
