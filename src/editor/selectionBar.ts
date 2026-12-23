// The selection bar (slice S2 of the two-row top bar, ARCHITECTURE §12): after a mouse
// selection, a small bar beside it offers Comment and Run selection with their shortcuts, for the select → comment → run
// loop users repeat all day. Plain DOM in a Monaco content widget, one per editor, no React.
//
// - It shows 200 ms after a mouse-up that leaves a selection, never for a keyboard selection, at the selection's active
//   end: below it when the selection was made downwards, above it when upwards; when there is no room there, beyond the
//   other end; never over the selection (with no room either side it does not show).
// - It hides on Esc (the first Esc: the selection stays), typing or any other key the editor sees (app shortcuts are
//   handled before it: F5 ends it through the run starting, Ctrl+/ through the edit), a selection change, a scroll, a
//   resize, blur, a new mouse press, a model change, the setting turned off, the tab's run starting, a run or plan that
//   refused the selection (hideSelectionBars: F5 on lines that are only comments starts nothing, and the toast's "Press
//   Esc" must reach Monaco, not this bar), and the editor's disposal.
// - Clicks in its first 300 ms are ignored: the bar appears under a pointer that is still moving.
// - Nothing listens per keystroke while it is hidden: only the editor's mouse events and dispose. The listeners that
//   hide it exist only between a mouse-up and the hide (CLAUDE.md "Zero frame drops on hot paths").
// - Run reads what the selection holds from the engine's tokens (selectionScope.ts, S0's rule): a selection of comments or
//   blank space greys Run with the reason, as the top bar's count says it.
import type { monaco } from "./monaco";
import { onEditorCreated, tabIdOfModel } from "./editors";
import { readSelection } from "./selectionScope";
import { useSettings } from "../store/settings";
import { useTabs } from "../store/tabs";

/** The bar shows this long after the mouse-up, so a quick select-and-type never flashes it. */
export const SHOW_DELAY_MS = 200;
/** Clicks this soon after it appeared are ignored (a pointer still moving after the drag). */
export const CLICK_GUARD_MS = 300;
/** The bar's height with its margin (tokens.css `.q-selection-bar`): the room it needs above or below a line. */
export const BAR_ROOM_PX = 30;

const ID = "querithm.selectionBar";
/** Monaco's MouseTargetType for a press that selects: GUTTER_LINE_NUMBERS, CONTENT_TEXT, CONTENT_EMPTY. */
const MADE_BY_PRESS = new Set([3, 6, 7]);
// Monaco's ContentWidgetPositionPreference (editor.api.d.ts), as numbers so this module does not load Monaco itself.
const ABOVE = 1 as monaco.editor.ContentWidgetPositionPreference;
const BELOW = 2 as monaco.editor.ContentWidgetPositionPreference;

/** What the app supplies: the actions, the shortcuts as the user bound them, and where the tab runs. */
export interface SelectionBarHost {
  /** The shortcuts shown on the bar ("" when unbound). */
  keys(): { comment: string; run: string };
  /** The tab's target: Production (the label and colour change), or why Run cannot run now. */
  target(tabId: string): { prod: boolean; color?: string; unavailable?: string };
  /** Toggle line comments on the editor's selection (Ctrl+/). */
  comment(editor: monaco.editor.ICodeEditor): void;
  /** Run the tab's selection (F5). */
  run(tabId: string): void;
  /** "Don't show again" was chosen (the setting is already off): tell the user where to turn it back on. */
  turnedOff(): void;
  /** Timers and clock; tests pass their own. */
  timers?: { set(f: () => void, ms: number): unknown; clear(id: unknown): void; now(): number };
}

type Sel = monaco.Selection;
type Pos = { lineNumber: number; column: number };

/**
 * Where the bar goes for `sel`: beyond its active end (below for a downward selection, above for an upward one), else
 * beyond its other end; null when neither line is in view with room for the bar (it would cover the selection).
 */
export function placeBar(editor: monaco.editor.ICodeEditor, sel: Sel, room = BAR_ROOM_PX): { position: Pos; preference: monaco.editor.ContentWidgetPositionPreference } | null {
  const start = { lineNumber: sel.startLineNumber, column: sel.startColumn };
  const end = { lineNumber: sel.endLineNumber, column: sel.endColumn };
  const down = sel.positionLineNumber === sel.endLineNumber && sel.positionColumn === sel.endColumn;
  const tries = down
    ? [{ position: end, preference: BELOW }, { position: start, preference: ABOVE }]
    : [{ position: start, preference: ABOVE }, { position: end, preference: BELOW }];
  const info = editor.getLayoutInfo();
  const height = info.height - (info.horizontalScrollbarHeight ?? 0);
  for (const t of tries) {
    const p = editor.getScrolledVisiblePosition(t.position);
    if (!p || p.top < 0 || p.top + p.height > height) continue;
    if (t.preference === BELOW ? p.top + p.height + room <= height : p.top - room >= 0) return t;
  }
  return null;
}

// The app's own icons (icons.tsx `comment`, `play`, `close`), as markup: this bar is plain DOM. selectionBar.test.tsx
// checks they match the React ones.
const SVG = (inner: string) =>
  `<svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.75" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">${inner}</svg>`;
export const BAR_ICONS = {
  comment: '<path d="M4 5h16" opacity="0.4"></path><path d="M4 10h3.5M10.5 10h9.5M4 15h3.5M10.5 15h7.5"></path><path d="M4 20h13" opacity="0.4"></path>',
  play: '<path d="M7 4.5v15l12-7.5z" fill="currentColor" stroke="none"></path>',
  close: '<path d="M6 6l12 12M18 6L6 18"></path>',
};

interface BarDom {
  /** The widget's node: Monaco sets its position and `display`, so the bar's own flex box is the child. */
  host: HTMLDivElement;
  root: HTMLDivElement;
  comment: HTMLButtonElement;
  commentLabel: HTMLSpanElement;
  commentKey: HTMLElement;
  run: HTMLButtonElement;
  runLabel: HTMLSpanElement;
  runKey: HTMLElement;
  off: HTMLButtonElement;
}

function button(doc: Document, action: string, icon: string, cls = ""): { b: HTMLButtonElement; label: HTMLSpanElement; key: HTMLElement } {
  const b = doc.createElement("button");
  b.type = "button";
  b.className = `q-sb-btn ${cls}`.trim();
  b.dataset.qSb = action;
  // Never a Tab stop: the editor keeps focus (Monaco's suppressMouseDown), and the shortcuts are the keyboard way.
  b.tabIndex = -1;
  b.innerHTML = SVG(icon);
  const label = doc.createElement("span");
  const key = doc.createElement("kbd");
  b.append(label, key);
  return { b, label, key };
}

function makeDom(doc: Document): BarDom {
  const root = doc.createElement("div");
  root.className = "q-selection-bar";
  root.setAttribute("role", "toolbar");
  root.setAttribute("aria-label", "Selection actions");
  root.dataset.qSelectionBar = "";
  const c = button(doc, "comment", BAR_ICONS.comment);
  const r = button(doc, "run", BAR_ICONS.play, "q-sb-run");
  const sep = doc.createElement("span");
  sep.className = "q-sb-sep";
  sep.setAttribute("aria-hidden", "true");
  const off = doc.createElement("button");
  off.type = "button";
  off.className = "q-sb-btn q-sb-off";
  off.dataset.qSb = "off";
  off.tabIndex = -1;
  off.innerHTML = SVG(BAR_ICONS.close);
  off.setAttribute("aria-label", "Don't show again");
  off.title = "Don't show again (the status bar's Selection bar button turns it back on)";
  root.append(c.b, sep, r.b, off);
  const host = doc.createElement("div");
  host.className = "q-selection-bar-host";
  host.append(root);
  return { host, root, comment: c.b, commentLabel: c.label, commentKey: c.key, run: r.b, runLabel: r.label, runKey: r.key, off };
}

const defaultTimers = { set: (f: () => void, ms: number) => setTimeout(f, ms), clear: (id: unknown) => clearTimeout(id as ReturnType<typeof setTimeout>), now: () => Date.now() };

type Disposable = { dispose(): void };

/** Every bar's hide, while its editor lives. */
const hiders = new Set<() => void>();

/**
 * Hides every bar (the selection stays). A run or plan that refused the selection calls it: F5 is the app's key, caught
 * before the editor, so the bar never sees it, and without a run starting nothing else hides it; the toast then says
 * "Press Esc", and that Esc must clear the selection, not only hide the bar.
 */
export function hideSelectionBars(): void {
  for (const hide of [...hiders]) hide();
}

/** The bar of one editor. Returns its disposer. */
function attach(editor: monaco.editor.ICodeEditor, host: SelectionBarHost, gone: () => void): Disposable {
  const timers = host.timers ?? defaultTimers;
  let dom: BarDom | null = null;
  let place: ReturnType<typeof placeBar> = null;
  let added = false;
  let timer: unknown = null;
  let shownAt = 0;
  let tabId: string | undefined;
  /** The listeners that hide it: only between a mouse-up and the hide. */
  let armed: Disposable[] = [];

  const widget: monaco.editor.IContentWidget = {
    // Inside the editor (no overflow): the bar is clipped to it, as placeBar measured.
    allowEditorOverflow: false,
    // Monaco prevents the mousedown on the bar: the editor keeps focus and its selection.
    suppressMouseDown: true,
    getId: () => ID,
    getDomNode: () => (dom ??= build()).host,
    getPosition: () => (place ? { position: place.position, preference: [place.preference] } : null),
  };

  const inBar = (e: unknown) => {
    const ev = e as { target?: { element?: Node | null }; event?: { target?: Node | null } } | undefined;
    const el = ev?.target?.element ?? ev?.event?.target ?? null;
    return !!el && !!dom && dom.host.contains(el);
  };

  function build(): BarDom {
    const d = makeDom(editor.getDomNode()?.ownerDocument ?? document);
    d.root.addEventListener("click", (e) => {
      const b = (e.target as Element | null)?.closest?.("button");
      if (!b || !d.root.contains(b)) return;
      e.preventDefault();
      if (timers.now() - shownAt < CLICK_GUARD_MS) return;
      if (b.getAttribute("aria-disabled") === "true") return;
      const id = tabId;
      const action = b.dataset.qSb;
      hide();
      if (action === "comment") host.comment(editor);
      else if (action === "run" && id) host.run(id);
      else if (action === "off") {
        useSettings.getState().set({ selectionActions: false });
        host.turnedOff();
      }
    });
    return d;
  }

  function hide() {
    if (timer !== null) timers.clear(timer);
    timer = null;
    for (const d of armed) d.dispose();
    armed = [];
    if (added) editor.removeContentWidget(widget);
    added = false;
    place = null;
  }

  /** Fills the bar for the selection now: labels, shortcuts, PROD, and what is unavailable with its reason. */
  function fill(d: BarDom, id: string) {
    const keys = host.keys();
    const read = readSelection(editor);
    const target = host.target(id);
    const readOnly = !!editor.getRawOptions?.().readOnly;
    const commentName = read?.uncomments ? "Uncomment" : "Comment";
    d.commentLabel.textContent = commentName;
    d.commentKey.textContent = keys.comment;
    d.commentKey.hidden = !keys.comment;
    setUnavailable(d.comment, readOnly ? "The text is read-only" : undefined, `${commentName} the selected lines${keys.comment ? ` (${keys.comment})` : ""}`);
    const runName = target.prod ? "Run selection on PROD" : "Run selection";
    d.runLabel.textContent = runName;
    d.runKey.textContent = keys.run;
    d.runKey.hidden = !keys.run;
    d.run.dataset.qProd = target.prod ? "true" : "false";
    d.run.style.color = target.prod && target.color ? target.color : "";
    const nothing = read?.kind === "commentsOnly" ? "The selection is only comments: nothing runs" : read?.kind === "blank" ? "The selection is blank space: nothing runs" : undefined;
    setUnavailable(d.run, nothing ?? target.unavailable, `${runName}${keys.run ? ` (${keys.run})` : ""}`);
  }

  function show() {
    timer = null;
    const model = editor.getModel();
    const sel = editor.getSelection();
    const id = tabIdOfModel(model);
    const tab = id ? useTabs.getState().tabs[id] : undefined;
    // Query tabs only: a notebook cell's Run is the cell's own (its tab runs cells, not a selection), a dialog's editor
    // shows no tab.
    if (!model || !sel || sel.isEmpty() || !id || !tab || tab.notebook || tab.busy || !useSettings.getState().selectionActions) return hide();
    place = placeBar(editor, sel);
    if (!place) return hide();
    tabId = id;
    widget.getDomNode();
    fill(dom!, id);
    if (added) editor.layoutContentWidget(widget);
    else editor.addContentWidget(widget);
    added = true;
    shownAt = timers.now();
    // The tab's run starting (F5 caught before the editor, the palette, another window's Run): the bar goes.
    armed.push({ dispose: useTabs.subscribe((s) => void (s.tabs[id]?.busy && hide())) });
    // Turned off while it shows: a shortcut bound to Toggle selection bar is caught before the editor and moves no focus.
    armed.push({ dispose: useSettings.subscribe((s) => void (!s.selectionActions && hide())) });
  }

  /** Between the mouse-up and the hide: what ends the bar. */
  function arm() {
    armed.push(
      editor.onDidChangeCursorSelection(() => hide()),
      editor.onDidChangeModelContent(() => hide()),
      editor.onDidChangeModel(() => hide()),
      editor.onDidScrollChange(() => hide()),
      editor.onDidLayoutChange(() => hide()),
      editor.onDidBlurEditorWidget(() => hide()),
      editor.onKeyDown((e) => {
        // Modifiers alone (Shift before a click, Ctrl of a coming shortcut) keep it.
        if (["Shift", "Control", "Alt", "Meta"].includes((e.browserEvent as KeyboardEvent | undefined)?.key ?? "")) return;
        // The first Esc hides the bar and keeps the selection; the next one is Monaco's again.
        if ((e.browserEvent as KeyboardEvent | undefined)?.key === "Escape" && added) {
          e.preventDefault();
          e.stopPropagation();
        }
        hide();
      }),
    );
  }

  /** The selection as Monaco left it at the press (it sets the selection before it reports the press). */
  let atPress = "";
  /** A press in this editor not yet released, and what it was on: a mouse-up without one (a drag from the results panel
   *  that ends over the editor) shows nothing. */
  let press: { type: number | undefined } | null = null;
  const selKey = () => {
    const s = editor.getSelection();
    return s ? `${s.startLineNumber}:${s.startColumn}:${s.endLineNumber}:${s.endColumn}` : "";
  };
  const always: Disposable[] = [
    editor.onMouseDown((e) => {
      if (inBar(e)) return;
      hide();
      atPress = selKey();
      // The left button only (a right-click's release lands on the context menu).
      press = (e as { event?: { leftButton?: boolean } }).event?.leftButton === false ? null : { type: (e as { target?: { type?: number } }).target?.type };
      // A press released outside the editor gets no editor mouse-up: the window's release forgets it once this
      // event has reached the editor (a later release over the editor then shows nothing).
      if (press) {
        const win = editor.getDomNode()?.ownerDocument?.defaultView;
        const pending = press;
        win?.addEventListener("mouseup", () => timers.set(() => void (press === pending && (press = null)), 0), { capture: true, once: true });
      }
    }),
    editor.onMouseUp((e) => {
      if (inBar(e)) return;
      hide();
      const pressed = press;
      press = null;
      if (!pressed) return;
      // The left button only: a right-click opens the context menu.
      if ((e as { event?: { leftButton?: boolean } }).event?.leftButton === false) return;
      const sel = editor.getSelection();
      if (!sel || sel.isEmpty() || !useSettings.getState().selectionActions) return;
      // A selection made by this press: a drag changed it, or the press was on the text or the line numbers (a double
      // or Shift+click sets it at the press). A click on a folding chevron, a breakpoint, a quick-diff bar, the find
      // widget or the scrollbar leaves an older selection (one whose bar Esc hid) without a bar. The press's target
      // decides, not the release's (a press on a chevron that drifts onto the text).
      if (selKey() === atPress && !(pressed.type !== undefined && MADE_BY_PRESS.has(pressed.type))) return;
      arm();
      timer = timers.set(show, SHOW_DELAY_MS);
    }),
  ];
  hiders.add(hide);
  const dispose = () => {
    hide();
    hiders.delete(hide);
    for (const d of always) d.dispose();
    always.length = 0;
    dom?.host.remove();
    dom = null;
    gone();
  };
  always.push(editor.onDidDispose(dispose));
  return { dispose };
}

function setUnavailable(b: HTMLButtonElement, why: string | undefined, name: string) {
  if (why) {
    b.setAttribute("aria-disabled", "true");
    b.setAttribute("aria-label", `${name}: ${why}`);
    b.title = why;
  } else {
    b.removeAttribute("aria-disabled");
    b.setAttribute("aria-label", name);
    b.title = name;
  }
}

/** One bar per editor, made with it and disposed with it. Returns the uninstaller. */
export function installSelectionBar(host: SelectionBarHost): () => void {
  const bars = new Map<monaco.editor.ICodeEditor, Disposable>();
  const off = onEditorCreated((editor) => {
    bars.get(editor)?.dispose(); // never two on one editor
    const bar = attach(editor, host, () => {
      if (bars.get(editor) === bar) bars.delete(editor);
    });
    bars.set(editor, bar);
  });
  return () => {
    off();
    for (const b of [...bars.values()]) b.dispose();
    bars.clear();
  };
}
