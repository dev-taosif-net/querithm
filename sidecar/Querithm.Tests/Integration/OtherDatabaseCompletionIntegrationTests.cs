using MySqlConnector;
using Querithm.Contract;
using Querithm.Host;

namespace Querithm.Tests.Integration;

/// <summary>
/// Completion Phase 2 slice C6 against the fixtures (QUERITHM_IT=1): a tab on one database, a statement that names a table of
/// another. Before that database is read nothing is offered and no snapshot is made up; once meta.snapshot (the webview asks
/// it on the first keystroke that needs it) has read it, its columns come — and the statement written with the names
/// completion inserts runs on the server.
/// </summary>
public sealed class OtherDatabaseCompletionIntegrationTests
{
    static async Task<string[]> Columns(RpcServer rpc, Dialect dialect, string profileId, string database, string marked)
    {
        var at = marked.IndexOf('|');
        var items = await rpc.LangComplete(new CompleteParams
        {
            DocId = "c6-" + Guid.NewGuid(), Text = marked.Remove(at, 1), Offset = at, Dialect = dialect, ProfileId = profileId, Database = database,
        });
        return [.. items.Where(i => i.Kind == CompletionKind.Column).Select(i => i.InsertText ?? i.Label).Order(StringComparer.Ordinal)];
    }

    static async Task<SchemaSnapshot> Read(RpcServer rpc, Services services, string profileId, string database)
    {
        await rpc.MetaSnapshot(new SnapshotParams { ProfileId = profileId, Database = database });
        await services.Metadata.WaitAsync(profileId, database).WaitAsync(TimeSpan.FromSeconds(60));
        return await rpc.MetaSnapshot(new SnapshotParams { ProfileId = profileId, Database = database });
    }

    /// <param name="other">The other database's twin of <c>q_c6_t</c> (there: id, far; here: id, near) as the statement writes it.</param>
    static async Task Check(RpcServer rpc, Services services, Dialect dialect, string profileId, string here, string there, string other, Func<string, Task> run)
    {
        await Read(rpc, services, profileId, here);
        Assert.Equal(["a.id", "a.near"], await Columns(rpc, dialect, profileId, here, "SELECT * FROM q_c6_t a WHERE |"));
        // Not read yet: nothing, above all not the table this database has under the name.
        Assert.Empty(await Columns(rpc, dialect, profileId, here, $"SELECT a.| FROM {other} a"));
        Assert.DoesNotContain(there, services.Metadata.Cache.Databases(profileId));

        var snap = await Read(rpc, services, profileId, there);
        Assert.Equal(SnapshotStatus.Fresh, snap.Status);
        Assert.Equal(["far", "id"], await Columns(rpc, dialect, profileId, here, $"SELECT a.| FROM {other} a"));
        Assert.Equal(["a.far", "a.id"], await Columns(rpc, dialect, profileId, here, $"SELECT * FROM {other} a WHERE |"));
        Assert.Equal(["far", "id"], await Columns(rpc, dialect, profileId, here, $"INSERT INTO {other} (|"));
        // Both tables of the name, unaliased: each column as the server takes it. SQL Server takes no two in one FROM list
        // (Msg 1013), but one in a subquery; on CockroachDB the one written longer comes first, or its name is the other's.
        var (from, close) = dialect switch { Dialect.Tsql => ($"q_c6_t WHERE EXISTS (SELECT | FROM {other}", ")"), Dialect.CockroachDb => ($"{other}, q_c6_t", ""), _ => ($"q_c6_t, {other}", "") };
        var text = dialect == Dialect.Tsql ? $"SELECT 1 FROM {from}{close}" : $"SELECT | FROM {from}";
        var both = await Columns(rpc, dialect, profileId, here, text);
        Assert.Equal(4, both.Length);
        Assert.Equal(4, both.Distinct().Count());
        await run(text.Replace("|", string.Join(", ", both), StringComparison.Ordinal));
    }

    static async Task MySqlFamily(Func<string, Task> exec, RpcServer rpc, Services services, string profileId, string here, Func<string, Task> run)
    {
        const string there = "q_c6_other";
        await exec($"DROP DATABASE IF EXISTS {there}; CREATE DATABASE {there}; CREATE TABLE {there}.q_c6_t (id INT PRIMARY KEY, far INT); DROP TABLE IF EXISTS q_c6_t; CREATE TABLE q_c6_t (id INT PRIMARY KEY, near INT)");
        try { await Check(rpc, services, Dialect.MySql, profileId, here, there, $"{there}.q_c6_t", run); }
        finally { await exec($"DROP DATABASE IF EXISTS {there}; DROP TABLE IF EXISTS q_c6_t"); }
    }

    [IntegrationTheory, InlineData("mysql"), InlineData("mariadb")]
    public async Task MySql_and_mariadb(string product)
    {
        var (h, p, sid) = await MySqlIntegrationTests.OpenAsync(product);
        await using var _ = h;
        async Task Exec(string sql)
        {
            await using var c = new MySqlConnection($"Server=127.0.0.1;Port={MySqlIntegrationTests.Port(product)};User ID=root;Password={TestHost.MySqlPassword};SslMode=Required;Pooling=False;Database={MySqlIntegrationTests.Db(product)}");
            await c.OpenAsync();
            await using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            await cmd.ExecuteNonQueryAsync();
        }
        await MySqlFamily(Exec, h.Rpc, h.Services, p.Id, MySqlIntegrationTests.Db(product), async sql => Assert.Null((await MySqlIntegrationTests.Run(h, sid, sql)).Done.Error));
    }

    [IntegrationFact]
    public async Task TiDb()
    {
        var (h, p, sid) = await TiDbIntegrationTests.OpenAsync();
        await using var _ = h;
        await MySqlFamily(sql => TiDbIntegrationTests.ExecAsync(sql), h.Rpc, h.Services, p.Id, TiDbIntegrationTests.Db, async sql => Assert.Null((await TiDbIntegrationTests.Run(h, sid, sql)).Done.Error));
    }

    [IntegrationFact]
    public async Task ClickHouse()
    {
        await using var h = new TestClickHouse.Host();
        await h.OpenAsync(TestClickHouse.Http());
        var profileId = h.Services.Sessions.All.Single().Profile.Id;
        const string there = "q_c6_other";
        await TestClickHouse.ExecAsync($"DROP DATABASE IF EXISTS {there}");
        await TestClickHouse.ExecAsync($"CREATE DATABASE {there}");
        await TestClickHouse.ExecAsync($"CREATE TABLE {there}.q_c6_t (id Int32, far Int32) ENGINE = MergeTree ORDER BY id");
        await TestClickHouse.ExecAsync("CREATE OR REPLACE TABLE q_c6_t (id Int32, near Int32) ENGINE = MergeTree ORDER BY id");
        try { await Check(h.Rpc, h.Services, Dialect.ClickHouse, profileId, TestClickHouse.Database, there, $"{there}.q_c6_t", TestClickHouse.ExecAsync); }
        finally
        {
            await TestClickHouse.ExecAsync($"DROP DATABASE IF EXISTS {there}");
            await TestClickHouse.ExecAsync("DROP TABLE IF EXISTS q_c6_t");
        }
    }

    [IntegrationTheory, InlineData("q_c6_other.public.q_c6_t"), InlineData("q_c6_other.q_c6_t")]
    public async Task CockroachDb(string other)
    {
        await using var h = TestCockroach.NewHost();
        var (p, sid) = await TestCockroach.OpenAsync(h);
        async Task Run(string sql)
        {
            var (done, _, id) = await h.RunAsync(sid, sql);
            Assert.True(done.State == ExecState.Done, string.Join("\n", h.Messages(id)) + done.Error?.Message + "\n" + sql);
        }
        await Run("DROP DATABASE IF EXISTS q_c6_other CASCADE; CREATE DATABASE q_c6_other; CREATE TABLE q_c6_other.public.q_c6_t (id INT8 PRIMARY KEY, far INT8); DROP TABLE IF EXISTS q_c6_t; CREATE TABLE q_c6_t (id INT8 PRIMARY KEY, near INT8)");
        try { await Check(h.Rpc, h.Services, Dialect.CockroachDb, p.Id, TestCockroach.Database, "q_c6_other", other, Run); }
        finally { await Run("DROP DATABASE IF EXISTS q_c6_other CASCADE; DROP TABLE IF EXISTS q_c6_t"); }
    }

    [IntegrationTheory, InlineData("q_c6_other.dbo.q_c6_t"), InlineData("q_c6_other..q_c6_t")]
    public async Task SqlServer(string other)
    {
        await using var h = new TestHost();
        await h.EnsureDatabaseAsync(Engine.Mssql, "q_c6_here");
        await h.EnsureDatabaseAsync(Engine.Mssql, "q_c6_other");
        var (p, sid) = await h.OpenMssqlAsync("q_c6_here");
        async Task Run(string sql)
        {
            var (done, _, id) = await h.RunAsync(sid, sql);
            Assert.True(done.State == ExecState.Done, string.Join("\n", h.Messages(id)) + done.Error?.Message + "\n" + sql);
        }
        await Run("""
            DROP TABLE IF EXISTS q_c6_other.dbo.q_c6_t; DROP TABLE IF EXISTS dbo.q_c6_t;
            CREATE TABLE q_c6_other.dbo.q_c6_t (id int PRIMARY KEY, far int); CREATE TABLE dbo.q_c6_t (id int PRIMARY KEY, near int);
            """);
        try { await Check(h.Rpc, h.Services, Dialect.Tsql, p.Id, "q_c6_here", "q_c6_other", other, Run); }
        finally { await Run("DROP TABLE IF EXISTS q_c6_other.dbo.q_c6_t; DROP TABLE IF EXISTS dbo.q_c6_t"); }
    }

    /// <summary>
    /// A database the login may not read: the refresh fails with the server's reason, once — the webview shows it and retries
    /// with growing waits (snapshots.otherDatabase.test.ts) — and completion offers nothing and goes on.
    /// </summary>
    [IntegrationTheory, InlineData("mysql"), InlineData("mariadb")]
    public async Task A_database_the_login_may_not_read_fails_with_the_reason(string product)
    {
        await MySqlIntegrationTests.EnsureDatabaseAsync(product);
        var here = MySqlIntegrationTests.Db(product);
        async Task Exec(string sql)
        {
            await using var c = new MySqlConnection($"Server=127.0.0.1;Port={MySqlIntegrationTests.Port(product)};User ID=root;Password={TestHost.MySqlPassword};SslMode=Required;Pooling=False;Database={here}");
            await c.OpenAsync();
            await using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            await cmd.ExecuteNonQueryAsync();
        }
        await Exec($"""
            DROP DATABASE IF EXISTS q_c6_secret; CREATE DATABASE q_c6_secret; CREATE TABLE q_c6_secret.t (id INT);
            DROP USER IF EXISTS q_c6_user; CREATE USER q_c6_user IDENTIFIED BY '{TestHost.MySqlPassword}'; GRANT ALL ON {here}.* TO q_c6_user;
            """);
        var h = new MySqlIntegrationTests.Host();
        try
        {
            var p = await h.Rpc.ProfileSave(MySqlIntegrationTests.ProfileFor(product) with { Username = "q_c6_user" });
            await h.Rpc.SessionOpen(new SessionOpenParams { ProfileId = p.Id, Secret = TestHost.MySqlPassword });
            await h.Rpc.MetaSnapshot(new SnapshotParams { ProfileId = p.Id, Database = "q_c6_secret" });
            await h.Services.Metadata.WaitAsync(p.Id, "q_c6_secret").WaitAsync(TimeSpan.FromSeconds(60));
            // What the webview gets with meta.updated, and shows in the list.
            var failed = h.Notifier.Of<MetaUpdatedEvent>().Last(e => e.Database == "q_c6_secret");
            Assert.Equal(SnapshotStatus.Error, failed.Status);
            Assert.Contains("denied", failed.Error, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(await Columns(h.Rpc, Dialect.MySql, p.Id, here, "SELECT a.| FROM q_c6_secret.t a"));
        }
        finally
        {
            await h.DisposeAsync();
            await Exec("DROP DATABASE IF EXISTS q_c6_secret; DROP USER IF EXISTS q_c6_user");
        }
    }
}
