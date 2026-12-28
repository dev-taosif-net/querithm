// Snippet actions used by commands and the palette; the panel itself loads lazily with its dialog.
import type { Dialect, Snippet } from "../ipc/contract";
import { useUi, toast, type PaletteChoice } from "../store/ui";
import { useTabs } from "../store/tabs";
import { lastBindingTarget } from "../app/lastBinding";
import { profileDialect } from "../store/profiles";
import type { monaco } from "../editor/monaco";
import { commandEditor } from "../editor/editors";
import { runCommentInEditor } from "../editor/commentMenu";
import { escapeSnippetText, surround, takesSelection, withoutSelection } from "../editor/completion/surround";
import { DIALECTS, dialectForLanguage } from "../engines";
import { blankSnippet, snippetsFor, useSnippets } from "./snippetStore";

export { escapeSnippetText };

/** The active tab's dialect (with none in front, the last tab's; T-SQL when unbound). */
export function activeDialect(): Dialect {
  const s = useTabs.getState();
  const tab = s.activeId ? s.tabs[s.activeId] : undefined;
  return profileDialect(tab ? tab.profileId : lastBindingTarget()?.profileId);
}

type Editor = monaco.editor.IStandaloneCodeEditor;

const activeTab = () => {
  const s = useTabs.getState();
  return s.activeId ? s.tabs[s.activeId] : undefined;
};

/** Inserts the snippet at the active tab's cursor, placeholders and all; one that takes a selection goes around it. */
export function insertSnippet(s: Snippet): boolean {
  const tab = activeTab();
  const editor = commandEditor(tab?.id);
  if (!editor) {
    toast("info", tab?.notebook ? "Click a SQL cell first, then insert the snippet." : "Open a query tab to insert a snippet.");
    return false;
  }
  insertInto(editor, s);
  return true;
}

/** Monaco's snippet controller; none in an editor made without the contribution. */
const controller = (editor: Editor) =>
  editor.getContribution("snippetController2") as { insert(text: string, options?: { adjustWhitespace: boolean }): void } | null;

function insertInto(editor: Editor, s: Snippet) {
  const ctrl = controller(editor);
  const takes = !!ctrl && takesSelection(s.body);
  const sel = !ctrl || takes ? editor.getSelection() : null;
  const model = takes ? editor.getModel() : null;
  if (takes && sel && !sel.isEmpty() && several(editor)) return;
  const around = model && sel && !sel.isEmpty()
    ? surround(model.getValue(), model.getOffsetAt(sel.getStartPosition()), model.getOffsetAt(sel.getEndPosition()), s.body, dialectForLanguage(model.getLanguageId()), (ws) => model.normalizeIndentation(ws))
    : undefined;
  if (ctrl && model && around) {
    const a = model.getPositionAt(around.start), b = model.getPositionAt(around.end);
    editor.setSelection({ startLineNumber: a.lineNumber, startColumn: a.column, endLineNumber: b.lineNumber, endColumn: b.column });
    ctrl.insert(around.snippet, { adjustWhitespace: false }); // surround() laid the lines out already
  } else if (ctrl) ctrl.insert(withoutSelection(s.body));
  else if (sel) editor.executeEdits("snippet", [{ range: sel, text: s.body, forceMoveMarkers: true }]);
  editor.focus();
}

/** A snippet goes around one selection: several are refused with the reason, none of them changed. */
function several(editor: Editor): boolean {
  if ((editor.getSelections()?.length ?? 1) < 2) return false;
  toast("info", "Surround With takes one selection. Select one piece of SQL and try again.");
  return true;
}

/** "Surround with…" (Ctrl+K Ctrl+S): the list of what the focused editor's selection can be put in. */
export async function surroundWith(editor?: Editor) {
  const ed = editor ?? commandEditor(activeTab()?.id);
  const sel = ed?.getSelection();
  if (!ed?.getModel()) return void toast("info", "Open a query tab and select the SQL to surround.");
  if (ed.getRawOptions().readOnly) return void toast("info", "This text is read-only.");
  if (!sel || sel.isEmpty()) return void toast("info", "Select the SQL to surround first.");
  if (several(ed)) return;
  await useSnippets.getState().load(); // never throws; its failure is said below
  const { snippets, error } = useSnippets.getState();
  if (error) toast("error", `The snippet library could not be read: ${error}`);
  if (!ed.getModel()) return; // closed while the library was read
  const choices = surroundChoices(ed, snippets);
  // Only in a dialect of commands: elsewhere the block comment is always there.
  if (!choices.length) return void (error || toast("info", "No snippet to surround the selection with. A snippet of yours that holds $SELECTEDTEXT$ is listed here."));
  useUi.getState().setPalette({ mode: "surround", choices });
}

/** The library's snippets for the editor's dialect that take a selection (`$SELECTEDTEXT$`), and a block comment where the language has it. */
export function surroundChoices(ed: Editor, snippets: Snippet[]): PaletteChoice[] {
  const model = ed.getModel();
  if (!model) return [];
  const dialect = dialectForLanguage(model.getLanguageId());
  const live = (run: () => void) => () => { if (!model.isDisposed() && ed.getModel() === model) run(); };
  return [
    ...snippetsFor(snippets, dialect).filter((s) => takesSelection(s.body)).map((s) => ({
      id: s.id, label: s.title, detail: s.builtIn ? s.prefix : `${s.prefix} · yours`, run: live(() => insertInto(ed, s)),
    })),
    ...(DIALECTS[dialect].commandLines ? [] : [{ id: "blockComment", label: "Block comment /* … */", detail: "", run: live(() => { ed.focus(); runCommentInEditor(ed, "block"); }) }]),
  ];
}

/** "Save selection as snippet": the editor dialog with the selection (or the whole text) as the body. */
export function saveSelectionAsSnippet() {
  const editor = commandEditor(activeTab()?.id);
  const model = editor?.getModel();
  const sel = editor?.getSelection();
  const text = model ? (sel && !sel.isEmpty() ? model.getValueInRange(sel) : model.getValue()) : "";
  if (!text.trim()) {
    toast("info", "Select the SQL to save as a snippet first.");
    return;
  }
  useUi.getState().openDialog({ kind: "snippetEdit", snippet: blankSnippet({ body: escapeSnippetText(text), dialect: activeDialect() }) });
}
