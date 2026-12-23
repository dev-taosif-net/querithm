// What can come next in a query, read back over the tokens before the word being typed (CLAUDE.md §2: never a regex over
// SQL). A list puts that first: after a finished value, name or table the words that can follow it (never another value,
// WHEN outside a CASE, ON after WHERE); where a value starts no clause word; and after the first word of a compound
// (`GROUP |`, `IS |`, `LEFT |`) the rest of it, since accepting replaces the typed word only (`IS NU|` + `IS NULL` wrote
// `IS IS NULL`, found by the completion benchmark, ARCHITECTURE §14 #43). A place these rules do not know has no
// `state`, and the list is as it was.
//
// A keyword is never left out, only ranked: one that cannot come there by these rules goes to the very bottom. The rules
// were wrong about a valid word three times (reviews 2026-12-16), and no grammar this file could hold would be complete.
// A name, a function or a statement template that does not fit is left out, but only where recognise.ts, which reads the
// statement forwards and knows every token of it, says the same (`certain`); anywhere else it stays, below what fits.
// Hiding a valid word is worse than showing a useless one.
import type { CompletionKind, Dialect } from "../../ipc/contract";
import type { Token } from "./lexer";
import { MATCH_PREFIX } from "./rank";
import { recognise } from "./recognise";
import type { Clause } from "./types";

export interface Follow {
  /** The words written right before the one being typed, upper case, the last one last (at most three). */
  written: readonly string[];
  /**
   * `after`: a value, a name or a table is complete, only keywords follow. `value`: a value starts. `words`: one of `words`
   * must come. Undefined: not known.
   */
  state?: "after" | "value" | "words";
  words?: readonly string[];
  /** Every token that led here was recognised: what cannot parse may be left out. */
  certain?: boolean;
  /** `certain` holds only when each of these is a column in scope (complete.ts): a bare name may be a word we do not know. */
  names?: readonly string[];
  /** A new statement may start here without a `;` (complete.ts): its words are offered below what can follow. */
  nextStatement?: boolean;
  /** With `words`: a table may come instead (T-SQL `INSERT t`, `DELETE t`). */
  objects?: boolean;
  place?: Place;
}

/** What stands open before the word, at its own parenthesis level. */
interface Place {
  /** The token the level starts at: the statement's first, or the one after the parenthesis. */
  from: number;
  /** The nearest clause word (`JOIN`, `WHERE`, …); "" without one. */
  clause: string;
  /** The word before that clause word (`CROSS` of a CROSS JOIN). */
  clauseBefore: string;
  /** The statement updates or merges a table, or inserts into one. */
  update: boolean;
  merge: boolean;
  insert: boolean;
  remove: boolean;
  /** SELECT stands before (DuckDB and ClickHouse let FROM come first). */
  selected: boolean;
  /** The values a PIVOT makes columns of (`FOR status IN (…`). */
  pivotList: boolean;
  /** The last word of an open CASE (CASE, WHEN, THEN, ELSE); "" outside one. */
  inCase: string;
  /** That parenthesis was opened right before the word. */
  opened: boolean;
  /** The word before the open parenthesis the place is in ("" for none); null when that one holds the query itself. */
  call: string | null;
  /** ORDER BY stands in that parenthesis. */
  ordered: boolean;
  /** FROMs at this level, and whether it has its GROUP BY. */
  froms: number;
  grouped: boolean;
  /** Joins of this FROM whose ON or USING is still to come (`a JOIN b JOIN c ON … |` has one). */
  openJoins: number;
  /** The last token is a `,`: DuckDB and ClickHouse let a list end with one. */
  comma: boolean;
  /** `SELECT DISTINCT |`. */
  distinct: boolean;
  /** The condition at hand holds its comparison already (`WHERE a = 1 |`). */
  compared: boolean;
  /** The name just written is an alias (`AS x`, `t x`). */
  named: boolean;
  /** The last token closes a function's call. */
  afterCall: boolean;
  /** The word before is SELECT, or its DISTINCT / ALL. */
  listStart: boolean;
  /** The last token is ASC, DESC, FIRST or LAST. */
  sorted: boolean;
  dialect: Dialect;
}

const set = (s: string): ReadonlySet<string> => new Set(s.trim().split(/\s+/));

const CLAUSE_WORDS = set(`SELECT FROM JOIN STRAIGHT_JOIN APPLY ON USING WHERE PREWHERE GROUP HAVING QUALIFY WINDOW ORDER LIMIT OFFSET FETCH SET
  VALUES RETURNING OUTPUT START CONNECT UPDATE INTO`);
/** A value starts after these. */
const BEFORE_VALUE = set("SELECT DISTINCT ALL WHERE PREWHERE AND OR ON HAVING QUALIFY WHEN THEN ELSE BETWEEN LIKE ILIKE RLIKE REGEXP GLOB RETURNING PRIOR CONNECT_BY_ROOT XOR DIV MOD");
/** Words that end a value or an item. Any other keyword before the cursor leaves the place unknown. */
const ENDS = set(`NULL TRUE FALSE UNKNOWN END ASC DESC FIRST LAST DEFAULT CURRENT_DATE CURRENT_TIME CURRENT_TIMESTAMP CURRENT_USER SYSDATE SYSTIMESTAMP ROWNUM LEVEL
  FINAL TOTALS ROLLUP CUBE FILL`);
/** Words that are never the name a value ends with, whatever the dialect's lexer calls them (Oracle reserves few). */
const NOT_A_NAME = set(`AS BY IN IS NOT EXISTS ANY SOME CASE FROM INTO JOIN APPLY SET VALUES USING UPDATE INSERT DELETE MERGE REPLACE WITH RECURSIVE MATERIALIZED
  LIMIT OFFSET FETCH ROWS ROW ONLY TOP PERCENT TIES INTERVAL CAST FOR OF OVER WITHIN FILTER TABLE LATERAL CONFLICT DO NOTHING COLLATE ESCAPE WINDOW OUTPUT
  UNBOUNDED PRECEDING FOLLOWING CURRENT RANGE GROUPS EXCLUDE SEPARATOR TO CREATE ALTER DROP TRUNCATE EXEC EXECUTE CALL DECLARE BEGIN IF WHILE RETURN OPTION
  SAMPLE TABLESAMPLE ARRAY PARTITION PIVOT UNPIVOT SETTINGS FORMAT MATCHED`);

const CONDITION = set("AND OR XOR IS IN LIKE ILIKE RLIKE REGEXP GLOB BETWEEN NOT SIMILAR SOUNDS");
const CASE_WORDS = set("WHEN THEN ELSE END ELSIF ELSEIF");
const SORT = set("ASC DESC NULLS");
const JOINS = set("JOIN INNER LEFT RIGHT FULL CROSS NATURAL STRAIGHT_JOIN OUTER ASOF SEMI ANTI POSITIONAL GLOBAL ANY ARRAY");
const SET_OPERATORS = set("UNION INTERSECT EXCEPT MINUS");
/** The clauses after FROM in the order a query has them: one cannot follow a later one, nor itself. */
const ORDER: ReadonlyMap<string, number> = new Map([["PREWHERE", 1], ["WHERE", 2], ["START", 2], ["CONNECT", 2], ["GROUP", 3], ["HAVING", 4], ["WINDOW", 5], ["QUALIFY", 5.5], ["ORDER", 6], ["LIMIT", 7], ["OFFSET", 7], ["FETCH", 7]]);
/** Keywords a value can start with. Any other keyword has no place there. */
const VALUE_WORDS = set("NOT NULL CASE EXISTS DISTINCT ALL TOP SELECT WITH INTERVAL DEFAULT ANY SOME TRUE FALSE PRIOR CAST VALUES ROLLUP CUBE GROUPING STRAIGHT_JOIN LEVEL ROWNUM CONNECT_BY_ROOT");
const QUERY_VERBS = set("SELECT WITH VALUES INSERT UPDATE DELETE MERGE");
/** Words whose parentheses may hold a query; a function's argument needs its own. */
const QUERY_OWNERS = set("UNION INTERSECT EXCEPT MINUS DISTINCT CURSOR MULTISET IN EXISTS ANY ALL SOME AND OR NOT ON WHERE HAVING WHEN THEN ELSE SELECT AS ARRAY BETWEEN BY");
/** DISTINCT, ALL and TOP begin a select list (or an aggregate's argument), no other value. */
const SELECT_ONLY = set("DISTINCT ALL TOP");
/** Of VALUE_WORDS, those a GROUP BY list alone can hold. */
const GROUP_ONLY = set("ROLLUP CUBE GROUPING");

/** Clauses whose places are values. */
const EXPRESSIONS: ReadonlySet<Clause> = new Set<Clause>(["select", "where", "on", "having", "groupBy", "orderBy", "set"]);

/** Words between SELECT and its list. */
const SELECT_MODIFIERS = set(`DISTINCT ALL DISTINCTROW UNIQUE STRAIGHT_JOIN HIGH_PRIORITY SQL_NO_CACHE SQL_CACHE SQL_CALC_FOUND_ROWS SQL_SMALL_RESULT
  SQL_BIG_RESULT SQL_BUFFER_RESULT`);
/** Clause words some engine lets a column be called: a name right after `,`, an operator or a word that wants a value. */
const NAMES_TOO = set("OFFSET WINDOW LIMIT FETCH START CONNECT OUTPUT QUALIFY PREWHERE VALUES SET APPLY RETURNING END WHEN ROWS RANGE GROUPS ROW PARTITION FORMAT SETTINGS SAMPLE");
/** Other words of mustFollow that can be a column's name. */
const COLUMN_WORDS = set("NULLS SIBLINGS NATURAL ASOF SEMI ANTI POSITIONAL UNBOUNDED CURRENT PRECEDING FOLLOWING SYSTEM WITHIN KEY IGNORE SKIP USE FORCE ARRAY GLOBAL NAME");
/** Clause words a call's or a group's own parentheses never hold: met there, a `)` is missing. */
const QUERY_ONLY = set("SELECT FROM JOIN WHERE PREWHERE GROUP HAVING QUALIFY WINDOW UPDATE INTO SET");
/** Calls that hold one of those. */
const CALL_CLAUSES: Readonly<Record<string, string>> = { EXTRACT: "FROM", TRIM: "FROM", SUBSTRING: "FROM", SUBSTR: "FROM", OVERLAY: "FROM", POSITION: "FROM", FILTER: "WHERE", PIVOT: "GROUP" };

/** How far back a place is read (tokens): past it, it is not known. */
const LOOK_BACK = 4096;

const isSign = (t: Token | undefined, v: string): boolean => !!t && (t.kind === "punct" || t.kind === "operator") && t.value === v;
const isName = (t: Token | undefined): boolean => !!t && (t.kind === "ident" || t.kind === "qident" || t.kind === "keyword");
/** The word of a token, upper case; "" for anything else, a delimited name and the last part of a dotted one. */
function word(T: readonly Token[], i: number): string {
  const t = T[i];
  return t && (t.kind === "ident" || t.kind === "keyword") && !isSign(T[i - 1], ".") ? t.upper : "";
}

/** Token `i` is SELECT or one of the words between it and its list. */
function beforeList(T: readonly Token[], i: number): boolean {
  while (SELECT_MODIFIERS.has(word(T, i)) && i > 0) i--;
  return word(T, i) === "SELECT";
}

/** A value is wanted at token `i`, so a clause word there that can be a column's name is one (`ORDER BY offset`, `a, window`). */
function isNamePosition(T: readonly Token[], i: number): boolean {
  const p = T[i - 1];
  if (!p) return false;
  if (isSign(p, ",") || (p.kind === "operator" && p.value !== "*" && p.value !== "]")) return true;
  const w = word(T, i - 1);
  return (w !== "ALL" && BEFORE_VALUE.has(w)) || (w === "BY" && BY_OF.has(word(T, i - 2)));
}
const BY_OF = set("GROUP ORDER PARTITION CONNECT SIBLINGS");

/** Token `i` ends `AS OF SYSTEM TIME` (CockroachDB), `AS OF TIMESTAMP` (TiDB, Oracle) or `AS OF SCN`: its value comes. */
export function isAsOfWord(T: readonly Token[], i: number): boolean {
  const w = word(T, i);
  if (w === "TIME") return word(T, i - 1) === "SYSTEM" && word(T, i - 2) === "OF" && word(T, i - 3) === "AS";
  return (w === "TIMESTAMP" || w === "SCN") && word(T, i - 1) === "OF" && word(T, i - 2) === "AS";
}

/** Token `i` ends a type of more than one word after `::` (`double precision`, `timestamp with time zone`), or a unit (`INTERVAL (x) DAY`). */
function endsType(T: readonly Token[], i: number): boolean {
  for (let j = i, n = 0; j > 0 && n < 5 && isName(T[j]); j--, n++) if (isSign(T[j - 1], "::")) return true;
  if (word(T, i - 2) === "INTERVAL" || word(T, i - 1) === "ZONE") return true; // a AT TIME ZONE tz
  if (!isSign(T[i - 1], ")")) return false;
  const open = openOf(T, i - 1);
  return open > 0 && word(T, open - 1) === "INTERVAL";
}

/** What has to come after a word that only begins something, each a whole rest (`GROUP |` → BY); undefined: anything may. */
function mustFollow(T: readonly Token[], start: number, k: number, dialect: Dialect, clause: Clause): Pick<Follow, "words" | "objects"> | undefined {
  const w = word(T, k), p = word(T, k - 1);
  const grammar = dialect === "cockroachDb" ? "pg" : dialect;
  const words = (s: string, objects = false) => ({ words: s ? s.split(" | ") : [], ...(objects ? { objects } : {}) });
  const joins = clause === "from" || clause === "join" || clause === "on" || (clause === "update" && grammar === "mySql");
  const expression = EXPRESSIONS.has(clause);
  // The statement's first word, or the first after its WITH list or in a CTE's parentheses.
  const startsStatement = k === start || (isSign(T[k - 1], ")") && word(T, start) === "WITH") || (isSign(T[k - 1], "(") && word(T, k - 2) === "AS");
  // What stands open before the word itself: read only for the words that need it.
  const around = (): Place | undefined => placeAt(T, start, k - 1, dialect);
  const inMerge = (): boolean => { const at = around(); return !!at?.merge && !at.inCase; };
  /** The word is a clause's in a query, not a name (`ALTER AVAILABILITY GROUP`, `GRANT CONNECT`). */
  const inQuery = (): boolean => { const at = around(); return !!at && (at.clause !== "" || at.call !== null); };
  const ordering = clause === "orderBy" || clause === "groupBy";
  // `5 |` in a frame, `FETCH NEXT 5 |`, `INTERVAL 5 |` and `WITH x |`: what comes after no word.
  const t = T[k];
  // `ORDER BY rows |`, `SELECT a, window |`: a column named like the word.
  if ((NAMES_TOO.has(w) || COLUMN_WORDS.has(w)) && isNamePosition(T, k) && word(T, k - 2) !== "INSERT" && !((p === "BETWEEN" || p === "AND") && frame(T, k - 1))) return undefined;
  if (p === "INTERVAL" && (t.kind === "number" || (t.kind === "string" && grammar !== "pg" && grammar !== "duckDb"))) return words(grammar === "oracle" ? "DAY | HOUR | MINUTE | SECOND | MONTH | YEAR" : "DAY | HOUR | MINUTE | SECOND | MONTH | YEAR | WEEK | QUARTER");
  if (t.kind === "number") {
    if (p === "FIRST" || p === "NEXT") return word(T, k - 2) === "FETCH" ? words("ROWS ONLY") : undefined;
    if (p === "SAMPLE" && grammar === "duckDb") return words("PERCENT | ROWS");
    if (frame(T, k)) return words("PRECEDING | FOLLOWING");
    if (p === "OFFSET" && (grammar === "tsql" || grammar === "oracle")) return words("ROWS");
  }
  if (clause === "unknown" && word(T, start) === "WITH" && afterCteName(T, start, k)) return words("AS");
  // PL/SQL and PL/pgSQL `FOR r |`.
  if (p === "FOR" && k === start + 1 && isName(t) && (grammar === "oracle" || grammar === "pg")) return words("IN");
  if (p === "WINDOW" && isName(t) && k > start + 1 && !isNamePosition(T, k - 1) && !CLAUSE_WORDS.has(w) && inQuery()) return words("AS");
  switch (w) {
    case "GROUP": return p === "WITHIN" || !inQuery() ? undefined : words(grammar === "duckDb" ? "BY | BY ALL" : "BY");
    case "ORDER": return !inQuery() ? undefined : words(grammar === "oracle" ? "BY | SIBLINGS BY" : "BY");
    case "SIBLINGS": return p === "ORDER" ? words("BY") : undefined;
    // `OVER (PARTITION |`, never a table's PARTITION (p).
    case "PARTITION": return isSign(T[k - 1], "(") || p === "WINDOW" ? words("BY") : undefined;
    case "CONNECT": return grammar === "oracle" && inQuery() ? words("BY") : undefined;
    case "START": return grammar === "oracle" && inQuery() ? words("WITH") : undefined;
    case "NULLS": return clause === "orderBy" ? words("FIRST | LAST") : undefined;
    // SQLite's IS compares any two values: whatever can start one may come.
    case "IS": return !expression || grammar === "sqlite" ? undefined : words(IS_REST[grammar]!);
    case "NOT":
      if (p === "WHEN" && inMerge()) return words("MATCHED");
      if (!expression || (p === "IS" && grammar === "sqlite")) return undefined;
      if (p === "IS") return words(IS_REST[grammar]!.split(" | ").filter((r) => r.startsWith("NOT ")).map((r) => r.slice(4)).join(" | ") || "NULL");
      return endsValue(T, start, k - 1) || p === "GLOBAL" ? words(NOT_REST[grammar] ?? "IN | LIKE | BETWEEN") : undefined;
    case "UNION":
      return words(grammar === "duckDb" ? "ALL | SELECT | ALL BY NAME | BY NAME | DISTINCT | VALUES" : grammar === "oracle" || grammar === "tsql" ? "ALL | SELECT" : grammar === "sqlite" ? "ALL | SELECT | VALUES" : "ALL | SELECT | DISTINCT | VALUES");
    case "BY": return grammar === "duckDb" && (p === "UNION" || (p === "ALL" && word(T, k - 2) === "UNION")) ? words("NAME") : undefined;
    case "NAME": return grammar === "duckDb" && p === "BY" && ["UNION", "ALL"].includes(word(T, k - 2)) ? words("SELECT | FROM") : undefined;
    case "INTERSECT": case "EXCEPT":
      if (w === "EXCEPT" && isSign(T[k - 1], "*")) return undefined; // ClickHouse * EXCEPT (a)
      return words(grammar === "pg" || grammar === "duckDb" ? "SELECT | ALL" : "SELECT");
    case "MINUS": return grammar === "oracle" ? words("SELECT") : undefined;
    case "ALL": case "DISTINCT": return SET_OPERATORS.has(p) ? words(grammar === "duckDb" ? "SELECT | BY NAME | FROM | VALUES" : grammar === "oracle" || grammar === "tsql" || grammar === "clickHouse" ? "SELECT" : "SELECT | VALUES") : undefined;
    case "LEFT": case "RIGHT": case "FULL":
      if (!joins) return undefined;
      return words(grammar === "clickHouse" ? "JOIN | OUTER JOIN | ANY JOIN | SEMI JOIN | ANTI JOIN | ASOF JOIN | ARRAY JOIN" : "JOIN | OUTER JOIN");
    case "INNER": return joins ? words("JOIN") : undefined;
    case "CROSS": return joins ? words(grammar === "tsql" || grammar === "oracle" ? "JOIN | APPLY" : grammar === "pg" || grammar === "mySql" ? "JOIN | JOIN LATERAL" : "JOIN") : undefined;
    case "OUTER":
      if (!joins) return undefined;
      return words(p === "LEFT" || p === "RIGHT" || p === "FULL" ? "JOIN" : grammar === "tsql" || grammar === "oracle" ? "APPLY" : "JOIN");
    case "NATURAL": return joins ? words("JOIN | LEFT JOIN | INNER JOIN") : undefined;
    case "ASOF": case "SEMI": case "ANTI": case "POSITIONAL":
      if (!joins || (grammar !== "duckDb" && grammar !== "clickHouse")) return undefined;
      return words(w === "ASOF" ? "JOIN | LEFT JOIN" : "JOIN");
    // A read of the past: FROM t AS OF SYSTEM TIME '…' / TIMESTAMP '…' / SCN n.
    case "OF":
      if (p !== "AS") return undefined;
      return dialect === "cockroachDb" ? words("SYSTEM TIME") : grammar === "mySql" ? words("TIMESTAMP") : grammar === "oracle" ? words("TIMESTAMP | SCN") : undefined;
    // A window's frame.
    case "ROWS": case "RANGE":
      if (w === "ROWS" && endsValue(T, start, k - 1)) {
        const count = word(T, k - 2);
        if (count === "OFFSET") return words("FETCH NEXT | FETCH FIRST");
        if (count === "FIRST" || count === "NEXT") return words(grammar === "pg" || grammar === "oracle" ? "ONLY | WITH TIES" : "ONLY");
      }
      return ordering ? words("BETWEEN | UNBOUNDED PRECEDING | CURRENT ROW") : undefined;
    case "BETWEEN": return p === "ROWS" || p === "RANGE" ? words("UNBOUNDED PRECEDING | CURRENT ROW") : undefined;
    case "UNBOUNDED": return words("PRECEDING | FOLLOWING");
    case "CURRENT": return frame(T, k) ? words("ROW") : undefined;
    case "PRECEDING": case "FOLLOWING": case "ROW": return w !== "ROW" || p === "CURRENT" ? words(frame(T, k) === "start" ? "AND" : "") : undefined;
    case "AND": return frame(T, k - 1) === "start" && ["PRECEDING", "FOLLOWING", "ROW"].includes(p) ? words("CURRENT ROW | UNBOUNDED FOLLOWING") : undefined;
    // Not a cursor's FETCH.
    case "FILL": return p === "WITH" ? words("FROM | TO | STEP") : undefined;
    case "FETCH": return (expression || joins) && inQuery() ? words("FIRST | NEXT") : undefined;
    case "SYSTEM": return p === "OF" && dialect === "cockroachDb" ? words("TIME") : undefined;
    case "WITHIN": return endsValue(T, start, k - 1) ? words("GROUP") : undefined;
    // PL/pgSQL.
    case "QUERY": return p === "RETURN" && grammar === "pg" ? words("SELECT | WITH | EXECUTE | VALUES | TABLE | INSERT INTO | UPDATE | DELETE FROM") : undefined;
    case "SOUNDS": return grammar === "mySql" && expression && endsValue(T, start, k - 1) ? words("LIKE") : undefined;
    case "DUPLICATE": return p === "ON" ? words("KEY UPDATE") : undefined;
    case "KEY": return p === "DUPLICATE" || (p === "NO" && word(T, k - 2) === "FOR") ? words("UPDATE") : undefined;
    // The verb and what it needs; some engines take the table right after it.
    case "INSERT":
      if (!startsStatement) return undefined;
      switch (grammar) {
        case "tsql": return words("INTO", true);
        case "mySql": return words("INTO | IGNORE INTO", true);
        case "sqlite": case "duckDb": return words("INTO | OR REPLACE INTO | OR IGNORE INTO");
        case "oracle": return words("INTO | ALL");
        default: return words("INTO");
      }
    case "OR":
      if (p === "INSERT" && (grammar === "sqlite" || grammar === "duckDb")) return words(grammar === "sqlite" ? "REPLACE INTO | IGNORE INTO | ABORT INTO | FAIL INTO | ROLLBACK INTO" : "REPLACE INTO | IGNORE INTO");
      return undefined;
    case "REPLACE": case "UPSERT":
      return startsStatement || (p === "OR" && word(T, k - 2) === "INSERT") ? words("INTO", grammar === "mySql") : undefined;
    case "IGNORE": return p === "INSERT" || (p === "OR" && word(T, k - 2) === "INSERT") ? words("INTO", grammar === "mySql") : undefined;
    case "MERGE": return startsStatement ? words("INTO", grammar === "tsql") : undefined;
    case "DELETE":
      // ClickHouse `ALTER TABLE t DELETE WHERE …`: an action of the statement before it, which the splitter ends there.
      if (grammar === "clickHouse" && isName(T[k - 1])) return words("WHERE");
      return startsStatement ? words("FROM", grammar === "tsql" || grammar === "mySql" || grammar === "oracle") : undefined;
    case "WITH":
      // ClickHouse names values there too (WITH today() AS d).
      if (k === start) return grammar === "tsql" || grammar === "oracle" || grammar === "clickHouse" ? undefined : words("RECURSIVE");
      // `CREATE VIEW … AS SELECT … WITH |`, `CREATE TABLE … AS … WITH |`, `FROM unnest(a) WITH |`.
      if (word(T, start) === "CREATE") return words("NO DATA | DATA | CHECK OPTION");
      if (grammar === "pg" && joins && isSign(T[k - 1], ")")) return words("ORDINALITY");
      if (clause === "groupBy" && grammar === "tsql") return words("ROLLUP | CUBE");
      if (clause === "groupBy" && (grammar === "mySql" || grammar === "clickHouse")) return words(grammar === "mySql" ? "ROLLUP" : "TOTALS | ROLLUP | CUBE");
      if (T[k - 1]?.kind === "number") return grammar === "clickHouse" || grammar === "tsql" ? words("TIES") : undefined;
      return clause === "orderBy" && grammar === "clickHouse" ? words("FILL") : undefined;
    case "FOR":
      // A query's, not `SUBSTRING(s FROM 1 FOR |` nor PIVOT's.
      return (clause === "where" || clause === "orderBy") && around()?.call === null && (grammar === "pg" || grammar === "mySql" || grammar === "oracle") ? words(grammar === "oracle" ? "UPDATE" : grammar === "pg" ? "UPDATE | SHARE | NO KEY UPDATE | KEY SHARE" : "UPDATE | SHARE") : undefined;
    case "ON": {
      // An upsert's ON: after the values or the query of an INSERT, never after a JOIN's table.
      const at = p === "DISTINCT" ? undefined : around();
      if (!at?.insert || at.merge || at.call !== null || takesOn(at)) return undefined;
      return grammar === "mySql" ? words("DUPLICATE KEY UPDATE") : grammar === "pg" || grammar === "sqlite" || grammar === "duckDb" ? words("CONFLICT") : undefined;
    }
    // Not a constraint's `UNIQUE ON CONFLICT REPLACE` (SQLite).
    case "CONFLICT": return p === "ON" && around()?.insert ? words(grammar === "pg" ? "DO NOTHING | ON CONSTRAINT" : "DO NOTHING | DO UPDATE SET") : undefined;
    // MERGE … WHEN [NOT] MATCHED THEN UPDATE SET …
    case "WHEN": return inMerge() ? words("MATCHED | NOT MATCHED") : undefined;
    case "MATCHED":
      if ((p !== "WHEN" && p !== "NOT") || !inMerge()) return undefined;
      return words(p === "NOT" && (grammar === "tsql" || grammar === "pg") ? "THEN | AND | BY SOURCE | BY TARGET" : "THEN | AND");
    case "THEN": return inMerge() ? words(grammar === "oracle" ? "UPDATE SET | INSERT" : grammar === "pg" ? "UPDATE SET | INSERT | DELETE | DO NOTHING" : "UPDATE SET | INSERT | DELETE") : undefined;
    case "UPDATE":
      if (p === "THEN" ? inMerge() : p === "DO") return words("SET");
      return p === "FOR" && (grammar === "pg" || grammar === "mySql" || grammar === "oracle") ? words("SKIP LOCKED | NOWAIT | OF") : undefined;
    case "SKIP": return p === "UPDATE" || p === "SHARE" ? words("LOCKED") : undefined;
    // The hints and the joins of one engine.
    case "USE": case "FORCE": return grammar === "mySql" && joins && endsValue(T, start, k - 1) ? words("INDEX") : undefined;
    case "ARRAY": return grammar === "clickHouse" && joins ? words("JOIN") : undefined;
    case "ANY": case "GLOBAL":
      return grammar === "clickHouse" && joins && endsValue(T, start, k - 1) ? words(w === "ANY" ? "JOIN | LEFT JOIN | INNER JOIN" : "JOIN | LEFT JOIN | INNER JOIN | IN | NOT IN") : undefined;
    case "USING": {
      // `JOIN t USING (`, DuckDB `FROM t USING SAMPLE`; a table after the USING of MERGE and DELETE.
      const at = around();
      if (!at || at.merge || at.remove || (at.clause !== "JOIN" && at.clause !== "FROM")) return undefined;
      return words(grammar === "duckDb" && at.clause === "FROM" ? "SAMPLE" : "");
    }
    case "DO": return around()?.clause === "UPSERT" ? words("NOTHING | UPDATE SET") : undefined;
    default: return undefined;
  }
}

/** Operators and words that make a condition whole: what follows is another condition, not another comparison of this one. */
const COMPARES = set("= == <> != < > <= >= <=> ^= !< !>");
const COMPARES_WORDS = set("LIKE ILIKE RLIKE REGEXP GLOB BETWEEN IN IS");
/** Where a condition starts. */
const CONDITION_STARTS = set("WHEN AND OR XOR THEN ELSE CASE BY");

/** The `=` at `i` gives a column its value (`SET a = `, `, b = `). */
function assigns(T: readonly Token[], i: number): boolean {
  if (T[i].value !== "=" || !isName(T[i - 1])) return false;
  let first = i - 1;
  while (isSign(T[first - 1], ".") && isName(T[first - 2])) first -= 2;
  return isSign(T[first - 1], ",") || word(T, first - 1) === "SET" || word(T, first - 1) === "UPDATE";
}

/** The JOIN at `i` takes an ON or a USING: it has to on every engine, but for MySQL's and SQLite's CROSS JOIN, which may. */
function joinCondition(T: readonly Token[], i: number, dialect: Dialect): "wants" | "may" | "none" {
  const p = word(T, i - 1);
  if (p === "CROSS") return dialect === "mySql" || dialect === "sqlite" ? "may" : "none";
  if (p === "ARRAY" || p === "POSITIONAL") return "none";
  for (let j = i - 1; j >= i - 3; j--) if (word(T, j) === "NATURAL") return "none";
  return "wants";
}

/** What can follow NOT after a value. */
const NOT_REST: Partial<Record<Dialect, string>> = {
  pg: "IN | LIKE | ILIKE | BETWEEN | SIMILAR TO", duckDb: "IN | LIKE | ILIKE | BETWEEN | SIMILAR TO | GLOB", clickHouse: "IN | LIKE | ILIKE | BETWEEN",
  mySql: "IN | LIKE | BETWEEN | REGEXP | RLIKE", sqlite: "IN | LIKE | BETWEEN | NULL | GLOB | REGEXP | MATCH",
};

/** What can follow IS. */
const IS_REST: Partial<Record<Dialect, string>> = {
  tsql: "NULL | NOT NULL | DISTINCT FROM | NOT DISTINCT FROM", oracle: "NULL | NOT NULL", clickHouse: "NULL | NOT NULL | NOT DISTINCT FROM",
  mySql: "NULL | NOT NULL | TRUE | FALSE | NOT TRUE | NOT FALSE",
  pg: "NULL | NOT NULL | TRUE | FALSE | NOT TRUE | NOT FALSE | DISTINCT FROM | NOT DISTINCT FROM",
  duckDb: "NULL | NOT NULL | TRUE | FALSE | NOT TRUE | NOT FALSE | DISTINCT FROM | NOT DISTINCT FROM",
  // Only for the key columns of a materialized view; CQL has no IS NULL.
  cql: "NOT NULL",
};

/** Where token `k` stands in a window's frame (`ROWS BETWEEN 1 PRECEDING AND …`): its start, its end, or in none. */
function frame(T: readonly Token[], k: number): "start" | "end" | undefined {
  let and = false;
  for (let i = k, n = 0; i >= 0 && n < 8; i--, n++) {
    const w = word(T, i);
    if (w === "AND") and = true;
    if (w === "ROWS" || w === "RANGE" || w === "GROUPS") return and ? "end" : word(T, i + 1) === "BETWEEN" ? "start" : "end";
    if (T[i].kind === "punct") return undefined;
  }
  return undefined;
}

/** Token `k` ends the name of a CTE, or its column list, whose AS is still to come. */
function afterCteName(T: readonly Token[], start: number, k: number): boolean {
  const name = isSign(T[k], ")") ? openOf(T, k) - 1 : k;
  if (name <= start || !isName(T[name])) return false;
  const before = word(T, name - 1);
  if (before === "WITH" || before === "RECURSIVE") return word(T, name) !== "RECURSIVE";
  if (!isSign(T[name - 1], ",") || !isSign(T[name - 2], ")")) return false;
  const as = word(T, openOf(T, name - 2) - 1);
  return as === "AS" || as === "MATERIALIZED";
}

/** The token at `i` ends a value, a name, a table or an item. */
function endsValue(T: readonly Token[], start: number, i: number): boolean {
  const t = T[i];
  if (!t || i < start) return false;
  switch (t.kind) {
    case "qident": case "number": case "string": case "variable": case "param": return true;
    case "punct": return t.value === ")" || t.value === "]";
    case "operator":
      // The star of a select list or a count, not a product's.
      if (t.value === "]" || t.value === "}") return true;
      return t.value === "*" && (isSign(T[i - 1], ".") || isSign(T[i - 1], ",") || isSign(T[i - 1], "(") || beforeList(T, i - 1) || afterTop(T, i - 1) || distinctOn(T, i - 1));
    case "ident": case "keyword": {
      const w = word(T, i);
      if (w === "" || ENDS.has(w) || isByAll(T, i)) return true;
      if (isNamePosition(T, i) && NAMES_TOO.has(w)) return true;
      if (SELECT_MODIFIERS.has(w) && beforeList(T, i)) return false;
      return t.kind === "ident" && !NOT_A_NAME.has(w) && !BEFORE_VALUE.has(w) && !CLAUSE_WORDS.has(w) && !SET_OPERATORS.has(w);
    }
    default: return false;
  }
}

/** DuckDB `GROUP BY ALL` / `ORDER BY ALL`: the whole list. */
const isByAll = (T: readonly Token[], i: number): boolean => word(T, i) === "ALL" && word(T, i - 1) === "BY";

/** T-SQL `TOP 10` / `TOP (10)` ends at `i`: the select list starts after it. */
function afterTop(T: readonly Token[], i: number): boolean {
  if (word(T, i) === "PERCENT") return true;
  if (word(T, i) === "TIES" && word(T, i - 1) === "WITH") return true;
  if (T[i]?.kind === "number" || T[i]?.kind === "variable") return word(T, i - 1) === "TOP";
  return isSign(T[i], ")") && isSign(T[i - 2], "(") && word(T, i - 3) === "TOP";
}

/** The `(` that the `)` at `i` closes; -1 when it is not found. */
function openOf(T: readonly Token[], i: number): number {
  let depth = 0;
  for (let j = i, n = 0; j >= 0 && n < LOOK_BACK; j--, n++) {
    if (isSign(T[j], ")")) depth++;
    else if (isSign(T[j], "(") && --depth === 0) return j;
  }
  return -1;
}

function placeAt(T: readonly Token[], start: number, k: number, dialect: Dialect): Place | undefined {
  const out: Place = { from: start, clause: "", clauseBefore: "", update: false, merge: false, insert: false, remove: false, selected: false, pivotList: false, inCase: "", call: null, opened: isSign(T[k], "("), ordered: false, froms: 0, grouped: false, openJoins: 0, comma: isSign(T[k], ","), distinct: word(T, k) === "DISTINCT" && beforeList(T, k), compared: false, named: false, afterCall: false, listStart: false, sorted: false, dialect };
  let parens = 0, ends = 0, inner = "", inJoins = true, inCondition = true;
  for (let i = k, n = 0; i >= start; i--, n++) {
    if (n > LOOK_BACK) return undefined;
    if (isSign(T[i], ")")) { parens++; continue; }
    if (isSign(T[i], "(")) {
      if (parens > 0) { parens--; continue; }
      let first = i + 1;
      while (first <= k && isSign(T[first], "(")) first++; // ((SELECT 1) UNION …
      const opens = first <= k ? word(T, first) : "";
      // Not a query's own parentheses (a CTE's may hold any DML).
      if (!QUERY_VERBS.has(opens) && !(opens === "FROM" && dialect === "duckDb")) out.call = word(T, i - 1) === "AS" && word(T, i - 3) === "WINDOW" ? "OVER" : isName(T[i - 1]) ? T[i - 1].upper : "";
      out.pivotList = word(T, i - 1) === "IN" && word(T, i - 3) === "FOR";
      out.from = i + 1;
      // `SELECT (a + b FROM t |`: its `)` is missing, so nothing is known.
      if (out.call !== null && QUERY_ONLY.has(out.clause) && CALL_CLAUSES[out.call] !== out.clause) return undefined;
      break;
    }
    if (parens > 0) continue;
    const w = word(T, i);
    if (inCondition) {
      if (T[i].kind === "operator" ? COMPARES.has(T[i].value) && !assigns(T, i) : COMPARES_WORDS.has(w)) out.compared = true;
      else if (CONDITION_STARTS.has(w) || CLAUSE_WORDS.has(w) || isSign(T[i], ",")) inCondition = false;
    }
    if (!w) continue;
    const p = word(T, i - 1);
    if (NAMES_TOO.has(w) && isNamePosition(T, i) && !(w === "WHEN" && p === "CASE")) continue; // a column of that name
    if (w === "END") ends++;
    else if (w === "CASE") {
      if (ends > 0) ends--;
      else if (!out.inCase) {
        out.inCase = inner || "CASE";
        if (QUERY_ONLY.has(out.clause)) return undefined; // `CASE WHEN a THEN b FROM t |`: its END is missing
      }
    }
    else if (CASE_WORDS.has(w) && ends === 0 && !inner) inner = w;
    if (w === "ORDER") out.ordered = true;
    if (w === "GROUP" && p !== "WITHIN") out.grouped = true;
    if (w === "FROM" && p !== "DISTINCT") out.froms++;
    if (inJoins) {
      if (w === "JOIN" || w === "STRAIGHT_JOIN") { if (joinCondition(T, i, dialect) === "wants" && !(w === "STRAIGHT_JOIN" && beforeList(T, i))) out.openJoins++; }
      else if ((w === "ON" && p !== "DISTINCT" && !["CONFLICT", "DUPLICATE", "CLUSTER"].includes(word(T, i + 1))) || (w === "USING" && isSign(T[i + 1], "(") && !QUERY_VERBS.has(word(T, i + 2)))) out.openJoins--;
      // The USING of a DELETE or a MERGE starts a list of tables, as FROM does.
      else if (w === "USING" || w === "FROM" || w === "SELECT" || w === "UPDATE" || SET_OPERATORS.has(w)) inJoins = false;
    }
    if (w === "SELECT") out.selected = true;
    // A verb, not the function REPLACE(…) or the hint of an INNER MERGE JOIN.
    if (w === "MERGE" && word(T, i + 1) !== "JOIN") out.merge = true;
    if ((w === "INSERT" || w === "REPLACE" || w === "UPSERT") && !isSign(T[i + 1], "(")) out.insert = true;
    if (w === "DELETE") out.remove = true;
    if (w === "UPDATE" && p !== "FOR" && p !== "KEY" && p !== "DO") out.update = true;
    if (out.clause || !CLAUSE_WORDS.has(w)) continue;
    // A FROM, GROUP or UPDATE that is part of something else, and a word an AS makes a label.
    if ((w === "FROM" && p === "DISTINCT" && word(T, i - 2) !== "SELECT") || (w === "GROUP" && p === "WITHIN") || (w === "UPDATE" && p === "FOR") || (w === "ON" && p === "DISTINCT") || (w === "STRAIGHT_JOIN" && beforeList(T, i)) || (p === "AS" && w !== "SELECT" && w !== "UPDATE")) continue;
    // Oracle's START and CONNECT are clause words only there and only with their second word.
    if ((w === "START" || w === "CONNECT") && (dialect !== "oracle" || !["WITH", "BY"].includes(word(T, i + 1)))) continue;
    // MySQL's ON DUPLICATE KEY UPDATE is a SET list.
    out.clause = w === "ON" && ["CONFLICT", "DUPLICATE"].includes(word(T, i + 1)) ? "UPSERT" : w === "UPDATE" && p === "KEY" ? "SET" : w;
    out.clauseBefore = p;
  }
  const last = word(T, k);
  if (isSign(T[k], ")")) {
    const open = openOf(T, k), f = T[open - 1];
    const owner = isName(f) ? f.upper : "";
    out.afterCall = open > start && ((owner !== "" && !NOT_A_NAME.has(owner) && !BEFORE_VALUE.has(owner) && owner !== "GROUP") || owner === "FILTER" || owner === "KEEP" || (owner === "GROUP" && word(T, open - 2) === "WITHIN"));
  }
  if (last === "NULLS" && ["IGNORE", "RESPECT"].includes(word(T, k - 1))) out.afterCall = true;
  out.listStart = beforeList(T, k) || distinctOn(T, k) || afterTop(T, k);
  out.sorted = out.clause === "ORDER" && !isNamePosition(T, k) && (last === "ASC" || last === "DESC" || ((last === "FIRST" || last === "LAST") && word(T, k - 1) === "NULLS"));
  // `AS x`, or a name right after a finished value, name or table.
  out.named = isName(T[k]) && !ENDS.has(last) && !isSign(T[k - 1], ".") && !endsType(T, k)
    && (word(T, k - 1) === "AS" || (endsValue(T, start, k - 1) && !afterTop(T, k - 1) && !distinctOn(T, k - 1)));
  return out;
}

/** Clauses whose grammar placeAt reads. */
const KNOWN_CLAUSES: ReadonlySet<Clause> = new Set<Clause>(["select", "from", "join", "on", "where", "groupBy", "having", "orderBy", "set", "update", "delete", "insertInto"]);

/** What an INSERT may go on with after its rows. */
export const AFTER_ROWS: Partial<Record<Dialect, readonly string[]>> = {
  pg: ["ON CONFLICT", "RETURNING"], cockroachDb: ["ON CONFLICT", "RETURNING"], sqlite: ["ON CONFLICT", "RETURNING"], duckDb: ["ON CONFLICT", "RETURNING"],
  mySql: ["ON DUPLICATE KEY UPDATE", "AS"], oracle: ["RETURNING"],
};

/** What can follow token `k` (the one before the word being typed) of the statement that starts at token `start`. */
export function followAt(T: readonly Token[], start: number, k: number, dialect: Dialect, clause: Clause): Follow {
  const written: string[] = [];
  for (let i = k; i >= start && written.length < 3; i--) {
    const w = word(T, i);
    if (!w) break;
    written.unshift(w);
  }
  const out: Follow = { written };
  // T-SQL `SET NOCOUNT ON`: a setting's word, the statement is complete.
  if (dialect === "tsql" && word(T, start) === "SET" && (word(T, k) === "ON" || word(T, k) === "OFF")) return out;
  // A trigger's or a table's own clauses (`ON t WHEN …`, `ORDER BY (a) TTL …`) are not a query's.
  if (word(T, start) === "CREATE" && !hasSelect(T, start, k)) return out;
  if (k < start || clause === "declare" || clause === "exec" || clause === "execArgs" || clause === "use") return out;
  const must = mustFollow(T, start, k, dialect, clause);
  if (must) return certainly({ ...out, state: "words", ...must }, T, start, k, dialect);
  const place = placeAt(T, start, k, dialect);
  if (!place) return out;

  if (isSign(T[k], "(")) {
    // The parentheses with a grammar of their own.
    const owner = place.call;
    // DuckDB takes the condition without WHERE.
    if (owner === "FILTER" && dialect === "duckDb") return { ...out, state: "value", place };
    if (owner === "FILTER") return { ...out, state: "words", words: ["WHERE"] };
    if (owner === "OVER") return { ...out, state: "words", words: ["PARTITION BY", "ORDER BY", "ROWS BETWEEN", "RANGE BETWEEN"] };
    if (owner === "GROUP" && word(T, k - 2) === "WITHIN") return { ...out, state: "words", words: ["ORDER BY"] };
  }
  const w = word(T, k);
  if (w === "INTERVAL") return out;
  if (!place.clause && place.call === null) return out;
  // AS OF TIMESTAMP |: the time comes.
  if (isAsOfWord(T, k)) return { ...out, state: "value", place };

  const value = w ? ((BEFORE_VALUE.has(w) || (SELECT_MODIFIERS.has(w) && beforeList(T, k))) && !isByAll(T, k)) || (w === "BY" && ["GROUP", "ORDER", "PARTITION", "CONNECT", "SIBLINGS"].includes(word(T, k - 1))) || (w === "NOT" && !endsValue(T, start, k - 1)) || w === "CASE" || (w === "IS" && dialect === "sqlite") || (w === "FOR" && (place.call === "PIVOT" || place.call === "UNPIVOT")) || (w === "JOIN" && word(T, k - 1) === "ARRAY")
    : T[k].kind === "operator" ? T[k].value !== "::" && T[k].value !== "." && !endsValue(T, start, k)
    : isSign(T[k], "(") || isSign(T[k], ",");
  const known = KNOWN_CLAUSES.has(clause);
  if (value || afterTop(T, k) || distinctOn(T, k)) {
    if (!known) return out;
    // In a list of tables or of names a value is not what starts.
    if (clause === "from" || clause === "join" || clause === "update" || clause === "delete" || clause === "insertInto") return out;
    return certainly({ ...out, state: "value", place }, T, start, k, dialect);
  }
  if (!endsValue(T, start, k)) return out;
  if (place.clause === "UPSERT" && isSign(T[k], ")")) return { ...out, state: "words", words: ["DO NOTHING", "DO UPDATE SET"] };
  // The rows of an INSERT are complete.
  if (place.clause === "VALUES" && place.insert && !place.merge && place.call === null && isSign(T[k], ")")) return { ...out, state: "words", words: dialect === "oracle" && ["ALL", "FIRST"].includes(word(T, start + 1)) ? ["INTO", "SELECT"] : AFTER_ROWS[dialect] ?? [] };
  if (place.clause === "INTO" && place.merge) return { ...out, state: "words", words: ["USING", "AS"] }; // MERGE INTO t |
  if (!known || ["VALUES", "INTO", "UPSERT"].includes(place.clause)) return out;
  return certainly({ ...out, state: "after", place }, T, start, k, dialect);
}

/** A SELECT stands between the statement's first token and token `k`. */
function hasSelect(T: readonly Token[], start: number, k: number): boolean {
  for (let i = start; i <= k; i++) if (word(T, i) === "SELECT") return true;
  return false;
}

/** The place, certain when the statement read forwards (recognise.ts) says the same. */
function certainly(f: Follow, T: readonly Token[], start: number, k: number, dialect: Dialect): Follow {
  // The inside of a call or a group has too many grammars of its own; a query's parentheses are read like a statement.
  const place = f.place ?? placeAt(T, start, k, dialect);
  if (!place || place.call !== null || f.objects) return f;
  const read = recognise(T, place.from, k, dialect);
  return read && read.state === f.state ? { ...f, certain: true, names: read.names } : f;
}

/** PostgreSQL `SELECT DISTINCT ON (…)` ends at `i`. */
function distinctOn(T: readonly Token[], i: number): boolean {
  if (!isSign(T[i], ")")) return false;
  const open = openOf(T, i);
  return open > 1 && word(T, open - 1) === "ON" && word(T, open - 2) === "DISTINCT";
}

/** The rest of a keyword whose first words are written already (`IS NOT NULL` after IS: NOT NULL); the whole one otherwise. */
export function missingWords(f: Follow, words: readonly string[]): readonly string[] {
  for (let n = Math.min(f.written.length, words.length - 1); n > 0; n--) {
    let same = true;
    for (let i = 0; i < n && same; i++) same = f.written[f.written.length - n + i] === words[i];
    if (same) return words.slice(n);
  }
  return words;
}

/** The keyword is written right before the cursor and cannot come twice (`UNION |`): an `END` after an `END` can. */
export const isWritten = (f: Follow, fit: Fit, words: readonly string[]): boolean =>
  fit !== "fits" && words.length <= f.written.length && words.every((w, i) => f.written[f.written.length - words.length + i] === w);

/** How an item suits the place: it can come there, it is unlikely to, or it cannot parse there by these rules. */
export type Fit = "fits" | "unlikely" | "cannot";

/** The words these rules know the place of: one of them in a wrong place cannot parse; any other is only unlikely. */
const PLACED = new Set([...CLAUSE_WORDS, ...CONDITION, ...CASE_WORDS, ...SORT, ...JOINS, ...SET_OPERATORS, "AS", "BY"]);
for (const w of ["INTO", "VALUES", "RETURNING", "OUTPUT", "ANY", "GLOBAL", "LIMIT", "OFFSET", "FETCH"]) PLACED.delete(w);

/** How a keyword suits the place. `words`: its words, upper case, the written ones taken off (missingWords). */
export function keywordFit(f: Follow, words: readonly string[]): Fit {
  if (f.state === undefined) return "fits";
  // `WHERE a = 1 |`: one comparison is whole, so IN, IS NULL or LIKE would compare its result (no engine's habit, and an
  // error on SQL Server and Oracle).
  if (f.state === "after" && f.place!.compared && CONDITION.has(words[0]) && !JOINERS.has(words[0])) return "unlikely";
  if (canFollow(f, words)) return "fits";
  if (f.state === "words") return "cannot";
  // Oracle 23 has boolean values.
  const p = f.place!;
  if ((p.update || p.remove) && !p.selected && ["LIMIT", "OFFSET", "FETCH", "FOR"].includes(words[0])) return "cannot";
  return PLACED.has(words[0]) && !(f.place!.dialect === "oracle" && CONDITION.has(words[0])) ? "cannot" : "unlikely";
}

const TABLE_KINDS: ReadonlySet<CompletionKind> = new Set<CompletionKind>(["table", "view", "cte", "tempTable", "synonym", "tableFunction", "schema", "database"]);

/** How anything but a keyword suits the place: a value or a name, never after a finished one nor for a compound's rest. */
export function itemFit(f: Follow, kind: CompletionKind): Fit {
  if (f.state === undefined || f.state === "value" || (f.state === "words" && f.objects && TABLE_KINDS.has(kind))) return "fits";
  return "cannot";
}

/** The item has no place in the list: never a keyword, and only where the whole statement was understood. */
export const isLeftOut = (f: Follow | undefined, fit: Fit, kind: CompletionKind): boolean => fit === "cannot" && kind !== "keyword" && f?.certain === true;

/**
 * The first key an item is ranked by at a known place: what continues the statement and starts with the word typed, then
 * another statement that does (SQL Server writes none of the `;`), then the same two matched inside, then what is unlikely,
 * then the names that do not fit, and last the keywords that cannot come there.
 */
export function followRank(fit: Fit, next: boolean, match: number, keyword = false): number {
  if (fit !== "fits") return fit === "unlikely" ? 4 : keyword ? 6 : 5;
  return (match === MATCH_PREFIX ? 0 : 2) + (next ? 1 : 0);
}

/** Whether a keyword can come at the place. `words`: its words, upper case, the written ones taken off (missingWords). */
export function canFollow(f: Follow, words: readonly string[]): boolean {
  const k = words[0];
  if (f.state === "words") return f.words!.some((w) => w === words.join(" "));
  if (f.state === "value") return valueWord(f.place!, k) || endsList(f, k);
  return f.state !== "after" || afterValue(f.place!, words);
}

const JOINERS = set("AND OR XOR");

/** A word that joins two queries, turns a table or goes on with a condition: across a blank line of SQL Server's, another statement is likelier. */
export const goesOn = (k: string): boolean => SET_OPERATORS.has(k) || k === "PIVOT" || k === "UNPIVOT" || (CONDITION.has(k) && !JOINERS.has(k));

/** A join before the cursor takes an ON there. */
const takesOn = (p: Place): boolean => p.openJoins > 0 && ["JOIN", "STRAIGHT_JOIN", "ON", "USING"].includes(p.clause)
  || (p.clause === "JOIN" && p.clauseBefore === "CROSS" && (p.dialect === "mySql" || p.dialect === "sqlite"));

/** DuckDB and ClickHouse: the list's last `,` is written, and the keyword is the clause after it (`SELECT a, b, FROM t`). */
export function endsList(f: Follow, k: string): boolean {
  const p = f.place;
  if (f.state !== "value" || !p?.comma || p.call !== null || (p.dialect !== "duckDb" && p.dialect !== "clickHouse")) return false;
  if (p.clause === "SELECT") return k === "FROM";
  return (p.clause === "GROUP" || p.clause === "ORDER") && (ORDER.get(k) ?? 0) > ORDER.get(p.clause)!;
}

/** A value can start with the keyword. */
function valueWord(p: Place, k: string): boolean {
  if (k === "ON") return p.distinct && (p.dialect === "pg" || p.dialect === "cockroachDb" || p.dialect === "duckDb" || p.dialect === "clickHouse"); // DISTINCT ON (a) b
  // `SELECT FROM t`: the columns are often written once their table is there.
  if (k === "FROM") return p.listStart;
  if (k === "WHEN") return p.inCase === "CASE"; // CASE |
  if (k === "WHERE") return p.call === "FILTER" && p.opened;
  if (!VALUE_WORDS.has(k)) return false;
  if (SELECT_ONLY.has(k)) return (p.clause === "SELECT" && p.call === null) || (k !== "TOP" && !!p.call);
  if (GROUP_ONLY.has(k)) return p.clause === "GROUP";
  // A query stands in parentheses only; MySQL's VALUES(col) in ON DUPLICATE KEY UPDATE alone.
  if (k === "SELECT" || k === "WITH") return p.opened && (p.call === "" || QUERY_OWNERS.has(p.call ?? ""));
  if (k === "VALUES") return p.dialect === "mySql" && p.insert;
  if (k === "PRIOR") return p.dialect === "oracle" && p.clause === "CONNECT";
  if (k === "INTERVAL") return p.dialect !== "tsql" && p.dialect !== "sqlite";
  return k !== "STRAIGHT_JOIN" || (p.dialect === "mySql" && p.clause === "SELECT");
}

/** The keyword can follow a finished value, name or table there. */
function afterValue(p: Place, words: readonly string[]): boolean {
  const k = words[0];
  // SQL Server and Oracle have no boolean values: AND, IN … stand in a condition only.
  const booleans = p.dialect !== "tsql" && p.dialect !== "oracle";
  const rank = ORDER.get(p.clause) ?? 0, mine = ORDER.get(k) ?? 0;

  if (p.inCase) {
    if (CONDITION.has(k)) return p.inCase === "WHEN" || booleans;
    switch (k) {
      case "WHEN": return p.inCase === "CASE" || p.inCase === "THEN";
      case "THEN": return p.inCase === "WHEN";
      case "ELSE": return p.inCase === "THEN";
      case "END": return p.inCase !== "WHEN" && p.inCase !== "CASE" && words.length === 1;
      default: return k === "COLLATE" || (p.afterCall && (k === "OVER" || k === "FILTER" || k === "WITHIN"));
    }
  }
  if (CASE_WORDS.has(k)) return p.merge && (k === "WHEN" || k === "THEN");
  if (p.merge) return !SORT.has(k) && (!mine || k === "WHERE"); // Oracle: UPDATE SET … WHERE

  if (p.call !== null && !(p.call === "FROM" || p.call === "JOIN")) {
    if (p.call === "CAST" || p.call === "TRY_CAST") return k === "AS" || CONDITION.has(k);
    if (SORT.has(k)) return p.ordered;
    if (CONDITION.has(k)) return true;
    if (p.call === "FILTER") return false;
    if (p.call === "OVER") return k === "ORDER" ? !p.ordered : k === "ROWS" || k === "RANGE" || k === "COLLATE";
    if (k === "FROM") return ["EXTRACT", "TRIM", "SUBSTRING", "SUBSTR", "OVERLAY"].includes(p.call);
    if (k === "GROUP") return p.call === "PIVOT"; // DuckDB's holds its own GROUP BY
    // ClickHouse names any value; DuckDB's `* REPLACE (f(x) AS x)`; Oracle's `PIVOT (… IN ('a' AS a`.
    if (k === "AS" && (p.dialect === "clickHouse" || p.pivotList || (p.call === "REPLACE" && p.dialect === "duckDb"))) return true;
    if (k === "FOR") return p.call === "PIVOT" || p.call === "UNPIVOT";
    if (p.call === "" || NOT_A_NAME.has(p.call) || BEFORE_VALUE.has(p.call)) return k === "COLLATE"; // (a, b), IN (…)
    return (k === "ORDER" && !p.ordered) || k === "SEPARATOR" || k === "COLLATE" || k === "AS" || k === "USING" || ((k === "OVER" || k === "FILTER" || k === "WITHIN") && p.afterCall);
  }

  const table = ["FROM", "JOIN", "STRAIGHT_JOIN", "APPLY", "UPDATE"].includes(p.clause);
  // T-SQL `DELETE FROM t FROM t JOIN …`: a second one.
  if (k === "FROM") return p.clause === "SELECT" || p.clause === "SET" || p.clause === "OUTPUT" || (p.dialect === "tsql" && p.remove && p.clause === "FROM" && p.froms < 2);
  if (k === "INTO") return p.clause === "SELECT" || p.clause === "OUTPUT" || p.clause === "RETURNING" || p.dialect === "mySql";
  // T-SQL `INSERT INTO t OUTPUT inserted.id |`; DuckDB and ClickHouse `FROM t |`.
  if (k === "SELECT" || k === "VALUES") return (p.clause === "OUTPUT" && p.insert) || (k === "SELECT" && p.clause === "FROM" && !p.selected && (p.dialect === "duckDb" || p.dialect === "clickHouse"));
  if (k === "SET") return p.update && p.clause !== "SET" && rank === 0;
  if (k === "AS") {
    // CockroachDB's AS OF SYSTEM TIME ends the FROM clause, after its last alias or join condition.
    if (words[1] === "OF" && p.dialect === "cockroachDb") return table || p.clause === "ON" || p.clause === "USING";
    if (p.named) return false;
    return (rank === 0 && p.clause !== "ON" && p.clause !== "SET") || p.dialect === "clickHouse"; // which names any value
  }
  // A window, a filter or an ordering of the call just closed.
  if (k === "OVER" || k === "FILTER" || k === "WITHIN") return p.afterCall;
  if (k === "PARTITION") return false;
  if (SORT.has(k)) return p.clause === "ORDER" && (k === "NULLS" || !p.sorted);
  if (CONDITION.has(k)) {
    if (k === "NOT" && words[1] === "INDEXED") return table;
    if (table || p.clause === "USING" || p.sorted || rank === 7 || (p.named && p.clause === "SELECT")) return false;
    return booleans || !["SELECT", "GROUP", "ORDER", "SET", "OUTPUT"].includes(p.clause);
  }
  // UPDATE and DELETE have no GROUP BY, HAVING, WINDOW or UNION; ORDER BY and LIMIT where the engine has them.
  if ((p.update || p.remove) && !p.selected) {
    if (["GROUP", "HAVING", "WINDOW", "QUALIFY"].includes(k) || SET_OPERATORS.has(k)) return false;
    if (k === "ORDER" || k === "LIMIT") return p.dialect === "mySql" || p.dialect === "sqlite" || p.dialect === "cockroachDb";
    if (k === "OFFSET" || k === "FETCH" || (k === "FOR" && words[1] === "UPDATE")) return false;
  }
  if (k === "RETURNING") return p.insert || p.update || p.remove;
  if (k === "USING") return takesOn(p) || (p.clause === "FROM" && (p.remove || words[1] === "SAMPLE"));
  if (k === "ON") {
    if (words[1] === "CLUSTER") return p.clause === "FROM" || p.clause === "UPDATE" || p.clause === "INTO";
    if (words[1] === "CONFLICT" || words[1] === "DUPLICATE") return p.insert && p.openJoins <= 0;
    return takesOn(p);
  }
  if (JOINS.has(k)) return (table && p.clause !== "UPDATE") || p.clause === "ON" || p.clause === "USING" || (p.clause === "UPDATE" && p.dialect === "mySql");
  // After ORDER BY or LIMIT a set operator needs parentheses around the query; ClickHouse's does not.
  if (SET_OPERATORS.has(k)) return rank < 6 || p.dialect === "clickHouse";
  // `WITH ROLLUP`, `WITH (NOLOCK)`; WITH alone starts a statement.
  if (k === "WITH") return words.length > 1;
  if (VALUE_WORDS.has(k)) return false;
  if (k === "GROUP" && p.clause === "HAVING") return p.dialect === "oracle" && !p.grouped; // Oracle takes the two in either order
  if (mine) return mine > rank || (mine === 7 && rank === 7) || (k === "CONNECT" || k === "START" ? rank <= 2 : false);
  return true;
}
