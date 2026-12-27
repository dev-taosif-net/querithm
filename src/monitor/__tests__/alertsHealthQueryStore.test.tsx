// @vitest-environment jsdom
// Health, Query Store (B8) and local alerts (B9) in the webview.
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { act, cleanup, fireEvent, render, screen } from "@testing-library/react";
import type { AlertRuleKind, AlertRuleView, HealthCard, MonitorAlert, MonitorAlertsResult, MonitorSnapshot, QueryStoreResult } from "../../ipc/contract";

const { rpc, handlers, newQueryTab } = vi.hoisted(() => ({ rpc: vi.fn(), handlers: new Map<string, (p: unknown) => void>(), newQueryTab: vi.fn() }));
vi.mock("../../ipc/client", () => ({
  rpc,
  onNotify: (m: string, h: (p: unknown) => void) => { handlers.set(m, h); return () => handlers.delete(m); },
  onSidecarStatus: () => () => {},
}));
vi.mock("../../plans/PlanView", () => ({ PlanDiagram: () => <div data-testid="plan" /> }));
vi.mock("../../app/actions", () => ({ newQueryTab, workspaceHooks: {}, activeTabState: () => undefined }));
vi.mock("../../app/toolActions", () => ({ openTool: vi.fn() }));

import { AlertsLabel, AlertsPane, RULES } from "../AlertsPane";
import { HealthPane } from "../HealthPane";
import { QueryStorePane } from "../QueryStorePane";
import { MonitorModel } from "../model";
import { registerModel } from "../monitorActions";
import { useUi } from "../../store/ui";
import { useProfiles } from "../../store/profiles";
import { AlertRuleKindValues } from "../../ipc/contract";

const flush = () => act(() => new Promise((r) => setTimeout(r, 0)));
let seq = 0;
const snap = (o: Partial<MonitorSnapshot>): MonitorSnapshot => ({
  monitorId: "m", at: 1, seq: ++seq, sessions: [], status: [], lagMs: 0, connectionCount: 1, throttled: false, paused: false, connection: "connected", ...o,
});
const newModel = (o: Partial<MonitorSnapshot> = {}, onDeadlocks?: () => void) => {
  const m = new MonitorModel("m", async () => ({ texts: {}, missing: [] }), onDeadlocks);
  m.apply(snap(o));
  return m;
};
const ruleView = (kind: AlertRuleKind, o: Partial<AlertRuleView> = {}, enabled = false): AlertRuleView => ({
  rule: { kind, enabled, threshold: 30, forSeconds: 0 }, unit: "seconds", min: 5, max: 3600, hasFor: false, state: enabled ? "ok" : "off", ...o,
});
const alerts = (rules: AlertRuleView[], list: MonitorAlert[] = []): MonitorAlertsResult => ({ rules, alerts: list });
const firing = (o: Partial<MonitorAlert> = {}): MonitorAlert => ({ id: "a1", kind: "blockedSession", state: "firing", firedAt: 1_000, message: "Session 52 has been blocked for 40 s.", silenced: false, ...o });

let toast: ReturnType<typeof vi.fn>;
beforeEach(() => {
  seq = 0;
  rpc.mockReset();
  rpc.mockResolvedValue(null);
  toast = vi.fn();
  useUi.setState({ toast } as never);
  useProfiles.setState({ profiles: [{ id: "p1", name: "Billing", engine: "mssql" } as never] });
});
afterEach(cleanup);

describe("health", () => {
  const card = (o: Partial<HealthCard>): HealthCard => ({ kind: "logSpace", subject: "app", level: "ok", unit: "percent", value: 12, ...o });

  it("shows each card's level, value and note, with a dash and the reason where the server reports nothing", () => {
    const m = newModel({ health: [card({ level: "critical", value: 96.2, note: "can grow to 10 GB" }), card({ kind: "replicaLag", subject: "", level: "unknown", value: null, unit: "ms", note: "Permission denied" })] });
    render(<HealthPane model={m} />);
    const text = screen.getByTestId("health").textContent!;
    expect(text).toContain("Critical");
    expect(text).toContain("96%");
    expect(text).toContain("This server");
    expect(text).toContain("—Permission denied");
    expect(text).not.toContain("0 ms");
  });

  it("escapes server names and says why the pane is not available", () => {
    const { rerender } = render(<HealthPane model={newModel({ health: [card({ subject: "a‮b" })] })} />);
    expect(screen.getByTestId("health").textContent).toContain("a\\u202eb");
    rerender(<HealthPane model={newModel({ status: [{ pane: "health", state: "degraded", reason: "requires VIEW SERVER STATE" }] })} />);
    expect(document.querySelector('[data-pane-state="degraded"]')?.textContent).toContain("VIEW SERVER STATE");
  });
});

describe("alerts", () => {
  it("has a title and a description for every rule kind", () => {
    for (const k of AlertRuleKindValues) expect(RULES[k].about.length).toBeGreaterThan(10);
  });

  it("tells the user once per notification, names the connection, and updates every tab of the profile", () => {
    const [m1, m2] = [newModel(), new MonitorModel("m2", async () => ({ texts: {}, missing: [] }))];
    const off = [registerModel(m1, "p1"), registerModel(m2, "p1")];
    const a = alerts([ruleView("blockedSession", {}, true)], [firing()]);
    handlers.get("monitor.alert")!({ profileId: "p1", alerts: a, notify: [firing()] });
    expect(toast).toHaveBeenCalledTimes(1);
    expect(toast.mock.calls[0][1]).toBe("Billing: Session 52 has been blocked for 40 s. See Activity → Alerts.");
    expect(m1.alerts).toBe(a);
    expect(m2.alerts).toBe(a);
    // Resolved, snoozed or a rule's state: shown, not announced.
    handlers.get("monitor.alert")!({ profileId: "p1", alerts: alerts([], [firing({ state: "resolved" })]), notify: [] });
    expect(toast).toHaveBeenCalledTimes(1);
    off.forEach((f) => f());
  });

  it("does not announce a deadlock twice when the Deadlocks rule is on", () => {
    const announced = vi.fn();
    const event = (id: string) => ({ id, at: 5, victims: [], processes: [], resources: [], count: 1, partial: false });
    const ok = { status: [{ pane: "deadlocks" as const, state: "ok" as const }] };
    const m = newModel(ok, announced);
    m.apply(snap({ ...ok, newDeadlocks: [event("d1")] }));
    expect(announced).toHaveBeenCalledTimes(1);
    m.setAlerts(alerts([ruleView("deadlock", {}, true)]));
    m.apply(snap({ ...ok, newDeadlocks: [event("d2")] }));
    expect(announced).toHaveBeenCalledTimes(1);
    expect(m.deadlocks).toHaveLength(2);
  });

  it("counts the firing alerts on the tab label", () => {
    const m = newModel();
    render(<AlertsLabel model={m} />);
    expect(document.body.textContent).toBe("Alerts");
    act(() => m.setAlerts(alerts([], [firing(), firing({ id: "a2", state: "resolved" })])));
    expect(screen.getByLabelText("1 firing").textContent).toBe("(1)");
  });

  it("saves a threshold in the sidecar's unit, and puts back what was stored when it is refused", async () => {
    const m = newModel();
    m.setAlerts(alerts([ruleView("replicationSlot", { unit: "bytes", min: 1024 ** 2, max: 1024 ** 5, rule: { kind: "replicationSlot", enabled: true, threshold: 10 * 1024 ** 3, forSeconds: 0 } })]));
    render(<AlertsPane model={m} />);
    await flush();
    const field = screen.getByLabelText("Replication slot threshold") as HTMLInputElement;
    expect(field.value).toBe("10");
    fireEvent.change(field, { target: { value: "2.5" } });
    fireEvent.keyDown(field, { key: "Enter" });
    await flush();
    expect(rpc).toHaveBeenLastCalledWith("monitor.setAlertRules", { monitorId: "m", rules: [{ kind: "replicationSlot", threshold: 2.5 * 1024 ** 3 }] });
    await flush();
    rpc.mockRejectedValueOnce(new Error("The threshold must be 1–2."));
    fireEvent.change(field, { target: { value: "-1" } });
    fireEvent.blur(field);
    await flush();
    expect(toast).toHaveBeenCalledWith("error", "The threshold must be 1–2.", undefined);
    expect(field.value).toBe("10");
  });

  it("sends a threshold and a checkbox changed right after it one after the other, each alone", async () => {
    const m = newModel();
    const stored = ruleView("blockedSession");
    m.setAlerts(alerts([stored]));
    const replies: ((r: MonitorAlertsResult) => void)[] = [];
    rpc.mockImplementation((method: string) => (method === "monitor.setAlertRules" ? new Promise((r) => replies.push(r)) : Promise.resolve(null)));
    render(<AlertsPane model={m} />);
    await flush();
    const field = screen.getByLabelText("Blocked session threshold");
    fireEvent.change(field, { target: { value: "5" } });
    fireEvent.keyDown(field, { key: "Enter" });
    fireEvent.click(screen.getByRole("checkbox", { name: "Blocked session" }));
    await flush();
    const sent = () => rpc.mock.calls.filter(([x]) => x === "monitor.setAlertRules").map(([, p]) => p.rules[0]);
    expect(sent()).toHaveLength(1); // the second waits for the first
    await act(async () => replies[0](alerts([{ ...stored, rule: { ...stored.rule, threshold: 5 } }])));
    await flush();
    expect(sent()).toEqual([{ kind: "blockedSession", threshold: 5 }, { kind: "blockedSession", enabled: true }]);
  });

  it("the last value typed is the one stored, also when it is the old one again and the first is not answered yet", async () => {
    const m = newModel();
    const stored = ruleView("blockedSession");
    m.setAlerts(alerts([stored]));
    const replies: ((r: MonitorAlertsResult) => void)[] = [];
    rpc.mockImplementation((method: string) => (method === "monitor.setAlertRules" ? new Promise((r) => replies.push(r)) : Promise.resolve(null)));
    render(<AlertsPane model={m} />);
    await flush();
    const field = screen.getByLabelText("Blocked session threshold") as HTMLInputElement;
    const type = (v: string) => {
      fireEvent.change(field, { target: { value: v } });
      fireEvent.keyDown(field, { key: "Enter" });
    };
    type("50");
    type("50"); // Enter twice: sent once
    type("30");
    await flush();
    await act(async () => replies[0](alerts([{ ...stored, rule: { ...stored.rule, threshold: 50 } }])));
    await flush();
    await act(async () => replies[1](alerts([stored])));
    await flush();
    expect(rpc.mock.calls.filter(([x]) => x === "monitor.setAlertRules").map(([, p]) => p.rules[0].threshold)).toEqual([50, 30]);
    expect(field.value).toBe("30");
  });

  it("a field cleared while its value is being saved shows that value again and sends nothing", async () => {
    const m = newModel();
    m.setAlerts(alerts([ruleView("blockedSession")]));
    rpc.mockImplementation((method: string) => (method === "monitor.setAlertRules" ? new Promise(() => {}) : Promise.resolve(null)));
    render(<AlertsPane model={m} />);
    await flush();
    const field = screen.getByLabelText("Blocked session threshold") as HTMLInputElement;
    for (const v of ["50", ""]) {
      fireEvent.change(field, { target: { value: v } });
      fireEvent.keyDown(field, { key: "Enter" });
    }
    expect(field.value).toBe("50");
    fireEvent.blur(field);
    await flush();
    expect(rpc.mock.calls.filter(([x]) => x === "monitor.setAlertRules").map(([, p]) => p.rules[0].threshold)).toEqual([50]);
  });

  it("a second value that is refused after the first was stored leaves the first in the field, and can be typed again", async () => {
    const m = newModel();
    const stored = ruleView("blockedSession");
    m.setAlerts(alerts([stored]));
    const replies: { ok: (r: MonitorAlertsResult) => void; no: (e: Error) => void }[] = [];
    rpc.mockImplementation((method: string) => (method === "monitor.setAlertRules" ? new Promise((ok, no) => replies.push({ ok, no })) : Promise.resolve(null)));
    render(<AlertsPane model={m} />);
    await flush();
    const field = screen.getByLabelText("Blocked session threshold") as HTMLInputElement;
    const type = (v: string) => {
      fireEvent.change(field, { target: { value: v } });
      fireEvent.keyDown(field, { key: "Enter" });
    };
    type("50");
    type("30");
    await flush();
    // The new state comes as an event, in order with other changes, not with the answer.
    const now = alerts([{ ...stored, rule: { ...stored.rule, threshold: 50 } }]);
    await act(async () => { m.setAlerts(now); replies[0].ok(now); });
    await flush();
    await act(async () => replies[1].no(new Error("The connection is gone.")));
    await flush();
    expect(field.value).toBe("50");
    type("30");
    await flush();
    expect(rpc.mock.calls.filter(([x]) => x === "monitor.setAlertRules").map(([, p]) => p.rules[0].threshold)).toEqual([50, 30, 30]);
  });

  it("does not send back an older value when another tab changed the rule while this one was saving", async () => {
    const m = newModel();
    const stored = ruleView("blockedSession");
    const event = (rule: Partial<typeof stored.rule>) => act(() => m.setAlerts(alerts([{ ...stored, rule: { ...stored.rule, ...rule } }])));
    m.setAlerts(alerts([stored]));
    const replies: (() => void)[] = [];
    rpc.mockImplementation((method: string) => (method === "monitor.setAlertRules" ? new Promise((r) => replies.push(() => r(null))) : Promise.resolve(null)));
    render(<AlertsPane model={m} />);
    await flush();
    const sent = () => rpc.mock.calls.filter(([x]) => x === "monitor.setAlertRules").map(([, p]) => p.rules[0]);
    const box = () => screen.getByRole("checkbox", { name: "Blocked session" });
    fireEvent.click(box()); // this tab: on
    await flush();
    event({ enabled: true }); // this tab's change, stored
    event({ enabled: true, threshold: 77 }); // the other tab's, stored right after it, before this tab has its answer
    await act(async () => replies[0]());
    await flush();
    fireEvent.click(box()); // off again: nothing is said of the threshold
    await flush();
    expect(sent()[1]).toEqual({ kind: "blockedSession", enabled: false });
  });

  it("shows why a rule has no data, what this engine lacks, and offers snooze only while a rule is on", async () => {
    const m = newModel();
    m.setAlerts(alerts([ruleView("cpu", { state: "noData", reason: "requires VIEW SERVER STATE" }, true), ruleView("logSpace"), ruleView("transactionIdAge", { unavailable: "This is a PostgreSQL measurement; SQL Server has none." })]));
    render(<AlertsPane model={m} />);
    await flush();
    expect(screen.getByTestId("rule-cpu").textContent).toContain("No data");
    expect(screen.getByTestId("rule-cpu").textContent).toContain("requires VIEW SERVER STATE");
    expect(screen.queryByTestId("rule-transactionIdAge")).toBeNull();
    expect(screen.getByTestId("alerts").textContent).toContain("This is a PostgreSQL measurement");
    expect((screen.getByLabelText("Snooze Transaction log space") as HTMLSelectElement).disabled).toBe(true);
    fireEvent.change(screen.getByLabelText("Snooze CPU"), { target: { value: "60" } });
    expect(rpc).toHaveBeenLastCalledWith("monitor.snoozeAlert", { monitorId: "m", kind: "cpu", minutes: 60 });
  });
});

describe("query store", () => {
  const caps = (available: boolean, reason?: string) => ({ capabilities: { serverVersion: "x", panes: [{ pane: "queryStore" as const, available, reason }], allSessionsVisible: true, canTerminate: true, canCancelRequest: false, livePlans: false } });
  const store = { name: "app", state: "readWrite" as const, stoppedCollecting: false, sizeMb: 12, maxSizeMb: 1000 };
  const result = (o: Partial<QueryStoreResult> = {}): QueryStoreResult => ({
    store, rows: [{ queryId: 7, planId: 70, text: "SELECT 1", plans: 2, executions: 5, avgDurationMs: 0.25, totalDurationMs: 1.25 }], truncated: false, recentMinutes: 60, baselineMinutes: 10_080, recentFrom: 1_000, intervalMinutes: 60, ...o,
  });

  it("reads nothing where the engine has no Query Store and says why", async () => {
    render(<QueryStorePane model={newModel(caps(false, "Query Store is a SQL Server feature."))} profileId="p1" />);
    await flush();
    expect(rpc).not.toHaveBeenCalled();
    expect(document.querySelector('[data-pane-state="degraded"]')?.textContent).toContain("SQL Server feature");
  });

  it("opens on the first readable database, keeps its data across pane switches and opens a plan in the viewer", async () => {
    rpc.mockImplementation(async (method: string) =>
      method === "monitor.queryStoreDatabases" ? { databases: [{ name: "a-off", state: "off", stoppedCollecting: false }, store], more: false }
      : method === "monitor.queryStore" ? result()
      : { planId: 70, plan: { plan: { statements: [] }, raw: "<x/>", format: "xml" }, text: "SELECT 1 -- full" });
    const m = newModel(caps(true));
    const { unmount } = render(<QueryStorePane model={m} profileId="p1" />);
    await flush(); await flush();
    expect(rpc).toHaveBeenLastCalledWith("monitor.queryStore", { monitorId: "m", database: "app", view: "top", orderBy: "duration", recentHours: 1, baselineHours: null });
    expect(screen.getByTestId("qs-table").textContent).toContain("0.25 ms");
    expect(screen.getByTestId("qs-store").textContent).toContain("12 MB of 1,000 MB");
    const calls = rpc.mock.calls.length;
    unmount();
    render(<QueryStorePane model={m} profileId="p1" />);
    await flush();
    expect(rpc.mock.calls.length).toBe(calls);
    fireEvent.click(screen.getByText("SELECT 1"));
    await flush();
    expect(screen.getByTestId("plan")).toBeTruthy();
    fireEvent.click(screen.getByText("Open text in new tab"));
    expect(newQueryTab).toHaveBeenCalledWith({ profileId: "p1", text: "SELECT 1 -- full", title: "Query 7.sql" });
  });

  it("drops an answer a newer choice overtook, and a failed read offers another try", async () => {
    const answers: ((r: QueryStoreResult) => void)[] = [];
    rpc.mockImplementation((method: string) => method === "monitor.queryStore" ? new Promise((r) => answers.push(r)) : Promise.resolve({ databases: [store], more: false }));
    const m = newModel(caps(true));
    render(<QueryStorePane model={m} profileId="p1" />);
    await flush();
    fireEvent.click(screen.getByText("Regressed"));
    fireEvent.click(screen.getByText("Forced plans"));
    expect(answers).toHaveLength(1); // nothing queues behind a slow read
    await act(async () => answers[0](result()));
    expect(answers).toHaveLength(2); // then the newest choice, not the one between
    expect(rpc.mock.calls.at(-1)![1].view).toBe("forced");
    expect(screen.queryByTestId("qs-table")).toBeNull(); // the Top answer must not show under Forced plans
    await act(async () => answers[1](result({ rows: [] })));
    expect(document.body.textContent).toContain("No plan is forced in this database");
    rpc.mockRejectedValueOnce(new Error("The monitor query timed out after 10 s."));
    fireEvent.click(screen.getByText("Refresh"));
    await flush();
    expect(document.body.textContent).toContain("Try a shorter window.");
    expect(screen.getByText("Try again")).toBeTruthy();
  });

  it("says why a store cannot be read instead of showing an empty list", async () => {
    rpc.mockImplementation(async (method: string) => method === "monitor.queryStoreDatabases"
      ? { databases: [{ name: "app", state: "off", reason: "Query Store is off in this database.", stoppedCollecting: false }], more: true }
      : result({ rows: [], store: { name: "app", state: "off", reason: "Query Store is off in this database.", stoppedCollecting: false } }));
    const m = newModel(caps(true));
    render(<QueryStorePane model={m} profileId="p1" />);
    await flush();
    expect(rpc).toHaveBeenCalledTimes(1); // nothing readable: nothing read
    fireEvent.change(screen.getByLabelText("Database"), { target: { value: "app" } });
    await flush();
    expect(document.querySelector('[data-pane-state="degraded"]')?.textContent).toContain("Query Store is off");
    fireEvent.click(screen.getByText("More databases"));
    expect(rpc).toHaveBeenLastCalledWith("monitor.queryStoreDatabases", { monitorId: "m", after: "app" });
  });
});
