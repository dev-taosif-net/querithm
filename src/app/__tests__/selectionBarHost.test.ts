// The app's side of the editor's selection bar (two-row top bar plan S2): where the tab runs, or why Run cannot run.
import { beforeEach, describe, expect, it, vi } from "vitest";

const h = vi.hoisted(() => ({ starting: false, runQuery: vi.fn(), comment: vi.fn() }));
vi.mock("../actions", () => ({ isRunStarting: () => h.starting, runQuery: h.runQuery }));
vi.mock("../../editor/commentMenu", () => ({ runCommentInEditor: h.comment }));
vi.mock("../appControls", () => ({ keyOf: (id: string) => ({ "editor.toggleComment": "Ctrl+/", "query.run": "F5" })[id] ?? "" }));
vi.mock("../tabStyle", () => ({ readableOnSurface: (c: string) => c }));

import { selectionBarHost } from "../selectionBarHost";
import { useTabs } from "../../store/tabs";
import { useProfiles } from "../../store/profiles";
import { useDiag } from "../../store/diag";
import { useUi } from "../../store/ui";

const tab = (extra: Record<string, unknown> = {}) => useTabs.setState({ tabs: { t1: { id: "t1", busy: false, profileId: "p1", ...extra } as never } });
const profile = (environment: string, color?: string) => useProfiles.setState({ profiles: [{ id: "p1", name: "Sales", engine: "mssql", environment, color } as never] });

beforeEach(() => {
  h.starting = false;
  useDiag.setState({ debugs: {} } as never);
  profile("dev");
  tab();
});

describe("selectionBarHost.target", () => {
  it("runs on a connected tab; on Production says so with the environment colour", () => {
    expect(selectionBarHost.target("t1")).toEqual({ prod: false, color: undefined, unavailable: undefined });
    profile("prod", "#dc2626");
    expect(selectionBarHost.target("t1")).toEqual({ prod: true, color: "#dc2626", unavailable: undefined });
  });

  it("says why Run cannot run: no connection, a running or starting query, a debugger on the tab", () => {
    tab({ profileId: undefined });
    expect(selectionBarHost.target("t1").unavailable).toBe("Choose a connection first");
    tab({ busy: true });
    expect(selectionBarHost.target("t1").unavailable).toBe("Wait for the running query");
    tab();
    h.starting = true;
    expect(selectionBarHost.target("t1").unavailable).toBe("Wait for the running query");
    h.starting = false;
    // F5 continues a paused debugger there (commands.ts query.run): the bar never runs the selected source instead.
    tab({ debugId: "d1" });
    useDiag.setState({ debugs: { d1: { debugId: "d1", state: "paused" } } } as never);
    expect(selectionBarHost.target("t1").unavailable).toBe("The debugger is running on this tab: F5 continues it");
    useDiag.setState({ debugs: { d1: { debugId: "d1", state: "finished" } } } as never);
    expect(selectionBarHost.target("t1").unavailable).toBeUndefined();
  });

  it("shows the user's shortcuts and runs the tab", () => {
    expect(selectionBarHost.keys()).toEqual({ comment: "Ctrl+/", run: "F5" });
    selectionBarHost.run("t1");
    expect(h.runQuery).toHaveBeenCalledWith("t1");
  });

  it("its × says both places that turn the bar back on", () => {
    useUi.setState({ toasts: [] });
    selectionBarHost.turnedOff();
    const [t] = useUi.getState().toasts;
    expect(t.text).toContain("status bar");
    expect(t.text).toContain("Show selection actions");
  });
});
