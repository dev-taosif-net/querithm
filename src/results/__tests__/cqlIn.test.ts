// Phase D8 S7: "Copy as IN" on a Cassandra result. The column's type decides what is quoted, never the look of the value.
import { describe, expect, it } from "vitest";
import { Binary, Bool, DateDay, Float32, Float64, Int32, Int64, LargeUtf8, TimestampMicrosecond, Utf8, type DataType } from "apache-arrow";
import { cqlIn, cqlLiteral } from "../cqlIn";
import { ArrowResultSet } from "../model";
import { makeBatch } from "./fixtures";

function column(typeName: string, type: DataType, values: unknown[], more: Parameters<typeof makeBatch>[0] = [], meta: Record<string, string> = {}): ArrowResultSet {
  const rs = new ArrowResultSet(0);
  rs.append(makeBatch([{ name: "c", type, values, meta: { "q:typeName": typeName, ...meta } } as never, ...more]));
  rs.finish(false);
  return rs;
}
const literal = (typeName: string, type: DataType, value: unknown, meta?: Record<string, string>) => cqlLiteral(column(typeName, type, [value], [], meta), 0, 0);

describe("cqlLiteral", () => {
  const id = "8d4c2a10-6f1e-11ee-b962-0242ac120002";
  it.each([
    ["int", new Int32(), 7, "7"],
    ["bigint", new Int64(), 9007199254740993n, "9007199254740993"],
    ["counter", new Int64(), -3n, "-3"],
    ["double", new Float64(), 1.5, "1.5"],
    ["double", new Float64(), Infinity, "Infinity"],
    ["float", new Float32(), 0.1, "0.1"],
    ["uuid", new Utf8(), id, id],
    ["timeuuid", new Utf8(), id, id],
    ["duration", new Utf8(), "1mo2d3h", "1mo2d3h"],
    ["boolean", new Bool(), true, "true"],
    ["boolean", new Bool(), false, "false"],
    ["blob", new Binary(), new Uint8Array([0, 0xca, 0xfe]), "0x00cafe"],
    ["blob", new Binary(), new Uint8Array(0), "0x"],
  ])("%s is written bare", (typeName, type, value, text) => expect(literal(typeName, type, value)).toBe(text));

  it("numbers sent as exact text stay exact", () => {
    const big = "123456789012345678901234567890123456789012345678901234567890";
    expect(literal("varint", new Utf8(), big, { "q:numeric": "1" })).toBe(big);
    expect(literal("varint", new Utf8(), "9".repeat(400), { "q:numeric": "1" })).toBe("9".repeat(400));
    expect(literal("decimal", new Utf8(), "0.1000000000000000000000000000000000000001", { "q:numeric": "1" })).toBe("0.1000000000000000000000000000000000000001");
    expect(literal("decimal", new Utf8(), "0E-10", { "q:numeric": "1" })).toBe("0E-10");
  });

  it.each([["varint", "Varint"], ["decimal", "Decimal"], ["inet", "Inet"]])("an empty %s, which is not null, is written with its function", (typeName, name) =>
    expect(literal(typeName, new Utf8(), "")).toBe(`blobAs${name}(0x)`));
  it("an empty text is an ordinary one", () => expect(literal("text", new Utf8(), "")).toBe("''"));

  it.each(["1E+400", "-1E+400", "1E-400"])("a decimal outside a double's range (%s) has no literal", (text) =>
    expect(() => literal("decimal", new Utf8(), text, { "q:numeric": "1" })).toThrow(/^CQL has no literal for a decimal/));

  it.each([
    ["text", "it's", "'it''s'"],
    ["ascii", "a", "'a'"],
    ["text", "7", "'7'"], // looks like a number: the type is text
    ["text", id, `'${id}'`], // looks like a uuid
    ["text", "true", "'true'"],
    ["inet", "10.0.0.1", "'10.0.0.1'"],
    ["inet", "2001:db8::1", "'2001:db8::1'"],
    ["time", "08:12:54.123456789", "'08:12:54.123456789'"],
  ])("%s %s is quoted", (typeName, value, text) => expect(literal(typeName, new Utf8(), value)).toBe(text));

  it("a date is quoted, and a timestamp with its zone and three decimals", () => {
    expect(literal("date", new DateDay(), new Date("2026-12-24T00:00:00Z"))).toBe("'2026-12-24'");
    // The grid shows ".5": read as text the server would take that for 5 ms, and without a zone for its own local time.
    const rs = column("timestamp", new TimestampMicrosecond("UTC"), [Date.parse("2026-12-24T10:11:12.500Z"), Date.parse("1969-12-31T23:59:59.001Z")]);
    expect(rs.text(0, 0)).toBe("2026-12-24 10:11:12.5 +00:00");
    expect([0, 1].map((r) => cqlLiteral(rs, r, 0))).toEqual(["'2026-12-24T10:11:12.500+0000'", "'1969-12-31T23:59:59.001+0000'"]);
  });

  it.each(["list<int>", "set<text>", "map<text, int>", "tuple<int, text>", "vector<float, 3>", "address", "'org.example.Custom'"])("%s is refused with the reason", (typeName) =>
    expect(() => literal(typeName, new LargeUtf8(), "[1]")).toThrow(`Copy as IN takes single values, and the column c holds ${typeName}. Select other columns, or write the list yourself.`));

  it("a null is refused: CQL takes none in the list", () => expect(() => literal("text", new Utf8(), null)).toThrow("CQL takes no null in an IN list."));

  it("a value cut for the grid is refused, a long blob that is whole is not", () => {
    const cut = (typeName: string, type: DataType, value: unknown, flag: boolean) =>
      column(typeName, type, [value], [{ name: "c__truncated", type: new Bool(), values: [flag], meta: { "q:hidden": "1" } } as never]);
    expect(() => cqlLiteral(cut("text", new Utf8(), "x", true), 0, 0)).toThrow(/truncated/);
    expect(() => cqlLiteral(cut("blob", new Binary(), new Uint8Array(4), true), 0, 0)).toThrow(/truncated/);
    // The grid's own text stops at 64 bytes.
    expect(cqlLiteral(cut("blob", new Binary(), new Uint8Array(100).fill(1), false), 0, 0)).toBe(`0x${"01".repeat(100)}`);
  });

  it("a list goes row by row, and stops where a server would refuse the statement", () => {
    const pairs = column("int", new Int32(), [1, 2], [{ name: "d", type: new Utf8(), values: ["a", "b"], meta: { "q:typeName": "text" } } as never]);
    expect(cqlIn(pairs, [0, 1], [0, 1])).toBe("IN (1, 'a', 2, 'b')");
    const blobs = column("blob", new Binary(), [new Uint8Array(64 * 1024)]);
    const rows = (n: number) => Array.from({ length: n }, () => 0);
    expect(cqlIn(blobs, rows(127), [0])).toHaveLength(127 * (2 + 128 * 1024 + 2) - 2 + "IN ()".length);
    expect(() => cqlIn(blobs, rows(128), [0])).toThrow("This IN list is larger than 16 MB");
    // Three bytes a letter: under the limit in characters, over it as the server gets it.
    const bangla = column("text", new Utf8(), ["ক".repeat(60_000)]);
    expect(cqlIn(bangla, rows(90), [0])).toHaveLength(90 * 60_004 - 2 + "IN ()".length);
    expect(() => cqlIn(bangla, rows(100), [0])).toThrow("This IN list is larger than 16 MB");
  });
});
