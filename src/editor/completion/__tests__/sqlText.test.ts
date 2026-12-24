import { describe, it, expect } from "vitest";
import { IDX, at } from "./fixture";
import { columnsInsertion, detectUse, identifierAt, resolveObjectAt, statementBoundsAt, undeclaredParameters, useBefore, wordSpanAt } from "../sqlText";
import type { Dialect } from "../../../ipc/contract";

const bounds = (sql: string, dialect: "tsql" | "pg" = "tsql") => {
  const { text, offset } = at(sql);
  const b = statementBoundsAt(text, offset, dialect);
  return text.slice(b.start, b.end);
};

describe("statementBoundsAt", () => {
  it("T-SQL: a DROP INDEX on the line after an ALTER without ';' is a statement of its own (review 2026-12-02)", () => {
    expect(bounds("ALTER TABLE t ADD c int\nDROP INDEX ix ON t|")).toBe("DROP INDEX ix ON t");
    expect(bounds("ALTER INDEX ix ON t REBUILD\nDROP INDEX ix2 ON t|")).toBe("DROP INDEX ix2 ON t");
  });

  it("MySQL / SQLite / DuckDB: ALTER TABLE t DROP INDEX is an action only right after the table (review 2026-12-02)", () => {
    for (const d of ["mySql", "sqlite", "duckDb"] as const) {
      const b = (sql: string) => { const { text, offset } = at(sql); const r = statementBoundsAt(text, offset, d); return text.slice(r.start, r.end); };
      expect(b("ALTER TABLE t ADD c int\nDROP INDEX ix|"), d).toBe("DROP INDEX ix");
      // RENAME starts a statement in MySQL only (SQLite / DuckDB have no RENAME statement).
      if (d === "mySql") expect(b("ALTER TABLE t ADD c int\nRENAME TO x|"), d).toBe("RENAME TO x");
      expect(b("ALTER TABLE t\nDROP INDEX ix|"), d).toBe("ALTER TABLE t\nDROP INDEX ix");
      expect(b("ALTER TABLE t ADD c int, DROP INDEX ix|"), d).toBe("ALTER TABLE t ADD c int, DROP INDEX ix");
    }
  });

  it("semicolon-separated", () => {
    expect(bounds("SELECT 1; SELECT * FROM dbo.Or|ders; SELECT 3;")).toBe("SELECT * FROM dbo.Orders");
  });
  it("right after the semicolon → the statement it terminates", () => {
    expect(bounds("SELECT 1;\nSELECT 2;|\nSELECT 3")).toBe("SELECT 2");
  });
  it("GO batches", () => {
    expect(bounds("SELECT 1\nGO\nUPDATE dbo.Orders SET Status = 'x' WHERE Ord|erId = 1\nGO\nSELECT 3")).toBe("UPDATE dbo.Orders SET Status = 'x' WHERE OrderId = 1");
  });
  it("no semicolons", () => {
    expect(bounds("SELECT * FROM dbo.Customers\nUPDATE dbo.Orders SET Sta|tus = 'a'\nDELETE FROM dbo.Orders")).toBe("UPDATE dbo.Orders SET Status = 'a'");
  });
  it("inside a procedure body", () => {
    const sql = "CREATE PROCEDURE p AS\nBEGIN\n  SET NOCOUNT ON\n  SELECT * FROM dbo.Orders o WHERE o.Sta|tus = 'a'\n  RETURN 0\nEND";
    expect(bounds(sql)).toBe("SELECT * FROM dbo.Orders o WHERE o.Status = 'a'");
  });
  it("BEGIN TRAN / COMMIT around an UPDATE", () => {
    expect(bounds("BEGIN TRAN\nUPDATE dbo.Orders SET Status = 'x' |\nCOMMIT")).toBe("UPDATE dbo.Orders SET Status = 'x'");
  });
  it("cursor at the start of a statement", () => {
    expect(bounds("SELECT 1\n|SELECT 2")).toBe("SELECT 2");
  });
  it("WITH CTE + INSERT ... SELECT is one statement", () => {
    expect(bounds("WITH a AS (SELECT 1 AS x)\nINSERT INTO t (x)\nSELECT x FROM a|")).toBe("WITH a AS (SELECT 1 AS x)\nINSERT INTO t (x)\nSELECT x FROM a");
  });
  it("pg: $$ body is part of the CREATE FUNCTION statement", () => {
    const sql = "SELECT 1;\nCREATE FUNCTION f() RETURNS int AS $$ SELECT 1; $$ LANGUAGE sql|;\nSELECT 2;";
    expect(bounds(sql, "pg")).toBe("CREATE FUNCTION f() RETURNS int AS $$ SELECT 1; $$ LANGUAGE sql");
  });
  it("empty text", () => expect(statementBoundsAt("", 0, "tsql")).toEqual({ start: 0, end: 0 }));
});

describe("detectUse", () => {
  it("last USE wins, brackets stripped", () => {
    expect(detectUse("USE master;\nSELECT 1\nGO\nUSE [SalesDB]\nSELECT 2", "tsql")).toBe("SalesDB");
  });
  it("ignores comments and strings", () => {
    expect(detectUse("USE master\n-- USE other\nSELECT 'USE x'", "tsql")).toBe("master");
  });
  it("pg → undefined", () => expect(detectUse("USE x", "pg")).toBeUndefined());
  it("the name is the server's: CQL folds one without quotes, SQL Server and MySQL keep it", () => {
    expect(detectUse("USE Shop;", "cql")).toBe("shop");
    expect(detectUse('USE "Shop";', "cql")).toBe("Shop");
    expect(useBefore("USE Shop;\nSELECT ", 17, "cql")).toBe("shop");
    expect(useBefore('USE "Shop"\nSELECT ', 18, "cql")).toBe("Shop");
    for (const d of ["tsql", "mySql"] as const) expect([detectUse("USE Shop;", d), useBefore("USE Shop;\nSELECT ", 17, d)]).toEqual(["Shop", "Shop"]);
  });
});

describe("undeclaredParameters", () => {
  it("T-SQL: used but not declared, excluding @@globals", () => {
    expect(undeclaredParameters("DECLARE @a int = 1;\nSELECT * FROM t WHERE x = @a AND y = @b AND z = @@ROWCOUNT AND w = @C AND v = @b", "tsql")).toEqual(["@b", "@C"]);
  });
  it("T-SQL: procedure header parameters are declared", () => {
    expect(undeclaredParameters("CREATE PROCEDURE p @x int, @y int OUTPUT AS SELECT @x, @y, @z", "tsql")).toEqual(["@z"]);
  });
  it("T-SQL: named EXEC arguments are not variables", () => {
    expect(undeclaredParameters("EXEC dbo.usp_GetCustomerOrders @CustomerId = @cust, @MinTotal = @m OUTPUT", "tsql")).toEqual(["@cust", "@m"]);
  });
  it("T-SQL: declarations are batch-scoped", () => {
    expect(undeclaredParameters("DECLARE @a int\nSELECT @a\nGO\nSELECT @a", "tsql")).toEqual(["@a"]);
  });
  it("T-SQL: table variables and strings", () => {
    expect(undeclaredParameters("DECLARE @t TABLE (Id int); SELECT * FROM @t WHERE x = '@notvar'", "tsql")).toEqual([]);
  });
  it("pg: $n in numeric order then :name", () => {
    expect(undeclaredParameters("SELECT * FROM t WHERE a = $2 AND b = $1 AND c = :name AND d = $1::int AND e = '$3'", "pg")).toEqual(["$1", "$2", ":name"]);
  });
});

describe("identifierAt / resolveObjectAt", () => {
  const sql = "SELECT o.OrderId, @x FROM [dbo].[Orders] o JOIN dbo.Customers c ON c.CustomerId = o.CustomerId";
  const pos = (needle: string, delta = 1) => sql.indexOf(needle) + delta;
  it("multi-part identifier", () => {
    expect(identifierAt(sql, pos("OrderId"), "tsql")).toEqual({ parts: ["o", "OrderId"], start: sql.indexOf("o.OrderId"), end: sql.indexOf("o.OrderId") + 9, partIndex: 1 });
    expect(identifierAt(sql, pos("[Orders]"), "tsql")?.parts).toEqual(["dbo", "Orders"]);
    expect(identifierAt(sql, pos("SELECT"), "tsql")).toBeNull();
  });
  it("column through an alias", () => {
    const r = resolveObjectAt(sql, pos("OrderId"), "tsql", IDX)!;
    expect(r.column?.table.name).toBe("Orders");
    expect(r.column?.name).toBe("OrderId");
  });
  it("alias part resolves to the table", () => {
    expect(resolveObjectAt(sql, pos("o.OrderId", 0), "tsql", IDX)?.object?.name).toBe("Orders");
  });
  it("schema-qualified table", () => {
    expect(resolveObjectAt(sql, pos("Customers"), "tsql", IDX)?.object?.name).toBe("Customers");
  });
  it("variable", () => expect(resolveObjectAt(sql, pos("@x"), "tsql", IDX)).toEqual({ variable: "@x" }));
  it("procedure in EXEC and unknown names", () => {
    const e = "EXEC dbo.usp_GetCustomerOrders @CustomerId = 1";
    expect(resolveObjectAt(e, e.indexOf("usp_") + 2, "tsql", IDX)?.object?.kind).toBe("proc");
    expect(resolveObjectAt("SELECT nothing FROM nowhere", 9, "tsql", IDX)).toBeNull();
  });
});

describe("SQLite and MySQL text helpers", () => {
  it("SQLite parameters: ?, ?NNN, :name, @name, $name in SQLite's index order, each once", () => {
    expect(undeclaredParameters("SELECT * FROM t WHERE a = ? AND b = :b AND c = ? AND d = @d AND e = $e AND f = :b", "sqlite"))
      .toEqual(["?1", ":b", "?3", "@d", "$e"]);
    expect(undeclaredParameters("SELECT ?3, ?, ?1", "sqlite")).toEqual(["?1", "?3", "?4"]);
    expect(undeclaredParameters("SELECT '?' , \"?x\" -- ?\n", "sqlite")).toEqual([]);
  });
  it("DuckDB parameters: ? by position (?1, ?2…), then $n in order, then $name once, case-insensitively", () => {
    expect(undeclaredParameters("SELECT ?, ? FROM t", "duckDb")).toEqual(["?1", "?2"]);
    expect(undeclaredParameters("SELECT $2, $1, $Name, $name, '$x', $t$ $y $t$", "duckDb")).toEqual(["$1", "$2", "$Name"]);
    expect(resolveObjectAt("SELECT $id", 9, "duckDb", null)).toEqual({ variable: "$id" });
  });
  it("MySQL asks for no parameters: @x is a user variable the script sets itself", () => {
    expect(undeclaredParameters("SET @x = 1; SELECT @x, ?", "mySql")).toEqual([]);
  });
  it("USE: MySQL switches the database (backticks stripped); SQLite has no USE", () => {
    expect(detectUse("USE shop;\nSELECT 1;\nUSE `Sales DB`;", "mySql")).toBe("Sales DB");
    expect(detectUse("USE main;", "sqlite")).toBeUndefined();
  });
  it("hover reads SQLite parameters and MySQL @variables as variables", () => {
    expect(resolveObjectAt("SELECT :id", 9, "sqlite", null)).toEqual({ variable: ":id" });
    expect(resolveObjectAt("SELECT @n", 8, "mySql", null)).toEqual({ variable: "@n" });
  });
  it("statement bounds split SQLite and MySQL scripts at semicolons", () => {
    const text = "SELECT 1;\nSELECT `a;b` FROM t;";
    const b = statementBoundsAt(text, text.indexOf("FROM"), "mySql");
    expect(text.slice(b.start, b.end)).toBe("SELECT `a;b` FROM t");
    const s = "INSERT INTO t VALUES (';');\nDELETE FROM t";
    const c = statementBoundsAt(s, s.length - 2, "sqlite");
    expect(s.slice(c.start, c.end)).toBe("DELETE FROM t");
  });
  // Regression: FROM is a DuckDB statement keyword (FROM-first queries), and the statement at the cursor in the FROM or
  // WHERE clause was cut down to `FROM t WHERE …` — which DuckDB runs as SELECT * (Ctrl+Shift+Enter ran another query).
  it("DuckDB: FROM, PIVOT and UNPIVOT inside a statement belong to it; a FROM-first query keeps its SELECT", () => {
    const duck = (text: string, offset: number) => {
      const b = statementBoundsAt(text, offset, "duckDb");
      return text.slice(b.start, b.end);
    };
    const q = "SELECT a FROM t WHERE x = 1;\nDELETE FROM t WHERE id = 2;";
    for (const at of [3, q.indexOf("FROM"), q.indexOf("x =")]) expect(duck(q, at)).toBe("SELECT a FROM t WHERE x = 1");
    expect(duck(q, q.indexOf("DELETE"))).toBe("DELETE FROM t WHERE id = 2");
    expect(duck(q, q.lastIndexOf("id"))).toBe("DELETE FROM t WHERE id = 2");
    const p = "SELECT * FROM t PIVOT (sum(v) FOR k IN ('a'));\nFROM t SELECT a, b;\nFROM u;\nPIVOT t ON k USING sum(v);";
    expect(duck(p, p.indexOf("PIVOT") + 2)).toBe("SELECT * FROM t PIVOT (sum(v) FOR k IN ('a'))");
    expect(duck(p, p.indexOf("SELECT a"))).toBe("FROM t SELECT a, b");
    expect(duck(p, p.indexOf("FROM u") + 1)).toBe("FROM u");
    expect(duck(p, p.length - 3)).toBe("PIVOT t ON k USING sum(v)");
    // Other dialects never list FROM as a statement keyword: unchanged.
    expect(statementBoundsAt("SELECT a FROM t", 12, "pg")).toEqual({ start: 0, end: 15 });
  });
});

describe("wordSpanAt: the name touching the caret, whole (Pick columns, 2026-12-08)", () => {
  /** The text of the span at the caret of `sql`, or null. */
  const span = (sql: string, dialect: Dialect = "tsql") => {
    const { text, offset } = at(sql);
    const s = wordSpanAt(text, offset, dialect);
    return s ? text.slice(s.start, s.end) : null;
  };

  it.each([
    ["tsql", "SELECT [Ord|er Details] FROM t", "[Order Details]"],
    ["pg", 'SELECT "ord|er details" FROM t', '"order details"'],
    ["mySql", "SELECT `order details`| FROM t", "`order details`"],
    ["oracle", 'SELECT |"Order Details" FROM t', '"Order Details"'],
    ["sqlite", "SELECT [a].|[b c] FROM t", "[a].[b c]"],
    ["duckDb", 'SELECT x.|"y" FROM t', 'x."y"'],
  ] as const)("%s: a quoted or dotted name is one", (dialect, sql, expected) => {
    expect(span(sql, dialect)).toBe(expected);
  });

  it.each([
    ["a keyword", "SELECT|", "SELECT"],
    ["a keyword after the caret", "SELECT |FROM t", "FROM"],
    ["a number", "SELECT TOP 10| *", "10"],
    ["a variable", "SELECT @tot|al", "@total"],
  ])("tsql: %s", (_, sql, expected) => {
    expect(span(sql)).toBe(expected);
  });

  it.each([
    ["pg", "SELECT $1| FROM t", "$1"],
    ["oracle", "SELECT :x| FROM dual", ":x"],
    ["duckDb", "SELECT $x| FROM t", "$x"],
  ] as const)("%s: a parameter or variable", (dialect, sql, expected) => {
    expect(span(sql, dialect)).toBe(expected);
  });

  it.each([
    ["between words", "SELECT a, | b"],
    ["in a string", "SELECT 'Ord|ers'"],
    ["in a comment", "SELECT 1 -- Ord|ers"],
    ["an empty text", "|"],
  ])("none %s", (_, sql) => {
    expect(span(sql)).toBeNull();
  });

  it.each([
    ["pg", 'SELECT "ord|, x FROM t'],
    ["pg", 'SELECT "ord|, "name" FROM t'],
    ["oracle", 'SELECT "Ord|, x\nFROM t'],
    ["tsql", "SELECT [Ord|, x FROM t"],
    ["tsql", "SELECT [Ord|, [Name] FROM t"],
    ["mySql", "SELECT `ord|, `name` FROM t"],
    ["sqlite", "SELECT [ord|, [name] FROM t"],
    ["duckDb", 'SELECT "ord|, "name" FROM t'],
    // The rest of the line closes the leftover quote: no token is open, the glued name tells (review round 5).
    ["pg", 'SELECT "ord|, "name" FROM t -- the "x'],
    ["tsql", 'SELECT "Ord|, "Name" -- see "'],
    ["mySql", "SELECT `ord|, `name` -- see `"],
    ["oracle", 'SELECT "Ord|, "Name" -- "'],
    ["sqlite", 'SELECT "ord|, "name" /* " */ FROM t'],
    ["duckDb", 'SELECT "ord|, "name" -- "'],
    // The next name holds a space, punctuation or a digit, and the rest of the line pairs the quotes (review round 7).
    ["pg", 'SELECT "ord|, "my name" FROM t -- "'],
    ["pg", 'SELECT "ord|, "e-mail" FROM t -- "'],
    ["pg", 'SELECT "ord|, "2024" FROM t -- "'],
    ["tsql", 'SELECT "ord|, "my name" -- "'],
    ["mySql", "SELECT `ord|, `my name` -- `"],
    ["sqlite", 'SELECT "ord|, "a b" FROM t -- "'],
    ["duckDb", 'SELECT "ord|, "a b" FROM t -- "'],
    // The next name qualified or in a call; a no-break space before it (review round 8).
    ["pg", 'SELECT "ord|, t."name" -- "'],
    ["pg", 'SELECT "ord|, upper("name") -- "'],
    ["pg", 'SELECT "ord|,("name") -- "'],
    ["pg", 'SELECT "ord|, "name" -- "'],
    ["tsql", 'SELECT "ord|, t."name" -- "'],
    ["mySql", "SELECT `ord|, t.`name` -- `"],
    ["oracle", 'SELECT "Ord|, t."Name" -- "'],
    ["sqlite", 'SELECT "ord|, lower("name") -- "'],
    ["duckDb", 'SELECT "ord|, t."name" -- "'],
  ] as const)("%s: none on an unclosed quoted name (%s)", (dialect, sql) => {
    expect(span(sql, dialect)).toBeNull();
  });

  // Punctuation and operators inside a closed quoted name are the name's own (review 2026-12-08 round 3).
  it.each([
    ["tsql", "SELECT [E|-mail] FROM t", "[E-mail]"],
    ["tsql", "SELECT [Price |(USD)] FROM t", "[Price (USD)]"],
    ["tsql", "SELECT [Sales|, 2024] FROM t", "[Sales, 2024]"],
    ["pg", 'SELECT "e|-mail" FROM t', '"e-mail"'],
    ["mySql", "SELECT `a|+b` FROM t", "`a+b`"],
    ["oracle", 'SELECT "% Comp|lete" FROM t', '"% Complete"'],
    // A keyword or variable glued to a closed name (no space) leaves it whole.
    ["tsql", "SELECT [co|l]FROM t", "[col]"],
    ["tsql", "SET @x=[co|l]@v", "[col]"],
    ["pg", 'SELECT "co|l"FROM t', '"col"'],
    ["mySql", "SELECT `co|l`FROM t", "`col`"],
    ["sqlite", 'SELECT "co|l"FROM t', '"col"'],
    ["duckDb", 'SELECT "a""|b" FROM t', '"a""b"'],
    // Glued keyword and a second quoted name (minified or generated SQL) leave the first one whole (review round 7).
    ["tsql", 'SELECT "co|l"AS"alias" FROM t', '"col"'],
    ["tsql", "SELECT [co|l]AS[a b] FROM t", "[col]"],
    ["pg", 'SELECT "co|l"FROM"t"', '"col"'],
    ["pg", 'SELECT U&"d|x"AS"x"', '"dx"'],
    ["mySql", "SELECT `co|l`AS`alias`", "`col`"],
    ["oracle", 'SELECT "co|l"FROM"t"@"link"', '"col"'],
    ["sqlite", "SELECT [co|l]AS[alias]", "[col]"],
    ["duckDb", 'SELECT "co|l"AS"alias"', '"col"'],
  ] as const)("%s: a quoted name with punctuation is whole (%s)", (dialect, sql, expected) => {
    expect(span(sql, dialect)).toBe(expected);
  });

  it.each([
    ["a SQL function body", "CREATE FUNCTION f() RETURNS int LANGUAGE sql AS $$ SELECT x| FROM t $$", "x"],
    ["a DO block", 'DO $$ BEGIN PERFORM "Ord|er Details" FROM t; END $$', '"Order Details"'],
  ])("pg: in %s the name is read as code", (_, sql, expected) => {
    expect(span(sql, "pg")).toBe(expected);
  });

  // An unclosed quote on a later line did not change how this name was read (review 2026-12-08 round 4).
  it.each([
    ["tsql", "SELECT Ord|ers FROM t;\nSELECT 'abc"],
    ["tsql", "SELECT Ord|ers FROM t;\nGO\nSELECT [abc"],
    ["pg", "SELECT Ord|ers FROM t;\nCREATE FUNCTION f() RETURNS int AS $$ BEGIN"],
    ["mySql", 'SELECT Ord|ers FROM t;\nSELECT "abc'],
    ["oracle", "SELECT Ord|ers FROM t;\nPROMPT Don't do it\n"],
    ["oracle", "SELECT Ord|ers FROM t;\r\nREM it's\r\n"],
  ] as const)("%s: an unclosed quote further down leaves the name whole (%s)", (dialect, sql) => {
    expect(span(sql, dialect)).toBe("Orders");
  });

  it("out-of-range offsets are no name", () => {
    expect(wordSpanAt("SELECT a", -1, "tsql")).toBeNull();
    expect(wordSpanAt("SELECT a", 99, "tsql")).toBeNull();
    expect(wordSpanAt("SELECT a", Number.NaN, "tsql")).toBeNull();
  });
});

// OPEN-ITEMS 2026-12-08 ("Pick columns…" palette nits): where the picked columns go and the spaces around them, so
// they neither split nor join a token, on every engine's tokens.
describe("columnsInsertion: the place and the spaces for picked columns", () => {
  const place = (sql: string, dialect: Dialect = "tsql") => {
    const { text, offset } = at(sql);
    const p = columnsInsertion(text, offset, dialect);
    return `${text.slice(0, p.at)}${p.lead ? "␣" : ""}C${p.trail ? "␣" : ""}${text.slice(p.at)}`;
  };
  it.each([
    ["tsql", "SELECT [a]|[b] FROM t", "SELECT [a]␣C␣[b] FROM t"],
    ["tsql", "SELECT 1|abc", "SELECT 1␣C␣abc"],
    ["tsql", "SELECT COUNT|(*) FROM t", "SELECT COUNT(*)␣C FROM t"],
    ["pg", "SELECT count|(x, (1)) FROM t", "SELECT count(x, (1))␣C FROM t"],
    ["tsql", "SELECT COUNT|(", "SELECT COUNT(␣C"],
    ["tsql", "SELECT dbo|. FROM t", "SELECT dbo.␣C FROM t"],
    ["tsql", "SELECT 'abc'| FROM t", "SELECT 'abc'␣C FROM t"],
    ["pg", "SELECT t.*| FROM t", "SELECT t.*␣C FROM t"],
    ["mySql", "SELECT `a`|b FROM t", "SELECT `a`␣C␣b FROM t"],
    ["oracle", 'SELECT |"Name" FROM t', 'SELECT C␣"Name" FROM t'],
    ["sqlite", "SELECT |(SELECT 1)", "SELECT C␣(SELECT 1)"],
    ["duckDb", "SELECT a, |b FROM t", "SELECT a, C␣b FROM t"],
    ["clickHouse", "SELECT a|, b FROM t", "SELECT a␣C, b FROM t"],
    ["cockroachDb", "SELECT | FROM t", "SELECT C FROM t"],
    // The caret's place is kept inside a string, a comment or a token the caret splits.
    ["tsql", "SELECT 'ab|c'", "SELECT 'abC|c'".replace("|", "")],
    ["tsql", "SELECT N|'abc'", "SELECT NC'abc'"],
    ["pg", "SELECT 1 -- no|te", "SELECT 1 -- noCte"],
  ] as const)("%s: %s", (dialect, sql, want) => {
    expect(place(sql, dialect)).toBe(want);
  });
  it("an offset out of range is kept as given, with no space", () => {
    expect(columnsInsertion("SELECT a", 99, "tsql")).toEqual({ at: 99, lead: false, trail: false });
  });
});
