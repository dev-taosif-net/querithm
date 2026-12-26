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
        // Nothing is asked before a statement that reads the row count, and TiDB says nothing of its own of the USE.
        foreach (var counted in new[] { $"USE {Rig.Other}; SELECT ROW_COUNT()", $"USE {Rig.Other}; SELECT ROW_COUNT() + nope FROM nothing_here", $"USE {Rig.Other}; SELECT ROW_COUNT(); SELECT ROW_COUNT(); SELECT 1" })
        {
            await r.Run(one, counted);
            Assert.Equal((counted, Rig.Other, Rig.Other), (counted, await r.Shown(one), await r.Database(one)));
            await r.Run(one, $"USE {r.Own}");
        }
        await r.Cancelled(one, $"USE {Rig.Other}; SELECT SLEEP(60) + ROW_COUNT()");
        Assert.Equal((Rig.Other, Rig.Other), (await r.Shown(one), await r.Database(one)));
        await r.Run(one, $"USE {r.Own}");
        await r.Run(one, "ROLLBACK");
        Assert.Equal((r.Own.ToLowerInvariant(), r.Own.ToLowerInvariant()), ((await r.Shown(one))?.ToLowerInvariant(), (await r.Database(one)).ToLowerInvariant()));
        output.WriteLine($"{engine}: {r.Own}");
    }

    // ------------------------------------------------------------------ a profile without a default database

    static Profile WithoutDatabase(string engine) => engine switch
    {
        "mssql" => new Profile
        {
            Id = "", Name = engine, Engine = Engine.Mssql, Host = TestHost.MssqlHost, Port = TestHost.MssqlPort, Auth = AuthKind.Sql, Username = "sa",
            TlsMode = TlsMode.Mandatory, TrustCert = true,
        },
        "mysql" or "mariadb" => MySqlIntegrationTests.ProfileFor(engine) with { DatabaseDefault = null },
        "tidb" => TiDbIntegrationTests.ProfileFor(database: null),
        "clickhouse" => TestClickHouse.Http() with { DatabaseDefault = null },
        _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, "no fixture profile for this engine"),
    };

    static string Secret(string engine) => engine switch
    {
        "mssql" => TestHost.MssqlPassword,
        "tidb" => TestHost.TiDbPassword,
        "clickhouse" => TestClickHouse.Password(),
        _ => TestHost.MySqlPassword,
    };

    /// <summary>
    /// D4 of docs/plans/cassandra.md: on a profile without a default database, a new tab got whatever connection was idle, in
    /// the database another tab had switched it to, and its unqualified INSERT went there. PostgreSQL and CockroachDB have a
    /// pool per database; an Oracle tab cannot leave its service.
    /// </summary>
    [IntegrationTheory]
    [InlineData("mssql", 8)]
    [InlineData("mssql", 1)]
    [InlineData("mysql", 8)]
    [InlineData("mysql", 1)]
    [InlineData("mariadb", 8)]
    [InlineData("mariadb", 1)]
    [InlineData("tidb", 8)]
    [InlineData("tidb", 1)]
    [InlineData("clickhouse", 8)]
    [InlineData("clickhouse", 1)]
    public async Task A_tab_without_a_database_never_writes_in_the_one_another_tab_switched_to(string engine, int connections)
    {
        var other = $"q_nodb_{engine}_{connections}";
        await using var h = new TestClickHouse.Host(); // every engine's provider
        h.Services.Sessions.MaxPerProfile = connections;
        var p = await h.Rpc.ProfileSave(WithoutDatabase(engine));
        async Task<string> Open() => (await h.Rpc.SessionOpen(new SessionOpenParams { ProfileId = p.Id, Secret = Secret(engine) })).SessionId;
        async Task Ok(string sid, string sql)
        {
            var ran = await h.RunAsync(sid, sql, confirmed: true);
            Assert.True(ran.Done.State == ExecState.Done, $"{sql}: {ran.Why}");
        }
        async Task<string> Where(string sid)
        {
            var ran = await h.RunAsync(sid, engine switch
            {
                "mssql" => "SELECT DB_NAME() AS d",
                "clickhouse" => "SELECT currentDatabase() AS d",
                _ => "SELECT DATABASE() AS d",
            });
            Assert.True(ran.Done.State == ExecState.Done, ran.Why);
            return MySqlIntegrationTests.Text(ran.Batches[0].Batch, "d") ?? "";
        }
        async Task<string> Rows(string sid)
        {
            var ran = await h.RunAsync(sid, engine switch
            {
                "mssql" => $"SELECT CAST(COUNT(*) AS varchar(10)) AS n FROM {other}.dbo.customers",
                "clickhouse" => $"SELECT toString(count()) AS n FROM {other}.customers",
                _ => $"SELECT CAST(COUNT(*) AS CHAR) AS n FROM {other}.customers",
            });
            Assert.True(ran.Done.State == ExecState.Done, ran.Why);
            return MySqlIntegrationTests.Text(ran.Batches[0].Batch, "n")!;
        }

        var admin = await Open();
        var login = await Where(admin);
        await Ok(admin, $"DROP DATABASE IF EXISTS {other}");
        await Ok(admin, $"CREATE DATABASE {other}");
        try
        {
            await Ok(admin, engine switch
            {
                "mssql" => $"CREATE TABLE {other}.dbo.customers (id int)",
                "clickhouse" => $"CREATE TABLE {other}.customers (id Int32) ENGINE = MergeTree ORDER BY id",
                _ => $"CREATE TABLE {other}.customers (id int)",
            });

            var first = await Open();
            if (engine == "clickhouse") await h.Rpc.SessionChangeDatabase(new ChangeDatabaseParams { SessionId = first, Database = other }); // it refuses a typed USE
            else await Ok(first, $"USE {other}");
            await Ok(first, "INSERT INTO customers VALUES (1)");

            for (var i = 0; i < 2; i++)
            {
                var second = await Open();
                var write = await h.RunAsync(second, "INSERT INTO customers VALUES (2)");
                output.WriteLine($"{engine}/{connections}: {write.Why}");
                Assert.Equal(ExecState.Failed, write.Done.State); // there is no such table where this tab is
                Assert.Equal(login, await Where(second));
            }

            Assert.Equal(other, await Where(first)); // and the tab that switched is still there
            Assert.Equal("1", await Rows(first));
            Assert.InRange(h.Services.Sessions.PoolFor(p, h.Services.Sessions.Get(first).Provider, null).Total, 1, connections);
        }
        finally
        {
            var end = await Open();
            await h.RunAsync(end, engine == "mssql" ? $"ALTER DATABASE {other} SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE {other}" : $"DROP DATABASE IF EXISTS {other}", confirmed: true);
        }
    }
}
