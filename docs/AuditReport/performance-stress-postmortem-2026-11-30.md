# Performance Stress Postmortem — 2026-11-30

**Question asked:** does Querithm use too much memory, feel laggy, or have other performance problems under heavy use?

**Short answer:** most day-to-day paths are smooth and within the §14 targets. Three problems make the app look memory-hungry or "stuck", and they all show up on ordinary SQL Server use with default settings:

1. **STATISTICS TIME flood (critical).** A script with a loop or cursor sends one statistics row per statement. Nothing caps them. 100k loop iterations: **300,004 table rows in the DOM, 591 MB JS heap, ~2 GB renderer memory, 6.4 s frozen UI.** STATISTICS TIME is **on by default**.
2. **Row cap drains the whole result (high).** A query that hits the 50,000-row cap keeps the tab busy while the driver reads and throws away every remaining row: **3.4–4.9 s instead of 0.45 s** for the same 50k rows on a 1M-row table (7–8×). The time grows with the table.
3. **The 512 MB result budget does not bound one big result per tab (high).** Each tab's latest run is exempt, so many tabs each holding one result are never released: **30 tabs at the default cap: 740–970 MB renderer; 6 tabs of 1M × 40: 2.25 GB (peak 2.7 GB).**

**Update 2026-12-01 — fixed and measured again (§8).** All three are fixed:
- **Freeze:** the flood stage's worst frame went from 6,446 ms to 50 ms.
- **Row limit:** a capped run on SQL Server or MySQL stops on the server; PostgreSQL still reads on, by the owner's decision.
- **Memory with six 1M-row tabs:** 2,253 MB → 553 MB.

Two leaks found by the second stress run are also fixed:
- a released result was still held by its grid;
- Monaco left an empty element behind on every tab switch.

**Scope:** `dev` at `3a9a126` (after the memory-audit fixes of `bd8c402`), Windows 11, Intel i5-1335U (10 cores / 12 threads), 23.6 GB RAM. Release sidecar, built web UI (`dist/`), dev bridge, headless Chrome, Docker fixture (SQL Server 2022, PostgreSQL 16/17, MySQL 8.4/9.7, MariaDB 11.8, Oracle Free, SSH).

---

## 1. How it was tested

| Part | What ran | Measured |
|---|---|---|
| **A. §14 benchmark** | `pnpm bench`, all engines + UI (results in `bench/results/2026-11-30-14-22-36-windows.json`) | 82 targets |
| **B. Stress run** | Scripted user session, 24 min: real keystrokes (`Ctrl+N`, editor text, `Ctrl+Enter`, `Ctrl+W`) against the SQL Server fixture | Once a second: private bytes and working set of the sidecar and every Chrome process (renderer, GPU). Per stage: JS heap, DOM nodes and listeners (natural and after `gc()`). Every animation-frame interval and long task. |
| **C. Probes** | Two short runs to find root causes: DOM breakdown after a message flood; capped query vs `TOP` vs `WHERE` | DOM subtree sizes; run time until the Run button comes back |

The stress run used the **default settings** (row cap 50,000; STATISTICS TIME on) except Phase B, which raised the cap to 1,000,000.

---

## 2. §14 benchmark (Part A)

**81 of 82 targets pass.** Highlights:

| Metric | Result | Target |
|---|---:|---:|
| Cold start to interactive editor (#1) | 739 ms | ≤ 1,500 |
| Typing in a 12k-line procedure, p95 (#3) | 3.8 ms | ≤ 16 |
| Tier-1 / tier-2 completion, p95 (#4 / #5) | 2.1 / 14.2 ms | ≤ 5 / ≤ 150 |
| Tab switch with 30 tabs open, p95 (#7b) | 24.8 ms | ≤ 50 |
| 1M-row result: first batch painted (#11) | 285.8 ms | ≤ 300 |
| 1M-row result: scroll frame p95 (#12) | 16.9 ms, 0 long frames | ≤ 16 at 60 Hz |
| 1M-row result: webview memory delta (#13) | 359.5 MB | ≤ 600 |
| Frames > 32 ms with 5 concurrent queries (#14) | 0 | 0 |
| Cancel latency (#15), every engine | 1.5–23.9 ms | ≤ 500 |
| Explorer, 20,000-table folder expand (#33expand) | 20.7 ms | ≤ 50 |

**Not met:**
- **#23.mysql**, MySQL import of 100k × 10 CSV: **3,679 ms** (target ≤ 2,000). This was already failing on Linux on 2026-10-31 (4,130 ms), so it is not new.
- **Regression #23.oracle**, Oracle import: **1,055 → 1,344 ms (+27 %)**. It is still within target. This machine's timings swing with background load, so re-measure before treating it as real.

**Not measured:** #2 (idle memory of the installed app) and #16 (orphaned sidecar after the app is killed). Both need `--app` with a built installer.

---

## 3. Stress run (Part B)

Renderer = Chrome renderer private bytes (the same Chromium engine as WebView2). "nat → gc" = before → after a forced garbage collection. Memory in MB.

| Stage | Wall | Renderer (nat → gc) | GPU | JS heap | DOM nodes | Listeners | Sidecar | Frame p95 | Worst frame | Frames > 100 ms |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| S0 cold idle | 8.0 s | 124 → 117 | 106 | 13.3 | 489 | 865 | 19.3 | 16.8 | 18 | 0 |
| S1 connect + metadata (1,157 objects) | 0.7 s | 120 → 119 | 106 | 15.1 | 592 | 887 | 39.3 | 16.8 | 17 | 0 |
| A1.1 30 tabs × 3 runs of a 40-col query (cap 50k) | 316 s | 754 → 738 | 140 | 35.7 | 7,056 | 10,290 | 55.4 | 16.8 | 67 | 0 |
| A1.2 switch through 30 tabs × 2 | 2.0 s | 780 → 753 | 263 | 35.9 | 7,115 | 10,289 | 55.4 | 16.8 | 17 | 0 |
| A1.3 12k-line proc: 150 keystrokes + 200 completions | 3.3 s | 845 → 843 | 197 | 54.8 | 7,995 | 10,578 | **217.5** | 16.8 | 233 | 1 |
| A1.4 10 concurrent queries + 5 × WAITFOR, typing 15 s | 40.9 s | 897 → 893 | 132 | 43.1 | 9,401 | 15,310 | 94.4 | 16.9 | 167 | 1 |
| **A1.5 100,000 PRINTs in one run** | 10.6 s | **2,007 → 1,984** | 124 | **591.2** | **2,709,848** | 15,757 | 115.7 | 16.8 | **6,446** | 2 |
| A1.6 close all tabs but one | 13.3 s | 256 → 253 | 172 | 29.0 | 2,160 | 1,067 | 172.5 | 49.8 | 1,599 | 2 |
| A2.1 cycle 2: 30 tabs × 3 runs | 344 s | 900 → 875 | 155 | 41.1 | 7,209 | 10,290 | 116.5 | 16.8 | 183 | 1 |
| A2.6 cycle 2: close | 5.2 s | 315 → 314 | 236 | 31.2 | 2,277 | 1,067 | 116.4 | 16.8 | 34 | 0 |
| A3.1 cycle 3: 30 tabs × 3 runs | 359 s | 907 → 885 | 156 | 42.6 | 7,326 | 10,290 | 105.6 | 16.8 | 67 | 0 |
| A3.6 cycle 3: close | 5.3 s | 339 → 339 | 244 | 32.7 | 2,394 | 1,067 | 105.3 | 16.9 | 18 | 0 |
| B0 row cap raised to 1,000,000, reload | 0.4 s | 366 → 194 | 249 | 22.7 | 1,104 | 887 | 110.0 | – | – | 0 |
| **B1 6 tabs × real 1M × 40 from SQL Server** | 57.6 s | **2,330 → 2,253** | 137 | 46.0 | 2,287 | 2,668 | 106.5 | 33.2 | 50 | 0 |
| B2 scroll the 1M grid, 300 frames | 5.0 s | 2,283 → 2,239 | 124 | 46.1 | 2,311 | 2,679 | 106.4 | 16.8 | 19 | 0 |
| B3 chart toggle on 1M rows | 8.8 s | 2,618 → 2,544 | 147 | 50.0 | 2,354 | 2,704 | 94.7 | 16.9 | 34 | 0 |
| B4 close all 1M tabs but one | 0.9 s | 2,572 → 861 | 148 | 33.6 | 2,268 | 1,687 | 94.8 | 16.8 | 17 | 0 |
| B5 idle 60 s | 60.0 s | 906 → 841 | 127 | 33.7 | 1,521 | 1,093 | 94.7 | 16.9 | 20 | 0 |

**Peaks over the whole run:**

| Process | Peak private |
|---|---:|
| Renderer | 2,697 MB |
| GPU | 353 MB |
| All Chrome processes | 2,934 MB |
| Sidecar | 217.6 MB |

There were 0 page errors.

**Run times through the UI** (key press → Run button back):

| Query | min | p50 | p95 | max |
|---|---:|---:|---:|---:|
| 40-col × 1M table with the 50k cap (270 runs) | 3.05 s | 3.4–3.7 s | 3.6–4.7 s | 7.6 s |
| 1M × 40 with the cap raised (6 runs) | 8.3 s | 9.2 s | – | 10.5 s |

---

## 4. Findings

### P1 — Critical: STATISTICS TIME rows are unbounded end to end

**Evidence (measured).**

Stress stage A1.5 (a `WHILE` loop of 100,000 PRINTs):

| Measure | Value |
|---|---:|
| DOM nodes | 2.71 M (CDP count, including detached) |
| JS heap | 591 MB |
| Renderer private | ~2.0 GB |
| Worst frame | **6,446 ms** |

The probe repeated the run and counted the DOM:

| Loop iterations | Statistics rows | Live elements |
|---:|---:|---:|
| 20,000 | 60,004 | 300,970 |
| 100,000 | 300,004 | 1,500,986 |

Almost all the elements sit in one `<tbody>`: the STATISTICS TIME table under the message log. The message log itself is windowed and capped at 20,001 messages, as designed.

**Root cause (read):**
1. [ExecutionService.cs:519](../../sidecar/Querithm.Core/Execution/ExecutionService.cs#L519): every server message that parses as a statistic is queued with no limit. [ExecutionService.cs:714-726](../../sidecar/Querithm.Core/Execution/ExecutionService.cs#L714-L726) then sends them all in **one** `query.done` notification. That is a multi-MB JSON string, which on the desktop goes through the Rust `app.emit` path (audit N-R1).
2. [actions.ts:984](../../src/app/actions.ts#L984) stores the whole array in the execution view.
3. [MessagesPanel.tsx:283-305](../../src/results/MessagesPanel.tsx#L283-L305) renders one `<tr>` per entry **inside a closed `<details>`**, so all 300k rows are built although the user sees only the one-line summary.

**Why it matters:** STATISTICS TIME defaults to **on** ([settings.ts:167](../../src/store/settings.ts#L167)). SQL Server sends a "parse and compile" and an "execution times" line per statement, so any cursor, `WHILE` loop or loop-heavy procedure triggers this. This alone explains a "Querithm froze and took 2 GB" report.

**Why the benchmark missed it:** #36frames stops counting frames at `query.done`. The freeze happens right after, when the panel renders the statistics.

**Fix:**
- In the sidecar, cap kept statistics the way `MessageBatcher.MaxMessages` caps messages (for example the first 1,000 rows). Keep exact CPU / elapsed **totals** over all of them, plus a "n more rows not shown" count.
- Render the table rows only while the `<details>` is open.
- Extend #36frames to measure 2 s past `query.done` with STATISTICS TIME on, and to assert a DOM-node ceiling.
- Engines affected: SQL Server only (the only engine with STATISTICS IO / TIME). STATISTICS IO has the same unbounded path (`io` rows) when turned on.

### P2 — High: hitting the row cap reads the rest of the result anyway

**Evidence (measured).** The same 50,000 rows of 40 columns, 4 runs each, through the UI:

| Query | Time per run |
|---|---|
| `SELECT … FROM dbo.Big` (1M rows) with the 50k cap | **4.9, 3.4, 3.5, 3.6 s** |
| `SELECT TOP 50000 …` | 0.47, 0.43, 0.46, 0.43 s |
| `… WHERE id <= 50000` | 0.52, 0.52, 0.46, 0.54 s |

That is 7–8× slower for the capped query. Every one of the stress run's 270 capped runs took ≥ 3 s.

**Root cause (read):**
- [ExecutionService.cs:967](../../sidecar/Querithm.Core/Execution/ExecutionService.cs#L967) stops reading at the cap.
- The batch loop then calls `reader.NextResultAsync()` ([ExecutionService.cs:828](../../sidecar/Querithm.Core/Execution/ExecutionService.cs#L828)). SqlClient moves to the next result by reading and discarding every remaining row of the current one over TDS.
- The grid shows the 50k rows quickly, but the tab stays **busy** (Run disabled, Cancel shown) until the drain ends.
- The drain time grows with what is left on the server: about 3 s for 950k rows here, and far longer on a 10M-row table.
- The message the user sees, "remaining rows were not fetched" ([ExecutionService.cs:988](../../sidecar/Querithm.Core/Execution/ExecutionService.cs#L988)), is not accurate: they are fetched and dropped.

**Fix options** (decide per engine; each needs a test):
- On truncation, cancel the command through the provider before moving on. This is what `query.cancel` already does, and it is fast (cancel latency 6 ms on SQL Server). The trade-off: later statements in the same batch would not run, so say so in the message. Or cancel only when the truncated result set is the batch's last statement, which the ScriptDom split already knows.
- Whatever is chosen, make the message say what really happened.

**Other engines (not measured here):** Npgsql and MySqlConnector also consume the rest of a result on `NextResult`, so PostgreSQL and MySQL/MariaDB likely behave the same. Oracle fetches lazily, and SQLite and DuckDB step row by row, so they likely do not. Measure each before changing it.

### P3 — High: the result budget cannot bound "one big result per tab"

**Evidence (measured):**
- **Default settings, 30 tabs × 3 runs, 50k cap:** renderer **738–885 MB after GC**, peak 971 MB. JS heap was only 36–43 MB, so the memory is Arrow buffers (outside the V8 heap) plus grid canvases.
- **6 tabs, one 1M × 40 result each:** **2,253 MB** after GC (peak 2,697 MB; all Chrome processes 2,934 MB). No "results were cleared" notice appeared; the only toasts were "Run finished".

**Root cause (read).** [actions.ts:676](../../src/app/actions.ts#L676) exempts every tab's latest run (`ids.at(-1)`). It also exempts the active tab and any visible tab. So the budget can only trim *older* runs. Once the latest runs alone are above 512 MB, nothing is releasable and memory keeps growing with the tab count:
- One 1M × 40 result ≈ 340 MB (renderer delta / 6).
- One 50k × 40 result ≈ 17 MB, so 30 latest runs ≈ 510 MB of exempt data.

**Fix.** Past the budget, let a **hidden** tab's latest run be released too, oldest first. Keep a text preview of the first rows and a "Result cleared to save memory — run again" note, the way notebook cells already do (`RESULT_RELEASED_NOTE`). Keep the exemption for the active and visible tabs, running, pinned and compared runs, and runs with unsaved grid edits. Add a #13b-style metric (15 tabs × 1 large result, total held ≤ budget + the visible results).

### P4 — Medium: sidecar memory after heavy editor work stays high

**Evidence (measured).** Sidecar private bytes:
- Cold idle: 19 MB.
- After connecting: 39 MB.
- While typing and completing in a 12k-line procedure: **217.6 MB**.
- After all those tabs were closed: 172 MB in cycle 1, then 105–117 MB in later cycles, and **94.7 MB** after 60 s idle at the end.

`ConserveMemory=7` is active (memory does come down), but the post-work floor is ≈ 2.4× the connected baseline.

**Next step:** a `dotnet-counters` / `GCMemoryInfo` capture across A1.3 → close → idle. This tells whether the 95 MB floor is live caches (T-SQL statement and parse caches) or a committed-but-free GC heap, before changing any cache budget.

### P5 — Medium: closing many tabs right after the flood stutters

Closing the 46 tabs in A1.6 (including the flood tab) produced a **1,599 ms** frame and frame p95 49.8 ms. In cycles 2 and 3, without a flood, the same close had a worst frame of 34 ms and 18 ms. So this is P1's 1.5M-element DOM being torn down, not a separate close-path problem. Fixing P1 fixes it.

### P6 — Low: residue grows slightly per cycle (watch, not yet a leak)

After each 30-tab cycle was closed down to one tab:

| Cycle | Renderer (MB) | JS heap (MB) | DOM nodes |
|---|---:|---:|---:|
| 1 | 253 | 29.0 | 2,160 |
| 2 | 314 | 31.2 | 2,277 |
| 3 | 339 | 32.7 | 2,394 |

Listeners returned to exactly 1,067 each time. The tab left open holds up to 3 runs (~50 MB), and Chromium does not return every freed page to the OS, so part of the renderer growth is expected. DOM nodes grow by +117 per cycle. Three cycles are too few to call this a leak. A 10-cycle soak would settle it.

### P7 — Low: single hitches

- A1.3: one 233 ms frame when the 12k-line tab opened (model creation and the first tokenization). Keystrokes after that: p95 17.2 ms to paint.
- A1.4: one 167 ms frame while 10 queries started. During the 15 s of typing under load: 892 frames, 8 over 32 ms, worst 33 ms.

---

## 5. What is fine

- **Typing and completion:** typing p95 3–4 ms of work per keystroke in a 12k-line file. Tier-1 completion p95 2 ms (stress) / 2.1 ms (bench).
- **Tab switching:** 30 tabs switch in 19–54 ms, no frame over 100 ms in any switch stage.
- **Big results:** 1M rows scroll at p95 16.8 ms with a worst frame of 19 ms. The chart toggle on 1M rows paints in 302–318 ms with no long frames.
- **Concurrency:** 10 heavy queries plus 5 long waits, with typing, produced 0 frames over 100 ms during the typing window.
- **Recovery on close:** closing the 1M tabs released 1.7 GB at once (2,572 → 861 MB, the rest held by the one tab left). Each 30-tab cycle returned to 253–339 MB. Listeners returned to the same count each time.
- **Message log:** the log itself is windowed and capped (20,001 kept of 100,000) as designed.
- **Every engine** in the bench: cancel 1.5–24 ms, cold first batch 1.5–95 ms, metadata snapshot 7–25 ms.

---

## 6. Recommended order

1. **P1:** cap statistics in the sidecar, render the table only when open, and extend #36frames. This is the cheapest fix and removes the worst symptom (2 GB and a 6 s freeze).
2. **P2:** stop draining at the row cap, with an accurate message. Measure PostgreSQL and MySQL first.
3. **P3:** let hidden tabs' latest runs fall under the budget, with a preview and a notice.
4. **P4:** profile the sidecar floor after editor work.
5. **P6:** a 10-cycle soak to confirm or rule out the drift.
6. **#23.mysql:** import is over target on both OSes; profile it.

---

## 7. Limits of this run

- **Headless Chrome, not WebView2.** The renderer uses the same Chromium engine, so renderer and JS numbers transfer, but the GPU process and browser-process overhead of WebView2 differ. The real app was not measured (no `--app` build). The idle-footprint figures of the 2026-11-29 memory audit (§8.1) are the reference for WebView2.
- **Stress phases ran on SQL Server only.** The other engines were covered by the §14 bench, not by the stress run. P2's behavior on PostgreSQL and MySQL is inferred from driver behavior, not measured.
- **Timing noise:** this laptop's timings swing with background load (see the bench note on #23.oracle). Memory and DOM counts are not timing-sensitive.
- **No production code was changed.** The harness and probes live outside the repository (`stress.mjs`, `probe-flood.mjs`, `probe-cap.mjs` in the session scratchpad). The raw per-second timeline is in `stress-results.json` there.

---

## 8. After the fixes (2026-12-01)

All changes are on `dev`, uncommitted, on top of `3a9a126`. The same machine and fixture were used. The same stress harness ran with 5 cycles instead of 3.

### 8.1 Status per finding

| Finding | Status | Before → after |
|---|---|---|
| **P1** statistics flood | Fixed | Flood stage: worst frame 6,446 → **50 ms**, JS heap 591 → **46 MB**, DOM 2.71 M → **8,986** nodes, renderer 1,984 → **749 MB** |
| **P2** row limit reads the rest | Fixed for SQL Server and MySQL / MariaDB; PostgreSQL by decision reads on | 90 capped runs, p50 3.36 → **0.69 s** (stage 316 → 80 s). Extra time over TOP / LIMIT: SQL Server +2.6 s → **+76 ms**, MySQL +0.65 s → **+188 ms** |
| **P3** budget cannot bound big results | Fixed (plus three holders of released results found by this re-run and #13budget) | Six 1M × 40 tabs: renderer 2,253 → **553 MB**. Peak, all Chrome processes: 2,934 → **1,419 MB** |
| **P4** engine memory after editor work | Fixed | Engine after closing the tabs 172.5 → **68.5 MB**, after 60 s idle 94.7 → **46.9 MB**. Probe: 173 → 26.5 MB 60 s after the same work |
| **P5** closing tabs after the flood | Fixed by P1 | Worst frame 1,599 → **83 ms** |
| **P6** residue per cycle | Explained; the DOM part fixed | DOM +18 elements per 10-tab cycle → **0**. Held result data stops at the tab's 3-run cap (23 → 40 → 57 → 57 MB) |
| **P7** single hitches | Not changed | Opening the 12k-line tab: one 233–483 ms frame (varies with load). Ten queries starting: one 167–217 ms frame |
| **#23.mysql** MySQL import | Fixed | 3,679 → **1,759 ms** (target 2,000) |

### 8.2 What changed

**P1 — statistics.**
- The engine keeps the first 1,000 STATISTICS IO / TIME rows of a run and exact totals over all of them, and says how many were not kept (contract 1.23.0).
- The Messages panel builds the statistics table only while its section is open.
- With 300,004 statistics rows from the server, the Messages view holds 478 elements (bench #36dom).
- From the run's start to 2 s after its end, no frame was over 100 ms (#36after; worst 17 ms).

**P2 — row limit.** At the limit, the engine cancels the statement on the server, but only when doing so cannot lose work:
- the run is one batch run once;
- the tab is known to hold no transaction and no pinned connection, and the script starts none;
- no actual plan was asked for;
- the engine's own parser proves the batch is one statement that only reads.
  - SQL Server: ScriptDom.
  - MySQL: tokens checked against a schema read from the server. Every relation must be a known plain table or a CTE. No view, function, foreign or external table, locking clause, `INTO` or `:=` is allowed.

Only the engine's own cancel error ends the run quietly; any other error still shows. The message now says what really happened: stopped, read and dropped, or not fetched.

PostgreSQL is not stopped. Four review rounds each found a read that runs writing code no query text shows (row-level security, inheritance and foreign partitions, domain checks, user aggregates and casts, temporary views). A stop would roll that code's writes back, so the owner chose safety over the 5.4 → 1.3 s gain (§16 of ARCHITECTURE.md).

**P3 — result budget.**
- Past the 512 MB budget, the latest run of a hidden tab can be released too. That happens only after older runs, only once the user has seen it, never while any result streams, only when it brings the total under the budget, and least recently used tab first.
- The tab keeps the run's messages and summary, and says its rows were cleared.

The second stress run showed that this freed nothing at first. The budget released five of six 1M-row results (five notices), yet the renderer stayed at 2.26 GB. A heap snapshot traced the cause:
- A hidden tab unmounts its grid but keeps its results panel.
- The grid wrote its handle (copy, select, reveal) into the panel's ref on every render and never cleared it.
- The handle's closures held the whole result set.

The grid now clears its handle on unmount, unless a grid shown in its place has already set its own. The new bench metric **#13budget** measures the memory still held, not the budget's own count: four tabs each show and then hide a 1M × 40 result. It read 308 MB with the fix and 1,233 MB without it (target ≤ 512 MB).

Its first run inside the full UI bench then found a second hole: 0 released, 1,233 MB held. The budget lets no shown run go while any result is still streaming. A run the app writes itself has no stream, so its data never ended, which kept "streaming" true for the rest of the session. Such runs are a refused statement or a lost in-memory database shown in Messages. Two changes close it:
- such runs now end their data at once;
- data that no run owns any more no longer counts.

A run whose final frames are still arriving after `query.done` still holds the budget until they are in, as before.

In the full UI bench, #13budget then still held 624 MB, two results. A heap snapshot showed the panel's chart spec setter, memoized in the render on (tab, set index). When a tab moved straight from one run to another with the same set index, the setter made during the first run lived on. With it lived that render's whole scope, because V8 keeps one per call, including the first run's rows. Such setters are now built outside the render, so their scope holds only the tab and the index. Two bench hooks also held results:
- a synthetic run that never ended;
- a dynamic import made from a scope holding 1M rows, kept alive by the load listener Vite's CSS preload never removes.

#13budget now reads **315 MB** in the full UI bench: the active tab's result only.

**P4 — engine memory.**
- An idle engine never collects, so the GC kept what the work had committed. The engine now runs one compacting collection after 10 s quiet, only when its heap grew by 32 MB or more since the last one, and never while a query runs.
- The T-SQL loose-parse trees (about 60 MB of folding trees) are released with their document.
- Bench #2b: −8.36 MB, 25 s after the editor work, against the settled engine before it (target ≤ 30 MB).

**P6 — residue.** A probe ran 10 tabs × one 50k-row run, then closed back to one tab, per cycle:
- **ArrayBuffers:** 23 → 40 → 57 → 57 MB. They stop at the open tab's three runs, so result data does not leak.
- **DOM:** 18 more elements every cycle. The cause is in Monaco 0.52.2: disposing a view (every `setModel`, so every tab switch) removes its overflowing content-widget node from the body-level host, but not its overflowing overlay-widget node. The app now prunes those empty nodes after each model change, and the DOM stays at 901 elements cycle after cycle.
- **What is left:** the JS heap grew 0.4 MB in the fourth cycle, and renderer private bytes rise about 25 MB per 30-tab cycle (276 → 377 MB over five cycles) while the held data does not. That fits Chromium keeping freed pages; a 10-cycle soak would settle it.

**#23.mysql — import.**
- One prepared multi-row INSERT is reused for every full batch.
- The rows per statement are sized to the column count, so a statement stays within MySQL's 65,535 placeholders.
- Statements are pipelined.

### 8.3 Review of the changes

The owner's six-point audit prompt ran over every uncommitted file in four rounds. The prompt covers bugs, performance, security, concurrency and async, error handling, and code quality. Each round used independent reviewers who proved their findings on the Docker fixture where they could. Every finding was fixed with a test.

- **Round 1 — 22 findings.** The row-limit safety check could be bypassed when the schema was not read yet, in an unknown transaction state, or through a view in another database. MySQL tables of 66+ columns failed the new import path. A real error during a stop could be swallowed.
- **Round 2.** A `timestamp with time zone`, `WITH ORDINALITY` or `WITH ROLLUP` slipped past the check: a writing function's 300,000 rows were rolled back to 0. MariaDB showed a red "interrupted" line after a stop. A "No limit" stream could clear background tabs one by one. A result could be cleared before it was seen.
- **Round 3 — one Medium, four Lows.** A foreign table counted as plain. Also: CTE scoping, domain casts, `VALUES` as an alias, `SEARCH` / `CYCLE`. One more bug was found along the way: MariaDB skipped the stop whenever a schema refresh ran.
- **Round 4 — three Mediums, PostgreSQL only.** Row-level security, inheritance and foreign partitions, more domain casts, temporary views. MySQL / MariaDB came back clean on about 36 common query shapes. The owner then decided PostgreSQL is not stopped.

### 8.4 Benchmark

Full `pnpm bench` (`bench/results/2026-12-01-04-22-59-windows.json`): **84 of 86** within target, 0 regressions against the previous run. The new metrics:

| Metric | Result | Target |
|---|---:|---:|
| #11cap | +188 ms | ≤ 500 ms |
| #2b | −8.36 MB | ≤ 30 MB |
| #36after | 0 frames | 0 |
| #36dom | 478 elements | ≤ 5,000 |
| #36frames | 0 frames | 0 |

The two misses are in paths the changes did not touch:
- #23, SQL Server import: 2,180 ms (1,661 ms on 2026-11-30).
- #14: one frame of 900 at 33.5 ms.

That day, untouched code read 1.5–2× slower than on 2026-11-30 (#7 tab switch 22.7 → 44.8 ms, #3 typing 3.8 → 6.7 ms). A clean build of `3a9a126` and the changed tree, run back to back on the SQLite metrics, read the same.

UI re-run after the P3 and P6 fixes: **#13budget 315 MB** (≤ 512), #36after 0 frames, #36dom 478 elements, #13 372 MB. The machine was busy again at the time: cold start read 3.3 s, against 0.8 s an hour earlier. So 13 timed UI metrics read over target, in code these changes do not touch. An earlier UI run that day on the same code, minus the last three budget fixes and on a quieter machine, passed every timed metric except one 33 ms frame in #14.

### 8.5 Stress run after the fixes

Renderer = Chrome renderer private bytes after a forced GC; memory in MB. The cycle 1 rows are used for timing, because the user's editor took about one CPU core during cycles 3–5. The runs and frames there were slowed: 90 runs took 106–189 s, against 80 s in cycles 1–2. Memory and DOM counts do not depend on load.

| Stage | Renderer | JS heap | DOM nodes | Engine | Worst frame (ms) |
|---|---:|---:|---:|---:|---:|
| A1.1 30 tabs × 3 runs (50k cap) | 738 → 746 | 35.7 → 35.0 | 7,056 → 6,911 | 55.4 → 60.1 | 67 → 83 |
| A1.3 12k-line proc typing + completion | 843 → 843 | 54.8 → 54.0 | 7,995 → 7,627 | 217.5 → 174.4 | 233 → 483 |
| A1.5 100,000 PRINTs, STATISTICS TIME on | **1,984 → 749** | **591 → 46** | **2,709,848 → 8,986** | 115.7 → 68.9 | **6,446 → 50** |
| A1.6 close all but one | 253 → 276 | 29.0 → 28.6 | 2,160 → 2,718 | **172.5 → 68.5** | **1,599 → 83** |
| B1 six tabs × 1M × 40 | **2,253 → 553** | 46.0 → 30.2 | 2,287 → 1,970 | 106.5 → 57.2 | 50 → 117 |
| B3 chart toggle on 1M rows | 2,544 → 899 | 50.0 → 34.1 | 2,354 → 2,037 | 94.7 → 46.9 | 34 → 50 |
| B5 idle 60 s | 841 → 831 | 33.7 → 33.9 | 1,521 → 1,660 | **94.7 → 46.9** | 20 → 23 |

Peaks over the run, before → after:

| Process | Before | After |
|---|---:|---:|
| Renderer | 2,697 MB | 1,007 MB |
| All Chrome processes | 2,934 MB | 1,419 MB |
| Engine | 218 MB | 189 MB |

There were 0 page errors. The capped query, run through the UI, takes p50 0.69–0.99 s instead of 3.4–3.7 s.

This run predates the P6 Monaco fix. That fix only removes empty elements; the probe in 8.2 measured it.

### 8.6 Tests and checks

Run on 2026-12-01 against the final tree.

| Check | Result |
|---|---|
| Vitest (`pnpm test`) | 7,399 passed, 15 failed in the full parallel run while the machine was busy: 8 timing limits in the completion and semantic-token perf tests, 6 tests over the 5 s timeout, and 1 follow-on in a file where two tests had timed out. The 7 files run on their own: **368 / 368 passed** |
| .NET (`dotnet test sidecar`), Security suite included | **5,915 passed, 0 failed**; the 415 skipped are the Docker integration tests |
| Integration (`QUERITHM_IT=1`, Docker fixture) | **6,456 passed, 1 failed**: Oracle TCPS through the SSH bastion, which fails the same way on the unchanged `3a9a126` |
| UI smoke (`smoke-ui.mjs`) | **Passed**: every step, no layout issues |
| Bench | Full run `2026-12-01-04-22-59`: 84 / 86 within target (8.4). UI run after the fixes: #13budget 315 MB (its file not kept: busy machine) |
| Dependencies | None added or changed, so `cargo audit` and the .NET vulnerable-package check did not apply |

New regression tests, each failing without its fix:
- the grid clears its handle on unmount;
- the chart spec setter does not keep an earlier run's rows (WeakRef and a forced collection);
- a run the webview wrote does not hold the budget;
- the Monaco overflow host is pruned.

Earlier rounds added tests for the row-limit stop (unit and integration on every engine), the statistics cap, the idle trim and the MySQL import.

### 8.7 Still open

- **PostgreSQL row limit.** A capped PostgreSQL query still reads the rest (1M rows: 5.4 s against 1.3 s by LIMIT). This is by decision; the reasons are in 8.2 and §16.
- **P7.** Single long frames when the 12k-line tab first opens and when ten queries start.
- **Renderer drift.** Renderer private bytes rise about 25 MB per 30-tab cycle while held data and the DOM do not. A 10-cycle soak would confirm that it levels off.
- **Two bench misses on this machine.** #23 (SQL Server import) and #14 (one 33.5 ms frame) are in unchanged paths. Re-measure on a quiet machine.
- **WebView2 not measured.** As before, these are headless Chrome numbers.
