using Microsoft.Data.SqlClient;
using Npgsql;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core;
using Querithm.Providers.SqlServer;

namespace Querithm.Tests.Integration;

// BlockedSession is one alert for the whole server. Even a lock in another test database
// can fire it first or prevent the ten consecutive clear seconds needed to resolve it.
[CollectionDefinition("monitor-isolated", DisableParallelization = true)]
public sealed class IsolatedMonitorCollection;

/// <summary>
/// Server health, Query Store and local alerts (B8, B9) on the real fixture engines. Enable with QUERITHM_IT=1. Runs alone.
/// </summary>
public class MonitorHealthTests
{
    public abstract class Rows(Engine engine) : MonitorIntegrationTests.Fixture(engine)
    {
        protected async Task<HealthCard[]> HealthAsync(string monitorId, Func<HealthCard[], bool>? until = null) =>
            (await WaitSnapshot(monitorId, s => s.Health is { } h && (until == null || until(h)), 45_000)).Health!;

        protected async Task<MonitorStartResult> StartAsUserAsync(string user, string password, params MonitorPane[] panes)
        {
            var p = await Host.Rpc.ProfileSave(Profile with { Id = "", Name = user, Username = user });
            await Host.Rpc.SessionOpen(new SessionOpenParams { ProfileId = p.Id, Secret = password });
            return await Host.Rpc.MonitorStart(new MonitorStartParams { ProfileId = p.Id, IntervalMs = 1_000, Panes = panes });
        }

        protected async Task<MonitorAlertEvent> WaitAlert(Func<MonitorAlertEvent, bool> until, int timeoutMs = 45_000)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                if (Host.Notifier.Of<MonitorAlertEvent>().FirstOrDefault(until) is { } e) return e;
                await Task.Delay(100);
            }
            throw new Xunit.Sdk.XunitException("No matching alert. Events: " + string.Join(" | ", Host.Notifier.Of<MonitorAlertEvent>().Select(e =>
                string.Join(",", e.Alerts.Rules.Where(r => r.Rule.Enabled).Select(r => $"{r.Rule.Kind}={r.State}:{r.Reason}")) + " [" + string.Join(",", e.Alerts.Alerts.Select(a => $"{a.Kind} {a.State} {a.Message}")) + "]")));
        }

        [IntegrationFact]
        public async Task AL1_a_blocked_session_fires_one_alert_without_query_text_and_resolves_after_the_blocker_ends()
        {
            // Only the Deadlocks pane is on: the rule makes the monitor read the sessions itself.
            var m = await StartAsync(MonitorPane.Deadlocks);
            await Host.Rpc.MonitorSetAlertRules(new MonitorAlertRulesParams { MonitorId = m.MonitorId, Rules = [new AlertRuleChange { Kind = AlertRuleKind.BlockedSession, Enabled = true, Threshold = 5, ForSeconds = 0 }] });
            var (holder, victim, done) = await BlockingPairAsync();
            var fired = await WaitAlert(e => e.Notify.Length > 0);
            var alert = Assert.Single(fired.Notify);
            Assert.Equal((AlertRuleKind.BlockedSession, AlertState.Firing), (alert.Kind, alert.State));
            Assert.Equal(Spid(victim), alert.SessionId);
            Assert.Contains($"by session {Spid(holder)}", alert.Message);
            Assert.DoesNotContain("UPDATE", alert.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("it-victim", alert.Message);
            await Task.Delay(3_000); // three more ticks over the threshold
            await ExecAsync(holder, "ROLLBACK");
            await done.WaitAsync(TimeSpan.FromSeconds(15));
            var resolved = await WaitAlert(e => e.Alerts.Alerts.Any(a => a.Id == alert.Id && a.State == AlertState.Resolved));
            Assert.Empty(resolved.Notify);
            Assert.Single(Host.Notifier.Of<MonitorAlertEvent>().SelectMany(e => e.Notify)); // one notification for the episode
        }

        [IntegrationFact]
        public async Task O4_the_own_tab_banner_shows_while_a_monitor_runs_with_how_long_the_victim_has_waited()
        {
            // Regression: PostgreSQL rows had no lock-wait time, so a running monitor answered "0 ms" and the banner never showed.
            await Host.Rpc.TxBegin(new SessionRef { SessionId = SessionId });
            var (done, _, _) = await Host.RunAsync(SessionId, $"UPDATE {Table} SET v = v + 1 WHERE id = 2");
            Assert.Equal(ExecState.Done, done.State);
            var victim = await OpenForeignAsync("banner-victim2");
            var released = Blocked(victim, $"UPDATE {Table} SET v = v + 10 WHERE id = 2");
            await StartAsync();
            SessionBlockingEvent? shown = null;
            for (var i = 0; i < 300 && shown == null; i++)
            {
                await Task.Delay(100);
                shown = Host.Notifier.Of<SessionBlockingEvent>().LastOrDefault(e => e.SessionId == SessionId && e.BlockedCount > 0 && e.Source == "monitor");
            }
            Assert.NotNull(shown);
            Assert.InRange(shown.MaxWaitMs, 5_000, 60_000);
            await Host.Rpc.TxRollback(new SessionRef { SessionId = SessionId });
            await released.WaitAsync(TimeSpan.FromSeconds(15));
        }
    }

    [Collection("monitor-isolated")]
    public class SqlServer() : Rows(Engine.Mssql)
    {
        static HealthCard One(HealthCard[] cards, HealthKind kind, string subject) =>
            Assert.Single(cards, c => c.Kind == kind && c.Subject == subject);

        [IntegrationFact]
        public async Task HE1_health_reads_log_tempdb_memory_database_states_and_says_what_is_not_configured()
        {
            await using var admin = await OpenForeignAsync("he1-admin");
            await ExecAsync(admin, "IF DB_ID('MonitorOffline') IS NULL CREATE DATABASE MonitorOffline; ALTER DATABASE MonitorOffline SET OFFLINE WITH ROLLBACK IMMEDIATE;");
            try
            {
                var m = await StartAsync(MonitorPane.Health);
                var cards = await HealthAsync(m.MonitorId);
                Assert.DoesNotContain(cards, c => c.Level == HealthLevel.Unknown);
                var log = One(cards, HealthKind.LogSpace, "MonitorIT");
                Assert.InRange(log.Value!.Value, 0, 100);
                Assert.Contains("can grow to", log.Note); // the volume's free space bounds a log without a maximum size
                Assert.InRange(One(cards, HealthKind.TempdbSpace, "tempdb").Value!.Value, 0, 100);
                Assert.NotNull(One(cards, HealthKind.Memory, "Queries waiting for a memory grant").Value);
                Assert.True(One(cards, HealthKind.Memory, "SQL Server process").Value > 50_000_000);
                var offline = One(cards, HealthKind.DatabaseState, "MonitorOffline");
                Assert.Equal((HealthLevel.Info, "OFFLINE"), (offline.Level, offline.Note));
                var replicas = Assert.Single(cards, c => c.Kind == HealthKind.ReplicaLag);
                Assert.Equal(HealthLevel.Info, replicas.Level);
                Assert.Null(replicas.Value); // never "0 ms behind" where there is no replica
            }
            finally { await ExecAsync(admin, "ALTER DATABASE MonitorOffline SET ONLINE; DROP DATABASE MonitorOffline;"); }
        }

        [IntegrationFact]
        public async Task HE2_a_log_that_cannot_grow_is_measured_against_its_maximum_and_the_log_rule_fires_per_database()
        {
            await using var admin = await OpenForeignAsync("he2-admin");
            await ExecAsync(admin, "USE master; IF DB_ID('MonitorSmallLog') IS NOT NULL BEGIN ALTER DATABASE MonitorSmallLog SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE MonitorSmallLog; END; CREATE DATABASE MonitorSmallLog;");
            await ExecAsync(admin, "ALTER DATABASE MonitorSmallLog MODIFY FILE (NAME = MonitorSmallLog_log, FILEGROWTH = 1MB); ALTER DATABASE MonitorSmallLog MODIFY FILE (NAME = MonitorSmallLog_log, SIZE = 10MB, MAXSIZE = 10MB); ALTER DATABASE MonitorSmallLog SET RECOVERY SIMPLE;");
            await ExecAsync(admin, "USE MonitorSmallLog; CREATE TABLE dbo.fill(b char(7000) NOT NULL);");
            try
            {
                var filler = await OpenForeignAsync("he2-filler");
                await ExecAsync(filler, "USE MonitorSmallLog; BEGIN TRAN; DECLARE @i int = 0; WHILE @i < 900 BEGIN INSERT dbo.fill VALUES ('x'); SET @i += 1; END; CHECKPOINT;"); // the checkpoint refreshes why the log cannot be reused
                // Start sampling after CHECKPOINT so a mid-fill snapshot cannot precede the reuse reason.
                var m = await StartAsync(MonitorPane.Health);
                await Host.Rpc.MonitorSetAlertRules(new MonitorAlertRulesParams { MonitorId = m.MonitorId, Rules = [new AlertRuleChange { Kind = AlertRuleKind.LogSpace, Enabled = true, Threshold = 60, ForSeconds = 0 }] });
                var cards = await HealthAsync(m.MonitorId, h => h.Any(c => c.Subject == "MonitorSmallLog" && c.Value > 60));
                var log = One(cards, HealthKind.LogSpace, "MonitorSmallLog");
                Assert.Contains("cannot grow", log.Note);
                Assert.Contains("ACTIVE_TRANSACTION", log.Note);
                var fired = await WaitAlert(e => e.Notify.Any(a => a.Kind == AlertRuleKind.LogSpace));
                Assert.Contains("MonitorSmallLog", Assert.Single(fired.Notify).Message);
            }
            finally { await ExecAsync(admin, "USE master; ALTER DATABASE MonitorSmallLog SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE MonitorSmallLog;"); }
        }

        [IntegrationFact]
        public async Task HE3_without_VIEW_SERVER_STATE_the_pane_says_so_and_without_VIEW_ANY_DEFINITION_the_log_limit_is_not_guessed()
        {
            await using var admin = await OpenForeignAsync("he3-admin");
            await ExecAsync(admin, "USE master; IF SUSER_ID('it_he3') IS NULL CREATE LOGIN it_he3 WITH PASSWORD = 'It_He3_2026!', CHECK_POLICY = OFF; REVOKE VIEW SERVER STATE FROM it_he3; USE MonitorIT; IF USER_ID('it_he3') IS NULL CREATE USER it_he3 FOR LOGIN it_he3;");
            var m = await StartAsUserAsync("it_he3", "It_He3_2026!", MonitorPane.Health);
            var s = await WaitSnapshot(m.MonitorId, x => x.Status.Any(st => st.Pane == MonitorPane.Health && st.State == PaneState.Degraded));
            Assert.Contains("VIEW SERVER STATE", s.Status.Single(x => x.Pane == MonitorPane.Health).Reason);
            await Host.Rpc.MonitorStop(new MonitorRef { MonitorId = m.MonitorId });

            await ExecAsync(admin, "USE master; GRANT VIEW SERVER STATE TO it_he3;");
            var m2 = await Host.Rpc.MonitorStart(new MonitorStartParams { ProfileId = Host.Services.Profiles.List().Single(p => p.Username == "it_he3").Id, IntervalMs = 1_000, Panes = [MonitorPane.Health] });
            var cards = await HealthAsync(m2.MonitorId);
            var log = One(cards, HealthKind.LogSpace, "MonitorIT");
            Assert.Null(log.Value);
            Assert.Contains("VIEW ANY DEFINITION", log.Note);
            Assert.Equal(HealthLevel.Info, log.Level);
        }

        // ---- Query Store ----

        const string OddName = "Monitor]QS'it"; // quoted by the quoting service, never by hand

        async Task<string> QueryStoreDatabasesAsync(SqlConnection admin)
        {
            string Q(string n) => "[" + n.Replace("]", "]]") + "]";
            foreach (var name in new[] { OddName, "MonitorQsOff", "MonitorQsReadOnly" })
                await ExecAsync(admin, $"USE master; IF DB_ID(N'{name.Replace("'", "''")}') IS NULL CREATE DATABASE {Q(name)};");
            await ExecAsync(admin, $"ALTER DATABASE {Q(OddName)} SET QUERY_STORE = ON (OPERATION_MODE = READ_WRITE, QUERY_CAPTURE_MODE = ALL, INTERVAL_LENGTH_MINUTES = 1, DATA_FLUSH_INTERVAL_SECONDS = 60); ALTER DATABASE {Q(OddName)} SET QUERY_STORE CLEAR;");
            await ExecAsync(admin, "ALTER DATABASE MonitorQsOff SET QUERY_STORE = OFF; ALTER DATABASE MonitorQsReadOnly SET QUERY_STORE = ON (OPERATION_MODE = READ_ONLY);");
            // A store just cleared may lose the next query (CI 2026-12-22, QS5: the queries after it had ids 1 to 5, it had none).
            await UntilRecordedAsync(admin, Q(OddName), "marker_ready", "SELECT COUNT(*) AS marker_ready FROM sys.objects;");
            return Q(OddName);
        }

        /// <summary>Runs <paramref name="run"/> until the database's store has recorded it with its run (gives up after 60 s); leaves the connection in that database.</summary>
        static async Task UntilRecordedAsync(SqlConnection admin, string db, string marker, string run)
        {
            var deadline = DateTime.UtcNow.AddSeconds(60);
            await ExecAsync(admin, $"USE {db};");
            while (true)
            {
                await ExecAsync(admin, run);
                await ExecAsync(admin, "EXEC sp_query_store_flush_db;");
                var seen = await ScalarAsync(admin, $"SELECT COUNT(*) FROM sys.query_store_query_text t JOIN sys.query_store_query q ON q.query_text_id = t.query_text_id JOIN sys.query_store_plan p ON p.query_id = q.query_id JOIN sys.query_store_runtime_stats s ON s.plan_id = p.plan_id WHERE t.query_sql_text LIKE 'SELECT COUNT(*) AS {marker} %'");
                if (Convert.ToInt32(seen) > 0) return;
                Assert.True(DateTime.UtcNow <= deadline, $"Query Store did not record {marker} within 60 s");
                await Task.Delay(250);
            }
        }

        [IntegrationFact]
        public async Task QS1_the_database_list_tells_readable_off_and_read_only_stores_apart_and_pages_by_name()
        {
            var admin = (SqlConnection)await OpenForeignAsync("qs1-admin");
            await QueryStoreDatabasesAsync(admin);
            var m = await StartAsync(MonitorPane.Sessions);
            await WaitSnapshot(m.MonitorId, s => s.Sessions != null);
            var r = await Host.Rpc.MonitorQueryStoreDatabases(new QueryStoreDatabasesParams { MonitorId = m.MonitorId });
            QueryStoreDatabase Db(string n) => Assert.Single(r.Databases, d => d.Name == n);
            Assert.Equal(QueryStoreState.ReadWrite, Db(OddName).State);
            Assert.NotNull(Db(OddName).MaxSizeMb);
            Assert.Equal(QueryStoreState.Off, Db("MonitorQsOff").State);
            Assert.Contains("QUERY_STORE = ON", Db("MonitorQsOff").Reason);
            Assert.Equal(QueryStoreState.ReadOnly, Db("MonitorQsReadOnly").State);
            Assert.False(Db("MonitorQsReadOnly").StoppedCollecting); // somebody set it so: not a fault
            Assert.DoesNotContain(r.Databases, d => d.Name is "master" or "tempdb" or "msdb");
            Assert.False(r.More);
            var rest = await Host.Rpc.MonitorQueryStoreDatabases(new QueryStoreDatabasesParams { MonitorId = m.MonitorId, After = "MonitorQsOff" });
            Assert.DoesNotContain(rest.Databases, d => d.Name is "MonitorQsOff" or "MonitorIT");
            Assert.Contains(rest.Databases, d => d.Name == "MonitorQsReadOnly");
        }

        [IntegrationFact]
        public async Task QS2_top_consumers_forced_plans_and_a_plan_come_from_an_oddly_named_database()
        {
            var admin = (SqlConnection)await OpenForeignAsync("qs2-admin");
            var db = await QueryStoreDatabasesAsync(admin);
            await ExecAsync(admin, $"USE {db}; DROP TABLE IF EXISTS dbo.qs; CREATE TABLE dbo.qs(id int IDENTITY PRIMARY KEY, v int NOT NULL); INSERT dbo.qs(v) SELECT TOP (5000) 1 FROM sys.all_objects a CROSS JOIN sys.all_objects b;");
            await ExecAsync(admin, "EXEC('CREATE OR ALTER PROCEDURE dbo.qs_proc AS SELECT COUNT(*) AS marker_proc FROM dbo.qs WHERE v = 1;')");
            for (var i = 0; i < 20; i++) await ExecAsync(admin, "EXEC dbo.qs_proc; EXEC sp_executesql N'SELECT SUM(v) AS marker_adhoc FROM dbo.qs WHERE id > @p', N'@p int', 0;");
            await ExecAsync(admin, "EXEC sp_query_store_flush_db; DECLARE @q bigint, @p bigint; SELECT TOP (1) @q = q.query_id, @p = p.plan_id FROM sys.query_store_query q JOIN sys.query_store_plan p ON p.query_id = q.query_id JOIN sys.query_store_query_text t ON t.query_text_id = q.query_text_id WHERE t.query_sql_text LIKE '%marker_adhoc%' AND q.object_id = 0 AND t.query_sql_text NOT LIKE '%query_store%'; EXEC sp_query_store_force_plan @q, @p;");
            var m = await StartAsync(MonitorPane.Sessions);
            await WaitSnapshot(m.MonitorId, s => s.Sessions != null);

            var top = await Host.Rpc.MonitorQueryStore(new QueryStoreParams { MonitorId = m.MonitorId, Database = OddName, OrderBy = "reads" });
            Assert.Equal(QueryStoreState.ReadWrite, top.Store.State);
            Assert.Equal(1, top.IntervalMinutes);
            Assert.NotNull(top.RecentFrom);
            var proc = Assert.Single(top.Rows, r => r.Text!.Contains("marker_proc"));
            Assert.Equal("dbo.qs_proc", proc.Object);
            Assert.Equal(20, proc.Executions);
            Assert.True(proc.AvgReads > 1 && Math.Abs(proc.TotalReads!.Value - proc.AvgReads!.Value * 20) < 1);
            Assert.True(proc.AvgDurationMs is > 0 and < 10_000);
            Assert.Equal(top.Rows.Select(r => r.TotalReads).OrderDescending(), top.Rows.Select(r => r.TotalReads));

            var forced = await Host.Rpc.MonitorQueryStore(new QueryStoreParams { MonitorId = m.MonitorId, Database = OddName, View = QueryStoreView.Forced });
            var f = Assert.Single(forced.Rows);
            Assert.Contains("marker_adhoc", f.Text);
            Assert.Equal(0, f.ForceFailures);

            var plan = await Host.Rpc.MonitorQueryStorePlan(new QueryStorePlanParams { MonitorId = m.MonitorId, Database = OddName, PlanId = f.PlanId });
            Assert.NotNull(plan.Plan);
            Assert.Contains("marker_adhoc", plan.Text);
            var gone = await Host.Rpc.MonitorQueryStorePlan(new QueryStorePlanParams { MonitorId = m.MonitorId, Database = OddName, PlanId = long.MaxValue });
            Assert.Contains("no longer", gone.Reason);

            // Off, unknown and read-only stores answer with their state, not with an error.
            var off = await Host.Rpc.MonitorQueryStore(new QueryStoreParams { MonitorId = m.MonitorId, Database = "MonitorQsOff" });
            Assert.Equal((QueryStoreState.Off, 0), (off.Store.State, off.Rows.Length));
            var none = await Host.Rpc.MonitorQueryStore(new QueryStoreParams { MonitorId = m.MonitorId, Database = "x]; DROP DATABASE MonitorQsOff; --" });
            Assert.Contains("no such", none.Store.Reason);
            var readOnly = await Host.Rpc.MonitorQueryStore(new QueryStoreParams { MonitorId = m.MonitorId, Database = "MonitorQsReadOnly", View = QueryStoreView.Regressed });
            Assert.Equal(QueryStoreState.ReadOnly, readOnly.Store.State);
        }

        [IntegrationFact]
        public async Task QS3_a_login_without_access_or_permission_gets_the_reason_per_database()
        {
            var admin = (SqlConnection)await OpenForeignAsync("qs3-admin");
            var db = await QueryStoreDatabasesAsync(admin);
            await ExecAsync(admin, $"USE master; IF SUSER_ID('it_qs3') IS NULL CREATE LOGIN it_qs3 WITH PASSWORD = 'It_Qs3_2026!', CHECK_POLICY = OFF; USE MonitorIT; IF USER_ID('it_qs3') IS NULL CREATE USER it_qs3 FOR LOGIN it_qs3; USE MonitorQsReadOnly; IF USER_ID('it_qs3') IS NULL CREATE USER it_qs3 FOR LOGIN it_qs3; USE {db}; IF USER_ID('it_qs3') IS NULL CREATE USER it_qs3 FOR LOGIN it_qs3; GRANT VIEW DATABASE STATE TO it_qs3;");
            var m = await StartAsUserAsync("it_qs3", "It_Qs3_2026!", MonitorPane.Sessions);
            await WaitSnapshot(m.MonitorId, s => s.Sessions != null);
            var r = await Host.Rpc.MonitorQueryStoreDatabases(new QueryStoreDatabasesParams { MonitorId = m.MonitorId });
            Assert.Equal(QueryStoreState.ReadWrite, r.Databases.Single(d => d.Name == OddName).State); // needs no server permission
            var denied = r.Databases.Single(d => d.Name == "MonitorQsReadOnly");
            Assert.Equal(QueryStoreState.Inaccessible, denied.State);
            Assert.Contains("VIEW DATABASE STATE", denied.Reason);
            var outside = r.Databases.Single(d => d.Name == "MonitorQsOff");
            Assert.Equal(QueryStoreState.Inaccessible, outside.State);
            Assert.Contains("no access", outside.Reason);
            var read = await Host.Rpc.MonitorQueryStore(new QueryStoreParams { MonitorId = m.MonitorId, Database = "MonitorQsReadOnly" });
            Assert.Equal(QueryStoreState.Inaccessible, read.Store.State); // the reason again, not the server's raw error
            // The monitor connection survived the refusals.
            await WaitSnapshot(m.MonitorId, s => s.Sessions != null && s.Connection == MonitorConnectionState.Connected);
        }

        [IntegrationFact("QUERITHM_IT_LONG")]
        public async Task QS4_a_query_that_reads_far_more_than_in_the_baseline_is_listed_as_regressed_with_its_ratio()
        {
            var admin = (SqlConnection)await OpenForeignAsync("qs4-admin");
            var db = await QueryStoreDatabasesAsync(admin);
            const string run = "EXEC sp_executesql N'SELECT COUNT(*) AS marker_regressed FROM dbo.qsr WHERE v = @p', N'@p int', 1;";
            await ExecAsync(admin, $"USE {db}; DROP TABLE IF EXISTS dbo.qsr; CREATE TABLE dbo.qsr(id int IDENTITY PRIMARY KEY, v int NOT NULL, pad char(500) NOT NULL DEFAULT ''); INSERT dbo.qsr(v) VALUES (1);");
            for (var i = 0; i < 5; i++) await ExecAsync(admin, run);
            // Two one-minute intervals later, so the baseline's interval ends before the recent window starts.
            await Task.Delay(TimeSpan.FromSeconds(125));
            await ExecAsync(admin, "INSERT dbo.qsr(v) SELECT TOP (20000) 1 FROM sys.all_objects a CROSS JOIN sys.all_objects b;");
            for (var i = 0; i < 5; i++) await ExecAsync(admin, run);
            var provider = new SqlServerProvider();
            var session = await provider.Activity!.ProbeAsync(admin, CancellationToken.None);
            var r = await session.QueryStore!.ReadAsync(admin, new QueryStoreRequest(OddName, QueryStoreView.Regressed, "reads", 1, 10, 50), CancellationToken.None);
            var row = Assert.Single(r.Rows, x => x.Text!.Contains("marker_regressed"));
            Assert.True(row.Ratio > 10, $"ratio {row.Ratio}");
            Assert.Equal((5L, 5L), (row.Executions, row.BaselineExecutions!.Value));
            Assert.True(row.AvgReads > row.BaselineAvg);
            Assert.NotNull(row.BaselinePlanId);
            Assert.Null(row.AvgDurationMs); // the measure asked for, nothing made up for the others
        }

        [IntegrationFact]
        public async Task QS5_in_the_Azure_shape_only_the_connected_database_is_listed_and_read()
        {
            var admin = (SqlConnection)await OpenForeignAsync("qs5-admin");
            var db = await QueryStoreDatabasesAsync(admin);
            await UntilRecordedAsync(admin, db, "marker_azure", "SELECT COUNT(*) AS marker_azure FROM sys.objects WHERE type = 'U';");
            var store = new SqlServerQueryStore(new SqlServerProvider().Plans!, new SqlServerProvider().DataEdit!, azure: true, (_, _, _) => throw new InvalidOperationException("no cross-database names"));
            var list = await store.DatabasesAsync(admin, null, 50, 8_000, CancellationToken.None);
            Assert.Equal(OddName, Assert.Single(list.Databases).Name);
            var r = await store.ReadAsync(admin, new QueryStoreRequest(OddName, QueryStoreView.Top, "cpu", 60, null, 50), CancellationToken.None);
            Assert.Contains(r.Rows, x => x.Text!.StartsWith("SELECT COUNT(*) AS marker_azure ", StringComparison.Ordinal)); // not the wait's own query, which names it too
            Assert.Contains("only the connected database", (await store.ReadAsync(admin, new QueryStoreRequest("MonitorIT", QueryStoreView.Top, "cpu", 60, null, 50), CancellationToken.None)).Store.Reason);
        }
    }

    [Collection("monitor-isolated")]
    public class Postgres() : Rows(Engine.Pg)
    {
        [IntegrationFact]
        public async Task HE4_health_reads_transaction_id_age_and_slots_and_says_when_no_standby_is_connected()
        {
            await using var admin = await OpenForeignAsync("he4-admin");
            await ExecAsync(admin, "SELECT pg_drop_replication_slot(slot_name) FROM pg_replication_slots WHERE slot_name = 'it_he4'; SELECT pg_create_physical_replication_slot('it_he4', true);");
            try
            {
                var m = await StartAsync(MonitorPane.Health);
                var cards = await HealthAsync(m.MonitorId);
                Assert.DoesNotContain(cards, c => c.Level == HealthLevel.Unknown);
                var age = Assert.Single(cards, c => c.Kind == HealthKind.TransactionIdAge && c.Subject == "postgres");
                Assert.True(age.Value > 0);
                Assert.Contains("wraparound", age.Note);
                var slot = Assert.Single(cards, c => c.Kind == HealthKind.ReplicationSlot && c.Subject == "it_he4");
                Assert.NotNull(slot.Value);
                Assert.Contains("physical, not in use, WAL reserved", slot.Note);
                var standby = Assert.Single(cards, c => c.Kind == HealthKind.ReplicaLag);
                Assert.Equal((HealthLevel.Info, (double?)null), (standby.Level, standby.Value));
            }
            finally { await ExecAsync(admin, "SELECT pg_drop_replication_slot('it_he4');"); }
        }

        [IntegrationFact]
        public async Task HE5_a_role_without_pg_read_all_stats_still_gets_the_cards_it_may_read_and_is_told_what_is_hidden()
        {
            await using var admin = await OpenForeignAsync("he5-admin");
            await ExecAsync(admin, "DO $$BEGIN IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'it_he5') THEN CREATE ROLE it_he5 LOGIN PASSWORD 'It_He5_2026!'; END IF; END$$;");
            var m = await StartAsUserAsync("it_he5", "It_He5_2026!", MonitorPane.Health);
            var s = await WaitSnapshot(m.MonitorId, x => x.Health != null);
            Assert.Contains(s.Health!, c => c.Kind == HealthKind.TransactionIdAge && c.Value != null);
            Assert.Contains("pg_read_all_stats", s.Status.Single(x => x.Pane == MonitorPane.Health).Reason);
        }

        [IntegrationFact]
        public async Task QS6_query_store_is_refused_with_the_reason_on_postgresql()
        {
            var m = await StartAsync(MonitorPane.Sessions);
            await WaitSnapshot(m.MonitorId, s => s.Sessions != null);
            var ex = await Assert.ThrowsAsync<QuerithmException>(() => Host.Rpc.MonitorQueryStoreDatabases(new QueryStoreDatabasesParams { MonitorId = m.MonitorId }));
            Assert.Equal("unsupported", ex.Code);
            Assert.Contains("SQL Server feature", ex.Message);
        }
    }
}
