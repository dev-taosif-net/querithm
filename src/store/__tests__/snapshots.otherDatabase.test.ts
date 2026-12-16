// Completion Phase 2 slice C6: the schema of another database a script names. Read once, only on a server with an open
// session, a few at a time, retried with growing waits, and dropped when nobody asks for it any more.
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { SchemaSnapshot } from "../../ipc/contract";
import { useConnections } from "../connections";
import { useProfiles } from "../profiles";
import { checkFreshness, dropIdleDatabases, FRESHNESS_MS, MAX_OTHER_LOADS, MAX_RETRIES, OTHER_IDLE_MS, otherDatabase, otherDatabaseOf, otherDatabasesHeld, RETRY_MS, snapKey, useSnapshots } from "../snapshots";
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
