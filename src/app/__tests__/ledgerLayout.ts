// jsdom has no layout: this lays the ledger's chip strip out (panelKit `Chips`, ledgerStrip.ts) so its measure, reveal and
// counts can be tested. Every chip is `chip` px wide (or its own width from `widths`), `gap` px apart, in a strip `view`
// px wide; scrollLeft is jsdom's own stored value. Frames run when `flush()` is called; ResizeObservers are recorded so
// a test can say which box resized.
import { act } from "@testing-library/react";
import { vi } from "vitest";

type Getter = (this: HTMLElement) => number;

export function stubLedgerLayout({ chip = 100, gap = 4, view = 300 } = {}) {
  const widths = new Map<string, number>();
  let strip = view;
  const widthOf = (el: Element) => widths.get(el.getAttribute("data-q-chip") ?? "") ?? chip;
  const isChip = (el: Element) => el.hasAttribute("data-q-chip");
  const isScroller = (el: Element) => el.classList.contains("q-ledger-scroller");
  const leftOf = (el: Element) => {
    let x = 0;
    for (let c = el.parentElement?.firstElementChild; c && c !== el; c = c.nextElementSibling) x += widthOf(c) + gap;
    return x;
  };
  const contentOf = (scroller: Element) => {
    const list = scroller.querySelector("[role=tablist]");
    const last = list?.lastElementChild;
    return last ? leftOf(last) + widthOf(last) : 0;
  };
  const saved: [object, string, PropertyDescriptor | undefined][] = [];
  const patch = (proto: object, prop: string, get: (orig: Getter | undefined) => Getter) => {
    const d = Object.getOwnPropertyDescriptor(proto, prop);
    saved.push([proto, prop, d]);
    Object.defineProperty(proto, prop, { configurable: true, get: get(d?.get as Getter | undefined) });
  };
  patch(HTMLElement.prototype, "offsetLeft", (orig) => function () { return isChip(this) ? leftOf(this) : (orig?.call(this) ?? 0); });
  patch(HTMLElement.prototype, "offsetWidth", (orig) => function () { return isChip(this) ? widthOf(this) : (orig?.call(this) ?? 0); });
  patch(Element.prototype, "clientWidth", (orig) => function () { return isScroller(this) ? strip : (orig?.call(this) ?? 0); });
  patch(Element.prototype, "scrollWidth", (orig) => function () { return isScroller(this) ? Math.max(strip, contentOf(this)) : (orig?.call(this) ?? 0); });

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
      return [...s.querySelectorAll<HTMLElement>("[data-q-chip]")].filter((c) => leftOf(c) >= lo - 1 && leftOf(c) + widthOf(c) <= hi + 1).map((c) => c.getAttribute("data-q-chip")!);
    },
    restore: () => {
      for (const [proto, prop, d] of saved.reverse()) {
        if (d) Object.defineProperty(proto, prop, d);
        else delete (proto as Record<string, unknown>)[prop];
      }
      vi.unstubAllGlobals();
    },
  };
}
