---
name: qrm-stress
description: Heavy stress test of Querithm — §14 bench plus a long scripted real-user session (many tabs, huge results, floods, typing, concurrency, cancel) across engines, per-second memory/frame/DOM sampling, root-cause probes, then a postmortem report in docs/AuditReport/ in the shape Phase 5 sets out. Optional "fix" mode fixes the findings and appends an after-the-fixes section. Use when the user types /qrm-stress [focus] [fix].
argument-hint: "[focus area, e.g. 'grid' / 'mysql' / blank = everything] [fix]"
---

# /qrm-stress — break it under load, then write the postmortem

Arguments: **$ARGUMENTS**

- `fix` present → after the report, fix findings (Phase 6). Otherwise **measure and report only: change no production
  code**.
- Any other words = focus (an area, engine or workflow). Blank = the whole app.

Run every phase without asking between them. Ask only before starting Docker if it isn't running, or before stopping
anything you didn't start.

**Report shape:** Phase 5 lists the sections and table columns. The first report in that shape (2026-11-30, removed
once all its items were closed) is in git history: `git log --all -- docs/AuditReport/performance-stress-postmortem-2026-11-30.md`.
Also read the latest stress/audit reports in `docs/AuditReport/` and the open items in `docs/OPEN-ITEMS.md`, so earlier
findings are re-checked (still fixed? regressed?).

## Ground rules
- Numbers or it didn't happen (CLAUDE.md §4): every claim has a metric, a stage, and before/after where relevant.
- Measure on a quiet machine: `dotnet build-server shutdown` before timing; run nothing else heavy alongside. Note
  background load if you see it, and repeat a suspicious timing before calling it a regression.
- Never kill a `querithm-sidecar` without checking its parent (the owner's installed app may be running).
- Harness and probes go in the **session scratchpad** (not the repo) unless the user asks to keep them; if a reusable
  harness already exists under `scripts/bench/stress/`, use and extend it instead.
- Local Windows quirks (IPv4 hosts, ports 1530/1531 for UI, TEMP long path for file engines, port 14333 conflicts):
  follow the `windows-local-test-quirks` memory.

## Phase 0 — Setup and scope
1. Record: branch + commit, OS, CPU, RAM, what the tree contains (uncommitted changes?).
2. Docker fixture: check `docker ps`. If up, ensure engines are healthy
   (`docker compose -f scripts/bench/docker/compose.yml --profile oracle up -d --wait`, schema + test DB loaded). If
   Docker isn't running, ask once; without it, file engines (SQLite, DuckDB) and UI-only stages still run — say so.
3. Build: release sidecar (`node scripts/run.mjs build-sidecar --release`) and web UI (`vite build` with the right
   `VITE_BRIDGE_URL`), then dev bridge + headless Chrome, the same setup `smoke-ui.mjs` / `bench --ui` use.

## Phase 1 — Devil's advocate + stress plan
Spawn one `general-purpose` agent (give it the Phase 5 report shape, the §14 table and the focus, not your opinion). It returns
the load patterns most likely to hurt **now**: unbounded collections (messages, rows, history, DOM), caps that are
bypassed, per-tab state never released, hot-path re-renders, sidecar memory after heavy intelligence work, cancel under
load, engine-specific driver behaviour. Merge with the stage list below into one stage plan; add stages for the focus
area and for any feature added since the last stress report (`git log` since that report's commit).

## Phase 2 — Part A: §14 benchmark
`pnpm bench` (all engines + UI if the fixture is up; otherwise the parts that can run). Compare against the previous
`bench/results/` file: misses, and regressions > 20 %. Re-measure a miss once before reporting it.

## Phase 3 — Part B: stress session
A scripted user session in headless Chrome with **real keystrokes** (`Ctrl+N`, typing, `Ctrl+Enter`, `Ctrl+W`, scroll,
tab switch) — not internal hooks — on default settings unless a stage says otherwise. Baseline stages (extend per the
plan):

| Stage | Load |
|---|---|
| S0 / S1 | Cold idle; connect + metadata |
| A*.1 | 30 tabs × 3 runs of a wide (40-col) query at the default row cap |
| A*.2 | Switch through all tabs ×2 |
| A*.3 | 12k-line procedure: 150 keystrokes + 200 completions |
| A*.4 | 10 concurrent queries + long waits, typing during them; cancel some |
| A*.5 | Message/statistics flood (100k PRINTs / notices) |
| A*.6 | Close all tabs but one |
| A2–A5 | Repeat the A cycle (≥ 3, default 5) to separate leaks from one-off growth |
| B* | Row cap raised to 1M: 6 tabs × 1M × 40, scroll 300 frames, chart toggle, close, 60 s idle |
| C* | Same key stages on **each active engine** (SqlServer, Postgres, MySql/MariaDB, Oracle, Sqlite, DuckDb, ClickHouse, CockroachDb, TiDb, Cassandra) where the fixture allows |

Sample **once a second**: private bytes + working set of the sidecar and every Chrome process (renderer, GPU). Per
stage: JS heap, DOM nodes, listeners (natural and after a forced `gc()`), every animation-frame interval and long task,
run time key press → Run button back, page errors. Save the raw timeline as JSON in the scratchpad.

## Phase 4 — Part C: probes
For every anomaly (growth that doesn't return after gc, frame > 100 ms, run time far above the raw query, memory that
scales with tabs or cycles), write a small focused probe to find the root cause: DOM subtree sizes, heap snapshot
retainers, `dotnet-counters` / `dotnet-trace` for the sidecar, cap vs `TOP`/`LIMIT` timings. Read the code until you
can name the line. Parallel `general-purpose` agents may investigate independent anomalies; you verify their claims.

## Phase 5 — The report
Write `docs/AuditReport/performance-stress-postmortem-<yyyy-mm-dd>.md` (add `-<focus>` when focused), in this
structure:

1. Title, **Question asked**, **Short answer** (numbered top problems with the key numbers), **Scope** (commit, machine,
   builds, fixture).
2. **§1 How it was tested** — table of parts A/B/C: what ran, what was measured; settings used.
3. **§2 §14 benchmark** — pass count, highlight table (metric / result / target), not met, not measured.
4. **§3 Stress run** — the per-stage table (Wall, Renderer nat → gc, GPU, JS heap, DOM, Listeners, Sidecar, Frame p95,
   Worst frame, Frames > 100 ms), peaks per process, page errors, run-time table.
5. **§4 Findings** — `P1…Pn`, ranked Critical / High / Medium / Low. Each: evidence (measured), root cause (file:line),
   who hits it and how often, suggested fix, the test that should guard it.
6. **§5 What is fine** — paths that held up, with numbers.
7. **§6 Recommended order** of fixes.
8. **§7 Limits of this run** — headless Chrome vs WebView2, engines not covered, timing noise, where the harness lives.

Plain English, short sentences, numbers in tables. No "fast"/"optimized" without the number.

## Phase 6 — Only with `fix`
For each finding, in the recommended order: regression test first (it must fail), fix per CLAUDE.md (all engines,
cancel/failure paths, §16 entry for any deviation), then re-run the stress stages that showed it. Gate: `pnpm test`, IT
if the fixture is up, `smoke-ui.mjs`, `pnpm bench`. Run `/review-fix`. Append **§8 After the fixes (<date>)** to the
report: status per finding (before → after), what changed, review, benchmark, stress re-run table, tests and checks,
still open.

## Phase 7 — Summary to the user
Report path, top findings with their key numbers, what is fine, what was not covered and why, suites/benches run. In
`fix` mode also: fixed / still open. Do not commit unless asked. Stop any processes you started (bridge, preview,
Chrome); leave Docker as you found it.
