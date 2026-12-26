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
  RENAME UPDATE DELETE CLEAR ATTACH DETACH FREEZE FETCH MOVE REPLACE RESET REMOVE MATERIALIZE CHECK ASSUME DEFINER REFRESH EMPTY IDENTIFIED HOST GRANTEES FINAL DEDUPLICATE SYNC ASYNC PERMANENTLY SOURCE LAYOUT LIFETIME SET`);
/** Those of them behind which nothing has to come. */
const MAY_END = set("FIRST SYNC ASYNC FINAL POPULATE PERMANENTLY DEDUPLICATE TTL COMMENT SETTINGS DELETE IDENTIFIED");
const JOINS = set("LEFT RIGHT FULL INNER OUTER CROSS ANY ALL ASOF SEMI ANTI GLOBAL PASTE ARRAY JOIN");
/** Two words that are keywords wherever they stand together. */
const PAIRS = set(`NULLS_FIRST NULLS_LAST UNBOUNDED_PRECEDING UNBOUNDED_FOLLOWING CURRENT_ROW ROWS_BETWEEN RANGE_BETWEEN GROUPS_BETWEEN ROWS_UNBOUNDED RANGE_UNBOUNDED ROWS_CURRENT
  GROUPING_SETS RESPECT_NULLS IGNORE_NULLS UNION_ALL EXCEPT_ALL INTERSECT_ALL PARTITION_BY PRIMARY_KEY SAMPLE_BY
  IF_NOT IF_EXISTS NOT_EXISTS IF_EMPTY OR_REPLACE ON_CLUSTER INTO_TABLE IN_PARTITION KILL_QUERY KILL_MUTATION GRANT_OPTION QUERY_TREE
  REFRESH_EVERY REFRESH_AFTER`);
/** Behind a value: `group by a with totals`. */
const WITH_WORDS = set("TOTALS ROLLUP CUBE FILL TIES");
/** `add column`, `create table`, … in a statement that is no query. */
const VERBS = set("CREATE ALTER DROP ADD MODIFY RENAME CLEAR COMMENT MATERIALIZE ATTACH DETACH FREEZE UNFREEZE FETCH MOVE REPLACE TRUNCATE OPTIMIZE CHECK DESCRIBE DESC EXCHANGE UNDROP SHOW RESET REMOVE TEMPORARY MATERIALIZED LIVE WITH");
const OBJECTS = set(`TABLE TABLES COLUMN COLUMNS INDEX VIEW DATABASE DATABASES DICTIONARY DICTIONARIES PARTITION PART CONSTRAINT PROJECTION SETTING SETTINGS TTL QUERY COMMENT STATISTICS USER ROLE
  QUOTA POLICY PROFILE FUNCTION TEMPORARY MATERIALIZED LIVE WINDOW DISK VOLUME GRANTS PROCESSLIST CREATE GRANT NAMED ORDER`);

const isWord = (t: Token | undefined): boolean => !!t && (t.kind === "keyword" || t.kind === "ident");
const sign = (t: Token | undefined): string => (t && (t.kind === "punct" || t.kind === "operator") ? t.value : "");
/** What stands behind a value: nothing, a sign that is no bracket's beginning, or a word that goes on with the query. */
const endsValue = (next: Token | undefined): boolean => !next || (sign(next) !== "" && !["(", "[", "{"].includes(sign(next))) || (isWord(next) && ALWAYS.has(next.upper));
/** Whether token `i` of `T` is `name as`, or `name (a, b) as`: a query's name behind WITH. */
function queryNames(T: readonly Token[]): (i: number) => boolean {
  /** The bracket that closes each `(`; read once, since they may stand in one another. */
  let closing: Int32Array | undefined;
  const read = (): Int32Array => {
    const close = new Int32Array(T.length).fill(-1);
    let open: number[] = [];
    T.forEach((t, i) => {
      const s = sign(t);
      if (s === "(") open.push(i);
      else if (s === ")" && open.length) close[open.pop()!] = i;
      else if (s === ";") open = [];
    });
    return close;
  };
  return (i) => {
    if (sign(T[i + 1]) !== "(") return T[i + 1]?.upper === "AS";
    const end = (closing ??= read())[i + 1];
    return end >= 0 && T[end + 1]?.upper === "AS";
  };
}
/** Of the words that VERBS and OBJECTS hold, those that only go with some: `comment order by`, `materialized comment` are a column and a keyword. */
const goTogether = (a: string, b: string): boolean => VERBS.has(a) && OBJECTS.has(b) && (a !== "COMMENT" || b === "COLUMN") && (a !== "MATERIALIZED" || b === "VIEW") && a !== "CHECK"
  && (b !== "ORDER" || a === "MODIFY") && (b !== "COMMENT" || a === "MODIFY" || a === "REMOVE");
/** Whether `index` or `constraint` in a table's list of columns is the keyword: `index i a type minmax`, `constraint c check a > 1`. Else a column has that name. */
function namesPart(T: readonly Token[], i: number): boolean {
  if (T[i].upper === "CONSTRAINT") return ["CHECK", "ASSUME"].includes(T[i + 2]?.upper);
  // Behind the keyword stands the index's own name: `(index)`, `a, index)` and `index = 1` are the column.
  if (T[i].upper !== "INDEX" || !(isWord(T[i + 1]) || T[i + 1]?.kind === "qident")) return false;
  // No expression is longer; brackets that nothing closes would be read to the end from each of them.
  for (let k = i + 2, depth = 0; k < Math.min(T.length, i + 500); k++) {
    const s = sign(T[k]);
    if (s === ";" || (depth === 0 && (s === "," || s === ")"))) return false;
    if (s === "(") depth++;
    else if (s === ")") depth--;
    else if (depth === 0 && T[k].upper === "TYPE" && isWord(T[k]) && isWord(T[k + 1])) return true;
  }
  return false;
}
/** A tuple's element is read as a word and a number: `source.1` is `source` and `.1`. */
const touches = (t: Token, next: Token | undefined): boolean => next?.kind === "number" && next.start === t.end;
/** An interval's units, in every spelling. */
const UNITS = new Set([..."NANOSECOND MICROSECOND MILLISECOND SECOND MINUTE HOUR DAY WEEK MONTH QUARTER YEAR".split(" ").flatMap((u) => [u, `${u}S`, `SQL_TSI_${u}`]),
  ..."NS US MS S SS MI N H HH D DD WK WW M MM Q QQ YY YYYY".split(" ")]);
/** Behind them `interval` is a name: no interval is a table, a key or an interval's value. */
const NO_INTERVAL = set("TABLE VIEW DATABASE DICTIONARY COLUMN INDEX CONSTRAINT PROJECTION AFTER EXISTS INTO FROM JOIN BY KEY INTERVAL");
/** Whether INTERVAL at `i` has its value and a unit behind it: `interval n day`, `interval f(x) * 60 second`. Else a column or a table is named so: `interval String`, `interval desc`, `interval[1]`. */
function isInterval(T: readonly Token[], i: number): boolean {
  if (T[i + 1]?.kind === "string") return true; // may hold the unit: '1 day'
  // No such value is longer; brackets that nothing closes would be read to the end from each of them.
  for (let k = i + 1, depth = 0, operand = true; k < Math.min(T.length, i + 200); k++) {
    const s = sign(T[k]);
    if (["(", "[", "{"].includes(s)) { depth++; operand = false; }
    else if ([")", "]", "}"].includes(s)) { if (--depth < 0) return false; }
    else if (depth > 0) continue;
    else if ([".", "+", "-", "*", "/", "%", "::"].includes(s) || (!operand && ["DIV", "MOD"].includes(T[k].upper))) operand = true;
    else if (operand && s === "") operand = false;
    else if (!touches(T[k - 1], T[k])) return isWord(T[k]) && UNITS.has(T[k].upper);
  }
  return false;
}
const isNumber = (t: Token | undefined): boolean => t?.kind === "number" || t?.kind === "param" || sign(t) === "{";

/** ClickHouse: the words of `T` that are names. */
function clickHouseNames(T: readonly Token[]): Set<Token> {
  const names = new Set<Token>(), isQueryName = queryNames(T);
  /** The statement is a query, or was one from a SELECT on. */
  let query = false, selected = false, verb = "";
  /** FROM or JOIN is the last clause's word at each depth, so FINAL may follow. */
  let from: boolean[] = [false];
  /** The word before is a keyword. */
  let keyword = "";
  /** The last WITH begins a query. */
  let opens = false;
  /** `index i`, with the expression next. */
  let indexed = false;
  for (let i = 0; i < T.length; i++) {
    const t = T[i], prev = T[i - 1], next = T[i + 1], before = keyword, w = t.upper, expression = indexed;
    keyword = "";
    indexed = false;
    /** An index's name stands here, with its expression next: `add index if not exists i type type minmax`. `drop index i` has none. */
    const beforeExpression = !query && (before === "INDEX" ? T[i - 2]?.upper === "ADD" || ["(", ","].includes(sign(T[i - 2])) : before === "EXISTS" && T[i - 4]?.upper === "INDEX" && T[i - 5]?.upper === "ADD");
    if (!isWord(t)) {
      if (t.kind === "qident") indexed = beforeExpression;
      else if (sign(t) === ";") from = [false];
      else if (sign(t) === "(") from.push(false);
      else if (sign(t) === ")" && from.length > 1) from.pop();
      continue;
    }
    const first = !prev || sign(prev) === ";";
    // A value or a name begins here.
    const begins = expression || (before !== "" ? BEFORE_VALUE.has(before) || before === "TABLE" || (!query && BEFORE_NAME.has(before))
      : !first && ["(", ",", "[", "{"].includes(sign(prev)) || prev?.kind === "operator" && !["]", "}"].includes(sign(prev)) && !(sign(prev) === "*" && sign(T[i - 2]) === "."));
    /** A verb can stand here: not where a name has to (`drop column show settings …`), but among ALTER's actions and among rights. */
    const acts = !begins || (sign(prev) === "," && from.length === 1 && ["ALTER", "GRANT", "REVOKE"].includes(verb)) || (sign(prev) === "(" && verb === "ALTER") || (before === "EXISTS" && (i === 1 || sign(T[i - 2]) === ";"));
    const pair = (a: string, b: string) => PAIRS.has(`${a}_${b}`) || (JOINS.has(a) && a !== "JOIN" && JOINS.has(b) && (b === "JOIN" || JOINS.has(T[i + 2]?.upper ?? "") || a !== "ANY"));
    /** Behind these the word that follows tells: a table may be named `function`, and an INSERT's `outfile`. */
    const goesWith = (): boolean => (before === "WITH" && (opens ? w === "RECURSIVE" && isWord(next) && !isQueryName(i) : WITH_WORDS.has(w) && !isQueryName(i)))
      || (before === "TABLE" && w === "FUNCTION" && ["INSERT", "DESCRIBE", "DESC", "EXPLAIN"].includes(verb) && isWord(next) && sign(T[i + 2]) === "(")
      || (before === "CHECK" && verb === "CHECK" && (w === "TABLE" || w === "GRANT")) // else a constraint's expression
      || (before === "INTO" && w === "OUTFILE" && next?.kind === "string") || (!query && before === "TO" && (w === "TABLE" ? isWord(next) : (w === "DISK" || w === "VOLUME") && next?.kind === "string"));
    const paired = !(before === "WITH" && isQueryName(i)) && ((isWord(next) && (pair(w, next.upper) || (!query && acts && goTogether(w, next.upper)) || (!query && w === "DEPENDS" && next.upper === "ON"))) || (before !== "" && (pair(before, w) || (!query && goTogether(before, w) && !(w === "VIEW" && (from.length > 1 || verb === "ALTER"))) || goesWith())));
    const isKeyword = (): boolean => {
      if (sign(prev) === "." || sign(next) === ".") return false;
      if (touches(t, next) && !ALWAYS.has(w)) return false;
      if (first) return true;
      if (before === "AS") return w === "SELECT" || w === "WITH";
      if (before === "FORMAT" || before === "ENGINE") return w === "VALUES";
      if (before === "EXPLAIN") return true;
      if (ALWAYS.has(w) || paired) return true;
      if (begins) return (w === "INTERVAL" && !NO_INTERVAL.has(before) && !endsValue(next) && isInterval(T, i)) || (!query && !expression && ["(", ","].includes(sign(prev)) && namesPart(T, i));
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
    if (!isKeyword()) { names.add(t); indexed = beforeExpression; continue; }
    keyword = w;
    if (w === "WITH") opens = first || before === "AS" || before === "EXPLAIN" || sign(prev) === "(" || (verb === "INSERT" && !selected);
    selected = !first && (selected || w === "SELECT");
    if (first) query = ["SELECT", "WITH", "FROM", "INSERT", "EXPLAIN"].includes((verb = w));
    else if (w === "SELECT" || (w === "WITH" && (before === "AS" || sign(prev) === "("))) query ||= verb !== "GRANT" && verb !== "REVOKE";
    if (w === "FROM" || w === "JOIN") from[from.length - 1] = true;
    else if (["SELECT", "WHERE", "PREWHERE", "GROUP", "ORDER", "HAVING", "QUALIFY", "LIMIT", "ON", "USING"].includes(w)) from[from.length - 1] = false;
  }
  return names;
}

/** MySQL: a table's, a trigger's or a database's name stands behind them, whose case counts alike. */
const BEFORE_TABLE = set("FROM JOIN STRAIGHT_JOIN INTO UPDATE TABLE TABLES REFERENCES VIEW DATABASE SCHEMA TRIGGER");
/** The same for a statement's first word. */
const FIRST_BEFORE_TABLE = set("INSERT REPLACE UPDATE DELETE TRUNCATE DESCRIBE DESC EXPLAIN HANDLER USE");
/** Words that may stand between such a word and the name. */
const BETWEEN_TABLE = set("LOW_PRIORITY HIGH_PRIORITY DELAYED QUICK IGNORE IF NOT EXISTS TABLE TABLES INTO FROM ONLY");
/** The words behind such a word that are no table's name. */
const NO_TABLE = set("SELECT LATERAL OUTFILE DUMPFILE JSON_TABLE DUAL VALUES VALUE SET PARTITION WITH DELETE UPDATE INSERT REPLACE EXTENDED PARTITIONS FORMAT ANALYZE LIKE WHERE FOR");
/** A list of tables goes on behind a comma in these places. */
const LISTS_TABLES = set("FROM JOIN STRAIGHT_JOIN UPDATE TABLES DELETE USING TO TABLE VIEW");
/** Words that MySQL 8 reserves for its functions and frames; MariaDB and MySQL 5.7 take them for a name. */
const NEWLY_RESERVED = set("GROUPS SYSTEM RANK EMPTY LEAD LAG CUBE GROUPING");

/**
 * MySQL: a table's name and its alias compare exactly on a server with lower_case_table_names=0, Linux's default. Such a name may be one
 * of the words that MySQL 8 reserves, as MariaDB and MySQL 5.7 do not (`from groups`). It has to come out alike in every place of a script:
 * `create table handler` and `on HANDLER (a)` are two tables there.
 */
function mySqlNames(T: readonly Token[]): Set<Token> {
  const names = new Set<Token>(), reserved = reservedWords("mySql"), isQueryName = queryNames(T);
  /** The statement's first word, and words that it has shown so far. */
  let verb = "", seen = new Set<string>();
  /** A table's name is next; the word at this depth takes a list of them. */
  let expects = false, list: boolean[] = [false];
  /** Per depth: WITH stands before, and no query yet. */
  let ctes: boolean[] = [false];
  for (let i = 0; i < T.length; i++) {
    const t = T[i], prev = T[i - 1], next = T[i + 1], s = sign(t), w = t.upper;
    if (!isWord(t)) {
      if (s === ";") { verb = ""; seen = new Set(); list = [false]; ctes = [false]; }
      else if (s === "(") { list.push(false); ctes.push(false); }
      else if (s === ")" && list.length > 1) { list.pop(); ctes.pop(); }
      else if (s === "=") list[list.length - 1] = false;
      // `from (a, groups)`
      expects = (s === "," && list[list.length - 1]) || (s === "(" && expects);
      if (s === "(" && expects) list[list.length - 1] = true;
      continue;
    }
    // Beside a `.` every word is a name to the formatter. `a.groups`: the table is the second one.
    if (s === "" && sign(next) === "." && expects) { if (T[i + 2]) i += 2; expects = false; continue; }
    const first = verb === "", depth = ctes.length - 1;
    if (first) verb = w;
    if (ctes[depth] && (prev.upper === "WITH" || prev.upper === "RECURSIVE" || sign(prev) === ",") && isQueryName(i)) { names.add(t); continue; }
    ctes[depth] = w === "WITH" || (ctes[depth] && (w === "RECURSIVE" || w === "AS"));
    if (expects) {
      if (BETWEEN_TABLE.has(w) && isWord(next) && !(w !== "IF" && w !== "NOT" && reserved.has(next.upper) && !BETWEEN_TABLE.has(next.upper) && !NEWLY_RESERVED.has(next.upper))) { seen.add(w); continue; }
      expects = false;
      if (!NO_TABLE.has(w) && !(reserved.has(w) && !NEWLY_RESERVED.has(w))) { names.add(t); continue; }
    }
    const plain = !seen.has("SELECT"), create = plain && (verb === "CREATE" || verb === "DROP" || verb === "ALTER");
    expects = first ? FIRST_BEFORE_TABLE.has(w)
      : BEFORE_TABLE.has(w) || (w === "ON" && ((create && (seen.has("INDEX") || seen.has("TRIGGER"))) || verb === "GRANT" || verb === "REVOKE"))
      || (w === "USING" && verb === "DELETE" && isWord(next)) || (w === "LIKE" && create && verb === "CREATE" && seen.has("TABLE"))
      || (w === "TO" && plain && (verb === "RENAME" || (verb === "ALTER" && prev?.upper === "RENAME")));
    if (expects) list[list.length - 1] = first ? w === "DELETE" || w === "UPDATE" : LISTS_TABLES.has(w) && verb !== "ALTER" && !(verb === "CREATE" && w === "TABLE");
    else if (reserved.has(w) && !NEWLY_RESERVED.has(w) && !["AS", "READ", "WRITE", "LEFT", "RIGHT", "INNER", "OUTER", "CROSS", "NATURAL"].includes(w)) list[list.length - 1] = false;
    seen.add(w);
    if (expects || first) continue;
    // A name beside a comma or a bracket, behind AS, or before a word that goes on with the statement: a column, an alias.
    const free = NEWLY_RESERVED.has(w) ? !(isWord(next) && ["BETWEEN", "UNBOUNDED", "CURRENT"].includes(next.upper)) && next?.kind !== "number" : !reserved.has(w);
    if (free && sign(next) !== "(" && (sign(prev) === "," || sign(prev) === "(" || prev?.upper === "AS" || !next || [",", ")", ";"].includes(sign(next)) || (isWord(next) && reserved.has(next.upper)))) names.add(t);
  }
  return names;
}

/** The words of `T`, code tokens in order, that are names whose case counts on the engine; none on the engines that fold case or ignore it. */
export const namesIn = (T: readonly Token[], dialect: Dialect): ReadonlySet<Token> =>
  dialect === "clickHouse" ? clickHouseNames(T) : dialect === "mySql" ? mySqlNames(T) : new Set<Token>();
