# Querithm backlog

Start here for work that is still open. The order below is a suggested implementation sequence. Use the [architecture spec](../ARCHITECTURE.md) for current behavior and the [release notes](../release-notes/) for shipped changes.

| Order | Workstream | Status | First task |
| --- | --- | --- | --- |
| 1 | [Release verification](release-verification.md) | Needs verification | Capture a fresh Windows baseline, then rerun the native Linux WebKitGTK gate. |
| 2 | [Local-first AI Copilot](ai-copilot.md) | Planned | Write the privacy and network tests, then add the sidecar provider interface and loopback Ollama integration. |
| 3 | [Headless CLI and team snippets](devops-cli.md) | Planned | Define the CLI exit-code contract and implement read-only `compare-schema`. Team snippets can start independently using the existing local snippet library. |
| 4 | [Two-row top bar (option B)](../AuditReport/2026-12-21-two-row-top-bar.md) | Owner chose option B; plan ready, the four §3 decisions taken 2026-12-22 (recommended options) | S0: F5 on a comments-only selection runs nothing (per-engine regression tests first). |
| 5 | [Result set chips that do not fit](../AuditReport/2026-12-21-result-set-chips-overflow.md) | Plan ready, decisions taken (§4) | S1: the scrolling chip strip that keeps the selected chip in view. |
| 6 | [Apache Cassandra](cassandra.md) (Phase D8) | Planned, not started; six owner decisions with recommended answers in its §3 | Slice P (useful without Cassandra: a tab with no database must not inherit another tab's) and the S0 spike that decides the driver. |

Local Copilot and the read-only CLI can start independently against the current app. ClickHouse, CockroachDB and TiDB ship behind the dev setting (see [OPEN-ITEMS](../OPEN-ITEMS.md) for what stays open and the owner decisions before exposing each); when one of them meets a shared feature, extend that engine's capability checks and tests before claiming support for the combination.

For each implementation slice, follow [CLAUDE.md](../../CLAUDE.md) and the [architecture spec](../ARCHITECTURE.md). Validate new RPC inputs in the sidecar and regenerate the contract when it changes. Cover unsupported capabilities and failure paths. Record performance evidence against §14 and update the spec and release notes when behavior changes.
