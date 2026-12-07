// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { useConnections } from "../../store/connections";
import { useProfiles } from "../../store/profiles";
import { useTabs } from "../../store/tabs";

const m = vi.hoisted(() => ({
  rpc: vi.fn(), invoke: vi.fn(), openTool: vi.fn(), activeTabState: vi.fn(), saveBytes: vi.fn(), toast: vi.fn(), tauri: { v: false }, written: [] as number[][],
}));
vi.mock("../../ipc/client", () => ({ rpc: m.rpc, onNotify: () => () => {}, shell: {}, RpcError: class extends Error {} }));
vi.mock("../../ipc/transport", () => ({ get isTauri() { return m.tauri.v; }, transport: () => ({ invoke: m.invoke }) }));
vi.mock("../../app/actions", () => ({ activeTabState: m.activeTabState }));
vi.mock("../../app/toolActions", () => ({ openTool: m.openTool }));
// As the real saveChunks: the dialog answer first (null = cancelled, nothing pulled), then every part.
vi.mock("../../app/saveBytes", () => ({
  saveChunks: async (
    name: string,
    next: () => Promise<Uint8Array | null>,
    filter: unknown,
    work: <T>(f: () => Promise<T>) => Promise<T> = (f) => f(),
  ) => {
    const path = await m.saveBytes(name, filter);
    if (!path) return null;
    const bytes: number[] = [];
    await work(async () => {
      for (let c = await next(); c; c = await next()) bytes.push(...c);
    });
    m.written.push(bytes);
    return path;
  },
}));
vi.mock("../../store/ui", () => ({ toast: m.toast }));

const A = await import("../compareActions");

beforeEach(() => {
  vi.clearAllMocks();
  m.tauri.v = false;
  useConnections.setState({ sessionFor: vi.fn().mockResolvedValue("sess"), servers: {}, disconnected: {} } as never);
  useProfiles.setState({ profiles: [] } as never);
  useTabs.setState({ tabs: {}, order: [], activeId: undefined, lastBinding: undefined } as never);
});
afterEach(() => vi.restoreAllMocks());

describe("openSchemaCompare", () => {
  it("uses the given database as the source", () => {
    A.openSchemaCompare({ profileId: "p", database: "db", schema: "sales" });
    expect(m.openTool).toHaveBeenCalledWith("schemaCompare", "Schema compare", {
      profileId: "p", database: "db", params: { source: { kind: "live", profileId: "p", database: "db", schema: "sales" }, target: { kind: "live" } },
    });
  });
  it("falls back to the active tab's database, or to an empty source", () => {
    m.activeTabState.mockReturnValue({ profileId: "p2", database: "d2" });
    A.openSchemaCompare();
    expect(m.openTool.mock.calls[0][2].params.source).toEqual({ kind: "live", profileId: "p2", database: "d2", schema: null });
    m.activeTabState.mockReturnValue({ profileId: "p2" });
    A.openSchemaCompare();
    expect(m.openTool.mock.calls[1][2]).toMatchObject({ profileId: undefined, params: { source: { kind: "live" } } });
  });
  it("with every tab closed, falls back to the last tab's connection unless disconnected", () => {
    m.activeTabState.mockReturnValue(undefined);
    useProfiles.setState({ profiles: [{ id: "p2", engine: "mssql" } as never] });
    useTabs.setState({ tabs: {}, order: [], activeId: undefined, lastBinding: { profileId: "p2", database: "d2" } } as never);
    A.openSchemaCompare();
    expect(m.openTool.mock.calls[0][2].params.source).toEqual({ kind: "live", profileId: "p2", database: "d2", schema: null });
    useConnections.setState({ disconnected: { p2: true } } as never);
    A.openSchemaCompare();
    expect(m.openTool.mock.calls[1][2]).toMatchObject({ profileId: undefined, params: { source: { kind: "live" } } });
  });
});

describe("openDataCompare", () => {
  it("starts from the table given (explorer) with the same database as the target default", () => {
    A.openDataCompare({ profileId: "p", database: "db", table: "dbo.Orders" });
    expect(m.openTool).toHaveBeenCalledWith("dataCompare", "Data compare", {
      profileId: "p", database: "db",
      params: { source: { mode: "table", profileId: "p", database: "db", table: "dbo.Orders" }, target: { mode: "table", profileId: "p", database: "db" } },
    });
  });
  it("uses the active tab's database without a table, or nothing at all", () => {
    m.activeTabState.mockReturnValue({ profileId: "p", database: "db" });
    A.openDataCompare();
    expect(m.openTool.mock.calls[0][2].params.source).toEqual({ mode: "table", profileId: "p", database: "db", table: undefined });
    m.activeTabState.mockReturnValue(undefined);
    A.openDataCompare();
    expect(m.openTool.mock.calls[1][2].profileId).toBeUndefined();
    useProfiles.setState({ profiles: [{ id: "p", engine: "mssql" } as never] });
    useTabs.setState({ tabs: {}, order: [], activeId: undefined, lastBinding: { profileId: "p", database: "db" } } as never);
    A.openDataCompare();
    expect(m.openTool.mock.calls[2][2].params.source).toEqual({ mode: "table", profileId: "p", database: "db", table: undefined });
  });
});

describe("pickSchemaFile", () => {
  it("asks the shell for a native dialog in the app", async () => {
    m.tauri.v = true;
    m.invoke.mockResolvedValue({ token: "t", name: "a.json", size: 3 });
    expect(await A.pickSchemaFile()).toEqual({ token: "t", name: "a.json", size: 3 });
    expect(m.invoke).toHaveBeenCalledWith("compare_pick_file");
  });

  function stubInput(file: File | null, event: "change" | "cancel") {
    const input: any = { type: "", accept: "", files: file ? [file] : [], click: vi.fn(() => queueMicrotask(() => (event === "change" ? input.onchange() : input.oncancel()))) };
    const orig = document.createElement.bind(document);
    vi.spyOn(document, "createElement").mockImplementation((tag: string) => (tag === "input" ? input : orig(tag)));
    return input;
  }

  it("uploads the chosen file to the dev bridge in the browser (base64)", async () => {
    const file = new File([new Uint8Array([104, 105])], "model.json");
    (file as any).arrayBuffer = async () => new Uint8Array([104, 105]).buffer;
    const input = stubInput(file, "change");
    m.invoke.mockResolvedValue({ token: "tok", name: "model.json", size: 2 });
    const r = await A.pickSchemaFile();
    expect(input.accept).toBe(".json");
    expect(m.invoke).toHaveBeenCalledWith("import_stage_file", { name: "model.json", data: btoa("hi") });
    expect(r).toEqual({ token: "tok", name: "model.json", size: 2 });
  });

  it("returns null when the picker is cancelled", async () => {
    stubInput(null, "cancel");
    expect(await A.pickSchemaFile()).toBeNull();
    stubInput(null, "change");
    expect(await A.pickSchemaFile()).toBeNull();
    expect(m.invoke).not.toHaveBeenCalled();
  });
});

describe("sideParams", () => {
  it("passes a saved file by token", async () => {
    expect(await A.sideParams({ kind: "file", token: "tk", name: "x" })).toEqual({ fileToken: "tk" });
  });
  it("opens a session for a live side, with the schema or null", async () => {
    expect(await A.sideParams({ kind: "live", profileId: "p", database: "db", schema: "sales" })).toEqual({ sessionId: "sess", database: "db", schema: "sales" });
    expect(await A.sideParams({ kind: "live", profileId: "p", database: "db" })).toEqual({ sessionId: "sess", database: "db", schema: null });
  });
  it("refuses a live side with no connection or database", async () => {
    await expect(A.sideParams({ kind: "live" })).rejects.toThrow("Choose a connection and a database.");
    await expect(A.sideParams({ kind: "live", profileId: "p" })).rejects.toThrow("Choose a connection");
  });
});

describe("exportSchemaModel", () => {
  // N-S7: the sidecar stages the model; the webview copies it a part at a time with export.readChunk.
  it("copies the staged model to the picked file in parts and confirms", async () => {
    m.written.length = 0;
    const parts = [{ data: btoa('{"a":'), next: 5, done: false }, { data: btoa("1}"), next: 7, done: true }];
    m.rpc.mockImplementation(async (method: string) =>
      method === "schemaCompare.exportModel" ? { fileName: "db.qschema.json", path: "/data/exports/schema-model-1.json", bytes: 7 } : parts.shift());
    m.saveBytes.mockResolvedValue("/tmp/db.qschema.json");
    await A.exportSchemaModel({ kind: "live", profileId: "p", database: "db", schema: "dbo" });
    expect(m.rpc).toHaveBeenCalledWith("schemaCompare.exportModel", { sessionId: "sess", database: "db", schema: "dbo" });
    expect(m.rpc).toHaveBeenCalledWith("export.readChunk", { path: "/data/exports/schema-model-1.json", offset: 0 });
    expect(m.rpc).toHaveBeenCalledWith("export.readChunk", { path: "/data/exports/schema-model-1.json", offset: 5 });
    const [name, filter] = m.saveBytes.mock.calls[0];
    expect(name).toBe("db.qschema.json");
    expect(new TextDecoder().decode(Uint8Array.from(m.written[0]))).toBe('{"a":1}');
    expect(filter.extension).toBe("json");
    expect(m.toast).toHaveBeenCalledWith("success", "Saved /tmp/db.qschema.json");
  });
  it("stays quiet when the save dialog is cancelled, and ignores sides that are not ready", async () => {
    m.rpc.mockImplementation(async (method: string) =>
      method === "schemaCompare.exportModel" ? { fileName: "f", path: "/data/exports/f.json", bytes: 2 } : { data: btoa("{}"), next: 2, done: true });
    m.saveBytes.mockResolvedValue(null);
    await A.exportSchemaModel({ kind: "live", profileId: "p", database: "db" });
    expect(m.toast).not.toHaveBeenCalled();
    await A.exportSchemaModel({ kind: "file", token: "t", name: "n" });
    await A.exportSchemaModel({ kind: "live" });
    // The export and its first part (read before the dialog, so a swept file fails at once); nothing after the cancel.
    expect(m.rpc.mock.calls.map((c) => c[0])).toEqual(["schemaCompare.exportModel", "export.readChunk"]);
  });
  it("reports failures including plain string rejections", async () => {
    m.rpc.mockRejectedValueOnce(new Error("no access"));
    await A.exportSchemaModel({ kind: "live", profileId: "p", database: "db" });
    expect(m.toast).toHaveBeenCalledWith("error", "no access");

    m.toast.mockClear();
    m.rpc.mockRejectedValueOnce("disk full");
    await A.exportSchemaModel({ kind: "live", profileId: "p", database: "db" });
    expect(m.toast).toHaveBeenCalledWith("error", "disk full");
  });
});
