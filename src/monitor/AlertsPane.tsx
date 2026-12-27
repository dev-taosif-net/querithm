// Local alerts (B9): the profile's rules and its newest alerts. The sidecar judges; this only shows and edits. Alerts run
// while an Activity tab of the server is open, and say so.
import { useEffect, useRef, useState } from "react";
import type { AlertRuleChange, AlertRuleKind, AlertRuleView, MonitorAlert } from "../ipc/contract";
import { rpc } from "../ipc/client";
import { toast } from "../store/ui";
import type { MonitorModel } from "./model";
import { escapeForDisplay } from "./format";
import { useTopics } from "./useModel";
import { PaneStateBody, paneView } from "./PaneStateView";

/** `scale`: the sidecar's unit per shown unit (bytes per GB), so nobody types 10737418240. */
export const RULES: Record<AlertRuleKind, { title: string; about: string; unit?: string; scale?: number }> = {
  blockedSession: { title: "Blocked session", about: "A session has waited for another one's lock for", unit: "seconds" },
  idleHeadBlocker: { title: "Idle blocker", about: "A session that blocks others has sat idle with an open transaction for", unit: "seconds" },
  cpu: { title: "CPU", about: "The server's CPU is at or over", unit: "%" },
  deadlock: { title: "Deadlocks", about: "New deadlocks between two checks, at least", unit: "" },
  replicaLag: { title: "Replication lag", about: "A replica is behind by", unit: "seconds" },
  replicationSlot: { title: "Replication slot", about: "A slot is lost, or keeps at least", unit: "GB of WAL", scale: 1024 ** 3 },
  transactionIdAge: { title: "Transaction ID age", about: "A database's oldest transaction ID is older than", unit: "million transactions", scale: 1_000_000 },
  logSpace: { title: "Transaction log space", about: "A log has used, of the size it can reach,", unit: "%" },
  queryStoreReadOnly: { title: "Query Store stopped", about: "Query Store stopped collecting in one of the first 50 databases (checked every 5 minutes)" },
  connectionLost: { title: "Connection lost", about: "The monitor cannot reach the server" },
};

const STATE: Record<AlertRuleView["state"], { text: string; cls: string }> = {
  off: { text: "Off", cls: "text-muted" }, ok: { text: "OK", cls: "text-ok" }, pending: { text: "Over, waiting", cls: "text-warn" },
  firing: { text: "Firing", cls: "text-err font-semibold" }, noData: { text: "No data", cls: "text-muted" }, error: { text: "Failed", cls: "text-err" },
};
const SNOOZES = [[15, "15 min"], [60, "1 hour"], [480, "8 hours"], [1_440, "1 day"]] as const;
const time = (at: number) => new Date(at).toLocaleString();

export function AlertsPane({ model }: { model: MonitorModel }) {
  useTopics(model, ["alerts", "connection"]);
  const [error, setError] = useState<string | null>(null);
  const a = model.alerts;
  useEffect(() => {
    if (!model.stopped && !model.alerts) rpc("monitor.alerts", { monitorId: model.monitorId }).then((r) => { if (r && !model.alerts) model.setAlerts(r); }, (e) => setError(String(e?.message ?? e)));
  }, [model]); // eslint-disable-line react-hooks/exhaustive-deps -- once per monitor: events keep it current
  if (model.stopped) return <PaneStateBody view={paneView(model, "sessions", false, "")} />;
  if (!a) return <PaneStateBody view={error ? { kind: "error", message: error } : { kind: "loading" }} />;
  // The new state comes as monitor.alert, in order with the other changes: the answer itself may be older by now.
  const call = (p: Promise<unknown>) => p.then(() => true, (e) => { toast("error", String(e?.message ?? e)); return false; });
  const save = (change: AlertRuleChange) => call(rpc("monitor.setAlertRules", { monitorId: model.monitorId, rules: [change] }));
  const snooze = (kind: AlertRuleKind, minutes: number) => void call(rpc("monitor.snoozeAlert", { monitorId: model.monitorId, kind, minutes }));
  const here = a.rules.filter((r) => !r.unavailable);
  const not = a.rules.filter((r) => r.unavailable);
  return (
    <div className="flex-1 min-h-0 overflow-auto p-3 space-y-4 text-[12px]" data-testid="alerts">
      <section aria-label="Alerts">
        <h3 className="text-[11px] font-semibold text-muted mb-1">Alerts</h3>
        {a.alerts.length === 0 ? <div className="text-muted">No alerts yet.{here.some((r) => r.rule.enabled) ? "" : " Every rule is off: switch on the ones you want below."}</div> : (
          <ul className="border border-line rounded divide-y divide-line/50 max-h-[260px] overflow-auto" data-testid="alert-list">
            {a.alerts.map((x) => <AlertRow key={x.id} alert={x} />)}
          </ul>
        )}
      </section>
      <section aria-label="Rules">
        <h3 className="text-[11px] font-semibold text-muted mb-1">Rules for this connection</h3>
        {a.error && <div className="text-err mb-1 select-text">{a.error}</div>}
        {model.paused && <div className="text-warn mb-1">Paused: nothing is checked until you resume.</div>}
        <div className="border border-line rounded divide-y divide-line/50">
          {here.map((r) => <RuleRow key={r.rule.kind} view={r} save={save} snooze={snooze} />)}
        </div>
        <div className="text-muted text-[11px] mt-1">Rules are checked while an Activity tab of this server is open. You are told once each time one fires, with a message in Querithm; alerts never contain query text.</div>
      </section>
      {not.length > 0 && (
        <section aria-label="Rules this server does not have" className="text-muted text-[11px]">
          {not.map((r) => <div key={r.rule.kind}>{RULES[r.rule.kind].title}: {r.unavailable}</div>)}
        </section>
      )}
    </div>
  );
}

function AlertRow({ alert: x }: { alert: MonitorAlert }) {
  return (
    <li className="px-3 py-1.5 flex items-baseline gap-3" data-alert-state={x.state}>
      <span className={`w-[70px] shrink-0 ${x.state === "firing" ? "text-err font-semibold" : "text-muted"}`}>{x.state === "firing" ? "Firing" : x.state === "resolved" ? "Resolved" : "Ended"}</span>
      <span className="min-w-0 flex-1 select-text">{escapeForDisplay(x.message)}{x.silenced ? <span className="text-muted"> (snoozed)</span> : null}</span>
      <span className="text-muted shrink-0">{time(x.firedAt)}{x.endedAt != null ? ` – ${new Date(x.endedAt).toLocaleTimeString()}` : ""}</span>
    </li>
  );
}

function RuleRow({ view, save, snooze }: { view: AlertRuleView; save: (change: AlertRuleChange) => Promise<boolean>; snooze: (kind: AlertRuleKind, minutes: number) => void }) {
  const { rule } = view;
  const t = RULES[rule.kind];
  const scale = t.scale ?? 1;
  const st = STATE[view.state];
  // One after another, so that the last value typed is the last one stored. Only the changed field is sent: the sidecar puts
  // it on top of what is stored by then, which another Activity tab may have changed.
  const queue = useRef<Promise<unknown>>(Promise.resolve());
  const change = (patch: Omit<AlertRuleChange, "kind">): Promise<boolean> => {
    const done = queue.current.then(() => save({ kind: rule.kind, ...patch }));
    queue.current = done;
    return done;
  };
  return (
    <div className="px-3 py-1.5 flex items-start gap-3" data-testid={`rule-${rule.kind}`}>
      <label className="w-[160px] shrink-0 min-h-[22px] flex items-center gap-1.5 font-semibold">
        <input type="checkbox" checked={rule.enabled} onChange={(e) => void change({ enabled: e.target.checked })} /> {t.title}
      </label>
      {/* The sentence wraps inside its own column; state and snooze keep their places. */}
      <div className="flex-1 min-w-0">
        <div className="flex items-center gap-x-2 gap-y-1 flex-wrap min-h-[22px] text-muted">
          <span>{t.about}</span>
          {view.unit != null && (
            <span className="flex items-center gap-1">
              <NumberField label={`${t.title} threshold`} value={rule.threshold / scale} min={view.min / scale} max={view.max / scale} save={(v) => change({ threshold: v * scale })} />{t.unit}
            </span>
          )}
          {view.hasFor && (
            <span className="flex items-center gap-1">
              for <NumberField label={`${t.title} waiting time in seconds`} value={rule.forSeconds} min={0} max={3_600} whole save={(v) => change({ forSeconds: v })} /> seconds
            </span>
          )}
        </div>
        {view.reason && <div className="text-[11px] text-muted select-text">{escapeForDisplay(view.reason)}</div>}
      </div>
      <span className={`w-[84px] shrink-0 leading-[22px] text-right ${st.cls}`}>{st.text}</span>
      {view.snoozedUntil != null ? (
        <button className="q-btn w-[92px] shrink-0" onClick={() => snooze(rule.kind, 0)} title={`Snoozed until ${time(view.snoozedUntil)}`}>End snooze</button>
      ) : (
        <select className="q-input h-[22px] py-0 w-[92px] shrink-0" value="" disabled={!rule.enabled} aria-label={`Snooze ${t.title}`} onChange={(e) => snooze(rule.kind, Number(e.target.value))}>
          <option value="">Snooze…</option>
          {SNOOZES.map(([m, text]) => <option key={m} value={m}>{text}</option>)}
        </select>
      )}
    </div>
  );
}

/** Saved on Enter or when focus leaves; a value that cannot be saved goes back to the stored one. */
function NumberField({ label, value, min, max, whole, save }: { label: string; value: number; min: number; max: number; whole?: boolean; save: (v: number) => Promise<boolean> }) {
  const [text, setText] = useState(String(value));
  // The value sent last, which may not be the stored one yet: typing the old number again before that is a change too.
  const sent = useRef(value);
  // The stored one now: a save that fails goes back to it, also when an earlier save was stored meanwhile.
  const stored = useRef(value);
  useEffect(() => {
    sent.current = stored.current = value;
    setText(String(value));
  }, [value]);
  const commit = () => {
    const v = whole ? Math.round(Number(text)) : Number(text);
    if (text.trim() === "" || !Number.isFinite(v)) { setText(String(sent.current)); return; } // sent already: back to the stored one it would be taken for a change
    if (v === sent.current) { setText(String(v)); return; }
    sent.current = v;
    void save(v).then((ok) => {
      if (ok) return;
      sent.current = stored.current;
      setText(String(stored.current));
    });
  };
  return (
    <input type="number" className="q-input h-[22px] w-[72px] text-fg" aria-label={label} value={text} min={min} max={max} step={whole ? 1 : "any"}
      onChange={(e) => setText(e.target.value)} onBlur={commit} onKeyDown={(e) => { if (e.key === "Enter") commit(); }} />
  );
}

/** The tab's label with the number of alerts firing: its own subscription, so an alert never re-renders the tab (U1). */
export function AlertsLabel({ model }: { model: MonitorModel }) {
  useTopics(model, ["alerts"]);
  const n = model.alerts?.alerts.filter((a) => a.state === "firing").length ?? 0;
  return <>Alerts{n > 0 && <span className="ml-1 text-err" aria-label={`${n} firing`}>({n})</span>}</>;
}
