// The platform the webview runs on, from its navigator: synchronous, for the first render and for setting defaults (the
// shell's own answer, app_info, is async). Imports nothing, so the settings store can use it.
export type Platform = "windows" | "macos" | "linux";

export function platformOf(nav: Pick<Navigator, "platform" | "userAgent"> | undefined = typeof navigator === "undefined" ? undefined : navigator): Platform {
  const p = `${nav?.platform ?? ""} ${nav?.userAgent ?? ""}`;
  if (/Mac|iPhone|iPad/.test(nav?.platform ?? "")) return "macos";
  if (/Win/.test(p)) return "windows";
  if (/Linux|X11|CrOS|BSD/.test(p)) return "linux";
  return "windows";
}
