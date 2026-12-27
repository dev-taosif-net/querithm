import { beforeAll, describe, expect, it, vi } from "vitest";
import type { Dialect } from "../../ipc/contract";

vi.mock("../monaco", () => ({ monaco: { languages: { CompletionItemKind: {} } } }));
vi.mock("../editors", () => ({ tabIdOfModel: () => "t1", modelOwner: (k?: string) => k, onEditorCreated: () => {}, onModelContent: () => {} }));
const rpc = vi.fn();
vi.mock("../../ipc/client", () => ({ rpc: (...a: unknown[]) => rpc(...a), onNotify: () => () => {}, shell: {}, RpcError: class extends Error {} }));

const { formatText } = await import("../providers");
const { namesIn } = await import("../formatNames");
const { wholeOperators } = await import("../formatOperators");
const { tokenize } = await import("../completion/lexer");

// The formatter loads on the first format; here before the tests, so that none of them waits for the disk in its 5 s.
beforeAll(async () => { await import("sql-formatter"); }, 60_000);

// The same terminator / blank-line guarantees the T-SQL formatter has (TSqlFormattingTests), for every engine.
describe("formatText per engine", () => {
  it("pg keeps every statement terminator", async () => {
    const r = await formatText("select 1;\nselect 2;", "pg");
    expect(r.error).toBeFalsy();
    expect(r.text.split(";").length - 1).toBe(2);
  });
  it("pg keeps MERGE terminated so the next statement still parses", async () => {
    const r = await formatText("merge into t using s on t.id = s.id when matched then update set a = s.a;\nselect 1", "pg");
    expect(r.text).toMatch(/s\.a;\n/);
  });
  it("pg collapses runs of blank lines between statements to one", async () => {
    const r = await formatText("select 1;\n\n\n\n\nselect 2;", "pg");
    expect(r.text).toContain("1;\n\nSELECT");
    expect(r.text).not.toContain("\n\n\n");
  });
  it("pg returns the text unchanged with a visible error when it cannot format", async () => {
    const r = await formatText("select 'unterminated", "pg");
    expect(r.text).toBe("select 'unterminated");
    expect(r.error).toBeTruthy();
  });
  // sql-formatter's own message goes on with its whole grammar: about 75,000 characters.
  it.each(["pg", "cockroachDb", "sqlite", "mySql", "duckDb", "oracle", "clickHouse", "cql"] as const)("%s says in a sentence what it cannot read", async (dialect) => {
    const r = await formatText("select (1 from t;", dialect);
    expect(r.text).toBe("select (1 from t;");
    expect(r.error).toMatch(/line 1\b/);
    expect(r.error!.length).toBeLessThan(200);
  });
  // The library quotes the next ten characters, and names the place after them.
  it.each(["pg", "cockroachDb", "sqlite", "mySql", "duckDb", "oracle", "clickHouse"] as const)("%s names the place when a line ends within the text it quotes", async (dialect) => {
    const r = await formatText('select 1;\nselect "a\nb from t', dialect);
    expect(r.text).toBe('select 1;\nselect "a\nb from t');
    expect(r.error).toMatch(/^[^\n]* at line \d+ column \d+$/);
  });
  it.each(["pg", "cockroachDb", "sqlite", "mySql", "duckDb", "clickHouse"] as const)("%s leaves a text alone whose last comment has no end", async (dialect) => {
    const text = "select 1;\nselect 2 from t; /* old; delete from b";
    expect(await formatText(text, dialect)).toEqual({ text, error: "The last comment has no end. Close it with */ to format the text." });
    expect((await formatText("select 1; -- old; delete from b", dialect)).error).toBeUndefined();
  });
  it("tsql formats in the sidecar (ScriptDom)", async () => {
    rpc.mockResolvedValueOnce({ text: "SELECT 1;" });
    expect(await formatText("select 1;", "tsql")).toEqual({ text: "SELECT 1;" });
    expect(rpc).toHaveBeenCalledWith("lang.format", expect.objectContaining({ text: "select 1;", dialect: "tsql" }));
  });
  it.each(["sqlite", "mySql"] as const)("%s formats locally (sql-formatter in its own dialect), keeps terminators, never asks the sidecar", async (dialect) => {
    rpc.mockClear();
    const r = await formatText("select 1;\nselect 2;", dialect);
    expect(r.error).toBeFalsy();
    expect(r.text.split(";").length - 1).toBe(2);
    expect(rpc).not.toHaveBeenCalled();
  });
  it("sqlite keeps its own syntax: [bracketed] and \"quoted\" names, ?NNN and :name parameters", async () => {
    const r = await formatText("select [a b], \"c\" from t where x = ?1 and y = :y;", "sqlite");
    expect(r.error).toBeFalsy();
    for (const s of ["[a b]", '"c"', "?1", ":y"]) expect(r.text).toContain(s);
  });
  it("mySql keeps backticks and # comments", async () => {
    const r = await formatText("select `order` from t; # note", "mySql");
    expect(r.error).toBeFalsy();
    expect(r.text).toContain("`order`");
    expect(r.text).toContain("# note");
  });

  // D8 S6: CQL is laid out by a dialect of our own (cqlFormat.ts, cqlFormat.test.ts has the rest).
  it("cql formats locally, keeps what the library cannot read, and says why when it leaves a script alone", async () => {
    rpc.mockClear();
    const r = await formatText("select a from t where id = 123e4567-e89b-12d3-a456-426614174000; // why\nselect $$ x  y $$ from t;", "cql");
    expect(r.error).toBeFalsy();
    expect(r.text.split(";").length - 1).toBe(2);
    for (const s of ["\n    id = 123e4567-e89b-12d3-a456-426614174000", "// why", "$$ x  y $$"]) expect(r.text).toContain(s);
    const open = await formatText("select 'a", "cql");
    expect(open).toEqual({ text: "select 'a", error: expect.stringContaining("not closed") });
    expect(rpc).not.toHaveBeenCalled();
  });

  // D4 S06: Oracle formats statement by statement (localFormat.ts).
  it("oracle keeps q'' literals, binds and every / line alone on its line; formats only plain SQL, never asks the sidecar", async () => {
    rpc.mockClear();
    const src = "select q'[it's; /]' a, :b from dual where x = 1;\ncreate or replace procedure p as begin dbms_output.put_line('x'); end;\n/\nselect 2 from dual\n/\n";
    const r = await formatText(src, "oracle");
    expect(r.error).toBeFalsy();
    expect(rpc).not.toHaveBeenCalled();
    expect(r.text).toContain("q'[it's; /]'");
    expect(r.text).toContain(":b");
    // The PL/SQL unit is kept as written, its / on its own line; the last statement's / too.
    expect(r.text).toContain("create or replace procedure p as begin dbms_output.put_line('x'); end;\n/\n");
    const lines = r.text.split("\n");
    expect(lines.filter((l) => l.includes("/") && !l.includes("q'"))).toEqual(["/", "/"]);
    expect(r.text).toMatch(/^SELECT\n/);
  });
  it("oracle keeps comments between statements and SQL*Plus lines as written", async () => {
    const r = await formatText("SET SERVEROUTPUT ON\n-- totals\nselect 1 from dual;\nselect 2 from dual;", "oracle");
    expect(r.text.startsWith("SET SERVEROUTPUT ON\n-- totals\nSELECT")).toBe(true);
    expect(r.text.split(";").length - 1).toBe(2);
  });
  it("oracle: a selection holding only part of a block is left as it is (no SQL statement in it)", async () => {
    expect(await formatText("BEGIN\n  x := 1;", "oracle")).toEqual({ text: "BEGIN\n  x := 1;" });
  });
});

// The library reads names and literals with patterns of its own (localFormat.ts): each of these came out changed, or refused the script.
describe("Format puts every name and literal back as it was written", () => {
  const same = (text: string) => text.replace(/\s+/g, "");
  /** The words of `text` that `out` has in another case. */
  const recased = (text: string, out: string) => { const now = out.match(/\w+/g)!; return text.match(/\w+/g)!.filter((w, i) => w !== now[i]); };

  it.each([
    "select d, m, name, type, t.key, s from s where name = 'a' order by key, format", "select a name, b as type, count() events from events e join data d on e.key = d.key",
    "select start, end, desc, limit, offset, order from data where end > start and offset > 1 order by end, desc", "select format('{}', a), url(b), hash(c) x from url('u', CSV) s3",
    "select top, sample, final, settings from server where (query, role) in (select query, role from roles)", "select sum(d) over (partition by host order by time) change from metrics",
    "select a from t where date > today() - interval 1 day group by data, key having level > 1 limit 1 by name", "with data as (select 1 as n) select n + 1, m.n[key] from data, memory m",
    "alter table events add column name String default 'x' after key", "alter table events drop column name, rename column type to kind", "drop table if exists data", "insert into data (key, name, type) values (1, 'x', 2)",
    "create table events (key String, name String default 'x', type UInt8 comment 'y', d Date) engine = Memory", "create materialized view data to events as select key, name from source",
    "create table t (key String, d Date) engine = MergeTree partition by d primary key key order by (key, d) ttl d + interval 1 month settings index_granularity = 1",
  ])("clickHouse keeps the case of names, where a word is a keyword elsewhere too: %s", async (text) => {
    const r = await formatText(`${text};`, "clickHouse");
    expect(r.error).toBeFalsy();
    expect(same(r.text).toLowerCase()).toBe(same(`${text};`).toLowerCase());
    const KEYWORDS = "select from where order by group having limit as and in is null with join on over partition interval insert into values alter table add column default after drop rename to if exists create engine comment materialized view primary key ttl settings".split(" ");
    expect(recased(text, r.text).filter((w) => !KEYWORDS.includes(w))).toEqual([]);
    expect(r.text).toMatch(/^(SELECT|WITH|ALTER TABLE|DROP TABLE|INSERT INTO|CREATE)\b/);
    expect((await formatText(r.text, "clickHouse")).text).toBe(r.text);
  });
  it("clickHouse writes its keywords in capitals and keeps a name between them", async () => {
    const r = await formatText("select key, name from events final sample 0.1 where key = 1 order by name desc nulls last limit 5 offset 3 settings max_threads = 1 format JSON;", "clickHouse");
    expect(r.text.replace(/\s+/g, " ")).toBe("SELECT key, name FROM events FINAL SAMPLE 0.1 WHERE key = 1 ORDER BY name DESC NULLS LAST LIMIT 5 OFFSET 3 SETTINGS max_threads = 1 FORMAT JSON;");
    const ddl = await formatText("create table if not exists events (key String default 'x' codec(ZSTD), type UInt8) engine = Memory order by key; optimize table data final;", "clickHouse");
    expect(ddl.text.replace(/\s+/g, " ")).toBe("CREATE TABLE IF NOT EXISTS events (key String DEFAULT 'x' CODEC (ZSTD), type UInt8) ENGINE = Memory ORDER BY key; OPTIMIZE TABLE data FINAL;");
  });
  it("clickHouse keeps a tuple's element and a nested comment", async () => {
    const r = await formatText("select (1, 2).1, a.2 /* a /* b */ c */ from t;", "clickHouse");
    expect(r.error).toBeFalsy();
    for (const s of ["(1, 2).1", "a.2", "/* a /* b */ c */"]) expect(r.text).toContain(s);
  });
  // A server with lower_case_table_names=0 has them as two tables. MySQL 8 reserves `groups` and `system`, MariaDB does not.
  it("mySql keeps the case of a table's name that is a word of the language", async () => {
    const r = await formatText("select rank from groups g join handler on g.a = handler.a; update system set a = 1; insert into help values (1); select a from t limit 1 offset 2;", "mySql");
    expect(r.error).toBeFalsy();
    for (const s of ["groups g", "JOIN handler ON", "UPDATE system", "help\nVALUES", "OFFSET"]) expect(r.text).toContain(s);
  });

  // Review 2026-12-26: a name in capitals in one place and as written in another is worse than capitals in both.
  it.each(["groups", "system", "handler", "help", "offset", "reset", "execute"])("mySql writes the table %s alike in every place", async (name) => {
    const text = `create table if not exists ${name} (a int); create index i on ${name} (a); create table b (a int, foreign key (a) references ${name} (a)); create table c like ${name};
insert into ${name} values (1); insert ignore ${name} (a) values (1); select * from b, ${name} where 1; select ${name}.a from b join ${name} using (a); update b, ${name} set b.a = 1; update ${name} h set h.a = 1; update ignore ${name} h, b set h.a = 1; delete ${name} from ${name} join b on 1; delete b, ${name} from b join ${name};
delete from b using b join ${name}; lock tables b read, ${name} write; rename table ${name} to d, d to ${name}; alter table b rename to ${name}; truncate ${name}; describe ${name}; drop index i on ${name}; drop table if exists b, ${name};
create trigger ${name} after insert on ${name} for each row set @a = 1; drop trigger ${name}; with ${name} (n) as (select 1), c as (select 1), ${name} (n) as (select 2) select * from ${name}; grant select on ${name} to u; create view ${name} as select 1;`;
    const r = await formatText(text, "mySql");
    expect(r.error).toBeFalsy();
    const words = (s: string) => s.split(/[^A-Za-z]+/).filter((w) => w.toLowerCase() === name);
    expect(words(r.text)).toEqual(words(text));
  });
  it("mySql still writes the words around a table's name in capitals", async () => {
    const r = await formatText("insert into t values (1) on duplicate key update a = 1; show columns from t; create table a (b timestamp default 1 on update current_timestamp, foreign key (b) references c (d) on delete cascade) engine = innodb; select rank() over (order by a groups between 1 preceding and current row) from t; drop user if exists u;", "mySql");
    for (const s of ["ON DUPLICATE KEY UPDATE", "SHOW COLUMNS", "ON UPDATE", "ON DELETE CASCADE", "GROUPS BETWEEN", "DROP USER"]) expect(r.text.replace(/\s+/g, " ")).toContain(s);
  });
  it.each(["totals", "cube", "fill", "ties", "rollup", "recursive", "execute", "global", "full", "all"])("clickHouse writes the query %s alike where it is named and read", async (name) => {
    const text = `with ${name} as (select 1 a) select * from ${name}; create view v as with ${name} as (select 1 a) select a from t join ${name} on 1; select a from t global any left join ${name} using (a); insert into ${name} values (1); grant select on data.* to ${name};`;
    const r = await formatText(text, "clickHouse");
    expect(r.error).toBeFalsy();
    const words = (s: string) => s.split(/[^A-Za-z]+/).filter((w) => w === name);
    expect(words(r.text)).toHaveLength(words(text).length - (name === "global" ? 1 : 0));
  });
  it.each(["type", "source", "host", "first", "comment", "order", "index", "database", "query", "table", "setting", "interval"])("clickHouse writes the column %s alike in a check, an index and a key", async (name) => {
    const text = `create table t (${name} Int8, b String materialized ${name}, constraint c check ${name} = 1, constraint d assume ${name} > 1, index i ${name} type minmax granularity 1, index j (${name}) type minmax, index k lower(${name}) type minmax, index l (a, ${name}) type minmax) engine = MergeTree partition by ${name} order by ${name}; alter table t add constraint c check ${name} = 1; alter table t add index i ${name} type minmax; alter table t update a = 1, ${name} = 2 where b = 1; optimize table t deduplicate by a, ${name}, b;`;
    const r = await formatText(text, "clickHouse");
    expect(r.error).toBeFalsy();
    const count = (s: string) => s.split(/[^A-Za-z]+/).filter((w) => w === name).length, own = ({ type: 5, order: 1, index: 5, table: 5 } as Record<string, number>)[name] ?? 0; // where the word is the keyword
    expect(count(r.text)).toBe(count(text) - own);
    for (const s of ["CHECK", "MATERIALIZED", "TYPE minmax", "CONSTRAINT c", "INDEX i", "PARTITION BY", "ORDER BY"]) expect(r.text.replace(/\s+/g, " ")).toContain(s);
    const columns = await formatText("create table t (index Tuple(type String, v Int8), constraint String, key UInt8) engine = Memory; alter table t modify column a remove comment; alter table t drop index i settings mutations_sync = 1; check table t;", "clickHouse");
    for (const s of ["index Tuple", "constraint String", "key UInt8", "REMOVE COMMENT", "SETTINGS", "CHECK TABLE t"]) expect(columns.text.replace(/\s+/g, " ")).toContain(s);
  });
  it.each(["show", "remove", "modify", "drop", "check", "view", "host", "type", "comment", "interval"])("clickHouse writes the column %s alike before a clause and behind an index's name in quotes or behind IF NOT EXISTS", async (name) => {
    const text = `create table t (a Int8 alias ${name} comment 'y', b Int8 materialized ${name}, index \`m\` ${name} type minmax) engine = MergeTree partition by ${name} order by ${name} primary key ${name} sample by ${name} ttl d + interval 1 day settings x = 1;
create table u (a Int8) engine = MergeTree order by ${name} comment 'z'; alter table t modify column ${name} comment 'x'; alter table t drop column ${name} settings x = 1;
alter table t add index if not exists i ${name} type minmax; alter table t add index "i" ${name} type minmax; optimize table t deduplicate by a, ${name} settings x = 1; check table ${name} partition 1;`;
    const r = await formatText(text, "clickHouse");
    expect(r.error).toBeFalsy();
    const count = (s: string) => s.split(/[^A-Za-z]+/).filter((w) => w === name).length, own = ({ drop: 1, modify: 1, check: 1, type: 3, comment: 3, interval: 1 } as Record<string, number>)[name] ?? 0; // where the word is the keyword
    expect(count(r.text)).toBe(count(text) - own);
    for (const s of [`INDEX \`m\` ${name} TYPE minmax`, `ADD INDEX IF NOT EXISTS i ${name} TYPE minmax`, `ADD INDEX "i" ${name} TYPE minmax`]) expect(r.text.replace(/\s+/g, " ")).toContain(s);
  });
  it("clickHouse keeps the case of a tuple whose element is read by its number", async () => {
    const r = await formatText("select source.1, limit.2, interval.1, a.type.1 from t order by source.1 limit 5", "clickHouse");
    expect(r.error).toBeFalsy();
    for (const s of ["source.1", "limit.2", "interval.1", "a.type.1", "ORDER BY source.1 LIMIT 5"]) expect(r.text.replace(/\s+/g, " ")).toContain(s);
    expect((await formatText("select case when a then.5 else.3 end from t", "clickHouse")).error).toBeFalsy(); // a number beside a word of CASE
  });
  it("clickHouse tells a column named interval from an interval", async () => {
    const text = "create table t (interval String, a Int8, interval2 Int8) engine = MergeTree order by interval; create table u (a Int8, interval LowCardinality(String) comment 'x') engine = Memory; select interval, count() from t group by interval order by interval desc limit 1; select interval as day, interval \"b\" from t; alter table t modify column interval String, comment column interval 'x', comment column if exists interval 'x', rename column interval to day; create table interval (interval Array(Int8)) engine = MergeTree order by interval[1]; insert into interval (interval) values ([1]); create view interval (a Int8) as select 1 a; create table v (day Date, interval Int8) engine = MergeTree order by interval ttl day + toIntervalMonth(1); select i.a from interval window n as (order by a);";
    const r = await formatText(text, "clickHouse");
    expect(r.error).toBeFalsy();
    expect(r.text).not.toContain("INTERVAL");
    for (const s of ["GROUP BY interval ORDER BY interval DESC LIMIT 1", "ENGINE = MergeTree ORDER BY interval"]) expect(r.text.replace(/\s+/g, " ")).toContain(s);
    const kept = await formatText("select d + interval 1 day, d + interval n days, d + interval t.n hour, d + interval toUInt8(n + (1)) month, d + interval '1 day', d + interval (n) day, d + interval {n:UInt8} day from t;", "clickHouse");
    expect(kept.text.split("INTERVAL")).toHaveLength(8);
  });
  it.each(["ttl", "limit", "end", "first", "comment", "order"])("clickHouse keeps the case of the column %s in an interval's value", async (name) => {
    const text = `create table t (d DateTime, ${name} UInt32) engine = MergeTree order by d ttl d + interval ${name} * 60 second; alter table t delete where d < now() - interval ${name} + 1 day; select d + interval ${name}::UInt32 minute, d - interval a[1] - ${name} hours, d + interval 5 * ${name} day, d + interval ${name} div 60 minute, d + interval ${name} * cfg.1 hour, d + interval ${name} h from t;`;
    const r = await formatText(text, "clickHouse");
    expect(r.error).toBeFalsy();
    const count = (s: string, w: string) => s.split(/[^A-Za-z]+/).filter((x) => x === w).length;
    expect(count(r.text, name)).toBe(count(text, name) - (name === "ttl" || name === "order" ? 1 : 0)); // where the word is the keyword
    expect(count(r.text, "INTERVAL")).toBe(8);
  });
  it("clickHouse still writes the verbs of ALTER, of rights and of a view in capitals", async () => {
    const r = await formatText("alter table t (drop column a), (modify column b remove comment); alter table t drop column a, modify order by (a, b), reset setting y; grant show tables, create table on d.* to u; create materialized view v to t as select 1; exists temporary table t;", "clickHouse");
    for (const s of ["DROP COLUMN a", "MODIFY COLUMN b REMOVE COMMENT", "MODIFY ORDER BY", "RESET SETTING y", "GRANT SHOW TABLES, CREATE TABLE ON", "CREATE MATERIALIZED VIEW v TO t", "EXISTS TEMPORARY TABLE t"]) expect(r.text.replace(/\s+/g, " ")).toContain(s);
  });
  it("clickHouse and mySql read many brackets that nothing closes once", () => {
    for (const d of ["clickHouse", "mySql"] as const) {
      const T = tokenize("with a ( ".repeat(20_000), d), from = performance.now();
      namesIn(T, d);
      expect(performance.now() - from).toBeLessThan(5_000); // took 45 s: read to the end from each bracket; now about 20 ms
    }
  }, 120_000);
  it.each(["pg", "cockroachDb", "duckDb", "sqlite", "oracle", "clickHouse"] as const)("%s refuses a script where two names have no closing quote", async (dialect) => {
    const text = 'select "a, b from t;\nselect "c", "d from u;';
    expect(await formatText(text, dialect)).toMatchObject({ text, error: expect.stringMatching(/./) as string });
  });
  it("clickHouse still writes WITH's own words in capitals", async () => {
    const r = await formatText("select a, sum(b) from t group by a with totals; with recursive r as (select 1) select * from r; select a from t order by a with fill from 1 to 10; select a from t limit 1 with ties; insert into table function file('x', CSV) select 1; select 1 into outfile 'x';", "clickHouse");
    for (const s of ["WITH TOTALS", "WITH RECURSIVE", "WITH FILL FROM 1 TO 10", "WITH TIES", "INSERT INTO TABLE FUNCTION", "INTO OUTFILE"]) expect(r.text.replace(/\s+/g, " ")).toContain(s);
  });

  it.each(["pg", "cockroachDb", "duckDb"] as const)("%s keeps a string that goes on on the next line there", async (dialect) => {
    for (const value of ["'a'\n'b'", "'a'\n  'it''s'\n'c'", "'a' -- one\n'b'", "E'a\\'\n'\n'b'"]) {
      const text = `select ${value} as c, 'd' from t;`, r = await formatText(text, dialect);
      expect(r.error, value).toBeFalsy();
      expect(r.text).toContain(`${value} AS c,\n`);
      expect((await formatText(r.text, dialect)).text).toBe(r.text);
    }
  });
  it.each(["pg", "cockroachDb"] as const)("%s formats a script with an n'…'", async (dialect) => {
    const r = await formatText("select n'x  y', N'z', b'01', x'ff', U&'d\\0061t' from t; select 2;", dialect);
    expect(r.error).toBeFalsy();
    for (const s of ["n'x  y'", "N'z'", "b'01'", "x'ff'", "U&'d\\0061t'"]) expect(r.text).toContain(s);
  });
  it.each(["pg", "cockroachDb", "duckDb", "sqlite", "oracle", "clickHouse", "mySql"] as const)("%s formats a script with a quoted name over two lines, wherever it stands", async (dialect) => {
    const q = dialect === "mySql" ? "`" : '"', eol = dialect === "sqlite" ? "\r\n" : "\n", name = `${q}b${eol}  c${q}`;
    const r = await formatText(`select 1;\nselect ${name}, a from ${name} where x = 'y';`, dialect);
    expect(r).toEqual({ text: `SELECT\n    1;\n\nSELECT\n    ${name},\n    a\nFROM\n    ${name}\nWHERE\n    x = 'y';` });
    expect((await formatText(r.text, dialect)).text).toBe(r.text);
    // The line of an error counts the name's own lines; a name without an end is still an error.
    const bad = await formatText(`select ${name} from t;\nselect (1 from t;`, dialect);
    expect(bad.error).toMatch(/line 3\b/);
    expect((await formatText(`select a from t;\nselect ${q}b from t;`, dialect)).error).toBeTruthy();
  });
  it("oracle formats a statement with a q'[…]' over two lines", async () => {
    for (const value of ["q'[a\n  it's; b]'", "nq'!a\nb!'", "Q'{a\n/\n}'"]) {
      const r = await formatText(`select ${value} x, 1 from dual;`, "oracle");
      expect(r.error).toBeFalsy();
      expect(r.text).toBe(`SELECT\n    ${value} x,\n    1\nFROM\n    dual;`);
    }
  });
  it("oracle leaves WITH FUNCTION behind INSERT as written, and formats a query named function", async () => {
    const unit = "insert /*+ with_plsql */ into t with function f return number is begin return 1; end; select f from dual\n/\n";
    expect((await formatText(`${unit}select 1 from dual;`, "oracle")).text).toBe(`${unit}\nSELECT\n    1\nFROM\n    dual;`);
    const r = await formatText("with function as (select 1 a from dual) select a from function; select 2 from dual;", "oracle");
    expect(r.error).toBeFalsy();
    expect(r.text.toUpperCase()).toMatch(/^WITH\s+FUNCTION\s+AS \(\s+SELECT\s+1 A\s+FROM\s+DUAL\s+\)\s+SELECT\s+A\s+FROM\s+FUNCTION;\s+SELECT\s+2\s+FROM\s+DUAL;$/);
  });
  it("clickHouse formats a name with an escaped quote", async () => {
    expect((await formatText('select "a\\"b" from t;', "clickHouse")).text).toBe('SELECT\n    "a\\"b"\nFROM\n    t;');
  });
  it("mySql leaves what stands between \\d // and \\d ; as written", async () => {
    const part = "\\d //\nselect 1//\ncreate procedure p() begin select 2; end//\n\\d ;";
    expect((await formatText(`select 1,2;\n${part}\nselect 3,4;`, "mySql")).text).toBe(`SELECT\n    1,\n    2;\n${part}\nSELECT\n    3,\n    4;`);
  });
  it("oracle formats a statement with a quoted bind", async () => {
    expect((await formatText('select a from t where b = :"Q x";', "oracle")).text).toBe('SELECT\n    a\nFROM\n    t\nWHERE\n    b = :"Q x";');
  });

  // Oracle's and what stands between a client's lines is laid out piece by piece.
  it.each([["pg", "\\echo a"], ["cockroachDb", "\\echo a"], ["mySql", "system a"], ["sqlite", ".print a"], ["duckDb", ".print a"], ["oracle", "PROMPT a"], ["clickHouse", "insert into t format TSV\n1;"]] as const)(
    "%s counts the lines and columns of an error from the top of the script", async (dialect, line) => {
      for (const [bad, what] of [["select 'x', (1 from t;", '";"'], ["select 'x', q from", null], ["select 'x' 'y", null]] as const) {
        const text = `select 1 from dual;\n${line}\nselect 2 from dual;\n  ${bad}`, r = await formatText(text, dialect);
        if (what || r.error) expect(r.error, bad).toMatch(new RegExp(`^Parse error: Unexpected ${what ?? ".*"} at line ${dialect === "clickHouse" ? 5 : 4} column \\d+$`));
        if (what) expect(r.error).toMatch(/column 24$/);
        expect(r.text).toBe(r.error ? text : r.text);
      }
    });
});

describe("Format leaves every operator whole", () => {
  const inOneLine = (text: string) => text.replace(/\s+/g, " ");
  // What each engine has beside `= < > + -`; the lexer reads most of the longer ones as two.
  it.each([
    ["pg", "<<#>> *<> *= <-> <=> <#> <+> |=| <<->> <<<-> ~>=~ &&& && @> <@ @@ @@@ @? ?| ?& ? #- #> #>> -> ->> ^@ <% %> -|- &< &> <<| |>> ~~ !~~* !~* === ` ||- %- &~ @-"],
    ["cockroachDb", "<-> <=> <#> // <<= >>= && @> <@ @@ ?| ?& ? #- #> #>> -> ->> ~* !~ !~* || << >>"],
    ["duckDb", "&& <-> <=> @> <@ ^@ // ** ~~ !~~ ~~~ !~~* ~~* !~ ~* == || << >> >>= <<= -> ->> === %- &~ ||-"],
    ["sqlite", "->> -> || == != <> <= >= << >> % &"],
    ["mySql", "<=> ->> -> || && != <> <= >= << >> % ^"],
    ["oracle", "<-> <=> <#> || ** != ^= <> <= >="],
    ["clickHouse", "<=> || == != <> <= >= -> %"],
  ] as const)("%s", async (dialect, operators) => {
    for (const op of operators.split(" ")) for (const text of [`select a from t where b ${op} c;`, `select a from t where b${op}c;`]) {
      const r = await formatText(text, dialect);
      expect([text, r.error, inOneLine(r.text)]).toEqual([text, undefined, `SELECT a FROM t WHERE b ${op} c;`]);
      expect((await formatText(r.text, dialect)).text).toBe(r.text);
    }
  });
  it.each(["pg", "cockroachDb", "duckDb", "sqlite", "mySql", "oracle", "clickHouse"] as const)("%s takes a minus behind an operator for the number's", async (dialect) => {
    const r = await formatText("select a from t where b=-1 and c<=-2 and d*-1>e - -1;", dialect);
    expect([r.error, inOneLine(r.text)]).toEqual([undefined, "SELECT a FROM t WHERE b = -1 AND c <= -2 AND d * -1 > e - -1;"]);
  });
  // PostgreSQL's scanner: a run of signs is one operator, whose last + and - are its own only with one of ~ ! @ # % ^ & | ` ? in it. DuckDB 1.5.6 was asked and does the same.
  it.each([["pg", "+-*/<>=~!@#%^&|`?"], ["duckDb", "+-*/<>=~!@%^&|`"]] as const)("%s cuts a run of signs as its server does", async (dialect, signs) => {
    let seed = 7;
    const random = (n: number) => { seed = (seed + 0x6d2b79f5) | 0; let x = Math.imul(seed ^ (seed >>> 15), 1 | seed); x = (x + Math.imul(x ^ (x >>> 7), 61 | x)) ^ x; return ((x ^ (x >>> 14)) >>> 0) % n; };
    const cut = (run: string): string[] => {
      let op = run;
      if (!/[~!@#%^&|`?]/.test(op)) while (op.length > 1 && /[+-]$/.test(op)) op = op.slice(0, -1);
      return op === run ? [op] : [op, ...cut(run.slice(op.length))];
    };
    for (let i = 0; i < 400; i++) {
      const run = Array.from({ length: 1 + random(6) }, () => signs[random(signs.length)]).join("");
      if (run.includes("--") || run.includes("/*") || run.includes("*/")) continue;
      const r = await formatText(`select a from t where b${run}c`, dialect);
      expect([run, r.error, inOneLine(r.text)]).toEqual([run, undefined, `SELECT a FROM t WHERE b ${cut(run).join(" ")} c`]);
    }
  });
  it("reads a long run of signs once", () => {
    const text = `a ${"+-".repeat(100_000)} b`, T = tokenize(text, "pg"), from = performance.now();
    expect(wholeOperators(text, T, "pg")).toHaveLength(200_002);
    expect(performance.now() - from).toBeLessThan(5_000); // about 30 ms; read to the run's end from each sign it would be minutes
  }, 60_000);
  it.each([["cockroachDb", "a <<#>> b"], ["mySql", "a==b"], ["mySql", "a=>b"], ["sqlite", "a<=>b"], ["sqlite", "a&&b"], ["clickHouse", "a%%b"]] as const)("%s refuses a script with an operator that nobody listed: %s", async (dialect, sql) => {
    const text = `select 1;\nselect ${sql} from t;`;
    expect(await formatText(text, dialect)).toEqual({ text, error: "This script stays as it is: formatting line 2 would change more than its layout." });
  });
  it("cql refuses a script with an operator that nobody listed", async () => {
    const text = "select a from t where b==c;";
    expect(await formatText(text, "cql")).toEqual({ text, error: "This script stays as it is: formatting it would change more than its layout." });
    expect(inOneLine((await formatText("update t set a=-b, c=c+-1, d={'k':-1} where e=-1;", "cql")).text)).toBe("UPDATE t SET a = - b, c = c + -1, d = {'k': -1} WHERE e = -1;");
  });
  it("duckDb keeps a column by its place, a star and its own prefix operators", async () => {
    const r = await formatText("select #1, @ -5, 5!, count(*), t.* from (select 5 a) t order by #1, #12;", "duckDb");
    expect([r.error, inOneLine(r.text)]).toEqual([undefined, "SELECT #1, @ -5, 5 !, count(*), t.* FROM ( SELECT 5 a ) t ORDER BY #1, #12;"]);
  });
  it("pg formats the statements that make and name an operator", async () => {
    const r = await formatText("create operator === (leftarg = int, rightarg = int, function = f); select a operator(s.<<#>>) b from t; drop operator @#@ (int, int);", "pg");
    expect(r.error).toBeFalsy();
    for (const s of ["CREATE OPERATOR === (", "a operator(s.<<#>>) b", "DROP OPERATOR @#@ (int, int);"]) expect(inOneLine(r.text)).toContain(s);
  });
  it.each(["mySql", "sqlite", "duckDb", "cockroachDb", "clickHouse"] as const)("%s formats a script with ? for its values", async (dialect) => {
    const r = await formatText("select a from t where b=? and c>=?+1 and ?<>d;", dialect);
    expect([r.error, inOneLine(r.text)]).toEqual([undefined, "SELECT a FROM t WHERE b = ? AND c >= ? + 1 AND ? <> d;"]);
  });
  it.each([["cockroachDb", "a between ?*2 and 3 and b=array[?*2] and ?||'x'=c"], ["clickHouse", "b mod ?=1 and c[?||'x']=? and [?*2, 1]=d"], ["mySql", "a between ?*2 and 3 and b mod ?=1 and ?->'$.x'=c"]] as const)("%s formats a sign behind a ? for a value: %s", async (dialect, sql) => {
    const r = await formatText(`select a from t where ${sql};`, dialect);
    expect([r.error, r.text.replace(/\s/g, "").toLowerCase()]).toEqual([undefined, `selectafromtwhere${sql.replace(/\s/g, "")};`]);
    expect((await formatText(r.text, dialect)).text).toBe(r.text);
  });
  it("clickHouse and cockroachDb keep their own ?", async () => {
    expect(inOneLine((await formatText("select a?-1:-2, (a>b)?c:d from t;", "clickHouse")).text)).toBe("SELECT a ? -1: -2, (a > b) ? c: d FROM t;");
    expect(inOneLine((await formatText("select a?'k', b?|c, b?&c, b@?'$.x' from t;", "cockroachDb")).text)).toBe("SELECT a ? 'k', b ?| c, b ?& c, b @? '$.x' FROM t;");
  });
  // psql's variables: `:'v'` is its value as a string, `:"v"` as a name.
  it.each(["pg", "cockroachDb"] as const)("%s formats a script with psql's variables", async (dialect) => {
    for (const v of [":'v'", ':"v"']) for (const op of ["=", "<>", ">=", "||"]) for (const [before, behind] of [["", ""], [" ", " "], [" ", ""], ["", " "]] as const) {
      const text = `\\set v 1\nselect a from t where b${before}${op}${behind}${v}::text;`, r = await formatText(text, dialect);
      expect([text, r.error, r.text.replace(/\s/g, "")]).toEqual([text, undefined, `\\setv1SELECTaFROMtWHEREb${op}${v}::text;`]);
      expect(r.text).toContain(v);
      expect((await formatText(r.text, dialect)).text).toBe(r.text);
    }
  });
  it.each([["pg", "f(a:=|/25, b:=!!q, c:=@-5)", "f (a := |/ 25, b := !! q, c := @- 5)"], ["duckDb", "f(a:=@ -5, b:=~c)", "f (a := @ -5, b := ~ c)"], ["duckDb", "a[ 1 : - : 2 ]", "a[1:-:2]"]] as const)("%s formats an operator beside a := or a : (%s)", async (dialect, sql, laid) => {
    const r = await formatText(`select ${sql};`, dialect);
    expect([r.error, inOneLine(r.text)]).toEqual([undefined, `SELECT ${laid};`]);
  });
  // Its scanner reads `.` and `*<>`, and `*=` in `t.*=u.*`, which it then refuses as a syntax error.
  it.each([["pg", "drop operator s.*<> (record, record);"], ["pg", "create operator s.*= (leftarg = int, rightarg = int, function = f);"], ["pg", "select 1 from t, u where t.*=u.*;"], ["duckDb", "select 1 from t, u where t.*=u.*;"]] as const)("%s puts no blank into an operator behind a dot: %s", async (dialect, text) => {
    const r = await formatText(text, dialect);
    if (r.error) expect(r.text).toBe(text);
    else expect(r.text).toMatch(/\*(<>|=)/);
  });
  it("oracle keeps substitution variables", async () => {
    const r = await formatText("select a from t where b=&v and c=&&w;", "oracle");
    expect([r.error, inOneLine(r.text)]).toEqual([undefined, "SELECT a FROM t WHERE b = &v AND c = &&w;"]);
  });
  // `:hi` is a parameter to the editor. The library takes every blank beside a `:` away.
  it.each(["pg", "cockroachDb", "duckDb"] as const)("%s formats an array's slice", async (dialect) => {
    const r = await formatText("select a[1:n], b[lo : hi], b[lo: hi], b[1 : 2], b[lo::int : n + 1], b[1:-1] from t", dialect), hi = dialect === "duckDb" ? "lo:hi" : "lo : hi";
    expect([r.error, inOneLine(r.text)]).toEqual([undefined, `SELECT a[1:n], b[${hi}], b[${hi}], b[1:2], b[lo::int${dialect === "duckDb" ? ":" : " : "}n + 1], b[1:-1] FROM t`]);
    expect((await formatText(r.text, dialect)).text).toBe(r.text);
  });
  it.each(["pg", "oracle"] as const)("%s formats a JSON object's names and values", async (dialect) => {
    const r = await formatText("select json_object('a': b, 'c' : d, 'e' : 'f', 'g' : \"H\") from t", dialect);
    expect([r.error, inOneLine(r.text).replace("object (", "object(")]).toEqual([undefined, "SELECT json_object('a' : b, 'c' : d, 'e' : 'f', 'g' : \"H\") FROM t"]);
  });
  it("oracle formats a JSON object's values of every kind", async () => {
    const r = await formatText("select json_object('a':'b', 'c' : (select 1 from dual), 'd' : 2, 'e' : :v) from t", "oracle");
    expect([r.error, inOneLine(r.text)]).toEqual([undefined, "SELECT json_object ( 'a' : 'b', 'c' : ( SELECT 1 FROM dual ), 'd' : 2, 'e' : :v ) FROM t"]);
  });
});

// A line that is no SQL holds an apostrophe that begins no string. Read as one, it ended at the comment's own apostrophe, and the
// rest of the comment came out as a statement of its own.
describe("Format below a line that is no SQL", () => {
  const NOTE = "-- it's old; delete from b;";
  /** [engine, the lines before the comment as they must come out, the statement below it]. */
  const SCRIPTS = [
    ["oracle", "REM don't run twice"], ["oracle", "REMARK don't run twice"], ["oracle", "PROMPT don't run twice"], ["oracle", "prom don't run twice"], ["oracle", "prompt don't run -\n  it's one line; twice"],
    ["oracle", "REM ------------------\nREM don't run twice\nREM ------------------"],
    ["pg", "\\echo don't run twice"], ["cockroachDb", "\\echo don't run twice"], ["pg", "\\! echo \"don't $$ run /* twice"],
    ["pg", "copy t (a, b) from stdin;\n1\tdon't  run;\n2\t/* $$ twice\n\\."], ["cockroachDb", "COPY t FROM STDIN;\n1\tdon't  run twice\n\\."],
    ["pg", "\\echo loading; now\ncopy t from stdin;\n1\tdon't  run twice\n\\."], ["pg", "\\copy t from stdin\n1\tdon't  run twice\n\\."],
    ["cockroachDb", "copy t from stdin \\g\n1\tdon't  run twice\n\\."], ["pg", "copy t from stdin; -- load\n1\tdon't  run twice\n\\."],
    ["mySql", "\\! echo don't run twice"], ["mySql", "system echo don't run twice"], ["mySql", "\\R don't \" run> "],
    ["mySql", "delimiter //\nselect  1//\nsource don't run.sql\nend //\ndelimiter ;"],
    ["sqlite", ".print don't run twice"], ["duckDb", ".print don't run twice"], ["duckDb", ".mode csv\n.print \"don't $$ run\n.print /* twice"],
    ["clickHouse", "insert into t format TSV\n1\tdon't  run\n2\ttwice; \"or\n;"], ["clickHouse", "insert into t (a, b) format CSV 1,\"don't;  run\";"],
    ["clickHouse", "insert into t format CSV\n1,\"a;\ndon't  run\"\n;"],
    ["clickHouse", "insert into t select format('{}', a) from input('a String') where format = 1 format CSV\nusers' don't  table\nor twice\n;"],
    ["clickHouse", "insert into t settings async_insert = 1 format JSONEachRow\n{\"a\":  \"don't run\"}\n{\"a\":  \"twice\"};"],
  ] as const;

  it.each(SCRIPTS)("%s keeps the line, the comment and what runs: %s", async (dialect, line) => {
    const from = dialect === "oracle" ? " from dual" : "";
    for (const nl of ["\n", "\r\n"]) {
      const text = `${line}\n${NOTE}\nselect a, b from t where a = 1;\nselect 'x'${from};`.replaceAll("\n", nl);
      const r = await formatText(text, dialect);
      expect(r.error).toBeFalsy();
      // The lines and the comment as they were, once each, and the statements laid out below them.
      expect(r.text.replaceAll("\r\n", "\n").startsWith(`${line}\n${NOTE}\nSELECT\n`), r.text).toBe(true);
      expect(r.text.match(/delete/gi)).toHaveLength(1);
      expect(r.text).toMatch(/\bFROM\s+t\s+WHERE\s+a = 1;/);
      expect(r.text).toMatch(/SELECT\s+'x'/);
      // A second Format changes nothing.
      expect((await formatText(r.text, dialect)).text).toBe(r.text);
    }
  });

  it.each(SCRIPTS)("%s keeps the line between and behind statements: %s", async (dialect, line) => {
    const r = await formatText(`select 'a' x from t;\n${line}\n${NOTE}\nselect 'b' x from t;\n${line}`, dialect);
    expect(r.error).toBeFalsy();
    expect(r.text.split(line)).toHaveLength(3);
    expect(r.text.match(/delete/gi)).toHaveLength(1);
    expect(r.text).toContain(`\n${NOTE}\n`);
    expect(r.text.match(/^SELECT$/gm)).toHaveLength(2);
  });

  it("clickHouse keeps a heredoc with an apostrophe in it, and the comment below", async () => {
    const r = await formatText(`select $$it's  a$$, $tag$don't$tag$ from t;\n${NOTE}\nselect 'x';`, "clickHouse");
    expect(r.error).toBeFalsy();
    for (const kept of ["$$it's  a$$", "$tag$don't$tag$", `\n${NOTE}\n`]) expect(r.text).toContain(kept);
    expect(r.text.match(/delete/gi)).toHaveLength(1);
  });

  it("keeps a client's command at the end of a statement", async () => {
    expect((await formatText("select a from t \\gset don't_\n-- it's old; delete from b;\nselect 1;", "pg")).text).toBe("SELECT\n    a\nFROM\n    t \\gset don't_\n-- it's old; delete from b;\nSELECT\n    1;");
    expect((await formatText("select a from t\\G\n-- it's old; delete from b;\nselect 1;", "mySql")).text).toBe("SELECT\n    a\nFROM\n    t\\G\n-- it's old; delete from b;\nSELECT\n    1;");
  });

  // Lines the lexer does not know for a client's. The apostrophe's string ends in the comment, right before a word.
  it.each([
    ["oracle", "R it's", 3], ["oracle", "select 1 from dual\n\nREM don't", 5], ["oracle", "DOC\nit's\n#", 5], ["mySql", "help it's", 3], ["clickHouse", "\\! echo it's", 3],
    ["pg", "copy t from stdin;\n1\tdon't", 4], ["sqlite", "print it's", 3], ["duckDb", "print it's", 3], ["cockroachDb", "print it's", 3],
  ] as const)("%s refuses a script whose string ends right before a word: %s", async (dialect, line, at) => {
    const text = `-- a\n${line}\n${NOTE}\nselect a from t;\nselect 'x' from t;`;
    expect(await formatText(text, dialect)).toEqual({ text, error: expect.stringMatching(new RegExp(`^The quote on line ${at} ends a text that starts on line \\d, and a word follows it directly\\. `)) });
  });

  // Here it ends in the comment with no word right behind it.
  it.each([
    ["oracle", "R it's"], ["oracle", "select 1 from dual\n\nREM don't"], ["mySql", "help it's"], ["clickHouse", "\\! echo it's"], ["clickHouse", "explain insert into t format TSV\n1\tit's\n;"],
    ["pg", "copy t from stdin;\n1\tdon't"], ["cockroachDb", "print it's"], ["sqlite", "print it's"], ["duckDb", "print it's"],
  ] as const)("%s refuses a script whose string ends in a comment below it: %j", async (dialect, line) => {
    for (const note of ["-- the users' table; delete from b;", "-- the users'; delete from b;", "/* the users'\n   table; delete from b; */", "/* a\n the users' */ select 1;"]) {
      const text = `${line}\nselect a from t;\n${note}\nselect 'x' from t;`;
      expect(await formatText(text, dialect), note).toEqual({ text, error: expect.stringMatching(/^The quote on line \d ends a text that starts on line \d, but it may stand in a comment\. /) });
    }
  });

  // A value between the line and the comment: the string that runs into the comment starts behind that value's blank or comma.
  it.each([
    ["oracle", "R it's"], ["oracle", "DOC\n it's here\n#"], ["mySql", "help it's"], ["pg", "copy t from stdin;\n1\tit's"], ["cockroachDb", "print it's"], ["sqlite", "select a from t\n.print it's"], ["duckDb", "select a from t\n.print it's"],
    ["clickHouse", "\\! echo it's"], ["cql", "show it's"],
  ] as const)("%s refuses a script whose comment is cut by a later string: %j", async (dialect, line) => {
    for (const middle of ["select f(a, ', ', b) from t;", "select ' ' from t;", "select '%' from t; select '-' from t;", "select 'a  b', ' c ' from t;"]) for (const note of ["-- the users' table; delete from b;", "-- the users'; delete from b;", "/* the users' table; delete from b; */", "-- it's old; delete from b;"]) {
      const text = `${line}\n${middle}\n${note}\nselect 1 from t;`, r = await formatText(text, dialect);
      expect(r.text, middle + note).toBe(text);
      expect(r.error).toBeTruthy();
    }
    // On the line of a value.
    const text = `${line}\nselect f(a, ' b') from t; -- the users' table; delete from b;\nselect 1 from t;`;
    expect(await formatText(text, dialect)).toEqual({ text, error: expect.any(String) });
  });
  // The apostrophe begins a word. What stands behind the comment's own one gives it away.
  it.each([["mySql", "help 'til"], ["mySql", "help \"x"], ["oracle", "R 'til then"], ["oracle", "select 1 from dual\n\nREM the '90s"], ["pg", "copy t from stdin;\n1\t'til"], ["pg", "copy t from stdin;\n1\t$$"], ["sqlite", "print 'til"], ["duckDb", "print 'til"], ["clickHouse", "\\! echo 'til"], ["cql", "show 'til"]] as const)(
    "%s refuses a script whose string begins a word and ends in a comment: %j", async (dialect, line) => {
      const quote = line.includes('"') ? '"' : line.includes("$$") ? "$$" : "'";
      for (const note of [`-- the users${quote} table; delete from b;`, `-- the users${quote}; delete from b;`, `/* the users${quote} table; delete from b; */`]) {
        const text = `${line}\n${note}\nselect 1 from t;`, r = await formatText(text, dialect);
        expect(r.text, note).toBe(text);
        expect(r.error).toBeTruthy();
      }
    });

  // Behind a statement, on its line: the string that ends in the comment is a short one.
  it.each([["oracle", "R 'til"], ["oracle", "R O'Brien"], ["mySql", "help 'til"], ["mySql", "help o'clock"], ["pg", "copy t from stdin;\n1\tO'Brien"], ["cockroachDb", "print o'clock"], ["sqlite", "print 'til"], ["duckDb", "print l'heure"], ["clickHouse", "help x o'clock"], ["cql", "show o'clock"]] as const)(
    "%s refuses a script whose comment behind a statement is cut: %j", async (dialect, line) => {
      for (const statement of ["select a from t where n = '%x%';", "select f(a, ', ') from t;", "select a from t where n = '-' and b = 'c d';"]) for (const note of ["-- it's old; delete from b;", "-- the users' table; delete from b;", "/* the users' table; delete from b; */"]) {
        const text = `${line}\n${statement} ${note}\nselect 1 from t;`, r = await formatText(text, dialect);
        expect(r.text, statement + note).toBe(text);
        expect(r.error).toBeTruthy();
      }
    });
  it("refuses a script whose comment is cut: a `*/` behind a `--`, one letter, another kind of quote", async () => {
    for (const [dialect, text] of [
      ["mySql", "help 'til\n/* the users' table\ndelete from b; -- old */\nselect 1 from t;"], ["pg", "copy t from stdin;\n1\tO'Brien\n-- the users' table from b\nselect 1 from t;"],
      ["mySql", "help it's\nhelp 5\" pipe\n-- the users' table; delete from b;\nselect 1 from t;"],
    ] as const) expect(await formatText(text, dialect)).toEqual({ text, error: expect.stringMatching(/^The quote on line \d /) });
  });
  it.each([["mySql", "help 'til"], ["pg", "copy t from stdin;\n1\t'til"], ["oracle", "R 'til then"], ["sqlite", "print 'til"], ["duckDb", "print 'til"], ["cql", "show 'til"]] as const)(
    "%s refuses a script whose comment begins behind a value and is cut on its next line: %j", async (dialect, line) => {
      const text = `${line}\nselect ', ' from t; /* a\n the users' x\n delete from b; */\nselect 1 from t;`;
      expect(await formatText(text, dialect)).toEqual({ text, error: expect.stringMatching(/^The quote on line \d ends .* may stand in a comment/) });
    });
  // The comment's own words begin a statement, or its end stands in code: nothing else shows that a quote is misplaced.
  it.each([["mySql", "help 'til"], ["pg", "copy t from stdin;\n1\t'til"], ["cockroachDb", "print 'til"], ["oracle", "R 'til then"], ["sqlite", "print 'til"], ["duckDb", "print 'til"], ["cql", "show 'til"]] as const)(
    "%s refuses a script whose cut comment holds a statement: %j", async (dialect, line) => {
      for (const rest of ["-- the users' delete from b;", "-- the users' old drop table b", "select ' ' from t; -- the users' and update t set a = 1;", "-- the users' 'q' delete from b;", "-- the users' grant all on b to c;", "-- the users' x commit;", "-- the users' select f();", "select '%x%', '-----' from t; /* it's old the users'\ndelete from b; */"]) {
        const text = `${line}\n${rest}\nselect 1 from t;`, r = await formatText(text, dialect);
        expect(r.text, rest).toBe(text);
        expect(r.error).toBeTruthy();
      }
    });
  it.each([["mySql", "help 'til"], ["sqlite", "print 'til"]] as const)("%s refuses a script whose cut comment holds a REPLACE", async (dialect, line) => {
    const text = `${line}\n-- the users' replace into b values (1);\nselect 1 from t;`;
    expect(await formatText(text, dialect)).toEqual({ text, error: expect.any(String) });
  });
  // Two apostrophes on the one line: no string runs into the lines below, and what stands behind a `;` on the line came out as a statement.
  it.each([
    ["oracle", "R "], ["oracle", "select 1 from dual\n\nREM "], ["mySql", "help "], ["pg", "copy t from stdin;\n1\t"], ["cockroachDb", "print "], ["sqlite", "print "], ["duckDb", "print "],
    ["clickHouse", "help x "], ["cql", "show "],
  ] as const)("%s refuses a script with two apostrophes on a line that is no SQL: %j", async (dialect, line) => {
    for (const words of ["don't run, it's old;", "don't run, the users' list;", "the table's list, it's old;", "someone else's list, it's old;", "the users', dogs' food;", "(the users') and (dogs');", "the users'. The dogs';", "the users'; the dogs';",
      "the users'-dogs' list;", "the users'/dogs' list;", "see the table's, the users' list;", "see the xml', the users' list;", "heights 5'10, 6'2;", "the users' 5'10;", "the users'\u2014dogs' list;", "the users'\u2026 the dogs' list;", "dell'acqua e l'aria;", "qu'il parte, d'accord;", "the dogs'\tand cats' list;", "the rows' order, the users' list;", "the columns' order, the users' list;", "O'Brien and the users' list;", "l'heure d'\u00e9t\u00e9;", "it's 5 o'clock, delete it;", "'90s it's old;", "the users' and the dogs';"]) for (const above of ["", "select 'a\nb' from t;\n"]) {
      const text = `${above}${line}${words} delete from b;\nselect 2 from t;`, r = await formatText(text, dialect);
      expect(r.text, words).toBe(text);
      expect(r.error, words).toMatch(/^A quote on line \d may stand in a comment\. Check the quotes up to that line to format the text\.$/);
    }
  });
  // One apostrophe on each of two such lines: what stands between them was read inside out, its values' blanks laid out as code.
  it.each([
    ["oracle", "R "], ["oracle", "select 1 from dual\n\nREM "], ["mySql", "help "], ["pg", "copy t from stdin;\n1\t"], ["cockroachDb", "print "], ["sqlite", "print "], ["duckDb", "print "],
    ["clickHouse", "help x "], ["cql", "show "],
  ] as const)("%s refuses a script with an apostrophe on each of two lines that are no SQL: %j", async (dialect, line) => {
    for (const [one, two] of [["don't run this", "check the users' list;"], ["the users' list", "the dogs' food;"], ["check the users'", "check the dogs' food;"], ["O'Brien wrote this", "the users' list;"], ["see the table's end", "the users' list;"]])
      for (const between of ["", "select a from t where a like '%a   b%';\n", "select 1,2 from t;\n\n"]) for (const eol of ["\n", "\r\n"]) {
        const text = `${line}${one}\n${between}${line}${two} delete from b;\nselect 2 from t;`.replaceAll("\n", eol), r = await formatText(text, dialect);
        expect(r.text, text).toBe(text);
        expect(r.error, text).toMatch(/^The quote on line \d ends a text that starts on line \d, /);
      }
  });
  it.each(["pg", "cockroachDb", "mySql", "sqlite", "duckDb", "clickHouse", "oracle", "cql", "tsql"] as const)("%s takes a string over several lines glued to a word of SQL for no prose", async (dialect) => {
    const { strayQuote } = await import("../formatParts");
    for (const text of ["select N'a b\n c d', text'a b\nc d', xml'\n<a b=\"c\"/>', json'\n{}' from t; select 1;", "comment on table t is'the first line\nthe second'; select 1;", "select * from t where a like't%\n b'and b ='x\ny z'; select 1;",
      "create table t (a int comment'some text\nmore', b int default'so\n'); select 1;", "alter user x password'my secret\nword'; select 1;", "select hstore'\n a=>1, b=>2';", "select geometry'\nPOLYGON((0 0, 1 1))', jsonpath'\n$.a'; select 1;", "select a' first\nline' from t;"])
      expect(strayQuote(text, dialect), text).toBeUndefined();
  });
  // Under NO_BACKSLASH_ESCAPES the string ends at `\'`, and a comment follows.
  it("mySql refuses a script whose comment is cut behind a `\\'` on its line", async () => {
    for (const line of ["select 'C:\\', 1 -- it's old; delete from b;", "select 'C:\\', 1; -- the users' list; delete from b;", "select f('C:\\') /* it's old; delete from b; */ from t;", "select 'C:\\' from t; # the users' list; delete from b;",
      "select \"C:\\\", 1 -- 5\" pipe; delete from b;", "select 'C:\\', ',', 1 -- the users' list; delete from b;", "select 'C:\\', 'x' from t;",
      "select 'C:\\'-- the users' list; delete from b;", "select 'C:\\'# the users' list; delete from b;", "select 'C:\\'/* it's old; delete from b; */ from t;"]) {
      const text = `${line}\nselect 2 from t;`, r = await formatText(text, "mySql");
      expect(r.text, line).toBe(text);
      expect(r.error, line).toMatch(/^A quote on line 1 may stand in a comment\. /);
    }
  });
  // `#4` in a value is a number, `#1 users' table` a comment whose DELETE would be laid out as a statement.
  it.each(["mySql", "clickHouse"] as const)("%s refuses a script whose comment begins with a number and is cut", async (dialect) => {
    const text = `${dialect === "mySql" ? "R" : "select 1 as"} it's\n#${dialect === "mySql" ? "" : " "}1 users' table; delete from b;\nselect 2 from t;`;
    expect(await formatText(text, dialect)).toEqual({ text, error: expect.stringMatching(/^The quote on line 2 ends a text that starts on line 1, /) });
  });
  it.each([
    ["pg", "select date'2024-01-01' d, interval'1'day, point'(1,2)' p from t; select 2;"], ["pg", "select'some text'x from t; "], ["pg", "select'some text'from t; select 2 from t where a='x'and b='y'; select 3;"],
    ["mySql", "insert into l values ('it\\'s \\'x\\', ok'); delete from x;"], ["mySql", "insert into l values (1, 'He said \\'hi\\' -- and left', 2), (2, 'x', 3); select 2;"], ["mySql", "select _utf8mb4'some text' a from t; select 2;"],
    ...(["pg", "cockroachDb", "mySql", "sqlite", "duckDb", "clickHouse", "oracle"] as const).flatMap((d) => [
      [d, "insert into l values ('start -- now'); delete from x; insert into l values ('don''t run, it''s old'); select 1;"] as const,
      [d, "select case when a='x'then'some y'else'z'end from t; select 2;"] as const,
      // A no-break space is a blank, no word.
      [d, "select 'a\nb'\u00a0, 'c'\u00a0, 2 from t; select\u00a0'some text' from t;"] as const,
    ]),
  ] as const)("%s formats strings that stand close to words: %j", async (dialect, text) => {
    const r = await formatText(text, dialect);
    expect(r.error).toBeFalsy();
    expect(r.text).not.toBe(text);
  });
  // Glued to a string, whether or not the engine's lexer knows the word.
  it.each(["pg", "cockroachDb", "mySql", "sqlite", "duckDb", "clickHouse", "oracle", "cql", "tsql"] as const)("%s takes a word of SQL directly before or behind a string for no prose", async (dialect) => {
    const { strayQuote } = await import("../formatParts");
    for (const text of ["select * from t where a like't%'; select 1;", "with a as (select * from t where b like's%') select * from a;", "select * from t where a like'x!_%'escape'!'; select 1;",
      "select case when a=1 then'd - x'else'y'end from t; select 1;", "select case a when'm, n'then'some text'else'll x'end from t; select 1;", "create table t (a int comment'some text', b int comment', and b'); select 1;",
      "select group_concat(a separator', '), group_concat(a separator' and ') from t; select 1;", "select * from t where a regexp'd .*' or a glob't *' or a rlike'some text'; select 1;",
      "select * from t where name between'a b'and'c d'; select 2;", "select * from t where a='some text'join b=1 or a='x y'offset 2 or a='x'at time zone'a b'; select 2;",
      "alter user x password'my secret word'; select 1;", "select text'hello world', text' a b', json'[1, \"a b\"]'; select 1;", "attach'my file.db'as x; select 1;", "select sum(a) over (order by b range interval'1 day'preceding) from t; select 1;", "alter table t add a int comment'some text'first; select 1;", "create table t (a int) location'/data/my files'; select 1;",
      "select interval' 6 days', interval'-1 day', date' 2024-01-01', json'{\"a b\": 1}', inet'::1', point'(1, 2)' from t; select 1;"])
      expect(strayQuote(text, dialect), text).toBeUndefined();
  });
  // Known to the lexer or not.
  it.each(["pg", "cockroachDb", "mySql", "sqlite", "duckDb", "clickHouse", "oracle", "cql", "tsql"] as const)("%s takes a letter that a string may begin with for no word", async (dialect) => {
    const { strayQuote } = await import("../formatParts");
    expect(strayQuote("select N'some text', n'a b', e'c d', E'c d', X'aa ff', b'0 1', N's x' from t; select 2;", dialect)).toBeUndefined();
  });
  // What Format leaves as it is may hold any quotes and comments: mysqldump's triggers, a PL/SQL unit.
  const DUMP = "insert into t values (1),(2);\nDELIMITER ;;\n/*!50003 CREATE*/ /*!50003 TRIGGER `r` BEFORE INSERT ON `t` FOR EACH ROW BEGIN\n  /* keep it positive */\n  SET NEW.a = ABS(NEW.a);\nEND */;;\nDELIMITER ;\n";
  it.each([
    ["mySql", DUMP],
    ["mySql", "delimiter //\ncreate procedure p() begin set @s = 'select 1\n-- all'; prepare x from @s; end//\ndelimiter ;\n"],
    ["oracle", "begin\n  execute immediate 'select 1\n-- all'; commit;\n  x := 'a /* b\n'; y := '*/'; /* c */\nend;\n/\n"],
  ] as const)("%s lays out what stands below a part that it keeps: %j", async (dialect, part) => {
    const r = await formatText(`${part}select 1,2 from t;`, dialect);
    expect(r.error).toBeFalsy();
    expect(r.text).toContain("SELECT\n    1,\n    2\nFROM\n    t;");
    expect(r.text).toContain(part.slice(part.toUpperCase().indexOf("DELIMITER") + 1).trimEnd());
  });
  it("mySql lays out what stands below an executable comment with a comment in it", async () => {
    const { strayQuote } = await import("../formatParts");
    expect(strayQuote("/*!50003 CREATE TABLE t (a int /* id */, b int /* x */, c int) */;\nselect 1;", "mySql")).toBeUndefined();
    // MySQL's comments do not nest, PostgreSQL's do.
    expect(strayQuote("/* a /* b */ c */ select 1;", "mySql")).toMatch(/^Line 1 ends a comment that begins nowhere\. /);
    expect(strayQuote("/* a /* b */ c */ select 1;", "pg")).toBeUndefined();
    expect(strayQuote("select 1 /* a */ , 2 */;", "mySql")).toMatch(/^Line 1 ends a comment that begins nowhere\. /);
  });
  it("refuses a script whose comment is cut: a `#` without a blank, a quoted name of CQL", async () => {
    for (const [dialect, text] of [
      ["mySql", "help 'til\n#the users' table; delete from b;\nselect 1 from t;"], ["cql", "show 5\" pipe\n-- 6\"; delete from b;\nselect 1 from t;"], ["cql", "show 5\" pipe\n/* 6\" pipe\n delete from b; */\nselect 1 from t;"],
    ] as const) expect(await formatText(text, dialect), text).toEqual({ text, error: expect.any(String) });
  });
  // `option` is reserved on other engines only: a word all the same.
  it.each(["pg", "cockroachDb", "sqlite", "duckDb", "clickHouse", "cql"] as const)("%s refuses a script whose comment is cut before another engine's reserved word", async (dialect) => {
    const text = "show 'til then\nselect a,--l'option; delete from b;\nselect 1 from t;";
    expect(await formatText(text, dialect)).toEqual({ text, error: expect.stringMatching(/^The quote on line 2 ends a text that starts on line 1, and a word follows it directly\. /) });
  });
  it("names the line of a comment's end that has no beginning", async () => {
    const text = "print 'til\nselect '-----'; /* it's old\ndelete from b; */\nselect 1;", its = text.replace("'til", "it's");
    expect(await formatText(text, "cockroachDb")).toEqual({ text, error: "Line 3 ends a comment that begins nowhere. Check the quotes and comments above it to format the text." });
    // `it's` alone tells where the quote is.
    expect(await formatText(its, "cockroachDb")).toEqual({ text: its, error: "The quote on line 2 ends a text that starts on line 1, but it may stand in a comment. Check the quotes on both lines to format the text." });
    expect((await formatText("prompt */ x\nselect 1,2 from dual;\nREM a */", "oracle")).text).toBe("prompt */ x\nSELECT\n    1,\n    2\nFROM\n    dual;\n\nREM a */");
  });
  // What a string holds, or what stands behind it, may look like a comment's end.
  it.each([
    ["pg", "alter table t add column a text default 'image/*,application/pdf';\ncreate function f() returns trigger as $$\nbegin\n  /* keep it */\n  return new;\nend;\n$$ language plpgsql;"],
    ["pg", "insert into t (a) values ('a\n-- b') on conflict do update set a = 'x';\ncomment on table t is 'a\n-- b';"],
    ["cql", "create table n (id int primary key) with comment = 'a\nb';\nbegin batch insert into l (id, url) values (1, 'https://x.y/z'); update l set a = 1 where id = 2; apply batch;\nupdate l set url = 'https://x.y/z' where id = 1; select * from l;"],
    ["cql", "insert into l (id, url) values (1, 'a\nhttps://x.y/z'); update l set a = 1 where id = 2;"],
    ["mySql", "select concat('select /*+ MAX_EXECUTION_TIME(', 1000, ') */ count(*)\nfrom ', name, ';') from t;"],
    ...(["oracle", "pg", "sqlite", "duckDb"] as const).map((d) => [d, "select 'create view v_' || lower(name) || ' as\nselect /*+ parallel(' || degree || ') */ *\nfrom ' || name || ';'\nfrom t;"] as const),
    ["mySql", "insert into t (a) values ('a\n-- b') on duplicate key update a = 'x';\nselect 'a\n-- b' from t for update;"],
    ["pg", "select a from t where path like 'static /*.js';\ndo $$\nbegin\n  execute 'select 1 /* c */';\nend $$;"],
    ["duckDb", "select * from read_parquet('s3://b/events /*.parquet');\n-- every: */15 * * * *\ncomment on view v is 'a\nb';"],
    ...(["pg", "cockroachDb", "mySql", "sqlite", "duckDb", "clickHouse", "oracle"] as const).flatMap((d) => [
      [d, "insert into c (id, v) values (1, 'a /*.log');\ninsert into c (id, v) values (2, 'b { }\n/* links */\na { }');"] as const,
      [d, "insert into r values ('/api/*/users', 'a\nb'), ('/files /*.png', 'c\n/api/*/users');"] as const,
      [d, "insert into r values ('a\nb'); insert into r values ('https://x.y/z#frag'); insert into r values ('a--b'); select 1;"] as const,
      [d, "insert into r values ('a\nb'); insert into r values ('Apt. #4', 'https://x.y/#/a/b'); insert into r values ('Suite #6'); select 1;"] as const,
      [d, "insert into r values ('User-agent: *\nDisallow: /tmp /*');\ninsert into r values ('Accept: */*\nHost: x');"] as const,
      [d, "insert into r values ('a\n-- b', replace(c, 'x', 'y'));\nselect 'a\n-----'; select 1;"] as const,
    ]),
  ] as const)("%s formats a script whose strings hold a comment's signs: %j", async (dialect, text) => {
    const r = await formatText(text, dialect);
    expect(r.error).toBeFalsy();
    expect(r.text).not.toBe(text);
  });
  it.each(["pg", "cockroachDb", "mySql", "sqlite", "duckDb", "clickHouse", "oracle"] as const)("%s lays out strings that hold a comment's signs, one below the other", async (dialect) => {
    const text = "insert into h values ('User-agent: *\nDisallow: /tmp/*');\ninsert into h values ('Accept', '*/*');\ninsert into h values ('a -- b', '-- c');\nselect '*/5 * * * *';", r = await formatText(text, dialect);
    expect(r.error).toBeFalsy();
    for (const kept of ["'User-agent: *\nDisallow: /tmp/*'", "'*/*'", "'a -- b'", "'-- c'", "'*/5 * * * *'"]) expect(r.text).toContain(kept);
  });

  const list = (n: number) => `insert into t values ${"(1, 'a', 'b -- c'), ".repeat(n)}(2, 'c');`;
  it.each([
    ["a long line", list], ["a stray apostrophe above a long line", (n) => `R it's\n' ${list(n)}`], ["a string over two lines above a long line", (n) => `select 'a\nb'; ${list(n)}`],
    ["strings over two lines that end as a comment does", (n) => "select '/usr/*\n/var/*';\n".repeat(n)], ["strings over two lines that end in a comment", (n) => "select 'a\n-- b', 1;\n".repeat(n)],
    ["strings with a \\' on one line", (n) => `select ${"'a\\', b -- c' , ".repeat(n)}1;`], ["strings between words on one line", (n) => `select ${"x'a b'c, ".repeat(n)}1;`],
    ["comments that run", (n) => "/*!40101 SET a */;\n".repeat(n / 2) + "/*!50001 create table t (a int /* x */) */;\n".repeat(n / 2)],
  ] as [string, (n: number) => string][])("looks at each string once: %s", async (_, make) => {
    const { strayQuote } = await import("../formatParts"), { getStream } = await import("../completion/lexer");
    const timeOf = (text: string, dialect: Dialect) => { getStream(text, dialect); const from = performance.now(); strayQuote(text, dialect); return performance.now() - from; };
    // Sixteen times the text takes about 16 times as long, with a loop over all of it for each string about 256 times. The limit is four times off either. The least of a few runs counts: others use the computer too.
    for (const dialect of ["pg", "mySql", "oracle"] as const) {
      const small = make(1_250), large = make(20_000);
      let least = Infinity, most = Infinity;
      for (let i = 0; i < 6 && (!i || most > 64 * Math.max(least, 2)); i++) [least, most] = [Math.min(least, timeOf(small, dialect), timeOf(small, dialect)), Math.min(most, timeOf(large, dialect))];
      expect(most, dialect).toBeLessThan(64 * Math.max(least, 2));
    }
  }, 60_000);

  // A string may hold what looks like a comment.
  it.each(["pg", "cockroachDb", "mySql", "sqlite", "duckDb", "clickHouse", "oracle"] as const)("%s lays out a string over several lines that holds a comment's signs", async (dialect) => {
    for (const value of ["'Hello\n-- Bob'", "'a\n-- it''s b\nc'", "'/usr/*\n/var/*'", "'a\n/* b */'"]) for (const rest of [";", ");", " as c;", " , 'x';\n/* it's */ select 1;", " , 'x' -- it's\n;"]) {
      const r = await formatText(`select ${rest.startsWith(")") ? "f(" : ""}${value}${rest}`, dialect);
      expect(r.error, value + rest).toBeFalsy();
      expect(r.text).toContain(value);
    }
  });

  it.each([["mySql", "as c"], ["pg", "as c"], ["sqlite", "from dual"], ["oracle", "from dual"]] as const)("%s lays out a string over two lines with a keyword right behind it", async (dialect, rest) => {
    const r = await formatText(`select 'a\nb'${rest};`, dialect);
    expect(r.error).toBeFalsy();
    expect(r.text).toContain("'a\nb'");
  });

  // What only looks like such a line: a name, a member, a word of a statement, and a string that really runs over the line's end.
  it.each([
    ["oracle", "select a rem, 'x\n-- y; z' from t\nwhere remark = 'x\n-- y; z';"], ["oracle", "begin\n  execute immediate 'delete from a\n  -- it''s; old';\nend;\n/"],
    ["mySql", "select system, 'x\n-- y; z' from t;"], ["duckDb", "select t\n.a, 'x\n-- y; z' from t;"], ["sqlite", "select t\n.a, 'x\n-- y; z' from t;"],
    ["pg", "select E'\\\\', 'x\n-- y; z' from t;"], ["clickHouse", "select a from t format TSV;"], ["clickHouse", "insert into t format Values (1, 'x\n-- y; z');"],
  ] as const)("%s reads a string over the line's end where the line is SQL: %s", async (dialect, text) => {
    const r = await formatText(text, dialect);
    expect(r.error).toBeFalsy();
    expect(r.text.replace(/\s+/g, "").toLowerCase()).toBe(text.replace(/\s+/g, "").toLowerCase());
    for (const s of text.match(/'x\n-- y; z'/g) ?? []) expect(r.text).toContain(s);
  });
});
