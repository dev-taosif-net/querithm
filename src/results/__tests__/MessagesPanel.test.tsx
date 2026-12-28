// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { act, cleanup, fireEvent, render, screen, within } from "@testing-library/react";
import { ENGINE_LIST, ENGINES } from "../../engines";
import type { Engine, ServerMessage } from "../../ipc/contract";

const { editor } = vi.hoisted(() => ({
  editor: { revealLineInCenter: vi.fn(), setPosition: vi.fn(), focus: vi.fn() },
}));
vi.mock("../../editor/editors", () => ({ editorForTab: (id: string) => (id === "tab1" ? editor : undefined) }));
vi.mock("../../app/actions", () => ({ runQuery: vi.fn(), setBottomTab: vi.fn(), showRun: vi.fn() }));
vi.mock("../export", () => ({ exportFormats: [], exportResultSet: vi.fn() }));
vi.mock("../gridEdit", () => ({ applyChanges: vi.fn(), reviewChanges: vi.fn(), scheduleTokens: vi.fn(), stagingFor: vi.fn() }));

import { useExecutions } from "../../store/executions";
import { useProfiles } from "../../store/profiles";
import { useTabs } from "../../store/tabs";
import { executionData } from "../model";
import { fmtMs, MessagesPanel, WINDOW_AFTER } from "../MessagesPanel";
import { ordersSet, registerExecution, view } from "./fixtures";
import { stagings } from "../staging";
import { useUi } from "../../store/ui";
import { openRowPopups } from "../../app/__tests__/rowPopups";
import { stubLedgerLayout } from "../../app/__tests__/ledgerLayout";

const tab = (over = {}) => ({ id: "tab1", activeExecutionId: "e1", executions: ["e1"], ...over }) as never;
/** Opens (or closes) the `<details>` whose summary shows `title`, as a click on its summary does. */
const openSection = (title: string, open = true) => {
  const d = screen.getByText(title).closest("details")!;
  act(() => {
    d.open = open;
    d.dispatchEvent(new Event("toggle"));
  });
};
const msg = (over: Record<string, unknown> = {}) => ({ executionId: "e1", severity: "info", message: "hello", batchIndex: 0, ts: 1_700_000_000_000, ...over }) as never;

beforeEach(() => {
  Object.values(editor).forEach((f) => f.mockClear());
  executionData.clear();
  useProfiles.setState({ profiles: [{ id: "ms", engine: "mssql", environment: "dev" } as never, { id: "pg", engine: "pg", environment: "dev" } as never] });
});
afterEach(cleanup);

describe("fmtMs", () => {
  it("formats ms, seconds and minutes", () => {
    expect(fmtMs(null)).toBe("—");
    expect(fmtMs(undefined)).toBe("—");
    expect(fmtMs(12.4)).toBe("12 ms");
    expect(fmtMs(1500)).toBe("1.50 s");
    expect(fmtMs(125_000)).toBe("2:05 min");
  });
});

describe("MessagesPanel", () => {
  it("shows a hint without an execution", () => {
    useExecutions.setState({ views: {} });
    render(<MessagesPanel tab={tab({ activeExecutionId: undefined })} />);
    expect(screen.getByText(/Messages from the server/)).toBeTruthy();
  });

  it("lines the webview wrote itself (a refused statement) end with Not run, not a run summary", () => {
    useExecutions.setState({ views: { e1: view("e1", { state: "failed", notRun: true, elapsedMs: 0, messages: [msg({ severity: "error", message: "ATTACH and DETACH are not available." })] }) } });
    render(<MessagesPanel tab={tab()} />);
    expect(screen.getByText("ATTACH and DETACH are not available.").className).toContain("text-err");
    expect(screen.getByText("Not run")).toBeTruthy();
    expect(screen.queryByText(/Completed with errors/)).toBeNull();
  });

  it("renders messages with severity classes and SQL Server error details", () => {
    useExecutions.setState({
      views: {
        e1: view("e1", {
          state: "failed",
          messages: [
            msg({ message: "printed" }),
            msg({ severity: "warning", message: "careful" }),
            msg({ severity: "error", message: "Incorrect syntax", number: 102, class: 15, state: 1, procedure: "sp_x", line: 3, editorLine: 7 }),
            msg({ severity: "error", message: "plain error" }),
          ],
        }),
      },
    });
    render(<MessagesPanel tab={tab()} />);
    expect(screen.getByText("careful").className).toContain("text-warn");
    expect(screen.getByText("Incorrect syntax").className).toContain("text-err");
    expect(screen.getByText(/Msg 102, Level 15, State 1, Procedure sp_x, Line 3 \(editor line 7\)/)).toBeTruthy();
    expect(screen.getByText("plain error").textContent).not.toContain("Msg");
    expect(screen.getByText(/Completed with errors/)).toBeTruthy();
    // Timestamps are read (when did this print?): the muted tier, never the faint one.
    const stamps = [...document.querySelectorAll("span.mr-2")];
    expect(stamps.length).toBeGreaterThanOrEqual(5);
    for (const t of stamps) expect(t.className).toContain("text-muted");
    expect(document.querySelector(".text-faint")).toBeNull();
  });

  it("clicking a message with an editor line reveals it in that tab's editor", () => {
    useExecutions.setState({ views: { e1: view("e1", { messages: [msg({ message: "boom", severity: "error", editorLine: 9 }), msg({ message: "nolink" })] }) } });
    render(<MessagesPanel tab={tab()} />);
    fireEvent.click(screen.getByText("nolink"));
    expect(editor.revealLineInCenter).not.toHaveBeenCalled();
    fireEvent.click(screen.getByText("boom"));
    expect(editor.revealLineInCenter).toHaveBeenCalledWith(9);
    expect(editor.setPosition).toHaveBeenCalledWith({ lineNumber: 9, column: 1 });
    expect(editor.focus).toHaveBeenCalled();
  });

  it("every popup of the tool row opens outside the row", () => {
    useExecutions.setState({ views: { e1: view("e1", { messages: [msg({ message: "boom", severity: "error" })] }) } });
    render(<MessagesPanel tab={tab()} />);
    expect(openRowPopups()).toEqual(["Copy options"]);
  });

  it("clicking in a tab without an editor does not throw", () => {
    useExecutions.setState({ views: { e1: view("e1", { messages: [msg({ message: "boom", editorLine: 2 })] }) } });
    render(<MessagesPanel tab={tab({ id: "other" })} />);
    fireEvent.click(screen.getByText("boom"));
    expect(editor.revealLineInCenter).not.toHaveBeenCalled();
  });

  it("summarizes completion: done, cancelled, row counts and server times", () => {
    useExecutions.setState({ views: { e1: view("e1", { state: "done", affectedRows: 1234, elapsedMs: 1500, serverElapsedMs: 900, serverCpuMs: 50 }) } });
    const { rerender } = render(<MessagesPanel tab={tab()} />);
    expect(screen.getByText(/Completed/).textContent).toContain("1,234 row(s) affected · client 1.50 s · server 900 ms (CPU 50 ms)");
    useExecutions.setState({ views: { e1: view("e1", { state: "cancelled", elapsedMs: 10 }) } });
    rerender(<MessagesPanel tab={tab()} />);
    expect(screen.getByText(/Cancelled by user/).className).toContain("text-warn");
    useExecutions.setState({ views: { e1: view("e1", { state: "running" }) } });
    rerender(<MessagesPanel tab={tab()} />);
    expect(screen.queryByText(/Completed/)).toBeNull();
  });

  it("renders STATISTICS IO and TIME tables (SQL Server)", () => {
    useExecutions.setState({
      views: {
        e1: view("e1", {
          statistics: [
            { batchIndex: 0, kind: "io", table: "Orders", scanCount: 1, logicalReads: 1200, physicalReads: 3, readAheadReads: 4, lobLogicalReads: 5 },
            { batchIndex: 0, kind: "compile", cpuMs: 2, elapsedMs: 3 },
            { batchIndex: 1, kind: "execution", cpuMs: 8, elapsedMs: 9 },
          ],
        }),
      },
    });
    render(<MessagesPanel tab={tab()} />);
    expect(screen.getByText("STATISTICS IO")).toBeTruthy();
    expect(screen.getByText("STATISTICS TIME")).toBeTruthy();
    openSection("STATISTICS IO");
    openSection("STATISTICS TIME");
    expect(screen.getByText("Orders")).toBeTruthy();
    expect(screen.getByText("1,200")).toBeTruthy();
    expect(screen.getByText("parse & compile")).toBeTruthy();
    expect(screen.getByText("execution")).toBeTruthy();
  });

  // Performance stress 2026-11-30 P1: a 100,000-iteration loop sent 300,004 rows; a closed section built a <tr> for each.
  it("a closed statistics section builds no rows; opening it shows them, closing it drops them again", () => {
    const statistics = Array.from({ length: 1_000 }, (_, i) => ({ batchIndex: 0, kind: i % 2 ? "time" : "compile", cpuMs: 1, elapsedMs: 2 }));
    useExecutions.setState({ views: { e1: view("e1", { statistics: statistics as never }) } });
    render(<MessagesPanel tab={tab()} />);
    expect(document.querySelectorAll("tbody tr")).toHaveLength(0);
    openSection("STATISTICS TIME");
    expect(document.querySelectorAll("tbody tr")).toHaveLength(1_000);
    openSection("STATISTICS TIME", false);
    expect(document.querySelectorAll("tbody tr")).toHaveLength(0);
  });

  it("the summary lines count every statistics row the run sent, and say how many rows were not kept", () => {
    useExecutions.setState({
      views: {
        e1: view("e1", {
          statistics: [
            { batchIndex: 0, kind: "io", table: "Orders", logicalReads: 3 },
            { batchIndex: 0, kind: "time", cpuMs: 2, elapsedMs: 5 },
          ],
          statisticsOmitted: 299_002,
          statisticsTotals: { ioRows: 100_001, logicalReads: 300_003, timeRows: 200_003, cpuMs: 400_006 },
        }),
      },
    });
    render(<MessagesPanel tab={tab()} />);
    expect(screen.getByText("STATISTICS IO").parentElement!.textContent).toBe("STATISTICS IO · 100,001 tables · 300,003 logical reads");
    expect(screen.getByText("STATISTICS TIME").parentElement!.textContent).toBe("STATISTICS TIME · 200,003 phases · CPU 400,006 ms");
    // Each section counts its own missing rows.
    openSection("STATISTICS TIME");
    expect(document.querySelector("[data-q-stats-omitted]")?.textContent).toBe("200,002 more rows were not kept (a run keeps its first 2 statistics rows); the totals above count every row.");
    openSection("STATISTICS TIME", false);
    openSection("STATISTICS IO");
    expect(document.querySelector("[data-q-stats-omitted]")?.textContent).toBe("100,000 more rows were not kept (a run keeps its first 2 statistics rows); the totals above count every row.");
  });

  it("a section the engine kept every row of says nothing about missing rows", () => {
    useExecutions.setState({
      views: { e1: view("e1", { statistics: [{ batchIndex: 0, kind: "time", cpuMs: 1, elapsedMs: 1 }], statisticsTotals: { ioRows: 0, logicalReads: 0, timeRows: 1, cpuMs: 1 } }) },
    });
    render(<MessagesPanel tab={tab()} />);
    openSection("STATISTICS TIME");
    expect(document.querySelector("[data-q-stats-omitted]")).toBeNull();
  });

  it("a run whose rows the result budget released keeps its set markers and says the rows were cleared (P3)", () => {
    useExecutions.setState({ views: { e1: view("e1", { state: "done", released: true, resultSetCount: 1, setAfter: { 0: 1 }, messages: [msg({ message: "printed" })] }) } });
    render(<MessagesPanel tab={tab()} />);
    expect(screen.getByText(/Result set 1 began/)).toBeTruthy();
    expect(document.querySelector("[data-q-released]")?.textContent).toMatch(/cleared to save memory/);
  });

  it("Clear empties the statistics sections too, their totals included", () => {
    useExecutions.setState({
      views: {
        e1: view("e1", {
          messages: [msg({ message: "printed" })],
          statistics: [{ batchIndex: 0, kind: "time", cpuMs: 2, elapsedMs: 5 }],
          statisticsOmitted: 10,
          statisticsTotals: { ioRows: 0, logicalReads: 0, timeRows: 11, cpuMs: 22 },
        }),
      },
    });
    render(<MessagesPanel tab={tab()} />);
    expect(screen.getByText("STATISTICS TIME")).toBeTruthy();
    fireEvent.click(screen.getByText("Clear"));
    expect(screen.queryByText("STATISTICS TIME")).toBeNull();
    expect(useExecutions.getState().views.e1.statisticsTotals).toBeNull();
  });

  it("PostgreSQL notices render as plain messages without statistics tables", () => {
    useExecutions.setState({ views: { e1: view("e1", { messages: [msg({ message: "NOTICE: table exists, skipping" })] }) } });
    render(<MessagesPanel tab={tab({ profileId: "pg" })} />);
    expect(screen.getByText("NOTICE: table exists, skipping")).toBeTruthy();
    expect(screen.queryByText("STATISTICS IO")).toBeNull();
    expect(screen.queryByText("STATISTICS TIME")).toBeNull();
    // The gap is said, with what PostgreSQL offers instead.
    expect(document.querySelector("[data-q-capability='statistics']")?.textContent).toMatch(/SQL Server only.*on PostgreSQL, Plan › Actual/);
  });

  // Seen in the Cassandra smoke (Phase D8 S9): it named a plan on every engine, also where Plan is off or has no actual one.
  it.each(ENGINE_LIST.filter((e) => !ENGINES[e].statisticsIo))("%s: the line about read statistics names only what the engine has", (engine) => {
    useProfiles.setState({ profiles: [{ id: "p", engine, environment: "dev" } as never] });
    useExecutions.setState({ views: { e1: view("e1", { messages: [msg({ message: "printed" })] }) } });
    render(<MessagesPanel tab={tab({ profileId: "p" })} />);
    const name = ENGINES[engine].shortLabel;
    const instead: Partial<Record<Engine, string>> = {
      cassandra: `; on ${name}, Tracing shows the steps a statement needed.`,
      sqlite: ".", clickHouse: ".",
    };
    expect(document.querySelector("[data-q-capability='statistics']")?.textContent)
      .toBe(`Read statistics are SQL Server only (STATISTICS IO / TIME)${instead[engine] ?? `; on ${name}, Plan › Actual shows the work per operator.`}`);
  });

  it("the line about read statistics speaks of the run's engine, not of the one the tab moved to", () => {
    useProfiles.setState({ profiles: [{ id: "p", engine: "cassandra", environment: "dev" } as never] });
    const line = () => document.querySelector("[data-q-capability='statistics']")?.textContent;
    useExecutions.setState({ views: { e1: view("e1", { engine: "mssql", messages: [msg({ message: "printed" })] }) } });
    const { unmount } = render(<MessagesPanel tab={tab({ profileId: "p" })} />);
    expect(line()).toBeUndefined();
    unmount();
    useExecutions.setState({ views: { e1: view("e1", { engine: "pg", messages: [msg({ message: "printed" })] }) } });
    render(<MessagesPanel tab={tab({ profileId: "p" })} />);
    expect(line()).toMatch(/on PostgreSQL, Plan › Actual/);
  });

  it("STATISTICS IO / TIME and Diagnostics collapse to one summary line each", () => {
    useExecutions.setState({
      views: {
        e1: view("e1", {
          statistics: [
            { batchIndex: 0, kind: "io", table: "Orders", scanCount: 1, logicalReads: 1200, physicalReads: 3, readAheadReads: 4, lobLogicalReads: 5 },
            { batchIndex: 0, kind: "io", table: "Lines", scanCount: 1, logicalReads: 4, physicalReads: 0, readAheadReads: 0, lobLogicalReads: 0 },
            { batchIndex: 0, kind: "execution", cpuMs: 8, elapsedMs: 9 },
          ],
        }),
      },
    });
    registerExecution("e1", ordersSet(0));
    render(<MessagesPanel tab={tab({ profileId: "ms" })} />);
    const summaries = [...document.querySelectorAll("summary")].map((x) => x.textContent);
    expect(summaries).toEqual(["STATISTICS IO · 2 tables · 1,204 logical reads", "STATISTICS TIME · 1 phase · CPU 8 ms", "Diagnostics · Arrow stream · 1 batch · 1 result set"]);
    for (const d of document.querySelectorAll("details")) expect(d.open).toBe(false);
    // A closed section holds no line: a run may have thousands of result sets.
    expect(document.body.textContent).not.toContain("Result set 1: 3 rows");
    const diagnostics = [...document.querySelectorAll("details")].at(-1)!;
    diagnostics.open = true;
    fireEvent(diagnostics, new Event("toggle"));
    expect(diagnostics.textContent).toContain("Result set 1: 3 rows · ");
  });

  it("the chip list (≡) lists every result set and error, with no Results-only footer entry; a pick marks that entry", () => {
    const sets = Array.from({ length: 10 }, (_, i) => ordersSet(i));
    useExecutions.setState({
      views: { e1: view("e1", { resultSetCount: 10, messages: [msg({ severity: "error", message: "Invalid object name", editorLine: 12 })], setAfter: Object.fromEntries(sets.map((_, i) => [i, i < 5 ? 0 : 1])) }) },
    });
    registerExecution("e1", ...sets);
    useTabs.setState({ tabs: { tab1: tab() } });
    render(<MessagesPanel tab={tab()} />);
    const list = document.querySelector<HTMLElement>("[data-q-ledger-list]")!;
    expect(list.getAttribute("aria-haspopup")).toBe("menu");
    fireEvent.click(list);
    const items = screen.getAllByRole("menuitemradio");
    expect(items).toHaveLength(11);
    expect(items[5].getAttribute("aria-label")).toBe("! · Error · line 12");
    expect(within(screen.getByRole("menu")).queryAllByRole("menuitem")).toHaveLength(0);
    expect(within(screen.getByRole("menu")).queryByRole("separator")).toBeNull();
    fireEvent.click(items[5]);
    expect(useTabs.getState().tabs.tab1.ledgerError).toBe(0);
  });

  it("a wide panel gives 10 result set chips a row of their own, above the message tools (chips overflow S3)", () => {
    const lay = stubLedgerLayout({ row: 1400, tools: 600 });
    try {
      const sets = Array.from({ length: 10 }, (_, i) => ordersSet(i));
      useExecutions.setState({ views: { e1: view("e1", { resultSetCount: 10 }) } });
      registerExecution("e1", ...sets);
      useTabs.setState({ tabs: { tab1: tab() } });
      render(<MessagesPanel tab={tab()} />);
      expect([...document.querySelectorAll("[data-q-panel-row]")].map((r) => r.getAttribute("data-q-panel-row"))).toEqual(["ledger", "tools"]);
      expect(document.querySelector("[data-q-panel-row=tools]")?.getAttribute("aria-label")).toBe("Message tools");
    } finally {
      lay.restore();
    }
  });

  it("the log marks where each result set began, between the messages, and the ledger marks the picked entry", () => {
    useExecutions.setState({
      views: { e1: view("e1", { messages: [msg({ message: "(3 rows affected)" }), msg({ severity: "error", message: "Invalid object name", editorLine: 12 })], setAfter: { 0: 1 } }) },
    });
    registerExecution("e1", ordersSet(0));
    useTabs.setState({ tabs: { tab1: tab() } });
    const { rerender } = render(<MessagesPanel tab={tab()} />);
    const lines = [...document.querySelectorAll("[data-q-entry]")].map((e) => e.getAttribute("data-q-entry"));
    expect(lines).toEqual(["m0", "s0", "e0"]);
    expect(screen.getByText("Result set 1 began")).toBeTruthy();
    // Picking the error chip marks its line.
    fireEvent.click(screen.getByRole("tab", { name: /Error 1, line 12/ }));
    expect(useTabs.getState().tabs.tab1.ledgerError).toBe(0);
    rerender(<MessagesPanel tab={useTabs.getState().tabs.tab1} />);
    expect(document.querySelector("[data-q-entry='e0']")?.className).toContain("border-accent");
  });

  it("Errors shows only the errors; Copy errors only copies them", async () => {
    Object.assign(navigator, { clipboard: { writeText: vi.fn().mockResolvedValue(undefined) } });
    useExecutions.setState({ views: { e1: view("e1", { messages: [msg({ message: "printed" }), msg({ severity: "error", message: "bad one", number: 1, line: 2 })] }) } });
    render(<MessagesPanel tab={tab()} />);
    const show = screen.getByRole("group", { name: "Show" });
    fireEvent.click(within(show).getByRole("button", { name: /Errors 1/ }));
    expect(screen.queryByText("printed")).toBeNull();
    expect(screen.getByText("bad one")).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "Copy options" }));
    fireEvent.click(screen.getByRole("menuitem", { name: "Copy errors only" }));
    expect(navigator.clipboard.writeText).toHaveBeenCalledWith(expect.stringMatching(/Msg 1, Line 2: bad one$/));
    expect((navigator.clipboard.writeText as ReturnType<typeof vi.fn>).mock.calls[0][0]).not.toContain("printed");
  });

  it("a long log renders a window of entries, not every line", () => {
    const many = Array.from({ length: WINDOW_AFTER + 600 }, (_, i) => msg({ message: `line ${i}` }));
    useExecutions.setState({ views: { e1: view("e1", { messages: many }) } });
    render(<MessagesPanel tab={tab()} />);
    const shown = document.querySelectorAll("[data-q-entry]").length;
    expect(shown).toBeGreaterThan(0);
    expect(shown).toBeLessThanOrEqual(200);
    expect(screen.getByText("line 0")).toBeTruthy();
    expect(screen.queryByText(`line ${WINDOW_AFTER + 599}`)).toBeNull();
    expect(screen.getByText(`${(WINDOW_AFTER + 600).toLocaleString()} messages`)).toBeTruthy();
  });

  it("batches appended in place (as query.messages does) show up with their markers, counts and filter, then Clear and another run", () => {
    // The list grows in place and the view is patched, as actions.ts appendMessages does.
    const list: ServerMessage[] = [msg({ message: "first" })];
    const append = (...ms: ServerMessage[]) => act(() => {
      list.push(...ms);
      useExecutions.getState().patch("e1", { messages: list });
    });
    const keys = () => [...document.querySelectorAll("[data-q-entry]")].map((e) => e.getAttribute("data-q-entry"));
    useExecutions.setState({ views: { e1: view("e1", { state: "running", messages: list }), e2: view("e2", { messages: [msg({ message: "other run" })] }) } });
    const { rerender } = render(<MessagesPanel tab={tab({ executions: ["e1", "e2"] })} />);
    append(msg({ message: "second" }), msg({ severity: "error", message: "bad", number: 208, line: 1 }));
    expect(keys()).toEqual(["m0", "m1", "e0"]);
    // A result set begins after the 3 messages so far; its marker shows its rows as they stream.
    const data = registerExecution("e1", ordersSet(0));
    act(() => useExecutions.getState().patch("e1", { setAfter: { 0: list.length } }));
    expect(keys()).toEqual(["m0", "m1", "e0", "s0"]);
    expect(screen.getByText("· 3 rows")).toBeTruthy();
    append(msg({ message: "after the set\nwith two lines" }), msg({ severity: "error", message: "worse" }));
    expect(keys()).toEqual(["m0", "m1", "e0", "s0", "m3", "e1"]);
    expect(screen.getByText("5 messages · 2 errors")).toBeTruthy();
    expect(screen.getByRole("button", { name: /All 5/ })).toBeTruthy();
    expect(data.resultSets).toHaveLength(1);
    // Errors only: the errors keep their keys, and a later error joins them.
    fireEvent.click(within(screen.getByRole("group", { name: "Show" })).getByRole("button", { name: /Errors 2/ }));
    expect(keys()).toEqual(["e0", "e1"]);
    append(msg({ message: "quiet" }), msg({ severity: "error", message: "third" }));
    expect(keys()).toEqual(["e0", "e1", "e2"]);
    fireEvent.click(within(screen.getByRole("group", { name: "Show" })).getByRole("button", { name: /All 7/ }));
    expect(keys()).toEqual(["m0", "m1", "e0", "s0", "m3", "e1", "m5", "e2"]);
    // Clear empties the log; the next batch starts a new list.
    fireEvent.click(screen.getByText("Clear"));
    expect(keys()).toEqual([]);
    act(() => useExecutions.getState().patch("e1", { messages: [msg({ message: "fresh" })] }));
    expect(keys()).toEqual(["m0"]);
    expect(screen.getByText("fresh")).toBeTruthy();
    // Another run of the tab shows its own lines.
    rerender(<MessagesPanel tab={tab({ executions: ["e1", "e2"], activeExecutionId: "e2" })} />);
    expect(keys()).toEqual(["m0"]);
    expect(screen.getByText("other run")).toBeTruthy();
  });

  it("a long log keeps its height right as batches arrive: the window's offsets follow every line, multi-line ones too", () => {
    const list: ServerMessage[] = Array.from({ length: WINDOW_AFTER + 100 }, (_, i) => msg({ message: `line ${i}` }));
    useExecutions.setState({ views: { e1: view("e1", { state: "running", messages: list }) } });
    render(<MessagesPanel tab={tab()} />);
    const spacer = () => (document.querySelector("[data-q-messages] > div") as HTMLElement).style.height;
    const line = 19 + 4;
    expect(spacer()).toBe(`${(WINDOW_AFTER + 100) * line}px`);
    act(() => {
      list.push(msg({ message: "a\nb\nc" }), msg({ severity: "error", message: "boom", number: 1 }));
      useExecutions.getState().patch("e1", { messages: list });
    });
    expect(spacer()).toBe(`${(WINDOW_AFTER + 100) * line + (3 * 19 + 4) + (2 * 19 + 4)}px`);
    // The ledger marks the run's first error, and the window moves to it.
    expect(screen.getByText("boom")).toBeTruthy();
    expect(screen.queryByText("line 0")).toBeNull();
    expect(screen.getByText(`${(WINDOW_AFTER + 102).toLocaleString()} messages · 1 error`)).toBeTruthy();
  });

  it("copy all copies messages to clipboard, and clear empties the messages", async () => {
    Object.assign(navigator, { clipboard: { writeText: vi.fn().mockResolvedValue(undefined) } });
    useExecutions.setState({ views: { e1: view("e1", { state: "done", messages: [msg({ message: "sample log" })] }) } });
    render(<MessagesPanel tab={tab()} />);
    fireEvent.click(screen.getByRole("button", { name: "Copy all" }));
    expect(navigator.clipboard.writeText).toHaveBeenCalledWith(expect.stringContaining("sample log"));
    fireEvent.click(screen.getByText("Clear"));
    expect(useExecutions.getState().views.e1.messages).toHaveLength(0);
  });
});

// Phase D8 S7: Cassandra's Messages have the per-tab Tracing toggle.
describe("MessagesPanel: Cassandra", () => {
  beforeEach(() => {
    useProfiles.setState({ profiles: [{ id: "ca", engine: "cassandra", environment: "dev" } as never, { id: "ora", engine: "oracle", environment: "dev" } as never, { id: "ms", engine: "mssql", environment: "dev" } as never] });
    useTabs.setState({ tabs: { tab1: { id: "tab1", profileId: "ca", actualPlan: false } as never } });
  });
  const toggle = () => document.querySelector("[data-q-tracing]") as HTMLButtonElement;

  it("shows Tracing before the first run, off by default, that flips the tab's setting and says what it costs", () => {
    useExecutions.setState({ views: {} });
    const { rerender } = render(<MessagesPanel tab={tab({ activeExecutionId: undefined, profileId: "ca" })} />);
    expect(toggle().textContent).toBe("Tracing off");
    expect(toggle().getAttribute("aria-pressed")).toBe("false");
    expect(toggle().title).toMatch(/costs work on the cluster/);
    expect(document.querySelector("[data-q-server-output]")).toBeNull();
    fireEvent.click(toggle());
    expect(useTabs.getState().tabs.tab1.tracing).toBe(true);
    rerender(<MessagesPanel tab={tab({ activeExecutionId: undefined, profileId: "ca", tracing: true })} />);
    expect(toggle().textContent).toBe("Tracing on");
    expect(toggle().getAttribute("aria-pressed")).toBe("true");
    expect(toggle().title).toMatch(/costs work on the cluster/);
    fireEvent.click(toggle());
    expect(useTabs.getState().tabs.tab1.tracing).toBe(false);
  });

  it("keeps the toggle in the tool row once a run is shown; other engines have none, before or after a run", () => {
    useExecutions.setState({ views: { e1: view("e1", { messages: [msg({ message: "Trace of statement 1" })] }) } });
    render(<MessagesPanel tab={tab({ profileId: "ca" })} />);
    expect(toggle()).toBeTruthy();
    for (const profileId of ["ora", "ms"]) for (const run of [{}, { activeExecutionId: undefined }]) {
      cleanup();
      render(<MessagesPanel tab={tab({ profileId, ...run })} />);
      expect(toggle()).toBeNull();
    }
  });
});

// D4 S06: Oracle's Messages — the per-tab DBMS_OUTPUT toggle and compile errors that jump to their line and column.
describe("MessagesPanel: Oracle", () => {
  beforeEach(() => {
    useProfiles.setState({ profiles: [{ id: "ora", engine: "oracle", environment: "dev" } as never, { id: "ms", engine: "mssql", environment: "dev" } as never] });
    useTabs.setState({ tabs: { tab1: { id: "tab1", profileId: "ora", actualPlan: false } as never } });
  });

  it("shows a DBMS_OUTPUT toggle before the first run, on by default, that flips the tab's setting", () => {
    useExecutions.setState({ views: {} });
    const { rerender } = render(<MessagesPanel tab={tab({ activeExecutionId: undefined, profileId: "ora" })} />);
    const toggle = document.querySelector("[data-q-server-output]") as HTMLButtonElement;
    expect(toggle.textContent).toBe("DBMS_OUTPUT on");
    expect(toggle.getAttribute("aria-pressed")).toBe("true");
    expect(screen.getByText(/DBMS_OUTPUT lines, errors with their line and column/)).toBeTruthy();
    fireEvent.click(toggle);
    expect(useTabs.getState().tabs.tab1.serverOutput).toBe(false);
    rerender(<MessagesPanel tab={tab({ activeExecutionId: undefined, profileId: "ora", serverOutput: false })} />);
    const off = document.querySelector("[data-q-server-output]") as HTMLButtonElement;
    expect(off.textContent).toBe("DBMS_OUTPUT off");
    expect(off.getAttribute("aria-pressed")).toBe("false");
    fireEvent.click(off);
    expect(useTabs.getState().tabs.tab1.serverOutput).toBe(true);
  });

  it("keeps the toggle in the tool row once a run is shown; other engines have none", () => {
    useExecutions.setState({ views: { e1: view("e1", { messages: [msg({ message: "line from put_line" })] }) } });
    render(<MessagesPanel tab={tab({ profileId: "ora" })} />);
    expect(document.querySelector("[data-q-server-output]")).toBeTruthy();
    cleanup();
    render(<MessagesPanel tab={tab({ profileId: "ms" })} />);
    expect(document.querySelector("[data-q-server-output]")).toBeNull();
    cleanup();
    render(<MessagesPanel tab={tab({ activeExecutionId: undefined, profileId: "ms" })} />);
    expect(document.querySelector("[data-q-server-output]")).toBeNull();
  });

  it("a compile error moves the editor to its line and column", () => {
    useExecutions.setState({
      views: { e1: view("e1", { state: "failed", messages: [msg({ severity: "error", message: "PLS-00201: identifier 'X' must be declared (line 5, column 3)", editorLine: 5, editorColumn: 3, number: 201 })] }) },
    });
    render(<MessagesPanel tab={tab({ profileId: "ora" })} />);
    fireEvent.click(screen.getByText(/PLS-00201/));
    expect(editor.revealLineInCenter).toHaveBeenCalledWith(5);
    expect(editor.setPosition).toHaveBeenCalledWith({ lineNumber: 5, column: 3 });
  });
});

it("a chip does not take Results away from staged changes, and says why", () => {
  registerExecution("e1", ordersSet(0), ordersSet(1));
  useExecutions.setState({ views: { e1: view("e1", { messages: [msg()] }) } });
  useTabs.setState({ tabs: { tab1: tab() } });
  useUi.setState({ toasts: [] });
  let changed = () => {};
  const staging = { hasChanges: true, version: 0, subscribe: (cb: () => void) => { changed = cb; return () => {}; }, getVersion: () => staging.version };
  stagings.set("e1:0", staging as never);
  try {
    render(<MessagesPanel tab={tab()} />);
    expect(document.querySelector("[data-q-chip=s1]")!.getAttribute("aria-disabled")).toBe("true");
    fireEvent.click(document.querySelector("[data-q-chip=s1]")!);
    expect(useTabs.getState().tabs.tab1.resultIndex).toBeUndefined();
    expect(useUi.getState().toasts.map((t) => t.text)).toEqual(["Apply or discard the staged changes to switch result sets"]);
    act(() => { staging.hasChanges = false; staging.version++; changed(); }); // an Apply ended
    expect(document.querySelector("[data-q-chip=s1]")!.getAttribute("aria-disabled")).toBeNull();
    fireEvent.click(document.querySelector("[data-q-chip=s1]")!);
    expect(useTabs.getState().tabs.tab1.resultIndex).toBe(1);
  } finally {
    stagings.clear();
  }
});
