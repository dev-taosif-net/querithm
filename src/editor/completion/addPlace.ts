// Where a table can be added to the query the cursor is in (completion Phase 2 slice 4, columnFirst.ts): the end of its
// select list or of its FROM, and what a join added there does to the rest of the query (its names: levelNames.ts). Read on
// the lexer's tokens (CLAUDE.md §2); undefined wherever something is not certain, and nothing is offered.
import type { Dialect } from "../../ipc/contract";
import { isWord, startsExpressionAfter } from "./expressionStart";
import { joinWords } from "./joins";
import { endsOperand } from "./joinSources";
import { nameKey } from "../../engines";
import { W, isPunct, lastStartingBefore } from "./scanner";
import type { Token } from "./lexer";

/** Where a table is added: right after the token at `after`, on a line of its own or not. */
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
  /** Where the query ends: the token after its last one (a UNION, the closing parenthesis, the statement's end). */
  end: number;
  /** A UNION, EXCEPT or INTERSECT joins it with another query, whose ORDER BY it is then. */
  set: boolean;
  /**
   * The statement is this query, with its WITH at most: nothing else reads its rows or its columns' names. A subquery, a
   * CTE, a branch of a UNION, a view's, an INSERT's or a CREATE TABLE's query is read by something, which may count them.
   */
  alone: boolean;
}

// ---- the end of a select list, of a FROM ----

/** Words that end a select list or a FROM wherever they stand. */
const ENDS = new Set(["FROM", "WHERE", "GROUP", "HAVING", "ORDER", "UNION", "EXCEPT", "INTERSECT", "MINUS", "LIMIT", "WINDOW", "QUALIFY", "PREWHERE", "OFFSET", "FETCH", "FOR", "OPTION"]);
/** Words that do after an operand or a table, and may be a column's or an alias's name elsewhere. */
const ENDS_AFTER = new Set(["CONNECT", "START", "SETTINGS", "FORMAT", "RETURNING"]);
const SETS = new Set(["UNION", "EXCEPT", "INTERSECT", "MINUS"]);
/** Words after a complete operand that go on with it. */
const EXPRESSION = new Set([
  "AS", "AND", "OR", "XOR", "NOT", "IS", "IN", "LIKE", "ILIKE", "BETWEEN", "COLLATE", "AT", "TIME", "ZONE", "OVER", "FILTER", "WITHIN", "DIV", "MOD", "RLIKE", "REGEXP", "SIMILAR", "TO", "ESCAPE",
  "ISNULL", "NOTNULL", "NULL", "GLOB", "MATCH", "PERCENT", "DISTINCT", "RESPECT", "NULLS", "TIES", "ANY", "ALL", "SOME", "TRUE", "FALSE", "UNKNOWN", "DESC", "ASC",
  "YEAR", "QUARTER", "MONTH", "WEEK", "DAY", "HOUR", "MINUTE", "SECOND", "VARYING", "PRECISION",
]);
/** Words that belong to a table reference or a join. */
const REFERENCE = new Set([
  "JOIN", "STRAIGHT_JOIN", "APPLY", "LEFT", "RIGHT", "FULL", "INNER", "OUTER", "CROSS", "NATURAL", "SEMI", "ANTI", "ASOF", "GLOBAL", "POSITIONAL", "HASH", "LOOP", "MERGE", "ON", "USING", "ONLY",
  "TABLESAMPLE", "SAMPLE", "SYSTEM", "BERNOULLI", "REPEATABLE", "SEED", "FINAL", "INDEX", "KEY", "USE", "FORCE", "IGNORE", "OF", "TIMESTAMP", "SCN", "ORDINALITY",
]);
export const isReferenceWord = (w: string): boolean => REFERENCE.has(w);
/** What makes the end of a list or of a FROM something this reader does not place anything after. */
const NOT_SURE = new Set(["INTO", "ARRAY", "PIVOT", "UNPIVOT", "MATCH_RECOGNIZE", "LATERAL", "MODEL", "VALUES", "VERSIONS", "PASTE", "COLUMNS", "SET", "PARTITION", "SUBPARTITION"]);
/** WITH before one of these ends the query; before `(`, TIES, ORDINALITY or OFFSET it belongs to what it follows. */
const AFTER_WITH_ENDS = new Set(["NO", "DATA", "READ", "CHECK", "CASCADED", "LOCAL", "ROLLUP", "CUBE", "TOTALS", "UR", "SCHEMABINDING"]);
/** What FOR begins after a query's last table or clause. */
const LOCKS_OR_SHAPES = new Set(["UPDATE", "SHARE", "NO", "KEY", "READ", "XML", "JSON", "BROWSE"]);
/** What takes a query's rows after its WITH. */
const WRITES = new Set(["INSERT", "INTO", "REPLACE", "CREATE", "UPDATE", "DELETE", "MERGE", "UPSERT"]);
/** Comments a server reads as code: MySQL's and MariaDB's versions, TiDB's own. */
const CODE_COMMENTS = ["/*!", "/*M!", "/*T!"];
/** The star's own lists (`* EXCLUDE (a)`, `COLUMNS(…)`): names of columns it has, nothing else. */
const STAR_LISTS = new Set(["EXCLUDE", "EXCEPT", "RENAME", "REPLACE"]);
const NO_ON = new Set(["CROSS", "NATURAL", "POSITIONAL"]);

const isStar = (t: Token | undefined): boolean => t?.kind === "operator" && t.value === "*";
/** Words some engine's lexer keeps that name a column all the same (Oracle `comment`, `level`; SQL Server `user`). */
const NAME_WORDS = new Set(["DATE", "TYPE", "LEVEL", "NUMBER", "COMMENT", "SIZE", "KEY", "PUBLIC", "USER", "CONFLICT", "SETTINGS", "FORMAT"]);
/** Words something must follow, which an engine's lexer may take for names (Oracle's `LEFT` and `JOIN`, PostgreSQL's `BY`). */
const LEADS_ON = new Set([
  "AS", "AND", "OR", "XOR", "NOT", "IS", "IN", "LIKE", "ILIKE", "BETWEEN", "COLLATE", "AT", "OVER", "FILTER", "WITHIN", "DIV", "MOD", "RLIKE", "REGEXP", "SIMILAR", "ESCAPE", "DISTINCT",
  "JOIN", "STRAIGHT_JOIN", "APPLY", "LEFT", "RIGHT", "FULL", "INNER", "OUTER", "CROSS", "NATURAL", "SEMI", "ANTI", "ASOF", "GLOBAL", "POSITIONAL", "HASH", "LOOP", "MERGE", "ON", "USING", "ONLY", "OF",
  "SELECT", "FROM", "WHERE", "HAVING", "BY", "WHEN", "THEN", "ELSE", "CASE", "QUALIFY", "PREWHERE",
]);
export const leadsOn = (T: readonly Token[], i: number): boolean => T[i]?.kind === "ident" && isWord(T, i) && LEADS_ON.has(T[i].upper) && W(T[i - 1]) !== "AS";
/** The token at `i` ends an operand, a table's reference or the star: the last one of a select list or of a FROM. */
function closes(T: readonly Token[], i: number): boolean {
  const t = T[i], before = T[i - 1];
  if (leadsOn(T, i)) return false;
  if (endsOperand(t) || isStar(t)) return true;
  return t?.kind === "keyword" && (isPunct(before, ".") || (NAME_WORDS.has(t.upper) && !endsOperand(before)));
}
const isName = (t: Token | undefined): boolean => t?.kind === "ident" || t?.kind === "qident";

/** The parenthesis that the one at `i` closes; -1 for none. */
function opening(T: readonly Token[], i: number): number {
  for (let depth = 0; i >= 0; i--) if (isPunct(T[i], ")")) depth++; else if (isPunct(T[i], "(") && --depth === 0) return i;
  return -1;
}
/** Whether the parenthesis at `i` opens a star's own list. */
const starList = (T: readonly Token[], i: number): boolean => W(T[i - 1]) === "COLUMNS" || (STAR_LISTS.has(W(T[i - 1])) && (isStar(T[i - 2]) || isPunct(T[i - 2], ")")));

/**
 * What the word at `i`, outside every parenthesis, is to the select list or FROM it stands in: part of it, its end, or
 * something not known there. `alias`: the token before it is an alias already.
 */
function part(text: string, T: readonly Token[], i: number, word: number, inFrom: boolean, cases: number, alias: boolean, dialect: Dialect): "on" | "ends" | undefined {
  const t = T[i], w = t.upper, before = T[i - 1], next = W(T[i + 1]);
  const after = i - 1 === word || closes(T, i - 1) || W(before) === "END";
  if (w === "FROM") return W(before) === "DISTINCT" ? "on" : "ends";
  // `FOR SYSTEM_TIME AS OF …` is of the table before it, `USE INDEX FOR JOIN (…)` of a hint.
  // `NEXT VALUE FOR a_sequence` is a value.
  if (w === "FOR") return next === "SYSTEM_TIME" ? "on" : LOCKS_OR_SHAPES.has(next) ? "ends" : undefined;
  if (w === "EXCEPT" && isPunct(T[i + 1], "(") && isStar(before)) return "on";
  if (w === "WITH") return isPunct(T[i + 1], "(") || next === "TIES" || next === "ORDINALITY" ? "on" : AFTER_WITH_ENDS.has(next) ? "ends" : undefined;
  if (w === "ON") return next === "DUPLICATE" || next === "CONFLICT" ? "ends" : inFrom || W(before) === "DISTINCT" ? "on" : undefined;
  if (w === "LOCK" && after) return next === "IN" ? "ends" : undefined;
  if (w === "AS" && next === "OF" && dialect === "cockroachDb") return "ends"; // AS OF SYSTEM TIME, after every join
  if (w === "CASE" || (cases > 0 && (w === "WHEN" || w === "THEN" || w === "ELSE" || w === "END"))) return "on";
  if (w === "END" || w === "ELSE") return "ends"; // a block's or an IF's
  if (ENDS.has(w)) return "ends";
  if (NOT_SURE.has(w) && (after || w !== "SET")) return undefined;
  if (after && ENDS_AFTER.has(w)) return "ends";
  if (EXPRESSION.has(w) || (inFrom && REFERENCE.has(w)) || (!inFrom && STAR_LISTS.has(w) && isStar(before))) return "on";
  if (!after) return "on"; // an operand's first word, a function, a table's name
  if (t.kind === "keyword" || alias) return undefined;
  // `orders SAMPLE (5) o`: the scanner knows no alias after such a clause.
  if (inFrom && isPunct(before, ")") && REFERENCE.has(W(T[opening(T, i - 1) - 1]))) return undefined;
  // SQL Server needs no `;`: a name on a line of its own is an alias, or the next statement (`sp_who`, `retry:`).
  return dialect === "tsql" && text.slice(before.end, t.start).includes("\n") ? undefined : "on";
}

/** Beside or between the tokens [first, behind) is a comment the server runs: no token of it was read. */
function hidesCode(text: string, T: readonly Token[], first: number, behind: number): boolean {
  for (let i = first; i <= behind; i++) {
    const between = text.slice(T[i - 1]?.end ?? 0, T[i]?.start ?? text.length);
    if (between.length > 3 && CODE_COMMENTS.some((c) => between.includes(c))) return true;
  }
  return false;
}

/**
 * Nothing that takes the rows of the statement stands before it: `RETURN SELECT …` of a function, `SUMMARIZE SELECT …`, a
 * view's AS. Only SQL Server's statements follow one another without a `;`, on a new line.
 */
function startsAlone(text: string, T: readonly Token[], first: number, dialect: Dialect): boolean {
  const t = T[first - 1];
  if (!t || isPunct(t, ";") || t.kind === "go" || (dialect === "oracle" && t.value === "/")) return true;
  return dialect === "tsql" && text.slice(t.end, T[first].start).includes("\n") && (W(t) === "BEGIN" || W(t) === "ELSE" || W(t) === "ON" || (closes(T, first - 1) && !["RETURN", "RETURNS", "AS", "FOR"].includes(W(t))));
}

/** Words that end a FROM at its own depth. */
const endsFrom = (T: readonly Token[], i: number): boolean => (ENDS.has(T[i].upper) && W(T[i + 1]) !== "SYSTEM_TIME") || T[i].upper === "SELECT";
/**
 * The tokens [from, to) read a table of this name (a name key): it stands where a FROM takes a table, also inside a
 * parenthesised join, at any depth. A column, an alias and a name with its schema are none.
 */
function reads(T: readonly Token[], from: number, to: number, key: string, dialect: Dialect): boolean {
  /** Per open parenthesis: in a FROM, and a table comes next there. */
  const levels = [{ inFrom: false, table: false }];
  for (let i = from; i < to; i++) {
    const t = T[i], level = levels[levels.length - 1];
    if (isPunct(t, "(")) { const joined = level.table && !["SELECT", "WITH", "VALUES"].includes(W(T[i + 1])); level.table = false; levels.push({ inFrom: joined, table: joined }); continue; }
    if (isPunct(t, ")")) { if (levels.length > 1) levels.pop(); continue; }
    if (isPunct(t, ",")) { level.table = level.inFrom; continue; }
    if (isWord(T, i)) {
      if (t.upper === "FROM" && W(T[i - 1]) !== "DISTINCT") { level.inFrom = level.table = true; continue; }
      if (endsFrom(T, i)) { level.inFrom = level.table = false; continue; }
      if (level.inFrom && (t.upper === "JOIN" || t.upper === "APPLY")) { level.table = true; continue; }
    }
    if (!level.table) continue;
    level.table = false;
    if (isName(t) && !isPunct(T[i + 1], ".") && nameKey(t.value, t.kind === "qident", dialect) === key) return true;
    while (isPunct(T[i + 1], ".")) i += 2; // `dbo.orders`, `db..orders`
  }
  return false;
}

/**
 * SQL Server: the query is in a recursive member of a CTE, at any depth of it, where no outer join may stand. The members
 * are what UNION and the like part; one that does not read the CTE (the first) takes an outer join.
 */
function inRecursion(T: readonly Token[], select: number, start: number, dialect: Dialect): boolean {
  for (let i = select - 1, depth = 0; i >= 0 && T[i].start >= start; i--) {
    if (isPunct(T[i], ")")) { depth++; continue; }
    if (!isPunct(T[i], "(") || depth-- > 0) continue;
    depth = 0;
    if (W(T[i - 1]) !== "AS") continue;
    const at = isPunct(T[i - 2], ")") ? opening(T, i - 2) - 1 : i - 2, name = T[at];
    if (!isName(name)) return true; // not read: nothing is offered
    let from = i + 1, to = from;
    for (let d = 0; to < T.length; to++) {
      if (isPunct(T[to], "(")) d++; else if (isPunct(T[to], ")")) { if (d-- === 0) break; } else if (d === 0 && isWord(T, to) && SETS.has(T[to].upper)) { if (to > select) break; from = to + 1; }
    }
    if (reads(T, from, to, nameKey(name.value, name.kind === "qident", dialect), dialect)) return true;
  }
  return false;
}

/**
 * The place for the query whose select list the token at `at` is the last of, before the word typed (`word`), in a statement
 * between the offsets `start` and `end`. Undefined where the cursor is in no select list, or the place is not certain.
 */
export function placeFor(text: string, T: readonly Token[], at: number, word: number, start: number, end: number, dialect: Dialect): Place | undefined {
  // Back to this query's SELECT, out of the calls and groups the word is in.
  let select = -1, past = false;
  for (let i = at, depth = 0, n = 0; i >= 0 && n < 4096; i--, n++) {
    const t = T[i];
    if (isPunct(t, ")")) depth++;
    else if (isPunct(t, "(")) {
      // `OVER (ORDER BY |`, `FILTER (WHERE |`, `EXTRACT(YEAR FROM |`: a clause of the call's own.
      if (depth > 0) depth--; else if (starList(T, i)) return undefined; else past = false;
    } else if (isPunct(t, ";") || t.kind === "go") return undefined;
    else if (depth === 0 && isWord(T, i)) {
      if (t.upper === "SELECT") { select = i; break; }
      if (ENDS.has(t.upper) || NOT_SURE.has(t.upper) || (ENDS_AFTER.has(t.upper) && closes(T, i - 1)) || (t.upper === "ON" && W(T[i - 1]) !== "DISTINCT")) past = true;
    }
  }
  if (select < 0 || past) return undefined;
  const first = lastStartingBefore(T as Token[], start) + 1;
  // Only SQL Server starts another statement without a `;`: elsewhere what follows is this one's, and was not read.
  // Oracle: a `/` alone on its line ends the statement, as in SQL*Plus.
  if (dialect === "oracle") for (let i = word + 1; i < T.length && T[i].start < end; i++) {
    if (T[i].kind === "operator" && T[i].value === "/" && text.slice(text.lastIndexOf("\n", T[i].start) + 1, T[i].start).trim() === "" && text.slice(T[i].end).split("\n", 1)[0].trim() === "") { end = T[i].start; break; }
  }
  let behind = lastStartingBefore(T as Token[], end) + 1;
  if (behind <= word) behind = word + 1;
  if (dialect === "mySql" && hidesCode(text, T, first, behind)) return undefined;
  if (dialect !== "tsql" && T[behind] && !isPunct(T[behind], ";") && !isPunct(T[behind - 1], ";") && T[behind].value !== "/") return undefined;
  // SQL Server: a schema-bound view takes no table without its schema.
  if (dialect === "tsql") for (let i = first; i < select; i++) if (W(T[i]) === "SCHEMABINDING") return undefined;
  // DuckDB's `FROM t SELECT a`: the FROM comes first.
  let set = false;
  for (let i = select - 1, depth = 0; i >= 0 && T[i].start >= start; i--) {
    if (isPunct(T[i], ")")) depth++;
    else if (isPunct(T[i], "(")) { if (depth-- === 0) break; } else if (depth === 0 && isWord(T, i)) {
      if (T[i].upper === "FROM") return undefined;
      if (SETS.has(T[i].upper) || T[i].upper === "ALL") { set = true; break; }
    }
  }
  // On to the end of the list, then of the FROM.
  let from = -1, comma = -1, last = select, open = 0, next = -1, depth = 0, cases = 0, alias = false, sampled = false;
  for (let i = select + 1; i < T.length; i++) {
    const t = T[i];
    if (t.start >= end && i !== word) { next = i; break; }
    let named = false;
    if (isPunct(t, "(")) depth++;
    else if (isPunct(t, ")")) { if (depth === 0) { next = i; break; } depth--; } else if (depth === 0 && (isPunct(t, ";") || t.kind === "go")) { next = i; break; } else if (depth === 0 && i !== word && isWord(T, i)) {
      const w = t.upper;
      if (w === "SELECT") return undefined;
      const is = part(text, T, i, word, from >= 0, cases, alias, dialect);
      if (!is || (sampled && w === "OFFSET")) return undefined;
      if (is === "ends") {
        if (w !== "FROM") { next = i; break; }
        if (from >= 0) return undefined;
        from = i; last = i; alias = false;
        continue;
      }
      if (w === "CASE") cases++; else if (w === "END") cases--;
      sampled ||= w === "SAMPLE";
      // `JOIN … ON …` and `JOIN … USING (…)` pair up; CROSS JOIN, NATURAL JOIN and APPLY take neither.
      if (from >= 0 && (w === "JOIN" || w === "STRAIGHT_JOIN") && !joinWords(T, i).some((x) => NO_ON.has(x))) open++;
      if (from >= 0 && (w === "ON" || w === "USING")) open--;
      named = isName(t) && !EXPRESSION.has(w) && !REFERENCE.has(w) && (i - 1 === word || closes(T, i - 1) || W(T[i - 1]) === "AS");
    } else if (depth === 0 && t.kind === "qident" && !isPunct(T[i - 1], ".")) {
      if (alias) return undefined;
      named = i - 1 === word || closes(T, i - 1) || W(T[i - 1]) === "AS";
      if (named && dialect === "tsql" && W(T[i - 1]) !== "AS" && text.slice(T[i - 1].end, t.start).includes("\n")) return undefined;
    } else if (depth === 0 && from >= 0 && isPunct(t, ",")) comma = i;
    alias = named || (alias && depth > 0);
    last = i;
  }
  // Calls and groups still open: closed right after the word, when it is the last thing written.
  if (depth > 0 && (last !== word || next >= 0)) return undefined;
  if (last <= select || last === from || open !== 0 || cases !== 0 || (last !== word && !closes(T, last))) return undefined;
  let stop = last + 1;
  for (let d = 0; stop < T.length && T[stop].start < end; stop++) {
    if (isPunct(T[stop], "(")) d++;
    else if (isPunct(T[stop], ")")) { if (d-- === 0) break; } else if (d === 0 && (isPunct(T[stop], ";") || T[stop].kind === "go")) break;
    else if (d === 0 && isWord(T, stop) && SETS.has(T[stop].upper)) { set = true; break; }
    // Its FROM stands behind something this reader took for the list's end.
    else if (from < 0 && d === 0 && isWord(T, stop) && T[stop].upper === "FROM" && W(T[stop - 1]) !== "DISTINCT") return undefined;
  }
  if (from >= 0 && dialect === "tsql" && inRecursion(T, select, start, dialect)) return undefined;
  let outer = 0, alone = !set && (first === select || W(T[first]) === "WITH") && startsAlone(text, T, first, dialect) && !isPunct(T[stop], ")");
  for (let i = first; i < select && alone; i++) {
    if (isPunct(T[i], "(")) outer++; else if (isPunct(T[i], ")")) outer--;
    else if (outer === 0 && WRITES.has(W(T[i]))) alone = false; // `WITH c AS (…) INSERT INTO t SELECT …`
  }
  alone &&= outer === 0;
  const indentAt = text.lastIndexOf("\n", T[select].start - 1) + 1;
  let indentTo = indentAt;
  while (text[indentTo] === " " || text[indentTo] === "\t") indentTo++;
  const breaks = (a: number, b: number) => text.slice(a, b).includes("\n");
  const broken = (next >= 0 && T[next].start < end && !isPunct(T[next], ")") && !isPunct(T[next], ";") && breaks(T[last].end, T[next].start)) || breaks(T[select].start, T[from < 0 ? last : from].start);
  return { kind: from < 0 ? "from" : "join", after: last, gap: broken ? `\n${text.slice(indentAt, indentTo)}` : " ", close: ")".repeat(depth), select, from, comma, end: stop, set, alone };
}

/** A value starts after the token at `at`, in a select list: also after a product's `*` and PostgreSQL's `DISTINCT ON (…)`. */
export function valueStarts(T: Token[], at: number, dialect: Dialect): boolean {
  if (startsExpressionAfter(T, at, dialect)) return true;
  const t = T[at], before = T[at - 1];
  if (W(t) === "TIES" && W(before) === "WITH") return true; // SQL Server `SELECT TOP (5) WITH TIES a`
  if (isStar(t)) return endsOperand(before);
  if (!isPunct(t, ")")) return false;
  const i = opening(T, at);
  return W(T[i - 1]) === "ON" && W(T[i - 2]) === "DISTINCT";
}

// ---- what the query's joins do to their tables ----

/** A table reference of the FROM (token indexes): whether its columns may be NULL for a row of the result, or are not there. */
interface Side { from: number; to: number; nullable: boolean; gone: boolean }

/**
 * The FROM's references after its last comma, each with whether a join may leave it out (the right of a LEFT JOIN, the left
 * of a later RIGHT JOIN, both sides of a FULL JOIN, what OUTER APPLY gives, a parenthesised join as one); a SEMI or ANTI
 * join's right table is gone. Undefined where the joins do not pair up with their conditions one after another.
 */
export function joinSides(T: readonly Token[], place: Place): readonly Side[] | undefined {
  // Each "(" with its ")": a level jumps over the ones inside it, and none of its tokens is read again for each level around.
  const ends = new Map<number, number>(), waiting: number[] = [];
  for (let i = place.from; i <= place.after; i++) if (isPunct(T[i], "(")) waiting.push(i); else if (isPunct(T[i], ")") && waiting.length) ends.set(waiting.pop()!, i);
  const read = (i: number, end: number): Side[] | undefined => {
    const out: Side[] = [];
    let start = i, right: "" | "nullable" | "gone" = "", waits = false;
    const operand = (to: number): boolean => {
      let at = start;
      while (W(T[at]) === "LATERAL" || W(T[at]) === "ONLY") at++;
      if (isPunct(T[at], "(") && !["SELECT", "WITH", "VALUES"].includes(W(T[at + 1]))) {
        const inner = read(at + 1, Math.min(ends.get(at) ?? to, to));
        if (!inner) return false;
        for (const s of inner) { s.nullable ||= right === "nullable"; s.gone ||= right === "gone"; out.push(s); }
      } else out.push({ from: start, to, nullable: right === "nullable", gone: right === "gone" });
      return true;
    };
    for (let k = i; k < end; k++) {
      if (isPunct(T[k], "(")) k = ends.get(k) ?? end;
      else if (isWord(T, k)) {
        const w = T[k].upper;
        if (w === "ON" || w === "USING") { if (!waits) return undefined; waits = false; }
        if (w !== "JOIN" && w !== "APPLY" && w !== "STRAIGHT_JOIN") continue;
        if (waits) return undefined;
        const words = joinWords(T, k);
        if (!operand(k - words.length + 1)) return undefined;
        const hides = words.includes("SEMI") || words.includes("ANTI");
        if (words.includes("RIGHT") || words.includes("FULL")) {
          if (hides) return undefined;
          for (const s of out) s.nullable = true;
        }
        right = hides ? "gone" : words.includes("LEFT") || words.includes("FULL") || (w === "APPLY" && words.includes("OUTER")) ? "nullable" : "";
        waits = w !== "APPLY" && !words.some((x) => NO_ON.has(x));
        start = k + 1;
      }
    }
    return waits || !operand(end) ? undefined : out;
  };
  return read((place.comma >= 0 ? place.comma : place.from) + 1, place.after + 1);
}

// ---- rows that are counted ----

/**
 * Functions that give one value for one row, on whatever engine has them, and types, which are written like calls
 * (`CONVERT(varchar(10), x)`). Any other name may be an aggregate: each engine has its own (SQLite's `total`), and a user
 * may write one.
 */
const OF_ONE_ROW = new Set([
  "UPPER", "LOWER", "TRIM", "LTRIM", "RTRIM", "LENGTH", "LEN", "CHAR_LENGTH", "SUBSTRING", "SUBSTR", "REPLACE", "CONCAT", "CONCAT_WS", "LEFT", "RIGHT", "REVERSE", "LPAD", "RPAD", "COALESCE", "NULLIF", "IFNULL", "ISNULL", "NVL", "NVL2", "DECODE", "IF", "IIF", "GREATEST", "LEAST",
  "CAST", "TRY_CAST", "CONVERT", "TRY_CONVERT", "FORMAT", "TO_CHAR", "TO_DATE", "TO_NUMBER", "ABS", "ROUND", "FLOOR", "CEIL", "CEILING", "TRUNC", "TRUNCATE", "POWER", "SQRT", "SIGN", "MOD",
  "DATE", "YEAR", "MONTH", "DAY", "HOUR", "MINUTE", "SECOND", "EXTRACT", "DATEPART", "DATENAME", "DATEADD", "DATEDIFF", "DATE_TRUNC", "DATE_PART", "DATE_FORMAT", "STRFTIME", "NOW", "GETDATE",
  // Texts.
  "CHARINDEX", "PATINDEX", "STUFF", "REPLICATE", "REPEAT", "SPACE", "QUOTENAME", "TRANSLATE", "INITCAP", "INSTR", "LOCATE", "STRPOS", "POSITION", "SPLIT_PART", "SUBSTRING_INDEX", "BTRIM", "ASCII", "UNICODE", "CHR", "LCASE", "UCASE", "MID", "FIELD", "FIND_IN_SET", "HEX", "UNHEX", "TO_HEX", "MD5", "DATALENGTH", "OCTET_LENGTH", "CHARACTER_LENGTH", "PRINTF", "TYPEOF",
  "REGEXP_REPLACE", "REGEXP_SUBSTR", "REGEXP_LIKE", "REGEXP_INSTR", "JSON_VALUE", "JSON_EXTRACT", "JSON_UNQUOTE", "ISJSON", "ISNUMERIC", "ISDATE", "CHOOSE", "TRY_PARSE", "PARSE",
  // Numbers.
  "EXP", "LN", "LOG", "LOG10", "LOG2", "SQUARE", "PI", "SIN", "COS", "TAN", "ASIN", "ACOS", "ATAN", "ATAN2", "DEGREES", "RADIANS",
  // Dates.
  "EOMONTH", "LAST_DAY", "DATEFROMPARTS", "DATETRUNC", "DATEDIFF_BIG", "DATE_DIFF", "DATE_ADD", "DATE_SUB", "AGE", "TO_TIMESTAMP", "MAKE_DATE", "ADD_MONTHS", "MONTHS_BETWEEN", "NEXT_DAY", "TIMESTAMPDIFF", "TIMESTAMPADD", "STR_TO_DATE", "UNIX_TIMESTAMP", "FROM_UNIXTIME", "QUARTER", "WEEK", "WEEKDAY",
  "DAYOFWEEK", "DAYOFMONTH", "DAYOFYEAR", "DAYNAME", "MONTHNAME", "CURDATE", "CURTIME", "DATETIME", "JULIANDAY", "SYSDATETIME", "GETUTCDATE", "SYSUTCDATETIME", "SWITCHOFFSET",
  // ClickHouse.
  "TODATE", "TODATETIME", "TOSTRING", "TOINT32", "TOINT64", "TOFLOAT64", "TOYEAR", "TOMONTH", "TODAYOFMONTH", "TODAYOFWEEK", "TOSTARTOFDAY", "TOSTARTOFMONTH", "TOSTARTOFYEAR", "TOYYYYMM", "FORMATDATETIME", "MULTIIF", "LENGTHUTF8", "LOWERUTF8", "UPPERUTF8",
  // Types.
  "VARCHAR", "NVARCHAR", "VARCHAR2", "NVARCHAR2", "CHAR", "NCHAR", "CHARACTER", "VARYING", "DECIMAL", "DEC", "NUMERIC", "NUMBER", "FLOAT", "TIME", "TIMESTAMP", "DATETIME2", "DATETIMEOFFSET", "BINARY", "VARBINARY", "FIXEDSTRING", "NULLABLE",
]);
/** Words a parenthesis follows that are no function. */
const opensGroup = (w: string): boolean => LEADS_ON.has(w) || EXPRESSION.has(w) || REFERENCE.has(w) || ENDS.has(w) || w === "EXISTS" || w === "WITH" || w === "BY";
const PAGES = new Set(["TOP", "LIMIT", "OFFSET", "FETCH", "ROWNUM", "SAMPLE"]);

/**
 * Something may count the query's rows, so that a join which repeats them changes what is said: a clause after its FROM other
 * than WHERE, ORDER BY and SQL Server's OPTION (GROUP BY, LIMIT, CONNECT BY, …), a function that is not known to look at one
 * row, a window, the first few rows, a variable that is set; and whatever reads this query.
 */
export function countsRows(T: readonly Token[], place: Place, _dialect: Dialect): boolean {
  if (!place.alone) return true;
  // What stands right behind the FROM, and then each word that ends what is before it.
  const clause = (i: number) => ["WHERE", "ORDER", "OPTION"].includes(W(T[i]));
  if (place.kind === "join" && place.after + 1 < place.end && !clause(place.after + 1)) return true;
  let query = 0;
  for (let i = place.select + 1, depth = 0; i < place.end; i++) {
    const t = T[i], next = T[i + 1];
    if (isPunct(t, "(")) { depth++; if (!query && W(next) === "SELECT") query = depth; continue; }
    if (isPunct(t, ")")) { if (depth-- === query) query = 0; continue; }
    if (query) continue;
    if (t.kind === "operator" && (t.value === ":=" || (t.value.endsWith("=") && (T[i - 1]?.kind === "variable" || T[i - 1]?.kind === "param") && i < place.from))) return true;
    const called = isPunct(next, "(");
    if (t.kind === "qident" && called) return true;
    if (!isWord(T, i)) { if (called && isPunct(T[i - 1], ".")) return true; continue; }
    const w = t.upper;
    if (depth === 0 && i > place.after && !clause(i) && closes(T, i - 1) && (ENDS.has(w) || ENDS_AFTER.has(w) || w === "WITH")) return true;
    if (w === "OVER" || (depth === 0 && (w === "GROUP" || (PAGES.has(w) && !isPunct(next, ",") && W(T[i - 1]) !== "AS")))) return true;
    if (called && !OF_ONE_ROW.has(w) && !opensGroup(w) && W(T[i - 1]) !== "AS" && T[i - 1]?.value !== "::") return true;
  }
  return false;
}
