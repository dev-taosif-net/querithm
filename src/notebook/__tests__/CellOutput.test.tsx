// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { act, cleanup, fireEvent, render, screen, within } from "@testing-library/react";
import { Profiler } from "react";

vi.mock("../../results/ResultGrid", () => ({ ResultGrid: (p: { engine: string; rs: { index: number } }) => <div data-testid="grid" data-engine={p.engine} data-set={p.rs.index} /> }));
vi.mock("../../charts/ChartView", () => ({ ChartView: () => <div data-testid="chart" /> }));
vi.mock("../runtime", () => ({ setCellChart: vi.fn() }));

import { CellOutput, NEAR_VIEW_MARGIN } from "../CellOutput";
import { executionData } from "../../results/model";
import { CHIPS_DRAWN } from "../../app/panelKit";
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

describe("a cell with several result sets", () => {
  it("lists them as the results panel's chips: click, arrow keys and the list choose the one shown", async () => {
    registerExecution("e1", ordersSet(0), ordersSet(1), ordersSet(2));
    render(<CellOutput tabId="nb" cell={cell()} engine="mssql" />);
    report(true);
    expect(screen.getByText("3 result sets · 9 rows")).toBeTruthy();
    const tabs = within(screen.getByRole("tablist", { name: "Result sets" })).getAllByRole("tab");
    expect(tabs.map((t) => t.getAttribute("aria-label"))).toEqual([1, 2, 3].map((n) => `Result set ${n}, 3 rows`));
    fireEvent.click(tabs[1]);
    expect((await screen.findByTestId("grid")).dataset.set).toBe("1");
    fireEvent.keyDown(tabs[1], { key: "ArrowRight" });
    expect(screen.getByTestId("grid").dataset.set).toBe("2");
    expect(screen.getByRole("tab", { selected: true })).toBe(tabs[2]);
    fireEvent.click(screen.getByRole("button", { name: "All result sets" }));
    fireEvent.click(screen.getByRole("menuitemradio", { name: "1 · 3 rows" }));
    expect(screen.getByTestId("grid").dataset.set).toBe("0");
  });

  it("a chip already drawn follows its set: its count grows and it stops saying that it loads", () => {
    vi.useFakeTimers();
    try {
      const growing = ordersSet(1);
      Object.assign(growing, { complete: false });
      const data = registerExecution("e1", ordersSet(0), growing);
      render(<CellOutput tabId="nb" cell={cell()} engine="mssql" />);
      const chip = () => screen.getAllByRole("tab")[1];
      expect(chip().getAttribute("aria-label")).toBe("Result set 2, 3 rows, still loading");
      Object.assign(growing, { rowCount: 7, complete: true });
      act(() => { data.notify(); vi.advanceTimersByTime(250); });
      expect(chip().getAttribute("aria-label")).toBe("Result set 2, 7 rows");
      expect(chip().textContent).toContain("7 rows");
      Object.assign(growing, { complete: false, interrupted: true });
      act(() => { data.notify(); vi.advanceTimersByTime(250); });
      expect(chip().getAttribute("aria-label")).toBe("Result set 2, 7 rows, stopped");
    } finally {
      vi.useRealTimers();
    }
  });

  it("the wheel over the strip scrolls the notebook, not the strip", () => {
    registerExecution("e1", ordersSet(0), ordersSet(1));
    const { container } = render(<CellOutput tabId="nb" cell={cell()} engine="mssql" />);
    const strip = container.querySelector<HTMLElement>(".q-ledger-scroller")!;
    Object.defineProperties(strip, { scrollWidth: { value: 900 }, clientWidth: { value: 300 } });
    expect(fireEvent.wheel(strip, { deltaY: 100 })).toBe(true); // not taken
    expect(strip.scrollLeft).toBe(0);
  });

  it("thousands of sets: a part of the chips is drawn, and a run that brings them draws the cell a few times a second", () => {
    vi.useFakeTimers();
    try {
      const data = registerExecution("e1", ordersSet(0));
      let renders = 0;
      render(<Profiler id="cell" onRender={() => void renders++}><CellOutput tabId="nb" cell={cell()} engine="mssql" /></Profiler>);
      renders = 0;
      const notify = () => act(() => data.notify());
      for (let i = 1; i < 5_000; i++) {
        data.resultSets.push(ordersSet(i));
        if (i % 100 === 0) notify();
      }
      notify();
      expect(renders).toBe(0);
      act(() => void vi.advanceTimersByTime(250));
      expect(renders).toBeLessThanOrEqual(3); // the cell, and its strip's own measure
      expect(screen.getByText("5,000 result sets · 15,000 rows")).toBeTruthy();
      expect(screen.getAllByRole("tab").length).toBeLessThanOrEqual(CHIPS_DRAWN);
    } finally {
      vi.useRealTimers();
    }
  });
});
