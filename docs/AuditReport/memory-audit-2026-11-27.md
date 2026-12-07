# Memory Management Audit — 2026-11-27

**Scope:** All three processes of Querithm (`v0.1.7`, repo `dev` HEAD `17074b1`, live installed build `0.1.7` contract `1.21.0`, local Release build contract `1.22.0`) — React 19 WebView (`src/`), .NET 10 Sidecar (`sidecar/`), and Tauri v2 Rust shell (`src-tauri/`). Evaluated against `CLAUDE.md` and `docs/ARCHITECTURE.md` (§2, §4, §5, §12, §13, §14).

**Method:**
1. **Live runtime profiling (read-only)** of the active `/usr/bin/querithm` Linux desktop session across two timepoints (~25 min and ~52 min uptime) via `/proc/<pid>/smaps_rollup`, `/proc/<pid>/smaps`, `/proc/<pid>/status`, and `/proc/<pid>/task`.
2. **Controlled isolated Sidecar benchmarks (OS + Managed GC telemetry)** using `/usr/bin/querithm-sidecar` (compressed single-file Release), `sidecar/Querithm.Host/bin/Release/net10.0/querithm-sidecar` (uncompressed Release), `DOTNET_GCConserveMemory=9` A/B comparison, and a non-invasive `DOTNET_STARTUP_HOOKS` probe sampling `GC.GetGCMemoryInfo()` (`Gen0`, `Gen1`, `Gen2`, `LOH`, `POH`, `FragmentedBytes`, `TotalCommittedBytes`) alongside `/proc/<pid>/smaps_rollup` across S1–S4 (both natural GC and forced compacting GC).
3. **Controlled Headless Chrome + Release Sidecar WebView benchmarks** (`--enable-precise-memory-info --js-flags=--expose-gc` + CDP `HeapProfiler.collectGarbage` + `Performance.getMetrics`) against `dist/` + `scripts/dev-bridge.mjs` across S1–S5, **including post-close tab/result/chart recovery checks**.
4. **Full three-layer static & lifecycle source audit** covering `src/`, `sidecar/`, `src-tauri/`, and `scripts/`, with line-by-line verification of every citation and architecture-boundary check (`CLAUDE.md` §1–§4).

No production code was modified during this audit.

**Evidence labels used below:**
- **Measured** — directly observed in live `/proc` telemetry, Sidecar OS + `GCMemoryInfo` S1–S4 runs, single-file A/B test, or Headless Chrome S1–S5 + post-close recovery runs.
- **Read** — traced end to end in source code; defect follows directly from data structures, missing bounds, or missing disposal.

---

## 1. Executive Summary & Memory Budget Breakdown

Users observing **~700 MB total RAM** during moderate Querithm usage are seeing the combined effect of four compounding causes across all three processes — confirmed by live telemetry of an active Querithm desktop session (**643.4 MiB / 675 MB combined PSS** at 25 min, **639.7 MiB PSS / 915.5 MiB naive RSS** at 52 min):

1. **WebKitGTK Renderer (`WebKitWebProcess`) — 335.8 MiB PSS (52.2% of total PSS):**
   - Starts heavy from a **4.57 MiB eager startup JS payload** (`index-*.js` 2.30 MiB + `monaco-*.js` 2.27 MiB) plus WebKitGTK/JSC/Mesa libraries, then climbs rapidly under query/UI usage because:
     - There is **no global Arrow byte cap across tabs** (`KEEP_EXECUTIONS = 3` × N tabs, **H1**) or across notebook cells (up to 2,000 live `ExecutionData`s + unvirtualized grids/workers, **H2**).
     - **Every incoming Arrow IPC frame is `.slice()`-copied** due to a 3-byte unaligned envelope header (and a 4-byte dev-bridge prefix, **M1**), and `tableToIPC` buffers are `.slice()`-copied again on chart/export serialization (**M15**).
     - Mounted `<ChartView>`s keep dedicated Web Workers + duplicated column copies alive indefinitely even after streaming ends (**H6**).
     - Multiple stores and client caches (`useExplorer.details`, `useDiag.traces`/`debugs`, `useUsages.byTab`, `rowCounts`, `lexer.ts` 4-slot `TokenStream` cache, `providers.ts` `tier2Cache`, and duplicate full `sql` + raw XML/JSON `plans` in `useExecutions`, **H7**, **M4**, **M15**) retain multi-MB state after close or disconnect.
2. **.NET 10 Sidecar (`querithm-sidecar`) — 173.2–177.7 MiB PSS live (27% of total PSS); measured up to 1,184.7 MiB peak / 1,094.5 MiB retained after close under S3–S4 churn:**
   - **Idle/startup inflation (~60–90 MiB):** `<EnableCompressionInSingleFile>true</EnableCompressionInSingleFile>` forces CoreCLR to decompress assemblies into private anonymous `/dev/zero (deleted)` RAM (**+27.2 MiB cold idle, +34.1–35.2 MiB active**, proven via A/B test, **H3**); `RpcServer.cs:67-82` eagerly JIT-warms **all 6 engines** (including `ScriptDom`) on the very first connection regardless of engine used, driving **39.1 MiB** of W^X double-mapped JIT code (`/memfd:doublemapper`) and permanently caching `"__warmup"`.
   - **Managed GC vs Native breakdown (newly measured via `GCMemoryInfo`):** S3 completion/diagnostics churn allocates **276.8 MiB directly onto the LOH** + **64.6 MiB in Gen2** (`360.9 MiB` GC committed vs only `5.7 MiB` unmanaged `[anon]`). When tabs close, `lang.forget` removes dictionary entries without allocating, triggering **zero GCs** — leaving **305–361 MiB of dead LOH/Gen2 resident**! Worse, closing 29 tabs sequentially triggers `onDidChangeModel` → `scheduleDiagnostics` on each intermediate tab (**M15**), spiking Sidecar PSS from **290.2 → 442.1 MiB (+151.9 MiB)** during tab close. Starting S4 Arrow queries on top of uncollected S3 LOH causes Workstation GC (`ConserveMemory=0`) to expand committed segments to **1,094.5 MiB** and never decommit them (`DOTNET_GCConserveMemory=9` slashes that post-close footprint by **-877.8 MiB / -80%**, **C1**). Even after an explicit compacting Gen2+LOH GC post-`lang.forget`, **43.5 MiB (`34.2 MiB` LOH + `9.3 MiB` Gen2)** remains live due to static cache retention (`ChunkedDiagnostics.Cache` string keys, `TSqlParsing.ByHash` edit-orphans, `"__warmup"`, `SchemaCache._snapshots`, **C2**, **H9**).
   - **Provider & feature spikes:** `RefactorService` loads *all* database module definitions from SQLite onto the LOH at once before word-filtering (**M12**), SMO `ServerConnection` leaks event delegates onto pooled `SqlConnection`s and ODP.NET leaves `SelfTuning=true` (**M13**), `MonitorScheduler` leaks a timer CTS per tick while `TextStore._lastBySession` retains raw untruncated & unredacted SQL (**H10**), and DuckDB allows `TotalRAM / 4` *per instance* (**H12**).
3. **Tauri Rust + GTK UI Process (`querithm`) — 118.0 MiB PSS / 222.5 MiB RSS (18.3% of total PSS):**
   - While Rust stays thin in logic, **47 glibc 64 MiB per-thread arenas account for 37.44 MiB (87.6%) of its `[anon]` Private_Dirty** (plus 34.46 MiB in `[heap]` = **71.9 MiB** glibc allocator footprint, **H4**), driven by 38 threads (8 default Tokio workers + 3 sidecar + 12 Mesa/LLVM), cross-thread alloc/free of multi-MB Arrow/JSON-RPC buffers, and glibc's dynamic `M_MMAP_THRESHOLD`.
   - In Rust code: `sidecar.rs:Process::call` holds owned `msg: serde_json::Value` (including multi-MB SQL scripts) inside its suspended `Future` across `rx.await` for the entire RPC roundtrip (**M14**), `on_line` deep-clones `Value` subtrees (**H14**), `ipc.rs` lacks byte caps and an idle sweep timer (**H13**), `updater.rs` pins 50–150+ MiB installers in RAM (**H15**), and `shell_log.rs` clones/allocates per secret before truncating (**M10**).
4. **WebKitGTK Network Process (`WebKitNetworkProcess`) — 16.4–16.8 MiB PSS / 50.8–52.0 MiB RSS (2.5% of total PSS):** Mostly shared `libwebkit2gtk` + `libjavascriptcoregtk` text pages (only 1.85 MiB private anon/heap), running under default `WEBKIT_CACHE_MODEL_WEB_BROWSER` (**M11**).

### Reality Check on `docs/ARCHITECTURE.md` §14 Metric #2 (`≤ 180 MB` Idle RSS)

- **Why naive RSS double-counts on Linux (and in `scripts/bench/run.mjs:1592`):** `libLLVM.so.21.1` (43.4 MiB RSS), `libwebkit2gtk-4.1.so` (56.7 MiB RSS), `libjavascriptcoregtk-4.1.so` (23.1 MiB RSS), and `libgallium` (15.7 MiB RSS) are mapped simultaneously into `querithm`, `WebKitWebProcess`, and `WebKitNetworkProcess`. Summing `ps -o rss=` counts ~125+ MiB of shared clean library text 2–3 times (**897.7 MiB naive RSS vs 643.4 MiB true PSS**).
- **Achievable target after remediation:** WebKitGTK + Mesa/LLVM + .NET 10 cold idle carries an irreducible OS/runtime floor of **~135–165 MiB Combined PSS** (Tauri+GTK ~45–55 MiB PSS + `WebKitWebProcess` ~45–55 MiB PSS + `WebKitNetworkProcess` ~10–12 MiB PSS + uncompressed .NET sidecar ~35–45 MiB PSS). Meeting **≤ 180 MiB Combined Idle PSS** (and ≤ 220–260 MiB post-close steady-state PSS after heavy usage) is realistic once Phase 0–1 fixes land; §14 Metric #2 should gate on **Combined PSS** (Linux) / **Private Working Set** (Windows) alongside per-process RSS.

---

## 2. Phase 1: Measured Runtime Baselines & Process Breakdown

### 2.1 Live Desktop Session Breakdown (`/usr/bin/querithm` v0.1.7, Linux Wayland, WebKitGTK 4.1)

Measured read-only via `/proc/<pid>/smaps_rollup` and `/proc/<pid>/smaps` on an active user session at ~25 min uptime (and re-checked at ~52 min uptime: 639.7 MiB combined PSS, confirming steady-state retention):

| Process | PID | Threads | RSS (MiB) | **PSS (MiB)** | Private_Dirty (MiB) | Anon PSS (MiB) | Shmem PSS (MiB) | File PSS (MiB) | Top Contributors (PSS) |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---|
| `/usr/bin/querithm` (Rust + GTK UI) | 102953 | 38 | 222.5 | **118.0** | 87.1 | 86.9 | 0.3 | 30.9 | 37.4 MiB 47× glibc arenas, 34.5 MiB `[heap]`, 15.7 MiB WebKit/JSC, 9.3 MiB Mesa/LLVM, 8.9 MiB binary, 1.0 MiB stdout `BufReader` |
| `WebKitNetworkProcess` | 102970 | 10 | 50.8 | **16.4** | 7.7 | 7.7 | 0.0 | 8.7 | 8.3 MiB `libwebkit2gtk`, 1.9 MiB `libjavascriptcoregtk`, 1.85 MiB `[anon]`+`[heap]` |
| `WebKitWebProcess` (Renderer) | 103002 | 43 | 438.7 | **335.8** | 262.1 | 262.0 | 0.1 | 73.7 | **237.1 MiB `[anon]`** (2,834 VMAs: JSC heap, 9.5 MiB `rwxp` JIT, DOM, Arrow, canvases), 44.6 MiB `libwebkit2gtk`, 16.7 MiB JSC, 15.7 MiB `[heap]`, 9.1 MiB Mesa/LLVM |
| `/usr/bin/querithm-sidecar` (.NET 10) | 103003 | 14 | 185.7 | **173.2** | 158.0 | 83.8 | **74.3** | 15.1 | 78.3 MiB `[anon]` (GC heap + native), **39.1 MiB `/memfd:doublemapper` (JIT W^X)**, **35.2 MiB `/dev/zero (deleted)` (decompressed single-file IL)**, 9.4 MiB binary, 4.2 MiB `[heap]` |
| **Combined Total** | — | **105** | **897.7** | **643.4** (~675 MB) | **514.9** | **440.4** | **74.7** | **128.4** | **3.57× the §14 180 MB target (PSS); 4.99× (RSS)** |

### 2.2 Sidecar Single-File Compression A/B Test (Cold Idle, S1)

Fresh isolated launch (`system.ping` + 1.5 s settle, empty temp `QUERITHM_DATA_DIR`, no connections):

| Build Variant | RSS (MiB) | PSS (MiB) | **Private_Dirty (MiB)** | `/dev/zero` Single-File (MiB) | `/memfd:doublemapper` JIT (MiB) | `[anon]` (MiB) |
|---|---:|---:|---:|---:|---:|---:|
| Compressed Single-File (`/usr/bin/querithm-sidecar`) | 73.2 | 56.4 | **49.2** | **27.2** | 13.3 | 3.0 |
| Uncompressed Multi-File Release (`bin/Release/net10.0`) | 84.4 | 45.8 | **20.9** (**-57.5%**) | **0.0** | 10.8 | 2.9 |

**Conclusion (Measured):** `<EnableCompressionInSingleFile>true</EnableCompressionInSingleFile>` (`Querithm.Host.csproj:26`) converts **27.2 MiB at cold idle** (growing to **34.1–35.2 MiB** once drivers/ScriptDom load) of clean, OS-evictable file-backed pages into non-evictable, unshareable `Private_Dirty` `/dev/zero (deleted)` RAM on Linux/macOS.

### 2.3 Sidecar End-to-End Lifecycle (S1–S4, Unforced GC): Default GC vs `DOTNET_GCConserveMemory=9`

Fresh isolated `/usr/bin/querithm-sidecar` (compressed Release single-file, continuous S1→S4 without artificial `GC.Collect`):

| Scenario | Workload | Default RSS / PSS (MiB) | Default Anon (MiB) | `GCConserveMemory=9` RSS / PSS (MiB) | `GCConserveMemory=9` Anon (MiB) | Delta (RSS) |
|---|---|---:|---:|---:|---:|---:|
| **S1** | Cold idle (`system.ping` + 2 s) | 73.7 / 57.3 | 9.0 | 73.4 / 54.7 | 8.9 | -0.3 MiB |
| **S2a** | SQLite `:memory:` 600 tables DDL + `meta.refresh` + `meta.snapshot` (triggers 6-engine eager warm-up) | 124.3 / 107.2 | 43.7 | 121.4 / 102.0 | 40.5 | -2.9 MiB |
| **S2b** | + DuckDB `:memory:` 300 tables DDL + snapshot (+28 MiB `libduckdb.so`) | 165.6 / 148.5 | 55.6 | 167.9 / 148.4 | 57.6 | +2.3 MiB |
| **S3a** | + 20× 12k-line T-SQL (479 KB) `lang.diagnostics` + `lang.complete` | 294.1 / 277.0 | 178.8 | 285.5 / 266.0 | 170.0 | -8.6 MiB |
| **S3b** | + 10× 10k-line PL/pgSQL (647 KB) `lang.complete` | **570.1 / 553.0** | 454.1 | **542.7 / 523.2** | 426.4 | -27.4 MiB |
| **S3c** | After `lang.forget` on all 30 docs + 1.5 s idle | **561.5 / 544.3** | 444.9 | **540.7 / 521.2** | 423.9 | -20.8 MiB |
| **S4a** | + 5× `bench.synthetic(200k × 20)` before `query.close` | **1,071.3 / 1,054.0** | 952.7 | **329.4 / 309.7** | 210.5 | **-741.9 MiB (-69%)** |
| **S4b** | After `query.close` on all 5 synthetic runs | **1,071.3 / 1,052.5** | 952.7 | **329.4 / 309.7** | 210.5 | **-741.9 MiB** |
| **S4c** | + DuckDB 500k-row query before close | **1,184.7 / 1,165.9** | 1,064.9 | **306.6 / 286.9** | 186.4 | **-878.1 MiB (-74%)** |
| **S4d** | After `query.close` + `session.close` (all sessions) + 2 s idle | **1,094.5 / 1,074.9** | 973.9 | **216.7 / 197.0** | 95.7 | **-877.8 MiB (-80%)** |

### 2.3b Sidecar Managed `.NET GC Heap` vs `Native/Unmanaged` Breakdown (`GCMemoryInfo` + `/proc/<pid>/smaps_rollup`)

Measured on uncompressed Release `querithm-sidecar` via a read-only `DOTNET_STARTUP_HOOKS` socket probe (no source edits), distinguishing exact managed generations (`Gen0+1`, `Gen2`, `LOH`, `POH`, `Fragmented`, `GC Committed`) from `Unmanaged Anon` (`Pss_Anon - GC Committed`: SQLite, DuckDB C++ allocator, thread stacks, runtime native structures), `JIT Shmem` (`/memfd:doublemapper`), and `File PSS` (mapped DLLs / `libduckdb.so`):

| Stage | PSS (MiB) | **GC Committed** | **Heap Live** | Gen0+1 | **Gen2** | **LOH** | POH | Frag | **Unmanaged Anon** | JIT Shmem | File PSS | GC Counts (`0/1/2`) |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|
| **S1** Cold idle | 70.7 | **0.0** | 0.0 | 0.0 | 0.0 | **0.0** | 0.0 | 0.0 | **10.7** | 11.7 | 48.3 | `0/0/0` |
| **S2a** SQLite 400-table meta (+6-engine warmup) | 98.6 | **9.8** | 3.6 | 3.3 | 1.0 | **1.0** | 0.0 | 1.7 | **16.5** | 20.4 | 51.8 | `2/1/0` |
| **S2b** + DuckDB 200-table meta (`libduckdb.so`) | 140.3 | **10.8** | 4.6 | 6.3 | 1.0 | **1.3** | 0.0 | 4.0 | **27.0** | 21.9 | 80.6 | `3/1/0` |
| **S3a** + 16 edits on 1 doc + 15× 12k-line T-SQL | 380.4 | **268.4** | 211.7 | 5.7 | **64.6** | **182.2** | 0.0 | 40.9 | **5.0** | 26.4 | 80.7 | `459/182/44` |
| **S3b** + 10× 10k-line PG + 5× 10k-line Oracle | **473.8** | **360.9** | **325.0** | 9.0 | **64.6** | **276.8** | 0.0 | 25.4 | **5.7** | 26.5 | 80.7 | `462/183/44` |
| **S3c** After `lang.forget` all 31 docs (natural) | **474.5** | **360.9** | **325.0** | 9.0 | **64.6** | **276.8** | 0.0 | 25.4 | **5.8** | 27.1 | 80.7 | **`462/183/44` (0 GCs!)** |
| **S3d** Same, after forced compacting Gen2+LOH GC | **188.2** | **43.5** | **43.5** | 0.0 | **9.3** | **34.2** | 0.0 | 0.0 | 36.8 | 27.1 | 80.7 | `464/185/46` |
| **S4a** + 5× synthetic(200k×20) + DuckDB 500k rows | **287.7** | **86.9** | 62.4 | 1.1 | 9.6 | **58.7** | 0.1 | 7.0 | **89.0** | 29.7 | 82.1 | `609/212/62` |
| **S4b** After `query.close` + `session.close` (natural) | **225.6** | **86.9** | 62.4 | 1.1 | 9.6 | **58.7** | 0.1 | 7.0 | **26.5** (**-62.5**) | 30.1 | 82.2 | `609/212/62` |
| **S4c** Same, after forced compacting Gen2+LOH GC | **185.1** | **43.8** | **43.8** | 0.0 | **9.5** | **34.2** | 0.1 | 0.0 | **29.0** | 30.1 | 82.2 | `611/214/64` |

*(With `DOTNET_GCConserveMemory=9`, S3b/S3c still held **305.3 MiB GC Committed / 273.8 MiB LOH** because `lang.forget` triggered 0 GCs; S4b natural dropped to **203.2 MiB PSS / 66.9 MiB GC Committed**; S4c forced GC settled at **181.4 MiB PSS / 43.3 MiB GC Committed**.)*

**Four Proven Root-Cause Insights from §2.3 & §2.3b (Measured):**
1. **LOH dominates S3 intelligence memory (`276.8 MiB` LOH vs `64.6 MiB` Gen2):** Large SQL strings (> 85 KB UTF-16 from JSON-RPC deserialization and `ChunkedDiagnostics.Wrap`) and resized `List<PgToken>`/`List<OracleToken>` backing arrays land directly on the **LOH**.
2. **`lang.forget` triggers zero GCs:** Closing 31 tabs leaves **100% of the 305–361 MiB managed heap resident** (`gcCounts` `462/183/44` unchanged) until subsequent allocations trigger a Gen2/LOH collection — and if S4 Arrow LOH allocations start while 360+ MiB of dead S3 LOH is still uncollected, Workstation GC (`ConserveMemory=0`) expands its LOH segments past **1.09 GiB** instead of collecting!
3. **43.5 MiB (`34.2 MiB` LOH + `9.3 MiB` Gen2) is genuinely leaked past `lang.forget` + full LOH compaction (`S3d`):** Rooted in `ChunkedDiagnostics.Cache` (retaining full wrapped SQL chunk strings as keys), `TSqlParsing.ByHash` (retaining 15 orphaned historical edits of `"doc-edit-churn"`), `"__warmup"`, and `SchemaCache._snapshots`.
4. **DuckDB native memory (`89.0 MiB` in S4a) releases promptly on `session.close` (`→ 26.5 MiB`, `-62.5 MiB`):** Unmanaged memory is only unbounded *while multiple DuckDB instances stay open simultaneously* (`MemoryLimitBytes = TotalRAM / 4` per instance, **H12**).

### 2.4 WebView Lifecycle & Post-Close Recovery Benchmarks (Headless Chrome + `dist/` + Release Sidecar)

Measured with Chrome `--enable-precise-memory-info --js-flags=--expose-gc` + CDP `HeapProfiler.collectGarbage` + `Performance.getMetrics` across **both cumulative peak load (Run A)** and **post-close tab recovery (Runs B & C)**:

#### Run A — Cumulative Feature Peak (`S1 → S5d`)
| Scenario | Workload | Used JS Heap (MiB) | Total JS Heap (MiB) | DOM Nodes | JS Event Listeners | Chrome Renderer PSS / RSS (MiB) | Sidecar PSS / RSS (MiB) |
|---|---|---:|---:|---:|---:|---:|---:|
| **S1** | Cold idle (editor interactive, 0 connections) | **19.0** | 28.3 | 488 | 865 | 170.0 / 397.9 | 78.8 / 94.4 |
| **S3a** | 30 tabs open with 12k-line script (`tabSwitch30`) | **24.3** | 33.0 | 2,693 | **9,741** | 185.3 / 417.0 | 82.0 / 98.2 |
| **S4a** | + `bigResult(1_000_000, 40)` (1M × 40 Arrow decoded) | **338.9** (+314.6) | 354.8 | 3,447 | 10,066 | 516.5 / 749.3 | 113.0 / 152.9 |
| **S4b–c** | + 2× `bigResult(200_000, 20)` (+31.9 MiB each) | **402.7** (+63.8) | 420.1 | 3,443 | 10,066 | 583.2 / 815.3 | 112.5 / 129.1 |
| **S5a** | + `chartToggle(200_000, 1)` (Chart worker + uPlot) | **465.5** (+62.8) | 483.1 | 3,128 | 9,918 | 661.7 / 893.7 | 138.0 / 154.6 |
| **S5b–d** | + `resultLayouts(200)` + `monitorApply(500,60)` + `explorerTree` (25k objs) | **474.0** | 537.9 | 4,445 | 10,080 | **715.9 / 947.9** | 138.6 / 155.2 |

#### Run B & C — Post-Close Recovery Verification (S3 Editor/Completion Close & S4/S5 Result/Chart Close)
| Scenario | Action & Verification Target | Used JS Heap (MiB) | DOM Nodes | Event Listeners | Renderer PSS (MiB) | Sidecar PSS (MiB)* | Finding Confirmed |
|---|---|---:|---:|---:|---:|---:|---|
| **S1** | Cold idle baseline | **18.9** | 488 | 865 | 119.6 | 79.9 | Baseline |
| **S2** | After `explorerTree` (25k objs mounted, scrolled, then cleaned) | **25.5** (+6.6) | 488 | 865 | 130.9 | 82.0 | Tree virtualizes & unmounts cleanly |
| **S3a** | 30 tabs + `typing(40, 12k)` + `tier1(100, 12k)` | **59.2** (+33.7) | 3,967 | **9,741** | 195.8 | 290.2 | ~296 listeners/tab; Tier-1 lexer cache filled |
| **S3b** | **Close 29 tabs (`Ctrl+W` × 29) + 2× `gc()`** | **43.2** (**+24.3 vs S1!**) | **435** | **936** | 161.3 | **442.1 (+151.9!)** | DOM/listeners recover, **but** `lexer.ts` cache (~16 MiB) + `useClosedTabs` (≤8 MB) retain +24.3 MiB JS (**M4**), and `onDidChangeModel` triggers a `lang.diagnostics` storm while closing tabs (**M15**)! |
| **S4b** | 1 tab (`1M×40`) + 4 tabs (`200k×20` each = 32.5 MiB/tab) | **463.6** | 3,247 | 3,052 | 598.3 | 113.1 | Cross-tab retention has no byte cap (**H1**) |
| **S5a** | + Active `<ChartView>` worker on `200k×40` | **526.6** | 3,510 | 2,904 | **713.6** (+115.3) | 121.2 | Live `ChartWorker` + column copies (**H6**) |
| **S5c** | **Close 3× `200k×20` tabs + Chart tab + 2× `gc()`** | **431.5** (**-97.0**) | 1,092 | 1,350 | **560.6** (**-153.0**) | 127.0 | Each closed `200k×20` tab freed ~32.3 MiB (100% of its Arrow batches) and unmounted `ChartWorker` freed renderer PSS |

*\*Sidecar ran with `DOTNET_GCConserveMemory=9` in Runs B & C; notice S3b still jumped to **442.1 MiB PSS** because sequential tab close triggered intermediate `lang.diagnostics` parses and `lang.forget` runs zero GCs.*

---

## 3. Ranked Findings Table (All 3 Layers — 35 Verified Findings)

| ID | Sev | Layer | Location (`file:line`) | Root Cause | Status | Trigger & Measured / Est. Impact | Recommended Fix |
|---|---|---|---|---|---|---|---|
| **C1** | **Critical** | Sidecar | `sidecar/Querithm.Host/Querithm.Host.csproj:8-35`, `sidecar/Querithm.Core/Execution/ArrowEncoder.cs:176-185, 504, 543-554, 583-595`, `DataPlaneServer.cs:156` | GC Retention + LOH Thrashing | **Measured** | Default Workstation GC (`ConserveMemory=0`) + `MemoryStream` LOH doubling & `ms.ToArray()` copy in `ToIpc` + unconditional 128 KB (`char[65536]`) LOH buffer per `TextEncoder` column + `new byte[81920]` + `MemoryStream` per binary cell → **peaked 1,184.7 MiB, retained 1,094.5 MiB after close** (`-878 MiB` with `GCConserveMemory=9`). | Add `<RuntimeHostConfigurationOption Include="System.GC.ConserveMemory" Value="7" />` (benchmark 7 vs 9) in `Querithm.Host.csproj`; replace `ToIpc` `byte[]` with a zero-dependency pooled/`[ThreadStatic]` `MemoryStream` passing `TryGetBuffer` `ReadOnlyMemory<byte>` directly to `WriteFrameAsync`; rent `TextEncoder`/`BinaryEncoder` scratch buffers lazily from `ArrayPool`; check remaining `TruncatedCellStore` budget before buffering LOBs. |
| **C2** | **Critical** | Sidecar | `sidecar/Querithm.Intelligence.TSql/TSqlParsing.cs:28-39, 270-284, 322-328`, `ChunkedDiagnostics.cs:20, 36-52`, `Querithm.Intelligence.PgSql/Completion/PgDocument.cs:35-83` | Unbounded Byte Cache + Edit-Orphan Leak + Zero-GC on Forget | **Measured** | `TSqlParsing` caches 16 ASTs (~24 MiB/10k-line proc) with no byte cap, and editing 1 tab 16× fills all 16 `ByHash` slots (`Forget` only removes the latest 1!). `ChunkedDiagnostics.Cache` stores up to 512 **full wrapped SQL chunk strings** (48–131 KB each on LOH) as dictionary keys and is never cleared. `PgDocument.Cache` holds 64 docs with no byte cap (**276.8 MiB LOH measured**; **43.5 MiB still live after `Forget` all + forced GC**; **0 GCs triggered on `Forget`**). | Key `ChunkedDiagnostics.Cache` by a 128-bit content hash `(ulong H1, ulong H2, int Len)` instead of full chunk strings (~64 MiB LOH → 10 KB); evict replaced `ByDoc` entry from `ByHash` on edit; enforce a **shared 32–64 MiB character/byte budget** across `TSqlParsing`, `PgDocument`, and `DocModel`; schedule a debounced (e.g., 5 s quiet) `GC.Collect(2, Optimized)` after large `lang.forget` drops. |
| **H1** | **High** | WebView | `src/app/actions.ts:33, 638-649`, `src/results/model.ts:258-310, 604-657` | Unbounded Cache (Cross-Tab) | **Measured** | `KEEP_EXECUTIONS = 3` per tab with **no global Arrow byte cap or LRU eviction**. One `1M × 40` result = **+314.9 MiB JS heap**; 5 tabs in Run C held **463.6 MiB JS / 598.3 MiB PSS**; 10–30 tabs × 3 runs can hold multi-GB simultaneously. | Track `estimatedBytes` per `ExecutionData` (sum of unique Arrow buffer `byteLength`s); enforce a configurable global byte budget (e.g., 256–384 MiB) that LRU-evicts non-active, non-pinned older runs (calling `disposeExecution` → `query.close`), always sparing the active tab's latest run. |
| **H2** | **High** | WebView | `src/notebook/runtime.ts:92, 207-210, 254-262`, `src/notebook/NotebookTab.tsx:47-52`, `src/notebook/CellOutput.tsx:109-123`, `src/notebook/Cell.tsx:119-133, 237-251` | Unbounded Cache + Unvirtualized Mounts | **Read** | Notebooks have **no cross-cell execution cap** (up to 2,000 live `ExecutionData` + open sidecar handles), mount **all** cell Glide grids and `<ChartView>` workers simultaneously (no `MAX_MOUNTED = 8` window), and cache `SqlStatic` colorized HTML permanently (`useInView` is one-shot). **100s MB – multi-GB** in data-heavy notebooks. | Enrol notebook cell executions into the global Arrow byte LRU (evict off-screen cell outputs to a lightweight summary/saved preview); apply `StackedSets`-style `IntersectionObserver` mount window (`MAX_MOUNTED = 8`) to cell grids/charts; drop `SqlStatic` HTML when far off-screen. |
| **H3** | **High** | Sidecar | `sidecar/Querithm.Host/RpcServer.cs:67-82`, `Querithm.Host.csproj:11-12, 26` | Eager 6-Engine Warmup + Single-File Compression + JIT Bloat | **Measured** | `FirstSessionOpened` warms **all 6 engines** (forcing `ScriptDom` load + JIT even on SQLite/PG) and never calls `Forget("__warmup")` (**+50.6 MiB measured on first SQLite connect**). `EnableCompressionInSingleFile=true` adds **+27.2 MiB cold / +34.1–35.2 MiB active** in `/dev/zero (deleted)` Private_Dirty RAM. `TieredPGO` drives **39.1 MiB** `/memfd:doublemapper`. | Warm **only** the engine of the opened session (lazy once per engine) and call `provider.Language.Forget("__warmup")` in `finally`; disable `EnableCompressionInSingleFile` on Linux/macOS (`.deb`/`.rpm`/`.AppImage`/`.dmg` already compress, matching Windows); benchmark `TieredPGO=false` vs §14 #1/#5/#17. |
| **H4** | **High** | Rust | `src-tauri/Cargo.toml:24`, `src-tauri/src/main.rs:21-24`, `ipc.rs:333-346`, `sidecar.rs:584-635` | Native Allocator Fragmentation | **Measured** | **47 glibc 64 MiB arenas = 37.44 MiB (87.6% of `[anon]`)** + 34.46 MiB `[heap]` = **71.9 MiB** Private_Dirty in `/usr/bin/querithm`, driven by 38 threads (8 default Tokio workers + 3 sidecar + 12 Mesa/LLVM), cross-thread alloc/free of multi-MB IPC/Arrow buffers, and glibc's 32 MiB dynamic `M_MMAP_THRESHOLD`. | Zero-dependency fix (§2): before `tauri::Builder::default()` in `main.rs`, configure a 2-worker Tokio runtime via `tauri::async_runtime::set(...)` and on `#[cfg(all(target_os = "linux", target_env = "gnu"))]` call `libc`/`extern "C"` `mallopt(M_ARENA_MAX, 2)` + `mallopt(M_MMAP_THRESHOLD, 128 * 1024)`. |
| **H5** | **High** | WebView | `src/editor/monaco.ts:2-3`, `vite.config.ts:19`, `dist/index.html` | Eager Startup Payload | **Measured** | `edcore.main` lands in `index-*.js` (**2.30 MiB**) while `editor.api` lands in `monaco-*.js` (**2.27 MiB**) → **4.57 MiB JS + 168 KiB Arrow + 262 KiB CSS** parsed/compiled before first paint (~40–80 MiB WebKitGTK/JSC baseline). | Match `monaco-editor/esm/vs/` in `manualChunks`; replace the full `edcore.main` barrel with only the Monaco contributions Querithm uses; dynamically import `bench.ts` (`App.tsx:32`) and defer `apache-arrow` until first execution/import. |
| **H6** | **High** | WebView | `src/charts/chartFeed.ts:65-134`, `chartData.worker.ts:39-117`, `ChartView.tsx:49-94` | Worker & Dataset Retention | **Measured** | Every mounted `<ChartView>` keeps a live `ChartWorker` + full duplicated `Float64Array`/`string[]` copies of plotted columns indefinitely after `rs.complete === true` (**+62.8 MiB JS / +115.3 MiB renderer PSS** measured on 200k rows; N× in notebooks). | Once `rs.complete` and downsampled `ChartData` is delivered, terminate the worker (or post `{ type: "clear" }` to drop raw column arrays), re-feeding from `rs.batches` only if the user edits `ChartSpec`. |
| **H7** | **High** | WebView | `src/explorer/explorerState.ts:15-17`, `Explorer.tsx:726-746`, `src/store/diag.ts:26-88`, `src/app/actions.ts:259-260, 1226-1228` | Memory Leak (Unpruned Stores) | **Read** | `useExplorer.details` (retaining `SnapObject`s + `ObjectDetails`) & `folderFilters` have no cap and are **never cleared** on disconnect, profile delete, or refresh. `useDiag.traces` (up to 5,000 events each) & `debugs` have **no drop action**, retaining every trace/debug session + `orphans` Map keys forever (**10s–100s MB**). | Cap `useExplorer.details` (LRU 200) and purge on disconnect/delete/refresh; add `dropTrace`/`dropDebug` to `useDiag` (call on tab close, stop, and sidecar restart), and bound `orphans` Map size & TTL. |
| **H8** | **High** | Sidecar | `sidecar/Querithm.Core/Execution/ArrowEncoder.cs:189-215`, `ExecutionService.cs:12-90, 1147-1180, 1308-1309, 1331-1332` | Missing Global Cap + 12h Object Retention | **Read** | `TruncatedCellStore` caps 64 MB **per execution** with no global cap (10 tabs × 3 runs = up to **1.92 GB** for 10 min). After `IdleLimit`, `Execution` stays in `_executions` for **12 hours**, pinning full multi-MB `Sql` string, undisposed `CancellationTokenSource Cts`, and `Rechecks`. Session-less preview/compare executions bypass `CloseForSession`. | Enforce a global 128 MB LRU cap across `TruncatedCellStore`s; on `Finished = true`, release `Rechecks`, dispose `Cts`, and replace `Sql` with length/hash if not needed; shorten `ForgetLimit` for session-less runs (`StaticResultAsync`). |
| **H9** | **High** | Sidecar | `sidecar/Querithm.Core/Metadata/MetadataService.cs:18-19, 53, 89, 124-134`, `Store/LocalStore.cs:36, 47-54, 164-176` | Unbounded Snapshot Cache + Pooled SQLite Page Caches | **Read** | `SchemaCache._snapshots` is an **unbounded `ConcurrentDictionary`** (retaining every visited DB's snapshot + weak-table indexes forever — **10–50 MiB/large DB**); `Invalidate(p, db)` forgets to clear `_merged`. `LocalStore` uses `Pooling = true` + `Cache = Private` with default 2 MiB page cache per pooled connection (8–16 concurrent readers retain **16–32 MiB** unmanaged cache forever), never disposes `_keepAlive`, and `Ephemeral` lacks `auto_vacuum=FULL`. | Bound `_snapshots` with an LRU (e.g., 16 DBs, evict on disconnect); clear matching `_merged` entries in `Invalidate`; set `PRAGMA cache_size = -1024` (1 MiB) on `LocalStore` connections & `PRAGMA auto_vacuum = FULL` on `Ephemeral`; implement `IDisposable` on `LocalStore`. |
| **H10** | **High** | Sidecar | `sidecar/Querithm.Core/Monitoring/MonitorScheduler.cs:382, 388-394`, `TextStore.cs:37, 47, 90-97`, `ActivityMonitor.cs:199-206`, `MonitorService.cs:16, 83` | Timer Leak + Unredacted Raw SQL Retention + 8× Amplification | **Read** | `MonitorScheduler.Linked` registers `() => timeout.Dispose()` on `linked.Token`, which **never fires** when `cts.Dispose()` runs on normal ticks (leaking a timer-backed CTS every tick!). `TextStore._lastBySession` stores **raw untruncated AND unredacted `text`** per session (bypassing both the 4 KB cap and `TextStore.Redact`!). Self-stopped monitors retain 50 MB history in `_monitors`; 8 monitors = **~650 MB**. | Return a disposable `(linked, timeout)` wrapper in `MonitorScheduler`; store a 128-bit hash of the raw 4 KB preview `(ulong H1, ulong H2, string Id)` in `_lastBySession` (retains **zero** raw/unredacted SQL!); clear `_history`, remove from `_monitors`, and dispose `_stop` in `StopWithReasonAsync`; add a 128 MB global history cap across active monitors. |
| **H11** | **High** | Sidecar | `sidecar/Querithm.Core/Compare/SchemaCompareService.cs:21-22, 155-161`, `DataCompareService.cs:43, 55-64, 291-297`, `Import/ImportService.cs:24-26, 41-45, 69`, `Import/FileInspector.cs:91, 132` | Long-Lived Retention + CTS Leak + 2× XLSX Spike | **Read** | `SchemaCompare` (4 × 2 full models, **200–600 MiB**) and `DataCompare` (4 × 64 MB = **256 MiB**) stay in RAM permanently; `DataCompare.State.Cts` (linked to `exec.Cts`) is **never disposed**. `ImportService._inspections` (32 MiB/entry) only prunes inside `Get()`, never on `InspectAsync` or `RunAsync` completion; `FileInspector` opens & parses XLSX `sharedStrings.xml` **twice** (256 MB–1 GB spike). | Add close RPC / 15-min idle TTL + session-close eviction for compare & import states; dispose `DataCompare.State.Cts` in `RunAsync` `finally` and on eviction; prune `_inspections` on insert & import completion (cap at 4); reuse one `XlsxReader` in `FileInspector`. |
| **H12** | **High** | Sidecar | `sidecar/Querithm.Providers.DuckDb/DuckDbInstances.cs:27, 43, 139-146` | Unbounded Native Cap Across Tabs | **Measured** / **Read** | `MemoryLimitBytes = TotalRAM / 4` **per DuckDB instance** (4 GB each on 16 GB host; 8 GB on 32 GB) — 3–4 `:memory:` or distinct file DuckDB tabs allow **75–100% of host RAM** in unmanaged C++ memory (89 MiB measured on a single 500k-row query). `ByIdentity` only prunes on next `OpenAsync`. | Cap per-instance `memory_limit` conservatively (e.g., `Math.Clamp(TotalRAM / 8, 256 MiB, 1.5 GiB)`) divided across active DuckDB instances; prune `ByIdentity` on connection close/dispose. |
| **H13** | **High** | Rust | `src-tauri/src/ipc.rs:17, 34, 139-154, 186, 198-207, 333-338` | Missing Byte Cap + Demand-Only Sweep | **Read** | `MAX_BUFFERED_BATCHES = 8` caps batch count only (no per-exec or global byte cap; schema/end frames bypass cap); `sweep()` runs only inside `try_push`/`try_next` (abandoned 32 MiB queues sit indefinitely when idle); `read_frames` allocates & zero-fills full payload (up to 256 MiB) before checking `discarded`/`ended`/`generation`. | Add per-exec (32 MiB) & global (96 MiB) byte caps (preserving `STALE_CONSUMER = 30s` for `DataPlaneTimingTests`); check `discarded`/`ended`/`generation` *before* allocating payload (drain discarded payloads via an 8 KiB stack buffer); run a 10 s sweep timer while `by_id` is non-empty. |
| **H14** | **High** | Rust | `src-tauri/src/sidecar.rs:34, 87-96, 178-193, 587` | Missing Byte Cap + 3× DOM Amplification | **Read** | `WRITE_QUEUE = 1024` has no byte cap (pre-`arm()` startup accepts 1,024 multi-MB restored-tab `lang.*` calls = multi-GiB). `on_line()` parses `Value` and **deep-clones** `result`/`error`/`params` despite owning `msg` (**~3× transient RAM**, bloating `sidecar-stdout` glibc arena). `BufReader` permanently holds 1 MiB. | Add a 32–64 MiB byte cap to `Writer`; destructure owned `Value::Object(mut map)` via `map.remove("result")` / `map.remove("params")` with zero `.clone()`; reduce `BufReader::with_capacity` from 1 MiB to 64 KiB. |
| **H15** | **High** | Rust | `src-tauri/src/updater.rs:22, 43-54, 108, 119-134` | Retained Large Buffer | **Read** | `Updates::downloaded` pins the entire **50–150+ MiB** release installer `Vec<u8>` in Rust heap indefinitely if the user defers install, and `update_check` does not clear stale `downloaded` bytes. | Spill verified update bytes to a `0600` temp file in `<appLocalDataDir>/updates` (re-verifying SHA-256 before install), or clear `downloaded` on deferral / new `update_check`. |
| **M1** | **Medium** | WebView + Rust | `src/ipc/frames.ts:30, 75`, `src/ipc/transport.ts:48-49`, `src-tauri/src/ipc.rs:333-336`, `scripts/dev-bridge.mjs:130, 335-338` | Unaligned Copy (2× Frame Peak) | **Read** | 3-byte envelope (`[kind][resultIndex u16]`) makes `payload.byteOffset === 3` in Tauri (`4 + 3 = 7` in `BridgeTransport` due to its 4-byte `[u32 id]` prefix!), forcing `payload.slice()` copy on **100% of Arrow IPC frames**. *(Note: padding only the envelope to 8 bytes would leave `BridgeTransport` at `4 + 8 = 12`, still unaligned!)* | Pad **both** the frame envelope header to **8 bytes** (`[kind, ri_lo, ri_hi, 0, 0, 0, 0, 0]`) in `ipc.rs`, `dev-bridge-relay.mjs`, and `frames.ts` **and** `dev-bridge.mjs` / `BridgeTransport` binary reply prefix from 4 bytes to **8 bytes** (`[u32 id, u32 0]`), achieving `byteOffset % 8 === 0` zero-copy in both Tauri and dev bridge. |
| **M2** | **Medium** | WebView | `src/results/useExecutionStream.ts:9-11`, `DataCompareTab.tsx:94`, `ImportWizardDialog.tsx:107` | Stale React State Retention | **Read** | When `executionId` transitions to `undefined`, `useExecutionStream` returns early without `setData(undefined)`, pinning the previous `ExecutionData` (10s–100s MB) in React state. | Call `setData(undefined)` before returning when `!executionId`. |
| **M3** | **Medium** | WebView | `src/results/export.ts:16-23`, `export.worker.ts:104-147`, `xlsx.ts:86, 146, 280-324` | Over-allocation (4–5× Peak) | **Read** | Main thread serializes all batches upfront via `tableToIPC`; worker holds all input buffers + all output UTF-8/XML chunks + final `concat()` contiguous `Uint8Array` (**4–5× dataset peak**). | Stream batches incrementally into `ExportWorker` (releasing each input buffer immediately after formatting) and write output chunks incrementally. |
| **M4** | **Medium** | WebView | `src/editor/completion/lexer.ts:489-490, 650-651`, `src/editor/rowCounts.ts:17-43`, `src/store/usages.ts:15, 25-30`, `src/store/snapshots.ts:286, 363` | Unpruned Caches / Dead Cleanup | **Measured** / **Read** | `lexer.ts` 4-slot `TokenStream` cache pins closed multi-MB SQL + `Token[]` (**+16 MiB measured in S3b** after closing all 29 tabs!); `rowCounts.entries` (5,000 tables/entry) is never pruned; `useUsages.clear(tabId)` is **dead code** (never called by `removeTab`); `useSnapshots.entries` has no LRU cap across connected DBs. | Evict closed tab text from `lexer.ts` (or cap cached stream chars to ≤ 1 MB total); wire `rowCounts` cleanup on disconnect/delete; call `useUsages.getState().clear(id)` in `removeTab`; add an LRU cap (e.g., 12 inactive DBs) to `useSnapshots.entries`. |
| **M5** | **Medium** | WebView | `src/app/App.tsx:32, 135-136`, `src/monitor/SidePanel.tsx:6` | Eager Bundle Loading | **Measured** | `src/app/bench.ts` (891 lines) is statically imported into production `index-*.js`; `ActivityTab` → `SidePanel` statically pulls `PlanView` (`@xyflow/react` 176 KiB + `dagre` 47 KiB). | Dynamic `import("./bench")` only when `info?.bench` or `?bench`; `React.lazy(() => import("../plans/PlanView"))` in `SidePanel.tsx`. |
| **M6** | **Medium** | Sidecar | `sidecar/Querithm.Intelligence.TSql/Completion/DocModel.cs:63-80`, `Querithm.Intelligence.Oracle/OracleCompletion.cs:48-85` | Unbounded Byte Budget + Open-Tab Duplicate | **Read** | `DocModel.ByDoc` caps count at 256 docs with no byte cap. While `OracleLanguageService.Forget` does call `ClearShared()`, **while a ≥ 2M-char Oracle tab remains open**, `OracleCompletion._shared` retains a full duplicate of `Text`, `List<OracleToken>`, and `List<OracleStatement>` (**50–250 MiB**) alongside `PgDocument.Cache`. | Enforce a shared character/byte budget on `DocModel.ByDoc`; clear `OracleCompletion._shared = null` immediately once `PgDocument` finishes building the document. |
| **M7** | **Medium** | Sidecar | `sidecar/Querithm.Providers.Sqlite/SqliteHardening.cs:48`, `Querithm.Providers.Oracle/OracleProvider.cs:186-204, 400-402`, `Querithm.Providers.MySql/MySqlProvider.cs:122-157` | Native Unbounded Temp/LONG + Undisposed Certs | **Read** | SQLite locks `PRAGMA temp_store = MEMORY` with **no `cache_size` cap** (unbounded native temp B-trees on large sorts/CTEs). Oracle sets `InitialLONGFetchSize = -1` (inline fetch up to 2 GB `LONG`/`LONG RAW`!). Oracle (`TrustWallet`) & MySQL fail to `Dispose()` temporary `X509Certificate2` OpenSSL handles. | Bound SQLite connection `PRAGMA cache_size = -16384` (16 MiB) and global `sqlite3_soft_heap_limit64(256 MiB)`; cap Oracle `InitialLONGFetchSize` (e.g., 64 KB or chunked with `ROWID` fallback); dispose `X509Certificate2` instances in `finally`. |
| **M8** | **Medium** | Sidecar | `sidecar/Querithm.Core/Ssh/SshTunnelManager.cs:141-165, 171-175, 225`, `Querithm.Providers.Postgres/PlDebugger.cs:33-35`, `Core/Diagnostics/DebugService.cs:12, 42`, `Core/Diagnostics/TraceService.cs:49-56`, `Core/Logging/LogScrubber.cs:14-15` | Connection / Tunnel / Scrubber Leaks | **Read** | `SshTunnelManager.OpenAsync` leaks `SshClient` on `OperationCanceledException`, never disposes `PrivateKeyFile`, and retains dead tunnels; `PlDebugger.AttachAsync` leaks dedicated `target` `NpgsqlConnection` if `control` open throws; `SessionClose` doesn't detach `DebugService` sessions; `TraceService.StartAsync` leaks borrowed `control` + leaves `s.TracePinned` if `CheckAsync` throws; `LogScrubber.KnownSecrets`/`KnownPaths` grow without bound. | Wrap `SshClient`, `target`, and `control` in `try/catch { dispose/return; throw; }`; dispose `PrivateKeyFile` on tunnel dispose; detach debug sessions on `SessionClose`; cap `LogScrubber` sets with an LRU (matching Rust's 256 cap). |
| **M9** | **Medium** | Rust | `src-tauri/src/sidecar.rs:21, 137-138, 171-175, 206-211, 248, 475-492, 750, 801` | Map Leak + Zombie + Handle Leak | **Read** | `Process::call` has no `Drop` guard to remove cancelled/timed-out `id`s from `pending` (e.g., 3 s `probe()` timeout); `Process::kill()` omits `c.wait()` (leaving Unix `<defunct>` zombies on restart); Windows `Process::_job` lacks `Drop` (`CloseHandle`). | Add a `PendingGuard` `Drop` struct in `Process::call`; reap killed child via `wait()`; wrap Windows job handle in a `Drop` newtype calling `CloseHandle`. |
| **M10** | **Medium** | Rust | `src-tauri/src/shell_log.rs:52-54, 143, 180-245`, `sidecar.rs:601` | Pre-Truncation Allocation Churn | **Read** | `write()` clones all ≤260 secrets per line; `scrub()` runs `to_ascii_lowercase()` + `mask()` (allocating full `String::with_capacity(text.len())` per secret even with 0 matches) **before** truncating to `MAX_LINE = 4000` (1 MiB stderr line → **~262 MiB** churn). | Pre-bound input slice to `MAX_LINE * 6` (accounting for `%XX`/`\uXXXX` escapes around the 4,000-char cut) *before* scrubbing; share secrets via `Arc<[String]>`; return `Cow::Borrowed` in `mask()` when no match occurs. |
| **M11** | **Medium** | Rust | `src-tauri/src/main.rs:24-79`, `src-tauri/Cargo.toml:14` | Unconfigured WebKitGTK Cache Model | **Measured** | WebKitGTK (`webkit2gtk 2.0.2`) runs with default `WEBKIT_CACHE_MODEL_WEB_BROWSER` (retaining decoded resources/page caches for multi-tab browsing) and loads GStreamer/audio libraries. | Enable `tauri` `unstable` feature (`§16` note) or GTK hook on Linux to set `WebContext::set_cache_model(CacheModel::DocumentViewer)` and disable unused media/WebGL settings; verify §14 #3/#12 WebKitGTK gate. |
| **M12** | **Medium** | Sidecar | `sidecar/Querithm.Core/Refactor/RefactorService.cs:29, 195, 223-224`, `Store/MetadataStore.cs` | Bulk LOH Materialization + Unpruned `_scans` | **Read** | *(New)* `RefactorService.ScanAsync` loads **every** view/proc/func/trigger/package definition string in the database from SQLite into RAM (`defs` + `r.Definitions`) *before* `RefText.ContainsWord` filters out 99% of modules (**100–300 MiB LOH spike** on enterprise schemas with thousands of routines). `_scans` (up to 20,000 entries) is never pruned on profile delete/disconnect. | Pre-filter candidate `object_id`s in SQLite (`instr(lower(definition), lower(@needle)) > 0`) so only matching definitions materialize on the heap; populate `r.Definitions` only for hit modules; purge `_scans` by `profileId|` prefix on `ForgetProfile`. |
| **M13** | **Medium** | Sidecar | `sidecar/Querithm.Providers.SqlServer/SqlServerScripter.cs:192-202`, `Querithm.Providers.Oracle/OracleConnectionStrings.cs:142-157` | SMO Pooled-Conn Event Leak + ODP.NET SelfTuning | **Read** | *(New)* `SqlServerScripter.SmoScript` wraps a **pooled** `SqlConnection` in `new Server(new ServerConnection(conn))` without detaching `ServerConnection`'s `conn.InfoMessage`/`StateChange` handlers — rooting the entire SMO `Server`/`Database`/`Table` graph on the pooled connection! In Oracle, ODP.NET Core defaults `Self Tuning = true` and `StatementCacheSize = 20`, dynamically growing per-connection cursor/fetch caches. | Detach SMO `ServerConnection` handlers after `table.Script(opts)` (or route table scripting through catalog views per §2 SMO fallback); set `["Self Tuning"] = "false"` and `StatementCacheSize = 0` in `OracleConnectionStrings.Build`. |
| **M14** | **Medium** | Rust | `src-tauri/src/sidecar.rs:198-212`, `src-tauri/src/ipc.rs:430` | Input DOM Held Across `await` | **Read** | *(New)* `Process::call` moves `params` (1–5 MB SQL in `lang.*`/`query.execute`, or 30 tabs' SQL in `refactor.*`) into `msg: Value`, serializes `line: Vec<u8>`, and **never calls `drop(msg)` before `rx.await`** — pinning the entire JSON DOM inside the suspended `Future` for the full RPC duration (**2× request RAM**, cross-thread free into glibc arenas). `ipc.rs:430` also clones the full `profile.list` `Vec<Value>`. | Call `drop(msg);` immediately after `serde_json::to_vec(&msg)` in `sidecar.rs:203` before `rx.await`; iterate `value.as_array()` by reference in `ipc.rs:430`. |
| **M15** | **Medium** | WebView | `src/editor/providers.ts:118, 963-968, 1038-1043`, `src/store/executions.ts:20-21`, `src/results/ledger.ts:67`, `src/charts/chartFeed.ts:108`, `src/results/export.ts:16` | Tab-Close Parse Storm + Duplicate `sql`/Plan Strings + Unpruned `tier2Cache` | **Measured** / **Read** | *(New)* Closing 29 tabs sequentially fired `onDidChangeModel` → `scheduleDiagnostics` on each intermediate tab (**spiking Sidecar PSS `290.2 → 442.1 MiB` during close!**). `onModelDisposed` never evicts closed models from `tier2Cache`. `ExecutionView` stores full multi-MB `sql` (used *only* by `ledger.ts:67` `sameSql`!) and raw XML/JSON `plans[].raw` alongside parsed `PlanTree`s across `3 × N` runs. `chartFeed.ts` & `export.ts` `.slice()`-copy freshly allocated `tableToIPC` buffers. | Skip `scheduleDiagnostics` in `onDidChangeModel` when the model version was already diagnosed; purge `tier2Cache` entries by URI prefix in `onModelDisposed`; store a compact `sqlFingerprint` instead of full `sql` on `ExecutionView` (and drop/compress `plans[].raw` unless exported); transfer `ipc.buffer` directly when `byteOffset === 0 && byteLength === buffer.byteLength`. |
| **L1** | **Low-Med** | WebView | `src/results/model.ts:447, 465-483`, `src/results/staging.ts:55, 209-215` | Transient Peak / Undo Clones | **Read** | 1M-row sort builds transient `Map` + `number[]` (~100 MB peak) and keeps 4 MB `Uint32Array`; `GridStaging` deep-clones full staging state up to `MAX_UNDO = 200` times. | Sort typed `Uint32Array` indices directly; store undo deltas or cap undo byte budget in `GridStaging`. |
| **L2** | **Low-Med** | WebView | `src/editor/usage.ts:13-26`, `src/trace/TracePanel.tsx:17, 32-36`, `src/debug/DebugPanel.tsx:28-45`, `src/monitor/textCache.ts:21, 95`, `src/monitor/monitorActions.ts:101-112` | Minor Unpruned Maps / Decorations | **Read** | `usage.ts` maps never pruned on delete/disconnect; `TracePanel.decorations` never deletes closed tabs; `DebugPanel` lacks unmount decoration cleanup; `TextCache.missingIds` Set unbounded; `useBlocking` never prunes closed sessions. | Purge `usage.ts` on profile delete/disconnect; clear/delete `TracePanel` & `DebugPanel` decorations on unmount/close; bound `missingIds` (LRU 5,000); prune `useBlocking` on session/monitor close. |
| **L3** | **Low-Med** | WebView | `src/erd/ErdTab.tsx:83-99`, `src/erd/layoutAsync.ts:8-16`, `src/charts/render.ts:82-117`, `src/app/actions.ts:696, 1125-1129`, `ChartView.tsx:19, 208`, `bench.ts:240, 366` | Minor Lifecycle / Bench Gaps | **Read** | `erdLayout.worker` can't abort on unmount; `renderChartImage` calls `drawn.destroy()` outside `finally`; `applyProcedure` can leak `onNotify("query.done")`; `benchMarks.firstBatch` / `chartTimings.painted` push in prod; `bench.ts:240, 366` omit `query.close` on warm/source runs. | Return `cancel()` from `layoutAsync`; wrap `drawn.destroy()` in `finally`; unsubscribe `applyProcedure` on restart/close; cap/gate `benchMarks` & `chartTimings`; close helper runs in `bench.ts`. |
| **L4** | **Low** | Rust | `src-tauri/src/files.rs:21, 61-68`, `src-tauri/src/grants.rs:81, 157-163`, `src-tauri/src/keyring.rs:39-49, 147-170, 216` | Unbounded Metadata Maps | **Read** | `PickedFiles::map` marks `used=true` instead of removing; `grants::Registry` retains unbound/re-picked grants in RAM & `grants.json`; `keyring::CACHE` inserts permanent `Slot` on missing `get`/`secret_exists`/`secret_delete`. | Remove spent tokens in `settle_run` + cap map; prune unbound grants & replace old profile grant on bind; avoid inserting `CACHE` slots on miss/delete. |
| **L5** | **Low** | Sidecar | `SessionManager.cs:56, 1091-1099`, `Session.cs:113-115`, `MetadataService.cs:153`, `DefinitionFetcher.cs:12, 23`, `MonitorService.cs:30, 32`, `BlockingBannerService.cs:22, 24` | Small Unpruned Entries / Undisposed Sync Primitives | **Read** | Empty `Pool` entries remain in `_pools` after `SweepAsync`; `Session.Closing`/`ExecLock` undisposed; completed `_running` tasks and `_killLocks`/`_unavailableTold`/`_caps` not pruned. | Prune empty `_pools` in `SweepAsync`, dispose `Session.Closing`/`ExecLock` on close, remove completed tasks from `_running`, and prune profile-scoped dicts on `ForgetProfile`. |

---

## 4. Deep-Dive Analysis by Layer & Areas Verified Clean

### 4.1 WebView / Frontend (`src/`)
- **Why `WebKitWebProcess` reaches 335.8 MiB PSS / 438.7 MiB RSS in real usage:**
  1. **Startup floor:** `dist/index.html` eagerly loads `index-CaeQY7FD.js` (2.30 MiB) + `monaco-CAJTagz1.js` (2.27 MiB) + `arrow-tlOdg7NX.js` (168 KiB) + 262 KiB CSS because `src/editor/monaco.ts:2` imports all of `edcore.main`, which misses `vite.config.ts:19`'s `manualChunks` key (`monaco-editor/esm/vs/editor/editor.api`).
  2. **Result & string retention:** Each Arrow `RecordBatch` is `.slice()`-copied on arrival (`frames.ts:30, 75` due to unaligned headers) and retained for 3 runs per tab (`actions.ts:33`) with no global byte budget — plus unlimited cells in notebooks (`runtime.ts:254-262`), while `useExecutions` duplicates full `sql` and raw plan XML/JSON strings (`executions.ts:20-21`).
  3. **Workers, tab-close storms & unpruned caches:** Mounted `<ChartView>` keeps a dedicated Worker + full column copies alive after completion (`chartFeed.ts:74`, `chartData.worker.ts:39-61`); sequential tab close triggers `onDidChangeModel` → `scheduleDiagnostics` across intermediate tabs (`providers.ts:1038-1043`); and `lexer.ts`, `tier2Cache`, `useExplorer.details`, `useDiag`, `useUsages`, and `rowCounts` retain state past tab close / disconnect.
- **Verified Clean (no false positives):**
  - Single-shared-Monaco per Dockview group (`src/editor/editors.ts:272-335`), proper `pairTimer` cleanup on `editor.onDidDispose` (`providers.ts:1036`), and standalone diff/preview disposal (`RenameDialog.tsx`, `SchemaCompareTab.tsx`, `Dialogs.tsx`, `GridDialogs.tsx`); `disposeModel` sends `lang.forget` (`providers.ts:963-968`).
  - Only `editor.worker` (226 KiB) is bundled — no TS/CSS/HTML/JSON Monaco workers.
  - `removeTab` (`actions.ts:265-280`) disposes tab executions, calls `query.close`, and disposes models & notebooks (verified in Run C: each closed `200k × 20` tab released ~32.3 MiB of its ~32.5 MiB Arrow data).
  - `StackedSets` enforces `MAX_MOUNTED = 8` (`resultLayout.ts:23`); `MessagesPanel` windows past 400 rows and caps at 20,100 (`actions.ts:833`); `useClosedTabs` intentionally caps at 8 MB (`closedTabs.ts:27-39`); `MonitorModel` caps metrics at 5 min, deadlocks at 200, and `TextCache.map` at 8 MiB / 5,000 entries; `ExportWorker`, `JsonWorker`, and `LayoutWorker` terminate in `finally`; `ChartView` destroys `uPlot` and `ResizeObserver` on unmount; `WeakMap`/`WeakSet` are used properly for `escapes`, `navigated`, `lazyDocs`, `prefixStates`, `FK_LOOKUP`, `gridViews`, and `staging`.

### 4.2 .NET 10 Sidecar (`sidecar/`)
- **Why `querithm-sidecar` hits 173.2 MiB PSS live and 1,094.5 MiB after S3–S4 churn:**
  1. **Single-file compression + eager 6-engine JIT:** Cold idle starts at 57.3 MiB PSS (27.2 MiB `/dev/zero` + 13.5 MiB `/memfd:doublemapper`). Opening a single SQLite session triggers `RpcServer.cs:67-82` across all 6 providers (+50.6 MiB immediately).
  2. **LOH-heavy AST/token caches & zero-GC `lang.forget`:** `TSqlParsing` (16 ASTs + edit-orphan bug in `ByHash`), `ChunkedDiagnostics.Cache` (512 full wrapped SQL chunk strings on LOH), and `PgDocument.Cache` (64 docs with no byte cap) push **276.8 MiB onto LOH**; `lang.forget` allocates 0 bytes and triggers 0 GCs, leaving 305–361 MiB resident, while **43.5 MiB** remains rooted even after forced LOH compaction.
  3. **LOH thrashing + Workstation GC retention:** `ArrowEncoder.ToIpc` (`MemoryStream` LOH doubling + `ToArray()`), `TextEncoder`'s 128 KB `char[]`, `BinaryEncoder`'s per-cell 80 KB `byte[]`, and `RefactorService`'s full-DB definition load fragment the LOH; with `ConserveMemory=0`, dead segments are never decommitted (**1,094.5 MiB retained vs 216.7 MiB with `DOTNET_GCConserveMemory=9`**).
  4. **Service & driver leaks:** `MonitorScheduler` timer leak per tick, `TextStore._lastBySession` raw unredacted SQL retention, SMO `ServerConnection` event retention on pooled `SqlConnection`s, ODP.NET `SelfTuning=true`, `SchemaCache._snapshots` unbounded dict, `LocalStore` pooled private page caches, `Execution` 12h retention, and DuckDB 25%-RAM-per-tab limit.
- **Verified Clean (no false positives):**
  - Driver-level pooling is disabled (`Pooling = false`) on all 5 server/file drivers; Core `Pool` enforces `MaxPerProfile = 8` + 5-min idle sweep; `NpgsqlDataSource` cache is LRU-bounded to 64 and retired on `ForgetConnections`.
  - Every `RecordBatch` is wrapped in `using var batch`; `BackgroundBuild` (`BackgroundBuild.cs:27, 80-87`) bounds concurrent background tokenizations to ≤ 4 via `SemaphoreSlim`, removes entries in `finally`, disposes `Cts`, and honours `Forget(docId)`.
  - `ConditionalWeakTable` is used properly for connection-attached metadata and schema indexes (`SchemaIndex`, `PgSchema`, `PackageIndex`, `RefactorService._indexes`); `RulesCache<T>` is LRU-bounded to 16; `DeepStack` exits its 256 MiB virtual-stack thread immediately; `MessageBatcher` (20,000), `RpcNotifier` (10,000), `HistoryBuffer` (50 MB per monitor), and `PresentedHostKeys` (32 / 15 min) are bounded.

### 4.3 Rust Tauri Shell (`src-tauri/`)
- **Why `/usr/bin/querithm` hits 118.0 MiB PSS / 222.5 MiB RSS:**
  - ~35–45 MiB is inherent GTK3 + WebKitGTK 4.1 + Mesa/Gallium/LLVM UI-process overhead on Wayland, while **~37.4 MiB sits in 47 glibc 64 MiB arenas** caused by 38 threads (8 Tokio workers + sidecar + Mesa) + cross-thread alloc/free of multi-MB Arrow/JSON-RPC buffers under glibc's dynamic `M_MMAP_THRESHOLD`.
  - Code-level defects: `sidecar.rs:Process::call` holds `msg: Value` across `rx.await` (**M14**), `on_line` deep-clones `Value` subtrees (**H14**), `Process::call` leaks `pending` on timeout/cancel and omits `wait()` in `kill()` (**M9**); `ipc.rs` lacks byte caps, pre-allocation discard checks, and an idle sweep timer (**H13**); `updater.rs` pins 50–150+ MiB downloaded installers in RAM (**H15**); `shell_log.rs` scrubs before truncating (**M10**).
- **Verified Clean (no false positives):**
  - `credential_guard.rs` uses `Weak` + `retain` cleanup; `injection.rs` and `keyring.rs` clean up on `profile.delete`; `close.rs`, `instance.rs`, `theme.rs`, `window_state.rs`, and `native.rs` are O(1) / stateless; `ipc.rs` `ended_set` is bounded to 1,024; `shell_log.rs` caps secret lists at 256 + 4 tokens and rolls disk logs at 5 MiB × 14 files.

---

## 5. Phased Remediation Plan (Respecting `CLAUDE.md` Zero-Bloat & 3-Process Rules)

### Phase 0 — Immediate Quick Wins (Zero New Dependencies: Est. **-350 to -900 MiB** Active/Post-Close)
1. **Sidecar GC conservation (`Querithm.Host.csproj`):** Add `<RuntimeHostConfigurationOption Include="System.GC.ConserveMemory" Value="7" />` (benchmark `7` vs `9` against §14 #5/#11/#22 throughput — measured **-878 MiB** post-close recovery at `9`).
2. **Scope JIT warm-up to opened engine (`RpcServer.cs:67-82`):** Warm only the engine of the session being opened (once per engine) and call `provider.Language.Forget("__warmup")` in `finally` (**-30 to -50 MiB** on non-MSSQL sessions).
3. **Eliminate `ArrowEncoder` LOH thrashing with zero new packages (`ArrowEncoder.cs:176-185, 504, 543-595`):**
   - Replace `ToIpc` `byte[]` (`ms.ToArray()`) with a reusable `[ThreadStatic]` `MemoryStream` (or `ArrayPool<byte>` stream) passing `TryGetBuffer` `ReadOnlyMemory<byte>` directly to `IFrameSink.WriteFrameAsync` (`DataPlaneServer.cs:156` already takes `ReadOnlyMemory<byte>`!).
   - Rent `TextEncoder` 64K `char[]` lazily from `ArrayPool<char>.Shared` only when `large && read == null`; rent `BinaryEncoder` 80 KB `byte[]` from `ArrayPool<byte>.Shared` once per column instead of per cell; check `TruncatedCellStore` remaining budget before buffering LOBs.
4. **Fix `TSqlParsing` / `ChunkedDiagnostics` / `PgDocument` / `OracleCompletion` retention (`TSqlParsing.cs:270-328`, `ChunkedDiagnostics.cs:20-52`, `PgDocument.cs:35-83`, `OracleCompletion.cs:60-85`):**
   - Key `ChunkedDiagnostics.Cache` by 128-bit hash `(ulong H1, ulong H2, int Len)` instead of full wrapped SQL chunk strings (~64 MiB LOH → 10 KB).
   - Evict replaced `ByDoc` entry from `ByHash` on edit; enforce a shared 32–64 MiB character/byte budget across `TSqlParsing`, `PgDocument`, and `DocModel`; clear `OracleCompletion._shared = null` once `PgDocument` builds; schedule a debounced (5 s idle) `GC.Collect(2, GCCollectionMode.Optimized, blocking: false)` after large `lang.forget` drops.
5. **Fix `MonitorScheduler` timer leak & `TextStore` raw unredacted SQL (`MonitorScheduler.cs:382-394`, `TextStore.cs:90-97`, `ActivityMonitor.cs:199-206`):** Dispose both `linked` and `timeout` CTS explicitly; store `(ulong H1, ulong H2, string Id)` of the raw 4 KB preview in `_lastBySession` (zero raw/unredacted SQL retained); clear `_history`, remove from `_monitors`, and dispose `_stop` in `StopWithReasonAsync`.
6. **Fix Frontend store leaks, tab-close diagnostics storm & duplicate `sql` (`explorerState.ts`, `diag.ts`, `usages.ts`, `rowCounts.ts`, `lexer.ts`, `providers.ts`, `executions.ts`, `useExecutionStream.ts`):**
   - Skip `scheduleDiagnostics` in `onDidChangeModel` (`providers.ts:1038-1043`) when the switched-to model version already has up-to-date diagnostics; evict closed models from `tier2Cache` and `lexer.ts`.
   - Replace full `ExecutionView.sql` with a compact `sqlFingerprint` for `ledger.ts:67`; avoid redundant `.slice()` on freshly built `tableToIPC` buffers in `chartFeed.ts:108` and `export.ts:16`.
   - Cap `useExplorer.details` (LRU 200) and clear on disconnect/delete/refresh; add `dropTrace`/`dropDebug` to `useDiag`; call `useUsages.getState().clear(id)` in `removeTab`; call `setData(undefined)` in `useExecutionStream` when `!executionId`.
7. **Fix Rust allocator & zero-copy RPC ownership (`main.rs`, `sidecar.rs`, `ipc.rs`, `shell_log.rs`, `updater.rs`):**
   - Configure a 2-worker Tokio runtime before `tauri::Builder::default()` + `mallopt(M_ARENA_MAX, 2)` and `mallopt(M_MMAP_THRESHOLD, 128*1024)` on Linux gnu (**reclaims ~20–35 MiB** with zero new crates).
   - Call `drop(msg);` before `rx.await` in `sidecar.rs:Process::call`; destructure owned `Value::Object` in `on_line` instead of `.clone()`; add `PendingGuard` `Drop` in `Process::call`, reap child in `kill()`, and add `Drop` for Windows `_job`.
   - Pre-bound line length before scrubbing in `shell_log.rs` + `Cow::Borrowed` in `mask()`; spill `updater.rs` downloads to a `0600` temp file.

### Phase 1 — Global Memory Budgets, 8-Byte Zero-Copy IPC & Provider/Native Limits (Est. **-100 to -300+ MiB** Sustained)
1. **Disable `EnableCompressionInSingleFile` on Linux/macOS (`Querithm.Host.csproj:26`):** Reclaims **-27.2 MiB cold / -34–35 MiB active** Private_Dirty `/dev/zero` RAM immediately (verify §14 Metric #17 installer size — `.deb`/`.rpm`/`.AppImage`/`.dmg` compress the binary anyway).
2. **Global Arrow result byte budget (`src/results/model.ts`, `src/app/actions.ts`, `src/notebook/runtime.ts`):** Track `byteLength` across all `ExecutionData` instances; enforce a configurable global budget (e.g., 256–384 MiB) with LRU eviction across background tabs and off-screen notebook cells; add `MAX_MOUNTED = 8` virtualization to `NotebookTab`.
3. **End-to-end 8-byte aligned data-plane frames (`src-tauri/src/ipc.rs`, `scripts/dev-bridge-relay.mjs`, `scripts/dev-bridge.mjs:335-338`, `src/ipc/transport.ts:48-49`, `src/ipc/frames.ts:30, 75`):** Pad **both** the relay envelope header (3 → 8 bytes) **and** the dev-bridge binary WebSocket reply prefix (4 → 8 bytes) so `payload.byteOffset % 8 === 0` holds in both Tauri and `BridgeTransport`, eliminating **100% of Arrow IPC `.slice()` copies**.
4. **Idle `ChartWorker` release (`src/charts/chartFeed.ts`, `chartData.worker.ts`):** Terminate worker / drop raw column arrays once `rs.complete` and downsampled `ChartData` is drawn (re-hydrating lazily on `ChartSpec` edit).
5. **Sidecar global budgets, SQLite/Refactor filtering & provider limits:**
   - Pre-filter `RefactorService` definitions in SQLite (`instr(lower(definition), lower(@needle)) > 0`) instead of loading all definitions onto LOH; prune `_scans` on `ForgetProfile`.
   - Detach SMO `ServerConnection` handlers from pooled `SqlConnection`s in `SqlServerScripter`; set `["Self Tuning"] = "false"` and `StatementCacheSize = 0` in `OracleConnectionStrings.Build`.
   - Global 128 MB cap across `TruncatedCellStore`s; slim `Execution` on finish; bound `SchemaCache._snapshots` with LRU + clear `_merged` on invalidate; set `LocalStore` `PRAGMA cache_size = -1024` & `auto_vacuum = FULL` on `Ephemeral`.
   - Global 128 MB cap across `MonitorService._monitors`; TTL/close eviction + `State.Cts.Dispose()` for `SchemaCompare` / `DataCompare` / `ImportService._inspections`; open `XlsxReader` once in `FileInspector`.
   - Cap DuckDB `MemoryLimitBytes` (`Math.Clamp(TotalRAM / 8, 256 MiB, 1.5 GiB)` divided across active instances); bound SQLite `cache_size` & `soft_heap_limit64`; cap Oracle `InitialLONGFetchSize`; fix `SshTunnelManager` / `PlDebugger` / `TraceService` exception disposal leaks.
6. **Rust `ipc.rs` & WebKitGTK hardening:** Add per-exec (32 MiB) & global (96 MiB) byte caps + pre-alloc discard drain + 10 s idle sweep timer in `ipc.rs`; add 32–64 MiB byte cap to `sidecar.rs` `Writer`; configure `WebContext::set_cache_model(CacheModel::DocumentViewer)` on Linux.

### Phase 2 — Startup Bundle & Architecture Optimizations (Est. **-40 to -90 MiB** Idle Baseline)
1. **Fix Monaco chunking & trim `edcore.main` (`vite.config.ts:19`, `src/editor/monaco.ts:2`):** Group `monaco-editor/esm/vs/` properly and import only needed SQL editor contributions instead of the full `edcore.main` barrel.
2. **Defer non-boot modules:** Dynamic `import("./bench")` in `App.tsx:32`; lazy-load `apache-arrow` on first execution/import; `React.lazy` `PlanView` inside `src/monitor/SidePanel.tsx:6`.
3. **Evaluate `TieredPGO=false` and/or `PublishReadyToRun` for `Querithm.Host`:** Benchmark `/memfd:doublemapper` PSS reduction (currently 39.1 MiB) vs cold start (#1), completion latency (#5), and installer size (#17).
4. **Streaming export worker (`src/results/export.ts`, `export.worker.ts`, `xlsx.ts`):** Stream batches one-by-one into `ExportWorker` and write output chunks incrementally to eliminate the 4–5× transient RAM spike.

---

## 6. Verification & Regression-Prevention Plan

### 6.1 Proposed Additions to `docs/ARCHITECTURE.md` §14 & `scripts/bench/run.mjs`

| # | Metric | How Measured | Proposed Gate |
|---|---|---|---|
| **2** (refine) | Idle memory after start, no connections | Update `run.mjs:1588-1593` (`--app`) to read `/proc/<pid>/smaps_rollup` **Combined PSS** (Linux) / **Private Working Set** (Windows) *plus* per-process breakdown (`querithm`, `WebKitWebProcess`, `WebKitNetworkProcess`, `querithm-sidecar`) alongside naive RSS | **≤ 180 MiB Combined PSS** (Sidecar ≤ 55 MiB, Rust+GTK ≤ 55 MiB, WebView ≤ 70 MiB) |
| **2b** | Post-churn memory recovery (Sidecar) | Run S3 (20× 12k-line T-SQL + 10× 10k-line PG + 5× Oracle) → `lang.forget` all → S4 (5× `bench.synthetic(200k×20)` + DuckDB 500k) → `query.close` → `session.close` + 5 s settle | Peak PSS ≤ 350 MiB; Post-close PSS **≤ 165 MiB** (and ≤ 1.8× S2 baseline) |
| **2c** | Post-churn memory recovery (WebView) | Headless Chrome (`--expose-gc`): open 30 tabs with 12k-line SQL, run completions + queries across 5 tabs, open/close Chart + Stacked + Explorer, close 29 tabs + 2× `gc()` | Post-close `usedJSHeapSize` **≤ 35 MiB** (within +16 MiB of S1 idle); Sidecar does not spike during tab close; `JSEventListeners` within +15% of S1 |
| **13b** | Multi-tab result retention cap | Run `200k × 20` across 15 tabs (`KEEP_EXECUTIONS = 3`) in Headless Chrome | Total retained Arrow buffer bytes **≤ global cap (384 MiB)**; oldest inactive background runs evicted |

### 6.2 Automated Unit & Integration Regression Tests

- **xUnit (`sidecar/Querithm.Tests/`):**
  1. `TSqlParsingMemoryTests`: Edit 1 document 25 times → assert `ByHash` holds ≤ 1 entry for that `docId` (not 16) and total cached chars ≤ budget; call `Forget(docId)` → assert `ByDoc`, `ByHash`, and `DocModel` hold 0 entries for it, and `ChunkedDiagnostics.Cache` retains zero chunk strings.
  2. `PgAndOracleDocumentBudgetTests`: Complete 20× 500 KB PG documents and a 2.1M-char Oracle package → assert `PgDocument.Cache` enforces byte/char budget, `OracleCompletion` clears `_shared` immediately after document build, and `Forget` drops all entries.
  3. `ArrowEncoderAllocationTests`: Encode 500k rows with text & binary columns → assert zero per-cell 80 KB allocations and zero `ToIpc` `ToArray()` LOH copies via `GC.GetAllocatedBytesForCurrentThread()`.
  4. `MonitorLifecycleTests`: Run 100 ticks in `MonitorScheduler` → assert every `timeout` CTS is disposed immediately on tick completion; intern a 1 MB SQL string with `PASSWORD 'secret'` in `TextStore.InternForSession` → assert `_lastBySession` retains neither > 64 B nor unredacted SQL; trigger `StopWithReasonAsync` → assert history cleared & monitor removed.
  5. `SidecarLeakRegressionTests`: Verify `RefactorService` pre-filters definitions in SQLite without loading non-matching definitions and prunes `_scans` on `ForgetProfile`; `SqlServerScripter` leaves 0 SMO `InfoMessage` handlers on pooled `SqlConnection`; `OracleConnectionStrings` sets `Self Tuning=false`; `DataCompareService` disposes `State.Cts`; `SshTunnelManager.OpenAsync` disposes `SshClient` on `OperationCanceledException`; `PlDebugger` disposes `target` if `control` fails; `TraceService` returns `control` if `CheckAsync` throws; `SchemaCache.Invalidate` clears `_merged`.
- **Vitest (`src/**/__tests__/`):**
  1. `resultsBudget.test.ts`: Populate 15 tabs × 3 executions exceeding global Arrow byte cap → assert LRU evicts oldest inactive runs and invokes `rpc("query.close")`.
  2. `framesAlignment.test.ts`: Feed 8-byte-header frames through both `TauriTransport` (`byteOffset = 0`) and `BridgeTransport` (`byteOffset = 8` after `[u32 id, u32 0]`) into `decodeStream` → assert `tableFromIPC` receives a view over the original `ArrayBuffer` without `.slice()` copying in **both** transports.
  3. `storeAndCloseCleanup.test.ts`: Verify closing 20 tabs does not schedule redundant `lang.diagnostics` on already-diagnosed intermediate tabs; `onModelDisposed` evicts `tier2Cache` & `lexer.ts` entries; `removeTab` clears `useUsages.byTab`; `useDiag` drops closed traces/debugs; `disconnectServer`/`deleteProfile` purge `useExplorer.details`, `rowCounts`, and `usage.ts`; `useExecutionStream` clears `data` when `executionId` becomes `undefined`.
  4. `notebookCap.test.ts`: Run 30 SQL cells in a notebook → assert active `ExecutionData` byte count and mounted grids/workers stay within caps.
  5. `chartFeedLifecycle.test.ts`: Complete a `ChartFeed` stream → assert `tableToIPC` transfers without extra `.slice()` copy and worker releases raw column buffers / terminates once complete.
- **Cargo (`src-tauri/`):**
  1. `ipc::tests`: Assert `Relay` enforces per-execution and global byte caps across all frame kinds, drains discarded frames without full payload allocation, and sweeps idle queues on timer without requiring a new push/poll.
  2. `sidecar::tests`: Assert `Process::call` drops input `Value` before `rx.await` and removes `pending` entry when future is dropped/timed out; `on_line` extracts `result`/`params` without cloning; `Writer` enforces byte budget; `shell_log::scrub` bounds input length before masking and avoids allocating on non-matching secrets.

---

## 7. Verification & Limits

- **Measured in this audit:** Live `/proc/<pid>/smaps_rollup` & `/proc/<pid>/smaps` of `/usr/bin/querithm` (v0.1.7, PIDs 102953/102970/103002/103003 at ~25 min and ~52 min uptime); isolated S1 single-file compression A/B test; isolated S1–S4 Sidecar runs on `/usr/bin/querithm-sidecar` (default vs `DOTNET_GCConserveMemory=9`); isolated S1–S4 uncompressed Release Sidecar `GCMemoryInfo` (`Gen0/1`, `Gen2`, `LOH`, `POH`, `Fragmented`, `Committed`) vs `Unmanaged Anon` runs (natural vs forced compacting GC); Headless Chrome + `dist/` + Release Sidecar S1–S5 cumulative peak and post-close tab/result/chart recovery runs; production `dist/assets/` bundle sizes.
- **Not run in this audit (environment constraints / read-only scope):** Windows WebView2 Private Working Set measurements; Docker SQL Server / PostgreSQL / MySQL / Oracle live-container integration fixtures; production test suites (`pnpm test`) were not run because zero production files were modified.
- **Untouched production tree:** All temporary measurement scripts and hooks lived exclusively under the scratch directory; zero tracked repository source files were edited.

---

## 8. Cross-Check Addendum — 2026-11-29 (`dev` HEAD `ee60875`)

A second read-only pass re-verified every finding above against current code (4 commits after `17074b1`; none touched the memory paths, so cited lines still hold unless noted) and hunted for issues the first pass missed. **Nothing in this section was benchmarked**; new findings are **Read** unless marked. §1–§7 are left as written; where they disagree with this section, this section wins.

### 8.1 Context corrections that change the severity picture

1. **Windows footprint is different from the Linux one in §2.1.** The installed release was running on the owner's Windows 11 machine (read-only `Get-Process`, ~uptime since 09:40). **Private bytes:**
   - Rust shell (`querithm.exe`, 20 threads): 10.2 MB.
   - Sidecar: 23.1 MB.
   - WebView2 renderer: 96.6 MB.
   - WebView2 GPU: 83–90 MB.
   - WebView2 browser: 33.1 MB.
   - WebView2 network: 11.3 MB.
   - WebView2 storage: 7.4 MB.
   - WebView2 crashpad: 3.0 MB.

   That is **≈ 268 MB private in total** (≈ 488 MB if working sets are summed). On Windows, WebView2 is ≈ 88 % of the private idle footprint and the Rust shell ≈ 4 %. The 700 MB+ reports therefore come from **WebView growth (results, charts, hidden tabs) plus sidecar GC retention**, not from the Rust shell.
2. **Linux/macOS-only findings:**
   - H4: glibc arenas and `mallopt`. Windows uses HeapAlloc/VirtualAlloc.
   - M11: WebKitGTK cache model.
   - H3, compression part only: `Querithm.Host.csproj:26` already turns off `EnableCompressionInSingleFile` for `win*` RIDs.
   - M9, zombie part only.
3. **Default row cap is `maxRows: 50_000`** (`src/store/settings.ts:165`). The §2.4 cases of 1M × 40 and 200k rows exceed it, so per-result estimates for default users are ≈ 5–20 MB, not 30–315 MB. Users who raise `maxRows` (max 10M) still hit the full numbers.
4. **Glide uses `single-buffer` on Chromium**, so its two offscreen canvases stay at 0 size in WebView2. Canvas cost per grid is the visible canvas plus the header canvas only.

### 8.2 Verdicts on §3 findings

| ID | Verdict | Correction / note | Windows? |
|---|---|---|---|
| **C1** | **Confirmed, one detail wrong** | No `ConserveMemory` is set anywhere: not in the csproj, `Directory.Build.props` or a runtimeconfig template, and Rust passes no `DOTNET_GC*` env var. `RuntimeHostConfigurationOption` is valid and trimming-safe. Note that runtimeconfig takes a decimal value; env vars are hex. `ToIpc` doubling plus `ToArray()` is confirmed (≈ 3× each ~4 MB batch in LOH garbage), and so is the 128 KB `char[]` per `TextEncoder`, which is allocated **even for non-`large` columns**. **Wrong:** `new byte[81920]` is below the 85,000-byte LOH threshold, so it lands in Gen0. The real LOB driver is buffering each truncated cell up to 32 MB (text: 32M chars) and then copying it, even after `TruncatedCellStore` is full (see **N-S8**). **Fix caveat:** a `[ThreadStatic]` MemoryStream is unsafe across `await`; use one reusable stream per `ResultSetEncoder` (`SetLength(0)` + `TryGetBuffer`). `DataPlaneServer.WriteFrameAsync` (`:156-210`) finishes with the buffer before it returns. | Yes |
| **C2** | **Partially correct** | Counts 16/512/64 and the `ByHash` edit-orphan bug are confirmed (`TSqlParsing.cs:281`, `Forget` uses `ReferenceEquals` at `:327`). **Wrong:** "`ChunkedDiagnostics.Cache` never cleared" — `ChunkedDiagnostics.cs:52` clears it at > 512; the real defect is that `lang.forget` never touches it. Every call also builds `Wrap` strings for every chunk (`:36`) before the cache lookup, so the whole document is copied onto the LOH per request. `PgDocument` clears at > 64 (`:81`) but has no byte cap. **Fix notes:** `System.IO.Hashing` is not a pinned package, so use built-in `SHA256.HashData` over the chunk span plus depths and skip `Wrap` on a hit. Remove an orphan from `ByHash` only if no other `ByDoc` entry references it (two tabs can hold the same text). `GCCollectionMode.Optimized` may skip the collection, so measure ConserveMemory first, then use `Forced` + `LargeObjectHeapCompactionMode = CompactOnce` if still needed. | Yes |
| **H1** | **Confirmed, impact overstated** | 3 runs per tab, no global byte budget. At the 50k default, "multi-GB" needs a raised `maxRows`. Eviction must use `disposeExecution` and tell the user, like the existing "keeps its last 3 runs" message. | Yes |
| **H2** | **Confirmed** | Corrected lines: `Cell.tsx:124-127, 237`. | Yes |
| **H3** | **Partially correct** | Eager warm-up of all 6 engines (including Oracle) is confirmed. `"__warmup"` is never forgotten, but its text is ~90 chars (KB, not part of the 43.5 MiB). Attributing the 39.1 MiB `/memfd:doublemapper` to TieredPGO is unproven: that is W^X double-mapping of all JIT code, and TieredPGO is the .NET 8+ default. Compression is Linux/macOS only. | Warm-up: yes |
| **H4** | **Partially correct (Linux only)** | Feasible without new crates: `libc` is in `Cargo.lock` but not a direct dependency, so declare `extern "C" fn mallopt` under `cfg(all(target_os="linux", target_env="gnu"))`. `tauri::async_runtime::set` works with tokio `rt-multi-thread`. | **No** |
| **H5** | **Partially correct** | `edcore.main` does land in `index-*.js`, but adding it to `manualChunks` only moves bytes between eagerly loaded chunks and saves nothing. The real saving is importing fewer contributions. "40–80 MiB" is a WebKitGTK guess; V8 compiles lazily. | Partly |
| **H6** | **Confirmed, fix needs rework** | The worker keeps `Float64Array` copies of the plotted columns only. `maxPoints` follows the plot width, so every resize or spec change recomputes in the worker; "terminate on complete" would re-send all batches on each resize. Prefer a `{type:"clear"}` after N s idle, or keep it and fix **N-W1** first. | Yes |
| **H7** | **Confirmed, impact overstated** | `details` grows per object the user expands (KB each). `useDiag` has no drop action; `clearTrace` empties events but keeps the key. `orphans` is capped at 50 events per id, but its keys are never pruned. "100s MB" is unlikely. | Yes |
| **H8** | **Partially correct** | The cap is real, but only cells over 1 MB text or 64 KB binary fill it, so 1.92 GB is a theoretical ceiling. 12 h retention bites only if the webview dies, because the webview sends `query.close` on discard (`actions.ts:289`, `useExecutionStream.ts:31`, `importActions.ts:101`). `Cts` is a plain `new()` with no timer, so not disposing it costs nothing. Session-less runs keep only a short label as `Sql`. | Yes |
| **H9** | **Partially correct** | `_snapshots` is unbounded: it is evicted only on forget-connection or profile delete, never on session close. `Invalidate` not clearing `_merged` keeps at most one stale snapshot per scoped session, and `ReferenceEquals` prevents it being served. The SQLite page cache fills lazily, so "16–32 MiB forever" is a guess. `_keepAlive` belongs to the process-lifetime in-memory store, so not disposing it is a non-issue. | Yes |
| **H10** | **Partially correct — timer claim wrong** | `new CancellationTokenSource(TimeSpan)` disposes its own timer when it fires. Each undisposed `timeout` lives at most `TickTimeoutMs` (5 s), so ≤ ~3 are outstanding: hygiene, not a leak. `_lastBySession` is **already truncated** by every engine's activity query (SQL Server/PG `LEFT(…,4096)`, MySQL `LEFT(INFO,4096)`, Oracle `SQL_TEXT` 1000) and pruned on every `Commit`. "Unredacted" is true and is a §13 crash-dump concern, so the hash design is still better. Stopped-monitor history is dead weight until the next `StartAsync` prune (`MonitorService.cs:83`); "~650 MB" is exaggerated. | Yes |
| **H11** | **Partially correct** | Keeping the last 4 compares with no close RPC is confirmed; the 200–600 MiB schema figure is unmeasured. The linked `State.Cts` has no timer, and evicted states are cancelled. **Wrong:** `RunAsync` *does* remove the inspection in `finally` (`ImportService.cs:285`). **Wrong:** the XLSX is opened twice but one after the other (`using var` in a block), so peak is ~1× plus garbage, not 2×. | Yes |
| **H12** | **Partially correct** | `memory_limit` is a ceiling, not a reservation, and DuckDB's own default is 80 %, so the current code is already stricter. A per-instance cap is still worth adding. `ByIdentity` entries are tiny. | Yes |
| **H13** | **Partially correct → Medium** | The count-only cap and allocate-before-discard are real, but frames are ~4 MB and the allocation is short-lived. "Abandoned queues sit indefinitely" is wrong for full queues: the parked reader wakes after `stale_after - silent` (`ipc.rs:175`) and drops the queue (`:211`). Only a non-full queue with no consumer waits for the next push or poll. | Yes |
| **H14** | **Partially correct → Medium** | The deep clones are real (`sidecar.rs:185, 186, 192`), but the peak is short-lived. "Multi-GiB before `arm()`" needs 1,024 multi-MB calls queued while the sidecar is not reading. The 1 MiB BufReader is trivial. | Yes (transient) |
| **H15** | **Confirmed** | Only after the user clicks Download and then defers. | Yes |
| **M1** | **Confirmed → Low** | apache-arrow 18.1 reads in place, so the copy is required while the header is 3 bytes. Each `invoke` frame is a fresh ArrayBuffer that becomes garbage at once: 2× peak per frame and GC churn, nothing retained. The dev-bridge part does not affect users. | Yes |
| **M2** | **Confirmed** | Holds one stale preview or compare result until unmount. | Yes |
| **M3** | **Confirmed (transient)** | The object URL is revoked (`saveBytes.ts:19`). | Yes |
| **M4** | **Confirmed, partly overstated** | Lexer cache and `useUsages.clear` (zero callers) are confirmed. `rowCounts` is ~300 KB max. **Wrong:** snapshots *are* dropped on disconnect (`snapshots.ts:589-597`). | Yes |
| **M5** | **Partially correct** | The `bench.ts` static import is confirmed but small. **Wrong:** `ActivityTab` is lazy (`ToolTab.tsx:18`), and `PlanView-*.js` is its own chunk, not part of startup. | Yes |
| **M6** | **Mostly already fixed** | `OracleCompletion.Statements()` already releases `_shared` once the document build reads the split (`OracleCompletion.cs:138`), and `_last` is released per request (`:276, 397`). What remains is the `DocModel` 256-count with no byte cap, and a small window on schema-switch scans. | Yes |
| **M7** | **Confirmed, one fix wrong** | Oracle line drift: `OracleProvider.cs:425-427`; `InitialLONGFetchSize=-1` is deliberate (avoids ROWID) and LONG is rare. Oracle `TrustWallet` leaks certs on **every** connection-string build. **MySQL fix is wrong:** `roots` is captured by the validation callback, so disposing it in `finally` breaks TLS validation. | Yes |
| **M8** | **Confirmed, one fix unsafe** | The SSH client leaks on cancel; a dead tunnel is replaced on the next `EnsureAsync`. **Reject the `LogScrubber` LRU fix:** an evicted secret could then reach the logs, a §13 violation, to save a few bytes per secret. | Yes |
| **M9** | **Partially correct → Low** | The `pending` entry is not leaked: a late reply removes it (`sidecar.rs:183`), and three misses lead to `kill` + `fail_pending`. The zombie is Unix only. The Windows job handle leaks one kernel handle per restart. | Handle only |
| **M10** | **Confirmed, impact exaggerated** | "~262 MiB" is allocation churn, not memory held; peak ≈ 3× the line. | Yes |
| **M11** | **Confirmed (Linux only)** | The `unstable` feature is not needed: `with_webview` plus a Linux-only `webkit2gtk` dependency (already in the lockfile) is enough. | **No** |
| **M12** | **Partially correct** | The transient spike is real, but most definitions are < 42.5K chars, so mostly not LOH. `_scans` is bounded (`Clear` at 20k). **Fix risk:** SQLite `lower()`/`instr` only case-fold ASCII, so a pre-filter could miss non-ASCII identifiers (a refactor that misses references). Keep the current path for non-ASCII needles. | Yes |
| **M13** | **Partially correct / unverified** | SqlClient pooling is off; Core's `Pool` (≤ 8/profile, 5-min idle sweep) bounds how long any SMO graph lives. Handler retention is plausible but unverified without decompiling ConnectionInfo.dll. Oracle Self Tuning with `Pooling=false` is unverified and low impact. | Yes |
| **M14** | **Confirmed, impact overstated** | `line` is moved out (`sidecar.rs:207`), so the held copy is 1× the params DOM, not 2×. `ipc.rs:430` clones a KB-size `profile.list`. | Yes |
| **M15** | **Partially correct** | The **tab-close storm** is real but narrower than claimed: a pending timer is cleared on dispose (`providers.ts:964`) and the callback checks `isDisposed()`, so it fires only when each tab in between stays alive > 300 ms. The underlying issue is **N-W2**. **Wrong:** `tier2Cache` is capped at 8 × 500 items, so it is not a memory issue. The `sql` field used only by `sameSql` is confirmed. **Do not drop `plans[].raw`**: the raw plan viewer and copy use it (`PlanView.tsx:148, 181`). The `.slice()` after `tableToIPC` is needless (`joinUint8Arrays` already returns a fresh buffer). | Yes |
| **L1–L3** | **Confirmed** | L3: `benchMarks.dbSwitch` also pushes in production (`actions.ts:409`). L2 is trivial. | Yes |
| **L4** | **Confirmed, negligible** | Bytes to KB. | Yes |
| **L5** | **Confirmed (hygiene)** | Line drift: `SessionManager.cs:1111-1120`. A `SemaphoreSlim`/CTS with no wait handle or timer needs no `Dispose` for memory. | Yes |

### 8.3 New findings (not in §3)

| ID | Sev | Layer | Location | Root cause | Impact (est.) | Recommended fix |
|---|---|---|---|---|---|---|
| **N-W1** | **High** (needs measurement) | WebView | `src/app/Workspace.tsx:391`, `src/app/QueryTab.tsx:50-67` | `defaultRenderer="onlyWhenVisible"` (dockview-core 4.13.1, `content.js:72-79, 113-114`) only detaches the panel element from the DOM; **the React tree stays mounted**. `QueryTab` uses `visible` only to attach the shared editor (`if (!visible \|\| !slot.current \|\| !tab) return;`). Every hidden tab keeps its ResultGrid canvas and header canvas, any live `ChartView` worker with its column copies, and all listeners. Likely the mechanism behind §2.4's "~296 listeners/tab" and H6 multiplying across tabs. | ≈ 5–15 MB per hidden tab that shows a result or chart (canvases ≈ 3.5 MB each at 1400×400, DPR 1.25), growing with tab count. | Render the results panel (at least `ResultGrid` and `ChartView`) only while `visible`. Scroll and selection already survive in the `gridViews` WeakMap (`ResultGrid.tsx:30`). Measure renderer private bytes with 10 result tabs before and after. |
| **N-S1** | **Medium** | Sidecar (T-SQL) | `Querithm.Intelligence.TSql/Completion/StatementParser.cs:21-31, 104-130`, `TSqlLanguageService.cs:17-21` | Static `ParseCache` holds up to 4,096 entries / 512K chars of statement text **with full ScriptDom trees**; its own comment says a tree "holds tens of times its text". Stale entries are removed only inside `Add` when a newcomer doesn't fit. `TSqlLanguageService.Forget` calls only `TSqlParsing` and `DocModel`, so `lang.forget` never reaches it. | ≈ 10–30+ MiB of trees held indefinitely after all T-SQL tabs close. | Add a tree-aware budget, sweep on `Forget` or idle, or `Clear()` when the last T-SQL doc is forgotten. |
| **N-S2** | **Medium** | Sidecar (T-SQL) | `TSqlLanguageService.cs:13`, `Formatting.cs:48`, `ExecutionService.cs:282, 316`, `DebugService.cs:22` | Every SQL Server query run, `lang.classify` and `lang.format` calls `TSqlParsing.Parse(text)` with **no docId**. Each stores a full tree in `ByHash` that no `ByDoc` links to, so no `Forget` can remove it. Running a selection creates a new text, and a new entry, each time. | Up to 16 full trees (≈ 24 MiB each for a 10k-line script) of already-run scripts until the LRU pushes them out. A separate cause from the C2 edit orphans. | Don't cache docId-less parses beyond the one-shot "editor parsed, then run" reuse, or put them under the shared byte budget proposed in C2. |
| **N-S3** | **Low-Med** | Sidecar (T-SQL) | `Core/.../ObjectService.cs:305-309, 323-327` (LanguageService), `TSqlLanguageService.cs:29, 49` | `DiagnosticsAsync`/`FoldingAsync` are plain `Task.Run` with no token. They skip `Latest`, and the `_forgotten` re-forget covers only completion and signature help. A diagnostics call still running when `lang.forget` arrives re-inserts `ByDoc[docId]` after the forget. Overlapping requests are never cancelled, and each allocates its own full parse plus `Parallel.For` across all cores. | An orphaned tree per closed tab (bounded by the LRU of 16); peak memory × requests in flight. | Route diagnostics and folding through `Latest` (or check `_forgotten`) and pass the request token. Also needed for the §4 "No Unbounded Waits" rule. |
| **N-S4** | **Low** | Sidecar (T-SQL) | `TSqlLanguageService.cs:27, 49` | For text ≥ 100k chars, diagnostics use the chunked path, but folding still builds and caches a **whole-document** tree. | Chunk cache and full tree resident together. | Fold from tokens for large text. |
| **N-S5** | **Medium** | Sidecar (Import) | `Import/ImportService.cs:69-70`, `FileInspector.cs:8, 147` | `Inspection.Preview` (up to `MaxPreviewChars` = 16M chars ≈ 32 MiB) is used once by `StaticResultAsync` (`:70`), then kept in `_inspections` for up to 2 h (`Keep`) or until the run. Pruning happens only inside `Get()`. | Up to 32 MiB per abandoned import wizard. | Store `ins with { Preview = [] }` after streaming it, and prune on insert. |
| **N-S6** | **Medium** | Sidecar (Compare) | `Compare/DataCompareService.cs:518-590` | `SyncSql` builds the whole INSERT/UPDATE/DELETE script for up to 64 MB of kept diffs in one `StringBuilder`, then returns it as one JSON-RPC string. | Transient ≈ 3× script size (builder chunks, `ToString`, UTF-8 JSON) on the LOH; likely 100+ MB at the cap. Then held again in the webview editor. | Cap script size with a clear user-facing reason, or write it to `<appDataDir>/querithm` and return a token. |
| **N-S7** | **Low** | Sidecar (Compare) | `Compare/SchemaCompareService.cs:210` | `ExportModel` serialises the whole model to a `string`, which is JSON-escaped again inside the RPC result. | Double copy of a model up to 64 MB. | Stream to a file in `<appDataDir>/querithm`, or return UTF-8 bytes. |
| **N-S8** | **Medium** | Sidecar (Arrow) | `Execution/ArrowEncoder.cs:546-552, 586-594` | Once `TruncatedCellStore` is full, `TryAdd` fails, but the encoders still buffer each later truncated cell up to 32 MB (text: 32M chars) and copy it (`if (sb.Length < TruncatedCellStore.BudgetBytes / 2) sb.Append(...)`). | The main LOH driver for LOB-heavy results, larger than the `byte[81920]` blamed in C1. | Expose the remaining budget; when there is no room, drain or skip the stream without appending. |
| **N-R1** | **Medium** | Rust | `src-tauri/src/sidecar.rs:587-591, 192` | Every sidecar notification goes through `app.emit`, i.e. a JavaScript string evaluated in WebView2 (`ExecuteScript`, UTF-16). This includes multi-MB ones: `query.plan` carries the parsed `Plan` **and** the raw XML (`ExecutionService.cs:410, 775`), plus `trace.event`, `query.messages` (≤ 20,000 messages) and `monitor.snapshot`. | One multi-MB plan exists at once as the stdout String, the `Value` DOM, cloned params, the JSON string, a UTF-16 copy in the browser process and the script source in the renderer: ≈ 5–7× the payload, transient. | Send large payloads by id (the webview fetches them through `rpc`) or a `tauri::ipc::Channel`. At minimum, move `params` out of `msg` instead of cloning. |
| **N-R2** | **Medium** | Rust (Windows) | `src-tauri/tauri.conf.json` `app.windows[0]`, `main.rs` | No WebView2 memory tuning: only wry's default `--disable-features=msWebOOUI,msPdfOOUI,msSmartScreenProtection` (confirmed from the live command line), and no `MemoryUsageTargetLevel`. WebView2 is ≈ 235 of the 268 MB private idle total; the GPU process alone is ≈ 90 MB. | Idle and minimized footprint. | On minimize or hide, `with_webview` → `ICoreWebView2_19::SetMemoryUsageTargetLevel(LOW)`, and back to NORMAL on restore. This needs `webview2-com`/`windows` as Windows-only direct dependencies (both already in `Cargo.lock`, so no new crates, but they need a §2 row). **Do not** add `--js-flags=--max-old-space-size`: it turns memory pressure into renderer crashes, and Arrow ArrayBuffers live outside V8 old space anyway. If `additionalBrowserArgs` is ever set, repeat wry's three disabled features, because the setting replaces them. Measure the GPU process before changing GPU flags. |
| **N-W2** | **Low** | WebView | `src/editor/providers.ts:717, 1038-1043` | Every tab switch calls `scheduleDiagnostics`, which builds the full `getValue()` string and JSON request, and the sidecar parses again, even when that model version was already diagnosed. Root cause of the M15 storm and a feeder of N-S3 overlap. | Transient multi-MB strings per switch on both sides. | Keep a `lastDiagnosed` map (model URI → version id) and skip when it matches. |
| **N-W3** | **Low** | WebView | `src/store/closedTabs.ts:27-38` | The first entry is always kept even if larger than the cap (`if (out.length && size > MAX_CLOSED_CHARS) break;`), so one huge closed script is kept whole. The cap also counts UTF-16 chars, so it can be ≈ 16 MB for non-Latin text. | One closed script of any size. | Cap the size of a single entry; keep a truncated preview plus a pointer to the autosave file instead. |
| **N-R3** | **Low** | Rust | `src-tauri/src/sidecar.rs:601` | `BufReader::new(stderr).lines()` buffers until it finds a newline, so native output with no newline grows one String without bound (and feeds M10). | Rare; unbounded in theory. | Read into a bounded buffer and cut at `MAX_LINE * 6` before scrubbing. |
| **N-R4** | **Low** | Rust | `src-tauri/src/ipc.rs:336` | `frame.resize(.., 0)` zero-fills the whole payload even for discarded runs. | CPU and page touching, not retention. | Fold into the H13 "check discarded before allocating" change. |
| **N-misc** | Trivial | WebView / dev | `src/app/TabList.tsx:29` (`sqlCache` never pruned on close); `src/store/diag.ts:52-60` (`orphans` keys for debug ids that never attach); `scripts/dev-bridge.mjs:147` (`Buffer.concat` per chunk, quadratic, dev only) | — | — | Prune on tab close / TTL. |

**Re-verified clean in this pass:**
- **Rust shell:**
  - Data frames reach the webview as raw `tauri::ipc::Response` bytes (no base64 or JSON).
  - No `unbounded_channel`; the only queue is `sync_channel(1024)`.
  - devtools are off in release (`tauri features = []`).
  - `Relay::clear` replaces the whole struct.
- **WebView:**
  - Standalone diff and preview editors dispose their models (`Dialogs.tsx:558-566, 769-781`, `GridDialogs.tsx`, `SchemaCompareTab.tsx`, `RenameDialog.tsx`).
  - Notebook cell models are disposed (`runtime.ts:113, 133, 349`).
  - Monaco 0.52.2's `editor.worker` stops syncing a model after 60 s unused and ends itself after 5 min idle.
  - Every component `setInterval` is cleared; every object URL is revoked.
- **Sidecar:**
  - No full result buffering (no `ExecuteReader` → `List<object[]>`).
  - `SqlServerProvider.SubscribeMessages`/`ChangeDatabaseAsync` unsubscribe.
  - `_settled`, `_resolvedNames`, PG `_pssTexts`, `_terminated`, `BackgroundBuild.Running`, `DocumentScan<T>` and the rules caches are bounded or pruned.

### 8.4 Revised priority for the "> 700 MB" symptom (Windows first)

Ordered by likely contribution on the owner's platform, not by the §3 IDs:

1. **C1 config only**: `System.GC.ConserveMemory` in `Querithm.Host.csproj`. One line, measured −80 % post-close sidecar retention on Linux; re-measure on Windows (private bytes) against §14 #5/#11.
2. **N-W1**: unmount results and charts in hidden tabs. Likely the largest WebView2 multiplier with many tabs.
3. **H1 + H2**: a global Arrow byte budget across tabs and notebook cells (matters most for users who raised `maxRows`).
4. **C2 + N-S1 + N-S2 + N-S3**: make `lang.forget` actually release T-SQL trees, the statement cache and the chunk cache; stop caching docId-less parses.
5. **N-S8 + C1 encoder parts**: stop LOB buffering once the cell store is full; reuse the `ToIpc` stream per encoder.
6. **N-R2**: WebView2 `MemoryUsageTargetLevel` on minimize.
7. **H6 (reworked)**, **N-S5**, **N-S6**, **H3 (warm the opened engine only)**, then the rest.

**Rejected or changed fixes** (do not implement as written in §3/§5):
- M8 `LogScrubber` LRU (breaks §13).
- M7 MySQL cert dispose (breaks TLS validation).
- M15 dropping `plans[].raw` (breaks the raw plan viewer).
- H6 "terminate worker on complete" (re-sends all batches on every resize).
- C1 `[ThreadStatic]` stream (unsafe across `await`).
- H5 `manualChunks` change alone (moves bytes, saves nothing).
- C2 `GCCollectionMode.Optimized` (may not collect).
- M12 SQLite `lower()` pre-filter (ASCII-only case folding).

**Gaps in this pass:** nothing was benchmarked or re-measured apart from the one read-only Windows `Get-Process` sample. N-W1, N-S1 and N-R1 impact figures are code-based estimates. Next step: capture WebView2 renderer and GPU private bytes plus sidecar private bytes on Windows across the §6.1 scenarios, with 10–30 tabs.

### 8.5 Fix status (2026-11-29, uncommitted on `dev`)

**Fixed, each with a regression test:**
- Sidecar:
  - C1: `System.GC.ConserveMemory=7`; `ToIpc` reuses one stream per encoder; `TextEncoder` borrows its buffer only for large values.
  - C2, M6 remainder.
  - H3: warm-up runs only for the opened engine, once per engine, and forgets `__warmup`.
  - H8: a finished run lets go of its text, parameters and rechecks.
  - H9: shared snapshots capped at 16; merged views cleared on invalidate.
  - H10: CTS disposed per job; `TextStore` keeps a fingerprint, not raw SQL; a self-stopped monitor is removed.
  - H11: 15-minute idle eviction for compares; tab close drops data compares; import keeps ≤ 4 inspections.
  - H12: DuckDB `memory_limit` = RAM/8, clamped 256 MiB–2 GiB; entry removed on last close.
  - M7: Oracle certificates only.
  - M8: everything except the `LogScrubber` part.
  - M12: ASCII-only SQLite pre-filter; non-ASCII needles keep the old path.
  - L5.
  - N-S1 to N-S6, N-S8.
- WebView:
  - N-W1: hidden tabs park their grids and charts.
  - H1/H2: 512 MiB result budget, never releasing the active tab, a running run, a shown, pinned or compared run, or a run with unsaved grid edits. Notebook cells mount near the viewport only.
  - H6: chart worker drops its columns after 30 s idle.
  - M2, M4, M5.
  - M15: diagnostics skip an already-checked version; `sql` stored as a fingerprint; no extra `.slice()`.
  - H7, L1–L3.
  - N-W2, N-W3, N-misc.
- Rust:
  - H13 + N-R4: dropped frames skipped through an 8 KiB buffer.
  - H14 + N-R1: values moved, not cloned.
  - M14, H15.
  - M10 + N-R3: input bounded before scrubbing; a secret across the cut never shows.
  - M9: reaped on kill; Windows job handle closed.
  - L4: files and keyring.

**Not done:**
- Rejected (§8.4): `LogScrubber` LRU, MySQL certificate dispose, dropping `plans[].raw`, terminating the chart worker, `[ThreadStatic]` stream.
- Deferred:
  - M1: frame header protocol change across three layers; Low.
  - M3: streaming export, transient only.
  - M13: leak unverified.
  - N-S7: needs a contract change.
  - H4 and M11: Linux only; no local Rust toolchain.
  - N-R2: WebView2 `MemoryUsageTargetLevel`; needs new direct Windows dependencies and COM code.
  - H5: Monaco contributions can't be verified in jsdom.
  - L4 grants.
  - `LocalStore` / SQLite `cache_size`.
  - Global `TruncatedCellStore` cap.

**Verified in this session:**
- `pnpm typecheck` clean.
- Vitest: 268 files / 7,391 tests passed.
- `dotnet test sidecar`: 5,828 passed, 0 failed, 403 skipped (Docker-gated).
- `gen:contract` unchanged.

**Not run:**
- Rust compile/tests: no local toolchain; CI only.
- `QUERITHM_IT=1` integration and `smoke-ui.mjs`: Docker fixture down, port 14333 held by another project.
- `pnpm bench`: needs the SQL Server fixture.

**Memory not re-measured yet.** The next step is a before/after Windows private-bytes run of §6.1 scenarios.

### 8.6 Fix status (2026-12-07, on `dev`)

**Fixed, each with a test:**
- Global `TruncatedCellStore` cap: all runs share 256 MB (`TruncatedCellBudget`). A run that needs room lets go of the full
  values of the run used least recently, never its own. The cell viewer then says the full value is no longer available.
- `LocalStore`: the in-memory store behind sessions' own views gives a forgotten view's pages back (incremental vacuum).
  Measured in the test: 2,000 tables of 10 columns, 37 → 531 pages, and 531 after the forget without the vacuum. `store.db`
  is unchanged: each pooled connection's page cache is already bounded by SQLite's default (2,000 KiB).
- M3, webview part: the export worker lets go of each input batch once it is written.
- H5: Monaco contributions are imported one by one, without the 16 that need a provider Querithm never registers.
  Startup JS is 119.9 kB smaller (gzip 30.4 kB). The webview's memory effect is not measured.

**Still open:** listed in [OPEN-ITEMS.md](../OPEN-ITEMS.md) under "Memory (audit 2026-11-27)". That covers M1, N-R2, H4,
M11, N-S7 and the rest of M3 (both need the shell to write the file), M13, the L4 grants and the Windows re-measure.

### 8.7 Fix status (2026-12-07, second pass, on `dev`)

**Measured on Windows** (`scripts/bench/memory-scenarios.mjs`, §14 row `2mem`). The built webview runs in headless Chrome
as a stand-in for WebView2, through the dev bridge and the Release sidecar, against SQL Server with SalesDB. The steps are
the same on both builds: 0.1.7 is a worktree of its tag, and "now" is `d75ca1c` plus this pass. Private bytes in MB, after
two page collections and a 2.5 s pause. Two runs of each build; the ranges cover both.

| Step | 0.1.7 renderer | now renderer | 0.1.7 sidecar | now sidecar | now ArrayBuffers |
|---|---|---|---|---|---|
| S1 idle, editor ready | 104.2–104.4 | 102.8–106.9 | 17.6 | 18.4–19.3 | 5.8 |
| S3a 30 tabs of editor work | — | 188.8 | 302–364 | 268–387 | 9.3 |
| S3b+15s, 29 tabs closed, 15 s later | — | 137.9 | 89.5 | 28.0–28.1 | 5.8 |
| S4–S5 big results and a chart | 716–722 (peak) | 710–718 (peak) | 94–131 | 35–52 | up to 561 |
| S6 every tab closed | 272.5–272.8 | 144.9–146.8 | — | 44.8 | 5.5 (0.1.7: 128.7) |

- After every tab is closed, the renderer gives back about 127 MB more than 0.1.7 did (Arrow buffers were kept alive).
  The sidecar settles at about 28 MB after closing editor tabs, against 89.5 MB on 0.1.7.
- Peaks with big results are the same: the rows on screen are the data the user asked for.
- `System.GC.ConserveMemory=7` against 0: sidecar 28.0 vs 31.5 MB after closing tabs, 35–49 vs 50–54 MB after results.
  The renderer at S6 was 145 vs 149.5 MB.
- H5 (the smaller Monaco bundle): no difference at idle that the noise between runs (about 3 MB) would show.
- The GPU process (92–172 MB) moves from run to run and did not change between builds.

**M13 checked, no leak.** A `dotnet-gcdump` after 1 and after 50 Script-as calls on SQL Server (SMO) and on Oracle each
shows exactly one `ServerConnection`, `SqlConnection`, `OracleConnection` and `OracleConnectionImpl`. No fix needed.

**Fixed in this pass, each with a test:**
- M1: the webview frame envelope is 8 bytes (`[kind][result index u16][5 zero bytes]`), and so is the dev bridge's reply
  prefix. Arrow payloads now start 8-byte aligned and are read in place, without a copy (§5, §16 row).
- M3: result exports (CSV, TSV, JSON, SQL, Markdown, XLSX) come from the worker a part at a time. They are appended to
  the picked file in writes of up to 4 MiB, so no layer holds the whole file. A failed write leaves the file empty and
  says so.
- N-S7: the schema model export is written by the sidecar into its exports folder. The webview reads it in 1 MiB parts
  through `export.readChunk` (contract 1.25.0) and appends them to the picked file. The webview's read permission on the
  exports folder is gone (§13.6, §16 row).
- The shared full-value budget lets go of a finished run before one still streaming.
- The in-memory store's vacuum gives up after 1 s instead of 30 s while another connection writes.
- L4 remainder (Rust, not compiled here): unbound grants are pruned at load and capped at 32. A profile keeps one
  grant. A profile saved without a file drops its grant.
- N-R2, H4, M11 (Rust, not compiled here): WebView2 memory target LOW while minimized or hidden; glibc arenas and Tokio
  workers capped on Linux; the WebKitGTK document-viewer cache model.
- Found on the way: `.gitignore`'s `*.sqlite` / `*.duckdb` matched the provider folders (case-insensitive git), so two
  source files of those providers were never committed. The folders are now excluded from those patterns.

**Still open:** in [OPEN-ITEMS.md](../OPEN-ITEMS.md) under "Memory (audit 2026-11-27)". That covers the Rust fixes
waiting for CI and a measurement in the real app, the real WebView2 app and Linux measurements, and the truncated-cell
lock.
