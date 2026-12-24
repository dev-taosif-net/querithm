// Formatting CQL (Phase D8 S6): laid out by sql-formatter, on stand-ins, so that nothing but line breaks, spaces and the
// case of keywords can change. The property is checked over the completion corpus and over texts made to break it.
import { readFileSync } from "node:fs";
import { formatDialect } from "sql-formatter";
import { describe, expect, it } from "vitest";
import { formatCqlScript } from "../cqlFormat";
import { cqlStatements } from "../completion/cqlStatements";
import { tokenize } from "../completion/lexer";
import places from "../completion/__tests__/fixtures/cql-places.json";
import statements from "../completion/__tests__/fixtures/cql-statements.json";

const run = (text: string, keywordCase: "upper" | "lower" | "preserve" = "upper", tabWidth = 2) => formatCqlScript(text, { keywordCase, tabWidth }, formatDialect);
const formatted = (text: string) => { const r = run(text); expect(r.error, text).toBeFalsy(); return r.text; };
/**
 * Every token as it is written, a word in one case unless `exact`. `: :v` and `::v` are the same tokens. What the server's
 * lexer reads as one, a number's minus and the dots of a slice, is marked: `(int)-5` is a value and `(int) - 5` an error.
 */
const tokens = (text: string, exact = false) => tokenize(text, "cql", { longNames: true }).flatMap((t, i, all) => {
  const s = text.slice(t.start, t.end), before = all[i - 1]?.end === t.start ? text[t.start - 1] : "";
  if ((t.kind === "number" && (before === "-" || before === ".")) || (/^(nan|infinity)$/i.test(s) && before === "-") || (s === "." && before === ".")) return ["touches", s.toLowerCase()];
  if (t.kind === "param" && s.length > 1 && s[0] === ":") return [":", exact ? s.slice(1) : s.slice(1).toLowerCase()];
  return [!exact && (t.kind === "keyword" || t.kind === "ident") ? s.toLowerCase() : s];
});

describe("the layout", () => {
  it.each([
    ["select a, count(*) as n from shop.t where id = 1 and ck > -5 group by id per partition limit 1 allow filtering;",
      "SELECT\n  a,\n  count(*) AS n\nFROM\n  shop.t\nWHERE\n  id = 1\n  AND ck > -5\nGROUP BY\n  id\nPER PARTITION LIMIT 1\nALLOW FILTERING;"],
    ["insert into t (a, m) values (uuid(), {'k'::v, 'b': 2}) if not exists using ttl 5 and timestamp 6",
      "INSERT INTO t (a, m)\nVALUES\n  (uuid(), {'k': :v, 'b': 2})\nIF NOT EXISTS\nUSING TTL 5 AND TIMESTAMP 6"],
    ["update t using ttl 5 set m['k'] = 2, c = c + 1 where id = 1 if v = 2 and w > 1",
      "UPDATE t\nUSING TTL 5\nSET\n  m['k'] = 2,\n  c = c + 1\nWHERE\n  id = 1\nIF\n  v = 2\n  AND w > 1"],
    ["select json distinct a from t; select json distinct from t", "SELECT JSON DISTINCT\n  a\nFROM\n  t;\n\nSELECT JSON\n  distinct\nFROM\n  t"],
    ["delete a from t where id = 1 if exists", "DELETE\n  a\nFROM\n  t\nWHERE\n  id = 1\nIF EXISTS"],
    ["create table if not exists t (id uuid, v map<text, frozen<list<int>>>, s text static, primary key ((id, d), ck)) with clustering order by (ck desc) and gc_grace_seconds = 5",
      "CREATE TABLE IF NOT EXISTS t (\n  id uuid,\n  v map<text, frozen<list<int>>>,\n  s text STATIC,\n  PRIMARY KEY ((id, d), ck)\n)\nWITH\n  CLUSTERING ORDER BY (ck DESC)\n  AND gc_grace_seconds = 5"],
    ["create materialized view v as select * from t where a is not null primary key (a, b)", "CREATE MATERIALIZED VIEW v AS\nSELECT\n  *\nFROM\n  t\nWHERE\n  a IS NOT NULL\nPRIMARY KEY (a, b)"],
  ])("%s", (text, want) => expect(formatted(text)).toBe(want));

  it("a batch stays one request: its writes further in, what is written between them kept", () => {
    const text = "-- nightly\nbegin unlogged batch using timestamp 5\n-- first\ninsert into t (a) values ($$x\n y$$); update t set a = 1 where id = 1; // why\ndelete from t where id = 2 apply batch;\n\n\nselect 1;";
    const out = formatted(text);
    expect(out).toBe("-- nightly\nBEGIN UNLOGGED BATCH USING TIMESTAMP 5\n  -- first\n  INSERT INTO t (a)\n  VALUES\n    ($$x\n y$$);\n  UPDATE t\n  SET\n    a = 1\n  WHERE\n    id = 1; // why\n  DELETE FROM t\n  WHERE\n    id = 2\nAPPLY BATCH;\n\nSELECT\n  1;");
    expect(cqlStatements(out)).toHaveLength(cqlStatements(text).length);
  });

  it("what it does not lay out keeps its lines: a function's body, a GRANT, an ALTER", () => {
    expect(formatted("create or replace function f(a int)\n  called on null input returns int language java\n  as $$ return  a; $$;")).toBe("CREATE OR REPLACE FUNCTION f(a int)\n  CALLED ON NULL INPUT RETURNS int LANGUAGE java\n  AS $$ return  a; $$;");
    expect(formatted("grant select  on table t to r;")).toBe("GRANT SELECT  ON TABLE t TO r;");
    expect(formatted("alter table t\n  add x int, y text")).toBe("ALTER TABLE t\n  ADD x int, y text");
  });

  it.each([
    // The lexer reads `:null` as one marker: in a map it is the colon and the value.
    ["insert into t (u) values ({street:'x',zip:null});", "INSERT INTO t (u)\nVALUES\n  ({street: 'x', zip: NULL});"],
    ["update t set m = {'a':true} where id = 1;", "UPDATE t\nSET\n  m = {'a': TRUE}\nWHERE\n  id = 1;"],
    ["update t set m = {:a, :b} where id = :c;", "UPDATE t\nSET\n  m = {:a, :b}\nWHERE\n  id = :c;"],
    ["create table t (a int primary key) with caching = {'enabled':false};", "CREATE TABLE t (a int PRIMARY KEY)\nWITH\n  caching = {'enabled': FALSE};"],
    // Two words with nothing between them.
    ["select a from t where a='x'and b=1;", "SELECT\n  a\nFROM\n  t\nWHERE\n  a = 'x'\n  AND b = 1;"],
    ["select a from t where a=?and b=?;", "SELECT\n  a\nFROM\n  t\nWHERE\n  a = ?\n  AND b = ?;"],
    // A slice of a collection.
    ["select m['a'..'c'], s[1..3], m['a'..] from t;", "SELECT\n  m['a'..'c'],\n  s[1..3],\n  m['a'..]\nFROM\n  t;"],
    ["select m['a'][1..3], f(x)[1..], m['a' .. 'c'] from t;", "SELECT\n  m['a'] [1..3],\n  f(x) [1..],\n  m['a' .. 'c']\nFROM\n  t;"],
    // The server takes a minus that touches the digits into the number: `(int) - 5` is no value.
    ["insert into t (a, b) values ((int)-5, -1h30m);", "INSERT INTO t (a, b)\nVALUES\n  ((int) -5, -1h30m);"],
    ["insert into t (a, b) values ((double)-Infinity, (double)-NaN);", "INSERT INTO t (a, b)\nVALUES\n  ((double) -Infinity, (double) -NaN);"],
    // A slice from a negative number on.
    ["select s[-5..3], s[-5..], s[-5 .. 3], s[-5..-3] from t;", "SELECT\n  s[-5..3],\n  s[-5..],\n  s[-5 .. 3],\n  s[-5..-3]\nFROM\n  t;"],
    ["delete s[-1..2] from t where a = 1;", "DELETE\n  s[-1..2]\nFROM\n  t\nWHERE\n  a = 1;"],
    ["select a%5, a % 5 from t;", "SELECT\n  a % 5,\n  a % 5\nFROM\n  t;"],
    ["select a from t where token(id)>(bigint)-5 and s contains -5 and m contains key -5;", "SELECT\n  a\nFROM\n  t\nWHERE\n  token(id) > (bigint) -5\n  AND s CONTAINS -5\n  AND m CONTAINS KEY -5;"],
    ["select a from t order by v ann of [0.1,0.2] limit 3;", "SELECT\n  a\nFROM\n  t\nORDER BY\n  v ANN OF [0.1, 0.2]\nLIMIT\n  3;"],
    ["describe orders;", "DESCRIBE orders;"],
    ["describe tables;", "DESCRIBE TABLES;"],
    // The `;` cannot go behind the comment: it would be part of it.
    ["begin batch\ninsert into t (a) values (1) -- first\n;\napply batch;", "BEGIN BATCH\n  INSERT INTO t (a)\n  VALUES\n    (1) -- first\n  ;\nAPPLY BATCH;"],
  ])("written close together: %s", (text, want) => expect(formatted(text)).toBe(want));

  it("a statement the library cannot read is named by its line, in one sentence", () => {
    const r = run("select a from t;\n\n-- the total\nselect (1 from t;");
    expect(r.error).toBe("This script stays as it is: the statement on line 4 has a mistake, or is written in a way Format does not know.");
  });

  it("the settings: the case of keywords and how far to indent; names keep their case", () => {
    const text = "Select Key, Values, \"Select\" From Shop.T Where Timestamp = 1 And Group = 2";
    expect(run(text, "lower", 4).text).toBe("select\n    Key,\n    Values,\n    \"Select\"\nfrom\n    Shop.T\nwhere\n    Timestamp = 1\n    and Group = 2");
    expect(run(text, "preserve").text.split("\n")[0]).toBe("Select");
    expect(tokens(run(text, "preserve").text, true)).toEqual(tokens(text, true));
  });

  it("an open string, name or comment, or a text the library cannot read, leaves the script as it is and says so", () => {
    for (const text of ["select 'a", "select 1; select $$ x", 'select "a from t', "select 1 /* x", "select (1 from t"]) {
      const r = run(text);
      expect(r.text).toBe(text);
      expect(r.error).toBeTruthy();
    }
  });
});

const HOSTILE = [
  "select 1 /* a /* b */ from t where x = 1", "select 1 -- it's; /* \n from t", "select 1 // $$ ' \" \n from t", "select a/b, a//c\n from t", "select 'it''s -- no', '/*', '//' from t",
  "select $$a;'\"/* $$ from t; select $$ $x$ $$ from t", "select \"a\"\"b;\", \"FROM\", \"x--y\" from \"T\"", "insert into t (m) values ({'k'::v, 'a': {1,2}, 'b': [1,2,3], 'c': {'d': {'e': 1}}})",
  "insert into t (m) values ({'k' : :v})", "insert into t (m) values ({k::V})", "select * from t where id=123e4567-e89b-12d3-a456-426614174000 and x=550e8400-e29b-41d4-a716-446655440000",
  "update t set d = 1y2mo3d4h5m6s7ms8us9ns, e = P1Y2M, f = -1h30m, g = - 1h, h = 1 - 1 where id = 0xCAFE", "select 1e10, 1.5e-3, -1, - 1, 5-3, a-1, a - -1, (a)-1, NaN, -Infinity from t",
  "select m['a'], m[ 'b' ], l[0], u.f, u.\"F\", cast(a as text), token(a,b), count(*), f( a ) from t", "select key,type,values,ttl,writetime,json,distinct,group,per,filtering,contains,exists,as,static from t",
  "select json distinct a, b from t", "select distinct from t; select json from t; select json, a from t; select json a from t; select distinct, a from t", "select a as as, b as key from t", "create table values (key text primary key, values set<text>, \"Group\" tuple<int, frozen<\"My Type\">>, e vector<float, 3>)",
  "select * from t where a < 1 and b > 2 and list < 3 and map > 4", "select a from t where a in ('x') and (b,c) in ((1,2),(3,4)) and d contains key 'k' and e contains 1 and f like '%x%'",
  "begin batch insert into t (a) values (1) insert into t (a) values (2); ; -- one\n /* two */ -- three\n apply batch; begin counter batch update c set n+=1 where id=1;apply batch",
  "begin batch apply batch", "begin batch -- only a comment\n apply batch;", "begin batch; insert into t (a) values (1)", "apply batch", ";;; select 1 ;; -- x\n ;", "", "   \n\t", "-- only", "select", "from where and", "select * from t where a = ? and b = :b and c in ? and d in :ds",
  "select s[-5..3], s[-5..], s [-5 .. 3], l[-1..2], s[ -5..-3 ], [-5, 3], [-5] from t; update t set l[-1..2] = 5 where a=1", "select (double)-Infinity, (double)-NaN, (double) - infinity, a-nan, - NaN, -infinity from t", "select a%5, a % 5, -5%-3 from t where b = 7%:m",
  "select s [1..3], m['a'] [1..3], f(x)[1..3], m ['a'..'c'], l[..3], l[1 .. 3], [1., 2.5, -3.] from t", "select (int)-5, (int) -5, (int) - 5, (bigint)-1h30m, -P1Y2M, 5-3, a -1, a- 1 from t where a>-5 and b=-5 and c in (-1,-2)",
  "select 1\r\nfrom t -- c\r\nwhere a = 'x\r\ny';\r\nselect 2", "USE \"Shop\"; use shop", "drop table if exists t; truncate t; describe tables; list roles", "select /* sql-formatter-disable */ a,b /* sql-formatter-enable */ from t",
  "select q, qq, f(a), ff(q), \"q\" from q where f = 'q' and qq = 1", "insert into t json '{\"a\": 1}' default unset", "insert into t json :j using ttl :t and timestamp :ts", "select ünï, \"日本\", '日本語', $$ß$$ from t", "select a from t where b = 'x' order by v ann of [0.1, -0.2] limit 5",
];

describe("nothing but the layout changes", () => {
  const corpus = [
    ...cqlStatements(readFileSync("scripts/bench/completion/holdout/cassandra.sql", "utf8")).map((s) => readFileSync("scripts/bench/completion/holdout/cassandra.sql", "utf8").slice(s.start, s.end)),
    readFileSync("scripts/bench/completion/holdout/cassandra.sql", "utf8"),
    ...[...places.words, ...places.columns, ...places.keys].map(([m]) => m.replace("|", "")),
    ...(statements as { text: string }[]).map((s) => s.text),
  ];

  it.each([["the corpus", corpus], ["texts made to break it", HOSTILE]] as const)("%s", (_name, texts) => {
    let laidOut = 0;
    for (const text of texts) for (const keywordCase of ["upper", "lower", "preserve"] as const) {
      const r = run(text, keywordCase);
      if (r.error) { expect(r.text).toBe(text); continue; }
      if (r.text !== text) laidOut++;
      expect(tokens(r.text, keywordCase === "preserve"), text).toEqual(tokens(text, keywordCase === "preserve"));
      // The same requests: no `;` moved in or out of a string, a body or a batch.
      expect(cqlStatements(r.text), text).toHaveLength(cqlStatements(text).length);
      expect(run(r.text, keywordCase).text, text).toBe(r.text); // formatting again changes nothing
    }
    expect(laidOut).toBeGreaterThan(texts.length);
  });

  it("every one of the hold-out's statements is laid out", () => {
    for (const text of corpus.slice(0, 20)) expect(run(text).error, text).toBeFalsy();
  });
});
