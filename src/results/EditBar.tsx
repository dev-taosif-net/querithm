// The edit bar (§12 "Edit mode"): a row of its own below the results toolbar, which stays as it is. Row tools on the left
// near the rows, what comes of them (the counts, Apply, Cancel) on the right; the counts grow into the gap between, so no
// button moves while the user works. The 3 px environment rule closes it, against the grid.
import { useState, useSyncExternalStore, type KeyboardEvent, type MutableRefObject } from "react";
import { BusyButtonContent, BusySpinner, useShowAfter } from "../app/LoadingStatus";
import { Icon, type IconName } from "../app/icons";
import { MenuButton, PanelIconButton, usePanelWidth } from "../app/panelKit";
import { plural } from "../app/plural";
import { displayKeys, eventToShortcut } from "../app/shortcuts";
import { envColor, envLabel, useProfiles } from "../store/profiles";
import { useTabs } from "../store/tabs";
import { toast } from "../store/ui";
import { EDIT_BAR_PX } from "./editBarMotion";
import { applyChanges, duplicateRows, type ReviewFirst } from "./gridEdit";
import type { ArrowResultSet } from "./model";
import type { ResultGridHandle } from "./ResultGrid";
import type { GridStaging } from "./staging";

/** A text button of the edit bar: always in its place; unavailable ones stay focusable and say why (aria-disabled). */
function EditAction({ label, icon, title, disabled, onClick, className = "", minWidth, compact, busy, busyLabel, ...data }: {
  label: string; icon?: IconName; title: string; disabled?: string | false; onClick: () => void; className?: string; minWidth?: number; compact?: boolean; busy?: boolean; busyLabel?: string;
  [k: `data-${string}`]: string | undefined;
}) {
  return (
    <button
      type="button"
      className={`q-btn h-[22px] px-2 shrink-0 justify-center ${className}`}
      style={minWidth ? { minWidth } : undefined}
      aria-disabled={disabled ? true : undefined}
      aria-busy={busy || undefined}
      aria-label={compact && icon ? label : undefined}
      title={disabled || title}
      onClick={() => !disabled && onClick()}
      {...data}
    >
      {icon && <Icon name={icon} size={12} strokeWidth={2} />}
      {busyLabel ? <BusyButtonContent busy={!!busy} label={label} busyLabel={busyLabel} /> : !(compact && icon) && label}
    </button>
  );
}

const Divider = () => <span aria-hidden className="w-px h-4 bg-line shrink-0" />;

/**
 * What is staged, by the room there is: every kind on a wide panel, one total below that, on a narrow one the invalid
 * values alone (they are what stops Apply). The tooltip always has all of it.
 */
function Counts({ staging, problems }: { staging: GridStaging; problems: number }) {
  const width = usePanelWidth();
  const c = staging.counts;
  const kinds = [
    { n: c.updates, word: "changed", tone: "text-warn" },
    { n: c.inserts, word: "new", tone: "text-ok" },
    { n: c.deletes, word: "deleted", tone: "text-err" },
  ].filter((k) => k.n > 0);
  const total = c.updates + c.inserts + c.deletes;
  const invalid = { n: problems, word: "invalid", tone: "text-err" };
  const made = width === "wide" || kinds.length < 2 ? kinds : [{ n: total, word: "changes", tone: "text-warn" }];
  const shown = !problems ? made : width === "narrow" ? [invalid] : [...made, invalid];
  return (
    <span
      className="text-[12px] shrink-0" data-q-edit-counts aria-live="polite"
      title={kinds.length ? [...kinds, ...(problems ? [invalid] : [])].map((k) => `${k.n} ${k.word}`).join(" · ") : undefined}
    >
      {kinds.length ? shown.map((k, i) => <span key={k.word}>{i > 0 && " · "}<span className={k.tone}>{k.n} {k.word}</span></span>)
        : staging.written ? <span className="text-ok">✓ {width === "narrow" ? staging.written : plural(staging.written, "change")} applied</span>
        : <span className="text-muted">No changes</span>}
    </span>
  );
}

export function EditBar({ tabId, executionId, rs, staging, handle, onCancel }: {
  tabId: string; executionId: string; rs: ArrowResultSet; staging: GridStaging; handle: MutableRefObject<ResultGridHandle | null>;
  /** Leave edit mode (asks first when something is staged). */
  onCancel: () => void;
}) {
  useSyncExternalStore(staging.subscribe, staging.getVersion);
  const width = usePanelWidth();
  const narrow = width === "narrow";
  // Review SQL runs inside an Apply (staging.busy); this also covers the moment before applyChanges marks it busy.
  const [reviewing, setReviewing] = useState(false);
  // Only the review's first read (the SQL from the server) says so: the dialog that follows is the user's own wait.
  const [preparing, setPreparing] = useState(false);
  const preparingShown = useShowAfter(preparing);
  const busy = staging.busy || reviewing;
  const profile = useProfiles((s) => s.profiles.find((p) => p.id === useTabs.getState().tabs[tabId]?.profileId));
  const env = profile?.environment;
  // Prod and staging always show the SQL first (the sidecar's ProdWrite guard still decides).
  const reviewFirst = env === "prod" || env === "staging";
  const c = staging.counts;
  const any = staging.hasChanges;
  const problems = any ? staging.problems().length : 0;
  const total = c.updates + c.inserts + c.deletes;
  const selected = () => handle.current?.selectedRefs() ?? [];
  const word = env ? envLabel[env].toUpperCase() : "";
  const table = `${staging.edit.schema}.${staging.edit.table}`;
  const WAIT = "Wait for Apply to finish";
  const loading = rs.complete ? undefined : "Wait for all rows to arrive";
  const insertBlocked = busy ? WAIT : loading ?? (staging.canInsert ? undefined : staging.edit.insertBlockedReason ?? "Rows cannot be added to this table");
  const undoBlocked = busy ? WAIT : staging.canUndo ? undefined : "Nothing to undo";
  const redoBlocked = busy ? WAIT : staging.canRedo ? undefined : "Nothing to redo";
  const applyBlocked = busy ? WAIT
    : staging.outcomeUnknown ? "The last Apply may have been written already — run the query again before applying"
    : !any ? "Nothing to apply"
    : problems > 0 ? `Fix ${plural(problems, "invalid value")} first (marked red)`
    : undefined;
  /**
   * The grid takes the focus first, as it has it for a Ctrl+S: the next edit can be typed at once, not only after a click
   * on a cell. Before the Apply, not after it: a dialog it opens gives the focus back to the grid, and a user who went
   * on to the SQL editor meanwhile is not called back.
   */
  const apply = (review?: ReviewFirst) => {
    handle.current?.focus?.();
    return review ? applyChanges(tabId, executionId, staging, false, review) : applyChanges(tabId, executionId, staging);
  };
  /** The new row comes after the last one, which a longer result has out of sight. */
  const add = () => handle.current?.revealRow?.({ kind: "inserted", index: staging.addRow() });
  const duplicate = () => {
    const rows = selected();
    if (!rows.length) return toast("info", "Select the rows to duplicate first (click a row number).");
    const made = duplicateRows(staging, rows);
    if (made.length) handle.current?.revealRow?.({ kind: "inserted", index: made[0] });
  };
  const remove = () => {
    const rows = selected();
    if (!rows.length) return toast("info", "Select the rows to delete first (click a row number).");
    staging.toggleDelete(rows);
  };
  const revert = () => {
    const rows = selected();
    if (!rows.length) return toast("info", "Select the rows to revert first (click a row number).");
    staging.revert(rows);
  };
  // Ctrl+S on one of the bar's buttons applies, as in the grid (commands.ts leaves it to the bar): never Save.
  const onKeyDown = (e: KeyboardEvent) => {
    if (eventToShortcut(e.nativeEvent) !== "Ctrl+S") return;
    e.preventDefault();
    if (!busy) void apply();
  };
  return (
    <div className="relative z-[2] shrink-0 overflow-hidden" style={{ height: EDIT_BAR_PX }} data-q-edit-bar onKeyDown={onKeyDown}>
      <div className="bg-bg">
        <div role="toolbar" aria-label={`Edit tools for ${table}`} className="h-[28px] px-2 flex items-center gap-1.5 min-w-0 overflow-hidden whitespace-nowrap" data-q-panel-row="edit">
          {env && (
            <span title={`Editing ${table} on ${word}`} className={`h-[18px] px-1.5 rounded flex items-center gap-1 text-[10px] font-bold tracking-wide shrink-0 ${env === "prod" ? "bg-err-solid text-white" : "border border-line-strong text-fg"}`}>
              {env === "prod" && <Icon name="shield" size={10} strokeWidth={2.5} />}
              {word}
            </span>
          )}
          {!narrow && (
            <span className="text-[12px] text-fg truncate min-w-0" title={`Editing ${table}`}>
              {width === "wide" && "Editing "}<b className="q-mono font-semibold">{table}</b>
            </span>
          )}
          {!narrow && <Divider />}
          {/* Fixed order, and a button that is not available stays and says why: the same button is always in the same
              place for repetitive work. A narrow panel has the three that also have keys in the ⋯ menu. */}
          <EditAction icon="plus" label="Row" compact={width !== "wide"} title={displayKeys("Add a row (Alt+Insert)")} disabled={insertBlocked} onClick={add} />
          {!narrow && <EditAction icon="copy" label="Duplicate" compact={width !== "wide"} title={displayKeys("Copy the selected rows as new rows (Ctrl+D)")} disabled={insertBlocked} onClick={duplicate} />}
          <EditAction icon="trash" label="Delete rows" compact={width !== "wide"} title={displayKeys("Mark the selected rows for deletion, or unmark them (Ctrl+Delete)")} disabled={busy ? WAIT : loading} onClick={remove} />
          {!narrow && (
            <>
              <Divider />
              <PanelIconButton icon="undo" label={displayKeys("Undo (Ctrl+Z)")} disabled={undoBlocked} onClick={() => staging.undo()} />
              <PanelIconButton icon="redo" label={displayKeys("Redo (Ctrl+Y)")} disabled={redoBlocked} onClick={() => staging.redo()} />
            </>
          )}
          <MenuButton
            label="More edit actions"
            icon="more"
            disabled={busy ? WAIT : undefined}
            items={() => [
              ...(narrow
                ? [
                    { label: "Undo", hint: displayKeys("Ctrl+Z"), unavailable: undoBlocked, run: () => void staging.undo() },
                    { label: "Redo", hint: displayKeys("Ctrl+Y"), unavailable: redoBlocked, run: () => void staging.redo() },
                  ]
                : []),
              { label: "Set selected cells to NULL", hint: displayKeys("Ctrl+0"), unavailable: busy ? WAIT : loading, run: () => handle.current?.setNull?.() },
              { label: "Duplicate selected rows", hint: narrow ? displayKeys("Ctrl+D") : undefined, unavailable: insertBlocked, run: duplicate },
              { label: "Revert selected rows", unavailable: any ? undefined : "Nothing is staged", run: revert },
              { label: "Discard all", unavailable: any ? undefined : "Nothing is staged", run: () => staging.discardAll() },
              {
                label: "Review SQL",
                unavailable: reviewFirst ? `Apply always shows the SQL on ${word}` : applyBlocked,
                run: () => {
                  setReviewing(true);
                  // The review runs inside the Apply (one in flight per staging): a Ctrl+S meanwhile joins it.
                  void apply({ onReading: setPreparing }).finally(() => {
                    setPreparing(false);
                    setReviewing(false);
                  });
                },
              },
            ]}
          />
          <span className="flex-1" />
          {/* Always mounted and filled when shown, so a screen reader hears it once (as the status bar's busy item). */}
          <span role="status" className="sr-only">{preparingShown ? "Preparing the SQL…" : ""}</span>
          {preparingShown && (
            <span aria-hidden="true" className="text-[12px] text-muted flex items-center gap-1 shrink-0" data-q-review-preparing>
              <BusySpinner />Preparing the SQL…
            </span>
          )}
          <Counts staging={staging} problems={problems} />
          <EditAction
            label={reviewFirst ? `Review & apply to ${word}…` : "Apply"}
            busy={staging.busy}
            busyLabel="Applying…"
            className={reviewFirst && env === "prod" ? "q-btn-danger" : "q-btn-primary"}
            // The longest label sets the width, so "Applying…" never moves the counts.
            minWidth={reviewFirst ? undefined : 74}
            title={`${reviewFirst ? "Shows the SQL, then writes" : "Write"} ${plural(total, "change")} in one transaction (${displayKeys("Ctrl+S")})`}
            disabled={applyBlocked}
            onClick={() => void apply()}
          />
          {/* The one way out, always here: with nothing staged it leaves at once; with changes it asks, then discards. */}
          <EditAction
            label="Cancel" data-q-edit-cancel=""
            title={any ? `Discard the ${plural(total, "staged change")} and leave edit mode…` : "Leave edit mode (back to the read-only grid)"}
            disabled={busy ? WAIT : undefined}
            onClick={onCancel}
          />
        </div>
        {/* The environment's color; its word is in the pill. */}
        <div aria-hidden className="h-[3px]" style={{ background: envColor(profile) }} data-q-env-rule />
      </div>
    </div>
  );
}
