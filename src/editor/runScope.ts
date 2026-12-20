// Run-scope preview: while the pointer or focus is on a Run control, the editor marks exactly the text that control
// would execute (the selection, else the statement at the cursor or the whole script), in the environment color on a
// prod connection. One decoration collection and no React state, so hovering never re-renders anything.
//
// One look in every case (owner report 2026-12-20: the mark was a full-width band without a selection, the selected text
// alone with one, and stacked over the selection and the current line, so its size and depth changed): the mark always
// covers the text itself, as a selection does, with a bar in the gutter on each line it covers; while it shows, the
// selection and current-line fills step aside (data-q-run-preview, tokens.css), so it is never stacked on them.
import { monaco } from "./monaco";
import { editorForTab, focusedEditor, getModel } from "./editors";
import { statementBoundsAt } from "./completion";
import { statementCommentScope } from "./smartComment";
import { useTabs } from "../store/tabs";
import { useProfiles } from "../store/profiles";
import { dialectForLanguage, dialectOf } from "../engines";
import type { Dialect } from "../ipc/contract";

/** `auto`: what F5 runs (selection, else everything); `statement`: what Ctrl+Shift+Enter runs. */
export type ScopeMode = "auto" | "statement";

/** Offsets `mode` executes, as runQuery picks them (token-based statement bounds, never regex); null when nothing runs. */
export function runScopeRange(
  text: string, selection: { start: number; end: number } | null, cursor: number, mode: ScopeMode, dialect: Dialect,
): { start: number; end: number } | null {
  if (selection && selection.end > selection.start) return selection;
  const r = mode === "statement" ? statementBoundsAt(text, cursor, dialect) : { start: 0, end: text.length };
  return text.slice(r.start, r.end).trim() ? r : null;
}

/**
 * The offsets the mark covers: a selection exactly as selected; a statement or the whole script without the blank space
 * around it (the server is sent the text, not the empty lines before or after it). Whitespace only, never SQL syntax.
 */
export function markedRange(text: string, r: { start: number; end: number }, selected: boolean): { start: number; end: number } {
  if (selected) return r;
  let start = r.start;
  let end = r.end;
  // One character trims to "" exactly when it is whitespace (the same test as runScopeRange's trim()).
  while (start < end && !text[start].trim()) start++;
  while (end > start && !text[end - 1].trim()) end--;
  return { start, end };
}

/** The mark's classes: its fill and its gutter bar, in the environment color on a prod connection. */
export function scopeClasses(prod: boolean): { className: string; linesDecorationsClassName: string } {
  return prod
    ? { className: "q-run-scope-prod", linesDecorationsClassName: "q-run-scope-bar q-run-scope-bar-prod" }
    : { className: "q-run-scope", linesDecorationsClassName: "q-run-scope-bar" };
}

const PREVIEW_ATTR = "data-q-run-preview";
let shown: monaco.editor.IEditorDecorationsCollection | undefined;
/** The editor whose selection and current-line fills stepped aside for the mark. */
let previewing: monaco.editor.ICodeEditor | undefined;
/** Ends the mark when what it showed changes under it: the selection or cursor moves, the text or the model changes. */
let watchers: { dispose(): void }[] = [];

function mark(editor: monaco.editor.ICodeEditor, model: monaco.editor.ITextModel, start: number, end: number, prod: boolean) {
  const a = model.getPositionAt(start);
  const b = model.getPositionAt(end);
  const { className, linesDecorationsClassName } = scopeClasses(prod);
  // Monaco puts a gutter class on every line of its range, the last one included: a selection that ends at the start
  // of a line (Shift+Down, a click on line numbers) runs nothing of that line, so its bar stops at the line before.
  const barEnd = b.column === 1 && b.lineNumber > a.lineNumber ? b.lineNumber - 1 : b.lineNumber;
  shown = editor.createDecorationsCollection([
    { range: new monaco.Range(a.lineNumber, a.column, b.lineNumber, b.column), options: { className, isWholeLine: false } },
    { range: new monaco.Range(a.lineNumber, 1, barEnd, 1), options: { linesDecorationsClassName, isWholeLine: false } },
  ]);
  editor.getDomNode()?.setAttribute(PREVIEW_ATTR, "");
  previewing = editor;
  watchers = [
    editor.onDidChangeCursorSelection(() => clearRunScope()),
    editor.onDidChangeModelContent(() => clearRunScope()),
    editor.onDidChangeModel(() => clearRunScope()),
  ];
}

export function showRunScope(tabId: string, mode: ScopeMode) {
  clearRunScope();
  const editor = editorForTab(tabId);
  const model = getModel(tabId);
  if (!editor || !model || editor.getModel() !== model) return;
  const profile = useProfiles.getState().byId(useTabs.getState().tabs[tabId]?.profileId);
  const sel = editor.getSelection();
  const selection =
    sel && !sel.isEmpty()
      ? { start: model.getOffsetAt({ lineNumber: sel.startLineNumber, column: sel.startColumn }), end: model.getOffsetAt({ lineNumber: sel.endLineNumber, column: sel.endColumn }) }
      : null;
  const pos = editor.getPosition();
  const text = model.getValue();
  const r = runScopeRange(text, selection, pos ? model.getOffsetAt(pos) : 0, mode, dialectOf(profile?.engine));
  if (!r) return;
  const m = markedRange(text, r, !!selection);
  mark(editor, model, m.start, m.end, profile?.environment === "prod");
}

/** What "Toggle current statement" comments, in the same look (never the prod color: it changes text, runs nothing). */
export function showCommentScope(tabId: string) {
  clearRunScope();
  const editor = focusedEditor() ?? editorForTab(tabId);
  const model = editor?.getModel() ?? getModel(tabId);
  if (!editor || !model || model.isDisposed?.()) return;
  const pos = editor.getPosition();
  if (!pos) return;
  const text = model.getValue();
  const scope = statementCommentScope(text, model.getOffsetAt(pos), dialectForLanguage(model.getLanguageId()));
  if (!scope) return;
  // Line comments go at the start of each line: those lines are marked from their first column, as selected lines are.
  const m = scope.kind === "block" ? markedRange(text, scope, false) : { start: scope.start, end: markedRange(text, scope, false).end };
  if (m.end <= m.start) return;
  mark(editor, model, m.start, m.end, false);
}

export function clearRunScope() {
  for (const w of watchers) w.dispose();
  watchers = [];
  shown?.clear();
  shown = undefined;
  previewing?.getDomNode()?.removeAttribute(PREVIEW_ATTR);
  previewing = undefined;
}
