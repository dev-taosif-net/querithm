using System.Data.Common;
using Npgsql;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Providers.Postgres.CockroachDb;

namespace Querithm.Tests.Integration;

/// <summary>
/// Phase D6: the CockroachDB activity monitor against the pinned single node (QUERITHM_IT=1, TestCockroach). The provider
/// is driven directly on its own connections: a holder with an open transaction, a waiter blocked on the holder's row, and
/// the monitor connection that sees both, their locks and the blocking, previews and kills them with the identity re-checked
/// on the server. The least-privileged user sees its own sessions only and is told why. The last test runs the whole
/// monitor over RPC and needs <c>CockroachDbProvider.Activity</c> wired (it fails with "unsupported" until it is).
/// </summary>
[Collection("cockroach")]
public sealed class CockroachDbActivityTests
{
    static readonly CockroachDbProvider Provider = new();
    static readonly CockroachDbActivity Activity = new();

    static Task<DbConnection> OpenAsync(string user = "querithm") =>
        Provider.OpenAsync(TestCockroach.Profile(user: user), user == "querithm" ? TestCockroach.Password : TestCockroach.RoPassword, TestCockroach.Database, null, CancellationToken.None);

    static async Task ExecAsync(DbConnection c, string sql, int timeoutS = 30, CancellationToken ct = default)
    {
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = timeoutS;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    static async Task<object?> ScalarAsync(DbConnection c, string sql, params object[] args)
    {
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var a in args) cmd.Parameters.Add(new NpgsqlParameter { Value = a });
        return await cmd.ExecuteScalarAsync();
    }

    static async Task<string> SessionIdAsync(DbConnection c) => (string)(await ScalarAsync(c, "SHOW session_id"))!;

    /// <summary>The monitor's connection as ActivityMonitor prepares it.</summary>
    static async Task<(DbConnection Conn, IActivitySession Session)> MonitorAsync(string user = "querithm")
    {
        var c = await OpenAsync(user);
        Activity.PrepareMonitorConnection(c);
        await ExecAsync(c, Activity.MonitorSessionSetupSql);
        return (c, await Activity.ProbeAsync(c, CancellationToken.None));
    }

    static async Task<ActivityRow[]> SessionsAsync(IActivitySession s, DbConnection c, string? db = null)
    {
        var tick = await s.TickAsync(c, new TickRequest(true, true, true, true, 1_000, db), CancellationToken.None);
        Assert.True(tick.Sessions!.State is PaneState.Ok or PaneState.Truncated, tick.Sessions.Reason);
        return tick.Sessions.Value!;
    }

    /// <summary>Ticks until <paramref name="until"/> holds (15 s at most).</summary>
    static async Task<ActivityRow[]> WaitForAsync(IActivitySession s, DbConnection c, Func<ActivityRow[], bool> until)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        ActivityRow[] rows;
        do
        {
            rows = await SessionsAsync(s, c);
            if (until(rows)) return rows;
            await Task.Delay(200);
        } while (DateTime.UtcNow < deadline);
        throw new TimeoutException("No matching tick: " + string.Join(" | ", rows.Select(r => $"{r.Key.Instance} {r.Program} {r.Status} {r.WaitType} by={string.Join(',', r.BlockedBy)}")));
    }

    [IntegrationFact]
    public async Task Identity_is_the_session_id_and_the_token_its_cancel_key_pid()
    {
        await using var c = await OpenAsync();
        var key = await Activity.IdentityAsync(c, CancellationToken.None);
        Assert.Equal(await SessionIdAsync(c), key.Instance);
        Assert.True(CockroachDbActivity.IsConsistent(key));
        Assert.True(Activity.IsValidInstance(key.Instance));
        // Measured: Npgsql's ProcessID is the pg_backend_pid cluster_sessions shows for the connection.
        var pid = Convert.ToInt64(await ScalarAsync(c, "SELECT pg_backend_pid FROM crdb_internal.cluster_sessions WHERE session_id = $1", key.Instance));
        Assert.Equal(pid.ToString(System.Globalization.CultureInfo.InvariantCulture), Activity.ConnectionToken(c));
        await using var other = await OpenAsync();
        Assert.NotEqual(key, await Activity.IdentityAsync(other, CancellationToken.None));
    }

    [IntegrationFact]
    public async Task A_blocked_waiter_its_holder_their_locks_the_banner_a_preview_and_guarded_cancel_and_terminate()
    {
        var s = TestCockroach.NewSchema();
        await using var setup = await OpenAsync();
        await ExecAsync(setup, $"CREATE SCHEMA {s}; CREATE TABLE {s}.t (id INT8 PRIMARY KEY, v INT8); INSERT INTO {s}.t VALUES (1, 0), (2, 0)");
        var holder = await OpenAsync();
        var waiter = await OpenAsync();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        Task? waiting = null;
        try
        {
            await ExecAsync(holder, "SET application_name = 'qm-holder'");
            await ExecAsync(waiter, "SET application_name = 'qm-waiter'");
            var (h, w) = (CockroachDbActivity.KeyOf(await SessionIdAsync(holder)), CockroachDbActivity.KeyOf(await SessionIdAsync(waiter)));
            await ExecAsync(holder, "BEGIN");
            await ExecAsync(holder, $"UPDATE {s}.t SET v = 1 WHERE id = 1");
            waiting = ExecAsync(waiter, $"UPDATE {s}.t SET v = 2 WHERE id = 1", 90, stop.Token);

            var (mon, session) = await MonitorAsync();
            await using var _ = mon;
            Assert.Null(session.StartRefusal);
            var caps = session.Capabilities;
            Assert.True(caps.AllSessionsVisible && caps.CanCancelRequest && caps.CanTerminate);
            Assert.Null(caps.OtherLoginsReason);
            Assert.StartsWith("CockroachDB 26.", caps.ServerVersion);
            Assert.Equal("querithm", caps.Login);
            Assert.Equal(await SessionIdAsync(mon), session.Self.Instance);

            var rows = await WaitForAsync(session, mon, r => r.Any(x => x.Key == w && x.BlockedBy.Contains(h.Id)));
            var wr = rows.Single(x => x.Key == w);
            Assert.Equal(("active", "qm-waiter", "querithm", true), (wr.Status, wr.Program, wr.Login, wr.IsUserSession));
            Assert.StartsWith(CockroachDbActivity.LockWaitPrefix, wr.WaitType);
            Assert.Contains($"{s}.t", wr.WaitResource);
            Assert.True(wr.WaitMs >= 0 && wr.ElapsedMs >= 0);
            Assert.True(Activity.IsValidStatementStart(wr.StatementStart!));
            Assert.Equal(TestCockroach.Database, wr.Database);
            Assert.StartsWith("node ", wr.BackendType);
            var hr = rows.Single(x => x.Key == h);
            Assert.Equal(("idle in transaction", 1), (hr.Status, hr.OpenTx));
            Assert.True(hr.TxElapsedMs >= 0);
            Assert.Null(hr.StatementStart);
            Assert.Contains(rows, x => x.Key == session.Self);
            // Blocked first, then its blocker.
            Assert.True(Array.FindIndex(rows, x => x.Key == w) < Array.FindIndex(rows, x => x.Key == h));
            // The panes CockroachDB has no source for say why.
            var tick = await session.TickAsync(mon, new TickRequest(true, true, true, true, 1_000), CancellationToken.None);
            Assert.Equal((PaneState.Degraded, CockroachDbActivity.WaitsReason), (tick.Waits!.State, tick.Waits.Reason));
            Assert.Equal((PaneState.Degraded, CockroachDbActivity.MetricsReason), (tick.Metrics!.State, tick.Metrics.Reason));
            Assert.Equal((PaneState.Degraded, CockroachDbActivity.IoReason), (tick.Io!.State, tick.Io.Reason));
            Assert.Equal(PaneState.Degraded, (await session.DeadlocksAsync(mon, 0, 1, 10, CancellationToken.None)).State);

            var locks = await session.LocksAsync(mon, 2_000, CancellationToken.None);
            Assert.Equal(PaneState.Ok, locks.State);
            Assert.Contains(locks.Value!, l => l.Key == h && l.Status == "granted" && l.Object == $"{s}.t" && l.Database == TestCockroach.Database);
            Assert.Contains(locks.Value!, l => l.Key == w && l.Status == "waiting" && l.Object == $"{s}.t");

            // The own-tab banner: the holder blocks one session.
            await using (var pool = await OpenAsync())
            {
                var (banner, why) = await Activity.BlockedByAsync(pool, [h.Id, 12345], CancellationToken.None);
                Assert.Null(why);
                var b = Assert.Single(banner!);
                Assert.Equal((h.Id, 1), (b.BlockerId, b.BlockedCount));
            }

            var preview = await session.KillPreviewAsync(mon, h, CancellationToken.None);
            Assert.Equal((false, 1), (preview.SessionEnded, preview.TxCount));
            Assert.True(preview.TxElapsedMs >= 0);
            var detail = await session.RequestDetailAsync(mon, w, CancellationToken.None);
            Assert.Contains($"UPDATE {s}.t", detail.Text);
            Assert.Equal("SERIALIZABLE", detail.IsolationLevel);

            // Cancel: a query id the dialog did not show is not cancelled; the shown one is, and the waiter stays connected.
            var stale = await session.CancelRequestAsync(mon, w, new string('0', 32), CancellationToken.None);
            Assert.Equal(KillOutcome.StatementFinished, stale.Outcome);
            var cancelled = await session.CancelRequestAsync(mon, w, wr.StatementStart, CancellationToken.None);
            Assert.True(cancelled.Outcome == KillOutcome.Done, cancelled.Message);
            var ex = await Assert.ThrowsAsync<PostgresException>(() => waiting);
            Assert.Equal("57014", ex.SqlState);
            Assert.Equal(1L, Convert.ToInt64(await ScalarAsync(waiter, "SELECT 1")));
            var again = await session.CancelRequestAsync(mon, w, wr.StatementStart, CancellationToken.None);
            Assert.Equal(KillOutcome.NoRunningQuery, again.Outcome);

            // Terminate: a key for a session that does not exist is gone; the holder is ended and its transaction rolled back.
            var nobody = CockroachDbActivity.KeyOf(new string('a', 32));
            Assert.Equal(KillOutcome.Gone, (await session.TerminateSessionAsync(mon, nobody, CancellationToken.None)).Outcome);
            Assert.Equal(KillOutcome.Refused, (await session.TerminateSessionAsync(mon, h with { Id = h.Id + 1 }, CancellationToken.None)).Outcome);
            var ended = await session.TerminateSessionAsync(mon, h, CancellationToken.None);
            Assert.True(ended.Outcome == KillOutcome.Done, ended.Message);
            await Assert.ThrowsAnyAsync<Exception>(() => ExecAsync(holder, "SELECT 1"));
            Assert.Equal(0L, Convert.ToInt64(await ScalarAsync(setup, $"SELECT v FROM {s}.t WHERE id = 1")));
            var after = await WaitForAsync(session, mon, r => r.All(x => x.Key != h));
            Assert.Contains(after, x => x.Key == w);
            Assert.True((await session.KillPreviewAsync(mon, h, CancellationToken.None)).SessionEnded);
        }
        finally
        {
            await stop.CancelAsync();
            if (waiting != null) try { await waiting; } catch { /* cancelled */ }
            await holder.DisposeAsync();
            await waiter.DisposeAsync();
            await ExecAsync(setup, $"DROP SCHEMA {s} CASCADE");
        }
    }

    [IntegrationFact]
    public async Task The_monitor_never_ends_its_own_session_or_an_internal_one()
    {
        var (mon, session) = await MonitorAsync();
        await using var _ = mon;
        var own = await session.TerminateSessionAsync(mon, session.Self, CancellationToken.None);
        Assert.Equal(KillOutcome.Gone, own.Outcome);
        Assert.Equal(1L, Convert.ToInt64(await ScalarAsync(mon, "SELECT 1")));
        var rows = await SessionsAsync(session, mon);
        foreach (var inner in rows.Where(r => !r.IsUserSession).Take(3))
        {
            Assert.Equal(KillOutcome.Gone, (await session.TerminateSessionAsync(mon, inner.Key, CancellationToken.None)).Outcome);
            Assert.Contains("internal", inner.BackendType);
        }
    }

    [IntegrationFact]
    public async Task Top_queries_are_the_statement_statistics_of_the_last_two_hours_with_their_text()
    {
        var s = TestCockroach.NewSchema();
        await using var c = await OpenAsync();
        await ExecAsync(c, $"CREATE SCHEMA {s}; CREATE TABLE {s}.tq (id INT8 PRIMARY KEY)");
        try
        {
            var (mon, session) = await MonitorAsync();
            await using var _ = mon;
            // The other suites' statements are dropped first (the fixture's statistics, no test's data). CockroachDB keeps 7,500
            // statements in memory until its next flush and discards every new one past that, so a run here may never be
            // counted; and with 6,000-15,000 kept a read took 2.3-3.2 s idle and never ended within the monitor's 5 s under
            // load, which failed this test (CI 2026-12-22). Each statement keeps the monitor's 5 s here; a refused one is tried again.
            await ExecAsync(c, "SET allow_unsafe_internals = true; SELECT crdb_internal.reset_sql_stats(); RESET allow_unsafe_internals");
            // The driver has no limit of its own on this connection.
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(150));
            for (var i = 0; i < 5; i++) await ScalarAsync(c, $"SELECT count(*) FROM {s}.tq WHERE id > $1", (long)i);
            // Measured: a run reaches statement_statistics about half a second after it ends (CockroachDB ingests them in batches).
            async Task<(PaneResult<TopQueryRead> Read, List<TopQueryCounter> Mine)> MineAsync(long atLeast)
            {
                var deadline = DateTime.UtcNow.AddSeconds(60);
                while (true)
                {
                    var read = await session.TopQueriesAsync(mon, limit.Token);
                    if (read.Value == null)
                    {
                        // A pane without rows (an error or a degraded read) says why; the test reports it rather than failing on null.
                        Assert.True(DateTime.UtcNow <= deadline, $"top queries: {read.State} {read.Reason}");
                        await Task.Delay(250);
                        continue;
                    }
                    IReadOnlyDictionary<string, TopQueryText> texts;
                    try { texts = await session.TopQueryTextsAsync(mon, [.. read.Value.Entries.Select(e => e.TextKey).Distinct()], limit.Token); }
                    catch (PostgresException e) when (e.SqlState == "57014" && DateTime.UtcNow <= deadline) { continue; } // the same 5 s
                    var mine = read.Value.Entries.Where(e => texts.GetValueOrDefault(e.TextKey)?.Text?.StartsWith($"SELECT count(*) FROM {s}.tq", StringComparison.Ordinal) == true).ToList();
                    if (mine.Sum(e => e.Execs) >= atLeast || DateTime.UtcNow > deadline) return (read, mine);
                    await Task.Delay(250);
                }
            }
            var (first, mine) = await MineAsync(5);
            Assert.Equal((PaneState.Ok, CockroachDbActivity.TopQueriesNote), (first.State, first.Reason));
            Assert.True(first.Value!.Full);
            Assert.Equal(5, mine.Sum(e => e.Execs));
            Assert.All(mine, e => Assert.True(e.DurationMs > 0 && e.CpuMs == null && e.Database == TestCockroach.Database && e.Rows == e.Execs));
            // One more run counts on a later read: the current hour's totals grow (the tracker's delta).
            await ScalarAsync(c, $"SELECT count(*) FROM {s}.tq WHERE id > $1", 9L);
            Assert.Equal(6, (await MineAsync(6)).Mine.Sum(e => e.Execs));
        }
        finally { await ExecAsync(c, $"DROP SCHEMA {s} CASCADE"); }
    }

    [IntegrationFact]
    public async Task Without_VIEWACTIVITY_a_user_sees_its_own_sessions_and_is_told_why()
    {
        var (mon, session) = await MonitorAsync("querithm_ro");
        await using var _ = mon;
        await using var other = await OpenAsync(); // the admin's session: hidden from querithm_ro
        await using var own = await OpenAsync("querithm_ro");
        var caps = session.Capabilities;
        Assert.Null(session.StartRefusal);
        Assert.False(caps.AllSessionsVisible);
        Assert.Contains("VIEWACTIVITY", caps.SessionsReason);
        Assert.Contains("CANCELQUERY", caps.OtherLoginsReason);
        Assert.False(caps.Panes.Single(p => p.Pane == MonitorPane.Locks).Available);
        Assert.Equal(PaneState.Degraded, (await session.LocksAsync(mon, 100, CancellationToken.None)).State);
        var ownKey = await Activity.IdentityAsync(own, CancellationToken.None);
        var adminKey = await Activity.IdentityAsync(other, CancellationToken.None);
        var rows = await SessionsAsync(session, mon);
        Assert.All(rows, r => Assert.Equal("querithm_ro", r.Login));
        Assert.Contains(rows, r => r.Key == ownKey);
        Assert.Contains(rows, r => r.Key == session.Self);
        Assert.DoesNotContain(rows, r => r.Key == adminKey);
        var (banner, why) = await Activity.BlockedByAsync(own, [session.Self.Id], CancellationToken.None);
        Assert.Null(banner);
        Assert.Contains("VIEWACTIVITY", why);
        // A user may always end its own sessions: the other connection's session is ended.
        var ended = await session.TerminateSessionAsync(mon, ownKey, CancellationToken.None);
        Assert.True(ended.Outcome == KillOutcome.Done, $"{ended.Outcome} {ended.Code} {ended.Message}");
        // Another user's session cannot (the server refuses; nothing is retried).
        var refused = await session.TerminateSessionAsync(mon, adminKey, CancellationToken.None);
        Assert.NotEqual(KillOutcome.Done, refused.Outcome);
        Assert.Equal(1L, Convert.ToInt64(await ScalarAsync(other, "SELECT 1")));
    }

    /// <summary>End to end over RPC: needs <c>CockroachDbProvider.Activity</c> wired and its Monitor refusal lifted.</summary>
    [IntegrationFact]
    public async Task The_monitor_runs_over_rpc_and_a_guarded_terminate_ends_a_holder()
    {
        await using var h = TestCockroach.NewHost();
        var (p, sid) = await TestCockroach.OpenAsync(h);
        var s = TestCockroach.NewSchema();
        await using var setup = await OpenAsync();
        await ExecAsync(setup, $"CREATE SCHEMA {s}; CREATE TABLE {s}.t (id INT8 PRIMARY KEY, v INT8); INSERT INTO {s}.t VALUES (1, 0)");
        var holder = await OpenAsync();
        try
        {
            var hk = CockroachDbActivity.KeyOf(await SessionIdAsync(holder));
            await ExecAsync(holder, "BEGIN");
            await ExecAsync(holder, $"UPDATE {s}.t SET v = 1 WHERE id = 1");
            // The tab dials on its first run: its pool connection registers its CockroachDB session id.
            Assert.Equal(ExecState.Done, (await h.RunAsync(sid, "SELECT 1")).Done.State);
            var m = await h.Rpc.MonitorStart(new MonitorStartParams { ProfileId = p.Id, IntervalMs = 1_000 });
            Assert.Equal(Engine.CockroachDb, m.Engine);
            var deadline = DateTime.UtcNow.AddSeconds(30);
            MonitorSnapshot? snap = null;
            while (DateTime.UtcNow < deadline && (snap = h.Notifier.Of<MonitorSnapshot>().LastOrDefault(x => x.MonitorId == m.MonitorId
                       && x.Sessions?.Any(r => r.Key == hk) == true && x.Sessions.Any(r => r.QuerithmKind == "pool"))) == null)
                await Task.Delay(100);
            Assert.NotNull(snap);
            Assert.Contains(snap.Status, x => x.Pane == MonitorPane.Sessions && x.State == PaneState.Ok);
            Assert.Contains(snap.Sessions!, r => r.QuerithmKind == "monitor");
            Assert.Contains(snap.Status, x => x.Pane == MonitorPane.Waits && x.State == PaneState.Degraded);
            // The Querithm tab's own connection is refused; the holder is ended.
            var tabRow = snap.Sessions!.First(r => r.QuerithmKind == "pool");
            var mine = await h.Rpc.MonitorKill(new MonitorKillParams { MonitorId = m.MonitorId, Target = tabRow.Key, Mode = KillMode.TerminateSession, ConfirmedKill = true });
            Assert.Equal(KillOutcome.Refused, mine.Outcome);
            var done = await h.Rpc.MonitorKill(new MonitorKillParams { MonitorId = m.MonitorId, Target = hk, Mode = KillMode.TerminateSession, ConfirmedKill = true, ConfirmedLongRollback = true });
            Assert.True(done.Outcome == KillOutcome.Done, done.Message);
            await Assert.ThrowsAnyAsync<Exception>(() => ExecAsync(holder, "SELECT 1"));
            await h.Rpc.MonitorStop(new MonitorRef { MonitorId = m.MonitorId });
        }
        finally
        {
            await holder.DisposeAsync();
            await ExecAsync(setup, $"DROP SCHEMA {s} CASCADE");
        }
    }
}
