// What the top bar (row 2, TopBar.tsx) and the title bar (row 1, TitleBar.tsx) share: the shortcut names, the roving
// toolbar keyboard model, and the app-wide controls that sit in row 1 with the two-row layout and at the right end of the
// one bar otherwise (two-row top bar plan S3): Back / Forward, the search, History and Settings.
import { useEffect, useRef, type FocusEvent, type KeyboardEvent, type MouseEvent, type RefObject } from "react";
import { useUi } from "../store/ui";
import { commands, displayKeys, keysFor } from "./commands";
import { goBack, goForward, useNav } from "./navigation";
import { Icon } from "./icons";

/** A command's first shortcut as the user bound it ("" when it has none). */
export function keyOf(id: string) {
  const c = commands.find((x) => x.id === id);
  const k = c ? keysFor(c)[0] : undefined;
  return k ? displayKeys(k) : "";
}

/** A tooltip: the label and the command's shortcut. */
export const tip = (label: string, id: string) => (keyOf(id) ? `${label} (${keyOf(id)})` : label);

export function runCommand(id: string) {
  void commands.find((x) => x.id === id)?.run();
}

/** Click handler for a control that keeps focus when unavailable (aria-disabled): it says why, it does nothing. */
export const guarded = (unavailable: boolean, run: (e: MouseEvent) => void) => (e: MouseEvent) => {
  if (unavailable) e.preventDefault();
  else run(e);
};

/**
 * WAI-ARIA toolbar: one Tab stop, ←/→/Home/End move between its controls, and it returns to the control used last.
 * Tab stops live in the DOM (no React state), so focus moves never re-render the bar; a control that a child
 * component adds later (Reconnect, Update) is folded in by a MutationObserver.
 */
export function useRovingToolbar(ref: RefObject<HTMLDivElement | null>) {
  const last = useRef<HTMLElement | null>(null);
  // The window buttons (WindowControls.tsx) sit in row 1 but are not toolbar stops: never in the Tab order, as the system's.
  const controls = () => [...(ref.current?.querySelectorAll<HTMLElement>("button") ?? [])].filter((b) => !b.closest("[data-q-window-controls]"));
  useEffect(() => {
    const root = ref.current;
    if (!root) return;
    const normalize = () => {
      const all = controls();
      const stop = last.current && all.includes(last.current) ? last.current : all[0];
      for (const el of all) el.tabIndex = el === stop ? 0 : -1;
    };
    normalize();
    const observer = new MutationObserver(normalize);
    observer.observe(root, { childList: true, subtree: true });
    return () => observer.disconnect();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);
  const onFocus = (e: FocusEvent) => {
    const all = controls();
    if (!all.includes(e.target as HTMLElement)) return;
    last.current = e.target as HTMLElement;
    for (const el of all) el.tabIndex = el === e.target ? 0 : -1;
  };
  const onKeyDown = (e: KeyboardEvent) => {
    if (!["ArrowLeft", "ArrowRight", "Home", "End"].includes(e.key)) return;
    const all = controls();
    const i = all.indexOf(document.activeElement as HTMLElement);
    if (i < 0) return;
    e.preventDefault();
    const n = e.key === "Home" ? 0 : e.key === "End" ? all.length - 1 : (i + (e.key === "ArrowRight" ? 1 : -1) + all.length) % all.length;
    all[n].focus();
  };
  return { onFocus, onKeyDown };
}

export function NavButtons() {
  const { canBack, canForward } = useNav();
  const cls = "q-tb w-7 !px-0 text-muted hover:text-fg";
  return (
    <div className="flex items-center gap-0.5">
      <button type="button" className={cls} aria-disabled={!canBack || undefined} onClick={guarded(!canBack, goBack)} title={tip("Go back", "nav.back")} aria-label="Go back">
        <Icon name="back" />
      </button>
      <button type="button" className={cls} aria-disabled={!canForward || undefined} onClick={guarded(!canForward, goForward)} title={tip("Go forward", "nav.forward")} aria-label="Go forward">
        <Icon name="forward" />
      </button>
    </div>
  );
}

/**
 * The search (the palette's objects mode). In the one bar it gives up its width down to icon + key, and below 1280 px to
 * its icon (that bar also holds the query's and the database tools, plan S6, measured with Production, a transaction and
 * an update); in the title bar it is 480 / 400 / 300 px at ≥ 1440 / ≥ 1280 / ≥ 1100 px, then icon + key (plan S3).
 */
export function SearchButton({ place }: { place: "bar" | "title" }) {
  const size =
    place === "title"
      ? "h-[24px] w-[300px] min-[1280px]:w-[400px] min-[1440px]:w-[480px] max-[1100px]:w-auto"
      : "mr-2 max-[1280px]:mr-0 h-[28px] w-[200px] min-[1440px]:w-80 max-[1280px]:w-auto min-w-0 shrink max-[1280px]:shrink-0";
  return (
    <button
      type="button"
      data-q-search={place}
      className={`${size} bg-bg border border-line-strong rounded-md pl-2 pr-1 text-[12px] text-muted flex items-center justify-between gap-2 hover:border-accent`}
      onClick={() => useUi.getState().setPalette({ mode: "objects" })}
      title={tip("Go to table, proc, or command", "palette.objects")}
      aria-label="Go to table, proc, or command"
      aria-haspopup="dialog"
    >
      <span className="flex items-center gap-1.5 min-w-0">
        <Icon name="search" size={14} strokeWidth={2} />
        <span className={`truncate ${place === "bar" ? "max-[1280px]:hidden" : "max-[1100px]:hidden"}`}>Go to table, proc… (&gt; for commands)</span>
      </span>
      <kbd className={`px-1 bg-panel border border-line rounded text-[10px] text-fg q-mono shrink-0 ${place === "bar" ? "max-[1280px]:hidden" : ""}`}>{keyOf("palette.objects")}</kbd>
    </button>
  );
}

export function HistoryButton() {
  return (
    <button type="button" className="q-tb w-7 !px-0 text-muted hover:text-fg" title={tip("Query history", "view.history")} aria-label="Query history" onClick={() => useUi.getState().openDialog({ kind: "history" })}>
      <Icon name="history" />
    </button>
  );
}

export function SettingsButton() {
  return (
    <button type="button" className="q-tb w-7 !px-0 text-muted hover:text-fg" title={tip("Settings", "view.settings")} aria-label="Settings" onClick={() => useUi.getState().openDialog({ kind: "settings" })}>
      <Icon name="settings" />
    </button>
  );
}
