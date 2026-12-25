// The Messages view of the bottom panel (§12 bottom panel, §11 Query statistics): the run's log in the order things
// happened — server messages, errors with their editor line, and a marker where each result set began — then the run
// summary, STATISTICS IO / TIME and Diagnostics as collapsible sections. The ledger is the same as Results': picking a
// chip scrolls to and marks its place in the log.
import { memo, useEffect, useLayoutEffect, useRef, useState, type ReactNode } from "react";
import { useTabs, type TabState } from "../store/tabs";
import { useExecutions, type ExecutionView } from "../store/executions";
import { useProfiles } from "../store/profiles";
import { engineTraits, type EngineTraits } from "../engines";
import { toast } from "../store/ui";
import { Icon } from "../app/icons";
import { Chips, PanelFooter, PanelRow, Seg, SplitButton, usePanelWidth } from "../app/panelKit";
import { executionData, type ExecutionData } from "./model";
import { isFinal, ledgerItems, previousRun, selectPatch, selectedItem, type LedgerItem } from "./ledger";
import { RunNotice } from "./RunNotice";
import { revealEditorLine } from "./reveal";
import { useThrottledVersion } from "./useThrottledVersion";
import { chipOf, Empty } from "./ResultsPanel";
import { errorsIn, header, MessageLogIndex, setMarks, timeOfDay as time, type Entry } from "./messageLog";

/** Logs longer than this render a window of entries (the 20,000-message cap would otherwise be 20,000 DOM nodes). */
export const WINDOW_AFTER = 400;
const BLOCK = 50;

export function MessagesPanel({ tab }: { tab: TabState }) {
  const executionId = tab.activeExecutionId;
  const view = useExecutions((s) => (executionId ? s.views[executionId] : undefined));
  const data = executionId ? executionData.get(executionId) : undefined;
  useThrottledVersion(data);
  const prevId = previousRun(tab, executionId);
  const prevView = useExecutions((s) => (prevId ? s.views[prevId] : undefined));
  const width = usePanelWidth();
  const [errorsOnly, setErrorsOnly] = useState(false);
  const engine = useProfiles((s) => s.profiles.find((p) => p.id === tab.profileId)?.engine);
  if (!view) {
    const traits = engineTraits(engine);
    if (traits.queryTracing) {
      return (
        <div className="flex-1 flex flex-col min-h-0" data-q-messages-view>
          <PanelRow label="Message tools" tools={<TracingToggle tab={tab} />} />
          <Empty text="Messages from the server (errors with their line and column, warnings, the trace of a run) appear here." />
        </div>
      );
    }
    if (!traits.serverOutput) return <Empty text="Messages from the server (PRINT, RAISERROR, NOTICE, errors, row counts) appear here." />;
    return (
      <div className="flex-1 flex flex-col min-h-0" data-q-messages-view>
        <PanelRow label="Message tools" tools={<ServerOutputToggle tab={tab} />} />
        <Empty text="Messages from the server (DBMS_OUTPUT lines, errors with their line and column, row counts) appear here." />
      </div>
    );
  }
  const items = ledgerItems(view, data, prevId ? { view: prevView, data: executionData.get(prevId) } : undefined);
  const item = selectedItem(items, tab);
  const errors = errorsIn(view.messages).list.length;

  const copyAll = async (onlyErrors: boolean) => {
    const lines: string[] = [];
    for (const m of view.messages) {
      if (onlyErrors && m.severity !== "error") continue;
      const h = header(m);
      lines.push(`[${time(m.ts)}] ${h ? `${h.replace(/ \(editor line \d+\)$/, "")}: ` : ""}${m.message}`);
    }
    if (!onlyErrors && isFinal(view)) lines.push(`[${time(view.startedAt + (view.elapsedMs ?? 0))}] ${summaryText(view)}`);
    if (!lines.length) return toast("info", onlyErrors ? "No errors to copy." : "No messages to copy.");
    try {
      await navigator.clipboard.writeText(lines.join("\n"));
      toast("success", onlyErrors ? "Copied the errors." : "Copied messages to clipboard.");
    } catch (error) {
      toast("error", error instanceof Error ? error.message : "Could not copy messages.");
    }
  };
  const clear = () => tab.activeExecutionId && useExecutions.getState().patch(tab.activeExecutionId, { messages: [], statistics: [], statisticsTotals: null, statisticsOmitted: 0 });
  const select = (k: string) => {
    const it = items.find((i) => i.key === k);
    if (it) useTabs.getState().update(tab.id, selectPatch(it));
  };

  return (
    <div className="flex-1 flex flex-col min-h-0" data-q-messages-view>
      <PanelRow
        label="Message tools"
        ledger={<Chips key={tab.activeExecutionId} label="Result sets and errors" chips={items.map(chipOf)} selected={item?.key} onSelect={select} />}
        tools={
          <>
            <ServerOutputToggle tab={tab} />
            <TracingToggle tab={tab} />
            <Seg
              label="Show"
              value={errorsOnly ? "errors" : "all"}
              compact={false}
              options={[
                { value: "all", label: `All ${view.messages.length.toLocaleString()}` },
                { value: "errors", label: `Errors ${errors.toLocaleString()}`, icon: "errorCircle" },
              ]}
              onChange={(v) => setErrorsOnly(v === "errors")}
            />
            <SplitButton face="Copy all" icon="copy" compact={width === "narrow"} onFace={() => void copyAll(false)} title="Copy all messages" menuLabel="Copy options" items={() => [{ label: "Copy errors only", run: () => void copyAll(true) }]} />
            <button type="button" className="q-btn h-[22px] px-2 shrink-0" onClick={clear} title="Clear messages">Clear</button>
          </>
        }
      />
      <RunNotice tab={tab} view={view} data={data} skip={["error"]} />
      <MessageLog tab={tab} view={view} data={data} errorsOnly={errorsOnly} selected={item} />
      <PanelFooter
        left={`${view.messages.length.toLocaleString()} ${view.messages.length === 1 ? "message" : "messages"}${errors ? ` · ${errors} ${errors === 1 ? "error" : "errors"}` : ""}`}
        right={item ? `Marked: ${item.kind === "set" ? `result set ${item.resultIndex + 1}` : `error ${item.errorIndex + 1}`}` : undefined}
      />
    </div>
  );
}

/**
 * Oracle DBMS_OUTPUT for this tab (EngineTraits.serverOutput), sent with every run (ExecuteOptions.serverOutput); unset
 * is on. Nothing on an engine without server output.
 */
export function ServerOutputToggle({ tab }: { tab: TabState }) {
  const engine = useProfiles((s) => s.profiles.find((p) => p.id === tab.profileId)?.engine);
  if (!engineTraits(engine).serverOutput) return null;
  const on = tab.serverOutput ?? true;
  return (
    <button
      type="button"
      className={`q-btn h-[22px] px-2 shrink-0 ${on ? "" : "text-muted"}`}
      aria-pressed={on}
      data-q-server-output
      title={on
        ? "DBMS_OUTPUT lines are read after each statement and shown here. Click to stop reading them for this tab's runs."
        : "DBMS_OUTPUT is off for this tab's runs (SET SERVEROUTPUT ON in a script turns it on for the rest of that run). Click to turn it on."}
      onClick={() => useTabs.getState().update(tab.id, { serverOutput: !on })}
    >
      DBMS_OUTPUT {on ? "on" : "off"}
    </button>
  );
}

/**
 * Cassandra's tracing for this tab (EngineTraits.queryTracing), sent with every run (ExecuteOptions.tracing); unset is
 * off, as it costs work on the cluster. Nothing on an engine without it.
 */
export function TracingToggle({ tab }: { tab: TabState }) {
  const engine = useProfiles((s) => s.profiles.find((p) => p.id === tab.profileId)?.engine);
  if (!engineTraits(engine).queryTracing) return null;
  const on = tab.tracing ?? false;
  return (
    <button
      type="button"
      className={`q-btn h-[22px] px-2 shrink-0 ${on ? "" : "text-muted"}`}
      aria-pressed={on}
      data-q-tracing
      title={on
        ? "The server records the steps of each statement of this tab's runs, and they are shown here after the run. This costs work on the cluster. Click to turn it off."
        : "Tracing is off for this tab's runs. Click to see the steps and the nodes a statement needed. It costs work on the cluster."}
      onClick={() => useTabs.getState().update(tab.id, { tracing: !on })}
    >
      Tracing {on ? "on" : "off"}
    </button>
  );
}

function summaryText(view: ExecutionView): string {
  if (view.notRun) return "Not run";
  const verb = view.state === "done" ? "Completed" : view.state === "failed" ? "Completed with errors" : "Cancelled by user";
  return `${verb}${view.affectedRows != null ? ` · ${view.affectedRows.toLocaleString()} row(s) affected` : ""} · client ${fmtMs(view.elapsedMs)}${view.serverElapsedMs != null ? ` · server ${fmtMs(view.serverElapsedMs)}` : ""}`;
}

function MessageLog({ tab, view, data, errorsOnly, selected }: { tab: TabState; view: ExecutionView; data: ExecutionData | undefined; errorsOnly: boolean; selected?: LedgerItem }) {
  // Lines and offsets are extended per batch (§14 #36frames): a 20,000-line log is not listed again per notification.
  const index = useRef<MessageLogIndex>(null);
  index.current ??= new MessageLogIndex();
  const { entries, offsets } = index.current.sync(view.messages, setMarks(view, data), errorsOnly);
  const rowsOf = new Map(data?.resultSets.map((rs) => [rs.index, rs.rowCount]));
  const scroller = useRef<HTMLDivElement>(null);
  const windowed = entries.length > WINDOW_AFTER;
  // The window moves in blocks of 50 entries: scrolling inside a block renders nothing new.
  const [block, setBlock] = useState(0);
  const onScroll = () => {
    if (!windowed || !scroller.current) return;
    const top = scroller.current.scrollTop;
    let lo = 0, hi = offsets.length - 1;
    while (lo < hi) {
      const mid = (lo + hi + 1) >> 1;
      if (offsets[mid] <= top) lo = mid;
      else hi = mid - 1;
    }
    const b = Math.floor(lo / BLOCK);
    if (b !== block) setBlock(b);
  };
  const markedKey = selected?.key;
  // The marked entry is scrolled into view when the ledger selection changes.
  useLayoutEffect(() => {
    const el = scroller.current;
    if (!el || !markedKey) return;
    const i = entries.findIndex((e) => e.key === markedKey);
    if (i < 0) return;
    if (windowed) {
      el.scrollTop = Math.max(0, offsets[i] - 24);
      setBlock(Math.floor(i / BLOCK));
    } else el.querySelector(`[data-q-entry="${markedKey}"]`)?.scrollIntoView?.({ block: "nearest" });
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [markedKey]);
  useEffect(() => setBlock(0), [view.id]);

  const from = windowed ? Math.max(0, (block - 1) * BLOCK) : 0;
  const to = windowed ? Math.min(entries.length, (block + 3) * BLOCK) : entries.length;
  const done = isFinal(view);
  const rows = entries.slice(from, to).map((e) => <EntryLine key={e.key} tabId={tab.id} entry={e} rows={e.kind === "set" ? rowsOf.get(e.index) : undefined} marked={e.key === markedKey} />);

  return (
    <div ref={scroller} onScroll={onScroll} className="flex-1 overflow-auto q-mono text-[12px] py-2 select-text min-h-0" role="log" aria-label="Messages" data-q-messages>
      {entries.length === 0 && !done && <div className="px-3 text-muted italic">No messages to display.</div>}
      {windowed ? (
        <div style={{ height: offsets[offsets.length - 1], position: "relative" }}>
          <div style={{ position: "absolute", top: offsets[from], left: 0, right: 0 }}>{rows}</div>
        </div>
      ) : (
        rows
      )}
      {done && !errorsOnly && (
        <div className={`px-3 py-0.5 ${view.notRun ? "text-muted" : view.state === "failed" ? "text-err" : view.state === "cancelled" ? "text-warn" : "text-ok"}`}>
          <span className="text-muted mr-2">{time(view.startedAt + (view.elapsedMs ?? 0))}</span>
          {view.notRun ? "Not run" : (
            <>
              {view.state === "done" ? "Completed" : view.state === "failed" ? "Completed with errors" : "Cancelled by user"}
              {view.affectedRows != null ? ` · ${view.affectedRows.toLocaleString()} row(s) affected` : ""} · client {fmtMs(view.elapsedMs)}
              {view.serverElapsedMs != null ? ` · server ${fmtMs(view.serverElapsedMs)} (CPU ${fmtMs(view.serverCpuMs)})` : ""}
            </>
          )}
        </div>
      )}
      {done && !errorsOnly && view.released && !data && (
        <div className="px-3 py-0.5 font-sans text-[12px] text-muted" data-q-released>
          The rows of this run were cleared to save memory while the tab was in the background. Run the query again to see them.
        </div>
      )}
      {done && !errorsOnly && <RunSections tab={tab} view={view} data={data} />}
    </div>
  );
}

/** One line; memoized, so a batch renders only the lines it added to the shown window. */
const EntryLine = memo(function EntryLine({ tabId, entry: e, rows = 0, marked }: { tabId: string; entry: Entry; rows?: number; marked: boolean }) {
  const base = `px-3 py-0.5 border-l-2 ${marked ? "border-accent bg-accent/10 q-hl" : "border-transparent"}`;
  if (e.kind === "set") {
    return (
      <div className={`${base} flex items-center gap-2 text-muted font-sans text-[12px]`} data-q-entry={e.key}>
        <Icon name="results" size={12} strokeWidth={2} />
        <span>Result set {e.index + 1} began</span>
        <span className="q-mono">· {rows.toLocaleString()} {rows === 1 ? "row" : "rows"}</span>
      </div>
    );
  }
  const m = e.m;
  const h = header(m);
  return (
    <div
      data-q-entry={e.key}
      onClick={() => revealEditorLine(tabId, m.editorLine, m.editorColumn)}
      className={`${base} whitespace-pre-wrap ${m.editorLine ? "cursor-pointer hover:bg-raised" : ""}`}
    >
      <span className="text-muted mr-2">{time(m.ts)}</span>
      {h && (
        <span className="text-err">
          {h}
          {"\n"}
        </span>
      )}
      {/* A warning, or an error with no "Msg n" header, shows its kind by a glyph too: never by color alone (§13 S6). */}
      {(m.severity === "warning" || (m.severity === "error" && !h)) && (
        <span className={`${m.severity === "error" ? "text-err" : "text-warn"} mr-1 inline-flex align-[-2px]`} data-q-kind-glyph={m.severity}>
          <span aria-hidden>
            <Icon name={m.severity === "error" ? "errorCircle" : "alert"} size={12} strokeWidth={2.2} />
          </span>
          <span className="sr-only">{m.severity === "error" ? "Error: " : "Warning: "}</span>
        </span>
      )}
      <span className={m.severity === "error" ? "text-err" : m.severity === "warning" ? "text-warn" : "text-fg"}>{m.message}</span>
    </div>
  );
});

/**
 * A `<details>` whose body exists only while it is open (performance stress 2026-11-30 P1): a closed one kept its whole
 * table in the DOM — 300,004 rows for a 100,000-iteration loop — although only the summary line showed.
 */
export function LazyDetails({ summary, children }: { summary: ReactNode; children: ReactNode }) {
  const [open, setOpen] = useState(false);
  return (
    <details open={open} onToggle={(e) => setOpen((e.currentTarget as HTMLDetailsElement).open)}>
      {summary}
      {open && children}
    </details>
  );
}

const fmt = new Intl.NumberFormat();

/** STATISTICS IO / TIME (SQL Server) and Diagnostics, collapsed to one summary line each. */
function RunSections({ tab, view, data }: { tab: TabState; view: ExecutionView; data: ExecutionData | undefined }) {
  const now = useProfiles((s) => s.profiles.find((p) => p.id === tab.profileId)?.engine);
  const traits = engineTraits(view.engine ?? now); // the run's own engine: the tab may have moved since
  const io = view.statistics.filter((s) => s.kind === "io");
  const times = view.statistics.filter((s) => s.kind !== "io");
  // Performance stress 2026-11-30 P1: the engine sends at most 1,000 rows and exact totals over all of them.
  const totals = view.statisticsTotals;
  const ioRows = totals?.ioRows ?? io.length;
  const timeRows = totals?.timeRows ?? times.length;
  const reads = totals?.logicalReads ?? io.reduce((n, s) => n + (s.logicalReads ?? 0), 0);
  const cpu = totals?.cpuMs ?? times.reduce((n, s) => n + (s.cpuMs ?? 0), 0);
  const sets = data?.resultSets ?? [];
  const batches = sets.reduce((n, s) => n + s.batches.length, 0);
  const summary = "px-3 py-0.5 font-sans text-[12px] text-muted cursor-pointer select-none hover:text-fg";
  // A section whose rows the engine did not all keep says how many it shows; each section counts its own.
  const more = (total: number, shown: number) => total > shown && (
    <div className="ml-3 mb-1 font-sans text-[11px] text-muted" data-q-stats-omitted>
      {(total - shown).toLocaleString()} more {total - shown === 1 ? "row was" : "rows were"} not kept (a run keeps its first {view.statistics.length.toLocaleString()} statistics rows); the totals above count every row.
    </div>
  );
  return (
    <div className="pt-2 space-y-0.5">
      {ioRows > 0 && (
        <LazyDetails summary={<summary className={summary}><b className="text-fg font-semibold">STATISTICS IO</b> · {ioRows.toLocaleString()} {ioRows === 1 ? "table" : "tables"} · {reads.toLocaleString()} logical reads</summary>}>
          <table className="q-profile-reveal ml-3 my-1 text-[11px] border border-line">
            <thead className="bg-panel text-muted">
              <tr>
                {["Batch", "Table", "Scans", "Logical reads", "Physical reads", "Read-ahead", "LOB logical"].map((h) => (
                  <th key={h} scope="col" className="px-2 py-1 text-left font-semibold border-b border-line">{h}</th>
                ))}
              </tr>
            </thead>
            <tbody>
              {io.map((s, i) => (
                <tr key={i} className="border-b border-line/50">
                  <td className="px-2 py-0.5">{s.batchIndex + 1}</td>
                  <td className="px-2 py-0.5 text-fg">{s.table}</td>
                  <td className="px-2 py-0.5 text-right">{s.scanCount?.toLocaleString()}</td>
                  <td className="px-2 py-0.5 text-right text-warn">{s.logicalReads?.toLocaleString()}</td>
                  <td className="px-2 py-0.5 text-right">{s.physicalReads?.toLocaleString()}</td>
                  <td className="px-2 py-0.5 text-right">{s.readAheadReads?.toLocaleString()}</td>
                  <td className="px-2 py-0.5 text-right">{s.lobLogicalReads?.toLocaleString()}</td>
                </tr>
              ))}
            </tbody>
          </table>
          {more(ioRows, io.length)}
        </LazyDetails>
      )}
      {timeRows > 0 && (
        <LazyDetails summary={<summary className={summary}><b className="text-fg font-semibold">STATISTICS TIME</b> · {timeRows.toLocaleString()} {timeRows === 1 ? "phase" : "phases"} · CPU {cpu.toLocaleString()} ms</summary>}>
          <table className="q-profile-reveal ml-3 my-1 text-[11px] border border-line">
            <thead className="bg-panel text-muted">
              <tr>
                {["Batch", "Phase", "CPU ms", "Elapsed ms"].map((h) => (
                  <th key={h} scope="col" className="px-2 py-1 text-left font-semibold border-b border-line">{h}</th>
                ))}
              </tr>
            </thead>
            <tbody>
              {times.map((s, i) => (
                <tr key={i} className="border-b border-line/50">
                  <td className="px-2 py-0.5">{s.batchIndex + 1}</td>
                  <td className="px-2 py-0.5">{s.kind === "compile" ? "parse & compile" : "execution"}</td>
                  <td className="px-2 py-0.5 text-right">{s.cpuMs}</td>
                  <td className="px-2 py-0.5 text-right text-ok">{s.elapsedMs}</td>
                </tr>
              ))}
            </tbody>
          </table>
          {more(timeRows, times.length)}
        </LazyDetails>
      )}
      {!traits.statisticsIo && !view.notRun && (
        <div className="px-3 py-0.5 font-sans text-[12px] text-muted" data-q-capability="statistics">
          Read statistics are SQL Server only (STATISTICS IO / TIME){workShown(traits)}.
        </div>
      )}
      {sets.length > 0 && (
        <LazyDetails summary={<summary className={summary}><b className="text-fg font-semibold">Diagnostics</b> · Arrow stream · {batches} {batches === 1 ? "batch" : "batches"} · {sets.length} {sets.length === 1 ? "result set" : "result sets"}</summary>}>
          <div className="q-profile-reveal px-6 py-1 text-[11px] text-muted space-y-0.5">
            {sets.map((s) => (
              <div key={s.index}>Result set {s.index + 1}: {fmt.format(s.rowCount)} rows · {s.columns.length} columns · {s.batches.length} {s.batches.length === 1 ? "batch" : "batches"}{s.truncated ? " · row limit" : ""}{s.interrupted ? " · stopped" : ""}</div>
            ))}
          </div>
        </LazyDetails>
      )}
    </div>
  );
}

/** What the engine has instead of read statistics, as the end of that sentence: nothing where there is no such thing. */
function workShown(t: EngineTraits): string {
  if (t.queryTracing) return `; on ${t.shortLabel}, Tracing shows the steps a statement needed`;
  return t.actualPlan === "none" ? "" : `; on ${t.shortLabel}, Plan › Actual shows the work per operator`;
}

export function fmtMs(ms?: number | null) {
  if (ms == null) return "—";
  if (ms < 1000) return `${Math.round(ms)} ms`;
  if (ms < 60_000) return `${(ms / 1000).toFixed(2)} s`;
  const m = Math.floor(ms / 60_000);
  return `${m}:${String(Math.floor((ms % 60_000) / 1000)).padStart(2, "0")} min`;
}
