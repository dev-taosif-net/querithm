// Top bar (§12). Left: the launch strip (environment · connection › database joined to Run ▾), Plan ▾ and the
// transaction; right: search, history, settings, update. Each state is loud in one place and that place is here:
// where a query will run, what Run will do (actual plan, debugger), and how long a transaction has been open. The
// status bar keeps the quiet detail. Below 1440 px labels drop, never functions; state (environment, Run/Cancel,
// transaction) never collapses.
import { useEffect, useRef, useState, type FocusEvent, type KeyboardEvent, type MouseEvent, type ReactNode, type RefObject } from "react";
import { useActiveTab, useTabs, type TabBinding, type TabState } from "../store/tabs";
import { useUi } from "../store/ui";
import { envColor, envLabel, useProfiles } from "../store/profiles";
import { useExecutions } from "../store/executions";
import { useConnections } from "../store/connections";
import { useDiag } from "../store/diag";
import { cancelQuery, isRunStarting, newQueryTab, showPlan, txAction } from "./actions";
import { commands, displayKeys, keysFor } from "./commands";
import { goBack, goForward, useNav } from "./navigation";
import { Logo } from "./Logo";
import { UpdateButton } from "./UpdateButton";
import { EngineLogo } from "../connections/EngineLogo";
import { fillForWhite, readableOnSurface, useThemeKey } from "./tabStyle";
import { Icon } from "./icons";
import { useLastBinding } from "./lastBinding";
import { DropMenu, type MenuEntry } from "./ToolbarMenu";
import { clearRunScope, showCommentScope, showRunScope, type ScopeMode } from "../editor/runScope";
import { useSettings } from "../store/settings";
import { actualPlanWithRun, assertNever, dialectOf, engineTraits, ENGINE_LIST, ENGINES, markEngine } from "../engines";
import type { Engine } from "../ipc/contract";
import { busySource, txBusyKey, TX_BUSY, useBusy, useBusyLabel, useSwitchingDatabase } from "./busy";
import { BusyIconSwap, useShowAfter } from "./LoadingStatus";

/** A transaction open this long is a lock risk: its group's border goes to full strength (never blinks). */
export const LONG_TX_MS = 5 * 60_000;
/** Clicks on Run / Cancel are ignored this long after the slot swapped, so a double-click cannot run then cancel. */
export const SWAP_GUARD_MS = 400;

function keyOf(id: string) {
  const c = commands.find((x) => x.id === id);
  const k = c ? keysFor(c)[0] : undefined;
  return k ? displayKeys(k) : "";
}

const tip = (label: string, id: string) => (keyOf(id) ? `${label} (${keyOf(id)})` : label);

function runCommand(id: string) {
  void commands.find((x) => x.id === id)?.run();
}

/** Click handler for a control that keeps focus when unavailable (aria-disabled): it says why, it does nothing. */
const guarded = (unavailable: boolean, run: (e: MouseEvent) => void) => (e: MouseEvent) => {
  if (unavailable) e.preventDefault();
  else run(e);
};

function useRunning(tab: TabState | undefined) {
  const view = useExecutions((s) => (tab?.activeExecutionId ? s.views[tab.activeExecutionId] : undefined));
  return !!tab?.busy || (!!view && ["queued", "running", "streaming"].includes(view.state));
}

/**
 * WAI-ARIA toolbar: one Tab stop, ←/→/Home/End move between its controls, and it returns to the control used last.
 * Tab stops live in the DOM (no React state), so focus moves never re-render the bar; a control that a child
 * component adds later (Reconnect, Update) is folded in by a MutationObserver.
 */
function useRovingToolbar(ref: RefObject<HTMLDivElement | null>) {
  const last = useRef<HTMLElement | null>(null);
  const controls = () => [...(ref.current?.querySelectorAll<HTMLElement>("button") ?? [])];
  useEffect(() => {
    const root = ref.current;
    if (!root) return;
    const normalize = () => {
      const all = controls();
      const stop = last.current && all.includes(last.current) ? last.current : all[0];
      for (const el of all) el.tabIndex = el === stop ? 0 : -1;
    };
    normalize();
    const observer = new MutationObserver(normalize);
    observer.observe(root, { childList: true, subtree: true });
    return () => observer.disconnect();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);
  const onFocus = (e: FocusEvent) => {
    const all = controls();
    if (!all.includes(e.target as HTMLElement)) return;
    last.current = e.target as HTMLElement;
    for (const el of all) el.tabIndex = el === e.target ? 0 : -1;
  };
  const onKeyDown = (e: KeyboardEvent) => {
    if (!["ArrowLeft", "ArrowRight", "Home", "End"].includes(e.key)) return;
    const all = controls();
    const i = all.indexOf(document.activeElement as HTMLElement);
    if (i < 0) return;
    e.preventDefault();
    const n = e.key === "Home" ? 0 : e.key === "End" ? all.length - 1 : (i + (e.key === "ArrowRight" ? 1 : -1) + all.length) % all.length;
    all[n].focus();
  };
  return { onFocus, onKeyDown };
}

/** A face button and its ▾ menu, as two real buttons (each with its own name, focus ring and target). */
function SplitButton({ face, caretLabel, menuLabel, items, caretClass = "", disabled = false, className = "", onClose }: {
  face: ReactNode; caretLabel: string; menuLabel: string; items: () => MenuEntry[]; caretClass?: string; disabled?: boolean; className?: string; onClose?: () => void;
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
        title={caretLabel}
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

function NavButtons() {
  const { canBack, canForward } = useNav();
  const cls = "q-tb w-7 !px-0 text-muted hover:text-fg";
  return (
    <div className="flex items-center gap-0.5">
      <button type="button" className={cls} aria-disabled={!canBack || undefined} onClick={guarded(!canBack, goBack)} title={tip("Go back", "nav.back")} aria-label="Go back">
        <Icon name="back" />
      </button>
      <button type="button" className={cls} aria-disabled={!canForward || undefined} onClick={guarded(!canForward, goForward)} title={tip("Go forward", "nav.forward")} aria-label="Go forward">
        <Icon name="forward" />
      </button>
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
function LaunchStrip({ tab }: { tab: TabState | undefined }) {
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
  const database = shown?.database ?? "(default)";
  const target = profile ? `${env} ${profile.name} › ${database}` : "";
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

  const runLabel = running
    ? "Cancel the running query"
    : connecting
      ? `Run: ${connecting}`
      : debugging
      ? "Continue debugging"
      : !tab
        ? "Run (open a query first)"
        : profile
          ? `Run on ${target}${plan ? ", with actual plan" : ""}`
          : "Run (choose a connection first)";
  const runKeys = running ? keyOf("query.cancel") : keyOf("query.run");
  const tone = running ? "text-err hover:bg-err/(--q-stop-tint-hover)" : "text-ok hover:bg-ok/(--q-run-tint-hover)";

  return (
    <div className={`flex items-stretch h-[28px] rounded-md border bg-bg ${!profile ? "border-dashed border-line-strong" : lost ? "border-err" : "border-line-strong"}`}>
      {/* Widened by what the Run slot gave up (19 / 21 / 21 / 18 px), so the strip as a whole keeps its width. */}
      <div className="w-[199px] min-[1280px]:w-[261px] min-[1440px]:w-[301px] max-[1100px]:w-[178px] flex items-center gap-1 pl-1 pr-1 min-w-0">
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
            {/* Server and database are always both on screen. Their NAMES split the strip 1 : 1.6 (the database changes more
                often and is the one people misread), but neither takes more than its own text (flex-grow + max-content), so a
                short name shows in full and hands what it doesn't use to the long one; when both are long each ends in an
                ellipsis. The names are 11 px (the rest of the bar is 12 px) so more of a long name fits. The server button's
                basis is what it holds beside its name (the 44 px environment badge, logo, gaps): 48 px, 66 px with the logo. The database
                button has no chevron: that space goes to the name (the whole button opens the databases palette, Ctrl+U).
                Floors: 3ch of server name, 52 px for the database button; the tooltips carry the full names. Below 1100 px the
                engine logo steps aside so both fit the strip with a PROD badge. */}
            <button
              type="button"
              className="q-tb !h-[22px] !px-1 !gap-1 !min-w-0 flex-[1_1_48px] min-[1100px]:flex-[1_1_66px] max-w-max text-muted"
              onClick={() => useUi.getState().setPalette({ mode: "connections" })}
              title={tip(tab ? `Change connection: ${profile.name}` : `New queries open on ${profile.name}. Choose another connection`, "palette.connections")}
              aria-label={`Change connection, now ${env} ${profile.name}${disconnected ? ", disconnected" : lost ? ", connection lost" : ""}`}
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
              <span data-testid="strip-server" className="truncate min-w-[3ch] text-[11px]">{profile.name}</span>
            </button>
            <span aria-hidden className="text-muted shrink-0 text-[11px]">›</span>
            <button
              type="button"
              className="q-tb !h-[22px] !px-1 !min-w-[52px] flex-[1.6_1_0%] max-w-max justify-start font-semibold"
              onClick={() => useUi.getState().setPalette({ mode: "databases" })}
              title={tip(tab ? `Change database: ${database}${disconnected ? ". Disconnected: running asks before reconnecting" : ""}` : `New queries open in ${database}. Choose another database`, "palette.databases")}
              aria-label={`Change database, now ${database}${switching ? `. ${switching}` : ""}`}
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
          <button
            type="button"
            // 20 % narrower than before (96/104/88 px), the width given to the database name. A minimum, not a width: Run,
            // Run F5 and Cancel fit it (56/74/62 px measured), so Run ⇄ Cancel never changes the slot; the rarer
            // Continue (debugger) and Run +plan widen it instead of clipping.
            className={`q-tb !h-auto rounded-none !min-w-[77px] xl:!min-w-[83px] max-[1100px]:!min-w-[70px] font-semibold ${running ? "!gap-1 !px-1" : ""} ${tone}`}
            aria-disabled={!tab || undefined}
            aria-busy={(!!connecting && !running) || undefined}
            aria-label={runLabel}
            aria-keyshortcuts={runKeys}
            title={`${runLabel} (${runKeys})`}
            onClick={onRun}
            onPointerEnter={() => scope("auto")(true)}
            onPointerLeave={() => scope("auto")(false)}
            onFocus={() => scope("auto")(true)}
            onBlur={() => scope("auto")(false)}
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
                <span className="q-kbd !text-ok hidden min-[1440px]:inline">{keyOf("query.run")}</span>
              </>
            ) : (
              <>
                <BusyIconSwap busy={!!connecting}><Icon name="play" size={12} /></BusyIconSwap>
                Run
                {plan ? (
                  <span className="px-1 py-px rounded-[3px] bg-accent/15 text-accent text-[10px] font-bold">+plan</span>
                ) : (
                  <span className="q-kbd !text-ok hidden min-[1440px]:inline">{keyOf("query.run")}</span>
                )}
              </>
            )}
          </button>
        }
      />
    </div>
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

/**
 * How Run ▾ and Plan ▾ name an engine's plans; no engine (no connection) reads as the default engine. `unavailable`
 * says why an engine without actual plans greys those items out.
 */
function planLabels(engine: Engine | undefined): {
  estimated: string;
  actual: { label: string; detail: string; unavailable?: string };
  run: { label: string; detail: string; unavailable?: string };
} {
  const traits = engineTraits(engine);
  const mode = traits.actualPlan;
  switch (mode) {
    case "withRun":
      return { estimated: "Estimated plan", actual: { label: "Actual plan", detail: "runs the query" }, run: { label: "Run with actual plan", detail: "runs the query" } };
    case "explainAnalyze":
      return { estimated: "Explain", actual: { label: "Explain analyze…", detail: "runs, asks first" }, run: { label: "Explain analyze…", detail: "runs, asks first" } };
    case "none": {
      const unavailable = `${traits.shortLabel} shows the estimated plan only`;
      return { estimated: "Explain", actual: { label: "Actual plan", detail: "runs the query", unavailable }, run: { label: "Run with actual plan", detail: "runs the query", unavailable } };
    }
    default:
      return assertNever(mode);
  }
}

/** The engines whose runs can include the actual plan ("SQL Server only"). */
const PER_RUN_PLAN_ONLY = `${ENGINE_LIST.filter(actualPlanWithRun).map((e) => ENGINES[e].shortLabel).join(", ")} only`;

function runMenu(tab: TabState | undefined, engine: Engine | undefined, scope: (m: ScopeMode) => (on: boolean) => void): MenuEntry[] {
  const unavailable = tab?.profileId ? undefined : "choose a connection first";
  const id = tab?.id ?? "";
  return [
    { label: "Run selection or whole script", hint: keyOf("query.run"), run: () => runCommand("query.run"), onHighlight: scope("auto"), unavailable },
    { label: "Run current statement", hint: keyOf("query.runStatement"), run: () => runCommand("query.runStatement"), onHighlight: scope("statement"), unavailable },
    "sep",
    { ...planLabels(engine).run, run: () => void showPlan(id, "actual"), onHighlight: scope("auto"), unavailable: unavailable ?? planLabels(engine).run.unavailable },
  ];
}

/** Plan ▾: the face shows the estimated plan (never runs); the menu holds the plans that run and the SQL Server toggle. */
function PlanButton({ tab }: { tab: TabState | undefined }) {
  const engine = useProfiles((s) => s.profiles.find((p) => p.id === tab?.profileId)?.engine);
  const running = useRunning(tab);
  const off = !tab?.profileId || running;
  const why = !tab ? "Open a query first" : !tab.profileId ? "Connect to a server first" : "Wait for the running query";
  const perRun = actualPlanWithRun(engine);
  const on = !!engine && perRun && !!tab?.actualPlan;
  const labels = planLabels(engine);
  const id = tab?.id ?? "";
  return (
    <SplitButton
      caretLabel="Plan options"
      menuLabel="Plans"
      disabled={off}
      caretClass="text-muted"
      items={() => [
        { label: labels.estimated, detail: "doesn't run", hint: keyOf("query.estimatedPlan"), run: () => void showPlan(id, "estimated") },
        { ...labels.actual, run: () => void showPlan(id, "actual") },
        "sep",
        perRun
          ? { label: "Include actual plan on every run", checked: on, hint: keyOf("query.toggleActualPlan"), run: () => useTabs.getState().update(id, { actualPlan: !on }) }
          : { label: "Include actual plan on every run", checked: false, unavailable: PER_RUN_PLAN_ONLY, run: () => {} },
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

/** Tx (begin a transaction) while none is open; while one is (or may be) open: its age and Commit / Rollback, which never collapse. */
function TxSlot({ tab }: { tab: TabState | undefined }) {
  const running = useRunning(tab);
  const offline = useConnections((s) => !!tab?.profileId && (!!s.disconnected[tab.profileId] || s.servers[tab.profileId]?.status === "error"));
  // Begin, Commit or Rollback waiting on the server: its button shows a spinner and a second click does nothing.
  const pending = useTxPending(tab?.id);
  if (tab && (tab.txState === "open" || tab.txState === "unknown")) return <TxGroup tab={tab} running={running} pending={pending} />;
  const off = !tab?.profileId || running || offline || !!pending;
  return (
    <button
      type="button"
      className="q-tb"
      aria-disabled={off || undefined}
      aria-busy={!!pending || undefined}
      onClick={guarded(off, () => tab && void txAction(tab.id, "begin"))}
      title={pending ?? (!tab ? "Open a query first" : !tab.profileId ? "Connect to a server first" : running ? "Wait for the running query" : offline ? "Reconnect first" : "Begin transaction: pins a connection to this tab")}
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

/** Its own 1 Hz clock, so the rest of the bar never re-renders for it. */
function TxGroup({ tab, running, pending }: { tab: TabState; running: boolean; pending?: string }) {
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
  return (
    <div role="group" aria-label={open ? "Open transaction" : "Transaction state unknown"} className={`flex items-stretch h-[28px] rounded-md border bg-warn/(--q-warn-row-alpha) ${long ? "border-warn" : "border-warn/45"}`}>
      <span
        className={`flex items-center gap-1.5 px-2 max-[1100px]:px-1.5 text-warn text-[11px] tracking-wide ${long ? "font-bold" : "font-semibold"}`}
        title={open ? "Transaction open: a connection is pinned to this tab" : "Transaction state unknown: commit or roll back to be sure"}
      >
        <span aria-hidden className="w-[7px] h-[7px] rounded-full bg-warn" />
        TX
        <span role="timer" className="q-mono tabular-nums">{open ? fmtClock(age) : "?"}</span>
      </span>
      <span aria-hidden className="w-px bg-warn/40" />
      <button type="button" className="q-tb !h-auto rounded-none max-[1100px]:!px-1.5" aria-disabled={off || undefined} aria-busy={pending === TX_BUSY.commit || undefined} title={why ?? "Commit"} onClick={guarded(off, () => void txAction(tab.id, "commit"))}>
        <BusyIconSwap busy={pending === TX_BUSY.commit} size={14}><Icon name="check" size={14} strokeWidth={2.25} className="text-ok" /></BusyIconSwap>
        Commit
      </button>
      <span aria-hidden className="w-px bg-warn/40" />
      <button type="button" className="q-tb !h-auto rounded-l-none max-[1100px]:!px-1.5" aria-disabled={off || undefined} aria-busy={pending === TX_BUSY.rollback || undefined} title={why ?? "Roll back"} onClick={guarded(off, () => void txAction(tab.id, "rollback"))}>
        <BusyIconSwap busy={pending === TX_BUSY.rollback} size={14}><Icon name="undo" size={14} strokeWidth={2.25} className="text-err" /></BusyIconSwap>
        Rollback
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

/** Comment ▾: click toggles line comments (or inline block comments), Shift+click toggles block comments; the menu holds statement, strip and quick toggles. */
function CommentButton({ tab }: { tab: TabState | undefined }) {
  const engine = useProfiles((s) => s.profiles.find((p) => p.id === tab?.profileId)?.engine);
  const advanceCursor = useSettings((s) => s.commentAdvanceCursor);
  const inlineBlock = useSettings((s) => s.commentInlineBlock);
  const mysqlStyle = useSettings((s) => s.mysqlLineCommentStyle);
  const off = !tab || !!tab.readOnly;
  const why = !tab ? "Open a query first" : "This tab is read-only";
  const toggleKeys = keyOf("editor.toggleComment");
  const faceTitle = off
    ? why
    : `${tip("Toggle line comment", "editor.toggleComment")} · ${tip("Shift+click for block", "editor.blockComment")}`;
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
      face={
        <button
          type="button"
          className="q-tb w-7 !px-0 rounded-r-none text-muted hover:text-fg"
          aria-disabled={off || undefined}
          aria-keyshortcuts={toggleKeys || undefined}
          onMouseDown={(e) => {
            if (e.shiftKey) e.preventDefault();
          }}
          onClick={guarded(off, (e) => runCommand(e.shiftKey ? "editor.blockComment" : "editor.toggleComment"))}
          title={faceTitle}
          aria-label="Toggle line comment"
        >
          <Icon name="comment" />
        </button>
      }
    />
  );
}

export function TopBar() {
  const tab = useActiveTab();
  const query = useRef<HTMLDivElement>(null);
  const app = useRef<HTMLDivElement>(null);
  const queryNav = useRovingToolbar(query);
  const appNav = useRovingToolbar(app);
  return (
    // The left toolbar never shrinks; the search box gives up its width down to icon + key, and below 1024 px to its
    // icon. Below 1100 px the gaps, the launch strip and the transaction group tighten so the bar fits the 960 px
    // minimum window with a transaction open and the Update button showing.
    <div data-focus-region="toolbar" className="q-topbar h-[40px] bg-panel border-b border-line flex items-center justify-between px-3 max-[1100px]:px-2 shrink-0 gap-3 max-[1100px]:gap-1.5">
      <div ref={query} role="toolbar" aria-label="Query" className="flex items-center gap-3 max-[1100px]:gap-1.5 shrink-0 whitespace-nowrap" {...queryNav}>
        <div className="flex items-center gap-1.5 font-bold text-fg text-xs tracking-tight mr-1 max-[1100px]:mr-0">
          <Logo className="w-[18px] h-[18px]" />
          <span className="hidden xl:inline">Querithm</span>
        </div>
        <NavButtons />
        <NewButton />
        <LaunchStrip tab={tab} />
        {/* Plan ▾ and Tx sit 4 px apart, not the toolbar's 12 px: with the caret's slack and Tx's own padding the full gap
            read as an empty hole between two neighbours. */}
        <div className="flex items-center gap-1">
          <PlanButton tab={tab} />
          <TxSlot tab={tab} />
        </div>
      </div>
      <div ref={app} role="toolbar" aria-label="App" className="flex items-center justify-end gap-1 min-w-0" {...appNav}>
        <CommentButton tab={tab} />
        <button
          type="button"
          className="mr-2 max-[1100px]:mr-0 w-[200px] min-[1440px]:w-80 max-[1100px]:w-auto min-w-0 shrink bg-bg border border-line-strong rounded-md pl-2 pr-1 h-[28px] text-[12px] text-muted flex items-center justify-between gap-2 hover:border-accent"
          onClick={() => useUi.getState().setPalette({ mode: "objects" })}
          title={tip("Go to table, proc, or command", "palette.objects")}
          aria-label="Go to table, proc, or command"
          aria-haspopup="dialog"
        >
          <span className="flex items-center gap-1.5 min-w-0">
            <Icon name="search" size={14} strokeWidth={2} />
            <span className="truncate max-[1100px]:hidden">Go to table, proc… (&gt; for commands)</span>
          </span>
          <kbd className="px-1 bg-panel border border-line rounded text-[10px] text-fg q-mono shrink-0 max-[1024px]:hidden">{keyOf("palette.objects")}</kbd>
        </button>
        <button type="button" className="q-tb w-7 !px-0 text-muted hover:text-fg" title={tip("Query history", "view.history")} aria-label="Query history" onClick={() => useUi.getState().openDialog({ kind: "history" })}>
          <Icon name="history" />
        </button>
        <button type="button" className="q-tb w-7 !px-0 text-muted hover:text-fg" title={tip("Settings", "view.settings")} aria-label="Settings" onClick={() => useUi.getState().openDialog({ kind: "settings" })}>
          <Icon name="settings" />
        </button>
        <UpdateButton />
      </div>
      <LiveStatus tab={tab} />
    </div>
  );
}
