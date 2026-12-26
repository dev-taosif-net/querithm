import { beforeEach, describe, expect, it, vi } from "vitest";
import { FakeEditor, FakeModel, FakeRange } from "./fakeMonaco";
import { useTabs } from "../../store/tabs";
import { useProfiles } from "../../store/profiles";

const h = vi.hoisted(() => ({ editor: undefined as unknown, model: undefined as unknown }));
vi.mock("../monaco", async () => ({ monaco: (await import("./fakeMonaco")).fake.monaco }));
vi.mock("../editors", () => ({ editorForTab: () => h.editor, getModel: () => h.model, focusedEditor: () => undefined }));
const refresh = vi.hoisted(() => vi.fn());
vi.mock("../selectionScope", () => ({ refreshSelectionScope: refresh }));

import { clearRunScope, markedRange, runScopeRange, scopeClasses, showCommentScope, showRunScope } from "../runScope";
import { applyTextEdits, computeCommentEdits } from "../smartComment";
import { dialectOf, ENGINE_LIST, ENGINES, languageOf } from "../../engines";
import type { Engine } from "../../ipc/contract";

const SCRIPT = "SELECT 1;\n\nDELETE FROM t\nWHERE id < 5;\n";

describe("runScopeRange: what a Run control executes", () => {
  it("a selection wins in either mode (as runQuery)", () => {
    for (const mode of ["auto", "statement"] as const) expect(runScopeRange(SCRIPT, { start: 0, end: 6 }, 0, mode, "tsql")).toEqual({ start: 0, end: 6 });
  });

  it("auto without a selection is the whole script, the DELETE included", () => {
    expect(runScopeRange(SCRIPT, null, 0, "auto", "tsql")).toEqual({ start: 0, end: SCRIPT.length });
  });

  it.each(["tsql", "pg"] as const)("statement mode is the statement at the cursor from the %s tokens", (dialect) => {
    const r = runScopeRange(SCRIPT, null, SCRIPT.indexOf("FROM"), "statement", dialect)!;
    expect(SCRIPT.slice(r.start, r.end)).toContain("DELETE FROM t");
    expect(SCRIPT.slice(r.start, r.end)).not.toContain("SELECT 1");
  });

  it("a quote or comment marker inside a string does not split the statement", () => {
    const text = "SELECT ';--' AS x;\nSELECT 2;";
    const r = runScopeRange(text, null, 3, "statement", "tsql")!;
    expect(text.slice(r.start, r.end)).toContain("';--' AS x");
    expect(text.slice(r.start, r.end)).not.toContain("SELECT 2");
  });

  it("nothing to run is null (empty or blank script)", () => {
    expect(runScopeRange("", null, 0, "auto", "tsql")).toBeNull();
    expect(runScopeRange("  \n ", null, 1, "statement", "pg")).toBeNull();
  });

  // S0 of the two-row top bar plan: Run sends nothing for comments or blank space, so its mark shows nothing either.
  it.each(ENGINE_LIST)("%s: a selection or script of comments only, or of blank space, is not marked", (engine) => {
    const d = dialectOf(engine);
    const text = "-- SELECT 1;\n/* SELECT 2; */\n\n  \nSELECT 3;";
    const gap = text.indexOf("\n\n");
    expect(runScopeRange(text, { start: 0, end: gap }, 0, "auto", d)).toBeNull();
    expect(runScopeRange(text, { start: gap, end: gap + 4 }, 0, "auto", d)).toBeNull();
    expect(runScopeRange(text, { start: 0, end: text.length }, 0, "statement", d)).toEqual({ start: 0, end: text.length });
    expect(runScopeRange("-- a\n/* b */", null, 0, "auto", d)).toBeNull();
    expect(runScopeRange("-- a\n/* b */", null, 2, "statement", d)).toBeNull();
    expect(runScopeRange(text, null, 0, "auto", d)).toEqual({ start: 0, end: text.length });
  });
});

describe("markedRange and scopeClasses", () => {
  it("a statement or script loses the blank space around it; a selection keeps all of it", () => {
    const text = "\n  SELECT 1;\t\n";
    expect(markedRange(text, { start: 0, end: text.length }, false)).toEqual({ start: 3, end: 12 });
    expect(markedRange(text, { start: 0, end: text.length }, true)).toEqual({ start: 0, end: text.length });
  });

  it("only blank space marks nothing (an empty range)", () => {
    const r = markedRange("  \n\t", { start: 0, end: 4 }, false);
    expect(r.end - r.start).toBe(0);
  });

  it("whitespace inside a string or comment is kept: only the ends are trimmed", () => {
    const text = " SELECT '  x  ' -- end \n";
    const r = markedRange(text, { start: 0, end: text.length }, false);
    expect(text.slice(r.start, r.end)).toBe("SELECT '  x  ' -- end");
  });

  it("the fill and the bar share one color: the accent, or the environment color on prod", () => {
    expect(scopeClasses(false)).toEqual({ className: "q-run-scope", linesDecorationsClassName: "q-run-scope-bar" });
    expect(scopeClasses(true)).toEqual({ className: "q-run-scope-prod", linesDecorationsClassName: "q-run-scope-bar q-run-scope-bar-prod" });
  });
});

describe("showRunScope / clearRunScope", () => {
  let ed: FakeEditor;
  let model: FakeModel;
  beforeEach(() => {
    model = new FakeModel(SCRIPT, "tsql", { toString: () => "m" });
    ed = new FakeEditor(null, {});
    ed.model = model;
    h.editor = ed;
    h.model = model;
    useProfiles.setState({ profiles: [{ id: "p", name: "crm", engine: "mssql", environment: "dev" } as never], groups: [] });
    useTabs.setState({ tabs: { t1: { id: "t1", profileId: "p" } as never }, order: ["t1"], activeId: "t1" });
    clearRunScope();
  });
  type Deco = { range: FakeRange; options: { className?: string; linesDecorationsClassName?: string; isWholeLine: boolean } };
  const decorations = () => (ed.createDecorationsCollection.mock.calls.at(-1) as unknown as [Deco[]])[0];
  const at = (d: Deco) => [d.range.startLineNumber, d.range.startColumn, d.range.endLineNumber, d.range.endColumn];
  const markedText = (d: Deco) => model.getValueInRange(d.range);
  /** The lines the gutter bar is on (the second decoration). */
  const barLines = () => { const b = decorations()[1]; return [b.range.startLineNumber, b.range.endLineNumber]; };

  // One look in every case (owner report 2026-12-20): the text itself with a gutter bar, never a full-width band.
  it("marks the whole script as its text, from its first to its last character, not as full-width lines", () => {
    showRunScope("t1", "auto");
    const [d, bar] = decorations();
    expect(at(d)).toEqual([1, 1, 4, 14]);
    expect(d.options).toEqual({ className: "q-run-scope", isWholeLine: false });
    expect(bar.options).toEqual({ linesDecorationsClassName: "q-run-scope-bar", isWholeLine: false });
    expect(barLines()).toEqual([1, 4]);
  });

  it("reads whether the selection is only comments as it shows, so Run's count says it before the press (two-row top bar S1)", () => {
    refresh.mockClear();
    showRunScope("t1", "auto");
    expect(refresh).toHaveBeenCalledWith("t1");
  });

  it("a comments-only selection is not marked: Run sends nothing for it (S0)", () => {
    model.text = "-- SELECT 1;\n-- SELECT 2;\nSELECT 3;";
    ed.selection = new FakeRange(1, 1, 2, 13);
    ed.createDecorationsCollection.mockClear();
    showRunScope("t1", "auto");
    expect(ed.createDecorationsCollection).not.toHaveBeenCalled();
    expect(ed.dom.hasAttribute("data-q-run-preview")).toBe(false);
  });

  it("marks a selection exactly, in the same look as a statement", () => {
    ed.selection = new FakeRange(3, 1, 3, 7);
    showRunScope("t1", "statement");
    const [d, bar] = decorations();
    expect(at(d)).toEqual([3, 1, 3, 7]);
    expect(d.options).toEqual({ className: "q-run-scope", isWholeLine: false });
    expect(bar.options).toEqual({ linesDecorationsClassName: "q-run-scope-bar", isWholeLine: false });
    expect(barLines()).toEqual([3, 3]);
  });

  it("a selection keeps the blank space it holds: what is selected is what runs", () => {
    ed.selection = new FakeRange(1, 1, 3, 1);
    showRunScope("t1", "auto");
    expect(markedText(decorations()[0])).toBe("SELECT 1;\n\n");
  });

  it("a selection that ends at the start of a line gets no bar on that line: none of it runs", () => {
    ed.selection = new FakeRange(1, 1, 3, 1);
    showRunScope("t1", "auto");
    expect(barLines()).toEqual([1, 2]);
    // One that ends inside the line keeps the bar there.
    ed.selection = new FakeRange(1, 1, 3, 2);
    showRunScope("t1", "auto");
    expect(barLines()).toEqual([1, 3]);
    // So does a one-line selection that starts at column 1.
    ed.selection = new FakeRange(3, 1, 3, 7);
    showRunScope("t1", "auto");
    expect(barLines()).toEqual([3, 3]);
  });

  it("the mark ends when the selection or cursor moves, the text changes or the model changes: it would show stale text", () => {
    for (const change of [() => ed.selectionCbs.forEach((cb) => cb({})), () => ed.contentCbs.forEach((cb) => cb({})), () => ed.modelCbs.forEach((cb) => cb())]) {
      showRunScope("t1", "auto");
      const collection = ed.createDecorationsCollection.mock.results.at(-1)!.value;
      expect(ed.dom.hasAttribute("data-q-run-preview")).toBe(true);
      change();
      expect(collection.clear).toHaveBeenCalled();
      expect(ed.dom.hasAttribute("data-q-run-preview")).toBe(false);
    }
    // Cleared marks stop listening.
    showRunScope("t1", "auto");
    expect(ed.liveListeners() + ed.disposeCbs.size).toBeGreaterThan(0);
    clearRunScope();
    expect(ed.liveListeners() + ed.disposeCbs.size).toBe(0);
  });

  it("the mark ends with its editor (a split group closed while it shows)", () => {
    showRunScope("t1", "auto");
    ed.dispose();
    expect(ed.dom.hasAttribute("data-q-run-preview")).toBe(false);
    expect(ed.liveListeners() + ed.disposeCbs.size).toBe(0);
  });

  it("a selection over several lines has a box on its blank lines too, as Monaco draws the selection", () => {
    ed.selection = new FakeRange(1, 1, 4, 3);
    showRunScope("t1", "auto");
    expect(decorations()[0].options).toEqual({ className: "q-run-scope", isWholeLine: false, showIfCollapsed: true });
    // The statement or script without one is marked as its text only.
    ed.selection = null;
    showRunScope("t1", "auto");
    expect(decorations()[0].options).toEqual({ className: "q-run-scope", isWholeLine: false });
  });

  it("the whole script is marked without the blank lines around it", () => {
    model.text = "\n\n  SELECT 1;\n\nSELECT 2;  \n\n";
    showRunScope("t1", "auto");
    expect(markedText(decorations()[0])).toBe("SELECT 1;\n\nSELECT 2;");
  });

  it.each(Object.keys(ENGINES) as Engine[])("%s: the statement at the cursor is marked as its text, the other statement left out", (engine) => {
    useProfiles.setState({ profiles: [{ id: "p", name: "crm", engine, environment: "dev" } as never] });
    model.text = "SELECT 1;\n\nDELETE FROM t\n  WHERE id < 5;\n";
    ed.position = { lineNumber: 3, column: 3 };
    showRunScope("t1", "statement");
    const [d] = decorations();
    const text = markedText(d);
    expect(text.startsWith("DELETE FROM t")).toBe(true);
    expect(text).toContain("WHERE id < 5");
    expect(text).not.toContain("SELECT 1");
    expect(text).toBe(text.trim());
    expect(d.options.isWholeLine).toBe(false);
  });

  it("uses the environment color on a prod connection, for the fill and the gutter bar, in either case", () => {
    useProfiles.setState({ profiles: [{ id: "p", name: "crm", engine: "mssql", environment: "prod" } as never] });
    showRunScope("t1", "auto");
    expect(decorations().map((d) => d.options)).toEqual([{ className: "q-run-scope-prod", isWholeLine: false }, { linesDecorationsClassName: "q-run-scope-bar q-run-scope-bar-prod", isWholeLine: false }]);
    ed.selection = new FakeRange(3, 1, 3, 7);
    showRunScope("t1", "auto");
    expect(decorations().map((d) => d.options)).toEqual([{ className: "q-run-scope-prod", isWholeLine: false }, { linesDecorationsClassName: "q-run-scope-bar q-run-scope-bar-prod", isWholeLine: false }]);
  });

  it("while the mark shows, the editor is flagged so the selection and current line step aside; clearing unflags it", () => {
    showRunScope("t1", "auto");
    expect(ed.dom.hasAttribute("data-q-run-preview")).toBe(true);
    clearRunScope();
    expect(ed.dom.hasAttribute("data-q-run-preview")).toBe(false);
  });

  it("nothing to mark leaves the editor unflagged (a blank script)", () => {
    model.text = "  \n ";
    showRunScope("t1", "auto");
    expect(ed.createDecorationsCollection).not.toHaveBeenCalled();
    expect(ed.dom.hasAttribute("data-q-run-preview")).toBe(false);
  });

  it("a new preview in another editor unflags the first one", () => {
    showRunScope("t1", "auto");
    const first = ed;
    ed = new FakeEditor(null, {});
    ed.model = model;
    h.editor = ed;
    showRunScope("t1", "auto");
    expect(first.dom.hasAttribute("data-q-run-preview")).toBe(false);
    expect(ed.dom.hasAttribute("data-q-run-preview")).toBe(true);
  });

  it("Toggle current statement is previewed in the same look: its lines from their first column, no prod color", () => {
    useProfiles.setState({ profiles: [{ id: "p", name: "crm", engine: "mssql", environment: "prod" } as never] });
    model.text = "SELECT 1;\n\n  DELETE FROM t\n  WHERE id < 5;\n";
    ed.position = { lineNumber: 3, column: 5 };
    showCommentScope("t1");
    const [d, bar] = decorations();
    expect(at(d)).toEqual([3, 1, 4, 16]);
    expect(d.options).toEqual({ className: "q-run-scope", isWholeLine: false });
    expect(bar.options).toEqual({ linesDecorationsClassName: "q-run-scope-bar", isWholeLine: false });
    expect(barLines()).toEqual([3, 4]);
    expect(ed.dom.hasAttribute("data-q-run-preview")).toBe(true);
  });

  it.each(Object.keys(ENGINES) as Engine[])("%s: Toggle current statement previews the statement at the selection's start, the one the command comments", (engine) => {
    model.lang = languageOf(engine);
    model.text = "SELECT 1;\nSELECT 2;\n";
    ed.selection = new FakeRange(1, 3, 2, 5); // selected downwards: the cursor is in the second statement
    ed.position = { lineNumber: 2, column: 5 };
    showCommentScope("t1");
    expect(markedText(decorations()[0])).toBe("SELECT 1;");
    const at = (l: number, c: number) => model.getOffsetAt({ lineNumber: l, column: c });
    const { edits } = computeCommentEdits(model.text, [{ start: at(1, 3), end: at(2, 5) }], dialectOf(engine), "statement");
    expect(applyTextEdits(model.text, edits).split("\n")[1]).toBe("SELECT 2;");
    expect(edits.length).toBeGreaterThan(0);
  });

  it("clearing removes the marks; a new preview replaces the previous one", () => {
    showRunScope("t1", "auto");
    const first = ed.createDecorationsCollection.mock.results[0].value;
    showRunScope("t1", "statement");
    expect(first.clear).toHaveBeenCalledTimes(1);
    const second = ed.createDecorationsCollection.mock.results[1].value;
    clearRunScope();
    expect(second.clear).toHaveBeenCalledTimes(1);
  });

  it("does nothing when the tab has no editor, or its editor shows another model", () => {
    h.editor = undefined;
    showRunScope("t1", "auto");
    h.editor = ed;
    ed.model = new FakeModel("x", "tsql", { toString: () => "other" });
    showRunScope("t1", "auto");
    expect(ed.createDecorationsCollection).not.toHaveBeenCalled();
  });
});
