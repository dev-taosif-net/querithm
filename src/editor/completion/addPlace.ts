// Where a table can be added to the query the cursor is in (completion Phase 2 slice 4, columnFirst.ts): the end of its
// select list or of its FROM, what a join added there does to the rest of the query, and the names that must then say whose
// they are. Read on the lexer's tokens (CLAUDE.md §2); undefined wherever something is not certain, and nothing is offered.
import type { Dialect } from "../../ipc/contract";
import { nameKey } from "../../engines";
import { isWord, startsExpressionAfter } from "./expressionStart";
import { joinWords } from "./joins";
import { endsOperand } from "./joinSources";
import { W, isPunct } from "./scanner";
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
/** What makes the end of a list or of a FROM something this reader does not place anything after. */
const NOT_SURE = new Set(["INTO", "ARRAY", "PIVOT", "UNPIVOT", "MATCH_RECOGNIZE", "LATERAL", "MODEL", "VALUES", "VERSIONS", "PASTE", "COLUMNS", "SET", "PARTITION", "SUBPARTITION"]);
/** WITH before one of these ends the query; before `(`, TIES, ORDINALITY or OFFSET it belongs to what it follows. */
const AFTER_WITH_ENDS = new Set(["NO", "DATA", "READ", "CHECK", "CASCADED", "LOCAL", "ROLLUP", "CUBE", "TOTALS", "UR", "SCHEMABINDING"]);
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
const leadsOn = (T: readonly Token[], i: number): boolean => T[i]?.kind === "ident" && isWord(T, i) && LEADS_ON.has(T[i].upper) && W(T[i - 1]) !== "AS";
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
  if (w === "FOR") return next === "SYSTEM_TIME" ? "on" : W(before) === "INDEX" || W(before) === "KEY" ? undefined : "ends";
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
  }
  const indentAt = text.lastIndexOf("\n", T[select].start - 1) + 1;
  let indentTo = indentAt;
  while (text[indentTo] === " " || text[indentTo] === "\t") indentTo++;
  const breaks = (a: number, b: number) => text.slice(a, b).includes("\n");
  const broken = (next >= 0 && T[next].start < end && !isPunct(T[next], ")") && !isPunct(T[next], ";") && breaks(T[last].end, T[next].start)) || breaks(T[select].start, T[from < 0 ? last : from].start);
  return { kind: from < 0 ? "from" : "join", after: last, gap: broken ? `\n${text.slice(indentAt, indentTo)}` : " ", close: ")".repeat(depth), select, from, comma, end: stop, set };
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
  const read = (i: number, end: number): Side[] | undefined => {
    const out: Side[] = [];
    let start = i, right: "" | "nullable" | "gone" = "", waits = false;
    const operand = (to: number): boolean => {
      let at = start;
      while (W(T[at]) === "LATERAL" || W(T[at]) === "ONLY") at++;
      if (isPunct(T[at], "(") && !["SELECT", "WITH", "VALUES"].includes(W(T[at + 1]))) {
        let close = at;
        for (let d = 0; close < to; close++) if (isPunct(T[close], "(")) d++; else if (isPunct(T[close], ")") && --d === 0) break;
        const inner = read(at + 1, close);
        if (!inner) return false;
        for (const s of inner) out.push({ ...s, nullable: s.nullable || right === "nullable", gone: s.gone || right === "gone" });
      } else out.push({ from: start, to, nullable: right === "nullable", gone: right === "gone" });
      return true;
    };
    for (let k = i, d = 0; k < end; k++) {
      if (isPunct(T[k], "(")) d++;
      else if (isPunct(T[k], ")")) d--;
      else if (d === 0 && isWord(T, k)) {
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

const AGGREGATES = new Set(["SUM", "AVG", "MIN", "MAX", "EVERY", "MEDIAN", "MODE", "LIST", "FIRST", "LAST", "PRODUCT", "ENTROPY", "GROUPING", "BOOL_AND", "BOOL_OR", "FSUM", "SUMKAHAN", "GEOMEAN"]);
const AGGREGATE_STARTS = [
  "COUNT", "STDDEV", "STDEV", "VAR", "CORR", "COVAR", "REGR_", "GROUP_", "GROUPARRAY", "GROUPUNIQ", "GROUPBIT", "QUANTILE", "UNIQ", "ANY", "ARG", "TOPK", "PERCENTILE", "APPROX", "BIT_", "HISTOGRAM", "KURT", "SKEW",
  "FIRST_VALUE", "LAST_VALUE", "NTH_VALUE", "ARBITRARY",
];
/** ClickHouse `sumIf`, `minState`, DuckDB `min_by`. */
const COMBINED = ["SUM", "AVG", "MIN", "MAX"].flatMap((f) => ["IF", "STATE", "MERGE", "MAP", "ARRAY", "DISTINCT", "ORNULL", "ORDEFAULT", "FOREACH", "WEIGHTED", "_BY", "BY"].map((x) => f + x));
const isAggregate = (w: string): boolean => AGGREGATES.has(w) || w.includes("AGG") || AGGREGATE_STARTS.some((s) => w.startsWith(s)) || COMBINED.some((s) => w.startsWith(s));

/** The query counts its rows (GROUP BY, an aggregate, a window): a join that repeats them changes what it says. */
export function countsRows(T: readonly Token[], place: Place): boolean {
  let query = 0;
  for (let i = place.select + 1, depth = 0; i < place.end; i++) {
    if (isPunct(T[i], "(")) { depth++; if (!query && W(T[i + 1]) === "SELECT") query = depth; continue; }
    if (isPunct(T[i], ")")) { if (depth-- === query) query = 0; continue; }
    if (query || !isWord(T, i)) continue;
    const w = T[i].upper;
    if ((depth === 0 && w === "GROUP") || w === "OVER" || (isPunct(T[i + 1], "(") && isAggregate(w))) return true;
  }
  return false;
}

// ---- names without a table ----

/** A name a query writes without its table, which a table added to the query may have too. */
export interface BareName {
  /** Where it starts. */
  at: number;
  key: string;
  /** In a query inside this one, whose own tables may have it. */
  inner: boolean;
  /** In the ORDER BY, where a column the select list names comes first. */
  order: boolean;
}
export interface LevelNames {
  names: readonly BareName[];
  /** The select list's stars without a table (offsets). */
  stars: readonly number[];
  /** The names the select list gives its columns. */
  outputs: ReadonlySet<string>;
}

/** Words whose first argument is a part of a date, not a column. */
const DATE_PARTS = new Set(["YEAR", "QUARTER", "MONTH", "WEEK", "DAY", "HOUR", "MINUTE", "SECOND", "DATE", "TIME", "DOW", "DOY", "EPOCH", "WEEKDAY", "MILLISECOND", "MICROSECOND"]);
/** A name after one of these is no column: an alias, a window, a collation, a type, a table. */
const NO_COLUMN_AFTER = new Set(["AS", "OVER", "COLLATE", "ZONE", "FROM", "JOIN", "INTO", "UPDATE", "WINDOW", "APPLY", "TABLE", "INTERVAL"]);

/**
 * The names the query writes without a table, but the word typed: in its select list, its ON conditions and its other
 * clauses, and in the queries inside them. Undefined where a name's table cannot be told (`COLUMNS(…)`, a natural join).
 */
export function levelNames(T: readonly Token[], place: Place, word: number, dialect: Dialect): LevelNames | undefined {
  const names: BareName[] = [], stars: number[] = [], outputs = new Set<string>();
  const key = (t: Token) => nameKey(t.value, t.kind === "qident", dialect);
  let order = false, condition = place.from < 0;
  /** The depths of the queries inside this one the token is in. */
  const inner: number[] = [];
  for (let i = place.select + 1, depth = 0; i < place.end; i++) {
    const t = T[i], before = T[i - 1], next = T[i + 1];
    const list = place.from < 0 || i < place.from, inFrom = !list && i <= place.after;
    if (isPunct(t, "(")) {
      const query = ["SELECT", "WITH", "VALUES"].includes(W(next));
      // A table of its own, and a list of names that are already columns: none of them sees what is added.
      if (starList(T, i) && W(before) === "COLUMNS") return undefined;
      if ((inFrom && !condition && depth === 0) || starList(T, i) || (inFrom && W(before) === "USING")) {
        for (let d = 0; i < place.end; i++) if (isPunct(T[i], "(")) d++; else if (isPunct(T[i], ")") && --d === 0) break;
        continue;
      }
      depth++;
      if (query) inner.push(depth);
      continue;
    }
    if (isPunct(t, ")")) { if (inner[inner.length - 1] === depth) inner.pop(); depth--; continue; }
    if (depth === 0 && inFrom) {
      if (isPunct(t, ",")) condition = false;
      else if (isWord(T, i)) {
        if (t.upper === "NATURAL") return undefined;
        if (t.upper === "ON") { condition = true; continue; }
        if (t.upper === "JOIN" || t.upper === "APPLY" || t.upper === "STRAIGHT_JOIN" || t.upper === "USING") condition = false;
      }
    }
    if (depth === 0 && !list && !inFrom) {
      condition = true;
      if (isWord(T, i) && (t.upper === "RETURNING" || t.upper === "WITH" || (t.upper === "ON" && W(before) !== "DISTINCT"))) break; // of the statement around it
      if (isWord(T, i) && t.upper === "ORDER") { if (place.set) break; order = true; } else if (isWord(T, i) && ["LIMIT", "WINDOW", "GROUP", "HAVING"].includes(t.upper)) order = false;
    }
    if (isStar(t) && depth === 0 && list && !isPunct(before, ".")) {
      if (!endsOperand(before) || W(T[i - 2]) === "TOP" || (isPunct(before, ")") && (next === undefined || isPunct(next, ",") || W(next) === "FROM"))) stars.push(t.start);
      continue;
    }
    // A word the lexer keeps may be a column's name where an operand starts (`SELECT date, …`).
    const kept = t.kind === "keyword" && !closes(T, i - 1) && next?.kind !== "string";
    if ((!isName(t) && !kept) || i === word || isPunct(before, ".") || isPunct(next, ".") || isPunct(next, "(")) continue;
    const product = isStar(before) && endsOperand(T[i - 2]); // `price * quantity`
    if (W(before) === "AS" || (closes(T, i - 1) && !product) || (dialect === "tsql" && depth === 0 && list && next?.value === "=" && (isPunct(before, ",") || i === place.select + 1))) {
      if (depth === 0 && list) outputs.add(key(t)); // `total AS x`, `total x`, `x = total`
      continue;
    }
    if (inFrom && !condition && !inner.length) continue; // a table's name or alias
    if (NO_COLUMN_AFTER.has(W(before)) || before?.value === "::" || next?.value === "=>" || next?.value === ":=") continue;
    if (DATE_PARTS.has(t.upper) && isPunct(before, "(") && (isPunct(next, ",") || W(next) === "FROM")) continue;
    names.push({ at: t.start, key: key(t), inner: inner.length > 0, order: order && depth === 0 });
  }
  return { names, stars, outputs };
}
