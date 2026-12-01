// Go to column (Ctrl+G, §12) and the footer's "Cols a–b of N" readout: the matching rule, the visible-columns store the
// grid writes on scroll (no React state, so a scroll frame never re-renders the panel) and the per-tab opener the
// command calls. No React here: the command table imports this module.
import type { ColumnModel } from "./model";
import { toast } from "../store/ui";
import { displayKeys, isMac, splitBinding } from "../app/shortcuts";

export const GOTO_COLUMN = "results.gotoColumn";
/** Results only (command scope "results"): in the editor Ctrl+G stays Monaco's Go to line. */
export const GOTO_COLUMN_KEYS = ["Ctrl+G"];

/** The command's shortcuts after Settings › Keyboard (`keybindings` override): shown as written, and for aria-keyshortcuts. */
export function gotoColumnKeys(override: string | undefined): { shown: string; aria: string } {
  const keys = override ? splitBinding(override) : GOTO_COLUMN_KEYS;
  const aria = keys.map((k) => k.replace(/MacCtrl\+/g, "Control+").replace(/(^|\+)Ctrl\+/g, `$1${isMac ? "Meta" : "Control"}+`)).join(" ");
  return { shown: keys[0] ? displayKeys(keys[0]) : "", aria };
}

export interface ColumnMatch {
  /** Model index (the grid's column). */
  col: number;
  /** Where the needle starts in the name, -1 for an empty needle. */
  at: number;
}

/** Case-insensitive substring match on the name; by match position, then column order. An empty needle lists every column. */
export function matchColumns(columns: readonly Pick<ColumnModel, "name">[], query: string): ColumnMatch[] {
  const needle = query.trim().toLowerCase();
  const out: ColumnMatch[] = [];
  columns.forEach((c, col) => {
    const at = needle ? c.name.toLowerCase().indexOf(needle) : -1;
    if (!needle || at >= 0) out.push({ col, at });
  });
  if (needle) out.sort((a, b) => a.at - b.at || a.col - b.col);
  return out;
}

/** What screen readers hear for a column's details: its type, then key / foreign key / nullable in words. */
export function columnDetail(c: Pick<ColumnModel, "typeName" | "pk" | "fk" | "nullable">): string {
  return [c.typeName, c.pk && "primary key", c.fk && "foreign key", c.nullable === true && "nullable"].filter(Boolean).join(" · ");
}

/** Cumulative column offsets (length n + 1: column c spans offsets[c] to offsets[c + 1]), summed when widths change. */
export function columnOffsets(widths: readonly number[]): Float64Array {
  const out = new Float64Array(widths.length + 1);
  for (let c = 0; c < widths.length; c++) out[c + 1] = out[c] + widths[c];
  return out;
}

/**
 * First and last fully visible data columns. `x`/`width` is Glide's visible region (partly shown columns included),
 * `tx` the first column's offset (≤ 0 when it is cut on the left), `offsets` the columns' cumulative offsets
 * (`columnOffsets`), `viewport` the data area's width (without the row numbers). It reads only the region's columns.
 * One column wider than the view counts as shown alone; without a measured viewport the region is used as is.
 */
export function fullyVisibleColumns(region: { x: number; width: number }, tx: number, offsets: ArrayLike<number>, viewport: number): { first: number; last: number } {
  const end = Math.min(region.x + Math.max(region.width, 1), offsets.length - 1);
  if (!(viewport > 0)) return { first: region.x, last: Math.max(region.x, end - 1) };
  const base = offsets[region.x] - tx;
  let first = -1, last = -1;
  for (let c = region.x; c < end; c++) {
    const left = offsets[c] - base;
    const right = offsets[c + 1] - base;
    if (left >= -0.5 && right <= viewport + 0.5) {
      if (first < 0) first = c;
      last = c;
    }
  }
  return first < 0 ? { first: region.x, last: region.x } : { first, last };
}

export interface VisibleColumns {
  /** The result set the grid showed (a stale value from another set is not shown). */
  owner: object;
  first: number;
  last: number;
}

/** A tiny external store: the grid writes on every visible-region change, the footer readout listens and writes the DOM. */
export interface VisibleColumnsStore {
  get(): VisibleColumns | null;
  set(v: VisibleColumns): void;
  /** Forgets the value when `owner` showed it: a grid that goes away must not leave its result set reachable through
   *  the panel's store (the store lives as long as the panel; the result budget releases hidden runs). */
  release(owner: object): void;
  subscribe(f: () => void): () => void;
}

export function createVisibleColumns(): VisibleColumnsStore {
  let value: VisibleColumns | null = null;
  const subs = new Set<() => void>();
  return {
    get: () => value,
    set(v) {
      if (value && value.owner === v.owner && value.first === v.first && value.last === v.last) return;
      value = v;
      for (const f of subs) f();
    },
    release(owner) {
      if (value?.owner !== owner) return;
      value = null;
      for (const f of subs) f();
    },
    subscribe(f) {
      subs.add(f);
      return () => subs.delete(f);
    },
  };
}

/** The readout's text: "Cols 3–9 of 120", "Col 4 of 120", or "120 columns" before the grid has said what it shows. */
export function readoutText(total: number, v: { first: number; last: number } | null): string {
  if (!v) return `${total.toLocaleString("en-US")} ${total === 1 ? "column" : "columns"}`;
  const of = `of ${total.toLocaleString("en-US")}`;
  return v.first === v.last ? `Col ${v.first + 1} ${of}` : `Cols ${v.first + 1}–${v.last + 1} ${of}`;
}

/** The Results panel of each tab registers how to open its Go to column box; false when nothing can be opened. */
const openers = new Map<string, () => boolean>();

export function registerGoToColumn(tabId: string, open: () => boolean): () => void {
  openers.set(tabId, open);
  return () => {
    if (openers.get(tabId) === open) openers.delete(tabId);
  };
}

/** Ctrl+G / the palette: opens the box over the shown result set's columns, or says why it cannot. */
export function openGoToColumn(tabId: string) {
  if (!openers.get(tabId)?.()) toast("info", "Show a result set as a grid to go to one of its columns.");
}
