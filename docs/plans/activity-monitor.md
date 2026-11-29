# Activity Monitor backlog

## B0–B7. Remaining verification

- [ ] S2, PostgreSQL. Give a dedicated fixture enough capacity for more than 1,000 concurrent sessions. Verify that the monitor returns the first 1,000 in server priority order. The previous fixture was capped at 600 connections.
- [ ] S11, SQL Server and PostgreSQL. Run the client and database servers on independently controlled clocks. Verify that reported durations use server time and remain correct with clock skew and different time zones. The Docker fixture shares the host clock.
- [ ] Rerun the monitor bench, 20-minute soak and packaged-app smoke at the current revision on Windows and macOS. Check query p95 and tick lag under SQL Server churn with the load generator isolated from the server where practical. Record any intermittent failures still reproducible.

## B8. Query Store and server health

**Start with read-only Query Store discovery on SQL Server.** `MonitorPane.QueryStore` and `Health` are reserved in the contract. Check capability, permissions and database state before offering a new pane.

- [ ] Query Store. Start with one database selected from a bounded, lazily discovered list of eligible databases. Show store state, top resource consumers, regressed queries for bounded recent versus historical windows, and a read-only forced-plan list. Reuse the existing plan viewer. Use the SQL Server identifier quoting service for discovered databases and cover disabled, read-only, inaccessible and large stores. Treat an all-databases summary as a later explicit, capped, cancellable action. Show an engine-specific reason where the capability is absent.
- [ ] Carry the original Query Store limits into the spike. Probe up to 50 databases per discovery call with a two-second timeout each. Compare a recent one-hour window to a seven-day baseline by default, with a 30-day cap. Give pane reads a ten-second timeout and a one-day default when the store exceeds 1 GB. If the summary is added, cap it at 20 databases and report progress and failures per database.
- [ ] Server health. Start with replication lag on SQL Server and PostgreSQL, SQL Server log/tempdb space, and PostgreSQL replication slots and transaction-ID age. Add memory, maintenance progress and database state cards where the engine and role supply the data. Schedule health as secondary work, document thresholds, and test permissions, timeouts and unconfigured features.

## B9. Local alerts

**Start with blocked-session duration on a running Activity tab.** Expand to other rules as their source measurements become available.

- [ ] Store per-profile rules in `store.db`. Evaluate existing monitor samples when available, with duration thresholds, hysteresis and one notification per firing episode. Verify alert, resolve and snooze transitions. Keep query text out of alerts.
- [ ] Extend the rule set with idle head blockers, CPU where measured, deadlocks, replica lag, replication slots, transaction-ID age, log space, Query Store read-only state, and monitor connection loss. Use server timestamps for durations and schedule any missing samples as secondary monitor work.
- [ ] Deliver alerts with an in-app toast and a bounded alert list. Handle a failed rule or lost monitor connection independently of other rules.
- [ ] Consider an opt-in background watcher after the in-app path passes. Cap active watches and require explicit Prod opt-in per profile. Decide whether optional OS notifications justify a new dependency and capability before adding one.
