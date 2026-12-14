// @vitest-environment jsdom
// docs/plans/font-picker.md §4 and §6: fonts are applied once loaded, the latest request wins, and a font that is not
// there or does not load is drawn with the default stack while its status says so.
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import {
  applyFonts, cachedFontSettings, FONT_BOOT_CACHE, FONT_LOAD_LIMIT_MS, fontKey, fontOptions, keepFontBoot, onFontsApplied, resetFontEffects, retryFailedFonts, shownFonts,
  useEditorFontPx, useFontStatus,
} from "../fontEffects";
import { act, renderHook } from "@testing-library/react";
import { defaultSettings, useSettings, type Settings } from "../../store/settings";
import { DEFAULT_GRID_FONT, useGridFont } from "../../results/gridScale";
import { editorLineHeightPx, gridMetrics, MONO_FALLBACK, MONO_INSTALLED_FALLBACK } from "../../theme/fonts";

const settings = (over: Partial<Settings> = {}): Settings => ({ ...defaultSettings, ...over });
const css = (name: string) => document.documentElement.style.getPropertyValue(name);
/** The two statuses, without the font choices they are about. */
const statuses = () => {
  const { editor, grid } = useFontStatus.getState();
  return { editor, grid };
};
const italicFlag = () => document.documentElement.dataset.editorItalic !== "none";

/** A FontFaceSet whose loads finish when the test says so; a face loaded once answers at once afterwards (as a real one). */
function deferredFonts() {
  const pending: Array<{ font: string; resolve: () => void; reject: (e: Error) => void }> = [];
  const loaded = new Set<string>();
  return {
    pending,
    fonts: {
      load: vi.fn((font: string) =>
        loaded.has(font)
          ? Promise.resolve([] as FontFace[])
          : new Promise<FontFace[]>((res, rej) => pending.push({ font, resolve: () => (loaded.add(font), res([])), reject: rej }))),
    },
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
  localStorage.removeItem(FONT_BOOT_CACHE);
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
    // The grid is a canvas: no CSS variable for it.
    expect(css("--font-grid")).toBe("");
    const g = useGridFont.getState();
    expect(g.stack).toBe(`"JetBrains Mono Variable", ${MONO_FALLBACK}`);
    expect(g.metrics).toEqual(gridMetrics({ gridFontSize: 14, gridFontWeight: "500", gridRowDensity: "comfortable" }));
    expect(g.italic).toBe(false);
    expect(useFontStatus.getState()).toEqual({ editor: "ok", grid: "ok", editorFor: "cascadia-mono|", gridFor: "jetbrains-mono|", editorUsing: "default", gridUsing: "default" });
  });

  it("the grid gets its new font only after the font has loaded (Glide caches per font string)", async () => {
    const d = deferredFonts();
    const done = applyFonts(settings({ gridFontFamily: "jetbrains-mono" }), { fonts: d.fonts });
    await Promise.resolve();
    expect(useGridFont.getState()).toBe(DEFAULT_GRID_FONT);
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

  it("a bundled font that does not load in time draws with installed fonts only (the default had not loaded either), status timeout", async () => {
    vi.useFakeTimers();
    const never = { load: vi.fn(() => new Promise<FontFace[]>(() => {})) };
    const done = applyFonts(settings({ editorFontFamily: "jetbrains-mono" }), { fonts: never });
    await vi.advanceTimersByTimeAsync(FONT_LOAD_LIMIT_MS - 1);
    expect(useFontStatus.getState().editor).toBe("ok");
    await vi.advanceTimersByTimeAsync(1);
    expect(await done).toBe(true);
    expect(statuses()).toEqual({ editor: "timeout", grid: "timeout" }); // the grid follows the editor's font
    // Not the bundled default, which has not loaded either: Glide would keep the metrics of the font that drew first.
    expect(css("--font-editor")).toBe(MONO_INSTALLED_FALLBACK);
    expect(useGridFont.getState().stack).toBe(MONO_INSTALLED_FALLBACK);
    expect(fontOptions().fontFamily).toBe(MONO_INSTALLED_FALLBACK);
    // Installed fonts have an italic face: comments may slant again.
    expect(italicFlag()).toBe(true);
  });

  it("after a timeout, the default font draws when it has already loaded", async () => {
    vi.useFakeTimers();
    const fonts = { load: vi.fn(() => new Promise<FontFace[]>(() => {})), check: vi.fn((f: string) => f.includes("Cascadia Mono Variable")) };
    const done = applyFonts(settings({ editorFontFamily: "jetbrains-mono" }), { fonts });
    await vi.advanceTimersByTimeAsync(FONT_LOAD_LIMIT_MS);
    await done;
    expect(css("--font-editor")).toBe(MONO_FALLBACK);
    expect(fonts.check).toHaveBeenCalledWith('400 16px "Cascadia Mono Variable"');
  });

  it("a font that missed the time limit is applied when it arrives, unless another apply came first", async () => {
    vi.useFakeTimers();
    const d = deferredFonts();
    const done = applyFonts(settings({ editorFontFamily: "jetbrains-mono" }), { fonts: d.fonts });
    await vi.advanceTimersByTimeAsync(FONT_LOAD_LIMIT_MS);
    await done;
    expect(useFontStatus.getState().editor).toBe("timeout");
    d.resolveAll();
    await vi.advanceTimersByTimeAsync(0);
    expect(useFontStatus.getState().editor).toBe("ok");
    expect(css("--font-editor")).toBe(`"JetBrains Mono Variable", ${MONO_FALLBACK}`);

    // A newer apply in between: the late load changes nothing.
    resetFontEffects();
    const d2 = deferredFonts();
    const slow = applyFonts(settings({ editorFontFamily: "jetbrains-mono", editorFontSize: 15 }), { fonts: d2.fonts });
    await vi.advanceTimersByTimeAsync(FONT_LOAD_LIMIT_MS);
    await slow;
    const late = d2.pending.splice(0);
    await applyFonts(settings({ editorFontSize: 16 }), { fonts: instant() });
    for (const p of late) p.resolve();
    await vi.advanceTimersByTimeAsync(0);
    expect(fontOptions().fontSize).toBe(16);
    expect(css("--font-editor")).toBe(MONO_FALLBACK);
  });

  it("a load that misses the limit and then fails turns the status to failed (not 'still loading' for good)", async () => {
    vi.useFakeTimers();
    const d = deferredFonts();
    const done = applyFonts(settings({ editorFontFamily: "jetbrains-mono" }), { fonts: d.fonts });
    await vi.advanceTimersByTimeAsync(FONT_LOAD_LIMIT_MS);
    await done;
    expect(useFontStatus.getState().editor).toBe("timeout");
    const failing = d.pending.splice(0);
    // The browser keeps the rejection: later loads of those faces reject at once.
    d.fonts.load.mockImplementation(async () => { throw new Error("decode"); });
    for (const p of failing) p.reject(new Error("decode"));
    await vi.advanceTimersByTimeAsync(0);
    expect(useFontStatus.getState().editor).toBe("failed");
  });

  it("says what draws instead: the default when it loaded, installed fonts when it did not; the default arriving late is drawn then", async () => {
    // A typed font that is not installed; the default loads in time.
    await applyFonts(settings({ editorFontFamily: "custom", editorFontCustom: "Nope" }), { fonts: instant(), ctx: canvas([]) });
    expect(useFontStatus.getState()).toMatchObject({ editor: "missing", editorUsing: "default" });
    // The default is slow too: installed fonts now, the default once it arrives.
    vi.useFakeTimers();
    const d = deferredFonts();
    const done = applyFonts(settings({ editorFontFamily: "custom", editorFontCustom: "Nope2" }), { fonts: d.fonts, ctx: canvas([]) });
    await vi.advanceTimersByTimeAsync(FONT_LOAD_LIMIT_MS);
    await done;
    expect(useFontStatus.getState()).toMatchObject({ editor: "missing", editorUsing: "installed" });
    expect(css("--font-editor")).toBe(MONO_INSTALLED_FALLBACK);
    d.resolveAll();
    await vi.advanceTimersByTimeAsync(0);
    expect(useFontStatus.getState()).toMatchObject({ editor: "missing", editorUsing: "default" });
    expect(css("--font-editor")).toBe(MONO_FALLBACK);
  });

  it("a late font is applied when it arrives although the other surface's load never settles", async () => {
    vi.useFakeTimers();
    const waiting: (() => void)[] = [];
    const release = () => waiting.splice(0).forEach((r) => r());
    const fonts = {
      load: vi.fn((f: string) =>
        f.includes("JetBrains") ? new Promise<FontFace[]>((r) => void waiting.push(() => r([]))) : new Promise<FontFace[]>(() => {})),
    };
    const done = applyFonts(settings({ editorFontFamily: "jetbrains-mono", gridFontFamily: "cascadia-mono" }), { fonts });
    await vi.advanceTimersByTimeAsync(FONT_LOAD_LIMIT_MS);
    await done;
    expect(statuses()).toEqual({ editor: "timeout", grid: "timeout" });
    fonts.load.mockImplementation((f: string) => (f.includes("JetBrains") ? Promise.resolve([]) : new Promise<FontFace[]>(() => {})));
    release();
    // The re-apply waits for the grid's load again, at most the limit, then draws the editor's font.
    await vi.advanceTimersByTimeAsync(FONT_LOAD_LIMIT_MS);
    expect(useFontStatus.getState().editor).toBe("ok");
    expect(css("--font-editor")).toBe(`"JetBrains Mono Variable", ${MONO_FALLBACK}`);
  });

  it("a FontFaceSet that throws instead of rejecting counts as a failed load", async () => {
    const throwing = { load: vi.fn(() => { throw new Error("sync"); }) };
    expect(await applyFonts(settings({ editorFontFamily: "jetbrains-mono" }), { fonts: throwing as never })).toBe(true);
    expect(useFontStatus.getState().editor).toBe("failed");
  });

  it("a load that fails (not a timeout) says failed and is not applied again by itself", async () => {
    const failing = { load: vi.fn(async () => { throw new Error("network"); }) };
    await applyFonts(settings({ gridFontFamily: "jetbrains-mono" }), { fonts: failing });
    expect(statuses()).toEqual({ editor: "failed", grid: "failed" });
    expect(css("--font-editor")).toBe(MONO_INSTALLED_FALLBACK);
    const calls = failing.load.mock.calls.length;
    await new Promise((r) => setTimeout(r, 0));
    expect(failing.load.mock.calls.length).toBe(calls);
  });

  it("a status says which font it is about (Settings shows it only for that font)", async () => {
    await applyFonts(settings({ editorFontFamily: "custom", editorFontCustom: "Real Mono", gridFontFamily: "system" }), { fonts: instant(), ctx: canvas(["Real Mono", "Consolas"]) });
    expect(useFontStatus.getState()).toMatchObject({ editorFor: "custom|Real Mono", gridFor: "system|" });
    await applyFonts(settings({ editorFontFamily: "jetbrains-mono", editorFontCustom: "Real Mono" }), { fonts: instant() });
    // A typed name that is not in use is not part of the choice; the grid follows the editor.
    expect(useFontStatus.getState()).toMatchObject({ editorFor: "jetbrains-mono|", gridFor: "jetbrains-mono|" });
  });

  it("measures the grid font's character width once applied (fitted widths use it, not 0.6 em)", async () => {
    // The fake canvas draws an installed font's characters 11 px wide, anything else 10 px.
    await applyFonts(settings({ gridFontFamily: "custom", gridFontCustom: "Real Mono", gridFontSize: 12 }), { fonts: instant(), ctx: canvas(["Real Mono"]) });
    const m = useGridFont.getState().metrics;
    expect(m.advance).toBe(11);
    expect(m.headerAdvance).toBe(11);
    expect(useGridFont.getState().key).toContain("|11|11|");
    // No canvas: 0.6 em stays.
    await applyFonts(settings({ gridFontSize: 12 }), { fonts: instant(), ctx: null });
    expect(useGridFont.getState().metrics.advance).toBe(7.2);
  });

  it("an installed font that is not there is drawn with the default stack, and its status says missing", async () => {
    const ctx = canvas(["Real Mono"]);
    await applyFonts(settings({ editorFontFamily: "custom", editorFontCustom: "NoSuchFont123", gridFontFamily: "custom", gridFontCustom: "Real Mono" }), { fonts: instant(), ctx });
    expect(statuses()).toEqual({ editor: "missing", grid: "ok" });
    expect(css("--font-editor")).toBe(MONO_FALLBACK);
    expect(fontOptions().fontFamily).toBe(MONO_FALLBACK);
    expect(useGridFont.getState().stack).toBe(`"Real Mono", ${MONO_FALLBACK}`);
    // Installed again (or another name): ok, and the status store says so.
    await applyFonts(settings({ editorFontFamily: "custom", editorFontCustom: "Real Mono" }), { fonts: instant(), ctx });
    expect(statuses()).toEqual({ editor: "ok", grid: "ok" });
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
    expect(statuses()).toEqual({ editor: "ok", grid: "proportional" });
    expect(fontOptions().fontFamily).toBe(`"Prop Sans", ${MONO_FALLBACK}`);
    expect(useGridFont.getState().stack).toBe(MONO_FALLBACK);
    await applyFonts(settings({ gridFontFamily: "custom", gridFontCustom: "Prop Sans" }), { fonts: instant(), ctx });
    expect(statuses()).toEqual({ editor: "ok", grid: "proportional" });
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
    await applyFonts(settings(), { fonts: instant() });
    expect(document.documentElement.dataset.editorItalic).toBeUndefined();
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
      expect(statuses()).toEqual({ editor: "ok", grid: "ok" });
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
      { gridFontFamily: "system" }, { gridFontCustom: "Y" }, { gridFontSize: 13 }, { gridFontWeight: "600" }, { gridRowDensity: "compact" },
    ] as Partial<Settings>[]) expect(fontKey(settings(over))).not.toBe(base);
    expect(fontKey(settings({ minimap: false, theme: "light" }))).toBe(base);
  });
});

describe("start cache (querithm.fontBoot)", () => {
  it("keeps the font settings and draws them before the settings load, so the loaded ones change nothing", () => {
    const mine = settings({ editorFontFamily: "jetbrains-mono", editorFontSize: 15, gridFontFamily: "custom", gridFontCustom: "M+ 1m", gridRowDensity: "compact" });
    keepFontBoot(mine);
    resetFontEffects(); // a new start: the cache is read again
    const before = { ...defaultSettings, loaded: false };
    expect(fontKey(shownFonts(before))).toBe(fontKey(mine));
    // Once loaded, the settings themselves (they win over the cache).
    expect(shownFonts({ ...mine, editorFontSize: 18, loaded: true }).editorFontSize).toBe(18);
  });

  it("is cleaned like saved settings: a name that could break out of a font string, an unknown id or size is dropped", () => {
    // Written as text: an object literal's __proto__ would never reach the JSON.
    localStorage.setItem(FONT_BOOT_CACHE, `{"v":1,"__proto__":{"editorFontSize":10},"editorFontFamily":"evil","editorFontCustom":${JSON.stringify('x"; } body { color: red')},"editorFontSize":999,"gridFontSize":14}`);
    expect(cachedFontSettings()).toEqual({ editorFontSize: 24, gridFontSize: 14 });
  });

  it("missing, unreadable or another version: the defaults until the settings load", () => {
    expect(cachedFontSettings()).toBeNull();
    resetFontEffects();
    localStorage.setItem(FONT_BOOT_CACHE, "{not json");
    expect(cachedFontSettings()).toBeNull();
    resetFontEffects();
    localStorage.setItem(FONT_BOOT_CACHE, JSON.stringify({ v: 2, editorFontSize: 15 }));
    expect(cachedFontSettings()).toBeNull();
    expect(shownFonts({ ...defaultSettings, loaded: false }).editorFontSize).toBe(defaultSettings.editorFontSize);
  });

  it("storage that refuses: nothing is kept, nothing throws", () => {
    const set = vi.spyOn(Storage.prototype, "setItem").mockImplementation(() => { throw new Error("denied"); });
    const get = vi.spyOn(Storage.prototype, "getItem").mockImplementation(() => { throw new Error("denied"); });
    try {
      expect(() => keepFontBoot(settings())).not.toThrow();
      expect(cachedFontSettings()).toBeNull();
    } finally {
      set.mockRestore();
      get.mockRestore();
    }
  });

  it("applyFonts with no settings given draws the cache's fonts before the settings load", async () => {
    keepFontBoot(settings({ editorFontFamily: "jetbrains-mono", gridFontSize: 15 }));
    resetFontEffects();
    useSettings.setState({ ...defaultSettings, loaded: false });
    try {
      await applyFonts(undefined, { fonts: instant() });
      expect(css("--font-editor")).toBe(`"JetBrains Mono Variable", ${MONO_FALLBACK}`);
      expect(useGridFont.getState().metrics.font).toBe(15);
      expect(fontOptions().fontFamily).toBe(`"JetBrains Mono Variable", ${MONO_FALLBACK}`);
    } finally {
      useSettings.setState({ ...defaultSettings, loaded: true });
    }
  });
});

describe("useEditorFontPx", () => {
  it("follows the applied editor font, not a setting whose font is still loading", async () => {
    useSettings.setState({ ...defaultSettings, loaded: true });
    const { result } = renderHook(() => useEditorFontPx());
    expect(result.current).toEqual({ size: defaultSettings.editorFontSize, lineHeight: editorLineHeightPx(defaultSettings) });
    await act(async () => void (await applyFonts(settings({ editorFontSize: 20, editorLineHeight: 150 }), { fonts: instant() })));
    expect(result.current).toEqual({ size: 20, lineHeight: 30 });
    // A new size while its font loads: the cells keep the size the editor still draws with.
    const d = deferredFonts();
    let pending!: Promise<boolean>;
    act(() => {
      useSettings.setState({ editorFontSize: 10 });
      pending = applyFonts(settings({ editorFontSize: 10, editorFontFamily: "jetbrains-mono" }), { fonts: d.fonts });
    });
    expect(result.current).toEqual({ size: 20, lineHeight: 30 });
    await act(async () => {
      d.resolveAll();
      await pending;
    });
    expect(result.current.size).toBe(10);
  });
});
