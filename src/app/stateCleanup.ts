// Memory audit 2026-11-27 (H7, M4, L2): per-tab and per-server state kept outside the tab and connection stores is
// dropped when what it belongs to goes away, so a long session does not keep every closed tab's or disconnected
// server's leftovers. Everything dropped here is rebuilt on demand (read again after a reconnect, or empty for a new tab).
import { useTabs, type TabState } from "../store/tabs";
import { useConnections } from "../store/connections";
import { useUsages } from "../store/usages";
import { useDiag } from "../store/diag";
import { useExplorer } from "../explorer/explorerState";
import { forgetRowCounts } from "../editor/rowCounts";
import { forgetUsage } from "../editor/usage";
import { useBlocking } from "../monitor/monitorActions";
import { forgetTraceDecorations } from "../trace/TracePanel";

/** A tab went away (closed, or removed by a restore): its usages view, trace, debug session and banners go too. */
export function forgetTab(t: TabState) {
  useUsages.getState().clear(t.id);
  forgetTraceDecorations(t.id);
  const diag = useDiag.getState();
  if (t.traceId) diag.dropTrace(t.traceId);
  if (t.debugId) diag.dropDebug(t.debugId);
  // A debug session the tab no longer names (stopped) is still kept under its id: drop those of this tab too.
  for (const d of Object.values(diag.debugs)) if (d.tabId === t.id) diag.dropDebug(d.debugId);
  if (t.sessionId) useBlocking.getState().forget(t.sessionId);
}

/** A server was disconnected or its profile deleted. */
export function forgetServer(profileId: string) {
  useExplorer.getState().forgetProfile(profileId);
  forgetRowCounts(profileId);
  forgetUsage(profileId);
}

export function installStateCleanup(): () => void {
  const offTabs = useTabs.subscribe((s, prev) => {
    if (s.tabs === prev.tabs) return;
    for (const id in prev.tabs) {
      const was = prev.tabs[id];
      const now = s.tabs[id];
      if (!now) forgetTab(was);
      else {
        // A session that ended (disconnect, engine loss), a trace stopped or a debug session ended: the tab no longer
        // names it, so nothing shows it again.
        if (was.sessionId && was.sessionId !== now.sessionId) useBlocking.getState().forget(was.sessionId);
        if (was.traceId && was.traceId !== now.traceId) useDiag.getState().dropTrace(was.traceId);
        if (was.debugId && was.debugId !== now.debugId) useDiag.getState().dropDebug(was.debugId);
      }
    }
  });
  const offConn = useConnections.subscribe((s, prev) => {
    if (s.order === prev.order) return;
    for (const id of prev.order) if (!s.order.includes(id)) forgetServer(id);
  });
  return () => {
    offTabs();
    offConn();
  };
}
