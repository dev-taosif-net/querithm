// Format: which words of a statement are names, for the engines where a name's case counts. sql-formatter writes every word it knows
// in one case, wherever it stands: ClickHouse's `select name from s` came out as `SELECT NAME FROM S`, which reads another column or
// none. ClickHouse reserves next to nothing, so only the place of a word tells. A keyword taken for a name keeps its own case, which
// changes nothing; a name taken for a keyword breaks the statement. So a word is a name unless its place shows a keyword.
import type { Dialect } from "../ipc/contract";
import { reservedWords } from "./completion/keywords";
import type { Token } from "./completion/lexer";

const set = (words: string): Set<string> => new Set(words.trim().split(/\s+/));

/** Words that begin or go on with a query, whatever stands around them, but for `.` and AS. */
const ALWAYS = set(`SELECT DISTINCT FROM WHERE PREWHERE HAVING QUALIFY AND OR NOT IN BY ON JOIN INNER OUTER CROSS UNION INTERSECT EXCEPT CASE WHEN THEN
  ELSE BETWEEN IS NULL LIKE ILIKE INTO USING WITH TRUE FALSE AS`);
/** The same behind a value or a name only: where a value begins, they are names (`select start, end, desc from t`). */
const BEHIND_VALUE = set("END ASC DESC ORDER GROUP LIMIT DIV MOD GLOBAL");
/** A value or a name begins behind them. */
const BEFORE_VALUE = set(`SELECT DISTINCT WHERE PREWHERE HAVING QUALIFY AND OR NOT ON BY WHEN THEN ELSE CASE BETWEEN IN LIKE ILIKE FROM JOIN INTO USING AS WITH LIMIT
  OFFSET FORMAT SETTINGS SAMPLE WINDOW OVER INTERVAL DIV MOD REGEXP`);
/** The same in a statement that is no query. */
const BEFORE_NAME = set(`TABLE VIEW DATABASE DICTIONARY FUNCTION COLUMN INDEX CONSTRAINT PROJECTION CLUSTER TO AFTER DEFAULT ALIAS MATERIALIZED EPHEMERAL ENGINE TTL
  EXISTS USER ROLE POLICY QUOTA PROFILE PARTITION PART TYPE CHECK ASSUME UPDATE STATISTICS GRANULARITY SETTING COMMENT KEY CODEC REPLICA FOR TABLES DESCRIBE`);
/** Behind a value or a name, in a statement that is no query: `a String default 1 comment 'x'`, `… ) engine = Memory`. */
const GOES_ON = set(`DEFAULT MATERIALIZED ALIAS EPHEMERAL CODEC TTL COMMENT ENGINE TYPE GRANULARITY AFTER FIRST PRIMARY PARTITION SAMPLE SETTINGS POPULATE TO ADD MODIFY DROP
  RENAME UPDATE DELETE CLEAR ATTACH DETACH FREEZE FETCH MOVE REPLACE RESET REMOVE MATERIALIZE DEFINER REFRESH EMPTY IDENTIFIED HOST GRANTEES FINAL DEDUPLICATE SYNC ASYNC PERMANENTLY SOURCE LAYOUT LIFETIME SET`);
/** Those of them behind which nothing has to come. */
const MAY_END = set("FIRST SYNC ASYNC FINAL POPULATE PERMANENTLY DEDUPLICATE TTL COMMENT SETTINGS DELETE IDENTIFIED");
const JOINS = set("LEFT RIGHT FULL INNER OUTER CROSS ANY ALL ASOF SEMI ANTI GLOBAL PASTE ARRAY JOIN");
/** Two words that are keywords wherever they stand together. */
const PAIRS = set(`NULLS_FIRST NULLS_LAST UNBOUNDED_PRECEDING UNBOUNDED_FOLLOWING CURRENT_ROW ROWS_BETWEEN RANGE_BETWEEN GROUPS_BETWEEN ROWS_UNBOUNDED RANGE_UNBOUNDED ROWS_CURRENT
  WITH_TOTALS WITH_ROLLUP WITH_CUBE WITH_FILL WITH_TIES WITH_RECURSIVE GROUPING_SETS RESPECT_NULLS IGNORE_NULLS UNION_ALL EXCEPT_ALL INTERSECT_ALL PARTITION_BY PRIMARY_KEY SAMPLE_BY
  IF_NOT IF_EXISTS NOT_EXISTS IF_EMPTY OR_REPLACE ON_CLUSTER INTO_OUTFILE INTO_TABLE TABLE_FUNCTION IN_PARTITION KILL_QUERY KILL_MUTATION GRANT_OPTION QUERY_TREE
  REFRESH_EVERY REFRESH_AFTER DEPENDS_ON`);
/** `add column`, `create table`, … in a statement that is no query. */
const VERBS = set("CREATE ALTER DROP ADD MODIFY RENAME CLEAR COMMENT MATERIALIZE ATTACH DETACH FREEZE UNFREEZE FETCH MOVE REPLACE TRUNCATE OPTIMIZE CHECK DESCRIBE DESC EXCHANGE UNDROP SHOW TO RESET REMOVE TEMPORARY MATERIALIZED LIVE WITH");
const OBJECTS = set(`TABLE TABLES COLUMN COLUMNS INDEX VIEW DATABASE DATABASES DICTIONARY DICTIONARIES PARTITION PART CONSTRAINT PROJECTION SETTING SETTINGS TTL QUERY COMMENT STATISTICS USER ROLE
  QUOTA POLICY PROFILE FUNCTION TEMPORARY MATERIALIZED LIVE WINDOW DISK VOLUME GRANTS PROCESSLIST CREATE GRANT NAMED ORDER`);

const isWord = (t: Token | undefined): boolean => !!t && (t.kind === "keyword" || t.kind === "ident");
const sign = (t: Token | undefined): string => (t && (t.kind === "punct" || t.kind === "operator") ? t.value : "");
/** What stands behind a value: nothing, a sign that is no bracket's beginning, or a word that goes on with the query. */
const endsValue = (next: Token | undefined): boolean => !next || (sign(next) !== "" && !["(", "[", "{"].includes(sign(next))) || (isWord(next) && ALWAYS.has(next.upper));
const isNumber = (t: Token | undefined): boolean => t?.kind === "number" || t?.kind === "param" || sign(t) === "{";

/** ClickHouse: the words of `T` that are names. */
function clickHouseNames(T: readonly Token[]): Set<Token> {
  const names = new Set<Token>();
  /** The statement is a query, or was one from a SELECT on. */
  let query = false, verb = "";
  /** FROM or JOIN is the last clause's word at each depth, so FINAL may follow. */
  let from: boolean[] = [false];
  /** The word before is a keyword. */
  let keyword = "";
  for (let i = 0; i < T.length; i++) {
    const t = T[i], prev = T[i - 1], next = T[i + 1], before = keyword, w = t.upper;
    keyword = "";
    if (!isWord(t)) {
      if (sign(t) === ";") from = [false];
      else if (sign(t) === "(") from.push(false);
      else if (sign(t) === ")" && from.length > 1) from.pop();
      continue;
    }
    const first = !prev || sign(prev) === ";";
    const pair = (a: string, b: string) => PAIRS.has(`${a}_${b}`) || (JOINS.has(a) && JOINS.has(b) && (b === "JOIN" || JOINS.has(T[i + 2]?.upper ?? "") || a !== "ANY")) || (!query && VERBS.has(a) && OBJECTS.has(b));
    const paired = (isWord(next) && pair(w, next.upper)) || (before !== "" && pair(before, w));
    // A value or a name begins here.
    const begins = before !== "" ? BEFORE_VALUE.has(before) || (!query && BEFORE_NAME.has(before)) : !first && ["(", ",", "[", "{"].includes(sign(prev)) || prev?.kind === "operator" && !["]", "}"].includes(sign(prev));
    const isKeyword = (): boolean => {
      if (sign(prev) === "." || sign(next) === ".") return false;
      if (first) return true;
      if (before === "AS") return w === "SELECT" || w === "WITH";
      if (before === "FORMAT" || before === "ENGINE") return w === "VALUES";
      if (before === "EXPLAIN") return true;
      if (ALWAYS.has(w) || paired) return true;
      if (begins) return w === "INTERVAL" && !endsValue(next);
      if (before !== "" && !["NULL", "TRUE", "FALSE", "END", "ASC", "DESC", "FINAL", "FIRST", "LAST"].includes(before)) return BEHIND_VALUE.has(w);
      if (BEHIND_VALUE.has(w)) return true;
      switch (w) {
        case "FINAL": return query ? from[from.length - 1] : true;
        case "FORMAT": return isWord(next) && !(ALWAYS.has(next.upper) && next.upper !== "NULL");
        case "SETTINGS": return isWord(next) && sign(T[i + 2]) === "=";
        case "SAMPLE": case "OFFSET": case "STEP": case "STALENESS": return isNumber(next);
        case "TO": if (query) return isNumber(next) || next?.kind === "string"; break; // WITH FILL FROM 1 TO 10
        case "WINDOW": return isWord(next) && T[i + 2]?.upper === "AS";
        case "OVER": return sign(next) === "(" || (isWord(next) && !ALWAYS.has(next.upper));
        case "FILTER": return sign(prev) === ")" && sign(next) === "(";
        case "INTERPOLATE": return sign(next) === "(";
        case "PRECEDING": case "FOLLOWING": return prev.kind === "number";
        case "COLLATE": case "REGEXP": return next?.kind === "string";
        case "VALUES": return verb === "INSERT" && sign(next) === "(";
      }
      return !query && GOES_ON.has(w) && (!endsValue(next) || sign(next) === "=" || MAY_END.has(w));
    };
    if (!isKeyword()) { names.add(t); continue; }
    keyword = w;
    if (first) query = ["SELECT", "WITH", "FROM", "INSERT", "EXPLAIN"].includes((verb = w));
    else if (w === "SELECT") query ||= verb !== "GRANT" && verb !== "REVOKE";
    if (w === "FROM" || w === "JOIN") from[from.length - 1] = true;
    else if (["SELECT", "WHERE", "PREWHERE", "GROUP", "ORDER", "HAVING", "QUALIFY", "LIMIT", "ON", "USING"].includes(w)) from[from.length - 1] = false;
  }
  return names;
}

/** Words that stand between such a word and the table's name. */
const BEFORE_TABLE = set("FROM JOIN STRAIGHT_JOIN INTO UPDATE TABLE");
const NO_TABLE = set("SELECT LATERAL IF IGNORE LOW_PRIORITY HIGH_PRIORITY DELAYED OUTFILE DUMPFILE JSON_TABLE DUAL TABLE VALUES SET PARTITION");

/**
 * MySQL: a table's name and its alias compare exactly on a server with lower_case_table_names=0, Linux's default. Such a name may be one
 * of the words that MySQL 8 reserves, as MariaDB and MySQL 5.7 do not (`from groups`).
 */
function mySqlNames(T: readonly Token[]): Set<Token> {
  const names = new Set<Token>(), reserved = reservedWords("mySql");
  for (let i = 1; i < T.length; i++) {
    const t = T[i], prev = T[i - 1], next = T[i + 1];
    if (!isWord(t) || sign(prev) === ";") continue;
    if (isWord(prev) && !names.has(prev) && BEFORE_TABLE.has(prev.upper)) { if (!NO_TABLE.has(t.upper)) names.add(t); }
    else if (!reserved.has(t.upper) && sign(next) !== "(" && (sign(prev) === "," || sign(prev) === "(" || prev.upper === "AS" || !next || [",", ")", ";"].includes(sign(next)) || (isWord(next) && reserved.has(next.upper)))) names.add(t);
  }
  return names;
}

/** The words of `T`, code tokens in order, that are names whose case counts on the engine; none on the engines that fold case or ignore it. */
export const namesIn = (T: readonly Token[], dialect: Dialect): ReadonlySet<Token> =>
  dialect === "clickHouse" ? clickHouseNames(T) : dialect === "mySql" ? mySqlNames(T) : new Set<Token>();
