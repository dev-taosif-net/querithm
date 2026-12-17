using Querithm.Contract;
using Querithm.Host;
using Xunit.Abstractions;

namespace Querithm.Tests.Integration;

/// <summary>
/// The database a run lands in, after another run switched a pooled connection (QUERITHM_IT=1). Found 2026-12-16 on TiDB: a tab ran
/// <c>USE other</c>, was closed, and the tabs opened after it on the profile's own database ran in <c>other</c>, since the pool asks
/// the driver which database a connection is in and TiDB never tells the driver. A write could have gone to the wrong database.
/// </summary>
public sealed class PooledDatabaseIntegrationTests(ITestOutputHelper output)
{
    sealed class Rig(Func<string, Task<string>> open, Func<string, Task<string>> database, Func<string, string, Task> run, Func<string, Task> close, Func<string, Task<string?>> shown, Func<string, string, Task> cancelled, string own, Func<ValueTask> end) : IAsyncDisposable
    {
        public string Own => own;
        public const string Other = "q_pooled_other";
        public Task<string> Open() => open(own);
        public Task<string> Database(string sid) => database(sid);
        public Task Run(string sid, string sql) => run(sid, sql);
        public Task Close(string sid) => close(sid);
        public Task<string?> Shown(string sid) => shown(sid);
        /// <summary>Runs <paramref name="sql"/> and cancels it after half a second.</summary>
        public Task Cancelled(string sid, string sql) => cancelled(sid, sql);
        public ValueTask DisposeAsync() => end();
    }

    static async Task<Rig> OpenAsync(string engine)
    {
        if (engine == "tidb")
        {
            var (h, p, first) = await TiDbIntegrationTests.OpenAsync();
            await TiDbIntegrationTests.Run(h, first, $"CREATE DATABASE IF NOT EXISTS {Rig.Other}");
            await h.Rpc.SessionClose(new SessionCloseParams { SessionId = first });
            return new Rig(async db => (await h.Rpc.SessionOpen(new SessionOpenParams { ProfileId = p.Id, Secret = TestHost.TiDbPassword, Database = db })).SessionId,
                async sid => MySqlIntegrationTests.Text((await TiDbIntegrationTests.Run(h, sid, "SELECT DATABASE() AS d")).Batches[0], "d")!,
                async (sid, sql) => await TiDbIntegrationTests.Run(h, sid, sql), sid => h.Rpc.SessionClose(new SessionCloseParams { SessionId = sid }),
                async sid => (await h.Rpc.SessionStateGet(new SessionRef { SessionId = sid })).Database, (sid, sql) => CancelAsync(h.Rpc, h.Notifier, sid, sql), p.DatabaseDefault!,
                async () => { await h.DisposeAsync(); await TiDbIntegrationTests.ExecAsync($"DROP DATABASE IF EXISTS {Rig.Other}"); });
        }
        else
        {
            var (h, p, first) = await MySqlIntegrationTests.OpenAsync(engine);
            await MySqlIntegrationTests.Run(h, first, $"CREATE DATABASE IF NOT EXISTS {Rig.Other}");
            await h.Rpc.SessionClose(new SessionCloseParams { SessionId = first });
            async Task<string> Open(string db) => (await h.Rpc.SessionOpen(new SessionOpenParams { ProfileId = p.Id, Secret = TestHost.MySqlPassword, Database = db })).SessionId;
            return new Rig(Open, async sid => MySqlIntegrationTests.Text((await MySqlIntegrationTests.Run(h, sid, "SELECT DATABASE() AS d")).Batches[0], "d")!,
                async (sid, sql) => await MySqlIntegrationTests.Run(h, sid, sql), sid => h.Rpc.SessionClose(new SessionCloseParams { SessionId = sid }),
                async sid => (await h.Rpc.SessionStateGet(new SessionRef { SessionId = sid })).Database, (sid, sql) => CancelAsync(h.Rpc, h.Notifier, sid, sql), p.DatabaseDefault!,
                async () => { await MySqlIntegrationTests.Run(h, await Open(p.DatabaseDefault!), $"DROP DATABASE IF EXISTS {Rig.Other}"); await h.DisposeAsync(); });
        }
    }

    static async Task CancelAsync(RpcServer rpc, CapturingNotifier notifier, string sid, string sql)
    {
        var id = (await rpc.QueryExecute(new QueryExecuteParams { SessionId = sid, Sql = sql })).ExecutionId!;
        await Task.Delay(500);
        await rpc.QueryCancel(new ExecutionRef { ExecutionId = id });
        Assert.Equal(ExecState.Cancelled, (await notifier.WaitDone(id, 30_000)).State);
    }

    [IntegrationTheory]
    [InlineData("tidb")]
    [InlineData("mysql")]
    [InlineData("mariadb")]
    public async Task A_tab_runs_in_its_own_database_whatever_the_one_before_it_switched_to(string engine)
    {
        await using var r = await OpenAsync(engine);
        foreach (var run in new[] { $"USE {Rig.Other}", $"USE {Rig.Other}; SELECT nope FROM nothing_here", $"/* a */ use `{Rig.Other}`; SELECT 1" })
        {
            var one = await r.Open();
            await r.Run(one, run);
            await r.Close(one);
            var two = await r.Open();
            Assert.Equal(r.Own, await r.Database(two), ignoreCase: true);
            await r.Close(two);
        }
    }

    /// <summary>The tab that ran USE goes on in the database it chose, and shows it: a connection taken back to another one under it would be as wrong.</summary>
    [IntegrationTheory]
    [InlineData("tidb")]
    [InlineData("mysql")]
    [InlineData("mariadb")]
    public async Task A_tab_follows_its_own_use(string engine)
    {
        await using var r = await OpenAsync(engine);
        var one = await r.Open();
        await r.Run(one, $"USE {Rig.Other}");
        Assert.Equal((Rig.Other, Rig.Other), (await r.Shown(one), await r.Database(one)));
        // Beside it another tab on the same pooled connections.
        var two = await r.Open();
        Assert.Equal(r.Own, await r.Database(two), ignoreCase: true);
        Assert.Equal(Rig.Other, await r.Database(one));
        // In a transaction the connection is the tab's own.
        await r.Run(one, $"START TRANSACTION; USE {r.Own}");
        Assert.Equal(r.Own, await r.Database(one), ignoreCase: true);
        // A batch that fails after its USE has switched all the same.
        await r.Run(one, $"USE {Rig.Other}; SELECT nope FROM nothing_here");
        Assert.Equal((Rig.Other, Rig.Other), (await r.Shown(one), await r.Database(one)));
        await r.Run(one, $"USE {r.Own}");
        if (engine != "mysql") // which prepares no USE
        {
            await r.Run(one, $"PREPARE s FROM 'USE {Rig.Other}'; EXECUTE s");
            Assert.Equal((Rig.Other, Rig.Other), (await r.Shown(one), await r.Database(one)));
            await r.Run(one, $"USE {r.Own}");
        }
        // So has one that is cancelled after it: the tab still has the connection, and with it the database.
        await r.Cancelled(one, $"USE {Rig.Other}; SELECT SLEEP(60)");
        Assert.Equal((Rig.Other, Rig.Other), (await r.Shown(one), await r.Database(one)));
        await r.Run(one, $"USE {r.Own}");
        await r.Run(one, "ROLLBACK");
        Assert.Equal((r.Own.ToLowerInvariant(), r.Own.ToLowerInvariant()), ((await r.Shown(one))?.ToLowerInvariant(), (await r.Database(one)).ToLowerInvariant()));
        output.WriteLine($"{engine}: {r.Own}");
    }
}
