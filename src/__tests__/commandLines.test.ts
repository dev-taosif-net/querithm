// Phase D9, session 2: the trait of a dialect whose text is commands, one on each line, and not SQL (Redis comes later).
// No engine has it yet, so each test gives it to a real dialect for its own duration: a made-up value, not a fake engine.
// A reader that finds something in the same text with the trait off is asked first, or the test would prove nothing.
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { Dialect, Snippet } from "../ipc/contract";
import { DIALECT_LIST, DIALECTS, ENGINE_LIST, ENGINES, sqlOnlyRefusal } from "../engines";
import { clearTokenCache, getStream, tokenize } from "../editor/completion/lexer";
import { complete } from "../editor/completion/complete";
import { detectUse, statementBoundsAt, undeclaredParameters, unsetUserVariables } from "../editor/completion/sqlText";
import { firstStatementLine, statementTitle } from "../editor/completion/statementTitle";
import { keywordCaseEdit } from "../editor/completion";
import { semanticSpans } from "../editor/completion/scanner";
import { computeCommentEdits, statementCommentScope, type CommentMode } from "../editor/smartComment";
import { commentEnter } from "../editor/commentEnter";
import { runnableKind } from "../editor/runnable";
import { runScopeRange } from "../editor/runScope";
import { findInsertMatchingHighlight, findSyntaxPairHighlight } from "../editor/syntaxPairs";
import { snippetsFor } from "../snippets/snippetStore";
import { engineToolRefusal } from "../app/toolRefusal";

vi.mock("../editor/monaco", async () => ({ monaco: (await import("../editor/__tests__/fakeMonaco")).fake.monaco }));
vi.mock("../editor/editors", () => ({ onEditorCreated: () => () => {}, onModelDisposed: () => () => {}, tabIdOfModel: () => undefined }));
vi.mock("../ipc/client", () => ({ rpc: vi.fn(async () => []), onNotify: () => () => {}, shell: {}, RpcError: class extends Error {} }));

/** The trait for `d` until the test ends. */
function asCommands(d: Dialect) {
  DIALECTS[d].commandLines = true;
  clearTokenCache(); // the streams read as SQL
}
const reset = () => {
  for (const d of DIALECT_LIST) DIALECTS[d].commandLines = false;
  clearTokenCache();
};
beforeEach(reset);
afterEach(reset);

const SQL = "select a, 'x' from t where b = 1;\nselect 2;";
const INSERT = "INSERT INTO t (a, b) VALUES (1, 2)";
const MODES: CommentMode[] = ["toggle", "add", "remove", "block", "statement", "strip", "section", "docHeader", "convert"];

it("no dialect of today has the trait, so nothing is refused", () => {
  expect(DIALECT_LIST.filter((d) => DIALECTS[d].commandLines)).toEqual([]);
  for (const d of DIALECT_LIST) expect(sqlOnlyRefusal("Format", d)).toBeUndefined();
  for (const e of ENGINE_LIST) expect(engineToolRefusal({}, undefined, e, "erd")).toBeUndefined();
});

describe.each(DIALECT_LIST)("%s as a dialect of commands", (d) => {
  it("the SQL lexer finds no tokens, also as a long text is typed in", () => {
    expect(tokenize(SQL, d).length).toBeGreaterThan(0);
    asCommands(d);
    expect(tokenize(`${SQL} -- c`, d)).toEqual([]);
    const long = `${SQL}\n`.repeat(200);
    for (const text of [long, `${long}s`, `${long}se 'x`, long.slice(9)]) expect(getStream(text, d)).toMatchObject({ code: [], comments: [] });
  });

  it("tier-1 completion lists nothing, at the start of a line or in it", () => {
    expect(complete({ text: "", offset: 0, dialect: d, schema: null }).items.length).toBeGreaterThan(0);
    asCommands(d);
    for (const [text, offset] of [["", 0], ["sel", 3], [SQL, 7]] as const) expect(complete({ text, offset, dialect: d, schema: null }).items, text).toEqual([]);
  });

  it("Run sends every text that is not blank, comments of SQL too: the sidecar says what it holds", () => {
    expect(runnableKind("-- x", d)).toBe("commentsOnly");
    asCommands(d);
    for (const cache of [true, false]) {
      for (const text of [SQL, "-- x", ";", "/", "GO", "/* x */", "-- x\n".repeat(3000)]) expect(runnableKind(text, d, { cache }), text.slice(0, 9)).toBe("code");
      for (const text of ["", " \n\t"]) expect(runnableKind(text, d, { cache })).toBe("blank");
    }
    expect(runScopeRange(SQL, null, 3, "auto", d)).toEqual({ start: 0, end: SQL.length });
    expect(runScopeRange(SQL, { start: 2, end: 6 }, 3, "auto", d)).toEqual({ start: 2, end: 6 });
  });

  it("no statement is guessed at the cursor: Run statement has nothing to send, never another text", () => {
    expect(statementBoundsAt(SQL, 3, d)).toMatchObject({ start: 0 });
    asCommands(d);
    for (const at of [0, 3, 33, SQL.length]) expect(statementBoundsAt(SQL, at, d)).toEqual({ start: at, end: at });
    expect(runScopeRange(SQL, null, 3, "statement", d)).toBeNull();
  });

  it("no comment command writes SQL's comment signs into a command: each says why", () => {
    expect(computeCommentEdits(SQL, [{ start: 0, end: 5 }], d, "add").edits.length).toBeGreaterThan(0);
    const before = statementCommentScope(SQL, 3, d);
    expect(commentEnter("/* x", 4, 4, d)).toBeDefined();
    asCommands(d);
    for (const mode of MODES) {
      const r = computeCommentEdits(`-- x\n${SQL}`, [{ start: 0, end: 9 }], d, mode);
      expect(r, mode).toEqual({ edits: [], notice: `Comment works on SQL only, and ${DIALECTS[d].label} is not SQL.` });
    }
    expect(before).not.toBeNull();
    expect(statementCommentScope(SQL, 3, d)).toBeNull();
    expect(statementCommentScope(`-- x\n${SQL}`, 1, d)).toBeNull();
    expect(commentEnter("/* x", 4, 4, d)).toBeUndefined();
  });

  it("no pair marks, no keyword case, no semantic colours, no title of a statement", () => {
    // CQL has no CASE … END.
    const caseEnd = d === "cql" ? "BEGIN BATCH INSERT INTO t (a) VALUES (1); APPLY BATCH" : "SELECT CASE WHEN a = 1 THEN 2 END FROM t";
    const marks = () => [findInsertMatchingHighlight(INSERT, INSERT.indexOf("a,") + 1, d), findSyntaxPairHighlight(caseEnd, caseEnd.indexOf(d === "cql" ? "BEGIN" : "CASE") + 1, d)];
    const sql = marks();
    expect(sql[0]).toBeTruthy();
    if (d !== "cql") expect(sql[1]).toBeTruthy();
    expect(keywordCaseEdit("select ", d, 6, "upper")).not.toBeNull();
    const spans = () => semanticSpans("WITH c AS (SELECT 1) SELECT * FROM c", d, 0, 36, null);
    expect(spans().length).toBeGreaterThan(0);
    expect(statementTitle(SQL, d)).toBeTruthy();
    expect(firstStatementLine(SQL, d)).toContain("select a");
    asCommands(d);
    for (const m of marks()) expect(m ?? []).toEqual([]);
    expect(keywordCaseEdit("select ", d, 6, "upper")).toBeNull();
    expect(spans()).toEqual([]);
    expect(statementTitle(SQL, d)).toBeUndefined();
    expect(firstStatementLine(SQL, d)).toBe("");
  });

  it("nothing in a command is taken for a parameter to ask for, a variable or a USE, which would hold Run back", () => {
    const text = "select a from t where b = @v or b = $1 or b = :id or b = ? or b = {n:Int32};\nUSE other;";
    const found = () => [...undeclaredParameters(text, d), ...unsetUserVariables(text, d), detectUse(text, d) ?? []].flat();
    // Each dialect has one of these.
    expect(found().length).toBeGreaterThan(0);
    asCommands(d);
    expect(found()).toEqual([]);
  });

  it("the built-in snippets for every dialect stay out; the user's own stay", () => {
    const s = (over: Partial<Snippet>): Snippet => ({ id: "i", title: "t", prefix: "p", body: "b", dialect: null, tags: [], updatedAt: 0, builtIn: false, ...over });
    const list = [s({ id: "shared", builtIn: true }), s({ id: "mine" }), s({ id: "own", dialect: d })];
    // CQL has none of the shared ones already.
    expect(snippetsFor(list, d).map((x) => x.id)).toEqual(d === "cql" ? ["mine", "own"] : ["shared", "mine", "own"]);
    asCommands(d);
    expect(snippetsFor(list, d).map((x) => x.id)).toEqual(["mine", "own"]);
  });

  it("the ER diagram is refused with the engine's name", () => {
    asCommands(d);
    for (const e of ENGINE_LIST.filter((x) => ENGINES[x].dialect === d)) {
      expect(engineToolRefusal({}, undefined, e, "erd")).toBe(`${ENGINES[e].shortLabel} has no tables for an ER diagram`);
    }
  });
});
