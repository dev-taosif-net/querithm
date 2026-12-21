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
      MouseTargetType: { GUTTER_LINE_DECORATIONS: 4 },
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

/** A tab's model: its version goes up with each edit. */
function tabModel() {
  const name = `inmemory://querithm/${Math.random()}.sql`;
  return { version: 1, uri: { toString: () => name }, disposed: false, getVersionId() { return this.version; }, isDisposed() { return this.disposed; } };
}
/** A main editor: its model, its bars (per collection), its mouse and model listeners. */
function mainEditor() {
  const ed: any = {
    model: null as any,
    /** Bars per model: Monaco removes an editor's own decorations from a model it switches away from. */
    drawn: new Map<any, any[]>(),
    modelCbs: [] as (() => void)[],
    mouseCbs: [] as ((e: any) => void)[],
    getModel() { return this.model; },
    show(m: any) { this.drawn.delete(this.model); this.model = m; this.modelCbs.forEach((c: () => void) => c()); },
    onDidChangeModel(cb: () => void) { this.modelCbs.push(cb); },
    onMouseDown(cb: (e: any) => void) { this.mouseCbs.push(cb); },
    onDidDispose() {},
    createDecorationsCollection() {
      // A collection works on the model its editor shows now.
      return { set: vi.fn((d: any[]) => { if (this.model) this.drawn.set(this.model, d); }), clear: vi.fn(() => { if (this.model) this.drawn.delete(this.model); }) };
    },
    /** The bars drawn now on the model shown. */
    bars() { return this.drawn.get(this.model) ?? []; },
    click(line: number, cls = "q-qd q-qd-mod", type = 4, leftButton = true) {
      const el = { classList: { contains: (c: string) => cls.split(" ").includes(c) } };
      const event = { preventDefault: vi.fn(), leftButton };
      this.mouseCbs.forEach((cb: (e: any) => void) => cb({ target: { type, element: el, position: { lineNumber: line } }, event }));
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
  qd.installQuickDiff((tabId, line) => clicks.push([tabId, line]));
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
    expect([3, 4, 5, 14, 1, 2].map((l) => qd.barAt(changes, l))).toEqual([3, 3, undefined, 15, 1, undefined]);
  });
});

describe("quick-diff bars in the main editor", () => {
  it("a bound tab with a baseline gets bars once the editor shows it, from the worker's diff of the baseline and the tab", async () => {
    qd.setBaseline("t1", "SELECT 1;");
    h.answer = [change(1, 2, 1, 2)];
    await vi.runAllTimersAsync();
    expect(h.asked).toEqual([]); // no editor shows the tab: nothing to draw on, nothing asked
    ed.show(h.models.get("t1"));
    await vi.runAllTimersAsync();
    expect(h.asked).toHaveLength(1);
    expect(h.asked[0].ed).toBe(ed);
    expect(h.asked[0].b).toBe(h.models.get("t1").uri.toString());
    // The baseline is a hidden plaintext model of its own.
    const base = h.baselines.at(-1);
    expect(base.lang).toBe("plaintext");
    expect(h.asked[0].a).toBe(base.uri.toString());
    expect(ed.bars().map((b: any) => b.options.linesDecorationsClassName)).toEqual(["q-qd q-qd-mod"]);
    // Timed for the bench: the tab's first diff apart (its baseline goes to the worker then), later ones together.
    expect(qd.quickDiffStats.first.length).toBeGreaterThan(0);
    const later = qd.quickDiffTimes.length;
    edit("t1");
    await vi.runAllTimersAsync();
    expect(qd.quickDiffTimes.length).toBe(later + 1);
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
    expect(e.preventDefault).toHaveBeenCalled();
    ed.click(14, "q-qd q-qd-del");
    expect(clicks.at(-1)).toEqual(["t1", 15]); // removed lines: the compare opens where they were
    // The lower half of the removed-lines mark lies over the next line: the same change.
    ed.click(15, "q-qd q-qd-del");
    expect(clicks.at(-1)).toEqual(["t1", 15]);
    clicks.pop();
    ed.click(4, "q-qd q-qd-mod", 4, false); // a right or middle click
    ed.click(4, "codicon codicon-folding-expanded");
    ed.click(4, "q-qd q-qd-mod", 2); // the text, not the gutter
    ed.click(30);
    expect(clicks).toHaveLength(2);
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
    const first = qd.quickDiffStats.first.length, later = qd.quickDiffTimes.length;
    qd.setBaseline("t1", "a");
    ed.show(h.models.get("t1"));
    h.hold = true;
    await vi.advanceTimersByTimeAsync(0);
    edit("t1");
    h.pending[0]([]); // dropped: the text changed
    await vi.advanceTimersByTimeAsync(qd.QUICK_DIFF_DEBOUNCE_MS);
    h.pending.at(-1)!([]);
    await vi.runAllTimersAsync();
    expect(qd.quickDiffStats.first.length).toBe(first + 1);
    expect(qd.quickDiffTimes.length).toBe(later);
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
