# Plan — Readable fonts and a font picker for the SQL editor and results grid

**Status:** planned 2026-12-07, nothing built. **Why:** users say the editor and results-table text is hard to read.
**Evidence:** [AuditReport/font-typography-crosscheck-2026-12-07.md](../AuditReport/font-typography-crosscheck-2026-12-07.md)
(this cross-checks and corrects [font-typography-audit.md](font-typography-audit.md)).
**How it was made:** four agents in parallel (an audit verifier, plus font catalog, settings/rendering architecture
and UX planners). This page merges their output and settles the places where they disagreed (§9).

**Engines:** UI only. No engine-specific work. The grid's one engine-specific draw path (SQLite number storage class
right-aligned, `ResultGrid.tsx:607`) gets a regression case at the smallest and largest sizes.
**Contract:** no change. Settings are members of the `ui.settings` JSON row (`Querithm.Contract/Core.cs:144-165`, at
most 256 members), and a save writes only changed keys (`settings.ts:468-483`).

---

**Owner requirement (2026-12-07):** users shrink the font, so making it bigger is not a fix. Text must stay crisp at
10–11 px, and the app must look the same on every platform. Measured on Windows (cross-check report §1): WebView2 and
Chrome render pixel-identically; at 11 px Cascadia Mono keeps 47.8 % solid ink pixels against 37.2 % for today's font.
This makes the choice of default font (§8 decision 4) and a bundled UI font (S4) more important.

## 1. Goals and non-goals

**Goals**
1. Text in the editor and the grid is crisp on Windows at 100 % and 125 % display scale (hinted fonts, whole-pixel sizes).
2. The user can choose the editor font and the grid font, size, line spacing/row height and weight, with a live preview.
3. One source of truth for font stacks: no more hard-coded stacks or `fontSize: 12` in diff and viewer editors.
4. Cold start stays ≤ 1.5 s: only the chosen font's latin face loads at start.

**Not in this plan:** a full list of every installed font (no Rust font enumeration, no Local Font Access API), a
proportional font in the grid, and programming ligatures (open items).

## 2. Font catalog

The bundled presets were all checked with fontTools: `fpgm`, `cvt ` and a real `prep` are present.

| Preset id | Font | License | Hinted | Italic | Latin WOFF2 | Source |
| --- | --- | --- | --- | --- | --- | --- |
| `jetbrains-mono` (default) | JetBrains Mono **NL** | OFL-1.1, no reserved name | yes (ttfautohint) | yes | 400 14.5 KB, 700 15.0 KB, 400i 15.6 KB | official JetBrains GitHub release, SHA-256 pinned, subset by a committed script with hints kept, in `src/assets/fonts/` |
| `cascadia-mono` | Cascadia Mono | OFL-1.1 (reserved name) | yes (+cvar) | yes | variable 200–700: 28.1 KB, italic 32.8 KB | `@fontsource-variable/cascadia-mono` 5.3.1, files unchanged |
| `plex-mono` | IBM Plex Mono | OFL-1.1 (reserved name) | yes | yes | 400 14.3 KB, 700 14.5 KB, italics 16.1 KB | `@fontsource/ibm-plex-mono` 5.3.2, files unchanged |
| `fira-mono` | Fira Mono | OFL-1.1 (reserved name) | yes | **no** | 400 16.2 KB, 700 17.6 KB | `@fontsource/fira-mono` 5.3.1, files unchanged |
| `system` | `ui-monospace` (SF Mono), Cascadia Mono, Consolas, Menlo, DejaVu Sans Mono, Liberation Mono, Noto Sans Mono | OS | OS | OS | 0 | installed fonts; the picker lists only those it finds |
| `custom` | a typed family name | — | — | — | 0 | validated (§4) |

- None of the bundled presets has code ligatures (NL build, Cascadia **Mono**, Plex Mono, Fira **Mono**). That settles
  audit F7 for the editor and grid. `.q-mono`, `.font-mono` and system/custom stacks also get
  `font-variant-ligatures: none` (this turns off `calt`; JetBrains Mono has no `liga`).
- Subsets shipped: latin, latin-ext, cyrillic and greek. Weights: 400, 700, 400 italic and 700 italic (or the variable
  file). About 0.6–0.8 MB in the installer against about 175 KB today; at start one latin face (15–30 KB) loads.
- Rejected: Fontsource JetBrains Mono (static and variable, both unhinted), Iosevka (961 KB "latin" file), Ubuntu Mono
  (UFL, hints off by `gasp`), Hack (npm subsets unhinted), Fira Code / Source Code Pro / Roboto Mono (unhinted).
- A preset without italic (Fira Mono) turns italic off in the Monaco token rules and the grid's NULL style, so no
  synthetic slant is drawn.

**Loading (new `src/theme/fonts/catalog.ts` + `faces/<id>.ts`):**
- Each preset has its own internal family name (`"Q JetBrains Mono"`), so a locally installed copy is never picked up by
  mistake.
- Faces are built with the `FontFace` API from `?url` imports, with `unicodeRange`, weight, style and `display: "swap"`.
  This gives a promise to wait on and needs no CSP change (`font-src 'self'`).
- At start, the chosen preset id is read from localStorage `querithm.fontBoot`, the same way `uiScale` and the theme are
  kept (settings arrive only after the sidecar answers). Only that preset's faces are registered.
- Remove `@import "@fontsource-variable/jetbrains-mono"` (`tokens.css:3`).

## 3. Settings (all in `src/store/settings.ts`, no contract change)

| Key | Values | Default |
| --- | --- | --- |
| `editorFontFamily` | preset id | `jetbrains-mono` |
| `editorFontCustom` | validated name | `""` |
| `editorFontSize` | 9–24 px (existing key, unchanged) | 13 → **14** (owner decision, §8) |
| `editorLineHeight` | percent 120–200 | 170 → **150** (owner decision) |
| `editorFontWeight` | `400` / `500` / `600` (no Light: thin strokes read badly on Windows) | `400` |
| `gridFontFamily` | `editor` (same as the editor) or a mono preset id | `editor` |
| `gridFontCustom` | validated name | `""` |
| `gridFontSize` | 10–20 px | **13** (today 11.16) |
| `gridRowDensity` | `compact` / `comfortable` / `roomy` | `comfortable` |
| `gridFontWeight` | `400` / `500` / `600` | `400` |

- Ranges go into `settingLimits` and choices into `choices`. `clean()` drops an unknown preset id from a newer version
  for this session only, and the value stays on disk.
- **Custom name check (`sanitizeFontFamily`):** NFC, trim, collapse spaces, 1–64 characters, `^[\p{L}\p{N} ._-]+$`,
  generic keywords refused (`monospace`, `inherit`, `serif`, …). It is always written as `"<name>"` followed by the
  fallback stack. Quotes, commas, `;`, braces and backslashes can never reach CSS or a canvas font string.
- `uiFontFamily` / `uiFontSize` are deferred: Interface scale already covers size (open item).

## 4. Rendering: one source of truth

**New `src/theme/fonts.ts` (pure, fully unit-tested)**
- `fontStack(settings, "editor" | "grid")` returns a concrete stack, ending in bundled JetBrains Mono, then
  `monospace`. Monaco and canvas cannot use `var()`.
- `editorLineHeightPx(s)` replaces `* 1.7` at `editors.ts:112` and `notebook/Cell.tsx:33,134`.
- `gridMetrics(s)` returns whole pixels only:
  - cell = size, header = size − 1, key mark = max(8, round(0.75 × size))
  - padding = round(2/3 × size)
  - row = round(1.35 × size) + 4 / 6 / 10 for compact / comfortable / roomy
  - header = row + 4
  - advance = the measured width of `0` (0.6 em until measured)
- Delete `GRID_SCALE` (`gridScale.ts:3`) and its uses (`ResultGrid.tsx` 163-168, 333-335, 350, 379, 578, 586).
  `resultLayout.ts:52-75` reads `gridMetrics()`.

**CSS:** `--font-editor`, `--font-grid` and `--font-editor-weight` in `tokens.css` (they default to `--font-mono`), used by
static notebook cells and `.q-mono` code previews.

**New `src/app/fontEffects.ts` — `applyFonts()`**, run from `SettingsEffects` (a leaf beside `App.tsx:182`). Steps:
1. Register the preset's faces if not done yet, then `document.fonts.load()` for 400, 700 and italic, under
   `withTimeLimit` 3 s. A generation counter makes only the latest request count.
2. Check that a system or custom family is really installed with a canvas width test against `monospace` and `serif`
   (`document.fonts.check()` returns true for unknown families, so it cannot be used), plus `iiiii` against `WWWWW` for
   monospace.
3. Set the CSS variables and save `querithm.fontBoot`.
4. Monaco: `updateOptions(fontOptions())` on every editor from `monaco.editor.getEditors()` / `getDiffEditors()` (the
   shared editor, spares, diff, viewer, rename and schema compare), then `monaco.editor.remeasureFonts()`.
5. Grid: update a tiny external store `gridFont = {key, theme fields, metrics}`.

**Remove hard-coded fonts:** `Dialogs.tsx:556-557,799-800`, `SchemaCompareTab.tsx:25,267-268,342`,
`RenameDialog.tsx:174-175` and `GridDialogs.tsx:15-16` use `...fontOptions()`. `erdExport.ts:55` and `exportNotebook.ts`
write files for other people, so they keep a fixed, portable stack.

**Grid (`ResultGrid.tsx`)**
- `useMemo(() => gridTheme(gf), [themeKey, gf.key])`, with row and header height from the metrics (`:1370-1371`).
- The grid gets a font string only after that font has loaded. Glide caches the vertical text offset by font string
  and never clears it; a new string gives fresh caches and a full redraw.
- Clear the `advance` map (`:179`). Work fit-to-data widths out again from the stored character counts.
- Keep the scroll position: `topRow = round(memory.y / oldRow)`, then `scrollTo(…, {vAlign: "start"})`. Store
  `memory.rowPx` so hidden grids rescale when they mount again.
- Set `data-q-grid-font` on the group div for tests.
- The grid accepts **monospace fonts only**: `fitText` / `fitMiddle` use one fixed character width.

**Hot paths:** only `SettingsEffects` and the mounted grids (at most 8, §14 #37) subscribe. Tabs, editors and the
Explorer do not re-render. No work on keystrokes or scroll frames.

## 5. Settings UI (Appearance page)

**Group "Readability"**
- Text size preset: a segmented control with **Compact / Comfortable / Large / Custom**. Custom is chosen automatically
  when the values match no preset.

  | Preset | Editor | Grid |
  | --- | --- | --- |
  | Compact (close to today) | 13 px, 1.4 → 18 px lines | 12 px, compact → 20 px rows |
  | **Comfortable** | 14 px, 1.5 → 21 px lines | 13 px, comfortable → 24 px rows |
  | Large | 16 px, 1.6 → 26 px lines | 15 px, roomy → 30 px rows |

  Row heights come from `gridMetrics` (§4); 12 px comfortable gives today's 22 px rows.

- A live preview with no Monaco instance (pre-split text, like `SyntaxThemePicker`), in the current theme. It shows an
  italic comment; `0 O o`, `1 l I |` and `` ` ' " ``; `{}[]()`; `-> != <= >=`; strings and numbers. Below it, a 3-row
  DOM mini grid (NULL chip, right-aligned numbers, a cut-off long text, dates) sized by `gridMetrics`. It is
  `aria-hidden`, because the controls carry the meaning.
- "Reset fonts to defaults", with the same ask-once confirm as `RestoreDefaults`.

**Group "Editor font"**
- Font: an APG select-only combobox, each option drawn in its own face with "SELECT 0Oo 1lI". Fonts that are not
  installed show "— not installed" and cannot be picked. The last option, "Other installed font…", shows a text field.
- Font size: a stepper (moves from the Editor page; keep the label "Font size" so search and the smoke test still find it).
- Line spacing: Tight / Normal / Relaxed.
- Weight: Regular / Medium / Semibold.

**Group "Results grid font"**
- "Use the editor font": a checkbox, on by default. While it is on, Font is disabled with the note "Follows the editor font."
- Font (monospace only), size (10–20) and row height (Compact / Comfortable / Roomy).

**Notes and warnings**
- Missing font: "Cascadia Mono isn't installed on this computer. Querithm is using JetBrains Mono." with a **Use
  JetBrains Mono** button.
- Below 11 px: "Text under 11 px is hard to read for many people."
- Preset row: the size after Interface scale, e.g. "Large at 125 % shows 20 px text".

**Commands and keys**
- Palette: "Editor font: larger / smaller / reset", "Results grid font: larger / smaller / reset",
  "Readability: Compact / Comfortable / Large", "Open font settings".
- Ctrl+wheel over the editor changes the editor size by 1, and over the grid the grid size, with `preventDefault`.
  Check first that WebView2's own zoom does not also react (Tauri `zoomHotkeysEnabled`).
- Ctrl+= / Ctrl+- / Ctrl+0 stay the whole-window Interface scale (`commands.ts:200`).
- Changes are announced politely (`announce("Editor font 15 px")`), never once per keystroke.

**Accessibility:** a `<label>` and `aria-describedby` on every control; `aria-valuetext` on steppers; full keyboard
use; comment, muted and NULL ink stay at least 4.5:1 at the chosen weight in every theme (extend `contrast.test.ts`);
`forced-colors` left intact.

## 6. Failure paths (each gets a test)

| Failure | What happens |
| --- | --- |
| Font load times out (3 s) or fails | Keep the stored value and draw with the default stack. A note on the Settings row ("Not found on this computer; using JetBrains Mono"). No toast on every start. |
| System or custom family not installed | Same as above. The family is detected by the canvas test. |
| Custom name invalid | The text field shows the problem as a draft, and nothing is stored. |
| Unknown preset id (saved by a newer version) | Default for this session; the stored value is kept. |
| `querithm.fontBoot` missing or unreadable (locked-down storage) | Start with JetBrains Mono, then apply the setting once it loads. |
| A bundled WOFF2 lost its hinting (dependency upgrade, new subset run) | A Vitest test reads each WOFF2's table directory and fails without `fpgm`, `cvt ` and a `prep` longer than 7 bytes. |

## 7. Slices and how to run them with several agents

Each slice is one vertical change with its own tests, `pnpm test`, `/review-fix` and docs. Slices that touch different
files can run as parallel agents (worktree isolation); the others wait.

| Slice | Content | Main files | Depends on | Parallel with |
| --- | --- | --- | --- | --- |
| **S0 Quick wins** | `GRID_SCALE` → integer `gridMetrics` (today's density, 12 px); one fallback stack everywhere; diff/viewer editors follow `editorFontSize`; `font-variant-ligatures: none` on `.q-mono` / `.font-mono` | `gridScale.ts`, `resultLayout.ts`, `ResultGrid.tsx`, `Dialogs.tsx`, `SchemaCompareTab.tsx`, `RenameDialog.tsx`, `GridDialogs.tsx`, `tokens.css` | — | S1 |
| **S1 Hinted catalog** | Vendor JetBrains Mono NL (pinned, subset script), add Cascadia/Plex/Fira packages, `catalog.ts` + `faces/*`, `FontFace` loader, `fontBoot`, hint-guard test, §2 rows, THIRD-PARTY-NOTICES, license review | `src/theme/fonts/**`, `src/assets/fonts/**`, `monaco.ts` (`remeasureOnFontLoad`), `tokens.css:3`, `package.json`, docs | — | S0 |
| **S2 Settings + rendering** | New keys, `sanitizeFontFamily`, `fonts.ts`, `fontEffects.ts`, Monaco and grid wiring, scroll keeping, bench `fontSwitch30` | `settings.ts`, `fonts.ts`, `fontEffects.ts`, `editors.ts`, `ResultGrid.tsx`, `App.tsx`, `bench.ts` | S0, S1 | — |
| **S3 Settings UI** | Appearance groups, preview, presets, missing-font warnings, palette commands, Ctrl+wheel, smoke-ui steps | `registry.ts`, `SettingRow.tsx`, new picker/preview components, `commands.ts`, `smoke-ui.mjs` | S2 | S4 |
| **S4 UI text (separate decision)** | `"Segoe UI Variable Text"` before `"Segoe UI"` (check its hinting first); Explorer object names in sans 12–13 px; fractional `.5px` sizes → whole px; 10 px labels → 11 px | `tokens.css`, `boot-splash.css`, `Explorer.tsx`, many components | — (needs owner OK, wide visual change) | S3 |

The repo's `/qrm-feature` skill already runs a devil's-advocate pass, specialist planner agents and the build. Start each
slice with `/qrm-feature <slice text from this table>` and finish with `/qrm-qa` on the whole feature. Two agents never
edit `ResultGrid.tsx` at the same time: S0 merges before S2 starts.

## 8. Decisions for the owner

1. **New defaults.** Editor 13 → 14 px with 1.5 line spacing, grid 11.16 → 13 px with 24 px rows ("Comfortable").
   Alternative: keep today's sizes as default and only add the picker. Users who changed a value keep it; users on a
   default get the new one. The release note must say so.
2. **S4 (UI text) now or later.** It touches about 400 places and changes the look of the whole app.
3. **IBM Plex Sans as the UI font** (hinted, 22–24 KB per weight). `system-ui` is Segoe UI, SF or Cantarell depending
   on the OS, so it cannot meet "the same on every platform". Each OS still rasterizes differently (macOS ignores
   hints), so the look gets close, not pixel-identical.
4. **Default mono font:** Cascadia Mono (crispest at 10–11 px in the measurement) or hinted JetBrains Mono NL (today's
   look, small gain). Measure weight 500 and 100 % display scale before deciding.

## 9. Where the agents disagreed, and the choice made

| Topic | Options | Choice |
| --- | --- | --- |
| Proportional font in the grid | allowed with a measured path / mono only | **Mono only** for now: `fitText` uses one fixed width (open item) |
| Light 300 weight | offered / not offered | **Not offered**: thin strokes on Windows are the complaint |
| Ligatures toggle | add a setting / ship ligature-free fonts | **Ligature-free fonts**, no toggle (open item if users ask) |
| Custom name characters | ASCII only / Unicode letters | **Unicode letters and digits** (CJK and other font names), always quoted |
| Preset fonts | OS names only (Consolas, Menlo) / bundled hinted set | **Bundled hinted set plus an installed-only System list** |

## 10. Verification gate

- `pnpm test`: registry rows and search ("hard to read", "font"); clamp and sanitize (`"a;b"`, `x"y`, `inherit`, 65
  characters, Unicode); `fontStack` per preset; `gridMetrics` whole pixels at every size and density; editors update
  (shared, spare, diff, viewer) followed by `remeasureFonts`; grid theme, row height, scroll row kept, widths recomputed,
  redraw after a switch; failure paths in §6; the WOFF2 hint guard; contrast per theme.
- `node scripts/bench/smoke-ui.mjs out/`: Appearance → Large → `.view-lines` computes to 16 px and grid rows to 30 px;
  set Cascadia Mono at 15 px and the grid at 14 px comfortable, run a query, check `data-q-grid-font`; type
  `NoSuchFont123` → warning; reset. Screenshots in both themes at 960×560.
- `pnpm bench`: cold start (#1) unchanged within 20 %; #12 (grid scroll) and #7b within 20 %; **new §14 row #42**
  "font switch with 30 tabs, the 12k-line procedure in front and a 1M-row grid": `set({font})` → the frame showing the
  new `--font-editor` and `data-q-grid-font`; target p95 ≤ 100 ms after the font has loaded (load time reported apart),
  no long task > 50 ms with word wrap off.
- `pnpm audit` / license review for the three new font packages; installer size still within the release gate.
- Manual: side-by-side screenshots of the installed build vs Chrome **with the same `ui.settings`** on Windows at 100 %
  and 125 %. macOS and Linux installed builds when a machine is available (open item).
- Docs in the same change: §2 table, §12 Settings, §14 #42, §16 (grid scale removed, the grid gets a font only once it
  has loaded, no contract change), THIRD-PARTY-NOTICES, release notes in easy English, e.g.:
  - "New: choose the font, size, line spacing and weight for the SQL editor in Settings → Appearance."
  - "New: the results grid has its own font size and row height, or can use the editor's font."
  - "Text in the editor and results grid is sharper on Windows: the built-in fonts now carry screen hints."
  - "Default change: the editor starts at 14 px and the results grid at 13 px. Choose Compact for the old, denser look."
  - "If a font you picked isn't installed, Settings tells you and Querithm uses its built-in font."
