# Open items

The one list of work left for later (CLAUDE.md §8). One entry per item: when it was found, the area, what is open and
why, where, and the next step with how to verify it. Remove an entry in the change that finishes it.

## Completion and metadata

- **2026-12-07 · PostgreSQL · `pg.json` entries added by hand, generator not run.** `array_cat` and `starts_with` were
  written into `sidecar/Querithm.Intelligence.Catalog/Data/pg.json` as the changed `SystemCatalogGenerator.Pg` would
  write them (its description filter now keeps `DocumentedOperatorFunctions`); the PostgreSQL generator needs the Docker
  fixture, which was not running. Next: `QUERITHM_IT=1 QUERITHM_GEN_CATALOGS=1 dotnet test sidecar --filter
  "FullyQualifiedName~SystemCatalogGenerator.Pg"` on the fixture; `git diff` of `pg.json` must show no change. Detail:
  [external-review-2026-12-03.md](AuditReport/external-review-2026-12-03.md) item 4.
- **2026-12-07 · PostgreSQL · domain scripting fix not run against a server.** `PostgresScripter.DomainScript` now writes a
  NOT VALID CHECK as `ALTER DOMAIN … ADD CONSTRAINT … NOT VALID` after the CREATE and keeps a named NOT NULL (PostgreSQL
  17+); unit tests in `sidecar/Querithm.Tests/PgDomainScriptTests.cs` pass, but the integration case
  `PgMetadataDepthIntegrationTests.A_domain_with_a_NOT_VALID_check_and_a_named_NOT_NULL_scripts_as_it_was` was not run
  (no Docker), and the fixture's `postgres` is 16, so the named NOT NULL path needs the `postgres17` service. Next: run
  that test with `QUERITHM_IT=1` on both. Detail: [external-review-2026-12-03.md](AuditReport/external-review-2026-12-03.md) item 5.
- **2026-12-07 · DuckDB · a 1 MB UTF-8 copy per keystroke when a script holds a U+00A0-like character (unmeasured GC cost).**
  `DuckDbTokenizer.SameInPart` (via `WholeOffsets` → `MappedOffsets`) encodes the whole new text with
  `Encoding.UTF8.GetBytes` on each keystroke of such a script: a large-object-heap array freed only by gen-2 collections.
  The 2.75 ms in §14 #5f is time only, and the 1 MB keystroke test collects garbage before each key, so this load is not
  measured. Found by the self-review, judged a nit. Next: measure gen-2 counts over 100 keystrokes (`dotnet-counters`),
  and if they rise, run the state machine over a pooled buffer or over the UTF-16 text directly.
- **2026-12-07 · SQL Server, DuckDB · bench and integration runs skipped for the catalog / tokenizer fixes.** No Docker:
  `pnpm bench` (§14 #10 for the parameter-defaults change, the engine pass) and `QUERITHM_IT=1` were not run; the new §14
  #10e row was measured in-process only ([ARCHITECTURE.md](ARCHITECTURE.md) §14 #10e, #5f). Next: `pnpm bench -- --engine`
  with the fixture up; #10 must stay within 20 % of its last `bench/results/` run.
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
- **2026-12-07 · PostgreSQL, MySQL / MariaDB, Oracle, SQLite, DuckDB · scoped find usages: shapes left after the
  2026-12-06 misses were fixed.**
  Fixed on 2026-12-07 with a `ScopedReferenceTests` case each ([completion-phase2.md](plans/completion-phase2.md#open-items-fixed-2026-12-07)).
  Left, all pre-existing: MySQL `INSERT INTO t (a) SELECT … UNION SELECT … ON DUPLICATE KEY UPDATE a = 1` gives the
  UPDATE list's `a` to the last operand's table (exact), since the target's level ends at the first UNION
  (`StatementScope.OwnerLevels`, review 2026-12-07); MySQL's row alias `INSERT … VALUES (…) AS new ON DUPLICATE KEY
  UPDATE c = new.c`, `DELETE FROM a USING t a …` (the names after FROM read as tables) and a multi-table `DELETE a
  FROM t a` inside a stored program (`MySqlReferenceFinder.DeleteVerb` reads only a statement's first word or the word
  after its WITH list) are not read; `StatementScope.TablesThrough` recurses once per nested derived table, so
  100,000 levels could overflow the stack and end the sidecar (as the old iterators did; review 2026-12-07); under
  `WITH RECURSIVE` a CTE defined later in the list stays the table on DuckDB and SQLite, not measured on either engine
  (`PgCompletionRules.RecursiveForwardReference`, PostgreSQL only); a function's column definition list marks its type
  names as declared too, so F2 on a type name there does nothing (`StatementScope.Declare`). Review round 3: a FROM /
  JOIN / UPDATE word after a dot still opens a clause in `PgScopeBuilder.Build` (`SELECT o.from, status FROM orders o`
  makes `status` a source, so `orders.status` gets no hit; pre-existing, same fix as the set-operator words: skip it
  after '.'); in a PL/pgSQL body every bare name of an `ON CONFLICT … DO UPDATE` clause is exact, so under
  `#variable_conflict use_variable` `SET note = note` renames the variable on the right too (`PgReferenceFinder.Find`
  takes `InsertColumnListAt` before the PL/pgSQL rule; new with the ON CONFLICT span). Next: a case per shape;
  for the CTE, run `WITH RECURSIVE a AS (SELECT * FROM b), b AS (SELECT 1) SELECT * FROM a` on the bundled DuckDB and
  SQLite and set the flag where it runs.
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
- **2026-12-06 · SQL Server, MySQL / MariaDB, Oracle · renaming a column of a view not checked.** SQLite and DuckDB
  refuse `ALTER TABLE <view> RENAME COLUMN` (measured) and the preview now says so first (`TableColumnsOnly`); the
  other engines' scripts for a view's column were not measured (MySQL and Oracle have no RENAME COLUMN for a view;
  PostgreSQL has). Next: run such a script on the fixture per engine; refuse with the reason where it fails, as for
  SQLite and DuckDB (`RefactorService.PreviewRenameAsync`, `COLUMN_RENAME_REFUSAL` in `src/explorer/menus.ts`).

## Busy feedback

- **2026-12-07 · All engines · a COMMIT or ROLLBACK that never answers has no Cancel** (decided, not built). Script as,
  Modify, Count rows and a tab's "Connecting…" now have a Cancel (ARCHITECTURE §16 "Cancel for metadata calls"); a
  `tx.commit` / `tx.rollback` does not: one cut short has an unknown outcome, so it keeps its own bound
  (`SessionManager.TxEndLimit`, 30 min, or the tab's forced close), Commit / Rollback stay unavailable while it waits,
  and closing the tab waits 10 s, then keeps it with the reason (`src/app/actions.ts` `settleTab`). Next (owner
  decision): whether a "Stop waiting" that marks the outcome unknown (as after a lost connection) is wanted; test with a
  fake whose COMMIT never answers.
- **2026-12-07 · SQL Server, PostgreSQL, MySQL / MariaDB, Oracle · metadata Cancel not run on the fixture.**
  `sidecar/Querithm.Tests/Integration/MetaCancelIntegrationTests.cs` (a cancelled Script as / Count rows /
  dependencies ends `cancelled` and the session answers after) was written but not run: Docker was not up. A call
  stopped mid-way is covered with fake servers only (`CancelRecoveryTests`); SQLite and DuckDB ran
  (`MetaCancelFileEngineTests`). Next: `QUERITHM_IT=1 dotnet test sidecar --filter MetaCancelIntegrationTests`; for a
  mid-call case per engine, hold a lock the catalog read waits on, then `meta.cancel`.
- **2026-12-03 · All engines · busy feedback not checked in a browser.** §14 #41 (indicator ≤ 200 ms after the click)
  and #41b (Cancel on the status item, 2026-12-07) are covered by Vitest and CSS only; `node scripts/bench/smoke-ui.mjs` and `pnpm bench` were not run (the SQL Server
  fixture cannot start while `peopledesk-tests-mssql` holds port 14333) and the smoke has no Script as step. Next: add
  "Script as ▸ CREATE shows Scripting… then one tab" (and its Cancel) to `smoke-ui.mjs`, run it and `pnpm bench` with the fixture up.
- **2026-12-08 · UI · the group manager's buttons show only a disabled state while they wait.** The other half of the
  closed "two waits still show only a disabled button" entry (Review SQL now says "Preparing the SQL…"); kept because
  "local store, fast" was never measured. Next: time a group change with 500 profiles; add a label if it passes 200 ms.
- **2026-12-03 · UI · busy feedback: lookups not profiled.** Busy lookups scan the few running entries (`useBusy`
  selectors in every visible Explorer row and tab header); not measured, and only start/end trigger them. (The other
  leftovers were fixed 2026-12-07: a run dropped because its tab moved says so, the profile-delete toast, fake timers in
  the BEGIN-connecting test.) Next: profile with 25,000 Explorer rows before indexing it (§14 #33 fixture).
## Fonts and readability

- **2026-12-07 · All engines (UI) · font picker: what is left.** Done: Cascadia Mono (hinted) is the bundled default,
  whole-pixel grid sizes, one font for every Monaco editor, italic only with a real italic face, no ligatures, Settings →
  Appearance font controls; follow-ups (same day): Ctrl+wheel font size over the editor, a results grid and Activity →
  Sessions (listeners only while Ctrl is held), the `querithm.fontBoot` start cache, stacked panes and the Sessions grid
  following the grid font, measured character widths, the review nits of rounds 1–3 (ARCHITECTURE §12 "Fonts", §16).
  Open:
  (1) presets IBM Plex Mono, Fira Mono and a hinted JetBrains Mono NL (the official release, vendored and SHA-256
  pinned) need a download: the "JetBrains Mono" preset is still the unhinted Fontsource build;
  (3) proportional grid fonts, not done: `fitText` / `fitMiddle` (`src/results/ResultGrid.tsx`) cut Latin text by one
  fixed advance so a scroll frame never calls `measureText`, and fit-to-data widths count characters at batch time; a
  proportional font needs a measured cut for every overflowing cell on every scroll frame and per-value widths, a §14
  #12 hot-path change that needs a profile first. Until then a typed proportional grid font draws with the default
  (`useFontStatus` "proportional", named in the warning). Next: profile a measured `fitText` on #12 and decide;
  (4) bench #42 / `42long` were measured only with a scratch driver of the same `__bench` steps without the SQL Server
  fixture, on a busy machine (about 7 builds at once): #42 p95 83.6 ms (target 100, pass), `42long` 2 long tasks over
  50 ms, worst 61 ms (target 0, **fail**, not profiled) — ARCHITECTURE §14 row 42,
  `bench/results/2026-12-07-17-10-16-font42-windows.json`. The full `pnpm bench -- --ui` needs the fixture
  (`setupFixture`). Next: on a quiet machine with the fixture, run it; if long tasks remain, profile a font switch
  (Performance panel: Monaco `remeasureFonts` and the grid re-theme are the likely ones) before changing code;
  (7) the smoke-ui font steps (`scripts/bench/smoke-ui.mjs`, Settings section) were written but not run (needs a web
  build and the fixture); Ctrl+wheel and the start cache have Vitest cases only. Next: run the smoke with the fixture;
  (8) UI text: 340 sizes under 12 px (plan slice S4, owner decision);
  (11) not checked in the installed app (no Rust toolchain or installed build of this branch here): that WebView2 does
  not page-zoom on Ctrl+wheel with `zoomHotkeysEnabled` off, and that a user with another font sees no switch at start.
  Next: on the next installed build, Ctrl+wheel over the editor, the grid and the Explorer (nothing there), restart with
  JetBrains Mono at 15 px;
  (12) a touchpad pinch (Ctrl+wheel with no Ctrl key press) does not change the font size: the wheel listeners exist
  only while Ctrl is held, so a plain scroll over the grid never waits for the page (`src/app/fontWheel.ts`). For the
  same reason Ctrl pressed before the window had focus is not seen (Monaco or Glide scroll; the dev bridge page-zooms),
  and Ctrl+wheel over Monaco's suggest or hover widgets (drawn in the overflow host, outside the editor host) is not
  handled. Next: only if users ask, with a §14 #12 measurement of an always-on listener;
  (13) the grid's own font is remembered for "Use the editor font" only while Settings shows the picker
  (`FontPicker.tsx` `lastGridFont`, a ref): reopened later, unticking gives the editor's font. Next: a stored
  `gridFontLast` setting if users ask;
  (14) review nits left (horizontal position, `src/results/ResultGrid.tsx` `restoring` / `startX`): a result set swapped
  into the same grid (`DataCompareTab`, `ImportWizardDialog`: no `key`) in the frame after a font change leaves
  `restoring` set, so a later same-font width change scrolls to keep the column instead of only remembering it; a font
  change in the grid's first frames, before Glide's scroller has a size, is undone when Glide then applies the first
  render's `scrollOffsetX` (the old `initialScroll.x` did the same). Next: clear `restoring` when the effect returns
  early; a case in `ResultGrid.test.tsx` "grid font".
  Evidence: [font-typography-crosscheck-2026-12-07.md](AuditReport/font-typography-crosscheck-2026-12-07.md),
  plan [font-picker.md](plans/font-picker.md).
- **2026-12-07 · macOS, Linux · web vs installed text look not measured.** On Windows WebView2 and Chrome render
  pixel-identically and the gap was traced to two settings stores (dev bridge `~/.local/share/querithm-dev`, app
  `%APPDATA%\querithm`); WKWebView / WebKitGTK differences
  (`system-ui`, fontconfig hinting, `-webkit-font-smoothing`) are unverified. Next: on each OS, compare the installed
  build and Chrome with the same `ui.settings`, same window and scale; record in the cross-check report.

## Editor tab strip

- **2026-12-03 · All engines · auto-title still leaves `QueryNN` (tab distinction, Slice B not built).** The owner
  chose option A (Slice A, the strip's look) only. `statementTitle` still gives up on semicolon-less T-SQL
  (`DECLARE … EXEC dbo.spr…`), on `SELECT 1; UPDATE …`, and Explain names no tab. Plan §4:
  [2026-12-03-tab-distinction.md](plans/2026-12-03-tab-distinction.md). Next: per-engine failing cases in
  `statementTitle.test.ts`, then the Splitter loop.
- **2026-12-03 · All engines · tab strip: no separator after the last tab (option A review nit (f), owner's call).**
  Separators sit on each tab's left edge (`.q-tab-sep`, `src/theme/tokens.css`), so the last tab has none on its right.
  The other nits, (a)–(e) and (g)–(k), were fixed on 2026-12-07. Next: the owner decides whether the last tab gets a right
  separator; if so, a `tabStyle.test.ts` CSS-text case and a look in both themes.

- **2026-12-07 · All engines · an unpinned tab that does not move keeps its sticky place (pre-existing, found in review).**
  `src/app/hiddenTabs.ts` `measure` writes `left` and `data-q-sticky*` only on tabs pinned now and never clears them on
  a tab that was pinned before. Unpin B of pins [A, B]: B is already where unpinned tabs start, so it keeps its `.dv-tab`
  element, `data-q-sticky` and `left`, and stays held at the left while the strip scrolls. Worked out from the code, not
  seen in a browser. Next: clear `left` and the `data-q-sticky*` attributes on every tab that is not held; a
  `hiddenTabs.test.tsx` case that unpins the last pin without moving it.
- **2026-12-07 · All engines · tab strip review nits left at the 3-round cap.** (1) `src/app/bench.ts` `stripTabs`:
  if opening a case throws, the `void Promise.all(closeTab…)` cleanup has no `.catch`, so a failing close is an
  unhandled rejection; it is a smoke-only path. (2) The `tabStyle.test.ts` "state rules" guard does not catch
  `border-inline*`, `gap` or `column-gap`; no state rule uses them today. (3) The smoke's pinned/modified step drops its
  database 800 ms after opening the tabs; a metadata load still running then is cut off by `ROLLBACK IMMEDIATE`, which
  could log a console error that fails the smoke. Next: add the `.catch`, widen the regex, and wait until the tabs'
  metadata has loaded before the drop.

## Memory (audit 2026-11-27)

Left open by [memory-audit-2026-11-27.md](AuditReport/memory-audit-2026-11-27.md) §8.5–§8.7. Items marked Rust need CI:
this machine has no Rust toolchain.

- **2026-12-07 · Rust · Windows + Linux · shell memory fixes written but not compiled (N-R2, H4, M11, L4 remainder).**
  `src-tauri/src/memory.rs` (WebView2 `SetMemoryUsageTargetLevel(LOW)` while minimized or hidden, with rollback on transient errors; glibc
  `M_ARENA_MAX=2` and a 2-worker Tokio runtime; WebKitGTK document-viewer cache model), `src-tauri/src/grants.rs` / `files.rs`
  (unbound grants pruned by the owning instance after setup and capped at 32; one grant per profile; PID-scoped temp save file),
  `src-tauri/src/injection.rs` (case-insensitive `location`), and `src-tauri/src/ipc.rs` (`profile.save`
  without a file drops the profile's grant even if keyring configure fails), with new `cargo test` cases. This machine has no Rust toolchain. Next: run
  `ci.yml` (build, `cargo test`, `cargo audit` for `webview2-com`, `windows`, `webkit2gtk`); then measure renderer and GPU
  private bytes with the real app minimized and restored on Windows, and the shell's PSS on Linux.
- **2026-12-07 · Windows · memory measured in headless Chrome, not in the real WebView2 app.** The §14 `2mem` row and
  `scripts/bench/memory-scenarios.mjs` drive the built webview in Chrome through the dev bridge; WebView2 inside the
  Tauri shell (and its GPU process) may differ. Next: the same steps against the installed app with Task Manager /
  `Get-CimInstance Win32_Process` on `msedgewebview2.exe`, then compare with the `2mem` numbers; and one run on Linux.
- **2026-12-07 · Rust · warnings from `memory.rs` Linux startup run before the shell log folder is set (review nit).**
  `DbGrants::prune_unbound` now runs after `shell_log::init` (for the owning instance only), but `src-tauri/src/memory.rs`
  (`limit_linux_threads_and_arenas`) still runs first in `main` before setup, so it falls back to the default log dir
  (or drops the warning if unset). Next: hold startup messages until `shell_log::init`, then flush; check with CI.
- **2026-12-07 · UI smoke · the Production destructive-guard fix is written but not run.** The step pressed F5 while
  the first TLS query was still busy: it waited for the text "Executing" to go, which is not there before the run starts.
  `scripts/bench/smoke-ui.mjs` (Production guard step) now waits, up to 30 s, for the status bar's `data-q-run-state`
  (`src/app/StatusBar.tsx`) to reach a final state, and fails unless that state is `done`. The script parses (`node --check`); it was
  not run (Docker fixture down). Next: `node scripts/bench/smoke-ui.mjs out/` three times with the fixture up; the step
  must pass every time.
- **2026-12-07 · Sidecar · one process-wide lock for truncated cells (review nit, not measured).** `TruncatedCellStore`
  `TryAdd` / `Get` share the budget's gate across all runs (`ArrowEncoder.cs`). Only cells over 1 MB of text or 64 KB of
  binary reach it. Next: time several LOB-heavy runs streaming at once with `dotnet-counters` (lock contention) and
  compare with 0.1.8.

## UI correctness (review of the 2026-12-07 fixes)

- **2026-12-07 · UI · Import wizard: a check still running for the previous file can land after "← File".**
  (pre-existing, found in review.) `src/import/ImportWizardDialog.tsx`: re-inspecting a file neither bumps
  `checks.current.latest` nor waits for running checks, so an old check can put back its mapping and the target step
  for the old file. `inspect` and `check` also share `busy`, so either one's end clears it while the other runs. And when
  the newest check fails, `target`, `ddl` and the verdicts stay from an earlier check while the mapping shows the
  unchecked remap, so Import uses stale verdicts. Next: bump the counter in `inspect`, count inspects with the running
  checks, and clear the target state when the newest check fails; cases in `ImportWizardDialog.test.tsx`.
- **2026-12-07 · UI · a save dialog left open over 10 minutes fails a staged export over 1 MiB.** The sidecar's sweep
  deletes a staged file 10 minutes after its last read (`MonitorExporter.StaleAfter`), and the first part is read before
  the dialog opens. The next part is read as soon as the dialog returns, before anything is written, so the export fails
  with "…deleted after 10 minutes. Export it again." and no file (test in `src/app/__tests__/stagedExport.test.ts`).
  Next, only if users hit it: let an open save hold the file (a lease the sweep honours), with a sidecar test.
- **2026-12-07 · All engines · a database switch that lands while a run is being sent runs it on the new database.**
  (pre-existing, found in review.) `changeDatabase` (`src/app/actions.ts`) switches the same session in place and checks
  `t.busy`, not `startingRuns`, so a run still in its `query.execute` round trip, with any destructive confirmation it
  carries, runs on the new database. `executeOnTab` now refuses to reopen a lost session after a move, but a switch in
  place gives no notFound. Next: refuse `changeDatabase` / `changeConnection` while `startingRuns.has(tabId)`; a case in
  `actions.test.ts` with the execute answer held.
- **2026-12-07 · SQLite / DuckDB · a late notFound on an in-memory tab can drop a newer session (pre-existing).**
  `src/app/actions.ts` `executeOnTab`: the in-memory branch calls `markMemoryLost` even when the tab's `sessionId` is no
  longer the one that failed, so a session a newer run opened is cleared without being closed and the tab is marked
  lost. Hard to reach today (notebook cells run one at a time; `runQuery` waits on `startingRuns` and `busy`). Next: the
  same "only the session that failed" check before `markMemoryLost`; a case in `actions.localEngines.test.ts`.
- **2026-12-07 · UI · review nits left from the UI-correctness fixes.** (1) A profile deleted while a run is sent now
  gets the "the tab moved to another connection" toast (`executeOnTab`); it could say the connection was removed.
  (2) "Pick columns…" from the palette with the caret inside a word (`Ord|ers`) or right before one (`SELECT |FROM`)
  still joins the columns to the rest of the word (`editorActions.ts` `pickColumnsIn`). (3) While a monitor export's save
  dialog is open the Export button looks enabled and a click does nothing (`HistoryPane.tsx`, `DeadlocksPane.tsx`;
  harmless while the dialog is modal). Next: a tested fix for each, in its own test file.
- **2026-12-07 · PostgreSQL · a declined debugger reconnect, or a Cancel on its "Connecting…", leaves its placeholder in
  Reopen closed tab (nit).** `src/debug/startDebug.ts` closes the placeholder tab through `closeTab`, which records it, so Ctrl+Shift+T brings
  back an empty "🐞 fn" tab. Next: a way to close a tab without recording it (`src/app/actions.ts`), then a case in
  `startDebug.test.ts`.
- **2026-12-08 · PostgreSQL · Cancel in the password prompt while a debug tab connects says "Debugger: Connection
  cancelled." (pre-existing).** `src/app/actions.ts` `openTabSession` throws a plain `Error("Connection cancelled.")`
  when `obtainSecret` returns null, so `startDebug` toasts it and keeps the placeholder tab, while the status item's
  Cancel (`ConnectCancelled`) stays quiet and closes it. Next: throw `ConnectCancelled` there too, after checking the
  other callers that show that message (`actions.test.ts` "Connection cancelled." cases); a case in `startDebug.test.ts`.

## Verification not yet run

- **2026-12-07 · Sidecar (tests) · gate failures seen while seven branches were built and tested at once (one entry
  for what six of them wrote down, merged into `dev` on 2026-12-08).** None of these tests' code was changed by those branches.
  (1) `Security/PentestConnStrInjectionTests` socket-host cases: in a `.claude/worktrees/…` checkout the MySQL case's
  socket path (under the test's `bin/Debug/net10.0/`) is over the 108 characters Windows allows
  (`ArgumentOutOfRangeException`); the two `Pg_socket_host_still_requires_tls_before_the_password` cases are cancelled
  after 10 s, in a worktree **and in the main checkout** (2026-12-08, run alone, with the temp folder given in long or
  8.3 form), while CI's Windows runner passed them on 2026-12-07. Next: put the MySQL socket in a short temp directory
  (`Path.GetTempPath()`), and verify from a `.claude/worktrees/…` checkout (the main checkout passes either way):
  `dotnet test sidecar --filter PentestConnStrInjectionTests`; for PostgreSQL, find why Npgsql never dials the planted
  socket on this machine (log the path it opens), and verify with the same filter in the main checkout.
  (2) `LargeDocumentBuildTests.A_document_read_slower_than_the_deadline_is_read_once_and_then_answers`: no answer in
  60 s for SQLite / DuckDB (and MySQL / Oracle under load), also alone on the loaded machine; it failed the same way on
  CI's `windows-latest` runner at `f3fc9c2` (sqlite, duckdb, mysql, oracle). Passed in Release (8/8, 5 s) and in Debug
  on a quieter machine (8/8, 9 s). Next: profile the background read with `dotnet-trace`; check `BackgroundBuild`'s
  slots (ProcessorCount / 2) against other tests' abandoned reads.
  (3) Timing tests under load. Failed also when run alone on the loaded machine:
  `Tier2CompletionTests.Twelve_thousand_line_proc_completion_latency` (p95 297 ms), `MonitorTests.B10_a_1000_node_tree_builds_within_5ms`
  (p95 9.8 ms against 5 ms), `webviewPortability.test.ts` (5 s timeout). Passed alone or on another run: `CompletionCacheTimingTests.Declarations_past_the_cache_budget_keep_most_of_their_parses`
  (also failed alone, median 777 ms under load), `CompletionBudgetTimingTests.Chained_ctes_eight_by_thirty_per_engine`
  (tsql),
  `CompletionBudgetTests` nested derived tables, `LargeDocumentTests` PG tier 2 10k lines, `SessionDeferralTests`,
  `SqliteMetadataTests`; Vitest 5 s timeouts (ProfileEditor files), each green alone.
  The main-checkout gate on merged `dev` (2026-12-08): Vitest 8404/8404, `dotnet test sidecar` 6807 passed, 2 failed
  (the PostgreSQL socket cases of (1)). Next: run `pnpm test` on an idle machine and drop what passes.
- **2026-12-07 · Shell keyring and credential relay: new Rust tests not run yet.** These close the last open points of the
  2026-11-05 security audit (the report was removed after its findings were fixed). `src-tauri/src/ipc.rs`: the `rpc` body
  is now `relay_rpc`, with tests that use a fake sidecar. They cover a forged host or jump-host edit, a rename, a locked
  keyring and a delete. `src-tauri/src/keyring.rs`: `os_keyring_round_trips_what_the_shell_stores` exercises the real OS
  vault and is `#[ignore]` by default. `ci.yml` has a new step that runs it on Windows, macOS and Linux (GNOME keyring).
  This machine has no Rust toolchain, so none of this has been compiled. Still untested: Tauri's own argument decoding for
  the registered commands. Next: run `ci.yml` on `dev`. Both `cargo test` steps must pass on all four runners. If the Linux
  keyring step fails, check the `dbus-run-session` / `gnome-keyring-daemon --unlock` setup first.

- **2026-12-07 · Tab strip review nits (e), (h): new UI smoke checks written, not run.** `scripts/bench/smoke-ui.mjs`:
  after `03c-erd` the strip check now also fails when the shown tab's `::before` has no `content` and when the other
  tab's name is not `--q-muted`, and keeps `03c-tab-strip-light.png`. After the ER diagram closes, a new step opens a
  pinned and a modified tab on a long database (created and dropped on the fixture) in the one-line layout through
  `__bench.stripTabs` / `closeStripTabs` and fails if a `.q-tab-slot` overlaps `[data-q-tab-db-full]` (`03c-tab-strip-pins`).
  The script parses; Docker was down, so it was not run. Also not measured: the strip observer now also watches `style`
  changes in the strip (nit (g), `src/app/hiddenTabs.ts`), so a tab's new min-width or a theme's colour change costs
  one more strip measure (rAF-coalesced). Next: `node scripts/bench/smoke-ui.mjs out/` with the fixture up, then look at
  both new screenshots and check the console for "ResizeObserver loop" errors; then `pnpm bench -- --ui` (7b, 39switch)
  against the last `bench/results/` run.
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
  `Tier2CancellationTests` (1 MB, the failing engine varies), `CompletionCacheTimingTests.Declarations_past_the_cache_budget_keep_most_of_their_parses`
  (over 300 ms with the old and the new key logic alike), `src/editor/__tests__/semanticProviderPerf.test.ts`.
  2026-12-06: the CompletionCacheTests one failed again in the full run and once alone (354.8 ms median), and at HEAD
  in a clean worktree on the same machine (341.7 ms), then passed alone; slice 1b touched no T-SQL code. 2026-12-07 (memory audit fixes, no T-SQL change): failed in the full run and alone (321.4 ms median); `LargeDocumentTests.Pg_tier2_on_a_10k_line_plpgsql_function…` failed in the full run (edited max 847.5 ms) and passed alone.
