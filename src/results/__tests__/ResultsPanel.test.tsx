// @vitest-environment jsdom
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from "vitest";
import { act, cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";

const { grid, chart, exportResultSet, actions, edit, toast, reveal } = vi.hoisted(() => ({
  grid: { props: null as Record<string, unknown> | null, all: [] as Record<string, unknown>[], copy: vi.fn((_h: unknown): string | null => "a\tb"), selected: vi.fn(() => [{ kind: "existing", row: 1 }]), goTo: vi.fn(), focus: vi.fn(), startEdit: vi.fn((_cover: number) => true), setNull: vi.fn(), reveal: vi.fn(), note: vi.fn((): string | undefined => undefined) },
  chart: { props: null as Record<string, unknown> | null },
  // True: the file was saved (exportResultSet says so; a cancelled save dialog gives false and no row-limit warning).
  exportResultSet: vi.fn(async (..._a: unknown[]) => true),
  actions: { fetchAllRows: vi.fn(), runQuery: vi.fn(), setBottomTab: vi.fn(), showRun: vi.fn() },
  edit: { applyChanges: vi.fn(async (..._a: unknown[]) => true), reviewChanges: vi.fn(async (..._a: unknown[]) => true), scheduleTokens: vi.fn() },
  toast: vi.fn(),
  reveal: vi.fn(),
}));

vi.mock("../ResultGrid", async (orig) => {
  const actual = await orig<typeof import("../ResultGrid")>();
  return {
    ...actual,
    ResultGrid: (props: { handleRef?: { current: unknown } }) => {
      grid.all.push(props as never);
      if (props.handleRef) {
        grid.props = props as never;
        props.handleRef.current = { copySelection: grid.copy, selectedRefs: grid.selected, goToColumn: grid.goTo, focus: grid.focus, startEdit: grid.startEdit, setNull: grid.setNull, revealRow: grid.reveal, copyNote: grid.note };
      }
      return <div data-testid="grid" />;
    },
  };
});
vi.mock("../viewers/CellViewerPanel", () => ({
  CellViewerPanel: (props: { row: number; col: number; engine: string; onClose: () => void }) => (
    <aside data-testid="viewer" data-engine={props.engine}>
      row {props.row} col {props.col}
      <button onClick={props.onClose}>close viewer</button>
    </aside>
  ),
}));
vi.mock("../../charts/ChartView", () => ({
  ChartView: (props: Record<string, unknown>) => {
    chart.props = props;
    return <div data-testid="chart" />;
  },
}));
vi.mock("../export", () => ({
  exportFormats: [{ format: "xlsx", label: "Excel (.xlsx)" }, { format: "csv", label: "CSV" }, { format: "tsv", label: "TSV" }, { format: "json", label: "JSON" }],
  exportResultSet,
}));
vi.mock("../../app/actions", () => actions);
vi.mock("../reveal", () => ({ revealEditorLine: reveal }));
vi.mock("../gridEdit", async (orig) => ({ ...(await orig<typeof import("../gridEdit")>()), ...edit }));
vi.mock("../../store/ui", async (orig) => ({ ...(await orig<typeof import("../../store/ui")>()), toast }));

import type { ServerMessage } from "../../ipc/contract";
import { useExecutions } from "../../store/executions";
import { useProfiles } from "../../store/profiles";
import { useSettings } from "../../store/settings";
import { useTabs } from "../../store/tabs";
import { useUi } from "../../store/ui";
import { executionData } from "../model";
import { Empty, ResultsPanel } from "../ResultsPanel";
import { stagings } from "../staging";
import { stagingFor } from "../gridEdit";
import { editInfo, makeBatch, ordersSet, registerExecution, view } from "./fixtures";
import { openRowPopups } from "../../app/__tests__/rowPopups";
import { Binary, Bool, Int32, Utf8 } from "apache-arrow";
import { TabVisibleContext } from "../../app/tabVisibility";
import { Profiler } from "react";
import { PanelWidthContext } from "../../app/panelKit";
import { resetAnnouncer, useAnnounce } from "../../store/announce";
import { openGoToColumn, type VisibleColumnsStore } from "../goToColumn";
import { CompactSelection } from "@glideapps/glide-data-grid";
import { gridView } from "../ResultGrid";
import type { ArrowResultSet } from "../model";

// ResultsPanel lazy-loads ResultGrid; the mock pulls in the real module (Glide), which under full-suite load can take
// longer than findByTestId's 1s default on the first render. Warm the module cache once so each lazy() resolves at once.
beforeAll(async () => {
  await import("../ResultGrid");
});

const tab = (over = {}) => ({ id: "tab1", title: "orders.sql", profileId: "p1", sessionId: "sess1", activeExecutionId: "e1", executions: ["e1"], ...over }) as never;
/** The panel as the app renders it: re-rendered with the tab from the store. */
function LivePanel() {
  const t = useTabs((s) => s.tabs.tab1);
  return <ResultsPanel tab={t} />;
}
const err = (message: string, over: Partial<ServerMessage> = {}) => ({ executionId: "e1", severity: "error", message, batchIndex: 0, ts: 1, ...over }) as ServerMessage;
const info = (message: string) => ({ executionId: "e1", severity: "info", message, batchIndex: 0, ts: 1 }) as ServerMessage;
const menuItem = (name: string | RegExp) => screen.getByRole("menuitem", { name });

beforeEach(() => {
  stagings.clear();
  useUi.setState({ dialogs: [] });
  executionData.clear();
  useExecutions.setState({ views: {} });
  useProfiles.setState({ profiles: [{ id: "p1", engine: "mssql", environment: "dev" } as never] });
  useTabs.setState({ tabs: { tab1: tab() } });
  Object.assign(navigator, { clipboard: { writeText: vi.fn(async () => {}) } });
  vi.clearAllMocks();
  grid.all = [];
  grid.copy.mockReturnValue("a\tb");
});
afterEach(cleanup);

describe("Empty", () => {
  it("Empty renders its text", () => {
    render(<Empty text="nothing" />);
    expect(screen.getByText("nothing")).toBeTruthy();
  });
});

describe("ResultsPanel: runs without result sets show their summary in place (the view never switches)", () => {
  it("prompts to run a query when there is no execution", () => {
    render(<ResultsPanel tab={tab({ activeExecutionId: undefined })} />);
    expect(screen.getByText(/Run a query/)).toBeTruthy();
  });

  // Performance stress 2026-11-30 P3: the result budget released a hidden tab's shown run; the tab says so, not "no rows".
  it("a run whose rows the result budget released says so where the grid was", () => {
    useExecutions.setState({ views: { e1: view("e1", { state: "done", resultSetCount: 1, released: true }) } });
    render(<ResultsPanel tab={tab()} />);
    expect(screen.getByText(/These rows were cleared to save memory while the tab was in the background \(open results passed 512 MB\)\. Run the query again \(F5\)/)).toBeTruthy();
  });

  it.each([
    ["queued", {}, /Queued/],
    ["running", {}, /Executing/],
    ["streaming", {}, /Executing/],
    ["done", { affectedRows: 5000 }, /5,000 rows affected/],
    ["done", {}, /^The statement returned no result set\.$/],
    ["cancelled", {}, /Cancelled before any result set/],
  ])("state %s", (state, extra, re) => {
    useExecutions.setState({ views: { e1: view("e1", { state: state as never, ...extra }) } });
    registerExecution("e1");
    render(<ResultsPanel tab={tab()} />);
    expect(screen.getByText(re)).toBeTruthy();
  });

  it("PRINT output and row counts show in the summary, with a way to Messages", () => {
    useExecutions.setState({ views: { e1: view("e1", { messages: [info("(3 rows affected)"), info("done printing")] }) } });
    registerExecution("e1");
    render(<ResultsPanel tab={tab()} />);
    expect(screen.getByText("done printing")).toBeTruthy();
    fireEvent.click(screen.getByText("Show in Messages"));
    expect(actions.setBottomTab).toHaveBeenCalledWith("tab1", "messages");
    expect(screen.getByText("No result sets")).toBeTruthy();
  });

  it("a run that failed before any result set shows its error card: details, go to line, copy", async () => {
    useExecutions.setState({ views: { e1: view("e1", { state: "failed", messages: [err("Invalid column name 'IssuedOn'.", { number: 207, class: 16, state: 1, line: 3, editorLine: 3 })] }) } });
    registerExecution("e1");
    render(<ResultsPanel tab={tab()} />);
    const card = document.querySelector("[data-q-error-card]") as HTMLElement;
    expect(within(card).getByText("Error at line 3")).toBeTruthy();
    expect(within(card).getByText("Msg 207, Level 16, State 1, Line 3")).toBeTruthy();
    fireEvent.click(within(card).getByText("Go to line 3"));
    expect(reveal).toHaveBeenCalledWith("tab1", 3);
    fireEvent.click(within(card).getByText("Copy error"));
    await waitFor(() => expect(navigator.clipboard.writeText).toHaveBeenCalledWith("Invalid column name 'IssuedOn'."));
  });
});

describe("ResultsPanel with data", () => {
  function setup(sets = [ordersSet()], viewOver = {}) {
    useExecutions.setState({ views: { e1: view("e1", viewOver) } });
    registerExecution("e1", ...sets);
  }
  function second(truncated = true) {
    const rs = new (ordersSet(1).constructor as typeof import("../model").ArrowResultSet)(1);
    rs.append(makeBatch([{ name: "x", type: new Int32(), values: [1] }]));
    rs.finish(truncated);
    return rs;
  }

  it("one 28 px row holds the ledger and the tools; the footer names the shown set, the Arrow details are a tooltip", async () => {
    setup();
    const { container } = render(<ResultsPanel tab={tab()} />);
    await screen.findByTestId("grid");
    const row = container.querySelector("[data-q-panel-row]") as HTMLElement;
    expect(row.className.split(/\s+/)).toContain("h-[28px]");
    expect(row.className).not.toMatch(/\bflex-wrap\b/); // never wraps; overflow goes into menus
    expect(screen.getByRole("tab", { name: "Result set 1, 3 rows" })).toBeTruthy();
    // "3 columns" is the Go to column readout until the grid reports what it shows.
    const foot = screen.getByTitle("Arrow stream · 1 batch · 3 columns");
    expect(foot.textContent).toBe("Result set 1 · 3 rows · 3 columns");
    expect(within(foot).getByRole("button", { name: "3 columns" })).toBeTruthy();
    expect(screen.getByPlaceholderText("Filter 3 rows…")).toBeTruthy();
    // Copy is one split button; Export is a menu. No "Compare with…" button (owner, 2026-11-14): compare starts from a
    // chip (Ctrl+click or its menu).
    expect(screen.getByRole("button", { name: "Copy" })).toBeTruthy();
    expect(screen.getByRole("button", { name: "Copy as" })).toBeTruthy();
    expect(screen.getByRole("button", { name: "Export" })).toBeTruthy();
    expect(screen.queryByRole("button", { name: "Compare with…" })).toBeNull();
    expect(container.querySelector(".text-faint")).toBeNull();
  });

  it("streaming: the chip and the footer say so", async () => {
    setup([ordersSet(0, false)], { state: "streaming" });
    render(<ResultsPanel tab={tab()} />);
    await screen.findByTestId("grid");
    expect(document.querySelector("[data-q-panel-footer]")!.textContent).toMatch(/3 rows · 3 columns · streaming…/);
    expect(screen.getByRole("tab", { name: "Result set 1, 3 rows, still loading" })).toBeTruthy();
  });

  it("the ledger lists result sets and errors in the order they happened, and switches between them", async () => {
    setup([ordersSet(0), second()], { messages: [info("a"), err("Invalid object name 'dbo.Invoce'.", { editorLine: 12, number: 208, class: 16 })], setAfter: { 0: 0, 1: 1 } });
    render(<LivePanel />);
    await screen.findByTestId("grid");
    const chips = within(screen.getByRole("tablist", { name: "Result sets and errors" })).getAllByRole("tab");
    expect(chips.map((c) => c.getAttribute("aria-label"))).toEqual([
      "Result set 1, 3 rows",
      "Result set 2, 1 row, row limit reached",
      "Error 1, line 12: Invalid object name 'dbo.Invoce'.",
    ]);
    fireEvent.click(chips[1]);
    await waitFor(() => expect((grid.props as { rs: { index: number } }).rs.index).toBe(1));
    expect(useTabs.getState().tabs.tab1.resultIndex).toBe(1);
    // ←/→ move along the ledger and select.
    fireEvent.keyDown(screen.getByRole("tab", { name: /Result set 2/ }), { key: "ArrowRight" });
    expect(useTabs.getState().tabs.tab1.ledgerError).toBe(0);
    await waitFor(() => expect(document.querySelector("[data-q-error-card]")?.textContent).toContain("Error at line 12"));
    expect(screen.queryByTestId("grid")).toBeNull();
  });

  it("choosing an error beside one result set keeps the tools' row, so what is below does not jump; an error alone has none", async () => {
    setup([ordersSet(0)], { messages: [err("Invalid object name 'dbo.Invoce'.", { editorLine: 12, number: 208, class: 16 })], setAfter: { 0: 0 } });
    render(<PanelWidthContext.Provider value="mid"><LivePanel /></PanelWidthContext.Provider>);
    await screen.findByTestId("grid");
    const rows = () => [...document.querySelectorAll("[data-q-panel-row]")].map((r) => r.getAttribute("data-q-panel-row"));
    expect(rows()).toEqual(["ledger", "tools"]);
    fireEvent.click(screen.getByRole("tab", { name: /^Error 1/ }));
    await waitFor(() => expect(document.querySelector("[data-q-error-card]")).toBeTruthy());
    expect(rows()).toEqual(["ledger", "tools"]);
    expect(screen.queryByRole("toolbar", { name: "Result tools" })).toBeNull();
    cleanup();
    setup([], { state: "failed", messages: [err("Invalid object name 'dbo.Invoce'.", { editorLine: 12, number: 208, class: 16 })] });
    render(<PanelWidthContext.Provider value="mid"><LivePanel /></PanelWidthContext.Provider>);
    await waitFor(() => expect(document.querySelector("[data-q-error-card]")).toBeTruthy());
    expect(rows()).toHaveLength(1);
  });

  it("an error after result sets: the sets stay, a notice line appears once the run has ended, and it can be dismissed", async () => {
    setup([ordersSet(0)], { state: "failed", messages: [err("Invalid object name 'dbo.Invoce'.", { editorLine: 12, number: 208, class: 16 })], setAfter: { 0: 0 } });
    render(<LivePanel />);
    await screen.findByTestId("grid");
    const notice = document.querySelector("[data-q-notice='error']") as HTMLElement;
    expect(within(notice).getByText("Error at line 12")).toBeTruthy();
    expect(within(notice).getByText("Msg 208, Level 16 · Invalid object name 'dbo.Invoce'.")).toBeTruthy();
    fireEvent.click(within(notice).getByText("Go to line 12"));
    expect(reveal).toHaveBeenCalledWith("tab1", 12);
    fireEvent.click(within(notice).getByText("Show in Messages"));
    expect(actions.setBottomTab).toHaveBeenCalledWith("tab1", "messages");
    fireEvent.click(screen.getByRole("button", { name: "Dismiss notice" }));
    expect(useTabs.getState().tabs.tab1.noticeDismissed).toBe("e1");
    await waitFor(() => expect(document.querySelector("[data-q-notice]")).toBeNull());
  });

  it("several notices share the one line: the most important first, \"1 of 2\" steps to the next", async () => {
    const cut = ordersSet(0, false);
    cut.finish(true);
    setup([cut], { messages: [err("boom", { editorLine: 4 })], setAfter: { 0: 0 } });
    render(<ResultsPanel tab={tab()} />);
    await screen.findByTestId("grid");
    expect(document.querySelector("[data-q-notice]")?.getAttribute("data-q-notice")).toBe("error");
    fireEvent.click(screen.getByText("1 of 2"));
    expect(document.querySelector("[data-q-notice]")?.getAttribute("data-q-notice")).toBe("limit");
    expect(screen.getByText("2 of 2")).toBeTruthy();
  });

  it("no notice while the run is still going (it would move the grid mid-stream)", async () => {
    setup([ordersSet(0, false)], { state: "streaming", messages: [err("boom")], setAfter: { 0: 0 } });
    render(<ResultsPanel tab={tab()} />);
    await screen.findByTestId("grid");
    expect(document.querySelector("[data-q-notice]")).toBeNull();
  });

  it("the row-limit notice fetches all rows; copy and export of a cut-off set warn that they hold the fetched rows only", async () => {
    const rs = ordersSet(0, false);
    rs.finish(true);
    setup([rs]);
    render(<ResultsPanel tab={tab()} />);
    await screen.findByTestId("grid");
    expect(screen.getByText(/row limit reached/)).toBeTruthy();
    fireEvent.click(screen.getByText("Fetch all rows"));
    // One run only: the tab keeps no override, so the next F5 has the row limit the toolbar shows (two-row top bar S1).
    expect(useTabs.getState().tabs.tab1).not.toHaveProperty("maxRows");
    // The cut-off run itself (its own text, kept with its data), never whatever the editor holds now.
    expect(actions.fetchAllRows).toHaveBeenCalledWith("tab1", "e1");
    expect(actions.runQuery).not.toHaveBeenCalled();
    fireEvent.click(screen.getByRole("button", { name: "Copy" }));
    await waitFor(() => expect(toast).toHaveBeenCalledWith("warn", expect.stringContaining("the copy holds the fetched rows only")));
    fireEvent.click(screen.getByRole("button", { name: "Export" }));
    fireEvent.click(menuItem("CSV"));
    await waitFor(() => expect(toast).toHaveBeenCalledWith("warn", expect.stringContaining("Exported the first 3 rows")));
  });

  it.each([["cassandra", "Runs the query again and reads every page."], ["mssql", ""], ["pg", ""]])("Fetch all rows on %s says what it does: %j", async (engine, title) => {
    useProfiles.setState({ profiles: [{ id: "p1", engine, environment: "dev" } as never] });
    const rs = ordersSet(0, false);
    rs.finish(true);
    setup([rs]);
    render(<ResultsPanel tab={tab()} />);
    await screen.findByTestId("grid");
    expect(screen.getByText("Fetch all rows").title).toBe(title);
  });

  it("Fetch all rows speaks of the run's engine, not of the one the tab moved to", async () => {
    useProfiles.setState({ profiles: [{ id: "p1", engine: "cassandra", environment: "dev" } as never] });
    const rs = ordersSet(0, false);
    rs.finish(true);
    setup([rs]);
    useExecutions.setState({ views: { e1: view("e1", { ...useExecutions.getState().views.e1, engine: "pg" }) } });
    render(<ResultsPanel tab={tab()} />);
    await screen.findByTestId("grid");
    expect(screen.getByText("Fetch all rows").title).toBe("");
  });

  it("a chip shows the change in rows since the previous run of the same SQL", async () => {
    useExecutions.setState({ views: { e0: view("e0", { sql: "select * from orders" }), e1: view("e1", { sql: "select * from orders" }) } });
    const before = new (ordersSet().constructor as typeof import("../model").ArrowResultSet)(0);
    before.append(makeBatch([{ name: "id", type: new Int32(), values: [1] }]));
    before.finish(false);
    registerExecution("e0", before);
    registerExecution("e1", ordersSet());
    render(<ResultsPanel tab={tab({ executions: ["e0", "e1"] })} />);
    await screen.findByTestId("grid");
    expect(screen.getByRole("tab", { name: "Result set 1, 3 rows, +2 since the previous run" }).textContent).toContain("+2");
  });

  it("an older run is read-only, says so in the notice line, and offers the latest", async () => {
    setup([ordersSet()], { edits: { 0: editInfo() } });
    useExecutions.setState({ views: { ...useExecutions.getState().views, e2: view("e2") } });
    render(<ResultsPanel tab={tab({ executions: ["e1", "e2"] })} />);
    await screen.findByTestId("grid");
    expect(screen.getByRole("button", { name: "Read-only" }).getAttribute("title")).toBe("Read-only: this is an older run — edit the latest result");
    const notice = document.querySelector("[data-q-notice='older']") as HTMLElement;
    expect(notice.textContent).toContain("Run 1 of 2");
    fireEvent.click(within(notice).getByText("Back to latest"));
    expect(actions.showRun).toHaveBeenCalledWith("tab1", "e2");
  });

  it("compare: Ctrl+click a second chip shows it beside the shown one, marks differing cells and counts them", async () => {
    setup([ordersSet(0), second(false)]);
    render(<LivePanel />);
    await screen.findByTestId("grid");
    fireEvent.click(screen.getByRole("tab", { name: /Result set 2/ }), { ctrlKey: true });
    expect(useTabs.getState().tabs.tab1.compare).toEqual({ executionId: "e1", resultIndex: 1 });
    await waitFor(() => expect(screen.getAllByTestId("grid")).toHaveLength(2));
    expect(screen.getByText(/This run · result set 2 · 1 row · read-only/)).toBeTruthy();
    expect(screen.getByText(/cells differ · rows compared by position/)).toBeTruthy();
    const tone = (grid.props as { tone: (r: number, c: number) => string | null }).tone;
    expect(tone(2, 0)).toBe("changed"); // the other side has one row only
    expect(screen.getByRole("tab", { name: /Result set 2, 1 row, compared/ })).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "Stop comparing" }));
    expect(useTabs.getState().tabs.tab1.compare).toBeUndefined();
  });

  // The grid that Edit gives the focus to must be the one that stays: it was mounted again without its caption.
  it("Edit during a comparison keeps the shown grid mounted, and so does the comparison coming back", async () => {
    setup([ordersSet(0), second(false)], { edits: { 0: editInfo() } });
    render(<LivePanel />);
    const own = await screen.findByTestId("grid");
    fireEvent.click(screen.getByRole("tab", { name: /Result set 2/ }), { ctrlKey: true });
    await waitFor(() => expect(screen.getAllByTestId("grid")).toHaveLength(2));
    expect(screen.getAllByTestId("grid")[0]).toBe(own);
    fireEvent.click(screen.getByRole("button", { name: "Edit" }));
    await waitFor(() => expect(screen.getAllByTestId("grid")).toEqual([own]));
    expect(document.querySelector("[data-q-edit-bar]")).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "Cancel" }));
    await waitFor(() => expect(screen.getAllByTestId("grid")).toHaveLength(2));
    expect(screen.getAllByTestId("grid")[0]).toBe(own);
  });

  // Regression: both were compared by the text the grid draws, 64 bytes, so a change behind them was not marked.
  it("compare tells binary values apart by all their bytes", async () => {
    const images = (index: number, last: number, cut = false) => {
      const set = new (ordersSet(index).constructor as typeof import("../model").ArrowResultSet)(index);
      const same = new Uint8Array(100).fill(1);
      const other = Uint8Array.from({ length: 100 }, (_, i) => (i === 99 ? last : 1));
      set.append(makeBatch([
        { name: "img", type: new Binary(), values: [other, same, null, null, same] },
        { name: "img__truncated", type: new Bool(), values: [false, false, false, false, cut], meta: { "q:hidden": "flag", "q:of": "img" } },
      ]));
      set.finish(false);
      return set;
    };
    setup([images(0, 1), images(1, 2, true)]);
    render(<LivePanel />);
    await screen.findByTestId("grid");
    fireEvent.click(screen.getByRole("tab", { name: /Result set 2/ }), { ctrlKey: true });
    await waitFor(() => expect(screen.getAllByTestId("grid")).toHaveLength(2));
    const tone = (grid.props as { tone: (r: number, c: number) => string | null }).tone;
    expect([0, 1, 2, 3, 4].map((r) => tone(r, 0))).toEqual(["changed", null, null, null, "changed"]);
    expect(screen.getByText(/2 cells differ ·/)).toBeTruthy();
  });

  it("compare counts fewer rows when their binary values are long, and says how many", async () => {
    const images = (index: number) => {
      const set = new (ordersSet(index).constructor as typeof import("../model").ArrowResultSet)(index);
      set.append(makeBatch([{ name: "img", type: new Binary(), values: Array.from({ length: 5 }, () => new Uint8Array(100)) }]));
      set.finish(false);
      vi.spyOn(set, "binaryLengthPhysical").mockReturnValue(6 * 1024 * 1024);
      return set;
    };
    setup([images(0), images(1)]);
    render(<LivePanel />);
    await screen.findByTestId("grid");
    fireEvent.click(screen.getByRole("tab", { name: /Result set 2/ }), { ctrlKey: true });
    await waitFor(() => expect(screen.getByText(/No differences in the first 3 rows/)).toBeTruthy());
  });

  it("compare starts from a chip's menu (Shift+F10)", async () => {
    useExecutions.setState({ views: { e0: view("e0"), e1: view("e1") } });
    registerExecution("e0", ordersSet(0));
    registerExecution("e1", ordersSet(0), second(false));
    render(<LivePanel />);
    useTabs.setState({ tabs: { tab1: tab({ executions: ["e0", "e1"] }) } });
    await screen.findByTestId("grid");
    fireEvent.keyDown(screen.getByRole("tab", { name: /Result set 2/ }), { key: "F10", shiftKey: true });
    fireEvent.click(menuItem(/Compare with the shown result set/));
    expect(useTabs.getState().tabs.tab1.compare).toEqual({ executionId: "e1", resultIndex: 1 });
  });

  it("Grid | Chart: the chart replaces the grid for that result set and the choice is kept in the tab", async () => {
    setup();
    render(<LivePanel />);
    await screen.findByTestId("grid");
    const group = screen.getByRole("group", { name: "Show the result as" });
    expect(within(group).getByRole("button", { name: /Grid/ }).getAttribute("aria-pressed")).toBe("true");
    fireEvent.click(within(group).getByRole("button", { name: /Chart/ }));
    await screen.findByTestId("chart");
    expect(screen.queryByTestId("grid")).toBeNull();
    expect(useTabs.getState().tabs.tab1.charts?.[0]).toEqual({ view: "chart", spec: null });
    // Filter and copy act on the grid only; the rows can still be exported.
    expect(screen.queryByPlaceholderText(/Filter/)).toBeNull();
    expect(screen.queryByRole("button", { name: "Copy" })).toBeNull();
    expect(screen.getByRole("button", { name: "Export rows" })).toBeTruthy();
    (chart.props!.onSpecChange as (s: unknown) => void)({ kind: "bar", x: "name", y: ["qty"], series: null, agg: "sum" });
    expect(useTabs.getState().tabs.tab1.charts?.[0].spec).toMatchObject({ kind: "bar", x: "name" });
    fireEvent.click(within(screen.getByRole("group", { name: "Show the result as" })).getByRole("button", { name: /Grid/ }));
    await screen.findByTestId("grid");
    expect(useTabs.getState().tabs.tab1.charts?.[0]).toMatchObject({ view: "grid", spec: { kind: "bar" } });
  });

  it("N-W1: a hidden tab unmounts its grid and chart but keeps the chips; showing it mounts them again", async () => {
    setup();
    useTabs.setState({ tabs: { tab1: tab({ charts: { 0: { view: "grid", spec: null } } }) } });
    const at = (shown: boolean) => <TabVisibleContext.Provider value={shown}><LivePanel /></TabVisibleContext.Provider>;
    const { rerender, container } = render(at(true));
    await screen.findByTestId("grid");
    rerender(at(false));
    expect(screen.queryByTestId("grid")).toBeNull();
    expect(container.querySelector("[data-q-results-parked]")).not.toBeNull();
    expect(screen.getByRole("tab", { name: /Result set 1/ })).toBeTruthy(); // the ledger still counts the run
    rerender(at(true));
    await screen.findByTestId("grid");
    // A chart is a worker and its column copies: hidden, it goes too.
    act(() => useTabs.getState().update("tab1", { charts: { 0: { view: "chart", spec: null } } }));
    await screen.findByTestId("chart");
    rerender(at(false));
    expect(screen.queryByTestId("chart")).toBeNull();
    rerender(at(true));
    await screen.findByTestId("chart");
  });

  it("the side viewer reads a value as the engine the run went to, also when the tab has moved to another connection or its profile is gone", async () => {
    setup();
    useExecutions.getState().patch("e1", { engine: "cassandra" });
    useProfiles.setState({ profiles: [{ id: "p1", engine: "cassandra", environment: "dev" }, { id: "p2", engine: "pg", environment: "dev" }] as never });
    render(<LivePanel />);
    await screen.findByTestId("grid");
    act(() => (grid.props!.onViewCell as (r: number, c: number) => void)(2, 1));
    const engine = async () => (await screen.findByTestId("viewer")).dataset.engine;
    expect(await engine()).toBe("cassandra");
    act(() => useTabs.getState().update("tab1", { profileId: "p2", sessionId: undefined }));
    expect(await engine()).toBe("cassandra");
    act(() => useProfiles.setState({ profiles: [] }));
    expect(await engine()).toBe("cassandra");
  });

  // OPEN-ITEMS 2026-12-24: a copy (IN clause) and an edit of old rows write the dialect of the engine they came from.
  it("the grid keeps the engine the run went to when the tab moves to another connection; a run without one takes the tab's", async () => {
    setup();
    useExecutions.getState().patch("e1", { engine: "pg" });
    useProfiles.setState({ profiles: [{ id: "p1", engine: "pg", environment: "dev" }, { id: "p2", engine: "cassandra", environment: "dev" }] as never });
    render(<LivePanel />);
    await screen.findByTestId("grid");
    expect(grid.props!.engine).toBe("pg");
    act(() => useTabs.getState().update("tab1", { profileId: "p2", sessionId: undefined }));
    expect(grid.props!.engine).toBe("pg");
    act(() => useExecutions.getState().patch("e1", { engine: undefined }));
    expect(grid.props!.engine).toBe("cassandra");
  });

  it("the run compared beside it, and a pinned set, keep the engine of their own run", async () => {
    setup();
    registerExecution("e0", ordersSet());
    useExecutions.setState((s) => ({ views: { ...s.views, e1: { ...s.views.e1, engine: "cassandra" }, e0: view("e0", { engine: "pg" }) } }));
    const over = { executions: ["e0", "e1"] };
    useTabs.setState({ tabs: { tab1: tab({ ...over, compare: { executionId: "e0", resultIndex: 0 } }) } });
    render(<LivePanel />);
    const engines = () => Object.fromEntries(grid.all.map((p) => [p.executionId, p.engine]));
    await waitFor(() => expect(engines()).toEqual({ e1: "cassandra", e0: "pg" }));
    cleanup();
    grid.all = [];
    useTabs.setState({ tabs: { tab1: tab({ ...over, resultLayout: "side", pins: [{ executionId: "e0", resultIndex: 0 }] }) } });
    render(<LivePanel />);
    await waitFor(() => expect(engines()).toEqual({ e1: "cassandra", e0: "pg" }));
  });

  it("activating a cell opens the side viewer for it; re-sorting or closing removes it", async () => {
    setup();
    render(<LivePanel />);
    await screen.findByTestId("grid");
    act(() => (grid.props!.onViewCell as (r: number, c: number) => void)(2, 1));
    expect((await screen.findByTestId("viewer")).textContent).toContain("row 2 col 1");
    fireEvent.click(screen.getByText("close viewer"));
    expect(screen.queryByTestId("viewer")).toBeNull();
    act(() => (grid.props!.onViewCell as (r: number, c: number) => void)(0, 0));
    await screen.findByTestId("viewer");
    // The view row refers to the old order after a sort: the panel goes rather than show another row.
    act(() => executionData.get("e1")!.resultSets[0].setSort(0, "desc"));
    await waitFor(() => expect(screen.queryByTestId("viewer")).toBeNull());
  });

  it("staged grid edits keep the grid: Chart is unavailable until they are applied or discarded", async () => {
    setup([ordersSet()], { edits: { 0: editInfo() } });
    useTabs.setState({ tabs: { tab1: tab({ charts: { 0: { view: "chart", spec: null } } }) } });
    render(<LivePanel />);
    await screen.findByTestId("chart");
    const rs = executionData.get("e1")!.resultSets[0];
    act(() => void stagingFor("e1", rs, "mssql")!.addRow());
    await screen.findByTestId("grid");
    // The switch stays in its place; Chart says why it waits, and a click on it does nothing.
    const chartButton = within(screen.getByRole("group", { name: "Show the result as" })).getByRole("button", { name: "Chart" });
    expect(chartButton.title).toBe("Apply or discard the staged changes to show a chart");
    fireEvent.click(chartButton);
    expect(screen.getByTestId("grid")).toBeTruthy();
    expect(useTabs.getState().tabs.tab1.charts?.[0].view).toBe("chart"); // the choice is kept for afterwards
    // The ledger is locked while changes are staged, and says why.
    expect(document.querySelector("[data-q-ledger-locked]")?.getAttribute("title")).toMatch(/Apply or discard the staged changes/);
  });

  it("filters rows after a debounce; the footer counts what is shown", async () => {
    setup();
    render(<ResultsPanel tab={tab()} />);
    await screen.findByTestId("grid");
    const rs = executionData.get("e1")!.resultSets[0];
    fireEvent.change(screen.getByPlaceholderText(/Filter/), { target: { value: "two" } });
    await waitFor(() => expect(rs.filter).toBe("two"));
    expect(rs.visibleRows).toBe(1);
    await waitFor(() => expect(screen.getByText(/1 of 3 rows/)).toBeTruthy());
  });

  it("filter column picker, the filter box's prefix: choose, toggle, search and reset", async () => {
    const wide = new (ordersSet().constructor as typeof import("../model").ArrowResultSet)(0);
    wide.append(makeBatch(Array.from({ length: 10 }, (_, i) => ({ name: `col${i}`, type: new Utf8(), values: ["a"] }))));
    wide.finish(false);
    setup([wide]);
    render(<ResultsPanel tab={tab()} />);
    await screen.findByTestId("grid");
    fireEvent.click(screen.getByRole("button", { name: "Filter columns: All columns" }));
    const list = screen.getByRole("listbox");
    fireEvent.change(within(list).getByPlaceholderText("Find column…"), { target: { value: "col3" } });
    expect(within(list).queryByText("col4")).toBeNull();
    fireEvent.click(within(list).getByText("col3"));
    expect(wide.filterColumns).toEqual([3]);
    fireEvent.change(within(list).getByPlaceholderText("Find column…"), { target: { value: "col" } });
    fireEvent.click(within(list).getByText("col5"));
    expect(wide.filterColumns).toEqual([3, 5]);
    expect(screen.getByRole("button", { name: "Filter columns: 2 columns" })).toBeTruthy();
    fireEvent.click(within(list).getByText("col3"));
    fireEvent.click(within(list).getByText("col5"));
    expect(wide.filterColumns).toBeNull();
    fireEvent.click(within(list).getByText("col1"));
    fireEvent.click(within(list).getAllByRole("checkbox")[0]); // All columns
    expect(wide.filterColumns).toBeNull();
    fireEvent.change(within(list).getByPlaceholderText("Find column…"), { target: { value: "zzz" } });
    expect(within(list).getByText("No matching column")).toBeTruthy();
    fireEvent.keyDown(document.body, { key: "Escape" });
    await waitFor(() => expect(screen.queryByRole("listbox")).toBeNull());
  });

  it("filter column list opens outside the 28 px tools row, which clips what overflows it; a press inside keeps it open", async () => {
    setup();
    render(<ResultsPanel tab={tab()} />);
    await screen.findByTestId("grid");
    const rs = executionData.get("e1")!.resultSets[0];
    const button = screen.getByRole("button", { name: "Filter columns: All columns" });
    expect(button.closest("[data-q-panel-row]")).toBeTruthy();
    fireEvent.click(button);
    const list = screen.getByRole("listbox");
    expect(list.closest("[data-q-panel-row]")).toBeNull();
    expect(list.className).toContain("fixed");
    const first = within(list).getAllByRole("checkbox")[1];
    fireEvent.pointerDown(first);
    fireEvent.click(first);
    expect(rs.filterColumns).toEqual([0]);
    expect(screen.getByRole("listbox")).toBeTruthy();
    fireEvent.pointerDown(document.body);
    await waitFor(() => expect(screen.queryByRole("listbox")).toBeNull());
  });

  it("every popup of the tool row opens outside the row", async () => {
    setup();
    render(<ResultsPanel tab={tab()} />);
    await screen.findByTestId("grid");
    expect(openRowPopups()).toEqual(expect.arrayContaining(["Filter columns: All columns", "Copy as", "Export"]));
  });

  it("Copy copies the grid selection and asks for one when there is none; Copy as offers headers, IN and Markdown", async () => {
    setup();
    render(<ResultsPanel tab={tab()} />);
    await screen.findByTestId("grid");
    fireEvent.click(screen.getByRole("button", { name: "Copy" }));
    await waitFor(() => expect(navigator.clipboard.writeText).toHaveBeenCalledWith("a\tb"));
    expect(grid.copy).toHaveBeenLastCalledWith(false);
    expect(toast).toHaveBeenCalledWith("success", "Copied to clipboard.");
    for (const [label, format, said] of [["Copy with headers", true, "Copied with headers."], ["Copy as IN (…) clause", "in", "Copied as IN clause."], ["Copy as Markdown table", "markdown", "Copied as Markdown table."]] as const) {
      fireEvent.click(screen.getByRole("button", { name: "Copy as" }));
      fireEvent.click(menuItem(label));
      expect(grid.copy).toHaveBeenLastCalledWith(format);
      await waitFor(() => expect(toast).toHaveBeenCalledWith("success", said));
    }
    // A shortened value: no plain success.
    grid.note.mockReturnValueOnce("1 value is copied only in part.");
    fireEvent.click(screen.getByRole("button", { name: "Copy" }));
    await waitFor(() => expect(toast).toHaveBeenLastCalledWith("warn", "Copied to clipboard. 1 value is copied only in part."));
    grid.copy.mockReturnValue(null);
    fireEvent.click(screen.getByRole("button", { name: "Copy" }));
    await waitFor(() => expect(toast).toHaveBeenCalledWith("info", "Select cells, rows or columns first."));
  });

  it("filter input has a clear button and handles Escape", async () => {
    setup();
    render(<ResultsPanel tab={tab()} />);
    await screen.findByTestId("grid");
    const input = screen.getByPlaceholderText(/Filter \d+ rows…/);
    fireEvent.change(input, { target: { value: "test" } });
    fireEvent.click(screen.getByLabelText("Clear filter"));
    expect((input as HTMLInputElement).value).toBe("");
    fireEvent.change(input, { target: { value: "another" } });
    fireEvent.keyDown(input, { key: "Escape" });
    expect((input as HTMLInputElement).value).toBe("");
  });

  it("selection statistics sit in the footer next to the data: Count, NULL, Distinct, Sum, Avg, Min, Max", async () => {
    setup();
    render(<ResultsPanel tab={tab()} />);
    await screen.findByTestId("grid");
    act(() => (grid.props as { onStatsChange: (s: unknown) => void }).onStatsChange({ count: 5, nullCount: 1, distinct: 4, numericCount: 4, sum: 150, avg: 37.5, min: 10, max: 50 }));
    const line = document.querySelector("[data-q-selection-stats]") as HTMLElement;
    expect(line.textContent).toBe("Count 5·NULL 1·Distinct 4·Sum ≈ 150·Avg ≈ 37.5·Min 10·Max 50");
    act(() => (grid.props as { onStatsChange: (s: unknown) => void }).onStatsChange({ count: 60_000, read: 50_000, sampled: true, nullCount: 2, distinct: 3, numericCount: 0, sum: 0, avg: 0, min: 0, max: 0 }));
    expect((document.querySelector("[data-q-selection-stats]") as HTMLElement).textContent).toContain("NULL ≈ 2");
    expect(screen.getByText("first 50,000 cells")).toBeTruthy();
  });

  it("Export runs the chosen format with a file name from the tab title; failures toast", async () => {
    setup();
    render(<ResultsPanel tab={tab()} />);
    await screen.findByTestId("grid");
    fireEvent.click(screen.getByRole("button", { name: "Export" }));
    fireEvent.click(menuItem("JSON"));
    expect(exportResultSet).toHaveBeenCalledWith(expect.anything(), "json", "orders-result1");
    exportResultSet.mockRejectedValueOnce(new Error("disk full"));
    fireEvent.click(screen.getByRole("button", { name: "Export" }));
    fireEvent.click(menuItem("CSV"));
    await waitFor(() => expect(toast).toHaveBeenCalledWith("error", "Error: disk full"));
  });
});

describe("ResultsPanel: Export › Selected columns (2026-12-22)", () => {
  /** What the grid remembers after Ctrl+click on these headers (the grid itself is a stub here). */
  const selectColumns = (rs: ArrowResultSet, ...cols: number[]) => {
    gridView(rs, "primary").selection = { columns: cols.reduce((s, c) => s.add(c), CompactSelection.empty()), rows: CompactSelection.empty() };
  };
  const exportMenu = (name = "Export") => {
    fireEvent.click(screen.getByRole("button", { name }));
    return screen.getAllByRole("menuitem").map((m) => m.getAttribute("aria-label"));
  };
  function setup(sets = [ordersSet()]) {
    useExecutions.setState({ views: { e1: view("e1", { resultSetCount: sets.length }) } });
    registerExecution("e1", ...sets);
    return sets;
  }

  it("no columns selected: the menu is as before", async () => {
    setup();
    render(<ResultsPanel tab={tab()} />);
    await screen.findByTestId("grid");
    expect(exportMenu()).toEqual(["Excel (.xlsx)", "CSV", "TSV", "JSON"]);
  });

  it("two columns selected: four Selected 2 columns entries after the full ones, writing those columns in grid order", async () => {
    const [rs] = setup();
    render(<ResultsPanel tab={tab()} />);
    await screen.findByTestId("grid");
    selectColumns(rs, 2, 0);
    expect(exportMenu()).toEqual([
      "Excel (.xlsx)", "CSV", "TSV", "JSON",
      "Selected 2 columns: Excel (.xlsx)", "Selected 2 columns: CSV", "Selected 2 columns: TSV", "Selected 2 columns: JSON",
    ]);
    // One line before the selected columns, one before the formula switch.
    expect(document.querySelectorAll('[role="menu"] [role="separator"]')).toHaveLength(2);
    expect(menuItem("Selected 2 columns: CSV").getAttribute("title")).toBe("Only these columns, left to right: id, qty");
    fireEvent.click(menuItem("Selected 2 columns: CSV"));
    expect(exportResultSet).toHaveBeenCalledWith(rs, "csv", "orders-result1", [0, 2]);
    // The full entries still write every column.
    fireEvent.click(screen.getByRole("button", { name: "Export" }));
    fireEvent.click(menuItem("CSV"));
    expect(exportResultSet).toHaveBeenLastCalledWith(rs, "csv", "orders-result1");
  });

  // Every column selected: the entries would write the same files as the full ones, beside them.
  it("every column selected: no Selected entries", async () => {
    const [rs] = setup();
    render(<ResultsPanel tab={tab()} />);
    await screen.findByTestId("grid");
    selectColumns(rs, 0, 1, 2);
    expect(exportMenu()).toEqual(["Excel (.xlsx)", "CSV", "TSV", "JSON"]);
  });

  it("the menu's last entry turns the guard against formulas on and off, and says which it is", async () => {
    setup();
    render(<ResultsPanel tab={tab()} />);
    await screen.findByTestId("grid");
    const guard = () => screen.getByRole("menuitemcheckbox", { name: /Protect against formulas/ });
    expect(useSettings.getState().exportFormulaGuard).toBe(false);
    exportMenu();
    expect(guard().getAttribute("aria-checked")).toBe("false");
    fireEvent.click(guard());
    expect(useSettings.getState().exportFormulaGuard).toBe(true);
    exportMenu();
    expect(guard().getAttribute("aria-checked")).toBe("true");
    fireEvent.click(guard());
    expect(useSettings.getState().exportFormulaGuard).toBe(false);
  });

  it("one column: Selected column \"name\", a long name cut to 30 characters", async () => {
    const rs = new (ordersSet().constructor as typeof import("../model").ArrowResultSet)(0);
    const long = "a_very_long_column_name_that_goes_on_and_on";
    rs.append(makeBatch([{ name: "id", type: new Int32(), values: [1] }, { name: long, type: new Utf8(), values: ["x"] }]));
    rs.finish(false);
    setup([rs]);
    render(<ResultsPanel tab={tab()} />);
    await screen.findByTestId("grid");
    selectColumns(rs, 0);
    expect(exportMenu()).toContain('Selected column "id": JSON');
    fireEvent.keyDown(document.activeElement ?? document.body, { key: "Escape" });
    cleanup();
    render(<ResultsPanel tab={tab()} />);
    await screen.findByTestId("grid");
    selectColumns(rs, 1);
    const items = exportMenu();
    expect(items).toContain('Selected column "a_very_long_column_name_that_…": TSV');
    expect(menuItem('Selected column "a_very_long_column_name_that_…": TSV').getAttribute("title")).toBe(`Only this column, left to right: ${long}`);
  });

  it("a cell range with no whole column selected: the menu is as before (owner's decision 3)", async () => {
    const [rs] = setup();
    render(<ResultsPanel tab={tab()} />);
    await screen.findByTestId("grid");
    gridView(rs, "primary").selection = { columns: CompactSelection.empty(), rows: CompactSelection.empty(), current: { cell: [0, 0], range: { x: 0, y: 0, width: 3, height: 2 }, rangeStack: [] } };
    expect(exportMenu()).toEqual(["Excel (.xlsx)", "CSV", "TSV", "JSON"]);
  });

  it("columns selected, then the rows sorted: the selection is gone, and so are the entries", async () => {
    const [rs] = setup();
    render(<ResultsPanel tab={tab()} />);
    await screen.findByTestId("grid");
    selectColumns(rs, 1);
    act(() => rs.setSort(0, "desc"));
    expect(exportMenu()).toEqual(["Excel (.xlsx)", "CSV", "TSV", "JSON"]);
  });

  it("the chart view: no selected-columns entries, though the grid had columns selected", async () => {
    const [rs] = setup();
    useTabs.setState({ tabs: { tab1: tab({ charts: { 0: { view: "chart", spec: null } } }) } });
    render(<LivePanel />);
    await screen.findByTestId("chart");
    selectColumns(rs, 0, 1);
    expect(exportMenu("Export rows")).toEqual(["Excel (.xlsx)", "CSV", "TSV", "JSON"]);
  });

  it("a cut-off set exported by selected columns still warns that it holds the fetched rows only", async () => {
    const rs = ordersSet(0, false);
    rs.finish(true);
    setup([rs]);
    render(<ResultsPanel tab={tab()} />);
    await screen.findByTestId("grid");
    selectColumns(rs, 1);
    exportMenu();
    fireEvent.click(menuItem('Selected column "name": JSON'));
    expect(exportResultSet).toHaveBeenCalledWith(rs, "json", "orders-result1", [1]);
    await waitFor(() => expect(toast).toHaveBeenCalledWith("warn", expect.stringContaining("Exported the first 3 rows")));
  });
});

describe("ResultsPanel edit mode", () => {
  const ex = (row: number) => ({ kind: "existing" as const, row });
  function setup(edits: Record<number, unknown>, engine: "mssql" | "pg" = "mssql", complete = true, environment = "dev") {
    useProfiles.setState({ profiles: [{ id: "p1", engine, environment } as never] });
    useExecutions.setState({ views: { e1: view("e1", { edits: edits as never }) } });
    registerExecution("e1", ordersSet(0, complete));
  }
  async function openEditing() {
    render(<ResultsPanel tab={tab()} />);
    await screen.findByTestId("grid");
    fireEvent.click(screen.getByRole("button", { name: "Edit" }));
  }

  it("the edit tools come in a bar of their own below the toolbar, which stays exactly as it is", async () => {
    setup({ 0: editInfo() });
    render(<ResultsPanel tab={tab()} />);
    await screen.findByTestId("grid");
    const toolbar = screen.getByRole("toolbar", { name: "Result tools" });
    const names = () => [...toolbar.querySelectorAll("button, input")].map((b) => b.getAttribute("aria-label") ?? b.textContent);
    const before = names();
    const editButton = screen.getByRole("button", { name: "Edit" });
    expect(editButton.getAttribute("aria-pressed")).toBe("false");
    fireEvent.click(editButton);
    expect(names()).toEqual(before);
    expect(screen.getByRole("button", { name: "Edit" })).toBe(editButton);
    expect(editButton.getAttribute("aria-pressed")).toBe("true");
    const bar = screen.getByRole("toolbar", { name: "Edit tools for dbo.orders" });
    expect(bar.className.split(/\s+/)).toContain("h-[28px]");
    expect([...document.querySelectorAll("[data-q-panel-row]")].map((r) => r.getAttribute("data-q-panel-row"))).toEqual(["both", "edit"]);
    expect(within(bar).getByText("DEV")).toBeTruthy();
    expect(within(bar).getByText("dbo.orders")).toBeTruthy();
    expect(within(bar).getByText("No changes")).toBeTruthy();
    // The 3 px environment rule closes the bar, right above the notice and the grid.
    expect(bar.nextElementSibling?.hasAttribute("data-q-env-rule")).toBe(true);
    expect(document.querySelector("[data-q-edit-status]")!.textContent).toBe("Editing dbo.orders on DEV");
    expect(screen.getByText(/Type or double-click to edit/).closest("[data-q-panel-footer]")).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "Cancel" }));
    expect(screen.queryByText("No changes")).toBeNull();
    expect(document.querySelector("[data-q-edit-status]")!.textContent).toBe("");
    expect(names()).toEqual(before);
    expect((grid.props as { staging?: unknown }).staging).toBeUndefined();
  });

  it("Edit gives the focus to the grid (the bar's height tells it what will be covered); leaving gives it back to Edit", async () => {
    setup({ 0: editInfo() });
    grid.startEdit.mockClear();
    await openEditing();
    expect(grid.startEdit).toHaveBeenCalledWith(31);
    fireEvent.click(screen.getByRole("button", { name: "Cancel" }));
    await waitFor(() => expect(document.activeElement).toBe(screen.getByRole("button", { name: "Edit" })));
  });

  it("Edit pressed again is Cancel: it asks when something is staged; a double-click opens and stays open", async () => {
    setup({ 0: editInfo() });
    await openEditing();
    const button = () => screen.getByRole("button", { name: "Edit" });
    grid.focus.mockClear();
    fireEvent.click(button(), { detail: 2 });
    expect(screen.getByRole("button", { name: "Apply" })).toBeTruthy();
    expect(grid.focus).toHaveBeenCalledTimes(1); // the second press had taken the focus from the grid
    const staging = stagings.get("e1:0")!;
    act(() => void staging.setCell(ex(0), 1, { value: "uno" }));
    act(() => staging.setBusy(true));
    expect(button().getAttribute("title")).toBe("Wait for Apply to finish");
    fireEvent.click(button());
    expect(useUi.getState().dialogs).toHaveLength(0);
    act(() => staging.setBusy(false));
    fireEvent.click(button());
    const d = useUi.getState().dialogs.at(-1) as unknown as { title: string; resolve: (ok: boolean) => void };
    expect(d.title).toBe("Discard 1 staged change to dbo.orders?");
    await act(async () => d.resolve(true));
    expect(screen.queryByRole("button", { name: "Apply" })).toBeNull();
    fireEvent.click(button());
    fireEvent.click(button());
    expect(screen.queryByRole("button", { name: "Apply" })).toBeNull(); // nothing staged: at once
  });

  it("the bar says what the last Apply wrote until something else is staged; edit mode begun again starts at No changes", async () => {
    setup({ 0: editInfo() });
    await openEditing();
    const staging = stagings.get("e1:0")!;
    const counts = () => document.querySelector("[data-q-edit-counts]")!.textContent;
    act(() => void staging.setCell(ex(0), 1, { value: "uno" }));
    const patch = staging.buildPatch("s1", "e1", 0);
    act(() => staging.commit(patch, { ok: true, appliedUpdates: 1, appliedInserts: 0, appliedDeletes: 0 } as never));
    expect(counts()).toBe("✓ 1 change applied");
    act(() => void staging.setCell(ex(1), 1, { value: "dos" }));
    expect(counts()).toBe("1 changed");
    act(() => void staging.undo());
    expect(counts()).toBe("No changes");
    act(() => void staging.setCell(ex(1), 1, { value: "dos" }));
    act(() => staging.commit(staging.buildPatch("s1", "e1", 0), { ok: true, appliedUpdates: 1, appliedInserts: 0, appliedDeletes: 0 } as never));
    fireEvent.click(screen.getByRole("button", { name: "Cancel" }));
    fireEvent.click(screen.getByRole("button", { name: "Edit" }));
    expect(counts()).toBe("No changes");
  });

  it.each([
    ["wide", ["Row", "Duplicate", "Delete rows", "Undo (Ctrl+Z)", "Redo (Ctrl+Y)", "More edit actions", "Apply", "Cancel"], "1 changed · 1 new · 1 invalid"],
    ["mid", ["Row", "Duplicate", "Delete rows", "Undo (Ctrl+Z)", "Redo (Ctrl+Y)", "More edit actions", "Apply", "Cancel"], "2 changes · 1 invalid"],
    ["narrow", ["Row", "Delete rows", "More edit actions", "Apply", "Cancel"], "1 invalid"],
  ] as const)("%s: the bar keeps Apply, Cancel and the environment; what has no room is in the ⋯ menu and the tooltip", async (width, names, text) => {
    setup({ 0: editInfo() }, "mssql", true, "prod");
    render(<PanelWidthContext.Provider value={width}><ResultsPanel tab={tab()} /></PanelWidthContext.Provider>);
    await screen.findByTestId("grid");
    fireEvent.click(document.querySelector("[data-q-edit-toggle]")!);
    act(() => {
      stagings.get("e1:0")!.setCell(ex(0), 1, { value: "uno" });
      stagings.get("e1:0")!.addRow(); // its required name is missing
    });
    const bar = screen.getByRole("toolbar", { name: "Edit tools for dbo.orders" });
    expect([...bar.querySelectorAll("button")].map((b) => b.getAttribute("aria-label") ?? b.textContent)).toEqual(names.map((n) => (n === "Apply" ? "Review & apply to PROD…" : n)));
    expect(within(bar).getByText("PROD")).toBeTruthy();
    const counts = document.querySelector("[data-q-edit-counts]")!;
    expect([counts.textContent, counts.getAttribute("title")]).toEqual([text, "1 changed · 1 new · 1 invalid"]);
    fireEvent.click(screen.getByRole("button", { name: "More edit actions" }));
    if (width === "narrow") {
      fireEvent.click(menuItem("Undo"));
      expect(stagings.get("e1:0")!.counts.inserts).toBe(0);
    } else expect(screen.queryByRole("menuitem", { name: "Undo" })).toBeNull();
  });

  it("Ctrl+S on a button of the bar applies, as in the grid; other keys pass", async () => {
    setup({ 0: editInfo() });
    await openEditing();
    act(() => void stagings.get("e1:0")!.setCell(ex(0), 1, { value: "uno" }));
    const cancel = screen.getByRole("button", { name: "Cancel" });
    fireEvent.keyDown(cancel, { key: "d", code: "KeyD", ctrlKey: true });
    expect(edit.applyChanges).not.toHaveBeenCalled();
    expect(fireEvent.keyDown(cancel, { key: "s", code: "KeyS", ctrlKey: true })).toBe(false);
    expect(edit.applyChanges).toHaveBeenCalledTimes(1);
    await act(async () => {});
  });

  it("Export says that unsaved changes are not in the file, before and after it", async () => {
    setup({ 0: editInfo() });
    await openEditing();
    const button = () => screen.getByRole("button", { name: "Export" });
    expect(button().title).toBe("Save all rows as a file");
    act(() => void stagings.get("e1:0")!.setCell(ex(0), 1, { value: "uno" }));
    expect(button().title).toBe("Save all rows as a file. 1 unsaved change is not in the file");
    toast.mockClear();
    fireEvent.click(button());
    fireEvent.click(menuItem("CSV"));
    await waitFor(() => expect(toast).toHaveBeenCalledWith("warn", "1 unsaved change is not in the file."));
  });

  it("after an Apply: Export says that its rows are the old ones, and the read-only grid gets the written values", async () => {
    setup({ 0: editInfo() });
    await openEditing();
    const staging = stagings.get("e1:0")!;
    const given = () => (grid.props as { written?: unknown }).written;
    act(() => void staging.setCell(ex(0), 1, { value: "uno" }));
    expect(given()).toBeUndefined();
    act(() => staging.commit(staging.buildPatch("s1", "e1", 0), { ok: true, appliedUpdates: 1, appliedInserts: 0, appliedDeletes: 0 } as never));
    expect(screen.getByRole("button", { name: "Export" }).title).toBe("Save all rows as a file. 1 row that Apply changed or deleted is in the file as before. Run the query again to export them as they are now");
    act(() => void staging.addRow(new Map([[0, { value: "9" }]])));
    act(() => staging.commit(staging.buildPatch("s1", "e1", 0), { ok: true, appliedUpdates: 0, appliedInserts: 1, appliedDeletes: 0 } as never));
    expect(screen.getByRole("button", { name: "Export" }).title).toContain("in the file as before. 1 row that Apply added is not in the file. Run the query again");
    fireEvent.click(screen.getByRole("button", { name: "Cancel" }));
    expect((grid.props as { staging?: unknown }).staging).toBeUndefined();
    expect(given()).toBe(staging);
    expect(document.querySelector("[data-q-panel-footer]")!.textContent).toContain("rows + 1 added by Apply");
  });

  it("+ Row shows the new row, which comes after the last one", async () => {
    setup({ 0: editInfo() });
    await openEditing();
    fireEvent.click(screen.getByRole("button", { name: "Row" }));
    expect(stagings.get("e1:0")!.counts.inserts).toBe(1);
    expect(grid.reveal).toHaveBeenLastCalledWith({ kind: "inserted", index: 0 });
  });

  it("Revert selected rows with none selected asks for rows", async () => {
    setup({ 0: editInfo() });
    await openEditing();
    act(() => void stagings.get("e1:0")!.setCell(ex(0), 1, { value: "uno" }));
    grid.selected.mockReturnValueOnce([]);
    toast.mockClear();
    fireEvent.click(screen.getByRole("button", { name: "More edit actions" }));
    fireEvent.click(menuItem("Revert selected rows"));
    expect(toast).toHaveBeenCalledWith("info", "Select the rows to revert first (click a row number).");
    expect(stagings.get("e1:0")!.hasChanges).toBe(true);
  });

  it("another set asked for while changes are staged: the panel stays and says why, for a click and a Ctrl+click", async () => {
    useProfiles.setState({ profiles: [{ id: "p1", engine: "mssql", environment: "dev" } as never] });
    useExecutions.setState({ views: { e1: view("e1", { resultSetCount: 2, edits: { 0: editInfo() } as never }) } });
    registerExecution("e1", ordersSet(0), ordersSet(1));
    useTabs.setState({ tabs: { tab1: tab() } });
    render(<LivePanel />);
    await screen.findByTestId("grid");
    fireEvent.click(screen.getByRole("button", { name: "Edit" }));
    act(() => void stagings.get("e1:0")!.setCell(ex(0), 1, { value: "uno" }));
    toast.mockClear();
    const other = document.querySelector("[data-q-chip=s1]")!;
    fireEvent.click(other);
    fireEvent.click(other, { ctrlKey: true });
    expect(toast.mock.calls).toEqual(Array(2).fill(["info", "Apply or discard the staged changes to switch result sets"]));
    expect(useTabs.getState().tabs.tab1).not.toMatchObject({ resultIndex: 1 });
    expect(useTabs.getState().tabs.tab1.compare).toBeUndefined();
    fireEvent.click(document.querySelector("[data-q-chip=s0]")!); // the shown one: nothing to say
    expect(toast).toHaveBeenCalledTimes(2);
  });

  it("every popup of the edit tool row opens outside the row", async () => {
    setup({ 0: editInfo() });
    await openEditing();
    expect(openRowPopups()).toEqual(expect.arrayContaining(["Filter columns: All columns", "More edit actions"]));
  });

  for (const engine of ["mssql", "pg"] as const) {
    it(`read-only results say why instead of offering Edit (${engine})`, async () => {
      setup({ 0: editInfo({ editable: false, reason: "joins several tables" }) }, engine);
      render(<ResultsPanel tab={tab()} />);
      await screen.findByTestId("grid");
      expect(screen.queryByRole("button", { name: "Edit" })).toBeNull();
      expect(screen.getByRole("button", { name: "Read-only" }).getAttribute("title")).toBe("Read-only: joins several tables");
      expect((grid.props as { staging?: unknown }).staging).toBeUndefined();
    });

    it(`editable results open read-only until Edit is clicked (${engine})`, async () => {
      setup({ 0: editInfo() }, engine);
      render(<ResultsPanel tab={tab()} />);
      await screen.findByTestId("grid");
      expect(screen.queryByRole("button", { name: "Apply" })).toBeNull();
      expect((grid.props as { staging?: unknown }).staging).toBeUndefined();
      fireEvent.click(screen.getByRole("button", { name: "Edit" }));
      expect(screen.getByRole("button", { name: "Apply" })).toBeTruthy();
      expect((grid.props as { staging?: unknown }).staging).toBe(stagings.get("e1:0"));
    });

    it(`an interrupted result set stays read-only (${engine})`, async () => {
      setup({ 0: editInfo() }, engine, false);
      act(() => executionData.get("e1")!.finishStream());
      render(<ResultsPanel tab={tab()} />);
      await screen.findByTestId("grid");
      expect(screen.getByText(/incomplete — execution stopped/)).toBeTruthy();
      expect(screen.getByRole("button", { name: "Read-only" }).getAttribute("title")).toMatch(/stopped before every row arrived/);
    });

    it(`Cancel is the one way out, available with or without staged changes; there is no Done (${engine})`, async () => {
      setup({ 0: editInfo() }, engine);
      await openEditing();
      expect(screen.queryByRole("button", { name: "Done" })).toBeNull();
      const cancel = () => screen.getByRole("button", { name: "Cancel" });
      expect(cancel().getAttribute("aria-disabled")).toBeNull();
      expect(cancel().getAttribute("title")).toBe("Leave edit mode (back to the read-only grid)");
      act(() => void stagings.get("e1:0")!.setCell(ex(0), 1, { value: "uno" }));
      expect(cancel().getAttribute("aria-disabled")).toBeNull();
      expect(cancel().getAttribute("title")).toBe("Discard the 1 staged change and leave edit mode…");
      expect(screen.queryByRole("button", { name: "Done" })).toBeNull();
    });

    it(`the edit buttons keep one order in every state (${engine})`, async () => {
      setup({ 0: editInfo() }, engine);
      await openEditing();
      const names = () => [...document.querySelectorAll('[data-q-panel-row=edit] button')].map((b) => b.getAttribute("aria-label") ?? b.textContent);
      const clean = names();
      expect(clean).toEqual(["Row", "Duplicate", "Delete rows", "Undo (Ctrl+Z)", "Redo (Ctrl+Y)", "More edit actions", "Apply", "Cancel"]);
      act(() => void stagings.get("e1:0")!.setCell(ex(0), 1, { value: "waytoolong" })); // staged and invalid
      expect(names()).toEqual(clean);
      expect(screen.getByRole("button", { name: "Apply" }).getAttribute("title")).toBe("Fix 1 invalid value first (marked red)");
    });

    it(`Cancel leaves at once with nothing staged (${engine})`, async () => {
      setup({ 0: editInfo() }, engine);
      await openEditing();
      fireEvent.click(screen.getByRole("button", { name: "Cancel" }));
      await waitFor(() => expect(screen.queryByRole("button", { name: "Apply" })).toBeNull());
      expect(useUi.getState().dialogs).toHaveLength(0);
    });

    it(`Cancel with staged changes asks first: Keep editing keeps them, Discard and leave drops them (${engine})`, async () => {
      setup({ 0: editInfo() }, engine);
      await openEditing();
      const staging = stagings.get("e1:0")!;
      act(() => void staging.setCell(ex(0), 1, { value: "uno" }));
      grid.focus.mockClear();
      fireEvent.click(screen.getByRole("button", { name: "Cancel" }));
      expect(grid.focus).toHaveBeenCalledTimes(1); // before the question, which gives the focus back to where it was
      let d = useUi.getState().dialogs.at(-1) as { kind: string; title: string; ok: string; cancel: string; danger: boolean; resolve: (ok: boolean) => void };
      expect(d).toMatchObject({ kind: "confirm", title: "Discard 1 staged change to dbo.orders?", ok: "Discard and leave", cancel: "Keep editing", danger: true });
      await act(async () => d.resolve(false));
      expect(staging.hasChanges).toBe(true);
      expect(screen.getByRole("button", { name: "Apply" })).toBeTruthy();
      fireEvent.click(screen.getByRole("button", { name: "Cancel" }));
      d = useUi.getState().dialogs.at(-1) as typeof d;
      await act(async () => d.resolve(true));
      expect(staging.hasChanges).toBe(false);
      await waitFor(() => expect(screen.queryByRole("button", { name: "Apply" })).toBeNull());
    });

    it(`an Apply started anywhere (Ctrl+S) shows Applying… and locks the row (${engine})`, async () => {
      setup({ 0: editInfo() }, engine);
      await openEditing();
      const staging = stagings.get("e1:0")!;
      act(() => {
        staging.setCell(ex(0), 1, { value: "uno" });
        staging.setBusy(true);
      });
      expect(screen.getByRole("button", { name: "Applying…" }).getAttribute("aria-disabled")).toBe("true");
      for (const name of ["Cancel", "Row", "Delete rows"]) expect(screen.getByRole("button", { name }).getAttribute("title")).toBe("Wait for Apply to finish");
      act(() => staging.setBusy(false));
      expect(screen.getByRole("button", { name: "Apply" }).getAttribute("aria-disabled")).toBeNull();
    });

    it(`edit mode ends when another result set is shown: coming back is read-only again (${engine})`, async () => {
      useProfiles.setState({ profiles: [{ id: "p1", engine, environment: "dev" } as never] });
      useExecutions.setState({ views: { e1: view("e1", { resultSetCount: 2, edits: { 0: editInfo(), 1: editInfo({ table: "lines" }) } as never }) } });
      registerExecution("e1", ordersSet(0), ordersSet(1));
      useTabs.setState({ tabs: { tab1: tab() } });
      render(<LivePanel />);
      await screen.findByTestId("grid");
      fireEvent.click(screen.getByRole("button", { name: "Edit" }));
      expect(screen.getByRole("button", { name: "Apply" })).toBeTruthy();
      act(() => useTabs.getState().update("tab1", { resultIndex: 1 }));
      expect(screen.queryByRole("button", { name: "Apply" })).toBeNull();
      expect(screen.getByRole("button", { name: "Edit" })).toBeTruthy();
      act(() => useTabs.getState().update("tab1", { resultIndex: 0 }));
      expect(screen.queryByRole("button", { name: "Apply" })).toBeNull();
      expect((grid.props as { staging?: unknown }).staging).toBeUndefined();
    });

    it(`edit mode ends when the chart is shown: back on the grid it is read-only (${engine})`, async () => {
      setup({ 0: editInfo() }, engine);
      useTabs.setState({ tabs: { tab1: tab() } });
      render(<LivePanel />);
      await screen.findByTestId("grid");
      fireEvent.click(screen.getByRole("button", { name: "Edit" }));
      act(() => useTabs.getState().update("tab1", { charts: { 0: { view: "chart", spec: null } } } as never));
      act(() => useTabs.getState().update("tab1", { charts: { 0: { view: "grid", spec: null } } } as never));
      await screen.findByTestId("grid");
      expect(screen.queryByRole("button", { name: "Apply" })).toBeNull();
      expect(screen.getByRole("button", { name: "Edit" })).toBeTruthy();
    });

    it(`one set editable, the other read-only: each shows its own rule (${engine})`, async () => {
      useProfiles.setState({ profiles: [{ id: "p1", engine, environment: "dev" } as never] });
      useExecutions.setState({ views: { e1: view("e1", { resultSetCount: 2, edits: { 0: editInfo(), 1: editInfo({ editable: false, reason: "Read-only: the result joins several tables" }) } as never }) } });
      registerExecution("e1", ordersSet(0), ordersSet(1));
      useTabs.setState({ tabs: { tab1: tab() } });
      render(<LivePanel />);
      await screen.findByTestId("grid");
      expect(screen.getByRole("button", { name: "Edit" })).toBeTruthy();
      act(() => useTabs.getState().update("tab1", { resultIndex: 1 }));
      // The sidecar's reason already starts with "Read-only:": never "Read-only: Read-only: …".
      expect(screen.getByRole("button", { name: "Read-only" }).getAttribute("title")).toBe("Read-only: the result joins several tables");
      act(() => useTabs.getState().update("tab1", { resultIndex: 0 }));
      expect(screen.getByRole("button", { name: "Edit" })).toBeTruthy();
    });

    it(`a set is found by its index, not its position, after an aborted set was dropped (${engine})`, async () => {
      useProfiles.setState({ profiles: [{ id: "p1", engine, environment: "dev" } as never] });
      // Sets 0 and 2 arrived; 1 was aborted and pruned, so set 2 sits at position 1.
      useExecutions.setState({ views: { e1: view("e1", { resultSetCount: 3, edits: { 0: editInfo(), 2: editInfo({ editable: false, reason: "joins several tables" }) } as never }) } });
      registerExecution("e1", ordersSet(0), ordersSet(2));
      useTabs.setState({ tabs: { tab1: tab({ resultIndex: 2 }) } });
      render(<LivePanel />);
      await screen.findByTestId("grid");
      expect((grid.props as { rs: { index: number } }).rs.index).toBe(2);
      expect(screen.getByRole("button", { name: "Read-only" }).getAttribute("title")).toBe("Read-only: joins several tables");
    });

    it(`a set whose session has closed is read-only and says why (${engine})`, async () => {
      setup({ 0: editInfo() }, engine);
      render(<ResultsPanel tab={tab({ sessionId: undefined })} />);
      await screen.findByTestId("grid");
      expect(screen.queryByRole("button", { name: "Edit" })).toBeNull();
      expect(screen.getByRole("button", { name: "Read-only" }).getAttribute("title")).toMatch(/connection was closed since this ran/);
    });

    it(`changes staged before the session closed stay visible so they can be discarded (${engine})`, async () => {
      setup({ 0: editInfo() }, engine);
      const rs = executionData.get("e1")!.byIndex(0)!;
      stagingFor("e1", rs, engine)!.setCell(ex(0), 1, { value: "uno" });
      render(<ResultsPanel tab={tab({ sessionId: "sess2" })} />);
      await screen.findByTestId("grid");
      expect((grid.props as { staging?: unknown }).staging).toBe(stagings.get("e1:0"));
    });

    it(`changes staged before the run took the verdict back stay visible, and the set is read-only once they are gone (${engine})`, async () => {
      setup({ 0: editInfo() }, engine);
      const rs = executionData.get("e1")!.byIndex(0)!;
      const staging = stagingFor("e1", rs, engine)!;
      staging.setCell(ex(0), 1, { value: "uno" });
      render(<ResultsPanel tab={tab()} />);
      await screen.findByTestId("grid");
      const reason = "Read-only: a later statement of this run may have renamed or replaced dbo.orders";
      act(() => useExecutions.setState((s) => ({ views: { ...s.views, e1: { ...s.views.e1, edits: { 0: { editable: false, reason } as never } } } })));
      expect((grid.props as { staging?: unknown }).staging).toBe(staging);
      // Apply refuses them from now on: the footer says why, not that they wait to be applied.
      expect(document.querySelector("[data-q-edit-note]")?.textContent).toBe(reason);
      expect(document.body.textContent).not.toContain("stays local until applied");
      act(() => staging.discardAll());
      expect((grid.props as { staging?: unknown }).staging).toBeUndefined();
      expect(screen.getByRole("button", { name: "Read-only" }).getAttribute("title")).toBe(reason);
    });

    it(`staged counts and the edit actions (${engine})`, async () => {
      setup({ 0: editInfo() }, engine);
      await openEditing();
      const staging = stagings.get("e1:0")!;
      expect(staging.engine).toBe(engine);
      expect(screen.getByRole("button", { name: "Apply" }).getAttribute("aria-disabled")).toBe("true");
      act(() => {
        staging.setCell(ex(0), 1, { value: "uno" });
        staging.addRow();
        staging.toggleDelete([ex(2)]);
      });
      const counts = document.querySelector("[data-q-edit-counts]") as HTMLElement;
      expect(counts.textContent).toMatch(/^1 changed · 1 new · 1 deleted/);
      expect(screen.getByText(/stays local until applied as one transaction/)).toBeTruthy();
      fireEvent.click(screen.getByRole("button", { name: "Undo (Ctrl+Z)" }));
      fireEvent.click(screen.getByRole("button", { name: "Redo (Ctrl+Y)" }));
      fireEvent.click(screen.getByRole("button", { name: "Row" }));
      expect(staging.counts.inserts).toBe(2);
      fireEvent.click(screen.getByRole("button", { name: "Delete rows" }));
      expect(grid.selected).toHaveBeenCalled();
      fireEvent.click(screen.getByRole("button", { name: "More edit actions" }));
      fireEvent.click(menuItem("Revert selected rows"));
      expect(screen.getAllByText(/invalid/).length).toBeGreaterThan(0); // the new rows still miss the required name
      act(() => {
        for (let i = 0; i < staging.inserted.length; i++) staging.setCell({ kind: "inserted", index: i }, 1, { value: "n" });
      });
      fireEvent.click(screen.getByRole("button", { name: "Apply" }));
      expect(edit.applyChanges).toHaveBeenCalledWith("tab1", "e1", staging);
      await waitFor(() => expect(screen.getByRole("button", { name: "Apply" }).getAttribute("aria-disabled")).toBeNull());
      fireEvent.click(screen.getByRole("button", { name: "More edit actions" }));
      fireEvent.click(menuItem("Review SQL"));
      await waitFor(() => expect(edit.applyChanges).toHaveBeenLastCalledWith("tab1", "e1", staging, false, { onReading: expect.any(Function) }));
    });
  }

  it.each([["prod", "PROD"], ["staging", "STAGE"]])("%s: one button reviews then applies, and names the environment", async (environment, word) => {
    setup({ 0: editInfo() }, "mssql", true, environment);
    await openEditing();
    const staging = stagings.get("e1:0")!;
    act(() => void staging.setCell(ex(0), 1, { value: "uno" }));
    expect(screen.queryByRole("button", { name: "Apply" })).toBeNull();
    const apply = screen.getByRole("button", { name: `Review & apply to ${word}…` });
    fireEvent.click(apply);
    expect(edit.applyChanges).toHaveBeenCalledWith("tab1", "e1", staging);
    fireEvent.click(screen.getByRole("button", { name: "More edit actions" }));
    // Kept in its place, unavailable with the reason: Apply itself reviews here.
    expect(menuItem(`Review SQL, Apply always shows the SQL on ${word}`).getAttribute("aria-disabled")).toBe("true");
  });

  // Owner's report, 2026-12-28: the focus stayed on the button, so typing after an Apply reached no cell until one was clicked.
  it.each([["mssql", "dev", "Apply"], ["pg", "dev", "Apply"], ["mssql", "prod", "Review & apply to PROD…"]] as const)(
    "Apply gives the focus to the grid before it writes, so the next edit needs no click (%s, %s)", async (engine, environment, name) => {
      setup({ 0: editInfo() }, engine, true, environment);
      await openEditing();
      const apply = () => screen.getByRole("button", { name });
      grid.focus.mockClear();
      fireEvent.click(apply());
      expect(grid.focus).not.toHaveBeenCalled(); // nothing to apply: the button keeps the focus and its reason
      act(() => void stagings.get("e1:0")!.setCell(ex(0), 1, { value: "uno" }));
      // Before the Apply: a dialog it opens gives the focus back to where it was then.
      edit.applyChanges.mockImplementationOnce(async () => {
        expect(grid.focus).toHaveBeenCalledTimes(1);
        return false;
      });
      fireEvent.click(apply());
      expect(edit.applyChanges).toHaveBeenCalledTimes(1);
      await act(async () => {});
      expect(grid.focus).toHaveBeenCalledTimes(1); // not again at its end: the user may be elsewhere by then
    });

  it("Review SQL gives the focus to the grid too", async () => {
    setup({ 0: editInfo() });
    await openEditing();
    act(() => void stagings.get("e1:0")!.setCell(ex(0), 1, { value: "uno" }));
    grid.focus.mockClear();
    fireEvent.click(screen.getByRole("button", { name: "More edit actions" }));
    fireEvent.click(menuItem("Review SQL"));
    expect(grid.focus).toHaveBeenCalledTimes(1);
    await act(async () => {});
  });

  it("Review SQL says it is preparing the SQL while it reads it, and not while its dialog is open", async () => {
    setup({ 0: editInfo() });
    await openEditing();
    act(() => void stagings.get("e1:0")!.setCell(ex(0), 1, { value: "uno" }));
    let reading!: (on: boolean) => void;
    let answer!: (ok: boolean) => void;
    // The review runs inside the Apply (one in flight per staging), which reports the SQL read.
    edit.applyChanges.mockImplementationOnce(async (...a: unknown[]) => {
      reading = (a[4] as { onReading: (on: boolean) => void }).onReading;
      return new Promise<boolean>((r) => (answer = r));
    });
    const status = () => document.querySelector("[data-q-edit-bar] [role=status].sr-only") as HTMLElement;
    fireEvent.click(screen.getByRole("button", { name: "More edit actions" }));
    fireEvent.click(menuItem("Review SQL"));
    // Nothing before the read starts (a rows-changed confirm may come first).
    await act(() => new Promise((r) => setTimeout(r, 250)));
    expect(document.querySelector("[data-q-review-preparing]")).toBeNull();
    expect(status().textContent).toBe("");
    // Shown after the spinners' 180 ms while the SQL is read from the server, in a live region mounted beforehand.
    act(() => reading(true));
    await waitFor(() => expect(document.querySelector("[data-q-review-preparing]")).toBeTruthy());
    expect(status().textContent).toBe("Preparing the SQL…");
    // The SQL arrived and the dialog opened: the wait is the user's now.
    act(() => reading(false));
    await waitFor(() => expect(document.querySelector("[data-q-review-preparing]")).toBeNull());
    expect(status().textContent).toBe("");
    await act(async () => answer(false));
    expect(edit.applyChanges).toHaveBeenCalledTimes(1);
    expect(document.querySelector("[data-q-review-preparing]")).toBeNull();
  });

  it("flags invalid values and blocks Apply", async () => {
    setup({ 0: editInfo() });
    await openEditing();
    act(() => void stagings.get("e1:0")!.setCell(ex(0), 1, { value: "waytoolong" }));
    expect(screen.getAllByText(/1 invalid/).length).toBeGreaterThan(0);
    expect(screen.getByRole("button", { name: "Apply" }).getAttribute("aria-disabled")).toBe("true");
  });

  it("waits for all rows while the result is still streaming", async () => {
    setup({ 0: editInfo() }, "mssql", false);
    await openEditing();
    expect(screen.getByText(/Editing starts when all rows have arrived/)).toBeTruthy();
    expect(screen.getByRole("button", { name: "Row" }).getAttribute("aria-disabled")).toBe("true");
  });

  it("the ⋯ menu sets the selected cells to NULL (Ctrl+0), and waits for all rows like the other items", async () => {
    setup({ 0: editInfo() });
    await openEditing();
    expect(screen.getByText(/Ctrl\+0 or Delete NULL/).getAttribute("title")).toMatch(/Typing NULL in a cell sets NULL/);
    fireEvent.click(screen.getByRole("button", { name: "More edit actions" }));
    const item = menuItem("Set selected cells to NULL");
    expect(item.getAttribute("aria-keyshortcuts")).toBe("Ctrl+0");
    fireEvent.click(item);
    expect(grid.setNull).toHaveBeenCalledTimes(1);
    cleanup();
    setup({ 0: editInfo() }, "mssql", false);
    await openEditing();
    fireEvent.click(screen.getByRole("button", { name: "More edit actions" }));
    const waiting = menuItem(/^Set selected cells to NULL/);
    expect(waiting.getAttribute("aria-disabled")).toBe("true");
    expect(waiting.getAttribute("aria-label") ?? waiting.textContent).toMatch(/Wait for all rows to arrive/);
    fireEvent.click(waiting);
    expect(grid.setNull).toHaveBeenCalledTimes(1);
  });

  it("passes staging callbacks to the grid", async () => {
    setup({ 0: editInfo() });
    await openEditing();
    const p = grid.props as { onStaged: () => void; onApply: () => void; staging: unknown };
    p.onStaged();
    expect(edit.scheduleTokens).toHaveBeenCalledWith("e1", p.staging);
    p.onApply();
    expect(edit.applyChanges).toHaveBeenCalledWith("tab1", "e1", p.staging);
  });
});

// The edit option that "often did not appear": a result whose table the cached metadata did not hold was read-only for
// good, with the reason only in a tooltip. Now the sidecar reads the metadata again and sends the final verdict
// (query.resultEdit); meanwhile the panel says it is checking, and a read-only set says why in words.
describe.each(["mssql", "pg", "mysql", "oracle", "sqlite", "duckdb"] as const)("ResultsPanel: why a result cannot be edited, and the verdict that arrives later (%s)", (engine) => {
  const STALE = "Read-only: saas.empEmployeeBasicInfo is not in this database's cached metadata";

  function setup(edits: Record<number, unknown>, sets = [ordersSet()]) {
    useProfiles.setState({ profiles: [{ id: "p1", engine, environment: "dev" } as never] });
    useExecutions.setState({ views: { e1: view("e1", { edits: edits as never }) } });
    registerExecution("e1", ...sets);
    useTabs.setState({ tabs: { tab1: tab() } });
  }
  /** A complete result set with its columns and not one row: SELECT * FROM an empty table. */
  function emptySet() {
    const rs = new (ordersSet().constructor as typeof import("../model").ArrowResultSet)(0);
    rs.setSchema(ordersSet().schema!);
    rs.finish(false);
    return rs;
  }
  const toggle = () => document.querySelector("[data-q-edit-toggle]") as HTMLButtonElement;
  const note = () => document.querySelector("[data-q-edit-note]")?.textContent;

  it("says it is checking while the metadata is read again, then offers Edit by itself", async () => {
    setup({ 0: editInfo({ editable: false, rechecking: true, reason: STALE }) });
    render(<LivePanel />);
    await screen.findByTestId("grid");
    // Not "Read-only": the answer is still coming.
    expect(screen.queryByRole("button", { name: "Read-only" })).toBeNull();
    expect(screen.queryByRole("button", { name: "Edit" })).toBeNull();
    expect(screen.getByRole("button", { name: "Checking…" })).toBe(toggle());
    expect(toggle().getAttribute("title")).toMatch(/^Checking whether these rows can be edited/);
    expect(toggle().getAttribute("aria-busy")).toBe("true");
    expect(note()).toMatch(/Checking whether these rows can be edited/);
    fireEvent.click(toggle());
    expect(toast).not.toHaveBeenCalled();
    expect((grid.props as { staging?: unknown }).staging).toBeUndefined();

    // query.resultEdit: the table is in the metadata now.
    act(() => useExecutions.getState().patch("e1", (v) => ({ edits: { ...v.edits, 0: editInfo() } })));
    expect(screen.queryByRole("button", { name: "Checking…" })).toBeNull();
    expect(note()).toBeUndefined();
    fireEvent.click(screen.getByRole("button", { name: "Edit" }));
    expect(screen.getByRole("button", { name: "Apply" })).toBeTruthy();
    expect((grid.props as { staging?: unknown }).staging).toBe(stagings.get("e1:0"));
  });

  it("a verdict that stays read-only says why: in the footer, on the lock, and when the lock is clicked", async () => {
    setup({ 0: editInfo({ editable: false, rechecking: true, reason: STALE }) });
    render(<LivePanel />);
    await screen.findByTestId("grid");
    const final = `${STALE} (checked against freshly read metadata)`;
    act(() => useExecutions.getState().patch("e1", (v) => ({ edits: { ...v.edits, 0: editInfo({ editable: false, rechecking: false, reason: final }) } })));
    const lock = screen.getByRole("button", { name: "Read-only" });
    expect(lock.getAttribute("title")).toBe(final);
    // In words on screen, with the whole sentence as its tooltip when the footer is too narrow for it.
    expect(note()).toBe(`· ${final}`);
    expect(document.querySelector("[data-q-edit-note]")!.getAttribute("title")).toBe(final);
    expect(document.querySelector("[data-q-edit-note]")!.closest("[data-q-panel-footer]")).toBeTruthy();
    fireEvent.click(lock);
    expect(toast).toHaveBeenCalledWith("info", final);
    expect(screen.queryByRole("button", { name: "Edit" })).toBeNull();
  });

  it("a result with no rows offers Edit like any other, and its first row can be added", async () => {
    setup({ 0: editInfo() }, [emptySet()]);
    render(<LivePanel />);
    await screen.findByTestId("grid");
    expect((grid.props as { rs: { rowCount: number } }).rs.rowCount).toBe(0);
    expect(note()).toBeUndefined();
    fireEvent.click(screen.getByRole("button", { name: "Edit" }));
    const staging = stagings.get("e1:0")!;
    expect((grid.props as { staging?: unknown }).staging).toBe(staging);
    expect(screen.getByRole("button", { name: "Row" }).getAttribute("aria-disabled")).toBeNull();
    act(() => {
      const index = staging.addRow();
      staging.setCell({ kind: "inserted", index }, 1, { value: "first" });
    });
    expect(staging.counts.inserts).toBe(1);
    expect(screen.getAllByText(/1 new/).length).toBeGreaterThan(0); // the tool row and the footer both count it
    expect(screen.getByRole("button", { name: "Apply" }).getAttribute("aria-disabled")).toBeNull();
  });

  it("an empty result of a table the metadata does not hold yet is checked, not refused", async () => {
    setup({ 0: editInfo({ editable: false, rechecking: true, reason: STALE }) }, [emptySet()]);
    render(<LivePanel />);
    await screen.findByTestId("grid");
    expect(screen.getByRole("button", { name: "Checking…" })).toBeTruthy();
    act(() => useExecutions.getState().patch("e1", (v) => ({ edits: { ...v.edits, 0: editInfo() } })));
    expect(screen.getByRole("button", { name: "Edit" })).toBeTruthy();
  });

  it("a result that came without any verdict says so, not a guess about the query", async () => {
    setup({});
    render(<LivePanel />);
    await screen.findByTestId("grid");
    expect(screen.getByRole("button", { name: "Read-only" }).getAttribute("title")).toBe("Read-only: no edit information came with this result — run the query again");
  });

  it("an older run, a closed session or an interrupted set is never shown as checking: no answer would enable Edit", async () => {
    setup({ 0: editInfo({ editable: false, rechecking: true, reason: STALE }) });
    const { unmount } = render(<ResultsPanel tab={tab({ sessionId: undefined })} />);
    await screen.findByTestId("grid");
    expect(screen.queryByRole("button", { name: "Checking…" })).toBeNull();
    expect(screen.getByRole("button", { name: "Read-only" }).getAttribute("title")).toBe(STALE);
    unmount();

    setup({ 0: editInfo({ editable: false, rechecking: true, reason: STALE }) }, [ordersSet(0, false)]);
    act(() => executionData.get("e1")!.finishStream());
    render(<ResultsPanel tab={tab()} />);
    await screen.findByTestId("grid");
    expect(screen.queryByRole("button", { name: "Checking…" })).toBeNull();
    expect(screen.getByRole("button", { name: "Read-only" }).getAttribute("title")).toMatch(/stopped before every row arrived/);
  });

  it("the chart view carries no edit note (Edit belongs to the grid)", async () => {
    setup({ 0: editInfo({ editable: false, reason: STALE }) });
    useTabs.setState({ tabs: { tab1: tab({ charts: { 0: { view: "chart", spec: null } } }) } });
    render(<LivePanel />);
    await screen.findByTestId("chart");
    expect(note()).toBeUndefined();
    expect(toggle()).toBeNull();
  });
});

describe.each(["mssql", "pg", "mysql", "oracle", "sqlite", "duckdb"] as const)("ResultsPanel: Go to column (%s)", (engine) => {
  beforeEach(() => {
    useProfiles.setState({ profiles: [{ id: "p1", engine, environment: "dev" } as never] });
    resetAnnouncer();
  });
  function setup(sets = [ordersSet()], over = {}) {
    useExecutions.setState({ views: { e1: view("e1", over) } });
    registerExecution("e1", ...sets);
  }
  /** order_id, refund_amount, id, refund_reason, id: a join with a duplicate name. */
  function joinSet() {
    const rs = new (ordersSet().constructor as typeof import("../model").ArrowResultSet)(0);
    const n = [1, 2];
    rs.append(makeBatch([
      { name: "order_id", type: new Int32(), values: n, meta: { "q:typeName": "int", "q:pk": "1", "q:nullable": "0" } },
      { name: "refund_amount", type: new Utf8(), values: ["1", "2"], meta: { "q:typeName": "decimal(18,2)", "q:nullable": "1" } },
      { name: "id", type: new Int32(), values: n, meta: { "q:typeName": "int", "q:fk": "dbo.c.id" } },
      { name: "refund_reason", type: new Utf8(), values: ["a", "b"], meta: { "q:typeName": "varchar", "q:nullable": "1" } },
      { name: "id", type: new Int32(), values: n, meta: { "q:typeName": "int" } },
    ]));
    rs.finish(false);
    return rs;
  }
  const button = () => screen.getByRole("button", { name: /^Go to column/ });
  const box = () => screen.getByRole("combobox", { name: "Go to column" });
  const options = () => screen.getAllByRole("option");

  it("the tools button opens an ARIA combobox over the columns; ↑/↓/Home/End move; Enter goes to the column", async () => {
    setup([joinSet()]);
    render(<LivePanel />);
    await screen.findByTestId("grid");
    expect(button().getAttribute("aria-keyshortcuts")).toBe("Control+G");
    expect(button().getAttribute("aria-haspopup")).toBe("dialog");
    fireEvent.click(button());
    expect(button().getAttribute("aria-expanded")).toBe("true");
    const dialog = screen.getByRole("dialog", { name: "Go to column" });
    expect(dialog.closest("[data-q-panel-row]")).toBeNull(); // portaled: the tools row clips
    expect(document.activeElement).toBe(box());
    const list = screen.getByRole("listbox", { name: "Columns" });
    expect(box().getAttribute("aria-expanded")).toBe("true");
    expect(box().getAttribute("aria-autocomplete")).toBe("list");
    expect(box().getAttribute("aria-controls")).toBe(list.id);
    // Each option says the type and the key / foreign key / nullable in words, and its position.
    expect(options().map((o) => o.getAttribute("aria-label"))).toEqual([
      "order_id, int · primary key, column 1 of 5",
      "refund_amount, decimal(18,2) · nullable, column 2 of 5",
      "id, int · foreign key, column 3 of 5",
      "refund_reason, varchar · nullable, column 4 of 5",
      "id, int, column 5 of 5",
    ]);
    expect(within(options()[1]).getByText("col 2 of 5")).toBeTruthy();
    const active = () => box().getAttribute("aria-activedescendant");
    expect(active()).toBe(options()[0].id);
    expect(options()[0].getAttribute("aria-selected")).toBe("true");
    fireEvent.keyDown(box(), { key: "ArrowDown" });
    expect(active()).toBe(options()[1].id);
    fireEvent.keyDown(box(), { key: "End" });
    expect(active()).toBe(options()[4].id);
    fireEvent.keyDown(box(), { key: "ArrowDown" });
    expect(active()).toBe(options()[4].id);
    fireEvent.keyDown(box(), { key: "Home" });
    fireEvent.keyDown(box(), { key: "ArrowUp" });
    expect(active()).toBe(options()[0].id);
    // Typing filters (case-insensitive substring, by match position), the match is bold, the count is read politely.
    fireEvent.change(box(), { target: { value: "REFUND" } });
    expect(options().map((o) => o.getAttribute("aria-label")?.split(",")[0])).toEqual(["refund_amount", "refund_reason"]);
    expect(within(options()[0]).getByText("refund").tagName).toBe("B");
    expect(useAnnounce.getState()).toMatchObject({ text: "2 of 5 columns match.", level: "polite" });
    fireEvent.keyDown(box(), { key: "ArrowDown" });
    fireEvent.keyDown(box(), { key: "Enter" });
    expect(grid.goTo).toHaveBeenCalledWith(3);
    expect(screen.queryByRole("dialog", { name: "Go to column" })).toBeNull();
  });

  it("a second click on the tools button or the readout closes the box (WebView2 focuses the button on mousedown)", async () => {
    setup([joinSet()]);
    render(<LivePanel />);
    await screen.findByTestId("grid");
    for (const toggle of [button, () => document.querySelector("[data-q-column-readout]") as HTMLButtonElement]) {
      fireEvent.click(toggle());
      expect(screen.getByRole("dialog", { name: "Go to column" })).toBeTruthy();
      // mousedown moves focus from the box to the toggle, then the click arrives.
      fireEvent.focusOut(box(), { relatedTarget: toggle() });
      fireEvent.click(toggle());
      expect(screen.queryByRole("dialog", { name: "Go to column" })).toBeNull();
    }
  });

  // OPEN-ITEMS 2026-12-22: Glide focuses a clicked cell again in the next frame; Ctrl+G within that frame opened the box and closed it at once.
  it("focus that the grid takes in the box's first frame goes back to the box; later it closes the box", async () => {
    const frames: FrameRequestCallback[] = [];
    const raf = vi.spyOn(window, "requestAnimationFrame").mockImplementation((f) => frames.push(f));
    try {
      setup([joinSet()]);
      render(<LivePanel />);
      const canvas = await screen.findByTestId("grid");
      canvas.tabIndex = 0;
      fireEvent.click(button());
      act(() => canvas.focus());
      await waitFor(() => expect(document.activeElement).toBe(box()));
      act(() => frames.splice(0).forEach((f) => f(0)));
      act(() => canvas.focus());
      expect(screen.queryByRole("dialog", { name: "Go to column" })).toBeNull();
      expect(document.activeElement).toBe(canvas);
    } finally {
      raf.mockRestore();
    }
  });

  it("duplicate names stay distinct by position; no match says so", async () => {
    setup([joinSet()]);
    render(<LivePanel />);
    await screen.findByTestId("grid");
    fireEvent.click(button());
    fireEvent.change(box(), { target: { value: "id" } });
    // "id" (col 3, col 5) match at 0, before order_id (at 6).
    expect(options().map((o) => o.getAttribute("aria-label"))).toEqual(["id, int · foreign key, column 3 of 5", "id, int, column 5 of 5", "order_id, int · primary key, column 1 of 5"]);
    fireEvent.keyDown(box(), { key: "ArrowDown" });
    fireEvent.keyDown(box(), { key: "Enter" });
    expect(grid.goTo).toHaveBeenCalledWith(4);
    fireEvent.click(button());
    fireEvent.change(box(), { target: { value: "zzz" } });
    expect(screen.queryAllByRole("option")).toHaveLength(0);
    expect(box().getAttribute("aria-expanded")).toBe("false");
    expect(box().getAttribute("aria-activedescendant")).toBeNull();
    expect(screen.getByRole("dialog").textContent).toMatch(/No column matches/);
    fireEvent.keyDown(box(), { key: "Enter" });
    expect(grid.goTo).toHaveBeenCalledTimes(1);
  });

  it("Esc closes the box and gives focus back to where it came from; the box is a popup of the tools row like the others", async () => {
    setup();
    render(<LivePanel />);
    await screen.findByTestId("grid");
    button().focus();
    fireEvent.click(button());
    expect(document.activeElement).toBe(box());
    fireEvent.keyDown(box(), { key: "Escape" });
    expect(screen.queryByRole("dialog", { name: "Go to column" })).toBeNull();
    expect(document.activeElement).toBe(button());
    expect(button().getAttribute("aria-expanded")).toBe("false");
    expect(openRowPopups()).toEqual(expect.arrayContaining([expect.stringMatching(/^Go to column/)]));
  });

  it("the button is hidden for a chart and for a set with one column; icon-only when narrow", async () => {
    const one = new (ordersSet().constructor as typeof import("../model").ArrowResultSet)(0);
    one.append(makeBatch([{ name: "x", type: new Int32(), values: [1] }]));
    one.finish(false);
    setup([one]);
    render(<LivePanel />);
    await screen.findByTestId("grid");
    expect(document.querySelector("[data-q-goto-column]")).toBeNull();
    cleanup();
    setup();
    useTabs.setState({ tabs: { tab1: tab({ charts: { 0: { view: "chart", spec: null } } }) } });
    render(<LivePanel />);
    await screen.findByTestId("chart");
    expect(document.querySelector("[data-q-goto-column]")).toBeNull();
    expect(document.querySelector("[data-q-column-readout]")).toBeNull(); // no grid: the footer just counts
    expect(document.querySelector("[data-q-panel-footer]")!.textContent).toMatch(/3 columns/);
    // The command says why instead of doing nothing.
    act(() => openGoToColumn("tab1"));
    expect(toast).toHaveBeenCalledWith("info", expect.stringMatching(/Show a result set as a grid/));
    expect(screen.queryByRole("dialog")).toBeNull();
    cleanup();
    setup();
    useTabs.setState({ tabs: { tab1: tab() } });
    render(<PanelWidthContext.Provider value="narrow"><LivePanel /></PanelWidthContext.Provider>);
    await screen.findByTestId("grid");
    const b = document.querySelector("[data-q-goto-column]")!;
    expect(b.getAttribute("aria-label")).toBe("Go to column");
    expect(b.textContent).toBe("");
  });

  it("the footer readout follows the grid's visible region with zero panel or grid renders, and opens the same box", async () => {
    setup([joinSet()]);
    let commits = 0;
    render(<Profiler id="panel" onRender={() => commits++}><LivePanel /></Profiler>);
    await screen.findByTestId("grid");
    const readout = document.querySelector("[data-q-column-readout]") as HTMLButtonElement;
    expect(readout.textContent).toBe("5 columns");
    expect(readout.getAttribute("aria-live")).toBeNull();
    const store = grid.props!.visibleColumns as VisibleColumnsStore;
    const rs = executionData.get("e1")!.resultSets[0];
    const before = commits;
    const gridRenders = grid.all.length;
    act(() => store.set({ owner: rs, first: 1, last: 3 }));
    await waitFor(() => expect(readout.textContent).toBe("Cols 2–4 of 5"));
    expect(commits).toBe(before);
    expect(grid.all.length).toBe(gridRenders);
    // A value another set left behind is not shown for this one.
    act(() => store.set({ owner: {}, first: 0, last: 0 }));
    await waitFor(() => expect(readout.textContent).toBe("5 columns"));
    fireEvent.click(readout);
    expect(screen.getByRole("dialog", { name: "Go to column" })).toBeTruthy();
    expect(readout.getAttribute("aria-expanded")).toBe("true");
  });

  it("focus never lands on the page: Esc with the opener gone (the palette) and Tab out of the box go to the grid", async () => {
    setup();
    render(<LivePanel />);
    await screen.findByTestId("grid");
    // The command palette's field had focus, then closed.
    const palette = document.createElement("input");
    document.body.appendChild(palette);
    palette.focus();
    act(() => openGoToColumn("tab1"));
    palette.remove();
    expect(document.activeElement).toBe(box());
    fireEvent.keyDown(box(), { key: "Escape" });
    expect(screen.queryByRole("dialog", { name: "Go to column" })).toBeNull();
    expect(grid.focus).toHaveBeenCalledTimes(1);
    // Tab: the box has one tab stop, so Tab leaves for the grid (not for what follows the portal).
    button().focus();
    fireEvent.click(button());
    const tab = fireEvent.keyDown(box(), { key: "Tab" });
    expect(tab).toBe(false); // default prevented
    expect(screen.queryByRole("dialog", { name: "Go to column" })).toBeNull();
    expect(grid.focus).toHaveBeenCalledTimes(2);
    fireEvent.click(button());
    fireEvent.keyDown(box(), { key: "Tab", shiftKey: true });
    expect(grid.focus).toHaveBeenCalledTimes(3);
    // Esc with the opener still there gives focus back to it, not the grid.
    button().focus();
    fireEvent.click(button());
    fireEvent.keyDown(box(), { key: "Escape" });
    expect(document.activeElement).toBe(button());
    expect(grid.focus).toHaveBeenCalledTimes(3);
  });

  it("the tools button is icon-only in the mid width bucket too; its label shows only when wide", async () => {
    setup();
    render(<PanelWidthContext.Provider value="mid"><LivePanel /></PanelWidthContext.Provider>);
    await screen.findByTestId("grid");
    const b = document.querySelector("[data-q-goto-column]")!;
    expect(b.getAttribute("aria-label")).toBe("Go to column");
    expect(b.getAttribute("aria-keyshortcuts")).toBe("Control+G");
    expect(b.getAttribute("title")).toBe("Go to column (Ctrl+G)");
    expect(b.textContent).toBe("");
    cleanup();
    setup();
    render(<LivePanel />);
    await screen.findByTestId("grid");
    const wideButton = document.querySelector("[data-q-goto-column]")!;
    expect(wideButton.getAttribute("aria-label")).toBeNull();
    expect(wideButton.textContent).toMatch(/^Go to column/);
  });

  it("a very wide result lists at most 200 options and says how many more there are", async () => {
    const rs = new (ordersSet().constructor as typeof import("../model").ArrowResultSet)(0);
    rs.append(makeBatch(Array.from({ length: 250 }, (_, i) => ({ name: `c${i}`, type: new Int32(), values: [i], meta: { "q:typeName": "int" } }))));
    rs.finish(false);
    setup([rs]);
    render(<LivePanel />);
    await screen.findByTestId("grid");
    fireEvent.click(button());
    expect(options()).toHaveLength(200);
    expect(screen.getByRole("dialog").querySelector("[data-q-goto-more]")!.textContent).toBe("50 more — keep typing");
    fireEvent.keyDown(box(), { key: "End" });
    expect(box().getAttribute("aria-activedescendant")).toBe(options()[199].id);
    fireEvent.change(box(), { target: { value: "c24" } });
    expect(options()).toHaveLength(11); // c24, c240–c249
    expect(screen.getByRole("dialog").querySelector("[data-q-goto-more]")).toBeNull();
  });

  it("Ctrl+G (the command) and its button open the box in edit mode too", async () => {
    setup([ordersSet()], { edits: { 0: editInfo() } });
    render(<LivePanel />);
    await screen.findByTestId("grid");
    fireEvent.click(screen.getByRole("button", { name: "Edit" }));
    fireEvent.click(document.querySelector("[data-q-goto-column]")!);
    expect(document.activeElement).toBe(box());
    fireEvent.keyDown(box(), { key: "Escape" });
    act(() => openGoToColumn("tab1"));
    fireEvent.change(box(), { target: { value: "qty" } });
    fireEvent.keyDown(box(), { key: "Enter" });
    expect(grid.goTo).toHaveBeenCalledWith(2);
    expect((grid.props as { staging?: unknown }).staging).toBeDefined();
  });
});
