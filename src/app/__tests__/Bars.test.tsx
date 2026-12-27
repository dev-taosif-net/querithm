// @vitest-environment jsdom
import { readFileSync } from "node:fs";
import { join } from "node:path";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { act, cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import "./domPolyfills";

const h = vi.hoisted(() => ({
  a: { cancelQuery: vi.fn(), isRunStarting: vi.fn(() => false), newQueryTab: vi.fn(), runQuery: vi.fn(), showPlan: vi.fn(), txAction: vi.fn() },
  cmd: {} as Record<string, ReturnType<typeof vi.fn>>,
  scope: { showRunScope: vi.fn(), showCommentScope: vi.fn(), clearRunScope: vi.fn() },
}));
vi.mock("../actions", () => h.a);
vi.mock("../commands", () => {
  const keys: Record<string, string[]> = {
    "query.run": ["F5", "Ctrl+Enter"], "query.runStatement": ["Ctrl+Shift+Enter"], "query.cancel": ["Alt+Pause"], "query.estimatedPlan": ["Ctrl+L"],
    "query.toggleActualPlan": ["Ctrl+M"], "tab.new": ["Ctrl+N"], "file.open": ["Ctrl+O"], "tab.reopenClosed": ["Ctrl+Shift+T"],
    "palette.connections": ["Ctrl+Shift+U"], "palette.databases": ["Ctrl+U"], "palette.objects": ["Ctrl+T"], "view.history": ["Ctrl+H"],
    "view.settings": ["Ctrl+,"], "nav.back": ["Alt+Left"], "nav.forward": ["Alt+Right"], "editor.toggleComment": ["Ctrl+/"],
    "editor.blockComment": ["Shift+Alt+A"], "editor.statementComment": ["Ctrl+Alt+/"], "query.format": ["Ctrl+Shift+F"],
    "editor.comment": ["Ctrl+K Ctrl+C"], "editor.uncomment": ["Ctrl+K Ctrl+U"],
    "editor.sectionComment": [], "editor.docHeaderComment": [], "editor.convertComment": [], "editor.stripComments": [],
  };
  return {
    displayKeys: (k: string) => k,
    commands: Object.entries(keys).map(([id, k]) => ({ id, keys: k, run: (h.cmd[id] = vi.fn()) })),
    keysFor: (c: { keys?: string[] }) => c.keys ?? [],
  };
});
const nav = vi.hoisted(() => ({ goBack: vi.fn(), goForward: vi.fn() }));
vi.mock("../navigation", async () => {
  const { create } = await import("zustand");
  return { ...nav, useNav: create(() => ({ canBack: false, canForward: false })) };
});
vi.mock("../../editor/runScope", () => h.scope);
vi.mock("../../results/MessagesPanel", () => ({ fmtMs: (ms?: number | null) => (ms == null ? "—" : `${ms} ms`) }));
const files = vi.hoisted(() => ({ repickFile: vi.fn(async () => true) }));
vi.mock("../../connections/fileAccess", () => files);

import { LONG_TX_MS, SWAP_GUARD_MS, TopBar } from "../TopBar";
import { StatusBar } from "../StatusBar";
import { Logo } from "../Logo";
import { useEngineStatus } from "../engineStatus";
import { useTabs } from "../../store/tabs";
import { useUi } from "../../store/ui";
import { useProfiles } from "../../store/profiles";
import { useExecutions } from "../../store/executions";
import { useConnections } from "../../store/connections";
import { useDiag } from "../../store/diag";
import { executionData } from "../../results/model";
import { planRefusal } from "../runRefusal";
import { busySource, resetBusy, trackBusy, txBusyKey, TX_BUSY } from "../busy";
import { useSelectionScope } from "../../editor/selectionScopeStore";
import { defaultSettings, useSettings } from "../../store/settings";
import { ENGINE_LIST, engineTraits } from "../../engines";
import { ENGINE_RUN_CAPS } from "../../testing/engineToolCaps";

const defaultMaxRows = defaultSettings.maxRows;

const ms: any = { id: "ms1", name: "Sales", engine: "mssql", environment: "dev", auth: "windows" };
const pg: any = { id: "pg1", name: "Analytics", engine: "pg", environment: "prod", auth: "trust", color: "#ff0000" };
const base = { txState: "none", busy: false, dirty: false, executions: [], bottomTab: "results", bottomOpen: true, bottomSize: 0.35, actualPlan: false };
function setTab(extra: any = {}) {
  useTabs.setState({ tabs: { t1: { ...base, id: "t1", title: "one.sql", profileId: "ms1", database: "Sales", ...extra } as any }, order: ["t1"], activeId: "t1", mru: ["t1"], lastBinding: undefined });
}
const view = (state: string, extra: any = {}) =>
  useExecutions.setState({ views: { e1: { id: "e1", tabId: "t1", sessionId: "s", state, startedAt: Date.now(), resultSetCount: 0, truncated: false, messages: [], statistics: [], plans: [], sql: "", lineOffset: 1, ...extra } as any } });
const connect = vi.fn(async () => true);

beforeEach(() => {
  vi.clearAllMocks();
  useUi.setState({ palette: null, dialogs: [] });
  useProfiles.setState({ profiles: [ms, pg], groups: [] });
  useConnections.setState({ disconnected: {}, servers: {}, connect } as any);
  useExecutions.setState({ views: {} });
  useDiag.setState({ debugs: {} } as any);
  executionData.clear();
  useEngineStatus.setState({ state: "running" } as any);
  useSelectionScope.setState({ byTab: {} });
  setTab();
});
afterEach(() => { cleanup(); vi.useRealTimers(); vi.restoreAllMocks(); });

const btn = (name: string | RegExp) => screen.getByRole("button", { name });
const run = () => btn(/^(Run|Continue|Cancel)/);
const unavailable = (el: HTMLElement) => expect(el).toHaveAttribute("aria-disabled", "true");
const available = (el: HTMLElement) => expect(el).not.toHaveAttribute("aria-disabled");

describe("TopBar: brand and navigation", () => {
  it("keeps the logo and the Querithm wordmark", () => {
    render(<TopBar />);
    expect(screen.getByText("Querithm")).toBeInTheDocument();
  });

  it("go back / go forward are unavailable until there is history; clicks go back and forward; tooltips show the shortcut", async () => {
    const { useNav } = await import("../navigation");
    render(<TopBar />);
    unavailable(btn("Go back"));
    unavailable(btn("Go forward"));
    await userEvent.click(btn("Go back"));
    expect(nav.goBack).not.toHaveBeenCalled();
    expect(btn("Go back").getAttribute("title")).toBe("Go back (Alt+Left)");
    act(() => useNav.setState({ canBack: true, canForward: true }));
    await userEvent.click(btn("Go back"));
    await userEvent.click(btn("Go forward"));
    expect(nav.goBack).toHaveBeenCalledTimes(1);
    expect(nav.goForward).toHaveBeenCalledTimes(1);
  });

  it("New query opens a tab; its menu opens one on another connection, a file, or a closed tab", async () => {
    const user = userEvent.setup();
    render(<TopBar />);
    await user.click(btn("New query"));
    expect(h.a.newQueryTab).toHaveBeenCalledTimes(1);
    await user.click(btn("More ways to open a query"));
    await user.click(screen.getByRole("menuitem", { name: /New query on another connection/ }));
    expect(h.a.newQueryTab).toHaveBeenCalledTimes(2);
    expect(useUi.getState().palette).toEqual({ mode: "connections" });
    await user.click(btn("More ways to open a query"));
    await user.click(screen.getByRole("menuitem", { name: /Open SQL file/ }));
    await user.click(btn("More ways to open a query"));
    await user.click(screen.getByRole("menuitem", { name: /Reopen closed tab/ }));
    expect(h.cmd["file.open"]).toHaveBeenCalledTimes(1);
    expect(h.cmd["tab.reopenClosed"]).toHaveBeenCalledTimes(1);
  });

  it("the plan button reads Plan and the begin-transaction button reads Tx; each accessible name contains its visible label", () => {
    render(<TopBar />);
    expect(btn(/^Plan:/)).toHaveTextContent(/^Plan$/);
    expect(btn("Begin transaction (Tx)")).toHaveTextContent(/^Tx$/);
    expect(screen.queryByText("Explain")).toBeNull();
    expect(screen.queryByText("Begin Tx")).toBeNull();
  });

  it("New query is a bordered button with a text label and no plus icon", () => {
    render(<TopBar />);
    const face = btn("New query");
    expect(face.querySelector("svg")).toBeNull();
    expect(face).toHaveTextContent("New query");
    expect(face.parentElement?.className).toMatch(/\bborder\b/);
  });

  it("has a Comment split button with the Commented Lines icon in the Query toolbar, Shift+click block accelerator, dropdown actions, and statement preview", async () => {
    const user = userEvent.setup();
    render(<TopBar />);
    const commentBtn = btn("Toggle line comment (Ctrl+/)");
    const caretBtn = btn("Comment options");
    expect(commentBtn.querySelector("svg")).not.toBeNull();
    expect(commentBtn).toHaveAttribute("title", "Toggle line comment (Ctrl+/) · Shift+click for block (Shift+Alt+A)");
    expect(commentBtn).toHaveAttribute("aria-keyshortcuts", "Ctrl+/");
    expect(caretBtn).toHaveAttribute("title", "Comment options");
    expect(screen.getByRole("toolbar", { name: "Query" })).toContainElement(commentBtn);
    expect(screen.getByRole("toolbar", { name: "App" })).not.toContainElement(commentBtn);
    await user.click(commentBtn);
    expect(h.cmd["editor.toggleComment"]).toHaveBeenCalledTimes(1);
    expect(h.cmd["editor.blockComment"]).not.toHaveBeenCalled();

    // Shift+click on the face runs Toggle block comment directly and suppresses stray mouseDown text selection.
    const shiftDown = new MouseEvent("mousedown", { bubbles: true, cancelable: true, shiftKey: true });
    commentBtn.dispatchEvent(shiftDown);
    expect(shiftDown.defaultPrevented).toBe(true);
    fireEvent.click(commentBtn, { shiftKey: true });
    expect(h.cmd["editor.blockComment"]).toHaveBeenCalledTimes(1);
    expect(h.cmd["editor.toggleComment"]).toHaveBeenCalledTimes(1);

    // Open the split-button dropdown and verify bold default face item, Shift+click hint, and statement preview + actions.
    await user.click(caretBtn);
    const menu = screen.getByRole("menu", { name: "Comments" });
    const lineItem = within(menu).getByRole("menuitem", { name: "Toggle line comment" });
    expect(lineItem.className).toMatch(/font-semibold/);
    const blockItem = within(menu).getByRole("menuitem", { name: "Toggle block comment, Shift+click" });
    expect(blockItem).toHaveAttribute("aria-keyshortcuts", "Shift+Alt+A");
    const stmtItem = within(menu).getByRole("menuitem", { name: /Toggle current statement/i });
    await user.hover(stmtItem);
    expect(h.scope.showCommentScope).toHaveBeenCalledWith("t1");
    h.scope.clearRunScope.mockClear();
    await user.click(stmtItem);
    expect(h.scope.clearRunScope).toHaveBeenCalled();
    expect(h.cmd["editor.statementComment"]).toHaveBeenCalledTimes(1);

    // Dismissing the menu with Escape while hovering clears the statement preview.
    h.scope.clearRunScope.mockClear();
    await user.click(caretBtn);
    const menu2 = screen.getByRole("menu", { name: "Comments" });
    await user.hover(within(menu2).getByRole("menuitem", { name: /Toggle current statement/i }));
    await user.keyboard("{Escape}");
    expect(h.scope.clearRunScope).toHaveBeenCalled();

    cleanup();
    h.cmd["editor.toggleComment"].mockClear();
    h.cmd["editor.blockComment"].mockClear();
    setTab({ readOnly: true });
    render(<TopBar />);
    unavailable(btn("Toggle line comment (Ctrl+/)"));
    unavailable(btn("Comment options"));
    expect(btn("Toggle line comment (Ctrl+/)")).toHaveAttribute("title", "This tab is read-only");
    fireEvent.click(btn("Toggle line comment (Ctrl+/)"), { shiftKey: true });
    expect(h.cmd["editor.blockComment"]).not.toHaveBeenCalled();

    cleanup();
    useTabs.setState({ tabs: {}, order: [], activeId: undefined });
    render(<TopBar />);
    unavailable(btn("Toggle line comment (Ctrl+/)"));
    unavailable(btn("Comment options"));
    await user.click(btn("Toggle line comment (Ctrl+/)"));
    fireEvent.click(btn("Toggle line comment (Ctrl+/)"), { shiftKey: true });
    expect(h.cmd["editor.toggleComment"]).not.toHaveBeenCalled();
    expect(h.cmd["editor.blockComment"]).not.toHaveBeenCalled();
  });
});

describe("TopBar: launch strip", () => {
  it.each([
    ["ms1", "DEV", "Run on DEV Sales › Sales (F5)"],
    ["pg1", "PROD", "Run on PROD Analytics › Sales (F5)"],
  ])("names the run target on %s: environment label, connection › database", (pid, env, title) => {
    setTab({ profileId: pid });
    render(<TopBar />);
    expect(screen.getByText(env)).toBeInTheDocument();
    expect(run()).toHaveAttribute("title", title);
    expect(screen.getByRole("img", { name: pid === "pg1" ? "PostgreSQL" : "Microsoft SQL Server" })).toBeInTheDocument();
  });

  it("an engine this build does not know: the top bar and the status bar draw the neutral mark, not the placeholder's", () => {
    useProfiles.setState({ profiles: [{ ...ms, unknownEngine: true, unsupported: "newer" }, pg], groups: [] });
    render(<><TopBar /><StatusBar /></>);
    expect(screen.getAllByRole("img", { name: "Unknown engine" })).toHaveLength(2);
    expect(screen.queryByRole("img", { name: "Microsoft SQL Server" })).toBeNull();
  });

  it("only prod gets the solid badge (keyed on the environment, filled from its own color); others an outlined label", () => {
    setTab({ profileId: "pg1" });
    const { unmount } = render(<TopBar />);
    expect(screen.getByText("PROD").style.background).not.toBe("");
    unmount();
    setTab({ profileId: "ms1" });
    render(<TopBar />);
    const dev = screen.getByText("DEV");
    expect(dev.style.background).toBe("");
    expect(dev.style.borderColor).not.toBe("");
  });

  it("every environment badge has one fixed width and PROD carries no icon, so switching environments never moves the names", () => {
    setTab({ profileId: "pg1" });
    const { unmount } = render(<TopBar />);
    const prodBadge = screen.getByText("PROD");
    expect(prodBadge.querySelector("svg")).toBeNull();
    const prodWidth = prodBadge.className.match(/\bw-\[\d+px\]/)?.[0];
    expect(prodWidth).toBe("w-[44px]");
    unmount();
    setTab({ profileId: "ms1" });
    render(<TopBar />);
    expect(screen.getByText("DEV").className).toMatch(/\bw-\[44px\]/);
  });

  it("connection and database are two buttons: the connections palette and the databases palette", async () => {
    const user = userEvent.setup();
    render(<TopBar />);
    await user.click(btn("Change connection, now DEV Sales"));
    expect(useUi.getState().palette).toEqual({ mode: "connections" });
    await user.click(btn("Change database, now Sales"));
    expect(useUi.getState().palette).toEqual({ mode: "databases" });
    expect(btn("Change database, now Sales")).toHaveAttribute("title", "Change database: Sales (Ctrl+U)");
    expect(btn("Change connection, now DEV Sales")).toHaveAttribute("title", "Change connection: Sales (Ctrl+Shift+U)");
  });

  it("a long server name never hides the database: the profile name gives way first, the database name truncates only past its floor", () => {
    const longServer = "reporting-warehouse-replica-eu-west-2";
    const longDb = "customer_lifetime_value_snapshots_2026";
    useProfiles.setState({ profiles: [{ ...ms, name: longServer }, pg], groups: [] });
    setTab({ database: longDb });
    render(<TopBar />);
    const server = screen.getByTestId("strip-server");
    const db = screen.getByTestId("strip-database");
    expect(server).toHaveTextContent(longServer);
    expect(db).toHaveTextContent(longDb);
    // Never hidden at a breakpoint (the old `hidden xl:inline` dropped the server name below 1280 px).
    for (const el of [server, db]) {
      expect(el.className).not.toMatch(/(^|\s)hidden(\s|$)/);
      expect(el.className).toMatch(/\btruncate\b/);
    }
    // The profile name is what people read to know where they are: 12 px, weight 500, full text colour (owner 2026-12-21).
    expect(server.className).toMatch(/text-\[12px\]/);
    expect(server.className).toMatch(/\bfont-medium\b/);
    expect(server.className).toMatch(/\btext-fg\b/);
    expect(server.className).toMatch(/min-w-\[3ch\]/);
    // It shrinks 1000 times as fast as the database name, down to its floor (badge, logo, 3ch); the database then.
    const serverBtn = btn(new RegExp(`Change connection, now DEV ${longServer}`));
    const dbBtn = btn(`Change database, now ${longDb}`);
    expect(serverBtn.className).toMatch(/flex-\[0_1000_auto\]/);
    expect(serverBtn.className).toMatch(/!min-w-\[94px\]/);
    expect(dbBtn.className).toMatch(/flex-\[0_1_auto\]/);
    expect(dbBtn.className).toMatch(/min-w-\[52px\]/);
    // No chevron after the database name: that width goes to the name.
    expect(dbBtn.querySelector("svg")).toBeNull();
    // Full names stay readable in the tooltips.
    expect(serverBtn).toHaveAttribute("title", `Change connection: ${longServer} (Ctrl+Shift+U)`);
    expect(dbBtn).toHaveAttribute("title", `Change database: ${longDb} (Ctrl+U)`);
  });

  it("the strip has the width Run's F5 text gave up: 325 / 285 / 223 / 202 px; the one-row layout keeps 178 px below 1100", () => {
    render(<TopBar layout="row2" />);
    const names = () => screen.getByTestId("strip-server").closest("button")!.parentElement!.className.split(" ");
    for (const w of ["w-[223px]", "min-[1280px]:w-[285px]", "min-[1440px]:w-[325px]", "max-[1100px]:w-[202px]"]) expect(names()).toContain(w);
    cleanup();
    render(<TopBar />);
    for (const w of ["w-[223px]", "min-[1280px]:w-[285px]", "min-[1440px]:w-[325px]", "max-[1100px]:w-[178px]"]) expect(names()).toContain(w);
  });

  it("a lost connection's Reconnect takes the engine logo's place, so both names keep their room", () => {
    useConnections.setState({ servers: { ms1: { profileId: "ms1", status: "error", databases: [] } } } as any);
    render(<TopBar />);
    expect(screen.getByRole("img", { name: "Microsoft SQL Server" }).parentElement?.className).toMatch(/(^|\s)hidden(\s|$)/);
    expect(screen.getByTestId("strip-server")).toHaveTextContent("Sales");
    expect(screen.getByTestId("strip-database")).toHaveTextContent("Sales");
  });

  it("shows (default) for a tab without a database", () => {
    setTab({ database: undefined });
    render(<TopBar />);
    expect(btn("Change database, now (default)")).toHaveTextContent("(default)");
  });

  it("a tab without a connection offers Connect…; Run stays available and asks for one (query.run does)", async () => {
    const user = userEvent.setup();
    setTab({ profileId: undefined, database: undefined });
    render(<TopBar />);
    await user.click(btn("Connect…"));
    expect(useUi.getState().palette).toEqual({ mode: "connections" });
    available(run());
    await user.click(run());
    expect(h.cmd["query.run"]).toHaveBeenCalledTimes(1);
  });

  it("without any tab Run, Explain and Begin Tx are unavailable, stay focusable, and do nothing", async () => {
    const user = userEvent.setup();
    useTabs.setState({ tabs: {}, order: [], activeId: undefined });
    render(<TopBar />);
    for (const el of [run(), btn(/^Plan:/), btn("Begin transaction (Tx)")]) {
      unavailable(el);
      expect(el).not.toBeDisabled();
      await user.click(el);
    }
    expect(h.cmd["query.run"]).not.toHaveBeenCalled();
    expect(h.a.showPlan).not.toHaveBeenCalled();
    expect(h.a.txAction).not.toHaveBeenCalled();
  });

  it("with every tab closed it keeps the last tab's server and database; Run, Plan and Tx wait for a query", async () => {
    const user = userEvent.setup();
    useTabs.setState({ tabs: {}, order: [], activeId: undefined, mru: [], lastBinding: { profileId: "pg1", database: "reports" } });
    render(<TopBar />);
    expect(screen.getByTestId("strip-server")).toHaveTextContent("Analytics");
    expect(screen.getByTestId("strip-database")).toHaveTextContent("reports");
    expect(screen.getByText("PROD")).toBeInTheDocument();
    expect(screen.queryByText("Connect…")).toBeNull();
    expect(btn(/Change connection, now PROD Analytics/)).toHaveAttribute("title", "New queries open on Analytics. Choose another connection (Ctrl+Shift+U)");
    expect(btn("Change database, now reports")).toHaveAttribute("title", "New queries open in reports. Choose another database (Ctrl+U)");
    expect(run()).toHaveAttribute("aria-label", "Run (open a query first)");
    for (const el of [run(), btn(/^Plan:/), btn("Begin transaction (Tx)")]) unavailable(el);
    expect(btn("Begin transaction (Tx)")).toHaveAttribute("title", "Open a query first");
    await user.click(btn("Change database, now reports"));
    expect(useUi.getState().palette).toEqual({ mode: "databases" });
    await user.click(btn(/Change connection, now PROD Analytics/));
    expect(useUi.getState().palette).toEqual({ mode: "connections" });
  });

  it("with every tab closed, a server the user disconnected since, or a deleted profile, shows Connect…, which works without a tab", async () => {
    const user = userEvent.setup();
    useTabs.setState({ tabs: {}, order: [], activeId: undefined, mru: [], lastBinding: { profileId: "ms1", database: "Sales" } });
    useConnections.setState({ disconnected: { ms1: true } });
    const { unmount } = render(<TopBar />);
    expect(screen.queryByTestId("strip-server")).toBeNull();
    available(btn("Connect…"));
    await user.click(btn("Connect…"));
    expect(useUi.getState().palette).toEqual({ mode: "connections" });
    unmount();
    useConnections.setState({ disconnected: {} });
    useTabs.setState({ lastBinding: { profileId: "gone", database: "x" } });
    render(<TopBar />);
    expect(btn("Connect…")).toBeInTheDocument();
  });

  it("the active tab's connection, not the last one, while a tab is in front", () => {
    useTabs.setState({ lastBinding: { profileId: "pg1", database: "reports" } });
    render(<TopBar />);
    expect(screen.getByTestId("strip-server")).toHaveTextContent("Sales");
    expect(screen.getByTestId("strip-database")).toHaveTextContent("Sales");
  });

  it("a server the user disconnected keeps its names and says so; Begin Tx waits for a reconnect", () => {
    useConnections.setState({ disconnected: { ms1: true } });
    render(<TopBar />);
    expect(btn(/Change connection, now DEV Sales, disconnected/)).toBeInTheDocument();
    expect(btn("Change database, now Sales").getAttribute("title")).toMatch(/Disconnected: running asks before reconnecting/);
    unavailable(btn("Begin transaction (Tx)"));
  });

  it("a lost connection offers Reconnect, which reconnects that server", async () => {
    useConnections.setState({ servers: { ms1: { profileId: "ms1", status: "error", databases: [] } } } as any);
    render(<TopBar />);
    expect(btn(/connection lost/)).toBeInTheDocument();
    await userEvent.setup().click(btn("Connection lost. Reconnect"));
    expect(connect).toHaveBeenCalledWith("ms1");
    unavailable(btn("Begin transaction (Tx)"));
  });
});

describe("TopBar: Run", () => {
  it("runs through the query.run command, like F5 (so it also continues a paused debugger), never runQuery directly", async () => {
    render(<TopBar />);
    await userEvent.setup().click(run());
    expect(h.cmd["query.run"]).toHaveBeenCalledTimes(1);
    expect(h.a.runQuery).not.toHaveBeenCalled();
  });

  it("while the debugger is paused it reads Continue and still runs query.run", async () => {
    setTab({ debugId: "d1" });
    useDiag.setState({ debugs: { d1: { state: "paused" } } } as any);
    render(<TopBar />);
    expect(run()).toHaveAccessibleName("Continue debugging");
    expect(run()).toHaveTextContent(/^Continue/);
    await userEvent.setup().click(run());
    expect(h.cmd["query.run"]).toHaveBeenCalledTimes(1);
  });

  it.each([
    ["a busy tab", () => setTab({ busy: true })],
    ["a running execution", () => { setTab({ activeExecutionId: "e1" }); view("running"); }],
    ["a streaming execution", () => { setTab({ activeExecutionId: "e1" }); view("streaming"); }],
  ])("%s turns Run into Cancel in the same slot; Cancel cancels; the run menu and Begin Tx are unavailable", async (_n, arrange) => {
    arrange();
    render(<TopBar />);
    expect(run()).toHaveTextContent(/^Cancel$/);
    unavailable(btn("More ways to run"));
    unavailable(btn("Begin transaction (Tx)"));
    await userEvent.setup().click(run());
    expect(h.a.cancelQuery).toHaveBeenCalledWith("t1");
  });

  it("a finished execution shows Run again", () => {
    setTab({ activeExecutionId: "e1" });
    view("done");
    render(<TopBar />);
    expect(run()).toHaveTextContent(/^Run/);
  });

  it("a click right after Run became Cancel is ignored (a double-click must not cancel); a keyboard press and a later click are not", () => {
    let now = 1000;
    vi.spyOn(performance, "now").mockImplementation(() => now);
    setTab({ activeExecutionId: "e1" });
    view("done");
    render(<TopBar />);
    act(() => view("running"));
    fireEvent.click(run(), { detail: 1 });
    expect(h.a.cancelQuery).not.toHaveBeenCalled();
    fireEvent.click(run(), { detail: 0 }); // Enter / Space
    expect(h.a.cancelQuery).toHaveBeenCalledTimes(1);
    now += SWAP_GUARD_MS + 1;
    fireEvent.click(run(), { detail: 1 });
    expect(h.a.cancelQuery).toHaveBeenCalledTimes(2);
  });

  it("the same element stays across Run ↔ Cancel, so keyboard focus survives the swap", () => {
    setTab({ activeExecutionId: "e1" });
    view("done");
    render(<TopBar />);
    const el = run();
    el.focus();
    act(() => view("running"));
    expect(run()).toBe(el);
    expect(document.activeElement).toBe(el);
  });

  it("hovering or focusing Run previews what it runs; leaving clears it; nothing is previewed while running", () => {
    render(<TopBar />);
    fireEvent.pointerEnter(run());
    expect(h.scope.showRunScope).toHaveBeenLastCalledWith("t1", "auto");
    fireEvent.pointerLeave(run());
    expect(h.scope.clearRunScope).toHaveBeenCalled();
    cleanup();
    vi.clearAllMocks();
    setTab({ busy: true });
    render(<TopBar />);
    fireEvent.pointerEnter(run());
    expect(h.scope.showRunScope).not.toHaveBeenCalled();
  });

  // Owner report 2026-12-20, review: a Production or destructive confirmation hands focus back to Run when it closes,
  // before the run is busy; the mark must not come back over what is being run.
  it("nothing is marked while the tab's run is starting, its confirmations included", () => {
    h.a.isRunStarting.mockReturnValue(true);
    try {
      render(<TopBar />);
      for (const point of [() => run().focus(), () => fireEvent.pointerEnter(run())]) {
        h.scope.clearRunScope.mockClear(); // the bar clears once as it mounts
        point();
        expect(h.scope.clearRunScope).toHaveBeenCalled();
      }
      expect(h.scope.showRunScope).not.toHaveBeenCalled();
      expect(h.a.isRunStarting).toHaveBeenCalledWith("t1");
    } finally {
      h.a.isRunStarting.mockReturnValue(false);
    }
  });

  it("another tab that comes to the front ends the mark: its editor can be in another group", () => {
    render(<TopBar />);
    fireEvent.pointerEnter(run());
    h.scope.clearRunScope.mockClear();
    act(() => useTabs.setState((s) => ({ tabs: { ...s.tabs, t9: { ...s.tabs.t1, id: "t9" } }, order: [...s.order, "t9"], activeId: "t9" })));
    expect(h.scope.clearRunScope).toHaveBeenCalled();
  });

  it("a run that starts while the mark shows ends it", () => {
    render(<TopBar />);
    fireEvent.pointerEnter(run());
    h.scope.clearRunScope.mockClear();
    act(() => setTab({ busy: true }));
    expect(h.scope.clearRunScope).toHaveBeenCalled();
  });

  it.each([
    ["ms1", "Run with actual plan", "runs the query"],
    ["pg1", "Explain analyze…", "runs, asks first"],
  ])("Run ▾ on %s: current statement (previewed), and the engine's actual plan", async (pid, actual, detail) => {
    const user = userEvent.setup();
    setTab({ profileId: pid });
    render(<TopBar />);
    await user.click(btn("More ways to run"));
    const menu = screen.getByRole("menu", { name: "Run" });
    const statement = within(menu).getByRole("menuitem", { name: /Run current statement/ });
    fireEvent.pointerEnter(statement);
    expect(h.scope.showRunScope).toHaveBeenLastCalledWith("t1", "statement");
    expect(within(menu).getByText(new RegExp(detail))).toBeInTheDocument();
    await user.click(statement);
    expect(h.cmd["query.runStatement"]).toHaveBeenCalledTimes(1);
    await user.click(btn("More ways to run"));
    await user.click(screen.getByRole("menuitem", { name: new RegExp(actual) }));
    expect(h.a.showPlan).toHaveBeenCalledWith("t1", "actual");
  });
});

describe("TopBar: Explain", () => {
  it("shows the estimated plan on both engines and needs a connection", async () => {
    const user = userEvent.setup();
    for (const pid of ["ms1", "pg1"]) {
      setTab({ profileId: pid });
      const { unmount } = render(<TopBar />);
      await user.click(btn(/^Plan:/));
      expect(h.a.showPlan).toHaveBeenLastCalledWith("t1", "estimated");
      unmount();
    }
    h.a.showPlan.mockClear();
    setTab({ profileId: undefined });
    render(<TopBar />);
    unavailable(btn(/^Plan:/));
    await user.click(btn(/^Plan:/));
    expect(h.a.showPlan).not.toHaveBeenCalled();
  });

  it("SQL Server: Explain ▾ toggles Include actual plan; Run then reads +plan and its name says so", async () => {
    const user = userEvent.setup();
    render(<TopBar />);
    await user.click(btn("Plan options"));
    const toggle = screen.getByRole("menuitemcheckbox", { name: /Include actual plan on every run/ });
    expect(toggle).toHaveAttribute("aria-checked", "false");
    await user.click(toggle);
    expect(useTabs.getState().tabs.t1.actualPlan).toBe(true);
    expect(run()).toHaveTextContent("+plan");
    expect(run()).toHaveAccessibleName(/with actual plan/);
    expect(btn(/^Plan:/)).toHaveAccessibleName(/Actual plan on/);
    await user.click(btn("Plan options"));
    await user.click(screen.getByRole("menuitem", { name: /Actual plan/ }));
    expect(h.a.showPlan).toHaveBeenCalledWith("t1", "actual");
  });

  it("PostgreSQL: the menu says Explain / Explain analyze…; the actual-plan toggle is unavailable and says why", async () => {
    const user = userEvent.setup();
    setTab({ profileId: "pg1", actualPlan: true });
    render(<TopBar />);
    expect(run()).not.toHaveTextContent("+plan"); // the flag only applies to SQL Server
    await user.click(btn("Plan options"));
    expect(screen.getByRole("menuitem", { name: "Explain, doesn't run" })).toBeInTheDocument();
    const toggle = screen.getByRole("menuitemcheckbox");
    unavailable(toggle);
    expect(toggle).toHaveTextContent("SQL Server only");
    await user.click(toggle);
    expect(useTabs.getState().tabs.t1.actualPlan).toBe(true);
  });
});

describe.each<[string, string]>([["sqlite", "SQLite"]])("TopBar: Explain on %s (estimated plan only)", (engine, name) => {
  it("Explain shows the estimated plan; actual plans and the per-run toggle are unavailable with the reason", async () => {
    const user = userEvent.setup();
    useProfiles.setState({ profiles: [ms, pg, { id: "x1", name: "X", engine, environment: "dev", auth: "none" } as any], groups: [] });
    setTab({ profileId: "x1", actualPlan: true });
    render(<TopBar />);
    expect(run()).not.toHaveTextContent("+plan");
    await user.click(btn("Plan options"));
    expect(screen.getByRole("menuitem", { name: "Explain, doesn't run" })).toBeInTheDocument();
    const actual = screen.getByRole("menuitem", { name: /^Actual plan/ });
    unavailable(actual);
    expect(actual).toHaveAccessibleName(new RegExp(`${name} shows the estimated plan only`));
    await user.click(actual);
    expect(h.a.showPlan).not.toHaveBeenCalled();
    unavailable(screen.getByRole("menuitemcheckbox"));
    await user.keyboard("{Escape}");
    await user.click(btn("More ways to run"));
    unavailable(screen.getByRole("menuitem", { name: /Run with actual plan/ }));
  });
});

describe("TopBar: Plan and Tx follow what the server reports", () => {
  const connected = (id: string, caps: object, extra: object = {}) =>
    useConnections.setState({ servers: { [id]: { profileId: id, status: "connected", sessionId: "s", databases: [], database: "Sales", caps, ...extra } } } as any);
  const onEngine = (engine: string, caps: object) => {
    useProfiles.setState({ profiles: [ms, pg, { id: "x1", name: "X", engine, environment: "dev", auth: "none" } as any], groups: [] });
    setTab({ profileId: "x1" });
    connected("x1", caps);
  };

  it.each(ENGINE_LIST)("%s: Tx is greyed with the sidecar's reason where the server holds no transactions, else it begins one", async (engine) => {
    const caps = ENGINE_RUN_CAPS[engine];
    onEngine(engine, caps);
    render(<TopBar />);
    const tx = btn("Begin transaction (Tx)");
    await userEvent.setup().click(tx);
    if (caps.transactions.available) {
      available(tx);
      expect(h.a.txAction).toHaveBeenCalledWith("t1", "begin");
    } else {
      unavailable(tx);
      expect(tx).toHaveAttribute("title", caps.transactions.reason);
      expect(h.a.txAction).not.toHaveBeenCalled();
    }
  });

  it.each(ENGINE_LIST)("%s: the database button says what the engine calls it", (engine) => {
    onEngine(engine, ENGINE_RUN_CAPS[engine]);
    render(<TopBar />);
    const noun = engine === "cassandra" ? "keyspace" : "database";
    expect(btn(`Change ${noun}, now Sales`)).toHaveAttribute("title", `Change ${noun}: Sales (Ctrl+U)`);
  });

  it("ClickHouse and Cassandra are the engines whose Tx is greyed; the reason stays while a query runs", () => {
    expect(ENGINE_LIST.filter((e) => !ENGINE_RUN_CAPS[e].transactions.available)).toEqual(["clickHouse", "cassandra"]);
    onEngine("clickHouse", ENGINE_RUN_CAPS.clickHouse);
    setTab({ profileId: "x1", busy: true });
    render(<TopBar />);
    expect(btn("Begin transaction (Tx)")).toHaveAttribute("title", ENGINE_RUN_CAPS.clickHouse.transactions.reason);
  });

  it("before the server has said what it can do, Tx and Plan work: the sidecar refuses by itself", () => {
    onEngine("clickHouse", {});
    render(<TopBar />);
    available(btn("Begin transaction (Tx)"));
    available(btn(/^Plan:/));
  });

  it("in a notebook the reason names the notebook's own Tracing switch, not the Messages it does not have", () => {
    for (const mode of ["estimated", "actual"] as const) {
      expect(planRefusal({}, "cassandra", { profileId: "x1", notebook: true }, mode)).toBe("Cassandra has no EXPLAIN, so there is no query plan to show. Turn on Tracing in the notebook's toolbar to see what a query did.");
      expect(planRefusal({}, "pg", { profileId: "x1", notebook: true }, mode)).toBe("Plans work in a query tab, not yet in a notebook");
    }
  });

  it("the reason for no plan is the sidecar's, word for word", () => {
    const cs = readFileSync(join(process.cwd(), "sidecar/Querithm.Providers.Cassandra/CassandraUnavailable.cs"), "utf8");
    expect(cs).toContain(`public const string PlanReason = "${planRefusal({}, "cassandra", { profileId: "x1" }, "estimated")}";`);
    expect(ENGINE_RUN_CAPS.cassandra.estimatedPlan.reason).toBe(planRefusal({}, "cassandra", { profileId: "x1" }, "actual"));
  });

  it("Cassandra is the engine without any plan: Plan is greyed with the reason, before the server has said it too", async () => {
    expect(ENGINE_LIST.filter((e) => !ENGINE_RUN_CAPS[e].estimatedPlan.available)).toEqual(["cassandra"]);
    for (const caps of [ENGINE_RUN_CAPS.cassandra, {}]) {
      onEngine("cassandra", caps);
      render(<TopBar />);
      unavailable(btn(/^Plan:/));
      expect(btn(/^Plan:/).getAttribute("title")).toContain("Cassandra has no EXPLAIN, so there is no query plan to show. Turn on Tracing in Messages to see what a query did.");
      await userEvent.setup().click(btn(/^Plan:/));
      expect(h.a.showPlan).not.toHaveBeenCalled();
      cleanup();
    }
  });

  it.each(ENGINE_LIST.filter((e) => ENGINE_RUN_CAPS[e].estimatedPlan.available))("%s: Plan and its menu offer what the server reports, with its reason for the rest", async (engine) => {
    const user = userEvent.setup();
    const caps = ENGINE_RUN_CAPS[engine];
    onEngine(engine, caps);
    render(<TopBar />);
    available(btn(/^Plan:/));
    await user.click(btn("Plan options"));
    const actual = screen.getAllByRole("menuitem")[1];
    const offered = caps.actualPlan.available && engineTraits(engine).actualPlan !== "none";
    if (offered) available(actual);
    else {
      unavailable(actual);
      expect(actual).toHaveAccessibleName(new RegExp(`${engineTraits(engine).shortLabel} shows the estimated plan only`));
      if (caps.actualPlan.reason) expect(actual.getAttribute("aria-label")).toContain(caps.actualPlan.reason);
    }
    await user.click(actual);
    expect(h.a.showPlan).toHaveBeenCalledTimes(offered ? 1 : 0);
  });

  const noPlans = { available: false, reason: "This engine has no plans." };
  it("a server without plans: the button and its menu are greyed with the reason, and Run ▾ says it too", async () => {
    const user = userEvent.setup();
    onEngine("sqlite", { ...ENGINE_RUN_CAPS.sqlite, estimatedPlan: noPlans, actualPlan: noPlans });
    render(<TopBar />);
    for (const el of [btn(/^Plan:/), btn("Plan options")]) {
      unavailable(el);
      expect(el).toHaveAttribute("title", "This engine has no plans.");
      await user.click(el);
    }
    expect(screen.queryByRole("menu")).toBeNull();
    expect(h.a.showPlan).not.toHaveBeenCalled();
    await user.click(btn("More ways to run"));
    const item = screen.getByRole("menuitem", { name: /Run with actual plan/ });
    unavailable(item);
    expect(item.getAttribute("aria-label")).toBe("Run with actual plan, runs the query, not available here, This engine has no plans.");
  });

  const lacks = "The login lacks SHOWPLAN permission in this database.";
  const denied = { ...ENGINE_RUN_CAPS.mssql, estimatedPlan: { available: false, reason: lacks }, actualPlan: { available: false, reason: lacks } };
  it("SQL Server without SHOWPLAN: greyed in the database it was read in, left to the server in another one", async () => {
    connected("ms1", denied);
    const { unmount } = render(<TopBar />);
    unavailable(btn(/^Plan:/));
    expect(btn(/^Plan:/)).toHaveAttribute("title", lacks);
    unmount();
    setTab({ database: "Stock" });
    render(<TopBar />);
    available(btn(/^Plan:/));
    await userEvent.setup().click(btn(/^Plan:/));
    expect(h.a.showPlan).toHaveBeenCalledWith("t1", "estimated");
  });

  it("SQL Server without SHOWPLAN: an actual plan on every run can still be turned off, not on again", async () => {
    const user = userEvent.setup();
    connected("ms1", denied);
    setTab({ actualPlan: true });
    render(<TopBar />);
    await user.click(btn("Plan options"));
    await user.click(screen.getByRole("menuitemcheckbox", { name: /Include actual plan on every run/ }));
    expect(useTabs.getState().tabs.t1.actualPlan).toBe(false);
    unavailable(btn("Plan options"));
  });
});

describe("TopBar: transaction", () => {
  it("Begin Tx when none is open", async () => {
    render(<TopBar />);
    await userEvent.setup().click(btn("Begin transaction (Tx)"));
    expect(h.a.txAction).toHaveBeenCalledWith("t1", "begin");
  });

  it("open: the TX clock ticks on its own, Commit / Roll back act; after 5 minutes the border goes to full strength", async () => {
    vi.useFakeTimers();
    vi.setSystemTime(new Date("2026-01-01T00:10:00Z"));
    setTab({ txState: "open", txStartedAt: Date.now() - 65_000 });
    render(<TopBar />);
    const group = screen.getByRole("group", { name: "Open transaction" });
    expect(screen.getByRole("timer")).toHaveTextContent("01:05");
    act(() => { vi.advanceTimersByTime(3000); });
    expect(screen.getByRole("timer")).toHaveTextContent("01:08");
    expect(group.className).toContain("border-warn/45");
    expect(screen.queryByRole("button", { name: "Begin transaction (Tx)" })).toBeNull();
    act(() => { vi.advanceTimersByTime(LONG_TX_MS); });
    expect(group.className).toMatch(/border-warn(\s|$)/);
    fireEvent.click(btn("Commit"));
    fireEvent.click(btn("Roll back"));
    expect(h.a.txAction).toHaveBeenCalledWith("t1", "commit");
    expect(h.a.txAction).toHaveBeenCalledWith("t1", "rollback");
  });

  it("unknown state shows TX ? with Commit / Roll back (never an available Begin Tx)", async () => {
    const user = userEvent.setup();
    setTab({ txState: "unknown" });
    render(<TopBar />);
    expect(screen.getByRole("group", { name: "Transaction state unknown" })).toBeInTheDocument();
    expect(screen.getByRole("timer")).toHaveTextContent("?");
    expect(screen.queryByRole("button", { name: "Begin transaction (Tx)" })).toBeNull();
    await user.click(btn("Roll back"));
    expect(h.a.txAction).toHaveBeenCalledWith("t1", "rollback");
  });

  it("Commit and Roll back are two 22 px buttons 4 px apart, last in the group, named even when only their icons show", () => {
    setTab({ txState: "open", txStartedAt: Date.now() });
    render(<TopBar layout="row2" />);
    const group = screen.getByRole("group", { name: "Open transaction" });
    const [commit, rollback] = [btn("Commit"), btn("Roll back")];
    expect(group.className).toMatch(/\bgap-1\b/);
    expect(commit.parentElement).toBe(group);
    expect(rollback.previousElementSibling).toBe(commit);
    expect(group.lastElementChild).toBe(rollback);
    for (const b of [commit, rollback]) {
      expect(b.className).toMatch(/!h-\[22px\]/);
      // Below 1100 px the word goes, the name stays.
      expect([...b.querySelectorAll("span")].some((x) => x.className.includes("max-[1100px]:hidden"))).toBe(true);
    }
    // The one-row layout's bar also holds row 1's items: there the words go below 1760 px (plan S6, measured).
    cleanup();
    render(<TopBar />);
    for (const name of ["Commit", "Roll back"]) expect([...btn(name).querySelectorAll("span")].some((x) => x.className.includes("max-[1760px]:hidden"))).toBe(true);
  });

  it("Commit / Roll back are unavailable while a query runs on the pinned connection", async () => {
    setTab({ txState: "open", txStartedAt: Date.now(), busy: true });
    render(<TopBar />);
    for (const name of ["Commit", "Roll back"]) {
      unavailable(btn(name));
      expect(btn(name)).toHaveAttribute("title", "Wait for the running query");
      await userEvent.setup().click(btn(name));
    }
    expect(h.a.txAction).not.toHaveBeenCalled();
  });
});

// Slice S1 of the two-row top bar (ARCHITECTURE §16): row 2's order and the run-scope feedback, in today's bar.
describe("TopBar: row 2 order, Format and Comment, Run's scope count", () => {
  const names = (toolbar: string) => within(screen.getByRole("toolbar", { name: toolbar })).getAllByRole("button").map((b) => b.getAttribute("aria-label"));
  const scopeOf = (lines: number, commentsOnly = false, blank = false, uncomments = commentsOnly) => act(() => useSelectionScope.setState({ byTab: { t1: { lines, commentsOnly, blank, uncomments } } }));
  const count = () => run().querySelector("[data-q-run-count]");

  it("the Query toolbar reads New ▾ · Format · Comment ▾ · connection › database · Run ▾ · row limit · Plan ▾ · Tx; the App toolbar keeps search, history and settings", () => {
    render(<TopBar />);
    expect(names("Query")).toEqual([
      "Go back", "Go forward", "New query", "More ways to open a query",
      "Format document (Ctrl+Shift+F)", "Toggle line comment (Ctrl+/)", "Comment options",
      "Change connection, now DEV Sales", "Change database, now Sales", "Run on DEV Sales › Sales", "More ways to run",
      "Row limit: Querithm stops reading after 50,000 rows per result set. The server still runs the whole query.",
      "Plan: estimated plan, does not run the query", "Plan options", "Begin transaction (Tx)",
    ]);
    expect(names("App")).toEqual(["Go to table, proc, or command", "Query history", "Settings"]);
  });

  it("a Cassandra tab has the consistency level right after the row limit; no other engine's bar changes", () => {
    for (const engine of ENGINE_LIST) {
      useProfiles.setState({ profiles: [{ id: "x1", name: "X", engine, environment: "dev", auth: "none" } as any], groups: [] });
      setTab({ profileId: "x1" });
      render(<TopBar />);
      const all = names("Query");
      const at = all.findIndex((n) => n?.startsWith("Consistency:"));
      expect(at).toBe(engine === "cassandra" ? all.findIndex((n) => n?.startsWith("Row limit:")) + 1 : -1);
      cleanup();
    }
  });

  it("with Production and an open transaction the order holds and the transaction comes last", () => {
    setTab({ profileId: "pg1", txState: "open", txStartedAt: Date.now() });
    render(<TopBar />);
    const all = names("Query");
    expect(all.slice(-4)).toEqual(["Plan: estimated plan, does not run the query", "Plan options", "Commit", "Roll back"]);
    expect(all.indexOf("Toggle line comment (Ctrl+/)")).toBeLessThan(all.indexOf("Change connection, now PROD Analytics"));
    expect(all.indexOf("Run on PROD Analytics › Sales")).toBeLessThan(all.findIndex((n) => n?.startsWith("Row limit:")));
    expect(screen.getByText("PROD")).toBeInTheDocument();
  });

  it("Format and Comment are icon-only 30 px buttons, their names and shortcuts in the tooltip and the accessible name", async () => {
    render(<TopBar />);
    for (const name of ["Format document (Ctrl+Shift+F)", "Toggle line comment (Ctrl+/)"]) {
      const b = btn(name);
      expect(b.textContent).toBe("");
      expect(b.querySelector("svg")).not.toBeNull();
      expect(b.className).toMatch(/!w-\[30px\]/);
    }
    expect(btn("Format document (Ctrl+Shift+F)")).toHaveAttribute("title", "Format document (Ctrl+Shift+F)");
    expect(btn("Format document (Ctrl+Shift+F)")).toHaveAttribute("aria-keyshortcuts", "Ctrl+Shift+F");
    await userEvent.setup().click(btn("Format document (Ctrl+Shift+F)"));
    expect(h.cmd["query.format"]).toHaveBeenCalledTimes(1);
  });

  it("Format works on a notebook tab too: the command formats the cell in front", async () => {
    setTab({ notebook: true });
    render(<TopBar />);
    expect(btn("Format document (Ctrl+Shift+F)")).not.toHaveAttribute("aria-disabled");
    await userEvent.setup().click(btn("Format document (Ctrl+Shift+F)"));
    expect(h.cmd["query.format"]).toHaveBeenCalledTimes(1);
  });

  it("Format waits for a query tab and does not change a read-only one, and says why", async () => {
    setTab({ readOnly: true });
    const { unmount } = render(<TopBar />);
    unavailable(btn("Format document (Ctrl+Shift+F)"));
    expect(btn("Format document (Ctrl+Shift+F)")).toHaveAttribute("title", "This tab is read-only");
    await userEvent.setup().click(btn("Format document (Ctrl+Shift+F)"));
    unmount();
    useTabs.setState({ tabs: {}, order: [], activeId: undefined });
    render(<TopBar />);
    unavailable(btn("Format document (Ctrl+Shift+F)"));
    expect(btn("Format document (Ctrl+Shift+F)")).toHaveAttribute("title", "Open a query first");
    expect(h.cmd["query.format"]).not.toHaveBeenCalled();
  });

  it("Run shows ▶ Run with no F5 text, at the width of ■ Cancel, so Run ⇄ Cancel never moves the row; F5 is in its tooltip and name", () => {
    render(<TopBar />);
    expect(run()).toHaveTextContent(/^Run$/);
    expect(run().className).toMatch(/!min-w-\[72px\]/);
    expect(run()).toHaveAttribute("title", "Run on DEV Sales › Sales (F5)");
    expect(run()).toHaveAttribute("aria-keyshortcuts", "F5");
    act(() => {
      view("running");
      setTab({ activeExecutionId: "e1" });
    });
    expect(run()).toHaveTextContent(/^Cancel$/);
    expect(run().className).toMatch(/!min-w-\[72px\]/);
  });

  it("the scope count: none without a selection, `2` with two lines, `2 --` in the warn colour when they are only comments", () => {
    render(<TopBar />);
    expect(count()).toBeNull();
    scopeOf(2);
    expect(count()).toHaveTextContent(/^2$/);
    expect(count()!.className).toMatch(/\btext-fg\b/);
    expect(run()).toHaveAttribute("aria-label", "Run selection: 2 lines, on DEV Sales › Sales");
    expect(run()).toHaveAttribute("title", "Run selection: 2 lines, on DEV Sales › Sales (F5)");
    scopeOf(1);
    expect(run()).toHaveAttribute("aria-label", "Run selection: 1 line, on DEV Sales › Sales");
    scopeOf(2, true);
    expect(count()).toHaveTextContent(/^2 --$/);
    expect(count()!.className).toMatch(/\btext-warn\b/);
    expect(run()).toHaveAttribute("aria-label", "Run selection: 2 lines, only comments: nothing runs");
    // Blank space only: nothing runs either, in the warn colour, without the comment marks.
    scopeOf(2, false, true);
    expect(count()).toHaveTextContent(/^2$/);
    expect(count()!.className).toMatch(/\btext-warn\b/);
    expect(run()).toHaveAttribute("aria-label", "Run selection: 2 lines, only blank space: nothing runs");
    scopeOf(2, true);
    // It sits over the corner (absolute, ignores the pointer): the button keeps its width.
    expect(count()!.className).toMatch(/\babsolute\b/);
    expect(count()!.className).toMatch(/pointer-events-none/);
    expect(count()).toHaveAttribute("aria-hidden", "true");
    scopeOf(0);
    expect(count()).toBeNull();
  });

  it("no count while running (Cancel ends the whole run), without a tab, or without a connection", () => {
    scopeOf(3);
    setTab({ activeExecutionId: "e1" });
    view("running");
    const { unmount } = render(<TopBar />);
    expect(count()).toBeNull();
    unmount();
    useExecutions.setState({ views: {} });
    setTab({ profileId: undefined });
    const r2 = render(<TopBar />);
    expect(count()).toBeNull();
    expect(run()).toHaveAttribute("aria-label", "Run (choose a connection first)");
    r2.unmount();
    useTabs.setState({ tabs: {}, order: [], activeId: undefined });
    render(<TopBar />);
    expect(count()).toBeNull();
    expect(run()).toHaveAttribute("aria-label", "Run (open a query first)");
  });

  it("Comment's face: muted at rest, accent with lines selected, warn and Uncomment when they are only comments", () => {
    render(<TopBar />);
    const face = () => screen.getByRole("toolbar", { name: "Query" }).querySelector<HTMLElement>("[data-q-comment-face]")!;
    expect(face().dataset.qCommentFace).toBe("rest");
    expect(face().className).toMatch(/\btext-muted\b/);
    scopeOf(2);
    expect(face().dataset.qCommentFace).toBe("selection");
    expect(face().className).toMatch(/\btext-accent\b/);
    expect(face()).toHaveAttribute("aria-label", "Toggle line comment (Ctrl+/)");
    scopeOf(2, true);
    expect(face().dataset.qCommentFace).toBe("uncomment");
    expect(face().className).toMatch(/\btext-warn\b/);
    expect(face()).toHaveAttribute("aria-label", "Uncomment the selected lines (Ctrl+/)");
    expect(face()).toHaveAttribute("title", "Uncomment the selected lines (Ctrl+/) · Shift+click for block (Shift+Alt+A)");
    expect(face().textContent).toBe("");
    // Only comments to Run, but Ctrl+/ would comment them again (`-- a` and `GO` lines): no Uncomment.
    scopeOf(2, true, false, false);
    expect(face().dataset.qCommentFace).toBe("selection");
    expect(face()).toHaveAttribute("aria-label", "Toggle line comment (Ctrl+/)");
    // Blank lines are not comments: nothing to uncomment.
    scopeOf(2, false, true);
    expect(face().dataset.qCommentFace).toBe("selection");
  });

  it("another tab's selection changes nothing here", () => {
    render(<TopBar />);
    act(() => useSelectionScope.setState({ byTab: { t2: { lines: 4, commentsOnly: true, blank: false, uncomments: false } } }));
    expect(count()).toBeNull();
    expect(screen.getByRole("toolbar", { name: "Query" }).querySelector<HTMLElement>("[data-q-comment-face]")!.dataset.qCommentFace).toBe("rest");
  });

  it("the row limit sits beside Run and reads the app-wide setting", () => {
    useSettings.setState({ maxRows: 10_000 });
    render(<TopBar />);
    const chip = btn(/^Row limit:/);
    expect(chip).toHaveTextContent("10k");
    expect(chip.previousElementSibling).toContainElement(run());
    useSettings.setState({ maxRows: defaultMaxRows });
  });
});

describe("TopBar: right side, keyboard and announcements", () => {
  it("search box, history and settings open palette / dialogs; the search hint says how to reach commands", async () => {
    const user = userEvent.setup();
    render(<TopBar />);
    expect(btn("Go to table, proc, or command")).toHaveTextContent("> for commands");
    await user.click(btn("Go to table, proc, or command"));
    expect(useUi.getState().palette).toEqual({ mode: "objects" });
    await user.click(btn("Query history"));
    await user.click(btn("Settings"));
    expect(useUi.getState().dialogs.map((d) => d.kind)).toEqual(["history", "settings"]);
  });

  it("each toolbar is one Tab stop; ←/→ move (wrapping), Home/End jump, and it comes back to the control used last", () => {
    render(<TopBar />);
    const bar = screen.getByRole("toolbar", { name: "Query" });
    const items = within(bar).getAllByRole("button");
    expect(items.filter((b) => b.tabIndex === 0)).toEqual([items[0]]);
    items[0].focus();
    fireEvent.keyDown(items[0], { key: "ArrowRight" });
    expect(document.activeElement).toBe(items[1]);
    expect(items[1].tabIndex).toBe(0);
    expect(items[0].tabIndex).toBe(-1);
    fireEvent.keyDown(items[1], { key: "End" });
    expect(document.activeElement).toBe(items.at(-1));
    fireEvent.keyDown(items.at(-1)!, { key: "ArrowRight" });
    expect(document.activeElement).toBe(items[0]);
    fireEvent.keyDown(items[0], { key: "ArrowLeft" });
    expect(document.activeElement).toBe(items.at(-1));
    fireEvent.keyDown(items.at(-1)!, { key: "Home" });
    expect(document.activeElement).toBe(items[0]);
    expect(within(screen.getByRole("toolbar", { name: "App" })).getAllByRole("button").filter((b) => b.tabIndex === 0)).toHaveLength(1);
  });

  it("a control that appears later (Reconnect) joins the toolbar without becoming a second Tab stop", async () => {
    render(<TopBar />);
    act(() => useConnections.setState({ servers: { ms1: { profileId: "ms1", status: "error", databases: [] } } } as any));
    await waitFor(() => expect(btn("Connection lost. Reconnect").tabIndex).toBe(-1));
    expect(within(screen.getByRole("toolbar", { name: "Query" })).getAllByRole("button").filter((b) => b.tabIndex === 0)).toHaveLength(1);
  });

  it("ArrowDown on a ▾ opens its menu", () => {
    render(<TopBar />);
    fireEvent.keyDown(btn("More ways to run"), { key: "ArrowDown" });
    expect(screen.getByRole("menu", { name: "Run" })).toBeInTheDocument();
    expect(btn("More ways to run")).toHaveAttribute("aria-expanded", "true");
  });

  it("a status region announces a running query and an open transaction (never the ticking clock)", () => {
    setTab({ busy: true });
    const { unmount } = render(<TopBar />);
    expect(screen.getByRole("status")).toHaveTextContent("Query running on Sales");
    unmount();
    setTab({ txState: "open", txStartedAt: Date.now() });
    render(<TopBar />);
    expect(screen.getByRole("status")).toHaveTextContent("Transaction open, connection pinned");
  });
});

describe("StatusBar", () => {
  it("without a tab says No connection and reports the engine state", () => {
    useTabs.setState({ tabs: {}, order: [], activeId: undefined });
    render(<StatusBar />);
    expect(screen.getByText("No connection")).toBeInTheDocument();
    expect(screen.getByText(/Engine ready/)).toBeInTheDocument();
  });

  it("with every tab closed shows the last tab's connection and database, and drops it when disconnected or deleted", () => {
    useTabs.setState({ tabs: {}, order: [], activeId: undefined, mru: [], lastBinding: { profileId: "pg1", database: "reports" } });
    const { container, unmount } = render(<StatusBar />);
    expect(screen.getByText(/PROD - Analytics/)).toBeInTheDocument();
    expect(screen.getByText("DB: reports")).toBeInTheDocument();
    expect((container.firstChild as HTMLElement).style.borderTop).toBe("4px solid rgb(255, 0, 0)");
    expect(screen.queryByText("No connection")).toBeNull();
    unmount();
    useConnections.setState({ disconnected: { pg1: true } });
    render(<StatusBar />);
    expect(screen.getByText("No connection")).toBeInTheDocument();
  });

  it.each([
    ["running", /Engine ready/], ["restarted", /Engine ready/], ["dead", /Engine restarting/], ["failed", /Engine stopped/],
  ])("engine state %s", (state, text) => {
    useEngineStatus.setState({ state } as any);
    render(<StatusBar />);
    expect(screen.getByText(text)).toBeInTheDocument();
  });

  it.each([
    ["ms1", "DEV - Sales"],
    ["pg1", "PROD - Analytics"],
  ])("shows the connection as plain text for %s, with SPID and database (the picker is in the top bar)", (pid, label) => {
    setTab({ profileId: pid, spid: 55 });
    render(<StatusBar />);
    const conn = screen.getByText(new RegExp(`${label} \\(SPID 55\\)`));
    expect(conn.style.background).toBe("");
    // A cut name ends in an ellipsis, and the tooltip has it whole.
    expect(conn).toHaveClass("truncate", "min-w-0");
    expect(conn.parentElement!.title.split("\n")[0]).toBe(label.replace(/^\w+ - /, ""));
    expect(screen.getByText("DB: Sales")).toBeInTheDocument();
    expect(screen.getAllByRole("button").map((b) => b.getAttribute("aria-label"))).toEqual(["Selection bar"]);
  });

  it.each([
    ["ms1", "dev, environment colour", "4px solid var(--q-env-dev)"],
    ["pg1", "prod, the profile's own colour", "4px solid rgb(255, 0, 0)"],
  ])("a connection on %s (%s) draws a 4px top border", (pid, _why, border) => {
    setTab({ profileId: pid });
    const { container } = render(<StatusBar />);
    expect((container.firstChild as HTMLElement).style.borderTop).toBe(border);
  });

  it.each([
    ["mssql", "prod", 1444, "10.0.4.12:1444", "max-[1279px]:hidden"],
    ["pg", "staging", 5432, "10.0.4.12", "max-[1279px]:hidden"],
    ["mySql", "dev", 3307, "10.0.4.12:3307", "max-[1439px]:hidden"],
  ])("%s on %s shows the server address, which drops at its width and stays in the connection's tooltip", (engine, environment, port, text, narrow) => {
    useProfiles.setState({ profiles: [{ id: "x1", name: "Box", engine, environment, auth: "sql", host: "10.0.4.12", port } as any], groups: [] });
    setTab({ profileId: "x1" });
    const { container } = render(<StatusBar />);
    const addr = container.querySelector("[data-q-server-address]") as HTMLElement;
    expect(addr.textContent).toBe(text);
    expect(addr.className).toContain(narrow);
    expect(screen.getByText(/ - Box/).parentElement).toHaveAttribute("title", `Box\nServer ${text}`);
  });

  it("an SSH profile marks the address and names the bastion in the tooltip", () => {
    useProfiles.setState({ profiles: [{ id: "x1", name: "Box", engine: "pg", environment: "dev", auth: "sql", host: "10.0.4.12", ssh: { host: "jump-01" } } as any], groups: [] });
    setTab({ profileId: "x1" });
    const { container } = render(<StatusBar />);
    const addr = container.querySelector("[data-q-server-address]") as HTMLElement;
    expect(addr.textContent).toBe("10.0.4.12 · SSH");
    expect(addr).toHaveAttribute("title", "Server 10.0.4.12 via SSH jump-01");
  });

  it.each(["sqlite", "duckDb"])("%s: a local database shows no server address", (engine) => {
    useProfiles.setState({ profiles: [{ id: "x1", name: "Box", engine, environment: "local", auth: "none", location: "file", host: "localhost" } as any], groups: [] });
    setTab({ profileId: "x1" });
    const { container } = render(<StatusBar />);
    expect(container.querySelector("[data-q-server-address]")).toBeNull();
    expect(screen.getByText(/ - Box/).parentElement).toHaveAttribute("title", "Box");
  });

  it.each([["a query tab", true], ["no tab", false]])("the Selection bar button shows on or off and turns the setting over, with %s", async (_what, withTab) => {
    if (!withTab) useTabs.setState({ tabs: {}, order: [], activeId: undefined });
    useSettings.setState({ selectionActions: true });
    render(<StatusBar />);
    const b = btn("Selection bar");
    const drawn = () => b.querySelector("path")!.getAttribute("d");
    const onIcon = drawn();
    expect(b).toHaveAttribute("aria-pressed", "true");
    expect(b.title).toMatch(/^Selection bar is on/);
    await userEvent.click(b);
    expect(useSettings.getState().selectionActions).toBe(false);
    // Off: the button stays, to turn the bar back on, and says so by more than its color.
    expect(btn("Selection bar")).toBe(b);
    expect(b).toHaveAttribute("aria-pressed", "false");
    expect(b.title).toMatch(/^Selection bar is off/);
    expect(drawn()).not.toBe(onIcon);
    await userEvent.click(b);
    expect(useSettings.getState().selectionActions).toBe(true);
    // The bar's own × and Settings write the same setting: the button follows.
    act(() => useSettings.getState().set({ selectionActions: false }));
    expect(b).toHaveAttribute("aria-pressed", "false");
    act(() => useSettings.getState().set({ selectionActions: true }));
  });

  it("a tab without a connection has no coloured border", () => {
    setTab({ profileId: undefined });
    const { container } = render(<StatusBar />);
    expect((container.firstChild as HTMLElement).style.borderTop).toBe("");
  });

  it("a long database name is cut in the bar and whole in its tooltip", () => {
    const name = "warehouse_".repeat(9);
    setTab({ database: name });
    useConnections.setState({ disconnected: { ms1: true } });
    render(<StatusBar />);
    const db = screen.getByText(`DB: ${name}`);
    expect(db.className).toContain("truncate");
    expect(db).toHaveAttribute("title", name);
    expect(screen.getByText("(disconnected)").className).toContain("shrink-0"); // never cut with the name
  });

  it("shows (default) and (disconnected) database markers", () => {
    setTab({ database: undefined });
    useConnections.setState({ disconnected: { ms1: true } });
    render(<StatusBar />);
    expect(screen.getByText("DB: (default)")).toBeInTheDocument();
    expect(screen.getByText("(disconnected)")).toBeInTheDocument();
  });

  it("transaction: open is a quiet note (the clock is in the top bar); unknown is warned; trace and session errors appear", () => {
    setTab({ txState: "open", txStartedAt: Date.now() - 65_000, traceId: "tr", sessionError: "dial failed" });
    render(<StatusBar />);
    expect(screen.getByText("TX · connection pinned")).toBeInTheDocument();
    expect(screen.queryByText(/01:05/)).toBeNull();
    expect(screen.getByText("● Trace")).toBeInTheDocument();
    expect(screen.getByText("dial failed")).toBeInTheDocument();
    cleanup();
    setTab({ txState: "unknown" });
    render(<StatusBar />);
    expect(screen.getByText("TX state unknown")).toBeInTheDocument();
  });

  it("a session error keeps a least width, is whole in its tooltip, and shows hidden characters as text", () => {
    setTab({ sessionError: "dial \u202Efailed" });
    render(<StatusBar />);
    const e = screen.getByText(/^dial .*failed$/);
    expect(e.className).toContain("min-w-[120px]");
    expect(e.title).toBe(e.textContent);
    expect(e.textContent).not.toContain("\u202E");
  });

  it("a tab whose in-memory database was lost says so until its next session opens", () => {
    setTab({ memoryLost: true });
    render(<StatusBar />);
    expect(screen.getByText("In-memory database lost")).toHaveAttribute("title", expect.stringMatching(/next run starts a new, empty one/));
  });

  it("a session error on a database file that needs picking again offers Re-pick file… right there", async () => {
    setTab({ sessionError: "The database file is gone. Pick the file again." });
    const { unmount } = render(<StatusBar />);
    expect(screen.queryByRole("button", { name: "Re-pick file…" })).toBeNull(); // the server does not need a file
    unmount();
    useConnections.setState({ servers: { ms1: { profileId: "ms1", status: "error", repick: true, databases: [] } } } as any);
    render(<StatusBar />);
    await userEvent.click(btn("Re-pick file…"));
    expect(files.repickFile).toHaveBeenCalledWith("ms1");
  });

  it.each([
    ["queued", "Queued"], ["running", "Executing"], ["failed", "Error"], ["cancelled", "Cancelled"], ["done", "Done"],
  ])("execution state %s reads %s", (state, text) => {
    setTab({ activeExecutionId: "e1" });
    view(state, { elapsedMs: 120 });
    render(<StatusBar />);
    expect(screen.getByText(new RegExp(`^${text}`))).toBeInTheDocument();
    // The UI smoke waits on this attribute for the run to end.
    expect(screen.getByText(new RegExp(`^${text}`))).toHaveAttribute("data-q-run-state", state);
  });

  it("finished execution shows row counts, sets, client and server timings", () => {
    setTab({ activeExecutionId: "e1" });
    view("done", { elapsedMs: 250, serverElapsedMs: 40 });
    executionData.set("e1", { totalRows: 12345, resultSets: [{}, {}], subscribe: () => () => {}, getVersion: () => 0 } as any);
    render(<StatusBar />);
    expect(screen.getByText(/Done · 12,345 rows \(2 sets\)/)).toBeInTheDocument();
    expect(screen.getByText("250 ms")).toBeInTheDocument();
    expect(screen.getByText("40 ms")).toBeInTheDocument();
  });

  it("without rows it reports affected rows; a running query counts elapsed time live", () => {
    vi.useFakeTimers();
    setTab({ activeExecutionId: "e1" });
    view("done", { affectedRows: 3000, elapsedMs: 5 });
    const { unmount } = render(<StatusBar />);
    expect(screen.getByText(/Done · 3,000 affected/)).toBeInTheDocument();
    unmount();
    view("running", { startedAt: Date.now() });
    render(<StatusBar />);
    expect(screen.getByText("0 ms")).toBeInTheDocument();
    act(() => { vi.advanceTimersByTime(2000); });
    expect(screen.getByText(/^2\d\d\d ms$/)).toBeInTheDocument();
  });
});

describe("Logo", () => {
  it("renders the cropped mark by default and the padded app-icon crop on request, with unique gradient ids", () => {
    const { container } = render(<><Logo className="a" /><Logo tile className="b" /></>);
    const svgs = container.querySelectorAll("svg");
    expect(svgs[0].getAttribute("viewBox")).toBe("62 62 368 368");
    expect(svgs[1].getAttribute("viewBox")).toBe("30 30 432 432");
    const ids = [...container.querySelectorAll("linearGradient")].map((g) => g.id);
    expect(new Set(ids).size).toBe(ids.length);
    for (const svg of svgs) {
      // Transparent in every theme: only the ring and the tail cell, each filled with its own logo's gradient, and the
      // tail is one 96-unit cell, not a background.
      const own = [...svg.querySelectorAll("linearGradient")].map((g) => `url(#${g.id})`);
      const shapes = [...svg.querySelectorAll("path, rect")];
      expect(shapes).toHaveLength(2);
      for (const s of shapes) expect(own).toContain(s.getAttribute("fill"));
      expect(svg.querySelector("rect")?.getAttribute("width")).toBe("96");
    }
  });
});

describe("TopBar and status bar: busy feedback (ARCHITECTURE §16)", () => {
  afterEach(() => resetBusy());
  /** Starts an action that waits until the returned function is called. */
  function pending(key: string, label: string, source?: string | string[], short?: string) {
    let done!: () => void;
    const gate = new Promise<void>((r) => (done = r));
    let p!: Promise<void>;
    act(() => {
      p = trackBusy(key, label, () => gate, { source, short });
    });
    return async () => {
      await act(async () => {
        done();
        await p;
      });
    };
  }

  it("while the tab's session opens, Run says Connecting…; a press goes to Run as F5 does; the status bar says where", async () => {
    render(<><TopBar /><StatusBar /></>);
    const end = pending("session t1", "Connecting to Sales…", [busySource.tab("t1"), busySource.session("t1")], "Connecting…");
    const r = btn("Run: Connecting to Sales…");
    expect(r).toHaveAttribute("aria-busy", "true");
    // No selection count while it connects: the name says Connecting…, the corner would say something else.
    act(() => useSelectionScope.setState({ byTab: { t1: { lines: 2, commentsOnly: true, blank: false, uncomments: true } } }));
    expect(r.querySelector("[data-q-run-count]")).toBeNull();
    act(() => useSelectionScope.setState({ byTab: {} }));
    // Run joins the opening session (Tx, Explain) or says the run is still starting: the same as F5.
    fireEvent.click(r);
    expect(h.cmd["query.run"]).toHaveBeenCalledTimes(1);
    expect(h.a.cancelQuery).not.toHaveBeenCalled();
    // The status bar names it 180 ms after it starts (a quick connect is never announced).
    await waitFor(() => expect(screen.getAllByRole("status").some((s) => s.textContent === "Connecting to Sales…")).toBe(true));
    await end();
    expect(run()).toHaveAttribute("aria-label", expect.stringMatching(/^Run on /));
    available(run());
    expect(screen.queryAllByRole("status").some((s) => s.textContent === "Connecting to Sales…")).toBe(false);
  });

  it("Commit waiting on the server: both buttons are unavailable and Commit is the busy one", async () => {
    setTab({ txState: "open", txStartedAt: Date.now() });
    render(<TopBar />);
    const end = pending(txBusyKey("t1"), TX_BUSY.commit, busySource.tab("t1"));
    expect(btn("Commit")).toHaveAttribute("aria-busy", "true");
    unavailable(btn("Commit"));
    unavailable(btn("Roll back"));
    expect(btn("Roll back")).not.toHaveAttribute("aria-busy");
    fireEvent.click(btn("Commit"));
    expect(h.a.txAction).not.toHaveBeenCalled();
    await end();
    available(btn("Commit"));
  });

  it("an action on another tab does not touch this tab's Run", () => {
    render(<TopBar />);
    pending("session t2", "Connecting to Other…", [busySource.tab("t2"), busySource.session("t2")]);
    expect(run()).toHaveAttribute("aria-label", expect.stringMatching(/^Run on /));
  });
});
