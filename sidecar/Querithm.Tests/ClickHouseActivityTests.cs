using System.Collections.Concurrent;
using System.Diagnostics;
using System.Data.Common;
using ClickHouse.Driver;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core.Monitoring;
using Querithm.Providers.ClickHouse;
using Querithm.Tests.Fakes;
using static Querithm.Providers.ClickHouse.ClickHouseActivity;
using F = Querithm.Tests.Fakes.FakeClickHouseServer;

namespace Querithm.Tests;

/// <summary>
/// Phase D5: the ClickHouse activity monitor without a server — key and instance rules, capabilities and their reasons,
/// the mapping of system.processes rows, the overview counters, KILL QUERY's outcome — and against
/// <see cref="FakeClickHouseServer"/>: the cancel's SQL and bound parameters, refusals, degraded and error panes, a tick
/// that is cancelled or whose connection drops. The real server is covered by Integration/ClickHouseMonitorTests.
/// </summary>
public class ClickHouseActivityTests
{
    static readonly ClickHouseActivity Activity = new();

    /// <summary>Every await of a test is bounded: a hang fails the test instead of the run.</summary>
    readonly CancellationTokenSource _bound = new(TimeSpan.FromSeconds(60));
    CancellationToken Ct => _bound.Token;

    // ---- identity, instance, statement start ----

    [Fact]
    public void An_instance_is_the_start_and_a_nameable_query_id_within_64_characters()
    {
        Assert.True(Activity.IsValidInstance("1796756915216:querithm-0123456789abcdef0123456789abcdef"));
        Assert.True(Activity.IsValidInstance("1796756915216:6185f77b-8533-49b8-8641-71b9e730f0f1"));
        Assert.True(Activity.IsValidInstance("0:q"));
        foreach (var bad in new[]
                 {
                     "", ":q", "1796756915216:", "1796756915216", "17967569152a6:q", "-1:q", "1796756915216:has space", "1796756915216:tab\tq",
                     "1796756915216:ü", "1234567890123456:q", "1796756915216:" + new string('q', 51),
                 })
            Assert.False(Activity.IsValidInstance(bad), bad);
        Assert.True(Activity.IsValidInstance("1796756915216:" + new string('q', 50)));
        // ClickHouse rows carry no statement start: anything sent as one is refused at the RPC boundary.
        Assert.False(Activity.IsValidStatementStart("1796756915216"));
    }

    [Fact]
    public void The_id_is_a_stable_positive_31_bit_number_and_a_query_id_too_long_to_name_has_no_instance()
    {
        var a = KeyOf("querithm-abc", 1_000);
        Assert.Equal(a, KeyOf("querithm-abc", 1_000));
        Assert.InRange(a.Id, 1, int.MaxValue);
        Assert.Equal("1000:querithm-abc", a.Instance);
        Assert.NotEqual(a.Id, KeyOf("querithm-abd", 1_000).Id);
        Assert.NotEqual(a, KeyOf("querithm-abc", 2_000)); // a later query under the same id is another key
        var tooLong = KeyOf(new string('x', MaxQueryIdLength + 1), 1_000);
        Assert.Equal("", tooLong.Instance);
        Assert.InRange(tooLong.Id, 1, int.MaxValue);
        Assert.Equal("", KeyOf("with space", 1_000).Instance);
        // The JS number the webview holds is exact (the kill sends the key back).
        Assert.True(Enumerable.Range(0, 500).All(i => KeyOf($"q-{i}", 1).Id <= (1L << 53)));
    }

    [Fact]
    public void Sign_in_failures_stop_the_monitor_instead_of_retrying_and_other_errors_do_not()
    {
        foreach (var code in new[] { 192, 193, 194, 516 })
        {
            Assert.True(Activity.CredentialsRejected(new ClickHouseServerException($"Code: {code}.", "q", code)), code.ToString());
            Assert.True(Activity.CredentialsRejected(new HttpRequestException("x", new ClickHouseServerException($"Code: {code}.", "q", code))));
        }
        Assert.False(Activity.CredentialsRejected(new ClickHouseServerException("Code: 497.", "q", 497)));
        Assert.False(Activity.CredentialsRejected(new IOException("reset")));
    }

    [Fact]
    public void No_wait_is_ever_categorised_and_the_rules_table_knows_clickhouse()
    {
        Assert.Equal("Other", Activity.WaitCategory("anything"));
        Assert.False(Activity.IsBenignWait("idle"));
        var rules = MonitorRules.For(Engine.ClickHouse);
        Assert.False(rules.CancelNeedsStatementStart);
        Assert.False(rules.RemembersTerminated);
        Assert.False("Lock:x".StartsWith(rules.LockWaitPrefix, StringComparison.Ordinal));
        Assert.Equal("SELECT 1", Activity.MonitorSessionSetupSql); // no SET: a readonly = 1 user may change no setting
    }

    [Fact]
    public void The_provider_offers_the_monitor()
    {
        var provider = new ClickHouseProvider();
        Assert.IsType<ClickHouseActivity>(provider.Activity);
        Assert.Null(provider.FeatureRefusal(Feature.Monitor));
    }

    // ---- capabilities ----

    static Probe P(Access processes = Access.Yes, Access metrics = Access.Yes, Access events = Access.Yes, Access queryLog = Access.Yes, bool logQueries = true) =>
        new("26.8.58.3", "mon", processes, metrics, events, queryLog, logQueries, 1_796_756_853);

    static PaneCapability Pane(MonitorCapabilities c, MonitorPane p) => c.Panes.Single(x => x.Pane == p);

    [Fact]
    public void Every_pane_clickhouse_has_no_data_for_is_degraded_with_the_reason_and_terminate_is_refused()
    {
        var c = Capabilities(P());
        Assert.Equal("ClickHouse 26.8.58.3", c.ServerVersion);
        Assert.Equal("mon", c.Login);
        Assert.True(Pane(c, MonitorPane.Sessions).Available);
        Assert.True(Pane(c, MonitorPane.Metrics).Available);
        Assert.True(Pane(c, MonitorPane.TopQueries).Available);
        foreach (var (pane, reason) in new[] { (MonitorPane.Locks, LocksReason), (MonitorPane.Waits, WaitsReason), (MonitorPane.Io, IoReason), (MonitorPane.Deadlocks, DeadlocksReason) })
        {
            Assert.False(Pane(c, pane).Available, pane.ToString());
            Assert.Equal(reason, Pane(c, pane).Reason);
        }
        Assert.True(c.CanCancelRequest);
        Assert.False(c.CanTerminate);
        Assert.Contains("no session to end", c.TerminateReason);
        Assert.Null(StartRefusal(P()));
    }

    [Fact]
    public void A_table_this_user_may_not_read_degrades_its_pane_with_the_grant_it_needs()
    {
        var c = Capabilities(P(processes: Access.Denied));
        Assert.False(Pane(c, MonitorPane.Sessions).Available);
        Assert.Contains("SELECT ON system.processes", Pane(c, MonitorPane.Sessions).Reason);
        Assert.False(c.CanCancelRequest);
        Assert.Contains("SELECT ON system.processes", c.CancelReason);
        Assert.Contains("SELECT ON system.events", Pane(Capabilities(P(events: Access.Denied)), MonitorPane.Metrics).Reason);
        Assert.False(Pane(Capabilities(P(metrics: Access.Denied, events: Access.Denied)), MonitorPane.Metrics).Available);
        Assert.Contains("SELECT ON system.query_log", Pane(Capabilities(P(queryLog: Access.Denied)), MonitorPane.TopQueries).Reason);
        Assert.Equal(QueryLogMissing, Pane(Capabilities(P(queryLog: Access.Missing)), MonitorPane.TopQueries).Reason);
        // log_queries is the monitor user's own setting: other users' queries are still logged, so the pane stays, with a note.
        var off = Pane(Capabilities(P(logQueries: false)), MonitorPane.TopQueries);
        Assert.True(off.Available);
        Assert.Equal(LogQueriesOff, off.Reason);
        Assert.True(TopQueriesReady(P(logQueries: false)));
        Assert.True(TopQueriesReady(P(queryLog: Access.Missing))); // the server creates the log at its first flush: read again
        Assert.False(TopQueriesReady(P(queryLog: Access.Denied)));
        // Nothing readable at all: the monitor does not start, and says which grants it needs.
        var none = StartRefusal(P(Access.Denied, Access.Denied, Access.Denied, Access.Denied));
        Assert.Contains("SELECT ON system.processes", none);
        Assert.Contains("SELECT ON system.query_log", none);
        Assert.Null(StartRefusal(P(Access.Denied, Access.Denied, Access.Denied, Access.Yes)));
    }

    // ---- rows ----

    static ProcessRow Row(string qid = "q-1", long start = 1_000_000, string user = "alice", string address = "::ffff:10.0.0.5", int port = 50_000,
        bool initial = true, bool isInternal = false, bool cancelled = false, string? text = "SELECT 1", long textLength = 8, long? cpuUs = 2_500,
        long readRows = 50, long total = 200) =>
        new(qid, start, user, address, port, "db1", 1_234, 3 * 1024 * 1024, readRows, 7, total, initial, isInternal, "Select", "", "ClickHouse.Driver/1.7",
            2, cancelled, 42UL, text, textLength, cpuUs);

    [Fact]
    public void A_running_query_becomes_a_row_with_what_the_server_reported_and_nothing_else()
    {
        var (rows, texts, observed) = ClickHouseActivitySession.Map([Row()], new Dictionary<string, long>());
        var r = Assert.Single(rows);
        Assert.Equal(KeyOf("q-1", 1_000_000), r.Key);
        Assert.Equal(("alice", "10.0.0.5", "ClickHouse.Driver/1.7", "db1", "running", "Select"), (r.Login, r.Host, r.Program, r.Database, r.Status, r.Command));
        Assert.Equal((1_234L, 2L, 50L, 7L, 3072L), (r.ElapsedMs!.Value, r.CpuMs!.Value, r.Reads!.Value, r.Writes!.Value, r.GrantedMemoryKb!.Value));
        Assert.Equal(25.0, r.PercentComplete);
        Assert.Equal("42", r.QueryHash);
        Assert.True(r.IsUserSession);
        Assert.Empty(r.BlockedBy);
        Assert.Null(r.WaitType);
        Assert.Null(r.StatementStart);
        Assert.Null(r.OpenTx);
        Assert.Equal("SELECT 1", texts[r.TextId!]);
        Assert.Equal(new SeenQuery("q-1", 1_000_000, "alice", "::ffff:10.0.0.5", 50_000), observed.Seen[r.Key]);

        var (other, _, _) = ClickHouseActivitySession.Map([Row(cpuUs: null, total: 0, isInternal: true, initial: false, cancelled: true, text: "", textLength: 0, address: "::1")], new Dictionary<string, long>());
        var o = Assert.Single(other);
        Assert.Null(o.CpuMs); // not reported: never 0
        Assert.Null(o.PercentComplete);
        Assert.False(o.IsUserSession);
        Assert.Contains("secondary", o.BackendType);
        Assert.Equal("cancelling", o.Status);
        Assert.Equal("::1", o.Host);
        Assert.Null(o.TextId);
        // A read past the server's estimate shows as done, not past 100 %.
        Assert.Equal(100.0, ClickHouseActivitySession.Map([Row(readRows: 500, total: 200)], new Dictionary<string, long>()).Rows[0].PercentComplete);
        Assert.Equal("First 4,096 of 9,000 characters.", ClickHouseActivitySession.Map([Row(textLength: 9_000)], new Dictionary<string, long>()).Rows[0].TextNote);
    }

    [Fact]
    public void A_query_keeps_its_key_tick_after_tick_and_a_later_query_under_the_same_id_gets_a_new_one()
    {
        var first = ClickHouseActivitySession.Map([Row(start: 1_000_000)], new Dictionary<string, long>());
        // The start derived on the next read differs by the clock's jitter: the recorded one is kept.
        var next = ClickHouseActivitySession.Map([Row(start: 1_000_003)], first.Observed.Starts);
        Assert.Equal(first.Rows[0].Key, next.Rows[0].Key);
        // Started later than the tolerance allows: another query that reused the id.
        var reused = ClickHouseActivitySession.Map([Row(start: 1_000_000 + StartToleranceMs + 1)], next.Observed.Starts);
        Assert.NotEqual(first.Rows[0].Key, reused.Rows[0].Key);
        Assert.Equal(1_000_000 + StartToleranceMs + 1, reused.Observed.Starts[ClickHouseActivitySession.StartKey(Row())]);
    }

    [Fact]
    public void A_query_id_too_long_to_name_is_shown_but_cannot_be_cancelled()
    {
        var (rows, _, observed) = ClickHouseActivitySession.Map([Row(qid: new string('x', 80))], new Dictionary<string, long>());
        Assert.Equal("", rows[0].Key.Instance);
        Assert.Contains("80 characters", rows[0].IdentityHidden);
        Assert.Empty(observed.Seen);
    }

    // ---- overview ----

    [Fact]
    public void Overview_counters_use_the_shared_keys_and_a_value_this_user_may_not_read_is_null_with_the_grant()
    {
        var values = new Dictionary<string, double>
        {
            ["m:Query"] = 3, ["m:Merge"] = 1, ["m:MemoryTracking"] = 5e8, ["m:TCPConnection"] = 2, ["m:HTTPConnection"] = 4,
            ["e:Query"] = 1000, ["e:FailedQuery"] = 3, ["e:SelectedRows"] = 1e6, ["e:SelectedBytes"] = 8e6, ["e:InsertedRows"] = 10, ["u:start"] = 1_796_000_000,
        };
        var (all, uptime) = ClickHouseActivitySession.Metrics(values, true, true);
        Assert.Equal(1_796_000_000, uptime);
        MetricCounter K(MetricCounter[] list, string key) => list.Single(c => c.Key == key);
        Assert.Equal((1000.0, true, "perSec"), (K(all, "queries").Value!.Value, K(all, "queries").Cumulative, K(all, "queries").Unit));
        Assert.Equal((3.0, false, "count"), (K(all, "activeConnections").Value!.Value, K(all, "activeConnections").Cumulative, K(all, "activeConnections").Unit));
        Assert.Equal(6.0, K(all, "userConnections").Value);
        Assert.Equal(("bytes", 5e8), (K(all, "memory").Unit, K(all, "memory").Value!.Value));
        Assert.Equal("bytesPerSec", K(all, "selectedBytes").Unit);
        Assert.Equal(new[] { "queries", "failedQueries", "activeConnections", "userConnections", "memory", "merges", "selectedRows", "selectedBytes", "insertedRows" }, all.Select(c => c.Key));
        Assert.DoesNotContain(all, c => c.Key == "cpu"); // ClickHouse reports no server CPU here: no tile rather than an invented one

        var (noEvents, _) = ClickHouseActivitySession.Metrics(values, true, false);
        Assert.Null(K(noEvents, "queries").Value);
        Assert.Equal("needs SELECT ON system.events", K(noEvents, "queries").Note);
        Assert.Equal(3.0, K(noEvents, "activeConnections").Value);
        var (noMetrics, _) = ClickHouseActivitySession.Metrics(values, false, true);
        Assert.Null(K(noMetrics, "memory").Value);
        Assert.Equal("needs SELECT ON system.metrics", K(noMetrics, "memory").Note);
        Assert.DoesNotContain("system.events", ClickHouseActivitySession.MetricsSql(true, false));
        Assert.DoesNotContain("system.metrics", ClickHouseActivitySession.MetricsSql(false, true));
    }

    [Fact]
    public void Top_query_entries_are_keyed_by_normalized_hash_and_database_and_their_text_key_round_trips()
    {
        var e = ClickHouseActivitySession.TopEntry(18_446_744_073_709_551_615UL, "db1", 3, 12.5, null, 400, 3);
        Assert.Equal("18446744073709551615", e.QueryHash);
        Assert.Equal("db1", e.Database);
        Assert.Equal((3L, 12.5, (double?)null, 400L, 3L), (e.Execs, e.DurationMs, e.CpuMs, e.LogicalReads!.Value, e.Rows!.Value));
        Assert.Equal((18_446_744_073_709_551_615UL, "db1"), ClickHouseActivitySession.ParseTextKey(e.TextKey));
        Assert.Equal(e.Entry, ClickHouseActivitySession.TopEntry(18_446_744_073_709_551_615UL, "db1", 9, 99, 1, 1, 1).Entry);
        Assert.NotEqual(e.Entry, ClickHouseActivitySession.TopEntry(18_446_744_073_709_551_615UL, "db2", 3, 12.5, null, 400, 3).Entry);
        Assert.Null(ClickHouseActivitySession.TopEntry(1, "", 1, 1, null, 1, 1).Database);
        Assert.Null(ClickHouseActivitySession.ParseTextKey("nohash"));
        Assert.Null(ClickHouseActivitySession.ParseTextKey("-1|db"));
    }

    [Fact]
    public void Top_queries_settle_each_minute_once_and_read_only_the_open_minutes_again()
    {
        var settled = new Dictionary<(ulong Hash, string Database), ClickHouseActivitySession.TopAgg>();
        static ClickHouseActivitySession.TopMinute M(long minute, long execs, ulong hash = 7) => new(hash, "db", minute, new(execs, execs * 10, 0, 0, execs, execs));
        // Monitor started at 1,000,030 s; the server clock is 1,000,200 s, so minutes ending by 1,000,080 are complete (lag 120 s).
        var next = ClickHouseActivitySession.Settle(settled, [M(999_960, 2), M(1_000_020, 3), M(1_000_080, 4)], 1_000_030, 1_000_200 - ClickHouseActivitySession.SettleLagS, out var first);
        Assert.Equal(1_000_080, next); // the next read starts at the first open minute
        Assert.Equal(5, settled[(7, "db")].Execs);
        Assert.Equal(9, Assert.Single(first).Execs); // settled + open
        Assert.Null(first[0].CpuMs); // no row reported CPU: unknown, not 0
        // The next read sees the open minute again (more rows flushed into it) and a new one; totals only grow.
        next = ClickHouseActivitySession.Settle(settled, [M(1_000_080, 6), M(1_000_140, 1)], next, 1_000_230 - ClickHouseActivitySession.SettleLagS, out var second);
        Assert.Equal(1_000_080, next); // 1,000,110 → the minute 1,000,080 is still open
        Assert.Equal(12, Assert.Single(second).Execs);
        next = ClickHouseActivitySession.Settle(settled, [M(1_000_080, 6), M(1_000_140, 2)], next, 1_000_300 - ClickHouseActivitySession.SettleLagS, out var third);
        Assert.Equal(1_000_140, next);
        Assert.Equal((11L, 13L), (settled[(7, "db")].Execs, Assert.Single(third).Execs));
        // Every read of the log starts at the settled boundary, never at the monitor's start.
        Assert.Contains("event_time >= toDateTime({from:Int64})", ClickHouseActivitySession.TopQueriesSql);
        Assert.DoesNotContain("since", ClickHouseActivitySession.TopQueriesSql);
    }

    [Fact]
    public void Groups_idle_for_an_hour_leave_the_settled_totals_so_they_stay_bounded()
    {
        // Twelve query shapes ran in one minute, then nothing for over an hour; three others ran recently.
        var settled = new Dictionary<(ulong Hash, string Database), ClickHouseActivitySession.TopAgg>();
        for (ulong h = 1; h <= 12; h++) settled[(h, "db")] = new(5, 50, 0, 0, 5, 5, 1_000_000 - ClickHouseActivitySession.RetainS - 120);
        for (ulong h = 100; h < 103; h++) settled[(h, "db")] = new(5, 50, 0, 0, 5, 5, 1_000_000 - 60);
        var tracker = new TopQueriesTracker();
        ClickHouseActivitySession.Settle(settled, [], 999_940, 999_940, out var before);
        tracker.Update(new TopQueryRead(before, true, null), "duration", false);
        tracker.Update(new TopQueryRead(before, true, null), "duration", false);
        // They leave a quarter at a time: never the share of vanished entries Core reads as a counter reset.
        var reads = 0;
        while (settled.Keys.Any(k => k.Hash < 100))
        {
            var count = settled.Count;
            ClickHouseActivitySession.Settle(settled, [], 1_000_000, 1_000_000, out var entries);
            Assert.True(count - settled.Count <= count / 4, $"{count - settled.Count} of {count} left at once");
            Assert.NotEqual(PaneState.ResetDetected, tracker.Update(new TopQueryRead(entries, true, null), "duration", false).State);
            Assert.True(++reads < 20);
        }
        Assert.Equal(3, settled.Count); // the recent ones stay
    }

    [Fact]
    public void Two_users_running_the_same_query_id_keep_their_own_keys_and_identities()
    {
        var alice = Row(qid: "nightly", user: "alice", start: 1_000_000, port: 50_000);
        var bob = Row(qid: "nightly", user: "bob", start: 1_004_000, port: 50_001);
        var first = ClickHouseActivitySession.Map([alice, bob], new Dictionary<string, long>());
        Assert.NotEqual(first.Rows[0].Key, first.Rows[1].Key);
        // The next read: each keeps its own recorded start through the clock's jitter, so neither key moves.
        var next = ClickHouseActivitySession.Map([alice with { DerivedStartMs = 1_000_002 }, bob with { DerivedStartMs = 1_004_003 }], first.Observed.Starts);
        Assert.Equal(first.Rows.Select(r => r.Key), next.Rows.Select(r => r.Key));
        Assert.Equal("alice", next.Observed.Seen[next.Rows[0].Key].User);
        Assert.Equal("bob", next.Observed.Seen[next.Rows[1].Key].User);
        // Same id and the same start to the millisecond: neither can be named safely in a cancel.
        var same = ClickHouseActivitySession.Map([alice, bob with { DerivedStartMs = 1_000_000 }], new Dictionary<string, long>());
        Assert.All(same.Rows, r => Assert.Equal("", r.Key.Instance));
        Assert.All(same.Rows, r => Assert.Contains("same query id", r.IdentityHidden));
        Assert.Empty(same.Observed.Seen);
    }

    /// <summary>The monitor's stop. Looked for once more after the limit: a computer that stood still for longer than it (asleep, no thread free) has the answer all the same.</summary>
    async Task<MonitorStoppedEvent> StoppedAsync(Integration.TestClickHouse.Host h, string monitorId)
    {
        MonitorStoppedEvent? Find() => h.Notifier.Of<MonitorStoppedEvent>().FirstOrDefault(s => s.MonitorId == monitorId);
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (Find() == null && waited.Elapsed < TestTime.Of(TimeSpan.FromSeconds(60))) await Task.Delay(100, Ct);
        var stopped = Find();
        Assert.NotNull(stopped);
        return stopped;
    }

    [Fact]
    public async Task A_password_rejected_while_the_monitor_runs_stops_it_instead_of_failing_a_sign_in_every_tick()
    {
        await using var server = new F();
        var script = new Script();
        server.Respond = script.Respond;
        await using var h = new Integration.TestClickHouse.Host();
        var p = await h.Rpc.ProfileSave(ProfileOf(server));
        await h.Rpc.SessionOpen(new SessionOpenParams { ProfileId = p.Id, Secret = "pw" });
        var m = await h.Rpc.MonitorStart(new MonitorStartParams { ProfileId = p.Id, IntervalMs = 1_000, Panes = [MonitorPane.Sessions] });
        await WaitSnapshotAsync(h, m.MonitorId, s => s.Connection == MonitorConnectionState.Connected && s.Sessions != null);
        server.RejectSignIn = true;
        var stopped = await StoppedAsync(h, m.MonitorId);
        Assert.Contains("rejected the monitor's sign-in", stopped.Reason);
        var after = server.Requests.Count;
        await Task.Delay(2_500, Ct);
        Assert.Equal(after, server.Requests.Count); // no more sign-ins with the rejected secret
    }

    [Fact]
    public async Task A_server_without_queryID_refuses_the_monitor_with_the_reason_and_is_not_asked_again_while_query_tabs_still_connect()
    {
        await using var server = new F { UnknownFunction = "queryID" }; // an older release: UNKNOWN_FUNCTION (46)
        var script = new Script { Version = "21.3.20.1" };
        server.Respond = script.Respond;
        // A query tab's connection is not refused: its identity read falls back to the query id Querithm sent.
        await using (var tab = await new ClickHouseProvider().OpenAsync(ProfileOf(server), "pw", null, null, Ct))
            Assert.NotEqual("", (await Activity.IdentityAsync(tab, Ct)).Instance);

        await using var h = new Integration.TestClickHouse.Host();
        var p = await h.Rpc.ProfileSave(ProfileOf(server));
        await h.Rpc.SessionOpen(new SessionOpenParams { ProfileId = p.Id, Secret = "pw" });
        var m = await h.Rpc.MonitorStart(new MonitorStartParams { ProfileId = p.Id, IntervalMs = 1_000, Panes = [MonitorPane.Sessions, MonitorPane.Metrics] });
        var stopped = await StoppedAsync(h, m.MonitorId);
        Assert.Equal(NoQueryIdReason("21.3.20.1"), stopped.Reason);
        Assert.Contains("queryID()", stopped.Reason);
        Assert.Contains("Query tabs still work", stopped.Reason);
        // Refused, not retried: the request count settles, the probe ran once, and no pane was read.
        var after = server.Requests.Count;
        await Task.Delay(2_500, Ct);
        Assert.Equal(after, server.Requests.Count);
        Assert.Single(server.Requests, r => r.Sql == ProbeServerSql);
        Assert.DoesNotContain(server.Requests, r => r.Sql.StartsWith("SELECT query_id,", StringComparison.Ordinal) || r.Sql.Contains("system.metrics", StringComparison.Ordinal));
        Assert.DoesNotContain(h.Notifier.Of<MonitorSnapshot>(), s => s.MonitorId == m.MonitorId && s.Connection == MonitorConnectionState.Reconnecting);
    }

    [Fact]
    public async Task The_probe_names_queryID_when_it_is_the_missing_function_and_quotes_the_server_for_any_other()
    {
        // currentUser: a function only the probe uses (the open itself calls getSetting, so a server without that never gets here).
        foreach (var missing in new[] { "queryID", "currentUser" })
        {
            var (server, _, conn, session) = await MonitorAsync(s => s.Version = "21.3.20.1", missing);
            await using (server)
            await using (conn)
            {
                if (missing == "queryID") Assert.Equal(NoQueryIdReason("21.3.20.1"), session.StartRefusal);
                else
                {
                    Assert.StartsWith("The activity monitor cannot run on this ClickHouse server (21.3.20.1): it lacks a function", session.StartRefusal);
                    Assert.Contains("Unknown function currentUser", session.StartRefusal);
                    Assert.DoesNotContain("queryID", session.StartRefusal);
                }
                Assert.Equal("ClickHouse 21.3.20.1", session.Capabilities.ServerVersion);
                // Only the probe and the two reads that explain it: no table is probed.
                Assert.DoesNotContain(server.Requests, r => r.Sql.StartsWith("SELECT 1 FROM system.", StringComparison.Ordinal));
            }
        }
        // The release only names the server: a refused version() read still refuses the monitor (no retry), without it.
        var (s3, _, c3, noVersion) = await MonitorAsync(s => s.VersionError = 497, "queryID");
        await using (s3)
        await using (c3)
            Assert.Equal(NoQueryIdReason(""), noVersion.StartRefusal);
        Assert.Contains("this ClickHouse server does not have it", NoQueryIdReason(""));
        // A queryID() read that fails another way still refuses, quoting the probe's own error.
        var (s4, _, c4, unclear) = await MonitorAsync(s => { s.Version = "21.3.20.1"; s.QueryIdError = 241; }, "currentUser");
        await using (s4)
        await using (c4)
            Assert.Contains("Unknown function currentUser", unclear.StartRefusal);
        // Any other server error on the probe is not a refusal: the monitor retries it as a connection failure.
        var (s2, script, c2, _) = await MonitorAsync();
        await using (s2)
        await using (c2)
        {
            script.Override = (_, s, ct) => F.WriteErrorAsync(s, 241, "MEMORY_LIMIT_EXCEEDED", "Memory limit (total) exceeded", ct);
            var ex = await Assert.ThrowsAsync<ClickHouseServerException>(() => Activity.ProbeAsync(c2, Ct));
            Assert.Equal(241, ex.ErrorCode);
        }
    }

    [Fact]
    public void The_reset_marker_holds_through_a_second_of_clock_jitter_and_moves_on_a_restart()
    {
        Assert.Equal(1_000L, ClickHouseActivitySession.StableStart(null, 1_000));
        Assert.Equal(1_000L, ClickHouseActivitySession.StableStart(1_000, 1_001));
        Assert.Equal(1_000L, ClickHouseActivitySession.StableStart(1_000, 999));
        Assert.Equal(5_000L, ClickHouseActivitySession.StableStart(1_000, 5_000));
        Assert.Equal(1_000L, ClickHouseActivitySession.StableStart(1_000, null));
    }

    [Fact]
    public void Memory_below_zero_is_unknown_and_a_truncated_read_keeps_the_keys_of_queries_it_did_not_reach()
    {
        var neg = ClickHouseActivitySession.Map([Row() with { MemoryBytes = -4096 }], new Dictionary<string, long>());
        Assert.Null(neg.Rows[0].GrantedMemoryKb);
        var first = ClickHouseActivitySession.Map([Row(qid: "a", start: 1_000), Row(qid: "b", start: 2_000)], new Dictionary<string, long>());
        var cut = ClickHouseActivitySession.Map([Row(qid: "a", start: 1_001)], first.Observed.Starts, keepUnseen: true);
        Assert.Equal(2_000, cut.Observed.Starts[ClickHouseActivitySession.StartKey(Row(qid: "b"))]);
        var back = ClickHouseActivitySession.Map([Row(qid: "b", start: 2_004)], cut.Observed.Starts);
        Assert.Equal(first.Rows[1].Key, back.Rows[0].Key);
        Assert.False(ClickHouseActivitySession.Map([Row(qid: "a")], first.Observed.Starts).Observed.Starts.ContainsKey(ClickHouseActivitySession.StartKey(Row(qid: "b")))); // a full read drops ended queries
    }

    [Fact]
    public void Why_is_it_slow_never_says_on_cpu_for_an_engine_that_reports_no_waits()
    {
        var (rows, _, _) = ClickHouseActivitySession.Map([Row()], new Dictionary<string, long>());
        var d = Diagnoser.Run(rows[0].Key, rows[0], rows, null, null, null, Engine.ClickHouse, WaitDictionary.Default);
        var f = Assert.Single(d.Findings);
        Assert.Contains("reports no wait types", f.Message);
        Assert.DoesNotContain("running on CPU", f.Message);
        Assert.Contains("running on CPU", Assert.Single(Diagnoser.Run(rows[0].Key, rows[0], rows, null, null, null, Engine.MySql, WaitDictionary.Default).Findings).Message);
    }

    [Fact]
    public void Why_is_it_slow_speaks_of_a_query_and_its_rows_read_for_clickhouse_and_other_engines_keep_their_words()
    {
        var (rows, _, _) = ClickHouseActivitySession.Map([Row(readRows: 1_500)], new Dictionary<string, long>());
        var ch = Diagnoser.Run(rows[0].Key, rows[0], rows, null, null, null, Engine.ClickHouse, WaitDictionary.Default);
        Assert.Contains("1,500 rows read", ch.Evidence);
        Assert.DoesNotContain("1,500 reads", ch.Evidence);
        var my = Diagnoser.Run(rows[0].Key, rows[0], rows, null, null, null, Engine.MySql, WaitDictionary.Default);
        Assert.Contains("1,500 reads", my.Evidence);
        Assert.Equal("The query finished.", Assert.Single(Diagnoser.Run(rows[0].Key, null, [], null, null, null, Engine.ClickHouse, WaitDictionary.Default).Findings).Message);
        Assert.Equal("The session ended.", Assert.Single(Diagnoser.Run(rows[0].Key, null, [], null, null, null, Engine.Pg, WaitDictionary.Default).Findings).Message);
    }

    [Fact]
    public void A_cancel_of_a_query_already_being_cancelled_says_so_and_sends_nothing()
    {
        var (rows, _, _) = ClickHouseActivitySession.Map([Row(cancelled: true)], new Dictionary<string, long>());
        var row = rows[0];
        var caps = Capabilities(P());
        var ctx = new KillGuard.Context(new MonitorKillParams { MonitorId = "m", Target = row.Key, Mode = KillMode.CancelRequest, ConfirmedKill = true },
            EnvironmentKind.Dev, true, new Dictionary<SessionKey, ActivityRow> { [row.Key] = row }, KeyOf("self", 1), new ConnectionRegistry(), caps, new HashSet<SessionKey>());
        var r = KillGuard.Check(ctx)!;
        Assert.Equal((KillOutcome.NoRunningQuery, "noRunningQuery"), (r.Outcome, r.Code));
        Assert.Equal("The query is already being cancelled; nothing was sent.", r.Message);
        // Lead review 2: the guard names a ClickHouse row a query; other engines keep "session".
        var gone = new KillGuard.Context(new MonitorKillParams { MonitorId = "m", Target = KeyOf("other", 2), Mode = KillMode.CancelRequest, ConfirmedKill = true },
            EnvironmentKind.Dev, true, new Dictionary<SessionKey, ActivityRow> { [row.Key] = row }, KeyOf("self", 1), new ConnectionRegistry(), caps, new HashSet<SessionKey>());
        Assert.Equal("The session ended or its ID was reused; nothing was sent.", KillGuard.Check(gone)!.Message);
        Assert.Equal("The query finished or its ID was reused; nothing was sent.", KillGuard.Check(gone with { RowsAreQueries = true })!.Message);
        // Review: a row whose identity the provider hid (a shared query id and start) says why.
        var shared = row with { Key = new SessionKey { Id = row.Key.Id, Instance = "" }, IdentityHidden = "another running query has the same query id and start" };
        var hiddenCtx = new KillGuard.Context(new MonitorKillParams { MonitorId = "m", Target = shared.Key, Mode = KillMode.CancelRequest, ConfirmedKill = true },
            EnvironmentKind.Dev, true, new Dictionary<SessionKey, ActivityRow> { [shared.Key] = shared }, KeyOf("self", 1), new ConnectionRegistry(), caps, new HashSet<SessionKey>(), RowsAreQueries: true);
        Assert.Contains("another running query has the same query id", KillGuard.Check(hiddenCtx)!.Message);
        // A session that runs nothing keeps its wording.
        var idle = row with { Status = "sleeping" };
        var idleCtx = ctx with { Latest = new Dictionary<SessionKey, ActivityRow> { [idle.Key] = idle } };
        Assert.Equal("The session is not running a query; nothing was sent.", KillGuard.Check(idleCtx)!.Message);
        // The running query itself is allowed.
        Assert.Null(KillGuard.Check(ctx with { Latest = new Dictionary<SessionKey, ActivityRow> { [row.Key] = row with { Status = "running" } } }));
    }

    [Fact]
    public async Task A_server_that_refuses_the_identity_read_does_not_stop_a_connection_and_a_refused_sign_in_still_throws()
    {
        await using var server = new F { IdentityError = 46 }; // UNKNOWN_FUNCTION
        await using var conn = await new ClickHouseProvider().OpenAsync(ProfileOf(server), "pw", null, null, Ct);
        var key = await Activity.IdentityAsync(conn, Ct);
        var sent = server.Requests.Last(r => r.Sql == IdentitySql).QueryId!;
        Assert.Equal(KeyOf(sent, long.Parse(key.Instance.Split(':')[0])), key); // the id Querithm sent; it matches no row either way
        server.IdentityError = 516;
        await Assert.ThrowsAsync<ClickHouseServerException>(() => Activity.IdentityAsync(conn, Ct));
    }

    [Fact]
    public void Kill_query_status_is_reported_as_the_server_said_it()
    {
        Assert.Equal(KillOutcome.Done, ClickHouseActivitySession.Outcome("q", ["waiting"]).Outcome);
        Assert.Equal(KillOutcome.Done, ClickHouseActivitySession.Outcome("q", ["finished"]).Outcome);
        var cant = ClickHouseActivitySession.Outcome("q", ["cant_cancel"]);
        Assert.Equal(KillOutcome.Failed, cant.Outcome);
        Assert.Contains("cant_cancel", cant.Message);
    }

    [Fact]
    public void Monitor_sql_names_values_only_as_typed_placeholders()
    {
        foreach (var name in new[] { "qid", "user", "address", "port", "start", "tolerance" })
            Assert.Contains("{" + name + ":", ClickHouseActivitySession.KillSql);
        Assert.Contains("KILL QUERY WHERE query_id = {qid:String}", ClickHouseActivitySession.KillSql);
        Assert.EndsWith("ASYNC", ClickHouseActivitySession.KillSql.TrimEnd());
        Assert.Contains("query_id != queryID()", ClickHouseActivitySession.SessionsSql(false));
        Assert.Contains("current_database = {db:String}", ClickHouseActivitySession.SessionsSql(true));
        Assert.DoesNotContain("{db:", ClickHouseActivitySession.SessionsSql(false));
        Assert.Contains("{max:UInt32}", ClickHouseActivitySession.SessionsSql(false));
        Assert.Contains("{from:Int64}", ClickHouseActivitySession.TopQueriesSql);
        Assert.Contains("{hashes:Array(UInt64)}", ClickHouseActivitySession.TopTextsSql);
        foreach (var sql in new[] { ClickHouseActivitySession.KillSql, ClickHouseActivitySession.SessionsSql(true), ClickHouseActivitySession.TopQueriesSql, ClickHouseActivitySession.MetricsSql(true, true) })
            Assert.DoesNotContain("SETTINGS", sql, StringComparison.OrdinalIgnoreCase); // a readonly = 1 user may change none
    }

    // ---- against the fake server ----

    static Profile ProfileOf(F server) => new()
    {
        Id = "", Name = "ch-fake-monitor", Engine = Engine.ClickHouse, Host = "127.0.0.1", Port = server.Port, Auth = AuthKind.Password, Username = "u",
        DatabaseDefault = "db", TlsMode = TlsMode.Disable, TimeoutS = 5,
    };

    static readonly (string, string)[] ProcessColumns =
    [
        ("query_id", "String"), ("start", "Int64"), ("user", "String"), ("address", "String"), ("port", "UInt16"), ("db", "String"), ("elapsed", "Int64"),
        ("memory", "Int64"), ("read_rows", "UInt64"), ("written_rows", "UInt64"), ("total", "UInt64"), ("initial", "UInt8"), ("internal", "UInt8"),
        ("kind", "String"), ("client", "String"), ("agent", "String"), ("iface", "UInt8"), ("cancelled", "UInt8"), ("hash", "UInt64"), ("text", "String"),
        ("len", "UInt64"), ("cpu", "Nullable(UInt64)"), ("count", "UInt64"),
    ];

    static byte[][] ProcessCells(string qid, long start, string user = "alice", string address = "::ffff:10.0.0.5", ushort port = 50_000) =>
    [
        F.Str(qid), F.I64(start), F.Str(user), F.Str(address), F.U16(port), F.Str("db"), F.I64(5_000), F.I64(1024), F.U64(10), F.U64(0), F.U64(0),
        F.U8(1), F.U8(0), F.Str("Select"), F.Str(""), F.Str("agent"), F.U8(2), F.U8(0), F.U64(42), F.Str("SELECT sleep(3)"), F.U64(15), F.Nullable(F.U64(1000)), F.U64(1),
    ];

    /// <summary>A fake that answers the monitor's probe (every table readable unless <paramref name="denied"/>), its sessions read and the KILL.</summary>
    sealed class Script
    {
        public HashSet<string> Denied { get; } = [];
        public List<byte[][]> Processes { get; } = [];
        public string[] KillStatus { get; set; } = ["waiting"];
        public int RunningAfterKill { get; set; }
        public Func<F.Request, Stream, CancellationToken, Task>? Override { get; set; }
        public ConcurrentQueue<F.Request> Kills { get; } = new();
        public string Version { get; set; } = "26.8.58.3";
        public int? VersionError { get; set; }
        public int? QueryIdError { get; set; }

        public async Task Respond(F.Request req, Stream s, CancellationToken ct)
        {
            if (Override != null) { await Override(req, s, ct); return; }
            var sql = req.Sql;
            if (sql == VersionSql && VersionError is { } code) await F.WriteErrorAsync(s, code, "REFUSED", "version() is refused", ct);
            else if (sql == VersionSql) await F.WriteRowsAsync(s, [("v", "String")], [[F.Str(Version)]], ct: ct);
            else if (sql == QueryIdSql && QueryIdError is { } qe) await F.WriteErrorAsync(s, qe, "MEMORY_LIMIT_EXCEEDED", "Memory limit (total) exceeded", ct);
            else if (sql == QueryIdSql) await F.WriteRowsAsync(s, [("q", "String")], [[F.Str(req.QueryId ?? "")]], ct: ct);
            else if (sql.StartsWith("SELECT version(), currentUser()", StringComparison.Ordinal))
                await F.WriteRowsAsync(s, [("v", "String"), ("u", "String"), ("lq", "UInt8"), ("now", "Int64"), ("q", "String"), ("ms", "Int64")],
                    [[F.Str(Version), F.Str("mon"), F.U8(1), F.I64(1_796_756_853), F.Str(req.QueryId ?? ""), F.I64(1_796_756_853_123)]], ct: ct);
            else if (sql.StartsWith("SELECT 1 FROM system.", StringComparison.Ordinal))
            {
                var table = sql["SELECT 1 FROM system.".Length..].Split(' ')[0];
                if (Denied.Contains(table)) await F.WriteErrorAsync(s, 497, "ACCESS_DENIED", $"mon: Not enough privileges. To execute this query, it's necessary to have the grant SELECT ON system.{table}", ct);
                else await F.WriteRowsAsync(s, [("1", "UInt8")], [], ct: ct);
            }
            else if (sql.StartsWith("SELECT query_id,", StringComparison.Ordinal)) await F.WriteRowsAsync(s, ProcessColumns, [.. Processes], ct: ct);
            else if (sql.StartsWith("SELECT 'm' AS src", StringComparison.Ordinal) || sql.StartsWith("SELECT 'e' AS src", StringComparison.Ordinal))
                await F.WriteRowsAsync(s, [("src", "String"), ("name", "String"), ("v", "Float64")],
                    [[F.Str("m"), F.Str("Query"), F.F64(2)], [F.Str("e"), F.Str("Query"), F.F64(100)], [F.Str("u"), F.Str("uptime"), F.F64(60)]], ct: ct);
            else if (sql.StartsWith("KILL QUERY", StringComparison.Ordinal))
            {
                Kills.Enqueue(req);
                // A KILL that matched nothing answers with no columns at all, as the 26.8 server does.
                if (KillStatus.Length == 0) await F.WriteRowsAsync(s, [], [], ct: ct);
                else await F.WriteRowsAsync(s, [("kill_status", "String"), ("query_id", "String"), ("user", "String"), ("query", "String")],
                    [.. KillStatus.Select(k => new[] { F.Str(k), F.Str(req.Query.GetValueOrDefault("param_qid") ?? ""), F.Str("alice"), F.Str("SELECT sleep(3)") })], ct: ct);
            }
            else if (sql.StartsWith("SELECT count() FROM system.processes", StringComparison.Ordinal))
                await F.WriteRowsAsync(s, [("c", "UInt64")], [[F.U64((ulong)RunningAfterKill)]], ct: ct);
            else await F.WriteRowsAsync(s, [("1", "UInt8")], [[[1]]], ct: ct);
        }
    }

    async Task<(F Server, Script Script, ClickHouseHttpConnection Conn, IActivitySession Session)> MonitorAsync(Action<Script>? setup = null, string? unknownFunction = null)
    {
        var server = new F { UnknownFunction = unknownFunction };
        var script = new Script();
        setup?.Invoke(script);
        server.Respond = script.Respond;
        var conn = (ClickHouseHttpConnection)await new ClickHouseProvider().OpenAsync(ProfileOf(server), "pw", null, null, Ct);
        var session = await Activity.ProbeAsync(conn, Ct);
        return (server, script, conn, session);
    }

    static TickRequest Tick(bool sessions = true, bool metrics = false) => new(sessions, true, metrics, true, 1000);

    [Fact]
    public async Task The_monitor_reads_its_own_identity_from_the_server_and_leaves_its_own_read_out()
    {
        var (server, _, conn, session) = await MonitorAsync();
        await using (server)
        await using (conn)
        {
            // The monitor's identity comes from its probe read: the query id it ran under, as the (fake) server returned it.
            var probeRead = server.Requests.Single(r => r.Sql == ProbeServerSql);
            Assert.Equal(KeyOf(probeRead.QueryId!, 1_796_756_853_123), session.Self);
            Assert.StartsWith(MonitorQueryPrefix, probeRead.QueryId);
            // A connection's identity read (on every physical open) is the server's answer.
            var key = await Activity.IdentityAsync(conn, Ct);
            var identity = server.Requests.Last(r => r.Sql == IdentitySql);
            Assert.EndsWith(":" + identity.QueryId, key.Instance);
            Assert.All(server.Requests.Where(r => !r.Sql.StartsWith("SELECT version(), currentDatabase()", StringComparison.Ordinal)), r => Assert.StartsWith("querithm-", r.QueryId));
            // No setting of the monitor's own: only what the driver sends with every request (which a readonly = 1 user's queries carry too).
            var driver = new HashSet<string> { "query_id", "database", "query", "default_format", "enable_http_compression", "output_format_binary_write_json_as_string" };
            Assert.All(server.Requests, r => Assert.All(r.Query.Keys, k => Assert.True(k.StartsWith("param_", StringComparison.Ordinal) || driver.Contains(k), k)));
        }
    }

    [Fact]
    public async Task A_cancel_is_one_kill_query_that_re_checks_the_identity_with_bound_parameters()
    {
        var (server, script, conn, session) = await MonitorAsync(s => s.Processes.Add(ProcessCells("foreign-q-1", 1_796_756_000_000)));
        await using (server)
        await using (conn)
        {
            var tick = await session.TickAsync(conn, Tick(), Ct);
            var row = Assert.Single(tick.Sessions!.Value!);
            Assert.Equal(KeyOf("foreign-q-1", 1_796_756_000_000), row.Key);
            Assert.Equal(PaneState.Degraded, tick.Waits!.State);
            Assert.Equal(PaneState.Degraded, tick.Io!.State);

            var r = await session.CancelRequestAsync(conn, row.Key, null, Ct);
            Assert.Equal(KillOutcome.Done, r.Outcome);
            Assert.Contains("foreign-q-1", r.Message);
            var kill = Assert.Single(script.Kills);
            Assert.Equal(ClickHouseActivitySession.KillSql, kill.Sql);
            Assert.DoesNotContain("foreign-q-1", kill.Sql);
            Assert.DoesNotContain("alice", kill.Sql);
            Assert.Equal(("foreign-q-1", "alice", "::ffff:10.0.0.5", "50000", "1796756000000", "500"),
                (kill.Query["param_qid"], kill.Query["param_user"], kill.Query["param_address"], kill.Query["param_port"], kill.Query["param_start"], kill.Query["param_tolerance"]));
            Assert.StartsWith(MonitorQueryPrefix, kill.QueryId);

            // Not the start the monitor saw: nothing is sent.
            var other = await session.CancelRequestAsync(conn, KeyOf("foreign-q-1", 1_796_756_009_999), null, Ct);
            Assert.Equal(KillOutcome.Gone, other.Outcome);
            // A key whose id does not match its query id, or a statement start: refused before anything is built.
            Assert.Equal("invalid", (await session.CancelRequestAsync(conn, row.Key with { Id = row.Key.Id + 1 }, null, Ct)).Code);
            Assert.Equal("invalid", (await session.CancelRequestAsync(conn, row.Key, "123", Ct)).Code);
            Assert.Single(script.Kills);
            // Terminate: there is no session; nothing is sent.
            var term = await session.TerminateSessionAsync(conn, row.Key, Ct);
            Assert.Equal((KillOutcome.Refused, TerminateReason), (term.Outcome, term.Message));
            Assert.Single(script.Kills);
        }
    }

    [Fact]
    public async Task A_kill_that_matched_nothing_says_whether_the_id_moved_on_and_a_refused_kill_says_why()
    {
        var (server, script, conn, session) = await MonitorAsync(s => { s.Processes.Add(ProcessCells("q-2", 1_000)); s.KillStatus = []; s.RunningAfterKill = 1; });
        await using (server)
        await using (conn)
        {
            var row = (await session.TickAsync(conn, Tick(), Ct)).Sessions!.Value![0];
            var moved = await session.CancelRequestAsync(conn, row.Key, null, Ct);
            Assert.Equal((KillOutcome.Gone, "gone"), (moved.Outcome, moved.Code));
            Assert.Contains("another query", moved.Message);
            script.RunningAfterKill = 0;
            Assert.Contains("finished", (await session.CancelRequestAsync(conn, row.Key, null, Ct)).Message);

            script.Override = async (req, s, ct) =>
            {
                if (req.Sql.StartsWith("KILL QUERY", StringComparison.Ordinal)) await F.WriteErrorAsync(s, 497, "ACCESS_DENIED", "User mon attempts to kill query created by alice", ct);
                else await F.WriteRowsAsync(s, [("1", "UInt8")], [[[1]]], ct: ct);
            };
            var denied = await session.CancelRequestAsync(conn, row.Key, null, Ct);
            Assert.Equal((KillOutcome.Refused, "denied"), (denied.Outcome, denied.Code));
            Assert.Contains("attempts to kill query created by alice", denied.Message);
            Assert.Contains("KILL QUERY privilege", denied.Message);
        }
    }

    [Fact]
    public async Task Without_a_grant_the_pane_is_degraded_with_its_reason_and_nothing_is_read()
    {
        var (server, _, conn, session) = await MonitorAsync(s => { s.Denied.Add("processes"); s.Denied.Add("query_log"); });
        await using (server)
        await using (conn)
        {
            Assert.Null(session.StartRefusal);
            var tick = await session.TickAsync(conn, Tick(metrics: true), Ct);
            Assert.Equal(PaneState.Degraded, tick.Sessions!.State);
            Assert.Contains("SELECT ON system.processes", tick.Sessions.Reason);
            Assert.Equal(PaneState.Ok, tick.Metrics!.State);
            var top = await session.TopQueriesAsync(conn, Ct);
            Assert.Equal(PaneState.Degraded, top.State);
            Assert.Contains("SELECT ON system.query_log", top.Reason);
            Assert.DoesNotContain(server.Requests, r => r.Sql.StartsWith("SELECT query_id,", StringComparison.Ordinal) || r.Sql.Contains("FROM system.query_log\n", StringComparison.Ordinal));
            Assert.Equal(KillOutcome.Refused, (await session.CancelRequestAsync(conn, KeyOf("q", 1), null, Ct)).Outcome);
        }
        var (s2, _, c2, refused) = await MonitorAsync(s => { foreach (var t in new[] { "processes", "metrics", "events", "query_log" }) s.Denied.Add(t); });
        await using (s2)
        await using (c2)
            Assert.Contains("grant it SELECT ON system.processes", refused.StartRefusal);
    }

    [Fact]
    public async Task A_server_error_on_the_query_log_degrades_or_fails_the_top_queries_pane_with_the_servers_reason()
    {
        var code = 0;
        var (server, script, conn, session) = await MonitorAsync();
        await using (server)
        await using (conn)
        {
            script.Override = async (req, s, ct) =>
            {
                if (req.Sql.Contains("FROM system.query_log", StringComparison.Ordinal))
                    await F.WriteErrorAsync(s, code, code switch { 497 => "ACCESS_DENIED", 60 => "UNKNOWN_TABLE", _ => "MEMORY_LIMIT_EXCEEDED" },
                        code switch { 497 => "mon: Not enough privileges", 60 => "Table system.query_log does not exist", _ => "Memory limit (total) exceeded" }, ct);
                else await F.WriteRowsAsync(s, [("1", "UInt8")], [[[1]]], ct: ct);
            };
            code = 497;
            var denied = await session.TopQueriesAsync(conn, Ct);
            Assert.Equal(PaneState.Degraded, denied.State);
            Assert.Contains("Not enough privileges", denied.Reason);
            code = 60;
            Assert.Equal((PaneState.Degraded, QueryLogMissing), ((await session.TopQueriesAsync(conn, Ct)).State, (await session.TopQueriesAsync(conn, Ct)).Reason));
            code = 241;
            var failed = await session.TopQueriesAsync(conn, Ct);
            Assert.Equal(PaneState.Error, failed.State);
            Assert.StartsWith("Memory limit (total) exceeded", failed.Reason);
        }
    }

    [Fact]
    public async Task A_tick_cancelled_while_the_server_stopped_sending_ends_promptly_as_a_cancel()
    {
        var (server, script, conn, session) = await MonitorAsync();
        await using (server)
        await using (conn)
        {
            script.Override = async (_, s, ct) =>
            {
                await F.WriteHeadersAsync(s, ct);
                await s.WriteAsync(F.Header(ProcessColumns), ct);
                await s.FlushAsync(ct);
                await Task.Delay(Timeout.Infinite, ct);
            };
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            var sw = Stopwatch.StartNew();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.TickAsync(conn, Tick(), cts.Token).WaitAsync(TimeSpan.FromSeconds(10), Ct));
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"the tick took {sw.Elapsed} to end");
        }
    }

    [Fact]
    public async Task A_connection_dropped_part_way_through_the_sessions_read_is_an_error_pane_and_the_monitor_reads_again()
    {
        await using var server = new F();
        var script = new Script();
        script.Processes.Add(ProcessCells("foreign-q-9", 5_000));
        var drops = 1;
        server.Respond = async (req, s, ct) =>
        {
            if (req.Sql.StartsWith("SELECT query_id,", StringComparison.Ordinal) && Interlocked.Decrement(ref drops) >= 0)
            {
                await F.WriteHeadersAsync(s, ct);
                await s.WriteAsync(F.Header(ProcessColumns), ct);
                await s.WriteAsync(F.Str("foreign-q"), ct); // part of the first cell, then the connection goes
                await s.FlushAsync(ct);
                return;
            }
            await script.Respond(req, s, ct);
        };
        await using var h = new Integration.TestClickHouse.Host();
        var p = await h.Rpc.ProfileSave(ProfileOf(server));
        await h.Rpc.SessionOpen(new SessionOpenParams { ProfileId = p.Id, Secret = "pw" });
        var m = await h.Rpc.MonitorStart(new MonitorStartParams { ProfileId = p.Id, IntervalMs = 1_000, Panes = [MonitorPane.Sessions, MonitorPane.Locks, MonitorPane.Waits] });
        Assert.Equal(Engine.ClickHouse, m.Engine);
        var error = await WaitSnapshotAsync(h, m.MonitorId, s => s.Status.Any(x => x.Pane == MonitorPane.Sessions && x.State == PaneState.Error));
        Assert.False(string.IsNullOrEmpty(error.Status.Single(x => x.Pane == MonitorPane.Sessions).Reason));
        var ok = await WaitSnapshotAsync(h, m.MonitorId, s => s.Sessions?.Any(r => r.Key == KeyOf("foreign-q-9", 5_000)) == true);
        Assert.Equal(MonitorConnectionState.Connected, ok.Connection);
        var locks = await WaitSnapshotAsync(h, m.MonitorId, s => s.Status.Any(x => x.Pane == MonitorPane.Locks && x.State == PaneState.Degraded));
        Assert.Equal(LocksReason, locks.Status.Single(x => x.Pane == MonitorPane.Locks).Reason);
        await h.Rpc.MonitorStop(new MonitorRef { MonitorId = m.MonitorId });
    }

    internal static async Task<MonitorSnapshot> WaitSnapshotAsync(Integration.TestClickHouse.Host h, string monitorId, Func<MonitorSnapshot, bool> until, int timeoutMs = 20_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            var hit = h.Notifier.Of<MonitorSnapshot>().LastOrDefault(s => s.MonitorId == monitorId && until(s));
            if (hit != null) return hit;
            await Task.Delay(100);
        }
        var last = h.Notifier.Of<MonitorSnapshot>().LastOrDefault(s => s.MonitorId == monitorId);
        var stopped = h.Notifier.Of<MonitorStoppedEvent>().LastOrDefault(s => s.MonitorId == monitorId);
        throw new TimeoutException($"No matching snapshot; stopped: {stopped?.Reason}; last: {string.Join(", ", last?.Status.Select(s => $"{s.Pane}={s.State}:{s.Reason}") ?? [])}; " +
            $"error {last?.ConnectionError}; sessions {string.Join(" | ", last?.Sessions?.Select(r => $"{r.Key.Id}/{r.Key.Instance} {r.Status} {r.Login}") ?? [])}");
    }
}
