// Whether a value expression (a column, a function, a literal) starts at the caret, read on the lexer's tokens
// (CLAUDE.md §2: never a regex over SQL). The completion list opens by itself on a typed space there (`WHERE |`,
// `AND |`, `ON |`, `ORDER BY |`, `SELECT a, |`), so the columns of the tables in scope show without Ctrl+Space (owner
// report 2026-12-14). After an operand (`WHERE ebi.Id |`, `FROM t o |`) an operator or a keyword comes next: no list.
// Safe for Enter only because such a list has no focused row (editors.ts `suggest.selectionMode: "never"`).
import type { Dialect } from "../../ipc/contract";
import { getStream, type Token } from "./lexer";
import { W, isPunct, lastStartingBefore } from "./scanner";

/**
 * Words after which an expression starts, in every dialect (a word another dialect lacks never appears there). THEN and
 * ELSE only inside a CASE expression (caseExpressionAt), ON and BETWEEN not where a keyword follows (below).
 */
const STARTS = new Set([
  "SELECT", "WHERE", "AND", "OR", "ON", "HAVING", "WHEN", "CASE", "BETWEEN",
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

/** Operators of one dialect after which an operand comes (each lexes as one operator token there). */
const DIALECT_OPERATORS: Partial<Record<Dialect, ReadonlySet<string>>> = {
  // `a && b` (AND), `SET @x := 1` / `SELECT @x := …` (assignment).
  mySql: new Set(["&&", ":="]),
  // `a ^= b` (not equal).
  oracle: new Set(["^="]),
  // `a !< b`, `a !> b`, and the compound assignments `SET @x += 1`.
  tsql: new Set(["!<", "!>", "+=", "-=", "*=", "/=", "%=", "&=", "|=", "^="]),
};

/** How far back caseExpressionAt and declareDefault read before they give up (tokens). */
const LOOK_BACK = 4096;

/**
 * Words that start a block or a statement list: a CASE right after one is a procedure's CASE statement (`BEGIN CASE
 * WHEN … THEN stmt;`), whose THEN / ELSE take statements, not an expression.
 */
const STATEMENT_BEFORE = new Set(["BEGIN", "LOOP", "REPEAT", "DO", "THEN", "ELSE", "DECLARE", "IS", "AS"]);

/**
 * Whether the THEN / ELSE at `i` belongs to a CASE expression: read back over the tokens to the CASE it closes, skipping
 * nested parentheses and CASE … END / BEGIN … END pairs. A `;`, an unmatched `(` or BEGIN, or the text's start first:
 * a statement-level IF … THEN / ELSE or MERGE's WHEN … THEN (a statement or UPDATE / INSERT follows). A CASE after `;`,
 * BEGIN or a statement-list THEN / ELSE is a procedure's CASE statement (statements follow too).
 */
function caseExpressionAt(T: Token[], i: number): boolean {
  let depth = 0; // CASE … END / BEGIN … END pairs closed after this point
  let parens = 0;
  for (let j = i - 1, n = 0; j >= 0 && n < LOOK_BACK; j--, n++) {
    const t = T[j];
    if (t.kind === "punct") {
      if (t.value === ")") parens++;
      else if (t.value === "(") { if (parens === 0) return false; parens--; }
      else if (t.value === ";" && parens === 0) return false;
      continue;
    }
    if (parens > 0 || (t.kind !== "keyword" && t.kind !== "ident")) continue;
    switch (t.upper) {
      case "END": {
        // END IF / END LOOP / END WHILE close no CASE; END CASE and a plain END do (a CASE's or a BEGIN's).
        const after = W(T[j + 1]);
        if (after !== "IF" && after !== "LOOP" && after !== "WHILE" && after !== "REPEAT" && after !== "FOR") depth++;
        break;
      }
      case "CASE":
        if (W(T[j - 1]) === "END") break; // the CASE of an END CASE, counted at its END
        if (depth > 0) { depth--; break; }
        return caseIsExpression(T, j);
      case "BEGIN":
        if (depth === 0) return false;
        depth--;
        break;
    }
  }
  return false;
}

/** Whether the CASE at `j` is an expression (a value goes there), not a procedure's CASE statement. */
function caseIsExpression(T: Token[], j: number): boolean {
  const before = T[j - 1];
  if (before === undefined || isPunct(before, ";")) return false;
  const w = W(before);
  if (!STATEMENT_BEFORE.has(w)) return true;
  // `ELSE CASE …` / `THEN CASE …` is an expression when that ELSE / THEN is one's own (a nested CASE expression).
  return (w === "THEN" || w === "ELSE") && caseExpressionAt(T, j - 1);
}

/**
 * Whether the `=` at `i` gives a T-SQL DECLARE its default (`DECLARE @x int = |`, `DECLARE @a int = 1, @x int = |`): a
 * literal goes there, and the list's top row was the variable itself. Read back at the parenthesis depth of the `=` to
 * DECLARE; a clause word, a `;` or an unmatched `(` first means another statement (`SET @x = |`, `UPDATE … SET a = |`).
 */
function declareDefault(T: Token[], i: number): boolean {
  let parens = 0;
  for (let j = i - 1, n = 0; j >= 0 && n < LOOK_BACK; j--, n++) {
    const t = T[j];
    if (t.kind === "punct") {
      if (t.value === ")") parens++;
      else if (t.value === "(") { if (parens === 0) return false; parens--; }
      else if (t.value === ";" && parens === 0) return false;
      continue;
    }
    if (parens > 0) continue;
    const w = W(t);
    if (w === "DECLARE") return true;
    if (DECLARE_STOP.has(w)) return false;
  }
  return false;
}

/** Words that end declareDefault's read: the `=` belongs to their statement, not to a DECLARE. */
const DECLARE_STOP = new Set([
  "SELECT", "SET", "UPDATE", "INSERT", "DELETE", "MERGE", "WHERE", "AND", "OR", "ON", "WHEN", "THEN", "ELSE", "IF", "WHILE",
  "RETURN", "VALUES", "FROM", "JOIN", "HAVING", "BEGIN", "END", "CASE", "EXEC", "EXECUTE", "PRINT", "OUTPUT",
]);

/**
 * Whether the ON at `i` ends a foreign key's REFERENCES (`REFERENCES u (b) ON |`, `REFERENCES s.u ON |`): DELETE or
 * UPDATE comes next, not a condition.
 */
function referencesOn(T: Token[], i: number): boolean {
  let j = i - 1;
  // PostgreSQL `REFERENCES u (b) MATCH FULL ON` (SIMPLE, PARTIAL).
  if (W(T[j - 1]) === "MATCH" && (W(T[j]) === "FULL" || W(T[j]) === "SIMPLE" || W(T[j]) === "PARTIAL")) j -= 2;
  if (isPunct(T[j], ")")) {
    let parens = 0;
    for (let n = 0; j >= 0 && n < LOOK_BACK; j--, n++) {
      if (isPunct(T[j], ")")) parens++;
      else if (isPunct(T[j], "(") && --parens === 0) break;
    }
    j--;
  }
  // The referenced table's name, dotted or not.
  if (T[j] === undefined || (T[j].kind !== "ident" && T[j].kind !== "keyword" && T[j].kind !== "qident")) return false;
  while (isPunct(T[j - 1], ".") && T[j - 2] !== undefined) j -= 2;
  return W(T[j - 1]) === "REFERENCES";
}

/** Token `i` stands in the parentheses of a PIVOT or an UNPIVOT, at their own level. */
function pivotHolds(T: Token[], i: number): boolean {
  let parens = 0;
  for (let j = i - 1, n = 0; j > 0 && n < LOOK_BACK; j--, n++) {
    if (isPunct(T[j], ")")) parens++;
    else if (isPunct(T[j], "(") && parens-- === 0) return W(T[j - 1]) === "PIVOT" || W(T[j - 1]) === "UNPIVOT";
  }
  return false;
}

/**
 * A keyword, or a word the dialect's lexer reads as a name (Oracle's reserved list has no BY, WHEN or THEN), unless it
 * is the last part of a dotted name (`o.Case`: a column).
 */
export function isWord(T: readonly Token[], i: number): boolean {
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
  return lineEndsAt(text, T, i + 1, offset) && startsExpressionAfter(T, i, dialect);
}

/** Whether a value expression starts after the token at `i`, whatever follows. */
export function startsExpressionAfter(T: Token[], i: number, dialect: Dialect): boolean {
  const prev = T[i];
  if (!prev) return false;
  if (prev.kind === "operator") {
    if (prev.value === "=" && dialect === "tsql" && declareDefault(T, i)) return false;
    return OPERATORS.has(prev.value) || !!DIALECT_OPERATORS[dialect]?.has(prev.value);
  }
  // `OVER (|`: PARTITION BY or ORDER BY comes next; PostgreSQL `ON CONFLICT (|`: the conflict target's column names.
  if (isPunct(prev, "(")) return W(T[i - 1]) !== "OVER" && W(T[i - 1]) !== "CONFLICT";
  if (isPunct(prev, ",")) return true;
  const w = W(prev);
  if (isWord(T, i)) {
    // CASE … THEN |, ELSE |: inside a CASE expression only.
    if (w === "THEN" || w === "ELSE") return caseExpressionAt(T, i);
    // `SELECT DISTINCT ON (`: the parenthesis comes next. A foreign key's `REFERENCES u (b) ON`: DELETE or UPDATE.
    if (w === "ON") return W(T[i - 1]) !== "DISTINCT" && !referencesOn(T, i);
    // `ROWS BETWEEN |` (a window frame): UNBOUNDED, CURRENT ROW or n PRECEDING comes next.
    if (w === "BETWEEN") return W(T[i - 1]) !== "ROWS" && W(T[i - 1]) !== "RANGE" && W(T[i - 1]) !== "GROUPS";
    if (STARTS.has(w)) return true;
    // ClickHouse ARRAY JOIN |: an array column.
    if (w === "JOIN") return dialect === "clickHouse" && W(T[i - 1]) === "ARRAY";
    // SELECT DISTINCT |, COUNT(DISTINCT |); not IS [NOT] DISTINCT FROM. SELECT ALL | too (not UNION ALL |).
    if (w === "DISTINCT" || w === "ALL") return W(T[i - 1]) === "SELECT" || isPunct(T[i - 1], "(");
    if (w === "BY") return BY_AFTER.has(W(T[i - 1]));
    if (w === "NOT") return NOT_AFTER.has(W(T[i - 1])) || isPunct(T[i - 1], "(");
    // PIVOT (SUM(x) FOR |: the column whose values become columns.
    if (w === "FOR") return pivotHolds(T, i);
    // Oracle START WITH: the condition after it.
    if (w === "WITH") return W(T[i - 1]) === "START";
    return false;
  }
  // T-SQL `SELECT TOP 10 |` / `TOP (10) |` / `TOP (@n) |`: the select list starts.
  if (prev.kind === "number") return W(T[i - 1]) === "TOP";
  if (isPunct(prev, ")")) {
    const n = T[i - 1];
    return isPunct(T[i - 2], "(") && (n?.kind === "number" || n?.kind === "variable") && W(T[i - 3]) === "TOP";
  }
  return false;
}
