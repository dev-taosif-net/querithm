using System.Collections.Concurrent;
using Microsoft.Extensions.Logging.Abstractions;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core;
using Querithm.Core.Execution;
using Querithm.Core.Sessions;
using Querithm.Core.Store;
using Querithm.Intelligence.Cassandra;
using Querithm.Intelligence.ClickHouse;
using Querithm.Intelligence.MySql;
using Querithm.Intelligence.Oracle;
using Querithm.Intelligence.PgSql;
using Querithm.Intelligence.TSql;
using Querithm.Providers.Cassandra;
using Querithm.Providers.ClickHouse;
using Querithm.Providers.MySql;
using Querithm.Providers.Oracle;
using Querithm.Providers.Postgres;
using Querithm.Providers.Postgres.CockroachDb;
using Querithm.Providers.SqlServer;
using Querithm.Tests.Fakes;

namespace Querithm.Tests;

/// <summary>
/// A tab with no database picked, on a profile without a default one, runs where the server puts a new connection — never in
/// the database another tab switched a pooled connection to (ARCHITECTURE §6 rule 1, docs/plans/cassandra.md D4). Before,
/// the pool handed any idle connection to a borrow that named no database: a write could go to another tab's database.
/// The engines are fakes with each engine's real traits and classifier; the server cases are in PooledDatabaseIntegrationTests.
/// </summary>
public sealed class PooledDatabaseTests
{
    static readonly TimeSpan Wait = TestTime.Of(TimeSpan.FromSeconds(5));
    const string Shop = "shop";

    /// <summary>One engine as the pool sees it: its traits, where a login lands ("" = in no database), and whether the driver hears of a USE.</summary>
    static (Engine Engine, IDialectService Language, EngineTraits Traits, string LoginDatabase) Shape(string engine) => engine switch
    {
        "sqlserver" => (Engine.Mssql, new TSqlLanguageService(), new SqlServerProvider().Traits, "master"),
        "mysql" => (Engine.MySql, new MySqlLanguageService(), new MySqlProvider().Traits, ""),
        "tidb" => (Engine.TiDb, new TiDbLanguageService(), new TiDbProvider().Traits, ""),
        "clickhouse" => (Engine.ClickHouse, new ClickHouseLanguageService(), new ClickHouseProvider().Traits, ""),
        "cassandra" => (Engine.Cassandra, new CassandraLanguageService(), new CassandraProvider().Traits, ""),
        "oracle" => (Engine.Oracle, new OracleLanguageService(), new OracleProvider().Traits, "FREEPDB1"),
        "postgres" => (Engine.Pg, new PgLanguageService(), new PostgresProvider().Traits, "postgres"),
        "cockroachdb" => (Engine.CockroachDb, new CockroachDbLanguageService(), new CockroachDbProvider().Traits, "defaultdb"),
        _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, "no shape for this engine"),
    };

    sealed class Rig : IAsyncDisposable
    {
        readonly string _engine;
        public FakeDbProvider Provider { get; } = new();
        public Profile Profile { get; }
        public SessionManager Sessions { get; }
        public CapturingNotifier Notifier { get; } = new();
        public ExecutionService Executions { get; }
        public InvariantSink Invariants { get; } = FakeDbInvariants.Capture();
        /// <summary>Every statement the tabs ran, with the database the server had the connection in.</summary>
        public ConcurrentQueue<(string Sql, string Database)> Ran { get; } = new();

        public Rig(string engine, int max = 8, string? defaultDatabase = null)
        {
            _engine = engine;
            var shape = Shape(engine);
            Provider.As(shape.Engine, shape.Language);
            Provider.Traits = shape.Traits;
            Provider.OpensIn = shape.LoginDatabase;
            Provider.DatabaseScopedConnections = engine is "postgres" or "cockroachdb";
            Provider.Handler = (cmd, _) =>
            {
                var words = cmd.CommandText.TrimEnd(';').Split(' ');
                if (words is ["USE", var db])
                {
                    // TiDB never tells the driver of a USE; the others do.
                    if (shape.Traits.DatabaseNotReported) cmd.Fake.MovedTo = db;
                    else cmd.Fake.DatabaseName = db;
                }
                else if (words is ["ALTER", "SESSION", "SET", "CONTAINER", "=", var pdb]) cmd.Fake.DatabaseName = pdb;
                else if (words[0] is "DELETE") Ran.Enqueue((cmd.CommandText, cmd.Fake.RunsIn));
                return Task.FromResult(FakeResult.None);
            };
            var store = LocalStore.InMemory();
            var profiles = new ProfileStore(store);
            Profile = profiles.Save(new Profile { Id = "", Name = "fake", Engine = shape.Engine, Host = "h", Auth = shape.Traits.DefaultAuth, Username = "u", DatabaseDefault = defaultDatabase });
            Sessions = new SessionManager(profiles, new ProviderRegistry([Provider]), Notifier, Log.Null) { MaxPerProfile = max };
            Sessions.RememberSecret(Profile.Id, "x");
            Executions = new ExecutionService(Sessions, new CapturingFrames(), Notifier, new HistoryStore(store), Log.Null);
            Invariants.LockHeld = () => Pool.LockHeldByCurrentThread;
        }

        public Pool Pool => Sessions.PoolFor(Profile, Provider, null);
        public Session Open(string? database = null) =>
            Sessions.Get(Sessions.Open(new SessionOpenParams { ProfileId = Profile.Id, Secret = "x", Database = database }).SessionId);

        public async Task Run(Session s, string sql)
        {
            var id = Executions.Execute(new QueryExecuteParams { SessionId = s.Id, Sql = sql, Options = new ExecuteOptions { NoHistory = true, ConfirmedDestructive = true } }).ExecutionId!;
            Assert.Equal(ExecState.Done, (await Notifier.WaitDone(id, (int)Wait.TotalMilliseconds)).State);
        }

        /// <summary>The tab goes to another database the way its engine's user does it.</summary>
        public Task Switch(Session s, string database) => _engine switch
        {
            // ClickHouse refuses a typed USE: the toolbar's database picker switches it.
            "clickhouse" => Sessions.ChangeDatabaseAsync(new ChangeDatabaseParams { SessionId = s.Id, Database = database }, CancellationToken.None),
            "oracle" => Run(s, $"ALTER SESSION SET CONTAINER = {database}"),
            _ => Run(s, $"USE {database}"),
        };

        /// <summary>Runs an unqualified write and says which database it reached.</summary>
        public async Task<string> WriteLandsIn(Session s)
        {
            Ran.Clear();
            await Run(s, "DELETE FROM customers WHERE id = 1");
            return Assert.Single(Ran).Database;
        }

        public async ValueTask DisposeAsync()
        {
            await Executions.DisposeAsync();
            await Sessions.DisposeAsync();
            Assert.Empty(Invariants.Violations);
        }
    }

    /// <summary>"Fetch all rows" runs the text again only where it ran: a run that switched says where it began, and not only where it ended (open item of 2026-12-22).</summary>
    [Theory]
    [InlineData("sqlserver")]
    [InlineData("mysql")]
    [InlineData("oracle")]
    public async Task A_run_says_which_database_it_began_in_even_where_the_tab_picked_none(string engine)
    {
        await using var rig = new Rig(engine);
        var tab = rig.Open();
        await rig.Switch(tab, "other");
        var done = Assert.Single(rig.Notifier.Of<QueryDoneEvent>());
        Assert.Equal((rig.Provider.OpensIn is { Length: > 0 } login ? login : null, "other"), (done.StartDatabase, done.Database)); // MySQL's login has none
        await rig.Run(tab, "DELETE FROM customers WHERE id = 1");
        done = rig.Notifier.Of<QueryDoneEvent>().Last();
        Assert.Equal(("other", "other"), (done.StartDatabase, done.Database));
    }

    [Theory]
    [InlineData("sqlserver")]
    [InlineData("mysql")]
    [InlineData("tidb")]
    [InlineData("clickhouse")]
    [InlineData("cassandra")]
    [InlineData("oracle")]
    public async Task A_tab_without_a_database_never_writes_in_the_one_another_tab_switched_to(string engine)
    {
        await using var rig = new Rig(engine);
        var login = Shape(engine).LoginDatabase;
        var first = rig.Open();
        await rig.Switch(first, Shop);

        var second = rig.Open();
        Assert.Equal(login, await rig.WriteLandsIn(second));
        Assert.NotEqual(Shop, second.Database);
        // Again: the tab's next run is as much its own.
        Assert.Equal(login, await rig.WriteLandsIn(second));
    }

    /// <summary>The tab that switched goes on in the database it chose, beside a tab that chose none.</summary>
    [Theory]
    [InlineData("sqlserver")]
    [InlineData("mysql")]
    [InlineData("clickhouse")]
    [InlineData("cassandra")]
    [InlineData("oracle")]
    public async Task The_tab_that_switched_keeps_its_database_beside_one_without(string engine)
    {
        await using var rig = new Rig(engine);
        var login = Shape(engine).LoginDatabase;
        var first = rig.Open();
        await rig.Switch(first, Shop);
        var second = rig.Open();
        for (var round = 0; round < 3; round++)
        {
            Assert.Equal(login, await rig.WriteLandsIn(second));
            Assert.Equal(Shop, await rig.WriteLandsIn(first));
        }
        Assert.Equal(2, rig.Provider.Opened.Count); // each tab found its own kind of connection again
    }

    /// <summary>A connection nobody moved is used again: a tab without a database costs one sign-in, not one per run.</summary>
    [Theory]
    [InlineData("sqlserver", 1)]
    [InlineData("mysql", 1)]
    [InlineData("clickhouse", 1)]
    [InlineData("cassandra", 1)]
    [InlineData("oracle", 1)]
    [InlineData("tidb", 1)] // a USE may have moved it and the driver would not hear of it: the server is asked where it stands
    public async Task A_connection_that_is_still_where_it_opened_is_used_again(string engine, int opened)
    {
        await using var rig = new Rig(engine);
        var login = Shape(engine).LoginDatabase;
        for (var i = 0; i < 3; i++) Assert.Equal(login, await rig.WriteLandsIn(rig.Open()));
        Assert.Equal(opened, rig.Provider.Opened.Count);
    }

    /// <summary>Not affected: a profile with a default database names one in every borrow, so one connection is switched back and used again.</summary>
    [Theory]
    [InlineData("sqlserver")]
    [InlineData("mysql")]
    [InlineData("tidb")]
    [InlineData("clickhouse")]
    [InlineData("cassandra")]
    public async Task With_a_default_database_one_connection_serves_every_tab(string engine)
    {
        await using var rig = new Rig(engine, defaultDatabase: "sales");
        var first = rig.Open();
        await rig.Switch(first, Shop);
        Assert.Equal("sales", await rig.WriteLandsIn(rig.Open()));
        Assert.Single(rig.Provider.Opened);
    }

    /// <summary>Not affected: PostgreSQL and CockroachDB have a pool per database, and a connection never leaves its own.</summary>
    [Theory]
    [InlineData("postgres")]
    [InlineData("cockroachdb")]
    public async Task Engines_with_a_pool_per_database_go_on_using_one_connection(string engine)
    {
        await using var rig = new Rig(engine);
        for (var i = 0; i < 3; i++) Assert.Equal(Shape(engine).LoginDatabase, await rig.WriteLandsIn(rig.Open()));
        Assert.Single(rig.Provider.Opened);
    }

    /// <summary>Full pool: the switched connection is closed and a new one opened in its slot, so the limit holds.</summary>
    [Theory]
    [InlineData("sqlserver")]
    [InlineData("mysql")]
    [InlineData("tidb")]
    [InlineData("clickhouse")]
    [InlineData("cassandra")]
    [InlineData("oracle")]
    public async Task In_a_full_pool_a_switched_connection_is_replaced_in_its_slot(string engine)
    {
        await using var rig = new Rig(engine, max: 1);
        await rig.Switch(rig.Open(), Shop);
        Assert.Equal(Shape(engine).LoginDatabase, await rig.WriteLandsIn(rig.Open()));
        Assert.Equal(1, rig.Pool.Total);
        Assert.Equal([1, 0], rig.Provider.Opened.Select(c => c.DisposeCount));
    }

    /// <summary>A tab that waited in a full pool is handed whatever came back: a switched connection is replaced then too.</summary>
    [Theory]
    [InlineData("sqlserver")]
    [InlineData("mysql")]
    [InlineData("tidb")]
    [InlineData("clickhouse")]
    [InlineData("cassandra")]
    [InlineData("oracle")]
    public async Task A_queued_tab_that_is_handed_a_switched_connection_replaces_it(string engine)
    {
        await using var rig = new Rig(engine, max: 1);
        var switched = await rig.Pool.BorrowAsync(Shop, null, CancellationToken.None);
        var tab = rig.Open();
        var write = rig.WriteLandsIn(tab);
        await Until(() => rig.Pool.WaiterCount == 1);
        rig.Pool.Return(switched);
        Assert.Equal(Shape(engine).LoginDatabase, await write.WaitAsync(Wait));
        Assert.Equal(1, rig.Pool.Total);
        Assert.Equal([1, 0], rig.Provider.Opened.Select(c => c.DisposeCount));
    }

    // ------------------------------------------------------------------ the replacement itself, on the pool

    static async Task Until(Func<bool> reached)
    {
        var end = DateTime.UtcNow + Wait;
        while (!reached())
        {
            Assert.True(DateTime.UtcNow < end, "the state was not reached in time");
            await Task.Delay(5);
        }
    }

    sealed class PoolRig : IDisposable
    {
        public FakeDbProvider Provider { get; } = new() { OpensIn = "" };
        public Pool Pool { get; }
        public InvariantSink Invariants { get; } = FakeDbInvariants.Capture();

        public PoolRig(int max = 1)
        {
            var profile = new Profile { Id = "p", Name = "p", Engine = Engine.MySql, Host = "h" };
            Pool = new Pool("k", profile, Provider, null, (db, ct) => Provider.OpenAsync(profile, null, db, null, ct), max, NullLogger.Instance);
            Invariants.LockHeld = () => Pool.LockHeldByCurrentThread;
        }

        /// <summary>An idle connection that stands in another tab's database.</summary>
        public async Task<FakeDbConnection> SwitchedIdleAsync()
        {
            var c = await Pool.BorrowAsync(null, null, CancellationToken.None);
            c.Db.ChangeDatabase(Shop);
            Pool.Return(c);
            return (FakeDbConnection)c.Db;
        }

        public void Dispose() => Assert.Empty(Invariants.Violations);
    }

    [Fact]
    public async Task A_tab_cancelled_while_the_old_connection_closes_goes_at_once_and_the_slot_follows_the_close()
    {
        using var rig = new PoolRig();
        var old = await rig.SwitchedIdleAsync();
        old.DisposeGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource();
        var tab = rig.Pool.BorrowForTabAsync(null, null, cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tab.WaitAsync(Wait));

        // The old connection is still closing: it holds its slot, so nobody opens a second one beside it.
        var next = rig.Pool.BorrowForTabAsync(null, null, CancellationToken.None);
        Assert.Equal((1, 1), (rig.Pool.Total, rig.Pool.WaiterCount));
        Assert.Single(rig.Provider.Opened);

        old.DisposeGate.SetResult();
        var c = await next.WaitAsync(Wait);
        Assert.NotSame(old, c.Db);
        Assert.Equal((1, 1), (rig.Pool.Total, old.DisposeCount));
        rig.Pool.Return(c);
    }

    [Fact]
    public async Task A_tab_cancelled_while_its_replacement_opens_passes_the_slot_on()
    {
        using var rig = new PoolRig();
        var old = await rig.SwitchedIdleAsync();
        var opening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Provider.OnOpen = async ct => { opening.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); };
        using var cts = new CancellationTokenSource();
        var tab = rig.Pool.BorrowForTabAsync(null, null, cts.Token);
        await opening.Task.WaitAsync(Wait);
        var next = rig.Pool.BorrowForTabAsync(null, null, CancellationToken.None);
        Assert.Equal(1, rig.Pool.WaiterCount);
        rig.Provider.OnOpen = null;

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tab.WaitAsync(Wait));
        var c = await next.WaitAsync(Wait);
        Assert.Equal((1, 1), (rig.Pool.Total, old.DisposeCount));
        rig.Pool.Return(c);
        Assert.Equal(1, rig.Pool.IdleCount);
    }

    [Fact]
    public async Task A_replacement_that_cannot_be_opened_tells_its_tab_and_frees_the_slot()
    {
        using var rig = new PoolRig();
        var old = await rig.SwitchedIdleAsync();
        rig.Provider.OnOpen = _ => throw new InvalidOperationException("the server is gone");
        var failed = await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Pool.BorrowForTabAsync(null, null, CancellationToken.None).WaitAsync(Wait));
        Assert.Equal("the server is gone", failed.Message);
        Assert.Equal((0, 0, 1), (rig.Pool.Total, rig.Pool.IdleCount, old.DisposeCount));

        rig.Provider.OnOpen = null;
        var c = await rig.Pool.BorrowForTabAsync(null, null, CancellationToken.None).WaitAsync(Wait);
        Assert.Equal(1, rig.Pool.Total);
        rig.Pool.Return(c);
    }

    [Fact]
    public async Task A_queued_tab_cancelled_after_it_was_handed_a_switched_connection_passes_it_on_unclosed()
    {
        using var rig = new PoolRig();
        var switched = await rig.Pool.BorrowAsync(Shop, null, CancellationToken.None);
        using var cts = new CancellationTokenSource();
        var tab = rig.Pool.BorrowForTabAsync(null, null, cts.Token);
        var other = rig.Pool.BorrowForTabAsync(Shop, null, CancellationToken.None);
        var woken = 0;
        rig.Pool.AfterWaiterWoken = () => { if (Interlocked.Increment(ref woken) == 1) cts.Cancel(); };
        rig.Pool.Return(switched);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tab.WaitAsync(Wait));
        Assert.Same(switched, await other.WaitAsync(Wait));
        rig.Pool.Return(switched);
        Assert.Equal((1, 0), (rig.Pool.Total, ((FakeDbConnection)switched.Db).DisposeCount));
    }

    /// <summary>A driver whose close hangs (Npgsql's can): the tab waits the pool's close limit, not for ever.</summary>
    [Fact]
    public async Task A_close_that_never_ends_holds_the_replacement_only_for_the_close_limit()
    {
        using var rig = new PoolRig();
        var old = await rig.SwitchedIdleAsync();
        old.DisposeGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Pool.CloseLimit = TimeSpan.FromMilliseconds(50);
        var c = await rig.Pool.BorrowForTabAsync(null, null, CancellationToken.None).WaitAsync(Wait);
        Assert.NotSame(old, c.Db);
        rig.Pool.Return(c);
        old.DisposeGate.SetResult();
        await Until(() => old.DisposeCount == 1);
    }

    /// <summary>A helper that needs no database (the blocking check) takes any idle connection, as before.</summary>
    [Fact]
    public async Task A_helper_without_a_database_takes_any_idle_connection()
    {
        using var rig = new PoolRig(max: 2);
        var old = await rig.SwitchedIdleAsync();
        var c = await rig.Pool.BorrowAsync(null, null, CancellationToken.None, "blocking check", TimeSpan.FromSeconds(1));
        Assert.Same(old, c.Db);
        rig.Pool.Return(c);
        Assert.Equal(1, rig.Pool.Total);
    }

    /// <summary>A tab that names a database leaves the untouched connection to the tabs without one, when it has the choice.</summary>
    [Fact]
    public async Task A_borrow_that_has_to_switch_takes_a_connection_that_was_switched_before()
    {
        using var rig = new PoolRig(max: 2);
        var moved = await rig.Pool.BorrowAsync(Shop, null, CancellationToken.None);
        var untouched = await rig.Pool.BorrowAsync(null, null, CancellationToken.None);
        rig.Pool.Return(moved);
        rig.Pool.Return(untouched);
        var c = await rig.Pool.BorrowForTabAsync("sales", null, CancellationToken.None);
        Assert.Same(moved, c);
        Assert.Equal("sales", c.Db.Database);
        Assert.Same(untouched, await rig.Pool.BorrowForTabAsync(null, null, CancellationToken.None));
        rig.Pool.Return(c);
        rig.Pool.Return(untouched);
    }

    /// <summary>
    /// A reset puts a TiDB connection back into a database its driver does not name: a result read there is of that database's tables, not of the
    /// one an earlier tab had switched to. What the server said of the statement's own names comes first, and Querithm's own switch ends it.
    /// </summary>
    [Fact]
    public async Task Tidb_names_the_database_of_a_result_by_the_servers_word()
    {
        IDbProvider tidb = new TiDbProvider();
        await using var c = new FakeDbConnection((_, _) => Task.FromResult(FakeResult.Value("login"))) { DatabaseName = Shop };
        Assert.Equal(Shop, tidb.OriginScope(c, [], "SELECT 1", null));
        Assert.Equal("login", await tidb.ReadDatabaseAsync(c, CancellationToken.None));
        Assert.Equal(("login", "login", "said"), (tidb.CurrentDatabase(c), tidb.OriginScope(c, [], "SELECT 1", null), tidb.OriginScope(c, [], "SELECT 1", "said")));
        IDbProvider mysql = new MySqlProvider();
        Assert.Equal(Shop, mysql.OriginScope(c, [], "SELECT 1", null));
    }

    /// <summary>Many tabs at once, some with a database and some without, on a small pool: every write lands where its tab stands and the pool keeps its limit.</summary>
    [Theory]
    [InlineData("sqlserver")]
    [InlineData("mysql")]
    [InlineData("tidb")]
    [InlineData("clickhouse")]
    [InlineData("cassandra")]
    public async Task Many_tabs_at_once_never_land_in_each_others_database(string engine)
    {
        await using var rig = new Rig(engine, max: 3);
        var login = Shape(engine).LoginDatabase;
        await Task.WhenAll(Enumerable.Range(0, 60).Select(async i =>
        {
            await Task.Yield();
            var named = i % 2 == 0;
            var conn = await rig.Pool.BorrowForTabAsync(named ? $"db{i % 5}" : null, null, CancellationToken.None);
            var c = (FakeDbConnection)conn.Db;
            await Task.Yield();
            Assert.Equal(named ? $"db{i % 5}" : login, c.RunsIn);
            if (Shape(engine).Traits.DatabaseNotReported) c.MovedTo = Shop; // a USE nobody hears of
            else if (i % 3 == 0) c.DatabaseName = Shop;
            rig.Pool.Return(conn);
        })).WaitAsync(TestTime.Of(TimeSpan.FromSeconds(30)));
        Assert.InRange(rig.Pool.Total, 1, 3);
        Assert.Equal(rig.Pool.Total, rig.Pool.IdleCount);
        Assert.Equal(rig.Provider.Opened.Count - rig.Pool.Total, rig.Provider.Opened.Count(c => c.DisposeCount == 1));
    }
}
