// @vitest-environment jsdom
import { beforeEach, describe, expect, it, vi } from "vitest";
import { useSettings } from "../../store/settings";

const monacoState = vi.hoisted(() => ({ ready: true }));
vi.mock("../monaco", async () => {
  const { fake } = await import("./fakeMonaco");
  return { initMonaco: vi.fn(), monaco: fake.monaco, isMonacoReady: () => monacoState.ready, applyMonacoTheme: vi.fn() };
});

const { fake } = await import("./fakeMonaco");
const ed = await import("../editors");

const tid = (() => { let n = 0; return () => `tab${++n}`; })();

// First in the file: no editor exists yet.
describe("semantic coloring with no editor open", () => {
  it("refreshEditorOptions switches the provider with the palette although there is no editor to update", async () => {
    const { setSemanticWanted } = await import("../themeState");
    const { semanticEnabled } = await import("../semanticTokens");
    expect(ed.allEditors()).toEqual([]);
    setSemanticWanted(true);
    ed.refreshEditorOptions();
    expect(semanticEnabled()).toBe(true);
    setSemanticWanted(false);
    ed.refreshEditorOptions();
    expect(semanticEnabled()).toBe(false);
  });
});

describe("editor model registry", () => {
  it("maps engines to Monaco languages", () => {
    expect(ed.languageFor("pg")).toBe("pgsql");
    expect(ed.languageFor("mssql")).toBe("tsql");
    expect(ed.languageFor(undefined)).toBe("tsql");
  });

  it("creates one model per tab and returns the existing one on a second call", () => {
    const t = tid();
    const m = ed.createModel(t, "select 1", "tsql");
    expect(ed.getModel(t)).toBe(m);
    expect(ed.createModel(t, "other", "tsql")).toBe(m);
    expect(m.getValue()).toBe("select 1");
    expect(ed.tabIdOfModel(m)).toBe(t);
    expect(ed.tabIdOfModel(null)).toBeUndefined();
  });

  it("notifies content listeners until they unsubscribe", () => {
    const t = tid();
    const m = ed.createModel(t, "a", "tsql") as any;
    const seen: string[] = [];
    const off = ed.onModelContent((id) => seen.push(id));
    m.setValue("b");
    off();
    m.setValue("c");
    expect(seen).toEqual([t]);
  });

  it("disposeModel tells dispose listeners the model's key once; an unknown key tells nobody (M12: lang.forget)", () => {
    const t = tid();
    ed.createModel(t, "a", "tsql");
    const cell = `${t}:c1`;
    ed.createModel(cell, "b", "tsql", t);
    const seen: string[] = [];
    const off = ed.onModelDisposed((key) => seen.push(key));
    ed.disposeModel(cell);
    ed.disposeModel(t);
    ed.disposeModel(t);
    ed.disposeModel("never-made");
    off();
    expect(seen).toEqual([cell, t]);
  });

  it("disposeModel first takes the tab's model out of a diff editor showing it (Compare with server), and leaves other diffs alone", () => {
    const t = tid();
    const m = ed.createModel(t, "a", "tsql") as any;
    const showing = fake.monaco.editor.createDiffEditor({}, {}) as any;
    const other = fake.monaco.editor.createDiffEditor({}, {}) as any;
    const server = { id: "server" }, unrelated = { original: { id: "x" }, modified: { id: "y" } };
    showing.setModel({ original: server, modified: m });
    other.setModel(unrelated);
    let shownAtDispose: unknown = "unset";
    const dispose = m.dispose.bind(m);
    m.dispose = () => { shownAtDispose = showing.getModel(); dispose(); };
    ed.disposeModel(t);
    expect(shownAtDispose).toBeNull(); // let go of before the model went
    expect(other.getModel()).toBe(unrelated);
  });

  it("disposeModel passes over a diff editor that was disposed but stays listed (Monaco 0.52), and still disposes the model", () => {
    const t = tid();
    const m = ed.createModel(t, "a", "tsql") as any;
    const closed = fake.monaco.editor.createDiffEditor({}, {}) as any;
    closed.setModel({ original: { id: "server" }, modified: m });
    closed.dispose(); // a compare closed without letting go first: still listed, still answering getModel()
    let disposed = false;
    const dispose = m.dispose.bind(m);
    m.dispose = () => { disposed = true; dispose(); };
    expect(() => ed.disposeModel(t)).not.toThrow();
    expect(disposed).toBe(true);
    expect(ed.getModel(t)).toBeUndefined();
  });

  it("switches the language only when it differs (T-SQL vs PostgreSQL tabs)", () => {
    const t = tid();
    const m = ed.createModel(t, "x", "tsql");
    fake.monaco.editor.setModelLanguage.mockClear();
    ed.setModelLanguage(t, "tsql");
    expect(fake.monaco.editor.setModelLanguage).not.toHaveBeenCalled();
    ed.setModelLanguage(t, "pgsql");
    expect(m.getLanguageId()).toBe("pgsql");
    ed.setModelLanguage("missing", "pgsql");
    expect(fake.monaco.editor.setModelLanguage).toHaveBeenCalledTimes(1);
  });

  it("disposeModel detaches it from editors, forgets it and ignores unknown tabs", () => {
    const t = tid();
    const m = ed.createModel(t, "x", "tsql") as any;
    const e = ed.attachEditor("gd", document.createElement("div"), t, false) as any;
    expect(e.getModel()).toBe(m);
    ed.disposeModel(t);
    expect(m.disposed).toBe(true);
    expect(e.getModel()).toBeNull();
    expect(ed.getModel(t)).toBeUndefined();
    expect(ed.tabIdOfModel(m)).toBeUndefined();
    expect(() => ed.disposeModel(t)).not.toThrow();
    ed.disposeGroupEditor("gd");
  });
});

describe("shared group editors", () => {
  beforeEach(() => {
    useSettings.setState({ editorFontSize: 14, minimap: true, wordWrap: true, reducedDecorations: false });
  });

  it("creates one editor per group, reuses it, and switches model while remembering view state", () => {
    const a = tid(), b = tid();
    const ma = ed.createModel(a, "A", "tsql");
    const mb = ed.createModel(b, "B", "pgsql");
    const container = document.createElement("div");
    const created: unknown[] = [];
    const off = ed.onEditorCreated((e) => created.push(e));
    const e1 = ed.attachEditor("g1", container, a, false) as any;
    expect(created).toContain(e1);
    expect(e1.getModel()).toBe(ma);
    expect(container.contains(e1.host)).toBe(true);
    expect(e1.options.readOnly).toBe(false);
    expect(e1.layout).toHaveBeenCalledTimes(1);
    const e2 = ed.attachEditor("g1", container, b, true) as any;
    expect(e2).toBe(e1);
    expect(e1.getModel()).toBe(mb);
    expect(e1.options.readOnly).toBe(true);
    // back to A restores the saved view state
    ed.attachEditor("g1", container, a, false);
    expect(e1.restoreViewState).toHaveBeenCalledWith({ saved: ma.uri.toString() });
    expect(ed.editorForTab(a)).toBe(e1);
    expect(ed.editorForTab(b)).toBeUndefined();
    // re-attaching the same tab does not re-layout
    e1.layout.mockClear();
    ed.attachEditor("g1", container, a, false);
    expect(e1.layout).not.toHaveBeenCalled();
    // late subscribers hear about existing editors
    const late: unknown[] = [];
    const off2 = ed.onEditorCreated((x) => late.push(x));
    expect(late).toContain(e1);
    off(); off2();
    expect(ed.allEditors()).toContain(e1);
    ed.disposeGroupEditor("g1");
    expect(e1.disposed).toBe(true);
    expect(ed.allEditors()).not.toContain(e1);
    expect(() => ed.disposeGroupEditor("g1")).not.toThrow();
  });

  it("a command acts on the tab's editor, or on the cell a notebook shows it in; on none while no cell is on screen", () => {
    const nb = tid(), other = tid(), cell = `${nb}::c1`;
    ed.createModel(cell, "select 1", "tsql", nb);
    ed.createModel(other, "select 2", "tsql");
    const box = document.createElement("div");
    document.body.append(box);
    const e = ed.attachEditor("gc", box, cell, false, true) as any;
    expect(ed.editorForTab(nb)).toBeUndefined(); // the cell's model is not the tab's own
    expect(ed.commandEditor(nb)).toBe(e);
    expect(ed.commandEditor(other)).toBeUndefined();
    expect(ed.commandEditor(undefined)).toBeUndefined();
    box.remove(); // a text cell is in front, or the notebook is hidden
    expect(ed.commandEditor(nb)).toBeUndefined();
    document.body.append(box);
    ed.attachEditor("gc", box, other, false);
    expect(ed.commandEditor(nb)).toBeUndefined();
    expect(ed.commandEditor(other)).toBe(e);
    box.remove();
    ed.disposeGroupEditor("gc");
  });

  it("moves the host between containers and tolerates a tab without a model", () => {
    const c1 = document.createElement("div"), c2 = document.createElement("div");
    const e = ed.attachEditor("g2", c1, "nomodel", false) as any;
    expect(e.getModel()).toBeNull();
    ed.attachEditor("g2", c2, "nomodel", false);
    expect(c2.contains(e.host)).toBe(true);
    ed.disposeGroupEditor("g2");
  });

  it("swallows middle-click so a Linux primary-selection paste cannot insert stray text", () => {
    const c = document.createElement("div");
    const e = ed.attachEditor("g3", c, "x", false) as any;
    const mid = new MouseEvent("mouseup", { button: 1, cancelable: true, bubbles: true });
    e.host.dispatchEvent(mid);
    expect(mid.defaultPrevented).toBe(true);
    const left = new MouseEvent("mouseup", { button: 0, cancelable: true, bubbles: true });
    e.host.dispatchEvent(left);
    expect(left.defaultPrevented).toBe(false);
    ed.disposeGroupEditor("g3");
  });

  it("builds editor options from settings and applies them to all live editors", () => {
    const c = document.createElement("div");
    const e = ed.attachEditor("g4", c, "x", false) as any;
    expect(e.opts).toMatchObject({ fontSize: 14, wordWrap: "on", renderLineHighlight: "all", occurrencesHighlight: "singleFile", selectionHighlight: false });
    // Regression (owner report 2026-12-28): the `(` around the cursor was boxed and looked selected.
    expect(e.opts.matchBrackets).toBe("near");
    expect(e.opts.minimap.enabled).toBe(true);
    expect(e.opts.find.addExtraSpaceOnTop).toBe(false);
    expect(e.opts.suggest.snippetsPreventQuickSuggestions).toBe(false);
    // Regression: Monaco's own drop wrote an Object Explorer name as `HrmService.EmployeeJd$0`; textDrop.ts drops instead.
    expect(e.opts.dropIntoEditor).toEqual({ enabled: false });
    // Regression: with "on", Enter accepted an item equal to what was typed ("Loading schema…", a full keyword) and
    // seemed to do nothing. "smart" starts a new line then.
    expect(e.opts.acceptSuggestionOnEnter).toBe("smart");
    // Regression (owner report 2026-12-14): a list that opened by itself focused its first row, and Enter inserted it
    // (`orders` + Enter gave `Orders ord`, `from` + Enter gave `FROM` and no new line). No row is focused there now.
    expect(e.opts.suggest.selectionMode).toBe("never");
    useSettings.setState({ editorFontSize: 20, minimap: true, wordWrap: false, reducedDecorations: true });
    ed.refreshEditorOptions();
    expect(e.options).toMatchObject({ fontSize: 20, lineHeight: 34, wordWrap: "off", renderLineHighlight: "none", occurrencesHighlight: "off" });
    expect(e.options.minimap.enabled).toBe(false);
    expect(e.options.stickyScroll.enabled).toBe(false);
    ed.disposeGroupEditor("g4");
  });

  it("focusedEditor returns the editor with text focus, if any", () => {
    const e = ed.attachEditor("g5", document.createElement("div"), "x", false) as any;
    expect(ed.focusedEditor()).toBeUndefined();
    e.focus = true;
    expect(ed.focusedEditor()).toBe(e);
    ed.disposeGroupEditor("g5");
  });
});

describe("executableText", () => {
  it("is empty for an unknown tab", () => {
    expect(ed.executableText("unknown")).toEqual({ sql: "", lineOffset: 1, isSelection: false });
  });
  it("runs the whole script without a selection and only the selection with one (line offset maps errors back)", () => {
    const t = tid();
    const m = ed.createModel(t, "select 1;\nselect 2;\nselect 3;", "tsql");
    expect(ed.executableText(t)).toEqual({ sql: "select 1;\nselect 2;\nselect 3;", lineOffset: 1, isSelection: false });
    const e = ed.attachEditor("g6", document.createElement("div"), t, false) as any;
    e.selection = new (fake.monaco.Range as any)(1, 1, 1, 1);
    expect(ed.executableText(t).isSelection).toBe(false);
    e.selection = new (fake.monaco.Range as any)(2, 1, 2, 10);
    expect(ed.executableText(t)).toEqual({ sql: "select 2;", lineOffset: 2, isSelection: true });
    void m;
    ed.disposeGroupEditor("g6");
  });
});

describe("borrowEditor (snippet dialog)", () => {
  it("lends the shared editor with a temporary model and gives it back as it was", () => {
    const t = tid();
    const tabModel = ed.createModel(t, "select 1", "tsql") as any;
    const tabSlot = document.createElement("div");
    const e = ed.attachEditor("gb", tabSlot, t, true) as any;
    const created = fake.created.length;
    const dialog = document.createElement("div");
    const b = ed.borrowEditor(dialog, "SELECT ${1:x};", "pgsql");
    // The same instance: no second Monaco editor.
    expect(fake.created.length).toBe(created);
    expect(b.editor).toBe(e);
    expect(dialog.contains(e.host)).toBe(true);
    const temp = e.getModel();
    expect(temp).not.toBe(tabModel);
    expect(temp.getValue()).toBe("SELECT ${1:x};");
    expect(temp.lang).toBe("pgsql");
    expect(e.options.readOnly).toBe(false); // the snippet body is editable even when the tab is read-only
    temp.setValue("SELECT 2;");
    expect(b.getValue()).toBe("SELECT 2;");
    b.release();
    expect(tabSlot.contains(e.host)).toBe(true);
    expect(e.getModel()).toBe(tabModel);
    expect(e.restoreViewState).toHaveBeenCalledWith({ saved: tabModel.uri.toString() });
    expect(e.options.readOnly).toBe(true);
    expect(temp.disposed).toBe(true);
    // The temporary model never became a tab.
    expect(ed.tabIdOfModel(temp)).toBeUndefined();
    b.release(); // idempotent
    expect(e.getModel()).toBe(tabModel);
    ed.disposeGroupEditor("gb");
  });

  it("creates the editor when no tab has one yet, and the first tab's group takes it over", () => {
    for (const id of ["gd", "g1", "gb", "g6"]) ed.disposeGroupEditor(id);
    const before = fake.created.length;
    const dialog = document.createElement("div");
    const b = ed.borrowEditor(dialog, "x", "tsql");
    expect(fake.created.length).toBe(before + 1);
    const e = b.editor as any;
    b.release();
    expect(e.host.parentElement).toBeNull();
    expect(e.getModel()).toBeNull();
    expect(ed.allEditors()).toEqual([]); // not a group's editor until a tab attaches
    // A second borrow reuses it rather than creating another.
    ed.borrowEditor(document.createElement("div"), "y", "tsql").release();
    expect(fake.created.length).toBe(before + 1);

    const t = tid();
    ed.createModel(t, "select 1", "tsql");
    expect(ed.attachEditor("gs", document.createElement("div"), t, false)).toBe(e);
    expect(fake.created.length).toBe(before + 1);
    expect(ed.allEditors()).toEqual([e]);
    ed.disposeGroupEditor("gs");
    expect(e.disposed).toBe(true);
  });

  it("disposes the lent editor on release when a tab created its own meanwhile", () => {
    const before = fake.created.length;
    const b = ed.borrowEditor(document.createElement("div"), "x", "tsql");
    const lent = b.editor as any;
    const t = tid();
    ed.createModel(t, "select 1", "tsql");
    const own = ed.attachEditor("gm", document.createElement("div"), t, false) as any;
    expect(own).not.toBe(lent);
    expect(fake.created.length).toBe(before + 2);
    b.release();
    expect(lent.disposed).toBe(true);
    expect(lent.host.parentElement).toBeNull();
    expect(ed.allEditors()).toEqual([own]);
    ed.disposeGroupEditor("gm");
  });
});

describe("models owned by another tab (notebook cells, Phase C3)", () => {
  it("a cell's model is keyed by the cell and owned by its notebook; a tab's own model owns itself", () => {
    const m = ed.createModel("nbX::c1", "select 1", "tsql", "nbX");
    expect(ed.tabIdOfModel(m)).toBe("nbX::c1");
    expect(ed.modelOwner("nbX::c1")).toBe("nbX");
    expect(ed.modelOwner("plainTab")).toBe("plainTab");
    expect(ed.modelOwner(undefined)).toBeUndefined();
    ed.disposeModel("nbX::c1");
    expect(ed.modelOwner("nbX::c1")).toBe("nbX::c1");
  });
  it("the compact (cell) form is swapped in and out on the one shared editor; settings refresh keeps it", () => {
    ed.createModel("q1", "x", "tsql");
    ed.createModel("nbY::c1", "y", "tsql", "nbY");
    const e = ed.attachEditor("gc", document.createElement("div"), "nbY::c1", false, true) as any;
    expect(e.options.minimap).toEqual({ enabled: false });
    expect(e.options.scrollbar).toMatchObject({ vertical: "hidden" });
    ed.refreshEditorOptions();
    expect(e.options.minimap).toEqual({ enabled: false });
    const back = ed.attachEditor("gc", document.createElement("div"), "q1", false) as any;
    expect(back).toBe(e);
    expect(e.options.minimap.enabled).toBe(useSettings.getState().minimap);
  });
});

// ARCHITECTURE §12 "Fonts": one font for every Monaco editor, applied once the font has loaded (src/app/fontEffects.ts).
describe("editor font", () => {
  it("every editor follows the applied editor font — shared, spare, diff and viewer — then Monaco re-measures", async () => {
    const fx = await import("../../app/fontEffects");
    const { applyMonacoTheme } = (await import("../monaco")) as unknown as { applyMonacoTheme: ReturnType<typeof vi.fn> };
    fx.resetFontEffects();
    for (const id of ["gd", "g1", "gb", "g6", "gs", "gm", "gc"]) ed.disposeGroupEditor(id);
    const t = tid();
    ed.createModel(t, "select 1", "tsql");
    ed.attachEditor("gf1", document.createElement("div"), t, false);
    // A dialog's own viewer and diff editors (Dialogs.tsx, SchemaCompareTab.tsx, RenameDialog.tsx, GridDialogs.tsx).
    const viewer = fake.monaco.editor.create(document.createElement("div"), { fontSize: 99 }) as any;
    const diff = fake.monaco.editor.createDiffEditor(document.createElement("div"), {}) as any;
    ed.disposeGroupEditor("gf1");
    // The spare: lent to a dialog while no tab has an editor.
    const lent = ed.borrowEditor(document.createElement("div"), "x", "tsql");
    const spare = lent.editor as any;
    lent.release();
    const shared2 = ed.attachEditor("gf2", document.createElement("div"), t, false) as any;
    expect(shared2).toBe(spare);
    const other = ed.attachEditor("gf3", document.createElement("div"), t, false) as any;

    const order: string[] = [];
    fake.monaco.editor.remeasureFonts.mockImplementation(() => void order.push("remeasure"));
    for (const e of [viewer, other, spare]) {
      const up = e.updateOptions.bind(e);
      e.updateOptions = (o: Record<string, unknown>) => (o.fontFamily && order.push("update"), up(o));
    }
    useSettings.setState({ editorFontFamily: "jetbrains-mono", editorFontSize: 11, editorFontWeight: "500", editorLineHeight: 150 } as never);
    expect(await fx.applyFonts(useSettings.getState(), { fonts: { load: vi.fn(async () => []) } as never })).toBe(true);
    const font = { fontFamily: `"JetBrains Mono Variable", ${(await import("../../theme/fonts")).MONO_FALLBACK}`, fontSize: 11, fontWeight: "500", lineHeight: 17, fontLigatures: false };
    for (const e of [other, spare, viewer, diff]) expect(e.options).toMatchObject(font);
    expect(order.at(-1)).toBe("remeasure");
    expect(order.filter((x) => x === "remeasure")).toHaveLength(1);
    expect(order.indexOf("remeasure")).toBeGreaterThan(order.lastIndexOf("update"));
    expect(applyMonacoTheme).toHaveBeenCalled();
    // JetBrains Mono has no italic face: the token rules drop italic (data-editor-italic, read by applyMonacoTheme).
    expect(document.documentElement.dataset.editorItalic).toBe("none");
    // A new editor is made with the applied font.
    const third = ed.attachEditor("gf4", document.createElement("div"), t, false) as any;
    expect(third.opts).toMatchObject(font);

    // The same font again: nothing to update, no re-measure.
    fake.monaco.editor.remeasureFonts.mockClear();
    await fx.applyFonts(useSettings.getState(), { fonts: { load: vi.fn(async () => []) } as never });
    expect(fake.monaco.editor.remeasureFonts).not.toHaveBeenCalled();
    for (const id of ["gf2", "gf3", "gf4"]) ed.disposeGroupEditor(id);
    fake.monaco.editor.remeasureFonts.mockImplementation(() => {});
    fx.resetFontEffects();
  });

  it("before Monaco has started, a font change touches no editor (the first one is made with the applied font)", async () => {
    const fx = await import("../../app/fontEffects");
    fx.resetFontEffects();
    monacoState.ready = false;
    fake.monaco.editor.remeasureFonts.mockClear();
    useSettings.setState({ editorFontFamily: "cascadia-mono", editorFontSize: 15 } as never);
    expect(await fx.applyFonts(useSettings.getState(), { fonts: undefined })).toBe(true);
    expect(fake.monaco.editor.remeasureFonts).not.toHaveBeenCalled();
    monacoState.ready = true;
    expect(fx.fontOptions()).toMatchObject({ fontSize: 15, fontFamily: (await import("../../theme/fonts")).MONO_FALLBACK });
    fx.resetFontEffects();
  });

  it("Ctrl+wheel over the editor steps the editor font size before Monaco sees the wheel; a plain wheel passes", () => {
    const t = tid();
    ed.createModel(t, "x", "tsql");
    const container = document.createElement("div");
    document.body.appendChild(container);
    ed.attachEditor("gwheel", container, t, false);
    // A wheel on Monaco's own element inside the host: the host's capture listener runs first.
    const inner = document.createElement("div");
    container.firstElementChild!.appendChild(inner);
    const monacoSaw = vi.fn();
    inner.addEventListener("wheel", monacoSaw);
    useSettings.setState({ editorFontSize: 13, gridFontSize: 12, loaded: true } as never);
    window.dispatchEvent(new KeyboardEvent("keydown", { key: "Control", ctrlKey: true }));
    const host = container.firstElementChild!;
    try {
      const zoom = new WheelEvent("wheel", { bubbles: true, cancelable: true, ctrlKey: true, deltaY: -100 });
      inner.dispatchEvent(zoom);
      expect(zoom.defaultPrevented).toBe(true);
      expect(monacoSaw).not.toHaveBeenCalled();
      expect(useSettings.getState()).toMatchObject({ editorFontSize: 14, gridFontSize: 12 });
      inner.dispatchEvent(new WheelEvent("wheel", { bubbles: true, cancelable: true, deltaY: -100 }));
      expect(monacoSaw).toHaveBeenCalledTimes(1);
      expect(useSettings.getState().editorFontSize).toBe(14);
      // Disposed: the host is no font surface any more (nothing keeps it, a Ctrl+wheel on it does nothing).
      ed.disposeGroupEditor("gwheel");
      const after = new WheelEvent("wheel", { bubbles: true, cancelable: true, ctrlKey: true, deltaY: -100 });
      host.dispatchEvent(after);
      expect(after.defaultPrevented).toBe(false);
      expect(useSettings.getState().editorFontSize).toBe(14);
    } finally {
      window.dispatchEvent(new KeyboardEvent("keyup", { key: "Control" }));
      ed.disposeGroupEditor("gwheel");
      container.remove();
    }
  });
});

// Last in the file on purpose: the binding is once per module (detailsBound) and stays subscribed to the settings.
describe("the suggest list's details pane follows the suggestDetails setting", () => {
  it("a storage that refuses the write fails no editor, and the next editor binds; labels follow every change", async () => {
    const { SUGGEST_DETAILS_KEY, SUGGEST_DETAILS_VISIBLE_KEY } = await import("../monacoInternals");
    const { FakeEditor } = await import("./fakeMonaco");
    const values = new Map<string, boolean>();
    const listeners = new Set<() => void>();
    let refuse = true;
    const storage = {
      getBoolean: (k: string, _s: number, f: boolean) => values.get(k) ?? f,
      store: (k: string, v: boolean) => {
        if (refuse) throw new Error("storage disposed");
        if (values.get(k) === v) return;
        values.set(k, v);
        listeners.forEach((l) => l());
      },
      onDidChangeValue: () => (l: () => void) => (listeners.add(l), { dispose: () => listeners.delete(l) }),
    };
    // What the real editor has and the fake lacks: the storage lookup, first-focus event, suggest widget and context keys.
    const labelKeys = new Map<unknown, boolean>();
    const focusCbs = new Map<unknown, () => void>();
    const proto = FakeEditor.prototype as unknown as Record<string, unknown>;
    proto.invokeWithinContext = (fn: (a: { get(): unknown }) => unknown) => fn({ get: () => storage });
    proto.onDidFocusEditorText = function (this: unknown, cb: () => void) { focusCbs.set(this, cb); return { dispose: () => {} }; };
    // The open list's widget: its own toggle flips the storage key (suggestWidget.js toggleDetails) and hides the pane.
    const toggled: unknown[] = [];
    proto.getContribution = function (this: unknown) {
      return { widget: { value: { toggleDetails: () => { toggled.push(this); storage.store(SUGGEST_DETAILS_KEY, !values.get(SUGGEST_DETAILS_KEY)); } } } };
    };
    proto.createContextKey = function (this: unknown, k: string, d: boolean) {
      expect(k).toBe(SUGGEST_DETAILS_VISIBLE_KEY);
      labelKeys.set(this, d);
      return { set: (v: boolean) => labelKeys.set(this, v) };
    };
    const before = useSettings.getState().suggestDetails;
    const errors = vi.spyOn(console, "error").mockImplementation(() => {});
    try {
      useSettings.setState({ suggestDetails: true });
      const first = ed.attachEditor("gdetails1", document.createElement("div"), tid(), false) as any;
      expect(first).toBeTruthy(); // the editor is made although the binding failed
      expect(errors).toHaveBeenCalled();
      refuse = false;
      const second = ed.attachEditor("gdetails2", document.createElement("div"), tid(), false) as any;
      expect(values.get(SUGGEST_DETAILS_KEY)).toBe(true);
      // The label is set at the editor's first focus, to the storage's state.
      expect(labelKeys.has(second)).toBe(false);
      focusCbs.get(second)!();
      expect(labelKeys.get(second)).toBe(true);
      second.suggestVisible = true; // a list is open, its pane showing
      useSettings.setState({ suggestDetails: false }); // the saved value arriving, or the Settings page
      expect(values.get(SUGGEST_DETAILS_KEY)).toBe(false);
      expect(labelKeys.get(second)).toBe(false);
      // The open list's pane is hidden now, through the widget's own toggle (the storage alone hides it at the next list).
      expect(toggled).toEqual([second]);
      expect(useSettings.getState().suggestDetails).toBe(false);
      second.suggestVisible = false;
      storage.store(SUGGEST_DETAILS_KEY, true); // Ctrl+Space in the open list
      expect(useSettings.getState().suggestDetails).toBe(true);
      expect(labelKeys.get(second)).toBe(true);
      focusCbs.get(first)!(); // an editor made before the binding follows too
      expect(labelKeys.get(first)).toBe(true);
      ed.disposeGroupEditor("gdetails1");
      ed.disposeGroupEditor("gdetails2");
    } finally {
      errors.mockRestore();
      for (const k of ["invokeWithinContext", "onDidFocusEditorText", "getContribution", "createContextKey"]) delete proto[k];
      useSettings.setState({ suggestDetails: before });
    }
  });
});
