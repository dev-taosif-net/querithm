import { afterAll, describe, it, expect, vi, beforeEach } from "vitest";
import type { MetaUpdatedEvent, SchemaSnapshot, SnapObject } from "../../ipc/contract";
import { installSnapshotListeners, loginSchemaOf, RETRY_MS, snapKey, useSnapshots } from "../snapshots";
import { useProfiles } from "../profiles";
import { useConnections } from "../connections";
import { useTabs } from "../tabs";

const { rpc, notify } = vi.hoisted(() => ({
  rpc: vi.fn(),
  notify: new Map<string, (p: unknown) => void>(),
}));
vi.mock("../../ipc/client", () => ({
  rpc,
  onNotify: (method: string, h: (p: unknown) => void) => {
    notify.set(method, h);
    return () => notify.delete(method);
  },
  shell: {},
  RpcError: class extends Error {},
}));

const obj = (id: number, schema: string, name: string): SnapObject => ({ id, schema, name, kind: "table" });
const snapshot = (objects: SnapObject[], o: Partial<SchemaSnapshot> = {}): SchemaSnapshot => ({
  profileId: "p1", database: "Sales", status: "fresh", objects, fks: [], ...o,
});
const event = (o: Partial<MetaUpdatedEvent>): MetaUpdatedEvent => ({
  profileId: "p1", database: "Sales", status: "fresh", changed: 0, full: false, elapsedMs: 1, ...o,
});
const s = () => useSnapshots.getState();
const flush = () => new Promise((r) => setTimeout(r, 0));

/** A promise the test resolves by hand. */
function deferred<T>() {
  let resolve!: (v: T) => void;
  const promise = new Promise<T>((r) => (resolve = r));
  return { promise, resolve };
}

describe("snapshots store", () => {
  beforeEach(() => {
    useSnapshots.setState({ entries: {} });
    rpc.mockReset();
  });

  it("refresh keeps cached objects and reports busy immediately, suppressing duplicate requests", async () => {
    rpc.mockResolvedValueOnce(snapshot([obj(1, "dbo", "Orders")]));
    await s().load("p1", "Sales");
    const cached = s().get("p1", "Sales")!.snapshot;
    const request = deferred<unknown>();
    rpc.mockReset().mockReturnValue(request.promise);
    const refresh = s().refresh("p1", "Sales");
    expect(s().get("p1", "Sales")?.status).toBe("refreshing");
    expect(s().get("p1", "Sales")?.snapshot).toBe(cached);
    await s().refresh("p1", "Sales");
    expect(rpc).toHaveBeenCalledTimes(1);
    request.resolve({ jobId: "refresh" });
    await refresh;
  });

  it("failed refresh keeps cached data, exits the busy state and permits retry", async () => {
    rpc.mockResolvedValueOnce(snapshot([obj(1, "dbo", "Orders")]));
    await s().load("p1", "Sales");
    const cached = s().get("p1", "Sales")!.snapshot;
    rpc.mockReset().mockRejectedValueOnce(new Error("Network unavailable"));
    await s().refresh("p1", "Sales");
    expect(s().get("p1", "Sales")).toMatchObject({ status: "error", error: "Network unavailable" });
    expect(s().get("p1", "Sales")?.snapshot).toBe(cached);
    rpc.mockResolvedValueOnce({ jobId: "retry" });
    await s().refresh("p1", "Sales");
    expect(s().get("p1", "Sales")?.status).toBe("refreshing");
    expect(rpc).toHaveBeenCalledTimes(2);
  });

  it("a late refresh failure cannot resurrect a forgotten database", async () => {
    let reject!: (reason: Error) => void;
    rpc.mockReturnValue(new Promise((_, fail) => { reject = fail; }));
    const refresh = s().refresh("p1", "Sales");
    s().forget("p1");
    reject(new Error("Disconnected"));
    await refresh;
    expect(s().get("p1", "Sales")).toBeUndefined();
  });

  it("keys are per profile and the database's exact name (D0e identity: PostgreSQL's \"Sales\" and \"sales\" are two databases)", () => {
    expect(snapKey("P1", "SalesDB")).toBe("P1|SalesDB");
    expect(snapKey("p1", "SALESDB")).not.toBe(snapKey("p1", "salesdb"));
  });
  it("two databases whose names differ only in case keep two entries; neither is read for the other", async () => {
    rpc.mockImplementation(async (_m: string, a: { profileId: string; database: string }) => snapshot([obj(a.database === "Sales" ? 1 : 2, "public", "t")], { database: a.database }));
    await s().load("p1", "Sales");
    await s().load("p1", "sales");
    expect(s().get("p1", "Sales")?.snapshot?.objects[0].id).toBe(1);
    expect(s().get("p1", "sales")?.snapshot?.objects[0].id).toBe(2);
    expect(s().get("p1", "SALES")).toBeUndefined();
    expect(Object.keys(s().entries).sort()).toEqual(["p1|Sales", "p1|sales"]);
  });
  it("load caches the snapshot with a built index under the exact database name", async () => {
    rpc.mockResolvedValueOnce(snapshot([obj(1, "dbo", "Orders")]));
    await s().load("p1", "Sales");
    const e = s().get("p1", "Sales")!;
    expect(rpc).toHaveBeenCalledWith("meta.snapshot", { profileId: "p1", database: "Sales" });
    expect(e.status).toBe("fresh");
    expect(e.index?.byName.get("orders")?.[0].id).toBe(1);
    expect(e.version).toBe(2); // loading, then loaded
    expect(s().get(undefined, "Sales")).toBeUndefined();
    expect(s().get("p1", "")).toBeUndefined();
  });
  it("shows loading first, and keeps the previous snapshot visible while reloading", async () => {
    rpc.mockResolvedValueOnce(snapshot([obj(1, "dbo", "A")]));
    await s().load("p1", "Sales");
    const d = deferred<SchemaSnapshot>();
    rpc.mockReturnValueOnce(d.promise);
    const p = s().load("p1", "Sales");
    expect(s().get("p1", "Sales")).toMatchObject({ status: "fresh", version: 3 });
    expect(s().get("p1", "Sales")?.snapshot?.objects[0].name).toBe("A");
    d.resolve(snapshot([obj(2, "dbo", "B")]));
    await p;
    expect(s().get("p1", "Sales")?.snapshot?.objects[0].name).toBe("B");
  });
  it("a failed load records the error", async () => {
    rpc.mockRejectedValueOnce(new Error("login failed"));
    await s().load("p1", "Sales");
    expect(s().get("p1", "Sales")).toMatchObject({ status: "error", error: "login failed" });
    expect(s().get("p1", "Sales")?.snapshot).toBeUndefined();
  });
  it("a failed reload keeps the previously cached snapshot and index, so completion keeps its tables", async () => {
    rpc.mockResolvedValueOnce(snapshot([obj(1, "dbo", "A")]));
    await s().load("p1", "Sales");
    rpc.mockRejectedValueOnce(new Error("network"));
    await s().load("p1", "Sales");
    const e = s().get("p1", "Sales")!;
    expect(e).toMatchObject({ status: "error", error: "network" });
    expect(e.snapshot?.objects[0].name).toBe("A");
    expect(e.index?.byName.get("a")?.[0].id).toBe(1);
  });
  it("ensure retries a failed load that cached nothing, at most once per RETRY_MS", async () => {
    vi.useFakeTimers({ toFake: ["Date"] });
    try {
      rpc.mockRejectedValueOnce(new Error("timeout"));
      await s().load("p1", "Sales");
      expect(rpc).toHaveBeenCalledTimes(1);
      s().ensure("p1", "Sales"); // too soon
      expect(rpc).toHaveBeenCalledTimes(1);
      vi.setSystemTime(Date.now() + RETRY_MS);
      rpc.mockResolvedValueOnce(snapshot([obj(1, "dbo", "A")]));
      s().ensure("p1", "Sales");
      await flush();
      expect(rpc).toHaveBeenCalledTimes(2);
      expect(s().get("p1", "Sales")?.index?.byName.get("a")?.[0].id).toBe(1);
    } finally {
      vi.useRealTimers();
    }
  });
  it("ensure does not retry a failed reload that still has a cached schema", async () => {
    vi.useFakeTimers({ toFake: ["Date"] });
    try {
      rpc.mockResolvedValueOnce(snapshot([obj(1, "dbo", "A")]));
      await s().load("p1", "Sales");
      rpc.mockRejectedValueOnce(new Error("network"));
      await s().load("p1", "Sales");
      vi.setSystemTime(Date.now() + RETRY_MS);
      s().ensure("p1", "Sales");
      expect(rpc).toHaveBeenCalledTimes(2);
    } finally {
      vi.useRealTimers();
    }
  });
  it("a failed load bumps the version past the loading entry", async () => {
    rpc.mockRejectedValueOnce("boom");
    const p = s().load("p1", "Sales");
    const loadingVersion = s().get("p1", "Sales")!.version;
    await p;
    expect(s().get("p1", "Sales")).toMatchObject({ status: "error", error: "boom", version: loadingVersion + 1 });
  });
  it("a snapshot that arrives after forget (disconnect) is discarded", async () => {
    const d = deferred<SchemaSnapshot>();
    rpc.mockReturnValueOnce(d.promise);
    const p = s().load("p1", "Sales");
    s().forget("p1");
    d.resolve(snapshot([obj(1, "dbo", "A")]));
    await p;
    expect(s().entries).toEqual({});
  });
  it("ensure loads a database only once", async () => {
    rpc.mockResolvedValue(snapshot([]));
    s().ensure("p1", "Sales");
    s().ensure("p1", "Sales");
    await flush();
    expect(rpc).toHaveBeenCalledTimes(1);
  });
  it("forget drops only that profile's databases", async () => {
    rpc.mockImplementation(async (_m: string, a: { profileId: string; database: string }) => snapshot([], { profileId: a.profileId, database: a.database }));
    await s().load("p1", "A");
    await s().load("p1", "B");
    await s().load("p2", "A");
    s().forget("p1");
    expect(Object.keys(s().entries)).toEqual([snapKey("p2", "A")]);
  });
});

describe("snapshots: meta.updated", () => {
  let off: () => void;
  const emit = async (e: MetaUpdatedEvent) => {
    notify.get("meta.updated")!(e);
    await flush();
  };
  // The last test's listeners must not outlive this block: a second set would answer the next block's events too.
  afterAll(() => off?.());
  beforeEach(async () => {
    off?.();
    useSnapshots.setState({ entries: {} });
    rpc.mockReset();
    off = installSnapshotListeners();
    rpc.mockResolvedValueOnce(snapshot([obj(1, "dbo", "Orders"), obj(2, "dbo", "Old"), obj(3, "audit", "Log")]));
    await s().load("p1", "Sales");
    rpc.mockReset();
  });

  it("events for databases that are not cached are ignored", async () => {
    await emit(event({ database: "Other", changed: 1, changedIds: [1] }));
    expect(rpc).not.toHaveBeenCalled();
  });
  it("refreshing/error only change the status", async () => {
    const v = s().get("p1", "Sales")!.version;
    await emit(event({ status: "error", error: "timeout" }));
    expect(s().get("p1", "Sales")).toMatchObject({ status: "error", error: "timeout", version: v + 1 });
    expect(s().get("p1", "Sales")?.snapshot?.objects).toHaveLength(3);
  });
  it("patches only changed and removed objects, re-sorted and re-indexed", async () => {
    rpc.mockResolvedValueOnce([obj(1, "dbo", "Orders2"), obj(4, "dbo", "Brand")]).mockResolvedValueOnce([]); // meta.objects, meta.foreignKeys
    await emit(event({ changed: 2, changedIds: [1, 4], removedIds: [2] }));
    expect(rpc).toHaveBeenCalledWith("meta.objects", { profileId: "p1", database: "Sales", ids: [1, 4] });
    const e = s().get("p1", "Sales")!;
    expect(e.snapshot?.objects.map((o) => `${o.schema}.${o.name}`)).toEqual(["audit.Log", "dbo.Brand", "dbo.Orders2"]);
    expect(e.index?.byName.has("orders")).toBe(false);
    expect(e.index?.byName.has("orders2")).toBe(true);
    expect(e.status).toBe("fresh");
  });
  it("nothing changed: marks fresh without fetching", async () => {
    await emit(event({ changed: 0, changedIds: [] }));
    expect(rpc).not.toHaveBeenCalled();
    expect(s().get("p1", "Sales")?.status).toBe("fresh");
  });
  it("full refreshes, missing id lists and large change sets reload the whole snapshot", async () => {
    rpc.mockResolvedValue(snapshot([]));
    await emit(event({ full: true, changed: 1, changedIds: [1] }));
    await emit(event({ changed: 1, changedIds: null }));
    await emit(event({ changed: 301, changedIds: Array.from({ length: 301 }, (_, i) => i) }));
    expect(rpc.mock.calls.map((c) => c[0])).toEqual(["meta.snapshot", "meta.snapshot", "meta.snapshot"]);
  });
  it("what the refresh could not read comes with the event and replaces the last refresh's notes (D4 S05)", async () => {
    await emit(event({ changed: 0, changedIds: [], notes: ["Triggers are not listed: this login cannot read ALL_TRIGGERS (ORA-00942)."] }));
    expect(s().get("p1", "Sales")?.snapshot?.notes).toEqual(["Triggers are not listed: this login cannot read ALL_TRIGGERS (ORA-00942)."]);
    expect(s().get("p1", "Sales")?.snapshot?.objects).toHaveLength(3); // the objects it could read stay
    rpc.mockResolvedValueOnce([obj(1, "dbo", "Orders")]).mockResolvedValueOnce([]);
    await emit(event({ changed: 1, changedIds: [1] }));
    expect(s().get("p1", "Sales")?.snapshot?.notes).toBeNull();
  });
  it("the login's search path comes with every update, and the index follows it (review 2026-12-03)", async () => {
    expect(s().get("p1", "Sales")?.index?.defaultSchema).toBe("dbo");
    await emit(event({ changed: 0, changedIds: [], searchPath: ["audit"] }));
    expect(s().get("p1", "Sales")?.snapshot?.searchPath).toEqual(["audit"]);
    expect(s().get("p1", "Sales")?.index?.defaultSchema).toBe("audit");
    rpc.mockResolvedValueOnce([obj(1, "dbo", "Orders")]).mockResolvedValueOnce([]);
    await emit(event({ changed: 1, changedIds: [1], searchPath: null }));
    expect(s().get("p1", "Sales")?.snapshot?.searchPath).toBeNull();
    expect(s().get("p1", "Sales")?.index?.defaultSchema).toBe("dbo");
  });
  it("a session view's own update without a search path keeps the one the view has (review-fix round 1)", async () => {
    const key = snapKey("p1", "Sales", "s1");
    useSnapshots.setState({ entries: { ...s().entries, [key]: { ...s().entries[snapKey("p1", "Sales")], key, sessionId: "s1", snapshot: { ...s().entries[snapKey("p1", "Sales")].snapshot!, searchPath: ["audit"] } } } });
    rpc.mockResolvedValueOnce([obj(9, "audit", "Tmp")]).mockResolvedValueOnce([]);
    await emit(event({ sessionId: "s1", changed: 1, changedIds: [9] }));
    expect(s().entries[key]?.snapshot?.searchPath).toEqual(["audit"]);
    expect(s().entries[key]?.index?.defaultSchema).toBe("audit");
  });
  it("a session view's own update keeps the notes the view has, changed or not (review 2026-12-03)", async () => {
    const key = snapKey("p1", "Sales", "s1");
    const notes = ["Triggers are not listed: this login cannot read ALL_TRIGGERS (ORA-00942)."];
    useSnapshots.setState({ entries: { ...s().entries, [key]: { ...s().entries[snapKey("p1", "Sales")], key, sessionId: "s1", snapshot: { ...s().entries[snapKey("p1", "Sales")].snapshot!, notes } } } });
    rpc.mockResolvedValueOnce([obj(9, "audit", "Tmp")]).mockResolvedValueOnce([]);
    await emit(event({ sessionId: "s1", changed: 1, changedIds: [9] }));
    expect(s().entries[key]?.snapshot?.notes).toEqual(notes);
    await emit(event({ sessionId: "s1", changed: 0, changedIds: [] }));
    expect(s().entries[key]?.snapshot?.notes).toEqual(notes);
    // Notes the session's own event does carry replace them.
    await emit(event({ sessionId: "s1", changed: 0, changedIds: [], notes: ["other"] }));
    expect(s().entries[key]?.snapshot?.notes).toEqual(["other"]);
  });
  it("a patch that lands after forget (disconnect) does not re-create the entry", async () => {
    const d = deferred<SnapObject[]>();
    rpc.mockReturnValueOnce(d.promise);
    notify.get("meta.updated")!(event({ changed: 1, changedIds: [1] }));
    s().forget("p1");
    d.resolve([obj(1, "dbo", "Orders")]);
    await flush();
    expect(s().get("p1", "Sales")).toBeUndefined();
  });
});

describe("snapshots: disconnected servers", () => {
  let off: (() => void) | undefined;
  beforeEach(() => {
    off?.();
    off = undefined;
    useSnapshots.setState({ entries: {} });
    useConnections.setState({ servers: {}, order: [], disconnected: {} });
    useTabs.setState({ tabs: {} });
    rpc.mockReset();
  });

  it("ensure and load do nothing for a server the user disconnected (new query tab after disconnect)", async () => {
    useConnections.setState({ disconnected: { p1: true } });
    s().ensure("p1", "Sales");
    await s().load("p1", "Sales");
    expect(rpc).not.toHaveBeenCalled();
    expect(s().get("p1", "Sales")).toBeUndefined();
  });
  it("a snapshot that arrives after the server was disconnected is discarded", async () => {
    const d = deferred<SchemaSnapshot>();
    rpc.mockReturnValueOnce(d.promise);
    const p = s().load("p1", "Sales");
    useConnections.setState({ disconnected: { p1: true } });
    d.resolve(snapshot([obj(1, "dbo", "Orders")]));
    await p;
    expect(s().get("p1", "Sales")?.snapshot).toBeUndefined();
  });
  it("meta.updated events for a disconnected server are ignored", async () => {
    off = installSnapshotListeners();
    rpc.mockResolvedValueOnce(snapshot([obj(1, "dbo", "Orders")]));
    await s().load("p1", "Sales");
    rpc.mockReset();
    useConnections.setState({ disconnected: { p1: true } });
    notify.get("meta.updated")!(event({ full: true, changed: 1 }));
    await flush();
    expect(rpc).not.toHaveBeenCalled();
  });
  it("meta.updated for one session's own view leaves the shared snapshot alone (Phase D0d)", async () => {
    off = installSnapshotListeners();
    rpc.mockResolvedValueOnce(snapshot([obj(1, "dbo", "Orders")]));
    await s().load("p1", "Sales");
    rpc.mockReset();
    notify.get("meta.updated")!(event({ full: true, changed: 1, sessionId: "s9" }));
    await flush();
    expect(rpc).not.toHaveBeenCalled();
    expect(s().get("p1", "Sales")?.snapshot?.objects.map((o) => o.name)).toEqual(["Orders"]);
  });
  it("disconnect forgets the schema; reconnect reloads it for the tabs still bound to the server", async () => {
    off = installSnapshotListeners();
    const conn = { profileId: "p1", sessionId: "s1", status: "connected" as const, databases: [] };
    useConnections.setState({ servers: { p1: conn }, order: ["p1"] });
    rpc.mockResolvedValueOnce(snapshot([obj(1, "dbo", "Orders")]));
    await s().load("p1", "Sales");
    useTabs.setState({ tabs: { t1: { id: "t1", title: "q", profileId: "p1", database: "Sales" } as never } });

    useConnections.setState({ servers: {}, order: [], disconnected: { p1: true } });
    expect(s().get("p1", "Sales")).toBeUndefined();

    rpc.mockReset();
    rpc.mockResolvedValueOnce(snapshot([obj(1, "dbo", "Orders")]));
    useConnections.setState({ servers: { p1: { ...conn, status: "connecting" } }, order: ["p1"], disconnected: {} });
    expect(rpc).not.toHaveBeenCalled(); // not until it is connected
    useConnections.setState({ servers: { p1: conn } });
    await flush();
    expect(rpc).toHaveBeenCalledWith("meta.snapshot", { profileId: "p1", database: "Sales" });
    expect(s().get("p1", "Sales")?.snapshot?.objects[0].name).toBe("Orders");
  });
  it("a schema loaded before the server was connected is asked for again once it is, once per database", async () => {
    // Restored tabs load their schema at startup, often before the sidecar holds the profile's credentials; without those
    // meta.snapshot starts no refresh. Nothing asked again, so the cache stayed as old as the last launch left it: tables
    // created since had no completion and were read-only in the grid.
    off = installSnapshotListeners();
    const conn = { profileId: "p1", sessionId: "s1", status: "connecting" as const, databases: [] };
    useConnections.setState({ servers: { p1: conn }, order: ["p1"] });
    useTabs.setState({ tabs: {
      t1: { id: "t1", title: "a", profileId: "p1", database: "Sales" } as never,
      t2: { id: "t2", title: "b", profileId: "p1", database: "Sales" } as never,
      t3: { id: "t3", title: "c", profileId: "p1", database: "Hr" } as never,
      t4: { id: "t4", title: "d", profileId: "p2", database: "Other" } as never,
    } });
    rpc.mockResolvedValueOnce(snapshot([obj(1, "dbo", "Orders")]));
    await s().load("p1", "Sales"); // the startup load: the old cache, no refresh behind it
    rpc.mockReset();
    rpc.mockImplementation(async (_m: string, p: { database: string }) =>
      p.database === "Sales" ? snapshot([obj(1, "dbo", "Orders"), obj(2, "dbo", "CreatedSince")]) : snapshot([obj(3, "dbo", "People")]));

    useConnections.setState({ servers: { p1: { ...conn, status: "connected" } } });
    await flush();
    const asked = rpc.mock.calls.filter((c) => c[0] === "meta.snapshot").map((c) => (c[1] as { database: string }).database).sort();
    expect(asked).toEqual(["Hr", "Sales"]); // Sales again (two tabs, one request), Hr for the first time, nothing for another server
    expect(s().get("p1", "Sales")?.snapshot?.objects.map((o) => o.name)).toEqual(["Orders", "CreatedSince"]);

    // Staying connected asks nothing more.
    rpc.mockClear();
    useConnections.setState({ servers: { p1: { ...conn, status: "connected", databases: [{ name: "Sales" }] as never } } });
    await flush();
    expect(rpc).not.toHaveBeenCalled();
  });
});

// D4 S06: Oracle's unqualified names resolve to the signed-in user's schema (DialectTraits.loginSchema).
describe("loginSchemaOf", () => {
  it("is the Oracle user name as the server spells it; none for other engines or without a user", () => {
    useProfiles.setState({
      profiles: [
        { id: "o1", engine: "oracle", username: "querithm_app" } as never,
        { id: "o2", engine: "oracle", username: '"MixedUser"' } as never,
        { id: "o3", engine: "oracle", username: null } as never,
        { id: "p1", engine: "pg", username: "postgres" } as never,
      ],
    });
    expect(loginSchemaOf("o1")).toBe("QUERITHM_APP");
    expect(loginSchemaOf("o2")).toBe("MixedUser");
    expect(loginSchemaOf("o3")).toBeNull();
    expect(loginSchemaOf("p1")).toBeNull();
    expect(loginSchemaOf("missing")).toBeNull();
  });
});
