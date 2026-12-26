import { describe, expect, it } from "vitest";
import { emptyIsNull, parseType, validateCellInput } from "../cellInput";
import type { Engine } from "../../ipc/contract";

const ok = (type: string, text: string, engine: Engine = "mssql") => expect(validateCellInput(type, text, engine)).toBeNull();
const bad = (type: string, text: string, engine: Engine = "mssql") => expect(validateCellInput(type, text, engine)).not.toBeNull();

describe("parseType", () => {
  it("reads a type once; thousands of different ones are not kept", () => {
    expect(parseType("decimal(9, 4)")).toBe(parseType("decimal(9, 4)"));
    for (let i = 0; i < 2_500; i++) expect(parseType(`varchar(${i})`).args).toEqual([i]);
    expect(parseType("decimal(9, 4)")).toEqual({ name: "decimal", args: [9, 4], array: false });
  });
  it("splits names, arguments and arrays", () => {
    expect(parseType("nvarchar(50)")).toEqual({ name: "nvarchar", args: [50], array: false });
    expect(parseType("decimal(18, 2)")).toEqual({ name: "decimal", args: [18, 2], array: false });
    expect(parseType("character varying(20)[]")).toEqual({ name: "character varying", args: [20], array: true });
    expect(parseType("timestamp(3) without time zone")).toEqual({ name: "timestamp without time zone", args: [3], array: false });
  });
});

describe("validateCellInput", () => {
  it("integers with ranges, per engine type names", () => {
    ok("int", "-42");
    ok("integer", "2147483647", "pg");
    bad("int", "2147483648");
    bad("tinyint", "-1");
    bad("smallint", "1.5");
    expect(validateCellInput("int", "abc", "mssql")).toBe("Not a whole number (int)");
    ok("bigint", "9223372036854775807");
  });

  it("decimals fit precision and scale", () => {
    ok("decimal(10,2)", "12345678.99");
    expect(validateCellInput("decimal(5,2)", "1234.5", "mssql")).toBe("Does not fit decimal(5,2)");
    bad("numeric(4,1)", "1.25", "pg");
    ok("numeric", "1e10", "pg");
    ok("numeric", "NaN", "pg");
    bad("decimal(10,2)", "1,5");
  });

  it("booleans per engine", () => {
    ok("bit", "1");
    ok("bit", "false");
    bad("bit", "yes");
    ok("boolean", "yes", "pg");
    ok("bool", "t", "pg");
    bad("boolean", "maybe", "pg");
  });

  it("dates and times", () => {
    ok("date", "2026-10-21");
    bad("date", "2026-02-30");
    bad("date", "21/10/2026");
    ok("datetime2", "2026-10-21 13:05:06.1234567");
    ok("timestamp without time zone", "2026-10-21T13:05", "pg");
    bad("datetime2", "2026-10-21 25:00:00");
    ok("datetimeoffset", "2026-10-21 13:05:06 +05:30");
    ok("timestamp with time zone", "2026-10-21 13:05:06Z", "pg");
    bad("datetime", "2026-10-21 13:05:06 +01:00");
    ok("time(3)", "10:00:00.250");
    // SQL Server timestamp is rowversion (locked in the grid), not a date.
    ok("timestamp", "anything", "mssql");
  });

  it("guids, binary and text length", () => {
    ok("uniqueidentifier", "6F9619FF-8B86-D011-B42D-00C04FC964FF");
    ok("uuid", "{6f9619ff8b86d011b42d00c04fc964ff}", "pg");
    bad("uuid", "not-a-guid", "pg");
    ok("varbinary(16)", "0xDEADBEEF");
    bad("bytea", "DEADBEEF", "pg");
    expect(validateCellInput("nvarchar(3)", "abcd", "mssql")).toBe("Longer than 3 characters");
    expect(validateCellInput("string(3)", "abcd", "cockroachDb")).toBe("Longer than 3 characters");
    // Four UTF-16 units, two characters: only SQL Server counts the units.
    for (const [type, engine] of [["string(3)", "cockroachDb"], ["character varying(3)", "pg"], ["varchar(3)", "mySql"], ["varchar(3)", "tiDb"]] as const) {
      expect(validateCellInput(type, "😀😀", engine), engine).toBeNull();
      expect(validateCellInput(type, "😀😀😀😀", engine), engine).toBe("Longer than 3 characters");
    }
    expect(validateCellInput("nvarchar(3)", "😀😀", "mssql")).toBe("Longer than 3 characters");
    ok("nvarchar(max)", "x".repeat(10000));
    ok("text", "anything", "pg");
    ok("integer[]", "{1,2}", "pg");
    ok("bytea", "0xDEADBEEF", "pg");
    bad("bytea", "0xABC", "pg"); // odd number of hex digits
    // PostgreSQL's own \x form for bytea is accepted there only.
    ok("bytea", "\\xDEADBEEF", "pg");
    ok("bytea", "\\x", "pg");
    bad("bytea", "\\xABC", "pg");
    bad("varbinary(4)", "\\xDEADBEEF", "mssql");
    // binary(n) / varbinary(n) hold n bytes; max has no limit here.
    ok("varbinary(4)", "0xDEADBEEF", "mssql");
    bad("varbinary(4)", "0xDEADBEEF00", "mssql");
    bad("binary(2)", "0x010203", "mssql");
    ok("varbinary(max)", "0x" + "00".repeat(9000), "mssql");
    ok("varbinary(max)", "0x" + "aF".repeat(5_000_000), "mssql"); // 5 MB: the check once ran out of stack here
    ok("money", "-1234.5678", "mssql");
    bad("smallmoney", "not-a-number", "mssql");
    ok("double precision", "Infinity", "pg");
    bad("float", "Infinity", "mssql");
  });
});

describe("DuckDB cell values", () => {
  it("signed TINYINT, unsigned and 128-bit integers, NaN in floats and decimals, BIT as a bit string", () => {
    ok("TINYINT", "-128", "duckDb");
    bad("TINYINT", "128", "duckDb");
    ok("UTINYINT", "255", "duckDb");
    bad("UTINYINT", "-1", "duckDb");
    ok("UBIGINT", "18446744073709551615", "duckDb");
    ok("HUGEINT", "-170141183460469231731687303715884105728", "duckDb");
    bad("HUGEINT", "170141183460469231731687303715884105728", "duckDb");
    ok("DECIMAL(10,2)", "12.34", "duckDb");
    bad("DECIMAL(4,2)", "123.4", "duckDb");
    ok("DOUBLE", "1e300", "duckDb");
    ok("FLOAT", "NaN", "duckDb");
    ok("BIT", "0101", "duckDb");
    bad("BIT", "2", "duckDb");
    ok("TIMESTAMP", "2026-10-31 10:20:30.123456", "duckDb");
    ok("TIMESTAMPTZ", "2026-10-31 10:20:30 +06:00", "duckDb");
    bad("DATE", "31/10/2026", "duckDb");
    ok("UUID", "6f9619ff-8b86-d011-b42d-00c04fc964ff", "duckDb");
    ok("INTEGER[]", "[1, 2]", "duckDb");
  });
});

describe("SQLite and MySQL cell values", () => {
  it("SQLite: a declared type is only an affinity, so any text is a value (a STRICT table is checked by the server)", () => {
    for (const [type, text] of [["INTEGER", "abc"], ["REAL", "1,5"], ["DATE", "yesterday"], ["BLOB", "zz"], ["", "x"]]) ok(type, text, "sqlite");
  });
  it("MySQL: integer ranges and dates are checked as on the other servers; TIMESTAMP is a date and time", () => {
    bad("int", "12.5", "mySql");
    bad("tinyint", "300", "mySql");
    // Regression: MySQL's TINYINT is signed (-128..127); SQL Server's 0..255 range rejected -5 and accepted 200.
    ok("tinyint", "-5", "mySql");
    bad("tinyint", "200", "mySql");
    ok("decimal(5,2)", "123.45", "mySql");
    bad("decimal(5,2)", "nan", "mySql");
    ok("timestamp", "2026-10-31 12:00:00", "mySql");
    bad("timestamp", "noon", "mySql");
    bad("date", "31/10/2026", "mySql");
  });
});

describe("emptyIsNull (a cleared cell: NULL for a type with no empty value, '' for text)", () => {
  const nul = (engine: Engine, ...types: string[]) => { for (const t of types) expect(emptyIsNull(t, engine), `${engine} ${t}`).toBe(true); };
  const keep = (engine: Engine, ...types: string[]) => { for (const t of types) expect(emptyIsNull(t, engine), `${engine} ${t}`).toBe(false); };

  it("SQL Server", () => {
    nul("mssql", "int", "bigint", "tinyint", "decimal(18,2)", "money", "smallmoney", "float", "real", "bit", "date", "time(7)", "datetime", "datetime2(3)",
      "smalldatetime", "datetimeoffset(7)", "uniqueidentifier", "binary(16)", "varbinary(max)", "image", "json");
    keep("mssql", "nvarchar(50)", "varchar(max)", "nchar(3)", "char(10)", "text", "ntext", "xml", "sql_variant", "hierarchyid", "");
  });

  it("PostgreSQL", () => {
    nul("pg", "integer", "smallint", "bigint", "numeric(10,2)", "real", "double precision", "money", "boolean", "date", "time without time zone",
      "time(3) with time zone", "timestamp(3) without time zone", "timestamp with time zone", "interval", "interval day to second", "uuid", "bytea",
      "json", "jsonb", "integer[]", "character varying(20)[]", "bit(3)", "inet", "cidr", "macaddr");
    keep("pg", "text", "character varying(20)", "character(3)", "name", "citext", "xml", "bit varying(5)", "mood", "my_domain", "tsvector");
  });

  it("MySQL / MariaDB", () => {
    nul("mySql", "int", "int(11)", "int unsigned", "bigint(20) unsigned zerofill", "tinyint(1)", "mediumint", "decimal(12,4)", "double", "float",
      "bit(1)", "year", "date", "time(3)", "datetime(3)", "timestamp", "binary(16)", "varbinary(16)", "blob", "tinyblob", "mediumblob", "longblob", "json");
    keep("mySql", "varchar(40)", "char(3)", "text", "tinytext", "mediumtext", "longtext", "enum('a','b')", "set('x','y')");
  });

  it("Oracle", () => {
    nul("oracle", "NUMBER(10)", "NUMBER", "FLOAT(126)", "BINARY_FLOAT", "BINARY_DOUBLE", "DATE", "TIMESTAMP(3)", "TIMESTAMP(6) WITH TIME ZONE",
      "TIMESTAMP(6) WITH LOCAL TIME ZONE", "INTERVAL YEAR(2) TO MONTH", "INTERVAL DAY(2) TO SECOND(6)", "RAW(16)", "JSON", "BOOLEAN");
    keep("oracle", "VARCHAR2(40 CHAR)", "NVARCHAR2(10)", "CHAR(3)", "NCHAR(2)", "CLOB", "NCLOB", "LONG");
  });

  it("SQLite decides by the declared type's affinity", () => {
    nul("sqlite", "INTEGER", "INT", "BIGINT", "UNSIGNED BIG INT", "REAL", "DOUBLE", "FLOAT", "NUMERIC", "DECIMAL(10,5)", "BOOLEAN", "DATE", "DATETIME", "TIMESTAMP");
    keep("sqlite", "TEXT", "VARCHAR(10)", "NCHAR(55)", "CLOB", "BLOB", "", "STRING", "UUID", "JSON");
    // SQLite's own rule order: INT first ("POINT" holds INT), then CHAR / CLOB / TEXT ("DATETEXT" is text).
    nul("sqlite", "POINT");
    keep("sqlite", "DATETEXT");
  });

  it("DuckDB", () => {
    nul("duckDb", "INTEGER", "HUGEINT", "UTINYINT", "UBIGINT", "DECIMAL(10,2)", "DOUBLE", "FLOAT", "BOOLEAN", "DATE", "TIME", "TIMESTAMP",
      "TIMESTAMP WITH TIME ZONE", "TIMESTAMP_NS", "TIMESTAMPTZ", "INTERVAL", "UUID", "BLOB", "BIT", "JSON", "VARCHAR[]", "INTEGER[3]",
      "STRUCT(a INTEGER)", "MAP(VARCHAR, INTEGER)");
    keep("duckDb", "VARCHAR", "TEXT", "ENUM('a', 'b')");
  });

  it("ClickHouse", () => {
    nul("clickHouse", "Int32", "UInt64", "Int256", "Float64", "Decimal(10, 2)", "Decimal64(4)", "Bool", "Date", "Date32", "DateTime", "DateTime('UTC')",
      "DateTime64(3)", "UUID", "IPv4", "IPv6", "Array(Int32)", "Map(String, Int32)", "Tuple(Int32, String)", "Nullable(Int32)", "Nullable(DateTime64(3))",
      "LowCardinality(Nullable(Date))");
    keep("clickHouse", "String", "FixedString(16)", "Nullable(String)", "LowCardinality(String)", "Enum8('a' = 1)");
  });

  it("CockroachDB", () => {
    nul("cockroachDb", "INT8", "bigint", "DECIMAL(12,2)", "FLOAT8", "BOOL", "DATE", "TIME", "TIMETZ", "TIMESTAMP", "TIMESTAMPTZ", "INTERVAL", "UUID",
      "BYTES", "JSONB", "INET", "STRING[]", "STRING(8)[]");
    keep("cockroachDb", "STRING", "STRING(40)", "text(44)", "VARCHAR(10)", "CHAR(3)", "my_enum");
  });

  it("TiDB (MySQL's type names)", () => {
    nul("tiDb", "int(11)", "bigint unsigned", "decimal(65,30)", "double", "tinyint(1)", "date", "datetime(3)", "timestamp(6)", "year", "json", "varbinary(16)", "blob");
    keep("tiDb", "varchar(40)", "text", "enum('a','b')", "set('a')");
  });
});
