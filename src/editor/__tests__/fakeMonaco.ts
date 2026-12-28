// A minimal in-memory stand-in for the Monaco API surface that editors.ts / providers.ts / editorActions.ts use, so the
// glue code is tested without loading the real editor (which needs a browser layout engine).
import { vi } from "vitest";

export interface Pos { lineNumber: number; column: number }

export class FakeRange {
  constructor(public startLineNumber: number, public startColumn: number, public endLineNumber: number, public endColumn: number) {}
  isEmpty() { return this.startLineNumber === this.endLineNumber && this.startColumn === this.endColumn; }
}

export class FakeModel {
  disposed = false;
  version = 1;
  listeners: Array<() => void> = [];
  options: unknown;
  constructor(public text: string, public lang: string, public uri: { toString(): string }) {}
  getValue() { return this.text; }
  getValueLength() { return this.text.length; }
  getEOL() { return this.text.includes("\r\n") ? "\r\n" : "\n"; }
  getLanguageId() { return this.lang; }
  getVersionId() { return this.version; }
  isDisposed() { return this.disposed; }
  updateOptions(o: unknown) { this.options = o; }
  dispose() { this.disposed = true; }
  getLineContent(n: number) { return this.text.split("\n")[n - 1] ?? ""; }
  /** The word at a position, its end included, by the SQL languages' rule: no quote, bracket, sign or blank in it. */
  getWordAtPosition(p: Pos) {
    for (const w of this.getLineContent(p.lineNumber).matchAll(/[^`~!%^&*()\-=+[{\]}\\|;:'",.<>/?\s]+/g)) {
      if (w.index + 1 <= p.column && p.column <= w.index + w[0].length + 1) return { word: w[0], startColumn: w.index + 1, endColumn: w.index + w[0].length + 1 };
    }
    return null;
  }
  getOffsetAt(p: Pos) {
    const lines = this.text.split("\n");
    let off = 0;
    for (let i = 0; i < p.lineNumber - 1; i++) off += lines[i].length + 1;
    return off + p.column - 1;
  }
  getPositionAt(offset: number): Pos {
    const before = this.text.slice(0, offset).split("\n");
    return { lineNumber: before.length, column: before[before.length - 1].length + 1 };
  }
  getValueInRange(r: FakeRange) {
    return this.text.slice(this.getOffsetAt({ lineNumber: r.startLineNumber, column: r.startColumn }), this.getOffsetAt({ lineNumber: r.endLineNumber, column: r.endColumn }));
  }
  getFullModelRange() {
    const lines = this.text.split("\n");
    return new FakeRange(1, 1, lines.length, lines[lines.length - 1].length + 1);
  }
  onDidChangeContent(cb: () => void) { this.listeners.push(cb); return { dispose() {} }; }
  setValue(text: string) { this.text = text; this.version++; this.listeners.forEach((l) => l()); }
}

/** Adds a listener whose dispose really removes it. */
function listen<T>(set: Set<T>, cb: T) {
  set.add(cb);
  return { dispose: () => void set.delete(cb) };
}

export class FakeEditor {
  model: FakeModel | null = null;
  position: Pos | null = { lineNumber: 1, column: 1 };
  selection: FakeRange | null = null;
  /** How many cursors the editor has. */
  selections = 1;
  getSelections() { return this.selection || this.selections > 1 ? Array.from({ length: this.selections }, () => this.selection) : null; }
  focus = false;
  disposed = false;
  edits: Array<{ source: string; edits: Array<{ range: unknown; text: string }> }> = [];
  options: Record<string, unknown> = {};
  contentCbs = new Set<(e: unknown) => void>();
  modelCbs = new Set<() => void>();
  disposeCbs = new Set<() => void>();
  onDidDispose(cb: () => void) { return listen(this.disposeCbs, cb); }
  triggered: string[] = [];
  actions: Array<{ id: string; label: string; precondition?: string; contextMenuGroupId?: string; run: (ed: FakeEditor) => void }> = [];
  addAction(a: FakeEditor["actions"][number]) { this.actions.push(a); return { dispose() {} }; }
  /** Context keys made with createContextKey, by name. */
  keys = new Map<string, unknown>();
  createContextKey(name: string, value: unknown) { this.keys.set(name, value); return { set: (v: unknown) => void this.keys.set(name, v), reset: () => void this.keys.set(name, value), get: () => this.keys.get(name) }; }
  undoStops = 0;
  suggestVisible = false;
  /** A row of the open list is focused (Ctrl+Space or an arrow key in an auto list). */
  suggestFocused = false;
  /** The open list was asked for with Ctrl+Space (SuggestModel State.Manual) rather than opened by itself. */
  suggestManual = false;
  _contextKeyService = { getContextKeyValue: (k: string) => (k === "suggestWidgetVisible" ? this.suggestVisible : k === "suggestWidgetHasFocusedSuggestion" ? this.suggestFocused : undefined) };
  getContribution(id: string) {
    if (id !== "editor.contrib.suggestController") return null;
    const state = !this.suggestVisible ? 0 : this.suggestManual ? 1 : 2;
    // SuggestModel.trigger: what Monaco itself calls to re-ask the providers for an open list (retrigger keeps it shown).
    return { model: { state, trigger: (o: unknown) => { this.triggered.push("suggestModel:trigger"); this.triggerArgs.push(o); } } };
  }
  layout = vi.fn();
  createDecorationsCollection = vi.fn(() => ({ set: vi.fn(), clear: vi.fn() }));
  /** The `.monaco-editor` element: only its attributes (the tests run without a DOM). */
  attrs = new Map<string, string>();
  dom = { setAttribute: (k: string, v: string) => void this.attrs.set(k, v), removeAttribute: (k: string) => void this.attrs.delete(k), hasAttribute: (k: string) => this.attrs.has(k) };
  getDomNode() { return this.dom; }
  selectionCbs = new Set<(e: unknown) => void>();
  onDidChangeCursorSelection(cb: (e: unknown) => void) { this.selectionCbs.add(cb); return { dispose: () => void this.selectionCbs.delete(cb) }; }
  mouseUpCbs = new Set<(e: unknown) => void>();
  onMouseUp(cb: (e: unknown) => void) { return listen(this.mouseUpCbs, cb); }
  mouseDownCbs = new Set<(e: unknown) => void>();
  onMouseDown(cb: (e: unknown) => void) { return listen(this.mouseDownCbs, cb); }
  scrollCbs = new Set<(e: unknown) => void>();
  onDidScrollChange(cb: (e: unknown) => void) { return listen(this.scrollCbs, cb); }
  layoutCbs = new Set<(e: unknown) => void>();
  onDidLayoutChange(cb: (e: unknown) => void) { return listen(this.layoutCbs, cb); }
  blurCbs = new Set<() => void>();
  onDidBlurEditorWidget(cb: () => void) { return listen(this.blurCbs, cb); }
  /** Content widgets shown (addContentWidget), by id. */
  widgets = new Map<string, { getId(): string; getDomNode(): unknown; getPosition(): unknown }>();
  addContentWidget(w: { getId(): string; getDomNode(): unknown; getPosition(): unknown }) { this.widgets.set(w.getId(), w); }
  removeContentWidget(w: { getId(): string }) { this.widgets.delete(w.getId()); }
  layoutContentWidget = vi.fn();
  /** The view: 20 px lines from the top of the editor, `viewHeight` tall, scrolled by `scrollTop`. */
  viewHeight = 400;
  scrollTop = 0;
  getScrolledVisiblePosition(p: Pos) { return { top: (p.lineNumber - 1) * 20 - this.scrollTop, left: (p.column - 1) * 8, height: 20 }; }
  getLayoutInfo() { return { height: this.viewHeight, horizontalScrollbarHeight: 0 }; }
  /** Listeners still registered, of every kind (a disposed editor or feature leaves none of its own). */
  liveListeners() {
    return [this.contentCbs, this.modelCbs, this.mouseUpCbs, this.mouseDownCbs, this.scrollCbs, this.layoutCbs, this.blurCbs, this.keyDownCbs, this.selectionCbs, this.languageCbs].reduce((n, s) => n + s.size, 0);
  }
  cursorPositionCbs: Array<(e: unknown) => void> = [];
  onDidChangeCursorPosition(cb: (e: unknown) => void) { this.cursorPositionCbs.push(cb); return { dispose() {} }; }
  constructor(public host: unknown, public opts: Record<string, unknown>) {}
  getModel() { return this.model; }
  setModel(m: FakeModel | null) { this.model = m; this.modelCbs.forEach((c) => c()); }
  saveViewState() { return { saved: this.model?.uri.toString() }; }
  restoreViewState = vi.fn();
  updateOptions(o: Record<string, unknown>) { Object.assign(this.options, o); }
  getRawOptions() { return { ...this.opts, ...this.options }; }
  getTargetAtClientPoint(): { position: Pos } | null { return null; }
  setPosition(p: Pos) { this.position = p; }
  getPosition() { return this.position; }
  getSelection() { return this.selection; }
  hasTextFocus() { return this.focus; }
  dispose() { this.disposed = true; [...this.disposeCbs].forEach((cb) => cb()); }
  executeEdits(source: string, edits: Array<{ range: unknown; text: string }>) { this.edits.push({ source, edits }); return true; }
  pushUndoStop() { this.undoStops++; }
  triggerArgs: unknown[] = [];
  /** Actions `trigger` refused on their precondition, as Monaco's EditorAction does (common/editorAction.js). */
  refused: string[] = [];
  trigger(source: string, id: string, args?: unknown) {
    // editor.action.triggerSuggest's precondition holds `!suggestWidgetVisible` (suggestController.js TriggerSuggestAction).
    if (id === "editor.action.triggerSuggest" && this.suggestVisible) { this.refused.push(`${source}:${id}`); return; }
    this.triggered.push(`${source}:${id}`); this.triggerArgs.push(args);
  }
  keyDownCbs = new Set<(e: any) => void>();
  onKeyDown(cb: (e: any) => void) { return listen(this.keyDownCbs, cb); }
  /** Simulates a key typed in the editor (Monaco's KeyCode numbers). */
  pressKey(keyCode: number) { this.keyDownCbs.forEach((cb) => cb({ keyCode })); }
  onDidChangeModelContent(cb: (e: unknown) => void) { return listen(this.contentCbs, cb); }
  onDidChangeModel(cb: () => void) { return listen(this.modelCbs, cb); }
  languageCbs = new Set<() => void>();
  onDidChangeModelLanguage(cb: () => void) { return listen(this.languageCbs, cb); }
}

/** A diff editor: only what the font update touches. */
/**
 * As Monaco 0.52's diff editor: a disposed one stays in getDiffEditors() and still answers getModel() with its last pair,
 * its inner editors have let go of their models, and setModel throws ("InstantiationService has been disposed").
 */
export class FakeDiffEditor {
  options: Record<string, unknown> = {};
  model: { original: unknown; modified: unknown } | null = null;
  disposed = false;
  constructor(public host: unknown, public opts: Record<string, unknown>) {}
  updateOptions(o: Record<string, unknown>) { Object.assign(this.options, o); }
  getModel() { return this.model; }
  setModel(m: { original: unknown; modified: unknown } | null) {
    if (this.disposed) throw new Error("InstantiationService has been disposed");
    this.model = m;
  }
  getModifiedEditor() { return { getModel: () => (this.disposed ? null : this.model?.modified ?? null) }; }
  getOriginalEditor() { return { getModel: () => (this.disposed ? null : this.model?.original ?? null) }; }
  dispose() { this.disposed = true; }
}

export function makeFakeMonaco() {
  const created: FakeEditor[] = [];
  const diffs: FakeDiffEditor[] = [];
  const models: FakeModel[] = [];
  const providers: Record<string, Record<string, any>> = {};
  const reg = (kind: string) => (lang: string, p: unknown) => { (providers[lang] ??= {})[kind] = p; return { dispose() {} }; };
  const commands: Record<string, (...a: any[]) => void> = {};
  const monaco = {
    Uri: { parse: (s: string) => ({ toString: () => s }) },
    Range: FakeRange,
    KeyCode: { Tab: 2, Enter: 3, Escape: 9, PageUp: 11, PageDown: 12, UpArrow: 16, DownArrow: 18, KeyC: 33, KeyK: 41, KeyU: 51 },
    KeyMod: { CtrlCmd: 2048, chord: (a: number, b: number) => a | (b << 16) },
    MarkerSeverity: { Error: 8, Warning: 4, Info: 2 },
    editor: {
      CursorChangeReason: { NotSet: 0, ContentFlush: 1, RecoverFromMarkers: 2, Explicit: 3 },
      createModel: vi.fn((text: string, lang: string, uri: { toString(): string }) => { const m = new FakeModel(text, lang, uri); models.push(m); return m; }),
      create: vi.fn((host: unknown, opts: Record<string, unknown>) => { const e = new FakeEditor(host, opts); created.push(e); return e; }),
      setModelLanguage: vi.fn((m: FakeModel, l: string) => { m.lang = l; }),
      getEditors: () => created,
      createDiffEditor: vi.fn((host: unknown, opts: Record<string, unknown>) => { const d = new FakeDiffEditor(host, opts); diffs.push(d); return d; }),
      getDiffEditors: () => diffs,
      getModels: vi.fn(() => models),
      setModelMarkers: vi.fn(),
      registerCommand: vi.fn((id: string, fn: (...a: any[]) => void) => { commands[id] = fn; }),
      addKeybindingRule: vi.fn(() => ({ dispose() {} })),
      defineTheme: vi.fn(),
      setTheme: vi.fn(),
      remeasureFonts: vi.fn(),
    },
    languages: {
      CompletionItemKind: { Keyword: 1, Struct: 2, Interface: 3, Field: 4, Method: 5, Function: 6, Variable: 7, Property: 8, Module: 9, Folder: 10, Reference: 11, Class: 12, Snippet: 13, TypeParameter: 14, Event: 15, Value: 16, EnumMember: 17, Constructor: 18, Text: 0, Issue: 26 },
      CompletionItemInsertTextRule: { KeepWhitespace: 1, InsertAsSnippet: 4 },
      CompletionTriggerKind: { Invoke: 0, TriggerCharacter: 1, TriggerForIncompleteCompletions: 2 },
      FoldingRangeKind: { Comment: "comment", Region: "region" },
      DocumentHighlightKind: { Text: 0, Read: 1, Write: 2 },
      CodeActionKind: { RefactorRewrite: "refactor.rewrite", QuickFix: "quickfix" },
      register: vi.fn(),
      setMonarchTokensProvider: vi.fn(),
      setLanguageConfiguration: vi.fn(),
      registerCompletionItemProvider: reg("completion"),
      registerHoverProvider: reg("hover"),
      registerFoldingRangeProvider: reg("folding"),
      registerDocumentFormattingEditProvider: reg("format"),
      registerDocumentRangeFormattingEditProvider: reg("rangeFormat"),
      registerSignatureHelpProvider: reg("signature"),
      registerDocumentHighlightProvider: reg("documentHighlight"),
      registerCodeActionProvider: reg("codeAction"),
      registerDocumentRangeSemanticTokensProvider: reg("semanticTokens"),
    },
  };
  return { monaco, created, diffs, models, providers, commands };
}

export const fake = makeFakeMonaco();
