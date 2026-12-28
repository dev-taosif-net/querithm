// How the edit bar comes in below the results toolbar and goes out again (§12 "Edit mode"): the toolbar stays, the bar
// slides out from under it, and the rows hold still.
//
// The panel takes its final layout at once: the grid gets one new size, and it scrolls by the bar's height so that every
// row stays where it was on the screen. The grid draws that a frame or two late, so a picture of it from before the
// change lies over it until the slide has ended. Nothing waits for the motion: the edit mode, the focus and the keys are
// there from the first frame, the picture takes no pointer events, and if any part of this fails the panel is right.

import { useSettings } from "../store/settings";

/** The edit bar's height: a 28 px row and the 3 px environment rule. */
export const EDIT_BAR_PX = 31;
const OPEN_MS = 180;
const CLOSE_MS = 150;
/** Closing uncovers a strip of the grid itself, under the header: the slide waits until the grid has drawn it (one frame
 *  showed two rows over each other without this). Opening uncovers nothing. */
const CLOSE_AFTER_MS = 40;
/** Soft at both ends: the app's usual curve would move half of the 31 px in the first frame. */
const CURVE = "cubic-bezier(0.25, 0.1, 0.1, 1)";
/** Frames the grid gets to draw its new size and scroll position before the picture over it goes. */
const SETTLE_FRAMES = 3;
/** A picture taken for a change that did not come is dropped. */
const STALE_MS = 250;

/**
 * How far the grid scrolls when the bar opens above it, 0 to 31 px; what is missing to 31 is how far the rows move down.
 * `hold`: the rows may stay (false: the cursor's cell would end up below the header, so the rows move with the bar).
 */
export function scrollForOpen(top: number, viewport: number, content: number, hold: boolean): number {
  // At the very top the rows move with the bar: held still, the first one would be hidden.
  if (!hold || top <= 0) return 0;
  return Math.max(0, Math.min(EDIT_BAR_PX, content - (viewport - EDIT_BAR_PX) - top));
}

/** How far the grid scrolls back when the bar closes. */
export const scrollForClose = (top: number) => Math.max(0, Math.min(EDIT_BAR_PX, top));

/** A copy of an element for the picture: no name, role, id or test hook, so nothing finds it twice. */
function still(el: Element): HTMLElement {
  const copy = el.cloneNode(true) as HTMLElement;
  for (const e of [copy, ...copy.querySelectorAll("*")]) {
    for (const { name } of [...e.attributes]) if (name === "id" || name === "role" || name.startsWith("data-q-") || name.startsWith("aria-")) e.removeAttribute(name);
  }
  return copy;
}

function layer(top: number, z: number): HTMLElement {
  const el = document.createElement("div");
  el.style.cssText = `position:absolute;left:0;right:0;top:${top}px;z-index:${z}`;
  return el;
}

/** The part of a canvas from `from` px (CSS) down, as a new canvas of the same size on screen. */
function pictureOf(src: HTMLCanvasElement, from = 0): HTMLCanvasElement | null {
  const width = src.offsetWidth, height = src.offsetHeight - from;
  if (!(width > 0) || !(height > 0) || !src.width || !src.height) return null;
  const scale = src.height / src.offsetHeight;
  const out = document.createElement("canvas");
  out.width = src.width;
  out.height = Math.round(height * scale);
  out.style.cssText = `display:block;width:${width}px;height:${height}px`;
  const ctx = out.getContext("2d");
  if (!ctx) return null;
  ctx.drawImage(src, 0, -Math.round(from * scale));
  return out;
}

interface Pending {
  to: boolean;
  at: number;
  /** The picture's parts, null where the panel shows no single grid (stacked, side by side, a comparison). */
  head: HTMLElement | null;
  rows: HTMLElement | null;
  bar: HTMLElement | null;
  height: number;
  /** The grid's scroll position from before, and how far it scrolls to hold the rows. */
  scroller: HTMLElement | null;
  top: number;
  scroll: number;
}

/**
 * The motion of one results panel. `before` runs in the handler that opens or closes the bar, `after` when the panel has
 * its new layout (a layout effect); a change without a `before` (another set shown, a new run) moves nothing.
 *
 * The elements, all below the panel's root: `[data-q-edit-stage]` (empty, 0 px high, directly above the bar's place; it
 * holds the picture), `[data-q-edit-bar]` with the sliding part as its only child, `[data-q-results-notice]` and
 * `[data-q-results-body]`.
 */
export class EditBarMotion {
  private pending: Pending | null = null;
  private expiry: ReturnType<typeof setTimeout> | undefined;
  private anims: Animation[] = [];
  private timers: ReturnType<typeof setTimeout>[] = [];
  private frame = 0;
  private stage: HTMLElement | null = null;
  /** While it moves: where from and to (0 closed, 1 open), and how far the rows move in all. */
  private moving: { from: number; to: number; shift: number } | null = null;

  /** The panel's ref itself, not a function made in its render: that would keep that render's rows for the panel's life. */
  constructor(private readonly ref: { readonly current: HTMLElement | null }) {}

  /** For an effect to return: made here for the same reason. */
  readonly cleanup = () => this.stop();

  /** Where the bar is now, 0 to 1. */
  private progress(): number | null {
    if (!this.moving) return null;
    const { from, to } = this.moving;
    const p = this.anims[0]?.effect?.getComputedTiming().progress;
    return from + (to - from) * (typeof p === "number" ? p : 1);
  }

  /** `single`: one grid fills the panel. `hold`: see `scrollForOpen`. */
  before(to: boolean, { single, hold }: { single: boolean; hold: boolean }) {
    this.drop();
    const root = this.ref.current;
    const body = root?.querySelector<HTMLElement>("[data-q-results-body]");
    if (!root || !body || typeof body.animate !== "function") return;
    const notice = root.querySelector<HTMLElement>("[data-q-results-notice]");
    const bar = root.querySelector<HTMLElement>("[data-q-edit-bar] > *");
    const p: Pending = { to, at: performance.now(), head: null, rows: null, bar: !to && bar ? still(bar) : null, height: 0, scroller: null, top: 0, scroll: 0 };
    const [main, header] = single ? body.querySelectorAll<HTMLCanvasElement>(".dvn-underlay canvas") : [];
    const scroller = single ? body.querySelector<HTMLElement>(".dvn-scroller") : null;
    const base = to ? 0 : EDIT_BAR_PX;
    const noticePx = notice?.offsetHeight ?? 0;
    p.height = base + noticePx + body.offsetHeight;
    if (main && header && scroller) {
      const rows = pictureOf(main, header.offsetHeight);
      const head = pictureOf(header);
      if (rows && head) {
        p.rows = layer(base + noticePx + header.offsetHeight, 0);
        p.rows.append(rows);
        p.head = layer(0, 1);
        if (notice && noticePx) p.head.append(still(notice));
        p.head.append(head);
        // The shade under the header of a scrolled grid.
        const shade = main.parentElement?.querySelector("#shadow-y");
        if (shade) {
          const copy = still(shade);
          copy.style.top = `${noticePx + header.offsetHeight - 1}px`;
          p.head.append(copy);
        }
        p.scroller = scroller;
        p.top = scroller.scrollTop;
        p.scroll = to ? scrollForOpen(p.top, scroller.clientHeight, scroller.scrollHeight, hold) : scrollForClose(p.top);
      }
    }
    this.pending = p;
    this.expiry = setTimeout(() => this.drop(), STALE_MS);
  }

  /** The panel has its new layout; `open`: with the bar. */
  after(open: boolean) {
    const p = this.pending;
    const was = this.progress();
    // A turn in the middle of a move goes back the way it came.
    const turned = p && this.moving && this.moving.to === (p.to ? 0 : 1) ? this.moving : null;
    this.stop();
    if (!p || p.to !== open || performance.now() - p.at > STALE_MS) return;
    const root = this.ref.current;
    const stage = root?.querySelector<HTMLElement>("[data-q-edit-stage]");
    if (!root || !stage) return;
    const from = was ?? (open ? 0 : 1);
    const to = open ? 1 : 0;
    const scroll = turned ? EDIT_BAR_PX - turned.shift : p.scroll;
    const shift = p.rows ? EDIT_BAR_PX - scroll : EDIT_BAR_PX;
    const calm = useSettings.getState().reducedDecorations || (window.matchMedia?.("(prefers-reduced-motion: reduce)")?.matches ?? false);
    const ms = calm ? 0 : Math.max(80, (open ? OPEN_MS : CLOSE_MS) * Math.abs(to - from));
    const wait = calm || open || turned || !p.rows ? 0 : CLOSE_AFTER_MS;
    const move = (el: Element | null | undefined, a: number, b: number) => {
      if (el) this.anims.push(el.animate([{ transform: `translateY(${a}px)` }, { transform: `translateY(${b}px)` }], { duration: ms, delay: wait, easing: CURVE, fill: "both" }));
    };

    const bar = open ? root.querySelector("[data-q-edit-bar] > *") : p.bar;
    move(bar, (from - 1) * EDIT_BAR_PX, (to - 1) * EDIT_BAR_PX);
    if (p.head && p.rows) {
      const box = layer(0, 0);
      box.style.height = `${p.height}px`;
      box.style.overflow = "hidden";
      box.append(p.rows, p.head);
      const body = root.querySelector("[data-q-results-body]");
      if (p.bar) {
        const at = layer(0, 2);
        at.append(p.bar);
        box.append(at);
      }
      stage.append(box);
      this.stage = stage;
      const base = open ? 0 : 1; // where the bar was when the picture was taken
      move(p.head, from * EDIT_BAR_PX, to * EDIT_BAR_PX);
      move(p.rows, shift * (from - base), shift * (to - base));
      // Beside the grid (the cell viewer): the real panel, which has its new place already.
      for (const el of [...(body?.children ?? [])].slice(1)) move(el, (from - to) * EDIT_BAR_PX, 0);
      this.scrollTo(p.scroller!, p.top + (open ? scroll : -scroll));
    } else {
      // Several grids: everything below the bar moves with it.
      if (p.bar) {
        const box = layer(0, 2);
        box.style.height = `${EDIT_BAR_PX}px`;
        box.style.overflow = "hidden";
        box.append(p.bar);
        stage.append(box);
        this.stage = stage;
      }
      for (const el of root.querySelectorAll("[data-q-results-notice], [data-q-results-body]")) move(el, (from - to) * EDIT_BAR_PX, 0);
    }
    this.moving = { from, to, shift };
    // A timer, not the animation's end: a minimized window draws no frames, and the picture must go all the same.
    this.timers.push(setTimeout(() => this.settle(SETTLE_FRAMES), wait + ms), setTimeout(() => this.stop(), wait + ms + 400));
  }

  /** The grid learns its new height a frame late, and until then its end may be too near for the position. */
  private scrollTo(el: HTMLElement, top: number) {
    let tries = 12;
    const go = () => {
      this.frame = 0;
      el.scrollTop = top;
      if (Math.abs(el.scrollTop - top) > 1 && --tries > 0) this.frame = requestAnimationFrame(go);
    };
    go();
  }

  private settle(frames: number) {
    cancelAnimationFrame(this.frame);
    if (frames <= 0) return this.stop();
    this.frame = requestAnimationFrame(() => this.settle(frames - 1));
  }

  private drop() {
    clearTimeout(this.expiry);
    this.pending = null;
  }

  /** Ends the motion at once: the panel shows as it is. */
  stop() {
    this.drop();
    cancelAnimationFrame(this.frame);
    this.timers.forEach(clearTimeout);
    this.anims.forEach((a) => a.cancel());
    this.stage?.replaceChildren();
    this.timers = [];
    this.anims = [];
    this.stage = null;
    this.moving = null;
  }
}
