# Open items

The one list of work left for later (CLAUDE.md §8). One entry per item: when it was found, the area, what is open and
why, where, and the next step with how to verify it. Remove an entry in the change that finishes it.

## Completion and metadata

- **2026-12-03 · SQL Server · parameter defaults cost on a full refresh (unprofiled).**
  `sidecar/Querithm.Intelligence.TSql/ModuleParameterDefaults.cs` `Read` lexes up to 64 KB of each module's definition
  with a new ScriptDom parser. Next: time a refresh of about 500 procedures of 64 KB, then try a growing prefix that stops at
  the header's AS / RETURNS; add a §14 row. Detail: [external-review-2026-12-03.md](AuditReport/external-review-2026-12-03.md) item 1.
- **2026-12-03 · DuckDB · partial re-read vs Unicode spaces after `/* don't */`.**
  `PgDocument.Incremental` can tokenize a U+00A0 differently from a whole read when a block comment holds a quote. A
  `CarriesState` fix was reverted (whole re-read on every keystroke). Next: a narrower trigger plus the test in
  [external-review-2026-12-03.md](AuditReport/external-review-2026-12-03.md) item 2.
- **2026-12-03 · DuckDB · niladic built-ins missing from `Data/duckdb.json`** (`current_timestamp`, `current_time`,
  `localtime`, `localtimestamp`). No user effect until something reads `SystemCatalog.Niladic`. Item 3 of the same report.
- **2026-12-03 · Catalogs · polish.** DuckDB `arg_max` family floods signature help (about 92 overloads); `pg.json`
  lacks `array_cat` / `starts_with` (description filter in `SystemCatalogGenerator.Pg`); unquoted names in the generator's
  SQL (dev only); per-object key strings on catalog load. Item 4 of the same report.
- **2026-12-03 · All engines · "Pick columns…" from the command palette replaces the word at the caret**
  (`src/editor/editorActions.ts` `pickColumnsIn`: `SELECT * FROM orders|` → `SELECT * FROM a, b`). Next: replace the word
  only on the completion path; test in `src/editor/__tests__/editorActions.test.ts`.
- **2026-12-03 · PostgreSQL · type scripting of domains.** `PostgresPlans.cs` `ScriptTypeAsync`: a `NOT VALID` CHECK is
  copied into CREATE DOMAIN (probably refused; check on the fixture); a named NOT NULL constraint (PostgreSQL 17+) loses
  its name. Next: an integration case in `PgMetadataDepthIntegrationTests`.
- **2026-12-03 · All engines · a session view's notes are cleared by its own `meta.updated`** (`src/store/snapshots.ts`,
  `notes: e.notes ?? null` in both update paths; the session-local event carries no notes). Next: keep them as `pathOf`
  keeps the search path; test in `src/store/__tests__/snapshots.test.ts`.
- **2026-12-02 · Several engines · low items carried to Phase 2** (T-SQL alias / temp-table labels, label de-duplication
  across kinds, usage-score decay, text-keyed caches, DuckDB `* EXCLUDE / REPLACE` and `COLUMNS()`, SQLite `json_each`,
  PG non-ASCII folding, MySQL `lower_case_table_names` / ANSI_QUOTES, SQL Server index columns split on `,`, …).
  List and detail: [completion-audit-2026-11-25.md](AuditReport/completion-audit-2026-11-25.md) status table.

## Busy feedback

- **2026-12-03 · All engines · no Cancel for a slow Script as / Modify / Count rows.** They now show that they work
  (`src/app/busy.ts`), but `meta.script`, `meta.definition` and `meta.rowCounts` take no cancellation, and
  `src/ipc/client.ts` has no timeout, so a hung server leaves the status item counting. The same holds for a tab's
  first `session.open` (driver or SSH connect timeout): Run stays "Connecting…" and F5 says the run is still starting.
  Closing the tab frees the tab, but its status item keeps counting until the call ends. A `tx.commit` that never
  answers keeps Commit / Rollback unavailable, and closing that tab waits 10 s, then keeps it open with the reason.
  Next: a cancellable token on those RPCs (contract + every provider), a Cancel on the status item, and dropping a
  closed tab's items; test with a fake that never answers.
- **2026-12-03 · All engines · two quick database switches can end on the first one** (pre-existing). Each sends its
  own `session.changeDatabase`, and the tab takes whichever answer comes last (`src/app/actions.ts` `changeDatabase`);
  switching back to the original database before the first answer is ignored (the early return reads the old value).
  Next: serialize switches per tab or drop a stale answer by sequence number; test with answers released out of order.
  Plan: [2026-12-03-busy-feedback.md](plans/2026-12-03-busy-feedback.md) decision 4.
- **2026-12-03 · All engines · busy feedback not checked in a browser.** §14 #41 (indicator ≤ 200 ms after the click)
  is covered by Vitest and CSS only; `node scripts/bench/smoke-ui.mjs` and `pnpm bench` were not run (the SQL Server
  fixture cannot start while `peopledesk-tests-mssql` holds port 14333) and the smoke has no Script as step. Next: add
  "Script as ▸ CREATE shows Scripting… then one tab" to `smoke-ui.mjs`, run it and `pnpm bench` with the fixture up.
- **2026-12-03 · UI · busy feedback leftovers.** (1) A run dropped because its tab moved to another server or database
  while connecting ends with no message (`SessionAbandoned` is quiet by design). (2) Busy lookups scan the few running
  entries (`useBusy` selectors in every visible Explorer row and tab header); not measured, and only start/end trigger
  them. (3) The "the tab stays open" toast reads oddly when deleting a profile. (4) The test "closing a tab whose BEGIN
  is still connecting" runs on real timers, so a regression shows as a timeout. Next: an info toast for (1); profile
  (2) with 25,000 Explorer rows before indexing it (§14 #33 fixture).
- **2026-12-03 · Pre-existing, found in the busy-feedback reviews.** (1) Two notebook cells that both hit `notFound`
  can leak a reopened session (`actions.ts` `executeOnTab` clears `sessionId` unconditionally). Fix: clear only the
  session that failed. (2) `startDebug.ts`: a declined reconnect still toasts "Debugger: Not connected." and keeps the
  placeholder tab. (3) **Production safety:** data compare's "Open sync script" uses the sides as they are now, not
  as compared: change the target (or Swap) after a compare and the old compare's INSERT/UPDATE/DELETE opens in a tab
  on the new target (`src/compare/DataCompareTab.tsx` `writeSync` reads `target`). Fix: keep the compared target with
  `start` and use it, or disable the button while the sides differ. (4) Import wizard: two mapping changes in a row
  run two checks; the first to end clears busy, so Import can start while the second check is pending, and its late
  answer puts the wizard back on the target step mid-import (`ImportWizardDialog.tsx` `check`). Fix: a request counter
  so only the newest check applies, or disable the mapping selects while any check runs. Each needs a regression test
  in its area's suite.
- **2026-12-03 · Sidecar · gate run with a separate build folder.** `dotnet test sidecar` could not build in place (the
  owner's dev bridge holds `Querithm.Host/bin`), so it ran with `--artifacts-path sidecar/qtest`. 13 failed under load
  and 10 of them passed alone. The 3 `SidecarProcessTests` cannot run in that layout (they look for the host at its
  usual path). No sidecar code changed. Next: run `pnpm test` with the dev bridge stopped.
- **2026-12-03 · UI · two waits still show only a disabled button.** The grid's "Review SQL" (`ResultsPanel.tsx`
  `setReviewing`: the wait includes the review dialog, so a status label would be wrong) and the group manager's
  buttons (local store, fast). Next: a label for the review's first read only; test in `ResultsPanel.test.tsx`.

## Object Explorer

- **2026-12-03 · All engines · Alt+←, Ctrl+Shift+← and Ctrl+Alt+← in the tree fold one row** (pre-existing, found in
  the Collapse all review). `src/explorer/Explorer.tsx` `onTreeKey`: the plain ← branch does not check modifiers, so Alt+←
  folds a row *and* the global Go back runs. Next: let only a bare ← fold a row; a case in
  `src/explorer/__tests__/Explorer.test.tsx` ("Explorer keyboard").

## Editor tab strip

- **2026-12-03 · All engines · auto-title still leaves `QueryNN` (tab distinction, Slice B not built).** The owner
  chose option A (Slice A, the strip's look) only. `statementTitle` still gives up on semicolon-less T-SQL
  (`DECLARE … EXEC dbo.spr…`), on `SELECT 1; UPDATE …`, and Explain names no tab. Plan §4:
  [2026-12-03-tab-distinction.md](plans/2026-12-03-tab-distinction.md). Next: per-engine failing cases in
  `statementTitle.test.ts`, then the Splitter loop.
- **2026-12-03 · All engines · tab strip option A, review nits left after the 3-round cap.**
  - (a) The error fallback `button.q-tab` (`src/app/ErrorBoundary.tsx:92`) is only as wide as its text, so the shown tab's `::before` edges and `::after` bar stop short of the tab. Fix: `width: 100%`.
  - (b) The forced-colors block (`src/theme/tokens.css`) gives an unfocused split group's shown tab `Highlight` edges too; only its bar is `CanvasText`.
  - (d) The `tabStyle.test.ts` "state rules" guard misses the `border` / `border-left` shorthands.
  - (e) The smoke step after `03c-erd` passes even without `content` on `::before`, does not check that the other tab is `--q-muted`, and takes no light-theme screenshot.
  - (f) There is no separator after the last tab (separators are on left edges now).
  - (g) Pre-existing: pinned-tab sticky offsets (`src/app/hiddenTabs.ts` ~76–83, 118–120) are measured again only on
    resize or child/text changes, not when `useFullDatabase` changes a tab's inline min-width. A later width change
    leaves the next pin's `left` stale, so while the strip scrolls it can cover the previous pin. Pinned one-line tabs
    are wider now (the pin fix), so this path runs more often.
  - (h) The pin / modified-dot overlap fix (`.q-tab-top::after` `height: 1px`) is guarded only by a CSS-text test and a
    jsdom measurement test. Add a smoke-ui step: one-line layout, a pinned and a modified tab with a long database;
    assert the `.q-tab-slot` rect does not overlap `[data-q-tab-db-full]`.
  - (i) Prod is now told apart on the strip by the database colour alone. No test checks that Prod's and Dev's fitted
    colours differ on the tab surfaces.

  - (j) Pre-existing: a rename that ends by blur because the user clicked another tab calls `tabEl.current?.focus()`
    (`src/app/QueryTab.tsx` `finishRename`), which may pull keyboard focus back to the renamed tab. A rename that ends
    while the header is hidden (`useFullDatabase` returns at `!r.width`) flashes without its min-width until its
    ResizeObserver fires.
  - (k) The rename re-measure test covers Enter only and has no ResizeObserver stub, so the Escape path and the
    detached-element observer are untested.

  Next: fix (a), (b), (d), (e), (g)–(k) with a test each; confirm (f) with the owner.
- **2026-12-03 · SQLite, DuckDB · every file-engine tab shows `main` as its database**, so tabs on two different files
  read the same (`src/app/TabIdentity.tsx` `place`, ~line 201). Next: show the profile name when the database is the
  engine's default catalog; a case in `src/app/__tests__/QueryTab.test.tsx`.

## Verification not yet run

- **2026-12-03 · Tab strip option A ([plan](plans/2026-12-03-tab-distinction.md) §3).** Not run: the new
  `scripts/bench/smoke-ui.mjs` tab-strip check (after `03c-erd`) and `pnpm bench -- --ui`. The Docker fixture was down and
  another project's container holds port 14333. A scratch harness drove `__bench.tabSwitch30` / `themeSwitch30` without
  a connection, before vs after, under heavy machine load. 7b p95 (median of runs): 86.3 → 31.1 ms and 175.6 → 133 ms.
  39switch: 62 → 82.6 ms and 145.8 → 158 ms. Before and after overlap, and every reading is above target, so the result
  is inconclusive. No Performance-panel profile of a switch yet. Next: `node scripts/bench/smoke-ui.mjs out/` and 3×
  `pnpm bench -- --ui` on a quiet machine with the fixture up (7b, 39switch, 7, 1 against `2026-12-01-04-22-59-windows.json`).
  Also profile one switch to confirm style and paint only, no layout.
- **2026-12-03 · Vitest full run under load:** 15 tests in 8 files timed out in one full `vitest run` (353 s), and 1
  (`ProfileEditor.oracle.test.tsx` SSH case, 5 s timeout) in a second run. `src/connections/__tests__/` passes alone
  (1035/1035). The first run's other failing files were not listed (its output was cut to the last lines). Next:
  re-run the full suite on an idle machine and name any test that still fails.

- **2026-12-03 · Explorer Collapse all ([plan](plans/2026-12-03-explorer-collapse-all.md)).** Not run: the new
  `scripts/bench/smoke-ui.mjs` step (click Collapse all, no row left open) and the full `pnpm bench`. The Docker fixture
  was down and another project's container holds port 14333. `33collapse` was measured through `window.__bench.explorerTree`
  with a scratch harness (median 16.6–16.7 ms over 3 runs, target ≤ 33 ms). Next: `node scripts/bench/smoke-ui.mjs out/`
  and `pnpm bench -- --ui` with the fixture up; check that `33collapse` lands in `bench/results/`.
- **2026-12-03 · `Tier2CompletionTests.Twelve_thousand_line_proc_completion_latency` misses its local budget** on this
  machine: random-offset p95 152.9 ms, budget 150 ms (alone, idle; 199.4 ms during a full run). The Collapse all change
  touched no sidecar code. A warm full parse here was 1.2 s against about 0.4 s on the reference box. Next: run it on the
  reference machine. If it still misses, profile `TSqlCompletion` at random offsets with `dotnet-trace`.

- **2026-12-03 · Phase 1 completion work (uncommitted on `dev`).** Not run: `node scripts/bench/smoke-ui.mjs out/`,
  `pnpm bench`, `QUERITHM_IT=1` for SQL Server, MySQL / MariaDB and Oracle (only PostgreSQL's metadata-depth tests ran).
- **2026-12-03 · Timing tests that failed under load** and passed on another run or alone; run again on an idle machine:
  `Tier2CancellationTests` (1 MB, the failing engine varies), `CompletionCacheTests.Declarations_past_the_cache_budget_keep_most_of_their_parses`
  (over 300 ms with the old and the new key logic alike), `src/editor/__tests__/semanticProviderPerf.test.ts`.
