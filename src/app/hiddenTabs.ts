// The layout of one tab strip that Dockview does not do (strip redesign D13–D15): pinned tabs stay at the left while
// the strip scrolls, edge fades show which side hides tabs, the active tab is kept in view after a resize, and the
// tabs out of view are counted for the strip's end button. All of it is DOM work in one observer per strip: a
// scroll or resize re-renders nothing until the set of hidden tabs (or their status) changes.
import { useEffect, useState } from "react";
import type { DockviewGroupPanel, IDockviewPanel } from "dockview";
import { isTabMoving, STRIP_SETTLED, tabRect } from "./stripMotion";

/** Pinned tabs stay at the left up to this share of the strip; past it they scroll like other tabs (D13). */
export const STICKY_SHARE = 0.4;

export interface StripTab {
  id: string;
  el: Element;
  /** Held at the left edge (a pinned tab within the sticky share): never hidden. */
  sticky?: boolean;
}

/**
 * Ids whose tab is not entirely inside the strip's visible width, right of the pinned tabs held at its left
 * (`leftInset` px). 1 px of slack: fractional tab widths round differently from the strip's edge. A tab that is still
 * moving counts where it comes to rest.
 */
export function hiddenIds(strip: Element, tabs: StripTab[], leftInset = 0): string[] {
  const s = strip.getBoundingClientRect();
  return tabs
    .filter(({ el, sticky }) => {
      if (sticky) return false;
      const r = tabRect(el);
      return r.left < s.left + leftInset - 1 || r.right > s.right + 1;
    })
    .map((t) => t.id);
}

/**
 * Where each pinned tab sits while the strip scrolls: offsets add up from the left, and only while they stay within
 * `share` of the strip (`widths` in strip order, pinned tabs first). Returns the offsets of the held tabs and the
 * width they cover.
 */
export function stickyOffsets(widths: readonly number[], stripWidth: number, share = STICKY_SHARE): { offsets: number[]; covered: number } {
  const offsets: number[] = [];
  let x = 0;
  for (const w of widths) {
    if (x + w > stripWidth * share) break;
    offsets.push(x);
    x += w;
  }
  return { offsets, covered: x };
}

/**
 * Sets a px length (`null`: clears it) only when it differs from the one there, compared as numbers: browsers read
 * fractional px back rounded (`143.0625px` reads `143.062px`), so a string compare would rewrite it on every measure.
 * The strip's style observer then sees no write of the measure's own.
 */
export function writePx(style: CSSStyleDeclaration, prop: "left" | "scrollPaddingLeft", px: number | null) {
  const cur = style[prop];
  if (px == null) {
    if (cur !== "") style[prop] = "";
  } else if (!(Math.abs(parseFloat(cur) - px) < 0.01)) style[prop] = `${px}px`;
}

/** A span across the strip. */
interface Span {
  left: number;
  right: number;
}

/**
 * How far the strip scrolls (px, right is positive) to show a tab entirely, right of the pinned tabs; 0 when it is in
 * view. One wider than the room there shows its start.
 */
export function revealBy(strip: Span, tab: Span, leftInset = 0): number {
  const left = strip.left + leftInset;
  if (tab.left < left || tab.right - tab.left > strip.right - left) return tab.left - left;
  return Math.max(0, tab.right - strip.right);
}

/** A tab cut by an edge (partly visible): the edge fade goes over it, never over a fully visible tab (D14). */
function cutAt(s: Span, r: Span, left: number): "left" | "right" | undefined {
  if (r.left < left - 1 && r.right > left + 1) return "left";
  if (r.left < s.right - 1 && r.right > s.right + 1) return "right";
  return undefined;
}

/**
 * Lays out one group's strip and returns the ids of its tabs out of view (query and tool tabs alike), kept up to date
 * when the strip resizes, scrolls or its tabs change. `isPinned` says which tabs are held at the left;
 * `activeId` is scrolled fully into view, right of the pins, after it changes and after every resize (D15).
 */
export function useStripLayout(group: DockviewGroupPanel | undefined, panels: IDockviewPanel[], isPinned: (id: string) => boolean, activeId?: string): string[] {
  const [hidden, setHidden] = useState<string[]>([]);
  useEffect(() => {
    const strip = group?.element.querySelector<HTMLElement>(".dv-tabs-container");
    if (!strip) {
      // Keep the same empty array: a new one re-renders, and with a fresh `panels` array re-runs this effect forever.
      setHidden((cur) => (cur.length ? [] : cur));
      return;
    }
    const frameBox = strip.parentElement;
    let frame = 0;
    let revealPending = false;
    // Dockview sizes its scroll thumb only when the strip scrolls or resizes: not when tabs change in a strip that is
    // already full, and while tabs move it goes by a scrollWidth that counts the motion, and keeps it. So it is sized
    // here too, as Dockview does, once the tabs rest. Never through a scroll event: open menus close on any scroll.
    let thumbFor: string | undefined;
    const sizeThumb = () => {
      const thumb = frameBox?.querySelector<HTMLElement>(":scope > .dv-scrollbar-horizontal");
      const view = strip.clientWidth;
      const all = strip.scrollWidth;
      if (!thumb || thumbFor === `${all}/${view}`) return;
      thumbFor = `${all}/${view}`;
      const width = all > view ? (view * view) / all : 0;
      thumb.style.width = `${width}px`;
      thumb.style.left = `${all > view ? ((view - width) * strip.scrollLeft) / (all - view) : 0}px`;
    };
    // A reveal that the strip could not make in full while tabs moved (they change how far it scrolls): made at their rest.
    let revealShort = false;
    const tabEl = (p: IDockviewPanel) => (p.view.tab.element.closest(".dv-tab") ?? p.view.tab.element) as HTMLElement;
    const measure = (reveal: boolean) => {
      frame = 0;
      const els = panels.map((p) => ({ id: p.id, el: tabEl(p) }));
      // Pinned tabs come first in the strip (applyPinnedOrder); hold as many as fit in the sticky share.
      const pinned = els.filter((t) => isPinned(t.id));
      const { offsets, covered } = stickyOffsets(pinned.map((t) => t.el.getBoundingClientRect().width), strip.clientWidth);
      // Every tab, not only the pinned ones: unpinning the last pin moves nothing, so its element keeps what it was given.
      for (const t of els) {
        const i = pinned.indexOf(t);
        const held = i >= 0 && i < offsets.length;
        writePx(t.el.style, "left", held ? offsets[i] : null);
        t.el.toggleAttribute("data-q-sticky", held);
        // An overlay by design: tabs scroll under it (the UI smoke's layout check skips such layers).
        t.el.toggleAttribute("data-layout-layer", held);
        t.el.toggleAttribute("data-q-sticky-edge", held && i === offsets.length - 1);
      }
      writePx(strip.style, "scrollPaddingLeft", covered);
      const tabs: StripTab[] = els.map((t, i) => ({ ...t, sticky: i < offsets.length && isPinned(t.id) }));
      if (reveal && activeId) {
        const a = tabs.find((t) => t.id === activeId);
        const by = () => (a && !a.sticky ? revealBy(strip.getBoundingClientRect(), tabRect(a.el), covered) : 0);
        const first = by();
        if (first) strip.scrollLeft += first;
        revealShort = !!first && Math.abs(by()) > 1;
      }
      strip.toggleAttribute("data-q-scrolled", strip.scrollLeft > 0);
      if (els.some((t) => isTabMoving(t.el))) thumbFor = undefined; // sized again when they rest
      else sizeThumb();
      if (frameBox) {
        let width = 0;
        const s = strip.getBoundingClientRect();
        const left = s.left + covered;
        let fadeL = false;
        let fadeR = false;
        for (const t of tabs) {
          const r = tabRect(t.el);
          width += r.width;
          if (t.sticky) continue;
          const at = cutAt(s, r, left);
          if (at === "left") fadeL = true;
          if (at === "right") fadeR = true;
        }
        // Every tab has room: no thumb, whatever Dockview made of tabs that are still moving (tokens.css).
        frameBox.toggleAttribute("data-q-fits", s.width > 0 && width <= s.width + 1);
        frameBox.style.setProperty("--q-pin-w", `${covered}px`);
        frameBox.toggleAttribute("data-q-fade-l", fadeL);
        frameBox.toggleAttribute("data-q-fade-r", fadeR);
      }
      const next = hiddenIds(strip, tabs, covered);
      setHidden((cur) => (cur.length === next.length && cur.every((x, i) => x === next[i]) ? cur : next));
    };
    const schedule = (reveal = false) => {
      revealPending ||= reveal;
      if (!frame) frame = requestAnimationFrame(() => {
        const shouldReveal = revealPending;
        revealPending = false;
        measure(shouldReveal);
      });
    };
    const onScroll = () => schedule();
    const onSettled = () => {
      thumbFor = undefined;
      schedule(revealShort);
      revealShort = false;
    };
    const onResize = () => schedule(true);
    measure(true);
    const resize = new ResizeObserver(onResize);
    resize.observe(strip);
    // Adding, closing, renaming or moving a tab can change what fits without resizing the strip itself. A style change
    // (a tab's inline min-width from useFullDatabase) can widen a pinned tab: the pins after it are measured again,
    // without the reveal. A MutationObserver, not a ResizeObserver on each tab: useFullDatabase sets that min-width
    // inside its own ResizeObserver callback, and a shallower observed .dv-tab would raise "ResizeObserver loop" errors.
    const mutations = new MutationObserver((records) => schedule(records.some((r) => r.type !== "attributes")));
    mutations.observe(strip, { childList: true, subtree: true, characterData: true, attributes: true, attributeFilter: ["style"] });
    strip.addEventListener("scroll", onScroll, { passive: true });
    strip.addEventListener(STRIP_SETTLED, onSettled);
    return () => {
      if (frame) cancelAnimationFrame(frame);
      resize.disconnect();
      mutations.disconnect();
      strip.removeEventListener("scroll", onScroll);
      strip.removeEventListener(STRIP_SETTLED, onSettled);
    };
  }, [group, panels, isPinned, activeId]);
  return hidden;
}
