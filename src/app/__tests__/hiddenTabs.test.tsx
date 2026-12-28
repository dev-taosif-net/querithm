// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { act, renderHook } from "@testing-library/react";
import { hiddenIds, revealBy, stickyOffsets, useStripLayout, writePx } from "../hiddenTabs";
import { animateTab, isTabMoving, settleTab } from "../stripMotion";

/** An element whose box spans [left, right) horizontally. */
function box(left: number, right: number, el: HTMLElement = document.createElement("div")) {
  el.getBoundingClientRect = () => ({ left, right, top: 0, bottom: 30, width: right - left, height: 30, x: left, y: 0, toJSON: () => ({}) });
  return el;
}

describe("hiddenIds", () => {
  const strip = box(100, 500);

  it("lists tabs cut by either edge or outside the strip, in strip order", () => {
    const tabs = [
      { id: "left-out", el: box(-50, 60) },
      { id: "left-cut", el: box(80, 180) },
      { id: "inside", el: box(180, 300) },
      { id: "right-cut", el: box(420, 520) },
      { id: "right-out", el: box(520, 640) },
    ];
    expect(hiddenIds(strip, tabs)).toEqual(["left-out", "left-cut", "right-cut", "right-out"]);
  });

  it("allows 1 px of rounding at the edges", () => {
    expect(hiddenIds(strip, [{ id: "a", el: box(99.5, 200) }, { id: "b", el: box(400, 500.8) }])).toEqual([]);
    expect(hiddenIds(strip, [{ id: "c", el: box(400, 501.5) }])).toEqual(["c"]);
  });

  it("tabs under the pinned ones count as hidden; the pinned ones held at the edge never do", () => {
    const tabs = [
      { id: "pin", el: box(100, 228), sticky: true },
      { id: "under", el: box(200, 330) },
      { id: "clear", el: box(330, 460) },
    ];
    expect(hiddenIds(strip, tabs, 128)).toEqual(["under"]);
  });

  it("nothing hidden when every tab fits", () => {
    expect(hiddenIds(strip, [])).toEqual([]);
    expect(hiddenIds(strip, [{ id: "a", el: box(100, 500) }])).toEqual([]);
  });
});

describe("useHiddenTabs", () => {
  let resize: ((entries: { target: Element }[]) => void) | undefined;
  let observed: Element[] = [];
  let disconnected = 0;
  let frames: FrameRequestCallback[] = [];
  const flushFrames = () => act(() => { const f = frames; frames = []; f.forEach((cb) => cb(0)); });

  beforeEach(() => {
    disconnected = 0;
    observed = [];
    frames = [];
    vi.stubGlobal("ResizeObserver", class {
      constructor(cb: (entries: { target: Element }[]) => void) { resize = cb; }
      observe(el: Element) { observed.push(el); }
      disconnect() { disconnected++; }
    });
    vi.stubGlobal("requestAnimationFrame", (cb: FrameRequestCallback) => frames.push(cb));
    vi.stubGlobal("cancelAnimationFrame", vi.fn());
  });
  afterEach(() => vi.unstubAllGlobals());

  /** A Dockview group with a strip 100..500 and one tab per [id, left, right]. */
  function group(tabs: [string, number, number][]) {
    const element = document.createElement("div");
    const strip = box(100, 500);
    strip.className = "dv-tabs-container";
    element.appendChild(strip);
    const panels = tabs.map(([id, l, r]) => {
      const tab = box(l, r);
      tab.className = "dv-tab";
      const inner = document.createElement("span");
      tab.appendChild(inner);
      strip.appendChild(tab);
      return { id, view: { tab: { element: inner } }, tab };
    });
    return { group: { element } as any, panels: panels as any[], strip, byId: Object.fromEntries(panels.map((p) => [p.id, p.tab])) };
  }

  /** Dockview's scroll thumb, beside the strip. */
  function addThumb(frame: HTMLElement) {
    const thumb = document.createElement("div");
    thumb.className = "dv-scrollbar-horizontal";
    frame.appendChild(thumb);
    return thumb;
  }

  const none = () => false;
  const pinnedIds = (...ids: string[]) => (id: string) => ids.includes(id);

  it("measures the .dv-tab around each header; tool tabs count like query tabs", () => {
    const g = group([["a", 100, 300], ["b", 300, 520], ["tool", 520, 600]]);
    const { result } = renderHook(() => useStripLayout(g.group, g.panels, none));
    expect(result.current).toEqual(["b", "tool"]);
  });

  it("updates on resize and scroll, once per frame, and keeps the same array while the set is unchanged", () => {
    const g = group([["a", 100, 300], ["b", 300, 480]]);
    const { result } = renderHook(() => useStripLayout(g.group, g.panels, none));
    expect(result.current).toEqual([]);
    const first = result.current;

    g.strip.dispatchEvent(new Event("scroll"));
    g.strip.dispatchEvent(new Event("scroll"));
    expect(frames).toHaveLength(1); // coalesced
    flushFrames();
    expect(result.current).toBe(first); // nothing crossed an edge: no new array, no re-render

    box(100, 400, g.strip); // the strip got narrower
    act(() => resize!([{ target: g.strip }]));
    flushFrames();
    expect(result.current).toEqual(["b"]);
    box(0, 200, g.byId.a); // scrolled: a now sticks out on the left
    g.strip.dispatchEvent(new Event("scroll"));
    flushFrames();
    expect(result.current).toEqual(["a", "b"]);
  });

  it("holds pinned tabs at the left within 40 % of the strip, pads scrolling past them and marks the last one (D13)", () => {
    const g = group([["p1", 100, 228], ["p2", 228, 356], ["c", 200, 330], ["d", 330, 460]]);
    Object.defineProperty(g.strip, "clientWidth", { value: 400 });
    g.strip.scrollLeft = 40;
    const { result } = renderHook(() => useStripLayout(g.group, g.panels, pinnedIds("p1", "p2")));
    const p1 = g.byId.p1 as HTMLElement;
    const p2 = g.byId.p2 as HTMLElement;
    expect(p1.hasAttribute("data-q-sticky")).toBe(true);
    expect(p1.style.left).toBe("0px");
    expect(p1.hasAttribute("data-q-sticky-edge")).toBe(true);
    expect(p1.hasAttribute("data-layout-layer")).toBe(true);
    // 2 × 128 px is more than 40 % of 400 px: the second pin scrolls like any tab.
    expect(p2.hasAttribute("data-q-sticky")).toBe(false);
    expect(g.strip.style.scrollPaddingLeft).toBe("128px");
    expect(g.strip.hasAttribute("data-q-scrolled")).toBe(true);
    expect(result.current).toEqual(["c"]); // c passes under the held pin; p2 starts right after it
  });

  it("unpinning the last pin, which moves no tab, lets it scroll again and marks the pin before it", () => {
    const g = group([["p1", 100, 160], ["p2", 160, 220], ["c", 220, 330]]);
    Object.defineProperty(g.strip, "clientWidth", { value: 400 });
    const { rerender } = renderHook(({ pins }) => useStripLayout(g.group, g.panels, pins), { initialProps: { pins: pinnedIds("p1", "p2") } });
    const p1 = g.byId.p1 as HTMLElement;
    const p2 = g.byId.p2 as HTMLElement;
    expect(p2.style.left).toBe("60px");
    expect(p2.hasAttribute("data-q-sticky-edge")).toBe(true);
    rerender({ pins: pinnedIds("p1") });
    expect(p2.style.left).toBe("");
    for (const a of ["data-q-sticky", "data-q-sticky-edge", "data-layout-layer"]) expect(p2.hasAttribute(a), a).toBe(false);
    expect(p1.style.left).toBe("0px");
    expect(p1.hasAttribute("data-q-sticky-edge")).toBe(true);
    expect(g.strip.style.scrollPaddingLeft).toBe("60px");
  });

  it("fades the edge that cuts a tab, and only that one; the left fade starts after the pins (D14)", () => {
    const g = group([["a", 100, 300], ["b", 300, 520]]);
    renderHook(() => useStripLayout(g.group, g.panels, none));
    const frame = g.group.element as HTMLElement;
    expect(frame.hasAttribute("data-q-fade-r")).toBe(true);
    expect(frame.hasAttribute("data-q-fade-l")).toBe(false);
    expect(frame.style.getPropertyValue("--q-pin-w")).toBe("0px");
    box(80, 300, g.byId.a);
    box(300, 500, g.byId.b);
    g.strip.dispatchEvent(new Event("scroll"));
    flushFrames();
    expect(frame.hasAttribute("data-q-fade-l")).toBe(true);
    expect(frame.hasAttribute("data-q-fade-r")).toBe(false); // b ends exactly at the edge: fully visible
  });

  it("keeps the active tab in view on activation and after a resize, not on a plain scroll (D15)", () => {
    const g = group([["a", 100, 300], ["b", 300, 520]]);
    // b ends 20 px past the edge; the boxes here never move, so each reveal scrolls by those 20 px again.
    renderHook(() => useStripLayout(g.group, g.panels, none, "b"));
    expect(g.strip.scrollLeft).toBe(20);
    g.strip.dispatchEvent(new Event("scroll"));
    flushFrames();
    expect(g.strip.scrollLeft).toBe(20);
    act(() => resize!([{ target: g.strip }]));
    flushFrames();
    expect(g.strip.scrollLeft).toBe(40);
  });

  it("a queued scroll cannot suppress a resize's active-tab reveal", () => {
    const g = group([["a", 100, 300], ["b", 300, 520]]);
    renderHook(() => useStripLayout(g.group, g.panels, none, "b"));
    g.strip.dispatchEvent(new Event("scroll"));
    act(() => resize!([{ target: g.strip }]));
    flushFrames();
    expect(g.strip.scrollLeft).toBe(40); // revealed twice, 20 px each
  });

  it("a tab that widens moves the pins after it, with no reveal (its min-width is inline, not a strip resize)", async () => {
    const g = group([["p1", 100, 160], ["p2", 160, 220], ["c", 220, 510]]);
    Object.defineProperty(g.strip, "clientWidth", { value: 400 });
    const isPinned = pinnedIds("p1", "p2"); // stable, as App's is: a new one re-runs the effect, which reveals
    renderHook(() => useStripLayout(g.group, g.panels, isPinned, "c"));
    const p2 = g.byId.p2 as HTMLElement;
    expect(p2.style.left).toBe("60px");
    expect(observed).toEqual([g.strip]); // no ResizeObserver per tab (see the hook)
    await act(async () => {}); // the measure's own writes
    flushFrames();
    g.strip.scrollLeft = 0; // where a reveal of c (10 px past the edge) would show
    // useFullDatabase gives p1 a wider inline min-width: only p1's box changes, not the strip's.
    box(100, 190, g.byId.p1);
    box(190, 250, g.byId.p2);
    g.byId.p1.style.minWidth = "90px";
    await act(async () => {});
    expect(frames).toHaveLength(1);
    flushFrames();
    expect(p2.style.left).toBe("90px");
    expect(g.strip.style.scrollPaddingLeft).toBe("150px");
    expect(g.strip.scrollLeft).toBe(0);
    // The measure's own writes settle: a changed `left` schedules one more measure, which writes nothing new.
    await act(async () => {});
    flushFrames();
    await act(async () => {});
    expect(frames).toHaveLength(0);
    expect(g.strip.scrollLeft).toBe(0);
  });

  describe("while tabs slide to their places after one opens or closes", () => {
    let playing: { cancel: ReturnType<typeof vi.fn>; onfinish: (() => void) | null }[] = [];
    /** Tab `el` rests at [left, right) and is drawn `dx` px right of it, as a browser reports a running translateX. */
    function slide(el: HTMLElement, left: number, right: number, dx: number) {
      el.animate = (() => {
        const a = { cancel: vi.fn(), onfinish: null };
        playing.push(a);
        return a;
      }) as unknown as HTMLElement["animate"];
      box(left + dx, right + dx, el);
      el.style.transform = `matrix(1, 0, 0, 1, ${dx}, 0)`;
      animateTab(el, [], 150);
    }
    /** The end of the motion: the tab is drawn where it rests. */
    function rest(el: HTMLElement, left: number, right: number, i: number) {
      box(left, right, el);
      el.style.transform = "";
      playing[i].onfinish!();
    }
    const extent = (el: HTMLElement, scrollWidth: number, clientWidth = 400) => {
      Object.defineProperty(el, "scrollWidth", { value: scrollWidth, configurable: true });
      Object.defineProperty(el, "clientWidth", { value: clientWidth, configurable: true });
    };
    beforeEach(() => { playing = []; });

    it("a tab that has room is never counted or faded, though it is drawn past the edge", () => {
      const g = group([["a", 100, 300], ["b", 300, 480]]);
      extent(g.strip, 535);
      slide(g.byId.b, 300, 480, 135);
      const { result } = renderHook(() => useStripLayout(g.group, g.panels, none, "b"));
      const frame = g.group.element as HTMLElement;
      expect(result.current).toEqual([]);
      expect(frame.hasAttribute("data-q-fade-r")).toBe(false);
      expect(frame.hasAttribute("data-q-fits")).toBe(true); // no scroll thumb either
      expect(g.strip.scrollLeft).toBe(0); // and the strip is not scrolled after it
    });

    it("a tab out of view is counted, though it is still drawn inside the strip", () => {
      const g = group([["a", 100, 300], ["b", 400, 560]]);
      slide(g.byId.b, 400, 560, -135);
      const { result } = renderHook(() => useStripLayout(g.group, g.panels, none));
      expect(result.current).toEqual(["b"]);
    });

    it("the scroll thumb is sized at the end of the motion, not during it, and no menu hears a scroll", () => {
      const g = group([["a", 100, 300], ["b", 300, 480]]);
      const thumb = addThumb(g.group.element);
      const heard = vi.fn();
      window.addEventListener("scroll", heard, true); // how dismiss.ts and the pickers listen
      document.body.appendChild(g.group.element);
      try {
        extent(g.strip, 535);
        slide(g.byId.b, 300, 480, 135);
        thumb.style.width = "299px"; // what Dockview makes of the moving tabs
        renderHook(() => useStripLayout(g.group, g.panels, none));
        expect(thumb.style.width).toBe("299px");
        extent(g.strip, 400);
        act(() => rest(g.byId.b, 300, 480, 0));
        flushFrames();
        expect(thumb.style.width).toBe("0px");
        expect(heard).not.toHaveBeenCalled();
      } finally {
        window.removeEventListener("scroll", heard, true);
        g.group.element.remove();
      }
    });

    it("a reveal cut short by the motion is made at its end; a complete one is not made again", () => {
      for (const max of [5, 1000]) {
        playing = [];
        frames = [];
        const g = group([["a", 100, 300], ["b", 300, 520]]);
        let left = 0;
        let limit = max;
        Object.defineProperty(g.strip, "scrollLeft", {
          get: () => left,
          set: (v: number) => {
            left = Math.max(0, Math.min(limit, v));
            box(300 - left, 520 - left, g.byId.b);
          },
        });
        slide(g.byId.a, 100, 300, 60);
        const { unmount } = renderHook(() => useStripLayout(g.group, g.panels, none, "b"));
        expect(left).toBe(Math.min(max, 20));
        limit = 1000;
        if (max === 1000) g.strip.scrollLeft = 0; // the user scrolls back meanwhile
        act(() => rest(g.byId.a, 100, 300, 0));
        flushFrames();
        expect(left).toBe(max === 5 ? 20 : 0);
        unmount();
      }
    });

    it("a motion cut short ends too, and the end of an earlier one does not stop the next", () => {
      const g = group([["a", 100, 300]]);
      slide(g.byId.a, 100, 300, 135);
      renderHook(() => useStripLayout(g.group, g.panels, none));
      frames = [];
      slide(g.byId.a, 100, 300, 60);
      expect(playing[0].cancel).toHaveBeenCalled();
      expect(frames).toHaveLength(1);
      playing[0].onfinish!();
      expect(isTabMoving(g.byId.a)).toBe(true);
      settleTab(g.byId.a);
      expect(isTabMoving(g.byId.a)).toBe(false);
    });
  });

  it("the scroll thumb is sized again when tabs change in a strip that is already full", async () => {
    const g = group([["a", 100, 300], ["b", 300, 520]]);
    const thumb = addThumb(g.group.element);
    Object.defineProperty(g.strip, "clientWidth", { value: 400, configurable: true });
    Object.defineProperty(g.strip, "scrollWidth", { value: 500, configurable: true });
    g.strip.scrollLeft = 50;
    renderHook(() => useStripLayout(g.group, g.panels, none));
    expect(g.group.element.hasAttribute("data-q-fits")).toBe(false);
    expect([thumb.style.width, thumb.style.left]).toEqual(["320px", "40px"]);
    Object.defineProperty(g.strip, "scrollWidth", { value: 800, configurable: true });
    g.strip.appendChild(document.createElement("div"));
    await act(async () => {});
    flushFrames();
    expect([thumb.style.width, thumb.style.left]).toEqual(["200px", "25px"]);
  });

  it("re-measures when tabs are added to the strip", async () => {
    const g = group([["a", 100, 300]]);
    renderHook(() => useStripLayout(g.group, g.panels, none));
    g.strip.appendChild(document.createElement("div")); // Dockview adding a tab
    await act(async () => {});
    expect(frames.length).toBeGreaterThan(0);
  });

  it("no group or no strip: nothing hidden; unmounting removes every listener", () => {
    expect(renderHook(() => useStripLayout(undefined, [], none)).result.current).toEqual([]);
    const g = group([["a", 100, 300]]);
    const remove = vi.spyOn(g.strip, "removeEventListener");
    const { unmount } = renderHook(() => useStripLayout(g.group, g.panels, none));
    g.strip.dispatchEvent(new Event("scroll"));
    unmount();
    expect(disconnected).toBe(1);
    expect(remove).toHaveBeenCalledWith("scroll", expect.any(Function));
    expect(cancelAnimationFrame).toHaveBeenCalled(); // the pending frame is dropped
  });
});

describe("revealBy", () => {
  const strip = { left: 100, right: 500 };
  it("scrolls just enough to show the tab, right of the pins, and not at all when it is in view", () => {
    expect(revealBy(strip, { left: 200, right: 340 })).toBe(0);
    expect(revealBy(strip, { left: 420, right: 560 })).toBe(60);
    expect(revealBy(strip, { left: 40, right: 180 })).toBe(-60);
    expect(revealBy(strip, { left: 200, right: 340 }, 128)).toBe(-28);
  });
  it("a tab wider than the room shows its start", () => {
    expect(revealBy(strip, { left: 300, right: 480 }, 250)).toBe(-50);
    expect(revealBy({ left: 0, right: 100 }, { left: 20, right: 150 })).toBe(20);
    expect(revealBy({ left: 0, right: 100 }, { left: 0, right: 130 })).toBe(0);
  });
});

describe("writePx", () => {
  it("writes only a changed length, comparing numbers: a value the browser read back rounded is not rewritten", () => {
    // A style that reads px back as Chrome does: 6 significant digits.
    let stored = "";
    const writes: string[] = [];
    const style = {
      get left() { return stored === "" ? "" : `${Number(parseFloat(stored).toPrecision(6))}px`; },
      set left(v: string) { writes.push(v); stored = v; },
    } as unknown as CSSStyleDeclaration;
    writePx(style, "left", 143.0625);
    expect(writes).toEqual(["143.0625px"]);
    expect(style.left).not.toBe("143.0625px"); // rounded on the way back
    writePx(style, "left", 143.0625);
    expect(writes).toHaveLength(1); // the rounded read-back is the same length
    writePx(style, "left", 150);
    writePx(style, "left", null);
    writePx(style, "left", null);
    expect(writes).toEqual(["143.0625px", "150px", ""]);
  });
});

describe("stickyOffsets", () => {
  it("adds widths from the left while they stay within the share", () => {
    expect(stickyOffsets([128, 128, 128], 1000)).toEqual({ offsets: [0, 128, 256], covered: 384 });
    expect(stickyOffsets([128, 128, 128], 700)).toEqual({ offsets: [0, 128], covered: 256 });
    expect(stickyOffsets([128], 300)).toEqual({ offsets: [], covered: 0 });
    expect(stickyOffsets([], 1000)).toEqual({ offsets: [], covered: 0 });
  });
});
