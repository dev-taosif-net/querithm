using System.Data;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core;
using Querithm.Core.Execution;
using Querithm.Core.Sessions;
using Querithm.Core.Store;
using Querithm.Host;
using Querithm.Tests.Fakes;
using Querithm.Tests.Security;

namespace Querithm.Tests;

/// <summary>
/// Performance stress 2026-11-30. P1: a run's STATISTICS IO / TIME rows are capped at <see cref="StatisticsCollector.MaxKept"/>
/// with exact totals (a 100,000-iteration loop sent 300,004 rows and froze the webview for 6.4 s). P2: a result the row
/// limit cut short is stopped on the server when that is safe (one plain query, one batch, no transaction, no actual
/// plan) instead of the driver reading every remaining row (SQL Server 3.0 → 0.4 s for a 1M-row table capped at 50,000).
/// </summary>
public class RowLimitAndStatisticsTests
{
    static readonly TimeSpan Wait = TestTime.Of(TimeSpan.FromSeconds(30));

    sealed class Rig : IAsyncDisposable
    {
        public FakeDbProvider Provider { get; } = new();
        public SessionManager Sessions { get; }
        public CapturingNotifier Notifier { get; } = new();
        public ExecutionService Executions { get; }
        /// <summary>The schema store behind the production SchemaCache (with <c>schemaCache: true</c>).</summary>
        public MetadataStore? Meta { get; }
        public Profile Profile => _profile;
        readonly Profile _profile;

        public Rig(bool drains = true, IDialectService? mysql = null, bool schemaCache = false)
        {
            var store = LocalStore.InMemory();
            var profiles = new ProfileStore(store);
            if (mysql != null) Provider.As(Engine.MySql, mysql);
            _profile = profiles.Save(mysql == null
                ? new Profile { Id = "", Name = "fake", Engine = Engine.Mssql, Host = "h", Auth = AuthKind.Sql, Username = "u" }
                : new Profile { Id = "", Name = "fake", Engine = Engine.MySql, Host = "h", Auth = AuthKind.Password, Username = "u" });
            Provider.Traits = Provider.Traits with { ReadsRemainingRows = drains };
            Sessions = new SessionManager(profiles, new ProviderRegistry([Provider]), Notifier, Log.Null);
            Sessions.RememberSecret(_profile.Id, "x");
            // The production schema source: a database never read is an empty snapshot, not null.
            Meta = schemaCache ? new MetadataStore(store) : null;
            Executions = new ExecutionService(Sessions, new CapturingFrames(), Notifier, new HistoryStore(store), Log.Null,
                Meta != null ? new Querithm.Core.Metadata.SchemaCache(Meta) : null);
        }

        public Session Open() => Sessions.Get(Sessions.Open(new SessionOpenParams { ProfileId = _profile.Id, Secret = "x" }).SessionId);
        public string Run(Session s, string sql, ExecuteOptions? o = null) =>
            Executions.Execute(new QueryExecuteParams { SessionId = s.Id, Sql = sql, Options = o ?? new ExecuteOptions { MaxRows = 10 } }).ExecutionId!;
        public Task<QueryDoneEvent> Done(string id) => Notifier.WaitDone(id, (int)Wait.TotalMilliseconds);
        public IEnumerable<string> Messages(string id) => Notifier.Of<ServerMessage>().Where(m => m.ExecutionId == id).Select(m => m.Message);

        public async ValueTask DisposeAsync()
        {
            await Executions.DisposeAsync();
            await Sessions.DisposeAsync();
        }
    }

    static DataTable Rows(int n) => FakeResult.Table([("a", typeof(int))], Enumerable.Range(0, n).Select(i => new object?[] { i }).ToArray());

    /// <summary>The batch's command (not the state reads after the run) and whether it was cancelled.</summary>
    static FakeDbCommand? Select(List<FakeDbCommand> seen) => seen.LastOrDefault(c => c.CommandText.Contains("FROM t", StringComparison.Ordinal));

    Func<FakeDbCommand, CancellationToken, Task<FakeResult>> Serve(List<FakeDbCommand> seen, FakeResult result) => (cmd, _) =>
    {
        lock (seen) seen.Add(cmd);
        return Task.FromResult(cmd.CommandText.Contains("FROM t", StringComparison.Ordinal) ? result : FakeResult.None);
    };

    // ------------------------------------------------------------------ P2: when the statement is stopped

    [Fact]
    public async Task A_plain_query_past_the_row_limit_is_stopped_on_the_server_and_the_run_ends_done()
    {
        await using var rig = new Rig();
        var seen = new List<FakeDbCommand>();
        // As SqlClient after an Attention: the next move ends in the cancel's error. That error is the stop, not the run's.
        rig.Provider.Handler = Serve(seen, new FakeResult([Rows(30)]) { FailAfterTables = new InvalidOperationException("Operation cancelled by user.") });
        var s = rig.Open();
        var id = rig.Run(s, "SELECT a FROM t");
        var done = await rig.Done(id);

        Assert.Equal(ExecState.Done, done.State);
        Assert.Null(done.Error);
        Assert.True(done.Truncated);
        Assert.True(Select(seen)?.CancelCalled);
        Assert.Contains(rig.Messages(id), m => m == "Result set 1: row limit of 10 reached; the statement was stopped on the server, so the remaining rows were not fetched.");
        Assert.Equal(1, s.ExecLock.CurrentCount);
    }

    [Fact]
    public async Task A_batch_of_more_than_one_statement_is_read_to_its_end()
    {
        await using var rig = new Rig();
        var seen = new List<FakeDbCommand>();
        rig.Provider.Handler = Serve(seen, new FakeResult([Rows(30), Rows(3)]));
        var s = rig.Open();
        // The second statement must still run: stopping the batch would skip it.
        var id = rig.Run(s, "SELECT a FROM t; SELECT a FROM t2");
        var done = await rig.Done(id);

        Assert.Equal(ExecState.Done, done.State);
        Assert.False(Select(seen)?.CancelCalled);
        Assert.Equal(2, done.ResultSetCount);
        Assert.Contains(rig.Messages(id), m => m.Contains("the remaining rows the server sends are read and dropped", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("SELECT a INTO #x FROM t")] // writes a table
    [InlineData("SELECT a FROM OPENQUERY(remote, 'SELECT a FROM t')")] // work elsewhere
    [InlineData("EXEC dbo.list_t -- FROM t")]
    public async Task A_statement_that_does_more_than_read_is_read_to_its_end(string sql)
    {
        await using var rig = new Rig();
        var seen = new List<FakeDbCommand>();
        rig.Provider.Handler = Serve(seen, new FakeResult([Rows(30)]));
        var s = rig.Open();
        var done = await rig.Done(rig.Run(s, sql));
        Assert.Equal(ExecState.Done, done.State);
        Assert.False(Select(seen)?.CancelCalled);
    }

    [Fact]
    public async Task A_run_of_several_batches_is_read_to_its_end()
    {
        await using var rig = new Rig();
        var seen = new List<FakeDbCommand>();
        rig.Provider.Handler = Serve(seen, new FakeResult([Rows(30)]));
        var s = rig.Open();
        // An earlier batch can change the session (SET IMPLICIT_TRANSACTIONS ON), a later one can meet a late cancel.
        var done = await rig.Done(rig.Run(s, "SELECT a FROM t\nGO\nSELECT 1"));
        Assert.Equal(ExecState.Done, done.State);
        Assert.False(Select(seen)?.CancelCalled);
    }

    [Fact]
    public async Task Inside_an_open_transaction_the_statement_is_read_to_its_end()
    {
        await using var rig = new Rig();
        var seen = new List<FakeDbCommand>();
        rig.Provider.Handler = Serve(seen, new FakeResult([Rows(30)]));
        var s = rig.Open();
        Assert.Equal(ExecState.Done, (await rig.Done(rig.Run(s, "BEGIN TRAN"))).State);
        Assert.Equal(TxState.Open, s.TxState);
        // A cancel rolls a transaction back on SQL Server with XACT_ABORT ON, and aborts it on PostgreSQL.
        var done = await rig.Done(rig.Run(s, "SELECT a FROM t"));
        Assert.Equal(ExecState.Done, done.State);
        Assert.False(Select(seen)?.CancelCalled);
        Assert.Equal(TxState.Open, s.TxState);
    }

    [Fact]
    public async Task A_script_that_begins_a_transaction_is_read_to_its_end()
    {
        await using var rig = new Rig();
        var seen = new List<FakeDbCommand>();
        rig.Provider.Handler = Serve(seen, new FakeResult([Rows(30)]));
        var s = rig.Open();
        var done = await rig.Done(rig.Run(s, "BEGIN TRAN; SELECT a FROM t"));
        Assert.Equal(ExecState.Done, done.State);
        Assert.False(Select(seen)?.CancelCalled);
    }

    [Fact]
    public async Task With_an_actual_plan_the_statement_is_read_to_its_end_so_the_plan_still_arrives()
    {
        await using var rig = new Rig();
        var seen = new List<FakeDbCommand>();
        rig.Provider.Handler = Serve(seen, new FakeResult([Rows(30)]));
        var s = rig.Open();
        var done = await rig.Done(rig.Run(s, "SELECT a FROM t", new ExecuteOptions { MaxRows = 10, ActualPlan = true }));
        Assert.Equal(ExecState.Done, done.State);
        Assert.False(Select(seen)?.CancelCalled);
    }

    [Fact]
    public async Task An_engine_whose_driver_stops_by_itself_is_not_cancelled_and_says_the_rows_were_not_fetched()
    {
        await using var rig = new Rig(drains: false); // Oracle, SQLite, DuckDB
        var seen = new List<FakeDbCommand>();
        rig.Provider.Handler = Serve(seen, new FakeResult([Rows(30)]));
        var s = rig.Open();
        var id = rig.Run(s, "SELECT a FROM t");
        var done = await rig.Done(id);
        Assert.Equal(ExecState.Done, done.State);
        Assert.False(Select(seen)?.CancelCalled);
        Assert.Contains(rig.Messages(id), m => m == "Result set 1: row limit of 10 reached; the remaining rows were not fetched.");
    }

    [Fact]
    public async Task A_cancel_that_cannot_be_sent_falls_back_to_reading_on()
    {
        await using var rig = new Rig();
        var seen = new List<FakeDbCommand>();
        rig.Provider.Handler = Serve(seen, new FakeResult([Rows(30)]));
        rig.Provider.CancelFails = new InvalidOperationException("side connection refused");
        var s = rig.Open();
        var id = rig.Run(s, "SELECT a FROM t");
        var done = await rig.Done(id);
        Assert.Equal(ExecState.Done, done.State);
        Assert.Null(done.Error);
        Assert.Contains(rig.Messages(id), m => m.Contains("read and dropped", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Without_a_cached_schema_a_mysql_query_is_read_to_its_end()
    {
        await using var rig = new Rig(mysql: new Querithm.Intelligence.MySql.MySqlLanguageService());
        var seen = new List<FakeDbCommand>();
        rig.Provider.Handler = Serve(seen, new FakeResult([Rows(30)]));
        var s = rig.Open();
        // A view could call a writing function, and without the schema nothing says which names are views.
        var done = await rig.Done(rig.Run(s, "SELECT a FROM t"));
        Assert.Equal(ExecState.Done, done.State);
        Assert.False(Select(seen)?.CancelCalled);
    }

    [Fact]
    public async Task A_mysql_database_whose_schema_was_never_read_is_read_to_its_end()
    {
        // Sidecar audit 2026-11-30: production's SchemaCache answers an empty snapshot (status Empty) before the first
        // refresh, which proves no name a table; before, its empty name set let a view through.
        await using var rig = new Rig(mysql: new Querithm.Intelligence.MySql.MySqlLanguageService(), schemaCache: true);
        var seen = new List<FakeDbCommand>();
        rig.Provider.Handler = Serve(seen, new FakeResult([Rows(30)]));
        var s = rig.Open();
        var done = await rig.Done(rig.Run(s, "SELECT a FROM t"));
        Assert.Equal(ExecState.Done, done.State);
        Assert.False(Select(seen)?.CancelCalled);
    }

    [Fact]
    public async Task A_schema_being_refreshed_still_proves_its_last_read_and_the_query_stops()
    {
        // Measured 2026-12-01: a background refresh kept MariaDB snapshots Refreshing for several runs, each of which read on.
        await using var rig = new Rig(mysql: new Querithm.Intelligence.MySql.MySqlLanguageService(), schemaCache: true);
        var seen = new List<FakeDbCommand>();
        rig.Provider.Handler = Serve(seen, new FakeResult([Rows(30)]) { FailAfterTables = new InvalidOperationException("Operation cancelled by user.") });
        var s = rig.Open();
        rig.Meta!.ApplyRefresh(rig.Profile.Id, "db", true, [new ObjectStamp(1, "db", "t", ObjectKind.Table, 1, null)], [],
            new MetadataBundle([], [], [], []), "16");
        rig.Meta.SetStatus(rig.Profile.Id, "db", SnapshotStatus.Refreshing);
        var id = rig.Run(s, "SELECT a FROM t");
        var done = await rig.Done(id);
        Assert.Equal(ExecState.Done, done.State);
        Assert.True(Select(seen)?.CancelCalled);
        Assert.Contains(rig.Messages(id), m => m.Contains("stopped on the server", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_session_whose_transaction_state_is_unknown_is_read_to_its_end()
    {
        // Unknown can be an open transaction (a cancelled COMMIT, a failed state read): a cancel could abort or roll it back.
        await using var rig = new Rig();
        var seen = new List<FakeDbCommand>();
        rig.Provider.Handler = Serve(seen, new FakeResult([Rows(30)]));
        var s = rig.Open();
        s.TxState = TxState.Unknown;
        var done = await rig.Done(rig.Run(s, "SELECT a FROM t"));
        Assert.Equal(ExecState.Done, done.State);
        Assert.False(Select(seen)?.CancelCalled);
    }

    [Fact]
    public async Task A_connection_lost_while_the_stopped_statement_ends_fails_the_run()
    {
        // Only the engine's own cancel error is the stop; anything else is the run's failure, as before.
        await using var rig = new Rig();
        var seen = new List<FakeDbCommand>();
        rig.Provider.Handler = Serve(seen, new FakeResult([Rows(30)])
        {
            WrapReader = (cmd, inner) => new HookedReader(inner, ct => cmd.CancelCalled
                ? throw new IOException("Unable to read data from the transport connection: An existing connection was forcibly closed.")
                : inner.NextResultAsync(ct)),
        });
        var s = rig.Open();
        var done = await rig.Done(rig.Run(s, "SELECT a FROM t"));
        Assert.True(Select(seen)?.CancelCalled);
        Assert.Equal(ExecState.Failed, done.State);
        Assert.Contains("forcibly closed", done.Error?.Message);
        Assert.Equal(1, s.ExecLock.CurrentCount);
    }

    [Fact]
    public async Task A_stop_that_came_after_the_server_sent_everything_says_the_rows_were_read()
    {
        // No cancel error: the statement had ended before the cancel landed (or a cancel that did nothing). Done, and said so.
        await using var rig = new Rig();
        var seen = new List<FakeDbCommand>();
        rig.Provider.Handler = Serve(seen, new FakeResult([Rows(30)]));
        var s = rig.Open();
        var id = rig.Run(s, "SELECT a FROM t");
        var done = await rig.Done(id);
        Assert.Equal(ExecState.Done, done.State);
        Assert.Contains(rig.Messages(id), m => m == "Result set 1: row limit of 10 reached; stopping the statement had no effect (it had already sent everything, or the server did not take the cancel), so the remaining rows were read and dropped.");
    }

    /// <summary>§4: the wait for the stopped statement to end is the user's to end too (a server that never acknowledges).</summary>
    [Fact]
    public async Task Cancel_ends_a_run_whose_stopped_statement_never_ends()
    {
        await using var rig = new Rig();
        var seen = new List<FakeDbCommand>();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Provider.Handler = Serve(seen, new FakeResult([Rows(30)])
        {
            WrapReader = (cmd, inner) => new HookedReader(inner, async ct =>
            {
                if (!cmd.CancelCalled) return await inner.NextResultAsync(ct);
                waiting.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct); // the server never acknowledges the cancel
                return false;
            }),
        });
        var s = rig.Open();
        var id = rig.Run(s, "SELECT a FROM t");
        await waiting.Task.WaitAsync(Wait);
        Assert.True(rig.Executions.Cancel(id).Cancelled);
        var done = await rig.Done(id);
        Assert.Equal(ExecState.Cancelled, done.State);
        Assert.Equal(1, s.ExecLock.CurrentCount);
    }

    /// <summary>
    /// Only the engine's own cancel error is a stop (sidecar audit 2026-11-30; the shapes measured against the fixture:
    /// Npgsql wraps 57014 in an OperationCanceledException). A dropped connection or another server error never is.
    /// </summary>
    [Fact]
    public void Each_engine_tells_its_cancel_error_from_any_other()
    {
        // PostgreSQL is never stopped at the row limit (decision 2026-12-01), so it recognizes no cancel error as a stop.
        IDbProvider pg = new Querithm.Providers.Postgres.PostgresProvider();
        Assert.False(pg.IsCancelError(new Npgsql.PostgresException("canceling statement due to user request", "ERROR", "ERROR", "57014")));
        Assert.False(pg.IsCancelError(new OperationCanceledException("A task was canceled.")));
        var lost = new IOException("An existing connection was forcibly closed.");
        foreach (IDbProvider p in new IDbProvider[] { pg, new Querithm.Providers.SqlServer.SqlServerProvider(), new Querithm.Providers.MySql.MySqlProvider() })
            Assert.False(p.IsCancelError(lost));
    }

    // ------------------------------------------------------------------ P1: statistics

    [Fact]
    public async Task Statistics_past_the_cap_are_counted_in_exact_totals_but_not_sent()
    {
        await using var rig = new Rig();
        const int statements = 3_000; // a loop: a parse-and-compile and an execution row per statement, plus an io row
        rig.Provider.Handler = (cmd, _) =>
        {
            if (!cmd.CommandText.Contains("WHILE", StringComparison.Ordinal)) return Task.FromResult(FakeResult.None);
            for (var i = 0; i < statements; i++)
            {
                rig.Provider.Emit!(new ProviderMessage(Severity.Info, "SQL Server parse and compile time: \n   CPU time = 1 ms, elapsed time = 1 ms."));
                rig.Provider.Emit!(new ProviderMessage(Severity.Info, "Table 'Orders'. Scan count 1, logical reads 3, physical reads 0."));
                rig.Provider.Emit!(new ProviderMessage(Severity.Info, " SQL Server Execution Times:\n   CPU time = 2 ms,  elapsed time = 5 ms."));
            }
            return Task.FromResult(FakeResult.None);
        };
        var s = rig.Open();
        var done = await rig.Done(rig.Run(s, "WHILE 1 = 1 SELECT 1", new ExecuteOptions { StatisticsIo = true, StatisticsTime = true }));

        Assert.Equal(ExecState.Done, done.State);
        Assert.Equal(StatisticsCollector.MaxKept, done.Statistics!.Length);
        Assert.Equal(3 * statements - StatisticsCollector.MaxKept, done.StatisticsOmitted);
        Assert.Equal(new StatisticsTotals { IoRows = statements, LogicalReads = 3L * statements, TimeRows = 2 * statements, CpuMs = 3.0 * statements }, done.StatisticsTotals);
        // Server time is the execution rows only, over all of them.
        Assert.Equal(5.0 * statements, done.ServerElapsedMs);
        Assert.Equal(2.0 * statements, done.ServerCpuMs);
    }

    [Fact]
    public async Task A_run_without_statistics_sends_none()
    {
        await using var rig = new Rig();
        var s = rig.Open();
        var done = await rig.Done(rig.Run(s, "SELECT 1"));
        Assert.Null(done.Statistics);
        Assert.Null(done.StatisticsTotals);
        Assert.Equal(0, done.StatisticsOmitted);
        Assert.Null(done.ServerElapsedMs);
    }

    [Fact]
    public void The_collector_is_safe_to_add_to_from_several_threads()
    {
        var c = new StatisticsCollector();
        Parallel.For(0, 10_000, i => c.Add(new StatementStats { Kind = i % 2 == 0 ? "io" : "time", LogicalReads = 1, CpuMs = 1, ElapsedMs = 1 }));
        var r = c.Snapshot();
        Assert.Equal(StatisticsCollector.MaxKept, r.Kept!.Length);
        Assert.Equal(10_000 - StatisticsCollector.MaxKept, r.Omitted);
        Assert.Equal(5_000, r.Totals!.IoRows);
        Assert.Equal(5_000, r.Totals.TimeRows);
        Assert.Equal(5_000.0, r.ServerElapsedMs);
    }
}
