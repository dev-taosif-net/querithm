// The motion of editor tabs when one opens or closes (Workspace.tsx), and what the strip's layout (hiddenTabs.ts) needs
// to know of it. A moving tab is drawn away from its place by a transform, and a transform counts in
// getBoundingClientRect and in the strip's scrollWidth: a strip measured then takes tabs for hidden, or for overflowing,
// that are neither. `tabRect` gives a tab's place without the motion; STRIP_SETTLED says when scrollWidth can be trusted again.

/** Sent to a strip each time the motion of one of its tabs ends, at its end or cut short. */
export const STRIP_SETTLED = "q-strip-settled";

const EASING = "cubic-bezier(0.16, 1, 0.3, 1)";
const running = new WeakMap<Element, { animation: Animation; strip: Element | null }>();

function ended(el: Element) {
  const strip = running.get(el)?.strip;
  running.delete(el);
  strip?.dispatchEvent(new Event(STRIP_SETTLED));
}

/** Whether a tab is drawn away from its place right now. */
export const isTabMoving = (el: Element) => running.has(el);

/** Puts a tab in its place at once, if it is moving. */
export function settleTab(el: HTMLElement) {
  const now = running.get(el);
  if (!now) return;
  now.animation.cancel();
  ended(el);
}

/** Moves a tab; a motion it is still in ends first. */
export function animateTab(el: HTMLElement, frames: Keyframe[], duration: number) {
  settleTab(el);
  const animation = el.animate(frames, { duration, easing: EASING });
  // The strip is kept from the start: a tab closed while it moves has left it by the end.
  running.set(el, { animation, strip: el.parentElement });
  animation.onfinish = () => {
    if (running.get(el)?.animation === animation) ended(el);
  };
}

/** The sideways part of a computed `transform`: "matrix(a, b, c, d, x, y)" or "matrix3d(… x at 13 …)". */
export function translateXOf(transform: string): number {
  const v = transform.slice(transform.indexOf("(") + 1).split(",").map(parseFloat);
  const x = transform.startsWith("matrix3d(") ? v[12] : transform.startsWith("matrix(") ? v[4] : 0;
  return Number.isFinite(x) ? x : 0;
}

/** Where a tab is laid out across the strip: its box, without the motion it is in. */
export function tabRect(el: Element): { left: number; right: number; width: number } {
  const { left, right, width } = el.getBoundingClientRect();
  if (!isTabMoving(el)) return { left, right, width };
  const x = translateXOf(getComputedStyle(el).transform);
  return { left: left - x, right: right - x, width };
}
