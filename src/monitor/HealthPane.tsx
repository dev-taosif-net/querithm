// Server health (B8): what the server says about replication, space, memory, long maintenance and its databases, the worst
// first. Levels come from the sidecar (HealthRules); a value the server does not report is a dash with the reason.
import type { HealthCard, HealthKind, HealthLevel } from "../ipc/contract";
import type { MonitorModel } from "./model";
import { bytes, DASH, escapeForDisplay, ms, num } from "./format";
import { useTopics } from "./useModel";
import { PaneNotice, PaneStateBody, paneView } from "./PaneStateView";

const KIND: Record<HealthKind, string> = {
  replicaLag: "Replication", replicationSlot: "Replication slots", transactionIdAge: "Transaction ID age", logSpace: "Transaction log space", tempdbSpace: "tempdb space",
  memory: "Memory", maintenance: "Maintenance in progress", databaseState: "Databases",
};
const LEVEL: Record<HealthLevel, { text: string; cls: string }> = {
  critical: { text: "Critical", cls: "text-err" }, warning: { text: "Warning", cls: "text-warn" }, unknown: { text: "Not known", cls: "text-muted" },
  info: { text: "Info", cls: "text-muted" }, ok: { text: "OK", cls: "text-ok" },
};

export function healthValue(c: HealthCard): string {
  if (c.value == null) return DASH;
  switch (c.unit) {
    case "percent": return `${c.value.toFixed(c.value < 10 ? 1 : 0)}%`;
    case "bytes": return bytes(c.value);
    case "ms": return ms(c.value);
    default: return num(c.value);
  }
}

export function HealthPane({ model }: { model: MonitorModel }) {
  useTopics(model, ["health", "status", "connection"]);
  const cards = model.health ?? [];
  const view = paneView(model, "health", cards.length > 0, "The server reports nothing here");
  if (view.kind !== "content") return <><PaneNotice model={model} pane="health" /><PaneStateBody view={view} /></>;
  // The cards arrive worst first: so do the groups, by their first card.
  const groups = new Map<HealthKind, HealthCard[]>();
  for (const c of cards) (groups.get(c.kind) ?? groups.set(c.kind, []).get(c.kind)!).push(c);
  return (
    <div className={`flex-1 min-h-0 flex flex-col ${model.paused ? "text-muted" : ""}`} data-paused={model.paused || undefined}>
      <PaneNotice model={model} pane="health" />
      <div className="flex-1 min-h-0 overflow-auto p-3 space-y-3 text-[12px]" data-testid="health">
        {[...groups].map(([kind, list]) => (
          <section key={kind} aria-label={KIND[kind]}>
            <h3 className="text-[11px] font-semibold text-muted mb-1">{KIND[kind]}</h3>
            <div className="border border-line rounded divide-y divide-line/50">
              {list.map((c, i) => (
                <div key={`${c.subject}|${i}`} className="px-3 py-1.5 flex items-baseline gap-3" data-level={c.level}>
                  <span className={`w-[64px] shrink-0 font-semibold ${LEVEL[c.level].cls}`}>{LEVEL[c.level].text}</span>
                  <span className="w-[190px] shrink-0 truncate" title={escapeForDisplay(c.subject)}>{c.subject ? escapeForDisplay(c.subject) : "This server"}</span>
                  <span className="w-[76px] shrink-0 text-right q-mono">{healthValue(c)}</span>
                  <span className="text-muted min-w-0 select-text">{c.note ? escapeForDisplay(c.note) : ""}</span>
                </div>
              ))}
            </div>
          </section>
        ))}
        <div className="text-muted text-[11px]">Read every 30 seconds.</div>
      </div>
    </div>
  );
}
