using System.Data;
using System.Data.Common;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core;
using Querithm.Core.Execution;
using Querithm.Core.Sessions;
using Querithm.Core.Store;
using Querithm.Providers.MySql;
using Querithm.Providers.Postgres;
using Querithm.Providers.SqlServer;
using Querithm.Tests.Fakes;

namespace Querithm.Tests;

/// <summary>
/// H5: a grid Apply is all or nothing whatever ends it. A cancel (or any non-database exception) used to skip the rollback,
/// so the half-applied patch was then pinned as the tab's open transaction and a retry duplicated its inserts. Each engine's
/// transaction control and DML dialect run over fake connections; the second statement is where the patch is cut short.
/// </summary>
public class GridApplyRecoveryTests
{
    static readonly TimeSpan Wait = TestTime.Of(TimeSpan.FromSeconds(10));

    public static TheoryData<string> Engines => new() { "mssql", "pg", "mysql" };

    /// <summary>A server-side error on a working connection (what a driver raises for a refused statement).</summary>
    sealed class ServerError(string message) : DbException(message);

    /// <summary>
    /// The grid reads its row tokens on the tab's connection and holds the tab meanwhile: closing the tab stops that read
    /// instead of waiting for its deadline, and the connection closes after it, not under it.
    /// </summary>
    [Theory]
    [InlineData("mssql", false)]
    [InlineData("pg", false)]
    [InlineData("crdb", false)]
    [InlineData("mysql", false)]
    [InlineData("mssql", true)] // a file engine's tab, as SQLite and DuckDB have: one connection of its own
    public async Task Closing_the_tab_stops_a_row_token_read(string engine, bool sessionOwned)
    {
        await using var rig = new Rig(engine);
        if (sessionOwned) rig.Provider.Lifetime = Querithm.Contract.Providers.ConnectionLifetime.SessionOwned;
        rig.Sessions.CloseWaitLimit = Wait;
        var s = rig.Open();
        await rig.Sessions.TxAsync(s.Id, "begin", default);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var openWhenStopped = false;
        var handle = rig.Provider.Handler;
        rig.Provider.Handler = async (cmd, ct) =>
        {
            if (!cmd.CommandText.StartsWith("SELECT v.qi", StringComparison.Ordinal)) return await handle(cmd, ct);
            started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, ct); }
            finally { openWhenStopped = cmd.Fake.State == System.Data.ConnectionState.Open; }
            return FakeResult.None;
        };
        var (edit, _) = rig.Inserts(s, 0);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var read = rig.Editor.ReadRowTokensAsync(s, edit, new RowTokensParams { SessionId = s.Id, ExecutionId = "x", Keys = [[new GridValue { Text = "1" }]] }, deadline.Token);
        await started.Task.WaitAsync(Wait);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await rig.Sessions.CloseAsync(new SessionCloseParams { SessionId = s.Id, Force = true }).WaitAsync(Wait * 2);
        Assert.True(sw.Elapsed < Wait / 2, $"the close took {sw.Elapsed}");
        await Assert.ThrowsAnyAsync<Exception>(() => read.WaitAsync(Wait));
        Assert.True(openWhenStopped);
        Assert.Equal(1, Assert.Single(rig.Provider.Opened).DisposeCount);
    }

    /// <summary>The row token read has the tab already: a transaction that ended with it is asked for and said, not left to a run that is not there.</summary>
    [Fact]
    public async Task A_row_token_read_that_lost_the_transaction_says_so()
    {
        await using var rig = new Rig("mssql");
        var s = rig.Open();
        await rig.Sessions.TxAsync(s.Id, "begin", default);
        var handle = rig.Provider.Handler;
        rig.Provider.Handler = (cmd, ct) =>
        {
            if (!cmd.CommandText.StartsWith("SELECT v.qi", StringComparison.Ordinal)) return handle(cmd, ct);
            cmd.Fake.TxDepth = 0; // a deadlock's victim
            return Task.FromException<FakeResult>(new FakeDbException("deadlocked"));
        };
        var (edit, _) = rig.Inserts(s, 0);
        var e = await Assert.ThrowsAsync<QuerithmException>(() => rig.Editor.ReadRowTokensAsync(s, edit, new RowTokensParams { SessionId = s.Id, ExecutionId = "x", Keys = [[new GridValue { Text = "1" }]] }, default));
        Assert.Equal("txLost", e.Code);
        Assert.Equal((TxState.None, null, 1), (s.TxState, s.Pinned, s.ExecLock.CurrentCount));
    }

    sealed class Rig : IAsyncDisposable
    {
        public FakeDbProvider Provider { get; } = new();
        public SessionManager Sessions { get; }
        public CapturingNotifier Notifier { get; } = new();
        public ExecutionService Executions { get; }
        public DataEditorService Editor { get; }
        public string Engine { get; }
        public IDataEditDialect Dialect { get; }
        readonly Profile _profile;
        /// <summary>MySQL's transaction state as the fake server keeps it (its performance_schema answers from this).</summary>
        int _mysqlDepth;

        /// <summary>The running Apply's execution id (known before its first statement).</summary>
        public volatile string? Id;
        /// <summary>CockroachDB's, for its transaction_status.</summary>
        bool _crdbOpen;
        /// <summary>Patch statements (not BEGIN, savepoints or state reads) run so far.</summary>
        public int Writes;
        /// <summary>What a patch statement does: null = succeeds; the argument is its 1-based position.</summary>
        public Func<int, FakeDbCommand, CancellationToken, Task<FakeResult>>? OnWrite;
        /// <summary>Transaction statements (rollbacks, commits) the test wants to fail.</summary>
        public Func<string, Exception?> FailTx { get; set; } = _ => null;
        /// <summary>Sees every other statement with the token it runs under (a driver honours it).</summary>
        public Action<string, CancellationToken>? BeforeTx { get; set; }

        public Rig(string engine)
        {
            Engine = engine;
            (Dialect, Provider.Transactions) = engine switch
            {
                "pg" => ((IDataEditDialect)new PostgresDataEdit(), (ITransactionControl)new FakePgTransactions()),
                "mysql" => (new MySqlDataEdit(), new MySqlTransactions()),
                "crdb" => (new Querithm.Providers.Postgres.CockroachDb.CockroachDbDataEdit(), Querithm.Providers.Postgres.CockroachDb.CockroachDbTransactions.Instance),
                _ => (new SqlServerDataEdit(), new FakeTransactions()),
            };
            Provider.DataEditImpl = Dialect;
            Provider.Handler = Handle;
            var store = LocalStore.InMemory();
            var profiles = new ProfileStore(store);
            _profile = profiles.Save(new Profile { Id = "", Name = "fake", Engine = Querithm.Contract.Engine.Mssql, Host = "h", Auth = AuthKind.Sql, Username = "u" });
            Sessions = new SessionManager(profiles, new ProviderRegistry([Provider]), Notifier, Log.Null);
            Sessions.RememberSecret(_profile.Id, "x");
            Executions = new ExecutionService(Sessions, new CapturingFrames(), Notifier, new HistoryStore(store), Log.Null)
            {
                CancelGrace = TimeSpan.FromSeconds(5),
            };
            // The patch path reads neither the metadata store nor the schema cache.
            Editor = new DataEditorService(Sessions, Executions, null!, null!, Log.Null);
        }

        static bool IsWrite(string sql) => sql.Contains("INSERT INTO", StringComparison.Ordinal) || sql.StartsWith("UPDATE ", StringComparison.Ordinal);

        Task<FakeResult> Handle(FakeDbCommand cmd, CancellationToken ct)
        {
            var sql = cmd.CommandText.Trim();
            if (IsWrite(sql))
            {
                var n = Interlocked.Increment(ref Writes);
                return OnWrite?.Invoke(n, cmd, ct) ?? Task.FromResult(FakeResult.None);
            }
            BeforeTx?.Invoke(sql, ct);
            if (FailTx(sql) is { } fail) throw fail;
            if (Engine == "crdb")
            {
                if (sql.StartsWith("BEGIN", StringComparison.Ordinal)) _crdbOpen = true;
                else if (sql is "COMMIT" or "ROLLBACK") _crdbOpen = false;
                return Task.FromResult(sql.Contains("transaction_status") ? FakeResult.Value(_crdbOpen ? "Open" : "NoTxn") : FakeResult.None);
            }
            if (Engine != "mysql") return Task.FromResult(FakeResult.None);
            // MySQL: performance_schema records this connection's transactions; the event says whether one is open.
            if (sql == MySqlTransactions.InstrumentedSql.Trim()) return Task.FromResult(FakeResult.Value(1));
            if (sql == MySqlTransactions.EventSql) return Task.FromResult(FakeResult.Value(_mysqlDepth > 0 ? 1 : 0));
            if (sql == "START TRANSACTION") _mysqlDepth = 1;
            else if (sql is "COMMIT" or "ROLLBACK") _mysqlDepth = 0;
            return Task.FromResult(FakeResult.None);
        }

        public Session Open() => Sessions.Get(Sessions.Open(new SessionOpenParams { ProfileId = _profile.Id, Secret = "x" }).SessionId);

        string T(string mssql, string pg, string mysql) => Engine switch { "pg" or "crdb" => pg, "mysql" => mysql, _ => mssql };

        /// <summary>A table with an identity key and a text column; the patch inserts <paramref name="rows"/> rows.</summary>
        public (ResultEditInfo Edit, GridPatchParams Patch) Inserts(Session s, int rows)
        {
            var edit = new ResultEditInfo
            {
                Editable = true, ObjectId = 1, Schema = T("dbo", "public", "app"), Table = "t", KeyColumns = ["id"], KeyOrdinals = [0],
                Columns =
                [
                    new EditColumn { Ordinal = 0, Column = "id", Type = T("int", "integer", "int"), Key = true, Generated = true, HasDefault = true, Comparable = true },
                    new EditColumn { Ordinal = 1, Column = "name", Type = T("nvarchar(20)", "text", "varchar(20)"), Nullable = true, Comparable = true },
                ],
            };
            var patch = new GridPatchParams
            {
                SessionId = s.Id, ExecutionId = "x",
                Inserts = Enumerable.Range(0, rows).Select(i => new GridRowInsert { TempIndex = i, Values = new() { ["name"] = new GridValue { Text = $"n{i}" } } }).ToArray(),
            };
            return (edit, patch);
        }

        /// <summary>Runs the patch as grid Apply does (one tool execution); the id is known before the body starts.</summary>
        public async Task<(Task<(GridApplyResult Result, string Id)> Run, string Id)> ApplyAsync(Session s, ResultEditInfo edit, GridPatchParams patch)
        {
            var started = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var statements = PatchBuilder.Build(Dialect, edit, patch, false);
            var run = Executions.RunToolAsync(s, "-- grid", ctx => Editor.RunPatchAsync(ctx, Dialect, edit, patch, statements),
                r => (r.AppliedInserts, r.Ok ? null : r.Error), id => { Id = id; started.SetResult(id); });
            return (run, await started.Task.WaitAsync(Wait));
        }

        /// <summary>The second patch statement is cut short by Cancel, as the driver reports it.</summary>
        public void CancelAtSecondWrite() =>
            OnWrite = (n, _, ct) =>
            {
                if (n < 2) return Task.FromResult(FakeResult.None);
                Executions.Cancel(Id!);
                throw new OperationCanceledException(ct);
            };

        public List<string> Statements() => Provider.Opened.SelectMany(c => c.Log).ToList();
        public IEnumerable<ServerMessage> Messages(string id) => Notifier.Of<ServerMessage>().Where(m => m.ExecutionId == id);

        public async ValueTask DisposeAsync()
        {
            await Executions.DisposeAsync();
            await Sessions.DisposeAsync();
        }
    }

    string RollbackSql(string engine) => engine == "mssql" ? "IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION" : "ROLLBACK";
    string SavepointRollbackSql(string engine) => engine == "mssql" ? "ROLLBACK TRANSACTION querithm_grid" : "ROLLBACK TO SAVEPOINT querithm_grid";
    string CommitSql(string engine) => engine == "mssql" ? "COMMIT TRANSACTION" : "COMMIT";

    [Theory, MemberData(nameof(Engines))]
    public async Task A_cancel_during_apply_rolls_the_patch_back_and_leaves_no_transaction_behind(string engine)
    {
        await using var rig = new Rig(engine);
        var s = rig.Open();
        var (edit, patch) = rig.Inserts(s, 3);
        rig.CancelAtSecondWrite();
        var (run, id) = await rig.ApplyAsync(s, edit, patch);

        var ex = await Assert.ThrowsAsync<QuerithmException>(() => run.WaitAsync(Wait));
        Assert.Equal("cancelled", ex.Code);
        var done = await rig.Notifier.WaitDone(id);
        Assert.Equal(ExecState.Cancelled, done.State);
        // Nothing written: the patch's own transaction was rolled back, never committed, and the tab holds none.
        var log = rig.Statements();
        Assert.Contains(RollbackSql(engine), log);
        Assert.DoesNotContain(CommitSql(engine), log);
        Assert.Equal(2, rig.Writes);
        Assert.Equal((TxState.None, (PhysicalConnection?)null), (s.TxState, s.Pinned));
        Assert.Equal(1, s.ExecLock.CurrentCount);
    }

    /// <summary>
    /// D7 (CancelRecovery): the run's Cancel stops the running statement through the provider off its own thread (TiDB: a
    /// KILL on a side connection, a round trip). When the statement ends first, the stop is still on its way: the undo or the
    /// commit that follows waits for it, so the KILL meant for the statement never stops the ROLLBACK or the COMMIT instead.
    /// The fake's stop is held 300 ms; the undo / commit must start after it ended.
    /// </summary>
    [Theory]
    [InlineData(1, false)] // cancelled during the first of two statements: the second is never sent, the patch is undone
    [InlineData(2, true)]  // cancelled during the last one: too late to change anything, it commits
    public async Task The_undo_or_commit_waits_for_a_stop_still_on_its_way(int cancelAt, bool commits)
    {
        await using var rig = new Rig("mysql");
        rig.Provider.Traits = rig.Provider.Traits with { CancelsOnlyThroughProvider = true, FixedCommandTimeoutS = 0 };
        long stopEnded = 0, finishAt = 0;
        rig.Provider.OnCancel = _ =>
        {
            Thread.Sleep(300);
            Interlocked.Exchange(ref stopEnded, System.Diagnostics.Stopwatch.GetTimestamp());
        };
        rig.BeforeTx = (sql, _) =>
        {
            if (sql is "ROLLBACK" or "COMMIT") Interlocked.CompareExchange(ref finishAt, System.Diagnostics.Stopwatch.GetTimestamp(), 0);
        };
        var s = rig.Open();
        var (edit, patch) = rig.Inserts(s, 2);
        rig.OnWrite = (n, _, _) =>
        {
            if (n == cancelAt) rig.Executions.Cancel(rig.Id!); // the statement itself ends before the stop lands
            return Task.FromResult(FakeResult.None);
        };
        var (run, id) = await rig.ApplyAsync(s, edit, patch);
        if (commits) Assert.True((await run.WaitAsync(Wait)).Result.Ok);
        else Assert.Equal("cancelled", (await Assert.ThrowsAsync<QuerithmException>(() => run.WaitAsync(Wait))).Code);
        await rig.Notifier.WaitDone(id);
        Assert.Equal(1, rig.Provider.CancelCount); // one stop for one Cancel
        Assert.Equal(cancelAt, rig.Writes);
        Assert.Contains(commits ? "COMMIT" : "ROLLBACK", rig.Statements());
        Assert.True(Interlocked.Read(ref stopEnded) > 0 && Interlocked.Read(ref finishAt) > Interlocked.Read(ref stopEnded),
            "the undo or commit started before the stop sent for the statement ended");
    }

    /// <summary>
    /// OPEN-ITEMS 2026-12-09 (TiDB): a Cancel while the patch's SAVEPOINT (or BEGIN) runs stops it through the provider (TiDB's
    /// KILL QUERY), as a row statement is stopped. Before, only the driver's own cancel (4 s later; on TiDB it breaks the
    /// connection) ended it, so the user's open transaction was lost. The fake SAVEPOINT returns only when the provider's stop
    /// reaches it, well before the driver's cancel would.
    /// </summary>
    [Fact]
    public async Task TiDB_a_cancel_during_the_patch_savepoint_stops_it_through_the_provider_and_keeps_the_users_transaction()
    {
        await using var rig = new Rig("mysql");
        rig.Provider.Traits = rig.Provider.Traits with { CancelsOnlyThroughProvider = true, FixedCommandTimeoutS = 0 };
        using var killed = new ManualResetEventSlim();
        rig.Provider.OnCancel = _ => killed.Set();
        var s = rig.Open();
        await rig.Sessions.TxAsync(s.Id, "begin", default);
        var (edit, patch) = rig.Inserts(s, 2);
        var stoppedByProvider = false;
        rig.BeforeTx = (sql, ct) =>
        {
            if (sql != "SAVEPOINT querithm_grid") return;
            rig.Executions.Cancel(rig.Id!);
            // TiDB's KILL QUERY ends the statement with an error; the driver's own cancel would come 4 s after the run's.
            stoppedByProvider = killed.Wait(TimeSpan.FromSeconds(3));
            if (stoppedByProvider) throw new ServerError("Query execution was interrupted");
            ct.WaitHandle.WaitOne(Wait);
            ct.ThrowIfCancellationRequested();
        };
        var (run, id) = await rig.ApplyAsync(s, edit, patch);

        Assert.Equal("cancelled", (await Assert.ThrowsAsync<QuerithmException>(() => run.WaitAsync(Wait))).Code);
        await rig.Notifier.WaitDone(id);
        Assert.True(stoppedByProvider, "the SAVEPOINT was not stopped through the provider");
        Assert.Equal(1, rig.Provider.CancelCount);
        Assert.Equal(0, rig.Writes);
        Assert.Equal(TxState.Open, s.TxState); // the user's transaction is still theirs
        Assert.NotNull(s.Pinned);
        Assert.True(s.Pinned!.IsOpen);
    }

    /// <summary>
    /// OPEN-ITEMS 2026-12-09 (CockroachDB's bounded COPY abort): when a write breaks the pinned connection and its close then
    /// never finishes (Npgsql's close of a connector that never answered), the lost-connection path's discard is bounded by
    /// the pool's close limit, so the run ends and the tab's ExecLock is free. Before, the discard awaited the close forever.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)] // a driver that closes synchronously: the bound covers it too
    public async Task A_lost_connection_whose_close_never_finishes_still_frees_the_tab(bool blocks)
    {
        await using var rig = new Rig("pg");
        var s = rig.Open();
        await rig.Sessions.TxAsync(s.Id, "begin", default);
        var pinned = s.Pinned!;
        pinned.Pool.CloseLimit = TimeSpan.FromMilliseconds(300);
        var neverClosed = new TaskCompletionSource();
        ((FakeDbConnection)pinned.Db).DisposeGate = neverClosed;
        ((FakeDbConnection)pinned.Db).DisposeBlocks = blocks;
        var (edit, patch) = rig.Inserts(s, 2);
        rig.OnWrite = (n, cmd, _) =>
        {
            if (n < 2) return Task.FromResult(FakeResult.None);
            cmd.Fake.Break();
            throw new InvalidOperationException("The connection is broken.");
        };
        try
        {
            var (run, id) = await rig.ApplyAsync(s, edit, patch);
            await Assert.ThrowsAnyAsync<Exception>(() => run.WaitAsync(Wait));
            await rig.Notifier.WaitDone(id).WaitAsync(Wait);
            Assert.Equal(1, s.ExecLock.CurrentCount);
            Assert.Equal((TxState.None, (PhysicalConnection?)null), (s.TxState, s.Pinned));
            Assert.Equal(ConnLifecycle.Discarded, pinned.State);
        }
        finally { neverClosed.TrySetResult(); }
    }

    /// <summary>
    /// OPEN-ITEMS 2026-12-09 (found on CockroachDB): inside a transaction a failed statement already aborted (25P02), the
    /// patch's SAVEPOINT is refused. Before, the driver's text reached the grid; now it says to roll back first, nothing is
    /// written, and the user's transaction is left for them to end.
    /// </summary>
    [Theory]
    [InlineData("pg")]
    [InlineData("crdb")]
    public async Task Inside_an_aborted_transaction_apply_says_roll_back_your_transaction_first(string engine)
    {
        await using var rig = new Rig(engine);
        var s = rig.Open();
        await rig.Sessions.TxAsync(s.Id, "begin", default);
        var (edit, patch) = rig.Inserts(s, 2);
        rig.FailTx = sql => sql == "SAVEPOINT querithm_grid"
            ? new ServerError("current transaction is aborted, commands ignored until end of transaction block")
            : null;
        var (run, id) = await rig.ApplyAsync(s, edit, patch);

        var ex = await Assert.ThrowsAsync<QuerithmException>(() => run.WaitAsync(Wait));
        Assert.Equal("txAborted", ex.Code);
        Assert.Contains("Roll back your transaction first", ex.Message, StringComparison.Ordinal);
        await rig.Notifier.WaitDone(id);
        Assert.Equal(0, rig.Writes);
        Assert.DoesNotContain(RollbackSql(engine), rig.Statements()); // the user's transaction is theirs to end
        Assert.NotNull(s.Pinned);
    }

    [Theory, MemberData(nameof(Engines))]
    public async Task A_cancel_inside_the_users_transaction_goes_back_to_the_savepoint_and_keeps_that_transaction(string engine)
    {
        await using var rig = new Rig(engine);
        var s = rig.Open();
        await rig.Sessions.TxAsync(s.Id, "begin", default);
        Assert.Equal(TxState.Open, s.TxState);
        var (edit, patch) = rig.Inserts(s, 3);
        rig.CancelAtSecondWrite();
        var (run, id) = await rig.ApplyAsync(s, edit, patch);

        Assert.Equal("cancelled", (await Assert.ThrowsAsync<QuerithmException>(() => run.WaitAsync(Wait))).Code);
        await rig.Notifier.WaitDone(id);
        var log = rig.Statements();
        Assert.Contains(SavepointRollbackSql(engine), log);
        Assert.DoesNotContain(RollbackSql(engine), log); // the user's transaction is theirs to end
        Assert.Equal(TxState.Open, s.TxState);
        Assert.NotNull(s.Pinned);
        Assert.True(s.Pinned!.IsOpen);
        Assert.Null((await rig.Notifier.WaitDone(id)).Notices); // the user's transaction is as it was: nothing to tell
    }

    /// <summary>
    /// Every row was written, inside the user's open transaction, and the connection broke while the tab's state was read after it. Before:
    /// the window said "2 rows written" and nothing else, though the server had rolled them back with the transaction.
    /// </summary>
    [Theory, MemberData(nameof(Engines))]
    public async Task A_connection_lost_right_after_a_write_in_the_users_transaction_is_told_with_the_runs_end(string engine)
    {
        await using var rig = new Rig(engine);
        var s = rig.Open();
        await rig.Sessions.TxAsync(s.Id, "begin", default);
        var (edit, patch) = rig.Inserts(s, 2);
        var written = false;
        rig.FailTx = sql =>
        {
            if (sql.Contains("RELEASE", StringComparison.Ordinal)) written = true; // the patch is done; SQL Server has no RELEASE
            var asks = sql.Contains("TRANCOUNT", StringComparison.Ordinal) || sql.Contains("pg_current_xact_id", StringComparison.Ordinal)
                       || sql.Contains("transaction_status", StringComparison.Ordinal) || sql == MySqlTransactions.EventSql || sql == MySqlTransactions.InstrumentedSql.Trim();
            if (!asks || !(written || engine == "mssql" && rig.Writes == 2)) return null;
            foreach (var c in rig.Provider.Opened) c.Close();
            return new InvalidOperationException("the connection is broken");
        };
        var (run, id) = await rig.ApplyAsync(s, edit, patch);

        Assert.True((await run.WaitAsync(Wait)).Result.Ok);
        var done = await rig.Notifier.WaitDone(id);
        Assert.Equal(ExecState.Done, done.State);
        Assert.Equal([ExecutionService.WrittenAndLost], done.Notices!);
        Assert.Contains(rig.Messages(id), m => m.Message == ExecutionService.WrittenAndLost);
        Assert.Equal((TxState.None, (PhysicalConnection?)null, 1), (s.TxState, s.Pinned, s.LostTransactions));
    }

    [Theory, MemberData(nameof(Engines))]
    public async Task A_rollback_that_cannot_run_closes_the_connection_so_the_server_rolls_back(string engine)
    {
        await using var rig = new Rig(engine);
        var s = rig.Open();
        var (edit, patch) = rig.Inserts(s, 2);
        rig.CancelAtSecondWrite();
        rig.FailTx = sql => sql == RollbackSql(engine) ? new InvalidOperationException("the server stopped answering") : null;
        var (run, id) = await rig.ApplyAsync(s, edit, patch);

        await Assert.ThrowsAsync<QuerithmException>(() => run.WaitAsync(Wait));
        Assert.Contains("could not roll back the grid changes", Assert.Single((await rig.Notifier.WaitDone(id)).Notices!)); // the window shows these, not the messages
        var conn = Assert.Single(rig.Provider.Opened);
        Assert.NotEqual(ConnectionState.Open, conn.State); // closed: the uncommitted rows go with it
        Assert.Contains(rig.Messages(id), m => m.Message.Contains("could not roll back the grid changes", StringComparison.Ordinal));
        Assert.Equal((TxState.None, (PhysicalConnection?)null), (s.TxState, s.Pinned));
    }

    [Fact]
    public async Task Inside_the_users_transaction_an_undo_that_cannot_run_closes_the_connection_and_says_the_transaction_is_gone()
    {
        await using var rig = new Rig("pg");
        var s = rig.Open();
        await rig.Sessions.TxAsync(s.Id, "begin", default);
        var (edit, patch) = rig.Inserts(s, 2);
        rig.CancelAtSecondWrite();
        rig.FailTx = sql => sql.StartsWith("ROLLBACK", StringComparison.Ordinal) ? new InvalidOperationException("the server stopped answering") : null;
        var (run, id) = await rig.ApplyAsync(s, edit, patch);

        await Assert.ThrowsAsync<QuerithmException>(() => run.WaitAsync(Wait));
        Assert.Contains("your open transaction with them", Assert.Single((await rig.Notifier.WaitDone(id)).Notices!)); // once: the lost connection says the same
        Assert.Contains(rig.Messages(id), m => m.Message.Contains("your open transaction with them", StringComparison.Ordinal));
        // The lost-connection path: the pin is gone and the tab is told its transaction ended.
        Assert.Equal((TxState.None, (PhysicalConnection?)null), (s.TxState, s.Pinned));
        Assert.True(rig.Messages(id).Count(m => m.Severity == Severity.Warning) >= 2);
    }

    [Theory, MemberData(nameof(Engines))]
    public async Task A_commit_cut_short_says_the_outcome_is_unknown_so_the_webview_does_not_retry_blindly(string engine)
    {
        await using var rig = new Rig(engine);
        var s = rig.Open();
        var (edit, patch) = rig.Inserts(s, 2);
        rig.FailTx = sql =>
        {
            if (sql != CommitSql(engine)) return null;
            rig.Provider.Opened.Single().Break();
            return new InvalidOperationException("The connection is broken.");
        };
        var (run, id) = await rig.ApplyAsync(s, edit, patch);

        Assert.Equal("outcomeUnknown", (await Assert.ThrowsAsync<QuerithmException>(() => run.WaitAsync(Wait))).Code);
        Assert.Equal(ExecState.Failed, (await rig.Notifier.WaitDone(id)).State);
    }

    [Theory, MemberData(nameof(Engines))]
    public async Task A_commit_the_server_refuses_says_nothing_was_written(string engine)
    {
        await using var rig = new Rig(engine);
        var s = rig.Open();
        var (edit, patch) = rig.Inserts(s, 2);
        rig.FailTx = sql => sql == CommitSql(engine) ? new ServerError("deferred constraint violated") : null;
        var (run, id) = await rig.ApplyAsync(s, edit, patch);

        var ex = await Assert.ThrowsAsync<QuerithmException>(() => run.WaitAsync(Wait));
        Assert.Equal("applyFailed", ex.Code);
        Assert.Contains("nothing was written", ex.Message, StringComparison.Ordinal);
        await rig.Notifier.WaitDone(id);
        Assert.Contains(RollbackSql(engine), rig.Statements());
        Assert.Equal(TxState.None, s.TxState);
    }

    /// <summary>The state of a SqlClient connection reads open for a moment after its transport went: a COMMIT that was cut was then told as one the server refused.</summary>
    [Theory, MemberData(nameof(Engines))]
    public async Task A_commit_whose_error_says_the_connection_is_gone_never_says_nothing_was_written(string engine)
    {
        await using var rig = new Rig(engine);
        rig.Provider.ConnectionGoneImpl = ex => ex is ServerError;
        var s = rig.Open();
        var (edit, patch) = rig.Inserts(s, 2);
        rig.FailTx = sql => sql == CommitSql(engine) ? new ServerError("A transport-level error has occurred.") : null;
        var (run, id) = await rig.ApplyAsync(s, edit, patch);

        Assert.Equal("outcomeUnknown", (await Assert.ThrowsAsync<QuerithmException>(() => run.WaitAsync(Wait))).Code);
        Assert.Equal(ExecState.Failed, (await rig.Notifier.WaitDone(id)).State);
        Assert.Equal(ConnectionState.Closed, rig.Provider.Opened.First().State);
        Assert.Equal((TxState.None, (PhysicalConnection?)null), (s.TxState, s.Pinned));
    }

    // Phase D6: CockroachDB answers a COMMIT whose outcome it could not learn with 40003. That is no refusal: the changes
    // may be stored, so the apply says the outcome is unknown, never "nothing was written", and sends nothing again.
    [Fact]
    public async Task CockroachDB_an_ambiguous_commit_says_the_outcome_is_unknown_never_that_nothing_was_written()
    {
        await using var rig = new Rig("crdb");
        var s = rig.Open();
        var (edit, patch) = rig.Inserts(s, 2);
        rig.FailTx = sql => sql == "COMMIT" ? new Npgsql.PostgresException("result is ambiguous (error=rpc error)", "ERROR", "ERROR", "40003") : null;
        var (run, id) = await rig.ApplyAsync(s, edit, patch);

        var ex = await Assert.ThrowsAsync<QuerithmException>(() => run.WaitAsync(Wait));
        Assert.Equal("outcomeUnknown", ex.Code);
        Assert.StartsWith(Querithm.Providers.Postgres.CockroachDb.CockroachDbErrors.AmbiguousExplanation, ex.Message);
        Assert.DoesNotContain("nothing was written", ex.Message, StringComparison.Ordinal);
        await rig.Notifier.WaitDone(id);
        Assert.Equal(2, rig.Writes); // each insert sent once
    }

    [Theory, MemberData(nameof(Engines))]
    public async Task A_cancel_after_every_statement_ran_does_not_stop_the_commit(string engine)
    {
        await using var rig = new Rig(engine);
        var s = rig.Open();
        var (edit, patch) = rig.Inserts(s, 2);
        // The cancel lands as the COMMIT starts: every statement ran, so the patch is written once and reported as such.
        rig.BeforeTx = (sql, ct) =>
        {
            if (sql != CommitSql(engine)) return;
            rig.Executions.Cancel(rig.Id!);
            ct.ThrowIfCancellationRequested();
        };
        var (run, id) = await rig.ApplyAsync(s, edit, patch);

        var (result, _) = await run.WaitAsync(Wait);
        Assert.True(result.Ok);
        Assert.Equal(2, result.AppliedInserts);
        Assert.DoesNotContain(RollbackSql(engine), rig.Statements());
        Assert.Equal(ExecState.Done, (await rig.Notifier.WaitDone(id)).State);
        Assert.Equal(TxState.None, s.TxState);
    }

    [Fact]
    public async Task An_unknown_transaction_state_is_read_on_the_connection_and_nothing_is_written_when_it_stays_unknown()
    {
        await using var rig = new Rig("mssql");
        var s = rig.Open();
        await rig.Sessions.TxAsync(s.Id, "begin", default);
        s.TxState = TxState.Unknown; // e.g. a COMMIT whose deadline fired before its answer
        rig.FailTx = sql => sql == "SELECT @@TRANCOUNT" ? new InvalidOperationException("cannot read") : null;
        var (edit, patch) = rig.Inserts(s, 1);
        var (run, id) = await rig.ApplyAsync(s, edit, patch);

        Assert.Equal("txUnknown", (await Assert.ThrowsAsync<QuerithmException>(() => run.WaitAsync(Wait))).Code);
        await rig.Notifier.WaitDone(id);
        Assert.Equal(0, rig.Writes);
        Assert.Single(rig.Statements(), x => x == "BEGIN TRANSACTION"); // only the user's own BEGIN
        Assert.DoesNotContain("SAVE TRANSACTION querithm_grid", rig.Statements());
    }

    [Fact]
    public async Task An_unknown_state_that_reads_as_open_writes_under_a_savepoint_not_a_new_transaction()
    {
        await using var rig = new Rig("mssql");
        var s = rig.Open();
        await rig.Sessions.TxAsync(s.Id, "begin", default);
        s.TxState = TxState.Unknown;
        var (edit, patch) = rig.Inserts(s, 1);
        var (run, _) = await rig.ApplyAsync(s, edit, patch);

        Assert.True((await run.WaitAsync(Wait)).Result.Ok);
        var log = rig.Statements();
        Assert.Contains("SAVE TRANSACTION querithm_grid", log);
        Assert.Single(log, x => x == "BEGIN TRANSACTION");
        Assert.DoesNotContain("COMMIT TRANSACTION", log);
        Assert.Equal(TxState.Open, s.TxState);
    }

    /// <summary>
    /// The statements name the table to the server, and the metadata the verdict came from may be older than a RENAME: the server says
    /// whether the name still is the table with that id, once, in the write's own transaction and before the first row. Another one is
    /// refused with nothing written, and the user's transaction stays. Where ids are made of names there is nothing to ask.
    /// </summary>
    [Theory]
    [InlineData("mssql", false)]
    [InlineData("mssql", true)]
    [InlineData("pg", false)]
    [InlineData("pg", true)]
    [InlineData("crdb", false)]
    [InlineData("crdb", true)]
    [InlineData("mysql", false)] // stands for every engine whose ids are the server's own (Oracle), by its transaction control
    [InlineData("mysql", true)]
    public async Task A_name_that_is_another_table_now_is_refused_before_anything_is_written(string engine, bool inTransaction)
    {
        await using var rig = new Rig(engine);
        var s = rig.Open();
        var asked = new List<(string, long, int)>();
        var still = true;
        rig.Provider.StillTable = (table, id) => { asked.Add((table, id, rig.Writes)); return still; };
        var (edit, patch) = rig.Inserts(s, 2);
        if (inTransaction) await rig.Sessions.TxAsync(s.Id, "begin", default);
        Assert.True((await (await rig.ApplyAsync(s, edit, patch)).Run.WaitAsync(Wait)).Result.Ok);
        Assert.Equal([("t", 1L, 0)], asked);

        still = false;
        var writes = rig.Writes;
        var (run, _) = await rig.ApplyAsync(s, edit, patch);
        var e = await Assert.ThrowsAsync<QuerithmException>(() => run.WaitAsync(Wait));
        Assert.Equal("schemaChanged", e.Code);
        Assert.Contains(inTransaction ? "Commit or roll back your transaction" : "Refresh the schema", e.Message);
        Assert.Equal(writes, rig.Writes);
        Assert.Equal(inTransaction ? TxState.Open : TxState.None, s.TxState);

        // Third review: a question the server fails (a lock timeout) says nothing of the table. The patch fails with the server's own words.
        rig.Provider.StillTable = (_, _) => throw new ServerError("Lock request time out period exceeded.");
        var result = (await (await rig.ApplyAsync(s, edit, patch)).Run.WaitAsync(Wait)).Result;
        Assert.Equal((false, "Lock request time out period exceeded."), (result.Ok, result.Error));
        Assert.Equal(writes, rig.Writes);
        Assert.Equal(inTransaction ? TxState.Open : TxState.None, s.TxState);
        rig.Provider.StillTable = (table, id) => { asked.Add((table, id, rig.Writes)); return still; };

        // Ids made of names (SQLite, DuckDB, the MySQL family): the provider has what tells the tables apart there.
        asked.Clear();
        rig.Provider.Traits = rig.Provider.Traits with { ObjectIdsAreNames = true };
        Assert.Equal("schemaChanged", (await Assert.ThrowsAsync<QuerithmException>(async () => await (await rig.ApplyAsync(s, edit, patch)).Run.WaitAsync(Wait))).Code);
        Assert.Equal(writes, rig.Writes);
        still = true;
        Assert.True((await (await rig.ApplyAsync(s, edit, patch)).Run.WaitAsync(Wait)).Result.Ok);
        Assert.Equal(2, asked.Count);
    }

    /// <summary>
    /// A connection where an earlier run may have put a temporary table in the table's place: the provider is asked before anything
    /// is written, and told when a transaction is open, where it may not ask the server. Elsewhere it is not asked at all.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_write_that_would_reach_another_table_is_refused_before_anything_is_written(bool inTransaction)
    {
        await using var rig = new Rig("mysql");
        var s = rig.Open();
        var asked = new List<(string, bool)>();
        rig.Provider.Hidden = (table, inTx) => { asked.Add((table, inTx)); return "a TEMPORARY table hides it"; };
        var (edit, patch) = rig.Inserts(s, 1);
        Assert.True((await (await rig.ApplyAsync(s, edit, patch)).Run.WaitAsync(Wait)).Result.Ok);
        Assert.Empty(asked);

        s.NamesChanged = true;
        if (inTransaction) await rig.Sessions.TxAsync(s.Id, "begin", default);
        var writes = rig.Writes;
        var (run, _) = await rig.ApplyAsync(s, edit, patch);
        var e = await Assert.ThrowsAsync<QuerithmException>(() => run.WaitAsync(Wait));
        Assert.Equal(("tableHidden", "The grid changes were not applied: a TEMPORARY table hides it."), (e.Code, e.Message));
        e = await Assert.ThrowsAsync<QuerithmException>(() => rig.Editor.ReadRowTokensAsync(s, edit, new RowTokensParams { SessionId = s.Id, ExecutionId = "x", Keys = [[new GridValue { Text = "1" }]] }, default));
        Assert.Equal("tableHidden", e.Code);
        Assert.Equal([("t", inTransaction), ("t", inTransaction)], asked);
        Assert.Equal(writes, rig.Writes);
        Assert.Equal(inTransaction ? TxState.Open : TxState.None, s.TxState);
    }
}
