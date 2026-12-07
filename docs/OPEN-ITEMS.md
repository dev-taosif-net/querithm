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
- **2026-12-06 · PostgreSQL · Phase 2 slice 1a (scoped Find usages / Rename): §14 #24 not benched on the fixture.**
  24.mysql (9.8 ms) and 24.oracle (16.6–47.6 ms; HEAD 22.4–36.3 ms in alternating runs, so no change) passed on
  2026-12-06, but #24 runs in the SQL Server + PostgreSQL engine pass, whose SQL Server fixture port 14333 was held by
  another project's container (`scripts/bench/run.mjs` fixes the port). An in-process A/B on 550 views measured
  PostgreSQL at 0.78–0.83 × HEAD's time ([completion-phase2.md](plans/completion-phase2.md#slice-1a--shared-scope-scoped-references)).
  Next: `pnpm bench -- --engine` with port 14333 free; #24 must stay within 20 % of its last `bench/results/` run.
- **2026-12-06 · PostgreSQL, MySQL / MariaDB, Oracle · scoped find usages: misses the slice 1a review left open.**
  Pre-existing (the old finders did the same) unless noted: `EXTRACT(YEAR FROM col)` / `TRIM(… FROM col)` read as a
  FROM item, so `col` gets no hit (`PgScopeBuilder.Build`, completion too); Oracle hints before a target
  (`INSERT /*+ APPEND */ INTO t`); MySQL `ON DUPLICATE KEY UPDATE col` and PG `ON CONFLICT … DO UPDATE SET col` not
  tied to the INSERT target; MySQL `DELETE a FROM t a` misses the bare `a`; PG `REFERENCES u (id)` in CREATE TABLE
  gives `id` to the created table; `WITH RECURSIVE a AS (… b …), b AS (…)` reads the forward `b` as a table; a column
alias list after an alias (`JOIN c x(order_date)`) is reported as a possible reference; `a IS DISTINCT FROM b` in a
derived table's select list ends the list early (`StatementScope.SelectListHas`, harmless so far). Review round 3,
  also pre-existing: MySQL string aliases (`AS 'n'`, `AS "n"`, `x 'n'`) are not read as a derived table's column
  name, so an outer table that has `n` takes an exact hit (`StatementScope.ItemName`); a CTE column list
  (`WITH w (name) AS …`) is sent to the column resolver as a reference, an exact hit when one table in scope has the
  name; a set-operator word used as a column name (`x.union`) is a level boundary in `PgScopeBuilder`. New but
  only with a stale snapshot: a CTE body sees the main query's FROM items (`StatementScope`, top-level sources span
  the whole statement), so a name the body's tables lack falls to the outer table as possible. Where:
  `sidecar/Querithm.Intelligence.PgSql/Structure/StatementScope.cs`, the three `*ReferenceFinder.cs`. Next: a
  `ScopedReferenceTests` case per shape on each engine, then the fix in the shared scope.
- **2026-12-06 · PostgreSQL, MySQL / MariaDB, Oracle · scoped find usages: two quadratic paths left (both faster
  than HEAD).** Review round 4 measured, Debug, one run each: `StatementScope.InsertColumnListAt` still walks back to
  the statement's start for every bare name when the statement has an INSERT target (`INSERT INTO orders (id) SELECT
  … UNION ALL …` × 4000: Find 2.7–3.6 s; HEAD 5.6–15.2 s); `TablesThrough` scans every item once per derived table or
  CTE reference (`SELECT id FROM (SELECT id FROM orders) d …` × 4000: 0.6–1.8 s; HEAD 12–30 s). Next: keep each INSERT
  target's column-list span and test membership; index item positions once and binary-search each inner range; check
  with the A/B harness described in [completion-phase2.md](plans/completion-phase2.md#slice-1a--shared-scope-scoped-references).
  Also two nits there: the `UsesLevelTree` / `Levels()` comments still say null means only "overlapping levels" (it
  also means 32 sources or fewer), and `VisibleAt` reads the offset before the small-statement fallback.
- **2026-12-06 · All engines but SQL Server · rest of completion Phase 2.** Slices 1c, 1d, the completion benchmark and
  items 2–7 are open: [completion-phase2.md](plans/completion-phase2.md#order).
- **2026-12-06 · MySQL / MariaDB, Oracle, DuckDB · a column rename renames a view's output column.** A view the rename
  script creates again from its rewritten text names an unaliased `col` by the new name, so a view or query that reads
  `col` from it breaks (pre-existing on MySQL and Oracle; slice 1b only warns, for every engine). Where:
  `sidecar/Querithm.Core/Refactor/RefactorService.cs` `PreviewRenameAsync` (`recreatedViews`). Next: the finder marks
  a hit that is a whole select-list item of a view without an alias, and the rewrite writes `new AS old` there; a
  `FileEngineRefactorTests` case where a second view reads the renamed column, then the MySQL and Oracle ones.
- **2026-12-06 · DuckDB · a rename leaves the macros that name the old name broken.** `duckdb_functions()` gives a
  macro's parameters without their defaults (measured on 1.5.6: `m(a, b := 5)` reads as `m(a, b)`), so the script
  cannot create a macro again without risking that loss; it leaves macros out and the preview names them with their
  rewritten text, and it refuses the whole rename when a view it recreates calls such a macro (DuckDB checks the
  macro as the view is created again). The same metadata makes Script as for a macro drop defaults, parameter types (`parameter_types` is
  read but not written) and every overload but the first (`DuckDbMetadata.MacroSql`, `GetDefinitionsAsync`'s
  `DistinctBy`). Next: check a newer DuckDB for a column with the defaults or the CREATE text; then write every
  overload with its types and defaults, and recreate macros in `RefactorService` (`RoutinesLeftAsTheyAre` off) with a
  `FileEngineRefactorTests` case of an overloaded macro with a default.
- **2026-12-06 · DuckDB · rename preview: two review nits left (slice 1b round 2).** A macro left out of the script
  still shows in the rename dialog like a rewritten object, with hit checkboxes that change nothing
  (`src/refactor/RenameDialog.tsx`; needs a "not in the script" flag on `RenameObjectPreview`, then
  `pnpm gen:contract`). The index line in the preview names UNIQUE constraints too, which do not block the rename
  (`RefactorService.ForeignKeyBlocks`; `DuckDbMetadata` puts constraint indexes and `duckdb_indexes()` rows in one
  list). Next: carry the source on the index row and name only CREATE INDEX ones; a `FileEngineRefactorTests` case
  with `UNIQUE (x)` and no index line; the dialog flag with a Vitest case.
- **2026-12-06 · SQLite, DuckDB · find usages: two review nits left (slice 1b round 5).** A CREATE TABLE with a
  REFERENCES now makes every bare name walk back to the table's opening parenthesis
  (`StatementScope.InsertColumnListAt`, as for an INSERT target): quadratic in the column list, not measured, only
  thousands of columns would show it. SQLite reads the table after REFERENCES / `CREATE INDEX s.ix ON t` in the
  created object's schema, while `FileEngineReferenceFinder.Resolve` prefers the default schema (`CREATE TABLE aux.c
  (x INT REFERENCES p(b))` with p in main and aux reports main.p). Next: time a 5,000-column CREATE TABLE in a
  `FileEngineReferenceTests` case; pass the header's schema to an unqualified REFERENCES / ON target on SQLite.
- **2026-12-06 · SQL Server, MySQL / MariaDB, Oracle · renaming a column of a view not checked.** SQLite and DuckDB
  refuse `ALTER TABLE <view> RENAME COLUMN` (measured) and the preview now says so first (`TableColumnsOnly`); the
  other engines' scripts for a view's column were not measured (MySQL and Oracle have no RENAME COLUMN for a view;
  PostgreSQL has). Next: run such a script on the fixture per engine; refuse with the reason where it fails, as for
  SQLite and DuckDB (`RefactorService.PreviewRenameAsync`, `COLUMN_RENAME_REFUSAL` in `src/explorer/menus.ts`).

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

## Memory (audit 2026-11-27)

Left open by [memory-audit-2026-11-27.md](AuditReport/memory-audit-2026-11-27.md) §8.5–§8.6. Items marked Rust need CI:
this machine has no Rust toolchain.

- **2026-11-29 · Windows · memory never measured after the fixes.** Every fix in §8.5 and §8.6 is checked by tests only.
  `System.GC.ConserveMemory=7` is also not measured on Windows (§16 row). Next: private bytes of the WebView2 renderer
  and GPU process and of the sidecar, before (0.1.7) and after, across the §6.1 scenarios with 10–30 tabs. Then add the
  §6.1 rows (2c and the rest) to §14.
- **2026-11-29 · Rust · Windows · WebView2 memory target on minimize (N-R2).** WebView2 is about 88 % of the private
  idle footprint on Windows. `with_webview` → `ICoreWebView2_19::SetMemoryUsageTargetLevel(LOW)` on minimize or hide,
  NORMAL on restore. Needs `webview2-com` / `windows` as Windows-only direct dependencies (already in `Cargo.lock`; a §2
  row and `cargo audit`). Next: implement in `src-tauri/src/main.rs`, run CI, then measure renderer and GPU private bytes
  minimized before and after.
- **2026-11-29 · All layers · 3-byte frame header forces a copy of every Arrow frame (M1, Low).** `src/ipc/frames.ts`,
  `src/ipc/transport.ts`, `src-tauri/src/ipc.rs`, `scripts/dev-bridge.mjs`. The fix pads the header to 8 bytes in all
  three layers and the bridge prefix to 8 bytes. That is a protocol change, so it gets its own session. Next: change
  together with the contract version, then check `byteOffset % 8 === 0` in a test on both transports.
- **2026-11-29 · Rust · Linux · glibc arenas (H4) and the WebKitGTK cache model (M11).** `src-tauri/src/main.rs`:
  `mallopt(M_ARENA_MAX, 2)` under `cfg(all(target_os = "linux", target_env = "gnu"))`, a 2-worker Tokio runtime, and
  `with_webview` setting the document-viewer cache model. Next: implement, run CI, measure the shell's PSS on Linux.
- **2026-11-29 · Rust + sidecar · schema model export copies the model twice (N-S7) and exports are built whole (M3).**
  `SchemaCompareService.ExportAsync` returns the whole `.qschema.json` as one string inside the RPC result. Result exports
  build the whole file in the worker (`export.worker.ts`) before `writeFile`. On 2026-12-07 the export worker started to
  let go of each input batch once it is written; the whole output is still built in memory. Both real fixes write
  through the shell: the sidecar writes the model into `<appDataDir>/querithm` and Rust copies it to the picked path, or
  `writeFile` takes a stream. That needs a contract change and a new `fs` permission (§13.6, a §16 row). Next: decide
  between those two designs, then measure the peak with a 64 MB model and a 1M-row CSV.
- **2026-11-29 · SQL Server / Oracle · driver handler retention (M13), not verified.** SMO `ServerConnection` events
  on pooled connections, and ODP.NET Self Tuning with `Pooling=false`. Next: a heap snapshot (`dotnet-gcdump`) after 50
  Script-as calls on the fixture. Fix only if `ServerConnection` graphs stay rooted.
- **2026-11-29 · Rust · database file grants are never pruned (L4 remainder, negligible).** `src-tauri/src/grants.rs`:
  `grants::Registry` keeps unbound and re-picked grants in memory and in `grants.json` (bytes to KB each). The files and
  keyring parts of L4 are done. Next: prune unbound grants and replace a profile's old grant when a new one is bound,
  with a `cargo test` in `grants.rs`; run CI.
- **2026-12-07 · Sidecar · the shared full-value budget can evict a run that is still streaming (review nit).**
  `TruncatedCellBudget.Reserve` (`sidecar/Querithm.Core/Execution/ArrowEncoder.cs`) picks the store used least recently,
  finished or not. With five or more LOB-heavy runs streaming at once (over 256 MB together), they evict each other's
  values in turn. Next: prefer stores of finished runs as victims (the run marks its store when it ends); a test with
  two streaming stores and one finished store on a small budget. Related: tests share the same static budget, so test
  classes that together keep over 256 MB of truncated values could evict each other; suspect this first if a `query.cell`
  test ever answers `unavailable`.
- **2026-12-07 · Sidecar · the in-memory store's vacuum can wait up to 30 s (review nit).** `LocalStore.ReclaimFreePages`
  runs `PRAGMA incremental_vacuum` with the default command timeout. While another session's refresh writes the
  in-memory store, session close (`MetadataService.RemoveScope`) waits as the deletes before it already do. With the
  fallback in-memory main store, that wait happens under `lock (_publish)` in `ForgetConnection`. Next: give the vacuum
  command a short `CommandTimeout` (about 1 s) and a test that holds a write transaction while forgetting.
- **2026-12-07 · Sidecar · one process-wide lock for truncated cells (review nit, not measured).** `TruncatedCellStore`
  `TryAdd` / `Get` now share the budget's gate across all runs (`ArrowEncoder.cs`). Only cells over 1 MB of text or 64 KB of
  binary reach it. Next: time several LOB-heavy runs streaming at once with `dotnet-counters` (lock contention) and
  compare with 0.1.8.
- **2026-12-07 · WebView · startup memory effect of the smaller Monaco bundle not measured (H5).** The startup JS is
  119.9 kB smaller (§16 row). Next: renderer private bytes at idle before and after, on Windows (WebView2).
- **2026-12-07 · UI smoke not run for the memory changes.** `scripts/bench/smoke-ui.mjs` dials SQL Server on port 14333
  (hard-coded at its `setupFixture` and profile steps), which another project's container holds. A scratch headless-Chrome
  check of the editor (typing, Find, suggest, F1, Ctrl+G, folding margin) gave the same results on the old and new
  builds. Next: `node scripts/bench/smoke-ui.mjs out/` with port 14333 free; check the editor steps and the cell viewer.

## Verification not yet run

- **2026-12-07 · Shell keyring and credential relay: new Rust tests not run yet.** These close the last open points of the
  2026-11-05 security audit (the report was removed after its findings were fixed). `src-tauri/src/ipc.rs`: the `rpc` body
  is now `relay_rpc`, with tests that use a fake sidecar. They cover a forged host or jump-host edit, a rename, a locked
  keyring and a delete. `src-tauri/src/keyring.rs`: `os_keyring_round_trips_what_the_shell_stores` exercises the real OS
  vault and is `#[ignore]` by default. `ci.yml` has a new step that runs it on Windows, macOS and Linux (GNOME keyring).
  This machine has no Rust toolchain, so none of this has been compiled. Still untested: Tauri's own argument decoding for
  the registered commands. Next: run `ci.yml` on `dev`. Both `cargo test` steps must pass on all four runners. If the Linux
  keyring step fails, check the `dbus-run-session` / `gnome-keyring-daemon --unlock` setup first.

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

- **2026-12-03 · Phase 1 completion work (committed in `ddc5472`).** Not run: `node scripts/bench/smoke-ui.mjs out/`,
  `pnpm bench`, `QUERITHM_IT=1` for SQL Server, MySQL / MariaDB and Oracle (only PostgreSQL's metadata-depth tests ran).
- **2026-12-06 · Completion Phase 2 slices 1a and 1b: SQL Server integration tests not run against the fixture.**
  `QUERITHM_IT=1 dotnet test sidecar` (slice 1b, fixture up): 7191 passed, 52 failed, all outside what the slices
  touch. SQL Server: 48 (Monitor*, Pool, Trace) dial port 14333, held by another project's container ("Login failed
  for user 'sa'"), and the scratch server on 14335 has no SalesDB (`gen-schema --apply` needs that port); 2 SSH tests
  tunnel to the fixture's SQL Server service, not running. Also `CompletionCacheTimingTests` (timing entry below) and
  the DuckDB SignInMatrix flake below. PostgreSQL, MySQL / MariaDB, Oracle and the file engines passed. Next: free port
  14333, `node scripts/bench/gen-schema.mjs --apply`, run again.
- **2026-12-06 · Completion Phase 2 slice 1a (scoped find usages).** Slice 1a's run: the §14 bench (entry under
  Completion and metadata). Full `vitest run` 8130/8131: `webviewPortability.test.ts`
  timed out at 5 s once and passed alone (3/3); no TS file changed. Full `dotnet test sidecar` 6620 passed, 2 failed:
  `MonitorTests.B10_a_1000_node_tree_builds_within_5ms` (timing, passed alone) and
  `SignInMatrixFileEnginesTests.Allow_writes_upgrades_the_grant_and_the_next_session_writes(DuckDb)`, which failed
  twice in a row ("This database file is already open with w…" where a read-only refusal was expected, after a
  ReadWrite session closed), then passed alone (26/26) and passed at HEAD once. The change touched no provider or
  session code; looks like the DuckDB file handle not yet released when the next session opens. Next: loop that test
  50× at HEAD to see whether it is flaky there too; if so, find what holds the handle after `session.close`.
- **2026-12-03 · Timing tests that failed under load** and passed on another run or alone; run again on an idle machine:
  `Tier2CancellationTests` (1 MB, the failing engine varies), `CompletionCacheTests.Declarations_past_the_cache_budget_keep_most_of_their_parses`
  (over 300 ms with the old and the new key logic alike), `src/editor/__tests__/semanticProviderPerf.test.ts`.
  2026-12-06: the CompletionCacheTests one failed again in the full run and once alone (354.8 ms median), and at HEAD
  in a clean worktree on the same machine (341.7 ms), then passed alone; slice 1b touched no T-SQL code. 2026-12-07 (memory audit fixes, no T-SQL change): failed in the full run and alone (321.4 ms median); `LargeDocumentTests.Pg_tier2_on_a_10k_line_plpgsql_function…` failed in the full run (edited max 847.5 ms) and passed alone.
