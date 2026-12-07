// @vitest-environment jsdom
import { act, cleanup, fireEvent, render, screen } from "@testing-library/react";
import { afterEach, describe, expect, it } from "vitest";
import { busySource, cancelBusy, dropBusyFrom, isBusy, resetBusy, trackBusy, useBusy, whenDone } from "../busy";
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

describe("Cancel and closed tabs (OPEN-ITEMS: no Cancel for a slow Script as / Modify / Count rows)", () => {
  it("cancelBusy aborts the work's signal, removes the entry at once and lets the next click start afresh", async () => {
    let signal!: AbortSignal;
    const never = new Promise<void>(() => {});
    const p = trackBusy("script", "Scripting…", (s) => {
      signal = s;
      return never;
    }, { cancellable: true });
    void p;
    const id = useBusy.getState().entries[0].id;
    expect(useBusy.getState().entries[0].cancellable).toBe(true);
    expect(cancelBusy(id)).toBe(true);
    expect(signal.aborted).toBe(true);
    expect(useBusy.getState().entries).toEqual([]);
    expect(isBusy("script")).toBe(false);
    let again = 0;
    await trackBusy("script", "Scripting…", async () => void again++, { cancellable: true });
    expect(again).toBe(1);
    expect(cancelBusy(id)).toBe(false); // already gone
  });

  it("an action that is not cancellable cannot be cancelled", () => {
    void trackBusy("commit", "Committing…", () => new Promise(() => {}));
    expect(cancelBusy(useBusy.getState().entries[0].id)).toBe(false);
    expect(useBusy.getState().entries).toHaveLength(1);
  });

  it("closing a tab drops its status items: cancellable ones stop, the others only leave the bar and still end as they would", async () => {
    const commit = deferred<string>();
    let connecting!: AbortSignal;
    const c = trackBusy("connect", "Connecting to Sales…", (s) => {
      connecting = s;
      return new Promise<void>(() => {});
    }, { cancellable: true, source: [busySource.tab("t1"), busySource.session("t1")] });
    void c;
    const tx = trackBusy("tx", "Committing…", () => commit.promise, { source: busySource.tab("t1") });
    void trackBusy("other", "Scripting…", () => new Promise(() => {}), { cancellable: true, source: busySource.tab("t2") });

    dropBusyFrom(busySource.tab("t1"));

    expect(connecting.aborted).toBe(true);
    expect(useBusy.getState().entries.map((e) => e.key)).toEqual(["other"]);
    expect(isBusy("tx")).toBe(true); // a COMMIT is never cut short: it is only off the bar
    commit.resolve("done");
    expect(await tx).toBe("done");
    expect(isBusy("tx")).toBe(false);
  });

  it("the status item offers Cancel for a cancellable action and shows it before an older one that cannot be cancelled", async () => {
    let signal!: AbortSignal;
    render(<BusyStatus />);
    act(() => {
      void trackBusy("trace", "Starting trace…", () => new Promise(() => {}));
      void trackBusy("count", "Counting rows in dbo.T…", (s) => {
        signal = s;
        return new Promise(() => {});
      }, { cancellable: true });
    });
    await act(() => new Promise((r) => setTimeout(r, 200)));
    expect(screen.getByRole("status").textContent).toBe("Counting rows in dbo.T…");
    fireEvent.click(screen.getByRole("button", { name: "Cancel: Counting rows in dbo.T…" }));
    expect(signal.aborted).toBe(true);
    // The trace start is left: shown now, with no Cancel.
    expect(screen.getByRole("status").textContent).toBe("Starting trace…");
    expect(screen.queryByRole("button", { name: /^Cancel/ })).toBeNull();
  });
});
