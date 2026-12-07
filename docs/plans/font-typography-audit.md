# Font Rendering & Typography Audit — 2026-12-02

> **Cross-checked 2026-12-07:** [AuditReport/font-typography-crosscheck-2026-12-07.md](../AuditReport/font-typography-crosscheck-2026-12-07.md).
> Corrections: the Slice 1 fix (static Fontsource JetBrains Mono) is unhinted too; ligatures come from `calt`, not
> `liga`; Glide already redraws after the first font load; the owner's web-vs-installed gap on Windows came mostly
> from two separate settings stores. The plan to build is [font-picker.md](font-picker.md); this page is kept as the
> original finding.

**Scope:** Querithm `v0.1.8` (`dev` HEAD `9b7aa91`) — bundled web fonts (`package.json`, `dist/assets/`), CSS typography tokens (`src/theme/tokens.css`, `public/boot-splash.css`), Monaco SQL & diff editors (`src/editor/`, `src/compare/`, `src/refactor/`, `src/app/Dialogs.tsx`, `src/results/GridDialogs.tsx`), Glide Data Grid canvas (`src/results/ResultGrid.tsx`, `src/results/gridScale.ts`), Object Explorer (`src/explorer/Explorer.tsx`), Settings (`src/store/settings.ts`, `src/settings/registry.ts`), and Tauri v2 WebView2 CSP/packaging (`src-tauri/tauri.conf.json`).

**Problem Statement:**
1. Users report that the application typography is not user-friendly (hard to read, cramped, visually tiring).
2. Text in the installed Windows app (Tauri WebView2 / DirectWrite) looks noticeably worse/different than when running the web dev build (`pnpm dev:web` on Linux).

**Method:**
- Static audit across `src/`, `public/`, `src-tauri/`, and built `dist/assets/index-*.css`.
- Binary WOFF2 table inspection of `node_modules/@fontsource-variable/jetbrains-mono/files/jetbrains-mono-latin-wght-normal.woff2`.
- Headless Chromium verification of `dist/` font loading and `document.fonts` state.

---

## 1. Executive Summary

The web-vs-Windows rendering gap and readability complaints are caused by eight compounding issues — four that specifically break or degrade on **Windows DirectWrite / WebView2**, and four that hurt **overall UX readability**:

| ID | Severity | Area | Root Cause |
| --- | --- | --- | --- |
| F1 | **Critical** | Code & Grid font (Windows) | `@fontsource-variable/jetbrains-mono` WOFF2 is **completely unhinted** (no `fpgm`/`cvt `, 7-byte dummy `prep`). Linux FreeType auto-hints it; Windows DirectWrite does not → blurry, thin, uneven strokes at 10–13 px. |
| F2 | **High** | UI font (Windows vs Web) | `--font-sans` is unbundled `system-ui`. Linux renders Ubuntu/Noto/Cantarell; Windows switches to Segoe UI, which is thinner at 10–12 px and lacks a `500` (`font-medium`) weight on Windows 10. |
| F3 | **High** | Italic text (Monaco & Grid) | Only upright `JetBrains Mono Variable` is imported (`tokens.css:3`); `wght-italic.css` is never loaded. Comments (`italicComments: true`) and narrow `NULL`s render with jagged Windows faux-oblique. |
| F4 | **High** | Results Grid (`<canvas>`) | `GRID_SCALE = 0.93` draws fractional sub-12 px sizes (`11.16px`, `10.23px`, `8.37px` at weight 800) on a grayscale-AA 2D canvas, and `document.fonts` `loadingdone` clears width caches without triggering a canvas redraw. |
| F5 | **High** | UI sizing & fractional px | Base `body` is `12px`; **335+ UI locations** use `< 12px` (`191× 11px`, `61× 10px`, `50× 11.5px`, `29× 10.5px`, `5× ≤9.5px`), including **85+ fractional `.5px`** sizes that blur on Windows 100%/125% DPI. |
| F6 | **Medium** | Object Explorer readability | **119 locations** use monospace (`105× q-mono` + `14× font-mono`). Every Object Explorer schema, table, view, procedure, and column name renders in `q-mono text-[11.5px]` instead of a clean proportional UI font. |
| F7 | **Medium** | Uncontrolled ligatures | Monaco disables ligatures (`fontLigatures: false`), but `.q-mono`, `.font-mono`, and `ResultGrid` do not set `font-variant-ligatures: none`. JetBrains Mono's 19.8 KB `GSUB` table turns `__`, `->`, `!=`, `<=`, `--` into ligatures in Explorer & Grid. |
| F8 | **Medium** | Fragmented config & no user control | `fontFamily` is hardcoded in 7 files; diff/viewer editors hardcode `fontSize: 12` ignoring `editorFontSize`; Settings exposes no editor/grid font family selector or grid font size control. |

---

## 2. Detailed Findings & Evidence

### F1. Unhinted Variable Monospace Font Degrades on Windows DirectWrite
- **Location:** `package.json:27`, `src/theme/tokens.css:3`, `dist/assets/jetbrains-mono-latin-wght-normal-*.woff2`
- **Measured WOFF2 tables:** `GDEF, GPOS, GSUB, HVAR, OS/2, STAT, avar, cmap, fvar, gasp, glyf, loca, gvar, head, hhea, hmtx, maxp, name, post, prep (7 bytes)`.
- **Missing:** `fpgm` and `cvt ` TrueType hinting tables (stripped by Google Fonts / Fontsource variable pipeline).
- **Why Web (Linux) ≠ Windows:** Linux FreeType applies its auto-hinter to unhinted TrueType outlines, snapping stems cleanly to pixels. Windows DirectWrite (WebView2) has no auto-hinter for unhinted variable TTF/WOFF2 fonts; at 10–13 px on 100%–125% DPI displays, glyphs render noticeably fuzzy, thin, and uneven.

### F2. Unbundled `system-ui` UI Font & Missing `500` Weight on Windows
- **Location:** `src/theme/tokens.css:51, 242-244`, `public/boot-splash.css:33`
- **Code:** `--font-sans: system-ui, -apple-system, "Segoe UI", Roboto, Ubuntu, Cantarell, "Noto Sans", sans-serif;`
- **Impact:**
  - Web dev on Linux renders the Linux system font (Ubuntu / Cantarell / Noto Sans) via FreeType.
  - Installed Windows app switches to **Segoe UI** via DirectWrite, which has a smaller x-height and thinner stems at 10–12 px.
  - `tokens.css` (lines 345, 389, 395, 419, 441, 447, 467, 473, 542, 1025, 1135, 1383) and 21 JSX sites rely on `font-weight: 500` / `font-medium`. Classic Windows `Segoe UI` ships only `300, 350, 400, 600, 700` (no `500`), causing buttons, tabs, and labels to collapse to thin `400` or render inconsistently across Windows 10 vs 11.
  - `-webkit-font-smoothing: antialiased` (`tokens.css:244`) is ignored by Windows DirectWrite, adding another visual mismatch against macOS/WebKit.

### F3. Missing Italic Font Face Causes Faux-Oblique Slanting
- **Location:** `src/theme/tokens.css:3`, `src/editor/syntaxTheme.ts:39, 75`, `src/store/settings.ts:156`, `src/results/ResultGrid.tsx:314`
- **Measured (`document.fonts` on built `dist/`):** 6 `JetBrains Mono Variable` `@font-face` entries — all `style: "normal"`, zero `italic` faces. `node_modules/@fontsource-variable/jetbrains-mono/wght-italic.css` exists but is never imported.
- **Impact:** With `italicComments: true` by default (plus italic `#temp` identifiers and narrow `NULL` cells), DirectWrite synthesizes sheared faux-italic glyphs that look rough and blurry at 11–13 px.

### F4. Results Grid Canvas Fractional Sizing & Font-Load Redraw Race
- **Location:** `src/results/gridScale.ts:3`, `src/results/ResultGrid.tsx:161-165, 177-178, 576, 584`
- **Impact:**
  - `GRID_SCALE = 0.93` produces non-integer canvas font sizes: `11.16px` cells, `10.23px` headers/row markers, and `8.37px` weight-800 PK/FK marks.
  - 2D `<canvas>` in Chromium/WebView2 uses grayscale antialiasing (no ClearType subpixel rendering); unhinted variable glyphs at fractional sub-12 px sizes look smudged on Windows 100%/125% monitors.
  - `document.fonts.addEventListener("loadingdone", () => advance.clear())` clears measurement caches but never triggers a Glide Data Grid repaint, so a grid painted before the webfont finishes loading can stay in the fallback font (`Cascadia Code` / `Consolas` / `monospace`) until scroll or resize.

### F5. Cramped & Fractional UI Font Sizes Across the Shell
- **Location:** `src/theme/tokens.css:243` (`body { font-size: 12px }`) and across `src/`
- **Measured distribution (`src/`, excluding tests):**
  - `text-[11px]`: 191 | `text-[10px]`: 61 | `text-[12px]`: 57 (+ 36 `text-xs`) | `text-[11.5px]`: 50 | `text-[10.5px]`: 29 | `text-[13px]`: 14 | `text-[12.5px]`: 6 | `text-[9.5px]`: 3 | `text-[14px]`: 2 | `text-[9px]`: 1 | `text-[8px]`: 1 | `text-[18px]`: 1.
- **Impact:** Over 335 UI elements sit below 12 px and 85+ use fractional `.5px` sizes. Combined with thin Windows Segoe UI and unhinted monospace, the interface reads as cramped and fatiguing.

### F6. Overuse of Small Monospace in Object Explorer & UI Lists
- **Location:** `src/explorer/Explorer.tsx:1234-1397` (and 105 `q-mono` + 14 `font-mono` usages across `src/`)
- **Impact:** Every Object Explorer server, catalog, schema, table, view, procedure, and column name renders in `q-mono text-[11.5px]` (with counts/types in `q-mono text-[10px]` / `text-[10.5px]`). Users migrating from SSMS, DataGrip, DBeaver, or Azure Data Studio expect a crisp proportional sans-serif UI font for tree navigation.

### F7. Programming Ligatures Active Outside Monaco
- **Location:** `src/theme/tokens.css:771-773` (`.q-mono`), `src/results/ResultGrid.tsx:164`
- **Impact:** Monaco explicitly sets `fontLigatures: false` (`src/editor/editors.ts:113`), but CSS `.q-mono` / `font-mono` and the Results Grid canvas do not disable `calt`/`liga`. Sequences like `__`, `->`, `!=`, `<=`, `>=`, `--` merge into ligature glyphs in Object Explorer names, grid data, and messages.

### F8. Hardcoded Font Stacks & Missing User Customization
- **Locations with hardcoded `fontFamily`:** `src/theme/tokens.css:50`, `src/editor/editors.ts:110`, `src/results/ResultGrid.tsx:164`, `src/compare/SchemaCompareTab.tsx:23`, `src/refactor/RenameDialog.tsx:175`, `src/app/Dialogs.tsx:554, 771`, `src/results/GridDialogs.tsx:16`.
- **Locations ignoring `editorFontSize` (hardcoded `fontSize: 12`):** `src/compare/SchemaCompareTab.tsx:264, 324`, `src/refactor/RenameDialog.tsx:174`, `src/app/Dialogs.tsx:553, 770`, `src/results/GridDialogs.tsx:15`.
- **Settings gap (`src/settings/registry.ts:109, 122`):** Only `uiScale` (Tauri webview zoom, no-op in web) and `editorFontSize` (default `13px`, main editor only) exist. No setting for Editor font family, Grid font size, or UI font choice.

---

## 3. Implementation Plan

### Slice 1 — Hinted Static Fonts + Real Italic (Fixes Windows vs Web gap)
- [ ] Replace `@fontsource-variable/jetbrains-mono` (unhinted variable) with **hinted static WOFF2** weights (`400`, `600`, `700` + `400 italic`, `700 italic`) — verify `fpgm`/`cvt `/`prep` tables are present in the bundled WOFF2 files (use JetBrains Mono official hinted release or verify static package hinting before choosing).
- [ ] Bundle a **hinted UI sans-serif font** with a real `500` weight (e.g., **Inter** or **IBM Plex Sans**, static weights `400`, `500`, `600`, `700`) in `src/theme/tokens.css` and `public/boot-splash.css` so Web, Windows, Linux, and macOS render identically and `font-medium` works on Windows 10/11.
- [ ] Update `THIRD-PARTY-NOTICES.md` and `docs/ARCHITECTURE.md` §2 dependency table for any added/replaced font packages (offline-only, no CDNs).
- [ ] Update `remeasureOnFontLoad` in `src/editor/monaco.ts` to preload both upright and italic mono faces before calling `monaco.editor.remeasureFonts()`.
- [ ] Disable ligatures on non-editor mono surfaces: add `font-variant-ligatures: none; font-feature-settings: "liga" 0, "calt" 0;` to `.q-mono`, `.font-mono`, and `code`.

### Slice 2 — Results Grid Canvas Crispness & Redraw Fix
- [ ] Remove fractional font sizes from `ResultGrid` (`src/results/gridScale.ts`, `src/results/ResultGrid.tsx`): use integer pixel sizes (e.g., `12px` cells, `11px` or `12px` headers, `9px` PK/FK marks) and snap row/header heights cleanly.
- [ ] Trigger a Glide Data Grid redraw (`ref.current?.updateCells` / theme refresh key) when `document.fonts` finishes loading so the grid never stays stuck in a fallback font on first paint.
- [ ] Update `src/results/__tests__/ResultGrid.test.tsx` for the updated scale/font metrics and add a regression test for redraw-on-font-load.

### Slice 3 — User-Friendly Typography Scale & Object Explorer
- [ ] Lift base UI readability: raise `body` font-size from `12px` to `13px` (or align key surfaces to crisp integer `12px`/`13px`), eliminate fractional `.5px` sizes (`10.5px`, `11.5px`, `12.5px`) across `src/`, and raise cramped `10px`/`11px` body labels to readable sizes without breaking compact layouts or tab widths.
- [ ] Switch Object Explorer tree item labels (`src/explorer/Explorer.tsx`) from `q-mono text-[11.5px]` to `--font-sans` (`12px`/`13px`), keeping `tabular-nums` for row/object counts and mono only for inline SQL snippets/types where appropriate.

### Slice 4 — Centralized Font Tokens & User Settings
- [ ] Centralize monospace font-family resolution into a single helper/constant (removing the 7 hardcoded `fontFamily` strings) and wire diff editors and cell viewer dialogs (`SchemaCompareTab`, `RenameDialog`, `Dialogs`, `GridDialogs`) to follow `editorFontSize`.
- [ ] Add user-facing Appearance/Editor settings in `src/store/settings.ts` and `src/settings/registry.ts`:
  - `editorFontFamily`: curated offline presets (`"jetbrains-mono"`, `"system-mono"`, plus optional Windows-friendly `"cascadia-mono"` / `"consolas"` fallback presets) with safe sanitization.
  - `gridFontSize` (or option to scale Results Grid independently from `uiScale`).
- [ ] Update tests (`src/settings/__tests__/registry.test.ts`, `src/editor/__tests__/monaco.test.ts`, `src/editor/__tests__/editors.test.ts`) and `docs/ARCHITECTURE.md`.

---

## 4. Verification Gate (Before Closing)

- [ ] Inspect every bundled `.woff2` file to confirm TrueType hinting tables (`fpgm`/`cvt `/`prep`) are present and italic faces load in `document.fonts`.
- [ ] Side-by-side visual screenshot comparison on **Windows 10/11 installed build (100% and 125% DPI)** vs **Linux/Web build** across:
  - SQL Editor (keywords bold, comments italic, strings, numbers)
  - Results Grid (headers, PK/FK badges, `NULL` chips, numbers, long text)
  - Object Explorer (groups, connections, databases, tables, columns, counts)
  - Settings, Connect Dialog, Schema Compare Diff
- [ ] Confirm installer size stays within the release gate (`≤ 120 MB` MSI/NSIS/deb/rpm/dmg, `≤ 150 MB` AppImage) and CSP (`font-src 'self' data:`) blocks zero font requests.
- [ ] Run `pnpm test`, `pnpm typecheck`, and `pnpm build:web`.
