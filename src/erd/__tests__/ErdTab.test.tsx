// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { erdSnapshot } from "./fixture";
import { snapKey, useSnapshots } from "../../store/snapshots";
import { useProfiles } from "../../store/profiles";
import { useToolTabs, type ToolTab } from "../../store/toolTabs";

const m = vi.hoisted(() => ({
  toast: vi.fn(), newQueryTab: vi.fn(), saveBytes: vi.fn(), rpc: vi.fn(), sessionFor: vi.fn(), svgToPng: vi.fn(),
}));
vi.mock("@xyflow/react", async () => (await import("./fakeFlow")).flowMock);
vi.mock("@xyflow/react/dist/style.css", () => ({}));
vi.mock("../erdLayout.worker?worker", async () => {
  const { layoutGraph } = await import("../erdLayout");
  return {
    default: class {
      onmessage: ((e: { data: unknown }) => void) | null = null;
      postMessage(req: Parameters<typeof layoutGraph>[0]) { queueMicrotask(() => this.onmessage?.({ data: { positions: layoutGraph(req) } })); }
      terminate() {}
    },
  };
});
vi.mock("../../store/ui", () => ({ toast: m.toast }));
vi.mock("../../app/actions", () => ({ newQueryTab: m.newQueryTab }));
vi.mock("../../app/saveBytes", () => ({ saveBytes: m.saveBytes }));
vi.mock("../../ipc/client", () => ({ rpc: m.rpc, onNotify: () => () => {}, shell: {}, RpcError: class extends Error {} }));
vi.mock("../erdExport", async (orig) => ({ ...(await orig<typeof import("../erdExport")>()), svgToPng: m.svgToPng }));
vi.mock("../../store/connections", () => ({ useConnections: { getState: () => ({ sessionFor: m.sessionFor }) }, isDisconnected: () => false }));

const { ErdTab, erdColors, erdBench, MAX_READ_TABLES } = await import("../ErdTab");

function setup(params: Record<string, unknown>, engine: "mssql" | "pg" | "clickHouse" | "cassandra" = "mssql", snapshot = erdSnapshot()) {
  useProfiles.setState({ profiles: [{ id: "p", name: "Prod", engine } as never] });
  useSnapshots.setState({ entries: { [snapKey("p", "db")]: { key: snapKey("p", "db"), profileId: "p", database: "db", status: "fresh", snapshot, version: 1 } as never } });
  const tool: ToolTab = { id: "tool1", kind: "erd", title: "ERD", profileId: "p", database: "db", params };
  useToolTabs.setState({ tools: { tool1: tool } });
  return render(<ErdTab tool={tool} />);
}
const nodes = () => screen.queryAllByTestId(/^node-/);

beforeEach(() => {
  vi.clearAllMocks();
  m.sessionFor.mockResolvedValue("sess");
});
afterEach(cleanup);

describe("ErdTab", () => {
  it("shows a loading note while the snapshot is missing, and the error if loading failed", () => {
    useSnapshots.setState({ entries: { [snapKey("p", "db")]: { key: snapKey("p", "db"), profileId: "p", database: "db", status: "loading", version: 1 } as never } });
    const tool: ToolTab = { id: "t", kind: "erd", title: "ERD", profileId: "p", database: "db", params: { mode: "schema" } };
    const { unmount } = render(<ErdTab tool={tool} />);
    expect(screen.getByText("Loading the cached schema…")).toBeTruthy();
    unmount();
    useSnapshots.setState({ entries: { [snapKey("p", "db")]: { key: snapKey("p", "db"), profileId: "p", database: "db", status: "error", error: "boom", version: 1 } as never } });
    render(<ErdTab tool={tool} />);
    expect(screen.getByText("Metadata could not be loaded: boom")).toBeTruthy();
  });

  it("an engine without foreign keys says that no links are drawn, also around one table, and its row counts are off with the reason", async () => {
    const shop = { ...erdSnapshot(), fks: [] };
    const { unmount } = setup({ mode: "neighbourhood", rootId: 2 }, "cassandra", shop);
    await waitFor(() => expect(nodes()).toHaveLength(1));
    expect(screen.getByText("Cassandra has no foreign keys, so no links are drawn.")).toBeTruthy();
    const count = screen.getByRole("button", { name: "Load row counts" });
    expect(count.getAttribute("aria-disabled")).toBe("true");
    expect(count.title).toBe("Counting reads every partition on the cluster. Run SELECT COUNT(*) yourself if you need it.");
    fireEvent.click(count);
    await Promise.resolve();
    expect(m.sessionFor).not.toHaveBeenCalled();
    expect(m.rpc).not.toHaveBeenCalled();
    unmount();

    // The other engines as before: nothing beside a single table, and the count is on.
    const one = setup({ mode: "neighbourhood", rootId: 2 }, "pg", shop);
    await waitFor(() => expect(nodes()).toHaveLength(1));
    expect(screen.queryByText(/foreign keys/)).toBeNull();
    expect(screen.getByRole("button", { name: "Load row counts" }).getAttribute("aria-disabled")).toBeNull();
    one.unmount();
    setup({ mode: "schema" }, "clickHouse", shop);
    await waitFor(() => expect(nodes().length).toBeGreaterThan(1));
    expect(screen.getByText("No foreign keys in this schema")).toBeTruthy();
  });

  it("neighbourhood mode lays out the root with its direct neighbours and names the tab after the root", async () => {
    setup({ mode: "neighbourhood", rootId: 2 });
    await waitFor(() => expect(nodes()).toHaveLength(3));
    expect(screen.getByText("dbo.Orders")).toBeTruthy();
    expect(screen.getByText(/3 tables · 2 FKs/).className).toContain("text-muted"); // read, so not faint
    expect(document.querySelector(".text-faint")).toBeNull();
    // The toolbar wraps (at 960 px its labels broke into one-word columns and SVG / PNG were cut off).
    const bar = document.querySelector("[data-q-erd-toolbar]") as HTMLElement;
    expect(bar.className).toMatch(/\bflex-wrap\b/);
    expect(bar.className).toContain("whitespace-nowrap");
    expect(screen.getByRole("group", { name: "Diagram actions" }).className).toContain("ml-auto");
    expect(erdBench.lastNodes).toBe(3);
    expect(useToolTabs.getState().tools.tool1.title).toBe("ERD · Orders");
    // FK edge handles go column to column
    for (const e of screen.getAllByTestId(/^edge-/)) {
      expect(e.dataset.sourceHandle).toMatch(/^out:/);
      expect(e.dataset.targetHandle).toMatch(/^in:/);
    }
  });

  it("widens the neighbourhood with the hop buttons", async () => {
    setup({ mode: "neighbourhood", rootId: 2 });
    await waitFor(() => expect(nodes()).toHaveLength(3));
    fireEvent.click(screen.getByText("2-hop"));
    await waitFor(() => expect(nodes()).toHaveLength(4));
    fireEvent.click(screen.getByText("All connected"));
    await waitFor(() => expect(nodes()).toHaveLength(4));
    fireEvent.click(screen.getByText("1-hop"));
    await waitFor(() => expect(nodes()).toHaveLength(3));
  });

  it("schema mode filters by schema and reports tables with no foreign keys", async () => {
    setup({ mode: "schema" });
    await waitFor(() => expect(nodes()).toHaveLength(7));
    fireEvent.change(screen.getByLabelText("Schema"), { target: { value: "sales" } });
    await waitFor(() => expect(nodes()).toHaveLength(1));
    expect(useToolTabs.getState().tools.tool1.title).toBe("ERD · sales");
    fireEvent.change(screen.getByLabelText("Schema"), { target: { value: "" } });
    await waitFor(() => expect(nodes()).toHaveLength(7));
  });

  it("shows 'No foreign keys' when tables exist but nothing links them", async () => {
    setup({ mode: "schema" }, "mssql", { ...erdSnapshot(), fks: [] });
    await waitFor(() => expect(nodes()).toHaveLength(7));
    expect(screen.getByText("No foreign keys in this schema")).toBeTruthy();
  });

  it("query mode shows only the statement's tables, or explains when there are none", async () => {
    const { unmount } = setup({ mode: "query", queryTables: [1, 2, 999] });
    await waitFor(() => expect(nodes()).toHaveLength(2));
    expect(useToolTabs.getState().tools.tool1.title).toBe("ERD · query");
    unmount();
    setup({ mode: "query", queryTables: [] });
    expect(screen.getByText(/references no tables of this database/)).toBeTruthy();
  });

  it("switching the mode select resets expansion", async () => {
    setup({ mode: "neighbourhood", rootId: 2, queryTables: [1] });
    await waitFor(() => expect(nodes()).toHaveLength(3));
    fireEvent.change(screen.getByLabelText("Diagram mode"), { target: { value: "schema" } });
    await waitFor(() => expect(nodes()).toHaveLength(7));
    fireEvent.change(screen.getByLabelText("Diagram mode"), { target: { value: "query" } });
    await waitFor(() => expect(nodes()).toHaveLength(1));
  });

  it("the +N badge on a card pulls its neighbours in", async () => {
    setup({ mode: "neighbourhood", rootId: 1 });
    await waitFor(() => expect(nodes()).toHaveLength(2));
    // OrderLines is two hops away: Orders carries a +1 badge
    fireEvent.click(screen.getByText("+1"));
    await waitFor(() => expect(nodes()).toHaveLength(3));
  });

  it("compact toggle hides non-key columns", async () => {
    setup({ mode: "schema" });
    await waitFor(() => expect(nodes()).toHaveLength(7));
    expect(screen.getAllByText("Name").length).toBeGreaterThan(0);
    fireEvent.click(screen.getByLabelText("Compact"));
    await waitFor(() => expect(screen.queryByText("Name")).toBeNull());
  });

  it("search highlights matching tables and dims the rest", async () => {
    setup({ mode: "schema" });
    await waitFor(() => expect(nodes()).toHaveLength(7));
    fireEvent.change(screen.getByPlaceholderText("Highlight table or column…"), { target: { value: "orderid" } });
    await waitFor(() => expect(screen.getByTestId("node-1").querySelector(".opacity-40")).not.toBeNull());
    expect(screen.getByTestId("node-2").querySelector(".opacity-40")).toBeNull();
    expect(screen.getByTestId("node-2").querySelector(".ring-warn\\/50")).not.toBeNull();
  });

  it("hovering an edge labels it and lights the key columns", async () => {
    setup({ mode: "neighbourhood", rootId: 2 });
    await waitFor(() => expect(nodes()).toHaveLength(3));
    const edge = screen.getAllByTestId(/^edge-/).find((e) => e.dataset.sourceHandle === "out:customerid")!;
    fireEvent.mouseEnter(edge);
    expect(edge.textContent).toBe("FK_Orders_Customers (CustomerId → CustomerId)");
    // A lit key column is a selected row (--q-row-sel): status text keeps 4.5:1 on it in every App Theme.
    expect(document.querySelectorAll(".bg-row-sel.q-hl").length).toBe(2);
    fireEvent.mouseLeave(edge);
    expect(edge.textContent).toBe("");
  });

  it("click selects one table, shift-click adds, pane click clears; two tables generate a T-SQL join", async () => {
    setup({ mode: "neighbourhood", rootId: 2 });
    await waitFor(() => expect(nodes()).toHaveLength(3));
    const gen = screen.getByText("Generate SELECT") as HTMLButtonElement;
    expect(gen.disabled).toBe(true);
    fireEvent.click(screen.getByTestId("node-2"));
    expect(gen.disabled).toBe(true);
    fireEvent.click(screen.getByTestId("node-1"), { shiftKey: true });
    expect(screen.getByText("Clear selection (2)")).toBeTruthy();
    expect(gen.disabled).toBe(false);
    fireEvent.click(gen);
    expect(m.newQueryTab).toHaveBeenCalledWith(expect.objectContaining({ profileId: "p", database: "db", title: "Join.sql", text: "SELECT o.*, c.*\nFROM Orders o\nJOIN Customers c ON o.CustomerId = c.CustomerId;" }));
    fireEvent.click(screen.getByTestId("node-1"), { shiftKey: true });
    expect(screen.getByText("Clear selection (1)")).toBeTruthy();
    fireEvent.click(screen.getByTestId("pane"));
    expect(screen.queryByText(/Clear selection/)).toBeNull();
  });

  it("generates a PostgreSQL join with double-quoted identifiers", async () => {
    setup({ mode: "neighbourhood", rootId: 2 }, "pg");
    await waitFor(() => expect(nodes()).toHaveLength(3));
    fireEvent.click(screen.getByTestId("node-2"));
    fireEvent.click(screen.getByTestId("node-1"), { ctrlKey: true });
    fireEvent.click(screen.getByText("Generate SELECT"));
    expect(m.newQueryTab.mock.calls[0][0].text).toContain('"Customers"');
  });

  it("warns when the selected tables cannot be joined", async () => {
    setup({ mode: "schema" });
    await waitFor(() => expect(nodes()).toHaveLength(7));
    fireEvent.click(screen.getByTestId("node-1"));
    fireEvent.click(screen.getByTestId("node-6"), { metaKey: true });
    fireEvent.click(screen.getByText("Generate SELECT"));
    expect(m.toast).toHaveBeenCalledWith("warn", expect.any(String));
    expect(m.newQueryTab).not.toHaveBeenCalled();
  });

  it("loads row counts into the cards (exact and estimated) and reports failures", async () => {
    setup({ mode: "neighbourhood", rootId: 2 });
    await waitFor(() => expect(nodes()).toHaveLength(3));
    m.rpc.mockResolvedValueOnce([{ objectId: 1, rows: 1234, estimated: false }, { objectId: 2, rows: 50, estimated: true }, { objectId: 3, rows: null, estimated: false }]);
    fireEvent.click(screen.getByText("Load row counts"));
    await waitFor(() => expect(screen.getByText("~50")).toBeTruthy());
    expect(screen.getByText((1234).toLocaleString())).toBeTruthy();
    expect(m.rpc).toHaveBeenCalledWith("meta.rowCounts", { sessionId: "sess", database: "db", objectIds: expect.arrayContaining([1, 2, 3]) });
    m.rpc.mockRejectedValueOnce(new Error("no perms"));
    fireEvent.click(screen.getByText("Load row counts"));
    await waitFor(() => expect(m.toast).toHaveBeenCalledWith("error", "no perms"));
  });

  it("exports SVG and PNG through the save dialog", async () => {
    setup({ mode: "neighbourhood", rootId: 2 });
    await waitFor(() => expect((screen.getByText("SVG").closest("button") as HTMLButtonElement).disabled).toBe(false));
    m.saveBytes.mockResolvedValue("/tmp/erd.svg");
    fireEvent.click(screen.getByText("SVG"));
    await waitFor(() => expect(m.saveBytes).toHaveBeenCalled());
    const [name, bytes, filter] = m.saveBytes.mock.calls[0];
    expect(name).toBe("erd-db-Orders.svg");
    expect(new TextDecoder().decode(bytes)).toContain("<svg");
    expect(filter.mime).toBe("image/svg+xml");
    await waitFor(() => expect(m.toast).toHaveBeenCalledWith("success", "Saved /tmp/erd.svg"));
    m.svgToPng.mockResolvedValue(new Uint8Array([1, 2]));
    m.saveBytes.mockResolvedValue(null);
    fireEvent.click(screen.getByText("PNG"));
    await waitFor(() => expect(m.saveBytes).toHaveBeenCalledTimes(2));
    expect(m.saveBytes.mock.calls[1][0]).toBe("erd-db-Orders.png");
    expect(m.toast).toHaveBeenCalledTimes(1);
    m.svgToPng.mockRejectedValue(new Error("too large"));
    fireEvent.click(screen.getByText("PNG"));
    await waitFor(() => expect(m.toast).toHaveBeenCalledWith("error", "too large"));
  });

  it("shows a minimap only for larger diagrams, and compacts very large ones by default", async () => {
    const big = erdSnapshot();
    for (let i = 100; i < 260; i++) big.objects.push({ id: i, schema: "dbo", name: `T${i}`, kind: "table", columns: [{ name: "Id", type: "int", nullable: false, identity: false, computed: false, pk: true, default: null, ordinal: 0 }], params: null, returnType: null, modifyDate: null });
    setup({ mode: "schema" }, "mssql", big);
    await waitFor(() => expect(nodes().length).toBe(167));
    expect(screen.getByTestId("minimap")).toBeTruthy();
    expect((screen.getByLabelText("Compact") as HTMLInputElement).checked).toBe(true);
  });

  it("reports a failed layout", async () => {
    const bad = erdSnapshot();
    const layout = await import("../layoutAsync");
    const spy = vi.spyOn(layout, "layoutAsync").mockRejectedValueOnce(new Error("dagre"));
    setup({ mode: "schema" }, "mssql", bad);
    await waitFor(() => expect(m.toast).toHaveBeenCalledWith("error", "Layout failed: dagre"));
    spy.mockRestore();
  });

  it("erdColors reads the theme variables", () => {
    document.documentElement.style.setProperty("--q-bg", " #123456 ");
    expect(erdColors().bg).toBe("#123456");
  });
});

describe("a schema sent by name (completion Phase 2 slice 7)", () => {
  const byName = () => {
    const full = erdSnapshot();
    const objects = full.objects.map((o) => ({ id: o.id, schema: o.schema, name: o.name, kind: o.kind, ...(o.columns ? { detailCount: o.columns.length } : {}) }));
    return { full, snapshot: { ...full, namesOnly: true, objects } };
  };
  const withIndex = (snapshot: ReturnType<typeof byName>["snapshot"]) => {
    const key = snapKey("p", "db");
    const e = useSnapshots.getState().entries[key];
    useSnapshots.setState({ entries: { [key]: { ...e, index: { byId: new Map(snapshot.objects.map((o) => [o.id, o])) } as never } } });
  };

  it("reads the columns of the tables shown before it lays them out", async () => {
    const { full, snapshot } = byName();
    let answer!: () => void;
    m.rpc.mockImplementation((method: string, p: { ids: number[] }) => (method === "meta.objects" ? new Promise((resolve) => { answer = () => resolve(full.objects.filter((o) => p.ids.includes(o.id))); }) : Promise.resolve([])));
    setup({ mode: "schema" }, "mssql", snapshot as never);
    withIndex(snapshot);
    expect(screen.getByText(/^Reading the columns of \d+ tables…$/)).toBeTruthy();
    expect(nodes()).toHaveLength(0);
    await waitFor(() => expect(m.rpc).toHaveBeenCalledWith("meta.objects", expect.objectContaining({ ids: expect.any(Array) })));
    answer();
    await waitFor(() => expect(nodes().length).toBe(full.objects.filter((o) => o.kind === "table").length));
    expect(screen.queryByText(/Reading the columns/)).toBeNull();
  });

  it("draws the tables and says why when the columns cannot be read", async () => {
    const { snapshot } = byName();
    m.rpc.mockRejectedValue(new Error("the store is locked"));
    setup({ mode: "schema" }, "mssql", snapshot as never);
    withIndex(snapshot);
    expect(await screen.findByText(/could not be read: the store is locked/)).toBeTruthy();
    await waitFor(() => expect(nodes().length).toBeGreaterThan(0));
  });

  it("Retry reads them again and draws them with their columns", async () => {
    const { full, snapshot } = byName();
    m.rpc.mockRejectedValue(new Error("the store is locked"));
    setup({ mode: "schema" }, "mssql", snapshot as never);
    withIndex(snapshot);
    await screen.findByText(/could not be read: the store is locked/);
    m.rpc.mockImplementation((_m: string, p: { ids: number[] }) => Promise.resolve(full.objects.filter((o) => p.ids.includes(o.id))));
    fireEvent.click(screen.getByRole("button", { name: "Retry" }));
    await waitFor(() => expect(screen.queryByText(/could not be read/)).toBeNull());
    await waitFor(() => expect(nodes().length).toBeGreaterThan(0));
    const t = full.objects.find((o) => o.kind === "table")!;
    await waitFor(() => expect(screen.getAllByText(t.columns![0].name).length).toBeGreaterThan(0));
  });

  it("looks the tables up once, not once per table (15.7 s for 2,000: review of slice 7b)", () => {
    const objects = Array.from({ length: 400 }, (_, i) => ({ id: i + 1, schema: "dbo", name: `t${i}`, kind: "table" as const, detailCount: 3 }));
    let read = 0;
    const snapshot = { ...byName().snapshot, fks: [], get objects() { read++; return objects; } };
    m.rpc.mockReturnValue(new Promise(() => {}));
    setup({ mode: "schema" }, "mssql", snapshot as never);
    expect(screen.getByText("Reading the columns of 400 tables…")).toBeTruthy();
    expect(read).toBeLessThan(60);
  });

  it("a diagram of a whole large schema is refused with what to do instead", () => {
    const { snapshot } = byName();
    const objects = Array.from({ length: MAX_READ_TABLES + 1 }, (_, i) => ({ id: i + 1, schema: "dbo", name: `t${i}`, kind: "table" as const, detailCount: 3 }));
    setup({ mode: "schema" }, "mssql", { ...snapshot, objects, fks: [] } as never);
    expect(screen.getByText(/tables are too many for one diagram here\. Pick a schema/)).toBeTruthy();
    expect(m.rpc).not.toHaveBeenCalled();
  });
});
