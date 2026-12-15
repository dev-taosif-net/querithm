# Querithm backlog

Start here for work that is still open. The order below is a suggested implementation sequence. Use the [architecture spec](../ARCHITECTURE.md) for current behavior and the [release notes](../release-notes/) for shipped changes.

| Order | Workstream | Status | First task |
| --- | --- | --- | --- |
| 1 | [Release verification](release-verification.md) | Needs verification | Capture a fresh Windows baseline, then rerun the native Linux WebKitGTK gate. |
| 2 | [Activity Monitor](activity-monitor.md) | Verification and deferred features | Set up fixtures for the two remaining coverage cases. Start new feature work with read-only SQL Server Query Store discovery. |
| 3 | [Local-first AI Copilot](ai-copilot.md) | Planned | Write the privacy and network tests, then add the sidecar provider interface and loopback Ollama integration. |
| 4 | [Headless CLI and team snippets](devops-cli.md) | Planned | Define the CLI exit-code contract and implement read-only `compare-schema`. Team snippets can start independently using the existing local snippet library. |
| 5 | [Completion Phase 2](completion-phase2.md) | In progress | Slice 1a done (2026-12-06): a shared structural scope; Find usages and Rename resolve names by query level on PostgreSQL, MySQL / MariaDB and Oracle. |
| 6 | [Column suggestions and Enter](2026-12-14-column-suggestions.md) | In progress | Slices 1, 2 and primary key first done (2026-12-14). Next: run the smoke-ui checks on the fixture, then slice 3 (tier-2 column tests per engine). |

Local Copilot and the read-only CLI can start independently against the current app. ClickHouse, CockroachDB and TiDB ship behind the dev setting (see [OPEN-ITEMS](../OPEN-ITEMS.md) for what stays open and the owner decisions before exposing each); when one of them meets a shared feature, extend that engine's capability checks and tests before claiming support for the combination.

For each implementation slice, follow [CLAUDE.md](../../CLAUDE.md) and the [architecture spec](../ARCHITECTURE.md). Validate new RPC inputs in the sidecar and regenerate the contract when it changes. Cover unsupported capabilities and failure paths. Record performance evidence against §14 and update the spec and release notes when behavior changes.
