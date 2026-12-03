# Tabs you can tell apart (owner revision 4 to D1 / D2 / D27, plus D24 auto-title fallback)

Status (2026-12-03): **Slice A (option A, §3) built**. Slice B (§4) is not built; see docs/OPEN-ITEMS.md. After
review the owner removed the Prod band from tabs (owner revision 5: the database is already in Prod's red), so the
band lines below no longer apply; a pinned one-line tab's pin no longer covers the database (spacer height fix). Owner request: "When several tabs sit side by side you can't tell them
apart." Screenshot: Floe light theme, one-line layout, six tabs `Query19 • PeopleDeskMatador` … `Query15 • PeopleDeskMatador`.

## 1. Goal and root cause

Three things add up to one strip where every tab looks the same:

1. **The strip has no visible structure.** Measured WCAG ratios, all 9 App Themes:

   | Cue | Today | Notes |
   |---|---|---|
   | Separator vs panel | 1.28–1.44:1 | 1 px × 18 px `--q-line`, `tokens.css:990–1005` |
   | Active fill (`--q-row-sel`) vs inactive (transparent on `--q-panel`) | 1.18–1.33:1 | D1/D2, `tokens.css:798–804` |
   | Hover vs panel | 1.15–1.24:1 | |
   | Inactive name (`--q-muted-hl`) vs active name (`--q-fg`) | 1.17–2.05:1 | `tokens.css:1032–1041` |
   | Accent bar under the active tab | 5.2–7.2:1 | the **only** cue above 3:1 |

   No background fill can fix this alone: every theme's surfaces (`--q-bg`, `--q-panel`, `--q-row-sel`, `--q-active`)
   are within 1.06–1.81:1 of each other. Edges and text have to carry the difference.
2. **Every tab is named `QueryNN`.** D24 auto-title (`src/app/actions.ts:1105–1111`) runs only on Run, and
   `statementTitle` (`src/editor/completion/statementTitle.ts:131–157`) gives up on the first statement. T-SQL without
   semicolons (`DECLARE @d … EXEC dbo.sprEmployeeLeaveBalance @d`) is one "statement" that starts with DECLARE, so it is
   skipped whole. Explain never names a tab.
3. **The same database on every tab** adds width and no information when all tabs share one connection. This plan
   **keeps it** (decision 3).

## 2. Decisions (one line each)

1. **Visual option A, "lift":** the active tab takes the editor's surface (`--q-bg`) and gets 1 px side edges in `--q-line-strong`. Inactive names drop to `--q-muted`, and separators get stronger. Option B (a strong `--q-active` fill) is rejected again for D1's reason: status text on it falls to 3.7:1. Option C (pills/cards) is rejected because it is noisy at 20 tabs and fits fewer tabs.
2. **No width change on any state** (perf + UI planners agree). There is no bold active name (weight 500 → 600 changes width, so `useFullDatabase` would re-measure on every switch), and edges go on an absolute `::before`. Only paint properties change.
3. **Keep the repeated database.** It is the only environment signal for Dev/Test/Staging on the strip (D18, owner revision 2). Graying it out "when every tab shares it" would cost safety information for little gain. The perf planner showed it is cheap (one group attribute), but the UI planner's safety argument wins.
4. **No new setting.** This fixes a contrast failure, so it should not be opt-in, and four layouts × 9 themes is already the test matrix.
5. **Separators move to each tab's left edge and are hidden with plain `+` selectors** (perf planner). This removes the two `:has(+ …)` rules in `tokens.css:1002–1003`. No `:has(~ …)` and no ancestor `:has()`.
6. **Separator drawn as a 1 px border, not a 1 px background.** Borders snap to device pixels at 90–150 % UI scale; a background blurs and loses contrast.
7. **Auto-title tries later statements**, using the existing token `Splitter` (`scanner.ts:121–123`) and the Oracle splitter. No regex.
8. **Explain also names a tab.** Typing-idle naming is rejected: it would freeze half-typed names and add work on the keystroke path. Tab-leave naming is cut: it reflows the strip under the pointer, so a double-click can land on the wrong tab.
9. **A dark strip background (`--q-strip-bg`) and removing the border under the active tab are cut.** The first stays under 1.3:1 and means re-fitting every strip colour. The second needs a −1 px overhang that Dockview's scroller clips.

## 3. Slice A: the strip (CSS + one constant)

### 3.1 States

| State | Fill | Name colour | Edges / bars |
|---|---|---|---|
| Inactive | transparent on `--q-panel` | `--q-muted` (was `--q-muted-hl`) | left separator, 1 px × 18 px, `--q-tab-sep` |
| Hover | `--q-hover` (unchanged) | `--q-fg` | its own and the next tab's separator hidden |
| Active, focused group | `--q-tab-active` | `--q-fg`, weight 500 (unchanged) | `::before` 1 px left + right in `--q-tab-edge`; 2 px `--q-accent` bottom bar (unchanged) |
| Active, unfocused split group | `--q-tab-active` | `--q-fg` | same side edges; 2 px `--q-line-strong` bar (D2 kept) |
| Pinned / sticky | `--q-panel` at rest, `--q-tab-active` when shown (fix `tokens.css:845–856`) | as above | edge shadow kept |
| Keyboard focus | unchanged 2 px accent ring 4 px inside (`tokens.css:935–947`) | | |
| Dirty dot, Preview, disconnected, TX pill, Prod band | unchanged | | Prod band and database colour re-fitted on the new surface list |

Mock-up (one-line layout):

```
 ──────────┬┏━━━━━━━━━━━━━━━━┓┬────────────────┬────────────────
  Query18 •│┃ Query19 • PDM  ┃│ Query17 • PDM  │ Query16 • PDM
  (muted)  │┃ (fg, bg fill)  ┃│ (muted)        │
 ──────────┴┗▀▀▀▀▀▀▀▀▀▀▀▀▀▀▀▀┛┴────────────────┴────────────────
             ^ 2 px accent bar, 1 px side edges ≥ 3:1
```

### 3.2 Tokens (shared `html {}` block, `tokens.css:~212`; derived, no per-theme values)

```css
--q-tab-active: var(--q-bg);
--q-tab-edge:   color-mix(in srgb, var(--q-line-strong) 85%, var(--q-fg)); /* built: plain line-strong was 2.80–2.90:1 on --q-hover */
--q-tab-sep:    color-mix(in srgb, var(--q-line-strong) 65%, var(--q-line));
```

- `--dv-activegroup-visiblepanel-tab-background-color` and `--dv-inactivegroup-visiblepanel-tab-background-color` →
  `var(--q-tab-active)` (`tokens.css:800–802`).
- `--q-row-bg` on `.dv-tab.dv-active-tab .q-tab` in **any** group → `var(--q-tab-active)` (`tokens.css:962–966`). The ×
  button and the cut fades paint with it.
- Separator hiding: drop the `.dv-active-group` qualifier so a shown tab in an unfocused group also hides its neighbours' separators.
- `tabStyle.ts:7`: `TAB_SURFACES = ["var(--q-panel)", "var(--q-hover)", "var(--q-tab-active)"]`. `readableOnAll` is already cached per theme (`tabStyle.ts:161–186`), so this adds about one fitting search per connection colour per theme. `parseHex` needs a hex, so the test asserts `--q-bg` resolves to a hex in all 9 themes.

### 3.3 Measured targets (asserted per theme in `contrast.test.ts`)

| # | Target | Planner's measured minimum |
|---|---|---|
| T1 | `--q-tab-edge` ≥ 3:1 on `--q-panel`, on `--q-hover` (a hovered neighbour) and on `--q-tab-active` | 3.33 / 3.55 (Vellum) for plain `--q-line-strong`, which failed on `--q-hover` (2.80–2.90); built with 15 % `--q-fg` mixed in |
| T2 | `--q-tab-sep` ≥ 2.25:1 on `--q-panel` (was 1.28) | 2.30 |
| T3 | inactive name ≥ 4.5:1 on `--q-panel` and `--q-hover`; `--q-fg` ≥ 1.75:1 against it | 4.72 / 1.78 |
| T4 | accent bar ≥ 3:1 on `--q-tab-active` | 6.52 |
| T5 | `--q-err`, `--q-warn`, `--q-accent` text ≥ 4.5:1 on `--q-tab-active` (D1's original reason) | to measure |

T2 is not 3:1 on purpose: the separator is not the state cue, and 3:1 marks between 20 tabs look like a picket fence.
The edges, the bar and the name colour show the state.

### 3.4 Forced colours (new block; only `tokens.css:692` exists today)

`@media (forced-colors: active)`: active bar `forced-color-adjust: none; background: Highlight`; unfocused group's bar
`CanvasText`; active `::before` edges `Highlight`; `.q-tab-sep` border `GrayText`; Prod band `forced-color-adjust: none`.

### 3.5 Fallback A′ (if the owner wants D1's "same selected look as the Explorer")

Keep the `--q-row-sel` fill. Ship only the side edges, the stronger separators and the muted names. `TAB_SURFACES` stays unchanged.

## 4. Slice B: auto-title names more tabs (`statementTitle.ts`, all six engines)

- **Split with tokens:** replace the local `statements()` (`statementTitle.ts:22–38`) with a loop over the exported `Splitter` (`scanner.ts:121–123`, as `scriptSpans` uses at `:2211`). It handles T-SQL without semicolons, `GO`, MySQL `DELIMITER` and DuckDB FROM-first. Oracle: move the body of `oracleStatements` (`oracleStatements.ts:77`) into an uncached `oracleStatementsOf(src, tokens)`. Read ≤ 8 KB as today.
- **Move on, don't stop:** `continue` instead of `return` at `statementTitle.ts:145` / `:150`.
- **Preambles:** skip `BEGIN [TRAN|TRANSACTION|TRY|CATCH|WORK|DISTRIBUTED]`, `END`, `PRAGMA`, `ATTACH`, `DETACH`, `INSTALL`, `LOAD`, `VACUUM`. For a PL/SQL block, look one level inside its first `BEGIN`.
- **CTE:** when the main statement reads a CTE's own name, use the first real table in that CTE's body. **`FROM (subquery)`:** look inside.
- **`DUAL`** (Oracle, MySQL) means no target. This fixes today's "SELECT dual".
- **`CALL name`** (PG, MySQL, DuckDB): add `CALL` to `VERBS` (`tabTitle.ts:9`). **T-SQL bare proc call** (`sprX @a = 1` at the start of a batch) is named "EXEC sprX".
- **Explain:** call `autoTitle` in `showPlan` after the empty-SQL check (`actions.ts:~1314`). Numbered layout keeps `QueryN` (§16 2026-11-19).
- **Guard:** add `!t.filePath` to `autoTitle`, so a tab opened from a file, or renamed to exactly `SQLQuery7.sql`, is never renamed.
- **Cut:** PG `DO $$` bodies, `EXPLAIN` prefixes, DuckDB `SUMMARIZE` / `DESCRIBE`, MySQL `REPLACE`, tab-leave naming.

## 5. Engines

- **Slice A** does not depend on the engine.
- **Slice B** needs cases for every engine:

  | Engine | Cases |
  |---|---|
  | SQL Server | semicolon-less `DECLARE … EXEC dbo.spr…`, `SET NOCOUNT ON` then SELECT, `BEGIN TRY`, bare proc call |
  | PostgreSQL | `CALL`, `BEGIN;` then UPDATE, CTE over a real table |
  | MySQL / MariaDB | `DELIMITER $$` + `CREATE PROCEDURE`, `FROM dual`, `CALL` |
  | Oracle | `DECLARE … BEGIN UPDATE emp …; END;` + `/`, `FROM dual`, `EXEC pkg.p` |
  | SQLite | `PRAGMA` / `ATTACH` before a SELECT |
  | DuckDB | `INSTALL` / `LOAD` then a query, FROM-first |

- **SQLite (and DuckDB) tabs all read `main`.** This is left as a separate open item; it is not part of this change.

## 6. Failure paths

- **Slice A:** pure CSS, with no outside dependency.
  - **Theme switch mid-session:** the colour caches clear on `data-theme` / `data-app-theme` (`tabStyle.ts:119–123`). The existing test stays.
  - **A theme whose `--q-bg` is not a hex:** `readableOnAll` returns null, and the raw colour is used. A test asserts all 9 are hex.
- **Slice B:** client-side only.
  - Malformed or unterminated SQL: the splitter must end within the 8 KB window, and an unterminated string or comment yields no title.
  - A fallback never throws into `runQuery` or `showPlan`; on any exception the tab keeps its name. Test with `undefined` output on garbage input.

## 7. Tests

- **`src/theme/__tests__/contrast.test.ts`:** a new `describe("editor tab strip")` with T1–T5 for each of the 9 App Themes, and `--q-bg` is a hex in each.
- **`src/app/__tests__/tabStyle.test.ts`:**
  - In `vars()` (~162), use `--q-tab-active`. Update the surface list in the band and `connectionText` loops (~178–187) and the theme-switch cache test (~190–206).
  - CSS rule asserts:
    - no `font-weight`, `padding`, `border-width` or `margin` in any `.dv-active-tab` / `:hover` rule;
    - `.q-tab::before` is absolute;
    - the separator uses `border-left`;
    - no `:has(~`;
    - the forced-colors block contains `Highlight`.
- **D26 guard** (`src/app/__tests__/QueryTab.test.tsx:652`, the header does not re-render on a switch) stays green.
- **`src/editor/completion/__tests__/statementTitle.test.ts`:**
  - the per-engine cases in §5;
  - a regression case "first statement names nothing → second names the tab" for each engine (fails before the fix);
  - a statement past 8 KB is never read.
- **`tabTitle.test.ts`:** the `CALL` verb.
- **`actions.test.ts` (~1381–1408):** "Explain names the tab"; "Explain doesn't under the numbered layout"; "a file tab is never renamed".
- **E2E, `scripts/bench/smoke-ui.mjs`:** open 3 tabs. Assert that the active tab's computed background equals the editor's background, and that active and inactive name colours differ. Screenshot the strip in light and dark.

## 8. Performance (§14)

- **Rows covered by existing metrics:** 7b (switch p95, 30 tabs, last 43.5 ms / target 50), 39switch (39.2 / 50), 7 (44.8 / 50), and 1 (startup, 1090 / 1500 ms). Source: `bench/results/2026-12-01-04-22-59-windows.json`. No new §14 row.
- **Paint only on a switch:** no layout. Profile one switch in the Performance panel and cite it.
- **Bench before and after:** run `pnpm bench -- --ui` 3× before and 3× after in one session, with the dotnet build server stopped. 7b was 24.8 ms on a quiet run and 43.5 ms on a busy one, so compare medians.
- **Slice B** adds one ≤ 8 KB tokenize per Explain, the same cost as on Run. Nothing runs per keystroke.

## 9. Docs

- **§12 strip prose** (`ARCHITECTURE.md:~1552–1557`): describe the new surfaces.
- **§16 "Active tab surface" row** (`:~2406`): rewrite as owner revision 4 (2026-12-03), with the measured ratios before and after.
- **D24 row** (`:~2412–2414`): change "first statement" to "first statement that names an object", and add that Explain also names a tab.
- **Release note (user words):**
  - "The tab you are on now stands out from the others, and the lines between tabs are easier to see."
  - "Tabs get a name from your SQL more often: when your script starts with DECLARE or SET, calls a procedure, or is only explained."

## 10. Build order

1. Slice A: tokens, `TAB_SURFACES` and tests first, then CSS, forced colours, smoke and bench.
2. Slice B: failing statementTitle tests, then the splitter loop, then the Explain trigger and guard.
3. Docs §12 / §16 / D24, then the release-note lines.
4. Gate: `pnpm typecheck`, `pnpm test`, smoke-ui, `pnpm bench -- --ui`. No sidecar, contract, Rust or dependency change, so integration tests, `cargo audit` and the package audit do not apply.
5. `/review-fix`.
