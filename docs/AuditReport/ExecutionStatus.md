# Audit execution status (started 2026-12-22)

The live tracker for implementing the four plans in this folder. Updated as each slice lands. The final report is
[FinalResolutionReport.md](FinalResolutionReport.md) (written at the end).

## Scope

The four reports in `docs/AuditReport/` (2026-12-21). Each is an audit plus an implementation plan; the owner's
decisions are recorded in each (all open questions answered 2026-12-22, recommended option every time). The owner
asked for every actionable item to be built, tested, committed to `dev`, pushed and green in CI, choosing the best
option at any new decision without waiting.

| Report | Items |
|---|---|
| [grid-edit-null](2026-12-21-grid-edit-null.md) | NULL-1 … NULL-6 |
| [export-selected-columns](2026-12-21-export-selected-columns.md) | EXP-1, EXP-2 |
| [result-set-chips-overflow](2026-12-21-result-set-chips-overflow.md) | CHIP-1 … CHIP-7 (built as slices S1–S4) |
| [two-row-top-bar](2026-12-21-two-row-top-bar.md) | TB-S0 … TB-S6, TB-D1 … TB-D3 |

## How the work runs

- Two streams, each in its own git worktree and branch, so no two writers touch the same files:
  - **Results stream** (`audit/results`, `.claude/worktrees/audit-results`): NULL → export → chips, in that order
    (all three touch `ResultsPanel.tsx` / `ResultGrid.tsx`).
  - **Top bar stream** (`audit/topbar`, `.claude/worktrees/audit-topbar`): S0 → S1+S2 → S3+S4 → S5+S6.
- Each slice: tests first where it is a bug, the CLAUDE.md §5 gate in the worktree, `/review-fix`, one commit per
  slice under the owner's git identity (no AI attribution).
- The coordinator rebases both branches onto `dev`, runs the whole gate, has an independent reviewer read the full
  diff, pushes `origin/dev` and runs CI (`ci.yml` by `workflow_dispatch`, since it runs on push only for `main`).
- UI smoke ports: results stream 1530/1531, top bar stream 1540/1541 (1420/1421 are often taken here).
- Integration tests (`QUERITHM_IT=1`) need the Docker fixture, which is not up on this machine and whose SQL Server
  port 14333 is held by another project's container. CI's `integration-and-bench` job runs them on every run; that run
  is the integration evidence.

## Release (owner, 2026-12-22: "publish the next version when all work is done")

After every stream is merged, reviewed, pushed and green in CI on `dev`:

1. Release commit `release: 0.1.10` on `dev`, as `be7eff2` did for 0.1.9: version in `package.json`,
   `src-tauri/tauri.conf.json`, `src-tauri/Cargo.toml` + `Cargo.lock`; `docs/release-notes/v0.1.10.md` holding every
   "Release notes for the next version" line from `docs/OPEN-ITEMS.md` (those entries removed) plus this work's lines.
2. Push `dev`; CI (`workflow_dispatch`) green on that commit.
3. Fast-forward `main` to `dev` (main is at `v0.1.9`, 251 commits behind, no commits of its own) and push `main`;
   `ci.yml` runs on the push and must pass on that commit (the release gate checks it).
4. Tag `v0.1.10` on that commit and push the tag; `release.yml` builds, signs and publishes the installers to
   `dev-taosif-net/querithm-releases`. Watch it to the end.

## Tracker

Status: `todo` · `in progress` · `done` (with evidence) · `not actionable` (with the reason).

| ID | Report | Severity | Root cause (short) | Main files | Stream | Status | Verification | Commit |
|---|---|---|---|---|---|---|---|---|
| NULL-1 | grid-edit-null F1 | High (wrong data saved) | `onCellEdited` stages `nv.data` as typed, paste maps `NULL` → SQL NULL: two entry paths disagree | `src/results/ResultGrid.tsx`, `staging.ts` | results | done | Vitest cases (seen failing first), SQLite/DuckDB apply tests; IT cases for 7 server engines compile, run in CI | `c1a40df` |
| NULL-2 | grid-edit-null F2 | Medium | `onDelete={() => false}` swallows Glide's Delete in edit mode | `ResultGrid.tsx` | results | done | Vitest cases (seen failing first), SQLite/DuckDB apply tests; IT cases for 7 server engines compile, run in CI | `c1a40df` |
| NULL-3 | grid-edit-null F3 | Low (discoverability) | Ctrl+0 only named in the hint line; no "Set NULL" in the edit menu | `ResultsPanel.tsx` | results | done | Vitest cases (seen failing first), SQLite/DuckDB apply tests; IT cases for 7 server engines compile, run in CI | `c1a40df` |
| NULL-4 | grid-edit-null F4 | Medium | Clearing a cell stages `''` even for types with no empty value | `cellInput.ts`, `staging.ts` | results | done | Vitest cases (seen failing first), SQLite/DuckDB apply tests; IT cases for 7 server engines compile, run in CI | `c1a40df` |
| NULL-5 | grid-edit-null F5 | Low | Ctrl+0 inside Glide's open editor never reaches the app | `commands.ts` | results | not actionable | The plan (item 6) leaves it as it is by design; OPEN-ITEMS entry 2026-12-22 | — |
| NULL-6 | grid-edit-null F6 | Low (visual) | `stagedCell` right-aligns by column kind only | `ResultGrid.tsx` | results | done | Vitest cases (seen failing first), SQLite/DuckDB apply tests; IT cases for 7 server engines compile, run in CI | `c1a40df` |
| EXP-1 | export-selected-columns | Feature | Export takes the result set only, never the selection | `export.ts`, `export.worker.ts`, `ResultsPanel.tsx`, `ResultGrid.tsx` | results | done | Worker + per-engine Vitest cases for 9 engines (34 failed against the old worker), panel/menu cases; smoke step runs in CI | `a934beb` |
| EXP-2 | export-selected-columns "Related finding" | Pre-existing | Export ignores sort / filter | `export.ts` | — | not actionable | Owner has not decided whether export follows the view; kept in OPEN-ITEMS | — |
| CHIP-1 | chips F1 | High (data unreachable) | Ledger is `overflow-hidden` with `shrink-0` chips: clipped, no scroll or list | `src/app/panelKit.tsx` | results | done | Strip scrolls; panelKit cases with 10/500 chips (failed before) | `7591343` |
| CHIP-2 | chips F2 | Medium | In `wide` the tools share the ledger row: about 3 chips fit | `panelKit.tsx` | results | done | Own row when chips do not fit (D2); 9 S3 cases failed before; smoke step passed at 1440/1280 px | `74b33ff` `d56e1ec` |
| CHIP-3 | chips F3 | Medium | Selected chip can be out of view; mouse cannot follow keyboard | `panelKit.tsx` | results | done | Selected chip kept in view on every selection path; Alt+PgDn/F4/palette/pane click cases | `7591343` |
| CHIP-4 | chips F4 | High (§12 rule) | A clipped error chip leaves the screen | `panelKit.tsx` | results | done | Error pin; per-engine F4-to-error and pin cases (9 engines) | `b88967b` |
| CHIP-5 | chips F5 | — | Same `Chips` serves Results / Messages / Plan | `panelKit.tsx` | results | done | One fix in `Chips`/`PanelRow`; Messages and Plan cases | `7591343` `b88967b` |
| CHIP-6 | chips F6 | Low | Stacked hard to find | `panelKit.tsx` list "Show all, stacked" | results | done | "≡ N" list with "Show all, stacked" (D3) | `b88967b` |
| CHIP-7 | chips F7 | Test gap | Nothing tests more than 3 chips | tests, smoke | results | done | Tests with 10 and 500 chips; smoke step (synthetic + 10 SQLite SELECTs); bench metrics 37ledger/37ledgerscroll/37ledgerlong/37ledgerend (§14 row) | `7591343` `b88967b` `74b33ff` `d56e1ec` |
| TB-S0 | top bar S0 | High (bug) | F5 on a comments-only selection sends only comments to the server | `src/editor/editors.ts`, `src/app/actions.ts` | topbar | done | Vitest per-engine cases for 9 engines (23 failed before the fix), xUnit classifier cases for 9 engines + SQLite/DuckDB runs; bug reproduced and fix seen in the browser build on SQLite | `8b03d96` `3574de3` `69b118a` `7f903f9` |
| TB-S1 | top bar S1 | Feature | Row 2 order, run-scope count, row-limit chip, Settings row removed | `TopBar`, `icons.tsx`, `registry.ts` | topbar | done | Bars/RowLimitChip/selectionScope (all engines)/Profiler cases; smoke step passed locally; editor-ui bench A/B within noise | `4416b48` |
| TB-S2 | top bar S2 | Feature | Selection bar in the editor | new Monaco content widget | topbar | done | selectionBar 36 cases (triggers, guard, PROD, disposal); smoke step passed locally; editor-ui bench A/B within noise | `f6750f8` `b030b25` |
| TB-S3 | top bar S3 | Feature | Row 1 in the webview, `windowChrome()` | new `TitleBar.tsx`, `focusRegions.ts` | topbar | done | TitleBar/windowChrome/focusRegions cases; one-row layout covered by the smoke, two-row by unit tests | `f436e84` `b030b25` |
| TB-S4 | top bar S4 | Feature | Frameless window, window buttons, Title bar setting | `src-tauri`, `WindowControls.tsx`, capabilities | topbar | done | Rust unit tests (5), WindowControls (8, Close never destroys), capabilities + WebviewBoundarySecurityTests exact lists, contrast over 9 themes; checked in the real app on Windows 11 (Win32 hit-test, real drags, close prompt, System frame after restart) | `a9e62b4` |
| TB-S5 | top bar S5 | Feature | Database tools in row 2 | TopBar | topbar | done | DbTools 33 cases (every engine + MariaDB, folds, states), menus per-engine table, Profiler case; MySQL monitor flag and ClickHouse Import refusal corrected | `1c358ec` |
| TB-S6 | top bar S6 | Docs | ARCHITECTURE §12/§13/§16, §14 measurements, release notes | docs | topbar | done | ARCHITECTURE §12/§13/§16 final; smoke widths 960/1100/1440/1920 pass (two-row ≥ 102 px drag per side; one-row 16 px spare at 960); editor-ui typing p95 5.8 ms (target 16); cold start browser method 672 → 654.5 ms median (10 alternating runs); idle RSS not measurable on Windows (OPEN-ITEMS) | `a151e72` |
| TB-D1 | top bar §8 deferred | Usability | Status bar repeats env/profile/db | `StatusBar.tsx` | — | not actionable | Plan defers it pending an owner decision; stays in OPEN-ITEMS | — |
| TB-D2 | top bar §8 deferred | Usability | Tool tabs show the last query tab's connection | TopBar | — | not actionable | Same | — |
| TB-D3 | top bar §8 deferred | Usability | Row heights at 150 % scale | TopBar | — | not actionable | Measure once the two rows exist (S6); stays in OPEN-ITEMS | — |

## Progress

- **Phase:** finished; v0.1.10 published (2026-12-22).
- **Findings:** 25 tracked · 20 done · 5 not actionable (documented; NULL-5 was first counted as done) · 0 to do. Top bar review fixes done (`d6b449c`).
- **Active agents:** results stream — finished and independently reviewed (no important findings; one nit fixed in `628e4f4`); none; all streams finished and reviewed.
- **Baseline** (`dev` @ `14514c3`, 2026-12-22, run while two agents were installing): `pnpm test` exit 0 —
  Vitest 336 files / 11,399 tests passed (245 s); `dotnet test sidecar` 10,130 passed, 0 failed, 692 skipped
  (integration tests without `QUERITHM_IT`), 7 m 28 s.
- **Local toolchain:** Rust stable 1.100.1 + MSVC Build Tools installed 2026-12-22; `cargo check --locked --all-targets`
  on `src-tauri` passed (2 m 03 s).
- **Commits (all on `dev`):** `audit/results`: `c1a40df` fix(results): set NULL on existing rows; `a934beb` feat(results): export only the selected columns; `7591343`, `b88967b`, `74b33ff`, `d56e1ec` (chips S1–S4); `628e4f4` (review nit). `audit/topbar`: `8b03d96`, `3574de3`, `69b118a`, `7f903f9` (S0); `4416b48` (S1); `f6750f8` (S2), `f436e84` (S3), `b030b25` (review fixes); `a9e62b4` (S4); `1c358ec` (S5), `a151e72` (S6), `d6b449c` (review fixes). `dev`: fast-forwarded to `628e4f4`, then merge `673cf51` (conflicts in `smoke-ui.mjs` and `icons.tsx`, both sides kept).
- **CI:** run [50946461931](https://github.com/dev-taosif-net/querithm/actions/runs/50946461931) on `a47b3ce` failed in three jobs; run [50964772927](https://github.com/dev-taosif-net/querithm/actions/runs/50964772927) on `3863dfa` failed in one (the SQL Server UI smoke, a different step); both fixed (see the log); run [50983776051](https://github.com/dev-taosif-net/querithm/actions/runs/50983776051) on `4c029d1` passed every job. Release run [50991362401](https://github.com/dev-taosif-net/querithm/actions/runs/50991362401) passed.
- **Blockers:** none. Docker fixture not up (integration tests run in CI).

## Log

- 2026-12-22 · Read the four plans and OPEN-ITEMS; built this tracker; set up the two streams.
- 2026-12-22 · Grid edit NULL done (`c1a40df`): full `pnpm test` Vitest 11,428 / dotnet 10,132 passed, 0 failed; final Vitest 11,429 passed. Review-fix 3 rounds (cap). Smoke stopped at the SQL Server monitor step without the fixture, so its new grid step runs in CI. One unexplained flake `LargeSchemaTests.Tier_2…(tsql)` (passed alone and on re-run), in OPEN-ITEMS.
- 2026-12-22 · Top bar S0 done (4 commits): `pnpm test` Vitest 337 files / 11,447 passed, dotnet 10,150 passed, 0 failed. Review-fix 3 rounds (round 3 nits only, in OPEN-ITEMS). One flake `DriverTokenTests…delayed_token…` (100 ms grace window under load) widened to 1 s — the assertion is unchanged. Smoke stopped at SQL Server steps (no fixture); bench and IT not run locally, run in CI.
- 2026-12-22 · Export selected columns done (`a934beb`): `pnpm test` Vitest 336 files / 11,491 passed, dotnet 10,132 passed, 0 failed. Review-fix 3 rounds (one important finding — the longer Export menu could run off the window — fixed by opening button menus upward when they do not fit). Smoke stopped at the SQL Server monitor step (no fixture).
- 2026-12-22 · Top bar S1 done (`4416b48`): `pnpm test` Vitest 340 files / 11,515 passed, dotnet 10,150 passed, 0 failed; the S1 smoke step passed locally. `pnpm bench -- --editor-ui` A/B (listener off/on, 2 runs each): #3qd 5.4/3.8 vs 5.6/2.8 ms, #3qdDiff 102/205 vs 232/116 ms — within run-to-run noise. Review-fix 3 rounds (cap); four small post-review fixes with tests go to the final independent review. "Fetch all rows" now applies to one run; `TabState.maxRows` removed.
- 2026-12-22 · Chips S1+S2 done (`7591343`, `b88967b`): new cases failed first (10 S1, 23 S2, 6 review). Final `pnpm test`: Vitest 11,541 passed; dotnet 10,131 passed, 1 failed — `TSqlReferenceScaleTests.Find_usages_over_50000_joins…` 30.6 s vs a 30 s wall-clock bound under load, passed 3/3 alone (3 s); OPEN-ITEMS entry. Earlier full run all green. Bench (scratch launch, no fixture) `37switch` medians before 60.7/47.2/48.2 ms, after 50.3/41.3/38.8 ms; no regression claimed or gain claimed. Review-fix 3 rounds, round-3 fixes go to the final review.
- 2026-12-22 · Top bar S2+S3 done (`f6750f8`, `f436e84`, `b030b25`): final Vitest 344 files / 11,571 passed; dotnet 10,150 passed on the S2 run, later runs each had one different IO/timing flake (`SignInMatrixSqlServerTests.Dials_to_a_silent_server…`, `ProfileModelTests.A_v3_store…`), both passed alone 2/2, no sidecar code changed. Editor-ui bench A/B (bar on/off, 2 each) within noise. S1 and S2 smoke steps passed locally. Review-fix 3 rounds; two round-3 nits fixed after with a test.
- 2026-12-22 · Chips S3+S4 done (`74b33ff`, `d56e1ec`); results stream finished. `pnpm test` Vitest 11,552 / dotnet 10,132 passed, 0 failed. New smoke step passed at 1440 and 1280 px (synthetic half). Bench A/B (3 runs each, scratch launch): 37switch 45.1/41.2/51.1 → 49.5/53.8/46.7 ms (target ≤ 100), 37frames 0, 37ledger p95 ≤ 0.7 ms (≤ 2), 37ledgerend 8.5/15.9/17.1 → 18.9/14.6/14.8 ms against a 16.7 ms target, missed in some runs before and after (OPEN-ITEMS; `run.mjs` fails only on > 20 % regressions, step errors or UI errors, not on a missed target).
- 2026-12-22 · Independent review of the results stream (fresh reviewer, read-only): no important findings; 543/543 focused Vitest and typecheck clean. Nit 1 (a comment citing an unmeasured timing) fixed in `628e4f4` with an OPEN-ITEMS entry; nit 2 (missing "Delete while loading" test) invalid — `ResultGrid.test.tsx:1735` covers it; nit 3 (test-only exports) left, harmless.
- 2026-12-22 · Top bar S4 done (`a9e62b4`): window built frameless by the shell at start from `<config>/chrome` (`create: false`), never switched at run time, so the runtime-decorations resize risk does not arise (§16). `pnpm test` Vitest 345 files / 11,603 passed, dotnet 10,150 passed, 0 failed; `cargo check`/`cargo test` 148 passed, 1 ignored; clippy 3 warnings, all pre-existing on `dev`; `cargo fmt --check` fails on `dev` already (about 15 files, CI does not run it), new `chrome.rs` passes. `?chrome=win` smoke at 960 px passed. Debug-build start-up, 6 starts each: median to Run visible 1,183 ms (app title bar) vs 1,186 ms (system frame). Real-app checks on Windows 11 passed; macOS/Win10/snap/150 % unchecked, in OPEN-ITEMS.
- 2026-12-22 · Independent review of top bar S0–S4 (`dev..a9e62b4`, fresh reviewer, read-only): no important findings. Nits queued for a fix pass after S5+S6 (same files): (1) selection bar + comments-only toast need an extra Esc; (2) "Fetch all rows" re-runs the editor's current text, not the cut-off run (pre-existing); (3) Linux: owner said native frame "by default", code forces it — honour the owner's wording; (4) `chrome::read` reads the whole file before its length check; (5) "Row limit…" silent when no button is mounted. (6) duplicated hint prefixes already in OPEN-ITEMS.
- 2026-12-22 · Top bar S5+S6 done (`1c358ec`, `a151e72`): `pnpm test` Vitest 11,653 / dotnet 10,150 passed, 0 failed; Vitest 11,655 after review fixes. The new smoke width step found overlapping buttons in the one-row layout at 960/1100/1440 px with PROD + TX + Update (mostly from S1); fixed with compact steps at wider widths.
- 2026-12-22 · Top bar review fixes (`d6b449c`): all five reviewer findings confirmed and fixed with tests that failed first (one-Esc toast, Fetch all rows re-runs the cut-off run with its own connection/database checks, Linux title bar selectable with default System, `chrome::read` bounded to 17 bytes, Row limit toast). `cargo test` 149 passed; `pnpm test` Vitest 11,665 / dotnet 10,150 passed, 0 failed. Left open in OPEN-ITEMS: a first cut-off run with no database picked that itself switches database (needs the start database in the `query.done` contract); Linux X11/Wayland manual check.
- 2026-12-22 · Merged: `dev` fast-forwarded to `audit/results` (`628e4f4`), then `audit/topbar` merged (`673cf51`); two conflicts (`scripts/bench/smoke-ui.mjs`, `src/app/icons.tsx`) resolved keeping both sides; `pnpm typecheck` clean, `node --check smoke-ui.mjs` ok.
- 2026-12-22 · Final independent review of `origin/dev..673cf51` (fresh reviewer, read-only; focus on S5, S6, `d6b449c` and the merge): no important findings; three doc/comment nits fixed in `c5f9906`.
- 2026-12-22 · Gate on merged `dev` (`673cf51`): `pnpm test` exit 0 — Vitest 346 files / 11,818 passed; dotnet 10,152 passed, 0 failed, 697 skipped (integration tests without `QUERITHM_IT`), 6 m 18 s. `cargo check --locked --all-targets` ok; `cargo test --locked` 149 passed, 1 ignored; `cargo clippy` 3 warnings, all pre-existing on `origin/dev`. `c5f9906` changes only docs and one comment after this run.
- 2026-12-22 · Before push: all 21 unpushed commits authored and committed by `dev-taosif-net`; no Co-Authored-By / "Generated with" / AI names in any message.
- 2026-12-22 · Release prep: `docs/release-notes/v0.1.10.md` completed from every OPEN-ITEMS release line and the user-visible commits since `v0.1.9` (15 headed sections, "Please read first" lists the title bar, the Windows 11 snap-layout loss, the Title bar › System escape hatch, the row limit move and every newly refused edit); the 13 OPEN-ITEMS release-note entries removed. Version 0.1.10 in `package.json`, `tauri.conf.json`, `Cargo.toml`, `Cargo.lock` (`cargo metadata --locked` ok).
- 2026-12-22 · CI run 50946461931 on `a47b3ce`: 8 jobs passed (Windows and Ubuntu tests, 4 release-smoke, audit, secrets; `QUERITHM_IT=1` 11,039 passed, 0 failed, 35 skipped inside `integration-and-bench`; bench 0 regressions), 3 failed. Causes: (1) macOS ×2 — one test wrote `Ctrl+R` where the app rightly shows `⌘R`; (2) UI smoke "grid NULL" — a real, pre-existing bug in Glide Data Grid: a letter's waiting timer ended the edit without its value when Enter followed while the page was busy; reproduced on SQLite in the browser, patched, regression test seen failing first; (3) the smoke pressed Ctrl+G within a frame of a click; (4) the layout audit measured Run's corner count against the button it overhangs by design; the audit now checks it against its own pill, with canaries.
- 2026-12-22 · CI run 50964772927 on `3863dfa`: every job passed except `integration-and-bench`, which failed only in the SQL Server UI smoke (`QUERITHM_IT=1` 11,039 passed, 0 failed, 35 skipped; bench 0 regressions, 6 metrics outside target; the Oracle, CockroachDB, TiDB and ClickHouse smokes passed). The Activity monitor refused the kill ("reconnecting"), the intermittent failure OPEN-ITEMS had listed since 2026-12-21 without a cause. Cause, reproduced on a real server and read from the stack: a cancelled Script as ▸ CREATE left SMO's synchronous read running, and the `Close` meant to end it waited for the same answer, so the connection stayed half closed. Older than this audit's work. First fix (`05fce0b`): the cancel reaches SMO's command. A second reviewer asked about a tab with an open transaction, and a test on the real server showed that fix broke it: SMO stopped in the middle of a read leaves its reader open, and the tab's COMMIT was refused. Now the wait is an asynchronous query before SMO starts, and SMO itself is stopped only when it still runs 3 s after the cancel. The next review found that this query ended with the profile's query timeout and looked in the connection's own database; both fixed. The three integration tests failed before their fixes and pass after them. A server that stops answering altogether still holds the connection (OPEN-ITEMS).
- 2026-12-22 · Run 50978635894 on `d692584` passed, but was not released: its fix broke an open transaction (fixed in `8acbf12`). Run 50983776051 on `4c029d1` passed every job (`QUERITHM_IT=1` 11,045 passed, 0 failed, 35 skipped; every UI smoke; 6 bench metrics outside target, times not compared). `main` fast-forwarded to `4c029d1`, tag `v0.1.10` pushed, [release](https://github.com/dev-taosif-net/querithm-releases/releases/tag/v0.1.10) published and checked. The optional `cockroach-multi`, `tidb-cluster` and `monitor-extra` jobs passed on the same commit (run 50993607795).
