# Final resolution report: the four 2026-12-21 audits

Written 2026-12-22. Item by item history with evidence: [ExecutionStatus.md](ExecutionStatus.md). What is left open:
[OPEN-ITEMS.md](../OPEN-ITEMS.md).

## 1. Executive summary

The four reports in this folder held 25 items. 20 are done, 5 are not actionable (each with its reason below). The work is
on `dev`, passed CI on `4c029d1` and was published as v0.1.10 ([release](https://github.com/dev-taosif-net/querithm-releases/releases/tag/v0.1.10), 2026-12-22 07:18 UTC).

CI also uncovered two bugs that this work did not cause, both fixed here: a quickly typed grid value lost when Enter followed at
once, and a cancelled SQL Server table script that kept its connection.

## 2. Total findings

| Report | Items | Done | Not actionable |
|---|---|---|---|
| [grid-edit-null](2026-12-21-grid-edit-null.md) | 6 | 5 | 1 (NULL-5) |
| [export-selected-columns](2026-12-21-export-selected-columns.md) | 2 | 1 | 1 (EXP-2) |
| [result-set-chips-overflow](2026-12-21-result-set-chips-overflow.md) | 7 | 7 | 0 |
| [two-row-top-bar](2026-12-21-two-row-top-bar.md) | 10 | 7 | 3 (TB-D1, TB-D2, TB-D3) |
| **Total** | **25** | **20** | **5** |

## 3. Severity-wise summary

| Severity | Items | Result |
|---|---|---|
| High | NULL-1, CHIP-1, CHIP-4, TB-S0 | all done |
| Medium | NULL-2, NULL-4, CHIP-2, CHIP-3 | all done |
| Low | NULL-3, NULL-5, NULL-6, CHIP-6 | 3 done; NULL-5 stays as it is by the plan's own decision |
| Feature | EXP-1, TB-S1 … TB-S5 | all done |
| Test gap, docs, unrated | CHIP-5, CHIP-7, TB-S6 | all done |
| Pre-existing or deferred by the plan | EXP-2, TB-D1, TB-D2, TB-D3 | not actionable |

## 4. Resolution matrix

The full matrix, with files and evidence per item, is the tracker table in [ExecutionStatus.md](ExecutionStatus.md#tracker).

| Items | Commits |
|---|---|
| NULL-1, 2, 3, 4, 6 | `c1a40df` |
| EXP-1 | `a934beb` |
| CHIP-1 … CHIP-7 | `7591343` `b88967b` `74b33ff` `d56e1ec` |
| TB-S0 | `8b03d96` `3574de3` `69b118a` `7f903f9` |
| TB-S1 … TB-S3 | `4416b48` `f6750f8` `f436e84` `b030b25` |
| TB-S4 | `a9e62b4` |
| TB-S5, TB-S6 | `1c358ec` `a151e72` |
| Independent review fixes | `628e4f4` `d6b449c` `c5f9906` |
| Bugs found by CI | `b7e4876` (grid value), `05fce0b` and `8acbf12` (cancelled script) |

Not actionable:

- **NULL-5** (Ctrl+0 inside the open cell editor): the plan keeps it; typing NULL or Delete now does the same.
- **EXP-2** (export ignores sort and filter): the owner has not decided whether an export follows the view.
- **TB-D1, TB-D2** (status bar repeats the connection; tool tabs show the last query tab's): deferred by the plan until the owner decides.
- **TB-D3** (row heights at 150 % scale): needs a measurement on such a screen.

## 5. Root cause analysis

- **Wrong value saved for a typed NULL:** two ways into a cell (typing, paste) each decided on NULL by themselves. They now share one rule that knows the column's type.
- **Unreachable result sets:** the chips could not shrink, and what did not fit was cut off with no scroll and no list.
- **F5 on a comment ran it on the server:** the check for "nothing to run" looked at the text, not at the engine's tokens.
- **Typed grid value lost** (Glide Data Grid, patched): a timer that still waited for the last letter ended the edit without its value when Enter came first on a busy page.
- **Cancelled script kept its connection:** the library that writes SQL Server table scripts (SMO) reads synchronously and takes no cancel; `Close` waited for the same answer, so the connection stayed half closed and the Activity monitor refused every kill. The first fix cancelled SMO's command, which left SMO's reader open on a tab with an open transaction. The final one waits for the lock in an asynchronous query before SMO starts.

## 6. Architecture improvements

- The window has one place that decides who draws the title bar (`windowChrome()`), chosen by the shell at start and never switched while running (ARCHITECTURE §16).
- One set of chips serves Results, Messages and Plan, so the scroll, list and pinned error are fixed once.
- `src-tauri` gained only the window frame choice; no SQL, parser or driver code.

## 7. Performance

Measured, with no gain claimed. Details in the tracker log.

- Editor typing p95 5.8 ms (target 16 ms) with the two-row bar.
- Cold start, browser method: median 672 ms before, 654.5 ms after (10 alternating runs).
- Switching result sets: 45.1/41.2/51.1 ms before, 49.5/53.8/46.7 ms after (target 100 ms).
- CI bench on `4c029d1`: 6 metrics outside their target (#10.oracle, #43before5, #43tab, #43foreign, #3, #36frames; values in OPEN-ITEMS). It reports "0 regressions", but it compared no times, because no earlier run was made on the same processor. So **whether v0.1.10 is slower than v0.1.9 in CI is not known**.

## 8. Security

- Window permissions are pinned to exact lists by tests (capabilities and `WebviewBoundarySecurityTests`).
- The shell reads at most 17 bytes of the title bar setting's file.
- CI `audit` (cargo, NuGet, npm) and `secrets` jobs passed on `4c029d1`.
- Found on the release day: a critical advisory for Vite's development server (6.4.5). It needs a server open to the network; ours listens on 127.0.0.1 only, and Vite is not in the installers. The upgrade is in OPEN-ITEMS.
- Production write checks stay in the background service; the smoke covers one red review on a Prod profile.

## 9. Memory and resources

- A cancelled SQL Server table script gives its connection back, and a tab's open transaction survives the cancel.
- Idle memory of the two-row window could not be measured on Windows (OPEN-ITEMS). No memory gain is claimed.

## 10. Files modified

`git diff --stat 14514c3..4c029d1`: 143 files, +10,440 / −763.

## 11. Tests added

- NULL and export: cases for all nine engines, applied for real on SQLite and DuckDB, on servers in CI.
- Chips: 10 and 500 result sets, the pinned error for nine engines, four bench metrics.
- Top bar: comments-only F5 for nine engines, selection bar, title bar, window buttons, database tools per engine, Rust tests for the frame choice.
- Cancelled script: three integration tests on a real SQL Server behind a schema lock, three unit tests.
- UI smoke: steps for each feature, and three waits on the real event in place of a fixed time or a half drawn dialog.

## 12. Build and test results

On the final code (`4c029d1`):

| Suite | Where | Result |
|---|---|---|
| `dotnet test sidecar` | this computer | 10,155 passed, 0 failed, 700 skipped (most need a database server) |
| Cancelled script tests on SQL Server | this computer | 11 passed of 11 (with the unit and architecture tests) |
| `QUERITHM_IT=1 dotnet test sidecar` | CI | 11,045 passed, 0 failed, 35 skipped |
| `pnpm test`, `cargo check`, `cargo test` on Windows, Ubuntu, macOS ×2 | CI | passed |
| Release build and self-test on 4 platforms | CI | passed, ClickHouse, CockroachDB and TiDB included |
| UI smoke: SQL Server, PostgreSQL, MySQL, Oracle, CockroachDB, TiDB, ClickHouse, SQLite, DuckDB | CI | passed |

The whole UI smoke also passed on this computer, on the build just before the last small changes to the script fix. Vitest was
not run again here after `3863dfa`, because no file under `src/` changed; CI ran it. The optional cluster and
monitor jobs ran on the released commit as well (section 15).

## 13. Commit history

`14514c3..4c029d1`, 31 commits, all authored and committed by the owner's identity, with no AI attribution. No history was rewritten and nothing was force pushed.

## 14. Push verification

`origin/dev`, `origin/main` and the tag `v0.1.10` were on `4c029d1` when the release started. `main` moved from `be7eff2` by fast-forward.

The repository's rulesets lock every branch and tag to administrators. GitHub therefore records each push by the owner as
"bypass", these included, as it did for v0.1.8 and v0.1.9. No rule was changed.

## 15. CI results

| Run | Commit | Result |
|---|---|---|
| [50946461931](https://github.com/dev-taosif-net/querithm/actions/runs/50946461931) | `a47b3ce` | failed in 3 jobs; causes fixed |
| [50964772927](https://github.com/dev-taosif-net/querithm/actions/runs/50964772927) | `3863dfa` | failed in 1 job; cause fixed |
| [50978635894](https://github.com/dev-taosif-net/querithm/actions/runs/50978635894) | `d692584` | passed; not released, because a review found that its fix broke an open transaction |
| [50983776051](https://github.com/dev-taosif-net/querithm/actions/runs/50983776051) | `4c029d1` | **passed**, every job except the three optional ones, which were off |
| [50993607795](https://github.com/dev-taosif-net/querithm/actions/runs/50993607795) (extra jobs) | `4c029d1` | `cockroach-multi` 3 passed, `tidb-cluster` 4 passed, `monitor-extra` 4 passed and 1 skipped; the rest of this repeat run was still going when this was written |
| [50991362401](https://github.com/dev-taosif-net/querithm/actions/runs/50991362401) (release) | `v0.1.10` | **passed**: gate, 4 builds, sign, publish |

No test, check or gate was turned off or weakened to pass.

Checked on the published release: 18 files, the same set as v0.1.9; all 16 checksums in `SHA256SUMS.txt` match what GitHub
holds; `latest.json` offers 0.1.10 for Windows, Linux and both macOS types; the notes are those in
[v0.1.10.md](../release-notes/v0.1.10.md) and name all nine engines. The published installers were not installed by hand,
and the update from an installed 0.1.9 was not tried.

## 16. Resource cleanup

- Removed: the worktrees and merged branches `audit/results` and `audit/topbar`, and one diagnostic worktree.
- Stopped: the four database containers started for this work. The other project's container was left running.
- Left alone: the installed Querithm, every older worktree and branch, and build processes that this work did not start.
- Free memory: 8.6 GB when the work started, 6.3 GB at the end; the other programs on the computer changed in between, so this says little about the work.

## 17. Remaining risks

- The frameless window was checked by hand on Windows 11 only. macOS, Windows 10, Linux and 150 % scale were not. Title bar › System is the way back.
- The first run cut off by the row limit, with no database picked, that switches database itself: "Fetch all rows" may start in the wrong one.
- Speed against v0.1.9 was not compared on one computer (section 7).
- A SQL Server that stops answering altogether still holds the connection of a cancelled script.
- Some timing tests failed once under load on this machine and passed alone; each is listed in OPEN-ITEMS.

## 18. Final assessment

Every actionable item of the four audits is built, tested and released in v0.1.10, together with ClickHouse, CockroachDB and
TiDB. No blocker is open. The points in section 17 are the ones to watch, first of all the new window frame on macOS and
Windows 10, and the speed comparison with v0.1.9.
