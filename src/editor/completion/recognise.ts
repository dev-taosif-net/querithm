// Reads a query from its start up to the word being typed and says what the grammar has there, or nothing at all: one
// token it does not know ends the reading. follow.ts reads the same tokens backwards and guesses well; only where this
// reader knows every token too may a list leave an item out (hiding a valid word is worse than showing a useless one,
// review 2026-12-16). It covers the common shape of SELECT, INSERT … SELECT, UPDATE and DELETE on purpose, not a dialect.
import type { Dialect } from "../../ipc/contract";
import type { Token } from "./lexer";
import { bareValues, builtinFunctions, clauseKeywords, dataTypes, queryTailKeywords, reservedWords, statementStartKeywords } from "./keywords";
import { DIALECT_LIST } from "../../engines";
import { highlightedWords } from "../languages";
import { BUILTIN_WORDS } from "./builtinWords";
import { namesWithArguments } from "./typeFamily";
import * as slots from "./wordLists";

export interface Reading {
  /** `after`: a value, a name or a table is complete; `value`: one starts; `words`: a compound keyword is half written. */
  state: "after" | "value" | "words";
  /**
   * Unqualified names read as columns that nothing after them shows to be one. Any of them may be a word this reader has never heard of (`SELECT SQL_NO_CACHE |`),
   * so the reading holds only when each is a column in scope (complete.ts knows the schema).
   */
  names: readonly string[];
}

const set = (s: string): ReadonlySet<string> => new Set(s.trim().split(/\s+/));

/** Words that mean something somewhere in a query and that some engine lets a column be called. Read as a name: not known. */
const CONTEXTUAL = set(`ANTI APPLY ARRAY ASOF AT BEGIN BLOCK BULK CALL CLUSTER COLLATE CONFLICT CONNECT CONNECT_BY_ROOT CUBE CURRENT CURSOR DATA DISTINCTROW DIV DO
  DUPLICATE ESCAPE EXCEPT EXCLUDE EXEC EXECUTE FETCH FILL FILTER FINAL FIRST FOLLOWING FORCE FORMAT GLOB GLOBAL GROUPING GROUPS HIGH_PRIORITY IGNORE INDEXED INTERSECT
  INTERVAL KEEP LAST LATERAL LEVEL LIMIT LOCK LOOP MATCH MATCHED MATERIALIZED MEMBER MERGE MINUS MOD MODEL NATURAL NEXT NOTHING NOTNULL ISNULL NOWAIT NULLS OF OFFSET
  ONLY OPTION ORDINALITY OUTPUT OVER OVERLAPS PARTITION PATH PERCENT PERIOD PIVOT POSITIONAL PRECEDING PREWHERE PRIOR QUALIFY RANGE RECURSIVE REGEXP REPLACE RESPECT
  RETURNING RLIKE ROLLUP ROW ROWNUM ROWS SAMPLE SCN SEMI SEPARATOR SETTINGS SIBLINGS SIMILAR SKIP SQL_BIG_RESULT SQL_BUFFER_RESULT SQL_CACHE SQL_CALC_FOUND_ROWS
  SQL_NO_CACHE SQL_SMALL_RESULT START STRAIGHT_JOIN SYSTEM TABLESAMPLE TIES TIME TIMESTAMP TOTALS TRY_CAST TTL UNBOUNDED UNIQUE UNPIVOT UPSERT USE USING VALUES VERSIONS
  WINDOW WITHIN ZONE DATE`);

const known: { sql?: ReadonlySet<string>; cql?: ReadonlySet<string> } = {};
/**
 * Every reserved word of every SQL engine and the contextual ones: none is taken for a plain name. CQL is another
 * language: only its own statements count its words too (TOKEN, BATCH and ENTRIES are ordinary table names in SQL).
 */
const grammarWords = (dialect: Dialect): ReadonlySet<string> => {
  const cql = dialect === "cql";
  return (known[cql ? "cql" : "sql"] ??= new Set([...CONTEXTUAL, ...DIALECT_LIST.filter((d) => cql || d !== "cql").flatMap((d) => [...reservedWords(d)])]));
};

const WORDS: Partial<Record<Dialect, string[]>> = {};
/** The labels of every list of wordLists.ts: one for all engines, or the engine's own of a list per engine. */
function slotWords(dialect: Dialect): string[] {
  const labels = (v: unknown): string[] => (Array.isArray(v) ? v.map((w: string | { label: string }) => (typeof w === "string" ? w : w.label)) : v instanceof Set ? [...v as Set<string>] : []);
  return Object.values(slots).flatMap((v: unknown) => (v && typeof v === "object" && dialect in v ? labels((v as Record<string, unknown>)[dialect]) : labels(v)));
}
/**
 * `word` starts a word of the language: a keyword of any SQL engine (and of CQL in a CQL text), or a function or a type of
 * this one, from every list the product has: tier 1's keywords and the words of its slots (hints, options, units:
 * wordLists.ts), the highlighter's and the sidecar's built-ins (builtinWords.ts, generated).
 */
export function startsWord(word: string, dialect: Dialect): boolean {
  const sorted = (WORDS[dialect] ??= [...new Set([
    ...grammarWords(dialect), ...builtinFunctions(dialect), ...bareValues(dialect), ...dataTypes(dialect).map((t) => t.name), ...statementStartKeywords(dialect), ...queryTailKeywords(dialect),
    ...["select", "where", "on", "groupBy", "having", "orderBy", "set"].flatMap((c) => clauseKeywords(c, dialect)),
    ...slotWords(dialect), ...namesWithArguments(), ...highlightedWords(dialect), BUILTIN_WORDS[dialect === "cockroachDb" ? "pg" : dialect],
  ].flatMap((w) => w.toUpperCase().split(/[^\p{L}\p{N}_]+/u)).filter(Boolean))].sort());
  const key = word.toUpperCase();
  let lo = 0, hi = sorted.length;
  while (lo < hi) { const mid = (lo + hi) >> 1; if (sorted[mid] < key) lo = mid + 1; else hi = mid; }
  return lo < sorted.length && sorted[lo].startsWith(key);
}

/** `word` is a built-in function's whole name, as the sidecar knows them: tier 1 lists the common ones only. */
export const isBuiltin = (word: string, dialect: Dialect): boolean => ` ${BUILTIN_WORDS[dialect === "cockroachDb" ? "pg" : dialect]} `.includes(` ${word.toLowerCase()} `);

const LITERALS = set("NULL TRUE FALSE");
/** Types written as one word, after `::`. */
const ONE_WORD_TYPES = set("INT INTEGER BIGINT SMALLINT TEXT NUMERIC DECIMAL BOOLEAN BOOL UUID JSON JSONB REAL VARCHAR INT4 INT8 FLOAT4 FLOAT8 STRING");
/** Functions an engine reserves the name of. */
const RESERVED_CALLS = set("LEFT RIGHT COALESCE NULLIF CONVERT COUNT SUM MIN MAX AVG UPPER LOWER ABS ROUND REPLACE GREATEST LEAST IF");
const SET_OPERATORS = set("UNION INTERSECT EXCEPT MINUS");
const JOIN_WORDS = set("JOIN INNER LEFT RIGHT FULL CROSS OUTER APPLY");
/** The clauses in the order a query has them. */
const RANK: Readonly<Record<string, number>> = { FROM: 1, WHERE: 2, GROUP: 3, HAVING: 4, ORDER: 6 };

/** Tokens read at most: a longer statement is not known. */
const LIMIT = 4096;

/** Reads `T[from..k]`, the tokens of one query level whose parentheses are all closed. */
export function recognise(T: readonly Token[], from: number, k: number, dialect: Dialect): Reading | undefined {
  if (k - from > LIMIT) return undefined;
  const strange = grammarWords(dialect);
  const names: string[] = [];
  let i = from;

  const sign = (j: number, v: string): boolean => j <= k && (T[j].kind === "punct" || T[j].kind === "operator") && T[j].value === v;
  const word = (j: number): string => (j <= k && (T[j].kind === "ident" || T[j].kind === "keyword") ? T[j].upper : "");
  const name = (j: number): boolean => j <= k && (T[j].kind === "qident" || (T[j].kind === "ident" && !strange.has(T[j].upper)));
  /** Past the parentheses that open at `j`; -1 when they do not. */
  const group = (j: number): number => {
    if (!sign(j, "(")) return -1;
    for (let x = j, depth = 0; x <= k; x++) {
      if (sign(x, "(")) depth++;
      else if (sign(x, ")") && --depth === 0) return x + 1;
    }
    return -1;
  };
  /** Past `a.b.c` at `j`; -1 without a name there. */
  const chain = (j: number): number => {
    if (!name(j)) return -1;
    j++;
    while (sign(j, ".") && j + 1 <= k && (T[j + 1].kind === "ident" || T[j + 1].kind === "qident" || T[j + 1].kind === "keyword")) j += 2;
    return j;
  };
  const read = (state: Reading["state"]): Reading => ({ state, names });

  // WITH a AS (…), b (x) AS (…)
  if (word(i) === "WITH") {
    i++;
    if (word(i) === "RECURSIVE") i++;
    for (;;) {
      if (!name(i)) return undefined;
      i++;
      if (sign(i, "(")) { i = group(i); if (i < 0) return undefined; }
      if (word(i) !== "AS") return undefined;
      i = group(i + 1);
      if (i < 0) return undefined;
      if (!sign(i, ",")) break;
      i++;
    }
  }

  let clause: string;
  let expectTable = false;
  switch (word(i)) {
    case "SELECT": clause = "SELECT"; i++; break;
    case "INSERT": {
      if (word(i + 1) !== "INTO") return undefined;
      i = chain(i + 2);
      if (i < 0) return undefined;
      if (sign(i, "(")) { i = group(i); if (i < 0) return undefined; }
      if (word(i) !== "SELECT") return undefined;
      clause = "SELECT"; i++;
      break;
    }
    case "DELETE": if (word(i + 1) !== "FROM") return undefined; clause = "FROM"; i += 2; expectTable = true; break;
    case "UPDATE": {
      i = chain(i + 1);
      if (i < 0) return undefined;
      if (name(i)) i++;
      if (i > k) return read("after");
      if (word(i) !== "SET") return undefined;
      clause = "SET"; i++;
      if (i > k) return undefined;
      break;
    }
    default: return undefined;
  }

  /** The words of the open CASEs: what came last in each. */
  const cases: string[] = [];
  let listStart = clause === "SELECT", named = false, joins = 0;
  let state: "value" | "after" = "value";

  for (;;) {
    if (expectTable) {
      if (i > k) return undefined;
      if (sign(i, "(")) { i = group(i); if (i < 0) return undefined; }
      else {
        i = chain(i);
        if (i < 0) return undefined;
        if (sign(i, "(")) { i = group(i); if (i < 0) return undefined; }
      }
      if (word(i) === "AS") { if (!name(i + 1)) return undefined; i += 2; } else if (name(i)) i++;
      expectTable = false;
      state = "after";
      continue;
    }
    if (state === "value") {
      if (listStart) {
        listStart = false;
        if (word(i) === "DISTINCT" || word(i) === "ALL") {
          i++;
          if (word(i) === "ON") { i = group(i + 1); if (i < 0) return undefined; }
        }
        if (word(i) === "TOP" && dialect === "tsql") {
          i++;
          if (i <= k && (T[i].kind === "number" || T[i].kind === "variable")) i++;
          else { i = group(i); if (i < 0) return undefined; }
          if (word(i) === "PERCENT") i++;
          if (word(i) === "WITH") { if (word(i + 1) !== "TIES") return undefined; i += 2; }
        }
        if (i <= k && sign(i, "*")) { i++; state = "after"; named = true; continue; }
      }
      if (i > k) return read("value");
      const t = T[i], w = word(i);
      if (t.kind === "operator" && (t.value === "-" || t.value === "+")) { i++; continue; }
      if (t.kind === "number" || t.kind === "string" || t.kind === "variable" || t.kind === "param" || LITERALS.has(w)) { i++; state = "after"; continue; }
      if (sign(i, "(")) { i = group(i); if (i < 0) return undefined; state = "after"; continue; }
      if (w === "NOT") { i++; continue; }
      if (w === "CASE") {
        i++;
        if (word(i) === "WHEN") { cases.push("WHEN"); i++; } else cases.push("CASE");
        continue;
      }
      if (w === "EXISTS" || w === "ANY" || w === "ALL" || w === "SOME" || ((w === "CAST" || RESERVED_CALLS.has(w)) && sign(i + 1, "("))) {
        i = group(i + 1);
        if (i < 0) return undefined;
        state = "after";
        continue;
      }
      const end = chain(i);
      if (end < 0) return undefined;
      if (sign(end, "(")) { i = group(end); if (i < 0) return undefined; }
      else if (sign(end, ".") && sign(end + 1, "*")) { i = end + 2; named = true; }
      else {
        // In doubt only at the end or before another name: an operator, a `,` or a clause word after it shows a value.
        if (end === i + 1 && t.kind === "ident" && (end > k || name(end))) names.push(t.value);
        i = end;
      }
      state = "after";
      continue;
    }

    // ---- a value, a name or a table is complete ----
    if (i > k) return read("after");
    const t = T[i], w = word(i);
    const refs = clause === "FROM";
    const last = i === k;
    if (!refs) {
      if (w === "AS") {
        if (clause !== "SELECT" || cases.length > 0 || named || i + 1 > k || (T[i + 1].kind !== "qident" && !name(i + 1))) return undefined;
        i += 2; named = true;
        continue;
      }
      if (name(i)) {
        if (clause !== "SELECT" || cases.length > 0 || named) return undefined;
        i++; named = true;
        continue;
      }
      if (sign(i, "::")) {
        if (!ONE_WORD_TYPES.has(word(i + 1))) return undefined;
        i += 2;
        if (sign(i, "(")) { i = group(i); if (i < 0) return undefined; }
        continue;
      }
      if (t.kind === "operator" && t.value !== "." && t.value !== "[" && t.value !== "]" && t.value !== ":") {
        if (named) return undefined;
        i++; state = "value";
        continue;
      }
      switch (w) {
        case "AND": case "OR": case "LIKE": case "ILIKE": case "BETWEEN": if (named) return undefined; i++; state = "value"; continue;
        case "IN": i = group(i + 1); if (i < 0 || named) return undefined; continue;
        case "NOT":
          if (last) return named ? undefined : read("words");
          if (!["IN", "LIKE", "ILIKE", "BETWEEN"].includes(word(i + 1))) return undefined;
          i++;
          continue;
        case "IS":
          if (named || dialect === "sqlite") return undefined;
          if (last) return read("words");
          if (word(i + 1) === "NOT") { if (i + 1 === k) return read("words"); i++; }
          if (LITERALS.has(word(i + 1))) { i += 2; continue; }
          if (word(i + 1) === "DISTINCT" && word(i + 2) === "FROM") { i += 3; state = "value"; continue; }
          return undefined;
        case "OVER": case "FILTER": i = group(i + 1); if (i < 0) return undefined; continue;
        case "WITHIN": if (word(i + 1) !== "GROUP") return undefined; i = group(i + 2); if (i < 0) return undefined; continue;
        case "ASC": case "DESC": if (clause !== "ORDER" || named) return undefined; i++; named = true; continue;
        case "WHEN": if (cases.length === 0 || (cases[cases.length - 1] !== "CASE" && cases[cases.length - 1] !== "THEN")) return undefined; cases[cases.length - 1] = "WHEN"; i++; state = "value"; continue;
        case "THEN": if (cases[cases.length - 1] !== "WHEN") return undefined; cases[cases.length - 1] = "THEN"; i++; state = "value"; continue;
        case "ELSE": if (cases[cases.length - 1] !== "THEN") return undefined; cases[cases.length - 1] = "ELSE"; i++; state = "value"; continue;
        case "END": { const open = cases.pop(); if (open !== "THEN" && open !== "ELSE") return undefined; i++; continue; }
      }
      if (cases.length > 0) return undefined;
    }
    if (sign(i, ",")) {
      if (clause === "ON" || clause === "WHERE" || clause === "HAVING") return undefined;
      i++; named = false;
      if (refs) expectTable = true; else state = "value";
      continue;
    }
    if (refs || clause === "ON") {
      if (w === "ON" && joins > 0) { joins--; clause = "ON"; named = false; i++; state = "value"; continue; }
      if (w === "USING" && joins > 0) { i = group(i + 1); if (i < 0) return undefined; joins--; clause = "FROM"; continue; }
      if (JOIN_WORDS.has(w)) {
        const first = w;
        let j = i;
        if (first === "JOIN") j = i + 1;
        else {
          j = i + 1;
          if (word(j) === "OUTER" && first !== "INNER" && first !== "CROSS") j++;
          if (j > k) return read("words");
          if (word(j) !== "JOIN" && word(j) !== "APPLY") return undefined;
          j++;
        }
        if ((first !== "CROSS" || dialect === "mySql" || dialect === "sqlite") && word(j - 1) === "JOIN") joins++;
        clause = "FROM"; named = false; i = j; expectTable = true;
        continue;
      }
    }
    if (SET_OPERATORS.has(w)) {
      if (clause === "SET" || clause === "ORDER") return undefined;
      i++;
      if (i > k) return read("words");
      if (word(i) === "ALL" || word(i) === "DISTINCT") { i++; if (i > k) return read("words"); }
      if (word(i) !== "SELECT") return undefined;
      i++; clause = "SELECT"; listStart = true; named = false; joins = 0; state = "value";
      continue;
    }
    const rank = RANK[w];
    if (rank === undefined || rank <= (RANK[clause] ?? (clause === "ON" ? 1 : 0))) return undefined;
    if (w === "GROUP" || w === "ORDER") {
      if (last) return read("words");
      if (word(i + 1) !== "BY") return undefined;
      i++;
    }
    i++; clause = w; named = false;
    if (w === "FROM") expectTable = true; else state = "value";
  }
}
