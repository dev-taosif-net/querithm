// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { act, cleanup, render, screen } from "@testing-library/react";

vi.mock("../../results/ResultGrid", () => ({ ResultGrid: (p: { engine: string }) => <div data-testid="grid" data-engine={p.engine} /> }));
vi.mock("../../charts/ChartView", () => ({ ChartView: () => <div data-testid="chart" /> }));
vi.mock("../runtime", () => ({ setCellChart: vi.fn() }));
// The real one pulls in the whole results panel (Monaco among it); the cell only needs the registered data.
vi.mock("../../results/ResultsPanel", async () => {
  const { executionData } = await import("../../results/model");
  return { useExecutionData: (id: string) => executionData.get(id) };
});

import { CellOutput, NEAR_VIEW_MARGIN } from "../CellOutput";
import { executionData } from "../../results/model";
import { useExecutions } from "../../store/executions";
import { ordersSet, registerExecution, view } from "../../results/__tests__/fixtures";
import type { CellState } from "../store";

/** The observers the cells made: report one crossing to all of them. */
let observers: { cb: IntersectionObserverCallback; margin?: string; disconnected: boolean }[] = [];
const report = (isIntersecting: boolean) => act(() => observers.filter((o) => !o.disconnected).forEach((o) => o.cb([{ isIntersecting } as IntersectionObserverEntry], {} as IntersectionObserver)));

beforeEach(() => {
  observers = [];
  vi.stubGlobal("IntersectionObserver", class {
    o: (typeof observers)[number];
    constructor(cb: IntersectionObserverCallback, opts?: IntersectionObserverInit) {
      this.o = { cb, margin: opts?.rootMargin, disconnected: false };
      observers.push(this.o);
    }
    observe() {}
    disconnect() { this.o.disconnected = true; }
  });
  useExecutions.setState({ views: { e1: view("e1", { state: "done" }) } });
  registerExecution("e1", ordersSet());
});
afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  executionData.clear();
});

const cell = (over: Partial<CellState> = {}): CellState => ({ id: "c1", kind: "sql", source: "select 1", status: "done", executionId: "e1", ...over });

describe("CellOutput mounts a grid or chart only near the view (H2)", () => {
  it("a cell far from the view keeps the output's size without a grid; scrolling near mounts it, away unmounts it", async () => {
    const { container } = render(<CellOutput tabId="nb" cell={cell()} engine="mssql" />);
    expect(screen.getByText("3 rows")).toBeTruthy(); // the summary is always there
    expect(screen.queryByTestId("grid")).toBeNull();
    expect(container.querySelector("[data-q-cell-parked]")).not.toBeNull();
    expect(observers[0].margin).toBe(NEAR_VIEW_MARGIN);
    report(true);
    expect(await screen.findByTestId("grid")).toBeTruthy();
    report(false);
    expect(screen.queryByTestId("grid")).toBeNull();
  });

  it("the grid keeps the engine its run went to when the notebook moves to another connection", async () => {
    const { rerender } = render(<CellOutput tabId="nb" cell={cell()} engine="cassandra" />);
    report(true);
    expect((await screen.findByTestId("grid")).dataset.engine).toBe("cassandra"); // a run that kept none
    act(() => useExecutions.getState().patch("e1", { engine: "pg" }));
    rerender(<CellOutput tabId="nb" cell={cell()} engine="cassandra" />);
    expect(screen.getByTestId("grid").dataset.engine).toBe("pg");
  });

  it("a chart cell too; a hidden notebook mounts neither", async () => {
    const { rerender } = render(<CellOutput tabId="nb" cell={cell({ view: "chart" })} engine="mssql" />);
    report(true);
    expect(await screen.findByTestId("chart")).toBeTruthy();
    rerender(<CellOutput tabId="nb" cell={cell({ view: "chart" })} engine="mssql" visible={false} />);
    expect(screen.queryByTestId("chart")).toBeNull();
  });

  it("a released result shows the text preview it kept", () => {
    render(<CellOutput tabId="nb" cell={cell({ executionId: undefined, saved: { columns: ["id"], rows: [["1"]], rowCount: 40 } as never })} engine="mssql" />);
    expect(screen.getByText(/40 rows/)).toBeTruthy();
    expect(screen.getByText("1")).toBeTruthy();
  });
});
