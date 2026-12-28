// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { EDIT_BAR_PX, EditBarMotion, scrollForClose, scrollForOpen } from "../editBarMotion";
import { useSettings } from "../../store/settings";

describe("how far the grid scrolls so that the rows hold still", () => {
  it.each([
    ["scrolled: by the whole bar", 700, true, 31],
    ["at the very top the rows move with the bar", 0, true, 0],
    ["the cursor's cell would be covered: they move too", 700, false, 0],
    ["at the end: the shorter view gives the room", 1000, true, 31],
    ["a few px down: still by the whole bar", 5, true, 31],
  ])("%s", (_name, top, hold, px) => expect(scrollForOpen(top, 400, 1400, hold)).toBe(px));
  it("rows that fit the view have no way to scroll: they move by what is missing", () => {
    expect(scrollForOpen(0, 400, 300, true)).toBe(0);
    expect(scrollForOpen(3, 400, 390, true)).toBe(18); // 390 - 369 - 3
  });
  it("closing scrolls back, never past the top", () => {
    expect([scrollForClose(731), scrollForClose(12), scrollForClose(0)]).toEqual([31, 12, 0]);
  });
});

describe("EditBarMotion", () => {
  type Fake = { el: Element; from: string; to: string; ms: number; delay: number; progress: number; cancelled: boolean };
  let anims: Fake[];
  let root: HTMLElement;
  let frames: (() => void)[];
  let calm = false;
  let motion: EditBarMotion;

  const px = (el: HTMLElement, name: string, value: number) => Object.defineProperty(el, name, { configurable: true, value });
  const canvas = (w: number, h: number) => {
    const c = document.createElement("canvas");
    c.width = w * 2; c.height = h * 2; // a 200 % screen
    px(c, "offsetWidth", w); px(c, "offsetHeight", h);
    return c;
  };
  /** The results panel as ResultsPanel draws it. */
  const build = (open: boolean, grids = 1, top = 700) => {
    root = document.createElement("div");
    root.innerHTML = `<div data-q-edit-stage></div>${open ? '<div data-q-edit-bar><div><button id="x" data-q-edit-cancel aria-label="Cancel">Cancel</button></div></div>' : ""}<div data-q-results-notice></div><div data-q-results-body></div>`;
    const body = root.querySelector<HTMLElement>("[data-q-results-body]")!;
    px(body, "offsetHeight", 400);
    for (let i = 0; i < grids; i++) {
      const pane = document.createElement("div");
      pane.innerHTML = '<div class="dvn-underlay"><div id="shadow-y"></div></div><div class="dvn-scroller"></div>';
      pane.querySelector(".dvn-underlay")!.prepend(canvas(600, 400), canvas(600, 28));
      const s = pane.querySelector<HTMLElement>(".dvn-scroller")!;
      px(s, "clientHeight", 400); px(s, "scrollHeight", 2000);
      s.scrollTop = top;
      body.append(pane);
    }
    document.body.replaceChildren(root);
  };
  const setBar = (open: boolean) => {
    root.querySelector("[data-q-edit-bar]")?.remove();
    if (open) root.querySelector("[data-q-edit-stage]")!.insertAdjacentHTML("afterend", "<div data-q-edit-bar><div></div></div>");
  };
  const stage = () => root.querySelector("[data-q-edit-stage]")!;
  const scroller = () => root.querySelector<HTMLElement>(".dvn-scroller")!;
  const live = () => anims.filter((a) => !a.cancelled);
  const moves = () => live().map((a) => [a.from, a.to]);
  const y = (n: number) => `translateY(${n}px)`;
  const runFrames = (n: number) => { for (let i = 0; i < n; i++) frames.splice(0).forEach((f) => f()); };

  beforeEach(() => {
    vi.useFakeTimers();
    anims = []; frames = []; calm = false;
    vi.stubGlobal("requestAnimationFrame", (f: () => void) => frames.push(f));
    vi.stubGlobal("cancelAnimationFrame", (id: number) => { if (id) frames[id - 1] = () => {}; });
    vi.stubGlobal("matchMedia", () => ({ matches: calm }));
    HTMLCanvasElement.prototype.getContext = vi.fn(() => ({ drawImage: vi.fn() })) as never;
    Element.prototype.animate = vi.fn(function (this: Element, k: { transform: string }[], o: { duration: number; delay: number }) {
      const a: Fake = { el: this, from: k[0].transform, to: k[1].transform, ms: o.duration, delay: o.delay, progress: 0, cancelled: false };
      anims.push(a);
      return { cancel: () => void (a.cancelled = true), effect: { getComputedTiming: () => ({ progress: a.progress }) } };
    }) as never;
    motion = new EditBarMotion({ get current() { return root; } });
  });
  afterEach(() => {
    motion.stop();
    vi.useRealTimers();
    vi.unstubAllGlobals();
    delete (Element.prototype as { animate?: unknown }).animate;
  });

  it("opening: the grid scrolls at once by the bar's height, the header's picture moves with the bar, the rows' picture does not move", () => {
    build(false);
    motion.before(true, { single: true, hold: true });
    setBar(true);
    motion.after(true);
    expect(scroller().scrollTop).toBe(731);
    expect(moves()).toEqual([[y(-31), y(0)], [y(0), y(31)], [y(0), y(0)]]); // the bar, the header, the rows
    expect(live()[0]).toMatchObject({ ms: 180, delay: 0 });
    expect(stage().querySelectorAll("canvas")).toHaveLength(2);
    // The picture is a picture: nothing in it can be found by id, name or role.
    expect(stage().querySelector("[id], [role], [aria-label], [data-q-edit-cancel]")).toBeNull();
  });

  it("the picture goes when the slide has ended and the grid had three frames to draw; nothing is left behind", () => {
    build(false);
    motion.before(true, { single: true, hold: true });
    setBar(true);
    motion.after(true);
    vi.advanceTimersByTime(180);
    runFrames(2);
    expect(stage().childElementCount).toBe(1);
    runFrames(1);
    expect(stage().childElementCount).toBe(0);
    expect(live()).toEqual([]);
    expect(vi.getTimerCount()).toBe(0);
  });

  it("a window that draws no frames (minimized) loses the picture all the same", () => {
    build(false);
    motion.before(true, { single: true, hold: true });
    setBar(true);
    motion.after(true);
    vi.advanceTimersByTime(600);
    expect(stage().childElementCount).toBe(0);
  });

  it("closing: the bar's copy leaves, inert and nameless; the slide waits until the grid has drawn the strip it uncovers", () => {
    build(true, 1, 731);
    motion.before(false, { single: true, hold: true });
    setBar(false);
    motion.after(false);
    expect(scroller().scrollTop).toBe(700);
    expect(moves()).toEqual([[y(0), y(-31)], [y(31), y(0)], [y(0), y(0)]]);
    expect(live()[0]).toMatchObject({ ms: 150, delay: 40 });
    expect(stage().textContent).toBe("Cancel");
    expect(stage().querySelector("[id], [aria-label], [data-q-edit-cancel]")).toBeNull();
  });

  it("at the top the rows go down with the bar and up again", () => {
    build(false, 1, 0);
    motion.before(true, { single: true, hold: true });
    setBar(true);
    motion.after(true);
    expect(scroller().scrollTop).toBe(0);
    expect(moves()[2]).toEqual([y(0), y(31)]);
    motion.stop();
    motion.before(false, { single: true, hold: true });
    setBar(false);
    motion.after(false);
    expect(moves()[2]).toEqual([y(0), y(-31)]);
  });

  it("turned around in the middle: it goes back from where it is, in less time", () => {
    build(false);
    motion.before(true, { single: true, hold: true });
    setBar(true);
    motion.after(true);
    live()[0].progress = 0.5;
    motion.before(false, { single: true, hold: true });
    setBar(false);
    motion.after(false);
    expect(moves()).toEqual([[y(-15.5), y(-31)], [y(15.5), y(0)], [y(0), y(0)]]);
    expect(live()[0]).toMatchObject({ ms: 80, delay: 0 });
    expect(scroller().scrollTop).toBe(700);
    expect(stage().childElementCount).toBe(1); // one picture, not two
  });

  it("several grids: no picture, everything below the bar moves with it and nothing scrolls", () => {
    build(false, 2);
    motion.before(true, { single: false, hold: true });
    setBar(true);
    motion.after(true);
    expect(stage().childElementCount).toBe(0);
    expect(moves()).toEqual([[y(-31), y(0)], [y(-31), y(0)], [y(-31), y(0)]]);
    expect(scroller().scrollTop).toBe(700);
  });

  it("the app's own Reduce visual effects setting stops the slide too", () => {
    useSettings.setState({ reducedDecorations: true });
    try {
      motion.before(true, { single: true, hold: true });
      motion.after(true);
      expect(anims.every((a) => a.ms === 0)).toBe(true);
    } finally {
      useSettings.setState({ reducedDecorations: false });
    }
  });

  it("reduced motion: no slide, but the rows still hold still and the picture covers the late redraw", () => {
    calm = true;
    build(false);
    motion.before(true, { single: true, hold: true });
    setBar(true);
    motion.after(true);
    expect(live().every((a) => a.ms === 0 && a.delay === 0)).toBe(true);
    expect(scroller().scrollTop).toBe(731);
    expect(stage().childElementCount).toBe(1);
    vi.advanceTimersByTime(0);
    runFrames(3);
    expect(stage().childElementCount).toBe(0);
  });

  it("edit mode that begins or ends by itself moves nothing; a change that never came leaves no picture for a later one", () => {
    build(false);
    motion.after(true);
    expect(anims).toEqual([]);
    motion.before(true, { single: true, hold: true });
    vi.advanceTimersByTime(300);
    expect(vi.getTimerCount()).toBe(0);
    motion.after(true);
    expect(anims).toEqual([]);
    motion.before(true, { single: true, hold: true });
    motion.after(false); // the other way than asked
    expect(anims).toEqual([]);
  });

  it("the grid learns its new height late: the position is set again until it holds", () => {
    build(false, 1, 1600);
    let max = 1600;
    let top = 1600;
    Object.defineProperty(scroller(), "scrollTop", { configurable: true, get: () => top, set: (v: number) => void (top = Math.min(v, max)) });
    motion.before(true, { single: true, hold: true });
    setBar(true);
    motion.after(true);
    expect(top).toBe(1600);
    max = 1631;
    runFrames(1);
    expect(top).toBe(1600 + EDIT_BAR_PX);
  });
});
