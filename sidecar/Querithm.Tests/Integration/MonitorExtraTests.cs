using System.Diagnostics;
using Microsoft.Data.SqlClient;
using Npgsql;
using Querithm.Contract;

namespace Querithm.Tests.Integration;

/// <summary>
/// Activity monitor cases that need a fixture of their own, opt-in with QUERITHM_IT=1 QUERITHM_IT_MONITOR_EXTRA=1 and the
/// compose profile <c>monitor-extra</c>: more than 1,000 PostgreSQL sessions (S2), a standby that falls behind, and a client and a server whose clocks and
/// time zones differ (S11). PostgreSQL's server runs on a shifted clock (<c>postgres-skewed</c>). SQL Server does not take a
/// shifted clock (it reads the time past libfaketime), so there the client is the shifted one:
/// <c>node scripts/bench/skewed-client.mjs</c> runs this class's SQL Server test in a container with its own clock.
/// SQL Server replication lag (HE6) runs on the profile's two-server availability group (mssql-ag-1 and mssql-ag-2).
/// </summary>
public class MonitorExtraTests
{
    [Collection("monitor-mssql")]
    public class SqlServer() : Clocks(Engine.Mssql)
    {
        protected override Task<(Profile, string)> TargetAsync() => Task.FromResult((Profile, ConnectionOf(Engine.Mssql)));

        [IntegrationFact("QUERITHM_IT_MONITOR_EXTRA", "QUERITHM_IT_CLIENT_SKEWED")]
        public Task S11_durations_use_the_server_clock_when_the_clients_clock_and_time_zone_differ() => DurationsAsync();
    }

    [Collection("monitor-pg")]
    public class Postgres() : Clocks(Engine.Pg)
    {
        const int ManyPort = 54332, SkewedPort = 54333, StandbyPort = 54334;

        protected override async Task<(Profile, string)> TargetAsync() => (await OpenProfileAsync(SkewedPort), ConnectionOf(Engine.Pg, SkewedPort));

        async Task<Profile> OpenProfileAsync(int port)
        {
            var p = await Host.Rpc.ProfileSave(Profile with { Id = "", Name = $"pg {port}", Port = port });
            await Host.Rpc.SessionOpen(new SessionOpenParams { ProfileId = p.Id, Secret = TestHost.PgPassword });
            return p;
        }

        [IntegrationFact("QUERITHM_IT_MONITOR_EXTRA")]
        public Task S11_durations_use_the_server_clock_when_the_servers_clock_and_time_zone_differ() => DurationsAsync();

        [IntegrationFact("QUERITHM_IT_MONITOR_EXTRA")]
        public async Task HE6_a_standby_that_stops_replaying_falls_behind_on_both_servers_and_its_alert_resolves_after_it_catches_up()
        {
            var (primary, standby) = (await OpenForeignAsync("he6-primary", pgPort: ManyPort), await OpenForeignAsync("he6-standby", pgPort: StandbyPort));
            await ExecAsync(primary, "CREATE TABLE IF NOT EXISTS monitor_he6(id int);");
            var m = await Host.Rpc.MonitorStart(new MonitorStartParams { ProfileId = (await OpenProfileAsync(ManyPort)).Id, IntervalMs = 1_000, Panes = [MonitorPane.Health] });
            static HealthCard? Lag(MonitorSnapshot x, string subject) => x.Health?.SingleOrDefault(c => c.Kind == HealthKind.ReplicaLag && c.Subject == subject);
            var ok = Lag(await WaitSnapshot(m.MonitorId, x => Lag(x, "it_standby") != null, 40_000), "it_standby")!;
            Assert.Contains("streaming, async", ok.Note);
            Assert.True(ok.Value < 5_000, $"lag {ok.Value}");
            await Host.Rpc.MonitorSetAlertRules(new MonitorAlertRulesParams { MonitorId = m.MonitorId, Rules = [new AlertRuleChange { Kind = AlertRuleKind.ReplicaLag, Enabled = true, Threshold = 5, ForSeconds = 0 }] });
            await ExecAsync(standby, "SELECT pg_wal_replay_pause();");
            try
            {
                var m2 = await Host.Rpc.MonitorStart(new MonitorStartParams { ProfileId = (await OpenProfileAsync(StandbyPort)).Id, IntervalMs = 1_000, Panes = [MonitorPane.Health] });
                for (var i = 0; i < 20; i++) { await ExecAsync(primary, $"INSERT INTO monitor_he6 VALUES ({i});"); await Task.Delay(500); }
                // The standby itself: how old its last replayed commit is.
                var own = Lag(await WaitSnapshot(m2.MonitorId, x => Lag(x, "this standby")?.Value > 5_000, 60_000), "this standby")!;
                Assert.Contains("last replayed commit", own.Note);
                // The primary: the age of what the standby has not replayed, and how much WAL that is.
                var behind = Lag(await WaitSnapshot(m.MonitorId, x => Lag(x, "it_standby")?.Value > 5_000, 60_000), "it_standby")!;
                Assert.Contains("of WAL behind", behind.Note);
                await WaitFor(AlertState.Firing);
            }
            finally { await ExecAsync(standby, "SELECT pg_wal_replay_resume();"); }
            await ExecAsync(primary, "INSERT INTO monitor_he6 VALUES (99);");
            await WaitFor(AlertState.Resolved);
            var told = Assert.Single(Host.Notifier.Of<MonitorAlertEvent>().SelectMany(e => e.Notify));
            Assert.StartsWith("Replica it_standby is ", told.Message);

            async Task WaitFor(AlertState state)
            {
                for (var i = 0; i < 1_200; i++, await Task.Delay(100)) // a health read every 30 s; resolving takes two
                    if (Host.Notifier.Of<MonitorAlertEvent>().Any(e => e.Alerts.Alerts.Any(a => a.State == state))) return;
                throw new Xunit.Sdk.XunitException($"the replication alert never became {state}");
            }
        }

        [IntegrationFact("QUERITHM_IT_MONITOR_EXTRA")]
        public async Task S2_more_than_1000_sessions_show_the_first_1000_by_priority_and_say_truncated()
        {
            var p = await OpenProfileAsync(ManyPort);
            var setup = await OpenForeignAsync("s2-setup", pgPort: ManyPort);
            await ExecAsync(setup, "CREATE TABLE IF NOT EXISTS monitor_s2(id int PRIMARY KEY, v int); INSERT INTO monitor_s2 VALUES (1,1) ON CONFLICT DO NOTHING;");
            foreach (var chunk in Enumerable.Range(0, 1_050).Select(i => i % 10).Chunk(25)) await Task.WhenAll(chunk.Select(i => OpenForeignAsync($"s2-idle{i}", pgPort: ManyPort)));
            // Opened last, so their pids are the highest: only the priority order can put them inside the first 1,000.
            var holder = await OpenForeignAsync("s2-holder", pgPort: ManyPort);
            await ExecAsync(holder, "BEGIN; UPDATE monitor_s2 SET v = v WHERE id = 1;");
            var victim = await OpenForeignAsync("s2-victim", pgPort: ManyPort);
            var done = Blocked(victim, "UPDATE monitor_s2 SET v = v WHERE id = 1");
            long V = Spid(victim), H = Spid(holder);
            var m = await Host.Rpc.MonitorStart(new MonitorStartParams { ProfileId = p.Id, IntervalMs = 1_000, Panes = [MonitorPane.Sessions] });
            var s = await WaitSnapshot(m.MonitorId, x => x.Status.Any(st => st.Pane == MonitorPane.Sessions && st.State == PaneState.Truncated)
                && x.Sessions?.Any(r => r.Key.Id == V && r.BlockedBy.Contains(H)) == true, 60_000);
            var st = s.Status.Single(x => x.Pane == MonitorPane.Sessions);
            Assert.True(st.Total > 1_050, $"total {st.Total}");
            Assert.Equal(1_000, s.Sessions!.Length);
            // The server's order: waiting for a lock, then holding one, then running, then the rest by pid.
            Assert.Equal(V, s.Sessions[0].Key.Id);
            Assert.Equal(H, s.Sessions[1].Key.Id);
            var active = s.Sessions.Skip(2).TakeWhile(r => r.Status == "active").Count();
            Assert.DoesNotContain(s.Sessions.Skip(2 + active), r => r.Status == "active");
            var rest = s.Sessions.Skip(2 + active).Select(r => r.Key.Id).ToArray();
            Assert.Equal(rest.Order(), rest);
            Assert.Contains(H, s.Blocking!.HeadBlockers);
            await ExecAsync(holder, "ROLLBACK");
            await done.WaitAsync(TimeSpan.FromSeconds(15));
        }
    }

    /// <summary>
    /// SQL Server replication lag, repeatable (it was read once by hand, 2026-12-15): the compose profile's two SQL Servers
    /// (<c>mssql-ag-1</c> on 14341, <c>mssql-ag-2</c> on 14342) are joined at start to a <c>CLUSTER_TYPE = NONE</c>
    /// availability group <c>qag</c> (database <c>qag_db</c>, asynchronous commit) by
    /// <c>scripts/bench/docker/mssql-ag/secondary.sh</c>. The primary's Health pane lists the secondary's copy; once its data
    /// movement is suspended the copy is critical (a suspended copy still reports 0 s behind, so the value is dropped:
    /// <c>SqlServerHealth.Replica</c>), the replication alert fires, and it resolves after the copy resumes.
    /// </summary>
    [Collection("monitor-mssql")]
    public sealed class SqlServerAvailabilityGroup : IAsyncLifetime
    {
        const int PrimaryPort = 14341, SecondaryPort = 14342;
        const string Copy = "mssql-ag-2 / qag_db";
        readonly TestHost _host = new();

        public Task InitializeAsync() => Task.CompletedTask;
        public async Task DisposeAsync() => await _host.DisposeAsync();

        static async Task ExecAsync(int port, string sql, string database = "master")
        {
            await using var c = new SqlConnection($"Server={TestHost.MssqlHost},{port};Database={database};User ID=sa;Password={TestHost.MssqlPassword};TrustServerCertificate=True;Encrypt=Optional;Pooling=false;ConnectRetryCount=0;Application Name=it-he6-ag");
            await c.OpenAsync();
            await using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            cmd.CommandTimeout = 60;
            await cmd.ExecuteNonQueryAsync();
        }

        static HealthCard? Lag(MonitorSnapshot s) => s.Health?.SingleOrDefault(c => c.Kind == HealthKind.ReplicaLag && c.Subject == Copy);

        async Task<MonitorSnapshot> WaitSnapshot(string monitorId, Func<MonitorSnapshot, bool> until, int timeoutMs)
        {
            var sw = Stopwatch.StartNew();
            var limit = TestTime.Ms(timeoutMs);
            while (sw.ElapsedMilliseconds < limit)
            {
                if (_host.Notifier.Of<MonitorSnapshot>().LastOrDefault(s => s.MonitorId == monitorId && until(s)) is { } hit) return hit;
                await Task.Delay(100);
            }
            var last = _host.Notifier.Of<MonitorSnapshot>().LastOrDefault(s => s.MonitorId == monitorId && s.Health != null);
            throw new Xunit.Sdk.XunitException($"no matching snapshot in {limit} ms; last health: "
                + string.Join(" | ", last?.Health?.Select(h => $"{h.Kind} '{h.Subject}' {h.Level} {h.Value} {h.Note}") ?? []));
        }

        [IntegrationFact("QUERITHM_IT_MONITOR_EXTRA")]
        public async Task HE6_a_secondary_whose_data_movement_is_suspended_is_critical_and_its_alert_resolves_after_it_resumes()
        {
            var p = await _host.Rpc.ProfileSave(new Profile
            {
                Id = "", Name = "AG primary", Engine = Engine.Mssql, Host = TestHost.MssqlHost, Port = PrimaryPort, Auth = AuthKind.Sql, Username = "sa",
                Environment = EnvironmentKind.Dev, TlsMode = TlsMode.Mandatory, TrustCert = true, DatabaseDefault = "qag_db",
            });
            await _host.Rpc.SessionOpen(new SessionOpenParams { ProfileId = p.Id, Secret = TestHost.MssqlPassword });
            await ExecAsync(PrimaryPort, "IF OBJECT_ID('dbo.monitor_he6') IS NULL CREATE TABLE dbo.monitor_he6(id int);", "qag_db");
            var m = await _host.Rpc.MonitorStart(new MonitorStartParams { ProfileId = p.Id, IntervalMs = 1_000, Panes = [MonitorPane.Health] });
            // Health is read at the start and every 30 s.
            var healthy = Lag(await WaitSnapshot(m.MonitorId, x => Lag(x) is { } c && c.Level != HealthLevel.Critical, 60_000))!;
            Assert.DoesNotContain("suspended", healthy.Note);
            await _host.Rpc.MonitorSetAlertRules(new MonitorAlertRulesParams { MonitorId = m.MonitorId, Rules = [new AlertRuleChange { Kind = AlertRuleKind.ReplicaLag, Enabled = true, Threshold = 5, ForSeconds = 0 }] });
            await ExecAsync(SecondaryPort, "ALTER DATABASE qag_db SET HADR SUSPEND;");
            try
            {
                for (var i = 0; i < 10; i++) await ExecAsync(PrimaryPort, $"INSERT INTO dbo.monitor_he6 VALUES ({i});", "qag_db");
                var broken = Lag(await WaitSnapshot(m.MonitorId, x => Lag(x)?.Level == HealthLevel.Critical, 90_000))!;
                Assert.Null(broken.Value); // a stopped copy's "0 s behind" is not shown as a lag
                await WaitFor(AlertState.Firing);
            }
            finally { await ExecAsync(SecondaryPort, "ALTER DATABASE qag_db SET HADR RESUME;"); }
            // secondary_lag_seconds of a resumed copy can keep counting (5, 8 s seen) until the primary commits again, so an idle
            // primary may hold the alert over its 5 s threshold: keep committing, as a server in use does.
            await WaitFor(AlertState.Resolved, () => ExecAsync(PrimaryPort, "INSERT INTO dbo.monitor_he6 VALUES (0);", "qag_db"));
            var told = Assert.Single(_host.Notifier.Of<MonitorAlertEvent>().SelectMany(e => e.Notify));
            Assert.Contains("mssql-ag-2", told.Message);

            async Task WaitFor(AlertState state, Func<Task>? meanwhile = null)
            {
                var limit = TestTime.Of(TimeSpan.FromSeconds(150)); // a health read every 30 s; resolving takes two
                var sw = Stopwatch.StartNew();
                while (sw.Elapsed < limit)
                {
                    if (_host.Notifier.Of<MonitorAlertEvent>().Any(e => e.Alerts.Alerts.Any(a => a.State == state))) return;
                    if (meanwhile != null) await meanwhile();
                    await Task.Delay(meanwhile == null ? 100 : 1_000);
                }
                throw new Xunit.Sdk.XunitException($"the replication alert never became {state} within {limit.TotalSeconds:0} s");
            }
        }
    }

    public abstract class Clocks(Engine engine) : MonitorIntegrationTests.Fixture(engine)
    {
        protected abstract Task<(Profile, string ConnectionString)> TargetAsync();

        protected static string ConnectionOf(Engine e, int port = 0) => e == Engine.Mssql
            ? $"Server={TestHost.MssqlHost},{TestHost.MssqlPort};Database=MonitorIT;User ID=sa;Password={TestHost.MssqlPassword};TrustServerCertificate=True;Encrypt=Optional;Pooling=false;ConnectRetryCount=0;Application Name="
            : $"Host=127.0.0.1;Port={port};Database=postgres;Username=postgres;Password={TestHost.PgPassword};Pooling=false;Application Name=";

        protected async Task DurationsAsync()
        {
            var (profile, cs) = await TargetAsync();
            async Task<System.Data.Common.DbConnection> Open(string app)
            {
                System.Data.Common.DbConnection c = Ms ? new SqlConnection(cs + app) : new NpgsqlConnection(cs + app);
                await c.OpenAsync();
                Foreign.Add(c);
                return c;
            }
            var holder = await Open("s11-holder");
            // The premise: without it every check below would pass on one clock and prove nothing.
            var server = Convert.ToInt64(await ScalarAsync(holder, Ms
                ? "SELECT DATEDIFF_BIG(millisecond, CAST('1970-01-01T00:00:00+00:00' AS datetimeoffset), SYSDATETIMEOFFSET())" : "SELECT (extract(epoch FROM clock_timestamp()) * 1000)::bigint"));
            var skew = TimeSpan.FromMilliseconds(Math.Abs(server - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
            Assert.True(skew > TimeSpan.FromHours(1), $"the client's and the server's clocks are only {skew} apart: this test needs its shifted fixture");

            await ExecAsync(holder, Ms ? "IF OBJECT_ID('dbo.monitor_s11') IS NULL CREATE TABLE dbo.monitor_s11(id int PRIMARY KEY, v int); IF NOT EXISTS (SELECT 1 FROM dbo.monitor_s11) INSERT dbo.monitor_s11 VALUES (1,1);"
                : "CREATE TABLE IF NOT EXISTS monitor_s11(id int PRIMARY KEY, v int); INSERT INTO monitor_s11 VALUES (1,1) ON CONFLICT DO NOTHING;");
            var table = Ms ? "dbo.monitor_s11" : "monitor_s11";
            var m = await Host.Rpc.MonitorStart(new MonitorStartParams { ProfileId = profile.Id, IntervalMs = 1_000 });
            await Host.Rpc.MonitorSetAlertRules(new MonitorAlertRulesParams { MonitorId = m.MonitorId, Rules = [new AlertRuleChange { Kind = AlertRuleKind.BlockedSession, Enabled = true, Threshold = 8, ForSeconds = 0 }] });
            var sw = Stopwatch.StartNew(); // monotonic: true elapsed time on either clock
            await ExecAsync(holder, $"{(Ms ? "BEGIN TRAN" : "BEGIN")}; UPDATE {table} SET v = v WHERE id = 1;");
            var idleFrom = sw.ElapsedMilliseconds;
            var victim = await Open("s11-victim");
            var waitFrom = sw.ElapsedMilliseconds;
            var done = Blocked(victim, $"UPDATE {table} SET v = v WHERE id = 1");
            long V = Spid(victim), H = Spid(holder);
            MonitorSnapshot? s = null;
            long seen = 0;
            while (s == null && sw.ElapsedMilliseconds < 60_000)
            {
                await Task.Delay(50);
                seen = sw.ElapsedMilliseconds;
                if (seen - waitFrom < 10_000) continue;
                var last = Host.Notifier.Of<MonitorSnapshot>().LastOrDefault(x => x.MonitorId == m.MonitorId && x.Sessions != null);
                if (last?.Sessions!.Any(r => r.Key.Id == V && r.WaitMs != null) == true) s = last;
            }
            Assert.NotNull(s);
            var (v, h) = (s.Sessions!.Single(r => r.Key.Id == V), s.Sessions!.Single(r => r.Key.Id == H));
            // A snapshot is at most one interval and a slow tick old; a duration taken from both clocks would be hours off or negative.
            void Near(string what, long? ms, long since) => Assert.True(ms is { } x && x > seen - since - 5_000 && x < seen - since + 1_000, $"{what}: {ms} ms, expected about {seen - since} (skew {skew})");
            Near("wait", v.WaitMs, waitFrom);
            Near("statement", v.ElapsedMs, waitFrom);
            Near("transaction", h.TxElapsedMs, idleFrom);
            Near("idle", h.StateChangeMs, idleFrom);
            var alert = Assert.Single(Host.Notifier.Of<MonitorAlertEvent>().SelectMany(e => e.Notify));
            Assert.Matches(@"for (8|9|10|11) s \(1 blocked session\)", alert.Message);
            // Every duration of every tick: none negative, none hours long.
            foreach (var r in Host.Notifier.Of<MonitorSnapshot>().Where(x => x.MonitorId == m.MonitorId).SelectMany(x => x.Sessions ?? []).Where(r => r.Key.Id == V || r.Key.Id == H))
                foreach (var d in new[] { r.WaitMs, r.ElapsedMs, r.TxElapsedMs, r.StateChangeMs }) Assert.True(d is null or >= 0 and < 120_000, $"session {r.Key.Id}: {d} ms");
            await ExecAsync(holder, "ROLLBACK");
            await done.WaitAsync(TimeSpan.FromSeconds(15));
        }
    }
}
