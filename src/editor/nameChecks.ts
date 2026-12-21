// Names checked while typing (completion Phase 2 slice 5): the sidecar compares a script's tables, columns and aliases with
// the cached schema (`lang.check`), and this module shows what it found as warnings, with its fixes in Monaco's quick-fix
// menu (Ctrl+.). Nothing runs on the typing path: a request goes out 300 ms after the last key, and none for a document
// and schema already checked. The rules are the sidecar's; what is decided here is when a mark may be seen.
import type { CheckResult, Diagnostic, Dialect, QuickFix, TextEdit } from "../ipc/contract";
import { rpc } from "../ipc/client";
import { monaco } from "./monaco";
import { modelOwner, onEditorCreated, onModelContent, onModelDisposed, tabIdOfModel } from "./editors";
import { editorShowing } from "./editorShowing";
import { useSettings } from "../store/settings";
import { useTabs } from "../store/tabs";
import { useConnections } from "../store/connections";
import { tabSnapshot, useSnapshots } from "../store/snapshots";
import { notebookOf } from "../notebook/store";
import type { DocContext } from "./providers";
import { complete } from "./completion/complete";
import { getStream } from "./completion/lexer";
import { isPunct, lastStartingBefore } from "./completion/scanner";

/** Monaco's marker owner: apart from the parser's ("querithm") and a run's ("execution"), so each clears only its own. */
export const OWNER = "querithm.names";
/** The wait after the last key, as the syntax check's. */
export const CHECK_DELAY_MS = 300;
/** A mark in the statement the cursor is in waits this long after the last key: the statement may not be finished. */
export const CURSOR_PAUSE_MS = 1500;
/** How often a text whose check failed is asked about again by itself. */
export const MAX_RETRIES = 3;
/** The sidecar checks this much of a script at a time (CheckWindow.MaxChecked): a longer one around the text in view. */
export const MAX_CHECKED = 200_000;
/** A longer script is not checked at all: each request would carry all of it. */
export const MAX_TEXT = 4_000_000;

interface State {
  model: monaco.editor.ITextModel;
  timer?: ReturnType<typeof setTimeout>;
  showTimer?: ReturnType<typeof setTimeout>;
  seq: number;
  /** What the marks were computed for; undefined: ask again. */
  key?: string;
  above?: string;
  connection?: string;
  version?: number;
  /** The part of the model that was checked. */
  from: number;
  to: number;
  marks: Diagnostic[];
  /** Markers now in the editor. */
  shown: number;
  editedAt: number;
  /** Requests about this text that failed. */
  failed: number;
  /** Where the cursor stood when typing paused; undefined once it has moved from there. */
  typedAt?: number;
  typed: boolean;
}

const states = new Map<string, State>();

let contextOf: (model: monaco.editor.ITextModel) => DocContext | null = () => null;
let schemaOf: (profileId: string | undefined) => { schema?: string } = () => ({});

/** The editor showing the model where the user types (the compare's right side over the main editor while it has focus). */
const editorOf = (model: monaco.editor.ITextModel) => editorShowing(model);

function cursorOf(model: monaco.editor.ITextModel): number | undefined {
  const position = editorOf(model)?.getPosition();
  return position ? model.getOffsetAt(position) : undefined;
}

/** The text in view, as offsets; undefined when no editor shows the model. */
function viewOf(model: monaco.editor.ITextModel): { from: number; to: number } | undefined {
  const ranges = (editorOf(model) as Partial<monaco.editor.ICodeEditor> | undefined)?.getVisibleRanges?.();
  if (!ranges?.length) return undefined;
  return { from: model.getOffsetAt(ranges[0].getStartPosition()), to: model.getOffsetAt(ranges[ranges.length - 1].getEndPosition()) };
}

/** What ends a cell's text before the next one: the batch or statement separator of the dialect. */
const SEPARATOR: Partial<Record<Dialect, string>> = { tsql: "\nGO\n", oracle: "\n/\n" };

/** The SQL cells above a notebook cell: what they create is known to it, though it may not have run yet. */
function textAbove(key: string, tabId: string, dialect: Dialect): string {
  if (key === tabId) return "";
  const cells = notebookOf(tabId)?.cells ?? [];
  const at = cells.findIndex((c) => `${tabId}::${c.id}` === key);
  return cells.slice(0, Math.max(0, at)).filter((c) => c.kind === "sql")
    .map((c) => (states.get(`${tabId}::${c.id}`)?.model.getValue() ?? c.source) + (SEPARATOR[dialect] ?? "\n;\n")).join("").replace(/\r\n?/g, "\n");
}

function show(st: State) {
  const { model } = st;
  if (model.isDisposed()) return;
  clearTimeout(st.showTimer);
  // The text has changed since: Monaco moves the marks it shows with it, and lines drawn anew would be the old text's. The
  // answer to the change comes within a moment.
  if (st.version !== model.getVersionId()) return;
  const wait = st.editedAt + CURSOR_PAUSE_MS - Date.now();
  const cursor = st.typedAt === undefined ? undefined : cursorOf(model);
  const visible = st.marks.filter((d) => {
    if (!d.atCursor) return true;
    if (wait > 0) return false;
    // The word just typed, until the cursor leaves it.
    return cursor === undefined || cursor !== st.typedAt
      || cursor < model.getOffsetAt({ lineNumber: d.line, column: d.column }) || cursor > model.getOffsetAt({ lineNumber: d.endLine, column: d.endColumn });
  });
  if (wait > 0 && visible.length < st.marks.length) st.showTimer = setTimeout(() => show(st), wait);
  if (!visible.length && !st.shown) return;
  st.shown = visible.length;
  monaco.editor.setModelMarkers(model, OWNER, visible.map((d) => ({
    startLineNumber: d.line, startColumn: d.column, endLineNumber: d.endLine, endColumn: d.endColumn, message: d.message,
    severity: monaco.MarkerSeverity.Warning, source: "Querithm", ...(d.code ? { code: d.code } : {}),
  })));
}

function clear(st: State) {
  st.seq++;
  clearTimeout(st.showTimer);
  st.key = undefined;
  st.marks = [];
  if (st.shown) {
    st.shown = 0;
    if (!st.model.isDisposed()) monaco.editor.setModelMarkers(st.model, OWNER, []);
  }
}

/** The answer in the model's own lines and offsets: without the cells above it. */
function ownMarks(found: Diagnostic[], above: string): Diagnostic[] {
  if (!above) return found;
  const lines = above.split("\n").length - 1; // it ends with a separator's newline
  const move = (e: TextEdit): TextEdit => ({ ...e, offset: e.offset - above.length });
  return found.filter((d) => d.line > lines).map((d) => ({
    ...d, line: d.line - lines, endLine: d.endLine - lines,
    ...(d.fixes ? { fixes: d.fixes.map((f) => ({ ...f, edits: f.edits.map(move) })).filter((f) => f.edits.every((e) => e.offset >= 0)) } : {}),
  }));
}

/** The connection the names are looked up in; null when there is nothing to look them up in. */
function connectionOf(model: monaco.editor.ITextModel): { id: string; ctx: DocContext; sessionId?: string; schema: { schema?: string } } | null {
  const ctx = contextOf(model);
  const tab = ctx && useTabs.getState().tabs[ctx.tabId];
  if (!ctx?.profileId || !ctx.database || !tab || tab.readOnly || !useSettings.getState().checkNames) return null;
  const schema = schemaOf(ctx.profileId);
  // The tab's session on every engine, not only the session-owned ones: what it ran may have given it names of its own.
  const { sessionId } = tab;
  return { id: JSON.stringify([ctx.dialect, ctx.profileId, ctx.database, sessionId, schema.schema]), ctx, ...(sessionId ? { sessionId } : {}), schema };
}

async function check(key: string, st: State) {
  const { model } = st;
  if (model.isDisposed()) return;
  const connection = connectionOf(model);
  if (!connection?.ctx.schema || model.getValueLength() > MAX_TEXT) return clear(st);
  const { ctx, id } = connection;
  if (st.connection !== id) clear(st);
  st.connection = id;
  if (st.typed) st.typedAt = cursorOf(model);
  st.typed = false;
  const version = model.getVersionId();
  const entry = tabSnapshot(useTabs.getState().tabs[ctx.tabId]);
  const above = textAbove(key, ctx.tabId, ctx.dialect);
  const now = `${version}|${entry?.version}|${entry?.status}`;
  const length = model.getValueLength();
  const view = above.length + length > MAX_CHECKED ? (viewOf(model) ?? { from: 0, to: 0 }) : undefined;
  if (st.key === now && st.above === above && (!view || (view.from >= st.from && view.to <= st.to))) return show(st);
  const seq = ++st.seq;
  const cursor = cursorOf(model);
  let result: CheckResult;
  try {
    result = await rpc("lang.check", {
      docId: key, text: above + model.getValue(), dialect: ctx.dialect, profileId: ctx.profileId ?? null, database: ctx.database ?? null,
      ...(connection.sessionId ? { sessionId: connection.sessionId } : {}), ...connection.schema,
      ...(cursor !== undefined ? { offset: above.length + cursor } : {}),
      ...(view ? { from: above.length + view.from, to: above.length + view.to } : above ? { from: above.length, to: above.length + length } : {}),
    });
  } catch {
    // A newer request took its place: it answers. Else (out of time, the background service away) nothing is known of this
    // text: marks of an older one go. It is asked about again a few times, as the sidecar goes on from what it had found when
    // its time was up; after that the next change asks.
    if (st.seq !== seq || model.isDisposed()) return;
    if (st.version !== version) clear(st);
    if (model.getVersionId() === version && ++st.failed <= MAX_RETRIES) schedule(key, model);
    return;
  }
  st.failed = 0;
  if (st.seq !== seq || model.isDisposed() || model.getVersionId() !== version || connectionOf(model)?.id !== id) return;
  if (!result.ready) {
    // The schema is being read again: what it said about this very text stays until the new one answers.
    if (st.version !== version) clear(st);
    return;
  }
  Object.assign(st, { key: now, above, version, from: result.from - above.length, to: result.to - above.length, marks: ownMarks(result.diagnostics, above) });
  show(st);
}

function stateOf(key: string, model: monaco.editor.ITextModel): State {
  let st = states.get(key);
  if (st && st.model !== model) {
    forget(key);
    st = undefined;
  }
  if (!st) states.set(key, (st = { model, seq: 0, from: 0, to: 0, marks: [], shown: 0, editedAt: -CURSOR_PAUSE_MS, typed: false, failed: 0 }));
  return st;
}

function schedule(key: string, model: monaco.editor.ITextModel): State {
  const st = stateOf(key, model);
  clearTimeout(st.timer);
  st.timer = setTimeout(() => void check(key, st), CHECK_DELAY_MS);
  return st;
}

function forget(key: string) {
  const st = states.get(key);
  if (!st) return;
  clearTimeout(st.timer);
  clearTimeout(st.showTimer);
  st.seq++;
  states.delete(key);
}

/** The models in an editor now: a hidden one is checked when it is shown. */
function recheckShown() {
  for (const editor of monaco.editor.getEditors()) {
    const model = editor.getModel();
    const key = tabIdOfModel(model);
    if (!model || !key) continue;
    const st = schedule(key, model);
    // Another database or engine: the marks were about the one before, and go at once.
    if (st.shown && connectionOf(model)?.id !== st.connection) clear(st);
  }
}

/** The most JOINs offered for one column: its table may be reached by several keys. */
const MAX_JOINS = 3;

/**
 * The JOIN that brings in the table a "missing-join" mark names, as completion writes it for the same column (columnFirst.ts):
 * with the query's own names told apart from the new table's (`id` → `orders.id`), and only where every one of them can
 * be. Nothing outside a select list, in a query it does not understand, or where a join would change what is counted.
 */
function joinFixes(model: monaco.editor.ITextModel, d: Diagnostic): QuickFix[] {
  const ctx = contextOf(model);
  if (d.code !== "missing-join" || !ctx?.schema) return [];
  const text = model.getValue();
  const T = getStream(text, ctx.dialect).code;
  let word = lastStartingBefore(T, model.getOffsetAt({ lineNumber: d.endLine, column: d.endColumn }));
  // The mark is on the table's name (`customers.name`): completion is asked for the column alone, and answers with the table's.
  const table = isPunct(T[word + 1], ".") ? T[word] : undefined;
  if (table) word += 2;
  const t = T[word];
  if (t?.kind !== "ident" && t?.kind !== "qident") return [];
  const from = table?.start ?? t.start, gone = t.start - from;
  const asked = text.slice(0, from) + text.slice(t.start);
  const inText = (offset: number) => (offset >= from ? offset + gone : offset);
  const { autoAlias, aliasMask } = useSettings.getState();
  const { items } = complete({ text: asked, offset: t.end - gone, dialect: ctx.dialect, engine: ctx.engine, schema: ctx.schema, autoAlias: autoAlias && !table, aliasMask, foreignColumns: true, manual: true });
  const written = text.slice(from, t.end);
  return items.filter((i) => i.adds && i.detail && i.insertText && i.label.toLowerCase().startsWith(`${t.value.toLowerCase()} — `)
    && (!table || i.insertText.toLowerCase() === written.toLowerCase())).slice(0, MAX_JOINS).map((i) => ({
    title: `Add ${i.detail!.slice(i.detail!.indexOf("· adds ") + "· adds ".length)}`,
    edits: [
      ...(i.adds!.also ?? []).map((x) => ({ offset: inText(x.at), length: 0, text: x.text })),
      ...(!table && i.insertText !== written ? [{ offset: t.start, length: t.end - t.start, text: i.insertText! }] : []),
      { offset: inText(i.adds!.at), length: 0, text: i.adds!.text },
    ],
  }));
}

/** The fixes of the marks in <range>, as changes of exactly the text that was checked. */
export function quickFixes(model: monaco.editor.ITextModel, range: monaco.IRange, markers: readonly monaco.editor.IMarkerData[] = []): monaco.languages.CodeAction[] {
  const st = states.get(tabIdOfModel(model) ?? "");
  if (!st || st.version !== model.getVersionId() || st.connection !== connectionOf(model)?.id) return [];
  const start = model.getOffsetAt({ lineNumber: range.startLineNumber, column: range.startColumn });
  const end = model.getOffsetAt({ lineNumber: range.endLineNumber, column: range.endColumn });
  return st.marks.flatMap((d) => {
    if ((!d.fixes && d.code !== "missing-join") || model.getOffsetAt({ lineNumber: d.line, column: d.column }) > end || model.getOffsetAt({ lineNumber: d.endLine, column: d.endColumn }) < start) return [];
    const diagnostics = markers.filter((m) => m.message === d.message && m.startLineNumber === d.line && m.startColumn === d.column);
    const fixes = [...joinFixes(model, d), ...(d.fixes ?? [])];
    return fixes.map((f): monaco.languages.CodeAction => ({
      title: f.title, kind: "quickfix", ...(fixes.length === 1 ? { isPreferred: true } : {}), ...(diagnostics.length ? { diagnostics } : {}),
      edit: {
        edits: f.edits.map((e) => {
          const from = model.getPositionAt(e.offset), to = model.getPositionAt(e.offset + e.length);
          return {
            resource: model.uri, versionId: st.version,
            textEdit: { range: new monaco.Range(from.lineNumber, from.column, to.lineNumber, to.column), text: e.text },
          };
        }),
      },
    }));
  });
}

/** Called once with the editor's other providers; `context` and `schema` are theirs (providers.ts). */
export function installNameChecks(languages: readonly string[], context: typeof contextOf, schema: typeof schemaOf) {
  contextOf = context;
  schemaOf = schema;
  for (const lang of languages) {
    monaco.languages.registerCodeActionProvider(lang, {
      provideCodeActions: (model, range, ctx) => ({ actions: quickFixes(model, range, ctx.markers), dispose() {} }),
    }, { providedCodeActionKinds: ["quickfix"] });
  }
  onModelContent((key, model) => {
    const st = schedule(key, model);
    st.editedAt = Date.now();
    st.typed = true;
    st.failed = 0;
    // A cell's change may be to what the cells below it read: those are checked again when they are shown.
  });
  onModelDisposed(forget);
  onEditorCreated((editor) => {
    const again = () => {
      const model = editor.getModel();
      const key = tabIdOfModel(model);
      if (model && key) schedule(key, model);
    };
    editor.onDidChangeModel(again);
    editor.onDidChangeModelLanguage?.(again);
    // Only a script longer than one request reads is checked by parts.
    editor.onDidScrollChange?.((e) => { if (e.scrollTopChanged && (editor.getModel()?.getValueLength() ?? 0) > MAX_CHECKED) again(); });
    editor.onDidChangeCursorPosition(() => {
      const st = states.get(tabIdOfModel(editor.getModel()) ?? "");
      if (!st || st.typedAt === undefined || st.typed || cursorOf(st.model) === st.typedAt) return;
      st.typedAt = undefined;
      show(st);
    });
  });
  useSnapshots.subscribe((s, prev) => { if (s.entries !== prev.entries) recheckShown(); });
  useConnections.subscribe((s, prev) => { if (s.disconnected !== prev.disconnected) recheckShown(); });
  useSettings.subscribe((s, prev) => {
    if (s.checkNames === prev.checkNames) return;
    if (!s.checkNames) for (const st of states.values()) clear(st);
    recheckShown();
  });
  useTabs.subscribe((s, prev) => {
    if (s.tabs === prev.tabs) return;
    for (const editor of monaco.editor.getEditors()) {
      const id = modelOwner(tabIdOfModel(editor.getModel()));
      const [a, b] = [s.tabs[id ?? ""], prev.tabs[id ?? ""]];
      if (a && a !== b && (a.profileId !== b?.profileId || a.database !== b?.database || a.sessionId !== b?.sessionId)) return recheckShown();
    }
  });
}

/** Test hook: the documents with a state of their own. */
export const checksHeld = () => states.size;
