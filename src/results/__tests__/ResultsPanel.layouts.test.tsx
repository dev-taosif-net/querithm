// @vitest-environment jsdom
// The Results panel's layouts for several result sets (§12 bottom panel): Tabs, Stacked and Side by side, with pins,
// maximize, Differences and Export all. The grid, chart and export are stubs; the layout logic is real.
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from "vitest";
import { act, cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";

const { grid, exportAll, toast } = vi.hoisted(() => ({
  grid: { all: [] as Record<string, unknown>[] },
  exportAll: vi.fn(async (..._a: unknown[]) => {}),
  toast: vi.fn(),
}));

vi.mock("../ResultGrid", async (orig) => {
  const actual = await orig<typeof import("../ResultGrid")>();
  return {
    ...actual,
    ResultGrid: (props: { handleRef?: { current: unknown }; rs: { index: number } }) => {
      grid.all.push(props as never);
      if (props.handleRef) props.handleRef.current = { copySelection: () => "a", selectedRefs: () => [] };
      return <div data-testid="grid" data-set={props.rs.index} data-handle={props.handleRef ? "" : undefined} />;
    },
  };
});
vi.mock("../../charts/ChartView", () => ({ ChartView: () => <div data-testid="chart" /> }));
vi.mock("../export", () => ({
  exportFormats: [{ format: "csv", label: "CSV" }],
  exportAllFormats: [{ format: "xlsx", label: "Excel (.xlsx), a sheet per result set" }],
  exportResultSet: vi.fn(async () => {}),
  exportAllResultSets: exportAll,
}));
vi.mock("../../app/actions", () => ({ runQuery: vi.fn(), setBottomTab: vi.fn(), showRun: vi.fn() }));
vi.mock("../reveal", () => ({ revealEditorLine: vi.fn() }));
// F4 asks the editor where the cursor is (panelActions); no editor here.
vi.mock("../../editor/editors", () => ({ editorForTab: () => undefined }));
vi.mock("../gridEdit", async (orig) => ({ ...(await orig<typeof import("../gridEdit")>()), applyChanges: vi.fn(), reviewChanges: vi.fn(), scheduleTokens: vi.fn() }));
vi.mock("../../store/ui", async (orig) => ({ ...(await orig<typeof import("../../store/ui")>()), toast }));

import type { Engine, ServerMessage } from "../../ipc/contract";
import { ENGINES } from "../../engines";
import { PanelWidthContext } from "../../app/panelKit";
import { useExecutions } from "../../store/executions";
import { useProfiles } from "../../store/profiles";
import { useSettings } from "../../store/settings";
import { useTabs } from "../../store/tabs";
import { useUi } from "../../store/ui";
import { ArrowResultSet, executionData } from "../model";
import { ResultsPanel } from "../ResultsPanel";
import { stagings } from "../staging";
import { stagingFor } from "../gridEdit";
import { editInfo, ordersBatch, ordersSet, registerExecution, view } from "./fixtures";
import { MAX_MOUNTED, SIDE_TOO_NARROW } from "../resultLayout";
import { CompactSelection } from "@glideapps/glide-data-grid";
import { gridView } from "../ResultGrid";
import { exportResultSet } from "../export";
import { stepError, stepOutput } from "../panelActions";
import { stubLedgerLayout } from "../../app/__tests__/ledgerLayout";

/** A typical "no such object" error of each engine, as its driver words it. */
const ENGINE_ERROR: Record<Engine, string> = {
  mssql: "Invalid object name 'dbo.Invoce'.",
  pg: 'relation "invoce" does not exist',
  mySql: "Table 'shop.invoce' doesn't exist",
  oracle: "ORA-00942: table or view does not exist",
  sqlite: "no such table: invoce",
  duckDb: "Catalog Error: Table with name invoce does not exist!",
  clickHouse: "Code: 60. DB::Exception: Unknown table expression identifier 'invoce'. (UNKNOWN_TABLE)",
  cockroachDb: 'relation "invoce" does not exist',
  tiDb: "Table 'shop.invoce' doesn't exist",
  cassandra: "table invoce does not exist",
};

beforeAll(async () => {
  await import("../ResultGrid");
});

const tab = (over = {}) => ({ id: "tab1", title: "orders.sql", profileId: "p1", sessionId: "sess1", activeExecutionId: "e1", executions: ["e1"], ...over }) as never;
function LivePanel({ width = "wide" as const }: { width?: "wide" | "mid" | "narrow" }) {
  const t = useTabs((s) => s.tabs.tab1);
  return <PanelWidthContext.Provider value={width}><ResultsPanel tab={t} /></PanelWidthContext.Provider>;
}
const sets = (n: number) => Array.from({ length: n }, (_, i) => ordersSet(i));
function setup(n: number, layout?: "tabs" | "stacked" | "side", viewOver = {}) {
  useExecutions.setState({ views: { e1: view("e1", { resultSetCount: n, ...viewOver }) } });
  registerExecution("e1", ...sets(n));
  if (layout) useTabs.setState({ tabs: { tab1: tab({ resultLayout: layout }) } });
}
const sections = () => [...document.querySelectorAll<HTMLElement>("[data-q-pane-key]")];
const layoutAttr = () => document.querySelector("[data-q-results]")?.getAttribute("data-q-result-layout");
const switchGroup = () => screen.queryByRole("group", { name: "Lay out the result sets" });
const handleGrid = () => document.querySelector<HTMLElement>("[data-testid=grid][data-handle]");

beforeEach(() => {
  stagings.clear();
  useUi.setState({ dialogs: [] });
  executionData.clear();
  useExecutions.setState({ views: {} });
  useSettings.setState({ resultLayout: "tabs" } as never);
  useProfiles.setState({ profiles: [{ id: "p1", engine: "mssql", environment: "dev" } as never] });
  useTabs.setState({ tabs: { tab1: tab() } });
  vi.clearAllMocks();
  grid.all = [];
});
afterEach(cleanup);

describe("choosing the layout", () => {
  it("one result set shows alone whatever the layout, with no layout switch", async () => {
    setup(1, "stacked");
    render(<LivePanel />);
    await screen.findByTestId("grid");
    expect(layoutAttr()).toBe("tabs");
    expect(switchGroup()).toBeNull();
  });

  it("Tabs is the default; the switch stores the tab's own choice and the panel lays the sets out at once", async () => {
    setup(2);
    render(<LivePanel />);
    await screen.findByTestId("grid");
    expect(layoutAttr()).toBe("tabs");
    expect(screen.getAllByTestId("grid")).toHaveLength(1);
    fireEvent.click(within(switchGroup()!).getByRole("button", { name: "Stacked: one under another" }));
    expect(useTabs.getState().tabs.tab1.resultLayout).toBe("stacked");
    await waitFor(() => expect(screen.getAllByTestId("grid")).toHaveLength(2));
    expect(layoutAttr()).toBe("stacked");
    expect(within(switchGroup()!).getByRole("button", { name: "Stacked: one under another" }).getAttribute("aria-pressed")).toBe("true");
  });

  it("with the layout switch in the row, Go to column is icon-only even when wide (the result set chips need the room)", async () => {
    setup(2, "side");
    render(<LivePanel />);
    await waitFor(() => expect(screen.getAllByTestId("grid")).toHaveLength(2));
    const b = document.querySelector("[data-q-goto-column]")!;
    expect(b.getAttribute("aria-label")).toBe("Go to column");
    expect(b.textContent).toBe("");
  });

  it("the layout switch and Differences sit left of Grid / Chart, so switching to a chart does not move them", async () => {
    setup(2, "side");
    render(<LivePanel />);
    await waitFor(() => expect(screen.getAllByTestId("grid")).toHaveLength(2));
    const view = () => screen.getByRole("group", { name: "Show the result as" });
    const before = (a: Element, b: Element) => !!(a.compareDocumentPosition(b) & Node.DOCUMENT_POSITION_FOLLOWING);
    expect(before(switchGroup()!, view())).toBe(true);
    expect(before(document.querySelector("[data-q-side-diff]")!, view())).toBe(true);
    const row = switchGroup()!.parentElement!;
    const slot = () => [...row.children].indexOf(switchGroup()!);
    const at = slot();
    fireEvent.click(within(view()).getByRole("button", { name: "Chart" }));
    await waitFor(() => expect(screen.getAllByTestId("chart").length).toBeGreaterThan(0));
    expect(slot()).toBe(at);
    expect(before(switchGroup()!, view())).toBe(true);
  });

  it("the Settings default applies to a tab without its own choice", async () => {
    useSettings.setState({ resultLayout: "side" } as never);
    setup(2);
    render(<LivePanel />);
    await waitFor(() => expect(screen.getAllByTestId("grid")).toHaveLength(2));
    expect(layoutAttr()).toBe("side");
  });
});

describe("Stacked", () => {
  it("every set one under another; the selected one has the tools' grid handle; clicking another selects it", async () => {
    setup(3, "stacked");
    render(<LivePanel />);
    await waitFor(() => expect(screen.getAllByTestId("grid")).toHaveLength(3));
    expect(sections().map((s) => s.dataset.qPaneKey)).toEqual(["e1:0", "e1:1", "e1:2"]);
    expect(handleGrid()?.dataset.set).toBe("0");
    expect(document.querySelectorAll("[data-testid=grid][data-handle]")).toHaveLength(1);
    fireEvent.pointerDown(sections()[2]);
    expect(useTabs.getState().tabs.tab1.resultIndex).toBe(2);
    await waitFor(() => expect(handleGrid()?.dataset.set).toBe("2"));
    expect(sections()[2].hasAttribute("data-q-pane-selected")).toBe(true);
    // The footer and tools describe the selected set.
    expect(document.querySelector("[data-q-panel-footer]")?.textContent).toMatch(/Result set 3/);
  });

  it("errors sit in place between the sets around them", async () => {
    const e: ServerMessage = { executionId: "e1", severity: "error", message: "Invalid column name 'x'.\nmore", batchIndex: 0, ts: 1, editorLine: 4 } as ServerMessage;
    setup(2, "stacked", { messages: [e], setAfter: { 0: 0, 1: 1 } });
    render(<LivePanel />);
    await waitFor(() => expect(screen.getAllByTestId("grid")).toHaveLength(2));
    const order = [...document.querySelectorAll<HTMLElement>("[data-q-stack-key]")].map((x) => x.dataset.qStackKey);
    expect(order).toEqual(["e1:0", "err:0", "e1:1"]);
    const card = document.querySelector("[data-q-stack-error]")!;
    expect(card.textContent).toContain("Error · line 4");
    expect(card.textContent).toContain("Invalid column name 'x'.");
    expect(card.textContent).not.toContain("more");
    fireEvent.click(within(card as HTMLElement).getByRole("button", { name: "Show" }));
    expect(useTabs.getState().tabs.tab1.ledgerError).toBe(0);
  });

  it("many sets: at most 8 live grids (the rest are placeholders of the same height); sets after the 20th start collapsed", async () => {
    setup(25, "stacked");
    render(<LivePanel />);
    await waitFor(() => expect(screen.getAllByTestId("grid")).toHaveLength(MAX_MOUNTED));
    expect(sections()).toHaveLength(25);
    const collapsed = sections().filter((s) => s.querySelector("[aria-label^=\"Expand result set\"]"));
    expect(collapsed.map((s) => s.dataset.qPaneKey)).toEqual(["e1:20", "e1:21", "e1:22", "e1:23", "e1:24"]);
    expect(document.querySelectorAll("[data-q-pane-placeholder]")).toHaveLength(25 - 5 - MAX_MOUNTED);
    // Selecting a far set (a chip, Alt+PageDown) mounts and expands it.
    act(() => useTabs.getState().update("tab1", { resultIndex: 23 }));
    await waitFor(() => expect(handleGrid()?.dataset.set).toBe("23"));
    // Collapse and expand by the caption's button.
    const first = within(sections()[0]).getByRole("button", { name: "Collapse result set 1" });
    fireEvent.click(first);
    expect(within(sections()[0]).getByRole("button", { name: "Expand result set 1" })).toBeTruthy();
  });

  it("thousands of sets: only the groups near the view are drawn, the others are boxes of their height; a chosen far set is drawn and shown", async () => {
    // Every observer of the stack, with what it watches; a report is given by the test.
    const all: { cb: IntersectionObserverCallback; margin?: string; targets: Set<Element> }[] = [];
    vi.stubGlobal("IntersectionObserver", class {
      o: (typeof all)[number];
      constructor(cb: IntersectionObserverCallback, opt?: IntersectionObserverInit) { all.push((this.o = { cb, margin: opt?.rootMargin, targets: new Set() })); }
      observe(t: Element) { this.o.targets.add(t); }
      unobserve(t: Element) { this.o.targets.delete(t); }
      disconnect() { this.o.targets.clear(); }
    });
    const scrolled = vi.fn();
    const orig = Element.prototype.scrollIntoView;
    Element.prototype.scrollIntoView = function (this: Element) { scrolled(this.getAttribute("data-q-stack-key")); };
    try {
      setup(2000, "stacked");
      render(<LivePanel />);
      await waitFor(() => expect(sections()).toHaveLength(50));
      const groups = [...document.querySelectorAll<HTMLElement>("[data-q-stack-group]")];
      expect(groups).toHaveLength(40);
      // 50 collapsed sets: a caption and the line above it each.
      expect(groups[1].style.height).toBe("1250px");
      expect(groups[1].childElementCount).toBe(0);
      expect(groups[0].style.height).toBe("");
      const byGroup = () => all.findLast((o) => [...o.targets].some((t) => t.hasAttribute("data-q-stack-group")))!;
      const report = (seen: Record<number, boolean>, height = 1250) => act(() => byGroup().cb(Object.entries(seen).map(([g, isIntersecting]) => ({ target: groups[Number(g)], isIntersecting, boundingClientRect: { height } })) as never, null as never));
      expect(byGroup().targets.size).toBe(40);
      report({ 0: true, 1: true, 2: false });
      expect(sections()).toHaveLength(100);
      expect(sections().at(-1)!.dataset.qPaneKey).toBe("e1:99");
      // Panes that go are no longer watched, and a group that was higher than computed keeps that height as a box.
      const watched = () => all.reduce((n, o) => n + [...o.targets].filter((t) => t.hasAttribute("data-q-pane-key")).length, 0);
      expect(watched()).toBe(100);
      report({ 1: false, 20: true }, 1300);
      expect(groups[1].childElementCount).toBe(0);
      expect(groups[1].style.height).toBe("1300px");
      expect(watched()).toBe(100);
      // A set chosen far away (its chip, Alt+PageDown): drawn, open, and scrolled to.
      act(() => useTabs.getState().update("tab1", { resultIndex: 1777 }));
      await waitFor(() => expect(scrolled).toHaveBeenLastCalledWith("e1:1777"));
      const pane = sections().find((s) => s.dataset.qPaneKey === "e1:1777")!;
      expect(pane.hasAttribute("data-q-pane-selected")).toBe(true);
      expect(pane.querySelector("[aria-label='Collapse result set 1778']")).toBeTruthy();
      expect(sections()).toHaveLength(150);
      // The group that holds the focus stays when it is scrolled away.
      groups[20].querySelector<HTMLElement>("button")!.focus();
      report({ 0: false, 20: false, 21: true });
      expect(groups[0].childElementCount).toBe(0);
      expect(groups[20].childElementCount).toBe(50);
    } finally {
      Element.prototype.scrollIntoView = orig;
      vi.unstubAllGlobals();
    }
  });

  it("the caption's button collapses and expands a set by a real click (pointer then click), the selected one too, without selecting it", async () => {
    setup(3, "stacked");
    render(<LivePanel />);
    await waitFor(() => expect(screen.getAllByTestId("grid")).toHaveLength(3));
    const press = (name: string) => {
      const b = screen.getByRole("button", { name });
      fireEvent.pointerDown(b);
      fireEvent.click(b);
    };
    const isCollapsed = (i: number) => !!within(sections()[i]).queryByRole("button", { name: `Expand result set ${i + 1}` });
    // Another set: it collapses and the selection stays where it was.
    press("Collapse result set 2");
    expect(isCollapsed(1)).toBe(true);
    expect(sections()[0].hasAttribute("data-q-pane-selected")).toBe(true);
    // The selected set collapses too.
    press("Collapse result set 1");
    expect(isCollapsed(0)).toBe(true);
    press("Expand result set 2");
    expect(isCollapsed(1)).toBe(false);
    expect(sections()[0].hasAttribute("data-q-pane-selected")).toBe(true);
    // Selecting a collapsed set elsewhere (a chip, Alt+PageDown) opens it.
    act(() => useTabs.getState().update("tab1", { resultIndex: 1 }));
    act(() => useTabs.getState().update("tab1", { resultIndex: 0 }));
    await waitFor(() => expect(isCollapsed(0)).toBe(false));
  });

  it("staged edits keep the selected set open (its button says why); another set still collapses without the lock's toast", async () => {
    setup(2, "stacked", { edits: { 0: editInfo() } });
    render(<LivePanel />);
    await waitFor(() => expect(screen.getAllByTestId("grid")).toHaveLength(2));
    act(() => void stagingFor("e1", executionData.get("e1")!.resultSets[0], "mssql")!.addRow());
    await waitFor(() => expect(document.querySelector("[data-q-ledger-locked]")).toBeTruthy());
    const own = screen.getByRole("button", { name: "Collapse result set 1" });
    expect(own.hasAttribute("disabled")).toBe(true);
    expect(own.getAttribute("title")).toBe("Apply or discard the staged changes first");
    const other = screen.getByRole("button", { name: "Collapse result set 2" });
    fireEvent.pointerDown(other);
    fireEvent.click(other);
    expect(screen.getByRole("button", { name: "Expand result set 2" })).toBeTruthy();
    expect(toast).not.toHaveBeenCalled();
  });

  it("a pane's splitter resizes it by keyboard (a row per arrow, Home/End to the limits, Enter fits the rows)", async () => {
    setup(2, "stacked");
    render(<LivePanel />);
    await waitFor(() => expect(screen.getAllByTestId("grid")).toHaveLength(2));
    const sep = screen.getByRole("separator", { name: "Resize result set 1" });
    const body = sections()[0].querySelector<HTMLElement>("[data-q-pane-body]")!;
    const fit = Number(sep.getAttribute("aria-valuenow"));
    fireEvent.keyDown(sep, { key: "ArrowDown" });
    expect(parseInt(body.style.height)).toBeGreaterThan(fit);
    fireEvent.keyDown(sep, { key: "Home" });
    expect(sep.getAttribute("aria-valuenow")).toBe(sep.getAttribute("aria-valuemin"));
    fireEvent.keyDown(sep, { key: "Enter" });
    expect(Number(sep.getAttribute("aria-valuenow"))).toBe(fit);
  });

  it("staged changes in the selected set lock the others: they are dimmed and a click says why instead of switching", async () => {
    setup(2, "stacked", { edits: { 0: editInfo() } });
    render(<LivePanel />);
    await waitFor(() => expect(screen.getAllByTestId("grid")).toHaveLength(2));
    act(() => void stagingFor("e1", executionData.get("e1")!.resultSets[0], "mssql")!.addRow());
    await waitFor(() => expect(document.querySelector("[data-q-ledger-locked]")).toBeTruthy());
    fireEvent.pointerDown(sections()[1]);
    expect(useTabs.getState().tabs.tab1.resultIndex ?? 0).toBe(0);
    expect(toast).toHaveBeenCalledWith("info", "Apply or discard the staged changes to switch result sets");
    expect(sections()[1].querySelector(".cursor-not-allowed")).toBeTruthy();
    // Neither may "Show alone" of the other set take the staged one off the screen; of the set itself it may.
    expect(document.querySelector('[aria-label="Show result set 2 alone"]')!.getAttribute("title")).toBe("Apply or discard the staged changes to switch result sets");
    expect(document.querySelector('[aria-label="Show result set 1 alone"]')!.getAttribute("aria-disabled")).toBeNull();
    // The layout switch stays while editing; the staged change and edit mode come along to the other layout.
    fireEvent.click(within(switchGroup()!).getByRole("button", { name: /^Tabs/ }));
    await waitFor(() => expect(layoutAttr()).toBe("tabs"));
    expect(document.querySelector("[data-q-edit-counts]")!.textContent).toMatch(/^1 new/);
  });

  it("Ctrl+click on a chip compares two sets beside each other, as in Tabs; stopping returns to the stack", async () => {
    setup(2, "stacked");
    render(<LivePanel />);
    await waitFor(() => expect(screen.getAllByTestId("grid")).toHaveLength(2));
    fireEvent.click(document.querySelector("[data-q-chip=s1]")!, { ctrlKey: true });
    await waitFor(() => expect(document.querySelector("[data-q-compare-pane=other]")).toBeTruthy());
    expect(layoutAttr()).toBe("tabs");
    fireEvent.click(screen.getByRole("button", { name: "Stop comparing" }));
    await waitFor(() => expect(layoutAttr()).toBe("stacked"));
  });
});

describe("Side by side", () => {
  it("each column is its own card, numbered by its set; the selected card is marked and follows a click", async () => {
    setup(3, "side");
    render(<LivePanel />);
    await waitFor(() => expect(screen.getAllByTestId("grid")).toHaveLength(3));
    const badges = () => sections().map((s) => s.querySelector("[data-q-pane-badge]")?.textContent);
    expect(badges()).toEqual(["1", "2", "3"]);
    const marked = () => sections().map((s) => s.classList.contains("border-accent"));
    expect(marked()).toEqual([true, false, false]);
    fireEvent.pointerDown(sections()[2]);
    await waitFor(() => expect(marked()).toEqual([false, false, true]));
    expect(sections()[2].querySelector("[data-q-pane-badge]")?.className).toContain("bg-accent-solid");
  });

  it("shows up to three columns; a column's menu picks its set, swapping with the column that had it", async () => {
    setup(4, "side");
    render(<LivePanel />);
    await waitFor(() => expect(screen.getAllByTestId("grid")).toHaveLength(3));
    expect(sections().map((s) => s.dataset.qPaneKey)).toEqual(["e1:0", "e1:1", "e1:2"]);
    fireEvent.click(screen.getByRole("button", { name: /^Result set 1 · / }));
    fireEvent.click(screen.getByRole("menuitemradio", { name: /Result set 4/ }));
    expect(useTabs.getState().tabs.tab1).toMatchObject({ sideSets: [3, 1, 2], resultIndex: 3 });
    await waitFor(() => expect(sections().map((s) => s.dataset.qPaneKey)).toEqual(["e1:3", "e1:1", "e1:2"]));
    fireEvent.click(screen.getByRole("button", { name: /^Result set 2 · / }));
    fireEvent.click(screen.getByRole("menuitemradio", { name: /Result set 4/ }));
    expect(useTabs.getState().tabs.tab1.sideSets).toEqual([1, 3, 2]);
  });

  it("a set selected by a chip that no column shows takes the last column, and the columns are kept", async () => {
    setup(4, "side");
    render(<LivePanel />);
    await waitFor(() => expect(screen.getAllByTestId("grid")).toHaveLength(3));
    fireEvent.click(document.querySelector("[data-q-chip=s3]")!);
    await waitFor(() => expect(useTabs.getState().tabs.tab1.sideSets).toEqual([0, 1, 3]));
    fireEvent.pointerDown(sections()[0]);
    await waitFor(() => expect(handleGrid()?.dataset.set).toBe("0"));
    expect(sections().map((s) => s.dataset.qPaneKey)).toEqual(["e1:0", "e1:1", "e1:3"]);
  });

  it("Differences (two columns) tints the cells that differ and the footer counts them", async () => {
    setup(2, "side");
    render(<LivePanel />);
    await waitFor(() => expect(screen.getAllByTestId("grid")).toHaveLength(2));
    expect(grid.all.at(-1)!.tone).toBeUndefined();
    fireEvent.click(screen.getByRole("button", { name: /Differences/ }));
    await waitFor(() => expect(typeof grid.all.at(-1)!.tone).toBe("function"));
    expect(document.querySelector("[data-q-panel-footer]")?.textContent).toMatch(/No differences|differ/);
  });

  it("Differences counts a selected set with fewer rows than the other one's without reading past its own rows", async () => {
    // Regression (CI smoke 43603961716): the footer count ran to the longer set's rows and read the shorter, selected
    // set past its end ("Render error in Results … textPhysical").
    const longer = new ArrowResultSet(1);
    longer.append(ordersBatch());
    longer.append(ordersBatch());
    longer.finish(false);
    useExecutions.setState({ views: { e1: view("e1", { resultSetCount: 2 }) } });
    registerExecution("e1", ordersSet(0), longer);
    useTabs.setState({ tabs: { tab1: tab({ resultLayout: "side" }) } });
    render(<LivePanel />);
    await waitFor(() => expect(screen.getAllByTestId("grid")).toHaveLength(2));
    fireEvent.pointerDown(sections()[0]);
    await waitFor(() => expect(handleGrid()?.dataset.set).toBe("0"));
    fireEvent.click(screen.getByRole("button", { name: /Differences/ }));
    const extra = longer.visibleRows - ordersSet(0).visibleRows;
    await waitFor(() => expect(document.querySelector("[data-q-panel-footer]")?.textContent).toMatch(new RegExp(`${extra * longer.columns.length} cells differ`)));
  });

  it("a narrow panel shows Stacked instead, and the switch says why", async () => {
    setup(2, "side");
    render(<LivePanel width="narrow" />);
    await waitFor(() => expect(screen.getAllByTestId("grid")).toHaveLength(2));
    expect(layoutAttr()).toBe("stacked");
    const side = within(switchGroup()!).getByRole("button", { name: "Side by side" });
    expect(side.getAttribute("title")).toBe(SIDE_TOO_NARROW);
    expect(side.getAttribute("aria-pressed")).toBe("true");
  });
});

describe("pins, maximize and Export all", () => {
  it("a pinned set stays on screen after the next run, first and read-only; unpinning removes it", async () => {
    setup(2, "stacked");
    const { rerender } = render(<LivePanel />);
    await waitFor(() => expect(screen.getAllByTestId("grid")).toHaveLength(2));
    fireEvent.click(screen.getByRole("button", { name: /^Pin result set 2/ }));
    expect(useTabs.getState().tabs.tab1.pins).toEqual([{ executionId: "e1", resultIndex: 1 }]);
    // The next run of the tab.
    useExecutions.setState({ views: { ...useExecutions.getState().views, e2: view("e2", { resultSetCount: 2 }) } });
    registerExecution("e2", ...sets(2));
    act(() => useTabs.getState().update("tab1", { executions: ["e1", "e2"], activeExecutionId: "e2", resultIndex: 0 }));
    rerender(<LivePanel />);
    await waitFor(() => expect(sections().map((s) => s.dataset.qPaneKey)).toEqual(["e1:1", "e2:0", "e2:1"]));
    expect(sections()[0].textContent).toContain("Pinned · Run 1 · Result set 2");
    expect(sections()[0].textContent).toContain("read-only");
    // A pinned set of another run is never the selected one: clicking it changes nothing.
    fireEvent.pointerDown(sections()[0]);
    expect(useTabs.getState().tabs.tab1.resultIndex).toBe(0);
    expect(handleGrid()?.closest("[data-q-pane-key]")?.getAttribute("data-q-pane-key")).toBe("e2:0");
    fireEvent.click(within(sections()[0]).getByRole("button", { name: /^Unpin result set 2/ }));
    await waitFor(() => expect(sections()).toHaveLength(2));
  });

  it("in Tabs, Pin is in the chip menu but unavailable, with the reason", async () => {
    setup(2);
    render(<LivePanel />);
    await screen.findByTestId("grid");
    fireEvent.contextMenu(document.querySelector("[data-q-chip=s1]")!);
    const pin = screen.getByRole("menuitem", { name: /Pin/ });
    expect(pin.getAttribute("aria-disabled")).toBe("true");
  });

  it("a set shown alone (maximize) gets Back to Stacked; Esc returns to the stack", async () => {
    setup(3, "stacked");
    render(<LivePanel />);
    await waitFor(() => expect(screen.getAllByTestId("grid")).toHaveLength(3));
    fireEvent.click(within(sections()[1]).getByRole("button", { name: "Show result set 2 alone" }));
    await waitFor(() => expect(layoutAttr()).toBe("tabs"));
    expect(useTabs.getState().tabs.tab1).toMatchObject({ resultIndex: 1, resultMaximized: true });
    expect(screen.getAllByTestId("grid")).toHaveLength(1);
    expect(screen.getByRole("button", { name: /Back to Stacked/ })).toBeTruthy();
    // Esc in a field (the filter) belongs to the field.
    fireEvent.keyDown(screen.getByPlaceholderText(/Filter/), { key: "Escape" });
    expect(useTabs.getState().tabs.tab1.resultMaximized).toBe(true);
    fireEvent.keyDown(document.querySelector("[data-q-results]")!, { key: "Escape" });
    await waitFor(() => expect(layoutAttr()).toBe("stacked"));
  });

  it("a pinned set of an older run is exported without the shown run's unsaved changes; the shown set and all sets name them", async () => {
    setup(2, "stacked", { edits: { 0: editInfo() } });
    registerExecution("e0", ordersSet(0));
    useExecutions.setState((s) => ({ views: { ...s.views, e0: view("e0") } }));
    useTabs.getState().update("tab1", { executions: ["e0", "e1"], pins: [{ executionId: "e0", resultIndex: 0 }] });
    render(<LivePanel />);
    await waitFor(() => expect(screen.getAllByTestId("grid").length).toBeGreaterThan(1));
    act(() => void stagingFor("e1", executionData.get("e1")!.resultSets[0], "mssql")!.addRow());
    const [pinned, own] = screen.getAllByRole("button", { name: "Export result set 1" });
    toast.mockClear();
    vi.mocked(exportResultSet).mockResolvedValue(true as never);
    try {
      fireEvent.click(pinned);
      fireEvent.click(screen.getByRole("menuitem", { name: "CSV" }));
      await act(async () => {});
      expect(vi.mocked(exportResultSet).mock.lastCall![0]).toBe(executionData.get("e0")!.resultSets[0]);
      expect(toast).not.toHaveBeenCalled();
      fireEvent.click(own);
      fireEvent.click(screen.getByRole("menuitem", { name: "CSV" }));
      await waitFor(() => expect(toast).toHaveBeenCalledWith("warn", "1 unsaved change is not in the file."));
    } finally {
      vi.mocked(exportResultSet).mockResolvedValue(undefined as never);
    }
    fireEvent.click(screen.getByRole("button", { name: "Export" }));
    fireEvent.click(screen.getByRole("menuitem", { name: /^All 2 result sets/ }));
    expect(exportAll).toHaveBeenLastCalledWith(executionData.get("e1")!.resultSets, "xlsx", "orders", "1 unsaved change is not in the file.");
  });

  it("Export offers every result set in one file; one set offers no such entry", async () => {
    setup(3);
    render(<LivePanel />);
    await screen.findByTestId("grid");
    fireEvent.click(screen.getByRole("button", { name: /^Export/ }));
    fireEvent.click(screen.getByRole("menuitem", { name: "All 3 result sets: Excel (.xlsx), a sheet per result set" }));
    expect(exportAll).toHaveBeenCalledWith(executionData.get("e1")!.resultSets, "xlsx", "orders", undefined);
    cleanup();
    executionData.clear();
    setup(1);
    render(<LivePanel />);
    await screen.findByTestId("grid");
    fireEvent.click(screen.getByRole("button", { name: /^Export/ }));
    expect(screen.queryByRole("menuitem", { name: /All \d+ result sets/ })).toBeNull();
  });
});

describe("Export › Selected columns in a layout of several sets (2026-12-22)", () => {
  const selectColumns = (rs: ArrowResultSet, ...cols: number[]) => {
    gridView(rs, "primary").selection = { columns: cols.reduce((s, c) => s.add(c), CompactSelection.empty()), rows: CompactSelection.empty() };
  };
  const items = () => screen.getAllByRole("menuitem").map((m) => m.getAttribute("aria-label"));
  const close = () => fireEvent.keyDown(document.activeElement ?? document.body, { key: "Escape" });

  it("a pane's download button uses that pane's own selection, not the selected pane's; the tools' Export uses the selected set's", async () => {
    setup(2, "side");
    render(<LivePanel />);
    await waitFor(() => expect(screen.getAllByTestId("grid")).toHaveLength(2));
    const [first, second] = executionData.get("e1")!.resultSets;
    expect(useTabs.getState().tabs.tab1.resultIndex ?? 0).toBe(0);
    selectColumns(second, 2, 1);
    // Result set 2's own button (its pane is not the selected one, so its grid has no handle).
    fireEvent.click(screen.getByRole("button", { name: "Export result set 2" }));
    expect(items()).toEqual(["CSV", "Selected 2 columns: CSV"]);
    fireEvent.click(screen.getByRole("menuitem", { name: "Selected 2 columns: CSV" }));
    expect(exportResultSet).toHaveBeenCalledWith(second, "csv", "orders-result2", [1, 2]);
    // Result set 1 has nothing selected: neither its pane's button nor the tools' Export (it is the selected set) offers more.
    fireEvent.click(screen.getByRole("button", { name: "Export result set 1" }));
    expect(items()).toEqual(["CSV"]);
    close();
    fireEvent.click(screen.getByRole("button", { name: /^Export$/ }));
    expect(items()).not.toContain("Selected 2 columns: CSV");
    close();
    selectColumns(first, 0);
    fireEvent.click(screen.getByRole("button", { name: /^Export$/ }));
    expect(items()).toContain('Selected column "id": CSV');
  });

  it("a stacked pane whose grid is not on screen: its export button brings the grid back with the selection the entries name", async () => {
    setup(MAX_MOUNTED + 1, "stacked");
    render(<LivePanel />);
    await waitFor(() => expect(screen.getAllByTestId("grid")).toHaveLength(MAX_MOUNTED));
    const last = String(MAX_MOUNTED);
    const shown = () => screen.getAllByTestId("grid").map((g) => g.dataset.set);
    expect(shown()).not.toContain(last);
    selectColumns(executionData.get("e1")!.resultSets[MAX_MOUNTED], 2, 1);
    fireEvent.click(screen.getByRole("button", { name: `Export result set ${MAX_MOUNTED + 1}` }));
    expect(shown()).toContain(last);
    expect(items()).toEqual(["CSV", "Selected 2 columns: CSV"]);
  });

  // The panel is locked, so the pane is not selected and its grid stays away: no highlight on screen says which columns.
  it("a stacked pane whose grid stays off the screen offers no selected-columns entries", async () => {
    setup(MAX_MOUNTED + 1, "stacked", { edits: { 0: editInfo() } });
    render(<LivePanel />);
    await waitFor(() => expect(screen.getAllByTestId("grid")).toHaveLength(MAX_MOUNTED));
    act(() => void stagingFor("e1", executionData.get("e1")!.resultSets[0], "mssql")!.addRow());
    for (const s of executionData.get("e1")!.resultSets) selectColumns(s, 2, 1);
    fireEvent.click(screen.getByRole("button", { name: `Export result set ${MAX_MOUNTED + 1}` }));
    expect(items()).toEqual(["CSV"]);
    close();
    fireEvent.click(screen.getByRole("button", { name: "Export result set 2" }));
    expect(items()).toEqual(["CSV", "Selected 2 columns: CSV"]);
  });

  it("a pane shown as a chart offers no selected-columns entries", async () => {
    setup(2, "side");
    useTabs.setState({ tabs: { tab1: tab({ resultLayout: "side", charts: { 1: { view: "chart", spec: null } } }) } });
    render(<LivePanel />);
    await waitFor(() => expect(screen.getAllByTestId("chart").length).toBe(1));
    selectColumns(executionData.get("e1")!.resultSets[1], 0);
    fireEvent.click(screen.getByRole("button", { name: "Export result set 2" }));
    expect(items()).toEqual(["CSV"]);
  });
});

describe("every engine: the layouts never depend on the engine", () => {
  it.each(Object.keys(ENGINES) as Engine[])("%s: Stacked and Side by side lay out the sets; edit stays on the selected set", async (engine) => {
    useProfiles.setState({ profiles: [{ id: "p1", engine, environment: "dev" } as never] });
    setup(2, "stacked", { edits: { 0: editInfo() } });
    render(<LivePanel />);
    await waitFor(() => expect(screen.getAllByTestId("grid")).toHaveLength(2));
    expect(layoutAttr()).toBe("stacked");
    expect(handleGrid()?.dataset.set).toBe("0");
    act(() => useTabs.getState().update("tab1", { resultLayout: "side" }));
    await waitFor(() => expect(layoutAttr()).toBe("side"));
    expect(screen.getAllByTestId("grid")).toHaveLength(2);
  });
});

// Chips 100 px wide, 4 px apart, in a 300 px strip (ledgerLayout.ts): two chips are in view at a time.
describe("the ledger strip with many result sets (chips overflow S1)", () => {
  let lay: ReturnType<typeof stubLedgerLayout>;
  beforeEach(() => void (lay = stubLedgerLayout()));
  afterEach(() => lay.restore());
  const errAt = (engine: Engine): ServerMessage => ({ executionId: "e1", severity: "error", message: ENGINE_ERROR[engine], batchIndex: 0, ts: 1, editorLine: 6 }) as ServerMessage;
  /** Ten sets with an error after the fifth: s0…s4, e0, s5…s9. */
  const tenWithError = (engine: Engine = "mssql", layout: "tabs" | "stacked" = "tabs") =>
    setup(10, layout, { state: "failed", messages: [errAt(engine)], setAfter: Object.fromEntries(Array.from({ length: 10 }, (_, i) => [i, i < 5 ? 0 : 1])) });
  const selectedChip = () => document.querySelector<HTMLElement>("[data-q-chip][aria-selected=true]")?.dataset.qChip;

  it("Alt+PageDown / Alt+PageUp and F4 / Shift+F4 (keys and palette) keep the selected chip in view", async () => {
    tenWithError();
    render(<LivePanel />);
    await screen.findByTestId("grid");
    expect(lay.inView()).toEqual(["s0", "s1"]);
    for (let i = 0; i < 8; i++) act(() => stepOutput("tab1", 1));
    expect(selectedChip()).toBe("s7");
    expect(lay.inView()).toContain("s7");
    act(() => stepError("tab1", -1));
    expect(selectedChip()).toBe("e0");
    expect(lay.inView()).toContain("e0");
    for (let i = 0; i < 5; i++) act(() => stepOutput("tab1", -1));
    expect(selectedChip()).toBe("s0");
    expect(lay.scroller().scrollLeft).toBe(0);
  });

  it("another kept run with the same sets starts its strip at the start, the selected chip in view", async () => {
    setup(10);
    useExecutions.setState({ views: { ...useExecutions.getState().views, e2: view("e2", { resultSetCount: 10 }) } });
    registerExecution("e2", ...sets(10));
    act(() => useTabs.getState().update("tab1", { executions: ["e1", "e2"], activeExecutionId: "e2" }));
    render(<LivePanel />);
    await screen.findByTestId("grid");
    lay.scrollTo(736);
    expect(lay.inView()).not.toContain("s0");
    act(() => useTabs.getState().update("tab1", { activeExecutionId: "e1", resultIndex: 0 }));
    await waitFor(() => expect(lay.scroller().scrollLeft).toBe(0));
    expect(lay.inView()).toContain("s0");
  });

  it("a click on a Stacked pane selects its set and brings its chip into view", async () => {
    tenWithError("mssql", "stacked");
    render(<LivePanel />);
    await waitFor(() => expect(sections().length).toBeGreaterThan(8));
    fireEvent.pointerDown(sections().find((s) => s.dataset.qPaneKey === "e1:8")!);
    expect(useTabs.getState().tabs.tab1.resultIndex).toBe(8);
    await waitFor(() => expect(lay.inView()).toContain("s8"));
  });

  it.each(Object.keys(ENGINES) as Engine[])("%s: F4 shows the error chip of a run of ten sets, wherever the strip was", async (engine) => {
    useProfiles.setState({ profiles: [{ id: "p1", engine, environment: "dev" } as never] });
    tenWithError(engine);
    render(<LivePanel />);
    await screen.findByTestId("grid");
    expect(lay.inView()).not.toContain("e0");
    act(() => stepError("tab1", 1));
    expect(selectedChip()).toBe("e0");
    expect(lay.inView()).toContain("e0");
  });
});

describe("the chip list's Show all, stacked (chips overflow S2, D3)", () => {
  const listButton = () => document.querySelector<HTMLElement>("[data-q-ledger-list]");
  it("a run of 10 sets in Tabs offers it last, past a separator, and it switches the tab to Stacked", async () => {
    setup(10);
    render(<LivePanel />);
    await screen.findByTestId("grid");
    fireEvent.click(listButton()!);
    expect(screen.getAllByRole("menuitemradio")).toHaveLength(10);
    const menu = screen.getByRole("menu");
    expect([...menu.children].at(-2)?.getAttribute("role")).toBe("separator");
    fireEvent.click(within(menu).getByRole("menuitem", { name: "Show all, stacked, one under another" }));
    expect(useTabs.getState().tabs.tab1.resultLayout).toBe("stacked");
    await waitFor(() => expect(layoutAttr()).toBe("stacked"));
  });

  it("not offered in Stacked or Side by side, nor with one set (no list at all), nor in the narrow fold of one set", async () => {
    setup(10, "stacked");
    const { unmount } = render(<LivePanel />);
    await waitFor(() => expect(screen.getAllByTestId("grid").length).toBeGreaterThan(1));
    fireEvent.click(listButton()!);
    expect(screen.getAllByRole("menuitemradio")).toHaveLength(10);
    expect(screen.queryByRole("menuitem", { name: /Show all, stacked/ })).toBeNull();
    unmount();
    executionData.clear();
    setup(1);
    const one = render(<LivePanel />);
    await screen.findByTestId("grid");
    expect(listButton()).toBeNull();
    one.unmount();
    render(<LivePanel width="narrow" />);
    await screen.findByTestId("grid");
    fireEvent.click(screen.getByRole("button", { name: /1 in all/ }));
    expect(screen.queryByRole("menuitem", { name: /Show all, stacked/ })).toBeNull();
  });

  it("narrow: the fold's list offers it too with two sets in Tabs", async () => {
    setup(2);
    render(<LivePanel width="narrow" />);
    await screen.findByTestId("grid");
    fireEvent.click(screen.getByRole("button", { name: /2 in all/ }));
    expect(screen.getByRole("menuitem", { name: /Show all, stacked/ })).toBeTruthy();
  });
});

describe("the wide row's split with many result sets (chips overflow S3)", () => {
  // A 1,400 px panel row with 700 px of tools: two sets fit beside them, ten (1,036 px of chips) do not.
  let lay: ReturnType<typeof stubLedgerLayout>;
  beforeEach(() => void (lay = stubLedgerLayout({ row: 1400, tools: 700 })));
  afterEach(() => lay.restore());
  const rows = () => [...document.querySelectorAll("[data-q-panel-row]")].map((r) => r.getAttribute("data-q-panel-row"));

  it("a run of 10 sets in a wide panel gives the chips a row of their own, above the tools; 2 sets share one row", async () => {
    setup(10);
    const { unmount } = render(<LivePanel />);
    await screen.findByTestId("grid");
    expect(rows()).toEqual(["ledger", "tools"]);
    const tools = document.querySelector<HTMLElement>("[data-q-panel-row=tools]")!;
    expect(tools.getAttribute("aria-label")).toBe("Result tools");
    expect(within(tools).getByRole("group", { name: "Lay out the result sets" })).toBeTruthy();
    expect(within(tools).getByRole("button", { name: "Export" })).toBeTruthy();
    expect(document.querySelectorAll("[data-q-panel-row=ledger] [data-q-chip]")).toHaveLength(10);
    unmount();
    executionData.clear();
    setup(2);
    render(<LivePanel />);
    await screen.findByTestId("grid");
    expect(rows()).toEqual(["both"]);
  });
});

describe("the error pin with many result sets (chips overflow S2)", () => {
  let lay: ReturnType<typeof stubLedgerLayout>;
  beforeEach(() => void (lay = stubLedgerLayout()));
  afterEach(() => lay.restore());

  it.each(Object.keys(ENGINES) as Engine[])("%s: an error chip out of view is pinned beside the list, and the pin shows it", async (engine) => {
    useProfiles.setState({ profiles: [{ id: "p1", engine, environment: "dev" } as never] });
    const e = { executionId: "e1", severity: "error", message: ENGINE_ERROR[engine], batchIndex: 0, ts: 1, editorLine: 6 } as ServerMessage;
    setup(10, "tabs", { state: "failed", messages: [e], setAfter: Object.fromEntries(Array.from({ length: 10 }, (_, i) => [i, i < 5 ? 0 : 1])) });
    render(<LivePanel />);
    await screen.findByTestId("grid");
    const pin = document.querySelector<HTMLElement>("[data-q-ledger-err]")!;
    expect(pin.getAttribute("aria-label")).toBe(`1 error out of view: show Error 1, line 6: ${ENGINE_ERROR[engine]}`);
    expect(document.querySelector("[data-q-ledger-list]")?.getAttribute("aria-label")).toBe("9 of 11 result sets and errors out of view");
    fireEvent.click(pin);
    expect(useTabs.getState().tabs.tab1.ledgerError).toBe(0);
    await waitFor(() => expect(document.querySelector("[data-q-error-card]")).toBeTruthy());
    expect(lay.inView()).toContain("e0");
    lay.scrollTo(lay.scroller().scrollLeft);
    expect(document.querySelector("[data-q-ledger-err]")).toBeNull();
  });

  it("the compared chip out of view: the list says so and marks it", async () => {
    setup(10);
    act(() => useTabs.getState().update("tab1", { compare: { executionId: "e1", resultIndex: 8 } }));
    render(<LivePanel />);
    await waitFor(() => expect(document.querySelector("[data-q-ledger-list]")).toBeTruthy());
    const list = document.querySelector<HTMLElement>("[data-q-ledger-list]")!;
    expect(list.getAttribute("aria-label")).toBe("8 of 10 result sets and errors out of view, the compared one among them");
    fireEvent.click(list);
    expect(screen.getByRole("menuitemradio", { name: /^9 · .*, compared$/ })).toBeTruthy();
    // The comparison keeps the panel in Tabs: Show all, stacked would seem to do nothing, so it is not offered.
    expect(screen.queryByRole("menuitem", { name: /Show all, stacked/ })).toBeNull();
  });
});
