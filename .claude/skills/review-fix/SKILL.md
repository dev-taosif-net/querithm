---
name: review-fix
description: Self-review loop before finishing any code change — review the current diff with a fresh subagent against the 6-point checklist (bugs, performance, security, concurrency, error handling, regressions), fix every confirmed in-scope issue, re-run tests, and repeat until a round finds nothing (max 3 rounds). Use at the end of every coding task, and whenever the review-gate Stop hook asks for it.
---

# Review → Fix loop

Goal: no task ends with a known, fixable issue in the code it changed.

## 1. Scope the diff
- `git status --short`, `git diff HEAD`, and untracked files (`git ls-files --others --exclude-standard`).
- Only code changed **in this task** is in scope. Changes the user made before the task are context, not targets.
- If nothing reviewable changed (pure docs/notes the user asked for), say so and stop.

## 2. Review with a fresh subagent
Spawn one `general-purpose` agent, and act on its report before you finish (if it runs in the background, ending your turn early lets the review-gate hook pass while the review is still pending — the round is not done until its findings are handled). Give it the list of changed files and the checklist below — **not** your own opinion of the code (a reviewer anchored on your view confirms it). Ask it to read the changed files plus their callers and return findings as: file:line, checklist category, the concrete failure scenario (inputs/state → wrong result), severity (`important` = bug this change adds or worsens, `pre_existing`, `nit`).

Checklist:
1. **Bugs & logic errors** — wrong logic, possible crash (null/undefined, missing key, out-of-range), missed edge cases (empty, huge, unicode, concurrent edit).
2. **Performance & bottlenecks** — N+1 queries, needless loops/allocations, memory leaks (retained closures, undisposed sessions/readers), slow algorithms, React re-renders on keystroke/scroll hot paths.
3. **Security** — hardcoded secrets/keys, SQL/command/prompt injection, missing input validation at the RPC boundary, secrets reaching store.db/logs, guards enforced only in the UI.
4. **Concurrency & async** — race conditions, wrong async/await (fire-and-forget, sync-over-async), blocking I/O, missing `CancellationToken`, unbounded waits, locks held across driver calls.
5. **Error handling & resilience** — swallowed exceptions, empty catches, failures with no user-facing message, half-written files, orphaned processes/connections.
6. **Code quality & breaking changes** — regressions in existing callers, contract/IPC changes, missing per-engine coverage (all active engines in CLAUDE.md §2), CLAUDE.md rule violations (regex over SQL, hand-edited `contract.ts`, unmeasured "fast" claims).

## 3. Verify, then fix
- Check each finding yourself against the code. Drop ones you can't reproduce in reasoning; don't fix false alarms.
- Fix every confirmed `important` finding. Fix `nit`s only if trivial and inside changed lines.
- `pre_existing` issues outside this task: **report, don't fix** (keeps the diff focused).
- Bug fixes get a regression test (CLAUDE.md §5).

## 4. Re-check
- Run the focused tests for the touched area, then the CLAUDE.md §5 gate that applies (`pnpm test`, etc.). Never weaken a test to make it pass.
- If this round changed code, go back to step 2 with a **new** subagent on the new diff. Stop when a round finds nothing to fix, or after 3 rounds.

## 5. Report
In the final reply: rounds run, issues found and fixed (one line each), issues left open and why (pre-existing, out of scope, round cap), which test suites ran and their results, and anything not checked.
Every issue left open and every check not run also gets an entry in `docs/OPEN-ITEMS.md` (CLAUDE.md §8) before you stop.
