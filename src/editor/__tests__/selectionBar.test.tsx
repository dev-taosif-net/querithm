// @vitest-environment jsdom
// The selection bar (two-row top bar plan S2): shows 200 ms after a mouse-up that leaves a selection, never for the
// keyboard; hides on every trigger; ignores clicks for 300 ms; reads Production and "nothing runs"; listens to nothing
// per keystroke while hidden; goes with its editor.
import { beforeEach, describe, expect, it, vi } from "vitest";
import { renderToStaticMarkup } from "react-dom/server";
import { FakeEditor, FakeModel } from "./fakeMonaco";
import { Icon } from "../../app/icons";

const h = vi.hoisted(() => ({
  created: [] as ((e: unknown) => void)[],
  tabOf: new Map<unknown, string>(),
  read: undefined as { kind: string; uncomments: boolean } | undefined,
}));
vi.mock("../editors", () => ({
  onEditorCreated: (l: (e: unknown) => void) => {
    h.created.push(l);
    return () => h.created.splice(h.created.indexOf(l), 1);
  },
  tabIdOfModel: (m: unknown) => h.tabOf.get(m),
}));
vi.mock("../selectionScope", () => ({ readSelection: () => h.read }));

import { BAR_ICONS, CLICK_GUARD_MS, hideSelectionBars, installSelectionBar, placeBar, SHOW_DELAY_MS, type SelectionBarHost } from "../selectionBar";
import { useSettings } from "../../store/settings";
import { useTabs } from "../../store/tabs";

/** A selection from (a, b) to (c, d); `up`: made upwards (the active end is its start). */
function selection(a: number, b: number, c: number, d: number, up = false) {
  return {
    startLineNumber: a, startColumn: b, endLineNumber: c, endColumn: d,
    positionLineNumber: up ? a : c, positionColumn: up ? b : d,
    isEmpty: () => a === c && b === d,
  };
}

function setup(o: { prod?: boolean; unavailable?: string; tab?: Record<string, unknown> } = {}) {
  let clock = 1_000;
  const timers: { f: () => void; at: number; id: number }[] = [];
  let seq = 0;
  const host = {
    keys: vi.fn(() => ({ comment: "Ctrl+/", run: "F5" })),
    target: vi.fn(() => ({ prod: !!o.prod, color: o.prod ? "rgb(220, 38, 38)" : undefined, unavailable: o.unavailable })),
    comment: vi.fn(),
    run: vi.fn(),
    turnedOff: vi.fn(),
    timers: {
      set: (f: () => void, ms: number) => (timers.push({ f, at: clock + ms, id: ++seq }), seq),
      clear: (id: unknown) => void timers.splice(timers.findIndex((t) => t.id === id) >>> 0, timers.some((t) => t.id === id) ? 1 : 0),
      now: () => clock,
    },
  } satisfies SelectionBarHost;
  /** Moves the clock, running the timers that come due. */
  const advance = (ms: number) => {
    clock += ms;
    for (const t of [...timers].sort((x, y) => x.at - y.at)) if (t.at <= clock) {
      timers.splice(timers.indexOf(t), 1);
      t.f();
    }
  };
  const uninstall = installSelectionBar(host);
  const editor = new FakeEditor(null, {});
  const model = new FakeModel("SELECT 1;\nSELECT 2;\nSELECT 3;", "sql", { toString: () => "inmemory://t1" });
  editor.setModel(model);
  h.tabOf.set(model, "t1");
  useTabs.setState({ tabs: { t1: { id: "t1", busy: false, ...o.tab } as never } });
  for (const l of h.created) l(editor);
  const listenersAtRest = editor.liveListeners();
  const select = (s = selection(1, 1, 2, 10)) => {
    editor.selection = s as never;
    editor.selectionCbs.forEach((cb) => cb({}));
  };
  // Monaco's MouseTargetType: 6 CONTENT_TEXT, 4 GUTTER_LINE_DECORATIONS (a folding chevron), 2 the glyph margin.
  const mouseDown = (e: unknown = { target: { type: 6 } }) => editor.mouseDownCbs.forEach((cb) => cb(e));
  const mouseUp = (e: unknown = { target: { type: 6 }, event: { leftButton: true } }) => editor.mouseUpCbs.forEach((cb) => cb(e));
  // The bar inside the widget's node (Monaco owns that node's display).
  const bar = () => (editor.widgets.get("querithm.selectionBar")?.getDomNode() as HTMLElement | undefined)?.querySelector<HTMLElement>("[data-q-selection-bar]") ?? undefined;
  const btn = (k: string) => bar()!.querySelector<HTMLButtonElement>(`[data-q-sb="${k}"]`)!;
  /** A drag that ends with a selection, then the delay. */
  const dragSelect = (s = selection(1, 1, 2, 10)) => {
    mouseDown();
    select(s);
    mouseUp();
    advance(SHOW_DELAY_MS);
  };
  return { host, editor, model, advance, uninstall, select, mouseDown, mouseUp, bar, btn, dragSelect, listenersAtRest, timers };
}

beforeEach(() => {
  h.created.length = 0;
  h.tabOf.clear();
  h.read = { kind: "code", uncomments: false };
  useSettings.setState({ selectionActions: true });
});

describe("the selection bar", () => {
  it("shows 200 ms after a mouse-up that leaves a selection, with the user's shortcuts", () => {
    const t = setup();
    t.mouseDown();
    t.select();
    t.mouseUp();
    expect(t.bar()).toBeUndefined();
    t.advance(SHOW_DELAY_MS - 1);
    expect(t.bar()).toBeUndefined();
    t.advance(1);
    expect(t.bar()?.getAttribute("role")).toBe("toolbar");
    expect(t.bar()?.getAttribute("aria-label")).toBe("Selection actions");
    // Monaco sets the widget node's display (block / none): the bar's flex box is a child it never touches.
    expect(t.editor.widgets.get("querithm.selectionBar")?.getDomNode()).not.toBe(t.bar());
    expect(t.bar()?.className).toBe("q-selection-bar");
    expect(t.btn("comment").textContent).toBe("CommentCtrl+/");
    expect(t.btn("run").textContent).toBe("Run selectionF5");
    expect(t.btn("run").getAttribute("aria-label")).toBe("Run selection (F5)");
    expect(t.btn("off").getAttribute("aria-label")).toBe("Don't show again");
    expect(t.btn("run").tabIndex).toBe(-1);
  });

  it("never shows for a keyboard selection, a click without a selection or a right-click", () => {
    const t = setup();
    t.select();
    t.advance(1000);
    expect(t.bar()).toBeUndefined();
    t.mouseDown();
    t.select(selection(2, 3, 2, 3));
    t.mouseUp();
    t.advance(1000);
    expect(t.bar()).toBeUndefined();
    t.mouseDown();
    t.select();
    t.mouseUp({ target: { type: 6 }, event: { leftButton: false } });
    t.advance(1000);
    expect(t.bar()).toBeUndefined();
  });

  it("a click in the gutter, the find widget or the scrollbar never brings back the bar of an older selection", () => {
    const t = setup();
    t.dragSelect();
    t.editor.keyDownCbs.forEach((cb) => cb({ browserEvent: { key: "Escape" }, preventDefault() {}, stopPropagation() {} }));
    expect(t.bar()).toBeUndefined();
    for (const type of [4, 2, 12, 11, undefined]) {
      t.mouseDown({ target: { type } });
      t.mouseUp({ target: { type }, event: { leftButton: true } });
      t.advance(1000);
      expect(t.bar(), `target ${type}`).toBeUndefined();
    }
  });

  it("a mouse-up without a press in this editor, or after a press on the gutter that drifts onto the text, shows nothing", () => {
    const t = setup();
    t.select();
    // A drag that started in the results panel and ends over the editor: no press here.
    t.mouseUp();
    t.advance(1000);
    expect(t.bar()).toBeUndefined();
    // A press on a folding chevron released over the text: the older selection stays without a bar.
    t.mouseDown({ target: { type: 4 } });
    t.mouseUp();
    t.advance(1000);
    expect(t.bar()).toBeUndefined();
  });

  it("a drag released outside the editor shows the bar; it, or a right-click, leaves no press for a later foreign mouse-up", () => {
    const t = setup();
    (t.editor.dom as unknown as { ownerDocument: Document }).ownerDocument = document;
    // A drag-select released over the results panel: the window sees the release, the editor does not.
    t.mouseDown();
    t.select();
    window.dispatchEvent(new MouseEvent("mouseup"));
    t.advance(0);
    expect(t.bar()).toBeUndefined();
    t.advance(SHOW_DELAY_MS);
    expect(t.bar()).toBeDefined();
    t.editor.keyDownCbs.forEach((cb) => cb({ browserEvent: { key: "Escape" }, preventDefault() {}, stopPropagation() {} }));
    expect(t.bar()).toBeUndefined();
    // Then the splitter is dragged and released over the editor.
    t.mouseUp();
    t.advance(1000);
    expect(t.bar()).toBeUndefined();
    // A right-click (its release lands on the context menu), then a foreign release over the editor.
    t.mouseDown({ target: { type: 6 }, event: { leftButton: false } });
    t.mouseUp();
    t.advance(1000);
    expect(t.bar()).toBeUndefined();
    // A press and release in the editor still shows it: the editor's mouse-up comes before the window's release is settled.
    t.mouseDown();
    t.select(selection(1, 1, 3, 2));
    window.dispatchEvent(new MouseEvent("mouseup"));
    t.mouseUp();
    t.advance(SHOW_DELAY_MS);
    expect(t.bar()).toBeDefined();
  });

  it("a drag that ends over the gutter still shows it: the press changed the selection", () => {
    const t = setup();
    t.editor.selection = null;
    t.mouseDown();
    t.select();
    t.mouseUp({ target: { type: 4 }, event: { leftButton: true } });
    t.advance(SHOW_DELAY_MS);
    expect(t.bar()).toBeDefined();
  });

  it("stays off while the setting is off", () => {
    const t = setup();
    useSettings.setState({ selectionActions: false });
    t.dragSelect();
    expect(t.bar()).toBeUndefined();
    expect(t.timers).toHaveLength(0);
  });

  // Review 2026-12-23: a shortcut bound to "Toggle selection bar" left the bar on screen (no key, no blur reaches it).
  it("goes at once when the setting is turned off while it shows, or before its delay ends", () => {
    const t = setup();
    t.dragSelect();
    expect(t.bar()).toBeDefined();
    useSettings.setState({ selectionActions: false });
    expect(t.bar()).toBeUndefined();
    expect(t.editor.liveListeners()).toBe(t.listenersAtRest);
    useSettings.setState({ selectionActions: true });
    t.mouseDown();
    t.select();
    t.mouseUp();
    useSettings.setState({ selectionActions: false });
    t.advance(SHOW_DELAY_MS);
    expect(t.bar()).toBeUndefined();
  });

  it("shows only on a query tab: not on a notebook cell, a model of no tab, or a tab whose run is going", () => {
    for (const tab of [{ notebook: true }, { busy: true }]) {
      const t = setup({ tab });
      t.dragSelect();
      expect(t.bar()).toBeUndefined();
      t.uninstall();
    }
    const t = setup();
    h.tabOf.clear();
    t.dragSelect();
    expect(t.bar()).toBeUndefined();
  });

  const triggers: [string, (t: ReturnType<typeof setup>) => void][] = [
    ["typing", (t) => t.editor.contentCbs.forEach((cb) => cb({}))],
    ["a key", (t) => t.editor.keyDownCbs.forEach((cb) => cb({ browserEvent: { key: "ArrowDown" }, preventDefault() {}, stopPropagation() {} }))],
    ["a selection change", (t) => t.select(selection(1, 1, 3, 2))],
    ["a scroll", (t) => t.editor.scrollCbs.forEach((cb) => cb({}))],
    ["a resize", (t) => t.editor.layoutCbs.forEach((cb) => cb({}))],
    ["blur", (t) => t.editor.blurCbs.forEach((cb) => cb())],
    ["a mouse press in the text", (t) => t.editor.mouseDownCbs.forEach((cb) => cb({ target: { element: document.body } }))],
    ["a model change", (t) => t.editor.setModel(new FakeModel("x", "sql", { toString: () => "inmemory://t2" }))],
    ["the tab's run starting", () => useTabs.setState({ tabs: { t1: { id: "t1", busy: true } as never } })],
  ];
  for (const [name, fire] of triggers) {
    it(`hides on ${name}, and stops listening`, () => {
      const t = setup();
      t.dragSelect();
      expect(t.bar()).toBeDefined();
      fire(t);
      expect(t.bar()).toBeUndefined();
      expect(t.editor.liveListeners()).toBe(t.listenersAtRest);
    });
    it(`a pending bar never shows after ${name}`, () => {
      const t = setup();
      t.mouseDown();
      t.select();
      t.mouseUp();
      fire(t);
      t.advance(1000);
      expect(t.bar()).toBeUndefined();
    });
  }

  it("the first Esc hides it and keeps the selection (Monaco never sees that Esc); a modifier alone keeps it", () => {
    const t = setup();
    t.dragSelect();
    const key = (k: string) => {
      const e = { browserEvent: { key: k }, preventDefault: vi.fn(), stopPropagation: vi.fn() };
      t.editor.keyDownCbs.forEach((cb) => cb(e));
      return e;
    };
    key("Shift");
    expect(t.bar()).toBeDefined();
    const esc = key("Escape");
    expect(t.bar()).toBeUndefined();
    expect(esc.preventDefault).toHaveBeenCalled();
    expect(esc.stopPropagation).toHaveBeenCalled();
    // No bar now: the next Esc is Monaco's (it clears the selection).
    expect(t.editor.keyDownCbs.size).toBe(0);
  });

  // Review 2026-12-22: F5 on a comments-only selection is the app's key (caught before the editor) and starts no run, so
  // the bar stayed; the toast's "Press Esc, then F5" then took two Escs. The refusal hides it (actions.ts hasCodeToSend).
  it("a refused run hides it and keeps the selection, so the toast's one Esc is Monaco's; a bar still to come is cancelled", () => {
    const t = setup();
    h.read = { kind: "commentsOnly", uncomments: true };
    t.dragSelect();
    expect(t.btn("run").getAttribute("aria-disabled")).toBe("true");
    const sel = t.editor.selection;
    hideSelectionBars();
    expect(t.bar()).toBeUndefined();
    expect(t.editor.selection).toBe(sel);
    expect(t.editor.keyDownCbs.size).toBe(0);
    t.mouseDown();
    t.select(selection(2, 1, 3, 4));
    t.mouseUp();
    hideSelectionBars();
    t.advance(1000);
    expect(t.bar()).toBeUndefined();
    t.editor.dispose();
    expect(() => hideSelectionBars()).not.toThrow();
  });

  it("ignores clicks for 300 ms after it appears, then runs the action and hides", () => {
    const t = setup();
    t.dragSelect();
    t.btn("comment").click();
    t.btn("run").click();
    expect(t.host.comment).not.toHaveBeenCalled();
    expect(t.host.run).not.toHaveBeenCalled();
    expect(t.bar()).toBeDefined();
    t.advance(CLICK_GUARD_MS - 1);
    t.btn("comment").click();
    expect(t.host.comment).not.toHaveBeenCalled();
    t.advance(1);
    t.btn("comment").click();
    expect(t.host.comment).toHaveBeenCalledWith(t.editor);
    expect(t.bar()).toBeUndefined();
    t.dragSelect();
    t.advance(CLICK_GUARD_MS);
    t.btn("run").click();
    expect(t.host.run).toHaveBeenCalledWith("t1");
    expect(t.bar()).toBeUndefined();
  });

  it("a mouse-up on the bar itself starts no new bar", () => {
    const t = setup();
    t.dragSelect();
    const el = t.btn("comment");
    t.editor.mouseDownCbs.forEach((cb) => cb({ target: { element: el } }));
    t.mouseUp({ target: { element: el }, event: { leftButton: true } });
    expect(t.bar()).toBeDefined();
    expect(t.timers).toHaveLength(0);
  });

  it("on Production reads Run selection on PROD in the environment colour", () => {
    const t = setup({ prod: true });
    t.dragSelect();
    expect(t.btn("run").textContent).toBe("Run selection on PRODF5");
    expect(t.btn("run").dataset.qProd).toBe("true");
    expect(t.btn("run").style.color).toBe("rgb(220, 38, 38)");
    expect(t.btn("run").getAttribute("aria-label")).toBe("Run selection on PROD (F5)");
  });

  it("greys Run with the reason when the selection is only comments or blank, or the tab cannot run", () => {
    h.read = { kind: "commentsOnly", uncomments: true };
    let t = setup();
    t.dragSelect();
    expect(t.btn("run").getAttribute("aria-disabled")).toBe("true");
    expect(t.btn("run").title).toBe("The selection is only comments: nothing runs");
    expect(t.btn("comment").textContent).toBe("UncommentCtrl+/");
    t.advance(CLICK_GUARD_MS);
    t.btn("run").click();
    expect(t.host.run).not.toHaveBeenCalled();
    t.uninstall();
    h.created.length = 0;
    h.read = { kind: "blank", uncomments: false };
    t = setup();
    t.dragSelect();
    expect(t.btn("run").title).toBe("The selection is blank space: nothing runs");
    t.uninstall();
    h.created.length = 0;
    h.read = { kind: "code", uncomments: false };
    t = setup({ unavailable: "Choose a connection first" });
    t.dragSelect();
    expect(t.btn("run").getAttribute("aria-label")).toBe("Run selection (F5): Choose a connection first");
    expect(t.btn("comment").hasAttribute("aria-disabled")).toBe(false);
  });

  it("Don't show again turns the setting off, hides, and says where to turn it back on", () => {
    const t = setup();
    t.dragSelect();
    t.advance(CLICK_GUARD_MS);
    t.btn("off").click();
    expect(useSettings.getState().selectionActions).toBe(false);
    expect(t.host.turnedOff).toHaveBeenCalled();
    expect(t.bar()).toBeUndefined();
    t.dragSelect();
    expect(t.bar()).toBeUndefined();
  });

  it("goes with its editor (tab close) and with the uninstaller, leaving no listener", () => {
    const t = setup();
    t.dragSelect();
    t.editor.dispose();
    expect(t.bar()).toBeUndefined();
    expect(t.editor.liveListeners()).toBe(0);
    expect(t.editor.disposeCbs.size).toBe(0);
    t.uninstall();
    const u = setup();
    u.mouseDown();
    u.select();
    u.mouseUp();
    u.uninstall();
    u.advance(1000);
    expect(u.bar()).toBeUndefined();
    expect(u.editor.liveListeners()).toBe(0);
    expect(u.editor.disposeCbs.size).toBe(0);
  });

  it("uses the app's own icons", () => {
    const strip = (html: string) => html.replace(/^<svg[^>]*>|<\/svg>$/g, "").replace(/\/>/g, "></path>");
    for (const name of ["comment", "play", "close"] as const) expect(BAR_ICONS[name]).toBe(strip(renderToStaticMarkup(<Icon name={name} />)));
  });
});

describe("placeBar", () => {
  // 20 px lines, a 400 px view (20 lines), the bar needs 30 px.
  const ed = (scrollTop = 0) => Object.assign(new FakeEditor(null, {}), { scrollTop }) as never;
  it("goes below a downward selection's end and above an upward one's start", () => {
    expect(placeBar(ed(), selection(3, 1, 5, 4) as never)).toEqual({ position: { lineNumber: 5, column: 4 }, preference: 2 });
    expect(placeBar(ed(), selection(3, 1, 5, 4, true) as never)).toEqual({ position: { lineNumber: 3, column: 1 }, preference: 1 });
  });
  it("flips to beyond the other end when there is no room, never over the selection; none when neither fits", () => {
    // The end on the last line in view: above the start instead.
    expect(placeBar(ed(), selection(10, 1, 20, 4) as never)).toEqual({ position: { lineNumber: 10, column: 1 }, preference: 1 });
    // The start on the first line: below the end instead.
    expect(placeBar(ed(), selection(1, 1, 3, 4, true) as never)).toEqual({ position: { lineNumber: 3, column: 4 }, preference: 2 });
    // The selection fills the view.
    expect(placeBar(ed(), selection(1, 1, 20, 4) as never)).toBeNull();
    // Both ends scrolled out of view.
    expect(placeBar(ed(400), selection(1, 1, 3, 4) as never)).toBeNull();
  });
});
