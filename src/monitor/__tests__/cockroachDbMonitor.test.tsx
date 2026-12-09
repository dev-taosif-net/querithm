// @vitest-environment jsdom
// Phase D6: the activity monitor's per-engine tables for CockroachDB (statement-statistics top-query columns, no overview
// metrics, the session named by its 32-hex session id, the kill buttons' reasons from the sidecar's capabilities).
import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, render, screen } from "@testing-library/react";

const { rpc } = vi.hoisted(() => ({ rpc: vi.fn(async () => ({})) }));
vi.mock("../../ipc/client", () => ({ rpc, onNotify: () => () => {}, onSidecarStatus: () => () => {} }));
vi.mock("../../app/actions", () => ({ newQueryTab: vi.fn(), txAction: vi.fn(), workspaceHooks: { activate: vi.fn() }, activeTabState: () => undefined }));

import { MonitorModel } from "../model";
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

  it("cancel needs a running query; without CANCELQUERY the buttons say which privilege is missing", () => {
    expect(killAvailability(row(), caps(), "cancelRequest", true).enabled).toBe(true);
    expect(killAvailability(row({ status: "idle in transaction", statementStart: null }), caps(), "cancelRequest", true)).toEqual({ enabled: false, reason: "No running query." });
    const why = "Cancelling or terminating another user's session needs the CANCELQUERY system privilege (or the admin role).";
    const other = killAvailability(row({ login: "app" }), caps({ otherLoginsReason: why }), "terminateSession", true);
    expect(other).toEqual({ enabled: false, reason: why });
  });
});
