import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

const rpc = vi.fn();
vi.mock("../../ipc/client", () => ({ rpc: (...a: unknown[]) => rpc(...a) }));
const U = await import("../usage");

const DAY = 24 * 3600 * 1000;

describe("completion usage", () => {
  beforeEach(() => { U.resetUsage(); rpc.mockReset(); });
  afterEach(() => vi.useRealTimers());

  it("loads a database's history once and ranks recent, frequent items higher", async () => {
    const now = 100 * DAY;
    rpc.mockResolvedValue([
      { item: "orders", uses: 4, lastUsedAt: now - DAY },
      { item: "customers", uses: 4, lastUsedAt: now - 60 * DAY },
    ]);
    U.usageScores("p", "db", now);
    await Promise.resolve(); await Promise.resolve(); await new Promise((r) => setTimeout(r, 0));
    const s = U.usageScores("p", "db", now);
    expect(rpc).toHaveBeenCalledTimes(1);
    expect(rpc).toHaveBeenCalledWith("lang.usage.list", { profileId: "p", database: "db" });
    expect(s.get("orders")!).toBeGreaterThan(s.get("customers")!);
    expect(U.usageScores("p", "other", now)).not.toBe(s); // per database
  });

  it("an old favourite used once more adds one use, not its whole lifetime count (audit low item)", async () => {
    const now = 400 * DAY;
    rpc.mockResolvedValue([
      // 50 uses a year ago: the sidecar's score has decayed to next to nothing since.
      { item: "old", uses: 50, lastUsedAt: now - 365 * DAY, score: 50 },
      { item: "lately", uses: 2, lastUsedAt: now - DAY, score: 2 },
    ]);
    U.usageScores("p", "db", now);
    await Promise.resolve(); await Promise.resolve(); await new Promise((r) => setTimeout(r, 0));
    U.recordUsage("old", "p", "db", now);
    const s = U.usageScores("p", "db", now);
    // Before: 10 x 51 uses at full weight = 510 against 19 for the item used twice yesterday.
    expect(s.get("old")).toBe(10);
    expect(s.get("lately")!).toBeGreaterThan(s.get("old")!);
    expect(U.decayed(4, 0, U.HALF_LIFE_MS)).toBe(2);
  });

  it("uses batched while the list is loading are written after it, never counted twice (Gemini review)", async () => {
    const now = 100 * DAY;
    let release!: (v: unknown) => void;
    const calls: string[] = [];
    rpc.mockImplementation((method: string) => {
      calls.push(method);
      if (method === "lang.usage.list") return new Promise((r) => { release = r; });
      return Promise.resolve();
    });
    U.recordUsage("orders", "p", "db", now); // starts the list, which is still in flight
    const flushed = U.flushUsage();
    await Promise.resolve(); await Promise.resolve();
    expect(calls).toEqual(["lang.usage.list"]); // the write waits for the list
    release([{ item: "orders", uses: 3, lastUsedAt: now, score: 3 }]);
    await flushed;
    expect(calls).toEqual(["lang.usage.list", "lang.usage.record"]);
    // 3 stored + 1 counted here, once.
    expect(U.usageScores("p", "db", now).get("orders")).toBe(40);
  });

  it("scores decay on in a tab left open: built again after an hour (Gemini review)", async () => {
    const now = 100 * DAY;
    rpc.mockResolvedValue([{ item: "orders", uses: 4, lastUsedAt: now, score: 4 }]);
    U.usageScores("p", "db", now);
    await Promise.resolve(); await Promise.resolve(); await new Promise((r) => setTimeout(r, 0));
    expect(U.usageScores("p", "db", now).get("orders")).toBe(40);
    expect(U.usageScores("p", "db", now + 14 * DAY).get("orders")).toBe(20);
  });

  it("a score that is not a finite number reads as the count", async () => {
    const now = 100 * DAY;
    rpc.mockResolvedValue([{ item: "orders", uses: 2, lastUsedAt: now, score: Number.NaN }]);
    U.usageScores("p", "db", now);
    await Promise.resolve(); await Promise.resolve(); await new Promise((r) => setTimeout(r, 0));
    expect(U.usageScores("p", "db", now).get("orders")).toBe(20);
  });

  it("a row from an older sidecar without a score ranks by its count", async () => {
    const now = 100 * DAY;
    rpc.mockResolvedValue([{ item: "orders", uses: 3, lastUsedAt: now }]);
    U.usageScores("p", "db", now);
    await Promise.resolve(); await Promise.resolve(); await new Promise((r) => setTimeout(r, 0));
    expect(U.usageScores("p", "db", now).get("orders")).toBe(30);
  });

  it("counts an accepted item at once and writes uses in one batch", async () => {
    vi.useFakeTimers();
    rpc.mockResolvedValue([]);
    U.recordUsage("Orders", "p", "db");
    U.recordUsage("orders", "p", "db");
    U.recordUsage("Customers", "p", "db");
    expect(U.usageScores("p", "db").get("orders")).toBeGreaterThan(U.usageScores("p", "db").get("customers")!);
    await vi.advanceTimersByTimeAsync(1600);
    const writes = rpc.mock.calls.filter((c) => c[0] === "lang.usage.record");
    expect(writes).toEqual([["lang.usage.record", { profileId: "p", database: "db", items: ["orders", "customers"] }]]);
  });

  it("without a connection counts for this session only and writes nothing", async () => {
    vi.useFakeTimers();
    U.recordUsage("orders");
    expect(U.usageScores(undefined, undefined).get("orders")).toBeGreaterThan(0);
    await vi.advanceTimersByTimeAsync(2000);
    expect(rpc).not.toHaveBeenCalled();
  });

  it("a sidecar that is down leaves ranking working", async () => {
    rpc.mockRejectedValue(new Error("down"));
    U.recordUsage("orders", "p", "db");
    await new Promise((r) => setTimeout(r, 0));
    expect(U.usageScores("p", "db").get("orders")).toBeGreaterThan(0);
    await expect(U.flushUsage()).resolves.toBeUndefined();
  });

  it("a list that never answers holds a flush for a bounded time only, and its uses are not counted twice later", async () => {
    vi.useFakeTimers();
    const now = 100 * DAY;
    let release!: (v: unknown) => void;
    const calls: string[] = [];
    rpc.mockImplementation((method: string) => {
      calls.push(method);
      if (method === "lang.usage.list") return new Promise((r) => { release = r; });
      return Promise.resolve();
    });
    U.recordUsage("orders", "p", "db", now);
    const flushed = U.flushUsage();
    await vi.advanceTimersByTimeAsync(U.LIST_WAIT_MS - 1);
    expect(calls).toEqual(["lang.usage.list"]);
    await vi.advanceTimersByTimeAsync(1);
    await flushed;
    expect(calls).toEqual(["lang.usage.list", "lang.usage.record"]);
    // The list answers late and already holds the write: 3 stored (2 + the one written early) + 0, not 3 + 1.
    release([{ item: "orders", uses: 3, lastUsedAt: now, score: 3 }]);
    await vi.advanceTimersByTimeAsync(0);
    expect(U.usageScores("p", "db", now).get("orders")).toBe(30);
  });

  it("uses batched at quit are written at once, even while the database's list is in flight", async () => {
    const calls: string[] = [];
    rpc.mockImplementation((method: string) => {
      calls.push(method);
      return method === "lang.usage.list" ? new Promise(() => {}) : Promise.resolve();
    });
    U.recordUsage("orders", "p", "db");
    await new Promise((r) => setTimeout(r, 0));
    expect(calls).toEqual(["lang.usage.list"]); // in flight, never answers
    void U.flushUsage({ atQuit: true });
    // Sent before anything awaits: the window may be gone by the next tick.
    expect(calls).toEqual(["lang.usage.list", "lang.usage.record"]);
  });

  it("uses a flush still holds while it waits for the list are sent at quit, once", async () => {
    vi.useFakeTimers();
    const recorded: string[][] = [];
    rpc.mockImplementation((method: string, p: { items?: string[] }) => {
      if (method === "lang.usage.record") recorded.push(p.items!);
      return method === "lang.usage.list" ? new Promise(() => {}) : Promise.resolve();
    });
    U.recordUsage("orders", "p", "db");
    const flushed = U.flushUsage(); // takes the batch and waits
    U.recordUsage("items", "p", "db");
    void U.flushUsage({ atQuit: true });
    expect(recorded.flat().sort()).toEqual(["items", "orders"]);
    await vi.advanceTimersByTimeAsync(U.LIST_WAIT_MS);
    await flushed;
    expect(recorded.flat()).toHaveLength(2);
  });

  it("one database's slow list does not hold another's write", async () => {
    vi.useFakeTimers();
    const recorded: string[] = [];
    rpc.mockImplementation((method: string, p: { database: string }) => {
      if (method === "lang.usage.record") recorded.push(p.database);
      return method === "lang.usage.list" ? (p.database === "slow" ? new Promise(() => {}) : Promise.resolve([])) : Promise.resolve();
    });
    U.recordUsage("a", "p", "slow");
    U.recordUsage("b", "p", "quick");
    void U.flushUsage();
    await vi.advanceTimersByTimeAsync(10);
    expect(recorded).toEqual(["quick"]);
  });

  it("forgetUsage drops only the named profile, not another whose id starts with it", () => {
    rpc.mockResolvedValue([]);
    U.usageScores("a", "db");
    U.usageScores("ab", "db");
    expect(U.usageDbCount()).toBe(2);
    U.forgetUsage("a");
    expect(U.usageDbCount()).toBe(1);
  });

  it("L2: forgetUsage drops a profile's rankings from memory but still writes its batched uses", async () => {
    vi.useFakeTimers();
    rpc.mockResolvedValue([]);
    U.recordUsage("orders", "p", "db");
    U.usageScores("q", "db");
    expect(U.usageDbCount()).toBe(2);
    U.forgetUsage("p");
    expect(U.usageDbCount()).toBe(1);
    await U.flushUsage();
    expect(rpc).toHaveBeenCalledWith("lang.usage.record", { profileId: "p", database: "db", items: ["orders"] });
  });
});
