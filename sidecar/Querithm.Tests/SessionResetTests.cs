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
/// What a tab's runs leave on their connection (a schema, a mode, a lock, a temporary table) is that tab's alone (ARCHITECTURE §6
/// rule 8): another tab or a read of Querithm's own gets the connection after a reset, or a new one where the engine has
/// no reset. Before, <c>SET search_path</c> in a tab since closed sent the next tab's unqualified write to another schema's
/// table. The engines are fakes with each engine's own reader and traits; the servers are in SessionResetIntegrationTests.
/// </summary>
[Collection("timing")]
public sealed class SessionResetTests
{
    static readonly TimeSpan Wait = TestTime.Of(TimeSpan.FromSeconds(5));
    const string Write = "DELETE FROM customers WHERE id = 1";

    /// <summary>One engine: its provider's own reader, whether a connection can be reset, and a statement that leaves something.</summary>
    static (Engine Engine, IDialectService Language, IDbProvider Real, bool Resets, string Setting) Shape(string engine) => engine switch
    {
        "sqlserver" => (Engine.Mssql, new TSqlLanguageService(), new SqlServerProvider(), false, "SET DATEFORMAT dmy"),
        "oracle" => (Engine.Oracle, new OracleLanguageService(), new OracleProvider(), false, "ALTER SESSION SET CURRENT_SCHEMA = other"),
        "postgres" => (Engine.Pg, new PgLanguageService(), new PostgresProvider(), true, "SET search_path = other"),
        "cockroachdb" => (Engine.CockroachDb, new CockroachDbLanguageService(), new CockroachDbProvider(), true, "SET search_path = other"),
        "mysql" => (Engine.MySql, new MySqlLanguageService(), new MySqlProvider(), true, "SET sql_mode = ''"),
        "tidb" => (Engine.TiDb, new TiDbLanguageService(), new TiDbProvider(), true, "SET sql_mode = ''"),
        "clickhouse" => (Engine.ClickHouse, new ClickHouseLanguageService(), new ClickHouseProvider(), false, "SET max_threads = 1"),
        "cassandra" => (Engine.Cassandra, new CassandraLanguageService(), new CassandraProvider(), false, "CONSISTENCY ONE"),
        _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, "no shape for this engine"),
    };

    sealed class Rig : IAsyncDisposable
    {
        public FakeDbProvider Provider { get; } = new();
        public Profile Profile { get; }
        public SessionManager Sessions { get; }
        public CapturingNotifier Notifier { get; } = new();
        public ExecutionService Executions { get; }
        public InvariantSink Invariants { get; } = FakeDbInvariants.Capture();
        /// <summary>The setting that stands on each connection a tab changed.</summary>
        public ConcurrentDictionary<FakeDbConnection, string> Set { get; } = new();
        /// <summary>The setting each write ran under ("" = none), in order.</summary>
        public ConcurrentQueue<string> Writes { get; } = new();
        public int Resets;

        public Rig(string engine, int max = 8)
        {
            var shape = Shape(engine);
            Provider.As(shape.Engine, shape.Language);
            Provider.Traits = shape.Real.Traits;
            Provider.OpensIn = "app";
            Provider.DatabaseScopedConnections = shape.Real.DatabaseScopedConnections;
            Provider.Leaves = shape.Real.LeavesOnSession;
            if (shape.Resets) Provider.OnReset = (c, _) => { Interlocked.Increment(ref Resets); Set.TryRemove(c, out var _); return Task.FromResult(true); };
            Provider.Handler = (cmd, _) =>
            {
                if (cmd.CommandText.TrimEnd(';') == shape.Setting) Set[cmd.Fake] = shape.Setting;
                else if (cmd.CommandText is "BEGIN" or "START TRANSACTION") cmd.Fake.TxDepth = 1; // BEGIN TRANSACTION the fake counts itself
                else if (cmd.CommandText.StartsWith("DELETE", StringComparison.Ordinal)) Writes.Enqueue(Set.GetValueOrDefault(cmd.Fake, ""));
                return Task.FromResult(FakeResult.None);
            };
            var store = LocalStore.InMemory();
            var profiles = new ProfileStore(store);
            Profile = profiles.Save(new Profile { Id = "", Name = "fake", Engine = shape.Engine, Host = "h", Auth = shape.Real.Traits.DefaultAuth, Username = "u", DatabaseDefault = "app" });
            Sessions = new SessionManager(profiles, new ProviderRegistry([Provider]), Notifier, Log.Null) { MaxPerProfile = max };
            Sessions.RememberSecret(Profile.Id, "x");
            Executions = new ExecutionService(Sessions, new CapturingFrames(), Notifier, new HistoryStore(store), Log.Null);
            Invariants.LockHeld = () => Pool.LockHeldByCurrentThread;
        }

        public Pool Pool => Sessions.PoolFor(Profile, Provider, Provider.DatabaseScopedConnections ? "app" : null);
        public Session Open() => Sessions.Get(Sessions.Open(new SessionOpenParams { ProfileId = Profile.Id, Secret = "x" }).SessionId);

        public async Task Run(Session s, string sql)
        {
            var id = Executions.Execute(new QueryExecuteParams { SessionId = s.Id, Sql = sql, Options = new ExecuteOptions { NoHistory = true, ConfirmedDestructive = true } }).ExecutionId!;
            Assert.Equal(ExecState.Done, (await Notifier.WaitDone(id, (int)Wait.TotalMilliseconds)).State);
        }

        /// <summary>Runs a write and says under which tab's setting it ran.</summary>
        public async Task<string> WriteUnder(Session s)
        {
            Writes.Clear();
            await Run(s, Write);
            return Assert.Single(Writes);
        }

        public async ValueTask DisposeAsync()
        {
            await Executions.DisposeAsync();
            await Sessions.DisposeAsync();
            Assert.Empty(Invariants.Violations);
        }
    }

    /// <summary>The bug itself, in a pool of one so the second tab gets what the first one had: the tab is still open, or was closed.</summary>
    [Theory]
    [InlineData("sqlserver", false)]
    [InlineData("oracle", false)]
    [InlineData("postgres", true)]
    [InlineData("cockroachdb", true)]
    [InlineData("mysql", true)]
    [InlineData("tidb", true)]
    public async Task What_one_tab_set_is_gone_for_the_next(string engine, bool resets)
    {
        await using var rig = new Rig(engine, max: 1);
        var setting = Shape(engine).Setting;
        var first = rig.Open();
        await rig.Run(first, setting);
        Assert.Equal("", await rig.WriteUnder(rig.Open()));
        Assert.Equal((1, resets ? 1 : 0), (rig.Pool.Total, rig.Resets));
        Assert.Equal(resets ? [0] : [1, 0], rig.Provider.Opened.Select(c => c.DisposeCount));

        // A closed tab's setting goes at once: nobody has to come for the connection first (LOCK TABLES).
        await rig.Run(first, setting);
        await rig.Sessions.CloseAsync(new SessionCloseParams { SessionId = first.Id });
        await Until(() => rig.Set.Keys.All(c => c.DisposeCount > 0));
        Assert.Equal("", await rig.WriteUnder(rig.Open()));
    }

    /// <summary>As before: a tab finds its own settings again, also beside other tabs, as long as the pool has room.</summary>
    [Theory]
    [InlineData("sqlserver")]
    [InlineData("oracle")]
    [InlineData("postgres")]
    [InlineData("cockroachdb")]
    [InlineData("mysql")]
    [InlineData("tidb")]
    public async Task The_tab_itself_keeps_what_it_set_beside_the_others(string engine)
    {
        await using var rig = new Rig(engine);
        var setting = Shape(engine).Setting;
        var first = rig.Open();
        var second = rig.Open();
        await rig.Run(first, setting);
        for (var round = 0; round < 3; round++)
        {
            Assert.Equal("", await rig.WriteUnder(second));
            Assert.Equal(setting, await rig.WriteUnder(first));
        }
        Assert.Equal((2, 0), (rig.Provider.Opened.Count, rig.Resets));
    }

    /// <summary>Querithm's own reads (completion, a script, the explorer's refresh) run without a tab's settings, that tab's reads included.</summary>
    [Theory]
    [InlineData("sqlserver")]
    [InlineData("oracle")]
    [InlineData("postgres")]
    [InlineData("cockroachdb")]
    [InlineData("mysql")]
    [InlineData("tidb")]
    public async Task A_read_of_Querithms_own_never_runs_under_a_tabs_setting(string engine)
    {
        await using var rig = new Rig(engine, max: 1);
        var tab = rig.Open();
        await rig.Run(tab, Shape(engine).Setting);
        await using (var lease = await rig.Sessions.LeaseAsync(tab, CancellationToken.None))
            Assert.DoesNotContain((FakeDbConnection)lease.Conn.Db, rig.Set.Keys);
        await rig.Run(tab, Shape(engine).Setting);
        var conn = await rig.Pool.BorrowAsync(null, null, CancellationToken.None, "a refresh");
        Assert.DoesNotContain((FakeDbConnection)conn.Db, rig.Set.Keys);
        rig.Pool.Return(conn);
    }

    /// <summary>Statements that leave nothing cost nothing where a reset is a new sign-in; where a trigger's work cannot be excluded, one reset.</summary>
    [Theory]
    [InlineData("sqlserver", 0)]
    [InlineData("oracle", 0)]
    [InlineData("clickhouse", 0)]
    [InlineData("cassandra", 0)]
    [InlineData("postgres", 3)]
    [InlineData("cockroachdb", 3)]
    [InlineData("mysql", 3)]
    [InlineData("tidb", 3)]
    public async Task Plain_statements_of_many_tabs_share_one_connection(string engine, int resets)
    {
        await using var rig = new Rig(engine);
        for (var i = 0; i < 4; i++)
        {
            var tab = rig.Open();
            await rig.Run(tab, Write);
            await rig.Run(tab, Write); // the same tab again: never a reset
        }
        Assert.Single(rig.Provider.Opened);
        Assert.Equal(resets, rig.Resets);
    }

    /// <summary>ClickHouse and Cassandra keep nothing between statements: there is nothing to undo.</summary>
    [Theory]
    [InlineData("clickhouse")]
    [InlineData("cassandra")]
    public void An_engine_whose_connection_keeps_nothing_never_marks_one(string engine) =>
        Assert.Equal(SessionTrace.None, Shape(engine).Real.LeavesOnSession(Shape(engine).Setting));

    /// <summary>An open transaction is its tab's: neither another tab nor a closed one's clean-up resets or closes that connection.</summary>
    [Theory]
    [InlineData("sqlserver", "BEGIN TRANSACTION")]
    [InlineData("postgres", "BEGIN")]
    [InlineData("cockroachdb", "BEGIN")]
    [InlineData("mysql", "START TRANSACTION")]
    [InlineData("tidb", "START TRANSACTION")]
    public async Task An_open_transaction_is_never_reset(string engine, string begin)
    {
        await using var rig = new Rig(engine);
        var first = rig.Open();
        await rig.Run(first, Shape(engine).Setting);
        await rig.Run(first, begin);
        Assert.Equal(TxState.Open, first.TxState);
        var other = rig.Open();
        await rig.Run(other, Shape(engine).Setting);
        await rig.Sessions.CloseAsync(new SessionCloseParams { SessionId = other.Id });
        await rig.Pool.SettleAsync(_ => true);
        var held = rig.Provider.Opened.First();
        Assert.Equal((0, TxState.Open), (held.DisposeCount, first.TxState));
        Assert.DoesNotContain("RESET", held.Log);
        Assert.Same(held, first.Pinned!.Db);
    }

    // ------------------------------------------------------------------ on the pool: resets that fail, hang or are not waited for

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
        public FakeDbProvider Provider { get; } = new() { OpensIn = "app" };
        public Pool Pool { get; }
        public InvariantSink Invariants { get; } = FakeDbInvariants.Capture();

        public PoolRig(int max = 1)
        {
            var profile = new Profile { Id = "p", Name = "p", Engine = Engine.MySql, Host = "h", DatabaseDefault = "app" };
            Provider.OnReset = (_, _) => Task.FromResult(true);
            Pool = new Pool("k", profile, Provider, null, (db, ct) => Provider.OpenAsync(profile, null, db, null, ct), max, NullLogger.Instance);
            Invariants.LockHeld = () => Pool.LockHeldByCurrentThread;
        }

        /// <summary>An idle connection the runs of <paramref name="tab"/> left something on.</summary>
        public async Task<FakeDbConnection> MarkedIdleAsync(string tab, SessionTrace left = SessionTrace.Kept)
        {
            var c = await Pool.BorrowForTabAsync(null, null, CancellationToken.None, tab);
            c.WillLeave(tab, left);
            Pool.Return(c);
            return (FakeDbConnection)c.Db;
        }

        public void Dispose() => Assert.Empty(Invariants.Violations);
    }

    [Theory]
    [InlineData("refused")]
    [InlineData("failed")]
    [InlineData("closed")]
    public async Task A_connection_that_cannot_be_reset_is_replaced_in_its_slot(string how)
    {
        using var rig = new PoolRig();
        var old = await rig.MarkedIdleAsync("a");
        rig.Provider.OnReset = (c, _) => how switch
        {
            "refused" => Task.FromResult(false),
            "failed" => Task.FromException<bool>(new InvalidOperationException("the server says no")),
            _ => Closed(c),
        };
        static Task<bool> Closed(FakeDbConnection c) { c.Close(); return Task.FromResult(true); }
        var got = await rig.Pool.BorrowForTabAsync(null, null, CancellationToken.None, "b").WaitAsync(Wait);
        Assert.NotSame(old, got.Db);
        Assert.Equal((1, 1, null), (rig.Pool.Total, old.DisposeCount, got.StateOf));
        rig.Pool.Return(got);
    }

    [Fact]
    public async Task A_queued_tab_that_is_handed_a_connection_of_another_gets_it_reset()
    {
        using var rig = new PoolRig();
        var held = await rig.Pool.BorrowForTabAsync(null, null, CancellationToken.None, "a");
        held.WillLeave("a", SessionTrace.Kept);
        var waiting = rig.Pool.BorrowForTabAsync(null, null, CancellationToken.None, "b");
        await Until(() => rig.Pool.WaiterCount == 1);
        rig.Pool.Return(held);
        var got = await waiting.WaitAsync(Wait);
        Assert.Same(held, got);
        Assert.Null(got.StateOf);
        Assert.Single(((FakeDbConnection)got.Db).Log, "RESET");
        rig.Pool.Return(got);
    }

    /// <summary>A driver that ignores its token on a server that stopped answering: the tab waits the limit, then gets a new connection.</summary>
    [Fact]
    public async Task A_reset_that_never_ends_holds_a_tab_only_for_the_limit()
    {
        using var rig = new PoolRig();
        var old = await rig.MarkedIdleAsync("a");
        var never = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Provider.OnReset = (_, _) => never.Task;
        rig.Pool.AnswerLimit = TimeSpan.FromMilliseconds(50);
        var got = await rig.Pool.BorrowForTabAsync(null, null, CancellationToken.None, "b").WaitAsync(Wait);
        Assert.NotSame(old, got.Db);
        Assert.Equal((1, 1), (rig.Pool.Total, old.DisposeCount));
        rig.Pool.Return(got);
        never.SetException(new InvalidOperationException("late")); // nobody waits for it any more
    }

    [Fact]
    public async Task A_tab_cancelled_during_the_reset_goes_at_once_and_the_connection_is_closed()
    {
        using var rig = new PoolRig();
        var old = await rig.MarkedIdleAsync("a");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Provider.OnReset = async (_, _) => { entered.TrySetResult(); await Task.Delay(Timeout.Infinite, CancellationToken.None); return true; };
        rig.Pool.AnswerLimit = TimeSpan.FromMinutes(5);
        using var cts = new CancellationTokenSource();
        var tab = rig.Pool.BorrowForTabAsync(null, null, cts.Token, "b");
        await entered.Task.WaitAsync(Wait);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tab.WaitAsync(Wait));
        await Until(() => (rig.Pool.Total, old.DisposeCount) == (0, 1));
        var next = await rig.Pool.BorrowForTabAsync(null, null, CancellationToken.None, "b").WaitAsync(Wait);
        Assert.Equal(1, rig.Pool.Total);
        rig.Pool.Return(next);
    }

    /// <summary>A driver that goes on asking whether the server is still there: the connection never goes to the next borrower with that question on it.</summary>
    [Fact]
    public async Task A_tab_cancelled_while_the_server_is_asked_goes_at_once_and_the_connection_is_closed()
    {
        using var rig = new PoolRig();
        var old = await rig.MarkedIdleAsync("a");
        rig.Pool.Doubt(); // so it is asked
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Provider.OnValidate = async (_, _) => { entered.TrySetResult(); await Task.Delay(Timeout.Infinite, CancellationToken.None); };
        rig.Pool.AnswerLimit = TimeSpan.FromMinutes(5);
        using var cts = new CancellationTokenSource();
        var tab = rig.Pool.BorrowForTabAsync(null, null, cts.Token, "a");
        await entered.Task.WaitAsync(Wait);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tab.WaitAsync(Wait));
        await Until(() => (rig.Pool.Total, old.DisposeCount) == (0, 1));
        var next = await rig.Pool.BorrowForTabAsync(null, null, CancellationToken.None, "a").WaitAsync(Wait);
        Assert.NotSame(old, next.Db);
        rig.Pool.Return(next);
    }

    /// <summary>SqlClient reports a cancel as an error of the server's: that one says nothing about the other connections, and none of them is asked for it.</summary>
    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public async Task A_question_that_a_cancel_stopped_puts_no_other_connection_in_doubt(bool cancelled, int losses)
    {
        using var rig = new PoolRig();
        await rig.MarkedIdleAsync("a");
        rig.Pool.Doubt(); // so it is asked
        var lost = 0;
        rig.Pool.Lost += () => lost++;
        using var cts = new CancellationTokenSource();
        rig.Provider.OnValidate = (_, _) =>
        {
            if (cancelled) cts.Cancel();
            return Task.FromException(new FakeDbException("Operation cancelled by user."));
        };
        try { rig.Pool.Return(await rig.Pool.BorrowForTabAsync(null, null, cts.Token, "a").WaitAsync(Wait)); }
        catch (OperationCanceledException) when (cancelled) { }
        Assert.Equal(losses, lost);
    }

    /// <summary>
    /// A loss is noticed by whoever uses the connection first, also by a reset or by the question whether the server is there: the others,
    /// used a moment ago, are asked before they are handed out.
    /// </summary>
    [Theory]
    [InlineData("the reset finds it closed")]
    [InlineData("the reset fails and closes it")]
    [InlineData("the reset is not answered")]
    [InlineData("the question is not answered")]
    [InlineData("the question is refused")]
    [InlineData("the question is refused by a connection the driver has yet to close")]
    public async Task A_loss_found_before_a_run_makes_the_pool_ask_the_other_connections(string how)
    {
        using var rig = new PoolRig(max: 2);
        var (first, second) = (await rig.Pool.BorrowForTabAsync(null, null, CancellationToken.None, "a"), await rig.Pool.BorrowForTabAsync(null, null, CancellationToken.None, "b"));
        first.WillLeave("a", SessionTrace.Kept);
        second.WillLeave("b", SessionTrace.Kept);
        rig.Pool.Return(first);
        rig.Pool.Return(second);
        var never = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously).Task;
        var lost = 0;
        rig.Pool.Lost += () => lost++;
        rig.Pool.AnswerLimit = TimeSpan.FromMilliseconds(50);
        rig.Provider.OnReset = (c, _) =>
        {
            if (how.Contains("closed")) { c.Close(); return Task.FromResult(true); }
            if (how.Contains("fails")) { c.Close(); return Task.FromException<bool>(new InvalidOperationException("the connection was reset by the peer")); }
            return never;
        };
        var question = how.StartsWith("the question", StringComparison.Ordinal);
        if (question)
        {
            rig.Pool.Doubt();
            rig.Provider.ConnectionGoneImpl = _ => how.Contains("yet to close");
            rig.Provider.OnValidate = (_, _) => how.Contains("refused") ? Task.FromException(new FakeDbException("a transport-level error has occurred")) : never;
        }
        var got = await rig.Pool.BorrowForTabAsync(null, null, CancellationToken.None, question ? "a" : "c").WaitAsync(Wait);
        Assert.Equal(1, lost);
        var asked = new List<FakeDbConnection>();
        rig.Provider.OnValidate = (c, _) => { asked.Add(c); return Task.CompletedTask; };
        var (left, tab) = ((FakeDbConnection)first.Db).DisposeCount == 0 ? (first, "a") : (second, "b");
        Assert.Same(left, await rig.Pool.BorrowForTabAsync(null, null, CancellationToken.None, tab).WaitAsync(Wait));
        Assert.Same(left.Db, Assert.Single(asked));
        rig.Pool.Return(left);
        rig.Pool.Return(got);
    }

    /// <summary>
    /// The transaction state is read when a helper gives its connection back. An error there says that the connection is gone before the driver
    /// closes it (SqlClient does that on another thread): the others are asked all the same.
    /// </summary>
    [Fact]
    public async Task A_loss_found_when_a_connection_comes_back_makes_the_pool_ask_the_others()
    {
        using var rig = new PoolRig(max: 2);
        var (first, second) = (await rig.Pool.BorrowAsync(null, null, CancellationToken.None), await rig.Pool.BorrowAsync(null, null, CancellationToken.None));
        rig.Pool.Return(second);
        var lost = 0;
        rig.Pool.Lost += () => lost++;
        rig.Provider.ConnectionGoneImpl = _ => true;
        rig.Provider.Handler = (cmd, _) => ReferenceEquals(cmd.Fake, first.Db) ? Task.FromException<FakeResult>(new FakeDbException("a transport-level error has occurred")) : Task.FromResult(FakeResult.None);
        await rig.Pool.ReturnAsync(first).WaitAsync(Wait);
        Assert.Equal((1, 1), (lost, ((FakeDbConnection)first.Db).DisposeCount));
        var asked = 0;
        rig.Provider.OnValidate = (_, _) => { asked++; return Task.CompletedTask; };
        Assert.Same(second, await rig.Pool.BorrowAsync(null, null, CancellationToken.None).WaitAsync(Wait));
        Assert.Equal(1, asked);
        rig.Pool.Return(second);
    }

    /// <summary>A connection given back while its pool closes (an edited profile) is closed too: it stayed in a pool nobody looks at any more.</summary>
    [Fact]
    public async Task A_connection_given_back_while_the_pool_closes_is_closed()
    {
        for (var i = 0; i < 3_000; i++)
        {
            using var rig = new PoolRig();
            var conn = await rig.Pool.BorrowAsync(null, null, CancellationToken.None);
            using var both = new Barrier(2);
            var back = Task.Run(() => { both.SignalAndWait(); rig.Pool.Return(conn); });
            both.SignalAndWait();
            await rig.Pool.CloseAllAsync();
            await back.WaitAsync(Wait);
            Assert.True(SpinWait.SpinUntil(() => ((FakeDbConnection)conn.Db).DisposeCount == 1, Wait), $"round {i}: the connection is {conn.State}");
        }
    }

    /// <summary>A dead connection whose close hangs: Cancel ends the wait at once, and the slot is free again when the close has ended.</summary>
    [Fact]
    public async Task A_tab_cancelled_while_a_dead_connection_closes_goes_at_once()
    {
        using var rig = new PoolRig();
        var dead = await rig.Pool.BorrowForTabAsync(null, null, CancellationToken.None, "a");
        rig.Pool.Return(dead);
        rig.Pool.Doubt();
        var close = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ((FakeDbConnection)dead.Db).DisposeGate = close;
        var refused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Provider.OnValidate = (_, _) => { refused.TrySetResult(); return Task.FromException(new FakeDbException("a transport-level error has occurred")); };
        using var cts = new CancellationTokenSource();
        var borrow = rig.Pool.BorrowForTabAsync(null, null, cts.Token, "a");
        try
        {
            await refused.Task.WaitAsync(Wait);
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => borrow.WaitAsync(Wait));
        }
        finally { close.TrySetResult(); }
        rig.Pool.Return(await rig.Pool.BorrowForTabAsync(null, null, CancellationToken.None, "a").WaitAsync(Wait)); // the one slot is there
    }

    /// <summary>
    /// SQL Server's STATISTICS and actual plan are turned on before a run and off after it. Where turning them off fails, or the run is cut short
    /// before it, the connection stays on: no other tab gets it, whatever the run's own text leaves. Turned off, as after almost every run
    /// (STATISTICS TIME is on by default), the next tab gets the connection as it is, without a new sign-in.
    /// </summary>
    [Theory]
    [InlineData("after")]
    [InlineData("before")]
    [InlineData("nothing")]
    public async Task Run_options_that_were_not_turned_off_never_reach_another_tab(string fails)
    {
        await using var rig = new Rig("sqlserver", max: 1);
        rig.Provider.OptionsSql = ("SET STATISTICS IO ON;", "SET STATISTICS IO OFF;");
        var on = new HashSet<FakeDbConnection>();
        rig.Provider.Handler = (cmd, _) =>
        {
            if (cmd.CommandText == "SET STATISTICS IO ON;")
            {
                on.Add(cmd.Fake);
                if (fails == "before") return Task.FromException<FakeResult>(new FakeDbException("stopped after the first option"));
            }
            if (cmd.CommandText == "SET STATISTICS IO OFF;")
            {
                if (fails == "after") return Task.FromException<FakeResult>(new FakeDbException("time limit"));
                on.Remove(cmd.Fake);
            }
            if (cmd.CommandText.StartsWith("DELETE", StringComparison.Ordinal)) rig.Writes.Enqueue(on.Contains(cmd.Fake) ? "statistics on" : "");
            return Task.FromResult(FakeResult.None);
        };
        var first = rig.Open();
        var id = rig.Executions.Execute(new QueryExecuteParams { SessionId = first.Id, Sql = "SELECT 1", Options = new ExecuteOptions { NoHistory = true, StatisticsIo = true } }).ExecutionId!;
        Assert.Equal(fails == "before" ? ExecState.Failed : ExecState.Done, (await rig.Notifier.WaitDone(id, (int)Wait.TotalMilliseconds)).State);
        Assert.Equal(fails == "nothing" ? 0 : 1, on.Count);
        rig.Provider.OptionsSql = (null, null);
        Assert.Equal("", await rig.WriteUnder(rig.Open()));
        Assert.Equal(fails == "nothing" ? 1 : 2, rig.Provider.Opened.Count);
    }

    /// <summary>The order in which a borrower takes idle connections: its own, an untouched one, one that likely holds nothing, and only in a full pool another tab's.</summary>
    [Fact]
    public async Task A_borrower_takes_another_tabs_connection_last()
    {
        using var rig = new PoolRig(max: 4);
        var borrowed = new List<PhysicalConnection>();
        for (var i = 0; i < 4; i++) borrowed.Add(await rig.Pool.BorrowForTabAsync(null, null, CancellationToken.None, "x"));
        borrowed[0].WillLeave("other", SessionTrace.Kept);
        borrowed[1].WillLeave("own", SessionTrace.Kept);
        borrowed[2].WillLeave("other", SessionTrace.Perhaps);
        foreach (var c in borrowed) rig.Pool.Return(c);
        var order = new List<PhysicalConnection>();
        for (var i = 0; i < 4; i++) order.Add(await rig.Pool.BorrowForTabAsync(null, null, CancellationToken.None, "own"));
        Assert.Equal([1, 3, 2, 0], order.Select(c => borrowed.IndexOf(c)));
        Assert.Equal([1, 0, 1, 0], borrowed.Select(c => ((FakeDbConnection)c.Db).Log.Count(l => l == "RESET")));
        foreach (var c in order) rig.Pool.Return(c);
    }

    [Fact]
    public async Task Settling_takes_what_closed_tabs_surely_left_and_leaves_the_rest()
    {
        using var rig = new PoolRig(max: 4);
        var borrowed = new List<PhysicalConnection>();
        for (var i = 0; i < 4; i++) borrowed.Add(await rig.Pool.BorrowForTabAsync(null, null, CancellationToken.None, "x"));
        borrowed[0].WillLeave("closed", SessionTrace.Kept);
        borrowed[1].WillLeave("closed", SessionTrace.Perhaps); // the next borrower's reset is soon enough
        borrowed[2].WillLeave("open", SessionTrace.Kept);
        borrowed[3].WillLeave("closed", SessionTrace.Kept);
        for (var i = 0; i < 3; i++) rig.Pool.Return(borrowed[i]); // the fourth still runs
        await rig.Pool.SettleAsync(tab => tab == "closed").WaitAsync(Wait);
        Assert.Equal([null, "closed", "open", "closed"], borrowed.Select(c => c.StateOf));
        Assert.Equal((4, 3), (rig.Pool.Total, rig.Pool.IdleCount));
        rig.Pool.Return(borrowed[3]);

        rig.Provider.OnReset = null; // an engine without one
        await rig.Pool.SettleAsync(tab => tab == "closed").WaitAsync(Wait);
        Assert.Equal((3, 3, 1), (rig.Pool.Total, rig.Pool.IdleCount, ((FakeDbConnection)borrowed[3].Db).DisposeCount));
    }

    /// <summary>A reset undoes what earlier runs changed about names, transactions and statements too, so later runs are not refused for it.</summary>
    [Fact]
    public async Task A_reset_forgets_what_earlier_runs_changed()
    {
        using var rig = new PoolRig();
        var c = await rig.Pool.BorrowForTabAsync(null, null, CancellationToken.None, "a");
        c.WillLeave("a", SessionTrace.Kept);
        c.NamesChanged = c.OpensTransactions = c.SkipsStatements = true;
        rig.Pool.Return(c);
        var again = await rig.Pool.BorrowForTabAsync(null, null, CancellationToken.None, "a");
        Assert.True(again is { NamesChanged: true, OpensTransactions: true, SkipsStatements: true });
        rig.Pool.Return(again);
        var other = await rig.Pool.BorrowForTabAsync(null, null, CancellationToken.None, "b");
        Assert.Same(c, other);
        Assert.False(other.NamesChanged || other.OpensTransactions || other.SkipsStatements);
        rig.Pool.Return(other);
    }

    [Fact]
    public async Task A_text_too_long_or_that_its_reader_cannot_take_counts_as_leaving_something()
    {
        await using var rig = new Rig("sqlserver");
        var tab = rig.Open();
        foreach (var (text, leaves) in new[] { (new string(' ', SessionManager.MaxTraceText + 1), SessionTrace.None), ("SELECT 1", (SessionTrace?)null) })
        {
            rig.Provider.Leaves = _ => leaves ?? throw new InvalidOperationException("the reader failed");
            var (conn, _) = await rig.Sessions.AcquireAsync(tab, null, CancellationToken.None, text);
            Assert.Equal((tab.Id, SessionTrace.Kept), (conn.StateOf, conn.Left));
            conn.WasReset();
            rig.Pool.Return(conn);
        }
    }
}
