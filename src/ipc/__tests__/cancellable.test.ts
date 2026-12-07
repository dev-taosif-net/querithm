import { afterEach, describe, expect, it, vi } from "vitest";

const h = vi.hoisted(() => ({ rpc: vi.fn() }));
vi.mock("../client", () => ({ rpc: (...a: unknown[]) => h.rpc(...a) }));

import { abortable, CallCancelled, CallTimedOut, cancellableRpc, isCancelled, META_CALL_LIMIT_MS, newCancelId } from "../cancellable";

afterEach(() => {
  vi.useRealTimers();
  h.rpc.mockReset();
});

/** A call that never answers (a hung server or engine), and one the test answers later. */
const never = () => new Promise<never>(() => {});
function later<T>() {
  let resolve!: (v: T) => void;
  const promise = new Promise<T>((r) => (resolve = r));
  return { promise, resolve };
}

describe("abortable", () => {
  it("passes the answer through when nothing stops it", async () => {
    const ctl = new AbortController();
    await expect(abortable(async () => 7, { signal: ctl.signal, timeoutMs: 1000 })).resolves.toBe(7);
  });

  it("ends a call that never answers as soon as the signal aborts, and runs onAbort once", async () => {
    const ctl = new AbortController();
    const onAbort = vi.fn();
    const p = abortable(never, { signal: ctl.signal, onAbort });
    ctl.abort();
    ctl.abort();
    await expect(p).rejects.toBeInstanceOf(CallCancelled);
    expect(onAbort).toHaveBeenCalledTimes(1);
  });

  it("does not start the call when the signal already aborted", async () => {
    const start = vi.fn(never);
    const ctl = new AbortController();
    ctl.abort();
    await expect(abortable(start, { signal: ctl.signal })).rejects.toBeInstanceOf(CallCancelled);
    expect(start).not.toHaveBeenCalled();
  });

  it("ends a call that never answers at its time limit", async () => {
    vi.useFakeTimers();
    const onAbort = vi.fn();
    const p = abortable(never, { timeoutMs: 5000, onAbort });
    const settled = expect(p).rejects.toBeInstanceOf(CallTimedOut);
    await vi.advanceTimersByTimeAsync(4999);
    expect(onAbort).not.toHaveBeenCalled();
    await vi.advanceTimersByTimeAsync(1);
    await settled;
    expect(onAbort).toHaveBeenCalledTimes(1);
  });

  it("hands an answer that comes after the wait ended to onLate (a session opened after Cancel is closed)", async () => {
    const l = later<string>();
    const ctl = new AbortController();
    const onLate = vi.fn();
    const p = abortable(() => l.promise, { signal: ctl.signal, onLate });
    ctl.abort();
    await expect(p).rejects.toBeInstanceOf(CallCancelled);
    l.resolve("s-late");
    await Promise.resolve();
    await Promise.resolve();
    expect(onLate).toHaveBeenCalledWith("s-late");
  });

  it("a failure after the wait ended is dropped, never an unhandled rejection", async () => {
    let fail!: (e: unknown) => void;
    const ctl = new AbortController();
    const p = abortable(() => new Promise((_, rej) => (fail = rej)), { signal: ctl.signal });
    ctl.abort();
    await expect(p).rejects.toBeInstanceOf(CallCancelled);
    fail(new Error("late"));
    await Promise.resolve();
  });

  it("isCancelled tells a cancel from a failure", () => {
    expect(isCancelled(new CallCancelled())).toBe(true);
    expect(isCancelled(new CallTimedOut(1000))).toBe(false);
    expect(isCancelled(new Error("x"))).toBe(false);
  });
});

describe("cancellableRpc (meta.script / meta.definition / meta.dependencies / meta.rowCounts)", () => {
  it("sends a cancelId with the call, and meta.cancel with the same id when the user cancels a call that never answers", async () => {
    h.rpc.mockImplementation((m: string) => (m === "meta.cancel" ? Promise.resolve({ cancelled: true }) : never()));
    const ctl = new AbortController();
    const p = cancellableRpc("meta.script", { sessionId: "s", object: { name: "t", kind: "table" } as never, kind: "create", withBody: false }, ctl.signal);
    ctl.abort();
    await expect(p).rejects.toBeInstanceOf(CallCancelled);
    const [[m, params], [cancel, cancelParams]] = h.rpc.mock.calls as [string, Record<string, unknown>][];
    expect(m).toBe("meta.script");
    expect(params.cancelId).toMatch(/^[A-Za-z0-9_-]{1,64}$/);
    expect(cancel).toBe("meta.cancel");
    expect(cancelParams).toEqual({ cancelId: params.cancelId });
  });

  it("a meta.cancel that fails (engine restarting) is ignored", async () => {
    h.rpc.mockImplementation((m: string) => (m === "meta.cancel" ? Promise.reject(new Error("down")) : never()));
    const ctl = new AbortController();
    const p = cancellableRpc("meta.rowCounts", { sessionId: "s", objectIds: [1] }, ctl.signal);
    ctl.abort();
    await expect(p).rejects.toBeInstanceOf(CallCancelled);
  });

  it("ends at the per-call limit when the background service never answers, and tells it to stop", async () => {
    vi.useFakeTimers();
    h.rpc.mockImplementation((m: string) => (m === "meta.cancel" ? Promise.resolve({ cancelled: true }) : never()));
    const p = cancellableRpc("meta.definition", { sessionId: "s", object: { name: "v", kind: "view" } as never });
    const settled = expect(p).rejects.toThrow(/did not answer within 90 s/);
    await vi.advanceTimersByTimeAsync(META_CALL_LIMIT_MS);
    await settled;
    expect(h.rpc.mock.calls.map((c) => c[0])).toEqual(["meta.definition", "meta.cancel"]);
  });

  it("ids are unique and within what the sidecar accepts", () => {
    const ids = new Set(Array.from({ length: 1000 }, newCancelId));
    expect(ids.size).toBe(1000);
    for (const id of ids) expect(id).toMatch(/^[A-Za-z0-9_-]{1,64}$/);
  });
});
