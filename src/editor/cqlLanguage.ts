// Phase D8: the CQL highlighter and editor configuration, as the sidecar's CqlTokenizer reads the text: '' strings and
// $$ … $$ strings without escapes, "" names, `--` and `//` comments, block comments that do not nest, uuids, durations and
// 0x blobs as one constant each, `?` and `:name` markers. Unquoted names fold to lower case; keywords match in any case.
import type * as Monaco from "monaco-editor";

/** TIMESTAMP, COUNTER, LIST and the other type names are only in CQL_TYPES: a list colored as a keyword first would hide them. */
export const CQL_KEYWORDS = `ACCESS ADD AGGREGATE ALL ALLOW ALTER AND APPLY AS ASC AUTHORIZE BATCH BEGIN BY CALLED CLUSTER CLUSTERING
COLUMN COLUMNFAMILY COMPACT CONTAINS CREATE CUSTOM DATACENTERS DEFAULT DELETE DESC DESCRIBE DISTINCT DROP ENTRIES EXECUTE EXISTS FALSE
FILTERING FINALFUNC FROM FULL FUNCTION FUNCTIONS GRANT GROUP HASHED IF IN INDEX INFINITY INITCOND INPUT INSERT INTO IS JSON KEY KEYS
KEYSPACE KEYSPACES LANGUAGE LIKE LIMIT LOGIN MASKED MATERIALIZED MODIFY NAN NOLOGIN NORECURSIVE NOSUPERUSER NOT NULL OF ON OPTIONS OR
ORDER PARTITION PASSWORD PER PERMISSION PERMISSIONS PRIMARY RENAME REPLACE RETURNS REVOKE ROLE ROLES SCHEMA SELECT SELECT_MASKED SET
SFUNC STATIC STORAGE STYPE SUPERUSER TABLE TABLES TO TRIGGER TRUE TRUNCATE TTL TYPE TYPES UNLOGGED UNMASK UNSET UPDATE USE USER USERS
USING VALUES VIEW WHERE WITH`.split(/\s+/);

export const CQL_TYPES = `ascii bigint blob boolean counter date decimal double duration float frozen inet int list map smallint text time
timestamp timeuuid tinyint tuple uuid varchar varint vector`.split(/\s+/);

export const CQL_FUNCTIONS = `abs avg cast collection_avg collection_count collection_max collection_min collection_sum count current_date
current_time current_timestamp current_timeuuid currentdate currenttime currenttimestamp currenttimeuuid dateof exp from_json fromjson log
log10 map_keys map_values mask_default mask_hash mask_inner mask_null mask_outer mask_replace max max_timeuuid maxtimeuuid maxwritetime min
min_timeuuid mintimeuuid now round similarity_cosine similarity_dot_product similarity_euclidean sum to_date to_json to_timestamp
to_unix_timestamp todate tojson token totimestamp tounixtimestamp unixtimestampof writetime`.split(/\s+/);

/** A named marker: `:name` or `:"Name"`. */
const BIND = /:(?:[a-z]\w*|"(?:[^"]|"")+")/;

export function cqlLanguage(wordLists: Record<string, string[]>, words: unknown): Monaco.languages.IMonarchLanguage {
  return {
    defaultToken: "",
    ignoreCase: true,
    tokenPostfix: ".cql",
    ...wordLists,
    operators: [],
    tokenizer: {
      root: [{ include: "@value" }],
      // Everything but a map's own signs: a map's entries read their values with it too.
      value: [
        { include: "@comments" },
        [/[ \t\r\n]+/, "white"],
        [/'/, { token: "string.quote", next: "@string" }],
        [/\$\$/, { token: "string.quote", next: "@dollar" }],
        [/"/, { token: "identifier.quote", next: "@quoted" }],
        [/[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}(?![\w])/, "number"],
        [/0x[0-9a-f]*(?![\w])/, "number.hex"],
        // 1h30m, 2d12h, 500ms: a duration is one constant.
        [/(?:[0-9]+(?:mo|ms|us|ns|[ywdhms]))+(?![\w])/, "number"],
        [/[0-9]+(?:\.[0-9]*)?(?:e[+-]?[0-9]+)?/, "number"],
        [/\?/, "variable.bind"],
        // `: name` with a blank is a marker to the server too; here the ':' stays a sign, since nobody writes it.
        [BIND, "variable.bind"],
        [/[;,.:]/, "delimiter"],
        [/\{/, { token: "@brackets", next: "@entry" }],
        [/[()[\]}]/, "@brackets"],
        [/[a-z]\w*/, words],
        [/[<>!+-]=|[=*/%<>+-]/, "operator"],
      ],
      // A map's or type's entry `key: value`. The first ':' after a key is the separator, so `{'k':now()}` has no marker, and
      // `{:k: :v}` has two. `entry`: before the key; `key`: after its first token; `entryValue`: after the separator.
      entry: [
        { include: "@comments" },
        [/[ \t\r\n]+/, "white"],
        [/\}/, { token: "@brackets", next: "@pop" }],
        [BIND, { token: "variable.bind", switchTo: "@key" }],
        [/(?=[^])/, { token: "", switchTo: "@key" }],
      ],
      key: [
        [/:/, { token: "delimiter", switchTo: "@entryValue" }],
        [/,/, { token: "delimiter", switchTo: "@entry" }],
        [/\}/, { token: "@brackets", next: "@pop" }],
        { include: "@value" },
      ],
      entryValue: [
        [/,/, { token: "delimiter", switchTo: "@entry" }],
        [/\}/, { token: "@brackets", next: "@pop" }],
        { include: "@value" },
      ],
      comments: [
        [/--.*/, "comment"],
        [/\/\/.*/, "comment"],
        [/\/\*/, { token: "comment.quote", next: "@comment" }],
      ],
      // The first */ ends a comment, whatever was opened inside it.
      comment: [
        [/[^*]+/, "comment"],
        [/\*\//, { token: "comment.quote", next: "@pop" }],
        [/\*/, "comment"],
      ],
      string: [
        [/[^']+/, "string"],
        [/''/, "string"],
        [/'/, { token: "string.quote", next: "@pop" }],
      ],
      dollar: [
        [/[^$]+/, "string"],
        [/\$\$/, { token: "string.quote", next: "@pop" }],
        [/\$/, "string"],
      ],
      quoted: [
        [/[^"]+/, "identifier"],
        [/""/, "identifier"],
        [/"/, { token: "identifier.quote", next: "@pop" }],
      ],
    },
  } as Monaco.languages.IMonarchLanguage;
}

/** CQL: `//` also starts a line comment, but the toggle uses `--`; comments do not nest; [ ] are lists, { } sets, maps and types. */
export function cqlLanguageConfiguration(
  shared: Monaco.languages.LanguageConfiguration, autoClosingPairs: Monaco.languages.IAutoClosingPairConditional[],
): Monaco.languages.LanguageConfiguration {
  return {
    ...shared,
    autoClosingPairs: [...autoClosingPairs, { open: "{", close: "}" }],
    surroundingPairs: [...(shared.surroundingPairs ?? []), { open: "{", close: "}" }],
    brackets: [["{", "}"], ["[", "]"], ["(", ")"]],
    colorizedBracketPairs: [["(", ")"]],
  };
}
