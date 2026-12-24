// Which keywords can follow what a statement holds before a word, read back over its tokens. Only what cannot parse is an
// answer: a word or a place these rules do not know gives none, so a "cannot stand here" is never a guess.
import type { Dialect } from "../../../src/ipc/contract";
import type { Token } from "../../../src/editor/completion/lexer";
import { isName, isSign } from "./statement";

const set = (s: string): ReadonlySet<string> => new Set(s.split(/\s+/));

/** What may follow a keyword that only begins a clause's or a join's name. */
const FOLLOWS: Readonly<Record<string, readonly string[]>> = {
  GROUP: ["BY"], ORDER: ["BY", "SIBLINGS"], PARTITION: ["BY"], CONNECT: ["BY"], START: ["WITH"], MERGE: ["INTO"], WITHIN: ["GROUP"], NULLS: ["FIRST", "LAST"],
  UNION: ["ALL", "DISTINCT", "BY", "SELECT", "VALUES"], IS: ["NULL", "NOT", "DISTINCT", "TRUE", "FALSE", "UNKNOWN", "JSON", "NAN", "INFINITE", "EMPTY", "OF", "DOCUMENT", "NORMALIZED"], DUPLICATE: ["KEY"], ASOF: ["JOIN", "LEFT"],
  LEFT: ["JOIN", "OUTER", "SEMI", "ANTI", "ANY", "ALL", "ASOF", "ARRAY"], RIGHT: ["JOIN", "OUTER", "SEMI", "ANTI", "ANY", "ALL"], FULL: ["JOIN", "OUTER", "ALL"],
  INNER: ["JOIN", "ANY", "ALL", "LOOP", "HASH", "MERGE"], CROSS: ["JOIN", "APPLY"], OUTER: ["JOIN", "APPLY"],
};

/** Where CQL's own words go on another way. */
const CQL_FOLLOWS: Readonly<Record<string, readonly string[]>> = { PER: ["PARTITION"], PARTITION: ["LIMIT"], ALLOW: ["FILTERING"], APPLY: ["BATCH"], UNLOGGED: ["BATCH"], COUNTER: ["BATCH"], IS: ["NOT"], PRIMARY: ["KEY"] };

/** The words that may come after `word` on an engine; undefined when anything may. SQLite's IS compares any two values (`a IS b`). */
export const following = (word: string, dialect: Dialect): readonly string[] | undefined =>
  (word === "IS" && dialect === "sqlite" ? undefined : dialect === "cql" ? CQL_FOLLOWS[word] ?? FOLLOWS[word] : FOLLOWS[word]);

/** Keywords a value or an item can end with: what follows them follows a value. */
export const ENDS_OPERAND = set("NULL TRUE FALSE UNKNOWN END ASC DESC FIRST LAST CURRENT_DATE CURRENT_TIME CURRENT_TIMESTAMP SYSDATE SYSTIMESTAMP ROWNUM LEVEL DEFAULT FINAL");
const CLAUSES = set("SELECT FROM JOIN STRAIGHT_JOIN APPLY ON USING WHERE PREWHERE GROUP HAVING QUALIFY WINDOW ORDER LIMIT OFFSET FETCH SET VALUES RETURNING OUTPUT START CONNECT UPDATE INTO");

const CONDITION = set("AND OR IS IN LIKE ILIKE RLIKE REGEXP GLOB BETWEEN NOT ISNULL NOTNULL");
const CASE_WORDS = set("WHEN THEN ELSE END");
const SORT = set("ASC DESC NULLS");
const JOINS = set("JOIN INNER LEFT RIGHT FULL CROSS NATURAL STRAIGHT_JOIN OUTER ASOF");
const SET_OPERATORS = set("UNION INTERSECT EXCEPT MINUS");
/** The clauses after FROM, in the order a query has them. */
const RANK: ReadonlyMap<string, number> = new Map(Object.entries({ PREWHERE: 1, WHERE: 2, START: 2, CONNECT: 2, GROUP: 3, HAVING: 4, WINDOW: 5, QUALIFY: 5.5, ORDER: 6, LIMIT: 7, OFFSET: 7, FETCH: 7 }));

/** Words of SQL that no statement of CQL has: one table, no subquery, conditions joined by AND only. */
const NOT_IN_CQL = set("HAVING WINDOW QUALIFY OFFSET FETCH PREWHERE START CONNECT OR BETWEEN ILIKE RLIKE REGEXP GLOB ISNULL NOTNULL NULLS RETURNING OUTPUT OVER");

/** What a query's own parentheses start with. */
const QUERIES = set("SELECT WITH FROM VALUES INSERT UPDATE DELETE MERGE");
/** Calls with an ON inside: `JSON_VALUE(d, '$.a' NULL ON ERROR)`, `LISTAGG(x, ',' ON OVERFLOW TRUNCATE)`. */
const ON_IN_CALL = set("JSON_VALUE JSON_QUERY JSON_EXISTS JSON_TABLE COLUMNS LISTAGG");

/** What stands open before a token, at its own parenthesis level. */
interface Before {
  /** The clause the place is in; "" before any. */
  clause: string;
  /** The word before JOIN / APPLY (CROSS, ARRAY …). */
  joinOf: string;
  /** The statement's verbs seen (UPDATE, INSERT, MERGE, DELETE). */
  verbs: Set<string>;
  /** An open CASE: its last word before the place (CASE, WHEN, THEN, ELSE); "" without one. */
  inCase: string;
  /** The word before an open parenthesis that holds no query; null at a query's own level. */
  call: string | null;
  /** ORDER stands in that parenthesis. */
  ordered: boolean;
}

function before(T: readonly Token[], at: number): Before {
  const out: Before = { clause: "", joinOf: "", verbs: new Set(), inCase: "", call: null, ordered: false };
  const up = (i: number): string => (isName(T[i]) && T[i].kind !== "qident" && !isSign(T[i - 1], ".") ? T[i].upper : "");
  let parens = 0, ends = 0, inner = "";
  for (let i = at - 1; i >= 0; i--) {
    if (isSign(T[i], ")")) { parens++; continue; }
    if (isSign(T[i], "(")) {
      if (parens > 0) { parens--; continue; }
      let first = i + 1;
      while (isSign(T[first], "(")) first++; // ((SELECT 1) UNION …
      if (!QUERIES.has(up(first))) out.call = up(i - 1) === "AS" && up(i - 3) === "WINDOW" ? "OVER" : up(i - 1);
      break;
    }
    if (parens > 0) continue;
    if (isSign(T[i], ";")) break;
    const w = up(i), p = up(i - 1);
    if (w === "END") ends++;
    else if (w === "CASE") { if (ends > 0) ends--; else if (!out.inCase) out.inCase = inner || "CASE"; }
    else if (CASE_WORDS.has(w) && ends === 0 && !inner) inner = w;
    if (["UPDATE", "INSERT", "MERGE", "DELETE"].includes(w)) out.verbs.add(w);
    if (w === "ORDER") out.ordered = true;
    if (out.clause || !CLAUSES.has(w)) continue;
    if ((w === "FROM" && p === "DISTINCT" && ["IS", "NOT"].includes(up(i - 2))) || (w === "GROUP" && p === "WITHIN") || (w === "UPDATE" && p === "FOR")) continue;
    // MySQL's ON DUPLICATE KEY UPDATE is a SET list.
    out.clause = w === "ON" && ["CONFLICT", "DUPLICATE"].includes(up(i + 1)) ? "UPSERT" : w === "UPDATE" && p === "KEY" ? "SET" : w;
    if (w === "JOIN" || w === "APPLY") out.joinOf = p;
  }
  return out;
}

/**
 * Why a keyword (its words, upper case) cannot follow the value, name or table that ends before token `at`; null when it
 * can, or when these rules cannot tell. `named`: what ends there is an alias.
 */
export function keywordProblem(T: readonly Token[], at: number, words: readonly string[], dialect: Dialect, named: boolean): string | null {
  const p = T[at - 1], k = words[0];
  if (p.kind === "keyword" && !ENDS_OPERAND.has(p.upper) && !isSign(T[at - 2], ".") && !named) return null;
  const b = before(T, at);
  if (b.verbs.has("MERGE")) return null; // WHEN MATCHED THEN … and its actions
  const bad = `${words.join(" ")} cannot stand here`;
  if (dialect === "cql" && (NOT_IN_CQL.has(k) || JOINS.has(k) || SET_OPERATORS.has(k) || CASE_WORDS.has(k))) return bad;
  // SQL Server and Oracle have no boolean values: AND, IN … only where a condition stands.
  const booleans = dialect !== "tsql" && dialect !== "oracle";
  const rank = RANK.get(b.clause) ?? 0, mine = RANK.get(k) ?? 0;

  if (b.inCase) {
    if (CONDITION.has(k)) return b.inCase === "WHEN" || booleans ? null : bad;
    if (k === "THEN") return b.inCase === "WHEN" ? null : bad;
    if (k === "WHEN") return b.inCase === "WHEN" || b.inCase === "ELSE" ? bad : null;
    if (k === "ELSE") return b.inCase === "THEN" ? null : bad;
    if (k === "END") return b.inCase === "THEN" || b.inCase === "ELSE" ? null : bad;
    return SORT.has(k) || JOINS.has(k) || SET_OPERATORS.has(k) || mine > 0 || ["FROM", "ON", "SET", "AS"].includes(k) ? bad : null;
  }
  if (CASE_WORDS.has(k)) return bad;

  if (b.call !== null) {
    // A join in parentheses: `FROM (a JOIN b ON …`.
    if (["FROM", "JOIN"].includes(b.call)) return null;
    if (SORT.has(k)) return b.ordered ? null : bad;
    if (k === "FROM") return ["EXTRACT", "TRIM", "SUBSTRING", "OVERLAY"].includes(b.call) ? null : bad;
    if (k === "WHERE") return b.call === "FILTER" ? null : bad;
    if (k === "ORDER" || k === "LIMIT") return null;
    return JOINS.has(k) || SET_OPERATORS.has(k) || mine > 0 || (k === "ON" && !ON_IN_CALL.has(b.call)) || k === "SET" ? bad : null;
  }

  if (!b.clause || b.clause === "UPSERT") return null;
  if (k === "ON" && ["CONFLICT", "DUPLICATE"].includes(words[1])) return b.verbs.has("INSERT") ? null : bad;
  // `SELECT a INTO #t |`.
  if (k === "FROM") return ["SELECT", "SET", "OUTPUT", "RETURNING"].includes(b.clause) || (b.clause === "INTO" && !b.verbs.has("INSERT")) ? null : bad;
  if (k === "SET" && dialect === "mySql" && b.verbs.has("INSERT") && b.clause === "INTO") return null; // INSERT INTO t SET a = 1
  if (k === "SET") return b.verbs.has("UPDATE") && b.clause !== "SET" && rank === 0 ? null : bad;
  const sorted = b.clause === "ORDER" && ["ASC", "DESC", "FIRST", "LAST"].includes(p.upper);
  if (SORT.has(k)) return b.clause === "ORDER" && (k === "NULLS" || !sorted) ? null : bad;
  const table = ["FROM", "JOIN", "STRAIGHT_JOIN", "APPLY", "UPDATE", "INTO"].includes(b.clause);
  if (k === "AS") {
    if (table && dialect === "cql") return bad; // a table has no other name there
    if (b.clause === "WINDOW") return null; // WINDOW w AS (…)
    // CockroachDB's AS OF SYSTEM TIME ends the FROM clause, after its last alias or join condition.
    if (dialect === "cockroachDb" && (table || b.clause === "ON" || b.clause === "USING")) return null;
    // ClickHouse names any expression, also in WHERE and GROUP BY.
    return named || (dialect !== "clickHouse" && (rank > 0 || b.clause === "ON")) ? bad : null;
  }
  if (CONDITION.has(k)) {
    if (k === "NOT" && words[1] === "INDEXED") return table ? null : bad;
    if (table || sorted || rank === 7 || (named && ["SELECT", "RETURNING"].includes(b.clause))) return bad;
    return ["SELECT", "GROUP", "ORDER", "SET", "VALUES"].includes(b.clause) && !booleans ? bad : null;
  }
  if (k === "ON") return (b.clause === "JOIN" && !["CROSS", "NATURAL", "ARRAY"].includes(b.joinOf)) || b.clause === "ON" || b.clause === "STRAIGHT_JOIN" ? null : bad;
  if (JOINS.has(k)) return table || b.clause === "ON" || b.clause === "USING" ? null : bad;
  // ClickHouse takes UNION after a query's ORDER BY and LIMIT.
  if (SET_OPERATORS.has(k)) return dialect !== "clickHouse" && rank >= 6 ? bad : null;
  if (k === "START" || k === "CONNECT") return rank > 2 ? bad : null;
  return mine > 0 && mine <= rank && rank < 7 ? bad : null;
}
