// Ctrl+wheel over the SQL editor changes the editor font size, over a results grid the grid font size, one pixel per
// wheel notch (docs/plans/font-picker.md §5). Elsewhere Ctrl+wheel does nothing in the desktop app: Tauri leaves
// zoomHotkeysEnabled off, so WebView2 is built with its zoom control off and never page-zooms on Ctrl+wheel; the
// window's own scale stays Ctrl+= / Ctrl+- / Ctrl+0 (Interface scale). In a browser (dev bridge) the browser would zoom
// the page, so the handled event is cancelled; that needs a non-passive listener, which React's onWheel is not.
// A non-passive wheel listener makes the browser wait for the main thread before it scrolls that area, so the
// listeners exist only while Ctrl is held (a keydown / keyup of Control on the window): a plain wheel over the grid
// still scrolls without the page's involvement. They are in the capture phase on the surface's own element, so Monaco
// and Glide never see a handled event (Monaco scrolls on Ctrl+wheel while its own mouseWheelZoom is off). A touchpad
// pinch, which sends Ctrl+wheel without a Ctrl key press, is not handled.
import { stepFontSize } from "../settings/fontSettings";
import { announce } from "../store/announce";
import { useSettings } from "../store/settings";

/** Wheel distance per size step in px: one mouse notch (100 in Chromium, 120 on some mice) is one step; smaller
 *  deltas (a smooth-scrolling wheel or touchpad) step every 50 px of travel. */
export const WHEEL_STEP_PX = 50;
/** Travel that built up this long ago is dropped: a new gesture starts from nothing. */
export const WHEEL_GESTURE_MS = 500;
/** The size is said once the wheel has been still this long, not once per notch. */
const ANNOUNCE_QUIET_MS = 400;

/** A wheel "line" in px (a mouse notch is 3 lines, about 100 px, as Chromium reports it in pixels). */
const LINE_PX = 33;

/** The wheel's vertical travel in px, whatever unit the event uses. */
function deltaPx(e: Pick<WheelEvent, "deltaY" | "deltaMode">): number {
  return e.deltaMode === 1 ? e.deltaY * LINE_PX : e.deltaMode === 2 ? e.deltaY * 400 : e.deltaY;
}

let sayTimer: ReturnType<typeof setTimeout> | undefined;
/** Says only the last size of a burst of steps (a polite status message, never one per notch). */
function sayLater(text: string) {
  clearTimeout(sayTimer);
  sayTimer = setTimeout(() => announce(text), ANNOUNCE_QUIET_MS);
}

/**
 * The Ctrl+wheel handler of one surface. Wheel up makes the text larger. Travel builds up until a step's worth, so a
 * smooth wheel does not jump many sizes at once; a change of direction or a pause starts again.
 */
export function fontWheelHandler(surface: "editor" | "grid", say: (text: string) => void = sayLater, now: () => number = () => performance.now()): (e: WheelEvent) => void {
  let travel = 0;
  let last = -Infinity;
  return (e) => {
    if (!e.ctrlKey || e.deltaY === 0) return;
    e.preventDefault();
    e.stopPropagation();
    // Before the settings load the start cache's sizes are on screen, not the store's defaults: a step from those would
    // say a size that is never shown, and the load would undo it.
    if (!useSettings.getState().loaded) return;
    const d = deltaPx(e);
    const t = now();
    if (Math.sign(d) !== Math.sign(travel) || t - last > WHEEL_GESTURE_MS) travel = 0;
    last = t;
    travel += d;
    if (Math.abs(travel) < WHEEL_STEP_PX) return;
    travel = 0;
    stepFontSize(surface, d < 0 ? 1 : -1, say);
  };
}

// ---- Listeners only while Ctrl is held.

const OPTS: AddEventListenerOptions = { capture: true, passive: false };
const surfaces = new Map<HTMLElement, (e: WheelEvent) => void>();
let armed = false;
let watching = false;

function arm(on: boolean) {
  if (armed === on) return;
  armed = on;
  for (const [el, h] of surfaces) {
    if (on) el.addEventListener("wheel", h, OPTS);
    else el.removeEventListener("wheel", h, OPTS);
  }
}

/** Ctrl down or up (also seen on another key's event, which carries the modifier state), and away from the window. */
function watchCtrl() {
  if (watching || typeof window === "undefined") return;
  watching = true;
  const onKey = (e: KeyboardEvent) => arm(e.type === "keydown" ? e.ctrlKey || e.key === "Control" : e.ctrlKey && e.key !== "Control");
  window.addEventListener("keydown", onKey, true);
  window.addEventListener("keyup", onKey, true);
  window.addEventListener("blur", () => arm(false));
}

/** Makes `el` a Ctrl+wheel font surface. Returns the remover. */
export function installFontWheel(el: HTMLElement, surface: "editor" | "grid"): () => void {
  watchCtrl();
  const h = fontWheelHandler(surface);
  surfaces.set(el, h);
  if (armed) el.addEventListener("wheel", h, OPTS);
  return () => {
    el.removeEventListener("wheel", h, OPTS);
    if (surfaces.get(el) === h) surfaces.delete(el);
  };
}
