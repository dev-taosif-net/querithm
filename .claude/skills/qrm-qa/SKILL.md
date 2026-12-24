---
name: qrm-qa
description: Full multi-agent QA of Querithm changes — devil's-advocate pass, auto-picked specialist QA agents (UI/UX always), missing tests written per engine, whole CLAUDE.md gate run, issues fixed, /review-fix, summary. Use when the user types /qrm-qa [scope]; with no scope it checks everything on dev since the last release tag.
argument-hint: "[scope: feature / files / 'staged' / blank = since last release]"
---

# /qrm-qa — test and harden what changed

Scope: **$ARGUMENTS**

Run every phase without asking between them. Ask only if a fix would change user-visible behaviour in a way the user
may not want, or break a CLAUDE.md rule.

## Phase 0 — Find the scope
- Blank scope: `git describe --tags --abbrev=0` → last tag; scope = `git diff <tag>...HEAD` plus uncommitted changes.
- `staged` / a path / a feature name: just that.
- List changed files grouped by layer (contract, sidecar, UI, Rust, scripts, docs) and which engines they touch.

## Phase 1 — Devil's advocate (first layer)
One `general-purpose` agent gets the changed-file list (not your opinion) and tries to break it: what a user could do to
hit a bug, which engine was forgotten, which failure path (connection drop, cancel never acked, sidecar restart, SSH loss,
malformed import, concurrent edit) has no test, where a prod guard sits only in the UI, where a hot path re-renders.

## Phase 2 — Pick QA agents
Choose from the Phase 1 report; **UI/UX QA is always on**. Pool:

| QA agent | Checks |
|---|---|
| **UI/UX** (always) | Every state (empty/loading/error/degraded), keyboard paths, focus, light + dark theme tokens, copy in plain English, layout at small window sizes; drives the app via `smoke-ui.mjs` or the `run` skill where possible |
| Per-engine coverage | Each active engine (SqlServer, Postgres, MySql, Oracle, Sqlite, DuckDb, ClickHouse, CockroachDb, TiDb, Cassandra) has a test for the new behaviour; degradation paths tested |
| Security (§13) | Input validation at RPC boundary, secrets, guards in sidecar, identifier quoting, Security suite |
| Concurrency / cancel | Tokens, unbounded waits, locks across driver calls, `CancelRecoveryTests` |
| Performance (§14) | Hot paths, bench need, unsupported "fast" claims |
| Failure recovery | Faulted fakes / killed connections for each new dependency |

Keep to 2–6 agents. Spawn them **in one message** so they run in parallel. Each returns findings as file:line, the
concrete failure scenario, severity, and the missing test (if any).

## Phase 3 — Verify and fix
- Check every finding yourself; drop ones that don't hold.
- Write the missing tests first (they should fail), then fix the code. Bug fixes always get a regression test.
- Pre-existing issues outside scope: report, don't fix.

## Phase 4 — Full gate
- `pnpm typecheck`, `pnpm test`.
- Docker fixture up? → `QUERITHM_IT=1 dotnet test sidecar`. Not up → say so.
- `node scripts/bench/smoke-ui.mjs out/` (build the web bundle first if needed).
- `pnpm bench` if a §14 path is in scope.
- Dependency changes → `cargo audit` (CI only if no local Rust) and `dotnet list sidecar package --vulnerable --include-transitive`, `pnpm audit --prod --audit-level high`.

## Phase 5 — /review-fix
Invoke the `review-fix` skill and follow it to the end.

## Phase 6 — Report
Write `docs/AuditReport/<yyyy-mm-dd>-qa-<slug>.md` (scope, agents used, findings fixed, findings open, suites run /
skipped and why) and give the user a short summary with the path. Do not commit unless asked.
