// The one place Querithm reads Monaco internals (L23): the suggest widget's visibility (and whether its list was asked
// for with Ctrl+Space), and clearing a model's semantic
// tokens (clearSemanticTokens, below). Monaco 0.52 has no public API for "is the suggest widget
// open": `editor.createContextKey` only makes keys, and no event reports the widget's visibility. Tier-2 completion
// (providers.ts) needs it to merge late sidecar items into an open list, so this reads the editor's scoped context key
// service (`CodeEditorWidget._contextKeyService`, key `suggestWidgetVisible`). A Monaco upgrade that renames either
// makes this answer false — completion still works, late tier-2 items then wait for the next trigger — and
// __tests__/monacoInternals.test.ts fails on the bundled sources first, so the upgrade sees it. Also the suggest
// widget's "Show More" state (bindSuggestDetails, below). Also: taking a disposed diff editor off Monaco's list
// (forgetDiffEditor) and the editor worker's line diff (workerLineDiff), for the editor's quick-diff bars.
import type * as monaco from "monaco-editor";
import { IStorageService } from "monaco-editor/esm/vs/platform/storage/common/storage.js";
import { IEditorWorkerService } from "monaco-editor/esm/vs/editor/common/services/editorWorker.js";

/** The suggest widget's context key (`historyNavigationVisible` in Monaco's sources). */
export const SUGGEST_VISIBLE_KEY = "suggestWidgetVisible";

/** Whether the editor's suggest widget is showing; false when Monaco's internals are not what this build expects. */
export function suggestWidgetVisible(editor: monaco.editor.ICodeEditor): boolean {
  try {
    const svc = (editor as unknown as { _contextKeyService?: { getContextKeyValue?(k: string): unknown } })._contextKeyService;
    return typeof svc?.getContextKeyValue === "function" && svc.getContextKeyValue(SUGGEST_VISIBLE_KEY) === true;
  } catch {
    return false;
  }
}

/** Whether a row of the open suggest list is focused (Monaco's `SuggestContext.HasFocusedSuggestion`; the Tab rule's key). */
export const SUGGEST_FOCUSED_KEY = "suggestWidgetHasFocusedSuggestion";

/** Whether a row of the editor's open suggest list is focused; false when Monaco's internals are not what this build expects. */
export function suggestRowFocused(editor: monaco.editor.ICodeEditor): boolean {
  try {
    const svc = (editor as unknown as { _contextKeyService?: { getContextKeyValue?(k: string): unknown } })._contextKeyService;
    return typeof svc?.getContextKeyValue === "function" && svc.getContextKeyValue(SUGGEST_FOCUSED_KEY) === true;
  } catch {
    return false;
  }
}

/**
 * Whether the open suggest list was asked for (Ctrl+Space: SuggestModel's `State.Manual`, 1) rather than opened by
 * itself while typing (`State.Auto`, 2). Tab with no focused row (providers.ts `acceptTopSuggestion`) accepts the top row
 * of an auto list; a manual list with no focused row is a "Loading…" or "No suggestions." message, where Tab indents.
 * Read through the suggest controller (`SuggestController.model.state`); false when Monaco's internals are not what this
 * build expects (Tab then accepts, as Monaco's own command would).
 */
export function suggestListManual(editor: monaco.editor.ICodeEditor): boolean {
  try {
    const ctrl = editor.getContribution("editor.contrib.suggestController") as { model?: { state?: unknown } } | null;
    return ctrl?.model?.state === 1;
  } catch {
    return false;
  }
}

/**
 * Asks the providers again for the suggest list open now, keeping it shown and of its own kind (auto or Ctrl+Space):
 * `SuggestController.model.trigger({ auto, retrigger: true })`, the call Monaco itself makes for an open list
 * (suggestModel.js `_updateActiveSuggestSession`). `editor.action.triggerSuggest` cannot do it: its precondition holds
 * `!suggestWidgetVisible`, so `editor.trigger` refuses it while a list is open; and the controller's `triggerSuggest`
 * cancels without `retrigger`, which hides the list before the new one shows. False (nothing done) when no list is open
 * or Monaco's internals are not what this build expects.
 */
export function retriggerOpenSuggest(editor: monaco.editor.ICodeEditor): boolean {
  try {
    const ctrl = editor.getContribution("editor.contrib.suggestController") as
      { model?: { state?: unknown; trigger?(o: { auto: boolean; retrigger: boolean }): void } } | null;
    const model = ctrl?.model;
    if (typeof model?.trigger !== "function" || (model.state !== 1 && model.state !== 2)) return false;
    model.trigger({ auto: model.state === 2, retrigger: true });
    return true;
  } catch {
    return false;
  }
}

/**
 * Drops a model's applied semantic tokens (App Themes V7): they hold colour ids of the colour map they were styled with,
 * so after a palette change they would show old colours until the next request. The same call Monaco makes when semantic
 * colouring is off (viewportSemanticTokens.js), through `TextModel.tokenization` (tokenizationTextModelPart.js
 * `setSemanticTokens(tokens, isComplete)`), which the public API does not expose. A rename on upgrade makes this do
 * nothing, and __tests__/monacoInternals.test.ts fails on the bundled sources first.
 */
export function clearSemanticTokens(model: monaco.editor.ITextModel): void {
  try {
    const part = (model as unknown as { tokenization?: { setSemanticTokens?(tokens: null, isComplete: boolean): void } }).tokenization;
    if (typeof part?.setSemanticTokens === "function") part.setSemanticTokens(null, false);
  } catch {
    /* a disposed model: nothing to clear */
  }
}

/**
 * The suggest widget's "Show More" key: whether the details pane (an item's documentation: a table's columns, a column's
 * type) shows beside the list. Monaco reads it from its storage service on every render (suggestWidget.js
 * `_isDetailsVisible`), default false, and Ctrl+Space in the list flips it; the standalone storage is in memory, so the
 * choice is lost at quit.
 */
export const SUGGEST_DETAILS_KEY = "expandSuggestionDocs";
/** StorageScope.PROFILE and StorageTarget.USER, the scope and target suggestWidget.js reads and writes the key with. */
const PROFILE_SCOPE = 0;
const USER_TARGET = 0;

/** The part of Monaco's IStorageService the details binding uses. */
export interface DetailsStorage {
  getBoolean(key: string, scope: number, fallbackValue: boolean): boolean;
  store(key: string, value: boolean, scope: number, target: number): void;
  onDidChangeValue(scope: number, key: string, disposable: undefined): (listener: () => void) => { dispose(): void };
}

/**
 * The editor's storage service (the one its suggest widget reads), through the editor's instantiation service
 * (`CodeEditorWidget.invokeWithinContext`, not in the public typings). Undefined when Monaco's internals are not what
 * this build expects: the pane then keeps Monaco's own default (hidden until Ctrl+Space).
 */
export function suggestDetailsStorage(editor: monaco.editor.ICodeEditor): DetailsStorage | undefined {
  try {
    const invoke = (editor as unknown as { invokeWithinContext?(fn: (a: { get(id: unknown): unknown }) => unknown): unknown }).invokeWithinContext;
    if (typeof invoke !== "function") return undefined;
    const s = invoke.call(editor, (a) => a.get(IStorageService)) as Partial<DetailsStorage> | undefined;
    return typeof s?.getBoolean === "function" && typeof s.store === "function" && typeof s.onDidChangeValue === "function"
      ? (s as DetailsStorage)
      : undefined;
  } catch {
    return undefined;
  }
}

/**
 * Keeps the suggest details pane in step with a setting: `apply` writes the wanted state into Monaco's storage (now and
 * whenever the setting changes), and a Ctrl+Space in the list reports the new state through `onToggled`, so the choice
 * outlives the session; writes of its own are not reported there. `onChanged` hears every later change, its own writes
 * too (the editors' "Show More / Show Less" labels follow it: detailsVisibleKey; a label made later reads `shown`).
 */
export function bindSuggestDetails(
  storage: DetailsStorage, wanted: () => boolean, onToggled: (shown: boolean) => void, onChanged: (shown: boolean) => void = () => {},
) {
  let writing = false;
  const apply = () => {
    const want = wanted();
    if (storage.getBoolean(SUGGEST_DETAILS_KEY, PROFILE_SCOPE, false) === want) return;
    writing = true;
    try {
      storage.store(SUGGEST_DETAILS_KEY, want, PROFILE_SCOPE, USER_TARGET);
    } finally {
      writing = false;
    }
  };
  apply();
  const shown = () => storage.getBoolean(SUGGEST_DETAILS_KEY, PROFILE_SCOPE, false);
  const sub = storage.onDidChangeValue(PROFILE_SCOPE, SUGGEST_DETAILS_KEY, undefined)(() => {
    const now = shown();
    onChanged(now);
    if (!writing) onToggled(now);
  });
  return { apply, shown, dispose: () => sub.dispose() };
}

/**
 * The context key behind the suggest status bar's "Show More" / "Show Less" label (suggest.js
 * `SuggestContext.DetailsVisible`). Monaco sets it only in its own toggle (suggestWidget.js `toggleDetails`), never
 * from storage, so a pane opened through the storage key would still be labelled "Show More".
 */
export const SUGGEST_DETAILS_VISIBLE_KEY = "suggestWidgetDetailsVisible";

/**
 * A setter for an editor's details-visible key. The editor's suggest widget is made first (`SuggestController.widget`,
 * a WindowIdleValue that Monaco fills at the next idle moment anyway): its constructor binds the same key and resets it
 * to false, which would undo a value set before it. Undefined when Monaco's internals are not what this build expects;
 * the label then keeps Monaco's own behaviour.
 */
export function detailsVisibleKey(editor: monaco.editor.ICodeEditor): ((shown: boolean) => void) | undefined {
  try {
    const ctrl = editor.getContribution("editor.contrib.suggestController") as { widget?: { value?: unknown } } | null;
    // createContextKey is on StandaloneCodeEditor (standaloneCodeEditor.js), which a diff editor's inner editors are too.
    const make = (editor as Partial<monaco.editor.IStandaloneCodeEditor>).createContextKey;
    if (!ctrl?.widget?.value || typeof make !== "function") return undefined;
    const key = make.call(editor, SUGGEST_DETAILS_VISIBLE_KEY, false) as monaco.editor.IContextKey<boolean>;
    return (shown) => key.set(shown);
  } catch {
    return undefined;
  }
}

/**
 * Shows or hides the details pane of the editor's open suggest list now, through the widget's own toggle
 * (suggestWidget.js `toggleDetails`: it hides or shows the pane, sets the label key and writes the storage key). Writing
 * the storage key alone leaves an open list's pane as it is until the next list. `current` is the storage's state, which
 * the toggle flips. False (nothing done) when no list is open, the state already matches, or Monaco's internals are not
 * what this build expects. A pane that cannot show (no focused row) stays hidden; the caller still writes the storage.
 */
export function setOpenSuggestDetails(editor: monaco.editor.ICodeEditor, shown: boolean, current: boolean): boolean {
  if (shown === current || !suggestWidgetVisible(editor)) return false;
  try {
    const ctrl = editor.getContribution("editor.contrib.suggestController") as { widget?: { value?: { toggleDetails?(): void } } } | null;
    const widget = ctrl?.widget?.value;
    if (typeof widget?.toggleDetails !== "function") return false;
    widget.toggleDetails();
    return true;
  } catch {
    return false;
  }
}

/**
 * Takes a diff editor off Monaco's list of diff editors, as VS Code's `removeDiffEditor` does: Monaco 0.52's
 * `AbstractCodeEditorService` has `addDiffEditor` and no remove, so every closed compare stayed in
 * `monaco.editor.getDiffEditors()` with its DOM, its last models and the keybinding service's key listeners on its
 * container. Deletes it from the service's `_diffEditors` (reached through an inner editor's `_codeEditorService`, the
 * same service) and fires `_onDiffEditorRemove`, which makes the keybinding service drop its listeners. False (nothing
 * done) when Monaco's internals are not what this build expects: the editor then stays listed, as before.
 */
export function forgetDiffEditor(editor: monaco.editor.IDiffEditor): boolean {
  try {
    const svc = (editor.getModifiedEditor() as unknown as {
      _codeEditorService?: { _diffEditors?: Record<string, unknown>; _onDiffEditorRemove?: { fire(e: unknown): void } };
    })._codeEditorService;
    const list = svc?._diffEditors;
    const id = editor.getId();
    if (!list || typeof svc._onDiffEditorRemove?.fire !== "function" || list[id] !== editor) return false;
    delete list[id];
    svc._onDiffEditorRemove.fire(editor);
    return true;
  } catch {
    return false;
  }
}

/** One change of a line diff: lines of each side, `endExclusive` = start where that side has none. */
export interface LineDiff {
  original: { start: number; endExclusive: number };
  modified: { start: number; endExclusive: number };
}

/** The part of Monaco's IEditorWorkerService the quick diff uses. */
interface WorkerDiffService {
  computeDiff(original: monaco.Uri, modified: monaco.Uri, options: { ignoreTrimWhitespace: boolean; maxComputationTimeMs: number; computeMoves: boolean }, algorithm: "advanced" | "legacy"): Promise<{
    quitEarly: boolean;
    changes: { original: { startLineNumber: number; endLineNumberExclusive: number }; modified: { startLineNumber: number; endLineNumberExclusive: number } }[];
  } | null>;
}

/**
 * Two models' line diff, computed in Monaco's editor worker with the diff editor's own algorithm (`advanced`), so the
 * editor's bars and Compare with server (opened from a bar with whitespace shown) count changes alike. The worker keeps its copy of each model in step by their
 * edits, so a keystroke sends the keystroke, not the text. Reached through the editor's instantiation service
 * (`invokeWithinContext`, not in the public typings), as suggestDetailsStorage reaches the storage. Undefined when
 * Monaco's internals are not what this build expects or the worker gave up (`quitEarly`, past `maxMs`): no bars then.
 */
/** How long an answer is waited for: past it the worker is taken for gone (it gives up by itself at `maxMs`). */
export const WORKER_ANSWER_MS = 5_000;

export async function workerLineDiff(editor: monaco.editor.ICodeEditor, original: monaco.Uri, modified: monaco.Uri, maxMs = 1000): Promise<LineDiff[] | undefined> {
  let svc: Partial<WorkerDiffService> | undefined;
  try {
    const invoke = (editor as unknown as { invokeWithinContext?(fn: (a: { get(id: unknown): unknown }) => unknown): unknown }).invokeWithinContext;
    if (typeof invoke !== "function") return undefined;
    svc = invoke.call(editor, (a) => a.get(IEditorWorkerService)) as Partial<WorkerDiffService> | undefined;
  } catch {
    return undefined;
  }
  if (typeof svc?.computeDiff !== "function") return undefined;
  let timer: ReturnType<typeof setTimeout> | undefined;
  const late = new Promise<undefined>((resolve) => { timer = setTimeout(() => resolve(undefined), WORKER_ANSWER_MS); });
  const r = await Promise.race([svc.computeDiff(original, modified, { ignoreTrimWhitespace: false, maxComputationTimeMs: maxMs, computeMoves: false }, "advanced"), late])
    .finally(() => clearTimeout(timer));
  if (!r || r.quitEarly) return undefined;
  return r.changes.map((c) => ({
    original: { start: c.original.startLineNumber, endExclusive: c.original.endLineNumberExclusive },
    modified: { start: c.modified.startLineNumber, endExclusive: c.modified.endLineNumberExclusive },
  }));
}
