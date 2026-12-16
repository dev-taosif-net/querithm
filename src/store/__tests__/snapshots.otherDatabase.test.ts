// Completion Phase 2 slice C6: the schema of another database a script names. Read once, only on a server with an open
// session, a few at a time, retried with growing waits, and dropped when nobody asks for it any more.
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { SchemaSnapshot } from "../../ipc/contract";
import { useConnections } from "../connections";
import { useProfiles } from "../profiles";
import { checkFreshness, dropIdleDatabases, FRESHNESS_MS, installSnapshotListeners, MAX_OTHER_DATABASES, MAX_OTHER_LOADS, MAX_RETRIES, OTHER_BUSY_MS, OTHER_IDLE_MS, OTHER_READ_MS, otherDatabase, otherDatabaseOf, otherDatabasesHeld, otherDatabaseWaits, RETRY_MS, snapKey, useSnapshots } from "../snapshots";
import { detailsHeld } from "../objectDetails";
import { useTabs } from "../tabs";

const { rpc } = vi.hoisted(() => ({ rpc: vi.fn() }));
vi.mock("../../ipc/client", () => ({ rpc, onNotify: () => () => {}, shell: {}, RpcError: class extends Error {} }));

const snapshot = (database: string, o: Partial<SchemaSnapshot> = {}): SchemaSnapshot => ({
  profileId: "my", database, status: "fresh", refreshedAt: 1, fks: [], objects: [{ id: 1, schema: database, name: "t", kind: "table" }], ...o,
});
const entry = (database: string) => useSnapshots.getState().entries[snapKey("my", database)];
const asks = (database: string) => rpc.mock.calls.filter(([m, p]) => m === "meta.snapshot" && p.database === database).length;
const settle = () => vi.advanceTimersByTimeAsync(0);
const connect = (status: "connected" | "error" = "connected") =>
  useConnections.setState({ disconnected: {}, order: ["my"], servers: { my: { profileId: "my", status, databases: ["shop", "crm", "a", "b", "c"].map((name) => ({ name, isSystem: false })) } } } as never);

beforeEach(() => {
  vi.useFakeTimers();
  rpc.mockReset();
  rpc.mockImplementation((_m: string, p: { database: string }) => Promise.resolve(snapshot(p.database)));
  useSnapshots.getState().forget("my");
  useSnapshots.setState({ entries: {} });
  useTabs.setState({ tabs: {}, order: [], activeId: undefined } as never);
  useProfiles.setState({ profiles: [{ id: "my", engine: "mySql" } as never] });
  connect();
});
afterEach(() => vi.useRealTimers());

describe("otherDatabase", () => {
  it("reads a database once however often a keystroke asks, and never waits", async () => {
    const other = otherDatabaseOf("my");
    expect(other("crm")).toBeNull();
    for (let i = 0; i < 20; i++) other("crm");
    expect(asks("crm")).toBe(1);
    await settle();
    expect(other("crm")?.objects).toHaveLength(1);
    expect(asks("crm")).toBe(1);
    // Every index the store builds knows the way, on from database to database.
    expect(other("crm")?.otherDatabase?.("a")).toBeNull();
    expect(asks("a")).toBe(1);
  });

  it("starts nothing without an open session: a keystroke never connects a server", () => {
    for (const status of ["error", undefined] as const) {
      if (status) connect(status); else useConnections.setState({ servers: {}, order: [] });
      expect(otherDatabase("my", "crm")).toBeUndefined();
    }
    useConnections.setState({ disconnected: { my: true } });
    expect(otherDatabase("my", "crm")).toBeUndefined();
    expect(rpc).not.toHaveBeenCalled();
    // A tab's own session is one too.
    useConnections.setState({ disconnected: {} });
    useTabs.setState({ tabs: { t: { id: "t", profileId: "my", database: "shop", sessionId: "s1" } } } as never);
    otherDatabase("my", "crm");
    expect(asks("crm")).toBe(1);
  });

  it("reads a few at a time: the next one starts when one of them is in", async () => {
    const waiting: Record<string, (s: SchemaSnapshot) => void> = {};
    rpc.mockImplementation((_m: string, p: { database: string }) => new Promise((r) => { waiting[p.database] = r; }));
    for (const db of ["a", "b", "c"]) otherDatabase("my", db);
    expect(Object.keys(waiting)).toHaveLength(MAX_OTHER_LOADS);
    expect(entry("c")).toBeUndefined();
    waiting.a(snapshot("a"));
    await settle();
    otherDatabase("my", "c");
    expect(Object.keys(waiting)).toEqual(["a", "b", "c"]);
  });

  it("a read that fails is retried with growing waits, and not for ever", async () => {
    rpc.mockRejectedValue(new Error("Access denied for user 'ro'@'%' to database 'crm'"));
    otherDatabase("my", "crm");
    await settle();
    expect(entry("crm")).toMatchObject({ status: "error", error: expect.stringContaining("Access denied") });
    // Typing on for an hour: a request every second.
    for (let i = 0; i < 3600; i++) { otherDatabase("my", "crm"); await vi.advanceTimersByTimeAsync(1000); }
    expect(asks("crm")).toBe(1 + MAX_RETRIES);
    // At first no sooner than RETRY_MS.
    useSnapshots.getState().forget("my");
    rpc.mockClear();
    otherDatabase("my", "a");
    await settle();
    otherDatabase("my", "a");
    await vi.advanceTimersByTimeAsync(RETRY_MS - 1);
    otherDatabase("my", "a");
    expect(asks("a")).toBe(1);
    await vi.advanceTimersByTimeAsync(1);
    otherDatabase("my", "a");
    expect(asks("a")).toBe(2);
  });

  it("is dropped when nobody asked for it in half an hour; one a tab or the Explorer uses stays", async () => {
    for (const db of ["crm", "a"]) { otherDatabase("my", db); await settle(); }
    expect(otherDatabasesHeld()).toBe(2);
    useSnapshots.getState().ensure("my", "a"); // the Explorer opened it
    expect(otherDatabasesHeld()).toBe(1);
    await vi.advanceTimersByTimeAsync(OTHER_IDLE_MS - 1000);
    otherDatabase("my", "crm"); // typed again
    await vi.advanceTimersByTimeAsync(2000);
    dropIdleDatabases();
    expect(entry("crm")).toBeDefined();
    await vi.advanceTimersByTimeAsync(OTHER_IDLE_MS);
    useTabs.setState({ tabs: { t: { id: "t", profileId: "my", database: "crm" } } } as never);
    dropIdleDatabases();
    expect(entry("crm")).toBeDefined(); // a tab is on it now
    useTabs.setState({ tabs: {} } as never);
    checkFreshness(FRESHNESS_MS); // the round that runs every ten minutes
    expect(entry("crm")).toBeUndefined();
    expect(entry("a")).toBeDefined();
    expect(otherDatabasesHeld()).toBe(0);
    // Named once more: read again.
    otherDatabase("my", "crm");
    expect(asks("crm")).toBe(2);
  });

  it("is checked for changes while scripts name it, as a tab's database is", async () => {
    otherDatabase("my", "crm");
    await settle();
    await vi.advanceTimersByTimeAsync(FRESHNESS_MS);
    checkFreshness(FRESHNESS_MS); // not named since: left alone
    expect(rpc.mock.calls.filter(([m]) => m === "meta.refresh")).toHaveLength(0);
    otherDatabase("my", "crm");
    checkFreshness(FRESHNESS_MS);
    expect(rpc).toHaveBeenCalledWith("meta.refresh", expect.objectContaining({ profileId: "my", database: "crm", full: false }));
  });

  // The review of C6 (2026-12-16): one UNION ALL over a hundred databases read and kept them all.
  it("holds a bounded number: one statement over a hundred databases reads those that fit, once", async () => {
    const all = Array.from({ length: 100 }, (_, i) => `db${i}`);
    const statement = () => all.forEach((db) => otherDatabase("my", db));
    for (let i = 0; i < 200; i++) { statement(); await vi.advanceTimersByTimeAsync(500); } // 100 s at one place
    expect(otherDatabasesHeld()).toBe(MAX_OTHER_DATABASES);
    expect(all.filter((db) => entry(db)).length).toBe(MAX_OTHER_DATABASES);
    expect(rpc.mock.calls.filter(([m]) => m === "meta.snapshot")).toHaveLength(MAX_OTHER_DATABASES); // none twice: no loop
    expect(otherDatabaseWaits("my", "db0")).toBeUndefined();
    expect(otherDatabaseWaits("my", "db99")).toBe("full");
    // Another statement, a little later: the least recently named one makes room.
    await vi.advanceTimersByTimeAsync(OTHER_BUSY_MS + 1);
    all.slice(1, MAX_OTHER_DATABASES).forEach((db) => otherDatabase("my", db));
    expect(otherDatabaseWaits("my", "crm")).toBeUndefined();
    otherDatabase("my", "crm");
    expect(entry("crm")).toBeDefined();
    expect(entry("db0")).toBeUndefined();
    expect(entry("db1")).toBeDefined();
    expect(otherDatabasesHeld()).toBe(MAX_OTHER_DATABASES);
  });

  it("a tab's database is never dropped to make room", async () => {
    for (let i = 0; i < MAX_OTHER_DATABASES; i++) { otherDatabase("my", `db${i}`); await settle(); }
    useTabs.setState({ tabs: { t: { id: "t", profileId: "my", database: "db0", sessionId: "s" } } } as never);
    await vi.advanceTimersByTimeAsync(OTHER_BUSY_MS + 1);
    otherDatabase("my", "crm");
    expect(entry("crm")).toBeDefined();
    expect(entry("db0")).toBeDefined();
    expect(entry("db1")).toBeUndefined();
  });

  /** How many reads (loads, retries, refreshes) run at once, at most, while `go` runs; each ends 50 ms after it started. */
  async function most(go: () => Promise<void>, end: (p: { database: string }, method: string) => void): Promise<number> {
    let running = 0, max = 0;
    rpc.mockReset();
    rpc.mockImplementation((method: string, p: { database: string }) => {
      max = Math.max(max, ++running);
      return new Promise((resolve, reject) => setTimeout(() => {
        running--;
        try { end(p, method); resolve(method === "meta.snapshot" ? snapshot(p.database) : { jobId: "j" }); } catch (e) { reject(e); }
      }, 50));
    });
    await go();
    return max;
  }

  it("retries two at a time, however many failed", async () => {
    const dbs = Array.from({ length: MAX_OTHER_DATABASES }, (_, i) => `db${i}`);
    rpc.mockRejectedValue(new Error("down"));
    for (const db of dbs) { otherDatabase("my", db); await settle(); }
    expect(dbs.every((db) => entry(db)?.status === "error")).toBe(true);
    await vi.advanceTimersByTimeAsync(RETRY_MS);
    const max = await most(async () => {
      for (let i = 0; i < 40; i++) { dbs.forEach((db) => otherDatabase("my", db)); await vi.advanceTimersByTimeAsync(25); }
    }, () => {});
    expect(max).toBe(MAX_OTHER_LOADS);
    expect(dbs.every((db) => entry(db)?.status === "fresh")).toBe(true);
  });

  it("the freshness round refreshes them two at a time, a tab's own database at once", async () => {
    const dbs = Array.from({ length: MAX_OTHER_DATABASES }, (_, i) => `db${i}`);
    for (const db of dbs) { otherDatabase("my", db); await settle(); }
    useTabs.setState({ tabs: { t: { id: "t", profileId: "my", database: "shop" } } } as never);
    await useSnapshots.getState().load("my", "shop");
    await vi.advanceTimersByTimeAsync(FRESHNESS_MS);
    dbs.forEach((db) => otherDatabase("my", db));
    const put = (database: string, o: object) => useSnapshots.setState((s) => ({ entries: { ...s.entries, [snapKey("my", database)]: { ...s.entries[snapKey("my", database)], ...o } } }));
    const max = await most(async () => {
      checkFreshness(FRESHNESS_MS);
      expect(rpc.mock.calls.map(([, p]) => p.database)).toEqual(["shop", "db0", "db1"]);
      await vi.advanceTimersByTimeAsync(2000);
    }, (p) => setTimeout(() => put(p.database, { status: "fresh" }), 0)); // meta.updated says it is done
    expect(max).toBe(MAX_OTHER_LOADS + 1);
    expect(rpc.mock.calls.filter(([m]) => m === "meta.refresh")).toHaveLength(dbs.length + 1);
  });

  it("a server that answers again gets the databases asked for whose retries ran out", async () => {
    const off = installSnapshotListeners();
    rpc.mockRejectedValue(new Error("down"));
    otherDatabase("my", "crm");
    for (let i = 0; i < 600; i++) { await vi.advanceTimersByTimeAsync(1000); otherDatabase("my", "crm"); }
    expect(asks("crm")).toBe(1 + MAX_RETRIES);
    connect("error");
    rpc.mockImplementation((_m: string, p: { database: string }) => Promise.resolve(snapshot(p.database)));
    connect();
    otherDatabase("my", "crm");
    await settle();
    expect(entry("crm")).toMatchObject({ status: "fresh" });
    off();
  });

  // Review round 2 (2026-12-16): the sidecar answers `empty` and starts no read while a saved profile has no session.
  it("a reconnect reads again what came back empty while the saved profile had no session", async () => {
    const off = installSnapshotListeners();
    rpc.mockImplementation((_m: string, p: { database: string }) => Promise.resolve(snapshot(p.database, { status: "empty", refreshedAt: null, objects: [] })));
    otherDatabase("my", "a"); otherDatabase("my", "b");
    await settle();
    expect(entry("a")?.status).toBe("empty");
    rpc.mockImplementation((_m: string, p: { database: string }) => Promise.resolve(snapshot(p.database)));
    connect("error");
    connect();
    for (const db of ["a", "b", "crm"]) { otherDatabase("my", db); await settle(); }
    for (const db of ["a", "b", "crm"]) expect(entry(db)).toMatchObject({ status: "fresh" });
    off();
  });

  it("a read whose end never came holds no place, and is asked for again, after a minute", async () => {
    rpc.mockImplementation((_m: string, p: { database: string }) => Promise.resolve(snapshot(p.database, { status: p.database === "a" ? "empty" : "refreshing", refreshedAt: null, objects: [] })));
    otherDatabase("my", "a"); otherDatabase("my", "b");
    await settle();
    expect(otherDatabaseWaits("my", "crm")).toBe("turn");
    rpc.mockImplementation((_m: string, p: { database: string }) => Promise.resolve(snapshot(p.database)));
    await vi.advanceTimersByTimeAsync(OTHER_READ_MS - 1);
    otherDatabase("my", "a");
    expect(asks("a")).toBe(1);
    await vi.advanceTimersByTimeAsync(1);
    expect(otherDatabaseWaits("my", "crm")).toBeUndefined();
    for (const db of ["crm", "a", "b"]) { otherDatabase("my", db); await settle(); }
    for (const db of ["a", "b", "crm"]) expect(entry(db)).toMatchObject({ status: "fresh" });
    expect(asks("a")).toBe(2);
  });

  it("another connection's databases make room, and never refuse this one's", async () => {
    useProfiles.setState({ profiles: [{ id: "my", engine: "mySql" }, { id: "two", engine: "mySql" }] as never });
    const server = (profileId: string) => ({ profileId, status: "connected", databases: [] });
    useConnections.setState({ disconnected: {}, order: ["my", "two"], servers: { my: server("my"), two: server("two") } } as never);
    for (let i = 0; i < MAX_OTHER_DATABASES; i++) { otherDatabase("my", `db${i}`); await settle(); }
    // All in use: this connection is full, the other is not.
    expect(otherDatabaseWaits("my", "crm")).toBe("full");
    expect(otherDatabaseWaits("two", "crm")).toBeUndefined();
    otherDatabase("two", "crm");
    await settle();
    expect(otherDatabasesHeld()).toBe(MAX_OTHER_DATABASES + 1);
    // No longer in use: the first connection's go, so the total comes down again.
    await vi.advanceTimersByTimeAsync(OTHER_BUSY_MS + 1);
    otherDatabase("two", "a"); await settle();
    otherDatabase("two", "b"); await settle();
    expect(otherDatabasesHeld()).toBe(MAX_OTHER_DATABASES);
    useSnapshots.getState().forget("two");
  });

  it("a statement's own databases are never dropped for one another", async () => {
    const dbs = Array.from({ length: MAX_OTHER_DATABASES }, (_, i) => `db${i}`);
    for (const db of dbs) { otherDatabase("my", db); await settle(); }
    await vi.advanceTimersByTimeAsync(OTHER_BUSY_MS + 1);
    // `FROM crm.t, db0.t …`: db0 is the one not asked for the longest, and this statement names it.
    const index = useSnapshots.getState().entries[snapKey("my", "db1")]!.index!;
    index.namesDatabases!(["crm", "db0"]);
    otherDatabase("my", "crm");
    expect(entry("db0")).toBeDefined();
    expect(entry("db1")).toBeUndefined();
  });

  it("goes with its connection", async () => {
    otherDatabase("my", "crm");
    await settle();
    useSnapshots.getState().forget("my");
    expect(entry("crm")).toBeUndefined();
    expect(otherDatabasesHeld()).toBe(0);
  });

  it("a file engine's index has no other databases", async () => {
    useProfiles.setState({ profiles: [{ id: "my", engine: "sqlite" } as never] });
    await useSnapshots.getState().load("my", "main");
    expect(entry("main")?.index?.otherDatabase).toBeUndefined();
  });
});

describe("another database sent by name (completion Phase 2 slice 7b)", () => {
  const byName = (database: string) => snapshot(database, { namesOnly: true, objects: [{ id: 1, schema: database, name: "t", kind: "table", detailCount: 1 }] });
  const column = { name: "region", type: "int", nullable: true, identity: false, computed: false, pk: false, ordinal: 1 };
  beforeEach(() => {
    rpc.mockImplementation((m: string, p: { database: string }) => Promise.resolve(m === "meta.snapshot" ? byName(p.database) : m === "meta.objects" ? [{ id: 1, schema: p.database, name: "t", kind: "table", columns: [column] }] : []));
  });

  it("its tables' columns are read from that database, into its own entry", async () => {
    otherDatabase("my", "crm");
    await settle();
    const other = otherDatabaseOf("my");
    const crm = other("crm")!;
    crm.details!.want([crm.objects[0]]);
    await vi.advanceTimersByTimeAsync(1);
    expect(rpc).toHaveBeenCalledWith("meta.objects", { profileId: "my", database: "crm", ids: [1] });
    expect(other("crm")!.objects[0].columns).toEqual([column]);
    expect(other("crm")).not.toBe(crm); // an open list looks again
    expect(otherDatabasesHeld()).toBe(1);
  });

  it("dropped for another one, its reads end and nothing of them stays", async () => {
    otherDatabase("my", "crm");
    await settle();
    const crm = otherDatabaseOf("my")("crm")!;
    rpc.mockImplementation((m: string, p: { database: string }) => (m === "meta.objects" ? new Promise(() => {}) : Promise.resolve(byName(p.database))));
    const read = crm.details!.load([crm.objects[0]]);
    await vi.advanceTimersByTimeAsync(1);
    dropIdleDatabases(Date.now() + OTHER_IDLE_MS + 1);
    expect(entry("crm")).toBeUndefined();
    expect(await read).toMatch(/connection/);
    expect(detailsHeld(snapKey("my", "crm"))).toEqual({ asked: 0, detailed: 0 });
    await vi.advanceTimersByTimeAsync(60_000); // the read's limit
    expect(entry("crm")).toBeUndefined();
  });
});
