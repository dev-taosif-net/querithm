# Open items

The one list of work left for later (CLAUDE.md §8). One entry per item: when it was found, the area, what is open and
why, where, and the next step with how to verify it. Remove an entry in the change that finishes it.

## Release notes for the next version (2026-12-14)

- **2026-12-14 · Windows app icon · the fix needs a line in the next release notes.** The installed app's icon on the Windows desktop and in Explorer's large views showed only part of the logo, shifted right (the 256 px image in `src-tauri/icons/icon.ico` was cropped wrong since the new logo, 0.1.9). No notes file exists yet for the next version (latest is `docs/release-notes/v0.1.9.md`). Next: when that file is written, add under a "Fixes" heading something like "Windows: the Querithm icon on the desktop now shows the whole logo"; remove this entry then.
- **2026-12-14 · App icons test · three small gaps (review round 3 nits; the review loop's 3-round cap was reached).** In `scripts/__tests__/appIcons.test.ts`: (1) the PNG signature check has no message, so an ICO packed with BMP frames (ImageMagick's default below 256 px) fails as a bare "expected false to be true"; (2) the loose-PNG loop does not check the image is square, while `expectWholeMark` uses the width for the vertical limits; (3) `icoFrames` / `icnsPngFrames` call `expect` while the tests are collected, so a bad header is a file-level error, not a named failure. And `docs/brand/README.md` says "any tool that packs PNGs into an ICO will do", but the test needs 8-bit RGBA PNG frames. Next: add the message and the square check, move the parsing into a test, reword the README; `npx vitest run scripts/__tests__/appIcons.test.ts` stays green.
- **2026-12-14 · Vitest gate · UI tests timed out at 5 s in one full run (machine load).** In a full `pnpm vitest run` (Docker fixture up), `ProfileEditor.oracle.test.tsx`, `profileEditor.ssh-paste.test.tsx`, `profileEditor.tls-recovery.test.tsx` and `FontSettingsPage.test.tsx` timed out (plus `perf.test.ts` #4b mySql at 28 ms vs 15, see the bench/test gate entry below); all 200 tests of those files passed when run alone. Next: re-run the full Vitest suite with the Docker fixture stopped; if they still time out, profile the slowest case.

## Activity monitor: what is left of its plan (2026-12-15)

The plan (`docs/plans/activity-monitor.md`, B0–B9) is done and removed: health, Query Store, alerts, S2 and S11. Left open:

- **2026-12-15 · Activity monitor · not run at this revision on macOS, and no packaged-app smoke on either OS.** On Windows the monitor bench and the 20-minute soak ran (2026-12-15: four monitors with alert rules on, tick lag p95 at most 15 ms, no pane in error, heap +17.9 MB against a 32 MB limit, no connection left; `bench/results/2026-12-15-09-08-50-monitor-soak-windows.json`); this machine has no Rust toolchain, so no installer could be built here. Next: on macOS, `QUERITHM_BENCH_MONITOR=1 dotnet test sidecar --filter MonitorBench`, then `QUERITHM_IT=1 QUERITHM_SOAK_MINUTES=20 … --filter MonitorSoak`; on both, install the CI build and walk the Activity tab (sessions, kill, Health, Query Store, Alerts, close: no `Querithm Monitor` connection left on the server).
- **2026-12-15 · Activity monitor (SQL Server) · replication lag has no repeatable test.** Read once against a two-node `CLUSTER_TYPE = NONE` group (2022): healthy, then suspended, which showed that a stopped copy still reports 0 s behind (handled in `SqlServerHealth.Replica`, unit-tested). Next: a second SQL Server in the `monitor-extra` compose profile joined to a group at start, and an HE6-like test (`MonitorExtraTests`). PostgreSQL has one.
- **2026-12-15 · CI · the `monitor-extra` tests run only by hand.** `MonitorExtraTests` (S2, S11, HE6) need `QUERITHM_IT_MONITOR_EXTRA=1` and their compose profile, and SQL Server's S11 `node scripts/bench/skewed-client.mjs` (checked on Docker Desktop; on Linux the published port is bound to 127.0.0.1, which `host.docker.internal` does not reach). Next: an opt-in CI job like `tidb-cluster`.
- **2026-12-15 · Activity monitor (Azure SQL Database, Managed Instance) · not tested.** Query Store reads the connected database only there (that shape is tested against SQL Server 2022, QS5); Health is off on Azure SQL Database with the reason. Next: one run against a real Azure database when one is at hand.
- **2026-12-15 · Activity monitor · health on SQL Server and PostgreSQL only.** MySQL / MariaDB, Oracle, TiDB, ClickHouse and CockroachDB say so in the pane; their replication state (`SHOW REPLICA STATUS`, `V$DATAGUARD_STATS`, `system.replicas`) and Oracle tablespace use are the natural next measurements. Next: `IActivitySession.HealthAsync` in those providers, thresholds in `HealthRules`, and `AlertRules.Unavailable`.
- **2026-12-15 · PostgreSQL · the own-tab banner's own check can overstate a short lock wait (pre-existing, found by the review).** Without a running monitor, `PostgresActivity.BlockedByAsync` falls back to the waiting statement's start when `pg_locks.waitstart` is still empty, so a long statement caught in a millisecond-long wait can flash the banner. The monitor's rows no longer do this. Next: the same `clock_timestamp()` fallback there when `hasWaitStart`, with a test.
- **2026-12-15 · Monitor bench (SQL Server, active churn, Windows) · the session query is over its 100 ms target.** p95 175 ms (median 132) on Docker Desktop, `bench/results/2026-12-15-08-15-52-monitor-windows.json`; 212 ms on 2026-10-29 on Windows, 88 ms on Linux; lag p95 14 ms. The query is unchanged. On a container limited to 2.5 GB the same load wedged the server (no logins, 200 % CPU), so the bench needs the fixture's unlimited one. Next: read it on Linux CI before looking at the query.
- **2026-12-15 · Alerts · three narrow cases left by the last review (nits).** (1) `ActivityMonitor.cs`: pausing while disconnected does not stop the connection-lost watch, so that alert can fire while the pane says "Paused", and one that fires stays until Resume. (2) `AlertsToJudge` checks, then observes: a pause in between lets a "for 60 s" wait survive it, and a deadlock poll running at the pause lists its events without an alert. (3) `AlertsPane.tsx` `RuleRow`: the same rule edited in two Activity tabs within one round trip can send the older value back. Next: a pause number checked under `ProfileAlerts._gate` for (1) and (2); re-sync `stored` when the queue empties for (3).
- **2026-12-15 · ClickHouse · connection-lost alert for a user who may read only `system.query_log` (last review, narrow).** `ActivityMonitor.Answered` counts only session and metric reads as the server's answer. A user with neither grant (top queries only) gets such ticks never: the rule stays "Not read yet", a fired connection-lost alert does not resolve after the server is back, and a silent server is not noticed. Next: let a finished `TopQueriesAsync` read count as an answer (and its timeouts count when ticks may ask nothing), with a fake whose ticks are all degraded; also a test for a tick cut short by a kill and for the reset in `Resume()`.
- **2026-12-15 · Alerts · two small scheduling gaps (review round 2 nits).** `ActivityMonitor.cs`: (1) `QueryStoreStateAsync` on a monitor that does not feed the alerts uses up its 5-minute period, so after the feeding tab closes the Query Store rule may wait up to 5 minutes for its next read; (2) `ApplyPanes` runs a rule's jobs on every monitor of the profile, so a second Activity tab with the Health pane off reads health for nothing. Next: enable those jobs only while `AlertsToFeed()` is this monitor, and make the job due at a takeover.

## Suggestion list after fast typing (2026-12-15)

Left open by the fix that opens the list when the answer for a shorter word arrives late (`scheduleTier2` / `cursorInWord`, `src/editor/providers.ts`).

- **2026-12-15 · PostgreSQL / CockroachDB routine bodies · two narrow cases of the late answer (pre-existing, found by the review).** (1) A lone `$` (`RETURN $`): the empty prefix counts tier 1's keywords as listed although Monaco filters them all out against `$`, so the late `$1` / `$2` answer opens no list until the next key. (2) `dollarBodyCompletion` always says nothing is listed, so accepting a row of an older answer while a request is in flight can open a list again. Next: a `providers.test.ts` case each ("shorter word" block), then pass `listed` for both.
- **2026-12-15 · All engines · the list can open again right after Tab accepted a row, in two narrow cases (review round 3 nits; the review loop's 3-round cap was reached).** Both need an older cached answer at the same place and Tab before the new answer arrives; Enter is not affected. (1) A typo Monaco forgives by swapping two characters: an older answer holds `s_zz_total`, type `s` then `stz`, Tab; `holdsInOrder` does not see that row as listed. (2) The longer word is answered from the cache: `scheduleTier2` is then not called, so the request in flight for the shorter word keeps its own `listed`. Next: accept one swapped pair in `holdsInOrder`, set the in-flight entry's `listed` on an exact hit, and a `providers.test.ts` case for each ("shorter word" block).

- **2026-12-15 · Vitest gate · no full run was green after the suggestion fix (machine load).** With the Docker fixture up, 7 and 16 tests failed (5 s timeouts, and time budgets in `perf.test.ts`, `semanticProviderPerf.test.ts`, `erdLayout.test.ts`); with the fixture stopped, 1 of 8,952 (`monitor/__tests__/model.test.ts` "M8", 5 s timeout). Every failed file passed when run alone. Same pattern as the 2026-12-14 Vitest gate entries. Next: a green CI run on this change; then give M8 and `lexer.test.ts` M4 their own time limit, as they are the two that keep timing out.

## CI run fixes: monitor blocked rows and the 1 MB cancel test (2026-12-14)

Left open by the change that fixed CI run 49264482470 (`integration-and-bench`: `MonitorIntegrationTests+SqlServer.B1…`; `test (macos-15-intel)`: `Tier2CancellationTests…(mysql)`).

- **2026-12-14 · CockroachDB monitor · a session may show as blocked in a tick that read it idle (not checked).** SQL Server, MySQL and TiDB read the lock waits after the sessions, so a session that started a statement between the reads was listed idle (no request, no text) yet blocked; they now keep blockers only for a row with a running statement (`SqlServerActivity.cs` `BatchAsync`, `MySqlActivity.cs` / `TiDbActivity.cs` `SessionsAsync`). CockroachDB also reads sessions, queries and locks separately (`CockroachDbActivity.BuildSessions`), but finds the waiter through its transaction id, and it was not confirmed that every waiting transaction (internal jobs included) has a row in `cluster_queries`, so the same rule could hide a real wait. PostgreSQL and Oracle read the blocker in the session's own row and are not affected. Next: on the Docker fixture, hold a lock from an internal-looking session and from a client, and check whether a waiter ever appears in `cluster_locks` with no `cluster_queries` row; if never, apply the rule in `BuildSessions` with a `CockroachDbActivityTests` case.
- **2026-12-14 · TiDB monitor · lock-wait pairs name the session id without its server (pre-existing, found by the review).** `TiDbActivity.WaitPairs` (`TiDbActivity.cs`, the pairs read after the sessions) carries only `SESSION_ID`, and `SessionsAsync` keys blockers by id alone, so in a cluster a waiter with id 8 on one TiDB server also marks a running session with id 8 on another server as blocked, and `BlockingGraph`'s lookup by id can pick the wrong server's row. The 2026-12-14 change (no blocker on a row read asleep) narrows it but does not fix it. Next: add the instance to the pairs (`CLUSTER_TIDB_TRX.INSTANCE` for the waiter and the blocker) and key blockers by (instance, id); a `TiDbMonitorRulesTests` case with the same id on two servers, then `TiDbClusterTests` in the `tidb-cluster` CI job.
- **2026-12-14 · `Tier2CancellationTests` 1 MB · the "stopped after more than 50 ms" variant is still a load flake.** The fix re-measures the cancel point once when fewer than 3 of 5 runs were still going (runs faster than the uncancelled measurement); the other way this test fails under load, a median stop over 50 ms (entries above), is unchanged. Next: watch the next CI runs on macos-15-intel; if the mysql row fails again, read its "again at … ms" output line.
- **2026-12-14 · `MonitorTests.B10_a_1000_node_tree_builds_within_5ms` fails alone on this machine, at HEAD too (pre-existing).** With the Docker fixture's ten containers running, Release build: p95 9.2–44.5 ms against 5 (median 0.3–0.8 ms), three runs out of three, with and without this change; CI passed it on all four OSes. The 20 runs after one warm-up call likely include tier-0 JIT code. Next: on a quiet machine run it alone; if it still fails, warm up with 30+ calls before measuring.
- **2026-12-14 · .NET gate · run in Release, not Debug.** The dev engine ("Querithm engine", pid 12548) still locks `sidecar/Querithm.Host/bin/Debug`, so `dotnet test sidecar` ran with `-c Release` (8,066 passed, B10 above failed). SQL Server integration tests did not run locally (another project's container holds port 14333); CI's `integration-and-bench` job runs them. Next: CI run on these commits green.

## Engine marks in place of vendor logos and text badges (2026-12-14)

- **2026-12-14 · SQLite security test · `Temp_store_cannot_be_flipped_to_file_and_no_data_spills_outside_app_data` failed once in a full `pnpm test` (flaky, not explained).** It reported `etilqs_df7RfI9bBIobObf` created in `%TEMP%`; the same test passed 3 times in a row run alone (`--filter PentestFileSandboxTests`). The test's `FileSystemWatcher` watches the whole OS temp folder (`sidecar/Querithm.Tests/Security/PentestFileSandboxTests.cs:59`), so an `etilqs_` file from any other SQLite user at that moment (another test class in the same run, or another app on the machine) fails it. The change that saw it touched only UI code. Next: find which writer made the file (run the full suite with the watcher logging the creating test or process); if it is another test in the run, put this test in a non-parallel collection, or match only files SQLite opens for this connection.
- **2026-12-14 · Engine marks · PostgreSQL's new mark (`#336791`) is close in colour to CockroachDB's (`#3a6ea5`) (design decision).** At 10–14 px only the shape tells them apart (hexagon with stepped lines vs rounded square with a node triangle), and CockroachDB runs on the PostgreSQL provider, so users may mix them up. Same kind of concern as the TiDB red item above (UI review nits, 2026-12-09). Next: owner picks whether to move CockroachDB to another hue; check the Explorer and the Switch connection list with both engines side by side.
- **2026-12-14 · Switch connection list / engine marks · a profile with an unknown engine shows the SQL Server mark (pre-existing).** `knownEngine` (`src/engines.ts`) falls back to SQL Server, so a profile from a newer store or a dev-flag engine draws the SQL Server mark named "Microsoft SQL Server" (`src/connections/EngineLogo.tsx:13`) and matches "SQL Server" in the palette search (`src/app/Palette.tsx`). The old `[MS]` badge did the same. Next: draw a neutral "unknown engine" mark with its own name when `isEngine` is false; an `EngineLogo.test.tsx` case.
- **2026-12-14 · Palette · two layout nits in the connection rows (review nits).** With label `shrink:1` and detail `shrink-[1000]` (`src/app/Palette.tsx`) the label still gives a sliver while the detail shows, so in a narrow window its last character can become "…"; and the `gap-2` stays after the detail has shrunk to nothing. Next: if the sliver shows, keep the label at `shrink-0` with a `max-w` instead; check at 600 px window width with a long host.
- **2026-12-14 · Palette · connection search ranks matches in the engine's name at a flat 30 (review nits, owner's call).** In `itemScore` (`src/app/Palette.tsx`), a query word found only in the old badge or engine names (`alsoMatches`) scores 30: above a letters-in-order match of the row's own label (20), and every such row keeps the profile order. So "post" puts a PostgreSQL "Prod - Orders" above "Dev - Pos totals", two-letter starts such as "se" or "te" pull in SQL Server, SQLite and ClickHouse rows while typing, a name containing "pg" ranks above the PostgreSQL rows for "pg", and an old-style "[pg] dev" no longer sorts by label length. Next: decide whether a word must be 3+ characters to count as an engine-name match, or whether engine matches should rank first for a badge-style query; a `Palette.test.tsx` case for the choice.
- **2026-12-14 · Palette · a substring match far into a label scores below a subsequence, or below zero (pre-existing).** `score()` gives `60 - i/10`, so a match starting past index 400 scores under 20 and one past 600 is filtered out (`src/app/Palette.tsx`). Real labels are far shorter. Next: floor the substring score (for example `Math.max(40, …)`); a `Palette.test.tsx` case with a 700-character snippet title.
- **2026-12-14 · Palette · rows are not announced to screen readers (pre-existing).** The palette's rows are plain `div`s with no listbox/option roles and no `aria-activedescendant` on the input (`src/app/Palette.tsx`), so the selected row, with its engine mark's name, is never read out. `EngineLogo` also gives a named mark both `aria-label` and `<title>`, which some screen readers read twice. Next: give the list `role="listbox"`, the rows `role="option"` with `aria-selected`, and the input `aria-activedescendant`; keep only `aria-label` on the mark; check with NVDA.

## Results grid: key and link signs in the header (2026-12-14)

Left open by the change that draws a key / link sign in place of the P / F / PF letters before a header name (ARCHITECTURE "Header marks").

- **2026-12-14 · Results grid · the signs were not seen drawn on a real canvas.** The tests check the stroked path against the `key` / `fk` icons in `src/app/icons.tsx` with a recording canvas (jsdom has none), so nothing yet checks how 1.4 px strokes in a 14 px box look at 100 % and 125 % / 150 % display scale, in the dark and light themes and on a selected header. A design mockup was approved before the change. Next: open a table with a primary key and a foreign key in the app (or `pnpm dev:bridge` + `pnpm dev:web`), look at the headers at 12 px and at the smallest (9 px) and largest grid font; if the key reads too thin, raise the stroke in `drawKeySign` (`src/results/ResultGrid.tsx`).
- **2026-12-14 · Results grid · the sign may step against the name during smooth horizontal scroll (review round 3 nit; the review loop's 3-round cap was reached).** `drawHeaderTitle` (`src/results/ResultGrid.tsx`) puts the sign box at `Math.round(x)` but the name at the fractional `x + lead`, and `smoothScrollX` makes `rect.x` fractional, so the gap between them changes by up to 1 px from frame to frame. Next: during the real-canvas check above, scroll a wide result slowly; if the step shows, draw the signs at the fractional `x` too (or round the name's x as well).
- **2026-12-14 · Results grid · the header signs are drawn heavier than the Explorer's icons, and a few tests copy the formula (review round 3 nits).** `drawKeySign` strokes at size / 10 (2.4 of 24 units); `Icon` uses 1.75 (`src/app/icons.tsx`), so "the same signs" holds for the shape, not the weight. In `ResultGrid.test.tsx`, `SIGN_GAP` / `LEAD` repeat `signGap`'s formula (the 18 px and 62 px cases pin real numbers), and nothing checks the round caps and joins. Next: settle the weight during the real-canvas check and say it in the `drawKeySign` comment; pin `LEAD` at 12 px as a number (16) and assert `lineCap` / `lineJoin`.
- **2026-12-14 · .NET gate · `dotnet test sidecar` did not build for this change.** A running dev engine ("Querithm engine", pid 12548, from `sidecar/Querithm.Host/bin/Debug`) locked the Host's DLLs (MSB3027), the same cause as the .NET gate entry under "Compact density". The change has no .NET code; Vitest passed in full (8,850 tests). Next: with the dev engine stopped, run `dotnet test sidecar`; all pass.
- **2026-12-14 · Results grid · §14 #12 (grid scroll) not measured for this change.** Each key / foreign-key header now strokes one or two paths (about ten path calls and a save / restore per sign) where it drew one letter; headers repaint on horizontal scroll. `pnpm bench -- --ui` needs the SQL Server fixture (see the entries below). Next: with the fixture up on a quiet machine, run `pnpm bench -- --ui`; #12 within 20 % of the previous run.

## Results grid: Compact density (2026-12-14)

Left open by the change that turns the grid's "Row height" into "Density" (Comfortable / Compact), with narrower Compact columns and the sort arrow over the end of the name (ARCHITECTURE §16 "Compact grid density"; review rounds 1–2).

- **2026-12-14 · Results grid · §14 #12 (grid scroll) and #42 (font switch) not measured for this change.** Header drawing changed (one `compactArrow` call per header, a canvas clip on a hovered or sorted Compact header), and bench #42's density step now toggles Comfortable ↔ Compact (was Roomy ↔ Compact), which also refits every column, so its numbers are not comparable with the earlier `bench/results/` runs. `pnpm bench -- --ui` needs the SQL Server fixture, and a running dev engine held the sidecar build. Next: on a quiet machine with the fixture, run `pnpm bench -- --ui`; #12 within 20 % of the previous run, and note #42's new step in its §14 row.
- **2026-12-15 · Results grid / UI smoke · the 25 px row check is skipped.** The "Settings fonts" step ran and passed, but printed `[skip] fonts: no grid with data-q-grid-row on screen`: it runs before any query has drawn a grid, so the rows after Readability "Large" (Comfortable at 14 px, 25 px) are never measured. Next: in `scripts/bench/smoke-ui.mjs` run that check with a result on screen, and make a missing grid an error.
- **2026-12-14 · Results grid (all engines) · Compact: a narrow header has a small select area, and a press on the arrow shows the column selected until release (design trade-off).** In a 28 px Compact column at 12 px, a click selects only in about 5 px (the arrow's hit zone, `compactArrow().hit` in `src/results/ResultGrid.tsx`, and Glide's 5 px resize edges take the rest); Compact columns have no Glide menu, so Glide selects on mousedown and the sort clears it on mouseup. On touch, tapping the right ~13 px sorts with no arrow shown (Comfortable's 30 px slot does the same). Next: ask the owner whether the floor should rise (for example to 36 px) or the hit zone shrink; check by clicking `id` in a Compact grid.
- **2026-12-14 · Results grid · Compact: a name drawn wider than its counted advances is always cut (nit).** A Compact header keeps only 1 px past the name's counted advances (`labelWidth`), so an emoji or a fallback CJK / bold face that draws wider than two advances is shown with "…" all the time; Comfortable's 30 px slot hides that overrun except on hover. Next: measure the header name with `measureText` once per column at fit time when it is not all Latin; a `ResultGrid.test.tsx` case with an emoji name.
- **2026-12-14 · Results grid · Comfortable: a right-to-left column name disappears on hover or while sorted (pre-existing).** Glide puts the menu box on the left for an RTL title (`getHeaderMenuBounds`), so `end: menuBounds.x` equals the header's left edge and `drawHeaderTitle` has no room; the sort click is then the left 30 px while `labelWidth` keeps the slot on the right. Compact is not affected (its arrow and hit zone are always on the right). Next: in Comfortable, stop the title at the right-side slot whatever the direction, or turn the menu off and hit-test like Compact; a `ResultGrid.test.tsx` case with a Hebrew name.
- **2026-12-14 · Results grid · no test keeps the Compact sort click off in Comfortable (review round 3 nit; the review loop's 3-round cap was reached).** `onHeaderClicked` (`src/results/ResultGrid.tsx`) sorts on a click right of `compactArrow().hit` only under `gf.metrics.compact`; nothing fails if that guard is dropped. Next: a `ResultGrid.test.tsx` "compact density" case that clicks at the right edge under Comfortable metrics and expects the column selected and no sort.
- **2026-12-14 · Results grid · Comfortable: a fitted 48 px column jumps to 50 px on the first resize drag (pre-existing).** `MIN_WIDTH` is 48 but Glide's `minColumnWidth` default is 50, and `ResultGrid.tsx` passes it only under Compact (28). Next: pass `minColumnWidth={minWidth(gf.metrics)}` for both densities; a test that `P().minColumnWidth` is 48 under Comfortable.
- **2026-12-14 · Vitest gate · 21 UI tests timed out or missed timing budgets in one full run while a review agent ran.** Timeouts in `Dialogs`, `ProfileEditor.oracle`, `pentest.shell-keyring`, `profileEditor.ssh-paste`, `profileEditor.tls-recovery`, `FontSettingsPage`, `SettingsDialog`, `contrast`, `messageLog`, `lexer` M4 and `monitor/model` M8, and `perf.test.ts` #4 / #4b medians over budget. Run again alone right after, all 11 files passed except `lexer` M4 (5.5 s, timed out once more while a review agent ran), which then passed alone (68/68); `perf.test.ts` alone passed 13/13. Same pattern as the entry under "Release notes for the next version". Next: see that entry; re-run the full suite on a quiet machine.
- **2026-12-14 · .NET gate · `dotnet test sidecar` not run in its normal output folder.** A running dev engine (`Querithm engine`, from `sidecar/Querithm.Host/bin/Debug`) locked the Host build, so the suite ran with `--artifacts-path` in a scratch folder: 8,022 passed, 580 skipped, 23 failed. All 23 locate repo files or the built host relative to the default `bin` layout (`SidecarProcessTests` "the host project builds with the tests: …scratchpad\Querithm.Host\bin\…", `FixtureSecretTests`, `WebviewBoundarySecurityTests`, `CrossLanguageFrameTests` golden frames, …). This change has no .NET code. Next: with the dev engine stopped, run `dotnet test sidecar`; all pass.

## Results grid: NULL chip padding (2026-12-14)

Left open by the change that sizes the NULL chip from the word itself and fits columns to the whole chip (review rounds 2 and 3; the review loop's 3-round cap was reached).

- **2026-12-14 · Results grid (all engines) · a text column whose first NULL comes after row 200 shows italic NULL (pre-existing design).** A text column's width is sampled once, from the first 200 rows (`WIDTH_SAMPLE`, `sampleColumn` in `src/results/ResultGrid.tsx`), and later batches skip text columns. So a narrow column (for example 'Y' / 'N' flags) whose NULLs start later stays at 48 px, and those NULLs fall back to the italic NULL instead of the chip. What does grow for the chip: number columns (every batch, float sliced scans), SQLite dynamic columns once they count as numbers, and NULLs written into a number column's staged edit or new-row value. Next: decide whether later batches should only check a text column for its first NULL (the Arrow null count per batch is free) and grow it once; add a `ResultGrid.test.tsx` "NULL chip" case with the NULL at row 300.
- **2026-12-14 · Results grid (all engines) · NULLs staged in a text column, or left empty in a new row, don't widen the column (pre-existing).** `growForStaged` (`src/results/ResultGrid.tsx`) reads only number columns (`byOrdinal` is built from `a.num`), and only the values written into `staging.inserted[i].values`. "+ Row" / Alt+Insert (`staging.addRow()` with no values) and a paste that fills only some columns leave the other nullable, no-default columns empty, and `staging.cell()` shows them as NULL. So in a narrow column (48 px; the chip needs 57 px at the default font) those NULLs show the italic NULL, not the chip. Next: in `growForStaged`, count every inserted row's nullable, no-default, not-generated columns without a value, and include text columns (growth only, like number columns); add `ResultGrid.test.tsx` "NULL chip" cases for `staging.addRow()` on an int column and a NULL set in a 'Y'/'N' text column.
- **2026-12-14 · Results grid · the fitted width assumes "NULL" is four "0" advances (nit).** `fitWidth` reserves `ceil(4 × advance + 0.02)` for the word, while `drawNullChip` measures the real word. In a font accepted as monospace (`isMonospace` in `src/theme/fonts.ts` compares only "iiiii" and "WWWWW") whose "NULL" is wider than four "0"s, a fitted column is a few px short and shows the italic NULL. Next: store the measured "NULL" width with the grid metrics (`measureAdvances`) and use it in `fitWidth`; a `ResultGrid.test.tsx` case with a word wider than four advances.
- **2026-12-14 · Results grid · §14 #12 (grid scroll) not measured for this change.** The change draws each NULL cell on the scroll path (one Map lookup per NULL cell, where it was `latin()` plus a Map lookup), so `pnpm bench -- --ui` was due. Both runs stopped before any grid metric: #1 cold start measured 8,052 ms and then 3,202 ms (baseline 1,090 ms), then "Runtime.callFunctionOn timed out". The changed code is not loaded at start (`ResultGrid` and `SettingsDialog` are their own chunks), so the failure is this machine's state (Docker fixture and builds running). Both invalid results files were deleted so they don't become the next baseline. Next: run `pnpm bench -- --ui` with the Docker fixture stopped; confirm #1 is back near 1,090 ms and #12 is within 20 % of the previous run.
- **2026-12-14 · Settings › Fonts · the preview's NULL chip is drawn 1 px smaller than the grid's (pre-existing).** `src/settings/FontPreview.tsx` uses `g.font - 1` for the chip word, while the grid uses the cell font. The padding now matches (5 px + border = 6). Next: use `g.font` in the preview and check it in the Font settings page.

## New logo (2026-12-10)

- **2026-12-10 · Start screen · the "ready" step is mostly cut off (pre-existing timing).** `splashStage(4)` is followed only by `getAppInfo()` before `hideSplash()` (`src/app/App.tsx`), which fades in 160 ms; the tail's 0.45 s step-out (`public/boot-splash.css`, stage 4) is mostly hidden, and its glow and the mark's settle start after 0.3 s, so they are never seen. The old pulse's draw and glow had the same timing. Next: decide whether stage 4 should stay on screen about 0.5 s before the fade (costs start time, §14 #1) or drop the glow and settle; verify by recording the start screen.
- **2026-12-10 · Results grid · Go to column's flash ignores the app's "Reduce visual effects" (found in the 0.1.9 notes review).** The band stops pulsing only for the system's `prefers-reduced-motion` (`src/theme/tokens.css` ~1857); Settings › Appearance › "Reduce visual effects" (`src/settings/registry.ts` ~118) says it turns off animations, but the flash still pulses. Next: key the flash's reduced variant on that setting too; verify with a `columnFlash.test.ts` case.
- **2026-12-10 · Start screen · the reduced-motion test lists its selectors by hand.** `scripts/__tests__/startScreen.test.ts` ("stops every animation under reduced motion") would not notice a newly animated class. Next: collect every class whose rule sets `animation` / `transition` / `transform` outside the media block and check each is covered.
- **2026-12-10 · Download site (querithm-releases) · two cosmetic leftovers.** The primary button's gradient still ends in the old logo's indigo `#4f46e5` (`style.css`), and the site's SVG favicon is the full drawing, soft at 16 px, where the app uses `docs/brand/querithm-mark-16.svg` (`favicon.ico` is already the pixel-fit one). Next: ask the owner whether the site's accent should follow the new blues; point `<link rel="icon" type="image/svg+xml">` at a 16 px-grid SVG.

## Grid edit: one Prod dialog and the fill handle (2026-12-10)

Left open by the change that makes the grid's SQL review the Production confirmation and adds the fill handle (review round 1).

- **2026-12-10 · Results grid (all engines) · the UI smoke test covers neither change.** `scripts/bench/smoke-ui.mjs` edits a grid on CockroachDB and TiDB, but never on a Prod profile and never drags the fill handle, which CLAUDE.md §5.2 asks for when a critical workflow changes. Vitest covers both (`gridEdit.test.ts` "Prod: the review is the production confirmation", `ResultGrid.test.tsx` "fill handle"; the service side is in `Security/ProdConfirmationsSettingTests`). Next: add a step that stages an edit on a Prod-tagged profile, checks that exactly one dialog opens (red, with the target) and that the value reads back after "Write to PROD"; add a second step that drags the fill handle (the square at the selection's corner on the canvas) two rows down and checks "2 changed"; run `node scripts/bench/smoke-ui.mjs out/`.
- **2026-12-10 · Results grid (all engines) · conflict Overwrite on Prod is confirmed without the SQL (pre-existing).** After "Overwrite with my values", `applyOnce(..., force = true)` in `src/results/gridEdit.ts` skips the review, so the overwrite, whose WHERE differs from the reviewed one, is confirmed only by the target-only guard dialog. Next: decide whether the forced patch should be reviewed too (that review would be its one confirmation); a `gridEdit.test.ts` case for the chosen flow.
- **2026-12-10 · Results grid · small fill-handle rough edges (nits).** A refused fill (rows still loading, or over 100,000 cells) still leaves the selection widened over the dragged area: Glide sets it after `onFillPattern` (`data-editor.js` `onMouseUp`). A fill that meets both locked cells and shortened sources shows two toasts, one from `stage` and one "Not filled: …" (`src/results/ResultGrid.tsx` `onFillPattern`). Next: restore the pattern selection on a refusal, and fold the lock count into the one "Not filled" toast; extend the `ResultGrid.test.tsx` "fill handle" cases.
- **2026-12-10 · Results grid · a sideways fill can copy DEFAULT into a column that has none (nit, review round 3).** On a new row, a column with a default shows DEFAULT; dragged right over a nullable column without a default, that column is staged as DEFAULT too, which validation accepts and the server stores as NULL while the cell reads "DEFAULT" (`src/results/ResultGrid.tsx` `onFillPattern`). Next: skip (and count in the "Not filled" toast) a DEFAULT source whose target column has neither `hasDefault` nor `generated`; a `ResultGrid.test.tsx` "fill handle" case.
- **2026-12-10 · Bench / test gate (SQLite, all engines' Docker fixture up) · timings off the baseline on unchanged code.** `pnpm bench -- --sqlite` flags #9.sqlite (20.5 → 40–47 ms), #22.sqlite (745 → 967–1,168 ms), #22b.sqlite (853 → 1,548–1,663 ms) and sometimes #23.sqlite against the 2026-12-09 quiet run, and the original code without this change shows the same numbers back to back (#9 44.1 ms, #22 967 ms, #22b 1,565 ms), so they come from this machine's state (about 14 fixture containers running), not from the change; its own metric #20.sqlite was 4.74 ms before and 4.62 ms after. In full `pnpm test` runs the wall-clock tests `perf.test.ts` (#4, #4b), `lexer.test.ts` M4, `MonitorTests.B10` and `CompletionCacheTimingTests` missed by small margins, and each passed when run alone. On 2026-12-14 `semanticProviderPerf.test.ts` ("a 60-line viewport of a ~12,000-line procedure: an edited file") did the same: 16.8 ms against 12 ms in one full run, then passed twice alone and in the next full Vitest run. Next: re-run `pnpm bench -- --sqlite` and `pnpm test` with the Docker fixture stopped, and confirm these metrics return to the baseline.
- **2026-12-10 · Results grid · the fill limit is not measured.** `MAX_FILL_CELLS` (100,000, `src/results/fill.ts`) is a safety limit chosen without a measurement: a fill that large stages synchronously on the UI thread (`copyable`, then one `setCells` with its lock checks, validation and undo snapshot). There is no §14 row for it. Next: time a 100,000-cell fill on the §14 fixture in the browser Performance panel (or a Vitest timing on `GridStaging.setCells`), add a §14 row with the target, and lower the limit if one fill blocks the UI for longer than the target.

## Results grid: whole header names and the Go to column band (2026-12-10)

Left open by the change that sizes headers to their whole name and marks where Go to column lands (review round 1).

- **2026-12-10 · Results grid (all engines) · a column wider than 500 px snaps to 500 when the user starts resizing it.**
  Glide's `maxColumnWidth` defaults to 500 and `ResultGrid.tsx` passes none, so a 64-character name at a grid font of
  about 15 px or more (and a very wide number column, pre-existing) jumps narrower on the first drag. Next: pass
  `maxColumnWidth` at least the widest fitted width, and test a drag on a 64-character name at a 16 px grid font.
- **2026-12-10 · Results grid (all engines) · Go to column on a set with no rows (or a filter that hides them all) does
  not scroll (pre-existing).** Glide's `scrollTo` reads `getBounds(col, 0)`, undefined when there is no row 0, and
  returns; the band then stays hidden while the column is off screen. Next: scroll by the summed column offsets
  (`columnOffsets`) when `totalRows` is 0, with a `ResultGrid.test.tsx` case on an empty 40-column set.
- **2026-12-10 · Results grid · the band does not follow a panel resize during its 1.6 s** (`src/results/columnFlash.ts`
  is moved only on scroll). Low. Next: reposition from the grid's existing ResizeObserver while a band shows.
- **2026-12-10 · Results grid · a right-to-left column name (Hebrew, Arabic) draws no title when sorted or hovered
  (pre-existing).** Glide puts the menu slot on the left for such a title (`getHeaderMenuBounds`), so `drawHeader`'s
  `end: menuBounds.x` leaves no room and `fitMiddle` returns "". Next: take the slot from the side Glide drew it on,
  with a `ResultGrid.test.tsx` case drawing a sorted Hebrew-named header.
- **2026-12-10 · Results grid · some emoji in a column name count one advance where they draw two (pre-existing).**
  `advances` (`src/results/ResultGrid.tsx`) counts BMP emoji outside its ranges (U+2B50 ⭐, U+231A ⌚, U+23E9–23F3,
  U+2B1B/2B1C) as one, so a name like "is_⭐" is fitted one advance short and cut to "…" on a sorted or hovered
  header. Next: count Emoji_Presentation code points as two (a code-point table, no regex), with an `advances` case.
- **2026-12-10 · Results grid · `pnpm bench` not run for this change.** It touches two §14 paths lightly: the scroll
  handler (`onVisibleRegionChanged` now also calls `placeFlash`, which returns at once when no band shows) and the
  first-batch width fit (`fitWidth` arithmetic, §14 #40). Not measured. Next: `pnpm bench -- --ui` with the SQL Server
  fixture up (grid scroll #12 and execute → first batch #11), compared with the last `bench/results/` run (≤ 20 %).
- **2026-12-10 · Results grid · the Go to column band (z-30, last in the body) paints over the auto-hide Explorer
  flyout (also z-30, earlier) and Glide's search box for its 1.6 s.** Cosmetic, `pointer-events: none`. Next: mount the
  band in the grid's own stacking context, or stop it when the flyout or search opens; check by eye in the app.

## QA of v0.1.8 → dev (2026-12-09)

Found by the multi-agent QA of everything since v0.1.8 and judged real, but not fixed in that change (out of scope, a
design decision, or needs a server or platform this machine lacks). The report with the fixed findings
(`docs/AuditReport/2026-12-09-qa-v0.1.8-to-dev.md`) was removed 2026-12-15; it is in git history.

- **2026-12-09 · CockroachDB · a three-part name in another database counts as the current database's object.**
  `PgReferenceFinder` takes `chain[^2]` as the schema and ignores the database part, so find usages / rename of
  `public.t` hits `otherdb.public.t`, and `CockroachDbSchemaCompare.WithReferences` adds a false dependency. `RefContext`
  carries no current database. Next: add the session's database to `RefContext` and give a hit whose database part
  differs no confidence (or Possible), with a `CockroachDbTests` case `SELECT x.a FROM otherdb.public.t AS x`.
- **2026-12-09 · MySQL, TiDB (compare) · TIME values parsed with `TimeSpan.TryParse` (pre-existing).**
  `KeyComparers.cs` (the `Time` key and value paths): "24:00:00" reads as 24 days, "100:30:00" and 9 fractional digits
  fail, "100:00:00" vs "100:00:00.0" compare different. Next: a token reader for `[-]H+:MM:SS[.F…]` to ticks, with cases
  for TIME ≥ 24 h as key and value in `DataCompareTests`.
- **2026-12-09 · SQLite, DuckDB, MySQL, ClickHouse · hashed object ids collide through the 0x1F separator.** FNV-1a
  with byte 0x1F between parts (`MySqlCatalog.cs` 19-28, `SqliteMetadata`, `DuckDbMetadata.cs:80`,
  `ClickHouseMetadata.cs:22`): `Hash("a\u001F","b") == Hash("a","\u001Fb")`. Low (names with U+001F). Next: length-prefix
  each part, with a test of that pair; note it changes every hashed id again (see the bound-object entry below).
- **2026-12-09 · TiDB, CockroachDB · Cancel through SSH on macOS breaks the connection.** The forward admits only
  ticketed connections where peer ownership cannot be read (`SshTunnelManager.Admit`, `PeerOwnership` null on macOS);
  TiDB's KILL side connection (`TiDbProvider.SendKill`) and Npgsql's cancel request are refused, the driver's fallback
  closes the connection and the open transaction is lost. ClickHouse refuses SSH on macOS for this reason. Next (owner
  decision): refuse SSH on macOS for these engines with the reason, or ticket side connections; test with a forward that
  has no peer ownership.
- **2026-12-09 · TiDB · PROCESS granted through a role reads as missing in the activity monitor.**
  `TiDbActivity.cs:83` / `:164` check `USER_PRIVILEGES` for the user only, so the lock panes are switched off and the
  blocking banner asks for PROCESS although the server allows the reads. Next: probe by reading
  (`SELECT 1 FROM information_schema.DATA_LOCK_WAITS LIMIT 0`, catch 1227/1142), with a `TiDbMonitorTests` integration
  case granting PROCESS through a default role.
- **2026-12-09 · TiDB · a stop meant for a cancelled metadata read can stop the tab's next run.** Pinned reads take no
  `ExecLock` (`ObjectService.cs:45-50`); the `DriverToken` stop is `KILL QUERY <connection id>` sent from a background
  task (`DriverToken.cs:46-55`), and a run started in that window is killed with 1317. Next: a run waits for the
  connection's pending stops (or pinned reads take `ExecLock` where `CancelsOnlyThroughProvider`), with a
  `CancelRecoveryTests` case.
- **2026-12-09 · TiDB · Cancel during the grid save's BEGIN or SAVEPOINT can cost the open transaction.**
  `DataEditorService.cs:227/244/250` use `DriverScope(stopThroughProvider: false)` and set `CurrentCommand` only for row
  statements, so only MySqlConnector's own cancel (which breaks a TiDB connection) ends a stalled SAVEPOINT. Next: route
  those statements through the provider stop, with a fake that blocks in `SavepointAsync`.
- **2026-12-09 · CockroachDB · the bounded COPY abort can leave the tab busy if both bounds pass.** After
  `PostgresImport.cs:299-309`'s limits, `Pool.DiscardAsync` (`Pool.cs:300`) awaits `conn.Db.DisposeAsync()` with no
  limit, so `ExecLock` is never released if that close blocks. Next: bound that dispose, with an import-loader fake that
  never answers.
- **2026-12-09 · SQL Server (SSH) · a second open attempt can hide a tunnel bypass; an unobserved task error.**
  `SqlServerProvider.cs:344` takes `TunnelForward.Before` once for both attempts, so the first, abandoned dial's port
  counts for the second; the `ContinueWith` at `:465` never observes the open's error. Next: snapshot per attempt and
  observe the task, with a `TunnelForward.ListSeam` two-attempt case.
- **2026-12-09 · Linux (SSH) · IPv4-mapped loopback may not count as on the forward (unverified).**
  `TunnelForward.OnForward` (`TunnelForward.cs:24-30`) filters with `IPAddress.IsLoopback`; a dual-mode socket shows as
  `::ffff:127.0.0.1` in `/proc/net/tcp6`. CI's Linux SSH tests pass, so it may not occur. Next: a Linux test with a
  dual-mode socket; if it fails, compare after `MapToIPv4()`.
- **2026-12-09 · ClickHouse, TiDB · statements still not flagged that CockroachDB-like engines might flag.** Fixed:
  BACKUP / RESTORE / INSERT INTO FUNCTION (ClickHouse), BACKUP / SET CONFIG (TiDB). Not flagged: ClickHouse
  `OPTIMIZE … FINAL` (without DEDUPLICATE), `GRANT` / `REVOKE`; TiDB `SET GLOBAL` (as on MySQL). Next (owner decision):
  whether these need a confirmation; if so, rules in `ClickHouseLanguageService.Statement` / `TiDbLanguageService.TiDbFindings`
  with `…SecurityTests` cases.
- **2026-12-09 · UI · test gaps and nits from the UI review.** (1) `largeSchema.ts:5` `LARGE_SCHEMA_ENGINES` and the 458 KB
  typing tests in `perf.test.ts:191` leave out ClickHouse (exact name folding) and CockroachDB: add them and check the §14
  #4b 5 ms limit. (2) `profileEditor.ssh-paste.test.tsx` / `secrets.flow.test.tsx`: after a timeout the next tests fail with
  extra mock calls; reset mocks in `afterEach`. (3) `EngineLogo.tsx` TiDB mark is red (`#d9383a`), close to SQL Server's and
  to the Prod / error colour (design decision). (4) `monaco.ts` `editorFaces()` preloads from settings, not the start
  cache (`shownFonts`), and only the regular weight: one wasted font load on a cold start. Next: each with its test.
- **2026-12-09 · Oracle · a cancel during the read-only probe's SET TRANSACTION (pre-existing).** The QA fix bounds the
  probe's ROLLBACK by the cleanup limit, so a cancel after SET TRANSACTION returns no longer leaves the probe's
  transaction open (`OracleTransactions.ReadOnlyStillOpenAsync`). If the token fires while SET TRANSACTION runs and the
  driver throws after the server accepted it, the probe's transaction still stays open; a ROLLBACK there could end the
  user's own transaction when the server refused it, so it is not sent blindly. Next: on that cancel, mark the state
  Unknown and re-read it (V$TRANSACTION for the session) before any ROLLBACK, with an integration case.
- **2026-12-09 · Compare · text with an offset at the very ends of the date range.** `KeyComparers.TryDateTime` now reads
  "Z" / offset text as UTC; .NET wraps "0001-01-01T00:00:00+06:00" into the same day (a day off) and refuses
  "9999-12-31T23:00:00-06:00" (the compare stops with "not a date/time"). Found by review round 3 of the QA, nit. Next:
  read such text through `TryInstantTicks` (label minus offset, no `DateTime` range), with both cases in `DataCompareTests`.
- **2026-12-09 · CockroachDB · an unclosed `[` holds the rest of the statement in the editor.** The splitter now keeps a
  `[ … ]` source whole (`PgSplitter.Split`, cockroach mode), so while the user types `SELECT a[` with no ';' after it, the
  statements below read as one until the bracket closes: completion scope and folding see one statement there. Execution
  is not at risk (the server refuses that text; ';' still splits at any depth). Found by review round 4 of the QA, nit.
  Next: end an unclosed bracket's hold at a line that starts with a statement keyword, with a `CockroachDbTests` case.
- **2026-12-09 · CockroachDB · `ARRAY[update = set]` asks for a confirmation.** A bracket whose first word is UPDATE and
  that holds SET at its own level (`CockroachDbLanguageService.UpdateSetFollows`) is read as a statement, so an array of
  columns named `update` and `set` joined by an operator gets `updateWithoutWhere` (an extra prompt, never a bypass).
  Found by review round 5 of the QA, nit. Next: require SET right after a table reference (name, alias, `@{…}`, `[n AS t]`),
  with `SELECT ARRAY[update = set] FROM …` in `CockroachDbTests.Array_literals_and_subscripts_are_no_findings`.
- **2026-12-09 · TiDB, CockroachDB · no data compare cancel integration case.** `DataCompareCancelIntegrationTests`
  covers SQL Server, PostgreSQL, MySQL and Oracle; TiDB and CockroachDB compare through the MySQL and PostgreSQL code but
  their cancel path is not run against a server. Found by the review of the CI fixture fixes (pre-existing). Next: a case
  each with a long generated source (TiDB: a cross join of `information_schema.COLUMNS`; CockroachDB:
  `generate_series`), run with `QUERITHM_IT=1` on the fixture.
- **2026-12-10 · Tests (TiDB cluster, compare cancel) · nits from the review of the CI fixture fixes.** (1)
  `TiDbClusterTests.BothSignInAsync`: a failing reopen or `FLUSH PRIVILEGES` ends the test at once instead of retrying to
  the deadline; catch `MySqlException` there and keep looping. (2) Its 90 s deadline and the 10 s done-event wait in
  `DataCompareCancelIntegrationTests` are not scaled with `TestTime.Of`. (3) When the done event is not seen in 10 s the
  message says "without an error"; say "done event not seen" instead. (4) `Cancel_through_querithm_…_past_two_to_the_31`
  uses only the first server but now also waits for the second. CI run 48463164896's `tidb-cluster` job passed with the
  helper. Next: the four edits, then `QUERITHM_IT=1 QUERITHM_IT_TIDB_CLUSTER=1 dotnet test sidecar --filter TiDbClusterTests`
  on the cluster fixture.
- **2026-12-09 · Gate · local runs during the QA.** `CompletionCacheTimingTests.Declarations_past_the_cache_budget_keep_most_of_their_parses`
  (median 385.6 ms) failed alone on the loaded machine, and in CI run 48278871621 on `macos-15` (median 349.8 ms against
  300 ms; that runner took 6 min for the suite against Linux's 3, and the earlier runs passed it). It is a T-SQL completion
  budget this QA does not touch; its limit was not raised. The PostgreSQL socket-host cases of `PentestConnStrInjectionTests`
  failed as already listed under 2026-12-07 below (CI's Windows runner passed them). Next: the cache test on a quiet
  machine; if `macos-15` keeps missing it, profile the declaration parse there before deciding on a per-runner time scale.

## Completion and metadata

- **2026-12-14 · All engines · column suggestions and Enter: what is left after slices 1, 2 and "primary key
  first".** Slices 1 and 2 are built (ARCHITECTURE §9 "Monaco wiring"); the rest
  is in [completion-phase2.md](plans/completion-phase2.md#column-suggestions-what-is-left). (1) The new smoke-ui
  checks (`scripts/bench/smoke-ui.mjs`, after "04b-completion-details": WHERE + space opens a list, Enter starts a new
  line, Tab accepts the key, Ctrl+Space + Enter accepts; no focused row after `o.`, the key first) were written but not
  run: Docker was not running. Next: `node scripts/bench/smoke-ui.mjs out/` with the SQL Server fixture. (2) §14 #4b
  read 13–56 ms p95 with the change and 13–18 ms at HEAD in the same session (the machine's slow mode; 2.64 ms in one
  quiet run): no regression shown, none measured either. Next: `dotnet build-server shutdown`, then alternate HEAD and
  new `pnpm bench -- --tier1` on a quiet machine. (3) A space at an expression start now sends a `lang.complete`
  request (120 ms debounce) where none went before; the count is not measured. Next: count `lang.complete`
  requests per 1,000 typed characters of a recorded script in `pnpm bench`, as a new §14 row. (4) A column only tier 2 lists (a table the snapshot does not hold yet) is not ordered key first:
  the contract's `CompletionItem` has no key flag (`providers.ts` tier-2 merge, group 4). (5) Release notes for the
  next version need, under Editor: "The column list now opens by itself after WHERE, AND, OR, ON, ORDER BY, GROUP BY
  and in the select list." / "Enter now always starts a new line while a suggestion list is open by itself. Press Tab
  to take the top suggestion, or the arrow keys to pick one." (changes a habit: its own line) / "Primary key columns
  are listed first." (6) Slices C3–C6 of completion-phase2.md. (7) Review round 2 nits, left as they are (harmless for Enter, but Tab
  now accepts the top row there): `src/editor/completion/expressionStart.ts` opens a list after MERGE `WHEN MATCHED
  THEN `, statement-level `IF … THEN ` / `ELSE `, PostgreSQL `SELECT DISTINCT ON ` (a `(` comes next) and T-SQL
  `DECLARE @x int = ` (the scanner reads clause `select`; the top row is `@x` itself); on a tab whose schema is loading
  or disconnected, a space at an expression start opens a list whose top row is the status row, so Tab inserts nothing;
  `SELECT ` + Tab inserts the top function where Tab indented before. Next: tell THEN / ELSE inside a CASE from the
  statement-level ones on the tokens, skip `DISTINCT ON`, treat a DECLARE default as no expression list, and keep the
  status row out of the Tab rule (a context key set by the provider). (8) Pre-existing: the tier-1 scanner reads the
  clause after DuckDB `QUALIFY`, ClickHouse `PREWHERE` and Oracle `START WITH` / `CONNECT BY` as `from`, so a space
  there opens the table list, not the columns (`expressionStart.ts` handles the words, the provider never reaches it;
  `providers.test.ts` "dialect words on the tokens"). Next: clause detection for those words in
  `src/editor/completion/scanner.ts`, with a case per dialect through `provideCompletionItems`. (9) Review round 3 nits
  (round cap reached, left as they are): `expressionStart.ts` also opens a list after `OVER ( `, `ROWS BETWEEN `, a
  FOREIGN KEY's `REFERENCES u(b) ON ` and PostgreSQL `ON CONFLICT ( ` (a keyword comes next), and opens none after MySQL
  `&&` / `:=`, Oracle `^=`, T-SQL `!<` / `!>` / `+=`, `TOP (@n) ` and `SELECT ALL `; `complete.ts` finalize sets `exact`
  from the shortest match string, not the one that matched (`WHERE or|` with an alias `ord` and a column `No` ranks
  `ord.No` above the key); `providers.ts` `TAB_ACCEPTS_TOP_ROW.when` spells the context keys out instead of using
  `SUGGEST_VISIBLE_KEY` / `SUGGEST_FOCUSED_KEY`; the smoke-ui "AND + Ctrl+Space + Enter" step tests Ctrl+Space focusing
  a row of the open auto list (Monaco's `focusSuggestion`), not a fresh Ctrl+Space list. Next: fix with a test each.

- **2026-12-14 · All engines · a list already open is never refreshed from code (pre-existing).** Found by the review
  of the column-suggestions change. `refreshSuggest` (`src/editor/providers.ts`) triggers
  `editor.action.triggerSuggest`, whose precondition includes `!suggestWidgetVisible` (Monaco 0.52.2
  `suggestController.js` TriggerSuggestAction; `editor.trigger` checks it, `common/editorAction.js`). So "a schema or a
  late tier-2 answer refreshes the open list" does nothing in the real editor; the list updates only on the next
  keystroke (`incomplete: true`). The provider tests pass only because `fakeMonaco.ts` records the trigger without the
  precondition. Next: hide then re-trigger (`hideSuggestWidget` + triggerSuggest), or the suggest controller's own
  `triggerSuggest(undefined, true)` through `monacoInternals.ts`, keeping the "user moved the selection" guard; verify in
  `smoke-ui.mjs` by opening a list on a tab whose schema is still loading and waiting for the table rows.
- **2026-12-14 · Gate · timing tests under load during the column-suggestions gate.** A full `pnpm test` run:
  `lexer.test.ts` "M4: a large text no longer typed in …" timed out at 5 s (passed alone, 68/68); `dotnet test sidecar`:
  `Tier2CancellationTests.A_cancelled_request_on_a_1_mb_document_ends_within_50_ms(pg)` and
  `CompletionCacheTimingTests.Declarations_past_the_cache_budget_keep_most_of_their_parses` (median 438 ms), both listed
  above as known load flakes; no sidecar code changed. Rerun alone: Tier2CancellationTests passed; the
  CompletionCacheTimingTests one failed again (median 363.9 ms against 300; it fails at HEAD too, entry above). Next:
  rerun on a quiet machine.
- **2026-12-14 · All engines (UI) · the longer engine lists are not looked at in a browser.** With CockroachDB, TiDB and ClickHouse exposed, the Connect to a database dialog's "Connect to a server…" card (`ConnectDialog.tsx:648`) names seven engines and may wrap to about three lines beside the one-line file card; the welcome tagline and the empty Explorer text grew too. Vitest checks the text only. Next: look at the default `smoke-ui.mjs` run's screenshots and its layout audit (CI runs it; locally SQL Server's port 14333 was held by another container) and shorten the card text if it crowds.
- **2026-12-14 · TiDB, ClickHouse, CockroachDB · review nits left from the exposure (round cap).** (1) `ConnectionStringPasteMatrixTests` registers only the six older providers, so the paste matrix does not rank against TiDB, ClickHouse and CockroachDB (only `EngineRegistryTests.The_shipped_build_reads_pasted_strings_for_the_engine_they_name` does); add them and to `EveryBasis`. (2) `PostgresProvider.AcceptsCockroachDb` is switched only through the Docker integration test; a unit case needs a fake connection. (3) Pre-existing: a refused open during a schema compare comes back with the code `compareUnsupported` (`SchemaCompareService.cs:73`), the message itself is right. (4) Comments and docs that still call the three engines hidden: `ci.yml:130`, `compose.yml:90,143,229`, `Directory.Packages.props:33`, test headers (`TiDbTests.cs:10`, `CockroachDbTests.cs:17`, `ClickHouseSecurityTests.cs:17`, `TiDbIntegrationTests.cs:19`), `clickhouseLanguage.ts:1`, `languages.ts:736`, ARCHITECTURE §14 rows 11cold.tidb / 3.clickhouse / 11b.crdb and the §16 "Product description" row's quoted text. Next: one cleanup commit, `pnpm test`.

- **2026-12-09 · SQLite, DuckDB (and every engine whose definition lookup takes an id) · a tab bound to an object keeps
  its id across an upgrade.** Found by the review of the 53-bit object id fix (pre-existing). A query tab saved before
  the upgrade restores its `boundObject.objectId` (`src/app/persistence.ts` 286/342); hashed ids all changed, so on
  SQLite and DuckDB `meta.definition` by that id finds nothing (`SqliteMetadata.GetDefinitionAsync`,
  `DuckDbMetadata.GetDefinitionAsync`), Apply takes it for a new object and skips the "server definition changed" check,
  and keeps the stale id (`src/app/actions.ts` ~1503/1529). Before the fix the check never worked on those engines (every
  id was rounded); new tabs are now fine. `ObjectService.DefinitionAsync` also caches under any id the webview sends, so
  old ids leave harmless `definition_cache` rows until a full refresh. Next: refresh the bound id from the snapshot by
  schema and name on restore (or fall back to schema + name when the id misses), with an `actions.test.ts` case.

- **2026-12-08 · All engines · suggest details pane open by default: what is left.** (1) Its render cost is measured
  by a scratch script only ([ARCHITECTURE.md](ARCHITECTURE.md) §14 #4e: +5–6 ms median per arrow move, +2–6 ms per
  keystroke while the list is open), with no target and no `pnpm bench` metric. Next: a UI bench metric (the same
  keydown → next frame, pane on vs off) and a target; if it misses, profile the details render in the Performance panel
  (marked + DOM for a 15-row table). (2) Screen readers: with the pane open, Monaco's list item label
  (`suggestWidget.js` `getAriaLabel`) appends the focused item's raw documentation, so a table reads as
  "| Column | Type | Nullability | |:---|…"; before, only after Ctrl+Space. Users can turn the setting off. Next: a
  plain-text documentation for the aria label (e.g. when Monaco's `accessibilitySupport` is on, give the item a short
  text doc), tested in `providers.test.ts`. (3) `pnpm bench -- --tier1` ran on a busy machine: #4b read 118.8 / 28.9 ms
  once, then an A/B of three alternating rounds gave HEAD 7.40–9.97 ms and the change 7.92–8.57 ms (no difference; the
  baseline is 3.48 ms); those result files were kept out of `bench/results/`. Next: re-run `pnpm bench -- --tier1` on a
  quiet machine; #4b must stay within 20 % of 3.48 ms. (4) Column hover is tested on SQL Server and PostgreSQL only (the
  code is shared; completion's column table is tested on every engine). Next: a hover case per engine in
  `providers.test.ts`. (5) Turning the setting off on the Settings page writes Monaco's storage only: a suggest list
  already open keeps its pane until the next list (found by the review, nit; `editors.ts` `bindDetailsOnce`). Next: hide
  it through the open editor's `toggleSuggestionDetails` when `suggestWidgetVisible`, with an `editors.test.ts` case.
  (6) Gate runs that day, on a machine about 2× slower than the morning's bench: `Tier2CancellationTests.A_cancelled_request_on_a_1_mb_document_ends_within_50_ms`
  failed in the full run (pg) and again alone (mysql) — the varying-engine flake listed under "Verification not yet run";
  `webviewPortability.test.ts` timed out at 5 s alone and passed with a longer limit (its test took 5.5 s). No .NET code
  changed. Next: both on a quiet machine. (7) Pre-existing, found by the review: `mdCode` and `mdFence`
  (`src/editor/hoverMarkdown.ts`) find the longest backtick run with `Math.max(0, ...matches)`, which throws `RangeError:
  Maximum call stack size exceeded` at about 150,000 separate runs (a SQLite or DuckDB name or type has no length cap),
  so that hover or details pane fails. Next: a loop instead of the spread, with a `hoverMarkdown.test.ts` case of
  "`a".repeat(150_000).

- **2026-12-07 · PostgreSQL · `pg.json` entries added by hand, generator not run.** `array_cat` and `starts_with` were
  written into `sidecar/Querithm.Intelligence.Catalog/Data/pg.json` as the changed `SystemCatalogGenerator.Pg` would
  write them (its description filter now keeps `DocumentedOperatorFunctions`); the PostgreSQL generator needs the Docker
  fixture, which was not running. Next: `QUERITHM_IT=1 QUERITHM_GEN_CATALOGS=1 dotnet test sidecar --filter
  "FullyQualifiedName~SystemCatalogGenerator.Pg"` on the fixture; `git diff` of `pg.json` must show no change.
- **2026-12-07 · PostgreSQL · domain scripting fix not run against a server.** `PostgresScripter.DomainScript` now writes a
  NOT VALID CHECK as `ALTER DOMAIN … ADD CONSTRAINT … NOT VALID` after the CREATE and keeps a named NOT NULL (PostgreSQL
  17+); unit tests in `sidecar/Querithm.Tests/PgDomainScriptTests.cs` pass, but the integration case
  `PgMetadataDepthIntegrationTests.A_domain_with_a_NOT_VALID_check_and_a_named_NOT_NULL_scripts_as_it_was` was not run
  (no Docker), and the fixture's `postgres` is 16, so the named NOT NULL path needs the `postgres17` service. Next: run
  that test with `QUERITHM_IT=1` on both.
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
- **2026-12-08 · MySQL / MariaDB · tier 1 reads `"x"` as a string under ANSI_QUOTES.** Tier 2 now lexes and compares
  names by the server's sql_mode and lower_case_table_names (`SchemaSnapshot.NameRules`), tier 1 does not: its lexer
  (`src/editor/completion/lexer.ts` `LEXING.mySql.doubleQuoteStrings`) is chosen by dialect alone and shared by
  highlighting, signature help and statement splitting (about 30 callers of `getStream` / `tokenize`). Effect: under
  ANSI_QUOTES no tier-1 list inside a `"name"` (tier 2 fills it), never a wrong insertion (tier 1 inserts backticks);
  lower_case_table_names = 0 is also not applied in tier 1. Also: a `SET sql_mode` typed in a tab is not seen by either
  tier (the refresh reads the global one). Detail: [ARCHITECTURE.md](ARCHITECTURE.md) §16 "MySQL name reading in
  completion". Next: a per-snapshot lexer variant (`getStream(text, dialect, { ansiQuotes })` with its own cache key),
  tested with `"o".|` under ANSI in `auditRegressions.test.ts`.
- **2026-12-08 · Oracle · tier 1 still reads `emp@remote` as the local EMP in two places.** Completion now marks a table
  over a database link remote in both tiers (no columns, alias kept), but tier 1's INSERT column list
  (`INSERT INTO emp@remote (|`: `complete.ts` `insertTargetObject`, `columnPicker.ts`) and the hover / go-to-definition
  of an unaliased `emp@remote` (`sqlText.ts` falls back to `findObject` by name) still use the local table. Found by the
  2026-12-08 review; pre-existing. Next: pass `remote` through `InsertInfo` and the hover's reference, a case each in
  `auditRegressions.test.ts`.
- **2026-12-08 · Several engines · nits left by the completion low-items review (round cap reached).** (1) MySQL tier 2
  reads ANSI_QUOTES from the refresh but not NO_BACKSLASH_ESCAPES: on such a server `'C:\'` still lexes with backslash
  escapes in completion (pre-existing; `MySqlCatalog.NameRulesAsync`, one more `NameRules` flag). (2) `DocModel.ParsedTexts`
  keeps the cache keys it recorded alive after the shared parse cache evicts them, outside `StatementParser.MaxCachedChars`
  (bounded by each open document's declaration text; not measured). (3) DuckDB tier 1: `SELECT y_expr AS y, * EXCLUDE (x)`
  in a CTE gives only the star's columns (`y` lost; same as a plain `y, *`, which tier 2 covers). (4) `CompletionFilter`:
  a label without a dot runs the hump match twice (`last` is `bare`), and the over-500 sort (`Tier`) is not cancellable;
  bounded by the tier-2 deadline, not measured. (5) `ParseCache.Remove` removes by value, so a closed tab whose recorded
  instance was swept and re-parsed by another tab drops that tab's entry (a cache miss only). (6) DuckDB `COLUMNS(E'…')`
  or a dollar-quoted pattern is read as the raw text between the outer quotes. (7) `CREATE TABLE [##g]` (bracketed) in a
  procedure is not seen as global after GO (as before). (8) PostgreSQL `(t).*` in a derived table or CTE counts as one
  unnamed column (never offered): the real expansion has one per field, so with an alias list some columns are left out
  (`PgResolver.StarColumns`; expand `(label).*` through the source), and `CteColumns` keeps only the listed names while a
  derived table keeps the rest (pre-existing). Next: a case each in `Tier2LowItemsTests` /
  `MemoryAuditLanguageTests` / `CompletionFilterTests` / `auditRegressions.test.ts`.
- **2026-12-08 · Several engines · nits left by the review of the Gemini follow-up fixes.** (1) MySQL
  lower_case_table_names = 0: `t.*` and a column's type still find a FROM item's label ignoring case
  (`PgResolver.StarColumns`, the type lookup), so `O.*` over `orders o` still lists columns (over-offering only). (2)
  Oracle: an unaliased `emp@remote` hides `app.emp.|` of a local `APP.EMP` in the same FROM (`PgTier2Completion.Qualified`:
  the remote item has no schema). (3) T-SQL: a request that checks `DocModel.IsForgotten` just before lang.forget sets it
  can still leave one parse in the shared cache until a sweep. (4) `src/editor/usage.ts` `flushUsage` waits for the
  database's `lang.usage.list` without a time limit: a list that never answers holds that flush's later writes, and
  uses batched at quit while a list is in flight are not written. (5) Tests: the cancelled empty-prefix case in
  `CompletionFilterTests` passes on the up-front check, not the sort's; no SQL Server case for a clustered or
  columnstore index keeping its columns. (6) MySQL lower_case_table_names = 0: only information_schema is read in any case (`MySqlCompletion` `CaseInsensitiveSchemas`), measured on MySQL 8.4, not on MariaDB 11.8; no test pins `sys.VERSION` (unknown) or lower-case `information_schema.tables`. Pre-existing: `PgReferenceFinder.Sequence` splits `nextval('"a.b"')` at the
  quoted dot; `usage.ts` `forgetUsage` matches profile ids by prefix (`a` drops `ab`). Next: a case each.
- **2026-12-08 · All engines · M24: the schema snapshot crosses IPC as JSON.** Measured (§14 #9c, `SnapshotPayloadTests`):
  10,000 tables × 30 columns are 34.6 MiB of JSON, serialized in a median 172 ms in the sidecar; the webview's parse and
  the > 300-change full reload (`src/store/snapshots.ts`) are not measured. The fix is completion Phase 2 item 7
  (large-schema mode, [completion-phase2.md](plans/completion-phase2.md#order)). Next: a #9c target with the webview's
  parse measured, then columns on demand or a columnar snapshot.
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
- **2026-12-07 · SQL Server · a column rename breaks a view that reads it through a derived table.** In
  `SELECT d.Total FROM (SELECT Total FROM dbo.Orders) d` the finder renames the inner `Total` but not `d.Total`
  (`TSqlReferenceFinder` does not follow a derived table's column to the query that reads it; the MySQL finder does), so
  the recreated view fails. Found while fixing the output-column rename (only a view's own select list gets
  `new AS old`; an alias inside the derived table would break MySQL, whose finder renames `d.total` too). Where:
  `sidecar/Querithm.Intelligence.TSql/TSqlReferenceFinder.cs` (the scoped-usages work rewrites it). Next: report
  `d.Total` as a hit of the table's column; a `RenameOutputColumnTests` case
  (`CREATE VIEW dbo.v AS SELECT d.Total FROM (SELECT Total FROM dbo.Orders) d` → `d.Amount AS Total … SELECT Amount`).
- **2026-12-07 · SQL Server, MySQL / MariaDB, Oracle · `new AS old` in a recreated view not run on a server.** A
  column rename now writes `new AS old` where a view's own select list had the bare column (`RefactorService.Rewrite`,
  `IReferenceFinder.UnaliasedSelectItems`); the rewrite is unit-tested per engine (`RenameOutputColumnTests`) and run on
  DuckDB files (`FileEngineRefactorTests.Duckdb_a_column_rename_keeps_the_output_column_another_view_reads`), but no
  script was run on the Docker fixture (not up). Next: with `QUERITHM_IT=1`, a case per engine in
  `Integration/MySqlRefactorTests.cs`, `OracleRefactorTests.cs` and `RefactorIntegrationTests.cs` where a second view
  reads the renamed column of the first, and the script runs. Not measured either: the rename preview now reads each
  recreated view's text twice more (tokens, or a ScriptDom parse on SQL Server) to place the aliases; §14 #24 times find
  usages, which this does not touch, and no §14 row times the rename preview. Next: time `refactor.previewRename` of a
  column read by 150 views on the #9 fixture before and after, and add a row.
- **2026-12-07 · DuckDB · a tab and a closed tab's metadata read can still collide on the file's access mode.** A tab
  now waits (up to `SessionManager.HelperWaitLimit`, 15 s) for helper connections that hold the file in the other mode,
  which fixed the SignInMatrix flake (0 failures in 280 runs under load, 7 before). The check runs once: a helper that
  starts just after it, or a second one after the first closed, still gets "already open with writes allowed" (rarer than
  before; found in review). Where: `SessionManager.WaitForHelpersAsync` / `HoldForHelper`. Next: hold the file's mode in
  one place, e.g. let a helper take the tab's mode when a tab is open, or retry the tab's open once after a helper closed;
  a `FileHelperModeTests` case that starts a second helper during the wait.
- **2026-12-07 · MySQL / MariaDB · a column rename breaks a stored union view ordered by the column (pre-existing).**
  MySQL keeps a view's text with an alias on every item, so `` select `t`.`total` AS `total` … union … order by `total` ``
  is renamed to `` `t`.`amount` AS `total` … order by `amount` ``: the ORDER BY of a set operation names output
  columns, and `amount` is none. Found in review round 2; the round-3 rule (no aliases in a view whose set operation
  has an ORDER BY hit) does not help here, because the aliases are MySQL's own. Where: `RefactorService.Rewrite`,
  `MySqlReferenceFinder` (the ORDER BY hit). Next: leave a set operation's ORDER BY hit as written when the first
  branch's matching item already has an alias equal to the old name; a `RenameOutputColumnTests` case with MySQL's
  stored text, and an `Integration/MySqlRefactorTests.cs` run.
- **2026-12-07 · All engines that recreate views · rename review lines left rough (review rounds 1–2).** The line
  "created again from the rewritten text … check what reads col" shows for nearly every recreated view, since a WHERE,
  JOIN or GROUP BY hit never gets an alias; it is meant for `*` over a subquery and items the token walk could not
  read. A view with its own column list (`CREATE VIEW v (a) AS SELECT col …`) still gets "the output column keeps the
  name col", though the list names it. After the 15 s helper wait the tab sees DuckDB's "close the tabs of that
  connection" although a background metadata read holds the file. Where: `RefactorService.PreviewRenameAsync` (`partly`,
  `keptViews`), `SessionManager.WaitForHelpersAsync`. Next: count only select-list hits in `partly`; skip the line when
  the view header has a column list; say "a metadata read holds the file" after the wait. Also from the last review: a
  set operation's ORDER BY hit inside a call (`ORDER BY lower(col)`) is not seen by `SelectItems.InSetOperationOrderBy`
  (no engine's finder reports one today: MySQL stores aliased text, Oracle and SQL Server refuse it, DuckDB's finder
  skips that ORDER BY); the "keeps the name" line names a union view whose bare item is only in a later branch.
- **2026-12-07 · DuckDB · the constraint flag after a downgrade.** An older build that writes index rows into a v15
  store leaves `idx.from_constraint` NULL, and the next upgrade runs no step (the file already says 15), so a UNIQUE
  constraint shows in the rename's index line again until that table changes. Only an extra review line; found in review.
  Where: `LocalStore` step 15. Next: if it matters, read `from_constraint IS NULL` on a DuckDB index row as "unknown" and
  re-read the table's details; a `StoreMigrationTests` case.
- **2026-12-06 · DuckDB · a rename leaves the macros that name the old name broken (parameter defaults).**
  The rename script still leaves macros out (the preview shows them, marked "not in the script", with their rewritten
  text) and refuses a rename where a view it recreates calls such a macro, because a macro rebuilt from the catalog
  could lose its parameter defaults. Measured on the pinned DuckDB 1.5.6 (2026-12-07): `duckdb_functions()` lists
  `m(a, b := 5)` as `parameters = [a, b]`, `macro_definition = (a + b)`, with no column holding the defaults or the
  CREATE text (no `sql` column; `information_schema` has no `routines` or `parameters`); `EXPORT DATABASE` would write the
  defaults, but it writes files and data, outside the sidecar's sandbox. Done 2026-12-07: Script as, Modify and the rename
  preview now write every overload with its parameter types (`DuckDbMetadata.MacroSql`; `GetDefinitionsAsync` no longer
  keeps only the first row; `DuckDbMacroScriptTests`). Where: `RefactorService` `RoutinesLeftAsTheyAre`. Next: when a
  newer DuckDB is pinned, look again for the defaults (or the CREATE text) in `duckdb_functions()`; if they are there,
  write them in `MacroSql`, turn `RoutinesLeftAsTheyAre` off and add a `FileEngineRefactorTests` case of an overloaded
  macro with a default that still works after the rename.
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

- **2026-12-08 · SQL Server · analysis limits: stack per level on Linux not measured.** `TSqlParsing.MaxChainOperators`
  went from 750,000 to 400,000 and a JOIN / APPLY / PIVOT / set operator now counts 6 (`FromItemWeight`), from one CI
  crash (ubuntu-24.04, a ScriptDom walk overflowed 256 MiB at about 668,000 ORs, about 2.5× the 160 B a level measured on
  Windows) and Windows measurements of Querithm's own walks (`ResultSources.Flatten` about 600 B a JOIN in Release,
  930 B in Debug). Why Linux takes more is not known. Next: a probe test in CI that walks growing chains on
  `DeepStack` on ubuntu and macOS and prints the depth reached; check that the limits leave at least 30 % on each.
- **2026-12-08 · SQL Server · dynamic SQL multiplies the analysis budget (pre-existing).** `Classifier.Dynamic`
  (`sidecar/Querithm.Intelligence.TSql/Classifier.cs` ~217) parses and walks an `EXEC('…')` literal on the same deep stack
  while the outer walk is open, up to `MaxDynamicDepth` (4), and each literal gets the full chain budget: about 100,000
  nested IFs per level with 400,000 ORs innermost classified in 74 s on Windows (Debug) without a cancel, and would need
  more than 256 MiB at the Linux rate. Every run classifies its text, so such a script could end the background
  service. Next: count a literal's terms against the outer statement's budget (or halve it per level); a `DeepStackTests`
  case with four nested EXEC literals.
- **2026-12-08 · SQL Server · find usages / rename on a long JOIN or UNION chain is quadratic and cannot be cancelled
  (pre-existing).** `TSqlReferenceFinder.Collect` (~186) and `SelectItems.Outputs` build nested `Concat`s (linear per
  item): 12,500 JOINs 2 s, 25,000 3 s, 50,000 16 s (Release); `Find` takes no CancellationToken and `DeepStack.Run`
  blocks until it ends. Next: collect into one list; pass the request's token; a timing case with 50,000 JOINs.
- **2026-12-08 · UI · one long query keeps the result budget from clearing any shown result.** `enforceResultBudget`
  (`src/app/actions.ts` ~901) clears no shown run while any stream is open, whatever its size: a 60 s `WAITFOR` in one
  tab with no rows held four hidden 1M-row results (1.2 GB against 512 MB) in CI's #13budget. The bench now stops its
  own long queries first (`stopConcurrent`), but a user with a long-running query in one tab and big results in others
  keeps them all until it ends. Next: count only streams that already hold rows (or more than a few MB) as "still
  streaming"; a `resultBudget.test.ts` case with a running empty stream.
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
  (7) the smoke-ui font steps ran 2026-12-15 and passed (Large gives a 15 px editor, missing-font warning, reset), but
  Ctrl+wheel and the start cache have Vitest cases only. Next: a smoke step for each;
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
  Evidence: ARCHITECTURE §16 "Grid scale and default font"; the full measurements are in git history
  (`docs/AuditReport/font-typography-crosscheck-2026-12-07.md`, removed 2026-12-15).
- **2026-12-07 · macOS, Linux · web vs installed text look not measured.** On Windows WebView2 and Chrome render
  pixel-identically and the gap was traced to two settings stores (dev bridge `~/.local/share/querithm-dev`, app
  `%APPDATA%\querithm`); WKWebView / WebKitGTK differences
  (`system-ui`, fontconfig hinting, `-webkit-font-smoothing`) are unverified. Next: on each OS, compare the installed
  build and Chrome with the same `ui.settings`, same window and scale; record the result here or in ARCHITECTURE §12 "Fonts".
- **2026-12-07 · Windows (UI) · medium-weight text looks like regular text.** The UI font is `system-ui`
  (`--font-sans`, `src/theme/tokens.css:57`), which is the static Segoe UI on Windows: it has no 500 weight, so CSS
  falls back to 400 and the emphasis of `font-medium` (23 uses in `src/**/*.tsx`) and of 12 `font-weight: 500` CSS rules
  does not show. Found by the typography cross-check from the font tables. The owner decided on 2026-12-15 not to
  change the UI font (ARCHITECTURE §16 "UI text sizes and Explorer names"), so only the weight is open. Next (owner
  decision): use 600 where the emphasis matters, or accept it; check by eye on Windows in both themes.
- **2026-12-07 · Windows · font sharpness measured at one display scale and weight only.** Cascadia Mono was chosen as
  the default from screenshots at 125 % display scale (ARCHITECTURE §16 "Grid scale and default font"); 100 % scale
  and weight 500 at 10–12 px were not measured. Next: repeat the solid-ink-pixel count (luminance < 90 against 90–215)
  for Cascadia Mono and JetBrains Mono at `devicePixelRatio` 1, and at weight 500.

## Editor tab strip

- **2026-12-03 · All engines · auto-title still leaves `QueryNN`.** Only the strip's look was changed (v0.1.9); the owner
  dropped the old plan on 2026-12-15 and will write a new one. `statementTitle`
  (`src/editor/completion/statementTitle.ts`) still gives up on semicolon-less T-SQL (`DECLARE … EXEC dbo.spr…`) and on
  `SELECT 1; UPDATE …`; it has no case for `CALL`, `FROM dual`, a `PRAGMA` / `ATTACH` / `INSTALL` preamble, a CTE's real
  table or a PL/SQL block. Explain names no tab, and `autoTitle` (`src/app/actions.ts`) has no `filePath` check, so a
  file named `SQLQuery7.sql` can be renamed on Run. Next: the owner's new plan, then failing cases for each active
  engine in `statementTitle.test.ts` and for Explain and file tabs in `actions.test.ts`.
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
  (2) While a monitor export's save dialog is open the Export button looks enabled and a click does nothing (`HistoryPane.tsx`, `DeadlocksPane.tsx`;
  harmless while the dialog is modal). Next: a tested fix for each, in its own test file.
- **2026-12-08 · All engines · "Pick columns…" from the completion list right before a word joins the columns to it
  (pre-existing).** Ctrl+Space at `SELECT |FROM` and accepting "Pick columns…" gives `SELECT OrderId, TotalFROM`: the
  completion path (`pickColumnsIn` with `replaceWord`, `src/editor/editorActions.ts`) replaces Monaco's regex word up to
  the caret and adds no space before a word that starts there; it also re-reads that word after the item already removed
  the token-aware prefix (`src/editor/providers.ts` ~517). The palette path reads the engine's tokens (`wordSpanAt`)
  since 2026-12-08. Found by that day's review. Next: use `wordSpanAt` for the trailing space and the prefix the item
  removed; a case in `editorActions.test.ts` per engine. Also left from that review (palette path, rare, nits): two
  names that touch with no space (`[a]|[b]`, T-SQL `1|abc`) get a space on one side only, so the columns join the other
  (`[a] OrderId, Total[b]`); and the name stops before `(` or a dangling dot, so `COUNT|(*)` gives `COUNT OrderId,
  Total(*)` and `dbo|. FROM` gives `dbo OrderId, Total.` (`wordSpanAt`, `src/editor/completion/sqlText.ts`). The caret
  touching a token that is no name (`'abc'|`, `t.*|`, `COUNT(*)|`, T-SQL `N|'abc'`) gets no space either, as before the
  change. A bracketed name holding `[` (`[a[b]`) reads as left unclosed, and so does any name with an unclosed quote
  later on its own line (`SELECT Ord|ers, 'abc`): the columns then go in at the caret, splitting it (an unclosed quote
  on a later line no longer matters). The `pickColumnsIn` tests stub `columnChoices`, so none checks that the picker and
  `wordSpanAt` read the same region (both call `sqlRegionAtOffset` today). A `"…"` / `` `…` `` name left unclosed is
  told from a closed one by a guess, as the text alone cannot always tell (`"ord, "AS"x"` and `"col"AS"alias"` lex
  alike): it ends in a comma, `(` or a space, or a plain name and the same quote are glued to it. So a real name ending
  in one of those falls back to the caret, and an unclosed one whose leftover quote comes after something else (`.`,
  `+`, `=`, `||` …) and before a reserved word, with the line's quotes paired, is still read as closed
  (`"ord|, t."date" -- "` on Oracle, `"ord|, a+"from" -- "`; reserved words include common column names: Oracle `date`,
  `level`, `type`, `user`, `size`, `comment`; `user` on SQL Server and PostgreSQL; `key` on SQL Server, MySQL, SQLite).
  9dfe30c caught these through any glued name, at the price of splitting `"col"AS"alias"`. Oracle `:"…"` binds lex as one parameter, so an
  unclosed one is not seen at all (pre-existing). Next: a space
  on both sides when both touch, and after any token that ends at the caret; skip a following `(` / `.` glued to the
  name; cases in `sqlText.test.ts`. The completion provider's own `closesOwnName` (`src/editor/providers.ts`) still
  takes `-`, `(` or `,` inside a closed quoted name (`[E|-mail]`, `"e|-mail"`) for the sign of an unclosed one
  (pre-existing): check its replace range with those names, cases in the provider's tests.
- **2026-12-07 · PostgreSQL · a declined debugger reconnect, or a Cancel on its "Connecting…", leaves its placeholder in
  Reopen closed tab (nit).** `src/debug/startDebug.ts` closes the placeholder tab through `closeTab`, which records it, so Ctrl+Shift+T brings
  back an empty "🐞 fn" tab. Next: a way to close a tab without recording it (`src/app/actions.ts`), then a case in
  `startDebug.test.ts`.
- **2026-12-08 · PostgreSQL · Cancel in the password prompt while a debug tab connects says "Debugger: Connection
  cancelled." (pre-existing).** `src/app/actions.ts` `openTabSession` throws a plain `Error("Connection cancelled.")`
  when `obtainSecret` returns null, so `startDebug` toasts it and keeps the placeholder tab, while the status item's
  Cancel (`ConnectCancelled`) stays quiet and closes it. Next: throw `ConnectCancelled` there too, after checking the
  other callers that show that message (`actions.test.ts` "Connection cancelled." cases); a case in `startDebug.test.ts`.

## SQLite compare (Phase D1)

- **2026-12-09 · PostgreSQL · a saved schema file whose text holds a string ending in a backslash is refused.** A
  default, check, index predicate or routine body such as `split_part(path, '\'::text, 1)` reads as an open string on a
  server with `standard_conforming_strings = off`, and Npgsql splits commands the same way, so the file check refuses
  it (`PostgresSchemaCompare.ExpressionRefusal`, "a string is left open when strings are read with backslash escapes")
  even when the file came from an ordinary server. Fail-closed on purpose (on such a target the text means something
  else). Next: when the script is generated, rewrite a plain `'…'` literal holding `\` as `E'…'` with its backslashes
  doubled, on tokens (it reads the same in both modes), then accept such parts; test with the `split_part` default.

- **2026-12-09 · Oracle · a column default or check condition read from the server that ends in a line comment would
  break a live compare's script.** Pre-existing; found by the D1 review (round 9). `DATA_DEFAULT` / `SEARCH_CONDITION`
  go into `MODIFY (c DEFAULT … )` / `CHECK (…)` on one line, so a trailing `-- …` would take in what follows (not checked
  on a server: Oracle may not keep such a comment). Modules and index statements of every engine now put their
  terminator on a line of its own after a line comment (fixed in this change), and a saved file's expression part that
  ends in one is refused. Next: on the Oracle fixture, create a column default and a check ending in a comment and see
  what `ALL_TAB_COLUMNS` / `ALL_CONSTRAINTS` return; if the comment stays, end such a part with a line break.

- **2026-12-09 · Compare (all engines) · review findings of the D1 follow-ups judged real but left as minor.** Each is
  a missed optimisation, a narrow false refusal or a benign race; none loses data or bypasses a guard.
  (1) `SqlServerSchemaCompare.ExpressionRefusal` parses with ScriptDom's SQL Server 2022 parser: a saved file with newer
  T-SQL syntax is refused. (2) `SchemaFileChecks` refuses a SQLite collation whose name holds punctuation (a custom
  `"en-US"`), though SQLite's script quotes it. (3) `classMark` (`src/compare/dataCompare.ts`) marks the text `Infinity`
  or `1e999` as number-like. (4) A real column named `<key>__class` collides with the diff's hidden class sibling (the
  D0f query-result convention has the same edge). (5) SQLite adds columns in place only to tables without table
  constraints: `ALTER TABLE … ADD COLUMN` appends after them, so the stored text would differ from the source's (rebuilt
  instead, by design). (6) `DataCompareService`: a source read waiting on a stuck target's read-ahead is closed by the
  escalation too (a reconnect, not a fault); on Oracle `CancelUnread` may make the next rollback fail, so the pool
  discards the connection after a failed or cancelled compare; the escalation's `Pool.DiscardAsync` runs fire-and-forget
  (it catches its own errors today); `State.Stop`'s `Cts.Cancel` may run beside the run's `Cts.Dispose` (benign in .NET's
  implementation). (7) A SQLite text key against a SQL Server key or a CHAR / NCHAR key is trimmed in the merge
  (`KeyComparers`, padded keys) while SQLite orders it untrimmed: keys `'a'` and `'a '` stop the compare as a repeated
  key, and `'ab\t'` before `'ab '` as an order the compare cannot reproduce — never a wrong pairing (the SQLite form of
  the "trims VARCHAR2 keys only in the merge" entry). Next: take them with the next compare change; for (6), a test
  that a cancelled Oracle compare's connection goes back to the pool would show whether the discard happens; for (7),
  refuse such a key pair up front when a SQLite key holds trailing spaces or control characters. (8) An Oracle PL/SQL unit in a
  hand-made saved file that ends in `/ -- x` gets a second `/` and compiles with an error (no run-on: the appended `/`
  ends it); refuse a unit whose last line holds a `/` with other text.

- **2026-12-09 · PostgreSQL · a routine with a SQL-standard body (`BEGIN ATOMIC … END`, PostgreSQL 14+) cannot run from
  the editor or a schema-compare migration.** `PgSplitter` splits it at each ';' inside the body, and Npgsql's own SQL
  parser splits a command at them again (v10.0.3, `SqlQueryParser`), so the server gets an open body (syntax error).
  Pre-existing; found in the D1 review. A saved schema file holding one now opens and compares
  (`PostgresSchemaCompare.ModuleIsOneStatement`). Keeping such bodies whole in the splitter was tried and reverted: a
  `CASE` used as a label (`SELECT 1 AS case`) or a missing `END` hid every later statement, a DROP included, from the
  destructive classifier. Next: recognise the body fail-closed (END that closes it found, else split as now), send such
  a statement unsplit (`NpgsqlBatch`, or `EnableSqlRewriting` off for it), and add an integration test that creates and
  calls one on the PostgreSQL fixture; keep `PgSqlTests.Begin_atomic_hides_no_statement_from_the_classifier` green.

- **2026-12-08 · DuckDB · `SignInMatrixFileEnginesTests.A_revoked_grant_closes_the_session_and_the_next_open_is_refused(DuckDb)` flaked once.**
  In a 515-test run on a loaded machine it failed with "A tab on this file has an open transaction or a running query"
  (a helper read still on the connection when the grant was revoked); it passed 3 of 3 runs alone. No DuckDB code
  changed. Next: run it in a loop on a quiet machine; if it fails, wait for the session's helper reads in the test (or in
  the revoke path) before checking the open-transaction rule.

## Oracle follow-ups

- **2026-12-08 · Oracle · sign-in other than a password (wallet, OS, token, proxy) not offered.** Moved here from
  docs/plans/oracle-follow-ups.md; the decision and its preconditions are in [ARCHITECTURE.md](ARCHITECTURE.md) §16
  ("Oracle sign-in other than a password"). Open because no user has asked for it, and each one adds a credential
  outside the keyring or a file the sidecar would read. Next, only if picked up: an explicit credential and file-access
  design (wallet / token file location and reads through picked-file tokens, §13 rules 1 and 6; how
  `OracleConnectionStrings.Parse` treats pasted `WALLET_LOCATION` / `TOKEN_AUTH` / `PROXY_USER`; how TLS verification
  and Verify full through a tunnel apply), then tests for the allowed credential path and a refusal with a reason for
  every unsupported combination before the option appears in the profile dialog.

- **2026-12-08 · Oracle · fresh-instance failures not reproduced.** D4 S13 saw, on the first run after the Oracle
  fixture started, an unknown assertion fail in
  `OracleMonitorTests.A_running_statement_is_cancelled_by_its_execution_and_its_session_stays` (the rig now reports it
  instead of hanging) and the first actual plan refused as aged out. Rechecked 2026-12-08: `OracleMonitorTests` +
  `OraclePlanIntegrationTests` 14/14 three times, each right after `ALTER SYSTEM FLUSH SHARED_POOL`; a freshly started
  instance was not tried (the shared fixture cannot be restarted while other sessions use it, and a second Oracle does
  not fit the Docker VM's memory). The actual plan now reads its run statistics up to 4 times in all, 250 ms apart, before refusing
  (`OraclePlans.ReadStatisticsAsync`, never re-running the statement). Next: on CI's fresh fixture (or `docker compose
  -p querithm-fixture … up -d oracle` on a fresh volume), run both classes first thing; if the monitor test fails, copy
  its assertion message here; if the plan is still refused after the re-reads, the cursor's statistics need another
  source (e.g. `V$SQL_PLAN_MONITOR`).

- **2026-12-08 · Oracle · data compare on a database character set other than AL32UTF8 tested without a server.** On
  such a database (other than US7ASCII / WE8ISO8859P1) VARCHAR2 / CHAR keys, and NCHAR / NVARCHAR2 keys anywhere but
  AL32UTF8, keep Oracle's BINARY order, and the merge's out-of-order stop names the character set
  (`IDataCompareDialect.KeyOrderCaveat`): such keys with characters that sort differently still cannot be compared.
  Unit-tested only (`OracleDataCompareTests`,
  `DataCompareTests.Keys_out_of_order_on_a_server_with_a_caveat_name_it_and_keys_in_order_compare_as_before`): the Free
  image is AL32UTF8 only. MAX_STRING_SIZE = EXTENDED (8,191-character pieces) is likewise tested only as SQL text.
  `OracleIdentifiers.MaxBytes` counts a name's UTF-8 bytes, which over-counts non-ASCII names in a single-byte database.
  Next: a WE8MSWIN1252 (and an EXTENDED) PDB or container in a CI job or a manual run; if users need such keys, order
  them by their AL32UTF8 bytes through the same TO_CHAR pieces where the national conversion is lossless, or refuse them
  up front.
- **2026-12-09 · Oracle · a TIMESTAMP WITH TIME ZONE key within hours of 1582-10-15 stops the compare.** Core maps date
  labels the same way for every engine (`KeyComparers.TryInstantTicks`, `Shift` at sidecar/Querithm.Core/Compare/KeyComparers.cs:239): an offset is plain label arithmetic, as SQL
  Server's and PostgreSQL's proleptic dates need (labels 1582-10-05…14 are days there). Oracle's day after 1582-10-04 is
  1582-10-15, so an Oracle key such as `1582-10-15 02:00 +05:00` (1582-10-04 21:00 UTC to Oracle) sorts on the server
  before `1582-10-04 22:00 +00:00` while the merge puts it after: the compare stops as out of order, it never pairs rows
  wrongly. Not fixed because Core's key normalising does not know which engine's calendar a side uses; the round-1 skip
  of Oracle's ten days broke SQL Server instead (review of the Oracle follow-ups). Next, if a user needs it: let a
  dialect name its calendar (Oracle: Julian before 1582-10-15) and pass it to `KeyComparers.Normalize` per side, with
  `DataCompareTests` cases for both calendars.
- **2026-12-09 · Oracle vs SQL Server · data compare trims VARCHAR2 keys only in the merge.** Pre-existing, found by the
  Oracle follow-ups review: when SQL Server is either side, `ComparePlan.PaddedKeys` makes the merge trim trailing
  blanks from every text key (sidecar/Querithm.Core/Compare/DataComparer.cs:55), but Oracle orders a VARCHAR2 key
  untrimmed (`OracleDataCompare.OrderExpression` trims CHAR / NCHAR only). An Oracle VARCHAR2 key `' '`, or `'ab '`
  beside `'ab' || CHR(9)`, arrives in an order the merge refuses: the compare stops as out of order (its message names
  trailing spaces), it never pairs rows wrongly. Next: give `OrderExpression` the plan's padding (or let Core ask the
  dialect for a trimmed order when the other side pads) and wrap VARCHAR2 keys in `RTRIM(col, ' ')` then, with an
  Oracle-vs-SQL Server case in `DataCompareIntegrationTests`.

## TiDB (Phase D7)

Spec: [ARCHITECTURE.md](ARCHITECTURE.md) §16 "TiDB …" rows and "TiDB release gate". Fixtures: `--profile tidb` (CI) and
`--profile tidb-cluster` (`QUERITHM_IT_TIDB_CLUSTER=1`: locally and in CI's opt-in `tidb-cluster` job).

- **2026-12-09 · Compare · a saved schema file's table options are not checked on load (nit, review of the TiDB merge).**
  `SchemaFileChecks.Refusal` checks every part of a `.qschema.json` but `ModelTable.Options` (added by D7 alongside D1's
  checks). TiDB rebuilds its options from tokens, so nothing reaches a script; but a hand-edited SQLite or MySQL file with
  `Options` shows a "table options" difference whose script step is empty. Next: refuse `Options` on dialects that do not
  write it and check TiDB's form (collation name, quoted policy, integer shard bits), with `SchemaFileChecksTests` cases.
- **2026-12-09 · TiDB · a saved schema file's AUTO_RANDOM bounds are not checked.** `auto_random(n[, m])` is accepted with any 1–3 digit numbers (the same rule as `MySqlSchemaCompare.IsAutoRandom`),
  so `auto_random(0)` or `(999, 999)` reaches the script and TiDB refuses it when run (shard bits 1–15, range 32–64). A
  broken script, not an injected one; next: the same bounds in both places.

- **2026-12-08 · TiDB · an undetermined commit is not reproduced.** Error code 2 ("execution result undetermined") is
  explained (`TiDbErrors.Explain`, unit test) but no fixture test makes TiDB return it: stopping TiKV before COMMIT gives
  9005 after 81 s with nothing applied. Next: on the cluster fixture, cut TiKV's network (`docker network disconnect`)
  between prewrite and commit of a large transaction, and assert the message and that the outcome is then checked.
- **2026-12-09 · TiDB / Core · cancel-wait leftovers (final review nits, commit 022a951).** (a) One failed KILL may take
  longer than its 3 s + 3 s: MySqlConnector likely cancels a KILL that hit its own command timeout through yet another side
  connection (`TiDbProvider.SendKill`, unconfirmed in the driver's source), so two in a row can pass `DriverToken.StopWaitLimit`
  (15 s) on a server that barely answers, and the late KILL can then meet the state read or undo (bounded, as documented).
  (b) A grid save or import waits for stops up to three times (`DriverToken.DisposeAsync`, `ToolContext.StopsSettledAsync`,
  the tool run's cleanup): after a first wait that timed out, the run's escalation message ("at most 60 s") is not strict.
  (c) `ActivityTab.test.tsx` checks TiDB's process label through `processLabel` only, not rendered in the card and graph.
  Next: set the side connection's `CancellationTimeout`, remember in `Execution.StopsSettledAsync` that it timed out once,
  and render a TiDB deadlock without spids in the pane test.
- **2026-12-09 · TiDB · releases before 8.5 are refused** (owner decision whether to support them). `TiDbProvider.Minimum` =
  8.5, the pinned LTS; the refusal is unit-tested on faked version strings (`A_release_before_the_supported_one_is_refused…`,
  6.5–8.4). 7.5 LTS lacks nothing Querithm is known to use (savepoints 6.2, global kill 6.1, `verbose` plans), but no
  fixture runs it. Next, if the owner wants older releases: pin `pingcap/tidb:v7.5.x` as a second profile, run the TiDB
  integration suites against it, then lower `Minimum`.
- **2026-12-08 · All engines · gate runs of the D7 branch on a shared machine (four other sessions building and testing).**
  Failed in the full runs, passed alone and unrelated to the change: MariaDB `MySqlEditImportTests` (2) and
  `MySqlCompareTests` (2) waiting 15 s for a metadata refresh (15/15 alone); Vitest `Dialogs.test.tsx`,
  `pentest.shell-keyring.test.tsx`, `ResultsPanel.layouts.test.tsx`, `FontSettingsPage.test.tsx`,
  `ProfileEditor.oracle.test.tsx` and `lexer.test.ts` M4 (all pass alone). Failed alone too, wall-clock gates on code
  the branch does not touch: `semanticProviderPerf.test.ts` (26 ms vs 12), `perf.test.ts` #4b tier 1 for pg / duckDb /
  oracle (15.1–16.6 ms vs 15), `webviewPortability.test.ts` (5 s timeout) — the same machine-load flakes listed under
  "Verification not yet run". `dotnet test sidecar` (6,975 passed): the three Unix-socket tests whose path is too long in
  this deep worktree (listed above) and ten wall-clock gates (`Tier2CompletionTests` 12k lines, `Tier2CancellationTests`
  mysql / pg, `MonitorTests.B10`, `ModuleParameterDefaultsTimingTests`, `LargeDocumentBuildTests` ×4,
  `CompletionCacheTimingTests`). Not run locally: the default `smoke-ui.mjs` run (its new check that the picker does not
  offer TiDB) — the `--tidb` run passed. Next: re-run `pnpm test` and both smoke runs on a quiet machine or in CI; none
  may fail there. 2026-12-09 (follow-ups): the seven MariaDB cases of `MySqlEditImportTests` / `MySqlCompareTests` run
  together fail the same way on the committed branch head (scratch worktree, 7 of 41) as with the follow-ups, each waiting
  ~16 s for a metadata refresh; one class alone passes (3/3). So the MariaDB wait is not load alone: cases sharing
  `q_d2_mariadb` and refreshing it at once. Next: find what holds the refresh (MariaDB metadata locks from the parallel DDL?).

## CockroachDB (Phase D6)

- **2026-12-09 · all engines (found on CockroachDB) · grid apply inside an aborted transaction fails with the raw server error.** When the tab's open transaction already failed (PostgreSQL / CockroachDB: "current transaction is aborted", 25P02), Apply's SAVEPOINT is refused and the error reaches the webview as the driver's text, before `DataEditorService.RunPatchAsync` has anything to undo (pre-existing; nothing is written). Next: read the transaction's aborted state first (or catch the SAVEPOINT's refusal) and say "roll back your transaction first", with a `GridApplyRecoveryTests` case.
- **2026-12-09 · PostgreSQL and CockroachDB (COPY imports) · a Cancel that lands during a socket write breaks the connection.** `PostgresBulkLoader.CopyAsync` passes the run's token to `writer.WriteAsync`; Npgsql breaks the connector when a cancel lands while a write is in flight, so inside the user's open transaction that transaction is lost (pre-existing; found by the D6 review round 3; rare on a local fixture, and it can make `CockroachDbImportTests.Inside_an_open_transaction_a_cancel_or_a_reject_limit_keeps_the_user_s_work` flaky). The bounded abort of CockroachDB's COPY (the writer's own timeout, then a close as a last resort) was reviewed three times; its plain-TCP path (no TLS) is not covered by a test, and the batches-mode cancel test cannot tell the driver's own break from the last-resort close. Next: let `MappedRows.Read` see the cancel between rows and write without the token (bounded by the writer's timeout); a batches-mode cancel test on an insecure node (`cockroach-multi`) asserting the elapsed time and that the original session is gone.
- **2026-12-09 · MySQL (batched-INSERT imports) · a batch cut short in batches mode is reported as not written.** In batches mode each `BatchInsertLoader` INSERT commits on its own, but `tx.InCommit` is never set around it: a cancel or a lost connection while one runs reports "cancelled" or a plain error, and the committed count leaves out a batch that may have committed (pre-existing, found by the D6 review; CockroachDB now loads with COPY, whose batches run under `InCommit`). Next: run each self-committing INSERT under `BulkTransaction.CommitAsync` in `BatchInsertLoader.InsertAsync`, with an `ImportOutcomeTests` case (connection broken mid-INSERT in batches mode). Also: a 40001 during a CockroachDB COPY is not reproduced on the fixture (`inject_retry_errors_enabled` does not reach COPY); it ends the import as any server error, with the retry explanation (`CockroachDbErrors`); next: a contention case on `cockroach-multi`.
- **2026-12-09 · CockroachDB · schema compare's reference reading is measured on one shape only.** `CockroachDbSchemaCompare.WithReferences` checks every view and routine against every table, view, routine and sequence name (a whole-word scan, then the token finder for each name found), because `pg_depend` is empty; short or common names pass the scan often. #21.crdb measures the 600-table / 150-view bench schema only. Next: a schema with many routines and short names in the #21.crdb run; if it costs, tokenize each definition once and look its names up in a set before the finder.
- **2026-12-09 · CockroachDB · schema compare leaves out NOT VISIBLE columns; rowid-only keys against explicit ones.** The model reads no hidden column (`attishidden`), so a user's NOT VISIBLE column is not compared, and a table the script creates lacks it (a key naming it fails visibly; CockroachDB's own `rowid` / shard / `crdb_region` columns leave a key, matched by name, so a user's hidden column named `rowid` would too); a UNIQUE or CHECK constraint on a user's hidden column is left out of the model without a note. Comparing a table that has only the implicit `rowid` key with one that has an explicit key plans a lone `DROP CONSTRAINT …_pkey` (or a lone `ADD PRIMARY KEY`), which CockroachDB refuses outside one transaction with the matching ADD (pre-existing shape of `MigrationScriptBuilder`; found by the D6 review, not measured). Next: read NOT VISIBLE user columns into the model with a `NOT VISIBLE` marker in `ColumnDef`; plan `ALTER PRIMARY KEY USING COLUMNS (…)` for a key change on CockroachDB; `CockroachDbCompareTests` cases for both directions.
- **2026-12-09 · CockroachDB · schema and data compare edges not covered by the fixture.** (1) LOCALITY (multi-region) tables are detected from `SHOW TABLES`' locality column and named as not compared, but the single-node fixture has no regions, so that path is untested on a real multi-region table; (2) a type change runs PostgreSQL's `ALTER COLUMN … TYPE … USING`, which CockroachDB accepts only for some conversions (others need `enable_experimental_alter_column_type_general`): the server's refusal stops the script, whose earlier steps stay applied (the script says it is not one transaction); (3) data sync cannot insert into a GENERATED ALWAYS identity column (CockroachDB has no `OVERRIDING SYSTEM VALUE`): the insert is refused and the sync transaction rolls back. Next: a multi-region case on `cockroach-multi` with node localities; an `AlterColumnRefusal` for conversions CockroachDB refuses, measured; a sync refusal naming the identity column (`CockroachDbDataCompare`), each with a `CockroachDbCompareTests` case.
- **2026-12-09 · CockroachDB · dependencies partial; two rename edges.** `pg_depend` is empty (v26.2), so `meta.dependencies` lists only triggers (find usages reads view and routine text instead). Rename: (1) a materialized view is renamed with `ALTER VIEW`, which CockroachDB refuses (42809, "use the corresponding MATERIALIZED VIEW command"); the script is one statement, so nothing changes; (2) CockroachDB writes names in definitions as database.schema.name and the PostgreSQL finder reads the last two parts, so a view naming another database's table of the same schema and name counts as a usage (and blocks the rename up front). Next: dependencies from the cached definitions through `CockroachDbReferenceFinder`; a materialized-view note on the snapshot row (`CockroachDbMetadata.StampsSql`) passed to `RenameObject`; the database part checked against the session's database; each with a `CockroachDbRefactorTests` case.
- **2026-12-09 · CockroachDB · activity monitor: tick cost unmeasured; ids can collide.** Each tick reads four cluster-wide views (`cluster_sessions`, `cluster_queries`, `cluster_transactions`, contended `cluster_locks`) every 2 s; not measured on a cluster with many sessions or nodes, and no §14 row yet; nor the top-queries read (up to 200,001 rows of two hours of `statement_statistics`, JSON read on the server, under the 5 s statement timeout), whose hourly buckets can also make the tracker read an hour change after a burst as a reset. A session's `Id` is a 31-bit hash of its 128-bit `session_id` (the monitor's `MaxSessionId` is an int), so two sessions can share an `Id` by chance (about 1 in 4,300 with 1,000 sessions); a kill always names the full session id. Waits, metrics (`node_metrics` closed), I/O and deadlocks are degraded with reasons. Next: a #B-style monitor tick metric for CockroachDB in `pnpm bench -- --cockroach` on the bench fixture with a few hundred sessions, with a §14 row and target; show the session id hex beside the numeric id where rows can collide. The unreachable-node note relies on CockroachDB's per-node error row (no `session_id`, `node_id` set) as its source describes it: not measured; next: a monitor tick on `cockroach-multi` with node 3 stopped (`CockroachDbMultiNodeTests` already stops it) asserting the note.
- **2026-12-08 · CockroachDB · sign-in by password only.** Client certificates (`sslcert` / `sslkey`) and JWT / OIDC are
  listed as unavailable in the profile editor (`AUTH_UNAVAILABLE.cockroachDb`). Next: client certificates through the OS
  keyring (the key is a secret, §13 rule 1), with a TLS integration case on the fixture's generated client certificate.
- **2026-12-08 · CockroachDB · review findings left open (nits, judged not worth the diff now).** (2) `CockroachDbLanguageService.Classify` tokenizes and splits the text once more after PostgreSQL's classifier, and `CockroachDbPlans.Refusal` classifies the plan text again: not measured on a 10k-line script; next: measure with the #3 / #4 fixture (`pnpm bench`) and pass the PostgreSQL classifier's statements through if it costs. (3) A Unix-socket host keeps its case in endpoint keys only for `Engine.Pg` (`RpcServer` endpoint key, `src/connections/auth.ts`), so a CockroachDB socket path differing in case shares a saved secret. (4) A pasted `Kerberos Service Name` turns a CockroachDB profile to Kerberos, which `ValidateProfile` then refuses with its reason. Next for each: a fix with a `CockroachDbTests` case when the feature it touches is exposed.
- **2026-12-09 · CockroachDB · splitter and classifier edge cases left after the last review round (nits).** A fourth, focused review (the Stop hook's gate) read round 3's fixes; its findings were fixed with tests (CTE-held BACKUP / RESTORE / IMPORT findings, REASSIGN OWNED as DDL, more redaction forms, more CockroachDB `… SELECT` forms, UPSERT after EXPLAIN), and these stay open: (1) `SHOW JOBS⏎SELECT 1` without `;` is one statement (CockroachDB's `SHOW JOBS SELECT …` is valid, so the split cannot tell); (2) `EXPLAIN SELECT f(x) show⏎CREATE TABLE …` without `;` stays one statement (an alias named `show`); (3) on CockroachDB, `SHOW search_path⏎CLUSTER settings` without `;` stays one statement (PostgreSQL text splits as before D6: every CockroachDB form is read for CockroachDB text only, lead review 2026-12-09); (4) pre-existing in the shared `PgSplitter`: `PREPARE p AS INSERT INTO t SELECT …` splits before SELECT (an insert is pending only when INSERT opens the statement), CockroachDB's `PREPARE … AS UPSERT … SELECT` too. Each ends in a server syntax error, never past a guard. Next: `PgSplitter.Observe` marking an insert pending after `PREPARE … AS`, with a `PgSplitter` test; the others when a user meets them. Detail of the review: this branch's history (the D6 commits).
- **2026-12-09 · CockroachDB · bench: #23.crdb stays above 2 s at the node's floor; #11b.crdb swings.** Profiled (lead review 2026-12-09): import moved from multi-row INSERTs (131 s; 500 statements × 81.5 ms on the server, 19.5 ms of it planning, `statement_statistics`) to COPY (3.7 s) against the node's own floor, an INSERT … SELECT of the same 100k rows inside the server in one transaction (3.9–4.8 s): 2 s is below what this single node writes in one transaction, so #23.crdb's measured number is the owner-accepted-baseline candidate (as #23.mysql), with this profile; schema compare's two slow catalog reads were rewritten as joins (73 s → 109 ms, 110 s → 196 ms on 600 tables) and the family check capped (see §16 rows). #11b.crdb read 294 / 215 / 439 / 294 ms on quiet runs (target 300): a cold open is TCP + TLS + SCRAM + the product read and its spread is the node's. After these fixes (quiet machine, `bench/results/2026-12-09-01-00-30-windows.json`): #23.crdb 2,596 ms (a miss, below the node's floor), #21.crdb 1,539 ms, #20.crdb 1.9 ms, #11b.crdb 128.8 ms, #10.crdb 838 ms, all others pass. Next: the owner's decision on #23.crdb's baseline; profile one cold open with `dotnet-trace` before changing #11b.crdb.
- **2026-12-09 · CockroachDB · the monitor's top-queries read: bounded, its slow form not explained.** On the long-lived fixture (10,800 rows in `statement_statistics`) the read with `aggregated_ts > now() - INTERVAL '2 hours'` took 6.0–9.6 s over Npgsql and 0.8 s in the CLI. It now binds the window start (read first from the server's `now()`), and the integration test passes there; a statement timeout on it is a Degraded pane with a reason (`TopQueriesTimeoutReason`), never a raw error. Not re-measured as a number, and why the `now()` form was slow over the extended protocol is not proven. Next: a #B-style timing of the top-queries read in `pnpm bench -- --cockroach` with a §14 row.
- **2026-12-09 · CockroachDB · the monitor's last review fix was not reviewed again.** Its three review rounds ran; round 3's findings were fixed (an unreachable node's error row sorts first and names the node; a truncated pane within the cap shows its reason, not "first 1,000 of 12"; a retried read keeps no state from the failed attempt) with unit and Vitest cases, but that fix had no fourth round (the review cap). Next: a review of `CockroachDbActivitySession.SessionsAsync` and `PaneStateView.PaneNotice` with the next change there.
- **2026-12-14 · CockroachDB · its own open still reads `version()` (pre-existing; found by the review of the engine exposure).** CockroachDB sends its product and version in the `crdb_version` run-time parameter at sign-in (measured v26.2.13; the PostgreSQL provider now reads it to refuse CockroachDB), so `CockroachDbProvider.OpenAsync`'s `SELECT version()` costs one round trip per cold open that the parameter could save. Next: read `crdb_version` (fall back to `version()` when absent), then `pnpm bench -- --cockroach` #11b.crdb before / after.
- **2026-12-14 · TiDB, CockroachDB · the wrong-profile refusals are tested through Test connection only.** A MySQL profile on TiDB 8.5+ and a PostgreSQL profile on CockroachDB refuse in the provider's `OpenAsync`, which every open goes through (session, metadata, monitor, compare; checked by the review), but the integration tests (`TiDbIntegrationTests` / `CockroachDbIntegrationTests` `…under_a_mysql_profile…` / `…PostgreSQL_profile_pointed_at_CockroachDB…`) call `profile.test` only. Next: a session open and a query on the same profiles asserting the message reaches the tab. Also: `scripts/bench/run.mjs` still sets `QUERITHM_DEV_ENGINES` for these engines and calls them hidden in comments (harmless now); drop both.
- **2026-12-14 · PostgreSQL, CockroachDB (paste) · a URI with the host in its query is refused (pre-existing).** `postgresql:///db?host=h&port=26257` (libpq accepts it) fails `PostgresProvider.FromUri` (`uri.Host` empty), so it cannot be pasted. Also contrived forms where ranking and profile differ: `?port` without `=` (the ranking keeps the authority port, the profile gets an empty one) and `?port=+26257` (`HasPort` reads no number, Npgsql reads 26257). Next: read `host` / `port` query parameters in `FromUri` and `ConnectionStringKeywords.Tokenize` the same way, with `EngineRegistryTests` paste cases.

## ClickHouse (Phase D5)

- **2026-12-08 · ClickHouse · grid edit and data compare refused.** A MergeTree sorting / primary key does not make a row
  unique, ClickHouse has no row address, and an UPDATE / DELETE is a mutation no transaction undoes
  (`ClickHouseUnavailable.DataEditReason`, [ARCHITECTURE.md](ARCHITECTURE.md) §16 "ClickHouse capabilities"). Next: a
  design that proves one row (for example a key the user confirms plus a `count() = 1` check in the same mutation), with
  tests on the fixture before `FeatureRefusal(DataEdit)` returns null.
- **2026-12-08 · ClickHouse · import refused.** An INSERT is stored block by block; one that fails part-way keeps its
  blocks (measured: `ClickHouseTunnelImportTests.An_insert_that_fails_part_way_keeps_the_blocks_it_already_stored`) and a
  dropped connection leaves the client unable to tell how much. Next: an idempotent design — one insert per file with an
  `insert_deduplication_token` per block on a table with `non_replicated_deduplication_window` (or a Replicated engine),
  so a retry after an ambiguous failure stores nothing twice — proved with a kill-the-connection test before enabling it.
- **2026-12-08 · ClickHouse · schema compare refused.** DDL has no transaction, a column type change is a background
  mutation, and an engine or key change means creating the table again and copying its data, so an apply script cannot
  fail safely ([ARCHITECTURE.md](ARCHITECTURE.md) §16 "ClickHouse capabilities"). Next: a compare that only shows the
  difference (an `ISchemaCompareDialect` whose apply stays refused), with a fixture test.
- **2026-12-09 · ClickHouse · monitor: replicas.** It sees only the replica that received the request (no
  `clusterAllReplicas` / `KILL QUERY ON CLUSTER`): a query on another replica behind the same address is not listed and
  its cancel reports "no longer running on the server this request reached" (`ClickHouseActivity.cs`, `WhyNotAsync`).
  Next: read `clusterAllReplicas('<cluster>', system.processes)` when the profile names a cluster, kill with
  `ON CLUSTER`, and test against a two-replica fixture.
- **2026-12-09 · ClickHouse · monitor: a missing function is detected only by error code 46.** A proxy that refuses
  `queryID()` with another code still gets the reconnect back-off (`ClickHouseActivity.ProbeAsync`). Unknown whether real
  proxies (chproxy) answer with 46. Next: check chproxy's answer for a refused function and map it if it is distinct.
- **2026-12-09 · ClickHouse · a Dynamic result that blocks runs twice.** Keeping nanoseconds exact runs a result with a
  `Dynamic` column (or JSON for a readonly = 1 user) again as text once its header arrives; a query that finishes before its
  first block (`ORDER BY`, `GROUP BY`, top-N) has then done all its work twice: 1,434 ms against 553 ms for `ORDER BY` over
  10^8 rows (`ClickHouseMeasureTests`, fixture). Next: a pre-flight `DESCRIBE (…)` for statements that are not streamed (one
  round trip, no execution) when a measured share of real results hold `Dynamic`, or a per-profile choice, measured on the
  same shapes.
- **2026-12-08 · ClickHouse · through SSH on macOS refused.** macOS cannot name a loopback connection's process, so the
  forward admits only connections made while connecting; HTTP opens new ones later. Next: an SSH channel per HTTP
  connection (SSH.NET direct-tcpip from the connect callback) instead of the loopback forward, tested on macOS CI.
- **2026-12-08 · ClickHouse · secret redaction masks some non-secret arguments.** By position: `s3` / `gcs` without keys
  lose their format and structure literals, `redis` its structure, `ssh_key BY KEY` its public key — in history only. Under-masking (review 2026-12-09): a URI password holding an unencoded `/`, `?` or `#` (the authority ends there), and credentials in a URL's query string (`?api_key=…`), reach history unmasked.
  Also unmeasured: the `URL`, `_HASH` and `://` triggers make more ClickHouse statements go through the redaction
  tokenizer when history is written. Next: per-function argument counts (mask positions only when the call has the
  key form), and a timing of `RedactSecrets` on the 1 MB document.
- **2026-12-09 · ClickHouse · rename checks left for later.** Not tested on the pinned image: live / window views (in another
  database they refuse the rename, in this one they get a review line; both are experimental types needing
  `allow_experimental_live_view` / `allow_experimental_window_view`, which the test user's profile does not enable). Not
  followed by the token reader: Distributed / Buffer / Merge engine arguments (a review line names such tables), `joinGet`
  on Join tables and lambda parameters; a dictionary's `SOURCE(… QUERY '…')` is followed for dependencies, and for a column
  rename any dictionary whose definition names the column refuses it. Partition-key columns are refused only by the
  server, at the first statement, before anything changes. Next: fixture cases once the image enables the experimental
  view types, and `is_in_partition_key` in the snapshot. Also without an automated test: the rename's refusal when the
  catalog cannot be read (a fake-server case in `ClickHouseRefactorTests`).
- **2026-12-09 · ClickHouse branch · gate runs on a shared, loaded machine.** After merging `dev` (TiDB, SQLite compare,
  Oracle follow-ups): `dotnet test sidecar` (SQL Server and PostgreSQL fixtures up, `QUERITHM_IT_MSSQL_HOST` /
  `QUERITHM_IT_PG_HOST=127.0.0.1`) 7,667 passed, 8 failed — the three `PentestConnStrInjectionTests` socket-host cases (this
  worktree's socket path is over the 108-character limit; they fail the same way on the base commit) and five timing tests
  (`LargeDocumentBuildTests` sqlite / duckdb / mysql, `LargeDocumentTests.Pg_tier2_on_a_10k_line…`, `MonitorTests.B10…`),
  which pass when run alone. Vitest 8,436 passed, 7 failed by its 5 s limit under load; the 7 files pass alone (723 tests).
  ClickHouse, TiDB unit, registry and architecture tests with the ClickHouse fixture: 512 passed. The TiDB integration
  suites, the `--clickhouse` / `--tidb` UI smoke and `cargo audit` were not run here (no TiDB fixture up; CI runs the smoke;
  no Rust change). Next: rerun the gate on a quiet machine from a short checkout path after merging.
- **2026-12-09 · Completion · keystrokes in a 2 MB+ script now always carry its table changes along (unmeasured).**
  Since the long-document fix (a long script's CREATE / ALTER / DROP TABLE changes are read with it in the background,
  `PgDocument.Get`), every document read in the background has them, so each keystroke's part-read
  (`PgDocument.Incremental`) copies the changes after the edit point (`TablesAround`, `ScriptTable.Moved`), which before
  happened only after a request had asked for them (most column completions do). Cost not measured: §14 #5f uses a 1 MB
  script, under the 2 MB background threshold. A schema dump of thousands of CREATE TABLE statements is the case to
  watch. Next: time a keystroke at the start of a 2–4 MB dump of 5,000 tables per engine (the #5f method); if it misses
  #5f's target, move the changes after the edit point lazily (an offset delta kept with the list) instead of copying
  them.

## Verification not yet run

- **2026-12-14 · TiDB, ClickHouse, CockroachDB exposure · gate steps not run locally.** Ran: `pnpm test` (Vitest 8,780 and xUnit 8,064 passed), `pnpm typecheck`, `pnpm gen:contract` (no change), `QUERITHM_IT=1` for the TiDB, CockroachDB, MySQL / MariaDB and PostgreSQL suites on the fixture, `smoke-ui.mjs --tidb` and `--cockroach` (default builds: the picker offers each engine). Not run here: the default and `--oracle` smoke runs (SQL Server's port 14333 held by another project's container), `--clickhouse` smoke and the ClickHouse integration suites (fixture not started), the SQL Server integration suites, `pnpm bench` (no §14 path gained work: both refusals read what the sign-in already returned), `cargo audit` (no dependency change; `Cargo.toml` changed its description only). Next: CI on the push runs all of these; check the default smoke's picker check and screenshots.
- **2026-12-09 · CockroachDB + ClickHouse · the merge of `dev` (ClickHouse D5, saved-schema identity checks) into the
  CockroachDB branch ran only unit suites.** All three dev-setting engines sit behind the flag
  (`EngineSetup.BehindFlag = [TiDb, ClickHouse, CockroachDb]`); contract 1.29.0. Ran: `dotnet build sidecar`,
  `pnpm typecheck`, `pnpm gen:contract`, the SchemaFileChecks / CockroachDb / PgSql / Postgres / EngineRegistry /
  SchemaCompare / Refactor / ClickHouse / TiDb / ArchitectureRules / Contract xUnit filters (non-integration) and the
  engines, editor, explorer, connections, monitor, import, settings, results, refactor, ipc and fixture Vitest files.
  The untrimmed Debug `--self-test` printed both `clickhouse ok` and `cockroachdb ok` (exit 0). Not run: the full
  `pnpm test`, `QUERITHM_IT=1` (CockroachDB, ClickHouse and TiDB fixtures), the trimmed release `--self-test` (CI now
  expects both lines, `release.yml` too), `smoke-ui.mjs` (default,
  `--cockroach`, `--clickhouse`, `--tidb`) and `pnpm bench` (`--cockroach`, `--clickhouse`). Next: run those gates in CI
  or on a quiet machine with the three fixtures up (`--profile cockroach --profile tidb --profile clickhouse`).

- **2026-12-09 · CockroachDB + TiDB · the merge of `dev` (TiDB, SQLite compare, Oracle follow-ups) into the CockroachDB
  branch ran only unit suites.** Both engines sit behind the dev setting (`EngineSetup.BehindFlag = [TiDb, CockroachDb]`);
  `CockroachDbSchemaCompare` forwards dev's new saved-file checks (`CodeTokens`, `ModuleIsOneStatement`,
  `ExpressionRefusal`) to PostgreSQL's. Ran: `dotnet build sidecar`, `pnpm typecheck`, `pnpm gen:contract` (1.28.0), the
  CockroachDb / EngineRegistry / SchemaCompare / DataCompare / PgSql / ImportOutcome / Monitor / TiDb xUnit filters and
  the engines, monitor, import, completion, settings, connections, explorer, results and app Vitest files. Not run: the
  full `pnpm test`, `QUERITHM_IT=1` (CockroachDB and TiDB fixtures), `smoke-ui.mjs` (default, `--cockroach`, `--tidb`)
  and `pnpm bench`. `ResultsPanel.retention.test.tsx` timed out its `beforeAll` once in the batch run and passed alone
  (the machine-load flake below). Next: run those gates on a quiet machine or in CI; a CockroachDB schema compare of a
  saved `.qschema.json` file (dev's `SchemaFileChecks`) needs an integration case on the cockroach fixture.

- **2026-12-09 · All engines · gate runs of the SQLite compare change (and its lead-review follow-ups) that failed only
  on a busy Windows machine.** Other sessions' test hosts, ~38 `dotnet` processes and the Docker fixture held the CPU.
  - On a quiet machine (2026-12-09): Vitest passed 8,550 / 8,550; `dotnet test sidecar` passed 7,039 and failed only the three
    `PentestConnStrInjectionTests` socket cases (this worktree's socket path is over the 108-character limit).
  - In the last full runs, on a loaded machine: Vitest failed 2–8 tests by "Test timed out in 5000ms" or a worker that
    did not start (`ResultsPanel`, `webviewPortability`, `ProfileEditor.oracle`, `profileEditor.ssh-paste`, `lexer`,
    `Dialogs`, `navigation`, `schemaCompare`). Every one of those files then passed alone (13 files, 470 tests).
  - `dotnet test sidecar` (7,109 passed) failed the three socket cases above. It also failed wall-clock gates:
    `ModuleParameterDefaultsTimingTests`, `CompletionCacheTimingTests` (median 1,122 ms against 300), and
    `LargeDocumentBuildTests` (sqlite, duckdb, mysql, oracle). Two more timed out:
    `DataCompareTests.A_cancelled_read_the_server_never_stops…` and `PinnedReadTests.A_read_stopped_by_its_deadline…`
    (pg). Those two passed 3 of 3 alone.
  - The UI smoke (`node scripts/bench/smoke-ui.mjs out/`, ports 1562/1563) passed every step on 2026-12-09, the SQL Server
    deadlock monitor included (it failed on the busy machine the day before).
  - Next: on a quiet machine (or CI), run the full `pnpm test` again. Run the socket cases from a checkout with a
    short path, or move their sockets under the temp directory (a test-only change).

- **2026-12-09 · Oracle · `pnpm bench -- --oracle` not run for the Oracle follow-ups.** The connect query now also reads
  the database character sets and MAX_STRING_SIZE (two scalar subqueries of NLS_DATABASE_PARAMETERS and a
  `LENGTHB(RPAD(…))`, same round trip), and data compare orders text keys that can pass 1,999 bytes in guarded pieces.
  The long-key ORDER BY was measured with sqlplus on the fixture (ARCHITECTURE §16 "Oracle data compare": 0.73–0.84 s
  one item, 0.85–1.14 s guarded pieces, 200,000 rows); #22.oracle keys on NUMBER, so its SQL is unchanged. Not run
  because the bench's UI and engine metrics need a quiet machine and five sessions shared this one. Next: `pnpm bench --
  --oracle` on a quiet machine after the merge; #11cold.oracle and #22.oracle must stay within 20 % of the last
  `bench/results/` run.
- **2026-12-08 · .NET suite · failures on the Oracle follow-ups worktree that its code does not reach.** `dotnet test
  sidecar` on the branch: 11 failed of 7,391 (6,936 passed, 444 skipped), run while four other sessions built and
  tested. Rerun alone: the completion timing tests passed except
  `Tier2CompletionTests.Twelve_thousand_line_proc_completion_latency` (a latency budget); the three
  `Security.PentestConnStrInjectionTests` socket-host cases fail because the test's Unix socket path under this
  worktree's `bin` folder is longer than 108 characters ("invalid length for use with domain sockets"; the PostgreSQL
  ones time out the same way). No completion, tier-2 or connection-string code changed on the branch. Next: run `dotnet
  test sidecar` from the main checkout (shorter path) on a quiet machine after the merge into `dev`; any of these
  failing there is real. Also consider a shorter temp directory for those socket tests so deep worktrees can run them.
- **2026-12-08 · UI tests · timing tests failed on the loaded machine during the Oracle follow-ups gate.** `pnpm test`'s
  Vitest half failed 8 tests (5 s timeouts in `webviewPortability`, `lexer` M4, three ProfileEditor / secrets SSH tests,
  `ResultsPanel.retention`; perf budgets in `semanticProviderPerf` and `completion/perf`) and a rerun of those files
  alone failed 10, a different set (§14 #4b medians 15–30 ms against 15 ms), while four other sessions built and tested
  on the same machine. The branch changes no TypeScript. Next: rerun `pnpm test` on a quiet machine before merging the
  Oracle follow-ups branch; any failure that repeats there is real.
- **2026-12-08 · SQLite, DuckDB · `pnpm bench` flagged #23 (CSV import) as a regression during the completion low-items
  change, which touches no import code.** Two runs each, machine busy (Docker fixture, review agents): #23.sqlite 653.7 →
  1,083.7 / 1,026.0 ms, #23.duckdb 780.6 → 1,503.3 / 1,679.2 ms, all within the 2,000 ms target; #5 and #24 passed on both
  engines and on MySQL (0 regressions), tier 1 #4b 3.48 ms. Not run: `--oracle`, and the SQL Server / PostgreSQL engine
  pass and UI metrics (port 14333 held by another project's container). Next: `pnpm bench -- --sqlite` and `--duckdb` on a
  quiet machine against HEAD's numbers from the same session; if #23 still moves, profile the import with `dotnet-trace`.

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
  (3) Timing tests under load. Failed also when run alone on the loaded machine:
  `Tier2CompletionTests.Twelve_thousand_line_proc_completion_latency` (p95 297 ms), `MonitorTests.B10_a_1000_node_tree_builds_within_5ms`
  (p95 9.8 ms against 5 ms), `webviewPortability.test.ts` (5 s timeout). Passed alone or on another run: `CompletionCacheTimingTests.Declarations_past_the_cache_budget_keep_most_of_their_parses`
  (also failed alone, median 777 ms under load), `CompletionBudgetTimingTests.Chained_ctes_eight_by_thirty_per_engine`
  (tsql),
  `CompletionBudgetTests` nested derived tables, `LargeDocumentTests` PG tier 2 10k lines, `SessionDeferralTests`,
  `SqliteMetadataTests`; Vitest 5 s timeouts (ProfileEditor files), each green alone. 2026-12-08 (a UI-only change, in
  a full `vitest run` after a full `pnpm test`): `perf.test.ts` "tier-1 completion while typing … 458 KB line: tsql"
  (§14 #4) and `webviewPortability.test.ts` failed once, both green alone (16/16). A later full run (review agents
  probing at the same time): 7 `perf.test.ts` cases (#4b 5,000-table schema on five engines, #4 458 KB line, the
  unclosed `$$` body), `lexer.test.ts` "M4 … total character cap" and `FontSettingsPage.test.tsx` "a preset sets all its
  values" failed; the three files passed alone (100/100).
  (4) CI flakes on `dev` (runs 47886148504 and 47891194214, 2026-12-08), one each, in code those branches did not change:
  `MonitorHardeningTests.L4_a_server_that_accepts_the_login_and_then_stalls…` (ubuntu-24.04, its 5 s wait for the
  thread-pool resume), `Tier2CancellationTests.A_cancelled_request_on_a_1_mb_document_ends_within_50_ms` (mysql,
  macos-15-intel: "cancelled at 427 ms, only 2 of 5 runs were still going"), and
  `Integration.MonitorMatrixTests+SqlServer.C2_C3_a_kill_while_a_job_holds…` ("Gone: The session already ended").
  Each passed on the other run. Run 47963052322 (all jobs green) had one 33 ms+ frame in #36frames (target 0; the job
  does not fail on it). `MonitorHardeningTests.K19` (windows-latest, the first kill refused in 6 ms): its fixed target id
  (500) could be one of the monitors' own fake connections, whose ids come from one counter shared by every test in the
  process; the kill tests in that file now reserve their target ids from that counter (`FreeId`). Other test files
  with fixed session ids next to `FakeDbConnection` were not checked. Next: grep the monitor tests for fixed `Row(n)`
  kill targets and reserve them the same way; loop C2_C3 against the fixture to find what ends the session early.
  (5) `Phase1CompletionTests.A_faulting_document_scan_answers_as_if_nothing_switched` failed once in a full
  `pnpm test` (2026-12-08, a UI-only change): its `LogDebug` threw "Cannot write to a closed TextWriter", so a logger it
  shares writes to a `StreamWriter` another test already disposed; the class passed alone (183/183). Next: find the
  test that disposes a shared log writer (grep the tests for `StreamWriter` / `AddProvider` with a file or console
  writer) and give each its own; loop the class inside the full run.
  The main-checkout gate on merged `dev` (2026-12-08): Vitest 8404/8404, `dotnet test sidecar` 6807 passed, 2 failed
  (the PostgreSQL socket cases of (1)). Next: run `pnpm test` on an idle machine and drop what passes.
- **2026-12-07 · Shell keyring and credential relay: Tauri's own argument decoding untested.** The `relay_rpc` tests
  (`src-tauri/src/ipc.rs`, fake sidecar) and `keyring.rs` `os_keyring_round_trips_what_the_shell_stores` (real OS vault)
  passed on Windows, macOS and Linux (GNOME keyring) in CI run 47963052322 (2026-12-08). Still untested: Tauri's own
  argument decoding for the registered commands. Next: a `tauri::test` mock-runtime case per command that sends a
  malformed argument and expects a refusal.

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
- **2026-12-03 · Tab strip option A (ARCHITECTURE §16 "Active tab surface").** Not run: the new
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

- **2026-12-03 · Explorer Collapse all.** Not run: the new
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
  the DuckDB SignInMatrix flake (fixed 2026-12-07, `FileHelperModeTests`). PostgreSQL, MySQL / MariaDB, Oracle and the file engines passed. Next: free port
  14333, `node scripts/bench/gen-schema.mjs --apply`, run again.
- **2026-12-06 · Completion Phase 2 slice 1a (scoped find usages).** Slice 1a's run: the §14 bench (entry under
  Completion and metadata). Full `vitest run` 8130/8131: `webviewPortability.test.ts`
  timed out at 5 s once and passed alone (3/3); no TS file changed. Full `dotnet test sidecar` 6620 passed, 2 failed:
  `MonitorTests.B10_a_1000_node_tree_builds_within_5ms` (timing, passed alone) and the DuckDB SignInMatrix flake (fixed
  2026-12-07: a closed tab's metadata read held the file with writes allowed; `SessionManager.WaitForHelpersAsync`,
  `FileHelperModeTests`). Next: run `MonitorTests.B10…` again on an idle machine.
- **2026-12-07 · `PentestConnStrInjectionTests` fail in a deep git worktree (Windows).** In
  `.claude/worktrees/fix-rename-refactor-69f870` the three socket-host cases failed: the test's Unix socket under
  `bin/Debug/net10.0/qpt1m-*/mysql.sock` is longer than the 108 characters Windows allows ("is of an invalid length for
  use with domain sockets"); the PostgreSQL pair times out the same way. Not related to the change being tested. Next:
  make the socket under `Path.GetTempPath()` with a short name, or run the suite from the main checkout.
- **2026-12-03 · Timing tests that failed under load** and passed on another run or alone; run again on an idle machine:
  `Tier2CancellationTests` (1 MB, the failing engine varies), `CompletionCacheTimingTests.Declarations_past_the_cache_budget_keep_most_of_their_parses`
  (over 300 ms with the old and the new key logic alike), `src/editor/__tests__/semanticProviderPerf.test.ts`.
  2026-12-06: the CompletionCacheTests one failed again in the full run and once alone (354.8 ms median), and at HEAD
  in a clean worktree on the same machine (341.7 ms), then passed alone; slice 1b touched no T-SQL code. 2026-12-07 (memory audit fixes, no T-SQL change): failed in the full run and alone (321.4 ms median); `LargeDocumentTests.Pg_tier2_on_a_10k_line_plpgsql_function…` failed in the full run (edited max 847.5 ms) and passed alone.
