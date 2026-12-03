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

## Object Explorer

- **2026-12-03 · All engines · Alt+←, Ctrl+Shift+← and Ctrl+Alt+← in the tree fold one row** (pre-existing, found in
  the Collapse all review). `src/explorer/Explorer.tsx` `onTreeKey`: the plain ← branch does not check modifiers, so Alt+←
  folds a row *and* the global Go back runs. Next: let only a bare ← fold a row; a case in
  `src/explorer/__tests__/Explorer.test.tsx` ("Explorer keyboard").

## Verification not yet run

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
