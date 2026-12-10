// The target box of a production confirmation: connection, server, database and what the change does. Shown by the
// guard dialog and by the grid's review dialog when that one is the confirmation. Every name comes from the server or
// the profile, so it is escaped (PT9-2: no bidi overrides or line separators reach the screen).
import { useRef } from "react";
import type { GuardBlock } from "../ipc/contract";
import { escapeForDisplay } from "../monitor/format";
import { useUi } from "../store/ui";

/**
 * "Safety settings…" in a production confirmation's footer: cancels it (nothing runs) and opens Settings at Production
 * confirmations, once however fast it is clicked.
 */
export function SafetySettingsButton({ cancel }: { cancel: () => void }) {
  const opened = useRef(false);
  const open = () => {
    if (opened.current) return;
    opened.current = true;
    cancel();
    if (!useUi.getState().dialogs.some((x) => x.kind === "settings")) {
      useUi.getState().openDialog({ kind: "settings", page: "execution", focus: "prodConfirmations" });
    }
  };
  return (
    <button type="button" className="q-btn q-btn-ghost mr-auto text-[11px] text-muted hover:text-fg" onClick={open}>
      Safety settings…
    </button>
  );
}

export function GuardTarget({ block, tone }: { block: GuardBlock; tone: "warn" | "danger" }) {
  const findings = block.findings ?? [];
  return (
    <div className={`p-3 bg-bg border ${tone === "warn" ? "border-warn/45" : "border-err/40"} rounded-lg space-y-1.5 q-mono text-[11px]`} data-q-guard-target="">
      <div>
        <span className="text-muted">Connection:</span>{" "}
        <b className={tone === "warn" ? "text-warn" : "text-err"}>{escapeForDisplay(block.profileName ?? "")}</b>{" "}
        <span className="text-muted">({escapeForDisplay(block.server ?? "")})</span>
      </div>
      <div>
        <span className="text-muted">Database:</span>{" "}
        <b className="text-fg">{block.database != null ? escapeForDisplay(block.database) : "(default)"}</b>
      </div>
      {findings.map((f, i) => (
        <div key={i} className="pt-1 border-t border-line/60">
          <div>
            <span className="text-muted">Rule:</span> <b className="text-warn">{escapeForDisplay(f.description ?? "")}</b>
            {f.line > 0 && <span className="text-muted"> (line {f.line})</span>}
          </div>
          {f.statement && <div className="pt-1 text-err break-all">{escapeForDisplay(f.statement)}</div>}
        </div>
      ))}
    </div>
  );
}
