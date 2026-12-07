// Applies the editor and results-grid font settings (docs/plans/font-picker.md §4, §6). Run by SettingsEffects (App.tsx)
// whenever fontKey() changes: loads the chosen face(s) under a time limit, checks that an installed font is really there,
// then sets the CSS variables, tells the Monaco editors (editors.ts, onFontsApplied) and publishes the grid's font
// (results/gridScale.ts). Only the latest request applies. No Monaco import here: the Settings page reads useFontStatus.
// The fonts last applied are also kept in the webview's own storage (querithm.fontBoot, plan §2) and drawn at start,
// before the settings arrive from the engine, so a user with another font sees no switch at start.
import { create } from "zustand";
import { sanitizeSettings, useSettings } from "../store/settings";
import { withTimeLimit } from "../ipc/timeLimit";
import {
  DEFAULT_MONO_PRESET, editorLineHeightPx, FONT_WEIGHTS, fontStack, gridMetrics, hasItalic, isFontAvailable, isMonospace, measureAdvances, measuringContext,
  monoPreset, MONO_FALLBACK, MONO_INSTALLED_FALLBACK, sanitizeFontFamily, surfaceFont, SYSTEM_MONO_FAMILIES, type FontSettings, type MonoPreset,
} from "../theme/fonts";
import { gridFontOf, useGridFont } from "../results/gridScale";

/**
 * How a surface's chosen font turned out. "missing": an installed (system or typed) font is not on this computer;
 * "timeout": a bundled font did not load within FONT_LOAD_LIMIT_MS (it is applied once it does); "failed": a bundled font
 * could not be read (the webview keeps that answer until it restarts); "proportional": a typed grid font is not
 * monospace (the grid cuts text by one fixed advance). In every case but "ok" the surface draws with the default font.
 */
export type FontStatus = "ok" | "missing" | "timeout" | "failed" | "proportional";

export interface FontStatusState {
  editor: FontStatus;
  grid: FontStatus;
  /** The font choice each status is about (fontChoiceKey): a status is shown only for the font it was found for. */
  editorFor: string;
  gridFor: string;
  /** What draws instead when a status is not "ok": the bundled default, or installed fonts when it has not loaded. */
  editorUsing: FontStandIn;
  gridUsing: FontStandIn;
}

/** The font drawn in place of one not in use. */
export type FontStandIn = "default" | "installed";

/** For the Settings page: whether the chosen editor / grid font is in use. Changes only when a status does. */
export const useFontStatus = create<FontStatusState>(() => ({ editor: "ok", grid: "ok", editorFor: "", gridFor: "", editorUsing: "default", gridUsing: "default" }));

/** The preset and typed name a surface draws with, as one string (FontStatusState.editorFor / gridFor). */
export function fontChoiceKey(s: FontSettings, surface: "editor" | "grid"): string {
  const f = surfaceFont(s, surface);
  const id = monoPreset(f.id).id;
  return `${id}|${id === "custom" ? sanitizeFontFamily(f.custom) : ""}`;
}

/** A font load is local (bundled files), but a broken webview must never leave the fonts unapplied. */
export const FONT_LOAD_LIMIT_MS = 3000;

const DEFAULT_PRESET = monoPreset(DEFAULT_MONO_PRESET);

/** The settings that change what fonts are drawn with (fontKey, the start cache). */
export const FONT_SETTING_KEYS = [
  "editorFontFamily", "editorFontCustom", "editorFontSize", "editorFontWeight", "editorLineHeight",
  "gridFontFamily", "gridFontCustom", "gridFontSize", "gridFontWeight", "gridRowDensity",
] as const satisfies readonly (keyof FontSettings)[];

/** The settings that change what fonts are drawn with, as one primitive (SettingsEffects re-applies only on a change). */
export function fontKey(s: FontSettings): string {
  return FONT_SETTING_KEYS.map((k) => s[k]).join("|");
}

// ---- Start cache (querithm.fontBoot): font choices and sizes, no user data beyond a font name.

/** Where the fonts last applied are kept for the next start, the way uiScale and the theme are (W8). */
export const FONT_BOOT_CACHE = "querithm.fontBoot";

let bootRead: Partial<FontSettings> | null | undefined;

/** The font settings kept at the last run, cleaned like saved settings (read once); null without a usable cache. */
export function cachedFontSettings(): Partial<FontSettings> | null {
  if (bootRead !== undefined) return bootRead;
  bootRead = null;
  try {
    const raw: unknown = JSON.parse(localStorage.getItem(FONT_BOOT_CACHE) ?? "null");
    if (raw && typeof raw === "object" && (raw as { v?: unknown }).v === 1) {
      const { values } = sanitizeSettings(raw);
      const out: Partial<FontSettings> = {};
      for (const k of FONT_SETTING_KEYS) if (values[k] !== undefined) (out as Record<string, unknown>)[k] = values[k];
      bootRead = out;
    }
  } catch {
    // Unreadable or refused (a locked-down webview): start with the defaults, then apply the settings once they load.
  }
  return bootRead;
}

/** The font settings to draw with: the settings once loaded, before that the start cache's (else the defaults). */
export function shownFonts<T extends FontSettings & { loaded?: boolean }>(s: T): FontSettings {
  if (s.loaded !== false) return s;
  const c = cachedFontSettings();
  return c ? { ...s, ...c } : s;
}

/** Keeps the loaded font settings for the next start (only when they changed). */
export function keepFontBoot(s: FontSettings) {
  const text = JSON.stringify({ v: 1, ...Object.fromEntries(FONT_SETTING_KEYS.map((k) => [k, s[k]])) });
  try {
    if (localStorage.getItem(FONT_BOOT_CACHE) !== text) localStorage.setItem(FONT_BOOT_CACHE, text);
  } catch {
    // Not kept: the next start draws the default until the settings load.
  }
}

// ---- The applied editor font.

/** The editor font as last applied: what Monaco and --font-editor draw with. */
interface EditorFont {
  stack: string;
  size: number;
  weight: string;
  lineHeight: number;
  italic: boolean;
}

/** The editor font last applied (null before the first apply). Notebook cells size themselves by it (useEditorFontPx). */
const useAppliedEditor = create<{ font: EditorFont | null }>(() => ({ font: null }));
let editorFontApplied = "";

function editorFontFrom(s: FontSettings, stack: string, italic: boolean): EditorFont {
  const weight = (FONT_WEIGHTS as readonly string[]).includes(s.editorFontWeight) ? s.editorFontWeight : "400";
  return { stack, size: s.editorFontSize, weight, lineHeight: editorLineHeightPx(s), italic };
}

/**
 * The font options of every Monaco editor (the shared and spare editors, diff and viewer editors): the applied editor
 * font, or the shown settings' own before the first apply. Code ligatures stay off (the bundled fonts have none; a typed
 * font's would turn `!=` into one glyph).
 */
export function fontOptions(): { fontFamily: string; fontSize: number; fontWeight: string; lineHeight: number; fontLigatures: false } {
  const s = shownFonts(useSettings.getState());
  const e = useAppliedEditor.getState().font ?? editorFontFrom(s, fontStack(s, "editor"), hasItalic(s, "editor"));
  return { fontFamily: e.stack, fontSize: e.size, fontWeight: e.weight, lineHeight: e.lineHeight, fontLigatures: false };
}

/**
 * The editor's font size and line height in px as Monaco draws them: the applied font, else the shown settings (before
 * the first apply). A notebook cell sized from the settings alone would take a new line height before the editor does.
 */
export function useEditorFontPx(): { size: number; lineHeight: number } {
  const applied = useAppliedEditor((a) => (a.font ? `${a.font.size}|${a.font.lineHeight}` : null));
  const own = useSettings((x) => {
    const f = shownFonts(x);
    return `${f.editorFontSize}|${editorLineHeightPx(f)}`;
  });
  const [size, lineHeight] = (applied ?? own).split("|").map(Number);
  return { size, lineHeight };
}

const appliedListeners = new Set<() => void>();
/** Called after an apply that changed the editor font (editors.ts: every Monaco editor, then remeasureFonts). */
export function onFontsApplied(l: () => void): () => void {
  appliedListeners.add(l);
  return () => appliedListeners.delete(l);
}

// ---- Resolving and applying.

/** What applyFonts reads from the page: replaced in tests. */
export interface FontEnv {
  /** document.fonts; undefined where the webview has none (nothing to wait for). `check` tells whether a face has loaded. */
  fonts?: Pick<FontFaceSet, "load"> & Partial<Pick<FontFaceSet, "check">>;
  /** A 2D context for the installed-font test and the grid's advance; null where there is no canvas. */
  ctx?: Pick<CanvasRenderingContext2D, "font" | "measureText"> | null;
  limitMs?: number;
}

type Env = Required<Pick<FontEnv, "limitMs">> & FontEnv;

interface Resolved {
  stack: string;
  italic: boolean;
  status: FontStatus;
  /** What draws when the status is not "ok". */
  using: FontStandIn;
  /** A load that missed the time limit: when it settles, the fonts are applied again. */
  late?: Promise<void>;
}

/** The weights a surface draws with: the editor's weight and bold; the grid's cell weight, headers (600), key marks (800). */
function weightsFor(s: FontSettings, surface: "editor" | "grid"): string[] {
  const w = surface === "editor" ? [editorFontFrom(s, "", false).weight, "700"] : [gridMetrics(s).weight, "600", "800"];
  return [...new Set(w)];
}

type Load = { result: "ok" } | { result: "timeout"; late: Promise<void> } | { result: "failed" };

/**
 * Loads a bundled preset's faces: every weight drawn, plus italic when the font has one. A variable font is one file per
 * style: the loads after the first are the same file. Only the faces whose unicode-range covers the sample (latin) are
 * fetched.
 */
async function loadFaces(p: MonoPreset, weights: string[], env: Env): Promise<Load> {
  if (!env.fonts) return { result: "ok" };
  const specs = weights.map((w) => `${w} 16px "${p.family}"`);
  if (p.italic) specs.push(`italic ${specs[0]}`);
  const message = `The font ${p.label} did not load in time`;
  let load: Promise<unknown>;
  try {
    load = Promise.all(specs.map((f) => env.fonts!.load(f)));
  } catch {
    return { result: "failed" }; // a FontFaceSet that throws instead of rejecting
  }
  try {
    await withTimeLimit(load, env.limitMs, message);
    return { result: "ok" };
  } catch (e) {
    if (e instanceof Error && e.message === message) return { result: "timeout", late: load.then(() => {}, () => {}) };
    return { result: "failed" };
  }
}

/** Whether the default font's regular face has loaded (FontFaceSet.check; false where that cannot be told). */
function defaultLoaded(env: Env): boolean {
  try {
    return env.fonts?.check?.(`400 16px "${DEFAULT_PRESET.family}"`) ?? false;
  } catch {
    return false;
  }
}

/**
 * The default font for a surface whose own font is not in use. With `load`, it is loaded first (under the same limit);
 * otherwise it is used only if it has already loaded. A default that has not loaded is left out of the stack: Glide
 * keeps the metrics of the first font a font string drew with, so a stack whose first font arrives later stays wrong.
 */
async function defaultFace(s: FontSettings, surface: "editor" | "grid", status: FontStatus, env: Env, load: boolean): Promise<Resolved> {
  const loaded = load ? await loadFaces(DEFAULT_PRESET, weightsFor(s, surface), env) : null;
  const ready = loaded ? loaded.result === "ok" : defaultLoaded(env);
  const r: Resolved = { stack: ready ? MONO_FALLBACK : MONO_INSTALLED_FALLBACK, italic: ready ? DEFAULT_PRESET.italic : true, status, using: ready ? "default" : "installed" };
  // The default arriving after the limit is drawn then too.
  return loaded?.result === "timeout" ? { ...r, late: loaded.late } : r;
}

async function resolveSurface(s: FontSettings, surface: "editor" | "grid", env: Env, ctx: () => FontEnv["ctx"]): Promise<Resolved> {
  const { id, custom } = surfaceFont(s, surface);
  let p = monoPreset(id);
  // A typed font with no usable name draws with the default.
  if (p.id === "custom" && !sanitizeFontFamily(custom)) p = DEFAULT_PRESET;
  if (!p.bundled) {
    // Installed fonts need no load; they must be there. A typed grid font must be monospace too.
    const names: string[] = p.id === "system" ? [...SYSTEM_MONO_FAMILIES] : [sanitizeFontFamily(custom)];
    if (!names.some((n) => isFontAvailable(n, ctx()) !== false)) return defaultFace(s, surface, "missing", env, true);
    if (surface === "grid" && p.id === "custom" && isMonospace(names[0], ctx()) === false) return defaultFace(s, surface, "proportional", env, true);
    return { stack: fontStack(s, surface), italic: hasItalic(s, surface), status: "ok", using: "default" };
  }
  const loaded = await loadFaces(p, weightsFor(s, surface), env);
  if (loaded.result === "ok") return { stack: p === DEFAULT_PRESET ? MONO_FALLBACK : fontStack(s, surface), italic: p.italic, status: "ok", using: "default" };
  // The chosen bundled font is not ready: the default if it has loaded, else the installed fonts.
  const fb = await defaultFace(s, surface, loaded.result, env, false);
  return loaded.result === "timeout" ? { ...fb, late: loaded.late } : fb;
}

let generation = 0;

/**
 * Applies the font settings (by default the shown ones: the start cache's until the settings load): loads and checks
 * the chosen fonts, then (only if no later call started meanwhile) sets --font-editor / --font-editor-weight, the
 * editor's italic flag (data-editor-italic), the status store, the editors (onFontsApplied, when the editor font
 * changed) and the grid's font (when it changed), with the grid font's real character widths. A font that is not there,
 * does not load in time or (grid) is not monospace is drawn with the default stack, and its status says so; the stored
 * setting is kept. A font that missed the time limit is applied when it arrives (if nothing was applied since).
 * Returns whether this call applied.
 */
export async function applyFonts(given?: FontSettings, env: FontEnv = {}): Promise<boolean> {
  const gen = ++generation;
  const s = given ?? shownFonts(useSettings.getState());
  const e: Env = { fonts: "fonts" in env ? env.fonts : typeof document !== "undefined" ? document.fonts : undefined, limitMs: env.limitMs ?? FONT_LOAD_LIMIT_MS, ctx: env.ctx };
  let canvas: FontEnv["ctx"] | undefined = env.ctx;
  // One canvas per apply, made on first use.
  const ctx = () => (canvas !== undefined ? canvas : (canvas = measuringContext()));
  const sameFont = s.gridFontFamily === "editor";
  const [editor, own] = await Promise.all([
    resolveSurface(s, "editor", e, ctx),
    sameFont ? null : resolveSurface(s, "grid", e, ctx),
  ]);
  if (gen !== generation) return false;
  // The grid follows the editor's font, but not a proportional one: then the default.
  const followsProportional = !own && editor.status === "ok" && monoPreset(s.editorFontFamily).id === "custom" && isMonospace(sanitizeFontFamily(s.editorFontCustom), ctx()) === false;
  const g = own ?? (followsProportional ? await defaultFace(s, "grid", "proportional", e, true) : editor);
  if (gen !== generation) return false;

  const ef = editorFontFrom(s, editor.stack, editor.italic);
  if (typeof document !== "undefined") {
    const root = document.documentElement;
    root.style.setProperty("--font-editor", ef.stack);
    root.style.setProperty("--font-editor-weight", ef.weight);
    if (ef.italic) delete root.dataset.editorItalic;
    else root.dataset.editorItalic = "none";
  }
  const status = useFontStatus.getState();
  const next: FontStatusState = {
    editor: editor.status, grid: g.status, editorFor: fontChoiceKey(s, "editor"), gridFor: fontChoiceKey(s, "grid"), editorUsing: editor.using, gridUsing: g.using,
  };
  if ((Object.keys(next) as (keyof FontStatusState)[]).some((k) => status[k] !== next[k])) useFontStatus.setState(next);

  const editorKey = JSON.stringify(ef);
  if (editorKey !== editorFontApplied) {
    editorFontApplied = editorKey;
    useAppliedEditor.setState({ font: ef });
    for (const l of appliedListeners) {
      try {
        l();
      } catch (err) {
        console.error("applying the editor font failed", err);
      }
    }
  }
  const font = gridFontOf(g.stack, measureAdvances(gridMetrics(s), g.stack, ctx()), g.italic);
  if (font.key !== useGridFont.getState().key) useGridFont.setState(font, true);

  // A font that missed the limit: applied again once its load settles (loaded: drawn; failed: the status says so),
  // unless another apply came first. Each load on its own, so one that never settles does not hold back the other.
  // The second apply finds the load settled, so this never repeats.
  for (const late of new Set([editor.late, g.late])) {
    void late?.then(() => {
      if (gen === generation) void applyFonts(given, env).catch((err) => console.error("applying the fonts failed", err));
    });
  }
  return true;
}

let retrying: Promise<boolean> | null = null;

/**
 * Applies the fonts again when one of them is not in use (missing, timed out, proportional): a font installed or a
 * load that finished since. Called when Settings shows a font row and when the font list opens. One retry at a time.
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

/** Tests: forget what was applied and the start cache read. */
export function resetFontEffects() {
  generation++;
  useAppliedEditor.setState({ font: null }, true);
  editorFontApplied = "";
  retrying = null;
  bootRead = undefined;
  useFontStatus.setState({ editor: "ok", grid: "ok", editorFor: "", gridFor: "", editorUsing: "default", gridUsing: "default" }, true);
}
