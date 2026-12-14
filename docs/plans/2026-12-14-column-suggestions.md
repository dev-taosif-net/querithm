# Column suggestions everywhere a column goes, and Enter that starts a new line

Status: In progress. 2026-12-14: the owner chose option A; slices 1 and 2 and "primary key first" (owner request, part
of slice 5) are done; slices 3–6 are open. Owner report: `SELECT * FROM ` opens the table list by itself, but
`SELECT * FROM saas.empEmployeeBasicInfo ebi WHERE ` opens nothing; and when a list is open, Enter inserts the first
item instead of starting a new line.

Every slice follows CLAUDE.md §5: contract → sidecar + xUnit → UI + Vitest, a case for each active engine (SQL Server,
PostgreSQL, MySQL / MariaDB, Oracle, SQLite, DuckDB, and the hidden ClickHouse, CockroachDB, TiDB), the gate before
done, `/review-fix`, and open items written down.

## What the investigation found (three read-only agents, 2026-12-14)

### 1. The columns are there; the list is thrown away on purpose

Tier 1 was called directly with `saas.empEmployeeBasicInfo` (four columns) in the snapshot, the default schema `dbo`,
and the caret after `WHERE `. Every dialect returned all four columns as `ebi.X`: SQL Server, PostgreSQL, CockroachDB,
MySQL (TiDB shares the dialect), Oracle, SQLite, DuckDB, ClickHouse. The same held for `AND |`, `OR |`, `ON |`,
`ORDER BY |`, `GROUP BY |`, `HAVING |`, `SELECT | FROM …`, `ebi.|`, upper-case names, `[saas].[…]`, `WITH (NOLOCK)`,
CTEs, derived tables, correlated `EXISTS`, `IN (SELECT |`, `UPDATE … SET |` and `DELETE … WHERE |`.

The provider drops them:

- `src/editor/providers.ts:376`: `SPACE_TRIGGER_CLAUSES = {from, join, update, insertInto, delete, exec, use}`.
- `src/editor/providers.ts:383-390` (`wantsList`): a list opened by a typed space or comma, with no prefix and no
  qualifier, is kept only in those clauses.
- `src/editor/providers.ts:508`: returns `{ suggestions: [], incomplete: true }` **before** `scheduleTier2` (`:596`), so
  the sidecar is never asked either. Monaco 0.52.2 cancels an auto session with no items.

This is the 2026-11-17 design (commit 124d152), written down in `docs/ARCHITECTURE.md:1216-1224` and pinned by
`src/editor/__tests__/providers.test.ts:1248-1265` (`… where o.OrderId = 1 and ` + space shows nothing). Its only reason
was Enter: an auto list after `WHERE ` would take the next Enter. Typing a letter (`WHERE e`) or Ctrl+Space shows the
columns today.

### 2. Why Enter inserts an item

Nothing re-opens the list after an accept (Monaco closes it before inserting, `suggestController.js:372`; no item
carries `editor.action.triggerSuggest`, every command is `querithm.noteUsage` or `querithm.pickColumns`,
`providers.ts:366-368`). The cause is the configuration in `src/editor/editors.ts:108-156`:

- `suggest.selectionMode` is unset → Monaco's `'always'`; `suggestSelection` is unset → `'first'`. Row 0 is focused in
  every list that opened by itself.
- `acceptSuggestionOnEnter: "smart"` (`:140`) lets Enter accept that row whenever it would change the text. In this app
  it almost always does: auto alias (`orders` + Enter → `Orders ord`, `complete.ts:1651-1654`), keyword case (`from` +
  Enter → `FROM`, no new line, `providers.ts:298-301`), snippets (functions, JOIN … ON, VALUES), quoted or qualified
  names. Only an item whose insert text equals the typed word lets Enter through (`suggestController.js:146-165`).
- The provider returns `incomplete: true` (`providers.ts:605`), so the list is asked again on every keystroke and row 0
  is focused again.

No app code handles plain Enter (`providers.ts:1066-1070` only counts Escape and arrow keys). None of these options is
a user setting (`src/settings/registry.ts:205-223`).

### 3. The sidecar side (tier 2) per engine

Once asked, tier 2 resolves `FROM saas.t ebi WHERE |` on every engine: SQL Server through ScriptDom
(`TSqlCompletion.cs:122-125`, `Scope.cs:254-297`, explicit schema matched case-insensitively, `SchemaIndex.cs:68`); the
others through `PgTier2Completion.Expression` (`PgTier2Completion.cs:215-239`). Metadata is not the problem: every
column of every schema is loaded (`SqlServerMetadata.cs:92-181`, `MetadataStore.cs:229-321`, `src/store/snapshots.ts:295-317`);
no large-schema mode drops columns yet.

| Engine | Tier-2 WHERE columns after `FROM schema.table alias` | Test with a non-default schema + alias + bare slot |
|---|---|---|
| SQL Server | yes | none (`Tier2CorpusTests.cs:73` uses the default schema; `:111` only `r.\|`) |
| PostgreSQL | yes | none |
| MySQL / MariaDB | partial: only when the qualifier is the current or USE'd database (`MySqlCatalog.cs:50,166`) | none |
| Oracle | yes | none |
| SQLite | yes (schema = attached database) | none |
| DuckDB | yes | none |
| ClickHouse (hidden) | partial: current database only (`ClickHouseMetadata.cs:69,117`) | no tier-2 column test at all |
| CockroachDB (hidden) | yes (PostgreSQL path) | no tier-2 column test at all |
| TiDB (hidden) | partial (MySQL path) | no tier-2 column test at all |

Smaller gaps seen on the way:

- Tier 1 resolves names more loosely than the server: on ClickHouse (`identifierFold: "exact"`)
  `SAAS.EMPEMPLOYEEBASICINFO` still finds `saas.empEmployeeBasicInfo`, and on PostgreSQL an unquoted mixed-case name
  finds a table stored quoted (`findObject`, `src/editor/completion/schemaIndex.ts:131`). The list offers columns of a
  table the query cannot reach.
- In `WHERE ebi.DepartmentId IN (SELECT | FROM saas.Department d)` the outer `ebi.*` columns are listed before the
  inner `d.*` ones.
- Tier-2 column detail: PostgreSQL family shows the type only (no nullability or PK, `PgResolver.cs:183-184`); SQL
  Server keeps them only in Documentation (`Scope.cs:302-313`).

## Decision for the owner (before slice 1) — A chosen, 2026-12-14

**How should Enter behave in a list that opened by itself?**

| Option | Enter | Accept an item | Ctrl+Space list |
|---|---|---|---|
| **A (recommended).** Nothing focused in auto lists (`suggest.selectionMode: "never"`) | always a new line | Tab (top row), or ↓/↑ then Enter/Tab, or a click | row 0 focused, Enter accepts |
| B. Focus only lists opened by a trigger character (`"whenTriggerCharacter"`) | new line after a typed letter; **still accepts** after `FROM `, `ebi.`, `(` | Enter there | same |
| C. A setting "Enter accepts a suggestion" (A by default, old behaviour on request) | per setting | per setting | same |

A is what the report asks for and is the only option where Enter is always safe, so the WHERE list can come back.
B keeps today's bug after `FROM ` and `ebi.`. C costs one setting and its tests on top of A. The plan below assumes A;
C adds a row to slice 1.

## Order

| Slice | What | Status |
|---|---|---|
| 1 | Enter starts a new line in auto lists; Tab accepts the top row | Done 2026-12-14 (option A); smoke-ui check written, not run (Docker down) |
| 2 | The list opens by itself wherever a column (expression) starts | Done 2026-12-14; `lang.complete` request count not measured |
| 3 | Tier-2 column tests per engine for a non-default schema + alias, hidden engines included | Planned, independent |
| 4 | Name resolution as strict as the server (ClickHouse exact, PostgreSQL quoted mixed case) | Planned, independent |
| 5 | Column rows: primary key first (done 2026-12-14, owner request), inner query first, the same detail on every engine | Partly done |
| 6 | Columns of a table in another database on MySQL / MariaDB, TiDB, ClickHouse | Planned, last |

Out of scope here, already planned in [completion-phase2.md](completion-phase2.md#order): query-aware ranking (item 2,
needs the benchmark, item 0), join intelligence for `ON` (item 3), column-first completion that adds the table
(item 4), large-schema mode (item 7).

## Slice 1 — Enter starts a new line

UI only; no contract or sidecar change.

1. `src/editor/editors.ts:134`: add `selectionMode: "never"` to `suggest`. Keep `acceptSuggestionOnEnter: "smart"`:
   after the user moves to a row with the arrows, Enter accepts it.
2. Tab accepts the top row when nothing is focused: once, in `installProviders` (`providers.ts:848`), register
   `monaco.editor.addKeybindingRule({ keybinding: KeyCode.Tab, command: "focusAndAcceptSuggestion",
   when: "suggestWidgetVisible && !suggestWidgetHasFocusedSuggestion && textInputFocus" })`. One shared Monaco, so a
   global rule is correct. With no list open, Tab still indents.
3. Refresh guard: `mayRefresh` (`providers.ts:228`) and `navigated` (`:1069`) count arrow and page keys only. A row
   focused with Ctrl+Space or the mouse must count too, or a tier-2 / schema refresh (`refreshSuggest`, `:208-210`)
   clears the user's choice. Read `suggestWidgetHasFocusedSuggestion` through `monacoInternals.ts`.
4. "Loading schema…" row: with nothing focused it can no longer swallow Enter; keep its "not insertable" handling.

Tests:
- `src/editor/__tests__/editors.test.ts` (near `:174-176`): `opts.suggest.selectionMode === "never"`.
- `providers.test.ts`: the Tab rule is registered once (twice-installed providers register one rule); a focused row
  (Ctrl+Space, mouse) blocks a refresh like an arrow key does. Teach `__tests__/fakeMonaco.ts` a focused-row state.
- E2E (`scripts/bench/smoke-ui.mjs`, it drives the real Monaco): type `SELECT * FROM <fixture table> x ` and press
  Enter → a new line, nothing inserted; type `from` + Enter → new line; Ctrl+Space + Enter → row 0 inserted; Tab with
  an auto list → row 0 inserted.

Docs: rewrite `docs/ARCHITECTURE.md:1216-1224` (Monaco wiring); a release-notes line under "Editor" ("Enter now always
starts a new line while a suggestion list is open by itself; press Tab or the arrow keys to pick a suggestion") — this
changes a default habit, so it gets its own clear line (CLAUDE.md §6).

## Slice 2 — the list opens where a column starts

UI only. Tier 1 already has the columns; tier 2 is asked once the gate lets the request through.

1. Replace the clause set in `wantsList` (`providers.ts:383-390`) with a token-based "a value expression starts here"
   check (never regex over SQL, CLAUDE.md §2). The previous significant token from the completion scanner
   (`src/editor/completion/scanner.ts`) decides:
   - opens after: `SELECT`, `DISTINCT`, `TOP (n)` / `TOP n`, `WHERE`, `AND`, `OR`, `NOT`, `ON`, `HAVING`, `BY`
     (ORDER / GROUP / PARTITION BY), `WHEN`, `THEN`, `ELSE`, `SET`, a comparison operator (`=`, `<>`, `<`, …), `(`
     and `,` inside a select list, GROUP BY, ORDER BY, IN list or function arguments;
   - stays closed after an operand (`WHERE ebi.EmployeeId |`, `FROM t o |`): an operator or keyword comes next, and
     the old rule stands there;
   - object slots keep today's rule (`FROM |`, `JOIN |`, …), special slots keep theirs (`:388`).
   Put the check in `src/editor/completion/` (beside `breadth.ts`) as a pure function over the scanner's tokens, so
   it is tested without Monaco and shared by every dialect; its keyword set is per dialect where the grammar differs
   (Oracle `CONNECT BY`/`START WITH`, ClickHouse `PREWHERE`, T-SQL `TOP`, MySQL / DuckDB `QUALIFY` where it exists).
2. Change `providers.test.ts:1248-1265`: `… where o.OrderId = 1 and ` + space now **opens** the column list (nothing
   focused); `FROM t o ` + space still opens nothing.
3. Tier 2 then runs at these slots (`scheduleTier2`, 120 ms debounce, merge at `:557-595`); no sidecar change.

Tests (Vitest, one case per dialect: tsql, pg, cockroachDb, mySql (TiDB), oracle, sqlite, duckDb, clickHouse):
`WHERE |`, `AND |`, `ON |`, `ORDER BY |`, `GROUP BY |`, `HAVING |`, `SELECT |`, `SELECT a, |`, `= |`, `IN (|`,
`CASE WHEN |` open; `WHERE a |`, `FROM t o |`, inside a string or comment stay closed. The owner's exact query with
`saas` as a non-default schema is one of the cases.

Performance (CLAUDE.md §4): this adds a tier-2 request at each space that starts an expression (tier 1 already ran
there and its result was thrown away). Measure before and after on the §14 fixture: §14 #4b (tier-1 completion while
typing) must stay within its budget, and count `lang.complete` requests per 1,000 typed characters of a recorded
script (new §14 row, measured by `pnpm bench`). Run `pnpm bench`; a >20 % regression fails the slice.

Failure paths: tier 2 slow or the sidecar restarting → the tier-1 list shows and tier 2 is dropped silently (existing
behaviour, `ObjectService.cs:351-368` 3 s deadline); schema not loaded yet → the "Loading schema…" row, refreshed when
the snapshot arrives (`providers.ts:863-868`). Add a Vitest case for each at the new slots.

## Slice 3 — tier-2 tests per engine

Sidecar tests only, unless a test finds a bug.

- `sidecar/Querithm.Tests/Tier2CorpusTests.cs`: a schema that is not the default (`saas`) with an aliased table, bare
  slots `WHERE |`, `AND |`, `ON |`, `GROUP BY |`, `ORDER BY |`, `SELECT |`, upper-case typed names; for all six
  corpus engines.
- Run the same cases once through `CompletionFilter.Apply` (the corpus skips it, `:385`), so the 500-item cut is
  covered.
- ClickHouse, CockroachDB, TiDB: their first tier-2 column tests (`ClickHouseLanguageService`,
  `CockroachDbLanguageService`, `TiDbLanguageService`), unit level with a fake snapshot; no Docker needed.

## Slice 4 — resolve names as strictly as the server

Tier 1 `findObject` (`schemaIndex.ts:131`) falls back to a case-folded match the server would refuse:
- ClickHouse (exact names): `SAAS.T` must not find `saas.t` → no columns, plus the same name the right way as a
  completion suggestion if it exists.
- PostgreSQL family: unquoted `empEmployeeBasicInfo` folds to `empemployeebasicinfo`; a table stored as
  `"empEmployeeBasicInfo"` is not that table. Offer no columns; offer the quoted name as a fix where the list shows
  objects.
Check tier 2 does the same (`PgSchema.Find`, `SameSchema`, `PgDocument.cs:758`). Cases for every engine, including the
ones where folding is right (SQL Server, MySQL with `lower_case_table_names`, SQLite, DuckDB, Oracle upper-case fold).

## Slice 5 — column rows

- **Done 2026-12-14 (owner request: "first always the primary key, then as it should show"):** a table's primary-key
  columns rank first in their column group (nearest table, other tables) in tier 1, before usage counts and names
  (`RankKey.pk`, `rank.ts`; `Cand.pk`, `complete.ts`); composite keys too. Choices made: the match rank of a typed word
  still comes first (`na|` lists `Name` before the key, which does not match); a column named exactly as typed comes
  before the key (`Status` over `StatusId`, so Tab takes what was typed; review 2026-12-14); GROUP BY's non-aggregated
  columns and ORDER BY's select-list aliases (group 0) stay above; an UPDATE's SET list and the INSERT column list keep
  their own order (the key or an identity column is the one least likely to be written). Tests:
  `completion/__tests__/pkFirst.test.ts` (every dialect), `rank.test.ts`. Open: a column only tier 2 lists (a table
  the snapshot does not have yet) is not ordered by key: `CompletionItem` carries no key flag
  ([OPEN-ITEMS](../OPEN-ITEMS.md#completion-and-metadata)).
- Inner query first: in a subquery the columns of its own FROM rank above the outer query's
  (`IN (SELECT | FROM d)`), tier 1 and tier 2.
- Same detail on every engine: type, `NULL` / `NOT NULL`, PK; and the source as `ebi: saas.empEmployeeBasicInfo`.
  PostgreSQL family adds nullability and PK (`PgResolver.cs:183-184`); the webview keeps tier 1's description where
  it has one (`providers.ts:590`).
Ranking beyond this (FK partner after `a.x = |`, type compatibility) waits for Phase 2 items 0 and 2.

## Slice 6 — another database's table (MySQL / MariaDB, TiDB, ClickHouse)

`FROM otherdb.t a WHERE |` has no tier-2 columns: one snapshot per request (`PgTier2Completion.cs:79`), read for
`DATABASE()` / `currentDatabase()` only. Tier 1 has the `otherDatabase` request from Phase 1 item 8. Plan: when the
qualifier names a known database of the same connection, read that database's snapshot (`SchemaCache`, at most 16
kept) for the columns; when it is not loaded, the list says so ("Columns of otherdb load after its schema is read")
instead of showing nothing (graceful degradation, CLAUDE.md §2), with a test for that path. Integration tests on the
MySQL / MariaDB fixture (`QUERITHM_IT=1`).

## Gate per slice

`pnpm test`; `node scripts/bench/smoke-ui.mjs out/` for slices 1 and 2 (typing in the editor is a critical workflow);
`pnpm bench` for slices 2 and 5 (§14 typing / completion path); `QUERITHM_IT=1 dotnet test sidecar` for slice 6;
`/review-fix` until a round is clean; open items to [OPEN-ITEMS.md](../OPEN-ITEMS.md).
