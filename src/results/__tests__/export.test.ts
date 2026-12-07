import { beforeEach, describe, expect, it, vi } from "vitest";

const { saveChunks, saved, toast, flags, workers } = vi.hoisted(() => {
  const saved: { name: string; bytes: number[]; filter: unknown }[] = [];
  return {
    saved,
    // As the real one: null (dialog cancelled) pulls nothing; otherwise every part is pulled inside `work`.
    saveChunks: vi.fn(async (name: string, next: () => Promise<Uint8Array | null>, filter: unknown, work: <T>(f: () => Promise<T>) => Promise<T>) => {
      if (cancelNext.value) {
        cancelNext.value = false;
        return null;
      }
      const bytes: number[] = [];
      await work(async () => {
        for (let c = await next(); c; c = await next()) bytes.push(...c);
      });
      saved.push({ name, bytes, filter });
      return "/tmp/out.csv" as string | null;
    }),
    toast: vi.fn(),
    flags: { isTauri: true },
    workers: [] as { posted: unknown[]; terminated: boolean }[],
  };
});
const cancelNext = vi.hoisted(() => ({ value: false }));
vi.mock("../../app/saveBytes", () => ({ saveChunks }));
vi.mock("../../store/ui", () => ({ toast }));
vi.mock("../../ipc/transport", () => ({ get isTauri() { return flags.isTauri; } }));
vi.mock("../export.worker?worker", () => ({
  default: class {
    posted: unknown[] = [];
    terminated = false;
    onmessage: ((e: { data: unknown }) => void) | null = null;
    onerror: ((e: { message: string }) => void) | null = null;
    onmessageerror: (() => void) | null = null;
    constructor() {
      workers.push(this as never);
    }
    mode = "";
    sent = 0;
    // The pull protocol: the request, then "next" per part; two parts, then done.
    postMessage(m: unknown) {
      this.posted.push(m);
      if (m !== "next") {
        this.mode = (m as { sheetName?: string }).sheetName ?? "";
        if (this.mode === "syncThrow") throw new Error("clone failed");
        return;
      }
      queueMicrotask(() => {
        if (this.mode === "boom") this.onmessage?.({ data: { error: "xlsx exploded" } });
        else if (this.mode === "crash") this.onerror?.({ message: "worker crashed" });
        else if (this.mode === "emptyCrash") this.onerror?.({ message: "" });
        else if (this.mode === "msgErr") this.onmessageerror?.();
        else if (this.sent < 2) this.onmessage?.({ data: { chunk: this.sent++ === 0 ? new Uint8Array([1, 2]) : new Uint8Array([3]) } });
        else this.onmessage?.({ data: { done: true } });
      });
    }
    terminate() {
      this.terminated = true;
    }
  },
}));

import { exportFormats, exportResultSet } from "../export";
import { ArrowResultSet } from "../model";
import { ordersSet } from "./fixtures";

beforeEach(() => {
  saveChunks.mockClear();
  saved.length = 0;
  cancelNext.value = false;
  toast.mockClear();
  workers.length = 0;
  flags.isTauri = true;
});

describe("exportFormats", () => {
  it("offers xlsx, csv, tsv and json with mime types", () => {
    expect(exportFormats.map((f) => f.format)).toEqual(["xlsx", "csv", "tsv", "json"]);
    expect(exportFormats.find((f) => f.format === "csv")!.mime).toBe("text/csv");
  });
});

describe("exportResultSet", () => {
  it("does nothing for a result set without batches", async () => {
    await exportResultSet(new ArrowResultSet(0), "csv", "x");
    expect(workers).toHaveLength(0);
    expect(saveChunks).not.toHaveBeenCalled();
  });

  it("sends one IPC buffer per batch to the worker, saves the parts it pulls and toasts in the app", async () => {
    const rs = ordersSet();
    await exportResultSet(rs, "csv", "orders-result1");
    expect(workers[0].posted).toEqual([expect.objectContaining({ format: "csv" }), "next", "next", "next"]);
    const msg = workers[0].posted[0] as { format: string; batches: ArrayBuffer[]; sheetName: string };
    expect(msg.format).toBe("csv");
    expect(msg.batches).toHaveLength(1);
    expect(msg.batches[0].byteLength).toBeGreaterThan(0);
    expect(workers[0].terminated).toBe(true);
    expect(saved).toEqual([{ name: "orders-result1.csv", bytes: [1, 2, 3], filter: { name: "CSV", extension: "csv", mime: "text/csv" } }]);
    expect(toast).toHaveBeenCalledWith("success", "Exported 3 rows to /tmp/out.csv");
  });

  it("stays quiet in the browser or when the save dialog was cancelled", async () => {
    flags.isTauri = false;
    await exportResultSet(ordersSet(), "json", "n");
    expect(toast).not.toHaveBeenCalled();
    flags.isTauri = true;
    cancelNext.value = true;
    workers.length = 0;
    await exportResultSet(ordersSet(), "tsv", "n");
    expect(toast).not.toHaveBeenCalled();
    expect(workers).toHaveLength(0); // a cancelled dialog formats nothing: the worker starts on the first pull
  });

  it("two tabs with the same title export their own rows; the same set clicked twice builds once (busy feedback)", async () => {
    // Regression: the busy key was the tab title, so tab B's export joined tab A's and saved A's rows.
    const a = ordersSet();
    const b = ordersSet();
    await Promise.all([exportResultSet(a, "csv", "SELECT Orders-result1"), exportResultSet(b, "csv", "SELECT Orders-result1")]);
    expect(workers).toHaveLength(2);
    expect(saveChunks).toHaveBeenCalledTimes(2);
    workers.length = 0;
    saveChunks.mockClear();
    await Promise.all([exportResultSet(a, "csv", "x"), exportResultSet(a, "csv", "x")]);
    expect(workers).toHaveLength(1);
    expect(saveChunks).toHaveBeenCalledTimes(1);
    // Another format of the same set is another export.
    await Promise.all([exportResultSet(a, "csv", "x"), exportResultSet(a, "json", "x")]);
    expect(workers).toHaveLength(3);
  });

  it("worker error replies, crashes, message errors and sync postMessage errors reject and terminate the worker", async () => {
    await expect(exportResultSet(ordersSet(), "xlsx", "boom")).rejects.toThrow("xlsx exploded");
    expect(workers[0].terminated).toBe(true);
    await expect(exportResultSet(ordersSet(), "xlsx", "crash")).rejects.toThrow("worker crashed");
    expect(workers[1].terminated).toBe(true);
    await expect(exportResultSet(ordersSet(), "xlsx", "emptyCrash")).rejects.toThrow("The export worker failed.");
    expect(workers[2].terminated).toBe(true);
    await expect(exportResultSet(ordersSet(), "xlsx", "msgErr")).rejects.toThrow("unreadable message");
    expect(workers[3].terminated).toBe(true);
    await expect(exportResultSet(ordersSet(), "xlsx", "syncThrow")).rejects.toThrow("clone failed");
    expect(workers[4].terminated).toBe(true);
    expect(saved).toEqual([]);
  });
});
