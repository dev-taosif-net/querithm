import { beforeAll, describe, expect, it, vi } from "vitest";

vi.mock("../monaco", () => ({ monaco: { languages: { CompletionItemKind: {} } } }));
vi.mock("../editors", () => ({ tabIdOfModel: () => "t1", modelOwner: (k?: string) => k, onEditorCreated: () => {}, onModelContent: () => {} }));
const rpc = vi.fn();
vi.mock("../../ipc/client", () => ({ rpc: (...a: unknown[]) => rpc(...a), onNotify: () => () => {}, shell: {}, RpcError: class extends Error {} }));

const { formatText } = await import("../providers");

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

  // D4 S06: Oracle formats statement by statement (oracleFormat.ts).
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
