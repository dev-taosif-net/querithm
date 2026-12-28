import { beforeEach, describe, expect, it } from "vitest";
import { useTabs } from "../../store/tabs";
import { useExecutions } from "../../store/executions";
import { executionData } from "../model";
import { cleanCharts, setChartSpec, showResultAs, shownResultIndex } from "../resultViews";
import { ordersSet, registerExecution } from "./fixtures";
import { stagings } from "../staging";

beforeEach(() => {
  executionData.clear();
  stagings.clear();
  useTabs.setState({ tabs: { t1: { id: "t1", title: "q.sql", activeExecutionId: "e1", executions: ["e1"], bottomTab: "messages", bottomOpen: false } as never } });
});

describe("grid or chart per result set (Ctrl+1 / Ctrl+2)", () => {
  it("acts on the shown result set and opens the Results panel", () => {
    registerExecution("e1", ordersSet(0), ordersSet(3));
    useTabs.getState().update("t1", { resultIndex: 1 });
    expect(shownResultIndex(useTabs.getState().tabs.t1)).toBe(3);
    showResultAs("t1", "chart");
    expect(useTabs.getState().tabs.t1).toMatchObject({ charts: { 3: { view: "chart", spec: null } }, bottomTab: "results", bottomOpen: true });
    setChartSpec("t1", 3, { kind: "bar", x: "name", y: ["qty"], series: null, agg: "sum" });
    showResultAs("t1", "grid");
    expect(useTabs.getState().tabs.t1.charts?.[3]).toEqual({ view: "grid", spec: { kind: "bar", x: "name", y: ["qty"], series: null, agg: "sum" } });
  });
  it("staged changes of the shown set keep the grid: Ctrl+2 stores no chart for later; Ctrl+1 still works", () => {
    registerExecution("e1", ordersSet(0), ordersSet(1));
    stagings.set("e1:0", { hasChanges: true } as never);
    showResultAs("t1", "chart");
    expect(useTabs.getState().tabs.t1.charts).toBeUndefined();
    showResultAs("t1", "grid");
    expect(useTabs.getState().tabs.t1.bottomTab).toBe("results");
    useTabs.getState().update("t1", { resultIndex: 1 }); // another set's changes hold nobody
    showResultAs("t1", "chart");
    expect(useTabs.getState().tabs.t1.charts?.[1]?.view).toBe("chart");
  });
  it("does nothing without results", () => {
    showResultAs("t1", "chart");
    expect(useTabs.getState().tabs.t1.charts).toBeUndefined();
    showResultAs("missing", "chart");
  });
  it("on a run whose rows the result budget released, opens Results, which says so (P3)", () => {
    useExecutions.setState({ views: { e1: { id: "e1", released: true } as never } });
    showResultAs("t1", "chart");
    expect(useTabs.getState().tabs.t1).toMatchObject({ bottomTab: "results", bottomOpen: true });
    expect(useTabs.getState().tabs.t1.charts).toBeUndefined();
  });
  it("cleans charts read back from the workspace file", () => {
    expect(cleanCharts(null)).toBeUndefined();
    expect(cleanCharts([1])).toBeUndefined();
    expect(cleanCharts({ 0: { view: "chart", spec: { kind: "bar", x: "a", y: ["b"], agg: "sum" } }, 1: { view: "pie?", spec: { kind: "nope" } }, x: {}, "-1": {}, 2: 5 })).toEqual({
      0: { view: "chart", spec: { kind: "bar", x: "a", y: ["b"], series: null, agg: "sum" } },
      1: { view: "grid", spec: null },
    });
  });
});
