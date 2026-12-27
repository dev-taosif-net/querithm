using System.Diagnostics;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core.Sessions;
using Xunit.Abstractions;

namespace Querithm.Tests.Integration;

/// <summary>
/// ARCHITECTURE §6 rule 8 on the real servers (QUERITHM_IT=1): what a tab set on its connection is there for its own next run and gone for
/// everybody else, whether the engine undoes it with a reset or the connection is closed. The pool holds one connection
/// here, so the next tab always gets what the one before it left. SQLite and DuckDB tabs have a connection of their own.
/// </summary>
public sealed class SessionResetIntegrationTests(ITestOutputHelper output)
{
    /// <summary>
    /// What a tab runs, and a query whose <c>v</c> shows it. <paramref name="Replaces"/>: this one no reset undoes, so the connection must go.
    /// <paramref name="Ddl"/>: Querithm reads the catalog after it, on the only connection of a pool of one, so the tab itself keeps it only in a larger pool.
    /// </summary>
    public sealed record Setting(string Sql, string Probe, bool Replaces = false, bool Ddl = false);

    static readonly Setting[] OnMySql =
    [
        new("SET sql_mode = ''", "SELECT @@sql_mode AS v"),
        new("SET NAMES latin1", "SELECT CONCAT(@@character_set_client, ' ', @@character_set_results, ' ', @@collation_connection) AS v"),
        new("SET SESSION group_concat_max_len = 5", "SELECT CAST(@@group_concat_max_len AS CHAR) AS v"),
        new("SET time_zone = '+05:00'", "SELECT @@time_zone AS v"),
        new("SET @tenant = 5", "SELECT IFNULL(CAST(@tenant AS CHAR), 'none') AS v"),
        new("SET SESSION TRANSACTION ISOLATION LEVEL READ COMMITTED", "SELECT @@transaction_isolation AS v"),
        new("PREPARE q_reset_p FROM 'SELECT 1'; SET @tenant = 6", "SELECT IFNULL(CAST(@tenant AS CHAR), 'none') AS v"),
    ];

    static readonly Setting MySqlTemp = new("CREATE TEMPORARY TABLE q_reset_temp (a int)", "SELECT IF(COUNT(*) = 0, 'gone', 'there') AS v FROM q_reset_temp", Ddl: true);

    static Setting[] SettingsOf(string engine) => engine switch
    {
        "mssql" =>
        [
            new("SET DATEFORMAT dmy", "SELECT date_format AS v FROM sys.dm_exec_sessions WHERE session_id = @@SPID"),
            new("SET LANGUAGE French", "SELECT @@LANGUAGE AS v"),
            new("SET ROWCOUNT 1", "DECLARE @t TABLE (a int); INSERT @t VALUES (1), (2); SELECT CAST(COUNT(*) AS varchar(5)) AS v FROM @t"),
            new("CREATE TABLE #q_reset (a int)", "SELECT CASE WHEN OBJECT_ID('tempdb..#q_reset') IS NULL THEN 'gone' ELSE 'there' END AS v", Ddl: true),
            new("EXEC sp_set_session_context N'tenant', N'5'", "SELECT ISNULL(CAST(SESSION_CONTEXT(N'tenant') AS nvarchar(20)), 'none') AS v"),
            new("SET TRANSACTION ISOLATION LEVEL SERIALIZABLE", "SELECT CAST(transaction_isolation_level AS varchar(5)) AS v FROM sys.dm_exec_sessions WHERE session_id = @@SPID"),
        ],
        "pg" =>
        [
            new("SET search_path = pg_catalog", "SELECT current_setting('search_path') AS v"),
            new("SET ROLE pg_monitor", "SELECT current_user::text AS v"),
            new("SELECT set_config('app.tenant', '5', false)", "SELECT coalesce(current_setting('app.tenant', true), '') AS v"),
            new("CREATE TEMP TABLE q_reset (a int)", "SELECT CASE WHEN to_regclass('pg_temp.q_reset') IS NULL THEN 'gone' ELSE 'there' END AS v", Ddl: true),
            new("SET application_name = 'x'", "SELECT current_setting('application_name') AS v"),
            new("SELECT pg_advisory_lock(715)", "SELECT count(*)::text AS v FROM pg_locks WHERE locktype = 'advisory' AND pid = pg_backend_pid()"),
        ],
        "cockroachdb" =>
        [
            new("SET search_path = pg_catalog", "SELECT current_setting('search_path') AS v"),
            new("SET application_name = 'x'", "SELECT current_setting('application_name') AS v"),
            new("SET timezone = 'Asia/Dhaka'", "SELECT current_setting('timezone') AS v"),
        ],
        "mysql" or "mariadb" => [.. OnMySql, new("SET ROLE q_reset_role", "SELECT IFNULL(CURRENT_ROLE(), 'NONE') AS v", Replaces: true)],
        "tidb" => [.. OnMySql.Where(s => !s.Sql.Contains("ISOLATION")), new("SET ROLE q_reset_role", "SELECT CURRENT_ROLE() AS v"),
            new("SET SESSION max_execution_time = 60000", "SELECT CAST(@@max_execution_time AS CHAR) AS v")],
        "oracle" =>
        [
            new("ALTER SESSION SET CURRENT_SCHEMA = SYSTEM", "SELECT SYS_CONTEXT('USERENV', 'CURRENT_SCHEMA') AS \"v\" FROM dual"),
            new("ALTER SESSION SET NLS_DATE_FORMAT = 'YYYY'", "SELECT value AS \"v\" FROM nls_session_parameters WHERE parameter = 'NLS_DATE_FORMAT'"),
            new("BEGIN DBMS_SESSION.SET_IDENTIFIER('x'); END;", "SELECT NVL(SYS_CONTEXT('USERENV', 'CLIENT_IDENTIFIER'), 'none') AS \"v\" FROM dual"),
        ],
        _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, "no settings for this engine"),
    };

    static (Profile Profile, string Secret, bool Resets) Target(string engine) => engine switch
    {
        "mssql" => (new Profile
        {
            Id = "", Name = engine, Engine = Engine.Mssql, Host = TestHost.MssqlHost, Port = TestHost.MssqlPort, Auth = AuthKind.Sql, Username = "sa",
            TlsMode = TlsMode.Mandatory, TrustCert = true, DatabaseDefault = "tempdb",
        }, TestHost.MssqlPassword, false),
        "pg" => (new Profile
        {
            Id = "", Name = engine, Engine = Engine.Pg, Host = TestHost.PgHost, Port = 54329, Auth = AuthKind.Password, Username = "postgres", TlsMode = TlsMode.Prefer, DatabaseDefault = "postgres",
        }, TestHost.PgPassword, true),
        "cockroachdb" => (TestCockroach.Profile(), TestCockroach.Password, true),
        "mysql" or "mariadb" => (MySqlIntegrationTests.ProfileFor(engine), TestHost.MySqlPassword, true),
        "tidb" => (TiDbIntegrationTests.ProfileFor() with { CommandTimeoutS = 77 }, TestHost.TiDbPassword, true),
        "oracle" => (new Profile
        {
            Id = "", Name = engine, Engine = Engine.Oracle, Host = "127.0.0.1", Port = OracleIntegrationTests.Port, Auth = AuthKind.Password,
            Username = OracleIntegrationTests.AppUser, DatabaseDefault = OracleIntegrationTests.Service, TlsMode = TlsMode.Disable, TimeoutS = 30,
        }, FixtureSecrets.Password("oracle"), false),
        _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, "no fixture profile for this engine"),
    };

    sealed class Rig(TestClickHouse.Host host, Profile profile, string secret) : IAsyncDisposable
    {
        int _opened;
        public TestClickHouse.Host Host => host;
        public Pool Pool { get; private set; } = null!;
        /// <summary>Connections the pool has signed in with so far.</summary>
        public int Opened => Volatile.Read(ref _opened);

        public static async Task<Rig> StartAsync(string engine, int connections = 1)
        {
            var (profile, secret, _) = Target(engine);
            var host = new TestClickHouse.Host(); // every engine's provider
            host.Services.Sessions.MaxPerProfile = connections;
            // Without metadata yet, the first rows have the catalog read for their edit verdict: on the only connection of this pool, where that
            // read came between a tab's SET and its next run (TiDB in CI, 2026-12-27).
            host.Services.Executions.RefreshMetadata = null;
            var rig = new Rig(host, await host.Rpc.ProfileSave(profile), secret);
            var first = await rig.OpenAsync();
            rig.Pool = host.Services.Sessions.PoolFor(rig.Saved, host.Services.Sessions.Get(first).Provider, profile.Engine is Engine.Pg or Engine.CockroachDb ? profile.DatabaseDefault : null);
            rig.Pool.Opened += _ => Interlocked.Increment(ref rig._opened);
            await rig.CloseAsync(first);
            return rig;
        }

        Profile Saved => profile;

        public async Task<string> OpenAsync() => (await host.Rpc.SessionOpen(new SessionOpenParams { ProfileId = profile.Id, Secret = secret })).SessionId;
        public Task CloseAsync(string sid) => host.Rpc.SessionClose(new SessionCloseParams { SessionId = sid });

        public async Task<TestClickHouse.Host.Ran> Ok(string sid, string sql)
        {
            var ran = await host.RunAsync(sid, sql, confirmed: true);
            Assert.True(ran.Done.State == ExecState.Done, $"{sql}: {ran.Why}");
            return ran;
        }

        public async Task<string> Value(string sid, string probe) => MySqlIntegrationTests.Text((await Ok(sid, probe)).Batches[0].Batch, "v") ?? "";

        public ValueTask DisposeAsync() => host.DisposeAsync();
    }

    /// <summary>
    /// Two imports of the same shape, each on a tab of its own, one after the other on the only connection there is: MySQL's driver went on with
    /// the statement it had prepared for the first, which the reset between them had dropped on the server.
    /// </summary>
    [IntegrationTheory]
    [InlineData("mssql", "tempdb", "dbo")]
    [InlineData("pg", "postgres", "public")]
    [InlineData("cockroachdb", null, "public")]
    [InlineData("mysql", null, null)]
    [InlineData("mariadb", null, null)]
    [InlineData("tidb", null, null)]
    public async Task An_import_works_again_from_the_next_tab(string engine, string? database, string? schema)
    {
        await using var r = await Rig.StartAsync(engine);
        var dir = Directory.CreateTempSubdirectory("qreset-").FullName;
        var csv = Path.Combine(dir, "rows.csv");
        await File.WriteAllLinesAsync(csv, ["id", .. Enumerable.Range(1, 2_100).Select(i => $"{i}")]);
        var set = await r.OpenAsync();
        database ??= r.Host.Services.Sessions.Get(set).Database;
        schema ??= database;
        await r.Ok(set, "DROP TABLE IF EXISTS q_reset_import");
        await r.Ok(set, "CREATE TABLE q_reset_import (id int)");
        await r.CloseAsync(set);
        try
        {
            for (var round = 1; round <= 3; round++)
            {
                var tab = await r.OpenAsync();
                var ins = await r.Host.Rpc.ImportInspect(new ImportInspectParams { FileToken = csv, FilePath = csv });
                var run = await r.Host.Rpc.ImportRun(new ImportRunParams { SessionId = tab, InspectionId = ins.InspectionId, FileToken = csv, FilePath = csv, Schema = schema, Table = "q_reset_import" });
                ImportProgressEvent? done = null;
                for (var i = 0; i < 2_000 && done == null; i++)
                {
                    done = r.Host.Notifier.Of<ImportProgressEvent>().FirstOrDefault(e => e.JobId == run.JobId && e.Done);
                    if (done == null) await Task.Delay(25);
                }
                Assert.True(done is { Error: null, RowsLoaded: 2_100 }, $"{engine}, import {round}: {done?.Error ?? $"{done?.RowsLoaded} rows"}");
                await r.CloseAsync(tab);
            }
        }
        finally
        {
            await r.Host.RunAsync(await r.OpenAsync(), "DROP TABLE IF EXISTS q_reset_import", confirmed: true);
            Directory.Delete(dir, true);
        }
    }

    /// <summary>A role the fixture's root may switch to; dropped again at the end.</summary>
    static async Task RoleAsync(Rig r, string engine, bool create)
    {
        if (engine is not ("mysql" or "mariadb" or "tidb")) return;
        // Past Querithm: after a DDL statement of a tab it reads the catalog, on the only connection of this pool, and that read
        // came between a tab's SET and its next run (MariaDB in CI, 2026-12-27).
        var (profile, secret, _) = Target(engine);
        Querithm.Providers.MySql.MySqlProvider provider = engine == "tidb" ? new Querithm.Providers.MySql.TiDbProvider() : new Querithm.Providers.MySql.MySqlProvider();
        await using var c = new MySqlConnector.MySqlConnection(provider.BuildConnectionString(profile, secret, null));
        await c.OpenAsync();
        foreach (var sql in create ? ["CREATE ROLE IF NOT EXISTS q_reset_role", engine == "mariadb" ? "GRANT q_reset_role TO 'root'@'%'" : "GRANT q_reset_role TO CURRENT_USER()"]
            : new[] { "DROP ROLE IF EXISTS q_reset_role" })
        {
            await using var cmd = new MySqlConnector.MySqlCommand(sql, c);
            await cmd.ExecuteNonQueryAsync();
        }
    }

    [IntegrationTheory]
    [InlineData("mssql")]
    [InlineData("pg")]
    [InlineData("cockroachdb")]
    [InlineData("mysql")]
    [InlineData("mariadb")]
    [InlineData("tidb")]
    [InlineData("oracle")]
    public async Task What_a_tab_set_is_there_for_itself_and_gone_for_the_next_tab(string engine)
    {
        await using var r = await Rig.StartAsync(engine);
        await RoleAsync(r, engine, create: true);
        try
        {
            foreach (var setting in SettingsOf(engine))
            {
                var fresh = await r.OpenAsync();
                var asOpened = await r.Value(fresh, setting.Probe);
                await r.CloseAsync(fresh);
                var before = r.Opened;

                var one = await r.OpenAsync();
                await r.Ok(one, setting.Sql);
                if (!setting.Ddl) Assert.NotEqual(asOpened, await r.Value(one, setting.Probe));

                // The tab is still open, and the only connection is the one it used.
                var two = await r.OpenAsync();
                Assert.Equal(asOpened, await r.Value(two, setting.Probe));
                Assert.Equal(Target(engine).Resets && !setting.Replaces ? 0 : 1, r.Opened - before);
                Assert.Equal(1, r.Pool.Total);

                // The same again with the tab closed.
                await r.Ok(one, setting.Sql);
                await r.CloseAsync(one);
                Assert.Equal(asOpened, await r.Value(two, setting.Probe));
                await r.CloseAsync(two);
                output.WriteLine($"{engine}: {setting.Sql} -> {asOpened}");
            }
        }
        finally { await RoleAsync(r, engine, create: false); }
    }

    /// <summary>A temporary table is there for its tab's next runs, whatever else goes on, and for nobody else.</summary>
    [IntegrationTheory]
    [InlineData("mssql")]
    [InlineData("pg")]
    [InlineData("mysql")]
    [InlineData("mariadb")]
    [InlineData("tidb")]
    public async Task A_temporary_table_stays_with_its_tab(string engine)
    {
        await using var r = await Rig.StartAsync(engine, connections: 4);
        var temp = engine is "mssql" ? "#q_reset" : engine is "pg" ? "q_reset" : "q_reset_temp";
        var one = await r.OpenAsync();
        await r.Ok(one, (engine is "mssql" or "pg" ? SettingsOf(engine).Single(s => s.Ddl) : MySqlTemp).Sql);
        for (var i = 0; i < 5; i++)
        {
            await r.Ok(one, $"INSERT INTO {temp} VALUES ({i})");
            Assert.Equal(ExecState.Failed, (await r.Host.RunAsync(await r.OpenAsync(), $"INSERT INTO {temp} VALUES (1)")).Done.State);
        }
        await r.CloseAsync(one);
        for (var i = 0; i < 5; i++) Assert.Equal(ExecState.Failed, (await r.Host.RunAsync(await r.OpenAsync(), $"INSERT INTO {temp} VALUES (1)")).Done.State);
    }

    /// <summary>The damage itself: an unqualified write after another tab's schema change goes to this tab's own schema.</summary>
    [IntegrationTheory]
    [InlineData("pg")]
    [InlineData("cockroachdb")]
    [InlineData("oracle")]
    public async Task A_write_never_goes_to_the_schema_another_tab_chose(string engine)
    {
        await using var r = await Rig.StartAsync(engine);
        var admin = await r.OpenAsync();
        var (other, use) = engine == "oracle" ? ("SYSTEM", "ALTER SESSION SET CURRENT_SCHEMA = SYSTEM") : ("q_reset_other", "SET search_path = q_reset_other");
        if (engine != "oracle") await r.Ok(admin, $"DROP TABLE IF EXISTS public.q_reset_customers; DROP SCHEMA IF EXISTS {other} CASCADE; CREATE SCHEMA {other}; CREATE TABLE {other}.q_reset_customers (id int); CREATE TABLE public.q_reset_customers (id int)");
        else await r.Ok(admin, "CREATE TABLE q_reset_customers (id NUMBER)");
        try
        {
            var one = await r.OpenAsync();
            await r.Ok(one, use);
            if (engine == "oracle") Assert.Equal(ExecState.Failed, (await r.Host.RunAsync(one, "INSERT INTO q_reset_customers VALUES (1)")).Done.State); // SYSTEM has no such table
            else await r.Ok(one, "INSERT INTO q_reset_customers VALUES (1)");
            await r.CloseAsync(one);

            await r.Ok(await r.OpenAsync(), "INSERT INTO q_reset_customers VALUES (2)");
            var count = engine == "oracle" ? "SELECT TO_CHAR(COUNT(*)) AS \"v\" FROM q_reset_customers WHERE id = 2" : "SELECT count(*)::text AS v FROM public.q_reset_customers WHERE id = 2";
            Assert.Equal("1", await r.Value(await r.OpenAsync(), count));
        }
        finally
        {
            await r.Host.RunAsync(await r.OpenAsync(), engine == "oracle" ? "DROP TABLE q_reset_customers PURGE" : $"DROP TABLE IF EXISTS public.q_reset_customers; DROP SCHEMA IF EXISTS {other} CASCADE", confirmed: true);
        }
    }

    /// <summary>LOCK TABLES of a closed tab held everybody's writes until the pool closed the connection, five minutes later.</summary>
    [IntegrationTheory]
    [InlineData("mysql")]
    [InlineData("mariadb")]
    public async Task A_table_a_closed_tab_locked_is_free_at_once(string engine)
    {
        await using var r = await Rig.StartAsync(engine);
        await using var elsewhere = await Rig.StartAsync(engine); // its own pool: nobody borrows the locking connection
        var admin = await elsewhere.OpenAsync();
        await elsewhere.Ok(admin, "DROP TABLE IF EXISTS q_reset_locked; CREATE TABLE q_reset_locked (id int); SET SESSION lock_wait_timeout = 10");
        try
        {
            var one = await r.OpenAsync();
            await r.Ok(one, "LOCK TABLES q_reset_locked WRITE");
            await r.CloseAsync(one);
            var clock = Stopwatch.StartNew();
            await elsewhere.Ok(admin, "INSERT INTO q_reset_locked VALUES (1)");
            output.WriteLine($"{engine}: the table was free after {clock.ElapsedMilliseconds} ms");
            Assert.True(clock.Elapsed < TestTime.Of(TimeSpan.FromSeconds(5)), $"{clock.ElapsedMilliseconds} ms"); // not at the pool's next sweep
        }
        finally { await elsewhere.Host.RunAsync(admin, "DROP TABLE IF EXISTS q_reset_locked", confirmed: true); }
    }

    /// <summary>
    /// §14 "Session reset": what a hand-over from one tab to another costs, beside a connection that stays with its tab. On an engine
    /// without a reset that is a new sign-in, paid only after a statement that left something.
    /// </summary>
    [IntegrationTheory]
    [InlineData("mssql")]
    [InlineData("pg")]
    [InlineData("cockroachdb")]
    [InlineData("mysql")]
    [InlineData("mariadb")]
    [InlineData("tidb")]
    [InlineData("oracle")]
    public async Task What_a_hand_over_costs(string engine)
    {
        await using var r = await Rig.StartAsync(engine);
        var resets = Target(engine).Resets;
        await r.Ok(await r.OpenAsync(), engine == "oracle" ? "SELECT 1 AS v FROM dual" : "SELECT 1 AS v"); // signed in, and everything compiled
        async Task<double> MedianAsync(bool handOver, int rounds)
        {
            var took = new List<double>();
            for (var i = 0; i < rounds; i++)
            {
                var clock = Stopwatch.StartNew();
                var c = await r.Pool.BorrowForTabAsync(null, null, CancellationToken.None, handOver ? $"tab{i}" : "tab");
                took.Add(clock.Elapsed.TotalMilliseconds);
                c.WillLeave(handOver ? $"tab{i}" : "tab", SessionTrace.Kept);
                r.Pool.Return(c);
            }
            return took.Order().ElementAt(took.Count / 2);
        }
        var own = await MedianAsync(false, 100);
        var handed = await MedianAsync(true, resets ? 100 : 20);
        output.WriteLine($"{engine}: same tab {own:0.000} ms, {(resets ? "reset" : "new sign-in")} {handed:0.0} ms");
        Assert.True(handed < TestTime.Budget(resets ? 100 : 1000), $"{engine}: a hand-over took {handed:0.0} ms");
    }
}
