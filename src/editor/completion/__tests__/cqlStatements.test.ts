// Phase D8: the webview cuts a CQL script as the sidecar does (one fixture both suites read: CqlClassifierTests on the .NET
// side), so Execute current statement never sends a part of a batch.
import { readFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { beforeEach, describe, expect, it } from "vitest";
import { cqlStatements, cqlStatementStart } from "../cqlStatements";
import { reservedWords } from "../keywords";
import { clearTokenCache } from "../lexer";
import { statementBoundsAt } from "../sqlText";

const cases = JSON.parse(readFileSync(fileURLToPath(new URL("./fixtures/cql-statements.json", import.meta.url)), "utf8")) as { name: string; text: string; requests: string[] }[];
/** What Execute current statement sends with the cursor at the `|` of `marked`. */
const sent = (marked: string) => {
  const at = marked.indexOf("|"), text = marked.slice(0, at) + marked.slice(at + 1);
  const b = statementBoundsAt(text, at, "cql");
  return text.slice(b.start, b.end);
};

beforeEach(() => clearTokenCache());

describe("CQL statements: parity with the sidecar (shared fixture)", () => {
  it("the fixture has cases", () => expect(cases.length).toBeGreaterThanOrEqual(25));
  it.each(cases.map((c) => [c.name, c] as const))("%s", (_, c) => expect(cqlStatements(c.text).map((s) => c.text.slice(s.start, s.end))).toEqual(c.requests));
});

describe("CQL: Execute current statement", () => {
  const batch = "BEGIN UNLOGGED BATCH USING TIMESTAMP 5\nUPDATE t SET a = 1 WHERE id = 1;\nDELETE FROM t WHERE id = 2;\nAPPLY BATCH";
  const script = `SELECT * FROM t; ${batch};\nSELECT 2`;

  it("a cursor anywhere in a batch sends the whole batch, never one of its writes", () => {
    const from = script.indexOf("BEGIN");
    for (let at = from; at <= from + batch.length + 1; at++) {
      const b = statementBoundsAt(script, at, "cql");
      expect(script.slice(b.start, b.end), `at ${at - from}`).toBe(batch);
    }
  });

  it("a batch that is not finished goes whole too: the sidecar refuses it with the reason", () => {
    expect(sent("BEGIN BATCH INSERT INTO t (id) VALUES (1); INSERT INTO t (id) VAL|UES (2);")).toBe("BEGIN BATCH INSERT INTO t (id) VALUES (1); INSERT INTO t (id) VALUES (2);");
  });

  it("words that start a statement in SQL do not cut one", () => {
    for (const cql of ["INSERT INTO t (id) VALUES (1) IF NOT EXISTS|", "UPDATE t SET a = 1 WHERE id = 1 IF a = 2|", "ALTER TABLE t DROP| c", "CREATE FUNCTION f (x int) CALLED ON NULL INPUT RETURNS int LANGUAGE java AS 'return x;'|"])
      expect(sent(cql)).toBe(cql.replace("|", ""));
  });

  it("between statements: one starting later on the line, else the one before; nothing without a statement", () => {
    expect(sent("SELECT 1;|")).toBe("SELECT 1");
    expect(sent("SELECT 1; | SELECT 2")).toBe("SELECT 2");
    expect(sent("SELECT 1;\n|\nSELECT 2")).toBe("SELECT 1");
    expect(sent("|\nSELECT 1")).toBe("");
    expect(sent("-- a|")).toBe("");
  });
});

describe("CQL: the statement a reader of tables starts from", () => {
  it("is the write at the cursor inside a batch, the first one before it, and the statement itself elsewhere", () => {
    const text = "SELECT 1; BEGIN BATCH INSERT INTO a (id) VALUES (1); UPDATE b SET v = 1 WHERE id = 1; APPLY BATCH; SELECT 2";
    const start = (word: string) => text.slice(cqlStatementStart(text, text.indexOf(word) + 1)).split(" ")[0];
    expect(["SELECT 1", "BEGIN", "INTO a", "b SET", "APPLY"].map(start)).toEqual(["SELECT", "INSERT", "INSERT", "UPDATE", "UPDATE"]);
    expect(cqlStatementStart(text, text.length)).toBe(text.indexOf("SELECT 2"));
    expect(cqlStatementStart("BEGIN BATCH APPLY BATCH", 3)).toBe(0);
    const above = "-- nightly\nBEGIN BATCH\nINSERT INTO a (id) VALUES (1);\nAPPLY BATCH";
    expect(cqlStatementStart(above, 4)).toBe(above.indexOf("INSERT")); // on a comment above the first statement
    expect(cqlStatementStart("", 0)).toBe(0);
  });
});

describe("CQL reserved words: the same list as the sidecar's CqlKeywords", () => {
  it("holds every word the sidecar reserves, and no other", () => {
    const cs = readFileSync(fileURLToPath(new URL("../../../../sidecar/Querithm.Intelligence.Cassandra/CqlKeywords.cs", import.meta.url)), "utf8");
    // The string literals of one initialiser (a C# source file, not CQL).
    const from = cs.indexOf("Reserved = Set("), words = [...cs.slice(from, cs.indexOf(";", from)).matchAll(/"([a-z ]+)"/g)].flatMap((m) => m[1].trim().split(" "));
    expect(words).toHaveLength(59);
    expect([...reservedWords("cql")].sort()).toEqual(words.map((w) => w.toUpperCase()).sort());
  });
});
