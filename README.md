# Querithm

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/brand/querithm-wordmark-dark.svg">
    <img src="docs/brand/querithm-wordmark.svg" alt="Querithm — Database &amp; SQL Development IDE" width="480">
  </picture>
</p>

A cross-platform SQL IDE for **SQL Server**, **PostgreSQL**, **MySQL / MariaDB**, **Oracle Database**, **CockroachDB**, **TiDB**,
**ClickHouse**, **Apache Cassandra**, **SQLite** and **DuckDB**:
Tauri v2 shell, .NET 10 engine (ScriptDom, Microsoft.Data.SqlClient, Npgsql, MySqlConnector, ODP.NET Core,
Microsoft.Data.Sqlite, DuckDB.NET, ClickHouse.Driver, and Querithm's own client for Cassandra),
React + Monaco + Glide Data Grid, Apache Arrow over IPC.
The architecture and every decision live in [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).
See the [development backlog](docs/plans/README.md) for open work and where to start.
Find project audit reports under [docs/AuditReport/](docs/AuditReport/).

It runs fully offline: fonts, editor, grid and plan renderer are bundled; the only network traffic is to your
databases (and Microsoft Entra ID when you choose that sign-in) and the update check, which you can turn off in Settings.

The Windows installers are not signed yet. Signing through [SignPath Foundation](https://signpath.org) is planned; see the
[code signing policy](docs/code-signing.md).

## Screenshots

<p align="center"><img src="docs/images/demo.gif" width="640" alt="A query typed with autocomplete, its results in the grid, the same results as a chart, and an ER diagram"></p>

<p align="center"><img src="docs/images/query.png" width="640" alt="Querithm with a query in the editor, its results in the grid and the tables in the object explorer"></p>

| Autocomplete from your schema | Results as a chart |
| --- | --- |
| ![Autocomplete listing the columns of the orders table with their types and keys](docs/images/autocomplete.png) | ![A bar chart of revenue by month, drawn from a query result](docs/images/chart.png) |

<p align="center"><img src="docs/images/diagram.png" width="640" alt="An ER diagram of six tables with their keys and relations"></p>

The data in these pictures is made up.

## What it does

- Engines: SQL Server, PostgreSQL, MySQL / MariaDB and Oracle Database servers; SQLite and DuckDB files (read-only until
  you allow writes) or in-memory databases. A feature an engine lacks stays in place and says why. Oracle connects over
  TCPS by default with a password; its driver has no Intel macOS build, so there it is listed but disabled with the reason.
- Also CockroachDB, TiDB (8.5 and later), ClickHouse and Apache Cassandra (4.0 and later) servers. A MySQL connection
  pointed at TiDB 8.5 or later, or a PostgreSQL connection pointed at CockroachDB, is refused with the connection type to
  use instead.
  - CockroachDB signs in with a user name and password; there is no trace or debugger.
  - TiDB has no stored routines, triggers or events, so none are offered.
  - ClickHouse connects over HTTPS. It has no transactions, so grid edits, import and schema / data compare say why
    they are off, and plans are estimated only.
  - Cassandra connects to the one server you name, over TLS unless you turn it off. You browse keyspaces, run CQL with a consistency level for
    each tab, and can read the server's trace. It has no transactions, plans or joins; grid edits, import, compare,
    find usages and the activity monitor say why they are off.
- Multi-tab SQL editor (Monaco): highlighting, folding and formatting in each engine's dialect (T-SQL, PostgreSQL,
  MySQL, Oracle SQL and PL/SQL, SQLite, DuckDB, CockroachDB, ClickHouse SQL, CQL); syntax diagnostics for T-SQL.
- Two-tier autocomplete: a tolerant tokenizer answers in ~1–3 ms from the cached schema; each engine's own parser
  refines it (ScriptDom for T-SQL: CTE/derived-table columns, temp tables, table variables, OUTPUT, MERGE, EXEC
  parameters, signatures).
- Many simultaneous connections; per-tab sessions; SQL Server database switch in one roundtrip.
- Streaming results (Arrow, 10k-row batches) in a canvas grid: 1M rows, sort, filter, copy, CSV/TSV/JSON export.
- Stored procedures: Modify (CREATE OR ALTER), Apply with server-side change detection and a diff, Compare,
  Execute with a parameter form, Script as CREATE/ALTER/DROP/EXEC, dependencies.
- Plans: estimated on every engine but Cassandra, which has none; actual on SQL Server (ShowPlanXML), PostgreSQL,
  CockroachDB, TiDB, DuckDB and MySQL 8.0.18+ (EXPLAIN ANALYZE), MariaDB (ANALYZE) and Oracle (run statistics), drawn
  as a DAG with costs and warnings where the engine reports them. SQL Server adds missing-index suggestions and
  STATISTICS IO/TIME tables.
- SQL Server **Trace** (Extended Events timeline). PostgreSQL **step debugger** (pldebugger: breakpoints,
  step over/into, variables, call stack).
- Safety: environments (Dev/Staging/Prod) with colors; first-run-on-Prod and destructive-statement (AST) guards
  enforced by the engine; transactions never silently rolled back; secrets only in the OS keyring.

## Develop

Prerequisites: Node 24 + pnpm, .NET SDK 10, Rust (stable). Linux also needs
`libwebkit2gtk-4.1-dev libgtk-3-dev libsoup-3.0-dev librsvg2-dev libayatana-appindicator3-dev libxdo-dev libssl-dev pkg-config`.

```bash
pnpm install
pnpm dev                 # builds the sidecar (debug) and starts the app with hot reload
pnpm test                # vitest (webview) + dotnet test (sidecar)
pnpm build               # release sidecar (trimmed, self-contained) + THIRD-PARTY-NOTICES + installers
```

Without the native toolchain you can still run the real engine and UI in a browser:

```bash
pnpm dev:bridge          # terminal 1: sidecar behind a local WebSocket (dev only)
pnpm dev:web             # terminal 2: http://127.0.0.1:1420
```

### Test databases and benchmarks

```bash
docker compose -f scripts/bench/docker/compose.yml up -d --build   # SQL Server 2022 + PostgreSQL 16 (pldebugger)
node scripts/bench/gen-schema.mjs --apply                           # 600 tables, 400 procs, 12k-line proc, 1M rows
node scripts/fixture/load-testdb.mjs                                # hand-written PostgreSQL test DB (querithm_test)
QUERITHM_IT=1 dotnet test sidecar                                   # integration tests against the fixture
pnpm bench                                                          # §14 metrics → bench/results/<date>-<os>.json
node scripts/bench/smoke-ui.mjs out/                                # headless-Chrome UI smoke test with screenshots
QUERITHM_BENCH=1 src-tauri/target/release/querithm                  # in-app bench inside the native webview
```

### Offline builds

Run `pnpm offline:prepare` once while online (pnpm store, NuGet packages for every RID, Rust crates, docker
images). Afterwards `QUERITHM_OFFLINE=1 pnpm build` builds with no network. Tauri's AppImage bundler downloads
`linuxdeploy` on first use; build `--bundles deb,rpm` offline or do one online build to cache it.

## Claude Code agents

The repo ships its own Claude Code setup in [`.claude/`](.claude/). The rules every AI agent follows are in
[CLAUDE.md](CLAUDE.md) (other agents start from [AGENTS.md](AGENTS.md)). Type a command in Claude Code to run it:

| Command | What it does |
|---|---|
| `/qrm-feature <request>` | Builds one feature end to end. A devil's-advocate agent first attacks the request (does it already exist? edge cases, engines that differ). Then specialist planner agents (UI/UX always, plus contract, sidecar, per-engine dialect, security or performance as needed) plan in parallel; their plans merge into one. Claude builds contract → sidecar → UI with tests for every active engine, runs `pnpm test` and `/review-fix`, and sums up. |
| `/qrm-qa [scope]` | QA of what changed: blank = everything on `dev` since the last release tag; or `staged`, a path, or a feature. A devil's-advocate agent tries to break it, 2–6 QA agents (UI/UX always) check engines, security, cancel and concurrency, performance and failure recovery. Missing tests are written, confirmed issues fixed, the whole CLAUDE.md gate runs. |
| `/qrm-security [focus] [fix]` | Security test: a threat model, then attacker agents per attack surface (RPC/socket, webview/Tauri, secrets, SQL injection and guard bypass per engine, file sandbox and imports, TLS/SSH, supply chain, updater). Probes run only against the local build and the Docker fixture. Every §13 rule is checked with evidence and the report goes to [docs/AuditReport/](docs/AuditReport/). Without `fix` it changes no production code; with `fix` it fixes findings test-first. |
| `/qrm-stress [focus] [fix]` | Stress test: the §14 bench plus a long scripted user session (many tabs, huge results, floods, typing, concurrency, cancel) across engines, sampling memory, frames and DOM every second, then a postmortem in [docs/AuditReport/](docs/AuditReport/). `fix` works as in `/qrm-security`. |
| `/qrm-release [X.Y.Z]` | Releases `dev`: version bump (given, or next patch), release notes in [docs/release-notes/](docs/release-notes/), fast-forward `main`, wait for CI, tag `vX.Y.Z`, watch `release.yml` until it is published. Only the owner starts it; Claude never runs it on its own. |
| `/review-fix` | The self-review loop that ends every code change: a fresh agent reviews the diff for bugs, performance, security, concurrency, error handling and regressions; confirmed issues are fixed and tests re-run, up to 3 rounds. Open items go to [docs/OPEN-ITEMS.md](docs/OPEN-ITEMS.md). |

[`.claude/settings.json`](.claude/settings.json) wires the **review gate** hook
([`.claude/hooks/review-gate.mjs`](.claude/hooks/review-gate.mjs)): Claude may stop only after a review round that
changed no code (it gives up and warns after 3 rounds). The same file turns off Claude's commit and PR attribution, so
commits carry only the owner's name. The skills live in [`.claude/skills/`](.claude/skills/), one `SKILL.md` each.

## Layout

```
src-tauri/   Rust shell: window, keyring, sidecar supervision, IPC relay (no SQL)
src/         React webview: editor, completion (tier 1), results, explorer, plans, trace, debugger
sidecar/     .NET 10 engine: contract, host, core, providers (SQL Server, PostgreSQL, MySQL, Oracle, SQLite, DuckDB, TiDB,
             ClickHouse, CockroachDB, Cassandra), intelligence
scripts/     build, contract generation, dev bridge, bench, notices
docs/        Architecture spec, release notes, audits and plans/ (the open backlog)
```

## Contributing

Pull requests are welcome. Read [CONTRIBUTING.md](CONTRIBUTING.md) first, and report security problems as
[SECURITY.md](SECURITY.md) describes.

## License

Querithm is open source under the [GNU General Public License v3.0](LICENSE) (GPL-3.0-only). Third-party components keep
their own licenses, listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
