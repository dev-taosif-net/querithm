using System.Data.Common;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core.Monitoring;
using Querithm.Providers.Postgres.CockroachDb;
using Querithm.Tests.Fakes;

namespace Querithm.Tests;

/// <summary>
/// Phase D6: the CockroachDB activity monitor's rules that need no server — identity mapping and validation, panes and
/// reasons per privilege, the session list and blocking built from the cluster views' rows, the degraded panes, and the kill
/// statements (parameterised, identity re-checked on the server, never run for an inconsistent key).
/// </summary>
public sealed class CockroachDbActivityTests
{
    const string Sid1 = "18ef60c19dc8d9040000000000000001";
    const string Sid2 = "18ef60c2273f5be20000000000000001";
    const string Sid3 = "18ef60c307dd68370000000000000002";
    const string Qid = "18ef60c2276c62410000000000000001";

    static CockroachDbActivity.Probe Probe(bool admin = true, bool cancel = true, bool view = true, bool locks = true, bool stats = true, string[]? missing = null) =>
        new("26.2.13", "querithm", admin, cancel, view, locks, stats, missing ?? []);

    static PaneCapability Pane(MonitorCapabilities c, MonitorPane p) => c.Panes.Single(x => x.Pane == p);

    static CockroachDbActivitySession Session(CockroachDbActivity.Probe? p = null)
    {
        var probe = p ?? Probe();
        return new CockroachDbActivitySession(probe, CockroachDbActivity.Capabilities(probe), CockroachDbActivity.KeyOf(Sid3));
    }

    // ---- identity ----

    [Fact]
    public void The_id_is_a_stable_positive_31_bit_value_of_the_session_id_and_the_instance_is_the_session_id()
    {
        var key = CockroachDbActivity.KeyOf(Sid1);
        Assert.Equal(Sid1, key.Instance);
        Assert.Equal(key.Id, CockroachDbActivity.IdOf(Sid1));
        Assert.InRange(key.Id, 1, int.MaxValue);
        Assert.NotEqual(key.Id, CockroachDbActivity.IdOf(Sid2));
        Assert.True(CockroachDbActivity.IsConsistent(key));
        Assert.False(CockroachDbActivity.IsConsistent(key with { Id = key.Id + 1 }));
        // Spread: 10,000 distinct ids from 10,000 sessions (no structure of the session id leaks into the low bits).
        var ids = Enumerable.Range(0, 10_000).Select(i => CockroachDbActivity.IdOf($"18ef60c2273f5be2{i:x16}")).ToHashSet();
        Assert.InRange(ids.Count, 9_990, 10_000);
        Assert.True(MonitorRules.For(Engine.CockroachDb).CancelNeedsStatementStart);
        Assert.True(KillGuard.ValidateShape(new MonitorKillParams { MonitorId = "m", Target = key, Mode = KillMode.CancelRequest, ExpectedStatementStart = Qid },
            new CockroachDbActivity(), Engine.CockroachDb) == null);
    }

    [Theory]
    [InlineData("18ef60c19dc8d9040000000000000001", true)]
    [InlineData("18EF60C19DC8D9040000000000000001", false)]
    [InlineData("18ef60c19dc8d904000000000000000", false)]
    [InlineData("18ef60c19dc8d90400000000000000011", false)]
    [InlineData("18ef60c19dc8d904' OR '1'='1'----", false)]
    [InlineData("", false)]
    public void Instances_and_query_ids_are_32_lowercase_hex_characters(string value, bool valid)
    {
        var a = new CockroachDbActivity();
        Assert.Equal(valid, a.IsValidInstance(value));
        Assert.Equal(valid, a.IsValidStatementStart(value));
    }

    [Fact]
    public async Task Identity_reads_the_connections_own_session_id_and_refuses_anything_else()
    {
        var a = new CockroachDbActivity();
        await using var ok = new FakeDbConnection((c, _) => Task.FromResult(FakeResult.Value(c.CommandText == CockroachDbActivity.IdentitySql ? Sid1 : null)));
        Assert.Equal(CockroachDbActivity.KeyOf(Sid1), await a.IdentityAsync(ok, CancellationToken.None));
        await using var odd = new FakeDbConnection((_, _) => Task.FromResult(FakeResult.Value("1234")));
        await Assert.ThrowsAsync<IdentityUnavailableException>(() => a.IdentityAsync(odd, CancellationToken.None));
        Assert.Equal("lock", a.WaitCategory("lock: Exclusive").ToLowerInvariant());
        Assert.False(a.IsBenignWait("lock: Exclusive"));
    }

    // ---- capabilities ----

    [Fact]
    public void An_admin_sees_every_session_and_lock_and_the_panes_without_a_source_say_why()
    {
        var caps = CockroachDbActivity.Capabilities(Probe());
        Assert.True(caps.AllSessionsVisible && caps.CanCancelRequest && caps.CanTerminate);
        Assert.Null(caps.OtherLoginsReason);
        Assert.Null(caps.TerminateReason);
        Assert.Equal("CockroachDB 26.2.13", caps.ServerVersion);
        Assert.True(Pane(caps, MonitorPane.Sessions).Available && Pane(caps, MonitorPane.Locks).Available && Pane(caps, MonitorPane.TopQueries).Available);
        Assert.Equal(CockroachDbActivity.TopQueriesNote, Pane(caps, MonitorPane.TopQueries).Reason);
        foreach (var (pane, reason) in new[] { (MonitorPane.Waits, CockroachDbActivity.WaitsReason), (MonitorPane.Metrics, CockroachDbActivity.MetricsReason),
                     (MonitorPane.Io, CockroachDbActivity.IoReason), (MonitorPane.Deadlocks, CockroachDbActivity.DeadlocksReason) })
        {
            Assert.False(Pane(caps, pane).Available);
            Assert.Equal(reason, Pane(caps, pane).Reason);
            Assert.Contains("CockroachDB", reason);
        }
        Assert.Contains("node_metrics", CockroachDbActivity.MetricsReason);
        Assert.Contains("40001", CockroachDbActivity.DeadlocksReason);
        Assert.False(caps.LivePlans);
        Assert.NotNull(caps.QueryHashReason);
        Assert.Null(CockroachDbActivity.StartRefusal(Probe()));
    }

    [Fact]
    public void Without_VIEWACTIVITY_or_CANCELQUERY_the_reasons_name_the_privilege()
    {
        var ro = CockroachDbActivity.Capabilities(Probe(admin: false, cancel: false, view: false, locks: false));
        Assert.False(ro.AllSessionsVisible);
        Assert.Contains("VIEWACTIVITY", ro.SessionsReason);
        Assert.False(Pane(ro, MonitorPane.Locks).Available);
        Assert.Contains("VIEWACTIVITY", Pane(ro, MonitorPane.Locks).Reason);
        Assert.Contains("CANCELQUERY", ro.OtherLoginsReason);
        Assert.Contains("CANCELQUERY", ro.TerminateReason);
        Assert.True(ro.CanTerminate && ro.CanCancelRequest); // own sessions always
        var cancel = CockroachDbActivity.Capabilities(Probe(admin: false, cancel: true));
        Assert.Null(cancel.OtherLoginsReason);
        Assert.Contains("admin", cancel.TerminateReason);
        var noStats = CockroachDbActivity.Capabilities(Probe(stats: false));
        Assert.False(Pane(noStats, MonitorPane.TopQueries).Available);
    }

    [Fact]
    public void A_server_without_a_column_the_monitor_reads_is_refused_with_the_column()
    {
        var refusal = CockroachDbActivity.StartRefusal(Probe(missing: ["cluster_locks.contended"]));
        Assert.Contains("cluster_locks.contended", refusal);
        Assert.Equal(CockroachDbActivity.RequiredColumns.Length, CockroachDbActivity.RequiredColumns.Distinct().Count());
    }

    // ---- the session list ----

    static CockroachDbActivity.SessionRaw S(string sid, string app, string user = "querithm", bool inTxn = false, long node = 1, string client = "10.0.0.1:5000") =>
        new(sid, node, user, client, app, "ACTIVE", inTxn);

    [Fact]
    public void A_waiter_is_blocked_by_the_holder_of_its_key_and_listed_first()
    {
        var sessions = new[] { S(Sid1, "holder", inTxn: true), S(Sid2, "waiter", inTxn: true), S(Sid3, "Querithm Monitor") };
        var queries = new[] { new CockroachDbActivity.QueryRaw(Sid2, Qid, "UPDATE t SET v = 2", 18, "executing", "app", 1500) };
        var txns = new[] { new CockroachDbActivity.TxnRaw(Sid1, "tx-h", 60_000), new CockroachDbActivity.TxnRaw(Sid2, "tx-w", 1_500) };
        var locks = new[]
        {
            new CockroachDbActivity.LockRaw("k1", "tx-h", true, 3_000, "app", "public", "t", "", "Exclusive"),
            new CockroachDbActivity.LockRaw("k1", "tx-w", false, 1_400, "app", "public", "t", "", "Exclusive"),
            new CockroachDbActivity.LockRaw("k2", "tx-gone", true, 10, "app", "public", "u", "", "Exclusive"), // no live session
        };
        var (rows, texts, total) = CockroachDbActivity.BuildSessions(sessions, queries, txns, locks, 100, null);
        Assert.Equal(3, total);
        Assert.Equal([Sid2, Sid1, Sid3], rows.Select(r => r.Key.Instance));
        var w = rows[0];
        Assert.Equal([CockroachDbActivity.IdOf(Sid1)], w.BlockedBy);
        Assert.Equal(("active", "lock: Exclusive", "app.public.t", 1_400L), (w.Status, w.WaitType, w.WaitResource, w.WaitMs));
        Assert.Equal((Qid, 1500L, "executing", "app"), (w.StatementStart, w.ElapsedMs, w.Command, w.Database));
        Assert.Equal("UPDATE t SET v = 2", texts[w.TextId!]);
        var h = rows[1];
        Assert.Equal(("idle in transaction", 1, 60_000L), (h.Status, h.OpenTx, h.TxElapsedMs));
        Assert.Empty(h.BlockedBy);
        Assert.Null(h.StatementStart);
        Assert.Equal(("idle", 0), (rows[2].Status, rows[2].OpenTx));
        Assert.All(rows, r => Assert.True(r.IsUserSession && r.BackendType == "node 1"));
    }

    [Fact]
    public void Internal_sessions_are_not_user_sessions_and_a_transaction_does_not_block_itself()
    {
        var sessions = new[] { S(Sid1, "$ internal-create-stats", user: "node", client: "<admin>"), S(Sid2, "$ cockroach sql") };
        var txns = new[] { new CockroachDbActivity.TxnRaw(Sid2, "tx", 5) };
        var locks = new[] { new CockroachDbActivity.LockRaw("k", "tx", true, 5, null, null, null, null, "Exclusive"), new CockroachDbActivity.LockRaw("k", "tx", false, 5, null, null, null, null, "Exclusive") };
        var (rows, _, _) = CockroachDbActivity.BuildSessions(sessions, [], txns, locks, 100, null);
        var internalRow = rows.Single(r => r.Key.Instance == Sid1);
        Assert.False(internalRow.IsUserSession);
        Assert.StartsWith("internal", internalRow.BackendType);
        Assert.True(rows.Single(r => r.Key.Instance == Sid2).IsUserSession); // the CLI is a client
        Assert.All(rows, r => Assert.Empty(r.BlockedBy));
        Assert.True(CockroachDbActivity.IsInternal("root", "<admin>"));
        Assert.True(CockroachDbActivity.IsInternal("node", "10.0.0.1:5000"));
        // A client may name itself "$ internal-…": its session stays a user's, and killable.
        Assert.True(CockroachDbActivity.BuildSessions([S(Sid3, "$ internal-fake")], [], null, null, 10, null).Rows.Single().IsUserSession);
    }

    [Fact]
    public void A_database_filter_keeps_idle_sessions_long_texts_say_so_and_the_cap_truncates()
    {
        var sessions = new[] { S(Sid1, "a"), S(Sid2, "b"), S(Sid3, "c") };
        var queries = new[]
        {
            new CockroachDbActivity.QueryRaw(Sid1, Qid, new string('x', 4096), 9_000, "executing", "other", 10),
            new CockroachDbActivity.QueryRaw(Sid2, Qid.Replace('1', '2'), "SELECT 1", 8, "executing", "app", 10),
        };
        var (rows, texts, _) = CockroachDbActivity.BuildSessions(sessions, queries, null, null, 100, "app");
        Assert.Equal([Sid2, Sid3], rows.Select(r => r.Key.Instance).Order());
        var (all, allTexts, _) = CockroachDbActivity.BuildSessions(sessions, queries, null, null, 100, null);
        Assert.Equal("First 4,096 of 9,000 characters.", all.Single(r => r.Key.Instance == Sid1).TextNote);
        var (capped, cappedTexts, total) = CockroachDbActivity.BuildSessions(sessions, queries, null, null, 1, null, 5_000);
        Assert.Single(capped);
        Assert.Equal(5_000, total);
        Assert.Single(cappedTexts); // only the shown row's text travels
        Assert.Equal(2, allTexts.Count);
        Assert.Single(texts);
        // A row the server sent with a malformed id is never listed (it could not be killed or keyed).
        Assert.Empty(CockroachDbActivity.BuildSessions([S("x", "bad")], [], null, null, 10, null).Rows);
    }

    [Fact]
    public void The_banner_counts_distinct_victims_per_blocker_asked_for()
    {
        var txns = new Dictionary<string, string> { ["h"] = Sid1, ["w1"] = Sid2, ["w2"] = Sid3 };
        var locks = new[]
        {
            new CockroachDbActivity.LockRaw("a", "h", true, 9_000, null, null, null, null, null),
            new CockroachDbActivity.LockRaw("a", "w1", false, 700, null, null, null, null, null),
            new CockroachDbActivity.LockRaw("b", "h", true, 9_000, null, null, null, null, null),
            new CockroachDbActivity.LockRaw("b", "w1", false, 300, null, null, null, null, null),
            new CockroachDbActivity.LockRaw("b", "w2", false, 900, null, null, null, null, null),
        };
        var blocking = CockroachDbActivity.Blocking(locks, txns);
        var s = Assert.Single(CockroachDbActivity.Summaries(blocking, [CockroachDbActivity.IdOf(Sid1), 42]));
        Assert.Equal((CockroachDbActivity.IdOf(Sid1), 2, 900L), (s.BlockerId, s.BlockedCount, s.MaxWaitMs));
        Assert.Empty(CockroachDbActivity.Summaries(blocking, [CockroachDbActivity.IdOf(Sid2)]));
    }

    // ---- the session over a fake connection ----

    static FakeResult Table((string, Type)[] cols, params object?[][] rows) => new([FakeResult.Table(cols, rows)]);

    static Task<FakeResult> Views(FakeDbCommand c)
    {
        var sql = c.CommandText;
        if (sql == CockroachDbActivitySession.SessionsSql)
            return Task.FromResult(Table([("s", typeof(string)), ("n", typeof(long)), ("u", typeof(string)), ("c", typeof(string)), ("a", typeof(string)), ("st", typeof(string)), ("tx", typeof(bool)), ("t", typeof(long))],
                [Sid1, 1L, "querithm", "1.2.3.4:1", "app", "ACTIVE", false, 1L]));
        if (sql == CockroachDbActivitySession.QueriesSql)
            return Task.FromResult(Table([("s", typeof(string)), ("q", typeof(string)), ("t", typeof(string)), ("l", typeof(long)), ("p", typeof(string)), ("d", typeof(string)), ("e", typeof(long))],
                [Sid1, Qid, "SELECT pg_sleep(5)", 18L, "executing", "app", 250L]));
        if (sql == CockroachDbActivitySession.TxnsSql)
            return Task.FromResult(Table([("s", typeof(string)), ("i", typeof(string)), ("a", typeof(long))], [Sid1, "tx1", 260L]));
        if (sql == CockroachDbActivitySession.ContendedLocksSql)
            return Task.FromResult(Table([("k", typeof(string)), ("t", typeof(string)), ("g", typeof(bool)), ("w", typeof(long)), ("d", typeof(string)), ("s", typeof(string)), ("tb", typeof(string)), ("i", typeof(string)), ("m", typeof(string))]));
        throw new InvalidOperationException("unexpected: " + sql);
    }

    [Fact]
    public async Task A_tick_reads_the_session_views_and_degrades_waits_metrics_and_io_with_their_reasons()
    {
        await using var conn = new FakeDbConnection((c, _) => Views(c));
        var tick = await Session().TickAsync(conn, new TickRequest(true, true, true, true, 1_000), CancellationToken.None);
        var row = Assert.Single(tick.Sessions!.Value!);
        Assert.Equal((Sid1, "active", Qid, 260L), (row.Key.Instance, row.Status, row.StatementStart, row.TxElapsedMs));
        Assert.Equal("SELECT pg_sleep(5)", tick.SessionTexts![row.TextId!]);
        Assert.Equal((PaneState.Degraded, CockroachDbActivity.WaitsReason), (tick.Waits!.State, tick.Waits.Reason));
        Assert.Equal((PaneState.Degraded, CockroachDbActivity.MetricsReason), (tick.Metrics!.State, tick.Metrics.Reason));
        Assert.Equal((PaneState.Degraded, CockroachDbActivity.IoReason), (tick.Io!.State, tick.Io.Reason));
        Assert.Equal(4, conn.Log.Count);
        var deadlocks = await Session().DeadlocksAsync(conn, 0, 1, 10, CancellationToken.None);
        Assert.Equal((PaneState.Degraded, CockroachDbActivity.DeadlocksReason), (deadlocks.State, deadlocks.Reason));
    }

    [Fact]
    public async Task Without_VIEWACTIVITY_a_tick_reads_no_transaction_or_lock_view_and_the_locks_pane_degrades()
    {
        await using var conn = new FakeDbConnection((c, _) => Views(c));
        var s = Session(Probe(admin: false, cancel: false, view: false, locks: false));
        var tick = await s.TickAsync(conn, new TickRequest(true, false, false, false, 1_000), CancellationToken.None);
        Assert.Single(tick.Sessions!.Value!);
        Assert.Equal([CockroachDbActivitySession.SessionsSql, CockroachDbActivitySession.QueriesSql], conn.Log);
        var locks = await s.LocksAsync(conn, 100, CancellationToken.None);
        Assert.Equal(PaneState.Degraded, locks.State);
        Assert.Contains("VIEWACTIVITY", locks.Reason);
        Assert.Equal(2, conn.Log.Count);
    }

    [Fact]
    public async Task Cancel_and_terminate_bind_the_ids_as_parameters_and_recheck_them_in_the_same_statement()
    {
        var seen = new List<(string Sql, object?[] Args)>();
        await using var conn = new FakeDbConnection((c, _) =>
        {
            seen.Add((c.CommandText, [.. c.Params.Select(p => p.Value)]));
            return Task.FromResult(c.CommandText.StartsWith("SELECT count(*)", StringComparison.Ordinal)
                ? Table([("n", typeof(long))], [1L])
                : new FakeResult(Affected: 0)); // Npgsql does not count CockroachDB's "CANCEL QUERIES 1"
        });
        var s = Session();
        var key = CockroachDbActivity.KeyOf(Sid1);
        Assert.Equal(KillOutcome.Done, (await s.CancelRequestAsync(conn, key, Qid, CancellationToken.None)).Outcome);
        Assert.Equal(KillOutcome.Done, (await s.TerminateSessionAsync(conn, key, CancellationToken.None)).Outcome);
        Assert.Equal(
            [(CockroachDbActivitySession.CancelCheckSql, Qid + "," + Sid1), (CockroachDbActivitySession.CancelSql, Qid + "," + Sid1),
             (CockroachDbActivitySession.TerminateCheckSql, Sid1), (CockroachDbActivitySession.TerminateSql, Sid1)],
            seen.Select(x => (x.Sql, string.Join(",", x.Args))));
        foreach (var (sql, _) in seen)
        {
            Assert.DoesNotContain(Sid1, sql);
            Assert.DoesNotContain(Qid, sql);
            Assert.Contains("session_id <> current_setting('session_id')", sql); // never the connection running the kill
            Assert.Contains("client_address NOT IN ('', '<admin>')", sql); // never an internal session
            Assert.Contains("user_name <> 'node'", sql);
        }
        Assert.StartsWith("CANCEL QUERIES IF EXISTS SELECT query_id FROM crdb_internal.cluster_queries", CockroachDbActivitySession.CancelSql);
        Assert.StartsWith("CANCEL SESSIONS IF EXISTS SELECT session_id FROM crdb_internal.cluster_sessions", CockroachDbActivitySession.TerminateSql);
        Assert.Contains("query_id = $1 AND session_id = $2", CockroachDbActivitySession.CancelSql);
        Assert.Contains("session_id = $1 AND session_end IS NULL", CockroachDbActivitySession.TerminateSql);
    }

    [Fact]
    public async Task A_target_that_no_longer_matches_is_not_cancelled_at_all()
    {
        await using var conn = new FakeDbConnection((c, _) => Task.FromResult(c.CommandText.StartsWith("CANCEL", StringComparison.Ordinal)
            ? throw new InvalidOperationException("no cancel may be sent")
            : c.CommandText == CockroachDbActivitySession.WhyNotSql ? Table([("l", typeof(long)), ("r", typeof(long))], [0L, 0L]) : Table([("n", typeof(long))], [0L])));
        var key = CockroachDbActivity.KeyOf(Sid1);
        Assert.Equal(KillOutcome.Gone, (await Session().TerminateSessionAsync(conn, key, CancellationToken.None)).Outcome);
        Assert.Equal(KillOutcome.Gone, (await Session().CancelRequestAsync(conn, key, Qid, CancellationToken.None)).Outcome);
        Assert.DoesNotContain(conn.Log, l => l.StartsWith("CANCEL", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_inconsistent_or_malformed_key_sends_nothing()
    {
        await using var conn = new FakeDbConnection((_, _) => throw new InvalidOperationException("nothing may run"));
        var s = Session();
        var key = CockroachDbActivity.KeyOf(Sid1);
        Assert.Equal("invalid", (await s.TerminateSessionAsync(conn, key with { Id = key.Id ^ 1 }, CancellationToken.None)).Code);
        Assert.Equal("invalid", (await s.TerminateSessionAsync(conn, new SessionKey { Id = 5, Instance = "5; CANCEL SESSIONS" }, CancellationToken.None)).Code);
        Assert.Equal("invalid", (await s.CancelRequestAsync(conn, key, null, CancellationToken.None)).Code);
        Assert.Equal("invalid", (await s.CancelRequestAsync(conn, key, "'; DROP TABLE t; --", CancellationToken.None)).Code);
        Assert.True((await s.KillPreviewAsync(conn, key with { Id = 1 }, CancellationToken.None)).SessionEnded);
        Assert.Empty(conn.Log);
    }

    [Theory]
    [InlineData(0L, 0L, KillOutcome.Gone)]
    [InlineData(1L, 1L, KillOutcome.StatementFinished)]
    [InlineData(1L, 0L, KillOutcome.NoRunningQuery)]
    public async Task A_cancel_that_cancelled_nothing_says_why_from_a_read(long live, long running, KillOutcome expected)
    {
        await using var conn = new FakeDbConnection((c, _) => Task.FromResult(c.CommandText == CockroachDbActivitySession.WhyNotSql
            ? Table([("l", typeof(long)), ("r", typeof(long))], [live, running])
            : Table([("n", typeof(long))], [0L])));
        var r = await Session().CancelRequestAsync(conn, CockroachDbActivity.KeyOf(Sid1), Qid, CancellationToken.None);
        Assert.Equal(expected, r.Outcome);
        Assert.Equal([CockroachDbActivitySession.CancelCheckSql, CockroachDbActivitySession.WhyNotSql], conn.Log);
    }

    [Fact]
    public async Task A_preview_without_VIEWACTIVITY_cannot_judge_the_rollback_and_asks_for_the_long_confirm()
    {
        await using var conn = new FakeDbConnection((c, _) => Task.FromResult(c.CommandText == CockroachDbActivitySession.SessionTxnSql
            ? Table([("t", typeof(bool)), ("i", typeof(string))], [true, "SERIALIZABLE"])
            : Table([("a", typeof(long))], [123L])));
        var key = CockroachDbActivity.KeyOf(Sid1);
        var blind = await Session(Probe(admin: false, view: false, locks: false)).KillPreviewAsync(conn, key, CancellationToken.None);
        Assert.Equal((RollbackRisk.Unknown, 1, (long?)null), (blind.Risk, blind.TxCount, blind.TxElapsedMs));
        Assert.True(KillRisk.NeedsLongRollbackConfirm(KillRisk.Classify(blind)));
        var seen = await Session().KillPreviewAsync(conn, key, CancellationToken.None);
        Assert.Equal((1, 123L, (bool?)null), (seen.TxCount, seen.TxElapsedMs, seen.HasWrites));
        Assert.Equal(RollbackRisk.Low, KillRisk.Classify(seen));
    }

    [Fact]
    public void Top_query_counters_are_mean_times_count_and_keyed_per_hour_fingerprint_plan_and_app()
    {
        var a = CockroachDbActivitySession.Counter("17ba463009772bb5", "b8d9fb7c8f769c6a", "bc5c7fc0a4b3915c", "app", "2026-12-08 20:00:00+00", "querithm", 4, 0.025, 2, 3000);
        Assert.Equal(("17ba463009772bb5", "17ba463009772bb5", "querithm", 4L), (a.QueryHash, a.TextKey, a.Database, a.Execs));
        Assert.Equal(100, a.DurationMs, 6);
        Assert.Equal((8L, 12_000L, (double?)null), (a.Rows, a.LogicalReads, a.CpuMs));
        var nextHour = CockroachDbActivitySession.Counter("17ba463009772bb5", "b8d9fb7c8f769c6a", "bc5c7fc0a4b3915c", "app", "2026-12-08 21:00:00+00", "querithm", 1, 0.025, 2, 3000);
        var otherApp = CockroachDbActivitySession.Counter("17ba463009772bb5", "b8d9fb7c8f769c6a", "bc5c7fc0a4b3915c", "cli", "2026-12-08 20:00:00+00", "querithm", 1, 0.025, 2, 3000);
        Assert.Equal(3, new[] { a.Entry, nextHour.Entry, otherApp.Entry }.Distinct().Count());
        Assert.Contains("aggregated_ts > $1", CockroachDbActivitySession.TopQueriesSql);
        Assert.Contains("app_name NOT LIKE '$ internal%' AND app_name NOT LIKE '$$ %'", CockroachDbActivitySession.TopQueriesSql);
    }

    [Fact]
    public async Task Top_query_texts_are_asked_for_by_valid_fingerprints_only_as_a_parameter()
    {
        object? bound = null;
        var serverNow = new DateTime(2026, 12, 9, 10, 0, 0, DateTimeKind.Utc);
        await using var conn = new FakeDbConnection((c, _) =>
        {
            // The window start comes from the server's clock, then is bound (review: a skewed client clock moved it).
            if (c.CommandText == CockroachDbActivitySession.WindowStartSql) return Task.FromResult(Table([("t", typeof(DateTime))], [serverNow]));
            bound = c.Params[0].Value;
            Assert.Equal(serverNow, c.Params[1].Value);
            return Task.FromResult(Table([("f", typeof(string)), ("q", typeof(string)), ("d", typeof(string))], ["17ba463009772bb5", "SELECT _", "querithm"]));
        });
        var texts = await Session().TopQueryTextsAsync(conn, ["17ba463009772bb5", "x'; --", "17BA463009772BB5"], CancellationToken.None);
        Assert.Equal(["17ba463009772bb5"], (string[])bound!);
        Assert.Equal(new TopQueryText("SELECT _", "querithm"), texts["17ba463009772bb5"]);
        await using var none = new FakeDbConnection((_, _) => throw new InvalidOperationException("nothing may run"));
        Assert.Empty(await Session().TopQueryTextsAsync(none, ["bad"], CancellationToken.None));
    }

    // Review of the monitor: a node the gateway cannot reach adds an error row with no session_id / query_id to the
    // fan-out views, and a contended lock without a holder has no txn_id. The sessions read keeps that row, first (so a
    // LIMIT never cuts it), to name the node; the other reads leave such rows out on the server.
    [Fact]
    public void Rows_without_ids_are_named_or_left_out_never_read_as_sessions()
    {
        Assert.Contains("ORDER BY session_id IS NULL DESC", CockroachDbActivitySession.SessionsSql);
        Assert.Contains("count(session_id) OVER ()", CockroachDbActivitySession.SessionsSql);
        Assert.Contains("session_id IS NOT NULL AND query_id IS NOT NULL", CockroachDbActivitySession.QueriesSql);
        Assert.Contains("txn_id IS NOT NULL AND lock_key IS NOT NULL", CockroachDbActivitySession.ContendedLocksSql);
        Assert.Contains("txn_id IS NOT NULL AND lock_key IS NOT NULL", CockroachDbActivity.BannerLocksSql);
    }

    // Review round 2: a down node's error row (no session_id) names the node in a truncated pane, so the list is never
    // taken for every session; the total counts sessions only.
    [Fact]
    public async Task A_node_that_does_not_answer_is_named_and_the_list_is_not_complete()
    {
        await using var conn = new FakeDbConnection((c, _) => c.CommandText == CockroachDbActivitySession.SessionsSql
            ? Task.FromResult(Table([("s", typeof(string)), ("n", typeof(long)), ("u", typeof(string)), ("c", typeof(string)), ("a", typeof(string)), ("st", typeof(string)), ("tx", typeof(bool)), ("t", typeof(long))],
                [Sid1, 1L, "querithm", "1.2.3.4:1", "app", "ACTIVE", false, 1L],
                [null, 3L, null, null, null, null, null, 1L]))
            : Views(c));
        var tick = await Session().TickAsync(conn, new TickRequest(true, false, false, false, 1_000), CancellationToken.None);
        Assert.Equal(PaneState.Truncated, tick.Sessions!.State);
        Assert.Equal(Sid1, Assert.Single(tick.Sessions.Value!).Key.Instance);
        Assert.Equal(CockroachDbActivitySession.UnreachableNote([3]), tick.Sessions.Reason);
        Assert.Contains("node 3", tick.Sessions.Reason);
        Assert.Equal(1, tick.Sessions.Total);
    }

    // Review round 2: a server error on a working connection is that pane's error; one that broke the connection
    // propagates, so the monitor reconnects at once.
    [Fact]
    public async Task A_server_error_is_the_pane_s_error_on_a_working_connection_and_propagates_from_a_broken_one()
    {
        var timeout = new Npgsql.PostgresException("canceling statement due to statement timeout", "ERROR", "ERROR", "57014");
        await using var open = new FakeDbConnection((_, _) => throw timeout);
        var tick = await Session().TickAsync(open, new TickRequest(true, false, false, false, 1_000), CancellationToken.None);
        Assert.Equal(PaneState.Error, tick.Sessions!.State);
        Assert.Contains("statement_timeout", tick.Sessions.Reason);
        Assert.Equal(PaneState.Error, (await Session().LocksAsync(open, 100, CancellationToken.None)).State);
        // Top queries: a statement timeout is the cluster being busy, said as a degraded pane, not an error (lead review).
        var top = await Session().TopQueriesAsync(open, CancellationToken.None);
        Assert.Equal((PaneState.Degraded, CockroachDbActivitySession.TopQueriesTimeoutReason), (top.State, top.Reason));
        var denied = new Npgsql.PostgresException("permission denied", "ERROR", "ERROR", "42501");
        await using var refused = new FakeDbConnection((_, _) => throw denied);
        Assert.Equal(PaneState.Error, (await Session().TopQueriesAsync(refused, CancellationToken.None)).State);
        FakeDbConnection? broken = null;
        broken = new FakeDbConnection((_, _) => { broken!.Break(); throw new Npgsql.PostgresException("terminating connection", "FATAL", "FATAL", "57P01"); });
        await using var _ = broken;
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => Session().TickAsync(broken, new TickRequest(true, false, false, false, 1_000), CancellationToken.None));
    }
}
