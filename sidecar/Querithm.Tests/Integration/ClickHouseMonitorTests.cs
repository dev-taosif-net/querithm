using System.Security.Cryptography;
using ClickHouse.Driver;
using ClickHouse.Driver.ADO;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Providers.ClickHouse;

namespace Querithm.Tests.Integration;

/// <summary>
/// Phase D5 activity monitor against the ClickHouse 26.8 fixture (QUERITHM_IT=1): a running query on another connection is a
/// row named by its query id; Cancel stops it with one KILL QUERY that re-checks its identity on the server and refuses a
/// query that reused the id; top queries from system.query_log; overview metrics; a read-only (readonly = 1) user with SELECT
/// on the system tables runs every read and is refused another user's cancel by the server; a user without those grants gets
/// the reason. Unique query ids and user names: other runs share the fixture.
/// </summary>
[Collection("clickhouse")]
public sealed class ClickHouseMonitorTests
{
    static string Unique(string prefix) => $"{prefix}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant()}";

    /// <summary>A long, low-CPU query (40 × 0.5 s) under the given id on a driver connection of the test's own.</summary>
    static Task<Exception?> LongQueryAsync(string queryId, string user = TestClickHouse.Admin, string? password = null) => Task.Run<Exception?>(async () =>
    {
        try
        {
            await using var c = new ClickHouseConnection($"Host={TestClickHouse.Address};Port={TestClickHouse.HttpPort};Protocol=http;Username={user};Password={password ?? TestClickHouse.Password(user)};Database={TestClickHouse.Database}");
            await using var cmd = (ClickHouseCommand)c.CreateCommand();
            cmd.CommandText = "SELECT sum(sleepEachRow(0.5)) FROM numbers(40) SETTINGS max_block_size = 1";
            cmd.QueryId = queryId;
            await cmd.ExecuteScalarAsync();
            return null;
        }
        catch (Exception ex) { return ex; }
    });

    static async Task<long> RunningAsync(string queryId) =>
        Convert.ToInt64(await TestClickHouse.ScalarAsync($"SELECT count() FROM system.processes WHERE query_id = '{queryId}'"));

    static async Task WaitRunningAsync(string queryId)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (await RunningAsync(queryId) == 0)
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"{queryId} never ran");
            await Task.Delay(100);
        }
    }

    static Task<MonitorSnapshot> SnapshotAsync(TestClickHouse.Host h, string monitorId, Func<MonitorSnapshot, bool> until, int timeoutMs = 30_000) =>
        ClickHouseActivityTests.WaitSnapshotAsync(h, monitorId, until, timeoutMs);

    static async Task<(TestClickHouse.Host H, string ProfileId)> HostAsync(Profile profile, string? secret = null)
    {
        var h = new TestClickHouse.Host();
        var p = await h.Rpc.ProfileSave(profile);
        await h.Rpc.SessionOpen(new SessionOpenParams { ProfileId = p.Id, Secret = secret ?? TestClickHouse.Password(profile.Username ?? TestClickHouse.Admin) });
        return (h, p.Id);
    }

    /// <summary>
    /// The fixture's container is paused (it accepts nothing and refuses nothing: requests time out) or stopped (refused): the
    /// monitor says it is disconnected and the connection-lost rule fires; once the server is back it reconnects and the alert
    /// resolves. Opt-in: other runs share the container.
    /// </summary>
    [IntegrationTheory("QUERITHM_IT_DISRUPTIVE")]
    [InlineData("pause", "unpause")]
    [InlineData("stop", "start")]
    public async Task A_server_that_goes_silent_or_away_is_a_lost_connection_and_its_alert_resolves_when_it_is_back(string down, string up)
    {
        static void Docker(string verb)
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("docker", $"{verb} querithm-fixture-clickhouse-1") { RedirectStandardOutput = true, RedirectStandardError = true })!;
            Assert.True(p.WaitForExit(60_000) && p.ExitCode == 0, $"docker {verb} failed");
        }
        var (h, profileId) = await HostAsync(TestClickHouse.Http());
        await using var owned = h;
        var m = await h.Rpc.MonitorStart(new MonitorStartParams { ProfileId = profileId, IntervalMs = 1_000 });
        await h.Rpc.MonitorSetAlertRules(new MonitorAlertRulesParams { MonitorId = m.MonitorId, Rules = [new AlertRuleChange { Kind = AlertRuleKind.ConnectionLost, Enabled = true, ForSeconds = 10 }] });
        await SnapshotAsync(h, m.MonitorId, s => s.Sessions != null);
        async Task AlertAsync(AlertState state, int seconds)
        {
            for (var i = 0; i < seconds * 10; i++, await Task.Delay(100))
                if (h.Services.Monitors.Alerts(m.MonitorId).Alerts.FirstOrDefault()?.State == state) return;
            throw new Xunit.Sdk.XunitException($"no {state} alert after {seconds} s; the monitor is {h.Services.Monitors.Get(m.MonitorId).Connection}");
        }
        Docker(down);
        try
        {
            await AlertAsync(AlertState.Firing, 90);
            Assert.NotEqual(MonitorConnectionState.Connected, h.Services.Monitors.Get(m.MonitorId).Connection);
        }
        finally { Docker(up); }
        await AlertAsync(AlertState.Resolved, 150);
        Assert.Equal(MonitorConnectionState.Connected, h.Services.Monitors.Get(m.MonitorId).Connection);
    }

    [IntegrationFact]
    public async Task A_running_query_is_a_row_named_by_its_query_id_and_cancel_stops_it_on_the_server()
    {
        var (h, profileId) = await HostAsync(TestClickHouse.Http());
        await using var owned = h;
        var qid = Unique("qmon-it-run");
        var run = LongQueryAsync(qid);
        await WaitRunningAsync(qid);
        var m = await h.Rpc.MonitorStart(new MonitorStartParams { ProfileId = profileId, IntervalMs = 1_000, Panes = [MonitorPane.Sessions, MonitorPane.Metrics, MonitorPane.Locks, MonitorPane.Waits, MonitorPane.Deadlocks] });
        Assert.Equal(Engine.ClickHouse, m.Engine);
        var snap = await SnapshotAsync(h, m.MonitorId, s => s.Sessions?.Any(r => r.Key.Instance.EndsWith(":" + qid, StringComparison.Ordinal)) == true);
        var row = snap.Sessions!.Single(r => r.Key.Instance.EndsWith(":" + qid, StringComparison.Ordinal));
        Assert.Equal((TestClickHouse.Admin, TestClickHouse.Database, "running", "Select"), (row.Login, row.Database, row.Status, row.Command));
        Assert.True(row.ElapsedMs > 0);
        Assert.NotNull(row.TextId);
        Assert.NotNull(row.Host);
        Assert.True(row.IsUserSession);
        Assert.NotNull(row.GrantedMemoryKb);
        var caps = h.Notifier.Of<MonitorSnapshot>().Last(s => s.MonitorId == m.MonitorId && s.Capabilities != null).Capabilities!;
        Assert.True(caps.CanCancelRequest);
        Assert.False(caps.CanTerminate);
        foreach (var pane in new[] { MonitorPane.Locks, MonitorPane.Waits, MonitorPane.Deadlocks })
            await SnapshotAsync(h, m.MonitorId, s => s.Status.Any(x => x.Pane == pane && x.State == PaneState.Degraded && !string.IsNullOrEmpty(x.Reason)));
        // "Why is it slow?" counts what ClickHouse reports, rows read, never "reads" (a session's I/O count elsewhere).
        var diagnosis = await h.Rpc.MonitorDiagnose(new MonitorSessionParams { MonitorId = m.MonitorId, Key = row.Key });
        Assert.Contains(diagnosis.Evidence, e => e.EndsWith(" rows read", StringComparison.Ordinal));
        Assert.DoesNotContain(diagnosis.Evidence, e => e.EndsWith(" reads", StringComparison.Ordinal));

        // Terminate: refused with the reason, nothing sent; the query runs on.
        var term = await h.Rpc.MonitorKill(new MonitorKillParams { MonitorId = m.MonitorId, Target = row.Key, Mode = KillMode.TerminateSession, ConfirmedKill = true, ConfirmedLongRollback = true });
        Assert.Equal(KillOutcome.Refused, term.Outcome);
        Assert.Equal(1, await RunningAsync(qid));
        // Another start under the same id is not the query the dialog showed: refused before anything is sent.
        var wrong = row.Key with { Instance = $"{long.Parse(row.Key.Instance.Split(':')[0]) - 60_000}:{qid}" };
        Assert.Equal(KillOutcome.Refused, (await h.Rpc.MonitorKill(new MonitorKillParams { MonitorId = m.MonitorId, Target = wrong, Mode = KillMode.CancelRequest, ConfirmedKill = true })).Outcome);
        Assert.Equal(1, await RunningAsync(qid));

        var done = await h.Rpc.MonitorKill(new MonitorKillParams { MonitorId = m.MonitorId, Target = row.Key, Mode = KillMode.CancelRequest, ConfirmedKill = true });
        Assert.True(done.Outcome == KillOutcome.Done, done.Message);
        var error = await run.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(394, Assert.IsType<ClickHouseServerException>(error).ErrorCode); // QUERY_WAS_CANCELLED
        await SnapshotAsync(h, m.MonitorId, s => s.Sessions != null && s.Sessions.All(r => r.Key != row.Key));

        var metrics = await SnapshotAsync(h, m.MonitorId, s => s.Metrics?.Values.Any(v => v.Key == "queries" && v.Value != null) == true);
        Assert.Contains(metrics.Metrics!.Values, v => v.Key == "activeConnections" && v.Value >= 0);
        Assert.Contains(metrics.Metrics.Values, v => v.Key == "memory" && v.Value > 0 && v.Unit == "bytes");
        Assert.Contains(metrics.Metrics.Values, v => v.Key == "userConnections" && v.Value >= 1);
        await h.Rpc.MonitorStop(new MonitorRef { MonitorId = m.MonitorId });
    }

    [IntegrationFact]
    public async Task The_cancel_re_checks_the_identity_on_the_server_and_leaves_a_later_query_under_the_same_id_running()
    {
        var provider = new ClickHouseProvider();
        var activity = (ClickHouseActivity)provider.Activity!;
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await using var conn = await provider.OpenAsync(TestClickHouse.Http(), TestClickHouse.Password(), null, null, bound.Token);
        var session = await activity.ProbeAsync(conn, bound.Token);
        Assert.Null(session.StartRefusal);
        Assert.Matches("^[0-9]+:querithm-monitor-[0-9a-f]{32}$", session.Self.Instance); // the probe read's own query id, as the server reported it

        var qid = Unique("qmon-it-reuse");
        var first = LongQueryAsync(qid);
        await WaitRunningAsync(qid);
        var tick = await session.TickAsync(conn, new TickRequest(true, false, false, false, 1000), bound.Token);
        var seen = tick.Sessions!.Value!.Single(r => r.Key.Instance.EndsWith(":" + qid, StringComparison.Ordinal));
        Assert.DoesNotContain(tick.Sessions.Value!, r => r.Key == session.Self);

        // The query the monitor saw ends; another starts under the same id (a later start, another client port).
        await TestClickHouse.ExecAsync($"KILL QUERY WHERE query_id = '{qid}' SYNC");
        await first.WaitAsync(TimeSpan.FromSeconds(15));
        await Task.Delay(1_100); // a later start than the tolerance allows, whatever the clocks
        var second = LongQueryAsync(qid);
        await WaitRunningAsync(qid);
        var stale = await session.CancelRequestAsync(conn, seen.Key, null, bound.Token);
        Assert.Equal(KillOutcome.Gone, stale.Outcome);
        Assert.Contains("another query", stale.Message);
        Assert.Equal(1, await RunningAsync(qid)); // the later query was not touched

        // Read again: the later query is a new key, and that one is cancelled.
        var again = (await session.TickAsync(conn, new TickRequest(true, false, false, false, 1000), bound.Token)).Sessions!.Value!
            .Single(r => r.Key.Instance.EndsWith(":" + qid, StringComparison.Ordinal));
        Assert.NotEqual(seen.Key, again.Key);
        var done = await session.CancelRequestAsync(conn, again.Key, null, bound.Token);
        Assert.Equal(KillOutcome.Done, done.Outcome);
        Assert.Equal(394, Assert.IsType<ClickHouseServerException>(await second.WaitAsync(TimeSpan.FromSeconds(15))).ErrorCode);
        var gone = await session.CancelRequestAsync(conn, again.Key, null, bound.Token);
        Assert.Equal(KillOutcome.Gone, gone.Outcome);
    }

    [IntegrationFact]
    public async Task Top_queries_come_from_the_query_log_grouped_by_normalized_hash()
    {
        var (h, profileId) = await HostAsync(TestClickHouse.Http());
        await using var owned = h;
        var marker = Unique("qmon_top").Replace('-', '_');
        var m = await h.Rpc.MonitorStart(new MonitorStartParams { ProfileId = profileId, IntervalMs = 1_000, Panes = [MonitorPane.TopQueries] });
        // The first read is the baseline; what finishes after it is counted.
        await SnapshotAsync(h, m.MonitorId, s => s.Status.Any(x => x.Pane == MonitorPane.TopQueries && x.State is PaneState.Collecting or PaneState.Ok));
        await Task.Delay(1_500);
        for (var i = 0; i < 3; i++) await TestClickHouse.ScalarAsync($"SELECT count() AS {marker} FROM numbers({10 + i})");
        await TestClickHouse.ExecAsync("SYSTEM FLUSH LOGS");
        await h.Rpc.MonitorSetTopQueries(new MonitorTopQueriesParams { MonitorId = m.MonitorId, OrderBy = "executions", SinceStart = true });
        var snap = await SnapshotAsync(h, m.MonitorId, s => s.TopQueries?.Any(q => q.TextId != null && TextOf(h, m.MonitorId, q.TextId!)?.Contains(marker, StringComparison.Ordinal) == true && q.ExecDelta >= 3) == true, 60_000);
        var top = snap.TopQueries!.First(q => TextOf(h, m.MonitorId, q.TextId!)?.Contains(marker, StringComparison.Ordinal) == true);
        Assert.True(ulong.TryParse(top.QueryHash, out _)); // the normalized query hash
        Assert.Equal(TestClickHouse.Database, top.Database);
        Assert.True(top.RowsDelta >= 3);
        await h.Rpc.MonitorStop(new MonitorRef { MonitorId = m.MonitorId });
    }

    static string? TextOf(TestClickHouse.Host h, string monitorId, string textId) =>
        h.Notifier.Of<MonitorSnapshot>().Where(s => s.MonitorId == monitorId && s.Texts != null).Select(s => s.Texts!.GetValueOrDefault(textId)).LastOrDefault(t => t != null);

    [IntegrationFact]
    public async Task A_read_only_user_with_the_grants_reads_every_pane_and_the_server_refuses_it_another_users_cancel()
    {
        var user = Unique("qmon_ro").Replace('-', '_');
        var password = "Qm" + Convert.ToHexString(RandomNumberGenerator.GetBytes(12));
        await TestClickHouse.ExecAsync($"CREATE USER {user} IDENTIFIED WITH sha256_password BY '{password}' SETTINGS readonly = 1");
        try
        {
            foreach (var table in new[] { "processes", "metrics", "events", "query_log" }) await TestClickHouse.ExecAsync($"GRANT SELECT ON system.{table} TO {user}");
            await TestClickHouse.ExecAsync($"GRANT SELECT ON {TestClickHouse.Database}.* TO {user}");
            var (h, profileId) = await HostAsync(TestClickHouse.Http(user), password);
            await using var owned = h;
            var qid = Unique("qmon-it-other");
            var run = LongQueryAsync(qid);
            await WaitRunningAsync(qid);
            var m = await h.Rpc.MonitorStart(new MonitorStartParams { ProfileId = profileId, IntervalMs = 1_000, Panes = [MonitorPane.Sessions, MonitorPane.Metrics, MonitorPane.TopQueries] });
            var snap = await SnapshotAsync(h, m.MonitorId, s => s.Sessions?.Any(r => r.Key.Instance.EndsWith(":" + qid, StringComparison.Ordinal)) == true);
            await SnapshotAsync(h, m.MonitorId, s => s.Metrics?.Values.Any(v => v.Key == "activeConnections" && v.Value != null) == true);
            await SnapshotAsync(h, m.MonitorId, s => s.Status.Any(x => x.Pane == MonitorPane.TopQueries && x.State is PaneState.Collecting or PaneState.Ok));
            var row = snap.Sessions!.Single(r => r.Key.Instance.EndsWith(":" + qid, StringComparison.Ordinal));
            var refused = await h.Rpc.MonitorKill(new MonitorKillParams { MonitorId = m.MonitorId, Target = row.Key, Mode = KillMode.CancelRequest, ConfirmedKill = true });
            Assert.Equal((KillOutcome.Refused, "denied"), (refused.Outcome, refused.Code));
            Assert.Contains("attempts to kill query", refused.Message);
            Assert.Equal(1, await RunningAsync(qid));
            await h.Rpc.MonitorStop(new MonitorRef { MonitorId = m.MonitorId });
            await TestClickHouse.ExecAsync($"KILL QUERY WHERE query_id = '{qid}' SYNC");
            await run.WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally { await TestClickHouse.ExecAsync($"DROP USER IF EXISTS {user}"); }
    }

    [IntegrationFact]
    public async Task A_user_without_the_system_table_grants_is_told_which_grants_the_monitor_needs()
    {
        // querithm_ro: readonly = 1 with SELECT on the test database only.
        var (h, profileId) = await HostAsync(TestClickHouse.Http(TestClickHouse.ReadOnly));
        await using var owned = h;
        var m = await h.Rpc.MonitorStart(new MonitorStartParams { ProfileId = profileId, IntervalMs = 1_000 });
        var deadline = DateTime.UtcNow.AddSeconds(30);
        MonitorStoppedEvent? stopped = null;
        while (stopped == null && DateTime.UtcNow < deadline)
        {
            stopped = h.Notifier.Of<MonitorStoppedEvent>().FirstOrDefault(s => s.MonitorId == m.MonitorId);
            await Task.Delay(100);
        }
        Assert.NotNull(stopped);
        Assert.Contains("SELECT ON system.processes", stopped!.Reason);
        Assert.Contains("SELECT ON system.query_log", stopped.Reason);
    }
}
