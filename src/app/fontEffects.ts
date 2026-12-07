// Applies the editor and results-grid font settings (docs/plans/font-picker.md §4, §6). Run by SettingsEffects (App.tsx)
// whenever fontKey() changes: loads the chosen face(s) under a time limit, checks that an installed font is really there,
// then sets the CSS variables, tells the Monaco editors (editors.ts, onFontsApplied) and publishes the grid's font
// (results/gridScale.ts). Only the latest request applies. No Monaco import here: the Settings page reads useFontStatus.
import { create } from "zustand";
import { useSettings } from "../store/settings";
import { withTimeLimit } from "../ipc/timeLimit";
import {
  editorLineHeightPx, FONT_WEIGHTS, fontStack, gridMetrics, hasItalic, isFontAvailable, isMonospace, monoPreset, MONO_FALLBACK, sanitizeFontFamily,
  surfaceFont, SYSTEM_MONO_FAMILIES, type FontSettings,
} from "../theme/fonts";
import { gridFontOf, useGridFont } from "../results/gridScale";

/**
 * How a surface's chosen font turned out. "missing": an installed (system or typed) font is not on this computer;
 * "timeout": a bundled font did not load within FONT_LOAD_LIMIT_MS (or failed); "proportional": a typed grid font is not
 * monospace (the grid cuts text by one fixed advance). In every case but "ok" the surface draws with the default font.
 */
export type FontStatus = "ok" | "missing" | "timeout" | "proportional";

export interface FontStatusState {
  editor: FontStatus;
  grid: FontStatus;
}

/** For the Settings page: whether the chosen editor / grid font is in use. Changes only when a status does. */
export const useFontStatus = create<FontStatusState>(() => ({ editor: "ok", grid: "ok" }));

/** A font load is local (bundled files), but a broken webview must never leave the fonts unapplied. */
export const FONT_LOAD_LIMIT_MS = 3000;

/** The default font (MONO_FALLBACK's first family) has a real italic face. */
const DEFAULT_ITALIC = monoPreset("cascadia-mono").italic;

/** The settings that change what fonts are drawn with, as one primitive (SettingsEffects re-applies only on a change). */
export function fontKey(s: FontSettings): string {
  return [
    s.editorFontFamily, s.editorFontCustom, s.editorFontSize, s.editorFontWeight, s.editorLineHeight,
    s.gridFontFamily, s.gridFontCustom, s.gridFontSize, s.gridFontWeight, s.gridRowDensity,
  ].join("|");
}

/** The editor font as last applied: what Monaco and --font-editor draw with. */
interface EditorFont {
  stack: string;
  size: number;
  weight: string;
  lineHeight: number;
  italic: boolean;
}

let editorFont: EditorFont | null = null;
let editorFontApplied = "";

function editorFontFrom(s: FontSettings, stack: string, italic: boolean): EditorFont {
  const weight = (FONT_WEIGHTS as readonly string[]).includes(s.editorFontWeight) ? s.editorFontWeight : "400";
  return { stack, size: s.editorFontSize, weight, lineHeight: editorLineHeightPx(s), italic };
}

/**
 * The font options of every Monaco editor (the shared and spare editors, diff and viewer editors): the applied editor
 * font, or the settings' own before the first apply. Code ligatures stay off (the bundled fonts have none; a typed
 * font's would turn `!=` into one glyph).
 */
export function fontOptions(): { fontFamily: string; fontSize: number; fontWeight: string; lineHeight: number; fontLigatures: false } {
  const s = useSettings.getState();
  const e = editorFont ?? editorFontFrom(s, fontStack(s, "editor"), hasItalic(s, "editor"));
  return { fontFamily: e.stack, fontSize: e.size, fontWeight: e.weight, lineHeight: e.lineHeight, fontLigatures: false };
}

/** Whether the applied editor font has a real italic face (Monaco's italic token rules are dropped otherwise). */
export function editorItalic(): boolean {
  return editorFont?.italic ?? hasItalic(useSettings.getState(), "editor");
}

const appliedListeners = new Set<() => void>();
/** Called after an apply that changed the editor font (editors.ts: every Monaco editor, then remeasureFonts). */
export function onFontsApplied(l: () => void): () => void {
  appliedListeners.add(l);
  return () => appliedListeners.delete(l);
}

/** What applyFonts reads from the page: replaced in tests. */
export interface FontEnv {
  /** document.fonts; undefined where the webview has none (nothing to wait for). */
  fonts?: Pick<FontFaceSet, "load">;
  /** A 2D context for the installed-font test; null where there is no canvas (the font is then taken as installed). */
  ctx?: Pick<CanvasRenderingContext2D, "font" | "measureText"> | null;
  limitMs?: number;
}

interface Resolved {
  stack: string;
  italic: boolean;
  status: FontStatus;
}

const fallback = (status: FontStatus): Resolved => ({ stack: MONO_FALLBACK, italic: DEFAULT_ITALIC, status });

async function resolveSurface(s: FontSettings, surface: "editor" | "grid", env: Required<Pick<FontEnv, "limitMs">> & FontEnv, ctx: () => FontEnv["ctx"]): Promise<Resolved> {
  const { id, custom } = surfaceFont(s, surface);
  const p = monoPreset(id);
  const stack = fontStack(s, surface);
  const italic = hasItalic(s, surface);
  if (p.id === "custom" && !sanitizeFontFamily(custom)) return { stack, italic: DEFAULT_ITALIC, status: "ok" }; // no name: the default
  if (!p.bundled) {
    // Installed fonts need no load; they must be there. A typed grid font must be monospace too.
    const names: string[] = p.id === "system" ? [...SYSTEM_MONO_FAMILIES] : [sanitizeFontFamily(custom)];
    if (!names.some((n) => isFontAvailable(n, ctx()) !== false)) return fallback("missing");
    if (surface === "grid" && p.id === "custom" && isMonospace(names[0], ctx()) === false) return fallback("proportional");
    return { stack, italic, status: "ok" };
  }
  if (!env.fonts) return { stack, italic, status: "ok" };
  // The weights the surface draws with (the grid's headers 600, its key marks 800), and the italic face when the font
  // has one. A variable font is one file per style: the loads after the first are the same file. Only the faces whose
  // unicode-range covers the sample (latin) are fetched.
  const m = gridMetrics(s);
  const weights = surface === "editor" ? [editorFontFrom(s, stack, italic).weight, "700"] : [m.weight, "600", "800"];
  const specs = [...new Set(weights)].map((w) => `${w} 16px "${p.family}"`);
  if (italic) specs.push(`italic ${specs[0]}`);
  try {
    await withTimeLimit(Promise.all(specs.map((f) => env.fonts!.load(f))), env.limitMs, `The font ${p.label} did not load in time`);
    return { stack, italic, status: "ok" };
  } catch {
    return fallback("timeout");
  }
}

let generation = 0;

/**
 * Applies the font settings: loads and checks the chosen fonts, then (only if no later call started meanwhile) sets
 * --font-editor / --font-editor-weight / --font-grid, the editor's italic flag (data-editor-italic), the status store,
 * the editors (onFontsApplied, when the editor font changed) and the grid's font (when it changed). A font that is not
 * there, does not load in time or (grid) is not monospace is drawn with the default stack, and its status says so; the
 * stored setting is kept. Returns whether this call applied.
 */
export async function applyFonts(s: FontSettings = useSettings.getState(), env: FontEnv = {}): Promise<boolean> {
  const gen = ++generation;
  const e = { fonts: "fonts" in env ? env.fonts : typeof document !== "undefined" ? document.fonts : undefined, limitMs: env.limitMs ?? FONT_LOAD_LIMIT_MS };
  let canvas: FontEnv["ctx"] | undefined = env.ctx;
  // One canvas per apply, made only when an installed font is checked.
  const ctx = () => (canvas !== undefined ? canvas : (canvas = typeof document !== "undefined" ? document.createElement("canvas").getContext("2d") : null));
  const sameFont = s.gridFontFamily === "editor";
  const [editor, grid] = await Promise.all([
    resolveSurface(s, "editor", e, ctx),
    sameFont ? null : resolveSurface(s, "grid", e, ctx),
  ]);
  if (gen !== generation) return false;
  // The grid follows the editor's font, but takes a proportional one: then the default.
  const g = grid ?? (editor.status === "ok" && monoPreset(s.editorFontFamily).id === "custom" && isMonospace(sanitizeFontFamily(s.editorFontCustom), ctx()) === false ? fallback("proportional") : editor);

  const ef = editorFontFrom(s, editor.stack, editor.italic);
  if (typeof document !== "undefined") {
    const root = document.documentElement;
    root.style.setProperty("--font-editor", ef.stack);
    root.style.setProperty("--font-editor-weight", ef.weight);
    root.style.setProperty("--font-grid", g.stack);
    if (ef.italic) delete root.dataset.editorItalic;
    else root.dataset.editorItalic = "none";
  }
  const status = useFontStatus.getState();
  if (status.editor !== editor.status || status.grid !== g.status) useFontStatus.setState({ editor: editor.status, grid: g.status });

  editorFont = ef;
  const editorKey = JSON.stringify(ef);
  if (editorKey !== editorFontApplied) {
    editorFontApplied = editorKey;
    for (const l of appliedListeners) {
      try {
        l();
      } catch (err) {
        console.error("applying the editor font failed", err);
      }
    }
  }
  const next = gridFontOf(g.stack, gridMetrics(s), g.italic);
  if (next.key !== useGridFont.getState().key) useGridFont.setState(next, true);
  return true;
}

let retrying: Promise<boolean> | null = null;

/**
 * Applies the fonts again when one of them is not in use (missing, timed out, proportional): a font installed or a
 * load that failed since. Called when Settings shows a font row and when the font list opens. One retry at a time.
 */
export function retryFailedFonts(env?: FontEnv): Promise<boolean> | null {
  const st = useFontStatus.getState();
  if (st.editor === "ok" && st.grid === "ok") return null;
  if (!retrying) {
    retrying = applyFonts(undefined, env)
      .catch(() => false)
      .finally(() => (retrying = null));
  }
  return retrying;
}

/** Tests: forget what was applied. */
export function resetFontEffects() {
  generation++;
  editorFont = null;
  editorFontApplied = "";
  retrying = null;
  useFontStatus.setState({ editor: "ok", grid: "ok" }, true);
}
