using MySqlConnector;
using Querithm.Contract;
using static Querithm.Tests.Integration.TiDbIntegrationTests;
using TiHost = Querithm.Tests.Integration.TiDbIntegrationTests.Host;

namespace Querithm.Tests.Integration;

/// <summary>
/// Phase D7 activity monitor on TiDB (QUERITHM_IT=1, the pinned 8.5.8 single server; the cluster case also needs
/// QUERITHM_IT_TIDB_CLUSTER=1): sessions from CLUSTER_PROCESSLIST with their open transactions, pessimistic lock waits as
/// blocking chains and locks, statement-summary top queries, and identity-checked cancel and terminate.
/// </summary>
[Collection("monitor-tidb")]
public sealed class TiDbMonitorTests
{
    internal sealed class Rig(int port = Port) : IAsyncDisposable
    {
        public TiHost H { get; } = new();
        public Profile P { get; private set; } = null!;
        public string Sid { get; private set; } = "";
        readonly List<MySqlConnection> _foreign = [];

        public async Task InitAsync()
        {
            await ExecAsync($"CREATE DATABASE IF NOT EXISTS {Db}", port, null);
            await ExecAsync("CREATE TABLE IF NOT EXISTS mon_it (id INT PRIMARY KEY, v INT); INSERT IGNORE INTO mon_it VALUES (1, 1), (2, 2), (3, 3);", port);
            P = await H.Rpc.ProfileSave(ProfileFor(port: port));
            Sid = (await H.Rpc.SessionOpen(new SessionOpenParams { ProfileId = P.Id, Secret = TestHost.TiDbPassword })).SessionId;
        }

        public async Task<MySqlConnection> ForeignAsync(int? on = null)
        {
            var c = new MySqlConnection(Cs(on ?? port));
            await c.OpenAsync();
            _foreign.Add(c);
            return c;
        }

        public async Task<MonitorSnapshot> WaitSnapshotAsync(string monitorId, Func<MonitorSnapshot, bool> until, int timeoutMs = 30_000)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                var hit = H.Notifier.Of<MonitorSnapshot>().LastOrDefault(s => s.MonitorId == monitorId && until(s));
                if (hit != null) return hit;
                await Task.Delay(100);
            }
            var last = H.Notifier.Of<MonitorSnapshot>().LastOrDefault(s => s.MonitorId == monitorId);
            throw new TimeoutException($"No matching snapshot; last: {string.Join(", ", last?.Status.Select(s => $"{s.Pane}={s.State}:{s.Reason}") ?? [])}; " +
                $"error {last?.ConnectionError}; sessions {string.Join(" | ", last?.Sessions?.Select(r => $"{r.Key.Id}/{r.Key.Instance} {r.Status} {r.Command} {r.WaitType} blockedBy={string.Join(',', r.BlockedBy)}") ?? [])}");
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var c in _foreign) try { await c.DisposeAsync(); } catch { /* killed */ }
            await H.DisposeAsync();
        }
    }

    internal static async Task ExecOnAsync(MySqlConnection c, string sql, int timeoutS = 0)
    {
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = timeoutS; // no driver timeout: its cancel would break a TiDB connection (§16 "TiDB cancel")
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>The id TiDB knows the connection by (past 2^31 on a cluster, so not the driver's ServerThread).</summary>
    internal static async Task<long> IdAsync(MySqlConnection c)
    {
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT CONNECTION_ID()";
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    [IntegrationFact]
    public async Task Blocking_chains_locks_metrics_top_queries_and_a_guarded_terminate()
    {
        await using var rig = new Rig();
        await rig.InitAsync();
        var holder = await rig.ForeignAsync();
        var victim = await rig.ForeignAsync();
        var (holderId, victimId) = (await IdAsync(holder), await IdAsync(victim));
        await ExecOnAsync(holder, "START TRANSACTION; UPDATE mon_it SET v = v + 1 WHERE id = 1;");
        // A change to the row: TiDB takes no lock for an UPDATE that leaves a row as it is (measured), so it would not wait.
        var victimDone = Task.Run(() => ExecOnAsync(victim, "SET SESSION innodb_lock_wait_timeout = 40; UPDATE mon_it SET v = v + 10 WHERE id = 1;"));

        Assert.True((await rig.H.Rpc.SessionCapabilities(new SessionRef { SessionId = rig.Sid })).Monitor.Available);
        var m = await rig.H.Rpc.MonitorStart(new MonitorStartParams
        {
            ProfileId = rig.P.Id, IntervalMs = 1_000, Panes = [MonitorPane.Sessions, MonitorPane.Locks, MonitorPane.Metrics, MonitorPane.TopQueries, MonitorPane.Waits, MonitorPane.Io],
        });
        Assert.Equal(Engine.TiDb, m.Engine);
        var snap = await rig.WaitSnapshotAsync(m.MonitorId, s => s.Sessions?.Any(r => r.Key.Id == victimId && r.BlockedBy.Contains(holderId)) == true);
        var v = snap.Sessions!.Single(r => r.Key.Id == victimId);
        Assert.Equal("lock:LockWaiting", v.WaitType);
        Assert.Equal(64, v.StatementStart?.Length); // the running statement's digest
        var h = snap.Sessions!.Single(r => r.Key.Id == holderId);
        Assert.Equal("idle in transaction", h.Status);
        Assert.Contains(":", h.Key.Instance); // the TiDB server's address
        Assert.True(h.TxElapsedMs >= 0);

        // The own-tab banner's read on the server (bounded by its MAX_EXECUTION_TIME hint): the holder blocks one session.
        await using (var banner = new MySqlConnection(Cs()))
        {
            await banner.OpenAsync();
            var (blocked, why) = await new Querithm.Providers.MySql.TiDbActivity().BlockedByAsync(banner, [holderId], CancellationToken.None);
            Assert.Null(why);
            Assert.Equal((holderId, 1), (Assert.Single(blocked!).BlockerId, blocked![0].BlockedCount));
        }
        var locks = await rig.WaitSnapshotAsync(m.MonitorId, s => s.Locks?.Any(l => l.Key.Id == victimId && l.Status == "waiting") == true);
        Assert.Contains(locks.Locks!, l => l.Key.Id == holderId && l.Status == "granted" && l.Object?.StartsWith("mon_it") == true && l.Database == Db);
        var metrics = await rig.WaitSnapshotAsync(m.MonitorId, s => s.Metrics?.Values.Any(x => x.Key == "userConnections" && x.Value >= 3) == true);
        Assert.Contains(metrics.Metrics!.Values, x => x.Key == "cpu" && x.Value == null && x.Note != null);
        Assert.Contains(metrics.Metrics!.Values, x => x.Key == "idleInTx" && x.Value >= 1);
        // What TiDB lacks is degraded with the reason, never shown empty.
        Assert.Contains(snap.Status, s => s.Pane == MonitorPane.Waits && s.State == PaneState.Degraded && s.Reason!.Contains("no wait counters"));
        Assert.Contains(snap.Status, s => s.Pane == MonitorPane.Io && s.State == PaneState.Degraded);

        // What a terminate would undo, then the terminate itself (identity re-checked on the server); the victim proceeds.
        var preview = await rig.H.Rpc.MonitorKillPreview(new MonitorSessionParams { MonitorId = m.MonitorId, Key = h.Key });
        Assert.Equal((RollbackRisk.Low, true), (preview.Risk, preview.HasWrites));
        var otherServer = h.Key with { Instance = "127.0.0.9:10080" };
        var refused = await rig.H.Rpc.MonitorKill(new MonitorKillParams { MonitorId = m.MonitorId, Target = otherServer, Mode = KillMode.TerminateSession, ConfirmedKill = true });
        Assert.NotEqual(KillOutcome.Done, refused.Outcome); // Core refuses an identity the monitor never listed
        // The provider's own re-check on the server, past Core's: the same id on another server is not that session.
        await using (var control = new MySqlConnection(Cs() + ";Allow User Variables=true")) // as the provider opens the monitor's
        {
            await control.OpenAsync();
            var session = await new Querithm.Providers.MySql.TiDbActivity().ProbeAsync(control, CancellationToken.None);
            Assert.Equal(KillOutcome.Gone, (await session.TerminateSessionAsync(control, otherServer, CancellationToken.None)).Outcome);
            Assert.Equal(KillOutcome.Gone, (await session.CancelRequestAsync(control, otherServer, v.StatementStart, CancellationToken.None)).Outcome);
        }
        Assert.Equal(1L, Convert.ToInt64(await new MySqlCommand("SELECT 1", holder).ExecuteScalarAsync())); // untouched by the refused one
        var done = await rig.H.Rpc.MonitorKill(new MonitorKillParams { MonitorId = m.MonitorId, Target = h.Key, Mode = KillMode.TerminateSession, ConfirmedKill = true, ConfirmedLongRollback = true });
        Assert.Equal(KillOutcome.Done, done.Outcome);
        // TiDB does not free a terminated session's row locks at once: a waiter goes on when they expire (13–18 s measured
        // on the fixture), within its own 40 s lock wait; the terminate's message says so.
        Assert.Contains("until TiDB expires them", done.Message);
        await victimDone.WaitAsync(TimeSpan.FromSeconds(45));

        // The UPDATEs above ran: the statement summary has them, keyed per server and window.
        var top = await rig.WaitSnapshotAsync(m.MonitorId, s => s.Status.Any(x => x.Pane == MonitorPane.TopQueries && x.State == PaneState.Ok));
        Assert.DoesNotContain(top.Status, s => s.Pane == MonitorPane.TopQueries && s.State is PaneState.Error or PaneState.Degraded);
        await rig.H.Rpc.MonitorStop(new MonitorRef { MonitorId = m.MonitorId });
    }

    [IntegrationFact]
    public async Task A_deadlock_between_two_pessimistic_transactions_is_listed_with_both_statements()
    {
        await using var rig = new Rig();
        await rig.InitAsync();
        await ExecAsync("CREATE TABLE IF NOT EXISTS dl_it (id INT PRIMARY KEY, v INT); REPLACE INTO dl_it VALUES (1, 1), (2, 2);");
        var a = await rig.ForeignAsync();
        var b = await rig.ForeignAsync();
        var since = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 5_000;
        await ExecOnAsync(a, "BEGIN PESSIMISTIC; UPDATE dl_it SET v = v + 1 WHERE id = 1;");
        await ExecOnAsync(b, "BEGIN PESSIMISTIC; UPDATE dl_it SET v = v + 1 WHERE id = 2;");
        var aWaits = Task.Run(() => ExecOnAsync(a, "UPDATE dl_it SET v = v + 1 WHERE id = 2;"));
        await Task.Delay(500);
        // b closes the cycle: one of the two is rolled back with 1213 (TiDB's detector), the other goes on.
        var bWaits = Task.Run(() => ExecOnAsync(b, "UPDATE dl_it SET v = v + 1 WHERE id = 1;"));
        var outcomes = await Task.WhenAll(aWaits.ContinueWith(t => t.Exception?.InnerException), bWaits.ContinueWith(t => t.Exception?.InnerException)).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Contains(outcomes, ex => ex is MySqlException { Number: 1213 });
        await ExecOnAsync(a, "ROLLBACK");
        await ExecOnAsync(b, "ROLLBACK");

        var m = await rig.H.Rpc.MonitorStart(new MonitorStartParams { ProfileId = rig.P.Id, IntervalMs = 1_000, Panes = [MonitorPane.Sessions, MonitorPane.Deadlocks] });
        await rig.WaitSnapshotAsync(m.MonitorId, s => s.Sessions != null); // connected
        var r = await rig.H.Rpc.MonitorDeadlocks(new DeadlocksParams { MonitorId = m.MonitorId, FromMs = since });
        Assert.Equal(PaneState.Ok, r.Status.State);
        var e = Assert.Single(r.Events, x => x.Resources.Any(res => res.Object == "dl_it"));
        Assert.Equal(2, e.Processes.Length);
        Assert.All(e.Processes, p => Assert.Contains("dl_it", p.Text));
        Assert.Equal(Db, e.Database);
        Assert.All(e.Resources, res => Assert.Contains(res.Owners, o => o.Role == "owner"));
        await rig.H.Rpc.MonitorStop(new MonitorRef { MonitorId = m.MonitorId });
    }

    /// <summary>
    /// PROCESS granted through a default role is not in USER_PRIVILEGES (which lists the account's own grants): the probe and
    /// the banner find it by reading DATA_LOCK_WAITS (OPEN-ITEMS 2026-12-09). An account without it is told what it needs.
    /// </summary>
    [IntegrationFact]
    public async Task PROCESS_granted_through_a_default_role_counts_as_PROCESS()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var (role, user, plain, pw) = ($"q_role_{suffix}", $"q_viarole_{suffix}", $"q_noproc_{suffix}", Guid.NewGuid().ToString("N"));
        await ExecAsync($"CREATE ROLE '{role}'; GRANT PROCESS ON *.* TO '{role}'; CREATE USER '{user}'@'%' IDENTIFIED BY '{pw}'; GRANT '{role}' TO '{user}'@'%'; " +
            $"SET DEFAULT ROLE '{role}' TO '{user}'@'%'; CREATE USER '{plain}'@'%' IDENTIFIED BY '{pw}';", database: null);
        try
        {
            static string As(string name, string password) =>
                $"Server=127.0.0.1;Port={Port};User ID={name};Password={password};SslMode=Required;Pooling=False;Allow User Variables=true";
            await using (var viaRole = new MySqlConnection(As(user, pw)))
            {
                await viaRole.OpenAsync();
                var a = new Querithm.Providers.MySql.TiDbActivity();
                var session = await a.ProbeAsync(viaRole, CancellationToken.None);
                Assert.True(session.Capabilities.AllSessionsVisible);
                Assert.True(session.Capabilities.Panes.Single(p => p.Pane == MonitorPane.Locks).Available);
                var (_, why) = await a.BlockedByAsync(viaRole, [await IdAsync(viaRole)], CancellationToken.None);
                Assert.Null(why);
            }
            await using (var without = new MySqlConnection(As(plain, pw)))
            {
                await without.OpenAsync();
                var a = new Querithm.Providers.MySql.TiDbActivity();
                var session = await a.ProbeAsync(without, CancellationToken.None);
                Assert.False(session.Capabilities.AllSessionsVisible);
                Assert.False(session.Capabilities.Panes.Single(p => p.Pane == MonitorPane.Locks).Available);
                var (rows, why) = await a.BlockedByAsync(without, [await IdAsync(without)], CancellationToken.None);
                Assert.Null(rows);
                Assert.Contains("PROCESS", why);
            }
        }
        finally
        {
            await ExecAsync($"DROP USER IF EXISTS '{user}'@'%', '{plain}'@'%'; DROP ROLE IF EXISTS '{role}';", database: null);
        }
    }

    [IntegrationFact]
    public async Task A_running_statement_is_cancelled_by_its_digest_and_its_session_stays()
    {
        await using var rig = new Rig();
        await rig.InitAsync();
        var busy = await rig.ForeignAsync();
        var busyId = await IdAsync(busy);
        var running = Task.Run(async () =>
        {
            await using var cmd = busy.CreateCommand();
            cmd.CommandText = "SELECT SLEEP(30)";
            cmd.CommandTimeout = 0;
            return Convert.ToInt64(await cmd.ExecuteScalarAsync());
        });
        var m = await rig.H.Rpc.MonitorStart(new MonitorStartParams { ProfileId = rig.P.Id, IntervalMs = 1_000, Panes = [MonitorPane.Sessions] });
        var snap = await rig.WaitSnapshotAsync(m.MonitorId, s => s.Sessions?.Any(r => r.Key.Id == busyId && r.StatementStart != null) == true);
        var row = snap.Sessions!.Single(r => r.Key.Id == busyId);
        Assert.True(row.ElapsedMs >= 0);
        // A statement that is no longer the running one (another digest) is not cancelled.
        var stale = await rig.H.Rpc.MonitorKill(new MonitorKillParams
        {
            MonitorId = m.MonitorId, Target = row.Key, Mode = KillMode.CancelRequest, ConfirmedKill = true, ExpectedStatementStart = new string('0', 64),
        });
        Assert.Equal(KillOutcome.StatementFinished, stale.Outcome);
        Assert.False(running.IsCompleted);
        // Cancelling needs the statement: the RPC boundary refuses one without it.
        await Assert.ThrowsAnyAsync<Exception>(() => rig.H.Rpc.MonitorKill(new MonitorKillParams { MonitorId = m.MonitorId, Target = row.Key, Mode = KillMode.CancelRequest, ConfirmedKill = true }));
        var r = await rig.H.Rpc.MonitorKill(new MonitorKillParams { MonitorId = m.MonitorId, Target = row.Key, Mode = KillMode.CancelRequest, ConfirmedKill = true, ExpectedStatementStart = row.StatementStart });
        Assert.Equal(KillOutcome.Done, r.Outcome);
        Assert.Equal(1L, await running.WaitAsync(TimeSpan.FromSeconds(10))); // SLEEP returns 1 when interrupted
        Assert.Equal(1L, Convert.ToInt64(await new MySqlCommand("SELECT 1", busy).ExecuteScalarAsync())); // the session stays connected
        var detail = await rig.H.Rpc.MonitorRequestDetail(new MonitorSessionParams { MonitorId = m.MonitorId, Key = row.Key });
        Assert.Equal(row.Key, detail.Key);
        await rig.H.Rpc.MonitorStop(new MonitorRef { MonitorId = m.MonitorId });
    }
}

[CollectionDefinition("monitor-tidb", DisableParallelization = true)]
public sealed class TiDbMonitorCollection;
