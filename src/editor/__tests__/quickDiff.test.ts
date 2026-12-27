import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { useTabs } from "../../store/tabs";

/** The editor registry quickDiff listens to: tabs' models, main editors, edits and closed models. */
const h = vi.hoisted(() => ({
  models: new Map<string, any>(),
  created: [] as ((ed: any) => void)[],
  content: [] as ((tabId: string) => void)[],
  disposed: [] as ((key: string) => void)[],
  /** What the worker answers next, and the requests it got. */
  answer: [] as any[] | undefined,
  asked: [] as { ed: any; a: string; b: string }[],
  pending: [] as ((v: any) => void)[],
  hold: false,
  baselines: [] as any[],
}));
vi.mock("../monaco", () => ({
  monaco: {
    Uri: { parse: (s: string) => ({ toString: () => s }) },
    editor: {
      createModel: vi.fn((text: string, lang: string, uri: any) => {
        const m = { text, lang, uri, disposed: false, setValue(t: string) { this.text = t; }, dispose() { this.disposed = true; }, isDisposed() { return this.disposed; } };
        h.baselines.push(m);
        return m;
      }),
    },
  },
}));
vi.mock("../editors", () => ({
  getModel: (id: string) => h.models.get(id),
  tabIdOfModel: (m: any) => [...h.models].find(([, x]) => x === m)?.[0],
  onEditorCreated: (l: (ed: any) => void) => { h.created.push(l); },
  onModelContent: (l: (tabId: string) => void) => { h.content.push(l); },
  onModelDisposed: (l: (key: string) => void) => { h.disposed.push(l); },
}));
vi.mock("../monacoInternals", () => ({
  workerLineDiff: vi.fn((ed: any, a: any, b: any) => {
    h.asked.push({ ed, a: a.toString(), b: b.toString() });
    if (h.hold) return new Promise((r) => h.pending.push(r));
    return Promise.resolve(h.answer);
  }),
}));

const qd = await import("../quickDiff");

/** A tab's model of 40 lines: its version goes up with each edit; its decorations are the lines they are on. */
function tabModel() {
  const name = `inmemory://querithm/${Math.random()}.sql`;
  return {
    version: 1, uri: { toString: () => name }, disposed: false, getVersionId() { return this.version; }, isDisposed() { return this.disposed; }, getLineCount: () => 40,
    lines: new Map<string, number>(), ids: 0,
    deltaDecorations(old: string[], add: any[]) {
      old.forEach((id) => this.lines.delete(id));
      return add.map((d) => { const id = `d${++this.ids}`; this.lines.set(id, d.range.startLineNumber); return id; });
    },
    getDecorationRange(id: string) { const l = this.lines.get(id); return l === undefined ? null : { startLineNumber: l }; },
  };
}
/** The line a bar's change was at when it was clicked, and how to ask for it again. */
let line: () => number;
/** A main editor: its model, its bars (per collection), its mouse and model listeners. */
function mainEditor() {
  const ed: any = {
    model: null as any,
    /** Bars per model: Monaco removes an editor's own decorations from a model it switches away from. */
    drawn: new Map<any, any[]>(),
    modelCbs: [] as (() => void)[],
    /** The capture listener on the editor's own element, before Monaco's. */
    press: undefined as ((e: any) => void) | undefined,
    getContainerDomNode() {
      return { addEventListener: (_: string, cb: any, capture: boolean) => { expect(capture).toBe(true); this.press = cb; }, removeEventListener: (_: string, cb: any) => { if (this.press === cb) this.press = undefined; } };
    },
    disposeCbs: [] as (() => void)[],
    /** 20 px lines from 0. */
    getTargetAtClientPoint: (_: number, y: number) => ({ position: { lineNumber: Math.floor(y / 20) + 1 } }),
    /** Lines that an edit moved the drawn bars by. */
    moved: 0,
    getModel() { return this.model; },
    show(m: any) { this.drawn.delete(this.model); this.model = m; this.modelCbs.forEach((c: () => void) => c()); },
    onDidChangeModel(cb: () => void) { this.modelCbs.push(cb); },
    onDidDispose(cb: () => void) { this.disposeCbs.push(cb); },
    createDecorationsCollection() {
      // A collection works on the model its editor shows now.
      return {
        set: vi.fn((d: any[]) => { this.moved = 0; if (this.model) this.drawn.set(this.model, d); }), clear: vi.fn(() => { if (this.model) this.drawn.delete(this.model); }),
        getRange: (i: number) => { const r = this.bars()[i]?.range; return r ? { startLineNumber: r.startLineNumber + this.moved, endLineNumber: r.endLineNumber + this.moved } : null; },
      };
    },
    /** The bars drawn now on the model shown. */
    bars() { return this.drawn.get(this.model) ?? []; },
    /** A press on the bar of `line`, `down` px under the line's top. */
    click(line: number, cls = "q-qd q-qd-mod", button = 0, down = 10) {
      const top = (line - 1) * 20;
      const target = { classList: { contains: (c: string) => cls.split(" ").includes(c) }, getBoundingClientRect: () => ({ top, bottom: top + 20 }) };
      const event = { preventDefault: vi.fn(), stopPropagation: vi.fn(), button, target, clientX: 3, clientY: top + down };
      this.press?.(event);
      return event;
    },
  };
  return ed;
}
const edit = (tabId: string) => {
  h.models.get(tabId).version++;
  h.content.forEach((l) => l(tabId));
};
const change = (os: number, oe: number, ms: number, me: number) => ({ original: { start: os, endExclusive: oe }, modified: { start: ms, endExclusive: me } });
const bound = { profileId: "p", database: "db", schema: "dbo", name: "v", kind: "view", definitionHash: "h" } as any;
const clicks: [string, number][] = [];

let ed: any;
beforeEach(() => {
  vi.useFakeTimers();
  h.models.clear();
  h.asked.length = 0;
  h.pending.length = 0;
  h.hold = false;
  h.answer = [];
  clicks.length = 0;
  qd.installQuickDiff((tabId, at) => { line = at; clicks.push([tabId, at()]); });
  ed = mainEditor();
  h.created.forEach((l) => l(ed));
  useTabs.setState({ tabs: { t1: { id: "t1", boundObject: bound } as any, t2: { id: "t2", boundObject: bound } as any }, order: ["t1", "t2"], activeId: "t1" });
  h.models.set("t1", tabModel());
  h.models.set("t2", tabModel());
});
afterEach(() => {
  qd.clearBaseline("t1");
  qd.clearBaseline("t2");
  vi.useRealTimers();
});

describe("bars from a diff", () => {
  it("green on added lines, blue on changed ones, a red mark on the line above removed lines (line 1 for the top)", () => {
    const bars = qd.barDecorations([change(3, 4, 3, 5), change(8, 8, 9, 11), change(12, 15, 15, 15), change(1, 2, 1, 1)]);
    expect(bars.map((b) => [b.range.startLineNumber, b.range.endLineNumber, b.options.linesDecorationsClassName])).toEqual([
      [3, 4, "q-qd q-qd-mod"],
      [9, 10, "q-qd q-qd-add"],
      [14, 14, "q-qd q-qd-del"],
      [1, 1, "q-qd q-qd-del q-qd-del-top"],
    ]);
    expect(bars.every((b) => b.options.isWholeLine && /Click to compare with the server/.test(String(b.options.linesDecorationsTooltip)))).toBe(true);
  });
  it("barAt: the line of the right text a bar opens the compare on", () => {
    const changes = [change(3, 4, 3, 5), change(12, 15, 15, 15), change(1, 2, 1, 1)];
    const drawn = qd.barDecorations(changes).map((b) => b.range);
    const at = (l: number, removed: boolean, by = 0) =>
      qd.barAt(changes, (i) => ({ startLineNumber: drawn[i].startLineNumber + by, endLineNumber: drawn[i].endLineNumber + by }), l, removed);
    expect([3, 4, 5].map((l) => at(l, false))).toEqual([3, 3, undefined]);
    expect([14, 1, 2].map((l) => at(l, true))).toEqual([15, 1, undefined]);
    // Two lines typed above since the diff: the bars went down with their text.
    expect([at(5, false, 2), at(3, false, 2), at(16, true, 2)]).toEqual([5, undefined, 17]);
  });
});

describe("quick-diff bars in the main editor", () => {
  it("a bound tab with a baseline gets bars once the editor shows it, from the worker's diff of the baseline and the tab", async () => {
    const timed = qd.quickDiffsFrom();
    qd.setBaseline("t1", "SELECT 1;");
    h.answer = [change(1, 2, 1, 2)];
    await vi.runAllTimersAsync();
    expect(h.asked).toEqual([]); // no editor shows the tab: nothing to draw on, nothing asked
    ed.show(h.models.get("t1"));
    await vi.runAllTimersAsync();
    expect(h.asked).toHaveLength(1);
    expect(h.asked[0].ed).toBe(ed);
    expect(h.asked[0].b).toBe(h.models.get("t1").uri.toString());
    // The baseline is a hidden plaintext model of its own (providers.ts leaves plain models out of what it keeps lexed).
    const base = h.baselines.at(-1);
    expect(base.lang).toBe("plaintext");
    expect(h.asked[0].a).toBe(base.uri.toString());
    expect(ed.bars().map((b: any) => b.options.linesDecorationsClassName)).toEqual(["q-qd q-qd-mod"]);
    // Timed for the bench: the tab's first diff apart (its baseline goes to the worker then), later ones together.
    expect(timed().first).toHaveLength(1);
    expect(timed().later).toEqual([]);
    edit("t1");
    await vi.runAllTimersAsync();
    expect(timed().first).toHaveLength(1);
    expect(timed().later).toHaveLength(1);
  });
  it("the bench's counts go on past what is kept (50 first diffs, 500 later ones)", async () => {
    ed.show(h.models.get("t1"));
    for (let i = 0; i < 60; i++) {
      qd.setBaseline("t1", `${i}`);
      await vi.runAllTimersAsync();
      qd.clearBaseline("t1");
    }
    expect(qd.quickDiffsFrom()()).toEqual({ first: [], later: [], dropped: 0 });
    const timed = qd.quickDiffsFrom();
    qd.setBaseline("t1", "a");
    await vi.runAllTimersAsync();
    expect(timed().first).toHaveLength(1);
  });
  it("edits wait for 300 ms of quiet; a keystroke only restarts the wait (§12: nothing per key)", async () => {
    qd.setBaseline("t1", "a");
    ed.show(h.models.get("t1"));
    await vi.runAllTimersAsync();
    h.asked.length = 0;
    for (let i = 0; i < 5; i++) {
      edit("t1");
      await vi.advanceTimersByTimeAsync(100);
    }
    expect(h.asked).toHaveLength(0);
    await vi.advanceTimersByTimeAsync(qd.QUICK_DIFF_DEBOUNCE_MS);
    expect(h.asked).toHaveLength(1);
  });
  it("an answer to an older text is dropped: an edit came meanwhile, and its own diff draws", async () => {
    qd.setBaseline("t1", "a");
    ed.show(h.models.get("t1"));
    h.hold = true;
    await vi.runAllTimersAsync();
    edit("t1");
    h.pending[0]([change(1, 2, 1, 2)]); // for the text before the edit
    await vi.runAllTimersAsync();
    expect(ed.bars()).toEqual([]);
    h.pending[1]([change(1, 1, 1, 3)]);
    await vi.runAllTimersAsync();
    expect(ed.bars().map((b: any) => b.options.linesDecorationsClassName)).toEqual(["q-qd q-qd-add"]);
  });
  it("a worker that gives up (or fails) leaves no bars rather than old ones", async () => {
    qd.setBaseline("t1", "a");
    h.answer = [change(1, 2, 1, 2)];
    ed.show(h.models.get("t1"));
    await vi.runAllTimersAsync();
    expect(ed.bars()).toHaveLength(1);
    h.answer = undefined;
    edit("t1");
    await vi.runAllTimersAsync();
    expect(ed.bars()).toEqual([]);
  });
  it("a click on a bar opens the compare at its change; a click on the folding arrow beside it, or elsewhere, does not", async () => {
    qd.setBaseline("t1", "a");
    h.answer = [change(3, 4, 3, 5), change(12, 15, 15, 15)];
    ed.show(h.models.get("t1"));
    await vi.runAllTimersAsync();
    const e = ed.click(4);
    expect(clicks).toEqual([["t1", 3]]);
    // Monaco never sees the press: it would select the line.
    expect(e.preventDefault).toHaveBeenCalled();
    expect(e.stopPropagation).toHaveBeenCalled();
    ed.click(14, "q-qd q-qd-del");
    expect(clicks.at(-1)).toEqual(["t1", 15]); // removed lines: the compare opens where they were
    for (const other of [ed.click(4, "q-qd q-qd-mod", 2), ed.click(4, "codicon codicon-folding-expanded"), ed.click(30)]) // a right click; the arrow; no bar
      expect(other.stopPropagation).not.toHaveBeenCalled();
    expect(clicks).toHaveLength(2);
    // The editor goes: so does the listener.
    ed.disposeCbs.forEach((cb: () => void) => cb());
    expect(ed.press).toBeUndefined();
  });
  it("the lower half of a removed-lines mark lies over the next line, also when that one has a mark too: its own change opens", async () => {
    qd.setBaseline("t1", "a");
    h.answer = [change(12, 15, 15, 15), change(16, 18, 16, 16)];
    ed.show(h.models.get("t1"));
    await vi.runAllTimersAsync();
    ed.click(14, "q-qd q-qd-del", 0, 22);
    ed.click(15, "q-qd q-qd-del", 0, 2);
    expect(clicks).toEqual([["t1", 15], ["t1", 16]]);
  });
  it("lines typed above a bar move its change: before the next diff, and while the server is read after the click", async () => {
    qd.setBaseline("t1", "a");
    h.answer = [change(3, 4, 3, 5), change(12, 15, 15, 15)];
    ed.show(h.models.get("t1"));
    await vi.runAllTimersAsync();
    ed.moved = 6; // Monaco moved the decorations; the diff has not run yet
    ed.click(10);
    expect(clicks).toEqual([["t1", 9]]);
    const model = h.models.get("t1");
    expect(line()).toBe(9);
    for (const id of model.lines.keys()) model.lines.set(id, 11);
    expect(line()).toBe(11);
    // The next click follows its own change; one decoration at a time.
    ed.click(20, "q-qd q-qd-del");
    expect(clicks.at(-1)).toEqual(["t1", 21]);
    expect(model.lines.size).toBe(1);
    // Removed at the end of the text: the line behind the last.
    ed.moved = 26;
    ed.click(40, "q-qd q-qd-del");
    expect(clicks.at(-1)).toEqual(["t1", 41]);
    model.disposed = true;
    expect(line()).toBe(41);
  });
  it("Apply on a tab not on screen: shown again, it draws no bars of the old baseline before the next diff", async () => {
    qd.setBaseline("t1", "old");
    h.answer = [change(1, 2, 1, 2)];
    ed.show(h.models.get("t1"));
    await vi.runAllTimersAsync();
    expect(ed.bars()).toHaveLength(1);
    ed.show(h.models.get("t2"));
    qd.setBaseline("t1", "applied");
    h.answer = [];
    ed.show(h.models.get("t1"));
    expect(ed.bars()).toEqual([]);
    await vi.runAllTimersAsync();
    expect(ed.bars()).toEqual([]);
  });
  it("Apply sets a new baseline: the bars start again from what was applied", async () => {
    qd.setBaseline("t1", "old");
    ed.show(h.models.get("t1"));
    h.answer = [change(1, 2, 1, 2)];
    await vi.runAllTimersAsync();
    const base = h.baselines.at(-1);
    h.answer = [];
    qd.setBaseline("t1", "applied");
    expect(base.text).toBe("applied"); // the same hidden model, new text
    await vi.runAllTimersAsync();
    expect(ed.bars()).toEqual([]);
    expect(qd.baselineOf("t1")).toBe("applied");
  });
  it("a tab that stops being bound loses its bars; one shown elsewhere meanwhile loses them when it is shown again", async () => {
    qd.setBaseline("t1", "a");
    qd.setBaseline("t2", "b");
    h.answer = [change(1, 2, 1, 2)];
    ed.show(h.models.get("t2"));
    await vi.runAllTimersAsync();
    ed.show(h.models.get("t1"));
    await vi.runAllTimersAsync();
    expect(ed.bars()).toHaveLength(1);
    // t1 is shown: cleared at once.
    useTabs.getState().update("t1", { boundObject: undefined });
    expect(ed.bars()).toEqual([]);
    expect(qd.baselineOf("t1")).toBeUndefined();
    // t2 is not shown: its bars go when it is shown again, and no diff is asked for it.
    useTabs.getState().update("t2", { boundObject: undefined });
    h.asked.length = 0;
    ed.show(h.models.get("t2"));
    expect(ed.bars()).toEqual([]);
    await vi.runAllTimersAsync();
    expect(h.asked).toEqual([]);
  });
  it("a baseline set for a tab already closed (its Apply read back after the close) is not kept", () => {
    h.models.delete("t1");
    qd.setBaseline("t1", "applied");
    expect(qd.baselineOf("t1")).toBeUndefined();
  });
  it("a new baseline drops a diff of the old one still on its way", async () => {
    qd.setBaseline("t1", "old");
    ed.show(h.models.get("t1"));
    h.hold = true;
    await vi.advanceTimersByTimeAsync(0);
    expect(h.pending).toHaveLength(1);
    qd.setBaseline("t1", "applied");
    h.pending[0]([change(1, 2, 1, 2)]); // the old baseline's answer arrives before the new diff starts
    await vi.advanceTimersByTimeAsync(0);
    expect(ed.bars()).toEqual([]);
    h.pending[1]([]);
    await vi.runAllTimersAsync();
    expect(ed.bars()).toEqual([]);
  });
  it("bars of an older text are not drawn when the tab is shown again: the next diff draws", async () => {
    qd.setBaseline("t1", "a");
    h.answer = [change(1, 2, 1, 2)];
    ed.show(h.models.get("t1"));
    await vi.runAllTimersAsync();
    ed.show(h.models.get("t2"));
    // Edited while shown nowhere here (the compare dialog's right side is the tab's model).
    h.models.get("t1").version++;
    h.hold = true;
    ed.show(h.models.get("t1"));
    expect(ed.bars()).toEqual([]);
    await vi.advanceTimersByTimeAsync(0);
    h.pending.at(-1)!([change(1, 1, 1, 3)]);
    await vi.runAllTimersAsync();
    expect(ed.bars().map((b: any) => b.options.linesDecorationsClassName)).toEqual(["q-qd q-qd-add"]);
  });
  it("a tab's first diff is timed apart until one is drawn, also when the first answer was dropped for an edit", async () => {
    const timed = qd.quickDiffsFrom();
    qd.setBaseline("t1", "a");
    ed.show(h.models.get("t1"));
    h.hold = true;
    await vi.advanceTimersByTimeAsync(0);
    edit("t1");
    h.pending[0]([]); // dropped: the text changed
    await vi.advanceTimersByTimeAsync(qd.QUICK_DIFF_DEBOUNCE_MS);
    h.pending.at(-1)!([]);
    await vi.runAllTimersAsync();
    expect(timed().first).toHaveLength(1);
    expect(timed().later).toEqual([]);
    expect(timed().dropped).toBe(1);
  });
  it("a closed tab takes its baseline model with it", async () => {
    qd.setBaseline("t1", "a");
    ed.show(h.models.get("t1"));
    await vi.runAllTimersAsync();
    const base = h.baselines.at(-1);
    h.models.delete("t1");
    h.disposed.forEach((l) => l("t1"));
    expect(base.disposed).toBe(true);
    expect(qd.baselineOf("t1")).toBeUndefined();
  });
});
