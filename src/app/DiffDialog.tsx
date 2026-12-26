import { useEffect, useRef, useState } from "react";
import { ask, type Dialog } from "../store/ui";
import { useSettings } from "../store/settings";
import { sameDefinition, useTabs } from "../store/tabs";
import { getModel } from "../editor/editors";
import { initMonaco, monaco } from "../editor/monaco";
import { addCommentEnter } from "../editor/commentEnter";
import { openDiffEditor } from "../editor/diffEditors";
import { fontOptions } from "./fontEffects";
import { Modal } from "./Modal";

/** One change of a diff, as Monaco's getLineChanges gives it: an end line of 0 means the side has no lines in it. */
export type LineChange = Pick<monaco.editor.ILineChange, "originalStartLineNumber" | "originalEndLineNumber" | "modifiedStartLineNumber" | "modifiedEndLineNumber">
  & { charChanges?: monaco.editor.ICharChange[] };

/** A side of the diff: the left (server) text is `original`, the right (the tab) is `modified`. */
export type Side = "original" | "modified";

export interface DiffSummary {
  added: number;
  removed: number;
  changes: number;
}

/** Lines added and removed, counted as git counts them: a changed line is one removed and one added. */
export function diffSummary(changes: readonly LineChange[]): DiffSummary {
  let added = 0, removed = 0;
  for (const c of changes) {
    if (c.modifiedEndLineNumber > 0) added += c.modifiedEndLineNumber - c.modifiedStartLineNumber + 1;
    if (c.originalEndLineNumber > 0) removed += c.originalEndLineNumber - c.originalStartLineNumber + 1;
  }
  return { added, removed, changes: changes.length };
}

/**
 * The line a change starts on in one side's text (the right one unless said), at most `lines` (that text's line count).
 * Where the side has no lines (a removal on the right, an insertion on the left) the change sits before the line after
 * it, which at the end of the text is the last line.
 */
export function changeStart(c: LineChange, lines = Infinity, side: Side = "modified") {
  const [start, end] = side === "modified" ? [c.modifiedStartLineNumber, c.modifiedEndLineNumber] : [c.originalStartLineNumber, c.originalEndLineNumber];
  return Math.max(1, Math.min(lines, end > 0 ? start : start + 1));
}

/**
 * The change Next (1) or Previous (−1) goes to from the cursor's line on `side`, as Monaco's own goToDiff picks it: the
 * first change that starts below the line, or the last that starts above it, wrapping at the ends. −1 when there is none.
 */
export function stepChange(changes: readonly LineChange[], line: number, dir: 1 | -1, lines = Infinity, side: Side = "modified"): number {
  if (!changes.length) return -1;
  // Read where reveal puts the cursor (a removal after the last line sits on it), or Next never leaves that change.
  if (dir > 0) {
    const i = changes.findIndex((c) => changeStart(c, lines, side) > line);
    return i < 0 ? 0 : i;
  }
  for (let i = changes.length - 1; i >= 0; i--) if (changeStart(changes[i], lines, side) < line) return i;
  return changes.length - 1;
}

/**
 * The change a line of the right text belongs to (a quick-diff bar clicked in the editor opens the compare there): the
 * one that holds the line, else the first that starts at or after it, else the last. −1 when there is none.
 */
export function changeAt(changes: readonly LineChange[], line: number, lines = Infinity): number {
  if (!changes.length) return -1;
  const holds = changes.findIndex((c) => {
    const start = changeStart(c, lines);
    const end = c.modifiedEndLineNumber > 0 ? c.modifiedEndLineNumber : start;
    return line >= start && line <= end;
  });
  if (holds >= 0) return holds;
  const after = changes.findIndex((c) => changeStart(c, lines) >= line);
  return after >= 0 ? after : changes.length - 1;
}

/**
 * Changed words: the parts of a changed line that differ, each on one line, as `{ line, start, end }` columns per side.
 * Only a change with lines on both sides, and only a part inside one line that is not the whole line: Monaco's own
 * marks draw a changed word and a block of new lines alike, so a block (several lines, or a whole line) gets none.
 */
export function changedWords(changes: readonly LineChange[], lineLength: (side: Side, line: number) => number) {
  const out: Record<Side, { line: number; start: number; end: number }[]> = { original: [], modified: [] };
  for (const c of changes) {
    if (c.originalEndLineNumber === 0 || c.modifiedEndLineNumber === 0) continue;
    for (const w of c.charChanges ?? []) {
      for (const side of ["original", "modified"] as const) {
        const [l1, c1, l2, c2] = side === "original"
          ? [w.originalStartLineNumber, w.originalStartColumn, w.originalEndLineNumber, w.originalEndColumn]
          : [w.modifiedStartLineNumber, w.modifiedStartColumn, w.modifiedEndLineNumber, w.modifiedEndColumn];
        if (l1 !== l2 || l1 < 1 || c2 <= c1) continue;
        if (c1 <= 1 && c2 >= lineLength(side, l1) + 1) continue; // the whole line
        out[side].push({ line: l1, start: c1, end: c2 });
      }
    }
  }
  return out;
}

const sameChanges = (a: readonly LineChange[], b: readonly LineChange[]) =>
  a.length === b.length && a.every((c, i) => c.modifiedStartLineNumber === b[i].modifiedStartLineNumber && c.modifiedEndLineNumber === b[i].modifiedEndLineNumber
    && c.originalStartLineNumber === b[i].originalStartLineNumber && c.originalEndLineNumber === b[i].originalEndLineNumber);

/** Puts the cursor on a change and shows it in the middle of the view (the right side; the left one scrolls with it). */
function reveal(ed: monaco.editor.IStandaloneDiffEditor, c: LineChange) {
  const right = ed.getModifiedEditor();
  const lines = right.getModel()?.getLineCount() ?? 1;
  const start = changeStart(c, lines);
  const end = c.modifiedEndLineNumber > 0 ? Math.min(c.modifiedEndLineNumber, lines) : start;
  right.setPosition({ lineNumber: start, column: 1 });
  right.revealLinesInCenter(start, end);
}

/**
 * F7 / Alt+F5 go to the next change, with Shift to the previous one (ARCHITECTURE §10 "Compare"; Alt+F5 is VS Code's
 * next-change key). F7 is Monaco's accessible diff viewer there: the dialog's "Accessible view" button opens it instead.
 */
function stepKey(e: KeyboardEvent): 1 | -1 | 0 {
  if (e.ctrlKey || e.metaKey) return 0;
  if (e.key === "F7" && !e.altKey) return e.shiftKey ? -1 : 1;
  if (e.key === "F5" && e.altKey) return e.shiftKey ? -1 : 1;
  return 0;
}

/** Unchanged text folds to 3 lines around each change; given whole on every update, not left to Monaco's defaults. */
const FOLD = { contextLineCount: 3, minimumLineCount: 3, revealLineCount: 20 };

const plural = (n: number, word: string) => `${n} ${word}${n === 1 ? "" : "s"}`;

/**
 * Two texts in Monaco's diff editor (Compare with server, the Apply conflict): it opens on the first change, steps
 * between changes with a counter, folds the unchanged text, and says how much changed. With `rightTabId` (Compare with
 * server) the right side is the tab's own model: edits land in the tab, revert arrows and Reset put the server's text
 * back, and the dialog disposes only the server's model. The main editor stays the one shared editor (§12); this is
 * the separate viewer it always was. Otherwise both sides are read-only copies (the Apply conflict, a yes/no question).
 */
export function DiffDialog({ d, close }: { d: Extract<Dialog, { kind: "diff" }>; close: () => void }) {
  const host = useRef<HTMLDivElement>(null);
  const editor = useRef<monaco.editor.IStandaloneDiffEditor | null>(null);
  const changes = useRef<LineChange[]>([]);
  const [ignoreWs, setIgnoreWs] = useState(!d.showWhitespace);
  const [fullText, setFullText] = useState(false);
  const layout = useSettings((s) => s.diffLayout);
  const [summary, setSummary] = useState<DiffSummary | null>(null);
  /** The change the last step went to; -1 before the first one, or once the changes are no longer the ones it counted. */
  const [index, setIndex] = useState(-1);
  // The tab's own model, when it is there as the dialog opens (fixed for the dialog's life).
  const [live] = useState(() => !!d.rightTabId && !!getModel(d.rightTabId));
  const tabState = useTabs((s) => (live ? s.tabs[d.rightTabId!] : undefined));
  // Applied or bound to another object since the left text was read: that text is no longer the server's, so nothing
  // from it is written to the tab (no revert, no Reset) until the user compares again.
  // Only the definition counts: an Apply still checking may find the object by a new id, which changes nothing read.
  const stale = live && !!d.bound && !sameDefinition(tabState?.boundObject, d.bound);
  const editable = live && !!tabState && !tabState.readOnly && !stale;
  const unsaved = live ? !!tabState?.filePath && !!tabState.dirty : !!d.rightUnsaved;
  // The options the editor is created with; later changes go through updateOptions below.
  const initial = useRef({ ignoreWs, fullText, layout, editable });
  const doneRef = useRef<(ok: boolean) => void>(() => {});
  /** Monaco's accessible diff viewer is showing (it hides both editors): Next and Previous would step nothing visible. */
  const [reading, setReading] = useState(false);
  /** The side whose editor had text focus last: Next and Previous step from its cursor (a toolbar click takes the focus). */
  const lastSide = useRef<Side>("modified");
  /** The open "Reset this tab…?" question's answer: given "no" when the dialog closes, so the question goes with it. */
  const question = useRef<((ok: boolean) => void) | null>(null);

  useEffect(() => {
    initMonaco();
    const { ignoreWs: ws, fullText: full, layout: how, editable: edit } = initial.current;
    const original = monaco.editor.createModel(d.left, d.language);
    const own = live ? getModel(d.rightTabId!) : undefined;
    const modified = own ?? monaco.editor.createModel(d.right, d.language);
    // Through openDiffEditor: our own view model (Monaco 0.52's setModel({ original, modified }) one is never disposed and
    // listens to the tab's model for the tab's whole life), taken off Monaco's list of diff editors when closed.
    let diff: ReturnType<typeof openDiffEditor>;
    try {
      diff = openDiffEditor(host.current!, {
        // Revert arrows on the right side when it is the tab's and may be edited (Monaco draws them side by side only); its
        // newer gutter menu is off, as the arrows need it to be.
        readOnly: !edit, renderMarginRevertIcon: edit, renderGutterMenu: false, automaticLayout: true, ignoreTrimWhitespace: ws, renderSideBySide: how === "sideBySide",
        // The layout is the user's choice (saved): never switched to inline behind a "Side by side" that still shows pressed.
        useInlineViewWhenSpaceIsLimited: false, minimap: { enabled: false }, ...fontOptions(),
        originalEditable: false, scrollBeyondLastLine: false,
        // No current-line fill under the diff tints, also while the right side is edited: their contrast is checked on --q-bg.
        renderLineHighlight: "none",
        hideUnchangedRegions: { enabled: !full, ...FOLD },
      }, original, modified);
    } catch (e) {
      // Not left behind when the editor could not be made (never the tab's own model).
      original.dispose();
      if (!own) modified.dispose();
      throw e;
    }
    const ed = diff.editor;
    editor.current = ed;
    const left = ed.getOriginalEditor(), right = ed.getModifiedEditor();
    // The tab's SQL is typed here too: Enter goes on with a block comment as in the main editor (off while the side is read-only).
    const enter = own && addCommentEnter(right, monaco.KeyCode.Enter);
    // Changed words, marked by the dialog's own editors only (an editor's decorations are drawn by that editor alone: the
    // tab's model is the main editor's too).
    const words = { original: left.createDecorationsCollection(), modified: right.createDecorationsCollection() };
    // The tab closes (its model goes) while the dialog is open: let go of the model first, then close.
    const gone = own?.onWillDispose(() => {
      words.original.clear();
      words.modified.clear();
      ed.setModel(null);
      doneRef.current(false);
    });
    // Opens on the first change once the diff is there (or on the change a quick-diff bar was clicked at); a diff that
    // never computes leaves the view at the top.
    let revealed = false;
    const sub = ed.onDidUpdateDiff(() => {
      const list: LineChange[] = ed.getLineChanges() ?? [];
      if (!sameChanges(list, changes.current)) setIndex(-1);
      changes.current = list;
      setSummary(diffSummary(list));
      const lineLength = (side: Side, line: number) => {
        const m = (side === "original" ? left : right).getModel();
        return m && line <= m.getLineCount() ? m.getLineMaxColumn(line) - 1 : 0;
      };
      const marks = changedWords(list, lineLength);
      for (const side of ["original", "modified"] as const)
        words[side].set(marks[side].map((w) => ({
          range: { startLineNumber: w.line, startColumn: w.start, endLineNumber: w.line, endColumn: w.end },
          options: { inlineClassName: side === "original" ? "q-diff-word-remove" : "q-diff-word-insert" },
        })));
      if (!revealed && list.length) {
        revealed = true;
        const first = d.revealLine ? changeAt(list, d.revealLine, right.getModel()?.getLineCount() ?? Infinity) : 0;
        reveal(ed, list[first]);
        setIndex(first);
      }
    });
    // The cursor moved by the user (a click, a key, typing), not by a step: the counter no longer claims a place.
    const moved = (e: monaco.editor.ICursorPositionChangedEvent) => { if (e.source !== "api") setIndex(-1); };
    const cursorSubs = [
      left.onDidChangeCursorPosition(moved), right.onDidChangeCursorPosition(moved),
      left.onDidFocusEditorText(() => { lastSide.current = "original"; }), right.onDidFocusEditorText(() => { lastSide.current = "modified"; }),
    ];
    // Monaco's accessible diff viewer hides both editors (visibility: hidden on their containers) while it shows; it
    // reports this by no public event, so the containers' style is watched.
    const watched = right.getContainerDomNode();
    const viewer = new MutationObserver(() => setReading(watched.style.visibility === "hidden"));
    viewer.observe(watched, { attributes: true, attributeFilter: ["style"] });
    return () => {
      viewer.disconnect();
      gone?.dispose();
      sub.dispose();
      cursorSubs.forEach((c) => c.dispose());
      enter?.dispose();
      editor.current = null;
      changes.current = [];
      // The marks first, while the editors still show the models (a collection clears on the model shown now).
      words.original.clear();
      words.modified.clear();
      // Lets go of the models, then the editor and its view model, and takes it off Monaco's list.
      diff.dispose();
      original.dispose();
      // Never the tab's own model: it stays the tab's, on the main editor, with its undo.
      if (!own) modified.dispose();
      // A Reset question still open goes with the dialog (answering it later would do nothing).
      question.current?.(false);
    };
  }, [d, live]);
  useEffect(() => editor.current?.updateOptions({ readOnly: !editable, renderMarginRevertIcon: editable }), [editable]);
  // The tab went away (closed) by a path that kept its model: close too.
  const tabGone = live && !tabState;
  useEffect(() => { if (tabGone) doneRef.current(false); }, [tabGone]);
  useEffect(() => editor.current?.updateOptions({ ignoreTrimWhitespace: ignoreWs }), [ignoreWs]);
  useEffect(() => editor.current?.updateOptions({ hideUnchangedRegions: { enabled: !fullText, ...FOLD } }), [fullText]);
  useEffect(() => {
    editor.current?.updateOptions({ renderSideBySide: layout === "sideBySide" });
    // Inline shows the right side's cursor only: steps go on from there, not from a left one no longer seen.
    lastSide.current = "modified";
  }, [layout]);

  const step = (dir: 1 | -1) => {
    const ed = editor.current, list = changes.current;
    if (!ed || !list.length) return;
    // While the accessible diff viewer shows, a step moves its reader (the editors under it are hidden).
    if (reading) {
      if (dir > 0) ed.accessibleDiffViewerNext();
      else ed.accessibleDiffViewerPrev();
      return;
    }
    // From the cursor of the side the user was in last: a click on the left, then F7 or Next, steps from there.
    const side: Side = ed.getOriginalEditor().hasTextFocus() ? "original" : ed.getModifiedEditor().hasTextFocus() ? "modified" : lastSide.current;
    const from = side === "original" ? ed.getOriginalEditor() : ed.getModifiedEditor();
    const lines = from.getModel()?.getLineCount() ?? Infinity;
    const i = stepChange(list, from.getPosition()?.lineNumber ?? 0, dir, lines, side);
    reveal(ed, list[i]);
    // The left cursor moves too (Monaco keeps each side's own): the next step from there goes on, not back to this one.
    if (side === "original") from.setPosition({ lineNumber: changeStart(list[i], lines, "original"), column: 1 });
    setIndex(i);
  };
  // F7 / Alt+F5 anywhere in the dialog, before Monaco's own F7 (its accessible diff viewer) and the app's F5 (Run).
  const stepRef = useRef(step);
  stepRef.current = step;
  useEffect(() => {
    const box = host.current?.closest<HTMLElement>("[data-q-modal-box]");
    if (!box) return;
    const onKey = (e: KeyboardEvent) => {
      const dir = stepKey(e);
      // Inside Monaco's accessible diff viewer F7 is its own: it moves the reader from change to change.
      if (!dir || (e.target as Element | null)?.closest?.(".diff-review")) return;
      e.preventDefault();
      e.stopPropagation();
      stepRef.current(dir);
    };
    box.addEventListener("keydown", onKey, true);
    return () => box.removeEventListener("keydown", onKey, true);
  }, []);
  // Escape inside the editors goes to Monaco first (the host is data-own-escape, so the dialog's own Escape skips it):
  // it closes the suggestion list, parameter hints, a snippet, extra cursors or the accessible diff viewer, or collapses
  // a selection (as in VS Code), and only an Escape Monaco left alone closes the dialog.
  useEffect(() => {
    const el = host.current;
    if (!el) return;
    const onKey = (e: KeyboardEvent) => {
      if (e.key !== "Escape" || e.defaultPrevented || e.isComposing) return;
      // Escape in a Monaco hover (Ctrl+K Ctrl+I, a link in one) hides the hover without marking the key handled.
      if ((e.target as Element | null)?.closest?.(".monaco-hover")) return;
      e.preventDefault();
      doneRef.current(false);
    };
    el.addEventListener("keydown", onKey);
    return () => el.removeEventListener("keydown", onKey);
  }, []);

  const done = (ok: boolean) => {
    if (d.resolve) d.resolve(ok);
    else close();
  };
  doneRef.current = done;
  /** Reset tab to server: after a yes, the whole tab becomes the server's text in one undo step (Ctrl+Z brings it back). */
  const reset = async () => {
    const ok = await ask<boolean>((resolve) => {
      question.current = resolve;
      return {
        kind: "confirm", title: "Reset this tab to the server's text?", ok: "Reset tab", danger: true, resolve,
        body: "Everything in the tab is replaced with the server's definition. Ctrl+Z in the tab brings your text back.",
      };
    });
    question.current = null;
    const right = editor.current?.getModifiedEditor();
    const model = right?.getModel();
    // Checked again after the question, from the store itself (a render may not have run yet): the tab may have closed,
    // turned read-only, been applied or bound otherwise meanwhile.
    const now = d.rightTabId ? useTabs.getState().tabs[d.rightTabId] : undefined;
    if (!ok || !right || !model || !now || now.readOnly || (d.bound && !sameDefinition(now.boundObject, d.bound))) return;
    right.pushUndoStop();
    right.executeEdits("querithm.resetToServer", [{ range: model.getFullModelRange(), text: d.left }]);
    right.pushUndoStop();
  };
  const apply = () => {
    done(false);
    d.onApply?.();
  };
  const n = summary?.changes ?? 0;
  const counter = !summary ? "Comparing…" : n === 0 ? (ignoreWs ? "No changes (whitespace ignored)" : "No changes") : index < 0 ? plural(n, "change") : `Change ${index + 1} of ${n}`;
  const setLayout = (diffLayout: "sideBySide" | "inline") => useSettings.getState().set({ diffLayout });
  return (
    <Modal
      title={d.title}
      onClose={() => done(false)}
      width="92vw"
      height="85vh"
      danger={!!d.okLabel}
      // A danger dialog (the Apply conflict) is red all round already: the rule would only recolour its top edge.
      topRule={d.prod && !d.okLabel ? "var(--q-env-prod)" : undefined}
      bodyClassName="p-4 flex flex-col gap-2"
      footer={
        <>
          <label className="flex items-center gap-1.5 mr-auto text-muted">
            <input type="checkbox" checked={ignoreWs} onChange={(e) => setIgnoreWs(e.target.checked)} /> Ignore whitespace
          </label>
          {live && editable && (
            <>
              <button className="q-btn" title="Replace the whole tab with the server's text (asks first; Ctrl+Z undoes it)" onClick={() => void reset()}>Reset tab to server</button>
              {d.onApply && <button className="q-btn q-btn-primary" title="Close this and apply the tab to the server, with Apply's checks" onClick={apply}>Apply…</button>}
            </>
          )}
          <button className="q-btn" data-modal-cancel onClick={() => done(false)}>{d.okLabel ? "Cancel" : "Close"}</button>
          {d.okLabel && <button className="q-btn q-btn-danger" onClick={() => done(true)}>{d.okLabel}</button>}
        </>
      }
    >
      {stale && (
        <div role="alert" className="shrink-0 text-warn font-semibold">
          This tab was applied or bound to another object after the server's text was read. The right side is read-only now: close this and compare again.
        </div>
      )}
      <div className="flex items-center gap-2 shrink-0">
        {/* Off while the accessible diff viewer shows: there F7 / Shift+F7 move its reader. */}
        <button className="q-btn h-[24px]" disabled={!n || reading} title="Previous change (Shift+F7)" aria-keyshortcuts="Shift+F7 Shift+Alt+F5" onClick={() => step(-1)}>↑ Previous</button>
        <button className="q-btn h-[24px]" disabled={!n || reading} title="Next change (F7)" aria-keyshortcuts="F7 Alt+F5" onClick={() => step(1)}>↓ Next</button>
        <span role="status" className="text-muted tabular-nums">{counter}</span>
        {/* Monaco's screen-reader view of the changes, line by line (its own F7, which steps here). */}
        <button className="q-btn h-[24px]" disabled={!n} title="Read the changes line by line (accessible diff viewer)" onClick={() => editor.current?.accessibleDiffViewerNext()}>Accessible view</button>
        <span className="flex-1" />
        <label className="flex items-center gap-1.5 text-muted">
          <input type="checkbox" checked={fullText} onChange={(e) => setFullText(e.target.checked)} /> Show full text
        </label>
        <div role="group" aria-label="Layout" className="flex gap-1">
          <button className={`q-btn h-[24px] ${layout === "sideBySide" ? "border-accent text-accent" : ""}`} aria-pressed={layout === "sideBySide"} onClick={() => setLayout("sideBySide")}>Side by side</button>
          <button className={`q-btn h-[24px] ${layout === "inline" ? "border-accent text-accent" : ""}`} aria-pressed={layout === "inline"} onClick={() => setLayout("inline")}>Inline</button>
        </div>
      </div>
      <div className="grid grid-cols-[1fr_auto_1fr] items-center gap-3 text-[11px] font-bold shrink-0">
        <span className="truncate text-diff-remove-bar" data-q-diff-side="left">
          <span aria-hidden>● </span>{d.leftTitle}{d.leftSource && <span className="font-normal"> · {d.leftSource}</span>}
        </span>
        <span className="q-mono whitespace-nowrap" data-q-diff-summary>
          {summary && (
            <>
              <span aria-hidden data-q-diff-shown>
                <span className="text-diff-insert-bar">+{summary.added}</span>{" "}
                <span className="text-diff-remove-bar">−{summary.removed}</span>{" "}
                <span className="text-muted font-normal">· {plural(summary.changes, "change")}</span>
              </span>
              <span className="sr-only">{`${plural(summary.added, "line")} added, ${summary.removed} removed, ${plural(summary.changes, "change")}`}</span>
            </>
          )}
        </span>
        <span className="truncate justify-self-end text-diff-insert-bar" data-q-diff-side="right">
          <span aria-hidden>● </span>{d.rightTitle}
          {unsaved && <span className="ml-1.5 px-1 rounded border border-line font-normal text-muted">unsaved</span>}
        </span>
      </div>
      <div ref={host} data-own-escape="" className="flex-1 min-h-0 border border-line rounded" />
    </Modal>
  );
}
