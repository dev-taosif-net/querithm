// @vitest-environment jsdom
// docs/plans/font-picker.md §4 and §6: fonts are applied once loaded, the latest request wins, and a font that is not
// there or does not load is drawn with the default stack while its status says so.
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { applyFonts, editorItalic, FONT_LOAD_LIMIT_MS, fontKey, fontOptions, onFontsApplied, resetFontEffects, retryFailedFonts, useFontStatus } from "../fontEffects";
import { defaultSettings, useSettings, type Settings } from "../../store/settings";
import { DEFAULT_GRID_FONT, useGridFont } from "../../results/gridScale";
import { gridMetrics, MONO_FALLBACK } from "../../theme/fonts";

const settings = (over: Partial<Settings> = {}): Settings => ({ ...defaultSettings, ...over });
const css = (name: string) => document.documentElement.style.getPropertyValue(name);

/** A FontFaceSet whose loads finish when the test says so. */
function deferredFonts() {
  const pending: Array<{ font: string; resolve: () => void; reject: (e: Error) => void }> = [];
  return {
    pending,
    fonts: { load: vi.fn((font: string) => new Promise<FontFace[]>((res, rej) => pending.push({ font, resolve: () => res([]), reject: rej }))) },
    resolveAll() {
      for (const p of pending.splice(0)) p.resolve();
    },
  };
}
const instant = () => ({ load: vi.fn(async (_font: string) => [] as FontFace[]) });

/**
 * A canvas where only `installed` families change the width of the sample text (as a real one does), and `proportional`
 * ones draw "iiiii" narrower than "WWWWW".
 */
function canvas(installed: string[], proportional: string[] = []) {
  const ctx = {
    font: "",
    measureText: vi.fn((text: string) => {
      const family = installed.find((f) => ctx.font.includes(`"${f}"`));
      if (!family) return { width: text.length * 10 };
      if (proportional.includes(family)) return { width: [...text].reduce((w, ch) => w + (ch === "i" ? 4 : 12), 0) };
      return { width: text.length * 11 };
    }),
  };
  return ctx as unknown as CanvasRenderingContext2D;
}

beforeEach(() => {
  resetFontEffects();
  useGridFont.setState(DEFAULT_GRID_FONT, true);
  document.documentElement.removeAttribute("style");
  delete document.documentElement.dataset.editorItalic;
});
afterEach(() => vi.useRealTimers());

describe("applyFonts", () => {
  it("loads the chosen bundled face at the weights drawn (+ italic when it has one), then sets the variables and the grid font", async () => {
    const fonts = instant();
    expect(await applyFonts(settings({ gridFontFamily: "jetbrains-mono", gridFontSize: 14, gridFontWeight: "500" }), { fonts })).toBe(true);
    const loaded = fonts.load.mock.calls.map((c) => c[0] as string);
    expect(loaded).toEqual(expect.arrayContaining(['400 16px "Cascadia Mono Variable"', '700 16px "Cascadia Mono Variable"', 'italic 400 16px "Cascadia Mono Variable"']));
    // JetBrains Mono has no italic face: no italic load for the grid.
    expect(loaded).toEqual(expect.arrayContaining(['500 16px "JetBrains Mono Variable"', '600 16px "JetBrains Mono Variable"', '800 16px "JetBrains Mono Variable"']));
    expect(loaded.some((f) => f.startsWith("italic") && f.includes("JetBrains"))).toBe(false);
    expect(css("--font-editor")).toBe(MONO_FALLBACK);
    expect(css("--font-editor-weight")).toBe("400");
    expect(css("--font-grid")).toBe(`"JetBrains Mono Variable", ${MONO_FALLBACK}`);
    const g = useGridFont.getState();
    expect(g.stack).toBe(`"JetBrains Mono Variable", ${MONO_FALLBACK}`);
    expect(g.metrics).toEqual(gridMetrics({ gridFontSize: 14, gridFontWeight: "500", gridRowDensity: "comfortable" }));
    expect(g.italic).toBe(false);
    expect(useFontStatus.getState()).toEqual({ editor: "ok", grid: "ok" });
  });

  it("the grid gets its new font only after the font has loaded (Glide caches per font string)", async () => {
    const d = deferredFonts();
    const done = applyFonts(settings({ gridFontFamily: "jetbrains-mono" }), { fonts: d.fonts });
    await Promise.resolve();
    expect(useGridFont.getState()).toBe(DEFAULT_GRID_FONT);
    expect(css("--font-grid")).toBe("");
    d.resolveAll();
    expect(await done).toBe(true);
    expect(useGridFont.getState().stack).toContain("JetBrains Mono Variable");
  });

  it("only the latest request applies (generation counter): an earlier one that finishes later changes nothing", async () => {
    const d = deferredFonts();
    const first = applyFonts(settings({ editorFontFamily: "jetbrains-mono", gridFontSize: 18 }), { fonts: d.fonts });
    const firstLoads = d.pending.splice(0);
    const second = applyFonts(settings({ editorFontFamily: "cascadia-mono", gridFontSize: 10 }), { fonts: d.fonts });
    d.resolveAll();
    expect(await second).toBe(true);
    for (const p of firstLoads) p.resolve();
    expect(await first).toBe(false);
    expect(css("--font-editor")).toBe(MONO_FALLBACK);
    expect(useGridFont.getState().metrics.font).toBe(10);
    expect(fontOptions().fontFamily).toBe(MONO_FALLBACK);
  });

  it("a bundled font that does not load in time is drawn with the default stack, and its status says timeout", async () => {
    vi.useFakeTimers();
    const never = { load: vi.fn(() => new Promise<FontFace[]>(() => {})) };
    const done = applyFonts(settings({ editorFontFamily: "jetbrains-mono" }), { fonts: never });
    await vi.advanceTimersByTimeAsync(FONT_LOAD_LIMIT_MS - 1);
    expect(useFontStatus.getState().editor).toBe("ok");
    await vi.advanceTimersByTimeAsync(1);
    expect(await done).toBe(true);
    expect(useFontStatus.getState()).toEqual({ editor: "timeout", grid: "timeout" }); // the grid follows the editor's font
    expect(css("--font-editor")).toBe(MONO_FALLBACK);
    expect(useGridFont.getState().stack).toBe(MONO_FALLBACK);
    expect(fontOptions().fontFamily).toBe(MONO_FALLBACK);
    // The default font has an italic face: comments may slant again.
    expect(editorItalic()).toBe(true);
  });

  it("a failed load is treated like a timeout", async () => {
    const failing = { load: vi.fn(async () => { throw new Error("network"); }) };
    await applyFonts(settings({ gridFontFamily: "jetbrains-mono" }), { fonts: failing });
    expect(useFontStatus.getState()).toEqual({ editor: "timeout", grid: "timeout" });
  });

  it("an installed font that is not there is drawn with the default stack, and its status says missing", async () => {
    const ctx = canvas(["Real Mono"]);
    await applyFonts(settings({ editorFontFamily: "custom", editorFontCustom: "NoSuchFont123", gridFontFamily: "custom", gridFontCustom: "Real Mono" }), { fonts: instant(), ctx });
    expect(useFontStatus.getState()).toEqual({ editor: "missing", grid: "ok" });
    expect(css("--font-editor")).toBe(MONO_FALLBACK);
    expect(fontOptions().fontFamily).toBe(MONO_FALLBACK);
    expect(useGridFont.getState().stack).toBe(`"Real Mono", ${MONO_FALLBACK}`);
    // Installed again (or another name): ok, and the status store says so.
    await applyFonts(settings({ editorFontFamily: "custom", editorFontCustom: "Real Mono" }), { fonts: instant(), ctx });
    expect(useFontStatus.getState()).toEqual({ editor: "ok", grid: "ok" });
    expect(fontOptions().fontFamily).toBe(`"Real Mono", ${MONO_FALLBACK}`);
  });

  it("System monospace is ok when one of its fonts is installed, missing when none is", async () => {
    await applyFonts(settings({ editorFontFamily: "system" }), { fonts: instant(), ctx: canvas(["Consolas"]) });
    expect(useFontStatus.getState().editor).toBe("ok");
    expect(css("--font-editor")).toContain("ui-monospace");
    await applyFonts(settings({ editorFontFamily: "system" }), { fonts: instant(), ctx: canvas([]) });
    expect(useFontStatus.getState().editor).toBe("missing");
    expect(css("--font-editor")).toBe(MONO_FALLBACK);
  });

  it("a proportional typed font is refused by the grid (it cuts text by one advance), not by the editor", async () => {
    const ctx = canvas(["Prop Sans"], ["Prop Sans"]);
    await applyFonts(settings({ editorFontFamily: "custom", editorFontCustom: "Prop Sans" }), { fonts: instant(), ctx });
    expect(useFontStatus.getState()).toEqual({ editor: "ok", grid: "proportional" });
    expect(fontOptions().fontFamily).toBe(`"Prop Sans", ${MONO_FALLBACK}`);
    expect(useGridFont.getState().stack).toBe(MONO_FALLBACK);
    await applyFonts(settings({ gridFontFamily: "custom", gridFontCustom: "Prop Sans" }), { fonts: instant(), ctx });
    expect(useFontStatus.getState()).toEqual({ editor: "ok", grid: "proportional" });
  });

  it("without a canvas (a locked-down webview) an installed font is taken as there", async () => {
    await applyFonts(settings({ editorFontFamily: "custom", editorFontCustom: "Anything" }), { fonts: undefined, ctx: null });
    expect(useFontStatus.getState().editor).toBe("ok");
  });

  it("a custom choice with no usable name draws with the default and is ok", async () => {
    await applyFonts(settings({ editorFontFamily: "custom", editorFontCustom: "" }), { fonts: instant(), ctx: canvas([]) });
    expect(useFontStatus.getState().editor).toBe("ok");
    expect(css("--font-editor")).toBe(MONO_FALLBACK);
  });

  it("tells the editors only when the editor font changed, and publishes the grid font only when it changed", async () => {
    const editors = vi.fn();
    const off = onFontsApplied(editors);
    const grids = vi.fn();
    const unsub = useGridFont.subscribe(grids);
    await applyFonts(settings(), { fonts: instant() });
    expect(editors).toHaveBeenCalledTimes(1);
    const gridAfterFirst = grids.mock.calls.length;
    await applyFonts(settings(), { fonts: instant() });
    expect(editors).toHaveBeenCalledTimes(1);
    expect(grids).toHaveBeenCalledTimes(gridAfterFirst);
    await applyFonts(settings({ gridFontSize: 15 }), { fonts: instant() }); // grid only
    expect(editors).toHaveBeenCalledTimes(1);
    expect(grids).toHaveBeenCalledTimes(gridAfterFirst + 1);
    await applyFonts(settings({ gridFontSize: 15, editorFontSize: 16 }), { fonts: instant() }); // editor only
    expect(editors).toHaveBeenCalledTimes(2);
    expect(grids).toHaveBeenCalledTimes(gridAfterFirst + 1);
    // A listener that throws never stops the grid from getting its font.
    const bad = onFontsApplied(() => { throw new Error("boom"); });
    const err = vi.spyOn(console, "error").mockImplementation(() => {});
    await applyFonts(settings({ editorFontSize: 17, gridFontSize: 16 }), { fonts: instant() });
    expect(useGridFont.getState().metrics.font).toBe(16);
    expect(err).toHaveBeenCalled();
    err.mockRestore();
    bad();
    off();
    unsub();
  });

  it("the editor's italic flag: none for a font without an italic face", async () => {
    await applyFonts(settings({ editorFontFamily: "jetbrains-mono" }), { fonts: instant() });
    expect(document.documentElement.dataset.editorItalic).toBe("none");
    expect(editorItalic()).toBe(false);
    await applyFonts(settings(), { fonts: instant() });
    expect(document.documentElement.dataset.editorItalic).toBeUndefined();
    expect(editorItalic()).toBe(true);
  });

  it("fontOptions: whole-pixel line height from the setting's percent, weight, no ligatures", async () => {
    await applyFonts(settings({ editorFontSize: 11, editorLineHeight: 150, editorFontWeight: "600" }), { fonts: instant() });
    expect(fontOptions()).toEqual({ fontFamily: MONO_FALLBACK, fontSize: 11, fontWeight: "600", lineHeight: 17, fontLigatures: false });
  });
});

describe("retryFailedFonts", () => {
  it("does nothing while every font is in use", () => {
    expect(retryFailedFonts({ fonts: instant(), ctx: canvas([]) })).toBeNull();
  });

  it("applies again after a font was missing: one installed since is used, and one retry runs at a time", async () => {
    useSettings.setState({ ...defaultSettings, editorFontFamily: "custom", editorFontCustom: "Hack", loaded: true });
    try {
      await applyFonts(undefined, { fonts: instant(), ctx: canvas([]) });
      expect(useFontStatus.getState().editor).toBe("missing");
      expect(css("--font-editor")).toBe(MONO_FALLBACK);
      const env = { fonts: instant(), ctx: canvas(["Hack"]) }; // Hack installed meanwhile
      const first = retryFailedFonts(env);
      expect(retryFailedFonts(env)).toBe(first);
      expect(await first).toBe(true);
      expect(useFontStatus.getState()).toEqual({ editor: "ok", grid: "ok" });
      expect(css("--font-editor")).toBe(`"Hack", ${MONO_FALLBACK}`);
      expect(retryFailedFonts(env)).toBeNull();
    } finally {
      useSettings.setState({ ...defaultSettings, loaded: true });
    }
  });
});

describe("fontKey", () => {
  it("changes with every font setting and with nothing else", () => {
    const base = fontKey(settings());
    for (const over of [
      { editorFontFamily: "jetbrains-mono" }, { editorFontCustom: "X" }, { editorFontSize: 15 }, { editorFontWeight: "500" }, { editorLineHeight: 150 },
      { gridFontFamily: "system" }, { gridFontCustom: "Y" }, { gridFontSize: 13 }, { gridFontWeight: "600" }, { gridRowDensity: "roomy" },
    ] as Partial<Settings>[]) expect(fontKey(settings(over))).not.toBe(base);
    expect(fontKey(settings({ minimap: false, theme: "light" }))).toBe(base);
  });
});
