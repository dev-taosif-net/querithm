// User actions that span stores, the sidecar and the editor. UI components call these; they never call rpc for
// executions directly, so guards (§6), transaction prompts (§6 rule 5) and lazy sessions (§6 rule 1) live in one place.
import { stopMonitorsFor } from "../monitor/monitorActions";
import type { Dialect, Engine, ExecuteOptions, GuardBlock, ObjectRef, Profile, QueryParameter, ResultEditInfo, ScriptKind, ServerMessage, Severity } from "../ipc/contract";
import { actualPlanWithRun, assertNever, dialectOf, engineTraits, grammarDialect, knownEngine, sqlOnlyRefusal } from "../engines";
import { onNotify, rpc, RpcError, shell } from "../ipc/client";
import { isStreaming, ResultsDroppedError, stopAllStreams, stopStream, streamExecution } from "../ipc/frames";
import { ExecutionData, executionData, type RunSource } from "../results/model";
import { useExecutions } from "../store/executions";
import { useTabs, newTabId, sameDefinition, type BottomTab, type TabBinding, type TabState } from "../store/tabs";
import { useToolTabs } from "../store/toolTabs";
import { useProfiles } from "../store/profiles";
import { isDisconnected, obtainSecret, REPICK_HINT, useConnections } from "../store/connections";
import { needsRepick } from "../connections/fileGrants";
import { locationOf } from "../connections/auth";
import { newTabBinding } from "./tabBinding";
import { estimatedPlanOnly, planRefusal, txRefusal } from "./runRefusal";
import { isUntitledTitle, objectLabel, tabTitleText } from "./tabTitle";
import { escapeForDisplay } from "../monitor/format";
import { announce } from "../store/announce";
import { announceQueryDone } from "./announcements";
import { ensureTabSnapshot, sessionParam, tabScope, tabSnapshot, useSnapshots } from "../store/snapshots";
import { snapshotOf, useClosedTabs } from "../store/closedTabs";
import { tabRunOptions } from "./consistency";
import { WRITE_NOTE } from "./engineNotes";
import { useSettings } from "../store/settings";
import { ask, toast, useUi } from "../store/ui";
import { commandEditor, createModel, disposeModel, editorForTab, executableText, getModel, languageFor, setModelLanguage } from "../editor/editors";
import { setBaseline } from "../editor/quickDiff";
import { statementBoundsAt, statementTitle, undeclaredParameters, unsetUserVariables } from "../editor/completion";
import { monaco } from "../editor/monaco";
import { runnableKind } from "../editor/runnable";
import { hideSelectionBars } from "../editor/selectionBar";
import { displayKeys, RUN_KEYS, splitBinding } from "./shortcuts";
import { dropStagings, pendingIn } from "../results/staging";
import { engineGone } from "../store/engine";
import { resolvePendingEdits } from "../results/gridEdit";
import { heldByStaged } from "../results/resultViews";
import { keptPins } from "../results/resultLayout";
import { budgetText, RESULT_BUDGET_BYTES, runsToRelease, type HeldRun } from "../results/budget";
import { CHROME_UPDATE_MS } from "../results/useThrottledVersion";
import { notebookHooks } from "../notebook/hooks";
import { applyBusyKey, busyKey, busySource, changeDatabaseBusyKey, compareBusyKey, dropBusyFrom, isBusy, trackBusy, txBusyKey, TX_BUSY, whenDone } from "./busy";
import { abortable, cancellableRpc, isCancelled } from "../ipc/cancellable";

const KEEP_EXECUTIONS = 3;

function tab(id: string): TabState | undefined {
  return useTabs.getState().tabs[id];
}

function profileOf(t: TabState | undefined) {
  return useProfiles.getState().byId(t?.profileId);
}

// ---------------------------------------------------------------------------------------------------- tabs

let untitled = 0;

export interface NewTabOptions {
  profileId?: string;
  database?: string;
  text?: string;
  title?: string;
  readOnly?: boolean;
  boundObject?: TabState["boundObject"];
  filePath?: string;
  id?: string;
  activate?: boolean;
  pinned?: boolean;
  /** Keep the tab at the end of the strip (workspace restore keeps the saved order); new tabs otherwise open first, after any pinned tabs. */
  atEnd?: boolean;
  definitionOf?: TabState["definitionOf"];
  preview?: boolean;
  charts?: TabState["charts"];
  resultLayout?: TabState["resultLayout"];
  consistency?: TabState["consistency"];
  serialConsistency?: TabState["serialConsistency"];
}

/**
 * The database a new tab on `profileId` starts in when none was asked for: the one the most recently used tab on that
 * server is in, else the profile default, else the database the explorer's session landed in (the login's default).
 */
export function serverDatabase(profileId: string): string | undefined {
  const s = useTabs.getState();
  for (const id of s.mru) {
    const t = s.tabs[id];
    if (t?.profileId === profileId && t.database) return t.database;
  }
  return useProfiles.getState().byId(profileId)?.databaseDefault ?? useConnections.getState().servers[profileId]?.database ?? undefined;
}

/**
 * The connection a new query inherits: the active query tab's; with none in front (every tab closed, a tool tab
 * active), the one the last tab was on, while its profile still exists. The top bar shows the same one.
 */
export function inheritedBinding(): TabBinding | undefined {
  const t = activeTabState();
  if (t) return t;
  const last = useTabs.getState().lastBinding;
  return last?.profileId && useProfiles.getState().byId(last.profileId) ? last : undefined;
}

/** The connection a new tab starts on (§6): the one asked for ("" = none), else the inherited one. */
export function newQueryTabBinding(profileId?: string, database?: string) {
  return newTabBinding({ profileId, database }, inheritedBinding(), isDisconnected, serverDatabase);
}

export function newQueryTab(o: NewTabOptions = {}): string {
  const { profileId, database } = newTabBinding(o, inheritedBinding(), isDisconnected, serverDatabase);
  const id = o.id ?? newTabId();
  const profile = useProfiles.getState().byId(profileId);
  createModel(id, o.text ?? "", languageFor(profile?.engine));
  useTabs.getState().add({
    id, title: o.title ?? `SQLQuery${++untitled}.sql`, profileId, database, readOnly: o.readOnly, boundObject: o.boundObject, filePath: o.filePath, pinned: o.pinned,
    definitionOf: o.definitionOf, preview: o.preview, charts: o.charts, resultLayout: o.resultLayout,
    consistency: o.consistency, serialConsistency: o.serialConsistency,
  });
  ensureTabSnapshot(tab(id));
  workspaceHooks.onTabAdded?.(id, o.activate !== false, !!o.atEnd);
  return id;
}

export function duplicateTab(tabId: string): string | undefined {
  const t = tab(tabId);
  if (!t) return;
  const text = getModel(tabId)?.getValue() ?? "";
  const dot = t.title.lastIndexOf(".");
  const base = dot > 0 ? t.title.slice(0, dot) : t.title;
  const ext = dot > 0 ? t.title.slice(dot) : ".sql";
  return newQueryTab({
    profileId: t.profileId ?? "",
    database: t.database,
    text,
    title: `${base} (copy)${ext}`,
    consistency: t.consistency,
    serialConsistency: t.serialConsistency,
  });
}

export function activeTabState(): TabState | undefined {
  const s = useTabs.getState();
  return s.activeId ? s.tabs[s.activeId] : undefined;
}

/** Wired by the Dockview workspace (adds/activates/removes panels). */
export const workspaceHooks: {
  isTabVisible?(id: string): boolean;
  onTabAdded?: (id: string, activate: boolean, atEnd?: boolean) => void;
  /** Opens a tool tab (ER diagram, compare) as its own panel. */
  onToolAdded?: (id: string, title: string) => void;
  onTabRemoved?: (id: string) => void;
  activate?: (id: string) => void;
  /** On-screen tab order of the strip holding `tabId` (the active strip when omitted). */
  stripOrder?: (tabId?: string) => string[];
  /** On-screen order of every tab, strip by strip. */
  allOrder?: () => string[];
  /** Moves a tab to `index` within its strip. */
  moveTab?: (id: string, index: number) => void;
  /** The strip tab that has keyboard focus, if any (keys like Ctrl+Shift+PageUp act on it). */
  focusedTab?: () => string | undefined;
  /** Gives keyboard focus to a tab in its strip. */
  focusTab?: (id: string) => void;
  /** Moves a tab into a new group to the right of its own (the tab menu's Split right). */
  splitRight?: (id: string) => void;
  /** Where a tab is: its group's id and its position in that strip. */
  placeOf?: (id: string) => { groupId: string; index: number } | undefined;
  /** Puts a tab back in a group (when it still exists) at a position. */
  place?: (id: string, groupId: string | undefined, index: number) => void;
} = {};

/** How long closing a tab waits for its cancelled query to stop before it gives up and keeps the tab. */
export const CLOSE_CANCEL_WAIT_MS = 10_000;

/** True once the tab runs nothing (or is gone); false when it is still running after `ms`. */
function whenIdle(id: string, ms: number): Promise<boolean> {
  const idle = () => !tab(id)?.busy;
  if (idle()) return Promise.resolve(true);
  return new Promise((resolve) => {
    const done = (v: boolean) => {
      clearTimeout(timer);
      unsubscribe();
      resolve(v);
    };
    const timer = setTimeout(() => done(false), ms);
    const unsubscribe = useTabs.subscribe(() => idle() && done(true));
  });
}

/**
 * What closing a tab must settle first, without ending anything behind the user's back (§6 rule 5, D20): a running
 * query is cancelled only after "Cancel the running query?" (Keep tab is the default), staged grid edits are applied or
 * discarded, and an open — or possibly open (M9) — transaction asks Commit / Roll back / Cancel. False: the tab stays.
 * Quitting (H4) settles each tab the same way, but never dead-ends (W1, W4): a query that does not stop in time no
 * longer holds the quit (the engine's shutdown ends it and the server rolls back; staged grid edits, which cannot be
 * applied while it runs, are named first), a transaction is not asked about once the engine is gone (it went with the
 * engine's connections), and a COMMIT or ROLLBACK that fails offers "Quit anyway" (the server rolls back what was not
 * committed when the connection closes).
 */
export async function settleTab(id: string, o: { quit?: boolean; deletingProfile?: boolean } = {}): Promise<boolean> {
  // What stays when settling gives up: the tab (closing it), or the profile (deleting it keeps everything).
  const stays = o.deletingProfile ? "the profile was not deleted" : "the tab stays open";
  if (!tab(id)) return true;
  if (tab(id)!.busy) {
    if (!(await ask<boolean>((resolve) => ({ kind: "busyClose", tabId: id, quit: o.quit, resolve })))) return false;
    await cancelQuery(id);
    if (!(await whenIdle(id, CLOSE_CANCEL_WAIT_MS))) {
      if (o.quit) return confirmStagedLoss(id);
      toast("warn", `The query in "${tab(id)?.title}" has not stopped yet; ${stays}. Try again once it has.`);
      return false;
    }
    // The run's end and its session state arrive separately: read the transaction state now, so a transaction the
    // cancelled batch left open is never closed with the session.
    const sid = tab(id)?.sessionId;
    if (sid) {
      const st = await rpc("session.state", { sessionId: sid }).catch(() => undefined);
      if (st) useTabs.getState().update(id, { txState: st.txState, txStartedAt: st.txStartedAt ?? undefined, spid: st.spid ?? undefined });
    }
  }
  // A COMMIT or ROLLBACK still waiting on the server decides what is left to ask: never offer Rollback while a COMMIT
  // may be landing. (A pending BEGIN holds no work: the tab closes at once, and a session it opens later is closed.)
  // Bounded: closing keeps the tab open with the reason; quitting asks once more (W1: quitting never dead-ends, and the
  // server decides the transaction when the connection closes).
  // A BEGIN on a tab that already has its session is waited for too: once it lands, the Commit / Roll back question
  // below must be asked, never a plain close that leaves an open transaction behind on the server.
  const ending = txPending.get(id)?.op;
  const waits = mustWaitForTx(id);
  if (waits && !(await whenDone(txBusyKey(id), CLOSE_CANCEL_WAIT_MS))) {
    const t = tab(id);
    if (!t) return true;
    const word = ending === "rollback" ? "ROLLBACK" : ending === "begin" ? "BEGIN" : "COMMIT";
    const title = tabTitleText(t.title);
    if (o.quit) {
      activateTab(id);
      // W4: staged grid edits are named before they are lost, as when a query has not stopped.
      const staged = pendingIn(t.executions);
      const c = staged.reduce((a, s) => ({ u: a.u + s.counts.updates, i: a.i + s.counts.inserts, d: a.d + s.counts.deletes }), { u: 0, i: 0, d: 0 });
      const edits = staged.length ? ` The grid edits staged in it (${c.u} updated, ${c.i} new and ${c.d} deleted row(s)) are discarded.` : "";
      const outcome = ending === "commit"
        ? "Quitting closes the connection: the server decides whether the transaction was committed. Check the data after the next start."
        : "Quitting closes the connection, and the server rolls back the transaction.";
      return ask<boolean>((resolve) => ({
        kind: "confirm", title: "Quit anyway?", danger: true, ok: "Quit anyway",
        body: `The ${word} in "${title}" has not answered yet. ${outcome}${edits}`,
        resolve,
      }));
    }
    toast("warn", `The ${word} in "${title}" has not answered yet; ${stays}. Try again once it has.`);
    return false;
  }
  // A run started on the tab during any wait above (the session state read, the transaction) is asked about like any
  // running query: never closed under it.
  if (tab(id)?.busy) return settleTab(id, o);
  if (!(await resolvePendingEdits(id))) return false;
  // The edits prompt is another wait: a run or a transaction action started meanwhile is settled first, and the tab
  // is read only now, so a BEGIN that landed meanwhile is asked about (never a plain close over an open transaction).
  if (tab(id)?.busy || mustWaitForTx(id)) return settleTab(id, o);
  const t = tab(id);
  if (!t) return true;
  // An unknown state is treated as open (M9): the connection may hold uncommitted work.
  if (t.sessionId && t.txState !== "none") {
    // W1: quitting with the engine gone (dead and restarting, or failed): its connections closed with it and the server
    // rolled back what was open, so there is nothing left to commit or roll back (Roll back would fail and keep the app).
    if (o.quit && engineGone()) return true;
    const choice = await ask<"commit" | "rollback" | "cancel">((resolve) => ({ kind: "txClose", tabId: id, quit: o.quit, resolve }));
    if (choice === "cancel") return false;
    const failure = await txAction(id, choice);
    // A commit or rollback that failed leaves the transaction open: keep the tab so it can still be ended.
    const after = tab(id)?.txState;
    if (after && after !== "none") return o.quit ? confirmQuitAnyway(id, choice, failure) : false;
  }
  return true;
}

/** A COMMIT or ROLLBACK is pending on the tab, or a BEGIN on its open session: closing waits for its answer. */
function mustWaitForTx(id: string): boolean {
  const op = txPending.get(id)?.op;
  return op === "commit" || op === "rollback" || (op === "begin" && !!tab(id)?.sessionId);
}

/** The text of "Quit anyway" after a COMMIT or ROLLBACK that did not end the transaction while quitting (W1). */
export function quitAnywayBody(op: "commit" | "rollback", failure?: string): string {
  const what = op === "commit" ? "COMMIT" : "ROLLBACK";
  return `${what} did not end the transaction${failure ? `: ${failure}` : "."} Quitting closes the connection, and the server rolls back whatever was not committed.`;
}

/** W1: quitting after a failed COMMIT / ROLLBACK asks once more instead of keeping Querithm open with no way out. */
function confirmQuitAnyway(id: string, op: "commit" | "rollback", failure?: string): Promise<boolean> {
  activateTab(id);
  return ask<boolean>((resolve) => ({
    kind: "confirm", title: "Quit anyway?", danger: true, ok: "Quit anyway (the server rolls back)", body: quitAnywayBody(op, failure), resolve,
  }));
}

/**
 * W4: quitting while a cancelled query still runs. Its staged grid edits cannot be applied now (the session is busy),
 * so they are named before they are lost; nothing staged: the quit goes on (the engine's shutdown ends the query).
 */
async function confirmStagedLoss(id: string): Promise<boolean> {
  const t = tab(id);
  const staged = t ? pendingIn(t.executions) : [];
  if (!staged.length) return true;
  const c = staged.reduce((a, s) => ({ u: a.u + s.counts.updates, i: a.i + s.counts.inserts, d: a.d + s.counts.deletes }), { u: 0, i: 0, d: 0 });
  return ask<boolean>((resolve) => ({
    kind: "confirm", title: "Quit and discard the staged grid edits?", danger: true, ok: "Discard and quit",
    body: `The query in "${tabTitleText(t!.title)}" has not stopped, so the grid edits staged in it (${c.u} updated, ${c.i} new and ${c.d} deleted row(s)) cannot be applied now. Quitting discards them; the server rolls back what the query had not committed.`,
    resolve,
  }));
}

/**
 * Closes a tab once nothing would be lost (settleTab); there is no way to keep a transaction open without its tab.
 * `remember: false`: not kept for Reopen closed tab (a placeholder the app opened, such as the debugger's, that never
 * held anything of the user's).
 */
export async function closeTab(id: string, o: { batch?: string; remember?: boolean } = {}): Promise<boolean> {
  if (!(await settleTab(id))) return false;
  const t = tab(id);
  if (!t) return true;
  if (t.traceId) await rpc("trace.stop", { traceId: t.traceId }).catch(() => {});
  if (t.debugId) await rpc("debug.detach", { debugId: t.debugId }).catch(() => {});
  removeTab(id, o.batch, o.remember ?? true);
  return true;
}

function removeTab(id: string, batch?: string, remember = true) {
  const t = tab(id);
  if (!t) return;
  // Remember the text and the place before the model goes, so Ctrl+Shift+T can bring the tab back where it was.
  // A notebook is remembered as its document (without outputs).
  const closed = remember ? snapshotOf(t, t.notebook ? (notebookHooks.text?.(id) ?? "") : (getModel(id)?.getValue() ?? "")) : undefined;
  if (closed && t.notebook) Object.assign(closed, { sql: notebookHooks.serialize?.(id) ?? "", notebook: true });
  const place = workspaceHooks.placeOf?.(id);
  if (closed) useClosedTabs.getState().push({ ...closed, batch, groupId: place?.groupId, index: place?.index });
  for (const ex of t.executions) disposeExecution(ex);
  if (t.notebook) notebookHooks.dispose?.(id);
  if (t.sessionId) void rpc("session.close", { sessionId: t.sessionId, force: false }).catch(() => {});
  // What was working for the tab leaves the status bar: its session still opening stops (closed when it answers).
  dropBusyFrom(busySource.tab(id));
  workspaceHooks.onTabRemoved?.(id);
  useTabs.getState().remove(id);
  disposeModel(id);
}

export function disposeExecution(executionId: string) {
  unwatchCancel(executionId);
  dropStagings(executionId);
  // Its poll loop stops, and the shell drops the frames still coming (a run whose end already arrived has none left
  // there: discarding it would leave an entry the shell never removes).
  stopStream(executionId);
  // A view the webview wrote itself (a refusal, a lost database, a plan) has nothing in the sidecar to release.
  if (!isLocalView(executionId)) void rpc("query.close", { executionId }).catch(() => {});
  executionData.delete(executionId);
  dropResultSets(executionId);
  useExecutions.getState().drop(executionId);
}

// ---------------------------------------------------------------------------------------------------- sessions

/** A tab's session is opened on first use and is bound to (profile, database) (§6). */
/** The user chose not to reconnect a disconnected server: not an error worth a toast. */
export class ReconnectDeclined extends Error {
  constructor(message = "Not connected.") {
    super(message);
  }
}

/** A session that opened after its tab was closed or moved to another server or database: closed, and nothing to say. */
export class SessionAbandoned extends ReconnectDeclined {
  constructor() {
    super("tab closed");
    // Checked by name where a test may mock this module (the debugger's start).
    this.name = "SessionAbandoned";
  }
}

/**
 * Disconnect (Object Explorer): closes the explorer session and every tab session on the server, so nothing
 * runs there again until the user agrees to reconnect. Open transactions are rolled back only after a confirm.
 */
export async function disconnectServer(profileId: string) {
  const tabs = Object.values(useTabs.getState().tabs).filter((t) => t.profileId === profileId && t.sessionId);
  if (tabs.some((t) => t.busy)) {
    toast("warn", "A query is running on this server. Cancel it before disconnecting.");
    return;
  }
  const inTx = tabs.filter((t) => t.txState === "open").length;
  const maybe = tabs.filter((t) => t.txState === "unknown").length;
  if (inTx || maybe) {
    const parts = [
      inTx && `${inTx} tab${inTx === 1 ? " has an open transaction" : "s have open transactions"}`,
      maybe && `${maybe} tab${maybe === 1 ? " may have an open transaction" : "s may have open transactions"}`,
    ].filter(Boolean);
    const n = inTx + maybe;
    const ok = await ask<boolean>((resolve) => ({
      kind: "confirm", title: "Disconnect and roll back?", danger: true, ok: "Disconnect",
      body: `${parts.join(" and ")} on this server. Disconnecting rolls ${n === 1 ? "it" : "them"} back.`,
      resolve,
    }));
    if (!ok) return;
  }
  const name = useProfiles.getState().byId(profileId)?.name ?? "the server";
  await trackBusy(busyKey("disconnect", profileId),`Disconnecting from ${name}…`, async () => {
    await stopMonitorsFor(profileId);
    for (const t of tabs) {
      await rpc("session.close", { sessionId: t.sessionId!, force: true }).catch(() => {});
      useTabs.getState().update(t.id, { sessionId: undefined, txState: "none", txStartedAt: undefined, spid: undefined });
    }
    await useConnections.getState().disconnect(profileId);
  }, { short: "Disconnecting…", source: busySource.server(profileId) });
}

/**
 * The tab's session, opened on first use. While it opens, the tab, the Run button and the status bar say "Connecting…",
 * and a second caller (a double F5, two notebook cells) waits on the same open instead of opening another session.
 */
export async function ensureSession(tabId: string): Promise<string> {
  const t = tab(tabId);
  // The tab is gone (closed while a run reopened its session): callers end quietly, as for one closed while connecting.
  if (!t) throw new SessionAbandoned();
  if (t.sessionId) return t.sessionId;
  const profile = profileOf(t);
  if (!profile) throw new Error("Choose a connection for this tab first (Ctrl+Shift+U).");
  // Keyed by where it connects: after the tab moved to another server or database, a new open starts.
  return trackBusy(["session", tabId, profile.id, t.database ?? ""].join("\u001f"), `Connecting to ${profile.name}…`, (signal) => openTabSession(tabId, t, profile, signal), {
    short: "Connecting…", source: [busySource.tab(tabId), busySource.session(tabId)], cancellable: true,
  });
}

/** The user cancelled the tab's "Connecting…" (or closed the tab): nothing runs, and nothing is said. */
export class ConnectCancelled extends ReconnectDeclined {
  constructor() {
    super("Connection cancelled.");
    this.name = "ConnectCancelled";
  }
}

async function openTabSession(tabId: string, t: TabState, profile: Profile, signal?: AbortSignal): Promise<string> {
  if (useConnections.getState().disconnected[profile.id]) {
    const ok = await ask<boolean>((resolve) => ({
      kind: "confirm", title: `Reconnect to “${profile.name}”?`,
      body: "You disconnected from this server. Connect again to run the query?", ok: "Connect", resolve,
    }));
    if (!ok) throw new ReconnectDeclined();
    useConnections.setState((s) => ({ disconnected: Object.fromEntries(Object.entries(s.disconnected).filter(([k]) => k !== profile.id)) }));
  }
  // A new session must respect expiry even when the explorer is already connected.
  const secret = await obtainSecret(profile);
  // Cancel in the password prompt is the user's own cancel, as on the status item's "Connecting…": nothing is said.
  if (secret === null) throw new ConnectCancelled();
  let opened;
  try {
    // Cancel ends the wait at once; a session that opens afterwards is nobody's, so it is closed.
    opened = await abortable(() => rpc("session.open", { profileId: profile.id, database: t.database ?? null, secret: secret ?? null }), {
      signal, onLate: (late) => void rpc("session.close", { sessionId: late.sessionId, force: true }).catch(() => {}),
    });
  } catch (e) {
    // Cancelled because the tab closed: as quiet as any other abandoned open (the debugger checks for that name).
    if (isCancelled(e)) throw tab(tabId) ? new ConnectCancelled() : new SessionAbandoned();
    // A database file whose grant is gone (moved, replaced, revoked): say how to pick it again, and the server offers it.
    if (e instanceof RpcError && needsRepick(e.appCode)) {
      useConnections.getState().markNeedsFile(profile.id, `${e.message} ${REPICK_HINT}`);
      throw new Error(`${e.message} ${REPICK_HINT}`);
    }
    throw e;
  }
  // The tab was closed, or moved to another server or database, while this session opened: it is not the tab's
  // session (nothing would ever close it, or the next run would go to the old server), so close it. The caller's
  // action ends quietly: the user moved on.
  // Also when the user disconnected the server meanwhile: an explicit disconnect is never undone behind their back
  // (the reconnect below would clear it, and the query would run on the server they just left).
  const now = tab(tabId);
  const disconnected = !!useConnections.getState().disconnected[profile.id] || isBusy(busyKey("disconnect", profile.id));
  const moved = !!now && (now.profileId !== profile.id || (now.database ?? null) !== (t.database ?? null));
  if (disconnected || !now || moved || (now.sessionId && now.sessionId !== opened.sessionId)) {
    void rpc("session.close", { sessionId: opened.sessionId, force: true }).catch(() => {});
    // Moved by the user while connecting: what they started did not run, and the tab says so (an explicit disconnect
    // and a closed tab need no word).
    if (moved && !disconnected) toast("info", `Nothing ran in "${tabTitleText(now!.title)}": it moved to another server or database while connecting. Run it again there.`);
    throw new SessionAbandoned();
  }
  useTabs.getState().update(tabId, { sessionId: opened.sessionId, database: opened.database ?? t.database, sessionError: undefined, memoryLost: undefined });
  if (!useConnections.getState().servers[profile.id]) void useConnections.getState().connect(profile.id);
  return opened.sessionId;
}

export async function changeConnection(tabId: string, profileId: string, database?: string) {
  const t = tab(tabId);
  if (!t) return;
  // A run still being sent (its session opening, a prompt, the execute's round trip) carries its text and any
  // confirmation it was given for this connection: it is not moved under it (asked before and after the confirm).
  const starting = () => runStarting(tabId) && (toast("info", STILL_STARTING_SWITCH), true);
  if (starting() || cellsRunning(t)) return;
  if (t.txState !== "none" && !(await confirmTxSwitch(tabId))) return;
  if (t.busy) {
    toast("warn", "Cancel the running query before switching connection.");
    return;
  }
  if (cellsRunning(t)) return;
  if (starting()) return;
  // Database switches still queued for the old session are void: none is sent on it while it closes, nor on the new one.
  dropDatabaseSwitches(tabId);
  if (t.sessionId) await rpc("session.close", { sessionId: t.sessionId, force: true }).catch(() => {});
  const profile = useProfiles.getState().byId(profileId);
  const db = database ?? profile?.databaseDefault ?? undefined;
  setModelLanguage(tabId, languageFor(profile?.engine));
  useTabs.getState().update(tabId, {
    profileId, database: db, sessionId: undefined, txState: "none", txStartedAt: undefined, spid: undefined,
    // Chosen for the connection the tab leaves: a level another cluster may not meet, and work it was not asked to do.
    ...(profileId === t.profileId ? {} : { consistency: undefined, serialConsistency: undefined, tracing: undefined }),
  });
  ensureTabSnapshot(tab(tabId));
  if (!useConnections.getState().servers[profileId]) void useConnections.getState().connect(profileId);
}

/** §6 Safe switching: warn before leaving a session with an open transaction. */
async function confirmTxSwitch(tabId: string) {
  return ask<boolean>((resolve) => ({ kind: "txSwitch", tabId, resolve }));
}

/** Run all in a notebook: the cells still waiting were started for the database the tab is on. Says so when it refuses. */
function cellsRunning(t: TabState): boolean {
  if (!t.notebook || !notebookHooks.running?.(t.id)) return false;
  toast("warn", "Cells of this notebook are still running. Cancel them, or let them end, before you switch.");
  return true;
}

/**
 * Changing a tab's database is explicit and visible (§6). SQL Server: one USE roundtrip; PostgreSQL: new pooled connection.
 * A tab's switches run one at a time, in order: the
 * server applies them in the order sent, so the tab always ends on the last database chosen. A switch still waiting
 * behind another is skipped once a newer one was chosen, and "already there" is judged against the last choice, so
 * switching back to the original database before the first answer is not ignored.
 */
export async function changeDatabase(tabId: string, database: string) {
  const t = tab(tabId);
  if (!t) return;
  const queue = dbSwitches.get(tabId);
  if ((queue ? queue.wanted : t.database) === database) return;
  if (t.busy) {
    toast("warn", "Cancel the running query before switching database.");
    return;
  }
  if (cellsRunning(t)) return;
  // The switch would change the database of the session in place, under a run still being sent (and any Prod or
  // destructive confirmation it carries): no notFound would ever say it moved.
  if (runStarting(tabId)) {
    toast("info", STILL_STARTING_SWITCH);
    return;
  }
  if (t.txState !== "none") {
    toast("warn", `Commit or roll back the ${t.txState === "open" ? "open" : "possibly open"} transaction before switching database.`);
    return;
  }
  if (!t.sessionId && !queue) {
    useTabs.getState().update(tabId, { database });
    ensureTabSnapshot(tab(tabId));
    return;
  }
  const q = queue ?? { wanted: database, profileId: t.profileId, tail: Promise.resolve(), waiting: 0 };
  q.wanted = database;
  q.waiting++;
  dbSwitches.set(tabId, q);
  const mine = q.tail.then(() => switchDatabaseNow(tabId, database, q));
  q.tail = mine.catch(() => {});
  try {
    await mine;
  } finally {
    if (--q.waiting === 0 && dbSwitches.get(tabId) === q) dbSwitches.delete(tabId);
  }
}

/** Per tab: the database last chosen, and the switches still to send (one at a time). */
const dbSwitches = new Map<string, { wanted: string; profileId?: string; tail: Promise<void>; waiting: number; dropped?: boolean }>();

/** Change connection: the tab's queued switches are for a session that is gone. */
function dropDatabaseSwitches(tabId: string) {
  const q = dbSwitches.get(tabId);
  if (!q) return;
  q.dropped = true;
  dbSwitches.delete(tabId);
}

async function switchDatabaseNow(tabId: string, database: string, q: { wanted: string; profileId?: string; dropped?: boolean }) {
  // A newer choice came while this one waited (only the last one is sent), or the tab changed connection meanwhile.
  if (q.wanted !== database || q.dropped) return;
  const t = tab(tabId);
  // The tab closed, or moved to another server, while this waited: nothing to switch.
  if (!t || t.profileId !== q.profileId || t.database === database) return;
  const running = t.busy || runStarting(tabId);
  if (running || t.txState !== "none") {
    toast("warn", `Not switched to ${database}: ${running ? "a query started in the tab meanwhile" : "a transaction is open in the tab"}.`);
    return;
  }
  if (!t.sessionId) {
    useTabs.getState().update(tabId, { database });
    ensureTabSnapshot(tab(tabId));
    return;
  }
  const t0 = performance.now();
  const sessionId = t.sessionId;
  const sources = [busySource.tab(tabId), ...(t.profileId ? [busySource.database(t.profileId, database)] : [])];
  const switched = await trackBusy(changeDatabaseBusyKey(tabId, database, sessionId), `Switching to ${database}…`, async () => {
    try {
      const r = await rpc("session.changeDatabase", { sessionId, database });
      // The answer belongs to the session it was sent on: a tab that moved on meanwhile keeps its own database.
      if (tab(tabId)?.sessionId === sessionId) useTabs.getState().update(tabId, { database: r.database });
      if (benchMarks.on) benchMarks.dbSwitch.push(performance.now() - t0);
      return true;
    } catch (e) {
      toast("error", `Could not switch to ${database}: ${(e as Error).message}`);
      return false;
    }
  }, { short: "Switching…", source: sources });
  if (switched) ensureTabSnapshot(tab(tabId));
}

/** Timings for the bench harness; recorded only while it is installed (L3: never grows in normal use). */
export const benchMarks = { on: false, dbSwitch: [] as number[], firstBatch: [] as number[] };

// ---------------------------------------------------------------------------------------------------- execution

export type RunMode = "auto" | "all" | "statement";

export interface RunOptions {
  mode?: RunMode;
  sql?: string;
  lineOffset?: number;
  options?: Partial<ExecuteOptions>;
  bottomTab?: BottomTab;
}

async function collectParameters(sql: string, dialect: Dialect): Promise<QueryParameter[] | null | undefined> {
  const names = undeclaredParameters(sql, dialect);
  if (!names.length) return undefined;
  const values = await ask<{ name: string; value: string; isNull: boolean; type?: string }[] | null>((resolve) => ({ kind: "params", names, dialect, resolve }));
  if (!values) return null;
  return values.map((v) => ({ name: v.name, value: v.isNull ? null : v.value, isNull: v.isNull, type: v.type ?? null }));
}

async function guard(block: GuardBlock, engine: Engine | undefined): Promise<boolean> {
  // The first query on a database is asked about whatever it does; the others are about a change.
  const note = engine && block.reason !== "prodFirstRun" ? WRITE_NOTE[engine] : undefined;
  return ask<boolean>((resolve) => ({ kind: "guard", block, note, resolve }));
}

/** Which text a run or a plan would send: the selection, the statement at the cursor, the whole script, or a caller's. */
type RunText = "selection" | "statement" | "script" | "given";

/** Run's first shortcut now (saved bindings included); undefined when the user unbound it. */
function runKey(): string | undefined {
  const saved = useSettings.getState().keybindings["query.run"];
  const k = saved ? splitBinding(saved)[0] : RUN_KEYS[0];
  return k ? displayKeys(k) : undefined;
}

/**
 * S0 of the two-row top bar (ARCHITECTURE §7): a text that holds no code — after Ctrl+/ the selection stays, so
 * F5 used to send the commented lines — runs nothing, and a comments-only one says why. Never the whole script instead:
 * on Production that would run what the user did not choose. Read from the engine's lexer tokens (src/editor/runnable).
 * True when the text may be sent.
 */
function hasCodeToSend(sql: string, engine: Engine | null | undefined, what: RunText, verb: "run" | "plan" | "runStatement"): boolean {
  const kind = runnableKind(sql, dialectOf(engine));
  if (kind === "code") return true;
  // F5 never reached the selection bar (the app takes it first) and no run starts to hide it: hidden here, so the
  // toast's "Press Esc" clears the selection at once instead of only hiding the bar.
  if (what === "selection") hideSelectionBars();
  if (kind === "commentsOnly") {
    const key = runKey();
    toast("info", {
      selection: verb === "plan" ? "The selection is only comments. Press Esc to plan the whole script."
        : verb === "runStatement" ? "The selection is only comments. Press Esc to run the statement at the cursor instead."
        : `The selection is only comments. Press Esc, then ${key ?? "Run"} to run the script.`,
      statement: `The statement at the cursor is only comments. Put the cursor in a statement to ${verb === "plan" ? "plan" : "run"} it.`,
      script: `The script is only comments, so there is nothing to ${verb === "plan" ? "plan" : "run"}.`,
      given: `The text is only comments, so there is nothing to ${verb === "plan" ? "plan" : "run"}.`,
    }[what]);
  }
  return false;
}

/** Execute (F5 / Ctrl+Enter / Ctrl+Shift+Enter). Returns the execution id, or undefined if nothing ran. */
export async function runQuery(tabId: string, o: RunOptions = {}): Promise<string | undefined> {
  const t = tab(tabId);
  if (!t) return;
  // A notebook runs its cells (Phase C3): F5 / Ctrl+Enter and the top bar's Run act on the focused cell.
  if (t.notebook) {
    await notebookHooks.run?.(tabId);
    return;
  }
  const profile = profileOf(t);
  if (!profile) {
    useUi.getState().setPalette({ mode: "connections" });
    toast("info", "Pick a connection for this tab first.");
    return;
  }
  let sql = o.sql;
  let lineOffset = o.lineOffset ?? 1;
  let what: RunText = "given";
  if (sql == null) {
    const ex = executableText(tabId);
    sql = ex.sql;
    lineOffset = ex.lineOffset;
    what = ex.isSelection ? "selection" : "script";
    if (o.mode === "statement" && !ex.isSelection) {
      what = "statement";
      const model = getModel(tabId)!;
      const editor = editorForTab(tabId);
      const pos = editor?.getPosition();
      const offset = pos ? model.getOffsetAt(pos) : 0;
      const b = statementBoundsAt(model.getValue(), offset, dialectOf(profile.engine));
      sql = model.getValue().slice(b.start, b.end);
      lineOffset = model.getPositionAt(b.start).lineNumber;
    }
  }
  if (!hasCodeToSend(sql, profile.engine, what, o.mode === "statement" ? "runStatement" : "run")) return;
  if (t.busy) {
    toast("warn", "A query is already running in this tab.");
    return;
  }
  // A run that is still starting (its session opening, a prompt open): no second run beside it. Said, never silent:
  // the second press may have meant other text (another statement, a new selection).
  if (startingRuns.has(tabId)) {
    toast("info", "This tab's run is still starting. Run again once it has started or ended.");
    return;
  }
  startingRuns.add(tabId);
  try {
    autoTitle(tabId, profile.engine);
    // Re-running replaces the results: staged grid edits are applied or discarded first, never dropped silently.
    if (!(await resolvePendingEdits(tabId))) return;
    const model = getModel(tabId);
    const run = await executeOnTab(tabId, sql, lineOffset, o.options, () => model && monaco.editor.setModelMarkers(model, "execution", []));
    if (!run) return;
    // A run without a row limit is never cut, so there is nothing to fetch again. Where it went is the session's place
    // when it was sent, not the tab's now (a USE in the run may already have moved the tab).
    const { consistency, serialConsistency } = run.options;
    const source = (run.options.maxRows ?? 0) > 0 ? { sql, lineOffset, ...run.target, consistency, serialConsistency } : undefined;
    startExecutionView(tabId, run.sessionId, run.executionId, sql, lineOffset, o.bottomTab ?? (run.options.actualPlan ? "plan" : "results"), run.notes, source);
    return run.executionId;
  } finally {
    startingRuns.delete(tabId);
  }
}

/**
 * The row-limit notice's "Fetch all rows": runs the cut-off run's own text again, once, with no row limit (the next F5
 * reads with the limit again). Never the editor's text now, which may be another selection or an edited script, and at
 * the consistency levels that run asked for, not the ones the tab was set to since. The
 * one guarded path, as any run: Production and destructive confirmations are asked again. Only where that run started:
 * a tab now on another connection or database is told which to go back to and runs nothing. That includes a tab the
 * run's own USE moved: the statements before the USE would act on the new database.
 */
export async function fetchAllRows(tabId: string, executionId: string): Promise<string | undefined> {
  const t = tab(tabId);
  if (!t) return;
  const src = executionData.get(executionId)?.source;
  if (!src) {
    toast("info", "Querithm no longer keeps this run's text (its results were cleared, or the row limit did not cut it). Set the row limit to No limit and run the query again.");
    return;
  }
  if (t.profileId !== src.profileId) {
    toast("info", "This tab is now on another connection than the run that was cut off, so Fetch all rows did not run it. Run the query again from the editor.");
    return;
  }
  if (t.database !== src.database) {
    toast("info", `This tab is now on another database than the run that was cut off${src.database ? ` (${src.database})` : ""}, so Fetch all rows did not run it there. Switch back to run it again.`);
    return;
  }
  return runQuery(tabId, { sql: src.sql, lineOffset: src.lineOffset, options: { maxRows: 0, consistency: src.consistency, serialConsistency: src.serialConsistency } });
}

/** Tabs whose run is between F5 and the execution the sidecar accepted. */
const startingRuns = new Set<string>();
/** Runs between their call and the sidecar's answer, by tab: a notebook's cells go through executeOnTab, never runQuery. */
const sendingRuns = new Map<string, number>();
/** The tab has a run on its way to the sidecar: its session is not moved to another database or server under it. */
const runStarting = (tabId: string) => startingRuns.has(tabId) || sendingRuns.has(tabId);
/**
 * The tab's run is between F5 (or Run) and the execution the sidecar accepted, its confirmations included: Run's mark
 * is not shown over it then (src/app/TopBar.tsx; a dialog hands focus back to Run before the run is busy).
 */
export const isRunStarting = (tabId: string): boolean => runStarting(tabId);
/** A database or connection switch asked for while the tab's run is still being sent. */
const STILL_STARTING_SWITCH = "This tab's query is still starting. Switch once it has started and ended, or cancel it.";

/** An execution the sidecar accepted. */
export interface Executed {
  sessionId: string;
  executionId: string;
  options: ExecuteOptions;
  /** Lines the webview adds to the run's Messages (info): why MySQL did not prompt, a new in-memory database. */
  notes: string[];
  /** Where it was sent: the tab's connection and database when its session was settled, before any USE in it ran. */
  target: { profileId: string | undefined; database: string | undefined };
}

/**
 * RPC refusals of `query.execute` whose message is the reason the statement did not run (a file-policy refusal such as
 * ATTACH on SQLite or LOAD DATA LOCAL on MySQL; an in-memory database that is gone): shown in the tab's Messages as an
 * error, not only as a toast.
 */
export const VISIBLE_REFUSALS: readonly string[] = ["refused", "memoryLost"];

/** MySQL binds no parameters by name: a `@name` the script reads but never sets is a user variable, NULL until set. */
export function userVariableNote(name: string): string {
  return `MySQL: ${name} is a user variable here — set it with SET ${name} = … in the script.`;
}

/** The first run after a lost in-memory database says that its database is a new, empty one. */
export const NEW_MEMORY_DATABASE_NOTE = "A new, empty in-memory database: the previous one was lost, with its tables and data.";

/** The tab's profile keeps its database in memory: the database lives and dies with the tab's session. */
function inMemory(t: TabState | undefined): boolean {
  const p = profileOf(t);
  return !!p && locationOf(p) === "memory";
}

/**
 * Runs `sql` on the tab's session through the one guarded path (§6, §13 rule 7): the lazy session (reconnecting after
 * a sidecar restart once), the parameter prompt, and the Prod / destructive guards the sidecar answers with, asked and
 * re-sent. Query tabs and notebook cells both execute here. Undefined when nothing ran (declined, cancelled, or an
 * error the user was shown). `beforeSend` runs once the session and parameters are settled.
 */
export async function executeOnTab(
  tabId: string, sql: string, lineOffset: number, extra?: Partial<ExecuteOptions>, beforeSend?: () => void, onRefused?: (message: string) => void,
): Promise<Executed | undefined> {
  sendingRuns.set(tabId, (sendingRuns.get(tabId) ?? 0) + 1);
  try {
    return await sendRun(tabId, sql, lineOffset, extra, beforeSend, onRefused);
  } finally {
    const left = sendingRuns.get(tabId)! - 1;
    if (left) sendingRuns.set(tabId, left);
    else sendingRuns.delete(tabId);
  }
}

async function sendRun(
  tabId: string, sql: string, lineOffset: number, extra?: Partial<ExecuteOptions>, beforeSend?: () => void, onRefused?: (message: string) => void,
): Promise<Executed | undefined> {
  const t = tab(tabId);
  const profile = profileOf(t);
  if (!t || !profile) return;
  const wasLost = !!t.memoryLost && !t.sessionId;
  let sessionId: string;
  try {
    sessionId = await ensureSession(tabId);
  } catch (e) {
    if (e instanceof ReconnectDeclined) return;
    useTabs.getState().update(tabId, { sessionError: (e as Error).message });
    toast("error", (e as Error).message);
    return;
  }
  // Where this run goes: the session's server and database as it opened (a lost session is reopened only there).
  const target = { profileId: tab(tabId)?.profileId, database: tab(tabId)?.database };
  const engine = engineTraits(profile.engine);
  const parameters = extra?.parameters ?? (await collectParameters(sql, engine.dialect));
  if (parameters === null) return;
  const notes = unsetUserVariables(sql, engine.dialect).map(userVariableNote);
  // MySQL has no parameter prompt: say why, where the user looks for one, and keep it in the run's Messages.
  if (notes.length) toast("info", notes.join(" "));
  if (wasLost) notes.push(NEW_MEMORY_DATABASE_NOTE);
  const s = useSettings.getState();
  const options: ExecuteOptions = {
    // App-wide (the top bar's row-limit button); "Fetch all rows" lifts it for one run through `extra`.
    maxRows: s.maxRows,
    statisticsIo: engine.statisticsIo && s.statisticsIo,
    statisticsTime: engine.statisticsTime && s.statisticsTime,
    actualPlan: actualPlanWithRun(profile.engine) && t.actualPlan,
    serverOutput: tabServerOutput(t, profile.engine),
    // Read now, not when the run began: the level may have been set while the session opened or a value was asked for.
    ...tabRunOptions(tab(tabId), profile.engine),
    confirmedDestructive: false,
    confirmedProd: false,
    noHistory: false,
    parameters: parameters ?? null,
    lineOffset,
    ...extra,
  };
  beforeSend?.();

  let result;
  for (let round = 0; round < 3; round++) {
    try {
      result = await rpc("query.execute", { sessionId, sql, options });
    } catch (e) {
      if (e instanceof RpcError && e.appCode === "notFound") {
        // The tab moved to another server or database while this run was sent (its session closed with the move): the
        // text, and any Prod or destructive confirmation it carries, was for the old target. Nothing runs on the new one,
        // and the new target's state (an in-memory database already open there) is left alone.
        const now = tab(tabId);
        if (!now || now.profileId !== target.profileId || now.database !== target.database) {
          // Its profile deleted meanwhile (the tab fell back to "Not connected"): say that, not that it moved.
          const removed = !!target.profileId && !useProfiles.getState().byId(target.profileId);
          if (now && removed) toast("info", "The tab's connection was removed while the query was sent: it was not run.");
          else if (now) toast("info", "The tab moved to another connection or database while the query was sent: it was not run there. Run it again to run it on the new one.");
          return;
        }
        // An in-memory database went with its session: never run the text on a new, empty one as if it were the old one.
        // Only the session that failed is marked lost: one a newer run (another notebook cell) opened meanwhile is
        // the tab's new database, neither cleared nor left open without the tab.
        if (inMemory(now)) {
          if (!now.sessionId || now.sessionId === sessionId) markMemoryLost(tabId, MEMORY_GONE);
          onRefused?.(MEMORY_GONE);
          return;
        }
        // The session vanished (sidecar restart): reopen once. Clear only the session that failed: when another run
        // on this tab (a notebook cell) already reopened it, use that one rather than open a third and leak the second.
        if (tab(tabId)?.sessionId === sessionId) useTabs.getState().update(tabId, { sessionId: undefined });
        try {
          sessionId = await ensureSession(tabId);
        } catch (reopen) {
          // Declined, or the tab closed or moved meanwhile: nothing runs, and only a real failure is said.
          if (reopen instanceof ReconnectDeclined) return;
          useTabs.getState().update(tabId, { sessionError: (reopen as Error).message });
          toast("error", (reopen as Error).message);
          return;
        }
        continue;
      }
      const message = (e as Error).message;
      if (e instanceof RpcError && e.appCode && VISIBLE_REFUSALS.includes(e.appCode)) {
        if (e.appCode === "memoryLost") useTabs.getState().update(tabId, { memoryLost: true });
        if (onRefused) onRefused(message);
        else showTabMessages(tabId, sql, lineOffset, [{ severity: "error", message }]);
      }
      toast("error", message);
      return;
    }
    if (!result.blocked) break;
    if (!(await guard(result.blocked, profile.engine))) return;
    if (result.blocked.reason === "prodFirstRun") options.confirmedProd = true;
    else options.confirmedDestructive = true;
    result = undefined;
  }
  const executionId = result?.executionId;
  if (!executionId) return;
  return { sessionId, executionId, options, notes, target };
}

/**
 * What a run sends as ExecuteOptions.serverOutput: the tab's DBMS_OUTPUT toggle (unset is on) on an engine with server
 * output; null elsewhere (the sidecar keeps the session's, and no other engine has one).
 */
export function tabServerOutput(t: Pick<TabState, "serverOutput"> | undefined, engine: Engine | null | undefined): boolean | null {
  return engineTraits(engine).serverOutput ? (t?.serverOutput ?? true) : null;
}

let localViews = 0;
const LOCAL_VIEW = "local-";
const isLocalView = (executionId: string) => executionId.startsWith(LOCAL_VIEW);

/**
 * Shows lines the webview writes itself (a refused statement, a lost in-memory database) in the tab's Messages pane as a
 * finished run of its own, so the reason stays next to the editor rather than only in a toast that fades.
 */
export function showTabMessages(tabId: string, sql: string, lineOffset: number, lines: { severity: Severity; message: string }[]) {
  const t = tab(tabId);
  if (!t) return;
  const id = `${LOCAL_VIEW}${Date.now().toString(36)}-${++localViews}`;
  const ts = Date.now();
  useExecutions.getState().put({
    id, tabId, sessionId: t.sessionId ?? "", state: "failed", startedAt: ts, elapsedMs: 0, resultSetCount: 0, truncated: false, statistics: [], plans: [], sql, lineOffset, notRun: true,
    messages: lines.map((l) => ({ executionId: id, severity: l.severity, message: l.message, batchIndex: 0, ts })),
  });
  // No stream will ever come: its data has ended (the result budget waits on data that has not, P3).
  const data = new ExecutionData(id);
  data.finishStream();
  executionData.set(id, data);
  useTabs.getState().update(tabId, { ...keepRun(tabId, id, t), activeExecutionId: id, resultIndex: 0, bottomTab: "messages", bottomOpen: true });
}

/**
 * A tab keeps its last KEEP_EXECUTIONS runs: adding `executionId` disposes the ones that fall out (sidecar execution,
 * shell queue, poll loop, rows), and a comparison with one of them ends and says so rather than vanish. Returns the
 * tab's new run list (and the ended comparison) to apply with the caller's own changes.
 */
function keepRun(tabId: string, executionId: string, t: TabState): Pick<Partial<TabState>, "executions" | "compare" | "pins"> {
  const keep = [...t.executions, executionId];
  const dropped = keep.slice(0, Math.max(0, keep.length - KEEP_EXECUTIONS));
  for (const old of dropped) disposeExecution(old);
  const cur = tab(tabId) ?? t;
  const lostCompare = !!cur.compare && dropped.includes(cur.compare.executionId);
  if (lostCompare) toast("info", `The compared run was discarded: a tab keeps its last ${KEEP_EXECUTIONS} runs.`);
  const executions = keep.slice(-KEEP_EXECUTIONS);
  const pins = keptPins(cur.pins, executions);
  if (pins !== cur.pins) toast("info", `A pinned result set was unpinned: its run was discarded (a tab keeps its last ${KEEP_EXECUTIONS} runs).`);
  return { executions, ...(lostCompare ? { compare: undefined } : {}), ...(pins !== cur.pins ? { pins } : {}) };
}

/** A streaming run checks the result budget again each time it has added this many Arrow bytes. */
const BUDGET_CHECK_BYTES = 32 * 1024 * 1024;
/** A stream with no rows counts as still streaming (holding back the shown runs) only past this many bytes. */
const STREAM_HOLDS_BYTES = 4 * 1024 * 1024;

/** What a notebook cell whose result the budget released says. */
export const RESULT_RELEASED_NOTE = "Result cleared to save memory. Run the cell again to see all of it.";

/**
 * The result memory budget (H1, H2): when the Arrow bytes of every open result pass `budget`, the oldest runs nobody is
 * looking at are released through `disposeExecution` (which closes them on the sidecar), and the user is told once.
 * Older runs go first; only when that is not enough does the run a hidden tab shows (its latest, or the one picked)
 * go too, keeping its view marked `released` (P3). Never released: anything of the active or a visible tab, a run still
 * going, a pinned or compared run, a run with unsaved grid edits. A notebook's cells count too; a released cell keeps
 * a text preview of its first rows. Returns how many were released.
 */
export function enforceResultBudget(budget = RESULT_BUDGET_BYTES): number {
  let total = 0;
  for (const d of executionData.values()) total += d.bytes;
  if (total <= budget) return 0;
  const s = useTabs.getState();
  const views = useExecutions.getState().views;
  const older: HeldRun[] = [];
  const shown: HeldRun[] = [];
  const owner = new Map<string, TabState>();
  // Shown runs go least recently used tab first (a tab left a moment ago outlives one nobody opened for hours).
  const used = (id: string) => { const i = s.mru.indexOf(id); return i < 0 ? s.mru.length : i; };
  for (const t of Object.values(s.tabs)) {
    const ids = t.notebook ? (notebookHooks.heldRuns?.(t.id) ?? []) : t.executions;
    const hidden = t.id !== s.activeId && !workspaceHooks.isTabVisible?.(t.id);
    const keep = new Set([t.compare?.executionId, ...(t.pins ?? []).map((p) => p.executionId)]);
    // A query tab's latest and shown runs go only after every older run (performance stress 2026-11-30 P3: 30 tabs of one
    // result each held 740–970 MB, six 1M-row tabs 2.25 GB, and the budget could release none of it).
    const latest = new Set(t.notebook ? [t.activeExecutionId] : [ids.at(-1), t.activeExecutionId]);
    for (const id of ids) {
      const v = views[id];
      const d = executionData.get(id);
      if (!v || !d) continue;
      owner.set(id, t);
      // A run whose grid holds unsaved edits is never released: that would drop the user's changes without a word.
      const free = hidden && d.streamEnded && ended(v.state) && !keep.has(id) && !pendingIn([id]).length;
      if (!latest.has(id)) older.push({ executionId: id, startedAt: v.startedAt, bytes: d.bytes, releasable: free });
      // A tab that pins sets or compares runs lays them out around its shown run: that run stays with them. A run that
      // ended while its tab was hidden stays until the user has seen it (round-2 audit 2026-11-30).
      else shown.push({ executionId: id, startedAt: -used(t.id), bytes: d.bytes, releasable: free && !!v.seen && !t.pins?.length && !t.compare });
    }
  }
  const release = runsToRelease(older, total, budget);
  const left = total - older.filter((r) => release.includes(r.executionId)).reduce((n, r) => n + r.bytes, 0);
  // Shown runs go only when that brings the total under the budget: when what must stay (the active tab's own result,
  // a running one) is over it by itself, clearing every background tab would free little and lose them all. Never while
  // a result still streams: its size so far says nothing of its end (a "No limit" run checked every 32 MB would clear
  // the background tabs one by one on its way past the budget), nor before its final frames are in (query.done can come
  // first; the linger timer ends it). Data must end for this to: a run the webview wrote itself has no stream and once
  // kept it true for good, so nothing went (bench #13budget, 2026-12-01); data no run owns any more does not count.
  // Nor does a stream holding no rows and at most a few MB (its schema): a long WAITFOR in one tab held every hidden
  // tab's result until it ended (CI #13budget, 2026-12-08). Once its rows come, the 32 MB checks see it streaming.
  const freeShown = shown.reduce((n, r) => n + (r.releasable ? r.bytes : 0), 0);
  const streaming = [...executionData.entries()].some(([id, d]) => !d.streamEnded && !!views[id] && (d.totalRows > 0 || d.bytes > STREAM_HOLDS_BYTES));
  const releaseShown = !streaming && left - freeShown <= budget ? runsToRelease(shown, left, budget) : [];
  if (!release.length && !releaseShown.length) return 0;
  const shownIds = new Set(releaseShown);
  const byTab = new Map<TabState, string[]>();
  for (const id of [...release, ...releaseShown]) byTab.set(owner.get(id)!, [...(byTab.get(owner.get(id)!) ?? []), id]);
  for (const [t, ids] of byTab) {
    if (t.notebook) {
      notebookHooks.release?.(t.id, ids, RESULT_RELEASED_NOTE);
      continue;
    }
    // The run a hidden tab shows keeps its view (messages, statistics, summary): only its rows go, and the tab says so.
    for (const id of ids) if (shownIds.has(id)) releaseResult(id);
    else disposeExecution(id);
    const gone = ids.filter((id) => !shownIds.has(id));
    const cur = tab(t.id);
    if (cur && gone.length) useTabs.getState().update(t.id, { executions: cur.executions.filter((x) => !gone.includes(x)) });
  }
  const n = release.length + releaseShown.length;
  toast("info", `To save memory, ${n === 1 ? "1 result" : `${n} results`} in other tabs ${n === 1 ? "was" : "were"} cleared (open results passed ${budgetText(budget)}). Run ${n === 1 ? "it" : "them"} again to see ${n === 1 ? "it" : "them"}.`);
  return n;
}

/**
 * P3: the runs a tab shows count as seen once it is the active tab (the result budget releases only seen runs).
 * Installed with the app (App.tsx); returns the unsubscribe.
 */
export function installResultSeen(): () => void {
  return useTabs.subscribe((s, prev) => {
    if (!s.activeId || s.activeId === prev.activeId) return;
    const t = s.tabs[s.activeId];
    if (!t) return;
    const views = useExecutions.getState().views;
    for (const id of new Set([t.activeExecutionId, t.executions.at(-1)]))
      if (id && views[id] && ended(views[id].state) && !views[id].seen) useExecutions.getState().patch(id, { seen: true });
  });
}

/**
 * P3: lets go of a run's rows (in the webview and the sidecar) but keeps its view, marked `released`: the tab shows its
 * messages and summary, and where the grid was, that the rows were cleared to save memory.
 */
function releaseResult(executionId: string) {
  unwatchCancel(executionId);
  dropStagings(executionId);
  stopStream(executionId);
  if (!isLocalView(executionId)) void rpc("query.close", { executionId }).catch(() => {});
  executionData.delete(executionId);
  useExecutions.getState().patch(executionId, { released: true });
}

/** Why an in-memory tab has no database any more: its session (and the database in it) is gone. */
export const MEMORY_GONE = "This tab's in-memory database is gone (its session closed), with its tables and data. The next run starts a new, empty database.";
/** The same, after an engine restart. */
export const MEMORY_LOST_IN_RESTART = "The Querithm engine restarted, and this tab's in-memory database went with it: its tables and data are gone. The next run starts a new, empty database.";

/**
 * An in-memory tab lost its database (engine restart, session gone): its results and schema belong to a database that
 * no longer exists, so they go; the tab is marked until its next session opens, and the reason is shown and announced
 * once. Nothing reopens behind the user's back.
 */
export function markMemoryLost(tabId: string, message: string) {
  const t = tab(tabId);
  if (!t) return;
  if (t.notebook) notebookHooks.outputsLost?.(tabId, message);
  else {
    for (const ex of t.executions) disposeExecution(ex);
    useTabs.getState().update(tabId, { executions: [], activeExecutionId: undefined, resultIndex: undefined, pins: undefined, compare: undefined });
  }
  useTabs.getState().update(tabId, { memoryLost: true, sessionId: undefined, txState: "none", txStartedAt: undefined, spid: undefined, busy: false });
  if (!t.notebook) showTabMessages(tabId, "", 1, [{ severity: "warning", message }]);
  announce(`${tabTitleText(t.title)}: in-memory database lost`);
}

/**
 * Registers an execution the sidecar accepted and streams its frames into an ExecutionData (the grid's source).
 * `register` runs after the view exists and before notifications that arrived early are applied (they may end it).
 * The stream starts before those are applied (W3): an early query.done then finds it streaming and arms the linger
 * timer (STREAM_LINGER_MS), so a run whose end frame was lost never polls for good.
 */
export function trackExecution(tabId: string, sessionId: string, executionId: string, sql: string, lineOffset: number, register?: () => void, notes: string[] = []): ExecutionData {
  const data = new ExecutionData(executionId);
  executionData.set(executionId, data);
  const ts = Date.now();
  useExecutions.getState().put({
    id: executionId, tabId, sessionId, engine: knownEngine(useProfiles.getState().byId(tab(tabId)?.profileId)?.engine), state: "queued", startedAt: ts, resultSetCount: 0, truncated: false, statistics: [], plans: [], sql, lineOffset,
    messages: notes.map((message) => ({ executionId, severity: "info" as const, message, batchIndex: 0, ts })),
  });
  register?.();
  const t0 = performance.now();
  let first = true;
  let unchecked = 0; // bytes that arrived since the budget was last looked at
  const stream = streamExecution(executionId, {
    onSchema: (ri, schema) => data.get(ri).setSchema(schema),
    onBatch: (ri, batch) => {
      if (first) {
        first = false;
        if (benchMarks.on) benchMarks.firstBatch.push(performance.now() - t0);
      }
      const rs = data.get(ri);
      const before = rs.bytes;
      rs.append(batch);
      data.notify();
      unchecked += rs.bytes - before;
      if (unchecked >= BUDGET_CHECK_BYTES) {
        unchecked = 0;
        enforceResultBudget();
      }
    },
    onEndResultSet: (ri, truncated) => {
      data.get(ri).finish(truncated);
      data.notify();
    },
    onEnd: () => {
      data.finishStream();
      useExecutions.getState().patch(executionId, { resultSetCount: data.resultSets.length });
      enforceResultBudget();
    },
  });
  // The stream broke off before its end (frames the shell dropped, a frame that does not decode): what arrived stays,
  // marked interrupted, and the run's Messages say why. The run itself goes on in the sidecar and still reports its end.
  stream.done.catch((e) => {
    console.warn("result stream ended", e);
    if (executionData.get(executionId) !== data) return; // disposed meanwhile
    data.finishStream();
    const message = e instanceof ResultsDroppedError ? e.message : `The results could not be read: ${(e as Error)?.message ?? e}`;
    flushResultSets(executionId);
    useExecutions.getState().patch(executionId, (v) => ({
      resultSetCount: data.resultSets.length,
      messages: [...v.messages, { executionId, severity: "error" as const, message, batchIndex: 0, ts: Date.now() }],
    }));
  });
  flushEarlyEvents(executionId);
  return data;
}

/**
 * How long a run that reported its end may go without a frame before its stream is stopped. Every frame is written
 * before query.done is sent, but thousands of small ones can still be on their way then (of 10,000 result sets 1,001 had
 * not arrived 30 s later, on a busy machine), so only silence counts: a stream that brought no frame between two looks,
 * this long apart, lost its end frame (a data plane that reconnected, §5) and is stopped instead of polling for good. Sets
 * that never came are said. In a run that failed or was cancelled a set can rightly have no rows and no end, so there
 * only the ones of which nothing came count.
 */
export const STREAM_LINGER_MS = 30_000;

function lingerStream(executionId: string) {
  if (!isStreaming(executionId)) return;
  const seen = executionData.get(executionId)?.getVersion();
  setTimeout(() => {
    if (!isStreaming(executionId)) return;
    const data = executionData.get(executionId);
    if (data && data.getVersion() !== seen) return lingerStream(executionId); // still arriving
    stopStream(executionId);
    if (data) {
      const view = useExecutions.getState().views[executionId];
      const begun = data.resultSets.length;
      data.finishStream(); // drops the sets that never got a row or an end
      const missing = (view?.resultSetCount ?? 0) - (view?.state === "done" ? data.resultSets.length : begun);
      // A warning: an error would turn a notebook cell that did its work to "Failed".
      const message = `${missing.toLocaleString("en-US")} ${missing === 1 ? "result set" : "result sets"} that this run began did not arrive.`;
      useExecutions.getState().patch(executionId, (v) => ({
        resultSetCount: data.resultSets.length,
        ...(missing > 0 && { messages: [...v.messages, { executionId, severity: "warning" as const, message, batchIndex: 0, ts: Date.now() }] }),
      }));
      const t = view && tab(view.tabId);
      // Messages alone would not be seen, and the tab may run something else by now.
      if (missing > 0 && t) toast("warn", `${tabTitleText(t.title)}, run of ${new Date(view.startedAt).toLocaleTimeString(undefined, { hour12: false })}: ${message}`);
    }
    enforceResultBudget();
  }, STREAM_LINGER_MS);
}

/**
 * How long after query.done a result set may still say "checking" (edit verdict being decided again on freshly read
 * metadata). The sidecar always answers with query.resultEdit, within 30 s of the run's end; one lost on the way (the
 * engine restarted) must not leave the grid "checking" for good, so past this the first verdict stands as read-only.
 */
export const RECHECK_LINGER_MS = 45_000;

function lingerRecheck(executionId: string) {
  const pending = (id: string) => Object.values(useExecutions.getState().views[id]?.edits ?? {}).some((e) => e.rechecking);
  if (!pending(executionId)) return;
  setTimeout(() => {
    if (!pending(executionId)) return;
    useExecutions.getState().patch(executionId, (v) => ({
      edits: Object.fromEntries(Object.entries(v.edits ?? {}).map(([i, e]) => [i, e.rechecking ? { ...e, rechecking: false } : e])),
    }));
  }, RECHECK_LINGER_MS);
}

function startExecutionView(tabId: string, sessionId: string, executionId: string, sql: string, lineOffset: number, bottomTab: BottomTab, notes: string[] = [], source?: RunSource) {
  const t = tab(tabId)!;
  trackExecution(tabId, sessionId, executionId, sql, lineOffset, () => {
    // Before the notifications that arrived early: a query.done among them names the database of a run sent with none.
    const data = executionData.get(executionId);
    if (data && source) data.source = source;
    useTabs.getState().update(tabId, {
      ...keepRun(tabId, executionId, t), activeExecutionId: executionId, bottomOpen: true, busy: true, resultIndex: 0, ledgerError: undefined,
      bottomTab: bottomTab === "results" && t.bottomTab === "messages" ? "results" : bottomTab, errorLines: [],
    });
  }, notes);
}

/**
 * How long after Cancel a run may still be going before the user is offered Restart engine. The sidecar closes a stuck
 * run's connection after 5 s and reports it after 10 s (§7 step 4); this catches what even that cannot reach.
 */
export const CANCEL_STUCK_MS = 15_000;

const ended = (state: string | undefined) => !state || ["done", "failed", "cancelled"].includes(state);
/** The pending "has not stopped" check per execution: cleared when the run ends or its view goes. */
const cancelWatch = new Map<string, ReturnType<typeof setTimeout>>();
function unwatchCancel(executionId: string) {
  clearTimeout(cancelWatch.get(executionId));
  cancelWatch.delete(executionId);
}

export async function cancelQuery(tabId: string) {
  const t = tab(tabId);
  // A notebook's Cancel stops the running cell and the cells queued after it (Phase C3).
  if (t?.notebook) notebookHooks.cancel?.(tabId);
  const id = t?.activeExecutionId;
  if (!id) return;
  const view = useExecutions.getState().views[id];
  if (!view || ended(view.state)) return;
  unwatchCancel(id);
  cancelWatch.set(id, setTimeout(() => {
    cancelWatch.delete(id);
    if (ended(useExecutions.getState().views[id]?.state)) return;
    const title = tabTitleText(tab(tabId)?.title ?? "A tab");
    // 8a review: the run may still end by itself (its cleanup and the drivers' cancel give up within a minute; Messages
    // says which), so the banner offers the restart rather than telling the user it is the only way out.
    useUi.getState().setBanner({
      kind: "warn",
      text: `${title}: the query has not stopped ${CANCEL_STUCK_MS / 1000} s after Cancel. It may still end by itself within a minute (Messages says what it is waiting for); Restart engine frees the tab now (every tab reconnects; open transactions are rolled back).`,
      action: { label: "Restart engine", run: () => void shell.restart() },
    });
  }, CANCEL_STUCK_MS));
  await rpc("query.cancel", { executionId: id }).catch((e) => toast("error", (e as Error).message));
}

// Notifications can arrive before query.execute's reply has been processed: buffer per execution id.
const early = new Map<string, Array<() => void>>();

function whenView(executionId: string, apply: () => void) {
  if (useExecutions.getState().views[executionId]) apply();
  else {
    const list = early.get(executionId) ?? [];
    if (list.length < 5000) list.push(apply);
    early.set(executionId, list);
    if (early.size > 50) early.delete(early.keys().next().value!);
  }
}

function flushEarlyEvents(executionId: string) {
  const list = early.get(executionId);
  early.delete(executionId);
  list?.forEach((f) => f());
}

const errorsOf = (v: { messages: ServerMessage[] } | undefined) => v?.messages.filter((m) => m.severity === "error") ?? [];

/**
 * M13: messages a run keeps. The sidecar forwards at most 20,000 server messages per run, then one "N more … were not
 * shown" line; the rest of the room is for Cassandra's trace (at most 1,000 events and a line for each of 20 requests)
 * and Querithm's own few lines (a cancel that did not stop, a lost connection).
 */
export const MESSAGE_LIMIT = 21_200;

// Message arrays this module made: a batch is pushed onto them in place, so appending costs O(batch), not a copy of the
// whole log per message (O(n²) over a PRINT flood). An array made elsewhere (a view's first lines, a spread) is copied
// once and owned from then on; the view object is new on every append that shows (appendMessages), so every subscriber
// still re-renders. The value is how many errors the array holds.
const ownedMessages = new WeakMap<ServerMessage[], number>();
const errorsIn = (messages: readonly ServerMessage[]) => messages.reduce((n, m) => (m.severity === "error" ? n + 1 : n), 0);

/**
 * Appends one batch of a run's messages (query.messages, or a lone query.message): false when nothing was kept, "waits"
 * when what waits for the run shows it. While result sets of the run wait, the messages show with them: a statement
 * that sends both would else draw the panel for each. The first errors never wait; past SHOWN_ONE_BY_ONE they do too.
 */
function appendMessages(executionId: string, batch: readonly ServerMessage[]): boolean | "waits" {
  const errors = errorsIn(batch);
  const late = errors > 0 && (ownedMessages.get(useExecutions.getState().views[executionId]?.messages ?? []) ?? 0) >= SHOWN_ONE_BY_ONE;
  if (errors && !late) flushResultSets(executionId);
  const v = useExecutions.getState().views[executionId];
  if (!v || batch.length === 0 || v.messages.length >= MESSAGE_LIMIT) return false;
  let list = v.messages;
  if (late) waitingFor(executionId).errors = true;
  const wait = ownedMessages.has(list) && waitingSets.has(executionId);
  if (!ownedMessages.has(list)) {
    list = list.slice();
    ownedMessages.set(list, errorsIn(list));
  }
  const room = MESSAGE_LIMIT - list.length;
  for (let i = 0; i < batch.length && i < room; i++) list.push(batch[i]);
  if (errors) ownedMessages.set(list, ownedMessages.get(list)! + errorsIn(batch.slice(0, room)));
  if (wait) return "waits";
  useExecutions.getState().patch(executionId, { messages: list });
  return true;
}

/**
 * A batch of a run's messages. An error never takes the view away (§12 bottom panel): earlier result sets stay shown, and
 * the error reaches the user through the ledger's red chip, the notice line, the Messages badge, the editor marker and
 * the run announcement. The editor markers are set once per batch that holds an error, not once per error.
 */
function receiveMessages(executionId: string, batch: readonly ServerMessage[]) {
  if (appendMessages(executionId, batch) !== true || !batch.some((m) => m.severity === "error")) return;
  const v = useExecutions.getState().views[executionId];
  if (v) markErrors(v.tabId, v.messages);
}

/**
 * A run's first result sets, errors and actual plans reach its view one by one; past this many of a kind they are
 * applied together, at most every CHROME_UPDATE_MS and always before one that is shown at once or the end of the run. Each view change draws the panel again and
 * copies the run's per-set records, so 10,000 sets applied one by one held the window for minutes (performance stress
 * 2026-12-25).
 */
export const SHOWN_ONE_BY_ONE = 100;
/** `after`: the messages that had arrived when the set began. */
type SetBegan = { resultIndex: number; after: number; edit?: ResultEditInfo | null };
/**
 * What waits for a run: the sets that began, final verdicts (query.resultEdit), which come after their set, and actual
 * plans. Its messages are in the run's own list already; `errors`: some of them are errors, whose markers wait too.
 */
type Waiting = { sets: SetBegan[]; verdicts: Map<number, ResultEditInfo>; plans?: ActualPlan[]; errors?: boolean };
type ActualPlan = ReturnType<typeof useExecutions.getState>["views"][string]["plans"][number];
const waitingSets = new Map<string, Waiting & { timer: ReturnType<typeof setTimeout> }>();

function waitingFor(executionId: string): Waiting {
  let waiting = waitingSets.get(executionId);
  if (!waiting) waitingSets.set(executionId, (waiting = { sets: [], verdicts: new Map(), timer: setTimeout(() => flushResultSets(executionId), CHROME_UPDATE_MS) }));
  return waiting;
}

function receiveResultSet(executionId: string, resultIndex: number, edit: ResultEditInfo | null | undefined) {
  const view = useExecutions.getState().views[executionId];
  const set = { resultIndex, edit, after: view?.messages.length ?? 0 };
  if (resultIndex < SHOWN_ONE_BY_ONE && !waitingSets.has(executionId)) applyResultSets(executionId, { sets: [set], verdicts: new Map() });
  else {
    waitingFor(executionId).sets.push(set);
    // Its rows may be drawn before it is applied, and errors that come after it are in the run's list at once: in place, as they are.
    if (view) (view.setAfter ??= {})[resultIndex] = set.after;
  }
}

/**
 * The final verdict of a result set whose first one was `rechecking`. The sidecar sends one per set, right after each
 * other: every set of a run on a database whose metadata was not read yet. Those of a long ledger are applied together.
 */
function receiveResultEdit(executionId: string, resultIndex: number, edit: ResultEditInfo) {
  const few = (useExecutions.getState().views[executionId]?.resultSetCount ?? 0) <= SHOWN_ONE_BY_ONE;
  if (few && !waitingSets.has(executionId)) applyResultSets(executionId, { sets: [], verdicts: new Map([[resultIndex, edit]]) });
  else waitingFor(executionId).verdicts.set(resultIndex, edit);
}

/** An actual plan of a statement (query.plan): each one copies the list and draws the panel. */
function receivePlan(executionId: string, plan: ActualPlan) {
  if ((useExecutions.getState().views[executionId]?.plans.length ?? 0) >= SHOWN_ONE_BY_ONE) {
    (waitingFor(executionId).plans ??= []).push(plan);
    return;
  }
  flushResultSets(executionId);
  useExecutions.getState().patch(executionId, (v) => ({ plans: [...v.plans, plan] }));
}

/** Applies what still waits for a run. Call it before the run's view takes what replaces or ends them. */
function flushResultSets(executionId: string) {
  const waiting = waitingSets.get(executionId);
  if (!waiting) return;
  dropResultSets(executionId);
  applyResultSets(executionId, waiting);
  const v = waiting.errors ? useExecutions.getState().views[executionId] : undefined;
  if (v) markErrors(v.tabId, v.messages);
}

function dropResultSets(executionId: string) {
  clearTimeout(waitingSets.get(executionId)?.timer);
  waitingSets.delete(executionId);
}

function applyResultSets(executionId: string, { sets, verdicts, plans }: Waiting) {
  useExecutions.getState().patch(executionId, (v) => {
    const setAfter = { ...v.setAfter };
    let count = v.resultSetCount;
    let edits = v.edits;
    for (const { resultIndex, edit, after } of sets) {
      setAfter[resultIndex] = Math.min(after, v.messages.length); // fewer when the user cleared the log meanwhile
      count = Math.max(count, resultIndex + 1);
      // Always (re)written: a set that arrives without edit info must never inherit an earlier set's at its index.
      if (!edit && !edits?.[resultIndex]) continue;
      if (edits === v.edits) edits = { ...v.edits };
      if (edit) edits![resultIndex] = edit;
      else delete edits![resultIndex];
    }
    if (verdicts.size) edits = { ...edits, ...Object.fromEntries(verdicts) };
    // A verdict alone may come after the end of the run: it is no new result set.
    return { ...(sets.length ? { state: "streaming", resultSetCount: count, setAfter } : {}), ...(edits !== v.edits ? { edits } : {}), ...(plans ? { plans: [...v.plans, ...plans] } : {}) };
  });
}

/** Where an error's marker starts on its line: the server's column (Oracle names one), never past the line's end. */
export function errorStartColumn(model: { getLineMaxColumn(line: number): number }, m: Pick<ServerMessage, "editorLine" | "editorColumn">): number {
  const max = model.getLineMaxColumn(m.editorLine!);
  const c = m.editorColumn ?? 0;
  return c > 0 && c < max ? c : 1;
}

function markErrors(tabId: string, messages: ServerMessage[]) {
  const model = getModel(tabId);
  if (!model) return;
  const markers = messages
    .filter((m) => m.severity === "error" && m.editorLine && m.editorLine <= model.getLineCount())
    .map((m) => ({
      // From the server's column when it named one (Oracle), else the whole line.
      startLineNumber: m.editorLine!, endLineNumber: m.editorLine!, startColumn: errorStartColumn(model, m), endColumn: model.getLineMaxColumn(m.editorLine!),
      message: m.message, severity: monaco.MarkerSeverity.Error, source: "server",
    }));
  monaco.editor.setModelMarkers(model, "execution", markers);
  useTabs.getState().update(tabId, { errorLines: markers.map((m) => m.startLineNumber) });
}

export function installExecutionListeners() {
  const ex = useExecutions.getState;
  const offs = [
    onNotify("query.queued", (e) => whenView(e.executionId, () => ex().patch(e.executionId, { state: "queued", queued: true }))),
    onNotify("query.started", (e) => whenView(e.executionId, () => ex().patch(e.executionId, { state: "running", queued: false }))),
    // M13: the sidecar sends a run's messages coalesced; the single-message form stays readable during the transition.
    onNotify("query.messages", (e) => whenView(e.executionId, () => receiveMessages(e.executionId, e.messages))),
    onNotify("query.message", (m) => whenView(m.executionId, () => receiveMessages(m.executionId, [m]))),
    onNotify("query.resultSet", (e) => whenView(e.executionId, () => receiveResultSet(e.executionId, e.resultIndex, e.edit))),
    // The final verdict of a result set whose first one was `rechecking`: the sidecar read the metadata again after the
    // run (a table created or altered since the cache was read) and decided once more. It may arrive after query.done.
    onNotify("query.resultEdit", (e) => whenView(e.executionId, () => receiveResultEdit(e.executionId, e.resultIndex, e.edit))),
    onNotify("query.plan", (e) =>
      whenView(e.executionId, () => receivePlan(e.executionId, { batchIndex: e.batchIndex, plan: e.plan, raw: e.raw })),
    ),
    // A grid Apply or an import, whose messages no window shows: what became of the tab's transaction or connection.
    onNotify("query.done", (e) => {
      if (!e.notices?.length) return;
      const t = useTabs.getState().bySession(e.sessionId);
      toast("warn", `${t && t.id !== useTabs.getState().activeId ? `${escapeForDisplay(tabTitleText(t.title))}: ` : ""}${e.notices.join(" ")}`);
    }),
    onNotify("query.done", (e) =>
      whenView(e.executionId, () => {
        unwatchCancel(e.executionId);
        flushResultSets(e.executionId);
        lingerStream(e.executionId);
        lingerRecheck(e.executionId);
        const v = ex().views[e.executionId];
        const hasError = e.state === "failed" || !!e.error || (v?.messages.some((m) => m.severity === "error") ?? false);
        const data = executionData.get(e.executionId);
        const effectiveResultSets = data?.streamEnded ? data.resultSets.length : e.resultSetCount;
        // A run sent with no database picked (the session took the server's default) learns its name here, so "Fetch all
        // rows" can match the tab, which takes the same name below. The one it began in, which its own USE may have left; none
        // stays none (MySQL).
        if (data?.source && data.source.database === undefined && e.startDatabase) data.source.database = e.startDatabase;
        ex().patch(e.executionId, {
          state: e.state, elapsedMs: e.elapsedMs, serverElapsedMs: e.serverElapsedMs, serverCpuMs: e.serverCpuMs, affectedRows: e.affectedRows,
          truncated: e.truncated, error: e.error, statistics: e.statistics ?? [], statisticsOmitted: e.statisticsOmitted,
          statisticsTotals: e.statisticsTotals, resultSetCount: effectiveResultSets,
        });
        if (!v) return;
        const t = tab(v.tabId);
        // P3: a run that ends in front of the user has been seen; one that ends in a hidden tab waits until it is shown.
        if (t && (useTabs.getState().activeId === t.id || workspaceHooks.isTabVisible?.(t.id))) ex().patch(e.executionId, { seen: true });
        const patch: Partial<TabState> = { busy: false };
        if (e.database && t && e.database !== t.database) patch.database = e.database;
        // The view stays where the user left it: a run without result sets shows its summary (errors, row counts,
        // PRINT output) in Results instead of switching to Messages.
        useTabs.getState().update(v.tabId, patch);
        announceQueryDone(v.tabId, e.state, e.elapsedMs, { resultSets: effectiveResultSets, errors: hasError ? errorsOf(ex().views[e.executionId]) : [] });
        if (patch.database && t?.profileId) ensureTabSnapshot(tab(v.tabId));
        markErrors(v.tabId, v.messages);
        if (data?.streamEnded) enforceResultBudget();
      }),
    ),
    onNotify("session.stateChanged", (s) => {
      const t = useTabs.getState().bySession(s.sessionId);
      if (!t) return;
      useTabs.getState().update(t.id, {
        txState: s.txState, txStartedAt: s.txStartedAt ?? undefined, spid: s.spid ?? undefined, busy: s.busy,
        ...(s.database && s.database !== t.database ? { database: s.database } : {}),
      });
    }),
    onNotify("auth.prompt", (e) => useUi.getState().openDialog({ kind: "authPrompt", message: e.message, url: e.verificationUrl, code: e.userCode })),
  ];
  return () => offs.forEach((o) => o());
}

// ---------------------------------------------------------------------------------------------------- transactions

/** The engine went away during COMMIT: its answer never came, so the outcome is unknown (never "try again"). */
export const COMMIT_ENGINE_STOPPED =
  "The Querithm engine stopped during COMMIT, so whether the transaction committed is unknown: the server may have rolled it back. Check the data before running the work again.";

/** Begins, commits or rolls back the tab's transaction; a failure is toasted and returned (its message). */
export function txAction(tabId: string, op: "begin" | "commit" | "rollback"): Promise<string | undefined> {
  // A server without transactions (ClickHouse): the palette's command refuses in the greyed Tx button's words. Only begin:
  // Commit and Roll back must always reach the server.
  const refusal = op === "begin" ? txRefusal(useConnections.getState().servers, tab(tabId)?.profileId) : undefined;
  if (refusal) {
    toast("info", refusal);
    return Promise.resolve(refusal);
  }
  // One transaction action per tab at a time: a second Commit joins the first instead of sending another; another
  // action (Commit from the palette while Rollback is pending) is refused with the reason, never silently dropped.
  const pending = txPending.get(tabId)?.op;
  if (pending && pending !== op) {
    const message = `Wait: ${TX_BUSY[pending].replace(/…$/, "").toLowerCase()} has not finished yet. Try again when it has.`;
    toast("warn", message);
    return Promise.resolve(message);
  }
  const fresh = !isBusy(txBusyKey(tabId));
  const p = trackBusy(txBusyKey(tabId), TX_BUSY[op], () => txActionNow(tabId, op), { source: busySource.tab(tabId) });
  if (fresh) {
    // Cleared after the busy entry is gone (that `finally` was registered first), so another action can never join
    // this one's promise: in between it is refused, the safe side. Each run has its own token.
    const mine = { op };
    txPending.set(tabId, mine);
    const clear = () => {
      if (txPending.get(tabId) === mine) txPending.delete(tabId);
    };
    p.then(clear, clear);
  }
  return p;
}

/** The transaction action each tab is waiting on (one token per run). */
const txPending = new Map<string, { op: "begin" | "commit" | "rollback" }>();

async function txActionNow(tabId: string, op: "begin" | "commit" | "rollback"): Promise<string | undefined> {
  let sent = false;
  try {
    const sid = await ensureSession(tabId);
    sent = true;
    const st = await rpc(op === "begin" ? "tx.begin" : op === "commit" ? "tx.commit" : "tx.rollback", { sessionId: sid });
    useTabs.getState().update(tabId, { txState: st.txState, txStartedAt: st.txStartedAt ?? undefined, spid: st.spid ?? undefined });
    return undefined;
  } catch (e) {
    if (e instanceof ReconnectDeclined) return e.message;
    // The sidecar words a stopped or lost COMMIT itself (txOutcomeUnknown, txNone); only its own loss is said here.
    const engineStopped = sent && op === "commit" && e instanceof RpcError && e.appCode === "sidecarDown";
    const message = engineStopped ? COMMIT_ENGINE_STOPPED : (e as Error).message;
    toast("error", message);
    return message;
  }
}

// ---------------------------------------------------------------------------------------------------- objects

/** Opens an object's definition: editable (Modify, bound to the object) or read-only (go to definition). */
/**
 * D24: an untitled tab takes a verb-first name from its SQL at its first run ("UPDATE Invoice"), read from tokens.
 * Once only (the new name is no longer an untitled one), never over a name the user typed, and not when turned off.
 * The "numbered" tab layout keeps every untitled tab's number (Query1, Query2…), so it names nothing (§16 2026-11-19).
 */
function autoTitle(tabId: string, engine: Engine | undefined) {
  const t = tab(tabId);
  const s = useSettings.getState();
  if (!t || !s.autoTitle || s.tabLayout === "numbered" || !isUntitledTitle(t.title)) return;
  const name = statementTitle(getModel(tabId)?.getValue() ?? "", dialectOf(engine));
  if (name) useTabs.getState().update(tabId, { title: `${name}.sql` });
}

const same = (a: string | undefined, b: string | undefined) => (a ?? "").toLowerCase() === (b ?? "").toLowerCase();

/**
 * Go to definition (D25): the tab already showing that object (a read-only definition or one open for edit) is
 * activated; otherwise the strip's preview tab shows it (italic, "Preview"), replacing the previous preview, which is
 * announced; a strip without one gets one. A preview tab is kept by double-clicking it or pinning it.
 */
export async function openReadOnlyDefinition(profileId: string, database: string, obj: { schema: string; name: string }, sql: string): Promise<string | undefined> {
  const s = useTabs.getState();
  const shows = (t: TabState | undefined) =>
    !!t && t.profileId === profileId && same(t.database, database) &&
    ((!!t.definitionOf && same(t.definitionOf.schema, obj.schema) && same(t.definitionOf.name, obj.name)) ||
      (!!t.boundObject && same(t.boundObject.schema, obj.schema) && same(t.boundObject.name, obj.name)));
  const open = s.order.map((id) => s.tabs[id]).find(shows);
  if (open) {
    activateTab(open.id);
    return open.id;
  }
  const strip = workspaceHooks.stripOrder?.() ?? s.order;
  const preview = strip.map((id) => s.tabs[id]).find((t) => t?.preview);
  const title = `${obj.name}.sql`;
  if (preview && preview.profileId === profileId && same(preview.database, database) && !preview.sessionId && !preview.busy) {
    const was = preview.title;
    getModel(preview.id)?.setValue(sql);
    useTabs.getState().update(preview.id, { title, definitionOf: { schema: obj.schema, name: obj.name } });
    activateTab(preview.id);
    announce(`Preview ${tabTitleText(was)} replaced by ${obj.name}`);
    return preview.id;
  }
  if (preview && !(await closeTab(preview.id))) return undefined;
  if (preview) announce(`Preview ${tabTitleText(preview.title)} replaced by ${obj.name}`);
  return newQueryTab({ profileId, database, text: sql, title, readOnly: true, definitionOf: { schema: obj.schema, name: obj.name }, preview: true });
}

/** Keeps a preview tab: it becomes an ordinary read-only tab the next definition does not replace. */
export function keepPreview(tabId: string) {
  if (tab(tabId)?.preview) useTabs.getState().update(tabId, { preview: false });
}

/** "sales.Orders" for the busy labels: the default schema is left out, as in tab titles. */
function busyName(profileId: string, obj: Pick<ObjectRef, "schema" | "name">) {
  return objectLabel(obj.schema, obj.name, useProfiles.getState().byId(profileId)?.engine);
}

/** The busy key of an action on one object (Script as, Modify): a second click joins the first instead of opening a second tab. */
function objectKey(action: string, profileId: string, database: string, obj: ObjectRef, ...more: (string | boolean)[]) {
  // The object id tells PostgreSQL overloads (f(int), f(text)) apart: each is its own action.
  return [action, profileId, database, obj.schema ?? "", obj.name, obj.kind, obj.objectId ?? "", ...more.map(String)].join("\u001f");
}

/** The row an object action shows on: its catalog id as well as its name. */
function objectSource(profileId: string, database: string, obj: ObjectRef) {
  return busySource.object(profileId, database, { ...obj, id: obj.objectId });
}

/** `outer`: the signal of an action this opening is a step of (Modify trigger): its Cancel stops this read too. */
export function openDefinition(profileId: string, database: string, obj: ObjectRef, editable: boolean, outer?: AbortSignal): Promise<void> {
  return trackBusy(
    objectKey("definition", profileId, database, obj, editable),
    `Opening ${busyName(profileId, obj)}…`,
    (signal) => openDefinitionNow(profileId, database, obj, editable, outer ? eitherSignal(signal, outer) : signal),
    { short: "Opening…", source: objectSource(profileId, database, obj), cancellable: true },
  );
}

/** Aborts when either signal does (AbortSignal.any is not in every webview this app runs in). */
function eitherSignal(a: AbortSignal, b: AbortSignal): AbortSignal {
  if (a.aborted) return a;
  if (b.aborted) return b;
  const both = new AbortController();
  const stop = () => {
    both.abort();
    a.removeEventListener("abort", stop);
    b.removeEventListener("abort", stop);
  };
  a.addEventListener("abort", stop, { once: true });
  b.addEventListener("abort", stop, { once: true });
  return both.signal;
}

async function openDefinitionNow(profileId: string, database: string, obj: ObjectRef, editable: boolean, signal?: AbortSignal) {
  try {
    const sessionId = await useConnections.getState().sessionFor(profileId);
    const def = await cancellableRpc("meta.definition", { sessionId, object: { ...obj, profileId, database } }, signal);
    if (!editable) {
      await openReadOnlyDefinition(profileId, database, obj, def.sql);
      return;
    }
    const title = `${obj.name}${obj.kind === "packageBody" ? " BODY" : ""}.sql`;
    const id = newQueryTab({
      profileId, database, text: def.sql, title, readOnly: !editable,
      boundObject: editable
        ? { profileId, database, objectId: obj.objectId ?? null, schema: obj.schema, name: obj.name, kind: obj.kind, definitionHash: def.definitionHash }
        : undefined,
    });
    // The editor's quick-diff bars count changes from the definition as opened (§10 "Compare").
    if (editable) setBaseline(id, def.sql);
  } catch (e) {
    if (!isCancelled(e)) toast("error", (e as Error).message);
  }
}

/** Script tabs are titled by what the script does, so a DROP tab never looks like a CREATE one (§10). */
const SCRIPT_VERB: Partial<Record<ScriptKind, string>> = { create: "CREATE", alter: "ALTER", dropCreate: "DROP and CREATE", drop: "DROP", execute: "EXEC", enable: "ENABLE", disable: "DISABLE" };

/**
 * "DROP Orders.sql", "CREATE sales.Orders.sql": the default schema (dbo, public) is left out of the title. An Oracle package
 * body says so ("CREATE APP.PKG BODY.sql"), since it shares its specification's name.
 */
export function scriptTitle(obj: Pick<ObjectRef, "schema" | "name"> & { kind?: ObjectRef["kind"] }, kind: ScriptKind, engine?: Engine): string {
  const verb = SCRIPT_VERB[kind];
  const body = obj.kind === "packageBody" ? " BODY" : "";
  return verb ? `${verb} ${objectLabel(obj.schema, obj.name, engine)}${body}.sql` : `${obj.name}${body}.sql`;
}

/** `withBody`: an Oracle package specification's script also carries its body (D4 S08); ignored for every other kind. */
export function scriptObject(profileId: string, database: string, obj: ObjectRef, kind: ScriptKind, run = false, withBody = false): Promise<void> {
  const verb = kind === "selectTop" ? "SELECT" : SCRIPT_VERB[kind] ?? kind;
  return trackBusy(
    objectKey("script", profileId, database, obj, kind, run, withBody),
    run ? `Opening ${busyName(profileId, obj)}…` : `Scripting ${verb} ${busyName(profileId, obj)}…`,
    (signal) => scriptObjectNow(profileId, database, obj, kind, run, withBody, signal),
    { short: run ? "Opening…" : "Scripting…", source: objectSource(profileId, database, obj), cancellable: true },
  );
}

async function scriptObjectNow(profileId: string, database: string, obj: ObjectRef, kind: ScriptKind, run: boolean, withBody: boolean, signal?: AbortSignal) {
  try {
    const sessionId = await useConnections.getState().sessionFor(profileId);
    const r = await cancellableRpc("meta.script", { sessionId, object: { ...obj, profileId, database }, kind, withBody }, signal);
    const id = newQueryTab({ profileId, database, text: r.sql, title: scriptTitle(obj, kind, useProfiles.getState().byId(profileId)?.engine) });
    if (run) setTimeout(() => void runQuery(id), 50);
  } catch (e) {
    if (!isCancelled(e)) toast("error", (e as Error).message);
  }
}

/**
 * Apply procedure (Ctrl+Shift+S, §10): compare the server definition hash with the one the tab was opened
 * from; on conflict show the diff and require an explicit Overwrite; then run as one execution.
 */
export async function applyProcedure(tabId: string) {
  const t = tab(tabId);
  const b = t?.boundObject;
  if (!t || !b) {
    toast("info", "This tab is not bound to a database object. Open one with Explorer → Modify.");
    return;
  }
  // A second Apply while the first is still checking, asking or starting: never a second ALTER, and said, so an edit
  // made meanwhile is not taken for applied.
  if (applying.has(tabId)) {
    toast("info", "Apply is still running for this tab. Apply again once it has finished, to apply later edits.");
    return;
  }
  applying.add(tabId);
  try {
    await applyBound(tabId, b);
  } finally {
    applying.delete(tabId);
  }
}

const applying = new Set<string>();

type Bound = NonNullable<TabState["boundObject"]>;

/** The objects of the schema snapshot with a bound object's schema, name and kind (several: overloads, triggers); undefined while none is loaded. */
function sameNamed(tabId: string, b: Bound) {
  const entry = tabSnapshot({ profileId: b.profileId, database: b.database, sessionId: tab(tabId)?.sessionId });
  const objects = entry?.snapshot?.objects;
  // A database without objects is loaded too: only "nothing read yet" is undefined (stale can be that, after DDL during
  // the first read; fresh cannot, though a refresh that found no change leaves no refreshedAt).
  if (!objects?.length) return entry?.snapshot && (entry.status === "fresh" || entry.snapshot.refreshedAt != null) ? [] : undefined;
  return objects.filter((o) => o.schema === b.schema && o.name === b.name && o.kind === b.kind);
}

/**
 * The PostgreSQL family lets two objects of a schema share a name: a routine's overloads, and triggers (unique per table
 * only). Such an object is told apart by its id (the server's OID), never by its name.
 */
function sharesName(b: Bound): boolean {
  return (b.kind === "func" || b.kind === "proc" || b.kind === "tvf" || b.kind === "trigger") && grammarDialect(dialectOf(useProfiles.getState().byId(b.profileId)?.engine)) === "pg";
}

/** A bound object's definition by id (undefined: by schema and name); rejects with the reason where the server has none. */
const definitionOf = (sessionId: string, b: Bound, objectId: number | null | undefined) =>
  rpc("meta.definition", { sessionId, object: { schema: b.schema, name: b.name, kind: b.kind, objectId, database: b.database, profileId: b.profileId } });

/** definitionOf, with undefined where the server has none. */
async function readBound(sessionId: string, b: Bound, objectId: number | null | undefined) {
  try {
    return await definitionOf(sessionId, b, objectId);
  } catch (e) {
    if (e instanceof RpcError && e.appCode === "noDefinition") return undefined;
    throw e;
  }
}

/** How long an applied object's new id is waited for in the refreshed schema snapshot. */
const NEW_ID_WAIT_MS = 30_000;

/**
 * The apply itself made the object anew (DROP and CREATE in the script), so its id is gone, and its name cannot say which
 * one it is (sharesName): once the refreshed snapshot shows exactly one object of that name that was not there before, the
 * tab is bound to it. Without this the next Apply would compare with the old hash and report a change nobody made.
 * `before`: the ids of that name before the run, undefined when no snapshot was loaded; `wasThere`: the bound id still
 * found its object then. Where neither can tell a new object from another of that name, the tab stays as it is.
 */
function bindNewId(tabId: string, sessionId: string, b: Bound, before: ReadonlySet<number> | undefined, wasThere: boolean) {
  let known = before;
  const stop = () => { clearTimeout(timer); off(); };
  const timer = setTimeout(() => off(), NEW_ID_WAIT_MS);
  const look = () => {
    if (!tab(tabId)?.boundObject) return stop();
    const same = sameNamed(tabId, b);
    if (!same) return;
    if (!known) {
      // The first snapshot to arrive. With the old id in it, it was read before the run: what it holds is not new. Without
      // it, it was read after the run only if the object was still there when the run was checked.
      if (same.some((o) => o.id === b.objectId)) return void (known = new Set(same.map((o) => o.id)));
      if (!wasThere) return stop();
      known = new Set();
    }
    const fresh = same.filter((o) => !known!.has(o.id) && o.id !== b.objectId);
    if (!fresh.length) return;
    stop();
    if (fresh.length !== 1) return;
    void readBound(sessionId, b, fresh[0].id).then((def) => {
      // A later Apply may have bound the tab meanwhile.
      const now = tab(tabId)?.boundObject;
      if (def && now && now.objectId === b.objectId && now.definitionHash === b.definitionHash)
        useTabs.getState().update(tabId, { boundObject: { ...now, objectId: fresh[0].id, definitionHash: def.definitionHash } });
    }, () => {});
  };
  const off = useSnapshots.subscribe(look);
  look(); // the refresh can be in already
}

async function applyBound(tabId: string, bound: Bound) {
  let b = bound;
  const shared = sharesName(b);
  let sessionId: string;
  let current: { sql: string; definitionHash: string } | undefined;
  let wasThere = false;
  // The server's only object of a shared name, when the bound id finds nothing: the tab's object made again by someone, or
  // another one (an overload, another table's trigger) that was always there. Shown to compare with, never taken as the
  // tab's own until the apply has changed it.
  let candidate: { id: number; definitionHash: string } | undefined;
  try {
    [sessionId, current] = await trackBusy(applyBusyKey(tabId), `Checking ${busyName(b.profileId, b)} on the server…`, async () => {
      const sid = await useConnections.getState().sessionFor(b.profileId);
      const def = shared && b.objectId == null ? undefined : await readBound(sid, b, b.objectId);
      wasThere = !!def;
      if (def || (b.objectId == null && !shared)) return [sid, def] as const;
      // The id finds nothing: it is from before an upgrade (SQLite and DuckDB ids are hashes of the name, and the hash
      // changed), or the object was dropped and created again. Look it up by the id the schema snapshot has for it now,
      // then by schema and name. The tab keeps the snapshot's id, or none: the stale one finds nothing again. (The answer's
      // own objectId only echoes the request.)
      const same = sameNamed(tabId, b) ?? [];
      const now = same[0]?.id;
      if (shared) {
        const only = same.length === 1 && now !== b.objectId ? await readBound(sid, b, now) : undefined;
        if (only) candidate = { id: now, definitionHash: only.definitionHash };
        return [sid, only] as const;
      }
      for (const objectId of [...(now != null && now !== b.objectId ? [now] : []), undefined]) {
        const found = await readBound(sid, b, objectId);
        if (!found) continue;
        b = { ...b, objectId };
        const t = tab(tabId);
        if (t?.boundObject) useTabs.getState().update(tabId, { boundObject: { ...t.boundObject, objectId } });
        return [sid, found] as const;
      }
      return [sid, undefined] as const;
    }, { short: "Checking…", source: busySource.tab(tabId) });
  } catch (e) {
    toast("error", (e as Error).message);
    return;
  }
  // The tab was closed while the server was read.
  if (!getModel(tabId)) return;
  // Nothing to compare with, and other objects may have the name: never applied as if nothing had changed.
  if (!current && shared) {
    const ok = await ask<boolean>((resolve) => ({
      kind: "confirm", title: `${b.schema}.${b.name} was not found on the server`, ok: "Apply anyway", danger: true,
      body: `The object this tab was opened from is gone: it was dropped, or dropped and created again. Other objects can have its name, so Querithm cannot tell whether it was changed. Applying runs your text as it is: it creates the object, or replaces the one ${b.kind === "trigger" ? "of that name on the same table" : "with the same parameters"}.`,
      resolve,
    }));
    if (!ok || !getModel(tabId)) return;
  }
  const local = getModel(tabId)!.getValue();
  if (current && current.definitionHash !== b.definitionHash) {
    const ok = await ask<boolean>((resolve) => ({
      kind: "diff",
      ...(candidate
        ? {
            title: `${b.schema}.${b.name} as you opened it is gone. The server has one object of that name, which may be another ${b.kind === "trigger" ? "table's trigger" : "overload"}`,
            leftTitle: "SERVER: MAY BE ANOTHER OBJECT", okLabel: "Apply Anyway",
          }
        : { title: `Server definition changed: ${b.schema}.${b.name} was modified on the server since you opened this tab`, leftTitle: "SERVER DEFINITION", okLabel: "Overwrite Server Version" }),
      left: current!.sql, right: local, rightTitle: "YOUR LOCAL EDITS",
      language: getModel(tabId)!.getLanguageId(), resolve,
      leftSource: `${useProfiles.getState().byId(b.profileId)?.name ?? b.profileId} / ${b.database}`, rightUnsaved: unsavedFile(tab(tabId)),
      prod: useProfiles.getState().byId(b.profileId)?.environment === "prod",
    }));
    if (!ok) return;
  }
  const loaded = sameNamed(tabId, b);
  const before = loaded && new Set([...loaded.map((o) => o.id), ...(candidate ? [candidate.id] : [])]);
  const execId = await runQuery(tabId, { sql: local, lineOffset: 1, bottomTab: "messages" });
  if (!execId) return;
  const applied = async (state: string) => {
    if (state !== "done") return;
    try {
      // By its id first: CREATE OR REPLACE and ALTER keep it, and an overload's name would find another one. By name only
      // where the name is its own and the id is gone (DROP and CREATE).
      let objectId = b.objectId ?? undefined;
      let after = shared && objectId == null ? undefined : await readBound(sessionId, b, objectId);
      if (!after && !shared && objectId != null) {
        objectId = undefined;
        after = await readBound(sessionId, b, undefined);
      }
      if (!after && candidate) {
        // The apply changed the candidate: it is the tab's object. Left as it was, the apply made another one.
        const now = await readBound(sessionId, b, candidate.id);
        if (now && now.definitionHash !== candidate.definitionHash) {
          objectId = candidate.id;
          after = now;
        }
      }
      if (after) useTabs.getState().update(tabId, { boundObject: { ...b, definitionHash: after.definitionHash, objectId: after.objectId ?? objectId } });
      else if (shared) bindNewId(tabId, sessionId, b, before, wasThere);
      else return; // renamed or dropped
      // What was applied is the new baseline: the editor's bars start again from it (§10 "Compare"). A tab closed while
      // the server was read has none (setBaseline ignores a tab with no model).
      setBaseline(tabId, local);
      // A session-owned engine's tab refreshes its own view (temporary objects, an in-memory database).
      const own = tabScope(tab(tabId));
      const ownSession = own?.profileId === b.profileId && own.database === b.database ? own.sessionId : undefined;
      void rpc("meta.refresh", { profileId: b.profileId, database: b.database, full: false, ...sessionParam(ownSession) });
      toast("success", `${b.schema}.${b.name} applied.`);
    } catch {
      /* the session is gone: the next Apply checks again */
    }
  };
  // A fast apply (a view on a session that is already open, e.g. SQLite) can end before runQuery returns: its done event
  // was applied to the execution's view through the early buffer, so read the outcome there first.
  const ended = useExecutions.getState().views[execId]?.state;
  if (ended === "done" || ended === "failed" || ended === "cancelled") return void applied(ended);
  // L3: the listener goes on every path: the done event, the run's view ending another way (an engine restart marks it
  // failed), or the view going away with its tab — never left waiting for an event that cannot come.
  let seen = !!useExecutions.getState().views[execId];
  let stopped = false;
  const stop = () => { stopped = true; offDone(); offView(); };
  const offDone = onNotify("query.done", (e) => {
    if (e.executionId !== execId || stopped) return;
    stop();
    void applied(e.state);
  });
  const offView = useExecutions.subscribe((s) => {
    if (stopped) return;
    const v = s.views[execId];
    if (!v) { if (seen) stop(); return; }
    seen = true;
    if (v.state === "done" || v.state === "failed" || v.state === "cancelled") { stop(); void applied(v.state); }
  });
}

/** `line`: open on the change at this line of the tab (a quick-diff bar clicked in the editor) instead of the first. */
export async function compareWithServer(tabId: string, opts: { line?: number } = {}) {
  const t = tab(tabId);
  const b = t?.boundObject;
  // Already reading for this tab: that read opens the one diff (a second would open a second dialog and toast twice).
  if (!t || !b || isBusy(compareBusyKey(tabId))) return;
  let current: { sql: string } | undefined;
  try {
    current = await trackBusy(compareBusyKey(tabId), `Reading ${busyName(b.profileId, b)} from the server…`, async () => {
      const sessionId = await useConnections.getState().sessionFor(b.profileId);
      const def = b.objectId == null ? undefined : await readBound(sessionId, b, b.objectId);
      // By name only where no other object can have it: an overload's name would show another one.
      return def || sharesName(b) ? def : definitionOf(sessionId, b, undefined);
    }, { short: "Reading…", source: busySource.tab(tabId) });
  } catch (e) {
    toast("error", (e as Error).message);
    return;
  }
  if (!tab(tabId) || !getModel(tabId)) return;
  if (!current) {
    toast("warn", `${b.schema}.${b.name} was not found on the server: it was dropped, or dropped and created again. Other objects can have its name, so there is nothing certain to compare with.`);
    return;
  }
  const server = current.sql;
  // An Apply that ended (or a re-bind) during the read: the text read may be before or after it, so neither a verdict
  // nor a dialog would be certain. Only the definition counts: an Apply still checking may look its object up again
  // by name and keep the id it found, which changes nothing that was read.
  if (!sameDefinition(tab(tabId)?.boundObject, b)) {
    toast("info", `${b.database}.${b.schema}.${b.name} changed while it was read from the server. Compare again.`);
    return;
  }
  // Nothing to look at: said, with no empty dialog (§10 "Compare").
  // With the database, as the bound header names it: two tabs on one name in two databases give two toasts, not one.
  const name = `${b.database}.${b.schema}.${b.name}`;
  switch (textDifference(server, getModel(tabId)!.getValue())) {
    case "same":
      toast("success", `${name} in this tab matches the server.`);
      return;
    case "whitespace":
      // From a quick-diff bar (it counts whitespace): the compare at that line, whitespace shown, not a toast.
      if (opts.line != null) return void (await openCompare(tabId, b, server, true, opts.line));
      // Keyed by the tab: two tabs on one object get a toast each, each Show opening its own tab's compare.
      toast("info", `${name}: only whitespace differs from the server.`, { label: "Show", key: `compare:${tabId}`, run: () => void openCompare(tabId, b, server, true) });
      return;
    case "different":
      // From a quick-diff bar: whitespace shown, as the bars count it, so a re-indented line clicked is there to see.
      await openCompare(tabId, b, server, opts.line != null, opts.line);
  }
}

/**
 * How two texts differ, as the diff dialog with Ignore whitespace on shows them: Monaco splits lines at \r\n, \r and
 * \n (so line endings alone show nothing) and, ignoring whitespace, compares each line trimmed (JS trim, as its
 * DefaultLinesDiffComputer does). Same line count and every trimmed line equal: only whitespace differs. A leading byte
 * order mark is dropped first, as Monaco's text buffer drops it.
 */
export function textDifference(a: string, b: string): "same" | "whitespace" | "different" {
  a = withoutBom(a);
  b = withoutBom(b);
  if (a === b) return "same";
  const la = splitLines(a), lb = splitLines(b);
  if (la.length !== lb.length) return "different";
  if (la.every((l, i) => l === lb[i])) return "same";
  // Monaco diffs an empty side as one whole change, whitespace ignored or not (its fast path).
  if (a === "" || b === "") return "different";
  return la.every((l, i) => l.trim() === lb[i].trim()) ? "whitespace" : "different";
}

/**
 * The diff's "unsaved" mark: the tab's file has changes not saved to it. Only a tab with a file is ever dirty
 * (persistence.ts); a Modify tab without one has nothing to save, and how it differs from the server is the diff itself.
 */
const unsavedFile = (t: TabState | undefined) => !!t?.filePath && t.dirty;

const withoutBom = (text: string) => (text.charCodeAt(0) === 0xfeff ? text.slice(1) : text);

/** Lines of a text at \r\n, \r or \n (a model's line breaks; not SQL parsing). */
function splitLines(text: string): string[] {
  const out: string[] = [];
  let start = 0;
  for (let i = 0; i < text.length; i++) {
    const c = text.charCodeAt(i);
    if (c !== 10 && c !== 13) continue;
    out.push(text.slice(start, i));
    if (c === 13 && text.charCodeAt(i + 1) === 10) i++;
    start = i + 1;
  }
  out.push(text.slice(start));
  return out;
}

/** The compare dialog of a bound tab: the server's text on the left, the tab's as it is now on the right. */
async function openCompare(tabId: string, read: NonNullable<TabState["boundObject"]>, server: string, showWhitespace: boolean, revealLine?: number) {
  const t = tab(tabId), model = getModel(tabId);
  if (!t || !model) return; // closed since (the whitespace toast's Show comes later)
  // Applied or bound to something else since: the text read is not the server's now.
  if (!sameDefinition(t.boundObject, read)) {
    toast("info", `${read.database}.${read.schema}.${read.name} changed since it was read from the server. Compare again.`);
    return;
  }
  // The binding as it is now (its id may be newer than the one read with): the dialog goes read-only once that changes.
  const b = t.boundObject!;
  const profile = useProfiles.getState().byId(b.profileId);
  await ask<boolean>((resolve) => ({
    kind: "diff", title: `Compare ${b.schema}.${b.name} with the server`, left: server, right: model.getValue(),
    leftTitle: "SERVER", rightTitle: "THIS TAB", language: model.getLanguageId(), resolve,
    leftSource: `${profile?.name ?? b.profileId} / ${b.database}`, rightUnsaved: unsavedFile(t), prod: profile?.environment === "prod", showWhitespace,
    // Slice 3: the right side is the tab itself; Apply… runs the tab's Apply, with all its checks (the sidecar's guards).
    rightTabId: tabId, bound: b, onApply: () => void applyProcedure(tabId), revealLine,
  }));
}

/**
 * Explain / actual plan (§11). The sidecar guards the text like a query (refusals, the Prod first run, destructive
 * statements: the guard dialog, then the request again with the confirmations) and plans it as an execution of the tab —
 * the plan arrives as query.plan, Cancel ends it, and a refusal (no actual plans here, an open DuckDB transaction) is
 * shown in Messages with its reason.
 */
export async function showPlan(tabId: string, mode: "estimated" | "actual") {
  const t = tab(tabId);
  const profile = profileOf(t);
  if (!t || !profile) return;
  // The palette, Ctrl+L and Run ▾ get here too: they refuse in the greyed Plan button's words, and nothing is sent.
  const why = planRefusal(useConnections.getState().servers, profile.engine, t, mode);
  if (why) {
    toast("info", why === estimatedPlanOnly(profile.engine) ? `${why}. Use Explain.` : why);
    return;
  }
  // Before the actual plan's confirmation: a comments-only selection is said at once, not after "Run the query?".
  const first = executableText(tabId);
  if (!hasCodeToSend(first.sql, profile.engine, first.isSelection ? "selection" : "script", "plan")) return;
  if (mode === "actual") {
    const traits = engineTraits(profile.engine);
    const how = traits.actualPlan;
    switch (how) {
      case "withRun":
        // SQL Server actual plans come from executing with SET STATISTICS XML ON (§11).
        await runQuery(tabId, { options: { actualPlan: true }, bottomTab: "plan" });
        return;
      case "explainAnalyze": {
        const ok = await ask<boolean>((resolve) => ({
          kind: "confirm", title: "Run the query for an actual plan?", danger: true, ok: traits.actualPlanRun ?? "Run EXPLAIN ANALYZE",
          body: traits.actualPlanConfirm ?? "EXPLAIN ANALYZE executes the statement.",
          resolve,
        }));
        if (!ok) return;
        break;
      }
      case "none":
        return; // refused above, with the reason
      default:
        return assertNever(how);
    }
  }
  // Read again: the selection may have changed while the confirmation was open.
  const { sql, lineOffset, isSelection } = executableText(tabId);
  if (!hasCodeToSend(sql, profile.engine, isSelection ? "selection" : "script", "plan")) return;
  if (tab(tabId)?.busy) {
    toast("warn", "A query is already running in this tab.");
    return;
  }
  // One start at a time per tab, shared with Run: a second Explain (or Run) while this one starts is said, never a
  // second plan request on the same session.
  if (startingRuns.has(tabId)) {
    toast("info", "This tab's run is still starting. Run again once it has started or ended.");
    return;
  }
  startingRuns.add(tabId);
  try {
    await planNow(tabId, sql, lineOffset, mode);
  } finally {
    startingRuns.delete(tabId);
  }
}

async function planNow(tabId: string, sql: string, lineOffset: number, mode: "estimated" | "actual") {
  let sessionId: string;
  try {
    sessionId = await ensureSession(tabId);
  } catch (e) {
    if (!(e instanceof ReconnectDeclined)) toast("error", (e as Error).message);
    return;
  }
  const params = { sessionId, sql, mode, confirmedRun: mode === "actual", confirmedProd: false, confirmedDestructive: false };
  let result;
  for (let round = 0; round < 3; round++) {
    try {
      result = await rpc("plan.get", params);
    } catch (e) {
      const message = (e as Error).message;
      // A refusal is the reason nothing ran: it stays next to the editor, not only in a toast that fades.
      if (e instanceof RpcError && e.appCode && PLAN_REFUSALS.includes(e.appCode)) showTabMessages(tabId, sql, lineOffset, [{ severity: "error", message }]);
      toast("error", message);
      return;
    }
    if (!result.blocked) break;
    if (!(await guard(result.blocked, profileOf(tab(tabId))?.engine))) return;
    if (result.blocked.reason === "prodFirstRun") params.confirmedProd = true;
    else params.confirmedDestructive = true;
    result = undefined;
  }
  if (!result?.executionId || !tab(tabId)) return;
  startExecutionView(tabId, sessionId, result.executionId, sql, lineOffset, "plan");
}

/** plan.get refusals whose message is why the plan did not run (shown in the tab's Messages as well as a toast). */
export const PLAN_REFUSALS: readonly string[] = ["refused", "unsupported", "memoryLost"];

/** Format document: the query tab's text, or the notebook's cell in front. */
export async function formatTab(tabId: string) {
  const editor = commandEditor(tabId);
  const refusal = sqlOnlyRefusal("Format", dialectOf(useProfiles.getState().byId(tab(tabId)?.profileId)?.engine));
  if (refusal) toast("info", refusal);
  else if (editor) await editor.getAction("editor.action.formatDocument")?.run();
  else if (tab(tabId)?.notebook) toast("info", "Click a SQL cell first");
}

export function toggleTrace(tabId: string): Promise<void> {
  const t = tab(tabId);
  if (!t) return Promise.resolve();
  return trackBusy(`trace\u001f${tabId}`, t.traceId ? "Stopping trace…" : "Starting trace…", () => toggleTraceNow(tabId), { source: busySource.tab(tabId) });
}

async function toggleTraceNow(tabId: string) {
  const t = tab(tabId);
  if (!t) return;
  try {
    if (t.traceId) {
      await rpc("trace.stop", { traceId: t.traceId });
      useTabs.getState().update(tabId, { traceId: undefined });
    } else {
      const sessionId = await ensureSession(tabId);
      const r = await rpc("trace.start", { sessionId, scope: "spid" });
      useTabs.getState().update(tabId, { traceId: r.traceId, bottomTab: "runtime", runtimeTool: "trace", bottomOpen: true });
    }
  } catch (e) {
    if (!(e instanceof ReconnectDeclined)) toast("error", (e as Error).message);
  }
}

export function setBottomTab(tabId: string, bottomTab: BottomTab) {
  useTabs.getState().update(tabId, { bottomTab, bottomOpen: true });
}

export function toggleBottom(tabId: string) {
  const t = tab(tabId);
  // Hiding a maximized panel restores the editor: a hidden panel never leaves the editor collapsed.
  if (t) useTabs.getState().update(tabId, t.bottomOpen ? { bottomOpen: false, bottomMax: false } : { bottomOpen: true });
}

/** Ctrl+Shift+R: the panel fills the tab (the editor keeps a one-line strip), or goes back to its size. */
export function toggleMaximize(tabId: string) {
  const t = tab(tabId);
  if (t) useTabs.getState().update(tabId, { bottomMax: !t.bottomMax, bottomOpen: true });
}

/** The run the panel shows (one of the 3 the tab keeps); an older run is read-only. */
export function showRun(tabId: string, executionId: string) {
  const t = tab(tabId);
  if (!t || !t.executions.includes(executionId) || t.activeExecutionId === executionId || heldByStaged(tabId, "show another run")) return;
  useTabs.getState().update(tabId, { activeExecutionId: executionId, resultIndex: 0, ledgerError: undefined, compare: undefined });
}

/** Steps to the previous (-1) or next (+1) kept run. */
export function stepRun(tabId: string, delta: -1 | 1) {
  const t = tab(tabId);
  if (!t?.activeExecutionId) return;
  const next = t.executions[t.executions.indexOf(t.activeExecutionId) + delta];
  if (next) showRun(tabId, next);
}

export function activateTab(id: string) {
  workspaceHooks.activate?.(id);
}

/** Said on a run that was going when the engine restarted: nothing reports its end any more. */
export const RUN_INTERRUPTED =
  "The Querithm engine restarted while this ran, so its outcome is unknown: a statement that was running may or may not have completed on the server. Check before running it again.";
/** The same, when the engine stopped and was not restarted ("failed"). */
export const RUN_STOPPED =
  "The Querithm engine stopped while this ran, so its outcome is unknown: a statement that was running may or may not have completed on the server. Check before running it again.";
/** An in-memory tab's database after the engine stopped and was not restarted. */
export const MEMORY_LOST_IN_STOP = "The Querithm engine stopped, and this tab's in-memory database went with it: its tables and data are gone. The next run starts a new, empty database.";

/**
 * After the engine went the old engine's runs report nothing more: their poll loops stop (the shell's buffers went with
 * the engine) and each run still going is marked failed with `reason`; the rows that arrived stay, marked interrupted.
 * Returns the tabs (and tool tabs) that had one.
 */
function interruptRuns(reason: string): string[] {
  // Tool tabs' streams (a data compare, an import preview) too: what they showed stays, marked interrupted.
  for (const id of stopAllStreams()) executionData.get(id)?.finishStream();
  const tabs = new Set<string>();
  const ts = Date.now();
  for (const v of Object.values(useExecutions.getState().views)) {
    if (ended(v.state)) continue;
    unwatchCancel(v.id);
    flushResultSets(v.id);
    const data = executionData.get(v.id);
    if (data && !data.streamEnded) data.finishStream();
    useExecutions.getState().patch(v.id, (cur) => ({
      state: "failed", queued: false, error: { message: reason },
      messages: [...cur.messages, { executionId: v.id, severity: "error" as const, message: reason, batchIndex: 0, ts }],
    }));
    tabs.add(v.tabId);
  }
  return [...tabs];
}

/**
 * What the engine took with it (a restart, or a stop it did not come back from): every session id is gone, and with it
 * open transactions, in-memory databases, traces, debuggers and the runs going. The tabs drop theirs; returns one line
 * per kind of loss for the banner (§4 step 3: tell the user lost transactions).
 */
function engineLost(restarted: boolean): string[] {
  const runTabs = interruptRuns(restarted ? RUN_INTERRUPTED : RUN_STOPPED);
  const interrupted = runTabs.map((id) => tab(id)?.title).filter((x): x is string => !!x);
  // Runs of tool tabs (a data compare registers its run's view under the tool's id) are said too, by the tool's title.
  const toolRuns = runTabs.flatMap((id) => (tab(id) ? [] : (useToolTabs.getState().tools[id]?.title ?? [])));
  const tabs = Object.values(useTabs.getState().tabs);
  const lostTx = tabs.filter((t) => t.txState === "open");
  const maybeTx = tabs.filter((t) => t.txState === "unknown");
  // L32: every session went with the engine, and with it what lived in it (temporary tables, SET options, variables).
  const hadSession = tabs.filter((t) => t.sessionId && !inMemory(t));
  const traced = tabs.filter((t) => t.traceId);
  const debugged = tabs.filter((t) => t.debugId);
  // Phase D0d: an in-memory database lived in its tab's session; a tab that had one lost it (a tab that never ran had none).
  const lostMemory = tabs.filter((t) => t.sessionId && inMemory(t));
  for (const t of tabs) useTabs.getState().update(t.id, { sessionId: undefined, txState: "none", txStartedAt: undefined, busy: false, traceId: undefined, debugId: undefined });
  for (const t of lostMemory) markMemoryLost(t.id, restarted ? MEMORY_LOST_IN_RESTART : MEMORY_LOST_IN_STOP);
  const lost: string[] = [];
  if (lostTx.length) lost.push(`Open transactions in ${lostTx.map((t) => t.title).join(", ")} were lost (rolled back by the server).`);
  if (maybeTx.length) lost.push(`Transactions that may have been open in ${maybeTx.map((t) => t.title).join(", ")} were lost too, if there were any (rolled back by the server).`);
  if (lostMemory.length) lost.push(`In-memory databases in ${lostMemory.map((t) => t.title).join(", ")} were lost; their next run starts an empty one.`);
  if (interrupted.length) lost.push(`The runs in progress in ${interrupted.join(", ")} were interrupted; whether a statement that was running completed is unknown.`);
  if (toolRuns.length) lost.push(`${toolRuns.join(", ")} stopped while running; run ${toolRuns.length === 1 ? "it" : "them"} again.`);
  if (traced.length) lost.push(`The traces in ${traced.map((t) => t.title).join(", ")} stopped.`);
  if (debugged.length) lost.push(`The debugging sessions in ${debugged.map((t) => t.title).join(", ")} ended.`);
  if (hadSession.length) lost.push(`${hadSession.length === 1 ? "The connected tab gets" : `The ${hadSession.length} connected tabs get`} a new session at the next run: temporary tables and session settings from before are gone.`);
  return lost;
}

/** After a sidecar restart every session id is gone; transactions are lost and the user is told (§4 step 3). */
export function onSidecarRestarted() {
  const lost = engineLost(true);
  // No refresh the old engine ran reports back: the schemas it was reading may be refreshed again (M21).
  useSnapshots.getState().engineRestarted();
  useConnections.getState().resetSessions();
  // A group change whose reply the restart swallowed may have committed: read profiles and groups again (a failure
  // keeps what is shown; the next change reads them anyway).
  void useProfiles.getState().load().catch(() => {});
  // Nothing above: no tab had a session, so the restart took nothing a tab had (servers in the Explorer reconnect now).
  useUi.getState().setBanner({
    kind: "warn",
    text: lost.length ? `The Querithm engine restarted. ${lost.join(" ")}` : "The Querithm engine restarted. No tab was connected or running a query, so no work was lost; servers reconnect now.",
  });
}

/**
 * W1: the engine stopped and is not coming back by itself ("failed": it stopped twice in a minute, or could not be
 * started again). Its sessions are gone just as after a restart: the tabs drop theirs, so closing a tab or quitting
 * no longer asks to end a transaction nothing can reach. Returns the lines the failure banner adds (engineStatus.ts);
 * the Explorer's servers reconnect once the engine is restarted (onSidecarRestarted).
 */
export function onSidecarFailed(): string[] {
  useSnapshots.getState().engineRestarted();
  return engineLost(false);
}
