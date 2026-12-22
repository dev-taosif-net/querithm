// Row 1 of the two-row top bar (plan S3, docs/AuditReport/2026-12-21-two-row-top-bar.md §2): 32 px in --q-panel-2, drawn
// by the app. The logo on the left; Back / Forward at the right end of the left column, just left of the search; the
// search centred on the window (a `1fr auto 1fr` grid); History, Settings and Update on the right. Its empty space is the
// window's drag area (Tauri's data-tauri-drag-region on the bar and its spacers, never on a button; at least 30 px each
// side of the search); a double-click there maximizes or restores. The window has no system title bar (S4, chrome.rs):
// on Windows the window buttons close the row (WindowControls.tsx); on macOS the traffic lights sit over its left 78 px.
//
// Shown only with the two-row layout (windowChrome() custom or mac); with `none` (the Title bar setting System, Linux by default,
// the browser) its items sit at the right end of the one top bar instead.
import { useRef } from "react";
import { Logo } from "./Logo";
import { UpdateButton } from "./UpdateButton";
import { HistoryButton, NavButtons, SearchButton, SettingsButton, useRovingToolbar } from "./appControls";
import { TopBar } from "./TopBar";
import { WindowControls } from "./WindowControls";
import type { WindowChrome } from "./windowChrome";

/** Tauri moves the window from a press on an element carrying this attribute (that element itself, not its children). */
const DRAG = { "data-tauri-drag-region": "" } as const;

export function TitleBar({ chrome }: { chrome: Exclude<WindowChrome, "none"> }) {
  const ref = useRef<HTMLDivElement>(null);
  const nav = useRovingToolbar(ref);
  return (
    <div data-focus-region="titlebar" data-window-chrome={chrome} className="q-titlebar h-[32px] bg-panel-2 border-b border-line shrink-0 select-none">
      <div
        ref={ref}
        role="toolbar"
        aria-label="Application"
        {...DRAG}
        className="h-full grid grid-cols-[minmax(0,1fr)_auto_minmax(0,1fr)] items-center"
        {...nav}
      >
        <div {...DRAG} className={`flex items-center h-full min-w-0 ${chrome === "mac" ? "pl-[78px]" : "pl-3 max-[1100px]:pl-2"}`}>
          {/* No pointer events: a press on the logo or the name moves the window too. */}
          <div className="pointer-events-none flex items-center gap-1.5 font-bold text-fg text-xs tracking-tight shrink-0">
            <Logo className="w-[16px] h-[16px]" />
            <span className="max-[1100px]:hidden">Querithm</span>
          </div>
          <div {...DRAG} data-q-drag="left" className="flex-1 min-w-[30px] h-full" />
          <NavButtons />
        </div>
        <div className="flex items-center justify-center px-1.5">
          <SearchButton place="title" />
        </div>
        <div {...DRAG} className={`flex items-center justify-end h-full min-w-0 gap-1 ${chrome === "custom" ? "" : "pr-2"}`}>
          <div {...DRAG} data-q-drag="right" className="flex-1 min-w-[30px] h-full" />
          <HistoryButton />
          <SettingsButton />
          <UpdateButton />
          {chrome === "custom" && <div {...DRAG} className="w-2 h-full shrink-0" />}
          {chrome === "custom" && <WindowControls />}
        </div>
      </div>
    </div>
  );
}

/** The top of the window: row 1 and row 2 with the two-row layout, the one top bar with `none`. */
export function TopBars({ chrome }: { chrome: WindowChrome }) {
  if (chrome === "none") return <TopBar />;
  return (
    <>
      <TitleBar chrome={chrome} />
      <TopBar layout="row2" />
    </>
  );
}
