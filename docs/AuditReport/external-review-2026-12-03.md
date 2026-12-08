# External review of the Phase 1 completion work — 2026-12-03

Scope: an external review (Gemini) of the uncommitted Phase 1 diff of
[completion-audit-2026-11-25.md](completion-audit-2026-11-25.md) on `dev`. Every finding was checked against the code.
This report now lists only what is still open: the findings that were fixed and the ones found invalid were removed on
2026-12-06 (the full version is in git history).

## Findings still open

| Finding | What is open |
|---|---|
| L-e catalog / generator polish | `pg.json`'s two new entries were added by hand: regenerate on the fixture to confirm (item 4) |
| Domain scripting (item 5) | The integration case was not run on a server (PostgreSQL 16 and 17) |
| Gate steps (item 6) | Smoke, bench, three engines' integration suites and the load-sensitive timing tests not run |

Fixed 2026-12-07 (branch `claude/fix-catalogs-tokenizer-37a027`): M7's performance part (item 1), M12 (d)'s niladic part
(item 3), M13 (g) (item 2), the rest of L-e (item 4) and the domain bullet of item 5 (its server run is still open, see
there). Also fixed 2026-12-07, on `dev`: item 5's `pickColumnsIn` and session-view notes bullets.

## Open items

1. **T-SQL parameter defaults: cost on a full refresh (M7, perf part). Fixed 2026-12-07.** Profiled first (500
   procedures of 64 KB, `dotnet-trace` on a Release console replay): 96 % of `Read` was ScriptDom's `GetTokenStream`, a
   parser's construction about 0. `Read` now lexes a growing prefix (2 KB, ×4 up to 64 KB) and stops once the header walk
   ends at a token the prefix holds whole (16 characters of lexer lookahead to spare); `SqlServerMetadata` passes one parser
   for the whole read. 500 modules: 6,416 ms → 138 ms median (§14 #10e). The "a body costs nothing" comment is fixed.
   Tests: `ModuleParameterDefaultsTests` (any cut point of the first prefix reads as the whole text; both new ones fail
   without the whole-token check) and `ModuleParameterDefaultsTimingTests`.

2. **DuckDB partial re-read vs Unicode spaces (M13 g). Fixed 2026-12-07.** A new rules hook,
   `PgCompletionRules.SameInPart`, asked before each region read: DuckDB's (`DuckDbTokenizer.SameInPart`) compares the
   characters a whole read of the new text maps with those the region read on its own maps and, after the region, with
   those the old text mapped. Only when they differ is the text read whole; a script without a U+00A0-like character, or
   whose region and later text map as before, is still read in part, `/* don't */` or not. Cost on 1 MB: 0.05 ms a
   keystroke without such a character (the old text's answer is kept per text, the region scanned), 2.75 ms with one
   (§14 #5f). Tests in `IncrementalDocumentTests`: the report's 32 KB+ case and a quote typed into the comment above a kept
   U+00A0 both failed before the fix; a `/* don't */` script is still read in part; the 1 MB keystroke test has a
   `duckdb-dont` case.

3. **DuckDB niladic built-ins (M12 d). Fixed 2026-12-07.** The generator adds the four names `duckdb_functions()` does not
   list, typed by the engine's `typeof`, as the PostgreSQL generator adds its own; `duckdb.json` regenerated with the
   bundled DuckDB 1.5.6 (an unchanged generator reproduced the old file byte for byte first).

4. **Catalog and generator polish (L-e). Fixed 2026-12-07, one check open.**
   - `duckdb.json`: overloads merged per list of parameter names (a parameter keeps its type where the merged ones
     agree), 2,489 → 911; `arg_max` shows 2 signatures.
   - `pg.json`: the description filter keeps `array_cat` and `starts_with` (`DocumentedOperatorFunctions`); both entries
     were added to `pg.json` by hand as the generator writes them. **Open:** regenerate on the fixture to confirm (no
     Docker on 2026-12-07; `docs/OPEN-ITEMS.md`).
   - The generator quotes the names it reads back into SQL (DuckDB, SQLite; the SQLite file regenerated unchanged).
   - `SystemCatalog.IdOf` hashes schema and name in turn, no joined string; the ids are unchanged (tested).

5. **Found by the self-review, in earlier Phase 1 code (not part of the fix pass).**
   - `src/editor/editorActions.ts` `pickColumnsIn`: run from the command palette with the caret touching a word, the
     picked columns replaced that whole word (`SELECT * FROM orders|` → `SELECT * FROM a, b`). **Fixed 2026-12-07
     (`22e9a40`):** only the completion path replaces the word; the palette inserts at the caret. **Fixed 2026-12-08:**
     the word at the caret is read from the engine's tokens (a quoted or dotted name is one): with the caret inside it
     (`Ord|ers`, `[Ord|er Details]`) the columns go in after it, right before one (`SELECT |FROM`) a space follows them,
     and the caret ends after the columns (`editorActions.test.ts`, a case per engine).
   - `sidecar/Querithm.Providers.Postgres/PostgresPlans.cs` `ScriptTypeAsync` (domain). **Fixed 2026-12-07:** a NOT VALID
     CHECK (read as `CHECK (` + `pg_get_expr(conbin, 0)` + `)`) follows the CREATE as `ALTER DOMAIN … ADD CONSTRAINT …
     NOT VALID`; a PostgreSQL 17+ NOT NULL row keeps its name. Unit tests `PgDomainScriptTests`; the integration case in
     `PgMetadataDepthIntegrationTests` was written but not run (no Docker; the PG 17 path needs `postgres17`).
   - `src/store/snapshots.ts` (`notes: e.notes ?? null`, both update paths): a session view's own `meta.updated` carried no
     notes, so it cleared the view's notes. **Fixed 2026-12-07 (`6db940f`):** `notesOf` keeps the view's notes when the
     event carries none, as `pathOf` does for the search path.

6. **Not run in the fix pass.** `node scripts/bench/smoke-ui.mjs out/`, `pnpm bench`, and the integration suites of SQL
   Server, MySQL / MariaDB and Oracle (only PostgreSQL's metadata-depth tests ran, 4 of 4). Timing tests that failed
   under load and passed on another run or in isolation, to run again on an idle machine: `Tier2CancellationTests`
   (1 MB, failing engine varies), `CompletionCacheTests.Declarations_past_the_cache_budget_keep_most_of_their_parses`
   (A/B: 471 ms with the old key logic, 361 ms with the new one, both over 300 ms under load), `semanticProviderPerf.test.ts`.
