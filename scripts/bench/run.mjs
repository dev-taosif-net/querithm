#!/usr/bin/env node
// Benchmark harness (§14). Engine metrics drive the sidecar over its RPC; UI metrics drive the webview through
// window.__bench (dev bridge + headless Chrome here; QUERITHM_BENCH=1 exposes the same hook in the Tauri app).
// Results: bench/results/<date>-<os>.json, compared with the previous run; a regression > 20 % fails.
//
//   pnpm bench                 # engine + ui (needs the docker fixture: scripts/bench/gen-schema.mjs --apply)
//   pnpm bench -- --engine     # engine metrics only
//   pnpm bench -- --ui         # ui metrics only
//   pnpm bench -- --sqlite     # SQLite per-engine metrics only (temp-dir files, no Docker)
//   pnpm bench -- --mysql      # MySQL per-engine metrics only (the mysql84 fixture)
//   pnpm bench -- --duckdb     # DuckDB per-engine metrics only (temp-dir files, no Docker)
//   pnpm bench -- --oracle     # Oracle per-engine metrics only (the oracle fixture, --profile oracle), and 3 / 4 on Oracle
//   pnpm bench -- --tidb       # TiDB per-engine metrics only (the tidb fixture, --profile tidb)
//   pnpm bench -- --cockroach  # CockroachDB per-engine metrics only (Phase D6; the fixture's --profile cockroach)
//   pnpm bench -- --clickhouse # ClickHouse per-engine metrics only (the clickhouse fixture, --profile clickhouse)
//   pnpm bench -- --no-cassandra  # everything but Cassandra (its nodes are not up)
//   pnpm bench -- --cassandra  # Cassandra per-engine metrics only (Phase D8; the fixture's 4.1 and 5.0 nodes, --profile cassandra)
//   pnpm bench -- --tier1      # tier-1 completion metrics only (4b: the completion engine under node, no Docker, no sidecar)
//   pnpm bench -- --completion # completion accuracy, keys saved and latency on the corpus of scripts/bench/completion (#43: no Docker, no sidecar)
//   pnpm bench -- --completion --update-baseline   # … and make this run the committed baseline (bench/completion-baseline.json)
//   pnpm bench -- --editor-ui  # quick-diff typing and the compare dialog (3qd, 45compare: no Docker, a sidecar of its own)
//   pnpm bench -- --app <bin>  # also measure the bundled app (cold start, RSS, orphan check) — Linux/macOS
import { spawn, spawnSync, execFileSync } from "node:child_process";
import { randomBytes } from "node:crypto";
import { existsSync, mkdirSync, readdirSync, readFileSync, rmSync, statSync, writeFileSync, mkdtempSync } from "node:fs";
import os from "node:os";
import path from "node:path";
import readline from "node:readline";
import { createRequire } from "node:module";
import { fileURLToPath, pathToFileURL } from "node:url";
import { bigPlpgsql, bigPlsqlTier2, bigProc, bigResultQuery } from "./gen-schema.mjs";
import { fixturePassword } from "../fixture/fixture-secrets.mjs";
import { completionResults, holdoutOfRun, runCompletionBench } from "./completion.mjs";
import { BASELINE, HOLDOUT, UPDATE, baselineOf, benchHash, compareHoldout, compareWithBaseline, holdoutOf, readBaseline, readHoldoutFile, writeBaseline, writeHoldoutFile } from "./completion/baseline.mjs";
import { authorityFile, connectToSidecar, latencyRelay, removeFolders, removeWhenGone, rpcClient } from "./harness.mjs";
import { findRegressions } from "./regression.mjs";

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..", "..");
const args = process.argv.slice(2);
const only = args.includes("--engine") ? "engine" : args.includes("--ui") ? "ui" : args.includes("--editor-ui") ? "editorui" : args.includes("--sqlite") ? "sqlite" : args.includes("--mysql") ? "mysql" : args.includes("--duckdb") ? "duckdb" : args.includes("--oracle") ? "oracle" : args.includes("--tidb") ? "tidb" : args.includes("--cockroach") ? "cockroach" : args.includes("--clickhouse") ? "clickhouse" : args.includes("--cassandra") ? "cassandra" : args.includes("--tier1") ? "tier1" : args.includes("--completion") ? "completion" : "all";
const appBin = args.includes("--app") ? args[args.indexOf("--app") + 1] : null;
/** For a machine where Cassandra's nodes are not up: CI measures it in a job of its own. */
const withoutCassandra = args.includes("--no-cassandra");
const RUNS = 5;

const MSSQL = { host: process.env.QUERITHM_IT_MSSQL_HOST || "localhost", port: Number(process.env.QUERITHM_IT_MSSQL_PORT || 14333), user: "sa", password: fixturePassword("mssql"), db: "SalesDB" };
const PG = { host: process.env.QUERITHM_IT_PG_HOST || "localhost", port: 54329, user: "postgres", password: fixturePassword("pg"), db: "postgres" };
const MYSQL = { host: "127.0.0.1", port: 33084, user: "root", password: fixturePassword("mysql"), db: "q_bench" };
// Phase D7: the TiDB 8.5 single server (unistore).
const TIDB = { host: "127.0.0.1", port: 14000, user: "root", password: fixturePassword("tidb"), db: "q_bench" };
// Phase D4: Oracle Free's least-privileged app user over plain TCP (the fixture's TCPS certificate is self-signed).
const CLICKHOUSE = { host: "127.0.0.1", port: 18123, user: "querithm", password: fixturePassword("clickhouse"), db: "querithm" };
// Phase D8: the fixture's Cassandra 4.1 in plain text for the numbers, and 5.0, which takes TLS only, for one of them.
const CASSANDRA = { host: "127.0.0.1", port: 19043, tlsPort: 19042, user: "querithm", password: () => fixturePassword("cassandra") };
const ORACLE = { host: "127.0.0.1", port: 15210, user: "querithm_app", password: fixturePassword("oracle"), service: "FREEPDB1" };
// Phase D6: CockroachDB's single secure node (TLS Require), the fixture's admin test user. Read only when --cockroach runs.
const COCKROACH = { host: "127.0.0.1", port: 26258, user: "querithm", password: () => fixturePassword("cockroach"), db: "querithm" };

// metric id → [name, unit, target, compare] ; compare: "le" (value must be ≤ target)
const TARGETS = {
  1: ["Cold start to interactive editor", "ms", 1500],
  2: ["Idle RSS after start, no connections", "MB", 180],
  3: ["Typing latency in the 12k-line proc (p95)", "ms", 16],
  4: ["Tier-1 completion latency (p95)", "ms", 5],
  5: ["Tier-2 completion latency, 12k-line proc (p95)", "ms", 150],
  6: ["Full parse of 12k-line proc", "ms", 100],
  7: ["Tab switch between connected sessions (p95)", "ms", 50],
  "7b": ["Tab switch 1 ↔ 30 with 30 tabs open (p95)", "ms", 50],
  // App Themes (docs/app-themes): a theme card's setting change → the frame showing the theme rendered, all nine in turn.
  "39switch": ["App Theme switch with 30 tabs open: theme card → frame rendered (p95)", "ms", 50],
  // Fonts (ARCHITECTURE §14 row 42): a font setting change → the frame showing the new editor and grid fonts, after
  // the font has loaded (the first load of each font is reported apart). "42long": long tasks (> 50 ms) while switching.
  42: ["Font switch with 30 tabs, the 12k-line proc in front and a 1M-row grid: setting → frame rendered (p95, font loaded)", "ms", 100],
  "42long": ["Font switch: long tasks over 50 ms while switching", "tasks", 0],
  8: ["DB switch, SQL Server, existing connection (overhead over one roundtrip)", "ms", 20],
  9: ["Metadata snapshot load from SQLite", "ms", 80],
  10: ["Incremental refresh with 10 changed objects", "ms", 2000],
  11: ["1M-row result: time to first batch painted (minus server time)", "ms", 300],
  "11cold": ["Execute → first batch on a cold pool connection (SELECT 1, median, slower engine)", "ms", 300],
  12: ["1M-row result: scroll frame time (p95)", "ms", 16],
  13: ["1M-row result: peak webview memory delta", "MB", 600],
  14: ["Frames > 32 ms with 5 concurrent 60 s queries", "frames", 0],
  15: ["Cancel latency", "ms", 500],
  16: ["Sidecar processes alive 5 s after killing the app", "count", 0],
  17: ["Installer size (largest package but the AppImage)", "MB", 120],
  // Owner decision 2026-10-31 (§16): the AppImage carries WebKitGTK, JavaScriptCore and ICU, which the other packages take from the OS.
  "17.appimage": ["Installer size, Linux AppImage", "MB", 150],
  18: ["ERD 2-hop neighbourhood on the fixture: subgraph + layout", "ms", 30],
  19: ["ERD whole-schema compact layout (web worker)", "ms", 1000],
  20: ["Grid edits: DML preview for 100 staged cells (roundtrip)", "ms", 15],
  21: ["Schema compare of the fixture database with itself, slowest engine", "ms", 2000],
  22: ["Data compare 100k × 10, 1k differences, slowest engine (incl. server time)", "ms", 1500],
  23: ["Import 100k × 10 CSV, slowest engine (SQL Server / PostgreSQL)", "ms", 2000],
  24: ["Find usages of a column all ~550 cached modules mention + 5 open tabs (p50, SQL Server)", "ms", 120],
  27: ["Tier-2 completion latency, PostgreSQL, 10k-line PL/pgSQL function (p95)", "ms", 150],
  // Activity monitor (Phase B): the webview half of metric 28; the server/sidecar halves and 29–32 are measured by
  // DOTNET_gcServer=0 QUERITHM_BENCH_MONITOR=1 dotnet test sidecar --filter MonitorBench (bench/results/<date>-monitor-<os>.json).
  "28ui": ["Activity snapshot, 500 sessions: parse + apply + cell damage in the webview (p95)", "ms", 16],
  "28first": ["Activity first snapshot, 500 sessions with texts: parse + apply in the webview", "ms", 50],
  "30list": ["Deadlock history: first paint of the 200-event list after the events arrive", "ms", 100],
  "30graph": ["Deadlock history: graph render of a 10-process deadlock (median of 10)", "ms", 50],
  // Object Explorer on a synthetic database of 25,000 objects (20,000 tables in one schema), through the mounted tree.
  "33expand": ["Explorer: expand a 20,000-table folder → painted (median)", "ms", 50],
  "33scroll": ["Explorer: scroll frame time through 20,000 tables (p95; renders once per 16 rows)", "ms", 16],
  "33patch": ["Explorer: metadata patch to another database while 20,000 rows are expanded → painted (median)", "ms", 33],
  "33search": ["Explorer: search keystroke over 25,000 objects (p95, warm)", "ms", 16],
  "33group": ["Explorer: group a 25,000-object database by schema → painted (median)", "ms", 50],
  "33collapse": ["Explorer: Collapse all with a 20,000-table folder open → painted (median)", "ms", 33],
  // Result charts (Phase C1): a 1M-row result as a line chart with two series, aggregated in the chart worker.
  34: ["Chart 1M-row result, line with 2 series: Chart toggle → first paint (median)", "ms", 500],
  "34frames": ["Chart toggle on a 1M-row result: frames longer than 32 ms", "frames", 0],
  // Results layouts (2026-11-14): a run of 500 result sets (20 rows × 10 columns each) in the Stacked layout.
  "37switch": ["Results layout: Tabs → Stacked with 500 result sets → painted (median of 3)", "ms", 100],
  "37frames": ["Results layout: scroll through 500 stacked result sets: frames longer than 32 ms", "frames", 0],
  "37mounted": ["Results layout: most grids mounted at once while scrolling 500 stacked result sets", "grids", 8],
  "37memory": ["Results layout: JS heap with 500 stacked result sets minus the same run in Tabs", "MB", 60],
  // Result set chips (chips overflow S4, 2026-12-22): the same 500-set run in Tabs, its chip strip (ledgerStrip.ts).
  "37ledger": ["Result set chips, 500 in Tabs: one measure pass of the chip strip (p95; strip resized 20 times, scrolled end to end)", "ms", 2],
  "37ledgerend": ["Result set chips, 500 in Tabs: End on the first chip → the last one shown, that frame painted (median of 7)", "ms", 16.7],
  "37ledgerscroll": ["Result set chips, 500 in Tabs: the strip scrolled end to end 400 px per frame: frames longer than 32 ms", "frames", 0],
  "37ledgerlong": ["Result set chips, 500 in Tabs: long tasks (> 50 ms) while 50 batches stream into the run", "tasks", 0],
  // Performance stress 2026-11-30. P2: the row limit stops a plain query on the server instead of the driver reading
  // the rest (SQL Server 3.0 s against 0.4 s by TOP before: +2.6 s; PostgreSQL reads on by decision, §16). P4: the engine
  // gives back what editor work took once it is quiet (+126 MB before, 60 s after the same work).
  // Defined 2026-11-30 as a time ratio; changed 2026-12-01 to extra time: MySQL's stop opens a side connection for KILL
  // QUERY (a fixed ~150 ms), which against a 132 ms LIMIT baseline read 2.19× although nothing past the limit was read.
  "11cap": ["Row limit: a 1M-row result capped at 50,000 rows, extra time over the same rows by TOP / LIMIT (the more of SQL Server and MySQL; each must report the stop; PostgreSQL reads on by design, §16)", "ms", 500],
  // P3 (2026-12-01): the budget released hidden tabs' results but a grid's handle kept each one alive (2.26 GB for six
  // 1M-row tabs, five "released"); measured where it is held, not by the budget's own count.
  "13budget": ["Result budget: ArrayBuffer memory the webview holds after 4 more tabs each showed, then hid, a 1M × 40 synthetic result (512 MB budget)", "MB", 512],
  "2b": ["Engine memory 25 s after editor work (15 rounds of diagnostics, folding and completion on the 12k-line proc, then lang.forget) minus the settled engine before it", "MB", 30],
  // P1: the run's end draws its summary; frames are counted until 2 s after query.done, not just until it.
  "36after": ["Message flood in a tab with STATISTICS TIME (100k-iteration loop): frames longer than 100 ms from the run's start to 2 s after its end", "frames", 0],
  "36dom": ["Message flood in a tab with STATISTICS TIME (100k-iteration loop): DOM elements in its Messages view 2 s after the run ended", "elements", 5000],
  // Server-message floods (M13): one run's 100,000 PRINT (SQL Server) / RAISE NOTICE (PostgreSQL) messages, which the
  // sidecar coalesces into query.messages batches (the first 20,000 forwarded, then one "not shown" line).
  36: ["Message flood: 100k PRINT / RAISE NOTICE in one run → query.done (slower engine, median of 3, server time included)", "ms", 5000],
  "36notify": ["Message flood: notifications the sidecar sends for one 100k-message run (most of either engine)", "notifications", 300],
  "36frames": ["Message flood in a tab (100k PRINT, Messages open): frames longer than 32 ms until the run ends", "frames", 0],
  // Phase D per-engine metric ids (§14 "Cross-cutting per engine"): SQLite on a temp-dir file, no Docker.
  "11cold.sqlite": ["SQLite: execute → first batch on a new tab's own connection (open + hardening + SELECT 1, median)", "ms", 300],
  "15.sqlite": ["SQLite: cancel latency (sqlite3_interrupt)", "ms", 500],
  "15busy.sqlite": ["SQLite: cancel latency with twice as many long queries as CPUs (slowest of 5)", "ms", 500],
  "9.sqlite": ["SQLite: metadata snapshot load from SQLite (600 tables, 150 views, 200 triggers)", "ms", 80],
  "10.sqlite": ["SQLite: incremental refresh with 10 changed objects", "ms", 2000],
  "5.sqlite": ["SQLite: tier-2 completion latency, 10k-line script on the 600-table fixture (p95)", "ms", 150],
  "20.sqlite": ["SQLite: grid edits, DML preview for 100 staged cells", "ms", 15],
  "23.sqlite": ["SQLite: import 100k × 10 CSV into a new table (median of 3)", "ms", 2000],
  "21.sqlite": ["SQLite: schema compare of the fixture file with itself on two tabs (600 tables, 150 views, 200 triggers)", "ms", 2000],
  "22.sqlite": ["SQLite: data compare 100k × 10 against a copy with 1,000 changed rows (two tabs on one file)", "ms", 1500],
  "22b.sqlite": ["SQLite: data compare 100k × 10 keyed on a text column no index serves (key proven by its rows, sorted twice)", "ms", 3000],
  // Completion Phase 2 slice 1b: find usages on the 600-table fixture (150 views, 200 triggers), as #24.oracle.
  "24.sqlite": ["SQLite: find usages of a column a view and a trigger read + 5 open tabs (definitions cached)", "ms", 120],
  // Phase D2: MySQL 8.4 (the fixture's mysql84, TLS required), hidden behind the dev setting like SQLite.
  // Phase D7: TiDB 8.5, the fixture's single server (unistore, TLS required).
  "11cold.tidb": ["TiDB: execute → first batch on a cold pool connection (TCP, TLS, login, CONNECTION_ID read, SELECT 1, median)", "ms", 300],
  "8.tidb": ["TiDB: database switch on an existing connection (COM_INIT_DB, median)", "ms", 20],
  "15.tidb": ["TiDB: cancel latency (Querithm's KILL QUERY on a side connection)", "ms", 500],
  "9.tidb": ["TiDB: metadata snapshot load from SQLite (600 tables, 150 views)", "ms", 80],
  "10.tidb": ["TiDB: incremental refresh with 10 changed objects (TiDB's own stamp query)", "ms", 2000],
  "5.tidb": ["TiDB: tier-2 completion latency, 10k-line script on the 600-table fixture (p95)", "ms", 150],
  // Phase D4: Oracle (hidden engine), the fixture's Oracle Free.
  "11b.oracle": ["Oracle: execute → first batch on a cold pool connection (TCP, login, product + identity read, SELECT 1 FROM dual, median)", "ms", 300],
  "15.oracle": ["Oracle: cancel latency (OracleCommand.Cancel of a running SELECT)", "ms", 500],
  "9.oracle": ["Oracle: metadata snapshot load from SQLite (600 tables, 150 views, 200 triggers)", "ms", 80],
  "10.oracle": ["Oracle: incremental refresh with 10 changed objects (least-privileged user, ALL_* views)", "ms", 2000],
  // Phase D5: ClickHouse, the fixture's ClickHouse 26.8 over plain HTTP.
  "3.clickhouse": ["ClickHouse: execute → first batch of SELECT number, toString(number) FROM numbers(1000000) (median)", "ms", 1000],
  "15.clickhouse": ["ClickHouse: cancel latency (query.cancel 200 ms into a running sum over 10^11 rows → query.done cancelled; reads cut, KILL QUERY by query id)", "ms", 500],
  "9.clickhouse": ["ClickHouse: full metadata refresh of 600 tables × 15 columns", "ms", 3000],
  "9b.clickhouse": ["ClickHouse: metadata refresh after 1 of those 600 tables changed (details read for that table only)", "ms", 2000],
  // Lead review 2: the reads the monitor, the function list and every physical open add.
  "11cold.clickhouse": ["ClickHouse: execute → first batch on a new session's cold connection (open with its kill-grant probe, the identity read, SELECT 1; median)", "ms", 300],
  "9f.clickhouse": ["ClickHouse: the system.functions read (first full refresh of a small database in a new sidecar minus the second; median)", "ms", 1000],
  "16m.clickhouse": ["ClickHouse: monitor.start → first snapshot with the sessions pane read (probe, then processes, metrics and events; median)", "ms", 1000],
  // Phase D8: Cassandra 4.1.12 over plain TCP, one node on this machine; #3tls on 5.0.9 over TLS (docs/plans/cassandra.md §13).
  "3.cassandra": ["Cassandra: execute → first batch of SELECT * from the stored 1,000,000-row table (median)", "ms", 1000],
  "3tls.cassandra": ["Cassandra 5.0 over TLS (Verify full): execute → first batch of the same table (median)", "ms", 1000],
  "15.cassandra": ["Cassandra: cancel latency (query.cancel 200 ms after the first batch of that read → query.done cancelled; the socket is closed)", "ms", 500],
  "9.cassandra": ["Cassandra: full metadata refresh of 600 tables × 15 columns", "ms", 3000],
  "9b.cassandra": ["Cassandra: metadata refresh after one ALTER TABLE among those 600", "ms", 2000],
  "11cold.cassandra": ["Cassandra: execute → first batch on a new session's cold connection (TCP, sign-in, product read, one row of system.local; median)", "ms", 300],
  "5.cassandra": ["Cassandra: tier-2 completion latency, 10k-line script on the 600-table keyspace (p95)", "ms", 150],
  // The same node 10 ms away (latencyRelay), where the number of round trips decides.
  "11lat.cassandra": ["Cassandra, 10 ms away: execute → first batch of SELECT … LIMIT 100 on an open connection (median)", "ms", 100],
  "9lat.cassandra": ["Cassandra, 10 ms away: full metadata refresh of 600 tables × 15 columns (median)", "ms", 3000],
  "9lat15.cassandra": ["Cassandra, 10 ms away: full metadata refresh of 15 tables × 15 columns (median)", "ms", 1000],
  // D4 S06: the editor on an Oracle tab (oracle language, Oracle lexer rules, the app user's snapshot).
  "3.oracle": ["Oracle: typing latency in a 12k-line PL/SQL package body (p95)", "ms", 16],
  // The editor's quick-diff bars on a bound tab (§10 "Compare"); 3qd.off is the same typing on the tab unbound.
  "3qd": ["Typing latency in a 5,000-line bound procedure with quick-diff bars on (p95)", "ms", 16],
  "3qd.off": ["Typing latency in the same 5,000-line procedure, no bars (p95, reference)", "ms", 16],
  "3qdDiff": ["Quick-diff bars: 300 ms after the last key → bars set on the editor, 5,000 lines, after the tab's first diff (p95)", "ms", 400],
  "45compare": ["Compare with server dialog: open → first change shown, 5,000 lines (p95)", "ms", 400],
  "4.oracle": ["Oracle: tier-1 completion latency in a 12k-line PL/SQL package body (p95)", "ms", 5],
  // Completion audit 2026-11-25 (H9): tier 1 on a 5,000-table schema, run here so the 20 % rule covers it (perf.test
  // asserts this p95 only under QUERITHM_PERF_STRICT=1).
  "4b": ["Tier-1 completion on a 5,000-table schema (21 columns, 3,000 FKs): FROM | / FROM Tab| / JOIN |, slowest engine and statement (p95, node)", "ms", 5],
  // Completion Phase 2 slice 7: the same with 100,000 objects, the names alone (the large-schema mode).
  "4f": ["Tier-1 completion on a schema of 100,000 objects: FROM | / FROM c| / FROM cust| / JOIN | / WHERE | / sales.|, slowest engine and statement (p95, node)", "ms", 5],
  "4h": ["List rows (listRow, the table cells) for #4f's 500 items, slowest engine and statement (p95, node)", "ms", 1],
  // Completion Phase 2 slice 0 (scripts/bench/completion): a corpus of real-world queries on every engine, typed one
  // character at a time. Each value is the bad part, so that "more" is worse; the targets are Phase 2's goals (§14). Held to
  // the committed bench/completion-baseline.json, not to the last run.
  "43start": ["Completion corpus: places where a name starts and the right row is not the first", "%", 75],
  "43start5": ["Completion corpus: places where a name starts and the right row is not among the first five", "%", 45],
  "43typed": ["Completion corpus: positions inside a word where the right row is not the first", "%", 20],
  "43typed5": ["Completion corpus: positions inside a word where the right row is not among the first five", "%", 5],
  "43keys": ["Completion corpus: keys pressed per 100 characters written, accepting the right row with Tab or the arrow keys", "keys", 62],
  "43wrong": ["Completion corpus: the row for what is being typed inserts something else than the query needs (cases)", "cases", 0],
  "43tab": ["Completion corpus: positions whose top row, taken with Tab, names nothing or cannot stand there", "positions", 0],
  "43before": ["Completion corpus: a column typed before its FROM: positions where the right row is not the first", "%", 40],
  "43before5": ["Completion corpus: a column typed before its FROM: positions where the right row is not among the first five", "%", 15],
  "43foreign": ["Completion corpus: positions whose first row, taken with Tab, is a column of a table not in the query and not the right one", "positions", 90],
  "43empty": ["Completion corpus: lists asked for that have no row", "%", 2],
  "43used": ["Completion corpus, the file's earlier queries accepted before: positions inside a name where the right row is not the first", "%", 17],
  "43usedstart5": ["Completion corpus, the file's earlier queries accepted before: places where a name starts and the right row is not among the first five", "%", 35],
  "43guess": ["Completion corpus: positions in a word typed right, of the corpus or of the engine's own words, whose list guesses at a typo instead", "positions", 0],
  "43alias": ["Completion corpus: places of a whole alias typed whose first row is that alias", "positions", 0],
  "43typo": ["Completion corpus: names of the schema typed with one wrong letter that are not among the first five", "%", 5],
  // The hold-out set (completion/holdout.ts): no goal to reach, a number that must not grow; a word lost fails by itself.
  "43holdout": ["Hold-out statements: words that a list lacks at some length while they are typed or edited", "words", 8000],
  "43requests": ["Completion corpus: lang.complete requests per 1,000 typed characters (200 ms a key, nothing accepted)", "requests", 200],
  "43tier1": ["Completion corpus: tier 1 per position (p95, node, slowest engine)", "ms", 5],
  "43tier2": ["Completion corpus: tier 2 per request (p95, in process, slowest engine)", "ms", 150],
  "43tier2large": ["Tier 2 on the 5,000-table schema of #4b: FROM | / FROM Tab| / JOIN | (p95, in process, slowest engine and statement)", "ms", 150],
  "43tier2ctes": ["Tier 2 through 8 chained CTEs of 30 columns (#5c's statement; p95, in process, slowest engine)", "ms", 50],
  "5e": ["SQL Server tier 2 with 645 KB of declarations above the cursor, past the parse cache's budget (median keystroke, in process)", "ms", 300],
  // D4 S09: tier 2 on the app user's snapshot of the bench schema (600 tables × 15 columns).
  "5.oracle": ["Oracle: tier-2 completion latency, 10k-line script on the 600-table fixture (p95)", "ms", 150],
  // D4 S10: grid edit preview and import on Oracle (the #20 / #23 shapes, the app user's own schema).
  "20.oracle": ["Oracle: grid edits, DML preview for 100 staged cells", "ms", 15],
  "23.oracle": ["Oracle: import 100k × 10 CSV into a new table (array binding, median of 3)", "ms", 2000],
  "27.oracle": ["Oracle: tier-2 completion latency in a 10k-line PL/SQL package body (cursor queries, SELECT INTO, UPDATE; p95)", "ms", 150],
  // D4 S11: compare and find usages on the 600-table schema of #9.oracle / #10.oracle.
  "21.oracle": ["Oracle: schema compare of the app user's schema with itself (600 tables, 150 views, 200 triggers)", "ms", 2000],
  "22.oracle": ["Oracle: data compare 100k × 10 against a copy with 1,000 changed rows", "ms", 1500],
  "24.oracle": ["Oracle: find usages of a column a view reads + 5 open tabs (definitions cached)", "ms", 120],
  // Phase D6: CockroachDB v26.2 single node, TLS Require.
  "11b.crdb": ["CockroachDB: execute → first batch on a cold pool connection (TCP, TLS, SCRAM, product read, SELECT 1, median)", "ms", 300],
  "15.crdb": ["CockroachDB: cancel latency (CancelRequest of a running pg_sleep)", "ms", 500],
  "8.crdb": ["CockroachDB: database switch (a pooled connection of the other database, overhead over one roundtrip)", "ms", 20],
  "9.crdb": ["CockroachDB: metadata snapshot load from SQLite (600 tables, 150 views)", "ms", 80],
  "10.crdb": ["CockroachDB: incremental refresh with 10 changed objects (one fnv64a marker query)", "ms", 2000],
  "5.crdb": ["CockroachDB: tier-2 completion latency, 10k-line script on the 600-table fixture (p95)", "ms", 150],
  "20.crdb": ["CockroachDB: grid edits, DML preview for 100 staged cells (mvcc tokens read untimed)", "ms", 15],
  "23.crdb": ["CockroachDB: import 100k × 10 CSV into a new table (COPY in one transaction, median of 3)", "ms", 2000],
  "21.crdb": ["CockroachDB: schema compare of the bench database with itself (600 tables, 150 views)", "ms", 2000],
  "11cold.mysql": ["MySQL: execute → first batch on a cold pool connection (TCP, TLS, login, identity read, SELECT 1, median)", "ms", 300],
  "8.mysql": ["MySQL: database switch on an existing connection (COM_INIT_DB, median)", "ms", 20],
  "15.mysql": ["MySQL: cancel latency (KILL QUERY on a side connection)", "ms", 500],
  "9.mysql": ["MySQL: metadata snapshot load from SQLite (600 tables, 150 views, 200 triggers)", "ms", 80],
  "10.mysql": ["MySQL: incremental refresh with 10 changed objects", "ms", 2000],
  "5.mysql": ["MySQL: tier-2 completion latency, 10k-line script on the 600-table fixture (p95)", "ms", 150],
  "20.mysql": ["MySQL: grid edits, DML preview for 100 staged cells", "ms", 15],
  "21.mysql": ["MySQL: schema compare of the fixture database with itself (600 tables, 150 views, 200 triggers)", "ms", 2000],
  "22.mysql": ["MySQL: data compare 100k × 10 against a copy with 1,000 changed rows", "ms", 1500],
  "23.mysql": ["MySQL: import 100k × 10 CSV into a new table (median of 3)", "ms", 2000],
  "24.mysql": ["MySQL: find usages of a column every fixture module mentions + 5 open tabs", "ms", 120],
  // Phase D3: DuckDB on temp-dir files (no Docker).
  "11cold.duckdb": ["DuckDB: execute → first batch on a new tab's own connection (new file, open + policy + SELECT 1, median)", "ms", 300],
  "15.duckdb": ["DuckDB: cancel latency (duckdb_interrupt)", "ms", 500],
  "15busy.duckdb": ["DuckDB: cancel latency with twice as many long queries as CPUs (slowest of 5)", "ms", 500],
  "9.duckdb": ["DuckDB: metadata snapshot load from SQLite (600 tables, 150 views)", "ms", 80],
  "10.duckdb": ["DuckDB: incremental refresh with 10 changed objects", "ms", 2000],
  "23.duckdb": ["DuckDB: import 100k × 10 CSV into a new table (appender, median of 3)", "ms", 2000],
  "5.duckdb": ["DuckDB: tier-2 completion latency, 10k-line script on the 600-table fixture (p95)", "ms", 150],
  "20.duckdb": ["DuckDB: grid edits, DML preview for 100 staged cells", "ms", 15],
  "24.duckdb": ["DuckDB: find usages of a column a view reads + 5 open tabs (definitions cached)", "ms", 120],
};

const median = (a) => { const s = [...a].sort((x, y) => x - y); return s.length ? s[Math.floor((s.length - 1) / 2)] : NaN; };
const p95 = (a) => { const s = [...a].sort((x, y) => x - y); return s.length ? s[Math.min(s.length - 1, Math.ceil(s.length * 0.95) - 1)] : NaN; };
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
/** The web preview answers (a loaded machine took over the fixed 2.5 s once: every UI metric failed to connect). */
async function previewUp(port, timeoutMs = 60_000) {
  const end = Date.now() + timeoutMs;
  for (;;) {
    try {
      if ((await fetch(`http://127.0.0.1:${port}/`)).ok) return;
    } catch {
      /* not listening yet */
    }
    if (Date.now() > end) throw new Error(`the web preview on port ${port} did not answer in ${timeoutMs / 1000} s`);
    await sleep(250);
  }
}
const results = {};
const record = (id, value, extra = {}) => {
  results[id] = { metric: TARGETS[id][0], unit: TARGETS[id][1], target: TARGETS[id][2], value: Number.isFinite(value) ? Math.round(value * 100) / 100 : value, pass: value <= TARGETS[id][2], ...extra };
  console.log(`  #${id} ${TARGETS[id][0]}: ${results[id].value} ${TARGETS[id][1]} (target ≤ ${TARGETS[id][2]}) ${results[id].pass ? "PASS" : "FAIL"}`);
};

let builtSidecar = null;
function sidecarBin() {
  if (process.env.QUERITHM_SIDECAR) return process.env.QUERITHM_SIDECAR;
  // Always (incrementally) built: an existing binary can be older than the code under test, and the run would measure it.
  if (!builtSidecar) {
    const r = spawnSync("dotnet", ["build", path.join(root, "sidecar", "Querithm.Host"), "-c", "Release", "-v", "q", "--nologo"], { stdio: "inherit" });
    if (r.status !== 0) throw new Error(`sidecar Release build failed (${r.error?.message ?? "exit " + r.status})`);
    builtSidecar = path.join(root, "sidecar", "Querithm.Host", "bin", "Release", "net10.0", process.platform === "win32" ? "querithm-sidecar.exe" : "querithm-sidecar");
  }
  return builtSidecar;
}

/** Folders for the length of the run, removed at its end, also when a metric ends it early. */
const scratch = [];
process.once("exit", () => {
  for (const dir of scratch) try { rmSync(dir, { recursive: true, force: true }); } catch { /* a program still holds it */ }
});
function tempFolder(prefix) {
  scratch.push(mkdtempSync(path.join(os.tmpdir(), prefix)));
  return scratch.at(-1);
}

/**
 * Minimal sidecar client: JSON-RPC over stdio + frame counting on the data socket. `kill` stops it and then removes its data
 * folder and every folder in `folders`. Await it, in a `finally` above all: a metric that throws ends the run before anything
 * that is not awaited is done.
 */
async function startSidecar(extraEnv = {}) {
  const token = randomBytes(16).toString("hex");
  // Windows: the sidecar takes a pipe name and listens on \\.\pipe\<name> (as in dev-bridge.mjs); elsewhere a socket path.
  const tag = `qbench-${process.pid}-${Math.random().toString(36).slice(2, 6)}`;
  const sockName = process.platform === "win32" ? tag : path.join(os.tmpdir(), `${tag}.sock`);
  const sock = process.platform === "win32" ? `\\\\.\\pipe\\${tag}` : sockName;
  const dataDir = mkdtempSync(path.join(os.tmpdir(), "qbench-data-"));
  // QUERITHM_BENCH=1: the engine registers bench.* (bench.synthetic) only for a harness that asks (L10).
  const child = spawn(sidecarBin(), [], { env: { ...process.env, ...extraEnv, QUERITHM_BENCH: "1", QUERITHM_TOKEN: token, QUERITHM_SOCKET: sockName, QUERITHM_PARENT_PID: String(process.pid), QUERITHM_DATA_DIR: dataDir, QUERITHM_LOG: "warn" }, stdio: ["pipe", "pipe", "ignore"] });
  rssMb(child.pid); // Windows: starts the background working-set sampler now, so the idle reading below has samples
  const { call, until, stop, fail, ended } = rpcClient(child);
  const frames = new Map();
  const folders = [dataDir];
  const kill = () => {
    stop();
    ds?.destroy();
    child.kill();
    return removeWhenGone(child, folders);
  };
  let ds;
  try {
    ds = await connectToSidecar(child, sock);
  } catch (e) {
    await kill();
    throw e;
  }
  // A sidecar that ends takes its socket along: its exit, which says more, gets a moment to be the reason.
  const broken = (why) => setTimeout(() => fail(new Error(why)), 500).unref();
  ds.on("error", (e) => broken(`the sidecar's data socket broke: ${e.message}`));
  ds.on("close", () => broken("the sidecar closed its data socket"));
  ds.write(token + "\n");
  let buf = Buffer.alloc(0);
  ds.on("data", (c) => {
    buf = Buffer.concat([buf, c]);
    while (buf.length >= 4 && buf.length >= 4 + buf.readUInt32LE(0)) {
      const len = buf.readUInt32LE(0);
      const kind = buf[4];
      const exec = buf.subarray(5, 21).toString("hex");
      if (kind === 2) sc.onBatch?.(exec, buf.subarray(23, 4 + len));
      buf = buf.subarray(4 + len);
      const e = frames.get(exec) ?? { batches: 0, firstAt: 0, endAt: 0 };
      if (kind === 2) { e.batches++; if (!e.firstAt) e.firstAt = performance.now(); }
      if (kind === 4) e.endAt = performance.now();
      frames.set(exec, e);
    }
  });
  const sc = { child, call, until, ended, frames, dataDir, folders, kill, onBatch: null };
  return sc;
}

/** The key of a run in `frames`: the 16 bytes that its id (a ULID, 26 characters of Crockford's base 32) stands for. */
function frameKey(executionId) {
  let n = 0n;
  for (const c of executionId) n = n * 32n + BigInt("0123456789ABCDEFGHJKMNPQRSTVWXYZ".indexOf(c));
  return n.toString(16).padStart(32, "0");
}

function rssMb(pid) {
  try {
    const s = readFileSync(`/proc/${pid}/status`, "utf8");
    return Number(/VmRSS:\s+(\d+)/.exec(s)[1]) / 1024;
  } catch {
    if (process.platform === "win32") return windowsWorkingSetMb(pid);
    const out = spawnSync("ps", ["-o", "rss=", "-p", String(pid)]).stdout?.toString().trim();
    return out ? Number(out) / 1024 : NaN;
  }
}

/**
 * Windows has no /proc: one background PowerShell per process reports its working set (the counterpart of RSS) every
 * 20 ms and this returns the latest sample. Never a synchronous spawn: #22 samples memory every 20 ms inside its
 * timed section, and a blocking call there would be measured as data-compare time.
 */
const workingSets = new Map();
function windowsWorkingSetMb(pid) {
  let s = workingSets.get(pid);
  if (!s) {
    s = { mb: NaN };
    const ps = spawn("powershell", ["-NoProfile", "-Command", `while ($true) { try { (Get-Process -Id ${Number(pid)} -ErrorAction Stop).WorkingSet64 } catch { exit }; Start-Sleep -Milliseconds 20 }`], { stdio: ["ignore", "pipe", "ignore"] });
    readline.createInterface({ input: ps.stdout }).on("line", (l) => { const v = Number(l); if (Number.isFinite(v) && v > 0) s.mb = v / 1024 / 1024; });
    ps.unref();
    process.once("exit", () => ps.kill());
    workingSets.set(pid, s);
  }
  return s.mb;
}

/**
 * #11cap and #2b (performance stress 2026-11-30 P2, P4) on a sidecar of their own, so the memory reading holds only
 * this work. #11cap: the fixture's 1M-row table (40 columns) with the default 50,000-row limit against the same rows by
 * TOP / LIMIT, median of RUNS each, per engine; the larger extra time (capped minus TOP / LIMIT) is the metric, and every
 * capped run must report "stopped on the server" (SQL Server and MySQL: PostgreSQL is never stopped at the limit, by
 * decision 2026-12-01, §16). #2b: memory (RSS; Windows:
 * working set) 25 s after 15 rounds of diagnostics, folding and completion on the 12k-line proc and its lang.forget,
 * minus the engine settled after #11cap (15 s quiet) — it gives memory back once quiet (IdleMemoryTrim, 2 quiet ticks
 * of 5 s). A failure is a step error (the run fails, other metrics are still written).
 */
async function capAndIdleMetrics() {
  console.log("row limit and idle memory");
  const sc = await startSidecar();
  const { call, until } = sc;
  try {
    // A schema read from the server, or the step fails: without one PostgreSQL and MySQL never prove a query plain, and
    // #11cap would read as the old ratio instead of the real cause.
    const fresh = async (profileId, database, sessionId) => {
      const done = until((m, p) => m === "meta.updated" && p.profileId === profileId && (p.status === "fresh" || p.status === "error"), 120_000, "meta.updated");
      await call("meta.refresh", { profileId, database, sessionId, full: true });
      const ev = await done;
      if (ev.status === "error") throw new Error(`metadata refresh of ${database} failed: ${ev.error ?? "no reason"}`);
    };
    const ms = await call("profile.save", { id: "", name: "Bench cap MSSQL", engine: "mssql", host: MSSQL.host, port: MSSQL.port, auth: "sql", username: MSSQL.user, environment: "dev", tlsMode: "mandatory", trustCert: true, databaseDefault: MSSQL.db });
    const msS = (await call("session.open", { profileId: ms.id, database: MSSQL.db, secret: MSSQL.password })).sessionId;
    await fresh(ms.id, MSSQL.db, msS);
    // MySQL: no 1M-row fixture table; 2,000,000 generated rows (derived tables only), with a database of its own for the schema.
    const myAdmin = await call("profile.save", { id: "", name: "Bench cap MySQL admin", engine: "mySql", host: MYSQL.host, port: MYSQL.port, auth: "password", username: MYSQL.user, environment: "dev", tlsMode: "require", databaseDefault: "mysql" });
    const myAdminS = (await call("session.open", { profileId: myAdmin.id, database: "mysql", secret: MYSQL.password })).sessionId;
    const created = await call("query.execute", { sessionId: myAdminS, sql: "CREATE DATABASE IF NOT EXISTS q_bench_cap", options: { noHistory: true } });
    const createdDone = await until((m, p) => m === "query.done" && p.executionId === created.executionId, 60_000, "query.done", true);
    if (createdDone.error) throw new Error(`#11cap MySQL database: ${createdDone.error.message}`);
    const my = await call("profile.save", { id: "", name: "Bench cap MySQL", engine: "mySql", host: MYSQL.host, port: MYSQL.port, auth: "password", username: MYSQL.user, environment: "dev", tlsMode: "require", databaseDefault: "q_bench_cap" });
    const myS = (await call("session.open", { profileId: my.id, database: "q_bench_cap", secret: MYSQL.password })).sessionId;
    await fresh(my.id, "q_bench_cap", myS);
    const digits = "(SELECT 0 d UNION ALL SELECT 1 UNION ALL SELECT 2 UNION ALL SELECT 3 UNION ALL SELECT 4 UNION ALL SELECT 5 UNION ALL SELECT 6 UNION ALL SELECT 7 UNION ALL SELECT 8 UNION ALL SELECT 9)";
    const myRows = `SELECT a.d + b.d * 10 + c.d * 100 + e.d * 1000 + g.d * 10000 + k.d * 100000 + h.d * 1000000 AS id, REPEAT('x', 40) AS pad, CONCAT('name ', a.d) AS name, (b.d * 7) AS qty, 1.25 AS price FROM ${digits} a, ${digits} b, ${digits} c, ${digits} e, ${digits} g, ${digits} k, (SELECT 0 d UNION ALL SELECT 1) h`;

    const runMs = async (sessionId, sql, mustStop = false) => {
      const t0 = performance.now();
      const ex = await call("query.execute", { sessionId, sql, options: { noHistory: true, maxRows: 50_000 } });
      const done = await until((m, p) => m === "query.done" && p.executionId === ex.executionId, 300_000, "query.done", true);
      const elapsed = performance.now() - t0;
      void call("query.close", { executionId: ex.executionId }).catch(() => {});
      if (done.error) throw new Error(`#11cap: ${done.error.message}`);
      // A capped run that read on instead of stopping would still finish: the metric only counts a real stop.
      if (mustStop)
        await until((m, p) => {
          const lines = m === "query.messages" ? p.messages : m === "query.message" ? [p] : [];
          return lines.some((x) => x.executionId === ex.executionId && x.message.includes("stopped on the server"));
        }, 5_000, "#11cap: the run did not report its stop", true);
      return elapsed;
    };
    const engines = {};
    for (const [name, sessionId, capped, limited] of [
      ["mssql", msS, bigResultQuery("mssql"), bigResultQuery("mssql").replace("SELECT ", "SELECT TOP 50000 ")],
      ["mysql", myS, myRows, myRows + " LIMIT 50000"],
    ]) {
      await runMs(sessionId, limited); // warm: the pool connection and the encoder's JIT
      const c = [];
      const l = [];
      for (let i = 0; i < RUNS; i++) {
        c.push(await runMs(sessionId, capped, true));
        l.push(await runMs(sessionId, limited));
      }
      engines[name] = { cappedMs: Math.round(median(c)), limitedMs: Math.round(median(l)), extraMs: Math.round(median(c) - median(l)), ratio: Math.round((median(c) / median(l)) * 100) / 100 };
    }
    const [slower, worst] = Object.entries(engines).sort((a, b) => b[1].extraMs - a[1].extraMs)[0];
    record("11cap", worst.extraMs, { engine: slower, engines });

    // #2b: the baseline after #11cap's work and a quiet spell (one trim: up to 15 s after the last activity, plus margin),
    // so only the editor work below is measured.
    await sleep(22_000);
    const baseMb = rssMb(sc.child.pid);

    const text = bigProc("mssql");
    const lines = text.split("\n");
    for (let r = 0; r < 15; r++) {
      lines[10 + r * 37] += " ";
      const edited = lines.join("\n");
      await call("lang.diagnostics", { docId: "bench-idle", text: edited, dialect: "tsql" });
      await call("lang.folding", { docId: "bench-idle", text: edited, dialect: "tsql" });
      for (let k = 1; k <= 3; k++) await call("lang.complete", { docId: "bench-idle", text: edited, offset: Math.floor((edited.length * k) / 4), dialect: "tsql", profileId: ms.id, database: MSSQL.db, sessionId: msS });
    }
    const peakMb = rssMb(sc.child.pid);
    await call("lang.forget", { docId: "bench-idle" });
    await sleep(25_000);
    const afterMb = rssMb(sc.child.pid);
    record("2b", afterMb - baseMb, { connectedMb: Math.round(baseMb), peakMb: Math.round(peakMb), afterMb: Math.round(afterMb) });
  } finally {
    await sc.kill();
  }
}

async function engineMetrics() {
  console.log("engine metrics");
  const sc = await startSidecar();
  const { call, until } = sc;
  try {
    await sleep(1500);
    results.sidecarIdleRssMb = Math.round(rssMb(sc.child.pid));
    console.log(`  sidecar idle RSS ${results.sidecarIdleRssMb} MB`);
    const profile = await call("profile.save", { id: "", name: "Bench", engine: "mssql", host: MSSQL.host, port: MSSQL.port, auth: "sql", username: MSSQL.user, environment: "dev", tlsMode: "mandatory", trustCert: true, databaseDefault: MSSQL.db });
    const { sessionId } = await call("session.open", { profileId: profile.id, database: MSSQL.db, secret: MSSQL.password });
    await call("session.state", { sessionId });

    // #9 snapshot load (after a full refresh populated the cache)
    const refreshed = until((m, p) => m === "meta.updated" && p.status === "fresh");
    await call("meta.refresh", { profileId: profile.id, database: MSSQL.db, full: true });
    const full = await refreshed;
    results.fullRefreshMs = Math.round(full.elapsedMs);
    const snapTimes = [];
    let objects = 0;
    for (let i = 0; i < RUNS; i++) {
      const t0 = performance.now();
      const s = await call("meta.snapshot", { profileId: profile.id, database: MSSQL.db });
      snapTimes.push(performance.now() - t0);
      objects = s.objects.length;
    }
    record(9, median(snapTimes), { objects, samples: snapTimes });

    // #10 incremental refresh with 10 changed objects
    const incr = [];
    for (let r = 0; r < RUNS; r++) {
      const sql = Array.from({ length: 10 }, (_, k) => `CREATE OR ALTER PROCEDURE dbo.usp_p${k + 1} @Id int, @From datetime2 = NULL, @Count int OUTPUT AS BEGIN /* rev ${Date.now()}-${r} */ SET NOCOUNT ON; SELECT @Count = ${r}; END;`).join("\nGO\n");
      const ex = await call("query.execute", { sessionId, sql, options: { noHistory: true } });
      await until((m, p) => m === "query.done" && p.executionId === ex.executionId, 120_000, undefined, true);
      await sleep(1100); // modify_date has millisecond precision but let the DDL-triggered refresh settle first
      const done = until((m, p) => m === "meta.updated" && p.status === "fresh");
      const t0 = performance.now();
      await call("meta.refresh", { profileId: profile.id, database: MSSQL.db, full: false });
      const ev = await done;
      incr.push(performance.now() - t0);
      results[`incrChanged${r}`] = ev.changed;
    }
    record(10, median(incr), { samples: incr });

    // #5, #6 tier-2 latency and full parse on the 12k-line proc
    const text = bigProc("mssql");
    const parse = [];
    for (let i = 0; i < RUNS; i++) {
      const t0 = performance.now();
      await call("lang.diagnostics", { docId: `bench-parse-${i}-${Date.now()}`, text: text + `\n-- ${i}`, dialect: "tsql" });
      parse.push(performance.now() - t0);
    }
    record(6, median(parse), { lines: text.split("\n").length, samples: parse });
    const comp = [];
    for (let i = 0; i < 60; i++) {
      const offset = Math.floor((text.length * (i + 1)) / 62);
      const t0 = performance.now();
      await call("lang.complete", { docId: "bench-complete", text, offset, dialect: "tsql", profileId: profile.id, database: MSSQL.db });
      comp.push(performance.now() - t0);
    }
    record(5, p95(comp.slice(5)), { samples: comp.length });

    // #27 tier-2 completion inside the 10,000-line PL/pgSQL function (PostgreSQL), against the fixture's snapshot
    {
      const pgP = await call("profile.save", { id: "", name: "Bench PG tier 2", engine: "pg", host: PG.host, port: PG.port, auth: "password", username: PG.user, environment: "dev", tlsMode: "prefer", trustCert: false, databaseDefault: PG.db });
      const pgS = await call("session.open", { profileId: pgP.id, database: PG.db, secret: PG.password });
      await call("session.state", { sessionId: pgS.sessionId });
      const pgFresh = until((m, p) => m === "meta.updated" && p.profileId === pgP.id && p.status !== "refreshing", 120_000, "#27 meta.updated");
      await call("meta.refresh", { profileId: pgP.id, database: PG.db, full: true });
      await pgFresh;
      const pl = bigPlpgsql();
      const marks = ["COALESCE(rec.", "max(x.", "v_total := "];
      const at = [];
      for (let i = 0; i < 60; i++) {
        let o = -1;
        for (let k = 0, n = 20 + i * 19; k <= n; k++) o = pl.indexOf(marks[i % 3], o + 1);
        at.push(o + marks[i % 3].length);
      }
      const pgComp = [];
      let items = 0;
      for (const offset of at) {
        const t0 = performance.now();
        const r = await call("lang.complete", { docId: "bench-complete-pg", text: pl, offset, dialect: "pg", profileId: pgP.id, database: PG.db });
        pgComp.push(performance.now() - t0);
        items += r.length;
      }
      record(27, p95(pgComp.slice(5)), { lines: pl.split("\n").length, samples: pgComp.length, itemsPerCall: Math.round(items / at.length) });
    }

    // #8 database switch overhead vs one roundtrip
    const rt = [];
    const sw = [];
    for (let i = 0; i < 10; i++) {
      let t0 = performance.now();
      const ex = await call("query.execute", { sessionId, sql: "SELECT 1", options: { noHistory: true } });
      await until((m, p) => m === "query.done" && p.executionId === ex.executionId, 120_000, undefined, true);
      rt.push(performance.now() - t0);
      t0 = performance.now();
      await call("session.changeDatabase", { sessionId, database: i % 2 ? MSSQL.db : "master" });
      sw.push(performance.now() - t0);
    }
    record(8, Math.max(0, median(sw) - median(rt) / 2), { switchMs: median(sw), executeRoundtripMs: median(rt) });

    // #15 cancel latency
    const cancels = [];
    for (let i = 0; i < RUNS; i++) {
      const ex = await call("query.execute", { sessionId, sql: "WAITFOR DELAY '00:01:00'", options: { noHistory: true } });
      await sleep(300);
      const done = until((m, p) => m === "query.done" && p.executionId === ex.executionId, 120_000, undefined, true);
      const t0 = performance.now();
      await call("query.cancel", { executionId: ex.executionId });
      await done;
      cancels.push(performance.now() - t0);
    }
    record(15, median(cancels), { samples: cancels });

    // #36 message flood (M13): time to query.done and the notifications one 100k-message run costs, per engine.
    {
      const pgProfile = await call("profile.save", { id: "", name: "Bench PG flood", engine: "pg", host: PG.host, port: PG.port, auth: "password", username: PG.user, environment: "dev", tlsMode: "prefer", trustCert: false, databaseDefault: PG.db });
      const pg = await call("session.open", { profileId: pgProfile.id, database: PG.db, secret: PG.password });
      const flood = {};
      for (const [engine, sid, sql] of [
        ["mssql", sessionId, "DECLARE @i int = 0; WHILE @i < 100000 BEGIN PRINT CONCAT('line ', @i); SET @i += 1; END;"],
        ["pg", pg.sessionId, "DO $$ BEGIN FOR i IN 1..100000 LOOP RAISE NOTICE 'line %', i; END LOOP; END $$;"],
      ]) {
        const runs = [];
        for (let r = 0; r < 3; r++) {
          // Counted from before the execute: the first batch may arrive before its reply.
          const counts = new Map();
          const target = { id: null };
          const done = until((m, p) => {
            if (m === "query.messages" || m === "query.message") {
              const c = counts.get(p.executionId) ?? { notifications: 0, messages: 0 };
              c.notifications++;
              c.messages += m === "query.messages" ? p.messages.length : 1;
              counts.set(p.executionId, c);
            }
            return m === "query.done" && p.executionId === target.id;
          }, 120_000, `#36.${engine} done`);
          const t0 = performance.now();
          const ex = await call("query.execute", { sessionId: sid, sql, options: { noHistory: true } });
          target.id = ex.executionId;
          await done;
          runs.push({ ms: performance.now() - t0, ...(counts.get(ex.executionId) ?? { notifications: 0, messages: 0 }) });
        }
        flood[engine] = { ms: Math.round(median(runs.map((x) => x.ms))), notifications: Math.max(...runs.map((x) => x.notifications)), messages: runs[0].messages };
      }
      record(36, Math.max(flood.mssql.ms, flood.pg.ms), flood);
      record("36notify", Math.max(flood.mssql.notifications, flood.pg.notifications), flood);
    }

    // #20 grid edits: 100 staged cells → data.previewPatch (statement build + revalidation)
    {
      const setup = await call("query.execute", { sessionId, options: { noHistory: true }, sql: `
        DROP TABLE IF EXISTS dbo.q_bench_edit; CREATE TABLE dbo.q_bench_edit (id int PRIMARY KEY, v nvarchar(20) NULL, n int NULL);
        INSERT dbo.q_bench_edit (id, v, n) SELECT TOP 100 ROW_NUMBER() OVER (ORDER BY (SELECT 1)), N'x', 1 FROM sys.all_objects;` });
      const setupDone = await until((m, p) => m === "query.done" && p.executionId === setup.executionId, 120_000, undefined, true);
      if (setupDone.state !== "done") throw new Error(`#20 setup ${setupDone.state}: ${setupDone.error?.message}`);
      // Any terminal status: a refresh that ends in "error" never sends "fresh".
      const refreshed2 = until((m, p) => m === "meta.updated" && p.profileId === profile.id && p.database === MSSQL.db && p.status !== "refreshing", 120_000, "#20 meta.updated");
      await call("meta.refresh", { profileId: profile.id, database: MSSQL.db, full: false });
      const meta2 = await refreshed2;
      if (meta2.status === "error") throw new Error(`#20 metadata refresh failed: ${meta2.error}`);
      const editInfo = until((m) => m === "query.resultSet", 120_000, "#20 resultSet");
      editInfo.catch(() => {}); // a failed SELECT sends done without a result set; reported below instead
      const sel = await call("query.execute", { sessionId, sql: "SELECT id, v, n FROM dbo.q_bench_edit ORDER BY id", options: { noHistory: true } });
      const selDone = await until((m, p) => m === "query.done" && p.executionId === sel.executionId, 120_000, "#20 select done", true);
      // Notifications arrive in order, so a result set for this SELECT has already been delivered by now.
      const rsEvent = await Promise.race([editInfo, Promise.resolve(null)]);
      if (selDone.state !== "done" || !rsEvent) throw new Error(`#20 select ${selDone.state}: ${selDone.error?.message ?? "no result set"}`);
      const v = (t) => ({ isNull: false, useDefault: false, text: t });
      const updates = Array.from({ length: 100 }, (_, i) => ({ rowIndex: i, key: [v(String(i + 1))], changes: { v: v(`y${i}`) }, original: { v: v("x") }, token: null }));
      const prev = [];
      for (let i = 0; i < RUNS + 2; i++) {
        const t0 = performance.now();
        await call("data.previewPatch", { sessionId, executionId: sel.executionId, resultIndex: 0, updates, inserts: [], deletes: [] });
        prev.push(performance.now() - t0);
      }
      record(20, median(prev.slice(2)), { editable: rsEvent.edit?.editable, samples: prev });
      const drop = await call("query.execute", { sessionId, sql: "DROP TABLE dbo.q_bench_edit", options: { noHistory: true } });
      await until((m, p) => m === "query.done" && p.executionId === drop.executionId, 120_000, undefined, true);
    }

    // #23 import: 100k × 10 CSV into a new table, per engine (the bench injects the path as the shell would)
    {
      const csv = path.join(tempFolder("qbench-import-"), "bench.csv");
      const lines = ["id,name,qty,price,ok,born,at,code,note,ratio"];
      for (let i = 1; i <= 100_000; i++) lines.push(`${i},name ${i},${i % 100},${i % 1000}.25,${i % 2 ? "true" : "false"},2026-01-${String(1 + (i % 28)).padStart(2, "0")},2026-10-21 10:${String(i % 60).padStart(2, "0")}:00,C${i},"note, ${i}",0.${i % 10}`);
      writeFileSync(csv, lines.join("\n") + "\n");
      const pgProfile = await call("profile.save", { id: "", name: "Bench PG", engine: "pg", host: PG.host, port: PG.port, auth: "password", username: PG.user, environment: "dev", tlsMode: "prefer", trustCert: false, databaseDefault: PG.db });
      const pg = await call("session.open", { profileId: pgProfile.id, database: PG.db, secret: PG.password });
      const perEngine = {};
      for (const [engine, sid, schema] of [["mssql", sessionId, "dbo"], ["pg", pg.sessionId, "public"]]) {
        const run = async (sql) => {
          const ex = await call("query.execute", { sessionId: sid, sql, options: { noHistory: true } });
          await until((m, p) => m === "query.done" && p.executionId === ex.executionId, 120_000, undefined, true);
        };
        await run(`DROP TABLE IF EXISTS ${schema}.q_bench_import`);
        const ins = await call("import.inspect", { fileToken: `bench-${engine}`, filePath: csv });
        const target = await call("import.checkTarget", { sessionId: sid, inspectionId: ins.inspectionId, schema, table: "q_bench_import", newTable: true, primaryKey: ["id"] });
        await run(target.createTableSql);
        const t0 = performance.now();
        const job = await call("import.run", { sessionId: sid, inspectionId: ins.inspectionId, fileToken: `bench-${engine}`, filePath: csv, schema, table: "q_bench_import" });
        const done = await until((m, p) => m === "import.progress" && p.jobId === job.jobId && p.done, 120_000, undefined, true);
        perEngine[engine] = { ms: Math.round(performance.now() - t0), rows: done.rowsLoaded, error: done.error ?? null };
        await run(`DROP TABLE ${schema}.q_bench_import`);
      }
      record(23, Math.max(perEngine.mssql.ms, perEngine.pg.ms), perEngine);

      // #21 schema compare: both sides read in parallel on two sessions, compared, kept for the script.
      const sides = {};
      for (const [engine, pid, db, secret] of [["mssql", profile.id, MSSQL.db, MSSQL.password], ["pg", pgProfile.id, PG.db, PG.password]]) {
        const a = await call("session.open", { profileId: pid, database: db, secret });
        const b = await call("session.open", { profileId: pid, database: db, secret });
        await call("schemaCompare.run", { source: { sessionId: a.sessionId, database: db }, target: { sessionId: b.sessionId, database: db } }); // warm-up
        const runs = [];
        let items = 0;
        for (let i = 0; i < 3; i++) {
          const t0 = performance.now();
          const r = await call("schemaCompare.run", { source: { sessionId: a.sessionId, database: db }, target: { sessionId: b.sessionId, database: db } });
          runs.push(performance.now() - t0);
          items = r.items.length;
        }
        sides[engine] = { ms: Math.round(median(runs)), objects: items };
      }
      record(21, Math.max(sides.mssql.ms, sides.pg.ms), sides);

      // #22 data compare: 100k × 10 against a copy with 1,000 changed rows; sidecar memory delta ≤ 64 MB.
      const dc = {};
      const SQL22 = {
        mssql: `DROP TABLE IF EXISTS dbo.q_bench_dc_a; DROP TABLE IF EXISTS dbo.q_bench_dc_b;
          CREATE TABLE dbo.q_bench_dc_a (id int PRIMARY KEY, name nvarchar(40), qty int, price decimal(10,2), ok bit, born date, at datetime2(0), code varchar(12), note nvarchar(60), ratio float);
          WITH n AS (SELECT TOP (100000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_objects a CROSS JOIN sys.all_objects b)
          INSERT dbo.q_bench_dc_a SELECT i, CONCAT(N'name ', i), i % 100, (i % 1000) + 0.25, i % 2, DATEADD(day, i % 365, '2026-01-01'), DATEADD(minute, i, '2026-01-01'), CONCAT('C', i), CONCAT(N'note ', i), (i % 10) / 10.0 FROM n;
          SELECT * INTO dbo.q_bench_dc_b FROM dbo.q_bench_dc_a; ALTER TABLE dbo.q_bench_dc_b ADD PRIMARY KEY (id);
          UPDATE dbo.q_bench_dc_b SET name = name + N'!' WHERE id % 100 = 0;`,
        pg: `DROP TABLE IF EXISTS q_bench_dc_a, q_bench_dc_b;
          CREATE TABLE q_bench_dc_a (id int PRIMARY KEY, name text, qty int, price numeric(10,2), ok boolean, born date, at timestamp(0), code varchar(12), note text, ratio float8);
          INSERT INTO q_bench_dc_a SELECT i, 'name ' || i, i % 100, (i % 1000) + 0.25, i % 2 = 1, date '2026-01-01' + (i % 365), timestamp '2026-01-01' + i * interval '1 minute', 'C' || i, 'note ' || i, (i % 10) / 10.0 FROM generate_series(1, 100000) i;
          CREATE TABLE q_bench_dc_b (LIKE q_bench_dc_a INCLUDING ALL); INSERT INTO q_bench_dc_b SELECT * FROM q_bench_dc_a;
          UPDATE q_bench_dc_b SET name = name || '!' WHERE id % 100 = 0;`,
      };
      for (const [engine, pid, db, secret, schema] of [["mssql", profile.id, MSSQL.db, MSSQL.password, "dbo"], ["pg", pgProfile.id, PG.db, PG.password, "public"]]) {
        const sess = await call("session.open", { profileId: pid, database: db, secret });
        const ex = await call("query.execute", { sessionId: sess.sessionId, sql: SQL22[engine], options: { noHistory: true } });
        await until((m, p) => m === "query.done" && p.executionId === ex.executionId, 300_000, undefined, true);
        const refreshed = until((m, p) => m === "meta.updated" && p.profileId === pid && p.database === db && p.status !== "refreshing", 120_000);
        await call("meta.refresh", { profileId: pid, database: db, full: false });
        await refreshed;
        const side = (table) => ({ sessionId: sess.sessionId, database: db, schema, table });
        const runs = [];
        let peak = 0;
        let rows = 0;
        for (let i = 0; i < 3; i++) {
          const before = rssMb(sc.child.pid);
          const timer = setInterval(() => { peak = Math.max(peak, rssMb(sc.child.pid) - before); }, 20);
          const t0 = performance.now();
          const st = await call("dataCompare.start", { source: side("q_bench_dc_a"), target: side("q_bench_dc_b") });
          const done = await until((m, p) => m === "dataCompare.progress" && p.compareId === st.compareId && p.done, 120_000, undefined, true);
          runs.push(performance.now() - t0);
          clearInterval(timer);
          rows = done.different;
          await call("query.close", { executionId: st.executionId }).catch(() => {});
        }
        dc[engine] = { ms: Math.round(median(runs)), differences: rows, memoryDeltaMb: Math.round(peak) };
        const drop = await call("query.execute", { sessionId: sess.sessionId, sql: engine === "mssql" ? "DROP TABLE dbo.q_bench_dc_a; DROP TABLE dbo.q_bench_dc_b;" : "DROP TABLE q_bench_dc_a, q_bench_dc_b;", options: { noHistory: true } });
        await until((m, p) => m === "query.done" && p.executionId === drop.executionId, 120_000, undefined, true);
      }
      record(22, Math.max(dc.mssql.ms, dc.pg.ms), { ...dc, memoryGatePass: Math.max(dc.mssql.memoryDeltaMb, dc.pg.memoryDeltaMb) <= 64 });

      // #24 find usages: a column every module mentions (id), so all ~550 cached modules are parsed, + 5 open tabs.
      // Definitions are cached by a first search; each timed search is for a new target, so no scan is reused.
      {
        const refreshed = until((m, p) => m === "meta.updated" && p.profileId === profile.id && p.database === MSSQL.db && p.status !== "refreshing", 120_000);
        await call("meta.refresh", { profileId: profile.id, database: MSSQL.db, full: false });
        await refreshed;
        // Every tab names every target table, so all five are parsed on every search.
        const tab = Array.from({ length: 200 }, (_, i) => `SELECT o.*, ${i} AS n FROM dbo.t${(i % 8) + 1} o WHERE o.id > ${i};`).join("\n");
        const tabs = Array.from({ length: 5 }, (_, i) => ({ tabId: `bench${i}`, title: `Bench${i}.sql`, text: tab }));
        const args = (n) => ({ sessionId, database: MSSQL.db, target: { kind: "column", schema: "dbo", name: `t${n}`, column: "id" }, tabs });
        await call("refactor.findUsages", args(1)); // fills definition_cache
        const cold = [];
        let last;
        for (let i = 2; i <= 8; i++) {
          const t0 = performance.now();
          last = await call("refactor.findUsages", args(i));
          cold.push(performance.now() - t0);
        }
        const warm = [];
        for (let i = 0; i < 5; i++) {
          const t0 = performance.now();
          await call("refactor.findUsages", args(8));
          warm.push(performance.now() - t0);
        }
        record(24, median(cold), { objectsScanned: last.objectsScanned, hits: last.hits.length, repeatedSearchMs: Math.round(median(warm) * 10) / 10 });
      }
    }

    // data plane throughput (sidecar side of #11): 1M × 40 synthetic
    const t0 = performance.now();
    const syn = await call("bench.synthetic", { rows: 1_000_000, columns: 40 });
    await until((m, p) => m === "query.done" && p.executionId === syn.executionId, 120_000, undefined, true);
    await sleep(200);
    const f = [...sc.frames.values()].find((x) => x.batches >= 100);
    results.dataPlane1MRowsMs = Math.round((f?.endAt ?? performance.now()) - t0);
    results.dataPlaneFirstBatchMs = Math.round((f?.firstAt ?? 0) - t0);
    console.log(`  data plane: 1M×40 streamed in ${results.dataPlane1MRowsMs} ms (first batch ${results.dataPlaneFirstBatchMs} ms)`);

    // real 1M-row 40-column query from the fixture (server + encode)
    const t1 = performance.now();
    const big = await call("query.execute", { sessionId, sql: bigResultQuery("mssql"), options: { maxRows: 0, noHistory: true } });
    const bigDone = await until((m, p) => m === "query.done" && p.executionId === big.executionId, 300_000, undefined, true);
    results.real1MRowsMs = Math.round(performance.now() - t1);
    console.log(`  real 1M×40 query: ${results.real1MRowsMs} ms, state ${bigDone.state}`);

    // #11cold: #11 runs a synthetic execution and never opens a connection; this is the first execute of a session.
    const cold = { mssql: await coldFirstBatch(sc, "mssql", 15), pg: await coldFirstBatch(sc, "pg", 15) };
    record("11cold", Math.max(median(cold.mssql), median(cold.pg)), {
      mssqlMedian: Math.round(median(cold.mssql) * 10) / 10, mssqlP95: Math.round(p95(cold.mssql) * 10) / 10,
      pgMedian: Math.round(median(cold.pg) * 10) / 10, pgP95: Math.round(p95(cold.pg) * 10) / 10, samplesPerEngine: 15,
    });
  } finally {
    await sc.kill();
  }
  await orphanCheck();
}

/**
 * #11cold: execute → first batch on a cold pool connection. Each sample is the first execute of a session on a new profile,
 * so it opens a physical connection (the drivers do not pool; Core does, §6): TCP, TLS, login, and the identity read every
 * physical open has done since Phase B (B1b) — then SELECT 1. Returns one time per sample, in ms.
 */
async function coldFirstBatch({ call, until, frames }, engine, n) {
  const cfg = engine === "mssql" ? MSSQL : PG;
  const times = [];
  for (let i = 0; i < n; i++) {
    const profile = await call("profile.save", engine === "mssql"
      ? { id: "", name: `Bench cold ${i}`, engine, host: cfg.host, port: cfg.port, auth: "sql", username: cfg.user, environment: "dev", tlsMode: "mandatory", trustCert: true, databaseDefault: cfg.db }
      : { id: "", name: `Bench cold ${i}`, engine, host: cfg.host, port: cfg.port, auth: "password", username: cfg.user, environment: "dev", tlsMode: "prefer", trustCert: false, databaseDefault: cfg.db });
    const { sessionId } = await call("session.open", { profileId: profile.id, database: cfg.db, secret: cfg.password });
    const before = new Set(frames.keys());
    const t0 = performance.now();
    const ex = await call("query.execute", { sessionId, sql: "SELECT 1", options: { noHistory: true } });
    await until((m, p) => m === "query.done" && p.executionId === ex.executionId, 30_000, "cold SELECT 1", true);
    // The batch frame (data socket) and query.done (stdout) travel separately: wait briefly for the frame.
    let f;
    for (let w = 0; w < 100 && !(f = [...frames.entries()].find(([k, v]) => !before.has(k) && v.firstAt)?.[1]); w++) await sleep(10);
    if (!f) throw new Error(`#11cold: no batch frame for the ${engine} SELECT 1`);
    times.push(f.firstAt - t0);
    await call("session.close", { sessionId, force: true });
    await call("profile.delete", { profileId: profile.id });
  }
  return times;
}

/**
 * Phase D1 per-engine metrics for SQLite (exposed with QUERITHM_DEV_ENGINES; the bench plays the shell and injects the
 * file grant itself). An empty file is a valid empty SQLite database; the schema is created through the sidecar.
 */
/** The #23 file: 100k × 10 CSV, the same rows for every engine. */
function writeImportCsv(dir) {
  const csv = path.join(dir, "bench.csv");
  const lines = ["id,name,qty,price,ok,born,at,code,note,ratio"];
  for (let i = 1; i <= 100_000; i++) lines.push(`${i},name ${i},${i % 100},${i % 1000}.25,${i % 2 ? "true" : "false"},2026-01-${String(1 + (i % 28)).padStart(2, "0")},2026-10-21 10:${String(i % 60).padStart(2, "0")}:00,C${i},"note, ${i}",0.${i % 10}`);
  writeFileSync(csv, lines.join("\n") + "\n");
  return csv;
}

/**
 * #23 per engine: the CSV into a new table q_bench_import (median of 3; the table is dropped before each run). `dropped`
 * waits until the DROP reached the snapshot import.checkTarget reads (untimed), for engines whose DDL refresh can land late;
 * `created` waits (untimed) for the CREATE's refresh, for an engine whose catalog read competes with the load (Oracle Free: 2 CPUs).
 */
async function importMetric({ call, until }, run, sessionId, { engine, schema, csv, dropped, created, dropSql = `DROP TABLE IF EXISTS ${schema}.q_bench_import` }) {
  const samples = [];
  let rows = 0;
  for (let r = 0; r < 3; r++) {
    await run(sessionId, dropSql);
    await dropped?.("q_bench_import");
    const ins = await call("import.inspect", { fileToken: `bench-${engine}-${r}`, filePath: csv });
    const target = await call("import.checkTarget", { sessionId, inspectionId: ins.inspectionId, schema, table: "q_bench_import", newTable: true, primaryKey: ["id"] });
    await run(sessionId, target.createTableSql);
    await created?.("q_bench_import"); // untimed: the DDL's catalog refresh, which would otherwise share the server with the load
    const t0 = performance.now();
    const job = await call("import.run", { sessionId, inspectionId: ins.inspectionId, fileToken: `bench-${engine}-${r}`, filePath: csv, schema, table: "q_bench_import" });
    const done = await until((m, p) => m === "import.progress" && p.jobId === job.jobId && p.done, 300_000, `${engine} import`, true);
    if (done.error) throw new Error(`#23.${engine}: ${done.error}`);
    samples.push(performance.now() - t0);
    rows = done.rowsLoaded;
  }
  await run(sessionId, dropSql);
  return { ms: median(samples), rows, samples: samples.map((x) => Math.round(x)) };
}

/**
 * #20 per engine: 100 staged cell edits of a 100-row keyed table (q_bench_edit: id key, v = 'x') → data.previewPatch
 * (statement build + revalidation), median after two warm-ups. `refresh` brings the new table into the snapshot.
 */
async function previewPatchMetric({ call, until }, run, sessionId, { engine, setup, select, refresh }) {
  for (const sql of setup) {
    const d = await run(sessionId, sql);
    if (d.error) throw new Error(`#20.${engine} setup: ${d.error.message}`);
  }
  await refresh();
  const editInfo = until((m) => m === "query.resultSet", 120_000, `#20.${engine} resultSet`);
  editInfo.catch(() => {}); // a failed SELECT sends done without a result set; reported below instead
  const sel = await call("query.execute", { sessionId, sql: select, options: { noHistory: true } });
  const selDone = await until((m, p) => m === "query.done" && p.executionId === sel.executionId, 120_000, `#20.${engine} select`, true);
  const rs = await Promise.race([editInfo, Promise.resolve(null)]);
  if (selDone.state !== "done" || !rs) throw new Error(`#20.${engine} select ${selDone.state}: ${selDone.error?.message ?? "no result set"}`);
  if (!rs.edit?.editable) throw new Error(`#20.${engine}: the result is read-only: ${JSON.stringify(rs.edit)}`);
  const v = (t) => ({ isNull: false, useDefault: false, text: t });
  // An engine with a row version (CockroachDB's mvcc timestamp) needs each row's token, read untimed as the grid does.
  const tokens = rs.edit.tokenKind
    ? (await call("data.rowTokens", { sessionId, executionId: sel.executionId, resultIndex: 0, keys: Array.from({ length: 100 }, (_, i) => [v(String(i + 1))]) })).tokens
    : [];
  const updates = Array.from({ length: 100 }, (_, i) => ({ rowIndex: i, key: [v(String(i + 1))], changes: { v: v(`y${i}`) }, original: { v: v("x") }, token: tokens[i] ?? null }));
  const samples = [];
  for (let i = 0; i < RUNS + 2; i++) {
    const t0 = performance.now();
    await call("data.previewPatch", { sessionId, executionId: sel.executionId, resultIndex: 0, updates, inserts: [], deletes: [] });
    samples.push(performance.now() - t0);
  }
  await call("query.close", { executionId: sel.executionId }).catch(() => {});
  return { ms: median(samples.slice(2)), samples };
}

/**
 * #24 on a file engine (completion Phase 2 slice 1b): find usages of id in t2 … t8 (each read by view v<n>, and on SQLite
 * by trigger tr<n>) plus 5 open tabs, the definitions cached by a first search; the median of the seven searches.
 */
async function fileEngineFindUsages(call, sessionId, database, engine) {
  const tab = Array.from({ length: 200 }, (_, i) => `SELECT o.*, ${i} AS n FROM t${(i % 8) + 1} o WHERE o.id > ${i};`).join("\n");
  const tabs = Array.from({ length: 5 }, (_, i) => ({ tabId: `bench${i}`, title: `Bench${i}.sql`, text: tab }));
  const args = (n) => ({ sessionId, database, target: { kind: "column", schema: "main", name: `t${n}`, column: "id" }, tabs });
  await call("refactor.findUsages", args(1)); // fills the definition cache
  const cold = [];
  let last;
  for (let i = 2; i <= 8; i++) {
    const t0 = performance.now();
    last = await call("refactor.findUsages", args(i));
    cold.push(performance.now() - t0);
  }
  if (!last.hits.some((h) => h.object?.name === "v8")) throw new Error(`#24.${engine}: the view reading t8.id was not found`);
  return { ms: median(cold), objectsScanned: last.objectsScanned, hits: last.hits.length, samples: cold.map((x) => Math.round(x * 10) / 10) };
}


/**
 * #5 per engine: tier-2 completion in a 10,000-line script of joins over the 600-table fixture — `lang.complete` roundtrip
 * after `a.` at 60 places spread over the script (first 5 dropped), against the session's snapshot.
 */
async function tier2Metric({ call }, { dialect, profileId, database, sessionId, table = "t", schema }) {
  const lines = Array.from({ length: 10_000 }, (_, i) => `SELECT a.id, a.c0, b.c1 FROM ${table}${(i % 599) + 1} a JOIN ${table}${(i % 599) + 2} b ON b.id = a.id WHERE a.c2 = 'x${i}';`);
  const text = lines.join("\n");
  const at = Array.from({ length: 60 }, (_, i) => text.indexOf("SELECT a.", Math.floor((text.length * i) / 60)) + "SELECT a.".length);
  const samples = [];
  let items = 0;
  for (const offset of at) {
    const t0 = performance.now();
    const r = await call("lang.complete", { docId: `bench-tier2-${dialect}`, text, offset, dialect, profileId, database, sessionId, ...(schema ? { schema } : {}) });
    samples.push(performance.now() - t0);
    items += r.length;
  }
  if (items === 0) throw new Error(`#5.${dialect}: tier 2 offered no columns`);
  return { p95: p95(samples.slice(5)), lines: lines.length, itemsPerCall: Math.round(items / at.length), samples: samples.length };
}

/**
 * #15busy: Cancel while twice as many endless queries run as the computer has CPUs, each in a tab of its own. The drivers of the
 * file engines keep the thread that calls them, so this is where the service may have none left for a Cancel. In a sidecar of its
 * own, whose thread pool nothing has made larger yet. `newTabMs`: a new tab and its small query under the same load.
 */
async function busyCancelMetric(engine, id, endless) {
  const sc = await startSidecar();
  const { call, until } = sc;
  try {
    const profile = await call("profile.save", { id: "", name: "busy", engine, auth: "none", location: "memory" });
    const open = async () => (await call("session.open", { profileId: profile.id })).sessionId;
    const start = (sessionId, sql) => {
      const run = call("query.execute", { sessionId, sql, options: { noHistory: true } }).then((r) => r.executionId);
      run.catch(() => {}); // not every one is awaited: a sidecar that ends must fail this metric, not the whole run
      return run;
    };
    const done = (executionId, limit = 60_000) => until((m, p) => m === "query.done" && p.executionId === executionId, limit, `#${id}: the end of a query`, true);
    const tabs = [];
    for (let i = 0; i < Math.max(5, 2 * os.availableParallelism()); i++) { // 5 at least: one for each sample below
      tabs.push(await open());
      await done(await start(tabs[i], "SELECT 1")); // its connection is open before the load begins
    }
    const runs = tabs.map((t) => start(t, endless));
    await runs[0];
    await sleep(300); // not until all have started: that wait would give the pool the time it needs
    const samples = [];
    for (let i = 0; i < 5; i++) {
      const run = await runs[i];
      const t0 = performance.now();
      const ended = done(run);
      await call("query.cancel", { executionId: run });
      const d = await ended;
      if (d.state !== "cancelled") throw new Error(`#${id}: state ${d.state}`);
      samples.push(performance.now() - t0);
      runs[i] = start(tabs[i], endless);
    }
    const t0 = performance.now();
    await done(await start(await open(), "SELECT 42 AS x"));
    // The slowest: the first Cancel is the one that finds no thread, and a median of 5 would not show it.
    record(id, Math.max(...samples), { queries: tabs.length, newTabMs: Math.round(performance.now() - t0), samples: samples.map((x) => Math.round(x)) });
  } finally {
    await sc.kill();
  }
}

async function sqliteMetrics() {
  console.log("sqlite metrics");
  const { canonicalPath, identityOf } = await import("../dev-bridge-grants.mjs");
  const sc = await startSidecar({ QUERITHM_DEV_ENGINES: "sqlite" });
  const { call, until, frames } = sc;
  const dir = canonicalPath(mkdtempSync(path.join(os.tmpdir(), "qbench-sqlite-"))); // the full path, as a grant must have it: a short TEMP (NAME~1) is refused
  sc.folders.push(dir);
  const newFile = (name) => {
    const p = path.join(dir, name);
    writeFileSync(p, "");
    return p;
  };
  const open = async (file, grantId) => {
    const profile = await call("profile.save", { id: "", name: path.basename(file), engine: "sqlite", auth: "none", location: "file", file: { grantId, displayName: path.basename(file) }, environment: "dev" });
    const { sessionId } = await call("session.open", { profileId: profile.id, fileGrant: { grantId, path: file, mode: "readWrite", identity: identityOf(file) } });
    return { profile, sessionId };
  };
  const run = async (sessionId, sql) => {
    const ex = await call("query.execute", { sessionId, sql, options: { noHistory: true } });
    return until((m, p) => m === "query.done" && p.executionId === ex.executionId, 120_000, "sqlite run", true);
  };
  try {
    // #11cold.sqlite: each sample a new tab on a new file: open, hardening, SELECT 1 → first batch frame.
    const cold = [];
    for (let i = 0; i < 15; i++) {
      const { profile, sessionId } = await open(newFile(`cold${i}.db`), `cold${i}`);
      const before = new Set(frames.keys());
      const t0 = performance.now();
      const ex = await call("query.execute", { sessionId, sql: "SELECT 1", options: { noHistory: true } });
      await until((m, p) => m === "query.done" && p.executionId === ex.executionId, 30_000, "sqlite cold", true);
      let f;
      for (let w = 0; w < 100 && !(f = [...frames.entries()].find(([k, v]) => !before.has(k) && v.firstAt)?.[1]); w++) await sleep(10);
      if (!f) throw new Error("#11cold.sqlite: no batch frame");
      cold.push(f.firstAt - t0);
      await call("session.close", { sessionId, force: true });
      await call("profile.delete", { profileId: profile.id });
    }
    record("11cold.sqlite", median(cold), { samples: cold.map((x) => Math.round(x * 10) / 10) });

    // The schema for #9 / #10: 600 tables × 15 columns, 150 views, 200 triggers.
    const { profile, sessionId } = await open(newFile("fixture.db"), "fixture");
    const ddl = ["BEGIN;"];
    for (let t = 1; t <= 600; t++) ddl.push(`CREATE TABLE t${t} (id INTEGER PRIMARY KEY, ${Array.from({ length: 14 }, (_, c) => `c${c} TEXT`).join(", ")});`);
    for (let v = 1; v <= 150; v++) ddl.push(`CREATE VIEW v${v} AS SELECT id, c0 FROM t${v} WHERE id > ${v};`);
    for (let g = 1; g <= 200; g++) ddl.push(`CREATE TRIGGER tr${g} AFTER INSERT ON t${g} BEGIN UPDATE t${g} SET c1 = 'x' WHERE id = NEW.id; END;`);
    ddl.push("COMMIT;");
    const made = await run(sessionId, ddl.join("\n"));
    if (made.error) throw new Error(`sqlite fixture: ${made.error.message}`);
    const refreshed = until((m, p) => m === "meta.updated" && p.profileId === profile.id && p.status === "fresh" && p.full, 120_000, "sqlite full refresh");
    await call("meta.refresh", { profileId: profile.id, database: "main", full: true, sessionId });
    await refreshed;
    const snaps = [];
    let objects = 0;
    for (let i = 0; i < RUNS; i++) {
      const t0 = performance.now();
      const s = await call("meta.snapshot", { profileId: profile.id, database: "main", sessionId });
      snaps.push(performance.now() - t0);
      objects = s.objects.length;
    }
    record("9.sqlite", median(snaps), { objects, samples: snaps });

    const incr = [];
    for (let r = 0; r < RUNS; r++) {
      const changes = Array.from({ length: 10 }, (_, k) => `DROP VIEW v${k + 1}; CREATE VIEW v${k + 1} AS SELECT id, c0, c1 FROM t${k + 1} /* rev ${r} */;`).join("\n");
      await run(sessionId, changes);
      await sleep(300); // let the DDL-triggered refresh settle first
      const done = until((m, p) => m === "meta.updated" && p.profileId === profile.id && p.status === "fresh", 60_000, "sqlite incremental");
      const t0 = performance.now();
      await call("meta.refresh", { profileId: profile.id, database: "main", sessionId });
      await done;
      incr.push(performance.now() - t0);
    }
    record("10.sqlite", median(incr), { samples: incr });

    // #15.sqlite: cancel a CPU-bound statement after 200 ms; query.cancel → query.done(cancelled).
    const cancels = [];
    for (let i = 0; i < RUNS; i++) {
      const ex = await call("query.execute", { sessionId, sql: "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n) SELECT count(*) FROM n", options: { noHistory: true } });
      await sleep(200);
      const t0 = performance.now();
      await call("query.cancel", { executionId: ex.executionId });
      const d = await until((m, p) => m === "query.done" && p.executionId === ex.executionId, 30_000, "sqlite cancel", true);
      if (d.state !== "cancelled") throw new Error(`#15.sqlite: state ${d.state}`);
      cancels.push(performance.now() - t0);
    }
    record("15.sqlite", median(cancels), { samples: cancels });

    const t2 = await tier2Metric(sc, { dialect: "sqlite", profileId: profile.id, database: "main", sessionId });
    record("5.sqlite", t2.p95, t2);
    const fu = await fileEngineFindUsages(call, sessionId, "main", "sqlite");
    record("24.sqlite", fu.ms, { objectsScanned: fu.objectsScanned, hits: fu.hits, samples: fu.samples });
    const refresh = async () => {
      const done = until((m, p) => m === "meta.updated" && p.profileId === profile.id && p.status !== "refreshing", 60_000, "sqlite #20 refresh");
      await call("meta.refresh", { profileId: profile.id, database: "main", sessionId });
      await done;
    };
    const edit = await previewPatchMetric(sc, run, sessionId, {
      engine: "sqlite", refresh, select: "SELECT id, v, n FROM q_bench_edit ORDER BY id",
      setup: ["DROP TABLE IF EXISTS q_bench_edit", "CREATE TABLE q_bench_edit (id INTEGER PRIMARY KEY, v TEXT, n INTEGER); WITH RECURSIVE k(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM k WHERE i < 100) INSERT INTO q_bench_edit SELECT i, 'x', 1 FROM k;"],
    });
    record("20.sqlite", edit.ms, { samples: edit.samples });
    const imp = await importMetric(sc, run, sessionId, { engine: "sqlite", schema: "main", csv: writeImportCsv(dir) });
    record("23.sqlite", imp.ms, { rows: imp.rows, samples: imp.samples });

    // #21.sqlite (Phase D1): the fixture file compared with itself, read on two tabs (two connections) in parallel.
    const fixture = path.join(dir, "fixture.db");
    const second = await open(fixture, "fixture2");
    {
      const sides = { source: { sessionId, database: "main" }, target: { sessionId: second.sessionId, database: "main" } };
      await call("schemaCompare.run", sides); // warm-up
      const runs = [];
      let items = 0;
      for (let i = 0; i < 3; i++) {
        const t0 = performance.now();
        const r = await call("schemaCompare.run", sides);
        runs.push(performance.now() - t0);
        items = r.items.length;
        if (r.items.some((x) => x.class !== "identical")) throw new Error("#21.sqlite: the file differs from itself");
      }
      record("21.sqlite", median(runs), { objects: items, samples: runs.map((x) => Math.round(x)) });
    }

    // #22.sqlite: 100k × 10 against a copy with 1,000 changed rows, each table read on its own tab; the rowid key is proven
    // from the catalog (no scan). Sidecar memory delta ≤ 64 MB, as #22.
    {
      for (const sql of [
        "DROP TABLE IF EXISTS q_bench_dc_a; DROP TABLE IF EXISTS q_bench_dc_b;",
        "CREATE TABLE q_bench_dc_a (id INTEGER PRIMARY KEY, name TEXT, qty INTEGER, price REAL, ok INTEGER, born TEXT, at TEXT, code TEXT, note TEXT, ratio REAL);",
        `WITH RECURSIVE k(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM k WHERE i < 100000)
          INSERT INTO q_bench_dc_a SELECT i, 'name ' || i, i % 100, (i % 1000) + 0.25, i % 2, date('2026-01-01', '+' || (i % 365) || ' days'),
          datetime('2026-01-01', '+' || i || ' minutes'), 'C' || i, 'note ' || i, (i % 10) / 10.0 FROM k;`,
        "CREATE TABLE q_bench_dc_b (id INTEGER PRIMARY KEY, name TEXT, qty INTEGER, price REAL, ok INTEGER, born TEXT, at TEXT, code TEXT, note TEXT, ratio REAL);",
        "INSERT INTO q_bench_dc_b SELECT * FROM q_bench_dc_a; UPDATE q_bench_dc_b SET name = name || '!' WHERE id % 100 = 0;",
      ]) {
        const d = await run(sessionId, sql);
        if (d.error) throw new Error(`#22.sqlite setup: ${d.error.message}`);
      }
      for (const s of [{ id: profile.id, sessionId }, { id: second.profile.id, sessionId: second.sessionId }]) {
        const done = until((m, p) => m === "meta.updated" && p.profileId === s.id && p.status === "fresh", 120_000, "sqlite #22 refresh");
        await call("meta.refresh", { profileId: s.id, database: "main", sessionId: s.sessionId, full: true });
        await done;
      }
      const runs = [];
      let peak = 0;
      let rows = 0;
      for (let i = 0; i < 3; i++) {
        const before = rssMb(sc.child.pid);
        const timer = setInterval(() => { peak = Math.max(peak, rssMb(sc.child.pid) - before); }, 20);
        const t0 = performance.now();
        const st = await call("dataCompare.start", {
          source: { sessionId, database: "main", schema: "main", table: "q_bench_dc_a" },
          target: { sessionId: second.sessionId, database: "main", schema: "main", table: "q_bench_dc_b" },
        });
        const done = await until((m, p) => m === "dataCompare.progress" && p.compareId === st.compareId && p.done, 120_000, "sqlite data compare", true);
        runs.push(performance.now() - t0);
        clearInterval(timer);
        if (done.error) throw new Error(`#22.sqlite: ${done.error}`);
        rows = done.different;
        await call("query.close", { executionId: st.executionId }).catch(() => {});
      }
      if (rows !== 1000) throw new Error(`#22.sqlite: ${rows} differences, not 1,000`);
      record("22.sqlite", median(runs), { differences: rows, memoryDeltaMb: Math.round(peak), memoryGatePass: peak <= 64, samples: runs.map((x) => Math.round(x)) });
    }

    // #22b.sqlite (Phase D1 review): the same rows keyed on code, a text column no index serves: the key proof's GROUP BY
    // and the read's ORDER BY each sort the table (temp_store = MEMORY keeps the sorter in the sidecar). Time and memory.
    {
      for (const sql of [
        "DROP TABLE IF EXISTS q_bench_dc_c; DROP TABLE IF EXISTS q_bench_dc_d;",
        "CREATE TABLE q_bench_dc_c (code TEXT NOT NULL, id INTEGER, name TEXT, qty INTEGER, price REAL, ok INTEGER, born TEXT, at TEXT, note TEXT, ratio REAL);",
        "INSERT INTO q_bench_dc_c SELECT code, id, name, qty, price, ok, born, at, note, ratio FROM q_bench_dc_a;",
        "CREATE TABLE q_bench_dc_d (code TEXT NOT NULL, id INTEGER, name TEXT, qty INTEGER, price REAL, ok INTEGER, born TEXT, at TEXT, note TEXT, ratio REAL);",
        "INSERT INTO q_bench_dc_d SELECT code, id, name, qty, price, ok, born, at, note, ratio FROM q_bench_dc_b;",
      ]) {
        const d = await run(sessionId, sql);
        if (d.error) throw new Error(`#22b.sqlite setup: ${d.error.message}`);
      }
      for (const s of [{ id: profile.id, sessionId }, { id: second.profile.id, sessionId: second.sessionId }]) {
        const done = until((m, p) => m === "meta.updated" && p.profileId === s.id && p.status === "fresh", 120_000, "sqlite #22b refresh");
        await call("meta.refresh", { profileId: s.id, database: "main", sessionId: s.sessionId, full: true });
        await done;
      }
      const runs = [];
      let peak = 0;
      let rows = 0;
      for (let i = 0; i < 3; i++) {
        const before = rssMb(sc.child.pid);
        const timer = setInterval(() => { peak = Math.max(peak, rssMb(sc.child.pid) - before); }, 20);
        const t0 = performance.now();
        const st = await call("dataCompare.start", {
          source: { sessionId, database: "main", schema: "main", table: "q_bench_dc_c" },
          target: { sessionId: second.sessionId, database: "main", schema: "main", table: "q_bench_dc_d" }, key: ["code"],
        });
        const done = await until((m, p) => m === "dataCompare.progress" && p.compareId === st.compareId && p.done, 120_000, "sqlite data compare #22b", true);
        runs.push(performance.now() - t0);
        clearInterval(timer);
        if (done.error) throw new Error(`#22b.sqlite: ${done.error}`);
        rows = done.different;
        await call("query.close", { executionId: st.executionId }).catch(() => {});
      }
      if (rows !== 1000) throw new Error(`#22b.sqlite: ${rows} differences, not 1,000`);
      record("22b.sqlite", median(runs), { differences: rows, memoryDeltaMb: Math.round(peak), memoryGatePass: peak <= 64, samples: runs.map((x) => Math.round(x)) });
    }
  } finally {
    await sc.kill();
  }
}

/**
 * Phase D3 per-engine metrics for DuckDB (exposed with QUERITHM_DEV_ENGINES; the bench plays the shell and injects the
 * file grants itself). An empty file with writes allowed becomes a new database (DuckDbInstances), so files are made empty.
 */
async function duckdbMetrics() {
  console.log("duckdb metrics");
  const { canonicalPath, identityOf } = await import("../dev-bridge-grants.mjs");
  const sc = await startSidecar({ QUERITHM_DEV_ENGINES: "duckDb" });
  const { call, until, frames } = sc;
  const dir = canonicalPath(mkdtempSync(path.join(os.tmpdir(), "qbench-duckdb-"))); // the full path, as a grant must have it: a short TEMP (NAME~1) is refused
  sc.folders.push(dir);
  const newFile = (name) => {
    const p = path.join(dir, name);
    writeFileSync(p, "");
    return p;
  };
  const open = async (file, grantId) => {
    const profile = await call("profile.save", { id: "", name: path.basename(file), engine: "duckDb", auth: "none", location: "file", file: { grantId, displayName: path.basename(file) }, environment: "dev" });
    const { sessionId } = await call("session.open", { profileId: profile.id, fileGrant: { grantId, path: file, mode: "readWrite", identity: identityOf(file) } });
    return { profile, sessionId };
  };
  const run = async (sessionId, sql) => {
    const ex = await call("query.execute", { sessionId, sql, options: { noHistory: true } });
    return until((m, p) => m === "query.done" && p.executionId === ex.executionId, 120_000, "duckdb run", true);
  };
  try {
    // #11cold.duckdb: each sample a new tab on a new (empty) file: create, open, policy, SELECT 1 → first batch frame.
    const cold = [];
    for (let i = 0; i < 15; i++) {
      const { profile, sessionId } = await open(newFile(`cold${i}.duckdb`), `cold${i}`);
      const before = new Set(frames.keys());
      const t0 = performance.now();
      const ex = await call("query.execute", { sessionId, sql: "SELECT 1", options: { noHistory: true } });
      const d = await until((m, p) => m === "query.done" && p.executionId === ex.executionId, 30_000, "duckdb cold", true);
      if (d.error) throw new Error(`#11cold.duckdb: ${d.error.message}`);
      let f;
      for (let w = 0; w < 100 && !(f = [...frames.entries()].find(([k, v]) => !before.has(k) && v.firstAt)?.[1]); w++) await sleep(10);
      if (!f) throw new Error("#11cold.duckdb: no batch frame");
      cold.push(f.firstAt - t0);
      await call("session.close", { sessionId, force: true });
      await call("profile.delete", { profileId: profile.id });
    }
    record("11cold.duckdb", median(cold), { samples: cold.map((x) => Math.round(x * 10) / 10) });

    // The schema for #9 / #10: 600 tables × 15 columns, 150 views (DuckDB has no triggers). The catalog is the file's name.
    const { profile, sessionId } = await open(newFile("fixture.duckdb"), "fixture");
    const ddl = ["BEGIN TRANSACTION;"];
    for (let t = 1; t <= 600; t++) ddl.push(`CREATE TABLE t${t} (id INTEGER PRIMARY KEY, ${Array.from({ length: 14 }, (_, c) => `c${c} VARCHAR`).join(", ")});`);
    for (let v = 1; v <= 150; v++) ddl.push(`CREATE VIEW v${v} AS SELECT id, c0 FROM t${v} WHERE id > ${v};`);
    ddl.push("COMMIT;");
    const made = await run(sessionId, ddl.join("\n"));
    if (made.error) throw new Error(`duckdb fixture: ${made.error.message}`);
    const refreshed = until((m, p) => m === "meta.updated" && p.profileId === profile.id && p.status === "fresh" && p.full, 120_000, "duckdb full refresh");
    await call("meta.refresh", { profileId: profile.id, database: "fixture", full: true, sessionId });
    await refreshed;
    const snaps = [];
    let objects = 0;
    for (let i = 0; i < RUNS; i++) {
      const t0 = performance.now();
      const s = await call("meta.snapshot", { profileId: profile.id, database: "fixture", sessionId });
      snaps.push(performance.now() - t0);
      objects = s.objects.length;
    }
    record("9.duckdb", median(snaps), { objects, samples: snaps });

    const incr = [];
    for (let r = 0; r < RUNS; r++) {
      const changes = Array.from({ length: 10 }, (_, k) => `CREATE OR REPLACE VIEW v${k + 1} AS SELECT id, c0, c1 FROM t${k + 1} /* rev ${r} */;`).join("\n");
      await run(sessionId, changes);
      await sleep(300); // let the DDL-triggered refresh settle first
      const done = until((m, p) => m === "meta.updated" && p.profileId === profile.id && p.status === "fresh", 60_000, "duckdb incremental");
      const t0 = performance.now();
      await call("meta.refresh", { profileId: profile.id, database: "fixture", sessionId });
      await done;
      incr.push(performance.now() - t0);
    }
    record("10.duckdb", median(incr), { samples: incr });

    // #15.duckdb: cancel a CPU-bound statement after 200 ms; query.cancel → query.done(cancelled).
    const cancels = [];
    for (let i = 0; i < RUNS; i++) {
      const ex = await call("query.execute", { sessionId, sql: "SELECT count(*) FROM range(100000000000)", options: { noHistory: true } });
      await sleep(200);
      const t0 = performance.now();
      await call("query.cancel", { executionId: ex.executionId });
      const d = await until((m, p) => m === "query.done" && p.executionId === ex.executionId, 30_000, "duckdb cancel", true);
      if (d.state !== "cancelled") throw new Error(`#15.duckdb: state ${d.state}`);
      cancels.push(performance.now() - t0);
    }
    record("15.duckdb", median(cancels), { samples: cancels });

    // #23.duckdb: 100k × 10 CSV into a new table through the appender (batched INSERTs took 24 s here: bench/results 2026-10-31-13-07).
    const imp = await importMetric(sc, run, sessionId, { engine: "duckdb", schema: "main", csv: writeImportCsv(dir) });
    record("23.duckdb", imp.ms, { rows: imp.rows, samples: imp.samples });

    const t2 = await tier2Metric(sc, { dialect: "duckDb", profileId: profile.id, database: "fixture", sessionId });
    record("5.duckdb", t2.p95, t2);
    const fu = await fileEngineFindUsages(call, sessionId, "fixture", "duckdb");
    record("24.duckdb", fu.ms, { objectsScanned: fu.objectsScanned, hits: fu.hits, samples: fu.samples });
    const refresh = async () => {
      const done = until((m, p) => m === "meta.updated" && p.profileId === profile.id && p.status !== "refreshing", 60_000, "duckdb #20 refresh");
      await call("meta.refresh", { profileId: profile.id, database: "fixture", sessionId });
      await done;
    };
    const edit = await previewPatchMetric(sc, run, sessionId, {
      engine: "duckdb", refresh, select: "SELECT id, v, n FROM q_bench_edit ORDER BY id",
      setup: ["DROP TABLE IF EXISTS q_bench_edit", "CREATE TABLE q_bench_edit (id INTEGER PRIMARY KEY, v VARCHAR, n INTEGER); INSERT INTO q_bench_edit SELECT i, 'x', 1 FROM range(1, 101) t(i);"],
    });
    record("20.duckdb", edit.ms, { samples: edit.samples });
  } finally {
    await sc.kill();
  }
}

/**
 * Phase D6 per-engine metrics for CockroachDB, on the fixture's single secure
 * node (`docker compose -p querithm-fixture -f scripts/bench/docker/compose.yml --profile cockroach up -d --wait cockroach`).
 * The bench schema lives in a database of its own (qbench), dropped at the end. Triggers are left out of the #9 shape: each
 * is a schema change of its own on CockroachDB, and the 600 tables and 150 views already take minutes to create.
 */
async function cockroachMetrics() {
  console.log("cockroach metrics");
  const sc = await startSidecar();
  const { call, until, frames } = sc;
  const password = COCKROACH.password();
  const profileOf = (name, db = COCKROACH.db) => call("profile.save", { id: "", name, engine: "cockroachDb", host: COCKROACH.host, port: COCKROACH.port, auth: "password", username: COCKROACH.user, environment: "dev", tlsMode: "default", databaseDefault: db });
  try {
    const cold = [];
    for (let i = 0; i < 15; i++) {
      const profile = await profileOf(`Bench CockroachDB cold ${i}`);
      const { sessionId } = await call("session.open", { profileId: profile.id, secret: password });
      const before = new Set(frames.keys());
      const t0 = performance.now();
      const ex = await call("query.execute", { sessionId, sql: "SELECT 1", options: { noHistory: true } });
      const done = await until((m, p) => m === "query.done" && p.executionId === ex.executionId, 60_000, "cockroach cold", true);
      if (done.error) throw new Error(`#11b.crdb: ${done.error.message}`);
      let f;
      for (let w = 0; w < 100 && !(f = [...frames.entries()].find(([k, v]) => !before.has(k) && v.firstAt)?.[1]); w++) await sleep(10);
      if (!f) throw new Error("#11b.crdb: no batch frame");
      cold.push(f.firstAt - t0);
      await call("session.close", { sessionId, force: true });
      await call("profile.delete", { profileId: profile.id });
    }
    record("11b.crdb", median(cold), { samples: cold.map((x) => Math.round(x * 10) / 10) });

    const admin = await profileOf("Bench CockroachDB admin");
    const adminSession = (await call("session.open", { profileId: admin.id, secret: password })).sessionId;
    const runOn = async (sessionId, sql, limit = 1_800_000) => {
      const ex = await call("query.execute", { sessionId, sql, options: { noHistory: true } });
      const done = await until((m, p) => m === "query.done" && p.executionId === ex.executionId, limit, "cockroach run", true);
      if (done.error) throw new Error(`cockroach bench: ${done.error.message}`);
      return done;
    };

    // #15.crdb: cancel 200 ms into a running pg_sleep; query.cancel → query.done(cancelled); the connection is reused.
    const cancels = [];
    for (let i = 0; i < RUNS; i++) {
      const ex = await call("query.execute", { sessionId: adminSession, sql: "SELECT pg_sleep(30)", options: { noHistory: true } });
      await sleep(200);
      const t0 = performance.now();
      await call("query.cancel", { executionId: ex.executionId });
      const d = await until((m, p) => m === "query.done" && p.executionId === ex.executionId, 30_000, "cockroach cancel", true);
      if (d.state !== "cancelled") throw new Error(`#15.crdb: state ${d.state}`);
      cancels.push(Math.round((performance.now() - t0) * 10) / 10);
    }
    record("15.crdb", median(cancels), { samples: cancels });

    // #8.crdb: the tab's database list switches the session to defaultdb and back (a pool per database, as PostgreSQL),
    // after one switch each way warmed both pools; the overhead over a SELECT 1 round trip.
    {
      const rt = [];
      for (let i = 0; i < RUNS; i++) {
        const t0 = performance.now();
        await runOn(adminSession, "SELECT 1");
        rt.push(performance.now() - t0);
      }
      for (const db of ["defaultdb", COCKROACH.db]) await call("session.changeDatabase", { sessionId: adminSession, database: db });
      const sw = [];
      for (let i = 0; i < RUNS * 2; i++) {
        const t0 = performance.now();
        await call("session.changeDatabase", { sessionId: adminSession, database: i % 2 === 0 ? "defaultdb" : COCKROACH.db });
        sw.push(performance.now() - t0);
      }
      record("8.crdb", Math.max(0, median(sw) - median(rt)), { switchMedianMs: Math.round(median(sw) * 10) / 10, roundTripMedianMs: Math.round(median(rt) * 10) / 10 });
    }

    // #20.crdb / #23.crdb (lead review of D6: grid edit and import): the #20 and #23 shapes in the fixture database's public
    // schema; a DDL's catalog refresh is awaited untimed (the snapshot must hold the table before the edit or the import).
    {
      const has = async (name) => (await call("meta.snapshot", { profileId: admin.id, database: COCKROACH.db })).objects.some((o) => o.schema === "public" && o.name === name && o.columns?.length);
      const waitFor = async (name, present) => {
        for (let i = 0; i < 300; i++) {
          if ((await has(name)) === present) return;
          if (i % 20 === 0) await call("meta.refresh", { profileId: admin.id, database: COCKROACH.db });
          await sleep(100);
        }
        throw new Error(`cockroach bench: ${name} ${present ? "never reached" : "never left"} the snapshot`);
      };
      // A table left by an earlier run must leave the snapshot first: its old id would satisfy the wait below.
      await runOn(adminSession, "DROP TABLE IF EXISTS public.q_bench_edit");
      await waitFor("q_bench_edit", false);
      const edit = await previewPatchMetric(sc, runOn, adminSession, {
        engine: "cockroachDb", refresh: () => waitFor("q_bench_edit", true), select: "SELECT id, v, n FROM public.q_bench_edit ORDER BY id",
        setup: ["CREATE TABLE public.q_bench_edit (id INT8 PRIMARY KEY, v STRING, n INT8)",
          "INSERT INTO public.q_bench_edit SELECT i, 'x', 1 FROM generate_series(1, 100) AS g(i)"],
      });
      record("20.crdb", edit.ms, { samples: edit.samples });
      await runOn(adminSession, "DROP TABLE public.q_bench_edit");
      const imp = await importMetric(sc, runOn, adminSession, {
        engine: "cockroachDb", schema: "public", csv: writeImportCsv(tempFolder("qbench-crdb-")),
        dropped: (name) => waitFor(name, false), created: (name) => waitFor(name, true),
      });
      record("23.crdb", imp.ms, { rows: imp.rows, samples: imp.samples });
    }

    // #9.crdb / #10.crdb / #5.crdb on 600 tables × 15 columns and 150 views in the qbench database.
    await runOn(adminSession, "DROP DATABASE IF EXISTS qbench CASCADE; CREATE DATABASE qbench");
    const profile = await profileOf("Bench CockroachDB", "qbench");
    const { sessionId } = await call("session.open", { profileId: profile.id, secret: password });
    try {
      const cols = Array.from({ length: 14 }, (_, c) => `c${c} STRING`).join(", ");
      const created = performance.now();
      await runOn(sessionId, Array.from({ length: 600 }, (_, t) => `CREATE TABLE qb_t${t + 1} (id INT8 PRIMARY KEY, ${cols});`).join("\n"));
      await runOn(sessionId, Array.from({ length: 150 }, (_, v) => `CREATE VIEW qb_v${v + 1} AS SELECT id, c0 FROM qb_t${v + 1} WHERE id > ${v + 1};`).join("\n"));
      console.log(`  (bench schema created in ${Math.round((performance.now() - created) / 1000)} s)`);
      const refreshed = until((m, p) => m === "meta.updated" && p.profileId === profile.id && p.status === "fresh" && p.full, 900_000, "cockroach full refresh");
      await call("meta.refresh", { profileId: profile.id, database: "qbench", full: true });
      await refreshed;
      const snaps = [];
      let objects = 0;
      for (let i = 0; i < RUNS; i++) {
        const t0 = performance.now();
        const s = await call("meta.snapshot", { profileId: profile.id, database: "qbench" });
        snaps.push(performance.now() - t0);
        objects = s.objects.length;
      }
      record("9.crdb", median(snaps), { objects, samples: snaps.map((x) => Math.round(x * 10) / 10) });

      // The views are replaced through another profile (the admin's session on qbench): DDL refreshes only the profile that
      // ran it, so the timed refresh is the first to read the 10 changes (on the measured profile they raced it: 9 seen).
      const changer = (await call("session.open", { profileId: admin.id, secret: password, database: "qbench" })).sessionId;
      const incr = [];
      for (let r = 0; r < RUNS; r++) {
        await runOn(changer, Array.from({ length: 10 }, (_, k) => `CREATE OR REPLACE VIEW qb_v${k + 1} AS SELECT id, c0 FROM qb_t${k + 1} WHERE id > ${r + 100};`).join("\n"));
        const done = until((m, p) => m === "meta.updated" && p.profileId === profile.id && p.status === "fresh", 120_000, "cockroach incremental");
        const t0 = performance.now();
        await call("meta.refresh", { profileId: profile.id, database: "qbench" });
        const e = await done;
        incr.push(performance.now() - t0);
        if (e.changed < 10) throw new Error(`#10.crdb: the refresh saw ${e.changed} changed objects, not 10`);
      }
      record("10.crdb", median(incr), { samples: incr.map((x) => Math.round(x)) });
      await call("session.close", { sessionId: changer, force: true }).catch(() => {});

      const t2 = await tier2Metric(sc, { dialect: "cockroachDb", profileId: profile.id, database: "qbench", sessionId, table: "qb_t" });
      record("5.crdb", t2.p95, t2);

      // #21.crdb (lead review of D6: schema compare): qbench compared with itself, both sides read in parallel.
      {
        const a = await call("session.open", { profileId: profile.id, database: "qbench", secret: password });
        const b = await call("session.open", { profileId: profile.id, database: "qbench", secret: password });
        const sides = { source: { sessionId: a.sessionId, database: "qbench" }, target: { sessionId: b.sessionId, database: "qbench" } };
        await call("schemaCompare.run", sides); // warm-up
        const runs = [];
        let items = 0;
        for (let i = 0; i < 3; i++) {
          const t0 = performance.now();
          items = (await call("schemaCompare.run", sides)).items.length;
          runs.push(performance.now() - t0);
        }
        record("21.crdb", median(runs), { objects: items, samples: runs.map((x) => Math.round(x)) });
        await call("session.close", { sessionId: a.sessionId, force: true });
        await call("session.close", { sessionId: b.sessionId, force: true });
      }
    } finally {
      await call("session.close", { sessionId, force: true }).catch(() => {});
      await runOn(adminSession, "DROP DATABASE IF EXISTS qbench CASCADE").catch((e) => console.log(`  could not drop qbench: ${e.message}`));
    }
  } catch (e) {
    console.log(`  cockroach metrics failed: ${e.message}`);
    throw e;
  } finally {
    await sc.kill();
  }
}

/**
 * Phase D4 per-engine metrics for Oracle (exposed with QUERITHM_DEV_ENGINES), on the Docker fixture's Oracle Free
 * (`docker compose -p querithm-fixture -f scripts/bench/docker/compose.yml --profile oracle up -d --wait oracle`).
 * #11b.oracle: each sample a new profile, so a new physical connection (TCP, login, the product and identity reads every
 * open does), then `SELECT 1 FROM dual` to its first batch frame.
 */
async function oracleMetrics() {
  console.log("oracle metrics");
  const sc = await startSidecar({ QUERITHM_DEV_ENGINES: "oracle" });
  const { call, until, frames } = sc;
  const profileOf = (name) => call("profile.save", { id: "", name, engine: "oracle", host: ORACLE.host, port: ORACLE.port, auth: "password", username: ORACLE.user, environment: "dev", tlsMode: "disable", databaseDefault: ORACLE.service });
  try {
    const cold = [];
    for (let i = 0; i < 15; i++) {
      const profile = await profileOf(`Bench Oracle cold ${i}`);
      const { sessionId } = await call("session.open", { profileId: profile.id, secret: ORACLE.password });
      const before = new Set(frames.keys());
      const t0 = performance.now();
      const ex = await call("query.execute", { sessionId, sql: "SELECT 1 FROM dual", options: { noHistory: true } });
      const done = await until((m, p) => m === "query.done" && p.executionId === ex.executionId, 60_000, "oracle cold", true);
      if (done.error) throw new Error(`#11b.oracle: ${done.error.message}`);
      let f;
      for (let w = 0; w < 100 && !(f = [...frames.entries()].find(([k, v]) => !before.has(k) && v.firstAt)?.[1]); w++) await sleep(10);
      if (!f) throw new Error("#11b.oracle: no batch frame");
      cold.push(f.firstAt - t0);
      await call("session.close", { sessionId, force: true });
      await call("profile.delete", { profileId: profile.id });
    }
    record("11b.oracle", median(cold), { samples: cold.map((x) => Math.round(x * 10) / 10) });

    // #9.oracle / #10.oracle: the MySQL schema shape in the app user's own schema (600 tables × 15 columns, 150 views, 200
    // triggers), made in one PL/SQL block (DDL commits on its own) and dropped again at the end, so the fixture keeps no bench
    // objects. The refresh runs as the least-privileged user: every read goes through the ALL_* views.
    const profile = await profileOf("Bench Oracle");
    const { sessionId } = await call("session.open", { profileId: profile.id, secret: ORACLE.password });
    const run = async (sql) => {
      const ex = await call("query.execute", { sessionId, sql, options: { noHistory: true } });
      const done = await until((m, p) => m === "query.done" && p.executionId === ex.executionId, 900_000, "oracle run", true);
      if (done.error) throw new Error(`oracle bench schema: ${done.error.message}`);
      return done;
    };
    const dropAll = `BEGIN
  FOR o IN (SELECT object_name, object_type FROM user_objects WHERE SUBSTR(object_name, 1, 3) = 'QB_' AND object_type IN ('VIEW', 'TABLE') ORDER BY CASE object_type WHEN 'VIEW' THEN 0 ELSE 1 END) LOOP
    EXECUTE IMMEDIATE 'DROP ' || o.object_type || ' ' || o.object_name || CASE o.object_type WHEN 'TABLE' THEN ' CASCADE CONSTRAINTS PURGE' END;
  END LOOP;
END;
/`;
    // #15.oracle (D4 S13): cancel a running statement after 200 ms; query.cancel → query.done(cancelled). The break goes over
    // the command's own connection (OracleCommand.Cancel, ORA-01013), which stays open for the next run. The metric is a
    // running SELECT (a 10^10-row cartesian count), as #15 cancels a running query on the other engines. Two more shapes are
    // kept beside it: a busy PL/SQL loop, and DBMS_SESSION.SLEEP, which notices a break only between its sleep intervals
    // (§16 "Oracle cancel": seconds, whatever the client does).
    const cancelOf = async (sql) => {
      const out = [];
      for (let i = 0; i < RUNS; i++) {
        const ex = await call("query.execute", { sessionId, sql, options: { noHistory: true } });
        await sleep(200);
        const t0 = performance.now();
        await call("query.cancel", { executionId: ex.executionId });
        const d = await until((m, p) => m === "query.done" && p.executionId === ex.executionId, 30_000, "oracle cancel", true);
        if (d.state !== "cancelled") throw new Error(`#15.oracle: state ${d.state} for ${sql.slice(0, 40)}`);
        out.push(Math.round((performance.now() - t0) * 10) / 10);
      }
      return out;
    };
    const cancelSelect = await cancelOf("SELECT COUNT(*) FROM (SELECT 1 FROM dual CONNECT BY LEVEL <= 100000) a, (SELECT 1 FROM dual CONNECT BY LEVEL <= 100000) b");
    const cancelLoop = await cancelOf("DECLARE n PLS_INTEGER := 0; BEGIN LOOP n := MOD(n + 1, 1000); END LOOP; END;");
    const cancelSleep = await cancelOf("BEGIN DBMS_SESSION.SLEEP(30); END;");
    record("15.oracle", median(cancelSelect), { samples: cancelSelect, plsqlLoopMedianMs: median(cancelLoop), plsqlLoopSamples: cancelLoop, dbmsSessionSleepMedianMs: median(cancelSleep), dbmsSessionSleepSamples: cancelSleep });
    // #8.oracle: n/a — a connection reaches one service and schemas live inside it (§6 database-switching table), so there
    // is no database switch to time; ALTER SESSION SET CURRENT_SCHEMA is a schema change, not #8.
    results["8.oracle"] = { metric: "Oracle: database switch on an existing connection", unit: "ms", target: 20, value: null, pass: true, notApplicable: "one service per connection; no database switching (§6)" };
    console.log("  #8.oracle n/a: one service per connection; no database switching (§6)");
    await run(dropAll);
    const cols = Array.from({ length: 14 }, (_, c) => `c${c} VARCHAR2(40)`).join(", ");
    await run(`BEGIN
  FOR t IN 1 .. 600 LOOP EXECUTE IMMEDIATE 'CREATE TABLE qb_t' || t || ' (id NUMBER PRIMARY KEY, ${cols})'; END LOOP;
  FOR v IN 1 .. 150 LOOP EXECUTE IMMEDIATE 'CREATE VIEW qb_v' || v || ' AS SELECT id, c0 FROM qb_t' || v || ' WHERE id > ' || v; END LOOP;
  FOR g IN 1 .. 200 LOOP EXECUTE IMMEDIATE 'CREATE TRIGGER qb_tr' || g || ' BEFORE INSERT ON qb_t' || g || ' FOR EACH ROW BEGIN :NEW.c0 := :NEW.c1; END;'; END LOOP;
END;
/`);
    try {
      const refreshed = until((m, p) => m === "meta.updated" && p.profileId === profile.id && p.status === "fresh" && p.full, 900_000, "oracle full refresh");
      await call("meta.refresh", { profileId: profile.id, database: ORACLE.service, full: true });
      await refreshed;
      const snaps = [];
      const statuses = [];
      let objects = 0;
      for (let i = 0; i < RUNS; i++) {
        const t0 = performance.now();
        const s = await call("meta.snapshot", { profileId: profile.id, database: ORACLE.service });
        snaps.push(performance.now() - t0);
        statuses.push(s.status);
        objects = s.objects.length;
      }
      record("9.oracle", median(snaps), { objects, samples: snaps, statuses });

      const incr = [];
      for (let r = 0; r < RUNS; r++) {
        const changes = Array.from({ length: 10 }, (_, k) => `CREATE OR REPLACE VIEW qb_v${k + 1} AS SELECT id, c0, c1 FROM qb_t${k + 1} WHERE id > ${r};`).join("\n");
        await run(changes);
        await sleep(300); // let the DDL-triggered refresh settle first
        const done = until((m, p) => m === "meta.updated" && p.profileId === profile.id && p.status === "fresh", 120_000, "oracle incremental");
        const t0 = performance.now();
        await call("meta.refresh", { profileId: profile.id, database: ORACLE.service });
        const e = await done;
        incr.push(performance.now() - t0);
        if (e.changed < 10) throw new Error(`#10.oracle: the refresh saw ${e.changed} changed objects, not 10`);
      }
      record("10.oracle", median(incr), { samples: incr.map((x) => Math.round(x)) });

      // #5.oracle / #27.oracle (D4 S09): tier 2 on that snapshot, in the login's schema (unqualified names resolve there).
      const schema = ORACLE.user.toUpperCase();
      const t2 = await tier2Metric(sc, { dialect: "oracle", profileId: profile.id, database: ORACLE.service, sessionId, table: "qb_t", schema });
      record("5.oracle", t2.p95, t2);
      const pl = bigPlsqlTier2();
      const marks = ["(SELECT a.", "WHERE x.", "SET u."];
      const at = [];
      for (let i = 0; i < 60; i++) {
        let o = -1;
        for (let k = 0, n = 20 + i * 15; k <= n; k++) o = pl.indexOf(marks[i % 3], o + 1);
        at.push(o + marks[i % 3].length);
      }
      const plComp = [];
      let items = 0;
      for (const offset of at) {
        const t0 = performance.now();
        const r = await call("lang.complete", { docId: "bench-complete-oracle", text: pl, offset, dialect: "oracle", profileId: profile.id, database: ORACLE.service, schema });
        plComp.push(performance.now() - t0);
        items += r.length;
      }
      if (items === 0) throw new Error("#27.oracle: tier 2 offered no columns inside the package body");
      record("27.oracle", p95(plComp.slice(5)), { lines: pl.split("\n").length, samples: plComp.length, itemsPerCall: Math.round(items / at.length) });

      // #20.oracle / #23.oracle (D4 S10). Quoted lower-case names: the metrics' patch and CSV use them as written.
      const refresh = async () => {
        const done = until((m, p) => m === "meta.updated" && p.profileId === profile.id && p.status !== "refreshing", 300_000, "oracle refresh");
        await call("meta.refresh", { profileId: profile.id, database: ORACLE.service });
        await done;
      };
      const snapshotHas = async (table, present) => {
        for (let i = 0; i < 100; i++) {
          await refresh();
          const snap = await call("meta.snapshot", { profileId: profile.id, database: ORACLE.service });
          if (snap.objects.some((o) => o.name === table && (!present || o.columns?.length)) === present) return;
          await sleep(100);
        }
        throw new Error(`${table} never ${present ? "reached" : "left"} the Oracle snapshot`);
      };
      const edit = await previewPatchMetric(sc, (_, sql) => run(sql), sessionId, {
        engine: "oracle", refresh: () => snapshotHas("q_bench_edit", true), select: 'SELECT "id", "v", "n" FROM "q_bench_edit" ORDER BY "id"',
        setup: ['DROP TABLE IF EXISTS "q_bench_edit" PURGE', 'CREATE TABLE "q_bench_edit" ("id" NUMBER(10) PRIMARY KEY, "v" VARCHAR2(20), "n" NUMBER)',
          `INSERT INTO "q_bench_edit" SELECT level, 'x', 1 FROM dual CONNECT BY level <= 100`],
      });
      record("20.oracle", edit.ms, { samples: edit.samples });
      await run('DROP TABLE "q_bench_edit" PURGE');
      const imp = await importMetric(sc, (_, sql) => run(sql), sessionId, {
        engine: "oracle", schema, csv: writeImportCsv(tempFolder("qbench-oracle-")),
        dropSql: `DROP TABLE IF EXISTS ${schema}."q_bench_import" PURGE`, dropped: (t) => snapshotHas(t, false), created: (t) => snapshotHas(t, true),
      });
      record("23.oracle", imp.ms, { rows: imp.rows, samples: imp.samples });

      // #21.oracle (D4 S11): the app user's schema (600 tables, 150 views, 200 triggers) compared with itself, both sides
      // read in parallel on two sessions through the ALL_* views.
      {
        const a = await call("session.open", { profileId: profile.id, secret: ORACLE.password });
        const b = await call("session.open", { profileId: profile.id, secret: ORACLE.password });
        const sides = { source: { sessionId: a.sessionId, database: ORACLE.service, schema }, target: { sessionId: b.sessionId, database: ORACLE.service, schema } };
        await call("schemaCompare.run", sides); // warm-up (the first read of the dictionary views pays their hard parse)
        const runs = [];
        let items = 0;
        for (let i = 0; i < 3; i++) {
          const t0 = performance.now();
          const r = await call("schemaCompare.run", sides);
          runs.push(performance.now() - t0);
          items = r.items.length;
          if (r.items.some((x) => x.class !== "identical")) throw new Error("#21.oracle: the schema differs from itself");
        }
        record("21.oracle", median(runs), { objects: items, samples: runs.map((x) => Math.round(x)) });
        await call("session.close", { sessionId: a.sessionId, force: true });
        await call("session.close", { sessionId: b.sessionId, force: true });
      }

      // #22.oracle: 100k × 10 against a copy with 1,000 changed rows; sidecar memory delta ≤ 64 MB, as #22.
      {
        for (const sql of [
          "DROP TABLE IF EXISTS q_bench_dc_a PURGE",
          "DROP TABLE IF EXISTS q_bench_dc_b PURGE",
          "CREATE TABLE q_bench_dc_a (id NUMBER(10) PRIMARY KEY, name VARCHAR2(40), qty NUMBER(10), price NUMBER(10,2), ok NUMBER(1), born DATE, at TIMESTAMP(6), code VARCHAR2(12), note VARCHAR2(60), ratio BINARY_DOUBLE)",
          `INSERT /*+ APPEND */ INTO q_bench_dc_a SELECT level, 'name ' || level, MOD(level, 100), MOD(level, 1000) + 0.25, MOD(level, 2), DATE '2026-01-01' + MOD(level, 365),
             TIMESTAMP '2026-01-01 00:00:00' + NUMTODSINTERVAL(level, 'MINUTE'), 'C' || level, 'note ' || level, MOD(level, 10) / 10 FROM dual CONNECT BY level <= 100000`,
          "COMMIT",
          "CREATE TABLE q_bench_dc_b AS SELECT * FROM q_bench_dc_a",
          "ALTER TABLE q_bench_dc_b ADD PRIMARY KEY (id)",
          "UPDATE q_bench_dc_b SET name = name || '!' WHERE MOD(id, 100) = 0",
          "COMMIT",
        ]) await run(sql);
        await snapshotHas("Q_BENCH_DC_B", true);
        const side = (table) => ({ sessionId, database: ORACLE.service, schema, table });
        const runs = [];
        let peak = 0;
        let rows = 0;
        for (let i = 0; i < 3; i++) {
          const before = rssMb(sc.child.pid);
          const timer = setInterval(() => { peak = Math.max(peak, rssMb(sc.child.pid) - before); }, 20);
          const t0 = performance.now();
          const st = await call("dataCompare.start", { source: side("Q_BENCH_DC_A"), target: side("Q_BENCH_DC_B") });
          const done = await until((m, p) => m === "dataCompare.progress" && p.compareId === st.compareId && p.done, 300_000, "oracle data compare", true);
          runs.push(performance.now() - t0);
          clearInterval(timer);
          if (done.error) throw new Error(`#22.oracle: ${done.error}`);
          rows = done.different;
          await call("query.close", { executionId: st.executionId }).catch(() => {});
        }
        if (rows !== 1000) throw new Error(`#22.oracle: ${rows} differences, not 1,000`);
        record("22.oracle", median(runs), { differences: rows, memoryDeltaMb: Math.round(peak), memoryGatePass: peak <= 64, samples: runs.map((x) => Math.round(x)) });
        await run("DROP TABLE q_bench_dc_a PURGE");
        await run("DROP TABLE q_bench_dc_b PURGE");
      }

      // #24.oracle: find usages of ID in QB_T2 … QB_T8 (each has a view reading it) plus 5 open tabs, definitions cached first.
      {
        await refresh();
        const tab = Array.from({ length: 200 }, (_, i) => `SELECT o.*, ${i} AS n FROM qb_t${(i % 8) + 1} o WHERE o.id > ${i};`).join("\n");
        const tabs = Array.from({ length: 5 }, (_, i) => ({ tabId: `bench${i}`, title: `Bench${i}.sql`, text: tab }));
        const args = (n) => ({ sessionId, database: ORACLE.service, target: { kind: "column", schema, name: `QB_T${n}`, column: "ID" }, tabs });
        await call("refactor.findUsages", args(1)); // fills the definition cache
        const cold = [];
        let last;
        for (let i = 2; i <= 8; i++) {
          const t0 = performance.now();
          last = await call("refactor.findUsages", args(i));
          cold.push(performance.now() - t0);
        }
        if (!last.hits.some((h) => h.object?.name === "QB_V8")) throw new Error("#24.oracle: the view reading QB_T8.ID was not found");
        record("24.oracle", median(cold), { objectsScanned: last.objectsScanned, hits: last.hits.length, samples: cold.map((x) => Math.round(x * 10) / 10) });
      }
    } finally {
      await run(dropAll);
    }
  } catch (e) {
    console.log(`  oracle metrics failed: ${e.message}`);
    throw e;
  } finally {
    await sc.kill();
  }
}

/**
 * Phase D5 (lead review): ClickHouse's §14 ids through the RPC surface on the fixture:
 * #3 first batch of a 1M-row SELECT (the whole read beside it), #15 cancel of a running sum, #9 a full refresh of 600 × 15
 * and #9b an ordinary refresh after one of them changed. The bench database is made and dropped here.
 */
async function clickhouseMetrics() {
  console.log("clickhouse metrics");
  const sc = await startSidecar();
  const { call, until, frames } = sc;
  const BENCH_DB = "q_bench_ch";
  const profileOf = (name, db) => call("profile.save", { id: "", name, engine: "clickHouse", host: CLICKHOUSE.host, port: CLICKHOUSE.port, auth: "password", username: CLICKHOUSE.user, environment: "dev", tlsMode: "disable", databaseDefault: db });
  let failures = 0;
  const admin = await profileOf("Bench ClickHouse", CLICKHOUSE.db);
  const { sessionId } = await call("session.open", { profileId: admin.id, secret: CLICKHOUSE.password });
  const run = async (sql) => {
    const ex = await call("query.execute", { sessionId, sql, options: { noHistory: true } });
    const done = await until((m, p) => m === "query.done" && p.executionId === ex.executionId, 900_000, "clickhouse run", true);
    if (done.error) throw new Error(`clickhouse bench: ${done.error.message}`);
    return done;
  };
  try {
    const first = [];
    const whole = [];
    for (let i = 0; i < RUNS; i++) {
      const before = new Set(frames.keys());
      const t0 = performance.now();
      const ex = await call("query.execute", { sessionId, sql: "SELECT number, toString(number) FROM numbers(1000000)", options: { noHistory: true, maxRows: 0 } });
      const done = await until((m, p) => m === "query.done" && p.executionId === ex.executionId, 120_000, "clickhouse 1M", true);
      if (done.error) throw new Error(`#3.clickhouse: ${done.error.message}`);
      whole.push(performance.now() - t0);
      const f = [...frames.entries()].find(([k, v]) => !before.has(k) && v.firstAt)?.[1];
      if (!f) throw new Error("#3.clickhouse: no batch frame");
      first.push(f.firstAt - t0);
    }
    record("3.clickhouse", median(first), { samples: first.map((x) => Math.round(x)), wholeReadMedianMs: Math.round(median(whole)), wholeSamples: whole.map((x) => Math.round(x)) });

    const cancel = [];
    for (let i = 0; i < RUNS; i++) {
      const ex = await call("query.execute", { sessionId, sql: "SELECT sum(cityHash64(number)) FROM numbers(100000000000)", options: { noHistory: true } });
      await sleep(200);
      const t0 = performance.now();
      await call("query.cancel", { executionId: ex.executionId });
      let d;
      try {
        d = await until((m, p) => m === "query.done" && p.executionId === ex.executionId, 30_000, "clickhouse cancel", true);
      } catch (e) {
        d = { state: `no query.done (${e.message})` };
      }
      if (d.state !== "cancelled") {
        // Leave nothing running on the fixture: the 10^11-row sum would go on after the bench stops.
        await run("KILL QUERY WHERE query = 'SELECT sum(cityHash64(number)) FROM numbers(100000000000)' SYNC").catch(() => {});
        throw new Error(`#15.clickhouse: state ${d.state}`);
      }
      cancel.push(Math.round((performance.now() - t0) * 10) / 10);
    }
    record("15.clickhouse", median(cancel), { samples: cancel });

    await run(`DROP DATABASE IF EXISTS ${BENCH_DB} SYNC`);
    await run(`CREATE DATABASE ${BENCH_DB}`);
    const cols = Array.from({ length: 15 }, (_, c) => `c${c + 1} ${(c + 1) % 3 === 0 ? "Nullable(String)" : (c + 1) % 3 === 1 ? "UInt64" : "Decimal(18, 4)"}`).join(", ");
    for (let t = 0; t < 600; t++) await run(`CREATE TABLE ${BENCH_DB}.t${String(t).padStart(3, "0")} (${cols}) ENGINE = MergeTree ORDER BY c1`);
    try {
      const bench = await profileOf("Bench ClickHouse catalog", BENCH_DB);
      const opened = await call("session.open", { profileId: bench.id, secret: CLICKHOUSE.password });
      const full = [];
      for (let i = 0; i < RUNS; i++) {
        const done = until((m, p) => m === "meta.updated" && p.profileId === bench.id && p.status === "fresh" && p.full, 300_000, "clickhouse full refresh");
        const t0 = performance.now();
        await call("meta.refresh", { profileId: bench.id, database: BENCH_DB, full: true });
        await done;
        full.push(performance.now() - t0);
      }
      const snap = await call("meta.snapshot", { profileId: bench.id, database: BENCH_DB });
      if (snap.objects.length !== 600) throw new Error(`#9.clickhouse: ${snap.objects.length} objects, not 600`);
      record("9.clickhouse", median(full), { samples: full.map((x) => Math.round(x)), objects: snap.objects.length });
      const one = [];
      for (let i = 0; i < RUNS; i++) {
        await run(`ALTER TABLE ${BENCH_DB}.t${String(i).padStart(3, "0")} ADD COLUMN extra UInt8`);
        await sleep(300);
        const done = until((m, p) => m === "meta.updated" && p.profileId === bench.id && p.status === "fresh", 120_000, "clickhouse one changed");
        const t0 = performance.now();
        await call("meta.refresh", { profileId: bench.id, database: BENCH_DB });
        const e = await done;
        one.push(performance.now() - t0);
        if (e.changed != null && e.changed < 1) throw new Error(`#9b.clickhouse: the refresh saw ${e.changed} changed objects`);
      }
      record("9b.clickhouse", median(one), { samples: one.map((x) => Math.round(x)) });
      await call("session.close", { sessionId: opened.sessionId, force: true });
      await call("profile.delete", { profileId: bench.id });
    } finally {
      await run(`DROP DATABASE IF EXISTS ${BENCH_DB} SYNC`);
    }
    // #11cold.clickhouse: a new session's first statement on its own cold connection (lead review 2: the open now probes the
    // kill grant, and every physical open reads its identity).
    const cold = [];
    for (let i = 0; i < 15; i++) {
      const p = await profileOf(`Bench ClickHouse cold ${i}`, CLICKHOUSE.db);
      const { sessionId: s } = await call("session.open", { profileId: p.id, secret: CLICKHOUSE.password });
      const before = new Set(frames.keys());
      const t0 = performance.now();
      const ex = await call("query.execute", { sessionId: s, sql: "SELECT 1", options: { noHistory: true } });
      const done = await until((m, q) => m === "query.done" && q.executionId === ex.executionId, 60_000, "clickhouse cold", true);
      if (done.error) throw new Error(`#11cold.clickhouse: ${done.error.message}`);
      let f;
      for (let w = 0; w < 100 && !(f = [...frames.entries()].find(([k, v]) => !before.has(k) && v.firstAt)?.[1]); w++) await sleep(10);
      if (!f) throw new Error("#11cold.clickhouse: no batch frame");
      cold.push(f.firstAt - t0);
      await call("session.close", { sessionId: s, force: true });
      await call("profile.delete", { profileId: p.id });
    }
    record("11cold.clickhouse", median(cold), { samples: cold.map((x) => Math.round(x * 10) / 10) });

    // #16m.clickhouse: the monitor's probe and first tick (system.processes, metrics, events), from monitor.start.
    const firstTick = [];
    for (let i = 0; i < RUNS; i++) {
      const t0 = performance.now();
      const { monitorId } = await call("monitor.start", { profileId: admin.id, intervalMs: 1000 });
      // replay: a snapshot that arrives before monitor.start's reply still counts.
      await until((m, q) => m === "monitor.snapshot" && q.monitorId === monitorId && Array.isArray(q.sessions), 30_000, "clickhouse monitor", true);
      firstTick.push(performance.now() - t0);
      await call("monitor.stop", { monitorId });
    }
    record("16m.clickhouse", median(firstTick), { samples: firstTick.map((x) => Math.round(x)) });
  } catch (e) {
    console.log(`  clickhouse metrics failed: ${e.message}`);
    for (const k of ["3.clickhouse", "15.clickhouse", "9.clickhouse", "9b.clickhouse", "11cold.clickhouse", "16m.clickhouse"])
      if (!results[k]) results[k] = { metric: TARGETS[k][0], unit: TARGETS[k][1], target: TARGETS[k][2], value: null, error: String(e?.message ?? e), pass: false };
    failures++;
  } finally {
    await call("session.close", { sessionId, force: true }).catch(() => {});
    await call("profile.delete", { profileId: admin.id }).catch(() => {});
    await sc.kill();
  }
  // #9f.clickhouse: the system.functions read happens once per server version per sidecar, in the first refresh, so each
  // sample is a new sidecar: its first full refresh of a small database minus its second.
  try {
    const reads = [];
    const firsts = [];
    for (let i = 0; i < RUNS; i++) {
      const fresh = await startSidecar();
      try {
        const p = await fresh.call("profile.save", { id: "", name: "Bench ClickHouse functions", engine: "clickHouse", host: CLICKHOUSE.host, port: CLICKHOUSE.port, auth: "password", username: CLICKHOUSE.user, environment: "dev", tlsMode: "disable", databaseDefault: CLICKHOUSE.db });
        const refresh = async () => {
          const done = fresh.until((m, q) => m === "meta.updated" && q.profileId === p.id && q.status === "fresh" && q.full, 120_000, "clickhouse functions refresh");
          const t0 = performance.now();
          await fresh.call("meta.refresh", { profileId: p.id, database: CLICKHOUSE.db, full: true });
          await done;
          return performance.now() - t0;
        };
        const t0 = performance.now();
        await fresh.call("session.open", { profileId: p.id, secret: CLICKHOUSE.password });
        const first = (performance.now() - t0) + await refresh();
        const second = await refresh();
        firsts.push(first);
        reads.push(first - second);
      } finally {
        await fresh.kill();
      }
    }
    record("9f.clickhouse", median(reads), { samples: reads.map((x) => Math.round(x)), firstRefreshSamples: firsts.map((x) => Math.round(x)) });
  } catch (e) {
    console.log(`  clickhouse function-list metric failed: ${e.message}`);
    results["9f.clickhouse"] = { metric: TARGETS["9f.clickhouse"][0], unit: TARGETS["9f.clickhouse"][1], target: TARGETS["9f.clickhouse"][2], value: null, error: String(e?.message ?? e), pass: false };
    failures++;
  }
  return failures;
}

/**
 * Phase D8 per-engine metrics for Cassandra (docs/plans/cassandra.md §13), on the fixture (docker compose --profile cassandra).
 * The rows and tables stand there already (scripts/bench/docker/cassandra/seed): making 600 tables takes minutes in a normal
 * start. A step that breaks off names its metrics as failed, with the
 * reason, and the next ones still run; the returned list makes the whole run fail.
 */
async function cassandraMetrics() {
  console.log("cassandra metrics");
  const failed = [];
  const sessions = new Map(); // open ones → how to close them
  const step = async (ids, work) => {
    const before = new Set(sessions.keys());
    try {
      await work();
    } catch (e) {
      const why = String(e?.message ?? e);
      // A read the step left running would weigh on the numbers of the next one.
      for (const [id, close] of [...sessions]) if (!before.has(id)) await close().catch(() => {});
      ids = ids.filter((id) => !results[id]); // what was measured before it broke off stays
      for (const id of ids) results[id] = { metric: TARGETS[id][0], unit: TARGETS[id][1], target: TARGETS[id][2], value: null, error: why, pass: false };
      failed.push(...(ids.length ? ids : ["a step after its numbers"]));
      console.log(`  ${ids.map((id) => `#${id}`).join(", ") || "a step whose numbers stand above"} FAILED: ${why}`);
    }
  };
  const round = (list) => list.map((x) => Math.round(x * 10) / 10);
  const ALL_ROWS = "SELECT * FROM querithm_bench.rows_1m";
  const sc = await startSidecar();
  const { call, until, frames } = sc;

  const open = async (name, more = {}) => {
    const profile = await call("profile.save", { id: "", name: `Bench Cassandra ${name}`, engine: "cassandra", host: CASSANDRA.host, port: CASSANDRA.port, auth: "password", username: CASSANDRA.user, environment: "dev", tlsMode: "disable", ...more });
    const { sessionId } = await call("session.open", { profileId: profile.id, secret: CASSANDRA.password() });
    const close = async () => {
      sessions.delete(sessionId);
      await call("session.close", { sessionId, force: true });
      await call("profile.delete", { profileId: profile.id });
    };
    sessions.set(sessionId, close);
    return { profileId: profile.id, sessionId, close };
  };
  /** What is known of a run's frames once the first batch (`firstAt`) or the end (`endAt`) is there. */
  const frame = async (key, what, sql, timeoutMs = 30_000) => {
    for (const from = performance.now(); ; await new Promise((r) => setImmediate(r))) {
      if (frames.get(key)?.[what]) return frames.get(key);
      if (sc.ended()) throw sc.ended();
      if (performance.now() - from > timeoutMs) throw new Error(`no ${what === "firstAt" ? "rows" : "end of the rows"} within ${timeoutMs / 1000} s: ${sql}`);
    }
  };
  const start = async (sessionId, sql, options = {}) => {
    const t0 = performance.now();
    const { executionId, blocked } = await call("query.execute", { sessionId, sql, options: { noHistory: true, ...options } });
    if (blocked) throw new Error(`${sql} was not run: ${blocked.reason ?? JSON.stringify(blocked)}`);
    const key = frameKey(executionId);
    return {
      executionId, t0,
      done: (timeout = 120_000) => until((m, p) => m === "query.done" && p.executionId === executionId, timeout, `the end of ${sql}`, true),
      // Batches (data socket) and query.done (stdout) travel separately, so the frames are waited for by themselves.
      first: async () => (await frame(key, "firstAt", sql)).firstAt - t0,
      lastFrame: () => frame(key, "endAt", sql),
    };
  };
  /** Runs to the end; throws when the run did not succeed. */
  const run = async (sessionId, sql, options) => {
    const r = await start(sessionId, sql, options);
    const d = await r.done();
    if (d.state !== "done") throw new Error(`${sql}: ${d.error?.message ?? d.state}`);
    return { ...r, ms: performance.now() - r.t0 };
  };
  const firstBatchOf = async (sessionId, sql) => (await run(sessionId, sql)).first();
  const refresh = async (profileId, database, full) => {
    const done = until((m, p) => m === "meta.updated" && p.profileId === profileId && p.database === database && (p.status === "error" || (p.status === "fresh" && (p.full || !full))), 120_000, `the refresh of ${database}`);
    const t0 = performance.now();
    await call("meta.refresh", { profileId, database, full });
    const e = await done;
    if (e.status === "error") throw new Error(`the refresh of ${database} failed: ${e.error ?? "no reason"}`);
    return { ms: performance.now() - t0, changed: e.changed };
  };
  /** A session on a keyspace of `tables` tables of 15 columns, its first refresh done (it opens the connection; not timed). */
  const onTables = async (tables, name, more) => {
    const s = await open(name, { databaseDefault: `querithm_${tables}`, ...more });
    await refresh(s.profileId, `querithm_${tables}`, true);
    const { objects } = await call("meta.snapshot", { profileId: s.profileId, database: `querithm_${tables}` });
    if (objects.length !== tables || objects.some((o) => o.columns.length !== 15)) throw new Error(`querithm_${tables} holds ${objects.length} tables, or tables without 15 columns: start the fixture again, it repairs its seed`);
    return s;
  };

  try {
    /** The whole 1,000,000-row read, several times: the first batch, the end, and the sidecar's memory meanwhile. */
    const wholeReads = async (sessionId, runs) => {
      // Once before, untimed: every row arrives.
      const { tableFromIPC } = await import("apache-arrow");
      let rows = 0;
      sc.onBatch = (_, payload) => { rows += tableFromIPC(new Uint8Array(payload)).numRows; };
      try {
        await (await run(sessionId, ALL_ROWS, { maxRows: 0 })).lastFrame();
      } finally {
        sc.onBatch = null; // left on, it would weigh on every later number
      }
      if (rows !== 1_000_000) throw new Error(`the read of rows_1m brought ${rows} rows, not 1,000,000`);
      const [first, whole, memory] = [[], [], []];
      for (let i = 0; i < runs; i++) {
        const before = rssMb(sc.child.pid);
        let peak = before;
        const timer = setInterval(() => { peak = Math.max(peak, rssMb(sc.child.pid)); }, 20);
        const r = await run(sessionId, ALL_ROWS, { maxRows: 0 }).finally(() => clearInterval(timer));
        first.push(await r.first());
        whole.push(r.ms);
        memory.push({ before: Math.round(before), peak: Math.round(peak) });
      }
      return { first, extra: { samples: round(first), wholeReadMedianMs: Math.round(median(whole)), wholeSamples: whole.map((x) => Math.round(x)), sidecarMemoryMb: memory } };
    };
    await step(["3.cassandra"], async () => {
      const s = await open("rows");
      const { first, extra } = await wholeReads(s.sessionId, RUNS);
      record("3.cassandra", median(first), extra);
      await s.close();
    });

    // #15: also when the server is done with the read: its pool of read threads is asked, on another connection, until none is busy.
    await step(["15.cassandra"], async () => {
      const s = await open("cancel");
      const watch = await open("watch");
      const reading = async () => {
        const r = await run(watch.sessionId, "SELECT name FROM system_views.thread_pools WHERE name = 'ReadStage' AND active_tasks > 0 ALLOW FILTERING");
        return (await r.lastFrame()).batches > 0;
      };
      await reading();
      const [cancels, server] = [[], []];
      let seen = 0;
      for (let i = 0; i < RUNS; i++) {
        const r = await start(s.sessionId, ALL_ROWS, { maxRows: 0 });
        await r.first();
        for (const end = performance.now() + 200; performance.now() < end;) if (await reading()) seen++;
        const t0 = performance.now();
        await call("query.cancel", { executionId: r.executionId });
        const d = await r.done(30_000);
        if (d.state !== "cancelled") throw new Error(`the read ended as ${d.state}: ${d.error?.message ?? ""}`);
        cancels.push(performance.now() - t0);
        // Idle when three looks in a row see no busy thread; the first of them counts.
        let idle = 0, since = 0;
        while (idle < 3) {
          if (performance.now() - t0 > 30_000) throw new Error("the server still reads 30 s after the cancel");
          if (await reading()) idle = 0;
          else if (idle++ === 0) since = performance.now() - t0;
        }
        server.push(since);
      }
      record("15.cassandra", median(cancels), { samples: round(cancels), ...(seen ? { serverIdleAfterMs: round(server) } : { serverIdle: "not visible: no look at the server's read threads found one busy during the reads" }), busyLooks: seen });
      await s.close();
      await watch.close();
    });

    await step(["9.cassandra", "9b.cassandra", "5.cassandra"], async () => {
      const admin = await open("changes");
      // #9b adds a column to each of these and drops it again. A run that was killed there left one behind.
      const altered = Array.from({ length: RUNS }, (_, i) => `querithm_600.t${String(i + 1).padStart(3, "0")}`);
      const alter = (table, change) => run(admin.sessionId, `ALTER TABLE ${table} ${change}`, { confirmedDestructive: true });
      for (const t of altered) await alter(t, "DROP IF EXISTS extra");
      const s = await onTables(600, "tables");
      const full = [];
      for (let i = 0; i < RUNS; i++) full.push((await refresh(s.profileId, "querithm_600", true)).ms);
      record("9.cassandra", median(full), { samples: round(full), tables: 600 });

      await step(["9b.cassandra"], async () => {
        const [one, kept] = [[], []];
        try {
          for (const t of altered)
            for (const change of ["ADD extra int", "DROP extra"]) {
              await alter(t, change);
              const r = await refresh(s.profileId, "querithm_600", false);
              if (r.changed !== 1) throw new Error(`the refresh after ${change} on ${t} saw ${r.changed} changed objects, not 1`);
              one.push(r.ms);
            }
        } finally {
          // The tables end as they were made, or the fixture's next start makes them again.
          for (const t of altered) await alter(t, "DROP IF EXISTS extra").catch((e) => { kept.push(t); console.log(`  ${t} may keep its extra column: ${e.message}`); });
        }
        if (kept.length) throw new Error(`the extra column could not be dropped from ${kept.join(", ")}`);
        record("9b.cassandra", median(one), { samples: round(one) });
      });

      await step(["5.cassandra"], async () => {
        await refresh(s.profileId, "querithm_600", true);
        const t = await cassandraTier2(call, s);
        record("5.cassandra", t.p95, t);
      });
      await s.close();
      await admin.close();
    });

    const cold = async (n, name, more) => {
      const times = [];
      for (let i = 0; i < n; i++) {
        const s = await open(`${name} ${i}`, more);
        times.push(await firstBatchOf(s.sessionId, "SELECT key FROM system.local"));
        await s.close();
      }
      return times;
    };
    await step(["11cold.cassandra"], async () => {
      const times = await cold(15, "cold");
      record("11cold.cassandra", median(times), { samples: round(times) });
    });

    const away = async (relay) => {
      const tripsOf = async (work) => { const before = relay.trips(); const value = await work(); return { value, trips: relay.trips() - before }; };
      const s = await open("away", { port: relay.port });
      const small = "SELECT * FROM querithm_bench.rows_1m WHERE bucket = 1 LIMIT 100";
      await run(s.sessionId, small); // opens the connection
      const firsts = [];
      for (let i = 0; i < RUNS * 3; i++) firsts.push(await tripsOf(() => firstBatchOf(s.sessionId, small)));
      const colds = await tripsOf(() => cold(RUNS, "away cold", { port: relay.port }));
      record("11lat.cassandra", median(firsts.map((f) => f.value)), { samples: round(firsts.map((f) => f.value)), roundTrips: firsts.at(-1).trips, coldMedianMs: Math.round(median(colds.value)), coldRoundTrips: colds.trips / RUNS });
      await s.close();
      for (const [id, tables] of [["9lat15.cassandra", 15], ["9lat.cassandra", 600]]) {
        const t = await onTables(tables, `away ${tables}`, { port: relay.port });
        const [full, unchanged] = [[], []];
        for (let i = 0; i < RUNS; i++) {
          full.push(await tripsOf(() => refresh(t.profileId, `querithm_${tables}`, true)));
          unchanged.push(await tripsOf(() => refresh(t.profileId, `querithm_${tables}`, false)));
        }
        const ms = (list) => list.map((x) => x.value.ms);
        record(id, median(ms(full)), { samples: round(ms(full)), roundTrips: full.at(-1).trips, unchangedMedianMs: Math.round(median(ms(unchanged))), unchangedRoundTrips: unchanged.at(-1).trips });
        await t.close();
      }
    };
    // The node 10 ms away. How often the sidecar asked is counted too: what a refresh costs on another network follows from it.
    await step(["11lat.cassandra", "9lat.cassandra", "9lat15.cassandra"], async () => {
      const relay = await latencyRelay(CASSANDRA.host, CASSANDRA.port, 10);
      try {
        await away(relay);
      } finally {
        relay.close();
      }
    });
    // Cassandra 5.0 takes TLS only: the same table once more, its certificate checked in full.
    await step(["3tls.cassandra"], async () => {
      const more = { port: CASSANDRA.tlsPort, tlsMode: "verifyFull", caPath: await authorityFile(CASSANDRA.host, CASSANDRA.tlsPort, path.join(sc.dataDir, "cassandra-ca.pem")) };
      const s = await open("TLS", more);
      const { first, extra } = await wholeReads(s.sessionId, 3);
      const times = await cold(RUNS, "TLS cold", more);
      record("3tls.cassandra", median(first), { ...extra, coldMedianMs: Math.round(median(times)), coldSamples: round(times) });
      await s.close();
    });
  } finally {
    await sc.kill();
  }
  return failed;
}

/**
 * #5.cassandra: tier 2 through the host at 60 places over a 10,000-line script on the 600 tables, each time in a statement being
 * typed there, in a text that is new, as the webview sends it (CqlTimingTests asks the same in process). The first request reads the
 * whole script and is told apart; the next four are dropped too, as in tier2Metric.
 */
async function cassandraTier2(call, { profileId, sessionId }) {
  const table = (i) => `t${String((i % 600) + 1).padStart(3, "0")}`;
  const lines = Array.from({ length: 10_000 }, (_, i) =>
    i % 3 === 0 ? `SELECT c1, c4, c6 FROM ${table(i)} WHERE c1 = 'k${i}' AND c2 = ${i};\n`
    : i % 3 === 1 ? `UPDATE ${table(i)} SET c6 = 'a line of text', c9 = 'x' WHERE c1 = 'k' AND c2 = ${i} AND c3 = 0;\n`
    : `INSERT INTO ${table(i)} (c1, c2, c3, c6) VALUES ('it''s one', ${i}, 0, 'more');\n`);
  const samples = [];
  for (let i = 0; i < 60; i++) {
    const at = Math.floor((i * (lines.length - 1)) / 59);
    const inWhere = i % 2 === 0;
    const head = lines.slice(0, at).join("") + (inWhere ? `SELECT * FROM ${table(i)} WHERE ` : "SELECT * FROM ");
    const text = `${head}\n${lines.slice(at).join("")}`;
    const t0 = performance.now();
    const items = await call("lang.complete", { docId: "bench-tier2-cassandra", text, offset: head.length, dialect: "cql", profileId, database: "querithm_600", sessionId });
    samples.push(performance.now() - t0);
    const wanted = inWhere ? "c15" : "t001"; // the list of tables ends at 500 rows
    if (!items.some((x) => x.label === wanted)) throw new Error(`place ${i}: ${wanted} is not among the ${items.length} items`);
  }
  return { p95: p95(samples.slice(5)), medianMs: Math.round(median(samples.slice(5)) * 10) / 10, firstRequestMs: Math.round(samples[0]), lines: lines.length, scriptKb: Math.round(lines.join("").length / 1024), samples: samples.length };
}

/**
 * Phase D2 per-engine metrics for MySQL 8.4 (exposed with QUERITHM_DEV_ENGINES), on the Docker fixture. The fixture's
 * certificate is self-signed, so the profiles take the explicit Required downgrade, as the integration tests do.
 */
/** Phase D7: TiDB's engine metrics, as MySQL's (no triggers: TiDB has none). */
async function tidbMetrics() {
  console.log("tidb metrics");
  const sc = await startSidecar();
  const { call, until, frames } = sc;
  const profileOf = (name, db) => call("profile.save", { id: "", name, engine: "tiDb", host: TIDB.host, port: TIDB.port, auth: "password", username: TIDB.user, environment: "dev", tlsMode: "require", databaseDefault: db });
  const run = async (sessionId, sql) => {
    const ex = await call("query.execute", { sessionId, sql, options: { noHistory: true } });
    return until((m, p) => m === "query.done" && p.executionId === ex.executionId, 300_000, "tidb run", true);
  };
  try {
    const admin = await profileOf("Bench TiDB admin", "mysql");
    const { sessionId: adminSid } = await call("session.open", { profileId: admin.id, database: "mysql", secret: TIDB.password });
    const reset = await run(adminSid, `DROP DATABASE IF EXISTS ${TIDB.db}; CREATE DATABASE ${TIDB.db}; DROP DATABASE IF EXISTS q_bench_other; CREATE DATABASE q_bench_other;`);
    if (reset.error) throw new Error(`tidb fixture: ${reset.error.message}`);

    // #11cold.tidb: each sample a new profile, so a new physical connection: TCP, TLS, login, CONNECTION_ID(), SELECT 1.
    const cold = [];
    for (let i = 0; i < 15; i++) {
      const profile = await profileOf(`Bench TiDB cold ${i}`, TIDB.db);
      const { sessionId } = await call("session.open", { profileId: profile.id, database: TIDB.db, secret: TIDB.password });
      const before = new Set(frames.keys());
      const t0 = performance.now();
      const ex = await call("query.execute", { sessionId, sql: "SELECT 1", options: { noHistory: true } });
      await until((m, p) => m === "query.done" && p.executionId === ex.executionId, 30_000, "tidb cold", true);
      let f;
      for (let w = 0; w < 100 && !(f = [...frames.entries()].find(([k, v]) => !before.has(k) && v.firstAt)?.[1]); w++) await sleep(10);
      if (!f) throw new Error("#11cold.tidb: no batch frame");
      cold.push(f.firstAt - t0);
      await call("session.close", { sessionId, force: true });
      await call("profile.delete", { profileId: profile.id });
    }
    record("11cold.tidb", median(cold), { samples: cold.map((x) => Math.round(x * 10) / 10) });

    const profile = await profileOf("Bench TiDB", TIDB.db);
    const { sessionId } = await call("session.open", { profileId: profile.id, database: TIDB.db, secret: TIDB.password });
    await run(sessionId, "SELECT 1");
    const switches = [];
    for (let i = 0; i < RUNS * 2; i++) {
      const t0 = performance.now();
      await call("session.changeDatabase", { sessionId, database: i % 2 === 0 ? "q_bench_other" : TIDB.db });
      switches.push(performance.now() - t0);
    }
    if ((await call("session.state", { sessionId })).database !== TIDB.db) await call("session.changeDatabase", { sessionId, database: TIDB.db });
    record("8.tidb", median(switches), { samples: switches });

    // The schema for #9 / #10 / #5: 600 tables × 15 columns and 150 views (TiDB has no triggers).
    const ddl = [];
    for (let t = 1; t <= 600; t++) ddl.push(`CREATE TABLE t${t} (id INT PRIMARY KEY, ${Array.from({ length: 14 }, (_, c) => `c${c} VARCHAR(40)`).join(", ")});`);
    for (let v = 1; v <= 150; v++) ddl.push(`CREATE VIEW v${v} AS SELECT id, c0 FROM t${v} WHERE id > ${v};`);
    for (let k = 0; k < ddl.length; k += 100) {
      const made = await run(sessionId, ddl.slice(k, k + 100).join("\n"));
      if (made.error) throw new Error(`tidb fixture: ${made.error.message}`);
    }
    const refreshed = until((m, p) => m === "meta.updated" && p.profileId === profile.id && p.status === "fresh" && p.full, 300_000, "tidb full refresh");
    await call("meta.refresh", { profileId: profile.id, database: TIDB.db, full: true });
    await refreshed;
    const snaps = [];
    let objects = 0;
    for (let i = 0; i < RUNS; i++) {
      const t0 = performance.now();
      const s = await call("meta.snapshot", { profileId: profile.id, database: TIDB.db });
      snaps.push(performance.now() - t0);
      objects = s.objects.length;
    }
    record("9.tidb", median(snaps), { objects, samples: snaps });

    const incr = [];
    for (let r = 0; r < RUNS; r++) {
      const changes = Array.from({ length: 10 }, (_, k) => `CREATE OR REPLACE VIEW v${k + 1} AS SELECT id, c0, c1 FROM t${k + 1} WHERE id > ${r};`).join("\n");
      await run(sessionId, changes);
      await sleep(300);
      const done = until((m, p) => m === "meta.updated" && p.profileId === profile.id && p.status === "fresh", 60_000, "tidb incremental");
      const t0 = performance.now();
      await call("meta.refresh", { profileId: profile.id, database: TIDB.db });
      await done;
      incr.push(performance.now() - t0);
    }
    record("10.tidb", median(incr), { samples: incr });

    // #15.tidb: cancel SELECT SLEEP(30) after 200 ms; query.cancel → query.done(cancelled), through Querithm's KILL QUERY.
    const cancels = [];
    for (let i = 0; i < RUNS; i++) {
      const ex = await call("query.execute", { sessionId, sql: "SELECT SLEEP(30)", options: { noHistory: true } });
      await sleep(200);
      const t0 = performance.now();
      await call("query.cancel", { executionId: ex.executionId });
      const d = await until((m, p) => m === "query.done" && p.executionId === ex.executionId, 30_000, "tidb cancel", true);
      if (d.state !== "cancelled") throw new Error(`#15.tidb: state ${d.state}`);
      cancels.push(performance.now() - t0);
    }
    record("15.tidb", median(cancels), { samples: cancels });

    const t2 = await tier2Metric(sc, { dialect: "mySql", profileId: profile.id, database: TIDB.db, sessionId });
    record("5.tidb", t2.p95, t2);
  } finally {
    await sc.kill();
  }
}

async function mysqlMetrics() {
  console.log("mysql metrics");
  const sc = await startSidecar({ QUERITHM_DEV_ENGINES: "mySql" });
  const { call, until, frames } = sc;
  const profileOf = (name, db) => call("profile.save", { id: "", name, engine: "mySql", host: MYSQL.host, port: MYSQL.port, auth: "password", username: MYSQL.user, environment: "dev", tlsMode: "require", databaseDefault: db });
  const run = async (sessionId, sql) => {
    const ex = await call("query.execute", { sessionId, sql, options: { noHistory: true } });
    return until((m, p) => m === "query.done" && p.executionId === ex.executionId, 300_000, "mysql run", true);
  };
  try {
    const admin = await profileOf("Bench MySQL admin", "mysql");
    const { sessionId: adminSid } = await call("session.open", { profileId: admin.id, database: "mysql", secret: MYSQL.password });
    const reset = await run(adminSid, `DROP DATABASE IF EXISTS ${MYSQL.db}; CREATE DATABASE ${MYSQL.db}; DROP DATABASE IF EXISTS q_bench_other; CREATE DATABASE q_bench_other;`);
    if (reset.error) throw new Error(`mysql fixture: ${reset.error.message}`);

    // #11cold.mysql: each sample a new profile, so a new physical connection: TCP, TLS, login, identity read, SELECT 1.
    const cold = [];
    for (let i = 0; i < 15; i++) {
      const profile = await profileOf(`Bench MySQL cold ${i}`, MYSQL.db);
      const { sessionId } = await call("session.open", { profileId: profile.id, database: MYSQL.db, secret: MYSQL.password });
      const before = new Set(frames.keys());
      const t0 = performance.now();
      const ex = await call("query.execute", { sessionId, sql: "SELECT 1", options: { noHistory: true } });
      await until((m, p) => m === "query.done" && p.executionId === ex.executionId, 30_000, "mysql cold", true);
      let f;
      for (let w = 0; w < 100 && !(f = [...frames.entries()].find(([k, v]) => !before.has(k) && v.firstAt)?.[1]); w++) await sleep(10);
      if (!f) throw new Error("#11cold.mysql: no batch frame");
      cold.push(f.firstAt - t0);
      await call("session.close", { sessionId, force: true });
      await call("profile.delete", { profileId: profile.id });
    }
    record("11cold.mysql", median(cold), { samples: cold.map((x) => Math.round(x * 10) / 10) });

    const profile = await profileOf("Bench MySQL", MYSQL.db);
    const { sessionId } = await call("session.open", { profileId: profile.id, database: MYSQL.db, secret: MYSQL.password });
    await run(sessionId, "SELECT 1"); // the session's connection exists before the switch is timed

    // #8.mysql: USE-equivalent switch on the same connection (COM_INIT_DB), there and back.
    const switches = [];
    for (let i = 0; i < RUNS * 2; i++) {
      const t0 = performance.now();
      await call("session.changeDatabase", { sessionId, database: i % 2 === 0 ? "q_bench_other" : MYSQL.db });
      switches.push(performance.now() - t0);
    }
    if ((await call("session.state", { sessionId })).database !== MYSQL.db) await call("session.changeDatabase", { sessionId, database: MYSQL.db });
    record("8.mysql", median(switches), { samples: switches });

    // The schema for #9 / #10: 600 tables × 15 columns, 150 views, 200 triggers (DDL commits on its own; no transaction).
    const ddl = [];
    for (let t = 1; t <= 600; t++) ddl.push(`CREATE TABLE t${t} (id INT PRIMARY KEY, ${Array.from({ length: 14 }, (_, c) => `c${c} VARCHAR(40)`).join(", ")});`);
    for (let v = 1; v <= 150; v++) ddl.push(`CREATE VIEW v${v} AS SELECT id, c0 FROM t${v} WHERE id > ${v};`);
    for (let g = 1; g <= 200; g++) ddl.push(`CREATE TRIGGER tr${g} AFTER INSERT ON t${g} FOR EACH ROW SET @x = NEW.id;`);
    for (let k = 0; k < ddl.length; k += 100) {
      const made = await run(sessionId, ddl.slice(k, k + 100).join("\n"));
      if (made.error) throw new Error(`mysql fixture: ${made.error.message}`);
    }
    const refreshed = until((m, p) => m === "meta.updated" && p.profileId === profile.id && p.status === "fresh" && p.full, 300_000, "mysql full refresh");
    await call("meta.refresh", { profileId: profile.id, database: MYSQL.db, full: true });
    await refreshed;
    const snaps = [];
    let objects = 0;
    for (let i = 0; i < RUNS; i++) {
      const t0 = performance.now();
      const s = await call("meta.snapshot", { profileId: profile.id, database: MYSQL.db });
      snaps.push(performance.now() - t0);
      objects = s.objects.length;
    }
    record("9.mysql", median(snaps), { objects, samples: snaps });

    const incr = [];
    for (let r = 0; r < RUNS; r++) {
      const changes = Array.from({ length: 10 }, (_, k) => `CREATE OR REPLACE VIEW v${k + 1} AS SELECT id, c0, c1 FROM t${k + 1} WHERE id > ${r};`).join("\n");
      await run(sessionId, changes);
      await sleep(300); // let the DDL-triggered refresh settle first
      const done = until((m, p) => m === "meta.updated" && p.profileId === profile.id && p.status === "fresh", 60_000, "mysql incremental");
      const t0 = performance.now();
      await call("meta.refresh", { profileId: profile.id, database: MYSQL.db });
      await done;
      incr.push(performance.now() - t0);
    }
    record("10.mysql", median(incr), { samples: incr });

    // #15.mysql: cancel SELECT SLEEP(30) after 200 ms; query.cancel → query.done(cancelled).
    const cancels = [];
    for (let i = 0; i < RUNS; i++) {
      const ex = await call("query.execute", { sessionId, sql: "SELECT SLEEP(30)", options: { noHistory: true } });
      await sleep(200);
      const t0 = performance.now();
      await call("query.cancel", { executionId: ex.executionId });
      const d = await until((m, p) => m === "query.done" && p.executionId === ex.executionId, 30_000, "mysql cancel", true);
      if (d.state !== "cancelled") throw new Error(`#15.mysql: state ${d.state}`);
      cancels.push(performance.now() - t0);
    }
    record("15.mysql", median(cancels), { samples: cancels });

    const t2 = await tier2Metric(sc, { dialect: "mySql", profileId: profile.id, database: MYSQL.db, sessionId });
    record("5.mysql", t2.p95, t2);
    const refresh = async () => {
      const done = until((m, p) => m === "meta.updated" && p.profileId === profile.id && p.database === MYSQL.db && p.status !== "refreshing", 120_000, "mysql refresh");
      await call("meta.refresh", { profileId: profile.id, database: MYSQL.db });
      await done;
    };
    // A DDL-triggered refresh can report "fresh" before the new table is read: wait until the snapshot has it.
    const inSnapshot = async (table) => {
      await refresh();
      for (let i = 0; i < 100; i++) {
        const snap = await call("meta.snapshot", { profileId: profile.id, database: MYSQL.db });
        if (snap.objects.some((o) => o.name === table && o.columns?.length)) return;
        await sleep(100);
      }
      throw new Error(`${table} never reached the MySQL snapshot`);
    };
    // The same race after a DROP: import.checkTarget refused "already exists" when it read the snapshot before the
    // DROP's refresh landed (CI, 2026-11-01: import.inspect of the 100k-row CSV finished first).
    const notInSnapshot = async (table) => {
      await refresh();
      for (let i = 0; i < 100; i++) {
        const snap = await call("meta.snapshot", { profileId: profile.id, database: MYSQL.db });
        if (!snap.objects.some((o) => o.name === table)) return;
        await sleep(100);
      }
      throw new Error(`${table} never left the MySQL snapshot`);
    };
    const edit = await previewPatchMetric(sc, run, sessionId, {
      engine: "mysql", refresh: () => inSnapshot("q_bench_edit"), select: "SELECT id, v, n FROM q_bench_edit ORDER BY id",
      setup: ["DROP TABLE IF EXISTS q_bench_edit", "CREATE TABLE q_bench_edit (id INT PRIMARY KEY, v VARCHAR(20), n INT)",
        "INSERT INTO q_bench_edit WITH RECURSIVE k(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM k WHERE i < 100) SELECT i, 'x', 1 FROM k"],
    });
    record("20.mysql", edit.ms, { samples: edit.samples });
    await run(sessionId, "DROP TABLE q_bench_edit");

    const imp = await importMetric(sc, run, sessionId, { engine: "mysql", schema: MYSQL.db, csv: writeImportCsv(tempFolder("qbench-mysql-")), dropped: notInSnapshot });
    record("23.mysql", imp.ms, { rows: imp.rows, samples: imp.samples });

    // #21.mysql: the fixture database compared with itself, both sides read in parallel on two sessions.
    {
      const a = await call("session.open", { profileId: profile.id, database: MYSQL.db, secret: MYSQL.password });
      const b = await call("session.open", { profileId: profile.id, database: MYSQL.db, secret: MYSQL.password });
      const sides = { source: { sessionId: a.sessionId, database: MYSQL.db }, target: { sessionId: b.sessionId, database: MYSQL.db } };
      await call("schemaCompare.run", sides); // warm-up
      const runs = [];
      let items = 0;
      for (let i = 0; i < 3; i++) {
        const t0 = performance.now();
        items = (await call("schemaCompare.run", sides)).items.length;
        runs.push(performance.now() - t0);
      }
      record("21.mysql", median(runs), { objects: items, samples: runs.map((x) => Math.round(x)) });
      await call("session.close", { sessionId: a.sessionId, force: true });
      await call("session.close", { sessionId: b.sessionId, force: true });
    }

    // #22.mysql: 100k × 10 against a copy with 1,000 changed rows; sidecar memory delta ≤ 64 MB, as #22.
    {
      for (const sql of [
        "DROP TABLE IF EXISTS q_bench_dc_a, q_bench_dc_b",
        "CREATE TABLE q_bench_dc_a (id INT PRIMARY KEY, name VARCHAR(40), qty INT, price DECIMAL(10,2), ok BOOLEAN, born DATE, at DATETIME, code VARCHAR(12), note VARCHAR(60), ratio DOUBLE)",
        // 100,000 ids from five digits (a recursive count to 100,000 needs a session setting, and each execute may take another pooled connection).
        `INSERT INTO q_bench_dc_a WITH RECURSIVE d(n) AS (SELECT 0 UNION ALL SELECT n + 1 FROM d WHERE n < 9),
          k(i) AS (SELECT 1 + a.n + 10 * b.n + 100 * c.n + 1000 * e.n + 10000 * f.n FROM d a, d b, d c, d e, d f)
          SELECT i, CONCAT('name ', i), i % 100, (i % 1000) + 0.25, i % 2, DATE_ADD('2026-01-01', INTERVAL i % 365 DAY), DATE_ADD('2026-01-01', INTERVAL i MINUTE), CONCAT('C', i), CONCAT('note ', i), (i % 10) / 10.0 FROM k`,
        "CREATE TABLE q_bench_dc_b LIKE q_bench_dc_a",
        "INSERT INTO q_bench_dc_b SELECT * FROM q_bench_dc_a",
        "UPDATE q_bench_dc_b SET name = CONCAT(name, '!') WHERE id % 100 = 0",
      ]) {
        const d = await run(sessionId, sql);
        if (d.error) throw new Error(`#22.mysql setup: ${d.error.message}`);
      }
      await inSnapshot("q_bench_dc_b");
      const side = (table) => ({ sessionId, database: MYSQL.db, schema: MYSQL.db, table });
      const runs = [];
      let peak = 0;
      let rows = 0;
      for (let i = 0; i < 3; i++) {
        const before = rssMb(sc.child.pid);
        const timer = setInterval(() => { peak = Math.max(peak, rssMb(sc.child.pid) - before); }, 20);
        const t0 = performance.now();
        const st = await call("dataCompare.start", { source: side("q_bench_dc_a"), target: side("q_bench_dc_b") });
        const done = await until((m, p) => m === "dataCompare.progress" && p.compareId === st.compareId && p.done, 120_000, "mysql data compare", true);
        runs.push(performance.now() - t0);
        clearInterval(timer);
        if (done.error) throw new Error(`#22.mysql: ${done.error}`);
        rows = done.different;
        await call("query.close", { executionId: st.executionId }).catch(() => {});
      }
      record("22.mysql", median(runs), { differences: rows, memoryDeltaMb: Math.round(peak), memoryGatePass: peak <= 64, samples: runs.map((x) => Math.round(x)) });
      await run(sessionId, "DROP TABLE q_bench_dc_a, q_bench_dc_b");
    }

    // #24.mysql: find usages of id in t2…t8 — every view and trigger of the fixture mentions id — plus 5 open tabs.
    {
      await refresh();
      const tab = Array.from({ length: 200 }, (_, i) => `SELECT o.*, ${i} AS n FROM t${(i % 8) + 1} o WHERE o.id > ${i};`).join("\n");
      const tabs = Array.from({ length: 5 }, (_, i) => ({ tabId: `bench${i}`, title: `Bench${i}.sql`, text: tab }));
      const args = (n) => ({ sessionId, database: MYSQL.db, target: { kind: "column", schema: MYSQL.db, name: `t${n}`, column: "id" }, tabs });
      await call("refactor.findUsages", args(1)); // fills the definition cache
      const cold = [];
      let last;
      for (let i = 2; i <= 8; i++) {
        const t0 = performance.now();
        last = await call("refactor.findUsages", args(i));
        cold.push(performance.now() - t0);
      }
      record("24.mysql", median(cold), { objectsScanned: last.objectsScanned, hits: last.hits.length, samples: cold.map((x) => Math.round(x * 10) / 10) });
    }
    await run(adminSid, `DROP DATABASE IF EXISTS ${MYSQL.db}; DROP DATABASE IF EXISTS q_bench_other;`);
  } finally {
    await sc.kill();
  }
}

/** #16: kill the parent with SIGKILL; the sidecar must be gone within 5 s (PDEATHSIG / getppid watch). */
async function orphanCheck() {
  if (process.platform === "win32") return;
  const token = randomBytes(8).toString("hex");
  const sock = path.join(os.tmpdir(), `qorph-${process.pid}.sock`);
  const parent = spawn(process.execPath, ["-e", `
    const { spawn } = require("node:child_process");
    const c = spawn(${JSON.stringify(sidecarBin())}, [], { env: { ...process.env, QUERITHM_TOKEN: "${token}", QUERITHM_SOCKET: ${JSON.stringify(sock)}, QUERITHM_PARENT_PID: String(process.pid), QUERITHM_DATA_DIR: ${JSON.stringify(tempFolder("qorph-"))} }, stdio: ["pipe", "ignore", "ignore"] });
    console.log(c.pid);
    setInterval(() => {}, 1000);
  `], { stdio: ["ignore", "pipe", "ignore"] });
  const childPid = Number(await new Promise((r) => parent.stdout.once("data", (d) => r(String(d).trim()))));
  await sleep(1500);
  process.kill(parent.pid, "SIGKILL");
  await sleep(5000);
  let alive = 0;
  try {
    process.kill(childPid, 0);
    alive = 1;
    process.kill(childPid, "SIGKILL");
  } catch { /* gone */ }
  record(16, alive);
}

async function uiMetrics() {
  console.log("ui metrics (dev bridge + headless Chrome)");
  const chrome = ["/usr/bin/google-chrome", "/usr/bin/chromium", "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome", "C:/Program Files/Google/Chrome/Application/chrome.exe"].find(existsSync);
  if (!chrome) return console.log("  skipped: no Chrome found");
  const { default: puppeteer } = await import("puppeteer-core");
  // build:web (tsc -b && vite build) without pnpm on PATH; a failed build must not measure an older dist/.
  // Ports as for the UI smoke (QUERITHM_UI_PORT / QUERITHM_BRIDGE_PORT), so a dev server already on 1420/1421 is not
  // what gets measured; the webview is built to dial the bridge's port.
  const uiPort = Number(process.env.QUERITHM_UI_PORT ?? 1420);
  const bridgePort = Number(process.env.QUERITHM_BRIDGE_PORT ?? 1421);
  for (const step of [[path.join(root, "node_modules", "typescript", "bin", "tsc"), "-b"], [path.join(path.dirname(fileURLToPath(import.meta.resolve("vite/package.json"))), "bin", "vite.js"), "build"]]) {
    const r = spawnSync(process.execPath, step, { cwd: root, stdio: "inherit", env: { ...process.env, VITE_BRIDGE_URL: `ws://127.0.0.1:${bridgePort}` } });
    if (r.status !== 0) throw new Error(`web build failed: ${path.basename(step[0])} ${step[1]} (${r.error?.message ?? "exit " + r.status})`);
  }
  const bridge = spawn(process.execPath, [path.join(root, "scripts", "dev-bridge.mjs")], { env: { ...process.env, QUERITHM_BENCH: "1", QUERITHM_SIDECAR: sidecarBin(), QUERITHM_BRIDGE_PORT: String(bridgePort), QUERITHM_UI_PORT: String(uiPort), QUERITHM_DATA_DIR: tempFolder("qbench-ui-") }, stdio: "ignore" });
  const preview = spawn(process.execPath, [path.join(path.dirname(fileURLToPath(import.meta.resolve("vite/package.json"))), "bin", "vite.js"), "preview", "--port", String(uiPort), "--strictPort", "--host", "127.0.0.1"], { cwd: root, stdio: "ignore" });
  await previewUp(uiPort);
  const browser = await puppeteer.launch({ executablePath: chrome, headless: true, args: ["--enable-precise-memory-info", "--js-flags=--expose-gc", "--window-size=1440,900"], defaultViewport: { width: 1440, height: 900 } });
  try {
    const page = await browser.newPage();
    const t0 = Date.now();
    await page.goto(`http://127.0.0.1:${uiPort}/?bench`, { waitUntil: "domcontentloaded" });
    await page.waitForSelector(".monaco-editor textarea", { timeout: 30_000 });
    await page.click(".monaco-editor");
    await page.keyboard.type("x");
    await page.waitForFunction(() => document.querySelector(".view-lines")?.textContent?.includes("x"), { timeout: 10_000 });
    record(1, Date.now() - t0, { note: "browser navigation → first keystroke rendered (app cold start: use --app)" });
    await page.waitForFunction(() => window.__bench?.ready === true, { timeout: 30_000 });
    // Bind the active tab to the fixture so tier 1 builds real items.
    await page.evaluate(async (m) => {
      const p = await window.__bench.setupFixture(m);
      return p;
    }, MSSQL);
    const typing = await page.evaluate(() => window.__bench.typing(200, 12000));
    record(3, p95(typing.work), { samples: typing.work.length, toPaintP95IncludingVsync: Math.round(p95(typing.toPaint) * 10) / 10 });
    const t1 = await page.evaluate(() => window.__bench.tier1(300, 12000));
    record(4, p95(t1), { samples: t1.length, schemaObjects: await page.evaluate(() => window.__tier1Objects ?? null) });
    const tabs = await page.evaluate(() => window.__bench.tabSwitch(50));
    record(7, p95(tabs), { samples: tabs.length });
    const tabs30 = await page.evaluate(() => window.__bench.tabSwitch30(50));
    record("7b", p95(tabs30), { samples: tabs30.length });
    const themes = await page.evaluate(() => window.__bench.themeSwitch30(3));
    const round1 = (a) => Math.round(a * 10) / 10;
    record("39switch", p95(themes.all), {
      samples: themes.all.length, tabs: themes.tabs, activeTabLines: themes.activeLines, withinModeP95: round1(p95(themes.within)), acrossModesP95: round1(p95(themes.across)),
      worstMs: round1(Math.max(...themes.all)), oneLineTabP95: themes.oneLine ? round1(p95(themes.oneLine.all)) : null,
    });
    await page.evaluate(() => window.gc?.());
    const big = await page.evaluate(() => window.__bench.bigResult(1_000_000, 40, 240));
    record(11, big.firstBatchMs, { fullFetchMs: big.fullFetchMs, rows: big.rows });
    // Frame intervals cannot go below one refresh (16.7 ms at 60 Hz): the gate is "no frame longer than one refresh".
    const refresh = median(big.scrollFrames);
    const longFrames = big.scrollFrames.filter((f) => f > refresh + 1.5).length;
    results[12] = { metric: TARGETS[12][0], unit: "ms", target: TARGETS[12][2], value: Math.round(p95(big.scrollFrames) * 10) / 10, refreshMs: Math.round(refresh * 10) / 10, longFrames, samples: big.scrollFrames.length, pass: p95(big.scrollFrames) <= refresh + 1.5 };
    console.log(`  #12 ${TARGETS[12][0]}: ${results[12].value} ms at a ${results[12].refreshMs} ms refresh, ${longFrames} long frame(s) ${results[12].pass ? "PASS" : "FAIL"}`);
    record(13, big.memoryDeltaBytes == null ? NaN : big.memoryDeltaBytes / 1024 / 1024);
    // #42 with the 1M-row grid still shown.
    const fonts = await page.evaluate(() => window.__bench.fontSwitch30(3));
    record(42, p95(fonts.all), {
      samples: fonts.all.length, tabs: fonts.tabs, activeTabLines: fonts.activeLines, grids: fonts.grids, status: fonts.status,
      worstMs: Math.round(Math.max(...fonts.all) * 10) / 10, firstLoadMs: fonts.firstLoad.map((x) => Math.round(x * 10) / 10),
    });
    record("42long", fonts.longTasksObserved ? fonts.longTasks.filter((d) => d > 50).length : NaN, { worstMs: fonts.longTasks.length ? Math.round(Math.max(...fonts.longTasks)) : 0 });
    await page.evaluate(() => window.gc?.());
    const chart = await page.evaluate(() => window.__bench.chartToggle(1_000_000, 3));
    record(34, median(chart.firstPaint), { rows: chart.rows, samples: chart.firstPaint });
    record("34frames", chart.longFrames, { frames: chart.frames.length, worstMs: Math.round(chart.worstFrameMs * 10) / 10 });
    await page.evaluate(() => window.gc?.());
    const lay = await page.evaluate(() => window.__bench.resultLayouts(500));
    record("37switch", median(lay.switchMs), { samples: lay.switchMs.map(Math.round) });
    record("37frames", lay.longFrames, { frames: lay.frames.length, worstMs: Math.round(lay.worstFrameMs * 10) / 10 });
    record("37mounted", lay.mounted, { sets: lay.sets });
    record("37memory", lay.memoryDeltaBytes == null ? NaN : lay.memoryDeltaBytes / 1024 / 1024);
    await page.evaluate(() => window.gc?.());
    const led = await page.evaluate(() => window.__bench.ledgerStrip(500));
    const r2 = (a) => Math.round(a * 100) / 100;
    record("37ledger", p95(led.passes), { passes: led.passes.length, worstMs: r2(Math.max(...led.passes)), rows: led.rows.join(" + ") });
    // Not revealed (End left the last chip out of view) fails the metric, whatever the time.
    record("37ledgerend", led.endRevealed ? median(led.endMs) : NaN, { samples: led.endMs.map(r2), stripMs: led.endStripMs.length ? r2(median(led.endStripMs)) : null, revealed: led.endRevealed });
    // No frame (no strip, or one that does not scroll) measured nothing: a fail, not a pass.
    record("37ledgerscroll", led.scrollFrames.length ? led.longScrollFrames : NaN, { frames: led.scrollFrames.length, worstMs: r2(led.worstScrollFrameMs) });
    // A ledger that never drew its 500 chips measured nothing: a fail.
    record("37ledgerlong", led.longTasksObserved && led.chips === led.sets ? led.longTasks.length : NaN, { worstMs: led.longTasks.length ? Math.round(Math.max(...led.longTasks)) : 0 });
    const { frames, left } = await page.evaluate(async () => {
      const ids = await window.__bench.startConcurrent(5, 60);
      let frames, left;
      // Ended here, not after their 60 s: an open stream keeps the result budget from clearing anything (#13budget).
      try { frames = await window.__bench.frameDrops(15_000); }
      finally { left = await window.__bench.stopConcurrent(ids); }
      return { frames, left };
    });
    if (left.length) console.log(`  #14: ${left.length} of its tabs did not settle within 15 s (still running, or a transaction state not "none") and stay open; one still running keeps #13budget from clearing results`);
    record(14, frames.filter((f) => f > 32).length, { frames: frames.length, worstMs: Math.max(...frames) });
    const flood = await page.evaluate(() => window.__bench.messageFlood(100_000, 2000));
    record("36frames", flood.longFrames, { ms: Math.round(flood.ms), state: flood.state, messages: flood.messages, frames: flood.frames, worstMs: Math.round(flood.worstFrameMs * 10) / 10 });
    record("36after", flood.framesOver100, { frames: flood.framesAfter, worstMs: Math.round(flood.worstFrameAfterMs), statisticsRows: flood.statistics });
    record("36dom", flood.elements, { statisticsRows: flood.statistics });
    // Both pass vacuously if the run did not end, Messages was not shown or STATISTICS TIME sent nothing: say so instead.
    if (flood.state !== "done" || flood.elements < 0 || flood.statistics < 100_000)
      throw new Error(`#36after / #36dom measured nothing: state ${flood.state}, Messages elements ${flood.elements}, statistics rows ${flood.statistics}`);
    const mon = await page.evaluate(() => window.__bench.monitorApply(500, 60));
    record("28ui", p95(mon.steady), { sessions: mon.sessions, tickBytes: mon.tickBytes, samples: mon.steady.length });
    record("28first", mon.first, { firstSnapshotBytes: mon.firstBytes });
    const dl = await page.evaluate(() => window.__bench.deadlockRender(200));
    record("30list", dl.listMs, { events: dl.events });
    record("30graph", median(dl.graph), { processes: dl.processes, samples: dl.graph });
    // The Explorer's synthetic 25k-object tree (§14 metric 33). A failure here is recorded and does not skip the ERD
    // metrics below.
    try {
      const ex = await page.evaluate(() => window.__bench.explorerTree(5));
      record("33expand", median(ex.expand), { objects: ex.objects, samples: ex.expand });
      // As for #12: p95 frame time against the measured refresh; renders counted to prove no render per frame.
      const refresh = median(ex.scroll);
      const longFrames = ex.scroll.filter((f) => f > refresh + 1.5).length;
      const pass = p95(ex.scroll) <= refresh + 1.5 && ex.renders <= Math.ceil((ex.steps * 37) / 24 / 16) + 2;
      results["33scroll"] = { metric: TARGETS["33scroll"][0], unit: "ms", target: TARGETS["33scroll"][2], value: Math.round(p95(ex.scroll) * 10) / 10, refreshMs: Math.round(refresh * 10) / 10, longFrames, renders: ex.renders, steps: ex.steps, pass };
      console.log(`  #33scroll ${TARGETS["33scroll"][0]}: ${results["33scroll"].value} ms at a ${results["33scroll"].refreshMs} ms refresh, ${longFrames} long frame(s), ${ex.renders} renders in ${ex.steps} steps ${pass ? "PASS" : "FAIL"}`);
      record("33patch", median(ex.patch), { samples: ex.patch });
      record("33search", p95(ex.search), { coldMs: Math.round(ex.searchCold * 10) / 10, samples: ex.search });
      record("33group", median(ex.group), { samples: ex.group });
      record("33collapse", median(ex.collapse), { samples: ex.collapse });
    } catch (e) {
      for (const k of ["33expand", "33scroll", "33patch", "33search", "33group", "33collapse"]) if (!results[k]) results[k] = { metric: TARGETS[k][0], unit: TARGETS[k][1], target: TARGETS[k][2], value: null, error: String(e?.message ?? e), pass: false };
      console.log(`  #33 Explorer tree bench failed: ${e?.message ?? e}`);
    }
    // Last: the diagram builds allocate a lot, which would otherwise show up as GC pauses in the samples above.
    const erd = await page.evaluate(() => window.__bench.erd(5));
    record(18, median(erd.hop), { tables: erd.hopNodes, samples: erd.hop });
    record(19, median(erd.whole), { tables: erd.wholeNodes, fks: erd.wholeEdges, samples: erd.whole });
    // #13budget, after everything timed (it allocates ~1.4 GB): ArrayBuffer backing stores after two collections, read
    // through CDP, once four more tabs each showed and hid a 1M-row result. Over the 512 MB budget, the hidden results
    // (these and the earlier metrics') must be released and actually freed: what the webview holds stays within it. Not
    // "minus before": the earlier results go too. The tabs close afterwards.
    const cdp = await page.createCDPSession();
    const heldMb = async () => {
      await cdp.send("HeapProfiler.collectGarbage");
      await sleep(500);
      await cdp.send("HeapProfiler.collectGarbage");
      return (await cdp.send("Runtime.getHeapUsage")).backingStorageSize / 1048576;
    };
    const beforeMb = await heldMb();
    const bud = await page.evaluate(() => window.__bench.resultBudget(4, 1_000_000));
    const afterMb = await heldMb();
    // Over target: say what still holds rows (CI could only report "1 released" on 2026-12-07/08).
    if (afterMb > TARGETS["13budget"][2] || bud.released < 3) {
      try { console.log(`  #13budget holdings: ${JSON.stringify(await page.evaluate(() => window.__bench.resultHoldings()))}`); }
      catch (e) { console.log(`  #13budget holdings could not be read: ${e?.message ?? e}`); }
    }
    await page.evaluate((ids) => window.__bench.closeTabs(ids), bud.tabs);
    record("13budget", afterMb, { beforeMb: Math.round(beforeMb), released: bud.released, gridsShown: bud.gridsShown });
    // Passes vacuously if nothing went over the budget or no grid was shown (nothing to hold): say so instead.
    if (bud.released < 3 || bud.gridsShown < 4) throw new Error(`#13budget measured nothing: ${bud.released} released, ${bud.gridsShown} grids shown`);
  } finally {
    await browser.close();
    preview.kill();
    bridge.kill();
  }
}

/**
 * Metrics 3.oracle / 4.oracle (D4 S06): typing and tier-1 completion in a 12k-line PL/SQL package body on a tab bound to
 * the Oracle fixture (the hidden engine exposed with QUERITHM_DEV_ENGINES), measured as metrics 3 and 4 are.
 */
async function oracleUiMetrics() {
  console.log("oracle ui metrics (dev bridge + headless Chrome)");
  const chrome = ["/usr/bin/google-chrome", "/usr/bin/chromium", "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome", "C:/Program Files/Google/Chrome/Application/chrome.exe"].find(existsSync);
  if (!chrome) return console.log("  skipped: no Chrome found");
  const { default: puppeteer } = await import("puppeteer-core");
  const uiPort = Number(process.env.QUERITHM_UI_PORT ?? 1420);
  const bridgePort = Number(process.env.QUERITHM_BRIDGE_PORT ?? 1421);
  for (const step of [[path.join(root, "node_modules", "typescript", "bin", "tsc"), "-b"], [path.join(path.dirname(fileURLToPath(import.meta.resolve("vite/package.json"))), "bin", "vite.js"), "build"]]) {
    const r = spawnSync(process.execPath, step, { cwd: root, stdio: "inherit", env: { ...process.env, VITE_BRIDGE_URL: `ws://127.0.0.1:${bridgePort}` } });
    if (r.status !== 0) throw new Error(`web build failed: ${path.basename(step[0])} ${step[1]} (${r.error?.message ?? "exit " + r.status})`);
  }
  const bridge = spawn(process.execPath, [path.join(root, "scripts", "dev-bridge.mjs")], { env: { ...process.env, QUERITHM_BENCH: "1", QUERITHM_DEV_ENGINES: "oracle", QUERITHM_SIDECAR: sidecarBin(), QUERITHM_BRIDGE_PORT: String(bridgePort), QUERITHM_UI_PORT: String(uiPort), QUERITHM_DATA_DIR: tempFolder("qbench-ora-ui-") }, stdio: "ignore" });
  const preview = spawn(process.execPath, [path.join(path.dirname(fileURLToPath(import.meta.resolve("vite/package.json"))), "bin", "vite.js"), "preview", "--port", String(uiPort), "--strictPort", "--host", "127.0.0.1"], { cwd: root, stdio: "ignore" });
  await previewUp(uiPort);
  const browser = await puppeteer.launch({ executablePath: chrome, headless: true, args: ["--window-size=1440,900"], defaultViewport: { width: 1440, height: 900 } });
  try {
    const page = await browser.newPage();
    await page.goto(`http://127.0.0.1:${uiPort}/?bench`, { waitUntil: "domcontentloaded" });
    await page.waitForFunction(() => window.__bench?.ready === true, { timeout: 30_000 });
    const fx = await page.evaluate((m) => window.__bench.setupOracle(m), ORACLE);
    const t1 = await page.evaluate(() => window.__bench.tier1(300, 12000, "oracle"));
    record("4.oracle", p95(t1), { samples: t1.length, schemaObjects: fx.objects });
    const typing = await page.evaluate(() => window.__bench.typing(200, 12000, "oracle"));
    record("3.oracle", p95(typing.work), { samples: typing.work.length, toPaintP95IncludingVsync: Math.round(p95(typing.toPaint) * 10) / 10 });
  } finally {
    await browser.close();
    preview.kill();
    bridge.kill();
  }
}

/**
 * Metrics 3qd, 3qd.off, 3qdDiff and 45compare (§14): the editor's quick-diff bars and Compare with server's dialog on a
 * 5,000-line bound procedure. Nothing is read from a server (the tab is bound to a made-up object), so no Docker: the dev
 * bridge with a sidecar of its own, vite preview and headless Chrome, as the other UI metrics.
 */
async function editorUiMetrics() {
  console.log("editor ui metrics: quick-diff bars and the compare dialog (dev bridge + headless Chrome, no fixture)");
  const chrome = ["/usr/bin/google-chrome", "/usr/bin/chromium", "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome", "C:/Program Files/Google/Chrome/Application/chrome.exe"].find(existsSync);
  if (!chrome) return console.log("  skipped: no Chrome found");
  const { default: puppeteer } = await import("puppeteer-core");
  const uiPort = Number(process.env.QUERITHM_UI_PORT ?? 1420);
  const bridgePort = Number(process.env.QUERITHM_BRIDGE_PORT ?? 1421);
  for (const step of [[path.join(root, "node_modules", "typescript", "bin", "tsc"), "-b"], [path.join(path.dirname(fileURLToPath(import.meta.resolve("vite/package.json"))), "bin", "vite.js"), "build"]]) {
    const r = spawnSync(process.execPath, step, { cwd: root, stdio: "inherit", env: { ...process.env, VITE_BRIDGE_URL: `ws://127.0.0.1:${bridgePort}` } });
    if (r.status !== 0) throw new Error(`web build failed: ${path.basename(step[0])} ${step[1]} (${r.error?.message ?? "exit " + r.status})`);
  }
  const bridge = spawn(process.execPath, [path.join(root, "scripts", "dev-bridge.mjs")], { env: { ...process.env, QUERITHM_BENCH: "1", QUERITHM_SIDECAR: sidecarBin(), QUERITHM_BRIDGE_PORT: String(bridgePort), QUERITHM_UI_PORT: String(uiPort), QUERITHM_DATA_DIR: tempFolder("qbench-editor-ui-") }, stdio: "ignore" });
  const preview = spawn(process.execPath, [path.join(path.dirname(fileURLToPath(import.meta.resolve("vite/package.json"))), "bin", "vite.js"), "preview", "--port", String(uiPort), "--strictPort", "--host", "127.0.0.1"], { cwd: root, stdio: "ignore" });
  let browser;
  try {
    await previewUp(uiPort);
    browser = await puppeteer.launch({ executablePath: chrome, headless: true, args: ["--window-size=1440,900"], defaultViewport: { width: 1440, height: 900 } });
    const page = await browser.newPage();
    await page.goto(`http://127.0.0.1:${uiPort}/?bench`, { waitUntil: "domcontentloaded" });
    await page.waitForFunction(() => window.__bench?.ready === true, { timeout: 60_000 });
    const round1 = (a) => Math.round(a * 10) / 10;
    // The reference first, then the same typing with bars, then the dialog.
    const off = await page.evaluate(() => window.__bench.typingQuickDiff(200, 5000, false));
    record("3qd.off", p95(off.work), { samples: off.work.length, toPaintP95IncludingVsync: round1(p95(off.toPaint)) });
    const on = await page.evaluate(() => window.__bench.typingQuickDiff(200, 5000, true));
    record("3qd", p95(on.work), { samples: on.work.length, toPaintP95IncludingVsync: round1(p95(on.toPaint)), diffs: on.diffs.length, dropped: on.dropped });
    if (!on.diffs.length) throw new Error("the quick-diff bars never ran: no diff was timed");
    record("3qdDiff", p95(on.diffs), { samples: on.diffs.length, medianMs: round1(median(on.diffs)), firstMs: on.first.map(round1), dropped: on.dropped });
    const open = await page.evaluate(() => window.__bench.compareOpen(20, 5000));
    if (open.some((t) => !Number.isFinite(t))) throw new Error(`the compare dialog did not show its first change within 10 s (${open.filter((t) => !Number.isFinite(t)).length} of ${open.length})`);
    record("45compare", p95(open), { samples: open.length, medianMs: round1(median(open)) });
  } finally {
    await browser?.close();
    // Gone before the next UI step takes the same ports (vite preview runs with --strictPort); 5 s at most each.
    await Promise.all([preview, bridge].map((p) => new Promise((done) => {
      if (p.exitCode !== null || p.signalCode !== null) return done();
      const t = setTimeout(done, 5000);
      p.once("exit", () => { clearTimeout(t); done(); });
      p.kill();
    })));
  }
}

/** Bundled app: cold start (#1), total RSS (#2), orphan check against the real shell (#16), installer size (#17). */
async function appMetrics() {
  if (!appBin) {
    const bundle = path.join(root, "src-tauri", "target", "release", "bundle");
    if (existsSync(bundle)) {
      let max = 0;
      let appImage = 0;
      const walk = (d) => readdirSync(d).forEach((f) => {
        const p = path.join(d, f);
        const st = statSync(p);
        if (st.isDirectory()) walk(p);
        else if (f.endsWith(".AppImage")) appImage = Math.max(appImage, st.size);
        else if (/\.(deb|msi|exe|dmg|rpm)$/.test(f)) max = Math.max(max, st.size);
      });
      walk(bundle);
      if (max) record(17, max / 1024 / 1024);
      if (appImage) record("17.appimage", appImage / 1024 / 1024);
    }
    return;
  }
  console.log("app metrics");
  const outDir = tempFolder("qapp-");
  const t0 = Date.now();
  const app = spawn(appBin, [], { env: { ...process.env, QUERITHM_BENCH: "1", QUERITHM_BENCH_OUT: outDir }, stdio: "ignore" });
  await sleep(8000);
  const tree = execFileSync("ps", ["-e", "-o", "pid=,ppid=,rss=,comm="]).toString().trim().split("\n").map((l) => l.trim().split(/\s+/));
  const kids = (pid) => tree.filter((r) => r[1] === String(pid));
  const all = [String(app.pid)];
  for (let i = 0; i < all.length; i++) for (const k of kids(all[i])) all.push(k[0]);
  const rss = tree.filter((r) => all.includes(r[0])).reduce((n, r) => n + Number(r[2]), 0) / 1024;
  record(2, rss, { processes: all.length });
  results.appLaunchToSampleMs = Date.now() - t0;
  const sidecar = tree.find((r) => all.includes(r[0]) && r[3].startsWith("querithm-sideca"));
  process.kill(app.pid, "SIGKILL");
  await sleep(5000);
  let alive = 0;
  if (sidecar) try { process.kill(Number(sidecar[0]), 0); alive = 1; } catch { /* gone */ }
  record(16, alive, { via: "bundled app" });
}

/**
 * Metric 4b (§14 #4b): the tier-1 completion engine on the 5,000-table schema of perf.test.ts (fixtures/largeSchema.ts),
 * bundled with the repo's esbuild and run in a fresh node process: 20 warm-up calls, then 200 timed ones per engine and
 * statement. No sidecar, no Docker.
 */
async function tier1Metrics() {
  console.log("tier-1 metrics (completion engine under node)");
  const vite = createRequire(fileURLToPath(import.meta.resolve("vite/package.json")));
  const esbuild = await import(pathToFileURL(vite.resolve("esbuild")).href);
  const dir = mkdtempSync(path.join(os.tmpdir(), "qbench-tier1-"));
  try {
    await tier1Run(esbuild, dir);
  } finally {
    rmSync(dir, { recursive: true, force: true }); // the bundle and its entry: nothing of the run is kept there
  }
}

async function tier1Run(esbuild, dir) {
  const src = (f) => JSON.stringify(path.join(root, "src", "editor", "completion", f).replace(/\\/g, "/"));
  const entry = path.join(dir, "entry.ts");
  writeFileSync(entry, [
    `import { complete } from ${src("complete")};`,
    `import { listRow } from ${src("list")};`,
    `import { buildSchemaIndex } from ${src("schemaIndex")};`,
    `import { hugeSchema, hugeSchemaStatements, LARGE_SCHEMA_ENGINES, largeSchema, largeSchemaStatements } from ${src("__tests__/fixtures/largeSchema")};`,
    "const out: Record<string, number[]> = {};",
    "for (const [size, make] of [[\"4b\", largeSchema], [\"4f\", hugeSchema]] as const) for (const d of LARGE_SCHEMA_ENGINES) {",
    "  const { snapshot, loginSchema } = make(d);",
    "  const schema = buildSchemaIndex(snapshot, d, [\"db\"], loginSchema);",
    "  for (const sql of size === \"4b\" ? largeSchemaStatements(d) : hugeSchemaStatements(d, snapshot.objects[0].name)) {",
    "    for (let w = 0; w < 20; w++) complete({ text: sql, offset: sql.length, dialect: d, schema });",
    "    const times: number[] = [], rows: number[] = [];",
    "    for (let r = 0; r < 200; r++) {",
    "      const s = performance.now();",
    "      const res = complete({ text: sql, offset: sql.length, dialect: d, schema });",
    "      times.push(performance.now() - s);",
    "      if (res.items.length !== 500 && !sql.endsWith(\"cud\")) throw new Error(`${d} ${sql}: ${res.items.length} items, not 500`);",
    "      // #4h: the rows the list shows of them (the table cells), as providers.ts builds them on each answer.",
    "      const t = performance.now();",
    "      for (const i of res.items) listRow(i, 1, (l) => l);",
    "      rows.push(performance.now() - t);",
    "    }",
    "    out[`${size}|${d}|${sql}`] = times;",
    "    if (size === \"4f\") out[`4h|${d}|${sql}`] = rows;",
    "  }",
    "}",
    "process.stdout.write(JSON.stringify(out));",
  ].join("\n"));
  const outfile = path.join(dir, "tier1.mjs");
  await esbuild.build({ entryPoints: [entry], bundle: true, platform: "node", format: "esm", outfile, logLevel: "error" });
  // Bounded: a completion engine that loops must fail the step, not hang the bench (Gemini review 2026-11-26).
  const r = spawnSync(process.execPath, [outfile], { encoding: "utf8", maxBuffer: 64 * 2 ** 20, timeout: 300_000 });
  if (r.status !== 0) throw new Error(`tier-1 bench failed: ${r.stderr || r.error?.message || "exit " + r.status}`);
  const times = JSON.parse(r.stdout);
  for (const id of ["4b", "4f", "4h"]) {
    const perCase = Object.fromEntries(Object.entries(times).filter(([k]) => k.startsWith(`${id}|`)).map(([k, t]) => [k.slice(id.length + 1), Math.round(p95(t) * 100) / 100]));
    const worst = Object.entries(perCase).sort((a, b) => b[1] - a[1])[0];
    record(id, worst[1], { slowest: worst[0], p95: perCase, samplesPerCase: 200 });
  }
}

function compare(file) {
  const dir = path.dirname(file);
  const cur = JSON.parse(readFileSync(file, "utf8"));
  const earlier = readdirSync(dir).filter((f) => f.endsWith(".json") && path.join(dir, f) !== file).sort()
    .map((f) => JSON.parse(readFileSync(path.join(dir, f), "utf8")));
  // Times are comparable on the same hardware only (a committed laptop baseline vs a CI runner is not); each metric is
  // held against the latest earlier run that measured it (a partial run, e.g. --sqlite, hides nothing).
  if (!earlier.some((j) => j.cpu === cur.cpu && j.cores === cur.cores)) console.log(`  no earlier run on this machine (${cur.cpu}, ${cur.cores} cores): its times are not compared`);
  const found = findRegressions(results, cur, earlier);
  for (const r of found) console.log(`  REGRESSION #${r.id} ${r.metric}: ${r.from} → ${r.to} ${r.unit} (> 20 %)`);
  return found.length;
}

/**
 * The completion corpus against its committed baseline (completion/baseline.mjs): the number of regressions, and whether
 * the run fails for having nothing to compare with — on CI, where the committed baseline must be the committed corpus'.
 */
let holdout; // the completion bench's hold-out set, when this run measured it
function compareCompletion() {
  if (!Object.values(results).some((r) => r?.exact)) {
    if (args.includes("--update-baseline")) console.log("  baseline NOT rewritten: this run did not measure the completion corpus");
    return { regressions: 0, missing: false };
  }
  const hash = benchHash();
  const c = compareWithBaseline(results, readBaseline(), hash);
  const line = (r) => `#${r.id} ${r.metric}: ${r.from} → ${r.to} ${r.unit}`;
  for (const r of c.better) console.log(`  better than the baseline ${line(r)}`);
  for (const r of c.slipped) console.log(`  WORSE, within the tolerance ${line(r)}`);
  // Word by word: one that a list held and lacks now is a regression whatever else was gained (completion/holdout.ts).
  const h = compareHoldout(holdout, readHoldoutFile(), hash);
  for (const l of h.lost) console.log(`  ${args.includes("--update-baseline") ? "WORSE" : "REGRESSION"} #43holdout no longer in the list: ${l.engine} ${l.id} \`${l.where}\``);
  if (h.found) console.log(`  #43holdout: ${h.found} words are in the list that were not`);
  if (args.includes("--update-baseline")) {
    for (const r of c.worse) console.log(`  WORSE than the old baseline, past the tolerance ${line(r)}`);
    if (!c.compared) console.log(`  ${c.why}: a difference above may come from that, not from the product`);
    console.log(`  taken over: ${c.better.length} better, ${c.slipped.length} worse within the tolerance, ${c.worse.length} worse past it, ${h.lost.length} words of the hold-out lost`);
    writeBaseline(baselineOf(results, hash));
    writeHoldoutFile(holdoutOf(holdout, hash));
    console.log(`  baseline rewritten: ${path.relative(root, BASELINE)}, ${path.relative(root, HOLDOUT)}; commit them with the change they are of`);
    return { regressions: 0, missing: false };
  }
  if (!c.compared) console.log(`  COMPLETION ACCURACY NOT COMPARED: ${c.why}. Rewrite it on the commit to compare with: ${UPDATE}`);
  for (const r of c.worse) console.log(`  ${c.compared ? "REGRESSION" : "worse"} ${line(r)} (against the committed baseline)`);
  if (c.better.length && !c.worse.length) console.log(`  if this change is meant to improve completion, commit the new baseline with it: ${UPDATE}`);
  return { regressions: (c.compared ? c.worse.length : 0) + h.lost.length, missing: (!c.compared || !h.compared) && !!process.env.CI };
}

if (only === "engine" || only === "all") await engineMetrics();
if (only === "all" || only === "engine" || only === "sqlite") await sqliteMetrics();
if (only === "all" || only === "engine" || only === "mysql") await mysqlMetrics();
if (only === "all" || only === "engine" || only === "duckdb") await duckdbMetrics();
if (only === "all" || only === "engine" || only === "oracle") await oracleMetrics();
if (only === "all" || only === "engine" || only === "tidb") await tidbMetrics();
// Phase D6: CockroachDB's fixture is opt-in (compose profile `cockroach`), so its metrics run only when asked for.
if (only === "cockroach") await cockroachMetrics();
// A metric step that broke off measured nothing: it fails the run (exit 1) instead of reading as a skipped metric.
const stepErrors = [];
for (const [name, engine, endless] of [
  ["sqlite", "sqlite", "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n) SELECT count(*) FROM n"],
  ["duckdb", "duckDb", "SELECT count(*) FROM range(100000000000000) a WHERE a.range % 7 = 3"],
]) if (only === "all" || only === "engine" || only === name) await busyCancelMetric(engine, `15busy.${name}`, endless).catch((e) => {
  const k = `15busy.${name}`;
  stepErrors.push(k);
  results[k] = { metric: TARGETS[k][0], unit: TARGETS[k][1], target: TARGETS[k][2], value: null, error: String(e?.message ?? e), pass: false };
  console.log(`  #${k} failed: ${e.message}`);
});
if ((only === "all" || only === "engine" || only === "clickhouse") && (await clickhouseMetrics())) stepErrors.push("clickhouse");
if (((only === "all" || only === "engine") && !withoutCassandra || only === "cassandra") && (await cassandraMetrics()).length) stepErrors.push("cassandra");
if (only === "engine" || only === "all") await capAndIdleMetrics().catch((e) => {
  stepErrors.push("row limit / idle memory");
  for (const k of ["11cap", "2b"]) if (!results[k]) results[k] = { metric: TARGETS[k][0], unit: TARGETS[k][1], target: TARGETS[k][2], value: null, error: String(e?.message ?? e), pass: false };
  console.log(`  row limit / idle memory metrics failed: ${e.message}`);
});
if (only === "all" || only === "tier1") await tier1Metrics().catch((e) => {
  stepErrors.push("tier-1");
  for (const k of ["4b", "4f", "4h"]) results[k] = { metric: TARGETS[k][0], unit: TARGETS[k][1], target: TARGETS[k][2], value: null, error: String(e?.message ?? e), pass: false };
  console.log(`  tier-1 metrics failed: ${e.message}`);
});
if (only === "all" || only === "completion") {
  console.log("completion corpus (tier 1, tier 2 and Monaco's ranking, every engine)");
  process.env.DOTNET_gcServer = "0"; // its tier 2 runs in the test process, which has another garbage collector than the sidecar
  await runCompletionBench().then((run) => {
    for (const [id, value, extra] of completionResults(run)) record(id, value, extra);
    holdout = holdoutOfRun(run);
  }).catch((e) => {
    stepErrors.push("completion corpus");
    for (const k of Object.keys(TARGETS).filter((k) => k.startsWith("43"))) if (!results[k]) results[k] = { metric: TARGETS[k][0], unit: TARGETS[k][1], target: TARGETS[k][2], value: null, error: String(e?.message ?? e), pass: false };
    console.log(`  completion corpus failed: ${e.message}`);
  });
}
if (only === "all" || only === "oracle") await oracleUiMetrics().catch((e) => {
  stepErrors.push("oracle ui");
  for (const k of ["3.oracle", "4.oracle"]) if (!results[k]) results[k] = { metric: TARGETS[k][0], unit: TARGETS[k][1], target: TARGETS[k][2], value: null, error: String(e?.message ?? e), pass: false };
  console.log(`  oracle ui metrics failed: ${e.message}`);
});
if (only === "all" || only === "ui" || only === "editorui") await editorUiMetrics().catch((e) => {
  stepErrors.push("editor ui");
  for (const k of ["3qd", "3qd.off", "3qdDiff", "45compare"]) if (!results[k]) results[k] = { metric: TARGETS[k][0], unit: TARGETS[k][1], target: TARGETS[k][2], value: null, error: String(e?.message ?? e), pass: false };
  console.log(`  editor ui metrics failed: ${e.message}`);
});
// A ui run that broke off measured nothing: it fails the run instead of reading as "0 outside target".
let uiError = null;
if (only === "ui" || only === "all") await uiMetrics().catch((e) => { uiError = e; console.log(`  ui metrics failed: ${e.message}`); });
await appMetrics();

const outDir = path.join(root, "bench", "results");
mkdirSync(outDir, { recursive: true });
const file = path.join(outDir, `${new Date().toISOString().slice(0, 19).replace(/[:T]/g, "-")}-${process.platform === "win32" ? "windows" : process.platform}.json`);
writeFileSync(file, JSON.stringify({ date: new Date().toISOString(), os: `${os.type()} ${os.release()}`, cpu: os.cpus()[0]?.model, cores: os.cpus().length, memGb: Math.round(os.totalmem() / 2 ** 30), results }, null, 2));
const failed = Object.values(results).filter((r) => r?.metric && !r.pass).length;
const completion = compareCompletion();
if (completion.missing) stepErrors.push("completion baseline");
const regressions = compare(file) + completion.regressions;
console.log(`\nwrote ${path.relative(root, file)} — ${failed} metric(s) outside target, ${regressions} regression(s)${uiError ? ", ui metrics FAILED" : ""}${stepErrors.length ? `, ${stepErrors.join(" and ")} metrics FAILED` : ""}`);
await removeFolders(scratch);
process.exit(regressions > 0 || uiError || stepErrors.length > 0 ? 1 : 0);
