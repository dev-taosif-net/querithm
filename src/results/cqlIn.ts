// "Copy as IN" for CQL (Phase D8 S7). CQL compares a column only with a literal of its own type, so quoting whatever is
// not a number, as the other engines allow, writes a uuid, a duration or a blob the server refuses. The column's type
// decides, never the look of the value.
import { DIALECTS } from "../engines";
import type { ArrowResultSet } from "./model";

const quoted = DIALECTS.cql.stringLiteral;

/** Types whose value is written as the grid shows it. */
const BARE = new Set(["tinyint", "smallint", "int", "bigint", "varint", "counter", "float", "double", "decimal", "uuid", "timeuuid", "duration"]);
const QUOTED = new Set(["text", "ascii", "varchar", "inet", "date", "time"]);

/** Types whose empty value (no bytes, not null) reaches the grid as an empty text, and what writes it (§5.4). A server takes no empty time or duration. */
const EMPTY = new Map([["varint", "blobAsVarint(0x)"], ["decimal", "blobAsDecimal(0x)"], ["inet", "blobAsInet(0x)"]]);

/** The largest request a Cassandra server takes unless it is set otherwise (native_transport_max_frame_size, 16 MiB). */
const MAX_LIST_BYTES = 16 * 1024 * 1024;

const HEX = Array.from({ length: 256 }, (_, b) => b.toString(16).padStart(2, "0"));

export const CUT_IN_LIST = "IN clauses cannot copy truncated cells: the grid holds only their start. Open the cell to read the full value.";

/** The IN clause of the cells of `rows` × `cols`. Throws with the reason when a cell has no literal, or the list is larger than a server takes. */
export function cqlIn(rs: ArrowResultSet, rows: number[], cols: number[]): string {
  const literals: string[] = [];
  let chars = 0;
  for (const r of rows) {
    for (const c of cols) {
      const literal = cqlLiteral(rs, r, c);
      if ((chars += literal.length + 2) > MAX_LIST_BYTES) throw tooLarge();
      literals.push(literal);
    }
  }
  const list = `IN (${literals.join(", ")})`;
  // A character is one byte or more, so the loop has bounded the text that is encoded here.
  if (new TextEncoder().encode(list).length > MAX_LIST_BYTES) throw tooLarge();
  return list;
}

const tooLarge = () => new Error("This IN list is larger than 16 MB, more than a Cassandra server takes in one statement by default. Select fewer cells.");

/** Cassandra reads a decimal literal as a double first: one outside a double's range has no literal. */
function outsideDouble(text: string): boolean {
  const n = Number(text);
  return !Number.isFinite(n) || (n === 0 && /[1-9]/.test(text.replace(/e.*$/i, "")));
}

/** The CQL literal of one cell for an IN list. Throws with the reason when the cell has none. */
export function cqlLiteral(rs: ArrowResultSet, row: number, column: number): string {
  const { name, typeName, field } = rs.columns[column];
  const known = BARE.has(typeName) || QUOTED.has(typeName) || typeName === "boolean" || typeName === "blob" || typeName === "timestamp";
  if (!known) throw new Error(`Copy as IN takes single values, and the column ${name} holds ${typeName}. Select other columns, or write the list yourself.`);
  const raw = rs.raw(row, field);
  if (raw === null) throw new Error("CQL takes no null in an IN list. Select only cells that hold a value.");
  if (rs.isTruncated(row, column)) throw new Error(CUT_IN_LIST);
  if (typeName === "boolean") return raw ? "true" : "false";
  if (typeName === "blob") {
    let text = "0x";
    for (const b of raw as Uint8Array) text += HEX[b];
    return text;
  }
  // With its zone: without one the server reads it in its own.
  if (typeName === "timestamp") return quoted(new Date(Number(raw)).toISOString().replace(/Z$/, "+0000"));
  const text = rs.text(row, column)!;
  if (text === "" && EMPTY.has(typeName)) return EMPTY.get(typeName)!;
  if (typeName === "decimal" && outsideDouble(text)) throw new Error(`CQL has no literal for a decimal as large or as small as this one in the column ${name}. Bind it as a value instead.`);
  return BARE.has(typeName) ? text : quoted(text);
}
