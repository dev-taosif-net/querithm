using Apache.Arrow;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Providers.Postgres.CockroachDb;

namespace Querithm.Tests.Integration;

/// <summary>
/// Phase D6: the ephemeral three-node cluster (scripts/bench/docker/cockroach-multi.mjs up; insecure, 127.0.0.1:26259-26261).
/// Runs with QUERITHM_IT=1 and QUERITHM_IT_CRDB_MULTI=1. A conflict between transactions on two gateways fails with 40001,
/// explained, and is never run again; a gateway lost under an open transaction ends that transaction visibly, with nothing
/// replayed, and the other nodes keep serving. The cluster is refused when it is 6 days old or more (no license key: it is
/// throttled from day 7).
/// </summary>
[Collection("cockroach-multi")]
public class CockroachDbMultiNodeTests
{
    static readonly int[] Ports = [26259, 26260, 26261];
    static string Container(int node) => $"querithm-fixture-crdb-n{node}-1";

    static void FreshEnough()
    {
        var created = DateTimeOffset.Parse(TestCockroach.Docker("inspect", "-f", "{{.Created}}", Container(1)).Trim(), System.Globalization.CultureInfo.InvariantCulture);
        Assert.True(DateTimeOffset.UtcNow - created < TimeSpan.FromDays(6), "The multi-node cluster is 6 days old or more: recreate it (cockroach-multi.mjs up).");
    }

    /// <summary>
    /// The activity monitor connected to one node sees a session whose gateway is another node (cluster_sessions is
    /// cluster-wide), cancels its running query by the query id it showed, and ends the session, both across nodes. (The
    /// container numbers are not node ids: those follow the order the nodes joined in.)
    /// </summary>
    [IntegrationFact("QUERITHM_IT_CRDB_MULTI")]
    public async Task The_monitor_on_one_node_lists_cancels_and_ends_a_session_on_another()
    {
        FreshEnough();
        var provider = new CockroachDbProvider();
        var activity = new CockroachDbActivity();
        Task<System.Data.Common.DbConnection> Open(int node) => provider.OpenAsync(
            TestCockroach.Profile(name: $"crdb n{node}", tls: TlsMode.Disable, user: "root", port: Ports[node - 1], database: "defaultdb"), "", "defaultdb", null, CancellationToken.None);
        static async Task Exec(System.Data.Common.DbConnection c, string sql, int timeoutS = 30, CancellationToken ct = default)
        {
            await using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            cmd.CommandTimeout = timeoutS;
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await using var mon = await Open(1);
        var victim = await Open(2);
        Task? running = null;
        using var stop = new CancellationTokenSource();
        try
        {
            await Exec(mon, activity.MonitorSessionSetupSql);
            var session = await activity.ProbeAsync(mon, CancellationToken.None);
            Assert.Null(session.StartRefusal);
            Assert.True(session.Capabilities.AllSessionsVisible);
            await Exec(victim, "SET application_name = 'qm-remote'");
            var key = await activity.IdentityAsync(victim, CancellationToken.None);
            running = Exec(victim, "SELECT pg_sleep(60)", 90, stop.Token);
            ActivityRow? row = null;
            for (var deadline = DateTime.UtcNow.AddSeconds(15); DateTime.UtcNow < deadline && row?.StatementStart == null; await Task.Delay(200))
            {
                var tick = await session.TickAsync(mon, new TickRequest(true, false, false, false, 1_000), CancellationToken.None);
                row = tick.Sessions!.Value!.FirstOrDefault(r => r.Key == key);
            }
            Assert.NotNull(row?.StatementStart);
            Assert.Equal(("qm-remote", "active"), (row.Program, row.Status));
            var own = (await session.TickAsync(mon, new TickRequest(true, false, false, false, 1_000), CancellationToken.None)).Sessions!.Value!.Single(r => r.Key == session.Self);
            Assert.StartsWith("node ", row.BackendType);
            Assert.StartsWith("node ", own.BackendType);
            Assert.NotEqual(own.BackendType, row.BackendType); // another gateway

            var cancelled = await session.CancelRequestAsync(mon, key, row.StatementStart, CancellationToken.None);
            Assert.True(cancelled.Outcome == KillOutcome.Done, cancelled.Message);
            var ex = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => running);
            Assert.Equal("57014", ex.SqlState);
            await Exec(victim, "SELECT 1"); // the session stays

            var ended = await session.TerminateSessionAsync(mon, key, CancellationToken.None);
            Assert.True(ended.Outcome == KillOutcome.Done, ended.Message);
            await Assert.ThrowsAnyAsync<Exception>(() => Exec(victim, "SELECT 1"));
        }
        finally
        {
            await stop.CancelAsync();
            if (running != null) try { await running; } catch { /* cancelled */ }
            await victim.DisposeAsync();
        }
    }

    static async Task<string> OpenAsync(TestHost h, int node, string database = "defaultdb")
    {
        var p = await h.Rpc.ProfileSave(TestCockroach.Profile(name: $"crdb n{node}", tls: TlsMode.Disable, user: "root", port: Ports[node - 1], database: database));
        return (await h.Rpc.SessionOpen(new SessionOpenParams { ProfileId = p.Id, Secret = "", Database = database })).SessionId;
    }

    static async Task Ok(TestHost h, string sid, string sql)
    {
        var r = await h.RunAsync(sid, sql);
        Assert.True(r.Done.State == ExecState.Done, $"{sql}\n{string.Join("\n", h.Messages(r.ExecutionId))}\n{r.Done.Error?.Message}");
    }

    static async Task<long> Count(TestHost h, string sid, string sql)
    {
        var r = await h.RunAsync(sid, sql);
        Assert.True(r.Done.State == ExecState.Done, r.Done.Error?.Message);
        return ((Int64Array)r.Batches[0].Column(0)).GetValue(0)!.Value;
    }

    [IntegrationFact("QUERITHM_IT_CRDB_MULTI")]
    public async Task A_conflict_between_two_gateways_fails_with_40001_explained_and_is_not_run_again()
    {
        FreshEnough();
        await using var h = TestCockroach.NewHost();
        var a = await OpenAsync(h, 1);
        var b = await OpenAsync(h, 2);
        var s = TestCockroach.NewSchema();
        await Ok(h, a, $"CREATE SCHEMA {s}; CREATE TABLE {s}.acct (id INT8 PRIMARY KEY, v INT8 NOT NULL); INSERT INTO {s}.acct VALUES (1, 0), (2, 0)");
        await Ok(h, a, $"BEGIN; SELECT v FROM {s}.acct WHERE id = 1");
        await Ok(h, b, $"UPDATE {s}.acct SET v = v + 1 WHERE id = 1");
        // a writes row 2 and row 1 from what it read: row 1 lands above b's write, a's read no longer holds there, and the
        // write itself or the COMMIT fails with 40001 (by timing).
        var write = await h.RunAsync(a, $"UPDATE {s}.acct SET v = 10 WHERE id = 2; UPDATE {s}.acct SET v = 10 WHERE id = 1");
        var failed = write.Done.State == ExecState.Failed ? write : await h.RunAsync(a, "COMMIT");
        Assert.Equal(ExecState.Failed, failed.Done.State);
        Assert.StartsWith(CockroachDbErrors.RetryExplanation, failed.Done.Error!.Message);
        if (failed == write) await h.Rpc.TxRollback(new SessionRef { SessionId = a });
        Assert.Equal(TxState.None, (await h.Rpc.SessionStateGet(new SessionRef { SessionId = a })).TxState);
        Assert.Equal(0, await Count(h, b, $"SELECT v FROM {s}.acct WHERE id = 2"));
        await Ok(h, b, $"DROP SCHEMA {s} CASCADE");
    }

    [IntegrationFact("QUERITHM_IT_CRDB_MULTI")]
    public async Task A_lost_gateway_ends_the_open_transaction_visibly_nothing_is_replayed_and_the_cluster_keeps_serving()
    {
        FreshEnough();
        await using var h = TestCockroach.NewHost();
        var survivor = await OpenAsync(h, 1);
        var s = TestCockroach.NewSchema();
        await Ok(h, survivor, $"CREATE SCHEMA {s}; CREATE TABLE {s}.t (id INT8 PRIMARY KEY)");
        var victim = await OpenAsync(h, 3);
        await Ok(h, victim, $"BEGIN; INSERT INTO {s}.t VALUES (1)");
        Assert.Equal(TxState.Open, (await h.Rpc.SessionStateGet(new SessionRef { SessionId = victim })).TxState);
        TestCockroach.Docker("kill", Container(3));
        try
        {
            var commit = await h.RunAsync(victim, "COMMIT");
            Assert.Equal(ExecState.Failed, commit.Done.State);
            Assert.NotEqual(TxState.Open, (await h.Rpc.SessionStateGet(new SessionRef { SessionId = victim })).TxState);
            // The commit never reached the cluster, and Querithm did not send the INSERT again elsewhere.
            Assert.Equal(0, await Count(h, survivor, $"SELECT count(*) FROM {s}.t"));
            await Ok(h, survivor, $"INSERT INTO {s}.t VALUES (2)");
            Assert.Equal(1, await Count(h, survivor, $"SELECT count(*) FROM {s}.t"));
        }
        finally
        {
            TestCockroach.Docker("start", Container(3));
        }
        await Ok(h, survivor, $"DROP SCHEMA {s} CASCADE");
    }
}
