import { useEffect, useRef, useState } from "react";
import type { Dialog } from "../store/ui";
import { useSettings } from "../store/settings";
import { initMonaco, monaco } from "../editor/monaco";
import { fontOptions } from "./fontEffects";
import { Modal } from "./Modal";

/** One change of a diff, as Monaco's getLineChanges gives it: an end line of 0 means the side has no lines in it. */
export type LineChange = Pick<monaco.editor.ILineChange, "originalStartLineNumber" | "originalEndLineNumber" | "modifiedStartLineNumber" | "modifiedEndLineNumber">;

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
 * The line a change starts on in the right text, at most `lines` (its line count). A removal has no lines there: it sits
 * before the line after it, which for a removal at the end is the last line.
 */
export const changeStart = (c: LineChange, lines = Infinity) =>
  Math.max(1, Math.min(lines, c.modifiedEndLineNumber > 0 ? c.modifiedStartLineNumber : c.modifiedStartLineNumber + 1));

/**
 * The change Next (1) or Previous (−1) goes to from the cursor's line, as Monaco's own goToDiff picks it: the first change
 * that starts below the line, or the last that starts above it, wrapping at the ends. −1 when there is none.
 */
export function stepChange(changes: readonly LineChange[], line: number, dir: 1 | -1, lines = Infinity): number {
  if (!changes.length) return -1;
  // Read where reveal puts the cursor (a removal after the last line sits on it), or Next never leaves that change.
  if (dir > 0) {
    const i = changes.findIndex((c) => changeStart(c, lines) > line);
    return i < 0 ? 0 : i;
  }
  for (let i = changes.length - 1; i >= 0; i--) if (changeStart(changes[i], lines) < line) return i;
  return changes.length - 1;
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
 * F7 / Alt+F5 go to the next change, with Shift to the previous one (plan compare-with-server; Alt+F5 is VS Code's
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
 * between changes with a counter, folds the unchanged text, and says how much changed. The texts are copies: nothing in
 * it edits a tab.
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
  // The options the editor is created with; later changes go through updateOptions below.
  const initial = useRef({ ignoreWs, fullText, layout });

  useEffect(() => {
    initMonaco();
    const { ignoreWs: ws, fullText: full, layout: how } = initial.current;
    const ed = monaco.editor.createDiffEditor(host.current!, {
      readOnly: true, automaticLayout: true, ignoreTrimWhitespace: ws, renderSideBySide: how === "sideBySide",
      // The layout is the user's choice (saved): never switched to inline behind a "Side by side" that still shows pressed.
      useInlineViewWhenSpaceIsLimited: false, minimap: { enabled: false }, ...fontOptions(),
      originalEditable: false, scrollBeyondLastLine: false,
      // A read-only viewer: no current-line fill under the diff tints (their contrast is checked on --q-bg).
      renderLineHighlight: "none",
      hideUnchangedRegions: { enabled: !full, ...FOLD },
    });
    const original = monaco.editor.createModel(d.left, d.language);
    const modified = monaco.editor.createModel(d.right, d.language);
    ed.setModel({ original, modified });
    editor.current = ed;
    // Opens on the first change once the diff is there; a diff that never computes leaves the view at the top.
    let revealed = false;
    const sub = ed.onDidUpdateDiff(() => {
      const list = ed.getLineChanges() ?? [];
      if (!sameChanges(list, changes.current)) setIndex(-1);
      changes.current = list;
      setSummary(diffSummary(list));
      if (!revealed && list.length) {
        revealed = true;
        reveal(ed, list[0]);
        setIndex(0);
      }
    });
    return () => {
      sub.dispose();
      editor.current = null;
      changes.current = [];
      ed.dispose();
      original.dispose();
      modified.dispose();
    };
  }, [d]);
  useEffect(() => editor.current?.updateOptions({ ignoreTrimWhitespace: ignoreWs }), [ignoreWs]);
  useEffect(() => editor.current?.updateOptions({ hideUnchangedRegions: { enabled: !fullText, ...FOLD } }), [fullText]);
  useEffect(() => editor.current?.updateOptions({ renderSideBySide: layout === "sideBySide" }), [layout]);

  const step = (dir: 1 | -1) => {
    const ed = editor.current, list = changes.current;
    if (!ed || !list.length) return;
    const right = ed.getModifiedEditor();
    const i = stepChange(list, right.getPosition()?.lineNumber ?? 0, dir, right.getModel()?.getLineCount() ?? Infinity);
    reveal(ed, list[i]);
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

  const done = (ok: boolean) => {
    if (d.resolve) d.resolve(ok);
    else close();
  };
  const n = summary?.changes ?? 0;
  const counter = !summary ? "Comparing…" : n === 0 ? "No changes" : index < 0 ? plural(n, "change") : `Change ${index + 1} of ${n}`;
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
          <button className="q-btn" data-modal-cancel onClick={() => done(false)}>{d.okLabel ? "Cancel" : "Close"}</button>
          {d.okLabel && <button className="q-btn q-btn-danger" onClick={() => done(true)}>{d.okLabel}</button>}
        </>
      }
    >
      <div className="flex items-center gap-2 shrink-0">
        <button className="q-btn h-[24px]" disabled={!n} title="Previous change (Shift+F7)" aria-keyshortcuts="Shift+F7 Shift+Alt+F5" onClick={() => step(-1)}>↑ Previous</button>
        <button className="q-btn h-[24px]" disabled={!n} title="Next change (F7)" aria-keyshortcuts="F7 Alt+F5" onClick={() => step(1)}>↓ Next</button>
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
        <span className="truncate text-diff-remove" data-q-diff-side="left">
          <span aria-hidden>● </span>{d.leftTitle}{d.leftSource && <span className="font-normal"> · {d.leftSource}</span>}
        </span>
        <span className="q-mono whitespace-nowrap" data-q-diff-summary>
          {summary && (
            <>
              <span aria-hidden data-q-diff-shown>
                <span className="text-diff-insert">+{summary.added}</span>{" "}
                <span className="text-diff-remove">−{summary.removed}</span>{" "}
                <span className="text-muted font-normal">· {plural(summary.changes, "change")}</span>
              </span>
              <span className="sr-only">{`${plural(summary.added, "line")} added, ${summary.removed} removed, ${plural(summary.changes, "change")}`}</span>
            </>
          )}
        </span>
        <span className="truncate justify-self-end text-diff-insert" data-q-diff-side="right">
          <span aria-hidden>● </span>{d.rightTitle}
          {d.rightUnsaved && <span className="ml-1.5 px-1 rounded border border-line font-normal text-muted">unsaved</span>}
        </span>
      </div>
      <div ref={host} className="flex-1 min-h-0 border border-line rounded" />
    </Modal>
  );
}
