// What kind of value a column holds, from the type text of the snapshot (`numeric(14,2)`, `Nullable(DateTime64(3))`), so a
// list can put the columns that fit a comparison or an argument first. A type these tables do not know has no family, and
// nothing is concluded from it. Read on the type's own words, never on SQL text.
import type { Dialect } from "../../ipc/contract";

export type Family = "number" | "text" | "date" | "bool" | "uuid" | "json" | "binary";

const words = (family: Family, s: string): [string, Family][] => s.trim().split(/\s+/).map((w) => [w, family]);

/** Type words that mean the same on every engine that has them. */
const COMMON: ReadonlyMap<string, Family> = new Map([
  ...words("number", `INT INTEGER BIGINT SMALLINT TINYINT MEDIUMINT INT1 INT2 INT3 INT4 INT8 INT16 INT32 INT64 INT128 INT256 HUGEINT UHUGEINT UINTEGER UBIGINT
    USMALLINT UTINYINT UINT8 UINT16 UINT32 UINT64 UINT128 UINT256 SERIAL BIGSERIAL SMALLSERIAL DECIMAL DEC NUMERIC NUMBER FIXED FLOAT FLOAT4 FLOAT8 FLOAT32 FLOAT64
    REAL DOUBLE DECIMAL32 DECIMAL64 DECIMAL128 DECIMAL256 MONEY SMALLMONEY BINARY_FLOAT BINARY_DOUBLE BINARY_INTEGER PLS_INTEGER`),
  ...words("text", `CHAR CHARACTER VARCHAR VARCHAR2 NVARCHAR NVARCHAR2 NCHAR BPCHAR TEXT NTEXT TINYTEXT MEDIUMTEXT LONGTEXT CLOB NCLOB STRING FIXEDSTRING CITEXT NAME
    SYSNAME ENUM ENUM8 ENUM16`),
  ...words("date", "DATE DATE32 TIME TIMETZ TIMESTAMP TIMESTAMPTZ TIMESTAMP_S TIMESTAMP_MS TIMESTAMP_NS DATETIME DATETIME2 DATETIME64 SMALLDATETIME DATETIMEOFFSET"),
  ...words("bool", "BOOL BOOLEAN"),
  ...words("uuid", "UUID UNIQUEIDENTIFIER"),
  ...words("json", "JSON JSONB"),
  ...words("binary", "BYTEA BYTES BLOB TINYBLOB MEDIUMBLOB LONGBLOB BINARY VARBINARY RAW IMAGE ROWVERSION"),
]);

/** Where an engine means something else by a word. */
const OWN: Partial<Record<Dialect, ReadonlyMap<string, Family | undefined>>> = {
  tsql: new Map([["BIT", "bool"], ["TIMESTAMP", "binary"]]), // a row version
  mySql: new Map([["YEAR", "date"]]),
  oracle: new Map([["LONG", "text"]]),
  cql: new Map([["VARINT", "number"], ["COUNTER", "number"], ["ASCII", "text"], ["TIMEUUID", "uuid"]]),
};

/** Families by type text, per engine: a schema has few types and many columns. The text is the server's, so the memo is bounded. */
const FAMILIES: Partial<Record<Dialect, Map<string, Family | undefined>>> = {};

/** The family of a column's type; undefined when it is not known (a user's type, an array, a struct). */
export function typeFamily(type: string | null | undefined, dialect: Dialect): Family | undefined {
  if (!type) return undefined;
  const memo = (FAMILIES[dialect] ??= new Map());
  let f = memo.get(type);
  if (f === undefined && !memo.has(type)) {
    f = readFamily(type, dialect);
    if (memo.size >= 2_000) memo.clear();
    memo.set(type, f);
  }
  return f;
}

function readFamily(type: string, dialect: Dialect): Family | undefined {
  let t = type.trim().toUpperCase();
  for (;;) { // ClickHouse: what the wrapper holds
    const inner = t.startsWith("NULLABLE(") ? 9 : t.startsWith("LOWCARDINALITY(") ? 15 : 0;
    if (!inner || !t.endsWith(")")) break;
    t = t.slice(inner, -1).trim();
  }
  if (!t || t.endsWith("]")) return undefined;
  let end = 0;
  while (end < t.length && (t[end] === "_" || (t[end] >= "A" && t[end] <= "Z") || (t[end] >= "0" && t[end] <= "9"))) end++;
  const word = t.slice(0, end);
  if (dialect === "oracle" && word === "LONG" && t.slice(end).trim() === "RAW") return "binary";
  if (dialect === "mySql" && word === "TINYINT" && t.slice(end).trimStart().startsWith("(1)")) return "bool"; // BOOLEAN's own spelling there
  const own = OWN[dialect];
  if (own?.has(word)) return own.get(word);
  const known = COMMON.get(word);
  if (known !== undefined || dialect !== "sqlite") return known;
  // SQLite takes any word and gives it an affinity by what it contains (datatype3.html §3.1).
  if (t.includes("INT")) return "number";
  if (t.includes("CHAR") || t.includes("CLOB") || t.includes("TEXT")) return "text";
  if (t.includes("REAL") || t.includes("FLOA") || t.includes("DOUB")) return "number";
  return undefined;
}

/** Families often compared though they are not the same: 0 / 1 flags, ids and JSON kept as text. SQLite has no date type: its dates are text. */
const NEAR = new Set(["bool|number", "text|uuid", "json|text"]);

/** Whether values of two families fit each other: true, false, or undefined where that cannot be said. */
export function fits(a: Family | undefined, b: Family | undefined, dialect: Dialect): boolean | undefined {
  if (a === undefined || b === undefined) return undefined;
  if (a === b) return true;
  const pair = a < b ? `${a}|${b}` : `${b}|${a}`;
  return NEAR.has(pair) || (dialect === "sqlite" && pair === "date|text") ? undefined : false;
}

/** A built-in's arguments: a letter each (n number, t text, d date or time, j JSON, `.` anything); the last one stands for the rest. */
const ARGUMENTS: ReadonlyMap<string, string> = new Map(Object.entries({
  n: "SUM SUMIF AVG AVGIF TOTAL STDDEV STDDEV_POP STDDEV_SAMP STDEV STDEVP VARIANCE VAR VARP VAR_POP VAR_SAMP MEDIAN ABS ROUND CEIL CEILING FLOOR SQRT CBRT POWER POW EXP LN LOG LOG2 LOG10 SIGN MOD",
  t: "UPPER LOWER UCASE LCASE TRIM LTRIM RTRIM BTRIM INITCAP REVERSE LEN LENGTH CHAR_LENGTH CHARACTER_LENGTH CHARINDEX PATINDEX INSTR LOCATE REPLACE REGEXP_REPLACE STARTSWITH LOWERUTF8 UPPERUTF8 LENGTHUTF8",
  tn: "SUBSTRING SUBSTR LEFT RIGHT", ttn: "SPLIT_PART SUBSTRING_INDEX", tnt: "LPAD RPAD",
  d: "YEAR QUARTER MONTH WEEK DAY DAYOFWEEK DAYOFMONTH DAYOFYEAR WEEKDAY DAYNAME MONTHNAME HOUR MINUTE SECOND LAST_DAY EOMONTH DATE_FORMAT DATE_ADD DATE_SUB ADDDATE SUBDATE AGE JULIANDAY UNIXEPOCH UNIX_TIMESTAMP MONTHS_BETWEEN TOYYYYMM TOYYYYMMDD TODATE TOSTARTOFYEAR TOSTARTOFQUARTER TOSTARTOFMONTH TOSTARTOFWEEK TOSTARTOFDAY TOSTARTOFHOUR TOSTARTOFMINUTE TOMONDAY TOYEAR TOMONTH TOHOUR FORMATDATETIME",
  dn: "ADD_MONTHS", ".d": "DATE_TRUNC DATE_PART DATEPART DATENAME EXTRACT TIMESTAMPDIFF DATE_DIFF", ".nd": "DATEADD TIMESTAMPADD",
  "j.": "JSON_VALUE JSON_QUERY JSON_EXTRACT JSON_EXTRACT_STRING JSON_UNQUOTE JSON_MODIFY JSONB_SET JSON_SET JSON_EXTRACT_PATH_TEXT JSONB_EXTRACT_PATH_TEXT JSONB_ARRAY_ELEMENTS JSON_ARRAY_ELEMENTS JSON_LENGTH",
}).flatMap(([args, names]) => names.split(" ").map((n): [string, string] => [n, args])));
const LETTER: Readonly<Record<string, Family | undefined>> = { n: "number", t: "text", d: "date", j: "json" };

/** The built-ins whose arguments are known here, of every engine. */
export const namesWithArguments = (): string[] => [...ARGUMENTS.keys()];

/** The family a built-in's argument takes; undefined when it takes any, or the function is not in the table. */
export function argumentFamily(name: string, argument: number, dialect: Dialect): Family | undefined {
  // DATEDIFF names its unit first, but for MySQL's, which takes two dates.
  const args = name === "DATEDIFF" ? (dialect === "mySql" ? "d" : ".d") : name === "DATETRUNC" ? ".d" : ARGUMENTS.get(name);
  return args === undefined ? undefined : LETTER[args[Math.min(argument, args.length - 1)]];
}

/** Aggregates of a quantity: a key is a number and adding keys up says nothing. */
const OF_QUANTITY = new Set("SUM SUMIF AVG AVGIF TOTAL STDDEV STDDEV_POP STDDEV_SAMP STDEV STDEVP VARIANCE VAR VARP VAR_POP VAR_SAMP MEDIAN".split(" "));
export const aggregatesQuantity = (name: string): boolean => OF_QUANTITY.has(name);

/** Functions over the rows of a group, and over a window: none stands in WHERE, ON, GROUP BY or the value of a SET. */
const OF_ROWS = new Set([...OF_QUANTITY, ...`COUNT COUNT_BIG COUNTIF MIN MAX ANY_VALUE ARRAY_AGG STRING_AGG GROUP_CONCAT LISTAGG JSON_AGG JSONB_AGG JSON_ARRAYAGG JSON_OBJECTAGG
  BOOL_AND BOOL_OR EVERY BIT_AND BIT_OR ROW_NUMBER RANK DENSE_RANK PERCENT_RANK CUME_DIST NTILE LAG LEAD FIRST_VALUE LAST_VALUE NTH_VALUE`.split(/\s+/)]);
/** SQLite's max(a, b) and min(a, b) are functions of one row as well. */
export const isOfRows = (name: string, dialect: Dialect): boolean => OF_ROWS.has(name) && !(dialect === "sqlite" && (name === "MAX" || name === "MIN"));
