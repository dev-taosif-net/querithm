// Phase D5 (hidden engine): the ClickHouse highlighter and editor configuration, as the sidecar's ClickHouseTokenizer reads
// the text: '' strings with backslash escapes, `` and "" names (backslash escapes too), $tag$ heredocs, {name:Type}
// parameters, nesting block comments, `--` and `# ` comments. Names are case-sensitive; keywords are not.
import type * as Monaco from "monaco-editor";

export const CLICKHOUSE_KEYWORDS = `ADD AFTER ALIAS ALL ALTER AND ANTI ANY ARRAY AS ASC ASOF ATTACH BETWEEN BOTH BY CASE CAST CHECK CLEAR CLUSTER CODEC
COLLATE COLUMN COMMENT CONSTRAINT CREATE CROSS CUBE DATABASE DATABASES DEDUPLICATE DEFAULT DELETE DESC DESCRIBE DETACH DICTIONARY
DISTINCT DROP ELSE END ENGINE EPHEMERAL EVENTS EXCEPT EXCHANGE EXISTS EXPLAIN FALSE FETCH FILL FINAL FIRST FOR FORMAT FREEZE FROM
FULL FUNCTION GLOBAL GRANT GROUP HAVING IF ILIKE IN INDEX INNER INSERT INTERPOLATE INTERSECT INTERVAL INTO IS JOIN KEY KILL LAST
LEFT LIKE LIMIT LIVE LOCAL MATERIALIZE MATERIALIZED MODIFY MOVE NOT NULL NULLS OFFSET ON OPTIMIZE OR ORDER OUTER OVER PARTITION
PASTE POPULATE PREWHERE PRIMARY PROJECTION QUALIFY QUERY RENAME REPLACE REVOKE RIGHT ROLLUP SAMPLE SELECT SEMI SET SETTINGS SHOW
STEP SYNC SYSTEM TABLE TABLES TEMPORARY THEN TIES TO TOP TOTALS TRUE TRUNCATE TTL UNDROP UNION UPDATE USE USING VALUES VIEW
WATCH WHEN WHERE WINDOW WITH`.split(/\s+/);

export const CLICKHOUSE_TYPES = `UInt8 UInt16 UInt32 UInt64 UInt128 UInt256 Int8 Int16 Int32 Int64 Int128 Int256 Float32 Float64 BFloat16 Decimal
Decimal32 Decimal64 Decimal128 Decimal256 Bool Boolean String FixedString UUID Date Date32 DateTime DateTime64 Time Time64 Enum8
Enum16 LowCardinality Nullable Array Tuple Map Nested JSON Dynamic Variant IPv4 IPv6 Point Ring LineString Polygon MultiPolygon
MultiLineString AggregateFunction SimpleAggregateFunction Nothing`.split(/\s+/);

export const CLICKHOUSE_FUNCTIONS = `count sum avg min max uniq uniqExact uniqCombined any anyLast argMin argMax groupArray groupUniqArray
quantile quantiles quantileExact median topK countIf sumIf avgIf now now64 today yesterday toDate toDate32 toDateTime toDateTime64
toStartOfDay toStartOfHour toStartOfMonth toStartOfWeek toStartOfInterval toYYYYMM toYYYYMMDD toYear toMonth toDayOfWeek dateDiff
dateAdd dateSub formatDateTime parseDateTimeBestEffort toString toFixedString toUInt8 toUInt32 toUInt64 toInt32 toInt64 toFloat64
toDecimal64 toDecimal128 toTypeName toUUID coalesce ifNull nullIf assumeNotNull if multiIf length empty notEmpty lower upper
substring position positionCaseInsensitive replaceAll replaceOne replaceRegexpAll trim trimBoth concat splitByChar splitByString
arrayJoin arrayMap arrayFilter arrayReduce arraySort has hasAll hasAny indexOf arrayElement arrayConcat range tuple tupleElement map
mapKeys mapValues JSONExtract JSONExtractString JSONExtractInt JSONExtractRaw round floor ceil abs sqrt exp log intDiv modulo rand
rand64 cityHash64 sipHash64 xxHash64 MD5 generateUUIDv4 row_number rank dense_rank lagInFrame leadInFrame numbers remote url file s3
dictGet currentDatabase currentUser version timezone`.split(/\s+/);

export function clickhouseLanguage(wordLists: Record<string, string[]>, words: unknown): Monaco.languages.IMonarchLanguage {
  return {
    defaultToken: "",
    // Keywords match in any case; type and function names are case-sensitive in ClickHouse, but coloring them in any case
    // only colors a word that would fail anyway.
    ignoreCase: true,
    tokenPostfix: ".clickhouse",
    ...wordLists,
    operators: [],
    tokenizer: {
      root: [
        { include: "@comments" },
        [/\s+/, "white"],
        // {name:Type}: a query parameter the server fills in (never text substitution).
        [/\{\s*[A-Za-z_][\w$]*\s*:[^}\n;]*\}/, "delimiter.bind"],
        [/\$([A-Za-z0-9_]*)\$/, { token: "string.quote", next: "@heredoc.$1" }],
        [/'/, { token: "string.quote", next: "@string" }],
        [/"/, { token: "identifier.quote", next: "@dquoted" }],
        [/`/, { token: "identifier.quote", next: "@backticked" }],
        [/0x[0-9a-f]+/i, "number.hex"],
        [/0b[01]+/, "number"],
        [/[0-9][0-9_]*(\.[0-9_]*)?([eE][+-]?[0-9]+)?/, "number"],
        [/\.[0-9]+([eE][+-]?[0-9]+)?/, "number"],
        [/[;,.]/, "delimiter"],
        [/[()[\]]/, "@brackets"],
        [/[A-Za-z_$][\w$]*/, words],
        [/->|::|\|\||==|!=|<>|<=|>=|[<>=!%&+\-*/|~^?:]/, "operator"],
      ],
      comments: [
        [/--.*/, "comment"],
        [/#[ !].*/, "comment"],
        [/\/\*/, { token: "comment.quote", next: "@comment" }],
      ],
      // ClickHouse block comments nest.
      comment: [
        [/[^/*]+/, "comment"],
        [/\/\*/, { token: "comment.quote", next: "@push" }],
        [/\*\//, { token: "comment.quote", next: "@pop" }],
        [/[/*]/, "comment"],
      ],
      string: [
        [/[^'\\]+/, "string"],
        [/\\./, "string.escape"],
        [/''/, "string"],
        [/'/, { token: "string.quote", next: "@pop" }],
      ],
      dquoted: [
        [/[^"\\]+/, "identifier"],
        [/\\./, "identifier"],
        [/""/, "identifier"],
        [/"/, { token: "identifier.quote", next: "@pop" }],
      ],
      backticked: [
        [/[^`\\]+/, "identifier"],
        [/\\./, "identifier"],
        [/``/, "identifier"],
        [/`/, { token: "identifier.quote", next: "@pop" }],
      ],
      heredoc: [
        [/\$([A-Za-z0-9_]*)\$/, { cases: { "$1==$S2": { token: "string.quote", next: "@pop" }, "@default": "string" } }],
        [/[^$]+/, "string"],
        [/\$/, "string"],
      ],
    },
  } as Monaco.languages.IMonarchLanguage;
}

/** ClickHouse: `#` also starts a line comment, but the toggle uses `--`; backticks quote names; `[ ]` build arrays and `{ }` maps. */
export function clickhouseLanguageConfiguration(shared: Monaco.languages.LanguageConfiguration): Monaco.languages.LanguageConfiguration {
  return {
    ...shared,
    autoClosingPairs: [...(shared.autoClosingPairs ?? []), { open: "`", close: "`", notIn: ["string", "comment"] }],
    surroundingPairs: [...(shared.surroundingPairs ?? []), { open: "`", close: "`" }],
    brackets: [
      ["[", "]"],
      ["(", ")"],
    ],
    colorizedBracketPairs: [["(", ")"]],
  };
}
