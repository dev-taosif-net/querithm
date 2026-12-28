// Monaco models are created once per tab and disposed on close (§12). Editor instances are shared: one per
// visible Dockview group (normally one), and switching tabs calls setModel() — never one Monaco per tab.
import { applyMonacoTheme, initMonaco, isMonacoReady, monaco } from "./monaco";
import { semanticWanted, setPaletteChangeHook } from "./themeState";
import { setSemanticEnabled } from "./semanticTokens";
import { bindSuggestDetails, clearSemanticTokens, detailsVisibleKey, setOpenSuggestDetails, suggestDetailsStorage } from "./monacoInternals";
import { useSettings } from "../store/settings";
import { createOverflowHost, pruneOverflowHost } from "./overflowHost";
import { installTextDrop } from "./textDrop";
import { languageOf } from "../engines";
import { fontOptions, onFontsApplied } from "../app/fontEffects";
import { installFontWheel } from "../app/fontWheel";
import type { Engine } from "../ipc/contract";

// V7 (docs/app-themes §4.3): semantic tokens already drawn hold color ids of the previous palette; drop them on every
// palette change (the provider is asked again and paints them in the new colors).
setPaletteChangeHook(() => {
  for (const m of monaco.editor.getModels()) clearSemanticTokens(m);
});

const models = new Map<string, monaco.editor.ITextModel>();
const tabOfModel = new Map<string, string>();
/** Model key → the tab it belongs to, for models that are not a tab's own (a notebook's cells, Phase C3). */
const ownerOfModel = new Map<string, string>();
const viewStates = new Map<string, monaco.editor.ICodeEditorViewState | null>();
type EditorEntry = {
  editor: monaco.editor.IStandaloneCodeEditor; host: HTMLDivElement; overflow: HTMLDivElement; tabId?: string; readOnly?: boolean; compact?: boolean;
  /** Takes the host off the Ctrl+wheel font surfaces (src/app/fontWheel.ts), when the editor is disposed. */
  offWheel: () => void;
};
const editors = new Map<string, EditorEntry>();
// The editor lent to a dialog before any query tab exists: the first group takes it over instead of creating another.
let spare: { entry: EditorEntry; borrowed: boolean } | undefined;
const contentListeners = new Set<(tabId: string, model: monaco.editor.ITextModel) => void>();
const disposeListeners = new Set<(key: string) => void>();
const editorCreated = new Set<(editor: monaco.editor.IStandaloneCodeEditor) => void>();

/** The Monaco language of an engine's dialect; a tab without a connection uses the default engine's. */
export function languageFor(engine: Engine | null | undefined) {
  return languageOf(engine);
}

export function getModel(tabId: string): monaco.editor.ITextModel | undefined {
  return models.get(tabId);
}

/**
 * A model per tab, created once. `owner`: the tab a model that is not the tab's own belongs to (a notebook cell's model
 * is keyed by the cell and owned by the notebook tab): completion and diagnostics then read that tab's connection.
 */
export function createModel(tabId: string, text: string, language: string, owner?: string): monaco.editor.ITextModel {
  initMonaco();
  const existing = models.get(tabId);
  if (existing) return existing;
  if (owner) ownerOfModel.set(tabId, owner);
  const uri = monaco.Uri.parse(`inmemory://querithm/${tabId}.sql`);
  const model = monaco.editor.createModel(text, language, uri);
  model.updateOptions({ tabSize: 4, insertSpaces: true });
  models.set(tabId, model);
  tabOfModel.set(uri.toString(), tabId);
  model.onDidChangeContent(() => contentListeners.forEach((l) => l(tabId, model)));
  return model;
}

export function setModelLanguage(tabId: string, language: string) {
  const m = models.get(tabId);
  if (m && m.getLanguageId() !== language) monaco.editor.setModelLanguage(m, language);
}

export function disposeModel(tabId: string) {
  const m = models.get(tabId);
  if (!m) return;
  for (const e of editors.values()) if (e.editor.getModel() === m) e.editor.setModel(null);
  // A diff editor showing the tab's model (Compare with server's right side) lets go of it first: a diff editor whose
  // model is disposed under it reports an error (Monaco's "TextModel got disposed before DiffEditorWidget model got reset").
  // Matched by its inner editors: a diff editor Monaco still lists after its dispose (openDiffEditor takes ours off the
  // list; one its internals kept) still answers getModel() with the old pair while setModel throws, and a disposed inner
  // editor has let go of its model.
  for (const d of monaco.editor.getDiffEditors()) {
    if (d.getModifiedEditor().getModel() === m || d.getOriginalEditor().getModel() === m) d.setModel(null);
  }
  tabOfModel.delete(m.uri.toString());
  ownerOfModel.delete(tabId);
  models.delete(tabId);
  viewStates.delete(tabId);
  m.dispose();
  disposeListeners.forEach((l) => l(tabId));
}

export function tabIdOfModel(model: monaco.editor.ITextModel | null): string | undefined {
  return model ? tabOfModel.get(model.uri.toString()) : undefined;
}

/** The tab a model key belongs to: itself for a tab's own model, the notebook for a cell's. */
export function modelOwner(key: string | undefined): string | undefined {
  return key ? (ownerOfModel.get(key) ?? key) : undefined;
}

export function onModelContent(l: (tabId: string, model: monaco.editor.ITextModel) => void) {
  contentListeners.add(l);
  return () => contentListeners.delete(l);
}

/** A model went away (a closed tab, a deleted notebook cell): `key` is its docId for the sidecar's caches (M12). */
export function onModelDisposed(l: (key: string) => void) {
  disposeListeners.add(l);
  return () => disposeListeners.delete(l);
}

export function onEditorCreated(l: (editor: monaco.editor.IStandaloneCodeEditor) => void) {
  editorCreated.add(l);
  for (const e of editors.values()) l(e.editor);
  return () => editorCreated.delete(l);
}

function editorOptions(): monaco.editor.IStandaloneEditorConstructionOptions {
  const s = useSettings.getState();
  // CTE names and schema prefixes are colored only by a palette that has colors for them (Default): the provider
  // (switched by createEntry and refreshEditorOptions) and the editor option go together. The option is global
  // configuration, so every editor follows it.
  const semantic = semanticWanted();
  return {
    automaticLayout: true,
    // Family, size, weight and line height as last applied (src/app/fontEffects.ts), never a stack of its own.
    ...fontOptions(),
    minimap: { enabled: s.minimap && !s.reducedDecorations, renderCharacters: false, scale: 1 },
    wordWrap: s.wordWrap ? "on" : "off",
    glyphMargin: true,
    folding: true,
    foldingStrategy: "auto",
    showFoldingControls: "mouseover",
    renderLineHighlight: s.reducedDecorations ? "none" : "all",
    scrollBeyondLastLine: false,
    smoothScrolling: false,
    cursorSmoothCaretAnimation: "off",
    occurrencesHighlight: s.reducedDecorations ? "off" : "singleFile",
    // No tint on other copies of the selected text: with equal lines it looked like they were selected too, while Run
    // (rightly) runs only the selection.
    selectionHighlight: false,
    // A box around a bracket and its partner only with the cursor beside one. "always", Monaco's default, also boxes the
    // pair around the cursor: the `(` of an INSERT's column list then looked selected with its first column.
    matchBrackets: "near",
    bracketPairColorization: { enabled: !s.reducedDecorations },
    // snippetsPreventQuickSuggestions: typing over a snippet placeholder (e.g. `table_name`) must still suggest.
    // selectionMode "never": a list that opens by itself while typing has no row focused, so Enter always starts a new
    // line (owner report 2026-12-14: Enter inserted the first item: an alias, a re-cased keyword, a snippet). Tab accepts
    // the top row (providers.ts TAB_ACCEPTS_TOP_ROW), an arrow key focuses a row for Enter. A Ctrl+Space list still
    // focuses its first row and takes Enter.
    suggest: { showStatusBar: true, preview: false, showWords: false, insertMode: "replace", filterGraceful: true, snippetsPreventQuickSuggestions: false, selectionMode: "never" },
    quickSuggestions: { other: true, comments: false, strings: false },
    suggestOnTriggerCharacters: true,
    // "smart": in a list that opened by itself Enter accepts only an item that changes the text; otherwise it starts a
    // new line. With "on", an item equal to what was typed (a keyword typed in full, the "Loading schema…" row) took
    // Enter and nothing happened. A list opened with Ctrl+Space still accepts on Enter. With selectionMode "never" an
    // auto list's row is focused only by the user (an arrow key), so this applies to that row.
    acceptSuggestionOnEnter: "smart",
    tabCompletion: "on",
    wordBasedSuggestions: "off",
    fixedOverflowWidgets: true,
    // Monaco's drop inserts `name$0` in the standalone editor; installTextDrop (textDrop.ts) handles drops instead.
    dropIntoEditor: { enabled: false },
    padding: { top: 8 },
    // Ctrl+F overlays the find widget; don't push the query down to make room for it.
    find: { addExtraSpaceOnTop: false },
    scrollbar: { verticalScrollbarSize: 10, horizontalScrollbarSize: 10, useShadows: false },
    stickyScroll: { enabled: !s.reducedDecorations },
    "semanticHighlighting.enabled": semantic,
    contextmenu: true,
    multiCursorModifier: "alt",
    unicodeHighlight: { ambiguousCharacters: false, invisibleCharacters: false },
  };
}

/** A notebook cell (Phase C3): the shared editor without minimap, sticky scroll or extra margins; it grows with the text. */
function compactOptions(): monaco.editor.IEditorOptions {
  return {
    ...editorOptions(),
    minimap: { enabled: false },
    stickyScroll: { enabled: false },
    glyphMargin: false,
    folding: false,
    // No line numbers: the cell's text then sits where its static form shows it (errors still mark their line).
    lineNumbers: "off",
    lineDecorationsWidth: 10,
    padding: { top: 6, bottom: 6 },
    scrollbar: { vertical: "hidden", horizontalScrollbarSize: 8, useShadows: false, alwaysConsumeMouseWheel: false },
    overviewRulerLanes: 0,
    renderLineHighlight: "none",
  };
}

/**
 * Applies settings to every live editor. The semantic provider is switched first, also with no editor open: it is
 * module state, and left on it would keep re-registering for every schema change and keep tokens of a palette not shown.
 */
export function refreshEditorOptions() {
  setSemanticEnabled(semanticWanted());
  for (const e of editors.values()) e.editor.updateOptions(e.compact ? compactOptions() : editorOptions());
  spare?.entry.editor.updateOptions(editorOptions());
}

/**
 * A new editor font (src/app/fontEffects.ts applyFonts, once the font has loaded): every Monaco editor takes it — the
 * shared and spare editors with all their options, and every other editor (diff, viewer, rename and schema compare
 * dialogs) with the font options — then Monaco measures its glyphs again, so the cursor and selections line up. The
 * token rules follow too: italic only in a font with a real italic face (data-editor-italic). Before Monaco has started
 * there is nothing to update: the first editor is made with the applied options.
 */
export function applyEditorFonts() {
  if (!isMonacoReady()) return;
  applyMonacoTheme();
  refreshEditorOptions();
  const font = fontOptions();
  for (const e of monaco.editor.getEditors()) e.updateOptions(font);
  for (const d of monaco.editor.getDiffEditors()) d.updateOptions(font);
  monaco.editor.remeasureFonts();
}
onFontsApplied(applyEditorFonts);

/**
 * Puts the group's shared editor into `container` showing `tabId`'s model. `compact`: the notebook cell form, swapped
 * back to the full editor when a query tab takes the editor again.
 */
export function attachEditor(groupId: string, container: HTMLElement, tabId: string, readOnly: boolean, compact = false) {
  const entry = groupEditor(groupId);
  const { editor, host } = entry;
  if (!!entry.compact !== compact) {
    editor.updateOptions(compact ? compactOptions() : editorOptions());
    entry.compact = compact;
  }
  if (entry.tabId && entry.tabId !== tabId && models.has(entry.tabId)) viewStates.set(entry.tabId, editor.saveViewState());
  if (host.parentElement !== container) container.appendChild(host);
  const model = models.get(tabId);
  if (editor.getModel() !== model) {
    editor.setModel(model ?? null);
    const vs = viewStates.get(tabId);
    if (vs) editor.restoreViewState(vs);
  }
  editor.updateOptions({ readOnly });
  entry.readOnly = readOnly;
  const moved = entry.tabId !== tabId;
  entry.tabId = tabId;
  // automaticLayout observes size changes; an explicit layout is only needed after a re-parent.
  if (moved) editor.layout();
  return editor;
}

let borrowSeq = 0;

/**
 * Lends the shared editor to a dialog (the snippet editor, §12: never a second Monaco instance): it moves into
 * `container` showing a temporary model, and `release()` returns it to where it was with the tab's model, view state
 * and read-only flag, and disposes the temporary model. With no query tab open yet, the editor is created here and
 * kept aside for the first tab's group to take over (or disposed, if a group created its own meanwhile).
 */
export function borrowEditor(container: HTMLElement, text: string, language: string) {
  const first = editors.values().next().value;
  let ownSpare = false;
  if (!first && !spare) spare = { entry: createEntry(), borrowed: false };
  if (!first && spare) {
    spare.borrowed = true;
    ownSpare = true;
  }
  const entry = first ?? spare!.entry;
  const { editor, host } = entry;
  const parent = host.parentElement;
  const previous = editor.getModel();
  const view = previous ? editor.saveViewState() : null;
  const temp = monaco.editor.createModel(text, language, monaco.Uri.parse(`inmemory://querithm/__borrowed-${++borrowSeq}.sql`));
  container.appendChild(host);
  editor.setModel(temp);
  editor.updateOptions({ readOnly: false });
  editor.layout();
  let released = false;
  return {
    editor,
    getValue: () => temp.getValue(),
    release() {
      if (released) return;
      released = true;
      if (parent) parent.appendChild(host);
      else host.remove();
      if (editor.getModel() === temp) {
        editor.setModel(previous && !previous.isDisposed() ? previous : null);
        if (view && previous && !previous.isDisposed()) editor.restoreViewState(view);
      }
      editor.updateOptions({ readOnly: entry.readOnly ?? false });
      temp.dispose();
      if (ownSpare && spare?.entry === entry) {
        spare.borrowed = false;
        // A group created its own editor while this one was lent out: one is enough.
        if (editors.size > 0) disposeSpare();
        return;
      }
      editor.layout();
    },
  };
}

function disposeSpare() {
  if (!spare) return;
  spare.entry.editor.dispose();
  spare.entry.offWheel();
  spare.entry.host.remove();
  spare.entry.overflow.remove();
  spare = undefined;
}

function groupEditor(groupId: string) {
  let entry = editors.get(groupId);
  if (!entry) {
    if (spare && !spare.borrowed) {
      entry = spare.entry;
      spare = undefined;
    } else entry = createEntry();
    editors.set(groupId, entry);
  }
  return entry;
}

function createEntry(): EditorEntry {
  initMonaco();
  const host = document.createElement("div");
  host.style.position = "absolute";
  host.style.inset = "0";
  // Linux webviews paste the primary selection (text last highlighted in any app) on middle-click; in a script
  // that is about to run that inserts stray text, so the release is swallowed before the webview acts on it.
  const noPrimaryPaste = (e: MouseEvent) => {
    if (e.button === 1) e.preventDefault();
  };
  host.addEventListener("mouseup", noPrimaryPaste, true);
  host.addEventListener("auxclick", noPrimaryPaste, true);
  // Ctrl+wheel: the editor font one size larger or smaller (src/app/fontWheel.ts), before Monaco sees the wheel.
  const offWheel = installFontWheel(host, "editor");
  const overflow = createOverflowHost(document);
  setSemanticEnabled(semanticWanted());
  const editor = monaco.editor.create(host, { ...editorOptions(), overflowWidgetsDomNode: overflow });
  // After the new view is in place: what the views before it left in the overflow host goes (pruneOverflowHost).
  editor.onDidChangeModel(() => pruneOverflowHost(overflow));
  installTextDrop(editor, host);
  bindDetailsOnce(editor);
  editorCreated.forEach((l) => l(editor));
  return { editor, host, overflow, offWheel };
}

let detailsBound = false;
/**
 * The suggest list's details pane (a table's columns and types, as the hover shows them) follows the suggestDetails
 * setting, and Ctrl+Space in the list changes the setting. Bound once, at the first query editor: Monaco's storage is
 * one service for every editor, and only made once an editor exists (reading it earlier would start all of Monaco's
 * services at app start).
 */
function bindDetailsOnce(editor: monaco.editor.ICodeEditor) {
  if (detailsBound) return;
  const storage = suggestDetailsStorage(editor);
  if (!storage) return;
  let binding: ReturnType<typeof bindSuggestDetails>;
  try {
    binding = bindSuggestDetails(
      storage,
      () => useSettings.getState().suggestDetails,
      // Any change Monaco makes counts as the user's choice: Ctrl+Space, the status bar's Show More / Show Less, and
      // Ctrl+/ (toggleExplainMode), which opens a hidden pane first.
      (shown) => {
        if (useSettings.getState().suggestDetails !== shown) useSettings.getState().set({ suggestDetails: shown });
      },
      (shown) => labels.forEach((set) => set(shown)),
    );
  } catch (e) {
    // Monaco's storage refused the write: the pane keeps Monaco's default (hidden until Ctrl+Space); tried again at the
    // next editor. Never fails the editor being made.
    console.error("binding the suggest details pane failed", e);
    return;
  }
  detailsBound = true;
  // The saved value arrives after the first editor on a cold start; a change on the Settings page applies at once.
  useSettings.subscribe((s, prev) => {
    if (s.suggestDetails === prev.suggestDetails) return;
    try {
      // A list open now shows or hides its pane at once (its widget's own toggle, which writes the storage too); the
      // storage alone would change it only at the next list. The storage is one for every editor: one toggle does.
      for (const e of monaco.editor.getEditors()) if (setOpenSuggestDetails(e, s.suggestDetails, binding.shown())) break;
      binding.apply();
    } catch (e) {
      console.error("applying the suggest details setting failed", e);
    }
  });
  // Every editor's "Show More / Show Less" label (query tabs, notebook cells, dialogs): the storage is shared, the label
  // is per editor.
  const shown = () => binding.shown();
  for (const e of monaco.editor.getEditors()) followDetailsLabel(e, shown);
  if (typeof monaco.editor.onDidCreateEditor === "function") monaco.editor.onDidCreateEditor((e) => followDetailsLabel(e, shown));
}

/** Label setters of the editors whose suggest widget exists (detailsVisibleKey), dropped when the editor goes. */
const labels = new Map<monaco.editor.ICodeEditor, (shown: boolean) => void>();
/**
 * At the editor's first text focus (before it can show a list; not at creation, so no editor's widget is made at
 * start-up), its suggest widget is made and its label key set to the storage's state; later changes go to every label.
 */
function followDetailsLabel(editor: monaco.editor.ICodeEditor, shown: () => boolean) {
  if (typeof editor.onDidFocusEditorText !== "function") return;
  const attach = () => {
    if (labels.has(editor)) return true;
    const set = detailsVisibleKey(editor);
    if (!set) return false; // tried again at the next focus
    set(shown());
    labels.set(editor, set);
    editor.onDidDispose(() => labels.delete(editor));
    return true;
  };
  // An editor that has the focus already (the binding came with a later editor) is not waited for.
  if (editor.hasTextFocus?.() && attach()) return;
  const sub = editor.onDidFocusEditorText(() => {
    if (attach()) sub.dispose();
  });
}

export function editorForTab(tabId: string): monaco.editor.IStandaloneCodeEditor | undefined {
  for (const e of editors.values()) if (e.tabId === tabId) return e.editor;
  return undefined;
}

/** The element an editor's overflow widgets (its suggest list) live in; undefined for an editor this module did not make. */
export function overflowHostOf(editor: monaco.editor.ICodeEditor): HTMLElement | undefined {
  for (const e of editors.values()) if (e.editor === editor) return e.overflow;
  return spare?.entry.editor === editor ? spare.entry.overflow : undefined;
}

export function focusedEditor(): monaco.editor.IStandaloneCodeEditor | undefined {
  for (const e of editors.values()) if (e.editor.hasTextFocus()) return e.editor;
  return undefined;
}

/**
 * The editor a command acts on: the focused one, else the tab's own, else the one a notebook's cell in front borrows (a
 * click on a toolbar button takes the focus off the cell). A cell that is not on screen has none.
 */
export function commandEditor(tabId: string | undefined): monaco.editor.IStandaloneCodeEditor | undefined {
  const own = focusedEditor() ?? (tabId ? editorForTab(tabId) : undefined);
  if (own || !tabId) return own;
  for (const e of editors.values()) if (e.tabId && e.host.isConnected && modelOwner(e.tabId) === tabId) return e.editor;
  return undefined;
}

export function disposeGroupEditor(groupId: string) {
  const e = editors.get(groupId);
  if (!e) return;
  e.editor.dispose();
  e.offWheel();
  e.host.remove();
  e.overflow.remove();
  editors.delete(groupId);
}

export function allEditors() {
  return [...editors.values()].map((e) => e.editor);
}

/** Text to run: the selection if any, else everything; lineOffset maps server line numbers back (§10 step 3). */
export function executableText(tabId: string): { sql: string; lineOffset: number; isSelection: boolean } {
  const model = models.get(tabId);
  if (!model) return { sql: "", lineOffset: 1, isSelection: false };
  const editor = editorForTab(tabId);
  const sel = editor?.getSelection();
  if (editor && sel && !sel.isEmpty() && editor.getModel() === model) {
    return { sql: model.getValueInRange(sel), lineOffset: sel.startLineNumber, isSelection: true };
  }
  return { sql: model.getValue(), lineOffset: 1, isSelection: false };
}
