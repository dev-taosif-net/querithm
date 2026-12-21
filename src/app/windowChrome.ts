// Which top-bar layout the window uses (two-row top bar plan S3/S4, §3 window decisions): `custom` (Windows) and `mac`
// draw row 1, the title bar, in the webview above the top bar; `none` keeps one row, with row 1's items at the right end
// of the top bar as before.
//
// The layout follows the frame the shell built the window with (src-tauri/src/chrome.rs), which the shell names to the
// page before its first script runs (`window.__QUERITHM_TITLE_BAR__`): "app" has no system title bar, so the app draws
// row 1 and the window buttons; "system" has the system's. The Title bar setting only tells the shell what to build at
// the next start (keepTitleBar), so the frame and the layout agree for the whole run whatever the store holds.
import { isTauri } from "../ipc/transport";
import { shell } from "../ipc/client";
import type { TitleBarStyle } from "../store/settings";
import { platformOf, type Platform } from "./platform";
import { shellKeeper } from "./shellKeep";
import { toast } from "../store/ui";

export { platformOf, type Platform } from "./platform";
export type WindowChrome = "custom" | "mac" | "none";

declare global {
  interface Window {
    /** Set by the shell before the page's scripts run (chrome.rs): the frame this window was built with. */
    __QUERITHM_TITLE_BAR__?: unknown;
  }
}

/**
 * The rule: not the desktop app (browser dev mode) → none; the window has the system's title bar → none (Linux always:
 * without it there is no shadow and resize edges are unreliable on Wayland); otherwise mac or custom.
 */
export function chromeFor(o: { tauri: boolean; titleBar: TitleBarStyle; platform: Platform }): WindowChrome {
  if (!o.tauri) return "none";
  if (o.titleBar === "system") return "none";
  if (o.platform === "linux") return "none";
  return o.platform === "macos" ? "mac" : "custom";
}

/** The frame the shell built this window with: "app", "system", or undefined outside the desktop app (or unnamed). */
export function shellTitleBar(w: Pick<Window, "__QUERITHM_TITLE_BAR__"> | undefined = typeof window === "undefined" ? undefined : window): TitleBarStyle | undefined {
  const v = w?.__QUERITHM_TITLE_BAR__;
  return v === "app" || v === "system" ? v : undefined;
}

/**
 * The browser's stand-in for the desktop frame (UI smoke and dev mode only): `?chrome=win` or `?chrome=mac` draws row 1
 * as the desktop app would, its window buttons inert. Never read in the desktop app.
 */
export function browserChrome(search: string): WindowChrome {
  const v = new URLSearchParams(search).get("chrome");
  return v === "win" ? "custom" : v === "mac" ? "mac" : "none";
}

/** Why the Title bar setting changes nothing here (Settings greys it with this reason), or null. */
export function titleBarUnavailable(tauri = isTauri, platform = platformOf()): string | null {
  if (!tauri) return "Only in the desktop app: the browser keeps one row of tools.";
  if (platform === "linux") return "On Linux Querithm keeps the system's title bar and one row of tools.";
  return null;
}

/** The shell's default with no file kept (chrome.rs `started`): the app's title bar, except on Linux. */
const defaultTitleBar = (): TitleBarStyle => (platformOf() === "linux" ? "system" : "app");

let started: WindowChrome | undefined;

/** The layout of this run, fixed at start: the shell's frame in the desktop app, `?chrome=` in the browser. */
export function windowChrome(): WindowChrome {
  if (started) return started;
  // Desktop with no word from the shell (it always sends one): the platform's default frame. Wrong that way, a window
  // with the system's title bar shows row 1 too (cosmetic); the other way, a window without one would have no buttons.
  started = isTauri
    ? chromeFor({ tauri: true, titleBar: shellTitleBar() ?? defaultTitleBar(), platform: platformOf() })
    : browserChrome(typeof location === "undefined" ? "" : location.search);
  return started;
}

/** The Title bar value this run started with (Settings says a different one shows from the next start). */
export function titleBarAtStart(): TitleBarStyle | undefined {
  return isTauri ? (shellTitleBar() ?? defaultTitleBar()) : undefined;
}

/** The Title bar setting the shell builds the next start's window with (src-tauri/src/chrome.rs). */
const titleBarKeeper = shellKeeper(
  (style) => shell.chromeKeep(style),
  // Not silent: "System" is the escape hatch from a frame that misbehaves, and a choice not kept changes nothing.
  (style, e) =>
    toast("warn", `Querithm could not keep the Title bar choice (${style === "system" ? "System" : "Querithm (two rows)"}) for the next start: ${e instanceof Error ? e.message : String(e)}. Querithm tries again when it starts or when the choice changes.`),
);

/** Keeps the loaded Title bar setting for the next start. Never fails the caller. */
export function keepTitleBar(style: TitleBarStyle) {
  if (!isTauri) return;
  titleBarKeeper.keep(style);
}

/** Test hook: forget the start and what the shell was told. */
export function resetWindowChrome() {
  started = undefined;
  titleBarKeeper.reset();
}
