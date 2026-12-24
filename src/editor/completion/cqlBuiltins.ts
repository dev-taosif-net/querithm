// Cassandra's native functions by the server version that has them, for tier 1 (the sidecar's Data/cassandra.json, which
// cqlBuiltins.test.ts holds this list to). The server lists only user functions, so its version is all there is to go by.

/**
 * `until`: the first version that removed the function or deprecated it for another name; it is not offered from there on,
 * as tier 2 does not. `()` after a name: it takes no argument.
 */
export const CQL_BUILTINS: readonly { since: string; until?: string; names: string }[] = [
  { since: "4.0", names: `avg cast count max min now() sum token ttl uuid() writetime` },
  { since: "4.0", until: "5.0", names: `asciiAsBlob bigintAsBlob blobAsAscii blobAsBigint blobAsBoolean blobAsDate blobAsDecimal blobAsDouble blobAsDuration blobAsFloat blobAsInet blobAsInt
blobAsSmallint blobAsText blobAsTime blobAsTimestamp blobAsTimeuuid blobAsTinyint blobAsUuid blobAsVarchar blobAsVarint booleanAsBlob currentDate()
currentTime() currentTimestamp() currentTimeUUID() dateAsBlob dateOf decimalAsBlob doubleAsBlob durationAsBlob floatAsBlob fromJson inetAsBlob
intAsBlob maxTimeuuid minTimeuuid smallintAsBlob textAsBlob timeAsBlob timestampAsBlob timeuuidAsBlob tinyintAsBlob toDate toJson toTimestamp
toUnixTimestamp unixTimestampOf uuidAsBlob varcharAsBlob varintAsBlob` },
  { since: "4.1", names: `floor` },
  { since: "5.0", names: `abs ascii_as_blob bigint_as_blob blob_as_ascii blob_as_bigint blob_as_boolean blob_as_date blob_as_decimal blob_as_double blob_as_duration
blob_as_float blob_as_inet blob_as_int blob_as_smallint blob_as_text blob_as_time blob_as_timestamp blob_as_timeuuid blob_as_tinyint blob_as_uuid
blob_as_varchar blob_as_varint boolean_as_blob collection_avg collection_count collection_max collection_min collection_sum current_date()
current_time() current_timestamp() current_timeuuid() date_as_blob decimal_as_blob double_as_blob duration_as_blob exp float_as_blob from_json
inet_as_blob int_as_blob log log10 map_keys map_values mask_default mask_hash mask_inner mask_null mask_outer mask_replace max_timeuuid maxwritetime
min_timeuuid round similarity_cosine similarity_dot_product similarity_euclidean smallint_as_blob text_as_blob time_as_blob timestamp_as_blob
timeuuid_as_blob tinyint_as_blob to_date to_json to_timestamp to_unix_timestamp uuid_as_blob varchar_as_blob varint_as_blob` },
];

/** [major, minor] of a server's version text ("Apache Cassandra 5.0.9", "4.1.12"), or null. */
function lineOf(version: string | undefined): [number, number] | null {
  const m = /^(\d{1,3})\.(\d{1,3})/.exec((version ?? "").slice((version ?? "").lastIndexOf(" ") + 1));
  return m && [Number(m[1]), Number(m[2])];
}

const notAfter = (a: [number, number], b: [number, number]): boolean => a[0] < b[0] || (a[0] === b[0] && a[1] <= b[1]);
const OLDEST: [number, number] = [4, 0];
const byLine = new Map<string, readonly string[]>();

/** The names a server of `version` runs, as they are written there; the newest version's for an unknown one. */
export function cqlBuiltins(version: string | undefined): readonly string[] {
  const line = lineOf(version), server = line && (notAfter(line, OLDEST) ? OLDEST : line), key = server ? server.join(".") : "";
  let names = byLine.get(key);
  if (!names) {
    names = CQL_BUILTINS.filter((b) => (!server || notAfter(lineOf(b.since)!, server)) && !(b.until && (!server || notAfter(lineOf(b.until)!, server)))).flatMap((b) => b.names.split(/\s+/));
    byLine.set(key, names);
  }
  return names;
}

/** The type `vector` came with 5.0. */
export function hasVectors(version: string | undefined): boolean {
  const line = lineOf(version);
  return !line || line[0] >= 5;
}

/** Functions only a select list can hold: aggregates, and what is known about a stored value. */
export const CQL_SELECTION_ONLY: ReadonlySet<string> = new Set(["count", "min", "max", "sum", "avg", "ttl", "writetime", "maxwritetime"]);
