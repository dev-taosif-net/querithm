// Deadlock history (B7): list + graph (processes ↔ resources, victim marked; SVG with theme tokens, no library).
// Strictly read-only on the server. Exporting the original XML (.xdl) contains query text, so it asks first. The full
// history read is kept in the monitor model (once per monitor, Refresh to read again); server text is shown escaped (S4).
import { useEffect, useMemo, useState } from "react";
import { busyKey, isBusy, trackBusy, useBusyKey } from "../app/busy";
import { BusyButtonContent } from "../app/LoadingStatus";
import { inFlightKeys, useInFlight } from "../app/inFlight";
import type { DeadlockEvent, DeadlockProcess, Engine } from "../ipc/contract";
import { rpc } from "../ipc/client";
import { ask, toast } from "../store/ui";
import { newQueryTab } from "../app/actions";
import type { MonitorModel } from "./model";
import { escapeBlock, escapeForDisplay, ms } from "./format";
import { useTopics } from "./useModel";
import { PaneNotice, PaneStateBody, paneView } from "./PaneStateView";
import { saveExport } from "./exportFile";

/** Deadlocks in these reports: SQL Server reports those that form together as one. */
export const deadlockCount = (events: DeadlockEvent[]) => events.reduce((n, e) => n + (e.count || 1), 0);

/** The databases these deadlocks are in, as shown: each once, the first three by name. */
export function deadlockDatabases(events: DeadlockEvent[]): string | null {
  const names = [...new Set(events.flatMap((e) => [e.database, ...e.processes.map((p) => p.database)]).filter((d): d is string => !!d))];
  if (names.length === 0) return null;
  const more = names.length - 3;
  return names.slice(0, 3).map(escapeForDisplay).join(", ") + (more > 0 ? ` and ${more} more` : "");
}

/** `engine`: the .xdl export is SQL Server's deadlock graph (Phase D7: TiDB's deadlocks have no such file). */
export function DeadlocksPane({ model, profileId, engine }: { model: MonitorModel; profileId: string; engine?: Engine }) {
  useTopics(model, ["deadlocks", "status", "connection"]);
  const [selected, setSelected] = useState<string | null>(null);
  // The full read runs once per monitor (and on Refresh), never on every visit to this pane (B7, metric 30).
  const read = (force = false) => model.readDeadlocks(() => rpc("monitor.deadlocks", { monitorId: model.monitorId }), force);
  useEffect(() => { void read(); }, [model]); // eslint-disable-line react-hooks/exhaustive-deps
  const events = model.deadlockRead?.events;
  const error = model.deadlockRead?.error ?? null;
  const all = useMemo(() => {
    const byId = new Map<string, DeadlockEvent>();
    for (const e of [...model.deadlocks, ...(events ?? [])]) if (!byId.has(e.id)) byId.set(e.id, e);
    return [...byId.values()].sort((a, b) => b.at - a.at).slice(0, 200);
  }, [model.deadlocks, events]);
  const view = paneView(model, "deadlocks", all.length > 0, "No deadlocks in the last 24 hours");
  const ev = all.find((e) => e.id === selected) ?? all[0];
  const refresh = (
    <button className="q-btn" disabled={model.readingDeadlocks} onClick={() => void read(true)} title="Read the server's deadlock history again">
      {model.readingDeadlocks ? "Reading…" : "Refresh"}
    </button>
  );
  if (all.length === 0 && model.readingDeadlocks && view.kind === "empty") return <PaneStateBody view={{ kind: "loading" }} />;
  if (error && all.length === 0) return <><PaneStateBody view={{ kind: "degraded", reason: error }} /><div className="p-2 flex justify-center">{refresh}</div></>;
  if (view.kind === "empty") return <><PaneStateBody view={view} /><div className="p-2 flex justify-center">{refresh}</div></>;
  if (view.kind !== "content") return <PaneStateBody view={view} />;
  return (
    <div className="flex-1 min-h-0 flex flex-col">
      <PaneNotice model={model} pane="deadlocks" />
      <div className="px-3 py-1 border-b border-line flex items-center gap-2 text-[11px]">
        <span className="text-muted">{deadlockCount(all)} deadlock{deadlockCount(all) === 1 ? "" : "s"}{error ? ` · last read failed: ${error}` : ""}</span>
        <span className="flex-1" />
        {refresh}
      </div>
      <div className="flex-1 min-h-0 flex">
        <div className="w-[300px] shrink-0 border-r border-line overflow-auto text-[12px]" data-testid="deadlock-list">
          {all.map((e) => (
            <button key={e.id} className={`block w-full text-left px-3 py-1.5 border-b border-line/50 ${ev?.id === e.id ? "bg-accent/15 q-hl" : "hover:bg-hover"}`} onClick={() => setSelected(e.id)}>
              <div className="text-fg">{new Date(e.at).toLocaleString()}</div>
              <div className="text-muted">{deadlockDatabases([e]) ?? "—"} · {deadlockCount([e]) > 1 ? `${e.count} deadlocks · ` : ""}{e.processes.length} processes{e.partial ? " · partial" : ""}</div>
            </button>
          ))}
        </div>
        {ev && <DeadlockDetail event={ev} model={model} profileId={profileId} engine={engine} />}
      </div>
    </div>
  );
}

/**
 * Exports running, from the confirmation to the last part saved (by export key: monitor and event): the save dialog
 * between the two busy steps is not tracked, and a second export there would take the key the first one's copy is
 * about to use. Module-wide, so another event's export (or this event shown again) is not held up or let through;
 * observable, so the button shows busy while the dialog is open.
 */
const exportsInFlight = inFlightKeys();

function DeadlockDetail({ event, model, profileId, engine }: { event: DeadlockEvent; model: MonitorModel; profileId: string; engine?: Engine }) {
  const canExport = !engine || engine === "mssql";
  const exportKey = busyKey("deadlockExport", model.monitorId, event.id);
  const saveKey = busyKey("deadlockExportSave", model.monitorId, event.id);
  const writing = useBusyKey(exportKey);
  const saving = useBusyKey(saveKey);
  // The save dialog sits between the two busy steps: the button still says so, and a click there does nothing.
  const held = useInFlight(exportsInFlight, exportKey);
  const exporting = writing || saving || held;
  const exportXdl = async () => {
    if (exportsInFlight.has(exportKey) || isBusy(exportKey) || isBusy(saveKey)) return;
    const ok = await ask<boolean>((resolve) => ({ kind: "confirm", title: "Export the deadlock graph?", body: "The .xdl file contains the query text of every process in the deadlock (user data).", ok: "Export", resolve }));
    if (!ok) return;
    if (exportsInFlight.has(exportKey) || isBusy(exportKey) || isBusy(saveKey)) return;
    exportsInFlight.add(exportKey);
    try {
      // The status bar says so while the engine writes the file, not while the save dialog is open.
      const f = await trackBusy(exportKey, "Exporting the deadlock graph…",
        () => rpc("monitor.deadlockXml", { monitorId: model.monitorId, eventId: event.id, confirmedText: true }), { short: "Exporting…" });
      const saved = await saveExport(f.path, f.fileName, { name: "Deadlock graph", extension: "xdl", mime: "application/xml" },
        (save) => trackBusy(saveKey, `Saving ${f.fileName}…`, save, { short: "Saving…" }));
      if (saved) toast("success", `Saved ${saved}`);
    } catch (e) {
      toast("error", String((e as Error)?.message ?? e));
    } finally {
      exportsInFlight.delete(exportKey);
    }
  };
  return (
    <div className="flex-1 min-w-0 flex flex-col">
      <div className="px-3 py-1.5 border-b border-line flex items-center gap-2 text-[11px]">
        <span className="text-muted">{event.source}{event.partial ? " · the report was cut off; what could be read is shown" : ""}</span>
        <span className="flex-1" />
        {canExport && (
          <button className="q-btn" aria-disabled={exporting || undefined} aria-busy={exporting || undefined} onClick={() => void exportXdl()}>
            <BusyButtonContent busy={exporting} label="Export .xdl…" busyLabel="Exporting…" />
          </button>
        )}
      </div>
      <div className="flex-1 min-h-0 overflow-auto">
        <DeadlockGraph event={event} engine={engine} />
        <div className="p-3 space-y-2 text-[12px]">
          {event.processes.map((p) => <ProcessCard key={p.id} p={p} profileId={profileId} engine={engine} />)}
        </div>
      </div>
    </div>
  );
}

/**
 * A deadlock process as the user knows it: its session; on TiDB, which records no session, its transaction (`short`: the
 * id's last 8 digits, for the graph's box). Elsewhere a process without a session (a cut-off report) stays "session ?".
 */
export function processLabel(p: DeadlockProcess, engine?: Engine, short = false): string {
  if (p.spid != null || engine !== "tiDb") return `session ${p.spid ?? "?"}`;
  return `transaction ${short && p.id.length > 8 ? `…${p.id.slice(-8)}` : p.id}`;
}

function ProcessCard({ p, profileId, engine }: { p: DeadlockProcess; profileId: string; engine?: Engine }) {
  return (
    <div className={`border rounded p-2 ${p.victim ? "border-err" : "border-line"}`}>
      <div className="flex gap-2 items-baseline">
        <b className={p.victim ? "text-err" : "text-fg"}>{p.victim ? "Victim · " : ""}{escapeForDisplay(processLabel(p, engine))}</b>
        <span className="text-muted">{escapeForDisplay([p.login, p.host, p.program].filter(Boolean).join(" · "))}</span>
        <span className="flex-1" />
        {p.text && <button className="q-btn !h-[18px] text-[10px]" onClick={() => void navigator.clipboard.writeText(p.text!)}>Copy text</button>}
        {p.text && <button className="q-btn !h-[18px] text-[10px]" onClick={() => newQueryTab({ profileId, text: p.text!, title: `Deadlock ${p.spid ?? p.id}.sql` })}>Open in new tab</button>}
      </div>
      <div className="text-muted">{escapeForDisplay([p.isolationLevel, p.lockMode && `mode ${p.lockMode}`, p.waitResource && `waits on ${p.waitResource}`, p.waitMs != null && `for ${ms(p.waitMs)}`].filter(Boolean).join(" · "))}</div>
      {p.text && <pre className="q-mono text-[11px] mt-1 whitespace-pre-wrap max-h-[120px] overflow-auto select-text">{escapeBlock(p.text)}</pre>}
    </div>
  );
}

/** Processes on the left, resources on the right; owner edges solid, waiter edges dashed; the victim in the error colour.
 *  Drawn at its own size (1 unit = 1 px): scaled to the pane (380 px in a 960 px window) its 11 px labels shrank to 6 px.
 *  A narrower pane scrolls sideways. */
export function DeadlockGraph({ event, engine }: { event: DeadlockEvent; engine?: Engine }) {
  const W = 760, rowH = 46;
  const procs = event.processes;
  const res = event.resources;
  const h = Math.max(procs.length, res.length) * rowH + 24;
  const py = (i: number) => 20 + i * rowH;
  const ry = py;
  const pIndex = new Map(procs.map((p, i) => [p.id, i]));
  return (
    <div className="border-b border-line overflow-x-auto">
      <svg width={W} height={h} viewBox={`0 0 ${W} ${h}`} className="block" role="img" aria-label="Deadlock graph" data-testid="deadlock-graph">
        {res.flatMap((r, ri) =>
          r.owners.filter((o) => pIndex.has(o.processId)).map((o, oi) => {
            const pi = pIndex.get(o.processId)!;
            return (
              <line key={`${r.id}-${o.processId}-${oi}`} x1={230} y1={py(pi) + 14} x2={500} y2={ry(ri) + 14}
                stroke={o.role === "owner" ? "var(--q-accent)" : "var(--q-err)"} strokeWidth={1.5} strokeDasharray={o.role === "waiter" ? "5 4" : undefined} />
            );
          }),
        )}
        {procs.map((p, i) => (
          <g key={p.id}>
            <rect x={10} y={py(i)} width={220} height={28} rx={14} fill="var(--q-panel)" stroke={p.victim ? "var(--q-err)" : "var(--q-line-strong)"} strokeWidth={p.victim ? 2.5 : 1} />
            <text x={24} y={py(i) + 18} fill="var(--q-fg)" fontSize={11}>{`${p.victim ? "✕ " : ""}${escapeForDisplay(processLabel(p, engine, true))}${p.lockMode ? ` (${escapeForDisplay(p.lockMode)})` : ""}`}</text>
          </g>
        ))}
        {res.map((r, i) => (
          <g key={r.id}>
            <rect x={500} y={ry(i)} width={250} height={28} fill="var(--q-raised)" stroke="var(--q-line-strong)" />
            <text x={510} y={ry(i) + 18} fill="var(--q-fg)" fontSize={11}>{`${escapeForDisplay(r.kind)}: ${escapeForDisplay(r.object ?? r.id).slice(0, 34)}`}</text>
          </g>
        ))}
      </svg>
    </div>
  );
}
