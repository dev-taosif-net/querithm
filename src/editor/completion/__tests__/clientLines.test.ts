import { describe, expect, it } from "vitest";
import type { Dialect } from "../../../ipc/contract";
import { clientLinesOf, isLiteral, keptParts } from "../../formatParts";
import { clearTokenCache, getStream, tokenize } from "../lexer";
import { oracleStatements } from "../oracleStatements";
import cases from "./fixtures/client-lines.json";

// The sidecar reads the same file (ClientLinesTests): its tokenizers have to end the same comments, strings and names at the same place.
describe("lines and rows that are no SQL", () => {
  it.each(cases.flatMap((c) => c.engines.map((engine) => [engine, c.name, c] as const)))("%s, %s", (engine, _, c) => {
    expect(tokenize(c.text, engine as Dialect).filter(isLiteral).map((t) => c.text.slice(t.start, t.end))).toEqual(c.literals);
  });

  // Read to the script's end from every line, this took quadratic time: 51 s for 20,000 lines of the first one.
  it.each([
    ["pg", "\\echo /* it's\n"],
    ["pg", "\\echo $$ it's\n"],
    ["pg", "copy t from stdin;\n"],
    ["pg", "copy t from stdin;\n1\tit's\n\\.\n"],
    ["mySql", "\\! /* it's\n"],
    ["sqlite", ".print /* it's\n"],
    ["duckDb", ".print $$ it's\n"],
    ["oracle", "REM /* it's\n"],
    ["oracle", "REM 'x -\n"],
    ["clickHouse", "insert into t format TSV\n1\tit's\n;\n"],
    ["clickHouse", "format x "],
    ["pg", "copy t from stdin "],
    ["mySql", "delimiter //\nsource it's//\n"],
    ["oracle", "' || 'b -\n"],
    ["oracle", "*/ 1 /* -\n"],
    ["pg", "\\x a \\\\ "],
    ["clickHouse", "insert into t format JSONEachRow {\"a\": 1}; "],
    ["clickHouse", "insert into t format JSON \\\"\n;\n"],
  ] as const)("many such lines are each read once: %s, %j", (dialect, line) => {
    const text = line.repeat(20_000);
    clearTokenCache();
    const started = performance.now();
    getStream(text, dialect);
    for (const at of [0, text.length >> 1, text.length - 1]) getStream(`${text.slice(0, at)} ${text.slice(at)}`, dialect); // a keystroke
    clientLinesOf(text, dialect);
    if (dialect === "oracle") oracleStatements(text);
    expect(performance.now() - started).toBeLessThan(12_000);
  }, 60_000);

  it("many heredoc tags that nothing closes are searched for once", () => {
    clearTokenCache();
    const started = performance.now();
    expect(getStream(Array.from({ length: 60_000 }, (_, i) => `$a${i}$`).join(" ") + " $b$x$b$", "clickHouse").code.filter((t) => t.tag)).toHaveLength(1);
    expect(performance.now() - started).toBeLessThan(5_000); // 64 s at 1 MB
  }, 60_000);

  const lines = (text: string, dialect: Dialect) => clientLinesOf(text, dialect).map((l) => text.slice(l.start, l.end));
  it("finds a client's lines", () => {
    expect(lines("\\echo a\nselect 1 \\gset b\n\\pset c 1 \\\\ select 2\\; select 3;", "pg")).toEqual(["\\echo a", "\\gset b", "\\pset c 1 \\\\"]);
    expect(lines("system ls\nselect 1\\G select \\N;\r\n\\u db\r\nprompt : x\nselect 1\nsystem", "mySql")).toEqual(["system ls", "\\G", "\\u db"]);
    expect(lines(".mode csv\n .print a\nselect a\n.b, .5;\n.x", "sqlite")).toEqual([".mode csv", ".print a", ".x"]);
    expect(lines("select 1;\n\\echo a", "clickHouse")).toEqual([]);
    // Behind mysql's own delimiter a statement starts, behind a `;` in a body none does.
    expect(lines("delimiter $$\nbegin a;\nsource b;\nend$$\nsource c\nDELIMITER ;\nsource d", "mySql")).toEqual(["delimiter $$", "source c", "DELIMITER ;", "source d"]);
  });
  it("finds SQL*Plus's lines where the statements have them", () => {
    const text = "SET ECHO ON\nREM a -\n b\nselect 1\nset x;\nset role r;\n@file\nbegin\n  exit;\nend;\n/\nPROMPT c;\n";
    expect(lines(text, "oracle")).toEqual(["SET ECHO ON", "REM a -\n b", "@file", "PROMPT c;"]);
    expect(oracleStatements(text).filter((s) => s.kind === "client").map((s) => text.slice(s.start, s.end))).toEqual(["SET ECHO ON", "REM a -\n b", "@file", "PROMPT c"]);
  });
  it("keeps a statement with rows below it whole", () => {
    const parts = (text: string, dialect: Dialect) => keptParts(text, dialect).map((p) => text.slice(p.start, p.end));
    expect(parts("select 1; insert into t format TSV\n1\n; select 2;", "clickHouse")).toEqual(["insert into t format TSV\n1\n;"]);
    expect(parts("select 1;\ncopy t from stdin with (format csv);\n1\n\\.\nselect 2;", "pg")).toEqual(["copy t from stdin with (format csv);\n1\n\\."]);
    // COPY starts behind psql's own lines, `\\g` ends it too, and `\\copy` is one of them.
    expect(parts("\\echo a; b\ncopy t\n\\echo c;\nfrom stdin; -- load\n1\n\\.\nselect 2;", "pg")).toEqual(["\\echo a; b", "copy t\n\\echo c;\nfrom stdin; -- load\n1\n\\."]);
    expect(parts("select 1 \\gset\ncopy t from stdin \\g\n1\n\\.\nselect 2;", "pg")).toEqual(["\\gset", "copy t from stdin \\g\n1\n\\."]);
    expect(parts("select 1\n\\copy t from stdin with csv\n1\n\\.\n\\copy t to stdout\n1\n\\.\n", "pg")).toEqual(["\\copy t from stdin with csv\n1\n\\.", "\\copy t to stdout", "\\."]);
    expect(parts("\\echo copy t from stdin;\n1\n\\.\n", "pg")).toEqual(["\\echo copy t from stdin;", "\\."]);
    expect(parts("select 1;\ndelimiter //\nselect 1//\ndelimiter $$\nselect 2$$\nsource a\ndelimiter ;\nselect 2;\ndelimiter //\nx//", "mySql"))
      .toEqual(["delimiter //\nselect 1//\ndelimiter $$\nselect 2$$\nsource a\ndelimiter ;", "delimiter //\nx//"]);
    // Without its last line there are no rows to tell from the SQL below.
    expect(parts("copy t from stdin;\nselect 2;", "pg")).toEqual([]);
    expect(parts("copy t to stdout;\n1\n\\.\n", "pg")).toEqual(["\\."]);
  });
});
