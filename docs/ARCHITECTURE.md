# Querithm Architecture Spec

Source: "SQL IDE Architecture Spec", Oct 19 2026, @dev-taosif-net. The original uses the working
name *SqlForge*; this copy uses the product name **Querithm** everywhere (namespaces
`Querithm.*`, identifiers `querithm`). Deviations from the original are listed in §16 and
nowhere else.

## 1. Purpose and decisions

This spec is the single source of truth for building the SQL IDE. Run the milestones in §15
in order. Every decision below is final unless a Phase 1 benchmark in §14 fails its gate.

| Decision | Choice | Why |
|---|---|---|
| Desktop shell | Tauri v2 (Rust, thin) | Native webview, small binary, no SQL logic in Rust |
| Backend engine | .NET 10 sidecar process | ScriptDom is the only full T-SQL parser; Microsoft.Data.SqlClient is the only driver with Entra/Kerberos/Always Encrypted |
| Editor | Monaco | Multi-cursor, folding, minimap, diff editor out of the box |
| Results grid | Glide Data Grid | Canvas rendering; DOM tables cannot hold 1M rows |
| Rows over IPC | Apache Arrow IPC stream, never JSON | Bounded memory, zero-copy columnar slices |
| Local store | One SQLite file | Metadata cache, saved scripts, history, connection profiles (no secrets) |
| Secrets | OS keyring for timed and indefinite retention; memory for connection/app sessions | Windows Credential Manager, macOS Keychain, Linux Secret Service |
| SQL Server "debugging" | Extended Events trace, labeled **Trace** | The engine has no step debugger since SSMS 18 |
| PostgreSQL debugging | pldebugger extension, shown only when detected | Only true step debugger available |
| Pure-Rust backend | Not in v1 | sqlparser-rs cannot parse procedural T-SQL |
| Avalonia / single C# stack | Rejected | Loses Monaco |

**Not decided, measured in Phase 1:** whether Monaco + Glide in WebKitGTK (Linux) meets the
typing-latency gate. If it fails, the Linux build ships with reduced minimap/decorations before
any stack change is considered.

## 2. Technology stack

Pin the versions below; upgrade only at milestone boundaries.

| Layer | Package | Version | License | Owns |
|---|---|---|---|---|
| Shell | tauri (Rust crate) | 2.x | MIT/Apache-2 | Window, menus, file dialogs, sidecar spawn/supervise, binary IPC relay |
| Shell | tauri-plugin-dialog, tauri-plugin-fs | 2.x | MIT/Apache-2 | File pickers, script files |
| Shell | tauri-plugin-updater (+ reqwest/rustls, minisign-verify, transitive) | 2.14.x | MIT/Apache-2 | Signed in-app updates (§13 rule 10, §16); the only network-capable code in the app |
| Shell | tauri-plugin-window-state | 2.4.x | MIT/Apache-2 | The main window's place, size, maximized and fullscreen state across restarts (§16); Rust-only, no webview permission, no new transitive crates |
| Shell | keyring (Rust crate) | 3.x | MIT/Apache-2 | OS credential vault |
| Shell | tokio (Rust crate) | 1.x | MIT | Sidecar stdio/socket I/O |
| Shell | windows-sys (Rust crate, Windows only) | 0.59 | MIT/Apache-2 | Job Object for orphan prevention (§4) |
| UI | react, react-dom | 19.x | MIT | Component tree |
| UI | typescript | 5.x | Apache-2 | Types shared with IPC contract |
| UI | vite | 6.x | MIT | Dev server, bundling |
| UI | tailwindcss | 4.x | MIT | Styling, theme tokens |
| UI | zustand | 5.x | MIT | Per-tab and global state |
| UI | dockview | 4.x | MIT | Panes, tabs, bottom panel |
| Editor | monaco-editor | 0.52.x | MIT | SQL editing, diff view |
| Grid | @glideapps/glide-data-grid | 6.x | MIT | Results rendering |
| Plans | @xyflow/react | 12.x | MIT | Execution plan DAG |
| Plans | @dagrejs/dagre | 3.x | MIT | Left-to-right plan layout (§11) |
| UI | @fontsource-variable/jetbrains-mono | 5.x | OFL-1.1 | Bundled editor font (no CDN, works offline) |
| Grid | lodash, marked, react-responsive-carousel | pinned | MIT | Peer dependencies required by Glide Data Grid; marked also renders notebook text cells (raw HTML escaped, §12) |
| Dev | ws, puppeteer-core | 8.x / 25.x | MIT / Apache-2 | Dev bridge and headless-Chrome bench/smoke (never shipped) |
| Dev | gitleaks (CI binary, checksum-pinned in `ci.yml`) | 8.30.x | MIT | Secret scan of every commit and the tree; `.gitleaks.toml` allowlists only the SSH fixture keys and two fake test values (never shipped) |
| Data | apache-arrow (npm) | 18.x | Apache-2 | Decode Arrow IPC batches in webview |
| UI | sql-formatter | 15.x | MIT | PostgreSQL formatting (§10) |
| UI | uplot | 1.6.x | MIT | Result charts: line, area and scatter on canvas (Phase C1); no dependencies, no network code. Bars, donuts and histograms are drawn by `src/charts/draw/` |
| Test | vitest | 4.x | MIT | Webview unit tests (4.1.12+: GHSA-82fw-gwwq-j7x9, GHSA-qxg6-89mg-rqv8; drops tinypool) |
| Sidecar | .NET SDK | 10.0 LTS | MIT | Runtime; publish self-contained, trimmed, single-file |
| Sidecar | Microsoft.Data.SqlClient | 6.1.x (spec: 5.2+) | MIT | SQL Server driver |
| Sidecar | Npgsql | 10.x | PostgreSQL | PostgreSQL driver |
| Sidecar | MySqlConnector | 2.6.2 | MIT | MySQL / MariaDB driver (Phase D2, shipped in 0.2.0); managed, no native code; local-infile always off |
| Sidecar | DuckDB.NET.Data.Full (+ DuckDB.NET.Bindings.Full and native DuckDB 1.5.6, MIT; EOL 2027-03-01) | 1.5.6.1 | MIT | DuckDB driver (Phase D3, shipped in 0.2.0); no IsTrimmable metadata, rooted whole; native library per RID (sidecar single file +23.3 MB on linux-x64) |
| Sidecar | Oracle.ManagedDataAccess.Core (ODP.NET Core; pulls System.DirectoryServices.Protocols 8.0.2, MIT) | 23.26.400 | Oracle Free Distribution, Hosting, and Use Terms (redistribute unmodified; license and info.txt notices in THIRD-PARTY-NOTICES.md) | Oracle driver (Phase D4, **hidden engine** behind the dev setting); one managed assembly, rooted untrimmed so it ships byte-identical to the package (SHA-256 checked); trimmed win-x64 sidecar +6.9 MB (108.6 → 115.5 MB), +3.2 MB after gzip -9 (39.9 → 43.1 MB); Intel macOS unsupported by the driver |
| Sidecar | SSH.NET (+ BouncyCastle.Cryptography, transitive) | 2026.0.x / 2.x | MIT | SSH tunnels to servers behind a bastion |
| Sidecar | Microsoft.SqlServer.TransactSql.ScriptDom | 180.x (spec: 161+) | MIT | T-SQL parse, AST, formatting |
| Sidecar | Microsoft.SqlServer.SqlManagementObjects | 181.x (spec: 170+) | MIT (since 171) | Table scripting (modules and dependencies use catalog views) |
| Sidecar | System.Security.Cryptography.Pkcs | 10.0.x (transitive pin) | MIT | Overrides the vulnerable 9.0.11 pulled in by SqlClient/SMO (§13 rule 10) |
| Sidecar | Apache.Arrow (+ Apache.Arrow.Scalars, a dependency since 23) | 23.0.0 | Apache-2 | Encode result batches (18.1 → 23.0 in Phase D3: DuckDB.NET needs ≥ 23; the frames are byte-identical, `CrossLanguageFrameTests` + `frames.golden.test.ts`) |
| Sidecar | Microsoft.Data.Sqlite | 10.x | MIT | Local store; the SQLite provider (Phase D1, shipped in 0.2.0) |
| Sidecar | SQLitePCLRaw.core (+ bundled SQLite 3.53.3, public domain) | 2.1.13 | Apache-2 | Called directly by the SQLite provider: authorizer, defensive config, attach limit, interrupt, autocommit flag (pinned since Phase D1) |
| Sidecar | StreamJsonRpc | 2.x | MIT | Control plane RPC |
| Sidecar | Microsoft.Extensions.Logging | 10.x | MIT | Logging with secret scrubbing |
| Test | xunit, Microsoft.NET.Test.Sdk | 2.9 / 18.x | Apache-2 / MIT | Sidecar tests |

**Rust stays thin.** The Rust crate contains no SQL, no parsing, no driver code. Adding
tiberius, sqlparser-rs or tree-sitter to Cargo.toml is out of scope.

**SMO fallback.** If SMO licensing or trimming blocks release, replace its two uses (object
scripting, dependency walk) with catalog views: `sys.sql_modules` for definitions,
`sys.sql_expression_dependencies` for dependencies. The `IObjectScripter` interface is designed
so this swap touches one class.

## 3. Repository layout

```
querithm/
  package.json               # pnpm workspace root; scripts: dev, build, test, bench
  src-tauri/                 # Rust shell
    Cargo.toml
    tauri.conf.json          # bundles sidecar under externalBin
    binaries/                # sidecar-<target-triple>[.exe] (built by scripts/build-sidecar)
    src/
      main.rs                # setup, spawn sidecar, register commands
      sidecar.rs             # spawn, health check, restart, kill-on-exit
      ipc.rs                 # relay: webview <-> sidecar socket, raw binary responses
      keyring.rs             # get/set/delete secret by profile id
      grants.rs              # database-file grant registry: canonical path, identity, mode, profile, consent (Phase D0c)
      injection.rs           # what the relay adds to session.open / profile.test: secrets needed, file grant
  src/                       # React webview
    main.tsx
    app/                     # App shell, Dockview layout, command palette
    ipc/                     # typed client: control plane + Arrow stream reader
      contract.ts            # generated from sidecar/Querithm.Contract (see §5)
    editor/                  # Monaco setup, SQL language, completion providers
      completion/            # tier-1 scanner (see §9)
    results/                 # Glide grid, Arrow data source, export; viewers/ = the cell value side panel (Phase C2)
    charts/                  # result charts: spec, chart worker (aggregation, binning, LTTB), canvas renderers, uPlot adapter (Phase C1)
    notebook/                # .sqlbook notebooks: format, runtime (cells, run queue), panel, export, Jupyter import (Phase C3/C4)
    explorer/                # object tree, search
    plans/                   # React Flow plan renderer
    trace/                   # XEvents trace timeline
    debug/                   # engine-neutral debugger UI
    connections/             # profile dialog, groups, env badges
    snippets/                # snippet library: store, panel, editor dialog, actions (Phase A3)
    settings/                # Settings dialog: registry of every preference, pages, keyboard shortcuts, About
    store/                   # zustand slices: tabs, sessions, settings
    theme/                   # tokens, dark/light
  sidecar/                   # .NET 10
    Querithm.Sidecar.sln
    Querithm.Contract/       # DTOs + interfaces shared by all projects
    Querithm.ContractGen/    # C# DTOs -> src/ipc/contract.ts
    Querithm.Host/           # Program.cs, JSON-RPC server, Arrow socket server
    Querithm.Core/           # sessions, pools, execution, cache, history
    Querithm.Providers.SqlServer/
    Querithm.Providers.Postgres/
    Querithm.Intelligence.TSql/   # ScriptDom: completion, diagnostics, format
    Querithm.Intelligence.PgSql/  # tokenizer, splitter, classifier, references; Completion/ = tier 2 (§9)
    Querithm.Providers.Sqlite/    # Phase D1: granted files and in-memory databases, hardened connections
    Querithm.Intelligence.Sqlite/ # Phase D1: tokenizer, splitter, classifier (file-policy refusals)
    Querithm.Providers.MySql/     # Phase D2: MySQL and MariaDB (one family, two products)
    Querithm.Intelligence.MySql/  # Phase D2: tokenizer (executable comments), DELIMITER splitter, classifier
    Querithm.Providers.DuckDb/    # Phase D3: granted files and in-memory databases, locked engine policy
    Querithm.Intelligence.DuckDb/ # Phase D3: tokenizer, splitter, classifier (policy refusals)
    Querithm.Providers.Oracle/    # Phase D4: ODP.NET Core (managed), TCPS, packages, plans, monitor
    Querithm.Intelligence.Oracle/ # Phase D4: tokenizer (q'…', binds), PL/SQL + `/` splitter, classifier, tier 2
    Querithm.Tests/
  scripts/
    build-sidecar.(ps1|sh)   # dotnet publish per RID -> src-tauri/binaries
    gen-contract.(ps1|sh)    # C# DTOs -> contract.ts
    bench/                   # benchmark harness (§14)
  docs/
    ARCHITECTURE.md          # this document
```

| Task | Command |
|---|---|
| Dev (hot reload UI, debug sidecar) | `pnpm dev` = `scripts/build-sidecar --debug && tauri dev` |
| Release build | `pnpm build` = `build-sidecar --release && tauri build` |
| Sidecar only | `dotnet publish sidecar/Querithm.Host -c Release -r <rid> --self-contained -p:PublishSingleFile=true -p:PublishTrimmed=true` |
| Tests | `pnpm test` = `vitest run && dotnet test sidecar` |
| Benchmarks | `pnpm bench` (§14) |

RIDs to publish: `win-x64`, `linux-x64`, `osx-x64`, `osx-arm64`. SMO and ScriptDom are
reflection-heavy: keep `TrimMode=partial` and add `TrimmerRootAssembly` entries for both until a
trimmed build passes the full test suite.

## 4. Process model

Three processes, each with one job. The webview renders and edits; the Rust shell owns the
window, the secrets and the sidecar's life; the .NET sidecar owns every database byte. **The
webview never touches a database; the sidecar never touches a window.**

```
Webview (React 19 + TS): app shell · Monaco · Glide grid · Zustand tab state
        │  Tauri invoke + raw binary responses
Tauri v2 shell (Rust, thin): window/dialogs · sidecar monitor · IPC relay · keyring vault · file-grant registry
        │  JSON-RPC over stdio (control)        │  Arrow over local socket (rows)
.NET 10 sidecar (one process): JSON-RPC host · sessions and pools · providers (MSSQL, PG, SQLite, MySQL / MariaDB, DuckDB, Oracle)
                               ScriptDom intelligence · Arrow encoder · SQLite local store
        │                                       │
   SQL Server (TDS)                        PostgreSQL (wire)
```

Control traffic (connect, execute, cancel, metadata, completion) goes webview → Rust → sidecar
as JSON-RPC. Result rows go sidecar → Rust → webview as Arrow IPC batches and are never
re-encoded as JSON.

**Sidecar lifecycle** (`src-tauri/src/sidecar.rs`)

1. On app start, Rust spawns the sidecar with stdin/stdout piped and a random session token in
   env var `QUERITHM_TOKEN`, plus `QUERITHM_SOCKET` (socket path) and `QUERITHM_PARENT_PID`.
2. The sidecar listens on a Unix domain socket or a Windows named pipe (`\\.\pipe\querithm-<pid>-<gen>-<random>`);
   the first message on that socket must be the token or the connection is dropped. Unix (L3): the socket is
   `<dir>/dp-<gen>.sock` in a folder `querithm-<random>` the shell makes 0700 for itself, under `$XDG_RUNTIME_DIR` when that
   is the user's private folder (Linux), else under the temp folder (`$TMPDIR`, else `/tmp`, which must be the user's or
   sticky); a folder that is a link, another user's, or open to group/other is never used, and the folder goes at exit.
   Before it sends the token the shell checks the server: Unix `peer_cred()` — this user, and the spawned child's pid;
   Windows `GetNamedPipeServerProcessId` — the child's pid.
3. Health: Rust calls `system.ping` every 5 s; three misses → mark sidecar dead, show a
   non-modal banner, restart once, replay open connection profiles (not transactions: those are
   lost and the user is told). An engine that stops and does not come back (`failed`: twice in a minute, or a restart that
   failed) takes the tabs' sessions along the same way (W1): runs going are marked stopped, open transactions are named as
   lost in the failure banner, and no prompt asks to end a transaction nothing can reach. M8 (2026-11-03): one thread of its own writes the sidecar's stdin; a call only queues its
   line (a bounded queue of 1,024, never waiting), so a sidecar that stops draining stdin (a `lang.*` call sends whole
   documents) blocks neither a tokio worker nor other calls. A line still queued 10 s after it was queued is failed
   unsent, and while one write has been stuck for 10 s every new call fails at once with the reason — both only once the
   engine has answered a first request (R1-1): a first start can take well over 15 s (native extraction, an antivirus),
   and requests queued meanwhile (restored tabs' `lang.*` calls carry whole documents) wait for it; the health check still
   ends an engine that never comes up. The ping goes
   through the same queue, so a stuck writer makes it miss; killing the dead sidecar closes the pipe, which fails the
   write in progress and every queued call ("The Querithm engine stopped."). `system.shutdown` is queued the same way.
4. Orphan prevention is mandatory, per OS:
   - Windows: Job Object with `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`, child assigned.
   - Linux: sidecar calls `prctl(PR_SET_PDEATHSIG, SIGKILL)` right after start (Program.cs via
     P/Invoke) and also watches `getppid()`. Rust spawns the sidecar from the main thread,
     because PDEATHSIG fires when the *spawning thread* exits.
   - macOS: sidecar polls `getppid()` every 2 s and exits when it changes.
5. On app exit, Rust sends `system.shutdown`, waits 2 s, then kills.
6. A spawn that fails at launch (M18: the binary missing — often an antivirus quarantine — or refused) never aborts the
   app: the window opens, the supervisor's state is `failed` with the reason (`sidecar_status` answers it too, since the
   status event went out before the webview listened), and the boot screen shows it with **Restart engine**, which
   spawns again and boots on. A shell panic appends a crash record (location, message, version) to the shell log before
   `panic = "abort"`.

**Logs (M21).** `<data dir>/querithm/logs/`: the sidecar writes `sidecar-YYYYMMDD-<pid>.log` (one file per process: .NET
writes at offsets it tracks itself, so two instances must not share one), the shell appends to `shell-YYYYMMDD.log`
(O_APPEND / FILE_APPEND_DATA, one write per line, safe to share). Both: a file stops at 5 MB and the next part starts
(`-2`, `-3`, …); files last written within 7 days are kept, at most 14 per kind, checked at start and at every new file
(`LogFiles`, `shell_log.rs`). The shell's log holds what only it sees — relayed sidecar stderr (a release sidecar runs
with `QUERITHM_LOG_STDERR=0`, so that is what it printed outside its logger, such as a runtime crash), data-plane
failures, spawn and restart failures, panics — scrubbed of the launch token, every secret it handed the sidecar, and
any `password` / `pwd` / `passphrase` / `secret` / `token` / `authorization` value. R1-10: a secret is matched written
as it is, JSON-escaped (`\"`, `\\`, `\uXXXX`) or URL-encoded (`%XX`, `+` for a space), in any mix; the newest 4 launch
tokens are kept apart, and of the other secrets the 256 handed most recently (one handed again moves to the newest
place), so a secret still in use is never dropped for a stale one; a secret shorter than 3 characters is not matched as
such (it would mask ordinary text everywhere) — the key=value rules still cover it. The sidecar logs unhandled exceptions
(`AppDomain.UnhandledException`, `TaskScheduler.UnobservedTaskException`) through its scrubbing logger, whose file
flushes every line. `QUERITHM_LOG=trace` stays honoured in release: no Querithm code logs at Trace and no library gets
the logger factory, so it adds only Querithm's own debug lines (no SQL text, row values or secrets; `DiagnosticsTests`).
A server error around a grid write, an import or a row read is logged by type and code (`LogScrubber.Describe`): its
message may quote a row value (SQL Server and MySQL name the duplicate key).
Settings → About shows the logs folder (Copy path) and **Copy diagnostics**: version, OS, engine state and the newest
200 lines of these logs (`system.logTail`, which reads nothing else and scrubs every line again), the data folder written
as `<data dir>`.

**Closing the window (H4)** (`src-tauri/src/close.rs`, `src/app/quit.ts`). A close request on the main window (title-bar X,
Alt+F4, the OS quitting the app while it is open) is held (`prevent_close` / `prevent_exit`) and sent to the webview
(`app://close-requested`). The webview acknowledges it at once (`app_close_ack`), then settles every tab the way closing
it would (`settleTab`, shared with tab close): a running query asks "Cancel the running query?" (one that has not stopped
10 s after the cancel no longer holds the quit), staged grid edits ask Apply / Discard / Cancel (`resolvePendingEdits`),
an open or possibly open (unknown, §6) transaction asks Commit / Roll back / Cancel; then the unsaved work the bulk close
asks about (with autosave on: files changed since saved; with autosave off: SQL that exists only in a tab), then every
write still waiting on its debounce (scripts, notebook copies, workspace, settings — at most 5 s). It answers
`app_close_answer {close}`; Cancel anywhere keeps the app open. Quitting never dead-ends (W1, W4, R1-8): with the engine
gone (`dead` or `failed`) a transaction is not asked about (it went with the engine's connections); a COMMIT or ROLLBACK
that fails asks **Quit anyway (the server rolls back)**; a query that has not stopped 10 s after its cancel names the
staged grid edits it holds (Discard and quit) instead of dropping them unasked; and a close while an update installs asks
first (**Keep waiting** is the default; quitting then can stop the installer half-way). The window closes anyway when the webview cannot answer:
no acknowledgement within 3 s (hung, crashed, still loading), or a second close request while the webview shows no dialog
(it is waiting for a query to stop or a file write). An update install marks the close as allowed before it restarts the
app, and an engine restart closes no window, so neither waits. No window permission is added: the shell holds and closes
the window, the webview only answers through two app commands (§16). Several app instances stay allowed. The first one
owns the saved workspace (M23): it holds an exclusive lock on `<data dir>/querithm/instance.lock` while it runs
(`instance.rs`, dropped by the OS with the process; a lock held is tried 3 more times 200 ms apart first, R1-7: Windows
releases a crashed process's lock asynchronously and a restart starts the new process before the old one is gone); a later
window starts with a new tab and neither restores nor writes `workspace.json`, so two windows never share a tab's script
file. Its tabs still get recovery copies, which the next first window offers back once that window is gone (W5, §8).

One sidecar serves all connections and tabs. Never spawn a sidecar per connection.

## 5. IPC contract

The contract lives once, in C# (`Querithm.Contract`), and `scripts/gen-contract` emits
`src/ipc/contract.ts`. The webview never hand-writes a DTO.

**Control plane: JSON-RPC 2.0 over the sidecar's stdio**, newline-delimited. Rust exposes one
Tauri command `rpc(method, params) -> result` that forwards verbatim (the only exception: for
`session.open` and `profile.test` Rust adds the unexpired memory or keyring secret — and, for a profile with an SSH tunnel, the
`<profileId>:ssh` secret as `sshSecret`, §8; a sign-in that needs no secret, and a profile without a tunnel, skip the vault, so
they open with a locked or unavailable keyring, Phase D0a; a file profile also gets its grant as `fileGrant` — `{grantId, path,
mode, identity}` from the shell's registry after the shell checked the file is there, at the same canonical path, with the
same identity, and bound to that profile; a `fileGrant` sent by the webview is dropped on every method, Phase D0c). The
shell owns `filePath` and `fileGrant`: before anything is injected, a call whose params, `source` / `target` side or
`profile` names one of them with a value, or spells one of them or `fileToken` / `secret` / `sshSecret` any other way
than exactly (`FilePath`, `SECRET`), is refused (`shellOwned`, M1); session.open decides what it needs from the stored
profile only. The sidecar binds member names exactly as the contract spells them (`Json.CreateRpc`: camelCase,
case-sensitive), so a case variant could not reach a service even past the shell. Every method takes and
returns a DTO; ids are opaque strings (ULIDs).

| Method | Params | Returns | Notes |
|---|---|---|---|
| `system.ping` | – | `{version}` | Health |
| `system.shutdown` | – | – | Graceful stop |
| `system.engines` | – | `EngineInfo[]` | Phase D0g: the engines this build knows (name, dialect, default port / database / schema / sign-in, sign-ins, locations), exposed ones first; a hidden one only behind the dev setting |
| `system.notices` | – | `SystemNotice[]` | M22: what the sidecar met at start that the user must hear (a damaged store set aside, a store it must not open, §8; history retention deleting entries for the first time, L17); each is answered once |
| `system.reportError` | `ErrorReport` (`{where, name?, message?, stack?, componentStack?}`) | – | M17: a webview render error for the sidecar log (§12), capped and scrubbed there |
| `system.logTail` | `{lines?}` (1–500, default 200) | `{logDir, lines}` | M21: the newest lines of Querithm's own logs, scrubbed again on read; reads no other file (§4) |
| `profile.list` | – | `Profile[]` | From SQLite, no secrets. A stored engine, sign-in or location this build does not know, or an engine without a provider, is listed with `unsupported` (the reason) and is never opened, tested or overwritten (Phase D0a) |
| `profile.save` | `Profile` | `Profile` | Secret goes to keyring via Rust, not through this call. Validated in the sidecar (`invalidProfile`): `location` (server — the default, every legacy profile — file with a shell grant id, or memory), sign-in and engine must fit together (`ProfileRules` + the provider's `ValidateProfile`) |
| `profile.delete` | `profileId` | – | Closes the profile's sessions first, refused (`profileBusy`, nothing deleted) while one has an open or unknown transaction or a running query (the UI settles each tab first, as tab close does); then stops its monitors and deletes its secrets, pools, driver state, grant, cached metadata and history. On success the shell deletes its keyring entries (`<id>`, `<id>:timed`, `<id>:ssh`, `<id>:ssh:timed`) and memory copies; a keyring failure then is reported as `secretsNotDeleted`, with the profile already gone (L2) |
| `profile.test` | `profileId` or unsaved `Profile` | `{ok, serverVersion, error?, notes[], untrustedHostKey?}` | Opens and closes one connection (through a temporary SSH tunnel when the profile has one) |
| `group.list` | – | `ProfileGroup[]` | Connection groups `{name, members}`: every stored `profile_group` row plus every name at least one profile carries. Names match ignoring case, spacing and Unicode form (`GroupNames`: trim, collapse spaces, NFC; key NFKC + upper case); each group comes back in one spelling (the row's, else the one most of its profiles carry). Reads never write |
| `group.create` | `{name}` | `ProfileGroup[]` | One empty group (the group manager's New). An existing name in any spelling is refused (`groupExists`); at most `GroupLimits.MaxStored` (1,000) rows (`groupLimit`) |
| `group.rename` | `{from, to}` | `GroupChangeResult` | One IMMEDIATE transaction: the row and every profile carrying any spelling of `from` move to `to`; onto another existing group is refused (`groupExists`), a case-only rename is allowed, a retry after commit succeeds. Profiles' `updated_at`, environment and color never change |
| `group.delete` | `{name, expectedMembers?}` | `GroupChangeResult` | Deletes the row; its profiles become ungrouped (none is deleted). A member count other than `expectedMembers` is refused (`groupChanged`, `data.members`); an unknown name is a no-op |
| `group.assign` | `{profileIds, name?}` | `GroupChangeResult` | Bulk move: 1–`GroupLimits.MaxAssign` (1,000) ids into the group `name` names (a new name makes the group) or, with null, out of their group, in one transaction. Ids no profile has any more come back in `missing`; the others move. `GroupChangeResult` = `{groups, profiles (the changed ones, as profile.list shows them), renamed?, missing?}`. Every group method checks and bounds a name before normalizing it (PT8-3, `invalidGroup`); `storeBusy` when another instance holds the write lock past the busy timeout. The old `profile.groups` setting key is refused by `settings.set` |
| `ssh.trustHostKey` | `SshHostKey` | – | Records the bastion's key in `<data dir>/known_hosts` after the user compared the fingerprint; never automatic. Only a key a bastion presented to this sidecar (profile.test, session.open, a tunnel reopen) in the last 15 minutes, matched exactly on host, port, algorithm and fingerprint, is accepted, once; any other is refused (`sshHostKeyNotPresented`, M2) |
| `profile.parseConnectionString` | `{profile, connectionString}` | `{profile, secret?, unknown[], notApplied[], notes[]}` | Each driver's builder reads the string (or a `postgres://` URI, values only percent-decoded); drivers rank by fewest unknown keywords, then the keywords and ports typical of one engine (`IDbProvider.ConnectionStringAffinity`: Npgsql's `Host` / `Username`, MySQL's `SslMode`, 5432 / 3306, SQL Server's `host,port` and `host\instance`), then the editor's engine. Quoted values (a password holding `;`) stay whole; a host or port the string does not name keeps the editor's. Null, empty or over 8 KB is refused as `invalid`, and a string no driver reads is refused without echoing it or the driver's text. The string is never stored; the secret goes to the keyring on Save. A TLS keyword the string does not name keeps the editor's mode (M3: MySqlConnector reads an absent `SslMode` as Preferred); one that is weaker than the engine's default (§13 rule 2) is applied and explained in `notes`, which the editor shows as warnings |
| `session.open` | `{profileId, database?}` | `{sessionId, database, serverVersion}` | Lazy: borrows a physical connection on first use. A file profile needs its injected grant (`fileGrant`); the sidecar checks the path's shape and the file's identity before and after every open (`fileMissing` / `fileReplaced` / `fileMoved`, each asking for a re-pick) and keeps the path in memory only |
| `grant.revoke` | `{profileId}` | `{closedSessions}` | Phase D0c: closes the profile's sessions and forgets its file grant; refused (`grantBusy`) while one has an open or unknown transaction or a running query. On success the shell deletes the grant; `profile.delete` deletes a profile's grants as well |
| `session.close` | `sessionId` | – | Refuses if `txState == open` unless `force`; then cancels the session's runs and helpers and waits (bounded) for them before closing its connection (§6) |
| `session.changeDatabase` | `{sessionId, database}` | `{database}` | SQL Server: `ChangeDatabase`; PostgreSQL: reconnects (§6) |
| `session.state` | `sessionId` | `SessionState` | `{txState, busy, database, spid}` |
| `session.capabilities` | `sessionId` | `Capabilities` | Trace/debugger/CREATE OR ALTER availability with reasons; Phase D0a adds the detected `product` (name, version), the engine's `namespaces` model, and ChangeDatabase, Transactions, DataEdit, Import, SchemaCompare/Apply, DataCompare/Apply, References and Monitor, each with its reason. Cached per (profile, database, credential epoch); every RPC that needs a refused feature fails with `unsupported` and the same reason |
| `query.execute` | `{sessionId, sql, options}` | `{executionId}` or `{blocked}` | Returns immediately; results arrive on the data plane |
| `query.cancel` | `executionId` | `{cancelled}` | Driver-level cancel |
| `query.cell` | `{executionId, resultIndex, row, col}` | `{value}` or `unavailable` | Full value of a truncated cell |
| `query.close` | `executionId` | – | Release the execution's buffers |
| `tx.begin` / `tx.commit` / `tx.rollback` | `sessionId` | `SessionState` | Explicit only |
| `import.inspect` | `{fileToken, options}` | `ImportInspectResult` | Detects format/encoding/delimiter/header, profiles every row; preview rows as Arrow frames under `previewExecutionId`; progress as `import.progress` |
| `import.checkTarget` | `{sessionId, inspectionId, schema, table, newTable, mapping?}` | `{mapping, verdicts, createTableSql?}` | New table: CREATE TABLE from the inferred types; existing: per-column verdicts with suggested ALTER/ADD |
| `import.run` / `import.cancel` | `ImportRunParams` / `{jobId}` | `{jobId}` or `{blocked}` / `{cancelled}` | One guarded execution; native bulk load; reject log; `import.progress` every 250 ms |
| `data.rowTokens` | `{sessionId, executionId, resultIndex, keys, expect?}` | `{tokens}` | Grid edits (§7): row-version tokens of edited rows; null = row changed since the query |
| `data.previewPatch` | `GridPatchParams` | `{sql, statementCount, notes}` | The generated DML with literals, never executed |
| `data.applyPatch` | `GridPatchParams` | `GridApplyResult` (`blocked`, `conflicts`, `insertedKeys`) | One execution in one transaction (savepoint inside an open one); sidecar-enforced guards |
| `schemaCompare.run` | `{source, target}` (each `{sessionId, database, schema?}` or `{fileToken}`) | `SchemaCompareResult` (`compareId`, items with class/tags/changes, `possibleRenames`, `notes`, `migrationRefusal?`) | Reads both models in parallel; the last 4 comparisons are kept in the sidecar |
| `schemaCompare.objectSql` | `{compareId, key}` | `{source?, target?}` | One object scripted from each side's model for the diff view |
| `schemaCompare.migrationSql` | `{compareId, keys, renames?, includeDataLoss}` | `{sql, statements, warnings, skipped, transactional}` | Text only, never executed; keys and renames must belong to the comparison |
| `schemaCompare.exportModel` | `{sessionId, database?, schema?}` | `{fileName, json}` | A `.qschema.json` model the webview saves through the shell |
| `dataCompare.start` | `{source, target, key?, columns?, options?}` (each side `{sessionId, database, schema+table \| query}`) | `{compareId, executionId, key, columns, notes}` | Diff rows stream as Arrow frames under `executionId`; `dataCompare.progress` every 250 ms |
| `dataCompare.cancel` | `{compareId}` | `{cancelled}` | |
| `dataCompare.syncSql` | `{compareId, insert, update, delete}` | `{sql, statements, rows, notes}` | Literal INSERT / UPDATE / DELETE for the kept differences in one transaction; text only |
| `refactor.symbolAt` | `{sessionId?, database?, dialect, text, offset}` | `{target?, local?}` | The schema object / column at the cursor (resolved against the sidecar's snapshot), or a local symbol's spans |
| `refactor.findUsages` | `{sessionId, database?, target, tabs?}` | `{hits, unchecked, serverUpdated, objectsScanned, elapsedMs}` | Cached definitions (filled first) + the open tabs' text; hits are `exact` or `possible` |
| `refactor.previewRename` | `{sessionId, database?, target, newName, tabs?, include?, exclude?}` | `{objects, tabs, sql, statements, warnings, unchecked}` | Before/after per object, edits for open tabs, the guarded script (text only) |
| `meta.databases` | `sessionId` | `DatabaseInfo[]` | |
| `meta.snapshot` | `{profileId, database}` | `SchemaSnapshot` | From cache; triggers refresh if stale |
| `meta.objects` | `{profileId, database, ids, sessionId?}` | `SnapObject[]` | Cached objects by id with their columns (the Explorer's lazy levels, §8); `sessionId` for a session's own view (Phase D0d); at most 50,000 ids (`MetadataService.MaxObjectIds`, §13 rule 7) |
| `meta.foreignKeys` | `{profileId, database, ids, sessionId?}` | `SnapFk[]` | Cached foreign keys declared on the given tables: the webview patches a snapshot's FK list with them after an incremental refresh (completion audit 2026-11-25, H12); at most 50,000 ids |
| `meta.refresh` | `{profileId, database}` | `{jobId}` | Background; emits `meta.updated` |
| `meta.objectDetails` | `{profileId, database, objectId}` | `ObjectDetails` | Columns, keys, indexes, params from SQLite |
| `meta.definition` | `{sessionId, objectRef}` | `{sql}` | `sys.sql_modules` / `pg_get_functiondef` |
| `meta.dependencies` | `{sessionId, objectRef}` | `Dependency[]` | |
| `meta.search` | `{profileId, database, text}` | `ObjectRef[]` | Prefix + fuzzy over cache |
| `meta.script` | `{sessionId, objectRef, kind}` | `{sql}` | Script as CREATE/ALTER/DROP+CREATE/EXEC via `IObjectScripter`; triggers also ENABLE / DISABLE (text for a new tab, never executed) |
| `meta.rowCounts` | `{sessionId, database?, objectIds}` | `RowCount[]` | ER diagram "Load row counts": `sys.dm_db_partition_stats` (else `sys.partitions`, estimated) / `pg_class.reltuples` (estimated; unknown before ANALYZE); at most 50,000 ids, checked before the session is looked up |
| `lang.complete` | `{docId, text, offset, context}` | `CompletionItem[]` | Tier 2, §9 |
| `lang.diagnostics` | `{docId, text, dialect}` | `Diagnostic[]` | Parser errors |
| `lang.format` | `{text, dialect, options}` | `{text}` | ScriptDom `SqlScriptGenerator` |
| `lang.signature` | `{docId, text, offset}` | `SignatureHelp` | Proc/function params |
| `lang.folding` | `{docId, text, dialect}` | `FoldingRange[]` | From the AST |
| `lang.classify` | `{text, dialect}` | `Classification` | Destructive statements, DDL, `USE`, `BEGIN TRAN` |
| `lang.forget` | `{docId}` (1–512 characters) | – | M12: the webview disposed the document's model (a closed tab, a deleted notebook cell); every engine drops what it cached for that docId (§9) |
| `plan.get` | `{sessionId, sql, mode, confirmedRun, confirmedProd, confirmedDestructive}` | `{executionId}` or `{blocked}` | Estimated or actual (§11). Guarded like `query.execute` (the same refusals, Prod first run and destructive confirm), then planned as one execution of the tab: queued behind a running query, the plan as `query.plan`, the end as `query.done`, `query.cancel` and the §7 escalation end it. An actual plan runs inside a transaction that is always rolled back (a savepoint inside an open one); refused with the reason (`unsupported`) where it could not be undone: an engine without actual plans or without savepoints inside an open transaction, text that begins or ends a transaction, a write on MySQL, SQL Server's actual mode (it comes with the run, §16), SQL Server text that sets SHOWPLAN / STATISTICS XML / PROFILE |
| `plan.parse` | `{engine, raw}` | `{plan, format}` | A plan held as text (a result cell's SQL Server showplan XML or PostgreSQL EXPLAIN (FORMAT JSON) value) read by that engine's plan parser; nothing runs on a server. Untrusted input: ≤ 10 MB, XML without DTDs or external entities and ≤ 512 elements deep, text the parser cannot read refused (`invalid`) |
| `trace.start` / `trace.stop` | `{sessionId, scope}` | `{traceId}` | XEvents, §11 |
| `debug.*` | `debug.attach {sessionId, functionOid, callSql, breakpoints?, confirmedProd, confirmedDestructive}` | `{debugId}` or `{blocked}` | PostgreSQL pldebugger only, §11. The call is caller SQL on a target connection of its own: guarded like `query.execute` before anything opens |
| `history.list` / `history.search` | `{profileId?, database?, limit?, beforeId?}` / `{text, profileId?, limit?}` | `HistoryEntry[]` | Newest first, at most 2,000; FTS5 prefix terms for search. L17: each entry's `sql` is a preview — its first 500 characters (`sqlTruncated`, `sqlLength`) |
| `history.get` | `{id}` | `HistoryEntry` | L17: one entry with its whole text (`historyGone` once retention removed it) |
| `history.retention` / `history.setRetention` | – / `{days, maxEntries}` | `{days, maxEntries}` | L17: what history keeps (default 90 days and 50,000 entries; 1–3,650 days, 1,000–1,000,000 entries, `invalid` outside), §8 |
| `settings.get` / `settings.set` | | | `setting` table |
| `settings.patch` | `{key, set?, setWhenNew?, remove?}` (values JSON-encoded) | – | Members of an object setting (the webview's `ui.settings`) changed in one IMMEDIATE transaction: `remove`, then `setWhenNew` only when the setting held no members (no row, `{}` or not an object), then `set`; members already stored keep their value and place. Two instances saving at once each keep what the other wrote. Key and member names 1–128 characters, at most 256 names (`SettingsPatchLimits`), every value valid JSON, else `invalid`; refuses `guard.prodConfirmations` and the old `profile.groups` key (they go through `settings.set`); `storeBusy` when another instance holds the write lock past the busy timeout |
| `snippet.list` | – | `Snippet[]` | Built-in snippets (read-only, in code) then the user's (`snippet` table) |
| `snippet.save` | `{snippet}` | `Snippet` | Validated in the sidecar: title ≤ 200 chars, prefix `[A-Za-z0-9_]{1,40}` unique ignoring case per dialect (`snippetPrefixTaken`, with the field), body ≤ 256 KB UTF-8, ≤ 20 tags, ≤ 5,000 snippets; built-ins refuse (`snippetReadOnly`) |
| `snippet.delete` | `{id}` | – | Built-ins refuse |
| `monitor.start` | `{profileId, intervalMs?, panes?, databaseFilter?}` | `{monitorId, intervalMs, panes, engine}` | Server activity monitor (Phase B): one connection of its own (`Querithm Monitor`, read-only settings), ≤ 8 per sidecar, interval 1–30 s; data arrives as `monitor.snapshot` |
| `monitor.stop` / `pause` / `resume` / `setPanes` / `setInterval` / `setTopQueries` | `{monitorId, …}` | – | Applied on the next tick, no restart; nothing is sent to the server while paused |
| `monitor.texts` | `{monitorId, ids}` (≤ 500 content-hash ids) | `{texts, missing}` | Statement texts the webview evicted or missed (texts travel once in snapshots) |
| `monitor.killPreview` / `monitor.kill` | `{monitorId, key}` / `{monitorId, target, mode, confirmedKill, confirmedProd, confirmedLongRollback, expectedStatementStart?}` | `KillPreview` / `KillResult` | Guarded in the sidecar: target in the latest snapshot, exact identity re-checked on the server, Querithm's own and system sessions refused, Prod and long-rollback confirms recomputed; audit log without text, login or host |
| `monitor.requestDetail` / `monitor.diagnose` / `monitor.waitInfo` | `{monitorId, key}` / `{engine, waitType}` | `RequestDetail` / `Diagnosis` / `WaitInfo` | Interactive jobs (one pending per kind, 5 s queue limit); wait descriptions from the offline dictionary |
| `monitor.deadlocks` / `monitor.deadlockXml` | `{monitorId, fromMs?, toMs?}` / `{monitorId, eventId, confirmedText}` | `DeadlocksResult` / `MonitorFileResult` | Read-only (`system_health`; never creates an event session); the .xdl is written under `<data dir>/exports` |
| `monitor.history` / `monitor.historySettings` / `monitor.export` | `{monitorId, seq?}` / `{monitorId, minutes}` / `{monitorId, fromSeq?, toSeq?, includeText}` | `HistoryResult` / – / `MonitorFileResult` | In-memory history (1–60 min, ≤ 50 MB); export without text, login or host unless asked, under `<data dir>/exports` |
| `script.*` | | | Local script files via Rust fs plugin, not sidecar |
| `bench.synthetic` | `{rows, columns}` | `{executionId}` | The bench harness's synthetic result stream (metrics 11–13); registered only in a sidecar started with `QUERITHM_BENCH=1` (L10) |

**Deadlines (M5, 2026-11-03).** The webview sends no `$/cancelRequest`, and the drivers' command timeout defaults to none
(§13 rule 8), so a handler that waits on a server has a deadline of its own and then fails with `timeout` ("… did not
finish within 60 s: the server did not answer …"): 60 s (`InteractiveDeadline`) for session state, capabilities, switching
database, `tx.begin`, `data.rowTokens` (its execution-lock wait included), `meta.databases` / `definition` / `dependencies` /
`script` / `rowCounts`, `dataCompare.start`, `trace.start` and `debug.attach` / breakpoints / source — these answer in
milliseconds to seconds on a working server, so waiting longer means a lock or a server that stopped answering; 30 min
(`LongDeadline`) for `schemaCompare.run` / `exportModel`, `refactor.findUsages` / `previewRename`, which may first read every
definition of a large database (each schema-compare catalog read also has a 300 s command timeout). The token cancels
the driver's command; a catalog read on a borrowed SQL Server connection still going 5 s later has its connection closed
(SqlClient waits for the server's acknowledgement for good) and the pool discards it; the RPC answers at most 10 s after
the deadline either way. `tx.commit` / `tx.rollback` have **no RPC deadline** (8a review): a large rollback or a commit
waiting for a synchronous standby legitimately takes minutes, and a COMMIT cut short has an unknown outcome — PostgreSQL may
have rolled it back, and a retried COMMIT there succeeds with "no transaction in progress". They are bounded by
`SessionManager.TxEndLimit` (30 min) and end sooner when the tab is force-closed, disconnected, the engine restarts or the
app quits (`Session.Closing`). What a stopped or lost COMMIT reports is in §7 Transactions. `import.inspect` (a local file;
`import.cancel`), `debug.step` (ends when the target does or on `debug.detach`) and `tx.commit` / `tx.rollback` keep their
own bound; `ArchitectureRulesTests` lists them, and fails on any other handler without a
deadline. A deadline-bounded read on the tab's **pinned** connection (definition, dependencies, script, row counts,
capabilities, compare models, `data.rowTokens`) never silently ends the user's transaction (8a review,
`SessionManager.PinnedReadAsync`): where a failed or cancelled statement aborts the transaction and savepoints exist
(PostgreSQL, 25P02) it runs inside `SAVEPOINT querithm_read` … `RELEASE` and is rolled back to on any failure — the
savepoint commands have the cleanup bound, never the deadline; after a read that failed inside the savepoint, or was
cancelled on any engine (SQL Server with XACT_ABORT ON rolls back on the attention), the state is read again and sent
(`session.stateChanged`), and a transaction that ended or a connection that broke fails the RPC with `txLost` instead of
`timeout`. A savepoint that cannot be set (the connection busy with the tab's own query, a transaction already failed)
leaves the read as before, with no state read on a connection Querithm may not hold. Long work with a progress view and a cancel of its own (`query.*`, `import.*`, `dataCompare.*`, `meta.refresh`)
is unchanged.

**Notifications** (sidecar → webview, JSON-RPC notifications relayed by Rust as the Tauri event
`sidecar://notify`): `import.progress`, `dataCompare.progress`, `query.queued`, `query.started`, `query.messages` (M13:
`{executionId, messages[]}`, a run's server info/print/error lines with line numbers, coalesced — see below; the
single-message `query.message` stays in the contract and the webview reads both), `query.resultSet` (`{executionId, resultIndex, schema,
rowCountHint}`), `query.resultEdit` (`{executionId, resultIndex, edit}`: the final grid-edit verdict of a result set whose
first one was `rechecking`, §7 Grid editing; sent after `query.done`), `query.plan`, `query.done` (`{executionId, affectedRows, elapsedMs,
serverElapsedMs?, error?}`), `session.stateChanged`, `meta.updated`, `trace.event`,
`debug.event`, `monitor.snapshot` (full session rows each tick, new texts only), `monitor.stopped`, `session.blocking`
(the own-tab blocking banner), `dataPlane.state` (`{connected}`: the data plane lost or regained its reader),
`system.noticeAdded` (a `SystemNotice` met after start — history retention's first deletion — waiting in `system.notices`), `auth.prompt`
(`{message, verificationUrl?, userCode?}`: a device-code or browser sign-in waiting for the user, §6).

**Server-message floods (M13, 2026-11-03).** A run's messages go through its `MessageBatcher`: a message after a quiet
100 ms goes out at once (a `RAISERROR … WITH NOWAIT` progress line still shows while the batch runs); during a flood
the rest wait at most 100 ms or until 500 have gathered, and the run flushes them before its next `query.resultSet`,
`query.plan` and `query.done`, so the ledger keeps the order they happened in (statements that each return a result set,
such as MySQL SELECTs with a warning each, therefore send one batch per result set: never more notifications than result
sets plus one). A run forwards at most 20,000 server
messages (PRINT / RAISERROR, NOTICE, MySQL warnings, row-limit notes, a tool's lines); the rest are counted and one
warning before `query.done` says how many were not shown. Querithm's own lines (a cancel that did not stop, a lost
connection) are never capped. The webview appends a batch in place (O(batch), no copy of the log), keeps at most
20,100 lines per run, and sets the editor's error markers once per batch that holds an error. The host's notification
queue holds at most 10,000 notifications waiting for stdout; past that (the shell stopped reading) message batches,
progress, monitor snapshots and trace events are dropped and counted in the log, and lifecycle notifications are always
queued, so no run is left without its end. SQLite and DuckDB send no server messages.

**Data plane: Arrow IPC stream over the local socket.** One socket, multiplexed. Frame =
`[u32 length][u8 kind][16-byte executionId][u16 resultIndex][payload]` (little-endian; `length`
counts the bytes after itself). Kinds: `0x01` Arrow schema, `0x02` Arrow record batch (≤ 10,000
rows or ≤ 4 MB, whichever first), `0x03` end-of-result-set (payload: `u8 truncated`), `0x04`
end-of-execution. Each `0x01`/`0x02` payload is a self-contained Arrow IPC stream (schema
message + at most one batch), so the webview can decode any frame independently. Rust reads
frames and hands each one to the webview through a Tauri command that returns
`tauri::ipc::Response::new(Vec<u8>)` when the webview calls `results_next(executionId)`; Rust
buffers at most 8 batches per execution and applies backpressure to the sidecar by pausing
socket reads. The webview decodes with apache-arrow's `RecordBatchReader` and appends to the
grid's data source.

**Framing is never torn (2026-11-02, H2).** The socket is shared by every run, so a frame is atomic on it: the run's
token decides only whether a frame starts; once its first byte may be out, a cancel gives it 3 s (`FrameGrace`, shorter
than the cancel escalation's 5 s) and then the sidecar drops the client instead of leaving part of a frame, as it does
for any write that fails part-way (the run ends cancelled, or fails "the results channel … broke … Querithm is
reconnecting the results channel"; a run that finds no reader in the 30 s after such a drop is told the channel is
reconnecting, not to restart). The shell sees the pipe close and reconnects (below); later frames wait for the new
connection, the frames already written arrive whole. **Timing invariant (8a review):** a run's end-of-execution frame (and
a stream's end) waits `FrameDrainLimit` = 35 s (a cancelled run's: `CancelGrace`, 5 s, keeping §14 #15b's
`query.done` within 10 s of Cancel), then `FrameGrace`, before the client every tab shares is dropped, and
`FrameDrainLimit + FrameGrace > STALE_CONSUMER + 5 s` (35 + 3 > 30 + 5): a frame stuck behind the shell's one reader,
paused on another run's full queue, outlasts that pause instead of failing every tab's frames (it was 10 s + 3 s). A user's
Cancel of a frame mid-write is the one case allowed to drop sooner — `FrameGrace < CancelGrace` (3 s < 5 s), so the run
still ends inside the escalation's first step. `DataPlaneTimingTests` reads `STALE_CONSUMER` from `src-tauri/src/ipc.rs`
and `scripts/dev-bridge-relay.mjs` and asserts both relations, so changing either side (a shorter `STALE_CONSUMER` keeps
them) cannot silently break it. A
frame's `length` is at most 256 MiB (`FrameLimits.MaxLength` / `MAX_FRAME_LEN`, the same value on both sides): batches
flush at 4 MB, so one exceeds that only by its last row, whose cells are capped (text 1 M characters, binary 64 KB); a
data-compare batch flushes at 1,000 diff rows or 4 MB as well (its text is not capped, so only one row of very long values
comes near it). The sidecar fails a run
whose frame would be larger before writing a byte ("select fewer or shorter columns"); the shell
treats a larger or shorter length as a stream that lost its framing — nothing is allocated, the connection closes, it
reconnects. The `resultIndex` is a u16: a run streams at most 65,535 result sets (0xFFFF stays unused); past that its
statements still run and Cancel still ends it, but later result sets are skipped with one warning instead of wrapping
onto earlier ones (L13).

**A run nobody reads never holds the reader (2026-11-02, H3).** The shell reads the socket on one task, so a full queue
whose consumer stopped polling would stall every tab's results. A queue whose consumer has not called `results_next` for
30 s while it is full is dropped until its end-of-execution frame (logged); `results_next` long-polls for 20 s and a
reading consumer calls it again at once, so only a consumer that is gone reaches the bound. `results_next` answers a
dropped or already-ended run with the shell-made frame `0xFE` ("gone"), and the webview's loop ends with the reason.
`results_discard` drops a run's buffered and later frames (an entry its end removes); for a run whose end already
arrived it leaves nothing behind. The webview discards whenever a consumer goes before its stream ended: a disposed run,
a closed Data Compare or import preview (which also closes the execution — that cancels a compare's producer — and
cancels the compare), a frame that does not decode, the import wizard's DDL (§7 Import). The dev bridge's relay
(`scripts/dev-bridge-relay.mjs`, used by `scripts/dev-bridge.mjs` for the browser dev mode and the UI smoke) has the same
constants and rules — the length cap that ends the connection, 8 batches, the 30 s guard, `0xFE`, no entry left by a
discard after the end — and its test reads the constants out of `ipc.rs`. R1-3: any entry nobody asked for a frame for
30 s goes, full or not (a vanished consumer whose queue never filled, an end never read, a dropped run whose end never
came), swept at most every 7.5 s on a push or a poll and remembered as ended; and `Relay::clear` (the engine went) starts
a new generation, so the killed engine's reader, still draining its socket, makes no entry again. R1-4: the 19-byte
header is read before the payload, and a kind outside 0x01–0x04 is lost framing like a bad length (nothing allocated,
reconnect). R1-5: the relay logs only after its lock is released.

**When nobody reads the data plane** (the shell never connected, or its pipe closed): a frame waits at most 5 s for a
reader, then the write fails with `DataPlaneUnavailableException` and later writes fail at once until a reader attaches.
The run ends `failed` with the reason ("the results channel … is not connected"), runs no later batch, and the
sidecar sends `dataPlane.state {connected: false}`; the webview shows a banner with **Restart engine**, cleared by
`{connected: true}` when a reader attaches. Best-effort writes (the end-of-execution frame) are bounded at 10 s even
with a reader attached that stopped draining. The shell keeps trying to connect for 60 s and reconnects when the pipe
closes while the sidecar lives (the dev bridge does the same).

**Type mapping rules (sidecar side):** `decimal`/`numeric` → Arrow Decimal128 (PostgreSQL
`numeric` without typmod → Utf8); `datetime2`/`timestamptz` → Timestamp(µs, UTC) plus the
original offset in a sibling column when `datetimeoffset`; `varbinary`/`bytea` → Binary truncated
at 64 KB with a flag column `<col>__truncated`; `xml`/`json` → Utf8; `nvarchar(max)` →
LargeUtf8 truncated at 1 MB with `<col>__truncated`; `sql_variant`/unknown → Utf8 via
`ToString()`. **Dynamically typed columns (Phase D0f):** a provider marks a column whose reported type is not a
guarantee (`ColumnHint.Dynamic`; SQLite declared types and affinity) and it gets one stable schema for the whole result —
Utf8 with lossless text (integers in invariant decimal, reals in round-trip form including `NaN`/`Infinity`, text as is,
blobs in lowercase hex), the 1 MB truncation flag, and each cell's storage class in a hidden UInt8 sibling
`<col>__class` (0 null, 1 integer, 2 real, 3 text, 4 blob; field metadata `q:dynamic`, `ResultColumn.Dynamic` /
`ClassColumn`). Per-value classes travel only in Arrow, never in JSON DTOs; a later row of another class never changes the
schema. Grid edits lock such a column, and a result whose key is one is read-only. SQL Server and PostgreSQL report stable
types and are unchanged. **Numbers sent as text (M11, 2026-11-03):** a number no Arrow type here holds exactly travels as
exact text in a Utf8 column with field metadata `q:numeric` (`1`): PostgreSQL `numeric` without typmod (`NaN`,
`±Infinity` included) or with precision > 38, DuckDB DECIMAL / HUGEINT / UHUGEINT / UBIGINT / USMALLINT, MySQL BIGINT /
SMALLINT UNSIGNED, BIT and DECIMAL(p > 38) — every non-dynamic text column whose CLR type is decimal, ulong, ushort,
BigInteger, Int128 or UInt128. The webview gives it the number kind (right-aligned, charted, an Excel number within 15
digits; JSON keeps the exact string) and sorts it by a string key built from the text (sign, exponent, digits; no float
conversion; −Infinity < negatives < 0 < positives < Infinity < NaN as PostgreSQL orders them). Decimal128 cells sort by
their unscaled BigInt (exact; one scale per column), no longer through `Number`. Float32 cells show the shortest
decimal that reads back as the same float (`0.1`, not `0.10000000149011612`), in the grid, copy and export alike (L12);
the search costs 560–1,174 ns per value (up to 9 `toPrecision` calls; 1 M values, Node 24 on the dev laptop), so answers
are kept in a 16,384-slot direct-mapped cache: a redraw of 1,000 visible REAL cells costs 98 ns per cell, a value never
seen the same as before (W9, `src/results/model.ts`);
a MySQL / MariaDB TIME shows its sign once and hours past 24 (`-02:30:00`, `838:59:59.999999`, L11). The full value of a truncated cell is fetched on demand with `query.cell`, which
answers only while the execution is still open; otherwise it returns `unavailable`.

**Oracle (Phase D4 S04):** ODP.NET's `DbColumn` carries no Oracle type, precision or scale, and its CLR types round
(`NUMBER(12,3)` is a `Double`), so the provider describes every column from the reader's schema table
(`IDbProvider.DescribeColumns` → `ColumnShape`: the shown type name, the CLR type the encoder dispatches on, precision and
scale, and chunked openers for LOBs). `NUMBER(p,s)` → Decimal128(p,s) (a negative scale → Decimal128(p − s, 0), a scale
above the precision → Decimal128(s, s)); `NUMBER` / `FLOAT` without precision, or beyond 38 digits → exact text with
`q:numeric`; `BINARY_FLOAT` / `BINARY_DOUBLE` → Float32 / Float64 (NaN, ±Inf); `DATE` (it has a time) and
`TIMESTAMP(0–6)` → Timestamp(µs) read from the value's components, so BC dates arrive too (proleptic Gregorian, ISO year
numbering: Oracle's year −1 is 0000); `TIMESTAMP(7–9)` → exact text with every digit; `TIMESTAMP WITH TIME ZONE` → text
that keeps the zone (`2024-07-01 02:30:00.500000000 America/New_York`); `WITH LOCAL TIME ZONE` → the wall clock in the
session's time zone, which ODP.NET sets from this computer's zone at connect (µs or text by scale, as above);
`INTERVAL` → Oracle's own text (`-03-07`, `+01 02:03:04.123456789`); `RAW` / `LONG RAW` / `BLOB` → Binary; `CLOB` /
`NCLOB` / `LONG` / `XMLTYPE` / `JSON` → Utf8 with the 1 MB flag; `VARCHAR2` / `CHAR` / `ROWID` / `UROWID` → Utf8;
`BOOLEAN` → Bool; `VECTOR` → text as Oracle prints it (`[1.5,2,3]`); `BFILE` → its locator (`BFILENAME('DIR', 'f')`);
object, collection and REF types (`SDO_GEOMETRY`, `SYS.ODCIVARCHAR2LIST`) and cursor columns → a cell that names the type
and how to convert it in the query (ODP.NET reads none without a custom type mapping). `''` is NULL in Oracle and arrives
so. CLOB and BLOB values are read in chunks up to their length (sent with the prefetch) and the run's token is checked
between chunks, so a cancel stops a long LOB read part-way (any engine's streamed value now checks it). Ad-hoc parameters
(`:name`, `:1`) bind by name as VARCHAR2 text (CLOB past 32,767 characters); a batch gets only the binds its tokens name
(none in `CREATE …`, so `:NEW` / `:OLD` never bind).

**Versioning:** `ContractInfo.Version` is a constant; `system.ping` returns it; the webview
refuses to run against a mismatch.

## 6. Connections, sessions and switching

A query tab owns exactly one **session**; a session is bound to one (profile, database) and
borrows **physical connections** from a per-profile pool. Switching tabs switches sessions, which
costs nothing because nothing is reconnected.

| Object | Identity | Lifetime | Holds |
|---|---|---|---|
| `Profile` | profileId | SQLite | host, port, auth kind, user, TLS settings, optional SSH tunnel (bastion host, port, user, password/key file), environment (Local/Dev/Test/Staging/Prod), color, group; passwords and key passphrases only in keyring |
| `Pool` | profileId + credential epoch (+ database where connections are database-scoped) | While any session is open + 5 min idle | 0..N physical connections, max 8 per profile (setting); built from the stored profile only, and a session whose profile's connection settings changed is refused a new connection ("reconnect the tab"; an open transaction finishes on its pinned connection) |
| `Session` | sessionId | While its tab is open | profileId, current database, txState, pinned connection (nullable), execution queue |
| `Execution` | executionId | Until result sets are closed | reader, cancellation token, timing, result schemas |

**Rules**

1. `session.open` is lazy: nothing is dialed until the first `query.execute`, `meta.*` or
   `session.state` call.
2. A session with `txState == none` holds no connection between executions; it borrows one from
   the pool per execution and returns it. Oracle (Phase D4): the driver's own pool is off (`Pooling=false`, Core pools)
   and the pool key stays the profile — a connection reaches the profile's one service, and a schema chosen with
   `ALTER SESSION SET CURRENT_SCHEMA` is not a database (see the table below).
3. `tx.begin` pins a physical connection to the session until commit/rollback. Pinned
   connections are never shared. (An active Trace also pins, so the SPID filter stays valid.)
4. Two sessions on the same profile run queries concurrently on different physical connections.
   Pool exhaustion queues the execution and reports `query.queued` to the UI.
5. Closing a tab with an open transaction prompts: Commit / Roll back / Cancel (Cancel is the default and keeps the
   tab). Never silently rolls back, and a transaction is never left open without its tab; a commit or rollback that
   fails keeps the tab. Closing a tab whose query is still running asks first ("Cancel the running query?", Keep tab
   is the default), cancels, waits for the run to stop and reads the session state again before rule 5 applies;
   bulk closes keep running and open-transaction tabs and say how many they kept (§16). An **unknown** transaction state
   (`TX ?`: the server could not say) counts as open everywhere (M9): tab close, bulk close, disconnect, switching
   connection or database, the update dialog, the restart banner and quitting ask about it ("may have an open
   transaction"), and the sidecar refuses `session.close` of an unknown-state session unless forced, as for an open one.
   A COMMIT or ROLLBACK the user asked for that succeeds but leaves the state unreadable closes the pinned connection
   (the server ends whatever is left) and the state is none, so a tab is never stuck at `TX ?` (not for a session-owned
   connection, whose in-memory database would go with it). Grid edits and imports read an unknown state on the connection
   first and write nothing when it stays unknown (a transaction of their own would end or nest into the user's).
6. Pool connections are validated with a 1-byte roundtrip (`SELECT 1`) only if idle for more
   than 30 s.
7. Every physical open reads the connection's own server identity (`SessionKey`: spid + `login_time` / pid +
   `backend_start`) before it is handed out, so the activity monitor can recognise Querithm's connections. A failed
   connection fails the open and frees the slot. When the server refuses the read itself on a working connection (an
   explicit `DENY` on `sys.dm_exec_sessions`, `pg_stat_activity` revoked, a compatible server without the view or column,
   no own row returned), a tab or dedicated connection is kept unidentified and serves queries, and the monitor refuses
   every kill while one is open (`querithmUnidentified`, §16); the monitor's own connections must identify themselves,
   so a monitor on such a server stops with the reason.

**Connection ownership (Phase D0d).** A provider declares per profile who owns its connections (`LifetimeFor`): **pooled**
(servers: the rules above) or **session-owned** (file and memory databases): each session opens one connection on first
use — through a one-slot pool of its own, so probing and the lifecycle invariants below hold — and keeps it pinned until
the tab closes, transaction or not. Nothing else borrows it: helpers (definitions, scripting, metadata refresh, compare
reads) take the session's execution lock (`SessionManager.LeaseAsync`), so they wait for a running query instead of sharing
the connection. Closing the tab follows the same lock: once the close is accepted it cancels the leases (`SessionLease.Token`)
and the session's runs (the §7 escalation), then takes the lock before it closes the connection — at most
`CloseWaitLimit` (15 s, longer than the escalation), after which it closes anyway and logs it. A pinned server connection
closes the same way. The connection never closes under a command still reading on it: DuckDB keeps the database, and on
Windows its file lock, until that reader goes, and the file could not be opened again. A session-owned connection that is lost is discarded once; an in-memory database is then marked lost and
every later use says so (`memoryLost`) — no helper or reconnect ever opens a fresh, empty in-memory database in its place
(`OpenDedicatedAsync` refuses memory profiles). A file database without a tab is read by one short dedicated connection.

**Physical connection lifecycle** (`Querithm.Core/Sessions/Pool.cs`; every transition is a compare-and-set under the
pool lock, every I/O runs outside it)

| From → to | Trigger | Rule |
|---|---|---|
| (none) → Probing | a borrower takes a free slot | open + identity read outside the lock; failure → slot released, nothing registered; a read the server refuses on a working connection → registered unidentified (rule 7) |
| Idle → Probing | a borrower picks an idle connection | validation (idle > 30 s) and re-identification run outside the lock; a probing connection is invisible to other borrowers |
| Probing → Leased | probe succeeded | `LeasedBy` = the session id |
| Probing → Idle | probe cancelled, connection still open | returned like any other connection, never dropped |
| Leased → Idle / next borrower | `ReturnAsync` (not pinned): the transaction state is read first, outside the lock; `Return` only where the caller just read it as none (after an execution) | handed straight to the first queued waiter, else idle; returning twice is a no-op |
| Leased (pinned) | open transaction, active Trace | stays leased to its session between executions; never handed to anyone |
| any → Discarded | broken on return, returned inside an open or unknown transaction or with an unreadable state (Phase D0b), a closed session left a transaction open, pool closed | disposed once, slot freed once (idempotent) |
| shutdown | `CloseAllAsync` | queued borrowers fail `poolClosed`; idle connections disposed; leased ones on return |

Invariants (tests in `ConnectionLifecycleTests` with fakes that detect overlap and I/O under the lock, and in
`ConnectionLifecycleIntegrationTests` on both engines): one command at a time per physical connection; no database I/O
under the pool lock; a probing or leased connection is never handed to another borrower; no double dispose and no double
slot release; a queued borrower that is cancelled (or reaches its queue bound) after being granted passes the slot or
connection on; a cancel never rolls back the user's transaction and keeps the session on its pinned connection (a
server-side rollback, SQL Server `XACT_ABORT ON`, is detected by the post-execution transaction read and reported);
a connection lost while pinned is discarded once and the user is told. The monitor's own connections (monitor, kill
control) are dedicated, never pooled, and a kill never runs on a tab's connection.

**Database switching per engine**

| Engine | Mechanism | Cost | UI promise |
|---|---|---|---|
| SQL Server | `SqlConnection.ChangeDatabase()` on the borrowed connection; pool key stays the profile | One `USE` roundtrip | "instant" is allowed |
| PostgreSQL | A database is a separate connection string; pool key becomes (profile, database) | Full connect (TLS, auth) on first use, then pooled | Show a spinner the first time; never say instant |
| MySQL / MariaDB (Phase D2) | COM_INIT_DB (`ChangeDatabase`) on the borrowed connection; `USE db` in a script also switches the tab | One roundtrip | Like SQL Server |
| SQLite (Phase D1) | None: a connection is one database file (`main`, plus the session's `temp`); `session.changeDatabase` refuses with the reason | — | The database picker shows `main` only |
| Oracle (Phase D4) | None: the service (or PDB) is the connection target; `session.changeDatabase` accepts the same service (case-insensitive) and refuses any other with the reason. Schemas are namespaces inside that service: `ALTER SESSION SET CURRENT_SCHEMA` changes name resolution on the connection it runs on (re-read after the batch, §16 "Oracle result origins"), never the session's database | — (metric 8.oracle n/a) | The database picker shows the one service |

A session's database is shown in the tab header and the status bar. Changing it is an explicit
action (dropdown, or `USE` typed in the editor, which the tier-1 scanner detects and offers to
apply to the session). Executing a batch that contains `USE x` changes the session's database
for subsequent batches and updates the header.

**Environment safety**

- `environment == Prod` gives the tab a 2 px band in the profile color (fitted to 3:1 on every tab surface) and the
  status bar its top edge; the default Prod color is red. Other environments have no band: on a tab the database name
  carries the environment color (§12, §16).
- First execution on a Prod target per app launch shows a confirm dialog with the server and
  database names. The target is the profile as stored now — environment, engine, host, port, file, default database —
  and the tab's database (L1, 2026-11-03): a profile edited to Prod guards its open tabs at once, a changed host or
  another database asks again, and a tab opened as Prod stays guarded after the profile is marked otherwise, until it is
  opened again (its connections still go where the Prod profile pointed).
- Statements classified destructive (DELETE/UPDATE without WHERE, DROP, TRUNCATE, ALTER, MERGE … THEN DELETE on Prod)
  are detected by ScriptDom before execution and require a second confirm. Detection is on the
  AST, not regex. Dynamic SQL counts too (L5): `EXEC('…')` / `sp_executesql N'…'` of literal text is classified as a
  script of its own, and text built at run time (`EXEC (@sql)`), PostgreSQL / DuckDB / MySQL `EXECUTE` of a statement
  not prepared in the same text, `PREPARE … FROM @var` and a DO block's `EXECUTE format(…)` cannot be checked, so they
  count as destructive (`dynamicSql`); `PREPARE … AS / FROM 'literal'` classifies the stored statement (MySQL's literal
  with a charset introducer, `_utf8mb4'…'`, included), as do MariaDB's `EXECUTE IMMEDIATE 'literal'` and SQL Server's
  legacy `sp_sqlexec 'literal'`; `sp_MSforeachtable` / `sp_MSforeachdb` run a command template once per table or
  database and always count as `dynamicSql` (8a review). Round-3 review 2026-11-26: the RPC-level procedures classify
  their statement literal (`sp_prepexec`, `sp_prepare`, `sp_cursorprepare` / `sp_cursorprepexec` / `sp_cursoropen`);
  `sp_execute`, `sp_cursorexecute`, `xp_cmdshell`, `sp_execute_external_script`, `OPENQUERY` and `OPENROWSET` with a query
  run text that cannot be checked (`dynamicSql`); `RESTORE DATABASE / LOG` is a finding (`restore`). Before, each ran with
  only the first-run confirm on production. A procedure's statement argument is the positional one when the arguments
  up to it are positional (T-SQL puts them first), else the named one; a name given twice is unknown text (Gemini review
  2026-11-26: `sp_executesql N'DROP …', N'@stmt nvarchar(20)', @stmt = N'SELECT 1'` classified the SELECT). T-SQL literal dynamic SQL is parsed without the parse cache, so
  a script of many `EXEC('…')` never pushes the editors' parses out (`TSqlParsing.ParseUncached`; the text cache holds as
  many entries as the document cache, 16). SQLite has no SQL-level dynamic SQL. The same guard covers query.execute, plan.get and debug.attach (§7, §13 rule 7).
- Connections can be put in groups (`group.*`, §5). A group has no color and no default environment: it never changes a
  profile's environment or any environment cue (Prod stays red everywhere), and the Prod guards read only the
  profile's own environment. With "Show groups" on, grouped connections sit under Group › Environment › Connection;
  connections without a group stay exactly where and as they are (there is no "No group" row).

## 7. Query execution pipeline

Every execution is a state machine running on the sidecar's thread pool; the UI only ever sends
two messages (`execute`, `cancel`) and reads frames.

**States:** `Queued → Running → Streaming(resultIndex) → Done | Failed | Cancelled`.
Transitions are published as `session.stateChanged` and `query.*` notifications. A run is `Cancelled` only when the cancel
stopped work still to do (M10): requested while a statement was still running — even one whose driver then returns
normally, as MySQL's `KILL QUERY` makes `SELECT SLEEP(n)` return 1 — or before a later statement. One that lands after the
last statement completed (while the run reads the batch's warnings, restores session options or reads the state) leaves
it `Done`, or `Failed` with its first error.

**Steps in `ExecutionService.RunAsync`**

1. Resolve the session; if `txState == open` use the pinned connection, else borrow from the
   pool.
2. Split the text into batches on `GO` (SQL Server only, ScriptDom batch separator; never a regex
   over string literals). Each batch is one driver command; the whole set is one execution.
3. Build the command: `CommandTimeout` from the profile (default 0 = none),
   `CommandBehavior.SequentialAccess`, and for SQL Server `SET STATISTICS IO, TIME ON` when the
   option is set.
4. Register `query.cancel` → `CancellationTokenSource.Cancel()` plus `SqlCommand.Cancel()` (TDS
   Attention) / `NpgsqlCommand.Cancel()` (CancelRequest). Both are out-of-band and work
   mid-result-set. **Cancel always ends the run** (closing the tab and the idle watchdog take the same path):
   - after 5 s a run still going has its connection closed where the driver allows it
     (`IDbProvider.CloseAbortsCommand`: SQL Server only — SqlClient has no cancellation timeout of its own, and a
     server that never acknowledges the Attention would hold the run forever at the default command timeout of 0).
     The connection is claimed under the run's gate and closed on its own task, never under a lock; the run discards
     it, and the lost-connection path tells the user an open transaction is gone. PostgreSQL and MySQL break such a
     connection themselves after their driver's `CancellationTimeout` (closing them from outside is not an abort:
     Npgsql's Close drains the command, MySqlConnector's breaks the pending call); SQLite and DuckDB interrupt
     in-process and are never closed mid-command.
   - after 10 s a run still going is told as it is (8a review — "Restart the engine" there was wrong for runs that end by
     themselves): one past its statements and finishing its cleanup (a rollback, restoring options, the state read, each
     under `Cleanup.Limit`) gets an info line that the tab frees itself within 60 s; one still in its driver call a warning
     that it may end by itself (the drivers give up on an unanswered cancel) and that a restart frees it otherwise; only a
     run still going 60 s later (`StuckLimit`, 70 s after Cancel) is reported as stuck (error) with the way out. 15 s after
     Cancel the webview shows a warning banner offering **Restart engine** ("it may still end by itself within a minute").
   - a run cancelled while queued behind another one ends at once and leaves the running one's state alone.
5. Subscribe to `SqlConnection.InfoMessage` / `NpgsqlConnection.Notice` and forward each, with severity, line number and
   procedure name, through the run's coalescing batcher as `query.messages` (§5, M13).
6. `ExecuteReaderAsync`; for each result set: emit schema frame, read rows into an Apache.Arrow
   `RecordBatch` builder, flush every 10,000 rows or 4 MB, emit `0x03` on `NextResult()`.
7. On completion emit `query.done` with `RecordsAffected`, client elapsed, and server elapsed
   parsed from `STATISTICS TIME` messages when present. Never present client elapsed as server
   time.
8. Dispose reader, command, and return the connection unless pinned. On any exception after a
   transaction was pinned, keep it pinned and report `txState` so the user decides.

**Guards (§13 rule 7).** `query.execute`, `plan.get` and `debug.attach` run caller SQL, so all three call one guard
(`QueryGuard.Check`) before anything runs: the classifier's refusal (file and configuration policy, a hard error), then on
Prod the first-run confirm (`GuardReason.ProdFirstRun`) and the destructive confirm (`Destructive`; unparsable text
counts as destructive), each answered `{blocked}` and sent again with the confirmation. Querithm-generated writes use
`QueryGuard.Tool` (`ProdWrite` every time). Prod is read from the profile as stored now and the tab's own snapshot — the
stricter of the two — and the first-run confirm belongs to a target, not only a profile (§6). Cleanup that runs after a
cancel (rollbacks, restoring session options, the state reads after a run) is bounded by `Cleanup.Limit` (60 s): a server
that stopped answering cannot hold a run, a tab or a pooled connection for good; when it fires the connection is treated
as lost.

**Row fetch limits.** Default `maxRows = 50,000` per result set, editable per tab and settable to
unlimited (`0`; the sidecar refuses a negative limit). When the limit is hit the sidecar stops reading, emits `0x03` with `truncated = true`,
and the grid footer shows "50,000 of ? rows". Unlimited mode spills to a temp Arrow file on disk
when a result set exceeds 512 MB in memory, and the grid reads slices from the file (not built yet, §16).

**Transactions.** Autocommit is the default. `tx.begin` is explicit (toolbar, or `BEGIN TRAN`
detected by ScriptDom with a prompt to pin). The top bar shows `TX` with its elapsed time next to
Commit / Rollback (its border goes to full strength after 5 minutes; Commit / Rollback wait while a
query runs); an unknown state shows `TX ?` with both; the status bar notes the pinned connection.
Every begin, commit, rollback, savepoint and state read — `tx.*`, grid edits, import savepoints and the generic
INSERT loader, data compare's read-only reads, actual plans (§11) — goes through the provider's
`ITransactionControl` (Phase D0b); its `TransactionTraits` record each engine's rules (autocommit default, DDL implicit
commits, savepoints and release, read-only transactions, whether a failed statement aborts the block). A commit is strict:
when the server already ended the transaction it fails (SQL Server 3902) and the state is read again, so it is never shown
as committed; a rollback is a no-op when nothing is open. A COMMIT that is stopped (`TxEndLimit`, the tab closing) or
whose connection drops never says "try again" (8a review): the state is read again; still open → "stopped before it ran:
the transaction is still open"; ended, unreadable or connection gone → `txOutcomeUnknown` ("whether the transaction
committed is unknown: the server may have rolled it back. Check the data …"; the tab shows none, `TX ?` or none). The
session remembers it (`Session.CommitOutcomeUnknown`, cleared by BEGIN and by a COMMIT / ROLLBACK that ran): the next
COMMIT first reads the state — as does any COMMIT while the state is unknown — and one that finds no transaction fails with
`txNone` ("no transaction was open … the COMMIT that was stopped earlier either committed it or the server rolled it
back") instead of succeeding, as PostgreSQL's warning-only and MySQL's silent COMMIT outside a transaction would. A
ROLLBACK that is stopped reports success when the state reads none, "still open" when open, and otherwise asks to roll
back again or close the tab; one whose connection drops says the server rolled back. If the engine itself stops during a
COMMIT, the webview says the outcome is unknown rather than showing the transport error. Executing `COMMIT`/`ROLLBACK` text also updates txState by inspecting connection state after the
batch (SQL Server: `@@TRANCOUNT` on the pinned connection after each batch; PostgreSQL:
`NpgsqlConnection` transaction status; Oracle: `DBMS_TRANSACTION.LOCAL_TRANSACTION_ID` on the pinned connection).

**Oracle (Phase D4).** `tx.begin` turns the driver's autocommit off and has the server allocate the transaction
(`DBMS_TRANSACTION.LOCAL_TRANSACTION_ID(TRUE)`, §16 "Oracle transactions"); a PL/SQL `BEGIN … END;` block is never taken
for a transaction begin. DDL commits **before and after** the statement — also when it fails after parsing — so a DDL
batch inside an open transaction commits it (`TransactionTraits.DdlCommitsImplicitly`): the state is read again after the
batch and the tab leaves `TX`, as for MySQL. Typed `COMMIT` / `ROLLBACK` update the state the same way; savepoints exist
without a release (`ReleaseSavepoint = false`), read-only transactions are `SET TRANSACTION READ ONLY`. Tests: `OracleProviderIntegrationTests` (begin → insert → rollback checked from an independent
connection, DDL ends the transaction and commits, typed COMMIT / ROLLBACK, savepoints, read-only).

**Parameterized execution.** The editor recognizes `@name` (T-SQL) and `$1`/`:name`
(PostgreSQL) that are not declared in the script; the run dialog collects values and passes them
as driver parameters, never by string substitution.

**Grid editing (Phase 8, M1).** `query.resultSet` carries `edit: ResultEditInfo`, decided in the
sidecar from the provider's exact column origins and the cached schema: editable only when every
table column comes from one base table and the result holds its primary key (else a NOT NULL unique
index); otherwise read-only with the reason on the lock button, in the footer and in a notification when the lock is
clicked (§12). **The verdict follows the metadata, not the moment it was cached (2026-11-22).** A read-only verdict that
out-of-date metadata may explain — no snapshot yet, a table or its columns missing from it, or origins the provider
calls stale (`TracedOrigins.Stale`: the query names a table the snapshot does not hold, or the result's columns are not
the cached ones) — is sent as `rechecking`; after the run let go of its connection the sidecar reads the database's
metadata again (`MetadataService.RefreshedAsync`: one more catalog read, queued behind a running one, bounded by
`ExecutionService.RecheckLimit` 30 s), decides every such result set again from what it kept of it (`ResultTrace`: the
reader's column schema, the batch text, the connection's scope — neither reader nor connection is touched) and sends
`query.resultEdit` with the final verdict, always: a table created or altered in another tool, or by an earlier
statement of the same run, becomes editable with no refresh and no second run, and an empty table takes its first row.
A verdict that stays read-only against freshly read metadata says so and is final for the same reason on the same
database for 60 s (`RecheckSettle`), so a result no refresh can make editable costs one catalog read, not one per run;
a read that fails or runs out of time leaves the first verdict with that reason, scrubbed, and is tried again on the
next run. What the query's shape explains (a join, an expression, a batch position, a system view) is never read again.
An editable result with one column the cache does not list yet keeps its verdict (it is never changed under an edit in
progress); the metadata is read again behind it, for the next run. Providers say why they traced nothing, in words for
the user: SQL Server predicts **per position** — the result sets before the first statement whose results cannot be
counted (EXEC, an IF / WHILE / TRY around a SELECT, DBCC, GOTO) keep their origins, the ones after it name that statement
("run the SELECT on its own"); statements that return no rows (a conditional DROP, TRUNCATE, GRANT, WAITFOR DELAY,
cursor DECLARE / OPEN / CLOSE, a loop of updates) cost nothing, an OUTPUT clause or a cursor FETCH is one untraced set,
RETURN ends the list. The shape check shared by PostgreSQL, SQLite, DuckDB and Oracle (`ResultShape`) leaves out a
subquery used as a value or a condition of a SELECT whose FROM list has ended: it feeds no result column and adds no
rows, so `SELECT * FROM t WHERE v = (SELECT max(v) FROM t)` is editable; a subquery inside the FROM list, a CTE body and
a statement that is not a SELECT are read as before. On SQLite a subquery in the select list still counts: its driver
reports that subquery's column as the result column's origin (`(SELECT name FROM t p WHERE p.id = t.id + 1)` came back
as t.name, editable, and an edit wrote the next row's name into this one), so only its WHERE / HAVING / ORDER BY
subqueries are left out. DuckDB's token predictor reads parentheses in the WHERE / ORDER BY /
LIMIT tail and in select items (an item with them is an expression); Oracle's takes MODEL, SAMPLE, PARTITION, WINDOW,
FULL, LEFT, RIGHT, VERSIONS as column names where they stand as operands (they are not reserved). Edits are staged in the webview
(`src/results/staging.ts`: cell edits, new rows, deletions, undo/redo) and never sent on blur.
Lost updates are caught with the engine's row version — PostgreSQL `xmin`, SQL Server a
`rowversion` column — read lazily for edited rows (`data.rowTokens`, which also checks that the
displayed values still hold); without one, the original values of the changed columns are compared
as typed parameters (float, LOB, xml/json and 7-digit time values are not compared, and the preview
says so). `data.applyPatch` re-validates the table and columns against the sidecar's own metadata
(the webview names no table), builds parameterized statements (deletes, updates, inserts), runs
them as one execution through the same lifecycle as `query.execute` (queueing, pinned connection,
history, notifications) in one transaction — or a savepoint inside an open one — reading SQL
Server's `@@ROWCOUNT` straight after each statement (trigger DML inflates `RecordsAffected`) and
generated keys through `OUTPUT … INTO` a table variable / `RETURNING`. Any statement matching no row
rolls everything back and returns the server's current rows as conflicts. On Prod every such write
needs confirmation (`GuardReason.ProdWrite`, not only the first run) and deletes the destructive
confirm, enforced in the sidecar. Apply is all or nothing whatever ends it (H5): a cancel (Cancel interrupts the running
statement as it does a query's), a lost connection or any other exception rolls back to the savepoint, or out of the
patch's own transaction, before the error goes back (`cancelled`: "nothing was written"); a savepoint the server already
dropped (a doomed SQL Server transaction, SQLite after an interrupted write) takes the whole transaction and the tab is
told; when no rollback can run the connection is closed and the run reports it lost (the server rolls back). The COMMIT
runs under `Cleanup.Limit`, not the run's token: once every statement ran, a cancel is too late to change anything. A
COMMIT the server refuses on a working connection reports nothing written (`applyFailed`); one cut short by a lost
connection reports `outcomeUnknown`, and the webview then refuses to apply that staging again until the query is re-run,
so its inserts are never sent twice. In the webview one Apply per staging is in flight (H6): a second Ctrl+S, a key repeat
or the button joins the first instead of writing again. Editing stays open meanwhile, and a successful Apply commits
exactly what its patch carried (W2): a cell edited again while the patch was on its way keeps its newer value staged
over the written one, a new row added meanwhile stays new, other edits and deletions stay staged, and a sent new row
edited meanwhile keeps those edits on the row it became; a failed Apply leaves everything staged. An engine without savepoints (DuckDB) refuses grid edits and
imports inside an open transaction up front with the reason (L15).

**Import (Phase 8, M3).** Explorer → database → Import data…, table → Import data into this table…,
or Ctrl+Alt+I. The file is picked with the shell's dialog: Rust (`src-tauri/src/files.rs`) keeps the
path and hands the webview a token; the IPC relay refuses a `filePath` the webview names (a null is dropped), refuses
`import.inspect` / `import.run` without a token that resolves, and injects the token's path (M1), and a token runs one import only: `import.run` holds it until
the reply, and only a reply with a `jobId` spends it, so the confirmed retry after a Production guard
block still works (§13 rule 6 holds for the sidecar too; the dev bridge mirrors this with an upload). `FileInspector` detects the format (CSV,
TSV, JSON array, NDJSON, XLSX via `System.IO.Compression` + `XmlReader`, no package), the encoding
(BOM, strict UTF-8, else Latin-1), the delimiter and the header, then profiles **every** row in one
streaming pass: narrowest type per column on a lattice (Int32 → Int64 → Decimal → Double, Date →
DateTime; leading zeros stay text, only ISO dates count), max length, NULLs with their first rows,
HyperLogLog distinct estimate. The target check runs against the sidecar's cached metadata: a new
table gets an editable CREATE TABLE; an existing one gets per-column verdicts (fits / widen with the
ALTER / mismatch / NULL into NOT NULL / missing / required but unmapped). All DDL runs through the
normal guarded `query.execute` first (its frames discarded in the shell; the wizard waits at most 10 minutes for each
statement, then cancels it and says so, and an engine that stops meanwhile ends the wait with "whether it took effect
is unknown"). The load runs as one execution (history, guards — Prod asks
every time) with the provider's `IBulkLoader`: SQL Server `SqlBulkCopy` (streaming, name mappings,
the user's options, its own `SqlTransaction`; per-chunk transactions in batches mode so the committed
count is exact), PostgreSQL `COPY … FROM STDIN (FORMAT csv)` (the server's input functions parse every
type), and a generic multi-row INSERT for engines without a native path. Values that do not convert
reject their row into a reject log (`<data dir>/imports/*.rejected.csv`, reason per row); the load
stops after the user's limit (default 0 = first bad row). Cancel rolls the transaction back (to the service's savepoint inside the
user's transaction); when that rollback cannot run the connection is closed, as for a grid Apply (H5). Every COMMIT a loader
sends of its own (one transaction, or each batch) runs under `BulkTransaction.InCommit`: one the server refuses on a working
connection is a failure that wrote nothing (that batch); one that finds its transaction already gone — SQLite and DuckDB
check before sending and throw `NoTransactionOpenException` (an interrupted statement rolled it back) — sent nothing and
says so ("nothing was written"; 8a review: it read as an unknown outcome, and grid Apply's COMMIT is treated the same);
one cut short — the connection lost, a cancel — may or may not
have committed, so `import.progress` ends with `errorCode: "outcomeUnknown"` (the code grid Apply uses) and the reason, and
the wizard will not import into that table again in this run of the app until the user ticks that they checked it
(`src/import/uncertainImports.ts`; a later import into it that succeeds clears it), so a blind retry cannot load the rows
twice.

**Import limits (L8, `ImportLimits`).** Profiling reads every row before anything loads, so a crafted file is refused at
`import.inspect` (`importFile`, the limit named) instead of filling memory: at most 4,096 columns (CSV / TSV fields per
record, distinct JSON keys, XLSX columns holding a value; SQL Server allows 1,024 per table, 30,000 wide, PostgreSQL
1,600, MySQL 4,096, InnoDB 1,017, SQLite 2,000, DuckDB more — a file may be wider than its target, unmapped columns are
skipped, so the widest common limit bounds the profile), 64 Mi characters per value (8a review: it was the grid's 1 Mi
text limit, which refused real files such as a megabyte's base64; profiling holds one record at a time, a value at the
limit is 128 MB as a .NET string, and past it MySQL's default `max_allowed_packet` of 64 MB refuses the value anyway; an
unterminated CSV quote stops there and the message names the line it opened on), 128 Mi characters per record (twice the
value limit; a CSV record, an NDJSON line, a JSON array's object), and the preview's 200 rows within 16 M characters — a
value longer than the grid's 1 Mi characters is previewed cut there, as the grid would show it, and imported whole. An .xlsx
has at most 10,000 archive entries; each part is read only up to the size its archive declares (more is refused), a
worksheet up to 4 GB uncompressed (streamed), the shared strings (kept in memory) up to a sixteenth of the memory the
runtime may use, between 128 MB and 512 MB (512 MB on the 14 GB §14 machine; a larger workbook is refused with "save the
sheet as CSV … and import that"), other parts up to 64 MB, and a part of
16 MB or more that expands over 200 times its compressed size is refused as a decompression bomb. Empty formatted cells
(often out to column XFD) add no width. A JSON key first seen at row N counts rows 1…N−1 as NULLs at once instead of
replaying them.

**Grid wiring (webview).** `ResultsPanel` holds one Arrow table per result set and feeds Glide's
`getCellContent` by `(row, col)` lookup on the Arrow vectors; no row objects are materialized.
Sorting and filtering operate on an index array over the Arrow table (client side, up to 1M
rows). Export to CSV/JSON runs in a web worker over the same Arrow data.

## 8. Metadata cache and local store

One SQLite database at the OS app-data path (`%APPDATA%/querithm/store.db`,
`~/.local/share/querithm/store.db`, `~/Library/Application Support/querithm/store.db`), WAL
mode, owned by the sidecar. Autocomplete and the explorer read only this file; they never wait on
a server. The schema is in `sidecar/Querithm.Core/Store/Schema.sql` and matches the original
spec's tables: `profile` (no password column, ever), `schema_snapshot`, `obj`, `col`, `param`,
`fk`, `idx`, `definition_cache`, `history` + `history_fts` (FTS5), `script`, `setting`, `snippet`
(the snippet library, user data never logged), `completion_usage` (accepted completion items per database for ranking:
uses and the last use, at most 2,000 rows per database, deleted with the profile, never logged), and `profile_group`
(stored connection groups: `name_key` = `GroupNames.Key`, the display name; a group is also any name a profile carries in
`profile.group_name`, §5).

**Schema versions.** `PRAGMA user_version` is `LocalStore.Version` (13). Opening a file written by an
older build runs the migration steps first (v1 → v2: `obj.parent_object_id` added and every
`schema_snapshot` marked `stale`, so the next refresh lists triggers; v2 → v3: the `snippet` table; v3 → v4:
`profile.location` and `profile.file_grant_id`, NULL — a server — for every existing profile, Phase D0a; v4 → v5:
`history.preview` and `history.sql_length`, NULL in older rows, L17; v5 → v6: `obj.no_rollback_engine` and
`idx.not_key` for grid editing, every `schema_snapshot` marked `empty` so its next refresh is a full one that fills them; v6 → v7:
`obj.note` and `schema_snapshot.notes`, D4 S05; v7 → v8: `obj.spec_object_id` and `obj.members` for Oracle packages, and every
fresh Oracle `schema_snapshot` marked `stale` so its next refresh lists them, D4 S08; v8 → v9: `obj.target_object_id`, an
Oracle synonym's target, and every Oracle `schema_snapshot` not in error marked `empty` so its next refresh is a full one that
fills it, D4 S09; v9 → v10: `obj.row_address`, D4 S10; v10 → v11: the `completion_usage` table, created by Schema.sql;
v11 → v12: the `profile_group` table, created by Schema.sql, nothing imported or rewritten; v12 → v13: `fk` rebuilt with the
key (profile, database, parent table, name), rows kept, and every snapshot not in error marked `empty` so its next refresh is a
full one — a foreign key's name is unique per schema (SQL Server, Oracle) or per table (PostgreSQL), and under the old key
(profile, database, name) one schema's FK replaced another's of the same name, completion audit 2026-11-25 M20; an older build
reads and writes the same columns and its INSERT OR REPLACE / DELETE by parent work the same under the wider key, so the step is
downgrade-safe), then
`Schema.sql`, all in one transaction: a crash mid-migration leaves the file at its old version and the
next open runs the steps again. A file from a newer build keeps its version, and an `obj` row whose kind this build does not
know is left out of the snapshot and of search, never read as another kind (D4 S08).

**Upgrades, damage, two instances (M22).** The transaction is `BEGIN IMMEDIATE` and `user_version` is read inside it, so
a second app instance opening the same old file waits for the write lock (busy timeout, then the driver's retry) and
then sees the new version: one migration runs. Before the first step on an existing file, a copy of it as the older
build left it — WAL content included (`VACUUM INTO` on a second connection while the migrating one holds the lock
unwritten) — is kept as `store.db.v<old>.bak` (0600), the newest two kept; a copy that cannot be made is logged and the
upgrade goes ahead. At start (`LocalStore.OpenOrRecover`) a file SQLite reports damaged — `SQLITE_CORRUPT` /
`SQLITE_NOTADB`, or an open or upgrade that fails some other way (not busy, locked, full, read-only, I/O, permission)
followed by a failing `PRAGMA quick_check` — is moved aside with its -wal / -shm / -journal as
`store.db.corrupt-<UTC time>` and a fresh store is made; the webview tells the user once (`system.notices` →
banner: profiles and history were reset, keyring passwords untouched, the kept file's name). quick_check does not run on
a good open: it reads every page (measured 52 ms for a 29 MB store with a warm cache), which the cold start has no room
for. **Downgrade rule:** an older build keeps working on a newer file only while every step since its version is
additive — new tables, new nullable columns, data it may ignore; a change that renames, drops or redefines what an older
build reads needs a new file (and a new rule here), never an in-place step. **A downgrade is never damage (8a review):**
an open that fails on a file whose `user_version` is newer than the build's (read through SQLite, else from the header's
bytes 60–63), or with a schema that does not parse ("malformed database schema" is `SQLITE_CORRUPT` too), throws
`StoreRefusedException` and leaves the file exactly as it is — no `.corrupt-` copy; the host runs that session on an empty
in-memory store and says why once (`system.notices` code `storeRefused`: update Querithm, or move store.db aside; nothing
made in this session is saved). Busy / locked (another connection holding the file exclusively), read-only and I/O
failures are thrown as before and never set aside (`StoreRecoveryTests`).

**History (L17).** Every run's text (secrets masked, L4) goes to `history` with its first 500 characters as `preview`
and its length; `history.list` / `history.search` (the history dialog asks for 300) send the preview — an older build's
rows are cut on read — and the dialog fetches one entry's whole text with `history.get` when it is opened. The FTS index
holds whole texts. Retention (`history.retention` / `history.setRetention`, the `history.retention` setting, edited in the
history dialog): entries older than 90 days, and the oldest beyond 50,000, are deleted by default (1–3,650 days,
1,000–1,000,000 entries). A pass runs 30 s after the sidecar starts, after every 500 runs and when the setting changes, on
the thread pool, one pass at a time, deleting 1,000 rows per statement (each its own short write transaction; the delete
trigger keeps the index in step). The first pass that deletes anything on a store — on the first start after an upgrade,
every entry past 90 days — raises one `historyPruned` notice naming the setting (8a review: it went without a word); it
waits in `system.notices` and `system.noticeAdded` tells the webview to take it now (a banner, or a toast when a banner
already shows); never again on that store (`history.retentionNoticed`).

**Secrets an older build kept (8a review).** Rows written before L4 kept a typed password as is, and L4's first mask
`'***'` was itself a literal (re-running `ALTER ROLE app PASSWORD '***'` from history set the password to `***`). The v5
step re-masks every history row with its engine's rules (`LocalStore.HistoryRedactor`: the row's profile's engine; every
engine's rules in turn when the profile is gone), the error text too, and keeps `history_fts` in step (its terms held the
secrets: each changed row is deleted from and re-added to the index, then the index is optimized), with `secure_delete` on
for the step so the old text is overwritten in the file. It reads every history row once, at that upgrade only; a failure
leaves the rows as they were (a savepoint) and the upgrade goes ahead. **The copy made before the upgrade
(`store.db.v<N>.bak`) keeps the old content as it was** — by design it is the file the older build left, so it can be put
back — until a later upgrade's copy replaces it (the newest two are kept); the WAL may hold old pages until SQLite's next
checkpoint.

**Triggers in the snapshot.** DML triggers are objects of kind `trigger` whose `parent_object_id` (in
the DTO `SnapObject.parentObjectId`) is their table or view. SQL Server: `sys.objects` types `TR`/`TA`
(database DDL triggers are not in `sys.objects` and stay out); PostgreSQL: `pg_trigger` rows that are
not `tgisinternal` (the FK triggers), marker `(pg_trigger.xmin << 32) | trigger function's xmin`, so
`CREATE OR REPLACE TRIGGER` and a replaced function both count as a change; definition
`pg_get_triggerdef`. The trigger function stays a `func`. Triggers are listed in the explorer under
their table, and are left out of every name lookup (completion, refactor targets), since SQL never
names them and a PostgreSQL trigger may share its table's name.

**Refresh algorithm (`MetadataRefresher`)**

1. `meta.snapshot` returns the cached rows immediately and marks the snapshot `stale` if
   `refreshed_at` is older than 10 minutes or the session just connected. The background refresh starts only when the
   profile can be opened unattended (`SessionManager.CanOpen`, Phase D0a): a remembered secret for a password/token sign-in;
   always for Windows/Kerberos (before the first open and after a sidecar restart too); a browser or device-code sign-in only
   after the user signed in once in this sidecar; a file database with its injected grant; never for a memory database.
   The webview asks again when a server becomes connected (`installSnapshotListeners`): restored tabs load their schema
   at startup, often before the sidecar holds the credentials, and that first `meta.snapshot` started no refresh. A row
   left `refreshing` by a sidecar that closed mid-refresh is marked `stale` (`empty` when nothing was ever read) when the
   next one starts (`MetadataStore.ResetInterruptedRefreshes`), and a refresh that ends without a result because its
   session closed clears the status too: while it stayed, no refresh started for that database, on its own or when asked.
2. A background job per (profile, database) — or per (profile, database, session) for a session's own view — fetches
   `modify_date` for all objects in one query. **Session scope (Phase D0d):** `meta.snapshot`, `meta.refresh`, `meta.objects`,
   `meta.objectDetails`, `meta.search`, `lang.complete` and `lang.signature` take an optional `sessionId`, which must be a live
   session of the profile. An in-memory database's snapshot is that session's alone; objects a provider marks
   `SessionLocal` (temporary tables) go to the session's view, laid over the shared snapshot; both live in an in-memory SQLite
   store (`SchemaCache.Ephemeral`), never on disk, and are dropped when the session closes (a refresh still running then
   writes nothing). `meta.updated` carries `sessionId` for a session's view. A session-owned refresh runs on the session's own
   connection after its execution; while that session's transaction is open or unknown it is deferred (the shared snapshot
   is marked stale, never given uncommitted objects) and runs once the transaction ends (`TransactionEnded`).
   SQLite (Phase D1): one query over `main.sqlite_schema` and `temp.sqlite_schema`; the marker hashes each object's SQL plus,
   for a table, its indexes' and triggers' SQL (foreign keys are in the table's SQL); ids are stable hashes of (schema, type,
   name), grouped once per read (before, each table scanned every entry: 4,000 tables took 593 ms against 16 ms for 500,
   completion audit 2026-11-25 M23); `temp` objects are session-local; details come from `pragma_table_xinfo` /
   `pragma_index_list` / `pragma_index_info` / `pragma_foreign_key_list` in one query each, for the tables asked for only (their
   names as a JSON parameter: an incremental read of one table read every table's columns, M23), and views one at a time — a
   view over a dropped table cannot be described, and in the joined query its error failed every refresh of the file (H14);
   it is listed without columns and the object note "invalid: its columns cannot be read (…)" (only for SQLITE_ERROR: a
   busy, locked or I/O error fails the read as any other, instead of dropping a healthy view's columns — review
   2026-11-25). A view's marker also covers one hash of every table's and view's SQL, so a base table created again reads
   the view again. A foreign key written without a column list (`REFERENCES customers`) names the parent's
   primary key in its declared order, and one whose parent has no key of that width, or cannot be described (a broken
   view), is left out (M26: the pair came out with an empty column and tier 1 offered `o.customer_id = c.""`). DuckDB's stamps group a table's indexes once too (3,200
   tables: 350 → 143 ms). Oracle (Phase D4): one `ALL_*` query with server-computed `STANDARD_HASH`
   markers, ids `ALL_OBJECTS.OBJECT_ID`, namespaces and unreadable views as §16 "Oracle namespaces" / "Catalog notes". Server engines, as before:
   SQL Server: `sys.objects` joined to `sys.schemas`; PostgreSQL: `pg_class`/`pg_proc` with
   `pg_namespace`, using `xmin` as the change marker since PostgreSQL has no modify date. A relation's marker hashes
   (`hashtextextended`, 64 bits) its `pg_class.xmin`, its columns' highest `pg_attribute.xmin` and the oid and xmin of each
   of its `pg_index` rows (with the index's own `pg_class.xmin`: `ALTER INDEX … RENAME` changes only that row),
   `pg_constraint` and `pg_attrdef` rows, each part COALESCEd so an empty list cannot shift the others, each list read
   through its catalog's index on the relation: `CREATE INDEX` updates `pg_class` in place, and a new or dropped index, key
   or foreign key changed neither of the first two (audit H13, reproduced on the fixture). `md5()` fails on FIPS-mode
   servers; `hashtextextended` needs PostgreSQL 11, as the query's `pg_proc.prokind` already does (review 2026-11-25). The
   first refresh after the upgrade sees every relation as changed once. SQL Server reads a
   foreign key per constraint object, never by name (a name is unique per schema only, M20).
3. Objects whose `modify_date`/`xmin` changed, were added, or were removed are diffed; only those
   have their columns, params, indexes and FKs re-fetched (one batched query per table, chunked
   by 500 object ids).
4. Writes happen in one SQLite transaction; `meta.updated` fires after commit with the count of
   changed objects. The webview invalidates only the affected completion entries: it re-reads the changed objects
   (`meta.objects`) and their foreign keys (`meta.foreignKeys`), replaces a changed or removed table's FKs and drops those
   pointing at a removed table — before, the patch kept the old FK list, so a new FK never reached JOIN suggestions and a
   dropped table's FKs stayed (audit H12). A load that fails, or answers `error` with no objects, is retried by `ensure()`
   — which completion calls while the index holds no objects — after 5 s, the wait doubling up to 60 s (`retryDelay`, M21),
   at most 8 times (`MAX_RETRIES`) and never after `needsSecret`; the list's row then says to refresh (review 2026-11-25:
   an `error` answer built an empty index, so typing never retried, while the row said "retrying"). An engine restart or
   stop puts an entry left `refreshing` or `loading` back to `stale` (its cached schema kept), since no answer to the old
   engine's refresh will come and a `refreshing` entry refused every refresh asked for it; a load the restart overtook
   writes nothing. A `stale` `meta.updated` without changed ids (a DDL deferred in an open transaction, step 5) changes
   the status only — it reloaded the whole snapshot before; a patch takes its status from the event, and one whose reads
   fail leaves the entry `stale` with the error, its cached schema kept, so the next refresh can run.
5. After any DDL executed through the app (ScriptDom classifies the batch), the refresher runs
   immediately for that database, and for the one the run started in when a `USE` moved it (M22). A pooled session whose
   transaction is open (PostgreSQL, SQL Server: DDL is transactional; MySQL and Oracle commit DDL at once and read it
   now — review 2026-11-26) defers it until the transaction ends — COMMIT,
   ROLLBACK, or a lost connection — and marks the snapshot `stale` meanwhile: a pool connection does not see the uncommitted
   DDL, so the read found the catalog as before and called it fresh, and the toolbar's Commit then read nothing again
   (audit H11, reproduced on the fixture). A refresh that runs meanwhile (stale, or asked for) keeps the snapshot `stale`,
   also for a database the transaction left after its DDL (a `USE` later in it). The deferral and the transaction's end
   meet under one lock (`Session.DeferIfInTransaction` / `TakeDeferral`), the handoff comes before the snapshot is marked
   `stale` and a read follows when a COMMIT took it in between (review 2026-11-26: Stale first let a refresh publishing
   in between call it fresh, and a store that could not be written lost the handoff), and the DDL event carries the database the run ended in, read before the run lets go of the tab — review
   2026-11-25: a COMMIT between the check and the deferral could leave the snapshot stale for good, and a queued `USE`
   could make the handler read the wrong database. A lost pinned connection ends the transaction and runs a deferred
   refresh; a store that fails after DDL is logged (scrubbed) and never faults the run. A forced close, a COMMIT with no
   pinned connection and a rollback of a closed tab's transaction end it too and read; a lost in-memory database drops it
   unread. A closed file tab's DDL is read as the shared view, and a session-owned tab decides the handoff again under
   its lease, since a run queued ahead of the read may have opened a transaction (review 2026-11-26) — and writes `stale` before the
   lease goes. A forced close that also forgets the profile's password (temporary retention, last tab) drops the
   deferral instead of starting a read that cannot sign in (Gemini review 2026-11-26); the snapshot stays `stale`.
   **While the app runs (M22),** the webview checks the schema of every database an open tab reads with an incremental
   `meta.refresh` every 10 minutes and when the window gets the focus back (at most every 2 minutes per database), on a
   connected server only, not while the window is hidden, and not for a database a tab holds an open transaction on:
   DDL from outside the app was never seen before a restart or a manual refresh. DDL that names
   another database inside one statement (`CREATE TABLE OtherDb.dbo.t`) reaches that database's snapshot through this check.
6. Full refresh (user action) truncates the metadata tables for that (profile, database) and
   reloads.

**Lazy explorer.** The object tree loads one level per expand; a database with 20,000 tables
shows the Tables node with a count and renders children in a virtualized list. Nothing is fetched
from the server on expand unless the snapshot is `error`.

**Password retention.** Profiles store `passwordRetention` (`once`, `session`, `duration`, `forever`) and optional `passwordRetentionMinutes`, never a password. New profiles default to `once`; absent policy on legacy profiles means `forever`. Rust keeps `once` and `session` passwords in memory: `once` lasts until explicit server disconnect or app exit, and `session` until app exit. `duration` uses an OS-keyring entry under `<profileId>:timed`, containing the password and an absolute expiry timestamp, so durations such as 7 days survive app restarts. Expiry is checked before every credential use against wall time and, within the process, monotonic elapsed time; expired vault entries are removed when accessed. The UI offers minute/hour/day presets and custom units. Reading or testing a credential does not extend its deadline. The editor and sign-in dialog share these options. Changing to connection/app-session retention deletes the persistent keyring entry. “Forget” removes both indefinite and timed vault entries. Expiry requires a password for new sessions, while existing sessions may continue using their pool credentials. SSH secrets retain their separate keyring setting.

**Secrets.** The sidecar never sees a password at rest: Rust reads its memory cache or the keyring at `session.open`
time and passes the secret in the RPC params over stdio, which is process-local. The sidecar
holds credentials in memory for active sessions and connection pools, and clears temporary credentials when the last session closes.

## 9. Autocomplete engine

Two tiers answer every keystroke: tier 1 in the webview answers in under 1 ms from a cached
snapshot; tier 2 in the sidecar refines with a real AST. The popup never waits for tier 2; tier 2
results replace tier 1 items in place if they arrive while the popup is open.

**Tier 1: `src/editor/completion/scanner.ts` (webview, synchronous).** A hand-written tolerant
tokenizer for the active dialect (keywords, identifiers incl. `[bracketed]` and `"quoted"`,
strings, comments, numbers, operators, `@variables`, `$n` params). From the token stream it
computes a `CursorContext` (clause, statementStart, tablesInScope, ctes, variables, qualifier,
prefix, execTarget).

Rules: statement boundaries are `;`, `GO`, and a statement-starting keyword at depth 0 — never after `.`, inside
parentheses or before `(` (a column or function named like a verb, audit H6), except that a reserved SELECT, INSERT,
UPDATE, DELETE, MERGE, WITH, CREATE, ALTER, DROP, TRUNCATE, DECLARE, EXEC, EXECUTE, CALL or SET that begins a new line
starts the next statement even after `WHERE`, `AND`, an operator or a T-SQL `label:` (review 2026-11-25: the unfinished
clause swallowed the next statement, in completion and in Run current statement; unreserved verb-named words such as
`comment` or `start` stay names); MySQL `INSERT … SET` / `REPLACE … SET | SELECT` stay one statement (M19);
`tablesInScope` is collected from the whole enclosing statement (so `SELECT o.| FROM Orders o`
works), but a derived table of a FROM list without LATERAL / APPLY before it, and a CTE body, see only what they declare
themselves (`JOIN (SELECT | FROM customers) d` offered the outer `o.*` and the aliases `o` and `d`, every engine; correlated
subqueries in expressions still see the outer query). A derived table hides only the query whose FROM holds it, not the
queries around that one (`EXISTS (SELECT 1 FROM (SELECT … WHERE o.cid = c.|) d)` offers `c`, both tiers, every engine —
review 2026-11-25: every outer level went); on DuckDB a derived table is lateral without the keyword; a derived table never
offers its own alias inside itself; MySQL `CONVERT(expr, type)` takes the type second and nothing is offered after `CONVERT(expr USING`, T-SQL keeps
`CONVERT(type, expr)` (M19); a foreign key whose column pair is unknown gives no JOIN snippet (M26). The incremental re-lex
after an edit restarts at the run of non-space characters around it, not at the line start (one 458 KB line: 11.6 / 27.4 ms
→ 0.77 / 3.14 ms median / p95, M16); `WITH name (cols) AS (...)` registers a CTE; after `EXEC name` the context is `execArgs`;
the qualifier is resolved against aliases, then CTEs, then schemas, then databases.

| Context | Items offered |
|---|---|
| from, join, update, insertInto, delete | tables, views, TVFs, CTEs, synonyms; schema-qualified unless `dbo` |
| select, where, on, groupBy, having, orderBy, set with no qualifier | columns of all tablesInScope (alias-prefixed when more than one table, or when the one table has an alias — `FROM emp e WHERE id|` inserts `e.id`), aliases, variables, scalar functions, keywords; a column already in the GROUP BY list is offered once, first |
| set target (`SET |`, `SET a = 1, |`, MERGE … `UPDATE SET |`, ON CONFLICT … `DO UPDATE SET |`, `ON DUPLICATE KEY UPDATE |`) | only the columns of the table the statement writes, bare — PostgreSQL, SQLite and DuckDB reject a qualified target and no other source's column can be set (audit M9, both tiers); a MySQL multi-table UPDATE (`UPDATE a JOIN b … SET |`) offers every table's columns, qualified. The value after `=` sees every source |
| any clause with qualifier = alias | that table's columns only |
| on | columns, plus FK-based join condition snippets `a.Id = b.ParentId` |
| exec | procedures, sorted by recently used; inside `CALL p(|` the routine's arguments, never routine names (values where arguments are positional: MySQL) |
| execArgs | the target proc's parameters as `@name =` snippets with type hints |
| declare | types |
| use | databases |
| insertColumns / values | columns of the INSERT target; a `VALUES (...)` placeholder snippet |

Ranking: exact prefix > camel-hump match (`cId` → `CustomerId`) > substring; within a rank,
columns of the nearest table first, then usage count. Keywords are never ranked above schema
objects when the context expects an object.

**Tier 2: `Querithm.Intelligence.TSql` (sidecar, async, debounced 120 ms).** `lang.complete`
parses with ScriptDom (error recovery), walks the AST to the fragment containing the offset, and
resolves CTE and derived-table projections, `SELECT *` expansions, temp tables and table
variables, proc parameter types for `EXEC`, and scope inside a procedure body (parameters, local
variables, cursors). Parse results are cached per docId and reused for diagnostics, signature,
folding and the destructive classifier. M12 (2026-11-03): the full ScriptDom parse (AST and token stream) is kept for at
most 16 documents, least recently used out first, plus 8 by text alone (classification of a run right after the editor
parsed it): a 10,000-line procedure's parse retains 24 MiB (`GC.GetTotalMemory`, this machine), and the cache only pays
off for the documents being edited now; before, every tab or cell ever opened kept its parse. The lexed `DocModel`
(256 documents) and the PostgreSQL-family caches (`PgDocument`, `DocumentScan`, 64 each, shared by PostgreSQL, MySQL,
SQLite and DuckDB) keep their bounds. When the webview disposes a model (a closed tab, a deleted notebook cell) it sends
`lang.forget {docId}`, and every engine drops that document from all of these at once. Completion never parses the
whole document: T-SQL tier 2 parses the statement at the cursor (placeholder and repairs, never cached — completion audit
2026-11-25, H3) and the declarations above it (cached by text, at most 32 Ki characters each and 512 Ki in all; when
full, entries unused for 10 s make room, else the new text is not kept — the cache used to start over partway through a
keystroke, so declarations past the budget never hit, §14 #5e). The repair ladder parses at most 240,000 characters of
repairs after its first attempt (about §14 #5's 150 ms; counted in characters, not time, so a busy machine does not
change the answer — review 2026-11-26), and skips a statement over 200,000 characters before the cursor (measured before the text after the cursor is copied);
the token fallback answers then.

**Bounded work (completion audit 2026-11-25).** `lang.complete` and `lang.signature` run as the document's newest
request: one still running for the same docId is cancelled when another arrives, and any ends at 3 s
(`LanguageService.Tier2Deadline`); a cancelled request fails with code `cancelled`, which the webview ignores without
caching anything for the word. The engines check the token between steps (T-SQL: per declaration and per repair
attempt; the PostgreSQL family: at every nested column resolution and every 1,024 tokens of the shared tokenizers and
statement splitters — `Tier2Cancellation`, a per-thread scope that never fires outside a request, so the guard's
classification never stops). The PostgreSQL family's resolver works out each CTE or derived table once per scope
(before, a chain of k CTEs of n columns cost about n^(k-1) projections; 6 × 10: 1,515 ms); its depth / recursion fallback
is never cached, and a temp table the depth limit cut short is kept per (table, depth) — a chain of 12 left a direct
read of the third table empty (review 2026-11-25). Every T-SQL call that parses or walks a ScriptDom tree runs on a
256 MiB stack (`DeepStack`, §16). A superseded request ends within a median 0.08–0.23 ms of the newer one on a fake
engine that waits on the token; on the real PostgreSQL-family engines a 1 MB document cancelled at 3 ms, 40 % and 70 % of
its run stopped after a median 0.06–8.6 ms, worst single run 21.5 ms, once MySQL, Oracle and SQLite also check while
they map their tokens to the family's (`Tier2Cancellation.Map`; before that pass, unchecked, let a cancel at 70 % run on
92–208 ms in the integration run). A cancel after the last check lets the answer finish a few milliseconds later (§14 #5d;
before the review, PostgreSQL and SQLite never stopped there and the others took 400–500 ms). The 500-item cut
(`CompletionFilter`) keeps the best matches first — prefix of the label or its last dotted part, then camel hump, then
substring — and only then sort order: by sort text alone, 500 substring matches could push out the one name that starts
with the word (M3). Documentation a service builds per item (T-SQL: an object's column preview, a function's signature) is
built only for the items the cut keeps (`DeferredDocs`, M4): on 10,000 tables the T-SQL answer before the filter went from
a median of 108–154 ms to 16–19 ms (§14 #5b). The PostgreSQL family keeps its per-schema rules (each holds a snapshot
index) for at most 16 schemas per dialect, least recently used out first (`RulesCache`, M13): the schema of a `USE` or
`ALTER SESSION SET CURRENT_SCHEMA` was read while it was typed, one index per letter, and the webview's login schema is
untrusted.

**Monaco wiring.** Completion provider (trigger chars `. @ ( ,`, space, and `[` where `[x]` is a name: SQL Server,
SQLite) returns tier 1
synchronously with `incomplete: true`, then re-triggers when tier 2 items differ. A list opened by a typed space or comma
with nothing typed yet is shown only where an object name comes next (`FROM |`, `JOIN |`), so Enter after `FROM t o ` or
`a, ` starts a new line instead of accepting a keyword. Enter is `acceptSuggestionOnEnter: "smart"`: in a list that
opened by itself it accepts only an item that changes the text (a keyword typed in full, the "Loading schema…" row start
a new line). Lists re-opened from code (tier 2, a schema or row counts arriving) are auto lists (`{ auto: true }`) so the
same rule holds, and tier 2 opens a new list only while the cursor is still in the word it asked for and no Escape was
pressed since. Items merge by name and kind family (a column `Count` and the
function COUNT stay two items); where tier 1 has the item its insert text wins (the dialect's quoting: a reserved word
delimited, an alias as written) and tier 2 refines the detail — except for a schema object (table, view, synonym, table
function, procedure, function, type), whose tier-1 description below is kept. **List rows (2026-11-25).** An object row
shows its bare name; the description on the right starts with its schema, the default schema included (`dbo`,
`public`, `main`), then its kind unless it is a table (the icon says so), then its column count and row count or what it
returns: `sales · 42 cols · ~12k rows`, `sales · view · 8 cols`, `dbo · function → int`. The schema is left out once the
user typed it (`sales.|`). The name is never repeated on the right, and the item's identity (merge key, usage, ranking)
stays the qualified label, so one name in two schemas is two rows and Enter inserts what it did before (`sales.Orders`,
`Orders` in the default schema). T-SQL scalar functions are identified by their two-part name in every schema, as tier 2
offers them, so a dbo function is one row. An object only tier 2 lists (past tier 1's 500, or a context tier 1 does not
read) is found in the snapshot by tier 2's label (`schema.name`, or a default-schema bare name; never a bare function
name, which may be a built-in, and never after a typed qualifier) and shown the same way, still filtered on its
qualified label. An object's details pane (its columns) is built only for the at most 500 items the list keeps. Tier 2's
answer is cached per word (model, profile,
database, session, snapshot version, word start, the text before it, the rest of the statement after the word, and the
word it was asked with — the request sends the text and offset of that moment), so extending the word keeps its items,
another word at the same place (typed after a backspace) asks again, an edit later in the statement (`FROM dbo.Orders x`
to `FROM dbo.Customers x` under `x.|`, audit M15) asks again, and a schema refresh asks again; an older answer never
replaces a newer one. The cache key's hash is incremental per model (FNV states every 4,096 characters, re-hashed from the
last one before the change), so a keystroke in a 1.3 MB script hashes at most 8,192 characters (M16: 2.6 ms → 0.41–0.45 ms
median); the key itself is unchanged. The statement's tail in the key is hashed whole up to 16 Ki characters; a longer one
by its first and last 8 Ki plus its length (review 2026-11-25: the whole tail was hashed on every keystroke; an edit in the
middle of a longer tail that keeps its length is not seen). Inside a routine body that tier 1 reads as a string, the rest
of the body is the tail (M15 there too). After Up, Down, PageUp or PageDown in an open list, no answer re-opens it from code
until the next keystroke: Monaco re-focused the first row, so Enter could accept another item than the one selected
(audit, low); the answer waits in the cache. No list opens inside or right after a number (`> 1.|`, audit H8). Each tier-1 item's filter text starts with what
was typed, so Monaco's fuzzy score is equal and tier 1's ranking decides the order. The range replaces the whole word
under the cursor and an opened quote with its closing one (the item is inserted fully quoted in the style opened); a quote
right before the cursor that closes a name (`"orders"|`) opens nothing. Library snippets are not offered in an alias or
name slot or inside an opened quote. While the schema loads, fails or the server is disconnected — and until the index holds
an object, also while it refreshes (M21) — the list's first row says so; a fresh, empty database shows no such row. Tier 2 sends only the items whose
name matches the word being typed (prefix, camel hump or substring, as tier 1), at most 500 in rank order
(`CompletionFilter`, all engines); an answer that hit the cap is asked again as the word grows (§14 #5b). Ranking uses
accepted items per database (`lang.usage.record` / `lang.usage.list`, the `completion_usage` table): uses halved every two
weeks since the last use; a JOIN item counts for the table it joins. Table items show their row count from catalog
statistics (`meta.rowCounts`, loaded once per snapshot version in the background through a session already open — a
keystroke never connects a server — and tried again 30 s after a failure, schemas up to 5,000 tables; "rows n/a"
where the engine has none, SQLite before ANALYZE). Synonyms, temporary tables and table functions have their own kinds and
icons. T-SQL temporary tables and table variables get their columns from the batch above the cursor (CREATE TABLE,
DECLARE … TABLE, SELECT … INTO); PIVOT / UNPIVOT results and FOR SYSTEM_TIME references keep their alias. Column and
table comments are not shown: no engine's catalog query reads them yet; signature help →
`lang.signature`; definition → read-only tab from `meta.definition`; hover from the snapshot;
diagnostics via `setModelMarkers` debounced 300 ms; Monarch tokenizer per dialect; folding from
tier 2's AST.

**PostgreSQL** uses the same tier 1 scanner with a `pg` dialect table (quoted identifiers, `$$`
bodies, `::` casts). Tier 2 (`Querithm.Intelligence.PgSql/Completion`, `CompletionTier =
"tier1+tier2"`) is **scope-aware completion on `PgTokenizer` tokens, not a full parse** — there is no
PostgreSQL parser in the sidecar, so diagnostics stay empty and the server reports syntax errors on
execution. It resolves:

- statement scopes (`PgScopeBuilder`): FROM / JOIN / `,` sources with aliases, visible inside the
  SELECT level that declares them (correlated and LATERAL subqueries see outer ones, sibling subqueries
  do not, and neither does a derived table of a FROM list that is not LATERAL: `JOIN (SELECT | FROM customers) d` offered
  the outer `o.*`, which every engine of the family rejects there — completion audit 2026-11-25, found by the tier-2
  corpus). Only the other items of its own FROM level are hidden (PostgreSQL, MySQL, Oracle and SQLite reject them,
  checked on each): the query levels around it stay visible, as the engines resolve them, and no derived table sees
  itself (review 2026-11-25: every outer level went); DuckDB's derived tables see their siblings too (implicit lateral,
  checked; rules flag `ImplicitLateral`). CTEs with explicit `(cols)` or inferred projection columns (`*` and `t.*` expanded, `AS`
  and bare aliases, `::` and `CAST` types, `count`/`sum`/… result types); derived tables and `VALUES`
  with alias column lists; set-returning functions (snapshot columns or an `AS x(a int, …)` list);
  INSERT / UPDATE / DELETE / MERGE targets (their columns for `SET`, `RETURNING` and data-modifying CTEs), found past MySQL
  IGNORE / LOW_PRIORITY / DELAYED / HIGH_PRIORITY and SQLite / DuckDB `OR …` modifiers, and `REPLACE INTO`'s; MySQL
  `VALUES(col)` keeps the SET slot and `STRAIGHT_JOIN` makes a multi-table UPDATE;
- inside `$tag$` bodies (`PlpgsqlBlockScanner`, nested bodies included): the CREATE FUNCTION /
  PROCEDURE header's parameters (named, or `$n`) and `RETURNS TABLE` columns, `DECLARE` variables with
  types (`%TYPE` resolved, cursors), record fields from `FOR rec IN query`, `SELECT … INTO rec`,
  `%ROWTYPE` and a table's row type, and `NEW` / `OLD` / `TG_*` in trigger functions. Block scoping is
  approximated: a name counts from its declaration to the end of the body. An unterminated `$$` (while
  typing) runs to the end of the document;
- temp tables the script creates (`CREATE TEMP TABLE` with columns, `LIKE`, or `AS query`), anywhere
  before the cursor; `INSERT INTO t (|` column lists (already listed ones left out); named arguments
  `p => ` for `CALL proc(|` and function calls; signature help with overloads and the active (or named)
  parameter.

Columns are alias-prefixed when several sources are in scope or the one source has an alias (not in a SET list),
like tier 1; names that need it are
quoted (mixed case, reserved words). Anything it cannot place answers nothing, and tier 1 alone stands.
Metric 27 gates its latency.

**Oracle (Phase D4 S09)** runs the same engine on `OracleTokenizer` tokens and `OracleSplitter` statements
(`Querithm.Intelligence.Oracle/OracleCompletion`, `CompletionTier = "tier1+tier2"`): unquoted names fold to upper case and
compare exactly, `"x"` is exact; unqualified names resolve in the current schema — the last `ALTER SESSION SET
CURRENT_SCHEMA` before the cursor, else the login's schema the webview sends as `lang.complete.schema` — then through PUBLIC
synonyms (written bare, never as `PUBLIC.x`); a synonym reads its target's columns (`SnapObject.TargetObjectId`, chains
followed, none across a database link). A PL/SQL unit is cut into the statements of its body at `;` and the block words
(DECLARE, BEGIN, THEN, ELSE, ELSIF, LOOP, EXCEPTION, labels, a header's IS / AS), so cursor queries and the SQL inside blocks
complete like SQL; declared variables and parameters are not offered. Nothing is offered inside strings (`q'[…]'` too, also
unterminated), comments, hints, database links or SQL*Plus lines. Calls take `name =>` arguments; signature help knows
standalone routines (`ALL_ARGUMENTS`) and package subprograms from the specification's member lines (D4 S08), one signature
per overload, through a PUBLIC synonym of the package too. Metrics 5.oracle / 27.oracle gate it.

## 10. Stored procedure workflows and object explorer

**Open for edit.** Explorer → Modify fetches `meta.definition`, rewrites `CREATE` to
`CREATE OR ALTER` (SQL Server 2016 SP1+, else `ALTER`) / `CREATE OR REPLACE` (PostgreSQL), and
opens a tab with `boundObject = {profileId, database, objectId, definitionHash}`.

**Apply (Ctrl+Shift+S).** (1) Fetch the current server definition and compare its hash with
`boundObject.definitionHash`; if different, open the DiffEditor (server vs. yours) and require an
explicit Overwrite. (2) Run the script as one execution on the tab's session; on success refresh
metadata for that object and update `definitionHash`. (3) On a compile error, map the server's
line number to the editor (batch start line + reported line) and set a marker.

**Compare.** Any two definitions open in the DiffEditor, whitespace-insensitive by default.
Script as CREATE/ALTER/DROP+CREATE/EXEC goes through `IObjectScripter` (SMO first, catalog
fallback). Script as EXEC puts one parameter per line, with a comment giving its type and whether it is
required: SQL Server reads defaults from the definition's ScriptDom AST (`sys.parameters.has_default_value`
is always 0 for T-SQL; status omitted for encrypted modules); PostgreSQL writes `CALL`/`SELECT * FROM`
in named notation (positional when an argument is unnamed or VARIADIC) and marks the trailing
`pronargdefaults` inputs optional.

**Execute a procedure.** A parameter form generated from `param` rows produces
`DECLARE @out ...; EXEC schema.proc @p1 = ..., @out = @out OUTPUT; SELECT @out;` in a new tab.

**Dependencies.** `meta.dependencies` returns *uses* and *used by* from
`sys.sql_expression_dependencies` (SQL Server) and `pg_depend` + `pg_rewrite` (PostgreSQL).

**Object explorer.** Server → database → {Tables, Views, Procedures, Functions, Types, Sequences,
Synonyms} → object → {Columns, Keys, Indexes, Parameters, Triggers}; no "Databases" level, and the
`isSystem` databases other than the profile's default fold into a "System databases" folder (PostgreSQL's
`postgres` is flagged system, but is usually the default). A flat database lists the four main categories
always and the others when they hold objects; objects in the engine's default schema (`dbo` / `public`)
show their bare name, others `schema.name`. The tree lists the servers in use — connected, connecting
or failed — and the pinned profiles (the Connect dialog's pin list; grey when not connected); the
other saved profiles get no row (the header's Connect… opens them), and "Show all saved profiles" (the
⋯ View menu) lists them all (§16). A connect the user starts
opens the server one level (its databases); a background reconnect (startup, engine restart) restores
the expansion saved in the workspace file, by name (§16), and nothing opens deeper by itself. Each
server row shows its state in place: a spinner while connecting (the cached subtree stays through an
engine restart), "Failed" with the reason, Reconnect and Edit profile… one level down, a grey name with
a Connect action when not connected; a click selects and never dials, Enter / double-click / the caret
connects. Prod shows the word and a shield, never a tint (the top bar is the loud place, §12). Database
rows show loading, refreshing, "cached hh:mm" after a failed refresh over cached objects, and an
OFFLINE / RESTORING state that does not expand. Search is scoped to the active query tab's database
and names it (environment, server › database) before anything is typed; there is no fallback to
another server: no tab, no database, a server away, a catalog still loading each say so. Matches are
`schema.name` substrings, name-prefix first, grouped by kind with the true count ("TABLES · FIRST 300
OF 686 · Show all"); Enter opens the first result, Ctrl+Enter inserts its qualified name, ↓ moves into
the results, "Reveal in tree" opens its path. One kind filter (a menu in the search field; Synonyms
unavailable on PostgreSQL) applies to tree and search. Typing inside a folder of objects filters that
folder in place ("Tables 6 / 686"); elsewhere typing jumps to the next row with that prefix. Context
menus open at the pointer or on Shift+F10 / the Menu key, name their target in a header line
("PROD · Primary Billing › SalesDB · dbo.Orders"), put the default action first and bold, group the
rest (open, Script as ▸ — CREATE, ALTER, DROP and CREATE, DROP, INSERT / UPDATE / DELETE, EXECUTE /
CALL, ENABLE / DISABLE — insert / copy, analyze, tools, Refresh "db"), and show an action the row cannot
take with the reason (Debug on SQL Server, Rename on a synonym, server tools while not connected,
ENABLE / DISABLE of a PostgreSQL trigger on a view). Script tabs are titled by the verb ("DROP
dbo.Orders.sql"). Drag a table inserts `schema.name`, Alt-drag (or Ctrl+Alt+Enter, or dragging its
Columns folder) a column list, a column its name. When the server row of a deep row scrolls away, one
sticky row shows the path ("⛨ PROD Primary Billing › SalesDB › Tables"). Servers are ordered Local →
Dev → Test → Staging → Prod, pinned first within an environment, and are never reordered by state;
"Group by environment" puts them under collapsible environment rows. "Show groups" (⋯ menu, on by default) puts servers in a
connection group under a group row first (groups A–Z, a folder icon, the server and Production counts, no colour), then
the environment rows inside it when grouping by environment: Group › Environment › Server. Servers without a group keep
exactly the rows, keys and order they had (no "No group" row), so with no group the tree is unchanged. Group rows fold
in memory (`collapsedGroups`); Reveal and a user connect open the rows that hide a server. A group row's menu renames
(group manager), moves all its connections, or deletes the group; a server's menu has Move to group…. A database's context menu toggles "Group by schema",
remembered per profile and database: Database → schema (engine default first) → non-empty
categories → objects without the schema prefix.

**ER diagrams (Phase 8, M2).** Explorer → table → View ER diagram (1-hop / 2-hop / all connected,
`+` expands a card's hidden neighbours), database or schema → View ER diagram (schema filter,
compact cards with key columns only, the default above 150 tables), and Ctrl+Shift+E (the tables of
the statement at the cursor, from the tier-1 scanner). Built entirely from the webview's
`SchemaSnapshot` (`src/erd/erdLayout.ts`), no server roundtrip; React Flow + dagre, laid out in a web
worker above 100 tables, `onlyRenderVisibleElements`. Edges run from the FK column's row to the
referenced key's row (dashed when a FK column allows NULL); hovering one highlights both columns.
Shift+Click cards → Generate SELECT: shortest FK paths (fewest joins, then fewest nullable FK
columns) grown into one tree from the first table, aliased and quoted per dialect; tables that no
FK path connects are refused (never a cross join). Export draws a pure SVG from the layout (no
`<foreignObject>`, which WebKitGTK cannot rasterise reliably) and rasterises it for PNG.

**Schema compare (Phase 8, M5).** Explorer → database or schema → Schema compare…, or Ctrl+Shift+D
(the tab's database as the source). Each side is a live database (optionally one schema; two schemas
are matched by name and the source is rewritten into the target's schema on the token stream) or a
saved `.qschema.json` model (picked through the shell; the relay injects `filePath` into the side, as
for imports). Each provider's `ISchemaCompareDialect` reads an engine-neutral model from its catalog
in one batch (tables, columns with defaults/identity/computed/collation, keys, checks, indexes, FKs,
views, routines, triggers, sequences, types, PostgreSQL enums/domains/extensions) and lists what it
leaves out. `SchemaComparer` (Core) classes every object Source only / Target only / Different /
Identical with tags (Columns, Indexes, Constraints, Body, WhitespaceOnly, Options): expressions and
bodies are compared on the dialect's tokens (whitespace, comments, keyword case, redundant outer
parentheses and the CREATE / OR ALTER / OR REPLACE header ignored), server-named constraints are matched
by shape, and renames are never inferred — a dropped and an added column of one type are offered as a
possible rename, otherwise drop + add. `MigrationScriptBuilder` orders the checked items: FKs that are
removed or touch altered columns, removed modules and blocking dependents (schema-bound modules on SQL
Server, any recorded dependent on PostgreSQL; dependents first), schemas/types/sequences, tables
(computed columns over an altered column are dropped and re-added; SQL Server drops and recreates the
keys, checks, indexes and defaults on it), keys and indexes, FKs, then modules in dependency order
(Kahn), including the dependents it dropped. Drops and type changes are left out unless "Include
data-loss changes" is ticked. SQL Server wraps it in `SET XACT_ABORT ON; BEGIN TRAN` and follows every
`GO` batch with `IF @@ERROR <> 0 OR @@TRANCOUNT = 0 BEGIN IF @@TRANCOUNT > 0 ROLLBACK; SET NOEXEC ON;
END`, ending `COMMIT; SET NOEXEC OFF`; PostgreSQL uses one `BEGIN … COMMIT`. The script is only text:
**Open in query tab** puts it in a tab bound to the target, so the usual Prod and destructive guards
apply when it runs. Comparing also fills `definition_cache` for the database (`DefinitionFetcher`,
batch `GetDefinitionsAsync`; encrypted modules are recorded as unavailable).

**Data compare (Phase 8, M6).** Explorer → table → Compare data…, database → Data compare…, or the
palette. Each side is a table (resolved against the sidecar's own snapshot) or one read-only query (SQL
Server: a single `SelectStatement` without INTO on the ScriptDom AST; PostgreSQL: one statement inside a
`READ ONLY` transaction, so even a data-modifying CTE is refused by the server). Columns pair by name
(case-insensitive across engines); the key is the source's primary key unless the user names columns.
Both sides are read at once on two pool connections, every column through `IDataEditDialect.ValueText`
(the grid's text form), ordered by the key in an order the comparer reproduces: text under
`Latin1_General_100_BIN2` / `COLLATE "C"` compared by code point (trailing spaces ignored where the
engine pads), GUIDs by their canonical text (so `uniqueidentifier` and `uuid` line up), numbers and
instants by value. `DataComparer` merge-joins the two streams; a side whose keys repeat, are NULL or
arrive out of that order stops the compare with a reason instead of reporting false pairs. Values are
equal after per-type normalisation (decimal scale, bit/boolean, GUID and hex case, char padding, float
epsilon, time tolerance — options). Identical rows are only counted; differences (first 50,000 by
default) stream to the grid as Arrow batches: a visible `diff` column (≠ / + source / − target), hidden
`_diff_kind` (u8) and `_diff_mask` (bitmap over the compared columns), the key, then `col` / `col__target`
pairs, lit per cell. The sync script (deletes, updates of changed writable columns, multi-row inserts with
`IDENTITY_INSERT` / `OVERRIDING SYSTEM VALUE` when an identity is copied) opens in a query tab bound to the
target, where the usual guards apply.

**Find usages and rename (Phase 8, M7).** Shift+F12 / F2 in the editor, or Explorer → object → Find
usages / Rename…. `refactor.symbolAt` asks the provider's `IReferenceFinder` what is at the cursor:
`TSqlReferenceFinder` walks the ScriptDom AST with query scopes (FROM, DML targets, CTE names per
statement) so aliases and unqualified columns resolve through the snapshot; `PgReferenceFinder` does
the same on `PgTokenizer` tokens, function bodies included. A local symbol (variable, parameter, CTE,
alias) is renamed in the editor only. Find usages first fills `definition_cache` (`DefinitionFetcher`),
then scans every view and routine that names the target as a whole word (a column: also its table, since
the finder resolves a column only through its table in the same statement) in parallel; texts over 100
KB are cut into statement chunks like the diagnostics and only the chunks that name it (or may build
dynamic SQL) are parsed; scans are cached per definition and target. Every hit is `exact` or
`possible` (an unqualified column several tables in scope could own; any unqualified name inside a
PL/pgSQL body, which may be a variable). Modules that build SQL at run time or are encrypted are listed
as "cannot be checked"; PostgreSQL views and `BEGIN ATOMIC` functions are stored parsed and follow a
rename by themselves (views keep their output column names, which the preview says). The rename
preview rewrites the accepted hits (quoting kept), and the script — M5's guarded wrapper — on SQL
Server drops what blocks `sp_rename` (computed columns, checks and filtered indexes that use the column,
schema-bound modules), renames, recreates them with the new name and `CREATE OR ALTER`s every rewritten
module; on PostgreSQL it is `ALTER … RENAME` plus `CREATE OR REPLACE` for text-bodied routines. It opens
in a query tab on the database; open tabs get their edits as one undo step.

**Formatting.** `lang.format` uses ScriptDom's script generator with settings (keyword case,
indent, comma position, newline before JOIN). PostgreSQL uses sql-formatter in the webview.
Format on save is off by default.

**Local scripts.** Tabs autosave to `app-data/scripts/<tabId>.sql` every 2 s after a change and
restore on launch with their bound profile and database (tab sessions are not connected until
used). The Object Explorer's servers (profile ids only) are saved with the workspace and reconnected
in the background after launch, without prompting (§16). Save As writes a user file through the Rust
fs plugin. M23: each recovery copy and `workspace.json` is written to a temporary file of its own
(`<name>.<ms>-<n>.tmp`) and renamed into place, so a crash or another writer never leaves a cut file (a temporary a crash
left goes after an hour); the workspace that parsed at start is kept as `workspace.json.bak`, read when the file does not
parse (the user is told). Scripts no saved tab names are offered back with **Recover N unsaved scripts** (new tabs; the old
copies are then removed; empty ones go at once). A failed write shows a warning toast, at most once a minute; a rename
is first tried again 3 times 100 ms apart (an antivirus or the indexer briefly holding the file on Windows). W5: a second
window (not the workspace owner) keeps `scripts/<window>.live` — `{at, ids}` — fresh every 60 s and lists each tab in it
before that tab's first copy is written; the owner never offers (or removes) a copy a beat younger than 3 minutes lists,
removes older beats (a window that crashed: its copies are offered as usual), and a second window removes its beat when
it quits, so its copies are offered at the next owner's start. Same folder, so no new fs permission.

## 11. Execution plans, trace and debugging

The app ships one real step debugger (PostgreSQL) and one trace tool (SQL Server), and the UI
never calls the second one a debugger.

| Engine | Estimated | Actual | Parse to |
|---|---|---|---|
| SQL Server | `SET SHOWPLAN_XML ON` on a borrowed connection, run, `OFF` (a connection whose `OFF` fails is closed, never pooled with SHOWPLAN on); text that sets SHOWPLAN_XML / _ALL / _TEXT or STATISTICS XML / PROFILE itself is refused (ScriptDom `PredicateSetStatement` / `SetStatisticsStatement`; unparsable text with a SET token too), since the batches after it would run | `SET STATISTICS XML ON` while the query runs (`query.execute` with `actualPlan`); the plan arrives as an extra result set after each statement. `plan.get` refuses the actual mode with that way (§16) | ShowPlanXML → PlanNode tree |
| PostgreSQL | `EXPLAIN (FORMAT JSON, VERBOSE, COSTS)` | `EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON)` inside a transaction that is always rolled back — inside the tab's open transaction a `SAVEPOINT querithm_plan`, rolled back to and released, so the user's work and `TxState` stay; a failed (aborted) transaction refuses the savepoint and the plan says why. The user is asked first: the statement runs | JSON → PlanNode tree |
| MySQL / MariaDB (Phase D2) | `EXPLAIN FORMAT=JSON` per statement: JSON v1 (MySQL 8.x, MariaDB) and v2 (MySQL 9's default operator tree) are both read; format `mysql-json` (raw = `[{text, plan}]`, plan as the server returned it) | SELECT and TABLE statements only (a write or DDL could not be undone — refused with the reason): `EXPLAIN ANALYZE FORMAT=JSON` (v2) on MySQL 9, `EXPLAIN ANALYZE FORMAT=TREE` text on 8.0.18+, `ANALYZE FORMAT=JSON` on MariaDB | v1: query blocks, nested loops, ordering/grouping steps and table accesses; v2 / TREE: operators and their inputs (costs cumulative, actual rows and times per loop × loops); MariaDB `r_rows` / `r_loops` / `r_*_time_ms` → PlanNode tree |
| SQLite (Phase D1) | `EXPLAIN QUERY PLAN` per statement; rows (id, parent, detail) as JSON, format `sqlite-eqp` (also what `plan.parse` reads) | none (refused with the reason before anything runs) | id/parent → PlanNode tree; the detail text is kept opaque (no costs or row estimates) |
| Oracle (Phase D4 S09) | `EXPLAIN PLAN SET STATEMENT_ID = 'Q…' FOR` per SQL statement, then its `PLAN_TABLE` rows (a session-private temporary table since 10g, verified on the fixture), always deleted again; SELECT / INSERT / UPDATE / DELETE / MERGE, and CREATE TABLE … AS SELECT / CREATE INDEX; a PL/SQL unit or another statement is refused with the reason; a missing `PLAN_TABLE` degrades with the reason. Format `oracle-json` (raw = `[{text, actual, operations}]`) | the statement with a `GATHER_PLAN_STATISTICS` hint (placed on tokens, merged into a hint already there) runs and its rows are read to the end, inside the transaction Core rolls back (a savepoint inside the user's); its cursor from `V$SESSION.PREV_SQL_ID` / `PREV_CHILD_NUMBER`, its plan with the last run's statistics from `V$SQL_PLAN_STATISTICS_ALL` (§16). Without SELECT on both views it is refused with the reason before the statement runs; DDL (Oracle commits it) and statements with binds are refused | id / parent_id → PlanNode tree, built from the leaves up (no recursion over the untrusted text; depth ≤ 256); Oracle's cumulative COST split into each operation's own share; E-Rows per start, A-Rows, starts, elapsed, buffer gets; spill, cartesian join and 10× misestimate warnings; predicates, bytes, CPU / I/O cost, partitions as properties |
| DuckDB (Phase D3) | `EXPLAIN (FORMAT JSON)` per statement, format `duckdb-json` | `EXPLAIN (ANALYZE, FORMAT JSON)` inside `BEGIN TRANSACTION` … `ROLLBACK`, so the statement's changes are undone; DuckDB has no savepoints, so inside an open transaction it is refused with the reason (the estimated plan still works). The user is asked first | operators with `operator_cardinality` / `operator_timing` → PlanNode tree |

**plan.get is guarded and is an execution (H1, M5, 2026-11-03).** The text goes through the query guard (§7: refusals,
Prod first run, destructive statements — for the estimated plan too) and then runs as one execution of the tab, so it
queues behind a running query, shows in the tab like a run (Messages, the plan pane, history for actual plans with a
note that they were rolled back) and Cancel ends it through the §7 escalation. Core, not the provider, wraps an actual
plan: `BEGIN` … `ROLLBACK` through the provider's `ITransactionControl`, or `SAVEPOINT querithm_plan` when the tab has a
transaction open (Unknown counts as open); text that begins or ends a transaction itself is refused, and an engine
without savepoints refuses inside an open transaction. When the rollback fails or takes longer than `Cleanup.Limit`, the
connection is closed (the server rolls back) and the tab is told, so the plan's changes never stay in a pooled
connection or in the user's transaction. A provider can refuse before anything runs (`IPlanProvider.Refusal`): SQLite's
actual mode, MySQL / MariaDB writes, SQL Server's actual mode and its SHOWPLAN / STATISTICS escapes, Oracle's PL/SQL units,
DDL in the actual mode and actual plans of statements with binds. The debugger's
`debug.attach` call goes through the same guard.

`PlanNode = {id, operator, physicalOp, estRows, actualRows?, estCost, subtreeCost, elapsedMs?,
warnings[], properties{}, children[]}` is engine-neutral, rendered with React Flow + dagre
left-to-right, edge thickness by rows, badges for the top 3 subtree costs, warnings for
MissingIndex, implicit conversions and spills, and a properties panel.

**SQL Server: Trace (Extended Events).** `trace.start({sessionId, scope: 'spid'})` creates
`querithm_trace_<spid>` with `sp_statement_starting`, `sp_statement_completed`,
`sql_statement_completed`, `error_reported`, `module_end`, filtered on the session's `@@SPID`,
target `ring_buffer` (max 4 MB). The sidecar polls `sys.dm_xe_session_targets` every 500 ms and
emits `trace.event` rows `{ts, procName, line, offsetStart, offsetEnd, durationUs, rowCount,
error?}`. `trace.stop` drops the session; the sidecar drops any `querithm_trace_*` it owns on
shutdown. Requires `ALTER ANY EVENT SESSION`; if denied, Trace is disabled with the reason.
Variable values are **not** available in Trace; the context menu offers *Insert PRINT/SELECT for
@var at cursor*.

**PostgreSQL: Debugger (pldebugger).** Shown only if `pldbgapi` is installed. Two connections:
a *target* that runs the function and a *control* that drives it: `pldbg_create_listener`,
`pldbg_oid_debug`, `pldbg_wait_for_target`, `pldbg_set_breakpoint`/`pldbg_drop_breakpoint`,
`pldbg_step_over`/`pldbg_step_into`/`pldbg_continue`/`pldbg_abort_target`,
`pldbg_get_variables`/`pldbg_get_stack`/`pldbg_get_source`. The debugger UI is engine-neutral
in `src/debug/`.

**Other engines.** MySQL / MariaDB, SQLite, DuckDB and Oracle (D4 S12) have neither: `session.capabilities` gives the
reason and `trace.start` / `debug.attach` refuse with `unsupported` in the sidecar (§16 "Oracle trace and debugger").

**Query statistics.** `SET STATISTICS IO, TIME ON` messages are parsed into a per-statement table
(logical reads, scans, CPU ms, elapsed ms) under Messages.

## 12. Frontend architecture

Dockview workspace; per-tab state in one Zustand slice keyed by tab id, so switching tabs is a
pointer change.

| Region | Default | Contents |
|---|---|---|
| Top bar, 40 px | Always | Logo · back / forward · New query ▾ · launch strip (environment badge, engine, connection › database joined to Run ▾ / Cancel) · Explain ▾ · transaction (Begin Tx, or `TX mm:ss` · Commit · Rollback) · Comment ▾ · search · history · settings · update |
| Left dock, 280 px (200–600), docked / auto-hide / closed | Explorer | Header, 40 px so its bottom line continues the tab strip's (Connect…, View ⋯, pushpin, close) · search scoped to the active tab's database with a kind filter and its scope line · the virtualized tree (§10) |
| Center group | Query tabs | One model per tab in the group's shared editor (`setModel`, below); line 1 = markers (TX pill, spinner, lock) · script verb · name without `.sql`; line 2 = engine mark · database in the environment color fitted to every tab surface, never cut (the tab's minimum width grows to the whole name, past 184 px if it must; owner revision 2026-11-04) · server muted, cut with "…" when there is no room, no environment word (the color, Prod's band, the tooltip, the top bar and the accessible name say it); a disconnected tab leads line 2 with a plug and "disconnected" (`src/app/TabIdentity.tsx`) |
| Center group | Notebook tabs | A `.sqlbook` notebook (`TabState.notebook`, `src/notebook/`): a query tab whose panel shows cells instead of one editor, with the same header, session, top-bar pickers, Run / Cancel, transaction and close rules; saved with the workspace like a query tab |
| Center group | Tool tabs | ER diagram, schema compare, data compare, activity monitor (`src/store/toolTabs.ts`): the same two lines with a kind icon (compare tabs read source → target, the band follows the target), the close slot and the tab menu; they open where query tabs open, count in the strip order, "≡", Ctrl+P, Ctrl+Tab, Alt+N and Ctrl+PageUp/PageDown; not persisted; while one is active no query tab is active |
| Bottom panel of the active tab, 35 % (12–85 %), collapsible, maximizable, docked under or right of the editor | Results / Messages / Plan ┃ Runtime / Usages | One panel per query tab; it follows the tab (see Bottom panel below) |
| Status bar, 24 px | Always | server · database · server address · TX state · execution timer · row count · sidecar health (plain text; the 4 px top edge in the environment color). The address is the profile's host or IP as typed, never resolved, with the port only when it is not the engine's default and "· SSH" when tunnelled; Prod and Staging show it at ≥ 1280 px, others at ≥ 1440 px; narrower, it is in the connection's tooltip. File and in-memory databases have none. The tab tooltip carries the same "Server …" line (compare tabs: source → target) (`src/connections/serverAddress.ts`) |

The top bar is two WAI-ARIA toolbars (one Tab stop each, arrow keys inside). Each state is loud in one
place: the top bar carries the environment badge (solid only for prod), the database and connection
pickers, what Run will do (`+plan` while the actual plan is included, `Continue` while the debugger is
paused) and the transaction clock; the tab strip and the status bar repeat them quietly. Hovering or
focusing Run, or an item of its menu, marks in the editor exactly the text it would run (one Monaco
decoration, the environment color on prod; `src/editor/runScope.ts`). Run and Cancel are one element
that ignores pointer clicks for 400 ms after it swaps, so a double-click cannot run and then cancel.
Comment ▾ sits left of the search box with a fixed line-comment face (click toggles line comments or inline `/* */` selections; Shift+click toggles block comments), and its menu holds block, statement, convert, header, strip and quick toggles alongside the editor's right-click menu, shortcuts and palette.
Below 1440 px labels drop, never functions; the environment, Run / Cancel and the transaction never
collapse.

The Explorer behaves like a Visual Studio tool window. Its title bar has a pushpin (docked ↔
auto-hide) and a close button. In auto-hide it collapses to a vertical side tab with one mark per server
in use, shaped by state (a dot in the environment color when connected, a ring while connecting, a
warning sign when it failed; the tab's name gives the counts); hovering (optional) or clicking the tab
slides the panel out over the workspace without resizing it. A hover-opened flyout closes when the
pointer leaves; a clicked one closes when focus leaves, on Esc or on a click elsewhere. Closing
remembers auto-hide, so Ctrl+B restores the same mode. The Explorer stays mounted in every state, so
its tree and search survive. The mode persists in `ui.settings`, the width (200–600 px, dragged or the
focusable edge: ←/→ 16 px, Home / End) and the expansion in the workspace file; in a window too narrow for the dock
and a 480 px workspace the dock gives way, and the stored width returns when the window widens. The tree is a WAI-ARIA
tree with one Tab stop (F6 reaches it between the top bar and the editor): the selected row is
`aria-activedescendant` and always rendered; ↑/↓, Home/End, PgUp/PgDn move, → opens or enters a level,
← closes or goes to the parent, Enter is the double-click action (a double-click on a folder opens it once), and
in the tree Ctrl+Enter, Ctrl+Alt+Enter, F2, Shift+F12, F5 (refresh) and Ctrl+C act on the row instead of the app
shortcuts (`EXPLORER_TREE_KEYS`); in the search box only Ctrl+Enter and Ctrl+Alt+Enter do (`EXPLORER_SEARCH_KEYS`,
`src/app/commands.ts`), so F5 there still runs the query. While a server reconnects (engine restart) its cached tree
stays, and every session-bound action on it says it is waiting instead of dialing a second session; `sessionFor`
waits for a connect in flight. Rows are 24 px in blocks of 16: scrolling within a block
changes nothing React sees, and a block change renders only the rows that enter (§14 metric 33). A
selected row is `--q-row-sel` + `.q-hl` with a 2 px accent bar (status text keeps 4.5:1 there, which it
does not on `--q-active`), and environment labels are fitted to every row surface (`readableOnAll`).
Below 260 px the title shortens, state words drop (icons stay) and the scope line's Reconnect becomes an icon
button; below 240 px the indent narrows to 8 px and the ACTIVE pill drops (the active database keeps its bold name
and accent icon); from 400 px the Connect action of a grey row is always shown. The scope line under the search box
reads "in ENV server › database" (both names truncate, the full scope is its tooltip), and a tab without a
connection says so rather than "no query tab". Keys and indexes of an object are read once per catalog record: a
refresh that changed the object reads them again, a status-only update does not.

The editor tab strip (`src/app/QueryTab.tsx`, `ToolTab.tsx`, `TabIdentity.tsx`, `hiddenTabs.ts`, `stripKeyboard.ts`)
is Dockview's, styled from its classes, so switching tabs re-renders no tab header (§14 metric 7b; a header
subscribes only to the fields it draws). A tab is as wide as its first line needs plus 38 px, 120–184 px (150 px
while disconnected, pinned tabs 128 px); line 2 is a CSS size container, so it never widens a tab, and it drops the
engine mark below 112 px. The active tab of the focused group is the Explorer's selection (`--q-row-sel` + 2 px accent
bar), the shown tab of an unfocused split group gets a 2 px `--q-line-strong` bar, other tabs are transparent with one
1 × 18 px separator. Long names are cut in the middle keeping their last 7 characters (the database its last 5); a
script verb is never cut and DROP, DROP and CREATE, DELETE and TRUNCATE are drawn in `--q-err`; two tabs with the same
name and line 2 add their file's folder. An open transaction is the strip's one loud mark: a solid
`--q-warn-solid` pill "TX" → "TX 12m" → "TX 2h", aged by one 30 s clock only the pills subscribe to. The close slot is
24 × 20 at the end of line 1, so line 2 runs the tab's full width: the modified dot at rest, × on hover, keyboard focus
and the active clean tab. A tab cut to its width lends the slot's room to its name, which then runs to the tab's end
and fades under a hover's ×; an active, modified, pinned or renaming tab keeps the room. Pinned tabs stay at the left
while the strip scrolls (up to 40 % of it). The strip ends in an always-present 48 px button: "≡ N" lists the tabs out
of view, and a TX pill (goes to that tab) and a running count report hidden tabs that hold a transaction or run a query;
24 px fades mark the side that hides tabs, and the active tab is scrolled into view after every resize.

Each strip is a WAI-ARIA tablist with one Tab stop (the tab it shows) and manual activation: ←/→, Home/End move focus,
Enter/Space activate, Delete closes (guarded, §6 rule 5), F2 renames, Shift+F10 or the Menu key opens the tab menu,
Esc returns to the editor; F6 reaches the strip between the Explorer and the editor. The accessible name is
"fix_invoice_totals, Production, Primary Billing, database Billing, open transaction" (running, disconnected,
read-only, modified and pinned too), the transaction's age its description. The tab menu (`src/app/TabMenu.tsx`) names
its target with a `ServerChip`, puts Close first, counts its bulk closes and says why one is unavailable, and offers
Move ▸ and Split right. Ctrl+P is a modal dialog with a combobox over a listbox, 88 px from the top, that starts on the
previous tab and searches the tabs' SQL (first 4 KB) and SPIDs as well, with each tab's first statement as a third
line; Ctrl+Tab says "3 of 30" and reads the highlighted tab through a live region. Both draw rows with the tab's own
identity, colors fitted to their surfaces. One polite status region (`src/store/announce.ts`, ≤ 1 message a second, a
burst read as its first 5 messages and "… and N more")
reports bulk closes and, unless turned off in Settings, what happens out of sight: a background query finished, a
server disconnected, a transaction left open when a tool tab takes over.

Untitled tabs take a verb-first name from their first statement at their first run ("UPDATE Invoice", read from
tokens; once, never over a name the user gave; a setting turns it off). Go to definition activates a tab already showing
the object; otherwise the strip's preview tab (italic, "Preview") shows it, replacing the previous preview, until it is
kept by double-click or pin. Recently closed tabs are capped by size (8 MB of SQL); a bulk close is one "Reopen 29 tabs"
entry, and reopened tabs go back to their strip and position.

**Bottom panel** (`src/app/BottomPanel.tsx`, `panelKit.tsx`, `RuntimePanel.tsx`, `src/results/`; redesigned 2026-11-01
by a seven-persona panel, merged winner: One Frame + Statement Ledger). Every view uses the same rows, set in `panelKit`:
header 30 px · ledger and tools 28 px · notice 24 px (only when needed) · body · footer 22 px; toolbars never wrap
(below 1100 px the ledger and the tools take a row each, below 760 px the ledger folds into one chip with the first
error chip pinned beside it and secondary actions move into ⋯ menus). The header is a WAI-ARIA tablist of five fixed
views — Results, Messages, Plan (about the shown run) ┃ Runtime, Usages (about the tab) — with SVG icons and text
badges (result sets, "✕ 2" errors, plans, "● Live" trace, "Paused" debugger, usage hits); views never appear, move or
switch on their own. Runtime holds Trace (SQL Server Extended Events) and Debug (PostgreSQL pldebugger) behind a
Trace | Debug switch; the side an engine cannot use keeps its place, says why and offers what the engine has (Trace →
Debug or Explain › Actual, Debug → Trace). The header's right end holds the run picker (the 3 runs the tab keeps;
an older run opens read-only, its notice says so, Edit is off with the reason: the lock button's tooltip, the footer
(`· Read-only: …`, the whole sentence in its tooltip when the footer is narrow) and a notification when the lock is
clicked; while the sidecar reads the metadata again for the verdict the place reads "Checking…" and becomes Edit by
itself on `query.resultEdit`, 45 s after `query.done` at the latest it falls back to read-only), dock right / under (`panelDock`,
saved), maximize (the editor keeps a 28 px strip with its first line and Restore) and hide. The separator is a
focusable `role="separator"`: arrows ±5 %, Home/End to the limits, Enter hides.
The **ledger** (`src/results/ledger.ts`) is one chip per result set and per error, in the order they happened (each
result set records how many messages had arrived when it began, `ExecutionView.setAfter`), shared by Results and
Messages; a set chip shows its rows, a "limit"/"stopped" state and the change since the previous run of the same SQL
(+4, only for complete, untruncated sets of identical text). Plan's chips are the plan's statements. Ctrl+click (or the
chip menu, Shift+F10, or the palette's "Compare the shown result set with another") shows a second result set — of
this run or any kept run — beside the first, read-only; differing cells are tinted and the footer counts them (first
2,000 rows, by position). **Errors never take the view away**: earlier result sets stay, and the error reaches the user
through the red chip, the notice line, the Messages badge, the editor marker, the status bar and one announcement per
run (polite, assertive when a statement failed; focus never moves). A run without result sets shows its summary in
Results (row counts, PRINT output, or its error card). **Layouts for several result sets** (2026-11-14, the user's
choice): **Tabs** (the default: one set at a time behind the chips, as above), **Stacked** (every set one under another
in one scroll, as SSMS shows them; errors in place as a one-line card) and **Side by side** (up to 3 equal columns of at
least 280 px, each column's caption picks its set; below 760 px the panel draws Stacked and the switch says why). The
default is a setting (Query execution › Results, "Several result sets"); each tab can choose its own from the icon
switch at the end of the Results tools, shown only when there are two sets or more to lay out, and saved with the
workspace (validated on read). The palette has the three layouts, "show the selected set alone" and pin; none has a
default shortcut. One **selected set** drives the tool row, the footer, Edit, the filter, the selection statistics and
the cell viewer in every layout (a click or keyboard focus selects a pane; the chips, Alt+PageDown and the palette
select too, and Stacked scrolls the selected set into view, never by itself); only the selected set can be edited, and
while it has staged changes the other panes are dimmed and a click on them says why. Stacked: a grid's height fits its
rows (3 rows to 60 % of the panel, from the full row count so a filter never moves the panes; its splitter drags, ±1 row
by arrow, Home/End, Enter or double-click fits); sets after the 20th start collapsed (one line, its tools come when it opens); **at most 8 grids are
mounted** (the panes near the view by IntersectionObserver, plus the selected one; the others are placeholders of the
same height), since each grid holds its own canvases; grids coming into view mount one per frame, panes far from the
view skip layout (`content-visibility: auto` with their reserved size), and a pane that is not selected re-renders only
when its own set, rows, size or mount change. **Pin** (a caption's pin, the chip menu): up to 2 sets of any kept run
stay on screen across runs, first and read-only ("Pinned · Run 1 · …"), and are unpinned with a message when their run
falls out of the kept 3; in Tabs, Pin is unavailable with the reason. **Show alone** (a caption's maximize, the chip
menu) draws the set as Tabs would until "Back to Stacked" or Esc (not in a field). Compare (Ctrl+click) draws its two
panes as in Tabs whatever the layout; Side by side has its own **Differences** toggle when two columns show (tints and
the footer count, as Compare). **Export all result sets** (Export menu, two sets or more): one save dialog, an Excel
workbook with a sheet per set or a .zip of CSV / TSV / JSON files, one per set (a set without rows keeps its header).
The **notice line** holds, in order, an older-run snapshot, the
run's first error and a row-limit cut ("Fetch all rows"; Copy and Export of a cut set warn that they hold the fetched
rows only); errors and the limit are added when the run ends, never while rows stream, so the line never moves the grid
mid-scroll; it can be dismissed until the next run. The **Results tools** are Grid | Chart, the filter with its column
scope as a prefix, Edit (or Read-only with the reason: an older run, an interrupted set, a closed session, the
sidecar's reason), Copy (split: with headers, IN list, Markdown) and Export. Edit is per result set (found by its
sidecar index, never its position) and ends when another set, run or the chart is shown: coming back starts read-only.
**Edit mode replaces the tool row** and keeps the filter: the environment as a word (Prod solid), a 3 px environment
rule, counts, then a fixed order that never hides a button — + Row, Duplicate (Ctrl+D: selected rows as new rows; key
columns are never copied: DEFAULT when they have one, else empty for the user to fill), Delete rows, undo/redo, ⋯
(Duplicate, Revert selected rows, Discard all, Review SQL), Apply, Cancel. An unavailable button stays in place,
`aria-disabled` with its reason as the tooltip (Apply with nothing staged or invalid values; all of them while an Apply
runs, whoever started it). Cancel is the one way out (there is no separate Done: it would only repeat Cancel): it
leaves at once when nothing is staged and otherwise asks "Discard N staged changes…?" (Keep editing is the default).
Apply keeps the grid in edit mode, so edit → Apply → edit needs no new Edit click. On Prod and Stage one "Review & apply to
PROD…" button always shows the SQL first (`applyChanges`; the sidecar's ProdWrite guard still decides); the ledger is
locked while changes are staged. The
**footer** describes the shown result set (rows, "212 of 1,234" when filtered, streaming, row limit, incomplete; the
Arrow batch count is its tooltip; for a grid the column count is the **position readout** "Cols a–b of N", the first
to last fully visible column, "N columns" until the grid reports its visible region — a button that opens Go to
column; the grid's `onVisibleRegionChanged` writes a small store (`src/results/goToColumn.ts`) and the readout sets its
own text at most once a frame, so a scroll renders no React and the readout is not a live region) and the selection
statistics next to the data: Count · NULL · Distinct · Sum · Avg ·
Min · Max, "≈" when sampled; run timing lives in the status bar, with elapsed seconds also shown in the Results waiting state until rows arrive. **Messages** is the run's log in arrival order with a
"Result set N began" marker where each set started, All | Errors, Copy all (split: errors only), Clear; STATISTICS IO /
TIME and Diagnostics collapse to one summary line each (other engines say why and point to Explain › Actual); logs over
400 entries render a window that moves in blocks of 50. **Plan** has Graph | Table: the table is a treegrid of
operators (↑/↓/Home/End, Enter opens the inspector) with #1–#3 rank badges and misestimates in words ("34× more rows
than estimated"); the graph's flame emoji became a "#1" badge and skewed edges are labelled. The panel's chrome
(ledger counts, badges, footer) follows a streaming result at most every 250 ms (`useThrottledVersion`); the grid
follows every batch itself (§14 metric 35).

**Results grid columns and cells** (`src/results/ResultGrid.tsx`, redesign 2026-11-30). A column starts **as wide as
its data**: once per result set and view, when the first batch is in, in the grid's monospace advance (0.6 em, never
measured; East Asian wide / fullwidth characters and emoji count two, a code-unit scan): text from the display text of
up to its first 200 rows (NULL counts as 4 characters), up to 34 characters; numbers from **every row of every batch**
(`ArrowResultSet.numberWidth`: integers and decimals format only their extremes, exact-text numbers read their byte
length, at batch time; floats are read per row in time-bounded slices, one per frame, and grow the column when done), widest value + 2 characters, never capped. A dynamically typed (SQLite) column counts
as numbers once its non-NULL cells so far are all integer / real, so one that starts with NULLs still sizes for the
numbers that come later. The header gets min(name, max(value + 6, 12)) characters and a longer name loses its
**middle** to "…" (customer_ad…line1 / customer_ad…line2: the end tells similar names apart; the tooltip, which starts
with the full name, holds it whole); 48–240 px for text. Before rows arrive the width comes from the column's type; a
finished set without rows also fits each whole name (names are all it shows). A later batch, or a staged / pasted
value, only **widens a number column** that needs it (at batch or staging time, never while scrolling); text columns
are not recomputed. A width the user drags wins and is kept by column id (the model index), never the view position.
A number is **never cut**: a right-aligned cell whose value still does not fit (a user-narrowed column, a mixed
SQLite column) draws "###" in the muted ink, and its tooltip and the cell viewer show the whole value. **Header marks** are letters drawn with the title, not Glide icons (no 24 px icon slot): a bold
**P** (primary key, `--q-warn`), **F** (foreign key, `--q-accent`) or **PF** before the name, and **?** in `--q-null`
after it when the column allows NULL (nothing when nullability is unknown; `--q-muted` instead where `--q-null` is
under 4.5:1 on a hovered or focused header — Querithm Light); on a selected header every mark takes the selected ink. A number column's title is right-aligned over its values, and the title never runs under the sort
arrow. A **real NULL** (no value, shown "NULL"; never the text 'NULL') is drawn as an outlined chip — 1 px, 3 px
radius, outline in the text color, no fill — in `--q-null` on a plain cell and in `--q-fg` on a tinted (staged, new,
deleted, error, compare, search hit) or selected cell; a cell too narrow for the chip shows an italic NULL. Copy is unchanged.
Contrast (tests in `contrast.test.ts`, every App Theme): the selected header's ink is `--q-accent-fg` or `--q-bg`,
whichever reads better on the accent fill (≥ 4.5:1; accent-fg alone was 2.54:1 on Querithm Dark and 2.72:1 on
Inkwell); `--q-null` on `--q-bg`, the marks on `--q-panel`, `--q-hover` and `--q-raised`, and `--q-fg` on every cell tint and
on a search hit reach 4.5:1; search hits are
`--q-warn` at `--q-mark-dim-alpha`. Sizing cost: §14 metric 40.
**Go to column** (Ctrl+G with focus in the results panel, the palette, the tools row's button after the filter box —
hidden for a chart and for one column, icon-only below the wide width — the edit row's ⋯ menu, or the footer readout) opens a box portaled to the
body: an ARIA 1.2 combobox (`aria-activedescendant`, one tab stop) over a listbox of the shown set's columns, each with
its type, "primary key" / "foreign key" / "nullable" in words and "col N of M", so duplicate names stay apart.
Matching is a case-insensitive substring, ordered by match position then column order; the match count is read
through the app's polite status region. ↑/↓/Home/End move, Enter scrolls the selected set's grid (any layout; edit mode
too) to the column on the cursor's row, else the first visible row, puts the cursor there (whole-column selections
stay; whole-row selections stay only when the cursor keeps its row, so Copy and Ctrl+Delete never reach rows away from
the cursor) and focuses the grid; Esc gives focus back to where it was, or to the grid when that control is gone (the
palette, a menu item), and Tab leaves the box for the grid. The list shows at most 200 columns ("N more — keep
typing"). The readout reads only refs on scroll: column offsets are summed when widths change, the viewport width
comes from a ResizeObserver, and a width change or a resize updates the readout without waiting for a scroll.

Monaco models are created once per tab and disposed on close; switching tabs calls `editor.setModel()` on a shared
editor instance — one per visible Dockview group (normally one; a split adds one, `src/editor/editors.ts`, §16), never
one per tab.

| Action | Shortcut |
|---|---|
| Execute selection or all | F5, Ctrl+Enter |
| Execute current statement | Ctrl+Shift+Enter |
| Cancel | Alt+Break, Ctrl+Shift+C |
| New tab on same connection | Ctrl+N |
| Command palette | Ctrl+Shift+P |
| Go to object (search) | Ctrl+T |
| Change database | Ctrl+U |
| Change connection | Ctrl+Shift+U |
| Estimated plan / actual plan | Ctrl+L / Ctrl+M |
| Format | Ctrl+Shift+F |
| Toggle results | Ctrl+R |
| Show the shown result set as a grid / as a chart | Ctrl+1 / Ctrl+2 |
| Results layout: Tabs / Stacked / Side by side · show the selected set alone · pin or unpin it | Palette only (no default shortcut; bindable in Settings › Keyboard) |
| Notebook (focus in the notebook): run the focused cell, run it and move to the next, run every cell | F5 or Ctrl+Enter, Shift+Enter, Shift+F5 |
| Toggle object explorer / show and search it | Ctrl+B / F8 |
| Explorer (tree focus): open / close a level, default action, menu | → / ←, Enter, Shift+F10 |
| Explorer (tree focus): insert name / column list, rename, find usages, refresh, copy name | Ctrl+Enter / Ctrl+Alt+Enter, F2, Shift+F12, F5, Ctrl+C |
| Explorer (search focus): open the first result / insert its name / its column list | Enter / Ctrl+Enter / Ctrl+Alt+Enter |
| Apply procedure | Ctrl+Shift+S |
| Grid (editable result): apply staged changes / NULL / new row / delete rows / undo / redo | Ctrl+S / Ctrl+0 / Alt+Insert / Ctrl+Delete / Ctrl+Z / Ctrl+Y (grid focus only) |
| ER diagram (current statement's tables, else the database) | Ctrl+Shift+E |
| Import data from a file | Ctrl+Alt+I |
| Schema compare (the tab's database as the source) | Ctrl+Shift+D |
| Find usages (object, column or local name at the cursor) | Shift+F12 |
| Rename (previewed; local names in the editor) | F2 |
| Go to definition | F12 |
| Go back / go forward (tab switches and cursor jumps of more than 10 lines; also mouse back/forward buttons and the top bar arrows) | Alt+Left / Alt+Right (macOS: Ctrl+- / Ctrl+Shift+-) |
| Move focus: top bar → Explorer → tab strip → editor → results (the keyboard way out of the editor, where Tab indents) | F6 / Shift+F6 |
| Maximize or restore the results panel | Ctrl+Shift+R |
| Results panel (focus in the panel): next / previous result set or error · next / previous kept run | Alt+PageDown / Alt+PageUp · Ctrl+Alt+PageDown / Ctrl+Alt+PageUp |
| Go to column of the shown result set (focus in the results panel; in the editor Ctrl+G stays Monaco's Go to line; also in the palette and the tools row) | Ctrl+G |
| Next / previous error line of the shown run (the ledger shows it) | F4 / Shift+F4 |
| Open tabs: search titles, connections, files, SQL and SPIDs | Ctrl+P |
| Recent tabs (hold Ctrl) / next and previous tab / tab N | Ctrl+Tab, Ctrl+Shift+Tab / Ctrl+PageDown, Ctrl+PageUp / Alt+1–9, Alt+0 |
| Move a tab left / right (the focused tab, else the shown one) | Ctrl+Shift+PageUp / Ctrl+Shift+PageDown |
| Tab strip (tab focus): move focus, open, close, rename, menu, back to the editor | ←/→, Home/End, Enter/Space, Delete, F2, Shift+F10, Esc |

**Settings** (`src/settings/`, loaded on first open; Ctrl+, , the gear, or the palette's "Keyboard shortcuts",
"About Querithm" and "Check for updates…") is an 880 × 560 modal that shrinks to the 960 × 560 window. A page rail on
the left is a vertical tablist (selection follows focus, the Explorer's selection style) with eight pages: Appearance,
Editor, Formatting, Query execution, Tabs & recovery, Object Explorer, Keyboard shortcuts, About; Settings reopens on
the page used last in the session. One search box covers every page: matching rows replace the page, grouped by page,
the rail counts them, and Esc clears a search before it closes the dialog. Every preference is declared once in
`src/settings/registry.ts` (page, group, label, one-line description, control, range, engine, dependency, warning);
a test fails when a stored setting is neither a row nor listed as saved state. A row is label and description on the
left, the control on the right: native inputs only (a switch is a checkbox with `role="switch"`, three-way choices are
radio groups drawn as segments). A setting that acts on SQL Server only carries a "SQL Server" chip and says what to
use on PostgreSQL; a row that depends on another stays focusable (`aria-disabled`) and says why; risky values (no row
limit or more than 1,000,000 rows, recovery or update checks off) carry an amber note. A changed row shows a dot and a
reset button; "Restore defaults" resets one page and never touches pins or per-database grouping. Changes apply at
once; the footer says whether they were saved, and a failed save offers Retry (it is also retried when the engine
restarts). Numbers are drafts until valid and in range; nothing empty or out of range is ever stored. The store cleans
what it reads back from `store.db` (types, choices, ranges, unusable shortcuts) and, when it could not read the saved
settings at all, writes nothing until a later read succeeds, so defaults never overwrite them.
Keyboard shortcuts lists every command, bound or not, by category, searchable by name or key. A key cap is a button:
Enter records a replacement, Delete removes it, "+" adds a key; while recording, Esc cancels and Tab leaves without
recording. A user shortcut needs Ctrl, Alt or (macOS) Control, or a function key; Tab, Esc, Alt+F4, Cmd+Q, Ctrl+A/C/V/X/Y/Z
and Ctrl+K (the editor's chords) are refused with the reason, and a shortcut another command uses is offered for
Reassign instead of being duplicated (the first match would otherwise win silently). About shows the version the shell
reports (`app_info`; the dev bridge reads the same `tauri.conf.json` version, and a test keeps `package.json`,
`tauri.conf.json` and `Cargo.toml` equal), the platform and engine contract, "Copy version info" (version, platform and
contract only), the update status with the time of the last check, and the credit "Made by Taosif" with the copyright
line. The credit appears on this page only: never in the top bar, status bar, window title, logs, exports or copies.

**Toasts, the banner and screen readers** (2026-11-03, M20). Toasts and the banner reach assistive technology through the
one Announcer (`src/store/announce.ts`), not a live region of their own: errors and warnings are assertive and prefixed
"Error:" / "Warning:", info and success polite; a new banner (or new banner text) is read at once, assertively. A toast
stays 5 s (info, success), 10 s (warning) or 15 s (error), plus 50 ms for each character past 80, at most 30 s
(`toastDuration`); its time stops while the pointer is over the toasts or focus is inside them and at least 2 s is left
when it resumes. Every toast has a Dismiss button (a click on a toast that selects no text dismisses it too; Enter on
Dismiss moves focus to the next toast). Five toasts at most; the same message while it is shown is counted on that
toast ("×3") and its time starts over instead of stacking, and the Announcer drops a message already waiting or read
less than a second ago, so a burst is read once. The toast list is a `region` named "Notifications"; the banner wraps
instead of overflowing its 30 px row. Form validation is not a toast: the profile editor shows a field's problem under
it (`aria-invalid`, `aria-describedby`), lists every problem in one alert in the dialog's footer status line (each a link to its field; 2026-11-14
redesign), focuses the first one, and shows a refusal the sidecar ties to a field (`invalidProfile` with `data.field`) there too.

**Interface scale** (2026-11-03, L26). Appearance ▸ Display ▸ Interface scale, 90–150 % (default 100), also Ctrl+= /
Ctrl+Shift+= and Ctrl+- (steps of 10 % on multiples of 10) and Ctrl+0 (back to 100 %), announced. It sets the webview's
page zoom (`getCurrentWebview().setZoom`, `src/app/uiScale.ts`), not CSS `zoom`: page zoom keeps
`getBoundingClientRect`, pointer coordinates and fixed-position popups in one coordinate space in WebView2 and WebKitGTK,
so Monaco, the grid's hit-testing and anchored menus stay right; CSS `zoom` on the root would mix zoomed and unzoomed
coordinates (positions read from `getBoundingClientRect` and written back to fixed popups in Chromium, pointer
positions in WebKit). WebView2 reports the zoom in `devicePixelRatio`, so the Glide grid and charts draw at the zoomed resolution;
WebKit does not, so there `devicePixelRatio` reads as the screen's ratio times the scale (the grid sizes its canvas by
`Math.ceil(devicePixelRatio)`). 100 % makes no call at start. W8: the settings load only after the engine answers, so the
scale last applied is also kept in the webview's own storage (`localStorage` `querithm.uiScale`, a number) and applied in
`main.tsx` before the first render; the setting stays the source of truth and is applied once loaded (never its default
before), so the window no longer jumps from 100 % to the saved scale. Ctrl+0 inside an editable grid stays "set NULL"
(`GRID_KEYS`); while a dialog is open the keys do nothing (dialogs own the keyboard). The layout's 960 × 560 minimum is in
CSS pixels: above 100 % the window needs proportionally more (1200 × 700 at 125 %), which the row says. Known gaps, not
measured on a real window in this change: Monaco keeps the ratio it read at start for its minimap and overview ruler
under WebKit (they may look soft there; the text is DOM and stays sharp), and at a scale other than 100 % its pixel-ratio
monitor — a `(resolution: <devicePixelRatio>dppx)` media query, which the patched ratio no longer matches — does not see a
move to a monitor with another ratio until the window reloads (§16); German-layout Ctrl++ (the + key) is not
bound (the palette's "Interface scale: larger" and the Settings row work everywhere); the dev bridge keeps the setting but applies nothing (use the browser's zoom from its menu); no forced-colors
handling yet. The results grid is a `group` named "Results: result set 2, 1,204 rows" (" of N" when filtered, "so far"
while rows stream), changed by batches and filters, never by scrolling. The chart and notebook Export menus are the
app's `DropMenu` (↑/↓/Home/End, Esc returns focus to the button). The UI smoke test has no accessibility pass: a
dependency-free check (every button and field has a name) is a follow-up, since adding untested assertions to it was out
of scope here.

**Result charts** (`src/charts/`, Phase C1). The Results toolbar's Grid | Chart switch (Ctrl+1 / Ctrl+2) shows the
shown result set as a chart; the choice and the chart's spec (`{kind, x, y[], series?, agg, bins?}`, columns by name)
live in the tab per result index and are saved with the workspace, never the data; a spec read back is validated and a
spec whose columns are gone falls back to the one inferred from the column types (date + numbers → line, text + number
→ bar, two numbers → scatter, one number → histogram, text alone → bar of row counts). Bar, line, area, scatter, donut
and histogram; aggregation none / sum / count / avg / min / max; a series column splits values into series. The data
never reaches React: `ChartFeed` forwards the result's batches (only the spec's columns, as Arrow IPC, in ≤ 8 ms slices)
to `chartData.worker.ts`, which aggregates, bins and down-samples (LTTB per line, first/last/extremes kept; 1.5 points per
pixel of plot width, 512–10,000; scatter by stride; bars keep the top 200 categories + Other; 8 series at most, 3 on a
scatter); while rows stream the worker recomputes at most every 250 ms, and once more at the end. The status line says
what the chart does not show: partial data (the incomplete marker), the row limit, rows skipped for NULL, down-sampling,
folded categories and series, repeated categories without aggregation, and a precision warning when a bigint or
decimal is beyond 2^53. Lines and areas draw on uPlot (drag to zoom x, double-click resets, a hover readout); bars,
donuts and histograms on an in-house canvas (`src/charts/draw/`) with hover tooltips written as text. Series colors are
`--q-chart-1..8` in a fixed order (validated for colour-blind separation in both modes) plus a neutral Other; text uses
the text tokens; two or more series have a legend; the Grid view is the chart's table. Export: PNG (title, plot,
legend) and the chart's data as CSV through the save dialog.

**Cell viewer** (`src/results/viewers/`, Phase C2). Double-clicking or pressing Enter on a cell in a read-only grid opens
a 400 px side panel next to the grid (Esc or ✕ closes it; re-sorting closes it, since its row moved). The header gives the
column, its type and the row. A truncated cell's full value comes from `query.cell`; when the execution is closed, the
panel shows what the grid holds and says so. JSON (json/jsonb columns, or text shaped `{…}`/`[…]`) is formatted in a web
worker by a scanner that keeps numbers and strings exactly as written (cap 10 MB; deeper than 512 levels or bigger is
shown raw with the reason). XML (xml columns, or text shaped `<…>`) is formatted with DOMParser as `application/xml`.
Both are drawn as a windowed line list with fold toggles, Fold/Unfold, and a case-insensitive search (Enter /
Shift+Enter, hit and line counts) that unfolds blocks hiding a hit. A malformed value is shown raw with the parser's
error. A SQL Server showplan (`<ShowPlanXML>`) or a PostgreSQL EXPLAIN (FORMAT JSON) value offers **Open as plan**
(`plan.parse`): the plan is added at the front of that execution's plans and the Plan panel opens, so the results stay.
Binary values show their size and a hex dump (first 256 KB); PNG, JPEG and GIF, recognised by their first bytes only,
also get an image preview. Long text has Wrap and Copy. Edit mode keeps the cell editor dialog. Values never become
HTML: text is React text, and an image is an `<img>` with a `data:` URL of the recognised type.

**Notebooks** (`src/notebook/`, Phase C3/C4). New ▾ → New notebook, Open notebook… (`.sqlbook`), Import Jupyter
notebook…. A `.sqlbook` is versioned JSON (`{format: "querithm.sqlbook", version: 1, connection: {profileId, database} |
null, cells: [{id, kind: sql | markdown, source, chart?, view?, output?}]}`), validated on open as untrusted input:
≤ 20 MB, ≤ 2,000 cells, a cell ≤ 1 MB, an unknown version refused with the reason, bad cells named, unknown fields
ignored, unreadable charts or outputs dropped with a notice, a missing or repeated id replaced. A connection profile
that is not on this computer opens the notebook disconnected with "pick a connection". Results are user data: "Save
results in file" (off by default) stores each SQL cell's first result set as text, at most 1,000 rows × 50 columns,
values ≤ 4,096 characters, and the notebook then shows a warning. Open and Save use the shell's dialog + fs plugins on
the picked path, as script files do; a failed save keeps the tab modified and says the recovery copy is intact. The
recovery copy is `<data dir>/querithm/scripts/<tab>.sqlbook`, written 2 s after a change and restored on the next
launch like a tab's script; Ctrl+Shift+T reopens a closed notebook from its document. One session per notebook, opened
on the first run; every cell is one `query.execute` through the same guarded path as a query tab (`executeOnTab`:
parameters, the Prod first-run and destructive confirms the sidecar asks for). Run cell (F5 / Ctrl+Enter or the cell's
Run), Shift+Enter runs and moves on, Run all (Shift+F5 in the notebook, or the toolbar) runs the SQL cells top to bottom
and shows edited text cells formatted. The queue stops on Cancel (the running cell and the rest), on a cell the user did
not let run, and — Settings → Query execution → "Run all stops at the first failing cell", on by default — on a cell
that failed (state failed or cancelled, an error, or an error message: SQL Server's batch goes on past a statement-level
error, the error still stops the notebook); cells not reached say why. The focused SQL cell borrows the group's shared
editor (`attachEditor` with the cell's model, compact: no minimap, no line numbers; the full form returns when a query
tab takes the editor back); the other SQL cells are Monaco's colourised text on the editor's own background, so the
syntax themes' contrast checks cover them. Cell models are owned by the notebook tab (`createModel(..., owner)`), so
completion, signature help and diagnostics read its connection. Each SQL cell shows what its run did (rows, time, the
first errors, the other messages on request) and its result as a compact grid (≤ 300 px) or a chart (the same chart
view, its spec saved in the cell). Text cells render with marked: raw HTML is escaped — every text token, whatever
marked's raw-block state (`<kbd>`, `<code>`, `<pre>`, `<script>` no longer let the text after them through, M4) — images show their alt text (no
request leaves the app), only http(s) and mailto links stay links, and clicking one copies its address (the webview
never navigates). Export ▾ writes a static Markdown or HTML page — cell text, results as tables (first 100 rows), charts
as inline PNG — the HTML with its own CSP (no script, `data:` images only, `form-action` / `base-uri` / `object-src` /
`frame-src 'none'`) and every value escaped. Jupyter import takes
`%%sql` code cells (the magic line, which may hold a connection string, is dropped) and markdown cells, skips and counts
the rest, and never reads outputs; nbformat 4 only, same size limits.

Theme tokens are CSS variables (`--q-*`), one full set per [App Theme](app-themes/README.md); Monaco's editor chrome, Glide,
Dockview and the charts read them. Nine App Themes ship (`src/theme/appThemes.ts`, data in `appThemeData.ts`):
- **Querithm Dark and Querithm Light:** their blocks stay in `tokens.css`, unchanged.
- **Cortado, Fathom, Inkwell, Damson and Juniper (dark), Floe and Vellum (light):** made into one stylesheet before the
  first render (`installAppThemeStyles`, selector `:root[data-theme="<mode>"][data-app-theme="<id>"]`).

The document names the mode in `data-theme`, which every mode reader uses, and the App Theme in `data-app-theme`. A block
applies only when both agree. So an unknown id, or a mode switched for an export, shows Querithm Dark or Light, never a
mix.

Tokens a new theme does not set:
- **Environment, object-icon and chart colors** come from the mode's Querithm block unless a theme overrides one
  (environment words do).
- **Status colors** are `--q-ok`, `--q-warn`, `--q-err` and `--q-info`. The Querithm blocks have no `--q-info`; their
  accent stands in.
- **Component states** (button hover and pressed fills, focus ring, disabled opacity, status tints) are tokens a new
  theme sets. The Querithm themes leave them to today's formula, through `var()` fallbacks; the tint alphas' defaults sit
  on `html`.

The Theme setting is Dark / Light / Match system, with one dark and one light App Theme (`darkTheme`, `lightTheme`).
Settings shows it as Single theme or Match system, with a line per theme on when it is restful.

SQL token colors come from Settings → Appearance → Syntax colors (`syntaxColors`, on the document as `data-syntax`):
- **Default** (the default) is the App Theme's own SQL palette. Every App Theme has one, Querithm Dark and Light
  included: Standard's 12 colors plus their own for constants, word operators, `::`, bind parameters, CTE names and
  schema prefixes. Word operators are bold.
- **The six syntax themes** keep their colors on every App Theme: Standard and Color-blind safe, picked by a
  five-expert panel, and Neon, Forest, Ember and Ocean, picked by a seven-designer panel that gave each palette its own
  keyword hue. They show the new token kinds exactly as before (`TOKEN_ROLES.legacy`, pinned character by character by
  `highlightGolden.test.ts`), with one change made on purpose: in T-SQL and MySQL `@x` is now a variable and `@@x` one
  system-variable token (it falls back to the function color). Before, Monarch read the rule's `@@` as one `@`, so `@x`
  showed in the function color and the first `@` of `@@x` in plain text. Neon, Forest, Ember and Ocean also keep
  keyword and comment ≥ 8 from every role under protan, deutan and tritan simulation, so commented-out SQL never reads
  as live code.
- An unknown id is Default.
- CTE names and schema prefixes are semantic tokens from the tier-1 analyzer (`semanticSpans`). They are requested only
  by a palette that colors them.
- "Italic comments" (on by default) can draw comments upright.

Editor chrome follows the theme:
- The find match is a 10 % `--q-warn` tint with a warn border.
- Error and info underlines, and their ruler marks, use `--q-err` / `--q-info`.
- The warning underline uses its own amber mark (`--q-warn-mark`, by default `#cca700` dark / `#a87000` light), which
  stays apart from the error red for color-blind users.
- Word highlights are a 9 % `--q-fg` tint; bracket matches and indent guides use the line tokens.

Every status surface (toast, banner, Messages line) shows a glyph and a word, never color alone. Every syntax theme keeps every token
color, comments included, at 4.5:1 on the editor, the current line, a selection on each and both diff tints; key token
pairs (keyword/name, string/name, variable/type, …) stay ≥ 15 CIEDE2000 apart in normal vision and ≥ 8 under protan,
deutan and tritan simulation, and every pair ≥ 12; a theme type may promise more (`syntaxTheme.test.ts`). A syntax
theme changes token colors and font styles only, never backgrounds or UI chrome: names in the UI use `--q-ident` and
the completion list's matched characters `--q-suggest-match`. Only `( )` take bracket-pair colors (three per theme,
cycling by depth); in T-SQL `[ ]` quote names and are not bracket pairs, so the `]]` escape is never an "unexpected
bracket". Accent color only for active tab, focus rings and the primary button;
on a tab, the environment color is the database name's color and Prod's band only. Text tokens (`--q-fg`, `--q-muted`,
`--q-accent`, `--q-ok`, `--q-warn`, `--q-err`) reach WCAG AA 4.5:1 on every surface and on their own
≤ 15 % tint; a solid fill under white text uses `--q-accent-solid` / `--q-err-solid`; `--q-faint` is
reserved for disabled, placeholder and decorative text (dimmed data — a paused monitor, a grid's dimmed cells — uses
`--q-muted`, which stays readable). Scrollbar thumbs use `--q-line-strong` (3:1 on every surface; the only sign a
panel scrolls), a disabled danger button is a plain button, and a server-bound dialog names its target with the
shared `ServerChip` ("ENV server › database", `src/app/EnvTag.tsx`). A highlighted row (selection, focus, or an
error / warning tint) carries `.q-hl`, which remaps muted text inside it to `--q-muted-hl`; colors
that sit on a tab surface or under white text go through `readableOnSurface` / `fillForWhite`
(`src/app/tabStyle.ts`). Control boundaries and the focus ring reach 3:1 (WCAG 1.4.11): fields and
the launch strip use `--q-line-strong`, Run / Cancel the full `--q-ok` / `--q-err`, and `--q-line`
stays distinct from `--q-hover` so a bordered control keeps its outline on hover.
`src/theme/__tests__/contrast.test.ts` checks the tokens (text 4.5:1, boundaries 3:1), every `.q-btn`
variant (at rest and on hover) and every fill + text class string in the components; the UI smoke audits each screenshot in both themes for covered, overlapping or clipped
controls, popups cut off by their host, lines through controls, and spilling, wrapped or unreadable labels (`scripts/bench/layout-check.mjs`).
The bottom panel's rows clip what overflows them (28 px), so a popup opened from one renders outside it (`DropMenu`, or a
portal with fixed position): the smoke opens every row popup on Results, Messages and Plan and audits it, and the panel
tests check where each popup sits (`openRowPopups`).

Render errors (M17, `src/app/ErrorBoundary.tsx`): every Dockview panel (query, notebook and tool tabs, and their
headers), every bottom-panel view and the Explorer has its own error boundary — "This panel failed" with **Reload panel**
(mounts it again) and **Copy details** in place of the panel, the rest of the shell untouched; the root boundary shows
"Querithm hit an error" with **Reload window**. A bottom-panel run view (Results, Messages, Plan) that failed tries again
by itself on another run (W7: its boundary resets when the shown run changes; a working view is never remounted by it).
Each caught error goes to the sidecar log (`system.reportError`, at most 20 per 10 minutes, a rolling window, capped and
scrubbed by the sidecar): where, the error's type and message with quoted text masked (a value or
SQL a parser echoed), stack frames and React's component stack.

Webview performance rules: no React re-render on grid scroll or editor keystroke; Arrow batches
appended to a ref with the grid told `rows += n`; `meta.updated` patches the snapshot map in
place; all IPC through `src/ipc/client.ts`, which logs any call over 100 ms in dev builds; Monaco
ships the SQL languages only.

Result streams (2026-11-02, M6): `src/ipc/frames.ts` keeps every poll loop by execution id until its end frame. Disposing
a run (a tab closing mid-stream, a run pushed out of the tab's last three — Explain included —, a notebook cell cleared
or deleted) stops its loop and discards its frames in the shell (§5). An engine restart stops every loop without
discarding (the shell's buffers went with the engine) and marks each run still going failed with "its outcome is
unknown: a statement that was running may or may not have completed" (the banner names the tabs); the rows that arrived
stay, marked interrupted. A loop still open 30 s after its run's `query.done` lost its end frame and is stopped too; the
loop starts before notifications that arrived ahead of the view are applied, so an early `query.done` arms that timer as
well (W3). A data compare's run is a view under its tool tab's id (W6): a restart marks it failed like any run, the
banner names the compare, and the tab says it was interrupted (Compare again) instead of "Reading…".

## 13. Security rules

Build-time rules that must not be relaxed; each has a test in `Querithm.Tests/Security`.

1. **Timed and indefinite secrets live only in the OS keyring; connection/app-session passwords stay in memory** (service `querithm`, account `<profileId>`, timed credentials under `<profileId>:timed`; an SSH password or key passphrase under `<profileId>:ssh`). SQLite,
   logs, crash dumps, autosaved scripts and exported settings never contain a password, token or
   full connection string. A log scrubber replaces `Password=...`, `pwd=...`, any key ending in password / passphrase / pwd / secret,
   token and api key (with `=` or `:`, quoted or braced values whole, also in escaped JSON, JSON arrays, `--password x`
   arguments and URL-encoded text), URI userinfo (`scheme://user:pw@`), `Authorization: ...` and any value equal to a known
   secret (replaced first, longest first, with its URL-encoded and base64 forms; at least 3 characters) with `***`. Deleting a profile deletes every one of its
   keyring entries in the shell, after the sidecar closed its sessions (L2). A secret typed in SQL (`ALTER LOGIN … PASSWORD`,
   `IDENTIFIED BY`, `CREATE SECRET … SECRET`, a credential's `SECRET`, …) is masked as `<redacted>` on the engine's tokens
   before query history or the monitor's text store keep the text (`IDialectService.RedactSecrets`, L4) — not a literal in
   any engine (`<` cannot begin a value), so a statement re-run from history fails with a syntax error instead of setting
   the password to the mask (8a review: `'***'` was a literal; `RedactedTextFileEngineTests` / `RedactedTextIntegrationTests`
   run the masked text on every engine); history rows an older build kept are re-masked by the v5 step (§8), while the
   pre-upgrade copy `store.db.v<N>.bak` keeps them as they were; scripts the user saves are left as typed. On Unix the data folder is 0700 and `store.db` (with -wal / -shm) and the logs are 0600, narrowed at
   start when an older build or the umask left them wider. Npgsql data sources are keyed by profile and connection string
   without the password, which a password provider sends at each open, and are dropped with the profile's pools — each
   disposed only once the last connection made from it has closed (L19, 8a review). Oracle (Phase D4): ODP.NET's secret
   keywords — `Password`, `Proxy Password`, `WALLET_PASSWORD` / `Wallet Password` — fall under the "key ending in password"
   rule (`OracleSecurityTests.Oracle_secret_keywords_are_masked_in_logs`); a pasted proxy or wallet password is dropped, never
   kept, and `IDENTIFIED BY` is redacted on Oracle tokens.
2. **TLS on by default.** SQL Server: `Encrypt=Strict` where supported (2022+), else
   `Encrypt=Mandatory`; `TrustServerCertificate=false` unless toggled per profile with a warning.
   PostgreSQL: `SSL Mode=Require` default, `VerifyFull` offered with a CA path; while the certificate is not verified
   (Require / Prefer / Allow) the server may not ask for the password in clear text (`RequireAuth` without `password`),
   so a man in the middle cannot collect it — LDAP / RADIUS / PAM sign-ins need Verify full. MySQL / MariaDB (Phase D2): `SslMode=VerifyFull`
   by default (MariaDB 11.4+ verifies its auto-generated certificate with the password); `Required`, which encrypts without
   checking the certificate, is an explicit per-profile downgrade. A pasted connection string changes the TLS mode only
   when it names the keyword (any spelling the driver accepts: `Encrypt` / `TrustServerCertificate`, `SSL Mode` /
   `sslmode=` in a URI, `SslMode` / `SSL Mode`); an absent one keeps the profile's mode (M3: MySqlConnector's builder
   reads an absent `SslMode` as Preferred, which silently turned VerifyFull into Prefer). A named setting weaker than the
   default (`Encrypt=False`, `TrustServerCertificate=True`, `SSL Mode=Disable/Allow/Prefer`, `SslMode=None/Preferred/
   Required/VerifyCA`) is applied — the user asked for it — and the parse result's `notes` say what it gives up.
   Oracle (Phase D4): TCPS with `SSL_SERVER_DN_MATCH=TRUE` by default (Default / Verify full / Strict, port 2484), Verify CA
   (TCPS without the name check) and plain TCP an explicit per-profile downgrade the profile dialog warns about ("not
   encrypted"); a CA file becomes a PEM trust wallet under app data; through an SSH tunnel Verify full still checks the real
   server name (§16 "Oracle TLS modes", "Oracle Verify full through an SSH tunnel").
3. **Auth kinds in v1:** SQL login, Windows integrated (Windows only), Kerberos, Microsoft Entra
   ID (interactive, device code, access token), PostgreSQL password/SCRAM. Entra interactive uses
   the system browser. `none` (Phase D0a) is reserved for file and memory databases: never a fallback (`sql` stays the
   default), refused by the server engines, and no vault entry is read for it. SQLite (Phase D1) takes `none` only:
   no secret, no TLS (a local file), no SSH. Oracle (Phase D4): user name + keyring password only (`password`, or `sql` with the same meaning); wallet,
   OS-authenticated, token and proxy sign-in are deferred and refused with the reason until secure storage and file-grant
   handling for wallets are designed (§16 "Oracle wallet and external sign-in").
4. **Sidecar socket is authenticated.** First frame carries the launch token; the socket path is
   user-private (0600 in a 0700 folder of its own / current-user pipe), and the shell sends the token only to the engine it
   spawned (peer uid and pid / the pipe server's pid, §4, L3). The sidecar binds no TCP port, with one exception (§16):
   an SSH tunnel's forward on `127.0.0.1:<ephemeral>`, which drops every connection whose client socket
   does not belong to the sidecar process (Linux `/proc`, Windows TCP table; elsewhere a per-open connect window).
5. **Webview CSP:** `default-src 'self'; script-src 'self' 'wasm-unsafe-eval'; connect-src ipc:
   http://ipc.localhost; style-src 'self' 'unsafe-inline'; img-src 'self' data:; font-src 'self' data:;
   worker-src 'self' blob:; form-action 'none'; base-uri 'none'; object-src 'none'; frame-src 'none'` (the dev CSP adds
   only the dev server). No remote scripts, no CDNs; Monaco is bundled. Content the user did not write (notebook
   markdown, `.ipynb` cells, release notes) never becomes live HTML: markdown escapes every text token (M4), and the
   last four directives keep an injected form, base or frame inert even if a renderer slips.
6. **Tauri capabilities** are the minimum set: `dialog`, `fs` scoped to user-picked paths and the files the webview
   itself keeps under `$DATA/querithm` — write/read `scripts/*` (tab recovery copies, `workspace.json`), remove and rename
   `scripts/*` only (rename: the atomic write, M23), list `scripts` (the recovery offer), write `bench/*` (the app
   bench's results), read `exports/*` (the sidecar's monitor exports), mkdir `scripts` and `bench`; `write-file`
   (binary) has no scope of its own, only the path the save dialog returned. No webview scope reaches the sidecar's
   private state — `store.db*` (its `.v<N>.bak` and `.corrupt-*` copies included), `known_hosts`, `logs/`, `duckdb/`,
   the shell's `grants.json` and `instance.lock` — and the single-file sidecar's native libraries are extracted under the
   shell's local app-data folder (`<app local data dir>/native/<build>`, H7), never under `$DATA`; `SecurityTests` /
   `WebviewBoundarySecurityTests` parse `default.json` for this. Beyond `core:default` the webview holds only
   `core:webview:allow-set-webview-zoom` (its own page zoom, the Interface scale setting, L26). No `http` plugin. The updater runs in Rust: the webview reaches it only through the app
   commands `update_check` / `update_download` / `update_install` and holds no `updater:*` permission.
   **Database files (Phase D0c, owner decision 2026-10-31):** the sidecar writes a user file only through a ReadWrite
   database grant given in a dialog Rust shows, limited to that database and its engine-managed journal/WAL/SHM files.
   A database file is picked with the shell's own dialog (`db_pick_file`), which registers a grant — canonical path,
   file identity (device + inode / volume + file index), access mode, profile, consent — in
   `<app config dir>/grants.json`, a folder no webview fs scope reaches; the webview holds only the grant id and the file
   name. Grants are read-only by default; "Allow writes to this file" is a dialog the shell shows itself
   (`db_grant_write`), so the answer never passes through the webview. A grant belongs to the profile that saved it
   (duplicating a profile never carries it), is deleted with the profile or by `grant.revoke`, and is never exported.
   The webview gets no fs scope on database files. Every other kind of file keeps the rule above: picked files are
   read-only and the sidecar's outputs go under `<data dir>`.
7. **Destructive and production guards** are enforced in the sidecar, not only in the UI:
   `query.execute`, `plan.get` and `debug.attach` carry `confirmedDestructive: true` (and `confirmedProd`) only after
   the user confirmed; the sidecar re-classifies with one guard for all three and refuses if the flag is missing on a
   Prod profile — Prod as the profile is stored now (or as the tab opened it, whichever is Prod). Dynamic SQL and MERGE
   deletes count as destructive (§6). The user can turn the Prod confirmations off in Settings; the sidecar reads that
   setting itself and refusals still hold (§16 "Prod confirmations setting").
8. **Timeouts:** connect 15 s default, command unlimited by default; both per profile. Interactive RPCs that wait on a
   server have a deadline instead (60 s; schema compare, find usages, rename preview 30 min; COMMIT / ROLLBACK none — 30 min
   and the tab's close, since a deadline-cut COMMIT has an unknown outcome, §5), and cleanup after a cancel a 60 s bound
   (`Cleanup.Limit`, §7).
9. **Resource cleanup:** an Execution's and a Session's resources are owned by their services, which are
   `IAsyncDisposable` (the types themselves are not; §16 "Execution and Session lifetimes"): every run ends in
   `ExecutionService`'s `finally` — its connection back to the pool, pinned or discarded, the session lock released,
   `query.done` sent — and closing it, its tab or the watchdog cancels it through the one cancel path (§7 step 4);
   `SessionManager.CloseAsync` cancels the session's work (`Session.Closing`), waits (bounded) for its lock and discards
   its pinned or owned connection; both services cancel and close what they own at shutdown. A watchdog cancels a run
   whose rows were not consumed for 10 minutes and says so in that tab, drops a finished run's cell buffer after 10 idle
   minutes and forgets the run after 12 hours.
10. **Updates are signed**; the release pipeline fails on high-severity `cargo audit` /
    `dotnet list package --vulnerable` findings. Every update package is signed with the minisign key
    (`TAURI_SIGNING_PRIVATE_KEY`) and bound to its version (`--app-version`); the app trusts only the public key in
    `tauri.conf.json` and sets `requireSignedVersion`, so a tampered manifest cannot downgrade it.
    `scripts/release-manifest.mjs` verifies every signature, key id and version before `latest.json` is published.
    The manifest URL is HTTPS-only; release notes are untrusted and shown as plain text.
    The key reaches only the release workflow's `sign` job, which runs nothing but the Tauri CLI from the lockfile
    (install scripts off); the build job, which runs vite, tsc and every crate build script, builds without updater
    artifacts and never sees it. A tag releases only a commit on `main`, after the audits above, the trimmed sidecar's
    `--self-test` and `cargo test`; only the highest version becomes the releases repo's "latest".
11. **Third-party licenses** inventoried in `THIRD-PARTY-NOTICES.md` at build; SMO's
    redistribution terms confirmed before the first public release.
12. **DuckDB file and configuration policy (Phase D3).** Every DuckDB instance is configured before any user SQL, in the
    order DuckDB requires: extension autoinstall / autoload / community / unsigned off, persistent secrets off, extension
    and secret directories pointed at a folder under `<data dir>` that is never created, temp directory and a spill cap
    under `<data dir>/duckdb/tmp/<pid>`, memory capped at a quarter of physical memory, empty `allowed_directories` /
    `allowed_paths`, `enable_external_access=false`, `lock_configuration=true` — then verified, or the connection is
    refused. Files open by grant identity: one Data Source string and one access mode per file while any connection is
    open; a second grant in another mode, or another file whose path differs only in case (DuckDB.NET's instance cache
    ignores case), is refused. An opened file whose views or macros call a refused function is not opened. The classifier
    also refuses what the locked engine would still allow or what no grant covers: INSTALL / LOAD, COPY (TO and FROM),
    EXPORT / IMPORT DATABASE, ATTACH / DETACH, CREATE / DROP SECRET, SET / RESET of anything but schema / search_path,
    every PRAGMA but the read-only ones, and calls to logging, profiling, parser, raw-pointer and SQL-text functions
    (`enable_logging` with a path aborts the process; `PRAGMA enable_profiling` prints query text to stderr; the
    progress bar prints to stdout). **stdout is JSON-RPC only:** the Host moves JSON-RPC to a private duplicate of
    descriptor 1 and points descriptor 1 at stderr, so a native write cannot corrupt a message (`StdoutGuardTests`).
13. **Editor and metadata RPC input is bounded** (completion audit 2026-11-25, S2): `lang.complete`, `lang.signature`,
    `lang.diagnostics`, `lang.folding` and `lang.forget` take a docId of 1–512 characters, a text of at most 16 million
    characters and an offset inside it, and profile ids, databases, session ids and schemas of at most 1,024 characters
    (they key caches); `lang.format` and `lang.classify` take a text of at most 16 million characters, never null
    (review 2026-11-25: they took any); `meta.objects`, `meta.foreignKeys` and `meta.rowCounts` take at most 50,000 object
    ids, checked before a session is looked up, and id lists reach SQLite as culture-invariant `json_each` parameters (a
    culture whose minus sign is U+2212 broke `IN (-1)`) (`Security/LanguageRpcBoundsTests`,
    `Security/MetadataRpcBoundsTests`, `MetaForeignKeysTests`). A refresh error is scrubbed
    before `schema_snapshot.error` keeps it, and again when a snapshot sends it, for rows an older build wrote (S3: the log
    line and the event were scrubbed, the stored row was not).

## 14. Performance gates and benchmark procedure

Fixture: SQL Server 2022 and PostgreSQL 16 in Docker; generated schema of 600 tables, 9,000
columns, 400 procedures, 150 views, 300 FKs, 200 triggers (`scripts/bench/gen-schema`); a 12,000-line stored
procedure with 40 CTEs and 6 MERGE statements; a 10,000-line PL/pgSQL function (RETURNS TABLE, DECLARE, FOR … IN
record loops, a temp table); a 1,000,000-row, 40-column result query. 5 runs, median and p95.

| # | Metric | How measured | Initial target |
|---|---|---|---|
| 1 | Cold start to interactive editor | process launch → first Monaco keystroke accepted | ≤ 1.5 s median |
| 2 | Idle RSS after start, no connections | Tauri + webview + sidecar RSS | ≤ 180 MB |
| 3 | Typing latency in the 12k-line proc | onDidChangeModelContent → next paint | p95 ≤ 16 ms |
| 4 | Tier-1 completion latency | keystroke → popup items ready | p95 ≤ 5 ms |
| 4b | Tier-1 completion on a 5,000-table schema (21 columns each, 3,000 FKs), `FROM \|` and `JOIN \|` (completion audit 2026-11-25, H9) | `perf.test.ts` "5,000-table schema", every engine (Vitest; the suite asserts the median with slack, `QUERITHM_PERF_STRICT=1` the p95 — under a full suite's load the p95 of a 2 ms case swung to 18.8 ms), 40 runs; the same through an esbuild bundle under node, 200 runs — `pnpm bench -- --tier1` (metric `4b`, also in a plain `pnpm bench`, so the 20 % rule covers it; review 2026-11-25: nothing asserted the p95 before; first run, busy machine: p95 4.58 ms worst case, T-SQL `FROM \|`, others 1.96–3.47 ms). Measured 2026-11-25 on this machine with sidecar builds running: SQL Server median 1.27 ms, p95 2.14 ms; every engine p95 1.71–3.45 ms; strict mode passed three runs of three. Before: median 4.98 ms, p95 12.33 ms (the morning's build), 14.2–15.7 / 19.6–25.8 ms at HEAD 862c72d. Profile before (1,500 calls, 9,596 ms): ranking 28 %, GC 20.5 %, building every object's item 11.6 %; after (2,197 ms): items built for the kept 500 only, numeric sort keys, FKs looked up per table | p95 ≤ 5 ms (as #4) — met |
| 4c | Tier-1 completion while typing on one 458 KB line (M16) | `perf.test.ts`, as #4b | Measured 2026-11-25: SQL Server median 0.77 ms, p95 3.14 ms; PostgreSQL 0.83 / 1.26 ms. Before: 11.6 / 27.4 ms (the re-lex restarted at the line start) | p95 ≤ 5 ms |
| 4d | Tier-1 `FROM \|` while typing in a 12,000-line script (M16) | `perf.test.ts`, as #4b, three runs | Measured 2026-11-25: median 0.40–0.43 ms, p95 1.32–1.76 ms; before 0.66–0.87 / 1.88–3.68 ms. The tier-2 cache key's hash on a 1.3 MB script: 2.6 ms → 0.41–0.45 ms median (incremental, `prefixHash.ts`) | p95 ≤ 5 ms |
| 5 | Tier-2 completion latency | `lang.complete` roundtrip, 12k-line proc | p95 ≤ 150 ms |
| 5b | Tier-2 answer on a 10,000-table schema (30 columns each), `FROM Table01` | `CompletionFilterTests.On_10000_tables…` (xUnit, `Category=Measure`): T-SQL tier 2 + `CompletionFilter` + JSON serialization, 20 runs. Measured 2026-11-17 on this machine: 10,001 items / 1,817 KiB → 500 items / 91 KiB; p95 192–245 ms unfiltered, 128–172 ms filtered (two runs). 2026-11-25, after the docs of the items the filter drops are no longer built (audit M4, `DeferredDocs`), three runs: 10,001 items / 1,406 KiB → 500 items / 89.8 KiB; p95 45.6–49.4 ms unfiltered (no docs), 55.5–62.4 ms filtered. Split in a probe on the same machine, one after the other: the T-SQL answer before the filter median 16–19 ms (p95 40–57) against 108–154 ms (p95 176–192) with every doc built; the filter itself 6.6–14 ms median in both | ≤ 500 items (tier 1's cap); payload ≤ 1/10 of unfiltered; p95 ≤ 150 ms (as #5) |
| 5c | Tier-2 through 8 chained CTEs of 30 columns, every engine (completion audit 2026-11-25, H1) | `CompletionBudgetTimingTests.Chained_ctes_eight_by_thirty_per_engine` (xUnit, `Category=Measure`, the `timing` collection: run alone — in the parallel suite the T-SQL p95 read 51.5 ms against 12 ms alone), 20 runs, in process. Measured 2026-11-25 on a quiet machine, three runs: p95 tsql 10.4–11.3, pg 3.6–5.5, mysql 2.9–4.5, oracle 2.6–8.2, sqlite 2.3–2.8, duckdb 2.5–5.1 ms (medians 0.8–4.6 ms); with the machine busy (other test runs alongside) tsql read 61 ms once. Before the memo the PostgreSQL family grew about 6× per level: 6 CTEs of 10 columns took 1,515 ms | p95 ≤ 50 ms on every engine |
| 5d | A superseded tier-2 request stops (completion audit 2026-11-25, Phase 0 exit) | `CompletionBudgetTimingTests.A_superseded_request_stops_within_50_ms`: a request blocked in its engine, then a newer one for the same document; time until the older one ends cancelled, 10 trials, median — a fake engine that waits on the token. On the real engines: `Tier2CancellationTests.A_cancelled_request_on_a_1_mb_document_ends_within_50_ms` (`timing` collection), a 1 MB document per PostgreSQL-family engine cancelled at 3 ms, 40 % and 70 % of its run | ≤ 50 ms median — measured 2026-11-25, four runs on the fake engine: median 0.08–0.23 ms, max 0.84–1.95 ms. Real engines (review 2026-11-25): before the mapping pass was checked, median 0.06–9.7 ms alone but 92 ms for MySQL at 70 % in the integration run, where 3 of 5 runs finished 92–208 ms after the cancel (MySQL, Oracle and SQLite mapped every token unchecked after lexing). After (`Tier2Cancellation.Map`): median 0.06–8.6 ms, worst single run 21.5 ms; a cancel after the last check lets the answer finish, which the test counts by its end (it failed 3 of 4 runs while it required a throw). Garbage is collected before each measured run. On a machine about 3× slower than usual (the uncancelled run at 900 ms against about 280 ms) Oracle read 66.9 ms once: re-measure on a quiet machine. Before the review, PostgreSQL and SQLite never stopped and MySQL, Oracle and DuckDB took 400–500 ms |
| 5f | Tier-2 cold request on a 1 MB PostgreSQL-family document (review 2026-11-25, found while measuring #5d) | `Tier2CancellationTests`, the uncancelled run | Measured 2026-11-25: 232–421 ms, mostly the tokenizer and statement splitter | p95 ≤ 150 ms (as #5) — **not met, open** |
| 5e | T-SQL tier 2 with declarations past the parse cache's budget (review 2026-11-25): 40 `SELECT … INTO #t` of 16 KB above the cursor, 645 KB | `CompletionCacheTimingTests.Declarations_past_the_cache_budget_keep_most_of_their_parses` (xUnit, `Category=Measure`, `timing` collection), 20 keystrokes after 5 warm-ups, in process, median. Before (Release probe, same machine): 888 ms — the cache was cleared partway through every keystroke, so all 40 parsed each time (302 KB of them, under the budget: 6.9 ms). After: 32 stay cached and 8 parse; Release 111.6 / 135.1 ms in two runs (465.5 ms in a third with two other test runs on the machine), Debug test 169.7 ms (p95 282.9 ms) | median < 300 ms in the test (Debug, shared machine); #5's p95 ≤ 150 ms is not met here: the 8 declarations past the budget parse on every keystroke |
| 6 | Full parse of 12k-line proc | `lang.diagnostics` | ≤ 100 ms |
| 7 | Tab switch between connected sessions | click → editor + results painted | p95 ≤ 50 ms |
| 7b | Tab switch with 30 tabs open | `pnpm bench` metric `7b`: the first ↔ the last tab of the strip, 50 samples, click → editor + results painted | p95 ≤ 50 ms |
| 8 | DB switch, SQL Server, existing connection | `session.changeDatabase` → header updated | ≤ 1 roundtrip + 20 ms |
| 9 | Metadata snapshot load from SQLite | `meta.snapshot` for the fixture db | ≤ 80 ms |
| 10 | Incremental refresh with 10 changed objects | `meta.refresh` → `meta.updated` | ≤ 2 s |
| 10d | PostgreSQL stamps, the relations part (review 2026-11-25: index / constraint / default markers, `hashtextextended`) | the stamps query through psql on the Docker fixture, median of 20 runs after one dropped round | Measured 2026-11-25: PostgreSQL 16 fixture (762 relations) 3.58 ms at HEAD 862c72d (no index / key markers), 8.55 ms with the audit's md5 markers, 8.58 ms now; PostgreSQL 17 small database 0.49 / 0.61 / 0.71 ms | within #10's 2 s for the whole refresh |
| 10c | File-database catalog reads at scale (completion audit 2026-11-25, M23) | `FileEngines/SqliteMetadataTests`, `FileEngines/DuckDbMetadataTests` (`timing` collection, best of 3 after a warm-up): stamps of 500 vs 4,000 SQLite tables (20 columns and an index each), details of one table vs all of 2,000; DuckDB stamps of 400 vs 3,200 tables | stamps grow linearly (8× the tables < 20× the time); one table's details < 1/10 of all. Measured 2026-11-25: SQLite stamps 2.5–2.8 ms / 25.2–25.6 ms (before 16.4 / 592.7 ms), one table 6.2 ms vs all 106.7–120.3 ms (before 49.9 / 113.5 ms); DuckDB 26.1–29.0 / 89.2–119.5 ms (before 39.5 / 350 ms) |
| 11 | 1M-row result: time to first batch painted | execute → first rows visible | ≤ 300 ms + server time |
| 11b | Execute → first batch, cold pool connection | `pnpm bench` engine metric `11cold`: `SELECT 1` as the first execute of a session on a new profile (TCP, TLS, login and the identity read every physical open does, §6 rule 7), 15 per engine, median, slower engine | ≤ 300 ms |
| 12 | 1M-row result: scroll frame time | Glide scroll p95 | ≤ 16 ms |
| 13 | 1M-row result: peak webview memory delta | before → after full fetch | ≤ 600 MB |
| 14 | UI frame drops with 5 concurrent 60 s queries | typing + scrolling during execution | 0 frames > 32 ms |
| 15 | Cancel latency | `query.cancel` → `query.done(cancelled)` | ≤ 500 ms |
| 15b | Cancel with a failing dependency | `CancelRecoveryTests` (fake server that ignores the cancel, data plane with no reader or not draining, run queued or still connecting, grid / import write) and `CancelEscalationIntegrationTests` (`QUERITHM_IT=1`: SQL Server close measured on the fixture; PostgreSQL / MySQL never closed) | `query.done` ≤ 10 s after Cancel whatever the dependency does (≤ 5 s + close on SQL Server; SqlClient's Close 24 ms, parked call ended 36 ms); otherwise a line in Messages at 10 s saying what the run waits for, a Restart engine banner at 15 s, and an error at 70 s if it still has not ended |
| 16 | Sidecar orphan check | kill the app with SIGKILL / taskkill | 0 sidecar processes after 5 s |
| 17 | Installer size | per platform; the Linux AppImage as `17.appimage` | ≤ 120 MB; AppImage ≤ 150 MB (§16) |
| 18 | ER diagram 2-hop neighbourhood on the fixture | subgraph + dagre layout, main thread | ≤ 30 ms |
| 19 | ER diagram whole schema, compact | subgraph + layout in the web worker | ≤ 1 s |
| 20 | Grid edits: DML preview for 100 staged cells | `data.previewPatch` roundtrip | ≤ 15 ms |
| 20b | Grid-edit verdict decided again on freshly read metadata | `query.done` → `query.resultEdit` of a result set first sent `rechecking`: one incremental catalog read (metric 10) plus the analysis; never before the first batch (the read starts after the run ended). Bound enforced by `EditRecheckTests.A_metadata_read_that_never_ends_is_given_up_within_its_limit`; **not yet measured on the fixture** (Docker was not running on 2026-11-22) | ≤ metric 10 + 50 ms; given up after 30 s |
| 21 | Schema compare of the fixture database with itself (600 tables, 400 procedures) | `schemaCompare.run` roundtrip, both sides read, slower of SQL Server / PostgreSQL | ≤ 2 s |
| 22 | Data compare 100k × 10 against a copy with 1,000 changed rows | `dataCompare.start` → final `dataCompare.progress`, slower engine, server time included; sidecar RSS delta | ≤ 1.5 s; ≤ 64 MB |
| 24 | Find usages of a column every fixture module mentions (~550 cached modules, the 12k-line procedure included) + 5 open tabs | `refactor.findUsages` roundtrip for a target not searched before, definitions cached | ≤ 120 ms |
| 23 | Import 100k × 10 CSV into a new table | `import.run` → `import.progress` done, slower of SQL Server / PostgreSQL | ≤ 2 s |
| 26 | Update check at startup | delay of the first `update_check` after boot, asserted with fake timers in `src/store/__tests__/updates.test.ts` (bench runs disable checks, so metric 1 cannot observe them) | ≥ 10 s; no network request during cold start |
| 25 | Warm cursor-pair lookup on the 12k-line procedure | `node scripts/bench/editor-review.mjs <output-directory>`; 200 samples after one cold call, cold cost reported separately | p95 ≤ 5 ms |
| 28 | Activity snapshot, 500 sessions | `QUERITHM_BENCH_MONITOR=1 dotnet test --filter MonitorBench` (server query, sidecar processing, CPU, lag, payload; idle, and active churn generated inside the server containers — `pgbench -C` / `sqlcmd` loops — so the CPU figure is the sidecar's own) + `pnpm bench` metric `28ui` / `28first` (webview apply) | server query ≤ 100 ms, sidecar ≤ 10 ms, UI update ≤ 16 ms, sidecar CPU ≤ 2 % at 2 s, `LagMs` p95 ≤ 200 ms; payload ≤ 512 KB per tick without new texts, first snapshot ≤ 2.5 MB, first apply ≤ 50 ms |
| 29 | Monitor history, 10 min at 2 s with 500 sessions | `MonitorBench`: 300 synthetic ticks of 500 sessions with changing text, heap measured after a full GC | memory ≤ 50 MB, scrub to any tick ≤ 50 ms |
| 30 | Deadlock history, 200 events (SQL Server) | `MonitorBench` seeds 200 real deadlocks one at a time (simultaneous ones share one report); `pnpm bench` metrics `30list` / `30graph` in the webview | server read ≤ 2 s, parse ≤ 200 ms total (≤ 5 ms median per event); first paint of the list ≤ 100 ms after the events arrive; graph of a 10-process deadlock ≤ 50 ms |
| 31 | Top queries refresh, 50,000-entry plan cache (SQL Server) / full `pg_stat_statements` (PG) | `MonitorBench` fills the cache, then times incremental and full reads | incremental ≤ 300 ms SQL Server, ≤ 100 ms PG; full ≤ 1.5 s SQL Server; sidecar delta + top-100 ≤ 20 ms |
| 32 | Scheduler overhead | `MonitorBench`, every Phase B pane at default intervals, idle server | ≤ 1 % sidecar CPU |
| 11cold.sqlite, 15.sqlite, 9.sqlite, 10.sqlite, 5.sqlite, 20.sqlite, 23.sqlite | Phase D1 per-engine ids (SQLite) | `pnpm bench -- --sqlite` (or any engine run): temp-dir files with the grant injected by the harness; 11cold = a new tab's first execute (open, hardening, `SELECT 1`), 15 samples; 15 = interrupt of a recursive CTE; 9 / 10 on 600 tables × 15 columns, 150 views, 200 triggers | as #11b, #15, #9, #10 — first run 2026-10-31 (`2026-10-31-05-28-15-linux.json`): 1.9 ms, 1.1 ms, 47.2 ms, 23.3 ms. 5 / 20 / 23 (2026-10-31, `2026-10-31-15-19-41-linux.json`): 23.6 ms p95, 3.4 ms, 563 ms — #5 is tier 2 after `a.` at 60 places in a 10,000-line script of joins over the fixture (as #5), #20 as #20 on a 100-row keyed table, #23 the #23 CSV, median of 3; before the profiled fixes they read 179 ms (statements re-split per call) and 7,792 ms (multi-row INSERTs, `2026-10-31-15-12-53-linux.json`) |
| 11cold.duckdb, 9.duckdb, 10.duckdb, 15.duckdb, 23.duckdb, 5.duckdb, 20.duckdb | Phase D3 per-engine ids (DuckDB) | `pnpm bench -- --duckdb` (or any engine run): temp-dir files with the grant injected by the harness, each an empty file that becomes a new database; 11cold = a new tab's first execute (create, open, policy, `SELECT 1`), 15 samples; 9 / 10 on 600 tables × 15 columns, 150 views (10 = 10 views replaced); 15 = interrupt of `count(*)` over `range(1e11)`; 23 = the #23 CSV into a new table through the appender, median of 3 | as #11b, #9, #10, #15, #23 — 2026-10-31 (`2026-10-31-13-12-21-linux.json`): 81.3 ms, 54.5 ms, 71.2 ms, 1.8 ms, 788 ms (batched INSERTs: 24,090 ms, `2026-10-31-13-07-01-linux.json`). 5 / 20 as the SQLite ids (`2026-10-31-15-33-37-linux.json`): 57.7 ms p95 (264 ms before the USE / SET schema scan was kept per document), 4.5 ms |
| 11cold.mysql, 8.mysql, 15.mysql, 9.mysql, 10.mysql, 5.mysql, 20.mysql, 21.mysql, 22.mysql, 23.mysql, 24.mysql | Phase D2 per-engine ids (MySQL 8.4) | `pnpm bench -- --mysql` (or any engine run), the fixture's `mysql84` with TLS Required: 11cold = `SELECT 1` as a new profile's first execute (TCP, TLS, login, identity read), 15 samples; 8 = COM_INIT_DB switch there and back; 15 = KILL QUERY of `SELECT SLEEP(30)` after 200 ms; 9 / 10 on 600 tables × 15 columns, 150 views, 200 triggers (10 = 10 views replaced) | as #11b, #8, #15, #9, #10 — first run 2026-10-31 (`2026-10-31-08-55-37-linux.json`): 11.6 ms, 2.4 ms, 14.3 ms, 33.2 ms, 119 ms. 5 / 20 as the SQLite ids, 21 = the fixture database compared with itself on two sessions, 22 = 100k × 10 against a copy with 1,000 changed rows (sidecar RSS delta as #22), 23 = the #23 CSV, median of 3, 24 = find usages of `id` (every fixture view and trigger names it) + 5 tabs (`2026-10-31-15-50-45-linux.json`): 53.7 ms p95, 3.4 ms, 324 ms, 341 ms, **3,940 ms (over the 2 s target: the measured baseline the owner accepted, §16 "MySQL / MariaDB provider")**, 14.3 ms. 28 / 31 / 32 on MySQL (`MonitorBench`, the mysql84 service runs with `--max-connections=700`; `2026-10-31-16-35-38-monitor-linux.json`): 28 idle (503 sessions) server query 22.2 ms median / 25.5 p95, sidecar 0.20 / 0.23 ms, tick ≈ 141 KB, first snapshot 141 KB, lag p95 1 ms, CPU 0.27 %; active (507 sessions, churn of ≈ 960 connections/s inside the container plus a blocked UPDATE) 29.4 / 32.8 ms, 0.19 / 0.25 ms, CPU 0.35 %; 31 with the digest table full (9,999 of 10,000) — MySQL reads it whole on every refresh, so only full reads: 54.3 ms median / 89.1 p95, delta + top-100 6.8 / 17.2 ms (PostgreSQL's targets, §14 names none for MySQL); 32 = the idle 28 case, 0.27 % sidecar CPU. 29 is synthetic (no provider) and covers MySQL rows as they are; 30 does not apply (MySQL's deadlock history is degraded with its reason) |
| 11b.oracle | Phase D4 per-engine id (Oracle Free 23.26) | `pnpm bench -- --oracle` (or any engine run), the fixture's `oracle` service over plain TCP (its TCPS certificate is self-signed): each sample a new profile, so a new physical connection (TCP, login, the product and identity reads every open does, §6 rule 7), then `SELECT 1 FROM dual` to its first batch frame; 15 samples, median. Fetch sizes (`OracleProvider.FetchSizeBytes` / `InitialLobFetchSize`) were chosen on the same fixture, 3 runs each: 200,000 rows × 5 columns read in 422–674 ms at the driver's 128 KB `FetchSize`, 223–245 ms at 512 KB, 176–192 ms at 1 MB (chosen), 153–166 ms at 4 MB; 5,000 × 200-character CLOBs read whole with `GetString` in 3.5–3.8 s at `InitialLOBFetchSize` 0, 44–63 ms at 4 KB (chosen), 169–195 ms at 32 KB; read in chunks up to their length as the provider does, 80–90 ms at 4 KB | as #11b — first run 2026-11-10 (`2026-11-10-09-40-13-windows.json`, i5-1335U, Docker Desktop): 43.4 ms. D4 S13 release gate, three runs (`2026-11-12-09-44-34`, `09-48-56`, `09-51-39-windows.json`, i5-1335U, Docker Desktop, same code): 53.3 / 62.8 / 63.3 ms |
| 9.oracle, 10.oracle | Phase D4 per-engine ids (Oracle Free 23.26) | `pnpm bench -- --oracle`: the MySQL shape (600 tables × 15 columns, 150 views, 200 triggers) made in the least-privileged user's own schema by one PL/SQL block and dropped at the end; 9 = `meta.snapshot` from SQLite, 5 samples; 10 = 10 views replaced, then `meta.refresh` → `meta.updated` fresh, 5 samples (each read through the `ALL_*` views). Profiled with `V$SQL` as `querithm_mon`: without `OracleMetadata.NoFeedback` every early run of the stamp query was re-optimized by statistics feedback, a hard parse each (8 executions, 8 loads, 20.8 s; settled child 1.2 s/run) — samples 5,377 / 4,287 / 4,868 / 2,116 / 898 ms; the details reads' literal id lists were new text each time (now bound, padded to 16 / 64 / 256 / 500) | as #9, #10 — 2026-11-10 (i5-1335U, Docker Desktop): 9 = 12.6–47.0 ms over five runs (no code on that path changed between them); 10 = 1,405 / 1,490 / 1,144 ms (`2026-11-10-10-19-53`, `10-20-48`, `10-23-11-windows.json`; first sample of each run 2.6–2.8 s, the statement's first hard parse). The same build with the hint blanked: 2,627 ms, fail (`2026-11-10-10-22-07-windows.json`). D4 S13, three runs (`2026-11-12-09-44-34`, `09-48-56`, `09-51-39-windows.json`, i5-1335U, Docker Desktop, same code): 9 = 8.6 / 10.2 / 9.1 ms; 10 = 1,645 / 2,407 / 1,225 ms — the second over its target (samples 1,680–3,413 ms), so 10.oracle sits near it on this fixture (§16 "Oracle bench baselines") |
| 3.oracle, 4.oracle | Phase D4 per-engine ids (D4 S06, Oracle editor) | `pnpm bench -- --oracle`: the dev bridge with the hidden engine exposed, a tab bound to the fixture's app user over TCP (its snapshot loaded), and a 12k-line PL/SQL package body (`bigPlsqlPackage`: cursor loops over joins, SELECT INTO, MERGE, `q'[…]'` literals, DBMS_OUTPUT, exception handlers, a closing `/`); 4 = `complete()` at 300 offsets on the oracle dialect (p95), 3 = an edit in the oracle-language model → its next frame, 200 samples (p95), measured as #3 / #4 | as #3 (≤ 16 ms), #4 (≤ 5 ms) — first run 2026-11-10 (`2026-11-10-11-29-18-windows.json`, i5-1335U): 3 = 9.4 ms, 4 = 3.9 ms. D4 S13, three runs (`2026-11-12-09-44-34`, `09-48-56`, `09-51-39-windows.json`, i5-1335U, Docker Desktop, same code): 3 = 3.6 / 3.5 / 5.1 ms, 4 = 1.1 / 2.0 / 2.7 ms |
| 5.oracle, 27.oracle | Phase D4 per-engine ids (D4 S09, Oracle tier 2) | `pnpm bench -- --oracle`, on the app user's snapshot of the #9.oracle schema (600 tables × 15 columns), `lang.complete` with the login's schema: 5 = after `a.` at 60 places in the #5 script of joins over `qb_t1 … qb_t600` (first 5 dropped, p95); 27 = 60 places in a 10,003-line PL/SQL package body (`bigPlsqlTier2`: cursor `FOR` loops, `SELECT … INTO`, `UPDATE` per procedure) after `(SELECT a.`, `WHERE x.`, `SET u.` (first 5 dropped, p95) | p95 ≤ 150 ms each (as #5, #27) — first runs 2026-11-11 (i5-1335U, Docker Desktop): 5 = 26.2 / 29.5 ms, 27 = 10.3 / 7.4 ms, 15 items per call (`2026-11-11-06-13-24`, `06-15-03-windows.json`). D4 S13, three runs (`2026-11-12-09-44-34`, `09-48-56`, `09-51-39-windows.json`, i5-1335U, Docker Desktop, same code): 5 = 51.9 / 36.4 / 39.4 ms, 27 = 7.1 / 9.0 / 14.2 ms |
| 20.oracle, 23.oracle | Phase D4 per-engine ids (D4 S10, Oracle grid edit and import) | `pnpm bench -- --oracle`, the app user over TCP: 20 = the #20 shape (100 staged cells of a 100-row keyed table, quoted lower-case names) → `data.previewPatch`, median after two warm-ups; 23 = the #23 CSV (100k × 10) into a new table, median of 3, the CREATE TABLE's catalog refresh awaited untimed first (on Oracle Free's two CPUs it otherwise shares the server with the load: samples 5.9–19.8 s) | as #20 / #23 — final run 2026-11-11 (`2026-11-11-08-06-04-windows.json`): 2.58 ms, 1,798 ms; earlier runs the same day on the same code measured 23.oracle at 2,189 and 3,222 ms (machine noise, also seen on 20.oracle 4.3 → 9.2 ms), so it sits near its target. Array binding chosen by measurement (§16 "Oracle import"). D4 S13, three runs (`2026-11-12-09-44-34`, `09-48-56`, `09-51-39-windows.json`, i5-1335U, Docker Desktop, same code): 20 = 2.0 / 3.1 / 2.4 ms, 23 = 1,609 / 1,512 / 1,225 ms |
| 21.oracle, 22.oracle, 24.oracle | Phase D4 per-engine ids (D4 S11, Oracle compare and find usages) | `pnpm bench -- --oracle`, the app user over TCP on the #9.oracle schema (600 tables × 15 columns, 150 views, 200 triggers): 21 = `schemaCompare.run` of the app user's schema with itself, both sides read in parallel on two sessions through the `ALL_*` views (median of 3 after a warm-up; every item must be identical); 22 = the #22 shape (100k × 10: NUMBER, VARCHAR2, NUMBER(10,2), NUMBER(1), DATE, TIMESTAMP(6), BINARY_DOUBLE) against a copy with 1,000 changed rows, `dataCompare.start` → final `dataCompare.progress` (median of 3), sidecar RSS delta; 24 = `refactor.findUsages` of `ID` in QB_T2 … QB_T8 (each read by a view) + 5 open tabs, definitions cached by a first call, median | as #21 / #22 / #24 — first run 2026-11-11 (`2026-11-11-09-58-13-windows.json`): 1,530 ms (1,021 objects; samples 1,398–1,754), 1,439 ms (RSS delta 11 MB; samples 1,299–1,681: one sample over the target, so 22.oracle sits near it), 17.4 ms (127 hits, 1 module past the pre-filter). D4 S13, three runs (`2026-11-12-09-44-34`, `09-48-56`, `09-51-39-windows.json`, i5-1335U, Docker Desktop, same code): 21 = 2,692 / 4,131 / 1,960 ms (samples 1,324–8,372 ms: over its target in two runs of three), 22 = 2,267 / 1,687 / 1,698 ms (over its target in every run; RSS delta 7–8 MB), 24 = 26.4 / 25.6 / 15.3 ms — 21 and 22 are measured baselines (§16 "Oracle bench baselines") |
| 15.oracle, 8.oracle | Phase D4 per-engine ids (D4 S13, Oracle cancel) | `pnpm bench -- --oracle`, the app user over TCP: 15 = `query.cancel` 200 ms into a running `SELECT COUNT(*)` over a 10^10-row cartesian of two `CONNECT BY LEVEL` row sources → `query.done(cancelled)`, median of 5 (OracleCommand.Cancel: a break on the command's own connection, ORA-01013, the connection reused by the next sample). Kept beside it in the result file: the same for a busy PL/SQL loop, and for `DBMS_SESSION.SLEEP(30)`, which notices a break only between its sleep intervals (§16 "Oracle cancel"). 8 = n/a: a connection reaches one service and schemas live inside it (§6 database-switching table) | 15 ≤ 500 ms (as #15) — D4 S13 (`2026-11-12-09-48-56`, `09-51-39-windows.json`, i5-1335U, Docker Desktop, same code): 11.5 / 9.5 ms; busy PL/SQL loop 13.5 ms; `DBMS_SESSION.SLEEP` 2,813 ms (every sample 2.81 s; the first run, which measured only that shape, 2,820 ms with two samples at 5.8 s) |
| 28.oracle, 31.oracle, 32.oracle | Phase D4 per-engine ids (D4 S12, Oracle activity monitor) | `QUERITHM_IT=1 QUERITHM_BENCH_MONITOR=1 dotnet test --filter M28_M31_M32_oracle` on the Oracle Free fixture, monitored as SYSTEM: 28 = the tick's server read (sessions, waits, metrics) and sidecar processing with **100 idle app-user sessions** — Oracle Free runs with PROCESSES = 200 and the instance holds about 90, so the #28 shape of 500 sessions cannot open (no active churn either); the tick's parts are timed alone as its profile; 31 = V$SQLSTATS read in full after 20,000 distinct statements were parsed (Oracle Free's shared pool keeps about 1,000 of them), plus the tracker's delta and top 100; 32 = the test process's CPU over 60 s, every pane at 2 s | 28: server ≤ 100 ms (p95), sidecar ≤ 10 ms, payload ≤ 512 KB, lag ≤ 200 ms; 31: full read ≤ 1.5 s (SQL Server's full-read target: Oracle has no incremental cutoff), delta + top 100 ≤ 20 ms; 32: ≤ 1 % CPU. Measured 2026-11-12 (`bench/results/2026-11-12-07-18-59`, `07-20-43-monitor-windows.json`): 28 server 47.8 / 57.5 ms median, 64.9 / 71.5 ms p95 (parts: sessions 33–35 ms, metrics 8 ms, waits 5 ms), sidecar 0.2 ms, payload 44 KB, lag 16 ms; 31 full read 26 ms over 1,019 entries, delta 0.7 ms; 32 0.23 / 0.35 % |
| 27 | Tier-2 completion latency, PostgreSQL, 10k-line PL/pgSQL function | `lang.complete` roundtrip at 60 positions in the function (record fields, temp-table and CTE columns, variables), first 5 dropped | p95 ≤ 150 ms |
| 33 | Object Explorer on a synthetic database of 25,000 objects (20,000 tables in one schema, 2,000 views, 3,000 procedures) | `pnpm bench` metrics `33expand` / `33scroll` / `33patch` / `33search` / `33group` (`window.__bench.explorerTree`, the mounted tree in the built webview): expand the 20,000-table folder → next frame; 240 scroll steps of 37 px, one per frame (as #12); a metadata patch to another database while the folder is open; a search keystroke (pure match + group + sort, warm; the cold first call reported); Group by schema → next frame | expand ≤ 50 ms; scroll p95 ≤ refresh + 1.5 ms with ≤ 1 tree render per 16 rows; patch ≤ 33 ms; search p95 ≤ 16 ms; group ≤ 50 ms |
| 35 | Results panel chrome while rows stream | `useThrottledVersion.test.tsx` (1,000 batch notifications over ~100 ms) and `BottomPanel.test.tsx` (100 notifications): renders of the ledger / badges / footer, Vitest with fake timers | ≤ 1 chrome render per 250 ms of streaming (≤ 3 for the 1,000-batch burst), the last state always shown |
| 36 | Server-message flood: one run of 100,000 PRINT (SQL Server) / RAISE NOTICE (PostgreSQL) messages (M13) | `pnpm bench` engine metrics `36` (execute → `query.done`, median of 3, slower engine, server time included) and `36notify` (notifications the sidecar sent for one run, the most of either engine); UI metric `36frames` (`window.__bench.messageFlood`: the run in the fixture tab with Messages open, frames longer than 32 ms until it ends) | `36` ≤ 5 s; `36notify` ≤ 300 (one per message before M13); `36frames` 0 (2026-11-03: 19 of 195 frames over 32 ms, worst 50 ms, while each `query.messages` batch re-listed the whole log and formatted the time of every shown line again — 13 ms of main thread per batch in a Chrome trace, plus 22–30 ms GC callbacks freeing the per-call ICU formatters; the log is now extended per batch and lines already shown are not rendered again — 2.3 ms per batch, 0 of 202 frames, worst 16.8 ms) |
| 34 | Chart a 1M-row result: line with two series | `pnpm bench` metrics `34` / `34frames` (`window.__bench.chartToggle`): a 1M × 40 synthetic result fully in a tab, then Grid → Chart as `CreatedAt5` × `Qty1`, `Amount3`; one warm-up toggle, 3 measured: toggle → the computed chart painted (median), and every frame interval meanwhile | first paint ≤ 500 ms; 0 frames > 32 ms (aggregation and down-sampling in the worker) |
| 37 | Results layouts: a run of 500 result sets (20 rows × 10 columns each) in one tab | `pnpm bench` metrics `37switch` / `37frames` / `37mounted` / `37memory` (`window.__bench.resultLayouts`): Tabs → Stacked painted (median of 3 after one warm-up), the stack scrolled top to bottom 400 px per frame (every frame interval, the most mounted grids at any frame), JS heap in Stacked minus Tabs; `resultLayout.test.ts` and `ResultsPanel.layouts.test.tsx` check the mount cap, the collapse after 20 and the fit heights | switch ≤ 100 ms; 0 frames > 32 ms; ≤ 8 grids mounted; ≤ +60 MB. Measured 2026-11-14 in headless Chrome against the dev bridge (synthetic rows, no fixture): 87.5 ms, 0 of 37 frames (p95 16.8 ms at 60 Hz), 4 grids, +12.5 MB; before the profile-led fixes (a number formatter per call, a forced layout of every pane, every pane re-rendering on each visibility change, several grids mounting in one frame) 206 ms, 21 of 37 frames, 7 grids, +33 MB. WebKitGTK not measured yet |
| 38 | Semantic SQL colors (CTE names, schema prefixes) for the visible range of the 12k-line procedure | Vitest `perf.test.ts` (`bigScript()`, warm token cache, 60-line viewport, 200 calls after one cold call); the provider's whole path (`model.getValue()`, offsets, `semanticSpans`, encoding) in `semanticProviderPerf.test.ts`, on Monaco's own piece-tree text buffer, as a file just opened (one piece) and as an edited one (5,000 pieces) | Target: warm p95 ≤ 4 ms, first call ≤ 30 ms. Measured 2026-11-24: p50 0.075 ms, p95 0.24–0.37 ms, first call 2.1–3.3 ms. The provider's whole path, 2026-11-25 (3 runs): one piece p50 0.10–0.12 ms, p95 0.34–0.50 ms; 5,000 pieces p50 0.35–0.42 ms, p95 1.2–1.7 ms (`getValue()` joins the pieces into a new string, which the token cache then compares in full). A per-version text cache measured p95 0.24–0.33 ms on the edited buffer but was not added: the path is inside the target without it, and it is off the keystroke path (Monaco asks on its debounced viewport pass). One ~5,000-line statement, where the work cannot be narrowed to the statements in view (one-off run, same method): T-SQL `WITH` of 500 CTEs p95 2.2 ms (first 15 ms), `INSERT … VALUES` of 5,000 rows p95 1.3 ms (first 7 ms), PostgreSQL function with a 5,000-line `$$` body p95 0.4 ms (first 20 ms) |
| 39 | App Theme stylesheet built at start (7 generated blocks); App Theme switch with 30 tabs open | Stylesheet: Vitest `appThemes.test.ts`, 50 runs after a warm-up. Switch: `pnpm bench` UI metric `39switch` (`window.__bench.themeSwitch30`): with 30 tabs open and the 12k-line procedure of #3 in front, what a theme card does (`set({ theme, darkTheme \| lightTheme })`) → the frame showing it rendered (a task posted from that frame's rAF), all nine themes in turn, one warm-up round, 27 samples; also with a one-line tab in front | Stylesheet: p95 ≤ 5 ms; cold start (#1) unchanged. Switch: p95 ≤ 50 ms. Measured 2026-11-24 on Windows, headless Chrome against the dev bridge, tabs without a connection (the fixture was not up): p95 31–36 ms in 5 of 6 runs of 27, one run 54 ms (worst sample 61 ms), median 29–31 ms; one-line tab in front p95 22–24 ms (one run 40.5 ms). Re-run on the final build of the change (3 runs, #7b 38 ms in that session against 20–27 ms in the quiet ones): median 28.9–30.6 ms, p95 33.7–45 ms; one-line tab median 23.7–27.2 ms, p95 29.8–63.4 ms. Runs right after a build measured 91–98 ms with #7b doubled (20 → 39 ms) in the same session: a busy machine. Profile (Chrome CPU profile + trace, one run): about two thirds is Monaco's own work after a colour-map change (`setColorMap` marks every language changed: the shown model is re-tokenized, mostly in the background, its bracket pairs re-parsed and its lines re-rendered), and about 20 ms is the document's style recalculation, forced by `applyMonacoTheme` reading `--q-*` with `getComputedStyle`. WebKitGTK not measured yet |
| 40 | Results grid fit-to-data widths: the first batch of a 120-column result (60 Utf8, 60 Int32) | The sizing loop of `updateAutoWidths` (200 rows × 120 columns of `textPhysical`, then `fitWidth`), 30 runs in Vitest (Node, a throwaway timing test, not committed) | ≤ 16 ms once per result set and view, at first-batch time (none on scroll). Measured 2026-11-30 on Windows: median 3.18 ms, min 2.72 ms, max 6.05 ms (the text sample; measured before number columns were read in full). **Number scan per batch** (every row, `ArrowResultSet.numberWidth`, at batch time): a 10,000-row × 30-number-column batch, 30 runs after 5 warm-up in a throwaway Vitest timing test, Node 26.13, Windows dev laptop, two runs — mixed (10 Int32, 10 Decimal(18,2), 10 Float64): median 10.08 / 7.44 ms, min 5.79 / 6.34 ms, max 26.09 / 11.66 ms; all Int32: median 0.80 / 0.83 ms; all Decimal: median 3.49 / 2.69 ms; all Float64 (15–17 significant digits, the worst case: one `String(v)` per distinct value) read at once: median 18.19 / 25.30 ms, max 38.82 ms — over a frame, so **float columns are read in slices** (`runNumberScans`, one per animation frame: chunks of 1,024 rows, at most 16,384 rows, stopping once 4 ms have passed; the column grows once when its scan finishes, "###" covers it meanwhile). Sliced, same 10,000 × 30 Float64 batch, two runs on the same laptop under load from other work: **per slice** median 3.06 / 3.08 ms, p95 4.20 / 4.28 ms, min 0.12 / 0.30 ms, max 9.38 / 7.46 ms (the max is a rare outlier, over the 4 ms budget, not explained by the chunk size); **total per batch** median 56.43 / 58.50 ms, min 43.43 / 37.77 ms, max 86.71 / 95.94 ms over 18–24 frames. Not yet in `pnpm bench` on its own (#11, execute → first batch painted, covers it end to end) |

**Last verified per OS** (`bench/results/`; engine metrics drive the sidecar, UI metrics run the built
webview in headless Chrome through the dev bridge):

- **Linux** — 2026-10-24 (`2026-10-24-15-34-41-linux.json`, Ryzen 7 4700U): all 23 recorded metrics (1–24) within
  target; WebKitGTK gate resolved (§16). Metric 27 has no Linux run yet, and the
  WebKitGTK gate (metrics 3, 4, 12 with `WEBKIT_DISABLE_COMPOSITING_MODE` set and unset) was not re-run
  in Phase A. 2026-10-29 (`2026-10-29-20-01-20-linux.json`, headless Chrome, after the Explorer redesign): every
  recorded metric within target, none regressed; metric 27 75 ms p95; metric 33 first run — expand 25.4 ms, scroll
  p95 16.7 ms at a 16.7 ms refresh (0 long frames, 23 tree renders in 240 steps), patch 18.1 ms, search p95 14.4 ms
  (one sample; the other eleven 1.7–3.9 ms, cold call 7.2 ms), group by schema 16.7 ms (in the same dev-build profile the
  grouping took 1,116 ms before the redesign and 16.5 ms after). The WebKitGTK gate was not re-run.
  2026-10-31 (`2026-10-31-03-47-09-linux.json`, headless Chrome, Phase C): every metric within target; metric 34 first
  paint 465 ms (median of 3), 0 frames > 32 ms. The run before it (`2026-10-31-03-44-20-linux.json`, a video playing
  and a compiler running on the machine) read #4 5.3 ms and #9 48.5 ms; the re-run read 4.6 ms and 34.4 ms. #24 read
  92.7 ms (+27 % over a low 73.2 ms in the run before; 85–95 ms is its usual range here, Phase B notes) — find usages
  is untouched by Phase C. The WebKitGTK gate was not re-run.
  2026-10-31 (`2026-10-31-16-17-53-linux.json`, a quiet machine after a reboot, Phase D fourth pass): every metric within
  target except 23.mysql (§16 measured baseline); #4 4.2 ms, #34 470.8 ms and #14 0 frames, which missed under load in the
  second pass, pass again. The flagged #11, #24 and #9.sqlite regressions and then #9 read 183.6 ms, 85.3 ms, 52.1 ms and
  57.5 ms on re-runs of the same code (`2026-10-31-16-23-34`, `-16-23-49`, `-16-25-14`), within each metric's range here.
- **Windows** — 2026-10-27 (`2026-10-27-05-45-28-windows.json`, i5-1135G7, Docker Desktop): metrics 3,
  5, 6, 8, 9 (19 ms), 10 (25 ms), 12, 13, 14, 15, 18, 19, 20, 21, 24 and 27 (22 ms p95) within target;
  **over target: 1 (1,964 ms), 4 (12.3 ms), 7 (84.7 ms), 11 (753 ms), 22 (2,518 ms), 23 (2,903 ms)** — open.
  The paths behind them were not changed in Phase A, and work that touches no server or UI framework is
  about 2× slower on this machine than on the Linux one (the in-process 1M × 40 synthetic stream 6.2 s
  vs 3.3 s; metric 4 times the pure tier-1 `complete()` function), so they still need a profile on
  Windows before any change. Native WebView2 (the shipped app, `--app`) was not measured.

Additional editor-review probe: `node scripts/bench/editor-review.mjs <output-directory>` writes
CPU-profile evidence and cold/warm cursor-pair timings for the same `bigProc('mssql')` fixture.
Warm cursor-pair lookup target: p95 ≤ 5 ms over 200 samples after one cold call; report cold
cost separately. Cursor decorations wait 75 ms after the last cursor event; the complete typing
path must still pass metric 3. This Node probe does not replace native-webview measurements.

Harness: `scripts/bench/run.ts` drives the app through a Tauri test hook (`QUERITHM_BENCH=1`
exposes `window.__bench`; `?bench` only in the browser under the dev bridge) and the sidecar through its RPC (`bench.*`
exists only in a sidecar launched with `QUERITHM_BENCH=1`, L10); results go to
`bench/results/<date>-<os>.json` and are compared with the previous run; a regression over 20 %
fails. Linux gate: metrics 3, 4, 12 are run under WebKitGTK with
`WEBKIT_DISABLE_COMPOSITING_MODE` unset and set.

## 15. Build milestones and rules for the coding agent

Rules: (1) read §2, §4, §5, §13 before writing code; (2) no library outside the §2 table without
adding a row; (3) no SQL, parser or driver code in Rust, no window/file-dialog/keyring code in
.NET; (4) rows cross IPC only as Arrow frames; (5) every RPC method gets a C# DTO, regenerate
`contract.ts`, never edit it by hand; (6) query-text features are built on tokens or the ScriptDom
AST, never regex over raw text; (7) server-capability features check at runtime and degrade with
a visible reason; (8) tests first for §13; (9) keep startup lazy; (10) when stuck between two
designs, choose the one that keeps `src-tauri` smaller.

1. **Scaffold and IPC.** Repo layout, Tauri window with Dockview, one Monaco tab, stub sidecar
   answering `system.ping`, a hard-coded 1M-row Arrow result streamed into Glide, sidecar
   lifecycle with orphan prevention, `pnpm dev`/`pnpm build`, bench metrics 1, 2, 11, 12, 13, 16.
2. **Profiles and sessions.** Profile CRUD, keyring secrets, connection test, groups and
   environments; Session/Pool/Execution for SQL Server; execute, cancel, tx, changeDatabase,
   messages, multiple result sets, GO splitting; grid copy/sort/filter/CSV/row-limit footer;
   status bar and tab header. Metrics 7, 8, 14, 15.
3. **Metadata and tier-1 completion.** SQLite schema and MetadataRefresher; explorer with lazy
   levels and search; tier-1 scanner and completion tested against 60 snippets; hover and
   go-to-definition. Metrics 4, 9, 10.
4. **Tier-2 intelligence and procedures.** ScriptDom complete/diagnostics/signature/format,
   folding, destructive classifier, temp-table and CTE resolution; procedure
   open/apply/compare/execute and dependencies behind `IObjectScripter`; script autosave/restore.
   Metrics 3, 5, 6.
5. **Plans, statistics and Trace.** SQL Server estimated/actual plans in React Flow; STATISTICS
   IO/TIME table; XEvents Trace with timeline and line highlighting; permission checks.
6. **PostgreSQL provider.** Same interfaces: pooled-per-database sessions, cancel, notices,
   metadata, EXPLAIN plans, tier-1 pg dialect, pldebugger adapter with the engine-neutral debug UI.
7. **Hardening and release.** Security tests, log scrubber, updater, signed installers, CI bench,
   THIRD-PARTY-NOTICES, Linux WebKitGTK gate resolved.
8. **Depth.** History with FTS search, parameterized run dialog, Excel export, FK-aware join
   snippets, PL/pgSQL tier 2, more providers (MySQL first).

**Definition of done:** milestones 1–7 complete, all 17 metrics within target on Windows and
Linux, and a real 10,000-line production stored procedure edited, applied and traced end to end
without a UI stall.

## 16. Deviations from the original spec

| Item | Original | Here | Reason |
|---|---|---|---|
| Name | SqlForge / `sqlforge` | Querithm / `querithm` | Product name chosen by the owner |
| Loading feedback (2026-11-06) | Run timing only in the status bar | Results waiting state also shows elapsed seconds; shared spinners appear after 180 ms, busy buttons reserve their width, and imports show indeterminate progress when no total is known | Owner requested loading feedback across startup, execution, import, ERD and cell values, and quieter tab entry; reduced motion keeps status text and disables spinning, travel and width transitions |
| Tab layout setting (2026-11-19) | Strip redesign D18: every editor tab is two lines (name; engine · database · server), 40 px; untitled tabs read `SQLQuery5` and D24 names them at the first run | Untitled tabs read `Query5` everywhere (strip, Ctrl+P, dialogs, announcements, tooltip): display only, through `tabTitleText`; the stored title stays `SQLQuery5.sql` (D24, workspaces and `isUntitledTitle` unchanged). Settings › Tabs › "Tab layout" (`tabLayout`), four choices. **Single line** (default): one 32 px line, `Query5 • Sales`: the name, a 4 px muted dot (the 8 px "modified" dot stays in the close slot), then the database (in its environment colour); the engine mark and the server move to the tooltip. Neither the name nor the database gives way when the strip fills: the tab's minimum covers the whole line (`useFullDatabase` measures it) and the strip scrolls; only a name past 180 px is cut, in the middle. No room is kept for ×: it shows over the line's end on hover or focus only (the active tab included), except on a modified, pinned or renamed tab, which keeps the slot. **Numbered**: the same line, but D24 never names an untitled tab, so tabs stay `Query1`, `Query2` (the "Name untitled tabs" switch is shown disabled with the reason). **Two lines**: D18 unchanged. **Guard rail**: two lines with a solid PRD chip on Prod, an outlined STG chip on Staging and an outlined destructive verb, so neither relies on colour alone. Every layout but Two lines puts the TX pill after the name. The strip height is `--q-strip-h` (root `data-tab-layout`), which the Object Explorer's header also uses, so their borders line up. Ctrl+P and Ctrl+Tab keep their two-line rows | Owner request after a 10-designer panel and a mockup: users choose the density they want; one line fits more tabs; "SQLQuery" was noise. Tests: `QueryTab.test` "tab layouts", `ToolTab.test`, `tabTitle.test`, `tabStyle.test` (chip contrast, strip height, spacing), `actions.test` (Numbered skips D24), `misc.test` (sanitising) |
| Prod confirmations setting (2026-11-18, upgraded 2026-11-27) | §13 rule 7: every Prod target asks for the first run, destructive statements and Querithm-generated writes, always | Settings › Query execution › "Production confirmations" (`Strict` / `Risky only` / `Off`, default `Risky only`), with a live checklist showing what the chosen level confirms and a `Safety settings…` shortcut in the guard dialog. **Risky only** (default) runs non-destructive reads (`SELECT`) on Prod without a first-run modal while still enforcing `Destructive` (AST/scanner destructive SQL and unparsed scripts) and `ProdWrite` (grid edits and imports). **Strict** also requires the per-database `ProdFirstRun` confirmation (shown in calm amber warning styling rather than red danger styling). **Off** runs without confirmations while hard refusals (file and configuration policy) still hold. Both `QueryGuard.Check` and `QueryGuard.Tool` evaluate destructive findings first so a destructive first run or destructive grid edit asks once (`Destructive` carrying both the write summary and delete findings) instead of two back-to-back modals. The sidecar owns and enforces `store.db` key `guard.prodConfirmations` (`"strict"`, `"risky"`, `"off"`; legacy `true`/`false` migrate to `"strict"`/`"off"`; missing defaults to `Risky`; any unrecognised or unreadable stored value fails closed to `Strict`). The webview never writes it into `ui.settings`. The monitor's kill confirm (`KillGuard`) is not covered | Owner request: the binary on/off switch confused users — turning it off sacrificed `DROP`/`DELETE` protection, while leaving it on nagged on routine `SELECT` queries and stacked back-to-back modals. Three clear levels with a live checklist give zero-friction reads by default while preserving full sidecar-enforced destructive/write safety and a 1-click `Strict` option. Tests: `Security/ProdConfirmationsSettingTests`, `SettingsDialog.test`, `Dialogs.test`, `misc.test` |
| Sidecar spawn | tauri-plugin-shell | `std::process` from Rust (no shell plugin, no `shell:*` capability) | Needs the raw child handle for the Job Object and main-thread spawn for PDEATHSIG; smaller capability surface (§15 rule 10) |
| Package pins | SqlClient 5.2+, ScriptDom 161+, SMO 170+ | 6.1.x, 180.x, 181.x | Current releases satisfying the original minimums |
| Data-plane payload | Arrow stream | each `0x01`/`0x02` payload is a self-contained Arrow IPC stream | Frames decode independently; schema bytes are negligible |
| Explorer source | SQLite per expand | the webview's in-memory `SchemaSnapshot` (already loaded for tier 1) per expand; `meta.objectDetails` for keys/indexes | Same data, no extra roundtrip |
| `query.cell` | server-side cursor | full values of truncated cells kept in a bounded per-execution side buffer (64 MB) | Equivalent behaviour without holding a server cursor open |
| `nvarchar(max)` encoding | LargeUtf8 | Utf8 (still truncated at 1 MB with `<col>__truncated`) | Apache.Arrow C# 18 had no LargeUtf8 builder (23 has one; Utf8 is kept): batches are ≤ 4 MB so 32-bit offsets suffice, and the wire format stays what the webview reader decodes today |
| PostgreSQL execution | one Npgsql command per script | one statement per batch, stop at the first error | Npgsql reports error positions per statement; later statements in a failed transaction cannot run anyway |
| PostgreSQL tx state | `NpgsqlConnection` status | `SAVEPOINT` probe after each execution | Npgsql exposes no public transaction status; the probe is exact (25P01 outside a block) |
| Diagnostics on large texts | one ScriptDom parse | statement chunks parsed in parallel and cached by text (`ChunkedDiagnostics`) | A full ScriptDom parse of the 12k-line fixture costs 200–400 ms; chunks meet metric 6 (≈45 ms, ≈10 ms after an edit) |
| Tier-2 completion | full-document parse | statement-at-cursor parse with repairs + cached declarations | Same reason; metric 5 ≈ 11–35 ms p95 |
| Frame-time metrics (3, 7, 12) | "≤ 16 ms" | measured as work inside the frame (3, 7) and "no frame longer than one refresh" (12) | rAF intervals cannot go below one refresh (16.7 ms at 60 Hz) |
| Metric 2 (idle RSS ≤ 180 MB) | target | **measured baseline, Linux/WebKitGTK release build: ≈ 590 MB RSS / ≈ 380 MB PSS** (web process ≈ 310 MB, UI process ≈ 180 MB, sidecar ≈ 70 MB) | WebKitGTK's own processes exceed the target before the app loads; §14 replaces initial targets with measured baselines |
| Linux WebKitGTK gate (§14) | open | **resolved: keep compositing on, full decorations** — typing 7 ms, tier-1 1 ms, scroll within one refresh under WebKitGTK 2.52 | Disabling compositing removes vsync-locked rendering and made typing slower |
| Updater (§13 rule 10) | Tauri updater | `tauri-plugin-updater`, driven from Rust (`src-tauri/src/updater.rs`). The app asks `releases/latest/download/latest.json` of the public releases repo 10 s after start and every 6 h (Settings → About → "Check for updates automatically", on by default; "Check for updates" checks now and reports in place, with the time of the last answer). A newer release shows **Update** right of Settings; one click downloads and verifies the package, saves every tab, stops the sidecar, installs and relaunches. Windows installs passively (NSIS or MSI, whichever is installed); macOS replaces the `.app`; Linux updates AppImage, `.deb` and `.rpm` (the package manager asks for the administrator password). Offline or failed checks are silent; failed downloads/installs keep the current version running and restart the sidecar. Optional release notes: `docs/release-notes/<tag>.md` (plain text in the dialog, and on the release page) | The only network-capable plugin, an exception to offline-first: it never sends user data (a GET of a static manifest and the package), the webview gets no network permission, and it can be turned off |
| Release hosting | — | installers are not published from the code repo (private apart from short public windows); `release.yml` publishes the installers (stable names, `SHA256SUMS.txt`) as a Release of the public `dev-taosif-net/querithm-releases` repo, whose GitHub Pages site is the download page | Private-repo Release assets cannot be downloaded publicly; the cross-repo token (`RELEASES_REPO_TOKEN`) is a fine-grained PAT limited to that one repo |
| Startup warm-up | — | ScriptDom/completion JIT warm-up on the first `session.open` of each engine, for that engine only, once; the warm-up document (`__warmup`) is forgotten afterwards (memory audit 2026-11-27 H3: the first session of any engine warmed all six, including ScriptDom for a SQLite-only user, and the warm-up document stayed cached) | Keeps startup lazy (§15 rule 9) while removing the ~0.5 s first-completion stall |
| GC conserve memory (2026-11-29, memory audit 2026-11-27 C1) | .NET defaults (workstation, concurrent GC, `ConserveMemory` 0) | The Host sets `System.GC.ConserveMemory` = 7 (`RuntimeHostConfigurationOption` in `Querithm.Host.csproj`; runtimeconfig takes decimal, the `DOTNET_GCConserveMemory` variable hex): the GC compacts the large object heap once fragmentation passes that level and returns the memory | The audit measured the sidecar on Linux keeping 1,094.5 MiB after a large result closed with the default, and about 80 % less with `DOTNET_GCConserveMemory=9` (audit §2.3). 7 is the audit's recommendation, not measured itself; Windows (private bytes) is not measured yet — re-measure against §14 #5/#11 before tuning. `MemoryAuditLanguageTests` checks the built runtimeconfig |
| Language cache bounds (2026-11-29, memory audit 2026-11-27 C2, M6, N-S1 … N-S4) | §9 M12: each per-document language cache is bounded by a count of documents | T-SQL: an edit drops the previous version's tree from the text cache unless another document holds it; parses without a document (a run, `lang.classify`, `lang.format`) keep only the 2 newest; folding a text past the chunked-diagnostics size keeps its whole-document tree only among those 2 docId-less parses (not for the document), so running the same text right after still reuses it; the chunk cache is keyed by SHA-256 of the chunk (not its text), builds a chunk's wrapped text only on a miss, and lang.forget or an edit releases chunks no other document uses; the statement-parse cache empties with the last T-SQL document and drops stale entries on every forget. T-SQL `DocModel`, `PgDocument` and `DocumentScan` also keep at most 8 Mi characters of text in all (`CacheBudget`), largest others first, never the current document. Diagnostics and folding still running when their document is forgotten forget it again at their end | A count alone let large documents add up to hundreds of MB (audit: 276.8 MiB measured in `PgDocument`); trees of versions and runs no tab showed stayed until the LRU reached them. Not measured after the change; the dialect services take no cancellation token for diagnostics and folding, so these still run to their end (CPU only, bounded by the 16M-character document limit) |
| Completion tier label (§9) | status bar labels the IntelliSense tier | no label (`session.capabilities` still reports `tier1+tier2` for both engines) | Removed at the owner's request; the status bar keeps the §12 contents (server, database, TX, timer, rows, sidecar health) |
| Environments | Dev / Staging / Prod | Local / Dev / Test / Staging / Prod (enum values appended; stored as text) | Matches the usual promotion path; only Prod adds guards (§6) |
| Execution watchdog (§13 rule 9) | closes executions idle 10 min | idle executions give back their truncated-cell buffer after 10 min and are closed after 12 h; the small per-result edit record stays | Grid edits must still resolve their table after a coffee break; the memory that matters (cells) is still freed |
| Prod guard for generated writes (§6) | first execution per launch | grid patches (and later imports, syncs) ask every time (`GuardReason.ProdWrite`); deletes also need the destructive confirm | A generated write is not a statement the user typed and re-read |
| Unknown stored values (Phase D0a) | — | a profile whose stored engine, sign-in or location this build cannot read (a newer build wrote it), or whose engine has no provider, is listed with `unsupported` and never opened, tested or overwritten; a snippet of an unknown dialect is not offered (it stays in the table). Enum text is parsed strictly (names only; no numbers or flag lists) | The old fallbacks read such a profile as a SQL Server login and such a snippet as T-SQL |
| Provider features (Phase D0a) | every provider implements every interface member | `IDbProvider.FeatureRefusal(Feature)` declares what a provider does not implement (with the reason); the mandatory members (`Metadata`, `Plans`, `Scripter`, `DataEdit`, `Import`) stay non-null and are guarded by these flags rather than made nullable. `session.capabilities` carries the flags and every RPC refuses with the same reason (`FeatureGuard`) | Nullable members would put a null check at every call site; one flag per feature keeps the refusal reason in one place and lets the UI disable the action with it |
| Transaction control (Phase D0b) | provider SQL strings for `tx.*`, a second set in the edit dialect, ADO.NET transactions in compare reads and loaders, literal BEGIN/ROLLBACK in PostgreSQL plans | one `ITransactionControl` per provider (SQL text for SQL Server and PostgreSQL, whose drivers follow transactions begun in SQL); SQL Server's commit is the strict `COMMIT TRANSACTION` (was `IF @@TRANCOUNT > 0 COMMIT`); the native `SqlBulkCopy` loader keeps its own `SqlTransaction` inside the provider (it cannot join a transaction begun in T-SQL) and is the only driver-level transaction; every pool return outside an execution reads the transaction state and discards a connection left in one (on PostgreSQL the existing exact `SAVEPOINT` probe, which logs an error line on the server outside a transaction) | Three wordings of the same control disagreed (`COMMIT TRANSACTION` vs the guarded form) and helper borrows could pool a connection inside a transaction; the guarded commit reported a transaction the server had already rolled back as committed |
| Database-file grants (Phase D0c) | user-picked files are read-only; the sidecar never writes into the user's folders | a durable grant registry in the shell (`src-tauri/src/grants.rs`, `<app config dir>/grants.json`, std + serde only, file 0600 on Unix) next to the one-time import tokens (`files.rs`, unchanged); writable only after the shell's own consent dialog; the sidecar re-checks the identity around every open (Unix: the runtime's `SystemNative_Stat`, its layout checked against `File.GetUnixFileMode` and the size, failing closed; Windows: `GetFileInformationByHandle`). The import reject log, saved snapshots and monitor exports rows still hold for every other kind of file. The SSH key path (picked in the webview) and the free-text CA path stay raw paths in Phase D | Smallest design that keeps database paths out of the webview: no crate, no new capability, and a registry the webview cannot write because no fs scope reaches the config folder (narrowing the `$DATA/querithm/**` scopes or an HMAC keyed in the vault were the alternatives) |
| Session-owned connections (Phase D0d) | every session borrows from the per-profile pool per execution | file and memory databases keep one connection per tab (`ConnectionLifetime.SessionOwned`) built on the session's pinned connection; helpers serialize on the session's execution lock; session-scoped metadata (in-memory database, temporary objects) lives in an in-memory store, and DDL inside the owner's transaction defers the shared refresh until the transaction ends. A data compare whose both sides are the same session-owned session is refused (both streams would need its one connection). An import refreshes and waits for the session's own view when its target is missing (it waited on the shared snapshot, which never holds an in-memory or temporary table); a table created inside the session's open transaction is read when the transaction ends, so such an import is refused with that reason ("Commit, then import") | A memory database exists on one connection only, and a pooled borrow would open an empty one; uncommitted schema read on the owner's connection must never be published to other tabs |
| Engine branches and identifier identity (Phase D0e) | SQL Server / else-PostgreSQL branches in Core; database names lowercased in pool and cache keys | per-engine facts are provider data (`IDbProvider.Traits`: name, default database/schema/port/sign-in, sign-ins, locations, `NameMatch`); engine-specific rules that remain are exhaustive tables that refuse an engine without rules (`RefactorService.RenameRules`, `MonitorRules`, `plan.parse`, the wait dictionary, `ProfileRules.EngineName` for display); built-in snippets stay tagged by dialect. Identity keys keep exact names — pools (PostgreSQL "Sales" and "sales" are two pools), schema caches, refresh jobs, the database checks of grid edits, compare and object scripting; a SQL Server session adopts the server's spelling of its database after the first switch, so later borrows match exactly. `NameMatch` is only for matching names the user gave (refactor targets, compare column pairs): SQL Server case-insensitive (its default collations), PostgreSQL exact. The store's `obj_name … COLLATE NOCASE` index serves the search box only | A new engine must not silently take SQL Server's or PostgreSQL's behaviour, and lowercased keys merged distinct PostgreSQL databases |
| SQLite provider (Phase D1) | — | shipped hidden (`QUERITHM_DEV_ENGINES=sqlite` or the `dev.engines` setting exposed it) until its feature matrix and release gates passed; visible to everyone since 0.2.0 (owner decision 2026-11-01, after the CI `release-smoke` job passed on win-x64, linux-x64, osx-x64 and osx-arm64). The flag stays in `Program.cs` (`behindFlag`, empty) for the next engine. Every connection is hardened before user SQL (foreign keys on and verified, `trusted_schema` off, defensive mode, extension loading off, `SQLITE_LIMIT_ATTACHED = 0`, `temp_store = MEMORY`, an authorizer denying ATTACH/DETACH, `load_extension` and file-changing pragmas); the classifier refuses the same statements before they run (`Classification.Refusal`, a hard error no confirmation lifts). Files open exactly in the grant's mode (`ReadOnly` / `ReadWrite`, never `ReadWriteCreate`); a read-only open of a WAL database may create the engine's own `-wal` / `-shm` beside the file and never changes the database file. Cancel is `sqlite3_interrupt` (SqliteCommand.Cancel does nothing); an interrupted write inside a transaction rolls it back and the tab is told. The lock-wait budget is fixed at 5 s (`EngineTraits.FixedCommandTimeoutS`): Microsoft.Data.Sqlite uses the command timeout only for SQLITE_BUSY retries and would retry forever at the profile's 0. Every result column is dynamic (D0f). **Dependencies**: from the stored SQL of views and triggers on tokens (identifiers in a table position, or elsewhere unless a call, a column after '.', or an alias after AS; names case-insensitive), and a trigger uses its table. **Grid editing** (second slice): values are written as text parameters and the column's affinity converts them, as for any SQLite INSERT/UPDATE; there is no row version, so a lost update is caught by comparing the original values of the changed columns with `IS` and reported as a conflict with nothing written; a key must be proven — a declared PRIMARY KEY whose columns may hold NULL (SQLite allows that outside rowid aliases and WITHOUT ROWID tables) is not reported as primary, so such a result is read-only with the reason; BLOB columns are locked (shown as hex); integer and text keys only (`ExactKey`); inserts read the generated key with `RETURNING`; result columns map to their table through `BaseTableName` / `BaseColumnName`, and a name that exists in both `main` and `temp` gives no origin (read-only). **Import**: `SqliteBulkLoader`, one prepared single-row INSERT reused for every row, inside import.run's transaction rules (Own: one transaction; inside the user's: under the service's savepoint; batches: a transaction committed every N rows) — the generic multi-row INSERT bound 2,000 named parameters per statement and SQLite looks each name up linearly, so 100k × 10 took 7.8 s (now 0.56 s, #23.sqlite); new tables typed by affinity (INTEGER / REAL / NUMERIC / TEXT, decimals over 15 digits as TEXT); a blank cell is NULL except in a text column; `id INTEGER PRIMARY KEY` is the rowid, an identity column, so the file's ids are loaded only with "Keep identity values", as on SQL Server; a column type is never altered in place (SQLite cannot), so no widening is offered. **Completion**: tier 2 and signature help are PostgreSQL's token-scoped engine under SQLite's rules (`SqliteCompletion`: SQLite tokens, trigger-aware statements, "x" / [x] / `x` quoting, keywords quoted on insert, default schema main, no named arguments); SQLite stores no routines, so signature help offers the bundled library's built-in functions, each checked against `pragma_function_list` / `pragma_module_list` (json_each / json_tree are in neither and are run instead). Schema/data compare, find usages and the monitor degrade with the provider's reason, which both `session.capabilities` and the refused RPC carry | The plan's D1 order: core execution, safety and metadata first, the write paths with their own transaction tests next |
| MySQL / MariaDB provider (Phase D2) | — | shipped hidden behind the dev setting until 0.2.0 (as SQLite, above). One provider, two products (`ProductInfo` from the server version). Connections set `AllowUserVariables=true` and always `AllowLoadLocalInfile=false` (profile extras never reach the driver string; with verified TLS MySqlConnector would open any file the server names); `LOAD DATA LOCAL` is refused by the classifier. Transaction state: MariaDB `@@in_transaction`, MySQL its ACTIVE transaction event in performance_schema where that event is recorded (performance_schema on, the transaction instrument and the events_transactions_current consumers enabled, the thread instrumented — probed once per connection, M9); without it a savepoint probe (with autocommit on, SAVEPOINT outside a transaction does nothing and RELEASE then fails with 1305), and unknown — so pinned — with autocommit off or when neither can be read; DDL commits implicitly (`TransactionTraits.DdlCommitsImplicitly`). Catalog markers are SHA-256 hashes the server computes over columns, indexes, foreign keys and triggers (UPDATE_TIME is not reliable; MySQL 9 removed MD5()); routine bodies come from SHOW CREATE on demand; `group_concat_max_len` is raised at connect so they are never truncated. Server warnings and notes reach the Messages tab once: MySqlConnector raises InfoMessage for statements without a result set, SHOW WARNINGS after each batch covers SELECTs, and what the driver already raised is left out of the second. Temporal, BIT and spatial values travel as text (zero dates stay `0000-00-00`); unsigned BIGINT and DECIMAL beyond 28 digits as exact text. **Grid editing** (second slice): result columns map to their table through the protocol's org_table / org_name (exact; one table under two aliases — a self-join — gives no origins); keys are the PRIMARY index or a NOT NULL unique index; values are parameters the server converts, except binary (the grid's `0x…` → bytes), BIT (a whole number) and booleans (`TINYINT(1)`, `true`/`false` accepted), and integer ranges (unsigned included), numbers, dates, datetimes and years are checked in the sidecar first so a bad value is an error before anything is written; no row version, so lost updates are caught by comparing the original values of the changed columns with `<=>` (text compares with the column's collation; float, TIME, JSON, spatial and binary over 64 bytes are not compared and never keys); row counts are rows matched (MySqlConnector `UseAffectedRows=false`), so an unchanged value is not a conflict; there is no RETURNING, so an insert is followed by a SELECT of the new row by its given key values or `LAST_INSERT_ID()` for the AUTO_INCREMENT column, and a key filled any other way is not returned rather than guessed; spatial columns are locked; `data.rowTokens` joins the keys as a UNION ALL (MariaDB has no column list on a derived table). **Import**: `MySqlInsertLoader`, multi-row INSERTs of up to 1,000 rows / about 4 MB with each value converted once for its column's parsed type (never `LOAD DATA LOCAL`), in import.run's transaction rules; the generic loader converted every value twice and parsed the type per value (4.97 s for #23.mysql, now 3.94 s). #23.mysql stays over its 2 s target as a measured baseline: the same 100k rows generated inside the server take 0.88 s and the client-side conversion about 1.1 s; a server-side prepared 1,000-row INSERT measured 2.6–2.8 s against 3.2–3.5 s in the same profile, not enough to take; the target needs `LOAD DATA LOCAL` from an in-memory stream, which stays off (§13): **owner decision (2026-10-31): 3.94 s is accepted as the measured baseline**; new tables are InnoDB, typed from the file (`tinyint(1)`, `decimal(p,s)` up to 65/30 else text, `datetime(n)`, `varchar(255)` / TEXT types by size, offsets kept as `varchar(64)`), a text key column becomes `varchar(768)`; a widening is suggested as `MODIFY COLUMN`, with a note that MODIFY restates the whole column. Sign-in: `caching_sha2_password` full authentication (empty server cache) needs TLS — MySqlConnector also sends the password to a loopback address in clear, as the plan allows, and refuses a plain non-loopback connection (tested against the container's own address); its message is said in Querithm's terms ("turn TLS on", why it looks intermittent), as is a MariaDB ed25519 / parsec account (the driver's plugin package is not shipped). SSH: through the bastion to each product, a dropped tunnel reopened on the next connection, a Unix-socket host refused for tunnels. **Activity monitor**: session identity is (connection id, performance_schema THREAD_ID) — a connection id is not reused until it wraps and the thread id exposes one that was; MySQL reads sessions with the running top-level statement (`events_statements_current`), the InnoDB transaction (`INNODB_TRX`), blocking from `data_lock_waits` (exact) and `metadata_locks` (approximate: any granted lock on the object, said so on the row), locks from `data_locks` + `metadata_locks`, waits from `events_waits_summary_global_by_event_name` (enabled instruments only), top queries from statement digests (rows examined in the logical-reads column; no CPU), metrics from SHOW GLOBAL STATUS (queries/s, buffer-pool hit ratio, running / connected threads, idle in transaction, InnoDB deadlocks where reported; no CPU). Cancel (KILL QUERY, needs the running statement's EVENT_ID) and terminate (KILL CONNECTION) re-check the identity in the same batch: the KILL is a prepared statement built on the server from the thread row that still matches — nothing from the request is spliced in — and "DO 0" when nothing matches. MariaDB (performance_schema off by default) reads `information_schema.PROCESSLIST` and `INNODB_LOCK_WAITS`; the server then hides the thread id, so a session key is the connection id with an empty instance (the contract's "server hides it" case: the monitor still tells its own sessions apart, since a connection id names one live connection) and kills — which need the instance to rule out a reused id — are refused with the reason; locks, waits and top queries are degraded with theirs. I/O and deadlock history are degraded (only the latest deadlock exists, in SHOW ENGINE INNODB STATUS). Actual plans run only for SELECT and TABLE statements (§11). Fixtures: MySQL 8.4.13, MySQL 9.7.4 and MariaDB 11.8.9 as one theory, plus MySQL 8.4.13 initialized with `lower_case_table_names=1` (names stored in lower case; a differently cased query still edits its table) next to the case-sensitive default where `Sales` / `sales` and `T` / `t` stay distinct identities. **Data compare**: text keys are ordered by their UTF-8 bytes (`CAST(CONVERT(x USING utf8mb4) AS BINARY)`: code-point order, no padding, no case or accent folding — the order the .NET merge uses, whatever the column's collation), CHAR as padded text, TIME / JSON / spatial never keys; a compared query must be one SELECT / TABLE / VALUES without INTO and runs in START TRANSACTION READ ONLY; the sync script is one START TRANSACTION … COMMIT, explicit AUTO_INCREMENT values are inserted as they are, generated columns are left out. **Schema compare**: a database is one schema (`ISchemaCompareDialect.DatabaseIsSchema`: two databases compare object by object without the user naming schemas); tables from information_schema (integer display widths dropped, defaults turned into SQL on both products — MySQL reports string defaults unquoted — with ON UPDATE kept on the default, collation only where it differs from the table's), every non-primary index (unique ones included) as its MySQL key-part definition (prefix lengths, DESC, functional parts), checks with NOT ENFORCED, FKs; views from information_schema.VIEWS (fully qualified — SHOW CREATE VIEW drops the view's own database), routines and triggers from SHOW CREATE with the DEFINER account removed and the name (and a trigger's table) qualified; dependencies from the names a definition mentions (MySQL records none). Column changes are one MODIFY COLUMN with the whole target definition (the script notes a COMMENT is not kept); constraints are dropped by kind (PRIMARY KEY, FOREIGN KEY, CONSTRAINT for checks); routines and triggers are dropped and created under a client DELIMITER, views CREATE OR REPLACE; routines cannot be renamed (refused with the reason). DDL commits implicitly, so the script and its header say it is not one transaction. Not compared, and listed: events, sequences (MariaDB), partitioning, table options and comments. **Find usages / rename**: `MySqlReferenceFinder` on tokens (FROM / JOIN / UPDATE / INSERT / REPLACE / TABLE with aliases, calls, a trigger's ON table and NEW / OLD columns); bare table names resolve in the definition's own database (a tab's: its database), table names compare exactly and column / routine names case-insensitively; inside a stored program a bare column may be a variable (possible), PREPARE … FROM marks dynamic SQL; no definition follows a rename by itself, so a table rename is RENAME TABLE plus every rewritten view, routine and trigger (routines and triggers dropped and created — `RenameRules.RecreateDropsFirst`), and a routine rename is refused with the reason; a new name that is a reserved word is backticked. **Dependencies**: no catalog records them, so every view / routine / trigger definition from information_schema is scanned with the reference finder (real references, not matching words), and a trigger uses its table. **Modify → Apply**: the editable definition of a view is CREATE OR REPLACE, of a routine or trigger DROP … IF EXISTS plus the CREATE under a DELIMITER. **Completion**: tier 2 and signature help (stored routines from the snapshot) are PostgreSQL's engine under MySQL's rules (`MySqlCompletion`: DELIMITER-aware statements, backticks — and "x" under ANSI_QUOTES —, reserved words quoted, the default schema is the database of the last `USE` before the cursor and that database's snapshot is read; no named arguments). `MySqlSplitter` lexes lazily from each statement start (it re-tokenized the rest of the text for every statement: a 10,000-statement script never finished in 10 minutes) | The plan's D2 order: connection, safety, execution and metadata first |
| DuckDB provider (Phase D3) | — | shipped hidden behind the dev setting (`QUERITHM_DEV_ENGINES=duckDb`) until 0.2.0 (as SQLite, above). A granted file (read-only unless writes were allowed) or a private in-memory database, one connection per tab, under the §13 rule 12 policy (instances by grant identity; settings locked; definitions audited at open). An **empty** granted file with writes allowed becomes a new database (DuckDB refuses a 0-byte file): a fresh database made under app data is written into the same file, so its identity still matches; read-only, it is refused with the reason. **Intelligence**: `DuckDbTokenizer` is `PgTokenizer` plus `$name` parameters (parity tests for `//`, `==`, `->`, `::`, struct / list literals, E'' strings, dollar quoting, nested comments); statements split on `;` only (DuckDB rejects two statements without one); tier-1 completion with DuckDB 1.5.6's reserved and type/function keywords; tier 2 and signature help are PostgreSQL's token-scoped engine under `PgCompletionRules` (names compare case-insensitively and keep their case, dollar-quoted text is a string, the default schema is the one the last `USE [catalog.]schema` / `SET schema | search_path` before the cursor chose; the PostgreSQL rules are unchanged). **Values**: the driver rounds DECIMAL beyond 28 digits and reports no precision, refuses INTERVAL with months, gives TIMETZ a date and fails on a NULL inside a list of numbers, so DECIMAL (exact, scale digits kept), HUGEINT, INTERVAL, TIMETZ, LIST / ARRAY / STRUCT / MAP travel as DuckDB-literal text (`[1, NULL]`, `{'a': 1}`, `{'k'=1}`; lists of numbers re-read as lists of nullable numbers); BLOB as Binary (the encoder now reads any Stream-typed column through GetStream); TIMESTAMP_NS at the driver's 100 ns ticks; UNION columns and infinite dates / timestamps fail the result with "cast it to VARCHAR" (the driver cannot read them). **Origins**: the driver reports no base columns, so they are predicted from tokens for `SELECT item, … FROM one_table [alias] [WHERE / ORDER BY / LIMIT]` and `FROM one_table` (items `*`, `alias.*`, columns with aliases; other items are columns without an origin); anything else stays read-only with the analyzer's reason. **Editing**: declared PRIMARY KEY only; values as VARCHAR parameters cast to the catalog type; no row version, original values compared typed (floats and nested types not compared, never keys; nested columns locked). **Import**: the appender (100k × 10 in 788 ms vs 24 s with batched INSERTs); each value converted to the column's type in the sidecar, a value that does not convert rejects its row, missing columns get defaults; a table with a list / struct / map / union / interval / enum / bit column is loaded with one prepared cast INSERT per row. **Transactions**: state from `txid_current()` twice; no savepoints; a failed statement aborts the transaction until ROLLBACK. **Plans**: `EXPLAIN (FORMAT JSON)` / `(ANALYZE, FORMAT JSON)` → `PlanTree` ("duckdb-json"); DuckDB 1.5.6 prints `{"result": "error"}` for some actual plans (count(*) answered from a file table's statistics), reported as such. **Metadata**: duckdb_tables / views / indexes / sequences / functions (macros as functions, table macros as table functions; overloads one object) of the session's catalog plus `temp` (session-local, schema "temp"); a sequence's marker ignores its START (rewritten as values are drawn); user types are listed (marker over type oid, logical type and labels; an ENUM scripts from its labels, any other type from `typeof(NULL::name)` — DuckDB stores no SQL for types). Not available, each with a reason: schema / data compare, find usages / rename, monitor, trace, debugger, ChangeDatabase, SSH. **Packaging**: the single-file sidecar extracts native libraries on first run — Rust sets `DOTNET_BUNDLE_EXTRACT_BASE_DIR` to `<data dir>/native` (since 2026-11-03 `<app local data dir>/native/<build>`, H7, below; compiled, with the shell's 37 Rust unit tests, on 2026-10-31 against GTK / WebKit dev packages extracted without root); first `system.ping` +185 ms on the first run only (1,105 vs 920 ms; warm 826 vs 825 ms, linux-x64 trimmed, this machine). Sidecar single file: linux-x64 68.0 MB (was 44.7), win-x64 45.4 MB, osx-arm64 50.5 MB, osx-x64 53.6 MB — a macOS publish keeps only its RID's slice of the universal libduckdb.dylib (117.0 → 57.2 / 59.7 MB; `sidecar/build/ThinMachO.targets`, the byte copy `lipo -thin` makes, so it thins on any build OS; `MachOThinTests`; osx-arm64 was 69.4 MB unthinned). Installers: next row. Grid cell input: TINYINT is signed on MySQL and DuckDB (the shared 0–255 range was SQL Server's; a MySQL regression test pins it) | The plan's D3 table and file policy |
| Installer size with DuckDB (Phase D3) | metric 17: ≤ 120 MB per platform | **Owner decision (2026-10-31): the Linux AppImage has its own budget, ≤ 150 MB (`17.appimage`; release.yml gates it apart); every other package stays ≤ 120 MB.** The Linux AppImage was measured by rebuilding the released v0.1.5 AppImage's squashfs (zstd level 15, 128 KiB blocks; that reproduces the released image within 3 KB) with this build's sidecar: 143.4 MB (v0.1.5: 119.5 MB). Keeping the sidecar uncompressed inside gives 137.8 MB and a stripped libduckdb.so saves 1.5 MB more — still over. The AppImage carries WebKitGTK, JavaScriptCore and ICU that every other package takes from the OS; projected from the v0.1.5 packages plus the measured sidecar growth (not built here): deb / rpm about 66 MB, Windows installers about 43 MB, dmg about 48 MB | The plan: revise packaging explicitly, never raise the target silently or download drivers at runtime |
| Webview engine handling (Phase D0e/D0g) | engine and dialect decisions as `=== "pg"` ternaries with SQL Server as the else | one table per fact, `src/engines.ts` (`ENGINES: Record<Engine, …>`, `DIALECTS: Record<Dialect, …>`, `assertNever`): adding an engine to the generated contract fails the build at every decision. The profile editor offers what `system.engines` exposes (falling back to SQL Server and PostgreSQL); a file engine shows Location (database file / in-memory), "Pick file…" (the shell's grant) and "Allow writes…" (the shell's own dialog); "Duplicate profile…" never carries a file grant. An in-memory profile is shown connected without a session of the Explorer's own ("each tab has its own database"). Dynamically typed columns (D0f) sort NULL < numbers < text < blob, export numbers as JSON numbers only when exact, chart only when every cell is numeric (otherwise a visible note), and the cell viewer decodes blobs from hex. Snapshot keys and the active-database mark use exact names. Tools opened on a local engine (ER diagram, schema / data compare, import) bind the session of a query tab on that database (the active one first) and read that session's snapshot while it lives; afterwards a file database falls back to the shared snapshot and an in-memory one shows nothing, with the reason; a compare the provider refuses shows its reason with Compare disabled. A rename to a reserved word is quoted in every dialect | A new engine must not silently become SQL Server in the webview either |
| Import reject log | `<file>.rejected.csv` next to the source | `<data dir>/imports/<time>-<file>.rejected.csv`, path shown in the wizard | The sidecar never writes into the user's folders (read-only access to the picked file) |
| PostgreSQL import of JSON/XLSX | `BeginBinaryImport` | text `COPY … (FORMAT csv)` for every source | The server's input functions parse every type (enums, arrays, json) without a per-type binary writer; same speed class (metric 23) |
| SQL Server import inside an open transaction | `SqlBulkCopy` | multi-row INSERT under a savepoint | `SqlBulkCopy` cannot join a transaction begun with T-SQL ("Unexpected existing transaction") |
| Import NULL markers | — | empty fields and the text NULL read as NULL by default (option) | Matches what SSMS and most exports write |
| Grid edit concurrency | token read with the query | token read lazily on the first edit of a row, together with a check that the displayed values still hold | Plain SELECTs stay as fast as before; the value check closes the gap between query and first edit |
| SSH tunnel transport (§13 rule 4) | no TCP listener | SSH.NET local forward on `127.0.0.1:0`; each accepted connection must come from a socket this process owns, else it is closed before a channel opens (fail closed); macOS and other OSes fall back to a connect window held only while one of our drivers opens | The drivers can only dial TCP; SSH.NET exposes no stream-level forward; doing SSH in Rust breaks §15 rule 10 |
| SSH host keys | — | `<data dir>/known_hosts` (SHA-256 fingerprints); unknown and changed keys are refused until the user trusts them in a dialog; agent auth and jump chains not supported yet (visible reason) | Never trust on first use silently |
| PostgreSQL `VerifyFull` through SSH | — | degraded to `VerifyCa` with a note until 2026-11-05; now PostgreSQL (TLS target host callback) and MySQL (`Required` plus a verify-full callback) check the real host name through the tunnel, as SQL Server does via `HostNameInCertificate` | Npgsql checks the name it dialed (127.0.0.1) unless told the real one |
| SSH targets | — | SQL Server named instances / named pipes and PostgreSQL failover lists / Unix sockets are refused with a reason | One forward carries one fixed host:port |
| Schema compare model | SMO per object (SQL Server), catalog queries (PostgreSQL) | catalog views in one batch on both engines | SMO object-by-object scripting of the 600-table fixture takes far longer than metric 21 allows; the catalog reads the same properties |
| Module identity | exact hash + token hash | exact text after the CREATE / OR ALTER / OR REPLACE header, then tokens | SQL Server stores the header as typed, so every module a migration created would otherwise differ from its source |
| PostgreSQL enum values | `ALTER TYPE … ADD VALUE` after COMMIT before PG 12 | before BEGIN on every version (`ADD VALUE IF NOT EXISTS`); schema compare needs PostgreSQL 12+ (visible reason) | A value added inside a transaction cannot be used in it, and later statements (defaults, checks) may use it; adding is idempotent |
| Saved snapshots | snapshot file vs live | `.qschema.json` model files saved through the shell, picked with a token; a file target compares but refuses a migration | The sidecar never writes into user folders, and a file is not a server to migrate |
| Possible renames | user confirms | only renames the comparer offered (same type, unambiguous pairing) are accepted from the webview | The sidecar never trusts names from the webview |
| Data compare GUID keys | server byte order or hash-partitioned mode | ordered by canonical text on both engines | `CONVERT(char(36), g)` and `g::text` sort alike, so one merge join serves every engine pairing without temp files |
| Data compare values | per-type readers | every column read as the grid's text (`ValueText`), normalised per type in .NET | One reader for every type and engine; the same text feeds the diff grid and the sync script's literals |
| Data compare reads | the session's isolation level | two pool connections of the sides' profiles (default isolation); the result shows a consistency hint | Two readers must stream at once, which one session connection cannot do |
| Data sync scope | the script can cover all differences | the script covers the kept differences (`maxDiffRows`, default 50,000) and says so when there were more | The script is one RPC string; re-running the compare after applying it picks up the rest |
| Reference finders | in the dialect service | `IDbProvider.References` (`IReferenceFinder`), implemented in the intelligence projects | Find usages needs the snapshot context and the M5 script dialect, not the completion service |
| SQL Server column rename | `sp_rename` leaves computed columns, checks and filtered indexes to recreate | SQL Server refuses the rename while they exist (measured on 2022); the script drops them, renames, and re-adds them rewritten | Same end state; the measured server behaviour decides the order |
| Find usages scope | catalog dependencies ∪ token search ∪ tabs | cached definitions of views, routines and DML triggers (whole-word pre-filter) ∪ tabs; a trigger whose definition the login cannot see (no VIEW DEFINITION, encrypted) is listed as unchecked with that reason | The cache is complete once filled and the catalog cannot see dynamic or unqualified references |
| Local rename | Monaco rename widget | a small rename dialog applying the spans as one undoable edit | One F2 path for local and schema symbols; the dialog decides which one applies |
| GROUP BY projection suggestions | heuristic extraction of arbitrary projection expressions | direct column references only, in the current SELECT scope | Aggregate, window, scalar and user-defined expressions require semantic analysis; the tolerant scanner must not emit malformed SQL or promise a complete GROUP BY for unsupported expressions. |
| Cursor pair decorations | scan the document synchronously on every cursor event | debounce 75 ms, cache balanced pairs per token-stream version, cancel on model change/disposal | CPU profiling on the §14 large-procedure fixture identified repeated block scanning as the dominant cursor-matching cost; cold tokenization is still covered by the typing gate. |
| Grid quick statistics / formatted clipboard | inspect up to 50k cells after enumerating every selected row; silently approximate totals | bound iteration to 50k cells without a full row-index array; show total selection count and sampling label; mark sum/average approximate; IN/Markdown copies above 50k cells refuse with an export suggestion | Preserves responsiveness and distinguishes sampled calculations from full-selection totals. Text identifiers are not numeric data. |
| Aborted results | prune incomplete/empty results on error notifications | prune only empty unfinished sets after Arrow end-of-execution; preserve completed empty sets and partial rows, marking partial rows incomplete | Control notifications and data frames have independent delivery timing. Error notifications must not discard results still arriving. |
| Connections across restarts | nothing connected on launch; servers appear in the explorer once used | `workspace.json` keeps the explorer's server list (profile ids only); after the tabs restore, each reconnects in the background with `connect(id, {quiet: true})`, which never prompts: a password missing from the keyring, a rejected password or an SSH host-key/secret question leaves the server in the explorer with an error and a Connect item. Tab sessions stay lazy | The owner wants the workspace back as it was left. Startup is not blocked (nothing awaited) and no dialog opens at launch. Explicitly disconnected servers are not in the list and stay disconnected |
| PostgreSQL tier 2 (§9) | "refines with a real AST" | scope-aware completion on `PgTokenizer` tokens (statement scopes, PL/pgSQL declarations, temp tables), no full parse and no diagnostics | There is no PostgreSQL parser in the sidecar and adding one would be a new dependency; the token scopes answer the contexts the T-SQL tier covers (in-process, re-tokenized after an edit, 10k-line function: median 50–67 ms over 3 runs, Release, Windows; metric 27 measures the RPC roundtrip) |
| Trigger "Modify" on PostgreSQL | open the trigger | opens the trigger *function* (found through `meta.dependencies` → the trigger's `uses` function); Script as ALTER gives `CREATE OR REPLACE TRIGGER` from PostgreSQL 14 (drop and create before, and always for constraint triggers, which have no `OR REPLACE`). The clones of a partitioned table's trigger on its partitions are not listed: only the parent can be changed | The body of a PostgreSQL trigger is its function; the trigger itself only binds events, columns and WHEN to it |
| Trigger enable / disable | — | Script ENABLE / Script DISABLE generate `ENABLE\|DISABLE TRIGGER … ON …` (SQL Server) or `ALTER TABLE … ENABLE\|DISABLE TRIGGER …` (PostgreSQL) into a new tab; nothing runs from the explorer. A PostgreSQL trigger on a view is refused with the reason (`ALTER TABLE` does not accept views) | Every change goes through the guarded `query.execute` path (§13 rule 7) |
| Renames through triggers | — | SQL Server trigger bodies are rewritten (`inserted` / `deleted` resolve to the trigger's table, `IF UPDATE(col)` counts); PostgreSQL triggers are listed as followed by the server (`UPDATE OF` attnums, the WHEN tree, table and function are stored by oid). `NEW.col` / `OLD.col` inside a PL/pgSQL trigger *function* are not found: the function is not tied to one table | Tokens cannot tell which table a trigger function will run for; the preview names what was checked |
| Snippet body editor (A3) | — | the snippet dialog borrows the shared editor (`borrowEditor`: temporary model, then the tab's model, view state and read-only flag back); bodies use Monaco snippet syntax. With no query tab open, the editor is created for the dialog and the first tab's group takes it over | §12: never a second Monaco instance |
| Snippet prefixes | `prefix UNIQUE` | unique ignoring case per dialect, for user snippets and built-ins alike (a dialect-free snippet overlaps every dialect); checked in the save transaction, not by an index | Typing a prefix must pick one snippet |
| Integration / bench fixture host | `localhost` | `QUERITHM_IT_MSSQL_HOST` overrides the SQL Server fixture's host for the integration tests and `pnpm bench`, `QUERITHM_IT_PG_HOST` the PostgreSQL one for the integration tests (default `localhost`; on the Windows dev box a PostgreSQL connect via localhost took 2.3 s, via 127.0.0.1 41 ms) | On a Windows dev machine `localhost` did not reach Docker's loopback-published 14333 through SqlClient while `127.0.0.1` / `::1` did; the default is unchanged |
| Monitor payload (Phase B) | Arrow for row sets | `monitor.snapshot` is JSON: the full session list every tick (≤ 1,000 rows), statement texts once (content-hash `TextId`, 4 KB previews; `monitor.texts` refetches) | A few hundred small rows per tick that the webview diffs by `SessionKey`; metric 28 bounds the payload. Query result rows still travel only as Arrow |
| Monitor panes | `MonitorPanes` `[Flags]` enum | `MonitorPane[]` (one camelCase name per pane); `queryStore` / `health` reserved and refused | The contract generator emits enums as string unions and the wire format writes names, so a flags value would not round-trip |
| Own-session marker | `ActivityRow.OwnTabId` | `OwnSessionId` (the webview maps it to its tab) | The sidecar knows sessions, not tabs |
| SQL Server `KILL` | parameterised statements only | `KILL <n>` with a validated integer literal (1–32767) inside a parameterised identity check (`IF EXISTS(… login_time = @start AND is_user_process = 1) KILL n`) | `KILL` takes no variable; the literal is built only from a parsed integer, never from client text (K22) |
| Monitor on Prod | Prod guards on every write | the monitor connects to Prod profiles without a prompt; its connection is read-only by settings (READ UNCOMMITTED, `LOCK_TIMEOUT 2000`, `DEADLOCK_PRIORITY LOW` / PG `statement_timeout 5s`, `lock_timeout 2s`); cancel and terminate on Prod need the typed confirm (`GuardReason.ProdWrite`) | Watching changes nothing; killing does |
| Per-profile connection budget | pool max 8 per profile | a monitor adds 1 dedicated connection, plus 1 kill control connection only during a kill (closed after); the own-tab banner check borrows 1 pool connection (inside the cap) for one query per 10 s, waiting ≤ 1 s in the queue | A kill must work while the pool is exhausted by blocked tabs (C3), so the control connection is outside the cap; measured by M14 |
| Identity read on open | — | every physical open reads its own `SessionKey` (one extra roundtrip per open, not per execution); measured on the Linux fixture (localhost) as +1.9 ms on a cold pool connection's execute → first batch: SQL Server 15.5 → 17.4 ms (+12 %), PostgreSQL 6.8 → 8.7 ms (+28 %), 100 samples each against the pre-Phase-B sidecar (`11cold`) | The monitor must recognise Querithm's own connections and refuse to kill them. It cannot be folded into another round trip (opens make none) or deferred past the hand-out (the registration window, K8/K9); pooled connections pay it once |
| Identity read the server refuses | a failed identity read fails the open | a read the server refuses on a working connection (SQL Server 229/230/207/208/297/300 or no own row; PG 42501/42P01/42703/42883 or no own row) keeps a tab's or dedicated connection, unidentified; every kill is refused while one is open (`querithmUnidentified`, on every server, as for a reconnect); the banner tells that tab it cannot check it; a monitor whose own read is refused stops with the reason | Failing the open made every query fail on such a server for a monitor-only safeguard (graceful degradation, CLAUDE.md §2); refusing kills keeps the safeguard |
| Querithm's connections in the monitor | kill any session | rows of Querithm's own connections (tab pool, dedicated, monitor, control) are labelled and never killable from the monitor; cancel or disconnect them from their tab | Killing a tab's connection from the monitor would silently end the user's own transaction |
| PG identity without `pg_read_all_stats` | kill other roles' backends with `pg_signal_backend` | such rows have an empty `Instance` + `IdentityHidden` reason and are refused at the RPC boundary | The server hides `backend_start`, so the exact identity re-check cannot run (B0 row 4) |
| Rollback detection after `KILL` | `command = 'KILLED/ROLLBACK'` | request `status = 'rollback'`, or a target this monitor terminated whose session row remains (STATUSONLY 6109 for the percentage) | Measured on SQL Server 2022: a killed sleeping session has no request row at all (B0 row 2) |
| Monitor connection retry | driver default reconnect | `ConnectRetryCount = 0` on monitor connections; the monitor reconnects itself with back-off 1 s → 30 s and probes again | A silent driver reconnect would change the monitor's identity under the probe results |
| Activity provider shape | stateless pane methods on `IActivityProvider` | `ProbeAsync` returns an `IActivitySession` bound to one monitor connection (probe result + caches, one `TickAsync` round trip for sessions, waits, metrics and I/O) | No capability outlives the connection it was probed on; one round trip per tick |
| Closed session with an open transaction | pin until the user decides | if the tab was closed while its batch opened a transaction, the connection is discarded (the server rolls back) | Nobody can commit or roll back for a session that no longer exists; pinning would leak the connection |
| Server-side rollback on cancel | — | when a cancelled or failed run started inside an open transaction and the server ended it (SQL Server `XACT_ABORT ON`), the session unpins and warns "the transaction that was open before this run has ended on the server" | Querithm never rolls back on cancel, but the user must learn that their transaction is gone (B0 row 3) |
| Monitor exports | save dialog writes the file | the sidecar writes exports under `<data dir>/exports` (`.partial` then rename, free name); the webview reads that file with the `$DATA/querithm/exports/*` read scope and saves it where the user picks; the dev bridge serves the read as `export_read`, scoped to the exports folder | The sidecar never writes into user folders; no new capability |
| Monitor benchmarks | `scripts/bench/run.mjs` | metrics 28 (sidecar part) – 32 run as opt-in xUnit benches (`QUERITHM_BENCH_MONITOR=1`, `Integration/MonitorBench.cs`) writing `bench/results/<date>-monitor-<os>.json`; the webview part of 28 (`28ui`, `28first`) is in `pnpm bench` | They need hundreds of real server connections and seeded deadlocks, which the integration fixture already manages |
| Trimmed-build self-test | — | `querithm-sidecar --self-test` loads the embedded wait dictionary and prints its counts, then exits | W10 proves the dictionary loads under `TrimMode=partial` in the published build |
| Banner check pool wait | 1 s bounded borrow | the 1 s bound covers only the wait for a full pool (`poolBusy`), never opening the check connection | On the PostgreSQL fixture an open took longer than 1 s, so every cycle was cancelled and the banner never checked (regression test O14) |
| SQL Server transaction DMVs during a rollback | join `sys.dm_tran_session_transactions` per tick | guarded by a `transaction_state = 7` check in the same batch (`@rb` startup filter); transaction ages shown as unavailable with the reason while a rollback runs; the kill preview is "unknown" then (long-rollback confirm) | The DMV blocks on `MSQL_XACT_MGR_MUTEX` until a terminated idle session's rollback ends and a client cancel is not processed meanwhile (plan B0 row 9); unguarded, the monitor froze for the rollback's length |
| SQL Server error mode on monitor connections | the provider's connection settings | `IActivityProvider.PrepareMonitorConnection` turns `FireInfoMessageEventOnUserErrors` off on monitor and kill control connections; the banner check turns it off around its query and restores it | Query tabs stream user errors as messages; on monitor connections that made a denied DMV read look like an empty success and a refused `KILL` look like a termination (plan B0 row 10) |
| Secondary monitor job cut at its time limit | — | the locks, top-queries and deadlock panes switch to `error` with "did not finish within its time limit … retrying" when their job is cancelled (time limit or pre-empted by a kill) | The last result must not keep looking current (L7) |
| Kill of a session that ended after the snapshot | — | `KillPreview.SessionEnded`: the kill returns `gone` ("already ended; nothing was sent") instead of asking for the long-rollback confirm | The server-side preview found no row and read as "risk unknown" (K5) |
| Timing gates in the test suite | parallel with everything | `Tier2CompletionTests` runs in the `timing` collection (parallelization disabled); the 150 ms budget is unchanged | With the monitor's integration tests in parallel, its p95 rose from < 150 ms (alone) to 245 ms on the dev box: CPU contention, not the completion path |
| Own sessions without VIEW SERVER STATE (SQL Server) | own sessions with their text | own rows without text, marked "query text requires VIEW SERVER STATE"; request detail gives the same reason | `dm_exec_sql_text` / `dm_exec_connections` are denied (300) even for the login's own session (plan B0 row 4) |
| Identity after a driver reconnect | re-read when the pooled connection is next borrowed | re-read right after every run whose connection token changed; the monitor refuses kills while any of Querithm's connections reconnected and is not identified again (`querithmReconnecting`) | Between the reconnect and the next borrow the tab's session looked foreign and was killable (plan B0 row 12) |
| SQL Server top-queries flush | detected at the next 30th (full) read | an incremental read that sees the plan cache below half its largest size since the last full read does a full read at once; that full read reports a reset when at least 90 % of the entries tracked before it are gone or came back with lower counters (plans compiled since the flush are not counted) | A flush was reported 150–300 s late (plan B0 row 13). The first rule (below a tenth of the size at the full read, new plans counted in the 90 % base) missed the reset on a busy server, where plans compiled in the seconds after the flush refill the cache (T1 under the parallel CI suite, run 44501859448) |
| Monitor side panel after its session ended | — | the detail / diagnosis stays, with "Session N has ended; this is what it showed when you opened it" | Stale content must say it is stale (selection tied to the exact `SessionKey`, U2) |
| Monitor history storage | in-memory diffs of snapshot objects | each tick held as Deflate-compressed JSON (rows, diffs, the rest of the snapshot), keyframe every 10 ticks; the 50 MB cap counts the compressed bytes | Measured (metric 29, 500 sessions changing every tick): object graphs took 56 MB for 187 of 300 ticks and the estimate undercounted; compressed: 300 ticks in 14 MB, scrub p95 9 ms. Covered by the trimmed `--self-test` |
| Deadlock polling (SQL Server) | poll the ring buffer and the event files | the 30 s poll reads the `system_health` file being written once per monitor connection (the `event_file` target names it), then only the events after its last position (file + offset), across rollovers; two failed or cut first reads switch it to the ring buffer with the reason; the Deadlocks pane does a full read; every file read is bounded by an 8 s command timeout (then ring buffer only, with the reason); the ring buffer is read only when the files cannot be | A full read costs in proportion to the files' size (5.7 s for 30 MB on the fixture; files may total 1 GB) and must not recur every 30 s; the ring buffer alone misses the newest events once its XML hits the 4 MB cap (plan B0 row 15) |
| PostgreSQL wait profile cost | `pg_wait_sampling` every tick when installed | the profile read is timed separately; after three reads over 50 ms the waits come from the sessions (tick-sampled) until the monitor reconnects, with the reason in the pane | With `profile_pid = on` the profile keeps every past backend: 121k entries / 241 ms per read after churn (plan B0 row 16) |
| Top-queries tracking memory | per-entry deltas, bounded server cost | each tracked statement is a 128-bit key and seven counters (the sidecar digests the raw SQL Server plan handle + offsets — `HASHBYTES` on the server made the full read 1.7× slower; hash and text key only for entries that ran since the cutoff); at most 200,000 entries, beyond which the pane stops with the reason; since-start totals for at most 10,000 groups | The soak's heap grew 40.5 MB in 11 min: the tracker kept every cached statement with three handle strings (~800 B; 151 B now, measured) — plan B0 row 17 |
| Text store sizes | 4 MB LRU of unreferenced texts | sizes are heap bytes: UTF-16 characters plus 360 B per text | UTF-8 length understated a short text ~6× (78 B counted, 451 B held), so the cap bounded ~23 MB — plan B0 row 18 |
| Monitor command timeout | jobs bounded by the scheduler's cancel | monitor and kill control connections also carry a driver command timeout of 15 s (`ActivityMonitor.CommandBackstopS`), above every job's own limit (tick 5 s, deadlocks 10 s, kill 10 s); the banner check's query has 5 s | A token cancel makes SqlClient send only an attention; a server that never acknowledges it (half-open link, B0 row 9) held the job — and stop, reconnect and kill preemption behind it — indefinitely. A driver timeout breaks the connection after its attention / cancellation wait |
| Monitor connect bound | — | open, identity, session settings and probe together are bounded by 2 × the profile's connect timeout + 15 s (45 s by default), then the normal back-off | A server that accepted the login and then stalled kept the monitor "connecting" forever with every kill refused; the bound is never shorter than a healthy open through an SSH tunnel (the O14 lesson) |
| Monitor reconnect after a rejected sign-in | reconnect with back-off 1 s → 30 s | a sign-in the server rejects (SQL Server 18456 / 18488 / 18452, PostgreSQL 28P01 / 28000, SSH authentication) stops the monitor with the reason instead; an unreachable or failing-over server (e.g. 4060, 57P03, 53300) is still retried; the back-off restarts at 1 s only after a tick succeeded | Retrying with the same remembered secret cannot succeed and, overnight after a password rotation, made ~120 failed logins an hour (account lockout); a server that accepts and then drops the monitor must back off too |
| Monitors and profile edits | — | saving a profile stops its monitors ("start the monitor again to use the new settings") | A monitor kept the profile it started with (host, options) while kills read the environment fresh: after an edit it watched — and could kill on — the old server without that server's Prod confirmation |
| Own-tab banner and a running monitor | a running monitor's snapshot answers | only a monitor whose latest read covered every session (no database filter, not truncated) within 2 × its interval + 5 s answers; otherwise the shared 10 s check runs. A filtered or truncated snapshot never clears a tab's banner | A paused, reconnecting or timing-out monitor sends no rows, and a filtered one cannot see every tab, yet each silenced the banner |
| Secondary monitor jobs after a late tick | at most one due secondary job after each tick | a secondary job already due when a tick ends runs before the next tick even if that tick is already due; one that becomes due later waits for the tick | Tick-first starved every secondary job when a tick took longer than the interval (C8: none ran for ~130 s); secondary-first in every case delayed ticks by a whole deadlock read (C7: lag p95 1.7 s) |
| Rollback tracking after a terminate | per monitor | shared by the profile's monitors (`MonitorService`), pruned only by a read of every session | A second or restarted monitor did not know a killed sleeping session was still rolling back and sent `KILL` again, which the server accepts silently |
| Staged monitor exports | — | staged files (`.json`, `.xdl`, `.partial`) in `<data dir>/exports` older than 10 minutes are deleted at sidecar start (in the background), every 5 minutes and before each export; links are never followed, and nothing is written to or deleted through an exports folder that is itself a link. The webview reads the staged file before it opens the save dialog, so the sweep never removes a file mid-save | The webview cannot delete the staged copy after the save (no remove capability), and a cancelled save left it too: deadlock exports always hold query text, logins and hosts (§13 user data) |
| Own-tab banner after a rejected sign-in | the shared check retries next cycle | a sign-in the server rejects (the monitor's codes, plus a changed or unknown SSH host key) pauses the profile's check until its connections are rebuilt (a new secret, a profile edit, a disconnect: `SessionManager.CredentialEpoch`), and the tabs are told once; opening the check's connection is bounded at 45 s (the queue wait stays 1 s) | Retrying every 10 s with the same secret made ~360 failed logins an hour while a tab kept a transaction open after a password change (account lockout) |
| Blocking tree for a pile-up | each blocked session under each of its blockers, fully expanded | a session's own victims are expanded once, under its shallowest occurrence (breadth-first from the head blockers); its other occurrences are shown, marked "blocked sessions shown under session N", and not descended into; at most 5,000 items, then a truncation row | PostgreSQL reports soft blocks: on a hot row waiter k is blocked by every waiter ahead of it, so expanding every path is exponential (30 waiters: ~2^28 rows, rebuilt every tick) |
| New-deadlock toast | deadlocks newer than the monitor's start (client clock) | the first completed deadlock read (the server's retained history) is history; every later new event toasts once | Comparing the server's event time with the webview's clock missed or invented toasts under clock skew (S11 rule: durations and times from the server) |
| Deadlock ring buffer size check | 5 MB per event, checked before buffering | the ring-buffer target's XML is read whole and each event is checked against 5 MB while it is split out; the event-file path filters sizes on the server | The server caps the ring buffer's output at ~4 MB, so the read is bounded by the server; only a hostile server could send more, and then at most once per read |
| Deadlock ring buffer read | read with every deadlock read | read only when the event files cannot be read (failed, cut, given up, or no `event_file` target) | The files hold every event the ring buffer holds. Its full XML (2.1 M characters) cost ~43 MB of allocation and ~0.7 s per read through SqlClient's async path (~2,000 pooled char buffers rented as its packets arrive), on every 30 s poll per monitor; afterwards a poll with nothing new took 12–31 ms and ~18 KB. The pooled buffers and large-object-heap gaps they left were the soak's heap swings |
| Top bar / status bar split | status bar shows `TX OPEN` with elapsed time and holds the database picker; top bar has separate Comment / Uncomment / Estimated / Actual Plan buttons | the top bar owns the environment badge, the connection › database pickers joined to Run ▾, Explain ▾ (estimated plan; actual plan and the SQL Server include-toggle in its menu) and the transaction clock; the status bar keeps the 4 px environment edge and plain text; comment commands moved to the editor's right-click menu | A five-expert UI review: the same state shown loudly in three places stops being seen, and Run sat ~1,000 px from the target it runs against. Every command keeps its shortcut and palette entry |
| Explorer server list | "saved profiles appear disconnected until used" (§10); the code listed connected servers only, and Disconnect removed the row | the servers in use (connected, connecting, failed) and the pinned profiles, nothing for the other saved profiles (the header's Connect… opens them; an empty tree still says "No servers in use · N saved connections"); ⋯ → "Show all saved profiles" lists every profile; an unpinned server leaves the tree on Disconnect | The owner keeps ~100 profiles and works on one for weeks: 99 grey rows would bury it. Pinning (shared with the Connect dialog) keeps the few that matter in view. A "N saved connections · Connect…" row after the servers (v0.2.0) was dropped on 2026-11-02 (owner decision): it repeated the header's Connect… |
| Explorer levels | Server → Databases → database | Server → database; system databases other than the profile's default in a "System databases" folder | One level less on every path (6 → 5 deep at 280 px); `postgres` is flagged system by the PostgreSQL provider but is usually the working database |
| Explorer expansion | React state, lost on restart; keys by object id; a newly connected server expanded down to its default database | expansion saved in the workspace file by name (`s:` / `db:` / `c:` / `o:<kind>:<schema>.<name>[(arg types)]`, the 2,000 most recent keys; a name collision, e.g. a PostgreSQL function with OUT arguments beside one without, appends the object id); a user connect opens one level, a background reconnect restores the saved expansion; a restored database reads its catalog only once it is in view | Owner decision (follows SSMS / ADS / DBeaver); names survive DROP and CREATE and engine restarts, ids do not |
| Explorer search scope | the active tab's database, else the first connected server's default database | the active tab's database only; no tab, no database, a server away or a catalog still loading say so | The fallback searched (and Enter ran Select top 1000 on) a server the user had not chosen, possibly Prod |
| Explorer keys | app shortcuts everywhere outside the editor | in the tree, Ctrl+Enter, Ctrl+Alt+Enter, F2, Shift+F12, F5 and Ctrl+C act on the row (F5 refreshes there, as in SSMS); in the search box only Ctrl+Enter and Ctrl+Alt+Enter (insert the first result) | Ctrl+Enter in the search box ran the active tab's query instead of inserting the name; F5 in the search box or on a header button must still run the query (taken there, it did nothing and the webview could reload) |
| Explorer selection color | `--q-active` for every selected row (§12) | `--q-row-sel` (accent 12 % over the panel) + `.q-hl` + a 2 px accent bar | Error, warning and accent status text on `--q-active` is 3.7–3.8:1 (dark); on `--q-row-sel` it is 5.2–6.8:1 in both themes |
| Script tab titles | `<name>.sql` | `<VERB> <name>.sql`, the schema kept unless it is the engine's default (`dbo`, `public`): DROP, DROP and CREATE, CREATE, ALTER, EXEC, ENABLE, DISABLE, INSERT / UPDATE / DELETE; Select top 1000 keeps `<name>.sql`; the execute dialog writes `EXEC <name>.sql` | A DROP script must not look like a CREATE one before it is run; the default schema only widened the tab (tab strip owner revision 1) |
| Environment on a tab | §12: environment word (Prod with a shield) · profile · database in the env color; §6: Prod paints the tab header plus a 2 px border, every environment its color on the tab's top border | no environment word on line 2 of a tab, in Ctrl+P or Ctrl+Tab rows; the database name is drawn in the environment color (fitted to 4.5:1 on every tab surface) and the server muted; only Prod has a band (2 px, 3:1 on every surface); the word stays in the tooltip, the top bar, the tab menu header, the close dialogs and the accessible name, and Ctrl+P still matches "prod" | The owner found the word under each tab name repetitive (tab strip owner revision 2). Trade-off: on the strip Local, Dev, Test and Stage now differ by color alone (WCAG 1.4.1); Prod is still told apart by its band, and every other place names the environment |
| Active tab surface | `--q-active` fill (1.88:1 / 1.36:1 against inactive tabs) | the Explorer's selection: `--q-row-sel` + a 2 px `--q-accent` bar (5.68 / 5.22:1); inactive tabs transparent on `--q-panel`; the shown tab of an unfocused split group a 2 px `--q-line-strong` bar | Non-text contrast (WCAG 1.4.11) and one "selected" look across the app (tab strip panel D1, D2) |
| Tab width | 128–210 px, every tab shrinking alike | as wide as line 1 needs + 38 px, 120–184 px; 150 px while disconnected; pinned 128 px | Tabs were wider than their names (owner revision 1); "disconnected" must never be cut |
| Tab close slot | 24 × 24 at the tab's right end, as high as both lines (D12) | 24 × 20 at the end of line 1; line 2 runs the tab's full width; a cut tab that is inactive and unmodified lends the slot's room to its name and draws a hover's × over the name's end, with a 10 px fade; active, modified, pinned and renaming tabs keep the room | The empty column under the × cut line 2 (database and server) on every tab (owner revision 3, 2026-11-02). 20 px high, not 24: a 24 px slot centred on line 1 would cover the top of line 2 |
| Closing a tab (§6 rule 5) | Commit / Rollback / Keep open; Commit the primary button; a running query cancelled silently on close; bulk closes stop at the first transaction | Keep open removed (it removed the tab and left the transaction open with nothing to end it); Cancel is the default; a running tab asks first (Keep tab default) and waits for the cancel; middle-click does nothing on running or open-transaction tabs; bulk closes keep them and report "Closed 9; kept 2: 1 running, 1 open transaction" | Verified data-loss paths (tab strip panel D20, D21) |
| Recently closed tabs | the last 20 | capped by size (8 MB of SQL), a bulk close one "Reopen N tabs" entry, reopened tabs back in their strip and position | A count cap dropped small tabs to keep huge ones and split a bulk close into 20 unrelated entries (D28) |
| Go to definition | a new read-only tab each time | the tab already showing the object is activated; otherwise one preview tab per strip (italic, "Preview"), replaced by the next and announced, kept by double-click or pin | Repeated jumps filled the strip with read-only tabs (D25) |
| Untitled tab names | `SQLQueryN.sql` until renamed or saved | at its first run an untitled tab takes a verb-first name from its first statement (tokens), once; never over a user's name; a setting turns it off | Thirty "SQLQueryNN" tabs could not be told apart (D24) |
| Tool tabs in the strip | opened at the end; outside "≡", Ctrl+P, Ctrl+Tab, Alt+N and Ctrl+PageUp/PageDown; no menu | first after the pinned tabs, in every strip list and key, with the tab menu and the disconnected state | They were second-class (D16, D17) |
| Settings (§12) | one 720 px dialog: a grid of fields, a flat list of checkboxes, a 224 px shortcut list | an 880 × 560 modal with eight pages in a vertical tablist, one search over every page, rows declared in `src/settings/registry.ts`, an About page (version, update status, credit "Made by Taosif"); still a modal, not an editor tab | A five-expert review (2026-10-30): nothing was grouped or explained, engine-only options were unlabelled, and the version was nowhere to be seen. A modal keeps the global shortcut dispatcher off while a shortcut is being recorded and keeps the query tab visible for a live font preview |
| Settings persistence | saved settings merged over the defaults; a failed read or write ignored | values read back are cleaned (types, choices, ranges, unusable shortcuts); after a failed read nothing is written until a read succeeds; a failed write is shown with Retry and retried when the engine restarts; pending changes are flushed on close and before an update restarts the app | A failed read at start left the defaults in memory, and the next change wrote them over every saved setting; an emptied number field stored 0 (font size 0, unlimited rows) |
| User shortcuts | any key recorded as typed (`e.key`) | recorded with the dispatcher's own `eventToShortcut`; a shortcut needs Ctrl, Alt or (macOS) Control, or a function key; Tab, Esc, Alt+F4, Cmd+Q, Ctrl+A/C/V/X/Y/Z and Ctrl+K are refused; a key another command uses is offered for Reassign; every command can be bound, each of its keys separately | Recorded arrows, Shift+digit and Cmd never matched the dispatcher; Esc while recording closed Settings; Tab or a bare letter bound as a shortcut trapped the keyboard; 24 of 70 commands could not be bound; duplicates silently disabled one command |
| Modal dialogs | plain overlays | every `Modal` is a WAI-ARIA dialog: `role="dialog"`, `aria-modal`, named by its title, focus moves in, Tab wraps (left to Monaco inside an editor), focus returns to the opener on close, and an `onEscape` hook lets an inner layer (a search box) take Escape first | Screen readers did not know a dialog was open, and Ctrl+, from the editor left focus behind the overlay |
| Unlimited row limit spill (§7) | spill to a temp Arrow file past 512 MB | not built: "No limit" keeps every fetched row in memory, so Settings warns for no limit and for limits over 1,000,000 rows | Found in the 2026-10-30 Settings review (no spill code in the sidecar); the warning stands until the spill exists |
| Syntax colors (§12) | Monaco token colors generated from the `--q-syn-*` CSS variables; one Catppuccin-based palette | per-theme palettes and font styles as data in `src/editor/syntaxTheme.ts`, chosen in Settings; `--q-ident` and `--q-suggest-match` replace the UI's `--q-syn-*` aliases | Settings previews every theme at once and Monaco rules carry font styles, which CSS variables cannot; a syntax theme must not change UI chrome; the old palette fell below 4.5:1 on selected text (light) and merged keyword/type under protan simulation (ΔE 1.1) |
| Chart down-sampling (Phase C1) | LTTB, at most 10,000 points per line | LTTB to 1.5 points per pixel of plot width, 512–10,000 (the worker gets the count with each computation; a width change recomputes without re-sending batches) | Measured (headless Chrome, metric 34): the browser's raster of a stroked polyline grows with its segments — two 20,000-point lines held one frame 433 ms, two 2,800-point lines 17–50 ms. Points beyond the pixels draw nothing new |
| Line width of a dense line (Phase C1) | 2 px lines (mark spec) | a down-sampled line is 1 px; every other line 2 px | A down-sampled line fills its pixel columns either way. Measured on metric 34: 35–62 ms frames at 2 px (5 runs with legend, axes and cursor each turned off showed the series stroke alone causes it), 20–22 ms at 1 px; 0 frames > 32 ms after |
| Notebook tab (Phase C3) | a notebook panel | a query tab with `notebook: true` and its own Dockview panel (`src/app/NotebookTabPanel.tsx`), not a tool tab | One session per notebook, the top bar's connection / database pickers, Run / Cancel, the transaction rules on close and sidecar-restart handling all come from the query-tab path unchanged; tool tabs have none of them and are not persisted |
| Notebook recovery copy (Phase C3) | `<appDataDir>/querithm/notebooks/` | `<data dir>/querithm/scripts/<tab>.sqlbook`, beside the query tabs' scripts | The capability may remove files under `$DATA/querithm/scripts/*` only; a second folder would need a new `fs:allow-remove` scope (§13 rule 6) for no gain |
| Notebook size check on open (Phase C3) | file ≤ 20 MB checked before reading | checked on the text after reading (UTF-8 bytes); the browser picker checks the file's size first | The fs capability has no `stat`; reading a user-picked file is what Open already does |
| Saved notebook outputs (Phase C3) | ≤ 1,000 rows × 50 columns per cell as text | the cell's first result set only, values cut at 4,096 characters | A file holding every result set of a multi-statement cell would be mostly data the notebook does not show; the cut keeps the file bounded |
| Markdown links in notebooks (Phase C3) | open via Tauri only on click | a click copies the address to the clipboard (toast); the webview never navigates | The shell has no URL opener; adding one is a new plugin and capability (§13 rule 6, §15 rule 10) for a convenience |
| Run all key (Phase C3) | Shift+F5 | Shift+F5 runs all while focus is in a notebook (`NOTEBOOK_KEYS`), stops the debugger elsewhere; F5 / Ctrl+Enter run the focused cell through the app's Run | Shift+F5 already belongs to the debugger; a key scoped to the notebook keeps both, as the grid and the Explorer own theirs |
| Notebook export tables (Phase C4) | results in the export | the first 100 rows of each SQL cell's first result set, then "First 100 of N rows" | An exported page is for reading; the CSV / Excel exports carry whole results |
| Cell image preview (Phase C2) | rendered via a blob URL | `<img>` with a `data:` URL whose MIME comes from the PNG/JPEG/GIF signature | The CSP's `img-src 'self' data:` has no `blob:`; widening the CSP buys nothing, since a `data:` image in `<img>` is just as inert |
| Open as plan (Phase C2) | a new synthetic execution, like the estimated plan | the parsed plan is added at the front of the cell's own execution (`batchIndex −1`, at most 5) and the bottom panel switches to Plan | Replacing the active execution would drop the grid and the viewer the plan was opened from; Results brings them back |
| Bottom panel ledger (2026-11-01) | one chip per statement, with statement numbers, line and time; "selection follows the fix" after a re-run; "Not run" chips | one chip per result set and per error, in arrival order, from what the webview already receives (no contract change); errors carry their editor line, result sets their index; no per-set time; the same chip index is kept after a re-run; no "Not run" | Statement identity needs the sidecar to tag every result set and message with its statement index and editor line (a `Querithm.Contract` change, and SQL Server statements inside one batch have no line today); until then a chip names what it can know without guessing |
| Bottom panel compare marks (2026-11-01) | a Δ glyph in each differing cell | the grid's existing per-cell tint (`tone: "changed"`) plus the footer's count of differing cells and the compared pane's caption | Glide draws cells on canvas; a glyph inside every cell needs a custom renderer, while the tint, the count and the caption already say it without color alone |
| Bottom panel type glyphs (2026-11-01) | a type glyph (#, Aa, ◷) in every column header | not added: headers keep their PK / FK / NULL markers and the type in the tooltip | The header's icon slot already carries the key and nullability markers; a second icon crowds a 100 px column |
| Bottom panel error notice in Messages (2026-11-01) | the notice line on every run view | Messages skips the error entry (its log lists the error itself); older-run and row-limit entries still show | The same text twice on one screen |
| Bench and smoke ports | 1420 / 1421 | `pnpm bench` honours `QUERITHM_UI_PORT` / `QUERITHM_BRIDGE_PORT` as the UI smoke does (default unchanged) | With a dev server on 1420 / 1421 the bench measured that server's webview and sidecar |
| Cancel escalation (2026-11-01) | `query.cancel` is a driver-level cancel (§7 step 4) | a run still going 5 s after Cancel has its connection closed on SQL Server (`IDbProvider.CloseAbortsCommand`), is reported in Messages at 10 s (cleanup or driver call, said as it is; stuck for good at 70 s, 8a review), and the webview offers Restart engine at 15 s | A server that never acknowledges the TDS Attention held the run — and its tab, session lock and pinned connection — forever at the default command timeout of 0 (§16 "Monitor command timeout" saw the same on the monitor). Measured on the fixture: SqlClient's Close returns in 24 ms and fails the parked call in 36 ms; Npgsql's Close blocked over 25 s (it drains the command) and MySqlConnector's left a NullReferenceException in the pending call, so those rely on their drivers' CancellationTimeout instead |
| Data plane without a reader (2026-11-01) | sidecar writes await the reader (backpressure, §5) | a frame waits at most 5 s for a reader to attach, then fails the run with the reason (`dataPlane.state` tells the webview); the end-of-execution frame is bounded at 10 s (35 s since the 8a review, past the shell's `STALE_CONSUMER`; a cancelled run's 5 s, §5); the shell connects for 60 s (was 15 s) and reconnects a closed pipe | A dev sidecar that took 18 s to listen left the bridge without a data plane: every run's end frame waited forever with no token, so the tab spun and Cancel did nothing (seen 2026-11-01, memory dump of the stuck sidecar) |
| Frames never torn on the data plane (2026-11-02) | frame writes carry the run's token; the shell reads any `u32` length | the run's token decides only whether a frame starts; a started frame gets 3 s after a cancel (`DataPlaneServer.FrameGrace`), then — like any write that fails part-way — the client is dropped and the shell reconnects (end-of-run frames wait 35 s first, past the shell's `STALE_CONSUMER`, 8a review); a frame's length is capped at 256 MiB on both sides (`FrameLimits.MaxLength`, `MAX_FRAME_LEN`): the sidecar fails a larger one before writing it, the shell treats one as lost framing (no allocation, reconnect) | A cancel while the shell applied backpressure left part of a 4 MB frame on the shared socket (the 2026-11-02 audit's scratch run received two whole frames and 255,831 bytes of a third, still connected; `CancelRecoveryTests` reproduces it): every later frame was misread and the shell could allocate up to 4 GiB from a bogus length (`panic = "abort"`). The cap leaves 64× the 4 MB flush for the last row's capped cells |
| Undrained result queues (2026-11-02) | Rust pauses the socket while one execution's queue is full | a full queue whose consumer has not polled for 30 s is dropped until its end (`STALE_CONSUMER`); `results_next` answers a dropped or ended run with the shell-made frame `0xFE`; `results_discard` after a run's end leaves no entry; the webview discards on every consumer that goes before its end (closed compare / preview, disposed run, a frame that does not decode, the import wizard's DDL) and a compare's producer stops with its execution | Closing a running Data Compare stopped polling but never discarded, and its producer wrote with a token `query.close` never cancelled: its 8-batch queue filled, the shell's only socket reader waited on it, and no tab got results until the engine restarted. 30 s is past the 20 s long poll, so a reading consumer is never cut off |
| Result streams after a restart (2026-11-02) | — | the webview keeps every poll loop by execution id; disposing a run stops its loop, an engine restart stops all of them and marks runs still going failed ("outcome unknown"), and a loop open 30 s after its `query.done` is stopped | Loops for disposed runs, closed tabs, cleared notebook cells and runs of a dead engine polled every 20 s forever and kept their rows; a DML statement in flight at the crash was shown as still running, never as of unknown outcome |
| macOS builds paused (2026-11-02), resumed (2026-11-03) | release.yml builds and publishes osx-x64 and osx-arm64; CI tests and smoke-tests the sidecar on macOS | Paused 2026-11-02 (macOS runners cost too much on a private repository); **resumed with the fresh start**: CI and release build macOS again. GitHub-hosted runners are free only while the repository is public; a CI or release run while it is private bills macOS minutes at the macOS rate | Owner decision |
| plan.get (2026-11-03, H1 / M5) | `plan.get {sessionId, sql, mode}` → `{plan, raw}`; actual plans checked only `confirmedRun`; PostgreSQL wrapped `BEGIN`/`ROLLBACK` itself | `{executionId}` or `{blocked}`: guarded like `query.execute` (estimated plans included), run as one execution (plan as `query.plan`, Cancel and the escalation end it); Core wraps an actual plan in a transaction it rolls back, a savepoint inside an open one; refused with the reason where that cannot hold (DuckDB inside an open transaction: no savepoints); the undo covers the BEGIN itself, so a cancel landing during BEGIN still rolls back (a SAVEPOINT counts only once it exists: rolling back to one never made would abort a PostgreSQL transaction) (8a review) | An actual plan executes caller SQL: DuckDB's committed in autocommit while the dialog promised a rollback, PostgreSQL's ROLLBACK discarded the tab's open transaction, and neither had Prod / destructive guards or a way to cancel |
| SQL Server actual plan through plan.get (2026-11-03) | `SET STATISTICS XML ON` via plan.get | refused with the reason ("turn on Include actual plan … and execute the query"); the actual plan comes with `query.execute` (`actualPlan`), the only path the UI ever used; the estimated plan refuses text that sets SHOWPLAN or STATISTICS XML / PROFILE | No caller needed it (UI, notebook and bench use the run; one integration test moved to the run), and SQL Server cannot undo every statement (DDL outside a transaction, XACT_ABORT dooming the user's) — refusing is safer than a second guarded path |
| RPC deadlines (2026-11-03, M5) | handlers ran on `CancellationToken.None`, "bounded by the driver's timeouts" | interactive server RPCs end with `timeout` after 60 s (`InteractiveDeadline`), long reads without a cancel RPC after 30 min (`LongDeadline`); cleanup after a cancel has `Cleanup.Limit` (60 s); `ArchitectureRulesTests` lists the handlers with their own bound — `tx.commit` / `tx.rollback` among them (8a review: `TxEndLimit` 30 min plus the session's close; a deadline-cut COMMIT said "try again" over an unknown outcome, and a ROLLBACK over 60 s failed while it still held the session) | The command timeout defaults to 0 (none) on SQL Server, PostgreSQL and MySQL, so a locked object or a silent server held the call and its pooled connection for good |
| Execution and Session lifetimes (2026-11-03, 8a review) | every Execution and Session `IAsyncDisposable` (§13 rule 9, CLAUDE.md §4) | neither type is: `ExecutionService` and `SessionManager` own their resources and are `IAsyncDisposable`. An `Execution` is the record of one run (token, the connection it holds under its gate, result-set records grid edits resolve against, cell buffer) and outlives the run until query.close, its tab's close or the watchdog; the run's `finally` returns or discards its connection, releases the session lock and sends `query.done`, and `Close` cancels it and clears its buffer. A `Session` holds no connection of its own unless pinned or session-owned; `CloseAsync` cancels its work, waits for its lock (bounded) and discards that connection; the services' `DisposeAsync` cancels every run and session and closes the pools | Disposing either object outside its service would race the run's own `finally` (a connection closed under a command) or the close's lock; one owner per resource, each path ending in that owner's `finally` / `CloseAsync`, is what the rule asks for |
| Reads on the pinned connection (2026-11-03, 8a review) | catalog reads and row tokens ran on the user's pinned connection unguarded; a deadline cancel there ran as a plain statement | inside `SAVEPOINT querithm_read` … `RELEASE` on PostgreSQL (rolled back to on failure or cancel), the state re-read after a stopped read on every engine, `txLost` when the transaction ended; one extra round trip per guarded read (SAVEPOINT, RELEASE), only while a transaction is open | On PostgreSQL the deadline's cancel (57014) aborted the user's transaction (25P02 on every later statement) with nothing said; on SQL Server with XACT_ABORT ON it rolled the transaction back |
| Closing the window (2026-11-03, H4) | `RunEvent::Exit` sends `system.shutdown` and the sidecar rolls back; nothing asks | the shell holds the main window's close request (`CloseRequested`, and `ExitRequested` without a code while the window is open) and the webview settles every tab as tab close does, confirms unsaved work and writes what waits on its debounce, then answers; the window closes anyway after 3 s without an acknowledgement or on a second request while no dialog shows; two new app commands (`app_close_ack`, `app_close_answer`), **no new capability or permission** (no `core:window:*`: the webview never closes the window itself); an update install allows the close before it restarts | Quitting dropped open transactions, staged grid edits and the last 2 s of typed SQL without a prompt; a hung or crashed webview must never keep the window open |
| Unknown transaction state (2026-11-03, M9) | "unknown" handled like "none" by tab close, bulk close, disconnect, the restart banner, the update dialog and `session.close`; MySQL read an empty performance_schema table as "none" | unknown counts as open in every prompt and at `session.close` (refused unless forced); a successful COMMIT / ROLLBACK that leaves the state unreadable discards the pinned connection; MySQL probes its transaction instrumentation once per connection and, without it, reads the state with a savepoint probe (the audit asked for "unknown" there: the probe can tell, and "unknown" would pin every tab and refuse every grid edit on servers with performance_schema off), unknown only with autocommit off or when neither can be read. Round trips per state read (after each run, and a pool return whose state is not known): MariaDB one (`@@in_transaction`); MySQL instrumented one (its transaction event) plus the instrumentation probe once per connection; MySQL uninstrumented two — `SELECT @@autocommit`, then `SAVEPOINT …; RELEASE SAVEPOINT …` as one command (8a review: was three; autocommit off answers unknown after the first, without a savepoint that would open a transaction). `MySqlTxProbeIntegrationTests` turns the `events_transactions_current` consumer off on MySQL 8.4 and proves open / none both ways | A connection holding a live transaction could go back to the pool, and closing a tab could silently roll back possibly open work |
| Grid Apply cancel and double apply (2026-11-03, H5 / H6 / L15) | a cancelled Apply skipped its rollback; the COMMIT ran on the run's token; no in-flight guard | rollback on every exit before the commit, connection closed when the rollback cannot run; COMMIT under `Cleanup.Limit`; `outcomeUnknown` / `applyFailed` / `cancelled` say what was written; one Apply per staging in flight; DuckDB refuses inside an open transaction up front. No patch id for the sidecar to de-duplicate (the in-flight guard and `outcomeUnknown` cover the cases found; a second webview would need it) | The "atomic" Apply could leave half a patch in a transaction the user did not open, and a retry or a second Ctrl+S duplicated inserts |
| Cancelled after completion (2026-11-03, M10) | Cancelled decided from the token at the end of the run, its first error dropped | Cancelled only when the cancel stopped work still to do (requested while a statement ran — even one the driver then returns normally, MySQL `KILL QUERY` on `SLEEP` — or before a later one); a run that stopped on an internal timeout that is not the user's cancel is Failed | Work that ran (and auto-committed) was reported as cancelled |
| Prod first-run confirm (2026-11-03, L1) | per profile per launch, from the tab's profile snapshot | per target (stored environment, engine, host, port, file, default database, the tab's database); Prod is the stricter of the stored profile and the tab's snapshot; the stored profile the guard reads is kept in memory and dropped on every save / delete (`ProfileStore.Changed`, an epoch so a racing read never keeps a stale copy), so `query.execute` reads no store.db on the RPC thread (8a review: it read it 1–3 times per run) | An edit to Prod did not guard open tabs, and a confirm given for one host survived a change to another |
| Native library extraction (2026-11-03, H7) | `DOTNET_BUNDLE_EXTRACT_BASE_DIR` = `<data dir>/querithm/native` (Phase D3); webview fs write / mkdir on `$DATA/querithm/**` | extracted under `<app local data dir>/native/<version>-<sidecar size>-<mtime>` (Windows `%LOCALAPPDATA%`, so nothing roams); the webview's fs scopes name only its own files (§13 rule 6). At startup, off the startup path, the shell removes the build folders it marked (`.querithm-native`) whose marker is a day old and not locked — each shell holds a shared lock on its build's marker for its life and the sweep takes it exclusively first, so a build still running elsewhere keeps its folder however long it runs (R1-2; the age alone decides where the file system cannot lock) — and `<data dir>/querithm/native` (a real directory only) a week after a newer shell first saw it (`<app local data dir>/native/.legacy-seen`), and only when it can first be renamed away (Windows refuses while a running 0.2.0 engine has a library in it loaded; 0.2.0 takes no lock and loads DuckDB lazily); symlinks are never followed | Script in the webview could replace a native library the next sidecar loads (persistent native code) or plant `known_hosts` entries; Roaming profiles copied the libraries around |
| Control-plane member names (2026-11-03, M1) | `JsonSerializerDefaults.Web` (case-insensitive) for every JSON the sidecar reads | the RPC formatter binds names exactly (`Json.CreateRpc`); stored settings, `store.db` columns and `.qschema.json` files keep the case-insensitive reader (`Json.Create`). Unknown members are still ignored, not refused (`UnmappedMemberHandling` stays default): the shell refuses the dangerous names itself, and refusing every unknown member would fail any caller that sends an extra field (bench scripts, older UI state spread into params) without a gain | The shell strips and injects by exact name; a case-insensitive bind let `FilePath` from the webview reach the import |
| SSH host-key trust (2026-11-03, M2) | `ssh.trustHostKey` records the key it is given | only a key a bastion presented to this sidecar in the last 15 minutes (`PresentedHostKeys`, 32 entries, exact host / port / algorithm / fingerprint, used once) | The webview could pre-trust an attacker's bastion key. `profile.test` still reuses the saved password for an edited, unsaved profile (owner decision 2026-11-03) |
| Dialog Enter key (2026-11-03, M19) | Enter confirms the dialog | Enter on a focused button, link, select, checkbox, option or tab activates that control; danger dialogs, the update dialog and Execute procedure are `alertdialog`s that open on Cancel (Later) and confirm with Enter only from a text field | Enter on a focused Cancel confirmed, and a danger dialog opened on itself, so Enter right after it opened disconnected, deleted or installed |
| Data-plane socket (2026-11-03, L3) | `$XDG_RUNTIME_DIR/querithm-<pid>.sock` (macOS `$TMPDIR`), `/tmp` when unset; the client sends the token to whatever listens | a fresh 0700 folder `querithm-<random>` of the shell's own (in `$XDG_RUNTIME_DIR` only when that is the user's private folder, else in the temp folder; a link, another user's or a group/other-open folder is never used; the path stays under 100 bytes), removed at exit; the token goes only to a peer with this uid and the child's pid (`peer_cred`), on Windows to the pipe server with the child's pid (`GetNamedPipeServerProcessId`; windows-sys feature `Win32_System_Pipes` added, no new crate), and the pipe name has a random part | A predictable path in `/tmp` let another local user bind it first and receive the launch token. The sidecar still deletes and binds the path it is given (the harnesses pass their own) |
| Profile delete (2026-11-03, L2) | sidecar forgets secrets and pools; the webview deletes keyring entries afterwards, errors ignored; sessions stay open | the sidecar closes the profile's sessions (all or none, `profileBusy` while one has an open or unknown transaction or a running query) and the UI settles each tab first as tab close does; the shell deletes `<id>`, `<id>:timed`, `<id>:ssh`, `<id>:ssh:timed` and the memory cache after the delete and reports a failure (`secretsNotDeleted`); the webview deletes no keyring entry itself | A deleted profile kept working sessions, and a keyring the webview could not reach kept its password silently |
| Secrets in kept query text (2026-11-03, L4) | history keeps the statement as typed | the engine's tokens decide which string literals are secrets (secret-named words and variables — PASSWORD, OLD_PASSWORD, SECRET, @rmtpassword, PWD … — with or without `=`; MySQL / MariaDB IDENTIFIED BY / AS / USING, REPLACE, SET PASSWORD; DuckDB KEY_ID, TOKEN, SESSION_TOKEN, CONNECTION_STRING; PostgreSQL CONNECTION; SQLite PRAGMA key / ATTACH … KEY; the passphrase / password functions and SQL Server's security procedures) and mask them as `<redacted>` (8a review: was `'***'`, a runnable literal) in history and the monitor's text store; the history's error drops them too; the v5 store step re-masks rows an older build kept (its pre-upgrade `.bak` keeps them). A text with none of the trigger fragments is not tokenized | A password typed in ALTER LOGIN sat in `store.db` and the monitor. Saved scripts and autosave copies are the user's own text and stay as typed Round-3 review 2026-11-26, SQL Server: a secret procedure's argument written as a bare or bracketed name (`EXEC sp_addlogin bob, Summer2026`, `[Tr0ub4dor&3]`) and `PASSWORD = "…"` (QUOTED_IDENTIFIER OFF; the lexer reads `"…"` as a name) are masked too, as are named secret parameters given a bare value (`@passwd = Summer2026`) and every `"…"` after a `SET QUOTED_IDENTIFIER OFF` (Gemini review 2026-11-26), their text also masked in errors; a lexed text too deep to check keeps a placeholder instead of its text |
| Data folder permissions (2026-11-03, L4) | default umask | Unix: `<data dir>/querithm` and `logs/` 0700, `store.db` (+ -wal / -shm) and log files 0600, narrowed at start; Windows unchanged (the profile folder's ACL) | History, snapshots and logs are user data |
| Names in generated comments (2026-11-03, L6) | names interpolated as is (some with `\n` replaced) | `CommentText.Safe` for every name, label or file name inside `--` or `/* */` of a migration, sync, refactor, grid-change, import or scripting output: CR, LF, NEL, U+2028/2029 and other controls become spaces, `*/` and `/*` are split. PostgreSQL / DuckDB tokens end a line comment at CR as the servers do | A table named `x⏎DROP TABLE …` turned the rest of its name into a statement of the script |
| Literals in previews and scripts (2026-11-03, L7) | PostgreSQL `'…'`; SQL Server numbers checked with `double.TryParse` | PostgreSQL text with a backslash is written `E'…'` with backslashes doubled (one reading whatever `standard_conforming_strings` is); SQL Server writes a number bare only in a strict ASCII grammar (exponent for float / real only; for decimal / numeric / money an exponent form such as `1E5` is written out exactly as the plain number, digit by digit, and the apply's parameter reads it the same — 8a review: `'1E5'` failed as varchar to numeric), anything else — NaN, Infinity, other digits — quoted; MySQL (hex for a backslash), SQLite and DuckDB already met both | A backslash ended the literal early on a server with `standard_conforming_strings=off`; NaN went bare into the script |
| Rename to a keyword (2026-11-03, L9) | SQL Server / PostgreSQL left a regular new name bare | SQL Server brackets a name ScriptDom's lexer does not read as a plain identifier (reserved keywords); PostgreSQL quotes reserved, type/function-name and column-name keywords and any name not lower case; MySQL already did; SQLite and DuckDB have no rename (no reference finder) | `user`, `order`, `select` came out bare and broke the rewritten definitions |
| Bench hooks and engine override in release (2026-11-03, L10) | `bench.synthetic` always registered; `?bench` honoured in the shell; `QUERITHM_SIDECAR` honoured by every shell | `bench.*` is registered only when the sidecar starts with `QUERITHM_BENCH=1` (set by `scripts/bench/run.mjs`, the dev bridge under `pnpm bench` / smoke, and the app bench); `?bench` works in the browser only; `QUERITHM_SIDECAR` only in a debug shell (the harnesses use it for the dev bridge, never for the release shell). Hover markdown escapes server names and is untrusted, without HTML | A release run answered a million-row synthetic stream to any caller, and could be pointed at another engine binary that receives every injected secret |
| Npgsql data sources (2026-11-03, L19) | one per connection string (password included), kept forever | keyed by profile id and the connection string without its password (8a review: the profile joined the key, so two profiles with the same settings never replace each other's entry); the password is not in the source at all — a password provider sends the entry's current one at each open, so a changed password or a refreshed Entra token (new every time) updates the entry instead of building a source per token; `IDbProvider.ForgetConnections` drops a profile's sources with its pools (disconnect, delete, a changed secret or setting); at most 64, least recently used first; a dropped source is disposed only when its last connection closes (a lease per connection, released on close or a failed open — disposing it under an open connection failed that connection's next command) | Every password ever typed stayed in a dictionary key for the process's life |
| Render errors (2026-11-03, M17) | none: one render exception blanked the window | an error boundary per Dockview panel and tab header, per bottom-panel view and around the Explorer, plus a root boundary; reports go to the sidecar log through `system.reportError` (quoted text masked, fields capped, 20 per 10 minutes per window, 50 logged per sidecar) | One panel's bug no longer takes the app down, and it leaves a trace on the user's machine |
| Engine that does not start (2026-11-03, M18) | `sidecar::start(...)?` in setup: the app aborted with no message | the window opens; the supervisor keeps `failed` and the reason (`sidecar_status.detail`); the boot screen shows it with **Restart engine** instead of the in-app banner, since without the engine there are no profiles or settings to show a shell around; a mid-session failure keeps the banner. A panic hook writes a crash record to the shell log | An antivirus quarantine of the unsigned sidecar made the app vanish silently |
| Logs (2026-11-03, M21) | one `sidecar-YYYYMMDD.log`, the newest 7 kept, decided at start, no size cap; relayed sidecar stderr to `eprintln!` only | sidecar `sidecar-YYYYMMDD-<pid>.log` (per process) and shell `shell-YYYYMMDD.log` (shared, O_APPEND), 5 MB parts, files of the last 7 days, at most 14 per kind; release sidecars run with `QUERITHM_LOG_STDERR=0`; crash handlers in both processes; `system.logTail` and Settings → About "Copy diagnostics" | Two instances overwrote each other's lines in the shared sidecar file (.NET tracks its own write offset); Windows release builds discarded stderr; a log storm had no bound |
| Damaged or old store (2026-11-03, M22) | an unreadable `store.db` failed every start; no copy before a migration | `LocalStore.OpenOrRecover` sets a damaged file aside and starts fresh (told once via `system.notices`); `store.db.v<N>.bak` before a migration (newest 2); `BEGIN IMMEDIATE` for the migration; quick_check only after a failed open (52 ms on a 29 MB store, warm cache) | Profiles and history were unreachable with no way out; an upgrade had no way back |
| Toast timing and screen readers (2026-11-03, M20) | toasts dismissed after 4 s (8 s for errors), a click on the toast closed it, no live region | the Announcer reads toasts (assertive for errors and warnings) and new banners; 5 / 10 / 15 s plus 50 ms a character past 80, at most 30 s, paused while hovered or focused; a Dismiss button; identical toasts joined (§12) | WCAG 2.2.1 (timing adjustable) and 4.1.3 (status messages): errors vanished before a slow reader finished them and were never heard |
| Profile address check (2026-11-03, L25) | any port and host reached the driver; the editor's Host and Port had no label; errors were toasts | `ProfileRules.Check` refuses a port outside 1–65535 and a host (or SSH host) longer than 1,024 characters or with control characters, for every server engine, at `profile.save` (`invalidProfile` with `data.field`), `profile.test` and `session.open`; the editor labels Host and Port and shows each problem at its field; an empty host is sent as none, which every server provider takes as `localhost` (W9: the editor had required one, so a profile saved without a host could not be saved or tested again) | A port of 0 or 70000 failed only at connect time (and a negative one became a huge `uint` for MySQL); an empty port is still the engine's default and an empty host the driver's |
| Interface scale (2026-11-03, L26) | no UI zoom; `zoomHotkeysEnabled` off | the webview's page zoom from a setting (90–150 %) and Ctrl+= / Ctrl+- / Ctrl+0; capability `core:webview:allow-set-webview-zoom` added (the only permission beyond `core:default` and the dialog / fs set); on WebKit `devicePixelRatio` is reported times the scale | `zoomHotkeysEnabled` injects a window-wide Ctrl+0 / Ctrl+wheel listener that would reset the zoom where the grid's Ctrl+0 sets NULL and keeps no saved level; CSS `zoom` on the root breaks popup positions (Chromium) or pointer coordinates (WebKit). Gaps in §12 |
| Restart banner wording (2026-11-03, L32) | "Connections were restored; nothing was lost." whenever no transaction or in-memory database was lost | the banner also names interrupted tool runs, stopped traces and debugging sessions, and says connected tabs get a new session (temporary tables and session settings gone); "no work was lost" only when no tab had a session or a running query | A killed statement, a temp table or a running trace was lost while the banner said nothing was |
| Product description (2026-11-03, L32; Oracle 2026-11-22) | "Lightweight SQL IDE for SQL Server and PostgreSQL", also on the welcome screen; the empty Explorer named SQL Server and PostgreSQL only | "SQL IDE for SQL Server, PostgreSQL, MySQL / MariaDB, Oracle, SQLite and DuckDB" in `tauri.conf.json`, `package.json` and `Cargo.toml`; in the webview, the welcome screen, the empty Explorer and the Connect dialog's first run build the list from the engine table (`engines.ts`: `listLabel`, `engineNames`, servers then files), so a new engine is named everywhere at once | Four more engines ship (Oracle left the hidden-engine flag 2026-11-15), and "lightweight" had no measurement behind it (CLAUDE.md §4) |
| Autosave and two windows (2026-11-03, M23) | `workspace.json` and scripts written in place, errors ignored; a second window restored and rewrote the same tabs | temp file + rename (`fs:allow-rename` on `$DATA/querithm/scripts/*`), `workspace.json.bak`, "Recover N unsaved scripts" (`fs:allow-read-dir` on `$DATA/querithm/scripts` only), a rate-limited warning; the first instance owns the workspace (`instance.lock`, std `File::try_lock`, hence `rust-version` 1.89) and a later one starts with a new tab — no single-instance plugin (owner decision: several instances stay allowed) | A crash mid-write or a parse failure silently emptied the restore; two windows overwrote each other's tabs and scripts |
| Server messages (2026-11-03, M13) | one `query.message` notification per server message into an unbounded queue; the webview copied the whole log per message (to its 20,000 cap) and rescanned it per error | `query.messages` batches (at once after a quiet 100 ms, else every 100 ms or 500 messages, flushed before each result set, plan and end); 20,000 server messages per run, then one "N more … were not shown" line; the host's queue bounded at 10,000 (detail kinds dropped past it, lifecycle never); the webview appends in place and marks errors once per batch (§5) | A PRINT / RAISERROR loop or thousands of failing statements cost one notification and one O(n) copy each (O(n²) per run); §14 #36 measures the flood |
| Stdin writer (2026-11-03, M8) | each RPC wrote its line to the sidecar's stdin under a `std::sync::Mutex` inside the async command | a writer thread fed by a bounded queue; a line not written within 10 s is failed, a write stuck 10 s refuses new calls, and the ping shares the queue (§4 step 3) | A sidecar that stopped draining stdin with more than a pipe's 64 KB pending blocked tokio workers in `write_all`, so the health check could not run and every other command starved. Per call this adds one channel send and a thread wake-up on the typing / completion path (§14 #5) |
| Integration tests without the fixture (2026-11-03, M16) | gated tests began with `if (!TestHost.IntegrationEnabled) return;` and reported Passed | `[IntegrationFact]` / `[IntegrationTheory]` (`sidecar/Querithm.Tests/IntegrationAttributes.cs`) set `Skip` unless `QUERITHM_IT=1` (plus `QUERITHM_IT_LONG` / `_DISRUPTIVE`, `QUERITHM_PERF`, `QUERITHM_SOAK_MINUTES` where a test needs them, `LinuxOnly` for container addresses); `MonitorBench` uses `[OptInTheory("QUERITHM_BENCH_MONITOR")]`. `dotnet test` without the fixture reports 256 skipped entries — the 370 cases that used to pass without running (a skipped theory is one entry) — and no test that ran is skipped | A skipped test that reads as passed overstates what was checked; xunit 2.9.3 has no dynamic skip and no package is added |
| Fixture credentials (2026-11-03, L33) | the fixture passwords repeated in the bench, smoke and loader scripts, `TestSupport.cs` and the SSH tests | only in `scripts/bench/docker`: `compose.yml` (the engines' passwords; the bastion's as the `ssh` service's build arg `SSH_PASSWORD`, which `sshd.Dockerfile` takes as `ARG`) and `ssh/test_rsa_pass.passphrase`; JS reads them with `scripts/fixture/fixture-secrets.mjs`, the tests with `FixtureSecrets` (or `QUERITHM_IT_<MSSQL\|PG\|MYSQL\|SSH>_PASSWORD`); `FixtureSecretTests` fails if a value appears anywhere else in the repository | CLAUDE.md §3: only the documented fixture files may hold them |
| DuckDB open gate (2026-11-03, L20) | one process-wide gate around every DuckDB open, configure and audit | a gate per file entry: opens of one file wait for each other (the first configures and locks the instance the next inherits), other files and `:memory:` (a database per connection, no shared DuckDB.NET instance) open meanwhile; the entry is reserved under a short lock before the open, so the one-mode-per-file and case-variant refusals hold for opens in flight | A slow open (a large file's audit, a slow disk) of one file held every DuckDB tab, in-memory ones included (CLAUDE.md: no lock across a driver call it does not need) |
| Data compare sizes (2026-11-03, L21) | diff batches of 1,000 rows whatever their size; up to 4 kept comparisons × up to 1,000,000 kept differences | a batch flushes at 1,000 rows or 4 MB (`ResultSetEncoder.MaxBatchBytes`, as query batches); each comparison keeps differences up to 64 MB (estimated managed bytes, `DefaultKeptBytes`, 256 MB for the 4 kept) or Keep, whichever first; the rest are counted, the progress says which limit stopped it (`kept`, `truncatedNote`) and the sync script covers what was kept | One compare of long values could reach the 256 MiB frame cap, and 4 × 1M kept rows of text could hold gigabytes |
| Import commit outcome (2026-11-03) | a COMMIT of the import's own that failed was reported like any error | a COMMIT cut short reports `errorCode: "outcomeUnknown"` and the wizard refuses a blind retry into that table (§7 Import); a COMMIT that found its transaction already rolled back (SQLite / DuckDB `NoTransactionOpenException`, 8a review) is a known "nothing was written"; `LoaderCommitFileEngineTests` covers both native loaders' commit paths | A retry after a commit that did go through loads the rows twice |
| Import limits (2026-11-03, L8) | profiling read whatever the file held (whole shared strings, an unterminated quote to the end of the file, a profiler per JSON key with every earlier row replayed) | the caps in §7 Import, each refused with the limit named (8a review: 64 Mi characters per value and 128 Mi per record instead of the grid's 1 Mi and 64 Mi; shared strings sized to memory, 128–512 MB, with CSV as the way out; tests scale the limits down per flow, `ImportLimits.Scale`) | One crafted file could exhaust the sidecar's memory during inspection |
| History retention and previews (2026-11-03, L17) | history kept forever; list and search returned whole texts | 90 days / 50,000 entries by default (§8, history dialog), passes in the background; previews of 500 characters, `history.get` for one whole text; store v5; the first pass that deletes entries says so once, naming the setting (`historyPruned` notice, `system.noticeAdded`, contract 1.18.0, 8a review) | The store grew without bound and the history dialog received up to 300 whole scripts per keystroke |
| Keyring cache lock (2026-11-03, L22) | one async mutex over the credential cache, held across the OS keyring call | a slot per account: the map's lock is held only to find a slot; a slot's lock is held across that account's keyring calls, so two callers of one account share one read (one unlock prompt) and other accounts never wait for it | An unlock prompt left open held every connection's credential lookup |
| Monaco editors (2026-11-03, L23) | one shared Monaco instance, `setModel` on tab switch | one shared editor per visible Dockview group (normally one), `setModel` on tab switch; models per tab, disposed on close (§12) | A split shows two tabs at once; each visible group needs its own editor, still never one per tab |
| Private Monaco API (2026-11-03, L23) | — | the one internal read (`CodeEditorWidget._contextKeyService`, key `suggestWidgetVisible`: Monaco 0.52 has no public way to ask whether the suggest widget is open) lives in `src/editor/monacoInternals.ts`, answers false when it is missing, and its test fails on the bundled Monaco sources when a rename lands | Tier-2 completion merges late items into an open list; an upgrade must not break it silently |
| Trim warnings (2026-11-03, L23) | `SuppressTrimAnalysisWarnings=true` hid every trim warning, new ones included | still suppressed in the build (SMO, SqlClient, StreamJsonRpc warn and are rooted, TrimMode=partial unchanged); CI's linux-x64 release-smoke publishes once with them shown and fails when there are more than `scripts/trim-warnings-baseline.json` lists (45 on 2026-11-03, positions and machine paths normalised; `node scripts/trim-warnings.mjs --update` after a justified change) | Failing on all existing warnings is not possible without replacing those libraries; a count that may only fall keeps regressions visible |
| Dev bridge relay (2026-11-03) | `scripts/dev-bridge.mjs` buffered frames of any length, paused at 8 batches with no stale guard, never answered `0xFE`, left an entry on discard after the end | `scripts/dev-bridge-relay.mjs` with `ipc.rs`'s constants and rules (§5); its test checks the constants against `ipc.rs` | The UI smoke and the browser dev mode ran a relay the app does not have |
| Quitting never dead-ends (2026-11-03, W1 / W4 / R1-8) | a failed COMMIT / ROLLBACK, or an engine that was down, kept the window open at every close; a query that did not stop in 10 s quit without the staged-edits prompt; a close during an update install exited mid-install | with the engine `dead` / `failed` no transaction prompt (the tabs' sessions are dropped and the loss named on `failed`); a failed COMMIT / ROLLBACK asks **Quit anyway (the server rolls back)**; staged grid edits of a query that will not stop are named before they go; a close while an update installs asks first (Keep waiting / Quit anyway) — in the webview, so `src-tauri` gains nothing | Only killing the process got out of the first; the others lost work or could leave a half-written AppImage |
| Interface scale at start (2026-11-03, W8) | the setting (store.db, through the engine) applied once loaded | the scale last applied is also kept in the webview's `localStorage` (`querithm.uiScale`, one number, not user data) and applied before the first render; the setting stays the source of truth. Known gap: under WebKit the patched `devicePixelRatio` and `(resolution)` media queries disagree at a scale other than 100 %, so Monaco misses a move to a monitor with another ratio until reload (minimap and overview ruler only) | The window jumped from 100 % to the saved scale once the engine answered; making the two agree would mean patching `matchMedia` |
| Second windows' recovery copies (2026-11-03, W5) | the owner offered every copy no saved tab named | a second window keeps `scripts/<window>.live` fresh (60 s; listed before a copy is written) and removes it when it quits; the owner skips copies a beat younger than 3 min lists and removes older beats | The next owner offered a running second window's copies as orphans and Recover deleted them; a subfolder would need a new fs scope, a beat file in the same folder needs none |
| Engine stdin deadline at start (2026-11-03, R1-1) | the 10 s write deadline and the stall refusal from the first request | armed by the engine's first reply | A first start that extracts natives or is scanned took over 15 s: restored tabs' requests failed "not sent" and later calls `sidecarDown` while the status said running |
| Fresh start (2026-11-03) | one repository and version line from the first commit | **Owner decision:** the code moved to a new repository with a single starting commit and the version restarts at 0.1.0, with a new updater signing key; the earlier private line (0.1.0–0.2.0) is retired and its releases were withdrawn. Version numbers before this row ("since 0.2.0", "builds up to 0.2.0") refer to that earlier line. Earlier installs do not update to the new line (different key, lower version): they are uninstalled and the new build installed | Publish the source without the earlier history; the repository switches between public and private, so the controls in §13 must hold in both states |
| minimatch advisory (2026-11-04) | no known-vulnerable package | `minimatch` is forced to 11.x by a pnpm override (`pnpm-workspace.yaml`) although linaria (glide-data-grid → linaria) asks for ^9: GHSA-g3hv-75wg-m249 (moderate, glob-pattern amplification) is fixed only in 11.0.1. linaria calls only `new Minimatch(pattern).match(path)`, which 11.x keeps (CommonJS build included); it runs at build time and is not in the webview bundle | Revisit, and drop the override, when glide-data-grid moves to a linaria that asks for 11.x |
| glib advisory (2026-11-04) | no known-vulnerable package | `glib` 0.18.5 (GHSA for `VariantStrIter` `Iterator` / `DoubleEndedIterator` unsoundness, moderate; fixed in 0.20) stays: tauri 2.12 / wry 0.57 / tao / muda pin `gtk` ^0.18 (Linux GTK3), and glib 0.20 does not link with it. Checked: no crate in `src-tauri`'s dependency tree calls `Variant::array_iter_str` / `VariantStrIter` (the only path to the unsound code), and Querithm's Rust code does not use glib | Upgrade when tauri / wry move past gtk 0.18; until then the alert is not reachable |
| Test time limits on slow runners (2026-11-04) | fixed test time limits | Upper-bound waits and "finished within" budgets in the unit / file-engine suite go through `Querithm.Tests.TestTime` (`QUERITHM_TEST_TIME_SCALE`, default 1, clamped 1–10; never production constants, lower bounds or settle delays). The macOS Intel runner (`macos-15-intel`) runs at ×4 in release.yml and in ci.yml's `test` matrix, which now includes it: the v0.1.1 osx-x64 release job failed twice on different timing-only tests (a 30 s wait over 65,540 result sets that takes 3 s here; a 750 ms completion guard at 994 ms) while every other platform passed. Panel of three reviewers (release, test reliability, product): 2–1 for scaling over skipping timing tests on release jobs, because the release job is the only place the osx-x64 suite runs | Every wait stays bounded; a 10× slowdown still fails at ×4; real targets stay with `pnpm bench` (§14) |
| Grid-edit audit (2026-11-04) | editability from driver / AST column origins and the cached keys alone | (1) result indices live on the execution, so a SQL Server batch that fails after streaming a set never hands its index to the next GO batch; (2) `IDbProvider.ResultEditRefusal` names shapes whose origins cannot name the row shown — a table read twice (self-join, subquery, CTE) or a set operator — from ScriptDom (SQL Server) or the engine's tokens (`ResultShape`: PostgreSQL, SQLite, DuckDB; never a regular expression), and SQL Server refuses an unqualified name that exists in several schemas instead of assuming `dbo`; (3) a MySQL / MariaDB table whose engine has no transactions (`information_schema.ENGINES.TRANSACTIONS`) is read-only; (4) a partial / filtered, expression, disabled or invalid unique index is never a row key; (5) SQLite row checks send at most 500 keys per statement (`IDataEditDialect.MaxRelationRows`). The two catalog flags are `internal` properties of `SnapObject` / `IndexInfo` (Contract `InternalsVisibleTo` Core and Tests), persisted in store v6 | Each could make an edit update another row than the one shown, or report "nothing was written" after writing; the flags are sidecar-only, so the UI contract (`contract.ts`) is unchanged. The shape check is conservative: a table named twice anywhere in the statement refuses editing even where the outer rows would be exact |
| Profile editor layout (2026-11-05) | a 1040 px dialog: an Identity side panel (name, environment, engine, group), Connection / Advanced tabs, a Manual / Connection-string mode switch; a new profile started as SQL Server on Dev | one 720 px column in reading order (server type → host / port / database or the file → environment → sign-in → name and group → folded Encryption, SSH tunnel and Timeouts rows), chosen by a seven-designer review with a devil's advocate. **A new profile preselects neither the server type nor the environment** (a preset or a duplicate keeps its type); Save lists what is missing. The server type is a searchable list grouped into server and file engines, with the most recent types as shortcuts. The environment is a five-option radio group; a group's default fills only an environment nobody chose (before, picking a group overwrote a chosen one), and a host or database word meaning Production (`prod`, `prd`, `live`) only *offers* Prod, never picks anything (a tunnel or port-forward makes Prod look like localhost). On Prod a transport that is not encrypted or does not check the certificate needs a tick where it is chosen (not asked again for a saved profile whose transport is unchanged); lowering a saved Prod profile asks first. The folded rows show their state in one line from `transportSummary`, the only place that decides it, and open by themselves on a warning. A pasted connection string is read once into the fields (masked while in the box, cleared after; text left in the box is read by Test and Save) instead of a parallel mode; a string pasted into Host is held in that box, not applied. Forget (the saved password, the tunnel's secret) takes effect on Save, so Cancel keeps it; Esc, Cancel and a click outside ask before typed changes are dropped; the name follows host / database (or the file) until the user types one. The SSH-agent sign-in is no longer offered (still listed for a profile that has it). Verification pass (2026-11-05): PostgreSQL's default Require (encrypted, certificate not checked) is asked about on Production like MySQL's Require, though not flagged elsewhere; SQL Server Strict counts as checked even with Trust server certificate (SqlClient validates under Strict); a saved password is never reused as an access token or the reverse (nor an SSH password as a key passphrase); an emptied secret box keeps the saved secret; a tunnel needs its bastion and user before Test or Save; secret boxes are uncontrolled so a password or pasted string never becomes an HTML `value` attribute; a keyring failure after a new profile was created keeps that profile's id, so Save again updates it instead of creating a second one. The sidecar contract is unchanged | Fewer wrong profiles: Prod saved as Dev through a silent default, warnings hidden on a tab never opened, a string and fields that disagreed about what was saved, a secret deleted by a click that Cancel did not undo |
| Connection verification fixes (2026-11-05) | SQL Server remembered Strict (TDS 8) as unsupported after any failed open, for the session, also for unsaved profiles (id ""); a Test against an unreachable SQL Server took two full timeouts and named pipes ignored Connect Timeout ("A task was canceled." after ~20 s) | Strict is remembered as unsupported only when Strict failed and the Mandatory retry then succeeded, per saved profile, for 1 h (cleared with the profile's connections); "nothing answered" errors are not retried; the whole open is bounded by the connect timeout + 2 s and fails as "Could not reach SQL Server at host:port within N s". An encrypted SSH key with a missing or wrong passphrase fails as `sshNeedsSecret` / `sshKey` instead of the cipher's text | A server that was down for a moment lost Strict for the rest of the session; the error said nothing about the host |
| Security review (2026-11-05, 10 reviewers) | — | Fixed with regression tests: a saved password is never sent to settings it was not saved for (the editor asks again and Save removes it after a server, sign-in, TLS or tunnel change; `profile.test` refuses a stored id with another endpoint); pools come from the stored profile only (PT10-1); a password the server refused is removed from the keyring when the user gives up; strict RPC input: malformed JSON-RPC answered, not fatal; enums exact names only; profile ids assigned by the sidecar; option keys allowlisted; text sizes and invisible / bidi characters refused in names, hosts and users; local CA / key paths only; timeout ranges on save; unicode-aware SQL lexers matching each engine (a NBSP or `€` can no longer hide a missing WHERE from the destructive guard); SQLite `temp_store` refused; SQLite and DuckDB refuse a NUL in SQL; pasted certificate overrides (`HostNameInCertificate`, `sslrootcert`, `SslCa`) and failover host lists are explained in notes; MySQL version text reduced to the version; SSH without SHA-1 / CBC / compression; server, profile and database names shown with invisible characters escaped; secret boxes never written to HTML attributes; log scrubber and history redaction cover more shapes. Rust-shell hardening (endpoint-bound injection, `:` refused in ids, native host-key confirmation, params checks) is drafted as a patch, not applied: no Rust toolchain was available to build it | Each was confirmed by a proof-of-concept test before it was fixed |
| Windows engine packaging (2026-11-09) | The self-contained sidecar is one compressed single-file executable on every platform; its file properties are the .NET defaults (version 1.0.0.0, no product or company) | On Windows the sidecar is published uncompressed and every build carries Product/Company "Querithm", a description, the copyright and the app version read from `tauri.conf.json`; the shell's installers name the publisher and copyright (`bundle.publisher`, `bundle.copyright`). CI checks the Windows file properties in release-smoke. Measured on win-x64 (2026-11-09, cross-published on Linux): the engine is 43.5 MB compressed and 103.6 MB uncompressed, and 38.1 MB vs 38.0 MB after gzip -9, so the installers, which compress their files, stay about the same size (metric 17); the installed engine grows by about 60 MB | Windows Security stopped the unsigned app for users; a compressed self-extracting executable without file properties is a pattern its heuristics flag. Code signing (SignPath Foundation, docs/code-signing.md) is the lasting fix; this lowers the risk until then and stays useful after |
| SQL Server opens (2026-11-09) | `SqlConnection.OpenAsync` with SqlClient pooling off (Core pools, §6) | The provider runs the synchronous `Open` on a thread of its own and awaits it with the caller's token and its open timer; an open given up on is disposed when the dial ends | SqlClient's OpenAsync without pooling runs only 2 x CPU opens at once per process and queues the rest behind them, each queued open failing after its Connect Timeout with "too many simultaneous non-pooled connection attempts". A dial to a server that never answers kept its slot for the OS connect timeout (minutes on Linux) after Querithm gave up, so a few tests of a wrong address blocked every other SQL Server connection (seen in CI as MonitorMatrixTests C2/C3; probed on SqlClient 6.1.7 with 1 CPU: the async open failed, the sync one connected). Regression test: SignInMatrixSqlServerTests.Dials_to_a_silent_server_do_not_hold_up_other_opens |
| Oracle network configuration (2026-11-10, D4 S03, owner decision O1 default) | a driver reads `TNS_ADMIN` / `sqlnet.ora` / `tnsnames.ora` | ignored: Querithm writes the whole connect descriptor (one address, `SERVICE_NAME`, or `SID` only through the profile option `oracleSid`) and names an empty Querithm-owned folder (`<appDataDir>/querithm/oracle/tns-admin`) as `TNS_ADMIN`, which outranks the environment variable and the application folder; a file found in it is refused, not read. A pasted TNS alias is refused with the reason; `TNS_ADMIN`, `WALLET_*`, `TOKEN_*`, `Proxy *` and `DBA Privilege` in a pasted string are named as not applied | A connection works the same on every computer, and a local `sqlnet.ora` cannot turn off the server-name check or add a wallet sign-in behind the profile's back (§13 rule 2) |
| Oracle TLS modes (2026-11-10, D4 S03) | every engine maps every `TlsMode` | Default / Verify full / Strict → TCPS with `SSL_SERVER_DN_MATCH=TRUE` (port 2484 by default); Verify CA → TCPS without the name check (warned); Disable → plain TCP (1521, warned downgrade). Require / Mandatory / Prefer / Optional and "trust server certificate" are refused with the reason. A profile's CA file becomes a PEM trust wallet (`ewallet.pem`, certificates only, no key) under `<appDataDir>/querithm/oracle/trust/<hash>` | ODP.NET always checks the chain over TCPS (there is no "encrypt without checking") and Oracle has no opportunistic TLS; a PEM wallet is how the managed driver takes a custom CA |
| Oracle identity (2026-11-10, D4 S03) | §6 rule 7: identity from the engine's own session view | the SID from `SYS_CONTEXT('USERENV','SID')` (no grant); `SERIAL#` + `LOGON_TIME` from `V$SESSION` when granted. Without the grant (ORA-00942 / 01031) the connection is registered unidentified — it serves queries, kills are refused while it is open — the §16 unidentified degradation. Only the identity part of `IActivityProvider` exists until D4 S12; the monitor is refused (Feature.Monitor) and the blocking banner reports itself unavailable | A reused SID cannot be told apart without `SERIAL#`; least-privileged accounts (the fixture's `querithm_app`) cannot read `V$SESSION` |
| Oracle transactions (2026-11-10, D4 S03, D0b) | begin by SQL (`BEGIN` / `START TRANSACTION`) | `OracleConnection.AutoCommit = false` plus `DBMS_TRANSACTION.LOCAL_TRANSACTION_ID(TRUE)`, which makes the server allocate the transaction at once; the state is whether the server holds a transaction id, so a typed COMMIT / ROLLBACK, a PL/SQL block's COMMIT and DDL's implicit commit all end the explicit transaction and return the connection to autocommit. COMMIT / ROLLBACK are sent as statements (cancellable); a COMMIT with nothing open throws `NoTransactionOpenException`. No release savepoint (Oracle has none). A read-only transaction holds no id, so it is tracked by the begin itself until it ends | ODP.NET autocommits every statement outside a transaction and has no SQL "begin"; an Oracle transaction otherwise starts only at its first change, so "begun, nothing changed" and "ended by a typed COMMIT" would look the same. A PL/SQL `BEGIN` block is a block, never a transaction begin |
| Oracle cancel (2026-11-10, D4 S03) | §7 step 4: a cancel the server never acknowledges ends in closing the connection | `OracleCommand.Cancel` (a break on the command's own connection; ORA-01013, the connection stays usable); `CloseAbortsCommand` stays false, so such a run is reported to the user with the way out, as for PostgreSQL and MySQL | Measured on the fixture: `Close()` under a running `DBMS_SESSION.SLEEP(30)` returned only when the block ended (28.5 s, 3 of 3). The break itself lands in 4 ms on a busy PL/SQL loop; `DBMS_SESSION.SLEEP` notices it only between its sleep intervals (4.5–5.9 s) |
| Oracle databases (2026-11-10, D4 S03) | `ChangeDatabaseAsync` switches database | the service (or PDB) is the connection target: `ListDatabasesAsync` returns that one service, `CurrentDatabase` its name in upper case, `ChangeDatabaseAsync` does nothing for the same service (names compared case-insensitively: the listener reports `freepdb1` for a profile's `FREEPDB1`) and refuses any other with the reason. Servers older than 19c are refused at open with the version found | Schema selection (`CURRENT_SCHEMA`) is not database switching (D4 README); 19c is the oldest release in Oracle support |
| Oracle fixture start (2026-11-10, D4 S03) | the image's `ENABLE_TCPS` and `scripts/setup` (S01) | `scripts/bench/docker/oracle/startup/00-tcps.sh` runs the image's `configTcps.sh` once (CN=localhost, 2484) and `01-users.sh` is idempotent, both as startup scripts | The Free image ships an already-created database, and its setup scripts and TCPS step run only right after it creates one: S01's fixture never had TCPS or its test users (found when S03 first ran it) |
| Oracle column types (2026-11-10, D4 S04) | the encoder maps a column from the reader's CLR type and `DbColumn` (precision, size), the provider adjusting it with `GetColumnHint` | `IDbProvider.DescribeColumns` (default: none) gives a `ColumnShape` per column, read from Oracle's schema table, which the encoder takes over the reader's type (§5 "Oracle"). DATE / TIMESTAMP(≤ 6) go through a microsecond reader of their own (`ColumnShape.TimestampMicros`), TIMESTAMP(7–9) and WITH TIME ZONE through exact text | ODP.NET reports no type, precision or scale in `DbColumn`, and its CLR types lose data: NUMBER(p ≤ 15) as Double, INTERVAL DAY TO SECOND(9) overflows `GetValue`, a BC DATE throws in `GetDateTime`, and `OracleDate.ToString()` follows NLS (`01-JAN-01` for 4001 BC). BC years show in ISO numbering (Oracle −4000 = −3999), the same day |
| Oracle LOB and LONG reads (2026-11-10, D4 S04) | `GetTextReader` / `GetStream` stream a large value; `CommandBehavior.SequentialAccess` | CLOB / BLOB through `OracleClob` / `OracleBlob` read up to their length (never one read past it); `InitialLOBFetchSize` 4 KB, `FetchSize` 1 MB; LONG / LONG RAW fetched inline (`InitialLONGFetchSize = -1`), so a LONG is read whole before the 1 MB cut | ODP.NET's `GetTextReader` and `GetStream` buffer the whole value. Measured on the fixture (5,000 × 200-character CLOBs): 3.4–3.6 s through the locator with the trailing read, 80–90 ms reading to the length, 44–63 ms with `GetString` at 4 KB (`GetString` would materialise a 50 MB value). Without an inline LONG fetch the driver needs the row's ROWID in the select list. Fetch sizes: §14 metric 11b row |
| Oracle compile errors (2026-11-10, D4 S04) | an error raised by the driver fails the batch and (StopOnBatchError) stops the script | a `CREATE` of a PL/SQL unit (or a FORCE view) is followed by a read of `ALL_ERRORS` for it (`IDbProvider.AfterBatchMessagesAsync(connection, batchText, ct)`); each error is an Error message at its script line and column, a warning says the unit was created invalid, the run ends Failed and the script goes on (the unit exists), as SQL*Plus does. Core now treats an Error message read after a batch like a raised one (run Failed, first error with its editor line) | ODP.NET returns success for ORA-24344 ("success with compilation error") and raises nothing. A trigger's lines count from its PL/SQL block (DECLARE / BEGIN), other units' from the CREATE's kind keyword |
| Oracle DBMS_OUTPUT (2026-11-10, D4 S04, O5) | — (SQL Server PRINT and PostgreSQL NOTICE are pushed by the driver) | server output is a session setting (`ExecuteOptions.ServerOutput`, or `SET SERVEROUTPUT ON / OFF` in a script, reported as `Classification.ServerOutput` and applied before the batch it precedes); every run applies it to the connection it borrowed (`IDbProvider.SetServerOutputAsync`, one round trip only when the connection's state changes). After each batch `DBMS_OUTPUT.GET_LINES` reads at most 10,000 lines, 200 per call; past that the server's buffer is discarded (DISABLE + ENABLE) and a warning says so | half of the run's 20,000 forwarded messages (MessageBatcher), so the warning and later statements' messages are still shown; the buffer is read only back to the client that asked. Other engines do nothing (the default) |
| Oracle namespaces (2026-11-10, D4 S05) | §8: a database's schemas are every schema in its catalog | the service is the one database; its namespaces are the current schema plus every schema `ALL_USERS.ORACLE_MAINTAINED = 'N'` in which the login can see an object (`ALL_OBJECTS`), and `PUBLIC` for the public synonyms that point into one of them. Packages are listed since D4 S08 (§16 "Oracle packages"); schema and database triggers are left out (only triggers on a table or view, under it) | A least-privileged login sees 52,429 objects and 13,556 public synonyms on the fixture, nearly all in Oracle's own schemas (granted to PUBLIC): listing them would bury the user's schema and multiply every refresh |
| Oracle catalog markers (2026-11-10, D4 S05) | §8: one query with each object's `modify_date` / `xmin` | one `ALL_*` query computes each object's marker with `STANDARD_HASH` (SHA-256, the first 60 bits, summed per row so it stays exact) over its columns, indexes, constraints and its triggers' states (a table), its PL/SQL source and status (procedures, functions, triggers, types), text, columns and DDL time (views, materialized views), attributes (sequences, synonyms). Each dictionary view appears once, the statement carries `OPT_PARAM('_optimizer_use_feedback' 'false')`, and the details reads bind their ids padded to 16 / 64 / 256 / 500 | `LAST_DDL_TIME` moves on GRANT and does not say what changed. Hard parses of `ALL_*` queries are expensive (2–4 s on the fixture) and grow with each view reference; statistics feedback re-parsed the stamp query on each of its first runs and failed metric 10 (§14 rows 9.oracle / 10.oracle). The hint names an internal parameter: an Oracle release without it ignores the hint and only the re-parses come back |
| Catalog notes (2026-11-10, D4 S05) | a refresh either succeeds or fails | `IMetadataProvider.Notes(connection)` (default: none) says what the last read could not see; `SchemaSnapshot.Notes` / `MetaUpdatedEvent.Notes` carry it (store v7: `schema_snapshot.notes`), and the explorer shows each as a warning row under the database. An object's own note (`SnapObject.Note`, `obj.note`): Oracle's "invalid", "materialized view", "external table". Oracle: a view the login cannot read (ORA-00942 / 01031, after the stamp query was refused each optional view is probed with a statement that reads nothing) is left out with what depends on it — triggers and tables are then not listed, other kinds fall back to their DDL time — and named in a note; without `ALL_OBJECTS` / `ALL_USERS` the refresh fails | A hardened database revokes some `ALL_*` views from PUBLIC; one unreadable view must not hide the whole schema, and the user must see why something is missing |
| Oracle definitions and row counts (2026-11-10, D4 S05) | §10 definitions from the catalog | `DBMS_METADATA.GET_DDL` with the session's transform parameters set in the same round trip (PRETTY, SQLTERMINATOR, no SEGMENT_ATTRIBUTES / STORAGE); a view that is a materialized view is asked for as one. ORA-31603 (another schema without SELECT_CATALOG_ROLE): PL/SQL from `ALL_SOURCE` as CREATE OR REPLACE … `/` with the owner-qualified name (the source omits the owner, so re-running it would create the unit in the user's schema), a view from `ALL_VIEWS.TEXT`; anything else has no definition. `meta.rowCounts` = `ALL_ALL_TABLES.NUM_ROWS` (object tables included; null before statistics), estimated, with `RowCount.AnalyzedAt` computed against the server's `SYSDATE` (LAST_ANALYZED has no time zone). Dependencies and `GetDefinitionsAsync` since D4 S11 (row "Oracle dependencies and definitions") | GET_DDL is the server's own complete DDL; never `COUNT(*)` |
| Oracle fixture owner schema (2026-11-10, D4 S05) | the fixture's two accounts own every test object | `01-users.sh` also makes `querithm_own` (NO AUTHENTICATION: nobody signs in, no credential) owning `shared_t` / `shared_v` / `shared_p` granted to the two users, plus `CREATE MATERIALIZED VIEW` for `querithm_app` and the directory `querithm_ext` (READ, never read: no file) | a synonym into another schema, a schema-list entry and GET_DDL refused (ORA-31603) need objects in a schema the test users do not own |
| Oracle in the editor (2026-11-10, D4 S06) | statement boundaries and parameters come from the engine's dialect scanner (§15 rule 6) | the webview reads Oracle with its own tier-1 rules (`q'X…X'` / `nq'X…X'` with any delimiter, `:1` / `:"x"` binds, `#` in names, `1..10`) and a TypeScript port of `OracleSplitter` / `OracleLanguageService.Binds` (`src/editor/completion/oracleStatements.ts`) for Execute current statement and the parameter prompt. Both are held to the same answers by one fixture both suites read (`src/editor/completion/__tests__/fixtures/oracle-statements.json`: `oracleStatements.test.ts` and `OracleEditorSupportTests`); the completion reserved-word set is exactly `OracleKeywords` (a vitest reads the C# file). Tier 1's default schema is the signed-in user's (`DialectTraits.loginSchema`: the profile's user name, folded; the service name only without one), so the user's own objects complete bare and others schema-qualified. The Monaco language runs through Monaco's own Monarch compiler and tokenizer in its tests (`oracleLanguage.test.ts`). Folding stays the sidecar's (`lang.folding`, one range per statement or PL/SQL unit) | both run on the cursor or before a run, with no round trip, as on the other engines; a `;` inside a PL/SQL unit must not split it in the editor any more than in the sidecar |
| Oracle formatting (2026-11-10, D4 S06) | §10: sql-formatter formats the whole text (PostgreSQL, SQLite, MySQL, DuckDB) | Oracle scripts are formatted one SQL statement at a time with sql-formatter's `plsql` language (`src/editor/oracleFormat.ts`); PL/SQL units (blocks, `CREATE` PROCEDURE / PACKAGE / TRIGGER / TYPE BODY, `WITH FUNCTION`), SQL\*Plus lines, `/` lines and the comments between statements are kept as written | sql-formatter 15.9 on the whole script glued the closing `/` onto the statement before it (`dual /`: division, and the next unit then ran together with it) and split `CREATE` / `OR REPLACE` across lines; a PL/SQL body is code the user laid out |
| Identifier folding trait (2026-11-10, D4 S06) | `DialectTraits.foldsIdentifiers: boolean` (D0e: lower-case folding only) | `identifierFold: "lower" \| "upper" \| null` and `foldIdentifier(name, quoted, dialect)`; expand-wildcard, highlights and tier-1 signature help fold through it. PostgreSQL is `"lower"`, Oracle `"upper"`, the rest `null` (unchanged) | Oracle folds unquoted names to upper case; borrowing PostgreSQL's folding would have matched `emp` against a catalog `emp` that Oracle reads as `EMP` |
| DBMS_OUTPUT per tab (2026-11-10, D4 S06) | — (S04: server output is a session setting, off until turned on) | `EngineTraits.serverOutput` (Oracle only) shows a "DBMS_OUTPUT on / off" toggle in the tab's Messages pane (before the first run too); every run on that tab sends it as `ExecuteOptions.serverOutput`, **on unless the user turned it off**. `SET SERVEROUTPUT` in a script changes it for the rest of that run only. Other engines send null | output silently dropped is the first surprise in Oracle tools; reading it is one `DBMS_OUTPUT.GET_LINES` round trip after a batch (metric 11b, which sends no option, is unchanged) |
| Error columns (2026-11-10, D4 S06) | errors carry an editor line (`ServerMessage.EditorLine`) | `ProviderMessage.Column` → `ServerMessage.EditorColumn` / `ErrorInfo.EditorColumn` (Oracle parse errors' `ParseErrorOffset`, `ALL_ERRORS.POSITION` for compile errors). Core shifts a column on the batch's first line by where the batch starts on its line; the Messages pane, F4 and the ledger move the editor to line and column, and the error marker starts there | A run of a selection that starts mid-line is not shifted by the selection's own column (the sidecar gets only the selection's first line); selections normally start a line |
| Engine unavailable on this computer (2026-11-10, D4 S06, owner decision O6 default) | an engine is offered or hidden (Phase D merge model) | `EngineTraits.Unavailable` → `EngineInfo.Unavailable`: the picker lists the engine disabled with the reason; the provider's `ValidateProfile` refuses save, test and open with it. Oracle sets it on Intel macOS (`OracleProvider.PlatformRefusal`: macOS and not Arm64). Hidden stays hidden: the reason shows only once the dev setting exposes the engine | ODP.NET Core does not support Intel macOS (§2 row); a visible reason beats an engine that silently is not there (O6) |
| Oracle profile dialog (2026-11-10, D4 S06) | one Database field; the engine's default port | TCPS (Verify full) is the default, Verify CA and TCP (warned: "not encrypted") the other modes; the Port placeholder follows the transport (2484 / 1521) and a TCPS profile on 1521 is told that is usually the TCP listener. "Service name" is required and checked as the sidecar checks it (letters, digits, `_ . $ # -`); "Connect by SID" is the explicit `oracleSid` option. Wallet and OS sign-in are listed under Sign in as not available yet, with the reason. The parameter prompt asks no type for Oracle (values bind as VARCHAR2 text, S04) | the sidecar refuses an empty service only at connect time; the dialog says it at the field |
| UI smoke `--oracle` and in-field buttons (2026-11-10, D4 S06) | one smoke run over every fixture | `node scripts/bench/smoke-ui.mjs <out> --oracle` runs only the Oracle workflow on the Oracle fixture (profile made in the dialog over TCP, PL/SQL with DBMS_OUTPUT and a `:bind`, a compile error's line / column, Cancel of `DBMS_SESSION.SLEEP`, the explorer). Until 2026-11-15 `--oracle` exposed the hidden engine and the default run checked that the picker did not offer Oracle; since then both runs use a default build and check that it does. The layout audit accepts a button marked `data-layout-adornment` inside the field beside it (the password box's show / hide), nowhere else | the default run needs the SQL Server / PostgreSQL / MySQL fixtures and must keep Oracle hidden; the in-field button sits in the field's reserved padding by design, first audited when a server profile's dialog was shot |
| Oracle Verify full through an SSH tunnel (2026-11-11, D4 S07) | §13 rule 2: the driver checks the certificate against the server name (PT5-4: through a tunnel, the real name) | ODP.NET checks the name against the address it dials (127.0.0.1 through the forward) and takes no certificate callback. Before the driver opens, `OracleTunnelTls` makes one TLS handshake of its own through the same forward: chain to the profile's CA file (or the system roots) for server authentication, and `MatchesHostname` on the server's own name; the certificate's exact subject is then given to the driver as `SSL_SERVER_CERT_DN` with `SSL_SERVER_DN_MATCH=TRUE`, which checks the chain and that subject again on its own handshake. A subject the descriptor cannot carry (quote, parenthesis, backslash, non-printable) is refused with a reason. The routed profile carries the real host and port as `tunnelHost` / `tunnelPort`, read only for a loopback host and refused in a stored profile (Core's option list and `OracleProvider.ValidateProfile`). `IDbProvider.TunnelConnectsPerOpen` (default 1, Oracle Verify full 2) widens §13 rule 4's per-open connect window to the connections one open makes (1–4) | Measured with the real driver: through 127.0.0.1 `SSL_SERVER_DN_MATCH=TRUE` alone fails (ORA-29003), the exact `X509Certificate.Subject` passes, a reversed or partial subject fails (`OracleTunnelTests`). One extra TLS handshake per new pooled connection through a tunnel with Verify full; no §14 metric covers connection open |
| Oracle listener redirects through an SSH tunnel (2026-11-11, D4 S07) | one forward reaches the server | A tunnelled descriptor asks for `(SERVER=DEDICATED)` (no shared-server dispatcher hand-off). A RAC SCAN listener or a `REDIRECT` still sends ODP.NET to another address, which it dials itself, outside the tunnel; the forward is a live loopback listener, so ORA-12545 (host not found) or ORA-12541 "no listener at host H port P" for any address but the forward can only be that redirect, and the open is refused naming it ("sent the connection on to H:P … the SSH tunnel reaches only the listener itself") | The driver follows a redirect internally and exposes no hook to stop or reroute it: Querithm cannot keep that second dial inside the tunnel, only name it. RAC cannot run on Oracle Free; covered by the real driver against a fake listener answering CONNECT with a TNS REDIRECT (`OracleTunnelTests`) |
| Lost Oracle connections and the query timeout (2026-11-11, D4 S07) | the server's own error text | ORA-00028 (session killed), ORA-01012, ORA-02396 and ORA-03113 / 03114 / 03135 / 12537 / 12547 / 12570 / 12571 say the connection is gone and that the next run reconnects (the driver reports the connection closed, so Core discards it; a pinned one adds "any open transaction was rolled back"). A run stopped by the query timeout whose driver gives only a bare `OperationCanceledException` (ODP.NET's async timeout: "A task was canceled.") is told "ran longer than the query timeout (N s)" (`ExecutionService.TimeoutText`, every engine) | Measured on the fixture: a session killed mid-result fails the next fetch with ORA-12537 and the connection reports Closed; `CommandTimeout` on `ExecuteNonQueryAsync` throws `TaskCanceledException`, not an ORA- error |
| Oracle packages (2026-11-11, D4 S08) | §8 `ObjectKind` has no package; `ParentObjectId` is a trigger's table | Two kinds, `package` (the specification) and `packageBody`, each its own `ALL_OBJECTS.OBJECT_ID`, status, source and DDL (`GET_DDL` `PACKAGE_SPEC` / `PACKAGE_BODY`, `ALL_SOURCE` `PACKAGE` / `PACKAGE BODY` without it). A body names its specification in `SnapObject.SpecObjectId` (same owner and exact name; `ParentObjectId` stays trigger-only), and each part's marker also covers the other's id, so a body created, dropped or first seen re-reads the specification. A specification without a listed body is noted "no body" when the login's own user owns it, else "body not visible": `ALL_OBJECTS` / `ALL_SOURCE` list another schema's body only to a login with DEBUG on the package (or an ANY privilege), EXECUTE shows the specification alone (measured on the fixture), and the two cases cannot be told apart. `SnapObject.Members`: the subprograms from `ALL_PROCEDURES` + `ALL_ARGUMENTS` (`P(A IN NUMBER)`, one line per overload, read with the details), display only. Store v8: `obj.spec_object_id`, `obj.members`. Explorer: a Packages category (Oracle's `packages` trait) of specifications, each with its body as an object row under it (or why there is none) and a Members folder that says members are listed for display only. Script as: CREATE (the specification; "CREATE with body", `ScriptParams.WithBody`, both), ALTER = `ALTER PACKAGE … COMPILE SPECIFICATION \| BODY`, DROP (`DROP PACKAGE` says it drops the body too), DROP and CREATE of a specification re-creates its body; a body the login cannot read is left out with a comment, and a script that would drop it says it would be lost. Modify / Apply open and apply each part whole. Not available, with the reason shown: member completion, go to definition of a member, find usages and rename (menu items unavailable), compare of members. Other engines never list either kind; every other Oracle object kind is scripted since D4 S11 (row "Oracle scripting and Execute") | Packages are where most Oracle code lives; mapping them to procedures would misname them and lose the specification / body split, and members have no identity (overloads share a name) until the contract carries signatures |
| Oracle plans (2026-11-11, D4 S09) | D4 plan: the actual plan formatted by `DBMS_XPLAN.DISPLAY_CURSOR(NULL, NULL, 'ALLSTATS LAST')` | Estimated: `EXPLAIN PLAN SET STATEMENT_ID = 'Q…' FOR` and that id's `PLAN_TABLE` rows, deleted again within `Cleanup.Limit` whatever ended the plan. Measured on the Free fixture: `PLAN_TABLE` is the public synonym for `SYS.PLAN_TABLE$`, a global temporary table with session duration (rows are the session's own), and `EXPLAIN PLAN` is DML on it: it opens a transaction, which autocommit ends outside the user's, and which inside the user's open transaction is part of it and leaves nothing behind (both checked by tests). Actual: the statement runs with a `GATHER_PLAN_STATISTICS` hint (tokens; merged into the first hint comment, which is the only one Oracle reads), every row read, inside Core's transaction or savepoint; then `V$SESSION.PREV_SQL_ID` / `PREV_CHILD_NUMBER` in a query of its own (read in the same statement as the plan, it names that statement) and `V$SQL_PLAN_STATISTICS_ALL` for the rows — the columns `DISPLAY_CURSOR` formats, read as columns. The grants are probed before the statement runs, so a login without them loses no run (fixture: `querithm_mon` has them, `querithm_app` has not). Refused with the reason: PL/SQL units and SQL\*Plus lines (no plan), other statements than SELECT / INSERT / UPDATE / DELETE / MERGE (CREATE TABLE … AS SELECT and CREATE INDEX: estimated only — Oracle commits DDL), and actual plans of statements with binds (`plan.get` has no values). The webview's `explainAnalyze` confirm names this (`actualPlanRun`: "Run for the actual plan") | `DISPLAY_CURSOR` returns a text table for people: reading it back would mean parsing its column layout, which changes between releases and truncates long predicates; the view gives the same figures typed, and every operation's id and parent |
| Oracle tier-2 completion (2026-11-11, D4 S09) | §9: tier 2 resolves names in the database's default schema; synonyms are names without columns; `lang.complete` carries no schema | PostgreSQL's token engine under Oracle's rules (§9 "Oracle"). `CompleteParams.Schema` / `SignatureParams.Schema`: the login's schema (`loginSchemaOf`), sent by the webview for Oracle only and checked as a possible Oracle name. `SnapObject.TargetObjectId`: the listed object a synonym names, read by the stamp query (not across a database link; a materialized view outranks its container table) and part of the synonym's marker, so a target that appears later re-reads it; store v9 `obj.target_object_id`, Oracle snapshots read again in full. Shared engine hooks, default off for the other engines: `Fold` (upper case), `SearchPath` (PUBLIC), `StringOpen` (`q'[…]'`), `MemberRoutines` / `RoutineLabel` (package subprograms). Not done, recorded: declared PL/SQL variables, parameters and `:NEW` / `:OLD` fields are not offered (the body is cut into SQL statements; the PL/pgSQL block scanner reads `$$` bodies only); package members come from S08's display lines, one signature per overload, without defaults (the member lines carry none) and with no identity for completion or navigation | The login's schema is where unqualified names live on Oracle and the sidecar's language service sees no profile; public synonyms are how most shared tables are named, and a synonym without its columns would leave `FROM syn s WHERE s.` empty |
| Oracle result origins (2026-11-11, D4 S10) | §7 grid editing: the driver reports each column's base table and column | ODP.NET's schema table names a base table without its schema and gives both sides of a self-join the same table, so `OracleResultSources` predicts origins from the statement's tokens and the snapshot, as DuckDB does: only `SELECT item, … FROM [schema.]name [alias]` with a WHERE / ORDER BY / OFFSET / FETCH / FOR UPDATE tail (subqueries in the WHERE allowed); items `*`, `alias.*`, a column, `ROWID` or `alias.column` with an optional alias, anything else computed. Joins, comma lists, DISTINCT, GROUP BY, CONNECT BY, set operators, flashback `AS OF`, partition extensions and table functions predict nothing. An unqualified name resolves in the connection's current schema — read at open with the product, made unknown by a batch that may change it (ALTER SESSION, CALL, a PL/SQL block, a client command) and read again after it, or before the connection's next run when that batch was cancelled (one round trip, only then; smoke-ui found the cancelled case); while unknown such a result stays read-only. A synonym is followed to its listed target; a view keeps its own id (the analyzer says it is a view). `ResultEditRefusal` adds MINUS to the shared set-operator / self-join check, refuses a database link (`t@link`) and a synonym whose explorer note says it names an object over a database link (`remote (database link)`, a new stamp flag). New default overload `IDbProvider.ResultOrigins(DbConnection, …)` (other engines keep theirs) | Exact or nothing (§7): the driver's base-table info cannot tell schemas or the sides of a self-join apart, and a guessed schema could edit another table of the same name |
| Oracle grid edits (2026-11-11, D4 S10) | §7: a row key is a primary key or a NOT NULL unique index; a row version token where the engine has one | Keys as for every engine. **ROWID fallback**: when the result has no proven key but reads `ROWID` from its table, and the catalog says the table is an ordinary heap table with row movement disabled (`SnapObject.RowAddress` = `heap`, from `ALL_ALL_TABLES.IOT_TYPE` / `ROW_MOVEMENT`; store v10 `obj.row_address`, Oracle snapshots refreshed in full once), the ROWID is the key (`IDataEditDialect.RowAddress` / `RowAddressRefusal`; the analyzer adds it as a locked column, never required for an insert). An index-organized table (logical ROWIDs), row movement enabled (a partition-key update, shrink or flashback moves the row) or a snapshot from before S10 refuses it with the reason. Known limit: `ALTER TABLE … MOVE` gives rows new ROWIDs whatever row movement says; an edit read before it may then match nothing (a conflict) or — rarely — another row, which the original-value check of the changed columns must also match. **No row version**: ORA_ROWSCN is per block unless the table was created with ROWDEPENDENCIES (another row of the block changing would look like a conflict), so lost updates are found by comparing the original values of the changed columns with `DECODE(col, :p, 1, 0) = 1`, which matches NULL to NULL and so `''` to NULL (Oracle stores `''` as NULL). Each UPDATE / DELETE must change exactly one row or the whole patch rolls back (Core). Values are typed ODP.NET parameters bound by name: NUMBER via OracleDecimal (exponents expanded in the sidecar, digits before the point checked), DATE / TIMESTAMP / WITH [LOCAL] TIME ZONE from `YYYY-MM-DD HH24:MI:SS[.F…]` (never NLS formats), RAW from `0x…`, CHAR as CHAR (blank-padded compare), BOOLEAN, intervals; a value the column cannot take is refused before anything is sent. Server-side text forms use explicit formats (`TO_CHAR(n, 'TM9', 'NLS_NUMERIC_CHARACTERS=''.,''')`). INSERT has no RETURNING result set: an anonymous block inserts `RETURNING ROWID INTO` a variable and returns the key columns through `DBMS_SQL.RETURN_RESULT` (identity, trigger-filled and ROWID keys alike). `data.rowTokens` joins a UNION ALL of `SELECT … FROM DUAL` (no VALUES table before 23ai, no AS before a table alias). Read-only per column with the reason: CLOB / NCLOB / BLOB (read in part), LONG / LONG RAW, BFILE, XMLTYPE / JSON / VECTOR, object and collection types; virtual columns (computed) and identity columns as for every engine; BINARY_FLOAT / BINARY_DOUBLE and RAW over 64 bytes are never compared or keys | Oracle has no row version Querithm can rely on and no RETURNING result set; a table without a key still has a stable row address when it is a heap table without row movement (D4 plan S10) |
| Oracle import (2026-11-11, D4 S10) | the engine's native bulk path (`IImportDialect.Loader`) | `OracleArrayLoader`: one parameterized INSERT with ODP.NET array binding, 5,000 rows (or about 4 MB of values) per execute, each value converted once for its column (a value the type cannot take rejects its row before anything is sent), inside import.run's three transaction modes; a server error (ORA-24381 in array DML) is reported as the first refused row with its own ORA- error and file row, and leaves nothing in all-or-nothing and inside-a-transaction modes. Measured on the #23 rows already converted (100k × 10, one transaction, median of 3): 668 ms at 1,000 rows per execute, 449 ms at 5,000, multi-row `INSERT ALL` with binds at 100 rows a statement 7,285 ms — array binding taken. **`OracleBulkCopy` is not used**: it is a direct-path load with its own transaction rules (it takes no part in the user's open transaction, the loaded table cannot be read by the session until commit, and a running load cannot be broken at a row by Cancel), none of which import.run's modes or §7's cancel allow; it stays out until its transaction and cancel behaviour is verified. Cancel breaks the running execute (`OracleCommand.Cancel`). New tables: NUMBER(1) flags (BOOLEAN is 23ai only), NUMBER(10) / NUMBER(19) / NUMBER(p,s), BINARY_DOUBLE, DATE or TIMESTAMP(n), TIMESTAMP(n) WITH TIME ZONE for offsets, VARCHAR2(255 / 1000 CHAR) else CLOB (a CLOB key becomes VARCHAR2(1000 CHAR)); a widening is `ALTER TABLE … MODIFY (col type)`, and a VARCHAR2 → CLOB widening says Oracle cannot MODIFY to CLOB (ORA-22858). The import wizard's default target schema is the sign-in's own (`loginSchemaOf`), not the service name | The plan names array binding as the first candidate and keeps OracleBulkCopy out until its transaction and cancel behaviour is verified; the measurement chose array binding |
| Oracle scripting and Execute (2026-11-11, D4 S11) | §10 Script as from the catalog; the Execute dialog builds its call in the webview from the snapshot's parameters | Every kind is scripted by `OracleScripter`: CREATE = `GET_DDL` (ALL_SOURCE / ALL_VIEWS without it), ALTER = the same definition as CREATE OR REPLACE for views, routines, triggers, types and synonyms (Modify → Apply); tables, sequences and materialized views have no CREATE OR REPLACE and refuse ALTER with the reason; DROP names the real kind (`DROP MATERIALIZED VIEW`, `DROP PUBLIC SYNONYM`; a table's says it goes to the recycle bin; 19c has no `DROP … IF EXISTS`); SELECT is `FETCH FIRST 1000 ROWS ONLY`; ENABLE / DISABLE is `ALTER TRIGGER`. **Execute is built in the sidecar**: an anonymous block calls the routine with named arguments from the live `ALL_ARGUMENTS` (the snapshot's `SnapParam.Output` cannot tell OUT from IN OUT); OUT and IN OUT values and a function's result return as one implicit result row (`OPEN … FOR SELECT … FROM DUAL` + `DBMS_SQL.RETURN_RESULT`, locals named `Q$<name>` so a column cannot capture them), BOOLEAN as TRUE / FALSE text, each ref cursor as a result set of its own or a DBMS_OUTPUT line saying it was not opened; a parameter of a type that cannot be declared from the dictionary (an anonymous record) refuses the call with the reason. The dialog sends its values as text (`ScriptParams.Arguments`, new `IObjectScripter.ScriptExecuteAsync`, default: refuses values) and each becomes a literal of its parameter's type through the grid's conversion (`OracleDataEdit.ToParameter` / `PreviewLiteral`: NUMBER exact, `TO_DATE`, `TIMESTAMP '…'`, `N'…'`, `HEXTORAW`), refused before a tab opens when the type cannot take it. Scripts stay text for a new tab (§13 rule 7). Webview: Oracle's `procedures` trait on, Script as ▸ EXECUTE, ENABLE / DISABLE on, INSERT templates use `VALUES (DEFAULT)` (no `DEFAULT VALUES`) | Oracle routines are called from PL/SQL; OUT values only come back through variables, and only the dictionary knows a parameter's mode and type |
| Oracle dependencies and definitions (2026-11-11, D4 S11) | §10 dependencies from the engine's catalog; definitions cached for find usages | `ALL_DEPENDENCIES` both ways, joined to `ALL_OBJECTS` for ids; owners Oracle maintains and PUBLIC synonyms into them are left out, so are the object itself and a materialized view's container table. `GetDefinitionsAsync`: views from `ALL_VIEWS.TEXT` written as `CREATE OR REPLACE VIEW s.v (cols) AS …` with their output columns named (a rewritten view keeps the names its readers use), PL/SQL from `ALL_SOURCE` qualified by owner and ending in `/`; a wrapped unit is null ("encrypted"), one read per dictionary view per 500 ids. **Core**: package specifications and bodies are fetched and scanned by find usages too (`MetadataStore.MissingDefinitionIds`, `RefactorService`): a body reading the target breaks with it like any routine | Oracle records dependencies itself; text search would not tell a column from a variable |
| Oracle schema compare (2026-11-11, D4 S11) | §10 compare models per engine; migration in one transaction | `OracleSchemaCompare`: the visible user schemas (`ORACLE_MAINTAINED = 'N'` owning an object, plus the current schema), one query per `ALL_*` view. Types always say BYTE / CHAR (`VARCHAR2(20 CHAR)`) so two databases with different `NLS_LENGTH_SEMANTICS` compare alike; `DEFAULT NULL` is no default (Oracle cannot drop one), `ON NULL` stays on the default; identity kind from `ALL_TAB_IDENTITY_COLS`; NOT NULL checks are the column's nullability; indexes that enforce a key come with the key; a DESC part (Oracle keeps it as a function-based column `"COL"`) reads back as the column, other function-based parts as their expression with the columns they read in `ModelIndex.Include`. **`AlterTypeNeedsDependentsDropped` is true**: Oracle refuses to change a column's type under a function-based index (ORA-30556, found by the round-trip test), so what is on a retyped column goes first and comes back after. A new schema is `CREATE USER … NO AUTHENTICATION` (schema-only account, 18c+); `DROP TABLE` without PURGE (recycle bin); FKs have only `ON DELETE CASCADE / SET NULL`; adding an identity to an existing column is refused with the reason. DDL commits on its own: one statement per step, no transaction, and the script says so (`TransactionalDdl` false). Not compared, listed with the count: packages, object types, materialized views, synonyms, partitioning, global temporary and external tables, object and XMLType tables (`CREATE TABLE … OF type`, read from `ALL_ALL_TABLES`: a plain CREATE TABLE would lose the type), index organization, schema / database triggers, plus column collations and visibility, comments, grants, storage and constraint states | The plan's round trip (compare → migrate → compare identical) holds on the fixture; ORA-30556 needs the dependents dropped |
| Oracle data compare (2026-11-11, D4 S11) | D4 plan: NLS_SORT = BINARY on the compare session; §7 data compare keys and VALUES inserts | **NLSSORT per expression instead of a session setting**: text keys are ordered by `NLSSORT(col, 'NLS_SORT=BINARY')` in the ORDER BY itself — the same order, with nothing changed on a pooled session (ODP.NET derives the session's NLS_SORT from this computer's language, so it cannot be left alone either). **Exact numbers in Core, every engine**: keys and values of Integer / Decimal kinds compare as `ExactNumber` (BigInteger mantissa and exponent) instead of `decimal`, whose 28 digits made two NUMBER(38) keys that differ in the last digit one key (a false duplicate); PostgreSQL numeric gains the same. **'' = NULL**: `IDataCompareDialect.EmptyTextIsNull` (Oracle) makes an empty string and NULL one value when either side is Oracle. **`ValueRefusal`**: values a side cannot read whole (CLOB / BLOB / LONG / BFILE / XMLTYPE / JSON / VECTOR / objects) are left out of the compare with the reason instead of compared as a partial or placeholder text, and are never keys. **Core**: a custom query's derived table has no `AS` before its alias (Oracle refuses it; the other engines take either); its column types come from `DescribeColumns` where the dialect asks (`QueryTypesFromProvider`: Oracle's NUMBER(10,2), not the driver's Decimal). Keys are proven unique by the merge itself (a repeated key stops the compare with the reason), as on every engine. The sync script is one anonymous PL/SQL block with one INSERT per row (19c has no multi-row VALUES): a failing statement undoes the whole block (statement-level rollback of the call), and it joins the tab's open transaction when there is one. Known limit: a very large sync (tens of thousands of statements) may exceed PL/SQL's program size (PLS-00123); lower Keep and sync in parts | Oracle autocommits each statement outside a transaction, so a BEGIN / COMMIT pair would not make the sync atomic; a block does |
| Oracle find usages and rename (2026-11-11, D4 S11) | §10 rename by the engine's RENAME statements and rewritten modules | `OracleReferenceFinder` on tokens: tables after FROM / JOIN / UPDATE / INSERT INTO / MERGE INTO / USING / DELETE / TABLE / REFERENCES / CREATE INDEX ON, `t%ROWTYPE`, `t.col%TYPE`, a trigger's ON table, `UPDATE OF col`, `:NEW.col` / `:OLD.col`, calls with and without parentheses (`p;`), `seq.NEXTVAL`; `A.B(` is a routine only when A is its schema (else a package member); a cursor FOR loop's record field is only possible; SELECT … INTO targets, a unit's own variables and nested subprograms, strings, `q'…'`, comments and `t@link` never match; EXECUTE IMMEDIATE / DBMS_SQL.PARSE / OPEN … FOR a string mark dynamic SQL. Names compare by dictionary spelling. **Rename rules** (`RenameRules.RenameRecreates`, `OneNamespace`): tables and columns by `ALTER TABLE … RENAME [COLUMN]`; a view or standalone routine has no RENAME, so its rewritten definition is created under the new name first and the old one dropped after it (grants are not carried over: the script says so); rewritten units are ordered by the references the finder sees in their own text, dependencies first (CREATE OR REPLACE compiles against what exists, and a call to a still-invalid unit fails with PLS-00905, found by the rename test); one name space per schema for tables, views, sequences, synonyms, routines, packages and types; the typed new name folds as Oracle reads it (`IReferenceFinder.CatalogName`: `emp2` → EMP2, `"emp2"` exact); a tab's bare names resolve in the login's schema (`IDbProvider.LoginSchema`); a synonym pointing to the renamed object is named in the script's warnings. Not available, with the reason: package members (and packages as targets), synonyms as targets, renaming a sequence or type (Oracle renames them only in one's own schema) | Oracle stores view and PL/SQL text as written and only invalidates it on a rename, and has no RENAME for views or routines outside one's own schema |
| Oracle activity monitor (2026-11-12, D4 S12, owner decision O4 default) | Phase B: the monitor reads the engine's session, lock, wait and statement views; cancel and terminate re-check the identity on the server | `OracleActivity` probes, in one PL/SQL block, which of V$SESSION, V$LOCK, V$SQL, V$SQLSTATS, V$SYSTEM_EVENT, V$SYSSTAT, V$TRANSACTION, V$SYSMETRIC, V$INSTANCE (and V$PARAMETER for the undo block size) the account may read and whether SESSION_PRIVS holds ALTER SYSTEM. Sessions: `TYPE = 'USER'` rows of V$SESSION, key SID + `SERIAL#:LOGON_TIME`, statuses in the monitor's words (`active`, `inactive`, `idle in transaction` for an INACTIVE session with a transaction, `killed` = rolling back), blocker from `BLOCKING_SESSION` (a blocker on another RAC instance is named in a note), the wait object of an `enq: T…` wait from ALL_OBJECTS, text from V$SQL (the running statement, or for an idle session its last one, said so; the first 1,000 characters); `monitor.start`'s `databaseFilter` matches the session's current schema (SCHEMANAME), the nearest thing to a database inside one service. Locks: TM / TX / UL rows of V$LOCK. Waits: V$SYSTEM_EVENT without the Idle class, categories from the event name and wait class. Metrics: V$SYSSTAT rates (execute count, commits + rollbacks, hard parses, logical vs physical reads), V$SESSION counts, host CPU from V$SYSMETRIC (60 s), the instance startup time as the reset marker. Top queries: V$SQLSTATS by SQL_ID and plan, read in full every refresh. Cancel = `ALTER SYSTEM CANCEL SQL 'sid, serial, sql_id'` for the execution the dialog showed (`SQL_ID:SQL_EXEC_ID`); terminate = `ALTER SYSTEM KILL SESSION 'sid,serial' IMMEDIATE` (ORA-00031 reported as marked for kill); both built inside one PL/SQL block from the V$SESSION row that still matches SID, SERIAL# and LOGON_TIME — nothing from the request is spliced in. Degraded with the reason: without ALTER SYSTEM every kill (the privilege named); a pane whose view is not granted (the grant named); I/O per file and deadlock history (ORA-00060 is in the alert log, not readable from SQL); live plans; without V$SESSION the monitor stops naming the grant (its own connection is unidentified, §6 rule 7) | The fixture's three accounts are the three levels: `querithm_app` (no V$ view), `querithm_mon` (V$ views, no ALTER SYSTEM), SYSTEM (tests only). Oracle readers take no locks, so the monitor session only sets its module name. A cancel names the execution because CANCEL SQL stops whatever execution of that SQL_ID runs now (`MonitorRules.CancelNeedsStatementStart`) |
| Oracle trace and debugger (2026-11-12, D4 S12) | §11: Trace (SQL Server Extended Events), Debugger (PostgreSQL pldebugger) | Not implemented for Oracle: `session.capabilities` says "Querithm does not implement tracing for Oracle." / "…a PL/SQL debugger.", the UI hides both, and `trace.start` / `debug.attach` refuse with `unsupported` before anything reaches the server (`Features_Oracle_lacks_say_why_and_the_sidecar_refuses_them`) | DBMS_MONITOR / SQL trace writes server-side trace files and DBMS_DEBUG_JDWP needs a JDWP listener; neither fits the sidecar's model |
| Oracle cross-cutting features (2026-11-12, D4 S12) | each feature works for every active engine | Export / notebooks / charts / history are generic over the Arrow types Oracle sends (tests per engine). Two fixes found on the way, for every engine: a year before 1 AD is printed with its sign and four digits (`-3999-03-04`, ISO numbering; it printed `0-45`), and charts leave NaN / ±Infinity floats out with a note of their own (NaN read as NULL, an infinity made every histogram edge NaN). ERD query mode and tier-1 resolution, for dialects that fold unquoted names (Oracle upper, PostgreSQL lower): the object stored under exactly the folded name wins over one that differs only in case, and a quoted name matches exactly or not at all (the scanner now records quoting). Snippets: Oracle built-ins (FETCH FIRST, anonymous block, cursor FOR loop, package spec + body, MERGE), `/`-terminated so they run as inserted; a hidden engine's dialect is left out of the snippet dialect lists and its built-ins out of "All dialects". Diagnostics: as PostgreSQL — no sidecar parse diagnostics; the server's errors mark their line and column after a run (S06) | AI context / scrubber (Phase E) and the CLI (Phase F) are not on `dev` yet, so they have no Oracle row |
| Profile editor redesign (2026-11-14) | the 2026-11-05 layout above: 720 px dialog that grew with every choice, environment before sign-in, a red "N things need attention" banner above the form, a "Not tested yet" row over the footer, environment as a radio group, Location radios for file engines, Read-only intent and failover under Timeouts | a fixed 760 × min(520 px, 100vh − 160 px) body (header and footer stay put, the body scrolls; fits 960 × 560), one 132 px label column, sections **Connection → Sign in (Remember on its own row under Password) → Profile (environment, name, group) → Advanced** (Encryption, SSH tunnel, Timeouts, and for SQL Server a new **Availability** row holding read-only intent and multi-subnet failover). A new profile's first view shows a "Paste a connection string" row and the engines as tiles grouped *On a server* / *File on this computer* (arrow keys move, Enter picks; the Server type combobox stays above them, so keyboard, tests and smoke keep one picker). A new server profile's Host starts empty with `localhost` as its placeholder (owner, 2026-11-14): an empty host goes out as none and every server provider reads it as localhost (W9). File engines lead with the file (Pick file…, a Read-only / Writes allowed badge) and offer in-memory as a link. The environment is five toggle buttons (`aria-pressed`, a check mark on the chosen one) whose arrow keys only move focus, so no key press chooses Prod; it stays required. The header shows the engine mark, the title and, once chosen, the environment pill; Prod adds a red top edge. Problems after Save and test results share one footer status line; Test connection is a neutral button, Save the only primary. PostgreSQL's Require ("certificate not checked") shows in warning colour on every environment but opens and asks only on Prod (owner). Fixed with regression tests: an engine switch no longer carries the old engine's untouched default user or database (and its note says what was kept); Undo also restores the picked file's access; timeouts and the SSH port use `NumberField` (an emptied field is a flagged draft, never 0 = "no connect limit" or a silent 22; the connect timeout is 1–600 here, the sidecar still accepts 0 for older profiles); hints are no longer part of a field's accessible name; the eye button keeps one name with `aria-pressed`; a folded row's button is named by its title, its state is its description, and `aria-controls` is set only while the panel exists; engine list headings are real groups; busy buttons no longer reserve an empty spinner slot when idle. Native selects stay (styled `.q-select`) so keyboard and screen-reader behaviour stays native. Chosen by a five-expert panel (IA, visual, accessibility, DBA, React) with cross-votes and a mockup the owner approved; Oracle (hidden engine) gets the same layout | A form that jumped as it was filled, said each problem three times, split what Test needs in two, and could pick Prod from a stray arrow key |
| Oracle wallet and external sign-in (2026-11-12, D4 S13) | D4 plan: wallet / external auth deferred with a reason until secure storage and file-grant handling are designed | Oracle profiles sign in with a user name and the keyring password only. Wallet (`WALLET_LOCATION`, auto-login `cwallet.sso`), OS-authenticated (`/`), token (IAM / Entra) and proxy sign-in are refused at the RPC boundary with the reason ("… wallet, OS and token sign-in are not supported yet"); a pasted `WALLET_LOCATION` / `WALLET_PASSWORD` / `Proxy Password` is named in the parse notes and never applied or kept. The only wallet Querithm writes is the PEM trust wallet made from a profile's CA file, under `<appDataDir>/querithm/oracle` | A wallet is a secret store on disk: using one needs a file grant for a directory the sidecar reads (§13 rule 6) and a decision on where an auto-login wallet's key lives (it is not in the keyring). Tests: `OracleProviderTests` (refused modes, extras named not applied), `Security/OracleSecurityTests` (pasted proxy / wallet passwords dropped), `ProfileEditor.oracle.test.tsx` and smoke `--oracle` (wallet shown unavailable) |
| Oracle bench baselines (2026-11-12, D4 S13; owner decision: left to the implementer, who took them as measured baselines) | §14: 21 ≤ 2,000 ms, 22 ≤ 1,500 ms, 10 ≤ 2,000 ms on every engine | Measured on the Oracle Free fixture (23.26, 2 CPUs and 2 GB by its license, Docker Desktop on an i5-1335U laptop), the same code in every run. 22.oracle: 1,439 / 2,142 / 1,828 ms (S11), 1,610 ms (S12), 2,267 / 1,687 / 1,698 ms (S13) — over its target in 6 of 7 runs. 21.oracle: 1,530 / 1,538 / 1,078 ms (S11), 1,801 ms (S12), 2,692 / 4,131 / 1,960 ms (S13), single samples 1,324–8,372 ms. 10.oracle: 1,645 / 2,407 / 1,225 ms (S13). Profiled 2026-11-15 (same laptop and fixture, shared pool flushed first). Two `pnpm bench -- --oracle` runs: 21 = 1,128 / 1,209 ms, 22 = 1,844 / 1,270 ms, 10 = 1,519 / 1,571 ms. 21: in `V$SQL` (4 compares × 2 sides), each side's dictionary reads take about 1.57 s of server time, nearly all CPU: constraints 494 ms, columns 386, indexes 301, tables 296, dependencies 92. The two sides run in parallel on the fixture's two CPUs, so the wall time is the server's CPU time; the over-target runs were runs where the fixture's CPUs were busy. 22: `OracleComparePerfProbe` (`QUERITHM_IT=1 QUERITHM_PERF=1`, Release, in-process) runs the bench's compare in 978–1,071 ms over 5 runs, with 469–656 ms of sidecar-process CPU. Each side's SELECT takes about 150 ms of server time (100k rows, 184 fetches). The gap to the bench's 1.3–1.8 s was not traced: the one trace taken attached to another process and was discarded | Taken as measured baselines, as 23.mysql was (§16 "MySQL / MariaDB provider"): none of these paths changed in S13, and the swing between runs minutes apart is larger than any of the misses. Before a target is lowered or a path optimized, profile it (`dotnet-trace` on the sidecar plus the server's own time per statement) on a fixture that is not CPU-capped. Profiled 2026-11-15 (column 3): 21 is bound by server CPU on the two-CPU fixture, and 22 runs in about 1.0 s in the sidecar alone. Lowering 21 needs fewer or cheaper dictionary reads (constraints and columns first). For 22, the next step is to trace the bench's own sidecar process. Neither blocks un-hiding |
| Oracle stamp read with a repeated object id (2026-11-15, after D4 S13) | §8: the marker query returns one row per object | `OracleMetadata.ReadWithoutRepeatsAsync`: a stamp read that lists an object id more than once is read once more; when the second read repeats ids too, each is kept once (first seen) with a marker neither copy has, so the next refresh reads its details again, and the snapshot carries a note with the number of objects (never their names). Tests: `OracleMetadataTests.A_snapshot_that_lists_an_id_twice_is_read_once_more_and_the_clean_read_is_kept`, `…Ids_repeated_in_both_reads_are_kept_once_with_a_marker_that_rereads_them_and_a_note_without_names`, `…A_cancel_during_the_second_read_ends_the_snapshot` | dev CI run 43606347729 saw the stamp query return 91 rows for 88 ids once. The store's `INSERT OR REPLACE` already kept one row per id, but with whichever copy's marker came last. Root cause, found 2026-11-15 with a CI probe (run 43701917547): ALL_ARGUMENTS and ALL_PROCEDURES are not keyed by OBJECT_ID. Oracle-supplied routines carry ids from another numbering (on the Free image, Database Vault's 20 DVF.F$… functions use 73149–73168 and are absent from ALL_OBJECTS; ALL_PROCEDURES has about 31,000 rows whose id names a different ALL_OBJECTS object), and a new database gives those same ids to the user's objects. So only CI's fresh fixture hit it; a long-used database (ids 82,000+ on the local fixture) did not. Every join on those views now also matches owner and name (`OracleMetadata.OwnArguments`; packages: owner, package name and subprogram name): stamp return types, parameters, package members and the Execute dialog's arguments. Test: `OracleMetadataIntegrationTests.Arguments_and_members_of_another_owners_routine_with_the_same_object_id_are_not_read` (views that add a DVF row on the fixture objects' own ids; failed before the fix). The re-read stays as a guard |
| Oracle out of the hidden-engine flag (2026-11-15, owner decision S13-a) | Phase D merge model: Oracle hidden (not in the picker, no connection-string detection, not in the README) until the owner decides | `EngineSetup.BehindFlag` is empty: Oracle is in the picker, reads pasted strings and is an active engine (CLAUDE.md). The mechanism stays for the next engine; `EngineRegistryTests` keeps it covered with Oracle named behind it. `SqlServerProvider.ConnectionStringAffinity` no longer counts `Data Source` as its own spelling when the value holds `/` or starts with `(`. Both drivers read `Data Source` / `User Id` / `Password`, so before this an Easy Connect string pasted into a new profile tied and became a SQL Server profile with host `//h:1521/SVC`. The paste matrix now registers Oracle (`Typical_oracle_strings_are_oracle_from_every_basis`, `A_plain_host_in_data_source_stays_sql_server_with_oracle_registered`), and both smoke runs check that a default build offers Oracle | D4 S13's release gates and CI release-smoke on every RID had passed. The 2026-11-15 checks (§16 "Oracle bench baselines", "Oracle stamp read with a repeated object id") found nothing that blocks it. Every `Data Source` form SQL Server takes (host, `host\instance`, `host,port`, `tcp:` / `np:` / `lpc:`) holds no `/` and does not start with `(` |
| Installer size with Oracle (2026-11-12, D4 S13) | metric 17: ≤ 120 MB per package, AppImage ≤ 150 MB, measured on the built packages | **Projected, not built here** (this Windows machine has no Rust toolchain; release.yml's size gate measures the real packages on every tag). The win-x64 trimmed single-file sidecar measured against v0.1.2's, both built here from their commits with `build-sidecar --release`: 108.6 → 116.1 MB raw (+7.5 MB), gzip -9 39.9 → 43.3 MB (+3.4 MB), xz -6 27.8 → 30.5 MB (+2.7 MB) — ODP.NET is one managed DLL, so the other RIDs grow by about the same. Added to the released v0.1.2 packages (MiB): AppImage 137.2 → about 140.5 (≤ 150), deb / rpm 62.9 → about 66.3, msi 42.3 → about 45.7, NSIS setup 29.9 → about 33.3, dmg 46.6 (arm64) / 49.5 (x64) → about 50 / 53 | The first tag with Oracle un-hidden is the measurement; a package over its budget fails that release in the size gate, as before |
| First CI run of the Oracle branch (2026-11-12, D4 S13) | the D4 sessions ran their gates on Windows only | Found on Linux, macOS and in the integration job, fixed with a test each: (1) **every engine** — since D4 S04 an Error-severity after-batch message failed the run; MySQL / MariaDB's SHOW WARNINGS still lists a cancelled query's 1317 after a table-less `SELECT` (which does not clear the diagnostics area), so the run after a Cancel failed on MariaDB (6 of 12 runs here; the dev base 12 of 12 green). `ProviderMessage.FailsRun` now marks the batch's own failure (Oracle's compile errors only); other after-batch rows are shown and fail nothing (`OracleExecuteTests.An_error_row_read_after_a_batch_that_does_not_fail_the_run_is_only_shown`; `MySqlIntegrationTests.Cancel_kills_the_query_and_the_session_is_reused` 12 of 12 on MariaDB). (2) On Linux and macOS ODP.NET reports a refused or unreachable address as ORA-50232 ("TCP transport address connect failure for host H port P") where Windows says ORA-12541: the redirect-through-a-tunnel refusal and the closed-port message read both (`OracleTunnelTests`, incl. a real dial to a closed loopback port). (3) Tests built the provider with its public constructor, which on Intel macOS gives the platform refusal (O6): 29 tests asserted supported-platform behaviour there; `TestOracle.Supported` builds it as on a supported platform, the refusal keeps its own tests. (4) The integration job now starts the fixture with `--profile oracle` and runs smoke `--oracle` | The platform differences are the driver's; the after-batch rule was wider than Oracle needed |
| Database-qualified names in grid editing (2026-11-19) | Grid-edit audit row above: a SQL Server name with a database part (`db.schema.table`, `db..table`) and a DuckDB `catalog.schema.table` were opaque, so the result was read-only ("the result has no table columns") | The tab's own database named in front is the snapshot's table. SQL Server Management Studio's "Select Top 1000 Rows" writes `db.[schema].[table]`, and those results were read-only while the same query without the prefix was editable. `ResultSources` (ScriptDom) resolves a database part equal to the snapshot's database, case-insensitively like the snapshot's own lookups. `db..table` resolves like an unqualified name, and the ambiguous-schema check still applies. `DuckDbResultSources` does the same for the session's catalog. Another database, the DuckDB `temp` catalog and a linked server stay read-only, and when no table of this database is read, the reason names the other database (`ResultEditRefusal`). Safe because the snapshot is the tab's database, and Apply refuses with `databaseChanged` once the tab is on another database, then writes `schema.table` on the tab's connection. PostgreSQL, MySQL / MariaDB and SQLite take origins from the driver and already matched. Oracle has no database part, and a database link stays refused. Tests: `ResultSourcesTests`, `DuckDbLanguageTests`, `DuckDbIntegrationTests` (Apply through `shop.main.orders`), `DataEditIntegrationTests` (SQL Server, Docker) | Exact or nothing still holds: only the database whose metadata the grid reads, and where Apply writes, is treated as local |
| Grid-edit verdict decided again on fresh metadata (2026-11-22) | §7: `query.resultSet` carries `edit`, decided once from the cached schema; Grid-edit audit row above: a table named twice anywhere (subqueries included) refuses editing, and a SQL Server batch with one unpredictable statement predicts nothing | (1) A read-only verdict that out-of-date metadata may explain is sent `rechecking` and decided again after one catalog read (`query.resultEdit`, §7). Reported by the owner: `SELECT TOP 10 * FROM schema.table alias` "often" had no edit option, and never on an empty table — the table (new, so empty) or its columns were not in the snapshot, the verdict was final, and the reason was only a tooltip; the sidecar log showed one refresh per database per launch with 21 objects changed in 8 hours. `IDbProvider.ResultOrigins` returns `TracedOrigins` (columns, why, stale) and no longer takes the reader or the connection (`OriginScope` captures Oracle's current schema), so Core can call it again. (2) SQL Server predicts per position; DuckDB reads parentheses; Oracle reads unreserved keywords as column names; `ResultShape` leaves out value / condition subqueries (§7). (3) A `refreshing` row left by a closed sidecar no longer blocks every later refresh, and the webview asks for the schema again on connect (§8). (4) The reason is in the footer and on a click, and a result that arrives with no verdict says so instead of "not one table with a key". **Not changed, by the owner's decision:** a `USE` inside a run still reads the snapshot of the database the tab was on when the batch started, and temporal (`FOR SYSTEM_TIME`), synonym and case-only name cases are as before. SQL Server tables whose `SELECT *` differs from `sys.columns` (hidden period columns, a sparse column set, graph columns) stay read-only for `*`, now with the reason and the advice to name the columns | The verdict depended on when the cache was last read, which the user cannot see; every refusal that only cost an edit and could not change which row a key names was removed, and none that can was |
| Connection groups (2026-11-22) | §6: "a group can set a default environment and color"; §5: groups as `{name, environment?, color?}` in the `setting` table | Groups are a `profile_group` table (v12) plus every name a profile carries, so a typed name is a group and a typo disappears with its last member; identity is the name (`GroupNames.Key`: NFKC + upper case), not an id, because a group known only from profiles has no row to carry one. Case and spacing variants merge on read into one spelling; reads never write. **No group color and no default environment** (owner decision): a group can never hide the Prod red or lower an environment (the old editor rule could lower Prod, SEC-4). Rename, delete and the bulk move (`group.assign`) are one IMMEDIATE transaction each and also rewrite `group_name` on profiles flagged `unsupported` (the column only; their other stored fields stay as a newer build wrote them). Bulk *create* was dropped (owner decision). The old `profile.groups` setting is no longer read and `settings.set` refuses its key. Connections without a group keep today's place in the Explorer and the Connect dialog: there is no "No group" row |
| Connection groups in the UI (2026-11-22) | §10/§12: servers listed flat or by environment; the Connect dialog by environment, then group name | "Show groups" (one setting, on by default) adds Group › Environment › Server in the Object Explorer (up to two more levels of indent than before: group 1, environment 2, server 3) and group sections (A–Z, Production → Staging & QA → Development inside) above the environment sections in the Connect dialog; profiles without a group keep today's rows and sections, so nothing moves until a group is assigned. Bulk move: the Connect dialog's Select mode (tick, Shift for a range, Enter ticks, Esc leaves Select first) and the group manager's Add connections… call `group.assign`; the Explorer has no multi-select in v1 (its selection is one key), only Move to group… per server. Group folds are a separate in-memory set (`collapsedGroups`, keys `g:` / `ge:`), so the ungrouped environment rows keep `collapsedEnvs` as before |
| Window placement across restarts (2026-11-22) | `tauri.conf.json`: the main window opens at 1440 × 900 wherever the OS puts it, every time | The main window opens where it was closed: place, size, maximized, fullscreen (`src-tauri/src/window_state.rs`, tauri-plugin-window-state 2.4, §2). The window is created hidden (`visible: false`, `center: true`); in setup the shell restores the normal rectangle, runs `fit`, then restores maximized / fullscreen (so Restore Down returns to the saved size) and shows it. It always shows: no file, an unreadable file or a failed restore leaves 1440 × 900 centred. `fit`: when the middle of the title bar is on no screen (a monitor unplugged, a layout changed) the window goes to the middle of the primary screen; when it is larger than its screen's work area (a lower resolution) it shrinks into it; otherwise it stays, even partly off an edge. A window closed minimized opens in its last normal or maximized state. Saved to `<app config dir>/window-state.json` (geometry only) at exit, and before the close guard destroys the window and before a Windows update install, which exits without `RunEvent::Exit` (that save is handed to the main thread and waited for at most 1 s: the plugin reads the window while holding its record's lock, which a worker thread's read can deadlock); a crash keeps the last file written. Two instances (M23): the one closed last wins. The plugin's own restore is skipped for `main` (it runs on the event loop after setup, so the window would show first and jump); the plugin still follows moves and resizes | Owner request: the app should open where it was left, full size included. The webview gets no `window-state:` permission (§13 rule 6) and `withGlobalTauri` stays off, so the plugin's script is never injected; the file is outside every webview fs scope. Tests: `window_state.rs` (`fit`), `scripts/__tests__/capabilities.test.ts` (no window-state permission; the window starts hidden and the shell shows it) |
| Start screen in the window's theme (2026-11-22) | §12 Theme: `data-theme` is set from the Theme setting; while the app boots a centred "Starting Querithm…" line | The window opens in the theme it last had and shows a start screen until the app is ready. Before, a window set to light opened dark and jumped: with no `data-theme` the tokens are the dark ones, the setting loads only after the engine answers, and the boot screen applied the store's default (dark) meanwhile. Now the theme last loaded is kept in three places, each only a copy the setting corrects: (1) `localStorage` `querithm.theme` (`dark` / `light` / `system`, `src/app/theme.ts`), written when the saved settings have loaded and on every change, never from defaults (not before the load, not when the settings could not be read); (2) `public/boot-theme.js`, a classic script in `<head>` that names `data-theme` from that key before the first paint (nothing kept: dark, the setting's default; `system`: the OS); until the settings have loaded the app shows the kept theme, not the store's default; (3) `<app config dir>/theme`, one word the shell writes through the new command `app_theme_keep` (argument parsed to one of the three words, the parsed word written) and reads in setup to give the hidden window and its webview that theme's background (`set_background_color`, `src-tauri/src/theme.rs`) before `window_state::restore` shows it; missing or unreadable is dark, a colour that cannot be set is logged and the start goes on. **Start screen:** `index.html` itself holds it (`#splash`, styles in `public/boot-splash.css`), so it is drawn with the first frame, before the bundle runs: the Querithm mark, whose three tiers follow the three steps of `boot()` (`src/app/splash.ts`: the engine answered `system.ping`, settings and profiles loaded, workspace restored), a status line naming the step, and the seconds waited once a start has taken 3 s. It fades out (160 ms) when the app is ready or shows why the engine did not start, and comes back from the first step on Restart engine; it changes attributes and text on one element, no React component renders for it, and it lets clicks through while it fades. `prefers-reduced-motion`: nothing moves, the tiers still change. Not measured on a real window in this change (the shell compiles in CI only): the colour between the window showing and the webview's first paint; macOS has no `set_background_color` for the webview layer, so there the window layer alone carries it | Owner request: the first screen must follow the theme, with a loader. **No inline `<style>` or `<script>` in `index.html`:** Tauri gives inline `<style>` elements a nonce and adds it to `style-src`, and with a nonce there the webview ignores `'unsafe-inline'`, which Monaco's injected styles need; `script-src` allows no inline script. Both boot files are bundled under `public/` (§13 rule 5), no new library, no new webview permission (an app command; §13 rule 6 unchanged). The file holds a theme word and nothing else, outside every webview fs scope. Cold start (§14 #1) is not gated by the screen: it is an overlay that never delays the boot. Tests: `src/app/__tests__/theme.test.ts` (the cache, the shell told once per start and change, `boot-theme.js` agrees with the app), `splash.test.ts`, `App.test.tsx` (steps follow the boot, Restart engine, the kept theme is never replaced by the default while loading or after a failed read), `scripts/__tests__/startScreen.test.ts` (one background per theme in the shell, the page and the tokens; nothing inline; colour set before the window shows), `theme.rs` unit tests, and the first-frame check in `scripts/bench/smoke-ui.mjs` |
| Connect dialog (2026-11-22) | §6/§12 and "Connection groups in the UI" above: the profile picker titled "Connect to database profile" with a subtitle; bordered 36 px rows with brand-colour engine logos, `Prod - name`, Pin, Edit, Delete and a solid Connect on every row; single-choice environment chips; Production / Staging & QA / Development sections with group captions; Enter connects the first row in section order (Production first); a footer hint "N profiles · ↑↓ select · Enter connect"; Select and Groups… as buttons | Decided by a 10-seat UX panel (7 specialists, 3 devil's advocates, 3 rounds, all signed) and the owner. **Title** "Connect to a database", a header × (Modal `closeButton`), no subtitle, no standing count or key hints (owner: "cleaner"; the count shows only while a search or chip narrows the list, "3 of 12", in the search field). **One Enter target:** the search box is a combobox over a listbox (`aria-activedescendant`, one tab stop, row buttons `tabIndex=-1`); ↑↓ PgUp/PgDn Ctrl+Home/End, typing or a click move it, hover never does (rows scrolling under a still pointer don't light up: `data-kbd`). The footer names what Enter does: `↵ Connect [PROD] name · user@host:port · db · SSH` (Retry with the error, New query on a connected server, nothing on Connecting / Unavailable). It opens on the profile last connected (`recentProfiles`, a new UI setting: ids by last successful non-quiet `connect`, newest first, at most 20, frozen while the dialog is open), else the first pinned profile that is not Production, else the only one, else none: never simply the first row, which is Production by construction; a profile just saved in the editor opened from the dialog (`fromConnect`) comes back active (`{kind:"connect", focus}`). **Rows:** 32 px, borderless, one line, fixed columns: a 3 px stripe gutter (filled with `--q-env-prod` on Production only), the monochrome engine logo (the Explorer's `mono` mark, not letters as in the mockup: one look across the app), a 44 px environment tag (PROD filled `--q-env-prod-fill` with white; the others text in new AA tokens `--q-env-*-fg`), name, muted address (IPv6 in brackets, `:port` never cut, a file's name, "In memory", SSH), then Edit and ⋯ (hover or active only) and a status slot (glyph + word: Connected / Failed / Connecting… / Unavailable) whose button (Connect, Retry, New query, Cancel) is solid on the active row and outlined on a hovered one. No connected-row tint or env-coloured border; a profile's own colour is not used here. **Delete** only in the row menu (⋯, right-click, Shift+F10), whose confirm opens with the profile's environment, address and group. The menu also has the action, Disconnect, Edit… F2, Duplicate…, Pin/Unpin, Move/Add to group…, Copy address. **Search** is one ranked list ("N matches"): exact name, then an environment word ranks its environment first (never a hidden filter), then name prefix › word prefix › contains › address › other fields; ties: most recent, then the least risky environment (an exact tie never makes Production the target), then A–Z; matches underlined. **Chips** are multi-select (OR, AND with the search), reset on every open; a chip with no profile is not drawn, the row is hidden with fewer than two environments. **Sections:** Pinned › groups A–Z (rows Production first, no bucket captions, no indent) › Production › Staging & test › Development & local, sticky headers; Pinned and group headers count Production. **Look-alikes:** outside its group's section a row names its group; same name, group and address adds the differing user (else database). A non-Production profile whose name or server host has the whole word prod / prd / production shows a ⚠ and "name says prod" in the footer, until "Don't warn for this profile" (`prodHintMuted`). **Organize ▾** holds Select profiles… (Select mode as before; Done ends it), Manage groups… and Show groups. **Esc** closes a menu, then leaves Select mode, then clears the search and chips (the row from before the search comes back), then closes. Ctrl+Enter connects and keeps the dialog open. 0 profiles: "Connect to a server…" / "Open a database file…" (the editor with SQLite preset); profiles not loaded: Retry, never the first-run state. Narrow dialogs (< 540 px, container query) put the address under the name. Forced colours: the stripe and the PROD tag's box survive, the ring is Highlight | The owner keeps ~100 profiles and works on one for weeks; the old list buried the target, said Enter's target nowhere, picked the first Production row on Enter after a search, repeated a Connect and a trash icon on every row, and drew Dev (`#059669`, 3.77:1) and Stage (`#d97706`, 3.19:1) words below 4.5:1 (Prod on a connected row 4.14:1). The new `--q-env-*-fg` tokens measure ≥ 4.5:1 on the dialog, hovered and active rows in both themes (lowest: dark muted on the active row, 4.71:1); white on the PROD fill 6.47:1 light / 4.83:1 dark; the stripe uses the brighter `--q-env-prod` (the fill is 2.99:1 on the dark active row). Two UI settings (`recentProfiles`, `prodHintMuted`; no contract change), both pruned when a profile is deleted. Not a §14 critical path (no new row). Tests: `profileList.test.ts` (ranking, sections, default row, suffixes, the prod hint, addresses for every engine), `ConnectDialog.test.tsx`, `contrast.test.ts` (Connect dialog rows), `connections.more.test.ts` (recent only after a non-quiet success), `settings.recent.test.ts`, `deleteProfile.test.ts`, `confirmDeleteProfile.test.ts`, `ProfileEditor.test.tsx` (`onSaved`), `Dialogs.test.tsx`, and the Organize › Select path in `scripts/bench/smoke-ui.mjs` |
| Connection with no query tab in front (2026-11-22) | §12: the launch strip and Ctrl+N follow the active query tab; with none (every tab closed, a tool tab active — "while one is active no query tab is active") the strip read a disabled "Connect…" and a new query opened with no connection | The tabs store keeps `lastBinding`, the server and database of the query tab that last left the front (closed while active, or another tab or a tool tab took its place). With no query tab in front the strip shows it (tooltips "New queries open on …"), and New query, Ctrl+N, a new notebook and a launch with no saved tabs open on it (`inheritedBinding`; `workspace.json` keeps it as `lastBinding`, ids and a name only, restored only when no tab comes back and its profile still exists). A server the user disconnected since, or a deleted profile, is not inherited (the existing §6 rule), and the strip then shows "Connect…", now usable without a tab: the pick opens a new query there. Change database (Ctrl+U) with no tab lists that server's databases and opens a new query in the one picked. Run, Plan and Tx stay unavailable with no tab ("Open a query first"). Restore asks for no connection (`profileId: ""`) for a tab saved without one: left undefined it inherited the tab restored before it, the active one while the next is added (notebooks already did this) | Owner: closing the last tab dropped the connection from the top bar, so the next New query had to be connected again. Not a §14 critical path (no new row). Tests: `tabs.test.ts`, `actions.test.ts` (every engine), `Bars.test.tsx`, `Palette.test.tsx`, `persistence.test.ts` |
| App Themes (2026-11-24) | §12 Theme: tokens "defined once for dark and light"; Theme setting `dark` / `light` / `system` | Nine App Themes. Querithm Dark and Light stay unchanged in `tokens.css`. Seven more are data in `src/theme/appThemes.ts`, installed as one `<style>` before the first render, selector `:root[data-theme="<mode>"][data-app-theme="<id>"]`. Installed means the browser made a style sheet for it (`sheet` not null): a style-src policy without `'unsafe-inline'` blocks the element silently, and then the seven themes resolve to Querithm Dark / Light (today's policy allows inline styles). `data-theme` keeps naming the mode, and `data-app-theme` names the theme. Theme-keyed caches (`tabStyle`, `ResultGrid`, `SessionsPane`, `PlanView`) watch both attributes. New settings: `darkTheme`, `lightTheme`, `italicComments`. The boot cache `querithm.themeBoot` gives the first frame the App Theme and its start colours; until the settings have loaded the app shows the picks and syntax colors it holds (`cachedThemeChoice`, each part only when valid), so the document never switches to the defaults and back; the start screen's `--boot-*` colours follow the theme shown (`setBootColors`), for the splash Restart engine shows again. The shell's file `<app config dir>/theme` holds `<dark\|light\|system> #rrggbb #rrggbb`: the Theme word and the window colour of the dark and of the light pick (`theme.rs`; a one-word file from before reads as Querithm Dark / Light). `app_theme_keep` parses it strictly (at most 64 bytes, exactly `#` + 6 hex digits per colour) before touching the disk and writes the line made from the parsed values; the webview's calls are one at a time, the latest line only, each bounded at 2 s. The shell writes the line to `theme.tmp` and renames it over `theme` (a crash never leaves half a line), one call at a time, and a call takes a ticket when it arrives so one the webview gave up on that finishes late writes nothing over a newer line (the lock alone does not order the waiting calls; audit 2026-11-25). An older shell reading the new line starts dark for one frame, as with no file | Owner request: original themes of the caliber of popular editor themes, each distinct, and comfortable for long sessions. Designed and reviewed in docs/app-themes by a palette seat, a SQL seat, an eye-care seat and two devil's-advocate seats. `contrast.test.ts` now runs every rule for all nine themes. The shell keeps colours, never theme ids (`startScreen.test.ts` fails on any id in `theme.rs`), so adding a theme changes no Rust. The Rust is compiled and tested only in CI (no local toolchain); the colour between the window showing and the first paint is not measured on a real window |
| Syntax colors: Default (2026-11-24) | §16 "Syntax colors (§12)": Standard is the default; setting `syntaxTheme` | New setting `syntaxColors`: `default` (the new default, the App Theme's own palette) or one of the six, unchanged. A saved object without it is migrated once, at load: `syntaxTheme` Standard, missing or removed becomes Default; another theme is kept. The migration is written at once, and a one-time toast offers **Use Standard**. `syntaxTheme` is still written, as a mirror (`legacySyntaxMirror`); a different non-Standard value an older build wrote is adopted. The new token kinds (`keyword.constant`, `identifier.constant`, `keyword.operator`, `type.cast`, `variable.bind`, `delimiter.bind`, `predefined.global`, `identifier.cte`, `identifier.schema`) fall back to their old role in the six themes. One visible change on purpose in all six: T-SQL / MySQL `@x` shows in the variable color (it had the function color, because Monarch reads `@@` in a rule as one `@`, so the `@@x` rule took every `@x`), and `@@x` is one token in the function color (its first `@` was plain); the rule is now written `@@@@`. The goldens of the other four dialects are unchanged | The owner made Default the default. Saved data cannot tell an explicit Standard from the old default, so the move is announced, with an undo. Standard's look is pinned character by character (`highlightGolden.test.ts`, `syntaxThemeFrozen.test.ts`) |
| Editor chrome and component states (2026-11-24) | `monaco.ts` set no find, squiggle, word-highlight or bracket colors; buttons had no pressed state; toasts and banners showed their kind by color alone | Editor: find, squiggles, ruler marks, and word and bracket highlights follow the theme (§12). `applyMonacoTheme` gives Monaco a theme only when its definition (rules and colors, compared as JSON) changed: every `defineTheme` + `setTheme` makes a new color map, which re-tokenizes and re-renders every open model, and a start applies the same theme up to three times; an OS light/dark change under a fixed theme now changes nothing. Measured over 6 cold boots each (headless Chrome, dev bridge): time inside `applyMonacoTheme` median 17.5 → 16 ms, within the boot's noise. Buttons: they gain `:active`; hover and pressed fills, the focus ring and disabled opacity are theme tokens; disabled Primary, Run and Stop are drawn as the plain button; Primary and Danger focus rings sit 2 px off. These rings, the top bar's and the switch's are unlayered CSS after the `:focus-visible` default: an unlayered rule beats every `@layer` rule whatever its specificity, so inside `@layer components` they never applied (the 1 px inset default showed, checked in Chrome on the built CSS). The results and monitor grids label a selected column header in `--q-accent-fg`. Status surfaces: toasts and banners show a glyph, a full-hue left edge and an opaque wash (no backdrop blur); Messages lines show a glyph for warnings and for errors with no header; literal status tints use the tint tokens. Components: `bg-accent-solid` always carries `text-accent-fg`; icon-only and link buttons share `.q-icon-btn` / `.q-link` | On today's themes, the find match left tokens at 2.3–2.7:1 and the light warning squiggle read 2.8:1. White on a light accent fill read 1.8–2.2:1. Deuteranopes could not tell an error toast from a warning toast (ΔE 1.3 on Querithm Light) |
| Settings saved per changed key (2026-11-24; one patch, 2026-11-25) | `src/store/settings.ts`: every save wrote the whole settings object | `persist()` sends only the keys set in this session as one `settings.patch` (§5), which the sidecar merges into `ui.settings` under the store's write lock; a version per key keeps a change made during a write. Keys that another window or a newer version wrote stay as they were, unknown theme ids included, also when that window saves at the same moment (the first version read in one call and wrote in the next, so a write landing between the two was put back; audit 2026-11-25). The first save of a fresh install (nothing stored yet) also writes `syntaxColors` and its mirror (`setWhenNew`, decided under the same lock): an object without `syntaxColors` is read as an older build's, so the next start showed the "Syntax colors now follow your color theme" notice to a new user. An object with keys but no `syntaxColors` is left to `load()`, which migrates it and shows the notice with it (also after a read that failed at load). Every settings call the webview awaits is bounded (`SETTINGS_RPC_LIMIT_MS`, 35 s, longer than the store's 30 s busy timeout): writes run one after another, so one the engine never answered held every later save and the update restart (`flushSettings` waits for the write in flight). Past the limit the save fails visibly (status, toast, retry at the next change). The Prod confirmations write is not bounded on purpose: a write given up on could still land and turn the guard off while the switch shows on | Two windows reverted each other's settings. From now on, a saved key is an explicit choice. Tests: `SettingsPatchTests` (two instances on one file, `storeBusy`, bounds), `Security/ProdConfirmationsSettingTests`, `settings.themes.test.ts`, `misc.test.ts` |
| Semantic SQL colors (2026-11-24) | `editors.ts`: `semanticHighlighting.enabled: false` | A range semantic-tokens provider per SQL language marks CTE names and schema prefixes, from the tier-1 lexer and analyzer (`semanticSpans`), in all six dialects. Ambiguous parts are marked only when the connection's cached schema confirms them. The provider is on only for a palette that colors these tokens, and applied tokens are dropped on every palette change. Monaco 0.52's viewport pass asks again only when a provider is registered, so a schema change registers it again for every SQL language; that happens only when a cached schema index is replaced, added or dropped (`indexesChanged`), not on the store's status moves (loading, refreshing, error), which keep the index | Token/AST only (CLAUDE §2). Measured in §14 #38 |
| Tier-2 cancellation and deadline (2026-11-25, completion audit H1/H2) | §9: tier 2 is async and debounced 120 ms; an older answer is dropped in the webview | `IDialectService.Complete` / `Signature` take a `CancellationToken`. `LanguageService` runs `lang.complete` and `lang.signature` as the document's newest request: a newer one for the same docId cancels the running one, and any ends at 3 s (`Tier2Deadline`); a cancelled request fails with code `cancelled`, which the webview already ignores and never caches. The PostgreSQL-family resolver memoizes CTE and derived-table columns per scope | A request the user had already typed past kept a pool thread busy to the end, and one chain of 6 CTEs of 10 columns took 1,515 ms (exponential in the depth) with nothing able to stop it. Tests: `CompletionBudgetTests` (every engine; the chained-CTE and derived-table cases fail without the memo, at 1.3–1.5 s each). Review 2026-11-26: a PostgreSQL-family document of 2M characters or more is read (tokens, statements, schema switches) once on its own pool thread, ended only by a newer text of the same document or `lang.forget`; each request waits for it within its own deadline. Measured cold on a 16 MB document (Release): PostgreSQL 2.1 s, Oracle 4.8 s, MySQL 5.3 s, SQLite 6.2 s, DuckDB 8.8 s — past the 3 s deadline, so before the read was cancelled every time, never cached, and every request burned 3 s answering `cancelled`. Tests: `LargeDocumentBuildTests` |
| ScriptDom on a deep stack (2026-11-25, completion audit M8) | ScriptDom parses on whatever thread calls it (thread pool) | Every T-SQL entry that parses or walks a ScriptDom tree — classify, completion, diagnostics (each chunk), folding, format, the reference finder (each chunk), result sources, the plan refusal — runs on a thread with a 256 MiB stack (`DeepStack`; reserved, not committed; ~80 µs to start, p95 240 µs). `TSqlParsing.ParseText` is the one ScriptDom parse: it lexes first and refuses text that nests more than 10,000 frames at once (parentheses, CASE and BEGIN … END blocks — BEGIN TRAN / DIALOG and END CONVERSATION are statements, not blocks — and a run of NOT / ~), or whose statement holds more than 750,000 chain operators (OR, AND, arithmetic, NOT, JOIN, CROSS / OUTER APPLY, PIVOT / UNPIVOT, set operators) plus 4 per IF / WHILE in its batch — a statement's count ends at its `;` or at the next statement verb outside parentheses (INSERT, UPDATE, DELETE, MERGE, DECLARE, SET, EXEC, PRINT, CREATE, ALTER, DROP …; not SELECT, which UNION chains; review 2026-11-26: a generated INSERT script without `;` was refused whole) — one parse error saying so, which `QueryGuard` counts as unchecked ("unparsed") on production and shows with its reason (review 2026-11-25: nested BEGINs, NOT runs and IFs past 187,500 were not counted, so a deeper copy could still end the process; a script of many short statements was refused for its total and called "syntax errors"). A new thread per call, not a pool: measured 0.090 ms median (p95 0.198 ms) per call against 0.246 ms for a whole small completion, and a fresh TSql160Parser parses as fast as a reused one (0.108 ms both), while a pooled thread would keep every stack page a deep parse committed. A thread the OS refuses (strict overcommit on Linux) fails the call with a message, never runs it on a small stack. Lexing too (review 2026-11-26): ScriptDom's lexer recurses once per nested `/* */`, which the token limits cannot see (one comment is one token), and 5,000 nested comments overflowed a 1 MB stack. `TSqlParsing.Lex` is the one way to lex: text with more than 200 `/*` lexes on the deep stack, and comments nested more than 10,000 deep (a character scan by the lexer's rules) are refused like the limits above — history then keeps a placeholder instead of text it could not check for passwords. Large texts' chunks (diagnostics, the reference finder) parse on their own deep stacks with no outer one held waiting, at most one per core. `lang.format` refuses statements nested more than 1,000 deep in IF / WHILE / BEGIN … END / TRY … CATCH, parentheses (subqueries) or CASE (Gemini review 2026-11-26; its indent size is clamped to 0–16) (the generator indents each level: 4,000 nested IFs came out as 32M characters, round-3 review) and a statement of more than 20,000 chain operators (IFs not counted): ScriptDom's script generator is quadratic in a chain (10,000 terms 0.38 s, 20,000 0.65 s, 40,000 2.4 s, 80,000 9.0 s) and format has no cancel | A stack overflow ends the process and no catch stops it. Measured (ScriptDom 180.140.0, Windows): on a pool thread an OR / UNION ALL chain of 16,000 terms, 1,000 nested parentheses or CASEs and 4,000 nested IFs crashed the sidecar; on 256 MiB chains of 1,000,000 terms, 250,000 nested IFs / BEGINs / CASEs and 64,000 nested parentheses parse (256,000 parentheses crash even there: the nesting limit). Tests: `DeepStackTests` (every engine; each T-SQL case crashed the test host before), `Security/AnalysisLimitTests` |
| T-SQL completion parse cache and ladder (2026-11-25, completion audit H3) | §9 M12: "if a full parse exceeds 100 ms, tier 2 parses only the enclosing batch" (`FullParseBudgetMs`, never read) | The statement at the cursor is parsed with a placeholder and repairs, never cached; declarations above it are cached by text (≤ 32 Ki characters each, 512 Ki in all; when full, entries unused for 10 s make room, else the new text is not kept, under one lock so the count stays exact — review 2026-11-25: starting over mid-keystroke made 645 KB of declarations cost 888 ms per keystroke, §14 #5e). The ladder skips a statement over 200,000 characters before the cursor and parses at most 240,000 characters of repairs after its first attempt (review 2026-11-26: a 150 ms timer skipped the one repair that parses whenever the machine was busy, and the same text completed differently); the token fallback answers. When a full cache misses, it looks for stale entries again only once the oldest one kept can have gone stale (each miss walked all 4,096 under the lock). `FullParseBudgetMs` removed | Every repair attempt was cached under a text that never came back, up to 4,096 ASTs of the statement being edited (each holding its token stream), and `lang.forget` never cleared them. A 290,000-character statement took 278 ms through the ladder against 185 ms for one parse. Tests: `CompletionBudgetTests`, `CompletionCacheTests` |
| Destructive classification under every quoting mode (2026-11-25, completion audit S1) | §6 / §13 rule 2: the classifier reads the text with the engine's tokens | MySQL / MariaDB: a text holding `\` or `"` is also classified under the other three sql_mode readings (ANSI_QUOTES × NO_BACKSLASH_ESCAPES); PostgreSQL: a text holding `\` also under `standard_conforming_strings = off`. Every destructive statement any reading finds counts, its description naming the setting; batches and USE stay the configured reading's (BEGIN / COMMIT of any reading count, below). A text with only one of the two characters is read in the two readings that differ (review 2026-11-26). MySQL / MariaDB: each reading is also read with version-gated executable comments (`/*!NNNNN … */`, `/*M! … */`) as plain comments when the text holds one — a server older than NNNNN skips them and MySQL skips `/*M!`, so `SELECT 1 /*!99999 ' */; DROP TABLE x; -- '` was one SELECT to the guard and a DROP to the server (second review 2026-11-26); a `/*!` with no version stays code. A `SET sql_mode` inside such a comment (every mysqldump file) is still a finding only in a text holding `\` or `"`. Round-3 review 2026-11-26: the readings are per server, not all-or-nothing — a gated comment that can change how its text splits (the comment and code readings end apart, or its code holds `;`, unbalanced parentheses, a hint, a comment or a compound keyword) is read once per version the text names, as MySQL (runs `/*!V` up to its version, never `/*M!`) and as MariaDB (runs `/*M!` up to its version, `/*!V` only below 50700 or for six-digit versions up to its own), plus the all-comment reading; more than 16 such versions is a finding (`unparsed`) and no plan. A skipped gated comment may hold one nested comment, as the servers read it. mysqldump's gated comments change only their own content and keep two readings. An optimizer hint `/*+ … */` that MySQL's hint reader ends at another `*/` (a quote inside it) is a finding and gets no plan. Quoted variable names `@'…'` / `@"…"` are read with the reading's backslash escapes (`SELECT @'\' ' ; DROP TABLE t; -- '` ran the DROP). A compound body's statements are read in linear time (50,000 nested `IF 1 THEN` hung the run uncancellably before). PostgreSQL: an EXECUTE of anything but one literal inside a body counts as a reading change. Statements nested more than 64 levels (PostgreSQL WITH / PREPARE / DO / EXECUTE literals) or EXECUTE IMMEDIATE nested more than 32 (Oracle) are not read further: an `unparsed` finding instead of a stack overflow. Oracle: `DBMS_SQL` (but `RETURN_RESULT` / `GET_NEXT_RESULT`), `DBMS_UTILITY.EXEC_DDL_STATEMENT`, `DBMS_DDL.CREATE_WRAPPED`, `DBMS_SCHEDULER` and `DBMS_JOB` calls are dynamic SQL, names compared by identity (quoted or not), and WITH FUNCTION bodies are classified. Gemini review 2026-11-26: the readings always include MySQL and MariaDB servers that skip every gated comment; gate versions come from a character scan of every `/*!NNNNN` / `/*M!N…` marker (a gate inside another gate's string counts); a text whose gates do not change its split reads only the statements that hold gates once per version they name; plans read every version; a hint is read in every reading, with and without backslash escapes. PREPARE / EXECUTE IMMEDIATE literals get every reading (at most 32 deep); MariaDB `SET STATEMENT … FOR`, `ANALYZE [FORMAT=…]` and `EXPLAIN ANALYZE` classify the statement they run (at most 64 deep), so `LOAD DATA LOCAL` cannot hide behind them; a quoted label opens a block; any client character set but a safe name, DEFAULT or a variable is refused, whatever its spelling. PostgreSQL: `U&"…"` identifiers count as a reading change, strings continued across a newline are read as one, DO bodies read `FOR … IN <query> LOOP` and `OPEN … FOR <query>`. Oracle: dynamic-SQL package calls (`DBMS_SYS_SQL` too) are found in every statement, `CALL` included, and EXECUTE IMMEDIATE carries transaction begin / end. SQLite: only `CREATE [TEMP] TRIGGER` opens a trigger body (a table named trigger or a column named begin kept the next statement in the first). DuckDB: `ANALYSE` reads like ANALYZE, and EXPLAIN / PREPARE nest at most 64 deep. At most clamp(cores / 2, 1, 4) tier-2 background reads run at once. The MySQL classifier keeps no state between calls | The session's setting decides how the server reads the text and the classifier cannot know it: `SELECT 'a\'; DROP TABLE t; -- '` was one SELECT to the guard and a DROP to a server with NO_BACKSLASH_ESCAPES — shown against the fixture (MySQL 8.4, 9.7, MariaDB 11.8, PostgreSQL), where the server dropped the table once confirmed. A text without those characters reads the same in every mode, so it is classified once. Each reading is uniform, but the server switches at a SET: `SELECT 'x\'y'; SET SESSION sql_mode = …NO_BACKSLASH_ESCAPES…; SELECT 'a\'; DROP TABLE t; -- '` gave no finding in any reading, and the fixture's server dropped the table once run (review 2026-11-25, also on PostgreSQL with `SET standard_conforming_strings = off`). So a statement that can change the reading is a finding of its own (`readingChanged`) in a text holding `\` (MySQL also `"`). MySQL / MariaDB: a SET of `sql_mode` (any scope, `@@`, `:=`, `SET STATEMENT … FOR`, executable comments) or of the client character set (`SET NAMES`, `CHARACTER SET` / `CHARSET`, `character_set_client`); a name counts only when `=` or `:=` follows it (`SET @x = @@sql_mode` stays quiet). A literal change of the client character set to one that is not ASCII-safe (GBK, Big5, SJIS, CP932, GB18030, any name outside the UTF-8 / single-byte / EUC list) is refused outright (second review 2026-11-26): under it a lead byte swallows the next quote or backtick with no `\` or `"` in the text, Querithm always sends UTF-8, and the setting outlives the run, so the guard could not read the runs after it. DEFAULT or a variable (mysqldump's restoring `SET CHARACTER_SET_CLIENT = @OLD_…`) is a finding in any text; a safe set only in a text holding `\` or `"`. PostgreSQL: SET / RESET of `standard_conforming_strings`, `RESET ALL`, `DISCARD ALL`, `set_config('standard_conforming_strings', …)` (also written `"set_config"`, and any call whose first argument is not one literal), an UPDATE of `pg_settings`, also inside a dollar body, a single-quoted DO / AS body or an EXECUTE literal, and any body nested four deep (review 2026-11-26: each of these read as no change); a `U&'…'` DO body, which the classifier does not decode, is unchecked dynamic SQL (a finding) and a reading change (second review 2026-11-26: `DO U&'BEGIN !0044ROP TABLE t; END' UESCAPE '!'` ran the DROP unreported); a DO body and its EXECUTE literals are read with the reading's escapes (`E'…'`, octal, `\x`, `\u`). BEGIN and COMMIT of any reading count for the actual plan. Both plan modes are refused when the readings split the text differently (MySQL's sql_mode readings, PostgreSQL's two): review 2026-11-26, the estimated plan sent `EXPLAIN SELECT 'a\'; DROP TABLE t; -- '` and a server with the other reading ran the DROP with no transaction around it; the actual plan is also refused when a reading finds a write. MySQL / MariaDB client `DELIMITER` (review 2026-11-26): the server reads every `;` as a statement end, so `DELIMITER $$` / `SELECT 1; DROP TABLE t $$` ran the DROP while the classifier saw one SELECT. The classifier now splits each client statement where the server would (at `;` outside parentheses and compound BEGIN / CASE / IF / LOOP / WHILE / REPEAT / FOR … END blocks; stored-program bodies stay one statement) and classifies each piece; the batches sent are unchanged. A block opener counts only where a compound statement can start — a statement start inside a block, a stored program's body, a handler's body, `[label:] BEGIN NOT ATOMIC` — since BEGIN is no reserved word (second review 2026-11-26: `SELECT * FROM t begin WHERE 1 = 1; DROP TABLE x` joined the DROP to the SELECT); THEN / ELSE of a CASE expression are values. MariaDB compound statements that run at once (`BEGIN NOT ATOMIC`, a top-level IF / CASE / LOOP / WHILE / REPEAT / FOR, and fail-closed under sql_mode=ORACLE a leading BEGIN that is not BEGIN WORK or a leading DECLARE) have their body statements classified, a handler's single-statement body included. `CREATE OR REPLACE` is an `alter` finding on MySQL / MariaDB too, as on PostgreSQL and DuckDB. Either plan refuses a statement holding `;` under a client delimiter. A delimiter may be several characters (mysqldump's `;;`). Tests: `Security/MySqlSqlModeTests`, `Security/PgStringModeTests`, `Security/ReadingModePlanTests`, `Security/MySqlClientDelimiterTests`, `Integration/MySqlSqlModeGuardTests` (MySQL 8.4, 9.7, MariaDB 11.8, PostgreSQL; the estimated-plan and DELIMITER cases added 2026-11-26) |
| PostgreSQL marker hash (review 2026-11-25) | §8: a relation marker hashed with `md5()` (completion audit H13) | `hashtextextended(…, 0)` over the same COALESCEd parts, plus each index's own `pg_class.xmin` | `md5()` fails on FIPS-mode servers, so every metadata refresh of such a server ended in error; `hashtextextended` needs PostgreSQL 11, which the stamps query already needs (`pg_proc.prokind`). An index rename changed only the index's `pg_class` row and was not seen. Measured in §14 #10d. Tests: `Integration/MetadataFreshnessIntegrationTests` (the rename failed before) |
| Per-object notes from detail reads (review 2026-11-25) | Notes are per snapshot (`schema_snapshot.notes`) | A provider's `MetadataBundle.Notes` (`ObjectNote(ObjectId, Note)`) is stored as the object's `obj.note`, which the Explorer already shows; SQLite uses it for a view it cannot describe. Internal provider type, not an RPC DTO | Snapshot notes are replaced on every refresh, so a note about one object vanished on the next incremental refresh that did not read it again. Tests: `FileEngines/SqliteMetadataTests` |
