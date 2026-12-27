// What F5 would run, as Run's corner count shows it (two-row top bar plan S1): one listener per editor, read at most once a
// frame, written to the store only when the value changes; "only comments" read lazily from the engine's tokens.
import { beforeEach, describe, expect, it, vi } from "vitest";
import { FakeEditor, FakeModel, FakeRange } from "./fakeMonaco";

const h = vi.hoisted(() => ({
  created: [] as ((e: unknown) => void)[],
  disposed: [] as ((key: string) => void)[],
  tabOf: new Map<unknown, string>(),
  editors: new Map<string, unknown>(),
  applying: false,
}));
vi.mock("../monaco", async () => ({ monaco: (await import("./fakeMonaco")).fake.monaco }));
vi.mock("../editors", () => ({
  onEditorCreated: (l: (e: unknown) => void) => {
    h.created.push(l);
    return () => h.created.splice(h.created.indexOf(l), 1);
  },
  onModelDisposed: (l: (key: string) => void) => {
    h.disposed.push(l);
    return () => h.disposed.splice(h.disposed.indexOf(l), 1);
  },
  tabIdOfModel: (m: unknown) => h.tabOf.get(m),
  editorForTab: (id: string) => h.editors.get(id),
}));
vi.mock("../commentMenu", async (orig) => ({ ...(await orig<typeof import("../commentMenu")>()), isApplyingCommentEdit: () => h.applying }));

import { installSelectionScope, NO_SELECTION, refreshSelectionScope, selectedLines, selectionScopeOf, useSelectionScope } from "../selectionScope";
import * as runnable from "../runnable";
import { ENGINE_LIST, languageOf } from "../../engines";
import { useSettings } from "../../store/settings";
import type { Engine } from "../../ipc/contract";

const SCRIPT = "SELECT 1;\n-- SELECT 2;\n-- SELECT 3;\nSELECT 4;";

/** One editor showing tab t1 (`lang` its model's language), its frames queued by hand. */
function setup(text = SCRIPT, lang = "sql") {
  const frames: (() => void)[] = [];
  const uninstall = installSelectionScope((f) => frames.push(f), () => {});
  const editor = new FakeEditor(null, {});
  const model = new FakeModel(text, lang, { toString: () => "inmemory://t1" });
  editor.setModel(model);
  h.tabOf.set(model, "t1");
  h.editors.set("t1", editor);
  for (const l of h.created) l(editor);
  const flush = () => frames.splice(0).forEach((f) => f());
  const select = (a: number, b: number, c: number, d: number) => {
    editor.selection = new FakeRange(a, b, c, d);
    editor.selectionCbs.forEach((cb) => cb({}));
  };
  const mouseUp = () => editor.mouseUpCbs.forEach((cb) => cb({}));
  return { editor, model, frames, flush, select, mouseUp, uninstall };
}
const value = () => selectionScopeOf("t1")(useSelectionScope.getState());
/** The window the editor is in: only its button-up listeners. */
function windowOf(editor: FakeEditor) {
  const ups = new Set<() => void>();
  const win = { addEventListener: (_: string, cb: () => void, capture: boolean) => capture && ups.add(cb), removeEventListener: (_: string, cb: () => void) => ups.delete(cb) };
  Object.assign(editor.dom, { ownerDocument: { defaultView: win } });
  return { ups, buttonUp: () => [...ups].forEach((cb) => cb()) };
}

beforeEach(() => {
  h.created.length = 0;
  h.disposed.length = 0;
  h.tabOf.clear();
  h.editors.clear();
  h.applying = false;
  useSelectionScope.setState({ byTab: {} });
  vi.restoreAllMocks();
});

describe("selectedLines", () => {
  it("counts the lines a selection covers; none for a caret; a selection ending at a line's start leaves that line out", () => {
    expect(selectedLines(null)).toBe(0);
    expect(selectedLines(new FakeRange(2, 3, 2, 3))).toBe(0);
    expect(selectedLines(new FakeRange(2, 1, 2, 4))).toBe(1);
    expect(selectedLines(new FakeRange(2, 1, 3, 4))).toBe(2);
    expect(selectedLines(new FakeRange(2, 1, 4, 1))).toBe(2); // Shift+Down twice
  });
});

describe("the selection listener", () => {
  it.each(ENGINE_LIST)("%s: a drag released outside the editor reads the kind too", (engine) => {
    const t = setup(SCRIPT, languageOf(engine));
    const { ups, buttonUp } = windowOf(t.editor);
    t.editor.mouseDownCbs.forEach((cb) => cb({}));
    t.select(2, 1, 3, 13);
    t.flush();
    expect(value()).toMatchObject({ lines: 2, commentsOnly: false });
    buttonUp(); // over the results panel: Monaco tells nothing
    t.flush();
    expect(value()).toMatchObject({ lines: 2, commentsOnly: true });
    // One read per press: a later release in the window (another panel's splitter) reads nothing.
    expect(ups.size).toBe(0);
    // Never two listeners, and none left behind the editor.
    t.editor.mouseDownCbs.forEach((cb) => cb({}));
    t.editor.mouseDownCbs.forEach((cb) => cb({}));
    expect(ups.size).toBe(1);
    t.editor.dispose();
    expect(ups.size).toBe(0);
    expect(t.editor.liveListeners()).toBe(0);
  });

  it("reads at most once a frame and writes only when the value changes", () => {
    const t = setup();
    const writes = vi.fn();
    const off = useSelectionScope.subscribe(writes);
    // Cursor moves without a selection: frames run, nothing is written.
    for (let i = 0; i < 5; i++) {
      t.editor.selection = new FakeRange(1, i + 1, 1, i + 1);
      t.editor.selectionCbs.forEach((cb) => cb({}));
    }
    expect(t.frames).toHaveLength(1); // five events, one frame
    t.flush();
    expect(writes).not.toHaveBeenCalled();
    expect(value()).toBe(NO_SELECTION);
    // A selection of two lines: one write; extending it within the same lines: none.
    t.select(2, 1, 3, 4);
    t.flush();
    expect(value()).toEqual({ lines: 2, commentsOnly: false, blank: false, uncomments: false });
    t.select(2, 1, 3, 6);
    t.flush();
    expect(writes).toHaveBeenCalledTimes(1);
    t.select(2, 1, 2, 3);
    t.flush();
    expect(value()).toEqual({ lines: 1, commentsOnly: false, blank: false, uncomments: false });
    expect(writes).toHaveBeenCalledTimes(2);
    off();
    t.uninstall();
  });

  it("whether the selection is only comments is read at mouse-up, not on each selection change", () => {
    const t = setup();
    const kind = vi.spyOn(runnable, "runnableKind");
    t.select(2, 1, 3, 13);
    t.flush();
    expect(kind).not.toHaveBeenCalled(); // a keyboard selection: the plain count
    expect(value()).toEqual({ lines: 2, commentsOnly: false, blank: false, uncomments: false });
    t.mouseUp();
    t.flush();
    expect(kind).toHaveBeenCalledTimes(1);
    expect(kind.mock.calls[0][2]).toEqual({ cache: false }); // never takes over the editor's cached stream
    expect(value()).toEqual({ lines: 2, commentsOnly: true, blank: false, uncomments: true });
    // The same selection and text again: read from what is known, not lexed again.
    t.select(2, 1, 3, 13);
    t.flush();
    expect(kind).toHaveBeenCalledTimes(1);
    expect(value()).toEqual({ lines: 2, commentsOnly: true, blank: false, uncomments: true });
    // A selection that takes in a real statement runs.
    t.select(2, 1, 4, 10);
    t.mouseUp();
    t.flush();
    expect(value()).toEqual({ lines: 3, commentsOnly: false, blank: false, uncomments: false });
  });

  it("a comment command keeps the selection and changes what it holds: the count turns to `--` (select, Ctrl+/)", () => {
    const t = setup("SELECT 1;\nSELECT 2;");
    t.select(1, 1, 2, 10);
    t.mouseUp();
    t.flush();
    expect(value()).toEqual({ lines: 2, commentsOnly: false, blank: false, uncomments: false });
    // runCommentInEditor applies the edit (the content listener sees it while applying), the selection stays.
    t.model.text = "-- SELECT 1;\n-- SELECT 2;";
    t.model.version++;
    h.applying = true;
    t.editor.contentCbs.forEach((cb) => cb({}));
    h.applying = false;
    t.select(1, 1, 2, 13);
    t.flush();
    expect(value()).toEqual({ lines: 2, commentsOnly: true, blank: false, uncomments: true });
    // Typing is not a comment command: the content listener schedules nothing.
    t.editor.contentCbs.forEach((cb) => cb({}));
    expect(t.frames).toHaveLength(0);
  });

  // Review round 1: Comment's face must say Uncomment only when Ctrl+/ would uncomment (smartComment's toggle rule).
  it("only comments to Run, yet Ctrl+/ would comment them again: `-- a` with GO, or `/* */` lines, never read as uncomment", () => {
    const t = setup("-- a\nGO\n/* b */\n/* c */\n-- d\n-- e", "sql");
    t.select(1, 1, 2, 3);
    t.mouseUp();
    t.flush();
    expect(value()).toEqual({ lines: 2, commentsOnly: true, blank: false, uncomments: false });
    t.select(3, 1, 4, 8);
    t.mouseUp();
    t.flush();
    expect(value()).toEqual({ lines: 2, commentsOnly: true, blank: false, uncomments: false });
    t.select(5, 1, 6, 5);
    t.mouseUp();
    t.flush();
    expect(value()).toEqual({ lines: 2, commentsOnly: true, blank: false, uncomments: true });
  });

  it("a change of the comment settings reads the selection again, once per change", () => {
    const { select, mouseUp, flush, uninstall, frames } = setup();
    select(2, 1, 3, 13);
    mouseUp();
    flush();
    expect(value().uncomments).toBe(true);
    useSettings.setState({ commentInlineBlock: !useSettings.getState().commentInlineBlock });
    expect(frames.length).toBe(1);
    flush();
    useSettings.setState({ maxRows: 123 }); // another setting: nothing to read
    expect(frames.length).toBe(0);
    uninstall();
    useSettings.setState({ commentInlineBlock: !useSettings.getState().commentInlineBlock });
    expect(frames.length).toBe(0);
  });

  it("a tab moved to another engine reads the same text with that engine's comment rules (MySQL `#`)", () => {
    const t = setup("# a\n# b", languageOf("mySql"));
    t.select(1, 1, 2, 4);
    t.mouseUp();
    t.flush();
    expect(value().commentsOnly).toBe(true);
    t.model.lang = languageOf("mssql"); // the connection changed: same text, same version
    t.editor.languageCbs.forEach((cb) => cb());
    t.flush();
    expect(value().commentsOnly).toBe(false); // the plain count until the next read
    refreshSelectionScope("t1");
    expect(value().commentsOnly).toBe(false); // `#` is code on SQL Server: F5 sends it
  });

  it("the uninstaller stops the listeners it put on live editors (no second set after a reinstall)", () => {
    const t = setup();
    t.uninstall();
    t.select(2, 1, 3, 4);
    expect(t.frames).toHaveLength(0);
  });

  it("with several cursors the face never claims Uncomment (Ctrl+/ toggles every selection, this reads the primary one)", () => {
    const t = setup();
    t.editor.selections = 2;
    t.select(2, 1, 3, 13);
    t.mouseUp();
    t.flush();
    expect(value()).toEqual({ lines: 2, commentsOnly: true, blank: false, uncomments: false });
  });

  it("a disposed editor (a closed split group) gives up its listeners", () => {
    const t = setup();
    t.editor.dispose();
    expect(t.editor.selectionCbs.size).toBe(0);
  });

  it("a selection of blank space reads as blank, not as comments: F5 sends nothing for it either", () => {
    const t = setup("SELECT 1;\n\n   \nSELECT 2;");
    t.select(2, 1, 3, 4);
    t.mouseUp();
    t.flush();
    expect(value()).toEqual({ lines: 2, commentsOnly: false, blank: true, uncomments: false });
  });

  it("refreshSelectionScope reads the kind at once (before Run), for the editor showing that tab only", () => {
    const t = setup();
    t.select(2, 1, 3, 13);
    t.flush();
    expect(value().commentsOnly).toBe(false);
    refreshSelectionScope("t1");
    expect(value()).toEqual({ lines: 2, commentsOnly: true, blank: false, uncomments: true });
    refreshSelectionScope("other"); // no editor: nothing happens
    expect(Object.keys(useSelectionScope.getState().byTab)).toEqual(["t1"]);
  });

  it("a closed tab's value goes with its model; a disposed editor's pending frame is cancelled", () => {
    const frames: (() => void)[] = [];
    const cancel = vi.fn();
    installSelectionScope((f) => frames.push(f), cancel);
    const editor = new FakeEditor(null, {});
    const model = new FakeModel(SCRIPT, "sql", { toString: () => "x" });
    editor.setModel(model);
    h.tabOf.set(model, "t1");
    for (const l of h.created) l(editor);
    editor.selection = new FakeRange(1, 1, 2, 3);
    editor.selectionCbs.forEach((cb) => cb({}));
    frames.splice(0).forEach((f) => f());
    expect(value().lines).toBe(2);
    h.disposed.forEach((l) => l("t1"));
    expect(useSelectionScope.getState().byTab).toEqual({});
    editor.selectionCbs.forEach((cb) => cb({}));
    editor.dispose();
    expect(cancel).toHaveBeenCalledTimes(1);
  });

  // Each engine's own comment rules decide (runnable.ts): `#` is a comment on MySQL / TiDB, code on SQL Server.
  it.each(ENGINE_LIST)("%s: a selection of `--` and `/* */` lines reads as only comments; one with a statement does not", (engine: Engine) => {
    const t = setup("-- a\n/* b */\nSELECT 1;", languageOf(engine));
    t.select(1, 1, 2, 8);
    t.mouseUp();
    t.flush();
    expect(value()).toEqual({ lines: 2, commentsOnly: true, blank: false, uncomments: false });
    t.select(1, 1, 3, 10);
    t.mouseUp();
    t.flush();
    expect(value()).toEqual({ lines: 3, commentsOnly: false, blank: false, uncomments: false });
  });
});
