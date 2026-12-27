// The ledger's chip strip (§12 bottom panel; chips overflow plan 2026-12-21, S1–S2): the chips scroll sideways, edge
// fades show which side cuts a chip, the selected chip is kept in view, and the chips out of view are counted for the
// "≡ N" list and the error pin. Modelled on the editor tab strip (hiddenTabs.ts `useStripLayout`): all of it is DOM
// work in one observer per strip, at most one measure per frame, and a scroll, a resize or a chip whose row count grows
// re-renders nothing until what is out of view changes.
import { useCallback, useLayoutEffect, useRef, useState, type RefObject } from "react";

/** What is out of view: drives the "≡ N" count and the error pin. */
export interface LedgerFit {
  /** Chips not entirely inside the strip. */
  hidden: number;
  /** Error chips among them. */
  hiddenErrors: number;
  /** The first of those error chips in ledger order (what the error pin selects). */
  firstHiddenError?: number;
  /** The compared chip (dashed) is among them. */
  comparedHidden: boolean;
}

export const NO_FIT: LedgerFit = { hidden: 0, hiddenErrors: 0, comparedHidden: false };

/** §14 metric `37ledger`: the time of each measure pass (reads, binary search, counts, fades and the state update it
 *  schedules, not the render that follows), recorded only while `__bench.ledgerStrip` turns it on (bench.ts). */
export const ledgerBench = { on: false, passes: [] as number[] };

/** Fractional chip widths at 125 % / 150 % scale round differently from the strip's edge (as `hiddenIds`). */
const SLACK = 1;
/** Room left beside a revealed chip when there are more chips that way, so the next one shows cut, under the fade. */
const REVEAL_MARGIN = 24;

export interface ChipBox {
  left: number;
  width: number;
}

/**
 * The range of chips entirely inside [scrollLeft, scrollLeft + width], by binary search (boxes in strip order). With
 * none, the chip that fills the strip: one wider than the strip can never be shown better than that.
 */
export function visibleRange(count: number, box: (i: number) => ChipBox, scrollLeft: number, width: number): { first: number; last: number } {
  const lo = scrollLeft - SLACK;
  const hi = scrollLeft + width + SLACK;
  // First chip that starts at or after the left edge.
  let a = 0;
  let b = count;
  while (a < b) {
    const m = (a + b) >> 1;
    if (box(m).left < lo) a = m + 1;
    else b = m;
  }
  const first = a;
  // Last chip that ends at or before the right edge.
  a = -1;
  b = count - 1;
  while (a < b) {
    const m = (a + b + 1) >> 1;
    const r = box(m);
    if (r.left + r.width <= hi) a = m;
    else b = m - 1;
  }
  if (a < first && width > 0) {
    for (const i of [first, first - 1]) {
      const r = i >= 0 && i < count ? box(i) : undefined;
      if (r && r.left <= scrollLeft + SLACK && r.left + r.width >= hi - 2 * SLACK) return { first: i, last: i };
    }
  }
  return { first, last: a };
}

/** Out of view: outside [first, last] (every chip when the range is empty). */
export function fitOf(count: number, range: { first: number; last: number }, errors: readonly number[], compared: number): LedgerFit {
  const { first, last } = range;
  const shown = last >= first ? last - first + 1 : 0;
  const out = (i: number) => shown === 0 || i < first || i > last;
  let hiddenErrors = 0;
  let firstHiddenError: number | undefined;
  for (const i of errors) {
    if (!out(i)) continue;
    hiddenErrors++;
    firstHiddenError ??= i;
  }
  return { hidden: count - shown, hiddenErrors, firstHiddenError, comparedHidden: compared >= 0 && out(compared) };
}

const sameFit = (a: LedgerFit, b: LedgerFit) =>
  a.hidden === b.hidden && a.hiddenErrors === b.hiddenErrors && a.firstHiddenError === b.firstHiddenError && a.comparedHidden === b.comparedHidden;

/**
 * The scrollLeft that shows the chip [left, left + width) entirely in a strip of `view` px, scrolled to `scrollLeft`,
 * with `max` the furthest it scrolls; unchanged when it is already in view.
 */
export function revealLeft(left: number, width: number, scrollLeft: number, view: number, max: number): number {
  const margin = Math.max(0, Math.min(REVEAL_MARGIN, (view - width) / 2));
  let to = scrollLeft;
  const before = left < scrollLeft - SLACK;
  if (before || left + width > scrollLeft + view + SLACK) {
    // A chip wider than the strip shows its start (its number and the start of its text).
    to = width >= view ? left : before ? left - margin : left + width + margin - view;
  }
  return Math.max(0, Math.min(max, to));
}

export interface LedgerStripInput {
  /** The strip is drawn (not narrow, not locked, chips to show). */
  on: boolean;
  /** The scrolling box, positioned, so a chip's offsetLeft is its place in the strip. */
  scroller: RefObject<HTMLElement | null>;
  /** The box the edge fades are drawn on (does not scroll). */
  frame: RefObject<HTMLElement | null>;
  /** The tablist: its children are the chips, in ledger order. */
  tablist: RefObject<HTMLElement | null>;
  count: number;
  /** The selected chip's key and index (the chip drawn selected). */
  selectedKey?: string;
  selectedIndex: number;
  /** Indices of the error chips, in ledger order. */
  errors: readonly number[];
  /** Index of the compared chip, -1 if none. */
  compared: number;
  /** The vertical wheel scrolls the strip sideways. */
  wheel: boolean;
  /** The first chip drawn: 0 unless the ledger draws only a part of its chips (`panelKit.tsx` CHIPS_ALL). */
  from?: number;
  /** Takes the index of the first chip in view after each measure, and of a chip just revealed. */
  inView?: { current: number | undefined };
  /** The strip shows chips near an end of the drawn part, and there are more that way; the chip in the middle of the view. */
  onEdge?: (index: number) => void;
}

/** How near to the end of the drawn part the view may come before the part moves on. */
const EDGE = 40;

/**
 * Lays out one ledger strip and returns what is out of view, plus `reveal(i)`, which scrolls chip i entirely into view
 * through the strip's own scrollLeft (never scrollIntoView or a bare focus(): the panel row clips too, and either would
 * scroll it and push the tools off). The selected chip is revealed when the selection changes (a click, ←/→, the list,
 * Alt+PageDown, F4, the palette, a pane click), when the strip is set up and when the strip is resized while the selected chip was in view (kept in view, never brought back: the user may have
 * scrolled it away, and the pin or the count changing width resizes the strip too); chips that arrive or grow while a
 * run streams never scroll it.
 */
export function useLedgerStrip(input: LedgerStripInput): { fit: LedgerFit; reveal: (i: number) => void } {
  const [fit, setFitState] = useState<LedgerFit>(NO_FIT);
  // Compared here, not in a state updater: React can render once more for an updater that returns the same state.
  const shownFit = useRef<LedgerFit>(NO_FIT);
  const setFit = useCallback((next: LedgerFit) => {
    if (sameFit(shownFit.current, next)) return;
    shownFit.current = next;
    setFitState(next);
  }, []);
  const latest = useRef(input);
  latest.current = input;

  // The selected chip was entirely in view at the last measure (or was revealed since): a resize keeps it in view.
  const keep = useRef(true);
  // The strip's width at the last measure, and where it stood then or after a reveal since.
  const seen = useRef({ width: -1, left: 0 });
  // Schedules a measure without a reveal, while the strip is set up.
  const remeasure = useRef<(() => void) | null>(null);
  const chipAt = (i: number) => latest.current.tablist.current?.children[i - (latest.current.from ?? 0)] as HTMLElement | undefined;
  // The first chip in view at the last measure (or the one revealed since) and its distance from the strip's edge: it stays there when the drawn part moves.
  const anchor = useRef<{ index: number; x: number } | undefined>(undefined);
  const reveal = useCallback((i: number) => {
    const s = latest.current.scroller.current;
    const el = i >= 0 ? chipAt(i) : undefined;
    if (i === latest.current.selectedIndex) keep.current = true;
    if (!s || !el || s.clientWidth <= 0) return;
    const to = revealLeft(el.offsetLeft, el.offsetWidth, s.scrollLeft, s.clientWidth, s.scrollWidth - s.clientWidth);
    if (Math.abs(to - s.scrollLeft) >= 1) s.scrollLeft = to;
    seen.current.left = s.scrollLeft;
    // The next measure says both exactly; chips may arrive, and the drawn part may move, before it.
    if (latest.current.inView) latest.current.inView.current = i;
    anchor.current = { index: i, x: el.offsetLeft - s.scrollLeft };
  }, []);

  // Observers, listeners and the measure: set up while the strip is drawn.
  useLayoutEffect(() => {
    const { on, scroller, tablist, frame } = latest.current;
    const s = scroller.current;
    const list = tablist.current;
    if (!on || !s || !list) {
      setFit(NO_FIT);
      return;
    }
    anchor.current = undefined; // what an earlier strip showed
    let raf = 0;
    let revealPending = false;
    const measure = () => {
      const t0 = ledgerBench.on ? performance.now() : 0;
      const { count, errors, compared, from = 0, inView, onEdge } = latest.current;
      const view = s.clientWidth;
      // Hidden (a background tab, a collapsed panel): nothing to measure; the list still lists every chip. A strip on
      // screen that the tools leave no room is measured: every chip is out of view, and an error keeps its pin.
      if (view <= 0 && !s.getClientRects().length) return;
      const n = Math.min(count, list.children.length);
      const box = (i: number): ChipBox => {
        const el = list.children[i] as HTMLElement;
        return { left: el.offsetLeft, width: el.offsetWidth };
      };
      const sl = s.scrollLeft;
      seen.current = { width: view, left: sl };
      const range = visibleRange(n, box, sl, view);
      const lead = Math.min(range.first, n - 1);
      if (lead >= 0) {
        anchor.current = { index: from + lead, x: box(lead).left - sl };
        if (inView) inView.current = from + lead;
      }
      const sel = latest.current.selectedIndex - from;
      if (view > 0) keep.current = sel >= range.first && sel <= range.last; // no room at all says nothing about the scroll
      // A fade only over a chip the edge cuts, never over one entirely in view (as the tab strip, D14).
      const f = frame.current;
      if (f) {
        let fadeL = false;
        let fadeR = false;
        if (range.last < range.first) {
          fadeL = sl > SLACK;
          fadeR = sl + view < s.scrollWidth - SLACK;
        } else {
          // The chip beside the ones shown, or the one shown, when it is wider than the strip.
          const first = box(range.first);
          const last = box(range.last);
          fadeL = first.left < sl - SLACK;
          fadeR = last.left + last.width > sl + view + SLACK;
          if (range.first > 0) {
            const b = box(range.first - 1);
            fadeL ||= b.left + b.width > sl + SLACK;
          }
          if (range.last < n - 1) fadeR ||= box(range.last + 1).left < sl + view - SLACK;
        }
        f.toggleAttribute("data-q-fade-l", fadeL);
        f.toggleAttribute("data-q-fade-r", fadeR);
      }
      const next = fitOf(count, { first: from + range.first, last: from + range.last }, errors, compared);
      setFit(next);
      if (ledgerBench.on) ledgerBench.passes.push(performance.now() - t0);
      if (n < count && ((from > 0 && range.first < EDGE) || (from + n < count && range.last >= n - EDGE))) {
        onEdge?.(from + ((lead + Math.max(lead, range.last)) >> 1));
      }
    };
    const run = () => {
      raf = 0;
      // The observer tells of a new width only after the frame's callbacks: one that ran before it (for the scroll of a
      // reveal) would measure the narrower strip, take the selected chip for one the user scrolled away, and never bring it
      // back. A strip that moved since is the user's.
      if (revealPending || (s.clientWidth !== seen.current.width && Math.abs(s.scrollLeft - seen.current.left) < 1)) {
        revealPending = false;
        if (keep.current) reveal(latest.current.selectedIndex);
      }
      measure();
    };
    const schedule = (withReveal: boolean) => {
      revealPending ||= withReveal;
      if (!raf) raf = requestAnimationFrame(run);
    };
    // The strip's own width changed (panel resize, dock, the tools' width, the pin coming or going): keep the selected
    // chip in view if it was. The tablist's width changed (chips arrived, a count grew): measure only, never scroll.
    const ro = typeof ResizeObserver === "undefined" ? undefined : new ResizeObserver((entries) => schedule(entries.some((e) => e.target === s)));
    ro?.observe(s);
    ro?.observe(list);
    const onScroll = () => schedule(false);
    // The vertical wheel scrolls the strip sideways, and is taken from the page only while the strip can still move.
    const onWheel = (e: WheelEvent) => {
      // Ctrl+wheel (and a touchpad pinch) is zoom, not a scroll.
      if (!latest.current.wheel || e.ctrlKey || e.deltaX !== 0 || e.deltaY === 0) return;
      const max = s.scrollWidth - s.clientWidth;
      if (max <= 0) return;
      const step = e.deltaY * (e.deltaMode === 1 ? 16 : e.deltaMode === 2 ? s.clientWidth : 1);
      if ((step < 0 && s.scrollLeft <= 0) || (step > 0 && s.scrollLeft >= max - SLACK)) return;
      e.preventDefault();
      s.scrollLeft = Math.max(0, Math.min(max, s.scrollLeft + step));
    };
    s.addEventListener("scroll", onScroll, { passive: true });
    s.addEventListener("wheel", onWheel, { passive: false });
    remeasure.current = () => schedule(false);
    reveal(latest.current.selectedIndex);
    measure();
    return () => {
      remeasure.current = null;
      if (raf) cancelAnimationFrame(raf);
      ro?.disconnect();
      s.removeEventListener("scroll", onScroll);
      s.removeEventListener("wheel", onWheel);
    };
  }, [input.on, reveal, setFit]);

  // The drawn part moved: what the strip showed stays where it was (before the reveal below, which may then scroll on).
  const part = input.from ?? 0;
  const drawnFrom = useRef(part);
  useLayoutEffect(() => {
    if (drawnFrom.current === part) return;
    drawnFrom.current = part;
    const s = latest.current.scroller.current;
    const at = anchor.current;
    const el = at && at.index >= part ? chipAt(at.index) : undefined;
    if (s && el) s.scrollLeft = el.offsetLeft - at!.x;
    remeasure.current?.();
  }, [part]);

  // A new selection shows the selected chip; other error chips or another compared chip (same widths: no observer
  // fires) are measured again. Compared with the last commit, so a render that changes neither (a batch, a count that
  // grew) touches nothing. A new run is a new strip: the callers key the ledger by run (chip keys such as "s0" repeat
  // from run to run), so it starts at its start with the selected chip shown.
  const prev = useRef<{ sel?: string; marks?: string }>({});
  useLayoutEffect(() => {
    const { on, selectedKey, selectedIndex, scroller, tablist, errors, compared, count } = latest.current;
    const p = prev.current;
    // Chips that arrive widen the tablist (the observer measures), unless only a part of them is drawn.
    const marks = `${errors.join(",")}|${compared}|${count > (tablist.current?.children.length ?? count) ? count : ""}`;
    prev.current = { sel: selectedKey, marks };
    const s = scroller.current;
    if (!on || !s) return;
    if (selectedKey !== p.sel) reveal(selectedIndex);
    if (p.marks !== undefined && marks !== p.marks) remeasure.current?.();
  });

  return { fit, reveal };
}
