// jsdom has no layout: this lays the ledger's chip strip out (panelKit `Chips`, ledgerStrip.ts) so its measure, reveal and
// counts can be tested. Every chip is `chip` px wide (or its own width from `widths`), `gap` px apart, in a strip `view`
// px wide; scrollLeft is jsdom's own stored value. Frames run when `flush()` is called; ResizeObservers are recorded so
// a test can say which box resized. The panel row (`PanelRow`'s split in a wide panel) is `row` px wide (0: not laid out,
// so it measures nothing) and its tools `tools` px; the ledger's tablist is as wide as its chips, "≡ N" 44 px.
import { act } from "@testing-library/react";
import { vi } from "vitest";

type Getter = (this: HTMLElement) => number;

export function stubLedgerLayout({ chip = 100, gap = 4, view = 300, row = 0, tools = 0, list = 44 } = {}) {
  const widths = new Map<string, number>();
  let strip = view;
  let rowWidth = row;
  let toolsWidth = tools;
  let hidden = false;
  const widthOf = (el: Element) => widths.get(el.getAttribute("data-q-chip") ?? "") ?? chip;
  const isChip = (el: Element) => el.hasAttribute("data-q-chip");
  const isScroller = (el: Element) => el.classList.contains("q-ledger-scroller");
  const leftOf = (el: Element) => {
    let x = 0;
    for (let c = el.parentElement?.firstElementChild; c && c !== el; c = c.nextElementSibling) x += widthOf(c) + gap;
    return x;
  };
  const listWidth = (list: Element | null) => {
    const last = list?.lastElementChild;
    return last ? leftOf(last) + widthOf(last) : 0;
  };
  const contentOf = (scroller: Element) => listWidth(scroller.querySelector("[role=tablist]"));
  const isTablist = (el: Element) => el.getAttribute("role") === "tablist" && !!el.parentElement?.classList.contains("q-ledger-scroller");
  const isTools = (el: Element) => el.hasAttribute("data-q-panel-tools");
  const isPanelBox = (el: Element) => el.hasAttribute("data-q-panel-box");
  const saved: [object, string, PropertyDescriptor | undefined][] = [];
  const patch = (proto: object, prop: string, get: (orig: Getter | undefined) => Getter) => {
    const d = Object.getOwnPropertyDescriptor(proto, prop);
    saved.push([proto, prop, d]);
    Object.defineProperty(proto, prop, { configurable: true, get: get(d?.get as Getter | undefined) });
  };
  patch(HTMLElement.prototype, "offsetLeft", (orig) => function () { return isChip(this) ? leftOf(this) : (orig?.call(this) ?? 0); });
  patch(HTMLElement.prototype, "offsetWidth", (orig) => function () {
    if (isChip(this)) return widthOf(this);
    // Whole pixels, as a browser gives them; getBoundingClientRect below keeps the fraction.
    if (isTablist(this)) return Math.round(listWidth(this));
    if (isTools(this)) return Math.round(toolsWidth);
    if (this.hasAttribute("data-q-ledger-list")) return Math.round(list);
    return orig?.call(this) ?? 0;
  });
  patch(Element.prototype, "clientWidth", (orig) => function () { return isScroller(this) ? strip : isPanelBox(this) ? rowWidth : (orig?.call(this) ?? 0); });
  patch(Element.prototype, "scrollWidth", (orig) => function () { return isScroller(this) ? Math.max(strip, contentOf(this)) : isTools(this) ? Math.round(toolsWidth) : (orig?.call(this) ?? 0); });

  // On screen or not (display: none has no box, an empty strip has one); the row's parts keep their fractions here.
  const rects = Element.prototype.getClientRects;
  const rect = Element.prototype.getBoundingClientRect;
  Element.prototype.getClientRects = function () { return (isScroller(this) ? (hidden ? [] : [{}]) : rects.call(this)) as DOMRectList; };
  Element.prototype.getBoundingClientRect = function () {
    const w = isTablist(this) ? listWidth(this) : isTools(this) ? toolsWidth : isPanelBox(this) ? rowWidth : this.hasAttribute("data-q-ledger-list") ? list : 0;
    return w ? ({ x: 0, y: 0, left: 0, top: 0, right: w, bottom: 0, width: w, height: 0, toJSON: () => ({}) } as DOMRect) : rect.call(this);
  };

  // Frames: queued, run by flush().
  let frames = new Map<number, FrameRequestCallback>();
  let nextFrame = 1;
  vi.stubGlobal("requestAnimationFrame", (cb: FrameRequestCallback) => {
    frames.set(nextFrame, cb);
    return nextFrame++;
  });
  vi.stubGlobal("cancelAnimationFrame", (id: number) => void frames.delete(id));
  const flush = () =>
    act(() => {
      for (let i = 0; i < 5 && frames.size; i++) {
        const run = [...frames.values()];
        frames = new Map();
        for (const f of run) f(0);
      }
    });

  // ResizeObservers: each with the boxes it observes.
  const observers: { cb: ResizeObserverCallback; targets: Set<Element> }[] = [];
  vi.stubGlobal("ResizeObserver", class {
    o: { cb: ResizeObserverCallback; targets: Set<Element> };
    constructor(cb: ResizeObserverCallback) {
      this.o = { cb, targets: new Set() };
      observers.push(this.o);
    }
    observe(t: Element) { this.o.targets.add(t); }
    unobserve(t: Element) { this.o.targets.delete(t); }
    disconnect() { this.o.targets.clear(); }
  });
  const resized = (target: Element) =>
    act(() => {
      for (const o of observers) if (o.targets.has(target)) o.cb([{ target, contentRect: { width: strip } } as unknown as ResizeObserverEntry], o as never);
    });

  const scroller = () => document.querySelector<HTMLElement>(".q-ledger-scroller")!;
  return {
    widths,
    flush,
    resized,
    scroller,
    frame: () => document.querySelector<HTMLElement>(".q-ledger-frame")!,
    tablist: () => scroller().querySelector<HTMLElement>("[role=tablist]")!,
    /** PanelRow's box (the one row, or the box around its two rows) and its tools. */
    panelBox: () => document.querySelector<HTMLElement>("[data-q-panel-box]")!,
    panelTools: () => document.querySelector<HTMLElement>("[data-q-panel-tools]")!,
    /** The panel row's width (the panel resized) and the tools' natural width; call `resized` on the box to tell. */
    setRow: (px: number) => void (rowWidth = px),
    setTools: (px: number) => void (toolsWidth = px),
    /** A background tab or a collapsed panel (display: none): the strip has no box and no width. */
    setHidden: (on: boolean) => void (hidden = on),
    /** The strip's new width; as a browser does, a strip that grew past its content scrolls back to fit. */
    setView: (px: number) => {
      strip = px;
      const s = document.querySelector<HTMLElement>(".q-ledger-scroller");
      if (s) s.scrollLeft = Math.max(0, Math.min(s.scrollLeft, contentOf(s) - px));
    },
    /** Scrolls the strip as a user would (the scroll event, then its frame). */
    scrollTo: (x: number) => {
      scroller().scrollLeft = x;
      act(() => void scroller().dispatchEvent(new Event("scroll")));
      flush();
    },
    /** Chips entirely inside the strip, by key. */
    inView: () => {
      const s = scroller();
      const lo = s.scrollLeft;
      const hi = lo + strip;
      const keys: string[] = [];
      // One pass: leftOf per chip adds up every chip before it (200 chips, 800 calls: 23 s of a test's 30).
      let x = 0;
      for (const c of s.querySelector("[role=tablist]")?.children ?? []) {
        const w = widthOf(c);
        if (isChip(c) && x >= lo - 1 && x + w <= hi + 1) keys.push(c.getAttribute("data-q-chip")!);
        x += w + gap;
      }
      return keys;
    },
    restore: () => {
      for (const [proto, prop, d] of saved.reverse()) {
        if (d) Object.defineProperty(proto, prop, d);
        else delete (proto as Record<string, unknown>)[prop];
      }
      Element.prototype.getClientRects = rects;
      Element.prototype.getBoundingClientRect = rect;
      vi.unstubAllGlobals();
    },
  };
}
