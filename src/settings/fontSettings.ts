// Settings → Appearance fonts (docs/plans/font-picker.md §5): the Readability presets, line spacing choices, the
// missing-font check the Settings rows use, and the actions the command palette shares with the page. No React.
import { create } from "zustand";
import { defaultSettings, settingLimits, useSettings, type Settings } from "../store/settings";
import { useUi } from "../store/ui";
import { announce } from "../store/announce";
import { fontChoiceKey, retryFailedFonts, useFontStatus } from "../app/fontEffects";
import { isFontAvailable, monoPreset, sanitizeFontFamily, surfaceFont, SYSTEM_MONO_FAMILIES } from "../theme/fonts";

/** Every key "Reset fonts to defaults" puts back (and nothing else). */
export const FONT_KEYS = [
  "editorFontFamily", "editorFontCustom", "editorFontSize", "editorFontWeight", "editorLineHeight",
  "gridFontFamily", "gridFontCustom", "gridFontSize", "gridFontWeight", "gridRowDensity",
] as const satisfies readonly (keyof Settings)[];

export type FontKey = (typeof FONT_KEYS)[number];

export type ReadabilityId = "compact" | "comfortable" | "large";
type PresetValues = Pick<Settings, "editorFontSize" | "editorLineHeight" | "gridFontSize" | "gridRowDensity">;

/** Text size presets. Weight and fonts are not part of them. Comfortable is today's defaults. */
export const READABILITY: readonly { id: ReadabilityId; label: string; values: PresetValues }[] = [
  { id: "compact", label: "Compact", values: { editorFontSize: 12, editorLineHeight: 150, gridFontSize: 11, gridRowDensity: "compact" } },
  { id: "comfortable", label: "Comfortable", values: { editorFontSize: 13, editorLineHeight: 170, gridFontSize: 12, gridRowDensity: "comfortable" } },
  { id: "large", label: "Large", values: { editorFontSize: 15, editorLineHeight: 160, gridFontSize: 14, gridRowDensity: "comfortable" } },
];

/** The preset the values match, or "custom". */
export function readabilityOf(s: PresetValues): ReadabilityId | "custom" {
  const p = READABILITY.find((r) => (Object.keys(r.values) as (keyof PresetValues)[]).every((k) => r.values[k] === s[k]));
  return p ? p.id : "custom";
}

/** Editor line spacing choices, in percent of the font size (editorLineHeight). Another value shows as Custom. */
export const LINE_SPACINGS: readonly { value: number; label: string }[] = [
  { value: 150, label: "Tight" },
  { value: 160, label: "Normal" },
  { value: 170, label: "Relaxed" },
];

export const SMALL_TEXT_PX = 11;
export const SMALL_TEXT_NOTE = "Text under 11 px is hard to read for many people.";

/** The font every surface falls back to (src/theme/fonts.ts MONO_FALLBACK starts with it). */
export const FALLBACK_FONT_LABEL = monoPreset("cascadia-mono").label;


/** Canvas checks, once per family per opening of the picker (forgetFontChecks): a settings change re-reads the cache. */
const checked = new Map<string, boolean | null>();

/**
 * Bumped whenever the cached checks are forgotten: the font rows subscribe, so a row drawn from the old cache (Settings
 * opened after a font was uninstalled) draws again with fresh checks.
 */
export const useFontChecks = create<{ version: number }>(() => ({ version: 0 }));

/** Whether `family` is installed; null when it cannot be told (no canvas). Cached. */
export function fontAvailable(family: string): boolean | null {
  if (!checked.has(family)) checked.set(family, isFontAvailable(family));
  return checked.get(family)!;
}

/** Forget the cached checks (the picker opens: a font installed meanwhile shows up). */
export function forgetFontChecks() {
  checked.clear();
  useFontChecks.setState((v) => ({ version: v.version + 1 }));
  // A font installed (or a load that failed) since the last apply: try it again, so the editor and grid use it.
  void retryFailedFonts();
}

/**
 * Whether a preset choice can draw on this computer: bundled fonts always can; "system" needs one of its installed
 * fonts; "custom" needs its typed name. Null when it cannot be told. Read only while Settings is open, never at start.
 */
export function presetAvailable(id: string, custom = ""): boolean | null {
  const p = monoPreset(id);
  if (p.bundled) return true;
  if (p.id === "system") {
    let unknown = false;
    for (const f of SYSTEM_MONO_FAMILIES) {
      const ok = fontAvailable(f);
      if (ok) return true;
      if (ok === null) unknown = true;
    }
    return unknown ? null : false;
  }
  const name = sanitizeFontFamily(custom);
  return name ? fontAvailable(name) : true; // no name yet: the default stack draws, nothing is missing
}

/**
 * The font a surface asked for that is not installed, in words, or null. The grid that follows the editor font reports
 * nothing (the editor row does). One place to swap for the font status store of src/app/fontEffects.ts once it exists.
 */
export function missingFont(s: Settings, surface: "editor" | "grid"): string | null {
  if (surface === "grid" && s.gridFontFamily === "editor") return null;
  const f = surfaceFont(s, surface);
  if (presetAvailable(f.id, f.custom) !== false) return null;
  return monoPreset(f.id).id === "system" ? "System monospace" : sanitizeFontFamily(f.custom);
}

export function missingFontWarning(s: Settings, surface: "editor" | "grid"): string | null {
  // A status is about the font it was found for: right after a change it still describes the previous font (the new one
  // is loading, at most 3 s), so it says nothing until the new font's own status arrives.
  const st = useFontStatus.getState();
  const current = st[`${surface}For`] === fontChoiceKey(s, surface);
  const status = current ? st[surface] : "ok";
  // What draws instead: the bundled default, or installed fonts when the default has not loaded either.
  const standIn = current && st[`${surface}Using`] === "installed" ? "an installed monospace font" : FALLBACK_FONT_LABEL;
  if (surface === "grid" && status === "proportional") {
    // The grid cuts text by one fixed advance: a proportional font (its own, or the editor's it follows) is not used.
    const f = surfaceFont(s, "grid");
    return `${sanitizeFontFamily(f.custom) || "This font"} is not a monospace font, so the results grid uses ${standIn}.`;
  }
  const name = missingFont(s, surface);
  if (name) {
    return name === "System monospace"
      ? `None of the system monospace fonts (${SYSTEM_MONO_FAMILIES.join(", ")}) is installed on this computer. Querithm is using ${standIn}.`
      : `${name} isn't installed on this computer. Querithm is using ${standIn}.`;
  }
  // Installed, but the webview did not load it (failed, or not within the limit: src/app/fontEffects.ts): the default draws.
  if (surface === "grid" && s.gridFontFamily === "editor") return null;
  if (status !== "timeout" && status !== "failed") return null;
  const f = surfaceFont(s, surface);
  // "Other installed font…" with no name yet draws the default: it is the default that is loading.
  const label = (monoPreset(f.id).id === "custom" ? sanitizeFontFamily(f.custom) : monoPreset(f.id).label) || FALLBACK_FONT_LABEL;
  const using = label === FALLBACK_FONT_LABEL ? "an installed monospace font" : standIn;
  // A face that could not be read stays failed until the window restarts (FontFaceSet keeps the answer); a slow one is
  // applied by itself once it arrives.
  return status === "failed"
    ? `${label} could not be loaded. Querithm is using ${using}; restart Querithm to try again.`
    : `${label} is still loading. Querithm is using ${using} until it is ready.`;
}

// Actions shared by the palette and the page. Each says what it did through the app's status region, once per action.

type Surface = "editor" | "grid";
const SIZE_KEY: Record<Surface, "editorFontSize" | "gridFontSize"> = { editor: "editorFontSize", grid: "gridFontSize" };
const SURFACE_NAME: Record<Surface, string> = { editor: "Editor font", grid: "Results grid font" };

/** One pixel larger (1), smaller (-1) or back to the default (0), within the setting's limits; announced. */
export function stepFontSize(surface: Surface, dir: 1 | -1 | 0, say: (text: string) => void = announce) {
  const key = SIZE_KEY[surface];
  const { min, max } = settingLimits[key];
  const s = useSettings.getState();
  const to = dir === 0 ? defaultSettings[key] : Math.min(max, Math.max(min, s[key] + dir));
  if (to !== s[key]) s.set({ [key]: to });
  const edge = dir !== 0 && to === s[key] ? (dir > 0 ? " (largest)" : " (smallest)") : "";
  say(`${SURFACE_NAME[surface]} ${to} px${edge}.`);
}

/** Sets a preset's four values. `say` is the app's status region, or the Settings dialog's own while it is open. */
export function applyReadability(id: ReadabilityId, say: (text: string) => void = announce) {
  const p = READABILITY.find((r) => r.id === id)!;
  useSettings.getState().set({ ...p.values });
  say(`${readabilityText(id)}.`);
}

export function readabilityText(id: ReadabilityId): string {
  const p = READABILITY.find((r) => r.id === id)!;
  return `Readability ${p.label}: editor font ${p.values.editorFontSize} px, results grid font ${p.values.gridFontSize} px`;
}

/**
 * Whether a font key's value is in use: a typed name counts only while its surface uses "Other installed font…" (a
 * preset picked afterwards keeps the name for coming back, but it changes nothing you can see).
 */
export function fontKeyInUse(s: Pick<Settings, "editorFontFamily" | "gridFontFamily">, k: keyof Settings): boolean {
  if (k === "editorFontCustom") return s.editorFontFamily === "custom";
  if (k === "gridFontCustom") return s.gridFontFamily === "custom";
  return true;
}

/** The font keys that differ from their defaults (a typed name only while it is in use). */
export function changedFontKeys(s: Settings): FontKey[] {
  return FONT_KEYS.filter((k) => s[k] !== defaultSettings[k] && fontKeyInUse(s, k));
}

export function resetFonts() {
  useSettings.getState().set(Object.fromEntries(FONT_KEYS.map((k) => [k, defaultSettings[k]])) as Partial<Settings>);
}

/** Settings → Appearance with focus on the editor's Font picker. */
export function openFontSettings() {
  useUi.getState().openDialog({ kind: "settings", page: "appearance", focus: "editorFontFamily" });
}
