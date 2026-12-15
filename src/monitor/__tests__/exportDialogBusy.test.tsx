// @vitest-environment jsdom
// UI-correctness review nit (2026-12-07): while a monitor export's save dialog was open, its Export button looked
// enabled and a click did nothing. The dialog sits between the two busy steps on purpose (the status bar says nothing
// while the user picks a file), but the button says the export is under way.
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { act, cleanup, fireEvent, render, screen } from "@testing-library/react";
import type { MonitorSnapshot } from "../../ipc/contract";

const { rpc, saveExport } = vi.hoisted(() => ({ rpc: vi.fn(), saveExport: vi.fn() }));
vi.mock("../../ipc/client", () => ({ rpc, onNotify: () => () => {}, onSidecarStatus: () => () => {} }));
vi.mock("../../app/actions", () => ({ newQueryTab: vi.fn(), workspaceHooks: {}, activeTabState: () => undefined }));
vi.mock("../exportFile", () => ({ saveExport }));

import { DeadlocksPane } from "../DeadlocksPane";
import { HistoryPane } from "../HistoryPane";
import { MonitorModel } from "../model";
import { resetBusy } from "../../app/busy";
import { useUi } from "../../store/ui";

/** saveExport whose dialog stays open until the test closes it; the copy then runs at once. */
function heldDialog() {
  const close: (() => void)[] = [];
  saveExport.mockImplementation(async (_p: string, _n: string, _f: unknown, work: <T>(f: () => Promise<T>) => Promise<T>) => {
    await new Promise<void>((r) => close.push(r));
    await work(async () => {});
    return "/home/u/saved";
  });
  return close;
}
const button = (name: RegExp) => screen.getByRole("button", { name });

beforeEach(() => {
  resetBusy();
  rpc.mockReset();
  saveExport.mockReset();
  useUi.setState({ toasts: [], dialogs: [] });
});
afterEach(cleanup);

describe("monitor Export buttons while the save dialog is open", () => {
  it("History: Export… shows busy and disabled while its save dialog is open, and comes back after", async () => {
    rpc.mockImplementation(async (method: string) => {
      if (method === "monitor.history") return { ticks: [{ seq: 1, at: 1_000, gapBefore: false, sessions: 1, blocked: 0 }], retentionMinutes: 10, bytes: 10, capHit: false };
      if (method === "monitor.export") return { path: "/d/exports/h.json", fileName: "h.json" };
      return null;
    });
    const close = heldDialog();
    render(<HistoryPane model={new MonitorModel("monH", async () => ({ texts: {}, missing: [] }))} />);
    await vi.waitFor(() => expect(button(/^Export…$/).hasAttribute("disabled")).toBe(false));
    fireEvent.click(button(/^Export…$/));
    await vi.waitFor(() => expect(close).toHaveLength(1));
    // The dialog is open: neither busy step runs, yet the button says it is exporting and refuses a click.
    const busy = button(/Exporting…/);
    expect(busy.getAttribute("aria-busy")).toBe("true");
    expect(busy.getAttribute("aria-disabled")).toBe("true");
    await act(async () => close[0]());
    await vi.waitFor(() => expect(button(/^Export…$/).getAttribute("aria-busy")).toBeNull());
    expect(useUi.getState().toasts.at(-1)?.text).toBe("Saved /home/u/saved");
  });

  it("Deadlocks: Export .xdl… shows busy and disabled while its save dialog is open, and comes back after", async () => {
    const event = {
      id: "d1", at: 1_000, database: "SalesDB", partial: false, source: "system_health", victims: [{ processId: "p0" }],
      processes: [{ id: "p0", spid: 51, victim: true, login: "app", text: "UPDATE t SET v = 1" }],
      resources: [],
    };
    rpc.mockImplementation(async (method: string) => {
      if (method === "monitor.deadlocks") return { events: [event], status: { pane: "deadlocks", state: "ok" }, truncated: false };
      if (method === "monitor.deadlockXml") return { path: "/d/exports/d1.xdl", fileName: "d1.xdl" };
      return null;
    });
    const close = heldDialog();
    const m = new MonitorModel("monD", async () => ({ texts: {}, missing: [] }));
    const snapshot: MonitorSnapshot = {
      monitorId: "monD", at: Date.now(), seq: 1, sessions: [], status: [{ pane: "sessions", state: "ok" }, { pane: "deadlocks", state: "ok" }],
      lagMs: 0, connectionCount: 1, throttled: false, paused: false, connection: "connected",
    } as MonitorSnapshot;
    act(() => { m.apply(snapshot); });
    render(<DeadlocksPane model={m} profileId="p1" engine="mssql" />);
    fireEvent.click(await screen.findByRole("button", { name: /^Export \.xdl…$/ }));
    await vi.waitFor(() => expect(useUi.getState().dialogs.at(-1)?.kind).toBe("confirm"));
    act(() => (useUi.getState().dialogs.at(-1) as any).resolve(true));
    await vi.waitFor(() => expect(close).toHaveLength(1));
    const busy = button(/Exporting…/);
    expect(busy.getAttribute("aria-busy")).toBe("true");
    expect(busy.getAttribute("aria-disabled")).toBe("true");
    await act(async () => close[0]());
    await vi.waitFor(() => expect(button(/^Export \.xdl…$/).getAttribute("aria-busy")).toBeNull());
  });
});
