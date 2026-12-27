// The row-limit button beside Run (slice S1 of the two-row top bar, ARCHITECTURE §16): an icon and a number,
// no words, always in quiet colours (owner 2026-12-21: the same look at the default, at a changed value and at No limit).
// Its menu sets the app-wide `settings.maxRows`; Custom… opens a small field, No limit says what it costs. The words are
// in the tooltip and the accessible name.
import { useEffect, useId, useLayoutEffect, useRef, useState, type RefObject } from "react";
import { createPortal } from "react-dom";
import { defaultSettings, useSettings } from "../store/settings";
import { Icon } from "./icons";
import { DropMenu, type MenuEntry } from "./ToolbarMenu";
import { useDismiss } from "./dismiss";
import {
  onRowLimitMenuRequest, parseRowLimit, ROW_LIMIT_MAX, ROW_LIMIT_MEMORY_WARNING, ROW_LIMIT_MIN, ROW_LIMIT_PRESETS, ROW_LIMIT_WARN, rowLimitFace, rowLimitLabel,
} from "./rowLimit";

const fmt = (n: number) => n.toLocaleString("en-US");
const setLimit = (maxRows: number) => useSettings.getState().set({ maxRows });

/** The number field behind Custom…: 1 to 10,000,000 rows, warns above 1,000,000; Enter or Set applies, Esc closes. */
function CustomLimit({ id, anchor, initial, onClose }: { id: string; anchor: RefObject<HTMLElement | null>; initial: number; onClose: (focusBack: boolean) => void }) {
  const box = useRef<HTMLDivElement>(null);
  const field = useRef<HTMLInputElement>(null);
  const [draft, setDraft] = useState(String(initial));
  const [pos, setPos] = useState({ left: 0, top: 0 });
  const n = parseRowLimit(draft);
  const close = (focusBack: boolean) => onClose(focusBack);
  // A press outside closes it as it is and leaves focus to what was pressed; Escape closes it and gives focus back to
  // the button (the escape hook runs first and keeps the plain close from running).
  useDismiss(true, [box, anchor], () => close(false), () => {
    close(true);
    return true;
  });
  useLayoutEffect(() => {
    const r = anchor.current?.getBoundingClientRect();
    const w = box.current?.offsetWidth ?? 0;
    if (r) setPos({ left: Math.max(4, Math.min(r.left, window.innerWidth - w - 4)), top: r.bottom + 4 });
    field.current?.select();
    field.current?.focus();
  }, [anchor]);
  const apply = () => {
    if (n === null) return;
    setLimit(n);
    close(true);
  };
  return createPortal(
    <div
      ref={box}
      id={id}
      role="dialog"
      aria-label="Custom row limit"
      className="q-popover-in fixed z-50 bg-raised border border-line rounded-lg shadow-2xl p-3 w-[280px] text-[12px] flex flex-col gap-2"
      style={pos}
      // Tab out of it closes it: it never stays open behind the focus.
      onBlur={(e) => {
        // The button itself is left to its own click (it closes this).
        const to = e.relatedTarget as Node | null;
        if (to && !box.current?.contains(to) && !anchor.current?.contains(to)) close(false);
      }}
    >
      <label htmlFor={`${id}-n`} className="text-fg font-semibold">Rows read per result set</label>
      <span className="flex items-center gap-1.5">
        <input
          ref={field}
          id={`${id}-n`}
          type="text"
          inputMode="numeric"
          className={`q-input h-7 px-2 w-[140px] text-right tabular-nums ${n === null ? "!border-err" : ""}`}
          value={draft}
          aria-invalid={n === null || undefined}
          aria-describedby={[n === null ? `${id}-err` : "", n !== null && n > ROW_LIMIT_WARN ? `${id}-warn` : ""].filter(Boolean).join(" ") || undefined}
          onChange={(e) => setDraft(e.target.value)}
          onKeyDown={(e) => {
            if (e.key === "Enter") {
              e.preventDefault();
              apply();
            }
          }}
        />
        <span className="text-muted">rows</span>
      </span>
      {n === null && (
        <p id={`${id}-err`} className="text-err text-[11px]">
          Enter a whole number from {fmt(ROW_LIMIT_MIN)} to {fmt(ROW_LIMIT_MAX)}.
        </p>
      )}
      {n !== null && n > ROW_LIMIT_WARN && (
        <p id={`${id}-warn`} className="text-warn text-[11px] leading-snug">
          {ROW_LIMIT_MEMORY_WARNING}
        </p>
      )}
      <span className="flex justify-end gap-2 pt-1">
        <button type="button" className="q-btn" onClick={() => close(true)}>Cancel</button>
        <button type="button" className="q-btn q-btn-primary" aria-disabled={n === null || undefined} onClick={apply}>Set</button>
      </span>
    </div>,
    document.body,
  );
}

export function RowLimitChip() {
  const maxRows = useSettings((s) => s.maxRows);
  const [open, setOpen] = useState(false);
  const [custom, setCustom] = useState(false);
  const button = useRef<HTMLButtonElement>(null);
  const customId = useId();
  // The palette's "Row limit…" and Settings search open this menu.
  // With Custom… already open, it stays (a number being typed is kept) and takes the focus.
  const customOpen = useRef(false);
  customOpen.current = custom;
  useEffect(() => onRowLimitMenuRequest(() => {
    if (customOpen.current) document.querySelector<HTMLInputElement>('[role="dialog"][aria-label="Custom row limit"] input')?.focus();
    else setOpen(true);
  }), []);
  const label = rowLimitLabel(maxRows);
  const preset = (ROW_LIMIT_PRESETS as readonly number[]).includes(maxRows);
  const items = (): MenuEntry[] => [
    ...ROW_LIMIT_PRESETS.map((n): MenuEntry => ({
      label: `${fmt(n)} rows`, detail: n === defaultSettings.maxRows ? "default" : undefined, checked: maxRows === n, radio: true, run: () => setLimit(n),
    })),
    "sep",
    { label: "Custom…", detail: maxRows > 0 && !preset ? `${fmt(maxRows)} rows` : undefined, checked: maxRows > 0 && !preset, radio: true, run: () => setCustom(true) },
    { label: "No limit", checked: maxRows === 0, radio: true, note: ROW_LIMIT_MEMORY_WARNING, run: () => setLimit(0) },
  ];
  return (
    <>
      <button
        ref={button}
        type="button"
        data-q-row-limit=""
        className="q-tb !h-[28px] !px-1.5 !gap-1 border border-line text-fg shrink-0"
        title={label}
        aria-label={label}
        aria-haspopup="menu"
        aria-expanded={open || custom}
        aria-controls={custom ? customId : undefined}
        // A press while Custom… is open closes it (the button counts as inside it), never opens the menu over it.
        onClick={() => (custom ? setCustom(false) : setOpen((o) => !o))}
        onKeyDown={(e) => {
          if (e.key === "ArrowDown") {
            e.preventDefault();
            setOpen(true);
          }
        }}
      >
        <Icon name="rowLimit" size={14} className="text-muted" />
        <span className="text-[12px] tabular-nums">{rowLimitFace(maxRows)}</span>
        <Icon name="chevron" size={12} strokeWidth={2.25} className="text-muted" />
      </button>
      {open && <DropMenu anchor={button} label="Rows read per result set" header="Rows read per result set" items={items()} onClose={() => setOpen(false)} />}
      {custom && (
        <CustomLimit
          id={customId}
          anchor={button}
          initial={maxRows > 0 ? maxRows : defaultSettings.maxRows}
          onClose={(focusBack) => {
            setCustom(false);
            if (focusBack) button.current?.focus();
          }}
        />
      )}
    </>
  );
}
