using System.Diagnostics;
using MySqlConnector;
using Querithm.Contract;
using static Querithm.Tests.Integration.TiDbIntegrationTests;

namespace Querithm.Tests.Integration;

/// <summary>
/// Phase D7 distributed failures on the PD + TiKV + two TiDB servers fixture (QUERITHM_IT=1 and QUERITHM_IT_TIDB_CLUSTER=1;
/// <c>docker compose -p querithm-fixture -f scripts/bench/docker/compose.yml --profile tidb-cluster up -d --wait tidb-cluster
/// tidb-cluster-2</c>, stopped again after the run — about 2 GB RAM). The tests stop and start the TiKV container, so they run
/// one at a time and never beside the single-server suite's cluster-free tests' assumptions.
/// </summary>
[Collection("tidb-cluster")]
public sealed class TiDbClusterTests
{
    const int First = 14001, Second = 14002;

    /// <summary>
    /// Until root signs in on both TiDB servers with the fixture's password. Only the server that bootstraps the cluster runs
    /// start.sh's initialize SQL (ALTER USER root …), and either may win: the other one, if it loaded its privilege cache
    /// before that commit, refuses the password (1045, CI run 48287445340) until TiDB's 10-minute full reload. FLUSH
    /// PRIVILEGES through the server that signs in makes every server reload. Each test starts with this.
    /// </summary>
    static Task BothSignInAsync() => SignInAsync(First, Second);

    /// <summary>
    /// Until root signs in on every server in <paramref name="ports"/> (a test that uses one server waits for that one only).
    /// A failing reopen or FLUSH PRIVILEGES (a server still starting, the other one restarting) is retried to the deadline
    /// like a refused sign-in, never ends the test at once. The 90 s deadline scales with <see cref="TestTime"/>.
    /// </summary>
    static async Task SignInAsync(params int[] ports)
    {
        var limit = TestTime.Of(TimeSpan.FromSeconds(90));
        var deadline = DateTime.UtcNow + limit;
        string? flushWhy = null;
        while (true)
        {
            var results = new List<(int Port, bool Ok, string? Why)>();
            foreach (var port in ports)
            {
                var (ok, why) = await SignsInAsync(port);
                results.Add((port, ok, why));
            }
            if (results.All(r => r.Ok)) return;
            if (DateTime.UtcNow >= deadline)
                Assert.Fail($"root does not sign in on every TiDB server after {limit.TotalSeconds:0} s: "
                    + string.Join("; ", results.Select(r => $"{r.Port}: {r.Why ?? "ok"}")) + (flushWhy == null ? "" : $"; last FLUSH PRIVILEGES: {flushWhy}"));
            // Through a server that signs in (any of the two, so one test's wait also helps the other server).
            int? through = results.Where(r => r.Ok).Select(r => (int?)r.Port).FirstOrDefault();
            foreach (var other in new[] { First, Second }.Except(ports))
                if (through == null && (await SignsInAsync(other)).Item1) through = other;
            if (through is { } port2)
            {
                try
                {
                    await using var c = new MySqlConnection(Cs(port2, null));
                    await c.OpenAsync();
                    await using var flush = c.CreateCommand();
                    flush.CommandText = "FLUSH PRIVILEGES";
                    await flush.ExecuteNonQueryAsync();
                    flushWhy = null;
                }
                catch (MySqlException ex) { flushWhy = $"{ex.ErrorCode}: {ex.Message}"; }
            }
            await Task.Delay(1000);
        }
    }

    /// <summary>Whether root signs in on <paramref name="port"/> (no database: the test database may not exist yet), and if not, why.</summary>
    static async Task<(bool, string?)> SignsInAsync(int port)
    {
        try
        {
            await using var c = new MySqlConnection(Cs(port, null));
            await c.OpenAsync();
            return (true, null);
        }
        catch (MySqlException ex) { return (false, $"{ex.ErrorCode}: {ex.Message}"); }
    }

    const string TiKv = "querithm-fixture-tikv-1";

    static void Docker(params string[] args)
    {
        using var p = Process.Start(new ProcessStartInfo("docker", args) { RedirectStandardOutput = true, RedirectStandardError = true })!;
        p.WaitForExit(120_000);
        Assert.True(p.ExitCode == 0, $"docker {string.Join(' ', args)}: {p.StandardError.ReadToEnd()}");
    }

    /// <summary>Until TiKV takes reads and writes again after a restart (region leaders elected), at most two minutes.</summary>
    static async Task UntilStorageAnswersAsync()
    {
        var deadline = DateTime.UtcNow.AddMinutes(2);
        while (true)
        {
            try
            {
                await using var c = new MySqlConnection(Cs(First));
                await c.OpenAsync();
                await using var cmd = c.CreateCommand();
                cmd.CommandText = "REPLACE INTO cl_probe VALUES (1)";
                cmd.CommandTimeout = 10;
                await cmd.ExecuteNonQueryAsync();
                return;
            }
            catch (MySqlException) when (DateTime.UtcNow < deadline) { await Task.Delay(1000); }
        }
    }

    [IntegrationFact("QUERITHM_IT_TIDB_CLUSTER")]
    public async Task A_kill_sent_through_another_server_stops_the_statement_global_kill()
    {
        // As behind a load balancer: the KILL lands on another TiDB server than the statement's. TiDB's global kill (on by
        // default since 6.1) routes it; a cancel side connection need not reach the same server.
        await BothSignInAsync();
        await ExecAsync($"CREATE DATABASE IF NOT EXISTS {Db}", First, null);
        await using var runner = new MySqlConnection(Cs(First));
        await runner.OpenAsync();
        // The id as the server knows it: past 2^31 on a cluster, so not the driver's signed ServerThread.
        ulong id;
        await using (var who = runner.CreateCommand()) { who.CommandText = "SELECT CONNECTION_ID()"; id = Convert.ToUInt64(await who.ExecuteScalarAsync()); }
        await using var cmd = runner.CreateCommand();
        cmd.CommandText = "SELECT SLEEP(30)";
        var sw = Stopwatch.StartNew();
        var sleeping = cmd.ExecuteScalarAsync();
        await Task.Delay(500);
        await using (var other = new MySqlConnection(Cs(Second)))
        {
            await other.OpenAsync();
            Assert.NotEqual(unchecked((uint)runner.ServerThread), unchecked((uint)other.ServerThread));
            await using var kill = other.CreateCommand();
            kill.CommandText = $"KILL QUERY {id}";
            await kill.ExecuteNonQueryAsync();
        }
        Assert.Equal(1L, Convert.ToInt64(await sleeping)); // SLEEP reports the interruption with 1, as MySQL does
        Assert.True(sw.ElapsedMilliseconds < 5000, $"took {sw.ElapsedMilliseconds} ms");
        await using var again = runner.CreateCommand();
        again.CommandText = "SELECT 7";
        Assert.Equal(7L, Convert.ToInt64(await again.ExecuteScalarAsync()));
    }

    [IntegrationFact("QUERITHM_IT_TIDB_CLUSTER")]
    public async Task Cancel_through_querithm_reaches_a_statement_whose_id_is_past_two_to_the_31()
    {
        await SignInAsync(First); // only the first server is used here
        await ExecAsync($"CREATE DATABASE IF NOT EXISTS {Db}", First, null);
        var (h, _, sid) = await OpenAsync(ProfileFor(port: First));
        await using var _ = h;
        var r = await h.Rpc.QueryExecute(new QueryExecuteParams { SessionId = sid, Sql = "SELECT SLEEP(30)" });
        await Task.Delay(500);
        var sw = Stopwatch.StartNew();
        await h.Rpc.QueryCancel(new ExecutionRef { ExecutionId = r.ExecutionId! });
        Assert.Equal(ExecState.Cancelled, (await h.Notifier.WaitDone(r.ExecutionId!)).State);
        Assert.True(sw.ElapsedMilliseconds < 2000, $"cancel took {sw.ElapsedMilliseconds} ms");
        Assert.Null((await Run(h, sid, "SELECT 1 AS one")).Done.Error);
    }

    /// <summary>The cluster's second TiDB server: its session is listed under that server's address and a kill reaches it.</summary>
    [IntegrationFact("QUERITHM_IT_TIDB_CLUSTER")]
    public async Task Monitor_a_session_on_another_tidb_server_is_listed_with_its_instance_and_terminated_through_global_kill()
    {
        await BothSignInAsync();
        await ExecAsync($"CREATE DATABASE IF NOT EXISTS {Db}", First, null);
        await using var rig = new TiDbMonitorTests.Rig(First);
        await rig.InitAsync();
        var here = await rig.ForeignAsync(First);
        var there = await rig.ForeignAsync(Second);
        var (hereId, thereId) = (await TiDbMonitorTests.IdAsync(here), await TiDbMonitorTests.IdAsync(there));
        var m = await rig.H.Rpc.MonitorStart(new MonitorStartParams { ProfileId = rig.P.Id, IntervalMs = 1_000, Panes = [MonitorPane.Sessions] });
        var snap = await rig.WaitSnapshotAsync(m.MonitorId, s => s.Sessions?.Any(r => r.Key.Id == thereId) == true && s.Sessions.Any(r => r.Key.Id == hereId));
        var a = snap.Sessions!.Single(r => r.Key.Id == hereId);
        var b = snap.Sessions!.Single(r => r.Key.Id == thereId);
        Assert.NotEqual(a.Key.Instance, b.Key.Instance);
        // The other server's session with this server's address is not that session: nothing is sent.
        var wrong = await rig.H.Rpc.MonitorKill(new MonitorKillParams { MonitorId = m.MonitorId, Target = b.Key with { Instance = a.Key.Instance }, Mode = KillMode.TerminateSession, ConfirmedKill = true, ConfirmedLongRollback = true });
        Assert.NotEqual(KillOutcome.Done, wrong.Outcome);
        Assert.Equal(1L, Convert.ToInt64(await new MySqlCommand("SELECT 1", there).ExecuteScalarAsync()));
        var done = await rig.H.Rpc.MonitorKill(new MonitorKillParams { MonitorId = m.MonitorId, Target = b.Key, Mode = KillMode.TerminateSession, ConfirmedKill = true, ConfirmedLongRollback = true });
        Assert.Equal(KillOutcome.Done, done.Outcome);
        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            for (var i = 0; i < 50; i++) { await new MySqlCommand("SELECT 1", there).ExecuteScalarAsync(); await Task.Delay(100); }
        });
        await rig.H.Rpc.MonitorStop(new MonitorRef { MonitorId = m.MonitorId });
    }
    /// <summary>
    /// Measured on 8.5.8 with TiKV stopped: a read waiting in TiDB's region retries takes the KILL at once (Cancel 82 ms);
    /// a COMMIT, which Querithm does not cancel, fails on its own with 9005 when TiDB's commit retries run out (81 s). Before
    /// the connection-id fix the KILL named the wrong id and the read ran until its retries ran out too (38.7 s).
    /// </summary>
    internal static readonly TimeSpan StorageRetryBound = TimeSpan.FromSeconds(150);

    [IntegrationFact("QUERITHM_IT_TIDB_CLUSTER")]
    public async Task Losing_tikv_fails_reads_and_writes_with_the_reason_cancel_still_ends_a_stuck_run_and_the_tab_recovers()
    {
        await BothSignInAsync();
        await ExecAsync($"CREATE DATABASE IF NOT EXISTS {Db}", First, null);
        await ExecAsync("CREATE TABLE IF NOT EXISTS cl_probe (id INT PRIMARY KEY); CREATE TABLE IF NOT EXISTS cl_t (id INT PRIMARY KEY, v INT); REPLACE INTO cl_t VALUES (1, 1)", First);
        var (h, _, sid) = await OpenAsync(ProfileFor(port: First));
        await using var _ = h;
        Assert.Null((await Run(h, sid, "SELECT v FROM cl_t WHERE id = 1")).Done.Error);
        // A transaction with a written row, open when the storage goes away.
        await h.Rpc.TxBegin(new SessionRef { SessionId = sid });
        Assert.Null((await Run(h, sid, "UPDATE cl_t SET v = 2 WHERE id = 1")).Done.Error);
        Docker("stop", TiKv);
        try
        {
            // A read that waits on the dead store: Cancel ends it at once (the KILL goes to the live TiDB server).
            var r = await h.Rpc.QueryExecute(new QueryExecuteParams { SessionId = sid, Sql = "SELECT COUNT(*) FROM cl_t" });
            await Task.Delay(1500);
            var sw = Stopwatch.StartNew();
            await h.Rpc.QueryCancel(new ExecutionRef { ExecutionId = r.ExecutionId! });
            var cancelled = await h.Notifier.WaitDone(r.ExecutionId!, (int)StorageRetryBound.TotalMilliseconds);
            Assert.True(sw.ElapsedMilliseconds < 6000, $"cancel took {sw.ElapsedMilliseconds} ms ({cancelled.State} {cancelled.Error?.Message})");
            Console.WriteLine($"TiDB cluster: a read on a stopped TiKV ended {sw.ElapsedMilliseconds} ms after Cancel ({cancelled.State})");
            Assert.Contains(cancelled.State, new[] { ExecState.Cancelled, ExecState.Failed });
            // The commit cannot reach the storage: it fails with the reason, and nothing of it is applied.
            sw.Restart();
            var c2 = await h.Rpc.QueryExecute(new QueryExecuteParams { SessionId = sid, Sql = "COMMIT" });
            var commit = (Done: await h.Notifier.WaitDone(c2.ExecutionId!, (int)StorageRetryBound.TotalMilliseconds), Id: c2.ExecutionId!);
            Console.WriteLine($"TiDB cluster: COMMIT on a stopped TiKV ended after {sw.ElapsedMilliseconds} ms: {commit.Done.Error?.Message}");
            Assert.NotNull(commit.Done.Error);
            Assert.Contains("did not answer", commit.Done.Error.Message + string.Join(" ", h.Notifier.Of<ServerMessage>().Where(m => m.ExecutionId == commit.Id).Select(m => m.Message)));
        }
        finally
        {
            Docker("start", TiKv);
            await UntilStorageAnswersAsync();
        }
        // The tab works again on the same profile; the failed commit left the old value.
        var (after, b, _) = await Run(h, sid, "SELECT v FROM cl_t WHERE id = 1");
        Assert.Null(after.Error);
        Assert.Equal("1", Text(b.Single(), "v"));
        Assert.Equal(TxState.None, (await h.Rpc.SessionStateGet(new SessionRef { SessionId = sid })).TxState);
    }
}

[CollectionDefinition("tidb-cluster", DisableParallelization = true)]
public sealed class TiDbClusterCollection;
