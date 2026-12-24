// The type families of each engine's own type names, as its catalog writes them, and what a built-in's argument takes.
import { describe, expect, it } from "vitest";
import type { Dialect } from "../../../ipc/contract";
import { aggregatesQuantity, argumentFamily, fits, typeFamily, type Family } from "../typeFamily";

const TYPES: Record<Dialect, Partial<Record<Family | "none", string[]>>> = {
  tsql: {
    number: ["int", "bigint", "tinyint", "decimal(18,2)", "money", "float", "real"], text: ["nvarchar(20)", "varchar(max)", "nchar(3)", "sysname"], date: ["datetime2(3)", "date", "time", "datetimeoffset", "smalldatetime"],
    bool: ["bit"], uuid: ["uniqueidentifier"], binary: ["varbinary(max)", "rowversion", "timestamp", "image"], none: ["xml", "geography", "hierarchyid", "sql_variant", "dbo.Phone"],
  },
  pg: {
    number: ["integer", "bigint", "numeric(14,2)", "double precision", "real", "smallint"], text: ["character varying(80)", "text", "character(3)", "citext"], date: ["timestamp with time zone", "date", "time without time zone", "timestamp(3) without time zone"],
    bool: ["boolean"], uuid: ["uuid"], json: ["jsonb", "json"], binary: ["bytea"], none: ["text[]", "integer[]", "bit(3)x", "tsvector", "order_status", "inet", "interval"],
  },
  mySql: {
    number: ["int", "int unsigned", "bigint(20)", "decimal(14,2)", "double", "tinyint(4)", "mediumint"], text: ["varchar(50)", "longtext", "enum('a','b')", "char(2)"], date: ["datetime(6)", "timestamp", "date", "year"],
    bool: ["tinyint(1)"], json: ["json"], binary: ["blob", "varbinary(16)"], none: ["geometry", "set('a')"],
  },
  oracle: {
    number: ["NUMBER(10)", "NUMBER", "FLOAT", "BINARY_DOUBLE"], text: ["VARCHAR2(40)", "NVARCHAR2(10)", "CLOB", "CHAR(1)", "LONG"], date: ["DATE", "TIMESTAMP(6)", "TIMESTAMP(6) WITH TIME ZONE"], binary: ["RAW(16)", "BLOB", "LONG RAW"],
    none: ["ROWID", "SDO_GEOMETRY", "XMLTYPE", "INTERVAL DAY(2) TO SECOND(6)"],
  },
  sqlite: { number: ["INTEGER", "UNSIGNED BIG INT", "REAL", "FLOATING POINT", "NUMERIC", "DECIMAL(10,5)"], text: ["TEXT", "VARCHAR(255)", "NATIVE CHARACTER(70)", "CLOB"], date: ["DATETIME", "DATE"], bool: ["BOOLEAN"], binary: ["BLOB"], none: ["", "anything"] },
  duckDb: { number: ["INTEGER", "HUGEINT", "DECIMAL(14,2)", "DOUBLE", "UTINYINT"], text: ["VARCHAR", "ENUM('a', 'b')"], date: ["TIMESTAMP", "DATE", "TIMESTAMP WITH TIME ZONE", "TIMESTAMP_MS"], bool: ["BOOLEAN"], uuid: ["UUID"], json: ["JSON"], binary: ["BLOB"], none: ["VARCHAR[]", "STRUCT(a INTEGER)", "MAP(VARCHAR, INTEGER)"] },
  clickHouse: {
    number: ["UInt64", "Int32", "Float64", "Decimal(14, 2)", "Nullable(UInt8)"], text: ["String", "LowCardinality(String)", "LowCardinality(Nullable(String))", "FixedString(3)", "Enum8('a' = 1)"], date: ["DateTime", "DateTime64(3, 'UTC')", "Date32", "Nullable(Date)"],
    bool: ["Bool"], uuid: ["UUID"], none: ["Array(String)", "Map(String, UInt8)", "Tuple(a String)", "IPv4"],
  },
  cockroachDb: { number: ["INT8", "DECIMAL(14,2)", "FLOAT8"], text: ["STRING", "VARCHAR(20)"], date: ["TIMESTAMPTZ", "DATE"], bool: ["BOOL"], uuid: ["UUID"], json: ["JSONB"], binary: ["BYTES"], none: ["STRING[]", "INTERVAL"] },
  cql: {
    number: ["int", "bigint", "smallint", "tinyint", "decimal", "double", "float", "varint", "counter"], text: ["text", "varchar", "ascii"], date: ["timestamp", "date", "time"],
    bool: ["boolean"], uuid: ["uuid", "timeuuid"], binary: ["blob"], none: ["list<text>", "map<text, int>", "frozen<address>", "tuple<int, text>", "vector<float, 3>", "duration", "inet", "address"],
  },
};

describe("type families", () => {
  for (const [d, by] of Object.entries(TYPES) as [Dialect, (typeof TYPES)[Dialect]][]) {
    it(`${d}: reads its own type names, and concludes nothing from the rest`, () => {
      for (const [family, types] of Object.entries(by)) for (const t of types!) expect(typeFamily(t, d), t).toBe(family === "none" ? undefined : family);
      expect(typeFamily(null, d)).toBeUndefined();
    });
  }

  it("says two families fit, do not, or that it cannot tell", () => {
    expect([fits("number", "number", "pg"), fits("number", "text", "pg"), fits("date", "number", "pg"), fits("date", "text", "pg")]).toEqual([true, false, false, false]);
    expect([fits("bool", "number", "mySql"), fits("uuid", "text", "pg"), fits("text", "json", "tsql"), fits("date", "text", "sqlite"), fits(undefined, "text", "pg")]).toEqual([undefined, undefined, undefined, undefined, undefined]);
  });

  it("knows what a built-in's arguments take", () => {
    expect([argumentFamily("SUM", 0, "pg"), argumentFamily("UPPER", 0, "pg"), argumentFamily("COUNT", 0, "pg"), argumentFamily("COALESCE", 1, "pg")]).toEqual(["number", "text", undefined, undefined]);
    expect([argumentFamily("DATEDIFF", 0, "mySql"), argumentFamily("DATEDIFF", 0, "tsql"), argumentFamily("DATEDIFF", 2, "tsql")]).toEqual(["date", undefined, "date"]);
    expect([argumentFamily("DATE_TRUNC", 0, "pg"), argumentFamily("DATE_TRUNC", 1, "pg"), argumentFamily("DATEADD", 1, "tsql"), argumentFamily("DATEADD", 2, "tsql")]).toEqual([undefined, "date", "number", "date"]);
    expect([argumentFamily("SUBSTRING", 0, "mySql"), argumentFamily("SUBSTRING", 2, "mySql")]).toEqual(["text", "number"]);
    expect([aggregatesQuantity("AVG"), aggregatesQuantity("MAX"), aggregatesQuantity("COUNT")]).toEqual([true, false, false]);
  });
});
