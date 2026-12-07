// Editor commands that need the schema: go to definition (F12), and the Trace helper that inserts a PRINT for a
// variable (§11: variable values are not available in Trace; this is the supported way to inspect state).
import { editorForTab, focusedEditor, getModel } from "./editors";
import type { monaco } from "./monaco";
import { identifierAt, resolveObjectAt } from "./completion";
import { docContext, schemaAtOffset, useSchemaAt } from "./providers";
import { openDefinition } from "../app/actions";
import { useTabs } from "../store/tabs";
import { ask, toast } from "../store/ui";
import { columnChoices } from "./columnPicker";
import { expandAllWildcards, expandWildcardAtOffset } from "./expandWildcard";
import { runCommentInEditor } from "./commentMenu";
import type { CommentMode } from "./smartComment";
import type { Dialect } from "../ipc/contract";
import { dialectForLanguage } from "../engines";

/**
 * The statement that prints a variable's value to Messages; null where the dialect has no PRINT for `@variables`
 * (PostgreSQL and SQLite have none; MySQL's user variables are read with SELECT, which would add a result set).
 */
const PRINT_VARIABLE: Record<Dialect, ((name: string) => string) | null> = {
  tsql: (name) => `PRINT CONCAT(N'${name} = ', CONVERT(nvarchar(max), ${name}));`,
  pg: null,
  sqlite: null,
  mySql: null,
  duckDb: null,
  // DBMS_OUTPUT needs SET SERVEROUTPUT (D4 owner decision O5, S04); nothing is offered until then.
  oracle: null,
};

export async function goToDefinition(tabId: string) {
  const ed = editorForTab(tabId);
  const model = getModel(tabId);
  const pos = ed?.getPosition();
  if (!ed || !model || !pos) return;
  const ctx = docContext(model);
  if (!ctx?.profileId || !ctx.database) return toast("info", "Connect this tab to a database first.");
  const text = model.getValue();
  const offset = model.getOffsetAt(pos);
  // A USE above the name (M6): the object is that database's (review 2026-12-03).
  const used = useSchemaAt(ctx, text, offset);
  const database = used ? used.database : ctx.database;
  const r = resolveObjectAt(text, offset, ctx.dialect, used ? used.schema : ctx.schema);
  const obj = r?.object ?? r?.column?.table;
  if (!obj) return toast("info", "No database object under the cursor.");
  if (obj.kind === "table") {
    // Tables have no module definition: script them instead.
    const { scriptObject } = await import("../app/actions");
    return scriptObject(ctx.profileId, database, { schema: obj.schema, name: obj.name, kind: obj.kind, objectId: obj.id }, "create");
  }
  return openDefinition(ctx.profileId, database, { schema: obj.schema, name: obj.name, kind: obj.kind, objectId: obj.id }, false);
}

export function insertPrintForVariable(tabId: string) {
  const ed = editorForTab(tabId);
  const model = getModel(tabId);
  const pos = ed?.getPosition();
  if (!ed || !model || !pos) return;
  const tab = useTabs.getState().tabs[tabId];
  const dialect = dialectForLanguage(model.getLanguageId());
  const ident = identifierAt(model.getValue(), model.getOffsetAt(pos), dialect);
  const name = ident?.parts.at(-1);
  const print = PRINT_VARIABLE[dialect];
  if (!print || !name || !name.startsWith("@")) return toast("info", "Place the cursor on a @variable.");
  const line = pos.lineNumber;
  const indent = model.getLineContent(line).match(/^\s*/)?.[0] ?? "";
  const text = `${indent}${print(name)} -- querithm:trace\n`;
  ed.executeEdits("insertPrint", [{ range: { startLineNumber: line + 1, startColumn: 1, endLineNumber: line + 1, endColumn: 1 }, text }]);
  if (tab?.boundObject) toast("info", "Inserted. Apply the procedure to see the value in Messages; remove the line afterwards (search for querithm:trace).");
}

/** Comment/uncomment using the token-aware SQL comment engine. Prefers the focused editor so notebook cells work too. */
export function commentLines(tabId: string, mode: CommentMode) {
  const ed = focusedEditor() ?? editorForTab(tabId);
  if (!ed) return;
  ed.focus();
  runCommentInEditor(ed, mode);
}

/** Duplicates the cursor line (or selected lines) directly below. Uses the focused editor first so notebook cells work too. */
export function duplicateLine(tabId?: string) {
  const ed = focusedEditor() ?? (tabId ? editorForTab(tabId) : undefined);
  if (!ed) return;
  ed.focus();
  ed.trigger("querithm", "editor.action.copyLinesDownAction", null);
}

/**
 * Completion audit Phase 1 item 8: the column picker at the cursor of `ed` (the focused editor: a notebook cell's too).
 * The picked columns, joined with ", ", replace the selection, else go in at the caret, as one undoable edit. Only from
 * the completion list (`replaceWord`) do they also replace the word being typed: from the command palette the word at
 * the caret is the user's text (`SELECT * FROM orders|` keeps `orders`).
 */
export async function pickColumnsIn(ed: monaco.editor.ICodeEditor | undefined, o: { replaceWord?: boolean } = {}) {
  const model = ed?.getModel();
  const pos = ed?.getPosition();
  if (!ed || !model || !pos) return;
  const ctx = docContext(model);
  if (!ctx) return;
  const text = model.getValue();
  const at = model.getOffsetAt(pos);
  const choices = columnChoices(text, at, ctx.dialect, schemaAtOffset(ctx, text, at));
  if (!choices) return toast("info", "No table at the cursor whose columns are known: pick columns inside a statement with a FROM, or an INSERT's column list.");
  const version = model.getVersionId();
  // Where the picked columns go, decided now: the caret or selection may move while the picker is open.
  const sel = ed.getSelection();
  const selected = !!sel && !sel.isEmpty();
  const word = model.getWordUntilPosition(pos);
  const range = selected
    ? { startLineNumber: sel.startLineNumber, startColumn: sel.startColumn, endLineNumber: sel.endLineNumber, endColumn: sel.endColumn }
    : { startLineNumber: pos.lineNumber, startColumn: o.replaceWord ? word.startColumn : pos.column, endLineNumber: pos.lineNumber, endColumn: pos.column };
  // At the caret right after a word the user keeps (`SELECT|`, `WHERE Ord|`), a space keeps the two apart: whether a
  // comma belongs there depends on what the word is, which the user sees and the picker does not decide.
  const lead = !selected && !o.replaceWord && word.word ? " " : "";
  const picked = await ask<string[] | null>((resolve) => ({ kind: "columnPicker", choices, resolve }));
  if (!picked?.length || model.isDisposed()) return;
  if (ed.getModel() !== model) return toast("info", "Another script is shown now: the picked columns were not inserted.");
  if (model.getVersionId() !== version) return toast("info", "The script changed while the picker was open: nothing was inserted.");
  ed.focus();
  ed.pushUndoStop();
  ed.executeEdits("pickColumns", [{ range, text: lead + picked.join(", ") }]);
  ed.pushUndoStop();
}

export function pickColumns(tabId: string) {
  void pickColumnsIn(focusedEditor() ?? editorForTab(tabId));
}

/** Item 8: every `*` of the script that expands, in one undoable edit. */
export function expandAllWildcardsInScript(tabId: string) {
  const ed = editorForTab(tabId);
  const model = getModel(tabId);
  if (!ed || !model) return;
  const ctx = docContext(model);
  if (!ctx) return;
  const text = model.getValue();
  const all = expandAllWildcards(text, ctx.dialect, (at) => schemaAtOffset(ctx, text, at));
  if (!all.length) return toast("info", "No wildcard '*' in this script expands (its tables are not in the loaded schema).");
  ed.pushUndoStop();
  ed.executeEdits("expandAllWildcards", all.map((exp) => {
    const start = model.getPositionAt(exp.start);
    const end = model.getPositionAt(exp.end);
    return { range: { startLineNumber: start.lineNumber, startColumn: start.column, endLineNumber: end.lineNumber, endColumn: end.column }, text: exp.text };
  }));
  ed.pushUndoStop();
  toast("info", `Expanded ${all.length} wildcard${all.length === 1 ? "" : "s"}.`);
}

export function expandWildcardAtCursor(tabId: string) {
  const ed = editorForTab(tabId);
  const model = getModel(tabId);
  const pos = ed?.getPosition();
  if (!ed || !model || !pos) return;
  const ctx = docContext(model);
  if (!ctx) return;
  const text = model.getValue();
  const at = model.getOffsetAt(pos);
  const exp = expandWildcardAtOffset(text, at, ctx.dialect, schemaAtOffset(ctx, text, at));
  if (!exp) return toast("info", "No wildcard '*' to expand at cursor.");
  const start = model.getPositionAt(exp.start);
  const end = model.getPositionAt(exp.end);
  ed.pushUndoStop();
  ed.executeEdits("expandWildcard", [
    {
      range: {
        startLineNumber: start.lineNumber,
        startColumn: start.column,
        endLineNumber: end.lineNumber,
        endColumn: end.column,
      },
      text: exp.text,
    },
  ]);
  ed.pushUndoStop();
}

