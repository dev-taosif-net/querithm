import { beforeEach, describe, expect, it, vi } from "vitest";

const h = vi.hoisted(() => ({ rpc: vi.fn(async (..._a: unknown[]): Promise<unknown> => undefined), toast: vi.fn(), sinks: [] as any[], pending: new Set<string>() }));

vi.mock("../../ipc/client", async (orig) => ({ ...(await orig<typeof import("../../ipc/client")>()), rpc: h.rpc, onNotify: () => () => {} }));
vi.mock("../../ipc/frames", () => ({
  streamExecution: (_id: string, sink: unknown) => {
    h.sinks.push(sink);
    return { cancel: vi.fn(), done: new Promise<void>(() => {}) };
  },
  stopStream: () => false,
  isStreaming: () => false,
  stopAllStreams: () => [],
  ResultsDroppedError: class extends Error {},
}));
vi.mock("../../editor/monaco", () => ({ monaco: { editor: { setModelMarkers: vi.fn() }, MarkerSeverity: { Error: 8 } } }));
vi.mock("../../editor/editors", () => ({
  languageFor: () => "tsql", createModel: vi.fn(), getModel: () => undefined, setModelLanguage: vi.fn(), disposeModel: vi.fn(), editorForTab: () => undefined, executableText: () => ({ sql: "", lineOffset: 1 }),
}));
vi.mock("../../results/staging", async (orig) => ({
  ...(await orig<typeof import("../../results/staging")>()),
  pendingIn: (ids: readonly string[]) => ids.filter((id) => h.pending.has(id)).map(() => ({ hasChanges: true })),
}));
vi.mock("../../store/ui", async (orig) => ({ ...(await orig<typeof import("../../store/ui")>()), toast: h.toast }));

import * as A from "../actions";
import { notebookHooks } from "../../notebook/hooks";
import { ArrowResultSet, ExecutionData, executionData } from "../../results/model";
import { RESULT_BUDGET_BYTES, runsToRelease } from "../../results/budget";
import { useExecutions } from "../../store/executions";
import { useTabs, type TabState } from "../../store/tabs";

const MB = 1024 * 1024;

/** A run holding `mb` MB of Arrow data, started at `at`; `seen` (P3): the user has seen it. */
function run(id: string, tabId: string, mb: number, at: number, state = "done", seen = true) {
  useExecutions.getState().put({ id, tabId, sessionId: "s1", state: state as never, startedAt: at, resultSetCount: 1, truncated: false, messages: [], statistics: [], plans: [], sql: "select 1", lineOffset: 1, seen });
  const d = new ExecutionData(id);
  d.streamEnded = state === "done";
  const rs = new ArrowResultSet(0);
  rs.bytes = mb * MB;
  d.resultSets.push(rs);
  executionData.set(id, d);
}

function tabs(...list: Partial<TabState>[]) {
  const all = Object.fromEntries(list.map((t) => [t.id!, { title: "t.sql", txState: "none", busy: false, dirty: false, bottomTab: "results", bottomOpen: true, bottomSize: 0.35, executions: [], ...t } as TabState]));
  useTabs.setState({ tabs: all, order: Object.keys(all), activeId: list[0].id, mru: [] });
}

beforeEach(() => {
  h.rpc.mockClear();
  h.toast.mockClear();
  h.sinks.length = 0;
  h.pending.clear();
  executionData.clear();
  useExecutions.setState({ views: {} });
  delete notebookHooks.heldRuns;
  delete notebookHooks.release;
});

describe("runsToRelease", () => {
  const r = (executionId: string, startedAt: number, bytes: number, releasable = true) => ({ executionId, startedAt, bytes, releasable });
  it("nothing while the total fits; else the oldest releasable runs with rows until it fits", () => {
    expect(runsToRelease([r("a", 1, 10)], 100, 100)).toEqual([]);
    expect(runsToRelease([r("new", 3, 50), r("old", 1, 50), r("mid", 2, 50)], 150, 100)).toEqual(["old"]);
    expect(runsToRelease([r("new", 3, 50), r("old", 1, 50), r("mid", 2, 50)], 150, 40)).toEqual(["old", "mid", "new"]);
    expect(runsToRelease([r("kept", 1, 90, false), r("empty", 0, 0), r("b", 2, 30)], 120, 100)).toEqual(["b"]);
  });
});

describe("enforceResultBudget (H1)", () => {
  it("under the budget nothing is released", () => {
    tabs({ id: "A", executions: ["a1"], activeExecutionId: "a1" }, { id: "B", executions: ["b1", "b2"], activeExecutionId: "b2" });
    run("a1", "A", 10, 1);
    run("b1", "B", 10, 2);
    run("b2", "B", 10, 3);
    expect(A.enforceResultBudget(100 * MB)).toBe(0);
    expect(h.rpc).not.toHaveBeenCalled();
  });

  it("over the budget: the oldest run of another tab goes (closed on the sidecar) and the user is told once", () => {
    tabs({ id: "A", executions: ["a1", "a2"], activeExecutionId: "a2" }, { id: "B", executions: ["b1", "b2", "b3"], activeExecutionId: "b3" });
    run("a1", "A", 50, 1); // the active tab's: never
    run("a2", "A", 50, 6);
    run("b1", "B", 40, 2);
    run("b2", "B", 40, 3);
    run("b3", "B", 40, 4); // B's latest and shown run: kept
    expect(A.enforceResultBudget(200 * MB)).toBe(1);
    expect(h.rpc).toHaveBeenCalledWith("query.close", { executionId: "b1" });
    expect(executionData.has("b1")).toBe(false);
    expect(useExecutions.getState().views.b1).toBeUndefined();
    expect(useTabs.getState().tabs.B.executions).toEqual(["b2", "b3"]);
    expect(h.toast).toHaveBeenCalledTimes(1);
    expect(h.toast.mock.calls[0][1]).toBe("To save memory, 1 result in other tabs was cleared (open results passed 200 MB). Run it again to see it.");
    // Still over: the older b2 first, then (P3) the run hidden B shows; the active tab's 100 MB stay.
    h.rpc.mockClear();
    expect(A.enforceResultBudget(120 * MB)).toBe(2);
    expect(h.rpc.mock.calls.map((c) => (c[1] as { executionId: string }).executionId)).toEqual(["b2", "b3"]);
    expect(A.enforceResultBudget(120 * MB)).toBe(0);
    expect(useTabs.getState().tabs.A.executions).toEqual(["a1", "a2"]);
    // B still shows its run: the view stays, marked released, without its rows.
    expect(useTabs.getState().tabs.B.executions).toEqual(["b3"]);
    expect(useExecutions.getState().views.b3?.released).toBe(true);
    expect(executionData.has("b3")).toBe(false);
  });

  // Performance stress 2026-11-30 P3: six tabs each showing one 1M-row result held 2.25 GB, and none was releasable.
  it("P3: tabs that each show one big result: the hidden ones go, oldest first, only after every older run", () => {
    tabs(
      { id: "A", executions: ["a1"], activeExecutionId: "a1" },
      { id: "B", executions: ["b1"], activeExecutionId: "b1" },
      { id: "C", executions: ["c0", "c1"], activeExecutionId: "c1" },
      { id: "D", executions: ["d1"], activeExecutionId: "d1" },
    );
    run("a1", "A", 300, 4); // the active tab's: never
    run("b1", "B", 300, 1);
    run("c0", "C", 50, 3); // older, but newer than b1: still goes first
    run("c1", "C", 300, 2);
    run("d1", "D", 300, 5);
    // 1,250 MB against 512: c0 (older run) first, then the shown runs of hidden tabs, oldest first: b1, c1, then d1.
    expect(A.enforceResultBudget()).toBe(4);
    expect(h.rpc.mock.calls.map((c) => (c[1] as { executionId: string }).executionId).sort()).toEqual(["b1", "c0", "c1", "d1"]);
    expect(executionData.has("a1")).toBe(true);
    for (const id of ["b1", "c1", "d1"]) expect(useExecutions.getState().views[id]?.released).toBe(true);
    expect(useExecutions.getState().views.c0).toBeUndefined();
    expect(h.toast.mock.calls[0][1]).toBe("To save memory, 4 results in other tabs were cleared (open results passed 512 MB). Run them again to see them.");
  });

  it("P3: when what must stay is over the budget by itself, no shown run of a background tab goes", () => {
    tabs(
      { id: "A", executions: ["a1"], activeExecutionId: "a1" },
      { id: "B", executions: ["b1"], activeExecutionId: "b1" },
      { id: "C", executions: ["c1"], activeExecutionId: "c1" },
    );
    run("a1", "A", 600, 3); // a "No limit" run in the active tab
    run("b1", "B", 5, 1);
    run("c1", "C", 5, 2);
    // Clearing B and C would free 10 MB and leave 600 MB: it would only lose them.
    expect(A.enforceResultBudget()).toBe(0);
    expect(h.rpc).not.toHaveBeenCalled();
  });

  // Round-2 audit 2026-11-30: a streaming "No limit" run is checked every 32 MB; on its way past the budget it cleared the
  // background tabs one by one, though by its end what had to stay was over the budget by itself.
  it("P3: no shown run goes while a result still streams", () => {
    tabs({ id: "A", executions: ["a1"], activeExecutionId: "a1" }, { id: "B", executions: ["b1"], activeExecutionId: "b1" });
    run("a1", "A", 300, 2, "streaming");
    run("b1", "B", 300, 1);
    expect(A.enforceResultBudget()).toBe(0);
    executionData.get("a1")!.streamEnded = true;
    useExecutions.getState().patch("a1", { state: "done" });
    expect(A.enforceResultBudget()).toBe(1); // at its end, B's shown run can bring the total under
    expect(useExecutions.getState().views.b1?.released).toBe(true);
  });

  // CI #13budget 2026-12-08: a 60 s WAITFOR in one tab, with no rows, held four hidden 1M-row results (1.2 GB against
  // 512 MB) until it ended. A stream holding no rows and no more than a few MB says nothing about the budget.
  it("P3: a running stream that holds no rows yet does not hold the budget; one with rows does", () => {
    tabs(
      { id: "A", executions: ["a1"], activeExecutionId: "a1" },
      { id: "B", executions: ["b1"], activeExecutionId: "b1" },
      { id: "C", executions: ["c1"], activeExecutionId: "c1" },
    );
    useTabs.setState({ mru: ["A", "C", "B"] });
    run("a1", "A", 0, 3, "streaming");
    executionData.get("a1")!.resultSets[0].bytes = 2_000; // its schema only
    run("b1", "B", 300, 1);
    run("c1", "C", 300, 2);
    expect(A.enforceResultBudget()).toBe(1); // B, the least recently used, brings 600 MB under 512
    expect(useExecutions.getState().views.b1?.released).toBe(true);
    // The same stream once its first rows are in: shown runs wait for its end again.
    executionData.get("a1")!.resultSets[0].rowCount = 10;
    run("c2", "C", 600, 4);
    useTabs.setState({ tabs: { ...useTabs.getState().tabs, C: { ...useTabs.getState().tabs.C, executions: ["c1", "c2"], activeExecutionId: "c2" } } });
    h.rpc.mockClear();
    expect(A.enforceResultBudget()).toBe(1); // only the older c1 goes; the shown c2 stays while a1 streams rows
    expect(h.rpc.mock.calls.map((c) => (c[1] as { executionId: string }).executionId)).toEqual(["c1"]);
    expect(executionData.has("c2")).toBe(true);
  });

  // Bench #13budget 2026-12-01: a run the webview writes itself (a refused statement, a lost in-memory database) has no
  // stream, so its data never ended; while one existed in any tab, every result counted as still streaming and no shown
  // run of a hidden tab could go, for the rest of the session.
  it("P3: data that never streams (a run the webview wrote, data no run owns) does not hold the budget", () => {
    tabs(
      { id: "A", executions: [], activeExecutionId: undefined },
      { id: "B", executions: ["b1"], activeExecutionId: "b1" },
      { id: "C", executions: ["c1"], activeExecutionId: "c1" },
    );
    useTabs.setState({ mru: ["A", "C", "B"] });
    A.showTabMessages("A", "DROP TABLE t", 1, [{ severity: "error", message: "Refused: a destructive statement." }]);
    run("b1", "B", 300, 1);
    run("c1", "C", 300, 2);
    // Data no run owns any more (its view went), never marked ended.
    executionData.set("orphan", new ExecutionData("orphan"));
    expect(A.enforceResultBudget()).toBe(1); // B, the least recently used, brings 600 MB under 512
    expect(useExecutions.getState().views.b1?.released).toBe(true);
  });

  it("P3: a run that ended in a hidden tab stays until the user has seen it, then goes", () => {
    const off = A.installResultSeen();
    try {
      tabs({ id: "A", executions: ["a1"], activeExecutionId: "a1" }, { id: "B", executions: ["b1"], activeExecutionId: "b1" });
      run("a1", "A", 10, 2);
      run("b1", "B", 600, 1, "done", false); // a "No limit" run that finished while the user was in A
      expect(A.enforceResultBudget()).toBe(0);
      expect(executionData.has("b1")).toBe(true);
      // The user looks at it, then goes back to A.
      useTabs.getState().setActive("B");
      expect(useExecutions.getState().views.b1?.seen).toBe(true);
      useTabs.getState().setActive("A");
      expect(A.enforceResultBudget()).toBe(1);
    } finally {
      off();
    }
  });

  it("P3: shown runs go least recently used tab first, not oldest run first", () => {
    tabs(
      { id: "A", executions: ["a1"], activeExecutionId: "a1" },
      { id: "B", executions: ["b1"], activeExecutionId: "b1" },
      { id: "C", executions: ["c1"], activeExecutionId: "c1" },
    );
    useTabs.setState({ mru: ["A", "B", "C"] }); // B used a moment ago, C long ago
    run("a1", "A", 10, 3);
    run("b1", "B", 300, 1); // the older run, in the tab just left
    run("c1", "C", 300, 2);
    expect(A.enforceResultBudget()).toBe(1);
    expect(h.rpc).toHaveBeenCalledWith("query.close", { executionId: "c1" });
    expect(executionData.has("b1")).toBe(true);
  });

  it("P3: a tab that pins sets or compares runs keeps its shown run", () => {
    tabs(
      { id: "A", executions: ["a1"], activeExecutionId: "a1" },
      { id: "B", executions: ["b0", "b1"], activeExecutionId: "b1", pins: [{ executionId: "b0", resultIndex: 0 }] },
      { id: "C", executions: ["c0", "c1"], activeExecutionId: "c1", compare: { executionId: "c0", resultIndex: 0 } },
      { id: "D", executions: ["d1"], activeExecutionId: "d1" },
    );
    run("a1", "A", 10, 1);
    run("b0", "B", 10, 2);
    run("b1", "B", 10, 3);
    run("c0", "C", 10, 4);
    run("c1", "C", 10, 5);
    run("d1", "D", 10, 6);
    // 60 MB against 55: B's and C's shown runs stay with their pin and comparison; D's goes.
    expect(A.enforceResultBudget(55 * MB)).toBe(1);
    expect(h.rpc.mock.calls.map((c) => (c[1] as { executionId: string }).executionId)).toEqual(["d1"]);
  });

  it("P3: older runs alone that bring the total under the budget leave every shown run alone", () => {
    tabs({ id: "A", executions: ["a1"], activeExecutionId: "a1" }, { id: "B", executions: ["b1", "b2"], activeExecutionId: "b2" });
    run("a1", "A", 10, 1);
    run("b1", "B", 30, 2);
    run("b2", "B", 30, 3);
    expect(A.enforceResultBudget(45 * MB)).toBe(1);
    expect(h.rpc.mock.calls.map((c) => (c[1] as { executionId: string }).executionId)).toEqual(["b1"]);
    expect(useExecutions.getState().views.b2?.released).toBeUndefined();
  });

  it("never releases a running run, a pinned run or a compared run; shown runs of hidden tabs go last", () => {
    tabs(
      { id: "A", executions: ["a1"], activeExecutionId: "a1" },
      { id: "B", executions: ["b1", "b2", "b3"], activeExecutionId: "b1", compare: { executionId: "b2", resultIndex: 0 } },
      { id: "C", executions: ["c1", "c2", "c3"], activeExecutionId: "c3", pins: [{ executionId: "c1", resultIndex: 0 }] },
      { id: "D", executions: ["d1", "d2"], activeExecutionId: "d2" },
    );
    run("a1", "A", 10, 0);
    run("b1", "B", 10, 1);
    run("b2", "B", 10, 2);
    run("b3", "B", 10, 3);
    run("c1", "C", 10, 4);
    run("c2", "C", 10, 5);
    run("c3", "C", 10, 6);
    run("d1", "D", 10, 7, "streaming");
    run("d2", "D", 10, 8);
    // c2 is the only older run that may go. No shown run goes while D's d1 still streams (its size so far says nothing of
    // its end); and B compares, C pins: their shown runs would stay anyway. Never: a1, b2, c1, d1.
    expect(A.enforceResultBudget(75 * MB)).toBe(1);
    expect(h.rpc.mock.calls.map((c) => (c[1] as { executionId: string }).executionId)).toEqual(["c2"]);
    for (const id of ["a1", "b1", "b2", "b3", "c1", "c3", "d1", "d2"]) expect(executionData.has(id)).toBe(true);
  });

  it("never releases a run whose grid holds unsaved edits", () => {
    tabs({ id: "A", executions: ["a1"], activeExecutionId: "a1" }, { id: "B", executions: ["b1", "b2", "b3"], activeExecutionId: "b3" });
    run("a1", "A", 10, 0);
    run("b1", "B", 10, 1);
    run("b2", "B", 10, 2);
    run("b3", "B", 10, 3);
    h.pending.add("b1");
    expect(A.enforceResultBudget(35 * MB)).toBe(1);
    expect(h.rpc.mock.calls.map((c) => (c[1] as { executionId: string }).executionId)).toEqual(["b2"]);
    expect(useTabs.getState().tabs.B.executions).toEqual(["b1", "b3"]);
  });

  it("H2: a notebook's cells count, and its released cells go through the notebook", () => {
    const release = vi.fn();
    notebookHooks.heldRuns = (id) => (id === "N" ? ["n1", "n2"] : []);
    notebookHooks.release = release;
    tabs({ id: "A", executions: ["a1"], activeExecutionId: "a1" }, { id: "N", notebook: true, activeExecutionId: "n2" });
    run("a1", "A", 10, 0);
    run("n1", "N", 10, 1);
    run("n2", "N", 10, 2); // the cell that ran last: kept while older cells can go
    expect(A.enforceResultBudget(25 * MB)).toBe(1);
    expect(release).toHaveBeenCalledWith("N", ["n1"], A.RESULT_RELEASED_NOTE);
    // P3: past that, the hidden notebook's last cell goes too, through the notebook (it keeps a text preview).
    release.mockClear();
    executionData.delete("n1");
    expect(A.enforceResultBudget(15 * MB)).toBe(1);
    expect(release).toHaveBeenCalledWith("N", ["n2"], A.RESULT_RELEASED_NOTE);
  });

  it("keeps split-view results visible and waits for the final frame before eviction", () => {
    tabs({ id: "A" }, { id: "B", executions: ["b1", "b2"], activeExecutionId: "b2" });
    run("b1", "B", 20, 1);
    run("b2", "B", 20, 2);
    A.workspaceHooks.isTabVisible = id => id === "B";
    try {
      expect(A.enforceResultBudget(MB)).toBe(0);
      A.workspaceHooks.isTabVisible = undefined;
      const data = executionData.get("b1")!;
      data.streamEnded = false;
      // b1 is still streaming: it stays, and no shown run goes while it does.
      expect(A.enforceResultBudget(25 * MB)).toBe(0);
      expect(h.rpc).not.toHaveBeenCalled();
      data.finishStream();
      // The mock run carries only its byte estimate; finishStream removes empty incomplete sets.
      data.get(0).bytes = 20 * MB;
      expect(A.enforceResultBudget(25 * MB)).toBe(1);
      expect(h.rpc).toHaveBeenCalledWith("query.close", { executionId: "b1" });
    } finally {
      A.workspaceHooks.isTabVisible = undefined;
    }
  });

  it("a run's end checks the budget (the default 512 MB)", () => {
    tabs({ id: "A", executions: [], activeExecutionId: undefined }, { id: "B", executions: ["b1", "b2"], activeExecutionId: "b2" });
    run("b1", "B", RESULT_BUDGET_BYTES / MB, 1);
    run("b2", "B", 1, 2);
    A.trackExecution("A", "s1", "a1", "select 1", 1);
    expect(h.rpc).not.toHaveBeenCalledWith("query.close", { executionId: "b1" });
    h.sinks[0].onEnd();
    expect(h.rpc).toHaveBeenCalledWith("query.close", { executionId: "b1" });
  });
});
