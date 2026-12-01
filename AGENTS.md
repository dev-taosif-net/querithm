# Querithm — Instructions for AI Coding Agents

All rules in [`CLAUDE.md`](CLAUDE.md) apply to every AI agent working in this repository, not only Claude. Read it first, then `docs/ARCHITECTURE.md` as it describes.

## Definition of Done — Self-Review Loop

A code change is not done until this loop has run:

1. **Scope:** review only what this task changed (`git diff HEAD` plus new untracked files). Earlier changes by the user are context, not targets.
2. **Review** the diff — with a fresh sub-agent or separate pass if your tool supports it — against:
   1. Bugs & logic errors: wrong logic, possible crashes (null/undefined, missing keys), missed edge cases.
   2. Performance: N+1 queries, needless loops, memory leaks, slow algorithms, re-renders on hot paths.
   3. Security: hardcoded secrets, SQL/command/prompt injection, missing input validation.
   4. Concurrency & async: races, wrong async/await, blocking I/O, missing cancellation, unbounded waits.
   5. Error handling: swallowed or silently ignored errors, missing user-facing failure messages.
   6. Regressions & breaking changes: existing callers, contracts, every active database engine.
3. **Fix** every confirmed issue in scope (bug fixes get a regression test). Report — don't fix — pre-existing issues outside the task.
4. **Test:** run the checks from CLAUDE.md §5. Never weaken a test to make it pass.
5. **Repeat** from step 2 while the previous round changed code; stop when a round finds nothing to fix, or after 3 rounds.
6. **Report:** rounds run, issues fixed, issues left open and why, tests run and their results.

Claude Code enforces this with the `review-gate` Stop hook in `.claude/settings.json` and the `/review-fix` skill in `.claude/skills/review-fix/`.
