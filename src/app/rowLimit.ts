// The row limit (ARCHITECTURE §7 "Row fetch limits"): how many rows Querithm reads of each result set, app-wide
// (`settings.maxRows`, 0 = no limit). Set only from the top bar's row-limit button (slice S1 of the two-row top bar plan,
// owner 2026-12-21); the Settings row that held it is gone, and the palette's "Row limit…" opens the button's menu.
// No React here, so the commands and Settings search reach it without the top bar.
import { settingLimits } from "../store/settings";

/** The menu's choices besides Custom… and No limit. */
export const ROW_LIMIT_PRESETS = [1_000, 10_000, 50_000, 100_000] as const;
/** A custom limit above this keeps so many rows in memory that the field warns, as No limit does. */
export const ROW_LIMIT_WARN = 1_000_000;
/** The range a custom limit takes (No limit is its own choice). */
export const ROW_LIMIT_MIN = 1;
export const ROW_LIMIT_MAX = settingLimits.maxRows.max;
/** What No limit, and a custom limit above ROW_LIMIT_WARN, costs. */
export const ROW_LIMIT_MEMORY_WARNING = "Every row is read and kept in memory. A very large result can run Querithm out of memory.";

const fmt = (n: number) => n.toLocaleString("en-US");

/** One decimal at most, none when it is .0 ("12.5k", "50k"). */
function short(n: number, unit: number, suffix: string) {
  const v = Math.floor((n / unit) * 10) / 10;
  return `${Number.isInteger(v) ? v : v.toFixed(1)}${suffix}`;
}

/** The button's face: `50k`, `1.5M`, `800`, or `∞` for No limit. The exact number is in its tooltip. */
export function rowLimitFace(n: number): string {
  if (n <= 0) return "∞";
  if (n < 1_000) return String(n);
  if (n < 1_000_000) return short(n, 1_000, "k");
  return short(n, 1_000_000, "M");
}

/** The button's tooltip and accessible name, in words. */
export function rowLimitLabel(n: number): string {
  if (n <= 0) return "Row limit: no limit";
  return `Row limit: Querithm stops reading after ${fmt(n)} ${n === 1 ? "row" : "rows"} per result set. The server still runs the whole query.`;
}

/** A custom limit typed in the field, or null when it is not a whole number in range. */
export function parseRowLimit(text: string): number | null {
  const t = text.trim().replace(/[,_\s]/g, "");
  if (!/^\d+$/.test(t)) return null;
  const n = Number(t);
  return Number.isSafeInteger(n) && n >= ROW_LIMIT_MIN && n <= ROW_LIMIT_MAX ? n : null;
}

const openers = new Set<() => void>();

/** Said when "Row limit…" finds no row-limit button to open. */
export const ROW_LIMIT_NOT_SHOWING = "The row limit is set from its button on the toolbar, which is not showing now. Try again once the toolbar is back.";

/** The top bar's row-limit button registers how to open its menu (one button; a set so a remount never loses it). */
export function onRowLimitMenuRequest(open: () => void): () => void {
  openers.add(open);
  return () => openers.delete(open);
}

/** Opens the row-limit menu (the palette's "Row limit…", Settings search); false when no top bar is showing. */
export function openRowLimitMenu(): boolean {
  const last = [...openers].pop();
  last?.();
  return !!last;
}
