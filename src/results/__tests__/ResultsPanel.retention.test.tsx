// @vitest-environment jsdom
// Regression (2026-12-01, #13budget probe): the panel's chart spec setter was memoized in the render on (tab, set index),
// so when the tab moved from one run straight to another with the same set index, the setter made while the first run
// showed lived on — and with it that render's whole scope (V8 keeps one per call), the first run's result set included.
// The result budget released that run, yet its 308 MB stayed for as long as the setter did (the chart holds it).
//
// The test keeps only the setter the chart was given and asks whether the first run's set can still be collected. The
// panel is unmounted first: React's development build keeps render scopes of mounted elements through their owner
// stacks (`_debugStack`), which the production build does not have.
import { setFlagsFromString } from "node:v8";
import { runInNewContext } from "node:vm";
import { afterEach, beforeAll, expect, it, vi } from "vitest";
import { act, cleanup, render } from "@testing-library/react";

const chart = vi.hoisted(() => ({ onSpecChange: undefined as unknown }));
vi.mock("../ResultGrid", async (orig) => ({ ...(await orig<typeof import("../ResultGrid")>()), ResultGrid: () => <div data-testid="grid" /> }));
vi.mock("../../charts/ChartView", () => ({
  ChartView: (props: { onSpecChange: unknown }) => {
    chart.onSpecChange = props.onSpecChange;
    return <div data-testid="chart" />;
  },
}));
vi.mock("../../app/actions", () => ({ runQuery: vi.fn(), setBottomTab: vi.fn(), showRun: vi.fn() }));
vi.mock("../viewers/CellViewerPanel", () => ({ CellViewerPanel: () => <aside /> }));
vi.mock("../export", () => ({ exportFormats: [], exportResultSet: vi.fn() }));
vi.mock("../reveal", () => ({ revealEditorLine: vi.fn() }));

import { useExecutions } from "../../store/executions";
import { useProfiles } from "../../store/profiles";
import type { TabState } from "../../store/tabs";
import { executionData } from "../model";
import { ResultsPanel } from "../ResultsPanel";
import { ordersSet, registerExecution, view } from "./fixtures";

setFlagsFromString("--expose-gc");
const gc = runInNewContext("gc") as () => void;

beforeAll(async () => {
  await import("../ResultGrid");
});
afterEach(cleanup);

const tab = (activeExecutionId: string) =>
  ({ id: "tab1", title: "orders.sql", profileId: "p1", sessionId: "sess1", executions: ["e1", "e2"], bottomTab: "results", activeExecutionId, charts: { 0: { view: "chart" } } }) as unknown as TabState;

it("the chart's spec setter does not keep an earlier run's rows once the tab shows the next run", async () => {
  useProfiles.setState({ profiles: [{ id: "p1", engine: "mssql", environment: "dev" } as never] });
  registerExecution("e2", ordersSet(0));
  useExecutions.setState({ views: { e1: view("e1"), e2: view("e2") } });
  // Made in a function of its own, so no variable of this test holds the set.
  const first = (() => new WeakRef(registerExecution("e1", ordersSet(0)).resultSets[0]))();
  const { rerender, unmount, findByTestId } = render(<ResultsPanel tab={tab("e1")} />);
  await findByTestId("chart"); // the chart view loads lazily
  expect(chart.onSpecChange).toBeTypeOf("function");
  // Straight to the next run, whose rows are in: the same set index, so the setter may stay the same.
  rerender(<ResultsPanel tab={tab("e2")} />);
  const kept = chart.onSpecChange; // what the chart holds on to
  unmount();
  executionData.delete("e1");
  act(() => useExecutions.getState().drop("e1"));
  for (let i = 0; i < 5 && first.deref(); i++) {
    await new Promise((r) => setTimeout(r, 0));
    gc();
  }
  expect(kept).toBeTypeOf("function");
  expect(first.deref()).toBeUndefined();
});
