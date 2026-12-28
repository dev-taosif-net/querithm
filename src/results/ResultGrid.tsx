// Glide Data Grid over Arrow vectors (§7 Grid wiring). The grid owns its canvas; React does not re-render on scroll.
// When the result set is editable the same grid stages edits: values come from the staging overlay first.
import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState, useSyncExternalStore, type KeyboardEvent as ReactKeyboardEvent, type MouseEvent as ReactMouseEvent, type MutableRefObject, type TouchEvent as ReactTouchEvent } from "react";
import { createPortal } from "react-dom";
import {
  CompactSelection, DataEditor, GridCellKind, drawTextCell, getMiddleCenterBias, roundedRect, type CellClickedEventArgs, type DataEditorRef, type DrawCellCallback, type DrawHeaderCallback, type EditableGridCell, type FillPatternEventArgs, type GridCell, type GridColumn, type GridKeyEventArgs,
  type GridMouseEventArgs, type GridSelection, type Item, type SpriteMap, type Theme,
} from "@glideapps/glide-data-grid";
import "@glideapps/glide-data-grid/dist/index.css";
import { StorageClass, type ArrowResultSet, type ColumnModel } from "./model";
import { brief, CUT_BINARY, typedCell, type Cell, type GridStaging, type RowRef } from "./staging";
import { duplicateRows } from "./gridEdit";
import { isDecimal } from "./cellInput";
import { cqlIn, CUT_IN_LIST } from "./cqlIn";
import { rpc } from "../ipc/client";
import { busyKey, isBusy, trackBusy } from "../app/busy";
import { contrastRatio, parseHex, useThemeKey } from "../app/tabStyle";
import { toast, useUi } from "../store/ui";
import { useSettings } from "../store/settings";
import { selectionStats, type SelectionStats } from "./selectionStats";
export { formatStatNumber, type SelectionStats } from "./selectionStats";
import { clampLeft } from "./tipPosition";
import { cellFont, gridFontNow, useGridFont, type GridFont } from "./gridScale";
import { installFontWheel } from "../app/fontWheel";
import { measuringContext, type GridMetrics } from "../theme/fonts";
import { DEFAULT_ENGINE, dialectOf, DIALECTS } from "../engines";
import type { Engine } from "../ipc/contract";
import { columnOffsets, fullyVisibleColumns, type VisibleColumnsStore } from "./goToColumn";
import { columnFlashRect, startColumnFlash, type ColumnFlash } from "./columnFlash";
import { base64ToBytes, hexLiteral, UNAVAILABLE_NOTE, unavailableNote } from "./viewers/detect";
import { fillCells, fillCount, MAX_FILL_CELLS } from "./fill";
import { displayKeys, isMac } from "../app/shortcuts";
import { plural } from "../app/plural";
import { gridViews, type GridViewMemory } from "./gridMemory";
import { copyGrid } from "./copyGrid";
import { DropMenu, type MenuEntry } from "../app/ToolbarMenu";
export { selectedColumns } from "./gridMemory";

/** The grid's memory for `rs` in view `key`, made when there is none (a grid is being shown). */
export function gridView(rs: ArrowResultSet, key: string): GridViewMemory {
  let views = gridViews.get(rs);
  if (!views) gridViews.set(rs, views = new Map());
  let view = views.get(key);
  if (!view) views.set(key, view = { widths: {}, auto: null, selection: { columns: CompactSelection.empty(), rows: CompactSelection.empty() }, order: rs.viewVersion, x: 0, y: 0, rowPx: gridFontNow().metrics.row, left: null });
  if (view.order !== rs.viewVersion) {
    view.selection = { columns: CompactSelection.empty(), rows: CompactSelection.empty() };
    view.order = rs.viewVersion;
  }
  return view;
}

/**
 * The remembered scroll position moved to `row` px rows, on the same top row (round(y / old row)). Returns that row, or
 * null when the row height did not change.
 */
export function keepTopRow(memory: Pick<GridViewMemory, "y" | "rowPx">, row: number): number | null {
  if (memory.rowPx === row) return null;
  const top = memory.rowPx > 0 ? Math.round(memory.y / memory.rowPx) : 0;
  memory.rowPx = row;
  memory.y = top * row;
  return top;
}

/** The column whose span holds `x` (a column's offsets, columnOffsets) and how far into it, 0–1. A binary search. */
export function leftColumn(x: number, offsets: ArrayLike<number>): { col: number; frac: number } {
  const last = offsets.length - 2;
  if (last < 0) return { col: 0, frac: 0 };
  let lo = 0, hi = last;
  while (lo < hi) {
    const mid = (lo + hi + 1) >> 1;
    if (offsets[mid] <= x) lo = mid;
    else hi = mid - 1;
  }
  const w = offsets[lo + 1] - offsets[lo];
  return { col: lo, frac: w > 0 ? Math.min(1, Math.max(0, (x - offsets[lo]) / w)) : 0 };
}

/**
 * The remembered horizontal position moved onto the refitted widths of grid font `font`: the same column, as far into it,
 * at the left edge. Returns the new scrollLeft, or null when the font did not change since it was scrolled.
 */
export function keepLeftColumn(memory: Pick<GridViewMemory, "x" | "left">, font: string, offsets: ArrayLike<number>): number | null {
  const left = memory.left;
  if (!left || left.font === font || offsets.length < 2) return null;
  memory.left = { col: Math.min(left.col, offsets.length - 2), frac: left.frac, font };
  return (memory.x = leftColumnX(memory.left, offsets));
}

/** The scrollLeft that puts `left` (a column and how far into it) at the left edge of columns at `offsets`. */
export function leftColumnX(left: { col: number; frac: number }, offsets: ArrayLike<number>): number {
  if (offsets.length < 2) return 0;
  const col = Math.min(left.col, offsets.length - 2);
  return Math.round(offsets[col] + left.frac * (offsets[col + 1] - offsets[col]));
}

function cssVar(name: string) {
  return getComputedStyle(document.documentElement).getPropertyValue(name).trim();
}

/** A theme color at `alpha` (canvas cannot resolve CSS variables or color-mix). */
export function tint(color: string, alpha: number): string {
  const c = color.trim();
  let r = 0, g = 0, b = 0;
  if (/^#[0-9a-f]{3,4}$/i.test(c)) [r, g, b] = [1, 2, 3].map((i) => parseInt(c[i] + c[i], 16));
  else if (/^#[0-9a-f]{6}([0-9a-f]{2})?$/i.test(c)) [r, g, b] = [1, 3, 5].map((i) => parseInt(c.slice(i, i + 2), 16));
  else {
    const m = /rgba?\(\s*([\d.]+)[\s,]+([\d.]+)[\s,]+([\d.]+)/i.exec(c);
    if (!m) return c;
    [r, g, b] = [m[1], m[2], m[3]].map(Number);
  }
  return `rgba(${r}, ${g}, ${b}, ${alpha})`;
}

/** Of `candidates`, the one with the most contrast on `bg` (hex colors; unreadable ones are skipped). */
function inkOn(bg: string, candidates: string[]): string {
  const back = parseHex(bg);
  let best = candidates[0], most = -1;
  if (!back) return best;
  for (const c of candidates) {
    const fg = parseHex(c);
    const r = fg ? contrastRatio(fg, back) : -1;
    if (r > most) [best, most] = [c, r];
  }
  return best;
}

/**
 * `preferred` when it reads at 4.5:1 on every one of `backs`, else whichever of it and `fallbacks` has the best worst
 * contrast (hex colors; a color that is not hex is not judged).
 */
export function readableOn(preferred: string, fallbacks: string[], backs: string[]): string {
  const worst = (c: string) => {
    const fg = parseHex(c);
    if (!fg) return -1;
    let w = Infinity;
    for (const b of backs) {
      const bg = parseHex(b);
      if (bg) w = Math.min(w, contrastRatio(fg, bg));
    }
    return w;
  };
  let best = preferred, most = worst(preferred);
  if (most >= 4.5) return preferred;
  for (const c of fallbacks) {
    const w = worst(c);
    if (w > most) [best, most] = [c, w];
  }
  return best;
}

/** A CSS alpha token ("25%" or "0.25") as 0–1; `fallback` when unset or unreadable. */
function alphaOf(value: string, fallback: number): number {
  const v = value.trim();
  const n = parseFloat(v);
  if (!Number.isFinite(n)) return fallback;
  return v.endsWith("%") ? n / 100 : n;
}

/**
 * The grid's theme: colors from the CSS variables, fonts and padding from the grid font (whole pixels:
 * src/theme/fonts.ts gridMetrics; fractional canvas text draws blurrier on Windows).
 */
export function gridTheme(gf: GridFont = gridFontNow()): Partial<Theme> {
  const m = gf.metrics;
  // Text on the accent fill (a selected column's header): the theme's own label color. Several App Themes have a light
  // accent with a dark label, where white was 1.6–2.0:1 (Cortado, Fathom, Damson, Juniper).
  const accentFg = cssVar("--q-accent-fg") || "#ffffff";
  // The selected header's ink: the label color or the canvas color, whichever reads better on the accent fill
  // (accent-fg was 2.54:1 on Querithm Dark's and 2.72:1 on Inkwell's accent).
  const headerSelected = inkOn(cssVar("--q-accent"), [accentFg, cssVar("--q-bg")].filter(Boolean));
  return {
    accentColor: cssVar("--q-accent"),
    accentFg,
    accentLight: cssVar("--q-sel"),
    textDark: cssVar("--q-fg"),
    textMedium: cssVar("--q-muted"),
    textLight: cssVar("--q-faint"),
    textHeader: cssVar("--q-muted"),
    textHeaderSelected: headerSelected,
    // Also the base ink of a NULL chip on a tinted or selected cell (a NULL cell's own textDark is the NULL color).
    textBubble: cssVar("--q-fg"),
    bgIconHeader: cssVar("--q-muted"),
    fgIconHeader: cssVar("--q-panel"),
    bgCell: cssVar("--q-bg"),
    bgCellMedium: cssVar("--q-panel-2"),
    bgHeader: cssVar("--q-panel"),
    bgHeaderHasFocus: cssVar("--q-raised"),
    bgHeaderHovered: cssVar("--q-hover"),
    bgBubble: cssVar("--q-raised"),
    bgBubbleSelected: cssVar("--q-hover"),
    // Search hits: the find-in-viewer mark's tint (--q-warn at --q-mark-dim-alpha), so every App Theme sets it.
    bgSearchResult: tint(cssVar("--q-warn"), alphaOf(cssVar("--q-mark-dim-alpha"), 0.25)),
    borderColor: cssVar("--q-line"),
    horizontalBorderColor: tint(cssVar("--q-line"), 0.55),
    drilldownBorder: cssVar("--q-line"),
    linkColor: cssVar("--q-accent"),
    headerFontStyle: `600 ${m.header}px`,
    baseFontStyle: `${m.weight} ${m.font}px`,
    markerFontStyle: `${m.header}px`,
    fontFamily: gf.stack,
    editorFontSize: `${m.font}px`,
    cellHorizontalPadding: m.padding,
    cellVerticalPadding: 3,
    lineHeight: 1.4,
  };
}

// The header's menu slot draws nothing of Glide's (drawHeader paints the sort arrow there). The key and link signs and
// the NULL "?" are drawn with the title (drawHeaderTitle), so no column takes Glide's 24 px icon slot.
const headerIcons: SpriteMap = { qEmpty: () => `<svg xmlns="http://www.w3.org/2000/svg" width="1" height="1"></svg>` };

/** The fixed advance of the grid's monospace font, per canvas font string; measured again once the web font loads. */
const advance = new Map<string, number>();
/** The NULL chip's word, measured in its own font once per canvas font string (cleared with `advance`). */
const nullWord = new Map<string, number>();
/** Header names that are not all Latin, measured once per header font string and name at fit time (`nameWidth`). */
const headerNames = new Map<string, number>();
const clearMeasures = () => { advance.clear(); nullWord.clear(); headerNames.clear(); };
if (typeof document !== "undefined") document.fonts?.addEventListener?.("loadingdone", clearMeasures);
// A new grid font: the old strings' advances are never asked for again.
useGridFont.subscribe(clearMeasures);
/** Latin keeps the monospace advance; other text (CJK, emoji, ⏎) is measured. A code-unit scan, not a pattern: cells hold SQL. */
function latin(text: string): boolean {
  for (let i = 0; i < text.length; i++) {
    const c = text.charCodeAt(i);
    if (c < 0x20 || c > 0x24f) return false;
  }
  return true;
}

/**
 * `text` cut to `width` with a trailing "…", or `text` itself when it fits: Glide 6 clips overflowing text at the cell
 * edge with no mark and has no ellipsis option. Latin text is cut by the font's fixed advance, so the scroll path
 * measures nothing; other text is measured (a binary search, only for cells that may overflow).
 */
/** The font's fixed advance, measured once per font string. */
function advanceOf(ctx: Pick<CanvasRenderingContext2D, "measureText">, font: string): number {
  let w = advance.get(font);
  if (w === undefined) advance.set(font, (w = ctx.measureText("0").width || 7));
  return w;
}

/** Width of `text` in `font` (the font set on ctx): Latin by the fixed advance, other text measured. */
function textWidth(ctx: Pick<CanvasRenderingContext2D, "measureText">, text: string, font: string): number {
  return latin(text) ? text.length * advanceOf(ctx, font) : ctx.measureText(text).width;
}

export function fitText(ctx: Pick<CanvasRenderingContext2D, "font" | "measureText">, text: string, width: number, font = ctx.font): string {
  // `font` is the theme's font string, which Glide has set on ctx: reading ctx.font back costs more than the whole fit.
  const w = advanceOf(ctx, font);
  if (text.length * w * 2 <= width) return text; // fits even if every glyph were double width
  if (latin(text)) {
    if (text.length * w <= width) return text;
    const n = Math.floor(width / w) - 1;
    return n > 0 ? `${text.slice(0, n)}…` : width >= w ? "…" : "";
  }
  if (ctx.measureText(text).width <= width) return text;
  let lo = 0, hi = text.length;
  while (lo < hi) {
    const mid = (lo + hi + 1) >> 1;
    if (ctx.measureText(`${text.slice(0, mid)}…`).width <= width) lo = mid;
    else hi = mid - 1;
  }
  const unit = text.charCodeAt(lo - 1);
  if (unit >= 0xd800 && unit <= 0xdbff) lo--; // never split a surrogate pair
  return lo > 0 ? `${text.slice(0, lo)}…` : width >= w ? "…" : "";
}

/** `text` with `n` code units of its start and `m` of its end around "…", never splitting a surrogate pair. */
function middle(text: string, n: number, m: number): string {
  const hi = (i: number) => {
    const u = text.charCodeAt(i);
    return u >= 0xd800 && u <= 0xdbff;
  };
  if (n > 0 && hi(n - 1)) n--;
  let from = text.length - m;
  if (m > 0 && from > 0 && hi(from - 1)) from++;
  return `${text.slice(0, n)}…${text.slice(from)}`;
}

/**
 * `text` with its middle cut to "…" so it fits `width`, or `text` itself when it fits: a header keeps the end of its
 * name, which is what tells similar names apart (customer_ad…line1 / customer_ad…line2). Same rules as fitText: Latin
 * by the fixed advance, other text measured, a code-unit scan.
 */
export function fitMiddle(ctx: Pick<CanvasRenderingContext2D, "font" | "measureText">, text: string, width: number, font = ctx.font): string {
  const w = advanceOf(ctx, font);
  if (text.length * w * 2 <= width) return text;
  const split = (k: number) => middle(text, k - (k >> 1), k >> 1); // k characters kept, the end gets the smaller half
  if (latin(text)) {
    if (text.length * w <= width) return text;
    const k = Math.floor(width / w) - 1;
    return k > 0 ? split(k) : width >= w ? "…" : "";
  }
  if (ctx.measureText(text).width <= width) return text;
  let lo = 0, hi = text.length - 1;
  while (lo < hi) {
    const mid = (lo + hi + 1) >> 1;
    if (ctx.measureText(split(mid)).width <= width) lo = mid;
    else hi = mid - 1;
  }
  return lo > 0 ? split(lo) : width >= w ? "…" : "";
}

/** What a number cell too narrow for its value shows (the spreadsheet convention): never a cut number that reads smaller. */
export const NUMBER_OVERFLOW = "###";

/**
 * Text cells that overflow are drawn cut with "…" (Glide's public drawTextCell, the cell's own theme and alignment).
 * A right-aligned (number) cell is never cut: one that still does not fit shows "###" in the muted ink, and its tooltip
 * and the cell viewer hold the whole value.
 */
export const drawFitted: DrawCellCallback = (args, drawContent) => {
  const { cell, ctx, rect, theme } = args;
  if (cell?.kind !== GridCellKind.Text || cell.allowWrapping) return drawContent();
  // Glide passes its realized theme, whose baseFontFull is the font it set on ctx (the public Theme type omits it).
  const font = (theme as Theme & { baseFontFull?: string }).baseFontFull ?? `${theme.baseFontStyle} ${theme.fontFamily}`;
  // A real NULL: the cell holds no value and shows "NULL". The text 'NULL' holds "NULL"; '' shows nothing.
  if (cell.data === "" && cell.displayData === "NULL") return drawNullChip(args, font);
  const fitted = fitText(ctx, cell.displayData, rect.width - 2 * theme.cellHorizontalPadding, font);
  if (fitted === cell.displayData) drawContent();
  // Glide passes its full draw args (cellFillColor, spriteManager…); DrawCellCallback's type lists fewer. drawTextCell reads ctx, rect, theme.
  // "###" is for a value that does not fit; a cell without one ("(default)", "…" while unknown) is cut like text.
  else if (cell.contentAlign !== "right" || cell.data === "") drawTextCell(args as Parameters<typeof drawTextCell>[0], fitted, cell.contentAlign);
  else {
    const full = args as Parameters<typeof drawTextCell>[0];
    // Muted on a plain cell; the cell's own text color on a tinted or selected one (muted on --q-sel is 4.46:1 in
    // Querithm Dark), as the NULL chip does.
    const fill = (args as { cellFillColor?: string }).cellFillColor;
    const tinted = cell.themeOverride?.bgCell !== undefined || (fill !== undefined && fill !== theme.bgCell);
    // Glide sets the text colour once and draws every following cell of that colour with it (prepTextCell): a colour of our
    // own must not stay on ctx, or the next cell is drawn muted too.
    ctx.save();
    drawTextCell({ ...full, theme: { ...full.theme, textDark: tinted || args.highlighted ? theme.textDark : theme.textMedium } }, NUMBER_OVERFLOW, "right");
    ctx.restore();
  }
};

/** Room for the NULL chip's word on each side, from the outline's outer pixel edge to the word (px, before rounding). */
export const NULL_CHIP_PAD = 6;

/**
 * NULL as an outlined chip (1 px, 3 px radius, outline = text color, no fill) at the cell's font and alignment: the NULL
 * color on a plain cell, the base text color on a tinted (staged, new, deleted, error, compare, search hit) or selected
 * one (--q-null is under 4.5:1 on a search hit in Querithm Light, Cortado and Damson). A cell
 * too narrow for the chip shows an italic NULL in the same ink.
 *
 * The chip is sized from the word itself, measured in `font` once per font string, not from four cached "0" advances:
 * when those did not match the word as drawn, the last L sat on the outline. The word sits centred on a whole pixel,
 * its two gaps within 1 px of each other.
 */
function drawNullChip(args: Parameters<DrawCellCallback>[0], font: string) {
  const { ctx, rect, theme, highlighted } = args;
  const cell = args.cell as GridCell & { kind: GridCellKind.Text };
  // Tinted by the cell (staged, new, deleted, error, compare) or by Glide (a search hit): Glide passes the fill it drew.
  const fill = (args as { cellFillColor?: string }).cellFillColor;
  const tinted = cell.themeOverride?.bgCell !== undefined || (fill !== undefined && fill !== theme.bgCell);
  const ink = tinted || highlighted ? theme.textBubble : theme.textDark;
  const pad = theme.cellHorizontalPadding;
  const right = cell.contentAlign === "right";
  let textW = nullWord.get(font);
  if (textW === undefined) {
    // Once per font string, in that font whatever an earlier draw left on ctx; the scroll path then measures nothing.
    ctx.save();
    ctx.font = font;
    textW = ctx.measureText("NULL").width || textWidth(ctx, "NULL", font);
    ctx.restore();
    nullWord.set(font, textW);
  }
  // A whole-pixel width, so the outline's +0.5 offset puts it on the pixel grid (crisp at devicePixelRatio 1 and 2).
  const chipW = Math.ceil(textW) + 2 * NULL_CHIP_PAD;
  const y = rect.y + rect.height / 2 + getMiddleCenterBias(ctx, font);
  ctx.save();
  ctx.fillStyle = ink;
  ctx.textAlign = "left";
  if (chipW > rect.width - 2 * pad) {
    // Italic only in a font with a real italic face: never a synthetic slant.
    ctx.font = gridFontNow().italic ? `italic ${font}` : font;
    ctx.fillText("NULL", right ? rect.x + rect.width - pad - textW : rect.x + pad, y);
  } else {
    const chipH = Math.max(4, rect.height - 8);
    const x = Math.round(right ? rect.x + rect.width - pad - chipW : rect.x + pad);
    const top = Math.round(rect.y + (rect.height - chipH) / 2);
    ctx.strokeStyle = ink;
    ctx.lineWidth = 1;
    ctx.beginPath();
    roundedRect(ctx, x + 0.5, top + 0.5, chipW - 1, Math.round(chipH) - 1, 3);
    ctx.stroke();
    // A whole-pixel x: fractional canvas text draws blurrier on Windows.
    ctx.fillText("NULL", Math.round(x + (chipW - textW) / 2), y);
  }
  ctx.restore();
}

// ---- Fit-to-data widths: the grid font's character width, measured once when the font is applied (src/app/fontEffects.ts,
// measureAdvances; 0.6 em until then), so no measureText runs while sizing or scrolling. The grid takes monospace fonts
// only (fitText cuts by one fixed advance).
const cellAdvance = (m: GridMetrics) => m.advance;
const headerAdvance = (m: GridMetrics) => m.headerAdvance;
/** Rows sampled for a text column's starting width (number columns read every row). */
const WIDTH_SAMPLE = 200;
/** Text values wider than this many characters are cut with "…" (the user can widen the column). */
const TEXT_CHARS = 34;
const MIN_WIDTH = 48;
/** Compact density's narrowest fitted column: room for one or two characters and the sort arrow over them. */
const MIN_WIDTH_COMPACT = 28;
const minWidth = (gm: GridMetrics) => (gm.compact ? MIN_WIDTH_COMPACT : MIN_WIDTH);
/**
 * A header shows its whole name up to this many advances, 64 Latin characters or 32 wide (CJK, fullwidth) ones (the
 * column is made that wide even over a short value); only a longer name loses its middle to "…" ("customer_…line1"),
 * and the tooltip holds it whole.
 */
const LABEL_MAX = 64;
/** Text values never make a column wider than this; the header's name may (LABEL_MAX). */
const MAX_WIDTH = 240;
/** Glide's own resize cap (its `maxColumnWidth` default): the grid passes it, or the widest fitted width when wider. */
const MAX_DRAG_WIDTH = 500;

/** A header sign before the name: a key (primary key) or a link (foreign key), the Object Explorer's own two icons. */
type KeySign = "key" | "link";
const NO_SIGNS: readonly KeySign[] = [], PK_SIGNS: readonly KeySign[] = ["key"], FK_SIGNS: readonly KeySign[] = ["link"], PF_SIGNS: readonly KeySign[] = ["key", "link"];
/** The header's signs before the name: a key, a link, or both (key first) for a column that is both (shared arrays). */
const keySigns = (c: Pick<ColumnModel, "pk" | "fk">): readonly KeySign[] => (c.pk ? (c.fk ? PF_SIGNS : PK_SIGNS) : c.fk ? FK_SIGNS : NO_SIGNS);
/** Space between the last sign and the name (whole pixels): the icons' own margins give the rest. */
const signGap = (m: GridMetrics) => Math.max(2, Math.round(m.mark / 7));
/** Room the header's marks take (whole pixels): the signs before the name and "?" after it when the column is nullable. */
function markWidth(c: ColumnModel, m: GridMetrics): { lead: number; nullable: number } {
  const n = keySigns(c).length;
  return { lead: n ? n * m.mark + signGap(m) : 0, nullable: c.nullable === true ? Math.round(m.header * 0.73) : 0 };
}

/**
 * Strokes one header sign in a `size` px square whose left edge is `x`, centred on `cy`: the paths of the app's `key`
 * and `fk` icons (src/app/icons.tsx, 24-unit box), drawn with canvas primitives (a header is canvas, not DOM). The
 * stroke has the Explorer `Icon`'s weight, 1.75 of its 24 units (about 1.02 px at the default 14 px sign), with round
 * caps and joins like the icons, so the header's signs are the Explorer's signs in shape and weight.
 */
/** The Explorer `Icon`'s stroke width in its 24-unit box (src/app/icons.tsx). */
const ICON_STROKE = 1.75;
function drawKeySign(ctx: CanvasRenderingContext2D, sign: KeySign, x: number, cy: number, size: number, color: string) {
  const u = size / 24;
  const top = cy - size / 2;
  const px = (v: number) => x + v * u;
  const py = (v: number) => top + v * u;
  ctx.save();
  ctx.strokeStyle = color;
  ctx.lineWidth = (size * ICON_STROKE) / 24;
  ctx.lineCap = "round";
  ctx.lineJoin = "round";
  ctx.beginPath();
  if (sign === "key") {
    // M4 12a3.5 3.5 0 1 0 7 0 3.5 3.5 0 1 0-7 0z M11 12h10 M18 12v3 M21 12v2
    ctx.moveTo(px(11), py(12));
    ctx.arc(px(7.5), py(12), 3.5 * u, 0, 2 * Math.PI);
    ctx.moveTo(px(11), py(12));
    ctx.lineTo(px(21), py(12));
    ctx.moveTo(px(18), py(12));
    ctx.lineTo(px(18), py(15));
    ctx.moveTo(px(21), py(12));
    ctx.lineTo(px(21), py(14));
  } else {
    // M9.5 14.5l5-5 M8 11l-2 2a3.5 3.5 0 0 0 5 5l2-2 M16 13l2-2a3.5 3.5 0 0 0-5-5l-2 2. Each arc joins points 5√2 apart,
    // so SVG draws it as a half circle of radius 2.5√2 (its 3.5 is too small and is scaled up): the outer half, angles
    // decreasing (sweep 0).
    const r = 2.5 * Math.SQRT2 * u;
    ctx.moveTo(px(9.5), py(14.5));
    ctx.lineTo(px(14.5), py(9.5));
    ctx.moveTo(px(8), py(11));
    ctx.lineTo(px(6), py(13));
    ctx.arc(px(8.5), py(15.5), r, 1.25 * Math.PI, 0.25 * Math.PI, true);
    ctx.lineTo(px(13), py(16));
    ctx.moveTo(px(16), py(13));
    ctx.lineTo(px(18), py(11));
    ctx.arc(px(15.5), py(8.5), r, 0.25 * Math.PI, 1.25 * Math.PI, true);
    ctx.lineTo(px(11), py(8));
  }
  ctx.stroke();
  ctx.restore();
}

/**
 * A column's starting width from its widest sampled value (`valueChars`). Text is sized to at most 34 characters (and
 * 240 px); a number gets 2 characters of headroom and is never cut. The header always fits its whole name and marks
 * (up to 64 characters, `labelWidth`), so a long name over short values is read in full, not cut to "intLea…ypeId".
 */
export function fitWidth(c: ColumnModel, valueChars: number, numeric: boolean, gm: GridMetrics = gridFontNow().metrics, nulls = false): number {
  const v = numeric ? valueChars + 2 : Math.min(valueChars, TEXT_CHARS);
  // A column holding NULL fits its chip (the word and NULL_CHIP_PAD each side), not the italic fallback. The advance is
  // kept to 1/100 px, so the word drawn (measured) may be up to 4 × 0.005 px wider than 4 advances: rounded up past it.
  // A font whose "NULL" is wider than four "0"s (isMonospace compares only "iiiii" and "WWWWW") uses the word as
  // measured with the grid metrics (measureAdvances, `nullWord`).
  const chip = nulls ? Math.ceil(Math.max(4 * cellAdvance(gm) + 0.02, gm.nullWord ?? 0)) + 2 * NULL_CHIP_PAD + 2 * gm.padding : 0;
  const value = Math.min(Math.max(v * cellAdvance(gm) + 2 * gm.padding, chip, minWidth(gm)), numeric ? Infinity : MAX_WIDTH);
  return Math.max(Math.round(value), labelWidth(c, gm));
}

/** Glide's header menu slot (its `menuButtonSize`): the sort arrow and the hover hint are drawn there, and the title stops before it. */
const MENU_SLOT = 30;

/**
 * Room for the header's whole name (at most LABEL_MAX characters) with its key / link signs and "?", the left padding
 * and the menu slot on the right, in whole pixels. The slot is always kept (not only once sorted): the title stops
 * before it on a sorted or hovered column, and a width that changed on sort would move the slot out from under the
 * pointer, so the next click on the arrow would select the column instead. Rounded up, plus 1 px: the advance is kept
 * to 1/100 px, and fitMiddle keeps a name whole only when every unrounded advance fits (14 × 6.6 = 92.4 px rounded to
 * 92 cut "intLeaveTypeId" to "intLea…ypeId").
 * Compact density keeps no slot: the name, its marks and the (smaller) padding on both sides; the arrow is drawn over
 * the end of the name instead (compactArrow).
 */
function labelWidth(c: ColumnModel, gm: GridMetrics): number {
  const m = markWidth(c, gm);
  return Math.ceil(nameWidth(c.name, gm)) + 1 + m.lead + m.nullable + gm.padding + (gm.compact ? gm.padding : MENU_SLOT);
}

/** A 2D context for `nameWidth` (none in jsdom or a locked-down webview: the counted advances stay). */
let nameCtx: ReturnType<typeof measuringContext> | undefined;

/**
 * The header name's width in the header font: its advances (at most LABEL_MAX), or, for a name that is not all Latin
 * (emoji, CJK, a fallback or bold face that draws wider than two advances), the wider of that and the name as measured,
 * once per header font string and name at fit time (never while drawing or scrolling). Compact keeps only 1 px past
 * this width, so a name drawn wider than its counted advances was always cut with "…".
 */
function nameWidth(name: string, gm: GridMetrics): number {
  const n = advances(name);
  const counted = Math.min(n, LABEL_MAX) * headerAdvance(gm);
  if (n > LABEL_MAX || latin(name)) return counted;
  const font = `600 ${gm.header}px ${gridFontNow().stack}`;
  const key = `${font}\n${name}`;
  let w = headerNames.get(key);
  if (w === undefined) {
    if (nameCtx === undefined) nameCtx = measuringContext();
    w = 0;
    if (nameCtx) {
      nameCtx.font = font;
      const measured = nameCtx.measureText(name).width;
      if (Number.isFinite(measured)) w = measured;
    }
    headerNames.set(key, w);
  }
  return Math.max(counted, w);
}

/** Half the width of the sort arrow (drawHeader): the sorted triangle is 9 px wide, the hover hint 7 px. */
const ARROW_HALF = 4.5;
/** Room around the arrow's box that still sorts in Compact (a click slightly off the glyph). */
const ARROW_HIT_SLACK = 1;
/** Glide's resize edge at a header's right (its `edgeDetectionBuffer`): a press there resizes, never clicks. */
const RESIZE_EDGE = 5;

/**
 * Compact density: the sort arrow's centre, at the right edge of the header less the padding and clear of the resize
 * edge (over the end of the name, left to right names too); where the name is clipped so the arrow reads on it; and
 * `hit` to `hitEnd`, where a click sorts: the arrow's own box and 1 px around it. Compact columns have no Glide menu
 * (whose fixed 30 px box would cover most of a narrow header, so a click there could never select the column):
 * onHeaderClicked sorts on a click in that span, and the rest of the header selects (in a 28 px column at 12 px, 7 px
 * left of the arrow, between Glide's resize edges).
 */
export function compactArrow(rect: { x: number; width: number }, gm: GridMetrics): { cx: number; clip: number; hit: number; hitEnd: number } {
  const cx = rect.x + rect.width - Math.max(gm.padding, RESIZE_EDGE + 1) - ARROW_HALF;
  const clip = cx - ARROW_HALF - 2;
  return { cx, clip, hit: cx - ARROW_HALF - ARROW_HIT_SLACK, hitEnd: cx + ARROW_HALF + ARROW_HIT_SLACK };
}

/**
 * Width before any row has arrived: a typical value of the type, and never less than the header's whole name (and its
 * marks), so the column does not narrow its title when the rows come.
 */
function fallbackWidth(c: ColumnModel, gm: GridMetrics): number {
  const t = c.typeName.toLowerCase();
  const d = t === "date" ? 84
    : t.includes("offset") || t.includes("tz") ? 200
    : t.includes("date") || t.includes("timestamp") ? 160
    : t.includes("time") ? 90
    : t.includes("unique") || t === "uuid" ? 260
    : t.includes("char") || t.includes("text") || t === "xml" ? 110
    : 56;
  // The typical widths are for 12 px text.
  const typical = Math.round(((d + 8) * gm.font) / 12);
  return Math.max(typical, labelWidth(c, gm));
}

/**
 * The BMP code points with Unicode's Emoji_Presentation property (emoji-data.txt, Unicode 15.1) outside U+2600–27BF,
 * which `advances` counts as two whole: pairs of first and last code point, in order. They draw as two-advance emoji
 * in every grid font's fallback (U+2B50 ⭐, U+231A ⌚, U+23E9–23EC, U+23F0 ⏰, U+23F3 ⏳, U+25FD/25FE, U+2B1B/2B1C, U+2B55).
 */
const EMOJI_BMP: readonly number[] = [0x231a, 0x231b, 0x23e9, 0x23ec, 0x23f0, 0x23f0, 0x23f3, 0x23f3, 0x25fd, 0x25fe, 0x2b1b, 0x2b1c, 0x2b50, 0x2b50, 0x2b55, 0x2b55];
function emojiBmp(c: number): boolean {
  if (c < 0x231a || c > 0x2b55) return false;
  for (let i = 0; i < EMOJI_BMP.length; i += 2) if (c >= EMOJI_BMP[i] && c <= EMOJI_BMP[i + 1]) return true;
  return false;
}

/**
 * Advances of `text` in the grid's monospace font: East Asian wide / fullwidth characters and emoji take two, the rest
 * one. A code-unit scan, not a pattern (cells hold SQL); an astral pair (emoji, rare CJK) counts two in all. Variation
 * selectors draw nothing, except that VS16 (U+FE0F) turns the symbol before it (©, ⬆, ↔…) into its two-advance emoji.
 */
export function advances(text: string): number {
  let n = 0;
  /** The advances and code unit of the character before (VS16 widens it). */
  let last = 0, lastCode = 0;
  for (let i = 0; i < text.length; i++) {
    const c = text.charCodeAt(i);
    let w = 1;
    if (c < 0x1100) w = 1;
    else if (c >= 0xdc00 && c <= 0xdfff) continue; // the low half of a pair: counted with its high half
    else if (c >= 0xfe00 && c <= 0xfe0f) {
      // A symbol (not a letter or digit: those take a keycap or nothing) asked for in its emoji form.
      if (c === 0xfe0f && last === 1 && lastCode >= 0xa9) {
        n++;
        last = 2;
      }
      continue;
    } else if (
      (c >= 0xd800 && c <= 0xdbff) || c <= 0x115f || (c >= 0x2600 && c <= 0x27bf) || (c >= 0x2e80 && c <= 0xa4cf && c !== 0x303f)
      || (c >= 0xac00 && c <= 0xd7a3) || (c >= 0xf900 && c <= 0xfaff) || (c >= 0xfe30 && c <= 0xfe4f) || (c >= 0xff00 && c <= 0xff60) || (c >= 0xffe0 && c <= 0xffe6)
      || emojiBmp(c)
    ) w = 2;
    n += w;
    last = w;
    lastCode = c;
  }
  return n;
}

/** Widest value of column `col` over physical rows [from, to), in advances (NULL = 4), and whether a NULL was among them. */
function sampleColumn(rs: ArrowResultSet, col: number, from: number, to: number): { chars: number; nulls: boolean } {
  let chars = 0, nulls = false;
  for (let r = from; r < to; r++) {
    const t = rs.shownPhysical(r, col);
    if (t == null) nulls = true;
    chars = Math.max(chars, t == null ? 4 : advances(t));
  }
  return { chars, nulls };
}

/**
 * Brings `memory.auto` up to date with the batches that have arrived (at batch time, never while scrolling): the first
 * rows fix every text column's starting width once; every row of every batch is read for number columns (and for the
 * integer / real cells of a dynamically typed column), which only ever grow, so no number is cut. Returns the stamp the
 * column list is rebuilt on.
 */
function updateAutoWidths(rs: ArrowResultSet, memory: GridViewMemory, gf: GridFont = gridFontNow()): number {
  let a = memory.auto;
  const fresh = !a;
  if (a && a.font !== gf.key) {
    // Another font or size: every fitted width again from the stored character counts (user widths still win).
    a.font = gf.key;
    a.m = gf.metrics;
    for (const [i, c] of rs.columns.entries()) {
      const id = String(i);
      if (a.chars[id] !== undefined) a.px[id] = fitWidth(c, a.chars[id], a.num[id], a.m, a.nulls[id]);
    }
    a.stamp++;
  }
  if (!a) {
    if (rs.rowCount === 0) return 0;
    a = memory.auto = { px: {}, chars: {}, num: {}, nulls: {}, classes: {}, scans: {}, batches: 0, stamp: 1, font: gf.key, m: gf.metrics };
    const n = Math.min(rs.rowCount, WIDTH_SAMPLE);
    rs.columns.forEach((c, i) => {
      const id = String(i);
      a!.num[id] = c.kind === "number";
      // A number column is read in full below (a float column in slices, starting from its first rows' width); text
      // (and a dynamic column's text cells) from the first rows.
      if (c.kind === "number" && !rs.slowNumberScan(i)) a!.chars[id] = 0;
      else ({ chars: a!.chars[id], nulls: a!.nulls[id] } = sampleColumn(rs, i, 0, n));
    });
  }
  if (rs.batches.length > a.batches) {
    const grown = new Set<number>();
    for (let b = a.batches; b < rs.batches.length; b++) {
      rs.columns.forEach((c, i) => {
        const id = String(i);
        const dynamic = c.classField != null;
        if (!dynamic && !a!.num[id]) {
          // A text column keeps its sampled width, but its first NULL anywhere (past the first rows too, in this or a
          // later batch) makes room for the chip once: the batch's Arrow null count, no row is read.
          if (!a!.nulls[id] && rs.nullCount(i, b) > 0) {
            a!.nulls[id] = true;
            grown.add(i);
          }
          return;
        }
        // A float column builds a string per row: read in slices after this batch (`runNumberScans`), one scan per
        // column that follows the batches as they come. "###" covers a wider value until it grows the column.
        if (!dynamic && rs.slowNumberScan(i)) {
          a!.scans[id] ??= { b, row: 0, chars: 0 };
          return;
        }
        const w = rs.numberWidth(i, b);
        if (dynamic) {
          // Numbers once every non-NULL cell so far is an integer or a real (a column that starts with NULLs included).
          const k = (a!.classes[id] ??= { numbers: 0, others: 0 });
          k.numbers += w.numbers;
          k.others += w.others;
          const num = k.numbers > 0 && k.others === 0;
          if (num !== a!.num[id]) grown.add(i);
          a!.num[id] = num;
        }
        // A first NULL in any batch (a dynamic column's all-NULL or text batch too) makes room for its chip.
        if (w.nulls && !a!.nulls[id]) {
          a!.nulls[id] = true;
          grown.add(i);
        }
        if (dynamic && !(w.numbers > 0 && w.others === 0)) return; // a batch with text in it keeps the text cap
        const chars = Math.max(w.chars, w.nulls ? 4 : 0);
        if (chars <= a!.chars[id]) return;
        a!.chars[id] = chars;
        grown.add(i);
      });
    }
    a.batches = rs.batches.length;
    for (const [i, c] of rs.columns.entries()) {
      const id = String(i);
      if (!fresh && !grown.has(i)) continue;
      // Only ever wider: a later batch or a staged value never narrows a column.
      a.px[id] = Math.max(a.px[id] ?? 0, fitWidth(c, a.chars[id], a.num[id], a.m, a.nulls[id]));
    }
    if (!fresh && grown.size) a.stamp++;
  }
  return a.stamp;
}

/** Rows one read of a float column covers, rows one slice reads at most, and the time a slice stops at. */
export const SCAN_CHUNK = 1024;
export const SLICE_ROWS = 16_384;
export const SLICE_MS = 4;

/**
 * One time-bounded slice of the float columns' scans (`AutoWidths.scans`): reads up to SLICE_ROWS rows in chunks of
 * SCAN_CHUNK, stopping once SLICE_MS has passed. A column whose scan reaches the last batch grows once (only wider,
 * never over a user's width, which wins in the column list). Returns whether a width changed; `memory.auto.scans`
 * empty means nothing is left.
 */
export function runNumberScans(rs: ArrowResultSet, memory: GridViewMemory, now: () => number = () => performance.now()): boolean {
  const a = memory.auto;
  if (!a) return false;
  const start = now();
  let rows = 0, grew = false;
  scan: for (const id of Object.keys(a.scans)) {
    const job = a.scans[id];
    const i = Number(id);
    while (job.b < rs.batches.length) {
      if (rows >= SLICE_ROWS || now() - start >= SLICE_MS) break scan;
      const len = rs.batches[job.b].numRows;
      const to = Math.min(len, job.row + SCAN_CHUNK);
      const w = rs.numberWidth(i, job.b, job.row, to);
      job.chars = Math.max(job.chars, w.chars, w.nulls ? 4 : 0);
      if (w.nulls) job.nulls = true;
      rows += to - job.row;
      job.row = to;
      if (to >= len) {
        job.b++;
        job.row = 0;
      }
    }
    delete a.scans[id];
    const firstNull = !!job.nulls && !a.nulls[id];
    if (firstNull) a.nulls[id] = true;
    if (job.chars <= a.chars[id] && !firstNull) continue;
    a.chars[id] = Math.max(a.chars[id], job.chars);
    a.px[id] = Math.max(a.px[id] ?? 0, fitWidth(rs.columns[i], a.chars[id], true, a.m, a.nulls[id]));
    grew = true;
  }
  if (grew) a.stamp++;
  return grew;
}

/**
 * A staged or new value wider than its number column (an edit, a paste): the column grows once to hold it, by the same
 * rule as a batch. A NULL staged in any column (a number or a text one), or shown on a new row whose column got no
 * value and has no default ("+ Row", a paste that fills only some columns), makes room for the chip once. Growth only:
 * an undo never narrows a column. Runs when the staged values change, never while scrolling, and reads what the staging
 * kept of them (`shown`), not the cells; returns whether a width changed.
 */
function growForStaged(rs: ArrowResultSet, memory: GridViewMemory, staging: GridStaging): boolean {
  const a = memory.auto;
  if (!a) return false;
  let grew = false;
  rs.columns.forEach((c, i) => {
    const id = String(i);
    const firstNull = !a.nulls[id] && staging.shown.nulls.has(c.ordinal);
    // Only a number column grows for a wider value; a text column keeps its sampled width (the user can widen it).
    const chars = a.num[id] ? staging.shown.chars.get(c.ordinal) ?? 0 : 0;
    if (chars <= a.chars[id] && !firstNull) return;
    if (firstNull) a.nulls[id] = true;
    a.chars[id] = Math.max(a.chars[id], chars);
    a.px[id] = Math.max(a.px[id] ?? 0, fitWidth(c, a.chars[id], a.num[id], a.m, a.nulls[id]));
    grew = true;
  });
  if (grew) a.stamp++;
  return grew;
}

/** Theme fields the header title reads, and the mark colors. */
type HeaderTheme = Pick<Theme, "cellHorizontalPadding" | "textHeader" | "textHeaderSelected" | "fontFamily" | "headerFontStyle"> & { headerFontFull?: string };

/**
 * The header's title, drawn over Glide's header background: the key sign (primary key, --q-warn) and / or the link sign
 * (foreign key, --q-accent) before the name (drawKeySign), the name with its middle cut to "…" in the room left, then "?"
 * in the NULL color when the column is nullable (nothing when nullability is unknown). On a selected header every mark
 * takes the selected ink. A number column's title is
 * right-aligned over its values. `end` is where the title must stop (the sort arrow's slot when it shows): the name is
 * cut before it and the signs clipped at it. `clip`
 * (compact density) hides what lies past it without moving or cutting a whole name, so the arrow drawn there sits over
 * the end of the name and the name does not jump when the pointer comes and goes; a name already cut is cut before it.
 */
export function drawHeaderTitle(
  ctx: CanvasRenderingContext2D, c: ColumnModel, theme: HeaderTheme, rect: { x: number; y: number; width: number; height: number },
  opts: { selected: boolean; numeric: boolean; start?: number; end?: number; clip?: number; colors: { pk: string; fk: string; nul: string }; metrics?: GridMetrics },
) {
  const gm = opts.metrics ?? gridFontNow().metrics;
  const font = theme.headerFontFull ?? `${theme.headerFontStyle} ${theme.fontFamily}`;
  const ink = opts.selected ? theme.textHeaderSelected : theme.textHeader;
  const signs = keySigns(c);
  const m = markWidth(c, gm);
  const pad = theme.cellHorizontalPadding;
  // A whole pixel: the signs and the name move together during a smooth horizontal scroll (a fractional rect.x), so
  // the gap between them never steps by a pixel, and the name draws crisp (fractional canvas text is blurrier on Windows).
  const left = Math.round(opts.start ?? rect.x + pad);
  let right = opts.end ?? rect.x + rect.width - pad;
  let name = fitMiddle(ctx, c.name, Math.max(0, right - left - m.lead - m.nullable), font);
  let clip = opts.clip;
  if (clip !== undefined && name !== c.name) {
    // Already cut to "customer_ad…line1": its end tells similar names apart, so it is cut again before the arrow
    // instead of hidden under it.
    right = clip;
    clip = undefined;
    name = fitMiddle(ctx, c.name, Math.max(0, right - left - m.lead - m.nullable), font);
  }
  const nameW = textWidth(ctx, name, font);
  const block = m.lead + nameW + m.nullable;
  // Right-aligned: rounded down, so the block never ends past `right` (the arrow's slot).
  const x = opts.numeric && right - block > left ? Math.floor(right - block) : left;
  const y = rect.y + rect.height / 2 + getMiddleCenterBias(ctx, font);
  ctx.save();
  // The signs are never cut or moved, so on a column dragged narrower than them they are clipped where the arrow starts
  // (`end` in Comfortable, `opts.clip` in Compact even when the name was cut before it) instead of drawn under it.
  const stop = opts.clip ?? opts.end;
  if (stop !== undefined) {
    ctx.beginPath();
    ctx.rect(rect.x, rect.y, Math.max(0, stop - rect.x), rect.height);
    ctx.clip();
  }
  ctx.textAlign = "left";
  // The signs start on the title's whole-pixel x and centre on a whole-pixel middle line.
  const cy = Math.round(rect.y + rect.height / 2);
  for (let i = 0; i < signs.length; i++) {
    const s = signs[i];
    drawKeySign(ctx, s, x + i * gm.mark, cy, gm.mark, opts.selected ? ink : s === "key" ? opts.colors.pk : opts.colors.fk);
  }
  ctx.font = font;
  ctx.fillStyle = ink;
  if (name) ctx.fillText(name, x + m.lead, y);
  if (m.nullable) {
    ctx.font = `400 ${gm.header}px ${theme.fontFamily}`;
    ctx.fillStyle = opts.selected ? ink : opts.colors.nul;
    ctx.fillText("?", x + m.lead + nameW, y);
  }
  ctx.restore();
}

function describe(c: ColumnModel, staging?: GridStaging): string {
  const parts = [c.name, c.typeName];
  if (c.pk) parts.push("Primary key");
  if (c.fk) parts.push(`Foreign key → ${c.fk}`);
  parts.push(c.nullable === true ? "NULL allowed" : c.nullable === false ? "NOT NULL" : "Nullability unknown");
  if (c.source) parts.push(`From ${c.source}`);
  const ec = staging?.column(c.ordinal);
  if (staging) parts.push(ec && !ec.locked ? "Editable" : `Read-only: ${ec?.lockReason ?? "not a table column"}`);
  return parts.join(" · ");
}

/** An integer or real cell of a dynamically typed column (SQLite): right-aligned and copied unquoted, like a number column's. */
const isNumberClass = (cls: StorageClass | null) => cls === StorageClass.Integer || cls === StorageClass.Real;

/** The characters of binary and of staged values that one copy takes (32 MB of bytes as hex): the clipboard gets them as text and as HTML. */
const MAX_COPY_CHARS = 64 * 1024 * 1024;

/** A cell that Copy takes whole while the grid draws its start: Glide reads `copyData` only to copy, so the text is built then. */
function copiedWhole(cell: GridCell, whole: () => string | null): GridCell {
  let text: string | undefined;
  return Object.defineProperty(cell, "copyData", { configurable: true, enumerable: true, get: () => (text ??= whole() ?? "NULL") });
}

/** The characters that the grid draws of a binary value: "0x" and 64 bytes. */
const SHOWN_HEX = 2 + 2 * 64;

/** Values edited in the cell viewer instead of the inline editor; a binary value there from 65 bytes on, which the grid draws in part. */
function needsViewer(c: ColumnModel, text: string | null) {
  if (c.kind === "binary" && text != null && text.length > SHOWN_HEX) return true;
  return c.typeName === "xml" || /json/.test(c.typeName) || (text != null && (text.includes("\n") || text.length > 2000));
}

export type CopyFormat = "plain" | "headers" | "in" | "markdown";

export interface ResultGridHandle {
  copySelection(format?: CopyFormat | boolean): string | null;
  /** What a copy of the selection does not hold whole, as a sentence; undefined when it holds everything. */
  copyNote?(): string | undefined;
  /** Grid rows (with their row refs) covered by the selection. */
  selectedRefs(): RowRef[];
  /** Scrolls to a row and selects it (a duplicated or added row). */
  revealRow?(ref: RowRef): void;
  /** Go to column: scrolls column `col` into view on the cursor's row (else the first visible row), puts the cursor
   *  there (whole-column selections stay; whole rows stay only when the row does not change) and focuses the grid. */
  goToColumn?(col: number): void;
  /** Focuses the grid (where focus goes when the control that had it is gone). */
  focus?(): void;
  /** Edit mode begins and its bar will take `cover` px from the top of the rows: focuses the grid and, without a cursor,
   *  puts one on the first row that stays in sight. False: the cursor's cell is among the covered rows. */
  startEdit?(cover: number): boolean;
  /** Edit mode: sets the selected cells to NULL, as Ctrl+0 does (the edit bar's ⋯ menu). */
  setNull?(): void;
}

/** A cell's background in a read-only grid (data compare): changed / only in the source / only in the target / dimmed. */
export type CellTone = "changed" | "added" | "removed" | "muted" | null;

export function ResultGrid({
  rs, executionId, viewKey = "primary", handleRef, staging, written, onStaged, onApply, tone, annotate, onStatsChange, onViewCell, engine = DEFAULT_ENGINE, visibleColumns,
}: {
  /** Text drawn after a cell's value (a data compare marks a SQLite text that reads like a number); never copied. */
  annotate?: (row: number, col: number) => string | null;
  engine?: Engine;
  viewKey?: string;
  rs: ArrowResultSet; executionId: string; handleRef?: MutableRefObject<ResultGridHandle | null>; staging?: GridStaging;
  /** Read-only grids: the staging whose applied changes they show. Leaving edit mode does not bring the old values back. */
  written?: GridStaging;
  /** Read-only grids only: a background per cell (view row, column index). */
  tone?: (row: number, col: number) => CellTone;
  /** Called after edits to existing rows (the panel reads their version tokens). */
  onStaged?: () => void;
  onApply?: () => void;
  onStatsChange?: (stats: SelectionStats | null) => void;
  /** Read-only grids: activating a cell (double-click, Enter) shows it in the cell viewer panel instead of the dialog. */
  onViewCell?: (viewRow: number, col: number) => void;
  /** The footer readout's store: the first and last fully visible columns, written on scroll without a React render. */
  visibleColumns?: VisibleColumnsStore;
}) {
  const version = useSyncExternalStore(rs.subscribe, rs.getVersion);
  /** Where values are read; `staging` alone lets them be edited. */
  const values = staging ?? written;
  const stagingVersion = useSyncExternalStore(values?.subscribe ?? noSubscribe, values?.getVersion ?? zero);
  const memory = useMemo(() => gridView(rs, viewKey), [rs, viewKey]);
  const [widths, setWidths] = useState(memory.widths);
  /**
   * The mouse is down, or was until a drag of a column's edge ended. Not Glide's onColumnResizeStart: a drag of the last
   * column that begins just outside it has none.
   */
  const resizing = useRef(false);
  const [selection, setSelection] = useState(memory.selection);
  // The grid font (only mounted grids subscribe): a new value arrives once its font has loaded (src/app/fontEffects.ts).
  const gf = useGridFont();
  // Where the grid was, on the row it showed when the row height was another one (a font change while it was hidden).
  const [initialScroll] = useState(() => {
    keepTopRow(memory, gf.metrics.row);
    return { x: memory.x, y: memory.y };
  });
  /** The handle this grid last gave the panel (see the effect below the handle). */
  const ownHandle = useRef<ResultGridHandle | null>(null);
  useEffect(() => { memory.widths = widths; memory.selection = selection; }, [memory, widths, selection]);
  const ref = useRef<DataEditorRef>(null);
  // A new row height (grid font size or row density): the same row stays at the top. Next frame, once Glide has laid
  // out the new heights; `memory` holds the new position meanwhile, so a grid hidden before then still starts there.
  useLayoutEffect(() => {
    const top = keepTopRow(memory, gf.metrics.row);
    if (top === null) return;
    const frame = requestAnimationFrame(() => ref.current?.scrollTo(0, top, "vertical", 0, 0, { vAlign: "start" }));
    return () => cancelAnimationFrame(frame);
  }, [memory, gf]);
  const box = useRef<HTMLDivElement>(null);
  // The shown App Theme (mode and id): two dark themes differ, so the grid's colours are read again on either change.
  const themeKey = useThemeKey();
  const theme = useMemo(() => gridTheme(gf), [themeKey, gf]);
  // "(default)", rows marked for deletion and unchanged compare cells are still read: the muted tier, not the faint one.
  const muted = theme.textMedium;
  // The row-number gutter wears the header background so it reads as a heading, not as data.
  const markerTheme = useMemo(() => ({ bgCell: theme.bgHeader, bgCellMedium: theme.bgHeader, textLight: theme.textHeader }), [theme]);
  // NULL stands out from an empty string or the text "NULL" (SSMS shows it highlighted too).
  const nullColor = useMemo(() => cssVar("--q-null"), [themeKey]);
  const colors = useMemo(() => {
    const warn = cssVar("--q-warn"), ok = cssVar("--q-ok"), err = cssVar("--q-err");
    return { warn, warnBg: tint(warn, 0.16), okBg: tint(ok, 0.14), errBg: tint(err, 0.14), err, errStrong: tint(err, 0.3) };
  }, [themeKey]);
  // Header marks: P in --q-warn, F in --q-accent, "?" in --q-null — or the header's own ink where --q-null is under
  // 4.5:1 on a hovered or focused header (Querithm Light: 3.92:1 on --q-hover).
  const markColors = useMemo(() => {
    const headers = [cssVar("--q-panel"), cssVar("--q-hover"), cssVar("--q-raised")];
    return { pk: cssVar("--q-warn"), fk: cssVar("--q-accent"), nul: readableOn(cssVar("--q-null"), [cssVar("--q-muted")], headers) };
  }, [themeKey]);
  // Starting widths follow the batches (read at batch time; the stamp changes only when a width does). A staged value
  // wider than its number column grows it too (when the staged values change, never on scroll).
  // A float column is read in slices of at most SLICE_MS, one per frame, after the batch (never during a scroll frame's
  // own work): `scanned` re-reads the widths when a scan finishes and grew a column.
  const [scanned, setScanned] = useState(0);
  const autoStamp = useMemo(() => {
    updateAutoWidths(rs, memory, gf);
    if (values) growForStaged(rs, memory, values);
    return memory.auto?.stamp ?? 0;
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [rs, memory, version, values, stagingVersion, scanned, gf]);
  useEffect(() => {
    if (!memory.auto || !Object.keys(memory.auto.scans).length) return;
    // One pending frame at most; a new batch or a released grid cancels it (the scan's place stays in memory.auto).
    let frame = 0;
    const step = () => {
      frame = 0;
      if (runNumberScans(rs, memory)) setScanned((n) => n + 1);
      if (memory.auto && Object.keys(memory.auto.scans).length) frame = requestAnimationFrame(step);
    };
    frame = requestAnimationFrame(step);
    return () => {
      if (frame) cancelAnimationFrame(frame);
    };
  }, [rs, memory, autoStamp, version]);
  const [tip, setTip] = useState<{ text: string; x: number; y: number } | null>(null);
  // Sorting or filtering moves rows under the selection: drop it rather than copy rows the user did not pick.
  useEffect(() => {
    if (memory.order === rs.viewVersion) return;
    memory.order = rs.viewVersion;
    setSelection({ columns: CompactSelection.empty(), rows: CompactSelection.empty() });
  }, [memory, rs.viewVersion]);

  const committed = values?.committed.length ?? 0;
  const insertedCount = staging?.inserted.length ?? 0;
  const totalRows = rs.visibleRows + committed + insertedCount;
  // A new row that is gone (Undo, Discard) takes its selection with it: left behind, it would stand for the next new row.
  useEffect(() => {
    setSelection((s) => {
      let rows = s.rows;
      // One pass of Glide's remove skips the part after each one it takes out whole.
      for (let last = rows.last(); last !== undefined && last >= totalRows; last = rows.last()) rows = rows.remove([totalRows, last + 1]);
      const gone = !!s.current && s.current.cell[1] >= totalRows;
      return gone || rows !== s.rows ? { columns: s.columns, rows, current: gone ? undefined : s.current } : s;
    });
  }, [totalRows]);

  const refAt = useCallback(
    (row: number): RowRef => {
      if (row < rs.visibleRows) return { kind: "existing", row: rs.physicalRow(row) };
      if (row < rs.visibleRows + committed) return { kind: "existing", row: rs.rowCount + (row - rs.visibleRows) };
      return { kind: "inserted", index: row - rs.visibleRows - committed };
    },
    // eslint-disable-next-line react-hooks/exhaustive-deps
    [rs, version, committed],
  );

  const { columns, maxColumnWidth } = useMemo(
    () => {
      // Glide's resize cap: its default 500, or the widest fitted (or user) width when one is wider, so no column snaps
      // narrower on the first drag and a narrowed one can be dragged back to its fit.
      let widest = MAX_DRAG_WIDTH;
      const cols: GridColumn[] = rs.columns.map((c, i) => {
        const id = String(i);
        const fit = memory.auto?.px[id] ?? fallbackWidth(c, gf.metrics);
        const width = widths[id] ?? fit;
        widest = Math.max(widest, fit, width);
        // Glide's accessible table reads the title; drawHeader draws it with its marks.
        return { id, title: c.name, width, hasMenu: !gf.metrics.compact, menuIcon: "qEmpty" };
      });
      return { columns: cols, maxColumnWidth: widest };
    },
    // eslint-disable-next-line react-hooks/exhaustive-deps
    [rs.columns, widths, autoStamp, rs.sort?.col, rs.sort?.dir, gf],
  );

  /** One cell of an editable result set, or of a row that an Apply wrote. */
  const stagedCell = useCallback(
    (col: number, row: number): GridCell => {
      const c = rs.columns[col];
      const ref = refAt(row);
      const cell = values!.cell(ref, c.ordinal, true);
      const lock = !staging ? "Read-only" : rs.complete ? staging.lockReason(ref, c.ordinal) : "Rows are still loading";
      const err = staging?.errorFor(ref, c.ordinal);
      const deleted = ref.kind === "existing" && (values!.isDeleted(ref.row) || values!.appliedDeleted.has(ref.row));
      const whole = cell.isDefault ? null : cell.value;
      const long = c.kind === "binary" && needsViewer(c, whole);
      // A long binary value typed or filled in is drawn like any other: Glide writes `data` into the page for screen readers.
      const text = long ? `${whole!.slice(0, SHOWN_HEX)}…` : whole;
      const display = cell.isDefault ? "(default)" : cell.unknown ? "…" : text == null ? "NULL" : text.length > 300 ? `${text.slice(0, 300)}…` : text.replace(/\r?\n/g, " ⏎ ");
      const truncated = ref.kind === "existing" && !cell.staged && values!.isTruncated(ref.row, c.ordinal);
      const numberClass = c.classField != null && ref.kind === "existing" && ref.row < rs.rowCount && !cell.staged && isNumberClass(rs.storageClassPhysical(ref.row, col));
      const override: Partial<Theme> = {};
      if (err) override.bgCell = colors.errStrong;
      else if (deleted) override.bgCell = colors.errBg;
      else if (ref.kind === "inserted") override.bgCell = colors.okBg;
      else if (cell.staged) override.bgCell = colors.warnBg;
      if (text == null || cell.unknown) override.textDark = cell.isDefault || cell.unknown ? muted : nullColor;
      else if (deleted) override.textDark = muted;
      const drawn: GridCell = {
        kind: GridCellKind.Text,
        data: text ?? "",
        displayData: truncated ? `${display} ⋯` : display,
        // A locked cell opens in the viewer (openCell): Glide's own box would lie on top of that dialog.
        allowOverlay: lock == null && !needsViewer(c, text) && !truncated,
        readonly: lock != null,
        // A dynamically typed column that reads as numbers so far: its NULLs and the numbers staged in it (or written by an
        // earlier apply's new row, which has no storage class) align right too.
        contentAlign: c.kind === "number" || numberClass
          || (memory.auto?.num[String(col)] === true
            && (text == null || ((cell.staged || (ref.kind === "existing" && ref.row >= rs.rowCount)) && c.classField != null && text.length < 64 && isDecimal(text)))) ? "right" : undefined,
        copyData: text ?? "NULL",
        themeOverride: Object.keys(override).length ? override : undefined,
      };
      return long ? copiedWhole(drawn, () => values!.cell(ref, c.ordinal).value) : drawn;
    },
    // eslint-disable-next-line react-hooks/exhaustive-deps
    [rs, staging, values, refAt, colors, muted, nullColor, stagingVersion, memory, autoStamp],
  );

  const getCellContent = useCallback(
    ([col, row]: Item): GridCell => {
      if (staging || written?.isWritten(refAt(row))) return stagedCell(col, row);
      const c = rs.columns[col];
      const loaded = row < rs.visibleRows;
      const text = loaded ? rs.shownText(row, col) : null;
      const t = loaded && tone ? tone(row, col) : null;
      const bg = t === "changed" ? colors.warnBg : t === "added" ? colors.okBg : t === "removed" ? colors.errBg : undefined;
      if (text === null) {
        return {
          kind: GridCellKind.Text, data: "", displayData: t === "muted" ? "" : "NULL", allowOverlay: false, readonly: true,
          contentAlign: c.kind === "number" || memory.auto?.num[String(col)] === true ? "right" : undefined,
          themeOverride: { textDark: loaded ? nullColor : muted, ...(bg ? { bgCell: bg } : {}) }, copyData: "NULL",
        };
      }
      const truncated = c.flagField != null && rs.isTruncated(row, col);
      const display = text.length > 300 ? `${text.slice(0, 300)}…` : text;
      const note = annotate ? annotate(row, col) : null;
      const drawn: GridCell = {
        kind: GridCellKind.Text,
        data: text,
        displayData: (truncated ? `${display} ⋯` : display.replace(/\r?\n/g, " ⏎ ")) + (note ? ` ${note}` : ""),
        allowOverlay: true,
        readonly: true,
        contentAlign: c.kind === "number" || (c.classField != null && isNumberClass(rs.storageClass(row, col))) ? "right" : undefined,
        copyData: text,
        themeOverride: bg ? { bgCell: bg } : t === "muted" ? { textDark: muted } : undefined,
      };
      return c.kind === "binary" && needsViewer(c, text) ? copiedWhole(drawn, () => rs.text(row, col)) : drawn;
    },
    // version re-binds the callback so Glide re-reads cells after batches arrive.
    // eslint-disable-next-line react-hooks/exhaustive-deps
    [rs, version, muted, nullColor, staging, written, refAt, stagedCell, tone, annotate, colors, memory, autoStamp],
  );

  /** Left accent bar on staged cells and a strike line through deleted rows (Glide themes have neither). */
  const drawCell: DrawCellCallback = useCallback(
    (args, drawContent) => {
      drawFitted(args, drawContent);
      if (!values) return;
      const { ctx, rect, col, row } = args;
      const ref = refAt(row);
      const ordinal = rs.columns[col]?.ordinal;
      if (ordinal == null || ref.kind !== "existing") return;
      const deleted = values.isDeleted(ref.row) || values.appliedDeleted.has(ref.row);
      if (!deleted && !values.edits.get(ref.row)?.has(ordinal)) return;
      // Saved and restored: Glide keeps the text colour it set for the next cell, which else took the bar's.
      ctx.save();
      if (deleted) {
        ctx.strokeStyle = colors.err;
        ctx.lineWidth = 1;
        ctx.beginPath();
        ctx.moveTo(rect.x + 4, rect.y + rect.height / 2);
        ctx.lineTo(rect.x + rect.width - 4, rect.y + rect.height / 2);
        ctx.stroke();
      } else {
        ctx.fillStyle = colors.warn;
        ctx.fillRect(rect.x, rect.y + 1, 2, rect.height - 2);
      }
      ctx.restore();
    },
    // eslint-disable-next-line react-hooks/exhaustive-deps
    [values, refAt, rs, colors, stagingVersion],
  );

  const drawHeader: DrawHeaderCallback = useCallback(
    (args) => {
      // Glide has painted the header's background (selected, hovered, focused); the title and its marks are drawn here.
      const { ctx, columnIndex, menuBounds, isHovered, isSelected, theme: colTheme, rect } = args;
      const isSorted = rs.sort?.col === columnIndex;
      const c = rs.columns[columnIndex];
      const arrowShown = isSorted || isHovered;
      // Compact keeps no slot for the arrow: it sits over the end of the name, which is clipped there, not cut or moved.
      const compact = gf.metrics.compact ? compactArrow(rect, gf.metrics) : null;
      // Comfortable: Glide puts its menu slot (where the arrow is drawn and its click sorts) on the left for a
      // right-to-left title (getHeaderMenuBounds). The title then always starts after it, so it neither vanishes nor
      // moves when the arrow comes; labelWidth's 30 px are kept on that side instead.
      // Told by position, not by centre: a left-to-right slot also lies left of the middle on a column under 30 px (a
      // width dragged in Compact, kept in Comfortable), where it starts left of the header.
      const slotLeft = !compact && Math.abs(menuBounds.x - rect.x) < 0.5 && rect.width > menuBounds.width;
      if (c) {
        drawHeaderTitle(ctx, c, colTheme, rect, {
          selected: isSelected,
          numeric: c.kind === "number" || memory.auto?.num[String(columnIndex)] === true,
          start: slotLeft ? menuBounds.x + menuBounds.width : undefined,
          // Comfortable: never under the sort arrow or the hover hint.
          end: arrowShown && !compact && !slotLeft ? menuBounds.x : undefined,
          clip: arrowShown && compact ? compact.clip : undefined,
          colors: markColors,
          metrics: gf.metrics,
        });
      }
      const arrowX = compact ? compact.cx : menuBounds.x + menuBounds.width / 2;
      if (isSorted) {
        const cx = arrowX;
        const cy = menuBounds.y + menuBounds.height / 2;
        ctx.save();
        ctx.beginPath();
        const dir = rs.sort!.dir;
        ctx.fillStyle = isSelected ? colTheme.textHeaderSelected : colTheme.accentColor;
        if (dir === "asc") {
          ctx.moveTo(cx, cy - 4.5);
          ctx.lineTo(cx + 4.5, cy + 3.5);
          ctx.lineTo(cx - 4.5, cy + 3.5);
        } else {
          ctx.moveTo(cx, cy + 4.5);
          ctx.lineTo(cx + 4.5, cy - 3.5);
          ctx.lineTo(cx - 4.5, cy - 3.5);
        }
        ctx.closePath();
        ctx.fill();
        ctx.restore();
      } else if (isHovered) {
        const cx = arrowX;
        const cy = menuBounds.y + menuBounds.height / 2;
        ctx.save();
        ctx.fillStyle = isSelected ? colTheme.textHeaderSelected : colTheme.textHeader;
        ctx.globalAlpha = 0.4;
        ctx.beginPath();
        ctx.moveTo(cx, cy - 5.5);
        ctx.lineTo(cx + 3.5, cy - 1.5);
        ctx.lineTo(cx - 3.5, cy - 1.5);
        ctx.closePath();
        ctx.fill();
        ctx.beginPath();
        ctx.moveTo(cx, cy + 5.5);
        ctx.lineTo(cx + 3.5, cy + 1.5);
        ctx.lineTo(cx - 3.5, cy + 1.5);
        ctx.closePath();
        ctx.fill();
        ctx.restore();
      }
    },
    // eslint-disable-next-line react-hooks/exhaustive-deps
    [rs, rs.sort, memory, markColors, autoStamp, gf],
  );

  const onHeaderMenuClick = useCallback(
    (col: number) => {
      const cur = rs.sort;
      if (!cur || cur.col !== col) rs.setSort(col, "asc");
      else if (cur.dir === "asc") rs.setSort(col, "desc");
      else rs.setSort(null);
    },
    [rs],
  );

  // Glide already selects the column on mousedown, so decide from the selection as it was before the press.
  const downCols = useRef<CompactSelection | undefined>(undefined);
  const onHeaderClicked = useCallback(
    (col: number, e?: { shiftKey?: boolean; ctrlKey?: boolean; metaKey?: boolean; localEventX?: number; bounds?: { width: number } }) => {
      const before = downCols.current ?? selection.columns;
      downCols.current = undefined;
      // Compact: a plain click on the arrow (drawn over the end of the name) sorts. The new order clears the selection
      // Glide made on mousedown, as a sort from Comfortable's menu slot does.
      const arrow = gf.metrics.compact && e?.bounds ? compactArrow({ x: 0, width: e.bounds.width }, gf.metrics) : null;
      if (arrow && e?.localEventX !== undefined && !e.shiftKey && !e.ctrlKey && !e.metaKey && e.localEventX >= arrow.hit && e.localEventX <= arrow.hitEnd) {
        onHeaderMenuClick(col);
        return;
      }
      // A plain click on the only selected column deselects it; the next click selects it again.
      let cols = before.length === 1 && before.hasIndex(col) ? CompactSelection.empty() : CompactSelection.fromSingleSelection(col);
      if (e?.ctrlKey || e?.metaKey) {
        cols = before.hasIndex(col) ? before.remove(col) : before.add(col);
      } else if (e?.shiftKey && before.length > 0) {
        const first = before.first() ?? col;
        const start = Math.min(first, col);
        const end = Math.max(first, col) + 1;
        cols = CompactSelection.empty().add([start, end]);
      }
      setSelection({
        columns: cols,
        rows: CompactSelection.empty(),
      });
    },
    [selection.columns, gf.metrics, onHeaderMenuClick],
  );

  /**
   * Stages `changes` as one undo step. Locked cells (identity, computed, rows marked for deletion…) are skipped and a
   * toast says so, instead of half-applying silently; `quiet` leaves the toast to the caller (the fill handle folds it
   * into its own). Returns how many were skipped and the first one's reason.
   */
  const stage = useCallback(
    (changes: { ref: RowRef; ordinal: number; cell: Cell }[], fullValue = false, quiet = false): { skipped: number; why: string | null } => {
      if (!staging || !changes.length) return { skipped: 0, why: null };
      const n = staging.setCells(changes, fullValue);
      const skipped = changes.length - n;
      let why: string | null = null;
      if (skipped) {
        const first = changes.find((c) => staging.lockReason(c.ref, c.ordinal, fullValue) != null);
        why = first ? staging.lockReason(first.ref, first.ordinal, fullValue) : null;
        if (!quiet) toast("warn", `${skipped} cell${skipped === 1 ? " was" : "s were"} not changed${why ? `: ${why}` : ""}.`);
      }
      if (changes.some((c) => c.ref.kind === "existing")) onStaged?.();
      return { skipped, why };
    },
    [staging, onStaged],
  );

  /** A cut value in full (MB-sized LOBs take a while): the status bar says it is loading; null when it is gone. */
  // undefined when that cell is already loading: the open that started it shows the viewer (no second viewer).
  const fetchCell = useCallback(
    (row: number, ordinal: number, name: string) => {
      const key = busyKey("cell", executionId, rs.index, row, ordinal);
      if (isBusy(key)) return Promise.resolve(undefined);
      return trackBusy(key, `Loading the full value of ${name}…`,
        () => rpc("query.cell", { executionId, resultIndex: rs.index, row, col: ordinal }).catch(() => null), { short: "Loading…" });
    },
    [executionId, rs],
  );

  /**
   * Typed, pasted or cell-viewer text as a staged cell (typedCell); on a new row, an empty value that would be NULL in a
   * column with a default goes back to DEFAULT, as the cell was before anything was typed, instead of an explicit NULL.
   * `nullWord: false` (the cell viewer) keeps the word NULL as text.
   */
  const entered = useCallback(
    (text: string, ref: RowRef, ordinal: number, nullWord = true): Cell => {
      const col = staging?.column(ordinal);
      const cell = typedCell(text, col, staging?.engine ?? engine, { nullWord });
      return ref.kind === "inserted" && text === "" && cell.value == null && col?.hasDefault ? { value: null, isDefault: true } : cell;
    },
    [staging, engine],
  );

  /** Opens a cell in the viewer; in edit mode a plain value is left to the inline editor, unless `viewer` asks for this one. */
  const openCell = useCallback(
    async ([col, row]: Item, viewer = false) => {
      const c = rs.columns[col];
      if (staging) {
        const ref = refAt(row);
        const cell = staging.cell(ref, c.ordinal);
        const editable = rs.complete && staging.lockReason(ref, c.ordinal) == null;
        const truncated = ref.kind === "existing" && !cell.staged && staging.isTruncated(ref.row, c.ordinal);
        if (editable && !truncated && !viewer && !needsViewer(c, cell.value)) return; // the inline editor handles it
        let value = cell.isDefault ? "" : cell.value ?? "";
        if (truncated) {
          const full = await fetchCell(ref.row, c.ordinal, c.name);
          if (full === undefined) return;
          if (!full || full.unavailable || full.value == null || full.isBinary) {
            const bytes = full && !full.unavailable && full.value != null; // here, and shown; megabytes of hex are no text to edit
            useUi.getState().openDialog({
              kind: "cellViewer", title: `${c.name} (${c.typeName})`,
              value: bytes ? `${hexLiteral(base64ToBytes(full.value!))}\n\n— ${CUT_BINARY}.` : `${value}\n\n— ${unavailableNote("edit")}`,
            });
            return;
          }
          value = full.value;
        }
        const lang = c.typeName === "xml" ? "xml" : /json/.test(c.typeName) ? "json" : undefined;
        useUi.getState().openDialog({
          kind: "cellViewer", title: `${c.name} (${c.typeName})`, value, language: lang,
          // The viewer holds the whole value, so a shortened display must not block the save (staging locks inline edits of it).
          // A NULL or DEFAULT cell opens as empty text: saved unchanged it stays NULL / DEFAULT, never becomes ''.
          // Cleared, a number or date is NULL (typedCell); the word NULL stays text here, the one place it can be written.
          onSave: editable || truncated
            ? (v) => {
                if (v === value && (cell.isDefault || cell.value == null)) return;
                if (truncated && ref.kind === "existing") staging.setWhole(ref.row, c.ordinal, value); // read already: the check compares with it
                stage([{ ref, ordinal: c.ordinal, cell: entered(v, ref, c.ordinal, false) }], truncated);
              }
            : undefined,
        });
        return;
      }
      const ref = refAt(row);
      const c2 = written?.cellWritten(ref, c.ordinal) ? written.cell(ref, c.ordinal) : undefined;
      if (c2) {
        // The side viewer and the paths below read the run's rows, which hold the value from before the Apply.
        if (c2.value != null) useUi.getState().openDialog({ kind: "cellViewer", title: `${c.name} (${c.typeName})`, value: c2.value, language: c.typeName === "xml" ? "xml" : /json/.test(c.typeName) ? "json" : undefined });
        return;
      }
      if (onViewCell) {
        onViewCell(row, col);
        return;
      }
      let value = rs.text(row, col);
      if (value == null) return;
      if (c.flagField != null && rs.isTruncated(row, col)) {
        const full = await fetchCell(rs.physicalRow(row), c.ordinal, c.name);
        if (full === undefined) return;
        if (full && !full.unavailable && full.value != null) value = full.isBinary ? hexLiteral(base64ToBytes(full.value)) : full.value;
        else value += `\n\n— ${UNAVAILABLE_NOTE}`;
      }
      const lang = c.typeName === "xml" ? "xml" : /json/.test(c.typeName) ? "json" : undefined;
      useUi.getState().openDialog({ kind: "cellViewer", title: `${c.name} (${c.typeName})`, value, language: lang });
    },
    [rs, staging, written, refAt, stage, onViewCell, fetchCell, entered],
  );

  const activate = useCallback((cell: Item) => openCell(cell), [openCell]);

  /**
   * The cursor is the one Glide puts on the first cell in sight when the grid gets the focus with nothing selected (Edit,
   * Apply). The user chose nothing: the first click there chooses the cell, and the edit bar's buttons ask for a choice.
   */
  const isAuto = useCallback(() => memory.autoCursor !== undefined && memory.autoCursor === selection, [memory, selection]);
  /** Where the last press went down, until its click: a cursor on the cell under it is the user's choice, not Glide's. */
  const pressAt = useRef<{ x: number; y: number } | null>(null);
  const pressedOn = (col: number, row: number) => {
    const p = pressAt.current, b = p && ref.current?.getBounds(col, row);
    return !!p && !!b && p.x >= b.x && p.x < b.x + b.width && p.y >= b.y && p.y < b.y + b.height;
  };
  const onCellClicked = useCallback((_cell: Item, e: CellClickedEventArgs) => {
    // Glide opens a cell that is clicked while the cursor is on it; the user did not put it there.
    if (isAuto() && staging) e.preventDefault();
    memory.autoCursor = undefined;
    pressAt.current = null;
  }, [staging, isAuto, memory]);

  const onCellEdited = useCallback(
    ([col, row]: Item, nv: EditableGridCell) => {
      if (!staging || nv.kind !== GridCellKind.Text) return;
      const ordinal = rs.columns[col].ordinal;
      const ref = refAt(row);
      // Typed NULL is SQL NULL; a cleared number, date… cell is NULL too (a text cell keeps '').
      stage([{ ref, ordinal, cell: entered(nv.data, ref, ordinal) }]);
    },
    [staging, refAt, rs, stage, entered],
  );

  /** Grid rows covered by the selection (range rows plus whole selected rows). */
  const selectedRows = useCallback((): number[] => {
    const rows = new Set<number>();
    if (selection.current) {
      const r = selection.current.range;
      for (let y = r.y; y < r.y + r.height; y++) rows.add(y);
    }
    for (const y of selection.rows) rows.add(y);
    return [...rows].filter((y) => y < totalRows).sort((a, b) => a - b);
  }, [selection, totalRows]);

  const selectedCells = useCallback((): Item[] => {
    const out: Item[] = [];
    if (selection.current) {
      const r = selection.current.range;
      for (let y = r.y; y < Math.min(r.y + r.height, totalRows); y++) for (let x = r.x; x < r.x + r.width; x++) out.push([x, y]);
    } else if (selection.rows.length) {
      for (const y of selection.rows) if (y < totalRows) rs.columns.forEach((_, x) => out.push([x, y]));
    } else for (let y = 0; y < totalRows; y++) for (const x of selection.columns) out.push([x, y]);
    return out;
  }, [selection, rs, totalRows]);

  /** Rows pasted, duplicated or added: show the first one and select it. */
  const revealRow = useCallback(
    (target: RowRef) => {
      if (!staging) return;
      const row = target.kind === "inserted" ? rs.visibleRows + staging.committed.length + target.index : undefined;
      if (row == null) return;
      requestAnimationFrame(() => {
        ref.current?.scrollTo(0, row);
        setSelection({ columns: CompactSelection.empty(), rows: CompactSelection.fromSingleSelection(row) });
      });
    },
    [staging, rs],
  );

  const addRow = useCallback(() => {
    if (staging?.canInsert) revealRow({ kind: "inserted", index: staging.addRow() });
  }, [staging, revealRow]);

  const duplicate = useCallback(() => {
    if (!staging?.canInsert) return;
    const made = duplicateRows(staging, selectedRows().map(refAt));
    if (made.length) revealRow({ kind: "inserted", index: made[0] });
  }, [staging, selectedRows, refAt, revealRow]);

  /**
   * Sets cells to NULL as one undo step (staged only; locked cells are skipped with the toast). Ctrl+0 and the ⋯ menu take
   * the selection's cells, whole selected rows and columns included; Delete and Backspace take only a cell range: on whole
   * rows they would more likely mean deleting the rows, and a header is clicked to sort or copy, so they name the key instead.
   * From the open cell editor it is that one cell, whatever is selected around it.
   */
  const setNull = useCallback(
    (from: "ctrl0" | "delete" | "menu" | "editor") => {
      if (!staging || !rs.complete) return;
      if (from === "editor") {
        const at = selection.current?.cell;
        if (at) stage(staging.toNull([{ ref: refAt(at[1]), ordinal: rs.columns[at[0]].ordinal }]), true);
        return;
      }
      if (from === "delete" && !selection.current) {
        if (selection.rows.length)
          toast("info", `Delete sets the selected cells to NULL. To delete rows press ${displayKeys("Ctrl+Delete")}; to set whole rows to NULL press ${displayKeys("Ctrl+0")}.`);
        else if (selection.columns.length) toast("info", `Delete sets the selected cells to NULL. To set whole columns to NULL press ${displayKeys("Ctrl+0")}.`);
        return;
      }
      const r = from === "menu" && isAuto() ? undefined : selection.current?.range;
      const count = r ? r.width * r.height : selection.rows.length ? selection.rows.length * rs.columns.length : selection.columns.length * totalRows;
      if (!count) {
        if (from === "menu") toast("info", "Select the cells to set to NULL first.");
        return;
      }
      // The fill handle's cell limit, shared so Ctrl+A then Delete cannot stage a million cells (§14 40fill times both).
      if (count > MAX_FILL_CELLS) {
        toast("warn", `Up to ${MAX_FILL_CELLS.toLocaleString("en-US")} cells can be set to NULL at once. Select fewer cells, or use an UPDATE statement.`);
        return;
      }
      stage(staging.toNull(selectedCells().map(([x, y]) => ({ ref: refAt(y), ordinal: rs.columns[x].ordinal }))), true);
    },
    [staging, rs, selection, isAuto, selectedCells, refAt, stage, totalRows],
  );

  const onKeyDown = useCallback(
    (e: GridKeyEventArgs) => {
      if (!staging) return;
      // Enter held down on Apply, which gives the focus to the grid: its repeats would open and close cell after cell.
      if (e.key === "Enter" && e.rawEvent?.repeat) return void (e.preventDefault(), e.cancel());
      // A key that works on the cursor makes it the user's; Tab leaves the grid, and a modifier alone does nothing.
      if (!["Tab", "Escape", "Shift", "Control", "Alt", "Meta"].includes(e.key)) memory.autoCursor = undefined;
      const mod = e.ctrlKey || e.metaKey;
      const key = e.key.toLowerCase();
      // Delete / Backspace with no modifier set NULL; never while a text box has the key (the cell editor, Glide's search).
      const clear = !mod && !e.altKey && !e.shiftKey && (e.key === "Delete" || e.key === "Backspace") && !textBoxFocused();
      // A Mac keyboard's delete key sends Backspace (Delete only with Fn). In a text box these keys delete text.
      const remove = mod && (e.key === "Delete" || (isMac && e.key === "Backspace")) && !textBoxFocused();
      // Until every row has arrived only undo/redo work (the buttons are locked the same way; a key must not slip past).
      const changes = (mod && (key === "0" || key === "d" || key === "s")) || (e.altKey && e.key === "Insert") || clear || remove;
      if (!rs.complete && changes) {
        e.preventDefault();
        e.cancel();
        return;
      }
      let handled = true;
      if (mod && key === "0") setNull("ctrl0");
      // Delete and Backspace are handled here, on every system (Glide maps its delete key to Backspace only on macOS).
      // Glide's onDelete stays "clear nothing": its cut (Ctrl+X) calls it too, and a cut only copies in edit mode.
      else if (clear) setNull("delete");
      else if (e.altKey && e.key === "Insert") addRow();
      else if (mod && key === "d" && !e.shiftKey) duplicate();
      else if (remove) staging.toggleDelete(selectedRows().map(refAt));
      // Any cell in the viewer, where the word NULL stays text (Enter opens the inline editor).
      else if (e.key === "Enter" && e.shiftKey && !mod && !e.altKey && selection.current && !textBoxFocused()) void openCell(selection.current.cell, true);
      else if (mod && key === "z" && !e.shiftKey) staging.undo();
      else if (mod && (key === "y" || (key === "z" && e.shiftKey))) staging.redo();
      else if (mod && key === "s") onApply?.();
      else handled = false;
      if (handled) {
        e.preventDefault();
        e.cancel();
      }
    },
    [staging, memory, setNull, selectedRows, refAt, rs, addRow, duplicate, onApply, selection, openCell],
  );

  /** The open context menu: at a point of the window, on a column's name or on the selected cells. */
  const [menu, setMenu] = useState<{ x: number; y: number; col?: number } | null>(null);
  const menuAt = useRef({ x: 0, y: 0 });
  /** Glide's canvas, which gets the focus back when the menu closes. */
  const canvas = useRef<HTMLElement | null>(null);
  const openMenu = (col?: number, at = menuAt.current) => {
    canvas.current = box.current?.querySelector("canvas") ?? null;
    memory.autoCursor = undefined; // a menu on Glide's own cursor, by a long touch too, makes its cell the user's choice
    setTip(null);
    setMenu({ ...at, col });
  };
  /**
   * The cursor's cells alone, when a column or row elsewhere is selected beside them (Go to column keeps it): the copy
   * takes whole columns first, and would take that one for a menu opened on the cell.
   */
  const keepCursorOnly = ([col, row]: Item) => {
    const r = selection.current?.range;
    if (!r || col < r.x || col >= r.x + r.width || row < r.y || row >= r.y + r.height) return;
    if ((selection.columns.length || selection.rows.length) && !selection.columns.hasIndex(col) && !selection.rows.hasIndex(row))
      setSelection({ columns: CompactSelection.empty(), rows: CompactSelection.empty(), current: selection.current });
  };
  /** The column is selected first, unless it is already: the menu acts on what is highlighted. */
  const onHeaderContextMenu = (at: number, e?: { bounds?: { x: number; width: number } }) => {
    // Glide counts a name's first 5 px to the column on its left (they resize that one): the menu is the name's.
    const col = e?.bounds && menuAt.current.x >= e.bounds.x + e.bounds.width ? at + 1 : at;
    if (!rs.columns[col]) return; // the corner over the row numbers
    if (!selection.columns.hasIndex(col)) setSelection({ columns: CompactSelection.fromSingleSelection(col), rows: CompactSelection.empty() });
    openMenu(col);
  };
  const onCellContextMenu = ([col, row]: Item) => {
    if (row < 0 || row >= totalRows) return;
    // A row number stands for its row. Glide selects the row's first cell after this call, and scrolls to it: undone.
    if (col < 0 && !selection.rows.hasIndex(row)) {
      const scroller = box.current?.querySelector(".dvn-scroller");
      const left = scroller?.scrollLeft ?? 0;
      queueMicrotask(() => {
        if (scroller) scroller.scrollLeft = left;
        setSelection({ columns: CompactSelection.empty(), rows: CompactSelection.fromSingleSelection(row) });
      });
    }
    keepCursorOnly([col, row]);
    openMenu();
  };
  /** The Menu key went down in the grid and opened nothing: Windows sends the context menu event when it comes up, for a point nobody chose. */
  const menuKey = useRef(false);
  /** The Menu key and Shift+F10: the menu of the selection, beside its cell, row or column name. */
  const onMenuKey = (e: ReactKeyboardEvent<HTMLElement>): boolean => {
    if (!(e.key === "ContextMenu" || (e.key === "F10" && e.shiftKey))) return false;
    menuKey.current = false; // a key in a text box of the grid is that box's: its menu must come
    if (e.ctrlKey || e.altKey || e.metaKey || textBoxFocused()) return false;
    e.preventDefault();
    e.stopPropagation();
    const cell = selection.current?.cell;
    const row = selection.rows.first(), col = selection.columns.first();
    if (!cell && row === undefined && col === undefined) return (menuKey.current = true);
    if (cell) keepCursorOnly(cell);
    const b = cell ? ref.current?.getBounds(cell[0], cell[1]) : row !== undefined ? ref.current?.getBounds(-1, row) : ref.current?.getBounds(col!, -1);
    const all = box.current?.getBoundingClientRect();
    openMenu(cell || row !== undefined ? undefined : col, { x: (b ?? all)?.x ?? 0, y: b ? b.y + b.height : all?.y ?? 0 });
    return true;
  };
  const menuItems = (col: number | undefined): MenuEntry[] => {
    if (col === undefined) {
      const copy = (format: CopyFormat) => () => void copyGrid(ownHandle.current, format, rs.truncated);
      return [{ label: "Copy", hint: displayKeys("Ctrl+C"), run: copy("plain") }, { label: "Copy with headers", run: copy("headers") }];
    }
    const name = rs.columns[col]?.name ?? "";
    const dir = rs.sort?.col === col ? rs.sort.dir : undefined;
    return [
      {
        label: "Copy name", unavailable: name ? undefined : "The column has no name",
        run: () => void navigator.clipboard.writeText(name).then(() => toast("success", "Copied the column name."), () => toast("error", "Could not copy the column name.")),
      },
      "sep",
      { label: "Sort ascending", unavailable: dir === "asc" ? "Sorted this way" : undefined, run: () => rs.setSort(col, "asc") },
      { label: "Sort descending", unavailable: dir === "desc" ? "Sorted this way" : undefined, run: () => rs.setSort(col, "desc") },
      { label: "Clear sort", unavailable: rs.sort ? undefined : "Not sorted", run: () => rs.setSort(null) },
    ];
  };

  const onPress = (e: ReactMouseEvent | ReactTouchEvent) => {
    const at = "touches" in e ? e.touches[0] : e;
    pressAt.current = at ? { x: at.clientX, y: at.clientY } : null;
    menuKey.current = false;
    if (at) menuAt.current = { x: at.clientX, y: at.clientY }; // a long touch opens the menu with no context menu event
    if ("button" in e && e.button === 2) memory.autoCursor = undefined; // its menu works on the cell under it
    downCols.current = selection.columns;
    resizing.current = true;
  };

  /**
   * Ctrl+0 in the open cell editor: it closes as Esc closes it, without its text, and the cell becomes NULL. The editor is
   * drawn in #portal, but React brings its keys here, to the grid that opened it.
   */
  const onEditorKey = (e: ReactKeyboardEvent<HTMLElement>) => {
    const el = e.target as HTMLElement;
    if (!staging || e.key !== "0" || !(e.ctrlKey || e.metaKey) || e.shiftKey || e.altKey || !el.closest("#portal")) return;
    e.preventDefault();
    e.stopPropagation();
    el.dispatchEvent(new KeyboardEvent("keydown", { key: "Escape", code: "Escape", bubbles: true, cancelable: true }));
    setNull("editor");
  };

  /** Pasting a TSV/Excel range stages edits; rows pasted past the end become new rows. */
  const onPaste = useCallback(
    (target: Item, values: readonly (readonly string[])[]): boolean => {
      if (!staging) return false;
      if (!rs.complete) {
        toast("info", "Wait for all rows to arrive before pasting.");
        return false;
      }
      const [x0, y0] = target;
      const changes: { ref: RowRef; ordinal: number; cell: Cell }[] = [];
      const fresh: Map<number, Cell>[] = [];
      values.forEach((line, i) => {
        const y = y0 + i;
        const cells = new Map<number, Cell>();
        line.forEach((v, j) => {
          const c = rs.columns[x0 + j];
          if (!c) return;
          // The same rule as typing: NULL is SQL NULL, an empty number or date… is NULL.
          if (y < totalRows) {
            const ref = refAt(y);
            changes.push({ ref, ordinal: c.ordinal, cell: entered(v, ref, c.ordinal) });
          } else cells.set(c.ordinal, entered(v, { kind: "inserted", index: -1 }, c.ordinal)); // a row this paste adds
        });
        if (y >= totalRows) fresh.push(cells);
      });
      // Under a filter or sort the rows below are not the table's next rows: never grow the table from there silently.
      const grow = fresh.length > 0 && staging.canInsert && !rs.filter && !rs.sort;
      if (fresh.length && !grow)
        toast("info", `${fresh.length} pasted line${fresh.length === 1 ? " was" : "s were"} past the last row and not added${staging.canInsert ? " (clear the filter and sort to add them as new rows)" : ""}.`);
      // The whole paste, new rows included, is one undo step.
      staging.batch(() => {
        stage(changes);
        if (grow) for (const cells of fresh) staging.addRow(cells);
      });
      if (grow && !changes.length) revealRow({ kind: "inserted", index: staging.inserted.length - fresh.length });
      return false;
    },
    [staging, rs, totalRows, refAt, stage, revealRow, entered],
  );

  /**
   * A refused fill's source selection: Glide widens the selection over the dragged area right after onFillPattern,
   * refused or not, so the next selection change to exactly that area is turned back into this one (a microtask lets
   * it go if Glide sends none, as for a keyboard fill).
   */
  const refusedFill = useRef<{ before: GridSelection; dest: FillPatternEventArgs["fillDestination"] } | null>(null);
  const onSelectionChange = useCallback((next: GridSelection) => {
    const refused = refusedFill.current;
    refusedFill.current = null;
    const r = next.current?.range;
    if (refused && r && r.x === refused.dest.x && r.y === refused.dest.y && r.width === refused.dest.width && r.height === refused.dest.height) {
      setSelection(refused.before);
      return;
    }
    const one = !!r && r.width * r.height === 1 && !next.columns.length && !next.rows.length;
    const none = !selection.current && !selection.columns.length && !selection.rows.length;
    const again = isAuto() && r?.x === selection.current?.cell[0] && r?.y === selection.current?.cell[1]; // pressed: its click decides
    const put = none && r?.x === 0 && r.y === (region.current?.y ?? 0) && !pressedOn(r.x, r.y);
    memory.autoCursor = one && (again || put) ? next : undefined;
    setSelection(next);
  }, [selection, isAuto, memory]);

  /**
   * The fill handle (the square at the selection's corner, dragged over more cells): the selected values repeat over
   * those cells, as one undo step. Glide's own fill is never used: it copies the drawn text (a shortened value stays
   * shortened) and stages each cell as its own undo step. What is not filled (locked targets, sources the grid does not
   * hold whole, DEFAULT where it cannot go) is said in one toast.
   */
  const onFillPattern = useCallback(
    (e: FillPatternEventArgs) => {
      e.preventDefault();
      if (!staging) return;
      const refuse = (kind: "info" | "warn", text: string) => {
        toast(kind, text);
        refusedFill.current = { before: selection, dest: e.fillDestination };
        queueMicrotask(() => {
          if (refusedFill.current?.dest === e.fillDestination) refusedFill.current = null;
        });
      };
      if (!rs.complete) {
        refuse("info", "Wait for all rows to arrive before filling.");
        return;
      }
      if (fillCount(e.patternSource, e.fillDestination) > MAX_FILL_CELLS) {
        refuse("warn", `A fill can write up to ${MAX_FILL_CELLS.toLocaleString("en-US")} cells. Fill a smaller range, or use an UPDATE statement.`);
        return;
      }
      const changes: { ref: RowRef; ordinal: number; cell: Cell }[] = [];
      // A source is read once, not for every cell it fills: they share its cell object, which remembers its check too (staging).
      const read = new Map<number, Cell | undefined>();
      const source = (x: number, y: number) => {
        const k = y * rs.columns.length + x;
        if (!read.has(k)) read.set(k, staging.copyable(refAt(y), rs.columns[x].ordinal));
        return read.get(k);
      };
      let notHeld = 0;
      let cutBinary = 0;
      let noDefault = 0;
      let noColumnDefault = 0;
      for (const c of fillCells(e.patternSource, e.fillDestination)) {
        const [sx, sy] = c.from;
        if (c.y >= totalRows || sy >= totalRows || !rs.columns[c.x] || !rs.columns[sx]) continue;
        const value = source(sx, sy);
        if (!value) {
          if (rs.columns[sx].kind === "binary" && staging.isCut(refAt(sy), rs.columns[sx].ordinal)) cutBinary++;
          else notHeld++;
          continue;
        }
        const ref = refAt(c.y);
        const ordinal = rs.columns[c.x].ordinal;
        if (value.isDefault && ref.kind === "existing") {
          noDefault++;
          continue;
        }
        // A new row's DEFAULT dragged sideways: only a column with a default (or one the server generates) takes it.
        // Elsewhere the cell would read DEFAULT while the server stores NULL, or refuses a NOT NULL column.
        if (value.isDefault && c.x !== sx) {
          const target = staging.column(ordinal);
          if (!target?.hasDefault && !target?.generated) {
            noColumnDefault++;
            continue;
          }
        }
        changes.push({ ref, ordinal, cell: value });
      }
      const locked = stage(changes, false, true);
      const why = [
        locked.skipped ? `${plural(locked.skipped, "cell")} that cannot be changed${locked.why ? ` (${locked.why})` : ""}` : "",
        notHeld ? `${plural(notHeld, "cell")} whose source value is shortened in the grid or not known yet (edit those in the cell viewer, or re-run the query)` : "",
        cutBinary ? `${plural(cutBinary, "cell")} whose source is a binary value that the grid holds only the start of (use an UPDATE statement)` : "",
        noDefault ? `${plural(noDefault, "cell")} whose source is DEFAULT, which only new rows can take` : "",
        noColumnDefault ? `${plural(noColumnDefault, "cell")} whose source is DEFAULT, in a column that has no default` : "",
      ].filter(Boolean);
      if (why.length) toast("warn", `Not filled: ${why.join("; ")}.`);
    },
    [staging, rs, totalRows, refAt, stage, selection],
  );

  const textAt = useCallback(
    (row: number, col: number): string | null => {
      if (!values) return rs.text(row, col);
      const cell = values.cell(refAt(row), rs.columns[col].ordinal);
      return cell.isDefault ? "DEFAULT" : cell.value;
    },
    [values, rs, refAt],
  );

  /** The grid holds only the start of the value this cell shows. */
  const cutAt = (row: number, col: number): boolean => {
    return values ? values.isCut(refAt(row), rs.columns[col].ordinal) : rs.isTruncated(row, col);
  };

  /** Storage class of a dynamically typed cell as the grid holds it; null when not dynamic or the value is staged, written or new. */
  const classAt = (row: number, col: number): StorageClass | null => {
    if (rs.columns[col].classField == null || row >= rs.visibleRows) return null;
    const ref = refAt(row), { ordinal } = rs.columns[col];
    if (values?.cell(ref, ordinal).staged || values?.cellWritten(ref, ordinal)) return null; // the run's class is of the old value
    return rs.storageClass(row, col);
  };

  // The visible region goes to refs (L32): scrolling never sets React state. Go to column reads the first visible row;
  // the footer readout gets the first and last fully visible columns through its store. A scroll event reads only
  // refs: the column offsets are summed when the columns change, the viewport's width comes from a ResizeObserver.
  const region = useRef<{ x: number; y: number; width: number; height: number; tx: number } | null>(null);
  const markerWidth = Math.max(44, String(totalRows).length * Math.ceil(headerAdvance(gf.metrics) + 1) + 16);
  const offsets = useMemo(() => columnOffsets(columns.map((c) => ("width" in c ? c.width : 0))), [columns]);
  const viewportWidth = useRef(0);
  const live = useRef({ offsets, marker: markerWidth, store: visibleColumns, rs, font: gf.key, rows: totalRows, rowPx: gf.metrics.row });
  live.current = { offsets, marker: markerWidth, store: visibleColumns, rs, font: gf.key, rows: totalRows, rowPx: gf.metrics.row };
  // A grid shown again after a font change while it was hidden starts on its column at the refitted widths: worked out
  // in the first render, because Glide applies scrollOffsetX only once its scroller has a size (after our frames), and
  // the scroll it then makes would otherwise be taken for the user's.
  const startX = useRef<number | null>(null);
  if (startX.current === null) startX.current = keepLeftColumn(memory, gf.key, offsets) ?? memory.x;
  /** A restore waits for the next frame: widths that change again before it must not drop it. */
  const restoring = useRef(false);
  // A new grid font refits the columns: the column at the left edge stays there (next frame, as the row is kept above).
  useLayoutEffect(() => {
    let x = keepLeftColumn(memory, gf.key, offsets);
    if (x === null && restoring.current && memory.left) x = memory.x = leftColumnX(memory.left, offsets);
    if (x === null) {
      // The same font, other widths (a batch widened a number column, a user resize): the left edge is over another
      // column now, which a later font change must bring back.
      if (memory.left) memory.left = { ...leftColumn(memory.x, offsets), font: gf.key };
      // Nothing to restore here: a restore whose frame was cancelled (a result set swapped into this grid before it
      // ran) must not make a later same-font width change scroll instead of only remembering.
      restoring.current = false;
      return;
    }
    const to = x;
    restoring.current = true;
    const frame = requestAnimationFrame(() => {
      restoring.current = false;
      const el = box.current?.querySelector<HTMLElement>(".dvn-scroller");
      if (el && el.scrollLeft !== to) el.scrollLeft = to;
    });
    return () => cancelAnimationFrame(frame);
  }, [memory, gf.key, offsets]);
  // Ctrl+wheel: the grid font one size larger or smaller (src/app/fontWheel.ts), before Glide sees the wheel.
  useEffect(() => (box.current ? installFontWheel(box.current, "grid") : undefined), []);
  /** The readout from the last region: on scroll, and again when widths or the viewport change under it. */
  const publishVisible = useCallback(() => {
    const r = region.current;
    const { store, offsets: off, marker, rs: owner } = live.current;
    if (!store || !r) return;
    const { first, last } = fullyVisibleColumns(r, r.tx, off, viewportWidth.current - marker);
    store.set({ owner, first, last });
  }, []);
  /** Go to column's landing band (columnFlash.ts), while it shows: it follows the column when the grid scrolls. */
  const flash = useRef<ColumnFlash | null>(null);
  const flashFrame = useRef(0);
  const placeFlash = useCallback(() => {
    if (flashFrame.current || !flash.current) return;
    // Next frame: Glide has drawn the new scroll position by then, so its bounds are the ones on screen.
    flashFrame.current = requestAnimationFrame(() => {
      flashFrame.current = 0;
      flash.current?.reposition();
    });
  }, []);
  useEffect(() => () => {
    cancelAnimationFrame(flashFrame.current);
    flash.current?.stop();
    flash.current = null;
  }, []);
  const onVisibleRegionChanged = useCallback((r: { x: number; y: number; width: number; height: number }, tx: number) => {
    region.current = { x: r.x, y: r.y, width: r.width, height: r.height, tx };
    publishVisible();
    placeFlash();
  }, [publishVisible, placeFlash]);
  // Widths changed (first batch fitted, a number grew, a user resize): the same region shows other columns.
  useEffect(publishVisible, [offsets, markerWidth, visibleColumns, publishVisible]);
  // Columns move without a scroll too (a batch widens a number column, the row numbers grow a digit, a user resize, a
  // new grid font): a band that shows moves with them.
  useEffect(placeFlash, [offsets, markerWidth, gf, placeFlash]);
  // The panel's store outlives this grid (a hidden tab unmounts only its grids): leave nothing that holds this result set.
  useEffect(() => {
    if (!visibleColumns) return;
    return () => visibleColumns.release(rs);
  }, [visibleColumns, rs]);
  useLayoutEffect(() => {
    const scroller = box.current?.querySelector<HTMLElement>(".dvn-scroller");
    if (!scroller) return;
    viewportWidth.current = scroller.clientWidth;
    if (typeof ResizeObserver === "undefined") return;
    const ro = new ResizeObserver(() => {
      viewportWidth.current = scroller.clientWidth;
      publishVisible();
      // A panel resize moves the grid's edges under a band that shows (placeFlash returns at once when none does).
      placeFlash();
    });
    ro.observe(scroller);
    return () => ro.disconnect();
  }, [publishVisible, placeFlash]);

  /**
   * The rows and columns that Copy takes: whole columns, else whole rows, else the range (Glide's Ctrl+C takes the range
   * first: `rangeFirst`). Null when there are none.
   */
  const selectedArea = (rangeFirst = false): { rows: number[]; cols: number[] } | null => {
    const rows: number[] = [];
    const cols: number[] = [];
    const range = rangeFirst && selection.current;
    if (selection.columns.length && !range) {
      for (let y = 0; y < totalRows; y++) rows.push(y);
      for (const x of selection.columns) if (x < rs.columns.length) cols.push(x);
    } else if (selection.rows.length && !range) {
      for (const y of selection.rows) if (y < totalRows) rows.push(y);
      rs.columns.forEach((_, i) => cols.push(i));
    } else if (selection.current) {
      const r = selection.current.range;
      for (let y = r.y; y < r.y + r.height; y++) if (y < totalRows) rows.push(y);
      for (let x = r.x; x < r.x + r.width; x++) if (x < rs.columns.length) cols.push(x);
    }
    return rows.length && cols.length ? { rows, cols } : null;
  };

  /** Why these cells cannot be copied at once ({@link MAX_COPY_CHARS}), and the note a copy of them needs: how many it has only the start of. */
  const copyCheck = ({ rows, cols }: { rows: number[]; cols: number[] }): { refused?: string; note?: string } => {
    const binary = cols.filter((c) => rs.columns[c].kind === "binary");
    const flagged = cols.filter((c) => rs.columns[c].flagField != null);
    if (!values && !binary.length && !flagged.length) return {};
    let chars = 0, cut = 0, unread = 0;
    for (const r of rows) {
      const ref = values ? refAt(r) : null;
      // A row as the server sent it: the sidecar's limits bound its texts, so only its binary values are counted.
      for (const c of !ref || values!.isUntouched(ref) ? binary : cols)
        chars += ref ? values!.copySize(ref, rs.columns[c].ordinal) : 2 * rs.binaryLengthPhysical(rs.physicalRow(r), c);
      if (chars > MAX_COPY_CHARS)
        return { refused: `The selected values are too large to copy at once (more than 64 million characters). Select fewer cells.` };
      for (const c of flagged) if (cutAt(r, c)) cut++;
      if (ref?.kind === "existing" && ref.row >= rs.rowCount) for (const c of cols) if (values!.cell(ref, rs.columns[c].ordinal).unknown) unread++;
    }
    const notes = [cut ? `${cut === 1 ? "1 value is" : `${cut.toLocaleString("en-US")} values are`} copied only in part: the grid holds ${cut === 1 ? "its" : "their"} start. Open a cell to read its full value.` : "",
      unread ? `${unread === 1 ? "1 value that the server made is" : `${unread.toLocaleString("en-US")} values that the server made are`} copied as NULL: the grid did not read ${unread === 1 ? "it" : "them"}. Run the query again to see ${unread === 1 ? "it" : "them"}.` : "",
    ].filter(Boolean);
    return notes.length ? { note: notes.join(" ") } : {};
  };

  /**
   * Ctrl+C and Ctrl+X are Glide's own, on the window, for the grid that has the focus (whatever the event's target: Chromium
   * sends it to text selected elsewhere on the page). This runs before Glide's: too much is stopped here, a part is named.
   */
  const beforeCopy = useRef<(e: Event) => void>(() => {});
  beforeCopy.current = (e) => {
    if (!box.current?.contains(document.activeElement) || textBoxFocused()) return;
    const area = selectedArea(true);
    const { refused, note } = area ? copyCheck(area) : {};
    if (refused) {
      e.preventDefault();
      e.stopImmediatePropagation();
      toast("error", refused);
    } else if (note) toast("warn", note);
  };
  useEffect(() => {
    const run = (e: Event) => beforeCopy.current(e);
    window.addEventListener("copy", run, true);
    window.addEventListener("cut", run, true);
    return () => {
      window.removeEventListener("copy", run, true);
      window.removeEventListener("cut", run, true);
    };
  }, []);

  const nothingChosen = !selection.current && !selection.columns.length && !selection.rows.length;
  /**
   * After a focus with nothing chosen: the cursor on the first cell wholly in sight, `cover` px of the rows' top left out.
   * Glide's own goes to the first row in part hidden and to the first column, where a sideways scroll takes no typing.
   */
  const putCursor = (cover: number): boolean => {
    const g = ref.current, at = region.current;
    const head = g?.getBounds(0, -1);
    if (!g || !head) return false;
    if (!at || !totalRows || !rs.columns.length) return true;
    const edge = head.y + head.height;
    const col = Math.min(at.tx < 0 && at.width > 1 ? at.x + 1 : at.x, rs.columns.length - 1);
    let row = Math.min(at.y, totalRows - 1);
    if ((box.current?.querySelector(".dvn-scroller")?.scrollTop ?? 0) > 0)
      for (let b = g.getBounds(col, row); b && b.y < edge + cover && row < totalRows - 1; b = g.getBounds(col, row)) row++;
    const next: GridSelection = { columns: CompactSelection.empty(), rows: CompactSelection.empty(), current: { cell: [col, row], range: { x: col, y: row, width: 1, height: 1 }, rangeStack: [] } };
    memory.autoCursor = next;
    setSelection(next);
    return true;
  };
  const handle: ResultGridHandle = {
    setNull: () => setNull("menu"),
    copyNote() {
      const area = isAuto() ? null : selectedArea();
      return area ? copyCheck(area).note : undefined;
    },
    copySelection(formatOrHeaders = false) {
      const mode: CopyFormat =
        typeof formatOrHeaders === "boolean"
          ? (formatOrHeaders ? "headers" : "plain")
          : formatOrHeaders;
      if (isAuto()) return null; // nobody chose that cell (Ctrl+C in the grid still copies the cell under the cursor)
      const sel = selection;
      const cellCount = sel.columns.length ? totalRows * sel.columns.length
        : sel.rows.length ? sel.rows.length * rs.columns.length
        : sel.current ? sel.current.range.width * sel.current.range.height : 0;
      if ((mode === "in" || mode === "markdown") && cellCount > 50_000)
        throw new Error("Copy as IN/Markdown supports up to 50,000 cells. Select fewer cells or export the result.");
      const area = selectedArea();
      if (!area) return null;
      const { rows, cols } = area;
      const { refused } = mode === "in" ? {} : copyCheck(area);
      if (refused) throw new Error(refused);

      if (mode === "in") {
        if (dialectOf(engine) === "cql") return cqlIn(rs, rows, cols);
        const vals: string[] = [];
        for (const r of rows) {
          for (const c of cols) {
            // A dynamically typed cell follows its own class: without column affinity SQLite holds 1 and '1' unequal.
            const cls = classAt(r, c);
            if (rs.columns[c].kind === "binary" || cls === StorageClass.Blob) throw new Error("IN clauses cannot copy binary cells. Use Copy instead.");
            if (cutAt(r, c)) throw new Error(CUT_IN_LIST);
            const val = textAt(r, c);
            if (val === null) {
              vals.push("NULL");
            } else if ((rs.columns[c].kind === "number" || isNumberClass(cls)) && Number.isFinite(Number(val)) && val.trim() !== "") {
              vals.push(val);
            } else {
              vals.push(DIALECTS[dialectOf(engine)].stringLiteral(val));
            }
          }
        }
        return `IN (${vals.join(", ")})`;
      }

      if (mode === "markdown") {
        const header = `| ${cols.map((c) => rs.columns[c].name.replace(/\|/g, "\\|")).join(" | ")} |`;
        const div = `| ${cols.map(() => "---").join(" | ")} |`;
        const body = rows.map((r) => {
          const cells = cols.map((c) => {
            const v = textAt(r, c) ?? "NULL";
            return v.replace(/\|/g, "\\|").replace(/\r?\n/g, " ");
          });
          return `| ${cells.join(" | ")} |`;
        });
        return [header, div, ...body].join("\n");
      }

      if (!values && mode === "plain") return rs.copyText(rows, cols, false);
      if (!values && mode === "headers") return rs.copyText(rows, cols, true);

      const lines: string[] = [];
      if (mode === "headers") lines.push(cols.map((c) => rs.columns[c].name).join("\t"));
      for (const r of rows) lines.push(cols.map((c) => textAt(r, c) ?? "NULL").join("\t"));
      return lines.join("\n");
    },
    selectedRefs: () => (isAuto() ? [] : selectedRows().map(refAt)),
    revealRow,
    goToColumn(col) {
      if (col < 0 || col >= rs.columns.length) return;
      const row = Math.min(selection.current?.cell[1] ?? region.current?.y ?? 0, Math.max(0, totalRows - 1));
      if (totalRows > 0) ref.current?.scrollTo(col, row);
      else {
        // No rows (or a filter hides them all): Glide's scrollTo reads row 0's bounds and returns, so scroll by the
        // summed column offsets, the column's nearer edge onto the view's edge (as Glide's scrollTo does).
        const scroller = box.current?.querySelector<HTMLElement>(".dvn-scroller");
        const off = live.current.offsets;
        if (scroller) {
          const view = scroller.clientWidth - live.current.marker;
          const x = scroller.scrollLeft;
          if (off[col] < x) scroller.scrollLeft = off[col];
          else if (off[col + 1] > x + view) scroller.scrollLeft = Math.max(0, Math.min(off[col], off[col + 1] - view));
        }
      }
      // A band pulses over the column so the eye finds where the jump landed (header and rows, then fades out).
      flash.current?.stop();
      const band: ColumnFlash = startColumnFlash(() => {
        const g = ref.current;
        if (!g) return null;
        // The column's x from live DOM values: getBounds() with no cell reads the canvas and the scroller's scrollLeft
        // now, while a cell's bounds use Glide's React state, which renders a task after the scroll event (a band
        // placed from it trailed the last scroll step). The header's own bounds give its top, height and the scale.
        const area = g.getBounds(), head = g.getBounds(col, -1), off = live.current.offsets;
        const w = off[col + 1] - off[col];
        const scroller = box.current?.querySelector<HTMLElement>(".dvn-scroller");
        if (!area || !head || !scroller || !(w > 0) || !(scroller.scrollWidth > 0)) return null;
        // CSS px per grid px, the ratio Glide's own getBounds() uses (its width is scrollWidth × scale). Never from a
        // cell's bounds: Glide makes every cell 1 px wider than its column, which drifted the band (marker + offset) / w
        // px right, a whole column past the 150th.
        const scale = area.width / scroller.scrollWidth;
        const x = area.x + (live.current.marker + off[col]) * scale;
        // Inside the scroller's client area (never over its scrollbars), right of the row numbers (bounds of column
        // -1), down to the last row: the content's top (area.y, live scrollTop) plus the header and the rows' height
        // (the scroll area's own height is never less than the view's, so it would take in the empty space under a
        // few rows).
        const view = scroller.getBoundingClientRect();
        const marker = g.getBounds(-1, -1);
        const { rows, rowPx } = live.current;
        return columnFlashRect({ x, y: head.y, width: w * scale, height: head.height }, {
          left: view.left,
          right: view.left + scroller.clientWidth * scale,
          bottom: Math.min(view.top + scroller.clientHeight * scale, area.y + head.height + rows * rowPx * scale),
        }, marker ? marker.x + live.current.marker * scale : view.left);
      }, col, () => {
        // Ended on its own: let it go (and its closure over this render), so scrolling no longer schedules frames.
        if (flash.current === band) flash.current = null;
      }, { host: box.current ?? undefined, calm: useSettings.getState().reducedDecorations });
      flash.current = band;
      placeFlash();
      // The focus first: Glide answers it with a cursor of its own when nothing is selected, which would replace this one.
      ref.current?.focus?.();
      if (totalRows > 0) {
        setSelection((s) => ({
          columns: s.columns,
          // Whole rows stay selected only while the cursor stays on its row: elsewhere Copy or Ctrl+Delete would act
          // on rows away from the cursor the user just moved.
          rows: s.current?.cell[1] === row ? s.rows : CompactSelection.empty(),
          current: { cell: [col, row], range: { x: col, y: row, width: 1, height: 1 }, rangeStack: [] },
        }));
      }
    },
    focus() {
      pressAt.current = null;
      ref.current?.focus?.();
      if (nothingChosen) putCursor(0);
    },
    startEdit(cover) {
      const g = ref.current;
      pressAt.current = null;
      g?.focus?.();
      if (nothingChosen || isAuto()) return putCursor(cover);
      const head = g?.getBounds(0, -1);
      if (!g || !head) return false;
      const edge = head.y + head.height;
      const covered = (col: number, row: number) => {
        const b = g.getBounds(col, row);
        return !!b && b.y + b.height > edge && b.y < edge + cover;
      };
      const cell = selection.current?.cell;
      return !cell || !covered(cell[0], cell[1]);
    },
  };
  ownHandle.current = handle;
  if (handleRef) handleRef.current = handle;
  // The panel outlives the grid (a hidden tab unmounts only its grids, N-W1): a handle left in its ref keeps this result
  // set alive through every closure above, so the result budget's release freed nothing (stress 2026-12-01: six 1M-row
  // tabs, five released, renderer still 2.26 GB). Cleared only while it is still this grid's: a grid shown in its place
  // (a new key) set its own during render, before this cleanup runs.
  useEffect(() => {
    if (handleRef) handleRef.current = ownHandle.current;
    return () => {
      if (handleRef && handleRef.current === ownHandle.current) handleRef.current = null;
    };
  }, [handleRef]);

  useEffect(() => {
    if (!onStatsChange) return;
    onStatsChange(selectionStats(selection, totalRows, rs.columns.map((c) => c.kind), textAt));
  }, [selection, totalRows, rs.columns.length, textAt, onStatsChange]);

  const onItemHovered = (e: GridMouseEventArgs) => {
    if (e.kind === "header") {
      const c = rs.columns[e.location[0]];
      setTip(c ? { text: describe(c, staging), x: e.bounds.x + 4, y: e.bounds.y + e.bounds.height + 4 } : null);
      return;
    }
    if (e.kind === "cell") {
      // A number too wide for its column shows "###": its tooltip holds the value (a validation error still wins).
      const [col, row] = e.location;
      // The row-number column reports column -1: only a real cell is read.
      const shown = row >= 0 && row < totalRows && col >= 0 && col < rs.columns.length ? getCellContent([col, row]) : null;
      const err = staging && shown ? staging.errorFor(refAt(row), rs.columns[col].ordinal) : undefined;
      if (!err && shown?.kind === GridCellKind.Text && shown.contentAlign === "right" && shown.data !== ""
        && advances(shown.displayData) * cellAdvance(gf.metrics) > e.bounds.width - 2 * gf.metrics.padding) {
        setTip({ text: shown.displayData, x: e.bounds.x + 4, y: e.bounds.y + e.bounds.height + 4 });
        return;
      }
    }
    if (staging && e.kind === "cell") {
      const [col, row] = e.location;
      const c = rs.columns[col];
      const ref = row < totalRows ? refAt(row) : undefined;
      if (c && ref) {
        const err = staging.errorFor(ref, c.ordinal);
        const cell = staging.cell(ref, c.ordinal, true);
        const was = ref.kind === "existing" && cell.staged ? staging.original(ref.row, c.ordinal, true) : undefined;
        const text = err ?? (was !== undefined ? `Was: ${was == null ? "NULL" : brief(was)}` : undefined);
        setTip(text ? { text, x: e.bounds.x + 4, y: e.bounds.y + e.bounds.height + 4 } : null);
        return;
      }
    }
    setTip(null);
  };

  // The grid's name for screen readers (L32): which result set and how many rows. It changes with a batch or a filter,
  // which re-render this grid anyway, never with a scroll (the visible region goes to refs, never to state).
  const added = values?.writtenRows.added ?? 0;
  const rowsText = `${rs.visibleRows.toLocaleString("en-US")}${rs.visibleRows !== rs.rowCount ? ` of ${rs.rowCount.toLocaleString("en-US")}` : ""} ${rs.rowCount === 1 ? "row" : "rows"}${rs.complete ? "" : " so far"}${added ? `, ${added.toLocaleString("en-US")} added by Apply` : ""}`;
  return (
    <>
    <div
      ref={box}
      role="group"
      aria-label={`Results: result set ${rs.index + 1}, ${rowsText}`}
      // Relative and its own stacking context: Go to column's band is placed in it, under the app's flyouts and dialogs.
      className="q-grid-box relative isolate h-full w-full"
      data-q-grid-edit={staging ? "" : undefined}
      // The font string and row height drawn with (the UI smoke test reads them after a font change).
      data-q-grid-font={cellFont(gf.stack, gf.metrics)}
      data-q-grid-row={gf.metrics.row}
      onScrollCapture={(event) => {
        const el = event.target as HTMLElement;
        // Ignore editor overlays; remember the grid's scroll viewport only.
        if (!el.classList.contains("dvn-scroller")) return;
        // Where the left edge is, by column (a binary search over the summed widths; no render), only when it moved.
        if (el.scrollLeft !== memory.x || !memory.left) memory.left = { ...leftColumn(el.scrollLeft, live.current.offsets), font: live.current.font };
        memory.x = el.scrollLeft;
        memory.y = el.scrollTop;
      }}
      onKeyDownCapture={(e) => void (onMenuKey(e) || onEditorKey(e))}
      // Glide gives its handlers the cell, not the point: it is noted here, before them.
      onContextMenuCapture={(e) => {
        menuAt.current = { x: e.clientX, y: e.clientY };
        if (!menuKey.current) return;
        menuKey.current = false;
        e.preventDefault();
        e.stopPropagation();
      }}
      onMouseDownCapture={onPress}
      onTouchStartCapture={onPress}
    >
    <DataEditor
      ref={ref}
      scrollOffsetX={startX.current}
      scrollOffsetY={initialScroll.y}
      columns={columns}
      rows={totalRows}
      getCellContent={getCellContent}
      getCellsForSelection={true}
      // Keyed by the column's id (its model index), never its view position, so hiding or moving columns keeps widths.
      onColumnResizeEnd={() => void (resizing.current = false)}
      onColumnResize={(col, w, i) => {
        const id = col.id ?? String(i);
        // After the press it is Glide's double click on a resize edge, which fits the column to its values up to
        // `maxColumnWidth`: one wide column raises that for all, so the column's own limit is applied here.
        const width = resizing.current ? w : Math.min(w, Math.max(MAX_DRAG_WIDTH, memory.auto?.px[id] ?? fallbackWidth(rs.columns[Number(id)], gf.metrics)));
        setWidths((s) => ({ ...s, [id]: width }));
      }}
      // Columns are fitted down to 48 px (28 in Compact): Glide's default 50 would snap one to 50 on the first resize move.
      minColumnWidth={minWidth(gf.metrics)}
      // Glide's default 500 would snap a wider fitted column (a 64-character name at a large font, a wide number) to
      // 500 on the first resize move: the cap is never below the widest fitted width.
      maxColumnWidth={maxColumnWidth}
      onHeaderClicked={onHeaderClicked}
      onHeaderMenuClick={onHeaderMenuClick}
      onHeaderContextMenu={onHeaderContextMenu}
      onCellContextMenu={onCellContextMenu}
      onCellActivated={activate}
      onCellClicked={onCellClicked}
      onCellEdited={staging ? onCellEdited : undefined}
      onPaste={staging ? onPaste : undefined}
      fillHandle={!!staging}
      allowedFillDirections="orthogonal"
      onFillPattern={staging ? onFillPattern : undefined}
      onDelete={staging ? () => false : undefined}
      onKeyDown={staging ? onKeyDown : undefined}
      drawCell={values ? drawCell : drawFitted}
      drawHeader={drawHeader}
      gridSelection={selection}
      onGridSelectionChange={onSelectionChange}
      // Clicking a row number selects the whole row; Ctrl/Shift+click adds rows or a range.
      rowMarkers={{ kind: "clickable-number", width: markerWidth, theme: markerTheme }}
      onVisibleRegionChanged={onVisibleRegionChanged}
      smoothScrollX
      smoothScrollY
      overscrollX={0}
      rowHeight={gf.metrics.row}
      headerHeight={gf.metrics.headerRow}
      width="100%"
      height="100%"
      theme={theme}
      keybindings={{ search: true, copy: true, selectAll: true, paste: !!staging }}
      verticalBorder={(c) => c > 0}
      fixedShadowX={false}
      headerIcons={headerIcons}
      onItemHovered={onItemHovered}
      onMouseMove={(e) => e.kind !== "header" && e.kind !== "cell" && tip && setTip(null)}
    />
    {tip && <HeaderTip {...tip} />}
    </div>
    {/* Beside the box: a press or key in the menu is not one in the grid. */}
    {menu && (
      <DropMenu
        anchor={canvas}
        at={menu}
        label={menu.col === undefined ? "Selected cells" : "Column"}
        header={menu.col === undefined ? undefined : <span className="max-w-[320px] truncate">{rs.columns[menu.col]?.name || "(no name)"}</span>}
        items={menuItems(menu.col)}
        onClose={() => setMenu(null)}
      />
    )}
    </>
  );
}

const noSubscribe = () => () => {};
const zero = () => 0;

/** A text box has the keys (the grid's cell editor, its search box): Backspace and Delete are its own there. */
function textBoxFocused() {
  const el = document.activeElement;
  return el instanceof HTMLTextAreaElement || el instanceof HTMLInputElement || (el instanceof HTMLElement && el.isContentEditable);
}

/** Portaled: dockview's `contain: layout` re-anchors fixed children to the dock (offset by the explorer and tab strip) and clips them. */
function HeaderTip({ text, x, y }: { text: string; x: number; y: number }) {
  const box = useRef<HTMLDivElement>(null);
  const [left, setLeft] = useState(x);
  useLayoutEffect(() => setLeft(clampLeft(x, box.current?.offsetWidth ?? 0, window.innerWidth)), [x, text]);
  return createPortal(
    <div ref={box} role="tooltip" className="fixed z-50 pointer-events-none px-2 py-1 rounded border border-line bg-panel text-[11px] text-fg shadow-lg q-mono whitespace-nowrap" style={{ left, top: y }}>
      {text}
    </div>,
    document.body,
  );
}
