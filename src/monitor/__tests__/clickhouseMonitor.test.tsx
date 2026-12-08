// @vitest-environment jsdom
// Phase D5: the activity monitor for ClickHouse (overview metrics from system.metrics / system.events, top queries from
// system.query_log, a row named by its query id, column titles for what ClickHouse reports, no terminate).
import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, render, screen } from "@testing-library/react";

const { rpc } = vi.hoisted(() => ({ rpc: vi.fn(async () => ({})) }));
vi.mock("../../ipc/client", () => ({ rpc, onNotify: () => () => {}, onSidecarStatus: () => () => {} }));
vi.mock("../../app/actions", () => ({ newQueryTab: vi.fn(), txAction: vi.fn(), workspaceHooks: { activate: vi.fn() }, activeTabState: () => undefined }));

import { COLUMNS, MonitorModel, columnTitle } from "../model";
import { TopQueriesPane } from "../Tables";
import { OverviewStrip, formatMetric } from "../OverviewStrip";
import { KillDialog, sessionLabel } from "../KillDialog";
import { killAvailability } from "../killRules";
import { ENGINES } from "../../engines";
import type { ActivityRow, MonitorCapabilities } from "../../ipc/contract";

afterEach(() => {
  cleanup();
  rpc.mockClear();
});

const model = () => {
  const m = new MonitorModel("m", async () => ({ texts: {}, missing: [] }) as never);
  m.apply({
    monitorId: "m", at: Date.now(), seq: 1, status: [{ pane: "topQueries", state: "ok" }, { pane: "metrics", state: "ok" }], lagMs: 0, connectionCount: 1,
    throttled: false, paused: false, connection: "connected",
    topQueries: [{ queryHash: "18446744073709551615", database: "shop", execDelta: 3, cpuMsDelta: 5, durationMsDelta: 12, logicalReadsDelta: 40, rowsDelta: 3 }],
    metrics: { at: Date.now(), values: [{ key: "memory", value: 512 * 1024 * 1024, unit: "bytes" }, { key: "queries", value: 12, unit: "perSec" }] },
  } as never);
  return m;
};

/** A row as ClickHouseActivity sends it: a number derived from the query id, "start:query id", running, no statement start. */
const row = (over: Partial<ActivityRow> = {}): ActivityRow => ({
  key: { id: 1834729384, instance: "1796756915216:querithm-0123456789abcdef0123456789abcdef" }, status: "running", blockedBy: [], isUserSession: true,
  login: "default", statementStart: null, ...over,
}) as ActivityRow;

const terminateReason = "ClickHouse over HTTP keeps no session to end: each query stands alone and nothing is left to roll back. Cancel the query instead.";
const caps = (over: Partial<MonitorCapabilities> = {}): MonitorCapabilities => ({
  serverVersion: "ClickHouse 26.8.58.3", panes: [], allSessionsVisible: true, canTerminate: false, terminateReason, canCancelRequest: true,
  livePlans: false, login: "default", ...over,
}) as MonitorCapabilities;

describe("ClickHouse activity monitor (D5)", () => {
  it("is offered for ClickHouse (the sidecar degrades the panes it has no data for)", () => {
    expect(ENGINES.clickHouse.monitor).toBe(true);
  });

  it("top queries from system.query_log: CPU order, rows read, the normalized hash", () => {
    render(<TopQueriesPane model={model()} engine="clickHouse" onOpenText={() => {}} />);
    expect(screen.getByRole("option", { name: "CPU" })).toBeTruthy();
    expect(screen.getByRole("option", { name: "rows read" })).toBeTruthy();
    expect(screen.getByText("Normalized hash")).toBeTruthy();
    expect(screen.getByText("Rows read")).toBeTruthy();
    expect(screen.getByText(/system\.query_log/)).toBeTruthy();
    expect(rpc).toHaveBeenCalledWith("monitor.setTopQueries", expect.objectContaining({ orderBy: "cpu" }));
  });

  it("the overview shows ClickHouse's own metrics and no CPU tile; memory reads as bytes", () => {
    const { container } = render(<OverviewStrip model={model()} engine="clickHouse" />);
    for (const label of ["Queries/s", "Failed/s", "Active", "Connections", "Memory", "Merges", "Rows read/s", "Read/s", "Rows inserted/s"]) expect(container.textContent).toContain(label);
    expect(container.textContent).not.toContain("CPU");
    expect(container.textContent).toContain("512");
    expect(formatMetric({ key: "memory", value: 2048, unit: "bytes" })).toBe(formatMetric({ key: "x", value: 2048, unit: "bytesPerSec" }).replace("/s", ""));
  });

  it("names a row by its query id, which KILL QUERY names too; other engines are unchanged", () => {
    expect(sessionLabel("clickHouse", row().key)).toBe("1834729384 (query querithm-0123456789abcdef0123456789abcdef)");
    expect(sessionLabel("clickHouse", { id: 7, instance: "" })).toBe("7");
    expect(sessionLabel("mySql", row().key)).toBe("1834729384");
    render(<KillDialog model={model()} row={row()} mode="cancelRequest" prod={false} engine="clickHouse" onClose={() => {}} />);
    expect(screen.getByText("Only this query is stopped; nothing else runs in its name.")).toBeTruthy();
    expect(screen.getByText("Cancel query 1834729384 (query querithm-0123456789abcdef0123456789abcdef)?")).toBeTruthy();
  });

  it("the kill dialog says query, not session, for a ClickHouse row; other engines keep session (lead review 2)", () => {
    render(<KillDialog model={model()} row={row()} mode="cancelRequest" prod={true} engine="clickHouse" onClose={() => {}} />);
    expect(screen.getByText("Query")).toBeTruthy();
    expect(screen.queryByText("Session")).toBeNull();
    expect(screen.getByText(/I checked that this is the right query\./)).toBeTruthy();
    expect(screen.getByText(/type the query's id \(1834729384\) to confirm/)).toBeTruthy();
    cleanup();
    render(<KillDialog model={model()} row={row()} mode="cancelRequest" prod={true} engine="mySql" onClose={() => {}} />);
    expect(screen.getByText("Session")).toBeTruthy();
    expect(screen.getByText(/I checked that this is the right session\./)).toBeTruthy();
    expect(screen.getByText(/type the session id \(1834729384\) to confirm/)).toBeTruthy();
  });

  it("columns say what ClickHouse reports in them; other engines keep their titles", () => {
    const col = (id: string) => COLUMNS.find((c) => c.id === id)!;
    expect(columnTitle(col("memory"), "clickHouse")).toBe("Memory");
    expect(columnTitle(col("memory"), "mssql")).toBe("Memory grant");
    expect(columnTitle(col("memory"))).toBe("Memory grant");
    expect(columnTitle(col("reads"), "clickHouse")).toBe("Rows read");
    expect(columnTitle(col("spid"), "clickHouse")).toBe("Query");
    expect(columnTitle(col("login"), "clickHouse")).toBe("Login");
  });

  it("a running query can be cancelled; terminate says there is no session to end", () => {
    expect(killAvailability(row(), caps(), "cancelRequest", true).enabled).toBe(true);
    expect(killAvailability(row(), caps(), "terminateSession", true)).toEqual({ enabled: false, reason: terminateReason });
    expect(killAvailability(row({ status: "cancelling" }), caps(), "cancelRequest", true)).toEqual({ enabled: false, reason: "Already being cancelled." });
    // A session that runs nothing keeps its reason.
    expect(killAvailability(row({ status: "sleeping" }), caps(), "cancelRequest", true)).toEqual({ enabled: false, reason: "No running query." });
    const hidden = row({ key: { id: 5, instance: "" }, identityHidden: "its query id (80 characters) is longer than 50" });
    expect(killAvailability(hidden, caps(), "cancelRequest", true).enabled).toBe(false);
  });
});
