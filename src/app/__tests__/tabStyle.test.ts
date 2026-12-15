// @vitest-environment jsdom
import { readFileSync } from "node:fs";
import { join } from "node:path";
import { afterEach, describe, expect, it, vi } from "vitest";
import { renderHook } from "@testing-library/react";
import {
  TAB_SURFACES, clearColorCache, connectionText, contrastRatio, fillForWhite, readableOn, readableOnAll, readableOnSurface, readableOnTint, themeObserverCount, toOklch,
  useThemeKey,
} from "../tabStyle";

const css = readFileSync(join(process.cwd(), "src/theme/tokens.css"), "utf8");
const rgb = (h: string) => [1, 3, 5].map((i) => parseInt(h.slice(i, i + 2), 16)) as [number, number, number];
/** The body of the first rule with exactly this selector. */
const rule = (sel: string) => css.slice(css.indexOf(`${sel} {`), css.indexOf("}", css.indexOf(`${sel} {`)));

const themes = [...css.matchAll(/--q-bg:/g)].slice(0, 2).map((m) => {
  const block = css.slice(m.index, m.index + 4000);
  const get = (name: string) => block.match(new RegExp(`${name}:\\s*(#[0-9a-f]{6})`, "i"))![1];
  return {
    bg: get("--q-bg"), panel: get("--q-panel"), hover: get("--q-hover"), rowSel: get("--q-row-sel"), line: get("--q-line"), accent: get("--q-accent"), lineStrong: get("--q-line-strong"),
    warnSolid: get("--q-warn-solid"), warnSolidFg: get("--q-warn-solid-fg"), raised: get("--q-raised"), overlaySel: get("--q-overlay-sel"),
    envs: ["local", "dev", "test", "staging", "prod"].map((e) => get(`--q-env-${e}`)),
  };
});

describe("tab surfaces (strip redesign D1–D3, owner revision 4)", () => {
  it("the shown tab of every group lifts to the editor's surface; every other tab is transparent on the panel", () => {
    expect(css).toMatch(/html \{[^}]*--q-tab-active: var\(--q-bg\);/);
    expect(css).toMatch(/html \{[^}]*--q-tab-edge: color-mix\(in srgb, var\(--q-line-strong\) 85%, var\(--q-fg\)\);/);
    for (const v of ["activegroup-visiblepanel", "inactivegroup-visiblepanel"]) {
      expect(css).toContain(`--dv-${v}-tab-background-color: var(--q-tab-active);`);
    }
    for (const v of ["activegroup-hiddenpanel", "inactivegroup-hiddenpanel"]) {
      expect(css).toContain(`--dv-${v}-tab-background-color: transparent;`);
    }
    // The fitted text colours use the same surface (TAB_SURFACES names --q-bg directly).
    expect(TAB_SURFACES[2]).toBe("var(--q-bg)");
    // Under the pointer the shown tab keeps its surface, in a split group too.
    expect(css).not.toContain(".dv-inactive-group .dv-tabs-container > .dv-tab.dv-active-tab:hover");
    expect(rule(".dv-tab.dv-active-tab .q-tab")).toContain("--q-row-bg: var(--q-tab-active);");
  });

  it("the shown tab's side edges are an absolute pseudo-element, and state rules set no padding, margin, font size or width (D26)", () => {
    // On every tab, transparent: a switch only changes its colour (no pseudo-element is made or removed).
    const base = rule("\n.q-tab::before");
    expect(base).toContain("position: absolute;");
    expect(base).toContain("inset: 0;");
    expect(base).toMatch(/border-left: 1px solid transparent;\s*border-right: 1px solid transparent;/);
    expect(rule(".dv-tab.dv-active-tab .q-tab::before")).toMatch(/\{\s*border-color: var\(--q-tab-edge\);\s*$/);
    // The shown tab keeps its surface under the pointer only because its rule follows the hover rule (same specificity).
    expect(css.indexOf(".dv-tab.dv-active-tab .q-tab {")).toBeGreaterThan(css.indexOf(".dv-tab:hover .q-tab {"));
    // Every rule whose selector depends on the active, hovered or focused state may only paint: a size change there
    // would make useFullDatabase measure again on every switch.
    // `border` and `border-left` etc. set a width too (`border-color` / `border-style` alone do not), and so do the
    // logical forms (`border-inline*`, `border-block*`), every padding / margin side, and the flex gaps.
    const sizing =
      /(?:^|[;{\s])(?:(?:padding|margin)(?:-[a-z]+(?:-[a-z]+)?)?|border(?:-(?:top|right|bottom|left|inline|block)(?:-(?:start|end))?)?(?:-width)?|(?:row-|column-)?gap|font-weight|font-size|letter-spacing|(?:min-|max-)?(?:width|inline-size))\s*:/;
    // The guard itself: it catches the shorthands, and lets colour-only borders through.
    for (const bad of [
      "border: 1px solid red", "border-left: 2px solid", "border-right-width: 2px", "padding: 0", "padding-left: 2px",
      "margin-inline-start: 1px", "border-inline: 1px solid", "border-inline-start: 2px solid", "border-inline-end-width: 1px",
      "border-block-start: 1px solid", "gap: 4px", "column-gap: 2px", "row-gap: 2px", "min-inline-size: 10px",
    ])
      expect(`{ ${bad}; }`).toMatch(sizing);
    for (const ok of ["border-color: red", "border-left-color: red", "border-style: solid", "border-inline-color: red", "border-inline-start-color: red"])
      expect(`{ ${ok}; }`).not.toMatch(sizing);
    const stateRules = [...css.matchAll(/([^{}]*\.dv-tab[^{}]*(?:\.dv-active-tab|:hover|:focus-visible)[^{}]*)\{([^}]*)\}/g)]
      .filter((m) => /\.q-tab/.test(m[1]) && !/\.q-tab-(?:x|slot|top)|\[data-q-sticky\]|:has\(/.test(m[1]));
    expect(stateRules.length).toBeGreaterThan(5);
    for (const [, sel, body] of stateRules) expect(body, sel.trim()).not.toMatch(sizing);
  });

  it("separators sit on each tab's left edge as a border and hide with plain sibling selectors", () => {
    const sep = rule(".q-tab-sep");
    expect(sep).toContain("left: 0;");
    expect(sep).toContain("width: 0;");
    expect(sep).toContain("border-left: 1px solid var(--q-tab-sep);");
    for (const s of [".dv-tab:first-child .q-tab-sep", ".dv-tab:hover + .dv-tab .q-tab-sep", ".dv-tab.dv-active-tab + .dv-tab .q-tab-sep"]) expect(css).toContain(s);
    // No :has() over tab siblings: `:has(~ …)` would restyle every earlier tab on a switch.
    expect(css).not.toMatch(/\.dv-tab:has\(\s*[+~]/);
  });

  it("inactive names are --q-muted; the shown and hovered names --q-fg", () => {
    // The strip's own rule (`.q-list-identity .q-tab-name` is the Ctrl+P rows').
    expect(css).toMatch(/\n\.q-tab-name \{\s*display: flex;\s*min-width: 0;\s*color: var\(--q-muted\);/);
    expect(css).toMatch(/\.dv-tab:hover \.q-tab \.q-tab-name,\s*\.dv-tab\.dv-active-tab \.q-tab \.q-tab-name,\s*\.dv-tab:focus-visible \.q-tab \.q-tab-name \{\s*color: var\(--q-fg\);/);
  });

  it("forced colours draw the shown tab's bar and edges and the separators in system colours", () => {
    const at = css.lastIndexOf("@media (forced-colors: active)");
    const block = css.slice(at, css.indexOf("\n}\n", at));
    expect(block).toMatch(/\.dv-active-group \.dv-tab\.dv-active-tab \.q-tab::after \{\s*forced-color-adjust: none;\s*background: Highlight;/);
    expect(block).toMatch(/\.dv-inactive-group \.dv-tab\.dv-active-tab \.q-tab::after \{\s*forced-color-adjust: none;\s*background: CanvasText;/);
    expect(block).toMatch(/\.q-tab::before \{\s*forced-color-adjust: none;/);
    expect(block).toMatch(/\.dv-tab\.dv-active-tab \.q-tab::before \{\s*border-color: Highlight;/);
    // An unfocused split group's shown tab: edges and bar both CanvasText (its selector outranks the Highlight one).
    expect(block).toMatch(/\.dv-inactive-group \.dv-tab\.dv-active-tab \.q-tab::before \{\s*border-color: CanvasText;/);
    expect(block).toMatch(/\.q-tab-sep \{\s*forced-color-adjust: none;\s*border-color: GrayText;/);
  });

  it("the strip's scroll thumb uses the variable Dockview reads, in --q-line-strong", () => {
    expect(css).toContain("--dv-scrollbar-background-color: var(--q-line-strong);");
    expect(css).not.toContain("--dv-tabs-container-scrollbar-color");
  });

  it("the close slot sits on line 1 and every tab keeps its room, so activation never changes the name's width (D12, revised in c2b56db)", () => {
    const rule = (sel: string) => css.slice(css.indexOf(`${sel} {`), css.indexOf("}", css.indexOf(`${sel} {`)));
    expect(rule(".q-tab-slot")).toContain("position: absolute;");
    // 26 px in the tab's width (+38 px in all), kept by every tab. A width, not a flex-basis: the content size a tab
    // takes its width from ignores flex-basis (a basis alone made mid-length tabs 22 px narrower).
    const spacer = rule(".q-tab-top::after");
    expect(spacer).toContain("width: 26px;");
    expect(spacer).toContain("min-width: 26px;");
    expect(spacer).toContain("flex-shrink: 0;");
    expect(spacer).not.toMatch(/flex(-basis)?:/);
    // Regression (owner, 2026-12-03): with no height the spacer had no area, Chrome left it out of the line's
    // scrollWidth, useFullDatabase sized a pinned one-line tab without it, and the pin covered the database name.
    expect(spacer).toMatch(/(?:^|[\s;{])height: 1px;/);
    // Drawn over a name, the × hides it behind the tab's own surface.
    expect(rule(".q-tab-x")).toContain("background: var(--q-row-bg);");
  });

  it.each([0, 1])("theme %i: the active bar reaches 3:1 on the shown tab, the split bar and the side edges 3:1 on the panel and the shown tab", (i) => {
    const t = themes[i];
    expect(contrastRatio(rgb(t.accent), rgb(t.bg))).toBeGreaterThanOrEqual(3);
    expect(contrastRatio(rgb(t.lineStrong), rgb(t.panel))).toBeGreaterThanOrEqual(3);
    expect(contrastRatio(rgb(t.lineStrong), rgb(t.bg))).toBeGreaterThanOrEqual(3);
  });

  it.each([0, 1])("theme %i: the TX pill's text reaches 4.5:1 on it, and the pill 3:1 on every tab surface", (i) => {
    const t = themes[i];
    expect(contrastRatio(rgb(t.warnSolidFg), rgb(t.warnSolid))).toBeGreaterThanOrEqual(4.5);
    for (const s of [t.panel, t.hover, t.bg]) expect(contrastRatio(rgb(t.warnSolid), rgb(s))).toBeGreaterThanOrEqual(3);
  });

  it.each([0, 1])("theme %i, guard layout: PRD's text reaches 4.5:1 on its chip; STG's and DROP's outline text 4.5:1 on every tab surface", (i) => {
    const block = css.slice([...css.matchAll(/--q-bg:/g)][i].index);
    const get = (name: string) => block.match(new RegExp(`${name}:\\s*(#[0-9a-f]{6})`, "i"))![1];
    const t = themes[i];
    expect(contrastRatio(rgb(get("--q-accent-fg")), rgb(get("--q-err-solid")))).toBeGreaterThanOrEqual(4.5);
    for (const s of [t.panel, t.hover, t.bg]) {
      expect(contrastRatio(rgb(get("--q-warn")), rgb(s))).toBeGreaterThanOrEqual(4.5);
      expect(contrastRatio(rgb(get("--q-err")), rgb(s))).toBeGreaterThanOrEqual(4.5);
    }
    expect(rule('.q-tab-chip[data-env="prod"]')).toContain("background: var(--q-err-solid);");
    expect(rule('.q-tab-chip[data-env="staging"]')).toContain("color: var(--q-warn);");
  });

  it("the strip is 40 px in the two-line layouts and 32 px in the one-line ones; the Object Explorer's header follows it", () => {
    expect(css).toMatch(/:root \{\s*--q-strip-h: 40px;/);
    expect(css).toMatch(/:root:is\(\[data-tab-layout="singleLine"\], \[data-tab-layout="numbered"\]\) \{\s*--q-strip-h: 32px;/);
    expect(css).toContain("--dv-tabs-and-actions-container-height: var(--q-strip-h);");
    const explorer = readFileSync(join(process.cwd(), "src/explorer/Explorer.tsx"), "utf8");
    expect(explorer).toMatch(/aria-label="Object Explorer" className="h-\(--q-strip-h\)/);
    // The separator stays centred at either height.
    expect(rule(".q-tab-sep")).toContain("top: calc(50% - 9px);");
    // One line: the name neither stretches nor gives way to a full strip (only past 180 px is it cut), so a crowded
    // strip scrolls instead of cutting names; a small muted dot sits between name and database ("Query1 • Sales").
    const l1 = rule('.q-tab:is([data-layout="singleLine"], [data-layout="numbered"]) .q-tab-l1');
    expect(l1).toContain("flex: none;");
    expect(l1).toContain("max-width: 180px;");
    const dot = rule(".q-tab-l2.q-tab-tail::before");
    expect(dot).toMatch(/width: 4px;\s*height: 4px;\s*border-radius: 50%;\s*background: var\(--q-muted\);/);
    expect(rule(".q-tab-dot")).toMatch(/width: 8px;\s*height: 8px;/); // the "modified" dot stays twice the size
  });

  it("one line: no room is kept for ×, which shows over the line's end on hover or focus only, the active tab included", () => {
    const one = ':is([data-layout="singleLine"], [data-layout="numbered"])';
    // The spacer is gone unless the slot always shows something (dot, pin, rename field).
    expect(rule(`.q-tab${one}:not([data-dirty], [data-pinned], [data-editing]) .q-tab-top::after`)).toMatch(/width: 0;\s*min-width: 0;/);
    // The active tab hides × until hovered or focused…
    expect(rule(`.dv-tab.dv-active-tab .q-tab${one}:not([data-dirty]) .q-tab-x`)).toContain("display: none;");
    expect(rule(`.dv-tab.dv-active-tab:is(:hover, :focus-visible) .q-tab${one}:not([data-dirty]) .q-tab-x`)).toContain("display: flex;");
    // …and, like the other tabs, fades its text into it instead of cutting it at ×'s edge.
    expect(rule(`.dv-tab.dv-active-tab .q-tab${one}:not([data-dirty], [data-editing]) .q-tab-x::before`)).toContain("linear-gradient(to right, transparent, var(--q-row-bg))");
    // Inactive tabs already show × only on hover / focus, over a background that hides the text under it.
    expect(rule(".q-tab-x")).toContain("display: none;");
    expect(rule(".q-tab-x")).toContain("background: var(--q-row-bg);");
  });
});

const hueShift = (a: string, b: string) => {
  const d = Math.abs(toOklch(rgb(a))[2] - toOklch(rgb(b))[2]) * (180 / Math.PI);
  return Math.min(d, 360 - d);
};

describe("connection text on a tab", () => {
  it("no tab draws a Prod band (owner revision 5)", () => {
    expect(css).not.toContain(".q-tab-band");
    for (const f of ["src/app/QueryTab.tsx", "src/app/ToolTab.tsx"]) expect(readFileSync(join(process.cwd(), f), "utf8"), f).not.toContain("q-tab-band");
  });

  it("reads both themes from the tokens", () => expect(themes).toHaveLength(2));

  it("the database text reaches 4.5:1 on every tab surface for every environment and custom colours, keeping the hue", () => {
    for (const t of themes) {
      const surfaces = [t.panel, t.hover, t.bg];
      for (const env of [...t.envs, "#ff00ff", "#0ea5e9", "#facc15"]) {
        const out = readableOnAll(env, surfaces)!;
        for (const bg of surfaces) expect(contrastRatio(rgb(out), rgb(bg)), `${env} on ${bg}`).toBeGreaterThanOrEqual(4.5);
        expect(hueShift(env, out), `${env} → ${out}`).toBeLessThan(12);
      }
    }
  });

  it("the Ctrl+P and Ctrl+Tab rows fit the same way on the list and its highlighted row", () => {
    for (const t of themes) {
      const surfaces = [t.raised, t.hover, t.overlaySel];
      for (const env of t.envs) {
        const out = readableOnAll(env, surfaces)!;
        for (const bg of surfaces) expect(contrastRatio(rgb(out), rgb(bg)), `${env} on ${bg}`).toBeGreaterThanOrEqual(4.5);
      }
    }
  });

  it("keeps the color saturated instead of washing it toward the text color", () => {
    const dark = themes[0];
    const prod = readableOn(dark.envs[4], dark.rowSel)!;
    expect(toOklch(rgb(prod))[1]).toBeGreaterThan(0.08);
    expect(toOklch(rgb(readableOn(dark.envs[1], dark.rowSel)!))[1]).toBeGreaterThan(0.08);
  });

  it("leaves a color that already passes unchanged; lightens on dark, darkens on light", () => {
    expect(readableOn("#ffffff", "#000000")).toBe("#ffffff");
    const onDark = readableOn("#ef4444", "#264476")!;
    const onLight = readableOn("#d97706", "#bcd2fa")!;
    expect(toOklch(rgb(onDark))[0]).toBeGreaterThan(toOklch(rgb("#ef4444"))[0]);
    expect(toOklch(rgb(onLight))[0]).toBeLessThan(toOklch(rgb("#d97706"))[0]);
    expect(readableOn("#abc", "#000")).toBe("#aabbcc");
    expect(readableOn("red", "#000")).toBeNull();
  });

  describe("on the page", () => {
    const root = document.documentElement.style;
    const vars = (t: (typeof themes)[number]) => {
      root.setProperty("--q-panel", t.panel);
      root.setProperty("--q-hover", t.hover);
      root.setProperty("--q-bg", t.bg);
      root.setProperty("--q-env-prod", t.envs[4]);
      root.setProperty("--q-env-dev", t.envs[1]);
      clearColorCache();
    };
    afterEach(() => {
      for (const v of ["--q-panel", "--q-hover", "--q-bg", "--q-env-prod", "--q-env-dev", "--q-muted"]) root.removeProperty(v);
      clearColorCache();
    });

    it.each([0, 1])("theme %i: Prod's database text is fitted to 4.5:1 on every tab surface (it carries Prod on the strip; owner revision 5)", (i) => {
      const t = themes[i];
      vars(t);
      const prod = connectionText("var(--q-env-prod)");
      for (const s of [t.panel, t.hover, t.bg]) expect(contrastRatio(rgb(prod), rgb(s))).toBeGreaterThanOrEqual(4.5);
    });

    it.each([0, 1])("theme %i: Prod's and Dev's fitted database colours stay apart on the tab surfaces (the strip's only Prod cue)", (i) => {
      const t = themes[i];
      vars(t);
      const prod = connectionText("var(--q-env-prod)");
      const dev = connectionText("var(--q-env-dev)");
      expect(prod).toMatch(/^#[0-9a-f]{6}$/i);
      expect(dev).toMatch(/^#[0-9a-f]{6}$/i);
      // Fitting moves lightness only (hue kept within 12°): the two stay in clearly different hue families.
      expect(hueShift(prod, dev), `${prod} vs ${dev}`).toBeGreaterThanOrEqual(60);
      // And both stay coloured, not washed toward the same grey.
      for (const c of [prod, dev]) expect(toOklch(rgb(c))[1], c).toBeGreaterThan(0.08);
    });

    it.each([0, 1])("theme %i: connectionText fits a theme variable on the tab's three surfaces", (i) => {
      const t = themes[i];
      vars(t);
      const dev = connectionText("var(--q-env-dev)");
      for (const s of [t.panel, t.hover, t.bg]) expect(contrastRatio(rgb(dev), rgb(s))).toBeGreaterThanOrEqual(4.5);
      expect(connectionText("var(--q-env-nope)")).toBe("var(--q-env-nope)");
      expect(TAB_SURFACES).toEqual(["var(--q-panel)", "var(--q-hover)", "var(--q-bg)"]);
    });

    it("reads each CSS variable once per theme, not on every call (D26)", () => {
      vars(themes[0]);
      const spy = vi.spyOn(window, "getComputedStyle");
      for (let i = 0; i < 50; i++) connectionText("var(--q-env-dev)");
      expect(spy.mock.calls.length).toBeLessThanOrEqual(4);
      spy.mockRestore();
    });

    it("one theme observer serves every subscriber, and a theme switch empties the caches", async () => {
      const a = renderHook(() => useThemeKey());
      const b = renderHook(() => useThemeKey());
      expect(themeObserverCount()).toBe(1);
      vars(themes[0]);
      const dark = connectionText("var(--q-env-dev)");
      root.setProperty("--q-env-dev", themes[1].envs[1]);
      root.setProperty("--q-panel", themes[1].panel);
      root.setProperty("--q-hover", themes[1].hover);
      root.setProperty("--q-bg", themes[1].bg);
      expect(connectionText("var(--q-env-dev)")).toBe(dark); // cached until the theme changes
      document.documentElement.dataset.theme = "light";
      await new Promise((r) => setTimeout(r, 0));
      expect(connectionText("var(--q-env-dev)")).not.toBe(dark);
      a.unmount();
      b.unmount();
      expect(themeObserverCount()).toBe(0);
      delete document.documentElement.dataset.theme;
    });

    it("darkens a fill under white text; unknown variables give null or the input", () => {
      root.setProperty("--q-env-dev", "#10b981");
      clearColorCache();
      const fill = fillForWhite("var(--q-env-dev)");
      expect(contrastRatio([255, 255, 255], rgb(fill))).toBeGreaterThanOrEqual(4.5);
      expect(hueShift("#10b981", fill)).toBeLessThan(8);
      expect(fillForWhite("var(--q-env-nope)")).toBe("var(--q-env-nope)");
      expect(readableOnSurface("var(--q-env-nope)", "var(--q-panel)")).toBeNull();
    });
  });
});

describe("readableOnTint (the profile editor's environment pill)", () => {
  const panels = [...css.matchAll(/--q-bg:/g)].slice(0, 2).map((m) => {
    const block = css.slice(m.index, m.index + 4000);
    const get = (name: string) => block.match(new RegExp(`${name}:\\s*(#[0-9a-f]{6})`, "i"))![1];
    return { panel2: get("--q-panel-2"), envs: ["local", "dev", "test", "staging", "prod"].map((e) => get(`--q-env-${e}`)) };
  });
  const tint = (fg: string, bg: string, a: number) => rgb(fg).map((x, i) => x * a + rgb(bg)[i] * (1 - a)) as [number, number, number];

  it("reaches 4.5:1 on a 14% tint of the environment over the side panel, in both themes, keeping the hue", () => {
    expect(panels).toHaveLength(2);
    for (const t of panels)
      for (const env of t.envs) {
        const fit = readableOnTint(env, t.panel2, 0.14)!;
        expect(contrastRatio(rgb(fit), tint(env, t.panel2, 0.14)), `${env} on ${t.panel2}`).toBeGreaterThanOrEqual(4.5);
        expect(hueShift(fit, env), env).toBeLessThan(12);
      }
  });

  it("returns null when a color cannot be read", () => {
    expect(readableOnTint("not-a-color", panels[0].panel2, 0.14)).toBeNull();
  });
});

describe("readableOnAll (Explorer environment labels, B6)", () => {
  const tree = [...css.matchAll(/--q-bg:/g)].slice(0, 2).map((m) => {
    const block = css.slice(m.index, m.index + 4000);
    const get = (name: string) => block.match(new RegExp(`${name}:\\s*(#[0-9a-f]{6})`, "i"))![1];
    return { surfaces: [get("--q-panel"), get("--q-hover"), get("--q-row-sel"), get("--q-panel-2")], envs: ["local", "dev", "test", "staging", "prod"].map((e) => get(`--q-env-${e}`)) };
  });

  it("reaches 4.5:1 at rest, on hover and selected for every environment and custom colors, keeping the hue", () => {
    expect(tree).toHaveLength(2);
    for (const t of tree)
      for (const env of [...t.envs, "#ff00ff", "#0ea5e9", "#facc15"]) {
        const fit = readableOnAll(env, t.surfaces)!;
        for (const s of t.surfaces) expect(contrastRatio(rgb(fit), rgb(s)), `${env} on ${s}`).toBeGreaterThanOrEqual(4.5);
        expect(hueShift(fit, env), env).toBeLessThan(12);
      }
  });

  it("a color fitted to the panel alone fails on the selected row (the bug it fixes)", () => {
    const dark = tree[0];
    const prod = readableOn(dark.envs[4], dark.surfaces[0])!;
    expect(contrastRatio(rgb(prod), rgb(dark.surfaces[2]))).toBeLessThan(4.5);
  });

  it("returns null when a color cannot be read", () => {
    expect(readableOnAll("not-a-color", tree[0].surfaces)).toBeNull();
  });
});
