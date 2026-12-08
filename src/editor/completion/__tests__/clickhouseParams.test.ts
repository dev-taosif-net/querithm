import { describe, expect, it } from "vitest";
import { undeclaredParameters } from "../sqlText";

// Lead review of D5: the run dialog asks for ClickHouse's {name:Type} placeholders, which the sidecar binds by name
// (ClickHouseProvider.AddParameter: the value travels as text and the server reads it as the placeholder's type).
describe("ClickHouse {name:Type} placeholders", () => {
  it("are asked for once each, in first-use order, with their type shown", () => {
    expect(undeclaredParameters("SELECT {a:UInt64} + 1, {s:String}, {a:UInt64} FROM t WHERE d > {d:DateTime64(3, 'UTC')}", "clickHouse"))
      .toEqual(["{a:UInt64}", "{s:String}", "{d:DateTime64(3, 'UTC')}"]);
  });

  it("read nested types and names that keep their case", () => {
    expect(undeclaredParameters("SELECT {ids:Array(Nullable(UInt32))}, {Id:String}, {id:String}", "clickHouse"))
      .toEqual(["{ids:Array(Nullable(UInt32))}", "{Id:String}", "{id:String}"]);
  });

  it("are never found in strings, comments, a map literal or a half-typed brace", () => {
    expect(undeclaredParameters("SELECT '{a:UInt8}' AS s -- {b:UInt8}\n/* {c:UInt8} */ , {'k': 1} AS m, {", "clickHouse")).toEqual([]);
    expect(undeclaredParameters("SELECT {x:UInt8", "clickHouse")).toEqual([]);
  });

  it("are asked for when their name is a reserved word (review round 1)", () => {
    expect(undeclaredParameters("SELECT * FROM t WHERE ts BETWEEN {from:DateTime} AND {to:DateTime} LIMIT {limit:UInt32} OFFSET {offset:UInt32}", "clickHouse"))
      .toEqual(["{from:DateTime}", "{to:DateTime}", "{limit:UInt32}", "{offset:UInt32}"]);
  });

  it("other dialects do not read braces as parameters", () => {
    expect(undeclaredParameters("SELECT {a:UInt64}", "mySql")).toEqual([]);
  });
});
