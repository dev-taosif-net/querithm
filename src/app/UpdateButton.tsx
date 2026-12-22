// Top-bar Update button (§16 updater): shown only while a newer release is known, next to Settings.
import { useUi } from "../store/ui";
import { useUpdates } from "../store/updates";
import { Icon } from "./icons";

function openUpdateDialog() {
  const ui = useUi.getState();
  if (!ui.dialogs.some((d) => d.kind === "update")) ui.openDialog({ kind: "update" });
}

export function percent(downloaded: number, total: number | null) {
  return total ? Math.min(100, Math.floor((downloaded * 100) / total)) : null;
}

/**
 * `compact`: the one-row layout, whose bar also holds the query's tools: below 1280 px the button shows its dot and icon,
 * the word in its tooltip and name (plan S6, measured with Production, a transaction and an update).
 */
export function UpdateButton({ compact = false }: { compact?: boolean }) {
  const phase = useUpdates((s) => s.phase);
  const version = useUpdates((s) => s.info?.version);
  const pct = useUpdates((s) => percent(s.downloaded, s.total));
  if (!version || phase === "idle") return null;
  const label =
    phase === "downloading" ? `Updating${pct === null ? "…" : ` ${pct}%`}` : phase === "installing" ? "Restarting…" : "Update";
  return (
    <button
      type="button"
      className={`q-tb shrink-0 font-semibold border ${
        phase === "failed"
          ? "border-warn/60 !bg-warn/(--q-warn-row-alpha) text-warn hover:!bg-warn/(--q-toast-alpha)"
          : "border-accent/60 !bg-accent/10 text-accent hover:!bg-accent/15"
      }`}
      // The progress is in the tooltip too: the compact face shows no word.
      title={phase === "failed" ? "The update did not finish. Click for details." : label === "Update" ? `Querithm ${version} is available` : `${label} (Querithm ${version})`}
      aria-label={`Update to Querithm ${version}`}
      onClick={openUpdateDialog}
    >
      <span aria-hidden className={`w-1.5 h-1.5 rounded-full ${phase === "failed" ? "bg-warn" : "bg-accent"} ${compact ? "max-[1280px]:hidden" : ""}`} />
      {compact && <span aria-hidden className="hidden max-[1280px]:flex"><Icon name="download" size={14} /></span>}
      <span className={compact ? "max-[1280px]:hidden" : ""}>{label}</span>
    </button>
  );
}
