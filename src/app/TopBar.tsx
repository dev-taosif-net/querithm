// Top bar (§12). Left, in the order of the two-row top bar plan's row 2 (slice S1): New ▾ · Format and Comment ▾ (icon
// only, never beside Run: a mis-click there would run the lines being switched off) · the launch strip (environment ·
// connection › database joined to Run ▾) and the row limit · Plan ▾ and the transaction, last so that opening one
// moves no button under the pointer; right: the database tools (ER diagram, Import, Compare ▾, Monitor, DbTools.tsx;
// plan S5), then, in the one-row layout only, search, history, settings, update (with the two-row layout they are in
// row 1, TitleBar.tsx; plan S3). Each state is loud in one place and
// that place is here: where a query will run, what Run will do (its scope count, actual plan, debugger), and how long a
// transaction has been open. The status bar keeps the quiet detail. Below 1440 px labels drop, never functions; state
// (environment, Run/Cancel, transaction) never collapses.
import { useEffect, useRef, useState, type MouseEvent, type ReactNode } from "react";
import { useActiveTab, type TabBinding, type TabState } from "../store/tabs";
import { useUi } from "../store/ui";
import { envColor, envLabel, useProfiles } from "../store/profiles";
import { useExecutions } from "../store/executions";
import { useConnections } from "../store/connections";
import { useDiag } from "../store/diag";
import { cancelQuery, isRunStarting, newQueryTab, showPlan, txAction } from "./actions";
import { guarded, HistoryButton, keyOf, NavButtons, runCommand, SearchButton, SettingsButton, tip, useRovingToolbar } from "./appControls";
import { Logo } from "./Logo";
import { UpdateButton } from "./UpdateButton";
import { EngineLogo } from "../connections/EngineLogo";
import { escapeForDisplay } from "../monitor/format";
import { fillForWhite, readableOnSurface, useThemeKey } from "./tabStyle";
import { Icon } from "./icons";
import { useLastBinding } from "./lastBinding";
import { DropMenu, type MenuEntry } from "./ToolbarMenu";
import { clearRunScope, showCommentScope, showRunScope, type ScopeMode } from "../editor/runScope";
import { selectionScopeOf, useSelectionScope } from "../editor/selectionScopeStore";
import { RowLimitChip } from "./RowLimitChip";
import { ConsistencyChip } from "./ConsistencyChip";
import { estimatedPlanOnly, PER_RUN_PLAN_ONLY, planRefusal, toggleActualPlan, txRefusal } from "./runRefusal";
import { DbTools } from "./DbTools";
import { useSettings } from "../store/settings";
import { actualPlanWithRun, assertNever, dialectOf, engineTraits, markEngine, sqlOnlyRefusal } from "../engines";
import type { Engine } from "../ipc/contract";
import { busySource, txBusyKey, TX_BUSY, useBusy, useBusyLabel, useSwitchingDatabase } from "./busy";
import { BusyIconSwap, useShowAfter } from "./LoadingStatus";

/** A transaction open this long is a lock risk: its group's border goes to full strength (never blinks). */
export const LONG_TX_MS = 5 * 60_000;
/** Clicks on Run / Cancel are ignored this long after the slot swapped, so a double-click cannot run then cancel. */
export const SWAP_GUARD_MS = 400;

function useRunning(tab: TabState | undefined) {
  const view = useExecutions((s) => (tab?.activeExecutionId ? s.views[tab.activeExecutionId] : undefined));
  return !!tab?.busy || (!!view && ["queued", "running", "streaming"].includes(view.state));
}

/** A face button and its ▾ menu, as two real buttons (each with its own name, focus ring and target). */
function SplitButton({ face, caretLabel, menuLabel, items, caretClass = "", disabled = false, why, className = "", onClose }: {
  face: ReactNode; caretLabel: string; menuLabel: string; items: () => MenuEntry[]; caretClass?: string;
  disabled?: boolean;
  /** Why the menu is off: the tooltip says it instead of the menu's name. */
  why?: string;
  className?: string; onClose?: () => void;
}) {
  const [open, setOpen] = useState(false);
  const caret = useRef<HTMLButtonElement>(null);
  const close = () => {
    setOpen(false);
    onClose?.();
  };
  const toggle = () => {
    if (open) close();
    else setOpen(true);
  };
  return (
    <div className={`flex items-stretch ${className}`}>
      {face}
      <button
        ref={caret}
        type="button"
        className={`q-tb !min-w-0 w-[18px] !px-0 rounded-l-none ${caretClass}`}
        title={why ?? caretLabel}
        aria-label={caretLabel}
        aria-haspopup="menu"
        aria-expanded={open}
        aria-disabled={disabled || undefined}
        onClick={guarded(disabled, toggle)}
        onKeyDown={(e) => {
          if (!disabled && e.key === "ArrowDown") {
            e.preventDefault();
            setOpen(true);
          }
        }}
      >
        <Icon name="chevron" size={12} strokeWidth={2.25} />
      </button>
      {open && <DropMenu anchor={caret} label={menuLabel} items={items()} onClose={close} />}
    </div>
  );
}

function NewButton() {
  return (
    // A bordered button (no plus icon): it reads as a button at rest, not only on hover. With no icon to fall back on,
    // the label shortens to "New" below 1440 px instead of disappearing.
    <SplitButton
      className="h-[28px] rounded-md border border-line-strong"
      caretClass="!h-auto border-l border-line-strong text-muted"
      caretLabel="More ways to open a query"
      menuLabel="Open a query"
      items={() => [
        { label: "New query", detail: "same connection", hint: keyOf("tab.new"), run: () => void newQueryTab() },
        { label: "New query on another connection…", run: () => { newQueryTab(); useUi.getState().setPalette({ mode: "connections" }); } },
        { label: "New notebook", detail: "SQL and notes in cells", run: () => runCommand("notebook.new") },
        "sep",
        { label: "Open SQL file…", hint: keyOf("file.open"), run: () => runCommand("file.open") },
        { label: "Open notebook…", run: () => runCommand("notebook.open") },
        { label: "Import Jupyter notebook…", run: () => runCommand("notebook.importIpynb") },
        { label: "Reopen closed tab", hint: keyOf("tab.reopenClosed"), run: () => runCommand("tab.reopenClosed") },
      ]}
      face={
        <button type="button" className="q-tb !h-auto rounded-r-none font-semibold" onClick={() => void newQueryTab()} title={tip("New query on the same connection", "tab.new")} aria-label="New query">
          <span className="hidden min-[1440px]:inline">New query</span>
          <span className="min-[1440px]:hidden">New</span>
        </button>
      }
    />
  );
}

/**
 * The connection the strip shows: the active query tab's; with none in front (every tab closed, a tool tab active),
 * the one a new query opens on, the last tab's (`inheritedBinding`). Never a server the user disconnected there: a new
 * query does not inherit one.
 */
function useStripBinding(tab: TabState | undefined): TabBinding | undefined {
  const last = useLastBinding(!!tab);
  return tab ?? last;
}

/** Environment · engine · connection › database, joined to Run ▾: the eye crosses the target before it reaches Run. */
function LaunchStrip({ tab, oneRow }: { tab: TabState | undefined; oneRow: boolean }) {
  useThemeKey(); // the badge and label colors are computed from the theme's colors
  const shown = useStripBinding(tab);
  const profile = useProfiles((s) => s.profiles.find((p) => p.id === shown?.profileId));
  const disconnected = useConnections((s) => !!shown?.profileId && !!s.disconnected[shown.profileId]);
  const lost = useConnections((s) => !!shown?.profileId && !s.disconnected[shown.profileId] && s.servers[shown.profileId]?.status === "error");
  const debugging = useDiag((s) => {
    const d = tab?.debugId ? s.debugs[tab.debugId] : undefined;
    return !!d && d.state !== "finished" && d.state !== "error";
  });
  const running = useRunning(tab);
  // The tab's session is opening (first run, Tx, Explain): Run says so. A press goes to Run as F5 does: it waits on
  // that session, or says the tab's run is still starting.
  const connecting = useBusyLabel(tab ? busySource.session(tab.id) : undefined);
  // The tab's database switch waiting on the server: the database button says so until the answer.
  const switching = useSwitchingDatabase(tab?.id);
  const showSwitching = useShowAfter(!!switching);
  const swappedAt = useRef(0);
  const was = useRef(running);
  useEffect(() => {
    if (was.current !== running) swappedAt.current = performance.now();
    was.current = running;
  }, [running]);

  const color = envColor(profile);
  const env = profile ? envLabel[profile.environment].toUpperCase() : "";
  const prod = profile?.environment === "prod";
  // As shown and read out only: an invisible character of a name is written out (S16).
  const database = escapeForDisplay(shown?.database ?? "(default)");
  const name = escapeForDisplay(profile?.name ?? "");
  const target = profile ? `${env} ${name} › ${database}` : "";
  // Nothing is marked while the tab's run starts or runs: a confirmation (Production, destructive) hands focus back to
  // Run before the run is busy, and the mark would cover what is being run (owner report 2026-12-20).
  const scope = (mode: ScopeMode) => (on: boolean) => (on && tab && profile && !running && !isRunStarting(tab.id) ? showRunScope(tab.id, mode) : clearRunScope());
  const plan = !!profile && actualPlanWithRun(profile.engine) && !!tab?.actualPlan;

  // A run that starts while the mark shows (F5 while Run has focus or the pointer) ends it, and so does another tab
  // coming to the front (its editor can be in another group, whose model never changes under the mark).
  useEffect(() => {
    if (running) clearRunScope();
  }, [running]);
  useEffect(() => clearRunScope(), [tab?.id]);

  const onRun = (e: MouseEvent) => {
    // A pointer click right after the slot swapped is the second half of a double-click; keyboard activation is not.
    if (!tab || (e.detail > 0 && performance.now() - swappedAt.current < SWAP_GUARD_MS)) return;
    clearRunScope();
    if (running) void cancelQuery(tab.id);
    else runCommand("query.run");
  };

  const tone = running ? "text-err hover:bg-err/(--q-stop-tint-hover)" : "text-ok hover:bg-ok/(--q-run-tint-hover)";
  const noun = engineTraits(profile?.engine).databaseNoun;

  return (
    <div className={`flex items-stretch h-[28px] rounded-md border bg-bg ${!profile ? "border-dashed border-line-strong" : lost ? "border-err" : "border-line-strong"}`}>
      {/* Widened by the width Run's F5 text gave up (owner 2026-12-21: 24 px at each breakpoint): 325 / 285 / 223 / 202 px.
          Below 1100 px the one-row layout keeps its old 178 px: its bar also holds row 1's items (plan S6, measured). */}
      <div className={`w-[223px] min-[1280px]:w-[285px] min-[1440px]:w-[325px] ${oneRow ? "max-[1100px]:w-[178px]" : "max-[1100px]:w-[202px]"} flex items-center gap-1 pl-1 pr-1 min-w-0`}>
        {!profile ? (
          // Without a query tab the palette opens a new query on the connection picked.
          <button
            type="button"
            className="q-tb flex-1 justify-between !h-[22px] !px-1.5 text-accent font-semibold"
            onClick={() => useUi.getState().setPalette({ mode: "connections" })}
            title={tip(tab ? "Choose a connection" : "Choose a connection for a new query", "palette.connections")}
          >
            <span className="flex items-center gap-1.5">
              <Icon name="plug" size={14} strokeWidth={2} />
              Connect…
            </span>
            <Icon name="chevron" size={12} strokeWidth={2} />
          </button>
        ) : (
          <>
            {/* Server and database are always both on screen, each at its own text's width. The profile name is what people
                read to know where they are: 12 px in the full text colour (owner 2026-12-21). When both do not fit, the
                profile name gives way first (its shrink weight is 1000 to the database's 1), down to its floor: the 44 px
                environment badge, the logo, the gaps and 3ch of name (94 px; 76 px below 1100 px, where the engine logo steps
                aside). Only past that floor does the database name end in an ellipsis, at 52 px at the least. The database
                button has no chevron: that space goes to the name (the whole button opens the databases palette, Ctrl+U).
                The tooltips carry the full names. */}
            <button
              type="button"
              className="q-tb !h-[22px] !px-1 !gap-1 !min-w-[94px] max-[1100px]:!min-w-[76px] flex-[0_1000_auto]"
              onClick={() => useUi.getState().setPalette({ mode: "connections" })}
              title={tip(tab ? `Change connection: ${name}` : `New queries open on ${name}. Choose another connection`, "palette.connections")}
              aria-label={`Change connection, now ${env} ${name}${disconnected ? ", disconnected" : lost ? ", connection lost" : ""}`}
            >
              {prod ? (
                <span className={`${ENV_BADGE} text-white`} style={{ background: fillForWhite(color) }}>
                  PROD
                </span>
              ) : (
                <EnvPill color={color} label={env} />
              )}
              {/* A lost connection's Reconnect takes the logo's place, so the names keep their room. */}
              <span className={`flex shrink-0 max-[1100px]:hidden ${lost ? "hidden" : ""}`}>
                <EngineLogo engine={markEngine(profile)} size={14} />
              </span>
              <span data-testid="strip-server" className="truncate min-w-[3ch] text-[12px] font-medium text-fg">{name}</span>
            </button>
            <span aria-hidden className="text-muted shrink-0 text-[11px]">›</span>
            <button
              type="button"
              className="q-tb !h-[22px] !px-1 !min-w-[52px] flex-[0_1_auto] justify-start font-semibold"
              onClick={() => useUi.getState().setPalette({ mode: "databases" })}
              title={tip(tab ? `Change ${noun}: ${database}${disconnected ? ". Disconnected: running asks before reconnecting" : ""}` : `New queries open in ${database}. Choose another ${noun}`, "palette.databases")}
              aria-label={`Change ${noun}, now ${database}${switching ? `. ${escapeForDisplay(switching)}` : ""}`}
              aria-busy={!!switching || undefined}
            >
              <span className="flex items-center gap-1.5 min-w-0">
                {disconnected && <span aria-hidden className="w-2 h-2 rounded-full border border-fg shrink-0" />}
                <span data-testid="strip-database" className="truncate text-[11px]">{database}</span>
                {showSwitching && <Icon name="spinner" size={11} className="q-spin text-muted" />}
              </span>
            </button>
            {lost && (
              <button
                type="button"
                className="q-tb !h-[22px] !px-1 shrink-0 text-err font-semibold"
                onClick={() => void useConnections.getState().connect(profile.id)}
                title="Connection lost. Reconnect"
                aria-label="Connection lost. Reconnect"
              >
                <Icon name="reconnect" size={12} strokeWidth={2.25} />
                <span className="hidden xl:inline">Reconnect</span>
              </button>
            )}
          </>
        )}
      </div>
      <SplitButton
        className={`-my-px -mr-px rounded-r-md border ${running ? "border-err bg-err/(--q-stop-tint)" : "border-ok bg-ok/(--q-run-tint)"}`}
        caretClass={`!h-auto ${tone}`}
        caretLabel="More ways to run"
        menuLabel="Run"
        disabled={running || !tab}
        onClose={clearRunScope}
        items={() => runMenu(tab, profile?.engine, scope)}
        face={
          <RunFace
            tabId={tab?.id}
            running={running}
            connecting={connecting}
            debugging={debugging}
            plan={plan}
            target={profile ? target : undefined}
            tone={tone}
            onClick={onRun}
            preview={scope("auto")}
          />
        }
      />
    </div>
  );
}

/**
 * Run's face: `▶ Run` (no F5 text, owner 2026-12-21: the shortcut is in the tooltip and the name) and, with a selection,
 * the number of lines it runs on its top-right corner (`2`; `2 --` in the warn colour when the selection is only
 * comments, `2` in the warn colour when it is blank space: F5 runs nothing). Its own component: only it re-renders when the selection changes (selectionScope.ts).
 */
function RunFace({ tabId, running, connecting, debugging, plan, target, tone, onClick, preview }: {
  tabId: string | undefined; running: boolean; connecting: string | undefined; debugging: boolean; plan: boolean; target: string | undefined;
  tone: string; onClick: (e: MouseEvent) => void; preview: (on: boolean) => void;
}) {
  const sel = useSelectionScope(selectionScopeOf(tabId));
  // Not while the session opens either: the name then says "Run: Connecting…", and the count would say otherwise.
  const counted = !!tabId && !!target && !running && !debugging && !connecting && sel.lines > 0;
  const nothing = sel.commentsOnly || sel.blank;
  const lines = `${sel.lines.toLocaleString("en-US")} ${sel.lines === 1 ? "line" : "lines"}`;
  const label = running
    ? "Cancel the running query"
    : connecting
      ? `Run: ${connecting}`
      : debugging
        ? "Continue debugging"
        : !tabId
          ? "Run (open a query first)"
          : !target
            ? "Run (choose a connection first)"
            : counted && nothing
              ? `Run selection: ${lines}, only ${sel.blank ? "blank space" : "comments"}: nothing runs`
              : `${counted ? `Run selection: ${lines}, on` : "Run on"} ${target}${plan ? ", with actual plan" : ""}`;
  const keys = running ? keyOf("query.cancel") : keyOf("query.run");
  return (
    <button
      type="button"
      // A minimum, not a width: the width of ■ Cancel (owner 2026-12-21), which Run fits too, so Run ⇄ Cancel never
      // changes the slot; the rarer Continue (debugger) and Run +plan widen it instead of clipping.
      className={`q-tb relative !h-auto rounded-none !min-w-[72px] font-semibold ${running ? "!gap-1 !px-1" : ""} ${tone}`}
      aria-disabled={!tabId || undefined}
      aria-busy={(!!connecting && !running) || undefined}
      aria-label={label}
      aria-keyshortcuts={keys}
      title={`${label} (${keys})`}
      onClick={onClick}
      onPointerEnter={() => preview(true)}
      onPointerLeave={() => preview(false)}
      onFocus={() => preview(true)}
      onBlur={() => preview(false)}
    >
      {running ? (
        <>
          {/* No spinner: the stop icon and the word say it, the tab's own spinner says it is running, and the pair
              fits the slot so Run and Cancel swap at one width. */}
          <Icon name="stop" size={14} strokeWidth={2.5} />
          Cancel
        </>
      ) : debugging ? (
        <>
          <Icon name="continue" size={12} strokeWidth={2.5} />
          Continue
        </>
      ) : (
        <>
          <BusyIconSwap busy={!!connecting}><Icon name="play" size={12} /></BusyIconSwap>
          Run
          {plan && <span className="px-1 py-px rounded-[3px] bg-accent/15 text-accent text-[10px] font-bold">+plan</span>}
        </>
      )}
      {counted && (
        // Over the corner, so the button never changes width; the name says it in words.
        <span
          aria-hidden
          data-layout-badge
          data-q-run-count={sel.commentsOnly ? "comments" : sel.blank ? "blank" : "lines"}
          className={`pointer-events-none absolute -top-1.5 -right-1.5 z-10 h-4 min-w-4 px-1 rounded-full border bg-panel text-[10px] font-bold leading-[14px] tabular-nums whitespace-nowrap ${nothing ? "border-warn text-warn" : "border-line-strong text-fg"}`}
        >
          {sel.lines > 999 ? "999+" : sel.lines}
          {sel.commentsOnly ? " --" : ""}
        </span>
      )}
    </button>
  );
}

/**
 * Every environment badge has one width (the widest label, LOCAL, is 32 px at 10 px bold), so switching between Prod,
 * Dev, Local, Test and Stage changes only its color and text: the names beside it never move.
 */
const ENV_BADGE = "h-[18px] w-[44px] rounded flex items-center justify-center text-[10px] font-bold tracking-wide shrink-0";

/** A non-prod environment: an outlined text label (the color alone never carries it), readable on the strip. */
function EnvPill({ color, label }: { color: string; label: string }) {
  const c = readableOnSurface(color, "var(--q-bg)") ?? color;
  return (
    <span className={`${ENV_BADGE} border`} style={{ color: c, borderColor: c }}>
      {label}
    </span>
  );
}

/** How Run ▾ and Plan ▾ name an engine's plans; no engine (no connection) reads as the default engine. */
function planLabels(engine: Engine | undefined): { estimated: string; actual: { label: string; detail: string }; run: { label: string; detail: string } } {
  const traits = engineTraits(engine);
  const mode = traits.actualPlan;
  switch (mode) {
    case "withRun":
      return { estimated: "Estimated plan", actual: { label: "Actual plan", detail: "runs the query" }, run: { label: "Run with actual plan", detail: "runs the query" } };
    case "explainAnalyze":
      return { estimated: "Explain", actual: { label: "Explain analyze…", detail: "runs, asks first" }, run: { label: "Explain analyze…", detail: "runs, asks first" } };
    case "none":
      return { estimated: "Explain", actual: { label: "Actual plan", detail: "runs the query" }, run: { label: "Run with actual plan", detail: "runs the query" } };
    default:
      return assertNever(mode);
  }
}

/** A plan item that is off: a few words in the item, and the server's own reason under it, where it wraps (runRefusal.ts). */
function planOff(engine: Engine | undefined, refused: { estimated?: string; actual?: string }, mode: "estimated" | "actual"): { unavailable?: string; note?: string } {
  const why = refused[mode];
  if (!why || !engine) return {};
  const short = engineTraits(engine).actualPlan === "none" && !refused.estimated ? estimatedPlanOnly(engine) : "not available here";
  return { unavailable: short, note: why === short ? undefined : why };
}

function runMenu(tab: TabState | undefined, engine: Engine | undefined, scope: (m: ScopeMode) => (on: boolean) => void): MenuEntry[] {
  const unavailable = tab?.profileId ? undefined : "choose a connection first";
  const id = tab?.id ?? "";
  const { servers } = useConnections.getState();
  const refused = { estimated: planRefusal(servers, engine, tab, "estimated"), actual: planRefusal(servers, engine, tab, "actual") };
  return [
    { label: "Run selection or whole script", hint: keyOf("query.run"), run: () => runCommand("query.run"), onHighlight: scope("auto"), unavailable },
    { label: "Run current statement", hint: keyOf("query.runStatement"), run: () => runCommand("query.runStatement"), onHighlight: scope("statement"), unavailable },
    "sep",
    { ...planLabels(engine).run, run: () => void showPlan(id, "actual"), onHighlight: scope("auto"), ...(unavailable ? { unavailable } : planOff(engine, refused, "actual")) },
  ];
}

/** Plan ▾: the face shows the estimated plan (never runs); the menu holds the plans that run and the SQL Server toggle. */
function PlanButton({ tab }: { tab: TabState | undefined }) {
  const engine = useProfiles((s) => s.profiles.find((p) => p.id === tab?.profileId)?.engine);
  const running = useRunning(tab);
  // The server's own refusals first (a login without SHOWPLAN): they stay when the query ends.
  const noEstimated = useConnections((s) => planRefusal(s.servers, engine, tab, "estimated"));
  const noActual = useConnections((s) => planRefusal(s.servers, engine, tab, "actual"));
  const busy = !tab?.profileId || running;
  const off = busy || !!noEstimated;
  const why = noEstimated ?? (!tab ? "Open a query first" : !tab.profileId ? "Connect to a server first" : "Wait for the running query");
  // Without either plan the menu has nothing to offer (but turning "on every run" off); else it says why one is off.
  const refused = { estimated: noEstimated, actual: noActual };
  const perRun = actualPlanWithRun(engine);
  const on = !!engine && perRun && !!tab?.actualPlan;
  const none = noEstimated && noActual && !on ? noEstimated : undefined;
  const labels = planLabels(engine);
  const id = tab?.id ?? "";
  return (
    <SplitButton
      caretLabel="Plan options"
      menuLabel="Plans"
      disabled={busy || !!none}
      why={none}
      caretClass="text-muted"
      items={() => [
        { label: labels.estimated, detail: "doesn't run", hint: keyOf("query.estimatedPlan"), run: () => void showPlan(id, "estimated"), ...planOff(engine, refused, "estimated") },
        { ...labels.actual, run: () => void showPlan(id, "actual"), ...planOff(engine, refused, "actual") },
        "sep",
        {
          label: "Include actual plan on every run", checked: on, hint: keyOf("query.toggleActualPlan"), run: () => toggleActualPlan(id),
          // On, it can always be turned off.
          ...(on ? {} : perRun ? planOff(engine, refused, "actual") : { unavailable: PER_RUN_PLAN_ONLY }),
        },
      ]}
      face={
        <button
          type="button"
          className="q-tb rounded-r-none !pr-0.5"
          aria-disabled={off || undefined}
          onClick={guarded(off, () => void showPlan(id, "estimated"))}
          title={off ? why : tip(`${labels.estimated}, does not run the query${on ? ". Actual plan is included on every run" : ""}`, "query.estimatedPlan")}
          aria-label={`Plan: estimated plan, does not run the query${on ? ". Actual plan on" : ""}`}
        >
          <span className="relative flex text-muted">
            <Icon name="plan" />
            {on && <span aria-hidden className="absolute -right-0.5 -top-0.5 w-[7px] h-[7px] rounded-full bg-accent ring-[1.5px] ring-panel" />}
          </span>
          <span className="hidden min-[1440px]:inline">Plan</span>
        </button>
      }
    />
  );
}

function fmtClock(ms: number) {
  const s = Math.max(0, Math.floor(ms / 1000));
  const h = Math.floor(s / 3600);
  const m = Math.floor((s % 3600) / 60);
  const ss = s % 60;
  return h ? `${h}:${String(m).padStart(2, "0")}:${String(ss).padStart(2, "0")}` : `${String(m).padStart(2, "0")}:${String(ss).padStart(2, "0")}`;
}

/** Tx (begin a transaction) while none is open; while one is (or may be) open: its age and Commit / Roll back, which never collapse. */
function TxSlot({ tab, oneRow }: { tab: TabState | undefined; oneRow: boolean }) {
  const running = useRunning(tab);
  const offline = useConnections((s) => !!tab?.profileId && (!!s.disconnected[tab.profileId] || s.servers[tab.profileId]?.status === "error"));
  // Begin, Commit or Roll back waiting on the server: its button shows a spinner and a second click does nothing.
  const pending = useTxPending(tab?.id);
  // The server holds no transactions (ClickHouse): its reason first, since it stays when the query ends.
  const refusal = useConnections((s) => txRefusal(s.servers, tab?.profileId));
  if (tab && (tab.txState === "open" || tab.txState === "unknown")) return <TxGroup tab={tab} running={running} pending={pending} oneRow={oneRow} />;
  const off = !tab?.profileId || running || offline || !!pending || !!refusal;
  return (
    <button
      type="button"
      className="q-tb"
      aria-disabled={off || undefined}
      aria-busy={!!pending || undefined}
      onClick={guarded(off, () => tab && void txAction(tab.id, "begin"))}
      title={pending ?? refusal ?? (!tab ? "Open a query first" : !tab.profileId ? "Connect to a server first" : running ? "Wait for the running query" : offline ? "Reconnect first" : "Begin transaction: pins a connection to this tab")}
      aria-label="Begin transaction (Tx)"
    >
      <BusyIconSwap busy={!!pending} size={14}><Icon name="transaction" className="text-muted" /></BusyIconSwap>
      <span className="hidden min-[1440px]:inline">Tx</span>
    </button>
  );
}

/** The label of the tab's transaction action while it waits on the server ("Committing…"), else undefined. */
function useTxPending(tabId: string | undefined) {
  return useBusy((s) => (tabId ? s.entries.find((e) => e.key === txBusyKey(tabId))?.label : undefined));
}

const TX_BUTTON = "q-tb !h-[22px] !min-w-[22px] !px-1.5 max-[1100px]:!px-1 !gap-1 rounded border border-warn/45";

/** Its own 1 Hz clock, so the rest of the bar never re-renders for it. */
function TxGroup({ tab, running, pending, oneRow }: { tab: TabState; running: boolean; pending?: string; oneRow: boolean }) {
  const open = tab.txState === "open";
  const [now, setNow] = useState(() => Date.now());
  useEffect(() => {
    if (!open) return;
    const t = setInterval(() => setNow(Date.now()), 1000);
    return () => clearInterval(t);
  }, [open]);
  const age = now - (tab.txStartedAt ?? now);
  const long = open && age >= LONG_TX_MS;
  const why = pending ?? (running ? "Wait for the running query" : undefined);
  const off = running || !!pending;
  // Below 1100 px their icons only (the name stays); in the one-row layout below 1760 px, where the bar also holds row
  // 1's items (plan S6, measured with Production, a transaction and an update).
  const word = oneRow ? "max-[1760px]:hidden" : "max-[1100px]:hidden";
  return (
    // Commit and Roll back are two 22 px buttons 4 px apart (two-row top bar plan S1), so a press meant for one never
    // lands on the other.
    <div role="group" aria-label={open ? "Open transaction" : "Transaction state unknown"} className={`flex items-center gap-1 h-[28px] pr-[3px] rounded-md border bg-warn/(--q-warn-row-alpha) ${long ? "border-warn" : "border-warn/45"}`}>
      <span
        className={`flex items-center gap-1.5 px-2 max-[1100px]:px-1.5 text-warn text-[11px] tracking-wide ${long ? "font-bold" : "font-semibold"}`}
        title={open ? "Transaction open: a connection is pinned to this tab" : "Transaction state unknown: commit or roll back to be sure"}
      >
        <span aria-hidden className="w-[7px] h-[7px] rounded-full bg-warn" />
        TX
        <span role="timer" className="q-mono tabular-nums">{open ? fmtClock(age) : "?"}</span>
      </span>
      <button type="button" className={TX_BUTTON} aria-label="Commit" aria-disabled={off || undefined} aria-busy={pending === TX_BUSY.commit || undefined} title={why ?? "Commit"} onClick={guarded(off, () => void txAction(tab.id, "commit"))}>
        <BusyIconSwap busy={pending === TX_BUSY.commit} size={14}><Icon name="check" size={14} strokeWidth={2.25} className="text-ok" /></BusyIconSwap>
        <span className={word}>Commit</span>
      </button>
      <button type="button" className={TX_BUTTON} aria-label="Roll back" aria-disabled={off || undefined} aria-busy={pending === TX_BUSY.rollback || undefined} title={why ?? "Roll back"} onClick={guarded(off, () => void txAction(tab.id, "rollback"))}>
        <BusyIconSwap busy={pending === TX_BUSY.rollback} size={14}><Icon name="undo" size={14} strokeWidth={2.25} className="text-err" /></BusyIconSwap>
        <span className={word}>Roll back</span>
      </button>
    </div>
  );
}

/** Screen-reader announcement of the bar's state changes (never the ticking clock). */
function LiveStatus({ tab }: { tab: TabState | undefined }) {
  const running = useRunning(tab);
  const name = useProfiles((s) => s.profiles.find((p) => p.id === tab?.profileId)?.name);
  const lost = useConnections((s) => !!tab?.profileId && s.servers[tab.profileId]?.status === "error");
  const text = running ? `Query running on ${name ?? "the server"}` : lost ? `${name} connection lost` : tab?.txState === "open" ? "Transaction open, connection pinned" : "";
  return (
    <span role="status" className="sr-only">
      {text}
    </span>
  );
}

/** Why Format and Comment can't act on the tab, or undefined. */
const editBlocked = (tab: TabState | undefined) => (!tab ? "Open a query first" : tab.readOnly ? "This tab is read-only" : undefined);

/** Format document (Ctrl+Shift+F): an icon-only 30 px button (owner 2026-12-21); its name and shortcut are in the tooltip. */
function FormatButton({ tab }: { tab: TabState | undefined }) {
  const engine = useProfiles((s) => s.profiles.find((p) => p.id === tab?.profileId)?.engine);
  const why = editBlocked(tab) ?? sqlOnlyRefusal("Format", dialectOf(engine));
  const name = tip("Format document", "query.format");
  return (
    <button
      type="button"
      className="q-tb !w-[30px] !min-w-[30px] !px-0 text-muted hover:text-fg"
      aria-disabled={!!why || undefined}
      aria-keyshortcuts={keyOf("query.format") || undefined}
      onClick={guarded(!!why, () => runCommand("query.format"))}
      title={why ?? name}
      aria-label={name}
    >
      <Icon name="format" />
    </button>
  );
}

/**
 * Comment's face, an icon-only 30 px button: muted at rest, accent while lines are selected, warn when a click would
 * uncomment them (smartComment's toggle rule, read with the selection; it says so). Its own component: only it re-renders when the selection changes.
 */
function CommentFace({ tab }: { tab: TabState | undefined }) {
  const sel = useSelectionScope(selectionScopeOf(tab?.id));
  const why = editBlocked(tab);
  const uncomment = !why && sel.lines > 0 && sel.uncomments;
  const name = tip(uncomment ? "Uncomment the selected lines" : "Toggle line comment", "editor.toggleComment");
  const tone = why || !sel.lines ? "text-muted hover:text-fg" : uncomment ? "text-warn" : "text-accent";
  return (
    <button
      type="button"
      data-q-comment-face={why ? "off" : uncomment ? "uncomment" : sel.lines ? "selection" : "rest"}
      className={`q-tb !w-[30px] !min-w-[30px] !px-0 rounded-r-none ${tone}`}
      aria-disabled={!!why || undefined}
      aria-keyshortcuts={keyOf("editor.toggleComment") || undefined}
      onMouseDown={(e) => {
        if (e.shiftKey) e.preventDefault();
      }}
      onClick={guarded(!!why, (e) => runCommand(e.shiftKey ? "editor.blockComment" : "editor.toggleComment"))}
      title={why ?? `${name} · ${tip("Shift+click for block", "editor.blockComment")}`}
      aria-label={name}
    >
      <Icon name="comment" />
    </button>
  );
}

/** Comment ▾: click toggles line comments (or inline block comments), Shift+click toggles block comments; the menu holds statement, strip and quick toggles. */
function CommentButton({ tab }: { tab: TabState | undefined }) {
  const engine = useProfiles((s) => s.profiles.find((p) => p.id === tab?.profileId)?.engine);
  const advanceCursor = useSettings((s) => s.commentAdvanceCursor);
  const inlineBlock = useSettings((s) => s.commentInlineBlock);
  const mysqlStyle = useSettings((s) => s.mysqlLineCommentStyle);
  const off = !!editBlocked(tab);
  const toggleKeys = keyOf("editor.toggleComment");
  const previewStatement = (on: boolean) => {
    if (on && tab && !tab.readOnly) showCommentScope(tab.id);
    else clearRunScope();
  };
  return (
    <SplitButton
      className="shrink-0"
      caretLabel="Comment options"
      menuLabel="Comments"
      disabled={off}
      caretClass="text-muted"
      onClose={clearRunScope}
      items={() => {
        const items: MenuEntry[] = [
          { label: "Toggle line comment", bold: true, hint: toggleKeys, run: () => runCommand("editor.toggleComment") },
          { label: "Toggle block comment", detail: "Shift+click", hint: keyOf("editor.blockComment"), run: () => runCommand("editor.blockComment") },
          { label: "Toggle current statement", hint: keyOf("editor.statementComment"), run: () => { clearRunScope(); runCommand("editor.statementComment"); }, onHighlight: previewStatement },
          "sep",
          { label: "Comment selected lines", hint: keyOf("editor.comment"), run: () => runCommand("editor.comment") },
          { label: "Uncomment selected lines", hint: keyOf("editor.uncomment"), run: () => runCommand("editor.uncomment") },
          { label: "Convert comment style (-- ↔ /* */)", run: () => runCommand("editor.convertComment") },
          "sep",
          { label: "Insert section header", run: () => runCommand("editor.sectionComment") },
          { label: "Insert doc block header", run: () => runCommand("editor.docHeaderComment") },
          { label: "Remove all comments", detail: "keeps hints & strings", run: () => runCommand("editor.stripComments") },
          "sep",
          { label: "Advance cursor after line comment", checked: advanceCursor, run: () => useSettings.getState().set({ commentAdvanceCursor: !advanceCursor }) },
          { label: "Block-comment inline selections", checked: inlineBlock, run: () => useSettings.getState().set({ commentInlineBlock: !inlineBlock }) },
        ];
        // The setting follows the dialect (smartComment): TiDB tabs (Phase D7) read MySQL's.
        if (engine && dialectOf(engine) === "mySql") {
          items.push({
            label: "Use # for MySQL line comments",
            checked: mysqlStyle === "# ",
            run: () => useSettings.getState().set({ mysqlLineCommentStyle: mysqlStyle === "# " ? "-- " : "# " }),
          });
        }
        return items;
      }}
      face={<CommentFace tab={tab} />}
    />
  );
}

/**
 * `oneRow`: the one-row layout (the Title bar setting System, Linux by default, the browser): row 1's items (logo, Back / Forward,
 * search, History, Settings, Update) sit in this bar as before. `row2`: the two-row layout's row 2, below the title bar
 * (TitleBar.tsx), which holds them instead (two-row top bar plan S3).
 */
export function TopBar({ layout = "oneRow" }: { layout?: "oneRow" | "row2" }) {
  const tab = useActiveTab();
  const query = useRef<HTMLDivElement>(null);
  const app = useRef<HTMLDivElement>(null);
  const queryNav = useRovingToolbar(query);
  const appNav = useRovingToolbar(app);
  const tools = useRef<HTMLDivElement>(null);
  const toolsNav = useRovingToolbar(tools);
  const oneRow = layout === "oneRow";
  return (
    // The left toolbar never shrinks; in the one-row layout the search box gives up its width down to icon + key, and
    // below 1280 px to its icon. Below 1100 px the gaps, the launch strip and the transaction group tighten so the bar
    // fits the 960 px minimum window with Production, a transaction open and the Update button showing (plan S6,
    // measured in the smoke's widths step).
    <div data-focus-region="toolbar" data-top-bar={layout} className="q-topbar h-[40px] bg-panel border-b border-line flex items-center justify-between px-3 max-[1100px]:px-2 shrink-0 gap-3 max-[1100px]:gap-1.5">
      <div ref={query} role="toolbar" aria-label="Query" className="flex items-center gap-3 max-[1100px]:gap-1.5 shrink-0 whitespace-nowrap" {...queryNav}>
        {oneRow && (
          <>
            {/* The logo is not a control: below 1280 px it gives its room to them; the name shows from 1760 px (plan S6). */}
            <div className="flex items-center gap-1.5 font-bold text-fg text-xs tracking-tight mr-1 max-[1280px]:hidden">
              <Logo className="w-[18px] h-[18px]" />
              <span className="hidden min-[1760px]:inline">Querithm</span>
            </div>
            <NavButtons />
          </>
        )}
        <NewButton />
        {/* Format and Comment sit left of the connection, never beside Run (owner 2026-12-21). */}
        <div className="flex items-center gap-1">
          <FormatButton tab={tab} />
          <CommentButton tab={tab} />
        </div>
        <div className="flex items-center gap-1.5">
          <LaunchStrip tab={tab} oneRow={oneRow} />
          <RowLimitChip />
          <ConsistencyChip tab={tab} />
        </div>
        {/* Plan ▾ and Tx sit 4 px apart, not the toolbar's 12 px: with the caret's slack and Tx's own padding the full gap
            read as an empty hole between two neighbours. The transaction is last: opening one moves nothing else. */}
        <div className="flex items-center gap-1">
          <PlanButton tab={tab} />
          <TxSlot tab={tab} oneRow={oneRow} />
        </div>
      </div>
      {/* The right end: the database tools (plan S5), and in the one-row layout row 1's search, history, settings and
          update after them. Only the search gives up width. */}
      <div className="flex items-center justify-end gap-3 max-[1100px]:gap-1.5 min-w-0">
        <div ref={tools} role="toolbar" aria-label="Database tools" className="flex items-center gap-1 shrink-0 whitespace-nowrap" {...toolsNav}>
          <DbTools oneRow={oneRow} />
        </div>
        {oneRow && (
          <div ref={app} role="toolbar" aria-label="App" className="flex items-center justify-end gap-1 min-w-0" {...appNav}>
            <SearchButton place="bar" />
            <HistoryButton />
            <SettingsButton />
            <UpdateButton compact={oneRow} />
          </div>
        )}
      </div>
      <LiveStatus tab={tab} />
    </div>
  );
}
