---
name: qrm-feature
description: Build one Querithm feature end to end from a single request — devil's-advocate pass, auto-picked specialist planner agents, one merged best plan, then contract → sidecar → UI (UI/UX always included), per-engine tests, pnpm test, /review-fix, summary. Use when the user types /qrm-feature <what they want>.
argument-hint: <feature description>
---

# /qrm-feature — one request, whole vertical slice

Request: **$ARGUMENTS**

If the request is empty, ask for it in one line and stop. Otherwise run every phase below without asking the user
between phases. Stop to ask **only** when (a) the request has two readings that lead to different products, or (b) the
plan would break a CLAUDE.md rule (new network permission, secret outside the keyring, a new dependency with a risky
licence). Everything else: decide, note the decision, keep going.

Follow `CLAUDE.md` and read `docs/ARCHITECTURE.md` §2, §4, §5, §12, §13, §15, §16 before planning.

## Phase 0 — Devil's advocate (first layer)
Spawn one `general-purpose` agent whose only job is to attack the request before anyone plans. Give it the request and
tell it to read the relevant code. It returns:
- What the user most likely means, and the strongest other reading.
- Why this could be a bad idea or already exist (search the code for an existing feature, setting or half-built path).
- Edge cases and failure paths (connection drop, cancel, huge result, empty input, unicode, concurrent edit, prod guard).
- Which active engines (SqlServer, Postgres, MySql, Oracle, Sqlite, DuckDb, ClickHouse, CockroachDb, TiDb, Cassandra) behave differently, and which may need
  graceful degradation.
- Risks to §14 hot paths (keystroke, grid scroll, execute → first batch, startup).

If it shows the feature already exists, tell the user where and stop.

## Phase 1 — Decide which planners are needed
From the request and the Phase 0 report, pick the specialists yourself. **UI/UX is always on.** Typical pool:

| Planner | Pick when |
|---|---|
| **UI/UX** (always) | Every feature: screens, states (empty / loading / error / degraded), keyboard, accessibility, theme tokens (light + dark), wording in plain English |
| Contract / IPC | A new or changed RPC, DTO, or Arrow frame |
| Sidecar / Core | Sessions, providers, intelligence, store.db |
| Per-engine dialect | SQL text, quoting, metadata, or engine-specific behaviour |
| Security | User input reaching SQL/files, secrets, prod guards, new permissions |
| Performance | Anything on a §14 critical path |
| Failure recovery | Any outside dependency (DB, SSH, data plane, file) |
| Rust shell | Only when the feature truly needs window/menu/dialog/keyring work |

Keep to **2–6 planners** (UI/UX + the ones that matter). Say in one line which ones you picked and why.

## Phase 2 — Parallel plans from many angles
Spawn all chosen planners **in one message** (`Plan` agent type) so they run in parallel. Each gets: the request, the
Phase 0 report, its own angle, and the files it should read. Each returns a concrete plan from its angle: files to
touch, design, tests (per engine), risks, and what it would cut.

## Phase 3 — One best plan
Merge them yourself:
- Where planners disagree, pick the option that keeps `src-tauri` smaller, uses tokens/AST over regex, keeps hot paths
  render-free, and degrades visibly per engine. Write one line per decision.
- Write the final plan to `docs/plans/<yyyy-mm-dd>-<short-slug>.md`: goal, user-visible behaviour, UI/UX spec (layout,
  states, keyboard, copy), contract changes, sidecar changes, per-engine notes, failure paths, tests, §14 target if any,
  §16 deviation if any.
- Show the user a 5–10 line summary of the plan, then continue straight to Phase 4 (don't wait).

## Phase 4 — Build, in this order
1. **Contract:** C# DTOs in `sidecar/Querithm.Contract`, then `pnpm gen:contract` (never hand-edit `contract.ts`).
2. **Sidecar + xUnit:** implementation, validation at the RPC boundary, guards in the sidecar, `CancellationToken`
   everywhere, failure-path tests. A case for **each active engine** (file engines in `Querithm.Tests/FileEngines/`,
   server engines in `Integration/` behind `QUERITHM_IT=1`).
3. **UI + Vitest:** the UI/UX spec from the plan — every state designed, theme tokens only, no re-render on
   keystroke/scroll. `__tests__/*.test.ts` beside the code.
4. **E2E:** extend `scripts/bench/smoke-ui.mjs` if a critical workflow changed.
5. **Docs:** §14 row for a new perf-sensitive path; §16 entry for any deviation.

Large independent pieces (for example sidecar and UI after the contract is fixed) may be handed to parallel
`general-purpose` agents with a precise brief; you own integration and must read their diffs.

## Phase 5 — Gate
Run, and fix until green (never weaken a test):
- `pnpm typecheck` and `pnpm test`.
- `QUERITHM_IT=1 dotnet test sidecar` if providers/sessions changed and the Docker fixture is up (check first; if not up,
  say so).
- `node scripts/bench/smoke-ui.mjs out/` if a critical workflow changed.
- `pnpm bench` if a §14 path changed (> 20 % regression = fail).
- `cargo audit` / `dotnet list sidecar package --vulnerable --include-transitive` if dependencies changed.

## Phase 6 — /review-fix
Invoke the `review-fix` skill and follow it to the end (max 3 rounds).

## Phase 7 — Summary (to the user)
Short, plain words:
- What was built and how the user finds it in the app.
- Key decisions (one line each) and the plan file path.
- Engines covered, and any engine that degrades and why.
- Suites run with results; suites skipped and why.
- Review rounds and anything left open.
- Do **not** commit unless the user asks.
