# Open items

The one list of work left for later (CLAUDE.md §8). One entry per item: when it was found, the area, what is open and
why, where, and the next step with how to verify it. Remove an entry in the change that finishes it.

## Left by the open-items work (2026-12-15)

Found while the entries above were worked through (agents' reports, six review rounds, the UI smoke), and not fixed.

- **2026-12-15 · All engines · a transaction opened inside a failed run.** A run that waited behind one whose open transaction the server ended is refused now; when that transaction was opened by the failed run itself (`BEGIN; UPDATE …`), no transaction was open at its start (`ExecutionService.cs`, `txWasOpen`), so the waiting run still commits on its own. The webview refuses a second run on a busy tab, so only direct RPC calls reach it. An import also does not notice a transaction lost while it is being prepared. Next: the transaction state per batch; `CancelRecoveryTests` cases.
- **2026-12-15 · All engines (notebook) · a database switch between two cells of Run all** moves the remaining cells to the new database: the tab is neither busy nor sending between cells (`src/notebook/runtime.ts` `runCells`). Next: refuse the switch while Run all runs, as for a run being sent.
- **2026-12-15 · TiDB · schema compare: foreign keys around a table left as it is.** When a confirmed rename is refused because a computed clustered key reads the column, the whole table is left out, but foreign keys that need a change there are still dropped, and their ADD then fails outside a transaction: the table's own key when the table it references renames the referenced column, and another table's key to a column the left-out table was to get. A selected view that reads such a column fails without a warning. Where: `MigrationScriptBuilder.Build`, the foreign key loop (`plan == null`). Next: keep the set of left-out tables, emit neither drop nor add for such a key and say so, and map `RefColumns` through confirmed renames; a `TiDbCompareRulesTests` case per form.
- **2026-12-15 · CockroachDB · schema compare leftovers.** (1) `ALTER PRIMARY KEY` keeps the old key as a unique index, so the next compare shows it (the script warns). (2) A changed UNIQUE constraint is dropped with `DROP CONSTRAINT`; CockroachDB may want `DROP INDEX … CASCADE` (not checked). (3) A type change of a hash-sharded key column is not refused up front (not checked). (4) A computed column outside the key is dropped and added again for a rename or nullability change the server would take as it is. Next: run (2) and (3) on the fixture.
- **2026-12-15 · CockroachDB · a snapshot cached before the length fix keeps `text(44)`** for a `STRING(40)` column until a full refresh, and grid edits of it fail until then. CockroachDB was behind the dev setting in v0.1.9, so only development stores have one. Next: nothing, unless a build with CockroachDB shipped before the fix.
- **2026-12-15 · PostgreSQL, CockroachDB · Apply on overloads: narrow cases.** (1) With no schema snapshot loaded when Apply runs, a script that drops the bound function and leaves one overload can bind the tab to that overload (`src/app/actions.ts` `bindNewId`). (2) An overload of the same name created by someone else within 30 s of the apply can be taken for the new object. (3) The flow is tested with a fake sidecar; on a server only the reads are (`RenamedObjectDefinitionTests`). Next: for (1) read the ids of that name before the run; try DROP + CREATE of `f(int)` beside `f(text)` in the app.
- **2026-12-15 · PostgreSQL · renaming a materialized view uses `ALTER VIEW`** (`PostgresSchemaCompare.RenameObject`); whether PostgreSQL refuses that is not checked (CockroachDB does, and is fixed). Next: run it on the fixture.
- **2026-12-15 · PostgreSQL, MySQL · Cancel through SSH on macOS not checked.** Both drivers cancel over a second connection, which the forward refuses on macOS for TiDB and CockroachDB (refused there with the reason now). Next: a forward without peer ownership in the cancel tests; refuse or ticket the connection.
- **2026-12-15 · SQL Server · rename review line shown too often.** `TSqlReferenceFinder.SelectList` counts scalar subqueries' select lists, so "check what reads …" can show for a view that needs no look. Next: skip nested query expressions, with a `RenameOutputColumnTests` case.
- **2026-12-15 · DuckDB · one UPDATE at each store open** re-reads index rows without their constraint flag (`LocalStore`); its share of the cold start is not measured. Next: time it on a store with 10,000 index rows.
- **2026-12-15 · Results grid · two costs and one side effect.** Glide's double-click auto-size uses the raised width cap, so a long text column can go past 500 px once another column is wider (§12). `growForStaged` checks every inserted row for each column without a NULL yet, on every staging change (not measured for a paste of 50,000 rows). Next: clamp the auto-size; time that paste.
- **2026-12-15 · Editor · uses in a late flush.** An accepted suggestion written early (the list did not answer in 5 s) can be missed once when the list answers later (`src/editor/usage.ts`; ranking only). Next: nothing, unless ranking looks wrong.
- **2026-12-15 · Engine marks · some pairs are close in colour.** PostgreSQL / MySQL teal 0.046 and DuckDB / ClickHouse 0.048 by OKLab distance (the test's limit is 0.04); the shapes differ. Next: the owner's call.

## Release notes for the next version (2026-12-14)

- **2026-12-15 · Release notes for the next version · lines to write when the file exists** (latest is `docs/release-notes/v0.1.9.md`). Fixes: "Windows: the Querithm icon on the desktop now shows the whole logo"; "CockroachDB: a text column with a length limit can now be edited in the grid and scripted"; "PostgreSQL: Script as DROP no longer drops a trigger that was renamed"; "Compare with the server and Apply now read the object that has the name today, not one renamed away"; "The suggestion list now says when the schema is loading or the server is not connected". Editor: "The column list now opens by itself after WHERE, AND, OR, ON, ORDER BY, GROUP BY and in the select list."; "Primary key columns are listed first."; "After JOIN, the list shows the tables that join to your query first, with the whole ON condition, also through a table in between and for CTEs and temporary tables. If your SELECT already says `c.name`, the table and the alias `c` are picked for you."; "After ON `o.customer_id =` the matching key comes first."; "Remember this join: if your database has no foreign keys, put the cursor in an ON condition and choose it from the light bulb. Querithm then offers that join everywhere. See or remove them in a table's menu, Remembered joins."; "Start with the column: in a new SELECT, type two letters of a column's name and Querithm offers it with its table. Accept it and the FROM is written for you; in a query that has a FROM, the right JOIN is. Turn it off in Settings, Editor, Offer columns of tables not in the query."; "Surround With: select SQL and press Ctrl+K Ctrl+S to put it in a CASE, a subquery, a CTE, a transaction, TRY … CATCH and more. Your own snippets can do it too: write $SELECTEDTEXT$ where the selection goes."; "Type a dot and a word after a column to wrap it: `Total.sum` becomes `SUM(Total)`, `Status.isnull` becomes `Status IS NULL`, and `dbo.Orders.select`, typed where a statement starts, becomes a SELECT. Turn it off in Settings, Editor, Postfix completion."; on its own line, as it changes a habit: "Enter now always starts a new line while a suggestion list is open by itself. Press Tab to take the top suggestion, or the arrow keys to pick one." Changed behaviour, each on its own line: a run or COMMIT that waited while the server ended the transaction is now refused; overwriting a changed row on Production shows the SQL first; the connection or database of a tab cannot be changed while it is connecting or sending a run; ClickHouse `OPTIMIZE … FINAL` asks first; TiDB and CockroachDB through SSH are refused on macOS; CockroachDB profiles with capital letters in a Unix socket path ask for the password once more. Next: write them into that file; remove this entry then.

## Activity monitor: what is left of its plan (2026-12-15)

The plan (`docs/plans/activity-monitor.md`, B0–B9) is done and removed: health, Query Store, alerts, S2 and S11. Left open:

- **2026-12-15 · Activity monitor · not run at this revision on macOS, and no packaged-app smoke on either OS.** On Windows the monitor bench and the 20-minute soak ran (2026-12-15: four monitors with alert rules on, tick lag p95 at most 15 ms, no pane in error, heap +17.9 MB against a 32 MB limit, no connection left; `bench/results/2026-12-15-09-08-50-monitor-soak-windows.json`); this machine has no Rust toolchain, so no installer could be built here. Next: on macOS, `QUERITHM_BENCH_MONITOR=1 dotnet test sidecar --filter MonitorBench`, then `QUERITHM_IT=1 QUERITHM_SOAK_MINUTES=20 … --filter MonitorSoak`; on both, install the CI build and walk the Activity tab (sessions, kill, Health, Query Store, Alerts, close: no `Querithm Monitor` connection left on the server).
- **2026-12-15 · CI · the opt-in `monitor-extra` job has not run on a runner.** The job (`.github/workflows/ci.yml`, input `monitor_extra`) and its fixture exist and every test passed on Docker Desktop on 2026-12-15 (1,000+ sessions, PostgreSQL standby, SQL Server availability group, skewed clocks). On Linux `skewed-client.mjs` uses the host network, which was not tried. Next: dispatch CI on `dev` with `monitor_extra`.
- **2026-12-15 · Activity monitor test (SQL Server) · the availability group case failed once in eight runs.** `MonitorExtraTests.SqlServerAvailabilityGroup.HE6…`: the alert did not become Resolved within 150 s. Inferred, not proven: `secondary_lag_seconds` of a resumed copy kept counting (5, 8 s seen) until the primary committed again, over the test's 5 s threshold. The test now keeps committing while it waits (2 of 2 since). If that is the cause, an idle primary can also hold a user's lag alert for a while. Next: log the DMV row beside the alert state when it fails again.
- **2026-12-15 · Activity monitor (Azure SQL Database, Managed Instance) · not tested.** Query Store reads the connected database only there (that shape is tested against SQL Server 2022, QS5); Health is off on Azure SQL Database with the reason. Next: one run against a real Azure database when one is at hand.
- **2026-12-15 · Activity monitor · health on SQL Server and PostgreSQL only.** MySQL / MariaDB, Oracle, TiDB, ClickHouse and CockroachDB say so in the pane; their replication state (`SHOW REPLICA STATUS`, `V$DATAGUARD_STATS`, `system.replicas`) and Oracle tablespace use are the natural next measurements. Next: `IActivitySession.HealthAsync` in those providers, thresholds in `HealthRules`, and `AlertRules.Unavailable`.
- **2026-12-15 · Monitor bench (SQL Server, active churn, Windows) · the session query is over its 100 ms target.** p95 169 ms, median 142 (`bench/results/2026-12-15-18-56-03-monitor-windows.json`); 175 ms earlier that day, 212 ms on 2026-10-29, 88 ms on Linux. The other engines and the idle case pass (SQL Server idle 53 ms). The query is unchanged. Next: read it on Linux CI before looking at the query.
- **2026-12-15 · Alerts · the same rule changed in two Activity tabs at the same instant.** A save sends the whole rule, so one change overwrites the other (the stale re-send within one tab is fixed). Next: a contract change that sends only the changed field.
- **2026-12-15 · Alerts · a paused monitor whose reconnect is refused at sign-in still fires "Connection lost"** (`ActivityMonitor.AlertStopped`). Left as it is, because the monitor stops for good there. Next: decide whether Paused should keep it quiet.

## CI run fixes: monitor blocked rows and the 1 MB cancel test (2026-12-14)

Left open by the change that fixed CI run 49264482470 (`integration-and-bench`: `MonitorIntegrationTests+SqlServer.B1…`; `test (macos-15-intel)`: `Tier2CancellationTests…(mysql)`).

- **2026-12-14 · CockroachDB monitor · a session may show as blocked in a tick that read it idle.** SQL Server, MySQL and TiDB keep blockers only for a row with a running statement; the same rule could hide a real wait here: portals of the extended protocol are not committed inside the statement (`conn_executor_exec.go`), so their commit may wait on a lock with no `cluster_queries` row (inferred). Next: on the fixture, hold a lock and commit from an extended-protocol client, and check whether a waiter shows in `cluster_locks` with no `cluster_queries` row; apply the rule in `CockroachDbActivity.BuildSessions` only if it never does.
- **2026-12-14 · TiDB monitor · a blocker is named by its session id without its server.** The waiter's side is keyed by server and id since 2026-12-15; `ActivityRow.BlockedBy`, `BlockingGraph`, the tree and the banner still hold a bare id, so in a cluster the blocker can be the wrong server's session with that id. Next: a contract change (instance beside the id), then `TiDbClusterTests`.
- **2026-12-14 · `Tier2CancellationTests` 1 MB · the "stopped after more than 50 ms" variant is still a load flake.** The fix re-measures the cancel point once when fewer than 3 of 5 runs were still going (runs faster than the uncancelled measurement); the other way this test fails under load, a median stop over 50 ms (entries above), is unchanged. Next: watch the next CI runs on macos-15-intel; if the mysql row fails again, read its "again at … ms" output line.

## Engine marks in place of vendor logos and text badges (2026-12-14)

- **2026-12-14 · Palette · not checked with a screen reader.** The list has listbox / option roles and `aria-activedescendant` since 2026-12-15, tested in jsdom only. Next: NVDA on Windows: the selected row and its engine are read once.

## Results grid: key and link signs in the header (2026-12-14)

Left open by the change that draws a key / link sign in place of the P / F / PF letters before a header name (ARCHITECTURE "Header marks").

- **2026-12-14 · Results grid · drawing checked at one scale only.** The key sign, the NULL chip and the fill handle were looked at in a smoke screenshot (dark theme, 100 %, 12 px) on 2026-12-15 and read well. Not looked at: 125 % / 150 % scale, the light theme, a foreign-key sign, the 9 px and largest fonts, and the Go to column band under the Explorer flyout and the search box. Next: look at those in the app.

## New logo (2026-12-10)

- **2026-12-10 · Download site (querithm-releases) · two cosmetic leftovers.** The primary button's gradient still ends in the old logo's indigo `#4f46e5` (`style.css`), and the site's SVG favicon is the full drawing, soft at 16 px, where the app uses `docs/brand/querithm-mark-16.svg` (`favicon.ico` is already the pixel-fit one). Next: ask the owner whether the site's accent should follow the new blues; point `<link rel="icon" type="image/svg+xml">` at a 16 px-grid SVG.

## Grid edit: one Prod dialog and the fill handle (2026-12-10)

Left open by the change that makes the grid's SQL review the Production confirmation and adds the fill handle (review round 1).

- **2026-12-10 · Results grid · the largest fill blocks the UI a little over its target.** 100,000 cells take a median 113–116 ms under Node on a quiet machine (§14 row `40fill`, target 100 ms; `setCells` alone 84–91 ms). Not measured in the browser. Next: a Performance-panel trace of that fill; if it is over 100 ms there too, lower `MAX_FILL_CELLS` (`src/results/fill.ts`) to 80,000 or stage in slices.

## Completion and metadata

- **2026-12-16 · MySQL, DuckDB · 3 wrong top rows left of the completion benchmark's 2,714** (ARCHITECTURE §14 `43tab`; every case is in `bench/results/2026-12-16-14-05-38-windows.json`). (1) MySQL (2): `FROM t USE |` is read as the statement `USE db` until INDEX is written, so the index hint is not offered: `scanner.ts` `case "USE"`. (2) DuckDB (1): `CREATE TABLE t ⏎ A|` offers `ALTER TABLE …`, not AS. Verify each by `43tab` falling and a case in `follow.test.ts`.
- **2026-12-16 · PostgreSQL, CockroachDB · a view's columns still say NULL outside the completion list.** Their catalog keeps no NOT NULL for a view, so the list leaves it out in both tiers; the hover, the details beside the list (`src/editor/hoverMarkdown.ts` `columnLines`, `columnsTable`) and the column picker (`ColumnPickerDialog.tsx:73`) say it. Next: pass `knowsNull` (`complete.ts`) to them, with a case for each.
- **2026-12-16 · All engines · completion does not offer some keywords that can follow** (`src/editor/completion/follow.ts`). The rules know more than the lists hold: Oracle's `JSON_VALUE(… NULL ON ERROR)` and SQL Server's join hints (`INNER HASH JOIN`) are not offered at all. Nothing wrong is inserted. Next: add them to `keywords.ts` when one is asked for, with a case in `follow.test.ts`.
- **2026-12-16 · All engines · typo guesses at a right word no list of the product has.** Of about 165,000 positions in 326 to 407 common SQL words an engine, 138 still list a near name (395 before): words of another engine (`greatest` on SQLite), server-side names (`stats_mode` on Oracle), ClickHouse's own built-ins, which only the server lists. Nothing is hidden by it: such a list shows only where nothing matches. Next: take ClickHouse's names from the answer of `ClickHouseBuiltins` once it is there; check with `43guess`.
- **2026-12-16 · Tests · two tests of `columnFirst.test.ts` have fixed time limits** ("a wide schema of varied names" 25 ms, "of a large schema is worked out in slices" 50 ms a list), as `joins.test.ts` had, which failed beside other builds. Next: count work as `perf.test.ts` and `joins.test.ts` do (§16 "Timing tests that count work"), and see them fail with their fix undone.
- **2026-12-16 · Editor · two latency targets are in no bench metric.** §14 #4c (typing on one 458 KB line) and #38 (semantic colors of a viewport) are timed only by `perf.test.ts` and `semanticProviderPerf.test.ts`; the suite counts their work since the times failed beside other builds (§16 "Timing tests that count work"), and asserts the milliseconds only with `QUERITHM_PERF_STRICT=1`, which nobody runs on a schedule. Next: give both a metric in `scripts/bench/run.mjs` beside `4b`; check that the 20 % rule reports them.
- **2026-12-16 · All engines · completion benchmark: limits.** (1) Its latency numbers were read with other builds running: `43tier2large` read 37–120 ms in five runs of the same code, so its 20 % rule can fail by load alone; `#4b` read 6.8–18.3 ms (target 5) on unchanged code the same day, so the rules of `follow.ts` and slice C5 were measured with old and new code alternating in one process instead (medians within 0.4 ms). Next: one run on a quiet machine before a slice compares times, and more samples for that metric if it still swings. (2) It scores the list after tier 2's answer, not the tier-1 list of the first 120 ms, and an empty usage history. (3) PostgreSQL's, MySQL's, Oracle's, ClickHouse's, CockroachDB's and TiDB's queries are checked by name only: no parser of theirs runs in process. Next: a `QUERITHM_IT=1` fact that creates each schema on the fixture and explains the queries. (4) `43tab` does not know every grammar rule (`grammar.ts`): a keyword it cannot judge counts as right.
- **2026-12-16 · All engines · joins: what is left (slice 3).** (1) The ER diagram draws foreign keys only, not the user's joins. Next: add them there as dashed lines from `SchemaIndex.declaredJoins`. (2) A join is remembered by the names of its tables: a rename in the database leaves it unused, and nothing says so. Next: mark such rows in the Remembered joins list. (3) Tables of another database are joined only where the statement names them (ON): `JOIN |` does not list them (C6), and a join across two databases cannot be remembered. (4) In a schema sent by name, a join by column name to a table not read yet is missing until something reads that table (`customers c JOIN |` does not know that `visits.customer_id` points at it). Next: let tier 2, which has every column, name such tables. (5) After `JOIN (a JOIN b ON …) ON |` only the first table inside the parentheses is known (`scanner.ts` scopes a join inside parentheses to them), so a condition on `b` is not offered. Next: give a parenthesised join the scope of the query it is in, with the column lists of both positions tested.
- **2026-12-16 · All engines · column-first completion: what is left (slice 4).** (1) #43before5 is 26.8 % against a target of 15 %, of which 15.5 points are the first letter, where nothing is guessed. Next: set the target from the second letter on, or try one letter after an alias and count the wrong first rows (`43foreign`: 177 positions against a target of 90; all of them after an alias two tables could have). (2) A column of a derived table, a table function or a CTE written further on is not offered, nor any in `UPDATE … SET` before its FROM or in a WHERE typed first (`columnFirst.ts` placeFor). (3) The UI steps (accept, cursor, undo) were run once on an in-memory SQLite database through the bridge, not inside `smoke-ui.mjs`. Next: add them there. (4) The join written is a LEFT JOIN also where every row has its partner, because the snapshot does not say whether the engine ever checked the key (SQL Server WITH NOCHECK, PostgreSQL NOT VALID, Oracle DISABLE or NOVALIDATE, MySQL's `foreign_key_checks = 0`). Next: a flag on `SnapFk` read with the keys, and a plain JOIN over a checked one in a NOT NULL column (`columnFirst.ts` joined; `ForeignPlace.keysHold` is there for it); the contract changes with it. Also a key over a column that is unique but not the primary key counts as several rows on MySQL, TiDB and SQLite: `IndexInfo` does not say whether an index leaves rows out. And on Oracle a primary key that is RELY DISABLE NOVALIDATE is sent as a primary key (`SnapColumn.pk`, `IndexInfo.isPrimary`; seen on 26ai with two rows of one key), so a join to it counts as one row where it may repeat them: the sidecar knows it (`IndexRow.NotAKey`), the snapshot leaves it out. Next for both: send `NotAKey` with the index. (5) A query with a form `levelNames.ts` does not read (a FROM inside a call, WITH ROLLUP, FILTER, a window's frame, a subquery that writes the same name bare) gets no row when the new table has one of its words. Next: read a form more when the benchmark or a user misses it, with its shape in `addedJoins.test.ts` first.
- **2026-12-16 · Several engines · surround with and postfix completion: what is left (slice 6).** (1) Postfix words are offered only for a column tier 1 knows: none for a `#temp` table's columns, or before FROM is typed. Next: take tier 2's columns of the operand's table when its answer arrives. (2) MySQL / MariaDB have no IF … END IF surround, because TiDB shares the dialect: a snippet names a dialect, not an engine. (3) The new `smoke-ui.mjs` step has not run inside the whole smoke; the same steps passed on an in-memory SQLite database through the bridge.
- **2026-12-16 · Completion · small faults left by the last review of slices 2 to 4.** (1) PostgreSQL `SELECT id FROM cust o FOR UPDATE OF o|` puts ON first and offers no alias. (2) `SELECT * FROM orders WHERE orders|`: a longer table only tier 2 sends (`orders_old`) stood above `orders` with a simulated tier 2; not seen with the real one. (3) DuckDB refuses a select-list alias in HAVING without GROUP BY, and it is offered. (4) Oracle 26ai takes one there and none is offered (older versions refuse it). (5) SQL Server `UPDATE TOP (5) o|` offers no table and no alias, `DELETE TOP (5) o|` puts OUTPUT first, MySQL `DELETE QUICK o|` ORDER BY. Next: a case for each in `ranking.test.ts`.
- **2026-12-14 · All engines · column suggestions: what is left.** `SELECT ` + Tab inserts the top function where Tab indented before; MySQL `DO CASE WHEN a THEN ` opens no list; DuckDB `SELECT *, t.* EXCLUDE (a)` in a derived table gives no columns in tier 1 (tier 2 covers it).

- **2026-12-14 · All engines (UI) · the longer engine lists are not looked at in a browser.** With CockroachDB, TiDB and ClickHouse exposed, the Connect to a database dialog's "Connect to a server…" card (`ConnectDialog.tsx:648`) names seven engines and may wrap to about three lines beside the one-line file card; the welcome tagline and the empty Explorer text grew too. Vitest checks the text only. Next: look at the default `smoke-ui.mjs` run's screenshots and its layout audit (CI runs it; locally SQL Server's port 14333 was held by another container) and shorten the card text if it crowds.

- **2026-12-08 · All engines · suggest details pane: its render cost has no target and no bench metric.** Measured once by a scratch script ([ARCHITECTURE.md](ARCHITECTURE.md) §14 #4e: +5–6 ms median per arrow move, +2–6 ms per keystroke while the list is open). Next: a UI bench metric (keydown → next frame, pane on against off) and a target; if it misses, profile the details render.

- **2026-12-08 · MySQL / MariaDB · name rules tier 1 still does not read.** Completion reads `"x"` by the server's ANSI_QUOTES since 2026-12-15 and compares names by `lower_case_table_names` in both tiers since 2026-12-16. Left: highlighting, hover and signature help still lex `"x"` as a string; a `SET sql_mode` typed in a tab is seen by neither tier. Next: pass the snapshot's lexer options to those callers of `getStream`, with a case each.
- **2026-12-08 · Several engines · nits left by the completion low-items review.** (1) MySQL tier 2 does not read NO_BACKSLASH_ESCAPES: `'C:\'` lexes with backslash escapes there (`MySqlCatalog.NameRulesAsync`, one more `NameRules` flag). (2) `DocModel.ParsedTexts` keeps cache keys alive after the shared parse cache evicts them (bounded by each open document's declaration text; not measured). (3) DuckDB `COLUMNS(E'…')` or a dollar-quoted pattern is read as the raw text between the outer quotes. (4) `CREATE TABLE [##g]` (bracketed) in a procedure is not seen as global after GO. (5) PostgreSQL `(t).*` in a derived table or CTE counts as one unnamed column (`PgResolver.StarColumns`). Next: a case each in `Tier2LowItemsTests` / `MemoryAuditLanguageTests`.
- **2026-12-08 · Several engines · nits left by the review of the Gemini follow-up fixes.** (1) Oracle: an unaliased `emp@remote` hides `app.emp.|` of a local `APP.EMP` in the same FROM (`PgTier2Completion.Qualified`). (2) T-SQL: a request that checks `DocModel.IsForgotten` just before lang.forget sets it can leave one parse in the shared cache until a sweep. (3) Tests: the cancelled empty-prefix case in `CompletionFilterTests` passes on the up-front check; no SQL Server case for a clustered or columnstore index keeping its columns. (4) MySQL lower_case_table_names = 0: only information_schema is read in any case, measured on MySQL 8.4, not MariaDB 11.8. (5) `src/editor/completion/scanner.ts` `withLexOptions`: a store subscriber that lexes other MySQL text inside a completion call would get the ANSI variant (not reproduced). Next: a case each.
- **2026-12-16 · Several engines · leftovers of strict name resolution (completion Phase 2 C4).** (1) SQL Server: a database with a case-sensitive collation still resolves names in any case, because the snapshot does not hold the collation. Next: read `DATABASEPROPERTYEX(DB_NAME(), 'Collation')` with each refresh into `NameRules` and set `SchemaIndex.nameMatch` and the T-SQL `SchemaIndex` comparer by it, with a case-sensitive database on the fixture. (2) lower_case_table_names = 0, measured 2026-12-16: MariaDB 11.8 finds a CTE in any case (`WITH Recent … FROM recent`), where completion offers no columns, and MySQL 8.4 runs `CALL SHOP.p()` for the database shop, where signature help shows nothing; both tiers read the two products alike. Next: the product (the snapshot's `serverVersion`) in `NameRules`, with both statements in `MySqlCaseTests`. (3) PostgreSQL family, Oracle, ClickHouse: two columns of one table that differ only in case (`"Id"` and `id`) are two items in each tier but one row in the merged list (`mergeKey`, `src/editor/providers.ts`; two tables are two rows). Next: key catalog columns by their spelling there too. (4) The highlight of a name's other occurrences (`provideDocumentHighlights`) ignores case on MySQL whatever `lower_case_table_names` is. Next: use `nameKey` with the schema's `nameMatch` for names in a table position.
- **2026-12-16 · Several engines · leftovers of tables in another database (completion Phase 2 C6).** (1) MariaDB 11.8: a derived table sees nothing of the queries around it (`WHERE EXISTS (SELECT 1 FROM (SELECT … WHERE o.cid = c.id) d)`: "Unknown column"), and ClickHouse 26.8 refuses the same where that derived table is joined to another; completion offers those columns, as MySQL 8.4 and the others take them (`CompletionOnServersTests` fails when one of the two starts to). Next: the product in `NameRules`, as for C4 (2) above. (2) SQLite and DuckDB: the tables of an attached database (`ATTACH … AS aux`, `aux.t`) offer no columns, because the snapshot reads only the session's own file. Next: list attached databases' objects in the session's own view. (3) The database list an index holds is the one its snapshot was built with: a database created since is known after the next refresh. Next: rebuild the indexes when `refreshDatabases` brings a new list. (4) Reading a large other database is not measured (M24 below has the cost of a 10,000-table snapshot). (5) A list of column names after a table's alias (`FROM orders o(a, b)`) is not read: the table's own names are offered, and `JOIN |` writes them into its condition (column-first offers nothing there). Next: rename the columns in `scanner.ts` `TableInScope` and `PgScopeBuilder`, with a case for PostgreSQL and DuckDB.
- **2026-12-16 · PostgreSQL family · edits of a 2 MB+ script that still read it whole.** §14 #5g; i5-1335U, Release, busy
  machine. (1) One statement that holds more than half of the script (a data load written as one `INSERT … VALUES`, an Oracle
  package body): 162–259 ms median, 229–438 ms p95 per key inside it at 2 MB (PostgreSQL, Oracle), because a document is read
  in part only from statement to statement (`PgDocument.Incremental`, `to - from > text.Length / 2`). (2) An edit that opens
  something nothing after it closes: `(` on PostgreSQL, CockroachDB, DuckDB and ClickHouse, a quoted name (`"`, a backtick), a `$$` body: 180–530 ms,
  once on the edit and once when it is closed; the editor closes brackets and quotes by itself, so it takes a paste or an
  undo. Next: (1) let a tokenizer be read from inside a statement, at a token outside strings, and only split again; (2)
  nothing until a user meets it.
- **2026-12-16 · SQL Server · a quote typed at the start of a 4 MB script.** p95 222–307 ms (2 MB: 137 ms, a letter at 4 MB:
  at most 92 ms): `SqlLexer.LexIncremental` lexes on to the end when every later string turns inside out. Next: answer a
  cursor in that string from the region alone, as `PgDocument.At` does (§14 #5g), in `DocModel.Get`.
- **2026-12-16 · All engines · the text of a script on each `lang.complete`.** A 2 MB request takes the JSON-RPC layer a
  median 25–31 ms (p95 80 ms), 16 MB 129–171 ms (`GuardedJsonFormatter` reads the message twice: its shape, then the
  request), more than the answer itself now (§14 #5g); the webview's side is not measured. Next: measure `getValue` +
  `JSON.stringify` + the shell's relay at 2 MB, then decide whether a keystroke should send the change only.
- **2026-12-16 · All engines · leftovers of the large-schema mode (completion Phase 2 slice 7b).** Measured with fake schemas,
  real SQLite and DuckDB files of a few tables and the webview's code in node; not with the app on a real server of 100,000
  objects. (1) JOIN items by column name come only from tables whose columns were read, and from the table a column is named
  after (`customer_id` → customers); tables that refer to this one by name without a foreign key are missing
  (`nameJoinIndex`, `src/editor/completion/complete.ts`). (2) `DROP INDEX |` without a table lists only the indexes of tables
  read so far, and says so. (3) The ER diagram refuses more than 2,000 tables of such a schema. (4) On the webview's main thread at 100,000
  objects: one changed object rebuilds the index (about 110 ms), and an Explorer folder with 90,000 rows open is rebuilt at
  every store change (52 ms, `buildTree`); the object palette makes an item of every object per key typed
  (`src/app/Palette.tsx`, not measured). (5) The first full refresh writes `store.db` in about 15 s (170 MB) and the sidecar's
  first load takes 6–7 s, in which tier 2 does not answer. (6) §14 #4b and #4f (tier 1, p95 ≤ 5 ms) have no reading from a
  quiet machine: `pnpm bench -- --tier1` failed both on 2026-12-16 with other builds running (#4b 18–38 ms, #4f 42–57 ms),
  and runs in turns at 100 % CPU load do not settle it: #4b's worst p95 was 3.8–13 ms before this slice and 3.8–39 ms with
  it; the slice's first commit (`2f86007`) and its last swapped places when their order was turned round. #4f's median of
  medians was 48–114 ms before and is 2.6–3.7 ms. (7) Under the same load
  `Dialogs.test.tsx` "routes grid dialogs and lazily loaded wizards" failed in two parallel Vitest runs, one of them full (a lazy dialog not
  there within the 1 s `findBy` waits) and passed alone three times. Next: that bench on an idle machine; a UI smoke run on a generated database of 100,000 tables,
  then (4) by its numbers.
- **2026-12-07 · MySQL / MariaDB · scoped find usages: three shapes left.** `INSERT INTO t (a) SELECT … UNION SELECT … ON DUPLICATE KEY UPDATE a = 1` gives the UPDATE list's `a` to the last operand's table (`StatementScope.OwnerLevels`); the row alias `INSERT … VALUES (…) AS new ON DUPLICATE KEY UPDATE c = new.c` and `DELETE FROM a USING t a …` are not read. Next: a `ScopedReferenceTests` case each.
- **2026-12-16 · SQL Server, PostgreSQL, MySQL / MariaDB, TiDB, CockroachDB, Oracle · joined and self-joined results not run on a server.** Completion Phase 2 slice 1c is unit-tested per engine and runs end to end on SQLite and DuckDB files; Docker was down for the server cases. Next: `QUERITHM_IT=1` on `DataEditIntegrationTests.A_join_and_a_self_join_…`, `MySqlEditImportTests` / `TiDbIntegrationTests` / `CockroachDbDataEditTests` `.A_self_join_shown_by_one_alias_…` (each also checks that a view over a self-join is refused: that MySQL's `org_table` and CockroachDB's plan name the table under a view is documented, not measured) and `OracleEditImportTests.A_joined_result_is_traced_…`.
- **2026-12-16 · Oracle · two facts of ODP.NET not measured.** Which name it gives two equal columns of a join (`SELECT o.id, l.id`; only the plain name is accepted, another reads as out-of-date metadata), and whether `t.*` beside `USING (c)` leaves c out (not predicted). Where: `OracleResultSources`, `ResultTracer`. Next: the Oracle case above prints the names; then accept what it measures.
- **2026-12-16 · DuckDB · a schema the snapshot does not know may be the one a bare name reaches.** A name in two schemas is refused unqualified since slice 1c, but a temporary table created after the metadata was read, or `USE s` with a table made in s since, still traces to the file's table until the next metadata read (seconds later). Where: `DuckDbResultSources.Source`. Next: let `OriginScope` hold the connection's current schema and temporary tables (the provider sees each USE / CREATE TEMP), with a `DuckDbIntegrationTests` case.
- **2026-12-16 · All engines but SQL Server · what the statement structure does not read.** Each gives silence, not a wrong answer (slice 1d): a user-defined aggregate is not known as one (`CallsOf`), so "missing GROUP BY" must ask the snapshot's routines; the columns in `ON CONFLICT ( … )` and after a CockroachDB index hint with an alias (`t@ix AS x`); Oracle `DELETE t` / `INSERT ALL` targets are FROM items only when the caller adds them (`StatementScope.AddTarget`); a DuckDB lambda body glued to its colon (`lambda x:x+c`) and a struct value (`{k:c}`) read as a parameter token. Where: `StatementStructure.cs`, `ColumnReferences.cs`. Next: with slice 5, when its diagnostics need one.
- **2026-12-16 · PostgreSQL, CockroachDB, MySQL / MariaDB, TiDB, Oracle, ClickHouse · where a select alias may be named is from the manuals.** `StatementStructure.AliasesIn` is measured on SQLite and DuckDB only. Next: an integration case per server engine like `StructureFileEngineTests.A_clause_takes_an_alias_exactly_where_the_structure_says`, before slice 5 reports an unknown name in those clauses.
- **2026-12-06 · All engines but SQL Server · rest of completion Phase 2.** Items 2–7 are
  open: [completion-phase2.md](plans/completion-phase2.md#order).
- **2026-12-07 · SQL Server, MySQL / MariaDB, Oracle · `new AS old` in a recreated view not run on a server.** The rewrite is unit-tested per engine (`RenameOutputColumnTests`) and runs on DuckDB files; no integration case runs the script where a second view reads the renamed column of the first, nor MySQL's own-alias union view. The rename preview's time is not measured either (it reads each recreated view's text twice more). Next: a case per engine in `MySqlRefactorTests`, `OracleRefactorTests` and `RefactorIntegrationTests`; time `refactor.previewRename` of a column read by 150 views and add a §14 row.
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

- **2026-12-08 · SQL Server · analysis limits: the stack per level on Linux and macOS is not read yet.** `DeepStackProbeTests` prints it on every OS and fails under 30 % headroom; Windows reads 163 B per OR (24 % of the stack) and 228 B per JOIN (6 %). Next: read the Linux and macOS numbers in a CI run's summary.

## Busy feedback

- **2026-12-07 · PostgreSQL, MySQL / MariaDB, Oracle · metadata Cancel in mid-call is tested on SQL Server only.** `MetaCancelIntegrationTests` passed on all four engines (2026-12-15), but only the UI smoke cancels a call that really waits (SQL Server, a schema lock). Next: a case per engine that holds a lock the catalog read waits on, then `meta.cancel`.
- **2026-12-03 · UI · busy feedback: lookups not profiled.** Busy lookups scan the few running entries (`useBusy`
  selectors in every visible Explorer row and tab header); not measured, and only start/end trigger them. (The other
  leftovers were fixed 2026-12-07: a run dropped because its tab moved says so, the profile-delete toast, fake timers in
  the BEGIN-connecting test.) Next: profile with 25,000 Explorer rows before indexing it (§14 #33 fixture).

## Fonts and readability

- **2026-12-07 · All engines (UI) · font picker: what is left.** (1) Proportional grid fonts, not done: `fitText` / `fitMiddle` cut Latin text by one fixed advance, so a proportional font needs a measured cut for every overflowing cell on every scroll frame (§14 #12). Next: profile a measured `fitText` and decide. (2) Not checked in the installed app: that WebView2 does not page-zoom on Ctrl+wheel, and that a user with another font sees no switch at start (the UI smoke checks both in Chrome). Next: on the next installed build. (3) A touchpad pinch, Ctrl pressed before the window had focus, and Ctrl+wheel over Monaco's widgets do nothing or page-zoom (`src/app/fontWheel.ts`). Next: only if users ask, with a #12 measurement of an always-on listener. (4) The grid's own font is remembered for "Use the editor font" only while Settings shows the picker. Next: a stored setting if users ask. (5) A font change in the grid's first frames, before Glide's scroller has a size, is undone when Glide applies the first render's `scrollOffsetX` (`ResultGrid.tsx` `startX`).
- **2026-12-07 · macOS, Linux · web vs installed text look not measured.** On Windows WebView2 and Chrome render
  pixel-identically and the gap was traced to two settings stores (dev bridge `~/.local/share/querithm-dev`, app
  `%APPDATA%\querithm`); WKWebView / WebKitGTK differences
  (`system-ui`, fontconfig hinting, `-webkit-font-smoothing`) are unverified. Next: on each OS, compare the installed
  build and Chrome with the same `ui.settings`, same window and scale; record the result here or in ARCHITECTURE §12 "Fonts".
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

## UI correctness (review of the 2026-12-07 fixes)

- **2026-12-07 · UI · a save dialog left open over 10 minutes fails a staged export over 1 MiB.** The sidecar's sweep
  deletes a staged file 10 minutes after its last read (`MonitorExporter.StaleAfter`), and the first part is read before
  the dialog opens. The next part is read as soon as the dialog returns, before anything is written, so the export fails
  with "…deleted after 10 minutes. Export it again." and no file (test in `src/app/__tests__/stagedExport.test.ts`).
  Next, only if users hit it: let an open save hold the file (a lease the sweep honours), with a sidecar test.

## SQLite compare (Phase D1)

- **2026-12-09 · Compare (all engines) · minor review findings left.** (1) A real column named `<key>__class` collides with the diff's hidden class sibling (the query-result convention has the same edge). (2) SQLite adds columns in place only to tables without table constraints (rebuilt instead, by design). (3) `DataCompareService`: a source read waiting on a stuck target's read-ahead is closed by the escalation too (a reconnect, not a fault); the escalation's `Pool.DiscardAsync` runs fire-and-forget (it catches its own errors). Next: take them with the next compare change.

- **2026-12-09 · PostgreSQL · a routine with a SQL-standard body (`BEGIN ATOMIC … END`, PostgreSQL 14+) cannot run from the editor or a schema-compare migration.** `PgSplitter` and Npgsql's own parser both split it at each ';'. Looked at again on 2026-12-15: Npgsql 10 has no per-command way to stop that (a `NpgsqlBatchCommand` is parsed too and throws on more than one statement; `EnableSqlRewriting` is process-wide and would break named parameters), and execution runs a provider-neutral `DbCommand` in Core. A naive splitter that keeps such bodies whole hid later statements from the destructive classifier. Next: a design for sending one statement unsplit (a data source of its own with rewriting off), with the body recognised fail-closed; keep `PgSqlTests.Begin_atomic_hides_no_statement_from_the_classifier` green.

## Oracle follow-ups

- **2026-12-08 · Oracle · sign-in other than a password (wallet, OS, token, proxy) not offered.** Moved here from
  docs/plans/oracle-follow-ups.md; the decision and its preconditions are in [ARCHITECTURE.md](ARCHITECTURE.md) §16
  ("Oracle sign-in other than a password"). Open because no user has asked for it, and each one adds a credential
  outside the keyring or a file the sidecar would read. Next, only if picked up: an explicit credential and file-access
  design (wallet / token file location and reads through picked-file tokens, §13 rules 1 and 6; how
  `OracleConnectionStrings.Parse` treats pasted `WALLET_LOCATION` / `TOKEN_AUTH` / `PROXY_USER`; how TLS verification
  and Verify full through a tunnel apply), then tests for the allowed credential path and a refusal with a reason for
  every unsupported combination before the option appears in the profile dialog.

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
- **2026-12-09 · Oracle vs SQL Server · a key that ends in a character below space still stops the compare.** Trailing blanks line up since 2026-12-15. SQL Server pads the shorter text when it sorts, so `'ab' + TAB` comes before `'ab '` there, and no ORDER BY of ours gives the merge's order; the stop names the reason and never pairs rows wrongly (`OracleCompareTests.VARCHAR2_keys_with_trailing_blanks…`). Next: only if a user meets it: compare padded keys with SQL Server's rule in the merge and order Oracle's side to match.

## TiDB (Phase D7)

- **2026-12-16 · TiDB · a tab can run in the database another tab switched to (a write could go to the wrong one).** After one session ran `USE other`, sessions opened later on the profile's own database ran in `other` (about 100 statements of a test run: "Table 'other.customers' doesn't exist"). Older than this version. Not traced; probably the pool: `Pool.cs:210` changes the database back only when `CurrentDatabase` says it differs, and the driver learns of a `USE` from the server's session tracking, which TiDB may not send. Next: an integration test (tab 1 `USE other`, close it, tab 2 `SELECT DATABASE()`) on TiDB, MySQL and MariaDB; then set the database on every reuse where the server does not report it. Do this one first.

Spec: [ARCHITECTURE.md](ARCHITECTURE.md) §16 "TiDB …" rows and "TiDB release gate". Fixtures: `--profile tidb` (CI) and
`--profile tidb-cluster` (`QUERITHM_IT_TIDB_CLUSTER=1`: locally and in CI's opt-in `tidb-cluster` job).

- **2026-12-08 · TiDB · an undetermined commit is not reproduced.** Error code 2 ("execution result undetermined") is
  explained (`TiDbErrors.Explain`, unit test) but no fixture test makes TiDB return it: stopping TiKV before COMMIT gives
  9005 after 81 s with nothing applied. Next: on the cluster fixture, cut TiKV's network (`docker network disconnect`)
  between prewrite and commit of a large transaction, and assert the message and that the outcome is then checked.

## CockroachDB (Phase D6)

- **2026-12-09 · CockroachDB (COPY imports) · the last-resort close has no test of its own.** A cancel reaches a running COPY write 2 s late since 2026-12-15, so a normal write ends first (`CockroachDbImportTests` passed 5 of 5 runs). Left: the loader has no unit test (it needs a real connection), and no batches-mode cancel test on an insecure node. Next: that test on `cockroach-multi`, asserting the elapsed time and that the original session is gone.
- **2026-12-09 · CockroachDB · a 40001 during a COPY is not reproduced** (`inject_retry_errors_enabled` does not reach COPY); it ends the import as any server error, with the retry explanation (`CockroachDbErrors`). Next: a contention case on `cockroach-multi`.
- **2026-12-09 · CockroachDB · compare: a multi-region table is not tested on a real one.** LOCALITY is detected from `SHOW TABLES` and named as not compared; the fixture has no regions. Next: a case on `cockroach-multi` with node localities.
- **2026-12-09 · CockroachDB · activity monitor: tick cost unmeasured.** Each tick reads four cluster-wide views every 2 s, and the top-queries read (up to 200,001 rows, 5 s timeout) has no number either; hourly buckets can make the tracker read an hour change after a burst as a reset. The unreachable-node note relies on CockroachDB's error row as its source describes it. Next: a #B-style tick metric in `pnpm bench -- --cockroach` with a few hundred sessions, a §14 row and target; a tick on `cockroach-multi` with node 3 stopped asserting the note.
- **2026-12-08 · CockroachDB · sign-in by password only.** Client certificates (`sslcert` / `sslkey`) and JWT / OIDC are
  listed as unavailable in the profile editor (`AUTH_UNAVAILABLE.cockroachDb`). Next: client certificates through the OS
  keyring (the key is a secret, §13 rule 1), with a TLS integration case on the fixture's generated client certificate.
- **2026-12-08 · CockroachDB · the classifier reads the text a second time.** `CockroachDbLanguageService.Classify` tokenizes and splits once more after PostgreSQL's: 856 ms against 353 ms on a 10,000-line script (2026-12-15, busy machine, `OpenItemsMeasurementTests`). Next: pass the PostgreSQL classifier's statements through.
- **2026-12-09 · CockroachDB · statements joined without a ';'.** (1) `SHOW JOBS⏎SELECT 1` is one statement (`SHOW JOBS SELECT …` is valid, so the split cannot tell); (2) `EXPLAIN SELECT f(x) show⏎CREATE TABLE …` and (3) `SHOW search_path⏎CLUSTER settings` stay one statement. Each ends in a server syntax error, never past a guard. Next: when a user meets one.
- **2026-12-09 · CockroachDB · the top-queries read: its slow form is not explained.** With `aggregated_ts > now() - INTERVAL '2 hours'` it took 6.0–9.6 s over Npgsql and 0.8 s in the CLI; it now binds the window start and passes. Next: with the tick metric above.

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
- **2026-12-09 · ClickHouse · rename checks left for later.** Not tested on the pinned image: live / window views (in another
  database they refuse the rename, in this one they get a review line; both are experimental types needing
  `allow_experimental_live_view` / `allow_experimental_window_view`, which the test user's profile does not enable). Not
  followed by the token reader: Distributed / Buffer / Merge engine arguments (a review line names such tables), `joinGet`
  on Join tables and lambda parameters; a dictionary's `SOURCE(… QUERY '…')` is followed for dependencies, and for a column
  rename any dictionary whose definition names the column refuses it. Partition-key columns are refused only by the
  server, at the first statement, before anything changes. Next: fixture cases once the image enables the experimental
  view types, and `is_in_partition_key` in the snapshot. Also without an automated test: the rename's refusal when the
  catalog cannot be read (a fake-server case in `ClickHouseRefactorTests`).

## Verification not yet run

- **2026-12-09 · CockroachDB, ClickHouse, TiDB · the trimmed release build is checked by CI only.** The untrimmed `--self-test` passes; the trimmed one (`clickhouse ok`, `cockroachdb ok`) runs in CI and `release.yml`. Next: read it in the next CI run on `dev`.

- **2026-12-09 · CockroachDB · compare with a saved `.qschema.json` file has no integration case** (`SchemaFileChecks` on the CockroachDB fixture). Next: save a schema, compare it with a changed one, run the script.

- **2026-12-07 · Shell keyring and credential relay: Tauri's own argument decoding untested.** The `relay_rpc` tests
  (`src-tauri/src/ipc.rs`, fake sidecar) and `keyring.rs` `os_keyring_round_trips_what_the_shell_stores` (real OS vault)
  passed on Windows, macOS and Linux (GNOME keyring) in CI run 47963052322 (2026-12-08). Still untested: Tauri's own
  argument decoding for the registered commands. Next: a `tauri::test` mock-runtime case per command that sends a
  malformed argument and expects a refusal.
