// Go to column's landing mark (§12): a band over the column the grid just scrolled to, header and rows, that pulses
// twice in the accent color and fades out, so the eye finds the column. Plain DOM in the grid's own box (its own
// stacking context, so the auto-hide Explorer flyout and Glide's search box paint over it): no React state, so the pulse
// never renders the panel. It follows the column while the grid scrolls or the panel resizes (`reposition`) and goes
// away on its own.

/** How long the band shows (the CSS animation's length; a timer removes it too, in case no animationend comes). */
export const FLASH_MS = 1600;

export interface FlashRect {
  left: number;
  top: number;
  width: number;
  height: number;
  /** The header's height: the band is stronger over the header. */
  head: number;
}

interface Rect {
  x: number;
  y: number;
  width: number;
  height: number;
}

/**
 * The band's place on screen: the column's header bounds (`head`, from the grid's getBounds) cut to the grid's box,
 * right of the row numbers (`dataLeft`), down to the grid's bottom. Null when nothing of the column shows.
 */
export function columnFlashRect(head: Rect | undefined, box: { left: number; right: number; bottom: number }, dataLeft: number): FlashRect | null {
  if (!head) return null;
  const left = Math.max(head.x, dataLeft, box.left);
  const right = Math.min(head.x + head.width, box.right);
  if (right - left < 2 || box.bottom <= head.y) return null;
  return { left, top: head.y, width: right - left, height: box.bottom - head.y, head: head.height };
}

export interface ColumnFlash {
  /** Measures again and moves the band (the grid scrolled or laid out); hides it while the column is out of view. */
  reposition(): void;
  /** Removes the band now (another jump, the grid going away). Safe to call twice. */
  stop(): void;
}

export interface FlashOptions {
  /**
   * Where the band is placed (the grid's box: `position: relative`, its own stacking context): `measure` gives window
   * coordinates, which are moved to the host's. The body when not given.
   */
  host?: HTMLElement;
  /** The calm variant (no pulse, one steady fade): the app's "Reduce visual effects" is on. */
  calm?: boolean;
}

/**
 * Starts the band, hidden until the first `reposition` (call it once the grid has drawn the scroll). `onEnd` is called
 * once when the band goes by itself (its animation ended, or the timer), never on `stop`.
 */
export function startColumnFlash(measure: () => FlashRect | null, col: number, onEnd?: () => void, opts: FlashOptions = {}): ColumnFlash {
  const host = opts.host ?? document.body;
  const el = document.createElement("div");
  el.className = opts.calm ? "q-col-flash q-col-flash-calm" : "q-col-flash";
  el.setAttribute("aria-hidden", "true");
  el.dataset.qColFlash = String(col);
  el.style.visibility = "hidden";
  let done = false;
  const stop = () => {
    if (done) return;
    done = true;
    window.clearTimeout(timer);
    el.remove();
  };
  const ended = () => {
    if (done) return;
    stop();
    onEnd?.();
  };
  const timer = window.setTimeout(ended, FLASH_MS + 200);
  el.addEventListener("animationend", ended);
  host.appendChild(el);
  return {
    reposition() {
      if (done) return;
      const r = measure();
      if (!r) {
        el.style.visibility = "hidden";
        return;
      }
      const s = el.style;
      // Read with the band's own measure (both on the reposition frame, never on the scroll event).
      const at = host.getBoundingClientRect();
      s.left = `${r.left - at.left}px`;
      s.top = `${r.top - at.top}px`;
      s.width = `${r.width}px`;
      s.height = `${r.height}px`;
      s.setProperty("--q-flash-head", `${r.head}px`);
      s.visibility = "";
    },
    stop,
  };
}
