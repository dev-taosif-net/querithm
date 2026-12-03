// @vitest-environment jsdom
import { act, cleanup, render, screen } from "@testing-library/react";
import { afterEach, describe, expect, it } from "vitest";
import { busySource, isBusy, resetBusy, trackBusy, useBusy, whenDone } from "../busy";
import { BusyStatus } from "../BusyStatus";

function deferred<T>() {
  let resolve!: (v: T) => void;
  let reject!: (e: unknown) => void;
  const promise = new Promise<T>((res, rej) => {
    resolve = res;
    reject = rej;
  });
  return { promise, resolve, reject };
}

afterEach(() => {
  cleanup();
  resetBusy();
});

describe("trackBusy (plans/2026-12-03-busy-feedback.md)", () => {
  it("shows an entry while the work runs and removes it when it ends", async () => {
    const d = deferred<number>();
    const p = trackBusy("k", "Scripting CREATE Orders…", () => d.promise, { short: "Scripting…", source: "src" });
    expect(isBusy("k")).toBe(true);
    expect(useBusy.getState().entries).toMatchObject([{ key: "k", label: "Scripting CREATE Orders…", short: "Scripting…", sources: ["src"] }]);
    d.resolve(7);
    await expect(p).resolves.toBe(7);
    expect(isBusy("k")).toBe(false);
    expect(useBusy.getState().entries).toEqual([]);
  });

  it("a second call with the same key joins the first: the work runs once (no second tab, no second run)", async () => {
    const d = deferred<string>();
    let calls = 0;
    const work = () => {
      calls++;
      return d.promise;
    };
    const a = trackBusy("same", "x", work);
    const b = trackBusy("same", "x", work);
    expect(calls).toBe(1);
    expect(useBusy.getState().entries).toHaveLength(1);
    d.resolve("done");
    expect(await a).toBe("done");
    expect(await b).toBe("done");
    // Once it ended, the same key runs again.
    await trackBusy("same", "x", async () => "again");
    expect(calls).toBe(1);
  });

  it("a failing action clears its entry and passes the error on (rejected or thrown before its first await)", async () => {
    await expect(trackBusy("a", "x", () => Promise.reject(new Error("boom")))).rejects.toThrow("boom");
    await expect(trackBusy("b", "x", () => { throw new Error("sync"); })).rejects.toThrow("sync");
    expect(useBusy.getState().entries).toEqual([]);
    expect(isBusy("a") || isBusy("b")).toBe(false);
  });

  it("different keys run side by side; the store changes only when one starts or ends", async () => {
    const d1 = deferred<void>();
    const d2 = deferred<void>();
    let writes = 0;
    const off = useBusy.subscribe(() => writes++);
    const p1 = trackBusy("one", "First…", () => d1.promise);
    const p2 = trackBusy("two", "Second…", () => d2.promise);
    expect(useBusy.getState().entries.map((e) => e.key)).toEqual(["one", "two"]);
    d1.resolve();
    d2.resolve();
    await Promise.all([p1, p2]);
    off();
    expect(writes).toBe(4);
  });

  it("source keys tell objects of the same name in other databases, schemas and kinds apart", () => {
    const a = busySource.object("p1", "db1", { schema: "dbo", name: "Orders", kind: "table" });
    expect(a).not.toBe(busySource.object("p1", "db2", { schema: "dbo", name: "Orders", kind: "table" }));
    expect(a).not.toBe(busySource.object("p1", "db1", { schema: "sales", name: "Orders", kind: "table" }));
    expect(a).not.toBe(busySource.object("p1", "db1", { schema: "dbo", name: "Orders", kind: "view" }));
    // SQLite and Oracle packages have no schema / the same name for body and specification.
    expect(busySource.object("p1", "main", { schema: null, name: "t", kind: "table" })).toBe(busySource.object("p1", "main", { name: "t", kind: "table" }));
    expect(busySource.object("p1", "db", { schema: "APP", name: "PKG", kind: "package" })).not.toBe(busySource.object("p1", "db", { schema: "APP", name: "PKG", kind: "packageBody" }));
    expect(busySource.tab("t1")).not.toBe(busySource.session("t1"));
  });
});

describe("whenDone", () => {
  it("is true at once when nothing runs, true when the action ends (either way), false at the limit", async () => {
    expect(await whenDone("idle", 10)).toBe(true);
    const ok = deferred<void>();
    void trackBusy("ok", "x", () => ok.promise);
    const waitOk = whenDone("ok", 1000);
    ok.resolve();
    expect(await waitOk).toBe(true);
    const bad = deferred<void>();
    trackBusy("bad", "x", () => bad.promise).catch(() => {});
    const waitBad = whenDone("bad", 1000);
    bad.reject(new Error("refused"));
    expect(await waitBad).toBe(true);
    void trackBusy("hung", "x", () => new Promise<void>(() => {}));
    expect(await whenDone("hung", 20)).toBe(false);
  });
});

describe("trackBusy joins from inside its own work", () => {
  it("a call with the same key made while the work starts joins it (registered before the work runs)", async () => {
    let inner: Promise<number> | undefined;
    let calls = 0;
    const outer = trackBusy("re", "x", async () => {
      calls++;
      inner = trackBusy("re", "x", async () => {
        calls++;
        return 2;
      });
      return 1;
    });
    expect(await outer).toBe(1);
    expect(await inner).toBe(1);
    expect(calls).toBe(1);
  });
});

describe("BusyStatus (status bar)", () => {
  it("is empty while nothing runs; shows the oldest action and how many more run", async () => {
    const { container } = render(<BusyStatus />);
    expect(container.textContent).toBe("");
    const d1 = deferred<void>();
    const d2 = deferred<void>();
    let p1!: Promise<void>, p2!: Promise<void>;
    act(() => {
      p1 = trackBusy("one", "Scripting CREATE Orders…", () => d1.promise);
      p2 = trackBusy("two", "Counting rows in dbo.T…", () => d2.promise);
    });
    // Nothing for the first 180 ms: a quick action takes no room and is not spoken.
    expect(screen.getByRole("status").textContent).toBe("");
    expect(container.querySelector("[data-q-busy-status]")).toBeNull();
    await act(() => new Promise((r) => setTimeout(r, 200)));
    expect(screen.getByRole("status").textContent).toBe("Scripting CREATE Orders…");
    expect(container.textContent).toContain("+1 more");
    await act(async () => {
      d1.resolve();
      await p1;
    });
    expect(screen.getByRole("status").textContent).toBe("Counting rows in dbo.T…");
    expect(container.textContent).not.toContain("more");
    await act(async () => {
      d2.resolve();
      await p2;
    });
    expect(container.textContent).toBe("");
  });
});
