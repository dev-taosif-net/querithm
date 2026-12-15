// Fonts for the SQL editor and the results grid (ARCHITECTURE §12 "Fonts"): the presets, the stacks Monaco and the
// grid's canvas draw with, and the grid's whole-pixel metrics. Pure: no DOM at import, so the settings store, the grid
// and the Settings page share it. Monaco options and canvas font strings cannot read CSS variables, so every surface
// gets a concrete stack from here.

/** Mono presets. Bundled ones ship with the app (offline); "system" uses the OS's own; "custom" a name the user typed. */
export const MONO_PRESET_IDS = ["cascadia-mono", "jetbrains-mono", "system", "custom"] as const;
export type MonoPresetId = (typeof MONO_PRESET_IDS)[number];

export interface MonoPreset {
  id: MonoPresetId;
  label: string;
  /** The CSS family name the preset draws with first; null for "custom" (the typed name). */
  family: string | null;
  /** Shipped with the app: always available, loaded on first use. */
  bundled: boolean;
  /** Has a real italic face (otherwise the editor and grid draw comments and NULL upright, never a synthetic slant). */
  italic: boolean;
}

export const MONO_PRESETS: readonly MonoPreset[] = [
  // Hinted: crispest of the measured fonts at 10–11 px on Windows (ARCHITECTURE §16 "Grid scale and default font").
  { id: "cascadia-mono", label: "Cascadia Mono", family: "Cascadia Mono Variable", bundled: true, italic: true },
  // The font Querithm shipped before 0.1.9 (unhinted variable build, upright only).
  { id: "jetbrains-mono", label: "JetBrains Mono", family: "JetBrains Mono Variable", bundled: true, italic: false },
  // ui-monospace is SF Mono in WebKit; Chromium skips it and takes the next installed one.
  { id: "system", label: "System monospace", family: "ui-monospace", bundled: false, italic: true },
  { id: "custom", label: "Other installed font…", family: null, bundled: false, italic: true },
];

export const DEFAULT_MONO_PRESET: MonoPresetId = "cascadia-mono";

/** The installed fonts the "system" preset's stack names (after the generic ui-monospace, which canvas cannot test). */
export const SYSTEM_MONO_FAMILIES = ["SF Mono", "Consolas", "Menlo", "DejaVu Sans Mono", "Liberation Mono"] as const;

export function monoPreset(id: string): MonoPreset {
  return MONO_PRESETS.find((p) => p.id === id) ?? MONO_PRESETS[0];
}

/** Common installed monospace fonts, then the generic: no bundled web font, so nothing in it is still loading. */
export const MONO_INSTALLED_FALLBACK = 'Consolas, Menlo, "DejaVu Sans Mono", "Liberation Mono", monospace';

/** What every stack falls back to: the bundled default, then common installed monospace fonts, then the generic. */
export const MONO_FALLBACK = `"Cascadia Mono Variable", "Cascadia Mono", ${MONO_INSTALLED_FALLBACK}`;

/** Font weights offered (no Light: thin strokes read badly at small sizes on Windows). */
export const FONT_WEIGHTS = ["400", "500", "600"] as const;
export type FontWeight = (typeof FONT_WEIGHTS)[number];
export const FONT_WEIGHT_LABELS: Record<FontWeight, string> = { "400": "Regular", "500": "Medium", "600": "Semibold" };

/**
 * The results grid's density. Compact: shorter rows, less room each side of the text, and no slot kept for the sort
 * arrow (it is drawn over the end of the name). A saved "roomy" (removed 2026-12-14) is no longer a choice and reads
 * as the default, Comfortable.
 */
export const GRID_DENSITIES = ["comfortable", "compact"] as const;
export type GridDensity = (typeof GRID_DENSITIES)[number];
export const GRID_DENSITY_LABELS: Record<GridDensity, string> = { comfortable: "Comfortable", compact: "Compact" };

const GENERIC_FAMILIES = new Set([
  "serif", "sans-serif", "monospace", "cursive", "fantasy", "system-ui", "ui-serif", "ui-sans-serif", "ui-monospace",
  "ui-rounded", "math", "emoji", "fangsong", "inherit", "initial", "unset", "revert", "revert-layer", "default",
]);

/** Longest family name accepted. */
export const FONT_NAME_MAX = 64;

/**
 * A typed font family name made safe for CSS and canvas font strings, or "" when it cannot be used. Letters (any
 * script), digits, spaces and `. _ - + & '` only ("M+ 1m", "Fira Code & Co", "Hack N'Roll"). The name is always written
 * inside double quotes, so none of these can end it: a double quote, backslash, comma, `;`, braces, `<` and control
 * characters never reach a font string. Generic and CSS-wide keywords are refused (they are not a font the user picked).
 */
export function sanitizeFontFamily(v: unknown): string {
  if (typeof v !== "string") return "";
  const raw = v.normalize("NFC");
  // Checked before spaces are collapsed: a tab or newline is refused, not turned into a space.
  if (!/^[\p{L}\p{N} ._\-+&']*$/u.test(raw)) return "";
  const s = raw.trim().replace(/ +/g, " ");
  if (!s || s.length > FONT_NAME_MAX) return "";
  if (GENERIC_FAMILIES.has(s.toLowerCase())) return "";
  return s;
}

/** The family list for one preset choice, ending in MONO_FALLBACK. A "custom" choice with no usable name is the default. */
export function monoStack(id: string, custom = ""): string {
  const p = monoPreset(id);
  if (p.id === "custom") {
    const name = sanitizeFontFamily(custom);
    return name ? `"${name}", ${MONO_FALLBACK}` : MONO_FALLBACK;
  }
  if (p.id === "system") return `ui-monospace, ${SYSTEM_MONO_FAMILIES.map((f) => `"${f}"`).join(", ")}, ${MONO_FALLBACK}`;
  return p.family === "Cascadia Mono Variable" ? MONO_FALLBACK : `"${p.family}", ${MONO_FALLBACK}`;
}

/** The settings fonts.ts reads (a structural subset of Settings, so the store does not import this module's callers). */
export interface FontSettings {
  editorFontFamily: string;
  editorFontCustom: string;
  editorFontSize: number;
  editorFontWeight: string;
  /** Line height in percent of the font size. */
  editorLineHeight: number;
  /** "editor" (follow the editor's font) or a preset id. */
  gridFontFamily: string;
  gridFontCustom: string;
  gridFontSize: number;
  gridFontWeight: string;
  gridRowDensity: string;
}

/** The preset id and custom name a surface draws with ("editor" resolved for the grid). */
export function surfaceFont(s: FontSettings, surface: "editor" | "grid"): { id: string; custom: string } {
  if (surface === "grid" && s.gridFontFamily !== "editor") return { id: s.gridFontFamily, custom: s.gridFontCustom };
  return { id: s.editorFontFamily, custom: s.editorFontCustom };
}

export function fontStack(s: FontSettings, surface: "editor" | "grid"): string {
  const f = surfaceFont(s, surface);
  return monoStack(f.id, f.custom);
}

/** Whether the surface's font has a real italic face (a typed or system font is assumed to). */
export function hasItalic(s: FontSettings, surface: "editor" | "grid"): boolean {
  return monoPreset(surfaceFont(s, surface).id).italic;
}

/** Monaco's line height in whole pixels. */
export function editorLineHeightPx(s: Pick<FontSettings, "editorFontSize" | "editorLineHeight">): number {
  return Math.max(s.editorFontSize + 2, Math.round((s.editorFontSize * s.editorLineHeight) / 100));
}

export interface GridMetrics {
  /** Cell text size in px. */
  font: number;
  /** Header and row-marker text size in px. */
  header: number;
  /** The header's key / foreign-key sign (ResultGrid drawKeySign): its square box in px, 14 at the 12 px default. */
  mark: number;
  /** Cell text weight. */
  weight: string;
  /** Horizontal cell padding in px (each side of a value and of a header's name). */
  padding: number;
  /**
   * Compact density: columns are fitted with no slot for the sort arrow, which is drawn over the end of the name when the
   * header is hovered or sorted. Comfortable keeps the slot, so the arrow never covers the name.
   */
  compact: boolean;
  row: number;
  headerRow: number;
  /** Width of one character of the cell font in px: 0.6 em until the font has loaded and been measured (measureAdvances). */
  advance: number;
  /** The same for the header font (600 weight, `header` px). */
  headerAdvance: number;
  /**
   * Width of the word "NULL" in the cell font, to 1/100 px rounded up (measureAdvances; unset until measured): the grid
   * fits a column holding NULL to its chip by it when it is wider than four advances.
   */
  nullWord?: number;
}

/** 0.6 em to 1/100 px: the advance of the common monospace fonts, used until the real one is measured. */
const em06 = (px: number) => Math.round(px * 60) / 100;

/** Room above and below the text of a row. */
const DENSITY_PAD: Record<GridDensity, number> = { compact: 4, comfortable: 6 };

/**
 * The grid's sizes, all whole pixels (fractional canvas text draws blurrier on Windows). Comfortable at 12 px gives
 * 22 px rows, a 26 px header and 8 px each side of the text; Compact gives 20 px rows and 3 px each side.
 */
export function gridMetrics(s: Pick<FontSettings, "gridFontSize" | "gridFontWeight" | "gridRowDensity">): GridMetrics {
  const font = Math.round(s.gridFontSize);
  const density: GridDensity = (GRID_DENSITIES as readonly string[]).includes(s.gridRowDensity) ? (s.gridRowDensity as GridDensity) : "comfortable";
  const compact = density === "compact";
  const row = Math.round(font * 4 / 3) + DENSITY_PAD[density];
  const header = Math.max(9, font - 1);
  return {
    font,
    header,
    mark: Math.round(header * 1.25),
    weight: (FONT_WEIGHTS as readonly string[]).includes(s.gridFontWeight) ? s.gridFontWeight : "400",
    padding: compact ? Math.max(3, Math.round(font / 4)) : Math.round((font * 2) / 3),
    compact,
    row,
    headerRow: row + 4,
    advance: em06(font),
    headerAdvance: em06(Math.max(9, font - 1)),
  };
}

type Measuring = Pick<CanvasRenderingContext2D, "font" | "measureText">;

/**
 * A 2D context to measure text with, or null where there is none. jsdom (the UI tests) has no canvas and logs "not
 * implemented" for getContext, so it is not asked.
 */
export function measuringContext(): Measuring | null {
  if (typeof document === "undefined" || (typeof navigator !== "undefined" && /jsdom/.test(navigator.userAgent))) return null;
  return document.createElement("canvas").getContext("2d");
}

/**
 * `m` with the real character widths of `stack` (the width of "0", which every monospace character shares), to 1/100 px
 * so the grid font's key stays stable. Unchanged without a context or when a width is not usable. Measured once per
 * font apply, never while drawing or scrolling.
 */
export function measureAdvances(m: GridMetrics, stack: string, ctx: Measuring | null): GridMetrics {
  if (!ctx) return m;
  const at = (font: string, fallback: number) => {
    ctx.font = font;
    const w = ctx.measureText("0").width;
    return Number.isFinite(w) && w > 0 ? Math.round(w * 100) / 100 : fallback;
  };
  const cell = `${m.weight} ${m.font}px ${stack}`;
  ctx.font = cell;
  const word = ctx.measureText("NULL").width;
  return {
    ...m, advance: at(cell, m.advance), headerAdvance: at(`600 ${m.header}px ${stack}`, m.headerAdvance),
    ...(Number.isFinite(word) && word > 0 ? { nullWord: Math.ceil(word * 100) / 100 } : {}),
  };
}

/**
 * Whether `family` is installed (or loaded as a web font): text in "family, fallback" must measure differently from the
 * fallback alone, for both a monospace and a serif fallback (one of them may happen to match). document.fonts.check()
 * cannot tell: it answers true for a family it does not know. Null when there is no canvas (tests, a locked-down webview).
 */
export function isFontAvailable(family: string, ctx?: Measuring | null): boolean | null {
  const c = ctx === undefined ? measuringContext() : ctx;
  if (!c) return null;
  const sample = "mmmmmmmmmmlli10OWQ@#";
  const width = (font: string) => {
    c.font = font;
    return c.measureText(sample).width;
  };
  for (const generic of ["monospace", "serif"]) {
    if (width(`72px "${family}", ${generic}`) !== width(`72px ${generic}`)) return true;
  }
  return false;
}

/** Whether `family` draws every character the same width (the grid cuts text by one fixed advance). */
export function isMonospace(family: string, ctx?: Measuring | null): boolean | null {
  const c = ctx === undefined ? measuringContext() : ctx;
  if (!c) return null;
  c.font = `72px "${family}", monospace`;
  return Math.abs(c.measureText("iiiii").width - c.measureText("WWWWW").width) < 0.5;
}
