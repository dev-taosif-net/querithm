import { describe, expect, it } from "vitest";
import { ENGINES } from "../../../engines";
import type { Engine } from "../../../ipc/contract";
import { base64ToBytes, byteSize, bytesToBase64, hexDump, hexLiteral, hexToBytes, sniffImage, viewerKind } from "../detect";

const text = { kind: "text" as const, typeName: "nvarchar" };

describe("viewerKind", () => {
  it("follows the column type first", () => {
    expect(viewerKind({ kind: "text", typeName: "json" }, "not json", "mssql")).toBe("json");
    expect(viewerKind({ kind: "text", typeName: "jsonb" }, null, "mssql")).toBe("json");
    expect(viewerKind({ kind: "text", typeName: "xml" }, "plain", "mssql")).toBe("xml");
    expect(viewerKind({ kind: "binary", typeName: "varbinary" }, null, "mssql")).toBe("binary");
  });
  it("sniffs objects, arrays and markup in text columns by their first and last characters", () => {
    expect(viewerKind(text, '  {"a": 1}\n', "mssql")).toBe("json");
    expect(viewerKind(text, "[1, 2]", "mssql")).toBe("json");
    expect(viewerKind(text, "﻿<root/>", "mssql")).toBe("xml");
    expect(viewerKind(text, "{ unbalanced", "mssql")).toBe("text");
    expect(viewerKind(text, "a < b > c", "mssql")).toBe("text");
    expect(viewerKind(text, "plain words", "mssql")).toBe("text");
    expect(viewerKind(text, null, "mssql")).toBe("text");
  });
  it("numbers, dates and flags use the text viewer", () => {
    expect(viewerKind({ kind: "number", typeName: "int" }, "[1]", "mssql")).toBe("text");
    expect(viewerKind({ kind: "temporal", typeName: "datetime2" }, "2026-01-01", "mssql")).toBe("text");
  });

  const of = (engine: Engine, typeName: string, value: string) => viewerKind({ kind: "text", typeName }, value, engine);
  it("a nested CQL value is a CQL literal, whatever it looks like: the column's type decides", () => {
    for (const [typeName, value] of [
      ["map<text, int>", "{'a': 1, 'b': 2}"], ["map<int, int>", "{1: 2}"], ["set<text>", "{'a', 'it''s'}"], ["list<text>", "['a', 'b']"], ["list<int>", "[3, 1, 1]"],
      ["tuple<int, text>", "(1, 'a')"], ["vector<float, 3>", "[1, 2.5, 3]"], ["addr", "{street: 'Main', zip: 12}"], ['"Full Address"', "{street: 'Main'}"],
      ["map<text, int>", "{}"], ["list<int>", "[]"],
      ['"json"', "{a: 1}"], ['"text"', "{a: 1}"], ["xml", "{a: 1}"], // types of the user's own with these names
      ["duration", "1mo2d"], ["inet", "::1"], ["'com.example.Own'", "0x0102"],
    ]) expect(of("cassandra", typeName, value), `${typeName} ${value}`).toBe("text");
  });
  it("a CQL text cell that holds JSON or XML still opens as that", () => {
    for (const typeName of ["text", "varchar", "ascii"]) {
      expect(of("cassandra", typeName, '{"a": 1}'), typeName).toBe("json");
      expect(of("cassandra", typeName, "[1, 2]"), typeName).toBe("json");
      expect(of("cassandra", typeName, "<a/>"), typeName).toBe("xml");
      expect(of("cassandra", typeName, "plain"), typeName).toBe("text");
    }
  });
  it("a DuckDB struct, map, list or array is a DuckDB literal; a VARCHAR (a JSON column travels as one) keeps its look", () => {
    // The type names and the texts are the sidecar's: DuckDbIntegrationTests, Nested_types_travel_as_literals_under_their_type.
    for (const [typeName, value] of [["Struct", "{'a': 1, 'b': 'x'}"], ["Map", "{'k'=1}"], ["List", "[1, NULL]"], ["List", "[1, 2]"], ["Array", "[1, 2, 3]"]])
      expect(of("duckDb", typeName, value), `${typeName} ${value}`).toBe("text");
    expect(of("duckDb", "Varchar", '{"a": 1}')).toBe("json");
    expect(of("duckDb", "Varchar", "<a/>")).toBe("xml");
  });
  // NestedValueNamesIntegrationTests holds the usual type names and texts of the next two to the engines; the rest (a type of
  // the user's own, citext, a Variant without a nested type, the other aggregates) is only read from their documentation.
  it("a PostgreSQL or CockroachDB array, range or shape is that engine's literal; a text or JSON column keeps its viewer", () => {
    const nested = [
      ["integer[]", "{1,2,3}"], ["bigint[]", "{1,2,3}"], ["text[]", "{a,b c}"], ["jsonb[]", "{{}}"], ["app.mood[]", "{sad}"],
      ["numrange", "[1,5]"], ["int4multirange", "{[1,3),[5,8)}"], ["path", "{(0,0),(1,1)}"], ["lseg", "[(0,0),(1,1)]"], ["line", "{1,2,3}"], ["circle", "<(0,0),2>"],
    ];
    for (const engine of ["pg", "cockroachDb"] as const) {
      for (const [typeName, value] of nested) expect(of(engine, typeName, value), `${engine} ${typeName}`).toBe("text");
      for (const typeName of ["text", "character varying(20)", "character(3)", "name", "citext"]) {
        expect(of(engine, typeName, '{"a": 1}'), `${engine} ${typeName}`).toBe("json");
        expect(of(engine, typeName, "[1]"), `${engine} ${typeName}`).toBe("json");
        expect(of(engine, typeName, "<a/>"), `${engine} ${typeName}`).toBe("xml");
      }
      expect(of(engine, "jsonb", '{"a": 1}')).toBe("json");
      expect(of(engine, "xml", "<a/>")).toBe("xml");
    }
  });
  it("a ClickHouse array, map, tuple, variant or shape is a ClickHouse literal; a String of any kind and Json keep their viewer", () => {
    for (const [typeName, value] of [
      ["Array(UInt8)", "[1, 2, 3]"], ["Array(String)", "['a', 'b']"], ["Map(String, UInt8)", "{'k': 1}"], ["Tuple(UInt8,String)", "(1, 'a')"],
      ["Nested(UInt8,String)", "[(1, 'a')]"], ["Variant(Array(UInt16),String)", "[1, 2]"], ["Dynamic", "[1,2]"], ["Ring", "[(0, 0), (1, 1)]"],
      ["SimpleAggregateFunction(groupArrayArray, Array(UInt8))", "[1,2]"], ["SimpleAggregateFunction(sumMap, Map(String, UInt8))", "{'k': 1}"],
    ]) expect(of("clickHouse", typeName, value), typeName).toBe("text");
    for (const typeName of ["String", "Nullable(String)", "LowCardinality(String)", "FixedString(3)", "Json", "Variant(String,UInt64)", "SimpleAggregateFunction(anyLast, String)", "SimpleAggregateFunction(sum)"]) expect(of("clickHouse", typeName, '{"a":1}'), typeName).toBe("json");
    expect(of("clickHouse", "String", "<a/>")).toBe("xml");
  });
  it("an engine without nested types goes by the look", () => {
    const others = (Object.keys(ENGINES) as Engine[]).filter((e) => !["cassandra", "duckDb", "pg", "cockroachDb", "clickHouse"].includes(e));
    expect(others.sort()).toEqual(["mssql", "mySql", "oracle", "sqlite", "tiDb"]);
    for (const engine of others)
      for (const typeName of ["text", "Struct", "List", "map<text, int>"]) {
        expect(of(engine, typeName, "[1, 2]"), `${engine} ${typeName}`).toBe("json");
        expect(of(engine, typeName, "{'a': 1}"), `${engine} ${typeName}`).toBe("json");
      }
  });
});

describe("sniffImage", () => {
  const png = Uint8Array.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 0, 0, 0, 13]);
  it("recognises PNG, JPEG and GIF by their signatures", () => {
    expect(sniffImage(png)).toBe("image/png");
    expect(sniffImage(Uint8Array.from([0xff, 0xd8, 0xff, 0xe0, 0, 0x10]))).toBe("image/jpeg");
    expect(sniffImage(new TextEncoder().encode("GIF89a\x01\x00"))).toBe("image/gif");
    expect(sniffImage(new TextEncoder().encode("GIF87a\x01\x00"))).toBe("image/gif");
  });
  it("never takes markup or other bytes for an image", () => {
    expect(sniffImage(new TextEncoder().encode("<html><img src=x onerror=alert(1)></html>"))).toBeNull();
    expect(sniffImage(new TextEncoder().encode('<svg xmlns="http://www.w3.org/2000/svg"><script>alert(1)</script></svg>'))).toBeNull();
    expect(sniffImage(png.subarray(0, 7))).toBeNull();
    expect(sniffImage(new Uint8Array(0))).toBeNull();
  });
});

describe("hex helpers", () => {
  it("dumps 16 bytes a line with offset, hex and printable ASCII", () => {
    const b = new TextEncoder().encode("Hello, world!\n\x00ABCDEFG");
    const lines = hexDump(b);
    expect(lines).toHaveLength(2);
    expect(lines[0]).toBe("00000000  48 65 6C 6C 6F 2C 20 77  6F 72 6C 64 21 0A 00 41  Hello, world!..A");
    expect(lines[1].startsWith("00000010  42 43 44 45 46 47")).toBe(true);
    expect(lines[1].endsWith(" BCDEFG")).toBe(true);
  });
  it("stops at the byte limit and says how many bytes were left out", () => {
    const lines = hexDump(new Uint8Array(100), 32);
    expect(lines).toHaveLength(3);
    expect(lines[2]).toBe("… 68 more bytes");
  });
  it("round-trips base64 and writes a hex literal", () => {
    const b = Uint8Array.from({ length: 70_000 }, (_, i) => i % 256);
    expect(base64ToBytes(bytesToBase64(b))).toEqual(b);
    expect(hexLiteral(Uint8Array.from([0, 0xab, 0x10]))).toBe("0x00AB10");
  });
  it("decodes hex text (a dynamically typed blob cell): lowercase as sent, with 0x or upper case too, else null", () => {
    expect(hexToBytes("00ab10ff")).toEqual(Uint8Array.from([0, 0xab, 0x10, 0xff]));
    expect(hexToBytes("0x00AB10")).toEqual(Uint8Array.from([0, 0xab, 0x10]));
    expect(hexToBytes("")).toEqual(new Uint8Array(0));
    expect(hexToBytes(hexLiteral(Uint8Array.from([1, 2, 254])))).toEqual(Uint8Array.from([1, 2, 254]));
    for (const bad of ["abc", "zz", "0x0", "12 34", "0aG0"]) expect(hexToBytes(bad)).toBeNull();
  });
  it("sizes bytes", () => {
    expect(byteSize(1)).toBe("1 byte");
    expect(byteSize(512)).toBe("512 bytes");
    expect(byteSize(2048)).toBe("2,048 bytes (2.0 KB)");
    expect(byteSize(3 * 1024 * 1024)).toBe("3,145,728 bytes (3.0 MB)");
  });
});
