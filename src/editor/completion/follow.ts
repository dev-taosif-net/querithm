// What can come next in a query, read back over the tokens before the word being typed (CLAUDE.md §2: never a regex over
// SQL). A list offers only that: after a finished value, name or table the words that can follow it (never another value,
// WHEN outside a CASE, ON after WHERE); where a value starts no clause word; and after the first word of a compound
// (`GROUP |`, `IS |`, `LEFT |`) the rest of it, since accepting replaces the typed word only (`IS NU|` + `IS NULL` wrote
// `IS IS NULL`, found by the completion benchmark, ARCHITECTURE §14 #43). A place these rules do not know has no
// `state`, and the list is as it was.
import type { Dialect } from "../../ipc/contract";
import type { Token } from "./lexer";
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
  /** A new statement may start here without a `;` (complete.ts): its words are offered below what can follow. */
  nextStatement?: boolean;
  /** With `words`: a table may come instead (T-SQL `INSERT t`, `DELETE t`). */
  objects?: boolean;
  place?: Place;
}

/** What stands open before the word, at its own parenthesis level. */
interface Place {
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
const BEFORE_VALUE = set("SELECT DISTINCT ALL WHERE PREWHERE AND OR ON HAVING QUALIFY WHEN THEN ELSE BETWEEN LIKE ILIKE RLIKE REGEXP GLOB RETURNING PRIOR XOR DIV MOD");
/** Words that end a value or an item. Any other keyword before the cursor leaves the place unknown. */
const ENDS = set(`NULL TRUE FALSE UNKNOWN END ASC DESC FIRST LAST DEFAULT CURRENT_DATE CURRENT_TIME CURRENT_TIMESTAMP CURRENT_USER SYSDATE SYSTIMESTAMP ROWNUM LEVEL
  FINAL TOTALS ROLLUP CUBE FILL`);
/** Words that are never the name a value ends with, whatever the dialect's lexer calls them (Oracle reserves few). */
const NOT_A_NAME = set(`AS BY IN IS NOT EXISTS ANY SOME CASE FROM INTO JOIN APPLY SET VALUES USING UPDATE INSERT DELETE MERGE REPLACE WITH RECURSIVE MATERIALIZED
  LIMIT OFFSET FETCH ROWS ROW ONLY TOP PERCENT TIES INTERVAL CAST FOR OF OVER WITHIN FILTER TABLE LATERAL CONFLICT DO NOTHING COLLATE ESCAPE WINDOW OUTPUT
  UNBOUNDED PRECEDING FOLLOWING CURRENT RANGE GROUPS EXCLUDE SEPARATOR TO CREATE ALTER DROP TRUNCATE EXEC EXECUTE CALL DECLARE BEGIN IF WHILE RETURN OPTION
  SAMPLE TABLESAMPLE ARRAY PARTITION PIVOT UNPIVOT SETTINGS FORMAT MATCHED`);

const CONDITION = set("AND OR XOR IS IN LIKE ILIKE RLIKE REGEXP GLOB BETWEEN NOT SIMILAR");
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

/** How far back a place is read (tokens): past it, it is not known. */
const LOOK_BACK = 4096;

const isSign = (t: Token | undefined, v: string): boolean => !!t && (t.kind === "punct" || t.kind === "operator") && t.value === v;
const isName = (t: Token | undefined): boolean => !!t && (t.kind === "ident" || t.kind === "qident" || t.kind === "keyword");
/** The word of a token, upper case; "" for anything else, a delimited name and the last part of a dotted one. */
function word(T: readonly Token[], i: number): string {
  const t = T[i];
  return t && (t.kind === "ident" || t.kind === "keyword") && !isSign(T[i - 1], ".") ? t.upper : "";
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
  if (p === "INTERVAL" && (t.kind === "number" || (t.kind === "string" && grammar !== "pg" && grammar !== "duckDb"))) return words(grammar === "oracle" ? "DAY | HOUR | MINUTE | SECOND | MONTH | YEAR" : "DAY | HOUR | MINUTE | SECOND | MONTH | YEAR | WEEK | QUARTER");
  if (t.kind === "number") {
    if (p === "FIRST" || p === "NEXT") return word(T, k - 2) === "FETCH" ? words("ROWS ONLY") : undefined;
    if (frame(T, k)) return words("PRECEDING | FOLLOWING");
    if (p === "OFFSET" && (grammar === "tsql" || grammar === "oracle")) return words("ROWS");
  }
  if (clause === "unknown" && word(T, start) === "WITH" && afterCteName(T, start, k)) return words("AS");
  // PL/SQL and PL/pgSQL `FOR r |`.
  if (p === "FOR" && k === start + 1 && isName(t) && (grammar === "oracle" || grammar === "pg")) return words("IN");
  if (p === "WINDOW" && isName(t) && k > start + 1 && inQuery()) return words("AS");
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
      return endsValue(T, start, k - 1) ? words(grammar === "pg" || grammar === "duckDb" || grammar === "clickHouse" ? "IN | LIKE | ILIKE | BETWEEN" : "IN | LIKE | BETWEEN") : undefined;
    case "UNION":
      return words(grammar === "duckDb" ? "ALL | SELECT | ALL BY NAME | BY NAME | DISTINCT" : grammar === "oracle" || grammar === "tsql" || grammar === "sqlite" ? "ALL | SELECT" : "ALL | SELECT | DISTINCT");
    case "BY": return grammar === "duckDb" && (p === "UNION" || (p === "ALL" && word(T, k - 2) === "UNION")) ? words("NAME") : undefined;
    case "NAME": return grammar === "duckDb" && p === "BY" && ["UNION", "ALL"].includes(word(T, k - 2)) ? words("SELECT | FROM") : undefined;
    case "INTERSECT": case "EXCEPT":
      if (w === "EXCEPT" && isSign(T[k - 1], "*")) return undefined; // ClickHouse * EXCEPT (a)
      return words(grammar === "pg" || grammar === "duckDb" ? "SELECT | ALL" : "SELECT");
    case "MINUS": return grammar === "oracle" ? words("SELECT") : undefined;
    case "ALL": case "DISTINCT": return SET_OPERATORS.has(p) ? words(grammar === "duckDb" ? "SELECT | BY NAME | FROM" : "SELECT") : undefined;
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
    case "FETCH": return (expression || joins) && inQuery() ? words("FIRST | NEXT") : undefined;
    case "SYSTEM": return p === "OF" && dialect === "cockroachDb" ? words("TIME") : undefined;
    case "WITHIN": return endsValue(T, start, k - 1) ? words("GROUP") : undefined;
    case "DUPLICATE": return p === "ON" ? words("KEY UPDATE") : undefined;
    case "KEY": return p === "DUPLICATE" ? words("UPDATE") : undefined;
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
      if (clause === "groupBy" && grammar === "tsql") return words("ROLLUP | CUBE");
      if (clause === "groupBy" && (grammar === "mySql" || grammar === "clickHouse")) return words(grammar === "mySql" ? "ROLLUP" : "TOTALS | ROLLUP | CUBE");
      return clause === "orderBy" && grammar === "clickHouse" ? words("FILL") : undefined;
    case "FOR":
      return (clause === "where" || clause === "orderBy") && (grammar === "pg" || grammar === "mySql" || grammar === "oracle") ? words(grammar === "oracle" ? "UPDATE" : grammar === "pg" ? "UPDATE | SHARE | NO KEY UPDATE | KEY SHARE" : "UPDATE | SHARE") : undefined;
    case "ON": {
      // An upsert's ON: after the values or the query of an INSERT, never after a JOIN's table.
      const at = p === "DISTINCT" ? undefined : around();
      if (!at?.insert || at.merge || at.call !== null || at.clause === "JOIN" || at.clause === "STRAIGHT_JOIN") return undefined;
      return grammar === "mySql" ? words("DUPLICATE KEY UPDATE") : grammar === "pg" || grammar === "sqlite" || grammar === "duckDb" ? words("CONFLICT") : undefined;
    }
    // Not a constraint's `UNIQUE ON CONFLICT REPLACE` (SQLite).
    case "CONFLICT": return p === "ON" && around()?.insert ? words(grammar === "pg" ? "DO NOTHING | ON CONSTRAINT" : "DO NOTHING | DO UPDATE SET") : undefined;
    // MERGE … WHEN [NOT] MATCHED THEN UPDATE SET …
    case "WHEN": return inMerge() ? words("MATCHED | NOT MATCHED") : undefined;
    case "MATCHED":
      if ((p !== "WHEN" && p !== "NOT") || !inMerge()) return undefined;
      return words(p === "NOT" && (grammar === "tsql" || grammar === "pg") ? "THEN | AND | BY SOURCE | BY TARGET" : "THEN | AND");
    case "THEN": return inMerge() ? words(grammar === "oracle" ? "UPDATE SET | INSERT" : "UPDATE SET | INSERT | DELETE") : undefined;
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

/** What can follow IS. */
const IS_REST: Partial<Record<Dialect, string>> = {
  tsql: "NULL | NOT NULL | DISTINCT FROM | NOT DISTINCT FROM", oracle: "NULL | NOT NULL", clickHouse: "NULL | NOT NULL | NOT DISTINCT FROM",
  mySql: "NULL | NOT NULL | TRUE | FALSE | NOT TRUE | NOT FALSE",
  pg: "NULL | NOT NULL | TRUE | FALSE | NOT TRUE | NOT FALSE | DISTINCT FROM | NOT DISTINCT FROM",
  duckDb: "NULL | NOT NULL | TRUE | FALSE | NOT TRUE | NOT FALSE | DISTINCT FROM | NOT DISTINCT FROM",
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
      if (t.value === "]") return true;
      return t.value === "*" && (isSign(T[i - 1], ".") || isSign(T[i - 1], ",") || isSign(T[i - 1], "(") || SELECT_ONLY.has(word(T, i - 1)) || word(T, i - 1) === "SELECT" || afterTop(T, i - 1));
    case "ident": case "keyword": {
      const w = word(T, i);
      if (w === "" || ENDS.has(w) || isByAll(T, i)) return true;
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
  const out: Place = { clause: "", clauseBefore: "", update: false, merge: false, insert: false, remove: false, selected: false, pivotList: false, inCase: "", call: null, opened: isSign(T[k], "("), ordered: false, named: false, afterCall: false, listStart: false, sorted: false, dialect };
  let parens = 0, ends = 0, inner = "";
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
      break;
    }
    if (parens > 0) continue;
    const w = word(T, i);
    if (!w) continue;
    const p = word(T, i - 1);
    if (w === "END") ends++;
    else if (w === "CASE") { if (ends > 0) ends--; else if (!out.inCase) out.inCase = inner || "CASE"; }
    else if (CASE_WORDS.has(w) && ends === 0 && !inner) inner = w;
    if (w === "ORDER") out.ordered = true;
    if (w === "SELECT") out.selected = true;
    // A verb, not the function REPLACE(…) or the hint of an INNER MERGE JOIN.
    if (w === "MERGE" && word(T, i + 1) !== "JOIN") out.merge = true;
    if ((w === "INSERT" || w === "REPLACE" || w === "UPSERT") && !isSign(T[i + 1], "(")) out.insert = true;
    if (w === "DELETE") out.remove = true;
    if (w === "UPDATE" && p !== "FOR" && p !== "KEY" && p !== "DO") out.update = true;
    if (out.clause || !CLAUSE_WORDS.has(w)) continue;
    // A FROM, GROUP or UPDATE that is part of something else, and a word an AS makes a label.
    if ((w === "FROM" && p === "DISTINCT" && word(T, i - 2) !== "SELECT") || (w === "GROUP" && p === "WITHIN") || (w === "UPDATE" && p === "FOR") || (w === "ON" && p === "DISTINCT") || (p === "AS" && w !== "SELECT" && w !== "UPDATE")) continue;
    // Oracle's START and CONNECT are clause words only there and only with their second word.
    if ((w === "START" || w === "CONNECT") && (dialect !== "oracle" || !["WITH", "BY"].includes(word(T, i + 1)))) continue;
    // MySQL's ON DUPLICATE KEY UPDATE is a SET list.
    out.clause = w === "ON" && ["CONFLICT", "DUPLICATE"].includes(word(T, i + 1)) ? "UPSERT" : w === "UPDATE" && p === "KEY" ? "SET" : w;
    out.clauseBefore = p;
  }
  const last = word(T, k);
  if (isSign(T[k], ")")) {
    const open = openOf(T, k), f = T[open - 1];
    out.afterCall = open > start && isName(f) && f.end === T[open].start && !NOT_A_NAME.has(f.upper) && !BEFORE_VALUE.has(f.upper);
  }
  out.listStart = last === "SELECT" || ((last === "DISTINCT" || last === "ALL") && word(T, k - 1) === "SELECT");
  out.sorted = out.clause === "ORDER" && (last === "ASC" || last === "DESC" || last === "FIRST" || last === "LAST");
  // `AS x`, or a name right after a finished value, name or table.
  out.named = isName(T[k]) && !ENDS.has(last) && !isSign(T[k - 1], ".") && word(T, k - 2) !== "INTERVAL" && (word(T, k - 1) === "AS" || endsValue(T, start, k - 1));
  return out;
}

/** Clauses whose grammar placeAt reads. */
const KNOWN_CLAUSES: ReadonlySet<Clause> = new Set<Clause>(["select", "from", "join", "on", "where", "groupBy", "having", "orderBy", "set", "update", "delete", "insertInto"]);

/** What an INSERT may go on with after its rows. */
const AFTER_ROWS: Partial<Record<Dialect, readonly string[]>> = {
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
  if (k < start || clause === "declare" || clause === "exec" || clause === "execArgs" || clause === "use") return out;
  const must = mustFollow(T, start, k, dialect, clause);
  if (must) return { ...out, state: "words", ...must };
  const place = placeAt(T, start, k, dialect);
  if (!place) return out;

  if (isSign(T[k], "(")) {
    // The parentheses with a grammar of their own.
    const owner = place.call;
    if (owner === "FILTER") return { ...out, state: "words", words: ["WHERE"] };
    if (owner === "OVER") return { ...out, state: "words", words: ["PARTITION BY", "ORDER BY", "ROWS BETWEEN", "RANGE BETWEEN"] };
    if (owner === "GROUP" && word(T, k - 2) === "WITHIN") return { ...out, state: "words", words: ["ORDER BY"] };
  }
  const w = word(T, k);
  if (w === "INTERVAL") return out;
  if (!place.clause && place.call === null) return out;

  const value = w ? (BEFORE_VALUE.has(w) && !isByAll(T, k)) || (w === "BY" && ["GROUP", "ORDER", "PARTITION", "CONNECT", "SIBLINGS"].includes(word(T, k - 1))) || (w === "NOT" && !endsValue(T, start, k - 1)) || w === "CASE" || (w === "IS" && dialect === "sqlite") || (w === "JOIN" && word(T, k - 1) === "ARRAY")
    : T[k].kind === "operator" ? T[k].value !== "::" && T[k].value !== "." && !endsValue(T, start, k)
    : isSign(T[k], "(") || isSign(T[k], ",");
  const known = KNOWN_CLAUSES.has(clause);
  if (value || afterTop(T, k) || distinctOn(T, k)) {
    if (!known) return out;
    // In a list of tables or of names a value is not what starts.
    if (clause === "from" || clause === "join" || clause === "update" || clause === "delete" || clause === "insertInto") return out;
    return { ...out, state: "value", place };
  }
  if (!endsValue(T, start, k)) return out;
  if (place.clause === "UPSERT" && isSign(T[k], ")")) return { ...out, state: "words", words: ["DO NOTHING", "DO UPDATE SET"] };
  // The rows of an INSERT are complete.
  if (place.clause === "VALUES" && place.insert && !place.merge && place.call === null && isSign(T[k], ")")) return { ...out, state: "words", words: AFTER_ROWS[dialect] ?? [] };
  if (!known || ["VALUES", "INTO", "UPSERT"].includes(place.clause)) return out;
  return { ...out, state: "after", place };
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

/** Whether a keyword can come at the place. `words`: its words, upper case, the written ones taken off (missingWords). */
export function canFollow(f: Follow, words: readonly string[]): boolean {
  const k = words[0];
  if (f.state === "words") return f.words!.some((w) => w === words.join(" "));
  if (f.state === "value") return valueWord(f.place!, k);
  return f.state !== "after" || afterValue(f.place!, words);
}

/** A value can start with the keyword. */
function valueWord(p: Place, k: string): boolean {
  // `SELECT FROM t`: the columns are often written once their table is there.
  if (k === "FROM") return p.listStart;
  if (k === "WHEN") return p.inCase === "CASE"; // CASE |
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
      default: return k === "COLLATE";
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
    // ClickHouse names any value; DuckDB's `* REPLACE (f(x) AS x)`; Oracle's `PIVOT (… IN ('a' AS a`.
    if (k === "AS" && (p.dialect === "clickHouse" || p.pivotList || (p.call === "REPLACE" && p.dialect === "duckDb"))) return true;
    if (k === "FOR") return p.call === "PIVOT" || p.call === "UNPIVOT";
    if (p.call === "" || NOT_A_NAME.has(p.call) || BEFORE_VALUE.has(p.call)) return k === "COLLATE"; // (a, b), IN (…)
    return (k === "ORDER" && !p.ordered) || k === "SEPARATOR" || k === "COLLATE" || k === "AS" || k === "USING" || ((k === "OVER" || k === "FILTER" || k === "WITHIN") && p.afterCall);
  }

  const table = ["FROM", "JOIN", "STRAIGHT_JOIN", "APPLY", "UPDATE"].includes(p.clause);
  if (k === "FROM") return p.clause === "SELECT" || p.clause === "SET" || p.clause === "OUTPUT";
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
  if (k === "ON") {
    if (words[1] === "CONFLICT" || words[1] === "DUPLICATE") return p.insert;
    return (p.clause === "JOIN" && !["CROSS", "NATURAL", "ARRAY", "POSITIONAL"].includes(p.clauseBefore)) || p.clause === "STRAIGHT_JOIN";
  }
  if (JOINS.has(k)) return (table && p.clause !== "UPDATE") || p.clause === "ON" || p.clause === "USING" || (p.clause === "UPDATE" && p.dialect === "mySql");
  // After ORDER BY or LIMIT a set operator needs parentheses around the query; ClickHouse's does not.
  if (SET_OPERATORS.has(k)) return rank < 6 || p.dialect === "clickHouse";
  // `WITH ROLLUP`, `WITH (NOLOCK)`; WITH alone starts a statement.
  if (k === "WITH") return words.length > 1;
  if (VALUE_WORDS.has(k)) return false;
  if (mine) return mine > rank || (mine === 7 && rank === 7) || (k === "CONNECT" || k === "START" ? rank <= 2 : false);
  return true;
}
