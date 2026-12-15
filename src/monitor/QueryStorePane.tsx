// Query Store (B8, SQL Server): one database at a time, read when asked. Top consumers, regressed queries (a recent window
// against the one before it) and the forced plans, with the plan in the existing viewer. Read-only: nothing here forces,
// unforces or clears anything. Server text and names are drawn escaped (S4).
import { useEffect } from "react";
import type { QueryStoreDatabase, QueryStoreRow, QueryStoreState as StoreState } from "../ipc/contract";
import { PlanDiagram } from "../plans/PlanView";
import { newQueryTab } from "../app/actions";
import type { MonitorModel } from "./model";
import { DASH, escapeForDisplay, msFine, num } from "./format";
import { useTopics } from "./useModel";
import { PaneStateBody, paneView } from "./PaneStateView";
import { VirtualTable, type TableColumn } from "./Tables";
import type { QueryStoreChoice } from "./queryStoreState";

const STATE_TEXT: Record<StoreState, string> = {
  readWrite: "collecting", readOnly: "read-only", off: "off", error: "error", inaccessible: "not accessible", notChecked: "not checked",
};
const WINDOWS = [1, 4, 12, 24, 72, 168, 336, 720];
const windowText = (h: number) => (h < 24 ? `${h} h` : `${h / 24} day${h === 24 ? "" : "s"}`);
const megabytes = (d: QueryStoreDatabase) => (d.sizeMb == null ? "" : `${num(d.sizeMb)} MB${d.maxSizeMb ? ` of ${num(d.maxSizeMb)} MB` : ""}`);

export function QueryStorePane({ model, profileId }: { model: MonitorModel; profileId: string }) {
  useTopics(model, ["queryStore", "connection"]);
  const s = model.queryStore;
  const cap = model.caps?.panes.find((p) => p.pane === "queryStore");
  const connected = model.connection === "connected" && !model.stopped;
  useEffect(() => { if (cap?.available && connected) void s.list(); }, [s, cap?.available, connected]);
  if (cap && !cap.available) return <PaneStateBody view={{ kind: "degraded", reason: cap.reason ?? "not available" }} />;
  if (!s.databases) {
    if (!connected) return <PaneStateBody view={paneView(model, "queryStore", false, "")} />;
    if (s.listError) return <Retry text={s.listError} run={() => void s.list("again")} />;
    return <PaneStateBody view={{ kind: "loading" }} />;
  }
  const c = s.choice;
  const set = (patch: Partial<QueryStoreChoice>) => void s.choose(patch);
  const store = s.result?.store ?? s.databases.find((d) => d.name === c.database);
  return (
    <div className="flex-1 min-h-0 flex flex-col" data-testid="query-store">
      <div className="px-2 py-1 flex items-center gap-2 border-b border-line text-[11px] flex-wrap">
        <select className="q-input h-[22px] py-0 max-w-[260px]" aria-label="Database" value={c.database ?? ""} disabled={!connected}
          onChange={(e) => set({ database: e.target.value || null })}>
          <option value="" disabled>choose a database</option>
          {s.databases.map((d) => <option key={d.name} value={d.name}>{escapeForDisplay(d.name)}{d.state === "readWrite" ? "" : ` (${STATE_TEXT[d.state]})`}</option>)}
        </select>
        {s.more && <button className="q-btn" disabled={s.listing || !connected} onClick={() => void s.list("next")}>{s.listing ? "Reading…" : "More databases"}</button>}
        {s.listError && <span className="text-err">{s.listError}</span>}
        <div className="flex" role="group" aria-label="View">
          {([["top", "Top consumers"], ["regressed", "Regressed"], ["forced", "Forced plans"]] as const).map(([v, title]) => (
            <button key={v} className={`q-btn ${c.view === v ? "q-btn-primary" : ""}`} aria-pressed={c.view === v} disabled={!connected} onClick={() => set({ view: v })}>{title}</button>
          ))}
        </div>
        {c.view !== "forced" && (
          <>
            <label className="flex items-center gap-1">by
              <select className="q-input h-[22px] py-0" value={c.orderBy} disabled={!connected} onChange={(e) => set({ orderBy: e.target.value as QueryStoreChoice["orderBy"] })}>
                <option value="duration">duration</option><option value="cpu">CPU</option><option value="reads">logical reads</option>
              </select>
            </label>
            <label className="flex items-center gap-1">in the last
              <select className="q-input h-[22px] py-0" value={c.recentHours} disabled={!connected} onChange={(e) => set({ recentHours: Number(e.target.value) })}>
                {WINDOWS.map((h) => <option key={h} value={h}>{windowText(h)}</option>)}
              </select>
            </label>
          </>
        )}
        {c.view === "regressed" && (
          <label className="flex items-center gap-1">compared to the
            <select className="q-input h-[22px] py-0" value={c.baselineHours ?? ""} disabled={!connected} onChange={(e) => set({ baselineHours: e.target.value ? Number(e.target.value) : null })}>
              <option value="">default</option>
              {WINDOWS.map((h) => <option key={h} value={h}>{windowText(h)}</option>)}
            </select>
            before
          </label>
        )}
        <span className="flex-1" />
        <button className="q-btn" disabled={c.database == null || s.reading || !connected} onClick={() => set({})}>{s.reading ? "Reading…" : "Refresh"}</button>
      </div>
      {store && (
        <div className="px-3 py-1 border-b border-line text-[11px] bg-panel-2 select-text" data-testid="qs-store">
          <span className={store.state === "readWrite" ? "text-muted" : "text-warn"}>Query Store is {STATE_TEXT[store.state]}{store.reason ? `: ${escapeForDisplay(store.reason)}` : "."}</span>
          <span className="text-muted"> {megabytes(store)}{windowNote(model)}</span>
        </div>
      )}
      <div className="flex-1 min-h-0 flex flex-col"><Body model={model} /></div>
      {s.plan && <PlanStrip model={model} profileId={profileId} />}
    </div>
  );
}

function windowNote(model: MonitorModel): string {
  const { result: r, choice: c } = model.queryStore;
  if (!r || c.view === "forced" || r.recentFrom == null) return "";
  const own = c.view === "top" ? ". Querithm's own reads are listed too in the connection's default database" : "";
  const base = c.view === "regressed" ? `, compared to the ${windowText(r.baselineMinutes / 60)} before` : "";
  return ` · since ${new Date(r.recentFrom).toLocaleString()}${r.intervalMinutes ? ` (whole ${r.intervalMinutes}-minute intervals)` : ""}${base}${own}`;
}

function Retry({ text, run }: { text: string; run: () => void }) {
  return (
    <div className="flex-1 flex flex-col items-center justify-center gap-2 text-xs p-6 text-center" data-pane-state="error">
      <div className="text-err font-semibold select-text max-w-[560px]">{text}</div>
      <button className="q-btn" onClick={run}>Try again</button>
    </div>
  );
}

const EMPTY = {
  top: "No query ran in this window",
  regressed: "No query became at least 1.5 times slower than in the window before",
  forced: "No plan is forced in this database",
};

function Body({ model }: { model: MonitorModel }) {
  const s = model.queryStore;
  const view = s.choice.view;
  if (s.error) return <Retry text={`${s.error}${s.error.includes("timed out") ? " Try a shorter window." : ""}`} run={() => void s.choose({})} />;
  if (s.choice.database == null) return <PaneStateBody view={{ kind: "empty", text: s.databases?.length ? "Choose a database" : "The server has no user database" }} />;
  if (!s.result) return <PaneStateBody view={{ kind: "loading" }} />;
  if (["off", "inaccessible", "notChecked"].includes(s.result.store.state))
    return <PaneStateBody view={{ kind: "degraded", reason: escapeForDisplay(s.result.store.reason ?? "Query Store cannot be read in this database.") }} />;
  if (s.result.rows.length === 0) return <PaneStateBody view={{ kind: "empty", text: EMPTY[view] }} />;
  return (
    <>
      {s.result.truncated && <div className="px-3 py-1 border-b border-line text-[11px] text-warn">Showing the first {s.result.rows.length}.</div>}
      {/* A view has its own columns and order: a new table, so a sort never carries over to a column that is not there. */}
      <VirtualTable key={`${view}|${s.choice.orderBy}`} rows={s.result.rows} columns={columns(view, s.choice.orderBy)} rowKey={(r) => `${r.queryId}|${r.planId}`}
        onRowClick={(r) => void s.openPlan(r.planId)} testId="qs-table" />
    </>
  );
}

function columns(view: QueryStoreChoice["view"], orderBy: QueryStoreChoice["orderBy"]): TableColumn<QueryStoreRow>[] {
  const time = (id: string, title: string, value: (r: QueryStoreRow) => number | null | undefined): TableColumn<QueryStoreRow> =>
    ({ id, title, width: 100, value, render: (r) => msFine(value(r)), align: "right" });
  const count = (id: string, title: string, value: (r: QueryStoreRow) => number | null | undefined): TableColumn<QueryStoreRow> =>
    ({ id, title, width: 100, value, render: (r) => num(value(r)), align: "right" });
  const text: TableColumn<QueryStoreRow> = { id: "text", title: "Query", width: 400, value: (r) => r.text };
  const common: TableColumn<QueryStoreRow>[] = [
    { id: "obj", title: "Object", width: 150, value: (r) => r.object },
    count("plans", "Plans", (r) => r.plans),
    { id: "last", title: "Last run", width: 160, value: (r) => r.lastExecutionAt, render: (r) => (r.lastExecutionAt == null ? DASH : new Date(r.lastExecutionAt).toLocaleString()) },
    { id: "qid", title: "Query id", width: 80, value: (r) => r.queryId, align: "right" },
    { id: "pid", title: "Plan id", width: 80, value: (r) => r.planId, align: "right" },
  ];
  if (view === "forced") {
    return [text, count("fails", "Force failures", (r) => r.forceFailures), { id: "why", title: "Last failure", width: 170, value: (r) => r.forceFailureReason }, ...common];
  }
  if (view === "top") {
    return [text, count("n", "Executions", (r) => r.executions), time("td", "Total duration", (r) => r.totalDurationMs), time("ad", "Avg duration", (r) => r.avgDurationMs),
      time("tc", "Total CPU", (r) => r.totalCpuMs), time("ac", "Avg CPU", (r) => r.avgCpuMs), count("tr", "Total reads", (r) => r.totalReads), count("ar", "Avg reads", (r) => r.avgReads), ...common];
  }
  const now = (r: QueryStoreRow) => (orderBy === "cpu" ? r.avgCpuMs : orderBy === "reads" ? r.avgReads : r.avgDurationMs);
  const what = orderBy === "cpu" ? "CPU" : orderBy === "reads" ? "reads" : "duration";
  const measure = orderBy === "reads" ? count : time;
  return [text, { id: "ratio", title: "Slower", width: 80, value: (r) => r.ratio, render: (r) => (r.ratio == null ? DASH : `× ${r.ratio.toFixed(1)}`), align: "right" },
    measure("now", `Avg ${what}`, now), measure("was", "Was", (r) => r.baselineAvg), count("n", "Executions", (r) => r.executions), count("bn", "Before", (r) => r.baselineExecutions),
    { id: "bpid", title: "Plan before", width: 90, value: (r) => r.baselinePlanId, align: "right" }, ...common];
}

function PlanStrip({ model, profileId }: { model: MonitorModel; profileId: string }) {
  const s = model.queryStore;
  const { planId, data, error } = s.plan!;
  const row = s.result?.rows.find((r) => r.planId === planId || r.baselinePlanId === planId);
  return (
    <div className="h-[45%] shrink-0 border-t border-line flex flex-col min-h-0" data-testid="qs-plan">
      <div className="h-[28px] px-3 border-b border-line flex items-center gap-2 text-[11px] shrink-0">
        <span className="font-semibold">Plan {planId}</span>
        {row?.baselinePlanId != null && row.baselinePlanId !== row.planId && (
          <button className="q-btn" onClick={() => void s.openPlan(planId === row.planId ? row.baselinePlanId! : row.planId)}>
            {planId === row.planId ? `Show the plan before (${row.baselinePlanId})` : `Show the plan now (${row.planId})`}
          </button>
        )}
        {data?.text && <button className="q-btn" onClick={() => newQueryTab({ profileId, text: data.text!, title: `Query ${row?.queryId ?? planId}.sql` })}>Open text in new tab</button>}
        <span className="flex-1" />
        <button className="q-icon-btn w-5 h-5" onClick={() => s.closePlan()} aria-label="Close plan">×</button>
      </div>
      {error ? <div className="p-3 text-err text-xs select-text">{error}</div>
        : !data ? <div className="p-3 text-muted text-xs">Loading…</div>
        : data.plan ? <div className="flex-1 min-h-0 flex flex-col" key={planId}><PlanDiagram plans={[{ plan: data.plan.plan, raw: data.plan.raw }]} /></div>
        : <div className="p-3 text-muted text-xs select-text">{data.reason ?? "No plan."}</div>}
    </div>
  );
}
