# Completion Phase 2 — beyond parity

Source: §3 Phase 2 and §4 of the completion audit (`docs/AuditReport/completion-audit-2026-11-25.md`, removed
2026-12-15, in git history). What it said about the open slices is in [Detail](#detail-from-the-audit) below.
Phase 0 and Phase 1 are done (commit `ddc5472`). The Phase 1 follow-ups still open are listed in
[OPEN-ITEMS.md](../OPEN-ITEMS.md#completion-and-metadata).

Every slice follows CLAUDE.md §5: contract → sidecar + xUnit → UI + Vitest, a case for each active engine, the gate
before done, `/review-fix`, and open items written down.

## Order

| Slice | What | Status |
|---|---|---|
| 1a | Shared structural scope for the non-T-SQL engines (`Querithm.Intelligence.PgSql/Structure`), built from the completion scope builder; the PostgreSQL, MySQL / MariaDB and Oracle reference finders read it instead of their own flat FROM readers | Done 2026-12-06 (bench 2026-12-15, two runs: #24 43–45 ms, 24.mysql 9–10 ms, 24.oracle 12–16 ms, target 120) |
| 1b | SQLite and DuckDB reference finders on the same scope: Find usages and Rename on all six engines | Done 2026-12-06 |
| 1c | Result-source tracing (Oracle, DuckDB, PostgreSQL / MySQL / SQLite shapes) on the scope: joins and aliases | Done 2026-12-16 |
| 1d | Shallow expressions and clauses in the scope (select items, WHERE / GROUP BY / ORDER BY spans) for diagnostics | Done 2026-12-16 (no user-visible change; consumer: slice 5) |
| 0 | Completion benchmark ([detail](#detail-from-the-audit)): accuracy (top 1 / top 5), keystrokes saved, wrong insertions, empty lists, latency; results in `bench/results/` | Done 2026-12-16: `pnpm bench -- --completion`, ARCHITECTURE §14 #43; [baseline](#slice-0--the-benchmark-and-its-baseline) |
| 2 | Ranking that understands the query: FK partner key after `a.x = \|`, type compatibility, nearest table, decayed usage, typo tolerance | Done 2026-12-16 ([what each rule gave](#slice-2--ranking-that-understands-the-query)) |
| 3 | Join intelligence: virtual FKs (user-defined, inferred by naming), two-way FK graph, two-hop paths, joins with CTEs and temp tables ([detail](#slice-3--join-intelligence)) | Done 2026-12-16 |
| 4 | Column-first completion: a column whose table is not in FROM adds the table (and join) ([detail](#slice-4--column-first-completion)) | Done 2026-12-16 |
| 5 | Live diagnostics and quick fixes on every engine (unresolved name, ambiguous column, qualified SET target, missing GROUP BY; qualify, add to GROUP BY, add the JOIN) — needs 1d | Done 2026-12-16 ([detail](#slice-5--names-checked-while-typing), ARCHITECTURE §9, §14 #44, §16) |
| 6 | Surround-with snippets (`$SELECTEDTEXT$`) and postfix completion | Done 2026-12-16 (ARCHITECTURE §9 "Postfix completion", §16 "Surround with and postfix completion"; accuracy numbers unchanged) |
| 7a | A keystroke in a script of 2 MB or more within the 150 ms of §14 #5, on every engine ([detail](#slice-7a--a-keystroke-in-a-script-of-2-mb-or-more)) | Done 2026-12-16 (§14 #5g) |
| 7b | Large-schema mode: 100,000 objects with an unchanged keystroke budget ([detail](#slice-7b--a-schema-of-100000-objects)) | Done 2026-12-16 (§14 #4f, #5h, #9c–#9e) |
| C3–C6 | Column suggestions: tests per engine, strict name resolution, column rows, tables of another database ([detail](#column-suggestions-what-is-left)) | Done 2026-12-16 |

The benchmark (0) comes before ranking (2): CLAUDE.md §4 needs a measured number before a ranking change can claim
anything.

### Detail from the audit

- **0, benchmark.** Real-world queries per engine, replayed one keystroke at a time, next to `pnpm bench`. Measures: the
  share of positions where the intended item is first and in the top 5; the share of characters the user did not have to
  type; accepted items that would make the statement invalid (must be 0); positions with no list where one was expected;
  tier 1 and tier 2 p95 on the §14 fixture plus the 5,000-table and chained-CTE fixtures. A regression over 20 % fails
  the change.
- **1, parser.** Completion, the reference finders, result-source tracing and light diagnostics share one error-tolerant
  reader for the non-T-SQL dialects; ScriptDom stays for T-SQL. Not libpg_query: native code, PostgreSQL only, and it
  fails on incomplete SQL.
- **2, ranking.** Typo tolerance means edit distance 1 and snake_case humps. Everything local, no network.
- **7, large schemas.** Table names first, then columns per object on demand (or columnar arrays); a session's own view of
  a file database sends only its own objects.

## Column suggestions: what is left

From the column suggestions plan of 2026-12-14 (removed 2026-12-15, in git history). Its slices 1 (Enter starts a new
line) and 2 (the list opens where an expression starts) and "primary key first" are done: ARCHITECTURE §9 "Monaco
wiring". Their leftovers are in [OPEN-ITEMS](../OPEN-ITEMS.md#completion-and-metadata). C3 and C4 are independent; C6 is
last.

- **C3, tier-2 column tests per engine. Done 2026-12-16.** `Tier2ColumnTests` (beside the corpus, all nine engines with a
  fake snapshot, 17 cases each): a table outside the default schema with and without an alias, the bare slots `SELECT |`,
  `WHERE |`, `AND |`, `ON |`, `GROUP BY |`, `ORDER BY |`, and names typed in upper case. Each case runs a second time
  through `CompletionFilter.Apply`, one beside a 600-column table so the 500-item cut is reached. No case found a bug.
- **C4, resolve names as strictly as the server. Done 2026-12-16.** A name the server refuses for its case or its missing
  quotes finds no table and offers no columns; the object slot still offers the object as it is stored, quoted where it
  must be. `SchemaIndex.nameMatch` holds how the server compares names; the scanner gives every name as the server reads
  it, or with whether it was quoted, and `findObject` / `resolveTable` compare by that (ARCHITECTURE §9, §16 "Names
  resolve as the server resolves them"). Completion, hover, go to definition, the column picker, `*` expansion, signature
  and VALUES hints, semantic colours and the ER diagram's statement scope all go through it. Tier 2 was strict already
  but for CTE names, `x.*` and column-type labels and a routine's database on MySQL with `lower_case_table_names = 0`.
  Tests: `nameMatch.test.ts` (84 cases) and `Tier2NameMatchTests` (65 cases), both over
  every engine and MySQL's three name rules. Cost, old and new code run alternately in one process on the §14 #4b
  fixture (5,000 tables, 200 runs a side, busy laptop): medians 0.2–4.0 ms before and 0.2–3.9 ms after, per engine and
  statement between −9 % and +9 %. Review fixes of the same day: CockroachDB's own fold (measured on the fixture, both
  tiers and find usages), Oracle's ß, schemas and databases that differ only in case, columns the statement writes as `Id`
  and `id`, `*` of a CTE or of `emp@link` named like a local table, and an INSERT into another database's table.
- **C5, column rows. Done 2026-12-16.** Primary key first was done before. (1) In a subquery the columns of its own FROM
  come first and those of the queries around it after its names and the variables, in both tiers (`IN (SELECT | FROM d)`
  listed the outer ones first). Tier 2 marks them (`CompletionItem.Outer`), so a column only it knows ranks the same.
  (2) Every column says the same on every engine and in both tiers: type, `NULL` / `NOT NULL`, `PK` and the source as
  `ebi: saas.empEmployeeBasicInfo`, `r: CTE recent` or `d: derived table`; tier 1 adds the foreign key. A column of a CTE
  or a derived table says its type only: an outer join or a UNION in it may make it nullable, so `NOT NULL` would be a
  guess; a system view's does too. Tests: `columnRows.test.ts` (72 cases) and `Tier2ColumnRowTests` (28), every engine.
- **C6, a table in another database. Done 2026-12-16.** MySQL / MariaDB and TiDB `otherdb.t`, ClickHouse `db.t`, SQL Server
  `Db.schema.t` and `Db..t`, CockroachDB `db.schema.t` and `db.t` (read as the schema's table first, then as
  db.public.t; measured on v26.2.13) offer their columns in every slot, and in hover, go to definition, the column picker,
  `*` expansion and the VALUES hint (`tableOf`, `src/editor/completion/schemaIndex.ts`; `PgResolver.Locate`). PostgreSQL
  refuses such names, Oracle has database links, and SQLite and DuckDB attach files no snapshot lists: nothing is offered,
  where tier 2 gave a three-part name this database's table before. A source whose name another one
  hides is written by its full name, or left out where it has none (a CTE, an alias), in both tiers the same way; a SQL Server linked server's table (four parts) offers nothing. Tier 1 starts the read (`otherDatabase`, `src/store/snapshots.ts`): once, only
  with a session open on the server, two at a time, retried with `ensure`'s waits; the list says "Columns of otherdb load
  after its schema is read", or why they could not be read, and fills in when the snapshot arrives. At most eight of a connection are in use at a time. Tier 2 reads only
  snapshots the cache holds. Kept 30 minutes after the last use (ARCHITECTURE §16 "Tables in another database"). Tests:
  `otherDatabase.test.ts` (58), `snapshots.otherDatabase.test.ts` (17), `OtherDatabaseCompletionTests` (67), `nestedNames.test.ts` / `NestedNameTests` (random nested statements, nine engines, both tiers), and `OtherDatabaseCompletionIntegrationTests`, run on MySQL 8.4, MariaDB 11.8, TiDB, ClickHouse,
  CockroachDB and SQL Server (which takes no two tables of one name in a FROM list, whatever their databases). §14 #4b fixture,
  old and new code alternating: medians 0.2–4.3 ms before, 0.2–4.0 ms after.

## Slice 0 — the benchmark and its baseline

`pnpm bench -- --completion` types 238 queries on nine engines one character at a time and scores the list a user sees at
each position; the definitions are in ARCHITECTURE §14 "Completion corpus". Data and harness:
`scripts/bench/completion/`. To add a query: a `-- what it is for` line and the statement in `queries/<engine>.sql`,
keywords in upper case, names as the schema file has them; `corpus.test.ts` names what does not exist. The accuracy numbers
are the same on every machine and are held to the committed `bench/completion-baseline.json`; a slice that changes them on
purpose commits the new one (`--update-baseline`) and shows the difference.

Baseline, 2026-12-16, completion unchanged (corrected the same day after a review of the scorer: positions before FROM
apart, impossible keywords counted, the keys' cheapest path; a second review took back keywords called impossible that an
engine does take, and counts a value inside `OVER (`, 2,653 → 2,714 wrong top rows). Misses in percent (right row not first / not in the first
five); wrong text: cases; wrong top row: positions; empty: percent of the lists.

| Engine | Name starts | Inside a word | Column before FROM | Keys per 100 characters | Wrong text | Wrong top row | Empty |
|---|---|---|---|---|---|---|---|
| SQL Server | 82.4 / 52.6 | 29.8 / 10.1 | 99.4 / 99.4 | 65.3 | 7 | 304 | 1.0 |
| PostgreSQL | 81.9 / 51.0 | 31.1 / 12.4 | 99.2 / 99.2 | 67.0 | 9 | 346 | 3.1 |
| MySQL | 81.5 / 52.1 | 32.8 / 8.7 | 98.6 / 98.6 | 64.3 | 16 | 331 | 1.4 |
| Oracle | 83.7 / 53.0 | 29.9 / 12.2 | 99.1 / 99.1 | 64.6 | 13 | 286 | 3.4 |
| SQLite | 80.9 / 51.2 | 30.9 / 9.6 | 96.1 / 96.1 | 67.8 | 12 | 248 | 2.1 |
| DuckDB | 83.6 / 52.9 | 36.3 / 14.7 | 89.5 / 89.5 | 67.0 | 7 | 346 | 2.9 |
| ClickHouse | 80.6 / 48.0 | 37.2 / 13.6 | 98.1 / 98.1 | 71.9 | 5 | 324 | 2.5 |
| CockroachDB | 78.7 / 46.1 | 30.0 / 10.8 | 96.9 / 96.9 | 69.4 | 13 | 250 | 3.6 |
| TiDB | 80.5 / 49.4 | 31.1 / 9.0 | 98.5 / 98.5 | 65.3 | 10 | 279 | 2.4 |
| **All** | 81.7 / 50.9 | 32.0 / 11.2 | 97.5 / 97.5 | 66.8 | 92 | 2,714 | 2.4 |

After C3, C4 and C6 (same day): ClickHouse's wrong top rows 324 → 323 and its keys 71.86 → 71.82 (all: 2,653 → 2,652),
nothing else. `ARRAY JOIN Tags AS tag WHERE |` no longer takes the array column `Tags` for the table `catalog.tags` and
offers `tag.id`: ClickHouse compares names exactly (C4). The corpus names no table of another database.

### The wrong insertions fixed (2026-12-16)

What a list puts first follows what is written before it (ARCHITECTURE §9 "What can follow"), and seven scopes were read
wrong. No ranking rule changed. Before → after, on the same scorer (the baseline above; `2026-12-16-07-25-34-windows.json`, with C3 to C6):

| Engine | Name starts | Inside a word, before | Inside a word, after | Keys per 100 characters | Wrong text | Wrong top row | Empty |
|---|---|---|---|---|---|---|---|
| SQL Server | 82.4 / 52.5 | 29.8 / 10.1 | 19.7 / 4.0 | 65.3 → 61.6 | 7 → 0 | 304 → 2 | 1.0 → 0.1 |
| PostgreSQL | 81.7 / 51.0 | 31.1 / 12.4 | 19.2 / 4.9 | 67.0 → 62.7 | 9 → 0 | 346 → 2 | 3.1 → 1.2 |
| MySQL | 81.5 / 51.9 | 32.8 / 8.7 | 20.2 / 3.1 | 64.3 → 60.1 | 16 → 0 | 331 → 8 | 1.4 → 0.2 |
| Oracle | 83.7 / 52.8 | 29.9 / 12.2 | 17.9 / 5.0 | 64.6 → 60.4 | 13 → 0 | 286 → 0 | 3.4 → 1.4 |
| SQLite | 80.9 / 51.2 | 30.9 / 9.6 | 18.2 / 4.2 | 67.8 → 63.6 | 12 → 0 | 248 → 0 | 2.1 → 0.8 |
| DuckDB | 83.4 / 52.4 | 36.3 / 14.7 | 20.4 / 4.1 | 67.0 → 61.4 | 7 → 0 | 346 → 1 | 2.9 → 0.8 |
| ClickHouse | 80.6 / 47.5 | 37.2 / 13.6 | 23.5 / 5.1 | 71.9 → 67.6 | 5 → 0 | 324 → 0 | 2.5 → 1.3 |
| CockroachDB | 78.7 / 45.3 | 30.0 / 10.8 | 17.4 / 2.9 | 69.4 → 64.9 | 13 → 0 | 250 → 2 | 3.6 → 1.6 |
| TiDB | 79.8 / 48.1 | 31.1 / 9.0 | 17.6 / 2.4 | 65.3 → 60.4 | 10 → 0 | 279 → 2 | 2.4 → 0.1 |
| **All** | 81.5 / 50.5 | 32.0 / 11.2 | 19.4 / 4.0 | 66.8 → 62.4 | 92 → 0 | 2,714 → 17 | 2.4 → 0.8 |

Columns before their FROM did not move (97.5 / 97.5): slice 4. The targets for inside a word, wrong text and empty lists are
met; the wrong top rows left are in [OPEN-ITEMS](../OPEN-ITEMS.md#completion-and-metadata). The first version of
this compared every position of this corpus one by one and lost none, and was still wrong: a review typed 512 statements of
its own and found 134 contexts where the right word was gone. The corpus cannot prove what it does not hold. Since then an
item is left out only in a statement read to its last token, ranked lower anywhere else (since a third review the same day, a
keyword not even there: it is only ranked), and the review's statements are a
second set that is checked word by word (`43holdout`, `scripts/bench/completion/holdout/`).

### The goals by kind of position

How often the right row is first (in the first five), in percent, by kind of position, all engines, after slice 2, with
the goals the targets of §14 are made of:

| Position | Nothing typed yet | Goal | Inside the word | Goal | What holds it back |
|---|---|---|---|---|---|
| table | 6.9 (14.7) | 8 (20) | 71.4 (92.7) | 80 (95) | `FROM \|` lists by name |
| join target | 73.8 (87.6) | 30 (60) | 86.2 (96.7) | 85 (97) | a table named exactly as typed stands above a join's row |
| join condition | 92.2 (97.8) | 65 (85) | 96.6 (99.8) | 92 (98.5) | an alias typed whole (`ON p\|` for `pt`) stood above the condition; since the whole-word rule leaves such names out 97.8 (99.8) |
| column | 43.4 (75.4) | 30 (75) | 90.5 (96.9) | 90 (96) | before FROM: apart, above |
| qualified column | 17 (68.4) | 25 (70) | 93.7 (99.5) | 94 (99) | before FROM: apart, above |
| alias | 20.5 (54.2) | 20 (55) | 34.8 (81.4) | 50 (85) | every table's columns stand above the alias |
| function | 2.2 (4.8) | 3 (5) | 61.5 (85.7) | 70 (90) | the first letters reach columns first |
| keyword | no list by design | – | 78.1 (98) | 65 (90) | two keywords that start alike (`O` is OR and ORDER) |

The wrong insertions it found were not fixed in this slice, so that its first baseline is of the completion as it was. The
list's assembly moved from `providers.ts` to `completion/list.ts` without a change in behaviour, so that the editor and the
benchmark run the same code.

## Slice 2 — ranking that understands the query

The rules and what each means are in ARCHITECTURE §9 "What the statement wants"; tests with a schema of their own in
`ranking.test.ts`, `typeFamily.test.ts`, `typo.test.ts` and `CompletionTypoTests`. One commit a rule, each measured on the
corpus after the one before (misses in percent; `43used*`: with the file's earlier queries as history):

| After the rule | Name starts | Inside a word | Keys per 100 characters | Wrong top rows | With history: typed / start | Typo | Empty |
|---|---|---|---|---|---|---|---|
| Before | 81.5 / 50.5 | 19.4 / 4.0 | 62.4 | 17 | 16.3 / 38.8 | 64.0 | 0.8 |
| SELECT after `FROM (`, `JOIN (` | 81.5 / 50.5 | 19.3 / 4.0 | 62.4 | 11 | 16.3 / 38.8 | 64.0 | 0.8 |
| The key's other end after `a.x = \|` | 75.9 / 47.0 | 18.8 / 3.9 | 62.1 | 11 | 15.5 / 32.8 | 64.0 | 0.8 |
| Types; an upsert's own column | 74.2 / 44.3 | 18.4 / 3.7 | 61.9 | 3 | 15.2 / 32.2 | 64.0 | 0.7 |
| Join condition, GROUP BY, ORDER BY, INSERT | 71.2 / 43.4 | 18.1 / 3.7 | 61.7 | 3 | 14.7 / 31.1 | 64.0 | 0.7 |
| Typos | 71.2 / 43.4 | 18.1 / 3.7 | 61.7 | 3 | 14.7 / 31.1 | 3.2 | 0.7 |
| A keyword is ranked, never removed | 71.2 / 43.4 | 18.0 / 3.7 | 61.7 | 3 | 14.7 / 31.1 | 3.2 | 0.7 |
| The partner in a join's ON left to slice 3 | 77.0 / 44.7 | 18.5 / 3.7 | 61.7 | 3 | 15.7 / 34.1 | 3.2 | 0.7 |
| The review's fixes; the partner in ON again | 72.6 / 43.7 | 18.6 / 3.7 | 61.7 | 3 | 15.7 / 31.9 | 3.5 | 0.7 |

The first number of a pair is "not the first row", the second "not in the first five"; with history, typed is the former and
start the latter. Wrong texts stayed 0 and the hold-out lost no word at any step. Use counted only inside a group, so it
needed no change of its own. Compared position by position (tier 1), 849 rose and 23 fell: in ORDER BY the alias of a table
or a column the select list does not have, below the columns it has; a comparison with a CTE's column, whose type and keys
are not known; a comparison of two columns of one table; and a column list that leaves out one of the table's columns. Each
is the other side of a rule above, so none was special-cased.
The last result is `2026-12-16-14-05-38-windows.json`.

The last but one left a join's ON to slice 3's join items altogether, which made declared keys worse than before this slice
(`ON i.order_id = o.|` listed `id` eighth). So the key's other end counts in ON too; where slice 3's items say more (CTEs, link
tables), theirs go first. The last row also pays for two things on purpose: the whole word typed goes first (`left|` is LEFT,
not `left_on`), and a column whose type does not fit no longer falls below the functions once a letter is typed. Since then
`43typo` counts names only; of the functions 83.23 % are not corrected, by rule. Guesses had stood in 40 lists (positions) for a word
typed right and made them look filled; `43guess` counts them, now 0. (The second review found 395 more at words tier 1's own
lists lack, `greatest` or `last_day`: the words now come from every list the product has, and `43guess` types those too.) The benchmark also asks tier 2 a second time where the product
does (the fourth letter of a word its first answer has nothing for): 152 requests per 1,000 characters, 126 before.

Not done on purpose: use counted per clause (0.01 and 0.5 points, for twice the stored rows). JOIN items are slice 3's.

## Slice 3 — join intelligence

Built in `src/editor/completion/joinGraph.ts`, `joinSources.ts` and `joins.ts`, with small hooks in `complete.ts`
(ARCHITECTURE §9 and §16 "Join intelligence"). Measured on the corpus, nothing typed yet / inside the word, the right row
first (in the first five), in percent:

| Position | Before | After |
|---|---|---|
| join target | 12.9 (43.8) / 77.9 (96) | 73.8 (87.6) / 86.4 (96.7) |
| join condition | 46.8 (76.5) / 89.9 (98.6) | 91.5 (96.5) / 97.5 (99.8) |

The corpus writes the select list first, so most statements name the table they wait for (`c.first_name`): without that
signal the join target is first in 40.0 (74.3) / 81.2 (96.4). The scorer learned to follow a row of two joins (7 of the
210 join targets) and to judge a join row after a typed schema. All kinds together: keys per 100 characters 66.8 → 64.8,
names that start 81.7 / 50.9 → 70.9 / 45.3 misses; no other kind changed. The wrong top rows cannot be compared with the
2,652 before: that was counted by the scorer before this slice, which counts 2,717 now, and this slice's own counts 2,652.

The user's own joins ("Remember this join") are kept in store.db (v18, contract 1.33.0) and count as foreign keys.

The review (2026-12-16) found wrong or missing rows in nine places, each fixed with a case in `joins.test.ts`,
`joinAt.test.ts` or the dialog's and the store's tests: several schemas, side tables, plurals, quoting, what a JOIN sees,
where a condition can start, two ways over one link table, and two that took seconds (one key name in every table, CTEs
that read one another). 580 generated statements with the offered rows in them were run on SQLite and DuckDB; the only
ones refused are those whose select list still names another table.

Tests: `joins.test.ts` (227 cases: every engine, and what the names say), `joinAt.test.ts`, `userJoins.test.ts`,
`JoinsDialog.test.tsx`, `UserJoinTests` and a migration test.

## Slice 4 — column-first completion

Built in `src/editor/completion/columnFirst.ts` and `columnIndex.ts` (hook: `foreignItems` in `complete.ts`), `slices.ts`
(work done ahead a few milliseconds at a time), `src/store/columnSearch.ts` and the sidecar's `meta.columns` (contract
1.34.0) for a schema sent by name. ARCHITECTURE §9 "Column-first" and §16 say how it decides.

Measured on the corpus, a column typed before its FROM, the right row first (in the first five), in percent; a row counts
only when the FROM or JOIN it adds is the query's:

| Letters typed | Positions | Before | After | A wrong guess first |
|---|---|---|---|---|
| 1 (nothing is guessed) | 718 | 3.2 (3.2) | 3.2 (3.2) | 0 |
| 2 | 674 | – | 73.1 (84.0) | 6.8 |
| 3 | 636 | – | 76.3 (87.7) | 6.6 |
| 4 | 529 | – | 77.5 (87.5) | 6.0 |
| 5 | 476 | – | 78.8 (87.8) | 5.5 |
| 6 | 434 | – | 81.1 (87.3) | 3.5 |
| 7 | 359 | – | 83.0 (86.1) | 2.2 |
| 8 or more | 654 | – | 84.6 (86.1) | 1.2 |
| **All** | 4,480 | 2.5 (2.5) | 66.7 (73.2) | 4.0 |

With an alias typed (`o.st|`) 72.6 (75.8), without one 23.9 (54.5): there a guess is first only when it is the only one. Misses:
33.3 / 26.8 % against the targets 40 / 15 %. The second target cannot be met from two letters on: the first letter alone is
15.5 %. What else is missing: columns of derived tables, functions and CTEs written further on, and UPDATE … SET before its
FROM. Keys per 100 characters 64.8 → 59.4.

The review of the first version (2026-12-16) changed what an accepted row does to the query: its own names are told apart
from the new table's, no row of it goes, and a join that repeats rows says so and is not offered beside an aggregate. Before
it, a wrong guess was first at 7.4 % of the positions (30.6 % of those without an alias, 3.1 % now), and 56 of 2,915
SQL Server texts did not parse.

The second review (same day) found queries whose result still changed or that no longer ran: `SELECT TOP (5) id`, an alias of a
subquery's own list, `EXTRACT(YEAR FROM created_at)`, an ORDER BY expression over an alias, an inner join where nothing
promises a partner. A list of the forms to leave out is never complete, so the edit now works by the list of those it knows
(`levelNames.ts`): a query with any other token gets no row as soon as one of its words is a column of the new table. And the
join is a LEFT JOIN but over a declared key in a NOT NULL column (ARCHITECTURE §9).

The last review of slices 2 to 4 (same day) found what is around the query: an outer table hidden by one added without an alias
(other values), an outer query or LIMIT that counts rows repeated, the recursive part of a CTE, FOR UPDATE OF, code in a comment,
and ClickHouse, where a second join renames columns. Each became a rule on what is known, not on the text found: a join that
repeats rows only in a query that is the whole statement and calls only functions known to look at one row; every added name
checked against the statement's; and LEFT JOIN without exception, because a key may never have been checked.

Tests: `columnFirst.test.ts` (every engine), `columnSearch.test.ts`, `LargeSchemaModeTests` (`meta.columns`, every engine),
cases in `providers.test.ts` and in the benchmark's `harness.test.ts`. **With data, in the suite:** `addedJoins.test.ts`
writes the rows offered for 207 shapes of a query (the reviewers' among them) into
`sidecar/Querithm.Tests/FileEngines/added-joins.json`, and `AddedJoinsTests` runs each query before and after on SQLite and
DuckDB, three times over seeded rows full of equal names, NULLs and, on SQLite, keys that point at nothing: 2,664 and 3,000
runs, the query's own values, rows and order the same in all; the rows the version before offered for the same shapes failed
883 of 1,965 and 576 of 2,295. Outside the suite: the same shapes in the other six dialects on SQLite (14,670 runs, none
changed but Oracle's `"total"`, which is no column there) and 3,836 rows over the corpus' foreign keys in 21 shapes a dialect
(none changed); 4,159 texts parsed by ScriptDom, none broken. An earlier version of this page said "the same in every one" of
those 21 shapes, which was true and not enough: none of them was one the review found.

**On the servers** (2026-12-16, `CompletionOnServersTests`, `QUERITHM_IT=1`, databases of its own): the texts of slices 3, 4 and
6 and the nested names of C6 run on SQL Server 2022, PostgreSQL 16, CockroachDB 26.2, MySQL 8.4, MariaDB 11.8, TiDB 8.5, Oracle 26ai
and ClickHouse 26.8. `serverQueries.test.ts` writes them to `sidecar/Querithm.Tests/Integration/server-queries.json`.

| | Columns added, before and after | Nested names | JOIN and ON rows | Postfix words | Surrounds |
|---|---|---|---|---|---|
| SQL Server | 213 | 839 | 39 | 61 | 9 |
| PostgreSQL | 226 | 669 | 39 | 61 | 8 |
| CockroachDB | 223 | 825 | 39 | 61 | 7 |
| MySQL | 220 | 691 | 39 | 61 | 6 |
| MariaDB | 220 | 683 | 39 | 61 | 6 |
| TiDB | 220 | 651 | 39 | 61 | 6 |
| Oracle | 200 | 745 | 39 | 61 | 7 |
| ClickHouse | 170 | 577 | 37 | 61 | 5 |

Every one right on the last run, about 50 s for all eight side by side on a busy laptop. Left out and counted: 40 names in a
correlated subquery ClickHouse cannot run yet, and 8 (MariaDB) and 11 (ClickHouse) outside a derived table, which the test
expects the server to refuse.
What they showed, fixed in both tiers with the generator's resolver: the rules of §16 "Names in nested statements" for MySQL,
CockroachDB and ClickHouse, and Oracle's `schema.alias.column`, which does mean the alias. A run of 400 statements an engine
instead of 50 (4,700 to 6,400 names each) was clean after them. Column-first gets no row in a query whose table has a list of
column names after its alias (`orders o(total)`: DuckDB refused the join on `o.id`).

## Slices 2, 3 and 4 together

Measured after slices 3 and 4 were rebased onto slice 2 (2026-12-16), in percent of misses but for the keys; "before" is each
branch alone, slice 2 | slices 3 and 4:

| Metric | Before | Together |
|---|---|---|
| name starts, first / first five | 72.6 / 43.7 \| 70.9 / 45.3 | 67.0 / 41.1 |
| inside a word, first / first five | 18.65 / 3.68 \| 30.83 / 11.09 | 17.85 / 3.62 |
| column before FROM, first / first five | 97.5 / 97.5 \| 33.28 / 26.81 | 33.30 / 26.81 |
| keys per 100 characters | 61.7 \| 59.4 | 54.5 |

One position of "column before FROM" was lost: `SELECT Album|` lists the table `Album`, typed whole, above `AlbumId` (what is
typed decides first). The same rule puts an alias typed whole above a join's condition (`ON p|` for `pt`, 29 positions) and a
table typed whole above a join's row (6). PostgreSQL, Oracle and DuckDB lose 0.1 to 0.3 points of "first five" inside a word
to join rows: `JOIN prod|` lists the tables that link to `products` with their conditions, and `product_tags` is the sixth.
The partner of `a.x = |` comes from the join graph everywhere now: a remembered join and a link by name count in WHERE, and a
CTE's or a derived table's column counts as the one it shows. Tier 1, the two versions run in turn three times on a busy
machine: p95 0.87–1.14 → 1.02–1.49 ms per position.

After the second review of slice 4 (2026-12-16, same corpus): 66.87 / 41.07, 17.78 / 3.62, 33.30 / 26.81 and 54.48, wrong guesses
first 181 → 177, lists without a row 0.67 → 0.69 %.

## Slice 1a — shared scope, scoped references

**Why first.** Find usages and Rename read every statement as one flat list of tables, so a name in a subquery resolves
against the whole statement. A probe on 2026-12-06 showed, on PostgreSQL, MySQL and Oracle alike:

| Text | Asked for | Was |
|---|---|---|
| `SELECT a.id FROM orders a WHERE EXISTS (SELECT 1 FROM customers a WHERE a.id = 1)` | `orders.id` | the inner `a.id` (customers') was an exact hit: Rename would change the wrong column |
| same | `customers.id` | no hit at all |
| `WITH orders AS (SELECT id FROM customers) SELECT id FROM orders` | table `orders` | the CTE reference was an exact hit: Rename would change the CTE |
| `SELECT id FROM orders WHERE customer_id IN (SELECT id FROM customers)` | `orders.id` | the outer `id` only possible, the inner `id` (customers') possible too |

**Design.**

- `StatementScope.Read(tokens, rules, nameOf, …)` runs `PgScopeBuilder` (the completion engine's reader, already
  dialect-aware through `PgCompletionRules`) on one statement and returns its FROM items as token positions: tables,
  derived tables, functions and CTE references, with aliases and query levels. Names stay the finder's own (`nameOf`),
  so each engine keeps its identity rules.
- A CTE is visible after its definition, and inside its own body only under `WITH RECURSIVE` — or always where the
  dialect needs no keyword for recursion (Oracle, SQLite: `PgCompletionRules.CteSelfReference`).
- Qualifiers resolve innermost level first (an inner alias hides an outer one); an unqualified column belongs to the
  innermost level that has a source which may hold it.
- A derived table or CTE between the name and the table makes the hit possible, never exact ("through derived table d").
- Statement-level targets the FROM reader does not cover stay in each finder (DDL `TABLE t`, `REFERENCES`, Oracle
  `DELETE t`, `INSERT ALL … INTO`, `CREATE INDEX … ON`, MySQL `INSERT t`).

**Tests.** The probe's cases per engine (fail before), and the existing reference-finder suites unchanged. Bench #24,
24.mysql and 24.oracle (find usages).

**Result (2026-12-06).** `ScopedReferenceTests` (31 cases over the three engines; 21 failed before the change) and the
existing reference / refactor / completion suites pass. Cost, measured because the scope is built per statement that
names the target: a harness that ran the old and the new finders interleaved in one process pinned to one core
(i5-1335U, compiler server stopped, minimum of the rounds), on about 550 cached modules that all name the target (the
#24 worst case): PostgreSQL at or below the old finder (7.2 → 6.2 ms, 13.4 → 12.3 ms in two shapes), MySQL +5–8 %,
Oracle +4–9 %. What brought the first cut (PostgreSQL 34 → 66 ms) down, each step profiled with `dotnet-trace`: the scope
is built only for statements that name the target, `PgScopeBuilder.Build` skips words that cannot be a clause keyword
by length, positions are found by binary search, items by an array indexed by source id, names are cached per
statement, and the finders no longer copy the whole document's tokens. Medians on this machine varied ±25 % between
rounds, so the §14 bench on the fixture (#24, 24.mysql, 24.oracle) is the number to trust once Docker is up.

**Review round 1 (2026-12-06)** found three regressions, fixed with a case each on every engine: `IF … THEN UPDATE t`
was no target (the reader skipped every `THEN UPDATE`, meant for MERGE's `THEN UPDATE SET`); an inner level of only
unknown items (a table the snapshot lacks) hid the outer target; a derived table, CTE or function at the same level
turned an exact hit into a possible one (now read by its select list). Also fixed: an outer alias beat an inner
unaliased table of the same name. The cost numbers above predate these fixes; the select-list read runs only for a
derived table or CTE beside the target and is cached per statement. Findings left open: [OPEN-ITEMS.md](../OPEN-ITEMS.md).

**Review round 2 (2026-12-06)** measured a quadratic cost on one statement of 4000 `UNION ALL` branches (each lookup
scanned every source of the statement): Find 8× and the alias highlight 13× HEAD. `StatementScope` now walks a tree of
query levels and reads only the levels around a name (falling back to the scan if two levels overlap without
nesting); a test checks the tree against the scan on ten statement shapes. Same harness, Release, minimum of six runs,
this laptop, noisy (the same case varied 2× between runs): HEAD Find 25–45 ms and highlight 20–30 ms; now Find 30–67 ms
and highlight 24–51 ms at 4000 branches, about doubling from 2000 to 8000 (linear). Also fixed: a CTE whose first set
operand is in parentheses was read by its second operand's select list (a wrong exact hit), a data-modifying CTE is
read as unknown, and the lone-table fallback no longer takes a derived table.

**Cost after the review fixes (2026-12-06).** Re-measured on the 550 views, the review fixes had brought MySQL and
Oracle to about +30 % over HEAD. A `dotnet-trace` CPU profile of the MySQL case showed the scope build (38 % of
Find, much of it GC from allocations), the level tree's LINQ sort (6 %) and a LINQ `PREPARE … FROM` check that
predates the change (13 %). Fixes: that check is a loop, the tree is built only above 32 sources, dictionaries are
pre-sized, `TablesThrough` is cached per item and `InsertColumnListAt` returns at once without an INSERT target
(the last two from review round 3). Measured with HEAD's and the new finders loaded side by side in one process
(two `AssemblyLoadContext`s, runs alternating, one core, Release). The laptop switched between a steady mode (about
10 ms per pass) and a slow one (about 110 ms) where ratios swung ±20 %; the steady-mode results, 200–570 runs each:
PostgreSQL 0.78–0.83 × HEAD, MySQL 0.85–0.90 ×, Oracle 1.04–1.08 × (minimum; 0.94 × by median). One statement of
4000 `UNION ALL` branches: 0.02–0.05 × HEAD (HEAD 1.8–3.9 s, now 36–101 ms); 2000 branches over derived tables:
0.13–0.20 × (minimum).

### Open items fixed (2026-12-07)

The misses the slice 1a and 1b reviews left open, each with a `ScopedReferenceTests` (or `FileEngineReferenceTests`)
case per engine that has the syntax; 43 of the new cases failed before the change.

- `EXTRACT(YEAR FROM d)`, `TRIM(… FROM s)`, `SUBSTRING` / `SUBSTR` / `OVERLAY(… FROM …)`: the FROM belongs to the call
  (`PgScopeBuilder.IsCallFrom`), in Find usages and in completion (`EXTRACT(YEAR FROM |)` offered tables).
- Oracle and MySQL hints before a target (`INSERT /*+ APPEND */ INTO t`): already handled (both tokenizers drop hints as
  trivia); the cases stay as regression tests.
- `INSERT … ON CONFLICT … DO UPDATE SET …` (PostgreSQL, SQLite, DuckDB) belongs to the INSERT target alone, subqueries
  cut out, `excluded.c` is the target's column; MySQL's `ON DUPLICATE KEY UPDATE` reads the target beside the SELECT's
  tables, as the server does.
- MySQL `DELETE a, b FROM t a …` (also after a WITH list): the names are uses of the items' aliases or table names
  (`StatementScope.AddReference`).
- `REFERENCES u (id)` owns only its column list on PostgreSQL, MySQL and Oracle too (it gave `id` to the created table;
  on Oracle `u` took every bare name of the statement).
- PostgreSQL `WITH RECURSIVE`: a CTE defined later in the list is visible (`PgCompletionRules.RecursiveForwardReference`;
  "WITH queries need not be ordered"); MySQL, Oracle, SQLite and DuckDB keep the table.
- A column alias list after an alias and a CTE's column list declare names (`StatementScope.Declares`).
- `IS [NOT] DISTINCT FROM` and `x.from` / `x.union` no longer end a derived table's select list when it is read for
  its column names, and a set-operator word after a dot is no operand boundary (a FROM / JOIN after a dot still opens a
  FROM clause in `PgScopeBuilder.Build`: OPEN-ITEMS).
- MySQL and SQLite string aliases (`AS 'n'`, `x 'n'`, MySQL `AS "n"`) name a derived table's column; a string after an
  operator word (LIKE, BETWEEN … AND, THEN …) or a reserved word stays an operand.
- A CTE body no longer sees the FROM items of the query its WITH belongs to (levels around that one stay visible).
- SQLite reads an unqualified table after REFERENCES or `CREATE INDEX s.ix ON` in the created (or altered) object's
  schema (`PgCompletionRules.RelatedTablesInObjectSchema`).

**The two quadratic paths.** `InsertColumnListAt` walked back to the statement's start for every bare name of the
target column; each INSERT target's column list (and each ON CONFLICT / ON DUPLICATE KEY clause) is now a span read
once per statement and found by binary search. `TablesThrough` scanned every item once per derived table or CTE
reference; the items are indexed by position once, each range is found by binary search, and the result is cached
per range (every reference to one CTE shares it). Measured with an A/B console harness that builds HEAD's and this
branch's finders in Release and times `Find(orders.id)`, minimum of 5 passes, two alternating rounds, i5-1335U shared
with other builds (so the spread is wide):

| Shape | HEAD | Now |
|---|---|---|
| `INSERT INTO orders (id) SELECT id FROM customers WHERE id = 1 UNION ALL …` × 4000 | PostgreSQL 501–1008 ms, MySQL 678–780 ms, Oracle 709–815 ms | PostgreSQL 147–155 ms, MySQL 78–103 ms, Oracle 110–125 ms |
| `SELECT id FROM (SELECT id FROM orders) d WHERE id = 1 UNION ALL …` × 4000 | PostgreSQL 485–583 ms, MySQL 562–686 ms, Oracle 586–603 ms | PostgreSQL 224–269 ms, MySQL 203–241 ms, Oracle 118–236 ms |
| SQLite `CREATE TABLE orders (id, x0 … AS (id + 0), …)`, 5,000 generated columns, one REFERENCES | 86–132 ms | 59–104 ms |

The 5,000-column table was only mildly quadratic (the walk ran for the 5,001 names of the target column alone);
`FileEngineReferenceTests` times it with a bound that only catches a gross regression. Also fixed: the `UsesLevelTree`
/ `Levels()` comments name both cases where no tree is built, and `VisibleAt` reads the offset once for both paths.

## Slice 1b — Find usages and Rename on SQLite and DuckDB

**Before.** Both engines refused Find usages and Rename ("not available for SQLite / DuckDB yet"): no reference
finder, and no schema compare to build the rename script from.

**Measured first** (bundled SQLite 3.53 and DuckDB 1.5.6, a scratch probe):

| | SQLite | DuckDB |
|---|---|---|
| `ALTER TABLE t RENAME TO n` / `RENAME COLUMN` | rewrites views, triggers and foreign keys that name it | rewrites nothing: views and macros break ("Table with name t does not exist") |
| Rename a view | refused ("view … may not be altered") | `ALTER VIEW v RENAME TO w` |
| Refused when | another view would break (the whole schema is checked) | the table has an index, a foreign key references it, or the column is in a foreign key ("Dependency Error") |
| A view's bare names | its own schema | its own schema first |
| DDL in a transaction | yes | yes |
| `ALTER TABLE <view> RENAME COLUMN` | refused ("cannot rename columns of view") | refused ("Can only modify view with ALTER VIEW"; no ALTER VIEW … RENAME COLUMN) |
| A table rename that changes only case | refused ("already another table … with this name") | accepted |
| A macro in `duckdb_functions()` | — | one row per overload; parameter types kept, defaults not (`m(a, b := 5)` reads as `m(a, b)`) |

**Design.**

- `FileEngineReferenceFinder` (`Querithm.Intelligence.PgSql/Structure`) serves both: the engine's own tokenizer and
  rules, `StatementScope` for the query levels, every name compared case-insensitively, quoted or not. SQLite
  triggers: the ON table, `UPDATE OF` columns, and `NEW.col` / `OLD.col` in WHEN and the body (whose statements end at
  their own `;` until END). DuckDB: macros (header and calls), a column named like a macro parameter inside the macro
  is possible, `nextval('seq')`, `ALTER / DROP VIEW v`.
- `IRenameScripts` (contract): the eight members a rename script needs, extended by `ISchemaCompareDialect`;
  `IDbProvider.RenameScripts` defaults to `SchemaCompare`. `SqliteRenameScripts` and `DuckDbRenameScripts` implement
  it (§16).
- `RefactorService` rules: SQLite views and triggers are server-updated (the script is the ALTER alone) and a view
  rename is refused with the reason; DuckDB views are created again with `CREATE OR REPLACE` in the order their own
  text gives (`CreateOrderFromText`); a macro that names the old name is left out of the script and the preview names
  it, because the catalog gives no parameter defaults back (review round 1), and when a recreated view calls such a
  macro (DuckDB checks it as the view is created again) the rename is refused with the reason, since rebuilding the
  macro could drop defaults or overloads (review rounds 2–3); the preview lists the foreign keys and
  the indexes that block the rename, and a macro rename is refused. Both engines refuse a rename of a view's column,
  and SQLite a table rename that changes only case, before any script. A kind an engine cannot rename (also MySQL routines, before a
  generic error) is `refactorUnsupported` with the engine's reason, and the Explorer shows that reason on Rename….
- A view created again from its rewritten text (MySQL, Oracle, DuckDB) names an unaliased column by its new name: the
  preview now says so for a column rename (SQLite: the same for the views it rewrites itself).

**Tests.** `ScopedReferenceTests` runs every query-level case on SQLite and DuckDB too (98 cases, all passed on the
first run); `FileEngineReferenceTests` (22 cases after review round 4: triggers, a trigger's BEGIN / END under the cursor, quoting and case, macros, sequences, server tracking);
`FileEngines/FileEngineRefactorTests` (15 cases after review round 4, real files over RPC: find usages in views / triggers / macros / tabs, each
rename script runs and what read the old name works after it, the refusals, a failed DuckDB script changes nothing);
`menus.test.ts` (Rename… availability per engine and kind). Bench: #24.sqlite and #24.duckdb (new).

## Slice 7a — a keystroke in a script of 2 MB or more

**Before.** An edit read only the statements around it again, but the new version of the document copied every token and
statement after it at new offsets: 45 MB of allocations and 81–465 ms p95 per key at the top of a 2 MB script. A quote that
opens a string, and any edit of a MySQL script with a DELIMITER line or mysqldump's `/*!40101 … */`, read all of it again.

**Design.** ARCHITECTURE §16 "Tier-2 document kept in blocks": `DocumentBlock` holds about 2,000 characters of whole
statements at offsets of its own; a version of `PgDocument` is the list of blocks and where each starts. What is read from
every statement (schema switches, triggers, table changes) is kept with the block. MySQL's splitter can start under the
delimiter a block starts under. A request with its cursor in a string that has just been opened is answered from the
region around the edit.

**Result.** 2 MB, all engines, letter / quote / `;` / Enter at the start, middle and end: p50 1.2–3.1 ms, p95 3.8–42 ms
(before 45–202 / 182–699 ms); 4 MB p95 8–33 ms. A 2 MB document keeps 22–29 MB instead of 66–109 MB. The first read of a
script is still whole (in the background from 2 MB on) and now also cuts the blocks: 2 MB median of three alternating runs
PostgreSQL 227 → 254 ms, MySQL 388 → 415, Oracle 381 → 391, SQLite 266 → 311 (runs of one build varied by up to 45 %). SQL Server met the target already at 2 MB. What still
reads the whole script is in [OPEN-ITEMS](../OPEN-ITEMS.md#completion-and-metadata).

## Slice 7b — a schema of 100,000 objects

**Before** (90,000 tables × 20 columns, 10,000 other objects, 30,000 foreign keys; i5-1335U, other builds running). The
snapshot was 244 MB of JSON: 5.7 s to load in the sidecar (363 MB kept), 2.56 GB of memory while it was written, 805 ms to
parse in the webview, 289 MB of its heap. `FROM |` took 48 ms p50 in tier 1 (first 207 ms) and 150–450 ms in tier 2 (p95 to
1.4 s; SQL Server's first request 9 s). Each keystroke during the first load started a load of its own, and every refresh, also
one that found nothing new, made the sidecar read the schema again.

**Design.** ARCHITECTURE §9 "Large schemas" and the §16 row: names first, details by object id; names sorted once per snapshot
in both tiers; equal strings and columns kept once in the sidecar; one load for everyone who asks; an incremental refresh
patches the snapshot held. A tab of a SQLite or DuckDB file is sent its session's own objects only, laid over the file's shared
snapshot, so ten tabs hold the schema once.

**Result.** 12.5 MB of JSON, read in 477 ms and written in 33 ms, parsed in 35–92 ms, 17 MB of the webview's heap; the sidecar
keeps 80 MB. Tier 1 `FROM |` p50 1.6–1.9 ms (the names are sorted ahead, about 65 ms); tier 2 p95 at most 84 ms on every
engine. Details of 200 tables take 9 ms. What is left is in [OPEN-ITEMS](../OPEN-ITEMS.md#completion-and-metadata).

## Slice 1c — result sources: joins and aliases

**Before.** Oracle and DuckDB predicted origins for `SELECT … FROM one_table` only, so every joined result was read-only
there; on every engine a table named twice refused the edit, whatever the output columns were.

**Measured first** (scratch probe on the bundled DuckDB 1.5.6 and SQLite 3.53):

| | DuckDB | SQLite |
|---|---|---|
| Result names of a join | as the tables spell them, equal names repeated unchanged | the driver names origins |
| `t.*` beside `USING (id)` | all of t's columns | all of t's columns; after a FULL JOIN `id` has no origin, after a RIGHT JOIN an unqualified `id` is the right side's |
| `*` beside `USING (id)` | `id` once | `id` once |
| `(m.name)`, `m.name COLLATE x`, `CAST(m.name AS TEXT)` | computed here | traced to m.name; no origin; no origin |
| A select-list subquery | computed here | traced to its column |
| A view | not traced | **the tables under it**, both sides of a self-join alike |
| A temporary table named like the file's | hides it | hides it; the driver names the database (`temp`) |

**Design.**

- `StatementStructure` (`StatementScope.Structure`, read on first use) gives a statement's query levels, set operands,
  clauses, select items and FROM lists with their joins; what it does not know is marked (`Unread`, `TableModifier`), and
  a tracer that needs the whole text understood predicts nothing then.
- `ResultTracer` predicts the origins from it for Oracle and DuckDB; each engine passes how a name becomes a snapshot
  object (synonyms, dictionary, catalogs, ROWID). The hand-written FROM readers are gone.
- `ResultProof` holds the answer of a driver that names tables (PostgreSQL, CockroachDB, the MySQL family, SQLite) against
  the statement, for every result: which table use each column may be, columns that are computed, shapes that are no
  current row of a table. ARCHITECTURE §7. Until the second review a token walk of its own asked for the proof only where
  it had noticed a repeated name.

**Review (2026-12-16).** The first version listed what was wrong instead. A random query generator broke it on SQLite,
PostgreSQL, CockroachDB and the MySQL family: a LATERAL subquery or a derived table that passes the other alias's column
on, `'m'.'name'` and `FROM 'emp'` on SQLite, a CTE SQLite reads before its definition, non-reserved words read as keywords
(`(last)`), a comma after `JOIN … ON …` (the scope builder did not read the item after it: completion and find usages gain
too), `(TABLE emp)`, `AS select`, a data-modifying CTE, a temporary view. All are cases now, and the generator is in the
repository (`RightRow`, `RandomSelect`): it runs on real engines, every text cell names its table, column and row, and a
cell the grid could write must hold the value of the row its key names. In the repository it found four more: on MySQL a
subquery's renamed column, on MariaDB a subquery's alias that is a table's name, on PostgreSQL the NULLs of `LEFT JOIN
LATERAL (SELECT e.name)`, and statements that crash MariaDB 11.8.9 (left out there).

**Second review (2026-12-16).** What the token walk did not notice went to the driver unproven. Found, each a silent wrong
row: `… JOIN kw k ON k.group = 1, task b` (a column named like a clause ended the FROM list), the rows of FETCH, EXECUTE and
CALL, `INSERT INTO t (a, b) … RETURNING id, (SELECT …)`, ROLLUP, FOR SYSTEM_TIME and AS OF; also one call per nested CAST
(a stack overflow), a view lookup over the whole snapshot per result, and on SQLite a schema read that began a transaction.
The walk is gone (`ResultProof`). Given back on the way, because the proof says so: a joined subquery that counts, beside the
table's columns, on the MySQL family; a computed column of the other side of a self-join (locked, the rest editable); a
SQLite subquery in the select list (locked); a DuckDB name that several schemas have. The generator now also makes columns
named like clauses, groups with and without ROLLUP, window functions, CTEs that only a condition reads, DML with RETURNING
(rolled back), and statements whose query is not their text; and for a sample of each engine it goes the whole way, text →
`query.execute` → `data.applyPatch`, and checks that exactly the cell shown changed. Runs of 3,000 statements, 0 wrong
(run / editable): SQLite 2,308 / 904, DuckDB 2,043 / 726, PostgreSQL 16 and 17 1,813 / 805 each, CockroachDB 1,976 / 872,
MySQL 8.4 1,890 / 689, MariaDB 1,794 / 716, TiDB 1,770 / 655, SQL Server 1,638 / 643, Oracle 1,534 / 671; and on each
40 edits written to their row and 40 read-only verdicts agreed on the way through the RPC. With the proof switched off
the same run writes 435 wrong rows on SQLite.

**Third review (2026-12-16).** Found, again silent wrong rows: a subquery's column read bare outside when its name was missed
(nested LATERAL queries, a column list with a shorter alias list, string aliases, `name:1`, names over 63 bytes); a name that is
another table on the connection (USE, SET search_path, temporary tables on DuckDB's `main.t` and the MySQL family,
EXECUTE AS, a renamed table); SQL Server's result sets after a trigger's or a failed SELECT; PostgreSQL's inherited
tables, columns renamed since the metadata was read and `standard_conforming_strings = off`. And one that is not about
editing: a recursive query failed on SQLite with "no such table" since 0.1.0 (the driver looks up the table SQLite names for each column).
Fixed by class (ARCHITECTURE §7 (4) and (6)), not by spelling. On the way: Apply could borrow a connection whose temporary
table hides the real one. Given back: `SELECT e.id, e.name, count(d.id) … GROUP BY e.id, e.name`. The generator makes these
families now (`Renamed`, `Moved`, inherited tables, a trigger before the SELECT); with the three guards against missed names off, the same run writes 11 wrong
rows on SQLite. Runs of 3,000 statements, 0 wrong (run / editable): SQLite 2,302 / 859, DuckDB 2,009 / 692, PostgreSQL 16 and 17
1,837 / 779 each, CockroachDB 1,895 / 801, MySQL 8.4 1,913 / 654, MariaDB 1,831 / 775, TiDB 1,787 / 589, SQL Server
1,728 / 610, Oracle 1,601 / 704; 40 edits each through the RPC.

**Fourth review (2026-12-16).** About 2,130 statements of its own. Found and fixed: (1) on a marked SQL Server connection the question
about names ran between two batches and answered the next one's @@ROWCOUNT and @@ERROR, so a script wrote 1 for 2; it is not
asked before a batch that reads them or runs a procedure (`ReadsLastStatement`). Found beside it: on MySQL, MariaDB and
TiDB `ROW_COUNT()` was -1 in every script, because Querithm reads the warnings after each statement. (2) SQL Server: a
conditional RETURN with a trigger's result set, SET NOEXEC / PARSEONLY / FMTONLY, an alias or CTE named `#a`. (3) MariaDB:
`SET STATEMENT … FOR`, `BEGIN NOT ATOMIC`. (4) DuckDB: `mAiN.t`. (5) CockroachDB: `SELECT * FROM database.table` was refused.
(6) A table renamed and its name given to a view: Oracle's metadata kept the old name for good (its change marker did not hold
the name), and a finding up to 60 s old settled the next one. (7) TiDB: a Cancel in the first milliseconds reached the driver
in SHOW WARNINGS and left the tab's transaction unusable, ROLLBACK too. The generator's runs give the numbers of the third
review's, 0 wrong; the two reviews' own files (91, on all engines) keep 12 marks, each a row that is right: the user's own
uncommitted change, a value from before a trigger or a generated column, a row the batch then deleted, the tab's new database after USE.

**Last review (2026-12-16).** (1) SQL Server: the question about names ended the user's transaction, as a deadlock victim or at its own
10 s limit under XACT_ABORT, and nobody was told. It is now asked at most once a run, before its first statement, with no
transaction open (ARCHITECTURE §7 (6), §16); `ReadsLastStatement` and what depended on it are gone. (2) Four shapes tied one
statement's rows to another's table (SET STATISTICS PROFILE from an earlier run, a new table under a default schema of the
user's own, nested DML into a temporary table, a DDL trigger behind SELECT INTO and UPDATE STATISTICS): any set that does not look
like its statement's ends the batch's editable results, and every statement but a short list may have a trigger's rows behind
it. (3) ROW_COUNT() after a warning and in a routine: the driver sends SHOW WARNINGS itself while somebody listens. (4) Columns and
tables that differ only in case. (5) A refresh could keep a table without its columns for good: the marker and the
columns are read by two statements.

**Tests.** `ResultProofTests` (each shape's proof), `JoinedResultTests` (the traced joins on Oracle and DuckDB; each shape on PostgreSQL, CockroachDB, SQLite,
DuckDB, Oracle and SQL Server), `FileEngines/JoinedResultFileEngineTests` (SQLite and DuckDB files: Apply changes exactly
the row shown, a self-join by one alias too, a NULL row of an outer join names none, views, temporary tables),
`FileEngines/RightRowFileEngineTests` and `Integration/RightRowIntegrationTests` (the generator and the review's
statements), and an integration case per server engine beside its grid-edit ones (run on every engine but ClickHouse, whose
grid is read-only). A dozen older cases expected a refusal that slice 1c lifts (a self-join or a subquery beside the table,
every output column from one alias); each now selects a column of the other side instead, and the lifted shape is a case of
`JoinedResultTests`.

## Slice 1d — clauses, select items and column references

`StatementScope.Structure` (`Querithm.Intelligence.PgSql/Structure/StatementStructure.cs`, `ColumnReferences.cs`). What
slice 5 uses, all of it documented on the members:

| Need | Member |
|---|---|
| The statement | `StatementScope.Read(codeTokens, rules)`: names and their comparison from the dialect's `PgCompletionRules` |
| Query levels and set operands | `Structure.Levels`, `QueryLevel.Operands` / `.Parent`, `OperandAt(token)`, `QueryOperand.InSetOperation` / `.Statement` |
| Clause spans | `QueryOperand.Clauses` (`QueryClause.Kind`, `.Keyword`, `[Start, End)`, `.OfSetOperation`), `ClauseAt(token)` |
| FROM items of a query, its joins | `QueryOperand.Items` (`ScopeItem`s); a join's ON / USING are clauses; `MergesColumns`, `HidesJoinSide` |
| Select items | `ItemsOf(clause)`: range, alias, star / qualified star / star expression / column / expression; `CallsOf(clause, item)`: aggregate, window |
| Columns a clause names | `ReferencesOf(clause)`: the dotted name's tokens, `Role` (read, SET / INSERT target, merged by USING), `InAggregate`, `Star`, `System` |
| May the name be a select alias | `AliasesIn(kind)`: none, as a whole item, anywhere |
| Whose column it is | the scope: `Qualifier`, `VisibleAt`, `Owners`, `Projects` |
| What else a bare name may be | `ColumnReference.MayBeRow` (a FROM item's name: `to_jsonb(t)`), `.MayBeText` (SQLite `"bob"`), `.System` (rowid, ctid) |
| When to say nothing | `QueryOperand.Unread` is not -1 (references are empty then) |

Not a column, so never in the list: names of functions, types (`CAST`, `::`, column definitions), collations, windows and
named arguments; the dialect's keywords; declared aliases; literals, parameters, variables; date parts (`EXTRACT`,
`TIMESTAMPDIFF`, `INTERVAL x DAY`); JSON_TABLE's definitions; struct keys; lambda parameters (DuckDB, ClickHouse); a table
after SQLite's or ClickHouse's IN; a cursor; MySQL's row alias (`VALUES (…) AS n (x)`); the arguments of functions that take
options, tables or dictionaries. `StatementStructureTests` also reads the benchmark's real-world queries of every engine
and checks that each name read as a column is one of its schema's or one the text gives.

**Measured** (SQLite 3.53, DuckDB 1.5.6): 63 of SQLite's 147 keywords cannot be a bare column or are a value, the others are names (`key`,
`plan`, `offset`, `end`). A select alias: SQLite takes it in WHERE, ON, GROUP BY, HAVING and ORDER BY, not in the select
list; DuckDB in WHERE, HAVING, QUALIFY, WINDOW, DISTINCT ON, ORDER BY and later select items, in GROUP BY only as a whole
item, not in ON or LIMIT; PostgreSQL 17 and CockroachDB in GROUP BY and ORDER BY as a whole item; MySQL, MariaDB, TiDB and
Oracle 26ai in HAVING and ORDER BY anywhere and in GROUP BY (as a whole item but on MariaDB, where it may stand in an
expression). `StructureFileEngineTests` asks the two file engines again on every run, `RightRowIntegrationTests` the servers.

**Tests.** `StatementStructureTests`: about 100 cases over the eight dialects (each statement's clauses and references in one
line), every corpus statement cut at each token, started at each token and with each token missing (over 10,000 texts, none
throws, every reference lies in its own clause and query), 100,000 nested parentheses, 4,000 `UNION ALL` branches, cancel.

**Cost.** Find usages does not read it. 550 views that all name the target, the finders of `ee196c5` and of this branch
side by side in one process on one core, 200 alternating runs, twice, on a machine other agents were building on:
PostgreSQL 1.01 × (minimum of the runs), MySQL 1.02 ×, Oracle 0.98–1.01 ×, about the spread between the
two rounds. Reading the structure of a 111-token view: scope 5.0 µs, clauses 3.4 µs more, all references 4.0 µs more. 1,000 /
2,000 / 4,000 / 8,000 `UNION ALL` branches (28,000–224,000 tokens): references 1.6 / 3.4 / 10.9 / 26.2 ms (minimum,
garbage collection held off).

## Slice 5 — names checked while typing

**Design.** ARCHITECTURE §9 "Names checked while typing" and §16. One set of rules (`Querithm.Intelligence.Catalog/Checks`:
`CheckModel`, `NameChecks`) reads `CheckQuery`s — a query's sources, the names in each clause, its grouping — and two
readers make them: `TokenChecks` / `StatementCheck` / `ScriptFacts` on slice 1d's structure, `TSqlChecks` / `StatementReader`
on ScriptDom. `ScriptFacts` (what a statement does to the names of the others) is kept with the document's blocks (slice
7a), so a keystroke reads one block's again. The webview part is `src/editor/nameChecks.ts`.

**How "no false warning" was checked.** The benchmark's 238 queries on their nine engines, and `LiveCheckJudge`: random
statements in the shapes people write (`RandomQuery`, half of them with one seeded mistake) and the odd ones of the grid-edit
test (`RandomSelect`), run on the engine; none it accepts may have a warning. Three seeds, nine engines, PostgreSQL 16 and
17, MySQL and MariaDB. Every wrong warning it found became a rule and a case of `LiveCheckRuleTests`.

| Engine | Usual statements run, with a warning | Refused, reported | A fix made it run |
|---|---|---|---|
| SQLite | 2,027, 0 | 973, 963 | 854 of 881 |
| DuckDB | 1,809, 0 | 1,191, 1,065 | 947 of 1,033 |
| PostgreSQL 16, 17 | 1,697, 0 | 1,303, 1,167 | 976 of 1,081 |
| CockroachDB | 1,693, 0 | 1,307, 1,167 | 976 of 1,081 |
| MySQL 8.4 | 2,139, 0 | 861, 802 | 699 of 728 |
| MariaDB | 2,120, 0 | 880, 789 | 666 of 690 |
| TiDB | 2,058, 0 | 942, 802 | 703 of 728 |
| SQL Server | 1,886, 0 | 1,114, 1,029 | 915 of 994 |
| Oracle | 1,864, 0 | 1,136, 1,019 | 920 of 991 |
| ClickHouse | 1,673, 0 | 1,327, 874 | 681 of 845 |
(The default seed, 3,000 statements per engine. "Refused" also counts what no name check can find: types, syntax, joins the
engine does not have.) With one letter added to a name of the benchmark's queries, at each place in turn: reported at SQLite 200 of 207 places, DuckDB 189 of 217, PostgreSQL 272 of 281, CockroachDB 198 of 211, MySQL 238 of 256, TiDB 210 of 220, SQL Server 286 of 308, Oracle 227 of 257, ClickHouse 197 of 209.

**Review (2026-12-16).** About 2,800 statements of a reviewer's own found 11 kinds of warnings on right statements, one fix that
did not run, one that would have written other values, one statement that ended the checks of its whole script, and 14 to
21 s for 200 unknown tables among 20,000 (0.13 to 0.23 s now, 2026-12-17). Each is a case of `LiveCheckRuleTests` (61 of them failed before
the fix), and `RandomQuery` writes the forms it lacked: brackets around AND and ON, ROLLUP, USING, subqueries of an upsert and
of RETURNING, names before USING, packages, the engines' own tables. That found one more (an alias inside ROLLUP on
DuckDB). The reviewer's statements again: 0 of the ones that run are marked but three whose table or function was
made after the metadata was read.

**Second review (2026-12-16).** About 500 new texts, the statements of ORMs, dbt, dumps and monitoring tools among them, and the
judge with seeds 7 and 99: five more wrong marks (an Oracle package's function over a table with a column of that name,
ClickHouse aggregates with parameters, MySQL's `@@sql_mode`, its SET_VAR hint, DuckDB's GROUP BY 1 of a name that is an alias
too) and fixes that ran and gave other values: a package's function became a column, and GROUP BY got the column of a selected
expression. Cases: `LiveCheckSecondReviewTests` (115 of 146 failed before). After the fixes, one letter added to every name of
those texts is marked in as many places as before or more (`@@sql_mode` scripts aside), and none of 110,000 places to pause at in
the texts shows a mark outside the statement being typed.

**Tests.** `LiveCheckRuleTests` (each rule on each engine, its first fix applied and checked again, what must stay silent,
ranges, long scripts), `LiveCheckTests`, the judges, `LiveCheckTimingTests`, `LanguageRpcBoundsTests`, `CompletionBudgetTests`
(newest wins, deadline), `nameChecks.test.ts` (when a mark may be seen, fixes, cells, settings), and a step of the UI smoke
run (`--cockroach`): a misspelt column, Ctrl+., the fix.
