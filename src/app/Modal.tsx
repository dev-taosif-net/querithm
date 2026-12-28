import { useEffect, useId, useLayoutEffect, useRef, useState, type ReactNode } from "react";
import { useExiting } from "./Presence";
import { isTopModal, pushModal } from "./modalStack";

// Each dialog box -> the element that had focus when it opened. A dialog that opened while another one had focus (a
// lazy dialog's loading shell handing over to the loaded dialog) inherits that one's opener once it is gone.
const openers = new WeakMap<Element, HTMLElement | null>();
function liveOpener(el: HTMLElement | null): HTMLElement | null {
  for (let i = 0; el && !el.isConnected && i < 8; i++) {
    const box = el.closest("[data-q-modal-box]");
    el = box ? openers.get(box) ?? null : null;
  }
  return el?.isConnected ? el : null;
}

const FOCUSABLE =
  'a[href], button:not([disabled]), input:not([disabled]):not([type="hidden"]), select:not([disabled]), textarea:not([disabled]), [tabindex]:not([tabindex="-1"]), [contenteditable="true"]';

/** Controls that Enter activates by themselves: the dialog's Enter shortcut never runs over them (M19). */
const ACTIVATES = [
  "button", "a[href]", "select", "summary",
  ...["checkbox", "radio", "button", "submit", "reset", "file"].map((t) => `input[type="${t}"]`),
  ...["button", "link", "menuitem", "menuitemcheckbox", "menuitemradio", "option", "checkbox", "radio", "switch", "tab"].map((r) => `[role="${r}"]`),
].join(", ");

/** Tab stops inside a dialog, in order; Monaco's hidden input counts as its editor's one stop. */
export function tabStops(root: HTMLElement): HTMLElement[] {
  return [...root.querySelectorAll<HTMLElement>(FOCUSABLE)].filter((el) => !el.closest("[hidden], [inert]") && el.tabIndex >= 0);
}

/**
 * A modal dialog (WAI-ARIA dialog pattern): named by its title, focus moves into it, Tab and Shift+Tab wrap inside it,
 * and closing returns focus to whatever had it before, unless the dialog already moved focus somewhere else.
 * Enter runs `onEnter` unless a button, link, select or option has focus: that control takes Enter itself, so a focused
 * Cancel cancels.
 */
export function Modal({
  title, subtitle, children, footer, onClose, width = 520, height, danger = false, warn = false, alert = danger || warn, onEnter, onEscape, bodyClassName = "p-4 overflow-auto", topRule, closeButton = false,
}: {
  title: ReactNode; subtitle?: ReactNode; children: ReactNode; footer?: ReactNode; onClose: () => void;
  /** Pixels, or any CSS length ("92vw"); never wider than the window. */
  width?: number | string;
  /** A fixed height (any CSS length, "85vh"), never taller than the window; the body then fills what the header and footer leave. */
  height?: string;
  danger?: boolean;
  /** Calm amber alert styling (non-destructive Production confirmation); still behaves as an alertdialog with Cancel focused. */
  warn?: boolean;
  /** A × in the header that closes the dialog (the footer then needs no Close button). Not a tab stop: Esc does the same. */
  closeButton?: boolean;
  /** A 3 px colour rule along the dialog's top edge (the profile editor's Production marker). */
  topRule?: string;
  /**
   * An alert dialog (WAI-ARIA alertdialog; every danger dialog is one): it opens on its `[data-modal-cancel]` control
   * (unless a field took focus first), and Enter confirms only from a text field, never from the dialog itself, so
   * Enter right after it opens never confirms (M19).
   */
  alert?: boolean;
  onEnter?: () => void;
  /** Runs before Escape closes the dialog; return true when it handled the key (cleared a search, cancelled a recording). */
  onEscape?: () => boolean;
  bodyClassName?: string;
}) {
  const exiting = useExiting();
  const token = useRef({}).current;
  const box = useRef<HTMLDivElement>(null);
  const id = useId();
  // Read while rendering: by the time effects run, a child's autoFocus has already moved focus into the dialog.
  const [opener] = useState(() => (typeof document === "undefined" ? null : (document.activeElement as HTMLElement | null)));
  // One listener for the dialog's life that reads the latest handlers: re-subscribing after every render left a gap
  // in which a key ran the previous render's onClose (Escape closing an import that had just started).
  const handlers = useRef({ onClose, onEnter, onEscape, alert });
  useLayoutEffect(() => {
    handlers.current = { onClose, onEnter, onEscape, alert };
  });
  useEffect(() => exiting ? undefined : pushModal(token), [token, exiting]);
  useLayoutEffect(() => {
    const el = box.current;
    // React restores selection after mutation cleanup; move focus again in the layout phase on exit.
    if (el) openers.set(el, opener);
    if (exiting) {
      const active = document.activeElement;
      const back = liveOpener(opener);
      if (back && (!active || active === document.body || el?.contains(active))) back.focus({ preventScroll: true });
      return;
    }
    if (el && !el.contains(document.activeElement)) {
      const cancel = handlers.current.alert ? el.querySelector<HTMLElement>("[data-modal-cancel]:not([disabled])") : null;
      (cancel ?? el).focus({ preventScroll: true });
    }
    return () => {
      const a = document.activeElement;
      const back = liveOpener(opener);
      if (back && (!a || a === document.body || el?.contains(a))) back.focus({ preventScroll: true });
    };
  }, [opener, exiting]);
  useEffect(() => {
    const h = (e: KeyboardEvent) => {
      if (box.current?.closest("[data-q-exiting]")) return;
      if (!isTopModal(token)) return;
      const { onClose, onEnter, onEscape, alert } = handlers.current;
      const target = e.target as HTMLElement;
      // An open popup inside the dialog (aria-expanded) closes itself first, and a control that owns Escape now
      // (data-own-escape: a text field with an unsaved edit puts its saved value back) handles it in its own listener.
      // So does an open menu that has the focus (a grid's context menu), which is drawn outside the dialog.
      if (e.key === "Escape" && !target.closest?.('[aria-expanded="true"], [data-own-escape], [role="menu"]')) {
        e.preventDefault();
        e.stopPropagation();
        if (!onEscape?.()) onClose();
      } else if (e.key === "Enter" && onEnter && !e.isComposing && !(target instanceof HTMLTextAreaElement) && !target.closest?.(".monaco-editor")) {
        // An IME confirming a composition sends Enter too (isComposing): that Enter is the input method's, never the dialog's.
        const inside = target instanceof Node && !!box.current?.contains(target);
        // Left to the focused control (not prevented): a button's own activation runs, Cancel cancels.
        if (inside && target.closest(ACTIVATES)) return;
        e.preventDefault();
        if (!alert || (inside && target instanceof HTMLInputElement)) onEnter();
      } else if (e.key === "Tab" && !e.ctrlKey && !e.altKey && !e.metaKey && box.current && !target.closest?.(".monaco-editor")) {
        // Tab wraps at the ends; inside an editor Tab indents, and Monaco's own Ctrl+M / F6 lets the user leave.
        const stops = tabStops(box.current);
        if (!stops.length) return;
        const inside = target instanceof Node && box.current.contains(target);
        const i = stops.indexOf(target);
        if (!inside || (e.shiftKey && (i === 0 || target === box.current))) {
          e.preventDefault();
          stops[e.shiftKey ? stops.length - 1 : 0].focus();
        } else if (!e.shiftKey && i === stops.length - 1) {
          e.preventDefault();
          stops[0].focus();
        }
      }
    };
    window.addEventListener("keydown", h, true);
    return () => window.removeEventListener("keydown", h, true);
  }, [token]);
  return (
    <div className="q-modal-backdrop fixed inset-0 z-40 bg-black/50 flex items-center justify-center p-6" onMouseDown={(e) => e.target === e.currentTarget && onClose()}>
      <div
        ref={box}
        data-q-modal-box=""
        role={alert ? "alertdialog" : "dialog"}
        aria-modal="true"
        aria-labelledby={`${id}-title`}
        aria-describedby={subtitle ? `${id}-subtitle` : undefined}
        tabIndex={-1}
        className={`q-modal-dialog bg-panel rounded-xl shadow-2xl overflow-hidden flex flex-col max-h-full outline-none ${danger ? "border-2 border-err shadow-[0_0_50px_rgba(239,68,68,0.3)]" : warn ? "border-2 border-warn/70" : "border border-line"}`}
        style={{ width, maxWidth: "100%", ...(height ? { height } : {}), ...(topRule ? { borderTop: `3px solid ${topRule}` } : {}) }}
      >
        <div className={`px-4 py-3 flex items-start gap-2 ${danger ? "bg-err-solid text-white" : warn ? "bg-warn/(--q-warn-row-alpha) border-b border-warn/40 text-fg" : "border-b border-line"}`}>
          <div className="flex-1 min-w-0">
            {/* Shown as written: titles carry identifiers and names ("Rename @OrderId", "Execute dbo.usp_Get"), which a
                text-transform would change. */}
            <div id={`${id}-title`} className={`text-xs font-bold ${danger ? "" : "text-fg"}`} data-modal-title>{title}</div>
            {subtitle && <div id={`${id}-subtitle`} className={`text-[11px] mt-0.5 ${danger ? "text-white" : warn ? "text-fg" : "text-muted"}`}>{subtitle}</div>}
          </div>
          {closeButton && (
            <button type="button" tabIndex={-1} aria-label="Close" title="Close (Esc)" className="q-icon-btn -my-1 -mr-2 w-7 h-7 shrink-0" onClick={onClose}>
              <svg aria-hidden width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round">
                <path d="M6 6l12 12M18 6 6 18" />
              </svg>
            </button>
          )}
        </div>
        <div className={`${bodyClassName} text-xs${height ? " flex-1 min-h-0" : ""}`}>{children}</div>
        {footer && <div className="q-profile-reveal px-4 py-3 bg-panel-2 border-t border-line flex justify-end gap-2.5">{footer}</div>}
      </div>
    </div>
  );
}

export function Field({ label, children, hint }: { label: string; children: ReactNode; hint?: ReactNode }) {
  return (
    <label className="block space-y-1">
      <span className="text-[11px] font-semibold text-muted">{label}</span>
      {children}
      {hint && <span className="block text-[11px] text-muted">{hint}</span>}
    </label>
  );
}
