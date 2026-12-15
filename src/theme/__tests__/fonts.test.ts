import { describe, expect, it } from "vitest";
import {
  editorLineHeightPx, FONT_NAME_MAX, fontStack, gridMetrics, GRID_DENSITIES, hasItalic, isFontAvailable, isMonospace,
  measureAdvances, MONO_FALLBACK, MONO_PRESETS, monoStack, sanitizeFontFamily, type FontSettings,
} from "../fonts";
import { defaultSettings, sanitizeSettings, useSettings } from "../../store/settings";

const base: FontSettings = {
  editorFontFamily: "cascadia-mono", editorFontCustom: "", editorFontSize: 13, editorFontWeight: "400", editorLineHeight: 170,
  gridFontFamily: "editor", gridFontCustom: "", gridFontSize: 12, gridFontWeight: "400", gridRowDensity: "comfortable",
};

describe("sanitizeFontFamily", () => {
  it("keeps a plain name, trimmed and with spaces collapsed", () => {
    expect(sanitizeFontFamily("  Fira   Code ")).toBe("Fira Code");
    expect(sanitizeFontFamily("Noto_Sans-Mono 2.0")).toBe("Noto_Sans-Mono 2.0");
  });
  it("accepts letters of any script", () => {
    expect(sanitizeFontFamily("ＭＳ ゴシック")).toBe("ＭＳ ゴシック");
    expect(sanitizeFontFamily("나눔고딕코딩")).toBe("나눔고딕코딩");
  });
  it("accepts the + & and ' of real font names, which cannot end the double-quoted name they are written in", () => {
    expect(sanitizeFontFamily("M+ 1m")).toBe("M+ 1m");
    expect(sanitizeFontFamily("Fira Code & Co")).toBe("Fira Code & Co");
    expect(sanitizeFontFamily("Hack N'Roll")).toBe("Hack N'Roll");
    expect(monoStack("custom", "Hack N'Roll")).toBe(`"Hack N'Roll", ${MONO_FALLBACK}`);
  });
  it.each([
    ["a;b"], ['x"y'], ['x\\"y'], ["a,b"], ["a{b}"], ["a(b)"], ["a\\b"], ["a/b"], ["a\nb"], ["a<b"], ["a\u0000b"], [""], ["   "],
    ['M+"; } body { color: red'], ["a'; x: url(y)"],
  ])("refuses %j (could break out of a font string)", (v) => {
    expect(sanitizeFontFamily(v)).toBe("");
  });
  it.each([["monospace"], ["Inherit"], ["system-ui"], ["serif"], ["ui-monospace"]])("refuses the keyword %j", (v) => {
    expect(sanitizeFontFamily(v)).toBe("");
  });
  it("refuses a name over the limit and non-strings", () => {
    expect(sanitizeFontFamily("a".repeat(FONT_NAME_MAX))).toBe("a".repeat(FONT_NAME_MAX));
    expect(sanitizeFontFamily("a".repeat(FONT_NAME_MAX + 1))).toBe("");
    expect(sanitizeFontFamily(12)).toBe("");
    expect(sanitizeFontFamily(null)).toBe("");
  });
});

describe("monoStack / fontStack", () => {
  it("every preset ends in the shared fallback", () => {
    for (const p of MONO_PRESETS) expect(monoStack(p.id, "Some Font")).toMatch(new RegExp(`${MONO_FALLBACK.replace(/[.*+?^${}()|[\]\\]/g, "\\$&")}$`));
  });
  it("the default preset is the bundled Cascadia Mono", () => {
    expect(monoStack("cascadia-mono").startsWith('"Cascadia Mono Variable"')).toBe(true);
    expect(monoStack("jetbrains-mono").startsWith('"JetBrains Mono Variable"')).toBe(true);
  });
  it("a custom name is quoted first; an unusable one falls back to the default", () => {
    expect(monoStack("custom", "Fira Code")).toBe(`"Fira Code", ${MONO_FALLBACK}`);
    expect(monoStack("custom", 'x", red')).toBe(MONO_FALLBACK);
    expect(monoStack("custom", "")).toBe(MONO_FALLBACK);
  });
  it("an unknown preset id (a newer version's) draws with the default", () => {
    expect(monoStack("future-font")).toBe(monoStack("cascadia-mono"));
  });
  it("the grid follows the editor unless it has its own font", () => {
    expect(fontStack({ ...base, editorFontFamily: "jetbrains-mono" }, "grid")).toBe(monoStack("jetbrains-mono"));
    expect(fontStack({ ...base, editorFontFamily: "jetbrains-mono", gridFontFamily: "custom", gridFontCustom: "Hack" }, "grid")).toBe(`"Hack", ${MONO_FALLBACK}`);
    expect(fontStack({ ...base, gridFontFamily: "custom", gridFontCustom: "Hack" }, "editor")).toBe(monoStack("cascadia-mono"));
  });
  it("italic follows the font that draws", () => {
    expect(hasItalic(base, "editor")).toBe(true);
    expect(hasItalic({ ...base, editorFontFamily: "jetbrains-mono" }, "editor")).toBe(false);
    expect(hasItalic({ ...base, editorFontFamily: "jetbrains-mono", gridFontFamily: "cascadia-mono" }, "grid")).toBe(true);
  });
});

describe("editorLineHeightPx", () => {
  it("keeps the old 1.7 line height by default", () => {
    for (let size = 9; size <= 24; size++) expect(editorLineHeightPx({ editorFontSize: size, editorLineHeight: 170 })).toBe(Math.round(size * 1.7));
  });
  it("never lets lines overlap", () => {
    expect(editorLineHeightPx({ editorFontSize: 24, editorLineHeight: 50 })).toBe(26);
  });
});

describe("gridMetrics", () => {
  it("is whole pixels at every size, weight and density", () => {
    for (let size = 9; size <= 20; size++)
      for (const d of GRID_DENSITIES) {
        const m = gridMetrics({ gridFontSize: size, gridFontWeight: "500", gridRowDensity: d });
        for (const v of [m.font, m.header, m.mark, m.padding, m.row, m.headerRow]) expect(Number.isInteger(v)).toBe(true);
        expect(m.row).toBeGreaterThan(m.font);
        expect(m.headerRow).toBeGreaterThan(m.row);
        expect(m.weight).toBe("500");
      }
  });
  it("comfortable at 12 px keeps the grid's old 22 px rows and 26 px header", () => {
    const m = gridMetrics({ gridFontSize: 12, gridFontWeight: "400", gridRowDensity: "comfortable" });
    expect([m.font, m.header, m.row, m.headerRow]).toEqual([12, 11, 22, 26]);
  });
  it("offers Comfortable and Compact only", () => {
    expect([...GRID_DENSITIES]).toEqual(["comfortable", "compact"]);
  });
  it("compact has shorter rows, less room each side of the text and no arrow slot, at every size", () => {
    for (let size = 9; size <= 20; size++) {
      const at = (d: string) => gridMetrics({ gridFontSize: size, gridFontWeight: "400", gridRowDensity: d });
      const comfy = at("comfortable"), compact = at("compact");
      expect(compact.row).toBeLessThan(comfy.row);
      expect(compact.padding).toBeLessThan(comfy.padding);
      expect(compact.padding).toBeGreaterThanOrEqual(3);
      expect([comfy.compact, compact.compact]).toEqual([false, true]);
    }
    // 12 px: 20 px rows and 3 px each side (comfortable: 22 px and 8 px).
    const m = gridMetrics({ gridFontSize: 12, gridFontWeight: "400", gridRowDensity: "compact" });
    expect([m.row, m.headerRow, m.padding]).toEqual([20, 24, 3]);
  });
  it("a saved Roomy (no longer offered) reads as Comfortable", () => {
    expect(gridMetrics({ gridFontSize: 14, gridFontWeight: "400", gridRowDensity: "roomy" })).toEqual(gridMetrics({ gridFontSize: 14, gridFontWeight: "400", gridRowDensity: "comfortable" }));
  });
  it("an unknown density or weight falls back", () => {
    const m = gridMetrics({ gridFontSize: 12, gridFontWeight: "900", gridRowDensity: "huge" });
    expect(m.weight).toBe("400");
    expect(m.row).toBe(22);
  });
});

/** A canvas stand-in: widths depend on the first family in the font string that `installed` knows. */
function fakeCtx(installed: Record<string, number>) {
  return {
    font: "",
    measureText(text: string) {
      const fams = this.font.replace(/^\d+px /, "").split(",").map((f) => f.trim().replace(/"/g, ""));
      const per = fams.map((f) => installed[f]).find((w) => w !== undefined) ?? 1;
      return { width: text.length * per } as TextMetrics;
    },
  };
}

describe("measureAdvances", () => {
  const m = gridMetrics({ gridFontSize: 12, gridFontWeight: "400", gridRowDensity: "comfortable" });

  it("measures the character widths and the NULL word in the cell font, the word rounded up to 1/100 px", () => {
    // A font accepted as monospace whose "NULL" (30.004 px) is wider than four "0"s (4 × 6.6).
    const fonts: string[] = [];
    const ctx = {
      font: "",
      measureText(text: string) {
        fonts.push(`${this.font}|${text}`);
        return { width: text === "NULL" ? 30.004 : 6.6 * text.length } as TextMetrics;
      },
    };
    const out = measureAdvances(m, "Mono", ctx);
    expect(out).toMatchObject({ advance: 6.6, headerAdvance: 6.6, nullWord: 30.01 });
    expect(fonts).toContain("400 12px Mono|NULL");
  });

  it("without a canvas (or an unusable width) the metrics stay as they were, with no NULL width", () => {
    expect(measureAdvances(m, "Mono", null)).toBe(m);
    const zero = { font: "", measureText: () => ({ width: 0 }) as TextMetrics };
    expect(measureAdvances(m, "Mono", zero).nullWord).toBeUndefined();
  });
});

describe("isFontAvailable / isMonospace", () => {
  it("tells an installed family from a missing one", () => {
    const ctx = fakeCtx({ monospace: 10, serif: 9, Hack: 11 });
    expect(isFontAvailable("Hack", ctx)).toBe(true);
    expect(isFontAvailable("NoSuchFont123", ctx)).toBe(false);
  });
  it("finds a font whose width matches one fallback by trying the other", () => {
    expect(isFontAvailable("Hack", fakeCtx({ monospace: 10, serif: 9, Hack: 10 }))).toBe(true);
  });
  it("is null without a canvas", () => {
    expect(isFontAvailable("Hack", null)).toBe(globalThis.document ? false : null);
  });
  it("flags a proportional font", () => {
    const ctx = {
      font: "",
      measureText: (t: string) => ({ width: [...t].reduce((n, ch) => n + (ch === "i" ? 3 : 9), 0) }) as TextMetrics,
    };
    expect(isMonospace("Arial", ctx)).toBe(false);
    expect(isMonospace("Hack", fakeCtx({ Hack: 7 }))).toBe(true);
  });
});

describe("settings store: font keys", () => {
  it("defaults to the bundled Cascadia Mono, the editor's font in the grid, 12 px comfortable rows", () => {
    expect(defaultSettings).toMatchObject({
      editorFontFamily: "cascadia-mono", editorFontCustom: "", editorFontWeight: "400", editorLineHeight: 170,
      gridFontFamily: "editor", gridFontCustom: "", gridFontSize: 12, gridFontWeight: "400", gridRowDensity: "comfortable",
    });
  });
  it("refuses an unknown preset, weight or density and a hostile custom name; clamps sizes", () => {
    const s = useSettings.getState();
    s.set({ editorFontFamily: "comic-sans", editorFontWeight: "100", gridRowDensity: "huge", editorFontCustom: 'x"; }', gridFontSize: 99, editorLineHeight: 10 });
    const after = useSettings.getState();
    expect(after.editorFontFamily).toBe(defaultSettings.editorFontFamily);
    expect(after.editorFontWeight).toBe("400");
    expect(after.gridRowDensity).toBe("comfortable");
    expect(after.editorFontCustom).toBe("");
    expect(after.gridFontSize).toBe(20);
    expect(after.editorLineHeight).toBe(120);
    s.set({ editorFontFamily: "custom", editorFontCustom: "  Fira  Code ", gridFontFamily: "jetbrains-mono" });
    expect(useSettings.getState()).toMatchObject({ editorFontFamily: "custom", editorFontCustom: "Fira Code", gridFontFamily: "jetbrains-mono" });
    s.set({ ...defaultSettings });
  });
  it("a saved Roomy density (removed) loads as the default, Comfortable", () => {
    const roomy = sanitizeSettings({ gridRowDensity: "roomy", gridFontSize: 14 }).values;
    expect(roomy).toMatchObject({ gridFontSize: 14 });
    expect(roomy).not.toHaveProperty("gridRowDensity");
    expect(sanitizeSettings({ gridRowDensity: "compact" }).values).toMatchObject({ gridRowDensity: "compact" });
  });
});
