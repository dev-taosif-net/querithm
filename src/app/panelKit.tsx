// Building blocks every bottom-panel view shares (§12 bottom panel): one row height, one footer, one way to fold the
// row at narrow widths, segmented controls, menu buttons and the statement chips. Sizes come from here only, so the
// views cannot drift apart again (28/30/32 px rows before the redesign).
import { createContext, memo, useCallback, useContext, useLayoutEffect, useRef, useState, type KeyboardEvent, type MouseEvent, type ReactNode, type RefObject } from "react";
import { flushSync } from "react-dom";
import { DropMenu, type MenuEntry } from "./ToolbarMenu";
import { Icon, type IconName } from "./icons";
import { useLedgerStrip } from "./ledgerStrip";

/** wide ≥ 1100 px: ledger and tools share one row while the chips fit (PanelRow) · mid ≥ 760 px: each gets a row ·
 *  narrow: the ledger folds to one chip. */
export type PanelWidth = "wide" | "mid" | "narrow";
export const PANEL_WIDE = 1100;
export const PANEL_MID = 760;

export const widthBucket = (px: number): PanelWidth => (px >= PANEL_WIDE ? "wide" : px >= PANEL_MID ? "mid" : "narrow");

export const PanelWidthContext = createContext<PanelWidth>("wide");
export const usePanelWidth = () => useContext(PanelWidthContext);

/**
 * The panel's width bucket, measured by a ResizeObserver: it re-renders only when the bucket changes (a resize that
 * stays in the bucket costs nothing), never per frame or per batch. Layout reflows with the same DOM in every bucket,
 * so the Tab order never depends on the width.
 */
export function useWidthBucket(ref: RefObject<HTMLElement | null>): PanelWidth {
  const [bucket, setBucket] = useState<PanelWidth>("wide");
  useLayoutEffect(() => {
    const el = ref.current;
    if (!el || typeof ResizeObserver === "undefined") return;
    const measure = (w: number) => w > 0 && setBucket(widthBucket(w));
    measure(el.getBoundingClientRect().width);
    const ro = new ResizeObserver((entries) => measure(entries[0].contentRect.width));
    ro.observe(el);
    return () => ro.disconnect();
  }, [ref]);
  return bucket;
}

/** Room the chips must leave to spare before a split wide row goes back to one: a width at the border does not flicker. */
export const SPLIT_SPARE = 24;
/** The row's padding (px-2), the gap between the ledger and the tools (gap-1.5), and the one before "≡ N" (gap-1). */
const ROW_PAD = 16;
const TOOLS_GAP = 6;
const LIST_GAP = 4;
/** An element's width with its fraction: rounded widths added up missed 1 to 2 px at 125 % and 150 % scale, and cut the last chip. */
const widthOf = (el: HTMLElement) => el.getBoundingClientRect().width || el.offsetWidth;

/**
 * The wide row's split (chips overflow D2): two rows when the chips and "≡" need more than the row has beside the tools,
 * one row again only when they fit with `SPLIT_SPARE` px to spare and the decision is free: a new run (a new tablist), a
 * panel resize or dock change (a new width). Within a run the chips only grow, so the row splits at most once and never
 * goes back while rows stream or the tools change with the selected set. 1 px of slack for 125 % / 150 % scale.
 */
export function decideSplit(split: boolean, need: number, room: number, free: boolean): boolean {
  if (need > room + 1) return true;
  if (split && free && need + SPLIT_SPARE <= room) return false;
  return split;
}

/**
 * Measures the row for `decideSplit` while `on` (wide and mid: mid always draws two rows, but its measures keep the
 * tools' width for edit mode): one ResizeObserver on the row, the ledger's tablist (it grows as chips arrive and their
 * counts grow) and the tools. A notification reads a few widths the browser has just laid out (no forced layout, nothing
 * per batch beyond that) and re-renders the row only when the split flips; the ledger and the tools themselves do not
 * re-render. In edit mode (`fill`) the tools fill their row, so their natural width cannot be read: the last width the
 * normal tools had stands in for it (none yet: nothing is decided).
 */
function useWideSplit(on: boolean, fill: boolean, box: RefObject<HTMLElement | null>, toolsBox: RefObject<HTMLElement | null>, width: PanelWidth): boolean {
  const [split, setSplitState] = useState(false);
  const shown = useRef(false);
  const filling = useRef(fill);
  filling.current = fill;
  const toolsWidth = useRef(0);
  const seen = useRef<{ list: Element | null; room: number } | null>(null);
  const watch = useRef<{ ro?: ResizeObserver; targets: (Element | null)[]; chips: number } | null>(null);
  const tablistOf = (b: HTMLElement | null) => b?.querySelector("[data-q-ledger] [role=tablist]") ?? null;
  const measure = useCallback(() => {
    const b = box.current;
    const t = toolsBox.current;
    if (!b || !t) return;
    const room = (b.getBoundingClientRect().width || b.clientWidth) - ROW_PAD;
    // Hidden (a background tab, a collapsed panel): nothing to decide; measured again when the width comes back.
    if (room <= 0) return;
    const list = tablistOf(b) as HTMLElement | null;
    // "≡ N" sits beside the strip, after up to 500 chips: looked up among the ledger's own children, not the whole tree.
    const more = list?.closest("[data-q-ledger]")?.querySelector<HTMLElement>(":scope > [data-q-ledger-list]");
    if (!filling.current) toolsWidth.current = t.scrollWidth > t.offsetWidth ? t.scrollWidth : widthOf(t);
    if (!toolsWidth.current) return;
    // The tablist is `w-max`: its width is every chip's, in one row or two. The error pin is left out: it shows only
    // while chips are out of view, which is what a split ends.
    // Staged edits lock the ledger into one chip that says why (no tablist): that chip's width.
    const locked = list ? null : b.querySelector<HTMLElement>("[data-q-ledger-locked]");
    const first = list ?? locked;
    const need = (first ? widthOf(first) : 0) + (more ? LIST_GAP + widthOf(more) : 0) + TOOLS_GAP + toolsWidth.current;
    const last = seen.current;
    // A new tablist is a new run, except in edit mode, where the ledger locks and unlocks within the same run (the row
    // would jump under the cell just edited).
    const free = !last || (last.list !== list && !filling.current) || Math.abs(last.room - room) >= 1;
    seen.current = { list, room };
    const next = decideSplit(shown.current, need, room, free);
    if (next === shown.current) return;
    shown.current = next;
    setSplitState(next);
  }, [box, toolsBox]);
  // Observe the row, its tablist and its tools; true when one of them is a new element (a new run keys the ledger anew)
  // or, on one row, chips came: measured with the render that brings them, no frame shows them cut before the split.
  const track = useCallback(() => {
    const w = watch.current;
    if (!w) return false;
    const targets = [box.current, toolsBox.current, tablistOf(box.current)];
    const chips = targets[2]?.childElementCount ?? 0;
    const more = chips > w.chips && !shown.current;
    w.chips = chips;
    if (targets.every((el, i) => el === w.targets[i])) return more;
    for (const el of w.targets) if (el) w.ro?.unobserve(el);
    for (const el of targets) if (el) w.ro?.observe(el);
    w.targets = targets;
    return true;
  }, [box, toolsBox]);
  useLayoutEffect(() => {
    if (!on) return;
    const ro = typeof ResizeObserver === "undefined" ? undefined : new ResizeObserver(() => measure());
    watch.current = { ro, targets: [], chips: 0 };
    track();
    measure();
    return () => {
      ro?.disconnect();
      watch.current = null;
    };
  }, [on, measure, track]);
  // The tools of another width bucket (their labels come and go with it), before that frame is painted.
  useLayoutEffect(() => {
    if (on) measure();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [width]);
  // After every render of the row (a batch re-renders the panel): only new chips, a new tablist or tools box is measured here.
  useLayoutEffect(() => {
    if (on && track()) measure();
  });
  return split;
}

/** The ledger + tools row: one 28 px row when wide and the chips fit beside the tools, two (ledger, then tools) below
 *  1100 px or when they do not (measured, `useWideSplit`); never wraps (the tools' overflow goes into ⋯ menus, the chips
 *  scroll inside their own strip). The same elements in every layout, so a split never remounts the ledger or the tools
 *  (focus, the strip's scroll and a half-typed filter stay).
 *  It clips what overflows it, so a popup opened from inside must render outside it (DropMenu, or a portal to the body
 *  with fixed position): `openRowPopups` in the panel tests and the smoke's popup-clipped audit check that.
 *  `keepTools`: the other chips have tools and the selected one (an error) has none: their row stays, empty, so that
 *  choosing it does not move everything below up by a row and down again. */
export function PanelRow({ ledger, tools, label, fill, keepTools }: { ledger?: ReactNode; tools?: ReactNode; label: string; fill?: boolean; keepTools?: boolean }) {
  const width = usePanelWidth();
  const box = useRef<HTMLDivElement>(null);
  const toolsBox = useRef<HTMLDivElement>(null);
  const both = !!ledger && !!tools;
  const wideSplit = useWideSplit(width !== "narrow" && both, !!fill, box, toolsBox, width);
  const split = (both || (!!ledger && !!keepTools)) && (width === "mid" || (width === "wide" && wideSplit));
  const row = "h-[28px] px-2 flex items-center gap-1.5 border-b border-line shrink-0 min-w-0 overflow-hidden whitespace-nowrap";
  return (
    <div ref={box} className={split ? "flex flex-col shrink-0 min-w-0" : row} data-q-panel-box data-q-panel-row={split ? undefined : "both"}>
      {ledger && <div className={split ? row : "flex items-center min-w-0"} data-q-panel-row={split ? "ledger" : undefined}>{ledger}</div>}
      {tools && (
        // On one row the tools keep their width and the chips give way (they scroll in the ledger's strip, which keeps the
        // selected chip in view): 500 result sets must not push Export or the layout switch off the row.
        <div
          className={split ? row : `${fill ? "flex-1 min-w-0" : "ml-auto shrink-0"} flex items-center`}
          role="toolbar"
          aria-label={label}
          data-q-panel-row={split ? "tools" : undefined}
        >
          <div ref={toolsBox} className={`${fill ? "flex-1 min-w-0" : split ? "ml-auto min-w-0" : ""} flex items-center gap-1.5`} data-q-panel-tools>
            {tools}
          </div>
        </div>
      )}
      {!tools && split && <div className={row} aria-hidden="true" data-q-panel-row="tools" />}
    </div>
  );
}

/** The 22 px footer: the selected item's state on the left, its numbers on the right. */
export function PanelFooter({ left, right }: { left?: ReactNode; right?: ReactNode }) {
  return (
    <div className="h-[22px] px-2 border-t border-line bg-panel flex items-center justify-between gap-3 text-[11px] text-muted shrink-0 whitespace-nowrap overflow-hidden" data-q-panel-footer>
      <div className="flex items-center gap-2 min-w-0 truncate">{left}</div>
      <div className="flex items-center gap-2 min-w-0">{right}</div>
    </div>
  );
}

export interface SegOption<T extends string> {
  value: T;
  label: string;
  icon?: IconName;
  /** Shown but not chosen: why it is unavailable (the option keeps its place). */
  unavailable?: string;
  title?: string;
}

/** A segmented control: a group of toggle buttons, one pressed. Icons only when `compact`, the name stays spoken. */
export function Seg<T extends string>({ label, value, options, onChange, compact }: {
  label: string; value: T; options: SegOption<T>[]; onChange: (v: T) => void; compact?: boolean;
}) {
  return (
    <div role="group" aria-label={label} className="flex items-stretch h-[22px] rounded border border-line-strong overflow-hidden shrink-0">
      {options.map((o, i) => {
        const on = o.value === value;
        return (
          <button
            key={o.value}
            type="button"
            aria-pressed={on}
            aria-label={compact ? o.label : undefined}
            title={o.unavailable ?? o.title ?? (compact ? o.label : undefined)}
            className={`px-2 text-[11px] flex items-center gap-1 ${i ? "border-l border-line" : ""} ${on ? (o.unavailable ? "bg-raised text-fg font-semibold" : "bg-accent-solid text-accent-fg font-semibold") : o.unavailable ? "text-muted hover:bg-ghost-hover" : "text-fg hover:bg-ghost-hover"}`}
            onClick={() => !on && onChange(o.value)}
          >
            {o.unavailable ? <Icon name="unavailable" size={12} strokeWidth={2} /> : o.icon && <Icon name={o.icon} size={12} strokeWidth={2} />}
            {!compact && o.label}
          </button>
        );
      })}
    </div>
  );
}

/** A button that opens a menu under itself. */
export function MenuButton({ label, title, icon, items, className = "", children, disabled }: {
  label: string; title?: string; icon?: IconName; items: () => MenuEntry[]; className?: string; children?: ReactNode; disabled?: string;
}) {
  const [open, setOpen] = useState(false);
  const ref = useRef<HTMLButtonElement>(null);
  return (
    <>
      <button
        ref={ref}
        type="button"
        className={`q-btn h-[22px] px-2 shrink-0 ${className}`}
        aria-haspopup="menu"
        aria-expanded={open}
        aria-label={children ? undefined : label}
        aria-disabled={disabled ? true : undefined}
        title={disabled ?? title ?? label}
        onClick={() => !disabled && setOpen((o) => !o)}
      >
        {icon && <Icon name={icon} size={13} strokeWidth={2} />}
        {children}
        {children && <Icon name="chevron" size={11} strokeWidth={2} />}
      </button>
      {open && <DropMenu anchor={ref} label={label} items={items()} onClose={() => setOpen(false)} />}
    </>
  );
}

/** A face button and its ▾ menu as two real buttons (Copy ▾, Copy all ▾, Copy XML ▾). */
export function SplitButton({ face, onFace, title, icon, menuLabel, items, compact }: {
  face: string; onFace: () => void; title?: string; icon?: IconName; menuLabel: string; items: () => MenuEntry[]; compact?: boolean;
}) {
  const [open, setOpen] = useState(false);
  const caret = useRef<HTMLButtonElement>(null);
  return (
    <div className="flex items-stretch shrink-0">
      <button type="button" className="q-btn h-[22px] px-2 rounded-r-none" title={title ?? face} aria-label={compact ? face : undefined} onClick={onFace}>
        {icon && <Icon name={icon} size={13} strokeWidth={2} />}
        {!compact && face}
      </button>
      <button
        ref={caret}
        type="button"
        className="q-btn h-[22px] !px-1 rounded-l-none border-l-0"
        aria-haspopup="menu"
        aria-expanded={open}
        aria-label={menuLabel}
        title={menuLabel}
        onClick={() => setOpen((o) => !o)}
      >
        <Icon name="chevron" size={11} strokeWidth={2} />
      </button>
      {open && <DropMenu anchor={caret} label={menuLabel} items={items()} onClose={() => setOpen(false)} />}
    </div>
  );
}

/** A 24 px icon button in the panel's chrome (header actions, edit undo/redo). */
export function PanelIconButton({ icon, label, onClick, pressed, disabled }: {
  icon: IconName; label: string; onClick: () => void; pressed?: boolean; disabled?: string;
}) {
  return (
    <button
      type="button"
      className="q-icon-btn shrink-0"
      aria-label={label}
      aria-pressed={pressed}
      aria-disabled={disabled ? true : undefined}
      title={disabled ?? label}
      onClick={() => !disabled && onClick()}
    >
      <Icon name={icon} size={14} strokeWidth={2} />
    </button>
  );
}

/** One ledger chip as drawn: number, glyph, text, muted detail and an optional signed change. */
export interface ChipModel {
  key: string;
  n: string;
  icon: IconName;
  text: string;
  meta?: string;
  /** "+4" / "−3": the change since the previous run; the sign carries it, not the color. */
  delta?: string;
  error?: boolean;
  /** The chip's spoken name ("Result set 1, 1,234 rows"). */
  aria: string;
  title?: string;
}

const fmt = new Intl.NumberFormat();

/**
 * The list of every chip, as the "≡ N" button and the narrow fold open it: `n · text`, the chip's detail, "Error" on an
 * error chip whose text does not say so and "compared" on the compared one, a check on the selected one. A pick only
 * selects (a menu pick has no Ctrl state: Compare stays on the chip, its menu and the palette). A ledger that draws only
 * a part of its chips (`drawn`) lists that part, and the others as groups; a pick on a group goes to its first chip.
 */
export function ledgerListItems(chips: readonly ChipModel[], selected: string | undefined, compared: string | undefined, pick: (key: string, index: number) => void, drawn = { from: 0, to: chips.length }): MenuEntry[] {
  const all = fmt.format(chips.length);
  const groups = (from: number, to: number): MenuEntry[] => {
    const out: MenuEntry[] = [];
    for (let i = from; i < to; i += CHIPS_DRAWN) {
      const last = Math.min(to, i + CHIPS_DRAWN);
      out.push({ label: `${fmt.format(i + 1)} to ${fmt.format(last)} of ${all}`, detail: "go to the first of them", run: () => pick(chips[i].key, i) });
    }
    return out;
  };
  return [
    ...groups(0, drawn.from),
    ...chips.slice(drawn.from, drawn.to).map((c, n): MenuEntry => {
      const detail = [c.meta, c.error && !/^error\b/i.test(c.text) ? "Error" : undefined, c.key === compared ? "compared" : undefined].filter(Boolean).join(" · ");
      return { label: `${c.n} · ${c.text}`, detail: detail || undefined, title: c.title, checked: c.key === selected, radio: true, run: () => pick(c.key, drawn.from + n) };
    }),
    ...groups(drawn.to, chips.length),
  ];
}

/**
 * A ledger of more chips than CHIPS_ALL draws CHIPS_DRAWN of them, the ones around the view, and moves on as the strip
 * scrolls or another chip is selected. 20,000 result sets were 200,000 elements, drawn again with every change
 * (performance stress 2026-12-25); up to CHIPS_ALL every chip is drawn (§14 #37ledger measures 500).
 */
export const CHIPS_ALL = 500;
export const CHIPS_DRAWN = 200;

/**
 * The statement ledger (§12 bottom panel): a tablist of chips, one Tab stop, ←/→/Home/End move and select. Ctrl+click
 * (or the chip's menu: Shift+F10, the context-menu key or a right-click) offers the chip's extra actions such as
 * Compare. The chips scroll sideways in a strip (no scrollbar; the wheel scrolls it, edge fades show a cut chip) that
 * always keeps the selected chip in view, however it was selected (ledgerStrip.ts). After the strip, outside the
 * tablist: "≡ N", which counts the chips out of view and lists every chip (then `listFooter`), and, while error chips
 * are out of view, a red pin that shows the first of them, so an error never leaves the screen. Below 760 px it folds
 * into one chip that opens the same list, with the first error chip pinned beside it. While `locked` (staged edits) the
 * chips say why and do nothing. A ledger of more than CHIPS_ALL chips draws only a part. Callers key it by run (`key={executionId}`): a new run gets a new strip, at its start.
 */
export function Chips({ label, chips, selected, compared, onSelect, menuFor, locked, listFooter, pageScrolls }: {
  label: string;
  chips: ChipModel[];
  selected?: string;
  /** The chip shown in the second pane of a comparison. */
  compared?: string;
  onSelect: (key: string, e: { ctrl: boolean }) => void;
  menuFor?: (key: string) => MenuEntry[];
  locked?: string;
  /** Entries after every chip in the list, past a separator (Results: "Show all, stacked"). */
  listFooter?: MenuEntry[];
  /** The strip stands in a page that scrolls (a notebook): the wheel stays the page's. */
  pageScrolls?: boolean;
}) {
  const width = usePanelWidth();
  const [menu, setMenu] = useState<{ key: string; at?: { x: number; y: number } } | null>(null);
  const refs = useRef<Record<string, HTMLButtonElement | null>>({});
  const listBtn = useRef<HTMLButtonElement>(null);
  const [listOpen, setListOpen] = useState(false);
  const scroller = useRef<HTMLDivElement>(null);
  const frame = useRef<HTMLDivElement>(null);
  const tablist = useRef<HTMLDivElement>(null);
  let curIndex = chips.findIndex((c) => c.key === selected);
  if (curIndex < 0) curIndex = 0;
  const errors: number[] = [];
  let comparedIndex = -1;
  chips.forEach((c, i) => {
    if (c.error) errors.push(i);
    if (c.key === compared) comparedIndex = i;
  });
  const many = chips.length > CHIPS_ALL;
  const drawFrom = (at: number) => Math.max(0, Math.min(chips.length - CHIPS_DRAWN, at - CHIPS_DRAWN / 2));
  const stripOn = !!chips.length && !locked && width !== "narrow";
  // The first chip drawn, and the selection it was chosen for; the strip was drawn then or not (locked, narrow).
  const [part, setPart] = useState<{ from: number; sel?: string; on?: boolean }>({ from: 0 });
  const inView = useRef<number | undefined>(undefined);
  const lastSel = useRef<string | undefined>(undefined);
  let from = many ? Math.min(part.from, chips.length - CHIPS_DRAWN) : 0;
  const selKey = chips[curIndex]?.key;
  if (many && (part.sel !== selKey || part.on !== stripOn)) {
    // The first draw as a part when only the number of chips grew: the chips around what the strip shows. Else (selected
    // elsewhere: Alt+PageDown, F4, the palette; or the strip is set up again) the selected one is among the drawn.
    if (part.sel === undefined && inView.current !== undefined && lastSel.current === selKey) from = drawFrom(inView.current);
    else if (curIndex < from || curIndex >= from + CHIPS_DRAWN) from = drawFrom(curIndex);
    setPart({ from, sel: selKey, on: stripOn });
  }
  const to = many ? from + CHIPS_DRAWN : chips.length;
  /** Draws the chips around chip `i` unless it is drawn, at once: the caller focuses or reveals it next. */
  const bring = (i: number) => {
    if (many && (i < from || i >= to)) flushSync(() => setPart({ from: drawFrom(i), sel: selKey, on: stripOn }));
  };
  const { fit, reveal } = useLedgerStrip({
    on: stripOn,
    scroller, frame, tablist,
    count: chips.length,
    selectedKey: chips[curIndex]?.key,
    selectedIndex: curIndex,
    errors,
    compared: comparedIndex,
    wheel: !pageScrolls,
    from,
    inView,
    onEdge: (i) => {
      const next = drawFrom(i);
      if (many && next !== from) setPart({ from: next, sel: selKey, on: stripOn });
    },
  });
  // A list left open while it cannot be drawn (a new run empties the ledger, edits lock it) must not pop up again later.
  if (listOpen && (locked || chips.length < (width === "narrow" ? 1 : 2))) setListOpen(false);
  // The Tab stop: the selected chip, or, scrolled so far away that it is not drawn, one in the middle of the drawn ones.
  const stop = curIndex >= from && curIndex < to ? curIndex : from + CHIPS_DRAWN / 2;
  // A chip with the focus that is drawn no more hands it to the Tab stop: the keyboard stays in the ledger.
  const focused = useRef(false);
  const stopKey = chips[stop]?.key;
  // The same for the error pin: when it goes while it has the focus (the strip got wider, or was scrolled to the error),
  // the list button beside it takes over.
  const pinFocused = useRef(false);
  useLayoutEffect(() => void (lastSel.current = selKey));
  useLayoutEffect(() => {
    if (focused.current && document.activeElement === document.body) refs.current[stopKey]?.focus({ preventScroll: true });
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [from, many]);
  // From the last measure: until the next one (a frame at most) the chips may have changed under it.
  const pinned = stripOn && fit.hiddenErrors > 0 && fit.firstHiddenError != null && chips[fit.firstHiddenError]?.error ? chips[fit.firstHiddenError] : undefined;
  const pinShown = !!pinned;
  useLayoutEffect(() => {
    if (pinShown || !pinFocused.current) return;
    pinFocused.current = false;
    if (document.activeElement === document.body) listBtn.current?.focus({ preventScroll: true });
  }, [pinShown]);
  // What a chip does, as this render knows it: the chips themselves are drawn again only when they change.
  const acts = useRef<ChipActs>(null!);
  const chipActs = useRef<ChipActs>({
    ref: (key, el) => { if (el) refs.current[key] = el; else delete refs.current[key]; },
    click: (e, key) => acts.current.click(e, key),
    move: (e, i) => acts.current.move(e, i),
    menu: (e, key) => acts.current.menu(e, key),
  }).current;
  if (!chips.length) return null;
  const cur = chips[curIndex];
  /** Select and reveal from the list or the pin; focus goes to the chip (the menu item or the pin is about to go). */
  const pick = (key: string, i: number) => {
    bring(i);
    reveal(i);
    refs.current[key]?.focus({ preventScroll: true });
    onSelect(key, { ctrl: false });
  };
  const list = () => {
    const items = ledgerListItems(chips, cur.key, compared, pick, { from, to });
    return listFooter?.length ? [...items, "sep" as const, ...listFooter] : items;
  };

  if (locked) {
    return (
      <span className="flex items-center gap-1.5 h-[22px] px-2 rounded border border-line text-[12px] text-muted shrink-0" title={locked} data-q-ledger-locked>
        <Icon name="lock" size={12} strokeWidth={2} />
        {cur.text}
      </span>
    );
  }

  if (width === "narrow") {
    const firstError = chips.find((c) => c.error && c.key !== cur.key);
    return (
      <div className="flex items-center gap-1 min-w-0" data-q-ledger>
        <button
          ref={listBtn}
          type="button"
          className="flex items-center gap-1.5 h-[22px] pl-1 pr-1.5 rounded border border-accent bg-row-sel text-[12px] font-semibold text-fg min-w-0"
          aria-haspopup="menu"
          aria-expanded={listOpen}
          aria-label={`${label}: ${cur.aria}. ${chips.length} in all`}
          onClick={() => setListOpen((o) => !o)}
        >
          <ChipBadge chip={cur} on />
          <span className="truncate">{chips.length > 1 ? `${chips.indexOf(cur) + 1} of ${chips.length} · ` : ""}{cur.text}</span>
          <Icon name="chevron" size={11} strokeWidth={2} />
        </button>
        {firstError && (
          <button type="button" className="flex items-center gap-1 h-[22px] px-1.5 rounded border border-err/60 text-err text-[12px] shrink-0" aria-label={firstError.aria} title={firstError.title ?? firstError.aria} onClick={() => onSelect(firstError.key, { ctrl: false })}>
            <Icon name="errorCircle" size={12} strokeWidth={2} />
            {chips.filter((c) => c.error).length}
          </button>
        )}
        {listOpen && (
          <DropMenu
            anchor={listBtn}
            label={label}
            items={list()}
            onClose={() => setListOpen(false)}
          />
        )}
      </div>
    );
  }

  const move = (e: KeyboardEvent, i: number) => {
    const to = e.key === "ArrowRight" ? i + 1 : e.key === "ArrowLeft" ? i - 1 : e.key === "Home" ? 0 : e.key === "End" ? chips.length - 1 : null;
    if (e.key === "ContextMenu" || (e.key === "F10" && e.shiftKey)) {
      e.preventDefault();
      if (menuFor) setMenu({ key: chips[i].key });
      return;
    }
    if (to == null) return;
    e.preventDefault();
    const at = Math.max(0, Math.min(chips.length - 1, to));
    const c = chips[at];
    bring(at);
    // Without preventScroll the browser would scroll the panel row too (it clips) and push the tools off.
    refs.current[c.key]?.focus({ preventScroll: true });
    reveal(at);
    onSelect(c.key, { ctrl: false });
  };
  acts.current = {
    ...chipActs,
    click: (e, key) => onSelect(key, { ctrl: e.ctrlKey || e.metaKey }),
    move,
    menu: (e, key) => {
      if (!menuFor) return;
      e.preventDefault();
      setMenu({ key, at: { x: e.clientX, y: e.clientY } });
    },
  };

  // The strip (S1): the chips scroll sideways inside `q-ledger-scroller` (no scrollbar; the wheel scrolls it), the frame
  // draws the edge fades, and the selected chip is kept in view (ledgerStrip.ts). Then the list and the error pin (S2).
  const listName = label.toLowerCase();
  const listLabel = fit.hidden
    ? `${fit.hidden} of ${chips.length} ${listName} out of view${fit.comparedHidden ? ", the compared one among them" : ""}`
    : `All ${listName}`;
  const pinLabel = pinned && `${fit.hiddenErrors} ${fit.hiddenErrors === 1 ? "error" : "errors"} out of view: show ${pinned.aria}`;
  return (
    <div className="flex items-center gap-1 min-w-0" data-q-ledger>
      <div ref={frame} className="q-ledger-frame">
        <div ref={scroller} className="q-ledger-scroller">
          <div ref={tablist} role="tablist" aria-label={label} className="flex items-center gap-1 w-max" onFocus={() => void (focused.current = true)} onBlur={() => void (focused.current = false)}>
            {(many ? chips.slice(from, to) : chips).map((c, n) => {
              const i = from + n;
              return <Chip key={c.key} chip={c} index={i} of={many ? chips.length : undefined} on={c.key === cur.key} compared={c.key === compared} stop={i === stop} acts={chipActs} />;
            })}
          </div>
        </div>
      </div>
      {chips.length > 1 && (
        <button
          ref={listBtn}
          type="button"
          className="flex items-center justify-center gap-1 h-[22px] min-w-[44px] px-1.5 rounded border border-line text-[11px] text-muted hover:bg-hover hover:text-fg tabular-nums shrink-0 data-[hidden]:text-fg"
          data-q-ledger-list
          data-hidden={fit.hidden ? "" : undefined}
          aria-haspopup="menu"
          aria-expanded={listOpen}
          aria-label={listLabel}
          title={listLabel}
          onClick={() => setListOpen((o) => !o)}
        >
          <Icon name="list" size={12} strokeWidth={2.2} />
          {fit.hidden > 0 && <span>{fit.hidden}</span>}
        </button>
      )}
      {pinned && (
        <button
          type="button"
          className="flex items-center gap-1 h-[22px] px-1.5 rounded border border-err/60 text-err text-[12px] tabular-nums shrink-0 hover:bg-err/(--q-err-row-alpha)"
          data-q-ledger-err
          onFocus={() => void (pinFocused.current = true)}
          onBlur={() => void (pinFocused.current = false)}
          aria-label={pinLabel}
          title={pinned.title ? `${pinLabel}\n\n${pinned.title}` : pinLabel}
          onClick={() => pick(pinned.key, fit.firstHiddenError!)}
        >
          <Icon name="errorCircle" size={12} strokeWidth={2} />
          {fit.hiddenErrors}
        </button>
      )}
      {listOpen && chips.length > 1 && <DropMenu anchor={listBtn} label={label} items={list()} onClose={() => setListOpen(false)} />}
      {menu && menuFor && (
        <DropMenu
          anchor={{ current: refs.current[menu.key] ?? null }}
          at={menu.at}
          label={`${chips.find((c) => c.key === menu.key)?.aria ?? ""}: actions`}
          items={menuFor(menu.key)}
          onClose={() => setMenu(null)}
        />
      )}
    </div>
  );
}

interface ChipActs {
  ref: (key: string, el: HTMLButtonElement | null) => void;
  click: (e: MouseEvent, key: string) => void;
  move: (e: KeyboardEvent, i: number) => void;
  menu: (e: MouseEvent, key: string) => void;
}
interface ChipProps {
  chip: ChipModel;
  index: number;
  /** How many chips there are, while only a part of them is drawn. */
  of?: number;
  on: boolean;
  compared: boolean;
  /** The ledger's Tab stop. */
  stop: boolean;
  acts: ChipActs;
}
const CHIP_FIELDS = ["key", "n", "icon", "text", "meta", "delta", "error", "aria", "title"] as const satisfies readonly (keyof ChipModel)[];
/** A chip built anew is compared by what it says. */
const sameChip = (a: ChipProps, b: ChipProps) =>
  a.index === b.index && a.of === b.of && a.on === b.on && a.compared === b.compared && a.stop === b.stop && a.acts === b.acts
  && (a.chip === b.chip || CHIP_FIELDS.every((f) => a.chip[f] === b.chip[f]));

/**
 * The chips of `items`. An item that is the `same` as in the last draw keeps its chip, so a selection among 500 writes and
 * compares no text of theirs. `same` compares items of one key; the items must be copies, not objects that change.
 */
export function useChipModels<T extends { key: string }>(items: readonly T[], same: (a: T, b: T) => boolean, chipOf: (item: T) => ChipModel): ChipModel[] {
  const last = useRef<{ items: readonly T[]; chips: ChipModel[] }>({ items: [], chips: [] });
  const { items: were, chips: had } = last.current;
  const chips = items.map((it, i) => (i < were.length && were[i].key === it.key && same(were[i], it) ? had[i] : chipOf(it)));
  last.current = { items, chips };
  return chips;
}

/** One chip of the strip. Up to 500 of them stand there: a selection, a scroll or a batch of rows draws again only the ones it changes. */
const Chip = memo(function Chip({ chip: c, index, of, on, compared: cmp, stop, acts }: ChipProps) {
  return (
    <button
      ref={(el) => acts.ref(c.key, el)}
      type="button"
      role="tab"
      aria-selected={on}
      tabIndex={stop ? 0 : -1}
      aria-setsize={of}
      aria-posinset={of === undefined ? undefined : index + 1}
      aria-label={c.aria + (cmp ? ", compared" : "")}
      title={c.title}
      data-q-chip={c.key}
      className={`flex items-center gap-1.5 h-[22px] pl-0.5 pr-2 rounded border text-[12px] shrink-0 ${cmp ? "border-dashed" : ""} ${
        c.error ? (on ? "border-err bg-err/(--q-err-row-alpha) text-err font-semibold q-hl" : "border-err/60 text-err hover:bg-err/(--q-err-row-alpha) q-hl") : on ? "border-accent bg-row-sel text-fg font-semibold" : cmp ? "border-accent text-fg hover:bg-hover" : "border-line text-fg hover:bg-hover"
      }`}
      onClick={(e) => acts.click(e, c.key)}
      onKeyDown={(e) => acts.move(e, index)}
      onContextMenu={(e) => acts.menu(e, c.key)}
    >
      <ChipBadge chip={c} on={on} />
      <Icon name={c.icon} size={12} strokeWidth={2} />
      <span>{c.text}</span>
      {c.meta && <span className="text-muted font-normal">{c.meta}</span>}
      {c.delta && <span className="text-muted font-normal q-mono text-[11px]" title="Change since the previous run of the same SQL">{c.delta}</span>}
    </button>
  );
}, sameChip);

function ChipBadge({ chip, on }: { chip: ChipModel; on: boolean }) {
  return (
    <span
      aria-hidden
      className={`min-w-[16px] h-[16px] px-[3px] rounded-[3px] flex items-center justify-center q-mono text-[10px] font-semibold ${
        chip.error ? "bg-err/(--q-toast-alpha) text-err" : on ? "bg-accent-solid text-accent-fg" : "bg-raised text-muted"
      }`}
    >
      {chip.n}
    </span>
  );
}
