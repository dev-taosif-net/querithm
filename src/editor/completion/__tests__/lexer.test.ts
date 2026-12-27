import { describe, it, expect, beforeEach } from "vitest";
import { DIALECT_LIST } from "../../../engines";
import type { Dialect } from "../../../ipc/contract";
import { CACHE_MAX_CHARS, clearTokenCache, getStream, retainTokenStreams, tokenCacheSize, tokenize, type Token } from "../lexer";

/** "kind:source text" per token. */
const kt = (text: string, dialect: Dialect = "tsql") => tokenize(text, dialect).map((t) => `${t.kind}:${text.slice(t.start, t.end)}`);
const one = (text: string, dialect: Dialect = "tsql"): Token => {
  const toks = tokenize(text, dialect);
  expect(toks).toHaveLength(1);
  return toks[0];
};
const shape = (toks: Token[]) => toks.map((t) => `${t.kind}:${t.start}:${t.end}:${t.open ? 1 : 0}${t.cut ? ":cut" : ""}${t.data ? ":data" : ""}`);

describe("lexer: comments", () => {
  it("line comment stops before CRLF", () => {
    expect(kt("-- hi\r\nSELECT")).toEqual(["comment:-- hi", "keyword:SELECT"]);
    expect(tokenize("-- hi", "tsql")[0].line).toBe(true);
  });
  it("line comment at end of text runs to the end", () => expect(kt("SELECT 1 --")).toEqual(["keyword:SELECT", "number:1", "comment:--"]));
  it("block comments nest", () => expect(kt("/* a /* b */ c */ SELECT", "pg")).toEqual(["comment:/* a /* b */ c */", "keyword:SELECT"]));
  it("unterminated block comment is open and runs to the end", () => {
    const t = one("/* never closed");
    expect(t.open).toBe(true);
    expect(t.end).toBe(15);
    expect(one("/*").open).toBe(true);
  });
  it("closed block comment is not open", () => expect(one("/* x */").open).toBeUndefined());
  it("comments are merged into source order with code", () => {
    expect(kt("SELECT /*c*/ 1 -- d")).toEqual(["keyword:SELECT", "comment:/*c*/", "number:1", "comment:-- d"]);
  });
});

describe("lexer: #", () => {
  it("a \\ escapes a quote in a quoted name on ClickHouse only", () => {
    const names = (d: Dialect) => tokenize("select \"a\\\"b\", `c\\\\`, \"d\\te\" from t", d).filter((t) => t.kind === "qident").map((t) => t.value);
    expect(names("clickHouse")).toEqual(['a"b', "c\\", "d\te"]);
    expect(names("pg")[0]).toBe("a\\");
  });
  it("ClickHouse: a comment only before a space or a !, as the server reads it", () => {
    expect(kt("select 1 # it's\n#! it's\n#x 'a'", "clickHouse")).toEqual(["keyword:select", "number:1", "comment:# it's", "comment:#! it's", "operator:#", "ident:x", "string:'a'"]);
    for (const t of ["#", "#\n", "#\t'a'", "##"]) expect(tokenize(t, "clickHouse").some((x) => x.kind === "comment"), JSON.stringify(t)).toBe(false);
  });
  it("MySQL: always a comment; elsewhere never", () => {
    for (const t of ["#x", "# x", "#! x", "#"]) expect(kt(t, "mySql")).toEqual([`comment:${t}`]);
    for (const d of DIALECT_LIST.filter((x) => x !== "mySql" && x !== "clickHouse")) expect(tokenize("# x", d).some((t) => t.kind === "comment"), d).toBe(false);
  });
  it("ClickHouse: what is typed behind the # makes it a comment and takes it back", () => {
    for (const [before, after] of [["select 1;\n#it's a\nselect 'b';", "select 1;\n# it's a\nselect 'b';"], ["#", "#!"], ["a #\n'b'", "a # \n'b'"]]) for (const [from, to] of [[before, after], [after, before]]) {
      clearTokenCache();
      getStream(from, "clickHouse");
      const s = getStream(to, "clickHouse");
      expect(shape([...s.code, ...s.comments].sort((x, y) => x.start - y.start)), to).toEqual(shape(tokenize(to, "clickHouse")));
    }
  });
});

describe("lexer: CQL", () => {
  it("-- and // both start a line comment; elsewhere // is two operators", () => {
    expect(kt("a // b\n-- c\nd", "cql")).toEqual(["ident:a", "comment:// b", "comment:-- c", "ident:d"]);
    for (const d of DIALECT_LIST.filter((x) => x !== "cql")) expect(tokenize("a // b", d).some((t) => t.kind === "comment"), d).toBe(false);
  });
  it("comments do not nest", () => expect(kt("/* a /* b */ c", "cql")).toEqual(["comment:/* a /* b */", "ident:c"]));
  it("$$ strings take no tag, and a double-quoted name is a name", () => {
    expect(kt("$$ it's -- $$ x", "cql")).toEqual(["string:$$ it's -- $$", "ident:x"]);
    expect(one('"My ""T"""', "cql")).toMatchObject({ kind: "qident", value: 'My "T"' });
  });
  it("a uuid and a duration are one constant each; what only looks like one is not", () => {
    for (const c of ["50e84000-e29b-41d4-a716-446655440000", "a50e8400-e29b-41d4-a716-446655440000", "A50E8400-E29B-41D4-A716-44665544000F", "1h", "1h30m", "2MO", "15us", "15\u00b5s", "3ns", "1y2mo3w4d", "P1Y2M10DT2H30M", "PT1H", "P1W", "P0001-02-03T04:05:06"])
      expect(kt(c, "cql"), c).toEqual([`number:${c}`]);
    expect(kt("P1", "cql")).toEqual(["ident:P1"]);
    expect(kt("P1Yx", "cql")).toEqual(["ident:P1Yx"]);
    expect(kt("PT", "cql")).toEqual(["ident:PT"]);
    expect(kt("1e5", "cql")).toEqual(["number:1e5"]);
    expect(kt("0x1d", "cql")).toEqual(["number:0x1d"]);
    expect(kt("a50e8400-e29b-41d4-a716-44665544000", "cql").length).toBeGreaterThan(1); // one digit short
    expect(kt("{'a':P1Y,'b':a50e8400-e29b-41d4-a716-446655440000,'c'::v}", "cql")).toEqual(["operator:{", "string:'a'", "operator::", "number:P1Y", "punct:,", "string:'b'", "operator::", "number:a50e8400-e29b-41d4-a716-446655440000", "punct:,", "string:'c'", "operator::", "operator::", "ident:v", "operator:}"]);
    for (const d of DIALECT_LIST.filter((x) => x !== "cql")) expect(tokenize("1h30m", d).length, d).toBeGreaterThan(1);
  });
  it("a quoted name ends with its line, but for a reader that asks for the server's reading", () => {
    expect(kt('"a\nb" c', "cql")).toHaveLength(3);
    expect(tokenize('"a\nb" c', "cql", { longNames: true }).map((t) => t.kind)).toEqual(["qident", "ident"]);
  });
});

describe("lexer: strings", () => {
  it("doubled quote is an escape, not a terminator", () => expect(kt("'it''s' x")).toEqual(["string:'it''s'", "ident:x"]));
  it("unterminated string is open", () => {
    const t = one("'abc");
    expect(t).toMatchObject({ kind: "string", start: 0, end: 4, open: true });
  });
  it("lone quote at end of text", () => expect(one("'")).toMatchObject({ kind: "string", end: 1, open: true }));
  it("N'' unicode literal includes the prefix (both cases)", () => {
    expect(kt("N'abc'")).toEqual(["string:N'abc'"]);
    expect(kt("n'abc'")).toEqual(["string:n'abc'"]);
  });
  it("T-SQL has no E''/B''/X'' literals: the letter is an identifier", () => {
    expect(kt("E'a'")).toEqual(["ident:E", "string:'a'"]);
    expect(kt("X'ff'")).toEqual(["ident:X", "string:'ff'"]);
  });
  it("pg E'' honours backslash escapes; plain '' does not", () => {
    expect(kt("E'a\\'b' x", "pg")).toEqual(["string:E'a\\'b'", "ident:x"]);
    expect(kt("e'\\\\' x", "pg")).toEqual(["string:e'\\\\'", "ident:x"]);
    expect(kt("'a\\' x", "pg")).toEqual(["string:'a\\'", "ident:x"]);
  });
  it("pg B'' and X'' bit/hex literals", () => expect(kt("B'101' X'ff'", "pg")).toEqual(["string:B'101'", "string:X'ff'"]));
  it("pg E'' with a trailing backslash stays open and within bounds", () => {
    const t = one("E'abc\\", "pg");
    expect(t.open).toBe(true);
    expect(t.end).toBe(6);
  });
});

describe("lexer: quoted identifiers", () => {
  it("brackets with spaces and escaped ]]", () => {
    expect(one("[Order Details]").value).toBe("Order Details");
    expect(one("[a]]b]").upper).toBe("A]B");
  });
  it('double quotes with escaped ""', () => expect(one('"a""b"', "pg").value).toBe('a"b'));
  it("unterminated quoted identifier stops at end of line", () => {
    const toks = tokenize("[open\nx", "tsql");
    expect(toks[0]).toMatchObject({ kind: "qident", value: "open", end: 5, open: true });
    expect(toks[1]).toMatchObject({ kind: "ident", value: "x" });
  });
  it("pg has no bracket identifiers", () => expect(kt("[1]", "pg")).toEqual(["operator:[", "number:1", "operator:]"]));
});

describe("lexer: pg dollar quotes and parameters", () => {
  it("$$ and $tag$ strings record the tag length", () => {
    expect(one("$$ body $$", "pg")).toMatchObject({ kind: "string", tag: 2 });
    expect(one("$fn$ a $$ b $fn$", "pg")).toMatchObject({ kind: "string", tag: 4, end: 16 });
  });
  it("unterminated dollar quote is open to the end", () => expect(one("$body$ BEGIN", "pg")).toMatchObject({ open: true, end: 12 }));
  it("$n positional parameters", () => {
    expect(one("$12", "pg")).toMatchObject({ kind: "param", value: "$12" });
  });
  it("a bare $ or $name without closing $ is not a string", () => {
    expect(kt("$", "pg")).toEqual(["operator:$"]);
    expect(kt("$a x", "pg")).toEqual(["operator:$", "ident:a", "ident:x"]);
  });
  it(":name parameter vs :: cast vs := assignment", () => {
    expect(kt(":name", "pg")).toEqual(["param::name"]);
    expect(kt("a::int", "pg")).toEqual(["ident:a", "operator:::", "ident:int"]);
    expect(kt("v := 1", "pg")).toEqual(["ident:v", "operator::=", "number:1"]);
  });
  it("T-SQL treats $ as an operator", () => expect(kt("$1")).toEqual(["operator:$", "number:1"]));
});

describe("lexer: variables, numbers, operators", () => {
  it("bare @ is a variable token in T-SQL and an operator in pg", () => {
    expect(one("@")).toMatchObject({ kind: "variable", value: "@" });
    expect(kt("a @> b", "pg")).toEqual(["ident:a", "operator:@>", "ident:b"]);
  });
  it("decimals, exponents and leading dots", () => {
    expect(kt("1.5e-3")).toEqual(["number:1.5e-3"]);
    expect(kt("2E10")).toEqual(["number:2E10"]);
    expect(kt(".5")).toEqual(["number:.5"]);
    expect(kt("1.")).toEqual(["number:1."]);
  });
  it("an incomplete exponent is not part of the number", () => expect(kt("1e+")).toEqual(["number:1", "ident:e", "operator:+"]));
  it("hex literals in T-SQL only", () => {
    expect(kt("0x1F")).toEqual(["number:0x1F"]);
    expect(kt("0x1F", "pg")).toEqual(["number:0", "ident:x1F"]);
  });
  it("dots between identifiers are punctuation, not numbers", () => expect(kt("a.b")).toEqual(["ident:a", "punct:.", "ident:b"]));
  it("T-SQL compound operators", () => {
    expect(kt("x+=1")).toEqual(["ident:x", "operator:+=", "number:1"]);
    expect(kt("a<>b")).toEqual(["ident:a", "operator:<>", "ident:b"]);
    expect(kt("a->b")).toEqual(["ident:a", "operator:-", "operator:>", "ident:b"]);
  });
  it("pg picks the longest JSON operator", () => {
    expect(kt("j->>'k'", "pg")).toEqual(["ident:j", "operator:->>", "string:'k'"]);
    expect(kt("j#>>'{a}'", "pg")).toEqual(["ident:j", "operator:#>>", "string:'{a}'"]);
  });
  it("pg # is not an identifier character", () => expect(kt("#tmp", "pg")).toEqual(["operator:#", "ident:tmp"]));
});

describe("lexer: words and whitespace", () => {
  it("keywords vs identifiers; upper is uppercased, value keeps the source", () => {
    const [s, x] = tokenize("select myCol", "tsql");
    expect(s).toMatchObject({ kind: "keyword", upper: "SELECT", value: "select" });
    expect(x).toMatchObject({ kind: "ident", upper: "MYCOL", value: "myCol" });
  });
  it("non-ASCII identifiers", () => expect(one("Ünïcode")).toMatchObject({ kind: "ident", value: "Ünïcode" }));
  it("$ inside an identifier", () => expect(one("a$b")).toMatchObject({ kind: "ident", value: "a$b" }));
  it("non-breaking space, BOM and line separators are whitespace", () => {
    expect(kt("SELECT x y﻿z")).toEqual(["keyword:SELECT", "ident:x", "ident:y", "ident:z"]);
  });
  it("null text yields no tokens", () => expect(tokenize(null as unknown as string, "tsql")).toEqual([]));
});

describe("lexer: GO separators", () => {
  it("GO with a count and a trailing comment", () => {
    const toks = tokenize("SELECT 1\n  GO 3 -- thrice", "tsql");
    const go = toks.find((t) => t.kind === "go")!;
    expect(go.count).toBe(3);
    expect(go.value).toBe("GO 3");
    expect(toks[toks.length - 1].kind).toBe("comment");
  });
  it("GO followed by other code on the line is not a separator", () => {
    expect(tokenize("GO;", "tsql").some((t) => t.kind === "go")).toBe(false);
    expect(tokenize("SELECT 1 GO", "tsql").some((t) => t.kind === "go")).toBe(false);
  });
  it("GO after a BOM and on CRLF lines", () => {
    expect(tokenize("﻿GO", "tsql")[0].kind).toBe("go");
    expect(tokenize("SELECT 1\r\ngo\r\nSELECT 2", "tsql").filter((t) => t.kind === "go")).toHaveLength(1);
  });
  it("GO without a count has no count property", () => expect(one("GO").count).toBeUndefined());
  it("pg has no GO separator", () => expect(one("GO", "pg").kind).not.toBe("go"));
});

describe("lexer: token stream cache", () => {
  beforeEach(() => clearTokenCache());

  it("splits code, comments and marks", () => {
    const s = getStream("DECLARE @x int; -- c\nGO\nCREATE TABLE t (a int)\nALTER TABLE t ADD b int", "tsql");
    expect(s.comments).toHaveLength(1);
    expect(s.code.every((t) => t.kind !== "comment")).toBe(true);
    expect(s.marks.map((t) => t.upper)).toEqual(["DECLARE", "GO", "CREATE", "ALTER"]);
  });
  it("returns the same stream for the same text and dialect", () => {
    const a = getStream("SELECT 1", "tsql");
    expect(getStream("SELECT 1", "tsql")).toBe(a);
    expect(getStream("SELECT 1", "pg")).not.toBe(a);
  });
  it("clearTokenCache forces a re-lex", () => {
    const a = getStream("SELECT 1", "tsql");
    clearTokenCache();
    expect(getStream("SELECT 1", "tsql")).not.toBe(a);
  });
  it("keeps the four most recently used streams", () => {
    const a = getStream("a", "tsql");
    const b = getStream("b", "tsql");
    getStream("c", "tsql");
    getStream("d", "tsql");
    expect(getStream("a", "tsql")).toBe(a); // hit: moves a to the front
    getStream("e", "tsql"); // evicts b, the least recently used
    expect(getStream("a", "tsql")).toBe(a);
    expect(getStream("b", "tsql")).not.toBe(b);
  });
  // Its own time limit: lexing a text past CACHE_MAX_CHARS three times takes about 1.0-1.1 s alone (3 runs,
  // 2026-12-15) and timed out at the default 5 s in full runs on a loaded machine. Not a timing test: about 27x.
  it("M4: a large text no longer typed in is not kept behind the newest one (total character cap)", { timeout: 30_000 }, () => {
    const big = "SELECT 1; ".repeat(Math.ceil(CACHE_MAX_CHARS / 10) + 10);
    const a = getStream(big, "tsql");
    expect(getStream(big, "tsql")).toBe(a); // the newest entry is kept whatever its size
    getStream("select 2", "tsql");
    expect(tokenCacheSize()).toBe(1); // the big one went
    expect(getStream(big, "tsql")).not.toBe(a);
  });
  it("M4: retainTokenStreams drops the streams of texts no open model has", () => {
    const a = getStream("SELECT 1", "tsql");
    const b = getStream("SELECT 22", "tsql");
    retainTokenStreams((n) => n === "SELECT 22".length);
    expect(tokenCacheSize()).toBe(1);
    expect(getStream("SELECT 22", "tsql")).toBe(b);
    expect(getStream("SELECT 1", "tsql")).not.toBe(a);
  });
  it("incremental re-lex of a large pg script matches a fresh tokenization", () => {
    let text = Array.from({ length: 200 }, (_, i) => `SELECT o.order_id, 'v${i}'::text FROM orders o -- row ${i}`).join("\n");
    getStream(text, "pg");
    const edits: [number, number, string][] = [
      [3000, 0, "$$"], [6000, 0, "$$"], [100, 0, "/*"], [9000, 0, "*/"], [4500, 3, ""], [7000, 0, "E'\\'"],
    ];
    for (const [pos, del, ins] of edits) {
      text = text.slice(0, pos) + ins + text.slice(pos + del);
      const s = getStream(text, "pg");
      const got = [...s.code, ...s.comments].sort((x, y) => x.start - y.start);
      expect(shape(got)).toEqual(shape(tokenize(text, "pg")));
    }
  });
  // The re-lex restarts at the run of non-space characters holding an edit, not at its line (completion audit M16):
  // random edits on one long line and on GO lines, every dialect, must still give a fresh tokenization's tokens.
  it("incremental re-lex mid-line matches a fresh tokenization (random edits, every dialect)", () => {
    const pieces = ["'", '"', "`", "[", "]", "--", "/*", "*/", "$$", "$1", ":x", "::", "q'[", "N'", "E'\\'", "#", " ", "\n", "GO", "\nGO\n", "GO 2", " BATCH ", "x", "1.5", "-", "(", ")", ";", "@v", "\r\n", "1h", "P1Y", "a50e8400-e29b-41d4-a716-446655440000"];
    let seed = 7;
    const rnd = (n: number) => { seed = (seed * 1103515245 + 12345) & 0x7fffffff; return seed % n; };
    for (const d of ["tsql", "pg", "mySql", "sqlite", "duckDb", "oracle", "clickHouse", "cql"] as const) {
      clearTokenCache();
      let text = Array.from({ length: 40 }, (_, i) => `SELECT o.c${i}, 'v ${i}', "q ${i}" FROM t${i} o WHERE o.x = :p AND y::int > 1; `).join("") +
        "\nGO\nSELECT 1\n  GO  \nSELECT a FROM b -- c\n";
      getStream(text, d);
      for (let e = 0; e < 150; e++) {
        const pos = rnd(text.length + 1);
        const del = rnd(4) === 0 ? rnd(6) : 0;
        const ins = del && rnd(2) ? "" : pieces[rnd(pieces.length)];
        text = text.slice(0, pos) + ins + text.slice(pos + del);
        const s = getStream(text, d);
        const fresh = tokenize(text, d);
        expect(shape([...s.code, ...s.comments].sort((x, y) => x.start - y.start)), `${d} edit ${e} at ${pos}: -${del} +${JSON.stringify(ins)}`).toEqual(shape(fresh));
        const marks = fresh.filter((t) => t.kind === "go" || ((t.kind === "keyword" || t.kind === "ident") && ["DECLARE", "CREATE", "ALTER", ...(d === "cql" ? ["BATCH"] : d === "clickHouse" ? ["FORMAT"] : d === "pg" ? ["STDIN"] : [])].includes(t.upper)));
        expect(s.marks.map((t) => t.start), `${d} marks after edit ${e}`).toEqual(marks.map((t) => t.start));
      }
    }
  });
  // What a client's line and rows make of an edit far from them: a `;` above, the line's first word, the `\\.` or the `;` that ends rows,
  // a `$tag$`'s partner. The texts are full of such lines, and each edit adds or takes a piece of one.
  it.each([
    ["pg", "\\echo it's\nselect 'a\nb';\n", "copy t (a) from stdin;\n1\tit's\n\\.\nselect 1;\n", ["\\", "\\echo ", "\\\\", "\\;", "--", "\n-- ", "copy ", "copy t from stdin;\n", " stdin", "\\copy t from stdin\n", "\\g\n", "\n\\.\n", "\\.", ";", "'", "$$", "/*", "*/", "\n", "\r\n", " ", "x"]],
    ["mySql", "\\! echo it's\nselect 'a\nb' \\G\n", "system echo it's\nselect \\N, 'a\nb';\n", ["\\", "\n\\d //\n", "\n\\d ;\n", "\ndelimiter //\n", "//", "\ndelimiter ;\n", "\\G", "\\N", "\\! ", "system ", "\nsource ", ":", ";", "'", "\"", "/*", "*/", "\n", "\r\n", " ", "x"]],
    ["sqlite", ".print it's\nselect 'a\nb';\n", ".mode x\n.print /* it's\nselect 1\n.a 'x\ny';\n", [".", ".print ", "\n.x ", ";", "'", "/*", "*/", "\n", "\r\n", " ", "x"]],
    ["duckDb", ".print it's $$\nselect 'a\nb';\n", ".mode x\n.print /* it's\nselect 1\n.a 'x\ny';\n", [".", ".print ", "\n.x ", ";", "'", "$$", "/*", "*/", "\n", "\r\n", " ", "x"]],
    ["oracle", "REM it's\nselect 'a\nb' from dual;\nprompt it's -\n it's more\n", "begin\n  execute immediate 'a\nb';\n  exit when x = 'a\nb';\nend;\n/\nset x 'y\n", ["REM ", "\nREM ", "\nwith function f is begin x; end; ", "function ", " as (", "begin ", "create or replace procedure ", "\n/\n", "/", "-", " -\n", "--", ";", "'", "q'[", "/*", "*/", "set ", " role ", "@", "\n", "\r\n", " ", "x"]],
    ["clickHouse", "insert into t format TSV\n1\tit's; a\n2\n;\nselect $$it's$$;\ninsert into t select * from input('a String') format CSV\nit's\n;\n", "insert into t (a) format JSONEachRow {\"a\": \"it's; b\"}; select 1 format CSV;\n", ["\\", "`", " format ", " format \"CSV\"\n", "format", "insert into t ", "TSV", "CSV\n", "CSV 1,\"a;\nb\";", "JSONEachRow ", ";", ";\n", "\n;", "-- x", "$$", "$", "$a$", "a", "'", "\"", "\\", "/*", "*/", "\n", "\r\n", " ", "(", ")", "select "]],
  ] as const)("incremental re-lex of client lines and rows matches a fresh tokenization (random edits): %s", (d, a, b, pieces) => {
    let seed = 11;
    const rnd = (n: number) => {
      // Math.imul: a product over 2^53 loses its low bits, and the texts soon repeat.
      seed = (seed + 0x6d2b79f5) | 0;
      const x = Math.imul(seed ^ (seed >>> 15), 1 | seed), y = (x + Math.imul(x ^ (x >>> 7), 61 | x)) ^ x;
      return ((y ^ (y >>> 14)) >>> 0) % n;
    };
    for (let round = 0; round < 12; round++) {
      clearTokenCache();
      // Every third script is long enough for the states kept on the way (ClientLines.checks).
      let text = Array.from({ length: round % 3 === 2 ? 150 : 12 }, (_, i) => (i % 3 === 0 ? `select a${i}, 'v ${i}' from t${i};\n` : rnd(2) ? a : b)).join("") + `-- ${"x".repeat(2000)}\n`;
      getStream(text, d);
      for (let e = 0; e < 60; e++) {
        const pos = rnd(text.length - 1900), del = rnd(3) === 0 ? 1 + rnd(8) : 0, ins = del && rnd(2) ? "" : pieces[rnd(pieces.length)];
        text = text.slice(0, pos) + ins + text.slice(pos + del);
        const s = getStream(text, d), got = shape([...s.code, ...s.comments].sort((x, y) => x.start - y.start)), fresh = shape(tokenize(text, d));
        if (got.join() !== fresh.join()) expect(got, `${d} round ${round} edit ${e} at ${pos}: -${del} +${JSON.stringify(ins)} in ${JSON.stringify(text.slice(Math.max(0, pos - 80), pos + 80))}`).toEqual(fresh);
      }
    }
  });
  // Found by random edits: [before the edit, what it takes, what it adds, behind it].
  it.each([
    ["clickHouse", "insert into t format JSONEachRow {\"a\": \"b;\nselect 1 format CSV;\nselect ", "", "\"", ";"],
    ["clickHouse", "insert into t format CSV\n1,\"b\n;\nselect 1 format CSV;\nselect \"", "", "x", "\";"],
    ["pg", "co", "", ";", "py from stdin\\\n'';s\n\\."],
    ["pg", ",", "", "\\.", "0;\ncopy t from stdin;c\n\\."],
    ["pg", "e\\", "", "\\\\", "n;\n\\s\ncopy t from stdin;\n1\n\\."],
    ["pg", "copy t from stdin;stdin\\ ", "s\n\\.\n", "\\.", "1$\n\\."],
    ["pg", "\\", "", "\n", "$o\ncopy t from stdin; select 2\n1\n\\."],
  ] as const)("incremental re-lex: an edit far from rows decides where they are: %s, %j", (d, head, del, ins, tail) => {
    clearTokenCache();
    const behind = `${tail}\n;\n-- ${"x".repeat(2100)}\n`;
    getStream(head + del + behind, d);
    const text = head + ins + behind, s = getStream(text, d);
    expect(shape([...s.code, ...s.comments].sort((x, y) => x.start - y.start))).toEqual(shape(tokenize(text, d)));
  });
  // Commented out, a COPY has no rows any more: its line holds no code then, and the rows stayed a comment.
  it.each([
    ["copy t from stdin;", ""], ["\\copy t from stdin", ""], ["copy t from stdin;", "select 1; -- it's old; delete from b;\nselect 2;\n"], ["\\copy t from stdin", "select 1;\n"],
  ])("incremental re-lex: a COPY that is commented out leaves no rows behind: %j, %j", (copy, below) => {
    const above = "select a, b from tt;\n".repeat(110), rest = `${copy}\n1\tit's\n\\.\n${below}`;
    for (const [before, after] of [["", "-- "], ["-- ", ""]]) {
      clearTokenCache();
      getStream(above + before + rest, "pg");
      const text = above + after + rest, s = getStream(text, "pg");
      expect(shape([...s.code, ...s.comments].sort((x, y) => x.start - y.start))).toEqual(shape(tokenize(text, "pg")));
      expect(s.rows).toHaveLength(after ? 0 : 1);
    }
  });
  it("incremental re-lex: a format's name that is changed decides whether a quote in its rows is open", () => {
    clearTokenCache();
    const text = (format: string, quote: string) => `insert into t format ${format}\n1,"b\n;\nselect 1 format JSON;\n${"select a, b from tt;\n".repeat(110)}select ${quote}x from y;`;
    for (const t of [text("TSV", ""), text("CSV", ""), text("CSV", '"')]) {
      const s = getStream(t, "clickHouse");
      expect(shape([...s.code, ...s.comments].sort((x, y) => x.start - y.start))).toEqual(shape(tokenize(t, "clickHouse")));
      expect(s.rows.map((r) => !!r.unclosed)).toEqual(t.includes("CSV") ? [!t.includes('"x')] : [false]);
    }
  });
  // Typing in a row re-lexed the whole script on every key: 72 ms (p50) at 482 KB.
  it.each([
    ["pg", "copy t from stdin;\n", "1\tit's\n", "\\.\n"], ["pg", "\\copy t from stdin\n", "1\tit's\n", "\\.\n"],
    ["clickHouse", "insert into t format CSV\n", "1,\"it's; a\"\n", ";\n"],
  ] as const)("incremental re-lex: typing in rows moves only their end: %s, %j", (d, head, row, end) => {
    clearTokenCache();
    const plain = "select a, 'b' from t where c = 1;\n".repeat(2_000), start = plain + head + row.repeat(20);
    let text = start + row.repeat(20) + end + plain;
    let s = getStream(text, d);
    const kept = s.code[0], last = s.code[s.code.length - 1];
    for (const [typed, taken] of [["7", 0], [" ", 0], ["x\n8", 0], ["", 2], ["$", 0]] as const) {
      text = text.slice(0, start.length + 1) + typed + text.slice(start.length + 1 + taken);
      s = getStream(text, d);
      // A `$` may close a ClickHouse `$tag$` far above.
      if (typed !== "$" || d === "pg") expect([s.code[0], s.code[s.code.length - 1]].map((t, i) => t === [kept, last][i]), typed).toEqual([true, true]);
      expect(shape([...s.code, ...s.comments].sort((x, y) => x.start - y.start))).toEqual(shape(tokenize(text, d)));
      expect(s.rows).toHaveLength(1);
      expect(s.code.concat(s.comments)).toContain(s.rows[0]);
    }
  });
  // At the last row's end the whole script was lexed again on every key: 38 to 51 ms (p50) at 468 KB.
  it.each([
    ["TSV", "1\ta", "\n;\n"], ["TSV", "1\ta", ";\n"], ["TSV", "1\ta\n", ";\n"], ["TSV", "1\ta", ""], ["TSV", "1\ta\n", "\n\n"], ["TSV", "1\ta", "\n; -- it's b\n"],
    ["CSV", "1,\"it's; a\"", "\n;\n"], ["JSONEachRow", "{\"a\":\"it's; a\"}", "\n;\n"], ["TSV", "1\ta", "\n"],
  ])("incremental re-lex: typing at the end of the last row leaves the rest alone: %s, %j, %j", (format, row, end) => {
    clearTokenCache();
    const plain = "select a, 'b' from t where c = 1;\n".repeat(2_000), start = `${plain}insert into t format ${format}\n${row}`;
    let text = start + end + (end.includes(";") ? plain : ""), at = start.length;
    const kept = getStream(text, "clickHouse").code[0];
    // Typed, a blank, a new row, Backspace over all of it, and a paste over the blanks behind the row.
    for (const [taken, typed, over] of [[0, "7", 0], [0, "'", 0], [0, " ", 0], [0, "8", 0], [0, "\n", 0], [0, "9\tit's", 0], [1, "", 0], [6, "", 0], [2, "", 0], [2, "", 0], [0, "5", end.startsWith("\n") ? 1 : 0]] as const) {
      text = text.slice(0, at - taken) + typed + text.slice(at + over);
      at += typed.length - taken;
      const s = getStream(text, "clickHouse");
      expect(s.code[0] === kept, JSON.stringify([taken, typed])).toBe(true);
      expect(shape([...s.code, ...s.comments].sort((x, y) => x.start - y.start))).toEqual(shape(tokenize(text, "clickHouse")));
      expect(s.rows).toHaveLength(1);
      expect(s.code).toContain(s.rows[0]);
    }
  });
  it.each(["select $$it's @$$;", "select $$it's$$@;", "select $a$it's @$a$;"])("incremental re-lex: typing beside a $tag$ that stays leaves the text above alone: %s", (line) => {
    clearTokenCache();
    const above = "select a, 'b' from t where c = 1;\n".repeat(2_000), at = above.length + line.indexOf("@");
    let text = above + line.replace("@", "");
    const kept = getStream(text, "clickHouse").code[0];
    for (const typed of ["x", "7", " "]) {
      text = text.slice(0, at) + typed + text.slice(at);
      const s = getStream(text, "clickHouse");
      expect(s.code[0] === kept, typed).toBe(true);
      expect(shape(s.code)).toEqual(shape(tokenize(text, "clickHouse")));
    }
  });
  it("incremental re-lex: a PL/SQL unit opened or closed far above decides whether a line is SQL*Plus's", () => {
    // Over 256 tokens between the edit and the line, so that the states kept on the way (ClientLines.checks) decide.
    const body = "  x := x + 1;\n".repeat(400), lines = "REM it's old\nselect 'a\nb' from dual;\nPROMPT it's new\n".repeat(3);
    const whole = (text: string) => { const s = getStream(text, "oracle"); return shape([...s.code, ...s.comments].sort((x, y) => x.start - y.start)); };
    const plain = `select 1 from dual;\n${body}${lines}${body}/\n${lines}`;
    for (const [open, close] of [["begin\n", ""], ["create procedure p is ", ""], ["begin null; end;\n", "/\n"]]) {
      clearTokenCache();
      expect(whole(plain)).toEqual(shape(tokenize(plain, "oracle")));
      for (const text of [open + plain, open + close + plain, open + plain, plain]) expect(whole(text)).toEqual(shape(tokenize(text, "oracle")));
      expect(shape(tokenize(open + plain, "oracle"))).not.toEqual(shape(tokenize(open + close + "/\n" + plain, "oracle")));
    }
  });
  // Typed below a script that had no such line, it read every token above it again on each key: 16 to 20 ms (p50) at 468 KB.
  it.each([["oracle", "REM don't"], ["sqlite", ".print don't"], ["duckDb", ".print don't"], ["mySql", "system don't"]] as const)("incremental re-lex: typing on a client's line keeps what is known of the text above: %s", (d, line) => {
    clearTokenCache();
    let text = "select a, b from t where c = 1;\n".repeat(500) + "\n";
    getStream(text, d);
    for (const c of `${line} run`) {
      text = `${text.slice(0, -1)}${c}\n`;
      expect(shape(getStream(text, d).code)).toEqual(shape(tokenize(text, d)));
    }
    const { checks, code } = getStream(text, d);
    // One every 256 tokens.
    expect(checks.length).toBe(Math.floor(code.length / 256));
    expect(checks.every((c, i) => c.token === code[256 * (i + 1)])).toBe(true);
  });
  it("incremental re-lex: an unterminated name or a -- comment at a line's end is lengthened by what is typed after it", () => {
    const filler = "SELECT a, b FROM t; ".repeat(150); // over the incremental re-lex's 2,000 characters
    for (const [text, at, del, ins] of [
      [`${filler}SELECT "q x FROM t WHERE \r\nSELECT 1`, `${filler}SELECT "q x FROM t WHERE `.length, 0, "x"], // a quoted name stopped by the CR
      [`${filler}SELECT 1 -- note \r\nSELECT 2 -- two\r\nSELECT 3`, `${filler}SELECT 1 -- note \r`.length, 1, ""], // the LF after its CR deleted
    ] as const) {
      clearTokenCache();
      getStream(text, "pg");
      const next = text.slice(0, at) + ins + text.slice(at + del);
      expect(shape([...getStream(next, "pg").code, ...getStream(next, "pg").comments].sort((x, y) => x.start - y.start))).toEqual(shape(tokenize(next, "pg")));
    }
  });
  it("incremental re-lex with CRLF line endings matches a fresh tokenization", () => {
    let text = Array.from({ length: 150 }, (_, i) => `SELECT [c${i}], N'x' FROM dbo.T${i}\r\nGO`).join("\r\n");
    getStream(text, "tsql");
    for (const [pos, del, ins] of [[2500, 0, "["], [2600, 0, "'"], [4000, 2, ""], [100, 0, "GO\r\n"]] as [number, number, string][]) {
      text = text.slice(0, pos) + ins + text.slice(pos + del);
      const s = getStream(text, "tsql");
      expect(shape([...s.code, ...s.comments].sort((x, y) => x.start - y.start))).toEqual(shape(tokenize(text, "tsql")));
      expect(s.marks.map((t) => t.start)).toEqual(tokenize(text, "tsql").filter((t) => t.kind === "go").map((t) => t.start));
    }
  });
});

describe("lexer: SQLite rules", () => {
  it("quotes names with \"…\", […] and `…`; strings with '…'; X'…' is a blob literal", () => {
    expect(kt(`SELECT "a""b", [c d], \`e\`\`f\`, 'it''s', X'0A1b' FROM t`, "sqlite")).toEqual([
      "keyword:SELECT", 'qident:"a""b"', "punct:,", "qident:[c d]", "punct:,", "qident:`e``f`", "punct:,", "string:'it''s'", "punct:,",
      "string:X'0A1b'", "keyword:FROM", "ident:t",
    ]);
    expect(tokenize("`e``f`", "sqlite")[0].value).toBe("e`f");
  });
  it("reads ? ?NNN :name @name $name as parameters", () => {
    expect(kt("WHERE a = ? AND b = ?2 AND c = :c AND d = @d AND e = $e", "sqlite").filter((t) => t.startsWith("param:"))).toEqual([
      "param:?", "param:?2", "param::c", "param:@d", "param:$e",
    ]);
  });
  it("block comments do not nest; operators include == -> ->> and ||", () => {
    expect(kt("/* a /* b */ x */", "sqlite")).toEqual(["comment:/* a /* b */", "ident:x", "operator:*", "operator:/"]);
    expect(kt("a == b || c -> d ->> e", "sqlite").filter((t) => t.startsWith("operator:"))).toEqual(["operator:==", "operator:||", "operator:->", "operator:->>"]);
  });
  it("has no GO separator and no @variables", () => {
    expect(kt("GO", "sqlite")).toEqual(["ident:GO"]);
    expect(tokenize("@x", "sqlite")[0].kind).toBe("param");
  });
});

describe("lexer: DuckDB rules", () => {
  it("reads $name, $1 and ? as parameters and $tag$…$tag$ as one string", () => {
    expect(kt("WHERE a = $name AND b = $1 AND c = ? AND d = $t$x;y$t$", "duckDb")).toEqual([
      "keyword:WHERE", "ident:a", "operator:=", "param:$name", "keyword:AND", "ident:b", "operator:=", "param:$1", "keyword:AND", "ident:c",
      "operator:=", "param:?", "keyword:AND", "ident:d", "operator:=", "string:$t$x;y$t$",
    ]);
  });
  it("block comments nest; operators include // :: -> == and **; [ ] are not names", () => {
    expect(kt("/* a /* b */ c */ x", "duckDb")).toEqual(["comment:/* a /* b */ c */", "ident:x"]);
    expect(kt("a // b :: c -> d == e ** f", "duckDb").filter((t) => t.startsWith("operator:"))).toEqual([
      "operator://", "operator:::", "operator:->", "operator:==", "operator:**",
    ]);
    expect(kt("[1, 2]", "duckDb")[0]).not.toMatch(/^qident/);
  });
  it("quotes names with \"…\" only; E'' strings take backslash escapes", () => {
    expect(kt(`SELECT "Mixed""Case", E'it\\'s', 'x''y'`, "duckDb")).toEqual([
      "keyword:SELECT", 'qident:"Mixed""Case"', "punct:,", "string:E'it\\'s'", "punct:,", "string:'x''y'",
    ]);
  });
});

describe("lexer: MySQL rules", () => {
  it("backticks quote names; '…' and \"…\" are strings with backslash escapes", () => {
    expect(kt(`SELECT \`a\`\`b\`, 'it\\'s', "say \\"hi\\"", 'x''y'`, "mySql")).toEqual([
      "keyword:SELECT", "qident:`a``b`", "punct:,", "string:'it\\'s'", "punct:,", 'string:"say \\"hi\\""', "punct:,", "string:'x''y'",
    ]);
  });
  it("# and '-- ' start line comments; --x does not; block comments do not nest", () => {
    expect(kt("SELECT 1 # note\nSELECT 2 -- note", "mySql")).toEqual(["keyword:SELECT", "number:1", "comment:# note", "keyword:SELECT", "number:2", "comment:-- note"]);
    expect(kt("SELECT 1--1", "mySql")).toEqual(["keyword:SELECT", "number:1", "operator:-", "operator:-", "number:1"]);
    expect(kt("/* a /* b */ x", "mySql")).toEqual(["comment:/* a /* b */", "ident:x"]);
  });
  it("@user and @@system variables; $ starts a name; <=> and := are operators", () => {
    expect(kt("SET @x := @@session_x + $total", "mySql")).toEqual(["keyword:SET", "variable:@x", "operator::=", "variable:@@session_x", "operator:+", "ident:$total"]);
    expect(kt("a <=> b", "mySql")).toEqual(["ident:a", "operator:<=>", "ident:b"]);
  });
  it("keeps T-SQL and PostgreSQL lexing as it was (no backticks there)", () => {
    expect(kt("`x`", "tsql")[0]).toBe("operator:`");
    expect(kt("#x", "pg")[0]).toBe("operator:#");
  });
});

// D4 S06: the sidecar's OracleTokenizer forms (OracleIntelligenceTests), read the same way here.
describe("lexer: Oracle rules", () => {
  it("reads alternative quoting q'X…X' and nq'X…X' as one string, whatever the delimiter, a lone ' and ; inside", () => {
    for (const lit of ["q'[it's; /]'", "q'{a}'", "q'(a)'", "q'<a>'", "q'!it's!'", "Q'#a'#'", "nq'[x]'", "NQ'|y|'", "q'.a.'"]) {
      expect(kt(`SELECT ${lit} FROM dual`, "oracle"), lit).toEqual(["keyword:SELECT", `string:${lit}`, "keyword:FROM", "ident:dual"]);
    }
  });

  it("an unterminated q'…' runs to the end, flagged open; q followed by a space is a name", () => {
    const t = tokenize("SELECT q'[never closed", "oracle")[1];
    expect([t.kind, t.end, t.open]).toEqual(["string", 22, true]);
    expect(kt("SELECT q 'a'", "oracle")).toEqual(["keyword:SELECT", "ident:q", "string:'a'"]);
  });

  it("binds :name, :1 and :\"name\"; := and => are operators", () => {
    expect(kt(`x := :a + :1 + :"Mixed" + :b#2`, "oracle")).toEqual([
      "ident:x", "operator::=", "param::a", "operator:+", "param::1", "operator:+", 'param::"Mixed"', "operator:+", "param::b#2",
    ]);
    expect(kt("f(p => 1)", "oracle")).toContain("operator:=>");
  });

  it("names hold # and $; 1..10 is a range; << >> are label operators; hints are comments", () => {
    expect(kt("FOR i IN 1..10 LOOP", "oracle")).toEqual(["keyword:FOR", "ident:i", "keyword:IN", "number:1", "operator:..", "number:10", "keyword:LOOP"]);
    expect(kt("SELECT t#1.c$x FROM t#1", "oracle")).toEqual(["keyword:SELECT", "ident:t#1", "punct:.", "ident:c$x", "keyword:FROM", "ident:t#1"]);
    expect(kt("<<outer>> BEGIN", "oracle")).toEqual(["operator:<<", "ident:outer", "operator:>>", "keyword:BEGIN"]);
    expect(kt("SELECT /*+ FULL(t) */ 1 --+ hint\nFROM dual", "oracle")).toEqual([
      "keyword:SELECT", "comment:/*+ FULL(t) */", "number:1", "comment:--+ hint", "keyword:FROM", "ident:dual",
    ]);
  });

  it("other dialects keep their lexing: q'…' is a name and a string there, # ends a name", () => {
    expect(kt("q'[x]'", "pg")[0]).toBe("ident:q");
    expect(kt("t#1", "pg")[0]).toBe("ident:t");
  });
});
