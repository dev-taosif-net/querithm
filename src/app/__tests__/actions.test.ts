import { tableFromArrays } from "apache-arrow";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

const h = vi.hoisted(() => {
  const notify = new Map<string, ((p: any) => void)[]>();
  const models = new Map<string, any>();
  return {
    notify,
    models,
    rpc: vi.fn(),
    shell: { secretEndConnection: vi.fn(async () => {}), resultsDiscard: vi.fn(async () => {}), secretExists: vi.fn(async () => true), restart: vi.fn(async () => {}) },
    editor: undefined as any,
    stream: vi.fn(),
    stopStream: vi.fn((_id: string) => false),
    isStreaming: vi.fn((_id: string) => false),
    stopAll: vi.fn((): string[] => []),
    resolvePending: vi.fn(async (_id: string) => true),
    markers: vi.fn(),
    exec: { sql: "select 1", lineOffset: 1, isSelection: false },
    /** The quick-diff baselines set (setBaseline in editor/quickDiff): [tabId, text]. */
    baselines: [] as [string, string][],
    /** The selection bar's hide (editor/selectionBar hideSelectionBars). */
    hideBars: vi.fn(),
  };
});
vi.mock("../../editor/selectionBar", () => ({ hideSelectionBars: () => h.hideBars() }));
vi.mock("../../editor/quickDiff", () => ({ setBaseline: (tabId: string, text: string) => void h.baselines.push([tabId, text]) }));

vi.mock("../../ipc/client", async (orig) => {
  const real = await orig<typeof import("../../ipc/client")>();
  return {
    ...real,
    rpc: h.rpc,
    shell: h.shell,
    onNotify: (m: string, cb: (p: any) => void) => {
      h.notify.set(m, [...(h.notify.get(m) ?? []), cb]);
      return () => h.notify.set(m, (h.notify.get(m) ?? []).filter((x) => x !== cb));
    },
  };
});
vi.mock("../../ipc/frames", () => ({
  streamExecution: (...a: any[]) => h.stream(...a),
  stopStream: (id: string) => h.stopStream(id),
  isStreaming: (id: string) => h.isStreaming(id),
  stopAllStreams: () => h.stopAll(),
  ResultsDroppedError: class ResultsDroppedError extends Error {},
}));
vi.mock("../../editor/monaco", () => ({ monaco: { editor: { setModelMarkers: (...a: any[]) => h.markers(...a) }, MarkerSeverity: { Error: 8 } } }));
vi.mock("../../editor/completion", () => ({
  undeclaredParameters: (sql: string) => (sql.includes("@p") ? ["@p"] : []),
  unsetUserVariables: () => [],
  statementBoundsAt: () => ({ start: 0, end: 8 }),
  // The real token-based title has its own tests (statementTitle.test.ts); here a stand-in that names UPDATEs.
  statementTitle: (sql: string) => (sql.startsWith("UPDATE ") ? `UPDATE ${sql.split(" ")[1]}` : undefined),
}));
vi.mock("../../results/gridEdit", () => ({ resolvePendingEdits: (id: string) => h.resolvePending(id) }));
vi.mock("../../editor/editors", () => ({
  languageFor: (e?: string) => (e === "pg" ? "pgsql" : "tsql"),
  createModel: (id: string, text: string, lang: string) => {
    const m = {
      text, lang,
      getValue: () => m.text,
      setValue: (v: string) => void (m.text = v),
      getLanguageId: () => m.lang,
      getLineCount: () => 3,
      getLineMaxColumn: () => 20,
      getOffsetAt: () => 0,
      getPositionAt: () => ({ lineNumber: 1 }),
    };
    h.models.set(id, m);
    return m;
  },
  getModel: (id: string) => h.models.get(id),
  setModelLanguage: (id: string, lang: string) => { const m = h.models.get(id); if (m) m.lang = lang; },
  disposeModel: (id: string) => h.models.delete(id),
  editorForTab: () => h.editor,
  commandEditor: () => h.editor,
  executableText: () => h.exec,
}));

import { RpcError } from "../../ipc/client";
import { useTabs } from "../../store/tabs";
import { useToolTabs } from "../../store/toolTabs";
import { useUi } from "../../store/ui";
import { useProfiles } from "../../store/profiles";
import { useConnections } from "../../store/connections";
import { useExecutions } from "../../store/executions";
import { executionData, ExecutionData } from "../../results/model";
import { stagings } from "../../results/staging";
import { ledgerItems } from "../../results/ledger";
import { flushSettings, useSettings } from "../../store/settings";
import { useClosedTabs } from "../../store/closedTabs";
import { displayKeys } from "../shortcuts";
import { tabTitleText } from "../tabTitle";
import * as A from "../actions";
import { ENGINE_RUN_CAPS } from "../../testing/engineToolCaps";
import { DIALECTS, ENGINE_LIST } from "../../engines";
import { tabSnapKey, useSnapshots } from "../../store/snapshots";
import { resetAnnouncer, useAnnounce } from "../../store/announce";
import { applyBusyKey, busySource, cancelBusy, resetBusy, txBusyKey, TX_BUSY, useBusy } from "../busy";

const ms: any = { id: "ms1", name: "Sales", engine: "mssql", environment: "dev", auth: "windows", databaseDefault: "master" };
const pg: any = { id: "pg1", name: "Pg", engine: "pg", environment: "dev", auth: "trust", databaseDefault: "postgres" };

/** Answers the next dialog of `kind` by calling its resolve with `value`. */
function answer(kind: string, value: unknown) {
  const d = useUi.getState().dialogs.find((x) => x.kind === kind) as any;
  expect(d, `dialog ${kind} is open`).toBeTruthy();
  d.resolve(value);
}
const tick = () => new Promise((r) => setTimeout(r, 0));
const dialogOf = (kind: string) => useUi.getState().dialogs.find((x) => x.kind === kind) as any;
const toasts = () => useUi.getState().toasts.map((t) => t.text);
const tabOf = (id: string) => useTabs.getState().tabs[id];

function reset() {
  vi.clearAllMocks();
  resetBusy();
  h.notify.clear();
  executionData.clear();
  h.models.clear();
  h.editor = undefined;
  h.exec = { sql: "select 1", lineOffset: 1, isSelection: false };
  h.resolvePending.mockResolvedValue(true);
  h.rpc.mockReset();
  h.stream.mockReset();
  h.stream.mockReturnValue({ done: Promise.resolve(), cancel() {} });
  A.workspaceHooks.onTabAdded = undefined;
  A.workspaceHooks.onTabRemoved = undefined;
  A.workspaceHooks.activate = undefined;
  useTabs.setState({ tabs: {}, order: [], activeId: undefined, mru: [], lastBinding: undefined });
  useUi.setState({ dialogs: [], palette: null, toasts: [], banner: null });
  useProfiles.setState({ profiles: [ms, pg], groups: [] });
  useConnections.setState({ servers: {}, order: [], disconnected: {} });
  useExecutions.setState({ views: {} });
}

beforeEach(async () => {
  // A settings save an earlier test scheduled (a connect touches recentProfiles; 400 ms debounce) is written now, into
  // a mock that answers nothing, so it never lands in this test's rpc calls when the suite runs slowly.
  h.rpc.mockReset();
  await flushSettings();
  reset();
});

describe("newQueryTab", () => {
  it("creates a model and tab bound to the requested profile, using the engine language and default database", () => {
    const hook = vi.fn();
    A.workspaceHooks.onTabAdded = hook;
    h.rpc.mockResolvedValue({});
    const id = A.newQueryTab({ profileId: "pg1", text: "select 1" });
    expect(useTabs.getState().tabs[id]).toMatchObject({ profileId: "pg1", database: "postgres" });
    expect(h.models.get(id).lang).toBe("pgsql");
    expect(hook).toHaveBeenCalledWith(id, true, false);
    const id2 = A.newQueryTab({ profileId: "ms1", activate: false, atEnd: true, title: "x.sql" });
    expect(h.models.get(id2).lang).toBe("tsql");
    expect(hook).toHaveBeenLastCalledWith(id2, false, true);
    expect(useTabs.getState().tabs[id2].title).toBe("x.sql");
  });

  it("inherits the active tab's connection and gives sequential untitled names", () => {
    const a = A.newQueryTab({ profileId: "ms1", database: "db1" });
    const b = A.newQueryTab();
    expect(useTabs.getState().tabs[b]).toMatchObject({ profileId: "ms1", database: "db1" });
    expect(useTabs.getState().tabs[a].title).toMatch(/^SQLQuery\d+\.sql$/);
    expect(useTabs.getState().tabs[b].title).not.toBe(useTabs.getState().tabs[a].title);
    expect(A.activeTabState()?.id).toBe(b);
  });

  it.each([["ms1", "pg1"], ["pg1", "ms1"]])(
    "a new query on server %s while the active tab is on %s starts in that server's database in use, else its default",
    (target, other) => {
      const p = useProfiles.getState().byId(target)!;
      // No tab on the target server: the profile default.
      A.newQueryTab({ profileId: other, database: "OtherDb" });
      expect(tabOf(A.newQueryTab({ profileId: target }))).toMatchObject({ profileId: target, database: p.databaseDefault });
      // Tabs on the target server: the database of the most recently used one, even when another server's tab is active.
      const t1 = A.newQueryTab({ profileId: target, database: "Sales" });
      A.newQueryTab({ profileId: target, database: "Hr" });
      useTabs.getState().setActive(t1);
      A.newQueryTab({ profileId: other, database: "OtherDb" });
      expect(tabOf(A.newQueryTab({ profileId: target }))).toMatchObject({ profileId: target, database: "Sales" });
    },
  );

  it("a server with no tabs and no profile default starts in the database its explorer session landed in", () => {
    useProfiles.setState({ profiles: [{ ...ms, databaseDefault: null }, pg] });
    expect(tabOf(A.newQueryTab({ profileId: "ms1" })).database).toBeUndefined();
    useTabs.setState({ tabs: {}, order: [], activeId: undefined, mru: [] });
    useConnections.setState({ servers: { ms1: { profileId: "ms1", status: "connected", database: "Warehouse", databases: [] } } });
    A.newQueryTab({ profileId: "pg1" });
    expect(tabOf(A.newQueryTab({ profileId: "ms1" }))).toMatchObject({ profileId: "ms1", database: "Warehouse" });
  });

  it("workspace restore order: a tab asked for with no connection (\"\") stays unbound after a bound one, which is the active tab then", () => {
    const a = A.newQueryTab({ profileId: "ms1", database: "Sales", activate: false, atEnd: true });
    expect(A.activeTabState()?.id).toBe(a);
    // undefined means "inherit": what a restored tab without a connection used to get.
    expect(tabOf(A.newQueryTab({ profileId: undefined, activate: false, atEnd: true }))).toMatchObject({ profileId: "ms1", database: "Sales" });
    expect(tabOf(A.newQueryTab({ profileId: "", database: "Sales", activate: false, atEnd: true }))).toMatchObject({ profileId: undefined, database: undefined });
  });

  it("does not inherit from a disconnected server", () => {
    A.newQueryTab({ profileId: "ms1" });
    useConnections.setState({ disconnected: { ms1: true } });
    const id = A.newQueryTab();
    expect(useTabs.getState().tabs[id].profileId).toBeUndefined();
  });
});

describe("a new query after every tab is closed", () => {
  const profileOn = (engine: string): any => ({ id: `p-${engine}`, name: engine, engine, environment: "dev", auth: "trust", databaseDefault: "def" });

  it.each(ENGINE_LIST)("opens on the server and database the last tab was on (%s)", async (engine) => {
    useProfiles.setState({ profiles: [ms, pg, profileOn(engine)], groups: [] });
    const id = A.newQueryTab({ profileId: `p-${engine}`, database: "Orders" });
    h.rpc.mockResolvedValue(undefined);
    expect(await A.closeTab(id)).toBe(true);
    expect(A.activeTabState()).toBeUndefined();
    expect(A.inheritedBinding()).toEqual({ profileId: `p-${engine}`, database: "Orders" });
    expect(tabOf(A.newQueryTab())).toMatchObject({ profileId: `p-${engine}`, database: "Orders" });
    // The notebook's new tab takes the same connection.
    useTabs.getState().remove(useTabs.getState().activeId!);
    expect(A.newQueryTabBinding()).toEqual({ profileId: `p-${engine}`, database: "Orders" });
  });

  it("a tool tab in front: a new query opens on the query tab that was in front before it", () => {
    A.newQueryTab({ profileId: "pg1", database: "reports" });
    useTabs.getState().setActive(undefined);
    expect(tabOf(A.newQueryTab())).toMatchObject({ profileId: "pg1", database: "reports" });
  });

  it("not on a server the user disconnected since, nor on a deleted profile", async () => {
    const id = A.newQueryTab({ profileId: "ms1", database: "Sales" });
    h.rpc.mockResolvedValue(undefined);
    await A.closeTab(id);
    useConnections.setState({ disconnected: { ms1: true } });
    const unbound = A.newQueryTab();
    expect(tabOf(unbound).profileId).toBeUndefined();
    useTabs.getState().remove(unbound);
    useTabs.setState({ lastBinding: { profileId: "gone", database: "x" } });
    expect(A.inheritedBinding()).toBeUndefined();
    expect(tabOf(A.newQueryTab()).profileId).toBeUndefined();
  });

  it("a connection asked for wins over the last tab's; on the same server the last tab's database is kept", async () => {
    const id = A.newQueryTab({ profileId: "ms1", database: "Sales" });
    h.rpc.mockResolvedValue(undefined);
    await A.closeTab(id);
    expect(tabOf(A.newQueryTab({ profileId: "pg1" }))).toMatchObject({ profileId: "pg1", database: "postgres" });
    useTabs.setState({ tabs: {}, order: [], activeId: undefined, mru: [], lastBinding: { profileId: "ms1", database: "Sales" } });
    expect(tabOf(A.newQueryTab({ profileId: "ms1" }))).toMatchObject({ profileId: "ms1", database: "Sales" });
    useTabs.setState({ tabs: {}, order: [], activeId: undefined, mru: [], lastBinding: { profileId: "ms1", database: "Sales" } });
    expect(tabOf(A.newQueryTab({ profileId: "" })).profileId).toBeUndefined();
  });
});

describe("closeTab", () => {
  it("returns true for an unknown tab and false when pending edits are cancelled", async () => {
    expect(await A.closeTab("nope")).toBe(true);
    const id = A.newQueryTab();
    h.resolvePending.mockResolvedValue(false);
    expect(await A.closeTab(id)).toBe(false);
    expect(useTabs.getState().tabs[id]).toBeTruthy();
  });

  it("closes the session, executions, trace and debugger of a plain tab", async () => {
    h.rpc.mockResolvedValue(undefined);
    const removed = vi.fn();
    A.workspaceHooks.onTabRemoved = removed;
    const id = A.newQueryTab({ profileId: "ms1" });
    useTabs.getState().update(id, { sessionId: "s1", traceId: "tr", debugId: "dbg", executions: ["e1"] });
    expect(await A.closeTab(id)).toBe(true);
    const calls = h.rpc.mock.calls.map((c) => c[0]);
    expect(calls).toEqual(expect.arrayContaining(["trace.stop", "debug.detach", "session.close", "query.close"]));
    expect(h.stopStream).toHaveBeenCalledWith("e1"); // its poll loop stops and the shell drops its frames
    expect(removed).toHaveBeenCalledWith(id);
    // Its model is disposed, which makes the language providers send lang.forget for the docId (M12, providers.test).
    expect(h.models.has(id)).toBe(false);
    expect(useTabs.getState().tabs[id]).toBeUndefined();
    expect(h.models.has(id)).toBe(false);
  });

  it("tolerates failing cleanup calls", async () => {
    h.rpc.mockRejectedValue(new Error("down"));
    const id = A.newQueryTab({ profileId: "ms1" });
    useTabs.getState().update(id, { sessionId: "s1", traceId: "tr", debugId: "d", executions: ["e1"] });
    expect(await A.closeTab(id)).toBe(true);
  });

  it("with an open transaction: cancel keeps the tab", async () => {
    const id = A.newQueryTab({ profileId: "ms1" });
    useTabs.getState().update(id, { sessionId: "s1", txState: "open" });
    const p = A.closeTab(id);
    await tick();
    answer("txClose", "cancel");
    expect(await p).toBe(false);
    expect(useTabs.getState().tabs[id]).toBeTruthy();
  });

  it.each(["commit", "rollback"] as const)("with an open transaction: %s runs the tx action then closes", async (choice) => {
    h.rpc.mockImplementation(async (m: string) => (m.startsWith("tx.") ? { txState: "none" } : undefined));
    const id = A.newQueryTab({ profileId: "ms1" });
    useTabs.getState().update(id, { sessionId: "s1", txState: "open" });
    const p = A.closeTab(id);
    await tick();
    answer("txClose", choice);
    expect(await p).toBe(true);
    expect(h.rpc.mock.calls.map((c) => c[0])).toContain(`tx.${choice}`);
    expect(useTabs.getState().tabs[id]).toBeUndefined();
  });

  it("with a transaction state that cannot be read (unknown): asks like an open one, and cancel keeps the tab (M9)", async () => {
    const id = A.newQueryTab({ profileId: "ms1" });
    useTabs.getState().update(id, { sessionId: "s1", txState: "unknown" });
    const p = A.closeTab(id);
    await tick();
    answer("txClose", "cancel");
    expect(await p).toBe(false);
    expect(tabOf(id)).toBeTruthy();
    expect(h.rpc.mock.calls.map((c) => c[0])).not.toContain("session.close");
  });

  it("with an unknown state: a rollback that still leaves it unknown keeps the tab (M9)", async () => {
    h.rpc.mockImplementation(async (m: string) => (m.startsWith("tx.") ? { txState: "unknown" } : undefined));
    const id = A.newQueryTab({ profileId: "ms1" });
    useTabs.getState().update(id, { sessionId: "s1", txState: "unknown" });
    const p = A.closeTab(id);
    await tick();
    answer("txClose", "rollback");
    expect(await p).toBe(false);
    expect(tabOf(id)).toBeTruthy();
    expect(h.rpc.mock.calls.map((c) => c[0])).not.toContain("session.close");
  });

  it("settleTab asks the quit wording and leaves the tab in place (H4)", async () => {
    h.rpc.mockImplementation(async (m: string) => (m.startsWith("tx.") ? { txState: "none" } : undefined));
    const id = A.newQueryTab({ profileId: "ms1" });
    useTabs.getState().update(id, { sessionId: "s1", txState: "open" });
    const p = A.settleTab(id, { quit: true });
    await tick();
    expect(dialogOf("txClose")).toMatchObject({ quit: true });
    answer("txClose", "rollback");
    expect(await p).toBe(true);
    expect(tabOf(id)).toMatchObject({ txState: "none" });
    expect(h.rpc.mock.calls.map((c) => c[0])).not.toContain("session.close");
  });

  it("with an open transaction: a commit that fails keeps the tab, so the transaction can still be ended", async () => {
    h.rpc.mockImplementation(async (m: string) => {
      if (m === "tx.commit") throw new Error("deadlock victim");
    });
    const id = A.newQueryTab({ profileId: "ms1" });
    useTabs.getState().update(id, { sessionId: "s1", txState: "open" });
    const p = A.closeTab(id);
    await tick();
    answer("txClose", "commit");
    expect(await p).toBe(false);
    expect(tabOf(id)).toBeTruthy();
    expect(h.rpc.mock.calls.map((c) => c[0])).not.toContain("session.close");
    expect(toasts().join()).toMatch(/deadlock victim/);
  });
});

describe("closeTab on a running tab (D20)", () => {
  function running(profileId = "ms1") {
    const id = A.newQueryTab({ profileId });
    useTabs.getState().update(id, { sessionId: "s1", busy: true, activeExecutionId: "e1" });
    useExecutions.setState({ views: { e1: { id: "e1", tabId: id, state: "running" } as any } });
    return id;
  }

  it("asks first; Keep tab cancels nothing and keeps the tab", async () => {
    const id = running();
    const p = A.closeTab(id);
    await tick();
    expect(dialogOf("busyClose")).toBeTruthy();
    answer("busyClose", false);
    expect(await p).toBe(false);
    expect(h.rpc).not.toHaveBeenCalledWith("query.cancel", expect.anything());
    expect(tabOf(id)).toBeTruthy();
  });

  it.each(["ms1", "pg1"])("on %s: cancels the query, waits for it to stop, then closes", async (profileId) => {
    h.rpc.mockImplementation(async (m: string) => (m === "session.state" ? { txState: "none" } : m === "query.cancel" ? { cancelled: true } : undefined));
    const id = running(profileId);
    const p = A.closeTab(id);
    await tick();
    answer("busyClose", true);
    await tick();
    expect(h.rpc).toHaveBeenCalledWith("query.cancel", { executionId: "e1" });
    expect(tabOf(id)).toBeTruthy(); // still running: not closed yet
    useTabs.getState().update(id, { busy: false });
    expect(await p).toBe(true);
    expect(tabOf(id)).toBeUndefined();
    expect(h.rpc.mock.calls.map((c) => c[0])).toContain("session.close");
  });

  it("asks about a transaction the cancelled batch left open, even when the store had not heard of it yet", async () => {
    h.rpc.mockImplementation(async (m: string) => (m === "session.state" ? { txState: "open", txStartedAt: 1, spid: 53 } : undefined));
    const id = running();
    const p = A.closeTab(id);
    await tick();
    answer("busyClose", true);
    await tick();
    useTabs.getState().update(id, { busy: false });
    await tick();
    await tick();
    expect(dialogOf("txClose")).toBeTruthy();
    answer("txClose", "cancel");
    expect(await p).toBe(false);
    expect(tabOf(id)).toMatchObject({ txState: "open", spid: 53 });
    expect(h.rpc.mock.calls.map((c) => c[0])).not.toContain("session.close");
  });

  it("keeps the tab and says so when the query does not stop in time", async () => {
    vi.useFakeTimers();
    try {
      h.rpc.mockResolvedValue(undefined);
      const id = running();
      const p = A.closeTab(id);
      await vi.advanceTimersByTimeAsync(0);
      answer("busyClose", true);
      await vi.advanceTimersByTimeAsync(A.CLOSE_CANCEL_WAIT_MS);
      expect(await p).toBe(false);
      expect(tabOf(id)).toBeTruthy();
      expect(toasts().join()).toMatch(/has not stopped yet; the tab stays open/);
      expect(h.rpc.mock.calls.map((c) => c[0])).not.toContain("session.close");
    } finally {
      vi.useRealTimers();
    }
  });

  it("deleting the profile says the profile was kept, not the tab, when the query does not stop in time", async () => {
    vi.useFakeTimers();
    try {
      h.rpc.mockResolvedValue(undefined);
      const id = running();
      const p = A.settleTab(id, { deletingProfile: true });
      await vi.advanceTimersByTimeAsync(0);
      answer("busyClose", true);
      await vi.advanceTimersByTimeAsync(A.CLOSE_CANCEL_WAIT_MS);
      expect(await p).toBe(false);
      expect(toasts().join()).toMatch(/has not stopped yet; the profile was not deleted\. Try again once it has\./);
      expect(toasts().join()).not.toMatch(/tab stays open/);
    } finally {
      vi.useRealTimers();
    }
  });
});

describe("closeTab remembers the tab for Ctrl+Shift+T", () => {
  beforeEach(() => useClosedTabs.setState({ list: [] }));

  it.each([
    ["ms1", "SELECT TOP 1 * FROM [dbo].[t]"],
    ["pg1", 'SELECT * FROM "public"."t" LIMIT 1'],
  ])("keeps the text and binding of a tab on %s", async (profileId, sql) => {
    h.rpc.mockResolvedValue(undefined);
    const id = A.newQueryTab({ profileId, database: "app", text: sql, title: "orders.sql", filePath: "/w/orders.sql" });
    expect(await A.closeTab(id)).toBe(true);
    expect(useClosedTabs.getState().list).toEqual([
      expect.objectContaining({ title: "orders.sql", profileId, database: "app", sql, filePath: "/w/orders.sql" }),
    ]);
  });

  it("remember: false closes the tab (its session too) without keeping it for Reopen closed tab (the debugger's placeholder)", async () => {
    h.rpc.mockResolvedValue(undefined);
    const id = A.newQueryTab({ profileId: "pg1", database: "app", text: "-- waiting for the target to reach the function…", title: "🐞 order_total", readOnly: true });
    useTabs.getState().update(id, { sessionId: "s1" });
    expect(await A.closeTab(id, { remember: false })).toBe(true);
    expect(tabOf(id)).toBeUndefined();
    expect(h.rpc).toHaveBeenCalledWith("session.close", { sessionId: "s1", force: false });
    expect(useClosedTabs.getState().list).toEqual([]);
  });

  it("forgets an empty scratch tab", async () => {
    const id = A.newQueryTab({ text: "" });
    expect(await A.closeTab(id)).toBe(true);
    expect(useClosedTabs.getState().list).toEqual([]);
  });

  it("remembers nothing when the close is cancelled", async () => {
    const id = A.newQueryTab({ profileId: "ms1", text: "select 1" });
    useTabs.getState().update(id, { sessionId: "s1", txState: "open" });
    const p = A.closeTab(id);
    await tick();
    answer("txClose", "cancel");
    expect(await p).toBe(false);
    expect(useClosedTabs.getState().list).toEqual([]);
  });
});

describe("disconnectServer", () => {
  function setup() {
    const a = A.newQueryTab({ profileId: "ms1" });
    useTabs.getState().update(a, { sessionId: "s1" });
    useConnections.setState({ servers: { ms1: { profileId: "ms1", sessionId: "ex", status: "connected", databases: [] } }, order: ["ms1"] });
    return a;
  }
  it("refuses while a query runs", async () => {
    const a = setup();
    useTabs.getState().update(a, { busy: true });
    await A.disconnectServer("ms1");
    expect(toasts().join()).toMatch(/Cancel it/);
    expect(h.rpc).not.toHaveBeenCalled();
  });
  it("closes tab sessions and marks the server disconnected", async () => {
    h.rpc.mockResolvedValue(undefined);
    const a = setup();
    await A.disconnectServer("ms1");
    expect(useTabs.getState().tabs[a].sessionId).toBeUndefined();
    expect(useConnections.getState().disconnected.ms1).toBe(true);
  });
  it("asks before rolling back open transactions (singular and plural)", async () => {
    h.rpc.mockResolvedValue(undefined);
    const a = setup();
    useTabs.getState().update(a, { txState: "open" });
    let p = A.disconnectServer("ms1");
    await tick();
    expect(dialogOf("confirm").body).toMatch(/1 tab has an open transaction/);
    answer("confirm", false);
    await p;
    expect(useConnections.getState().disconnected.ms1).toBeUndefined();
    const b = A.newQueryTab({ profileId: "ms1" });
    useTabs.getState().update(b, { sessionId: "s2", txState: "open" });
    p = A.disconnectServer("ms1");
    await tick();
    expect(dialogOf("confirm").body).toMatch(/2 tabs have open transactions/);
    answer("confirm", true);
    await p;
    expect(useConnections.getState().disconnected.ms1).toBe(true);
  });
  it("asks about a tab whose transaction state is unknown too (M9)", async () => {
    h.rpc.mockResolvedValue(undefined);
    const a = setup();
    useTabs.getState().update(a, { txState: "unknown" });
    const p = A.disconnectServer("ms1");
    await tick();
    expect(dialogOf("confirm").body).toMatch(/1 tab may have an open transaction on this server/);
    answer("confirm", false);
    await p;
    expect(useConnections.getState().disconnected.ms1).toBeUndefined();
  });
});

describe("ensureSession", () => {
  it("throws for a closed tab or missing profile", async () => {
    await expect(A.ensureSession("zz")).rejects.toThrow("tab closed");
    const id = A.newQueryTab();
    await expect(A.ensureSession(id)).rejects.toThrow(/Choose a connection/);
  });
  it("returns the existing session without an rpc", async () => {
    const id = A.newQueryTab({ profileId: "ms1" });
    useTabs.getState().update(id, { sessionId: "have" });
    expect(await A.ensureSession(id)).toBe("have");
    expect(h.rpc).not.toHaveBeenCalled();
  });
  it.each([["ms1", "master"], ["pg1", "postgres"]])("opens a session for %s using the keyring (no secret asked)", async (pid, db) => {
    h.rpc.mockImplementation(async (m: string) => (m === "session.open" ? { sessionId: "s9", database: db } : undefined));
    useConnections.setState({ servers: { [pid]: { profileId: pid, sessionId: "ex", status: "connected", databases: [] } } });
    const id = A.newQueryTab({ profileId: pid });
    expect(await A.ensureSession(id)).toBe("s9");
    expect(h.rpc).toHaveBeenCalledWith("session.open", { profileId: pid, database: db, secret: null });
    expect(useTabs.getState().tabs[id].sessionId).toBe("s9");
  });
  it("a database file whose grant is gone: the error says how to pick it again; other errors pass through", async () => {
    const id = A.newQueryTab({ profileId: "pg1" });
    h.rpc.mockImplementation(async (m: string) => {
      if (m === "session.open") throw new RpcError("The database file was replaced.", -32000, "fileReplaced");
      return undefined;
    });
    await expect(A.ensureSession(id)).rejects.toThrow("The database file was replaced. Pick the file again: Edit profile ▸ Re-pick file…");
    h.rpc.mockImplementation(async (m: string) => {
      if (m === "session.open") throw new RpcError("busy", -32000, "busy");
      return undefined;
    });
    await expect(A.ensureSession(id)).rejects.toThrow(/^busy$/);
  });
  it("asks for a password for SQL auth when no explorer session and keyring empty; cancel throws", async () => {
    useProfiles.setState({ profiles: [{ ...ms, auth: "sql" }, pg] });
    h.shell.secretExists.mockResolvedValueOnce(false);
    const id = A.newQueryTab({ profileId: "ms1" });
    const p = A.ensureSession(id);
    p.catch(() => {});
    await tick();
    answer("password", null);
    await expect(p).rejects.toThrow("Connection cancelled.");
    // The user's own cancel, as the status item's Cancel on "Connecting…": callers end quietly (the debugger closes its
    // placeholder tab instead of saying "Debugger: Connection cancelled.").
    await expect(p).rejects.toBeInstanceOf(A.ConnectCancelled);
  });
  it("a run whose password prompt is cancelled says nothing and leaves no session error", async () => {
    useProfiles.setState({ profiles: [{ ...ms, auth: "sql" }, pg] });
    h.shell.secretExists.mockResolvedValueOnce(false);
    const id = A.newQueryTab({ profileId: "ms1" });
    const run = A.executeOnTab(id, "select 1", 1);
    await tick();
    answer("password", null);
    expect(await run).toBeUndefined();
    expect(toasts()).toEqual([]);
    expect(tabOf(id).sessionError).toBeUndefined();
  });
  it("asks again after expiry even with a connected explorer", async () => {
    useProfiles.setState({ profiles: [{ ...ms, auth: "sql", passwordRetention: "duration", passwordRetentionMinutes: 15 }, pg] });
    useConnections.setState({ servers: { ms1: { profileId: "ms1", sessionId: "explorer", status: "connected", databases: [] } } });
    h.shell.secretExists.mockResolvedValueOnce(false);
    const id = A.newQueryTab({ profileId: "ms1" });
    const pending = A.ensureSession(id);
    pending.catch(() => {});
    await tick();
    answer("password", null);
    await expect(pending).rejects.toThrow("Connection cancelled.");
    expect(useConnections.getState().servers.ms1.sessionId).toBe("explorer");
    expect(h.rpc).not.toHaveBeenCalledWith("session.open", expect.anything());
  });
  it("passes a typed secret and starts the explorer connection", async () => {
    useProfiles.setState({ profiles: [{ ...ms, auth: "sql" }, pg] });
    h.shell.secretExists.mockResolvedValueOnce(false);
    h.rpc.mockImplementation(async (m: string) => (m === "session.open" ? { sessionId: "s1", database: null } : m === "meta.databases" ? [] : { serverVersion: "v" }));
    const id = A.newQueryTab({ profileId: "ms1" });
    const p = A.ensureSession(id);
    await tick();
    answer("password", "hunter2");
    expect(await p).toBe("s1");
    expect(h.rpc).toHaveBeenCalledWith("session.open", expect.objectContaining({ secret: "hunter2" }));
  });
  it("asks to reconnect a disconnected server; declining throws ReconnectDeclined, accepting clears the flag", async () => {
    useConnections.setState({ disconnected: { ms1: true } });
    const id = A.newQueryTab({ profileId: "ms1" });
    let p = A.ensureSession(id);
    p.catch(() => {});
    await tick();
    answer("confirm", false);
    await expect(p).rejects.toBeInstanceOf(A.ReconnectDeclined);
    h.rpc.mockImplementation(async (m: string) => (m === "session.open" ? { sessionId: "s2" } : m === "meta.databases" ? [] : {}));
    p = A.ensureSession(id);
    await tick();
    answer("confirm", true);
    expect(await p).toBe("s2");
    expect(useConnections.getState().disconnected.ms1).toBeUndefined();
  });
});

describe("changeConnection / changeDatabase", () => {
  it("ignores unknown tabs, warns when busy, and prompts when a transaction is open", async () => {
    await A.changeConnection("zz", "ms1");
    const id = A.newQueryTab({ profileId: "ms1" });
    useTabs.getState().update(id, { busy: true });
    await A.changeConnection(id, "pg1");
    expect(toasts().join()).toMatch(/Cancel the running query before switching connection/);
    useTabs.getState().update(id, { busy: false, txState: "open" });
    let p = A.changeConnection(id, "pg1");
    await tick();
    answer("txSwitch", false);
    await p;
    expect(useTabs.getState().tabs[id].profileId).toBe("ms1");
    p = A.changeConnection(id, "pg1");
    await tick();
    h.rpc.mockResolvedValue(undefined);
    answer("txSwitch", true);
    await p;
    expect(useTabs.getState().tabs[id].profileId).toBe("pg1");
  });
  it.each([["pg1", "pgsql", "postgres"], ["ms1", "tsql", "master"]])("switches to %s: language %s, default db %s, old session closed", async (pid, lang, db) => {
    h.rpc.mockResolvedValue(undefined);
    const id = A.newQueryTab({ profileId: pid === "pg1" ? "ms1" : "pg1" });
    useTabs.getState().update(id, { sessionId: "old" });
    await A.changeConnection(id, pid);
    expect(h.rpc).toHaveBeenCalledWith("session.close", { sessionId: "old", force: true });
    expect(h.models.get(id).lang).toBe(lang);
    expect(useTabs.getState().tabs[id]).toMatchObject({ profileId: pid, database: db, sessionId: undefined });
    await A.changeConnection(id, pid, "custom");
    expect(useTabs.getState().tabs[id].database).toBe("custom");
  });
  // Between two cells of Run all the tab is neither busy nor sending: the cells that wait would run where the tab went.
  it("a notebook whose cells run or wait keeps its connection and database", async () => {
    const { notebookHooks } = await import("../../notebook/hooks");
    const id = A.newQueryTab({ profileId: "ms1", database: "a" });
    useTabs.getState().update(id, { notebook: true });
    notebookHooks.running = (tabId) => tabId === id;
    try {
      for (const change of [() => A.changeDatabase(id, "b"), () => A.changeConnection(id, "pg1")]) {
        useUi.setState({ toasts: [] });
        await change();
        expect(toasts()).toEqual([expect.stringMatching(/^Cells of this notebook are still running/)]);
      }
      expect(useTabs.getState().tabs[id]).toMatchObject({ profileId: "ms1", database: "a" });
      notebookHooks.running = () => false;
      await A.changeDatabase(id, "b");
      expect(useTabs.getState().tabs[id].database).toBe("b");
    } finally {
      delete notebookHooks.running;
    }
  });
  it("changeDatabase: guards, with and without a session, and error reporting", async () => {
    await A.changeDatabase("zz", "x");
    const id = A.newQueryTab({ profileId: "ms1", database: "a" });
    h.rpc.mockClear();
    await A.changeDatabase(id, "a");
    expect(h.rpc).not.toHaveBeenCalled();
    useTabs.getState().update(id, { busy: true });
    await A.changeDatabase(id, "b");
    expect(toasts().join()).toMatch(/before switching database/);
    useTabs.getState().update(id, { busy: false, txState: "open" });
    await A.changeDatabase(id, "b");
    expect(toasts().join()).toMatch(/Commit or roll back/);
    useTabs.getState().update(id, { txState: "none" });
    await A.changeDatabase(id, "b");
    expect(useTabs.getState().tabs[id].database).toBe("b");
    useTabs.getState().update(id, { sessionId: "s1" });
    h.rpc.mockResolvedValueOnce({ database: "c" });
    A.benchMarks.dbSwitch.length = 0;
    await A.changeDatabase(id, "c");
    expect(useTabs.getState().tabs[id].database).toBe("c");
    expect(A.benchMarks.dbSwitch).toHaveLength(0); // L3: not recorded without the bench harness
    A.benchMarks.on = true;
    h.rpc.mockResolvedValueOnce({ database: "c" });
    await A.changeDatabase(id, "c2");
    A.benchMarks.on = false;
    expect(A.benchMarks.dbSwitch.length).toBeGreaterThan(0);
    h.rpc.mockRejectedValueOnce(new Error("denied"));
    await A.changeDatabase(id, "d");
    expect(useTabs.getState().tabs[id].database).toBe("c");
    expect(toasts().join()).toMatch(/Could not switch to d: denied/);
  });
});

describe("runQuery", () => {
  function mkTab(pid = "ms1") {
    const id = A.newQueryTab({ profileId: pid, text: "select 1" });
    useTabs.getState().update(id, { sessionId: "s1" });
    return id;
  }
  const executed = () => h.rpc.mock.calls.filter((c) => c[0] === "query.execute");

  it("without a connection opens the connection palette", async () => {
    const id = A.newQueryTab();
    expect(await A.runQuery(id)).toBeUndefined();
    expect(useUi.getState().palette?.mode).toBe("connections");
    expect(await A.runQuery("zz")).toBeUndefined();
  });
  it("skips empty sql, busy tabs and cancelled pending edits", async () => {
    const id = mkTab();
    h.exec = { sql: "  ", lineOffset: 1, isSelection: false };
    expect(await A.runQuery(id)).toBeUndefined();
    h.exec = { sql: "select 1", lineOffset: 1, isSelection: false };
    useTabs.getState().update(id, { busy: true });
    expect(await A.runQuery(id)).toBeUndefined();
    expect(toasts().join()).toMatch(/already running/);
    useTabs.getState().update(id, { busy: false });
    h.resolvePending.mockResolvedValue(false);
    expect(await A.runQuery(id)).toBeUndefined();
    expect(executed()).toHaveLength(0);
  });
  it.each([
    ["ms1", true],
    ["pg1", false],
  ])("executes on %s with engine-specific options (mssql statistics only)", async (pid, isMs) => {
    useSettings.setState({ statisticsIo: true, statisticsTime: true, maxRows: 500 } as any);
    h.rpc.mockResolvedValue({ executionId: "e1" });
    const id = mkTab(pid);
    useTabs.getState().update(id, { actualPlan: true });
    expect(await A.runQuery(id)).toBe("e1");
    const opts = executed()[0][1].options;
    expect(opts.statisticsIo).toBe(isMs);
    expect(opts.statisticsTime).toBe(isMs);
    expect(opts.actualPlan).toBe(isMs);
    expect(opts.maxRows).toBe(500);
    expect(useExecutions.getState().views.e1.state).toBe("queued");
    expect(useTabs.getState().tabs[id]).toMatchObject({ busy: true, activeExecutionId: "e1", bottomTab: isMs ? "plan" : "results" });
    expect(executionData.get("e1")).toBeTruthy();
    expect(h.markers).toHaveBeenCalled();
    expect(h.stream).toHaveBeenCalled();
  });
  it("uses the statement under the cursor in statement mode and a selection as-is", async () => {
    h.rpc.mockResolvedValue({ executionId: "e1" });
    const id = mkTab();
    h.editor = { getPosition: () => ({ lineNumber: 1, column: 1 }) };
    h.models.get(id).text = "select 1; select 2";
    await A.runQuery(id, { mode: "statement" });
    expect(executed()[0][1].sql).toBe("select 1");
    h.rpc.mockClear();
    useTabs.getState().update(id, { busy: false });
    h.exec = { sql: "select 2", lineOffset: 5, isSelection: true };
    await A.runQuery(id, { mode: "statement" });
    expect(executed()[0][1]).toMatchObject({ sql: "select 2" });
    expect(executed()[0][1].options.lineOffset).toBe(5);
  });
  it("collects undeclared parameters; cancelling the dialog aborts, answering sends them", async () => {
    h.rpc.mockResolvedValue({ executionId: "e1" });
    const id = mkTab();
    h.exec = { sql: "select @p", lineOffset: 1, isSelection: false };
    let p = A.runQuery(id);
    await tick();
    answer("params", null);
    expect(await p).toBeUndefined();
    p = A.runQuery(id);
    await tick();
    answer("params", [{ name: "@p", value: "1", isNull: false, type: "int" }, { name: "@q", value: "x", isNull: true }]);
    expect(await p).toBe("e1");
    expect(executed()[0][1].options.parameters).toEqual([
      { name: "@p", value: "1", isNull: false, type: "int" },
      { name: "@q", value: null, isNull: true, type: null },
    ]);
  });
  it("reports ensureSession failures as session errors, silently for a declined reconnect", async () => {
    const id = A.newQueryTab({ profileId: "ms1", text: "x" });
    expect(await A.runQuery(id)).toBeUndefined();
  });
  it("shows a session error toast when opening fails", async () => {
    h.rpc.mockRejectedValue(new Error("boom"));
    const id = A.newQueryTab({ profileId: "ms1", text: "x" });
    useConnections.setState({ servers: { ms1: { profileId: "ms1", sessionId: "ex", status: "connected", databases: [] } } });
    expect(await A.runQuery(id)).toBeUndefined();
    expect(useTabs.getState().tabs[id].sessionError).toBe("boom");
    expect(toasts()).toContain("boom");
  });
  it("silently returns when the user declines to reconnect", async () => {
    useConnections.setState({ disconnected: { ms1: true } });
    const id = A.newQueryTab({ profileId: "ms1", text: "x" });
    const p = A.runQuery(id);
    await tick();
    answer("confirm", false);
    expect(await p).toBeUndefined();
    expect(toasts()).toEqual([]);
  });
  it("reopens the session once when the sidecar lost it (notFound)", async () => {
    let n = 0;
    h.rpc.mockImplementation(async (m: string) => {
      if (m === "query.execute") {
        if (n++ === 0) throw new RpcError("gone", -32000, "notFound");
        return { executionId: "e2" };
      }
      if (m === "session.open") return { sessionId: "s2" };
      return {};
    });
    useConnections.setState({ servers: { ms1: { profileId: "ms1", sessionId: "ex", status: "connected", databases: [] } } });
    const id = mkTab();
    expect(await A.runQuery(id)).toBe("e2");
    expect(useTabs.getState().tabs[id].sessionId).toBe("s2");
  });
  it("toasts execution errors", async () => {
    h.rpc.mockRejectedValue(new Error("syntax"));
    const id = mkTab();
    expect(await A.runQuery(id)).toBeUndefined();
    expect(toasts()).toContain("syntax");
  });
  it.each([
    ["destructive", "confirmedDestructive"],
    ["prodFirstRun", "confirmedProd"],
  ])("guard block %s: confirming re-runs with %s", async (reason, flag) => {
    h.rpc.mockResolvedValueOnce({ blocked: { reason } }).mockResolvedValueOnce({ executionId: "e3" });
    const id = mkTab();
    const p = A.runQuery(id);
    await tick();
    answer("guard", true);
    expect(await p).toBe("e3");
    expect(executed()[1][1].options[flag]).toBe(true);
  });
  it("guard block declined aborts", async () => {
    h.rpc.mockResolvedValue({ blocked: { reason: "destructive" } });
    const id = mkTab();
    const p = A.runQuery(id);
    await tick();
    answer("guard", false);
    expect(await p).toBeUndefined();
    expect(executed()).toHaveLength(1);
  });
  it("keeps only the last three executions", async () => {
    const id = mkTab();
    for (const e of ["e1", "e2", "e3", "e4"]) {
      h.rpc.mockResolvedValue({ executionId: e });
      useTabs.getState().update(id, { busy: false });
      await A.runQuery(id);
    }
    expect(useTabs.getState().tabs[id].executions).toEqual(["e2", "e3", "e4"]);
    expect(useExecutions.getState().views.e1).toBeUndefined();
    expect(executionData.get("e1")).toBeUndefined();
  });
  it("a new run resets the shown error; a comparison with a run that falls out of the kept three ends with a message", async () => {
    const id = mkTab();
    for (const e of ["e1", "e2", "e3"]) {
      h.rpc.mockResolvedValue({ executionId: e });
      useTabs.getState().update(id, { busy: false });
      await A.runQuery(id);
    }
    useTabs.getState().update(id, { busy: false, ledgerError: 1, compare: { executionId: "e2", resultIndex: 0 } });
    h.rpc.mockResolvedValue({ executionId: "e4" });
    await A.runQuery(id);
    expect(useTabs.getState().tabs[id]).toMatchObject({ ledgerError: undefined, compare: { executionId: "e2", resultIndex: 0 } });
    useTabs.getState().update(id, { busy: false });
    h.rpc.mockResolvedValue({ executionId: "e5" });
    await A.runQuery(id);
    expect(useTabs.getState().tabs[id].compare).toBeUndefined();
    expect(toasts()).toContain("The compared run was discarded: a tab keeps its last 3 runs.");
  });
  it("a pinned result set stays across runs and is unpinned, with a message, when its run falls out of the kept three", async () => {
    const id = mkTab();
    for (const e of ["e1", "e2", "e3"]) {
      h.rpc.mockResolvedValue({ executionId: e });
      useTabs.getState().update(id, { busy: false });
      await A.runQuery(id);
    }
    useTabs.getState().update(id, { busy: false, pins: [{ executionId: "e2", resultIndex: 0 }, { executionId: "e3", resultIndex: 1 }] });
    h.rpc.mockResolvedValue({ executionId: "e4" });
    await A.runQuery(id);
    expect(useTabs.getState().tabs[id].pins).toEqual([{ executionId: "e2", resultIndex: 0 }, { executionId: "e3", resultIndex: 1 }]);
    useTabs.getState().update(id, { busy: false });
    h.rpc.mockResolvedValue({ executionId: "e5" });
    await A.runQuery(id);
    expect(useTabs.getState().tabs[id].pins).toEqual([{ executionId: "e3", resultIndex: 1 }]);
    expect(toasts()).toContain("A pinned result set was unpinned: its run was discarded (a tab keeps its last 3 runs).");
  });
  it("feeds frame callbacks into the execution data", async () => {
    h.rpc.mockResolvedValue({ executionId: "e1" });
    const sink: any = {};
    h.stream.mockImplementation((_id: string, s: any) => { Object.assign(sink, s); return { done: Promise.reject(new Error("end")), cancel() {} }; });
    const warn = vi.spyOn(console, "warn").mockImplementation(() => {});
    const id = mkTab();
    A.benchMarks.on = true;
    await A.runQuery(id);
    const data = executionData.get("e1")!;
    const get = vi.spyOn(data, "get").mockReturnValue({ setSchema: vi.fn(), append: vi.fn(), finish: vi.fn() } as any);
    sink.onSchema(0, {});
    sink.onBatch(0, {});
    sink.onBatch(0, {});
    sink.onEndResultSet(0, true);
    sink.onEnd();
    expect(get).toHaveBeenCalledTimes(4);
    expect(A.benchMarks.firstBatch.length).toBeGreaterThan(0);
    A.benchMarks.on = false;
    await tick();
    expect(warn).toHaveBeenCalled();
    warn.mockRestore();
  });
});

describe("run lifecycle: streams stop with their runs (M6, M7)", () => {
  const view = (id: string, tabId: string, state: string) =>
    useExecutions.getState().put({ id, tabId, sessionId: "s1", state, startedAt: 0, resultSetCount: 0, truncated: false, messages: [], statistics: [], plans: [], sql: "", lineOffset: 1 } as any);

  it("disposeExecution stops the run's poll loop (the shell drops its frames) and closes it on the sidecar", () => {
    h.rpc.mockResolvedValue(undefined);
    const id = A.newQueryTab({ profileId: "ms1" });
    view("e9", id, "streaming");
    executionData.set("e9", new ExecutionData("e9"));
    A.disposeExecution("e9");
    expect(h.stopStream).toHaveBeenCalledWith("e9");
    expect(h.rpc).toHaveBeenCalledWith("query.close", { executionId: "e9" });
    expect(h.shell.resultsDiscard).not.toHaveBeenCalled(); // never for a run whose end already arrived: stopStream decides
    expect(executionData.has("e9")).toBe(false);
    expect(useExecutions.getState().views.e9).toBeUndefined();
  });

  it("Explain disposes the run it pushes out of the tab's last three, and its plan run is closed like any run", async () => {
    const id = A.newQueryTab({ profileId: "ms1" });
    useTabs.getState().update(id, { sessionId: "s1", executions: ["r1", "r2", "r3"], activeExecutionId: "r3", compare: { executionId: "r1" } as any });
    for (const r of ["r1", "r2", "r3"]) {
      view(r, id, "done");
      executionData.set(r, new ExecutionData(r));
    }
    h.rpc.mockResolvedValue({ executionId: "p9" });
    await A.showPlan(id, "estimated");
    const t = tabOf(id);
    expect(t.executions.slice(0, 2)).toEqual(["r2", "r3"]);
    expect(t.executions[2]).toBe(t.activeExecutionId);
    // Before, r1 was only sliced off the list: its view, rows, sidecar execution and shell queue stayed for good.
    expect(useExecutions.getState().views.r1).toBeUndefined();
    expect(executionData.has("r1")).toBe(false);
    expect(h.stopStream).toHaveBeenCalledWith("r1");
    expect(h.rpc).toHaveBeenCalledWith("query.close", { executionId: "r1" });
    expect(t.compare).toBeUndefined();
    expect(toasts()).toContain("The compared run was discarded: a tab keeps its last 3 runs.");

    // The plan is an execution of the sidecar's (§11: plan.get runs as one): when it falls out in turn it is closed.
    const plan = t.activeExecutionId!;
    expect(plan).toBe("p9");
    h.rpc.mockClear();
    A.disposeExecution(plan);
    expect(h.rpc).toHaveBeenCalledWith("query.close", { executionId: "p9" });
  });

  it("an engine restart stops every stream and marks the runs still going as interrupted, outcome unknown", () => {
    const a = A.newQueryTab({ profileId: "ms1", title: "a.sql" });
    const b = A.newQueryTab({ profileId: "pg1", title: "b.sql" });
    useTabs.getState().update(a, { sessionId: "s1", busy: true, activeExecutionId: "e1" });
    useTabs.getState().update(b, { sessionId: "s2", busy: true, activeExecutionId: "e2" });
    view("e1", a, "streaming");
    view("e2", b, "queued");
    view("e3", a, "done");
    const data = new ExecutionData("e1");
    executionData.set("e1", data);
    h.stopAll.mockReturnValueOnce(["e1", "e2"]);
    A.onSidecarRestarted();
    expect(h.stopAll).toHaveBeenCalledTimes(1);
    const v = useExecutions.getState().views;
    for (const id of ["e1", "e2"]) {
      expect(v[id]).toMatchObject({ state: "failed", error: { message: A.RUN_INTERRUPTED } });
      expect(v[id].messages.at(-1)).toMatchObject({ severity: "error", message: A.RUN_INTERRUPTED });
    }
    expect(A.RUN_INTERRUPTED).toMatch(/outcome is unknown/);
    expect(v.e3.state).toBe("done");
    expect(v.e3.messages).toEqual([]);
    expect(data.streamEnded).toBe(true); // the rows that arrived stay, marked interrupted
    expect(useUi.getState().banner?.text).toMatch(/runs in progress in a\.sql, b\.sql were interrupted/);
    expect(useUi.getState().banner?.text).not.toMatch(/nothing was lost|no work was lost/);
    expect(tabOf(a).busy).toBe(false);
  });

  it("the restart banner never says nothing was lost when a tab had a session, a trace, a debugger or a running tool (L32)", () => {
    const a = A.newQueryTab({ profileId: "ms1", title: "a.sql" });
    const b = A.newQueryTab({ profileId: "pg1", title: "b.sql" });
    useTabs.getState().update(a, { sessionId: "s1", traceId: "tr1" });
    useTabs.getState().update(b, { sessionId: "s2", debugId: "d1" });
    useToolTabs.setState({ tools: { "tool:1": { id: "tool:1", kind: "dataCompare", title: "Data compare", params: {} } } });
    view("c1", "tool:1", "streaming");
    A.onSidecarRestarted();
    const text = useUi.getState().banner!.text;
    expect(text).toContain("Data compare stopped while running; run it again.");
    expect(text).toContain("The traces in a.sql stopped.");
    expect(text).toContain("The debugging sessions in b.sql ended.");
    expect(text).toContain("The 2 connected tabs get a new session at the next run: temporary tables and session settings from before are gone.");
    expect(text).not.toMatch(/no work was lost/);
    // A second restart: no tab has a session any more, nothing ran, so nothing was taken.
    A.onSidecarRestarted();
    expect(useUi.getState().banner!.text).toBe("The Querithm engine restarted. No tab was connected or running a query, so no work was lost; servers reconnect now.");
    useToolTabs.setState({ tools: {} });
  });

  it("a stream that breaks off keeps what arrived and says why in the run's Messages", async () => {
    h.rpc.mockResolvedValue({ executionId: "e7" });
    const warn = vi.spyOn(console, "warn").mockImplementation(() => {});
    h.stream.mockReturnValue({ done: Promise.reject(new Error("Expected to read 128 metadata bytes")), cancel() {} });
    const id = A.newQueryTab({ profileId: "ms1" });
    useTabs.getState().update(id, { sessionId: "s1" });
    await A.runQuery(id);
    await tick();
    expect(executionData.get("e7")!.streamEnded).toBe(true);
    expect(useExecutions.getState().views.e7.messages.at(-1)).toMatchObject({ severity: "error", message: "The results could not be read: Expected to read 128 metadata bytes" });
    warn.mockRestore();
  });

  it("a run remembers the engine it went to when its tab moves to another connection", async () => {
    const id = A.newQueryTab({ profileId: "pg1" });
    A.trackExecution(id, "s1", "e12", "select 1", 1);
    expect(useExecutions.getState().views.e12.engine).toBe("pg");
    await A.changeConnection(id, "ms1");
    expect(useTabs.getState().tabs[id].profileId).toBe("ms1");
    expect(useExecutions.getState().views.e12.engine).toBe("pg");
  });

  it("a query.done that arrived before the view still arms the linger timer: the stream starts first (W3)", () => {
    vi.useFakeTimers();
    try {
      const off = A.installExecutionListeners();
      const id = A.newQueryTab({ profileId: "ms1" });
      // query.done came before query.execute's reply was processed: buffered until the view exists.
      (h.notify.get("query.done") ?? []).forEach((f) => f({ executionId: "e11", state: "done", resultSetCount: 0 }));
      h.isStreaming.mockImplementation((x: string) => x === "e11" && h.stream.mock.calls.some((c) => c[0] === "e11"));
      A.trackExecution(id, "s1", "e11", "select 1", 1);
      expect(useExecutions.getState().views.e11.state).toBe("done");
      vi.advanceTimersByTime(A.STREAM_LINGER_MS);
      // Before, the early query.done found no stream yet, armed nothing, and a lost end frame left the poll loop for good.
      expect(h.stopStream).toHaveBeenCalledWith("e11");
      off();
    } finally {
      h.isStreaming.mockImplementation(() => false);
      vi.useRealTimers();
    }
  });

  it("an engine that stopped and was not restarted takes the tabs' sessions along and names what was lost (W1)", () => {
    const a = A.newQueryTab({ profileId: "ms1", title: "a.sql" });
    const b = A.newQueryTab({ profileId: "pg1", title: "b.sql" });
    useTabs.getState().update(a, { sessionId: "s1", txState: "open", busy: true, activeExecutionId: "e1" });
    useTabs.getState().update(b, { sessionId: "s2", txState: "unknown" });
    view("e1", a, "running");
    const lost = A.onSidecarFailed();
    expect(lost).toContain("Open transactions in a.sql were lost (rolled back by the server).");
    expect(lost.join(" ")).toMatch(/may have been open in b\.sql/);
    expect(lost.join(" ")).toMatch(/runs in progress in a\.sql were interrupted/);
    for (const id of [a, b]) expect(tabOf(id)).toMatchObject({ sessionId: undefined, txState: "none", busy: false });
    expect(useExecutions.getState().views.e1).toMatchObject({ state: "failed", error: { message: A.RUN_STOPPED } });
    // The failure banner is engineStatus's; this one is left alone.
    expect(useUi.getState().banner).toBeNull();
  });

  it("a stream still open 30 s after its run's query.done (its end frame was lost) is stopped", async () => {
    vi.useFakeTimers();
    try {
      const off = A.installExecutionListeners();
      const id = A.newQueryTab({ profileId: "ms1" });
      view("e8", id, "streaming");
      executionData.set("e8", new ExecutionData("e8"));
      h.isStreaming.mockReturnValue(true);
      (h.notify.get("query.done") ?? []).forEach((f) => f({ executionId: "e8", state: "done", resultSetCount: 0 }));
      vi.advanceTimersByTime(A.STREAM_LINGER_MS - 1);
      expect(h.stopStream).not.toHaveBeenCalled();
      vi.advanceTimersByTime(1);
      expect(h.stopStream).toHaveBeenCalledWith("e8");
      expect(executionData.get("e8")!.streamEnded).toBe(true);
      expect(useExecutions.getState().views.e8.messages).toEqual([]); // only the end was lost: nothing is missing
      off();
    } finally {
      h.isStreaming.mockReturnValue(false);
      vi.useRealTimers();
    }
  });

  it("frames that still arrive after query.done keep the stream open; only 30 s without one end it, and sets that never came are said", () => {
    vi.useFakeTimers();
    try {
      const off = A.installExecutionListeners();
      const id = A.newQueryTab({ profileId: "ms1" });
      view("e12", id, "streaming");
      const data = new ExecutionData("e12");
      executionData.set("e12", data);
      h.isStreaming.mockReturnValue(true);
      const arrive = (i: number) => { data.get(i).finish(false); data.notify(); };
      arrive(0);
      (h.notify.get("query.done") ?? []).forEach((f) => f({ executionId: "e12", state: "done", resultSetCount: 1_005 }));
      // More than a minute of result sets, one every 20 s: before, the stream was cut 30 s after the end and the rest was lost.
      for (let i = 1; i <= 4; i++) {
        vi.advanceTimersByTime(20_000);
        arrive(i);
      }
      expect(h.stopStream).not.toHaveBeenCalled();
      expect(data.streamEnded).toBe(false);
      data.get(5).setSchema({ fields: [] } as any); // its rows and its end never come: it is missing as well
      vi.advanceTimersByTime(10_000); // the look at 90 s sees the frames that came since the one at 60 s
      vi.advanceTimersByTime(A.STREAM_LINGER_MS - 1);
      expect(h.stopStream).not.toHaveBeenCalled();
      vi.advanceTimersByTime(1);
      expect(h.stopStream).toHaveBeenCalledTimes(1);
      expect(data.streamEnded).toBe(true);
      const v = useExecutions.getState().views.e12;
      expect(v.resultSetCount).toBe(5);
      expect(v.messages.map((m) => [m.severity, m.message])).toEqual([["warning", "1,000 result sets that this run began did not arrive."]]);
      expect(useUi.getState().toasts.filter((x) => x.text.includes("did not arrive")).map((x) => [x.kind, x.text]))
        .toEqual([["warn", `Query${/\d+/.exec(tabOf(id).title)}, run of ${new Date(0).toLocaleTimeString(undefined, { hour12: false })}: 1,000 result sets that this run began did not arrive.`]]);
      off();
    } finally {
      h.isStreaming.mockReturnValue(false);
      vi.useRealTimers();
    }
  });

  it.each(["cancelled", "failed"])("a run that ended %s says which sets never came too, and keeps its state", (state) => {
    vi.useFakeTimers();
    try {
      const off = A.installExecutionListeners();
      const id = A.newQueryTab({ profileId: "ms1" });
      view("e13", id, "streaming");
      const data = new ExecutionData("e13");
      executionData.set("e13", data);
      data.get(0).finish(false);
      data.get(1).setSchema({ fields: [] } as any); // failed or cancelled before its first row: all of it came
      h.isStreaming.mockReturnValue(true);
      (h.notify.get("query.done") ?? []).forEach((f) => f({ executionId: "e13", state, resultSetCount: 3 }));
      vi.advanceTimersByTime(A.STREAM_LINGER_MS);
      expect(h.stopStream).toHaveBeenCalledWith("e13");
      expect(useExecutions.getState().views.e13).toMatchObject({ state, resultSetCount: 1, messages: [{ severity: "warning", message: "1 result set that this run began did not arrive." }] });
      expect(toasts().filter((x) => x.includes("did not arrive"))).toHaveLength(1);
      off();
    } finally {
      h.isStreaming.mockReturnValue(false);
      vi.useRealTimers();
    }
  });
});

describe("cancelQuery", () => {
  it("cancels only running executions", async () => {
    h.rpc.mockResolvedValue(undefined);
    const id = A.newQueryTab({ profileId: "ms1" });
    await A.cancelQuery(id);
    useTabs.getState().update(id, { activeExecutionId: "e1" });
    await A.cancelQuery(id);
    const base = { tabId: id, sessionId: "s", startedAt: 0, resultSetCount: 0, truncated: false, messages: [], statistics: [], plans: [], sql: "", lineOffset: 1 };
    useExecutions.getState().put({ id: "e1", state: "done", ...base } as any);
    await A.cancelQuery(id);
    expect(h.rpc).not.toHaveBeenCalled();
    useExecutions.getState().patch("e1", { state: "running" });
    await A.cancelQuery(id);
    expect(h.rpc).toHaveBeenCalledWith("query.cancel", { executionId: "e1" });
    h.rpc.mockRejectedValueOnce(new Error("nope"));
    await A.cancelQuery(id);
    await tick();
    expect(toasts()).toContain("nope");
    A.disposeExecution("e1"); // no pending "has not stopped" check outlives the test
  });

  it("offers Restart engine when the run has not stopped some time after Cancel, and not when it has", async () => {
    vi.useFakeTimers();
    try {
      h.rpc.mockResolvedValue(undefined);
      useUi.setState({ banner: null });
      const id = A.newQueryTab({ profileId: "ms1" });
      const base = { tabId: id, sessionId: "s", startedAt: 0, resultSetCount: 0, truncated: false, messages: [], statistics: [], plans: [], sql: "", lineOffset: 1 };
      useTabs.getState().update(id, { activeExecutionId: "e1" });
      useExecutions.getState().put({ id: "e1", state: "running", ...base } as any);

      // Stops in time: no banner.
      await A.cancelQuery(id);
      useExecutions.getState().patch("e1", { state: "cancelled" });
      await vi.advanceTimersByTimeAsync(A.CANCEL_STUCK_MS + 1);
      expect(useUi.getState().banner).toBeNull();

      // Still running after the wait: the banner names the tab and restarts the engine.
      useExecutions.getState().patch("e1", { state: "running" });
      await A.cancelQuery(id);
      await vi.advanceTimersByTimeAsync(A.CANCEL_STUCK_MS - 1);
      expect(useUi.getState().banner).toBeNull();
      await vi.advanceTimersByTimeAsync(1);
      const b = useUi.getState().banner!;
      expect(b).toMatchObject({ kind: "warn" });
      expect(b.text).toContain("has not stopped");
      expect(b.text).toContain("may still end by itself");
      b.action!.run();
      expect(h.shell.restart).toHaveBeenCalled();

      // A disposed view (tab closed, run discarded) never raises it later.
      useUi.setState({ banner: null });
      await A.cancelQuery(id);
      A.disposeExecution("e1");
      await vi.advanceTimersByTimeAsync(A.CANCEL_STUCK_MS + 1);
      expect(useUi.getState().banner).toBeNull();
    } finally {
      vi.useRealTimers();
    }
  });
});

describe("execution notifications", () => {
  const fire = (m: string, p: any) => (h.notify.get(m) ?? []).forEach((f) => f(p));
  let off: () => void;
  let id: string;
  beforeEach(() => {
    off = A.installExecutionListeners();
    id = A.newQueryTab({ profileId: "ms1", text: "a\nb\nc" });
    useTabs.getState().update(id, { sessionId: "s1", activeExecutionId: "e1", database: "master" });
    useExecutions.getState().put({ id: "e1", tabId: id, sessionId: "s1", state: "queued", startedAt: 0, resultSetCount: 0, truncated: false, messages: [], statistics: [], plans: [], sql: "", lineOffset: 1 });
  });

  it("tracks queued/started/resultSet/plan and edit info", () => {
    fire("query.queued", { executionId: "e1" });
    expect(useExecutions.getState().views.e1.queued).toBe(true);
    fire("query.started", { executionId: "e1" });
    expect(useExecutions.getState().views.e1).toMatchObject({ state: "running", queued: false });
    fire("query.resultSet", { executionId: "e1", resultIndex: 1, edit: { table: "t" } });
    expect(useExecutions.getState().views.e1).toMatchObject({ state: "streaming", resultSetCount: 2, edits: { 1: { table: "t" } } });
    fire("query.resultSet", { executionId: "e1", resultIndex: 0 });
    expect(useExecutions.getState().views.e1.resultSetCount).toBe(2);
    fire("query.plan", { executionId: "e1", batchIndex: 0, plan: { root: 1 }, raw: "<x/>" });
    expect(useExecutions.getState().views.e1.plans).toHaveLength(1);
  });
  it("a set arriving without edit info at an index clears the edit info held there (never inherited)", () => {
    fire("query.resultSet", { executionId: "e1", resultIndex: 0, edit: { editable: true, table: "a" } });
    expect(useExecutions.getState().views.e1.edits?.[0]).toMatchObject({ editable: true });
    fire("query.resultSet", { executionId: "e1", resultIndex: 0, edit: null });
    expect(useExecutions.getState().views.e1.edits?.[0]).toBeUndefined();
    fire("query.resultSet", { executionId: "e1", resultIndex: 1, edit: { editable: false, table: "b" } });
    expect(useExecutions.getState().views.e1.edits).toEqual({ 1: { editable: false, table: "b" } });
  });
  it("query.resultEdit replaces the verdict of its result set only — also after query.done, and when it stays read-only", () => {
    const stale = { editable: false, rechecking: true, reason: "Read-only: t is not in this database's cached metadata" };
    fire("query.resultSet", { executionId: "e1", resultIndex: 0, edit: stale });
    fire("query.resultSet", { executionId: "e1", resultIndex: 1, edit: { editable: true, table: "known" } });
    fire("query.resultSet", { executionId: "e1", resultIndex: 2, edit: stale });
    expect(useExecutions.getState().views.e1.edits?.[0]).toMatchObject({ editable: false, rechecking: true });
    // The sidecar reads the metadata again after the run, so the answer comes after query.done.
    fire("query.done", { executionId: "e1", state: "done", elapsedMs: 5, resultSetCount: 3 });
    expect(useExecutions.getState().views.e1.state).toBe("done");
    fire("query.resultEdit", { executionId: "e1", resultIndex: 0, edit: { editable: true, rechecking: false, table: "t" } });
    fire("query.resultEdit", { executionId: "e1", resultIndex: 2, edit: { editable: false, rechecking: false, reason: "still not there" } });
    expect(useExecutions.getState().views.e1.edits).toEqual({
      0: { editable: true, rechecking: false, table: "t" },
      1: { editable: true, table: "known" },
      2: { editable: false, rechecking: false, reason: "still not there" },
    });
    // The run stays finished: a late verdict is not a new result set.
    expect(useExecutions.getState().views.e1).toMatchObject({ state: "done", resultSetCount: 3 });
  });
  it("query.resultEdit that arrives before the view exists is applied once it does", () => {
    fire("query.resultEdit", { executionId: "late", resultIndex: 0, edit: { editable: true, rechecking: false } });
    useExecutions.getState().put({ id: "late", tabId: id, sessionId: "s1", state: "queued", startedAt: 0, resultSetCount: 0, truncated: false, messages: [], statistics: [], plans: [], sql: "", lineOffset: 1 });
    h.rpc.mockResolvedValue({ executionId: "late" });
    return A.runQuery(id).then(() => {
      expect(useExecutions.getState().views.late.edits?.[0]).toMatchObject({ editable: true });
    });
  });
  it("a verdict still 'checking' long after the run ended falls back to read-only (the answer was lost with the engine)", () => {
    vi.useFakeTimers();
    try {
      const stale = { editable: false, rechecking: true, reason: "Read-only: t is not in this database's cached metadata" };
      fire("query.resultSet", { executionId: "e1", resultIndex: 0, edit: stale });
      fire("query.resultSet", { executionId: "e1", resultIndex: 1, edit: { editable: true } });
      fire("query.done", { executionId: "e1", state: "done", elapsedMs: 5, resultSetCount: 2 });
      vi.advanceTimersByTime(A.RECHECK_LINGER_MS - 1);
      expect(useExecutions.getState().views.e1.edits?.[0].rechecking).toBe(true);
      vi.advanceTimersByTime(1);
      // The reason stays; only "checking" ends. The other set is untouched.
      expect(useExecutions.getState().views.e1.edits).toEqual({ 0: { ...stale, rechecking: false }, 1: { editable: true } });
    } finally {
      vi.useRealTimers();
    }
  });
  it("an answered verdict leaves nothing for that fallback to do", () => {
    vi.useFakeTimers();
    try {
      fire("query.resultSet", { executionId: "e1", resultIndex: 0, edit: { editable: false, rechecking: true, reason: "x" } });
      fire("query.done", { executionId: "e1", state: "done", elapsedMs: 5, resultSetCount: 1 });
      fire("query.resultEdit", { executionId: "e1", resultIndex: 0, edit: { editable: true, rechecking: false, table: "t" } });
      const answered = useExecutions.getState().views.e1.edits;
      vi.advanceTimersByTime(A.RECHECK_LINGER_MS * 2);
      expect(useExecutions.getState().views.e1.edits).toBe(answered);
    } finally {
      vi.useRealTimers();
    }
  });
  it("buffers events that arrive before the view exists", () => {
    fire("query.started", { executionId: "late" });
    expect(useExecutions.getState().views.late).toBeUndefined();
    useExecutions.getState().put({ id: "late", tabId: id, sessionId: "s1", state: "queued", startedAt: 0, resultSetCount: 0, truncated: false, messages: [], statistics: [], plans: [], sql: "", lineOffset: 1 });
    h.rpc.mockResolvedValue({ executionId: "late" });
    // runQuery's startExecutionView flushes the buffer
    return A.runQuery(id).then(() => {
      expect(useExecutions.getState().views.late.state).toBe("running");
    });
  });
  it("marks error lines from error messages only; an error never takes the view away (§12 bottom panel)", () => {
    fire("query.message", { executionId: "e1", severity: "info", message: "hi" });
    expect(h.markers).not.toHaveBeenCalledWith(expect.anything(), "execution", expect.arrayContaining([expect.anything()]));
    expect(useTabs.getState().tabs[id].bottomTab).toBe("results");
    fire("query.message", { executionId: "e1", severity: "error", message: "bad", editorLine: 2 });
    fire("query.message", { executionId: "e1", severity: "error", message: "off", editorLine: 99 });
    expect(useTabs.getState().tabs[id].errorLines).toEqual([2]);
    expect(useExecutions.getState().views.e1.messages).toHaveLength(3);
    expect(useTabs.getState().tabs[id].bottomTab).toBe("results");
    useTabs.getState().update(id, { bottomTab: "plan" });
    fire("query.message", { executionId: "e1", severity: "error", message: "again", editorLine: 2 });
    expect(useTabs.getState().tabs[id].bottomTab).toBe("plan");
  });
  it("query.messages (M13): a batch is appended in place, O(batch), and the editor markers are set once per batch with an error", () => {
    const msg = (i: number, severity = "info", editorLine?: number) => ({ executionId: "e1", severity, message: `m${i}`, batchIndex: 0, ts: i, editorLine });
    h.markers.mockClear();
    fire("query.messages", { executionId: "e1", messages: Array.from({ length: 1000 }, (_, i) => msg(i, i % 400 === 7 ? "error" : "info", i % 400 === 7 ? 2 : undefined)) });
    const first = useExecutions.getState().views.e1.messages;
    expect(first).toHaveLength(1000);
    // Three errors in the batch: one marker update, not three (and no rescan per error).
    expect(h.markers.mock.calls.filter((c) => c[1] === "execution")).toHaveLength(1);
    expect(useTabs.getState().tabs[id].errorLines).toEqual([2, 2, 2]);
    h.markers.mockClear();
    fire("query.messages", { executionId: "e1", messages: [msg(1000), msg(1001)] });
    const second = useExecutions.getState().views.e1.messages;
    // The same array grew: no copy of the 1,000 earlier messages; a batch without errors leaves the markers alone.
    expect(second).toBe(first);
    expect(second).toHaveLength(1002);
    expect(second.at(-1)!.message).toBe("m1001");
    expect(h.markers).not.toHaveBeenCalled();
    // The single-message form still works during the transition.
    fire("query.message", msg(1002));
    expect(useExecutions.getState().views.e1.messages).toHaveLength(1003);
  });
  it("query.messages: a run keeps at most MESSAGE_LIMIT messages", () => {
    const batch = (from: number, n: number) => ({ executionId: "e1", messages: Array.from({ length: n }, (_, i) => ({ executionId: "e1", severity: "info", message: `m${from + i}`, batchIndex: 0, ts: 0 })) });
    for (let k = 0; k < 50; k++) fire("query.messages", batch(k * 500, 500));
    const kept = useExecutions.getState().views.e1.messages;
    expect(kept).toHaveLength(A.MESSAGE_LIMIT);
    expect(kept.at(-1)!.message).toBe(`m${A.MESSAGE_LIMIT - 1}`);
  });
  it("query.messages: batches and result sets keep the ledger's order", () => {
    fire("query.messages", { executionId: "e1", messages: [{ executionId: "e1", severity: "info", message: "a" }, { executionId: "e1", severity: "info", message: "b" }] });
    fire("query.resultSet", { executionId: "e1", resultIndex: 0 });
    fire("query.messages", { executionId: "e1", messages: [{ executionId: "e1", severity: "error", message: "bad", editorLine: 4 }] });
    fire("query.resultSet", { executionId: "e1", resultIndex: 1 });
    expect(useExecutions.getState().views.e1.setAfter).toEqual({ 0: 2, 1: 3 });
  });
  // Performance stress 2026-12-25: each set drew the panel again and copied the run's records; 10,000 sets took minutes.
  it("a run's first result sets show one by one, thousands more together, with the messages between them, and all before its end", () => {
    vi.useFakeTimers();
    let changes = 0;
    const stop = useExecutions.subscribe(() => void changes++);
    try {
      const set = (i: number) => fire("query.resultSet", { executionId: "e1", resultIndex: i, edit: i % 2 ? { editable: true, table: `t${i}` } : null });
      for (let i = 0; i < A.SHOWN_ONE_BY_ONE; i++) set(i);
      expect(changes).toBe(A.SHOWN_ONE_BY_ONE);
      for (let i = A.SHOWN_ONE_BY_ONE; i < 20_000; i++) set(i);
      expect(changes).toBe(A.SHOWN_ONE_BY_ONE);
      vi.advanceTimersByTime(250);
      expect(changes).toBe(A.SHOWN_ONE_BY_ONE + 1);
      expect(useExecutions.getState().views.e1).toMatchObject({ state: "streaming", resultSetCount: 20_000 });
      set(20_000);
      set(20_001);
      fire("query.messages", { executionId: "e1", messages: [{ executionId: "e1", severity: "info", message: "after both" }] });
      set(20_002);
      fire("query.done", { executionId: "e1", state: "done", elapsedMs: 5, resultSetCount: 20_003 });
      const v = useExecutions.getState().views.e1;
      expect(v).toMatchObject({ state: "done", resultSetCount: 20_003 });
      expect([19_999, 20_000, 20_001, 20_002].map((i) => v.setAfter![i])).toEqual([0, 0, 0, 1]);
      expect(Object.keys(v.edits!)).toHaveLength(10_001);
      expect(v.edits![20_001]).toEqual({ editable: true, table: "t20001" });
      vi.advanceTimersByTime(1_000);
      expect(useExecutions.getState().views.e1.state).toBe("done");
    } finally {
      stop();
      vi.useRealTimers();
    }
  });
  it("a statement that sends a message with its result set does not draw the panel for each of them; an error shows at once", () => {
    vi.useFakeTimers();
    let changes = 0;
    try {
      const say = (i: number, severity = "info") => fire("query.messages", { executionId: "e1", messages: [{ executionId: "e1", severity, message: `m${i}` }] });
      const view = () => useExecutions.getState().views.e1;
      say(-1);
      for (let i = 0; i < A.SHOWN_ONE_BY_ONE; i++) { fire("query.resultSet", { executionId: "e1", resultIndex: i }); say(i); }
      const stop = useExecutions.subscribe(() => void changes++);
      for (let i = A.SHOWN_ONE_BY_ONE; i < 5_000; i++) { fire("query.resultSet", { executionId: "e1", resultIndex: i }); say(i); }
      expect(changes).toBe(0);
      vi.advanceTimersByTime(250);
      expect(changes).toBe(1);
      expect(view().messages).toHaveLength(5_001);
      expect([0, 99, 100, 101, 4_999].map((i) => view().setAfter![i])).toEqual([1, 100, 101, 102, 5_000]);
      fire("query.resultSet", { executionId: "e1", resultIndex: 5_000 });
      say(5_000);
      say(5_001, "error");
      expect(view()).toMatchObject({ resultSetCount: 5_001 });
      expect(view().setAfter![5_000]).toBe(5_001);
      expect(view().messages.at(-1)!.message).toBe("m5001");
      // The user clears the log while a set waits: the set begins at the log's start.
      fire("query.resultSet", { executionId: "e1", resultIndex: 5_001 });
      useExecutions.getState().patch("e1", { messages: [] });
      fire("query.plan", { executionId: "e1", batchIndex: 0, plan: { root: 1 }, raw: "<x/>" });
      expect(view().setAfter![5_001]).toBe(0);
      expect(view().plans).toHaveLength(1);
      stop();
    } finally {
      vi.useRealTimers();
    }
  });
  it("a run's first errors show one by one, thousands more together with their sets, and their markers are set once for all of them", () => {
    vi.useFakeTimers();
    let changes = 0;
    try {
      const n = 10_000;
      const statement = (i: number) => {
        fire("query.resultSet", { executionId: "e1", resultIndex: i });
        fire("query.messages", { executionId: "e1", messages: [{ executionId: "e1", severity: "error", message: `x${i}`, editorLine: 1 }] });
      };
      const view = () => useExecutions.getState().views.e1;
      for (let i = 0; i < A.SHOWN_ONE_BY_ONE; i++) {
        statement(i);
        expect(view().messages).toHaveLength(i + 1);
      }
      h.markers.mockClear();
      const stop = useExecutions.subscribe(() => void changes++);
      for (let i = A.SHOWN_ONE_BY_ONE; i < n; i++) statement(i);
      expect(changes).toBe(0);
      expect(h.markers).not.toHaveBeenCalled();
      vi.advanceTimersByTime(250);
      expect(changes).toBe(1);
      expect(h.markers).toHaveBeenCalledTimes(1);
      expect(h.markers.mock.calls[0][2]).toHaveLength(n);
      expect(view().messages).toHaveLength(n);
      // Every set keeps its place among the errors, also one that still waits.
      const order = () => ledgerItems(view(), { resultSets: Array.from({ length: view().messages.length }, (_, index) => ({ index, rowCount: 1, complete: true })) } as never).slice(-4).map((i) => i.key);
      expect(order()).toEqual([`s${n - 2}`, `e${n - 2}`, `s${n - 1}`, `e${n - 1}`]);
      expect([0, 99, 100, 101, n - 1].map((i) => view().setAfter![i])).toEqual([0, 99, 100, 101, n - 1]);
      // What still waits shows before the run's end.
      statement(n);
      expect(order()).toEqual([`s${n - 1}`, `e${n - 1}`, `s${n}`, `e${n}`]);
      fire("query.done", { executionId: "e1", state: "failed", elapsedMs: 5, resultSetCount: n + 1 });
      expect(view()).toMatchObject({ state: "failed", resultSetCount: n + 1 });
      expect(view().messages.at(-1)!.message).toBe(`x${n}`);
      stop();
    } finally {
      vi.useRealTimers();
    }
  });
  it("a run's first set, while errors before it still wait, stands after them", () => {
    vi.useFakeTimers();
    try {
      const n = A.SHOWN_ONE_BY_ONE + 1; // the last one waits, and the set with it
      for (let i = 0; i < n; i++) fire("query.message", { executionId: "e1", severity: "error", message: `x${i}` });
      fire("query.resultSet", { executionId: "e1", resultIndex: 0 });
      const last = () => ledgerItems(useExecutions.getState().views.e1, { resultSets: [{ index: 0, rowCount: 1, complete: true }] } as never).at(-1)!.key;
      expect(last()).toBe("s0");
      vi.advanceTimersByTime(250);
      expect(last()).toBe("s0");
    } finally {
      vi.useRealTimers();
    }
  });
  it("errors without result sets, one notification each, wait past the first ones as well; the log cleared meanwhile stays cleared", () => {
    vi.useFakeTimers();
    try {
      const fail = (i: number) => fire("query.message", { executionId: "e1", severity: "error", message: `x${i}`, editorLine: 1 });
      const view = () => useExecutions.getState().views.e1;
      for (let i = 0; i < A.SHOWN_ONE_BY_ONE; i++) fail(i);
      const shown = view();
      for (let i = A.SHOWN_ONE_BY_ONE; i < 5_000; i++) fail(i);
      expect(view()).toBe(shown);
      vi.advanceTimersByTime(250);
      expect(view()).not.toBe(shown);
      expect(view().messages).toHaveLength(5_000);
      fail(5_000);
      useExecutions.getState().patch("e1", { messages: [] });
      vi.advanceTimersByTime(250);
      expect(view().messages).toEqual([]);
      fail(5_001);
      expect(view().messages.map((m) => m.message)).toEqual(["x5001"]);
    } finally {
      vi.useRealTimers();
    }
  });
  it("a run's first actual plans show one by one, thousands more together, in their order and all before its end", () => {
    vi.useFakeTimers();
    let changes = 0;
    const stop = useExecutions.subscribe(() => void changes++);
    try {
      const plan = (i: number) => fire("query.plan", { executionId: "e1", batchIndex: i, plan: { statements: [] }, raw: `<p${i}/>` });
      const plans = () => useExecutions.getState().views.e1.plans;
      for (let i = 0; i < A.SHOWN_ONE_BY_ONE; i++) plan(i);
      expect(plans()).toHaveLength(A.SHOWN_ONE_BY_ONE);
      changes = 0;
      for (let i = A.SHOWN_ONE_BY_ONE; i < 10_000; i++) plan(i);
      expect(changes).toBe(0);
      vi.advanceTimersByTime(250);
      expect(changes).toBe(1);
      plan(10_000);
      fire("query.done", { executionId: "e1", state: "done", elapsedMs: 5, resultSetCount: 0 });
      expect(plans().map((p) => p.batchIndex)).toEqual(Array.from({ length: 10_001 }, (_, i) => i));
    } finally {
      stop();
      vi.useRealTimers();
    }
  });
  it("the final verdicts of thousands of result sets, one notification each after the run, are applied together", () => {
    vi.useFakeTimers();
    let changes = 0;
    const stop = useExecutions.subscribe(() => void changes++);
    try {
      const view = () => useExecutions.getState().views.e1;
      const n = 10_000;
      for (let i = 0; i < n; i++) fire("query.resultSet", { executionId: "e1", resultIndex: i, edit: { editable: false, rechecking: true, reason: "x" } });
      // While sets still wait (SQL Server decides again at each batch's end): the verdict comes after its set.
      fire("query.resultEdit", { executionId: "e1", resultIndex: n - 1, edit: { editable: true, rechecking: false, table: "last" } });
      fire("query.done", { executionId: "e1", state: "done", elapsedMs: 5, resultSetCount: n });
      expect(view().edits![n - 1]).toEqual({ editable: true, rechecking: false, table: "last" });
      changes = 0;
      for (let i = 0; i < n; i++) fire("query.resultEdit", { executionId: "e1", resultIndex: i, edit: { editable: true, rechecking: false, table: `t${i}` } });
      expect(changes).toBe(0);
      vi.advanceTimersByTime(250);
      expect(changes).toBe(1);
      expect(view()).toMatchObject({ state: "done", resultSetCount: n });
      expect(Object.values(view().edits!).filter((e) => e.editable)).toHaveLength(n);
    } finally {
      stop();
      vi.useRealTimers();
    }
  });
  it("result sets that still wait when their run is closed bring nothing back", () => {
    vi.useFakeTimers();
    try {
      fire("query.resultSet", { executionId: "e1", resultIndex: A.SHOWN_ONE_BY_ONE });
      expect(vi.getTimerCount()).toBe(1);
      h.rpc.mockResolvedValue({});
      A.disposeExecution("e1");
      expect(vi.getTimerCount()).toBe(0);
      vi.advanceTimersByTime(1_000);
      expect(useExecutions.getState().views.e1).toBeUndefined();
    } finally {
      vi.useRealTimers();
    }
  });
  it("records how many messages had arrived when each result set began (the ledger's order)", () => {
    fire("query.message", { executionId: "e1", severity: "info", message: "(3 rows affected)" });
    fire("query.resultSet", { executionId: "e1", resultIndex: 0 });
    fire("query.message", { executionId: "e1", severity: "error", message: "bad", editorLine: 4 });
    fire("query.resultSet", { executionId: "e1", resultIndex: 1 });
    expect(useExecutions.getState().views.e1.setAfter).toEqual({ 0: 1, 1: 2 });
  });
  it("done: finishes the tab and follows a database change; a run without result sets stays on Results (its summary shows there)", () => {
    h.rpc.mockResolvedValue({});
    useTabs.getState().update(id, { busy: true });
    fire("query.done", { executionId: "e1", state: "done", elapsedMs: 5, resultSetCount: 0, database: "other", statistics: undefined });
    expect(useTabs.getState().tabs[id]).toMatchObject({ busy: false, bottomTab: "results", database: "other" });
    expect(useExecutions.getState().views.e1).toMatchObject({ state: "done", elapsedMs: 5, statistics: [] });
  });
  it("done with failed state keeps the view and does not discard pending Arrow frames", () => {
    const data = new ExecutionData("e1");
    const incompleteRs = { index: 0, complete: false, rowCount: 0 } as any;
    data.resultSets = [incompleteRs];
    executionData.set("e1", data);
    useTabs.getState().update(id, { bottomTab: "results" });
    fire("query.done", { executionId: "e1", state: "failed", resultSetCount: 1 });
    expect(useTabs.getState().tabs[id].bottomTab).toBe("results");
    expect(data.resultSets).toHaveLength(1);
    expect(useExecutions.getState().views.e1.resultSetCount).toBe(1);
    fire("query.done", { executionId: "e1", state: "failed", resultSetCount: 0 });
    expect(useTabs.getState().tabs[id].bottomTab).toBe("results");
  });
  it.each([
    ["ms1", true], ["ms1", false], ["pg1", true], ["pg1", false],
  ] as const)("keeps delayed frames and completed empty results (%s, control first=%s)", async (profileId, controlFirst) => {
    useTabs.getState().update(id, { profileId });
    h.rpc.mockResolvedValue({ executionId: "ordered" });
    await A.runQuery(id);
    const sink = h.stream.mock.calls.at(-1)![1];
    const batch = tableFromArrays({ value: [1, 2] }).batches[0];
    sink.onSchema(0, batch.schema);
    sink.onEndResultSet(0, false); // a legitimate zero-row SELECT
    sink.onSchema(1, batch.schema);
    fire("query.message", { executionId: "ordered", severity: "error", message: "bad" });
    const done = () => fire("query.done", { executionId: "ordered", state: "failed", resultSetCount: 3 });
    if (controlFirst) done();
    sink.onBatch(1, batch); // buffered Arrow data arrives after the error notification
    sink.onEndResultSet(1, false);
    sink.onSchema(2, batch.schema); // failed before the first row
    sink.onEnd();
    if (!controlFirst) done();
    const data = executionData.get("ordered")!;
    expect(data.resultSets.map((r) => [r.index, r.rowCount])).toEqual([[0, 0], [1, 2]]);
    expect(useExecutions.getState().views.ordered.resultSetCount).toBe(2);
    // The two result sets that did arrive stay on screen next to the error.
    expect(useTabs.getState().tabs[id].bottomTab).toBe("results");
    off();
  });
  it("session.stateChanged updates the owning tab; unknown sessions are ignored", () => {
    fire("session.stateChanged", { sessionId: "nope", txState: "open", busy: false });
    fire("session.stateChanged", { sessionId: "s1", txState: "open", txStartedAt: 10, spid: 55, busy: true, database: "newdb" });
    expect(useTabs.getState().tabs[id]).toMatchObject({ txState: "open", txStartedAt: 10, spid: 55, busy: true, database: "newdb" });
    fire("session.stateChanged", { sessionId: "s1", txState: "none", busy: false });
    expect(useTabs.getState().tabs[id]).toMatchObject({ txState: "none", spid: undefined, database: "newdb" });
  });
  it("a grid Apply or an import that lost the tab's transaction says so, by the tab's name when another tab is in front", () => {
    const done = { executionId: "apply1", sessionId: "s1", state: "done", resultSetCount: 0 };
    fire("query.done", done);
    fire("query.done", { ...done, notices: [] });
    expect(toasts()).toEqual([]);
    useTabs.setState({ activeId: id });
    fire("query.done", { ...done, notices: ["The SSH tunnel closed.", "The connection was lost."] });
    expect(useUi.getState().toasts.map((t) => [t.kind, t.text])).toEqual([["warn", "The SSH tunnel closed. The connection was lost."]]);
    useTabs.setState({ activeId: "another" });
    fire("query.done", { ...done, notices: ["The connection was lost."] });
    // An import has a session of its own, which no tab holds.
    fire("query.done", { ...done, sessionId: "import", notices: ["The connection was lost."] });
    expect(toasts().slice(1)).toEqual([`${tabTitleText(useTabs.getState().tabs[id].title)}: The connection was lost.`, "The connection was lost."]);
  });
  it("auth.prompt opens the auth dialog, and the disposer unsubscribes", () => {
    fire("auth.prompt", { message: "go", verificationUrl: "http://x", userCode: "ABC" });
    expect(dialogOf("authPrompt")).toMatchObject({ message: "go", url: "http://x", code: "ABC" });
    off();
    fire("query.started", { executionId: "e1" });
    expect(useExecutions.getState().views.e1.state).toBe("queued");
  });
});

describe("transactions", () => {
  it.each([["begin", "tx.begin"], ["commit", "tx.commit"], ["rollback", "tx.rollback"]] as const)("%s calls %s and stores the state", async (op, method) => {
    h.rpc.mockResolvedValue({ txState: op === "begin" ? "open" : "none", txStartedAt: 1, spid: 9 });
    const id = A.newQueryTab({ profileId: "pg1" });
    useTabs.getState().update(id, { sessionId: "s1" });
    await A.txAction(id, op);
    expect(h.rpc).toHaveBeenCalledWith(method, { sessionId: "s1" });
    expect(useTabs.getState().tabs[id].txState).toBe(op === "begin" ? "open" : "none");
  });
  it("ClickHouse: Begin transaction from the palette says the server's reason and sends nothing; Commit and Roll back still go", async () => {
    const reason = ENGINE_RUN_CAPS.clickHouse.transactions.reason!;
    useProfiles.setState({ profiles: [ms, pg, { id: "ch1", name: "Click", engine: "clickHouse", environment: "dev", auth: "password" } as never], groups: [] });
    useConnections.setState({ servers: { ch1: { profileId: "ch1", sessionId: "ex", status: "connected", databases: [], caps: ENGINE_RUN_CAPS.clickHouse as never } } });
    const id = A.newQueryTab({ profileId: "ch1" });
    useTabs.getState().update(id, { sessionId: "s1" });
    expect(await A.txAction(id, "begin")).toBe(reason);
    expect(h.rpc).not.toHaveBeenCalled();
    expect(toasts()).toEqual([reason]);
    h.rpc.mockResolvedValue({ txState: "none" });
    await A.txAction(id, "rollback");
    expect(h.rpc).toHaveBeenCalledWith("tx.rollback", { sessionId: "s1" });
  });
  it("toasts a failure", async () => {
    const id = A.newQueryTab();
    await A.txAction(id, "begin");
    expect(toasts().join()).toMatch(/Choose a connection/);
  });
  it("shows the sidecar's outcome-unknown text for a COMMIT that was stopped, never a retry hint", async () => {
    const text = "COMMIT was stopped before it finished (the tab closed) and the transaction has ended, so whether the transaction committed is unknown: the server may have rolled it back. Check the data before running the work again.";
    h.rpc.mockRejectedValue(new RpcError(text, -32000, "txOutcomeUnknown"));
    const id = A.newQueryTab({ profileId: "pg1" });
    useTabs.getState().update(id, { sessionId: "s1" });
    await A.txAction(id, "commit");
    expect(toasts()).toEqual([text]);
  });
  it("says the outcome is unknown when the engine stops during COMMIT", async () => {
    h.rpc.mockRejectedValue(new RpcError("dev bridge closed", -32003, "sidecarDown"));
    const id = A.newQueryTab({ profileId: "pg1" });
    useTabs.getState().update(id, { sessionId: "s1" });
    await A.txAction(id, "commit");
    expect(toasts()).toEqual([A.COMMIT_ENGINE_STOPPED]);
    expect(A.COMMIT_ENGINE_STOPPED).not.toMatch(/try again/i);
    await A.txAction(id, "rollback");
    expect(toasts()[1]).toBe("dev bridge closed");
  });
});

describe("objects", () => {
  const obj: any = { schema: "dbo", name: "p", kind: "proc", objectId: 7 };
  const connect = () => useConnections.setState({ servers: { ms1: { profileId: "ms1", sessionId: "ex", status: "connected", databases: [] } }, order: ["ms1"] });

  it("openDefinition opens an editable bound tab or a read-only one", async () => {
    connect();
    h.rpc.mockResolvedValue({ sql: "create proc p", definitionHash: "h1" });
    await A.openDefinition("ms1", "db", obj, true);
    const t = Object.values(useTabs.getState().tabs).at(-1)!;
    expect(t).toMatchObject({ title: "p.sql", readOnly: false, boundObject: { objectId: 7, definitionHash: "h1", name: "p" } });
    // The editor's quick-diff bars count from the definition as opened; a read-only one gets none.
    expect(h.baselines.at(-1)).toEqual([t.id, "create proc p"]);
    const baselines = h.baselines.length;
    // Go to definition of the object already open for edit activates that tab (D25).
    const activate = vi.fn();
    A.workspaceHooks.activate = activate;
    const count = Object.keys(useTabs.getState().tabs).length;
    await A.openDefinition("ms1", "db", { ...obj, schema: "DBO", objectId: undefined }, false);
    expect(Object.keys(useTabs.getState().tabs)).toHaveLength(count);
    expect(activate).toHaveBeenCalledWith(t.id);
    await A.openDefinition("ms1", "db", { ...obj, name: "q", objectId: undefined }, false);
    const r = Object.values(useTabs.getState().tabs).at(-1)!;
    expect(r).toMatchObject({ title: "q.sql", readOnly: true, preview: true, definitionOf: { schema: "dbo", name: "q" } });
    expect(r.boundObject).toBeUndefined();
    expect(h.baselines).toHaveLength(baselines);
    h.rpc.mockRejectedValueOnce(new Error("nodef"));
    await A.openDefinition("ms1", "db", obj, true);
    expect(toasts()).toContain("nodef");
  });
  it("one preview tab per strip: the next definition replaces it in place and says so; a kept preview stays (D25)", async () => {
    connect();
    resetAnnouncer();
    h.rpc.mockResolvedValue({ sql: "create proc a", definitionHash: "h" });
    const a = await A.openReadOnlyDefinition("ms1", "db", { schema: "dbo", name: "a" }, "create proc a");
    const b = await A.openReadOnlyDefinition("ms1", "db", { schema: "dbo", name: "b" }, "create proc b");
    expect(b).toBe(a);
    expect(tabOf(a!)).toMatchObject({ title: "b.sql", preview: true, definitionOf: { schema: "dbo", name: "b" } });
    expect(h.models.get(a!).text).toBe("create proc b");
    expect(useAnnounce.getState().text).toBe("Preview a replaced by b.");
    A.keepPreview(a!);
    const c = await A.openReadOnlyDefinition("ms1", "db", { schema: "dbo", name: "c" }, "create proc c");
    expect(c).not.toBe(a);
    expect(tabOf(a!).preview).toBe(false);
    // Another database: the preview is closed and a new one opens there.
    const d = await A.openReadOnlyDefinition("ms1", "other", { schema: "dbo", name: "d" }, "create proc d");
    expect(tabOf(c!)).toBeUndefined();
    expect(tabOf(d!)).toMatchObject({ database: "other", preview: true });
  });

  it.each([
    ["SQLQuery9.sql", "UPDATE Invoice SET x = 1", true, "UPDATE Invoice.sql"],
    ["SQLQuery9.sql", "UPDATE Invoice SET x = 1", false, "SQLQuery9.sql"],
    ["mine.sql", "UPDATE Invoice SET x = 1", true, "mine.sql"],
    ["SQLQuery9.sql", "select 1", true, "SQLQuery9.sql"],
  ])("auto title: %s running %s (setting %s) is titled %s, once, never over a name the user gave (D24)", async (title, text, on, expected) => {
    useSettings.setState({ autoTitle: on });
    h.rpc.mockImplementation(async (m: string) => (m === "query.execute" ? { executionId: "e1" } : { sessionId: "s1" }));
    const id = A.newQueryTab({ profileId: "ms1", title, text });
    h.exec = { sql: text, lineOffset: 1, isSelection: false };
    useTabs.getState().update(id, { sessionId: "s1" });
    await A.runQuery(id);
    expect(tabOf(id).title).toBe(expected);
    useSettings.setState({ autoTitle: true });
  });

  it("auto title: the Numbered tab layout keeps the tab's number, even with the setting on; Single line names it (§16 2026-11-19)", async () => {
    h.rpc.mockImplementation(async (m: string) => (m === "query.execute" ? { executionId: "e1" } : { sessionId: "s1" }));
    for (const [tabLayout, expected] of [["numbered", "SQLQuery9.sql"], ["singleLine", "UPDATE Invoice.sql"]] as const) {
      useSettings.setState({ autoTitle: true, tabLayout });
      const id = A.newQueryTab({ profileId: "ms1", title: "SQLQuery9.sql", text: "UPDATE Invoice SET x = 1" });
      h.exec = { sql: "UPDATE Invoice SET x = 1", lineOffset: 1, isSelection: false };
      useTabs.getState().update(id, { sessionId: "s1" });
      await A.runQuery(id);
      expect(tabOf(id).title).toBe(expected);
    }
    useSettings.setState({ tabLayout: "singleLine" });
  });

  it("scriptObject opens a script tab, optionally running it, and reports errors", async () => {
    vi.useFakeTimers();
    connect();
    h.rpc.mockImplementation(async (m: string) => (m === "meta.script" ? { sql: "select top 100 *" } : { executionId: "e" }));
    await A.scriptObject("ms1", "db", obj, "selectTop", true);
    const t = Object.values(useTabs.getState().tabs).at(-1)!;
    expect(h.models.get(t.id).text).toBe("select top 100 *");
    useTabs.getState().update(t.id, { sessionId: "s1" });
    await vi.advanceTimersByTimeAsync(60);
    expect(h.rpc.mock.calls.some((c) => c[0] === "query.execute")).toBe(true);
    vi.useRealTimers();
    h.rpc.mockRejectedValueOnce(new Error("fail"));
    await A.scriptObject("ms1", "db", obj, "create");
    expect(toasts()).toContain("fail");
  });
  it("script tabs are titled by the verb, so a DROP tab never looks like a CREATE one (B19)", async () => {
    connect();
    h.rpc.mockImplementation(async () => ({ sql: "-- script" }));
    // The default schema (dbo here) is left out of the title; the tooltip and the editor keep the full name.
    for (const [kind, title] of [["drop", `DROP ${obj.name}.sql`], ["dropCreate", `DROP and CREATE ${obj.name}.sql`], ["create", `CREATE ${obj.name}.sql`], ["execute", `EXEC ${obj.name}.sql`], ["selectTop", `${obj.name}.sql`]] as const) {
      await A.scriptObject("ms1", "db", obj, kind);
      expect(Object.values(useTabs.getState().tabs).at(-1)!.title, kind).toBe(title);
    }
  });
  it.each([
    ["ms1", "dbo", "DROP p.sql"],
    ["ms1", "sales", "DROP sales.p.sql"],
    ["pg1", "public", "DROP p.sql"],
    ["pg1", "dbo", "DROP dbo.p.sql"],
  ])("on %s, schema %s: %s (only the engine's default schema is left out)", async (profileId, schema, title) => {
    connect();
    h.rpc.mockImplementation(async () => ({ sql: "-- script" }));
    await A.scriptObject(profileId, "db", { ...obj, schema }, "drop");
    expect(Object.values(useTabs.getState().tabs).at(-1)!.title).toBe(title);
  });

  describe("applyProcedure / compareWithServer", () => {
    let id: string;
    beforeEach(() => {
      connect();
      id = A.newQueryTab({
        profileId: "ms1", database: "db", text: "alter proc p",
        boundObject: { profileId: "ms1", database: "db", objectId: 7, schema: "dbo", name: "p", kind: "proc", definitionHash: "h1" },
      });
      useTabs.getState().update(id, { sessionId: "s1" });
    });
    it("informs when the tab is not bound", async () => {
      const u = A.newQueryTab();
      await A.applyProcedure(u);
      expect(toasts().join()).toMatch(/not bound/);
      await A.compareWithServer(u);
    });
    it("reports server errors other than noDefinition", async () => {
      h.rpc.mockRejectedValue(new Error("oops"));
      await A.applyProcedure(id);
      expect(toasts()).toContain("oops");
    });
    it("applies directly when the hash is unchanged and records the new hash once done", async () => {
      h.rpc.mockImplementation(async (m: string) => {
        if (m === "meta.definition") return { sql: "x", definitionHash: "h1", objectId: 7 };
        if (m === "query.execute") return { executionId: "ex1" };
        return {};
      });
      await A.applyProcedure(id);
      h.rpc.mockImplementation(async (m: string) => (m === "meta.definition" ? { sql: "x", definitionHash: "h2", objectId: 8 } : {}));
      (h.notify.get("query.done") ?? []).forEach((f) => f({ executionId: "other", state: "done" }));
      (h.notify.get("query.done") ?? []).forEach((f) => f({ executionId: "ex1", state: "done" }));
      await tick();
      await tick();
      expect(useTabs.getState().tabs[id].boundObject).toMatchObject({ definitionHash: "h2", objectId: 8 });
      expect(toasts().join()).toMatch(/dbo\.p applied/);
    });
    it("records the new hash when the apply finished before runQuery returned (done event during query.execute)", async () => {
      const off = A.installExecutionListeners(); // the app's own listeners keep early events for the view
      let reads = 0;
      h.rpc.mockImplementation(async (m: string) => {
        if (m === "meta.definition") return reads++ === 0 ? { sql: "x", definitionHash: "h1", objectId: 7 } : { sql: "x", definitionHash: "h2", objectId: 8 };
        if (m === "query.execute") {
          (h.notify.get("query.done") ?? []).forEach((f) => f({ executionId: "ex1", state: "done" }));
          return { executionId: "ex1" };
        }
        return {};
      });
      await A.applyProcedure(id);
      await tick();
      await tick();
      off();
      expect(useTabs.getState().tabs[id].boundObject).toMatchObject({ definitionHash: "h2", objectId: 8 });
      expect(toasts().join()).toMatch(/dbo\.p applied/);
    });
    it("L3: stops listening for the done event when the run's view goes away or ends without one", async () => {
      h.rpc.mockImplementation(async (m: string) => (m === "meta.definition" ? { sql: "x", definitionHash: "h1" } : m === "query.execute" ? { executionId: "ex1" } : {}));
      const listeners = () => (h.notify.get("query.done") ?? []).length;
      const n0 = listeners();
      await A.applyProcedure(id);
      expect(useExecutions.getState().views.ex1).toBeDefined();
      expect(listeners()).toBe(n0 + 1);
      useExecutions.getState().drop("ex1"); // the tab closed: no done event will come
      expect(listeners()).toBe(n0);
    });
    it("L3: stops listening too when the run's view ends another way (an engine restart marks it failed)", async () => {
      h.rpc.mockImplementation(async (m: string) => (m === "meta.definition" ? { sql: "x", definitionHash: "h1" } : m === "query.execute" ? { executionId: "ex2" } : {}));
      const listeners = () => (h.notify.get("query.done") ?? []).length;
      const n0 = listeners();
      await A.applyProcedure(id);
      expect(listeners()).toBe(n0 + 1);
      useExecutions.getState().patch("ex2", { state: "failed" });
      expect(listeners()).toBe(n0);
      await tick();
      expect(useTabs.getState().tabs[id].boundObject!.definitionHash).toBe("h1");
    });
    it("does not update the hash when the execution failed", async () => {
      h.rpc.mockImplementation(async (m: string) => (m === "meta.definition" ? { sql: "x", definitionHash: "h1" } : m === "query.execute" ? { executionId: "ex1" } : {}));
      await A.applyProcedure(id);
      (h.notify.get("query.done") ?? []).forEach((f) => f({ executionId: "ex1", state: "failed" }));
      await tick();
      expect(useTabs.getState().tabs[id].boundObject!.definitionHash).toBe("h1");
    });
    it("shows a diff on conflict and requires Overwrite", async () => {
      h.rpc.mockImplementation(async (m: string) => (m === "meta.definition" ? { sql: "server", definitionHash: "zzz" } : { executionId: "ex1" }));
      let p = A.applyProcedure(id);
      await tick();
      await tick();
      expect(dialogOf("diff")).toMatchObject({ left: "server", right: "alter proc p", okLabel: "Overwrite Server Version" });
      answer("diff", false);
      await p;
      expect(h.rpc.mock.calls.some((c) => c[0] === "query.execute")).toBe(false);
      p = A.applyProcedure(id);
      await tick();
      await tick();
      answer("diff", true);
      await p;
      expect(h.rpc.mock.calls.some((c) => c[0] === "query.execute")).toBe(true);
    });
    it("proceeds when the object has no definition on the server (noDefinition)", async () => {
      h.rpc.mockImplementation(async (m: string) => {
        if (m === "meta.definition") throw new RpcError("none", -1, "noDefinition");
        return { executionId: "ex1" };
      });
      await A.applyProcedure(id);
      expect(h.rpc.mock.calls.some((c) => c[0] === "query.execute")).toBe(true);
    });
    // A tab saved before an upgrade keeps an id the sidecar no longer gives the object (SQLite and DuckDB ids hash the
    // name, and the hash changed): Apply took the object for a new one and skipped the "server definition changed" check.
    it.each(ENGINE_LIST.filter((e) => e !== "pg" && e !== "cockroachDb"))("%s: an id that misses is looked up again by the snapshot's id, else by name: the check still runs and the stale id goes", async (engine) => {
      useProfiles.setState({ profiles: [...useProfiles.getState().profiles, { ...ms, id: "e1", engine }] });
      useConnections.setState({ servers: { ...useConnections.getState().servers, e1: { profileId: "e1", sessionId: "ex-e1", status: "connected", databases: [] } } });
      const bound = A.newQueryTab({ profileId: "e1", database: "db", text: "create view v as select 2", boundObject: { profileId: "e1", database: "db", objectId: 7, schema: "main", name: "v", kind: "view", definitionHash: "h1" } });
      const reads: unknown[] = [];
      h.rpc.mockImplementation(async (m: string, p: any) => {
        if (m === "meta.definition") {
          reads.push(p.object.objectId);
          if (p.object.objectId === 7) throw new RpcError("none", -1, "noDefinition");
          // As the sidecar answers: the id only echoes the request, so a read by name names none.
          return { sql: "create view v as select 1", definitionHash: "changed", objectId: p.object.objectId ?? null };
        }
        return { executionId: "ex1" };
      });
      // No snapshot loaded: by schema and name; the stale id is dropped, so the next Apply does not miss again.
      let p = A.applyProcedure(bound);
      await vi.waitFor(() => expect(dialogOf("diff")).toBeTruthy());
      expect(dialogOf("diff")).toMatchObject({ left: "create view v as select 1", okLabel: "Overwrite Server Version" });
      expect(reads).toEqual([7, undefined]);
      expect(useTabs.getState().tabs[bound].boundObject).toMatchObject({ objectId: undefined, definitionHash: "h1" });
      answer("diff", false);
      await p;
      // With the snapshot loaded: its id for that schema, name and kind (a trigger may share the name).
      const key = tabSnapKey({ profileId: "e1", database: "db" })!;
      const objects = [{ id: 98, schema: "main", name: "v", kind: "trigger" }, { id: 99, schema: "main", name: "v", kind: "view" }];
      useSnapshots.setState({ entries: { [key]: { key, profileId: "e1", database: "db", status: "ready", snapshot: { objects }, version: 1 } as any } });
      useTabs.getState().update(bound, { boundObject: { ...useTabs.getState().tabs[bound].boundObject!, objectId: 7 } });
      reads.length = 0;
      p = A.applyProcedure(bound);
      await vi.waitFor(() => expect(dialogOf("diff")).toBeTruthy());
      expect(reads).toEqual([7, 99]);
      expect(useTabs.getState().tabs[bound].boundObject).toMatchObject({ objectId: 99, definitionHash: "h1" });
      answer("diff", false);
      await p;
      useSnapshots.setState({ entries: {} });
      expect(h.rpc.mock.calls.some((c) => c[0] === "query.execute")).toBe(false);
    });
    describe.each((["pg", "cockroachDb"] as const).flatMap((e) => (["func", "trigger"] as const).map((kind) => [e, kind] as const)))("%s: a %s, whose name others may share", (engine, kind) => {
      const own = { profileId: "e1", database: "db", objectId: 7, schema: "public", name: "f", kind, definitionHash: "h7" };
      const obj = (objectId: number) => ({ id: objectId, schema: "public", name: "f", kind });
      const snapshot = (...objects: unknown[]) => {
        const key = tabSnapKey({ profileId: "e1", database: "db" })!;
        useSnapshots.setState({ entries: { [key]: { key, profileId: "e1", database: "db", status: "ready", snapshot: { objects }, version: 1 } as any } });
      };
      let bound: string;
      let reads: unknown[];
      /** The server's definitions by id; by name it answers the first one, as PostgreSQL's reader does. */
      let defs: Record<number, string>;
      const ran = () => h.rpc.mock.calls.filter((c) => c[0] === "query.execute").length;
      const done = () => (h.notify.get("query.done") ?? []).forEach((f) => f({ executionId: "ex1", state: "done" }));
      beforeEach(() => {
        useProfiles.setState({ profiles: [...useProfiles.getState().profiles, { ...pg, id: "e1", engine }] });
        useConnections.setState({ servers: { ...useConnections.getState().servers, e1: { profileId: "e1", sessionId: "ex-e1", status: "connected", databases: [] } } });
        bound = A.newQueryTab({ profileId: "e1", database: "db", text: "create f", boundObject: own });
        useTabs.getState().update(bound, { sessionId: "s1" });
        reads = [];
        defs = {};
        h.rpc.mockImplementation(async (m: string, p: any) => {
          if (m === "query.execute") return { executionId: "ex1" };
          if (m !== "meta.definition") return {};
          const asked = p.object.objectId;
          reads.push(asked);
          const oid = asked ?? Object.keys(defs)[0];
          if (!(oid in defs)) throw new RpcError("none", -1, "noDefinition");
          return { sql: `def ${oid}`, definitionHash: defs[oid], objectId: asked ?? null };
        });
      });
      afterEach(() => useSnapshots.setState({ entries: {} }));

      it("after an Apply the definition is read by its id, never another's by name; the next Apply sees no change", async () => {
        defs = { 5: "h5", 7: "h7" };
        await A.applyProcedure(bound);
        defs[7] = "h7b"; // what the apply wrote
        done();
        await vi.waitFor(() => expect(tabOf(bound).boundObject).toMatchObject({ objectId: 7, definitionHash: "h7b" }));
        expect(reads).toEqual([7, 7]);
        useTabs.getState().update(bound, { busy: false });
        await A.applyProcedure(bound);
        expect(dialogOf("diff")).toBeUndefined();
        expect(ran()).toBe(2);
      });

      // The bound object is gone and one of that name is left: 5 was always there (another overload, another table's trigger).
      it("a surviving sibling is compared as one that may be another object; Cancel leaves the tab as it was", async () => {
        defs = { 5: "h5" };
        snapshot(obj(5), { ...obj(9), schema: "other" });
        const p = A.applyProcedure(bound);
        await vi.waitFor(() => expect(dialogOf("diff")).toBeTruthy());
        expect(dialogOf("diff")).toMatchObject({ left: "def 5", leftTitle: "SERVER: MAY BE ANOTHER OBJECT", okLabel: "Apply Anyway" });
        expect(dialogOf("diff").title).toMatch(/as you opened it is gone.*may be another/);
        expect(reads).toEqual([7, 5]);
        expect(tabOf(bound).boundObject).toEqual(own);
        answer("diff", false);
        await p;
        expect(ran()).toBe(0);
        expect(tabOf(bound).boundObject).toEqual(own);
      });

      const applyOver = async () => {
        const p = A.applyProcedure(bound);
        await vi.waitFor(() => expect(dialogOf("diff")).toBeTruthy());
        answer("diff", true);
        await p;
        expect(ran()).toBe(1);
      };
      it("the sibling unchanged by the Apply is not the tab's: the tab takes the one the Apply made", async () => {
        defs = { 5: "h5" };
        snapshot(obj(5));
        await applyOver();
        defs[12] = "mine";
        done();
        await vi.waitFor(() => expect(reads).toEqual([7, 5, 7, 5]));
        await tick();
        expect(tabOf(bound).boundObject).toEqual(own);
        snapshot(obj(5), obj(12));
        await vi.waitFor(() => expect(tabOf(bound).boundObject).toEqual({ ...own, objectId: 12, definitionHash: "mine" }));
      });
      it("the one the Apply did change is the tab's (someone had dropped it and created it again)", async () => {
        defs = { 8: "theirs" };
        snapshot(obj(8));
        await applyOver();
        defs[8] = "mine";
        done();
        await vi.waitFor(() => expect(tabOf(bound).boundObject).toEqual({ ...own, objectId: 8, definitionHash: "mine" }));
      });

      /** Applies with no snapshot loaded; the script drops and creates the object (12 for 7). */
      const applyUnloaded = async () => {
        defs = { 5: "h5", 7: "h7" };
        await A.applyProcedure(bound);
        defs = { 5: "h5", 12: "mine" };
        done();
        await vi.waitFor(() => expect(reads).toEqual([7, 7]));
        await tick();
      };
      it.each([["alone", []], ["beside another", [5]]] as const)("no snapshot loaded, and one from before the run arrives first (the old object %s): the tab still takes the new one, never the other", async (_what, others) => {
        await applyUnloaded();
        snapshot(...others.map(obj), obj(7));
        await tick();
        expect(tabOf(bound).boundObject).toEqual(own);
        snapshot(...others.map(obj), obj(12));
        await vi.waitFor(() => expect(tabOf(bound).boundObject).toEqual({ ...own, objectId: 12, definitionHash: "mine" }));
      });
      it("no snapshot loaded and the first one is from after the run: its only object of that name is the new one", async () => {
        await applyUnloaded();
        snapshot(obj(12));
        await vi.waitFor(() => expect(tabOf(bound).boundObject).toEqual({ ...own, objectId: 12, definitionHash: "mine" }));
      });
      it("a loaded snapshot without any object is loaded: after Apply anyway the tab takes the object the run made", async () => {
        defs = {};
        snapshot();
        useSnapshots.setState((s) => ({ entries: Object.fromEntries(Object.entries(s.entries).map(([k, e]) => [k, { ...e, status: "fresh", snapshot: { ...e.snapshot, refreshedAt: 1 } }])) as any }));
        const p = A.applyProcedure(bound);
        await vi.waitFor(() => expect(dialogOf("confirm")).toBeTruthy());
        answer("confirm", true);
        await p;
        defs[12] = "mine";
        done();
        await vi.waitFor(() => expect(reads).toEqual([7, 7]));
        await tick();
        snapshot(obj(12));
        await vi.waitFor(() => expect(tabOf(bound).boundObject).toEqual({ ...own, objectId: 12, definitionHash: "mine" }));
      });
      it("no snapshot loaded and the id already lost: one left of that name is never taken for the new one", async () => {
        defs = { 5: "h5" };
        const p = A.applyProcedure(bound);
        await vi.waitFor(() => expect(dialogOf("confirm")).toBeTruthy());
        answer("confirm", true);
        await p;
        defs[12] = "mine";
        done();
        await vi.waitFor(() => expect(reads).toEqual([7, 7]));
        await tick();
        snapshot(obj(5)); // read before the run
        await tick();
        snapshot(obj(5), obj(12));
        await tick();
        expect(tabOf(bound).boundObject).toEqual(own);
      });

      it("Compare with the server reads by id, never another's by name, and says when the original is gone", async () => {
        defs = { 5: "h5", 7: "h7" };
        const p = A.compareWithServer(bound);
        await vi.waitFor(() => expect(dialogOf("diff")).toBeTruthy());
        expect(dialogOf("diff")).toMatchObject({ left: "def 7" });
        answer("diff", true);
        await p;
        defs = { 5: "h5" };
        await A.compareWithServer(bound);
        expect(dialogOf("diff")).toBeUndefined();
        expect(toasts().join()).toMatch(/public\.f was not found on the server/);
        expect(reads).toEqual([7, 7]);
      });

      it.each([["none", []], ["only the lost id", [7]], ["two", [8, 9]]] as const)("with %s of that name in the snapshot it says the original was not found, and applies only on a yes", async (_what, ids) => {
        defs = { 8: "theirs", 9: "other" };
        snapshot(...ids.map(obj));
        for (const yes of [false, true]) {
          const p = A.applyProcedure(bound);
          await vi.waitFor(() => expect(dialogOf("confirm")).toBeTruthy());
          expect(dialogOf("confirm")).toMatchObject({ title: "public.f was not found on the server", ok: "Apply anyway" });
          expect(ran()).toBe(0);
          answer("confirm", yes);
          await p;
          expect(ran()).toBe(yes ? 1 : 0);
        }
        expect(reads).toEqual([7, 7]); // never by name
      });

      it("an Apply that made it anew binds the tab to the one new object of the refreshed snapshot", async () => {
        defs = { 5: "h5", 7: "h7" };
        snapshot(obj(5), obj(7));
        await A.applyProcedure(bound);
        defs = { 5: "h5", 12: "mine" }; // DROP and CREATE in the script
        done();
        await vi.waitFor(() => expect(reads).toEqual([7, 7]));
        snapshot(obj(5)); // not there yet: the other one is never taken for it
        await tick();
        expect(tabOf(bound).boundObject).toMatchObject({ objectId: 7, definitionHash: "h7" });
        snapshot(obj(5), obj(12));
        await vi.waitFor(() => expect(tabOf(bound).boundObject).toMatchObject({ objectId: 12, definitionHash: "mine" }));
      });
    });
    it("after an Apply that dropped and created an object with a name of its own, it is read by name and the old id goes", async () => {
      let made = false;
      h.rpc.mockImplementation(async (m: string, p: any) => {
        if (m === "query.execute") return { executionId: "ex1" };
        if (m !== "meta.definition") return {};
        if (made && p.object.objectId != null) throw new RpcError("none", -1, "noDefinition");
        return { sql: "x", definitionHash: made ? "h2" : "h1", objectId: p.object.objectId ?? null };
      });
      await A.applyProcedure(id);
      made = true;
      (h.notify.get("query.done") ?? []).forEach((f) => f({ executionId: "ex1", state: "done" }));
      await vi.waitFor(() => expect(tabOf(id).boundObject).toMatchObject({ definitionHash: "h2", objectId: undefined }));
      // What was applied is the tab's new quick-diff baseline.
      expect(h.baselines.at(-1)).toEqual([id, "alter proc p"]);
    });
    it("Compare with the server: an object with a name of its own is found by name when its id misses; else the server's reason is said", async () => {
      let there = true;
      h.rpc.mockImplementation(async (m: string, p: any) => {
        if (m !== "meta.definition") return {};
        if (!there || p.object.objectId != null) throw new RpcError("No definition is available for dbo.p", -1, "noDefinition");
        return { sql: "by name", definitionHash: "h1", objectId: null };
      });
      const p = A.compareWithServer(id);
      await vi.waitFor(() => expect(dialogOf("diff")).toMatchObject({ left: "by name" }));
      answer("diff", true);
      await p;
      there = false;
      await A.compareWithServer(id);
      expect(toasts()).toContain("No definition is available for dbo.p");
    });
    it("compareWithServer opens a diff of server vs tab", async () => {
      h.rpc.mockResolvedValue({ sql: "server" });
      // "unsaved": the tab's file has unsaved changes (only a tab with a file is ever dirty).
      useTabs.getState().update(id, { dirty: true, filePath: "C:/work/p.sql" });
      const p = A.compareWithServer(id);
      await tick();
      expect(dialogOf("diff")).toMatchObject({
        left: "server", right: "alter proc p", leftTitle: "SERVER", rightTitle: "THIS TAB", leftSource: "Sales / db", rightUnsaved: true, prod: false, showWhitespace: false,
        // Slice 3: the right side is the tab itself, bound as read.
        rightTabId: id, bound: tabOf(id).boundObject,
      });
      // Apply… in the dialog runs the tab's own Apply (its checks and the sidecar's guards), not a path of its own.
      const onApply = dialogOf("diff").onApply as () => void;
      answer("diff", false);
      await p;
      h.rpc.mockClear();
      onApply();
      await vi.waitFor(() => expect(h.rpc.mock.calls.some(([m]) => m === "meta.definition")).toBe(true));
      // The server's hash differs from the tab's here, so Apply asks with its own conflict dialog: declined.
      await vi.waitFor(() => expect(dialogOf("diff")).toMatchObject({ okLabel: "Overwrite Server Version" }));
      answer("diff", false);
      await tick();
      useTabs.getState().update(id, { filePath: undefined });
      const q = A.compareWithServer(id);
      await vi.waitFor(() => expect(dialogOf("diff")).toMatchObject({ rightUnsaved: false }));
      answer("diff", true);
      await q;
    });
    it("compareWithServer: an Apply that ends while the server is read gives no verdict and no dialog, but says to compare again", async () => {
      h.rpc.mockImplementation(async (m: string) => {
        if (m !== "meta.definition") return {};
        const b = tabOf(id).boundObject!;
        useTabs.getState().update(id, { boundObject: { ...b, definitionHash: "h2" } });
        return { sql: "alter proc p", definitionHash: "h2" };
      });
      await A.compareWithServer(id);
      expect(dialogOf("diff")).toBeUndefined();
      expect(toasts().at(-1)).toBe("db.dbo.p changed while it was read from the server. Compare again.");
    });
    it("compareWithServer on a Production profile marks the dialog", async () => {
      useProfiles.setState({ profiles: useProfiles.getState().profiles.map((p) => (p.id === "ms1" ? { ...p, environment: "prod" } : p)) });
      h.rpc.mockResolvedValue({ sql: "server" });
      const p = A.compareWithServer(id);
      await vi.waitFor(() => expect(dialogOf("diff")).toMatchObject({ prod: true }));
      answer("diff", false);
      await p;
    });
    it("compareWithServer: the same text, or only other line endings, is said in a toast and opens no dialog", async () => {
      h.rpc.mockResolvedValue({ sql: "alter proc p" });
      await A.compareWithServer(id);
      expect(dialogOf("diff")).toBeUndefined();
      expect(useUi.getState().toasts.at(-1)).toMatchObject({ kind: "success", text: "db.dbo.p in this tab matches the server." });
      useUi.setState({ toasts: [] });
      h.models.get(id).text = "alter proc p\r\nas select 1";
      h.rpc.mockResolvedValue({ sql: "alter proc p\nas select 1" });
      await A.compareWithServer(id);
      expect(dialogOf("diff")).toBeUndefined();
      expect(toasts().at(-1)).toBe("db.dbo.p in this tab matches the server.");
    });
    it("compareWithServer: only whitespace differs: a toast whose Show opens the diff with whitespace shown", async () => {
      h.models.get(id).text = "alter proc p\n  as select 1  ";
      h.rpc.mockResolvedValue({ sql: "alter proc p\nas select 1" });
      await A.compareWithServer(id);
      expect(dialogOf("diff")).toBeUndefined();
      const t = useUi.getState().toasts.at(-1)!;
      expect(t).toMatchObject({ kind: "info", text: "db.dbo.p: only whitespace differs from the server.", action: { label: "Show" } });
      t.action!.run();
      await vi.waitFor(() => expect(dialogOf("diff")).toMatchObject({ left: "alter proc p\nas select 1", right: "alter proc p\n  as select 1  ", showWhitespace: true }));
      answer("diff", false);
      // The tab bound to another object before Show (its profile deleted unbinds it): nothing opens.
      await A.compareWithServer(id);
      const unbound = useUi.getState().toasts.at(-1)!;
      const bound = tabOf(id).boundObject;
      useTabs.getState().update(id, { boundObject: undefined });
      unbound.action!.run();
      await tick();
      expect(dialogOf("diff")).toBeUndefined();
      useTabs.getState().update(id, { boundObject: { ...bound!, name: "other" } });
      unbound.action!.run();
      await tick();
      expect(dialogOf("diff")).toBeUndefined();
      // Applied before Show (the hash moved on): the text read is old; said, and nothing opens.
      useTabs.getState().update(id, { boundObject: { ...bound!, definitionHash: "h2" } });
      unbound.action!.run();
      await tick();
      expect(dialogOf("diff")).toBeUndefined();
      expect(toasts().at(-1)).toBe("db.dbo.p changed since it was read from the server. Compare again.");
      useTabs.getState().update(id, { boundObject: bound });
      // The tab closed before Show: nothing opens.
      await A.compareWithServer(id);
      // A toast with the same text is joined to the shown one (its action is the newest): found by its text.
      const again = useUi.getState().toasts.find((x) => x.text === "db.dbo.p: only whitespace differs from the server.")!;
      await A.closeTab(id);
      again.action!.run();
      await tick();
      expect(dialogOf("diff")).toBeUndefined();
    });
    it("compareWithServer: two tabs on one object, both whitespace-only, get a toast each, and each Show opens its own tab", async () => {
      const other = A.newQueryTab({ profileId: "ms1", database: "db", text: "alter proc p\n\tas select 1", boundObject: tabOf(id).boundObject });
      useTabs.getState().update(other, { sessionId: "s1" });
      h.models.get(id).text = "alter proc p\n  as select 1  ";
      h.rpc.mockResolvedValue({ sql: "alter proc p\nas select 1" });
      await A.compareWithServer(id);
      await A.compareWithServer(other);
      const shown = useUi.getState().toasts.filter((x) => x.text === "db.dbo.p: only whitespace differs from the server.");
      expect(shown).toHaveLength(2);
      shown[0].action!.run();
      await vi.waitFor(() => expect(dialogOf("diff")).toMatchObject({ rightTabId: id }));
      answer("diff", false);
      shown[1].action!.run();
      await vi.waitFor(() => expect(dialogOf("diff")).toMatchObject({ rightTabId: other }));
      answer("diff", false);
    });
    it("compareWithServer from a quick-diff bar on a whitespace-only change opens the compare there, whitespace shown, not a toast", async () => {
      h.models.get(id).text = "alter proc p\n  as select 1";
      h.rpc.mockResolvedValue({ sql: "alter proc p\nas select 1" });
      const p = A.compareWithServer(id, { line: 2 });
      await vi.waitFor(() => expect(dialogOf("diff")).toMatchObject({ revealLine: 2, showWhitespace: true }));
      expect(toasts().some((t) => /only whitespace/.test(t))).toBe(false);
      answer("diff", false);
      await p;
    });
    it("compareWithServer from a quick-diff bar opens on that bar's line", async () => {
      h.rpc.mockResolvedValue({ sql: "server" });
      const p = A.compareWithServer(id, { line: 12 });
      // Whitespace shown, as the bars count it: a re-indented line clicked is there to see.
      await vi.waitFor(() => expect(dialogOf("diff")).toMatchObject({ revealLine: 12, showWhitespace: true }));
      answer("diff", false);
      await p;
    });
    it("compareWithServer: an Apply still checking that finds the object by a new id during the read changes nothing read: the dialog opens, bound as the tab is now", async () => {
      h.rpc.mockImplementation(async (m: string) => {
        if (m !== "meta.definition") return {};
        const b = tabOf(id).boundObject!;
        useTabs.getState().update(id, { boundObject: { ...b, objectId: 9 } });
        return { sql: "server", definitionHash: "h1" };
      });
      const p = A.compareWithServer(id);
      await vi.waitFor(() => expect(dialogOf("diff")).toMatchObject({ bound: { objectId: 9, definitionHash: "h1" } }));
      expect(toasts().some((t) => /changed while it was read/.test(t))).toBe(false);
      answer("diff", false);
      await p;
    });
    it("compareWithServer on PostgreSQL: the same toast, named by its database", async () => {
      const pgTab = A.newQueryTab({
        profileId: "pg1", database: "app", text: "create or replace view v as select 1",
        boundObject: { profileId: "pg1", database: "app", objectId: 3, schema: "public", name: "v", kind: "view", definitionHash: "h1" },
      });
      useTabs.getState().update(pgTab, { sessionId: "s2" });
      h.rpc.mockResolvedValue({ sql: "create or replace view v as select 1" });
      await A.compareWithServer(pgTab);
      expect(dialogOf("diff")).toBeUndefined();
      expect(toasts().at(-1)).toBe("app.public.v in this tab matches the server.");
      h.rpc.mockResolvedValue({ sql: "create or replace view v as select 2" });
      const p = A.compareWithServer(pgTab);
      await vi.waitFor(() => expect(dialogOf("diff")).toMatchObject({ leftSource: "Pg / app", language: "pgsql" }));
      answer("diff", false);
      await p;
    });
    it("compareWithServer: a line more or less is a change, even a blank one", async () => {
      h.rpc.mockResolvedValue({ sql: "alter proc p\n" });
      const p = A.compareWithServer(id);
      await vi.waitFor(() => expect(dialogOf("diff")).toBeTruthy());
      answer("diff", false);
      await p;
    });
    it("textDifference judges as the diff with Ignore whitespace on shows it", () => {
      expect(A.textDifference("a\nb", "a\nb")).toBe("same");
      expect(A.textDifference("a\r\nb", "a\nb")).toBe("same");
      expect(A.textDifference("a\rb", "a\nb")).toBe("same");
      expect(A.textDifference("a\n  b\t", "a\nb")).toBe("whitespace");
      expect(A.textDifference("a\u00a0\nb", "a\nb")).toBe("whitespace"); // JS trim, as Monaco's
      expect(A.textDifference("a b", "ab")).toBe("different"); // inside a line, whitespace is a change
      expect(A.textDifference("a\nb\n", "a\nb")).toBe("different");
      expect(A.textDifference("a\n\nb", "a\nb")).toBe("different");
      expect(A.textDifference("", "")).toBe("same");
      // Monaco shows an empty side as one change even with whitespace ignored.
      expect(A.textDifference("", "   ")).toBe("different");
      expect(A.textDifference(" ", "")).toBe("different");
      // A byte order mark: Monaco's buffer drops it, so the diff would show nothing.
      expect(A.textDifference("\ufeffa\nb", "a\nb")).toBe("same");
      expect(A.textDifference("\ufeffa\n b", "a\nb")).toBe("whitespace");
    });
  });
});

describe("showPlan", () => {
  it("ignores tabs without a profile", async () => {
    await A.showPlan("zz", "estimated");
    const id = A.newQueryTab();
    await A.showPlan(id, "estimated");
    expect(h.rpc).not.toHaveBeenCalled();
  });
  it("SQL Server actual plan executes the query with actualPlan", async () => {
    h.rpc.mockResolvedValue({ executionId: "e1" });
    const id = A.newQueryTab({ profileId: "ms1" });
    useTabs.getState().update(id, { sessionId: "s1" });
    await A.showPlan(id, "actual");
    expect(h.rpc.mock.calls.find((c) => c[0] === "query.execute")![1].options.actualPlan).toBe(true);
    expect(useTabs.getState().tabs[id].bottomTab).toBe("plan");
  });
  const planParams = (mode: string, extra: object = {}) => ({ sessionId: "s1", sql: "select 1", mode, confirmedRun: mode === "actual", confirmedProd: false, confirmedDestructive: false, ...extra });
  it.each([["ms1", "estimated"], ["pg1", "estimated"]] as const)("estimated plan on %s runs as an execution of the tab via plan.get", async (pid, mode) => {
    h.rpc.mockResolvedValue({ executionId: "p1" });
    const off = A.installExecutionListeners();
    const id = A.newQueryTab({ profileId: pid });
    useTabs.getState().update(id, { sessionId: "s1" });
    await A.showPlan(id, mode);
    expect(h.rpc).toHaveBeenCalledWith("plan.get", planParams(mode));
    const t = useTabs.getState().tabs[id];
    expect(t.bottomTab).toBe("plan");
    expect(t.activeExecutionId).toBe("p1");
    expect(t.busy).toBe(true); // Cancel reaches it like any run (query.cancel)
    expect(h.stream).toHaveBeenCalledWith("p1", expect.anything());
    // The plan arrives as query.plan on that execution.
    (h.notify.get("query.plan") ?? []).forEach((f) => f({ executionId: "p1", batchIndex: 0, plan: { statements: [] }, raw: "raw" }));
    expect(useExecutions.getState().views.p1.plans[0].raw).toBe("raw");
    off();
  });
  it("a plan blocked by the sidecar's guard asks, then is sent again with each confirmation", async () => {
    const block = (reason: string) => ({ reason, profileName: "Pg", server: "prod", database: "postgres", environment: "prod", findings: [] });
    const sent: any[] = [];
    h.rpc.mockImplementation(async (_m: string, p: any) => {
      sent.push({ ...p });
      return !p.confirmedProd ? { blocked: block("prodFirstRun") } : !p.confirmedDestructive ? { blocked: block("destructive") } : { executionId: "p2" };
    });
    const id = A.newQueryTab({ profileId: "pg1" });
    useTabs.getState().update(id, { sessionId: "s1" });
    const p = A.showPlan(id, "estimated");
    await vi.waitFor(() => expect(dialogOf("guard")?.block.reason).toBe("prodFirstRun"));
    answer("guard", true);
    await vi.waitFor(() => expect(dialogOf("guard")?.block.reason).toBe("destructive"));
    answer("guard", true);
    await p;
    expect(sent.map((x) => [x.confirmedProd, x.confirmedDestructive])).toEqual([[false, false], [true, false], [true, true]]);
    expect(tabOf(id).activeExecutionId).toBe("p2");
  });
  it("a declined guard sends nothing more and starts no run", async () => {
    h.rpc.mockResolvedValue({ blocked: { reason: "prodFirstRun", profileName: "Pg", server: "prod", findings: [] } });
    const id = A.newQueryTab({ profileId: "pg1" });
    useTabs.getState().update(id, { sessionId: "s1" });
    const p = A.showPlan(id, "estimated");
    await vi.waitFor(() => expect(dialogOf("guard")).toBeTruthy());
    answer("guard", false);
    await p;
    expect(h.rpc).toHaveBeenCalledTimes(1);
    expect(tabOf(id).activeExecutionId).toBeUndefined();
  });
  it("a refused plan (an open DuckDB transaction) shows the reason in Messages", async () => {
    useProfiles.setState({ profiles: [ms, pg, { id: "dk1", name: "Duck", engine: "duckDb", environment: "dev", auth: "none" } as never], groups: [] });
    h.rpc.mockRejectedValue(new RpcError("DuckDB has no savepoints, so an actual plan inside your open transaction…", -32000, "unsupported"));
    const id = A.newQueryTab({ profileId: "dk1" });
    useTabs.getState().update(id, { sessionId: "s1" });
    const p = A.showPlan(id, "actual");
    await tick();
    answer("confirm", true);
    await p;
    const view = useExecutions.getState().views[tabOf(id).activeExecutionId!];
    expect(view.messages[0].message).toContain("no savepoints");
    expect(toasts()).toContain("DuckDB has no savepoints, so an actual plan inside your open transaction…");
  });
  it.each([
    ["pg1", "savepoint"],
    ["dk1", "no savepoints"],
  ] as const)("%s actual plan asks first, with what the sidecar does on that engine", async (pid, says) => {
    useProfiles.setState({ profiles: [ms, pg, { id: "dk1", name: "Duck", engine: "duckDb", environment: "dev", auth: "none" } as never], groups: [] });
    h.rpc.mockResolvedValue({ executionId: "p3" });
    const id = A.newQueryTab({ profileId: pid });
    useTabs.getState().update(id, { sessionId: "s1" });
    let p = A.showPlan(id, "actual");
    await tick();
    expect(dialogOf("confirm").ok).toBe("Run EXPLAIN ANALYZE");
    expect(dialogOf("confirm").body).toContain("rolls it back");
    expect(dialogOf("confirm").body).toContain(says);
    answer("confirm", false);
    await p;
    expect(h.rpc).not.toHaveBeenCalled();
    p = A.showPlan(id, "actual");
    await tick();
    answer("confirm", true);
    await p;
    expect(h.rpc).toHaveBeenCalledWith("plan.get", planParams("actual"));
  });
  it.each([
    ["oracle", "DDL is refused"],
    ["mySql", "only for SELECT and TABLE statements"],
  ] as const)("%s: the actual plan asks first, naming the rollback and what is refused, then sends plan.get", async (engine, refused) => {
    useProfiles.setState({ profiles: [ms, pg, { id: "or1", name: "Ora", engine, environment: "dev", auth: "password", username: "app" } as never], groups: [] });
    h.rpc.mockResolvedValue({ executionId: "p5" });
    const id = A.newQueryTab({ profileId: "or1" });
    useTabs.getState().update(id, { sessionId: "s1" });
    const p = A.showPlan(id, "actual");
    await tick();
    expect(dialogOf("confirm").ok).toBe("Run for the actual plan");
    expect(dialogOf("confirm").body).toContain("rolls it back");
    expect(dialogOf("confirm").body).toContain(refused);
    answer("confirm", true);
    await p;
    expect(h.rpc).toHaveBeenCalledWith("plan.get", planParams("actual"));
  });
  it.each([["sqlite", "SQLite"], ["clickHouse", "ClickHouse"]] as const)("%s: no actual plans; says so and sends nothing, the estimated plan still works", async (engine, name) => {
    useProfiles.setState({ profiles: [ms, pg, { id: "x1", name: "X", engine, environment: "dev", auth: "none" } as never], groups: [] });
    h.rpc.mockResolvedValue({ executionId: "p4" });
    const id = A.newQueryTab({ profileId: "x1" });
    useTabs.getState().update(id, { sessionId: "s1" });
    await A.showPlan(id, "actual");
    expect(h.rpc).not.toHaveBeenCalled();
    expect(toasts()).toContain(`${name} shows the estimated plan only. Use Explain.`);
    await A.showPlan(id, "estimated");
    expect(h.rpc).toHaveBeenCalledWith("plan.get", planParams("estimated"));
  });
  it.each(["estimated", "actual"] as const)("Cassandra has no %s plan: the reason is said without a hint to Explain, and nothing is sent", async (mode) => {
    useProfiles.setState({ profiles: [ms, pg, { id: "x1", name: "X", engine: "cassandra", environment: "dev", auth: "password" } as never], groups: [] });
    const id = A.newQueryTab({ profileId: "x1" });
    useTabs.getState().update(id, { sessionId: "s1" });
    await A.showPlan(id, mode);
    expect(h.rpc).not.toHaveBeenCalled();
    expect(toasts()).toContain("Cassandra has no EXPLAIN, so there is no query plan to show. Turn on Tracing in Messages to see what a query did.");
  });
  it.each(["estimated", "actual"] as const)("a server that reports no %s plan: the palette and the shortcut say its reason and send nothing", async (mode) => {
    const reason = "The login lacks SHOWPLAN permission in this database.";
    const off = { available: false, reason };
    useConnections.setState({ servers: { ms1: { profileId: "ms1", sessionId: "ex", status: "connected", databases: [], database: "Sales", caps: { estimatedPlan: off, actualPlan: off } as never } } });
    const id = A.newQueryTab({ profileId: "ms1", database: "sales" });
    useTabs.getState().update(id, { sessionId: "s1" });
    // Opening the tab reads its schema: only what runs or plans counts here.
    const sent = () => h.rpc.mock.calls.map((c) => c[0]).filter((m) => m === "plan.get" || m === "query.execute");
    await A.showPlan(id, mode);
    expect(sent()).toEqual([]);
    expect(toasts()).toEqual([reason]);
    // The permission is one database's: in another the server decides.
    useTabs.getState().update(id, { database: "Stock" });
    h.rpc.mockResolvedValue({ executionId: "p9" });
    await A.showPlan(id, mode);
    expect(sent()).toEqual([mode === "estimated" ? "plan.get" : "query.execute"]);
  });
  it("does nothing for empty sql or a busy tab, and toasts errors", async () => {
    const id = A.newQueryTab({ profileId: "pg1" });
    h.exec = { sql: " ", lineOffset: 1, isSelection: false };
    await A.showPlan(id, "estimated");
    expect(h.rpc).not.toHaveBeenCalled();
    h.exec = { sql: "select 1", lineOffset: 1, isSelection: false };
    useTabs.getState().update(id, { sessionId: "s1", busy: true });
    await A.showPlan(id, "estimated");
    expect(h.rpc).not.toHaveBeenCalled();
    expect(toasts()).toContain("A query is already running in this tab.");
    useTabs.getState().update(id, { busy: false });
    h.rpc.mockRejectedValue(new Error("planfail"));
    await A.showPlan(id, "estimated");
    expect(toasts()).toContain("planfail");
  });
});

describe("misc tab actions", () => {
  it("formatTab runs the format action when an editor exists", async () => {
    const run = vi.fn(async () => {});
    h.editor = { getAction: (n: string) => (n === "editor.action.formatDocument" ? { run } : null) };
    await A.formatTab("t");
    expect(run).toHaveBeenCalled();
    h.editor = undefined;
    await A.formatTab("t");
    h.editor = { getAction: () => null };
    await A.formatTab("t");
    expect(toasts()).toEqual([]);
    // A notebook with a text cell in front: no cell's text to format.
    h.editor = undefined;
    useTabs.getState().add({ id: "nf", title: "a.sqlbook", notebook: true, profileId: "ms1" });
    await A.formatTab("nf");
    expect(toasts()).toEqual(["Click a SQL cell first"]);
  });
  it("formatTab says why in a dialect of commands, and runs no formatter (Phase D9: commandLines)", async () => {
    const run = vi.fn(async () => {});
    h.editor = { getAction: () => ({ run }) };
    useTabs.getState().add({ id: "cmd", title: "q", profileId: "ms1" });
    DIALECTS.tsql.commandLines = true;
    try {
      await A.formatTab("cmd");
    } finally {
      DIALECTS.tsql.commandLines = false;
    }
    expect(run).not.toHaveBeenCalled();
    expect(toasts()).toEqual(["Format works on SQL only, and T-SQL is not SQL."]);
  });
  it("toggleTrace starts and stops a trace", async () => {
    await A.toggleTrace("zz");
    h.rpc.mockResolvedValue({ traceId: "tr1" });
    const id = A.newQueryTab({ profileId: "ms1" });
    useTabs.getState().update(id, { sessionId: "s1" });
    await A.toggleTrace(id);
    expect(useTabs.getState().tabs[id]).toMatchObject({ traceId: "tr1", bottomTab: "runtime", runtimeTool: "trace", bottomOpen: true });
    await A.toggleTrace(id);
    expect(h.rpc).toHaveBeenCalledWith("trace.stop", { traceId: "tr1" });
    expect(useTabs.getState().tabs[id].traceId).toBeUndefined();
    h.rpc.mockRejectedValue(new Error("tracefail"));
    await A.toggleTrace(id);
    expect(toasts()).toContain("tracefail");
  });
  it("setBottomTab / toggleBottom / activateTab", () => {
    const id = A.newQueryTab();
    A.setBottomTab(id, "messages");
    expect(useTabs.getState().tabs[id]).toMatchObject({ bottomTab: "messages", bottomOpen: true });
    A.toggleBottom(id);
    expect(useTabs.getState().tabs[id].bottomOpen).toBe(false);
    A.toggleBottom("zz");
    const act = vi.fn();
    A.workspaceHooks.activate = act;
    A.activateTab(id);
    expect(act).toHaveBeenCalledWith(id);
  });
  it("toggleMaximize fills the tab with the panel and restores it; hiding a maximized panel restores the editor", () => {
    const id = A.newQueryTab();
    A.toggleBottom(id);
    A.toggleMaximize(id);
    expect(useTabs.getState().tabs[id]).toMatchObject({ bottomMax: true, bottomOpen: true });
    A.toggleMaximize(id);
    expect(useTabs.getState().tabs[id].bottomMax).toBe(false);
    A.toggleMaximize(id);
    A.toggleBottom(id);
    expect(useTabs.getState().tabs[id]).toMatchObject({ bottomMax: false, bottomOpen: false });
    A.toggleMaximize("zz");
  });
  it("showRun / stepRun move between the kept runs and reset the ledger selection and comparison", () => {
    const id = A.newQueryTab();
    useTabs.getState().update(id, { executions: ["r1", "r2", "r3"], activeExecutionId: "r3", resultIndex: 2, ledgerError: 0, compare: { executionId: "r3", resultIndex: 1 } });
    A.showRun(id, "r1");
    expect(useTabs.getState().tabs[id]).toMatchObject({ activeExecutionId: "r1", resultIndex: 0, ledgerError: undefined, compare: undefined });
    A.stepRun(id, 1);
    expect(useTabs.getState().tabs[id].activeExecutionId).toBe("r2");
    A.stepRun(id, 1);
    A.stepRun(id, 1);
    expect(useTabs.getState().tabs[id].activeExecutionId).toBe("r3");
    A.showRun(id, "gone");
    expect(useTabs.getState().tabs[id].activeExecutionId).toBe("r3");
    A.stepRun("zz", -1);
  });
  it("showRun stays on a run whose shown set has staged changes, and says why", () => {
    const id = A.newQueryTab();
    useTabs.getState().update(id, { executions: ["r1", "r2"], activeExecutionId: "r2", resultIndex: 0 });
    executionData.set("r2", { resultSets: [{ index: 0 }], byIndex: () => ({}) } as never);
    stagings.set("r2:0", { hasChanges: true } as never);
    try {
      A.showRun(id, "r1");
      A.stepRun(id, -1);
      expect(useTabs.getState().tabs[id].activeExecutionId).toBe("r2");
      expect(useUi.getState().toasts.some((t) => t.text === "Apply or discard the staged changes to show another run")).toBe(true);
      stagings.clear();
      A.showRun(id, "r1");
      expect(useTabs.getState().tabs[id].activeExecutionId).toBe("r1");
    } finally {
      stagings.clear();
      executionData.delete("r2");
    }
  });
  it("onSidecarRestarted names tabs whose transaction state was unknown as possibly lost (M9)", () => {
    const a = A.newQueryTab({ profileId: "ms1", title: "a.sql" });
    useTabs.getState().update(a, { sessionId: "s1", txState: "unknown" });
    h.rpc.mockResolvedValue({});
    A.onSidecarRestarted();
    expect(useUi.getState().banner?.text).toMatch(/may have been open in a\.sql were lost too/);
  });

  it("onSidecarRestarted resets sessions and shows a banner naming lost transactions", () => {
    const a = A.newQueryTab({ profileId: "ms1", title: "a.sql" });
    const b = A.newQueryTab({ profileId: "pg1", title: "b.sql" });
    useTabs.getState().update(a, { sessionId: "s1", txState: "open", busy: true, traceId: "t" });
    useTabs.getState().update(b, { sessionId: "s2" });
    h.rpc.mockResolvedValue({});
    A.onSidecarRestarted();
    expect(useTabs.getState().tabs[a]).toMatchObject({ sessionId: undefined, txState: "none", busy: false, traceId: undefined });
    expect(useUi.getState().banner?.text).toMatch(/Open transactions in a\.sql were lost/);
    useTabs.getState().update(a, { txState: "none" });
    A.onSidecarRestarted();
    expect(useUi.getState().banner?.text).toMatch(/no work was lost/);
  });

  it("duplicateTab clones a tab with its text and connection", () => {
    const a = A.newQueryTab({ profileId: "ms1", database: "db1", title: "query.sql", text: "select 42" });
    const b = A.duplicateTab(a);
    expect(b).toBeDefined();
    expect(useTabs.getState().tabs[b!]).toMatchObject({ profileId: "ms1", database: "db1", title: "query (copy).sql" });
    expect(h.models.get(b!).getValue()).toBe("select 42");
    expect(A.duplicateTab("unknown")).toBeUndefined();
  });
});

it("duplicates an unbound tab without inheriting another active tab's connection", () => {
  const source = A.newQueryTab({ profileId: "", text: "SELECT 1", title: "scratch.sql" });
  A.newQueryTab({ profileId: "pg1" });
  const copy = A.duplicateTab(source)!;
  expect(useTabs.getState().tabs[copy].profileId).toBeUndefined();
  expect(h.models.get(copy).getValue()).toBe("SELECT 1");
  expect(useTabs.getState().tabs[copy].title).toBe("scratch (copy).sql");
});

describe("notebook tabs in the shell (Phase C3)", () => {
  const hooks = async () => (await import("../../notebook/hooks")).notebookHooks;
  beforeEach(() => {
    useTabs.setState({ tabs: {}, order: [], activeId: undefined });
    useProfiles.setState({ profiles: [ms] });
    useClosedTabs.getState().clear();
  });

  // A cell shows no plan: Explain did nothing and said nothing, an actual plan ran the cell without showing one.
  it.each(ENGINE_LIST)("%s: a plan on a notebook says that plans work in a query tab, and runs nothing", async (engine) => {
    const nb = await hooks();
    nb.run = vi.fn(async () => {});
    useProfiles.setState({ profiles: [{ ...ms, id: "x1", engine } as never] });
    useTabs.getState().add({ id: "n2", title: "b.sqlbook", notebook: true, profileId: "x1" });
    h.rpc.mockClear();
    for (const mode of ["estimated", "actual"] as const) {
      useUi.setState({ toasts: [] });
      await A.showPlan("n2", mode);
      expect(toasts()).toEqual([expect.stringMatching(engine === "cassandra" ? /^Cassandra has no EXPLAIN/ : /^Plans work in a query tab, not yet in a notebook$/)]);
    }
    expect(nb.run).not.toHaveBeenCalled();
    expect(h.rpc).not.toHaveBeenCalled();
  });

  it("Run on a notebook runs its cells, not an editor's text; Cancel stops its queue too", async () => {
    const nb = await hooks();
    nb.run = vi.fn(async () => {});
    nb.cancel = vi.fn();
    h.rpc.mockResolvedValue({});
    useTabs.getState().add({ id: "n1", title: "a.sqlbook", notebook: true, profileId: "ms1", activeExecutionId: "e1" });
    useExecutions.getState().put({ id: "e1", tabId: "n1", sessionId: "s", state: "running", startedAt: 0, resultSetCount: 0, truncated: false, messages: [], statistics: [], plans: [], sql: "", lineOffset: 1 });
    expect(await A.runQuery("n1")).toBeUndefined();
    expect(nb.run).toHaveBeenCalledWith("n1");
    expect(h.rpc).not.toHaveBeenCalledWith("query.execute", expect.anything());
    await A.cancelQuery("n1");
    expect(nb.cancel).toHaveBeenCalledWith("n1");
    expect(h.rpc).toHaveBeenCalledWith("query.cancel", { executionId: "e1" });
  });

  it("closing a notebook remembers its document for Ctrl+Shift+T and disposes its cells", async () => {
    const nb = await hooks();
    nb.text = () => "select 1";
    nb.serialize = () => '{"format":"querithm.sqlbook"}';
    nb.dispose = vi.fn();
    useTabs.getState().add({ id: "n1", title: "a.sqlbook", notebook: true, profileId: "ms1" });
    expect(await A.closeTab("n1")).toBe(true);
    expect(nb.dispose).toHaveBeenCalledWith("n1");
    expect(useClosedTabs.getState().list[0]).toMatchObject({ title: "a.sqlbook", notebook: true, sql: '{"format":"querithm.sqlbook"}' });
  });

  it("executeOnTab is the one guarded path: a Prod first run asks, then sends the confirmation", async () => {
    useProfiles.setState({ profiles: [{ ...ms, environment: "prod" }] });
    useTabs.getState().add({ id: "t1", title: "q.sql", profileId: "ms1", sessionId: "s1" });
    h.rpc.mockImplementation(async (m: string, p: any) =>
      m === "query.execute" ? (p.options.confirmedProd ? { executionId: "e9" } : { blocked: { reason: "prodFirstRun", statements: [] } }) : undefined);
    const run = A.executeOnTab("t1", "select 1", 1);
    await vi.waitFor(() => expect(useUi.getState().dialogs.at(-1)?.kind).toBe("guard"));
    answer("guard", true);
    expect(await run).toMatchObject({ sessionId: "s1", executionId: "e9", options: { confirmedProd: true } });
  });

  it("a run whose tab moved to another server while it was sent is not run again there when its session is gone (production safety)", async () => {
    useProfiles.setState({ profiles: [{ ...ms, environment: "prod" }, pg] });
    useConnections.setState({ servers: { pg1: { profileId: "pg1", sessionId: "ex", status: "connected", databases: [] } } });
    useTabs.getState().add({ id: "t1", title: "q.sql", profileId: "ms1", database: "master", sessionId: "s1" });
    let lose!: () => void;
    h.rpc.mockImplementation(async (m: string) => {
      if (m === "query.execute") return new Promise((_r, reject) => (lose = () => reject(new RpcError("gone", -32000, "notFound"))));
      if (m === "session.open") return { sessionId: "s9" };
      return {};
    });
    const run = A.executeOnTab("t1", "DELETE FROM t", 1, { confirmedDestructive: true });
    await vi.waitFor(() => expect(lose).toBeTypeOf("function"));
    // The user moves the tab (its old session closes, so the execute answers notFound).
    useTabs.getState().update("t1", { profileId: "pg1", database: "postgres", sessionId: undefined });
    lose();
    expect(await run).toBeUndefined();
    expect(h.rpc.mock.calls.filter((c) => c[0] === "query.execute")).toHaveLength(1);
    expect(h.rpc.mock.calls.some((c) => c[0] === "session.open")).toBe(false);
  });

  it("a run whose profile was deleted while it was sent says the connection was removed, not that the tab moved", async () => {
    useTabs.getState().add({ id: "t1", title: "q.sql", profileId: "ms1", database: "master", sessionId: "s1" });
    let lose!: () => void;
    h.rpc.mockImplementation(async (m: string) => {
      if (m === "query.execute") return new Promise((_r, reject) => (lose = () => reject(new RpcError("gone", -32000, "notFound"))));
      return {};
    });
    const run = A.executeOnTab("t1", "select 1", 1);
    await vi.waitFor(() => expect(lose).toBeTypeOf("function"));
    // What deleteProfile does to the tab: the profile goes, the tab falls back to "Not connected".
    useProfiles.setState({ profiles: [pg] });
    useTabs.getState().update("t1", { profileId: undefined, database: undefined, sessionId: undefined });
    lose();
    expect(await run).toBeUndefined();
    expect(toasts()).toEqual(["The tab's connection was removed while the query was sent: it was not run."]);
    expect(h.rpc.mock.calls.some((c) => c[0] === "session.open")).toBe(false);
  });

  it("two runs that both lose the session reopen it once: the later notFound keeps the session the first reopened", async () => {
    useConnections.setState({ servers: { ms1: { profileId: "ms1", sessionId: "ex", status: "connected", databases: [] } } });
    useTabs.getState().add({ id: "t1", title: "a.sqlbook", notebook: true, profileId: "ms1", sessionId: "s1" });
    const lost: (() => void)[] = [];
    let opens = 0;
    h.rpc.mockImplementation(async (m: string, p: any) => {
      if (m === "query.execute") {
        if (p.sessionId === "s1") return new Promise((_r, reject) => lost.push(() => reject(new RpcError("gone", -32000, "notFound"))));
        return { executionId: `e-${p.sql}` };
      }
      if (m === "session.open") return { sessionId: `s${++opens + 1}` };
      return {};
    });
    const a = A.executeOnTab("t1", "a", 1);
    const b = A.executeOnTab("t1", "b", 1);
    await vi.waitFor(() => expect(lost).toHaveLength(2));
    lost[0]();
    expect(await a).toMatchObject({ sessionId: "s2", executionId: "e-a" });
    lost[1]();
    expect(await b).toMatchObject({ sessionId: "s2", executionId: "e-b" });
    expect(opens).toBe(1);
    expect(tabOf("t1").sessionId).toBe("s2");
  });
});

// Phase D8 S7: Cassandra runs carry the tab's consistency levels and its Tracing toggle.
describe("Cassandra runs", () => {
  const ca: any = { id: "ca1", name: "Ca", engine: "cassandra", environment: "dev", auth: "password", options: { cassandraConsistency: "LOCAL_QUORUM" } };
  const ca2: any = { ...ca, id: "ca2", name: "Ca2" };
  const chosen = { consistency: "QUORUM", serialConsistency: "SERIAL", tracing: true };
  const executed = () => h.rpc.mock.calls.filter((c) => c[0] === "query.execute");
  beforeEach(() => {
    useProfiles.setState({ profiles: [ms, pg, ca, ca2], groups: [] });
    h.rpc.mockResolvedValue({ executionId: "e1" });
    h.exec = { sql: "select 1", lineOffset: 1, isSelection: false };
  });

  it("send the tab's levels and tracing; unset levels go as null, for the sidecar to take the connection's", async () => {
    const id = A.newQueryTab({ profileId: "ca1", text: "select 1" });
    useTabs.getState().update(id, { sessionId: "s1" });
    await A.runQuery(id);
    expect(executed()[0][1].options).toMatchObject({ consistency: null, serialConsistency: null, tracing: false });
    useTabs.getState().update(id, { busy: false, ...chosen });
    await A.runQuery(id);
    expect(executed()[1][1].options).toMatchObject(chosen);
  });

  it("a level chosen while the session still opens is the one the run asks for", async () => {
    let opened!: (v: unknown) => void;
    h.rpc.mockImplementation((m: string) => (m === "session.open" ? new Promise((r) => (opened = r)) : Promise.resolve(m === "query.execute" ? { executionId: "e1" } : undefined)));
    const id = A.newQueryTab({ profileId: "ca1", text: "select 1" });
    const p = A.runQuery(id);
    await vi.waitFor(() => expect(opened).toBeTruthy());
    useTabs.getState().update(id, { consistency: "QUORUM" });
    opened({ sessionId: "s1", database: "shop", txState: "none" });
    await p;
    expect(executed()[0][1].options.consistency).toBe("QUORUM");
  });

  it.each(["ms1", "pg1"])("a tab on another engine (%s) sends none of them, whatever it holds", async (profileId) => {
    const id = A.newQueryTab({ profileId, text: "select 1" });
    useTabs.getState().update(id, { sessionId: "s1", ...chosen });
    await A.runQuery(id);
    expect(executed()[0][1].options).toMatchObject({ consistency: null, serialConsistency: null, tracing: null });
  });

  it("a duplicated tab keeps the levels and starts untraced", () => {
    const a = A.newQueryTab({ profileId: "ca1", text: "x" });
    useTabs.getState().update(a, chosen);
    const b = A.duplicateTab(a)!;
    expect(tabOf(b)).toMatchObject({ consistency: "QUORUM", serialConsistency: "SERIAL" });
    expect(tabOf(b).tracing).toBeUndefined();
  });

  it.each(["ca2", "ms1"])("moving the tab to another connection (%s) drops the levels and tracing", async (to) => {
    const id = A.newQueryTab({ profileId: "ca1" });
    useTabs.getState().update(id, chosen);
    await A.changeConnection(id, to);
    expect(tabOf(id).profileId).toBe(to);
    for (const k of ["consistency", "serialConsistency", "tracing"] as const) expect(tabOf(id)[k]).toBeUndefined();
  });

  it.each([
    ["destructive", "Each write takes effect at once and cannot be rolled back."],
    ["prodWrite", "Each write takes effect at once and cannot be rolled back."],
    ["prodFirstRun", undefined],
  ])("a %s confirmation carries the note about writes: %s", async (reason, note) => {
    const id = A.newQueryTab({ profileId: "ca1", text: "x" });
    useTabs.getState().update(id, { sessionId: "s1" });
    h.rpc.mockResolvedValue({ blocked: { reason, profileName: "Ca", server: "s", findings: [] } });
    const p = A.runQuery(id);
    await vi.waitFor(() => expect(dialogOf("guard")).toBeTruthy());
    expect(dialogOf("guard").note).toBe(note);
    answer("guard", false);
    await p;
    expect(executed()).toHaveLength(1);
  });

  it.each(["ms1", "pg1"])("the confirmations of other engines carry no note (%s)", async (profileId) => {
    const id = A.newQueryTab({ profileId, text: "x" });
    useTabs.getState().update(id, { sessionId: "s1" });
    h.rpc.mockResolvedValue({ blocked: { reason: "prodWrite", profileName: "P", server: "s", findings: [] } });
    const p = A.runQuery(id);
    await vi.waitFor(() => expect(dialogOf("guard")).toBeTruthy());
    expect(dialogOf("guard").note).toBeUndefined();
    answer("guard", false);
    await p;
  });
});

// D4 S06: Oracle runs carry the tab's DBMS_OUTPUT toggle; errors mark the editor from the server's column.
describe("Oracle runs", () => {
  const ora: any = { id: "ora1", name: "Ora", engine: "oracle", environment: "dev", auth: "password", databaseDefault: "FREEPDB1" };
  const executed = () => h.rpc.mock.calls.filter((c) => c[0] === "query.execute");

  it("send the tab's DBMS_OUTPUT toggle (unset is on); other engines send none", async () => {
    useProfiles.setState({ profiles: [ms, pg, ora], groups: [] });
    h.rpc.mockResolvedValue({ executionId: "e1" });
    const id = A.newQueryTab({ profileId: "ora1", text: "BEGIN NULL; END;" });
    useTabs.getState().update(id, { sessionId: "s1" });
    h.exec = { sql: "BEGIN NULL; END;", lineOffset: 1, isSelection: false };
    await A.runQuery(id);
    expect(executed()[0][1].options.serverOutput).toBe(true);
    useTabs.getState().update(id, { busy: false, serverOutput: false });
    await A.runQuery(id);
    expect(executed()[1][1].options.serverOutput).toBe(false);
    const msId = A.newQueryTab({ profileId: "ms1", text: "select 1" });
    useTabs.getState().update(msId, { sessionId: "s2", serverOutput: true });
    h.exec = { sql: "select 1", lineOffset: 1, isSelection: false };
    await A.runQuery(msId);
    expect(executed()[2][1].options.serverOutput).toBeNull();
  });

  it("tabServerOutput: on by default where the engine has server output, null where it has none", () => {
    expect(A.tabServerOutput(undefined, "oracle")).toBe(true);
    expect(A.tabServerOutput({ serverOutput: false }, "oracle")).toBe(false);
    for (const e of ["mssql", "pg", "sqlite", "mySql", "duckDb"] as const) expect(A.tabServerOutput({ serverOutput: true }, e)).toBeNull();
  });

  it("an error's marker starts at the server's column, or the line's start without one or past the line's end", () => {
    const model = { getLineMaxColumn: () => 20 };
    expect(A.errorStartColumn(model, { editorLine: 2, editorColumn: 7 })).toBe(7);
    expect(A.errorStartColumn(model, { editorLine: 2, editorColumn: null })).toBe(1);
    expect(A.errorStartColumn(model, { editorLine: 2, editorColumn: 25 })).toBe(1);
    expect(A.errorStartColumn(model, { editorLine: 2, editorColumn: 0 })).toBe(1);
  });
});


describe("busy feedback (ARCHITECTURE §16)", () => {
  /** A call the test answers later: rpc(method) waits until `release()`. */
  function hold(method: string, answer: unknown) {
    let release!: () => void;
    const gate = new Promise<void>((r) => (release = r));
    const calls: unknown[][] = [];
    h.rpc.mockImplementation(async (m: string, p: unknown) => {
      calls.push([m, p]);
      if (m === method) {
        await gate;
        return typeof answer === "function" ? (answer as (p: unknown) => unknown)(p) : answer;
      }
      if (m === "session.open") return { sessionId: "s1", database: "db" };
      if (m === "query.execute") return { executionId: "e1" };
      return undefined;
    });
    return { release: () => release(), calls, count: (m: string) => calls.filter((c) => c[0] === m).length };
  }
  const entries = () => useBusy.getState().entries;
  const tabCount = () => Object.keys(useTabs.getState().tabs).length;
  const every: any[] = ENGINE_LIST.map((e) => ({ id: `p-${e}`, name: `On ${e}`, engine: e, environment: "dev", auth: "windows", databaseDefault: "db" }));
  const connectAll = () =>
    useConnections.setState({
      servers: Object.fromEntries(every.map((p) => [p.id, { profileId: p.id, sessionId: `ex-${p.id}`, status: "connected", databases: [] }])),
      order: every.map((p) => p.id),
    });

  it.each(ENGINE_LIST)("%s: Script as says it is scripting, on the object's row, and a second click opens no second tab", async (engine) => {
    useProfiles.setState({ profiles: every, groups: [] });
    connectAll();
    const profileId = `p-${engine}`;
    const obj: any = { schema: "sales", name: "Orders", kind: "table", objectId: 3 };
    const q = hold("meta.script", { sql: "-- create" });
    const before = tabCount();
    const first = A.scriptObject(profileId, "db", obj, "create");
    const second = A.scriptObject(profileId, "db", obj, "create");
    await tick();
    expect(entries()).toHaveLength(1);
    expect(entries()[0]).toMatchObject({ short: "Scripting…", sources: [busySource.object(profileId, "db", { ...obj, id: obj.objectId })] });
    expect(entries()[0].label).toMatch(/^Scripting CREATE .*Orders…$/);
    q.release();
    await Promise.all([first, second]);
    expect(q.count("meta.script")).toBe(1);
    expect(tabCount()).toBe(before + 1);
    expect(entries()).toEqual([]);
  });

  it.each(ENGINE_LIST)("%s: Modify says it is opening and opens one tab for a double-click", async (engine) => {
    useProfiles.setState({ profiles: every, groups: [] });
    connectAll();
    const obj: any = { schema: "app", name: "p", kind: "proc", objectId: 9 };
    const q = hold("meta.definition", { sql: "create proc p", definitionHash: "h" });
    const before = tabCount();
    const a = A.openDefinition(`p-${engine}`, "db", obj, true);
    const b = A.openDefinition(`p-${engine}`, "db", obj, true);
    await tick();
    expect(entries()[0]).toMatchObject({ short: "Opening…" });
    q.release();
    await Promise.all([a, b]);
    expect(q.count("meta.definition")).toBe(1);
    expect(tabCount()).toBe(before + 1);
    expect(entries()).toEqual([]);
  });

  it.each(ENGINE_LIST)("%s: Script as on a server that never answers ends on Cancel: no tab, no toast, and the server is told to stop", async (engine) => {
    useProfiles.setState({ profiles: every, groups: [] });
    connectAll();
    const profileId = `p-${engine}`;
    const obj: any = { schema: "sales", name: "Orders", kind: "table", objectId: 3 };
    const q = hold("meta.script", { sql: "-- late" }); // never released before the cancel
    const before = tabCount();
    const run = A.scriptObject(profileId, "db", obj, "create");
    await tick();
    expect(entries()[0]).toMatchObject({ short: "Scripting…", cancellable: true });
    expect(cancelBusy(entries()[0].id)).toBe(true);
    await run;
    const sent = q.calls.find((c) => c[0] === "meta.script")![1] as { cancelId: string };
    expect(q.calls).toContainEqual(["meta.cancel", { cancelId: sent.cancelId }]);
    expect(entries()).toEqual([]);
    expect(toasts()).toEqual([]);
    // The sidecar's late answer opens nothing.
    q.release();
    await tick();
    expect(tabCount()).toBe(before);
  });

  it.each(ENGINE_LIST)("%s: Modify that never answers ends on Cancel with nothing opened", async (engine) => {
    useProfiles.setState({ profiles: every, groups: [] });
    connectAll();
    const q = hold("meta.definition", { sql: "create proc p", definitionHash: "h" });
    const before = tabCount();
    const run = A.openDefinition(`p-${engine}`, "db", { schema: "app", name: "p", kind: "proc", objectId: 9 }, true);
    await tick();
    expect(cancelBusy(entries()[0].id)).toBe(true);
    await run;
    expect(q.count("meta.cancel")).toBe(1);
    q.release();
    await tick();
    expect(tabCount()).toBe(before);
    expect(toasts()).toEqual([]);
  });

  it("Cancel on a tab's \"Connecting…\" ends the run quietly, and a session that opens afterwards is closed", async () => {
    useConnections.setState({ servers: { pg1: { profileId: "pg1", sessionId: "ex", status: "connected", databases: [] } }, order: ["pg1"] });
    const q = hold("session.open", { sessionId: "late", database: "postgres" });
    const id = A.newQueryTab({ profileId: "pg1", text: "select 1" });
    const run = A.runQuery(id);
    await tick();
    const connecting = entries().find((e) => e.short === "Connecting…")!;
    expect(connecting.cancellable).toBe(true);
    cancelBusy(connecting.id);
    expect(await run).toBeUndefined();
    expect(toasts()).toEqual([]);
    expect(tabOf(id).sessionError).toBeUndefined();
    q.release();
    await vi.waitFor(() => expect(q.calls).toContainEqual(["session.close", { sessionId: "late", force: true }]));
    expect(tabOf(id).sessionId).toBeUndefined();
    expect(q.count("query.execute")).toBe(0);
  });

  it("a cancelled \"Connecting…\" rejects ensureSession with a ReconnectDeclined, which callers such as Start Debug keep quiet", async () => {
    useConnections.setState({ servers: { pg1: { profileId: "pg1", sessionId: "ex", status: "connected", databases: [] } }, order: ["pg1"] });
    const q = hold("session.open", { sessionId: "late", database: "postgres" });
    const id = A.newQueryTab({ profileId: "pg1" });
    const p = A.ensureSession(id);
    p.catch(() => {});
    await tick();
    cancelBusy(entries().find((e) => e.short === "Connecting…")!.id);
    const err = await p.then(() => null, (e: unknown) => e);
    expect(err).toBeInstanceOf(A.ConnectCancelled);
    expect(err).toBeInstanceOf(A.ReconnectDeclined);
    q.release();
    await vi.waitFor(() => expect(q.calls).toContainEqual(["session.close", { sessionId: "late", force: true }]));
  });

  it("closing a tab whose session is still opening takes its status item off at once (regression: kept counting)", async () => {
    useConnections.setState({ servers: { pg1: { profileId: "pg1", sessionId: "ex", status: "connected", databases: [] } }, order: ["pg1"] });
    const q = hold("session.open", { sessionId: "late", database: "postgres" });
    const id = A.newQueryTab({ profileId: "pg1", text: "select 1" });
    const run = A.runQuery(id);
    await tick();
    expect(entries().some((e) => e.sources.includes(busySource.tab(id)))).toBe(true);
    expect(await A.closeTab(id)).toBe(true);
    expect(entries()).toEqual([]);
    expect(await run).toBeUndefined();
    q.release();
    await vi.waitFor(() => expect(q.calls).toContainEqual(["session.close", { sessionId: "late", force: true }]));
    expect(toasts()).toEqual([]);
  });

  it("closing a tab while its session opens ends ensureSession as abandoned, the quiet end every caller (the debugger too) knows", async () => {
    useConnections.setState({ servers: { pg1: { profileId: "pg1", sessionId: "ex", status: "connected", databases: [] } }, order: ["pg1"] });
    hold("session.open", { sessionId: "late", database: "postgres" });
    const id = A.newQueryTab({ profileId: "pg1" });
    const open = A.ensureSession(id);
    await tick();
    expect(await A.closeTab(id)).toBe(true);
    await expect(open).rejects.toMatchObject({ name: "SessionAbandoned" });
  });

  it("Modify's later step stops with it: a definition read started for an action that was cancelled opens nothing", async () => {
    useConnections.setState({ servers: { ms1: { profileId: "ms1", sessionId: "ex", status: "connected", databases: [] } }, order: ["ms1"] });
    const q = hold("meta.definition", { sql: "create function f", definitionHash: "h" });
    const outer = new AbortController();
    const before = tabCount();
    const run = A.openDefinition("ms1", "db", { schema: "dbo", name: "f", kind: "func", objectId: 4 }, true, outer.signal);
    await tick();
    outer.abort();
    await run;
    expect(q.count("meta.cancel")).toBe(1);
    q.release();
    await tick();
    expect(tabCount()).toBe(before);
    expect(entries()).toEqual([]);
    expect(toasts()).toEqual([]);
  });

  it("a failed script clears the indicator and says why; nothing opens", async () => {
    useConnections.setState({ servers: { ms1: { profileId: "ms1", sessionId: "ex", status: "connected", databases: [] } }, order: ["ms1"] });
    h.rpc.mockRejectedValue(new Error("permission denied"));
    const before = tabCount();
    await A.scriptObject("ms1", "db", { schema: "dbo", name: "t", kind: "table", objectId: 1 }, "drop");
    expect(toasts()).toContain("permission denied");
    expect(tabCount()).toBe(before);
    expect(entries()).toEqual([]);
  });

  it.each([["ms1"], ["pg1"]])("%s: a tab's first session says Connecting… on the tab and Run, and two callers share one open", async (pid) => {
    // The Explorer is connected: the only session.open is the tab's own.
    useConnections.setState({ servers: { [pid]: { profileId: pid, sessionId: "ex", status: "connected", databases: [] } }, order: [pid] });
    const q = hold("session.open", { sessionId: "s1", database: "db" });
    const id = A.newQueryTab({ profileId: pid });
    const a = A.ensureSession(id);
    const b = A.ensureSession(id);
    await tick();
    expect(entries()).toHaveLength(1);
    expect(entries()[0]).toMatchObject({ short: "Connecting…", sources: [busySource.tab(id), busySource.session(id)] });
    q.release();
    expect(await a).toBe("s1");
    expect(await b).toBe("s1");
    expect(q.count("session.open")).toBe(1);
    expect(entries()).toEqual([]);
  });

  it("a double F5 on a fresh tab runs the query once", async () => {
    useConnections.setState({ servers: { ms1: { profileId: "ms1", sessionId: "ex", status: "connected", databases: [] } }, order: ["ms1"] });
    const q = hold("session.open", { sessionId: "s1", database: "db" });
    const id = A.newQueryTab({ profileId: "ms1" });
    const first = A.runQuery(id);
    const second = A.runQuery(id);
    await tick();
    q.release();
    await Promise.all([first, second]);
    expect(q.count("session.open")).toBe(1);
    expect(q.count("query.execute")).toBe(1);
  });

  it("a tab closed while its session opened: that session is closed, not left behind", async () => {
    const q = hold("session.open", { sessionId: "orphan", database: "db" });
    const id = A.newQueryTab({ profileId: "pg1" });
    const p = A.ensureSession(id);
    await tick();
    useTabs.setState((s) => ({ tabs: Object.fromEntries(Object.entries(s.tabs).filter(([k]) => k !== id)), order: s.order.filter((x) => x !== id) }));
    q.release();
    await expect(p).rejects.toThrow("tab closed");
    expect(q.calls).toContainEqual(["session.close", { sessionId: "orphan", force: true }]);
    expect(entries()).toEqual([]);
  });

  it("Commit clicked twice sends one COMMIT, and the Tx buttons can tell it is committing", async () => {
    const q = hold("tx.commit", { txState: "none" });
    const id = A.newQueryTab({ profileId: "pg1" });
    useTabs.getState().update(id, { sessionId: "s1", txState: "open" });
    const a = A.txAction(id, "commit");
    const b = A.txAction(id, "commit");
    await tick();
    expect(entries().find((e) => e.key === txBusyKey(id))?.label).toBe(TX_BUSY.commit);
    q.release();
    await Promise.all([a, b]);
    expect(q.count("tx.commit")).toBe(1);
    expect(entries()).toEqual([]);
  });

  it("changing a tab's database shows on the tab and on the database's row until the server answers", async () => {
    const q = hold("session.changeDatabase", { database: "sales" });
    const id = A.newQueryTab({ profileId: "ms1", database: "master" });
    useTabs.getState().update(id, { sessionId: "s1" });
    const p = A.changeDatabase(id, "sales");
    await tick();
    expect(entries()[0]).toMatchObject({ label: "Switching to sales…", sources: [busySource.tab(id), busySource.database("ms1", "sales")] });
    q.release();
    await p;
    expect(tabOf(id).database).toBe("sales");
    expect(entries()).toEqual([]);
  });

  it("a database or connection switch while a run is being sent is refused: the run never lands on the new database", async () => {
    useConnections.setState({ servers: { ms1: { profileId: "ms1", sessionId: "ex", status: "connected", databases: [] } }, order: ["ms1"] });
    const q = hold("query.execute", { executionId: "e1" });
    const id = A.newQueryTab({ profileId: "ms1", database: "master" });
    useTabs.getState().update(id, { sessionId: "s1" });
    const run = A.runQuery(id);
    await vi.waitFor(() => expect(q.count("query.execute")).toBe(1));
    // The execute's answer is held: the run is still being sent, so the tab is not busy yet.
    expect(tabOf(id).busy).toBe(false);
    await A.changeDatabase(id, "sales");
    await A.changeConnection(id, "pg1");
    expect(q.count("session.changeDatabase")).toBe(0);
    expect(q.count("session.close")).toBe(0);
    expect(tabOf(id)).toMatchObject({ profileId: "ms1", database: "master", sessionId: "s1" });
    expect(useUi.getState().toasts.find((t) => /still starting/.test(t.text))?.count).toBe(2); // one toast, said twice
    q.release();
    expect(await run).toBe("e1");
  });

  it("a notebook cell being sent refuses the switch too (cells go through executeOnTab, not runQuery)", async () => {
    useConnections.setState({ servers: { ms1: { profileId: "ms1", sessionId: "ex", status: "connected", databases: [] } }, order: ["ms1"] });
    const q = hold("query.execute", { executionId: "e1" });
    useTabs.getState().add({ id: "nb", title: "a.sqlbook", notebook: true, profileId: "ms1", database: "master", sessionId: "s1" });
    const cells = [A.executeOnTab("nb", "DELETE FROM a", 1), A.executeOnTab("nb", "DELETE FROM b", 1)];
    await vi.waitFor(() => expect(q.count("query.execute")).toBe(2));
    await A.changeDatabase("nb", "sales");
    await A.changeConnection("nb", "pg1");
    expect(q.count("session.changeDatabase")).toBe(0);
    expect(tabOf("nb")).toMatchObject({ profileId: "ms1", database: "master", sessionId: "s1" });
    q.release();
    await Promise.all(cells);
    // Both answered: switching works again.
    await A.changeDatabase("nb", "sales");
    expect(q.count("session.changeDatabase")).toBe(1);
  });

  it("a switch queued behind another is not sent once a run started meanwhile", async () => {
    let answerSwitch!: () => void;
    let answerRun!: () => void;
    const calls: string[] = [];
    h.rpc.mockImplementation(async (m: string, p: any) => {
      calls.push(m === "session.changeDatabase" ? `${m}:${p.database}` : m);
      if (m === "session.changeDatabase") return new Promise((r) => (answerSwitch = () => r({ database: p.database })));
      if (m === "query.execute") return new Promise((r) => (answerRun = () => r({ executionId: "e1" })));
      return undefined;
    });
    const id = A.newQueryTab({ profileId: "pg1", database: "postgres" });
    useTabs.getState().update(id, { sessionId: "s1" });
    const first = A.changeDatabase(id, "a");
    await vi.waitFor(() => expect(calls).toContain("session.changeDatabase:a"));
    // B waits behind A; a run starts meanwhile and is sent.
    const second = A.changeDatabase(id, "b");
    const run = A.runQuery(id);
    await vi.waitFor(() => expect(calls).toContain("query.execute"));
    // A answers while the run's execute is still out: B's turn comes, and it is not sent.
    answerSwitch();
    await first;
    await second;
    expect(calls.filter((c) => c.startsWith("session.changeDatabase"))).toEqual(["session.changeDatabase:a"]);
    expect(toasts().join()).toMatch(/Not switched to b: a query started in the tab meanwhile/);
    answerRun();
    await run;
  });

  it("Compare with server: a failure is said, not lost (regression: no error handling)", async () => {
    useConnections.setState({ servers: {}, order: [], disconnected: { ms1: true } });
    const id = A.newQueryTab({
      profileId: "ms1", database: "db", text: "alter proc p",
      boundObject: { profileId: "ms1", database: "db", objectId: 7, schema: "dbo", name: "p", kind: "proc", definitionHash: "h1" },
    });
    await expect(A.compareWithServer(id)).resolves.toBeUndefined();
    expect(toasts().join()).toMatch(/Disconnected from this server/);
    expect(dialogOf("diff")).toBeUndefined();
    expect(entries()).toEqual([]);
  });

  it("Apply procedure: a connect that fails is said (regression: it was an unhandled rejection), and nothing runs", async () => {
    useConnections.setState({ servers: {}, order: [], disconnected: { ms1: true } });
    const id = A.newQueryTab({
      profileId: "ms1", database: "db", text: "alter proc p",
      boundObject: { profileId: "ms1", database: "db", objectId: 7, schema: "dbo", name: "p", kind: "proc", definitionHash: "h1" },
    });
    await expect(A.applyProcedure(id)).resolves.toBeUndefined();
    expect(toasts().join()).toMatch(/Disconnected from this server/);
    expect(h.rpc.mock.calls.some((c) => c[0] === "query.execute")).toBe(false);
  });

  it("PostgreSQL overloads are separate actions: Script as on f(int) and f(text) opens both (regression: joined by name)", async () => {
    useConnections.setState({ servers: { pg1: { profileId: "pg1", sessionId: "ex", status: "connected", databases: [] } }, order: ["pg1"] });
    const q = hold("meta.script", { sql: "-- f" });
    const before = tabCount();
    const a = A.scriptObject("pg1", "db", { schema: "public", name: "f", kind: "func", objectId: 1 }, "create");
    const b = A.scriptObject("pg1", "db", { schema: "public", name: "f", kind: "func", objectId: 2 }, "create");
    await tick();
    expect(entries()).toHaveLength(2);
    q.release();
    await Promise.all([a, b]);
    expect(q.count("meta.script")).toBe(2);
    expect(tabCount()).toBe(before + 2);
  });

  it("switching to A, then to B before A answers, ends on B (regression: B joined A and was dropped)", async () => {
    const q = hold("session.changeDatabase", (p: any) => ({ database: p.database }));
    const id = A.newQueryTab({ profileId: "pg1", database: "postgres" });
    useTabs.getState().update(id, { sessionId: "s1" });
    const a = A.changeDatabase(id, "a");
    const b = A.changeDatabase(id, "b");
    await tick();
    q.release();
    await Promise.all([a, b]);
    // B was chosen before A was sent: only the last choice goes to the server.
    expect(q.calls.filter((c) => c[0] === "session.changeDatabase").map((c) => (c[1] as any).database)).toEqual(["b"]);
    expect(tabOf(id).database).toBe("b");
  });

  /** Each session.changeDatabase waits until the test answers it; answered newest first, as a server may. */
  function switchesAnsweredNewestFirst() {
    const pending: (() => void)[] = [];
    const sent: string[] = [];
    h.rpc.mockImplementation(async (m: string, p: any) => {
      if (m !== "session.changeDatabase") return undefined;
      sent.push(p.database);
      return new Promise((resolve) => pending.push(() => resolve({ database: p.database })));
    });
    const answerAll = async () => {
      for (let i = 0; i < 10; i++) {
        await tick();
        while (pending.length) pending.pop()!();
      }
    };
    return { sent, answerAll };
  }

  it("two quick switches whose answers come back out of order still end on the last one (regression: ended on the first)", async () => {
    const s = switchesAnsweredNewestFirst();
    const id = A.newQueryTab({ profileId: "pg1", database: "postgres" });
    useTabs.getState().update(id, { sessionId: "s1" });
    const a = A.changeDatabase(id, "a");
    await tick();
    const b = A.changeDatabase(id, "b");
    await tick();
    expect(s.sent).toEqual(["a"]); // B waits for A's answer: the server applies them in order
    await s.answerAll();
    await Promise.all([a, b]);
    expect(s.sent).toEqual(["a", "b"]);
    expect(tabOf(id).database).toBe("b");
  });

  it("switching back to the original database before the first switch answers ends on the original (regression: ignored)", async () => {
    const s = switchesAnsweredNewestFirst();
    const id = A.newQueryTab({ profileId: "pg1", database: "postgres" });
    useTabs.getState().update(id, { sessionId: "s1" });
    const away = A.changeDatabase(id, "a");
    await tick();
    const back = A.changeDatabase(id, "postgres");
    await s.answerAll();
    await Promise.all([away, back]);
    expect(s.sent).toEqual(["a", "postgres"]);
    expect(tabOf(id).database).toBe("postgres");
    // Choosing the same database again while it is the last choice sends nothing more.
    await A.changeDatabase(id, "postgres");
    expect(s.sent).toEqual(["a", "postgres"]);
  });

  it("a database chosen after Change connection is applied even while a switch on the old server is pending", async () => {
    useProfiles.setState({ profiles: [...useProfiles.getState().profiles, { id: "pg2", name: "Other PG", engine: "pg", environment: "dev", databaseDefault: "postgres" } as never] });
    const s = switchesAnsweredNewestFirst();
    const id = A.newQueryTab({ profileId: "pg1", database: "postgres" });
    useTabs.getState().update(id, { sessionId: "s1" });
    const away = A.changeDatabase(id, "sales");
    await tick();
    await A.changeConnection(id, "pg2", "postgres");
    // On the new server the same name and another one both count as new choices (no session yet: taken at once).
    await A.changeDatabase(id, "sales");
    expect(tabOf(id)).toMatchObject({ profileId: "pg2", database: "sales" });
    await A.changeDatabase(id, "hr");
    expect(tabOf(id).database).toBe("hr");
    // The old server's late answer changes nothing on the tab.
    await s.answerAll();
    await away;
    expect(tabOf(id)).toMatchObject({ profileId: "pg2", database: "hr" });
  });

  it("Change connection to the same server drops the switches still queued: none is sent on the new session, and a choice after it counts", async () => {
    const s = switchesAnsweredNewestFirst();
    const id = A.newQueryTab({ profileId: "pg1", database: "db1" });
    useTabs.getState().update(id, { sessionId: "s1" });
    const first = A.changeDatabase(id, "db2");
    await tick();
    const queued = A.changeDatabase(id, "db4");
    await A.changeConnection(id, "pg1", "db3");
    useTabs.getState().update(id, { sessionId: "s2" });
    // The same name as the pending switch is a new choice on the new session.
    const again = A.changeDatabase(id, "db2");
    await s.answerAll();
    await Promise.all([first, queued, again]);
    expect(s.sent).toEqual(["db2", "db2"]); // db4 was never sent
    expect(tabOf(id)).toMatchObject({ sessionId: "s2", database: "db2" });
    expect(h.rpc.mock.calls.filter((c) => c[0] === "session.changeDatabase").map((c) => (c[1] as any).sessionId)).toEqual(["s1", "s2"]);
  });

  it("a switch that fails leaves the tab where it was, and a queued switch back to it sends nothing", async () => {
    const pending: ((ok: boolean) => void)[] = [];
    const sent: string[] = [];
    h.rpc.mockImplementation(async (m: string, p: any) => {
      if (m !== "session.changeDatabase") return undefined;
      sent.push(p.database);
      return new Promise((resolve, reject) => pending.push((ok) => (ok ? resolve({ database: p.database }) : reject(new Error("no such database")))));
    });
    const id = A.newQueryTab({ profileId: "pg1", database: "postgres" });
    useTabs.getState().update(id, { sessionId: "s1" });
    const away = A.changeDatabase(id, "gone");
    await tick();
    const back = A.changeDatabase(id, "postgres");
    pending.shift()!(false);
    await Promise.all([away, back]);
    expect(sent).toEqual(["gone"]);
    expect(tabOf(id).database).toBe("postgres");
    expect(toasts().join()).toMatch(/Could not switch to gone/);
  });

  it("a tab moved to another server while its session opened: that session is closed and the next run opens its own", async () => {
    useConnections.setState({ servers: { ms1: { profileId: "ms1", sessionId: "ex", status: "connected", databases: [] }, pg1: { profileId: "pg1", sessionId: "ex2", status: "connected", databases: [] } }, order: ["ms1", "pg1"] });
    const q = hold("session.open", (p: any) => ({ sessionId: `s-${p.profileId}`, database: p.database }));
    const id = A.newQueryTab({ profileId: "ms1" });
    const first = A.ensureSession(id);
    await tick();
    useTabs.getState().update(id, { profileId: "pg1", database: "postgres" });
    const second = A.ensureSession(id);
    q.release();
    await expect(first).rejects.toBeInstanceOf(A.SessionAbandoned);
    expect(await second).toBe("s-pg1");
    expect(q.calls).toContainEqual(["session.close", { sessionId: "s-ms1", force: true }]);
    expect(tabOf(id).sessionId).toBe("s-pg1");
    // What the first open was for did not run: said once, as information (regression: dropped with no word).
    expect(toasts()).toHaveLength(1);
    expect(toasts()[0]).toMatch(/Nothing ran in ".*": it moved to another server or database while connecting/);
  });

  it("a run whose tab closed while connecting ends quietly (no 'tab closed' toast)", async () => {
    useConnections.setState({ servers: { pg1: { profileId: "pg1", sessionId: "ex", status: "connected", databases: [] } }, order: ["pg1"] });
    const q = hold("session.open", { sessionId: "s1", database: "postgres" });
    const id = A.newQueryTab({ profileId: "pg1" });
    const run = A.runQuery(id);
    await tick();
    useTabs.setState((s) => ({ tabs: Object.fromEntries(Object.entries(s.tabs).filter(([k]) => k !== id)), order: s.order.filter((x) => x !== id) }));
    q.release();
    expect(await run).toBeUndefined();
    expect(toasts()).toEqual([]);
    expect(q.count("query.execute")).toBe(0);
  });

  it("Commit while Rollback is still pending is refused with the reason, never silently dropped", async () => {
    const q = hold("tx.rollback", { txState: "none" });
    const id = A.newQueryTab({ profileId: "pg1" });
    useTabs.getState().update(id, { sessionId: "s1", txState: "open" });
    const rb = A.txAction(id, "rollback");
    await tick();
    const commit = await A.txAction(id, "commit");
    expect(commit).toMatch(/rolling back has not finished/);
    expect(toasts().join()).toMatch(/rolling back has not finished/);
    q.release();
    await rb;
    expect(q.count("tx.commit")).toBe(0);
    // Once it ended, Commit is sent as usual.
    h.rpc.mockResolvedValue({ txState: "none" });
    await A.txAction(id, "commit");
    expect(h.rpc).toHaveBeenCalledWith("tx.commit", { sessionId: "s1" });
  });

  it("a second Run while the first is still starting is refused with the reason (regression: dropped silently)", async () => {
    useConnections.setState({ servers: { ms1: { profileId: "ms1", sessionId: "ex", status: "connected", databases: [] } }, order: ["ms1"] });
    const q = hold("session.open", { sessionId: "s1", database: "master" });
    const id = A.newQueryTab({ profileId: "ms1" });
    const first = A.runQuery(id);
    await tick();
    expect(await A.runQuery(id)).toBeUndefined();
    expect(toasts().join()).toMatch(/still starting/);
    q.release();
    await first;
    expect(q.count("query.execute")).toBe(1);
  });

  it("closing a tab while its COMMIT is pending waits for it, then asks with the state it left (regression: offered Rollback)", async () => {
    const q = hold("tx.commit", { txState: "none" });
    const id = A.newQueryTab({ profileId: "pg1" });
    useTabs.getState().update(id, { sessionId: "s1", txState: "open" });
    const commit = A.txAction(id, "commit");
    await tick();
    const settle = A.settleTab(id);
    await tick();
    expect(dialogOf("txClose")).toBeUndefined();
    q.release();
    await commit;
    expect(await settle).toBe(true);
    // The COMMIT ended the transaction: nothing left to ask, and no ROLLBACK was sent.
    expect(dialogOf("txClose")).toBeUndefined();
    expect(q.count("tx.rollback")).toBe(0);
  });

  it("closing a tab whose COMMIT never answers keeps the tab, with the reason, after the wait", async () => {
    vi.useFakeTimers();
    try {
      hold("tx.commit", { txState: "none" });
      const id = A.newQueryTab({ profileId: "pg1" });
      useTabs.getState().update(id, { sessionId: "s1", txState: "open" });
      void A.txAction(id, "commit");
      await vi.advanceTimersByTimeAsync(0);
      const settle = A.settleTab(id);
      await vi.advanceTimersByTimeAsync(A.CLOSE_CANCEL_WAIT_MS + 10);
      expect(await settle).toBe(false);
      expect(toasts().join()).toMatch(/COMMIT in .* has not answered yet/);
    } finally {
      vi.useRealTimers();
    }
  });

  it("quitting while a COMMIT never answers asks once more instead of dead-ending (W1)", async () => {
    vi.useFakeTimers();
    try {
      hold("tx.commit", { txState: "none" });
      const id = A.newQueryTab({ profileId: "pg1" });
      useTabs.getState().update(id, { sessionId: "s1", txState: "open" });
      void A.txAction(id, "commit");
      await vi.advanceTimersByTimeAsync(0);
      const settle = A.settleTab(id, { quit: true });
      await vi.advanceTimersByTimeAsync(A.CLOSE_CANCEL_WAIT_MS + 10);
      const d = dialogOf("confirm");
      expect(d).toMatchObject({ title: "Quit anyway?" });
      expect(d.body).toMatch(/server decides whether the transaction was committed/);
      d.resolve(true);
      expect(await settle).toBe(true);
    } finally {
      vi.useRealTimers();
    }
  });

  it("quitting while a ROLLBACK never answers says the server rolls back (nothing can have committed)", async () => {
    vi.useFakeTimers();
    try {
      hold("tx.rollback", { txState: "none" });
      const id = A.newQueryTab({ profileId: "pg1" });
      useTabs.getState().update(id, { sessionId: "s1", txState: "open" });
      void A.txAction(id, "rollback");
      await vi.advanceTimersByTimeAsync(0);
      const settle = A.settleTab(id, { quit: true });
      await vi.advanceTimersByTimeAsync(A.CLOSE_CANCEL_WAIT_MS + 10);
      const d = dialogOf("confirm");
      expect(d.body).toMatch(/server rolls back the transaction/);
      expect(d.body).not.toMatch(/committed/);
      d.resolve(false);
      expect(await settle).toBe(false);
    } finally {
      vi.useRealTimers();
    }
  });

  it("closing a tab while a BEGIN on its open session is pending waits, then asks Commit / Roll back", async () => {
    const q = hold("tx.begin", { txState: "open", txStartedAt: 1, spid: 9 });
    const id = A.newQueryTab({ profileId: "pg1" });
    useTabs.getState().update(id, { sessionId: "s1" });
    void A.txAction(id, "begin");
    await tick();
    const settle = A.settleTab(id);
    await tick();
    expect(dialogOf("txClose")).toBeUndefined();
    q.release();
    await vi.waitFor(() => expect(dialogOf("txClose")).toBeTruthy());
    dialogOf("txClose").resolve("cancel");
    expect(await settle).toBe(false);
  });

  it("a run started while closing waits on a COMMIT is asked about, never closed under it", async () => {
    const q = hold("tx.commit", { txState: "none" });
    const id = A.newQueryTab({ profileId: "pg1" });
    useTabs.getState().update(id, { sessionId: "s1", txState: "open" });
    const commit = A.txAction(id, "commit");
    await tick();
    const settle = A.settleTab(id);
    await tick();
    useTabs.getState().update(id, { busy: true });
    q.release();
    await commit;
    await vi.waitFor(() => expect(dialogOf("busyClose")).toBeTruthy());
    dialogOf("busyClose").resolve(false);
    expect(await settle).toBe(false);
  });

  it("closing a tab whose BEGIN is still connecting does not wait for it", async () => {
    // Fake timers: a regression (waiting the 10 s close limit for the BEGIN) fails on the assertion below, not as a test timeout.
    vi.useFakeTimers();
    try {
      hold("session.open", { sessionId: "s1", database: "postgres" });
      useConnections.setState({ servers: { pg1: { profileId: "pg1", sessionId: "ex", status: "connected", databases: [] } }, order: ["pg1"] });
      const id = A.newQueryTab({ profileId: "pg1" });
      void A.txAction(id, "begin");
      await vi.advanceTimersByTimeAsync(0);
      let settled: boolean | undefined;
      void A.settleTab(id).then((v) => (settled = v));
      await vi.advanceTimersByTimeAsync(1); // far below CLOSE_CANCEL_WAIT_MS
      expect(settled).toBe(true);
      expect(toasts()).toEqual([]);
    } finally {
      vi.useRealTimers();
    }
  });

  it("Disconnect while a tab's session opens: that session is closed and the server stays disconnected (regression: silent reconnect)", async () => {
    useConnections.setState({ servers: { pg1: { profileId: "pg1", sessionId: "ex", status: "connected", databases: [] } }, order: ["pg1"], disconnected: {} });
    const q = hold("session.open", { sessionId: "late", database: "postgres" });
    const id = A.newQueryTab({ profileId: "pg1" });
    const run = A.runQuery(id);
    await tick();
    // The user disconnects the server while the tab is still connecting.
    useConnections.setState({ servers: {}, order: [], disconnected: { pg1: true } });
    q.release();
    expect(await run).toBeUndefined();
    expect(q.calls).toContainEqual(["session.close", { sessionId: "late", force: true }]);
    expect(q.count("query.execute")).toBe(0);
    expect(tabOf(id).sessionId).toBeUndefined();
    expect(useConnections.getState().disconnected.pg1).toBe(true);
    expect(toasts()).toEqual([]);
  });

  it("Compare with server pressed twice opens one diff (regression: two dialogs)", async () => {
    useConnections.setState({ servers: { ms1: { profileId: "ms1", sessionId: "ex", status: "connected", databases: [] } }, order: ["ms1"] });
    const q = hold("meta.definition", { sql: "create proc p", definitionHash: "h" });
    const id = A.newQueryTab({
      profileId: "ms1", database: "db", text: "alter proc p",
      boundObject: { profileId: "ms1", database: "db", objectId: 7, schema: "dbo", name: "p", kind: "proc", definitionHash: "h1" },
    });
    void A.compareWithServer(id);
    void A.compareWithServer(id);
    await tick();
    q.release();
    await vi.waitFor(() => expect(dialogOf("diff")).toBeTruthy());
    expect(useUi.getState().dialogs.filter((d) => d.kind === "diff")).toHaveLength(1);
    expect(q.count("meta.definition")).toBe(1);
  });

  it("a BEGIN that lands while the staged-edits prompt is open is asked about (regression: closed over an open transaction)", async () => {
    useConnections.setState({ servers: { pg1: { profileId: "pg1", sessionId: "ex", status: "connected", databases: [] } }, order: ["pg1"] });
    let openSession!: () => void;
    const gate = new Promise<void>((r) => (openSession = r));
    h.rpc.mockImplementation(async (m: string) => {
      if (m === "session.open") {
        await gate;
        return { sessionId: "s1", database: "postgres" };
      }
      if (m === "tx.begin") return { txState: "open", txStartedAt: 1, spid: 9 };
      return undefined;
    });
    let answerEdits!: (ok: boolean) => void;
    h.resolvePending.mockImplementationOnce(() => new Promise<boolean>((r) => (answerEdits = r)));
    const id = A.newQueryTab({ profileId: "pg1" });
    const begin = A.txAction(id, "begin");
    await tick();
    const settle = A.settleTab(id);
    await tick();
    // The prompt is open; meanwhile the session opens and BEGIN lands.
    openSession();
    await begin;
    expect(tabOf(id).txState).toBe("open");
    answerEdits(true);
    await vi.waitFor(() => expect(dialogOf("txClose")).toBeTruthy());
    dialogOf("txClose").resolve("cancel");
    expect(await settle).toBe(false);
  });

  it("Explain pressed while the tab's run is still starting is refused with the reason (one start per tab)", async () => {
    useConnections.setState({ servers: { ms1: { profileId: "ms1", sessionId: "ex", status: "connected", databases: [] } }, order: ["ms1"] });
    const q = hold("session.open", { sessionId: "s1", database: "master" });
    const id = A.newQueryTab({ profileId: "ms1" });
    const run = A.runQuery(id);
    await tick();
    await A.showPlan(id, "estimated");
    expect(toasts().join()).toMatch(/still starting/);
    q.release();
    await run;
    expect(q.count("plan.get")).toBe(0);
  });

  it("Apply pressed twice while the server definition is read runs one ALTER", async () => {
    useConnections.setState({ servers: { ms1: { profileId: "ms1", sessionId: "ex", status: "connected", databases: [] } }, order: ["ms1"] });
    const q = hold("meta.definition", { sql: "x", definitionHash: "h1", objectId: 7 });
    const id = A.newQueryTab({
      profileId: "ms1", database: "db", text: "alter proc p",
      boundObject: { profileId: "ms1", database: "db", objectId: 7, schema: "dbo", name: "p", kind: "proc", definitionHash: "h1" },
    });
    useTabs.getState().update(id, { sessionId: "s1" });
    const a = A.applyProcedure(id);
    const b = A.applyProcedure(id);
    await tick();
    expect(entries().find((e) => e.key === applyBusyKey(id))).toBeTruthy();
    q.release();
    await Promise.all([a, b]);
    expect(q.count("query.execute")).toBe(1);
    expect(toasts().join()).toMatch(/Apply is still running/);
  });
});

/**
 * S0 of the two-row top bar plan (ARCHITECTURE §7): after Ctrl+/ the selection stays, so
 * F5 used to send text that is nothing but comments. The run path reads the engine's own lexer tokens (never a regex).
 */
describe("a text that is only comments runs nothing", () => {
  const every: any[] = ENGINE_LIST.map((e) => ({ id: `c-${e}`, name: `On ${e}`, engine: e, environment: "dev", auth: "windows", databaseDefault: "db" }));
  const selectionToast = "The selection is only comments. Press Esc, then F5 to run the script.";
  function onEngine(engine: string) {
    useProfiles.setState({ profiles: [...every], groups: [] });
    h.rpc.mockResolvedValue({ executionId: "e1" });
    const id = A.newQueryTab({ profileId: `c-${engine}`, text: "select 1" });
    useTabs.getState().update(id, { sessionId: "s1" });
    return id;
  }
  const executed = () => h.rpc.mock.calls.filter((c) => c[0] === "query.execute" || c[0] === "plan.get");
  /** Comments on every engine; the lines a user switched off with Ctrl+/ look like this. */
  const common = ["-- select 1\n-- select 2", "/* select 1;\n   select 2; */", "  -- a\n\n  /* b */  \n", "-- select 1;\n;", "/* unterminated select 1"];
  /** Comment syntax that only some engines read as a comment, and hint comments that run as code. */
  const commentsOn: Record<string, string[]> = {
    mssql: ["-- x\nGO", "/* a /* nested */ still a comment */"],
    pg: ["/* a /* nested */ still a comment */"],
    cockroachDb: ["/*+ no hint syntax on CockroachDB */"],
    sqlite: ["/*+ no hint syntax on SQLite */"],
    mySql: ["# select 1", "-- select 1\n# select 2"],
    tiDb: ["# select 1"],
    oracle: ["/* a */ -- b"],
    duckDb: ["/* a /* nested */ still a comment */", "/*+ no hint syntax on DuckDB */"],
    clickHouse: ["# select 1", "#! select 1", "--select 1", "/* a /* nested */ still a comment */", "/*+ no hint syntax on ClickHouse */"],
    cassandra: ["// select 1", "-- select 1\n// select 2", "/*+ no hint syntax on Cassandra */"],
  };
  const codeOn: Record<string, string[]> = {
    mssql: ["# select 1", "/*+ x */ select 1"],
    pg: ["# select 1", "/*+ SeqScan(t) */"],
    cockroachDb: ["# select 1"],
    sqlite: ["# select 1", "/* a /* b */ c */"],
    mySql: ["--select 1", "/*+ BKA(t) */", "/*!50000 select 1 */", "/*M! select 1 */"],
    tiDb: ["--select 1", "/*+ HASH_JOIN(t) */", "/*T![clustered_index] select 1 */"],
    oracle: ["# select 1", "/*+ FULL(t) */", "--+ FULL(t)"],
    duckDb: ["# select 1"],
    clickHouse: ["select 1 # a note", "#select 1\nselect 2"],
    cassandra: ["# select 1", "select 1 // a note", "/* a /* b */ c */"],
  };

  it.each(ENGINE_LIST)("%s: a comments-only selection runs nothing and says why", async (engine) => {
    const id = onEngine(engine);
    for (const sql of [...common, ...commentsOn[engine]]) {
      useUi.setState({ toasts: [] });
      h.hideBars.mockClear();
      h.exec = { sql, lineOffset: 3, isSelection: true };
      expect(await A.runQuery(id), `${engine}: ${JSON.stringify(sql)}`).toBeUndefined();
      expect(toasts(), `${engine}: ${JSON.stringify(sql)}`).toEqual([selectionToast]);
      // The toast's "Press Esc" must clear the selection: the selection bar, which F5 never reached, is hidden first.
      expect(h.hideBars, `${engine}: ${JSON.stringify(sql)}`).toHaveBeenCalledTimes(1);
    }
    expect(executed()).toHaveLength(0);
    expect(h.resolvePending).not.toHaveBeenCalled();
    expect(tabOf(id).busy).toBeFalsy();
  });
  it.each(ENGINE_LIST)("%s: a selection holding one real statement still runs, and so do hint and executable comments", async (engine) => {
    const id = onEngine(engine);
    for (const sql of ["-- the total\nselect 1", "select 1 /* a */", ...codeOn[engine]]) {
      useUi.setState({ toasts: [] });
      h.resolvePending.mockClear();
      useTabs.getState().update(id, { busy: false });
      h.exec = { sql, lineOffset: 1, isSelection: true };
      await A.runQuery(id);
      expect(toasts(), `${engine}: ${JSON.stringify(sql)}`).not.toContain(selectionToast);
      expect(h.resolvePending, `${engine}: ${JSON.stringify(sql)} did not go on to run`).toHaveBeenCalled();
    }
  });
  it("the statement at the cursor and the whole script say which text was only comments", async () => {
    const id = onEngine("mssql");
    h.exec = { sql: "-- the whole script\n/* is notes */", lineOffset: 1, isSelection: false };
    h.hideBars.mockClear();
    expect(await A.runQuery(id)).toBeUndefined();
    expect(h.hideBars).not.toHaveBeenCalled(); // no selection: no bar to hide
    expect(toasts()).toEqual(["The script is only comments, so there is nothing to run."]);
    useUi.setState({ toasts: [] });
    h.editor = { getPosition: () => ({ lineNumber: 1, column: 1 }) };
    h.models.get(id).text = "-- note 1\nselect 2";
    await A.runQuery(id, { mode: "statement" }); // the mocked statement bounds are 0..8: "-- note "
    expect(toasts()).toEqual(["The statement at the cursor is only comments. Put the cursor in a statement to run it."]);
    expect(executed()).toHaveLength(0);
  });
  it("Run current statement on a comments-only selection points at the statement at the cursor", async () => {
    const id = onEngine("oracle");
    h.exec = { sql: "-- BEGIN\n-- NULL;\n-- END;\n/", lineOffset: 1, isSelection: true };
    expect(await A.runQuery(id, { mode: "statement" })).toBeUndefined();
    expect(toasts()).toEqual(["The selection is only comments. Press Esc to run the statement at the cursor instead."]);
    expect(executed()).toHaveLength(0);
  });
  it("the shortcut in the toast is the one Run has now", async () => {
    const id = onEngine("pg");
    useSettings.setState({ keybindings: { "query.run": "Ctrl+R, F5" } } as any);
    h.exec = { sql: "-- x", lineOffset: 1, isSelection: true };
    await A.runQuery(id);
    // As this system writes it: ⌘R on macOS, where the tests also run.
    expect(toasts()).toEqual([`The selection is only comments. Press Esc, then ${displayKeys("Ctrl+R")} to run the script.`]);
    useUi.setState({ toasts: [] });
    useSettings.setState({ keybindings: { "query.run": "," } } as any);
    await A.runQuery(id);
    expect(toasts()).toEqual(["The selection is only comments. Press Esc, then Run to run the script."]);
    useSettings.setState({ keybindings: {} } as any);
  });
  it("a blank text still runs nothing without a word", async () => {
    const id = onEngine("mySql");
    h.exec = { sql: " \n\t", lineOffset: 1, isSelection: true };
    expect(await A.runQuery(id)).toBeUndefined();
    expect(toasts()).toEqual([]);
    expect(executed()).toHaveLength(0);
  });
  it.each(["estimated", "actual"] as const)("Explain (%s) on a comments-only selection plans nothing and says why", async (mode) => {
    const id = onEngine("pg");
    h.exec = { sql: "-- select 1\n-- select 2", lineOffset: 1, isSelection: true };
    h.hideBars.mockClear();
    await A.showPlan(id, mode);
    expect(toasts()).toEqual(["The selection is only comments. Press Esc to plan the whole script."]);
    expect(h.hideBars).toHaveBeenCalledTimes(1);
    expect(executed()).toHaveLength(0);
    expect(useUi.getState().dialogs).toEqual([]);
  });
});

/**
 * Review 2026-12-22: the row-limit notice's "Fetch all rows" ran whatever the editor held when it was clicked (another
 * selection, an edited script), not the run the row limit cut. It runs that run's own text again, where it ran, through
 * the same guards as any run.
 */
describe("Fetch all rows", () => {
  let off: () => void;
  const fire = (m: string, p: any) => (h.notify.get(m) ?? []).forEach((f) => f(p));
  const executed = () => h.rpc.mock.calls.filter((c) => c[0] === "query.execute");
  let next: any[] = [];
  beforeEach(() => {
    off = A.installExecutionListeners();
    useSettings.setState({ maxRows: 500 } as any);
    next = [];
    h.rpc.mockImplementation(async (m: string) => {
      if (m !== "query.execute") return undefined;
      const r = next.shift();
      return typeof r === "function" ? r() : r;
    });
  });
  afterEach(() => off());
  /** A tab whose selection `select * from big` (lines 4 on) ran as e1, its first set cut by the row limit or not. */
  async function cutRun(truncated = true, database?: string) {
    const id = A.newQueryTab({ profileId: "ms1", database: "Sales", text: "x" });
    useTabs.getState().update(id, { sessionId: "s1" });
    h.exec = { sql: "select * from big", lineOffset: 4, isSelection: true };
    next.push({ executionId: "e1" });
    expect(await A.runQuery(id)).toBe("e1");
    // The per-set mark is what the notice reads: query.done's own flag says false when a later statement failed.
    executionData.get("e1")!.get(0).finish(truncated);
    fire("query.done", { executionId: "e1", state: "done", elapsedMs: 5, resultSetCount: 1, truncated: false, database });
    executionData.get("e1")!.finishStream();
    // The user moves on: another selection now.
    h.exec = { sql: "delete from orders", lineOffset: 9, isSelection: true };
    return id;
  }

  it("runs the cut-off run's own text and line offset once with no row limit, never the editor's text now", async () => {
    const id = await cutRun();
    next.push({ executionId: "e2" });
    expect(await A.fetchAllRows(id, "e1")).toBe("e2");
    const [, sent] = executed()[1];
    expect(sent.sql).toBe("select * from big");
    expect(sent.options).toMatchObject({ maxRows: 0, lineOffset: 4 });
    // This run only: the setting keeps its row limit.
    expect(useSettings.getState().maxRows).toBe(500);
    // A run with no row limit is never cut: nothing is kept for it.
    expect(executionData.get("e2")?.source).toBeUndefined();
  });

  it("asks for the levels the cut-off run asked for, not the ones the tab was set to since", async () => {
    useProfiles.setState({ profiles: [ms, pg, { id: "ca1", name: "Ca", engine: "cassandra", environment: "dev", auth: "password" } as never], groups: [] });
    const id = A.newQueryTab({ profileId: "ca1", database: "shop", text: "x" });
    useTabs.getState().update(id, { sessionId: "s1", consistency: "QUORUM", serialConsistency: "LOCAL_SERIAL" });
    h.exec = { sql: "select * from big", lineOffset: 1, isSelection: false };
    next.push({ executionId: "e1" });
    expect(await A.runQuery(id)).toBe("e1");
    expect(executionData.get("e1")?.source).toMatchObject({ consistency: "QUORUM", serialConsistency: "LOCAL_SERIAL" });
    executionData.get("e1")!.get(0).finish(true);
    fire("query.done", { executionId: "e1", state: "done", elapsedMs: 5, resultSetCount: 1, truncated: true });
    executionData.get("e1")!.finishStream();
    useTabs.getState().update(id, { consistency: "ONE", serialConsistency: undefined });
    next.push({ executionId: "e2" });
    expect(await A.fetchAllRows(id, "e1")).toBe("e2");
    expect(executed()[1][1].options).toMatchObject({ maxRows: 0, consistency: "QUORUM", serialConsistency: "LOCAL_SERIAL" });
  });

  it("asks the Production and destructive confirmations as any run does", async () => {
    const id = await cutRun();
    next.push({ blocked: { reason: "prodFirstRun", profileName: "Sales", server: "prod", findings: [] } }, { executionId: "e2" });
    const p = A.fetchAllRows(id, "e1");
    await tick();
    answer("guard", true);
    expect(await p).toBe("e2");
    expect(executed()[2][1]).toMatchObject({ sql: "select * from big", options: { maxRows: 0, confirmedProd: true } });
  });

  it("keeps where the run was sent, not where the tab is when the sidecar answers (a fast USE already moved it)", async () => {
    const id = A.newQueryTab({ profileId: "ms1", database: "Sales", text: "x" });
    useTabs.getState().update(id, { sessionId: "s1" });
    h.exec = { sql: "select * from big; use Archive", lineOffset: 1, isSelection: false };
    // session.stateChanged is applied at once, before the execute call's answer reaches runQuery.
    next.push(() => (useTabs.getState().update(id, { database: "Archive" }), { executionId: "e1" }));
    expect(await A.runQuery(id)).toBe("e1");
    expect(executionData.get("e1")?.source).toMatchObject({ profileId: "ms1", database: "Sales" });
    executionData.get("e1")!.get(0).finish(true);
    fire("query.done", { executionId: "e1", state: "done", elapsedMs: 5, resultSetCount: 1, truncated: true, database: "Archive" });
    expect(await A.fetchAllRows(id, "e1")).toBeUndefined();
    expect(toasts().at(-1)).toMatch(/\(Sales\)/);
    expect(executed()).toHaveLength(1);
  });

  it("a run sent with no database picked matches the database the server named for it", async () => {
    const id = A.newQueryTab({ profileId: "ms1", text: "x" });
    useTabs.getState().update(id, { sessionId: "s1", database: undefined });
    h.exec = { sql: "select * from big", lineOffset: 1, isSelection: false };
    next.push({ executionId: "e1" });
    expect(await A.runQuery(id)).toBe("e1");
    expect(executionData.get("e1")?.source?.database).toBeUndefined();
    executionData.get("e1")!.get(0).finish(true);
    fire("query.done", { executionId: "e1", state: "done", elapsedMs: 5, resultSetCount: 1, truncated: true, startDatabase: "master", database: "master" });
    expect(tabOf(id).database).toBe("master");
    next.push({ executionId: "e2" });
    expect(await A.fetchAllRows(id, "e1")).toBe("e2");
  });

  it("a run sent with no database picked that switched database itself is run again only from where it began", async () => {
    const id = A.newQueryTab({ profileId: "ms1", text: "x" });
    useTabs.getState().update(id, { sessionId: "s1", database: undefined });
    h.exec = { sql: "select * from big; use Archive", lineOffset: 1, isSelection: false };
    next.push({ executionId: "e1" });
    expect(await A.runQuery(id)).toBe("e1");
    executionData.get("e1")!.get(0).finish(true);
    fire("query.done", { executionId: "e1", state: "done", elapsedMs: 5, resultSetCount: 1, truncated: true, startDatabase: "master", database: "Archive" });
    // Run again from Archive, the select would read Archive's table of that name.
    expect(tabOf(id).database).toBe("Archive");
    expect(await A.fetchAllRows(id, "e1")).toBeUndefined();
    expect(toasts().at(-1)).toMatch(/another database than the run that was cut off \(master\)/);
    expect(executed()).toHaveLength(1);
    useTabs.getState().update(id, { database: "master" });
    next.push({ executionId: "e2" });
    expect(await A.fetchAllRows(id, "e1")).toBe("e2");
    expect(executed()[1][1]).toMatchObject({ sql: "select * from big; use Archive", options: { maxRows: 0 } });
  });

  it("a MySQL run that began in no database is not run again in the one it switched to", async () => {
    const id = A.newQueryTab({ profileId: "ms1", text: "x" });
    useTabs.getState().update(id, { sessionId: "s1", database: undefined });
    h.exec = { sql: "select * from a.big; use other", lineOffset: 1, isSelection: false };
    next.push({ executionId: "e1" });
    expect(await A.runQuery(id)).toBe("e1");
    executionData.get("e1")!.get(0).finish(true);
    fire("query.done", { executionId: "e1", state: "done", elapsedMs: 5, resultSetCount: 1, truncated: true, database: "other" });
    expect(tabOf(id).database).toBe("other");
    expect(await A.fetchAllRows(id, "e1")).toBeUndefined();
    expect(executed()).toHaveLength(1);
  });

  it("a cut set keeps the text when a later statement failed (query.done then says not truncated)", async () => {
    const id = await cutRun(true);
    expect(executionData.get("e1")?.source?.sql).toBe("select * from big");
    next.push({ executionId: "e2" });
    expect(await A.fetchAllRows(id, "e1")).toBe("e2");
  });

  it("a run the row limit did not cut keeps no text; asked anyway, it says so and runs nothing", async () => {
    const id = await cutRun(false);
    expect(executionData.get("e1")?.source).toBeUndefined();
    expect(await A.fetchAllRows(id, "e1")).toBeUndefined();
    expect(toasts().at(-1)).toMatch(/no longer keeps this run's text/);
    expect(executed()).toHaveLength(1);
  });

  it("runs only on the connection and database the run started on, even after the run's own USE moved the tab", async () => {
    const id = await cutRun(true, "Archive");
    // `select …; USE Archive`: run again on Archive, the select would read Archive's table, not the cut-off one.
    expect(tabOf(id).database).toBe("Archive");
    expect(await A.fetchAllRows(id, "e1")).toBeUndefined();
    expect(toasts().at(-1)).toMatch(/another database than the run that was cut off \(Sales\)/);
    useTabs.getState().update(id, { database: "Sales", profileId: "pg1" });
    expect(await A.fetchAllRows(id, "e1")).toBeUndefined();
    expect(toasts().at(-1)).toMatch(/another connection/);
    expect(executed()).toHaveLength(1);
    useTabs.getState().update(id, { profileId: "ms1" });
    next.push({ executionId: "e2" });
    expect(await A.fetchAllRows(id, "e1")).toBe("e2");
    expect(executed()[1][1].sql).toBe("select * from big");
  });
});
