# Engine expansion backlog

Keep each product behind its own capability checks until the supported workflows pass. Start with ClickHouse, then take CockroachDB and TiDB as separate slices. Pin fixture versions and driver dependencies after the compatibility checks.

## D1. SQLite compare

The app currently refuses schema and data compare for SQLite. The original D1 plan carried forward the schema compare and mixed-key work.

- [ ] Start with a read-only schema diff between two granted SQLite files. Cover supported tables, indexes, views and triggers on temporary fixtures. Design table rebuilds separately and verify constraints, dependent objects and atomic rollback before enabling apply.
- [ ] Start data compare with keys whose uniqueness, equality and order can be proven on both sides in the same snapshots used by the diff. Test nullable and composite keys, rowid aliases, blobs and collations. Refuse ambiguous keys before producing a diff or sync script.
- [ ] Design mixed storage-class keys after the restricted path passes. Define per-value storage class and numeric/text/blob ordering in the compare contract, including cross-engine compatibility.

## D5. ClickHouse

- [ ] Spike the `ClickHouse.Driver` ADO.NET HTTP(S) path. Prove TLS, typed parameters, streaming, server-side cancellation scoped to the query ID, and trimmed publication before pinning the driver. Cover SSH forwarding with the real hostname retained for TLS verification.
- [ ] Add the provider and dialect for execution, metadata, explorer, scripting and supported plans. Verify unsigned integers, exact decimals, `DateTime64`, nullability and nested Arrow values, with lossless fallbacks. Use explicit query identity and capability refusals where HTTP requests lack a stable session.
- [ ] Decide append import after proving partial-write reporting and ambiguous-failure handling. Keep ordinary transactions, primary-key grid editing and compare apply unavailable until their semantics are proven. A MergeTree sorting key is insufficient to establish a unique row.

## D6. CockroachDB

- [ ] Spike Npgsql against a pinned single-node fixture. Verify product detection, TLS, SSH, cancel/reuse, permissions and SQLSTATE handling. Confirm the fixture's license terms before the distributed tests and keep the existing decision to use no license or telemetry key.
- [ ] Add CockroachDB-specific capabilities, catalog reads and text plan support. Test metadata invalidation, identifier behavior, Arrow precision, and guarded `EXPLAIN ANALYZE`.
- [ ] Exercise serialization conflicts and ambiguous outcomes in a separate ephemeral multi-node fixture. Surface `40001` and `40003` clearly. Restrict retries to explicitly safe app-owned operations. Verify provider-specific editing, import, compare and monitoring before exposing each capability.

## D7. TiDB

- [ ] Spike MySqlConnector against a pinned TiDB fixture. Verify product detection, TLS, SSH, server-side query cancellation through the supported topology, and transaction limits.
- [ ] Add TiDB-specific catalogs, plan rendering, metadata markers and capability checks. Test exact decimals, unsigned values, time types, guarded actual plans, and explicit refusals for unsupported object kinds on the pinned version.
- [ ] Verify transaction conflicts, DDL auto-commit, size limits, cancellation and partial or ambiguous failures. Use a separate PD/TiKV fixture for distributed failures. Validate TiDB edit/import/compare/monitor behavior on its own fixture before exposing those features.

## Release gate per engine

- [ ] Record supported or degraded behavior, reasons and test evidence for editor intelligence, sessions, read/write safety, plans, metadata, editing/import, compare/refactor, monitoring and shared UI workflows. Extend Copilot and CLI coverage once those features exist.
- [ ] Run integration and UI smoke against the pinned fixture, then dependency/license checks, trimmed self-test on each supported RID, and installer size and regression benchmarks. Use the current release budget of 120 MB per installer and 150 MB for the Linux AppImage. Update [architecture §§14 and 16](../ARCHITECTURE.md#14-performance-gates-and-benchmark-procedure), [README](../../README.md), [CLAUDE.md](../../CLAUDE.md), and the release notes before exposing the engine in the picker.
