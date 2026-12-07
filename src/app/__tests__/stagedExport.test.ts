// @vitest-environment jsdom
import { beforeEach, describe, expect, it, vi } from "vitest";

const h = vi.hoisted(() => ({
  rpc: vi.fn(),
  save: vi.fn(),
  write: vi.fn(async (..._a: unknown[]) => {}),
  order: [] as string[],
}));
vi.mock("../../ipc/transport", () => ({ isTauri: true }));
vi.mock("../../ipc/client", () => ({ rpc: (...a: unknown[]) => h.rpc(...a) }));
vi.mock("@tauri-apps/plugin-dialog", () => ({ save: (...a: unknown[]) => (h.order.push("dialog"), h.save(...a)) }));
vi.mock("@tauri-apps/plugin-fs", () => ({ writeFile: (...a: unknown[]) => h.write(...a) }));

const { saveStaged, stagedChunks } = await import("../stagedExport");

const part = (text: string, next: number, done: boolean) => ({ data: btoa(text), next, done });
const filter = { name: "JSON", extension: "json", mime: "application/json" };

beforeEach(() => {
  h.rpc.mockReset();
  h.save.mockReset();
  h.write.mockClear();
  h.order.length = 0;
});

// Memory audit 2026-11-27 N-S7: a staged export reaches the picked file a part at a time; neither side holds it whole.
describe("staged exports", () => {
  it("reads parts by offset until done, decoding each", async () => {
    h.rpc.mockResolvedValueOnce(part("ab", 2, false)).mockResolvedValueOnce(part("c", 3, true));
    const next = stagedChunks("/d/exports/x.json");
    expect(new TextDecoder().decode((await next())!)).toBe("ab");
    expect(new TextDecoder().decode((await next())!)).toBe("c");
    expect(await next()).toBeNull();
    expect(h.rpc.mock.calls).toEqual([
      ["export.readChunk", { path: "/d/exports/x.json", offset: 0 }],
      ["export.readChunk", { path: "/d/exports/x.json", offset: 2 }],
    ]);
  });

  it("a part that does not move on (including NaN/undefined) stops the read; an empty staged file completes cleanly", async () => {
    h.rpc.mockResolvedValueOnce(part("ab", 0, false));
    await expect(stagedChunks("/d/exports/x.json")()).rejects.toThrow("changed while it was being saved");

    h.rpc.mockResolvedValueOnce({ data: "", next: Number.NaN, done: false });
    await expect(stagedChunks("/d/exports/x.json")()).rejects.toThrow("changed while it was being saved");

    h.rpc.mockResolvedValueOnce(part("", 0, true));
    const empty = stagedChunks("/d/exports/empty.json");
    expect((await empty())!.length).toBe(0);
    expect(await empty()).toBeNull();
  });

  it("reads the first part before the save dialog, then appends the rest to the picked file", async () => {
    h.rpc.mockImplementation(async (_m: string, p: { offset: number }) => (h.order.push(`read ${p.offset}`), p.offset === 0 ? part("{", 1, false) : part("}", 2, true)));
    h.save.mockResolvedValue("/home/u/m.json");
    expect(await saveStaged("/d/exports/m.json", "m.json", filter)).toBe("/home/u/m.json");
    expect(h.order).toEqual(["read 0", "dialog", "read 1"]);
    const bytes = (h.write.mock.calls as unknown as [string, Uint8Array][]).map(([, b]) => new TextDecoder().decode(b)).join("");
    expect(bytes).toBe("{}");
  });

  it("a file already swept fails before the dialog opens; a cancelled dialog reads nothing more", async () => {
    h.rpc.mockRejectedValueOnce(new Error("The exported file is no longer there"));
    await expect(saveStaged("/d/exports/gone.json", "g.json", filter)).rejects.toThrow("no longer there");
    expect(h.save).not.toHaveBeenCalled();

    h.rpc.mockResolvedValueOnce(part("x", 1, false));
    h.save.mockResolvedValueOnce(null);
    expect(await saveStaged("/d/exports/c.json", "c.json", filter)).toBeNull();
    expect(h.rpc).toHaveBeenCalledTimes(2); // the failed read, then the first part only
    expect(h.write).not.toHaveBeenCalled();
  });

  // The next part is read as soon as the dialog returns (writes are joined up to 4 MiB, so none comes first): a dialog
  // left open past the 10-minute sweep fails with the "export it again" message and nothing written.
  it("a file swept while the save dialog was open fails before anything is written to the picked file", async () => {
    h.rpc.mockResolvedValueOnce(part("{", 1, false)).mockRejectedValueOnce(new Error("The exported file is no longer there"));
    h.save.mockResolvedValue("/home/u/m.json");
    await expect(saveStaged("/d/exports/m.json", "m.json", filter)).rejects.toThrow("no longer there");
    expect(h.write).not.toHaveBeenCalled();
  });
});
