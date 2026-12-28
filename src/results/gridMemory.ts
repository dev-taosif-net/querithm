// A result grid's memory per result set and view (column widths, selection, scroll), kept outside the grid component so
// the Results panel can read a grid's column selection (Export › Selected columns) without loading the grid's chunk:
// this module holds types and lookups only, no Glide or React code. The grid makes the memory (ResultGrid.tsx `gridView`).
import type { GridSelection } from "@glideapps/glide-data-grid";
import type { ArrowResultSet } from "./model";
import type { GridMetrics } from "../theme/fonts";

/**
 * Starting widths fitted to the data (by column id): computed once from the first rows, then only a number column grows
 * when a later batch holds a wider value. User-resized widths (`widths`) always win and are never overwritten.
 */
export interface AutoWidths {
  px: Record<string, number>;
  /** Widest value, in advances (NULL counts as 4): text from the first rows, numbers from every row. */
  chars: Record<string, number>;
  /** Number columns (and dynamically typed ones whose non-NULL cells so far are all integer / real): never cut. */
  num: Record<string, boolean>;
  /** Columns with a NULL seen so far: their width keeps room for the whole NULL chip (`fitWidth`), in any font. */
  nulls: Record<string, boolean>;
  /** A dynamically typed column's number and other non-NULL cells so far. */
  classes: Record<string, { numbers: number; others: number }>;
  /** Float columns still being read in slices (`runNumberScans`): the next batch and row, the widest value so far. */
  scans: Record<string, { b: number; row: number; chars: number; nulls?: boolean }>;
  /** Batches already sampled. */
  batches: number;
  /** Bumped on every change, so the column list is rebuilt only then. */
  stamp: number;
  /** The grid font the widths were fitted at (GridFont key and metrics): a new font fits them again from `chars`. */
  font: string;
  m: GridMetrics;
}

// Result-owned state survives view switches and is released with the result set.
export interface GridViewMemory {
  widths: Record<string, number>;
  auto: AutoWidths | null;
  selection: GridSelection;
  /** The selection that nobody chose (the cursor a focus puts), while it is that very object: kept across a remount. */
  autoCursor?: GridSelection;
  order: number;
  x: number;
  y: number;
  /** The row height `y` was scrolled at: a grid shown again after a font change starts on the same row. */
  rowPx: number;
  /**
   * The column at the left edge when `x` was scrolled, and how far into it (0–1), at the grid font `font` (GridFont
   * key): a new font refits the widths, and the same column comes back to the left edge (keepLeftColumn).
   */
  left: { col: number; frac: number; font: string } | null;
}
export const gridViews = new WeakMap<ArrowResultSet, Map<string, GridViewMemory>>();

/** The grid's memory for `rs` in view `key`, or undefined when that grid was never shown. Never makes one. */
export function peekGridView(rs: ArrowResultSet, key: string): GridViewMemory | undefined {
  return gridViews.get(rs)?.get(key);
}

/**
 * The whole columns selected in `rs`'s grid of view `key` (Ctrl+click / Shift+click on headers), in grid order (left
 * to right), as indices into `rs.columns`. A cell range or selected rows give none. Empty when the grid was never shown
 * (no memory is made for it) or the rows were sorted or filtered since (the grid drops its selection then).
 */
export function selectedColumns(rs: ArrowResultSet, viewKey = "primary"): number[] {
  const view = peekGridView(rs, viewKey);
  if (!view || view.order !== rs.viewVersion) return [];
  const n = rs.columns.length;
  return view.selection.columns.toArray().filter((c) => Number.isInteger(c) && c >= 0 && c < n).sort((a, b) => a - b);
}
