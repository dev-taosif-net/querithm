# External review of the Phase 1 completion work — 2026-12-03

Scope: an external review (Gemini) of the uncommitted Phase 1 diff of
[completion-audit-2026-11-25.md](completion-audit-2026-11-25.md) on `dev`. Every finding was checked against the code
(read-only agents per area, then checked again by hand). Fixes carry tests in
`sidecar/Querithm.Tests/ExternalReviewFixTests.cs`, `sidecar/Querithm.Tests/ExternalReviewPgFamilyTests.cs`, the PG
metadata-depth integration test and the Vitest files that name "review 2026-12-03". Two self-review rounds followed.

## Verdicts

| Finding | Verdict | State |
|---|---|---|
| C1 T-SQL `INTO [` at end of text | Valid, milder than claimed (exception caught: empty completion, no crash) | Fixed |
| C2 MySQL `GROUP_CONCAT` 1 KB truncation | **Invalid**: `MySqlProvider.OpenAsync` sets `group_concat_max_len = 16777216` on every connection | No change |
| C3 built-in display text offered as named arguments | Valid | Fixed |
| H1 search path missing from `meta.updated` | Valid (event); the `Snapshot()` overlay part was not a bug | Fixed |
| H2 contract version not bumped | Valid (hygiene) | Fixed: 1.24.0 |
| H3 `t.use` read as `USE db` | Partly valid (T-SQL / MySQL only) | Fixed |
| H4 Settings Escape saves the cancelled draft | Valid | Fixed |
| H5 USE ignored by picker / expand / code actions / tier-2 decoration | Valid (also F12 and expand-at-cursor) | Fixed |
| H6 PG `resolveTable` ignores the search path | Valid | Fixed |
| H7 T-SQL script DDL assumes dbo | Valid | Fixed |
| H8 built-in description shown as a column type | Valid | Fixed |
| H9 `DROP COLUMN a, ADD COLUMN a` loses `a` | Valid | Fixed |
| H10 PG catalog generator drops VARIADIC / names | Valid | Fixed, `pg.json` regenerated |
| M1 catalog double load | Partly valid (cost only; the ARM64 publish claim is invalid) | Fixed (`Lazy`) |
| M2 PgDocument races | Partly valid | Fixed |
| M3 `SET LOCK_TIMEOUT` outside `ThrowingErrorsAsync` | **Invalid** in practice | No change |
| M4 cancelled SQL Server refresh published as Fresh | **Invalid** | No change |
| M5 damaged `idx.columns_json` breaks the snapshot | Partly valid (only a damaged file) | Fixed |
| M6 PG types: scripting, composite comment | Partly valid (DROP TYPE on a domain works; CREATE threw) | Fixed |
| M7 T-SQL parameter defaults | Valid (defaults dropped) | Fixed; **perf part open** |
| M8 DuckDB column-comment scan | Partly valid | Filter added; no restructure (unprofiled) |
| M9 eager scan of the old document's tables | Partly valid | Fixed |
| M10 Oracle `_last` pinned after a cancel | Valid (pre-existing) | Fixed |
| M11 `SystemCatalog.From` null checks | **Invalid** in practice (bundled data) | `Load` now treats any failure as "no catalog" |
| M12 (a) system views as DML targets, (b) SQLite pragma signature, (c) MySQL `USE information_schema`, (d) DuckDB `pg_catalog` | Valid, except (b)'s main claim (**invalid**: SQLite 3.49 runs `main.pragma_table_info('t')`) and (d)'s niladic part (no user effect) | Fixed; (d) niladic **open** |
| M13 (a)–(f) PG-family parsing edge cases | Valid, except (a)'s `j + 2` part and (e)'s `TO DEFAULT` part | Fixed |
| M13 (g) DuckDB `CarriesState` | Valid edge case | **Open** (fix reverted, see below) |
| M14 (a)–(e) tier-1 completion / column picker | Valid (d's duplicate-key part only for invalid SQL) | Fixed |
| L-a … L-d, L-f, L-h | Valid | Fixed |
| L-e catalog / generator polish | Valid | **Open** |
| L-g Host trimming of the catalog assembly | **Invalid** (not trimmable; source-generated JSON) | No change |

## Open items

1. **T-SQL parameter defaults: cost on a full refresh (M7, perf part).**
   `sidecar/Querithm.Intelligence.TSql/ModuleParameterDefaults.cs` `Read` builds a new `TSql160Parser` for each module and
   lexes up to 64 KB of its definition. `SqlServerMetadata` fetches `LEFT(definition, 65536)` for every module with parameters,
   so the class comment "a body costs nothing" is wrong. Not changed: no profile yet (CLAUDE.md §4 "Profile before
   optimizing"). Next step: time a refresh of about 500 procedures of 64 KB each, then try a growing prefix (2 KB, ×4 up to
   64 KB) that stops once the header walk finds AS / RETURNS before the prefix ends, and one parser per `GetDetails` call.
   Add a §14 row with the numbers.

2. **DuckDB partial re-read vs Unicode spaces (M13 g).**
   DuckDB maps U+00A0 and similar characters to spaces, but its mapper does not know block comments: a quote inside
   `/* don't */` changes the mapping for later statements. `PgDocument.Incremental` re-reads a region from a fresh state, so
   in a script of 32 KB or more with such a comment, a U+00A0 typed later can tokenize differently from a whole read.
   A fix (`CarriesState` = "a block comment holds a quote") was tried and reverted: every DuckDB script with
   `/* don't */` would be read whole on each keystroke (150–650 ms a key on 1 MB, §14 #5f). Needs a narrower trigger, for
   example one that also sees a mapped-space character in the edited region. Test idea: a 32 KB+ DuckDB script with
   `/* don't */` early and `SELECT a` + U+00A0 + `b FROM t;` later; compare the incremental tokens with a whole read.

3. **DuckDB niladic built-ins (M12 d).** `Data/duckdb.json` lacks `current_timestamp`, `current_time`, `localtime`,
   `localtimestamp` as niladic entries (the generator only flags names `duckdb_functions()` returns). Nothing outside tests
   reads `SystemCatalog.Niladic` today, so no user sees it; add them the way the PG generator does when something does.

4. **Catalog and generator polish (L-e).**
   - `duckdb.json`: the `arg_max` / `arg_min` family (10 names × about 92 overloads) is about 918 of 2,489 overloads;
     signature help shows 92 signatures. Dedupe overloads by parameter names, or cap them.
   - `pg.json`: `array_cat` and `starts_with` are still missing. They are now dropped by the description filter in
     `SystemCatalogGenerator.Pg` ("implementation of … operator"), not by the removed `pg_operator` filter.
   - The generator interpolates names into SQL unquoted (dev-only, fixture-only).
   - `SystemCatalog` builds a `schema + "\u0001" + name` string per object while loading (about 2,200 on Oracle, once).

5. **Found by the self-review, in earlier uncommitted Phase 1 code (not part of this fix pass).**
   - `src/editor/editorActions.ts` `pickColumnsIn`: run from the command palette with the caret touching a word, the
     picked columns replace that whole word (`SELECT * FROM orders|` → `SELECT * FROM a, b`). The completion path is fine.
     Replace the word only on the completion path, or only when it is a column-name prefix; otherwise insert at the caret.
   - `sidecar/Querithm.Providers.Postgres/PostgresPlans.cs` `ScriptTypeAsync` (domain): a CHECK added `NOT VALID` comes
     back from `pg_get_constraintdef` with `NOT VALID`, which CREATE DOMAIN probably refuses (not checked on a server);
     a named domain NOT NULL constraint (PostgreSQL 17+) loses its name.
   - `src/store/snapshots.ts` (`notes: e.notes ?? null`, both update paths): a session view's own `meta.updated` carries no
     notes, so it clears the view's notes. The search path already keeps its value in that case (`pathOf`); notes need
     the same.

6. **Not run in this pass.** `node scripts/bench/smoke-ui.mjs out/`, `pnpm bench`, and the integration suites of SQL
   Server, MySQL / MariaDB and Oracle (only PostgreSQL's metadata-depth tests ran, 4 of 4). Timing tests that failed
   under load and passed on another run or in isolation, to run again on an idle machine: `Tier2CancellationTests`
   (1 MB, failing engine varies), `CompletionCacheTests.Declarations_past_the_cache_budget_keep_most_of_their_parses`
   (A/B: 471 ms with the old key logic, 361 ms with the new one, both over 300 ms under load), `semanticProviderPerf.test.ts`.
