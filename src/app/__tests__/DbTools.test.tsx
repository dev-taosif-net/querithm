// @vitest-environment jsdom
// Row 2's database tools (two-row top bar plan S5): ER diagram, Import, Compare ▾ and Monitor on the strip's connection;
// each engine's capabilities grey a tool with its reason (the same table the explorer-menu tests read); labels from
// 1600 px, icons from 1280 px, one Tools ▾ below; no tab, no connection, a tool tab in front, disconnected and lost.
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { act, cleanup, fireEvent, render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import "./domPolyfills";

const h = vi.hoisted(() => ({
  a: { cancelQuery: vi.fn(), isRunStarting: vi.fn(() => false), newQueryTab: vi.fn(), runQuery: vi.fn(), showPlan: vi.fn(), txAction: vi.fn() },
  cmd: {} as Record<string, ReturnType<typeof vi.fn>>,
}));
vi.mock("../actions", () => h.a);
vi.mock("../commands", () => {
  const keys: Record<string, string[]> = {
    "query.run": ["F5"], "erd.open": ["Ctrl+Shift+E"], "import.open": ["Ctrl+Alt+I"], "compare.schema": ["Ctrl+Shift+D"], "compare.data": [], "monitor.open": [],
  };
  return {
    displayKeys: (k: string) => k,
    commands: Object.entries(keys).map(([id, k]) => ({ id, keys: k, run: (h.cmd[id] = vi.fn()) })),
    keysFor: (c: { keys?: string[] }) => c.keys ?? [],
  };
});
vi.mock("../navigation", async () => {
  const { create } = await import("zustand");
  return { goBack: vi.fn(), goForward: vi.fn(), useNav: create(() => ({ canBack: false, canForward: false })) };
});
vi.mock("../../editor/runScope", () => ({ showRunScope: vi.fn(), showCommentScope: vi.fn(), clearRunScope: vi.fn() }));

import { TopBar } from "../TopBar";
import { ONE_ROW_COMPACT_PX, ONE_ROW_TOOLS_FOLD_PX, ONE_ROW_TOOLS_LABEL_PX, TOOLS_FOLD_PX, TOOLS_LABEL_PX } from "../DbTools";
import { useTabs } from "../../store/tabs";
import { useProfiles } from "../../store/profiles";
import { useConnections } from "../../store/connections";
import { useExecutions } from "../../store/executions";
import { useUi } from "../../store/ui";
import { ENGINE_LIST, ENGINES } from "../../engines";
import type { Engine } from "../../ipc/contract";
import { ENGINE_TOOL_CAPS } from "../../testing/engineToolCaps";

// A window of `width` CSS px: min-width media queries answer from it, and a resize tells their listeners.
let width = 1920;
const listeners = new Set<() => void>();
const realMatchMedia = window.matchMedia;
const resize = (w: number) => act(() => {
  width = w;
  for (const l of [...listeners]) l();
});

const base = { txState: "none", busy: false, dirty: false, executions: [], bottomTab: "results", bottomOpen: true, bottomSize: 0.35, actualPlan: false };
const profile = (engine: Engine, name = "Srv") => ({ id: "p", name, engine, environment: "dev", auth: "password" });
function setTab(extra: object = {}) {
  useTabs.setState({ tabs: { t1: { ...base, id: "t1", title: "one.sql", profileId: "p", database: "AppDb", ...extra } as never }, order: ["t1"], activeId: "t1", mru: ["t1"], lastBinding: undefined });
}
const connected = (caps?: object) => useConnections.setState({ disconnected: {}, servers: { p: { profileId: "p", status: "connected", sessionId: "s", databases: [], caps } } } as never);

beforeEach(() => {
  vi.clearAllMocks();
  width = 1920;
  listeners.clear();
  window.matchMedia = ((q: string) => {
    const px = Number(/min-width:\s*(\d+)px/.exec(q)?.[1] ?? 0);
    return {
      get matches() { return width >= px; },
      media: q, onchange: null, addListener() {}, removeListener() {}, dispatchEvent: () => false,
      addEventListener: (_: string, l: () => void) => listeners.add(l),
      removeEventListener: (_: string, l: () => void) => listeners.delete(l),
    };
  }) as unknown as typeof window.matchMedia;
  useUi.setState({ palette: null, dialogs: [] });
  useExecutions.setState({ views: {} });
  useProfiles.setState({ profiles: [profile("mssql") as never], groups: [] });
  connected();
  setTab();
});
afterEach(() => {
  cleanup();
  window.matchMedia = realMatchMedia;
});

const toolbar = () => screen.getByRole("toolbar", { name: "Database tools" });
const tool = (name: RegExp) => within(toolbar()).getByRole("button", { name });
const ERD = /^ER diagram/;
const IMPORT = /^Import/;
const COMPARE = /^Compare$/;
const MONITOR = /^Activity monitor/;
const unavailable = (el: HTMLElement, why: string | null | undefined) => {
  expect(el).toHaveAttribute("aria-disabled", "true");
  expect(el).toHaveAttribute("title", why);
};
const available = (el: HTMLElement) => expect(el).not.toHaveAttribute("aria-disabled");
const menuItem = (name: string) => screen.getByRole("menuitem", { name: new RegExp(`^${name.replace(/[.*+?^${}()|[\]\\]/g, "\\$&")}`) });

describe.each([...ENGINE_LIST.map((e) => [e, ENGINES[e].shortLabel] as const), ["mySql", "MariaDB"] as const])("database tools on %s (%s)", (engine, name) => {
  const caps = ENGINE_TOOL_CAPS[engine];
  beforeEach(() => {
    useProfiles.setState({ profiles: [profile(engine, name) as never], groups: [] });
    connected(caps);
  });

  it("each tool is available, or greyed in place with the engine's reason in its tooltip", async () => {
    render(<TopBar layout="row2" />);
    available(tool(ERD));
    for (const [re, c] of [[IMPORT, caps.import], [MONITOR, caps.monitor]] as const) {
      if (c.available) available(tool(re));
      else unavailable(tool(re), c.reason);
    }
    const compare = tool(COMPARE);
    if (!caps.schemaCompare.available && !caps.dataCompare.available) {
      unavailable(compare, `${caps.schemaCompare.reason} ${caps.dataCompare.reason}`);
      return;
    }
    available(compare);
    await userEvent.setup().click(compare);
    for (const [label, c] of [["Schema compare…", caps.schemaCompare], ["Data compare…", caps.dataCompare]] as const) {
      if (c.available) expect(menuItem(label)).not.toHaveAttribute("aria-disabled");
      else {
        expect(menuItem(label)).toHaveAttribute("aria-disabled", "true");
        expect(menuItem(label)).toHaveTextContent(c.reason!);
      }
    }
  });

  it("without a database picked, the ER diagram waits for one by the engine's own word for it", () => {
    const noun = engine === "cassandra" ? "keyspace" : "database";
    setTab({ database: undefined });
    render(<TopBar layout="row2" />);
    unavailable(tool(ERD), `Choose a ${noun} for this tab first`);
    cleanup();
    useTabs.setState({ tabs: {}, order: [], activeId: undefined, mru: [], lastBinding: { profileId: "p" } });
    render(<TopBar layout="row2" />);
    unavailable(tool(ERD), `Open a query or choose a ${noun} first`);
  });

  it("before the server says what it supports (not connected, in memory) the engine decides, in words the server's reason begins with", async () => {
    connected();
    render(<TopBar layout="row2" />);
    const same = (el: HTMLElement, c: { available: boolean; reason?: string | null }) => {
      if (c.available) return available(el);
      expect(el).toHaveAttribute("aria-disabled", "true");
      expect(c.reason).toContain(el.getAttribute("title")!.replace(/\.$/, ""));
    };
    same(tool(IMPORT), caps.import);
    if (caps.monitor.available) available(tool(MONITOR));
    else expect(tool(MONITOR)).toHaveAttribute("aria-disabled", "true");
    if (caps.schemaCompare.available || caps.dataCompare.available) available(tool(COMPARE));
    else unavailable(tool(COMPARE), `Schema compare is not available for ${name} yet. Data compare is not available for ${name} yet.`);
  });

  it("below 1280 px the folded Tools ▾ menu gives every tool with the same reasons", async () => {
    resize(1100);
    render(<TopBar layout="row2" />);
    await userEvent.setup().click(tool(/^Database tools$/));
    const expectItem = (label: string, c: { available: boolean; reason?: string | null }) => {
      if (c.available) return expect(menuItem(label)).not.toHaveAttribute("aria-disabled");
      expect(menuItem(label)).toHaveAttribute("aria-disabled", "true");
      expect(menuItem(label)).toHaveTextContent(c.reason!);
    };
    expectItem("ER diagram", { available: true });
    expectItem("Import data…", caps.import);
    expectItem("Schema compare…", caps.schemaCompare);
    expectItem("Data compare…", caps.dataCompare);
    expectItem("Activity monitor", caps.monitor);
  });
});

describe("database tools: widths", () => {
  const text = () => toolbar().textContent;

  it("labelled from 1600 px, icons only from 1280 px (names and shortcuts stay in the name and tooltip), Tools ▾ below", () => {
    render(<TopBar layout="row2" />);
    expect(text()).toBe("ER diagramImportCompareMonitor");
    resize(TOOLS_LABEL_PX - 1);
    expect(text()).toBe("");
    expect(within(toolbar()).getAllByRole("button").map((b) => b.getAttribute("aria-label"))).toEqual(["ER diagram (Ctrl+Shift+E)", "Import (Ctrl+Alt+I)", "Compare", "Activity monitor"]);
    expect(tool(ERD)).toHaveAttribute("title", "ER diagram: the tables of the statement at the cursor, else every table (Ctrl+Shift+E)");
    resize(TOOLS_FOLD_PX);
    expect(within(toolbar()).getAllByRole("button")).toHaveLength(4);
    resize(TOOLS_FOLD_PX - 1);
    expect(within(toolbar()).getAllByRole("button").map((b) => b.getAttribute("aria-label"))).toEqual(["Database tools"]);
    expect(text()).toBe("Tools");
    resize(TOOLS_LABEL_PX);
    expect(text()).toBe("ER diagramImportCompareMonitor");
  });

  it("the one-row layout keeps the tools before the search, history and settings, and steps later: its bar also holds row 1's items", () => {
    render(<TopBar />);
    const bars = screen.getAllByRole("toolbar").map((b) => b.getAttribute("aria-label"));
    expect(bars).toEqual(["Query", "Database tools", "App"]);
    const names = () => within(toolbar()).getAllByRole("button").map((b) => b.getAttribute("aria-label"));
    resize(ONE_ROW_TOOLS_LABEL_PX - 1);
    expect(text()).toBe("");
    expect(names()).toHaveLength(4);
    resize(ONE_ROW_TOOLS_LABEL_PX);
    expect(text()).toBe("ER diagramImportCompareMonitor");
    resize(ONE_ROW_TOOLS_FOLD_PX);
    expect(text()).toBe("");
    expect(names()).toHaveLength(4);
    resize(ONE_ROW_TOOLS_FOLD_PX - 1);
    expect(names()).toEqual(["Database tools"]);
    expect(text()).toBe("Tools");
    resize(ONE_ROW_COMPACT_PX - 1);
    // Its icon alone, no caret: the name and the tooltip say what it is.
    expect(names()).toEqual(["Database tools"]);
    expect(text()).toBe("");
    expect(tool(/^Database tools$/).querySelectorAll("svg")).toHaveLength(1);
  });

  it("the tools are one Tab stop with ←/→ inside, as the bar's other toolbars", () => {
    render(<TopBar layout="row2" />);
    const items = within(toolbar()).getAllByRole("button");
    expect(items.filter((b) => b.tabIndex === 0)).toEqual([items[0]]);
    items[0].focus();
    fireEvent.keyDown(items[0], { key: "End" });
    expect(document.activeElement).toBe(items.at(-1));
  });
});

describe("database tools: what they act on", () => {
  it("each runs the palette's command, which opens on the active tab's connection (or the last tab's)", async () => {
    const user = userEvent.setup();
    render(<TopBar layout="row2" />);
    await user.click(tool(ERD));
    await user.click(tool(IMPORT));
    await user.click(tool(MONITOR));
    await user.click(tool(COMPARE));
    await user.click(menuItem("Schema compare…"));
    await user.click(tool(COMPARE));
    await user.click(menuItem("Data compare…"));
    for (const id of ["erd.open", "import.open", "monitor.open", "compare.schema", "compare.data"]) expect(h.cmd[id]).toHaveBeenCalledTimes(1);
  });

  it("ArrowDown on Compare opens its menu", () => {
    render(<TopBar layout="row2" />);
    fireEvent.keyDown(tool(COMPARE), { key: "ArrowDown" });
    expect(screen.getByRole("menu", { name: "Compare" })).toBeInTheDocument();
  });

  it("no tab and no last connection: ER diagram, Import and Monitor wait for one and say so; Compare opens with both sides to pick", async () => {
    useTabs.setState({ tabs: {}, order: [], activeId: undefined, mru: [], lastBinding: undefined });
    render(<TopBar layout="row2" />);
    for (const re of [ERD, IMPORT, MONITOR]) unavailable(tool(re), "Open a query or choose a connection first");
    await userEvent.setup().click(tool(ERD));
    expect(h.cmd["erd.open"]).not.toHaveBeenCalled();
    available(tool(COMPARE));
  });

  it("a tab without a connection: the three wait for one", () => {
    setTab({ profileId: undefined, database: undefined });
    render(<TopBar layout="row2" />);
    for (const re of [ERD, IMPORT, MONITOR]) unavailable(tool(re), "Choose a connection for this tab first");
    available(tool(COMPARE));
  });

  it("a tab on a server without a database picked: ER diagram and Import wait for one; Monitor opens", () => {
    setTab({ database: undefined });
    render(<TopBar layout="row2" />);
    for (const re of [ERD, IMPORT]) unavailable(tool(re), "Choose a database for this tab first");
    available(tool(MONITOR));
  });

  it("no tab, the last tab's server known but no database: the reason names no tab", () => {
    useTabs.setState({ tabs: {}, order: [], activeId: undefined, mru: [], lastBinding: { profileId: "p" } });
    render(<TopBar layout="row2" />);
    for (const re of [ERD, IMPORT]) unavailable(tool(re), "Open a query or choose a database first");
    available(tool(MONITOR));
  });

  it("a tool tab in front (no query tab active): the tools act on the last tab's connection, with its engine's reasons", async () => {
    useProfiles.setState({ profiles: [profile("sqlite", "App") as never], groups: [] });
    connected(ENGINE_TOOL_CAPS.sqlite);
    useTabs.setState({ tabs: {}, order: [], activeId: undefined, mru: [], lastBinding: { profileId: "p", database: "main" } });
    render(<TopBar layout="row2" />);
    available(tool(ERD));
    unavailable(tool(MONITOR), ENGINE_TOOL_CAPS.sqlite.monitor.reason);
    await userEvent.setup().click(tool(ERD));
    expect(h.cmd["erd.open"]).toHaveBeenCalledTimes(1);
  });

  it("a server the user disconnected, or whose connection is lost: every tool on it says so; nothing reconnects behind the user's back", async () => {
    useConnections.setState({ disconnected: { p: true }, servers: {} } as never);
    render(<TopBar layout="row2" />);
    for (const re of [ERD, IMPORT, MONITOR, COMPARE]) unavailable(tool(re), "Srv is disconnected. Connect to it again first");
    await userEvent.setup().click(tool(MONITOR));
    expect(h.cmd["monitor.open"]).not.toHaveBeenCalled();
    act(() => useConnections.setState({ disconnected: {}, servers: { p: { profileId: "p", status: "error", databases: [] } } } as never));
    for (const re of [ERD, IMPORT, MONITOR, COMPARE]) unavailable(tool(re), "The connection to Srv is lost. Reconnect first");
    act(() => connected());
    for (const re of [ERD, IMPORT, MONITOR, COMPARE]) available(tool(re));
  });

  it("a lost SQLite file (picked again later) keeps the engine's own reason on Monitor: a reconnect would not bring one", () => {
    useProfiles.setState({ profiles: [profile("sqlite", "App") as never], groups: [] });
    useConnections.setState({ disconnected: {}, servers: { p: { profileId: "p", status: "error", databases: [], repick: true, caps: ENGINE_TOOL_CAPS.sqlite } } } as never);
    setTab({ database: "main" });
    render(<TopBar layout="row2" />);
    unavailable(tool(MONITOR), ENGINE_TOOL_CAPS.sqlite.monitor.reason);
    // The way back is picking the file again, not a reconnect.
    for (const re of [ERD, IMPORT, COMPARE]) unavailable(tool(re), "App's file must be picked again first: Edit profile ▸ Re-pick file…");
  });

  it("an in-memory DuckDB (no explorer session, so no capabilities yet): what DuckDB lacks is greyed; the others open", () => {
    useProfiles.setState({ profiles: [profile("duckDb", "Scratch") as never], groups: [] });
    useConnections.setState({ disconnected: {}, servers: { p: { profileId: "p", status: "connected", databases: [], memory: true } } } as never);
    render(<TopBar layout="row2" />);
    unavailable(tool(MONITOR), "DuckDB has no activity monitor");
    unavailable(tool(COMPARE), "Schema compare is not available for DuckDB yet. Data compare is not available for DuckDB yet.");
    for (const re of [ERD, IMPORT]) available(tool(re));
  });
});
