// Settings → Appearance fonts (docs/plans/font-picker.md §5): the Readability presets, line spacing choices, the
// missing-font check the Settings rows use, and the actions the command palette shares with the page. No React.
import { defaultSettings, settingLimits, useSettings, type Settings } from "../store/settings";
import { useUi } from "../store/ui";
import { announce } from "../store/announce";
import { retryFailedFonts, useFontStatus } from "../app/fontEffects";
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
  { id: "large", label: "Large", values: { editorFontSize: 15, editorLineHeight: 160, gridFontSize: 14, gridRowDensity: "roomy" } },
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

/** Whether `family` is installed; null when it cannot be told (no canvas). Cached. */
export function fontAvailable(family: string): boolean | null {
  if (!checked.has(family)) checked.set(family, isFontAvailable(family));
  return checked.get(family)!;
}

/** Forget the cached checks (the picker opens: a font installed meanwhile shows up). */
export function forgetFontChecks() {
  checked.clear();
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
  const status = useFontStatus.getState()[surface];
  if (surface === "grid" && status === "proportional") {
    // The grid cuts text by one fixed advance: a proportional font (its own, or the editor's it follows) is not used.
    const f = surfaceFont(s, "grid");
    return `${sanitizeFontFamily(f.custom) || "This font"} is not a monospace font, so the results grid uses ${FALLBACK_FONT_LABEL}.`;
  }
  const name = missingFont(s, surface);
  if (name) {
    return name === "System monospace"
      ? `None of the system monospace fonts (${SYSTEM_MONO_FAMILIES.join(", ")}) is installed on this computer. Querithm is using ${FALLBACK_FONT_LABEL}.`
      : `${name} isn't installed on this computer. Querithm is using ${FALLBACK_FONT_LABEL}.`;
  }
  // Installed, but the webview did not load it (failed, or not within the limit: src/app/fontEffects.ts): the default draws.
  if (surface === "grid" && s.gridFontFamily === "editor") return null;
  if (status !== "timeout") return null;
  const f = surfaceFont(s, surface);
  const label = monoPreset(f.id).id === "custom" ? sanitizeFontFamily(f.custom) : monoPreset(f.id).label;
  const using = label === FALLBACK_FONT_LABEL ? "an installed monospace font" : FALLBACK_FONT_LABEL;
  return `${label} did not load. Querithm is using ${using} for now; reopen Settings or restart to try again.`;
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

/** The font keys that differ from their defaults. */
export function changedFontKeys(s: Settings): FontKey[] {
  return FONT_KEYS.filter((k) => s[k] !== defaultSettings[k]);
}

export function resetFonts() {
  useSettings.getState().set(Object.fromEntries(FONT_KEYS.map((k) => [k, defaultSettings[k]])) as Partial<Settings>);
}

/** Settings → Appearance with focus on the editor's Font picker. */
export function openFontSettings() {
  useUi.getState().openDialog({ kind: "settings", page: "appearance", focus: "editorFontFamily" });
}
