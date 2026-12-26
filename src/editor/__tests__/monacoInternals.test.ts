import { readFileSync } from "node:fs";
import { describe, expect, it, vi } from "vitest";
import { IStorageService } from "monaco-editor/esm/vs/platform/storage/common/storage.js";
import {
  SUGGEST_DETAILS_KEY, SUGGEST_DETAILS_VISIBLE_KEY, SUGGEST_FOCUSED_KEY, SUGGEST_VISIBLE_KEY, bindSuggestDetails, clearSemanticTokens,
  detailsVisibleKey, forgetDiffEditor, retriggerOpenSuggest, setOpenSuggestDetails, suggestDetailsStorage, suggestListManual, suggestWidgetVisible,
  WORKER_ANSWER_MS, workerLineDiff, type DetailsStorage,
} from "../monacoInternals";
import { IEditorWorkerService } from "monaco-editor/esm/vs/editor/common/services/editorWorker.js";

/** Monaco's storage as far as the details binding uses it: values per key, a change event per key (scope 0 only). */
function fakeStorage(initial?: boolean) {
  const values = new Map<string, boolean>();
  if (initial !== undefined) values.set(SUGGEST_DETAILS_KEY, initial);
  const listeners = new Set<() => void>();
  const stores: unknown[][] = [];
  const storage: DetailsStorage = {
    getBoolean: (k, scope, fallback) => (scope === 0 ? values.get(k) ?? fallback : fallback),
    store: (k, v, scope, target) => {
      stores.push([k, v, scope, target]);
      if (values.get(k) === v) return; // Monaco fires no change for an equal value
      values.set(k, v);
      listeners.forEach((l) => l());
    },
    onDidChangeValue: (scope, key) => (l) => {
      const own = () => scope === 0 && key === SUGGEST_DETAILS_KEY && l();
      listeners.add(own);
      return { dispose: () => listeners.delete(own) };
    },
  };
  /** What the suggest widget does on Ctrl+Space: store the flipped value with the same scope and target. */
  const toggle = () => storage.store(SUGGEST_DETAILS_KEY, !storage.getBoolean(SUGGEST_DETAILS_KEY, 0, false), 0, 0);
  return { storage, values, stores, toggle, listeners };
}

const editor = (svc: unknown) => ({ _contextKeyService: svc }) as never;

describe("the one Monaco internal Querithm reads (L23)", () => {
  it("reads the suggest widget's context key from the editor's scoped service", () => {
    const asked: string[] = [];
    const svc = (value: unknown) => ({ getContextKeyValue: (k: string) => (asked.push(k), value) });
    expect(suggestWidgetVisible(editor(svc(true)))).toBe(true);
    expect(suggestWidgetVisible(editor(svc(false)))).toBe(false);
    expect(suggestWidgetVisible(editor(svc("true")))).toBe(false);
    expect(asked).toEqual([SUGGEST_VISIBLE_KEY, SUGGEST_VISIBLE_KEY, SUGGEST_VISIBLE_KEY]);
  });

  it("answers false when Monaco's internals are not there or throw", () => {
    expect(suggestWidgetVisible({} as never)).toBe(false);
    expect(suggestWidgetVisible(editor({}))).toBe(false);
    expect(suggestWidgetVisible(editor({ getContextKeyValue: () => { throw new Error("disposed"); } }))).toBe(false);
  });

  it("the bundled Monaco still has the field and the key (a rename on upgrade fails here first)", () => {
    const root = new URL("../../../node_modules/monaco-editor/esm/vs/", import.meta.url);
    const widget = readFileSync(new URL("editor/browser/widget/codeEditor/codeEditorWidget.js", root), "utf8");
    expect(widget).toContain("this._contextKeyService = ");
    const keys = readFileSync(new URL("platform/history/browser/contextScopedHistoryWidget.js", root), "utf8");
    expect(keys).toContain(`new RawContextKey('${SUGGEST_VISIBLE_KEY}'`);
  });

  it("reads whether the open list was asked for with Ctrl+Space", () => {
    const withState = (state: unknown) => ({ getContribution: (id: string) => (id === "editor.contrib.suggestController" ? { model: { state } } : null) }) as never;
    expect(suggestListManual(withState(1))).toBe(true); // State.Manual
    expect(suggestListManual(withState(2))).toBe(false); // State.Auto
    expect(suggestListManual(withState(0))).toBe(false); // State.Idle
  });

  it("answers false when Monaco's internals are not there or throw", () => {
    expect(suggestListManual({} as never)).toBe(false);
    expect(suggestListManual({ getContribution: () => null } as never)).toBe(false);
    expect(suggestListManual({ getContribution: () => { throw new Error("disposed"); } } as never)).toBe(false);
  });

  it("asks an open list's providers again in place, keeping its kind; nothing when no list is open (L277)", () => {
    const calls: unknown[] = [];
    const withState = (state: unknown) => ({
      getContribution: (id: string) => (id === "editor.contrib.suggestController" ? { model: { state, trigger: (o: unknown) => calls.push(o) } } : null),
    }) as never;
    expect(retriggerOpenSuggest(withState(2))).toBe(true);
    expect(retriggerOpenSuggest(withState(1))).toBe(true);
    expect(retriggerOpenSuggest(withState(0))).toBe(false);
    expect(calls).toEqual([{ auto: true, retrigger: true }, { auto: false, retrigger: true }]);
    expect(retriggerOpenSuggest({ getContribution: () => ({ model: { state: 2 } }) } as never)).toBe(false);
    expect(retriggerOpenSuggest({ getContribution: () => { throw new Error("disposed"); } } as never)).toBe(false);
    // Why not the action: its precondition refuses while a list shows; and the model's own retrigger keeps the list.
    const root = new URL("../../../node_modules/monaco-editor/esm/vs/", import.meta.url);
    const ctrl = readFileSync(new URL("editor/contrib/suggest/browser/suggestController.js", root), "utf8");
    expect(ctrl).toContain("precondition: ContextKeyExpr.and(EditorContextKeys.writable, EditorContextKeys.hasCompletionItemProvider, SuggestContext.Visible.toNegated()),");
    expect(ctrl).toMatch(/this\.model\.onDidCancel\(e => \{\s*if \(!e\.retrigger\) \{\s*this\.widget\.value\.hideWidget\(\);/);
    const model = readFileSync(new URL("editor/contrib/suggest/browser/suggestModel.js", root), "utf8");
    expect(model).toContain("this.trigger({ auto: this._triggerState.auto, retrigger: true });");
    expect(model).toMatch(/trigger\(options\) \{[\s\S]{0,400}this\.cancel\(options\.retrigger\);/);
  });

  it("the bundled Monaco still has the focused-row key, the controller's model and its Manual state (a rename fails here first)", () => {
    const root = new URL("../../../node_modules/monaco-editor/esm/vs/", import.meta.url);
    const suggest = readFileSync(new URL("editor/contrib/suggest/browser/suggest.js", root), "utf8");
    expect(suggest).toContain(`HasFocusedSuggestion: new RawContextKey('${SUGGEST_FOCUSED_KEY}'`);
    const ctrl = readFileSync(new URL("editor/contrib/suggest/browser/suggestController.js", root), "utf8");
    expect(ctrl).toContain("static { this.ID = 'editor.contrib.suggestController'; }");
    expect(ctrl).toContain("this.model = _instantiationService.createInstance(SuggestModel, this.editor);");
    // The commands the Tab rule and the selection mode lean on (providers.ts acceptTopSuggestion, editors.ts).
    expect(ctrl).toContain("id: 'focusAndAcceptSuggestion',");
    expect(ctrl).toContain("id: 'hideSuggestWidget',");
    const core = readFileSync(new URL("editor/browser/coreCommands.js", root), "utf8");
    expect(core).toContain("id: 'tab',");
    // The Tab rule's `when` keys (providers.ts TAB_ACCEPTS_TOP_ROW): a rename would make the rule take Tab in a snippet.
    const snippet = readFileSync(new URL("editor/contrib/snippet/browser/snippetController2.js", root), "utf8");
    expect(snippet).toContain("new RawContextKey('hasNextTabstop'");
    const keys = readFileSync(new URL("editor/common/editorContextKeys.js", root), "utf8");
    expect(keys).toContain("new RawContextKey('editorTabMovesFocus'");
    expect(ctrl).toContain("noFocus = options.selectionMode === 'never';");
    const model = readFileSync(new URL("editor/contrib/suggest/browser/suggestModel.js", root), "utf8");
    expect(model).toMatch(/else if \(!this\._triggerState\.auto\) \{\s*return 1 \/\* State\.Manual \*\/;/);
  });

  it("clears a model's applied semantic tokens through its tokenization part (V7)", () => {
    const calls: unknown[][] = [];
    clearSemanticTokens({ tokenization: { setSemanticTokens: (...a: unknown[]) => calls.push(a) } } as never);
    expect(calls).toEqual([[null, false]]);
  });

  it("clearing does nothing when the internal is not there or throws", () => {
    expect(() => clearSemanticTokens({} as never)).not.toThrow();
    expect(() => clearSemanticTokens({ tokenization: {} } as never)).not.toThrow();
    expect(() => clearSemanticTokens({ tokenization: { setSemanticTokens: () => { throw new Error("disposed"); } } } as never)).not.toThrow();
  });

  it("the bundled Monaco still has TextModel.tokenization.setSemanticTokens(tokens, isComplete) (a rename fails here first)", () => {
    const root = new URL("../../../node_modules/monaco-editor/esm/vs/", import.meta.url);
    const model = readFileSync(new URL("editor/common/model/textModel.js", root), "utf8");
    expect(model).toContain("get tokenization() { return this._tokenizationTextModelPart; }");
    const part = readFileSync(new URL("editor/common/model/tokenizationTextModelPart.js", root), "utf8");
    expect(part).toContain("setSemanticTokens(tokens, isComplete) {");
    // Monaco's own viewport pass drops tokens with the same call when semantic colouring is off.
    const viewport = readFileSync(new URL("editor/contrib/semanticTokens/browser/viewportSemanticTokens.js", root), "utf8");
    expect(viewport).toContain("model.tokenization.setSemanticTokens(null, false);");
  });

  describe("the suggest list's details pane (expandSuggestionDocs)", () => {
    it("opens the pane on Monaco's own default (hidden) when the setting is on", () => {
      const f = fakeStorage();
      bindSuggestDetails(f.storage, () => true, () => {});
      expect(f.values.get(SUGGEST_DETAILS_KEY)).toBe(true);
      // StorageScope.PROFILE and StorageTarget.USER, as suggestWidget.js stores it.
      expect(f.stores).toEqual([[SUGGEST_DETAILS_KEY, true, 0, 0]]);
    });

    it("leaves it hidden, writing nothing, when the setting is off", () => {
      const f = fakeStorage();
      bindSuggestDetails(f.storage, () => false, () => {});
      expect(f.stores).toEqual([]);
    });

    it("reports a Ctrl+Space in the list, but not its own writes, and follows a later change of the setting", () => {
      const f = fakeStorage();
      let wanted = true;
      const toggled: boolean[] = [];
      const b = bindSuggestDetails(f.storage, () => wanted, (shown) => toggled.push(shown));
      expect(toggled).toEqual([]); // the first write was its own
      f.toggle();
      expect(toggled).toEqual([false]);
      f.toggle();
      expect(toggled).toEqual([false, true]);
      wanted = false; // e.g. the saved setting arrives, or the Settings page switch
      b.apply();
      expect(f.values.get(SUGGEST_DETAILS_KEY)).toBe(false);
      expect(toggled).toEqual([false, true]);
      b.dispose();
      expect(f.listeners.size).toBe(0);
      f.toggle();
      expect(toggled).toEqual([false, true]);
    });

    it("tells onChanged about every change after the binding, its own writes and Ctrl+Space alike", () => {
      const f = fakeStorage();
      const changed: boolean[] = [];
      const b = bindSuggestDetails(f.storage, () => true, () => {}, (shown) => changed.push(shown));
      expect(changed).toEqual([]); // the first write is before any editor's label exists: they read shown()
      f.toggle();
      b.apply();
      expect(changed).toEqual([false, true]);
      expect(b.shown()).toBe(true);
      b.dispose();
    });

    it("sets the Show More / Show Less key only after the editor's suggest widget is made", () => {
      const order: string[] = [];
      const keys: Array<[string, unknown]> = [];
      const editor = {
        getContribution: (id: string) => (id === "editor.contrib.suggestController"
          ? { widget: { get value() { order.push("widget"); return {}; } } }
          : null),
        createContextKey: (k: string, d: unknown) => (order.push("key"), keys.push([k, d]), { set: (v: unknown) => keys.push([k, v]) }),
      } as never;
      const set = detailsVisibleKey(editor)!;
      set(true);
      expect(order).toEqual(["widget", "key"]);
      expect(keys).toEqual([[SUGGEST_DETAILS_VISIBLE_KEY, false], [SUGGEST_DETAILS_VISIBLE_KEY, true]]);
    });

    it("hides or shows an open list's pane through the widget's own toggle, only when a list is open and the state differs", () => {
      const calls: string[] = [];
      const ed = (visible: boolean, ctrl: unknown = { widget: { value: { toggleDetails: () => calls.push("toggle") } } }) => ({
        _contextKeyService: { getContextKeyValue: (k: string) => (k === SUGGEST_VISIBLE_KEY ? visible : undefined) },
        getContribution: () => ctrl,
      }) as never;
      expect(setOpenSuggestDetails(ed(true), false, true)).toBe(true);
      expect(calls).toEqual(["toggle"]);
      expect(setOpenSuggestDetails(ed(true), false, false)).toBe(false); // already hidden
      expect(setOpenSuggestDetails(ed(false), false, true)).toBe(false); // no list open: the storage does it
      expect(setOpenSuggestDetails(ed(true, { widget: { value: {} } }), false, true)).toBe(false);
      expect(setOpenSuggestDetails(ed(true, null), true, false)).toBe(false);
      expect(setOpenSuggestDetails({ ...(ed(true) as object), getContribution: () => { throw new Error("disposed"); } } as never, true, false)).toBe(false);
      expect(calls).toEqual(["toggle"]);
      // The bundled widget's toggle reads the storage key and hides the pane when it is on (a rename fails here first).
      const root = new URL("../../../node_modules/monaco-editor/esm/vs/", import.meta.url);
      const widget = readFileSync(new URL("editor/contrib/suggest/browser/suggestWidget.js", root), "utf8");
      expect(widget).toMatch(/toggleDetails\(\) \{\s+if \(this\._isDetailsVisible\(\)\) \{\s+\/\/ hide details widget/);
    });

    it("gives no label setter when the internals are not there or throw", () => {
      expect(detailsVisibleKey({ getContribution: () => null, createContextKey: () => ({}) } as never)).toBeUndefined();
      expect(detailsVisibleKey({ getContribution: () => ({ widget: { value: {} } }) } as never)).toBeUndefined();
      expect(detailsVisibleKey({ getContribution: () => { throw new Error("disposed"); } } as never)).toBeUndefined();
    });

    it("clears the own-write flag when Monaco's store throws, so a later Ctrl+Space is still reported", () => {
      const f = fakeStorage();
      const store = f.storage.store;
      f.storage.store = () => { throw new Error("disposed"); };
      const toggled: boolean[] = [];
      expect(() => bindSuggestDetails(f.storage, () => true, (shown) => toggled.push(shown))).toThrow("disposed");
      f.storage.store = store;
      const b = bindSuggestDetails(f.storage, () => false, (shown) => toggled.push(shown));
      f.toggle();
      expect(toggled).toEqual([true]);
      b.dispose();
    });

    it("finds the editor's storage service by Monaco's own id, or nothing when the internals are not there", () => {
      const f = fakeStorage();
      const asked: unknown[] = [];
      const editorWith = (svc: unknown) => ({ invokeWithinContext: (fn: (a: { get(id: unknown): unknown }) => unknown) => fn({ get: (id) => (asked.push(id), svc) }) }) as never;
      expect(suggestDetailsStorage(editorWith(f.storage))).toBe(f.storage);
      expect(asked).toEqual([IStorageService]);
      expect(suggestDetailsStorage(editorWith({ getBoolean: () => false }))).toBeUndefined();
      expect(suggestDetailsStorage({} as never)).toBeUndefined();
      expect(suggestDetailsStorage({ invokeWithinContext: () => { throw new Error("disposed"); } } as never)).toBeUndefined();
    });

    it("the bundled Monaco still reads the key with that scope, and has invokeWithinContext (a rename fails here first)", () => {
      const root = new URL("../../../node_modules/monaco-editor/esm/vs/", import.meta.url);
      const widget = readFileSync(new URL("editor/contrib/suggest/browser/suggestWidget.js", root), "utf8");
      expect(widget).toContain(`this._storageService.getBoolean('${SUGGEST_DETAILS_KEY}', 0 /* StorageScope.PROFILE */, false)`);
      expect(widget).toContain(`this._storageService.store('${SUGGEST_DETAILS_KEY}', value, 0 /* StorageScope.PROFILE */, 0 /* StorageTarget.USER */)`);
      const editor = readFileSync(new URL("editor/browser/widget/codeEditor/codeEditorWidget.js", root), "utf8");
      expect(editor).toContain("invokeWithinContext(fn) {");
      // The label key: bound (and reset) in the widget's constructor, set only by its own toggle; the widget is lazy.
      expect(widget).toContain("this._ctxSuggestWidgetDetailsVisible = SuggestContext.DetailsVisible.bindTo(_contextKeyService);");
      const suggest = readFileSync(new URL("editor/contrib/suggest/browser/suggest.js", root), "utf8");
      expect(suggest).toContain(`DetailsVisible: new RawContextKey('${SUGGEST_DETAILS_VISIBLE_KEY}', false`);
      const ctrl = readFileSync(new URL("editor/contrib/suggest/browser/suggestController.js", root), "utf8");
      expect(ctrl).toContain("static { this.ID = 'editor.contrib.suggestController'; }");
      expect(ctrl).toContain("this.widget = this._toDispose.add(new WindowIdleValue(");
      const standalone = readFileSync(new URL("editor/standalone/browser/standaloneCodeEditor.js", root), "utf8");
      expect(standalone).toContain("createContextKey(key, defaultValue) {");
      const storage = readFileSync(new URL("platform/storage/common/storage.js", root), "utf8");
      expect(storage).toContain("export const IStorageService = createDecorator('storageService');");
      expect(storage).toContain("onDidChangeValue(scope, key, disposable) {");
    });
  });

  describe("a closed diff editor taken off Monaco's list (forgetDiffEditor)", () => {
    /** Monaco's code editor service as far as the removal uses it, reached through an inner editor. */
    const service = () => {
      const removed: unknown[] = [];
      const svc = { _diffEditors: {} as Record<string, unknown>, _onDiffEditorRemove: { fire: (e: unknown) => removed.push(e) } };
      const diff = { getId: () => "d1", getModifiedEditor: () => ({ _codeEditorService: svc }) };
      svc._diffEditors.d1 = diff;
      svc._diffEditors.d2 = {};
      return { svc, diff, removed };
    };
    it("deletes it from the service's list and fires the remove event the keybinding service drops its listeners on", () => {
      const { svc, diff, removed } = service();
      expect(forgetDiffEditor(diff as never)).toBe(true);
      expect(Object.keys(svc._diffEditors)).toEqual(["d2"]);
      expect(removed).toEqual([diff]);
      // Twice: nothing more (it is not listed any more).
      expect(forgetDiffEditor(diff as never)).toBe(false);
      expect(removed).toHaveLength(1);
    });
    it("does nothing when Monaco's internals are not there or throw", () => {
      expect(forgetDiffEditor({ getId: () => "x", getModifiedEditor: () => ({}) } as never)).toBe(false);
      expect(forgetDiffEditor({ getId: () => "x", getModifiedEditor: () => { throw new Error("disposed"); } } as never)).toBe(false);
      const { svc, diff } = service();
      delete (svc as Partial<typeof svc>)._onDiffEditorRemove;
      expect(forgetDiffEditor(diff as never)).toBe(false);
      expect(Object.keys(svc._diffEditors)).toEqual(["d1", "d2"]);
    });
    it("the bundled Monaco still lists diff editors by id with a remove event and no remove method (a change fails here first)", () => {
      const root = new URL("../../../node_modules/monaco-editor/esm/vs/", import.meta.url);
      const svc = readFileSync(new URL("editor/browser/services/abstractCodeEditorService.js", root), "utf8");
      expect(svc).toContain("this._diffEditors[editor.getId()] = editor;");
      expect(svc).toContain("this._onDiffEditorRemove = this._register(new Emitter());");
      expect(svc).not.toContain("removeDiffEditor(");
      const widget = readFileSync(new URL("editor/browser/widget/codeEditor/codeEditorWidget.js", root), "utf8");
      expect(widget).toContain("this._codeEditorService = codeEditorService;");
      const keys = readFileSync(new URL("editor/standalone/browser/standaloneServices.js", root), "utf8");
      expect(keys).toContain("this._register(codeEditorService.onDiffEditorRemove(removeDiffEditor));");
    });
  });

  describe("the editor worker's line diff (workerLineDiff, quick-diff bars)", () => {
    const withService = (svc: unknown) => ({ invokeWithinContext: (fn: (a: { get(id: unknown): unknown }) => unknown) => fn({ get: (id) => (id === IEditorWorkerService ? svc : undefined) }) }) as never;
    const uri = (s: string) => ({ toString: () => s }) as never;
    it("asks the worker with the diff editor's algorithm, whitespace counted, and maps its changes", async () => {
      const calls: unknown[][] = [];
      const svc = {
        computeDiff: async (...a: unknown[]) => {
          calls.push(a);
          return { quitEarly: false, changes: [{ original: { startLineNumber: 3, endLineNumberExclusive: 4 }, modified: { startLineNumber: 3, endLineNumberExclusive: 6 } }] };
        },
      };
      const a = uri("base"), b = uri("tab");
      expect(await workerLineDiff(withService(svc), a, b, 800)).toEqual([{ original: { start: 3, endExclusive: 4 }, modified: { start: 3, endExclusive: 6 } }]);
      expect(calls).toEqual([[a, b, { ignoreTrimWhitespace: false, maxComputationTimeMs: 800, computeMoves: false }, "advanced"]]);
    });
    it("no answer when the worker gave up, has no models, or Monaco's internals are not there", async () => {
      expect(await workerLineDiff(withService({ computeDiff: async () => ({ quitEarly: true, changes: [] }) }), uri("a"), uri("b"))).toBeUndefined();
      expect(await workerLineDiff(withService({ computeDiff: async () => null }), uri("a"), uri("b"))).toBeUndefined();
      expect(await workerLineDiff(withService(undefined), uri("a"), uri("b"))).toBeUndefined();
      expect(await workerLineDiff({} as never, uri("a"), uri("b"))).toBeUndefined();
      expect(await workerLineDiff({ invokeWithinContext: () => { throw new Error("disposed"); } } as never, uri("a"), uri("b"))).toBeUndefined();
    });
    it("a worker that never answers counts as given up after a while, and a late failure of it is nobody's", async () => {
      vi.useFakeTimers();
      try {
        let fail: (e: Error) => void = () => {};
        const asked = workerLineDiff(withService({ computeDiff: () => new Promise((_, reject) => { fail = reject; }) }), uri("a"), uri("b"));
        await vi.advanceTimersByTimeAsync(WORKER_ANSWER_MS);
        expect(await asked).toBeUndefined();
        fail(new Error("worker gone"));
        await vi.advanceTimersByTimeAsync(0);
        expect(vi.getTimerCount()).toBe(0);
        // An answer in time leaves no timer behind.
        await workerLineDiff(withService({ computeDiff: async () => null }), uri("a"), uri("b"));
        expect(vi.getTimerCount()).toBe(0);
      } finally {
        vi.useRealTimers();
      }
    });
    it("the bundled Monaco still has the service, its computeDiff(original, modified, options, algorithm) and the shape it answers in", () => {
      const root = new URL("../../../node_modules/monaco-editor/esm/vs/", import.meta.url);
      expect(readFileSync(new URL("editor/common/services/editorWorker.js", root), "utf8")).toContain("export const IEditorWorkerService = createDecorator('editorWorkerService');");
      const svc = readFileSync(new URL("editor/browser/services/editorWorkerService.js", root), "utf8");
      expect(svc).toContain("async computeDiff(original, modified, options, algorithm) {");
      expect(svc).toContain("quitEarly: result.quitEarly,");
      expect(svc).toContain("new DetailedLineRangeMapping(new LineRange(c[0], c[1]), new LineRange(c[2], c[3])");
      const range = readFileSync(new URL("editor/common/core/lineRange.js", root), "utf8");
      expect(range).toContain("constructor(startLineNumber, endLineNumberExclusive) {");
      const widget = readFileSync(new URL("editor/browser/widget/codeEditor/codeEditorWidget.js", root), "utf8");
      expect(widget).toContain("invokeWithinContext(fn) {");
    });
  });
});
