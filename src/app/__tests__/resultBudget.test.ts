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

/** A run holding `mb` MB of Arrow data, started at `at`. */
function run(id: string, tabId: string, mb: number, at: number, state = "done") {
  useExecutions.getState().put({ id, tabId, sessionId: "s1", state: state as never, startedAt: at, resultSetCount: 1, truncated: false, messages: [], statistics: [], plans: [], sql: "select 1", lineOffset: 1 });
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
    expect(h.toast.mock.calls[0][1]).toBe("To save memory, the results of 1 older run in other tabs were cleared (open results passed 200 MB). Run them again to see them.");
    // Still over, but what is left must stay.
    h.rpc.mockClear();
    expect(A.enforceResultBudget(1 * MB)).toBe(1); // b2
    expect(A.enforceResultBudget(1 * MB)).toBe(0);
    expect(useTabs.getState().tabs.A.executions).toEqual(["a1", "a2"]);
    expect(useTabs.getState().tabs.B.executions).toEqual(["b3"]);
  });

  it("never releases a running run, the shown run, a pinned run or a compared run", () => {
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
    expect(A.enforceResultBudget(1 * MB)).toBe(1);
    expect(h.rpc.mock.calls.map((c) => (c[1] as { executionId: string }).executionId)).toEqual(["c2"]);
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
    run("n2", "N", 10, 2); // the cell that ran last: kept
    expect(A.enforceResultBudget(15 * MB)).toBe(1);
    expect(release).toHaveBeenCalledWith("N", ["n1"], A.RESULT_RELEASED_NOTE);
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
      expect(A.enforceResultBudget(MB)).toBe(0);
      data.finishStream();
      // The mock run carries only its byte estimate; finishStream removes empty incomplete sets.
      data.get(0).bytes = 20 * MB;
      expect(A.enforceResultBudget(MB)).toBe(1);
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
