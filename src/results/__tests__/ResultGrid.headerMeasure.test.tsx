// @vitest-environment jsdom
// Header names that are not all Latin are measured once at fit time (jsdom has no canvas: a stand-in measures here).
import { afterEach, describe, expect, it, vi } from "vitest";
import { act } from "@testing-library/react";
import { Utf8 } from "apache-arrow";

/** The header font's widths in this canvas: 6.6 px a Latin character (0.6 em at 11 px), 16 px for 🎉, 15 px a CJK character. */
const { measure } = vi.hoisted(() => {
  const widthOf = (text: string) => {
    let w = 0;
    for (const ch of text) w += ch === "\u{1F389}" ? 16 : ch.charCodeAt(0) >= 0x4e00 ? 15 : 6.6;
    return w;
  };
  return { measure: vi.fn((text: string) => ({ width: widthOf(text), actualBoundingBoxAscent: 8, actualBoundingBoxDescent: 2 })) };
});

vi.mock("../../theme/fonts", async (orig) => ({
  ...(await orig<typeof import("../../theme/fonts")>()),
  measuringContext: () => ({ font: "", measureText: measure }),
}));
vi.mock("@glideapps/glide-data-grid/dist/index.css", () => ({}));

import { compactArrow, drawHeaderTitle, fitWidth } from "../ResultGrid";
import { ArrowResultSet } from "../model";
import { DEFAULT_GRID_FONT, gridFontOf, useGridFont } from "../gridScale";
import { gridMetrics, MONO_FALLBACK } from "../../theme/fonts";
import { makeBatch } from "./fixtures";

const C = gridMetrics({ gridFontSize: 12, gridFontWeight: "400", gridRowDensity: "compact" });
const col = (name: string) => {
  const rs = new ArrowResultSet(0);
  rs.append(makeBatch([{ name, type: new Utf8(), values: ["a"], meta: { "q:typeName": "nvarchar" } }]));
  return rs.columns[0];
};

afterEach(() => {
  measure.mockClear();
  useGridFont.setState(DEFAULT_GRID_FONT, true);
});

describe("Compact: a header name drawn wider than its counted advances", () => {
  it("an emoji name is fitted to its measured width, so it is drawn whole, not cut to …", () => {
    // Regression: "party_🎉" counted 8 advances (52.8 px) but draws 55.6 px; Compact keeps 1 px past the count, so it
    // was always shown "par…_🎉".
    const name = "party_\u{1F389}";
    const width = fitWidth(col(name), 1, false, C);
    expect(width).toBe(Math.ceil(6 * 6.6 + 16) + 1 + 2 * C.padding);
    const texts: string[] = [];
    const ctx = { font: "", fillStyle: "", textAlign: "left", save() {}, restore() {}, beginPath() {}, rect() {}, clip() {}, measureText: measure, fillText: (t: string) => texts.push(t) };
    const rect = { x: 0, y: 0, width, height: 24 };
    for (const clip of [undefined, compactArrow(rect, C).clip]) {
      texts.length = 0;
      drawHeaderTitle(ctx as never, col(name), { cellHorizontalPadding: C.padding, textHeader: "#000", textHeaderSelected: "#fff", fontFamily: "mono", headerFontStyle: "600 11px", headerFontFull: "600 11px measured" }, rect,
        { selected: false, numeric: false, clip, colors: { pk: "", fk: "", nul: "" }, metrics: C });
      expect(texts).toEqual([name]);
    }
  });

  it("measures once per name and header font, never a Latin name; a new grid font measures again", () => {
    const cjk = "客户名";
    fitWidth(col(cjk), 1, false, C);
    fitWidth(col(cjk), 1, false, C);
    fitWidth(col("customer_name"), 1, false, C);
    expect(measure.mock.calls.map((c) => c[0])).toEqual([cjk]);
    // 3 × 15 px drawn, against 3 × 2 advances of 6.6 px counted: the measured width decides.
    expect(fitWidth(col(cjk), 1, false, C)).toBe(45 + 1 + 2 * C.padding);
    act(() => useGridFont.setState(gridFontOf(MONO_FALLBACK, gridMetrics({ gridFontSize: 14, gridFontWeight: "400", gridRowDensity: "compact" }), true), true));
    fitWidth(col(cjk), 1, false, C);
    expect(measure).toHaveBeenCalledTimes(2);
  });

  it("a measured width narrower than the counted advances never narrows the column", () => {
    measure.mockImplementationOnce(() => ({ width: 1, actualBoundingBoxAscent: 8, actualBoundingBoxDescent: 2 }));
    const name = "alpha_αβγ";
    // Greek is past `latin`'s range: measured (1 px here), but the count (9 × 6.6) still decides.
    expect(fitWidth(col(name), 1, false, C)).toBe(Math.ceil(9 * C.headerAdvance) + 1 + 2 * C.padding);
    expect(measure).toHaveBeenCalledWith(name);
  });
});
