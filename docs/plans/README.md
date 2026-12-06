# Querithm backlog

Start here for work that is still open. The order below is a suggested implementation sequence. Use the [architecture spec](../ARCHITECTURE.md) for current behavior and the [release notes](../release-notes/) for shipped changes.

| Order | Workstream | Status | First task |
| --- | --- | --- | --- |
| 1 | [Release verification](release-verification.md) | Needs verification | Capture a fresh Windows baseline, then rerun the native Linux WebKitGTK gate. |
| 2 | [Font rendering & typography audit](font-typography-audit.md) | Audited — ready for fixes | Replace unhinted `@fontsource-variable/jetbrains-mono` with hinted static WOFF2 (including italic) and bundle a hinted UI sans-serif font for Windows parity. |
| 3 | [Oracle follow-ups](oracle-follow-ups.md) | Needs verification and fixes | Add a regression test for a typed `COMMIT`, `ROLLBACK`, or DDL ending a read-only transaction. |
| 4 | [Activity Monitor](activity-monitor.md) | Verification and deferred features | Set up fixtures for the two remaining coverage cases. Start new feature work with read-only SQL Server Query Store discovery. |
| 5 | [Engine expansion](engine-expansion.md) | Planned | Run a ClickHouse driver spike before adding a provider or exposing it in the picker. CockroachDB and TiDB each start with a separate compatibility spike. |
| 6 | [Local-first AI Copilot](ai-copilot.md) | Planned | Write the privacy and network tests, then add the sidecar provider interface and loopback Ollama integration. |
| 7 | [Headless CLI and team snippets](devops-cli.md) | Planned | Define the CLI exit-code contract and implement read-only `compare-schema`. Team snippets can start independently using the existing local snippet library. |
| 8 | [Completion Phase 2](completion-phase2.md) | In progress | Slice 1a done (2026-12-06): a shared structural scope; Find usages and Rename resolve names by query level on PostgreSQL, MySQL / MariaDB and Oracle. |

The engine spikes, local Copilot and read-only CLI can start independently against the current app. When a new engine and a shared feature meet, extend the engine's capability checks and tests before claiming support for that combination.

The [SQLite compare follow-up](engine-expansion.md#d1-sqlite-compare) can also start independently. Its first slice is a read-only schema diff between two granted files.

For each implementation slice, follow [CLAUDE.md](../../CLAUDE.md) and the [architecture spec](../ARCHITECTURE.md). Validate new RPC inputs in the sidecar and regenerate the contract when it changes. Cover unsupported capabilities and failure paths. Record performance evidence against §14 and update the spec and release notes when behavior changes.
