// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { act, cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { Binary, Bool, Decimal, Float64, Int32, Int64, Utf8 } from "apache-arrow";
import { forwardRef, Profiler, useImperativeHandle } from "react";
import { createPortal } from "react-dom";

const { latest, scrollTo, focusGrid, getBounds, rpc } = vi.hoisted(() => ({ latest: { props: null as any, renders: 0, overlay: undefined as any }, scrollTo: vi.fn(), focusGrid: vi.fn(), getBounds: vi.fn(), rpc: vi.fn() }));

vi.mock("@glideapps/glide-data-grid", async (orig) => {
  const actual = await orig<typeof import("@glideapps/glide-data-grid")>();
  return {
    ...actual,
    DataEditor: forwardRef(function FakeEditor(props: unknown, ref) {
      latest.props = props;
      latest.renders++;
      useImperativeHandle(ref, () => ({ scrollTo, focus: focusGrid, getBounds }) as never);
      return <div className="dvn-scroller" data-testid="scroll"><canvas data-testid="glide" />{latest.overlay}</div>;
    }),
  };
});
vi.mock("@glideapps/glide-data-grid/dist/index.css", () => ({}));
vi.mock("../../ipc/client", () => ({ rpc }));

import { CompactSelection, GridCellKind } from "@glideapps/glide-data-grid";
import { useUi } from "../../store/ui";
import { ArrowResultSet } from "../model";
import { GridStaging } from "../staging";
import { ResultGrid, SCAN_CHUNK, compactArrow, SLICE_MS, SLICE_ROWS, advances, drawFitted, drawHeaderTitle, fitMiddle, readableOn, fitText, fitWidth, gridTheme, tint, keepLeftColumn, keepTopRow, leftColumn, NULL_CHIP_PAD, NUMBER_OVERFLOW, type ResultGridHandle } from "../ResultGrid";
import { defaultSettings, useSettings } from "../../store/settings";
import { cellFont, DEFAULT_GRID_FONT, gridFontOf, useGridFont } from "../gridScale";
import { gridMetrics, MONO_FALLBACK, type GridMetrics } from "../../theme/fonts";
import { decimalData, dynamicColumn, editInfo, makeBatch } from "./fixtures";
import { EngineValues } from "../../ipc/contract";
import { columnDetail, columnOffsets, createVisibleColumns, fullyVisibleColumns, matchColumns, readoutText } from "../goToColumn";
import { ColumnReadout } from "../GoToColumnBox";
import { MAX_FILL_CELLS } from "../fill";
import { peekGridView } from "../gridMemory";
import { selectedColumns } from "../ResultGrid";

function build(): ArrowResultSet {
  const rs = new ArrowResultSet(0);
  rs.append(
    makeBatch([
      { name: "id", type: new Int32(), values: [1, 2, 3], meta: { "q:pk": "1", "q:typeName": "int", "q:ordinal": "0", "q:nullable": "0" } },
      { name: "name", type: new Utf8(), values: ["one", "two\nlines", "x".repeat(400)], meta: { "q:typeName": "nvarchar", "q:ordinal": "1", "q:fk": "dbo.cust.id", "q:nullable": "1" } },
      { name: "name__truncated", type: new Bool(), values: [false, false, true], meta: { "q:hidden": "1" } },
      { name: "qty", type: new Int32(), values: [10, null, 30], meta: { "q:typeName": "int", "q:ordinal": "2", "q:source": "dbo.orders.qty", "q:pk": "1", "q:fk": "dbo.p.id" } },
      { name: "doc", type: new Utf8(), values: ["{}", "{\"a\":1}", null], meta: { "q:typeName": "json", "q:ordinal": "3" } },
    ]),
  );
  rs.finish(false);
  return rs;
}

function editFor() {
  const base = editInfo();
  return editInfo({
    columns: [
      ...base.columns,
      { ordinal: 3, column: "doc", type: "json", nullable: true, hasDefault: false, generated: false, locked: false, lockReason: null, comparable: false, key: false },
    ],
  });
}

const P = () => latest.props;
const cell = (col: number, row: number) => P().getCellContent([col, row]);
const handle = () => {
  const ref = { current: null as ResultGridHandle | null };
  return ref;
};

/** The default grid font's sizes (12 px, comfortable): what every grid draws with unless a test sets another font. */
const M = DEFAULT_GRID_FONT.metrics;
/**
 * Header mark widths at those sizes (12 px: 11 px header, 14 px signs, a 2 px gap; pinned as numbers, not ResultGrid's
 * formula): one sign (key or link) and its gap, both signs, and "?" (whole pixels).
 */
const LEAD = 16, LEAD_PF = 30, NULLABLE = 8;
/**
 * A header sized to `n` characters of name (whole pixels, rounded up, + 1 px) with `marks` px of key / link / ? marks, the
 * left padding and Glide's 30 px menu slot (the sort arrow's place, always kept).
 */
const labelPx = (n: number, marks = 0, m: GridMetrics = M) => Math.ceil(n * m.headerAdvance) + 1 + marks + m.padding + 30;
/** Grid font metrics at a size and density. */
const metricsAt = (gridFontSize: number, gridRowDensity = "comfortable", gridFontWeight = "400") => gridMetrics({ gridFontSize, gridFontWeight, gridRowDensity });
/** Publishes a grid font, as src/app/fontEffects.ts does once the font has loaded. */
const setGridFont = (m: GridMetrics, stack = MONO_FALLBACK, italic = true) => act(() => useGridFont.setState(gridFontOf(stack, m, italic), true));

/** One stroked path: its ink, line width and the path calls (moveTo / lineTo x, y; arc x, y, r, start, end, anticlockwise). */
type Stroke = { color: string; width: number; cap: string; join: string; ops: (string | number | boolean)[][] };
/**
 * A canvas that records every fillText with the ink and font it was drawn in (monospace, 7 px per character), and every
 * stroked path (the header's key and link signs).
 */
function headerCtx() {
  const texts: { text: string; x: number; fill: string; font: string }[] = [];
  const strokes: Stroke[] = [];
  /** "clip" and "stroke" in the order they happened. */
  const events: string[] = [];
  let path: Stroke["ops"] = [];
  const ctx = {
    font: "", fillStyle: "", strokeStyle: "", lineWidth: 0, lineCap: "butt", lineJoin: "miter", textAlign: "start", textBaseline: "middle", globalAlpha: 1,
    save: vi.fn(), restore: vi.fn(), beginPath: vi.fn(() => { path = []; }), closePath: vi.fn(),
    moveTo: vi.fn((x: number, y: number) => path.push(["moveTo", x, y])), lineTo: vi.fn((x: number, y: number) => path.push(["lineTo", x, y])),
    arc: vi.fn((x: number, y: number, r: number, a: number, b: number, ccw?: boolean) => path.push(["arc", x, y, r, a, b, !!ccw])),
    arcTo: vi.fn(), fill: vi.fn(), stroke: vi.fn(() => { events.push("stroke"); strokes.push({ color: ctx.strokeStyle, width: ctx.lineWidth, cap: ctx.lineCap, join: ctx.lineJoin, ops: [...path] }); }),
    rect: vi.fn(), clip: vi.fn(() => events.push("clip")),
    measureText: vi.fn((t: string) => ({ width: t.length * 7, actualBoundingBoxAscent: 8, actualBoundingBoxDescent: 2 })),
    fillText: vi.fn((text: string, x: number) => texts.push({ text, x, fill: ctx.fillStyle, font: ctx.font })),
  };
  return { ctx, texts, strokes, events };
}
/**
 * The header signs in recorded strokes: a key strokes one whole circle (centre 7.5 units in from the box's left edge), a
 * link two half circles (its first move 9.5 units in). `x` is the sign's box left edge, `size` its box.
 */
const signsOf = (strokes: Stroke[], size = M.mark) => strokes.map((s) => {
  const u = size / 24;
  const arcs = s.ops.filter((o) => o[0] === "arc");
  return arcs.length === 1
    ? { sign: "key", color: s.color, x: (arcs[0][1] as number) - 7.5 * u }
    : { sign: "link", color: s.color, x: (s.ops[0][1] as number) - 9.5 * u };
});
/** A header theme with its own font string (the advance cache is per font). */
const headerTheme = (font: string) => ({
  accentColor: "#2563eb", textHeaderSelected: "#ffffff", textHeader: "#1e293b", cellHorizontalPadding: 8, fontFamily: "mono",
  headerFontStyle: "600 10px", headerFontFull: `600 10px ${font}`,
});

beforeEach(() => {
  vi.clearAllMocks();
  useGridFont.setState(DEFAULT_GRID_FONT, true);
  useUi.setState({ dialogs: [] });
  document.documentElement.style.setProperty("--q-null", "#999");
  document.documentElement.style.setProperty("--q-warn", "#f59e0b");
  document.documentElement.style.setProperty("--q-ok", "rgb(10, 200, 10)");
  document.documentElement.style.setProperty("--q-err", "#f00");
});
// Spies on rAF / performance.now / model methods must not leak into later tests (a -t run would differ from a full one).
afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});

describe("tint / gridTheme", () => {
  it("converts #rgb, #rrggbb and rgb() colors; passes unknown through", () => {
    expect(tint("#fff", 0.5)).toBe("rgba(255, 255, 255, 0.5)");
    expect(tint("#102030", 0.1)).toBe("rgba(16, 32, 48, 0.1)");
    expect(tint("rgb(1, 2, 3)", 0.2)).toBe("rgba(1, 2, 3, 0.2)");
    expect(tint("rgba(4 5 6 / 1)", 0.3)).toBe("rgba(4, 5, 6, 0.3)");
    expect(tint("var(--x)", 0.3)).toBe("var(--x)");
  });
  it("builds a theme with the fonts and the CSS variable values", () => {
    document.documentElement.style.setProperty("--q-accent", "#123456");
    const t = gridTheme();
    expect(t.accentColor).toBe("#123456");
    expect(t.fontFamily).toBe(MONO_FALLBACK);
    expect(t.fontFamily?.startsWith('"Cascadia Mono Variable"')).toBe(true);
    expect(t.cellHorizontalPadding).toBe(8);
  });
  it("labels the accent fill (a selected column's header) in the theme's --q-accent-fg; white when a theme sets none", () => {
    const s = document.documentElement.style;
    s.setProperty("--q-accent", "#dbb970"); // Cortado: a light accent with a dark label
    s.setProperty("--q-accent-fg", "#1f160f");
    expect(gridTheme()).toMatchObject({ accentFg: "#1f160f", textHeaderSelected: "#1f160f" });
    s.removeProperty("--q-accent-fg");
    expect(gridTheme()).toMatchObject({ accentFg: "#ffffff", textHeaderSelected: "#ffffff" });
  });
  it("labels a selected header in --q-accent-fg or --q-bg, whichever reads better on the accent (C8)", () => {
    const s = document.documentElement.style;
    // Querithm Dark: white on #60a5fa is 2.54:1; the canvas color reads far better.
    s.setProperty("--q-accent", "#60a5fa");
    s.setProperty("--q-accent-fg", "#ffffff");
    s.setProperty("--q-bg", "#0f1117");
    expect(gridTheme()).toMatchObject({ accentFg: "#ffffff", textHeaderSelected: "#0f1117" });
    // Cortado: the theme's dark label beats its dark-brown canvas.
    s.setProperty("--q-accent", "#dbb970");
    s.setProperty("--q-accent-fg", "#1f160f");
    s.setProperty("--q-bg", "#221a13");
    expect(gridTheme().textHeaderSelected).toBe("#1f160f");
    // Light: white on a dark accent stays.
    s.setProperty("--q-accent", "#2252cd");
    s.setProperty("--q-accent-fg", "#ffffff");
    s.setProperty("--q-bg", "#ffffff");
    expect(gridTheme().textHeaderSelected).toBe("#ffffff");
    s.removeProperty("--q-bg");
    s.removeProperty("--q-accent-fg");
  });
  it("readableOn: the preferred ink when it reads at 4.5:1 on every background, else the fallback that reads best", () => {
    // Querithm Light: --q-null #a16207 is 3.92:1 on --q-hover #e1e6ec; --q-muted #59636e reads.
    expect(readableOn("#a16207", ["#59636e"], ["#f6f8fa", "#e1e6ec", "#eaeef2"])).toBe("#59636e");
    expect(readableOn("#a16207", ["#59636e"], ["#ffffff"])).toBe("#a16207");
    expect(readableOn("var(--x)", ["#59636e"], ["#ffffff"])).toBe("#59636e");
    expect(readableOn("#a16207", ["#59636e"], ["rgba(0, 0, 0, 0.1)"])).toBe("#a16207"); // not hex: not judged
  });
  it("tints search hits from --q-warn at --q-mark-dim-alpha (25 % when unset)", () => {
    const s = document.documentElement.style;
    s.setProperty("--q-warn", "#805000");
    s.setProperty("--q-mark-dim-alpha", "30%");
    expect(gridTheme().bgSearchResult).toBe("rgba(128, 80, 0, 0.3)");
    s.removeProperty("--q-mark-dim-alpha");
    expect(gridTheme().bgSearchResult).toBe("rgba(128, 80, 0, 0.25)");
  });
});

describe("fit-to-data widths", () => {
  const textCol = (name: string, values: (string | null)[], meta: Record<string, string> = {}) => ({ name, type: new Utf8(), values, meta: { "q:typeName": "nvarchar", ...meta } });
  const intCol = (name: string, values: (number | null)[], meta: Record<string, string> = {}) => ({ name, type: new Int32(), values, meta: { "q:typeName": "int", ...meta } });
  const widthOf = (i: number) => P().columns[i].width;

  it("sizes text from the values (at most 34 characters) and numbers to the widest value + 2, with the header's marks", () => {
    const rs = new ArrowResultSet(0);
    rs.append(makeBatch([
      textCol("code", ["ab", "abcdefghij"]),
      intCol("amount", [5, 1234567890]),
      textCol("note", ["x".repeat(100), "y"]),
      textCol("customer_lifetime_value_bucket", ["A", "B"]),
      intCol("id", [1, 2], { "q:pk": "1", "q:nullable": "0" }),
    ]));
    rs.finish(false);
    render(<ResultGrid rs={rs} executionId="w" />);
    // 10 characters of value, a 4-character header (with the menu slot): the value decides (10 × 7.2 + 2 × 8).
    expect(widthOf(0)).toBe(Math.round(10 * 0.6 * M.font + 2 * M.padding));
    expect(widthOf(0)).toBe(88);
    expect(widthOf(0)).toBeGreaterThan(labelPx(4));
    // 1234567890 + 2 characters of headroom (wider than the header with its slot).
    expect(widthOf(1)).toBe(Math.round(12 * 0.6 * M.font + 2 * M.padding));
    expect(widthOf(1)).toBeGreaterThan(labelPx(6));
    // 100 characters are capped at 34, then at 240 px.
    expect(widthOf(2)).toBe(240);
    // A long name over a short value: the header gets its whole name (30 characters), never "custom…bucket".
    expect(widthOf(3)).toBe(labelPx(30));
    // "id" (primary key, NOT NULL) over one digit: its name, key sign and menu slot decide.
    expect(widthOf(4)).toBe(labelPx(2, LEAD));
    // A tiny value under a one-letter name never makes a column narrower than 48 px.
    expect(fitWidth({ ...rs.columns[2], name: "x" }, 1, false)).toBe(48);
    expect(fitWidth(rs.columns[4], 40, true)).toBeGreaterThan(240); // numbers are never capped (never cut)
  });

  it("counts NULL as 4 characters and makes room for the key / link signs and ? in the header", () => {
    const rs = new ArrowResultSet(0);
    rs.append(makeBatch([
      textCol("abcdefgh", [null]),
      textCol("bcdefghi", ["a"], { "q:pk": "1", "q:fk": "x.y.z" }),
      textCol("cdefghij", ["a"], { "q:fk": "x.y.z", "q:nullable": "1" }),
    ]));
    rs.finish(false);
    render(<ResultGrid rs={rs} executionId="w" />);
    expect(widthOf(0)).toBe(Math.max(Math.round(4 * 0.6 * M.font + 2 * M.padding), labelPx(8)));
    expect(widthOf(1)).toBe(labelPx(8, LEAD_PF));
    expect(widthOf(2)).toBe(labelPx(8, LEAD + NULLABLE));
  });

  it("shows a header's whole name over short values, past the 240 px text cap, up to 64 characters", () => {
    const long = "intCarryForwardBalanceDays_previous_policy_year"; // 47 characters
    const rs = new ArrowResultSet(0);
    rs.append(makeBatch([
      intCol("intLeaveTypeId", [4]),
      textCol(long, ["0"]),
      textCol("x".repeat(90), ["a"]),
    ]));
    rs.finish(false);
    render(<ResultGrid rs={rs} executionId="w" />);
    // The screenshot's case: "intLea…ypeId" over a one-digit value is now the whole name.
    expect(widthOf(0)).toBe(labelPx(14));
    expect(widthOf(1)).toBe(labelPx(long.length));
    expect(widthOf(1)).toBeGreaterThan(240);
    // A name past 64 characters stops there and loses its middle (the tooltip holds it whole).
    expect(widthOf(2)).toBe(labelPx(64));
    // Drawn at its fitted width, the name is whole for every length, at advances whose products have a fraction
    // (14 × 6.6 = 92.4 px was rounded to 92 and drawn "intLea…ypeId"); and on a sorted or hovered column, before the
    // arrow in the menu slot.
    for (const adv of [6.6, 7.23, 8.41]) {
      const m = { ...M, headerAdvance: adv };
      const drawn = (name: string, sorted: boolean) => {
        const width = fitWidth({ ...rs.columns[0], name }, 1, true, m);
        const ctx = { ...headerCtx().ctx, measureText: (t: string) => ({ width: t.length * adv, actualBoundingBoxAscent: 8, actualBoundingBoxDescent: 2 }) };
        const texts: string[] = [];
        ctx.fillText = vi.fn((t: string) => texts.push(t)) as never;
        drawHeaderTitle(ctx as never, { ...rs.columns[0], name }, { ...headerTheme(`adv-${adv}`), cellHorizontalPadding: m.padding }, { x: 0, y: 0, width, height: 28 },
          { selected: false, numeric: true, end: sorted ? width - 30 : undefined, colors: { pk: "", fk: "", nul: "" }, metrics: m });
        return texts.join("");
      };
      for (let n = 1; n <= 64; n++) {
        const name = "intLeaveTypeIdBalanceCarriedForwardFromLastPolicyYearUntilNow_xyz".slice(0, n);
        expect(drawn(name, false)).toBe(name);
        expect(drawn(name, true)).toBe(name);
      }
    }
    // A wide value still decides when it is wider than the name.
    expect(fitWidth(rs.columns[0], 30, true)).toBe(Math.round(32 * 0.6 * M.font + 2 * M.padding));
    // Sorting never changes a width: the menu slot under the pointer stays put, so a second click on the arrow sorts
    // the other way instead of selecting the column.
    act(() => P().onHeaderMenuClick(0));
    expect(rs.sort).toEqual({ col: 0, dir: "asc" });
    expect(widthOf(0)).toBe(labelPx(14));
    act(() => P().onHeaderMenuClick(0));
    expect(rs.sort).toEqual({ col: 0, dir: "desc" });
    expect(widthOf(0)).toBe(labelPx(14));
  });

  it("a 64-character name at a 16 px grid font is not snapped to 500 px on the first resize drag", () => {
    // Regression: Glide's maxColumnWidth defaults to 500 and the grid passed none, so a wider fitted column jumped
    // narrower as soon as a drag started.
    setGridFont(metricsAt(16));
    const rs = new ArrowResultSet(0);
    rs.append(makeBatch([textCol("n".repeat(64), ["a"]), intCol("id", [1])]));
    rs.finish(false);
    render(<ResultGrid rs={rs} executionId="max-w" />);
    const w = widthOf(0) as number;
    expect(w).toBeGreaterThan(500);
    expect(P().maxColumnWidth).toBeGreaterThanOrEqual(w);
    // Glide's drag: the pointer's width clamped to [minColumnWidth, maxColumnWidth] (data-grid-dnd offsetColumnSize).
    const drag = (to: number) => Math.min(Math.max(Math.round(to), Math.ceil(P().minColumnWidth)), Math.floor(P().maxColumnWidth));
    expect(drag(w + 1)).toBeGreaterThan(500);
    act(() => P().onColumnResize({ id: "0" }, drag(w - 10), 0));
    expect(widthOf(0)).toBe(w - 10);
    // A narrowed column can be dragged back to its fit.
    expect(drag(w)).toBe(w);
    // A set of narrow columns keeps Glide's 500.
    cleanup();
    setGridFont(M);
    render(<ResultGrid rs={build()} executionId="max-w2" />);
    expect(P().maxColumnWidth).toBe(500);
  });

  it("a double click on a resize edge fits a column up to 500 px, or its own fitted width; only a drag goes further (regression: one wide column raised it for all)", () => {
    setGridFont(metricsAt(16));
    const rs = new ArrowResultSet(0);
    rs.append(makeBatch([textCol("n".repeat(64), ["a"]), textCol("notes", ["x".repeat(400)])]));
    rs.finish(false);
    render(<ResultGrid rs={rs} executionId="auto-w" />);
    const wide = widthOf(0) as number;
    expect(wide).toBeGreaterThan(500);
    // Glide's double click: the value's width up to maxColumnWidth, sent after the press has ended (data-editor normalSizeColumn).
    // The press is the grid's own mouse-down: Glide's onColumnResizeStart does not come for an edge just outside the last column.
    const press = (_i: number, end: () => void) => {
      fireEvent.mouseDown(screen.getByTestId("glide"));
      act(end);
    };
    const doubleClick = (i: number, fit: number) => {
      for (let n = 0; n < 2; n++) press(i, () => P().onColumnResizeEnd({ id: String(i) }, P().minColumnWidth, i, P().minColumnWidth));
      act(() => P().onColumnResize({ id: String(i) }, Math.min(fit, P().maxColumnWidth), i, 0));
    };
    doubleClick(1, 3000);
    expect(widthOf(1)).toBe(500);
    doubleClick(1, 320);
    expect(widthOf(1)).toBe(320);
    // The wide one keeps the width its whole name needs.
    doubleClick(0, 3000);
    expect(widthOf(0)).toBe(wide);
    // A drag has the cap of the widest column, and is not cut to 500.
    press(1, () => P().onColumnResize({ id: "1" }, wide - 5, 1, 0));
    expect(widthOf(1)).toBe(wide - 5);
  });

  it("uses a type-based width until rows arrive (and for a set without rows)", () => {
    const rs = new ArrowResultSet(0);
    rs.append(makeBatch([textCol("customer_name", []), intCol("n", [])]));
    render(<ResultGrid rs={rs} executionId="w" />);
    expect(widthOf(0)).toBe(Math.max(Math.round((118 * M.font) / 12), labelPx(13)));
    expect(widthOf(1)).toBe(Math.round((64 * M.font) / 12));
    act(() => rs.append(makeBatch([textCol("customer_name", ["Contoso"]), intCol("n", [7])])));
    expect(widthOf(1)).toBe(48);
    expect(widthOf(0)).toBe(labelPx(13));
  });

  it("grows a number column once when a later batch holds a wider value, never shrinks it, and leaves text columns alone", () => {
    const rs = new ArrowResultSet(0);
    rs.append(makeBatch([intCol("n", [1, 2]), textCol("t", ["ab", "cd"])]));
    render(<ResultGrid rs={rs} executionId="w" />);
    const n0 = widthOf(0), t0 = widthOf(1);
    act(() => rs.append(makeBatch([intCol("n", [1234567890, 3]), textCol("t", ["a much longer text value than before", "x"])])));
    expect(widthOf(0)).toBe(Math.round(12 * 0.6 * M.font + 2 * M.padding));
    expect(widthOf(0)).toBeGreaterThan(n0);
    expect(widthOf(1)).toBe(t0);
    const grown = widthOf(0);
    const cols = P().columns;
    act(() => rs.append(makeBatch([intCol("n", [4, 5]), textCol("t", ["e", "f"])])));
    expect(widthOf(0)).toBe(grown);
    expect(P().columns).toBe(cols); // nothing changed: the column list is not rebuilt
  });

  it("a user-resized width wins, survives later batches and is kept under the column's id", () => {
    const rs = new ArrowResultSet(0);
    rs.append(makeBatch([intCol("n", [1]), textCol("t", ["ab"])]));
    render(<ResultGrid rs={rs} executionId="w" />);
    const t0 = widthOf(1);
    // Glide reports the view index; the width is stored by the column's id.
    act(() => P().onColumnResize({ id: "0" }, 300, 1));
    expect(widthOf(0)).toBe(300);
    expect(widthOf(1)).toBe(t0);
    act(() => rs.append(makeBatch([intCol("n", [1234567890]), textCol("t", ["c"])])));
    expect(widthOf(0)).toBe(300);
  });

  it("right-aligns the title of a dynamically typed column whose sampled cells are all numbers", () => {
    const rs = new ArrowResultSet(0);
    rs.append(makeBatch([...dynamicColumn("v", [[1, "42"], [2, "1.5"]], 0), ...dynamicColumn("w", [[1, "42"], [3, "x"]], 1)]));
    rs.finish(false);
    render(<ResultGrid rs={rs} executionId="w" />);
    const rect = { x: 0, y: 0, width: 100, height: 28 };
    const draw = (col: number) => {
      const { ctx, texts } = headerCtx();
      P().drawHeader({ ctx, columnIndex: col, menuBounds: { x: 70, y: 0, width: 30, height: 28 }, isHovered: false, isSelected: false, theme: headerTheme("dyn"), rect }, vi.fn());
      return texts[0].x;
    };
    expect(draw(0)).toBeCloseTo(100 - 8 - 7);
    expect(draw(1)).toBe(8);
  });
});

describe("header marks", () => {
  const menuBounds = { x: 70, y: 0, width: 30, height: 28 };
  const rect = { x: 0, y: 0, width: 100, height: 28 };
  const header = (col: number, opts: { selected?: boolean; hovered?: boolean; width?: number; font?: string; rs?: ArrowResultSet } = {}) => {
    const { ctx, texts, strokes } = headerCtx();
    P().drawHeader({ ctx, columnIndex: col, menuBounds, isHovered: !!opts.hovered, isSelected: !!opts.selected, theme: headerTheme(opts.font ?? "marks"), rect: { ...rect, width: opts.width ?? 100 } }, vi.fn());
    return { texts, strokes, signs: signsOf(strokes) };
  };
  beforeEach(() => document.documentElement.style.setProperty("--q-accent", "#3b82f6"));

  it("draws a key before a primary key, a link before a foreign key, both for a column that is both, and ? after a nullable name; nothing when nullability is unknown", () => {
    render(<ResultGrid rs={build()} executionId="h" />);
    // id: key, NOT NULL, a number (right-aligned): the key sign then "id"; no letters are drawn.
    const id = header(0);
    expect(id.texts.map((t) => t.text)).toEqual(["id"]);
    expect(id.signs.map((s) => [s.sign, s.color])).toEqual([["key", "#f59e0b"]]);
    expect(id.texts[0]).toMatchObject({ fill: "#1e293b" });
    expect(id.texts[0].x).toBeCloseTo(id.signs[0].x + LEAD);
    // name: foreign key, nullable: the link sign, "name", "?".
    const name = header(1);
    expect(name.signs.map((s) => [s.sign, s.color])).toEqual([["link", "#3b82f6"]]);
    expect(name.signs[0].x).toBeCloseTo(8);
    expect(name.texts.map((t) => t.text)).toEqual(["name", "?"]);
    expect(name.texts[0].x).toBe(8 + LEAD);
    expect(name.texts[1]).toMatchObject({ fill: "#999", x: 8 + LEAD + 4 * 7 });
    expect(name.texts[1].font).toContain("400");
    // qty: key and foreign key, nullability unknown: the key in the key color, then the link in the foreign-key color,
    // side by side; no "?".
    const qty = header(2);
    expect(qty.signs.map((s) => [s.sign, s.color])).toEqual([["key", "#f59e0b"], ["link", "#3b82f6"]]);
    expect(qty.signs[1].x - qty.signs[0].x).toBeCloseTo(M.mark);
    expect(qty.texts.map((t) => [t.text, t.fill])).toEqual([["qty", "#1e293b"]]);
    expect(qty.texts[0].x).toBeCloseTo(qty.signs[0].x + LEAD_PF);
    // doc: no marks at all.
    expect(header(3)).toMatchObject({ signs: [], texts: [{ text: "doc" }] });
  });

  it("the default grid font is 12 px with 14 px signs (the pinned LEAD / LEAD_PF / NULLABLE above)", () => {
    expect([M.font, M.header, M.mark]).toEqual([12, 11, 14]);
  });

  it("strokes the signs at the grid's sign size, centred on the header, in whole-pixel boxes", () => {
    render(<ResultGrid rs={build()} executionId="h" />);
    const { strokes } = header(2);
    // The Explorer's Icon weight: 1.75 of its 24 units (src/app/icons.tsx), rounded caps and joins as its strokes.
    for (const s of strokes) expect(s).toMatchObject({ width: (14 * 1.75) / 24, cap: "round", join: "round" });
    const key = strokes[0].ops.find((o) => o[0] === "arc")!;
    // The key's ring: on the header's middle line (28 / 2), radius 3.5 units (its centre 7.5 units in: signsOf).
    expect(key[2]).toBe(14);
    expect(key[3]).toBeCloseTo(3.5 * M.mark / 24);
    expect(key[5] as number - (key[4] as number)).toBeCloseTo(2 * Math.PI);
    // The link: the outer halves of its two rings (angles decreasing, as the icon's sweep-0 arcs), each running between
    // the icon's points with no gap: the lower-left ring (6,13) → (11,18), the upper-right one (18,11) → (13,6).
    const ops = strokes[1].ops;
    const u = M.mark / 24, left = (ops[0][1] as number) - 9.5 * u, top = 14 - M.mark / 2;
    const at = (vx: number, vy: number) => [left + vx * u, top + vy * u];
    const halves = ops.filter((o) => o[0] === "arc");
    expect(halves.map((a) => [a[4], a[5], a[6]])).toEqual([[1.25 * Math.PI, 0.25 * Math.PI, true], [0.25 * Math.PI, 1.25 * Math.PI, true]]);
    const ends = [[at(6, 13), at(11, 18)], [at(18, 11), at(13, 6)]];
    halves.forEach((a, k) => {
      const i = ops.indexOf(a);
      const [cx, cy, r, from, to] = a.slice(1, 6) as number[];
      expect(r).toBeCloseTo(2.5 * Math.SQRT2 * u, 9);
      // Starts where the line before it ends; ends on the icon's point.
      expect([cx + r * Math.cos(from), cy + r * Math.sin(from)].map((v, j) => v - (ops[i - 1][1 + j] as number)).every((d) => Math.abs(d) < 1e-9)).toBe(true);
      expect([cx + r * Math.cos(from), cy + r * Math.sin(from)].map((v, j) => v - ends[k][0][j]).every((d) => Math.abs(d) < 1e-9)).toBe(true);
      expect([cx + r * Math.cos(to), cy + r * Math.sin(to)].map((v, j) => v - ends[k][1][j]).every((d) => Math.abs(d) < 1e-9)).toBe(true);
    });
    // A right-aligned number title whose block starts between pixels: the sign box and the name on whole pixels.
    const id = header(0, { width: 100.5, font: "marks-frac" });
    expect(Number.isInteger(id.texts[0].x)).toBe(true);
    expect(Math.abs(id.signs[0].x - Math.round(id.signs[0].x))).toBeLessThan(1e-9);
    // A header whose middle falls between pixels (27 px tall) centres the signs on the whole pixel below it.
    const odd = headerCtx();
    P().drawHeader({ ctx: odd.ctx, columnIndex: 0, menuBounds, isHovered: false, isSelected: false, theme: headerTheme("marks-odd"), rect: { x: 0, y: 0, width: 100, height: 27 } }, vi.fn());
    expect(odd.strokes[0].ops.find((o) => o[0] === "arc")![2]).toBe(14);
  });

  it("during a smooth horizontal scroll (fractional x) the gap between a sign and its name never changes", () => {
    // Regression: the sign box was at Math.round(x), the name at the fractional x + lead, so the gap stepped by 1 px.
    render(<ResultGrid rs={build()} executionId="h" />);
    for (const col of [0, 1, 2]) {
      const gaps = new Set<number>();
      for (let x = 10; x < 12; x += 0.1) {
        const { ctx, texts, strokes } = headerCtx();
        P().drawHeader({ ctx, columnIndex: col, menuBounds: { ...menuBounds, x: x + 70 }, isHovered: false, isSelected: false, theme: headerTheme(`marks-scroll-${col}`), rect: { ...rect, x } }, vi.fn());
        const signs = signsOf(strokes);
        gaps.add(Math.round((texts[0].x - signs[0].x) * 1000) / 1000);
        expect(Number.isInteger(texts[0].x)).toBe(true);
      }
      expect([...gaps]).toEqual([col === 2 ? LEAD_PF : LEAD]);
    }
  });

  it("clips the signs at the sort arrow's slot on a column dragged narrower than them, as it cuts the name", () => {
    const rs = build();
    rs.setSort(2, "asc");
    render(<ResultGrid rs={rs} executionId="h" />);
    // qty (key and link, 2 × 14 px + gap) dragged to 50 px: the arrow's slot starts at 20 px.
    const { ctx, events } = headerCtx();
    P().drawHeader({ ctx, columnIndex: 2, menuBounds: { x: 20, y: 0, width: 30, height: 28 }, isHovered: false, isSelected: false, theme: headerTheme("marks-clip"), rect: { x: 0, y: 0, width: 50, height: 28 } }, vi.fn());
    // The clip is set before either sign is stroked.
    expect(events).toEqual(["clip", "stroke", "stroke"]);
    expect(ctx.rect).toHaveBeenLastCalledWith(0, 0, 20, 28);
    // Not sorted or hovered: nothing is clipped.
    const plain = headerCtx();
    P().drawHeader({ ctx: plain.ctx, columnIndex: 0, menuBounds, isHovered: false, isSelected: false, theme: headerTheme("marks-noclip"), rect }, vi.fn());
    expect(plain.events).toEqual(["stroke"]);
  });

  it("Compact: clips the signs where the arrow starts, also when the name was already cut before it", () => {
    const rs = build();
    rs.setSort(0, "asc");
    render(<ResultGrid rs={rs} executionId="h" />);
    const m = metricsAt(12, "compact");
    setGridFont(m);
    // id (key) dragged to Compact's 28 px minimum: no room for the name ("" is a cut name), the arrow from 11 px.
    const cell = { x: 0, y: 0, width: 28, height: 24 };
    const { clip } = compactArrow(cell, m);
    const { ctx, events, texts } = headerCtx();
    P().drawHeader({ ctx, columnIndex: 0, menuBounds: { x: -2, y: 0, width: 30, height: 24 }, isHovered: false, isSelected: false, theme: { ...headerTheme("marks-compact"), cellHorizontalPadding: m.padding }, rect: cell }, vi.fn());
    expect(texts.filter((t) => t.text === "id")).toEqual([]);
    expect(events.slice(0, 2)).toEqual(["clip", "stroke"]);
    expect(ctx.rect).toHaveBeenCalledWith(0, 0, clip, 24);
  });

  it("on a selected header every mark takes the selected ink", () => {
    render(<ResultGrid rs={build()} executionId="h" />);
    for (const col of [0, 1, 2]) {
      const h = header(col, { selected: true });
      for (const t of h.texts) expect(t.fill).toBe("#ffffff");
      expect(h.signs.length).toBeGreaterThan(0);
      for (const s of h.signs) expect(s.color).toBe("#ffffff");
    }
  });

  it("cuts a long name in the middle with … and keeps the marks", () => {
    render(<ResultGrid rs={build()} executionId="h" />);
    // 62 px: 8 px padding each side, the link sign and its gap, and "?" leave 22 px, three 7 px characters.
    const h = header(1, { width: 62, font: "marks-narrow" });
    expect(h.signs.map((s) => s.sign)).toEqual(["link"]);
    expect(h.texts.map((t) => t.text)).toEqual(["n…e", "?"]);
  });

  it("right-aligns a number column's title over its values", () => {
    render(<ResultGrid rs={build()} executionId="h" />);
    const { signs: [key], texts: [idText] } = header(0, { font: "marks-right" });
    // Block = the key sign and its gap + "id" (2 × 7), ending at the right padding.
    expect(key.x).toBeCloseTo(100 - 8 - (LEAD + 14));
    expect(idText.x + 14).toBeCloseTo(92);
    // A text column stays on the left.
    expect(header(1).signs[0].x).toBeCloseTo(8);
  });

  it("never draws under the sort arrow or the hover hint", () => {
    const rs = build();
    rs.setSort(1, "asc");
    render(<ResultGrid rs={rs} executionId="h" />);
    const end = (t: { text: string; x: number }) => t.x + (t.text === "?" ? NULLABLE : t.text.length * 7);
    const sorted = header(1, { width: 100, font: "marks-sort" });
    for (const t of sorted.texts) expect(end(t)).toBeLessThanOrEqual(menuBounds.x + 0.001);
    for (const s of sorted.signs) expect(s.x + M.mark).toBeLessThanOrEqual(menuBounds.x + 0.001);
    const hovered = header(0, { hovered: true, font: "marks-hover" });
    for (const t of hovered.texts) expect(end(t)).toBeLessThanOrEqual(menuBounds.x + 0.001);
    for (const s of hovered.signs) expect(s.x + M.mark).toBeLessThanOrEqual(menuBounds.x + 0.001);
    expect(hovered.texts[0].x + 14).toBeCloseTo(menuBounds.x); // right-aligned to the arrow's slot
  });

  it("Comfortable: a right-to-left (Hebrew) name keeps its title when sorted or hovered; it starts after Glide's left slot", () => {
    // Regression: Glide puts the menu slot on the left for an RTL title, so `end: menuBounds.x` was the header's left
    // edge and no title was drawn while sorted or hovered.
    const rs = new ArrowResultSet(0);
    const hebrew = "שם_לקוח";
    rs.append(makeBatch([{ name: hebrew, type: new Utf8(), values: ["א", "ב"], meta: { "q:typeName": "nvarchar", "q:ordinal": "0" } }]));
    rs.finish(false);
    render(<ResultGrid rs={rs} executionId="rtl" />);
    // Glide's slot, the name (7 px a character in this canvas), 1 px of slack and the right padding.
    const width = 30 + hebrew.length * 7 + 1 + 8;
    const draw = (hovered: boolean) => {
      const h = headerCtx();
      // Glide's slot for an RTL title: the header's left 30 px (getHeaderMenuBounds).
      P().drawHeader({ ctx: h.ctx, columnIndex: 0, menuBounds: { x: 0, y: 0, width: 30, height: 28 }, isHovered: hovered, isSelected: false, theme: headerTheme("rtl"), rect: { x: 0, y: 0, width, height: 28 } }, vi.fn());
      return h;
    };
    const plain = draw(false);
    expect(plain.texts.map((t) => t.text)).toEqual([hebrew]);
    expect(plain.texts[0].x).toBeGreaterThanOrEqual(30);
    const hovered = draw(true);
    expect(hovered.texts.map((t) => [t.text, t.x])).toEqual(plain.texts.map((t) => [t.text, t.x]));
    // The hint sits in Glide's slot on the left, where its click sorts.
    expect(hovered.ctx.moveTo.mock.calls[0][0]).toBeCloseTo(15);
    act(() => rs.setSort(0, "asc"));
    const sorted = draw(false);
    expect(sorted.texts.map((t) => [t.text, t.x])).toEqual(plain.texts.map((t) => [t.text, t.x]));
    expect(sorted.texts[0].x + hebrew.length * 7).toBeLessThanOrEqual(width + 0.001);
    // A left-to-right name keeps the slot on the right as before.
    const ltr = headerCtx();
    P().drawHeader({ ctx: ltr.ctx, columnIndex: 0, menuBounds: { x: width - 30, y: 0, width: 30, height: 28 }, isHovered: false, isSelected: false, theme: headerTheme("rtl-ltr"), rect: { x: 0, y: 0, width, height: 28 } }, vi.fn());
    expect(ltr.texts[0].x).toBe(8);
    // A left-to-right column under 30 px (dragged in Compact, shown in Comfortable): Glide's slot starts left of the
    // header there, and the title still starts at the padding, not past the column.
    act(() => rs.setSort(null));
    const narrow = headerCtx();
    P().drawHeader({ ctx: narrow.ctx, columnIndex: 0, menuBounds: { x: -2, y: 0, width: 30, height: 28 }, isHovered: false, isSelected: false, theme: headerTheme("rtl-narrow"), rect: { x: 0, y: 0, width: 28, height: 28 } }, vi.fn());
    expect(narrow.texts.length).toBeGreaterThan(0);
    expect(narrow.texts.every((t) => t.x <= 8)).toBe(true);
  });

  it("the header tooltip starts with the full column name", () => {
    render(<ResultGrid rs={build()} executionId="h" />);
    act(() => P().onItemHovered({ kind: "header", location: [0, -1], bounds: { x: 0, y: 0, width: 1, height: 1 } }));
    expect(document.querySelector('[role="tooltip"]')!.textContent).toBe("id · int · Primary key · NOT NULL");
  });
});

describe("compact density", () => {
  /** 12 px compact: 3 px each side, no slot kept for the sort arrow. */
  const C = metricsAt(12, "compact");
  const theme = (font: string) => ({ ...headerTheme(font), cellHorizontalPadding: C.padding });
  /** "doc": no key marks, nullability unknown, so the title is the name alone. */
  const doc = (name: string) => ({ ...build().columns[3], name });
  /** Half the sorted arrow's width (drawHeader's triangle). */
  const ARROW = 4.5;

  it("fits a column to its whole name and the padding on each side, with no slot for the arrow", () => {
    expect(C.compact).toBe(true);
    const name = "customer_name";
    expect(fitWidth(doc(name), 1, false, C)).toBe(Math.ceil(13 * C.headerAdvance) + 1 + 2 * C.padding);
    // Comfortable keeps the 30 px slot and its wider padding.
    expect(fitWidth(doc(name), 1, false, M)).toBe(labelPx(13));
    expect(fitWidth(doc(name), 1, false, C)).toBeLessThan(fitWidth(doc(name), 1, false, M) - 30);
    // A short name over short values: the compact floor, not 48 px.
    expect(fitWidth(doc("n"), 1, false, C)).toBe(28);
    expect(fitWidth(doc("n"), 1, false, M)).toBe(48);
    // Values are fitted with the compact padding too.
    expect(fitWidth(doc("n"), 20, false, C)).toBe(Math.round(20 * C.advance + 2 * C.padding));
  });

  it("draws the whole name at its fitted width, hovered or sorted too, at advances whose products have a fraction", () => {
    for (const adv of [6.6, 7.23, 8.41]) {
      const m = { ...C, headerAdvance: adv };
      const drawn = (name: string, numeric: boolean, arrow: boolean) => {
        const width = fitWidth(doc(name), 1, numeric, m);
        const rect = { x: 0, y: 0, width, height: 24 };
        const ctx = { ...headerCtx().ctx, measureText: (t: string) => ({ width: t.length * adv, actualBoundingBoxAscent: 8, actualBoundingBoxDescent: 2 }) };
        const texts: string[] = [];
        ctx.fillText = vi.fn((t: string) => texts.push(t)) as never;
        drawHeaderTitle(ctx as never, doc(name), { ...headerTheme(`c-adv-${adv}`), cellHorizontalPadding: m.padding }, rect,
          { selected: false, numeric, clip: arrow ? compactArrow(rect, m).clip : undefined, colors: { pk: "", fk: "", nul: "" }, metrics: m });
        return texts.join("");
      };
      for (let n = 1; n <= 64; n++) {
        const name = "intLeaveTypeIdBalanceCarriedForwardFromLastPolicyYearUntilNow_xyz".slice(0, n);
        for (const numeric of [false, true]) for (const arrow of [false, true]) expect(drawn(name, numeric, arrow)).toBe(name);
      }
    }
  });

  it("puts the arrow over the end of the name on hover and while sorted; the name is clipped there, never cut or moved", () => {
    const rs = build();
    render(<ResultGrid rs={rs} executionId="compact" />);
    setGridFont(C);
    const rect = { x: 0, y: 0, width: 40, height: 24 };
    const menuBounds = { x: 10, y: 0, width: 30, height: 24 };
    const { cx, clip } = compactArrow(rect, C);
    const draw = (hovered: boolean) => {
      const h = headerCtx();
      P().drawHeader({ ctx: h.ctx, columnIndex: 3, menuBounds, isHovered: hovered, isSelected: false, theme: theme(`compact-${hovered}`), rect }, vi.fn());
      return h;
    };
    const plain = draw(false);
    expect(plain.ctx.clip).not.toHaveBeenCalled();
    expect(plain.ctx.moveTo).not.toHaveBeenCalled();
    const hovered = draw(true);
    // The same text at the same place: only what lies under the arrow is hidden.
    expect(hovered.texts.map((t) => [t.text, t.x])).toEqual(plain.texts.map((t) => [t.text, t.x]));
    expect(hovered.ctx.rect).toHaveBeenCalledWith(0, 0, clip, 24);
    expect(hovered.ctx.clip).toHaveBeenCalledTimes(1);
    // The hint sits at the right, clear of Glide's 5 px resize edge (3 px padding is less than that).
    expect(hovered.ctx.moveTo.mock.calls[0][0]).toBeCloseTo(cx);
    expect(cx).toBeCloseTo(40 - 6 - 4.5);
    expect(cx + 4.5).toBeLessThanOrEqual(40 - 5);
    expect(clip).toBeLessThan(cx - 4.5);
    // Sorted: the arrow shows without the pointer, the same way.
    act(() => rs.setSort(3, "desc"));
    const sorted = draw(false);
    expect(sorted.texts.map((t) => [t.text, t.x])).toEqual(plain.texts.map((t) => [t.text, t.x]));
    expect(sorted.ctx.clip).toHaveBeenCalledTimes(1);
    expect(sorted.ctx.moveTo.mock.calls[0][0]).toBeCloseTo(cx);
  });

  it("a name already cut is cut again before the arrow, not hidden under it", () => {
    const rect = { x: 0, y: 0, width: 120, height: 24 };
    const { clip } = compactArrow(rect, C);
    const draw = (arrow: boolean) => {
      const h = headerCtx();
      drawHeaderTitle(h.ctx as never, doc("customer_address_line1"), theme(`cut-${arrow}`), rect,
        { selected: false, numeric: false, clip: arrow ? clip : undefined, colors: { pk: "", fk: "", nul: "" }, metrics: C });
      return h;
    };
    const plain = draw(false), shown = draw(true);
    // 7 px a character: 114 px hold 16 characters with the "…"; the room before the arrow fewer, the end kept.
    expect(plain.texts[0].text).toBe("customer…s_line1");
    expect(shown.texts[0].text).toMatch(/^custom\w*…\w*line1$/);
    expect(shown.texts[0].text.length).toBeLessThan(plain.texts[0].text.length);
    expect(shown.texts[0].x + shown.texts[0].text.length * 7).toBeLessThanOrEqual(clip + 0.001);
    // The clip at the arrow stays (it keeps key / link signs off the arrow), but the cut name ends before it, so it hides
    // none of the name.
    expect(shown.ctx.rect).toHaveBeenLastCalledWith(0, 0, clip, 24);
    expect(plain.ctx.clip).not.toHaveBeenCalled();
  });

  it("columns have no Glide menu (its 30 px box would cover a narrow header) and Glide's resize floor is 28 px", () => {
    render(<ResultGrid rs={build()} executionId="compact-menu" />);
    expect(P().columns.every((c: { hasMenu: boolean }) => c.hasMenu)).toBe(true);
    // Comfortable fits columns down to 48 px: Glide's default 50 would snap one to 50 on the first resize move.
    expect(P().minColumnWidth).toBe(48);
    setGridFont(C);
    expect(P().columns.every((c: { hasMenu: boolean }) => !c.hasMenu)).toBe(true);
    expect(P().minColumnWidth).toBe(28);
  });

  it("a plain click on the arrow sorts (and does not select); anywhere else on the header selects the column", () => {
    const rs = build();
    const { container } = render(<ResultGrid rs={rs} executionId="compact-click" />);
    setGridFont(C);
    const box = container.querySelector<HTMLElement>("[data-q-grid-font]")!;
    const width = 30;
    const { hit } = compactArrow({ x: 0, width }, C);
    const click = (col: number, localEventX: number, mods: { shiftKey?: boolean } = {}) => {
      fireEvent.mouseDown(box);
      // Glide selects the column on mousedown before it reports the click.
      act(() => P().onGridSelectionChange({ columns: CompactSelection.fromSingleSelection(col), rows: CompactSelection.empty() }));
      act(() => P().onHeaderClicked(col, { localEventX, localEventY: 10, bounds: { x: 0, y: 0, width, height: 24 }, ...mods }));
    };
    // Left of the arrow (most of a 30 px header): selects, no sort.
    click(3, hit - 1);
    expect(rs.sort).toBeNull();
    expect(P().gridSelection.columns.hasIndex(3)).toBe(true);
    // On the arrow: sorts and does not select the column Glide picked on mousedown (a new order clears the selection,
    // as a sort from Comfortable's menu slot does).
    click(0, hit + 1);
    expect(rs.sort).toEqual({ col: 0, dir: "asc" });
    expect(P().gridSelection.columns.hasIndex(0)).toBe(false);
    click(0, hit + 1);
    expect(rs.sort).toEqual({ col: 0, dir: "desc" });
    // Shift or Ctrl on the arrow selects instead of sorting.
    click(0, hit + 1, { shiftKey: true });
    expect(rs.sort).toEqual({ col: 0, dir: "desc" });
    expect(P().gridSelection.columns.hasIndex(0)).toBe(true);
  });

  it("clicking `id` at every x of a Compact header: only the arrow's own box (2 px around it) sorts, the rest selects", () => {
    // Regression: a click sorted from 7.5 px left of the arrow's centre to the right edge, so a narrow header selected
    // only in about 5 px.
    const rs = build();
    const { container } = render(<ResultGrid rs={rs} executionId="compact-id" />);
    setGridFont(C);
    const box = container.querySelector<HTMLElement>("[data-q-grid-font]")!;
    for (const width of [28, P().columns[0].width as number, 60]) {
      const { cx } = compactArrow({ x: 0, width }, C);
      const sorts: number[] = [];
      for (let x = 0; x < width; x++) {
        act(() => rs.setSort(null));
        act(() => P().onGridSelectionChange({ columns: CompactSelection.empty(), rows: CompactSelection.empty() }));
        fireEvent.mouseDown(box);
        act(() => P().onGridSelectionChange({ columns: CompactSelection.fromSingleSelection(0), rows: CompactSelection.empty() }));
        act(() => P().onHeaderClicked(0, { localEventX: x, localEventY: 10, bounds: { x: 0, y: 0, width, height: 24 } }));
        if (rs.sort) sorts.push(x);
        else expect(P().gridSelection.columns.hasIndex(0)).toBe(true);
      }
      // The sorted arrow is 9 px wide: every click on it sorts, none more than 2 px off it does.
      for (let x = Math.ceil(cx - ARROW); x <= Math.floor(cx + ARROW); x++) expect(sorts).toContain(x);
      for (const x of sorts) expect(Math.abs(x - cx)).toBeLessThanOrEqual(ARROW + 2);
    }
  });

  it("Comfortable: a click at a header's right edge selects the column and never sorts (Compact's arrow click is Compact's only)", () => {
    const rs = build();
    const { container } = render(<ResultGrid rs={rs} executionId="comfy-click" />);
    const box = container.querySelector<HTMLElement>("[data-q-grid-font]")!;
    const width = P().columns[3].width as number;
    for (const x of [width - 1, width - 8, compactArrow({ x: 0, width }, M).hit + 1]) {
      act(() => P().onGridSelectionChange({ columns: CompactSelection.empty(), rows: CompactSelection.empty() }));
      fireEvent.mouseDown(box);
      act(() => P().onHeaderClicked(3, { localEventX: x, localEventY: 10, bounds: { x: 0, y: 0, width, height: 26 } }));
      expect(rs.sort).toBeNull();
      expect(P().gridSelection.columns.hasIndex(3)).toBe(true);
    }
  });

  it("a mounted grid fits compact widths, and sorting never changes them", () => {
    const rs = new ArrowResultSet(0);
    rs.append(makeBatch([{ name: "customer_name", type: new Utf8(), values: ["a", "b"], meta: { "q:typeName": "nvarchar" } }]));
    render(<ResultGrid rs={rs} executionId="compact-w" />);
    const comfy = P().columns[0].width;
    setGridFont(C);
    const w = P().columns[0].width;
    expect(w).toBe(fitWidth(rs.columns[0], 1, false, C));
    expect(w).toBeLessThan(comfy);
    act(() => P().onHeaderMenuClick(0));
    expect(rs.sort).toEqual({ col: 0, dir: "asc" });
    expect(P().columns[0].width).toBe(w);
  });
});

describe("NULL chip", () => {
  const rect = { x: 0, y: 0, width: 100, height: 22 };
  /** The chip in the mock's 7 px font: the word (4 × 7) and its padding on both sides. */
  const CHIP = 4 * 7 + 2 * NULL_CHIP_PAD;
  const theme = (font: string) => ({ cellHorizontalPadding: 8, baseFontFull: `12px ${font}`, textDark: "#nullink", textBubble: "#fgink" }) as never;
  const nullCell = (extra: Record<string, unknown> = {}) => ({ kind: GridCellKind.Text, data: "", displayData: "NULL", allowOverlay: false, readonly: true, ...extra });
  const draw = (cell: unknown, opts: { width?: number; highlighted?: boolean; font?: string } = {}) => {
    const { ctx, texts } = headerCtx();
    const content = vi.fn();
    drawFitted({ ctx, rect: { ...rect, width: opts.width ?? 100 }, theme: theme(opts.font ?? "chip"), cell, highlighted: !!opts.highlighted } as never, content);
    return { ctx, texts, content };
  };

  it("draws a real NULL as an outlined chip in the NULL color, with no fill", () => {
    const { ctx, texts, content } = draw(nullCell());
    expect(content).not.toHaveBeenCalled();
    expect(ctx.stroke).toHaveBeenCalledTimes(1);
    expect(ctx.arcTo).toHaveBeenCalledTimes(4); // rounded corners
    expect(ctx.fill).not.toHaveBeenCalled();
    expect(ctx.strokeStyle).toBe("#nullink");
    expect(texts).toHaveLength(1);
    expect(texts[0]).toMatchObject({ text: "NULL", x: 8 + NULL_CHIP_PAD, fill: "#nullink" });
  });

  it("sizes the chip from the word as drawn: a font whose NULL is wider than four 0s keeps the word inside, centred", () => {
    // Regression: the chip was 4 × advance("0") + 8, so in such a font the last L sat on the outline.
    const { ctx, texts } = headerCtx();
    ctx.measureText.mockImplementation((t: string) => ({ width: t === "NULL" ? 34 : t.length * 7, actualBoundingBoxAscent: 8, actualBoundingBoxDescent: 2 }));
    for (const contentAlign of [undefined, "right"]) {
      ctx.arcTo.mockClear();
      texts.length = 0;
      drawFitted({ ctx, rect, theme: theme("chip-wide"), cell: nullCell({ contentAlign }), highlighted: false } as never, vi.fn());
      // The outline's left and right edges (Glide's roundedRect: arcTo through every corner).
      const xs = ctx.arcTo.mock.calls.flatMap((c) => [c[0] as number, c[2] as number]);
      const [left, right] = [Math.min(...xs), Math.max(...xs)];
      const start = texts[0].x, end = texts[0].x + 34;
      expect(start - left).toBeCloseTo(NULL_CHIP_PAD - 0.5);
      expect(right - end).toBeCloseTo(NULL_CHIP_PAD - 0.5);
    }
  });

  it("a word of fractional width starts on a whole pixel, its two gaps within 1 px of each other", () => {
    const { ctx, texts } = headerCtx();
    ctx.measureText.mockImplementation((t: string) => ({ width: t === "NULL" ? 28.8 : t.length * 7.2, actualBoundingBoxAscent: 8, actualBoundingBoxDescent: 2 }));
    for (const contentAlign of [undefined, "right"]) {
      ctx.arcTo.mockClear();
      texts.length = 0;
      drawFitted({ ctx, rect: { ...rect, x: 13 }, theme: theme("chip-frac"), cell: nullCell({ contentAlign }), highlighted: false } as never, vi.fn());
      const xs = ctx.arcTo.mock.calls.flatMap((c) => [c[0] as number, c[2] as number]);
      const gapL = texts[0].x - Math.min(...xs), gapR = Math.max(...xs) - (texts[0].x + 28.8);
      expect(Number.isInteger(texts[0].x)).toBe(true);
      expect(Math.abs(gapL - gapR)).toBeLessThanOrEqual(1);
      expect(Math.min(gapL, gapR)).toBeGreaterThanOrEqual(NULL_CHIP_PAD - 1);
    }
  });

  it("a column holding NULL is fitted wide enough for the whole chip, at every grid font size", () => {
    const col = { ...build().columns[0], name: "n", pk: false, fk: null, nullable: null };
    for (let size = 9; size <= 20; size++) {
      // The real advance (0.6 em) and a narrower font's (Consolas: about 0.55 em).
      for (const m of [metricsAt(size), { ...metricsAt(size), advance: Math.round(size * 55) / 100 }]) {
        for (const numeric of [false, true]) {
          const { ctx } = headerCtx();
          ctx.measureText.mockImplementation((t: string) => ({ width: t.length * m.advance, actualBoundingBoxAscent: 8, actualBoundingBoxDescent: 2 }));
          const width = fitWidth(col, 4, numeric, m, true);
          drawFitted({ ctx, rect: { ...rect, width }, theme: { ...(theme(`chip-fit-${size}-${m.advance}`) as object), cellHorizontalPadding: m.padding }, cell: nullCell(), highlighted: false } as never, vi.fn());
          expect(ctx.stroke).toHaveBeenCalledTimes(1);
        }
      }
    }
  });

  it("auto-fit reserves the chip for NULLs in text, integer and float columns (Consolas-like 6.05 px advance)", () => {
    const m = { ...metricsAt(11), advance: 6.05 };
    setGridFont(m);
    const pending: FrameRequestCallback[] = [];
    vi.spyOn(window, "requestAnimationFrame").mockImplementation((f) => pending.push(f));
    vi.spyOn(window, "cancelAnimationFrame").mockImplementation(() => {});
    const rs = new ArrowResultSet(0);
    // The float's only NULL is past the first rows sampled at once (200): only the sliced read sees it.
    const rows = 300;
    const only = <T,>(v: T) => Array.from({ length: rows }, () => v);
    rs.append(makeBatch([
      { name: "t", type: new Utf8(), values: only(null), meta: { "q:typeName": "nvarchar" } },
      { name: "i", type: new Int32(), values: only(null), meta: { "q:typeName": "int" } },
      { name: "f", type: new Float64(), values: Array.from({ length: rows }, (_, r) => (r === 250 ? null : 1)), meta: { "q:typeName": "float" } },
    ]));
    rs.finish(false);
    render(<ResultGrid rs={rs} executionId="chip-fit" />);
    while (pending.length) act(() => pending.shift()!(0)); // the float column's sliced read
    const chip = Math.ceil(4 * m.advance) + 2 * NULL_CHIP_PAD + 2 * m.padding; // 25 + 12 + 14 = 51
    // Before, the integer and float columns fitted 6 × 6.05 + 14 = 50 px and showed an italic NULL.
    for (const i of [0, 1, 2]) expect(P().columns[i].width).toBeGreaterThanOrEqual(chip);
  });

  it("the fitted width covers a word up to the advance's 1/100 px rounding wider than four advances", () => {
    // "0" measures 6.2520 px, kept as 6.25: four advances are 25 px, the word 25.008 px (26 px once rounded up).
    const m = { ...metricsAt(11), advance: 6.25 };
    const col = { ...build().columns[0], name: "n", pk: false, fk: null, nullable: null };
    const { ctx } = headerCtx();
    ctx.measureText.mockImplementation((t: string) => ({ width: t === "NULL" ? 25.008 : t.length * 6.252, actualBoundingBoxAscent: 8, actualBoundingBoxDescent: 2 }));
    const width = fitWidth(col, 4, false, m, true);
    drawFitted({ ctx, rect: { ...rect, width }, theme: { ...(theme("chip-slack") as object), cellHorizontalPadding: m.padding }, cell: nullCell(), highlighted: false } as never, vi.fn());
    expect(ctx.stroke).toHaveBeenCalledTimes(1);
  });

  it("SQLite: a dynamic number column whose NULLs arrive in a later batch grows to fit the chip", () => {
    const rs = new ArrowResultSet(0);
    rs.append(makeBatch(dynamicColumn("n", [[1, "1"], [1, "2"]], 0)));
    render(<ResultGrid rs={rs} executionId="chip-dyn" engine="sqlite" />);
    const chip = Math.ceil(4 * M.advance + 0.02) + 2 * NULL_CHIP_PAD + 2 * M.padding;
    expect(P().columns[0].width).toBeLessThan(chip);
    act(() => rs.append(makeBatch(dynamicColumn("n", [[0, null], [0, null]], 0))));
    expect(P().columns[0].width).toBeGreaterThanOrEqual(chip);
  });

  it("a NULL staged into a number column without one grows the column to fit the chip", () => {
    const m = { ...metricsAt(11), advance: 6.05 };
    setGridFont(m);
    const rs = new ArrowResultSet(0);
    rs.append(makeBatch([
      { name: "id", type: new Int32(), values: [1, 2], meta: { "q:pk": "1", "q:typeName": "int", "q:ordinal": "0", "q:nullable": "0" } },
      { name: "name", type: new Utf8(), values: ["one", "two"], meta: { "q:typeName": "nvarchar", "q:ordinal": "1" } },
      { name: "q", type: new Int32(), values: [10, 20], meta: { "q:typeName": "int", "q:ordinal": "2" } },
    ]));
    rs.finish(false);
    const staging = new GridStaging(editFor(), rs, "mssql");
    render(<ResultGrid rs={rs} executionId="chip-staged" staging={staging} />);
    const chip = Math.ceil(4 * m.advance + 0.02) + 2 * NULL_CHIP_PAD + 2 * m.padding;
    expect(P().columns[2].width).toBeLessThan(chip);
    act(() => void staging.setCell({ kind: "existing", row: 0 }, 2, { value: null }));
    expect(P().columns[2].width).toBeGreaterThanOrEqual(chip);
  });

  it("a text column whose first NULL comes after the first 200 rows grows once to fit the chip (first batch and later ones)", () => {
    // Regression: text widths were sampled from the first 200 rows only, and later batches skipped text columns, so a
    // 'Y' / 'N' column stayed at 48 px and its later NULLs fell back to the italic NULL.
    const chip = Math.ceil(4 * M.advance + 0.02) + 2 * NULL_CHIP_PAD + 2 * M.padding;
    const flags = (n: number, nullAt: number) => Array.from({ length: n }, (_, r) => (r === nullAt ? null : r % 2 ? "Y" : "N"));
    const textCol = (values: (string | null)[]) => ({ name: "f", type: new Utf8(), values, meta: { "q:typeName": "char" } });
    // In the first batch, at row 300.
    const first = new ArrowResultSet(0);
    first.append(makeBatch([textCol(flags(400, 300))]));
    render(<ResultGrid rs={first} executionId="chip-300" />);
    expect(P().columns[0].width).toBeGreaterThanOrEqual(chip);
    cleanup();
    // In a later batch: the column grows once, and never narrows again.
    const later = new ArrowResultSet(0);
    later.append(makeBatch([textCol(flags(250, -1))]));
    render(<ResultGrid rs={later} executionId="chip-later" />);
    const before = P().columns[0].width as number;
    expect(before).toBeLessThan(chip);
    act(() => later.append(makeBatch([textCol(flags(100, 50))])));
    const grown = P().columns[0].width as number;
    expect(grown).toBeGreaterThanOrEqual(chip);
    act(() => later.append(makeBatch([textCol(flags(100, -1))])));
    expect(P().columns[0].width).toBe(grown);
  });

  it("NULLs staged in a text column, and empty values of a new row, widen the column to fit the chip (growth only)", () => {
    const m = { ...metricsAt(11), advance: 6.05 };
    setGridFont(m);
    const chip = Math.ceil(4 * m.advance + 0.02) + 2 * NULL_CHIP_PAD + 2 * m.padding;
    const rs = new ArrowResultSet(0);
    rs.append(makeBatch([
      { name: "id", type: new Int32(), values: [1, 2], meta: { "q:pk": "1", "q:typeName": "int", "q:ordinal": "0", "q:nullable": "0" } },
      { name: "name", type: new Utf8(), values: ["Y", "N"], meta: { "q:typeName": "nvarchar", "q:ordinal": "1" } },
      { name: "q", type: new Int32(), values: [1, 2], meta: { "q:typeName": "int", "q:ordinal": "2" } },
      { name: "f", type: new Utf8(), values: ["Y", "N"], meta: { "q:typeName": "char", "q:ordinal": "3" } },
    ]));
    rs.finish(false);
    const info = editInfo({
      columns: [
        ...editInfo().columns,
        { ordinal: 3, column: "f", type: "char(1)", nullable: true, hasDefault: false, generated: false, locked: false, lockReason: null, comparable: true, key: false },
      ],
    });
    const staging = new GridStaging(info, rs, "mssql");
    render(<ResultGrid rs={rs} executionId="chip-staged-text" staging={staging} />);
    expect(P().columns[3].width).toBeLessThan(chip);
    // A NULL set in the 'Y' / 'N' text column.
    act(() => void staging.setCell({ kind: "existing", row: 0 }, 3, { value: null }));
    expect(cell(3, 0).displayData).toBe("NULL");
    const grown = P().columns[3].width as number;
    expect(grown).toBeGreaterThanOrEqual(chip);
    // Undone: the column keeps its width (growth only).
    act(() => void staging.undo());
    expect(P().columns[3].width).toBe(grown);
    cleanup();
    // "+ Row": the int column (nullable, no default) shows NULL on the new row.
    const s2 = new GridStaging(info, rs, "mssql");
    render(<ResultGrid rs={rs} executionId="chip-addrow" staging={s2} />);
    expect(P().columns[2].width).toBeLessThan(chip);
    act(() => void s2.addRow());
    expect(cell(2, 2).displayData).toBe("NULL");
    expect(P().columns[2].width).toBeGreaterThanOrEqual(chip);
    // The identity column shows DEFAULT there, not the chip: it does not grow for it.
    expect(cell(0, 2).displayData).toBe("(default)");
  });

  it("the fitted width uses the measured NULL word when it is wider than four advances", () => {
    // A font accepted as monospace whose "NULL" is wider than four "0"s: 30 px against 4 × 6.6 = 26.4.
    const m = { ...metricsAt(11), nullWord: 30 };
    const col = { ...build().columns[0], name: "n", pk: false, fk: null, nullable: null };
    const { ctx } = headerCtx();
    ctx.measureText.mockImplementation((t: string) => ({ width: t === "NULL" ? 30 : t.length * m.advance, actualBoundingBoxAscent: 8, actualBoundingBoxDescent: 2 }));
    const width = fitWidth(col, 4, false, m, true);
    expect(width).toBe(30 + 2 * NULL_CHIP_PAD + 2 * m.padding);
    drawFitted({ ctx, rect: { ...rect, width }, theme: { ...(theme("chip-word") as object), cellHorizontalPadding: m.padding }, cell: nullCell(), highlighted: false } as never, vi.fn());
    expect(ctx.stroke).toHaveBeenCalledTimes(1);
    // Narrower than four advances: the advances still decide.
    expect(fitWidth(col, 4, false, { ...m, nullWord: 20 }, true)).toBe(fitWidth(col, 4, false, metricsAt(11), true));
  });

  it("the text 'NULL' and the empty string are plain text, never a chip", () => {
    for (const cell of [{ kind: GridCellKind.Text, data: "NULL", displayData: "NULL", allowOverlay: true }, { kind: GridCellKind.Text, data: "", displayData: "", allowOverlay: true }]) {
      const { ctx, content } = draw(cell);
      expect(content).toHaveBeenCalled();
      expect(ctx.stroke).not.toHaveBeenCalled();
    }
  });

  it("switches to the base text color on a tinted or selected cell", () => {
    const tinted = draw(nullCell({ themeOverride: { bgCell: "rgba(1, 2, 3, 0.16)", textDark: "#nullink" } }));
    expect(tinted.texts[0].fill).toBe("#fgink");
    expect(tinted.ctx.strokeStyle).toBe("#fgink");
    expect(draw(nullCell(), { highlighted: true }).texts[0].fill).toBe("#fgink");
  });

  it("a search hit (Glide's fill differs from the canvas) takes the base text color too; a plain fill keeps the NULL color", () => {
    const at = (cellFillColor: string) => {
      const { ctx, texts } = headerCtx();
      drawFitted({ ctx, rect, theme: { ...(theme("chip-hit") as object), bgCell: "#canvas" }, cell: nullCell(), highlighted: false, cellFillColor } as never, vi.fn());
      return texts[0].fill;
    };
    expect(at("rgba(151, 67, 13, 0.25)")).toBe("#fgink");
    expect(at("#canvas")).toBe("#nullink");
  });

  it("aligns like the cell: right for numbers", () => {
    const { texts } = draw(nullCell({ contentAlign: "right" }));
    // The chip ends at the right padding; the word sits NULL_CHIP_PAD inside it.
    expect(texts[0].x).toBe(100 - 8 - CHIP + NULL_CHIP_PAD);
  });

  it("falls back to an italic NULL, no outline, in a cell too narrow for the chip", () => {
    const { ctx, texts } = draw(nullCell(), { width: 40, font: "chip-narrow" });
    expect(ctx.stroke).not.toHaveBeenCalled();
    expect(texts[0]).toMatchObject({ text: "NULL", fill: "#nullink", font: "italic 12px chip-narrow" });
  });

  it("the grid hands real NULLs to the chip: read-only and editable cells keep data '' and show NULL", () => {
    const rs = build();
    render(<ResultGrid rs={rs} executionId="e1" />);
    expect(cell(2, 1)).toMatchObject({ data: "", displayData: "NULL", copyData: "NULL", contentAlign: "right" });
    expect(cell(3, 2).contentAlign).toBeUndefined();
    const ro = headerCtx();
    P().drawCell({ ctx: ro.ctx, rect, col: 2, row: 1, theme: theme("chip-ro"), cell: cell(2, 1), highlighted: false }, vi.fn());
    expect(ro.texts[0].x).toBe(100 - 8 - CHIP + NULL_CHIP_PAD);
    cleanup();
    const staging = new GridStaging(editFor(), rs, "mssql");
    render(<ResultGrid rs={rs} executionId="e1" staging={staging} />);
    expect(cell(2, 1).contentAlign).toBe("right");
    expect(cell(3, 2).contentAlign).toBeUndefined();
    const { ctx, texts } = headerCtx();
    P().drawCell({ ctx, rect, col: 2, row: 1, theme: theme("chip-edit"), cell: cell(2, 1), highlighted: false }, vi.fn());
    expect(ctx.stroke).toHaveBeenCalledTimes(1);
    expect(texts[0].text).toBe("NULL");
    expect(texts[0].x).toBe(100 - 8 - CHIP + NULL_CHIP_PAD);
  });

  it("SQLite: NULL aligns right in a numeric dynamic column (and flips once numbers arrive), stays left in mixed or bool columns", () => {
    const rs = new ArrowResultSet(0);
    rs.append(makeBatch([
      ...dynamicColumn("num", [[1, "42"], [0, null], [2, "1.5"]], 0),
      ...dynamicColumn("mixed", [[1, "42"], [0, null], [3, "x"]], 1),
      ...dynamicColumn("late", [[0, null], [0, null], [0, null]], 2),
      { name: "flag", type: new Bool(), values: [true, null, false], meta: { "q:typeName": "bit", "q:ordinal": "3" } },
    ]));
    render(<ResultGrid rs={rs} executionId="null-dyn" engine="sqlite" />);
    expect(cell(0, 1).contentAlign).toBe("right");
    expect(cell(1, 1).contentAlign).toBeUndefined();
    expect(cell(2, 0).contentAlign).toBeUndefined();
    expect(cell(3, 1).contentAlign).toBeUndefined();
    act(() => rs.append(makeBatch([
      ...dynamicColumn("num", [[1, "7"]], 0),
      ...dynamicColumn("mixed", [[1, "7"]], 1),
      ...dynamicColumn("late", [[1, "9"]], 2),
      { name: "flag", type: new Bool(), values: [false], meta: { "q:typeName": "bit", "q:ordinal": "3" } },
    ])));
    expect(cell(2, 0).contentAlign).toBe("right");
    cleanup();
    const dynEdit = editInfo({
      columns: [
        { ordinal: 0, column: "num", type: "INT", nullable: true, hasDefault: false, generated: false, locked: false, lockReason: null, comparable: true, key: true },
        { ordinal: 1, column: "mixed", type: "TEXT", nullable: true, hasDefault: false, generated: false, locked: false, lockReason: null, comparable: true, key: false },
        { ordinal: 2, column: "late", type: "INT", nullable: true, hasDefault: false, generated: false, locked: false, lockReason: null, comparable: true, key: false },
        { ordinal: 3, column: "flag", type: "BIT", nullable: true, hasDefault: false, generated: false, locked: false, lockReason: null, comparable: true, key: false },
      ],
    });
    const staging = new GridStaging(dynEdit, rs, "sqlite");
    render(<ResultGrid rs={rs} executionId="null-dyn-edit" engine="sqlite" staging={staging} />);
    expect(cell(0, 1).contentAlign).toBe("right");
    expect(cell(1, 1).contentAlign).toBeUndefined();
    expect(cell(2, 0).contentAlign).toBe("right");
    expect(cell(3, 1).contentAlign).toBeUndefined();
  });
});

describe("read-only grid", () => {
  it("restores width, selection and scroll after leaving a result view, but clears selection after sorting", () => {
    const rs = build();
    const first = render(<ResultGrid rs={rs} executionId="remember" />);
    const selected = { columns: CompactSelection.fromSingleSelection(1), rows: CompactSelection.empty() };
    act(() => {
      P().onColumnResize({ id: "1" }, 320, 1);
      P().onGridSelectionChange(selected);
    });
    const scroll = first.getByTestId("scroll");
    scroll.scrollLeft = 70;
    scroll.scrollTop = 90;
    fireEvent.scroll(scroll);
    first.unmount();
    const second = render(<ResultGrid rs={rs} executionId="remember" />);
    expect(P().columns[1].width).toBe(320);
    expect(P().gridSelection).toEqual(selected);
    expect(P().scrollOffsetX).toBe(70);
    expect(P().scrollOffsetY).toBe(90);
    second.unmount();
    rs.setSort(0, "desc");
    render(<ResultGrid rs={rs} executionId="remember" />);
    expect(P().gridSelection.columns.length).toBe(0);
    expect(P().columns[1].width).toBe(320);
  });

  it("gives the row-number gutter the header background, read-only and editable alike", () => {
    document.documentElement.style.setProperty("--q-panel", "#abcdef");
    const rs = build();
    render(<ResultGrid rs={rs} executionId="e1" />);
    expect(P().rowMarkers.theme).toMatchObject({ bgCell: "#abcdef", bgCellMedium: "#abcdef" });
    expect(P().rowMarkers.theme.bgCell).toBe(gridTheme().bgHeader);
  });
  it("names the grid for screen readers by its result set and rows; a scroll renders nothing (L32)", () => {
    const rs = build();
    render(<ResultGrid rs={rs} executionId="e1" />);
    expect(document.querySelector('[role="group"]')!.getAttribute("aria-label")).toBe("Results: result set 1, 3 rows");
    // The visible region goes to refs: scrolling re-renders neither the grid nor anything above it.
    const before = latest.renders;
    act(() => P().onVisibleRegionChanged({ x: 1, y: 2, width: 2, height: 10 }, 0, 0, {}));
    expect(latest.renders).toBe(before);
    cleanup();
    const streaming = new ArrowResultSet(1);
    streaming.append(makeBatch([{ name: "id", type: new Int32(), values: [1], meta: { "q:typeName": "int", "q:ordinal": "0" } }]));
    render(<ResultGrid rs={streaming} executionId="e1" />);
    expect(document.querySelector('[role="group"]')!.getAttribute("aria-label")).toBe("Results: result set 2, 1 row so far");
  });

  it("builds columns with clean titles and no icon sprites (the marks are drawn with the title)", () => {
    const rs = build();
    rs.setSort(0, "desc");
    render(<ResultGrid rs={rs} executionId="e1" />);
    const cols = P().columns;
    expect(cols.map((c: { title: string }) => c.title)).toEqual(["id", "name", "qty", "doc"]);
    expect(cols[0].hasMenu).toBe(true);
    expect(cols[0].menuIcon).toBe("qEmpty");
    for (const c of cols) {
      expect(c.icon).toBeUndefined();
      expect(c.overlayIcon).toBeUndefined();
    }
    expect(Object.keys(P().headerIcons)).toEqual(["qEmpty"]);
    expect(P().rows).toBe(3);
  });

  it("reads cell text: numbers right-aligned, NULL highlighted, multi-line and long text shortened, truncated flagged", () => {
    render(<ResultGrid rs={build()} executionId="e1" />);
    expect(cell(0, 0)).toMatchObject({ kind: GridCellKind.Text, data: "1", displayData: "1", contentAlign: "right", readonly: true, copyData: "1" });
    expect(cell(2, 1)).toMatchObject({ data: "", displayData: "NULL", allowOverlay: false, copyData: "NULL" });
    expect(cell(1, 1).displayData).toBe("two ⏎ lines");
    const long = cell(1, 2);
    expect(long.displayData.endsWith("… ⋯")).toBe(true);
    expect(long.displayData.length).toBeLessThan(310);
    // rows beyond the loaded ones are placeholders
    expect(cell(0, 50).displayData).toBe("NULL");
  });

  it("applies compare tones as cell backgrounds", () => {
    const tone = (r: number) => (["changed", "added", "removed", "muted"] as const)[r];
    render(<ResultGrid rs={build()} executionId="e1" tone={(r) => tone(r) ?? null} />);
    expect(cell(0, 0).themeOverride.bgCell).toContain("rgba(245, 158, 11");
    expect(cell(0, 1).themeOverride.bgCell).toContain("rgba(10, 200, 10");
    expect(cell(0, 2).themeOverride.bgCell).toContain("rgba(255, 0, 0");
    expect(cell(0, 3)).toBeDefined();
  });

  it("muted NULLs show no text, and muted values dim to the muted tier, never the faint one (they are still read)", () => {
    document.documentElement.style.setProperty("--q-muted", "#8c949e");
    document.documentElement.style.setProperty("--q-faint", "#4b5260");
    const rs = build();
    render(<ResultGrid rs={rs} executionId="e1" tone={() => "muted"} />);
    expect(cell(2, 1).displayData).toBe("");
    expect(cell(0, 0).themeOverride.textDark).toBe("#8c949e");
  });

  it("clicking a header menu button cycles asc, desc, off", () => {
    const rs = build();
    render(<ResultGrid rs={rs} executionId="e1" />);
    act(() => P().onHeaderMenuClick(0));
    expect(rs.sort).toEqual({ col: 0, dir: "asc" });
    act(() => P().onHeaderMenuClick(0));
    expect(rs.sort).toEqual({ col: 0, dir: "desc" });
    act(() => P().onHeaderMenuClick(0));
    expect(rs.sort).toBeNull();
    act(() => P().onHeaderMenuClick(1));
    act(() => P().onHeaderMenuClick(2));
    expect(rs.sort).toEqual({ col: 2, dir: "asc" });
  });

  it("clicking a header name selects the column and supports multi-selection", () => {
    const rs = build();
    render(<ResultGrid rs={rs} executionId="e1" />);
    act(() => P().onHeaderClicked(1));
    expect(P().gridSelection.columns.toArray()).toEqual([1]);
    expect(P().gridSelection.rows.length).toBe(0);
    expect(P().gridSelection.current).toBeUndefined();
    act(() => P().onHeaderClicked(2, { ctrlKey: true }));
    expect(P().gridSelection.columns.toArray()).toEqual([1, 2]);
    act(() => P().onHeaderClicked(0, { shiftKey: true }));
    expect(P().gridSelection.columns.toArray()).toEqual([0, 1]);
  });

  it("clicking the selected column's header again deselects it, and a third click reselects it", () => {
    const rs = build();
    const { getByTestId } = render(<ResultGrid rs={rs} executionId="e1" />);
    const press = (col: number, e?: { ctrlKey?: boolean }) => {
      // Real Glide selects the column on mousedown, before onHeaderClicked fires on mouseup.
      act(() => {
        getByTestId("glide").dispatchEvent(new MouseEvent("mousedown", { bubbles: true }));
        P().onGridSelectionChange({ columns: CompactSelection.fromSingleSelection(col), rows: CompactSelection.empty() });
      });
      act(() => P().onHeaderClicked(col, e));
    };
    press(1);
    expect(P().gridSelection.columns.toArray()).toEqual([1]);
    press(1);
    expect(P().gridSelection.columns.length).toBe(0);
    press(1);
    expect(P().gridSelection.columns.toArray()).toEqual([1]);
    // Ctrl+click still adds to the selection as it stood before the press.
    press(2, { ctrlKey: true });
    expect(P().gridSelection.columns.toArray()).toEqual([1, 2]);
    // A plain click on one of several selected columns narrows to it rather than clearing.
    press(2);
    expect(P().gridSelection.columns.toArray()).toEqual([2]);
  });

  it("drawHeader renders sort direction indicator when sorted and subtle hint on hover, drawing the title itself", () => {
    const rs = build();
    rs.setSort(0, "asc");
    render(<ResultGrid rs={rs} executionId="e1" />);
    const { ctx } = headerCtx();
    const drawContent = vi.fn();
    const menuBounds = { x: 70, y: 0, width: 30, height: 28 };
    const theme = headerTheme("sort");
    const rect = { x: 0, y: 0, width: 100, height: 28 };

    // Column 0 is sorted asc: draws upward arrow
    P().drawHeader({ ctx, columnIndex: 0, menuBounds, isHovered: false, isSelected: false, theme, rect }, drawContent);
    expect(ctx.fill).toHaveBeenCalled();
    expect(ctx.fillStyle).toBe("#2563eb");

    // Column 1 is not sorted and not hovered: draws nothing extra
    vi.clearAllMocks();
    P().drawHeader({ ctx, columnIndex: 1, menuBounds, isHovered: false, isSelected: false, theme, rect }, drawContent);
    expect(ctx.fill).not.toHaveBeenCalled();

    // Column 1 is hovered: draws subtle unsorted affordance
    vi.clearAllMocks();
    P().drawHeader({ ctx, columnIndex: 1, menuBounds, isHovered: true, isSelected: false, theme, rect }, drawContent);
    expect(ctx.fill).toHaveBeenCalledTimes(2);
    expect(ctx.globalAlpha).toBe(0.4);
    // Glide has painted the background; its own title (and icon slot) is never drawn.
    expect(drawContent).not.toHaveBeenCalled();
  });

  it("copySelection with selected column formats as plain, headers, IN clause, and Markdown", () => {
    const ref = handle();
    const rs = build();
    render(<ResultGrid rs={rs} executionId="e1" handleRef={ref} />);
    act(() => P().onHeaderClicked(0));
    expect(ref.current!.copySelection("plain")).toBe("1\n2\n3");
    expect(ref.current!.copySelection("headers")).toBe("id\n1\n2\n3");
    expect(ref.current!.copySelection("in")).toBe("IN (1, 2, 3)");
    expect(ref.current!.copySelection("markdown")).toBe("| id |\n| --- |\n| 1 |\n| 2 |\n| 3 |");
  });

  // Phase D8 S7: CQL's literals follow the column's type (cqlIn.test.ts); every other engine writes what it always did.
  it("copies an IN clause for CQL by the column's type, and for another engine by the text", () => {
    const id = "8d4c2a10-6f1e-11ee-b962-0242ac120002";
    const rs = new ArrowResultSet(0);
    rs.append(makeBatch([
      { name: "id", type: new Utf8(), values: [id], meta: { "q:typeName": "uuid" } },
      { name: "note", type: new Utf8(), values: ["it's"], meta: { "q:typeName": "text" } },
      { name: "tags", type: new Utf8(), values: ["['a']"], meta: { "q:typeName": "list<text>" } },
    ]));
    rs.finish(false);
    const ref = handle();
    const { rerender } = render(<ResultGrid rs={rs} executionId="e1" handleRef={ref} engine="cassandra" />);
    const copied = (col: number) => {
      act(() => P().onHeaderClicked(col));
      return ref.current!.copySelection("in");
    };
    expect(copied(0)).toBe(`IN (${id})`);
    expect(copied(1)).toBe("IN ('it''s')");
    expect(() => copied(2)).toThrow("Copy as IN takes single values, and the column tags holds list<text>.");
    rerender(<ResultGrid rs={rs} executionId="e1" handleRef={ref} engine="mssql" />);
    expect(copied(0)).toBe(`IN ('${id}')`);
    expect(copied(2)).toBe("IN ('[''a'']')");
  });

  it("resizing a column updates its width", () => {
    render(<ResultGrid rs={build()} executionId="e1" />);
    act(() => P().onColumnResize({ id: "1" }, 321, 1));
    expect(P().columns[1].width).toBe(321);
  });

  it("opens the cell viewer with the language of the column type", async () => {
    render(<ResultGrid rs={build()} executionId="e1" />);
    await act(async () => P().onCellActivated([3, 1]));
    expect(useUi.getState().dialogs[0]).toMatchObject({ kind: "cellViewer", title: "doc (json)", value: '{"a":1}', language: "json" });
    await act(async () => P().onCellActivated([2, 1])); // NULL: nothing to show
    expect(useUi.getState().dialogs).toHaveLength(1);
  });

  it("with onViewCell, activating a read-only cell opens the side panel (view row, column) instead of the dialog", async () => {
    const onViewCell = vi.fn();
    const rs = build();
    rs.setSort(0, "desc");
    render(<ResultGrid rs={rs} executionId="e1" onViewCell={onViewCell} />);
    await act(async () => P().onCellActivated([1, 2]));
    await act(async () => P().onCellActivated([2, 1])); // NULL cells open too: the panel says NULL
    expect(onViewCell.mock.calls).toEqual([[2, 1], [1, 2]]);
    expect(rpc).not.toHaveBeenCalled(); // the panel fetches truncated values itself
    expect(useUi.getState().dialogs).toHaveLength(0);
  });

  it("fetches the full value of a truncated cell; falls back with a note when it is gone", async () => {
    render(<ResultGrid rs={build()} executionId="e1" />);
    rpc.mockResolvedValueOnce({ value: "FULL", unavailable: false });
    await act(async () => P().onCellActivated([1, 2]));
    expect(rpc).toHaveBeenCalledWith("query.cell", { executionId: "e1", resultIndex: 0, row: 2, col: 1 });
    expect(useUi.getState().dialogs[0]).toMatchObject({ value: "FULL" });
    rpc.mockResolvedValueOnce({ value: "AAEC", isBinary: true });
    await act(async () => P().onCellActivated([1, 2]));
    expect((useUi.getState().dialogs[1] as { value: string }).value).toBe("0x000102");
    rpc.mockRejectedValueOnce(new Error("closed"));
    await act(async () => P().onCellActivated([1, 2]));
    expect((useUi.getState().dialogs[2] as { value: string }).value).toContain("no longer available");
  });

  it("read-only grids have no edit handlers; keybindings disable paste", () => {
    render(<ResultGrid rs={build()} executionId="e1" />);
    expect(P().onCellEdited).toBeUndefined();
    expect(P().onPaste).toBeUndefined();
    expect(P().onKeyDown).toBeUndefined();
    expect(P().keybindings.paste).toBe(false);
  });

  it("copySelection: nothing selected, a range, whole rows; with headers", () => {
    const ref = handle();
    const rs = build();
    render(<ResultGrid rs={rs} executionId="e1" handleRef={ref} />);
    expect(ref.current!.copySelection(false)).toBeNull();
    act(() => P().onGridSelectionChange({ current: { cell: [0, 0], range: { x: 0, y: 0, width: 2, height: 2 }, rangeStack: [] }, columns: CompactSelection.empty(), rows: CompactSelection.empty() }));
    expect(ref.current!.copySelection(true)).toBe("id\tname\n1\tone\n2\ttwo\nlines");
    act(() => P().onGridSelectionChange({ columns: CompactSelection.empty(), rows: CompactSelection.fromSingleSelection(2) }));
    expect(ref.current!.copySelection(false)).toContain("3\t");
    expect(ref.current!.selectedRefs()).toEqual([{ kind: "existing", row: 2 }]);
  });

  describe("selectedColumns (Export › Selected columns, 2026-12-22)", () => {
    it("gives the whole columns picked with Ctrl+click / Shift+click on headers, in grid order", () => {
      const rs = build();
      render(<ResultGrid rs={rs} executionId="e1" />);
      act(() => P().onHeaderClicked(3));
      act(() => P().onHeaderClicked(0, { ctrlKey: true }));
      act(() => P().onHeaderClicked(2, { ctrlKey: true }));
      expect(selectedColumns(rs)).toEqual([0, 2, 3]);
      act(() => P().onHeaderClicked(1, { shiftKey: true }));
      expect(selectedColumns(rs)).toEqual([0, 1]);
      // Another view of the same set (the compare pane) has its own selection.
      expect(selectedColumns(rs, "compare")).toEqual([]);
    });

    it("a cell range or whole rows give none (owner's decision 3)", () => {
      const rs = build();
      render(<ResultGrid rs={rs} executionId="e1" />);
      act(() => P().onGridSelectionChange({ columns: CompactSelection.empty(), rows: CompactSelection.empty(), current: { cell: [0, 0], range: { x: 0, y: 0, width: 4, height: 3 }, rangeStack: [] } }));
      expect(selectedColumns(rs)).toEqual([]);
      act(() => P().onGridSelectionChange({ columns: CompactSelection.empty(), rows: CompactSelection.fromSingleSelection([0, 3]) }));
      expect(selectedColumns(rs)).toEqual([]);
    });

    it("gives none once a sort or filter drops the selection, even before the grid draws again", () => {
      const rs = build();
      render(<ResultGrid rs={rs} executionId="e1" />);
      act(() => P().onHeaderClicked(1));
      expect(selectedColumns(rs)).toEqual([1]);
      rs.setSort(0, "desc");
      expect(selectedColumns(rs)).toEqual([]);
    });

    it("leaves out an index past the set's columns", () => {
      const rs = build();
      render(<ResultGrid rs={rs} executionId="e1" />);
      act(() => P().onGridSelectionChange({ columns: CompactSelection.fromSingleSelection([2, 9]), rows: CompactSelection.empty() }));
      expect(selectedColumns(rs)).toEqual([2, 3]);
    });

    it("gives none for a set whose grid was never shown, and makes no view memory for it", () => {
      const rs = build();
      expect(selectedColumns(rs)).toEqual([]);
      expect(peekGridView(rs, "primary")).toBeUndefined();
    });
  });

  it("drops the selection when sorting or filtering reorders rows", () => {
    const ref = handle();
    const rs = build();
    render(<ResultGrid rs={rs} executionId="e1" handleRef={ref} />);
    act(() => P().onGridSelectionChange({ columns: CompactSelection.empty(), rows: CompactSelection.fromSingleSelection(1) }));
    expect(ref.current!.copySelection(false)).not.toBeNull();
    act(() => rs.setSort(0, "desc"));
    expect(ref.current!.copySelection(false)).toBeNull();
  });

  it("header hover shows a tooltip describing the column; leaving clears it", () => {
    const rs = build();
    render(<ResultGrid rs={rs} executionId="e1" />);
    act(() => P().onItemHovered({ kind: "header", location: [2, -1], bounds: { x: 10, y: 0, width: 80, height: 28 } }));
    const tip = document.querySelector('[role="tooltip"]')!;
    expect(tip.textContent).toBe("qty · int · Primary key · Foreign key → dbo.p.id · Nullability unknown · From dbo.orders.qty");
    act(() => P().onItemHovered({ kind: "header", location: [99, -1], bounds: { x: 0, y: 0, width: 1, height: 1 } }));
    expect(document.querySelector('[role="tooltip"]')).toBeNull();
    act(() => P().onItemHovered({ kind: "header", location: [1, -1], bounds: { x: 0, y: 0, width: 1, height: 1 } }));
    expect(document.querySelector('[role="tooltip"]')!.textContent).toBe("name · nvarchar · Foreign key → dbo.cust.id · NULL allowed");
    act(() => P().onMouseMove({ kind: "out-of-bounds" }));
    expect(document.querySelector('[role="tooltip"]')).toBeNull();
    act(() => P().onItemHovered({ kind: "cell", location: [0, 0], bounds: { x: 0, y: 0, width: 100, height: 22 } }));
    expect(document.querySelector('[role="tooltip"]')).toBeNull();
  });
});

describe("editable grid", () => {
  const ex = (row: number) => ({ kind: "existing" as const, row });
  function setup(opts: { complete?: boolean; engine?: "mssql" | "pg"; info?: ReturnType<typeof editFor> } = {}) {
    const rs = build();
    const staging = new GridStaging(opts.info ?? editFor(), rs, opts.engine ?? "mssql");
    const onStaged = vi.fn();
    const onApply = vi.fn();
    const ref = handle();
    render(<ResultGrid rs={rs} executionId="e1" staging={staging} onStaged={onStaged} onApply={onApply} handleRef={ref} />);
    return { rs, staging, onStaged, onApply, ref };
  }

  it("marks the grid editable and enables paste/edit handlers", () => {
    setup();
    expect(document.querySelector("[data-q-grid-edit]")).not.toBeNull();
    expect(P().keybindings.paste).toBe(true);
    expect(P().onDelete()).toBe(false);
    expect(P().onCellEdited).toBeTypeOf("function");
  });

  it("describes editability in the header tooltip", () => {
    setup();
    act(() => P().onItemHovered({ kind: "header", location: [0, -1], bounds: { x: 0, y: 0, width: 1, height: 1 } }));
    expect(document.querySelector('[role="tooltip"]')!.textContent).toContain("Read-only: identity values are generated by the server");
    act(() => P().onItemHovered({ kind: "header", location: [1, -1], bounds: { x: 0, y: 0, width: 1, height: 1 } }));
    expect(document.querySelector('[role="tooltip"]')!.textContent).toContain("Editable");
  });

  it("cell content: locked columns readonly, staged cells tinted, defaults and NULLs muted", () => {
    const { staging } = setup();
    expect(cell(0, 0)).toMatchObject({ readonly: true, data: "1", allowOverlay: false }); // the viewer shows it: no second box on top
    expect(cell(1, 0)).toMatchObject({ readonly: false, allowOverlay: true });
    act(() => void staging.setCell(ex(0), 1, { value: "uno" }));
    expect(cell(1, 0).themeOverride.bgCell).toContain("rgba(245, 158, 11");
    expect(cell(2, 1)).toMatchObject({ displayData: "NULL", data: "" });
    expect(cell(2, 1).themeOverride.textDark).toBeDefined();
    // JSON values and multi-line text edit in the viewer, not inline
    expect(cell(3, 0).allowOverlay).toBe(false);
    expect(cell(1, 1).allowOverlay).toBe(false);
    // truncated values are read-only inline (the viewer edits them)
    expect(cell(1, 2)).toMatchObject({ readonly: true, allowOverlay: false });
    expect(cell(1, 2).displayData.endsWith("⋯")).toBe(true);
  });

  it("deleted rows are tinted; new rows green; error cells red; defaults and unknown values labelled", () => {
    const { staging } = setup();
    act(() => staging.toggleDelete([ex(0)]));
    expect(cell(1, 0).themeOverride.bgCell).toContain("rgba(255, 0, 0, 0.14");
    act(() => staging.addRow(new Map([[1, { value: "n", isDefault: false }], [2, { value: null, isDefault: true }]])));
    const newRow = 3;
    expect(P().rows).toBe(4);
    expect(cell(1, newRow).themeOverride.bgCell).toContain("rgba(10, 200, 10");
    expect(cell(2, newRow).displayData).toBe("(default)");
    act(() => void staging.setCell(ex(1), 1, { value: "waytoolong" }));
    expect(cell(1, 1).themeOverride.bgCell).toContain("rgba(255, 0, 0, 0.3");
  });

  it("rows still loading are locked", () => {
    const rs = new ArrowResultSet(0);
    rs.append(build().batches[0]);
    const staging = new GridStaging(editFor(), rs);
    render(<ResultGrid rs={rs} executionId="e1" staging={staging} />);
    expect(cell(1, 0).readonly).toBe(true);
  });

  it("editing a cell stages the value and tells the panel to read tokens", () => {
    const { staging, onStaged } = setup();
    act(() => P().onCellEdited([1, 0], { kind: GridCellKind.Text, data: "uno", allowOverlay: true }));
    expect(staging.cell(ex(0), 1).value).toBe("uno");
    expect(onStaged).toHaveBeenCalledTimes(1);
    act(() => P().onCellEdited([1, 0], { kind: GridCellKind.Number, data: 1, allowOverlay: true, displayData: "1" }));
    expect(staging.edits.get(0)!.size).toBe(1);
    // inserted rows do not need tokens
    act(() => void staging.addRow());
    act(() => P().onCellEdited([1, 3], { kind: GridCellKind.Text, data: "new", allowOverlay: true }));
    expect(onStaged).toHaveBeenCalledTimes(1);
  });

  it("keyboard: Ctrl+0 sets NULL, Alt+Insert adds a row and scrolls to it, Ctrl+Delete deletes, undo/redo, Ctrl+S applies", () => {
    vi.spyOn(window, "requestAnimationFrame").mockImplementation((f) => (f(0), 0));
    const { staging, onApply } = setup();
    act(() => P().onGridSelectionChange({ current: { cell: [2, 0], range: { x: 2, y: 0, width: 1, height: 1 }, rangeStack: [] }, columns: CompactSelection.empty(), rows: CompactSelection.empty() }));
    const key = (k: string, extra: Record<string, unknown> = {}) => {
      const e = { key: k, ctrlKey: false, metaKey: false, altKey: false, shiftKey: false, preventDefault: vi.fn(), cancel: vi.fn(), ...extra };
      act(() => P().onKeyDown(e));
      return e;
    };
    const nul = key("0", { ctrlKey: true });
    expect(nul.preventDefault).toHaveBeenCalled();
    expect(staging.cell(ex(0), 2).value).toBeNull();
    key("z", { ctrlKey: true });
    expect(staging.hasChanges).toBe(false);
    key("y", { ctrlKey: true });
    expect(staging.hasChanges).toBe(true);
    key("z", { ctrlKey: true });
    key("Z", { ctrlKey: true, shiftKey: true });
    expect(staging.hasChanges).toBe(true);
    key("Insert", { altKey: true });
    expect(staging.inserted).toHaveLength(1);
    expect(scrollTo).toHaveBeenCalledWith(0, 3);
    expect([...P().gridSelection.rows]).toEqual([3]); // the new row, as after Duplicate
    act(() => P().onGridSelectionChange({ columns: CompactSelection.empty(), rows: CompactSelection.fromSingleSelection(0) }));
    key("Delete", { ctrlKey: true });
    expect(staging.deleted.has(0)).toBe(true);
    key("s", { ctrlKey: true });
    expect(onApply).toHaveBeenCalled();
    const other = key("a");
    expect(other.preventDefault).not.toHaveBeenCalled();
  });

  it("Alt+Insert is ignored when the table cannot take inserts", () => {
    const { staging } = setup({ info: { ...editFor(), insertBlockedReason: "no insertable columns", columns: editFor().columns.map((c) => ({ ...c, locked: true, lockReason: "x" })) } });
    expect(staging.canInsert).toBe(false);
    act(() => P().onKeyDown({ key: "Insert", altKey: true, ctrlKey: false, metaKey: false, shiftKey: false, preventDefault: vi.fn(), cancel: vi.fn() }));
    expect(staging.inserted).toHaveLength(0);
  });

  it("paste: overwrites existing cells, NULL token becomes SQL NULL, rows past the end become new rows", () => {
    const { staging, onStaged } = setup();
    act(() => void P().onPaste([1, 1], [["dos", "NULL"], ["tres", "31"], ["cuatro", "4"]]));
    expect(staging.cell(ex(1), 1).value).toBe("dos");
    expect(staging.cell(ex(1), 2).value).toBeNull();
    expect(staging.cell(ex(2), 1).value).toBe("x".repeat(400)); // shortened in the grid: paste cannot overwrite it
    expect(staging.cell(ex(2), 2).value).toBe("31");
    expect(staging.inserted).toHaveLength(1);
    expect(staging.inserted[0].values.get(1)).toEqual({ value: "cuatro" });
    expect(onStaged).toHaveBeenCalled();
    // columns past the last one are ignored
    act(() => void P().onPaste([3, 0], [["{}", "extra"]]));
  });

  it("paste is one undo step, new rows included; skipped locked cells are reported", () => {
    const { staging } = setup();
    act(() => void P().onPaste([1, 1], [["dos", "NULL"], ["tres", "31"], ["cuatro", "4"], ["cinco", "5"]]));
    expect(staging.inserted).toHaveLength(2);
    expect(useUi.getState().toasts.at(-1)?.text).toMatch(/^1 cell was not changed: The value is shortened in the grid/);
    act(() => void staging.undo());
    expect(staging.hasChanges).toBe(false);
  });

  it("paste under a filter never adds rows past the last shown one", () => {
    const { staging, rs } = setup();
    act(() => rs.setSort(1, "asc"));
    act(() => void P().onPaste([2, 2], [["7"], ["8"]]));
    expect(staging.inserted).toHaveLength(0);
    expect(useUi.getState().toasts.at(-1)?.text).toMatch(/1 pasted line was past the last row and not added \(clear the filter and sort/);
  });

  describe("fill handle (drag the selection's corner, as in Excel)", () => {
    const fill = (patternSource: object, fillDestination: object) => {
      const e = { patternSource, fillDestination, preventDefault: vi.fn() };
      act(() => P().onFillPattern(e));
      return e;
    };

    it("is on in edit mode only", () => {
      setup();
      expect(P().fillHandle).toBe(true);
      expect(P().onFillPattern).toBeTypeOf("function");
      cleanup();
      render(<ResultGrid rs={build()} executionId="e1" />);
      expect(P().fillHandle).toBe(false);
      expect(P().onFillPattern).toBeUndefined();
    });

    it("dragging down copies the selected values into every cell below, as one undo step, and asks for tokens", () => {
      const { staging, onStaged } = setup();
      const e = fill({ x: 2, y: 0, width: 1, height: 1 }, { x: 2, y: 0, width: 1, height: 3 });
      // Glide's own fill (one undo step per cell, the drawn text) never runs.
      expect(e.preventDefault).toHaveBeenCalled();
      const qty = staging.original(0, 2);
      expect(staging.cell(ex(1), 2)).toMatchObject({ value: qty, staged: qty !== staging.original(1, 2) });
      expect(staging.cell(ex(2), 2).value).toBe(qty);
      expect(staging.cell(ex(0), 2).staged).toBe(false); // the source is not rewritten
      expect(onStaged).toHaveBeenCalled();
      act(() => void staging.undo());
      expect(staging.hasChanges).toBe(false);
    });

    it("a pattern of several rows repeats; NULL is copied as NULL; staged values are copied, not the originals", () => {
      const { staging } = setup();
      act(() => void staging.setCell(ex(0), 2, { value: "7" }));
      act(() => void staging.setCell(ex(1), 2, { value: null }));
      act(() => void staging.addRow());
      act(() => void staging.addRow());
      fill({ x: 2, y: 0, width: 1, height: 2 }, { x: 2, y: 0, width: 1, height: 5 });
      expect(staging.cell(ex(2), 2).value).toBe("7");
      expect(staging.cell({ kind: "inserted", index: 0 }, 2)).toEqual({ value: null, staged: true });
      expect(staging.cell({ kind: "inserted", index: 1 }, 2).value).toBe("7");
    });

    it("dragging up continues the pattern backwards", () => {
      const { staging } = setup();
      fill({ x: 2, y: 2, width: 1, height: 1 }, { x: 2, y: 0, width: 1, height: 3 });
      expect(staging.cell(ex(0), 2).value).toBe(staging.original(2, 2));
      expect(staging.cell(ex(1), 2).value).toBe(staging.original(2, 2));
    });

    it("a value shown shortened is never copied (it would write the cut text); the toast says why", () => {
      const { staging } = setup();
      fill({ x: 1, y: 2, width: 1, height: 1 }, { x: 1, y: 1, width: 1, height: 2 });
      expect(staging.hasChanges).toBe(false);
      expect(useUi.getState().toasts.at(-1)?.text).toMatch(/^Not filled: 1 cell whose source value is shortened in the grid/);
    });

    it("locked cells are skipped and reported; DEFAULT is not copied onto existing rows", () => {
      const { staging } = setup();
      // id is an identity column: locked.
      fill({ x: 0, y: 0, width: 1, height: 1 }, { x: 0, y: 0, width: 1, height: 2 });
      expect(staging.hasChanges).toBe(false);
      expect(useUi.getState().toasts.at(-1)?.text).toBe("Not filled: 1 cell that cannot be changed (identity values are generated by the server).");
      act(() => void staging.addRow(new Map([[2, { value: null, isDefault: true }]])));
      fill({ x: 2, y: 3, width: 1, height: 1 }, { x: 2, y: 2, width: 1, height: 2 });
      expect(staging.cell(ex(2), 2).staged).toBe(false);
      expect(useUi.getState().toasts.at(-1)?.text).toMatch(/1 cell whose source is DEFAULT, which only new rows can take/);
    });

    it("while rows are loading nothing is filled", () => {
      const rs = new ArrowResultSet(0);
      rs.append(build().batches[0]);
      const staging = new GridStaging(editFor(), rs);
      render(<ResultGrid rs={rs} executionId="e1" staging={staging} />);
      const e = fill({ x: 2, y: 0, width: 1, height: 1 }, { x: 2, y: 0, width: 1, height: 2 });
      expect(e.preventDefault).toHaveBeenCalled();
      expect(staging.hasChanges).toBe(false);
      expect(useUi.getState().toasts.at(-1)?.text).toBe("Wait for all rows to arrive before filling.");
    });

    it("a drag over more than the limit is refused with a message", () => {
      const { staging } = setup();
      fill({ x: 2, y: 0, width: 1, height: 1 }, { x: 0, y: 0, width: 4, height: 25_001 });
      expect(staging.hasChanges).toBe(false);
      expect(useUi.getState().toasts.at(-1)?.text).toMatch(/^A fill can write up to 100,000 cells/);
    });

    it("a refused fill (over the limit, or rows still loading) leaves the selection on the source, not the dragged area", () => {
      // Regression: Glide widens the selection over the dragged area after onFillPattern, refused or not.
      const pattern = { x: 2, y: 0, width: 1, height: 1 };
      const select = (range: typeof pattern) => act(() => P().onGridSelectionChange({
        columns: CompactSelection.empty(), rows: CompactSelection.empty(), current: { cell: [range.x, range.y], range, rangeStack: [] },
      }));
      setup();
      select(pattern);
      const dest = { x: 0, y: 0, width: 4, height: 25_001 };
      fill(pattern, dest);
      select(dest); // what Glide sets right after the refused fill
      expect(P().gridSelection.current.range).toEqual(pattern);
      // The next selection change is the user's own again.
      select({ x: 1, y: 1, width: 2, height: 2 });
      expect(P().gridSelection.current.range).toEqual({ x: 1, y: 1, width: 2, height: 2 });
      cleanup();
      const rs = new ArrowResultSet(0);
      rs.append(build().batches[0]);
      render(<ResultGrid rs={rs} executionId="e1" staging={new GridStaging(editFor(), rs)} />);
      select(pattern);
      fill(pattern, { x: 2, y: 0, width: 1, height: 3 });
      select({ x: 2, y: 0, width: 1, height: 3 });
      expect(P().gridSelection.current.range).toEqual(pattern);
    });

    it("a fill that meets locked cells and shortened sources says so in one toast", () => {
      // Regression: one toast came from staging ("1 cell was not changed") and a second one "Not filled: …".
      setup();
      useUi.setState({ toasts: [] });
      const before = 0;
      // Row 2's id (identity: its target on row 1 is locked) and name (shortened in the grid: not copied).
      fill({ x: 0, y: 2, width: 2, height: 1 }, { x: 0, y: 1, width: 2, height: 2 });
      const added = useUi.getState().toasts.slice(before);
      expect(added).toHaveLength(1);
      expect(added[0]).toMatchObject({ kind: "warn" });
      expect(added[0].text).toMatch(/^Not filled: 1 cell that cannot be changed \(identity values are generated by the server\); 1 cell whose source value is shortened in the grid/);
    });

    it("a sideways fill never copies DEFAULT into a column without a default: skipped and counted", () => {
      // Regression: the column showed DEFAULT while the server stored NULL (or refused a NOT NULL column).
      const info = editInfo({
        columns: [
          ...editInfo().columns,
          { ordinal: 3, column: "doc", type: "json", nullable: true, hasDefault: true, generated: false, locked: false, lockReason: null, comparable: false, key: false },
        ],
      });
      const { staging } = setup({ info });
      act(() => void staging.addRow());
      const row = { kind: "inserted" as const, index: 0 };
      // The new row's id (identity) shows DEFAULT; dragged right over name (NOT NULL, no default), qty (no default)
      // and doc (has a default).
      fill({ x: 0, y: 3, width: 1, height: 1 }, { x: 0, y: 3, width: 4, height: 1 });
      expect(staging.cell(row, 1)).toMatchObject({ value: null, staged: true });
      expect(staging.cell(row, 1).isDefault).toBeUndefined();
      expect(staging.cell(row, 2).isDefault).toBeUndefined();
      expect(staging.cell(row, 3)).toMatchObject({ isDefault: true });
      expect(useUi.getState().toasts.at(-1)?.text).toBe("Not filled: 2 cells whose source is DEFAULT, in a column that has no default.");
    });
  });

  it("Ctrl+D duplicates the selected rows as new rows and selects the first copy", () => {
    vi.spyOn(window, "requestAnimationFrame").mockImplementation((f) => (f(0), 0));
    const { staging } = setup();
    act(() => P().onGridSelectionChange({ columns: CompactSelection.empty(), rows: CompactSelection.fromSingleSelection(0), current: undefined }));
    const e = { key: "d", ctrlKey: true, metaKey: false, altKey: false, shiftKey: false, preventDefault: vi.fn(), cancel: vi.fn() };
    act(() => P().onKeyDown(e));
    expect(e.preventDefault).toHaveBeenCalled();
    expect(staging.inserted).toHaveLength(1);
    expect(staging.cell({ kind: "inserted", index: 0 }, 1).value).toBe(staging.cell(ex(0), 1).value);
    expect(scrollTo).toHaveBeenCalledWith(0, 3);
  });

  it("while rows are loading, editing keys and paste stage nothing (undo/redo still work)", () => {
    const rs = new ArrowResultSet(0);
    rs.append(build().batches[0]);
    const staging = new GridStaging(editFor(), rs);
    render(<ResultGrid rs={rs} executionId="e1" staging={staging} />);
    act(() => P().onGridSelectionChange({ current: { cell: [2, 0], range: { x: 2, y: 0, width: 1, height: 1 }, rangeStack: [] }, columns: CompactSelection.empty(), rows: CompactSelection.fromSingleSelection(0) }));
    for (const k of [{ key: "0", ctrlKey: true }, { key: "Delete", ctrlKey: true }, { key: "d", ctrlKey: true }, { key: "Insert", altKey: true }]) {
      const e = { ctrlKey: false, metaKey: false, altKey: false, shiftKey: false, preventDefault: vi.fn(), cancel: vi.fn(), ...k };
      act(() => P().onKeyDown(e));
      expect(e.preventDefault).toHaveBeenCalled();
    }
    act(() => void P().onPaste([1, 0], [["x"]]));
    expect(staging.hasChanges).toBe(false);
    // Delete and Backspace (set NULL) wait for the rows too; Glide's own delete then never runs (cancelled first).
    for (const k of ["Delete", "Backspace"]) {
      const e = { key: k, ctrlKey: false, metaKey: false, altKey: false, shiftKey: false, preventDefault: vi.fn(), cancel: vi.fn() };
      act(() => P().onKeyDown(e));
      expect(e.cancel).toHaveBeenCalled();
    }
    expect(P().onDelete(P().gridSelection)).toBe(false);
    expect(staging.hasChanges).toBe(false);
  });

  describe("setting NULL on existing rows (2026-12-21 audit)", () => {
    const select = (x: number, y: number, width = 1, height = 1) =>
      act(() => P().onGridSelectionChange({ current: { cell: [x, y], range: { x, y, width, height }, rangeStack: [] }, columns: CompactSelection.empty(), rows: CompactSelection.empty() }));
    const press = (k: string, extra: Record<string, unknown> = {}) => {
      const e = { key: k, ctrlKey: false, metaKey: false, altKey: false, shiftKey: false, preventDefault: vi.fn(), cancel: vi.fn(), ...extra };
      act(() => P().onKeyDown(e));
      return e;
    };

    it("typing exactly NULL stages SQL NULL and draws the NULL chip (lower-case null stays text)", () => {
      const { staging } = setup();
      act(() => P().onCellEdited([2, 0], { kind: GridCellKind.Text, data: "NULL", allowOverlay: true }));
      expect(staging.cell(ex(0), 2)).toMatchObject({ value: null, staged: true });
      expect(cell(2, 0)).toMatchObject({ data: "", displayData: "NULL", copyData: "NULL" });
      act(() => P().onCellEdited([1, 0], { kind: GridCellKind.Text, data: "null", allowOverlay: true }));
      expect(staging.cell(ex(0), 1).value).toBe("null");
    });

    it("clearing a number cell stages NULL; clearing a text cell stages ''", () => {
      const { staging } = setup();
      act(() => P().onCellEdited([2, 0], { kind: GridCellKind.Text, data: "", allowOverlay: true }));
      expect(staging.cell(ex(0), 2)).toMatchObject({ value: null, staged: true });
      expect(staging.errorFor(ex(0), 2)).toBeUndefined();
      act(() => P().onCellEdited([1, 0], { kind: GridCellKind.Text, data: "", allowOverlay: true }));
      expect(staging.cell(ex(0), 1)).toMatchObject({ value: "", staged: true });
    });

    it("Delete stages NULL for the selected cells as one undo step, and Glide clears nothing itself", () => {
      const { staging, onStaged } = setup();
      select(2, 0, 1, 2);
      expect(press("Delete").cancel).toHaveBeenCalled(); // Glide's own delete never runs
      expect(staging.cell(ex(0), 2).value).toBeNull();
      expect(staging.edits.get(1)).toBeUndefined(); // row 2's qty is NULL already: nothing to stage
      expect(onStaged).toHaveBeenCalled();
      act(() => void staging.undo());
      expect(staging.hasChanges).toBe(false);
    });

    it("a second Delete (or a held key) on cells already NULL adds no undo step and keeps redo", () => {
      const { staging } = setup();
      select(2, 0);
      press("Delete");
      expect(staging.undoDepth.steps).toBe(1);
      press("Delete");
      press("Backspace");
      expect(staging.undoDepth.steps).toBe(1);
      act(() => void staging.undo());
      expect(staging.canRedo).toBe(true);
      select(2, 1); // row 2's qty is NULL on the server already
      press("Delete");
      expect(staging.canRedo).toBe(true);
      expect(staging.hasChanges).toBe(false);
    });

    it("more cells than a fill may write are refused with a toast (Ctrl+A then Delete on a huge result)", () => {
      const { staging } = setup();
      select(1, 0, 2, Math.ceil(MAX_FILL_CELLS / 2) + 1);
      press("Delete");
      expect(staging.hasChanges).toBe(false);
      expect(useUi.getState().toasts.at(-1)?.text).toBe("Up to 100,000 cells can be set to NULL at once. Select fewer cells, or use an UPDATE statement.");
    });

    it("a new row's column with a default goes back to DEFAULT when its typed value is cleared", () => {
      const info = editFor();
      const { staging } = setup({ info: { ...info, columns: info.columns.map((c) => (c.ordinal === 2 ? { ...c, hasDefault: true } : c)) } });
      act(() => void staging.addRow());
      act(() => P().onCellEdited([2, 3], { kind: GridCellKind.Text, data: "5", allowOverlay: true }));
      expect(staging.cell({ kind: "inserted", index: 0 }, 2).value).toBe("5");
      act(() => P().onCellEdited([2, 3], { kind: GridCellKind.Text, data: "", allowOverlay: true }));
      expect(staging.cell({ kind: "inserted", index: 0 }, 2)).toMatchObject({ value: null, isDefault: true });
      // Typing NULL there is an explicit NULL, not the default.
      act(() => P().onCellEdited([2, 3], { kind: GridCellKind.Text, data: "NULL", allowOverlay: true }));
      expect(staging.cell({ kind: "inserted", index: 0 }, 2).isDefault).toBeFalsy();
    });

    it("rows a paste adds and the cell viewer on a new row follow the same DEFAULT rule", async () => {
      const info = editFor();
      const { staging } = setup({ info: { ...info, columns: info.columns.map((c) => (c.ordinal >= 2 ? { ...c, hasDefault: true } : c)) } });
      act(() => void P().onPaste([1, 3], [["n", ""]])); // row 3 is past the last row: a new row
      expect(staging.inserted).toHaveLength(1);
      expect(staging.cell({ kind: "inserted", index: 0 }, 2)).toMatchObject({ value: null, isDefault: true });
      act(() => void staging.setCell({ kind: "inserted", index: 0 }, 3, { value: '{"a":1}' }));
      await act(async () => P().onCellActivated([3, 3]));
      const d = useUi.getState().dialogs.at(-1) as { onSave: (v: string) => void; value: string };
      expect(d.value).toBe('{"a":1}');
      act(() => d.onSave(""));
      expect(staging.cell({ kind: "inserted", index: 0 }, 3)).toMatchObject({ value: null, isDefault: true });
    });

    it("Backspace (no editor open) does what Delete does", () => {
      const { staging } = setup();
      select(2, 2);
      const e = press("Backspace");
      expect(e.cancel).toHaveBeenCalled();
      expect(staging.cell(ex(2), 2).value).toBeNull();
      // Shift+Backspace or Ctrl+Backspace are not this key.
      act(() => void staging.undo());
      expect(press("Backspace", { ctrlKey: true }).cancel).not.toHaveBeenCalled();
      expect(staging.hasChanges).toBe(false);
    });

    it("Backspace while the cell editor has focus is the editor's own key", () => {
      const { staging } = setup();
      select(2, 0);
      const ta = document.createElement("textarea");
      document.body.append(ta);
      ta.focus();
      const e = press("Backspace");
      ta.remove();
      expect(e.cancel).not.toHaveBeenCalled();
      expect(staging.hasChanges).toBe(false);
    });

    it("Glide's onDelete (also what its cut, Ctrl+X, calls) clears nothing and stages nothing: a cut only copies", () => {
      const { staging } = setup();
      select(2, 0, 1, 2);
      expect(P().onDelete(P().gridSelection)).toBe(false);
      expect(staging.hasChanges).toBe(false);
    });

    it("a locked cell in the selection is skipped with the toast; a NOT NULL column gets NULL and its error", () => {
      const { staging } = setup();
      select(0, 0, 3, 1);
      press("Delete");
      expect(useUi.getState().toasts.at(-1)?.text).toBe("1 cell was not changed: identity values are generated by the server.");
      expect(staging.cell(ex(0), 1).value).toBeNull();
      expect(staging.errorFor(ex(0), 1)).toBe("name does not allow NULL");
      expect(staging.cell(ex(0), 2).value).toBeNull();
    });

    it("Delete with whole rows selected stages nothing and points to Ctrl+Delete and Ctrl+0", () => {
      const { staging } = setup();
      act(() => P().onGridSelectionChange({ columns: CompactSelection.empty(), rows: CompactSelection.fromSingleSelection(0), current: undefined }));
      press("Delete");
      expect(staging.hasChanges).toBe(false);
      expect(useUi.getState().toasts.at(-1)?.text).toBe("Delete sets the selected cells to NULL. To delete rows press Ctrl+Delete; to set whole rows to NULL press Ctrl+0.");
      // Ctrl+0 still sets every cell of a selected row (the editable ones).
      press("0", { ctrlKey: true });
      expect(staging.cell(ex(0), 2).value).toBeNull();
    });

    it("a cell shown shortened can be NULL too, by Delete, Ctrl+0 and the ⋯ menu; typing in it still needs the viewer", () => {
      const { staging, ref } = setup();
      useUi.setState({ toasts: [] });
      const set = [() => press("Delete"), () => press("0", { ctrlKey: true }), () => act(() => ref.current!.setNull!())];
      for (const toNull of set) {
        expect(staging.lockReason(ex(2), 1)).toMatch(/shortened in the grid/);
        select(1, 2);
        toNull();
        expect(staging.cell(ex(2), 1)).toMatchObject({ value: null, staged: true });
        expect(cell(1, 2).displayData).toBe("NULL");
        expect(useUi.getState().toasts).toEqual([]);
        act(() => void staging.undo());
      }
      act(() => P().onCellEdited([1, 2], { kind: "text", data: "typed" }));
      expect(staging.hasChanges).toBe(false);
    });

    it("whole columns selected: Ctrl+0 and the ⋯ menu set them to NULL, Delete says which key does; the limit holds", () => {
      const { staging, ref, rs } = setup();
      const columns = (...at: number[]) => act(() => P().onGridSelectionChange({ columns: at.reduce((s, x) => s.add(x), CompactSelection.empty()), rows: CompactSelection.empty(), current: undefined }));
      const nulls = () => [0, 1, 2].map((r) => [2, 3].map((o) => staging.edits.get(r)?.get(o)?.value));
      columns(2, 3);
      press("Delete");
      expect(staging.hasChanges).toBe(false);
      expect(useUi.getState().toasts.at(-1)?.text).toBe("Delete sets the selected cells to NULL. To set whole columns to NULL press Ctrl+0.");
      press("0", { ctrlKey: true });
      expect(nulls()).toEqual([[null, null], [undefined, null], [null, undefined]]); // what was NULL already is not staged
      act(() => void staging.undo());
      act(() => ref.current!.setNull!());
      expect(staging.counts.updates).toBe(3);
      act(() => void staging.undo());
      vi.spyOn(rs, "visibleRows", "get").mockReturnValue(MAX_FILL_CELLS + 1);
      act(() => staging.addRow()); // the grid renders again and reads the row count
      columns(2);
      press("0", { ctrlKey: true });
      expect(useUi.getState().toasts.at(-1)?.text).toMatch(/^Up to 100,000 cells can be set to NULL at once/);
      expect(staging.counts.updates).toBe(0);
    });

    it("Shift+Enter opens the viewer on any cell, and there the word NULL is saved as text", () => {
      const { staging } = setup();
      useUi.setState({ dialogs: [] });
      select(1, 0);
      const e = press("Enter", { shiftKey: true });
      expect(e.cancel).toHaveBeenCalled(); // Glide's own Shift+Enter opens the inline editor
      const d = useUi.getState().dialogs.at(-1) as unknown as { kind: string; value: string; onSave: (v: string) => void };
      expect(d).toMatchObject({ kind: "cellViewer", value: "one" });
      act(() => d.onSave("NULL"));
      expect(staging.cell(ex(0), 1)).toMatchObject({ value: "NULL", staged: true });
      // A locked cell opens to read; Enter alone and Ctrl+Enter are not this key.
      select(0, 0);
      press("Enter", { shiftKey: true });
      expect((useUi.getState().dialogs.at(-1) as { onSave?: unknown }).onSave).toBeUndefined();
      const open = useUi.getState().dialogs.length;
      for (const init of [{}, { shiftKey: true, ctrlKey: true }]) expect(press("Enter", init).cancel).not.toHaveBeenCalled();
      expect(useUi.getState().dialogs).toHaveLength(open);
    });

    it("Ctrl+0 in the open cell editor closes it without its text and sets NULL; its other keys stay its own", () => {
      const { staging } = setup();
      select(2, 0);
      const portal = document.createElement("div");
      portal.id = "portal";
      document.body.append(portal);
      const keys: string[] = [];
      const Editor = () => createPortal(<textarea defaultValue="99" onKeyDown={(e) => keys.push(e.key)} />, portal);
      latest.overlay = <Editor />;
      try {
        act(() => staging.addRow()); // draws the grid again, now with an open editor
        const box = portal.querySelector("textarea")!;
        box.focus();
        for (const init of [{ key: "0" }, { key: "9", ctrlKey: true }, { key: "0", ctrlKey: true, shiftKey: true }]) fireEvent.keyDown(box, init);
        expect(staging.edits.size).toBe(0);
        // A range around the edited cell stays as it is: only that cell is NULL.
        act(() => P().onGridSelectionChange({ columns: CompactSelection.empty(), rows: CompactSelection.empty(), current: { cell: [2, 0], range: { x: 1, y: 0, width: 2, height: 2 }, rangeStack: [] } }));
        fireEvent.keyDown(box, { key: "0", ctrlKey: true });
        expect(keys).toEqual(["0", "9", "0", "Escape"]);
        expect(staging.cell(ex(0), 2)).toMatchObject({ value: null, staged: true });
        expect([...staging.edits].map(([row, m]) => [row, [...m.keys()]])).toEqual([[0, [2]]]);
      } finally {
        latest.overlay = undefined;
        portal.remove();
      }
    });

    it("the handle's setNull (the ⋯ menu) sets the selection to NULL", () => {
      const { staging, ref } = setup();
      select(2, 0);
      act(() => ref.current!.setNull!());
      expect(staging.cell(ex(0), 2).value).toBeNull();
    });

    it("the handle's setNull with nothing selected says what to do", () => {
      const { staging, ref } = setup();
      act(() => ref.current!.setNull!());
      expect(staging.hasChanges).toBe(false);
      expect(useUi.getState().toasts.at(-1)?.text).toBe("Select the cells to set to NULL first.");
    });

    it("paste: an empty value into a date column stages NULL, into a text column ''", () => {
      const info = editFor();
      const { staging } = setup({ info: { ...info, columns: info.columns.map((c) => (c.ordinal === 2 ? { ...c, type: "date" } : c)) } });
      act(() => void P().onPaste([1, 0], [["", ""]]));
      expect(staging.cell(ex(0), 1).value).toBe("");
      expect(staging.cell(ex(0), 2).value).toBeNull();
      expect(staging.errorFor(ex(0), 2)).toBeUndefined();
    });

    it("the cell viewer keeps the word NULL as text and maps a cleared JSON value to NULL", async () => {
      const { staging } = setup();
      await act(async () => P().onCellActivated([3, 0]));
      const d = useUi.getState().dialogs.at(-1) as { onSave: (v: string) => void; value: string };
      expect(d.value).toBe("{}");
      act(() => d.onSave("NULL"));
      expect(staging.cell(ex(0), 3).value).toBe("NULL");
      act(() => d.onSave(""));
      expect(staging.cell(ex(0), 3).value).toBeNull();
    });

    it("SQLite: a number staged in a dynamically typed column that reads as numbers is right-aligned; text stays left", () => {
      const rs = new ArrowResultSet(0);
      rs.append(makeBatch([
        ...dynamicColumn("id", [[1, "1"], [1, "2"]], 0),
        ...dynamicColumn("qty", [[1, "42"], [0, null]], 1),
        ...dynamicColumn("note", [[3, "a"], [3, "b"]], 2),
      ]));
      rs.finish(false);
      const col = (ordinal: number, column: string, type: string, key = false) => ({ ordinal, column, type, nullable: !key, hasDefault: false, generated: false, locked: key, lockReason: key ? "key" : null, comparable: true, key });
      const staging = new GridStaging(editInfo({ tokenKind: null, tokenColumn: null, columns: [col(0, "id", "INTEGER", true), col(1, "qty", "INTEGER"), col(2, "note", "TEXT")] }), rs, "sqlite");
      render(<ResultGrid rs={rs} executionId="dyn-staged" engine="sqlite" staging={staging} />);
      expect(cell(1, 0).contentAlign).toBe("right");
      act(() => P().onCellEdited([1, 1], { kind: GridCellKind.Text, data: "5", allowOverlay: true }));
      expect(cell(1, 1)).toMatchObject({ data: "5", contentAlign: "right" });
      act(() => P().onCellEdited([1, 1], { kind: GridCellKind.Text, data: "five", allowOverlay: true }));
      expect(cell(1, 1).contentAlign).toBeUndefined();
      act(() => P().onCellEdited([2, 0], { kind: GridCellKind.Text, data: "7", allowOverlay: true }));
      expect(cell(2, 0).contentAlign).toBeUndefined(); // a text column so far
      // A new row written by an apply becomes an existing row with no storage class: its number aligns right as well.
      act(() => {
        staging.discardAll();
        const index = staging.addRow();
        staging.setCell({ kind: "inserted", index }, 1, { value: "8" });
        staging.commit(staging.buildPatch("s1", "dyn-staged", 0), { ok: true, appliedUpdates: 0, appliedInserts: 1, appliedDeletes: 0, insertedKeys: { 0: [{ isNull: false, useDefault: false, text: "3" }] } } as never);
      });
      expect(cell(1, 2)).toMatchObject({ data: "8", contentAlign: "right" });
    });
  });

  it("the cell viewer keeps NULL when saved unchanged", async () => {
    const { staging } = setup();
    act(() => void staging.setCell(ex(0), 3, { value: null }));
    await act(async () => P().onCellActivated([3, 0]));
    const d = useUi.getState().dialogs.at(-1) as { onSave: (v: string) => void; value: string };
    expect(d.value).toBe("");
    act(() => d.onSave(""));
    expect(staging.cell(ex(0), 3).value).toBeNull();
  });

  it("edit mode keeps its own editors: onViewCell is not used while staging", async () => {
    const onViewCell = vi.fn();
    const rs = build();
    const staging = new GridStaging(editFor(), rs, "mssql");
    render(<ResultGrid rs={rs} executionId="e1" staging={staging} onViewCell={onViewCell} />);
    await act(async () => P().onCellActivated([3, 0]));
    expect(onViewCell).not.toHaveBeenCalled();
    expect(useUi.getState().dialogs[0]).toMatchObject({ kind: "cellViewer", language: "json" });
  });

  it("opening cells: inline for plain text, viewer for json with save-through-staging", async () => {
    const { staging } = setup();
    await act(async () => P().onCellActivated([1, 0]));
    expect(useUi.getState().dialogs).toHaveLength(0);
    await act(async () => P().onCellActivated([3, 0]));
    const d = useUi.getState().dialogs[0] as { onSave?: (v: string) => void; language?: string };
    expect(d.language).toBe("json");
    act(() => d.onSave!('{"b":2}'));
    expect(staging.cell(ex(0), 3).value).toBe('{"b":2}');
  });

  // Regression: saving a truncated value from the cell viewer used to be refused by the staging lock, so the edit vanished.
  it("locked cells open a read-only viewer; truncated cells load the full value and can save", async () => {
    const { staging } = setup();
    await act(async () => P().onCellActivated([0, 0]));
    expect((useUi.getState().dialogs[0] as { onSave?: unknown }).onSave).toBeUndefined();
    rpc.mockResolvedValueOnce({ unavailable: true });
    await act(async () => P().onCellActivated([1, 2]));
    expect((useUi.getState().dialogs[1] as { value: string }).value).toContain("Re-run the query to edit it");
    rpc.mockResolvedValueOnce({ value: "AA==", isBinary: true });
    await act(async () => P().onCellActivated([1, 2]));
    // Bytes behind the grid's limit are shown whole and not edited here; they are there, so nothing says "re-run".
    const bytes = useUi.getState().dialogs[2] as { value: string; onSave?: unknown };
    expect(bytes.value).toBe("0x00\n\n— The grid holds only the start of this binary value: change it with an UPDATE statement.");
    expect(bytes.onSave).toBeUndefined();
    rpc.mockResolvedValueOnce({ value: "FULL" });
    await act(async () => P().onCellActivated([1, 2]));
    const d = useUi.getState().dialogs[3] as { value: string; onSave: (v: string) => void };
    expect(d.value).toBe("FULL");
    act(() => d.onSave("edited"));
    expect(staging.cell(ex(2), 1).value).toBe("edited");
    expect(staging.hasChanges).toBe(true);
  });

  it("draws an accent bar on edited cells and a strike through deleted rows", () => {
    const { staging } = setup();
    act(() => {
      staging.setCell(ex(0), 1, { value: "uno" });
      staging.toggleDelete([ex(1)]);
    });
    const ctx = { strokeStyle: "", lineWidth: 0, fillStyle: "", beginPath: vi.fn(), moveTo: vi.fn(), lineTo: vi.fn(), stroke: vi.fn(), fillRect: vi.fn(), save: vi.fn(), restore: vi.fn() };
    const draw = (col: number, row: number) => {
      const content = vi.fn();
      P().drawCell({ ctx, rect: { x: 0, y: 0, width: 100, height: 20 }, col, row }, content);
      expect(content).toHaveBeenCalled();
    };
    draw(1, 0);
    expect(ctx.fillRect).toHaveBeenCalledWith(0, 1, 2, 18);
    draw(1, 1);
    expect(ctx.stroke).toHaveBeenCalledTimes(1);
    draw(9, 0); // column that does not exist
    draw(1, 2);
    expect(ctx.fillRect).toHaveBeenCalledTimes(1);
  });

  // OPEN-ITEMS 2026-12-22: Glide sets the text colour once and keeps it for the cells that follow, so a colour left on the
  // canvas drew the unchanged cell below a changed one in the warning orange (and one below a "###" muted).
  it("a cell's marks leave the canvas as they found it: changed, deleted, and a number that does not fit", () => {
    const { staging } = setup();
    act(() => {
      staging.setCell(ex(0), 1, { value: "uno" });
      staging.toggleDelete([ex(1)]);
    });
    const kept: Record<string, unknown>[] = [];
    const used: string[] = [];
    const state = { fillStyle: "#text", strokeStyle: "#line", lineWidth: 3, textAlign: "start", direction: "inherit", font: "12px x" };
    const ctx = {
      ...state,
      save() { kept.push({ fillStyle: this.fillStyle, strokeStyle: this.strokeStyle, lineWidth: this.lineWidth, textAlign: this.textAlign, direction: this.direction, font: this.font }); },
      restore() { Object.assign(this, kept.pop()); },
      beginPath() {}, moveTo() {}, lineTo() {},
      stroke() { used.push(this.strokeStyle); },
      fillRect() { used.push(this.fillStyle); },
      fillText() { used.push(this.fillStyle); },
      measureText: (t: string) => ({ width: t.length * 7, actualBoundingBoxAscent: 8, actualBoundingBoxDescent: 2 }),
    };
    const theme = { cellHorizontalPadding: 8, baseFontStyle: "12px", fontFamily: "marks", baseFontFull: "12px marks", textDark: "#text", textMedium: "#muted", bgCell: "#fff" };
    const rect = { x: 0, y: 0, width: 40, height: 22 };
    P().drawCell({ ctx, rect, col: 1, row: 0, theme }, vi.fn());
    P().drawCell({ ctx, rect, col: 1, row: 1, theme }, vi.fn());
    drawFitted({ ctx, rect, theme, cell: { kind: GridCellKind.Text, data: "123456789", displayData: "123456789", contentAlign: "right" }, highlighted: false } as never, vi.fn());
    expect(used).toHaveLength(3); // the bar, the strike line, the "###"
    expect(used[2]).toBe("#muted");
    expect(used.slice(0, 2)).not.toContain("#text");
    expect(ctx).toMatchObject(state);
    expect(kept).toEqual([]);
  });

  it("hover tooltips show validation errors and the original value of staged cells", () => {
    const { staging } = setup();
    const hover = (col: number, row: number) => act(() => P().onItemHovered({ kind: "cell", location: [col, row], bounds: { x: 4, y: 20, width: 50, height: 24 } }));
    act(() => void staging.setCell(ex(0), 1, { value: "uno" }));
    hover(1, 0);
    expect(document.querySelector('[role="tooltip"]')!.textContent).toBe("Was: one");
    act(() => void staging.setCell(ex(1), 2, { value: "abc" }));
    hover(2, 1);
    expect(document.querySelector('[role="tooltip"]')!.textContent).toMatch(/\S/);
    hover(1, 1);
    expect(document.querySelector('[role="tooltip"]')).toBeNull();
    hover(1, 50); // below the last row
    expect(document.querySelector('[role="tooltip"]')).toBeNull();
    // The row-number column reports column -1: hovering it must not read rs.columns[-1] (it threw, breaking grid edits).
    expect(() => hover(-1, 0)).not.toThrow();
    expect(document.querySelector('[role="tooltip"]')).toBeNull();
  });

  it("hovering the row-number column (column -1) of a read-only grid shows no tooltip and does not throw", () => {
    render(<ResultGrid rs={build()} executionId="b1" />);
    expect(() => act(() => P().onItemHovered({ kind: "cell", location: [-1, 0], bounds: { x: 0, y: 0, width: 20, height: 22 } }))).not.toThrow();
    expect(document.querySelector('[role="tooltip"]')).toBeNull();
  });

  it("copySelection reads staged values (DEFAULT for defaults)", () => {
    const { staging, ref } = setup();
    act(() => {
      staging.setCell(ex(0), 1, { value: "uno" });
      staging.addRow(new Map([[1, { value: null, isDefault: true }]]));
    });
    act(() => P().onGridSelectionChange({ current: { cell: [1, 0], range: { x: 1, y: 0, width: 1, height: 4 }, rangeStack: [] }, columns: CompactSelection.empty(), rows: CompactSelection.empty() }));
    expect(ref.current!.copySelection(true)).toBe("name\nuno\ntwo\nlines\n" + "x".repeat(400) + "\nDEFAULT");
    expect(ref.current!.copySelection("markdown")).toContain("| name |");
    // An IN list with the start of a shortened text would find other rows, or none: refused, as outside edit mode.
    expect(() => ref.current!.copySelection("in")).toThrow("IN clauses cannot copy truncated cells");
    const names = (height: number) => act(() => P().onGridSelectionChange({ current: { cell: [1, 0], range: { x: 1, y: 0, width: 1, height }, rangeStack: [] }, columns: CompactSelection.empty(), rows: CompactSelection.empty() }));
    names(2);
    expect(ref.current!.copySelection("in")).toContain("IN ('uno', 'two\nlines')");
    // A staged value over the shortened one is whole.
    act(() => void staging.setCell(ex(2), 1, { value: "tres" }, true)); // from the cell viewer, which read the full value
    names(3);
    expect(ref.current!.copySelection("in")).toContain("IN ('uno', 'two\nlines', 'tres')");
    act(() => P().onGridSelectionChange({ columns: CompactSelection.empty(), rows: CompactSelection.fromSingleSelection(0) }));
    expect(ref.current!.copySelection(false)!.split("\t")).toHaveLength(4);
  });

  it("calculates selection stats on grid selection change", () => {
    const onStats = vi.fn();
    const rs = build();
    render(<ResultGrid rs={rs} executionId="e1" onStatsChange={onStats} />);
    // Select 2 numeric cells in column 0 (rows 0 and 1)
    act(() => P().onGridSelectionChange({ current: { cell: [0, 0], range: { x: 0, y: 0, width: 1, height: 2 }, rangeStack: [] }, columns: CompactSelection.empty(), rows: CompactSelection.empty() }));
    expect(onStats).toHaveBeenCalledWith(expect.objectContaining({ count: 2, numericCount: 2, sum: 3, avg: 1.5, min: 1, max: 2 }));
  });

  it("calculates stats when a column is selected via header click", () => {
    const onStats = vi.fn();
    const rs = build();
    render(<ResultGrid rs={rs} executionId="e1" onStatsChange={onStats} />);
    act(() => P().onHeaderClicked(0)); // id column: values [1, 2, 3]
    expect(onStats).toHaveBeenCalledWith(expect.objectContaining({ count: 3, numericCount: 3, sum: 6, avg: 2, min: 1, max: 3 }));
  });

  for (const engine of ["mssql", "pg"] as const) {
    it(`edits stage the same way on ${engine}`, () => {
      const { staging } = setup({ engine });
      act(() => P().onCellEdited([2, 0], { kind: GridCellKind.Text, data: "11", allowOverlay: true }));
      expect(staging.engine).toBe(engine);
      expect(staging.cell(ex(0), 2).value).toBe("11");
    });
  }

  it("committed rows after an apply extend the grid", () => {
    const { staging } = setup();
    act(() => {
      staging.addRow(new Map([[1, { value: "n" }]]));
      staging.commit(staging.buildPatch("s", "e", 0), { ok: true, appliedUpdates: 0, appliedInserts: 1, appliedDeletes: 0 });
    });
    expect(P().rows).toBe(4);
    expect(cell(1, 3).data).toBe("n");
  });

  it("an undone new row takes its selection with it: NULL then changes nothing and Redo stays", () => {
    vi.spyOn(window, "requestAnimationFrame").mockImplementation((f) => (f(0), 0));
    const { staging } = setup();
    const press = (key: string, extra: object) => act(() => P().onKeyDown({ key, preventDefault: vi.fn(), cancel: vi.fn(), ...extra }));
    press("Insert", { altKey: true });
    expect([...P().gridSelection.rows]).toEqual([3]);
    press("z", { ctrlKey: true });
    expect([...P().gridSelection.rows]).toEqual([]);
    press("0", { ctrlKey: true });
    expect([staging.canRedo, staging.hasChanges]).toEqual([true, false]);
    // Several new rows, two of them selected that are not next to each other.
    act(() => staging.batch(() => { for (let i = 0; i < 4; i++) staging.addRow(); }));
    act(() => P().onGridSelectionChange({ columns: CompactSelection.empty(), rows: CompactSelection.fromSingleSelection(1).add(3).add(5) }));
    press("z", { ctrlKey: true });
    expect([...P().gridSelection.rows]).toEqual([1]);
  });

  it("after an Apply the read-only grid keeps what was written: the new value, the added row, the deleted one struck through", () => {
    const rs = build(), staging = new GridStaging(editFor(), rs, "mssql"), h = handle();
    const { rerender } = render(<ResultGrid rs={rs} executionId="e1" staging={staging} handleRef={h} />);
    const before = cell(1, 1).data;
    act(() => {
      staging.setCell(ex(0), 1, { value: "written" });
      staging.toggleDelete([ex(2)]);
      staging.addRow(new Map([[0, { value: "9" }], [1, { value: "n" }]]));
      staging.commit(staging.buildPatch("s", "e", 0), { ok: true, appliedUpdates: 1, appliedInserts: 1, appliedDeletes: 1 });
    });
    rerender(<ResultGrid rs={rs} executionId="e1" written={staging} handleRef={h} />);
    expect([P().rows, cell(1, 0).data, cell(1, 1).data, cell(1, 3).data]).toEqual([4, "written", before, "n"]);
    for (const row of [0, 1, 3]) expect([row, cell(1, row).readonly]).toEqual([row, true]);
    act(() => P().onGridSelectionChange({ columns: CompactSelection.fromSingleSelection(1), rows: CompactSelection.empty() }));
    expect(h.current!.copySelection()!.split("\n").filter((x) => x === "written" || x === "n")).toEqual(["written", "n"]);
    // The added row's other columns were made by the server and never read: a copy says so.
    expect(h.current!.copyNote!()).not.toMatch(/server/);
    act(() => P().onGridSelectionChange({ columns: CompactSelection.empty(), rows: CompactSelection.fromSingleSelection(3) }));
    expect(h.current!.copyNote!()).toMatch(/3 values that the server made are copied as NULL/);
    // Nothing can be changed there: no paste, no NULL.
    act(() => h.current!.setNull!());
    expect(staging.hasChanges).toBe(false);
    // The whole value opens as it was written, with nothing to save.
    const open = vi.spyOn(useUi.getState(), "openDialog").mockImplementation(() => {});
    act(() => void P().onCellActivated([1, 0]));
    expect(open).toHaveBeenCalledWith(expect.objectContaining({ kind: "cellViewer", value: "written" }));
    expect(open.mock.calls[0][0]).not.toHaveProperty("onSave");
    open.mockRestore();
  });
});

it("copies literal NULL as text and rejects oversized formatted copies before reading cells", () => {
  const rs = new ArrowResultSet(0);
  rs.append(makeBatch([{ name: "value", type: new Utf8(), values: ["NULL", null, "O'Reilly"] }]));
  const ref = { current: null as ResultGridHandle | null };
  const { rerender } = render(<ResultGrid rs={rs} executionId="e1" handleRef={ref} />);
  act(() => latest.props.onHeaderClicked(0));
  expect(ref.current!.copySelection("in")).toBe("IN ('NULL', NULL, 'O''Reilly')");
  rs.rowCount = 1_000_000;
  rerender(<ResultGrid rs={rs} executionId="e1" handleRef={ref} />);
  expect(() => ref.current!.copySelection("markdown")).toThrow("50,000 cells");
});

// Stress 2026-12-01: a hidden tab unmounts its grid but keeps its panel, and the handle left in the panel's ref held the
// whole result set through its closures: the result budget released five 1M-row results and freed none (2.26 GB).
it("lets go of the panel's handle when it unmounts, but never clears the handle of a grid shown in its place", () => {
  const ref = { current: null as ResultGridHandle | null };
  const first = build();
  const { rerender, unmount } = render(<ResultGrid key="a" rs={first} executionId="e1" handleRef={ref} />);
  const firstHandle = ref.current;
  expect(firstHandle).not.toBeNull();
  // Another set or run: a new key mounts a new grid while the old one unmounts in the same commit.
  rerender(<ResultGrid key="b" rs={build()} executionId="e2" handleRef={ref} />);
  expect(ref.current).not.toBeNull();
  expect(ref.current).not.toBe(firstHandle);
  unmount();
  expect(ref.current).toBeNull();
});

it.each(["mssql", "pg"] as const)("copies Unicode SQL literals for %s", (engine) => {
  const rs = new ArrowResultSet(0);
  rs.append(makeBatch([{ name: "value", type: new Utf8(), values: ["বাংলা"] }]));
  const ref = { current: null as ResultGridHandle | null };
  render(<ResultGrid rs={rs} executionId="e1" handleRef={ref} engine={engine} />);
  act(() => latest.props.onHeaderClicked(0));
  expect(ref.current!.copySelection("in")).toBe(engine === "mssql" ? "IN (N'বাংলা')" : "IN ('বাংলা')");
});

describe("dynamically typed columns (Phase D0f, SQLite)", () => {
  const dynamicSet = () => {
    const rs = new ArrowResultSet(0);
    rs.append(makeBatch([
      { name: "id", type: new Int32(), values: [1, 2, 3, 4, 5], meta: { "q:typeName": "int", "q:ordinal": "0" } },
      ...dynamicColumn("v", [[1, "42"], [2, "1.5"], [3, "it's"], [0, null], [4, "00ff"]], 1),
    ]));
    rs.finish(false);
    return rs;
  };

  it("never shows the hidden siblings: columns, cells and copies hold the visible columns only", () => {
    const ref = handle();
    render(<ResultGrid rs={dynamicSet()} executionId="e1" handleRef={ref} />);
    expect(P().columns.map((c: { title: string }) => c.title)).toEqual(["id", "v"]);
    expect([0, 1, 2, 3, 4].map((r) => cell(1, r).displayData)).toEqual(["42", "1.5", "it's", "NULL", "00ff"]);
    act(() => P().onGridSelectionChange({ columns: CompactSelection.empty(), rows: CompactSelection.fromSingleSelection(0) }));
    expect(ref.current!.copySelection("headers")).toBe("id\tv\n1\t42");
  });

  it("right-aligns integer and real cells like a number column; text and blob cells stay left", () => {
    render(<ResultGrid rs={dynamicSet()} executionId="e1" />);
    expect([0, 1, 2, 4].map((r) => cell(1, r).contentAlign)).toEqual(["right", "right", undefined, undefined]);
  });

  it("an IN clause follows each cell's class: numbers unquoted, text quoted, NULL as NULL; a blob is refused", () => {
    const ref = handle();
    render(<ResultGrid rs={dynamicSet()} executionId="e1" handleRef={ref} engine="pg" />);
    act(() => P().onGridSelectionChange({ columns: CompactSelection.empty(), rows: CompactSelection.empty(), current: { cell: [1, 0], range: { x: 1, y: 0, width: 1, height: 4 }, rangeStack: [] } }));
    expect(ref.current!.copySelection("in")).toBe("IN (42, 1.5, 'it''s', NULL)");
    act(() => P().onHeaderClicked(1));
    expect(() => ref.current!.copySelection("in")).toThrow("IN clauses cannot copy binary");
  });

  it("after an Apply an IN clause no longer goes by the class of the value before it", () => {
    const rs = dynamicSet(), ref = handle();
    const column = (ordinal: number, name: string, key: boolean) => ({ ordinal, column: name, type: "", nullable: true, hasDefault: false, generated: false, locked: key, lockReason: null, comparable: true, key });
    const staging = new GridStaging({ ...editFor(), keyOrdinals: [0], columns: [column(0, "id", true), column(1, "v", false)] } as never, rs, "sqlite");
    staging.setCell({ kind: "existing", row: 0 }, 1, { value: "7" });
    staging.setCell({ kind: "existing", row: 4 }, 1, { value: null }); // it held a blob
    staging.commit(staging.buildPatch("s", "e", 0), { ok: true, appliedUpdates: 2, appliedInserts: 0, appliedDeletes: 0 } as never);
    render(<ResultGrid rs={rs} executionId="e1" handleRef={ref} written={staging} engine="sqlite" />);
    act(() => P().onHeaderClicked(1));
    expect(ref.current!.copySelection("in")).toBe("IN ('7', 1.5, 'it''s', NULL, NULL)"); // Apply writes text
  });

  it("a text column that is not dynamic still quotes digits in an IN clause and aligns left", () => {
    const rs = new ArrowResultSet(0);
    rs.append(makeBatch([{ name: "code", type: new Utf8(), values: ["42", "7"], meta: { "q:typeName": "nvarchar" } }]));
    const ref = handle();
    render(<ResultGrid rs={rs} executionId="e1" handleRef={ref} engine="pg" />);
    act(() => P().onHeaderClicked(0));
    expect(ref.current!.copySelection("in")).toBe("IN ('42', '7')");
    expect(cell(0, 0).contentAlign).toBeUndefined();
  });
});

describe("cell text ellipsis (Glide 6 clips overflowing text with no mark)", () => {
  // A monospace canvas: Latin 7 px per character, CJK 14 px.
  const fakeCtx = () => {
    const ctx = {
      font: "12px mono", fillStyle: "", textAlign: "start", textBaseline: "middle", direction: "inherit",
      measureText: vi.fn((t: string) => ({ width: [...t].reduce((w, ch) => w + (ch.charCodeAt(0) > 0x24f ? 14 : 7), 0), actualBoundingBoxAscent: 8, actualBoundingBoxDescent: 2 })),
      fillText: vi.fn(), save: vi.fn(), restore: vi.fn(), beginPath: vi.fn(), rect: vi.fn(), clip: vi.fn(),
    };
    return ctx;
  };

  it("keeps text that fits, and measures nothing for Latin text after the font's advance", () => {
    const ctx = fakeCtx();
    ctx.font = "12px latin-a";
    expect(fitText(ctx as never, "hello", 100)).toBe("hello");
    expect(fitText(ctx as never, "x".repeat(14), 100)).toBe("x".repeat(14)); // exactly 98 px
    const cut = fitText(ctx as never, "Acme Global Corporation Ltd", 100);
    expect(cut).toBe("Acme Global C…"); // 13 characters and the ellipsis: 98 px
    expect(cut.length * 7).toBeLessThanOrEqual(100);
    expect(ctx.measureText).toHaveBeenCalledTimes(1); // the advance, once
  });

  it("measures other scripts, never splits a surrogate pair, and leaves a lone … in a cell narrower than two characters", () => {
    const ctx = fakeCtx();
    ctx.font = "12px latin-b";
    const cjk = fitText(ctx as never, "東京都千代田区丸の内", 60);
    expect(cjk.endsWith("…")).toBe(true);
    expect(ctx.measureText.mock.results.length).toBeGreaterThan(1);
    expect([...cjk].reduce((w, ch) => w + (ch.charCodeAt(0) > 0x24f ? 14 : 7), 0)).toBeLessThanOrEqual(60);
    const emoji = fitText(ctx as never, "ab😀😀😀😀😀😀", 40);
    expect(emoji.endsWith("…")).toBe(true);
    const body = emoji.slice(0, -1);
    const last = body.charCodeAt(body.length - 1);
    expect(last >= 0xd800 && last <= 0xdbff).toBe(false);
    expect(fitText(ctx as never, "abcdef", 10)).toBe("…");
    expect(fitText(ctx as never, "abcdef", 3)).toBe("");
  });

  it("draws an overflowing text cell cut with … in its own color and alignment; other cells draw as Glide does", () => {
    const ctx = fakeCtx();
    ctx.font = "12px latin-c";
    const theme = { cellHorizontalPadding: 8, baseFontFull: "12px latin-c", textDark: "#e6edf3" } as never;
    const rect = { x: 0, y: 0, width: 116, height: 24 };
    const content = vi.fn();
    drawFitted({ ctx, rect, theme, cell: { kind: GridCellKind.Text, data: "x", displayData: "Acme Global Corporation Ltd", allowOverlay: true, contentAlign: undefined } } as never, content);
    expect(content).not.toHaveBeenCalled();
    expect(ctx.fillText.mock.calls[0][0]).toBe("Acme Global C…");
    expect(ctx.fillStyle).toBe("#e6edf3");
    drawFitted({ ctx, rect, theme, cell: { kind: GridCellKind.Text, data: "x", displayData: "short", allowOverlay: true } } as never, content);
    drawFitted({ ctx, rect, theme, cell: { kind: GridCellKind.Boolean, data: true, allowOverlay: false } } as never, content);
    expect(content).toHaveBeenCalledTimes(2);
  });

  it("the grid draws with it when read-only (the editing grid adds its marks on top)", () => {
    render(<ResultGrid rs={build()} executionId="e1" />);
    expect(P().drawCell).toBe(drawFitted);
  });
});

/** A ResizeObserver whose callbacks the test fires (`resized`). */
let resized: (() => void)[] = [];
class FakeRO {
  constructor(private f: () => void) {}
  observe() {
    resized.push(this.f);
  }
  disconnect() {
    resized = resized.filter((f) => f !== this.f);
  }
  unobserve() {}
}

describe("Go to column and the footer's column readout", () => {
  afterEach(() => vi.unstubAllGlobals());
  /** 50 rows of four columns, two of them named "id" (a join). */
  function wide(): ArrowResultSet {
    const rs = new ArrowResultSet(0);
    const n = Array.from({ length: 50 }, (_, i) => i);
    rs.append(
      makeBatch([
        { name: "id", type: new Int32(), values: n, meta: { "q:typeName": "int", "q:ordinal": "0" } },
        { name: "name", type: new Utf8(), values: n.map((i) => `n${i}`), meta: { "q:typeName": "nvarchar", "q:ordinal": "1" } },
        { name: "id", type: new Int32(), values: n, meta: { "q:typeName": "int", "q:ordinal": "2" } },
        { name: "qty", type: new Int32(), values: n, meta: { "q:typeName": "int", "q:ordinal": "3" } },
      ]),
    );
    rs.finish(false);
    return rs;
  }

  it("Enter's jump: scrolls to the column on the first visible row when there is no cursor, puts the cursor there and focuses the grid", () => {
    const h = handle();
    render(<ResultGrid rs={wide()} executionId="e1" handleRef={h} />);
    act(() => P().onVisibleRegionChanged({ x: 0, y: 7, width: 4, height: 10 }, 0, 0, {}));
    act(() => h.current!.goToColumn!(2));
    expect(scrollTo).toHaveBeenCalledWith(2, 7); // the first visible row, not row 0
    expect(P().gridSelection.current.cell).toEqual([2, 7]);
    expect(focusGrid).toHaveBeenCalled();
  });

  it("edit mode: Enter held down (on Apply, which focuses the grid) opens no cell editors", () => {
    const rs = wide();
    render(<ResultGrid rs={rs} executionId="e1" staging={new GridStaging(editFor(), rs, "mssql")} />);
    const enter = (repeat: boolean) => {
      const e = { key: "Enter", rawEvent: { repeat }, preventDefault: vi.fn(), cancel: vi.fn() };
      act(() => P().onKeyDown(e));
      return e.cancel.mock.calls.length;
    };
    expect([enter(true), enter(false)]).toEqual([1, 0]);
  });

  describe("startEdit: the edit bar is about to cover the top of the rows", () => {
    /** Rows of 20 px under a 28 px header at y = 100, the view scrolled by `top` px. */
    const at = (top: number) => {
      screen.getByTestId("scroll").scrollTop = top;
      getBounds.mockImplementation((_c: number, r: number) => (r < 0 ? { x: 0, y: 100, width: 50, height: 28 } : { x: 0, y: 128 + r * 20 - top, width: 50, height: 21 }));
    };
    afterEach(() => void getBounds.mockReset());
    const cursor = (row: number) => act(() => P().onGridSelectionChange({ current: { cell: [1, row], range: { x: 1, y: row, width: 1, height: 1 }, rangeStack: [] }, columns: CompactSelection.empty(), rows: CompactSelection.empty() }));

    it("focuses the grid; without a cursor it goes to the first row that stays in sight, not to the covered ones", () => {
      const h = handle();
      render(<ResultGrid rs={wide()} executionId="e1" handleRef={h} />);
      act(() => P().onVisibleRegionChanged({ x: 2, y: 5, width: 4, height: 10 }, 0, 0, {}));
      at(100);
      focusGrid.mockClear();
      let hold: boolean | undefined;
      act(() => void (hold = h.current!.startEdit!(31)));
      expect(hold).toBe(true);
      expect(focusGrid).toHaveBeenCalledTimes(1);
      expect(P().gridSelection.current.cell).toEqual([2, 7]); // rows 5 and 6 lie under the bar's 31 px
    });

    it("the cursor stays where it is; false when its cell would be covered", () => {
      const h = handle();
      render(<ResultGrid rs={wide()} executionId="e1" handleRef={h} />);
      act(() => P().onVisibleRegionChanged({ x: 0, y: 5, width: 4, height: 10 }, 0, 0, {}));
      at(100);
      for (const [row, hold] of [[5, false], [6, false], [7, true], [12, true], [2, true]] as const) { // 2: scrolled away already
        cursor(row);
        let got: boolean | undefined;
        act(() => void (got = h.current!.startEdit!(31)));
        expect([row, got]).toEqual([row, hold]);
        expect(P().gridSelection.current.cell).toEqual([1, row]);
      }
    });

    const none = { columns: CompactSelection.empty(), rows: CompactSelection.empty() };
    const one = (col: number, row: number) => ({ ...none, current: { cell: [col, row], range: { x: col, y: row, width: 1, height: 1 }, rangeStack: [] } });
    /** Glide's click on a cell; true when the grid kept it from opening. */
    const click = (isDoubleClick = false) => {
      const preventDefault = vi.fn();
      act(() => P().onCellClicked([0, 0], { isDoubleClick, preventDefault }));
      return preventDefault.mock.calls.length > 0;
    };
    const key = (k: string, rawEvent?: object) => act(() => P().onKeyDown({ key: k, rawEvent, preventDefault: vi.fn(), cancel: vi.fn() }));
    /** An editable grid at the top of its rows, and Edit pressed on it. */
    const editing = () => {
      const rs = wide(), staging = new GridStaging(editFor(), rs, "mssql"), h = handle();
      const grid = (on: boolean, k = "a") => <ResultGrid key={k} rs={rs} executionId="e1" staging={on ? staging : undefined} handleRef={h} />;
      const { rerender } = render(grid(false));
      const see = () => {
        act(() => P().onVisibleRegionChanged({ x: 0, y: 0, width: 4, height: 10 }, 0, 0, {}));
        at(0);
      };
      see();
      const begin = () => {
        act(() => void h.current!.startEdit!(31));
        rerender(grid(true));
      };
      begin();
      return { h, staging, begin, see, show: (on: boolean, k?: string) => rerender(grid(on, k)), clear: () => act(() => P().onGridSelectionChange(none)) };
    };

    it("the first click on the cell where the focus put the cursor chooses it, the next one opens it", () => {
      const { h, begin, show, clear } = editing();
      expect([h.current!.copySelection(), h.current!.copyNote!()]).toEqual([null, undefined]); // the Copy button asks for a selection
      expect([click(), click()]).toEqual([true, false]);
      expect(h.current!.copySelection()).not.toBeNull();
      clear();
      begin();
      expect(click(true)).toBe(true); // a click soon after the one on Edit counts as a double one for Glide
      clear();
      begin();
      key("ArrowDown");
      expect(click()).toBe(false); // the user moved the cursor: a click on it opens
      cursor(0); // the user's own cursor
      begin();
      expect(click()).toBe(false);
      clear();
      begin();
      act(() => h.current!.goToColumn!(0));
      expect(click()).toBe(false); // Go to column put it there
      clear();
      begin();
      show(false);
      expect(click()).toBe(false); // left edit mode: the read-only grid opens cells as ever
    });

    it("Edit, Cancel, Edit, and a grid mounted again: the cursor nobody chose stays one", () => {
      const { h, begin, see, show } = editing();
      show(false);
      begin();
      expect(h.current!.selectedRefs()).toEqual([]);
      show(true, "b"); // a tab switch, another layout
      see();
      expect(P().gridSelection.current.cell).toEqual([0, 0]);
      expect(h.current!.selectedRefs()).toEqual([]);
      expect(click()).toBe(true);
      expect(h.current!.selectedRefs()).toEqual([{ kind: "existing", row: 0 }]);
    });

    it("Tab, Escape, a modifier alone and Enter's repeats leave it nobody's; a key that works on the cursor takes it", () => {
      const { h } = editing();
      for (const k of ["Tab", "Escape", "Shift", "Control", "Alt", "Meta"]) key(k);
      key("Enter", { repeat: true });
      expect(h.current!.selectedRefs()).toEqual([]);
      key("a");
      expect(h.current!.selectedRefs()).toEqual([{ kind: "existing", row: 0 }]);
    });

    it("a tap or a right click on the cell takes it; a press there before the grid had a cursor is the user's too", () => {
      const { h, clear } = editing();
      const mine = [{ kind: "existing", row: 0 }], canvas = screen.getByTestId("glide");
      click(); // a tap: Glide sends the click first, then the selection
      act(() => P().onGridSelectionChange(one(0, 0)));
      expect(h.current!.selectedRefs()).toEqual(mine);
      clear();
      act(() => P().onGridSelectionChange(one(0, 0)));
      expect(h.current!.selectedRefs()).toEqual([]);
      fireEvent.mouseDown(canvas, { button: 2, clientX: 5, clientY: 135 });
      expect(h.current!.selectedRefs()).toEqual(mine);
      clear();
      act(() => P().onGridSelectionChange(one(0, 0)));
      expect(h.current!.selectedRefs()).toEqual(mine); // the press was on that cell
      clear();
      fireEvent.mouseDown(canvas, { button: 0, clientX: 5, clientY: 215 });
      act(() => P().onGridSelectionChange(one(0, 0))); // the focus of a press on another cell
      expect(h.current!.selectedRefs()).toEqual([]);
    });

    it("scrolled sideways, the cursor goes to the first whole column in sight: at Edit, and with the focus after Apply", () => {
      const h = handle();
      render(<ResultGrid rs={wide()} executionId="e1" handleRef={h} />);
      act(() => P().onVisibleRegionChanged({ x: 1, y: 0, width: 3, height: 10 }, -12, 0, {}));
      at(0);
      act(() => void h.current!.startEdit!(31));
      expect(P().gridSelection.current.cell).toEqual([2, 0]);
      act(() => P().onGridSelectionChange(none));
      act(() => P().onVisibleRegionChanged({ x: 1, y: 0, width: 3, height: 10 }, 0, 0, {}));
      act(() => h.current!.focus!());
      expect(P().gridSelection.current.cell).toEqual([1, 0]);
      expect(h.current!.selectedRefs()).toEqual([]);
    });

    it("the cursor the focus puts is no selection for the bar's Delete rows, Duplicate and NULL; the user's own is", () => {
      const rs = wide(), staging = new GridStaging(editFor(), rs, "mssql");
      const h = handle();
      render(<ResultGrid rs={rs} executionId="e1" staging={staging} handleRef={h} />);
      const empty = { columns: CompactSelection.empty(), rows: CompactSelection.empty() };
      /** Glide's onCanvasFocused with nothing selected: a cursor on the first cell in sight. */
      const focused = () => act(() => P().onGridSelectionChange({ ...empty, current: { cell: [0, 0], range: { x: 0, y: 0, width: 1, height: 1 }, rangeStack: [] } }));
      focused();
      expect(h.current!.selectedRefs()).toEqual([]);
      act(() => h.current!.setNull!());
      expect(staging.hasChanges).toBe(false);
      act(() => P().onCellClicked([0, 0], { isDoubleClick: false, preventDefault: vi.fn() })); // the user takes that cell
      expect(h.current!.selectedRefs()).toEqual([{ kind: "existing", row: 0 }]);
      act(() => P().onGridSelectionChange(empty));
      focused();
      act(() => P().onKeyDown({ key: "ArrowDown", preventDefault: vi.fn(), cancel: vi.fn() })); // or moves from it
      cursor(1);
      expect(h.current!.selectedRefs()).toEqual([{ kind: "existing", row: 1 }]);
      act(() => P().onGridSelectionChange({ ...empty, rows: CompactSelection.fromSingleSelection(0) }));
      expect(h.current!.selectedRefs()).toEqual([{ kind: "existing", row: 0 }]);
    });

    it("at the very top the cursor on the first cell is no choice of the user, and whole rows stay selected", () => {
      const h = handle();
      render(<ResultGrid rs={wide()} executionId="e1" handleRef={h} />);
      act(() => P().onVisibleRegionChanged({ x: 0, y: 0, width: 4, height: 10 }, 0, 0, {}));
      at(0);
      act(() => void h.current!.startEdit!(31));
      expect(P().gridSelection.current.cell).toEqual([0, 0]);
      expect(h.current!.selectedRefs()).toEqual([]);
      at(100);
      act(() => P().onVisibleRegionChanged({ x: 0, y: 5, width: 4, height: 10 }, 0, 0, {}));
      act(() => P().onGridSelectionChange({ current: undefined, columns: CompactSelection.empty(), rows: CompactSelection.fromSingleSelection(20) }));
      act(() => void h.current!.startEdit!(31));
      expect([...P().gridSelection.rows]).toEqual([20]);
      expect(P().gridSelection.current).toBeUndefined();
    });
  });

  it("keeps the cursor's row and any whole-column or whole-row selection", () => {
    const h = handle();
    render(<ResultGrid rs={wide()} executionId="e1" handleRef={h} />);
    act(() => P().onVisibleRegionChanged({ x: 0, y: 3, width: 4, height: 10 }, 0, 0, {}));
    act(() => P().onGridSelectionChange({
      current: { cell: [0, 12], range: { x: 0, y: 12, width: 1, height: 1 }, rangeStack: [] },
      columns: CompactSelection.fromSingleSelection(1), rows: CompactSelection.fromSingleSelection(20),
    }));
    act(() => h.current!.goToColumn!(3));
    expect(scrollTo).toHaveBeenCalledWith(3, 12);
    const sel = P().gridSelection;
    expect(sel.current.cell).toEqual([3, 12]);
    expect([...sel.columns]).toEqual([1]);
    expect([...sel.rows]).toEqual([20]);
  });

  it("Go to column keeps its cursor when the focus makes Glide put one of its own", () => {
    const h = handle();
    render(<ResultGrid rs={wide()} executionId="e1" handleRef={h} />);
    act(() => P().onVisibleRegionChanged({ x: 0, y: 3, width: 4, height: 10 }, 0, 0, {}));
    focusGrid.mockImplementationOnce(() => P().onGridSelectionChange({ current: { cell: [0, 3], range: { x: 0, y: 3, width: 1, height: 1 }, rangeStack: [] }, columns: CompactSelection.empty(), rows: CompactSelection.empty() }));
    act(() => h.current!.goToColumn!(3));
    expect(P().gridSelection.current.cell).toEqual([3, 3]);
    expect(h.current!.selectedRefs()).toHaveLength(1);
  });

  it("an empty result scrolls to the column without placing a cursor; an unknown column does nothing", () => {
    const rs = new ArrowResultSet(0);
    rs.append(makeBatch([{ name: "a", type: new Int32(), values: [] }, { name: "b", type: new Int32(), values: [] }]));
    rs.finish(false);
    const h = handle();
    render(<ResultGrid rs={rs} executionId="e1" handleRef={h} />);
    act(() => h.current!.goToColumn!(1));
    expect(P().gridSelection.current).toBeUndefined();
    scrollTo.mockClear();
    act(() => h.current!.goToColumn!(9));
    expect(scrollTo).not.toHaveBeenCalled();
  });

  it("an empty 40-column set (or a filter that hides every row) scrolls by the summed column offsets", () => {
    // Regression: Glide's scrollTo reads the bounds of row 0, which does not exist, and returns without scrolling.
    const rs = new ArrowResultSet(0);
    rs.append(makeBatch(Array.from({ length: 40 }, (_, i) => ({ name: `column_${i}`, type: new Int32(), values: [] as number[] }))));
    rs.finish(false);
    const h = handle();
    render(<ResultGrid rs={rs} executionId="e-empty" handleRef={h} />);
    const scroll = screen.getByTestId("scroll");
    const marker: number = P().rowMarkers.width;
    const view = 400;
    Object.defineProperty(scroll, "clientWidth", { configurable: true, value: marker + view });
    const off = columnOffsets(P().columns.map((c: { width: number }) => c.width));
    // Right of the view: its right edge lands on the view's right edge.
    act(() => h.current!.goToColumn!(30));
    expect(scroll.scrollLeft).toBe(off[31] - view);
    // Left of the view: its left edge lands on the view's left edge.
    act(() => h.current!.goToColumn!(2));
    expect(scroll.scrollLeft).toBe(off[2]);
    // Already in view: no scroll.
    act(() => h.current!.goToColumn!(3));
    expect(scroll.scrollLeft).toBe(off[2]);
    expect(P().gridSelection.current).toBeUndefined();
  });

  /** Stubs for a band over a 1000 × 600 grid whose scroll area starts at x = 100, rows numbered in 44 px (scale 1). */
  function bandStubs(frames: FrameRequestCallback[], boxLeft = 0) {
    vi.spyOn(window, "requestAnimationFrame").mockImplementation((f) => (frames.push(f), frames.length));
    vi.spyOn(window, "cancelAnimationFrame").mockImplementation(() => {});
    vi.spyOn(HTMLElement.prototype, "getBoundingClientRect").mockImplementation(function (this: HTMLElement) {
      const left = this.hasAttribute("data-q-grid-font") ? boxLeft : 0;
      return { left, right: 1000, top: 0, bottom: 600, x: left, y: 0, width: 1000 - left, height: 600, toJSON: () => ({}) };
    });
    vi.spyOn(HTMLElement.prototype, "clientWidth", "get").mockReturnValue(990);
    vi.spyOn(HTMLElement.prototype, "clientHeight", "get").mockReturnValue(590);
    vi.spyOn(HTMLElement.prototype, "scrollWidth", "get").mockReturnValue(5000);
    getBounds.mockImplementation((col?: number) => col === undefined ? { x: 100, y: 50, width: 5000, height: 2000 }
      : col === -1 ? { x: 100, y: 50, width: 45, height: 28 } : { x: 0, y: 50, width: P().columns[col].width + 1, height: 28 });
    return () => act(() => { for (const f of frames.splice(0)) f(0); });
  }

  it("the band lives in the grid's own stacking context, so the Explorer flyout and Glide's search box paint over it", () => {
    const frames: FrameRequestCallback[] = [];
    // The grid's box starts 60 px into the window (the Explorer beside it): the band is placed within the box.
    const runFrames = bandStubs(frames, 60);
    try {
      const h = handle();
      const { container } = render(<ResultGrid rs={wide()} executionId="e-stack" handleRef={h} />);
      const box = container.querySelector<HTMLElement>("[data-q-grid-font]")!;
      act(() => h.current!.goToColumn!(2));
      runFrames();
      const band = document.querySelector<HTMLElement>("[data-q-col-flash]")!;
      // Regression: the band was the body's last child at z-30, over the flyout (also z-30, earlier in the body).
      expect(band.parentElement).toBe(box);
      expect(box.className).toMatch(/(^| )relative( |$)/);
      expect(box.className).toMatch(/(^| )isolate( |$)/);
      const [w0, w1] = [0, 1].map((c) => P().columns[c].width as number);
      expect([band.style.left, band.style.top]).toEqual([`${144 + w0 + w1 - 60}px`, "50px"]);
    } finally {
      getBounds.mockReset();
    }
  });

  it("the band follows a panel resize while it shows (the grid's ResizeObserver)", () => {
    resized = [];
    vi.stubGlobal("ResizeObserver", FakeRO);
    const frames: FrameRequestCallback[] = [];
    const runFrames = bandStubs(frames);
    try {
      const h = handle();
      render(<ResultGrid rs={wide()} executionId="e-resize" handleRef={h} />);
      act(() => h.current!.goToColumn!(2));
      runFrames();
      const band = document.querySelector<HTMLElement>("[data-q-col-flash]")!;
      expect(band.style.height).toBe("540px");
      // The panel gets shorter: the scroller's client area is 290 px tall now, and the band ends there.
      vi.spyOn(HTMLElement.prototype, "clientHeight", "get").mockReturnValue(290);
      act(() => resized.forEach((f) => f()));
      runFrames();
      expect(band.style.height).toBe("240px");
    } finally {
      getBounds.mockReset();
    }
  });

  it("Reduce visual effects (Appearance) gives the band its calm variant: no pulse, as reduced motion does", () => {
    const frames: FrameRequestCallback[] = [];
    bandStubs(frames);
    try {
      const h = handle();
      render(<ResultGrid rs={wide()} executionId="e-calm" handleRef={h} />);
      act(() => h.current!.goToColumn!(2));
      expect(document.querySelector<HTMLElement>("[data-q-col-flash]")!.classList.contains("q-col-flash-calm")).toBe(false);
      act(() => useSettings.setState({ reducedDecorations: true }));
      act(() => h.current!.goToColumn!(1));
      expect(document.querySelector<HTMLElement>("[data-q-col-flash]")!.className).toBe("q-col-flash q-col-flash-calm");
    } finally {
      useSettings.setState({ reducedDecorations: defaultSettings.reducedDecorations });
      getBounds.mockReset();
    }
  });

  it("a band pulses over the column it lands on: placed once the grid has drawn the scroll, follows it, gone on the next jump or unmount", () => {
    const frames: FrameRequestCallback[] = [];
    vi.spyOn(window, "requestAnimationFrame").mockImplementation((f) => (frames.push(f), frames.length));
    vi.spyOn(window, "cancelAnimationFrame").mockImplementation(() => {});
    const runFrames = () => act(() => { for (const f of frames.splice(0)) f(0); });
    vi.spyOn(HTMLElement.prototype, "getBoundingClientRect").mockReturnValue({ left: 0, right: 1000, top: 0, bottom: 600, x: 0, y: 0, width: 1000, height: 600, toJSON: () => ({}) });
    let scrolled = 0;
    // The scroll area (no cell: live DOM values) starts at x = 100 less the scroll, 400 px tall; column -1 is the row
    // numbers (44 px from x = 100). A cell's own x is Glide's React state, a step behind the scroll: 0 here, never read.
    // The scroller's client area stops 10 px short of the 1000 × 600 box: its scrollbars, never covered.
    vi.spyOn(HTMLElement.prototype, "clientWidth", "get").mockReturnValue(990);
    vi.spyOn(HTMLElement.prototype, "clientHeight", "get").mockReturnValue(590);
    // The scroll area is never shorter than the view (a DOM scrollHeight): 2000 px here, 5000 px wide (scrollWidth too:
    // scale 1). Cells are 1 px wider than their columns, as Glide makes them: never read for the band's size or place.
    vi.spyOn(HTMLElement.prototype, "scrollWidth", "get").mockReturnValue(5000);
    getBounds.mockImplementation((col?: number) => col === undefined ? { x: 100 - scrolled, y: 50, width: 5000, height: 2000 }
      : col === -1 ? { x: 100, y: 50, width: 45, height: 28 } : { x: 0, y: 50, width: P().columns[col].width + 1, height: 28 });
    try {
      const h = handle();
      const { unmount } = render(<ResultGrid rs={wide()} executionId="e1" handleRef={h} />);
      const bands = () => [...document.querySelectorAll<HTMLElement>("[data-q-col-flash]")];
      act(() => h.current!.goToColumn!(2));
      expect(bands()).toHaveLength(1);
      const band = bands()[0];
      expect(band.className).toBe("q-col-flash");
      expect(band.getAttribute("aria-hidden")).toBe("true");
      expect(band.style.visibility).toBe("hidden"); // not over the old scroll position
      runFrames();
      expect(band.style.visibility).toBe("");
      const [w0, w1, w2] = [0, 1, 2].map((c) => P().columns[c].width as number);
      // Right of the 44 px row numbers and columns 0–1; 50 rows run past the view, so down to its client bottom (590).
      expect([band.style.left, band.style.top, band.style.width, band.style.height]).toEqual([`${144 + w0 + w1}px`, "50px", `${w2}px`, "540px"]);
      // A column to the left grows without a scroll (a user resize here; a batch, a font): the band moves with it.
      act(() => P().onColumnResize({ id: "0" }, w0 + 30, 0));
      runFrames();
      expect(band.style.left).toBe(`${174 + w0 + w1}px`);
      act(() => P().onColumnResize({ id: "0" }, w0, 0));
      runFrames();
      expect(band.style.getPropertyValue("--q-flash-head")).toBe("28px");
      // A column running under the vertical scrollbar: the band stops at the client area's edge (990), not the box's.
      scrolled = 144 + w0 + w1 - 980;
      act(() => P().onVisibleRegionChanged({ x: 0, y: 0, width: 4, height: 10 }, 0, 0, {}));
      runFrames();
      expect([band.style.left, band.style.width]).toEqual(["980px", "10px"]);
      // The grid scrolls while the band shows: it follows the column, and stops at the row numbers.
      scrolled = w0 + w1 + 20;
      act(() => P().onVisibleRegionChanged({ x: 0, y: 0, width: 4, height: 10 }, 0, 0, {}));
      runFrames();
      expect([band.style.left, band.style.width]).toEqual(["144px", `${w2 - 20}px`]);
      // Scrolled out of view: hidden, not drawn over the row numbers.
      scrolled = w0 + w1 + w2 + 50;
      act(() => P().onVisibleRegionChanged({ x: 0, y: 0, width: 4, height: 10 }, 0, 0, {}));
      runFrames();
      expect(band.style.visibility).toBe("hidden");
      // Another jump replaces the band; unmounting the grid removes it.
      scrolled = 0;
      act(() => h.current!.goToColumn!(3));
      expect(band.isConnected).toBe(false);
      expect(bands().map((b) => b.dataset.qColFlash)).toEqual(["3"]);
      // Ended on its own: the grid lets it go, and a scroll then schedules no frame for it.
      act(() => bands()[0].dispatchEvent(new Event("animationend")));
      expect(bands()).toHaveLength(0);
      frames.length = 0;
      act(() => P().onVisibleRegionChanged({ x: 0, y: 0, width: 4, height: 10 }, 0, 0, {}));
      expect(frames).toHaveLength(0);
      act(() => h.current!.goToColumn!(1));
      expect(bands()).toHaveLength(1);
      unmount();
      expect(bands()).toHaveLength(0);
    } finally {
      getBounds.mockReset();
    }
  });

  it("the band ends at the last row of a short result, not over the empty space under it", () => {
    const frames: FrameRequestCallback[] = [];
    vi.spyOn(window, "requestAnimationFrame").mockImplementation((f) => (frames.push(f), frames.length));
    vi.spyOn(window, "cancelAnimationFrame").mockImplementation(() => {});
    vi.spyOn(HTMLElement.prototype, "getBoundingClientRect").mockReturnValue({ left: 0, right: 1000, top: 0, bottom: 600, x: 0, y: 0, width: 1000, height: 600, toJSON: () => ({}) });
    vi.spyOn(HTMLElement.prototype, "clientWidth", "get").mockReturnValue(990);
    vi.spyOn(HTMLElement.prototype, "clientHeight", "get").mockReturnValue(590);
    // Three rows in a 590 px view: the scroll area is as tall as the view, the rows end far above it.
    vi.spyOn(HTMLElement.prototype, "scrollWidth", "get").mockReturnValue(5000);
    getBounds.mockImplementation((col?: number) => col === undefined ? { x: 100, y: 50, width: 5000, height: 590 }
      : col === -1 ? { x: 100, y: 50, width: 45, height: 28 } : { x: 0, y: 50, width: P().columns[col].width + 1, height: 28 });
    try {
      const h = handle();
      render(<ResultGrid rs={twelveRowsLike(3)} executionId="e3" handleRef={h} />);
      act(() => h.current!.goToColumn!(1));
      act(() => { for (const f of frames.splice(0)) f(0); });
      const band = document.querySelector<HTMLElement>("[data-q-col-flash]")!;
      expect(band.style.height).toBe(`${28 + 3 * M.row}px`);
    } finally {
      getBounds.mockReset();
    }
  });

  it("a visible-region event writes 'Cols a–b of N' (fully visible columns only) with zero React renders", async () => {
    resized = [];
    vi.stubGlobal("ResizeObserver", FakeRO);
    const rs = wide();
    const store = createVisibleColumns();
    let commits = 0;
    const btn = { current: null as HTMLButtonElement | null };
    render(
      <Profiler id="results" onRender={() => commits++}>
        <ResultGrid rs={rs} executionId="e1" visibleColumns={store} />
        <ColumnReadout store={store} owner={rs} total={rs.columns.length} open={false} onOpen={() => {}} buttonRef={btn} />
      </Profiler>,
    );
    // Before the grid says what it shows: the column count.
    expect(btn.current!.textContent).toBe("4 columns");
    const widths: number[] = P().columns.map((c: { width: number }) => c.width);
    const marker: number = P().rowMarkers.width;
    // Column 0 is cut by 5 px on the left, columns 1 and 2 fit, column 3 is cut on the right.
    Object.defineProperty(screen.getByTestId("scroll"), "clientWidth", { configurable: true, value: marker + widths[0] - 5 + widths[1] + widths[2] + 3 });
    act(() => resized.forEach((f) => f()));
    const before = commits;
    const renders = latest.renders;
    act(() => P().onVisibleRegionChanged({ x: 0, y: 0, width: 4, height: 10 }, -5, 0, {}));
    await waitFor(() => expect(btn.current!.textContent).toBe("Cols 2–3 of 4"));
    expect(commits).toBe(before);
    expect(latest.renders).toBe(renders);
    expect(btn.current!.getAttribute("aria-live")).toBeNull();
  });

  it("a grid that goes away leaves nothing in the panel's store that holds its result set (review: retention)", () => {
    resized = [];
    vi.stubGlobal("ResizeObserver", FakeRO);
    const rs = wide();
    const other = wide();
    const store = createVisibleColumns();
    const btn = { current: null as HTMLButtonElement | null };
    const { unmount } = render(
      <>
        <ResultGrid rs={rs} executionId="e1" visibleColumns={store} />
        <ColumnReadout store={store} owner={rs} total={rs.columns.length} open={false} onOpen={() => {}} buttonRef={btn} />
      </>,
    );
    act(() => P().onVisibleRegionChanged({ x: 0, y: 0, width: 2, height: 10 }, 0, 0, {}));
    expect(store.get()?.owner).toBe(rs);
    // Another set's value is not this grid's to forget.
    store.release(other);
    expect(store.get()?.owner).toBe(rs);
    unmount();
    // The tab is hidden: the panel (and its store) stay, the grid is gone — the store must not keep the rows reachable.
    expect(store.get()).toBeNull();
  });
});

describe("goToColumn helpers", () => {
  const cols = ["order_id", "refund_amount", "fx_rate", "refund_reason", "Refund", "id", "id"].map((name) => ({ name }));
  it("matches case-insensitively by substring, ordered by match position then column order", () => {
    expect(matchColumns(cols, "refund").map((m) => m.col)).toEqual([1, 3, 4]);
    expect(matchColumns(cols, "ID").map((m) => m.col)).toEqual([5, 6, 0]);
    expect(matchColumns(cols, "  ").map((m) => m.col)).toEqual([0, 1, 2, 3, 4, 5, 6]);
    expect(matchColumns(cols, "zzz")).toEqual([]);
  });
  it("describes a column in words: type, primary key, foreign key, nullable", () => {
    expect(columnDetail({ typeName: "int", pk: true, fk: "dbo.c.id", nullable: false })).toBe("int · primary key · foreign key");
    expect(columnDetail({ typeName: "decimal(18,2)", pk: false, fk: null, nullable: true })).toBe("decimal(18,2) · nullable");
  });
  it("fully visible columns: cut columns are left out; one column wider than the view counts alone", () => {
    const off = (w: number[]) => columnOffsets(w);
    expect([...off([10, 20, 5])]).toEqual([0, 10, 30, 35]);
    expect(fullyVisibleColumns({ x: 2, width: 4 }, -10, off([100, 100, 100, 100, 100, 100]), 290)).toEqual({ first: 3, last: 4 });
    expect(fullyVisibleColumns({ x: 0, width: 2 }, 0, off([100, 100]), 250)).toEqual({ first: 0, last: 1 });
    expect(fullyVisibleColumns({ x: 1, width: 1 }, -20, off([100, 900]), 300)).toEqual({ first: 1, last: 1 });
    expect(fullyVisibleColumns({ x: 1, width: 3 }, 0, off([1, 1, 1, 1]), 0)).toEqual({ first: 1, last: 3 });
  });
  it("readout text", () => {
    expect(readoutText(120, null)).toBe("120 columns");
    expect(readoutText(1, null)).toBe("1 column");
    expect(readoutText(1200, { first: 49, last: 56 })).toBe("Cols 50–57 of 1,200");
    expect(readoutText(120, { first: 4, last: 4 })).toBe("Col 5 of 120");
  });
});

// ---- Review fixes (B1, S1–S6, S10): numbers are never cut, Go to column keeps no stray rows, the readout stays current.
describe("number widths read every row (B1)", () => {
  const numPx = (chars: number) => Math.round((chars + 2) * 0.6 * M.font + 2 * M.padding);
  const ints = (n: number, wide: { at: number; value: number }) => Array.from({ length: n }, (_, i) => (i === wide.at ? wide.value : i % 10));

  it("the first batch: a wide number past the first 200 rows sizes the column", () => {
    const rs = new ArrowResultSet(0);
    rs.append(makeBatch([{ name: "n", type: new Int32(), values: ints(1000, { at: 750, value: -1234567890 }), meta: { "q:typeName": "int" } }]));
    rs.finish(false);
    render(<ResultGrid rs={rs} executionId="b1" />);
    expect(P().columns[0].width).toBe(numPx(11));
  });

  it("a later batch: a wide number past its first 200 rows grows the column", () => {
    const rs = new ArrowResultSet(0);
    rs.append(makeBatch([{ name: "n", type: new Int32(), values: [1, 2], meta: { "q:typeName": "int" } }]));
    render(<ResultGrid rs={rs} executionId="b1" />);
    act(() => rs.append(makeBatch([{ name: "n", type: new Int32(), values: ints(5000, { at: 4321, value: 987654321 }), meta: { "q:typeName": "int" } }])));
    expect(P().columns[0].width).toBe(numPx(9));
  });

  it("decimals, big integers, floats and exact-text numbers are measured over every row (the most negative value too)", () => {
    const rs = new ArrowResultSet(0);
    const many = <T,>(n: number, fill: T, at: number, wide: T) => Array.from({ length: n }, (_, i) => (i === at ? wide : fill));
    rs.append(makeBatch([
      { name: "d", type: new Decimal(2, 38, 128), values: [], data: decimalData(many<bigint | null>(600, 100n, 555, -12345678901234n), 2), meta: { "q:typeName": "decimal(38,2)" } },
      { name: "b", type: new Int64(), values: many(600, 1n, 444, 9223372036854775807n), meta: { "q:typeName": "bigint" } },
      { name: "f", type: new Float64(), values: many(600, 1.5, 333, 0.1 + 0.2), meta: { "q:typeName": "float" } },
      { name: "t", type: new Utf8(), values: many(600, "1", 222, "123456789012345678901234567890123456789012"), meta: { "q:typeName": "numeric", "q:numeric": "1" } },
      { name: "z", type: new Int32(), values: many<number | null>(600, null, 599, 7), meta: { "q:typeName": "int" } },
    ]));
    rs.finish(false);
    const widest = (c: number) => rs.numberWidth(c, 0).chars;
    expect(widest(0)).toBe("-123456789012.34".length);
    expect(widest(1)).toBe(19);
    expect(widest(2)).toBe(String(0.1 + 0.2).length);
    expect(widest(3)).toBe(42);
    expect(rs.numberWidth(4, 0)).toEqual({ chars: 1, numbers: 1, others: 0, nulls: 599 });
    render(<ResultGrid rs={rs} executionId="b1" />);
    expect(P().columns[0].width).toBe(numPx(16));
    expect(P().columns[3].width).toBe(numPx(42)); // never capped: a number is never cut
    expect(P().columns[4].width).toBe(numPx(4)); // NULL counts as 4 characters
  });

  it("floats: the length of the shown text, integral or not, negative too; repeated values change nothing", () => {
    const rs = new ArrowResultSet(0);
    const f = (values: (number | null)[]) => ({ name: "f", type: new Float64(), values, meta: { "q:typeName": "float" } });
    const cases: [number[], number][] = [[[1, 2, -1234567, 3], 8], [[0.5, -0.25, 0.5], 5], [[1e21, 1], String(1e21).length], [[-0, 0], 1], [[100, 100, 100], 3]];
    for (const [values] of cases) rs.append(makeBatch([f(values)]));
    cases.forEach(([values, chars], b) => {
      expect(rs.numberWidth(0, b).chars).toBe(chars);
      // The same length formatValue's text has (what the grid draws).
      expect(Math.max(...values.map((_, i) => rs.textPhysical(rs.starts[b] + i, 0)!.length))).toBe(chars);
    });
  });

  it("SQLite: a dynamically typed column whose first 200 rows are NULL is a number column once numbers arrive", () => {
    const cells: [number, string | null][] = Array.from({ length: 400 }, (_, i) => (i < 300 ? [0, null] : [1, i === 350 ? "-98765432109" : "5"]));
    const rs = new ArrowResultSet(0);
    rs.append(makeBatch(dynamicColumn("v", cells, 0)));
    rs.finish(false);
    render(<ResultGrid rs={rs} executionId="b1" />);
    expect(P().columns[0].width).toBe(numPx(12));
    // Its title sits over the right-aligned numbers.
    const { ctx, texts } = headerCtx();
    P().drawHeader({ ctx, columnIndex: 0, menuBounds: { x: 70, y: 0, width: 30, height: 28 }, isHovered: false, isSelected: false, theme: headerTheme("dyn-null"), rect: { x: 0, y: 0, width: 100, height: 28 } }, vi.fn());
    expect(texts[0].x).toBeCloseTo(100 - 8 - 7);
  });

  it("SQLite: a batch whose number cells sit beside text keeps the text cap (its numbers draw ### when too wide)", () => {
    const rs = new ArrowResultSet(0);
    rs.append(makeBatch(dynamicColumn("v", [[3, "ab"], [1, "1"]], 0)));
    render(<ResultGrid rs={rs} executionId="b1" />);
    const w = P().columns[0].width;
    act(() => rs.append(makeBatch(dynamicColumn("v", [[3, "x"], [1, "1".repeat(60)]], 0))));
    expect(P().columns[0].width).toBe(w);
  });

  it("a staged value wider than its number column grows it once; a narrower one never shrinks it", () => {
    const rs = build();
    const staging = new GridStaging(editFor(), rs, "mssql");
    render(<ResultGrid rs={rs} executionId="b1" staging={staging} />);
    const before = P().columns[2].width;
    act(() => P().onCellEdited([2, 0], { kind: GridCellKind.Text, data: "123456789012", displayData: "", allowOverlay: true }));
    expect(P().columns[2].width).toBe(numPx(12));
    expect(P().columns[2].width).toBeGreaterThan(before);
    act(() => P().onCellEdited([2, 0], { kind: GridCellKind.Text, data: "1", displayData: "", allowOverlay: true }));
    expect(P().columns[2].width).toBe(numPx(12));
    // A user's width still wins.
    act(() => P().onColumnResize({ id: "2" }, 50, 2));
    act(() => P().onCellEdited([2, 1], { kind: GridCellKind.Text, data: "12345678901234567890", displayData: "", allowOverlay: true }));
    expect(P().columns[2].width).toBe(50);
  });

  it("a number that still does not fit draws ### in the muted ink, never a cut number; its tooltip holds the value", () => {
    const { ctx, texts } = headerCtx();
    const content = vi.fn();
    const theme = { cellHorizontalPadding: 8, baseFontFull: "12px num-overflow", textDark: "#fg", textMedium: "#muted", baseFontStyle: "12px", fontFamily: "mono" };
    drawFitted({ ctx, rect: { x: 0, y: 0, width: 60, height: 22 }, theme, cell: { kind: GridCellKind.Text, data: "1234567890123", displayData: "1234567890123", allowOverlay: true, contentAlign: "right" } } as never, content);
    expect(content).not.toHaveBeenCalled();
    expect(texts.map((t) => [t.text, t.fill])).toEqual([[NUMBER_OVERFLOW, "#muted"]]);
    expect(texts.some((t) => t.text.includes("…"))).toBe(false);
    // A left-aligned text cell is still cut with "…".
    const text = headerCtx();
    drawFitted({ ctx: text.ctx, rect: { x: 0, y: 0, width: 60, height: 22 }, theme, cell: { kind: GridCellKind.Text, data: "x", displayData: "abcdefghijklmnop", allowOverlay: true } } as never, vi.fn());
    expect(text.texts[0].text.endsWith("…")).toBe(true);
    // The grid's tooltip shows the whole number over a ### cell.
    render(<ResultGrid rs={build()} executionId="b1" />);
    act(() => P().onItemHovered({ kind: "cell", location: [2, 2], bounds: { x: 0, y: 0, width: 20, height: 22 } }));
    expect(document.querySelector('[role="tooltip"]')!.textContent).toBe("30");
  });

  it("### takes the cell's own text color on a selected or tinted cell (muted on --q-sel is under 4.5:1)", () => {
    const theme = { cellHorizontalPadding: 8, baseFontFull: "12px num-ink", textDark: "#fg", textMedium: "#muted", bgCell: "#bg", baseFontStyle: "12px", fontFamily: "mono" };
    const num = { kind: GridCellKind.Text, data: "1234567890123", displayData: "1234567890123", allowOverlay: true, contentAlign: "right" };
    const ink = (extra: object, cell: object = num) => {
      const { ctx, texts } = headerCtx();
      drawFitted({ ctx, rect: { x: 0, y: 0, width: 60, height: 22 }, theme, cell, ...extra } as never, vi.fn());
      return texts.map((t) => [t.text, t.fill]);
    };
    expect(ink({})).toEqual([[NUMBER_OVERFLOW, "#muted"]]);
    expect(ink({ highlighted: true })).toEqual([[NUMBER_OVERFLOW, "#fg"]]);
    expect(ink({ cellFillColor: "#search-hit" })).toEqual([[NUMBER_OVERFLOW, "#fg"]]);
    expect(ink({}, { ...num, themeOverride: { bgCell: "#staged" } })).toEqual([[NUMBER_OVERFLOW, "#fg"]]);
  });

  it("a number cell without a value — (default) on a new row, … while unknown — is cut like text, never ###", () => {
    const theme = { cellHorizontalPadding: 8, baseFontFull: "12px num-default", textDark: "#fg", textMedium: "#muted", baseFontStyle: "12px", fontFamily: "mono" };
    for (const shown of ["(default)", "(default) and more words"]) {
      const { ctx, texts } = headerCtx();
      drawFitted({ ctx, rect: { x: 0, y: 0, width: 50, height: 22 }, theme, cell: { kind: GridCellKind.Text, data: "", displayData: shown, allowOverlay: false, readonly: true, contentAlign: "right" } } as never, vi.fn());
      expect(texts.map((t) => t.text)).not.toContain(NUMBER_OVERFLOW);
      expect(texts[0].text.endsWith("…")).toBe(true);
    }
  });
});

describe("header names keep their end (S3) and wide characters count double (S4)", () => {
  it("long names get their whole width; cut narrower by the user, similar names keep their ends", () => {
    const rs = new ArrowResultSet(0);
    rs.append(makeBatch([
      { name: "customer_address_line1", type: new Utf8(), values: ["a"], meta: { "q:typeName": "varchar" } },
      { name: "customer_address_line2", type: new Utf8(), values: ["b"], meta: { "q:typeName": "varchar" } },
    ]));
    rs.finish(false);
    render(<ResultGrid rs={rs} executionId="s3" />);
    expect(P().columns[0].width).toBe(labelPx(22));
    const draw = (col: number) => {
      const { ctx, texts } = headerCtx();
      // 12 characters of room at 7 px.
      P().drawHeader({ ctx, columnIndex: col, menuBounds: { x: 200, y: 0, width: 30, height: 28 }, isHovered: false, isSelected: false, theme: headerTheme("mid-cut"), rect: { x: 0, y: 0, width: 16 + 12 * 7, height: 28 } }, vi.fn());
      return texts[0].text;
    };
    expect(draw(0)).toBe("custom…line1");
    expect(draw(1)).toBe("custom…line2");
  });

  it("fitMiddle keeps the start and the end, never splits a surrogate pair, and leaves short text alone", () => {
    const ctx = { font: "", measureText: (t: string) => ({ width: [...t].reduce((w, ch) => w + (ch.charCodeAt(0) > 0x24f ? 14 : 7), 0) }) } as never;
    expect(fitMiddle(ctx, "short", 100, "10px fm-a")).toBe("short");
    expect(fitMiddle(ctx, "abcdefghijklmnop", 70, "10px fm-a")).toBe("abcde…mnop");
    const emoji = fitMiddle(ctx, "a😀😀😀😀😀😀😀😀b", 60, "10px fm-b");
    expect(emoji).toContain("…");
    for (const part of emoji.split("…")) {
      const first = part.charCodeAt(0), last = part.charCodeAt(part.length - 1);
      expect(first >= 0xdc00 && first <= 0xdfff).toBe(false);
      expect(last >= 0xd800 && last <= 0xdbff).toBe(false);
    }
  });

  it("BMP emoji with emoji presentation take two advances (a code-point table), and a variation selector 16 widens the one before it", () => {
    // Regression: these counted one, so "is_⭐" was fitted one advance short and cut to "…" when sorted or hovered.
    for (const e of ["⭐", "⌚", "⌛", "⏩", "⏰", "⏳", "◽", "⬛", "⬜", "⭕"]) expect(advances(e)).toBe(2);
    expect(advances("is_⭐")).toBe(5);
    // Not emoji by default (text presentation): one advance; with VS16 (U+FE0F) they draw as emoji, two.
    for (const t of ["⬆", "↔", "©"]) {
      expect(advances(t)).toBe(1);
      expect(advances(`${t}️`)).toBe(2);
    }
    // An emoji already counted two does not grow with VS16; other variation selectors draw nothing.
    expect(advances("⭐️")).toBe(2);
    expect(advances("a︎")).toBe(1);
    // Neighbours of the table's ranges stay one.
    for (const t of ["⌙", "⌜", "⏨", "⏱", "◼", "⬚", "⭏", "⭖"]) expect(advances(t)).toBe(1);
  });

  it("CJK, fullwidth and emoji take two advances when sizing; Latin one", () => {
    expect(advances("abc")).toBe(3);
    expect(advances("東京都")).toBe(6);
    expect(advances("ＡＢ")).toBe(4);
    expect(advances("한글")).toBe(4);
    expect(advances("a😀")).toBe(3);
    expect(advances("é—")).toBe(2);
    const rs = new ArrowResultSet(0);
    rs.append(makeBatch([
      { name: "c", type: new Utf8(), values: ["東京都千代田区"], meta: { "q:typeName": "nvarchar" } },
      { name: "l", type: new Utf8(), values: ["abcdefg"], meta: { "q:typeName": "nvarchar" } },
    ]));
    rs.finish(false);
    render(<ResultGrid rs={rs} executionId="s4" />);
    expect(P().columns[0].width).toBe(Math.round(14 * 0.6 * M.font + 2 * M.padding));
    expect(P().columns[1].width).toBe(Math.round(7 * 0.6 * M.font + 2 * M.padding));
  });
});

describe("a finished set without rows (S2)", () => {
  it("fits the whole column name before the set finishes and after (the title never narrows when rows come)", () => {
    const rs = new ArrowResultSet(0);
    rs.append(makeBatch([{ name: "customer_lifetime_value_bucket", type: new Int32(), values: [], meta: { "q:typeName": "int", "q:pk": "1" } }]));
    render(<ResultGrid rs={rs} executionId="s2" />);
    const whole = labelPx(30, LEAD);
    expect(whole).toBeGreaterThan(Math.round((64 * M.font) / 12)); // the type's width alone would cut it
    expect(P().columns[0].width).toBe(whole);
    act(() => rs.finish(false));
    expect(P().columns[0].width).toBe(whole);
  });
});

/** `n` rows of an id and a name column. */
function twelveRowsLike(n: number) {
  const rs = new ArrowResultSet(0);
  const v = Array.from({ length: n }, (_, i) => i);
  rs.append(makeBatch([
    { name: "id", type: new Int32(), values: v, meta: { "q:typeName": "int", "q:ordinal": "0" } },
    { name: "name", type: new Utf8(), values: v.map((i) => `n${i}`), meta: { "q:typeName": "nvarchar", "q:ordinal": "1" } },
  ]));
  rs.finish(false);
  return rs;
}

function twelveRows() {
  const rs = new ArrowResultSet(0);
  const n = Array.from({ length: 12 }, (_, i) => i);
  rs.append(makeBatch([
    { name: "id", type: new Int32(), values: n, meta: { "q:pk": "1", "q:typeName": "int", "q:ordinal": "0" } },
    { name: "name", type: new Utf8(), values: n.map((i) => `n${i}`), meta: { "q:typeName": "nvarchar", "q:ordinal": "1" } },
    { name: "qty", type: new Int32(), values: n, meta: { "q:typeName": "int", "q:ordinal": "2" } },
  ]));
  rs.finish(false);
  return rs;
}
const existing = (row: number) => ({ kind: "existing" as const, row });

describe("Go to column with whole rows selected (S1)", () => {
  const key = (k: string, extra: Record<string, unknown> = {}) => act(() => P().onKeyDown({ key: k, ctrlKey: false, metaKey: false, altKey: false, shiftKey: false, preventDefault: vi.fn(), cancel: vi.fn(), ...extra }));

  it("rows 5 and 9 selected, Go to column on row 3: the rows are dropped, so Ctrl+Delete marks only row 3", () => {
    const rs = twelveRows();
    const staging = new GridStaging(editInfo(), rs, "mssql");
    const h = handle();
    render(<ResultGrid rs={rs} executionId="s1" staging={staging} handleRef={h} />);
    act(() => P().onVisibleRegionChanged({ x: 0, y: 3, width: 3, height: 8 }, 0, 0, {}));
    act(() => P().onGridSelectionChange({ columns: CompactSelection.fromSingleSelection(2), rows: CompactSelection.empty().add(5).add(9) }));
    act(() => h.current!.goToColumn!(1));
    const sel = P().gridSelection;
    expect(sel.current.cell).toEqual([1, 3]);
    expect([...sel.rows]).toEqual([]);
    expect([...sel.columns]).toEqual([2]); // whole columns stay
    key("Delete", { ctrlKey: true });
    expect([...staging.deleted]).toEqual([3]);
  });
});

describe.each(EngineValues)("Go to column, then paste in edit mode (%s)", (engine) => {
  it("the paste lands on the cell Go to column put the cursor on", () => {
    const rs = twelveRows();
    const staging = new GridStaging(editInfo(), rs, engine);
    const h = handle();
    render(<ResultGrid rs={rs} executionId="p1" staging={staging} handleRef={h} engine={engine} />);
    act(() => P().onVisibleRegionChanged({ x: 0, y: 4, width: 3, height: 8 }, 0, 0, {}));
    act(() => h.current!.goToColumn!(1));
    const target = P().gridSelection.current.cell;
    expect(target).toEqual([1, 4]);
    act(() => P().onPaste(target, [["pasted", "77"]]));
    expect(staging.cell(existing(4), 1).value).toBe("pasted");
    expect(staging.cell(existing(4), 2).value).toBe("77");
    expect(staging.cell(existing(3), 1).value).toBe("n3");
  });

  it("with a filter, the cursor's row is the visible (view) row and the paste reaches the row shown there", () => {
    const rs = twelveRows();
    act(() => rs.setFilter("n1", [1])); // view rows 0, 1, 2 = physical rows 1, 10, 11
    const staging = new GridStaging(editInfo(), rs, engine);
    const h = handle();
    render(<ResultGrid rs={rs} executionId="p2" staging={staging} handleRef={h} engine={engine} />);
    act(() => P().onVisibleRegionChanged({ x: 0, y: 1, width: 3, height: 3 }, 0, 0, {}));
    act(() => h.current!.goToColumn!(2));
    expect(scrollTo).toHaveBeenCalledWith(2, 1);
    const target = P().gridSelection.current.cell;
    expect(target).toEqual([2, 1]);
    act(() => P().onPaste(target, [["55"]]));
    expect(staging.cell(existing(10), 2).value).toBe("55");
    expect(staging.cell(existing(1), 2).value).toBe("1");
  });
});

describe("the footer readout stays current (S5, S6)", () => {
  afterEach(() => vi.unstubAllGlobals());
  function mount() {
    resized = [];
    vi.stubGlobal("ResizeObserver", FakeRO);
    vi.spyOn(window, "requestAnimationFrame").mockImplementation((f) => (f(0), 0));
    const rs = new ArrowResultSet(0);
    const n = Array.from({ length: 5 }, (_, i) => i);
    rs.append(makeBatch(["a", "b", "c", "d"].map((name) => ({ name, type: new Int32(), values: n, meta: { "q:typeName": "int" } }))));
    rs.finish(false);
    const store = createVisibleColumns();
    const btn = { current: null as HTMLButtonElement | null };
    render(
      <>
        <ResultGrid rs={rs} executionId="r1" visibleColumns={store} />
        <ColumnReadout store={store} owner={rs} total={4} open={false} onOpen={() => {}} buttonRef={btn} />
      </>,
    );
    const scroller = screen.getByTestId("scroll");
    const marker: number = P().rowMarkers.width;
    let width = marker + 48 * 2 + 1; // two 48 px columns fit
    const reads = vi.fn(() => width);
    Object.defineProperty(scroller, "clientWidth", { configurable: true, get: reads });
    act(() => resized.forEach((f) => f()));
    return { btn, reads, setWidth: (w: number) => (width = marker + w) };
  }

  it("a scroll event reads no layout: no querySelector and no clientWidth", () => {
    const { btn, reads } = mount();
    const query = vi.spyOn(Element.prototype, "querySelector");
    reads.mockClear();
    for (let x = 0; x < 3; x++) act(() => P().onVisibleRegionChanged({ x, y: 0, width: 2, height: 5 }, 0, 0, {}));
    expect(query).not.toHaveBeenCalled();
    expect(reads).not.toHaveBeenCalled();
    expect(btn.current!.textContent).toBe("Cols 3–4 of 4");
    query.mockRestore();
  });

  it("a width change or a viewport resize updates the readout without a region event", () => {
    const { btn, setWidth } = mount();
    act(() => P().onVisibleRegionChanged({ x: 0, y: 0, width: 4, height: 5 }, 0, 0, {}));
    expect(btn.current!.textContent).toBe("Cols 1–2 of 4");
    // The user widens column 1: only column 1 still fits whole.
    act(() => P().onColumnResize({ id: "0" }, 90, 0));
    expect(btn.current!.textContent).toBe("Col 1 of 4");
    // The panel grows: four columns fit.
    setWidth(90 + 48 * 3 + 1);
    act(() => resized.forEach((f) => f()));
    expect(btn.current!.textContent).toBe("Cols 1–4 of 4");
  });
});

describe("float columns are read in time-bounded slices (B1 follow-up)", () => {
  const numPx = (chars: number) => Math.round((chars + 2) * 0.6 * M.font + 2 * M.padding);
  /** A frame queue the test runs by hand: what is pending, and what was cancelled. */
  function frames() {
    const pending = new Map<number, FrameRequestCallback>();
    let next = 1;
    vi.spyOn(window, "requestAnimationFrame").mockImplementation((f) => (pending.set(next, f), next++));
    vi.spyOn(window, "cancelAnimationFrame").mockImplementation((id) => void pending.delete(id));
    return {
      pending,
      run() {
        const [[id, f]] = [...pending];
        pending.delete(id);
        act(() => f(0));
      },
    };
  }
  /** `n` float rows of 1.5, one 0.1 + 0.2 (19 characters) at row `at`. */
  const floats = (n: number, at: number) => makeBatch([{ name: "f", type: new Float64(), values: Array.from({ length: n }, (_, i) => (i === at ? 0.1 + 0.2 : 1.5)), meta: { "q:typeName": "float" } }]);

  it("a large float batch is read in several slices within the row budget, and the column grows once when done", () => {
    const q = frames();
    const rs = new ArrowResultSet(0);
    rs.append(floats(60_000, 59_000));
    rs.finish(false);
    const reads: [number, number][] = [];
    const real = rs.numberWidth.bind(rs);
    vi.spyOn(rs, "numberWidth").mockImplementation((c, b, from = 0, to?: number) => {
      reads.push([from, to ?? Infinity]);
      return real(c, b, from, to);
    });
    render(<ResultGrid rs={rs} executionId="fs" />);
    // Nothing read synchronously at batch time: the first rows' width (1.5) holds meanwhile ("###" covers wider ones).
    expect(reads).toEqual([]);
    const first = P().columns[0].width;
    expect(first).toBe(numPx(3)); // "1.5" + 2 characters of headroom
    const slices: number[] = [];
    let columnsBefore = P().columns;
    while (q.pending.size) {
      expect(q.pending.size).toBe(1); // one frame pending at most
      const before = reads.length;
      q.run();
      const slice = reads.slice(before);
      for (const [from, to] of slice) expect(to - from).toBeLessThanOrEqual(SCAN_CHUNK);
      slices.push(slice.reduce((n, [from, to]) => n + to - from, 0));
      if (q.pending.size) {
        expect(P().columns).toBe(columnsBefore); // no width change until the scan is done
        expect(P().columns[0].width).toBe(first);
      }
      columnsBefore = P().columns;
    }
    expect(slices.length).toBeGreaterThanOrEqual(Math.ceil(60_000 / SLICE_ROWS));
    for (const rows of slices) expect(rows).toBeLessThanOrEqual(SLICE_ROWS);
    expect(slices.reduce((a, b) => a + b, 0)).toBe(60_000);
    expect(P().columns[0].width).toBe(numPx(19));
  });

  it("a slice stops once its time budget has passed", () => {
    const q = frames();
    const rs = new ArrowResultSet(0);
    rs.append(floats(20_000, 0));
    rs.finish(false);
    render(<ResultGrid rs={rs} executionId="ft" />);
    const spy = vi.spyOn(rs, "numberWidth");
    let t = 0;
    const clock = vi.spyOn(performance, "now").mockImplementation(() => (t += SLICE_MS / 2.5));
    q.run();
    clock.mockRestore();
    // start, then a check before each chunk: 1.6, 3.2 ms read; 4.8 ms stops.
    expect(spy).toHaveBeenCalledTimes(2);
    expect(q.pending.size).toBe(1);
  });

  it("the column grows once more when a later float batch holds a wider value; a user's width still wins", () => {
    const q = frames();
    const rs = new ArrowResultSet(0);
    rs.append(floats(10, 99));
    render(<ResultGrid rs={rs} executionId="fl" />);
    while (q.pending.size) q.run();
    expect(P().columns[0].width).toBe(numPx(3));
    act(() => rs.append(floats(5_000, 4_000)));
    expect(q.pending.size).toBe(1); // the new batch replaced the frame, never added one
    while (q.pending.size) q.run();
    expect(P().columns[0].width).toBe(numPx(19));
    act(() => P().onColumnResize({ id: "0" }, 60, 0));
    act(() => rs.append(makeBatch([{ name: "f", type: new Float64(), values: [-1.2345678901234567e-300], meta: { "q:typeName": "float" } }])));
    while (q.pending.size) q.run();
    expect(P().columns[0].width).toBe(60);
  });

  it("a released grid cancels its pending scan: no frame is left behind", () => {
    const q = frames();
    const rs = new ArrowResultSet(0);
    rs.append(floats(60_000, 1));
    rs.finish(false);
    const { unmount } = render(<ResultGrid rs={rs} executionId="fr" />);
    q.run();
    expect(q.pending.size).toBe(1);
    unmount();
    expect(q.pending.size).toBe(0);
    expect(window.cancelAnimationFrame).toHaveBeenCalled();
  });
});

// ---- Fonts and readability (ARCHITECTURE §12 "Fonts"): whole-pixel sizes from the grid font, applied by
// src/app/fontEffects.ts once the font has loaded.
describe("grid font", () => {
  const STACK = '"JetBrains Mono Variable", ' + MONO_FALLBACK;
  const rowsSet = (n: number) => {
    const rs = new ArrowResultSet(0);
    const v = Array.from({ length: n }, (_, i) => i);
    rs.append(makeBatch([
      { name: "id", type: new Int32(), values: v, meta: { "q:typeName": "int", "q:ordinal": "0" } },
      { name: "name", type: new Utf8(), values: v.map((i) => `name ${i}`), meta: { "q:typeName": "nvarchar", "q:ordinal": "1" } },
    ]));
    rs.finish(false);
    return rs;
  };

  it("theme font strings are whole pixels at every size, weight and density (no 11.16 px, no float noise)", () => {
    for (let size = 9; size <= 20; size++) {
      for (const density of ["compact", "comfortable"]) {
        for (const weight of ["400", "500", "600"]) {
          const m = metricsAt(size, density, weight);
          const t = gridTheme(gridFontOf(STACK, m, false));
          expect(t.baseFontStyle).toBe(`${weight} ${size}px`);
          expect(t.headerFontStyle).toBe(`600 ${m.header}px`);
          expect(t.markerFontStyle).toBe(`${m.header}px`);
          expect(t.editorFontSize).toBe(`${size}px`);
          expect(t.fontFamily).toBe(STACK);
          expect(Number.isInteger(t.cellHorizontalPadding)).toBe(true);
          for (const f of [t.baseFontStyle, t.headerFontStyle, t.markerFontStyle]) expect(f).toMatch(/^(\d{3} )?\d+px$/);
        }
      }
    }
  });

  it("a mounted grid follows the grid font: theme, row and header height, padding and the data attributes", () => {
    const { container } = render(<ResultGrid rs={build()} executionId="gf" />);
    const box = container.querySelector<HTMLElement>("[data-q-grid-font]")!;
    expect(P().theme).toMatchObject({ baseFontStyle: "400 12px", headerFontStyle: "600 11px", fontFamily: MONO_FALLBACK, cellHorizontalPadding: 8 });
    expect([P().rowHeight, P().headerHeight]).toEqual([22, 26]);
    expect(box.dataset.qGridFont).toBe(`400 12px ${MONO_FALLBACK}`);
    expect(box.dataset.qGridRow).toBe("22");
    const m = metricsAt(16, "compact", "500");
    setGridFont(m, STACK, false);
    expect(P().theme).toMatchObject({ baseFontStyle: "500 16px", headerFontStyle: `600 ${m.header}px`, fontFamily: STACK, cellHorizontalPadding: m.padding });
    expect([P().rowHeight, P().headerHeight]).toEqual([m.row, m.headerRow]);
    expect(box.dataset.qGridFont).toBe(cellFont(STACK, m));
    expect(box.dataset.qGridFont).toBe(`500 16px ${STACK}`);
    expect(box.dataset.qGridRow).toBe(String(m.row));
  });

  it("header marks take the grid font's whole-pixel sizes", () => {
    render(<ResultGrid rs={build()} executionId="gf-marks" />);
    const m = metricsAt(18);
    setGridFont(m);
    const { ctx, texts, strokes } = headerCtx();
    P().drawHeader({ ctx, columnIndex: 1, menuBounds: { x: 170, y: 0, width: 30, height: 28 }, isHovered: false, isSelected: false, theme: headerTheme("gf-marks"), rect: { x: 0, y: 0, width: 200, height: 28 } }, vi.fn());
    expect(texts.map((t) => [t.text, t.font.split(" ").slice(0, 2).join(" ")])).toEqual([["name", "600 10px"], ["?", `400 ${m.header}px`]]);
    // The link sign grows with the font: an 18 px grid draws it in a 21 px box (17 px header × 1.25), then a 3 px gap.
    expect(m.mark).toBe(21);
    const signs = signsOf(strokes, m.mark);
    expect(signs.map((s) => s.sign)).toEqual(["link"]);
    expect(signs[0].x).toBeCloseTo(8);
    expect(strokes[0].width).toBeCloseTo((21 * 1.75) / 24);
    expect(texts[0].x).toBe(8 + m.mark + 3);
  });

  it("fit-to-data widths are worked out again from the stored character counts; a user's width stays", () => {
    const rs = rowsSet(20);
    render(<ResultGrid rs={rs} executionId="gf-fit" />);
    const at = (m: GridMetrics) => [fitWidth(rs.columns[0], 2, true, m), fitWidth(rs.columns[1], 7, false, m)];
    expect([P().columns[0].width, P().columns[1].width]).toEqual(at(M));
    const big = metricsAt(20);
    setGridFont(big);
    expect([P().columns[0].width, P().columns[1].width]).toEqual(at(big));
    expect(P().columns[1].width).toBeGreaterThan(at(M)[1]);
    act(() => P().onColumnResize({ id: "1" }, 300, 1));
    const small = metricsAt(9);
    setGridFont(small);
    expect([P().columns[0].width, P().columns[1].width]).toEqual([at(small)[0], 300]);
    expect(P().columns[0].width).toBeLessThan(at(big)[0]); // a smaller font narrows a fitted column again
  });

  it("keeps the top row when the row height changes, and a grid shown again later starts on that row", () => {
    const frames: FrameRequestCallback[] = [];
    vi.spyOn(window, "requestAnimationFrame").mockImplementation((f) => (frames.push(f), frames.length));
    vi.spyOn(window, "cancelAnimationFrame").mockImplementation(() => {});
    const rs = rowsSet(500);
    const view = render(<ResultGrid rs={rs} executionId="gf-scroll" />);
    const scroll = view.getByTestId("scroll");
    scroll.scrollTop = 40 * 22; // row 40 at the top
    fireEvent.scroll(scroll);
    const m = metricsAt(16, "compact");
    setGridFont(m);
    expect(scrollTo).not.toHaveBeenCalled(); // next frame, once Glide has laid out the new heights
    act(() => frames.splice(0).forEach((f) => f(0)));
    expect(scrollTo).toHaveBeenCalledWith(0, 40, "vertical", 0, 0, { vAlign: "start" });
    // The same font again: nothing moves.
    scrollTo.mockClear();
    setGridFont(m);
    act(() => frames.splice(0).forEach((f) => f(0)));
    expect(scrollTo).not.toHaveBeenCalled();
    // Hidden (unmounted) while the font changes: it mounts on row 40 at the new height.
    view.unmount();
    const compact = metricsAt(10, "compact");
    setGridFont(compact);
    render(<ResultGrid rs={rs} executionId="gf-scroll" />);
    expect(P().scrollOffsetY).toBe(40 * compact.row);
  });

  it("keepTopRow: the nearest row at the old height, moved to the new one; no change, no move", () => {
    const mem = { y: 22 * 7 + 10, rowPx: 22 };
    expect(keepTopRow(mem, 22)).toBeNull();
    expect(keepTopRow(mem, 30)).toBe(7);
    expect(mem).toEqual({ y: 210, rowPx: 30 });
    expect(keepTopRow({ y: 50, rowPx: 0 }, 20)).toBe(0);
  });

  it("keeps the column at the left edge when a new font refits the widths, also for a grid shown again later", () => {
    const frames: FrameRequestCallback[] = [];
    vi.spyOn(window, "requestAnimationFrame").mockImplementation((f) => (frames.push(f), frames.length));
    vi.spyOn(window, "cancelAnimationFrame").mockImplementation(() => {});
    const rs = rowsSet(50);
    const view = render(<ResultGrid rs={rs} executionId="gf-left" />);
    const scroll = view.getByTestId("scroll");
    const before = [P().columns[0].width, P().columns[1].width] as number[];
    // A quarter into the second column.
    scroll.scrollLeft = before[0] + before[1] / 4;
    fireEvent.scroll(scroll);
    const big = metricsAt(20);
    setGridFont(big);
    const after = [P().columns[0].width, P().columns[1].width] as number[];
    expect(after[0]).toBeGreaterThan(before[0]);
    act(() => frames.splice(0).forEach((f) => f(0)));
    expect(scroll.scrollLeft).toBe(Math.round(after[0] + after[1] / 4));
    // Hidden while the font changes: shown again, Glide gets that column's position from the start (it applies
    // scrollOffsetX once its scroller has a size, later than any frame of the grid's).
    view.unmount();
    setGridFont(metricsAt(10));
    render(<ResultGrid rs={rs} executionId="gf-left" />);
    const small = [P().columns[0].width, P().columns[1].width] as number[];
    expect(P().scrollOffsetX).toBe(Math.round(small[0] + small[1] / 4));
  });

  it("a restore still pending when widths change again (a batch, a resize) lands on the column at the newest widths", () => {
    const frames = new Map<number, FrameRequestCallback>();
    let id = 0;
    vi.spyOn(window, "requestAnimationFrame").mockImplementation((f) => (frames.set(++id, f), id));
    vi.spyOn(window, "cancelAnimationFrame").mockImplementation((n) => void frames.delete(n));
    const rs = rowsSet(50);
    const view = render(<ResultGrid rs={rs} executionId="gf-left3" />);
    const scroll = view.getByTestId("scroll");
    const before = [P().columns[0].width, P().columns[1].width] as number[];
    scroll.scrollLeft = before[0] + before[1] / 2;
    fireEvent.scroll(scroll);
    setGridFont(metricsAt(20));
    // Before the frame: the first column is resized.
    act(() => P().onColumnResize({ id: "0" }, 300, 0));
    act(() => [...frames.values()].forEach((f) => f(0)));
    const w = [P().columns[0].width, P().columns[1].width] as number[];
    expect(w[0]).toBe(300);
    expect(scroll.scrollLeft).toBe(Math.round(300 + w[1] / 2));
  });

  it("a result set swapped into the same grid in the frame after a font change leaves no restore pending", () => {
    // Regression (review nit 14): the swap cancelled the restore's frame and left `restoring` set, so a later
    // same-font width change scrolled to keep the column instead of only remembering it (DataCompareTab and
    // ImportWizardDialog swap sets without a key).
    const frames = new Map<number, FrameRequestCallback>();
    let id = 0;
    vi.spyOn(window, "requestAnimationFrame").mockImplementation((f) => (frames.set(++id, f), id));
    vi.spyOn(window, "cancelAnimationFrame").mockImplementation((n) => void frames.delete(n));
    const run = () => act(() => { const fs = [...frames.values()]; frames.clear(); fs.forEach((f) => f(0)); });
    const first = rowsSet(50);
    const view = render(<ResultGrid rs={first} executionId="gf-swap" />);
    const scroll = view.getByTestId("scroll");
    const w = [P().columns[0].width, P().columns[1].width] as number[];
    scroll.scrollLeft = w[0] + w[1] / 2;
    fireEvent.scroll(scroll);
    setGridFont(metricsAt(20)); // a restore waits for the next frame
    view.rerender(<ResultGrid rs={rowsSet(50)} executionId="gf-swap" />); // swapped before it runs
    run();
    // The user scrolls the new set a little, then resizes its first column at the same font: remembered, no scroll.
    scroll.scrollLeft = 10;
    fireEvent.scroll(scroll);
    act(() => P().onColumnResize({ id: "0" }, 300, 0));
    run();
    expect(scroll.scrollLeft).toBe(10);
  });

  it("widths that change at the same font (a user resize) move the remembered left column with them", () => {
    const frames: FrameRequestCallback[] = [];
    vi.spyOn(window, "requestAnimationFrame").mockImplementation((f) => (frames.push(f), frames.length));
    vi.spyOn(window, "cancelAnimationFrame").mockImplementation(() => {});
    const rs = rowsSet(50);
    const view = render(<ResultGrid rs={rs} executionId="gf-left2" />);
    const scroll = view.getByTestId("scroll");
    const w0 = P().columns[0].width as number;
    scroll.scrollLeft = w0 + 5; // just into the second column
    fireEvent.scroll(scroll);
    // The first column grows past the left edge: the edge is now over the first column.
    act(() => P().onColumnResize({ id: "0" }, w0 + 100, 0));
    setGridFont(metricsAt(20));
    act(() => frames.splice(0).forEach((f) => f(0)));
    const first = P().columns[0].width as number;
    expect(scroll.scrollLeft).toBeLessThan(first);
  });

  it("leftColumn / keepLeftColumn: the column under the left edge and how far into it, moved onto new widths", () => {
    const off = columnOffsets([50, 100, 80]);
    expect(leftColumn(0, off)).toEqual({ col: 0, frac: 0 });
    expect(leftColumn(75, off)).toEqual({ col: 1, frac: 0.25 });
    expect(leftColumn(230, off)).toEqual({ col: 2, frac: 1 });
    expect(leftColumn(10, columnOffsets([]))).toEqual({ col: 0, frac: 0 });
    const mem = { x: 75, left: { ...leftColumn(75, off), font: "a" } };
    expect(keepLeftColumn(mem, "a", off)).toBeNull(); // same font: nothing moves
    expect(keepLeftColumn(mem, "b", columnOffsets([60, 200, 80]))).toBe(110);
    expect(mem).toEqual({ x: 110, left: { col: 1, frac: 0.25, font: "b" } });
    // Fewer columns than remembered: the last one.
    expect(keepLeftColumn({ x: 0, left: { col: 5, frac: 0, font: "a" } }, "b", columnOffsets([40, 40]))).toBe(40);
    expect(keepLeftColumn({ x: 0, left: null }, "b", off)).toBeNull();
  });

  it("fitted widths use the grid font's measured character width, not 0.6 em", () => {
    const rs = rowsSet(3);
    const narrow = { ...M, advance: 6.6 }, wide = { ...M, advance: 8.4 };
    const col = rs.columns[1];
    expect(fitWidth(col, 20, false, wide)).toBe(Math.round(20 * 8.4 + 2 * M.padding));
    expect(fitWidth(col, 20, false, narrow)).toBe(Math.round(20 * 6.6 + 2 * M.padding));
    // A grid font measured wider than 0.6 em gets wider fitted columns at once.
    render(<ResultGrid rs={rs} executionId="gf-adv" />);
    const w0 = P().columns[1].width;
    setGridFont({ ...M, advance: M.advance * 1.25, headerAdvance: M.headerAdvance * 1.25 });
    expect(P().columns[1].width).toBeGreaterThan(w0);
  });

  it("Ctrl+wheel over the grid changes the grid font size by one per notch; a plain wheel only scrolls", () => {
    useSettings.setState({ ...defaultSettings, loaded: true });
    try {
      const view = render(<ResultGrid rs={rowsSet(5)} executionId="gf-wheel" />);
      const target = view.getByTestId("glide");
      const wheel = (init: WheelEventInit) => {
        const e = new WheelEvent("wheel", { bubbles: true, cancelable: true, ...init });
        target.dispatchEvent(e);
        return e;
      };
      const size = defaultSettings.gridFontSize;
      // No listener until Ctrl is held: a plain wheel over the grid never waits for the page.
      expect(wheel({ ctrlKey: true, deltaY: -100 }).defaultPrevented).toBe(false);
      expect(useSettings.getState().gridFontSize).toBe(size);
      fireEvent.keyDown(window, { key: "Control", ctrlKey: true });
      expect(wheel({ ctrlKey: true, deltaY: -100 }).defaultPrevented).toBe(true);
      expect(useSettings.getState().gridFontSize).toBe(size + 1);
      wheel({ ctrlKey: true, deltaY: 100 });
      wheel({ ctrlKey: true, deltaY: 100 });
      expect(useSettings.getState().gridFontSize).toBe(size - 1);
      expect(useSettings.getState().editorFontSize).toBe(defaultSettings.editorFontSize);
      expect(wheel({ deltaY: -100 }).defaultPrevented).toBe(false);
      expect(useSettings.getState().gridFontSize).toBe(size - 1);
      // Ctrl let go: the listener is gone again.
      fireEvent.keyUp(window, { key: "Control", ctrlKey: false });
      expect(wheel({ ctrlKey: true, deltaY: -100 }).defaultPrevented).toBe(false);
      fireEvent.keyDown(window, { key: "Control", ctrlKey: true });
      // Unmounted: the listener is gone.
      view.unmount();
      target.dispatchEvent(new WheelEvent("wheel", { bubbles: true, cancelable: true, ctrlKey: true, deltaY: -100 }));
      expect(useSettings.getState().gridFontSize).toBe(size - 1);
    } finally {
      fireEvent.keyUp(window, { key: "Control" });
      useSettings.setState({ ...defaultSettings, loaded: true });
    }
  });

  it("forgets the measured advance when the grid font changes (a string measured before its font loaded)", () => {
    const ctx = { font: "", measureText: vi.fn(() => ({ width: 7 })) };
    const font = "400 12px gf-advance";
    fitText(ctx as never, "x".repeat(40), 100, font);
    fitText(ctx as never, "x".repeat(40), 100, font);
    expect(ctx.measureText).toHaveBeenCalledTimes(1);
    setGridFont(metricsAt(13));
    fitText(ctx as never, "x".repeat(40), 100, font);
    expect(ctx.measureText).toHaveBeenCalledTimes(2);
  });

  it("draws a narrow NULL italic only in a font with a real italic face", () => {
    const narrow = (italic: boolean) => {
      setGridFont(M, STACK, italic);
      const { ctx, texts } = headerCtx();
      drawFitted({ ctx, rect: { x: 0, y: 0, width: 40, height: 22 }, theme: { cellHorizontalPadding: 8, baseFontFull: "12px gf-null", textDark: "#n", textBubble: "#f" }, cell: { kind: GridCellKind.Text, data: "", displayData: "NULL", allowOverlay: false }, highlighted: false } as never, vi.fn());
      return texts[0].font;
    };
    expect(narrow(true)).toBe("italic 12px gf-null");
    expect(narrow(false)).toBe("12px gf-null");
  });

  // ResultGrid's one engine-specific draw path: SQLite's integer / real cells right-aligned like a number column.
  it.each([9, 20])("SQLite: integer and real cells stay right-aligned at grid font %i px, and fit or show ### by that size", (size) => {
    const m = metricsAt(size);
    setGridFont(m);
    const rs = new ArrowResultSet(0);
    rs.append(makeBatch(dynamicColumn("v", [[1, "42"], [2, "1.5"], [3, "it's"], [1, "1234567890123"]], 0)));
    rs.finish(false);
    render(<ResultGrid rs={rs} executionId={`sqlite-${size}`} engine="sqlite" />);
    expect([0, 1, 2, 3].map((r) => cell(0, r).contentAlign)).toEqual(["right", "right", undefined, "right"]);
    expect(P().theme.baseFontStyle).toBe(`400 ${size}px`);
    // The tooltip shows a number only when it does not fit the column at this size (the grid font's advance: 0.6 em
    // until it is measured).
    const fits = (width: number) => {
      act(() => P().onItemHovered({ kind: "cell", location: [0, 3], bounds: { x: 0, y: 0, width, height: m.row } }));
      return document.querySelector('[role="tooltip"]') === null;
    };
    const need = 13 * 0.6 * size + 2 * m.padding;
    expect(fits(Math.ceil(need))).toBe(true);
    expect(fits(Math.floor(need) - 1)).toBe(false);
  });
});

/**
 * A binary value over 64 bytes: the grid draws its start, everything else works with the whole value. Until 2026-12-26
 * the drawn text was copied, duplicated, filled and opened for editing. Binary columns that can be edited: SQL Server
 * binary / varbinary / image, PostgreSQL bytea, CockroachDB BYTES, MySQL / MariaDB / TiDB binary, varbinary and the blob
 * types, DuckDB BLOB, Oracle RAW. SQLite's BLOB columns and Oracle's BLOB, LONG RAW and BFILE are locked, and
 * ClickHouse and Cassandra have no grid edit.
 */
describe("ResultGrid: long binary values", () => {
  const bytes = (n: number, first = 0) => Uint8Array.from({ length: n }, (_, i) => (i + first) & 255);
  const hexOf = (b: Uint8Array) => `0x${[...b].map((x) => x.toString(16).padStart(2, "0").toUpperCase()).join("")}`;
  const A = bytes(100), B = bytes(100, 7), SMALL = bytes(64);
  /** id, img: 100 bytes, 100 other bytes, 64 bytes, a value the sidecar cut, NULL. */
  function images(over: { values?: (Uint8Array | null)[]; cut?: boolean[] } = {}) {
    const values = over.values ?? [A, B, SMALL, bytes(200), null];
    const rs = new ArrowResultSet(0);
    rs.append(makeBatch([
      { name: "id", type: new Int32(), values: values.map((_, i) => i + 1), meta: { "q:pk": "1", "q:typeName": "int", "q:ordinal": "0" } },
      { name: "img", type: new Binary(), values, meta: { "q:typeName": "varbinary", "q:ordinal": "1" } },
      { name: "img__truncated", type: new Bool(), values: over.cut ?? values.map((_, i) => i === 3), meta: { "q:hidden": "flag", "q:of": "img" } },
    ]));
    rs.finish(false);
    return rs;
  }
  const info = () => editInfo({
    columns: [editInfo().columns[0], { ordinal: 1, column: "img", type: "varbinary(max)", nullable: true, hasDefault: false, generated: false, locked: false, lockReason: null, comparable: false, key: false }],
  });
  function setup(rs = images()) {
    const staging = new GridStaging(info(), rs, "mssql");
    const ref = handle();
    render(<ResultGrid rs={rs} executionId="e1" staging={staging} handleRef={ref} />);
    return { rs, staging, ref };
  }
  const ex = (row: number) => ({ kind: "existing" as const, row });
  const select = (x: number, y: number, width: number, height: number) => act(() => P().onGridSelectionChange({
    columns: CompactSelection.empty(), rows: CompactSelection.empty(), current: { cell: [x, y], range: { x, y, width, height }, rangeStack: [] },
  }));
  /** The dialog opened last. */
  const dialog = () => useUi.getState().dialogs.at(-1) as unknown as { value: string; onSave?: (v: string) => void };
  const DRAWN = `${hexOf(SMALL)}…`;

  it("draws the first 64 bytes; Ctrl+C and the Copy button take all of them", () => {
    const ref = handle();
    render(<ResultGrid rs={images()} executionId="e1" handleRef={ref} />);
    expect(cell(1, 0)).toMatchObject({ data: DRAWN, displayData: DRAWN, copyData: hexOf(A) }); // Glide's Ctrl+C reads copyData
    expect(cell(1, 2)).toMatchObject({ displayData: hexOf(SMALL), copyData: hexOf(SMALL) });
    expect(cell(1, 3)).toMatchObject({ copyData: `${hexOf(bytes(200))}…` }); // cut by the sidecar: still marked
    select(1, 0, 1, 2);
    expect(ref.current!.copySelection()).toBe(`${hexOf(A)}\n${hexOf(B)}`);
    expect(ref.current!.copySelection("headers")).toBe(`img\n${hexOf(A)}\n${hexOf(B)}`);
    expect(ref.current!.copySelection("markdown")).toContain(`| ${hexOf(A)} |`);
  });

  it("edit mode copies them whole too", () => {
    const { ref } = setup();
    expect(cell(1, 0)).toMatchObject({ data: DRAWN, displayData: DRAWN, copyData: hexOf(A) });
    select(1, 0, 1, 2);
    expect(ref.current!.copySelection()).toBe(`${hexOf(A)}\n${hexOf(B)}`);
  });

  it("opens in the viewer with every byte, never inline; saving a change keeps the rest of the value", async () => {
    const { staging } = setup();
    expect(cell(1, 0)).toMatchObject({ allowOverlay: false, readonly: false });
    expect(cell(1, 2)).toMatchObject({ allowOverlay: true }); // drawn whole: the inline editor has it whole
    await act(async () => P().onCellActivated([1, 0]));
    expect(rpc).not.toHaveBeenCalled(); // the grid holds it
    expect(dialog().value).toBe(hexOf(A));
    act(() => dialog().onSave!(hexOf(A)));
    expect(staging.hasChanges).toBe(false); // saved unchanged
    act(() => dialog().onSave!(hexOf(A).replace(/63$/, "FF")));
    expect(staging.cell(ex(0), 1).value).toBe(`${hexOf(A).slice(0, -2)}FF`);
    expect(staging.problems()).toEqual([]);
    // The staged value is as long: it opens in the viewer as well, and only its start is drawn, written into the page and
    // shown as the old value; a copy has all of it.
    expect(cell(1, 0)).toMatchObject({ allowOverlay: false, data: DRAWN, displayData: DRAWN, copyData: `${hexOf(A).slice(0, -2)}FF` });
    act(() => P().onItemHovered({ kind: "cell", location: [1, 0], bounds: { x: 0, y: 0, width: 20, height: 22 } }));
    expect(document.querySelector('[role="tooltip"]')!.textContent).toBe(`Was: ${DRAWN}`);
  });

  it("the fill handle and Duplicate copy every byte", () => {
    const { staging } = setup();
    act(() => P().onFillPattern({ patternSource: { x: 1, y: 0, width: 1, height: 1 }, fillDestination: { x: 1, y: 0, width: 1, height: 3 }, preventDefault: vi.fn() }));
    expect([1, 2].map((r) => staging.cell(ex(r), 1).value)).toEqual([hexOf(A), hexOf(A)]);
    act(() => void staging.undo());
    let made: number[] = [];
    act(() => void (made = staging.duplicateRows([ex(1)])));
    expect(staging.cell({ kind: "inserted", index: made[0] }, 1).value).toBe(hexOf(B));
    expect(staging.problems()).toEqual([]);
  });

  it("a fill reads a source once, whatever its type, not once for every cell it fills", () => {
    const { staging } = setup();
    const read = vi.spyOn(staging, "copyable");
    for (const x of [0, 1]) {
      read.mockClear();
      act(() => P().onFillPattern({ patternSource: { x, y: 0, width: 1, height: 1 }, fillDestination: { x, y: 0, width: 1, height: 3 }, preventDefault: vi.fn() }));
      expect(read, `column ${x}`).toHaveBeenCalledTimes(1);
    }
    read.mockRestore();
  });

  it("a value the sidecar cut is not edited, filled or duplicated, and each says why", async () => {
    const { staging } = setup();
    expect(staging.lockReason(ex(3), 1)).toBe("The grid holds only the start of this binary value: change it with an UPDATE statement");
    act(() => P().onFillPattern({ patternSource: { x: 1, y: 3, width: 1, height: 1 }, fillDestination: { x: 1, y: 3, width: 1, height: 2 }, preventDefault: vi.fn() }));
    expect(staging.hasChanges).toBe(false);
    expect(useUi.getState().toasts.at(-1)?.text).toBe("Not filled: 1 cell whose source is a binary value that the grid holds only the start of (use an UPDATE statement).");
    act(() => P().onGridSelectionChange({ columns: CompactSelection.empty(), rows: CompactSelection.fromSingleSelection(3) }));
    act(() => P().onKeyDown({ key: "d", ctrlKey: true, metaKey: false, altKey: false, shiftKey: false, preventDefault: vi.fn(), cancel: vi.fn() }));
    expect(staging.cell({ kind: "inserted", index: 0 }, 1).value).toBeNull();
    expect(useUi.getState().toasts.at(-1)).toMatchObject({ kind: "warn", text: "Not copied: 1 value that the grid holds only shortened. The new row has NULL or the column's default there." });
    // NULL needs no value.
    act(() => void staging.setCell(ex(3), 1, { value: null }, true));
    expect(staging.cell(ex(3), 1)).toMatchObject({ value: null, staged: true });
  });

  it("an IN clause says what to do instead: a binary value can be copied, a shortened one opened", () => {
    const ref = handle();
    render(<ResultGrid rs={images()} executionId="e1" handleRef={ref} engine="mssql" />);
    select(1, 0, 1, 1);
    expect(() => ref.current!.copySelection("in")).toThrow("IN clauses cannot copy binary cells. Use Copy instead.");
    cleanup();
    render(<ResultGrid rs={build()} executionId="e1" handleRef={ref} engine="mssql" />);
    select(1, 2, 1, 1);
    expect(() => ref.current!.copySelection("in")).toThrow("IN clauses cannot copy truncated cells: the grid holds only their start. Open the cell to read the full value.");
  });

  /**
   * Ctrl+C or Ctrl+X with the focus in the grid; whether Glide, which listens on the window, gets it. Chromium sends the
   * event to `target`: the focused element, or text selected elsewhere on the page.
   */
  const press = (type: "copy" | "cut", target: "grid" | "page" = "grid", focus = true) => {
    const el = screen.getByTestId("glide");
    el.tabIndex = 0;
    if (focus) el.focus();
    else el.blur();
    const glide = vi.fn();
    window.addEventListener(type, glide);
    act(() => void (target === "grid" ? el : document.body).dispatchEvent(new Event(type, { bubbles: true, cancelable: true })));
    window.removeEventListener(type, glide);
    return glide.mock.calls.length === 1;
  };
  const WHY = "The selected values are too large to copy at once (more than 64 million characters). Select fewer cells.";

  it("a selection with too many bytes is refused with the reason, by the button, Ctrl+C and Ctrl+X", () => {
    const { rs, ref } = setup();
    vi.spyOn(rs, "binaryLengthPhysical").mockReturnValue(20 * 1024 * 1024);
    select(1, 0, 1, 1);
    expect(press("copy")).toBe(true); // 20 MB: Glide copies
    select(0, 0, 2, 2);
    expect(() => ref.current!.copySelection()).toThrow(WHY);
    for (const [type, target] of [["copy", "grid"], ["cut", "grid"], ["copy", "page"], ["cut", "page"]] as const) {
      useUi.setState({ toasts: [] });
      expect(press(type, target)).toBe(false);
      expect(useUi.getState().toasts).toMatchObject([{ kind: "error", text: WHY }]);
    }
    expect(press("copy", "page", false)).toBe(true); // the focus is elsewhere: not this grid's copy
    select(0, 0, 1, 2); // the ids alone
    expect(press("copy")).toBe(true);
  });

  it("values staged here count for that limit as they are now", () => {
    const { rs, ref, staging } = setup();
    const lengths = vi.spyOn(rs, "binaryLengthPhysical").mockReturnValue(100);
    const long = "x".repeat(23 * 1024 * 1024);
    act(() => staging.setCells([0, 1, 2].map((r) => ({ ref: ex(r), ordinal: 1, cell: { value: long } }))));
    select(1, 0, 1, 2);
    expect(ref.current!.copyNote!()).toBeUndefined();
    expect(press("copy")).toBe(true); // 46 million
    select(1, 0, 1, 3);
    expect(() => ref.current!.copySelection()).toThrow(WHY);
    expect(press("copy")).toBe(false);
    // The other way round: large values that are NULL now.
    lengths.mockReturnValue(20 * 1024 * 1024);
    act(() => staging.setCells([0, 1, 2].map((r) => ({ ref: ex(r), ordinal: 1, cell: { value: null } }))));
    expect(ref.current!.copySelection()).toBe("NULL\nNULL\nNULL");
    expect(press("copy")).toBe(true);
  });

  it("a copy of a shortened value says that it is only the start, in and outside edit mode", () => {
    const one = "1 value is copied only in part: the grid holds its start. Open a cell to read its full value.";
    const ref = handle();
    render(<ResultGrid rs={build()} executionId="e1" handleRef={ref} />);
    select(1, 0, 1, 2);
    expect(ref.current!.copyNote!()).toBeUndefined();
    select(0, 0, 2, 3); // with the text that the sidecar cut
    expect(ref.current!.copyNote!()).toBe(one);
    expect(press("copy")).toBe(true); // copied, and said
    expect(useUi.getState().toasts.at(-1)).toMatchObject({ kind: "warn", text: one });
    cleanup();
    const { staging, ref: edit } = setup(images({ cut: [true, false, false, true, false] }));
    select(1, 0, 1, 5);
    expect(edit.current!.copyNote!()).toBe("2 values are copied only in part: the grid holds their start. Open a cell to read its full value.");
    act(() => void staging.setCell(ex(3), 1, { value: null }, true));
    expect(edit.current!.copyNote!()).toBe(one);
  });
});

describe("the grid's context menu", () => {
  const writeText = vi.fn(async (_: string) => {});
  beforeEach(() => {
    writeText.mockClear();
    Object.assign(navigator, { clipboard: { writeText } });
    useUi.setState({ toasts: [] });
  });
  const none = CompactSelection.empty();
  const one = (x: number, y: number) => ({ columns: none, rows: none, current: { cell: [x, y] as [number, number], range: { x, y, width: 1, height: 1 }, rangeStack: [] } });
  const event = { preventDefault: () => {} };
  const onHeader = (col: number) => act(() => P().onHeaderContextMenu(col, event));
  /** A right-click on a cell as Glide does it: the handler first, then its own selection of a cell outside the selection. */
  const onCell = async (x: number, y: number, inside = false) => act(async () => {
    fireEvent.contextMenu(screen.getByTestId("glide"), { clientX: 40, clientY: 50 });
    P().onCellContextMenu([x, y], event);
    if (!inside) P().onGridSelectionChange(one(Math.max(0, x), y));
  });
  const items = () => screen.getAllByRole("menuitem").map((b) => b.getAttribute("aria-label"));
  const pick = async (name: string) => act(async () => void fireEvent.click(screen.getByRole("menuitem", { name })));
  const toastText = () => useUi.getState().toasts.at(-1)?.text;

  it("a column's name: selects the column, copies the name, sorts and clears the sort", async () => {
    const rs = build();
    render(<ResultGrid rs={rs} executionId="menu-1" />);
    onHeader(1);
    expect(P().gridSelection.columns.toArray()).toEqual([1]);
    expect(screen.getByRole("menu").textContent).toContain("name");
    expect(items()).toEqual(["Copy name", "Sort ascending", "Sort descending", "Clear sort, Not sorted"]);
    await pick("Copy name");
    expect(writeText).toHaveBeenCalledWith("name");
    expect(toastText()).toBe("Copied the column name.");
    expect(screen.queryByRole("menu")).toBeNull();
    onHeader(0);
    await pick("Sort descending");
    expect(rs.sort).toEqual({ col: 0, dir: "desc" });
    expect(cell(0, 0).data).toBe("3");
    onHeader(0);
    expect(items()).toEqual(["Copy name", "Sort ascending", "Sort descending, Sorted this way", "Clear sort"]);
    await pick("Sort ascending");
    expect(rs.sort).toEqual({ col: 0, dir: "asc" });
    // From another column: the sort is the result set's, so it can be cleared there.
    onHeader(1);
    await pick("Clear sort");
    expect(rs.sort).toBeNull();
  });

  it("keeps several selected columns when one of them is right-clicked, and has no menu on the corner", () => {
    render(<ResultGrid rs={build()} executionId="menu-2" />);
    act(() => P().onGridSelectionChange({ columns: none.add([0, 2]), rows: none }));
    onHeader(1);
    expect(P().gridSelection.columns.toArray()).toEqual([0, 1]);
    fireEvent.keyDown(window, { key: "Escape" });
    onHeader(-1);
    expect(screen.queryByRole("menu")).toBeNull();
  });

  it("a cell: copies the cell under the pointer, or the selection it is in, also without a panel's handle", async () => {
    render(<ResultGrid rs={build()} executionId="menu-3" />);
    await onCell(1, 0);
    expect(items()).toEqual(["Copy", "Copy with headers"]);
    await pick("Copy");
    expect(writeText).toHaveBeenLastCalledWith("one");
    expect(toastText()).toBe("Copied to clipboard.");
    act(() => P().onGridSelectionChange({ columns: none, rows: none, current: { cell: [0, 0], range: { x: 0, y: 0, width: 2, height: 1 }, rangeStack: [] } }));
    await onCell(1, 0, true);
    await pick("Copy with headers");
    expect(writeText).toHaveBeenLastCalledWith("id\tname\n1\tone");
  });

  it("a row number: the whole row, and the sideways scroll stays", async () => {
    render(<ResultGrid rs={build()} executionId="menu-4" />);
    screen.getByTestId("scroll").scrollLeft = 120;
    await onCell(-1, 2);
    expect(P().gridSelection.rows.toArray()).toEqual([2]);
    expect(P().gridSelection.current).toBeUndefined();
    expect(screen.getByTestId("scroll").scrollLeft).toBe(120);
    await pick("Copy");
    expect(writeText.mock.calls[0][0].split("\t")[0]).toBe("3");
  });

  it("copies the cell, not a column that is still selected elsewhere (Go to column keeps it)", async () => {
    getBounds.mockReturnValue({ x: 10, y: 20, width: 80, height: 24 });
    render(<ResultGrid rs={build()} executionId="menu-8" />);
    const both = () => act(() => P().onGridSelectionChange({ ...one(1, 0), columns: CompactSelection.fromSingleSelection(0) }));
    both();
    await onCell(1, 0, true);
    await pick("Copy");
    expect(writeText).toHaveBeenLastCalledWith("one");
    both();
    act(() => void fireEvent.keyDown(screen.getByTestId("glide"), { key: "F10", shiftKey: true }));
    await pick("Copy with headers");
    expect(writeText).toHaveBeenLastCalledWith("name\none");
    // A cell of the selected column stands for the column.
    both();
    await onCell(0, 2, true);
    await pick("Copy");
    expect(writeText).toHaveBeenLastCalledWith("1\n2\n3");
  });

  it("a long touch opens the menu where the finger is, with no context menu event", () => {
    render(<ResultGrid rs={build()} executionId="menu-9" />);
    fireEvent.touchStart(screen.getByTestId("glide"), { touches: [{ clientX: 200, clientY: 90 }] });
    act(() => P().onCellContextMenu([0, 0], event));
    expect(screen.getByRole("menu").style.left).toBe("200px");
    expect(screen.getByRole("menu").style.top).toBe("90px");
  });

  it("a long touch on the cursor Glide put there copies its cell", async () => {
    const rs = build();
    render(<ResultGrid rs={rs} executionId="menu-10" />);
    // The grid got the focus with nothing selected: nobody chose this cell.
    act(() => P().onGridSelectionChange(one(0, 0)));
    expect(peekGridView(rs, "primary")?.autoCursor).toBeDefined();
    getBounds.mockReturnValue({ x: 10, y: 20, width: 80, height: 24 });
    fireEvent.touchStart(screen.getByTestId("glide"), { touches: [{ clientX: 20, clientY: 30 }] });
    act(() => P().onCellContextMenu([0, 0], event));
    await pick("Copy");
    expect(writeText).toHaveBeenLastCalledWith("1");
  });

  it("the first pixels of a column's name open that column's menu, not its left neighbour's", () => {
    render(<ResultGrid rs={build()} executionId="menu-11" />);
    const at = (x: number, col: number, bounds: { x: number; width: number }) => act(() => {
      fireEvent.contextMenu(screen.getByTestId("glide"), { clientX: x, clientY: 5 });
      P().onHeaderContextMenu(col, { ...event, bounds });
    });
    at(103, 0, { x: 20, width: 80 }); // Glide's answer 3 px into column 1, which begins at 100
    expect(P().gridSelection.columns.toArray()).toEqual([1]);
    fireEvent.keyDown(window, { key: "Escape" });
    at(22, -1, { x: 0, width: 20 }); // and into the first column, past the row numbers
    expect(P().gridSelection.columns.toArray()).toEqual([0]);
  });

  it("copies the staged value in edit mode, and says when the row limit cut the result", async () => {
    const rs = build();
    rs.truncated = true;
    const staging = new GridStaging(editFor(), rs, "mssql");
    render(<ResultGrid rs={rs} executionId="menu-5" staging={staging} />);
    act(() => void staging.setCell({ kind: "existing", row: 0 }, 1, { value: "edited" }, true));
    await onCell(1, 0);
    await pick("Copy");
    expect(writeText).toHaveBeenLastCalledWith("edited");
    expect(useUi.getState().toasts.at(-1)).toMatchObject({ kind: "warn", text: "Copied to clipboard. The row limit cut this result set; the copy holds the fetched rows only." });
  });

  it("a clipboard that refuses is said", async () => {
    render(<ResultGrid rs={build()} executionId="menu-6" />);
    writeText.mockRejectedValue(new Error("Document is not focused."));
    onHeader(0);
    await pick("Copy name");
    expect(useUi.getState().toasts.at(-1)).toMatchObject({ kind: "error", text: "Could not copy the column name." });
    await onCell(0, 0);
    await pick("Copy");
    expect(useUi.getState().toasts.at(-1)).toMatchObject({ kind: "error", text: "Document is not focused." });
    writeText.mockImplementation(async () => {});
  });

  it("the Menu key and Shift+F10 open the menu of what is selected; with nothing selected none opens", async () => {
    getBounds.mockReturnValue({ x: 10, y: 20, width: 80, height: 24 });
    render(<ResultGrid rs={build()} executionId="menu-7" />);
    const key = (init: KeyboardEventInit) => act(() => void fireEvent.keyDown(screen.getByTestId("glide"), init));
    const glide = vi.fn();
    screen.getByTestId("glide").addEventListener("contextmenu", glide);
    key({ key: "ContextMenu" });
    expect(screen.queryByRole("menu")).toBeNull();
    // Windows sends the event when the key comes up: Glide must not pick the cell at its point. The next one is a click's.
    fireEvent.contextMenu(screen.getByTestId("glide"));
    expect(glide).not.toHaveBeenCalled();
    fireEvent.mouseDown(screen.getByTestId("glide"), { button: 2 });
    fireEvent.contextMenu(screen.getByTestId("glide"));
    expect(glide).toHaveBeenCalledTimes(1);
    // A menu opened by key leaves nothing behind: the next event, in the grid's search box say, keeps its menu.
    act(() => P().onGridSelectionChange(one(0, 1)));
    key({ key: "ContextMenu" });
    fireEvent.keyDown(window, { key: "Escape" });
    fireEvent.contextMenu(screen.getByTestId("glide"));
    expect(glide).toHaveBeenCalledTimes(2);
    act(() => P().onGridSelectionChange(one(0, 1)));
    key({ key: "ContextMenu" });
    expect(items()).toEqual(["Copy", "Copy with headers"]);
    await pick("Copy");
    expect(writeText).toHaveBeenLastCalledWith("2");
    act(() => P().onGridSelectionChange({ columns: CompactSelection.fromSingleSelection(2), rows: none }));
    key({ key: "F10", shiftKey: true });
    expect(items()[0]).toBe("Copy name");
    await pick("Copy name");
    expect(writeText).toHaveBeenLastCalledWith("qty");
  });
});
