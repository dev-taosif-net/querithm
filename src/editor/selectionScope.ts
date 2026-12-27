// What F5 would run, as the top bar shows it before the press (slice S1 of the two-row top bar, ARCHITECTURE §16):
// the number of selected lines on Run's corner, and whether the selection holds nothing that runs (`2 --`, warn colour;
// the Comment button then says it uncomments). One listener per query editor, at most once a frame, writes the tab's
// value to a small store only when it changes, so a keystroke or a cursor move re-renders nothing: only Run's face and
// Comment's face read the store (ARCHITECTURE §12, CLAUDE.md "Zero frame drops on hot paths").
//
// Whether the selection is only comments is read from the engine's lexer tokens (runnable.ts, as Run reads it), lazily:
// at mouse-up, after a comment command, and when Run is pointed at or focused, never on a keystroke. Until then a changed
// selection shows the plain count.
import type { monaco } from "./monaco";
import { editorForTab, onEditorCreated, onModelDisposed, tabIdOfModel } from "./editors";
import { runnableKind, type RunnableKind } from "./runnable";
import { onPressEnd } from "./pressEnd";
import { commentOptions, isApplyingCommentEdit } from "./commentMenu";
import { computeCommentEdits } from "./smartComment";
import { dialectForLanguage } from "../engines";
import { useSettings } from "../store/settings";
import { NO_SELECTION, useSelectionScope, type SelectionScope } from "./selectionScopeStore";

export { NO_SELECTION, selectionScopeOf, useSelectionScope, type SelectionScope } from "./selectionScopeStore";

type Sel = Pick<monaco.Selection, "startLineNumber" | "startColumn" | "endLineNumber" | "endColumn"> & { isEmpty(): boolean };

/** Lines a selection covers; one that ends at the start of a line (Shift+Down, a click on line numbers) runs nothing of it. */
export function selectedLines(sel: Sel | null | undefined): number {
  if (!sel || sel.isEmpty()) return 0;
  const end = sel.endColumn === 1 && sel.endLineNumber > sel.startLineNumber ? sel.endLineNumber - 1 : sel.endLineNumber;
  return end - sel.startLineNumber + 1;
}

/** What was last read per editor, for the selection, text and language it was read on. */
interface Read { kind: RunnableKind; uncomments: boolean }
const known = new WeakMap<monaco.editor.ICodeEditor, { model: monaco.editor.ITextModel; key: string; read: Read }>();

function write(tabId: string, v: SelectionScope) {
  const cur = useSelectionScope.getState().byTab[tabId] ?? NO_SELECTION;
  if (cur.lines === v.lines && cur.commentsOnly === v.commentsOnly && cur.blank === v.blank && cur.uncomments === v.uncomments) return;
  useSelectionScope.setState((s) => ({ byTab: { ...s.byTab, [tabId]: v.lines ? v : NO_SELECTION } }));
}

/** What the selection holds, from the engine's tokens: whether it runs, and whether Ctrl+/ would uncomment it. */
function read(editor: monaco.editor.ICodeEditor, model: monaco.editor.ITextModel, sel: monaco.Selection): Read {
  const dialect = dialectForLanguage(model.getLanguageId());
  const text = model.getValueInRange(sel);
  // The whole text is the editor's own (cached); a part is lexed apart from the cache, so a long selection never takes
  // over the editor's cached token stream (runnable.ts).
  const whole = text.length === model.getValueLength();
  const kind = runnableKind(text, dialect, { cache: whole });
  if (kind !== "commentsOnly") return { kind, uncomments: false };
  // Several cursors: Ctrl+/ toggles every selection, this reads the primary one only, so it never claims Uncomment.
  if ((editor.getSelections()?.length ?? 1) > 1) return { kind, uncomments: false };
  // The comment command's own rule decides (smartComment's toggle on the editor's cached text): `-- a` and `GO` lines
  // are only comments to Run, but Ctrl+/ would comment them again.
  const full = whole ? text : model.getValue();
  const at = (l: number, c: number) => model.getOffsetAt({ lineNumber: l, column: c });
  const edits = computeCommentEdits(full, [{ start: at(sel.startLineNumber, sel.startColumn), end: at(sel.endLineNumber, sel.endColumn) }], dialect, "toggle", commentOptions()).edits;
  return { kind, uncomments: edits.length > 0 && edits.every((e) => e.text === "") };
}

/** Reads the editor's selection into its tab's value; `withKind` also reads what it holds. Returns that, when known. */
function measure(editor: monaco.editor.ICodeEditor, withKind: boolean): Read | undefined {
  const model = editor.getModel();
  const tabId = tabIdOfModel(model);
  if (!model || !tabId || model.isDisposed()) return undefined;
  const sel = editor.getSelection();
  const lines = selectedLines(sel);
  // Not read yet: the plain count, as for code.
  let r: Read | undefined;
  if (lines && sel) {
    // The language too: a tab moved to another engine reads the same text with other comment rules (MySQL's `#`); and
    // the comment settings, which change what Ctrl+/ does (inline block comments, MySQL's `#`).
    const key = `${model.getLanguageId()}:${Object.values(commentOptions()).join(",")}:${editor.getSelections()?.length ?? 1}:${model.getVersionId()}:${sel.startLineNumber}:${sel.startColumn}:${sel.endLineNumber}:${sel.endColumn}`;
    const k = known.get(editor);
    if (k && k.model === model && k.key === key) r = k.read;
    else if (withKind) {
      r = read(editor, model, sel);
      known.set(editor, { model, key, read: r });
    }
  }
  write(tabId, { lines, commentsOnly: r?.kind === "commentsOnly", blank: r?.kind === "blank", uncomments: !!r?.uncomments });
  return r;
}

/**
 * Reads, now, what the tab's selection holds: before Run (pointed at or focused, runScope.ts). Returns whether it runs,
 * or undefined without a selection (or another tab in the editor).
 */
export function refreshSelectionScope(tabId: string): RunnableKind | undefined {
  const editor = editorForTab(tabId);
  if (editor && tabIdOfModel(editor.getModel()) === tabId) return measure(editor, true)?.kind;
  return undefined;
}

/**
 * Reads, now, what this editor's selection holds (cached when the mouse-up read already ran): the selection bar's Run
 * and Comment items (selectionBar.ts). Undefined without a selection, or for an editor that shows no tab's model.
 */
export function readSelection(editor: monaco.editor.ICodeEditor): { kind: RunnableKind; uncomments: boolean } | undefined {
  return measure(editor, true);
}

const nextFrame = (f: () => void) => (typeof requestAnimationFrame === "function" ? requestAnimationFrame(f) : setTimeout(f, 16));
const cancelFrame = (id: unknown) => (typeof cancelAnimationFrame === "function" ? cancelAnimationFrame(id as number) : clearTimeout(id as ReturnType<typeof setTimeout>));

/**
 * Follows every query editor's selection. `frame` schedules the read (a test passes its own); returns the uninstaller.
 */
export function installSelectionScope(frame: (f: () => void) => unknown = nextFrame, cancel: (id: unknown) => void = cancelFrame): () => void {
  /** Each live editor's listeners, dropped with the editor (a closed split group) or by the uninstaller. */
  const subs = new Map<monaco.editor.ICodeEditor, { dispose(): void }[]>();
  /** Each live editor's own read, for a change that no editor event tells. */
  const reads = new Map<monaco.editor.ICodeEditor, () => void>();
  const offEditors = onEditorCreated((editor) => {
    let pending: unknown = null;
    let withKind = false;
    const schedule = (kind = false) => {
      withKind ||= kind;
      if (pending !== null) return;
      pending = frame(() => {
        pending = null;
        const k = withKind;
        withKind = false;
        measure(editor, k);
      });
    };
    const stop = () => {
      if (pending !== null) cancel(pending);
      pending = null;
    };
    subs.get(editor)?.forEach((s) => s.dispose()); // never two sets on one editor
    reads.set(editor, () => schedule(true));
    subs.set(editor, [
      editor.onDidChangeCursorSelection(() => schedule()),
      editor.onDidChangeModel(() => schedule()),
      // A tab moved to another engine: the plain count until the next read (its comment rules changed).
      editor.onDidChangeModelLanguage(() => schedule()),
      // The end of a mouse selection, over the editor or outside it: the drag is over, so the kind is read once.
      onPressEnd(editor, () => schedule(true)),
      editor.onMouseUp(() => schedule(true)),
      // A comment command keeps the selection and changes what it holds (select, Ctrl+/: `2` becomes `2 --`). Typing
      // schedules nothing here: the selection listener above already follows it.
      editor.onDidChangeModelContent(() => {
        if (isApplyingCommentEdit()) schedule(true);
      }),
      editor.onDidDispose(() => {
        stop();
        subs.get(editor)?.forEach((s) => s.dispose());
        subs.delete(editor);
        reads.delete(editor);
      }),
      { dispose: stop },
    ]);
  });
  const offModels = onModelDisposed((key) => {
    if (!useSelectionScope.getState().byTab[key]) return;
    useSelectionScope.setState((s) => {
      const byTab = { ...s.byTab };
      delete byTab[key];
      return { byTab };
    });
  });
  // The comment settings decide whether Ctrl+/ would uncomment the selection: Comment's face follows them at once.
  let options = Object.values(commentOptions()).join(",");
  const offSettings = useSettings.subscribe(() => {
    const now = Object.values(commentOptions()).join(",");
    if (now === options) return;
    options = now;
    for (const read of reads.values()) read();
  });
  return () => {
    offEditors();
    offModels();
    offSettings();
    reads.clear();
    for (const list of subs.values()) list.forEach((s) => s.dispose());
    subs.clear();
  };
}
