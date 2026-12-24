// @vitest-environment jsdom
import { beforeEach, describe, expect, it, vi } from "vitest";

const hover = vi.hoisted(() => ({ created: vi.fn(), setFactory: vi.fn(), createInstance: vi.fn() }));
vi.mock("monaco-editor/esm/vs/base/browser/ui/hover/hoverDelegateFactory.js", () => ({ setHoverDelegateFactory: hover.setFactory }));
vi.mock("monaco-editor/esm/vs/editor/standalone/browser/standaloneServices.js", () => ({
  StandaloneServices: { initialize: () => ({ createInstance: hover.createInstance }) },
}));
vi.mock("monaco-editor/esm/vs/platform/hover/browser/hover.js", () => ({ WorkbenchHoverDelegate: "delegate" }));
vi.mock("../monacoContrib", () => ({}));
vi.mock("monaco-editor/esm/vs/editor/editor.worker?worker", () => ({ default: class FakeWorker {} }));
vi.mock("monaco-editor/esm/vs/editor/editor.api", async () => {
  const { fake } = await import("./fakeMonaco");
  return { ...fake.monaco, editor: { ...fake.monaco.editor, onDidCreateDiffEditor: hover.created } };
});

const { fake } = await import("./fakeMonaco");
const m = await import("../monaco");
const { SYNTAX_THEMES } = await import("../syntaxTheme");

function theme() {
  const call = fake.monaco.editor.defineTheme.mock.calls.at(-1)!;
  return call[1] as { base: string; colors: Record<string, string>; rules: Array<{ token: string; foreground: string; fontStyle?: string }> };
}

describe("monaco bootstrap", () => {
  beforeEach(() => {
    document.documentElement.removeAttribute("data-theme");
    document.documentElement.removeAttribute("data-syntax");
    document.documentElement.removeAttribute("style");
  });

  it("registers every dialect's SQL language once and defines the theme", () => {
    m.initMonaco();
    m.initMonaco();
    const ids = fake.monaco.languages.register.mock.calls.map((c) => c[0].id);
    expect(ids).toEqual(["tsql", "pgsql", "sqlite", "mysql", "duckdb", "oracle", "clickhouse", "cockroachdb", "cql"]);
    expect(fake.monaco.languages.setMonarchTokensProvider).toHaveBeenCalledTimes(9);
    expect(fake.monaco.languages.setLanguageConfiguration).toHaveBeenCalledTimes(9);
    expect(fake.monaco.editor.defineTheme).toHaveBeenCalledTimes(1);
    expect(fake.monaco.editor.setTheme).toHaveBeenCalledWith("querithm");
    expect((self as any).MonacoEnvironment.getWorker()).toBeTruthy();
  });

  it("restores the root hover factory when a diff opens so suggestions and Find survive its disposal", () => {
    m.initMonaco();
    expect(hover.created).toHaveBeenCalledTimes(1);
    hover.created.mock.calls[0][0]();
    const factory = hover.setFactory.mock.calls[0][0];
    factory("element", false);
    factory("mouse", true);
    expect(hover.createInstance.mock.calls).toEqual([["delegate", "element", false, {}], ["delegate", "mouse", true, {}]]);
  });

  it("gives Monaco an identical theme once (each setTheme re-colors every model); a changed variable applies again", () => {
    const s = document.documentElement.style;
    s.setProperty("--q-bg", "#121212");
    m.applyMonacoTheme();
    const defined = fake.monaco.editor.defineTheme.mock.calls.length;
    const set = fake.monaco.editor.setTheme.mock.calls.length;
    m.applyMonacoTheme();
    m.applyMonacoTheme();
    expect(fake.monaco.editor.defineTheme.mock.calls.length).toBe(defined);
    expect(fake.monaco.editor.setTheme.mock.calls.length).toBe(set);
    s.setProperty("--q-bg", "#131313"); // same theme ids, another value: still applied
    m.applyMonacoTheme();
    expect(fake.monaco.editor.defineTheme.mock.calls.length).toBe(defined + 1);
    expect(fake.monaco.editor.setTheme.mock.calls.length).toBe(set + 1);
    expect(theme().colors["editor.background"]).toBe("#131313");
  });

  it("drops drawn semantic tokens only with a theme Monaco re-colors by (V7): the same theme under a new attribute drops none", async () => {
    const { setPaletteChangeHook } = await import("../themeState");
    const dropped = vi.fn();
    setPaletteChangeHook(dropped);
    const root = document.documentElement;
    delete root.dataset.comments;
    m.applyMonacoTheme();
    dropped.mockClear();
    const set = fake.monaco.editor.setTheme.mock.calls.length;
    // The document gets data-comments after the first apply (initMonaco runs first): no attribute already read as
    // italic, so Monaco gets no new theme, asks for no tokens, and the drawn ones must stay.
    root.dataset.comments = "italic";
    m.applyMonacoTheme();
    expect(fake.monaco.editor.setTheme.mock.calls.length).toBe(set);
    expect(dropped).not.toHaveBeenCalled();
    root.dataset.comments = "upright"; // a real change: a new theme, then the drop
    m.applyMonacoTheme();
    expect(fake.monaco.editor.setTheme.mock.calls.length).toBe(set + 1);
    expect(dropped).toHaveBeenCalledTimes(1);
    m.applyMonacoTheme();
    expect(dropped).toHaveBeenCalledTimes(1);
    delete root.dataset.comments;
    setPaletteChangeHook(() => {});
  });

  it("derives theme colors from the CSS variables: hex, rgba and a fallback", () => {
    const s = document.documentElement.style;
    s.setProperty("--q-bg", "#101010");
    s.setProperty("--q-fg", "#FFFFFF");
    s.setProperty("--q-sel", "rgba(255, 0, 128, 0.5)");
    s.setProperty("--q-line", "rgb(1, 2, 3)");
    m.applyMonacoTheme();
    const t = theme();
    expect(t.base).toBe("vs-dark");
    expect(t.colors["editor.background"]).toBe("#101010");
    expect(t.colors["editor.foreground"]).toBe("#FFFFFF");
    expect(t.colors["editor.selectionBackground"]).toBe("#ff008080");
    expect(t.colors["editorWidget.border"]).toBe("#010203ff");
    expect(t.colors["editorGutter.background"]).toBe("#101010");
    expect(t.colors["editorLineNumber.foreground"]).toBe("#888888");
    expect(t.rules.length).toBeGreaterThan(5);
    expect(t.rules.every((r) => /^[0-9a-f]{6}$/i.test(r.foreground))).toBe(true);
  });

  it("diff tints come from the --q-diff-* tokens (Monaco's own drop syntax colors below 4.5:1); line numbers are muted, not faint", () => {
    const s = document.documentElement.style;
    s.setProperty("--q-diff-insert", "rgba(16, 185, 129, 0.045)");
    s.setProperty("--q-diff-remove", "rgba(220, 38, 38, 0.085)");
    s.setProperty("--q-muted", "#8c949e");
    s.setProperty("--q-faint", "#4b5260");
    m.applyMonacoTheme();
    const c = theme().colors;
    expect(c["diffEditor.insertedLineBackground"]).toBe("#10b9810b");
    expect(c["diffEditor.insertedTextBackground"]).toBe("#10b9810b");
    expect(c["diffEditor.removedLineBackground"]).toBe("#dc262616");
    expect(c["diffEditor.removedTextBackground"]).toBe("#dc262616");
    expect(c["editorLineNumber.foreground"]).toBe("#8c949e");
  });

  it("the overview ruler marks every change in the loud --q-diff-*-bar colours; the gutter fill is left to CSS (it sits behind the line numbers)", () => {
    const s = document.documentElement.style;
    s.setProperty("--q-diff-insert-bar", "#4abb7a");
    s.setProperty("--q-diff-remove-bar", "#f84c41");
    m.applyMonacoTheme();
    const c = theme().colors;
    expect(c["diffEditorOverview.insertedForeground"]).toBe("#4abb7a");
    expect(c["diffEditorOverview.removedForeground"]).toBe("#f84c41");
    expect(c["diffEditorGutter.insertedLineBackground"]).toBeUndefined();
    expect(c["diffEditorGutter.removedLineBackground"]).toBeUndefined();
  });

  it("find, squiggles, word highlight and bracket match follow the theme tokens (docs/app-themes §4.3)", () => {
    const s = document.documentElement.style;
    s.setProperty("--q-warn", "#f59e0b");
    s.setProperty("--q-err", "#f97b7b");
    s.setProperty("--q-accent", "#60a5fa");
    s.setProperty("--q-fg", "#e6edf3");
    s.setProperty("--q-line", "#30363d");
    s.setProperty("--q-line-strong", "#6e7681");
    m.applyMonacoTheme();
    let c = theme().colors;
    // Find: a warn wash, never Monaco's opaque grey, a solid border on the current match and 60 % on the others.
    expect(c["editor.findMatchBackground"]).toBe("#f59e0b1a");
    expect(c["editor.findMatchBorder"]).toBe("#f59e0b");
    expect(c["editor.findMatchHighlightBorder"]).toBe("#f59e0b99");
    // Squiggles: error in --q-err; warning in its own amber mark (never --q-warn); info falls back to the accent.
    expect(c["editorError.foreground"]).toBe("#f97b7b");
    expect(c["editorWarning.foreground"]).toBe(m.WARN_MARK_FALLBACK.dark);
    expect(c["editorInfo.foreground"]).toBe("#60a5fa");
    expect(c["editorOverviewRuler.errorForeground"]).toBe("#f97b7b");
    expect(c["editor.wordHighlightBackground"]).toBe("#e6edf317");
    expect(c["editorBracketMatch.border"]).toBe("#6e7681");
    expect(c["editorBracketMatch.background"]).toBe("#00000000");
    // A theme that sets its own mark and info color gets them; light mode falls back to the deeper amber.
    s.setProperty("--q-warn-mark", "#e3cf55");
    s.setProperty("--q-info", "#7ab9e5");
    m.applyMonacoTheme();
    c = theme().colors;
    expect(c["editorWarning.foreground"]).toBe("#e3cf55");
    expect(c["editorInfo.foreground"]).toBe("#7ab9e5");
    s.removeProperty("--q-warn-mark");
    document.documentElement.dataset.theme = "light";
    m.applyMonacoTheme();
    expect(theme().colors["editorWarning.foreground"]).toBe(m.WARN_MARK_FALLBACK.light);
  });

  it("re-measures fonts once the editor webfont loads so selections line up with glyphs", async () => {
    fake.monaco.editor.remeasureFonts.mockClear();
    const listeners: Record<string, () => void> = {};
    const fonts = {
      load: vi.fn(() => Promise.resolve([])),
      addEventListener: vi.fn((type: string, l: () => void) => { listeners[type] = l; }),
    } as unknown as FontFaceSet;
    m.remeasureOnFontLoad(fonts);
    // The chosen editor font (the default, Cascadia Mono): upright and its italic face.
    expect(fonts.load).toHaveBeenCalledWith('400 14px "Cascadia Mono Variable"');
    expect(fonts.load).toHaveBeenCalledWith('italic 400 14px "Cascadia Mono Variable"');
    await vi.waitFor(() => expect(fake.monaco.editor.remeasureFonts).toHaveBeenCalledTimes(1));
    listeners.loadingdone();
    expect(fake.monaco.editor.remeasureFonts).toHaveBeenCalledTimes(2);
    m.remeasureOnFontLoad(undefined);
  });

  it("loads the face the editor font setting names: JetBrains Mono upright only; an installed font loads nothing", async () => {
    const { useSettings } = await import("../../store/settings");
    const s = useSettings.getState();
    expect(m.editorFaces({ ...s, editorFontFamily: "jetbrains-mono", editorFontWeight: "500" })).toEqual(['500 14px "JetBrains Mono Variable"']);
    expect(m.editorFaces({ ...s, editorFontFamily: "cascadia-mono", editorFontWeight: "600" })).toEqual(['600 14px "Cascadia Mono Variable"', 'italic 600 14px "Cascadia Mono Variable"']);
    expect(m.editorFaces({ ...s, editorFontFamily: "system" })).toEqual([]);
    expect(m.editorFaces({ ...s, editorFontFamily: "custom", editorFontCustom: "Fira Code" })).toEqual([]);
    const fonts = { load: vi.fn(() => Promise.resolve([])), addEventListener: vi.fn() } as unknown as FontFaceSet;
    m.remeasureOnFontLoad(fonts, ['500 14px "JetBrains Mono Variable"']);
    expect(fonts.load).toHaveBeenCalledTimes(1);
    expect(fonts.load).toHaveBeenCalledWith('500 14px "JetBrains Mono Variable"');
  });

  it("before the settings load, preloads the face the start cache names, not the default's (no wasted load on a cold start)", async () => {
    const { useSettings } = await import("../../store/settings");
    const { FONT_BOOT_CACHE, resetFontEffects } = await import("../../app/fontEffects");
    const was = useSettings.getState().loaded;
    localStorage.setItem(FONT_BOOT_CACHE, JSON.stringify({ v: 1, editorFontFamily: "jetbrains-mono", editorFontWeight: "500" }));
    resetFontEffects();
    try {
      useSettings.setState({ loaded: false });
      expect(m.editorFaces()).toEqual(['500 14px "JetBrains Mono Variable"']);
      // Once loaded, the settings themselves (the cache is only the start's guess).
      useSettings.setState({ loaded: true, editorFontFamily: "cascadia-mono", editorFontWeight: "400" });
      expect(m.editorFaces()).toEqual(['400 14px "Cascadia Mono Variable"', 'italic 400 14px "Cascadia Mono Variable"']);
    } finally {
      localStorage.removeItem(FONT_BOOT_CACHE);
      resetFontEffects();
      useSettings.setState({ loaded: was });
    }
  });

  it("drops italic from every token rule when the editor font has no italic face (data-editor-italic)", () => {
    const root = document.documentElement;
    root.dataset.syntax = "color-blind"; // comments, #temp and variables italic
    delete root.dataset.comments;
    m.applyMonacoTheme();
    const italicRules = () => theme().rules.filter((r) => r.fontStyle?.includes("italic")).map((r) => r.token);
    expect(italicRules().length).toBeGreaterThan(0);
    root.dataset.editorItalic = "none";
    m.applyMonacoTheme();
    expect(italicRules()).toEqual([]);
    expect(theme().rules.some((r) => r.fontStyle === "bold")).toBe(true); // bold stays
    delete root.dataset.editorItalic;
    m.applyMonacoTheme();
    expect(italicRules().length).toBeGreaterThan(0);
    delete root.dataset.syntax;
  });

  it("uses the light base theme when the document is light", () => {
    document.documentElement.dataset.theme = "light";
    m.applyMonacoTheme();
    expect(theme().base).toBe("vs");
  });

  it("handles CSS minifier shorthand (#rgb, #rgba, #rrggbbaa) produced by production builds", () => {
    document.documentElement.dataset.theme = "light";
    const s = document.documentElement.style;
    s.setProperty("--q-bg", "#fff");
    s.setProperty("--q-panel", "#f6f8fa");
    s.setProperty("--q-sel", "#2563eb26");
    s.setProperty("--q-line", "#abcd");
    m.applyMonacoTheme();
    const t = theme();
    expect(t.base).toBe("vs");
    expect(t.colors["editor.background"]).toBe("#ffffff");
    expect(t.colors["editorGutter.background"]).toBe("#ffffff");
    expect(t.colors["minimap.background"]).toBe("#ffffff");
    expect(t.colors["editor.lineHighlightBackground"]).toBe("#f6f8fa");
    expect(t.colors["editor.selectionBackground"]).toBe("#2563eb26");
    // The selection looks the same unfocused (Run takes the focus).
    expect(t.colors["editor.inactiveSelectionBackground"]).toBe("#2563eb26");
    expect(t.colors["editorWidget.border"]).toBe("#aabbccdd");
    // Snippet tabstops use a subtle accent tint and hide the final-tabstop cursor-like bar.
    expect(t.colors["editor.snippetFinalTabstopHighlightBackground"]).toBe("#00000000");
    expect(t.colors["editor.snippetFinalTabstopHighlightBorder"]).toBe("#00000000");
    expect(t.colors["editor.snippetTabstopHighlightBackground"]).toMatch(/^#[0-9a-f]{6}14$/i);
    expect(t.colors["editor.snippetTabstopHighlightBorder"]).toMatch(/^#[0-9a-f]{6}40$/i);
  });

  it("token colors come from the syntax theme named by data-syntax, in the document's mode; brackets cycle its three colors", () => {
    const std = SYNTAX_THEMES.find((t) => t.id === "standard")!;
    document.documentElement.dataset.syntax = "standard";
    document.documentElement.style.setProperty("--q-err", "#f97b7b");
    document.documentElement.style.setProperty("--q-fg", "#e6edf3");
    m.applyMonacoTheme();
    let t = theme();
    const rule = (token: string) => t.rules.find((r) => r.token === token)!;
    expect(rule("keyword").foreground).toBe(std.dark.keyword.slice(1));
    expect(rule("keyword").fontStyle).toBe("bold");
    expect(rule("number.hex").foreground).toBe(std.dark.number.slice(1));
    expect(rule("identifier.temp")).toMatchObject({ foreground: std.dark.ident.slice(1), fontStyle: "italic" });
    expect(rule("delimiter").foreground).toBe("e6edf3");
    expect(t.colors["editorBracketHighlight.foreground1"]).toBe(std.dark.bracket1);
    expect(t.colors["editorBracketHighlight.foreground3"]).toBe(std.dark.bracket3);
    expect(t.colors["editorBracketHighlight.foreground4"]).toBe("#00000000");
    expect(t.colors["editorBracketHighlight.unexpectedBracket.foreground"]).toBe("#f97b7b");
    document.documentElement.dataset.theme = "light";
    m.applyMonacoTheme();
    t = theme();
    expect(t.rules.find((r) => r.token === "keyword")!.foreground).toBe(std.light.keyword.slice(1));
    expect(t.colors["editorBracketHighlight.foreground2"]).toBe(std.light.bracket2);
  });

  it("an unknown syntax theme id (old store.db, hand edit) falls back to Standard", () => {
    document.documentElement.dataset.syntax = "no-such-theme";
    m.applyMonacoTheme();
    expect(theme().rules.find((r) => r.token === "keyword")!.foreground).toBe(SYNTAX_THEMES[0].dark.keyword.slice(1));
  });
});
