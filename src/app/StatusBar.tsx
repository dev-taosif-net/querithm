import { useEffect, useState, useSyncExternalStore } from "react";
import { escapeForDisplay } from "../monitor/format";
import { useActiveTab } from "../store/tabs";
import { envColor, envLabel, useProfiles } from "../store/profiles";
import { EngineLogo } from "../connections/EngineLogo";
import { markEngine } from "../engines";
import { useExecutions } from "../store/executions";
import { useConnections } from "../store/connections";
import { repickFile } from "../connections/fileAccess";
import { serverAddress, serverAddressLine } from "../connections/serverAddress";
import { executionData } from "../results/model";
import { fmtMs } from "../results/MessagesPanel";
import { useEngineStatus } from "./engineStatus";
import { useLastBinding } from "./lastBinding";
import { BusyStatus, leastWidth } from "./BusyStatus";
import { Icon } from "./icons";
import { useSettings } from "../store/settings";

function useNow(active: boolean) {
  const [, set] = useState(0);
  useEffect(() => {
    if (!active) return;
    const t = setInterval(() => set((x) => x + 1), 1000);
    return () => clearInterval(t);
  }, [active]);
  return Date.now();
}

const EMPTY = { subscribe: () => () => {}, getVersion: () => 0 };

/**
 * Turns the editor's selection bar (src/editor/selectionBar.ts) on and off: the setting "Show selection actions", so
 * the bar's ×, Settings and this button always agree. It stays here when off, to turn the bar back on; the crossed-out
 * icon and aria-pressed say the state, not the color alone. Its own component: a change re-renders only it.
 */
function SelectionBarToggle() {
  const on = useSettings((s) => s.selectionActions);
  return (
    <button
      type="button"
      data-q-selection-bar-toggle
      className={`q-icon-btn !h-[18px] ${on ? "bg-accent/10 text-accent hover:bg-accent/15" : ""}`}
      aria-label="Selection bar"
      aria-pressed={on}
      title={on
        ? "Selection bar is on: Comment and Run selection appear beside text you select with the mouse. Click to turn it off"
        : "Selection bar is off. Click to show Comment and Run selection beside text you select with the mouse"}
      onClick={() => useSettings.getState().set({ selectionActions: !on })}
    >
      <Icon name={on ? "selectionBar" : "selectionBarOff"} strokeWidth={1.9} />
    </button>
  );
}

/**
 * server · database · TX state · execution timer · row count · selection bar on / off · sidecar health (§12). The quiet
 * half of "loud in one place": the top bar carries the environment badge, the database picker and the transaction clock; here the
 * environment is the 4 px edge and plain text.
 */
export function StatusBar() {
  const tab = useActiveTab();
  const last = useLastBinding(!!tab);
  const shown = tab ?? last;
  const profile = useProfiles((s) => s.profiles.find((p) => p.id === shown?.profileId));
  const disconnected = useConnections((s) => !!shown?.profileId && !!s.disconnected[shown.profileId]);
  // The tab's database file needs picking again (its grant was revoked, or the file moved or was replaced).
  const needsFile = useConnections((s) => !!tab?.profileId && !!s.servers[tab.profileId]?.repick);
  const view = useExecutions((s) => (tab?.activeExecutionId ? s.views[tab.activeExecutionId] : undefined));
  const data = tab?.activeExecutionId ? executionData.get(tab.activeExecutionId) : undefined;
  useSyncExternalStore((data ?? EMPTY).subscribe, (data ?? EMPTY).getVersion);
  const running = !!view && ["queued", "running", "streaming"].includes(view.state);
  const now = useNow(running);
  const engine = useEngineStatus();
  const color = envColor(profile);
  const elapsed = running ? now - view!.startedAt : view?.elapsedMs;
  const rows = data?.totalRows ?? 0;
  const address = serverAddress(profile);
  const addressLine = serverAddressLine(profile);
  const connection = profile ? `${envLabel[profile.environment].toUpperCase()} - ${escapeForDisplay(profile.name ?? "")}${tab?.spid ? ` (SPID ${tab.spid})` : ""}` : "";
  const risky = profile?.environment === "prod" || profile?.environment === "staging";

  return (
    <div className="h-[24px] bg-panel border-t border-line px-3 flex items-center justify-between text-[11px] shrink-0 gap-3" style={profile ? { borderTop: `4px solid ${color}` } : undefined}>
      {/* Where even the least widths do not fit, the left group's end is cut at its own edge, not drawn over the next group. */}
      <div className="flex items-center gap-3 min-w-0 overflow-x-clip">
        {profile ? (
          // A long name ends in an ellipsis (the tooltip has it whole), so it cannot push the indicators off; squeezed, it
          // keeps the environment and a few letters, or all of a short name.
          <span
            className="font-semibold flex items-center gap-1 text-fg whitespace-nowrap max-w-[320px] shrink-[10000]"
            style={{ minWidth: leastWidth(connection, 88) }}
            data-q-connection
            title={[escapeForDisplay(profile.name ?? ""), addressLine].filter(Boolean).join("\n") || undefined}
          >
            <EngineLogo engine={markEngine(profile)} size={12} />
            <span className="min-w-0 truncate">{connection}</span>
          </span>
        ) : (
          <span className="text-muted">No connection</span>
        )}
        {shown?.profileId && (
          // A long name ends in an ellipsis instead of running over the right group; the tooltip has it whole. First a session
          // error, then the server's address, then the connection's name give way: shrink weights 10,000 times apart, since
          // weights share the loss and a fraction of a pixel already draws an ellipsis.
          <span className="text-fg truncate min-w-[48px]" title={shown.database != null ? escapeForDisplay(shown.database) : undefined}>
            DB: {shown.database != null ? escapeForDisplay(shown.database) : "(default)"}
          </span>
        )}
        {/* Beside the name, not in it: a long name's ellipsis never hides it. */}
        {shown?.profileId && disconnected && <span className="text-fg whitespace-nowrap shrink-0 -ml-2">(disconnected)</span>}
        {address && (
          // Prod and Staging keep it down to 1280 px (a wrong server costs most there); the rest drop it below 1440 px.
          // Narrower, it stays in the connection's tooltip.
          <span
            className={`text-muted q-mono text-[11px] whitespace-nowrap truncate max-w-[240px] min-w-0 shrink-[100000000] ${risky ? "max-[1279px]:hidden" : "max-[1439px]:hidden"}`}
            title={addressLine}
            data-q-server-address
          >
            {address}{profile?.ssh ? " · SSH" : ""}
          </span>
        )}
        {/* Squeezed at 960 px (a finished run and a busy action on the right), it ends in an ellipsis after "TX". */}
        {tab?.txState === "open" && <span className="text-warn font-semibold truncate min-w-[32px]" title="A transaction is open: its connection stays with this tab" data-q-tx>TX · connection pinned</span>}
        {tab?.txState === "unknown" && <span className="text-warn truncate min-w-[32px]" title="Whether a transaction is open is not known">TX state unknown</span>}
        {tab?.traceId && <span className="text-ok whitespace-nowrap shrink-0">● Trace</span>}
        {tab?.memoryLost && (
          <span className="text-warn truncate" data-q-memory-lost title="The tab's in-memory database was lost; the next run starts a new, empty one.">
            In-memory database lost
          </span>
        )}
        {tab?.sessionError && <span className="text-err truncate min-w-[120px] shrink-[1000000000000]" title={escapeForDisplay(tab.sessionError)}>{escapeForDisplay(tab.sessionError)}</span>}
        {tab?.sessionError && needsFile && (
          <button type="button" className="q-btn h-[18px] px-1.5 text-[11px] shrink-0" onClick={() => void repickFile(tab.profileId!)}>Re-pick file…</button>
        )}
      </div>
      {/* A long busy label gives way first (to its least width, BusyStatus), then the left group; the right group never does, or
          its end (the Selection bar button, the engine's state) would leave the window. */}
      <div className="flex items-center text-muted whitespace-nowrap shrink-[10000] ml-auto"><BusyStatus /></div>
      <div className="flex items-center gap-4 text-muted whitespace-nowrap shrink-0">
        {view && (
          <>
            {/* data-q-run-state: the UI smoke waits on it (a run that has not started yet shows no "Executing"). */}
            <span className="text-fg font-medium" data-q-run-state={view.state}>
              {view.state === "queued" ? "Queued" : running ? "Executing" : view.state === "failed" ? "Error" : view.state === "cancelled" ? "Cancelled" : "Done"}
              {rows > 0 ? ` · ${rows.toLocaleString()} rows${data && data.resultSets.length > 1 ? ` (${data.resultSets.length} sets)` : ""}` : ""}
              {view.affectedRows != null && rows === 0 ? ` · ${view.affectedRows.toLocaleString()} affected` : ""}
            </span>
            <span>
              Client: <b className="text-fg">{fmtMs(elapsed)}</b>
              {view.serverElapsedMs != null && (
                <>
                  {" "}│ Server: <b className="text-ok">{fmtMs(view.serverElapsedMs)}</b>
                </>
              )}
            </span>
          </>
        )}
        <SelectionBarToggle />
        <span className={`font-medium flex items-center gap-1 ${engine.state === "running" || engine.state === "restarted" ? "text-ok" : engine.state === "dead" ? "text-warn" : "text-err"}`}>
          ● {engine.state === "running" || engine.state === "restarted" ? "Engine ready" : engine.state === "dead" ? "Engine restarting…" : "Engine stopped"}
        </span>
      </div>
    </div>
  );
}
