import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";

// §16 start screen: the window opens in the theme it last had. Three places hold that theme's background (the shell's
// window colour, the page before the app's stylesheet, the app's own token) and the first frame must not depend on
// anything inline, or the shell's CSP handling changes for the whole app.
const file = (p: string) => readFileSync(new URL(`../../${p}`, import.meta.url), "utf8");
const index = file("index.html");
const splashCss = file("public/boot-splash.css");
const tokens = file("src/theme/tokens.css");
const themeRs = file("src-tauri/src/theme.rs");
const mainRs = file("src-tauri/src/main.rs");

/** `--q-bg` of a theme block in tokens.css, as [r, g, b]. */
function tokenBg(theme: "dark" | "light"): number[] {
  const block = tokens.split(`:root[data-theme="${theme}"] {`)[1] ?? "";
  const hex = /--q-bg:\s*#([0-9a-f]{6});/i.exec(block)?.[1] ?? "";
  return [0, 2, 4].map((i) => parseInt(hex.slice(i, i + 2), 16));
}

/** A `pub const NAME: (u8, u8, u8) = (0x.., 0x.., 0x..);` of theme.rs, as [r, g, b]. */
function shellBg(name: string): number[] {
  const m = new RegExp(`pub const ${name}: \\(u8, u8, u8\\) = \\(0x([0-9a-f]{2}), 0x([0-9a-f]{2}), 0x([0-9a-f]{2})\\);`).exec(themeRs);
  return m ? m.slice(1).map((h) => parseInt(h, 16)) : [];
}

/** The background a rule of boot-splash.css gives `selector`, as [r, g, b]. */
function pageBg(selector: string): number[] {
  const rule = splashCss.split(`\n${selector} {`)[1]?.split("}")[0] ?? "";
  const hex = /background:\s*#([0-9a-f]{6});/i.exec(rule)?.[1] ?? "";
  return [0, 2, 4].map((i) => parseInt(hex.slice(i, i + 2), 16));
}

const REDUCED = "@media (prefers-reduced-motion: reduce) {";

/** `text` without comments, and without each block that starts at one of `starts` (balanced braces). */
function withoutBlocks(text: string, starts: RegExp): string {
  let out = text.replace(/\/\*[\s\S]*?\*\//g, "");
  for (let m = starts.exec(out); m; m = starts.exec(out)) {
    let depth = 0;
    let end = m.index;
    const open = out.indexOf("{", m.index);
    if (open < 0) break; // malformed: no block follows
    for (let i = open; i < out.length; i++) {
      if (out[i] === "{") depth++;
      else if (out[i] === "}" && --depth === 0) {
        end = i + 1;
        break;
      }
    }
    out = out.slice(0, m.index) + out.slice(end);
    starts.lastIndex = 0;
  }
  return out;
}

/** Splits `text` on `sep` characters that are outside (), [] and quotes. */
function splitTop(text: string, sep: (c: string) => boolean): string[] {
  const parts: string[] = [];
  let depth = 0;
  let quote = "";
  let cur = "";
  for (const c of text) {
    if (quote) {
      if (c === quote) quote = "";
    } else if (c === '"' || c === "'") quote = c;
    else if (c === "(" || c === "[") depth++;
    else if (c === ")" || c === "]") depth--;
    else if (depth === 0 && sep(c)) {
      parts.push(cur);
      cur = "";
      continue;
    }
    cur += c;
  }
  parts.push(cur);
  return parts.map((x) => x.trim()).filter(Boolean);
}

/** The element a selector styles, as the classes of its last compound (or the whole compound when it has none). */
function subjectsOf(selector: string): string[] {
  const last = splitTop(selector, (c) => /[\s>+~]/.test(c)).at(-1) ?? "";
  const classes = [...last.replace(/\([^)]*\)|\[[^\]]*\]/g, "").matchAll(/\.[\w-]+/g)].map((m) => m[0]);
  return classes.length > 0 ? classes : [last];
}

type Rule = { selectors: string[]; body: string };

function rulesOf(css: string): Rule[] {
  return css
    .split("}")
    .map((chunk) => chunk.split("{"))
    .filter((pair) => pair.length === 2)
    .map(([sel, body]) => ({ selectors: splitTop(sel, (c) => c === ","), body }));
}

const MOTION = ["animation", "transition", "transform"] as const;

/** Each (property, element) a rule outside the reduced-motion block animates, transitions or transforms. */
function motionSubjects(css: string): { property: (typeof MOTION)[number]; subject: string }[] {
  const outside = withoutBlocks(css, /@media \(prefers-reduced-motion: reduce\)|@keyframes [\w-]+/g);
  const out: { property: (typeof MOTION)[number]; subject: string }[] = [];
  for (const rule of rulesOf(outside))
    for (const property of MOTION) {
      const value = new RegExp(`(?:^|;)\\s*${property}\\s*:\\s*([^;]+)`).exec(rule.body)?.[1]?.trim();
      if (!value || value === "none") continue;
      for (const subject of new Set(rule.selectors.flatMap(subjectsOf)))
        if (!out.some((o) => o.property === property && o.subject === subject)) out.push({ property, subject });
    }
  return out;
}

/** The motion subjects the reduced-motion block does not set to `none !important`, as "property subject". */
function uncoveredMotion(css: string): string[] {
  const reduce = css.split(REDUCED)[1]?.split("\n}\n")[0] ?? "";
  const stopped = (property: string) =>
    new Set(
      rulesOf(reduce)
        .filter((r) => new RegExp(`(?:^|;)\\s*${property}\\s*:\\s*none !important`).test(r.body))
        .flatMap((r) => r.selectors.flatMap(subjectsOf)),
    );
  return motionSubjects(css)
    .filter((m) => !stopped(m.property).has(m.subject))
    .map((m) => `${m.property} ${m.subject}`);
}

describe("start screen: one background per theme, in every layer", () => {
  it.each([
    ["dark", "DARK_BG", "html"],
    ["light", "LIGHT_BG", 'html[data-theme="light"]'],
  ] as const)("%s: the shell's window colour and the page's first frame are the app's --q-bg", (theme, constant, selector) => {
    const bg = tokenBg(theme);
    expect(bg.every(Number.isFinite) && bg.length === 3).toBe(true);
    expect(shellBg(constant)).toEqual(bg);
    expect(pageBg(selector)).toEqual(bg);
  });
});

describe("index.html", () => {
  const head = index.split("</head>")[0];

  it("names the theme and loads the start screen's styles in the head, before the app's bundle", () => {
    expect(head).toContain('<script src="/boot-theme.js"></script>');
    expect(head).toContain('<link rel="stylesheet" href="/boot-splash.css" />');
    expect(index.indexOf('src="/boot-theme.js"')).toBeLessThan(index.indexOf('src="/src/main.tsx"'));
    // Before the stylesheet too: its light rules match from the first frame.
    expect(index.indexOf('src="/boot-theme.js"')).toBeLessThan(index.indexOf('href="/boot-splash.css"'));
  });

  it("ships the start screen itself, at the first step, with a status line", () => {
    // A press anywhere on it moves the window, which may have no system title bar (two-row top bar S4).
    expect(index).toContain('<div id="splash" data-stage="1" data-tauri-drag-region="deep">');
    expect(index).toContain('id="splash-text"');
    expect(index).toContain('id="splash-elapsed"');
    expect(index.indexOf('id="splash"')).toBeLessThan(index.indexOf("/src/main.tsx"));
  });

  it("draws the cells logo: three rows of the ring (one per step) and the tail, with no inline style", () => {
    const mark = index.split('<svg class="splash-mark"')[1]?.split("</svg>")[0] ?? "";
    const rows = [1, 2, 3].map((t) => mark.split(`splash-tier splash-t${t}"`)[1]?.split("</g>")[0] ?? "");
    // The ring is the 3 × 3 grid without its centre and its bottom-right cell (the tail): 3 + 2 + 2 cells.
    expect(rows.map((r) => (r.match(/class="splash-lit[\s"]/g) ?? []).length)).toEqual([3, 2, 2]);
    expect(rows.map((r) => (r.match(/class="splash-idle"/g) ?? []).length)).toEqual([3, 2, 2]);
    const tail = mark.split('class="splash-tail"')[1]?.split("</g>")[0] ?? "";
    expect(tail).toContain('class="splash-slot"');
    expect(tail).toContain('fill="url(#splash-tailfill)"');
    expect(mark).not.toMatch(/\sstyle=/);
    // Every class the mark uses has a rule in the stylesheet.
    for (const cls of new Set([...mark.matchAll(/class="([^"]+)"/g)].flatMap((m) => m[1].split(" "))))
      expect(splashCss, cls).toMatch(new RegExp(`\\.${cls}(?![\\w-])`));
  });

  it("stops every animation under reduced motion, over the more specific stage rules", () => {
    // Every element a rule outside the media block animates, moves or transitions must be stopped inside it, so a
    // newly animated class fails here instead of moving for a user who asked for less motion.
    const missing = uncoveredMotion(splashCss);
    expect(missing, "motion rules that reduced motion does not stop").toEqual([]);
    // The collector sees the stage rules (the reason for !important) and the fade-out.
    const subjects = motionSubjects(splashCss).map((m) => `${m.property} ${m.subject}`);
    expect(subjects).toEqual(
      expect.arrayContaining(["animation .splash-lit", "transform .splash-tail", "transition #splash[data-leaving]"]),
    );
  });

  it("the reduced-motion check notices a newly animated class", () => {
    const added = `${splashCss}\n.splash-new { animation: splash-fade 1s; }\n#splash .splash-name { transition: color 1s; }\n`;
    expect(uncoveredMotion(added)).toEqual(["animation .splash-new", "transition .splash-name"]);
  });

  // The last step lasts only until the app's first data is in, then the screen fades in 160 ms: anything that starts
  // after the tail's step-out (the old glow and the mark's settle, 0.3 s in) was never seen, so the step has none.
  it("the ready step only lights the tail and steps it out: no glow, no settle, no delayed animation", () => {
    expect(splashCss).not.toMatch(/splash-glow|splash-settle/);
    const outside = splashCss.split("@media (prefers-reduced-motion: reduce) {")[0];
    const stage4 = [...outside.matchAll(/([^{}]*data-stage="4"[^{}]*)\{([^}]*)\}/g)].filter((m) => !/data-stage="[123]"/.test(m[1]));
    expect(stage4.length).toBeGreaterThan(0);
    for (const [, selector, body] of stage4) expect(body, selector.trim()).not.toMatch(/animation\s*:/);
    // Only the tail moves (its step-out), and nothing animates the mark as a whole.
    expect(outside).not.toMatch(/\.splash-mark[^{]*\{[^}]*animation\s*:/);
  });

  // Tauri gives every inline <style> a nonce and adds it to style-src; with a nonce there the webview ignores
  // 'unsafe-inline', which Monaco's injected styles need. script-src allows no inline script at all.
  it("holds no inline <style> and no inline <script>", () => {
    expect(index).not.toMatch(/<style[\s>]/i);
    for (const tag of index.match(/<script\b[^>]*>/gi) ?? []) expect(tag).toMatch(/\ssrc="/);
    expect(index).not.toMatch(/<script\b[^>]*>[^<]*\S[^<]*<\/script>/i);
  });

  it("loads nothing from the network (§13 rule 5)", () => {
    expect(index).not.toMatch(/https?:\/\//);
    expect(splashCss).not.toMatch(/url\(|@import|https?:\/\//);
  });
});

describe("the shell's start colour", () => {
  it("is set on the hidden window before it is shown", () => {
    const setup = mainRs.split(".setup(")[1] ?? "";
    expect(setup.indexOf("theme::apply(&window")).toBeGreaterThan(-1);
    expect(setup.indexOf("theme::apply(&window")).toBeLessThan(setup.indexOf("window_state::restore(&window)"));
  });

  it("keeps the theme through one command that takes only a theme word and two colours", () => {
    expect(mainRs).toContain("theme::app_theme_keep,");
    const command = themeRs.split("pub async fn app_theme_keep")[1]?.split("\n}\n")[0] ?? "";
    // The disk is written by Keeper::keep (one call at a time, the newest winning, temp file + rename); the command
    // reaches it only with the parsed value.
    const keep = themeRs.split("fn keep(&self")[1]?.split("\n    }\n")[0] ?? "";
    // Parsed before anything touches the disk; what is written is made from the parsed values, never the argument.
    expect(command.indexOf("parse(&theme)")).toBeGreaterThan(-1);
    expect(command).not.toContain("std::fs::");
    expect(command.indexOf("parse(&theme)")).toBeLessThan(command.indexOf("KEEPER.keep(ticket, &dir, &serialize(&kept))"));
    expect(keep).toContain("std::fs::write(&tmp, line)");
    expect(keep).toContain("std::fs::rename(&tmp, dir.join(self.file))");
    for (const body of [command, keep]) expect(body).not.toMatch(/write\([^)]*theme\b(?!\.)/);
  });

  it("never knows a theme id: adding an App Theme changes no Rust (docs/app-themes I8)", () => {
    const ids = [...file("src/theme/appThemeData.ts").matchAll(/\bid: "([a-z][a-z0-9-]*)"/g)].map((m) => m[1]).filter((id) => id !== "dark" && id !== "light");
    expect(ids.length).toBeGreaterThan(0);
    for (const id of ids) expect(themeRs).not.toMatch(new RegExp(`\\b${id}\\b`, "i"));
  });
});
