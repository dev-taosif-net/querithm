# Font & Typography Audit — Cross-check — 2026-12-07

**What this checks:** the font & typography audit (`docs/plans/font-typography-audit.md`, removed 2026-12-15, in git history; 2026-12-02, written by
another AI against `9b7aa91`), re-checked against `dev` `f3fc9c2`.
**Plan that follows from it:** the font picker plan (`docs/plans/font-picker.md`, finished and removed 2026-12-15). What was built:
[ARCHITECTURE](../ARCHITECTURE.md) §12 "Fonts" and §16.

**Method**
- Static review of every claim (file:line, `rg` counts) on current `dev`.
- Font tables read with fontTools 4.69.1 (scratch venv) from the bundled WOFF2, from `npm pack` tarballs of 20 font
  packages (scratch only, nothing installed into the repo), and from `C:\Windows\Fonts`.
- **Runtime probe of the installed Windows app** (v0.1.8, `%LOCALAPPDATA%\Querithm\querithm.exe`), started with
  `WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS=--remote-debugging-port=…` and read over CDP: `document.fonts`, loaded font
  resources, computed styles of `body`, Monaco `.view-lines` and `.q-mono`, `devicePixelRatio`, a screenshot. The app
  was closed again afterwards.
- Read-only look at the font/scale members of the `ui.settings` row in both settings stores (installed app and dev bridge).

---

## 1. Why the installed app looks different from the web build

The audit explains the gap as "web = Linux FreeType, installed = Windows DirectWrite". The owner reports the gap on
**every** platform, and on Windows that explanation cannot hold: Chrome and WebView2 are the same engine.

Measured on the owner's Windows machine (installed app):

| Check | Result |
| --- | --- |
| Engine | `Chrome/158 … Edg/158` (WebView2): the same Chromium and DirectWrite text stack as Chrome on the same PC |
| Bundled mono font | `jetbrains-mono-latin-wght-normal-*.woff2` fetched (200), face `loaded`; `document.fonts.check` true |
| Text anti-aliasing | ClearType, as in Chrome: one text crop has 797 colour-fringed (sub-pixel) pixels against 742 dark ink pixels |
| `devicePixelRatio` | 1.25 (OS display scale 125 %); `uiScale` 100 |
| Browser zoom for `127.0.0.1`/`localhost` in Chrome/Edge | none set |
| **Editor font size** | **11 px** (line height 19 px) |

**Root cause found: two separate settings stores.** The dev bridge keeps its data in
`~/.local/share/querithm-dev/store.db` (`scripts/dev-bridge.mjs:33`), and the installed app keeps its own in
`%APPDATA%\querithm\store.db` (`sidecar/Querithm.Host/Program.cs:254`). Their `ui.settings` differ:

| Setting | Installed app | Web (dev bridge) |
| --- | --- | --- |
| `editorFontSize` | **11** | 13 (default) |
| `uiScale` | 100 | 100 |
| `theme` / `lightTheme` | light / floe | light / floe |

So on this machine the "worse" installed editor is mostly a 2 px smaller font chosen earlier in the installed app's
Settings.

**Same text, same size: WebView2 and Chrome are pixel-identical.** A test page drew one SQL line in four fonts at 10, 11,
11.16, 12 and 13 px (fonts loaded with the `FontFace` API). It was rendered in Chrome 158 (temporary profile) and in a
scratch WebView2 158 host (the runtime the installed app uses), both at `devicePixelRatio` 1.25, and the two
1250 × 800 screenshots were compared: **0 of 1,000,000 pixels differ**. On Windows the engine adds no difference; what
users see comes from the font, the size and the settings.

**Sharpness at small sizes (same test, both engines).** "Solid" means ink pixels with luminance < 90 and "grey"
90–215; the share of solid pixels is a rough measure of crispness (one machine, 125 % scale, ClearType):

| Font | 10 px | 11 px | 11.16 px (grid today) | 12 px | 13 px |
| --- | --- | --- | --- | --- | --- |
| JetBrains Mono Variable (bundled today, unhinted) | 38.2 % | 37.2 % | 39.9 % | 47.7 % | 44.8 % |
| JetBrains Mono NL (official, hinted) | 38.6 % | 41.4 % | 42.5 % | 47.3 % | 45.2 % |
| Cascadia Mono (Fontsource, hinted) | 47.2 % | **47.8 %** | 47.0 % | 47.5 % | 46.6 % |
| Consolas (Windows) | 42.9 % | 40.3 % | 44.0 % | 44.1 % | 50.2 % |

At 10–11 px, where users who shrink the font end up, Cascadia Mono stays as crisp as at 13 px. Today's font loses
about a fifth of its solid pixels below 12 px. The hinted JetBrains Mono NL helps a little (37.2 → 41.4 % at 11 px).
Not measured yet: weight 500 at small sizes, and 100 % display scale. That explains the owner's side-by-side. **It does not explain users' complaints:** a fresh install starts
at 13 px, and those users never see the web build. Their complaints match the real readability problems in §2.

**macOS and Linux were not measured** (no machine here). There the installed app really does use a different engine
(WKWebView / WebKitGTK) than Chrome, so differences in `system-ui` resolution, fontconfig hinting and
`-webkit-font-smoothing: antialiased` (honoured by WebKit on macOS) are plausible but unverified. Open item recorded.

**Rule for any future side-by-side:** compare with the same settings (copy `ui.settings` or reset both), the same
window size and the same display scale.

---

## 2. Claim-by-claim verdict

| Claim | Verdict | Evidence and correction |
| --- | --- | --- |
| **F1** variable JetBrains Mono is unhinted | **Confirmed — but the planned fix would not work** | `latin-wght-normal.woff2` (font v2.211, package 5.3.0): no `fpgm`/`cvt `, 7-byte `prep`, 0 of 394 glyphs instructed. **The static `@fontsource/jetbrains-mono` 5.3.1 is unhinted too** (same tables). The official JetBrains release files *are* hinted (ttfautohint: `fpgm` 3,596 B, `cvt ` 168 B, `prep` 214 B, 926 of 1,359 glyphs instructed). Fontsource also ships Fira Code, Roboto Mono, Source Code Pro, Inter, Noto Sans and Source Sans 3 unhinted. Hinting matters for Windows in *both* Chrome and WebView2, so this is a readability problem, not the web-vs-installed gap. |
| **F2** `system-ui` → Segoe UI, no 500 weight | **Confirmed** | Static Segoe UI ships 300, 350, 400, 600, 700, 900 (the audit forgot 900). CSS matching maps 500 → 400, so `font-medium` (22 JSX uses, 12 `font-weight: 500` rules) looks like regular. Windows 11's `Segoe UI Variable` (wght 300–700) is not what `system-ui` picks. `-webkit-font-smoothing` (`tokens.css:252`) only affects macOS. |
| **F3** no italic face | **Confirmed** | Only `index.css` (6 upright faces) is imported (`tokens.css:3`). Italic is used for comments and `#temp` (`syntaxTheme.ts:39`), variables in the colour-blind theme (`:75`), `italicComments: true` by default (`settings.ts:158`) and the grid's NULL (`ResultGrid.tsx:316`), so Chromium draws a synthetic slant. Its look was not measured. |
| **F4** grid fractional sizes + no redraw on font load | **Sizes confirmed, redraw part wrong** | `GRID_SCALE = 0.93` → 11.16 px cells, 10.23 px headers, a key-mark string of `"8.370000000000001px"`. But Glide 6.0.3 awaits `document.fonts.ready` on mount and redraws (`data-grid.js:441-447`), and `monaco.ts:49` starts the font load early. A grid stuck in the fallback font was not reproduced. It becomes real once the user can switch fonts (Glide's vertical-offset cache is never cleared), so the plan handles it. |
| **F5** many sizes below 12 px | **Confirmed** (counts now higher) | `text-[11px]` 193, `[10px]` 62, `[11.5px]` 50, `[10.5px]` 30, `[9.5px]` 3, `[9px]`/`[8px]` 1 each: **340** under 12 px, **89** fractional; plus 14 raw sizes under 12 px in `tokens.css`. That `.5px` "blurs" is asserted, not shown. |
| **F6** Explorer uses small mono | **Partly true** | Schema, object, column and linked-server names use `q-mono text-[11.5px]` (`Explorer.tsx` about 1354–1428), counts `[10px]`. Group, connection, database and folder rows are already sans at 12 px. |
| **F7** ligatures outside Monaco | **Confirmed, mechanism corrected** | `.q-mono` (`tokens.css:779`) sets only the family. JetBrains Mono's GSUB has **no `liga`**: `calt, ccmp, frac, locl` only. All 138 code ligatures (`->`, `!=`, `--`, `||`, `::`, `##`) come from `calt`, which Chromium turns on. A fix that only turns off `liga` would do nothing. |
| **F8** hard-coded font settings | **Confirmed** (one site missed) | `fontFamily` at `tokens.css:50`, `editors.ts:110`, `ResultGrid.tsx:166`, `SchemaCompareTab.tsx:25`, `RenameDialog.tsx:175`, `Dialogs.tsx:557,800`, `GridDialogs.tsx:16`, and **`erdExport.ts:55`** (missed). `fontSize: 12` at 6 sites. Only `uiScale` and `editorFontSize` exist. |

## 3. Missed by the audit

1. **Two settings stores** (§1): the main cause of the owner's side-by-side difference.
2. **The grid is much denser than the editor:** 11.16 px text in 22 px rows, against the editor's 13 px text in 22 px lines.
   This is the most likely "table is hard to read" complaint.
3. **Fallback stacks differ by surface:** the main editor and grid fall back to `Cascadia Code, Menlo, monospace`, while
   the diff and viewer editors fall back to plain `monospace`. Only `--font-mono` lists Consolas.
4. **Fontsource ships an older JetBrains Mono** (v2.211 against the official v2.242+).
5. **Charts** draw at `11px var(--font-sans)` (`charts/theme.ts:33`), so F2 affects them too.
6. **Checked and fine:** the weights used (400/600/700/800) are inside the variable font's 100–800 range (nothing is
   faked), `--q-muted` contrast is 5.2–6.2:1, and `text-rendering` / `font-optical-sizing` are not set and don't matter.

## 4. Changes to the audit's plan

| Audit slice | Change |
| --- | --- |
| Slice 1 "switch to hinted static Fontsource" | **Replace:** vendor the official JetBrains Mono **NL** release (hinted, no ligatures, which also settles F7), SHA-256 pinned. Add a test that fails if a bundled WOFF2 loses `fpgm`/`cvt `/`prep`. |
| Slice 1 "disable ligatures with `liga` 0" | Must turn off **`calt`** (`font-variant-ligatures: none`). With NL fonts, nothing is left to turn off. |
| Slice 1 "bundle Inter / Plex Sans as UI font" | Fontsource Inter is unhinted. Keep `system-ui`, put `"Segoe UI Variable Text"` first on Windows 11 (check its hinting first), and offer IBM Plex Sans (hinted) as an opt-in. |
| Slice 2 "redraw on font load" | Keep, but the reason is font *switching* (Glide's caches), not first load. |
| Slices 2–4 | Merged into the font-picker plan, with integer grid metrics derived from the chosen size. |

All of this was planned in the font picker plan (see the top). Nothing was fixed in this change.
