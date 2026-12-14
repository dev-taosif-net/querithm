import { beforeEach, describe, expect, it, vi } from "vitest";

const h = vi.hoisted(() => ({
  available: vi.fn((_family: string): boolean | null => true),
  announce: vi.fn(),
}));
vi.mock("../../ipc/client", () => ({ rpc: vi.fn(async () => undefined) }));
vi.mock("../../store/announce", () => ({ announce: (...a: [string]) => h.announce(...a) }));
vi.mock("../../theme/fonts", async (orig) => ({ ...(await orig<typeof import("../../theme/fonts")>()), isFontAvailable: (f: string) => h.available(f) }));

import { defaultSettings, settingLimits, useSettings, type Settings } from "../../store/settings";
import { useUi } from "../../store/ui";
import { useFontStatus } from "../../app/fontEffects";
import {
  applyReadability, changedFontKeys, FONT_KEYS, fontKeyInUse, forgetFontChecks, LINE_SPACINGS, missingFont, missingFontWarning, openFontSettings, presetAvailable,
  READABILITY, readabilityOf, resetFonts, stepFontSize,
} from "../fontSettings";
import { defOf, searchSettings, settingDefs } from "../registry";

const s = (over: Partial<Settings> = {}): Settings => ({ ...defaultSettings, ...over });

beforeEach(() => {
  vi.clearAllMocks();
  h.available.mockImplementation(() => true);
  forgetFontChecks();
  useSettings.setState({ ...defaultSettings, loaded: true });
  useUi.setState({ dialogs: [] });
});

describe("Readability presets", () => {
  it("are exactly Compact, Comfortable (today's defaults) and Large", () => {
    expect(READABILITY.map((r) => [r.id, r.values])).toEqual([
      ["compact", { editorFontSize: 12, editorLineHeight: 150, gridFontSize: 11, gridRowDensity: "compact" }],
      ["comfortable", { editorFontSize: 13, editorLineHeight: 170, gridFontSize: 12, gridRowDensity: "comfortable" }],
      ["large", { editorFontSize: 15, editorLineHeight: 160, gridFontSize: 14, gridRowDensity: "comfortable" }],
    ]);
    expect(readabilityOf(defaultSettings)).toBe("comfortable");
  });

  it("choosing one sets all its values (and no weight or font); changing one number makes it Custom", () => {
    useSettings.setState({ editorFontWeight: "500", editorFontFamily: "jetbrains-mono" });
    applyReadability("large");
    const st = useSettings.getState();
    expect(st).toMatchObject({ editorFontSize: 15, editorLineHeight: 160, gridFontSize: 14, gridRowDensity: "comfortable", editorFontWeight: "500", editorFontFamily: "jetbrains-mono" });
    expect(readabilityOf(st)).toBe("large");
    expect(h.announce).toHaveBeenCalledWith("Readability Large: editor font 15 px, results grid font 14 px.");
    st.set({ gridFontSize: 13 });
    expect(readabilityOf(useSettings.getState())).toBe("custom");
  });

  it("line spacing offers Tight, Normal and Relaxed inside the store's range", () => {
    expect(LINE_SPACINGS.map((o) => [o.label, o.value])).toEqual([["Tight", 150], ["Normal", 160], ["Relaxed", 170]]);
    // Every Readability preset lands on a named line spacing, never "Custom".
    for (const p of READABILITY) expect(LINE_SPACINGS.some((o) => o.value === p.values.editorLineHeight)).toBe(true);
    for (const o of LINE_SPACINGS) expect(o.value).toBeGreaterThanOrEqual(settingLimits.editorLineHeight.min), expect(o.value).toBeLessThanOrEqual(settingLimits.editorLineHeight.max);
  });
});

describe("font size steps (palette)", () => {
  it("move by one pixel, stop at the limits, reset to the default, and announce once each", () => {
    stepFontSize("editor", 1);
    expect(useSettings.getState().editorFontSize).toBe(14);
    expect(h.announce).toHaveBeenLastCalledWith("Editor font 14 px.");
    useSettings.setState({ editorFontSize: settingLimits.editorFontSize.max });
    stepFontSize("editor", 1);
    expect(useSettings.getState().editorFontSize).toBe(24);
    expect(h.announce).toHaveBeenLastCalledWith("Editor font 24 px (largest).");
    stepFontSize("editor", 0);
    expect(useSettings.getState().editorFontSize).toBe(13);
    useSettings.setState({ gridFontSize: settingLimits.gridFontSize.min });
    stepFontSize("grid", -1);
    expect(useSettings.getState().gridFontSize).toBe(9);
    expect(h.announce).toHaveBeenLastCalledWith("Results grid font 9 px (smallest).");
    stepFontSize("grid", 0);
    expect(useSettings.getState().gridFontSize).toBe(12);
    expect(h.announce).toHaveBeenLastCalledWith("Results grid font 12 px.");
    expect(h.announce).toHaveBeenCalledTimes(5);
  });
});

describe("reset fonts", () => {
  it("puts back only the font keys", () => {
    useSettings.setState({ editorFontSize: 18, editorFontFamily: "custom", editorFontCustom: "Fira Code", gridRowDensity: "compact", gridFontFamily: "system", wordWrap: true, uiScale: 120, theme: "light" });
    expect(changedFontKeys(useSettings.getState()).sort()).toEqual(["editorFontCustom", "editorFontFamily", "editorFontSize", "gridFontFamily", "gridRowDensity"]);
    resetFonts();
    const st = useSettings.getState();
    for (const k of FONT_KEYS) expect(st[k]).toEqual(defaultSettings[k]);
    expect(st).toMatchObject({ wordWrap: true, uiScale: 120, theme: "light" });
    expect(changedFontKeys(st)).toEqual([]);
  });
});

describe("missing fonts", () => {
  it("a proportional font the grid would use is named, also when the grid follows the editor", () => {
    useFontStatus.setState({ editor: "ok", grid: "proportional", editorFor: "custom|Segoe UI", gridFor: "custom|Segoe UI" });
    try {
      expect(missingFontWarning(s({ editorFontFamily: "custom", editorFontCustom: "Segoe UI" }), "grid")).toBe(
        "Segoe UI is not a monospace font, so the results grid uses Cascadia Mono.",
      );
      useFontStatus.setState({ gridFor: "custom|Arial" });
      expect(missingFontWarning(s({ gridFontFamily: "custom", gridFontCustom: "Arial" }), "grid")).toMatch(/^Arial is not a monospace font/);
      expect(missingFontWarning(s({ editorFontFamily: "custom", editorFontCustom: "Segoe UI" }), "editor")).toBeNull();
    } finally {
      useFontStatus.setState({ editor: "ok", grid: "ok" });
    }
  });
  it("a font still loading or that could not be read says so; the grid that follows the editor stays quiet", () => {
    useFontStatus.setState({ editor: "timeout", grid: "timeout", editorFor: "jetbrains-mono|", gridFor: "jetbrains-mono|" });
    try {
      expect(missingFontWarning(s({ editorFontFamily: "jetbrains-mono" }), "editor")).toBe(
        "JetBrains Mono is still loading. Querithm is using Cascadia Mono until it is ready.",
      );
      useFontStatus.setState({ editor: "failed", editorFor: "jetbrains-mono|" });
      expect(missingFontWarning(s({ editorFontFamily: "jetbrains-mono" }), "editor")).toBe(
        "JetBrains Mono could not be loaded. Querithm is using Cascadia Mono; restart Querithm to try again.",
      );
      useFontStatus.setState({ editor: "timeout", editorFor: "custom|Hack" });
      expect(missingFontWarning(s({ editorFontFamily: "custom", editorFontCustom: "Hack" }), "editor")).toMatch(/^Hack is still loading\./);
      // The default had not loaded either: installed fonts draw, and the warning says so.
      useFontStatus.setState({ editor: "timeout", editorFor: "jetbrains-mono|", editorUsing: "installed" });
      expect(missingFontWarning(s({ editorFontFamily: "jetbrains-mono" }), "editor")).toBe(
        "JetBrains Mono is still loading. Querithm is using an installed monospace font until it is ready.",
      );
      useFontStatus.setState({ editor: "missing", editorFor: "custom|Gone", editorUsing: "installed" });
      h.available.mockImplementation((f) => f !== "Gone");
      forgetFontChecks();
      expect(missingFontWarning(s({ editorFontFamily: "custom", editorFontCustom: "Gone" }), "editor")).toBe(
        "Gone isn't installed on this computer. Querithm is using an installed monospace font.",
      );
      useFontStatus.setState({ editorUsing: "default" });
      // "Other installed font…" with no name yet: the default is what is loading.
      useFontStatus.setState({ editor: "timeout", editorFor: "custom|", editorUsing: "installed" });
      expect(missingFontWarning(s({ editorFontFamily: "custom", editorFontCustom: "" }), "editor")).toBe(
        "Cascadia Mono is still loading. Querithm is using an installed monospace font until it is ready.",
      );
      useFontStatus.setState({ editorUsing: "default" });
      useFontStatus.setState({ editor: "timeout", grid: "timeout", editorFor: "cascadia-mono|", gridFor: "cascadia-mono|" });
      expect(missingFontWarning(s(), "grid")).toBeNull();
      // The default itself did not load: the message never claims to use the font that failed.
      expect(missingFontWarning(s(), "editor")).toBe(
        "Cascadia Mono is still loading. Querithm is using an installed monospace font until it is ready.",
      );
      useFontStatus.setState({ editor: "ok", grid: "ok" });
      expect(missingFontWarning(s({ editorFontFamily: "jetbrains-mono" }), "editor")).toBeNull();
    } finally {
      useFontStatus.setState({ editor: "ok", grid: "ok" });
    }
  });
  it("a status found for the previous font says nothing about the new one while it loads", () => {
    // The previous apply found JetBrains Mono slow; the user has since picked Cascadia Mono, whose apply is still running.
    useFontStatus.setState({ editor: "timeout", grid: "timeout", editorFor: "jetbrains-mono|", gridFor: "jetbrains-mono|" });
    try {
      expect(missingFontWarning(s({ editorFontFamily: "cascadia-mono" }), "editor")).toBeNull();
      expect(missingFontWarning(s({ editorFontFamily: "jetbrains-mono" }), "editor")).toMatch(/^JetBrains Mono is still loading/);
    } finally {
      useFontStatus.setState({ editor: "ok", grid: "ok", editorFor: "", gridFor: "" });
    }
  });
  it("a typed name kept after picking a preset is no change you can see (not Modified, not counted by Reset fonts)", () => {
    const st = s({ editorFontFamily: "jetbrains-mono", editorFontCustom: "Hack", gridFontFamily: "editor", gridFontCustom: "Hack" });
    expect(changedFontKeys(st)).toEqual(["editorFontFamily"]);
    expect(fontKeyInUse(st, "editorFontCustom")).toBe(false);
    expect(fontKeyInUse(s({ editorFontFamily: "custom" }), "editorFontCustom")).toBe(true);
    expect(changedFontKeys(s({ editorFontFamily: "custom", editorFontCustom: "Hack" }))).toEqual(["editorFontFamily", "editorFontCustom"]);
  });
  it("bundled presets are never checked; a typed name is; System needs one of its installed fonts", () => {
    expect(presetAvailable("cascadia-mono")).toBe(true);
    expect(presetAvailable("jetbrains-mono")).toBe(true);
    expect(h.available).not.toHaveBeenCalled();
    h.available.mockImplementation((f) => f === "Menlo");
    expect(presetAvailable("system")).toBe(true);
    forgetFontChecks();
    h.available.mockImplementation(() => false);
    expect(presetAvailable("system")).toBe(false);
    expect(presetAvailable("custom", "NoSuchFont123")).toBe(false);
    expect(presetAvailable("custom", "")).toBe(true);
    h.available.mockImplementation(() => null); // no canvas: cannot tell, so no warning
    forgetFontChecks();
    expect(presetAvailable("custom", "Fira Code")).toBeNull();
  });

  it("checks each family once until the picker opens again", () => {
    h.available.mockImplementation(() => false);
    presetAvailable("custom", "Nope");
    presetAvailable("custom", "Nope");
    expect(h.available).toHaveBeenCalledTimes(1);
    forgetFontChecks();
    presetAvailable("custom", "Nope");
    expect(h.available).toHaveBeenCalledTimes(2);
  });

  it("names the missing font and the one used instead; a grid that follows the editor leaves it to the editor row", () => {
    h.available.mockImplementation(() => false);
    const st = s({ editorFontFamily: "custom", editorFontCustom: "NoSuchFont123" });
    expect(missingFont(st, "editor")).toBe("NoSuchFont123");
    expect(missingFontWarning(st, "editor")).toBe("NoSuchFont123 isn't installed on this computer. Querithm is using Cascadia Mono.");
    expect(missingFont(st, "grid")).toBeNull();
    expect(missingFontWarning(s({ gridFontFamily: "system" }), "grid")).toMatch(/^None of the system monospace fonts .* Querithm is using Cascadia Mono\.$/);
    expect(missingFontWarning(s(), "editor")).toBeNull();
  });
});

describe("registry rows for fonts", () => {
  it("every font key is a row in the Appearance groups, in order", () => {
    const rows = settingDefs.filter((d) => ["Readability", "Editor font", "Results grid font"].includes(d.group));
    expect(rows.every((d) => d.page === "appearance")).toBe(true);
    expect(rows.map((d) => [d.group, d.id])).toEqual([
      ["Readability", "readability"],
      ["Editor font", "editorFontFamily"], ["Editor font", "editorFontSize"], ["Editor font", "editorLineHeight"], ["Editor font", "editorFontWeight"],
      ["Results grid font", "gridFontFamily"], ["Results grid font", "gridFontSize"], ["Results grid font", "gridRowDensity"], ["Results grid font", "gridFontWeight"],
    ]);
    expect([...rows.flatMap((d) => d.keys)].sort()).toEqual([...FONT_KEYS].sort());
    // The label search and the smoke test find stays exactly "Font size".
    expect(defOf("editorFontSize").label).toBe("Font size");
    expect(defOf("gridFontSize").control).toMatchObject({ kind: "number", min: 9, max: 20 });
  });

  it("search finds them by the words people use", () => {
    const ids = (q: string) => searchSettings(q).map((d) => d.id);
    expect(ids("hard to read")).toEqual(expect.arrayContaining(["readability", "editorFontFamily", "editorFontSize", "gridFontSize"]));
    expect(ids("row height")).toEqual(expect.arrayContaining(["readability", "gridRowDensity"]));
    expect(ids("font")).toEqual(expect.arrayContaining(["readability", "editorFontFamily", "gridFontFamily", "editorFontWeight"]));
    for (const w of ["typeface", "readable", "small text", "blurry", "dyslexia", "line height", "line spacing", "density", "monospace", "Consolas", "Cascadia", "JetBrains", "weight", "bold"])
      expect(ids(w).length, w).toBeGreaterThan(0);
  });

  it("small sizes carry a note; the grid font says it follows the editor; a missing font warns with a fix", () => {
    expect(defOf("editorFontSize").note!(s({ editorFontSize: 10 }))).toBe("Text under 11 px is hard to read for many people.");
    expect(defOf("editorFontSize").note!(s({ editorFontSize: 11 }))).toBeNull();
    expect(defOf("gridFontSize").note!(s({ gridFontSize: 9 }))).toMatch(/under 11 px/);
    expect(defOf("gridFontFamily").disabledWhy!(s())).toBe("Follows the editor font.");
    expect(defOf("gridFontFamily").disabledWhy!(s({ gridFontFamily: "jetbrains-mono" }))).toBeNull();
    h.available.mockImplementation(() => false);
    expect(defOf("editorFontFamily").warning!(s({ editorFontFamily: "custom", editorFontCustom: "Nope" }))).toMatch(/^Nope isn't installed/);
    expect(defOf("editorFontFamily").warningFix).toEqual({ label: "Use Cascadia Mono", patch: { editorFontFamily: "cascadia-mono" } });
    expect(defOf("readability").note!(s({ uiScale: 125, editorFontSize: 16 }))).toBe("At 125 % interface scale the editor shows 20 px text and the results grid 15 px.");
    expect(defOf("readability").note!(s())).toBeNull();
  });
});

describe("Open font settings", () => {
  it("opens Appearance focused on the editor font picker", () => {
    openFontSettings();
    expect(useUi.getState().dialogs.at(-1)).toMatchObject({ kind: "settings", page: "appearance", focus: "editorFontFamily" });
  });
});
