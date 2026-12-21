// Quick-diff bars (ARCHITECTURE §10 "Compare"): on a bound tab (Explorer → Modify), the main editor's gutter shows what
// changed since the definition was opened or last applied: a green bar on new lines, a blue one on changed lines and a
// red mark where lines were removed. Clicking one opens Compare with server at that change.
//
// The baseline is the text as opened (or as applied), kept here in memory: no server read, nothing written to disk, so a
// tab restored after a restart has no baseline and shows no bars until its next Apply. The diff runs in Monaco's editor
// worker (monacoInternals workerLineDiff, the compare dialog's own algorithm) on a hidden plaintext model of the
// baseline, after 300 ms without an edit; a keystroke only restarts that timer. Nothing here touches React (§12): the
// bars are decorations of the editor that shows the tab, so the compare dialog's editors (the same model) never draw them.
import { monaco } from "./monaco";
import { getModel, onEditorCreated, onModelContent, onModelDisposed, tabIdOfModel } from "./editors";
import { workerLineDiff, type LineDiff } from "./monacoInternals";
import { useTabs } from "../store/tabs";

/** Quiet time after the last edit before the diff runs. */
export const QUICK_DIFF_DEBOUNCE_MS = 300;
/** The worker gives up past this; no bars then (a text too different to diff in time). */
const MAX_DIFF_MS = 1000;

interface Entry {
  text: string;
  /** The baseline as a model the worker can read, made at the first diff. */
  model?: monaco.editor.ITextModel;
  /** The last diff's changes; undefined before the first one. */
  changes?: LineDiff[];
  /** The tab model's version those changes are of. */
  version?: number;
  /** No diff of this tab has been drawn yet (its first copies the baseline to the worker; timed apart for the bench). */
  fresh?: boolean;
  timer?: ReturnType<typeof setTimeout>;
  /** Bumped per request: an answer to an older one is dropped. */
  seq: number;
}

const entries = new Map<string, Entry>();
/**
 * The main editors (one per editor group), each with its bars. A collection works on the model its editor shows, and
 * Monaco removes an editor's own decorations from a model it switches away from (`_postDetachModelCleanup`), so one
 * collection per editor is set again each time it shows a bound tab.
 */
const mains = new Map<monaco.editor.ICodeEditor, monaco.editor.IEditorDecorationsCollection>();
let installed = false;
let barClicked: (tabId: string, line: number) => void = () => {};
let baselineSeq = 0;

/**
 * For the bench (§14 #3qdDiff): each diff's time, request to bars drawn (ms; the last 500), whether it was a tab's first
 * (its baseline copied to the worker then), and how many answers were dropped for a newer edit or request.
 */
export const quickDiffTimes: number[] = [];
export const quickDiffStats = { first: [] as number[], dropped: 0 };

/** The tab's baseline: the definition as opened or applied. Bars show while the tab is bound and has one. */
export function setBaseline(tabId: string, text: string) {
  // A tab gone meanwhile (closed while its Apply was read back): nothing would ever free the entry.
  if (!getModel(tabId)) return;
  const e = entries.get(tabId);
  if (e) {
    e.text = text;
    // A diff of the old baseline still on its way is dropped: its bars are not this baseline's.
    e.seq++;
    if (e.model && !e.model.isDisposed()) e.model.setValue(text);
  } else entries.set(tabId, { text, seq: 0, fresh: true });
  if (installed) schedule(tabId, 0);
}

export function baselineOf(tabId: string): string | undefined {
  return entries.get(tabId)?.text;
}

/** No bars for the tab any more (it was unbound, or it closed). */
export function clearBaseline(tabId: string) {
  const e = entries.get(tabId);
  if (!e) return;
  entries.delete(tabId);
  clearTimeout(e.timer);
  e.seq++;
  e.model?.dispose();
  // An editor showing another tab has no bars of this one (Monaco removed them at the switch).
  const model = getModel(tabId);
  if (model) for (const [ed, bars] of mains) if (ed.getModel() === model) bars.clear();
}

/** The change a bar on `line` stands for, and the line of the right text the compare opens on for it. */
export function barAt(changes: readonly LineDiff[], line: number): number | undefined {
  for (const c of changes) {
    const { start, endExclusive } = c.modified;
    if (start === endExclusive) {
      // Removed lines: marked on the line above them (on line 1 when they were at the top).
      if (Math.max(1, start - 1) === line) return start;
    } else if (line >= start && line < endExclusive) return start;
  }
  return undefined;
}

/** The bars for a diff: added and changed lines, and a mark where lines were removed. */
export function barDecorations(changes: readonly LineDiff[]): monaco.editor.IModelDeltaDecoration[] {
  const out: monaco.editor.IModelDeltaDecoration[] = [];
  for (const c of changes) {
    const { start, endExclusive } = c.modified;
    if (start === endExclusive) {
      const line = Math.max(1, start - 1);
      out.push(bar(line, line, start === 1 ? "q-qd q-qd-del q-qd-del-top" : "q-qd q-qd-del", "Lines removed here"));
    } else {
      const added = c.original.start === c.original.endExclusive;
      out.push(bar(start, endExclusive - 1, added ? "q-qd q-qd-add" : "q-qd q-qd-mod", added ? "Lines added" : "Lines changed"));
    }
  }
  return out;
}

const bar = (from: number, to: number, cls: string, what: string): monaco.editor.IModelDeltaDecoration => ({
  range: { startLineNumber: from, startColumn: 1, endLineNumber: to, endColumn: 1 },
  options: {
    isWholeLine: true, linesDecorationsClassName: cls,
    linesDecorationsTooltip: `${what} since this definition was opened or applied. Click to compare with the server.`,
  },
});

/** Once, at start: follows edits, the main editors and their models, and tabs that stop being bound or close. */
export function installQuickDiff(onBarClick: (tabId: string, line: number) => void) {
  barClicked = onBarClick;
  if (installed) return;
  installed = true;
  onEditorCreated((ed) => {
    if (mains.has(ed)) return;
    mains.set(ed, ed.createDecorationsCollection());
    ed.onDidChangeModel(() => {
      // The previous model's bars went with it (Monaco): a new collection, so their ids never reach this model (an id
      // can repeat across models, and a delta removes by id whoever owns it).
      mains.set(ed, ed.createDecorationsCollection());
      const tabId = tabIdOfModel(ed.getModel());
      if (!tabId || !entries.has(tabId)) return;
      // The tab just shown: its last bars at once when they are of its text as it is, then a fresh diff.
      paint(tabId);
      schedule(tabId, 0);
    });
    ed.onMouseDown((e) => {
      if (!e.event.leftButton || e.target.type !== monaco.editor.MouseTargetType.GUTTER_LINE_DECORATIONS) return;
      const el = e.target.element as HTMLElement | null;
      if (!el?.classList?.contains("q-qd")) return;
      const tabId = tabIdOfModel(ed.getModel());
      const line = e.target.position?.lineNumber;
      const changes = tabId ? entries.get(tabId)?.changes : undefined;
      // The removed-lines mark reaches 4 px into the next line: a click there is on the line below its bar.
      const at = changes && line ? barAt(changes, line) ?? (el.classList.contains("q-qd-del") ? barAt(changes, line - 1) : undefined) : undefined;
      if (!tabId || at === undefined) return;
      e.event.preventDefault();
      barClicked(tabId, at);
    });
    ed.onDidDispose(() => mains.delete(ed));
  });
  onModelContent((tabId) => {
    if (entries.has(tabId)) schedule(tabId, QUICK_DIFF_DEBOUNCE_MS);
  });
  onModelDisposed((key) => clearBaseline(key));
  // Unbound (its profile deleted, say): no baseline any more. A tab that left the store goes with its model.
  useTabs.subscribe((s, prev) => {
    if (s.tabs === prev.tabs) return;
    for (const id of [...entries.keys()]) if (s.tabs[id] && !s.tabs[id].boundObject) clearBaseline(id);
  });
  for (const id of entries.keys()) schedule(id, 0);
}

function schedule(tabId: string, ms: number) {
  const e = entries.get(tabId);
  if (!e) return;
  clearTimeout(e.timer);
  e.timer = setTimeout(() => void compute(tabId), ms);
}

/** The main editor that shows the tab now, if any (the diff waits for one: it is drawn there). */
function mainShowing(tabId: string): monaco.editor.ICodeEditor | undefined {
  const model = getModel(tabId);
  if (!model) return undefined;
  for (const ed of mains.keys()) if (ed.getModel() === model) return ed;
  return undefined;
}

async function compute(tabId: string) {
  const e = entries.get(tabId);
  const model = getModel(tabId);
  const ed = mainShowing(tabId);
  if (!e || !model || !ed) return;
  const seq = ++e.seq;
  const version = model.getVersionId();
  const t0 = performance.now();
  e.model ??= monaco.editor.createModel(e.text, "plaintext", monaco.Uri.parse(`inmemory://querithm/__baseline-${++baselineSeq}.txt`));
  let changes: LineDiff[] | undefined;
  try {
    changes = await workerLineDiff(ed, e.model.uri, model.uri, MAX_DIFF_MS);
  } catch {
    changes = undefined; // the worker failed: no bars rather than old ones
  }
  // Dropped: a newer request, the baseline replaced or gone, or the text edited meanwhile (that edit has its own).
  if (seq !== e.seq || entries.get(tabId) !== e || model.isDisposed() || model.getVersionId() !== version) {
    quickDiffStats.dropped++;
    return;
  }
  e.changes = changes ?? [];
  e.version = version;
  paint(tabId);
  const ms = performance.now() - t0;
  if (e.fresh) quickDiffStats.first.push(ms);
  else quickDiffTimes.push(ms);
  e.fresh = false;
  if (quickDiffTimes.length > 500) quickDiffTimes.shift();
  if (quickDiffStats.first.length > 50) quickDiffStats.first.shift();
}

/** Draws the tab's last bars in every main editor that shows it now. */
function paint(tabId: string) {
  const e = entries.get(tabId);
  const model = getModel(tabId);
  // Changes of an older text (edited while no main editor showed it) would mark the wrong lines: the next diff draws.
  if (!e?.changes || !model || e.version !== model.getVersionId()) return;
  const decorations = barDecorations(e.changes);
  for (const [ed, bars] of mains) if (ed.getModel() === model) bars.set(decorations);
}
