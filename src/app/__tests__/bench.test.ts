// @vitest-environment jsdom
import { describe, expect, it, vi } from "vitest";

vi.mock("../../ipc/client", () => ({ rpc: vi.fn(), ipcTimings: () => ({ "x": [1] }), shell: {} }));
vi.mock("../../ipc/frames", () => ({ streamExecution: vi.fn() }));
vi.mock("../../editor/completion", () => ({ complete: vi.fn() }));
vi.mock("../../editor/editors", () => ({ editorForTab: vi.fn(), getModel: vi.fn() }));
vi.mock("../../editor/providers", () => ({ completionStats: { n: 3 } }));
vi.mock("../actions", () => ({ activateTab: vi.fn(), changeConnection: vi.fn(), newQueryTab: vi.fn(), closeTab: vi.fn(async () => true), runQuery: vi.fn(), benchMarks: { on: false, dbSwitch: [12], firstBatch: [34] } }));

import { bigProcedure, installBench } from "../bench";
import { activateTab, closeTab, newQueryTab } from "../actions";
import { useTabs } from "../../store/tabs";
import { useSettings } from "../../store/settings";

describe("bigProcedure", () => {
  it("generates a T-SQL procedure of about the requested size, ending with END;", () => {
    const sql = bigProcedure(200);
    const lines = sql.split("\n");
    expect(lines[0]).toMatch(/^CREATE OR ALTER PROCEDURE dbo\.usp_BenchBig/);
    expect(lines.length).toBeGreaterThanOrEqual(198);
    expect(lines.length).toBeLessThan(215);
    expect(lines.at(-1)).toBe("END;");
  });
  it("includes a MERGE every seventh CTE", () => {
    expect(bigProcedure(400)).toContain("MERGE dbo.OrderTotals");
    expect(bigProcedure(12)).not.toContain("MERGE");
  });
});

describe("installBench", () => {
  it("exposes the harness on window.__bench with the recorded samples", () => {
    installBench();
    const b = (window as any).__bench;
    expect(b.ready).toBe(true);
    expect(typeof b.typing).toBe("function");
    expect(b.dbSwitch()).toEqual([12]);
    expect(b.firstBatch()).toEqual([34]);
    expect(b.completionStats()).toEqual({ n: 3 });
    expect(b.ipcTimings()).toEqual({ x: [1] });
    expect(b.marks().navigationToNow).toBeGreaterThanOrEqual(0);
  });
  it("L3: turns the app's bench timings on only when installed", async () => {
    const benchMarks = (await import("../actions")).benchMarks as { on: boolean };
    benchMarks.on = false;
    installBench();
    expect(benchMarks.on).toBe(true);
  });
  it("UI smoke tab strip: opens pinned and modified tabs on the active connection in one line, then closes them saved and puts the layout back", async () => {
    installBench();
    const b = (window as any).__bench;
    const base = { txState: "none", busy: false, dirty: false, executions: [], bottomTab: "results", bottomOpen: false, bottomSize: 0.35, actualPlan: false };
    useTabs.setState({ tabs: { a: { ...base, id: "a", title: "a.sql", profileId: "p1", database: "SalesDB" } as any }, order: ["a"], activeId: "a", mru: ["a"] });
    useSettings.setState({ tabLayout: "twoLine" });
    let n = 0;
    vi.mocked(newQueryTab).mockImplementation((o: any) => {
      const id = `s${++n}`;
      useTabs.setState((st) => ({ tabs: { ...st.tabs, [id]: { ...base, id, title: o.title, profileId: o.profileId, database: o.database, pinned: o.pinned } as any }, order: [...st.order, id] }));
      return id;
    });
    const opened = b.stripTabs([{ title: "pinned.sql", database: "LongDb", pinned: true }, { title: "mod.sql", database: "LongDb", dirty: true }]);
    expect(opened).toEqual({ ids: ["s1", "s2"], layout: "twoLine", active: "a" });
    expect(useSettings.getState().tabLayout).toBe("singleLine");
    expect(vi.mocked(newQueryTab).mock.calls.map((c) => c[0])).toEqual([
      expect.objectContaining({ profileId: "p1", database: "LongDb", title: "pinned.sql", pinned: true, activate: false }),
      expect.objectContaining({ profileId: "p1", database: "LongDb", title: "mod.sql", activate: false }),
    ]);
    expect(useTabs.getState().tabs.s2.dirty).toBe(true);
    vi.mocked(closeTab).mockImplementation(async (id: string) => {
      expect(useTabs.getState().tabs[id].dirty).toBe(false); // never a save prompt
      return true;
    });
    await b.closeStripTabs(opened);
    expect(vi.mocked(closeTab).mock.calls.map((c) => c[0])).toEqual(["s1", "s2"]);
    expect(useSettings.getState().tabLayout).toBe("twoLine");
    expect(activateTab).toHaveBeenLastCalledWith("a");
    // A close that fails or is refused still puts the layout and the active tab back, and says which tab is left.
    const again = b.stripTabs([{ title: "x.sql", database: "LongDb" }, { title: "y.sql", database: "LongDb" }]);
    vi.mocked(activateTab).mockClear();
    vi.mocked(closeTab).mockReset();
    vi.mocked(closeTab).mockRejectedValueOnce(new Error("boom")).mockResolvedValueOnce(false);
    await expect(b.closeStripTabs(again)).rejects.toThrow("tabs not closed: s3, s4");
    expect(useSettings.getState().tabLayout).toBe("twoLine");
    expect(activateTab).toHaveBeenLastCalledWith("a");
  });
});
