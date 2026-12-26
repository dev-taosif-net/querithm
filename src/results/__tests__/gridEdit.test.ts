import { describe, expect, it, vi } from "vitest";

const { rpc, ask, toast, RpcError } = vi.hoisted(() => {
  class RpcError extends Error {
    constructor(message: string, readonly code: number, readonly appCode?: string) {
      super(message);
    }
  }
  return { rpc: vi.fn(), ask: vi.fn(), toast: vi.fn(), RpcError };
});
vi.mock("../../ipc/client", () => ({ rpc, RpcError }));
vi.mock("../../store/ui", () => ({ ask: (make: (r: (v: unknown) => void) => unknown) => new Promise((res) => ask(make(res), res)), toast }));

import { useExecutions } from "../../store/executions";
import { useProfiles } from "../../store/profiles";
import { useTabs } from "../../store/tabs";
import { applyChanges, duplicateRows, editInfo as getEditInfo, ensureTokens, MAX_VALUE_BYTES, resolvePendingEdits, reviewChanges, scheduleTokens, stagingFor } from "../gridEdit";
import { executionData } from "../model";
import { GridStaging, stagingKey, stagings } from "../staging";
import { editInfo, ordersSet, registerExecution, view } from "./fixtures";

const EX = "ex1";
const ex = (row: number) => ({ kind: "existing" as const, row });

function setup(engine: "mssql" | "pg" | "duckDb" = "mssql", env = "dev", tokenKind: string | null = "rowversion") {
  rpc.mockReset();
  ask.mockReset();
  toast.mockReset();
  stagings.clear();
  executionData.clear();
  useExecutions.setState({ views: { [EX]: view(EX, { edits: { 0: editInfo({ tokenKind }) } }) } });
  useProfiles.setState({ profiles: [{ id: "p1", name: "P", engine, environment: env } as never] });
  useTabs.setState({ tabs: { tab1: { id: "tab1", profileId: "p1", executions: [EX] } as never } });
  const rs = ordersSet();
  registerExecution(EX, rs);
  const staging = stagingFor(EX, rs, engine)!;
  return { rs, staging };
}

/** Answers ask(): the next dialog kinds resolve with the given values. */
function answers(...vals: unknown[]) {
  ask.mockImplementation((_d, resolve) => resolve(vals.shift()));
}

const okResult = { ok: true, appliedUpdates: 1, appliedInserts: 0, appliedDeletes: 0 };

describe("stagingFor / editInfo", () => {
  it("creates one staging per result set, and none for read-only results", () => {
    const { rs, staging } = setup();
    expect(stagingFor(EX, rs, "mssql")).toBe(staging);
    expect(staging.edit.table).toBe("orders");
    expect(getEditInfo(EX, 0)?.table).toBe("orders");
    useExecutions.setState({ views: { [EX]: view(EX, { edits: { 0: editInfo({ editable: false }) } }) } });
    stagings.clear();
    expect(stagingFor(EX, rs, "pg")).toBeUndefined();
    expect(getEditInfo("nope", 0)).toBeUndefined();
  });

  it("keeps changes that were staged before the verdict was taken back, until they are discarded", () => {
    const { rs, staging } = setup();
    staging.setCell(ex(0), 1, { value: "uno" });
    useExecutions.setState({ views: { [EX]: view(EX, { edits: { 0: editInfo({ editable: false }) } }) } });
    expect(stagingFor(EX, rs, "mssql")).toBe(staging);
    staging.discardAll();
    expect(stagingFor(EX, rs, "mssql")).toBeUndefined();
  });
});

describe("ensureTokens", () => {
  for (const engine of ["mssql", "pg"] as const) {
    it(`reads tokens for edited rows and stores them (${engine})`, async () => {
      const { staging } = setup(engine);
      staging.setCell(ex(0), 1, { value: "uno" });
      rpc.mockResolvedValue({ tokens: ["tok"] });
      await ensureTokens(EX, staging);
      expect(rpc).toHaveBeenCalledWith("data.rowTokens", expect.objectContaining({ sessionId: "sess1", executionId: EX, resultIndex: 0 }));
      expect(rpc.mock.calls[0][1].keys).toEqual([[{ isNull: false, useDefault: false, text: "1" }]]);
      expect(staging.tokens.get(0)).toBe("tok");
      expect(toast).not.toHaveBeenCalled();
    });
  }

  it("warns when rows changed on the server (null tokens)", async () => {
    const { staging } = setup();
    staging.setCell(ex(0), 1, { value: "uno" });
    staging.setCell(ex(1), 1, { value: "dos" });
    rpc.mockResolvedValue({ tokens: [null, null] });
    await ensureTokens(EX, staging);
    expect(staging.conflicted.size).toBe(2);
    expect(toast).toHaveBeenCalledWith("warn", expect.stringContaining("2 edited rows have changed"));
    staging.setCell(ex(2), 1, { value: "tres" });
    rpc.mockResolvedValue({ tokens: [null] });
    await ensureTokens(EX, staging);
    expect(toast).toHaveBeenLastCalledWith("warn", expect.stringContaining("1 edited row has changed"));
  });

  it("does nothing without edits or without a session", async () => {
    const { staging } = setup();
    await ensureTokens(EX, staging);
    staging.setCell(ex(0), 1, { value: "uno" });
    useExecutions.setState({ views: {} });
    await ensureTokens(EX, staging);
    expect(rpc).not.toHaveBeenCalled();
  });

  it("serializes concurrent reads for the same staging", async () => {
    const { staging } = setup();
    staging.setCell(ex(0), 1, { value: "uno" });
    rpc.mockResolvedValue({ tokens: ["t"] });
    await Promise.all([ensureTokens(EX, staging), ensureTokens(EX, staging)]);
    expect(rpc).toHaveBeenCalledTimes(1);
  });

  it("Duplicate says what it left out: rows past its limits, and values the grid holds only shortened", () => {
    setup();
    const refs = Array.from({ length: 1001 }, (_, i) => ex(i));
    const said = (made: number, over: Partial<GridStaging>) => {
      toast.mockClear();
      const staging = { duplicateRows: vi.fn(() => refs.slice(0, made).map((r) => r.row)), duplicateCut: false, notCopied: 0, ...over };
      expect(duplicateRows(staging as unknown as GridStaging, refs)).toHaveLength(made);
      expect(staging.duplicateRows).toHaveBeenCalledWith(refs, 48 * 1024 * 1024);
      return toast.mock.calls;
    };
    expect(said(3, {})).toEqual([]); // deleted rows among them: nothing to say
    expect(said(1000, {})).toEqual([["info", "Duplicated the first 1,000 rows."]]);
    expect(said(7, { duplicateCut: true })).toEqual([["info", "Duplicated the first 7 rows. More would be too large for one Apply."]]);
    expect(said(2, { notCopied: 3 })).toEqual([["warn", "Not copied: 3 values that the grid holds only shortened. The new rows have NULL or the column's default there."]]);
    expect(said(0, { notCopied: 3 })).toEqual([]);
  });

  it("what Duplicate copies can be applied: its limit counts keys, names and bytes as Apply does", async () => {
    for (const text of ["x".repeat(60_000), "\u0995".repeat(20_000), "x".repeat(64_000)]) {
      const { rs } = setup("mssql", "dev", null);
      const edit = editInfo({ tokenKind: null });
      edit.columns[0] = { ...edit.columns[0], type: "nvarchar(max)", generated: false, locked: false, lockReason: null }; // a key the user types
      edit.columns[1] = { ...edit.columns[1], type: "nvarchar(max)" };
      const staging = new GridStaging(edit, {
        rowCount: 1000, columns: rs.columns, isTruncatedPhysical: () => false,
        textPhysical: (r: number, c: number) => (c === 0 ? String(r) : c === 1 ? text : "1"),
      }, "mssql");
      stagings.set(stagingKey(EX, 0), staging); // the open result's
      const made = duplicateRows(staging, Array.from({ length: 1000 }, (_, i) => ex(i)));
      expect(made.length).toBeGreaterThan(700);
      expect(made.length).toBeLessThan(1000);
      expect(toast).toHaveBeenLastCalledWith("info", expect.stringMatching(/^Duplicated the first \d+ rows\. More would be too large/));
      made.forEach((index) => staging.setCell({ kind: "inserted", index }, 0, { value: "k".repeat(4000) })); // long keys typed in
      rpc.mockReset();
      rpc.mockResolvedValue({ ok: true, appliedUpdates: 0, appliedInserts: made.length, appliedDeletes: 0, inserted: [] });
      toast.mockClear();
      await applyChanges("tab1", EX, staging).catch(() => undefined);
      expect(toast.mock.calls.filter((c) => c[0] === "error")).toEqual([]);
      expect(rpc.mock.calls.some((c) => c[0] === "data.applyPatch")).toBe(true); // sent, not refused as too large
    }
  });

  it("scheduleTokens debounces and reports failures as a toast", async () => {
    vi.useFakeTimers();
    try {
      const { staging } = setup();
      staging.setCell(ex(0), 1, { value: "uno" });
      rpc.mockRejectedValue(new Error("down"));
      scheduleTokens(EX, staging);
      scheduleTokens(EX, staging);
      await vi.advanceTimersByTimeAsync(300);
      expect(rpc).toHaveBeenCalledTimes(1);
      expect(toast).toHaveBeenCalledWith("error", "down");
    } finally {
      vi.useRealTimers();
    }
  });
});

// OPEN-ITEMS 2026-12-22: the shortened text of a cell is another value than the row's (sidecar LongValueEdit tests), so the
// check needs the whole one. Row 3's name is shortened here.
describe("a value the grid holds only shortened", () => {
  function cut(tokenKind: string | null = null) {
    const { rs, staging } = setup("mssql", "dev", tokenKind);
    vi.spyOn(rs, "isTruncatedPhysical").mockImplementation((r, c) => c === 1 && r > 0);
    return staging;
  }
  const answer = (cell: unknown, tokens: (string | null)[] = [""]) =>
    rpc.mockImplementation(async (m: string) => (m === "query.cell" ? cell : { tokens }));
  const text = (t: string) => ({ isNull: false, useDefault: false, text: t });
  const cells = () => rpc.mock.calls.filter((c) => c[0] === "query.cell").map((c) => c[1]);

  it("its whole value is read and compared, by the token read and by the patch", async () => {
    const staging = cut();
    expect(staging.setCell(ex(2), 1, { value: null }, true)).toBe(true);
    answer({ value: "three and all the rest", isBinary: false, unavailable: false });
    await ensureTokens(EX, staging);
    expect(cells()).toEqual([{ executionId: EX, resultIndex: 0, row: 2, col: 1 }]);
    expect(rpc.mock.calls.at(-1)).toEqual(["data.rowTokens", expect.objectContaining({ expect: [{ name: text("three and all the rest") }] })]);
    expect(staging.buildPatch("s", EX, 0).updates[0]).toMatchObject({ original: { name: text("three and all the rest") }, changes: { name: { isNull: true } } });
    // Read once; let go of when the edit is.
    await ensureTokens(EX, staging);
    expect(cells()).toHaveLength(1);
    staging.undo();
    expect(staging.wholeToRead()).toEqual([]);
    expect(staging.wholeBytes).toBe(0);
  });

  it("a row to delete is compared by it too, and one with a version token needs no second read", async () => {
    const staging = cut("rowversion");
    staging.toggleDelete([ex(1)]);
    answer({ value: "two in full" }, ["0x01"]);
    await ensureTokens(EX, staging);
    expect(rpc.mock.calls.at(-1)![1].expect[0]).toMatchObject({ name: text("two in full"), id: text("2") });
    expect(staging.wholeToRead()).toEqual([]);
    await ensureTokens(EX, staging);
    expect(cells()).toHaveLength(1);
  });

  it("binary comes as the hex text the check compares", async () => {
    const staging = cut();
    staging.setCell(ex(2), 1, { value: null }, true);
    answer({ value: "q80=", isBinary: true });
    await ensureTokens(EX, staging);
    expect(rpc.mock.calls.at(-1)![1].expect[0]).toEqual({ name: text("0xABCD") });
  });

  it.each([["let go", { unavailable: true }], ["not readable", null]])("a whole value that is gone (%s) stops the apply and says so; nothing is sent", async (_what, cell) => {
    const staging = cut();
    staging.setCell(ex(2), 1, { value: "new" }, true);
    answer(cell);
    await expect(applyChanges("tab1", EX, staging)).resolves.toBe(false);
    expect(toast).toHaveBeenCalledWith("error", expect.stringMatching(/^The full value of name in row 3 is no longer available.*re-run the query/));
    expect(rpc.mock.calls.every((c) => c[0] === "query.cell")).toBe(true);
    expect(staging.hasChanges).toBe(true);
  });

  it("more whole values than one request may carry are refused with the way out", async () => {
    const staging = cut();
    staging.setCell(ex(1), 1, { value: null }, true);
    staging.setCell(ex(2), 1, { value: null }, true);
    answer({ value: "\u20ac".repeat(MAX_VALUE_BYTES / 6 + 1) }); // three bytes each
    await expect(ensureTokens(EX, staging)).rejects.toThrow(/more than 56 MB of values.*Change fewer rows/);
    // Not on the next try either, when every value is held already.
    await expect(ensureTokens(EX, staging)).rejects.toThrow(/more than 56 MB/);
    expect(cells()).toHaveLength(2);
    expect(rpc.mock.calls.every((c) => c[0] === "query.cell")).toBe(true);
    staging.undo();
    rpc.mockClear();
    await ensureTokens(EX, staging);
    expect(rpc.mock.calls.map((c) => c[0])).toEqual(["data.rowTokens"]);
  });

  it("binary cells that the grid holds whole count too: they go as hex, two bytes for one", async () => {
    const { rs, staging } = setup("duckDb", "dev", null);
    rs.columns[1].kind = "binary";
    vi.spyOn(rs, "textPhysical").mockReturnValue("0xAB");
    vi.spyOn(rs, "binaryLengthPhysical").mockReturnValue(MAX_VALUE_BYTES / 4); // two rows fill the request, their "0x" is over
    staging.toggleDelete([ex(0)]);
    answer(null);
    await ensureTokens(EX, staging);
    expect(rpc.mock.calls.map((c) => c[0])).toEqual(["data.rowTokens"]);
    staging.toggleDelete([ex(1)]);
    await expect(ensureTokens(EX, staging)).rejects.toThrow(/more than 56 MB/);
    expect(rpc).toHaveBeenCalledTimes(1);
  });

  it("long text that the grid holds whole is counted before it is sent, and so are the new values of the patch", async () => {
    const { rs, staging } = setup("mssql", "dev", null);
    const text = vi.spyOn(rs, "textPhysical").mockReturnValue("\u20ac".repeat(MAX_VALUE_BYTES / 6));
    staging.toggleDelete([ex(0), ex(1)]);
    await expect(ensureTokens(EX, staging)).rejects.toThrow(/more than 56 MB/);
    expect(rpc).not.toHaveBeenCalled();
    text.mockRestore();
    staging.undo();
    staging.edit.columns[1].type = "nvarchar(max)";
    // What JSON escapes counts as well: a quote is two bytes there.
    staging.setCell(ex(0), 1, { value: '"'.repeat(MAX_VALUE_BYTES / 2) });
    answer(null);
    await expect(applyChanges("tab1", EX, staging)).resolves.toBe(false);
    expect(toast).toHaveBeenLastCalledWith("error", expect.stringMatching(/more than 56 MB/));
    toast.mockClear();
    staging.undo();
    staging.setCell(ex(0), 1, { value: "x".repeat(MAX_VALUE_BYTES) });
    answer(null);
    await expect(applyChanges("tab1", EX, staging)).resolves.toBe(false);
    expect(toast).toHaveBeenCalledWith("error", expect.stringMatching(/more than 56 MB/));
    expect(rpc.mock.calls.map((c) => c[0])).toEqual(["data.rowTokens"]);
    expect(staging.hasChanges).toBe(true);
  });

  it("an edit made while a whole value is read has its own read before the check", async () => {
    const staging = cut();
    staging.setCell(ex(1), 1, { value: null }, true);
    rpc.mockImplementation(async (m: string, p: { row: number }) => {
      if (m !== "query.cell") return { tokens: ["", ""] };
      if (p.row === 1) staging.setCell(ex(2), 1, { value: null }, true);
      return { value: `whole ${p.row}` };
    });
    await ensureTokens(EX, staging);
    expect(rpc.mock.calls.at(-1)![1].expect).toEqual([{ name: text("whole 1") }, { name: text("whole 2") }]);
  });

  it("after the apply the cell holds what was written: no longer shortened, and the next check compares with that", async () => {
    const staging = cut();
    staging.setCell(ex(2), 1, { value: "short now" }, true);
    answer({ value: "three in full" });
    await ensureTokens(EX, staging);
    staging.commit(staging.buildPatch("s", EX, 0), okResult as never);
    expect(staging.isTruncated(2, 1)).toBe(false);
    expect(staging.lockReason(ex(2), 1)).toBeNull();
    staging.setCell(ex(2), 1, { value: "again" });
    expect(staging.wholeToRead()).toEqual([]);
    expect(staging.buildPatch("s", EX, 0).updates[0].original).toEqual({ name: text("short now") });
  });
});

describe("scheduleTokens on a closed tab", () => {
  it("a read stopped by closing the tab shows no toast", async () => {
    vi.useFakeTimers();
    try {
      const { staging } = setup();
      staging.setCell(ex(0), 1, { value: "uno" });
      let stop!: (e: Error) => void;
      rpc.mockReturnValue(new Promise((_, reject) => { stop = reject; }));
      scheduleTokens(EX, staging);
      await vi.advanceTimersByTimeAsync(300);
      expect(rpc).toHaveBeenCalledTimes(1);
      useExecutions.setState({ views: {} });
      stop(new Error("The operation was cancelled."));
      await vi.advanceTimersByTimeAsync(0);
      expect(toast).not.toHaveBeenCalled();
    } finally {
      vi.useRealTimers();
    }
  });
});

describe("reviewChanges", () => {
  for (const engine of ["mssql", "pg"] as const) {
    it(`shows the generated SQL for the tab's engine (${engine})`, async () => {
      const { staging } = setup(engine);
      staging.setCell(ex(0), 1, { value: "uno" });
      rpc.mockImplementation(async (m: string) => (m === "data.rowTokens" ? { tokens: ["t"] } : { sql: "UPDATE ...", notes: ["n"] }));
      answers(true);
      expect(await reviewChanges("tab1", EX, staging)).toMatchObject({ confirmedProd: false, confirmedDestructive: false });
      expect(ask.mock.calls[0][0]).toMatchObject({ kind: "gridPreview", sql: "UPDATE ...", engine, notes: ["n"] });
      expect(ask.mock.calls[0][0].title).toContain("dbo.orders: 1 updated");
    });
  }

  it("says when the SQL read starts and ends (before the dialog opens), whether the read worked or failed", async () => {
    const { staging } = setup();
    staging.setCell(ex(0), 1, { value: "uno" });
    const order: string[] = [];
    rpc.mockImplementation(async (m: string) => (m === "data.rowTokens" ? { tokens: ["t"] } : { sql: "UPDATE ...", notes: [] }));
    ask.mockImplementationOnce((_dialog: unknown, answer: (v: boolean) => void) => {
      order.push("dialog");
      answer(false);
    });
    expect(await reviewChanges("tab1", EX, staging, (on) => order.push(on ? "reading" : "read"))).toBeNull();
    expect(order).toEqual(["reading", "read", "dialog"]);
    expect(toast).not.toHaveBeenCalled();
    rpc.mockImplementation(async (m: string) => {
      if (m === "data.rowTokens") return { tokens: ["t"] };
      throw new Error("bad sql");
    });
    const read = vi.fn();
    expect(await reviewChanges("tab1", EX, staging, read)).toBeNull();
    expect(read.mock.calls).toEqual([[true], [false]]);
  });

  it("returns false and toasts when the preview fails", async () => {
    const { staging } = setup();
    staging.setCell(ex(0), 1, { value: "uno" });
    rpc.mockImplementation(async (m: string) => {
      if (m === "data.rowTokens") return { tokens: ["t"] };
      throw new Error("bad sql");
    });
    expect(await reviewChanges("tab1", EX, staging)).toBeNull();
    expect(toast).toHaveBeenCalledWith("error", "bad sql");
  });

  it("refuses when values are invalid, the session is closed or token reads fail", async () => {
    const { staging } = setup();
    staging.setCell(ex(0), 1, { value: "waytoolong" }); // nvarchar(5)
    expect(await reviewChanges("tab1", EX, staging)).toBeNull();
    expect(toast).toHaveBeenLastCalledWith("error", expect.stringContaining("Fix this value first"));
    staging.revert([ex(0)]);
    staging.setCell(ex(0), 1, { value: "uno" });
    useExecutions.setState({ views: { [EX]: { ...view(EX), sessionId: "" } } });
    expect(await reviewChanges("tab1", EX, staging)).toBeNull();
    expect(toast).toHaveBeenLastCalledWith("error", expect.stringContaining("session is closed"));
    useExecutions.setState({ views: { [EX]: view(EX, { edits: { 0: editInfo() } }) } });
    rpc.mockRejectedValue(new Error("tokens down"));
    expect(await reviewChanges("tab1", EX, staging)).toBeNull();
    expect(toast).toHaveBeenLastCalledWith("error", "tokens down");
  });

  it("a staging whose results were closed never sends a patch (never guesses result set 0)", async () => {
    const { staging } = setup();
    staging.setCell(ex(0), 1, { value: "uno" });
    stagings.clear(); // disposeExecution dropped it while a dialog was open
    rpc.mockResolvedValue(okResult);
    expect(await applyChanges("tab1", EX, staging)).toBe(false);
    expect(rpc).not.toHaveBeenCalledWith("data.applyPatch", expect.anything());
    expect(toast).toHaveBeenLastCalledWith("error", "These results were closed. Re-run the query to edit them.");
  });

  it("an Apply marks the staging busy until it ends, whoever started it", async () => {
    const { staging } = setup();
    staging.setCell(ex(0), 1, { value: "uno" });
    let finish!: (v: unknown) => void;
    rpc.mockImplementation((m: string) => (m === "data.applyPatch" ? new Promise((r) => (finish = r)) : Promise.resolve({ tokens: ["t"] })));
    const p = applyChanges("tab1", EX, staging);
    expect(staging.busy).toBe(true);
    await vi.waitFor(() => expect(finish).toBeTypeOf("function"));
    finish(okResult);
    await p;
    expect(staging.busy).toBe(false);
  });

  it("token reads of two result sets do not cancel each other", async () => {
    vi.useFakeTimers();
    try {
      const { rs, staging } = setup();
      const rs1 = ordersSet(1);
      executionData.get(EX)!.resultSets.push(rs1);
      useExecutions.setState({ views: { [EX]: view(EX, { edits: { 0: editInfo(), 1: editInfo() } }) } });
      const other = stagingFor(EX, rs1, "mssql")!;
      expect(rs.index).toBe(0);
      staging.setCell(ex(0), 1, { value: "a" });
      other.setCell(ex(0), 1, { value: "b" });
      rpc.mockResolvedValue({ tokens: ["t"] });
      scheduleTokens(EX, staging);
      scheduleTokens(EX, other);
      await vi.advanceTimersByTimeAsync(350);
      const indexes = rpc.mock.calls.filter((c) => c[0] === "data.rowTokens").map((c) => c[1].resultIndex).sort();
      expect(indexes).toEqual([0, 1]);
    } finally {
      vi.useRealTimers();
    }
  });

  it("lists many problems with an ellipsis", async () => {
    const { staging } = setup();
    staging.setCell(ex(0), 1, { value: "waytoolong" });
    for (let i = 0; i < 4; i++) staging.addRow(); // each new row misses the NOT NULL name
    await reviewChanges("tab1", EX, staging);
    expect(toast.mock.calls.at(-1)![1]).toMatch(/Fix 5 values first: .*…$/);
  });

  it("drops edits of rows that changed on the server when the user agrees, and stops when nothing is left", async () => {
    const { staging } = setup();
    staging.setCell(ex(0), 1, { value: "uno" });
    rpc.mockResolvedValue({ tokens: [null] });
    answers(true);
    expect(await reviewChanges("tab1", EX, staging)).toBeNull();
    expect(ask.mock.calls[0][0]).toMatchObject({ kind: "confirm", title: "Rows changed on the server" });
    expect(staging.hasChanges).toBe(false);
  });

  it("keeps everything when the user declines to drop", async () => {
    const { staging } = setup();
    staging.setCell(ex(0), 1, { value: "uno" });
    rpc.mockResolvedValue({ tokens: [null] });
    answers(false);
    expect(await reviewChanges("tab1", EX, staging)).toBeNull();
    expect(staging.hasChanges).toBe(true);
  });
});

describe("applyChanges", () => {
  it("is a no-op without changes", async () => {
    const { staging } = setup();
    expect(await applyChanges("tab1", EX, staging)).toBe(true);
    expect(rpc).not.toHaveBeenCalled();
  });

  for (const engine of ["mssql", "pg"] as const) {
    it(`writes, commits the staging and notifies the grid (${engine})`, async () => {
      const { staging } = setup(engine);
      staging.setCell(ex(0), 1, { value: "uno" });
      const notify = vi.spyOn(executionData.get(EX)!, "notify");
      rpc.mockImplementation(async (m: string) => (m === "data.rowTokens" ? { tokens: ["t"] } : okResult));
      expect(await applyChanges("tab1", EX, staging)).toBe(true);
      expect(rpc).toHaveBeenCalledWith("data.applyPatch", expect.objectContaining({ forceOverwriteConflicts: false }));
      expect(staging.hasChanges).toBe(false);
      expect(staging.cell(ex(0), 1).value).toBe("uno");
      expect(toast).toHaveBeenCalledWith("success", "1 row written to dbo.orders.");
      expect(notify).toHaveBeenCalled();
    });
  }

  for (const outcome of ["written", "failed"] as const) {
    it(`edits made while an Apply is in flight are kept when it is ${outcome} (W2)`, async () => {
      const { staging } = setup();
      staging.setCell(ex(0), 1, { value: "uno" });
      let reply!: (v: unknown) => void;
      let fail!: (e: unknown) => void;
      rpc.mockImplementation((m: string) => (m === "data.applyPatch" ? new Promise((res, rej) => ((reply = res), (fail = rej))) : Promise.resolve({ tokens: ["t", "t"] })));
      const applied = applyChanges("tab1", EX, staging);
      await vi.waitFor(() => expect(reply).toBeDefined());
      // While the patch is on its way: a newer value of the cell being written, another row, a new row.
      staging.setCell(ex(0), 1, { value: "eins" });
      staging.setCell(ex(1), 2, { value: "9" });
      staging.addRow(new Map([[1, { value: "neu" }]]));
      if (outcome === "written") reply({ ...okResult });
      else fail(new RpcError("deadlock victim", -32000, "dbError"));
      expect(await applied).toBe(outcome === "written");
      if (outcome === "written") {
        // The server holds what was sent; the newer value is still staged over it, never shown as written.
        expect(staging.original(0, 1)).toBe("uno");
        expect(staging.cell(ex(0), 1)).toMatchObject({ value: "eins", staged: true });
      } else {
        expect(staging.cell(ex(0), 1)).toMatchObject({ value: "eins", staged: true });
        expect(staging.original(0, 1)).not.toBe("uno");
      }
      expect(staging.cell(ex(1), 2)).toMatchObject({ value: "9", staged: true });
      expect(staging.counts).toEqual({ updates: 2, inserts: 1, deletes: 0 });
      // The next Apply sends exactly what is still staged.
      rpc.mockImplementation(async (m: string) => (m === "data.rowTokens" ? { tokens: ["t", "t"] } : { ...okResult, appliedUpdates: 2, appliedInserts: 1 }));
      expect(await applyChanges("tab1", EX, staging)).toBe(true);
      const patch = rpc.mock.calls.filter((c) => c[0] === "data.applyPatch").at(-1)![1];
      expect(patch.updates.map((u: { changes: Record<string, unknown> }) => u.changes)).toEqual([{ name: { isNull: false, useDefault: false, text: "eins" } }, { qty: { isNull: false, useDefault: false, text: "9" } }]);
      expect(patch.inserts).toHaveLength(1);
      expect(staging.hasChanges).toBe(false);
    });
  }

  it("uses plural wording for several rows", async () => {
    const { staging } = setup();
    staging.setCell(ex(0), 1, { value: "uno" });
    rpc.mockImplementation(async (m: string) => (m === "data.rowTokens" ? { tokens: ["t"] } : { ...okResult, appliedUpdates: 2 }));
    await applyChanges("tab1", EX, staging);
    expect(toast).toHaveBeenCalledWith("success", "2 rows written to dbo.orders.");
  });

  it("Prod always shows the preview first; cancelling it writes nothing", async () => {
    const { staging } = setup("mssql", "prod");
    staging.setCell(ex(0), 1, { value: "uno" });
    rpc.mockImplementation(async (m: string) => (m === "data.rowTokens" ? { tokens: ["t"] } : m === "data.previewPatch" ? { sql: "x", notes: [] } : okResult));
    answers(false);
    expect(await applyChanges("tab1", EX, staging)).toBe(false);
    expect(rpc.mock.calls.some((c) => c[0] === "data.applyPatch")).toBe(false);
    answers(true);
    expect(await applyChanges("tab1", EX, staging)).toBe(true);
    // the patch written is the one the review showed: it is not built again after the dialog
    staging.setCell(ex(1), 1, { value: "dos" });
    rpc.mockClear();
    answers(true);
    expect(await applyChanges("tab1", EX, staging)).toBe(true);
    const calls = rpc.mock.calls.filter((c) => c[0] !== "data.rowTokens");
    expect(calls.map((c) => c[0])).toEqual(["data.previewPatch", "data.applyPatch"]);
    expect(calls[1][1]).toBe(calls[0][1]);
  });

  describe("Review SQL (the menu, off Prod) runs inside the Apply", () => {
    for (const engine of ["mssql", "pg"] as const) {
      it(`shows the SQL first and reports the read; Cancel writes nothing (${engine})`, async () => {
        const { staging } = setup(engine);
        staging.setCell(ex(0), 1, { value: "uno" });
        rpc.mockImplementation(async (m: string) => (m === "data.rowTokens" ? { tokens: ["t"] } : m === "data.previewPatch" ? { sql: "x", notes: [] } : okResult));
        const reading: boolean[] = [];
        answers(false);
        expect(await applyChanges("tab1", EX, staging, false, { onReading: (on) => reading.push(on) })).toBe(false);
        expect(ask.mock.calls.map((c) => c[0].kind)).toEqual(["gridPreview"]);
        expect(reading).toEqual([true, false]);
        expect(rpc.mock.calls.some((c) => c[0] === "data.applyPatch")).toBe(false);
        answers(true);
        expect(await applyChanges("tab1", EX, staging, false, {})).toBe(true);
        expect(rpc.mock.calls.filter((c) => c[0] === "data.applyPatch")).toHaveLength(1);
      });
    }

    it("an edit staged while the SQL is read is not written, stays staged, and the header counts what is written", async () => {
      const { staging } = setup();
      staging.setCell(ex(0), 1, { value: "uno" });
      staging.toggleDelete([ex(1)]);
      rpc.mockImplementation(async (m: string) => {
        if (m === "data.rowTokens") return { tokens: ["t", "t"] };
        if (m === "data.previewPatch") {
          // Keys still reach the grid while the SQL is read: undo the deletion and stage another value.
          staging.toggleDelete([ex(1)]);
          staging.setCell(ex(2), 2, { value: "9" });
          return { sql: "x", notes: ["Not checked for concurrent changes: na‮me."] };
        }
        return { ...okResult, appliedDeletes: 1 };
      });
      answers(true);
      expect(await applyChanges("tab1", EX, staging, false, {})).toBe(true);
      const d = ask.mock.calls[0][0];
      expect(d.title).toBe("Changes to dbo.orders: 1 updated, 0 new, 1 deleted");
      // Server notes are escaped too (PT9-2): this dialog is the Prod confirmation.
      expect(d.notes[0]).not.toContain("‮");
      const sent = rpc.mock.calls.find((c) => c[0] === "data.applyPatch")![1];
      expect(sent.deletes.map((x: { rowIndex: number }) => x.rowIndex)).toEqual([1]);
      expect(sent.updates.map((x: { rowIndex: number }) => x.rowIndex)).toEqual([0]);
      expect(staging.cell(ex(2), 2)).toMatchObject({ value: "9", staged: true });
    });

    it("a Ctrl+S while the review is open joins it: the new row is inserted once", async () => {
      const { staging } = setup();
      staging.addRow(new Map([[1, { value: "n" }]]));
      rpc.mockImplementation(async (m: string) => (m === "data.previewPatch" ? { sql: "INSERT ...", notes: [] } : { ok: true, appliedUpdates: 0, appliedInserts: 1, appliedDeletes: 0 }));
      let answer!: (ok: boolean) => void;
      ask.mockImplementation((_d, resolve) => (answer = resolve));
      const review = applyChanges("tab1", EX, staging, false, {});
      const ctrlS = applyChanges("tab1", EX, staging);
      expect(ctrlS).toBe(review);
      await vi.waitFor(() => expect(answer).toBeTypeOf("function"));
      answer(true);
      expect(await Promise.all([review, ctrlS])).toEqual([true, true]);
      expect(rpc.mock.calls.filter((c) => c[0] === "data.applyPatch")).toHaveLength(1);
      expect(staging.committed).toHaveLength(1);
    });

    it("the review header escapes the table's name (PT9-2)", async () => {
      const { staging } = setup();
      (staging.edit as { table: string }).table = "orders\u202Eevil";
      staging.setCell(ex(0), 1, { value: "uno" });
      rpc.mockImplementation(async (m: string) => (m === "data.rowTokens" ? { tokens: ["t"] } : { sql: "x", notes: [] }));
      answers(false);
      await applyChanges("tab1", EX, staging, false, {});
      expect(ask.mock.calls[0][0].title).not.toContain("\u202E");
      expect(ask.mock.calls[0][0].title).toContain("Changes to dbo.orders");
    });
  });

  describe("Prod: the review is the production confirmation (one dialog, not two)", () => {
    const guard = (reason: string, findings: unknown[] = []) => ({ reason, profileName: "Billing", server: "db1", database: "sales", findings });

    for (const engine of ["mssql", "pg"] as const) {
      it(`a write: the review shows the target, and its Apply sends confirmedProd, so no guard dialog follows (${engine})`, async () => {
        const { staging } = setup(engine, "prod");
        staging.setCell(ex(0), 1, { value: "uno" });
        const sent: { p: boolean; d: boolean }[] = [];
        rpc.mockImplementation(async (m: string, p: { confirmedProd: boolean; confirmedDestructive: boolean }) => {
          if (m === "data.rowTokens") return { tokens: ["t"] };
          if (m === "data.previewPatch") return { sql: "UPDATE ...", notes: [], guard: guard("prodWrite") };
          sent.push({ p: p.confirmedProd, d: p.confirmedDestructive });
          // The sidecar still decides: without the flag it blocks.
          return p.confirmedProd ? okResult : { ok: false, appliedUpdates: 0, appliedInserts: 0, appliedDeletes: 0, blocked: guard("prodWrite") };
        });
        answers(true);
        expect(await applyChanges("tab1", EX, staging)).toBe(true);
        expect(ask.mock.calls.map((c) => c[0].kind)).toEqual(["gridPreview"]);
        expect(ask.mock.calls[0][0].guard).toMatchObject({ reason: "prodWrite", profileName: "Billing" });
        expect(sent).toEqual([{ p: true, d: false }]);
      });
    }

    it("deleting rows: Apply sends confirmedDestructive (the one destructive confirmation)", async () => {
      const { staging } = setup("mssql", "prod");
      staging.toggleDelete([ex(0)]);
      const sent: { p: boolean; d: boolean }[] = [];
      rpc.mockImplementation(async (m: string, p: { confirmedProd: boolean; confirmedDestructive: boolean }) => {
        if (m === "data.rowTokens") return { tokens: ["t"] };
        if (m === "data.previewPatch") return { sql: "DELETE ...", notes: [], guard: guard("destructive", [{ rule: "delete", line: 0, column: 0, description: "Deletes 1 row(s)" }]) };
        sent.push({ p: p.confirmedProd, d: p.confirmedDestructive });
        return { ...okResult, appliedUpdates: 0, appliedDeletes: 1 };
      });
      answers(true);
      expect(await applyChanges("tab1", EX, staging)).toBe(true);
      expect(ask).toHaveBeenCalledTimes(1);
      expect(sent).toEqual([{ p: false, d: true }]);
    });

    it("Cancel in the review writes nothing and confirms nothing", async () => {
      const { staging } = setup("mssql", "prod");
      staging.setCell(ex(0), 1, { value: "uno" });
      rpc.mockImplementation(async (m: string) => (m === "data.rowTokens" ? { tokens: ["t"] } : m === "data.previewPatch" ? { sql: "x", notes: [], guard: guard("prodWrite") } : okResult));
      answers(false);
      expect(await applyChanges("tab1", EX, staging)).toBe(false);
      expect(rpc.mock.calls.some((c) => c[0] === "data.applyPatch")).toBe(false);
      expect(staging.hasChanges).toBe(true);
    });

    it("a block the review did not show (Production confirmations off when previewed, on at Apply) still opens the guard dialog", async () => {
      const { staging } = setup("mssql", "prod");
      staging.setCell(ex(0), 1, { value: "uno" });
      const sent: boolean[] = [];
      rpc.mockImplementation(async (m: string, p: { confirmedProd: boolean }) => {
        if (m === "data.rowTokens") return { tokens: ["t"] };
        if (m === "data.previewPatch") return { sql: "x", notes: [] };
        sent.push(p.confirmedProd);
        return p.confirmedProd ? okResult : { ok: false, appliedUpdates: 0, appliedInserts: 0, appliedDeletes: 0, blocked: guard("prodWrite") };
      });
      answers(true, true);
      expect(await applyChanges("tab1", EX, staging)).toBe(true);
      expect(ask.mock.calls.map((c) => c[0].kind)).toEqual(["gridPreview", "guard"]);
      expect(ask.mock.calls[0][0].guard).toBeUndefined();
      expect(sent).toEqual([false, true]);
    });

    it("a staging profile still reviews, with no production confirmation", async () => {
      const { staging } = setup("pg", "staging");
      staging.setCell(ex(0), 1, { value: "uno" });
      rpc.mockImplementation(async (m: string) => (m === "data.rowTokens" ? { tokens: ["t"] } : m === "data.previewPatch" ? { sql: "x", notes: [], guard: null } : okResult));
      answers(true);
      expect(await applyChanges("tab1", EX, staging)).toBe(true);
      expect(ask.mock.calls[0][0]).toMatchObject({ kind: "gridPreview", guard: undefined });
      const patch = rpc.mock.calls.find((c) => c[0] === "data.applyPatch")![1];
      expect(patch).toMatchObject({ confirmedProd: false, confirmedDestructive: false });
    });
  });

  it("asks for guard confirmations: destructive and prod set the matching flag, declining stops", async () => {
    const { staging } = setup();
    staging.setCell(ex(0), 1, { value: "uno" });
    const seen: { d: boolean; p: boolean }[] = [];
    rpc.mockImplementation(async (m: string, p: { confirmedDestructive: boolean; confirmedProd: boolean }) => {
      if (m === "data.rowTokens") return { tokens: ["t"] };
      seen.push({ d: p.confirmedDestructive, p: p.confirmedProd });
      if (seen.length === 1) return { ok: false, appliedUpdates: 0, appliedInserts: 0, appliedDeletes: 0, blocked: { reason: "destructive" } };
      if (seen.length === 2) return { ok: false, appliedUpdates: 0, appliedInserts: 0, appliedDeletes: 0, blocked: { reason: "prod" } };
      return okResult;
    });
    answers(true, true);
    expect(await applyChanges("tab1", EX, staging)).toBe(true);
    expect(seen).toEqual([{ d: false, p: false }, { d: true, p: false }, { d: true, p: true }]);
    staging.setCell(ex(0), 1, { value: "x" });
    seen.length = 0;
    answers(false);
    expect(await applyChanges("tab1", EX, staging)).toBe(false);
  });

  it("gives up when the guard keeps blocking", async () => {
    const { staging } = setup();
    staging.setCell(ex(0), 1, { value: "uno" });
    rpc.mockImplementation(async (m: string) => (m === "data.rowTokens" ? { tokens: ["t"] } : { ok: false, appliedUpdates: 0, appliedInserts: 0, appliedDeletes: 0, blocked: { reason: "prod" } }));
    answers(true, true, true);
    expect(await applyChanges("tab1", EX, staging)).toBe(false);
  });

  it("reports sidecar failures; known codes without a prefix", async () => {
    const { staging } = setup();
    staging.setCell(ex(0), 1, { value: "uno" });
    rpc.mockImplementation(async (m: string) => {
      if (m === "data.rowTokens") return { tokens: ["t"] };
      throw new RpcError("Result closed", 1, "resultClosed");
    });
    expect(await applyChanges("tab1", EX, staging)).toBe(false);
    expect(toast).toHaveBeenLastCalledWith("error", "Result closed");
    rpc.mockImplementation(async (m: string) => {
      if (m === "data.rowTokens") return { tokens: ["t"] };
      throw new Error("deadlock");
    });
    expect(await applyChanges("tab1", EX, staging)).toBe(false);
    expect(toast).toHaveBeenLastCalledWith("error", "Could not apply: deadlock");
  });

  it("two Ctrl+S before the reply send one patch: the second joins the first (H6)", async () => {
    const { staging } = setup();
    staging.addRow(new Map([[1, { value: "n" }]]));
    let reply!: (v: unknown) => void;
    rpc.mockImplementation((m: string) => (m === "data.applyPatch" ? new Promise((res) => (reply = res)) : Promise.resolve({ tokens: [] })));
    const first = applyChanges("tab1", EX, staging);
    const second = applyChanges("tab1", EX, staging);
    expect(second).toBe(first);
    await vi.waitFor(() => expect(reply).toBeDefined());
    reply({ ok: true, appliedUpdates: 0, appliedInserts: 1, appliedDeletes: 0, insertedKeys: { 0: [{ text: "9" }] } });
    expect(await Promise.all([first, second])).toEqual([true, true]);
    expect(rpc.mock.calls.filter((c) => c[0] === "data.applyPatch")).toHaveLength(1);
    expect(staging.hasChanges).toBe(false);
    // Once it is done, a new Apply runs again.
    staging.addRow(new Map([[1, { value: "m" }]]));
    rpc.mockResolvedValue({ ok: true, appliedUpdates: 0, appliedInserts: 1, appliedDeletes: 0 });
    expect(await applyChanges("tab1", EX, staging)).toBe(true);
    expect(rpc.mock.calls.filter((c) => c[0] === "data.applyPatch")).toHaveLength(2);
  });

  it("a cancelled Apply keeps the staged rows for a retry and says nothing was written", async () => {
    const { staging } = setup();
    staging.addRow(new Map([[1, { value: "n" }]]));
    rpc.mockRejectedValueOnce(new RpcError("The grid changes were cancelled and rolled back: nothing was written.", 1, "cancelled"));
    expect(await applyChanges("tab1", EX, staging)).toBe(false);
    expect(toast).toHaveBeenLastCalledWith("warn", "The grid changes were cancelled and rolled back: nothing was written.");
    expect(staging.hasChanges).toBe(true);
    rpc.mockResolvedValue({ ok: true, appliedUpdates: 0, appliedInserts: 1, appliedDeletes: 0 });
    expect(await applyChanges("tab1", EX, staging)).toBe(true);
  });

  it("a commit cut short blocks every later Apply of the staging, so its inserts are never sent twice (H5)", async () => {
    const { staging } = setup();
    staging.addRow(new Map([[1, { value: "n" }]]));
    const unknown = "The connection failed while the grid changes were being committed, so whether they were written is unknown.";
    rpc.mockRejectedValueOnce(new RpcError(unknown, 1, "outcomeUnknown"));
    expect(await applyChanges("tab1", EX, staging)).toBe(false);
    expect(toast).toHaveBeenLastCalledWith("error", unknown);
    rpc.mockReset();
    expect(await applyChanges("tab1", EX, staging)).toBe(false);
    expect(rpc).not.toHaveBeenCalled();
    expect(toast).toHaveBeenLastCalledWith("error", unknown);
    // Discarding is still possible.
    staging.discardAll();
    expect(staging.hasChanges).toBe(false);
  });

  it("a row-level error is shown and nothing is written", async () => {
    const { staging } = setup();
    staging.addRow(new Map([[1, { value: "n" }]]));
    rpc.mockResolvedValue({ ok: false, appliedUpdates: 0, appliedInserts: 0, appliedDeletes: 0, conflicts: [{ rowIndex: 0, insert: true, reason: "error", message: "duplicate key" }] });
    expect(await applyChanges("tab1", EX, staging)).toBe(false);
    expect(toast).toHaveBeenLastCalledWith("error", "New row 1: duplicate key Nothing was written.");
    rpc.mockResolvedValue({ ok: false, appliedUpdates: 0, appliedInserts: 0, appliedDeletes: 0, error: "boom", conflicts: [{ rowIndex: 4, insert: false, reason: "error" }] });
    await applyChanges("tab1", EX, staging);
    expect(toast).toHaveBeenLastCalledWith("error", "Row 5: boom Nothing was written.");
  });

  describe("conflicts", () => {
    const conflict = (rows: { rowIndex: number; reason: string }[]) => ({ ok: false, appliedUpdates: 0, appliedInserts: 0, appliedDeletes: 0, conflicts: rows.map((r) => ({ insert: false, ...r })) });

    it("cancel keeps the edits", async () => {
      const { staging } = setup();
      staging.setCell(ex(0), 1, { value: "uno" });
      rpc.mockImplementation(async (m: string) => (m === "data.rowTokens" ? { tokens: ["t"] } : conflict([{ rowIndex: 0, reason: "changedOnServer" }])));
      answers("cancel");
      expect(await applyChanges("tab1", EX, staging)).toBe(false);
      expect(ask.mock.calls[0][0].kind).toBe("gridConflicts");
      expect(staging.hasChanges).toBe(true);
    });

    it("discard drops the conflicting rows, marks them and applies the rest", async () => {
      const { staging } = setup();
      staging.setCell(ex(0), 1, { value: "uno" });
      staging.setCell(ex(1), 1, { value: "dos" });
      let patches = 0;
      rpc.mockImplementation(async (m: string) => {
        if (m === "data.rowTokens") return { tokens: ["t", "t"] };
        return patches++ === 0 ? conflict([{ rowIndex: 0, reason: "changedOnServer" }]) : okResult;
      });
      answers("discard");
      expect(await applyChanges("tab1", EX, staging)).toBe(true);
      expect(staging.conflicted.has(0)).toBe(true);
      expect(patches).toBe(2);
    });

    it("discard of the only edited row ends without a second apply", async () => {
      const { staging } = setup();
      staging.setCell(ex(0), 1, { value: "uno" });
      rpc.mockImplementation(async (m: string) => (m === "data.rowTokens" ? { tokens: ["t"] } : conflict([{ rowIndex: 0, reason: "changedOnServer" }])));
      answers("discard");
      expect(await applyChanges("tab1", EX, staging)).toBe(false);
    });

    it("overwrite re-applies with force and skips rows deleted on the server", async () => {
      const { staging } = setup();
      staging.setCell(ex(0), 1, { value: "uno" });
      staging.setCell(ex(1), 1, { value: "dos" });
      const forced: boolean[] = [];
      rpc.mockImplementation(async (m: string, p: { forceOverwriteConflicts: boolean }) => {
        if (m === "data.rowTokens") return { tokens: ["t", "t"] };
        forced.push(p.forceOverwriteConflicts);
        return forced.length === 1 ? conflict([{ rowIndex: 0, reason: "changedOnServer" }, { rowIndex: 1, reason: "deletedOnServer" }]) : okResult;
      });
      answers("overwrite");
      expect(await applyChanges("tab1", EX, staging)).toBe(true);
      expect(forced).toEqual([false, true]);
      expect(staging.edits.has(1)).toBe(false);
    });

    it("Prod: Overwrite shows the forced patch's SQL, and that review is its one production confirmation", async () => {
      // Regression: the forced patch (its WHERE differs from the reviewed one) was confirmed only by the target-only
      // guard dialog, without the SQL.
      for (const engine of ["mssql", "pg"] as const) {
        const { staging } = setup(engine, "prod");
        staging.setCell(ex(0), 1, { value: "uno" });
        const previews: boolean[] = [];
        const sent: { force: boolean; p: boolean }[] = [];
        rpc.mockImplementation(async (m: string, p: { forceOverwriteConflicts: boolean; confirmedProd: boolean }) => {
          if (m === "data.rowTokens") return { tokens: ["t"] };
          if (m === "data.previewPatch") {
            previews.push(p.forceOverwriteConflicts);
            return { sql: p.forceOverwriteConflicts ? "UPDATE … (no version check)" : "UPDATE … WHERE ver = @v", notes: [], guard: { reason: "prodWrite", profileName: "Billing", server: "db1", database: "sales", findings: [] } };
          }
          sent.push({ force: p.forceOverwriteConflicts, p: p.confirmedProd });
          if (!p.confirmedProd) return { ok: false, appliedUpdates: 0, appliedInserts: 0, appliedDeletes: 0, blocked: { reason: "prodWrite" } };
          return sent.length === 1 ? conflict([{ rowIndex: 0, reason: "changedOnServer" }]) : okResult;
        });
        answers(true, "overwrite", true);
        expect(await applyChanges("tab1", EX, staging)).toBe(true);
        expect(ask.mock.calls.map((c) => c[0].kind)).toEqual(["gridPreview", "gridConflicts", "gridPreview"]);
        expect(ask.mock.calls[2][0].sql).toBe("UPDATE … (no version check)");
        expect(previews).toEqual([false, true]);
        expect(sent).toEqual([{ force: false, p: true }, { force: true, p: true }]);
      }
    });

    it("Prod: Cancel in the forced patch's review writes nothing and keeps the edits", async () => {
      const { staging } = setup("mssql", "prod");
      staging.setCell(ex(0), 1, { value: "uno" });
      let patches = 0;
      rpc.mockImplementation(async (m: string) => {
        if (m === "data.rowTokens") return { tokens: ["t"] };
        if (m === "data.previewPatch") return { sql: "x", notes: [], guard: { reason: "prodWrite" } };
        patches++;
        return conflict([{ rowIndex: 0, reason: "changedOnServer" }]);
      });
      answers(true, "overwrite", false);
      expect(await applyChanges("tab1", EX, staging)).toBe(false);
      expect(patches).toBe(1);
      expect(staging.hasChanges).toBe(true);
    });

    it("off Prod and staging, Overwrite still writes without a review", async () => {
      const { staging } = setup("pg", "dev");
      staging.setCell(ex(0), 1, { value: "uno" });
      let patches = 0;
      rpc.mockImplementation(async (m: string) => {
        if (m === "data.rowTokens") return { tokens: ["t"] };
        return patches++ === 0 ? conflict([{ rowIndex: 0, reason: "changedOnServer" }]) : okResult;
      });
      answers("overwrite");
      expect(await applyChanges("tab1", EX, staging)).toBe(true);
      expect(ask.mock.calls.map((c) => c[0].kind)).toEqual(["gridConflicts"]);
      expect(rpc.mock.calls.some((c) => c[0] === "data.previewPatch")).toBe(false);
    });

    it("overwrite with only deleted rows leaves nothing to apply", async () => {
      const { staging } = setup();
      staging.setCell(ex(1), 1, { value: "dos" });
      rpc.mockImplementation(async (m: string) => (m === "data.rowTokens" ? { tokens: ["t"] } : conflict([{ rowIndex: 1, reason: "deletedOnServer" }])));
      answers("overwrite");
      expect(await applyChanges("tab1", EX, staging)).toBe(false);
    });
  });
});

describe("resolvePendingEdits", () => {
  it("is true for unknown tabs and tabs without staged changes", async () => {
    setup();
    expect(await resolvePendingEdits("missing")).toBe(true);
    expect(await resolvePendingEdits("tab1")).toBe(true);
    expect(ask).not.toHaveBeenCalled();
  });

  it("cancel keeps, discard clears, apply writes", async () => {
    const { staging } = setup();
    staging.setCell(ex(0), 1, { value: "uno" });
    staging.addRow();
    answers("cancel");
    expect(await resolvePendingEdits("tab1")).toBe(false);
    expect(ask.mock.calls[0][0].summary).toBe("1 updated, 1 new and 0 deleted row(s) are staged in the grid and not written yet.");
    expect(staging.hasChanges).toBe(true);
    answers("discard");
    expect(await resolvePendingEdits("tab1")).toBe(true);
    expect(staging.hasChanges).toBe(false);

    staging.setCell(ex(0), 1, { value: "uno" });
    rpc.mockImplementation(async (m: string) => (m === "data.rowTokens" ? { tokens: ["t"] } : okResult));
    answers("apply");
    expect(await resolvePendingEdits("tab1")).toBe(true);
    expect(rpc.mock.calls.some((c) => c[0] === "data.applyPatch")).toBe(true);
  });

  it("apply fails the close when a write fails", async () => {
    const { staging } = setup();
    staging.setCell(ex(0), 1, { value: "uno" });
    rpc.mockImplementation(async (m: string) => {
      if (m === "data.rowTokens") return { tokens: ["t"] };
      throw new Error("no");
    });
    answers("apply");
    expect(await resolvePendingEdits("tab1")).toBe(false);
    expect(stagings.has(stagingKey(EX, 0))).toBe(true);
  });
});
