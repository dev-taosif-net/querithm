// Enter in block comments (OPEN-ITEMS 2026-12-21): decided from the tokens, for every dialect. `|` is the cursor, `[ ]` a selection.
import { describe, expect, it, vi } from "vitest";
import type { monaco } from "../monaco";
import type { Dialect } from "../../ipc/contract";
import { DIALECT_LIST, DIALECTS } from "../../engines";
import { addCommentMenu } from "../commentMenu";
import { addCommentEnter, commentEnter, LINE_KEY, runCommentEnter } from "../commentEnter";
import { nestsBlockComments } from "../completion/lexer";
import { FakeEditor, FakeModel, FakeRange } from "./fakeMonaco";

/** The text after Enter with the cursor in it; undefined where Monaco types its own line break. */
function enter(marked: string, dialect: Dialect): string | undefined {
  const at = marked.indexOf("|"), from = at < 0 ? marked.indexOf("<<") : at, to = at < 0 ? marked.indexOf(">>") - 2 : at;
  const text = at < 0 ? marked.replace("<<", "").replace(">>", "") : marked.replace("|", "");
  const l = commentEnter(text, from, to, dialect, text.includes("\r\n") ? "\r\n" : "\n");
  if (!l) return undefined;
  const out = text.slice(0, l.start) + l.text + text.slice(l.end);
  return `${out.slice(0, l.start + l.caret)}|${out.slice(l.start + l.caret)}`;
}

describe.each(DIALECT_LIST)("%s: Enter in a block comment", (d) => {
  it.each([
    ["/*| */", "/*\n * |\n */"], ["/*|*/", "/*\n * |\n */"], ["/**| */ ", "/**\n * |\n */ "], ["select 1;\n  /*| */\nselect 2;", "select 1;\n  /*\n   * |\n   */\nselect 2;"],
    ["/* note| */ select 1;", "/* note\n * | */ select 1;"], ["/** note|", "/** note\n * |"], ["/* one| two */", "/* one\n * | two */"],
    ["/*\n * first|\n */", "/*\n * first\n * |\n */"], ["/*\n * a\n * b|\n */", "/*\n * a\n * b\n * |\n */"], ["  /*\n   *|\n   */", "  /*\n   *\n   * |\n   */"],
    ["/*\r\n * a|\r\n */", "/*\r\n * a\r\n * |\r\n */"], ["/*\n * a<< b>> c\n */", "/*\n * a\n * | c\n */"],
    // A comment that opens behind code, and ` * ` lines below a line of another form.
    ["SELECT 1; /* note\n * more|\n */", "SELECT 1; /* note\n * more\n * |\n */"], ["/*\n *\ttext\n * a|\n */", "/*\n *\ttext\n * a\n * |\n */"],
    ["/*\n ** bullet\n * a|\n */", "/*\n ** bullet\n * a\n * |\n */"], ["/*\n * a\n\n * b|\n */", "/*\n * a\n\n * b\n * |\n */"],
    // Behind the comment's last line the indent is the one of its first.
    ["/*\n * a\n */|\nselect 1;", "/*\n * a\n */\n|\nselect 1;"], ["  /*\n   * a\n   */ |", "  /*\n   * a\n   */ \n  |"], ["select 1; /*\n */|x", "select 1; /*\n */\n|x"],
  ])("goes on with its lines: %j", (before, after) => expect(enter(before, d)).toBe(after));

  it.each([
    // The two wrong guesses, and the first regression: a string over lines, a product, SELECT's `*`.
    "select 'a\n/* b|\nc' from t;", "select 'a\n/*| */' from t;", "SELECT a\n * b\n * c|\nFROM t;", "SELECT a,\n * FROM t|", "SELECT a,\n *|", "/* note */ SELECT a,\n * FROM t|", "/*\n * text */\n * FROM t|",
    "-- /* x|", "select 1; /* note|", "/* a */|", "/*\n text|\n */", "/*\n ** bullet|\n */", "/|* a */", "/*\n | * a\n */", "/*\n * a\n *|/",
    // A lone `*/` closes no comment, and one under a `/*` of the same indent keeps it.
    "select 1\n */|", "/* a\n*/|", " /* a\n */|", "/*\n * a\n */ select 1;|", "/* <<a */ select>> 1;",
  ])("leaves the line break to Monaco: %j", (text) => expect(enter(text, d)).toBeUndefined());
});

it.each([["oracle", "/*+| */"], ["mySql", "/*!50001| */"], ["mySql", "/*M! a|\n*/"], ["mySql", "/*T![x] a|\n*/"], ["pg", "/*+ SeqScan(a)|\n*/"]] as const)("%s: a comment that is code gets no ` * `: %j", (d, text) =>
  expect(enter(text, d)).toBeUndefined());

// A `/*` on a line of the client's opens nothing below it (review 2026-12-26).
it.each([["sqlite", ".print /* it"], ["duckDb", ".print /* it"], ["mySql", "\\! ls /*"], ["pg", "\\i dir/*"], ["cockroachDb", "\\echo /* x"], ["oracle", "prompt /* x"]] as const)("%s: a product below %j gets no ` * `", (d, line) =>
  expect(enter(`${line}\nselect a\n * b| from t;`, d)).toBeUndefined());

it.each(DIALECT_LIST)("%s: a comment in a comment ends where the engine ends it", (d) =>
  expect(enter("/* a /* b */\n * c|\n */", d)).toBe(nestsBlockComments(d) ? "/* a /* b */\n * c\n * |\n */" : undefined));

describe("the action on Enter", () => {
  /** An editor on `text` whose edits change it, with cursors at the `|`. */
  function open(marked: string, d: Dialect = "pg") {
    const parts = marked.split("|"), text = parts.join(""), ed = new FakeEditor(null, {});
    const model = new FakeModel(text, DIALECTS[d].language, { toString: () => "m" });
    ed.model = model;
    const at = parts.slice(0, -1).map((_, i) => model.getPositionAt(parts.slice(0, i + 1).join("").length));
    let cursors = at.map((p) => new FakeRange(p.lineNumber, p.column, p.lineNumber, p.column));
    Object.assign(ed, {
      getSelections: () => cursors, revealPosition: vi.fn(),
      setSelections: (s: { positionLineNumber: number; positionColumn: number }[]) => { cursors = s.map((x) => new FakeRange(x.positionLineNumber, x.positionColumn, x.positionLineNumber, x.positionColumn)); },
      executeEdits: (_: string, edits: { range: FakeRange; text: string }[]) => {
        const spans = edits.map((e) => ({ from: model.getOffsetAt({ lineNumber: e.range.startLineNumber, column: e.range.startColumn }), to: model.getOffsetAt({ lineNumber: e.range.endLineNumber, column: e.range.endColumn }), text: e.text }));
        for (const e of spans.sort((a, b) => b.from - a.from)) model.text = model.text.slice(0, e.from) + e.text + model.text.slice(e.to);
      },
    });
    const shown = () => cursors.map((c) => model.getOffsetAt({ lineNumber: c.startLineNumber, column: c.startColumn })).sort((a, b) => b - a).reduce((t, o) => `${t.slice(0, o)}|${t.slice(o)}`, model.text);
    return { ed, press: () => runCommentEnter(ed as unknown as monaco.editor.IStandaloneCodeEditor), shown };
  }

  it("types the next line, at every cursor, as one step of undo", () => {
    const { ed, press, shown } = open("/*\n * a|\n * b|\n */ select 1;");
    press();
    expect(shown()).toBe("/*\n * a\n * |\n * b\n * |\n */ select 1;");
    expect(ed.undoStops).toBe(2);
    expect(ed.triggered).toEqual([]);
  });

  it("types a plain line break where one cursor stands in code", () => {
    const { ed, press, shown } = open("/*\n * a|\n */\nselect 2\n * b|;");
    press();
    expect(ed.triggered).toEqual(["keyboard:type"]);
    expect(ed.triggerArgs).toEqual([{ text: "\n" }]);
    expect(shown()).toBe("/*\n * a|\n */\nselect 2\n * b|;");
  });

  it.each(["/*| | */", "/*| |*/"])("types a plain line break for two cursors in one empty comment, which both would open: %j", (text) => {
    const { ed, press, shown } = open(text);
    press();
    expect(ed.triggered).toEqual(["keyboard:type"]);
    expect(shown()).toBe(text);
  });

  it("is bound only behind a line's leading * or /*, and never over an open suggest list", () => {
    const { ed } = open("  /* a\n * b\nselect 1 * 2\n\n*");
    addCommentEnter(ed as unknown as monaco.editor.IStandaloneCodeEditor, 3);
    const action = ed.actions.find((a) => a.id === "querithm.commentEnter") as unknown as { keybindings: number[]; keybindingContext: string; precondition: string };
    expect(action).toMatchObject({ keybindings: [3], precondition: "!editorReadonly", keybindingContext: `${LINE_KEY} && editorTextFocus && !suggestWidgetVisible && !renameInputVisible` });
    const bound = (lineNumber: number, column: number) => {
      ed.position = { lineNumber, column };
      for (const cb of ed.cursorPositionCbs) cb({});
      return ed.keys.get(LINE_KEY);
    };
    expect([bound(1, 7), bound(1, 3), bound(2, 4), bound(2, 2), bound(3, 13), bound(4, 1), bound(5, 2)]).toEqual([true, false, true, false, false, false, true]);
    ed.setModel(null);
    expect(ed.keys.get(LINE_KEY)).toBe(false);
  });

  // Monaco keeps an action's command and key when its editor is closed, and with them the editor.
  it("lets go of the key when the editor is closed, and so do the comment commands", () => {
    const { ed } = open("/* a"), gone: string[] = [];
    ed.addAction = (a) => ({ dispose: () => void gone.push(a.id) });
    addCommentEnter(ed as unknown as monaco.editor.IStandaloneCodeEditor, 3);
    addCommentMenu(ed as unknown as monaco.editor.IStandaloneCodeEditor);
    expect(gone).toEqual([]);
    ed.dispose();
    expect(gone).toHaveLength(10);
    expect(gone[0]).toBe("querithm.commentEnter");
  });
});
