// Editor commands that need the schema: go to definition (F12), and the Trace helper that inserts a PRINT for a
// variable (§11: variable values are not available in Trace; this is the supported way to inspect state).
import { commandEditor, editorForTab, getModel } from "./editors";
import type { monaco } from "./monaco";
import { columnsInsertion, identifierAt, resolveObjectAt } from "./completion";
import { docContext, schemaAtOffset, useSchemaAt, type DocContext } from "./providers";
import { readPending } from "./statementDetails";
import { getStream } from "./completion/lexer";
import { openDefinition } from "../app/actions";
import { useProfiles } from "../store/profiles";
import { useTabs } from "../store/tabs";
import { ask, toast, useUi } from "../store/ui";
import { columnChoices } from "./columnPicker";
import { joinToRemember } from "./completion/joinAt";
import { rememberJoin } from "./rememberJoin";
import { expandAllWildcards, expandWildcardAtOffset } from "./expandWildcard";
import { runCommentInEditor } from "./commentMenu";
import type { CommentMode } from "./smartComment";
import type { Dialect } from "../ipc/contract";
import { DIALECTS, dialectForLanguage, engineTraits, pgFamily, sqlOnlyRefusal } from "../engines";

/**
 * The statement that prints a variable's value to Messages; null where the dialect has no PRINT for `@variables`
 * (PostgreSQL and SQLite have none; MySQL's user variables are read with SELECT, which would add a result set).
 */
const PRINT_VARIABLE: Record<Dialect, ((name: string) => string) | null> = pgFamily<((name: string) => string) | null>({
  tsql: (name) => `PRINT CONCAT(N'${name} = ', CONVERT(nvarchar(max), ${name}));`,
  pg: null,
  sqlite: null,
  mySql: null,
  duckDb: null,
  // DBMS_OUTPUT needs SET SERVEROUTPUT (D4 owner decision O5, S04); nothing is offered until then.
  oracle: null,
  // ClickHouse has no variables to print (and no session to hold one).
  clickHouse: null,
  // CQL has no variables.
  cql: null,
});

/** Says why a command that reads SQL does nothing in a dialect of commands (`commandLines`); false where it works. */
function refusedHere(what: string, dialect: Dialect): boolean {
  const why = sqlOnlyRefusal(what, dialect);
  if (why) toast("info", why);
  return !!why;
}

export async function goToDefinition(tabId: string) {
  const ed = editorForTab(tabId);
  const model = getModel(tabId);
  const pos = ed?.getPosition();
  if (!ed || !model || !pos) return;
  const ctx = docContext(model);
  if (ctx && refusedHere("Go to definition", ctx.dialect)) return;
  if (!ctx?.profileId || !ctx.database) return toast("info", "Connect this tab to a database first.");
  const text = model.getValue();
  const offset = model.getOffsetAt(pos);
  // A USE above the name (M6): the object is that database's (review 2026-12-03).
  const used = useSchemaAt(ctx, text, offset);
  const error = await readPending(text, [offset], ctx.dialect, () => (used ? used.schema : ctx.schema)); // whose column the name is, in a large schema
  const r = resolveObjectAt(text, offset, ctx.dialect, used ? used.schema : ctx.schema);
  // `otherdb.t` (completion Phase 2 C6): the object is that database's, whatever the tab's holds under the name.
  const database = r?.elsewhere?.database ?? (used ? used.database : ctx.database);
  const obj = r?.object ?? r?.column?.table;
  if (!obj) return error === undefined ? toast("info", "No database object under the cursor.") : toast("error", `The columns could not be read: ${error}`);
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
  if (refusedHere("Insert PRINT", dialect)) return;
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

/** What a command that needs a cell's text says on a notebook where none is open for editing (a text cell in front). */
export const PICK_A_CELL = "Click a SQL cell first";

/** Comment/uncomment using the token-aware SQL comment engine, in a notebook's cell too (commandEditor). */
export function commentLines(tabId: string, mode: CommentMode) {
  const ed = commandEditor(tabId);
  if (!ed) {
    if (useTabs.getState().tabs[tabId]?.notebook) toast("info", PICK_A_CELL);
    return;
  }
  ed.focus();
  runCommentInEditor(ed, mode);
}

/** Duplicates the cursor line (or selected lines) directly below, in a notebook's cell too (commandEditor). */
export function duplicateLine(tabId?: string) {
  const ed = commandEditor(tabId);
  if (!ed) return;
  ed.focus();
  ed.trigger("querithm", "editor.action.copyLinesDownAction", null);
}

/**
 * Completion audit Phase 1 item 8: the column picker at the cursor of `ed` (the focused editor: a notebook cell's too).
 * The picked columns, joined with ", ", replace the selection, else go in at the caret, as one undoable edit. The word
 * at the caret is the user's text (`SELECT * FROM orders|` keeps `orders`), and is never split or joined to the columns:
 * with the caret inside a word (`Ord|ers`) they go in after it, and right before a word (`SELECT |FROM`) a space follows.
 * From the completion list (`replaceWord`) the item has already replaced the word typed when this runs, so the same rule
 * applies to what is left (the option says where the call came from; it no longer changes the place).
 */
export async function pickColumnsIn(ed: monaco.editor.ICodeEditor | undefined, _o: { replaceWord?: boolean } = {}) {
  const model = ed?.getModel();
  const pos = ed?.getPosition();
  if (!ed || !model || !pos) return;
  const ctx = docContext(model);
  if (!ctx || refusedHere("Pick columns", ctx.dialect)) return;
  const text = model.getValue();
  const at = model.getOffsetAt(pos);
  if (await unread(text, [at], ctx)) return;
  if (model.isDisposed() || ed.getModel() !== model || model.getValue() !== text) return; // typed on while the columns were read
  const choices = columnChoices(text, at, ctx.dialect, schemaAtOffset(ctx, text, at));
  if (!choices) return toast("info", "No table at the cursor whose columns are known: pick columns inside a statement with a FROM, or an INSERT's column list.");
  const version = model.getVersionId();
  // Where the picked columns go, decided now: the caret or selection may move while the picker is open.
  const sel = ed.getSelection();
  const selected = !!sel && !sel.isEmpty();
  let range = selected
    ? { startLineNumber: sel.startLineNumber, startColumn: sel.startColumn, endLineNumber: sel.endLineNumber, endColumn: sel.endColumn }
    : { startLineNumber: pos.lineNumber, startColumn: pos.column, endLineNumber: pos.lineNumber, endColumn: pos.column };
  let lead = "";
  let trail = "";
  if (!selected) {
    // The name touching the caret is the user's, read from the engine's tokens so a quoted or dotted name is one
    // (`[Order Details]`, `dbo.Orders`): the columns go after it when the caret is inside it or at its end, with a space
    // between (`SELECT|`, `WHERE Ord|`, `Ord|ers`: whether a comma belongs there depends on what the name is, which the
    // user sees and the picker does not decide), and before it, with a space, at its start; a space on each side that
    // touches a token (sqlText.ts columnsInsertion). From the completion list (`replaceWord`) the item has already
    // replaced the word typed (its token-aware range): the same rule then reads what is left around the caret, so
    // `SELECT |FROM` no longer gives `TotalFROM` (Monaco's regex word was replaced up to the caret, OPEN-ITEMS 2026-12-08).
    const place = columnsInsertion(text, at, ctx.dialect);
    const p = model.getPositionAt(place.at);
    range = { startLineNumber: p.lineNumber, startColumn: p.column, endLineNumber: p.lineNumber, endColumn: p.column };
    if (place.lead) lead = " ";
    if (place.trail) trail = " ";
  }
  const picked = await ask<string[] | null>((resolve) => ({ kind: "columnPicker", choices, resolve }));
  if (!picked?.length || model.isDisposed()) return;
  if (ed.getModel() !== model) return toast("info", "Another script is shown now: the picked columns were not inserted.");
  if (model.getVersionId() !== version) return toast("info", "The script changed while the picker was open: nothing was inserted.");
  ed.focus();
  ed.pushUndoStop();
  const columns = lead + picked.join(", ");
  // The caret goes after the columns (before a trailing space), wherever they went in: left where it was, inside a word
  // the columns followed, the next key typed would split that word. Not when nothing went in (a read-only editor).
  const lines = columns.split(/\r\n|\r|\n/);
  if (ed.executeEdits("pickColumns", [{ range, text: columns + trail }])) ed.setPosition(lines.length === 1
    ? { lineNumber: range.startLineNumber, column: range.startColumn + columns.length }
    : { lineNumber: range.startLineNumber + lines.length - 1, column: lines[lines.length - 1].length + 1 });
  ed.pushUndoStop();
}

/** For a dialect whose queries read one table (CQL). */
const NO_JOINS = "A query reads one table here: there are no joins to remember.";

/** "Remember this join": the ON condition at the caret, kept for the database its names are read in. */
export async function rememberJoinAtCursor(tabId: string) {
  const ed = commandEditor(tabId);
  const model = ed?.getModel(), pos = ed?.getPosition(), ctx = model && docContext(model);
  if (!model || !pos || !ctx || refusedHere("Remember this join", ctx.dialect)) return;
  if (DIALECTS[ctx.dialect].singleTableQueries) return toast("info", NO_JOINS);
  if (!ctx.profileId) return toast("info", "Connect the tab to a database first: a join is remembered for its database.");
  const text = model.getValue(), offset = model.getOffsetAt(pos);
  if (await unread(text, [offset], ctx)) return;
  const schema = schemaAtOffset(ctx, text, offset);
  const join = joinToRemember(text, offset, ctx.dialect, schema);
  if (!join || !schema) return toast("info", "No join to remember at the cursor: put it in an ON condition that compares columns of two tables of this database, and that no foreign key covers.");
  void rememberJoin(ctx.profileId, schema.database, join);
}

/** "Remembered joins…": the list of the tab's database. */
export function openRememberedJoins(tabId: string) {
  const tab = useTabs.getState().tabs[tabId];
  const engine = useProfiles.getState().profiles.find((p) => p.id === tab?.profileId)?.engine;
  if (engine && refusedHere("Remembered joins", engineTraits(engine).dialect)) return;
  if (engine && DIALECTS[engineTraits(engine).dialect].singleTableQueries) return toast("info", NO_JOINS);
  if (!tab?.profileId || !tab.database) return toast("info", "Connect the tab to a database first.");
  useUi.getState().openDialog({ kind: "userJoins", profileId: tab.profileId, database: tab.database });
}

export function pickColumns(tabId: string) {
  void pickColumnsIn(commandEditor(tabId));
}

/**
 * Reads the columns a large schema's tables at the offsets came without (statementDetails.ts). True when some could not be
 * read: that is said, and the action does not go on as if the tables had none.
 */
async function unread(text: string, offsets: readonly number[], ctx: DocContext): Promise<boolean> {
  const reading = readPending(text, offsets, ctx.dialect, (at) => schemaAtOffset(ctx, text, at));
  const error = reading && await reading;
  if (error !== undefined) toast("error", `The columns could not be read: ${error}`);
  return error !== undefined;
}

/** Item 8: every `*` of the script that expands, in one undoable edit. */
export async function expandAllWildcardsInScript(tabId: string) {
  const ed = editorForTab(tabId);
  const model = getModel(tabId);
  if (!ed || !model) return;
  const ctx = docContext(model);
  if (!ctx || refusedHere("Expand '*'", ctx.dialect)) return;
  const text = model.getValue();
  if (await unread(text, getStream(text, ctx.dialect).code.filter((t) => t.value === "*").map((t) => t.start), ctx)) return;
  if (model.isDisposed() || model.getValue() !== text) return;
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

export async function expandWildcardAtCursor(tabId: string) {
  const ed = editorForTab(tabId);
  const model = getModel(tabId);
  const pos = ed?.getPosition();
  if (!ed || !model || !pos) return;
  const ctx = docContext(model);
  if (!ctx || refusedHere("Expand '*'", ctx.dialect)) return;
  const text = model.getValue();
  const at = model.getOffsetAt(pos);
  if (await unread(text, [at], ctx)) return;
  if (model.isDisposed() || model.getValue() !== text) return;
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

