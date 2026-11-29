import { beforeEach, describe, expect, it, vi } from "vitest";

const m = vi.hoisted(() => ({ forgetTraceDecorations: vi.fn(), forgetRowCounts: vi.fn(), forgetUsage: vi.fn(), forgetBlocking: vi.fn() }));
// monitorActions pulls in the app's actions (and Monaco); its store's forget has its own test (monitorActions.test.ts).
vi.mock("../../monitor/monitorActions", () => ({ useBlocking: { getState: () => ({ forget: m.forgetBlocking }) } }));
vi.mock("../../ipc/client", () => ({ rpc: vi.fn(async () => undefined), onNotify: () => () => {}, shell: {}, RpcError: class extends Error {} }));
vi.mock("../../trace/TracePanel", () => ({ forgetTraceDecorations: m.forgetTraceDecorations }));
vi.mock("../../editor/rowCounts", () => ({ forgetRowCounts: m.forgetRowCounts }));
vi.mock("../../editor/usage", () => ({ forgetUsage: m.forgetUsage }));

const { installStateCleanup } = await import("../stateCleanup");
const { useTabs } = await import("../../store/tabs");
const { useConnections } = await import("../../store/connections");
const { useUsages } = await import("../../store/usages");
const { useDiag } = await import("../../store/diag");
const { useExplorer } = await import("../../explorer/explorerState");

const dbg = (debugId: string, tabId: string) => ({ debugId, tabId, functionOid: 1, state: "paused" as const, stack: [], variables: [], log: [], breakpoints: [] });
const trace = (traceId: string) => ({ traceId, sessionId: "s", events: [], stopped: false });

let off: () => void;
beforeEach(() => {
  off?.();
  vi.clearAllMocks();
  useTabs.setState({
    tabs: {
      a: { id: "a", title: "a", sessionId: "sa", traceId: "ta", debugId: "da" } as never,
      b: { id: "b", title: "b", sessionId: "sb", traceId: "tb" } as never,
    },
    order: ["a", "b"],
  } as never);
  useUsages.setState({ byTab: { a: { running: false }, b: { running: false } } });
  useDiag.setState({ traces: { ta: trace("ta"), tb: trace("tb") }, debugs: { da: dbg("da", "a"), old: dbg("old", "a"), db: dbg("db", "b") } });
  off = installStateCleanup();
});

describe("state cleanup (H7, M4, L2)", () => {
  it("a closed tab takes its usages view, trace, debug sessions, decorations and blocking banner along", () => {
    const { a: _, ...rest } = useTabs.getState().tabs;
    useTabs.setState({ tabs: rest, order: ["b"] });
    expect(Object.keys(useUsages.getState().byTab)).toEqual(["b"]);
    expect(Object.keys(useDiag.getState().traces)).toEqual(["tb"]);
    expect(Object.keys(useDiag.getState().debugs)).toEqual(["db"]);
    expect(m.forgetBlocking.mock.calls).toEqual([["sa"]]);
    expect(m.forgetTraceDecorations).toHaveBeenCalledWith("a");
  });

  it("a stopped trace, an ended debug session and a closed session are dropped while the tab stays", () => {
    useTabs.getState().update("a", { traceId: undefined, debugId: undefined, sessionId: undefined });
    expect(Object.keys(useDiag.getState().traces)).toEqual(["tb"]);
    expect(useDiag.getState().debugs.da).toBeUndefined();
    expect(m.forgetBlocking.mock.calls).toEqual([["sa"]]);
    expect(Object.keys(useUsages.getState().byTab)).toEqual(["a", "b"]);
  });

  it("a server that leaves the connected list (disconnect, profile delete) has its caches dropped", () => {
    useConnections.setState({ order: ["p1", "p2"] } as never);
    useExplorer.getState().set({ details: { "o:p1:db:table:dbo.a": { o: {}, d: "loading" } as never } });
    useConnections.setState({ order: ["p2"] } as never);
    expect(m.forgetRowCounts).toHaveBeenCalledWith("p1");
    expect(m.forgetUsage).toHaveBeenCalledWith("p1");
    expect(m.forgetRowCounts).not.toHaveBeenCalledWith("p2");
    expect(useExplorer.getState().details).toEqual({});
  });

  it("uninstalls", () => {
    off();
    const { a: _, ...rest } = useTabs.getState().tabs;
    useTabs.setState({ tabs: rest, order: ["b"] });
    expect(Object.keys(useUsages.getState().byTab)).toEqual(["a", "b"]);
    off = () => {};
  });
});
