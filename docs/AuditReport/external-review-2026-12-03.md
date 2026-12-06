# External review of the Phase 1 completion work — 2026-12-03

Scope: an external review (Gemini) of the uncommitted Phase 1 diff of
[completion-audit-2026-11-25.md](completion-audit-2026-11-25.md) on `dev`. Every finding was checked against the code.
This report now lists only what is still open: the findings that were fixed and the ones found invalid were removed on
2026-12-06 (the full version is in git history).

## Findings still open

| Finding | What is open |
|---|---|
| M7 T-SQL parameter defaults | The performance part (item 1) |
| M12 (d) DuckDB `pg_catalog` | The niladic part (item 3) |
| M13 (g) DuckDB `CarriesState` | The whole finding; the fix was reverted (item 2) |
| L-e catalog / generator polish | The whole finding (item 4) |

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

5. **Found by the self-review, in earlier Phase 1 code (not part of the fix pass).**
   - `src/editor/editorActions.ts` `pickColumnsIn`: run from the command palette with the caret touching a word, the
     picked columns replace that whole word (`SELECT * FROM orders|` → `SELECT * FROM a, b`). The completion path is fine.
     Replace the word only on the completion path, or only when it is a column-name prefix; otherwise insert at the caret.
   - `sidecar/Querithm.Providers.Postgres/PostgresPlans.cs` `ScriptTypeAsync` (domain): a CHECK added `NOT VALID` comes
     back from `pg_get_constraintdef` with `NOT VALID`, which CREATE DOMAIN probably refuses (not checked on a server);
     a named domain NOT NULL constraint (PostgreSQL 17+) loses its name.
   - `src/store/snapshots.ts` (`notes: e.notes ?? null`, both update paths): a session view's own `meta.updated` carries no
     notes, so it clears the view's notes. The search path already keeps its value in that case (`pathOf`); notes need
     the same.

6. **Not run in the fix pass.** `node scripts/bench/smoke-ui.mjs out/`, `pnpm bench`, and the integration suites of SQL
   Server, MySQL / MariaDB and Oracle (only PostgreSQL's metadata-depth tests ran, 4 of 4). Timing tests that failed
   under load and passed on another run or in isolation, to run again on an idle machine: `Tier2CancellationTests`
   (1 MB, failing engine varies), `CompletionCacheTests.Declarations_past_the_cache_budget_keep_most_of_their_parses`
   (A/B: 471 ms with the old key logic, 361 ms with the new one, both over 300 ms under load), `semanticProviderPerf.test.ts`.
