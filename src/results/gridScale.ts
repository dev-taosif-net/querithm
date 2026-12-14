// The results grid's font (docs/plans/font-picker.md §4): the stack, the whole-pixel sizes and whether NULL may slant,
// in its own module so layout code can size panes without loading the grid (Glide stays out of the startup bundle).
// src/app/fontEffects.ts publishes a new value only once its font has loaded: Glide caches text metrics and vertical
// offsets per font string and never clears the offset cache, so a string drawn before its font arrived stays wrong.
// Only mounted grids subscribe (useGridFont); layout code reads the current value (gridFontNow).
import { create } from "zustand";
import { gridMetrics, MONO_FALLBACK, type GridMetrics } from "../theme/fonts";
import { defaultSettings } from "../store/settings";

export interface GridFont {
  /** Changes whenever anything the grid draws with changes (a grid re-themes, re-fits and re-scrolls only then). */
  key: string;
  /** The font family list (a concrete stack: canvas font strings cannot read CSS variables). */
  stack: string;
  metrics: GridMetrics;
  /** The font has a real italic face: a narrow NULL is drawn italic only then (never a synthetic slant). */
  italic: boolean;
}

/** The canvas font string of the grid's cells, e.g. `400 12px "Cascadia Mono Variable", …`. */
export const cellFont = (stack: string, m: GridMetrics) => `${m.weight} ${m.font}px ${stack}`;

export function gridFontOf(stack: string, metrics: GridMetrics, italic: boolean): GridFont {
  const m = metrics;
  return { key: `${cellFont(stack, m)}|${m.header}|${m.mark}|${m.padding}|${m.compact ? "c" : ""}|${m.row}|${m.headerRow}|${m.advance}|${m.headerAdvance}|${italic ? "i" : "n"}`, stack, metrics, italic };
}

/** What the grid draws with before the fonts are applied: the default font and size. */
export const DEFAULT_GRID_FONT: GridFont = gridFontOf(MONO_FALLBACK, gridMetrics(defaultSettings), true);

export const useGridFont = create<GridFont>(() => DEFAULT_GRID_FONT);

/** The grid font now (no subscription: for layout code and draw paths). */
export const gridFontNow = (): GridFont => useGridFont.getState();
