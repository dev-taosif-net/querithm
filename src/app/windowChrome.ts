// Which top-bar layout the window uses (two-row top bar plan S3, §3 window decisions): `custom` (Windows) and `mac` draw
// row 1, the title bar, in the webview above the top bar; `none` keeps one row, with row 1's items at the right end of
// the top bar as before. The Title bar setting decides, at start only: S4 makes the window frameless with `Querithm (two
// rows)`, and the frame and the layout must agree for the whole run, so a change shows from the next start.
import { isTauri } from "../ipc/transport";
import { useSettings, type TitleBarStyle } from "../store/settings";

export type WindowChrome = "custom" | "mac" | "none";
export type Platform = "windows" | "macos" | "linux";

/**
 * The rule: not the desktop app (browser dev mode) → none; the setting is System → none; Linux → none (its native frame
 * stays: without it there is no shadow and resize edges are unreliable on Wayland); otherwise mac or custom.
 */
export function chromeFor(o: { tauri: boolean; titleBar: TitleBarStyle; platform: Platform }): WindowChrome {
  if (!o.tauri) return "none";
  if (o.titleBar === "system") return "none";
  if (o.platform === "linux") return "none";
  return o.platform === "macos" ? "mac" : "custom";
}

/** The platform from the webview's navigator (the shell's answer is async; this one is needed for the first render). */
export function platformOf(nav: Pick<Navigator, "platform" | "userAgent"> | undefined = typeof navigator === "undefined" ? undefined : navigator): Platform {
  const p = `${nav?.platform ?? ""} ${nav?.userAgent ?? ""}`;
  if (/Mac|iPhone|iPad/.test(nav?.platform ?? "")) return "macos";
  if (/Win/.test(p)) return "windows";
  if (/Linux|X11|CrOS|BSD/.test(p)) return "linux";
  return "windows";
}

/** Why the Title bar setting changes nothing here (Settings greys it with this reason), or null. */
export function titleBarUnavailable(tauri = isTauri, platform = platformOf()): string | null {
  if (!tauri) return "Only in the desktop app: the browser keeps one row of tools.";
  if (platform === "linux") return "On Linux Querithm keeps the system's title bar and one row of tools.";
  return null;
}

let started: { chrome: WindowChrome; titleBar: TitleBarStyle } | undefined;

/** The layout of this run: read once the settings have loaded, then kept until the next start. */
export function windowChrome(): WindowChrome {
  if (started) return started.chrome;
  const s = useSettings.getState();
  const chrome = chromeFor({ tauri: isTauri, titleBar: s.titleBar, platform: platformOf() });
  if (s.loaded) started = { chrome, titleBar: s.titleBar };
  return chrome;
}

/** The Title bar value this run started with (Settings says a different one shows from the next start). */
export function titleBarAtStart(): TitleBarStyle | undefined {
  return started?.titleBar;
}

/** Test hook: forget the start. */
export function resetWindowChrome() {
  started = undefined;
}
