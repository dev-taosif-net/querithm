// @vitest-environment jsdom
// Phase D6: the activity monitor's per-engine tables for CockroachDB (statement-statistics top-query columns, no overview
// metrics, the session named by its 32-hex session id, the kill buttons' reasons from the sidecar's capabilities).
import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, render, screen } from "@testing-library/react";

const { rpc } = vi.hoisted(() => ({ rpc: vi.fn(async () => ({})) }));
vi.mock("../../ipc/client", () => ({ rpc, onNotify: () => () => {}, onSidecarStatus: () => () => {} }));
vi.mock("../../plans/PlanView", () => ({ PlanDiagram: () => <div data-testid="plan" /> }));
vi.mock("../../app/actions", () => ({ newQueryTab: vi.fn(), txAction: vi.fn(), workspaceHooks: { activate: vi.fn() }, activeTabState: () => undefined }));

import { COLUMNS, MonitorModel, idWithInstance } from "../model";
import { SidePanel } from "../SidePanel";
import { TopQueriesPane } from "../Tables";
import { OverviewStrip } from "../OverviewStrip";
import { KillDialog, sessionLabel } from "../KillDialog";
import { killAvailability } from "../killRules";
import { ENGINES } from "../../engines";
import type { ActivityRow, MonitorCapabilities } from "../../ipc/contract";

afterEach(() => {
  cleanup();
  rpc.mockClear();
});

const SESSION = "18ef60c2273f5be20000000000000001";

const model = () => {
  const m = new MonitorModel("m", async () => ({ texts: {}, missing: [] }) as never);
  m.apply({
    monitorId: "m", at: Date.now(), seq: 1, lagMs: 0, connectionCount: 1, throttled: false, paused: false, connection: "connected",
    status: [
      { pane: "topQueries", state: "ok" },
      { pane: "metrics", state: "degraded", reason: "The overview's counters are not read for CockroachDB: its node metrics (crdb_internal.node_metrics) are closed to SQL sessions from v26." },
    ],
    topQueries: [{ queryHash: "17ba463009772bb5", database: "querithm", execDelta: 4, cpuMsDelta: null, durationMsDelta: 100, logicalReadsDelta: 12000, rowsDelta: 4, ioTimeMsDelta: null }],
  } as never);
  return m;
};

/** A session row as CockroachDbActivity sends it: a derived id, the session id as instance, the query id as statement start. */
const row = (over: Partial<ActivityRow> = {}): ActivityRow => ({
  key: { id: 1234567, instance: SESSION }, status: "active", blockedBy: [], isUserSession: true, login: "querithm",
  statementStart: "18ef60c2276c62410000000000000001", ...over,
}) as ActivityRow;

const caps = (over: Partial<MonitorCapabilities> = {}): MonitorCapabilities => ({
  serverVersion: "CockroachDB 26.2.13", panes: [], allSessionsVisible: true, canTerminate: true, canCancelRequest: true, livePlans: false, login: "querithm", ...over,
}) as MonitorCapabilities;

describe("CockroachDB activity monitor (D6)", () => {
  it("is offered for CockroachDB (the sidecar degrades what it has no source for)", () => {
    expect(ENGINES.cockroachDb.monitor).toBe(true);
  });

  it("top queries from statement statistics: no CPU column, rows read and the fingerprint", () => {
    render(<TopQueriesPane model={model()} engine="cockroachDb" onOpenText={() => {}} />);
    expect(screen.queryByRole("option", { name: "CPU" })).toBeNull();
    expect(screen.getByRole("option", { name: "rows read" })).toBeTruthy();
    expect(screen.getByText("Fingerprint")).toBeTruthy();
    expect(screen.getByText("Rows read")).toBeTruthy();
    expect(screen.queryByText("User I/O")).toBeNull();
    expect(screen.getByText(/CPU time is sampled there/)).toBeTruthy();
    expect(rpc).toHaveBeenCalledWith("monitor.setTopQueries", expect.objectContaining({ orderBy: "duration" }));
  });

  it("the overview has no counters of its own (the metrics pane is degraded with the sidecar's reason)", () => {
    const { container } = render(<OverviewStrip model={model()} engine="cockroachDb" />);
    for (const label of ["CPU", "TPS", "Batch req/s", "Page life"]) expect(container.textContent).not.toContain(label);
  });

  it("names a session by its id and CockroachDB's session id, which CANCEL SESSION names", () => {
    expect(sessionLabel("cockroachDb", { id: 1234567, instance: SESSION })).toBe(`1234567 (session ${SESSION})`);
    expect(sessionLabel("cockroachDb", { id: 1234567, instance: "not-hex" })).toBe("1234567");
    expect(sessionLabel("pg", { id: 66, instance: SESSION })).toBe("66");
    render(<KillDialog model={model()} row={row()} mode="terminateSession" prod={false} engine="cockroachDb" onClose={() => {}} />);
    expect(screen.getByText(`Terminate session 1234567 (session ${SESSION})?`)).toBeTruthy();
  });

  it("two sessions whose ids collide show their session ids in the grid; a unique id stays a number", () => {
    // The id is a 31-bit hash of the 128-bit session id (OPEN-ITEMS 2026-12-09): rows that share it are told apart.
    const OTHER = "18ef60c2273f5be2000000000000aaaa";
    const m = model();
    m.apply({
      monitorId: "m", at: Date.now(), seq: 2, lagMs: 0, connectionCount: 1, throttled: false, paused: false, connection: "connected", status: [],
      sessions: [row(), row({ key: { id: 1234567, instance: OTHER } }), row({ key: { id: 42, instance: "18ef60c2273f5be2000000000000bbbb" } })],
    } as never);
    const spid = COLUMNS.find((c) => c.id === "spid")!;
    const shown = m.rows.map((r) => spid.display(r, m));
    expect(new Set(shown).size).toBe(3); // opened within the same moment on one server, and still told apart
    expect(shown).toContain("1234567 · 18ef60c2273f5be2:1");
    expect(shown.filter((s) => s.startsWith("1234567 · "))).toHaveLength(2);
    expect(shown).toContain("42");
    expect(idWithInstance(row({ key: { id: 8, instance: "10.0.0.2:10080" } }))).toBe("8 · 10.0.0.2:10080"); // TiDB: the server
  });

  it("the side panel header names CockroachDB's session id", () => {
    render(<SidePanel model={model()} view={{ kind: "detail", row: row() }} engine="cockroachDb" profileId="p" onClose={() => {}} />);
    expect(screen.getByText(`session 1234567 (session ${SESSION})`)).toBeTruthy();
  });

  it("cancel needs a running query; without CANCELQUERY the buttons say which privilege is missing", () => {
    expect(killAvailability(row(), caps(), "cancelRequest", true).enabled).toBe(true);
    expect(killAvailability(row({ status: "idle in transaction", statementStart: null }), caps(), "cancelRequest", true)).toEqual({ enabled: false, reason: "No running query." });
    const why = "Cancelling or terminating another user's session needs the CANCELQUERY system privilege (or the admin role).";
    const other = killAvailability(row({ login: "app" }), caps({ otherLoginsReason: why }), "terminateSession", true);
    expect(other).toEqual({ enabled: false, reason: why });
  });
});
