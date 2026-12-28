# Querithm backlog

Start here for work that is still open. The order below is a suggested implementation sequence. Use the [architecture spec](../ARCHITECTURE.md) for current behavior and the [release notes](../release-notes/) for shipped changes.

| Order | Workstream | Status | First task |
| --- | --- | --- | --- |
| 1 | [Release verification](release-verification.md) | Needs verification | Capture a fresh Windows baseline, then rerun the native Linux WebKitGTK gate. |
| 2 | [Local-first AI Copilot](ai-copilot.md) | Planned | Write the privacy and network tests, then add the sidecar provider interface and loopback Ollama integration. |
| 3 | [Headless CLI and team snippets](devops-cli.md) | Planned | Define the CLI exit-code contract and implement read-only `compare-schema`. Team snippets can start independently using the existing local snippet library. |
| 4 | [Redis and Valkey](redis.md) | Sessions 1 (spike) and 2 (the `commandLines` trait) done 2026-12-28, one slice per session | Session 3, 4 or 5, in any order. The owner answers R2 before session 3, R3 before session 4, R1 and R10 before session 5. |

Local Copilot and the read-only CLI can start independently against the current app. ClickHouse, CockroachDB, TiDB (since 2026-12-14) and Cassandra (since 2026-12-25, built after [its plan](cassandra.md)) are active engines (see [OPEN-ITEMS](../OPEN-ITEMS.md) for what stays open); when one of them meets a shared feature, extend that engine's capability checks and tests before claiming support for the combination.

For each implementation slice, follow [CLAUDE.md](../../CLAUDE.md) and the [architecture spec](../ARCHITECTURE.md). Validate new RPC inputs in the sidecar and regenerate the contract when it changes. Cover unsupported capabilities and failure paths. Record performance evidence against §14 and update the spec and release notes when behavior changes.
