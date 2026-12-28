import { beforeEach, describe, expect, it, vi } from "vitest";
import { FakeEditor, FakeModel, FakeRange } from "./fakeMonaco";
import { IDX, PG_IDX } from "../completion/__tests__/fixture";
import { useProfiles } from "../../store/profiles";
import { useTabs } from "../../store/tabs";
import { buildSchemaIndex } from "../completion/schemaIndex";
import type { Dialect, SnapObject } from "../../ipc/contract";
import { DIALECTS } from "../../engines";

const state = vi.hoisted(() => ({ editor: undefined as unknown, focused: undefined as unknown, model: undefined as unknown, ctx: null as unknown, used: undefined as { database: string; schema: unknown } | undefined }));
const toast = vi.hoisted(() => vi.fn());
const ask = vi.hoisted(() => vi.fn());
const openDefinition = vi.hoisted(() => vi.fn());
const scriptObject = vi.hoisted(() => vi.fn());
const openDialog = vi.hoisted(() => vi.fn());
const columnChoices = vi.hoisted(() => vi.fn());

vi.mock("../editors", () => ({ editorForTab: () => state.editor, commandEditor: () => state.focused ?? state.editor, getModel: () => state.model }));
vi.mock("../providers", () => ({
  docContext: () => state.ctx,
  useSchemaAt: () => state.used,
  schemaAtOffset: (ctx: { schema: unknown }) => (state.used ? state.used.schema : ctx.schema),
}));
vi.mock("../../app/actions", () => ({ openDefinition, scriptObject }));
vi.mock("../../store/ui", () => ({ toast, ask, useUi: { getState: () => ({ openDialog }) } }));
// The real picker, but a test can make it find a table (`mockReturnValueOnce`).
vi.mock("../columnPicker", async (orig) => {
  const m = await orig<typeof import("../columnPicker")>();
  columnChoices.mockImplementation(m.columnChoices);
  return { ...m, columnChoices };
});

const { commentLines, duplicateLine, expandAllWildcardsInScript, expandWildcardAtCursor, goToDefinition, insertPrintForVariable, openRememberedJoins, pickColumnsIn, rememberJoinAtCursor } = await import("../editorActions");

function setup(text: string, cursor: number, lang: "tsql" | "pgsql", ctx: unknown) {
  const model = new FakeModel(text, lang, { toString: () => "u" });
  const ed = new FakeEditor(null, {});
  ed.position = model.getPositionAt(cursor);
  state.editor = ed; state.model = model; state.ctx = ctx;
  return { model, ed };
}

beforeEach(() => {
  vi.clearAllMocks();
  state.editor = state.focused = state.model = undefined; state.ctx = null; state.used = undefined;
});

describe("after a USE above the cursor (review 2026-12-03 H5)", () => {
  it("go to definition opens the object in the database the USE chose", async () => {
    const text = "USE Archive;\nexec dbo.usp_GetOrderDetails 1";
    setup(text, text.indexOf("usp_") + 2, "tsql", { dialect: "tsql", profileId: "p1", database: "SalesDB", schema: null });
    state.used = { database: "Archive", schema: IDX };
    await goToDefinition("t");
    expect(openDefinition).toHaveBeenCalledWith("p1", "Archive", expect.objectContaining({ name: "usp_GetOrderDetails" }), false);
  });

  it("the column picker reads that database's tables, and replaces a selected *", async () => {
    const text = "USE Archive;\nSELECT * FROM dbo.Orders";
    const { model, ed } = setup(text, text.indexOf("*") + 1, "tsql", { dialect: "tsql", profileId: "p1", database: "SalesDB", schema: null });
    state.used = { database: "Archive", schema: IDX };
    Object.assign(model, { getWordUntilPosition: () => ({ word: "", startColumn: ed.position!.column, endColumn: ed.position!.column }) });
    Object.assign(ed, { focus: () => {} });
    ed.model = model;
    ed.selection = new FakeRange(2, 8, 2, 9);
    ask.mockResolvedValueOnce(["OrderId"]);
    await pickColumnsIn(ed as never);
    expect(ask).toHaveBeenCalled();
    expect(ed.edits[0].edits[0]).toEqual({ range: { startLineNumber: 2, startColumn: 8, endLineNumber: 2, endColumn: 9 }, text: "OrderId" });
  });
});

describe("pickColumnsIn: where the picked columns go (review 2026-12-03)", () => {
  /**
   * `src` with `|` at the caret, in `dialect`. The table at the caret is the column picker's own business (tested in
   * columnPicker's tests): here it always finds one. Monaco's `getWordUntilPosition` is only read by the completion path.
   */
  function at(src: string, dialect: Dialect = "tsql") {
    const cursor = src.indexOf("|");
    const text = src.slice(0, cursor) + src.slice(cursor + 1);
    const { model, ed } = setup(text, cursor, "tsql", { dialect, profileId: "p1", database: "SalesDB", schema: IDX });
    Object.assign(model, {
      getWordUntilPosition: () => {
        let s = cursor;
        while (s > 0 && /\w/.test(text[s - 1])) s--;
        return { word: text.slice(s, cursor), startColumn: s + 1, endColumn: cursor + 1 };
      },
    });
    Object.assign(ed, { focus: () => {} });
    ed.model = model;
    columnChoices.mockReturnValueOnce([]);
    ask.mockResolvedValueOnce(["OrderId", "Total"]);
    return { ed, text };
  }
  /** The edit at 1-based `column` of line 1 inserting `text`. */
  const insert = (column: number, text: string) => ({ range: { startLineNumber: 1, startColumn: column, endLineNumber: 1, endColumn: column }, text });
  /** 1-based column just past `needle` in `text`. */
  const after = (text: string, needle: string) => text.indexOf(needle) + needle.length + 1;

  it("from the command palette the word at the caret stays: the columns follow it at the caret, after a space", async () => {
    const { ed } = at("SELECT * FROM dbo.Orders WHERE Ord|");
    await pickColumnsIn(ed as never);
    expect(ed.edits[0].edits[0]).toEqual(insert(35, " OrderId, Total"));
    expect(ed.position).toEqual({ lineNumber: 1, column: 50 });
  });

  it("from the command palette after a space, the columns go in as they are", async () => {
    const { ed } = at("SELECT * FROM dbo.Orders WHERE Ord |");
    await pickColumnsIn(ed as never);
    expect(ed.edits[0].edits[0]).toEqual(insert(36, "OrderId, Total"));
  });

  it("from the command palette with the caret inside a word (`Ord|ers`), the word stays whole and the caret follows the columns", async () => {
    const { ed } = at("SELECT * FROM dbo.Orders WHERE Ord|ers");
    await pickColumnsIn(ed as never);
    expect(ed.edits[0].edits[0]).toEqual(insert(38, " OrderId, Total"));
    expect(ed.position).toEqual({ lineNumber: 1, column: 38 + " OrderId, Total".length });
  });

  it("from the command palette right before a word (`SELECT |FROM`), a space keeps the columns apart from it", async () => {
    const { ed } = at("SELECT |FROM dbo.Orders");
    await pickColumnsIn(ed as never);
    expect(ed.edits[0].edits[0]).toEqual(insert(8, "OrderId, Total "));
    expect(ed.position).toEqual({ lineNumber: 1, column: 8 + "OrderId, Total".length });
  });

  it("a dotted name is one: the caret inside `dbo.|Orders` puts the columns after the whole name", async () => {
    const { ed, text } = at("SELECT dbo.|Orders FROM t");
    await pickColumnsIn(ed as never);
    expect(ed.edits[0].edits[0]).toEqual(insert(after(text, "dbo.Orders"), " OrderId, Total"));
  });

  it("inside a string the caret's place is kept: a word there is no name", async () => {
    const { ed } = at("SELECT * FROM dbo.Orders WHERE Note = 'Ord|ers'");
    await pickColumnsIn(ed as never);
    expect(ed.edits[0].edits[0]).toEqual(insert(43, "OrderId, Total"));
  });

  // Each engine's quoted names, read by its own lexer: never split, never joined.
  it.each([
    ["tsql", "SELECT [Ord|er Details] FROM t", "[Order Details]"],
    ["pg", 'SELECT "ord|er details" FROM t', '"order details"'],
    ["mySql", "SELECT `ord|er details` FROM t", "`order details`"],
    ["oracle", 'SELECT "Ord|er Details" FROM t', '"Order Details"'],
    ["sqlite", "SELECT [ord|er details] FROM t", "[order details]"],
    ["duckDb", 'SELECT "ord|er details" FROM t', '"order details"'],
  ] as const)("%s: the caret inside a quoted name puts the columns after it", async (dialect, src, name) => {
    const { ed, text } = at(src, dialect);
    await pickColumnsIn(ed as never);
    expect(ed.edits[0].edits[0]).toEqual(insert(after(text, name), " OrderId, Total"));
  });

  it.each([
    ["tsql", "SELECT [Name]| FROM t", 14, " OrderId, Total"],
    ["pg", 'SELECT "name"| FROM t', 14, " OrderId, Total"],
    ["mySql", "SELECT `name`| FROM t", 14, " OrderId, Total"],
    ["oracle", 'SELECT |"Name" FROM t', 8, "OrderId, Total "],
    ["sqlite", 'SELECT |"name" FROM t', 8, "OrderId, Total "],
    ["duckDb", 'SELECT |"name" FROM t', 8, "OrderId, Total "],
  ] as const)("%s: at a quoted name's end or start a space keeps the columns apart from it", async (dialect, src, column, inserted) => {
    const { ed } = at(src, dialect);
    await pickColumnsIn(ed as never);
    expect(ed.edits[0].edits[0]).toEqual(insert(column, inserted));
  });

  it.each([
    ["a keyword at the end", "SELECT|", 7, " OrderId, Total"],
    ["a variable", "SELECT @total| FROM t", 14, " OrderId, Total"],
    ["a comment (no name there)", "SELECT -- Ord|ers\n", 14, "OrderId, Total"],
    ["the start of the text, before a name", "|Orders", 1, "OrderId, Total "],
  ] as const)("tsql, the caret after or in %s", async (_, src, column, inserted) => {
    const { ed } = at(src);
    await pickColumnsIn(ed as never);
    expect(ed.edits[0].edits[0]).toEqual(insert(column, inserted));
  });

  it("an unclosed quoted name keeps the columns at the caret: its end is only where the lexer gave up", async () => {
    const { ed } = at('SELECT "ord|, "name" FROM t', "pg");
    await pickColumnsIn(ed as never);
    expect(ed.edits[0].edits[0]).toEqual(insert(12, "OrderId, Total"));
  });

  it("pg: inside a function's $$ body the name at the caret is read as code, not as part of one string", async () => {
    const { ed, text } = at("CREATE FUNCTION f() RETURNS int LANGUAGE sql AS $$ SELECT Ord|ers FROM t $$", "pg");
    await pickColumnsIn(ed as never);
    expect(ed.edits[0].edits[0]).toEqual(insert(after(text, "SELECT Orders"), " OrderId, Total"));
  });

  it("a read-only editor that takes no edit keeps the caret where it was", async () => {
    const { ed } = at("SELECT * FROM dbo.Orders WHERE Ord|ers");
    Object.assign(ed, { executeEdits: () => false });
    await pickColumnsIn(ed as never);
    expect(ed.position).toEqual({ lineNumber: 1, column: 35 });
  });

  it("on a later line, the columns and the caret go on the name's line", async () => {
    const { ed } = at("SELECT *\nFROM dbo.Orders\nWHERE Ord|ers");
    await pickColumnsIn(ed as never);
    expect(ed.edits[0].edits[0]).toEqual({ range: { startLineNumber: 3, startColumn: 13, endLineNumber: 3, endColumn: 13 }, text: " OrderId, Total" });
    expect(ed.position).toEqual({ lineNumber: 3, column: 13 + " OrderId, Total".length });
  });

  // The item ("Pick columns…", insert text "") has already replaced the word typed with its token-aware range when the
  // command runs: the text the picker reads has no word left at the caret.
  it("from the completion list the columns go where the item left the caret (the word typed is gone already)", async () => {
    const { ed } = at("SELECT * FROM dbo.Orders WHERE |");
    await pickColumnsIn(ed as never, { replaceWord: true });
    expect(ed.edits[0].edits[0]).toEqual(insert(32, "OrderId, Total"));
  });

  // OPEN-ITEMS 2026-12-08: Ctrl+Space at `SELECT |FROM` and "Pick columns…" gave `SELECT OrderId, TotalFROM` (Monaco's
  // regex word up to the caret was replaced and no space added). Every engine's lexer reads the word after the caret.
  it.each([
    ["tsql", "SELECT |FROM dbo.Orders", 8],
    ["pg", "SELECT |FROM orders", 8],
    ["mySql", "SELECT |`orders`.id FROM orders", 8],
    ["oracle", 'SELECT |"Name" FROM t', 8],
    ["sqlite", "SELECT |[name] FROM t", 8],
    ["duckDb", "SELECT |FROM t", 8],
    ["clickHouse", "SELECT |FROM t", 8],
    ["cockroachDb", "SELECT |FROM t", 8],
  ] as const)("%s: from the completion list right before a word, a space keeps the columns apart from it", async (dialect, src, column) => {
    const { ed } = at(src, dialect);
    await pickColumnsIn(ed as never, { replaceWord: true });
    expect(ed.edits[0].edits[0]).toEqual(insert(column, "OrderId, Total "));
    expect(ed.position).toEqual({ lineNumber: 1, column: column + "OrderId, Total".length });
  });

  // Palette nits from the same review: two tokens touching the caret get a space each, and a call's parentheses or a
  // dangling dot glued to the name stay with it.
  it.each([
    ["tsql", "SELECT [a]|[b] FROM t", 11, " OrderId, Total "],
    ["tsql", "SELECT 1|abc FROM t", 9, " OrderId, Total "],
    ["tsql", "SELECT COUNT|(*) FROM t", 16, " OrderId, Total"],
    ["pg", "SELECT count|(*) FROM t", 16, " OrderId, Total"],
    ["tsql", "SELECT dbo|. FROM t", 12, " OrderId, Total"],
    ["tsql", "SELECT 'abc'| FROM t", 13, " OrderId, Total"],
    ["tsql", "SELECT t.*| FROM t", 11, " OrderId, Total"],
    ["tsql", "SELECT COUNT(*)| FROM t", 16, " OrderId, Total"],
    ["pg", "SELECT a|\"b\" FROM t", 9, " OrderId, Total "],
  ] as const)("%s: %s", async (dialect, src, column, inserted) => {
    const { ed } = at(src, dialect);
    await pickColumnsIn(ed as never);
    expect(ed.edits[0].edits[0]).toEqual(insert(column, inserted));
  });

  it("a selection is replaced as it is, whatever word touches the caret", async () => {
    const { ed } = at("SELECT * FROM dbo.Orders WHERE Ord|ers");
    ed.selection = new FakeRange(1, 32, 1, 35);
    await pickColumnsIn(ed as never);
    expect(ed.edits[0].edits[0]).toEqual({ range: { startLineNumber: 1, startColumn: 32, endLineNumber: 1, endColumn: 35 }, text: "OrderId, Total" });
    expect(ed.position).toEqual({ lineNumber: 1, column: 32 + "OrderId, Total".length });
  });
});

describe("goToDefinition", () => {
  it("does nothing without an editor", async () => {
    await goToDefinition("t");
    expect(toast).not.toHaveBeenCalled();
  });

  it("asks to connect when the tab has no database (offline / disconnected)", async () => {
    setup("select 1", 3, "tsql", { dialect: "tsql", schema: null });
    await goToDefinition("t");
    expect(toast).toHaveBeenCalledWith("info", "Connect this tab to a database first.");
    expect(openDefinition).not.toHaveBeenCalled();
  });

  it("does nothing when the document has no context at all", async () => {
    setup("select 1", 3, "tsql", null);
    await goToDefinition("t");
    expect(toast).toHaveBeenCalledWith("info", "Connect this tab to a database first.");
  });

  it("T-SQL: opens a procedure's definition", async () => {
    const text = "exec dbo.usp_GetOrderDetails 1";
    setup(text, text.indexOf("usp_") + 2, "tsql", { dialect: "tsql", profileId: "p1", database: "SalesDB", schema: IDX });
    await goToDefinition("t");
    expect(openDefinition).toHaveBeenCalledWith("p1", "SalesDB", { schema: "dbo", name: "usp_GetOrderDetails", kind: "proc", objectId: 7 }, false);
  });

  it("T-SQL: another database's table or procedure opens there, not this database's of the same name (completion Phase 2 C6)", async () => {
    const schema = { ...IDX, otherDatabase: (db: string) => (db === "Archive" ? { ...IDX, database: "Archive" } : undefined) };
    for (const [text, name] of [["exec Archive.dbo.usp_GetOrderDetails 1", "usp_"], ["select * from Archive.dbo.Orders", "Ord"]]) {
      setup(text, text.indexOf(name) + 2, "tsql", { dialect: "tsql", profileId: "p1", database: "SalesDB", schema });
      await goToDefinition("t");
    }
    expect(openDefinition).toHaveBeenCalledWith("p1", "Archive", expect.objectContaining({ name: "usp_GetOrderDetails" }), false);
    expect(scriptObject).toHaveBeenCalledWith("p1", "Archive", expect.objectContaining({ name: "Orders" }), "create");
  });

  it("T-SQL: a table is scripted as CREATE rather than opened", async () => {
    const text = "select * from dbo.Orders";
    setup(text, text.indexOf("Orders") + 2, "tsql", { dialect: "tsql", profileId: "p1", database: "SalesDB", schema: IDX });
    await goToDefinition("t");
    expect(scriptObject).toHaveBeenCalledWith("p1", "SalesDB", { schema: "dbo", name: "Orders", kind: "table", objectId: 1 }, "create");
    expect(openDefinition).not.toHaveBeenCalled();
  });

  it("PostgreSQL: a function opens its definition, a table is scripted", async () => {
    const f = "select public.order_total(1)";
    setup(f, f.indexOf("order_total") + 2, "pgsql", { dialect: "pg", profileId: "p2", database: "shop", schema: PG_IDX });
    await goToDefinition("t");
    expect(openDefinition).toHaveBeenCalledWith("p2", "shop", { schema: "public", name: "order_total", kind: "func", objectId: 105 }, false);
    const t = "select * from public.orders";
    setup(t, t.indexOf("orders") + 2, "pgsql", { dialect: "pg", profileId: "p2", database: "shop", schema: PG_IDX });
    await goToDefinition("t");
    expect(scriptObject).toHaveBeenCalledWith("p2", "shop", expect.objectContaining({ name: "orders", kind: "table" }), "create");
  });

  it("a column resolves to its table (both engines)", async () => {
    const text = "select o.OrderId from dbo.Orders o";
    setup(text, text.indexOf("OrderId") + 2, "tsql", { dialect: "tsql", profileId: "p1", database: "SalesDB", schema: IDX });
    await goToDefinition("t");
    expect(scriptObject).toHaveBeenCalledWith("p1", "SalesDB", expect.objectContaining({ name: "Orders" }), "create");
    const pg = "select o.order_id from public.orders o";
    setup(pg, pg.indexOf("order_id") + 2, "pgsql", { dialect: "pg", profileId: "p2", database: "shop", schema: PG_IDX });
    await goToDefinition("t");
    expect(scriptObject).toHaveBeenLastCalledWith("p2", "shop", expect.objectContaining({ name: "orders" }), "create");
  });

  it("says so when nothing under the cursor is a database object", async () => {
    setup("select 1", 3, "tsql", { dialect: "tsql", profileId: "p1", database: "SalesDB", schema: IDX });
    await goToDefinition("t");
    expect(toast).toHaveBeenCalledWith("info", "No database object under the cursor.");
  });
});

describe("insertPrintForVariable", () => {
  beforeEach(() => {
    useTabs.setState({ tabs: { t: { id: "t", title: "q" } as never } });
  });

  it("does nothing without an editor", () => {
    insertPrintForVariable("t");
    expect(toast).not.toHaveBeenCalled();
  });

  it("inserts an indented PRINT below the line, tagged for removal", () => {
    const text = "begin\n    set @total = 1\nend";
    const { ed } = setup(text, text.indexOf("@total") + 2, "tsql", null);
    insertPrintForVariable("t");
    expect(ed.edits).toHaveLength(1);
    const e = ed.edits[0].edits[0];
    expect(e.text).toBe("    PRINT CONCAT(N'@total = ', CONVERT(nvarchar(max), @total)); -- querithm:trace\n");
    expect(e.range).toMatchObject({ startLineNumber: 3, startColumn: 1 });
    expect(toast).not.toHaveBeenCalled();
  });

  it("explains how to read the value when the tab is bound to a stored object", () => {
    useTabs.setState({ tabs: { t: { id: "t", title: "q", boundObject: { name: "p" } } as never } });
    setup("select @x", 8, "tsql", null);
    insertPrintForVariable("t");
    expect(toast).toHaveBeenCalledWith("info", expect.stringContaining("querithm:trace"));
  });

  it("PostgreSQL has no PRINT: a quoted name that starts with @ gets the hint, never T-SQL text", () => {
    const { ed } = setup('select "@x" from t', 9, "pgsql", null);
    insertPrintForVariable("t");
    expect(toast).toHaveBeenCalledWith("info", "Place the cursor on a @variable.");
    expect(ed.edits).toHaveLength(0);
  });

  it("asks for a @variable when the cursor is on something else (T-SQL and PostgreSQL)", () => {
    const { ed } = setup("select name from t", 9, "tsql", null);
    insertPrintForVariable("t");
    expect(toast).toHaveBeenCalledWith("info", "Place the cursor on a @variable.");
    expect(ed.edits).toHaveLength(0);
    const pg = setup("select name from t", 9, "pgsql", null);
    insertPrintForVariable("t");
    expect(toast).toHaveBeenCalledTimes(2);
    expect(pg.ed.edits).toHaveLength(0);
  });
});

describe("the commands for remembered joins", () => {
  const NONE = ["info", "A query reads one table here: there are no joins to remember."];

  it("say on Cassandra that its queries have no joins", async () => {
    const { model, ed } = setup("SELECT * FROM shop.orders", 8, "tsql", { dialect: "cql", profileId: "c", database: "shop", schema: null });
    ed.model = model;
    await rememberJoinAtCursor("t");
    expect(toast.mock.calls).toEqual([NONE]);
    useProfiles.setState({ profiles: [{ id: "c", engine: "cassandra" } as never, { id: "p", engine: "pg" } as never] });
    for (const database of ["shop", null]) { // a tab without a keyspace is connected too
      useTabs.setState({ tabs: { t: { id: "t", profileId: "c", database } as never } });
      openRememberedJoins("t");
    }
    expect(toast.mock.calls).toEqual([NONE, NONE, NONE]);
    expect(openDialog).not.toHaveBeenCalled();
  });

  it("open the list on another engine", () => {
    useProfiles.setState({ profiles: [{ id: "p", engine: "pg" } as never] });
    useTabs.setState({ tabs: { t: { id: "t", profileId: "p", database: "shop" } as never } });
    openRememberedJoins("t");
    expect(openDialog).toHaveBeenCalledWith({ kind: "userJoins", profileId: "p", database: "shop" });
    expect(toast).not.toHaveBeenCalled();
  });
});

it("a dialect of commands: every action that reads SQL says why and changes nothing (Phase D9: commandLines)", async () => {
  useProfiles.setState({ profiles: [{ id: "p", engine: "pg" } as never] });
  useTabs.setState({ tabs: { t: { id: "t", profileId: "p", database: "shop" } as never } });
  const { model, ed } = setup("SELECT * FROM orders", 7, "pgsql", { dialect: "pg", profileId: "p", database: "shop", schema: PG_IDX });
  ed.model = model;
  const edits = vi.spyOn(ed, "executeEdits");
  DIALECTS.pg.commandLines = true;
  try {
    await goToDefinition("t");
    insertPrintForVariable("t");
    await pickColumnsIn(ed as never);
    await rememberJoinAtCursor("t");
    openRememberedJoins("t");
    await expandWildcardAtCursor("t");
    await expandAllWildcardsInScript("t");
  } finally {
    DIALECTS.pg.commandLines = false;
  }
  const what = ["Go to definition", "Insert PRINT", "Pick columns", "Remember this join", "Remembered joins", "Expand '*'", "Expand '*'"];
  expect(toast.mock.calls).toEqual(what.map((w) => ["info", `${w} works on SQL only, and PostgreSQL is not SQL.`]));
  for (const f of [edits, openDialog, openDefinition, scriptObject, ask]) expect(f).not.toHaveBeenCalled();
});

describe("commentLines", () => {
  it("does nothing without an editor", () => expect(() => commentLines("t", "toggle")).not.toThrow());
  it("asks for a SQL cell on a notebook where none is open for editing", () => {
    useTabs.setState({ tabs: { n: { id: "n", notebook: true }, t: { id: "t" } } } as never);
    commentLines("t", "toggle");
    expect(toast).not.toHaveBeenCalled();
    commentLines("n", "toggle");
    expect(toast).toHaveBeenCalledWith("info", "Click a SQL cell first");
    useTabs.setState({ tabs: {} });
  });

  it.each(["tsql", "pgsql"] as const)("%s: refocuses the editor and applies token-aware comment edits", (lang) => {
    const { ed, model } = setup("select 1", 0, lang, null);
    ed.setModel(model);
    const focus = vi.fn();
    Object.assign(ed, { focus });
    commentLines("t", "toggle");
    commentLines("t", "add");
    commentLines("t", "block");
    commentLines("t", "statement");
    expect(focus).toHaveBeenCalledTimes(4);
    expect(ed.edits.map((e) => e.source)).toEqual([
      "querithm.comment.toggle",
      "querithm.comment.add",
      "querithm.comment.block",
      "querithm.comment.statement",
    ]);
    expect(ed.edits[0].edits[0].text).toBe("-- ");
  });

  it("prefers the focused editor over the tab editor so notebook cells comment in place", () => {
    const { ed: tabEd, model: tabModel } = setup("select 1", 0, "tsql", null);
    tabEd.setModel(tabModel);
    const cellEd = new FakeEditor(null, {});
    cellEd.setModel(new FakeModel("select 2", "tsql", { toString: () => "cell" }));
    const cellFocus = vi.fn();
    Object.assign(cellEd, { focus: cellFocus });
    state.focused = cellEd;
    commentLines("t", "toggle");
    expect(cellFocus).toHaveBeenCalledTimes(1);
    expect(cellEd.edits).toHaveLength(1);
    expect(tabEd.edits).toHaveLength(0);
  });

  it("does not edit a read-only editor", () => {
    const { ed, model } = setup("select 1", 0, "tsql", null);
    ed.setModel(model);
    ed.updateOptions({ readOnly: true });
    Object.assign(ed, { focus: vi.fn() });
    commentLines("t", "toggle");
    expect(ed.edits).toHaveLength(0);
  });
});

describe("duplicateLine", () => {
  it("does nothing without an editor", () => expect(() => duplicateLine("t")).not.toThrow());

  it("refocuses the active tab editor and triggers Monaco's copyLinesDownAction", () => {
    const { ed } = setup("select 1", 0, "tsql", null);
    const focus = vi.fn();
    Object.assign(ed, { focus });
    duplicateLine("t");
    expect(focus).toHaveBeenCalledTimes(1);
    expect(ed.triggered).toEqual(["querithm:editor.action.copyLinesDownAction"]);
  });

  it("prefers the focused editor over the tab editor (so notebook cells duplicate in place)", () => {
    const { ed: tabEd } = setup("select 1", 0, "tsql", null);
    const cellEd = new FakeEditor(null, {});
    const cellFocus = vi.fn();
    Object.assign(cellEd, { focus: cellFocus });
    state.focused = cellEd;
    duplicateLine("t");
    expect(cellFocus).toHaveBeenCalledTimes(1);
    expect(cellEd.triggered).toEqual(["querithm:editor.action.copyLinesDownAction"]);
    expect(tabEd.triggered).toEqual([]);
  });
});

describe("a schema sent by name (completion Phase 2 slice 7)", () => {
  /** IDX's tables without their columns; `load` fills them, or answers `error`. */
  function byName(error?: string) {
    const objects = IDX.objects.map((o) => ({ id: o.id, schema: o.schema, name: o.name, kind: o.kind, ...(o.columns ? { detailCount: o.columns.length } : {}) }));
    const idx = buildSchemaIndex({ profileId: "p1", database: "SalesDB", status: "fresh", namesOnly: true, objects, fks: [] }, "tsql", ["SalesDB"]);
    const load = vi.fn(async (wanted: readonly SnapObject[]) => { if (error === undefined) for (const o of wanted) o.columns = IDX.byId.get(o.id)!.columns; return error; });
    idx.details = { want: () => {}, error: () => undefined, load };
    return { idx, load };
  }
  const open = (text: string, cursor: number, schema: unknown) => {
    const { model, ed } = setup(text, cursor, "tsql", { dialect: "tsql", profileId: "p1", database: "SalesDB", schema });
    Object.assign(ed, { pushUndoStop: () => {} });
    ed.model = model;
    const edits = vi.spyOn(ed, "executeEdits");
    return { model, texts: () => edits.mock.calls.flatMap((c) => (c[1] as { text: string }[]).map((e) => e.text)) };
  };

  it("expands * once the columns are read", async () => {
    const text = "SELECT * FROM dbo.Customers";
    const { idx, load } = byName();
    const { texts } = open(text, 8, idx);
    await expandWildcardAtCursor("t");
    expect(load).toHaveBeenCalledTimes(1);
    expect(texts()).toEqual(["CustomerId, FullName, Email"]);
  });

  it("expands every * of the script, each with its own tables", async () => {
    const { idx } = byName();
    const { texts } = open("SELECT * FROM dbo.Customers;\nSELECT * FROM sales.Products;", 0, idx);
    await expandAllWildcardsInScript("t");
    expect(texts()).toEqual(["CustomerId, FullName, Email", "ProductId, Name, ListPrice"]);
  });

  it("says so when the columns cannot be read, and edits nothing", async () => {
    const { idx } = byName("the store is locked");
    const { texts } = open("SELECT * FROM dbo.Customers", 8, idx);
    await expandWildcardAtCursor("t");
    await expandAllWildcardsInScript("t");
    expect(texts()).toEqual([]);
    expect(toast.mock.calls).toEqual([["error", "The columns could not be read: the store is locked"], ["error", "The columns could not be read: the store is locked"]]);
  });

  it("a script typed in meanwhile is left alone", async () => {
    const { idx, load } = byName();
    const { model, texts } = open("SELECT * FROM dbo.Customers", 8, idx);
    const read = load.getMockImplementation()!;
    load.mockImplementation(async (o) => { const e = await read(o); (model as unknown as { text: string }).text = "x"; vi.spyOn(model, "getValue").mockReturnValue("SELECT 1"); return e; });
    await expandWildcardAtCursor("t");
    expect(texts()).toEqual([]);
  });
});
