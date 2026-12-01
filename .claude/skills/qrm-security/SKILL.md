---
name: qrm-security
description: In-depth security test of Querithm — devil's-advocate threat model, auto-picked attacker agents per attack surface (RPC/socket, webview/Tauri, secrets/keyring, SQL injection and guard bypass per engine, file sandbox and imports, TLS/SSH, DuckDB/SQLite, supply chain, updater), real hostile probes against the local app and Docker fixture only, every §13 rule verified with evidence, then a report in docs/AuditReport/. Optional "fix" mode fixes findings test-first and appends an after-the-fixes section. Use when the user types /qrm-security [focus] [fix].
argument-hint: "[focus, e.g. 'rpc' / 'secrets' / 'postgres' / blank = everything] [fix]"
---

# /qrm-security — attack it, prove it, write it up

Arguments: **$ARGUMENTS**

- `fix` present → after the report, fix findings (Phase 6). Otherwise **test and report only: change no production
  code** (new security tests that pass on current code may be added only in `fix` mode).
- Other words = focus (a surface, engine or feature). Blank = the whole app.

Run every phase without asking between them. Ask only before starting Docker, or before anything that would touch
something outside this machine.

## Hard limits (never cross)
- Attack **only** this repo's code, the locally built sidecar/UI/dev bridge, and the local Docker fixture
  (`scripts/bench/docker/compose.yml`). No external hosts, no real credentials, no scanning other machines or ports
  that aren't ours. Not the owner's installed app or its `store.db`/keyring: use a temp `appDataDir` and a test keyring
  account prefix, and clean them up.
- Exploit code, payloads and probes live in the **session scratchpad**; only regression tests go in the repo (in `fix`
  mode). The report describes reproductions in words and minimal snippets, never a ready-to-use weaponised script, and
  contains no real secret (use fixture values, redacted).
- A finding is real only with a reproduction (a failing test, a probe output, or code proof with exact file:line). Mark
  anything else "suspected" and say what would confirm it.

**Read first:** `docs/ARCHITECTURE.md` §13 (every rule) and §16 (accepted deviations — not findings unless the reason no
longer holds), the latest `docs/AuditReport/security-audit-*.md` (re-check every earlier finding: still fixed?), and
the list of `sidecar/Querithm.Tests/Security/*` suites. Report shape: same as
`docs/AuditReport/performance-stress-postmortem-2026-11-30.md` (short answer first, how tested, tables, ranked
findings, what is fine, order, limits) with the security content below.

## Phase 0 — Scope and baseline
1. Record branch + commit, OS, tree state, and what changed since the last security audit (`git log` from its date):
   new RPCs (`sidecar/Querithm.Contract`), new Tauri commands/capabilities, new dependencies, new file formats.
2. Baseline gate, results recorded as-is:
   - `dotnet test sidecar --filter "FullyQualifiedName~Security"` (log to a file, never `| head`).
   - Vitest security-relevant suites (ipc, bridge, webview boundary).
   - `gitleaks git --redact --config .gitleaks.toml .` and `gitleaks dir …`.
   - `pnpm audit --prod --audit-level high`, `dotnet list sidecar package --vulnerable --include-transitive`,
     `cargo audit` in CI only (no local Rust toolchain — say so).
3. Docker fixture up? (ask once if not). Without it, server-engine TLS/auth probes are skipped and listed in §Limits.

## Phase 1 — Devil's advocate threat model
One `general-purpose` agent gets §13, the RPC list, the Tauri capability file (`src-tauri/capabilities/`), and the
change list — not your opinion. It returns, ranked: attacker positions (a script in the webview, another local user /
process, a malicious or compromised DB server, a man in the middle, a hostile file the user opens, a malicious update,
a poisoned dependency), the assets (passwords, SSH keys, connection strings, query results, history, the user's files,
production data), and the 10–20 most likely ways in **for this codebase now**.

## Phase 2 — Pick attacker agents
From the threat model and the focus, pick 3–8 surfaces; each gets a `general-purpose` agent spawned **in one message**
so they run in parallel. Each agent reads the code, writes probes in the scratchpad, runs them locally, and returns
findings as: surface, §13 rule, file:line, reproduction (steps + observed result), impact, severity
(Critical / High / Medium / Low), and the regression test that would guard it. Pool:

| Surface | What to attack |
|---|---|
| Sidecar socket + RPC boundary | Connect without / with a wrong launch token, replay, other-user access to the socket path; malformed JSON-RPC (split frames, huge ids, deep nesting, wrong types, oversize params) on **every** RPC in the contract; resource bounds (§13 rule 13); Arrow frames with bad lengths |
| Webview, CSP, Tauri shell | CSP holes (inline script, `eval`, remote `connect-src`), XSS through server-returned names, messages, plan XML, markdown, error text, column values in grid/chart/export; Tauri commands callable from the webview with forged args; capability scope (`fs`, `dialog`), no `http`/shell; dev bridge spoofing |
| Secrets & keyring (rule 1) | Secret reaching `store.db`, logs, crash dumps, history, monitor text, exports, autosave, error messages, IPC echoes; log scrubber bypasses (encodings, JSON, URI userinfo, unusual keys, Oracle/DuckDB secret syntax); keyring account injection; profile endpoint change carrying old credentials; file permissions on Unix |
| SQL injection & guards (rule 7), per engine | Every place the app builds SQL (metadata, edit grid, compare/sync scripts, import, refactor, DuckDB/SQLite attach) with hostile identifiers (quotes, brackets, backticks, NUL, unicode look-alikes, very long names); destructive/prod-guard bypass via comments, nested comments, batch separators (`GO`, `DELIMITER`, `/`), CTEs, `EXEC`/dynamic SQL, multi-statement, dialect quirks — for **SqlServer, Postgres, MySql/MariaDB, Oracle, Sqlite, DuckDb**; regex over SQL anywhere (forbidden) |
| Files & sandbox (rule 6) | Path traversal, symlinks/junctions, UNC/device paths, grant token reuse/forgery, writes outside `<appDataDir>/querithm` or the granted DB + journal/WAL/SHM; hostile CSV/JSON/XLSX/`.qschema.json`/`.sqlbook` (huge, deep, zip bombs, formula injection on export) |
| Network: TLS & SSH (rules 2–4) | Downgrade/MITM against the fixture (plaintext fallback, `TrustServerCertificate`, PG clear-text auth while unverified, MySQL SslMode), SSH host-key verification and the forward binding (127.0.0.1 only, no other TCP listener) |
| Embedded engines (rule 12) | DuckDB extension install/load, `COPY`/`read_*` to arbitrary paths, `ATTACH`, HTTP filesystems, config changed by user SQL; SQLite `load_extension`, `ATTACH`, `VACUUM INTO` outside the grant |
| Supply chain & updater (rules 10–11) | Updater signature + version check (downgrade), pinned action SHAs, lockfile integrity, new deps' licence/network/reflection behaviour, trimming roots, gitleaks allowlist too broad, fixture credentials that could work outside Docker |

## Phase 3 — Verify
Re-run every reported reproduction yourself. Drop what doesn't reproduce (or keep it as "suspected" with the reason).
Check each against §16 accepted deviations. De-duplicate across agents.

## Phase 4 — §13 rule matrix
For **every** §13 rule (1–13 and any newer): the tests that cover it, whether they ran green, the probe that tried to
break it, and a verdict (Holds / Finding Sx / Not tested + why). A rule with no test at all is itself a finding.

## Phase 5 — The report
Write `docs/AuditReport/security-audit-<yyyy-mm-dd>.md` (add `-<focus>` when focused):

1. Title, **Question asked**, **Short answer** (numbered top findings, one line each with severity), **Scope** (commit,
   machine, builds, fixture, what changed since the last audit).
2. **§1 How it was tested** — threat model summary (attacker positions, assets) and a table of surfaces: agent, what was
   attacked, number of probes.
3. **§2 Baseline** — Security suite, gitleaks, dependency audits: result and counts.
4. **§3 §13 rule matrix** — table from Phase 4.
5. **§4 Findings** — `S1…Sn`, ranked Critical / High / Medium / Low. Each: attacker position, reproduction (words +
   minimal snippet), impact, root cause (file:line), engines affected, suggested fix, guarding test.
6. **§5 Earlier findings re-checked** — each finding from the last audit: still fixed / regressed.
7. **§6 What held** — attacks that failed, with the control that stopped them.
8. **§7 Recommended order** of fixes.
9. **§8 Limits** — surfaces or engines not covered and why, Rust not built locally, real OS keyrings / WebView2 not
   exercised, "bounded audit, not proof of no vulnerabilities".

Plain English, short sentences. No real secrets, hostnames or user data in the report.

## Phase 6 — Only with `fix`
For each finding in order: write the security test first in `sidecar/Querithm.Tests/Security/` (or the matching Vitest
suite) and watch it fail, then fix — enforcement in the sidecar, not only the UI; every engine; scrubber updated for any
new secret name; §16 entry if a rule's wording must change. Re-run the probe that found it. Gate: full `pnpm test`, IT if
the fixture is up, gitleaks, audits, `smoke-ui.mjs` if a workflow changed. Run `/review-fix`. Append **§9 After the
fixes (<date>)** to the report: status per finding, what changed, tests added, gate results, still open.

## Phase 7 — Summary to the user
Report path, findings by severity (one line each), what held, what wasn't covered and why, suites run. In `fix` mode:
fixed / still open. Delete the temp appDataDir and test keyring entries; stop processes you started; leave Docker as you
found it. Do not commit unless asked.
