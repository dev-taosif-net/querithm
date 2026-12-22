// The window buttons of the two-row title bar (plan S4, docs/AuditReport/2026-12-21-two-row-top-bar.md §4): Minimize,
// Maximize / Restore down and Close, drawn by the app because the window has no system title bar (chrome.rs). Windows
// and Linux: macOS keeps its traffic lights over row 1, and the system's title bar has its own buttons.
//
// - 46 × 32 px like the system's; Close turns #c42b1c with a white glyph on hover. The colours are the caption tokens in
//   tokens.css's `html {}` block, so every App Theme has them (contrast.test.ts).
// - Not in the Tab order (tabIndex -1) and a press takes no focus (mousedown default prevented): the editor keeps it, as
//   with the system's buttons. Alt+F4, Win+Up / Down and the taskbar stay the keyboard's way.
// - Close asks the window to close, which goes through the shell's held close (close.rs, H4): open transactions, staged
//   edits and running queries are asked about first. Never destroy, which would skip that (the webview may not).
// - Maximized or not is read here only: a re-read 100 ms after the last resize, so dragging an edge re-renders nothing
//   above this leaf. Whether the window is focused goes on `<html data-window-focused>`, so the glyphs dim in CSS with
//   no React state.
// - In the browser (`?chrome=win`, the UI smoke) the buttons are drawn and do nothing.
import { useEffect, useState, type MouseEvent } from "react";
import { getCurrentWindow } from "@tauri-apps/api/window";
import { isTauri } from "../ipc/transport";

/** The current window, or null in the browser (or when the page has no window metadata: the buttons then do nothing
 *  rather than take the screen down with them). */
function appWindow() {
  if (!isTauri) return null;
  try {
    return getCurrentWindow();
  } catch {
    return null;
  }
}

/** How long after the last resize the maximized state is read again. */
export const MAXIMIZED_READ_MS = 100;

/** A press on a window button never takes focus from the editor. */
const keepFocus = (e: MouseEvent) => e.preventDefault();

/** Puts the window's focus on `<html data-window-focused>`; returns the cleanup. */
function followWindowFocus(): () => void {
  const root = document.documentElement;
  const set = (focused: boolean) => root.setAttribute("data-window-focused", String(focused));
  const onFocus = () => set(true);
  const onBlur = () => set(false);
  set(document.hasFocus());
  window.addEventListener("focus", onFocus);
  window.addEventListener("blur", onBlur);
  return () => {
    window.removeEventListener("focus", onFocus);
    window.removeEventListener("blur", onBlur);
  };
}

/** Glyphs: 10 px, 1 px stroke, crisp edges, drawn on the pixel grid (half-pixel lines). */
function Glyph({ kind }: { kind: "minimize" | "maximize" | "restore" | "close" }) {
  return (
    <svg width="10" height="10" viewBox="0 0 10 10" aria-hidden="true" fill="none" stroke="currentColor" strokeWidth="1" shapeRendering="crispEdges">
      {kind === "minimize" && <path d="M0 5.5H10" />}
      {kind === "maximize" && <rect x="0.5" y="0.5" width="9" height="9" />}
      {kind === "restore" && (
        <>
          <rect x="0.5" y="2.5" width="7" height="7" />
          <path d="M2.5 2.5V0.5H9.5V7.5H7.5" />
        </>
      )}
      {kind === "close" && <path d="M0.5 0.5L9.5 9.5M9.5 0.5L0.5 9.5" shapeRendering="geometricPrecision" />}
    </svg>
  );
}

export function WindowControls() {
  const [maximized, setMaximized] = useState(false);

  useEffect(() => followWindowFocus(), []);

  useEffect(() => {
    const w = appWindow();
    if (!w) return;
    let gone = false;
    let timer: ReturnType<typeof setTimeout> | undefined;
    let unlisten: (() => void) | undefined;
    const read = () => void w.isMaximized().then((m) => !gone && setMaximized(m), () => {});
    read();
    w.onResized(() => {
      clearTimeout(timer);
      timer = setTimeout(read, MAXIMIZED_READ_MS);
    }).then(
      (u) => (gone ? u() : (unlisten = u)),
      () => {},
    );
    return () => {
      gone = true;
      clearTimeout(timer);
      unlisten?.();
    };
  }, []);

  const button = "q-caption-btn h-[32px] w-[46px] flex items-center justify-center shrink-0";
  return (
    <div className="q-caption relative z-50 flex h-[32px] shrink-0 self-start" data-q-window-controls="">
      <button type="button" tabIndex={-1} className={button} aria-label="Minimize" title="Minimize" onMouseDown={keepFocus} onClick={() => void appWindow()?.minimize().catch(() => {})}>
        <Glyph kind="minimize" />
      </button>
      <button
        type="button"
        tabIndex={-1}
        className={button}
        aria-label={maximized ? "Restore down" : "Maximize"}
        title={maximized ? "Restore down" : "Maximize"}
        onMouseDown={keepFocus}
        onClick={() => void appWindow()?.toggleMaximize().catch(() => {})}
      >
        <Glyph kind={maximized ? "restore" : "maximize"} />
      </button>
      <button type="button" tabIndex={-1} className={`${button} q-caption-close`} aria-label="Close" title="Close" onMouseDown={keepFocus} onClick={() => void appWindow()?.close().catch(() => {})}>
        <Glyph kind="close" />
      </button>
    </div>
  );
}
