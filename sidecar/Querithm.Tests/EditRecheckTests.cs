using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core;
using Querithm.Core.Execution;
using Querithm.Core.Metadata;
using Querithm.Core.Sessions;
using Querithm.Core.Store;
using Querithm.Providers.DuckDb;
using Querithm.Providers.MySql;
using Querithm.Providers.Oracle;
using Querithm.Providers.Postgres;
using Querithm.Providers.Sqlite;
using Querithm.Providers.SqlServer;
using Querithm.Tests.Fakes;

namespace Querithm.Tests;

/// <summary>
/// The edit option that "often did not appear": the verdict was decided once, from whatever metadata was cached when the
/// query ran, so a table created or altered since the last refresh stayed read-only until the user refreshed and re-ran.
/// Now a read-only verdict that out-of-date metadata may explain is marked <see cref="ResultEditInfo.Rechecking"/>, the
/// metadata is read again after the run, and <c>query.resultEdit</c> carries the final verdict — whatever happens to that read.
/// </summary>
public class EditRecheckTests
{
    public static TheoryData<string> AllEngines => new() { "mssql", "pg", "mysql", "oracle", "sqlite", "duckdb" };

    static IDataEditDialect Dialect(string engine) => engine switch
    {
        "pg" => new PostgresDataEdit(),
        "mysql" => new MySqlDataEdit(),
        "oracle" => new OracleDataEdit(),
        "sqlite" => new SqliteDataEdit(),
        "duckdb" => new DuckDbDataEdit(),
        _ => new SqlServerDataEdit(),
    };

    const string Missing = "app.t is not in this database's cached metadata";

    /// <summary>The table the queries read: id (primary key) and v, in a type each engine's dialect matches exactly.</summary>
    static SnapObject TableT(string engine)
    {
        var type = engine == "oracle" ? "NUMBER(10)" : "int";
        return new SnapObject
        {
            Id = 1, Schema = "app", Name = "t", Kind = ObjectKind.Table,
            Columns = [new SnapColumn { Name = "id", Type = type, Pk = true, Ordinal = 1 }, new SnapColumn { Name = "v", Type = type, Nullable = true, Ordinal = 2 }],
        };
    }

    static SchemaSnapshot Snap(params SnapObject[] objects) => new() { ProfileId = "p", Database = "db", Status = SnapshotStatus.Fresh, Fks = [], Objects = objects };

    /// <summary>Another table, so the snapshot is not empty: the stale one is the table, not the whole database.</summary>
    static SnapObject Other => new() { Id = 9, Schema = "app", Name = "other", Kind = ObjectKind.Table, Columns = [new SnapColumn { Name = "id", Type = "int", Pk = true, Ordinal = 1 }] };

    static ResultColumn[] Columns(params string[] names) => names.Select((c, i) => new ResultColumn { Name = c, TypeName = "int", ArrowType = "int32", Ordinal = i }).ToArray();

    // ------------------------------------------------------------------------------- the analyzer: what is worth a second look

    [Theory, MemberData(nameof(AllEngines))]
    public void A_missing_or_empty_snapshot_is_worth_reading_the_metadata_again(string engine)
    {
        foreach (var snapshot in new[] { null, Snap() with { Status = SnapshotStatus.Empty } })
        {
            var e = EditabilityAnalyzer.Analyze(Dialect(engine), Columns("id", "v"), null, snapshot, _ => []);
            Assert.False(e.Editable);
            Assert.True(e.Rechecking);
            Assert.Equal("Read-only: no cached metadata for this database yet (open it in the explorer to load it)", e.Reason);
        }
        // Read, and it lists no tables: said so, not "no metadata yet … open it in the explorer" (which the recheck then
        // called "checked against freshly read metadata" about a database it had just read). A new table may still come.
        var empty = EditabilityAnalyzer.Analyze(Dialect(engine), Columns("id", "v"), null, Snap(), _ => []);
        Assert.Equal((false, true, "Read-only: this database's cached metadata lists no tables"), (empty.Editable, empty.Rechecking, empty.Reason));
    }

    [Theory, MemberData(nameof(AllEngines))]
    public void Untraced_columns_say_the_providers_reason_and_are_rechecked_only_when_it_calls_them_stale(string engine)
    {
        var stale = EditabilityAnalyzer.Analyze(Dialect(engine), Columns("id", "v"), null, Snap(Other), _ => [], Missing, stale: true);
        Assert.Equal((false, true, "Read-only: " + Missing), (stale.Editable, stale.Rechecking, stale.Reason));

        // The same for a result whose columns are named but not one traces to a table (SELECT id, v FROM new_table).
        var none = EditabilityAnalyzer.Analyze(Dialect(engine), Columns("id", "v"), [null, null], Snap(Other), _ => [], Missing, stale: true);
        Assert.Equal((false, true, "Read-only: " + Missing), (none.Editable, none.Rechecking, none.Reason));

        // A reason the query's shape explains is final: reading the metadata again would change nothing.
        const string shape = "this result comes after EXEC in the same batch";
        var final = EditabilityAnalyzer.Analyze(Dialect(engine), Columns("id", "v"), null, Snap(Other), _ => [], shape, stale: false);
        Assert.Equal((false, false, "Read-only: " + shape), (final.Editable, final.Rechecking, final.Reason));

        // No reason from the provider: the old wording, and final.
        var unknown = EditabilityAnalyzer.Analyze(Dialect(engine), Columns("id", "v"), null, Snap(Other), _ => []);
        Assert.Equal((false, false, "Read-only: column origins unknown for this batch"), (unknown.Editable, unknown.Rechecking, unknown.Reason));
        var computed = EditabilityAnalyzer.Analyze(Dialect(engine), Columns("id", "v"), [null, null], Snap(Other), _ => []);
        Assert.Equal((false, false, "Read-only: the result has no table columns"), (computed.Editable, computed.Rechecking, computed.Reason));
    }

    [Theory, MemberData(nameof(AllEngines))]
    public void A_table_missing_from_the_snapshot_or_without_columns_is_rechecked_and_a_keyless_one_is_final(string engine)
    {
        ColumnOrigin?[] origins = [new ColumnOrigin(1, "id"), new ColumnOrigin(1, "v")];
        var gone = EditabilityAnalyzer.Analyze(Dialect(engine), Columns("id", "v"), origins, Snap(Other), _ => []);
        Assert.Equal((false, true), (gone.Editable, gone.Rechecking));

        var bare = EditabilityAnalyzer.Analyze(Dialect(engine), Columns("id", "v"), origins, Snap(TableT(engine) with { Columns = null }), _ => []);
        Assert.Equal((false, true, "Read-only: column metadata for app.t is not loaded yet"), (bare.Editable, bare.Rechecking, bare.Reason));

        var keyless = EditabilityAnalyzer.Analyze(Dialect(engine), Columns("id", "v"), origins, Snap(TableT(engine) with { Columns = [.. TableT(engine).Columns!.Select(c => c with { Pk = false })] }), _ => []);
        Assert.Equal((false, false), (keyless.Editable, keyless.Rechecking));

        // A join is the query's own doing.
        var join = EditabilityAnalyzer.Analyze(Dialect(engine), Columns("id", "x"), [new ColumnOrigin(1, "id"), new ColumnOrigin(9, "id")], Snap(TableT(engine), Other), _ => []);
        Assert.Equal((false, false), (join.Editable, join.Rechecking));

        var ok = EditabilityAnalyzer.Analyze(Dialect(engine), Columns("id", "v"), origins, Snap(TableT(engine)), _ => []);
        Assert.True(ok.Editable, ok.Reason);
        Assert.False(ok.Rechecking);
    }

    // ------------------------------------------------------------------------------- the execution path

    sealed class Schema : ISchemaSource
    {
        public volatile SchemaSnapshot? Current;
        public SchemaSnapshot? Get(string? profileId, string? database) => Current;
        public IReadOnlyList<string> Databases(string? profileId) => [];
    }

    sealed class Rig : IAsyncDisposable
    {
        public FakeDbProvider Provider { get; }
        public CapturingNotifier Notifier { get; } = new();
        public Schema Schema { get; } = new() { Current = Snap(Other) };
        public SessionManager Sessions { get; }
        public ExecutionService Executions { get; }
        public string SessionId { get; }
        public ProfileStore Profiles { get; }
        /// <summary>Calls of the metadata read; what it does is <see cref="OnRefresh"/> (default: the table appears).</summary>
        public string Engine { get; }
        public int Refreshes;
        public Func<CancellationToken, Task<string?>> OnRefresh;

        public Rig(string engine, bool withRefresh = true, params object?[][] rows)
        {
            Engine = engine;
            Provider = new FakeDbProvider
            {
                Handler = (_, _) => Task.FromResult(new FakeResult([FakeResult.Table([("id", typeof(int)), ("v", typeof(int))], rows)])),
                // The fake engine traces t only when the snapshot holds it, and calls anything else stale — as the real
                // providers do for a table the server read but the cache does not list.
                Origins = (_, _, snap) => snap?.Objects.Any(o => o.Id == 1 && o.Columns != null) == true
                    ? new TracedOrigins([new ColumnOrigin(1, "id"), new ColumnOrigin(1, "v")])
                    : new TracedOrigins(null, Missing, Stale: true),
            };
            OnRefresh = _ => { Schema.Current = Snap(Other, TableT(engine)); return Task.FromResult<string?>(null); };
            var store = LocalStore.InMemory();
            var profiles = Profiles = new ProfileStore(store);
            var profile = profiles.Save(new Profile { Id = "", Name = "fake", Engine = Contract.Engine.Mssql, Host = "h", Auth = AuthKind.Sql, Username = "u", DatabaseDefault = "db" });
            Sessions = new SessionManager(profiles, new ProviderRegistry([Provider]), Notifier, Log.Null);
            Sessions.RememberSecret(profile.Id, "x");
            Executions = new ExecutionService(Sessions, new CapturingFrames(), Notifier, new HistoryStore(store), Log.Null, Schema)
            {
                Editability = (_, cols, o, snap) => EditabilityAnalyzer.Analyze(Dialect(engine), cols, o.Columns, snap, _ => [], o.Why, o.Stale),
            };
            if (withRefresh) Executions.RefreshMetadata = async (_, _, _, ct) => { Interlocked.Increment(ref Refreshes); return await OnRefresh(ct); };
            SessionId = Sessions.Open(new SessionOpenParams { ProfileId = profile.Id, Secret = "x" }).SessionId;
        }

        public async Task<string> RunAsync(string sql = "SELECT id, v FROM app.t", string? session = null)
        {
            var id = Executions.Execute(new QueryExecuteParams { SessionId = session ?? SessionId, Sql = sql, Options = new ExecuteOptions { ConfirmedDestructive = true } }).ExecutionId!;
            Assert.Null((await Notifier.WaitDone(id)).Error);
            return id;
        }

        public ResultEditInfo First(string execution, int result = 0) =>
            Notifier.Of<QueryResultSetEvent>().Single(e => e.ExecutionId == execution && e.ResultIndex == result).Edit!;

        public async Task<ResultEditInfo> FinalAsync(string execution, int result = 0)
        {
            var deadline = DateTime.UtcNow + TestTime.Of(TimeSpan.FromSeconds(15));
            while (DateTime.UtcNow < deadline)
            {
                if (Notifier.Of<QueryResultEditEvent>().FirstOrDefault(e => e.ExecutionId == execution && e.ResultIndex == result) is { } e) return e.Edit;
                await Task.Delay(10);
            }
            throw new Xunit.Sdk.XunitException("no query.resultEdit arrived: the webview would show \"checking\" for ever");
        }

        public ResultEditInfo Recorded(string execution, int result = 0) => Executions.Recorded(SessionId, execution, result)!.Edit!;

        public async ValueTask DisposeAsync()
        {
            await Executions.DisposeAsync();
            await Sessions.DisposeAsync();
        }
    }

    [Theory, MemberData(nameof(AllEngines))]
    public async Task A_table_created_after_the_snapshot_was_read_becomes_editable_without_running_again(string engine)
    {
        await using var rig = new Rig(engine, rows: [[1, 10], [2, 20]]);
        var id = await rig.RunAsync();

        // First verdict: read-only, but marked as being checked — never a silent, final "read-only".
        var first = rig.First(id);
        Assert.Equal((false, true, "Read-only: " + Missing), (first.Editable, first.Rechecking, first.Reason));

        var final = await rig.FinalAsync(id);
        Assert.True(final.Editable, final.Reason);
        Assert.False(final.Rechecking);
        Assert.Equal(("app", "t"), (final.Schema, final.Table));
        Assert.Equal(["id"], final.KeyColumns);
        Assert.Equal(1, rig.Refreshes);

        // What Apply resolves against is the new verdict, with the origins traced the second time.
        var rec = rig.Executions.Recorded(rig.SessionId, id, 0)!;
        Assert.True(rec.Edit!.Editable);
        Assert.Equal([new ColumnOrigin(1, "id"), new ColumnOrigin(1, "v")], rec.Origins);
        Assert.Equal("db", rec.Database);
        Assert.Single(rig.Notifier.Of<QueryResultEditEvent>(), e => e.ExecutionId == id);
    }

    static bool NamesAreIds(string engine) => engine is "mysql" or "sqlite" or "duckdb";

    /// <summary>Two batches: the SELECT, and one that <paramref name="moves"/> says something of.</summary>
    static async Task<(string Id, ResultEditInfo First, ResultEditInfo Last)> ThenAsync(Rig rig, TableMoves moves, string select = "SELECT id, v FROM app.t", string? first = null)
    {
        const string later = "PRINT 'later'";
        rig.Provider.Traits = rig.Provider.Traits with { ObjectIdsAreNames = NamesAreIds(rig.Engine) };
        rig.Provider.Moved = (sql, after) => after < 0 && sql.Contains(later) ? moves : after < 0 && first != null && sql.Contains(first) ? new TableMoves([("app", "t")]) : TableMoves.None;
        var select1 = rig.Provider.Handler;
        rig.Provider.Handler = (cmd, ct) => cmd.CommandText.Contains("SELECT") ? select1(cmd, ct) : Task.FromResult(FakeResult.None);
        var id = await rig.RunAsync((first == null ? "" : first + "\nGO\n") + select + "\nGO\n" + later);
        await rig.Notifier.SettledAsync(id);
        return (id, rig.First(id), rig.Recorded(id));
    }

    /// <summary>
    /// A later statement of the run may have given the table's name to another one: metadata read after the run has that one under it, and the
    /// verdict decided again named it for rows it never held (2026-12-25).
    /// </summary>
    [Theory, MemberData(nameof(AllEngines))]
    public async Task A_verdict_decided_again_never_names_a_table_that_a_later_statement_of_the_run_put_there(string engine)
    {
        foreach (var moves in new[] { new TableMoves([("app", "T")]), new TableMoves([(null, "t")]), TableMoves.Unknown })
        {
            await using var rig = new Rig(engine, rows: [[1, 10]]);
            var (id, first, last) = await ThenAsync(rig, moves);
            Assert.True(first.Rechecking);
            Assert.Equal((false, false), (last.Editable, last.Rechecking));
            Assert.StartsWith("Read-only: a later statement of this run may have renamed or replaced app.t", last.Reason);
            Assert.Null(rig.Executions.Recorded(rig.SessionId, id, 0)!.Origins); // nothing for Apply to go by
        }
        // The name the query uses is a synonym's, or is found in another schema now: it need not be the table's.
        await using (var rig = new Rig(engine, rows: [[1, 10]]))
            Assert.False((await ThenAsync(rig, new TableMoves([(null, "syn")]), "SELECT id, v FROM syn")).Last.Editable);
        // Other tables' names, and parts of a word.
        await using (var rig = new Rig(engine, rows: [[1, 10]]))
        {
            var last = (await ThenAsync(rig, new TableMoves([(null, "other"), (null, "app_t"), (null, "ap")]))).Last;
            Assert.True(last.Editable, last.Reason);
        }
    }

    /// <summary>One batch of several statements (SQL Server): only what stands after the result's own statement counts for it, and for a later batch's not at all.</summary>
    [Theory, MemberData(nameof(AllEngines))]
    public async Task What_the_same_batch_moves_before_its_result_takes_no_edit_and_after_it_does(string engine)
    {
        foreach (var after in new[] { false, true })
        {
            await using var rig = new Rig(engine, rows: [[1, 10]]);
            rig.Provider.Moved = (_, result) => result < 0 || after ? new TableMoves([("app", "t")]) : TableMoves.None;
            var id = await rig.RunAsync();
            await rig.Notifier.SettledAsync(id);
            Assert.True(rig.First(id).Rechecking);
            Assert.Equal(!after, rig.Recorded(id).Editable);
        }
    }

    /// <summary>The verdict that came with the rows: taken back where the metadata's ids are names, so that Apply could not tell the new table from the old one.</summary>
    [Theory, MemberData(nameof(AllEngines))]
    public async Task An_editable_verdict_is_taken_back_when_a_later_statement_moves_the_name_and_ids_are_names(string engine)
    {
        foreach (var (moves, hits) in new[] { (new TableMoves([("app", "t")]), true), (new TableMoves([(null, "T")]), true), (TableMoves.Unknown, true), (new TableMoves([("other", "t")]), false), (new TableMoves([(null, "x")]), false), (TableMoves.None, false) })
        {
            await using var rig = new Rig(engine, rows: [[1, 10]]);
            rig.Schema.Current = Snap(Other, TableT(engine));
            var (id, first, last) = await ThenAsync(rig, moves);
            Assert.True(first.Editable, first.Reason);
            Assert.Equal(!(hits && NamesAreIds(engine)), last.Editable);
            // The webview is told, before the run ends.
            var told = rig.Notifier.Of<object>().Where(e => e is QueryResultEditEvent or QueryDoneEvent).ToList();
            Assert.Equal(last.Editable ? 1 : 2, told.Count);
            if (!last.Editable) Assert.Equal((last, true), (((QueryResultEditEvent)told[0]).Edit, told[1] is QueryDoneEvent));
        }
    }

    /// <summary>A ROLLBACK gives the names of the open transaction back to the tables that had them, whatever the ids are made of.</summary>
    [Theory, MemberData(nameof(AllEngines))]
    public async Task A_rollback_after_the_result_takes_back_what_names_moved_before_it(string engine)
    {
        var undone = new TableMoves([], Undone: true);
        await using (var rig = new Rig(engine, rows: [[1, 10]]))
        {
            rig.Schema.Current = Snap(Other, TableT(engine));
            var (_, first, last) = await ThenAsync(rig, undone, first: "PRINT 'made'");
            Assert.Equal((true, false), (first.Editable, last.Editable));
        }
        await using (var rig = new Rig(engine, rows: [[1, 10]]))
        {
            rig.Schema.Current = Snap(Other, TableT(engine));
            Assert.True((await ThenAsync(rig, undone)).Last.Editable);
        }
    }

    /// <summary>
    /// The same with the Rollback button, which is no statement of a run: every result of the tab under such a name is taken back, one that is
    /// still to be decided too. Commit, and a rollback of a transaction that moved no name, take nothing.
    /// </summary>
    [Theory, MemberData(nameof(AllEngines))]
    public async Task The_rollback_button_takes_back_what_names_moved_in_its_transaction(string engine)
    {
        foreach (var (end, moves, before, taken) in new[] { ("rollback", true, false, true), ("commit", true, false, false), ("rollback", false, false, false), ("rollback", true, true, false) })
        {
            await using var rig = new Rig(engine, rows: [[1, 10]]);
            rig.Schema.Current = Snap(Other, TableT(engine));
            rig.Provider.Traits = rig.Provider.Traits with { ObjectIdsAreNames = NamesAreIds(engine) };
            rig.Provider.Moved = (sql, after) => moves && after < 0 && sql.Contains("PRINT") ? new TableMoves([("app", "t")]) : TableMoves.None;
            if (before) await rig.RunAsync("PRINT 'made'"); // saved at once: no rollback undoes it
            await rig.Sessions.TxAsync(rig.SessionId, "begin", default);
            if (!before) await rig.RunAsync("PRINT 'made'");
            var id = await rig.RunAsync();
            Assert.True(rig.Recorded(id).Editable);
            await rig.Sessions.TxAsync(rig.SessionId, end, default);
            Assert.Equal(!taken, rig.Recorded(id).Editable);
            Assert.Equal(taken ? 1 : 0, rig.Notifier.Of<QueryResultEditEvent>().Count(e => e.ExecutionId == id));
            if (taken) Assert.Contains("may have been rolled back", rig.Recorded(id).Reason);
        }
        // Still being decided when the button is pressed: the metadata has the old table again.
        await using var late = new Rig(engine, rows: [[1, 10]]);
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refresh = late.OnRefresh;
        late.OnRefresh = async ct => { await reading.Task.WaitAsync(ct); return await refresh(ct); };
        late.Provider.Moved = (sql, after) => after < 0 && sql.Contains("PRINT") ? new TableMoves([("app", "t")]) : TableMoves.None;
        await late.Sessions.TxAsync(late.SessionId, "begin", default);
        await late.RunAsync("PRINT 'made'");
        var run = await late.RunAsync();
        Assert.True(late.Recorded(run).Rechecking);
        await late.Sessions.TxAsync(late.SessionId, "rollback", default);
        reading.SetResult();
        Assert.False((await late.FinalAsync(run)).Editable);
        Assert.False(late.Recorded(run).Editable);
    }

    /// <summary>
    /// First review: the end of a transaction no ROLLBACK of the text says. An error or a cancel that ends the one a run began itself gives the
    /// names back; without a transaction every statement was saved, and after a COMMIT nothing is given back.
    /// </summary>
    [Theory, MemberData(nameof(AllEngines))]
    public async Task A_transaction_that_a_failed_run_leaves_behind_gives_the_names_back(string engine)
    {
        var made = new TableMoves([("app", "t")]);
        foreach (var (what, first, second, last, fails, taken) in new[]
        {
            ("an error", made with { Begins = true }, TableMoves.None, TableMoves.None, true, true),
            ("no transaction", made, TableMoves.None, TableMoves.None, true, false),
            ("saved before it", made, TableMoves.None with { Begins = true }, TableMoves.None, true, false),
            ("a COMMIT", made with { Begins = true }, TableMoves.None, TableMoves.None with { Commits = true }, false, false),
            ("a routine's ROLLBACK", new TableMoves([], Any: true, Begins: true), TableMoves.None, TableMoves.None, false, true),
            ("a routine and a COMMIT", new TableMoves([], Any: true, Begins: true), TableMoves.None, TableMoves.None with { Commits = true }, false, false),
            ("another table's", new TableMoves([("app", "x")], Begins: true), TableMoves.None, TableMoves.None, true, false),
        })
        {
            await using var rig = new Rig(engine, rows: [[1, 10]]);
            rig.Schema.Current = Snap(Other, TableT(engine));
            rig.Provider.Traits = rig.Provider.Traits with { ObjectIdsAreNames = NamesAreIds(engine) };
            rig.Provider.Moved = (sql, after) => after >= 0 ? TableMoves.None : sql.Contains("'1'") ? first : sql.Contains("'2'") ? second : sql.Contains("'3'") ? last : TableMoves.None;
            var select = rig.Provider.Handler;
            rig.Provider.Handler = (cmd, ct) => cmd.CommandText.Contains("SELECT id") ? select(cmd, ct)
                : cmd.CommandText.Contains("'3'") && fails ? throw new InvalidOperationException("the server rolled back") : Task.FromResult(FakeResult.None);
            var id = rig.Executions.Execute(new QueryExecuteParams { SessionId = rig.SessionId, Sql = "PRINT '1'\nGO\nPRINT '2'\nGO\nSELECT id, v FROM app.t\nGO\nPRINT '3'" }).ExecutionId!;
            Assert.Equal(fails, (await rig.Notifier.WaitDone(id)).Error != null);
            Assert.True(rig.First(id).Editable);
            Assert.True(taken == !rig.Recorded(id).Editable, $"{what}: {rig.Recorded(id).Reason}");
            if (taken) Assert.Contains("may have been rolled back", rig.Recorded(id).Reason);
        }
    }

    /// <summary>The state the server reports, where it is not what the fake counts.</summary>
    sealed class SaidState : FakeTransactions
    {
        public TxState? Says { get; set; }
        public override Task<TxState> StateAsync(System.Data.Common.DbConnection connection, CancellationToken ct) => Says is { } said ? Task.FromResult(said) : base.StateAsync(connection, ct);
    }

    /// <summary>
    /// Second review: SQL Server's COMMIT inside a nested BEGIN TRANSACTION only counts down. The names its statements moved are still the open
    /// transaction's, and the Rollback button after it gives them back.
    /// </summary>
    [Theory, MemberData(nameof(AllEngines))]
    public async Task A_commit_button_that_leaves_the_transaction_open_forgets_no_moved_name(string engine)
    {
        await using var rig = new Rig(engine, rows: [[1, 10]]);
        var tx = new SaidState();
        rig.Provider.Transactions = tx;
        rig.Schema.Current = Snap(Other, TableT(engine));
        rig.Provider.Traits = rig.Provider.Traits with { ObjectIdsAreNames = NamesAreIds(engine) };
        rig.Provider.Moved = (sql, after) => after < 0 && sql.Contains("PRINT") ? new TableMoves([("app", "t")]) : TableMoves.None;
        await rig.Sessions.TxAsync(rig.SessionId, "begin", default);
        await rig.RunAsync("PRINT 'made'");
        var id = await rig.RunAsync();
        tx.Says = TxState.Open;
        Assert.Equal(TxState.Open, (await rig.Sessions.TxAsync(rig.SessionId, "commit", default)).TxState);
        Assert.True(rig.Recorded(id).Editable);
        tx.Says = null;
        await rig.Sessions.TxAsync(rig.SessionId, "rollback", default);
        Assert.False(rig.Recorded(id).Editable);
        Assert.Contains("may have been rolled back", rig.Recorded(id).Reason);
    }

    /// <summary>
    /// Second review: where a run goes on after an error (SQL Server), the error may end the transaction and a later batch open another: the state
    /// after the run says nothing of the first. And a transaction may open by itself, since a run before this one said so.
    /// </summary>
    [Theory, MemberData(nameof(AllEngines))]
    public async Task An_error_in_a_transaction_that_another_one_follows_gives_the_names_back(string engine)
    {
        var made = new TableMoves([("app", "t")]);
        async Task<Rig> Started()
        {
            var rig = new Rig(engine, rows: [[1, 10]]);
            rig.Schema.Current = Snap(Other, TableT(engine));
            rig.Provider.Traits = rig.Provider.Traits with { ObjectIdsAreNames = NamesAreIds(engine) };
            rig.Provider.Moved = (sql, after) => after >= 0 ? TableMoves.None : sql.Contains("'made'") ? made : sql.Contains("'begin'") ? TableMoves.None with { Begins = true } : sql.Contains("'implicit'") ? TableMoves.None with { Begins = true, Implicit = true } : TableMoves.None;
            var select = rig.Provider.Handler;
            rig.Provider.Handler = (cmd, ct) => cmd.CommandText.Contains("SELECT id") ? select(cmd, ct) : cmd.CommandText.Contains("'fails'") ? throw new InvalidOperationException("the server rolled back") : Task.FromResult(FakeResult.None);
            await Task.CompletedTask;
            return rig;
        }
        async Task<string> Run(Rig rig, params string[] batches)
        {
            var id = rig.Executions.Execute(new QueryExecuteParams { SessionId = rig.SessionId, Sql = string.Join("\nGO\n", batches) }).ExecutionId!;
            await rig.Notifier.WaitDone(id);
            Assert.True(rig.First(id).Editable);
            return id;
        }
        const string select = "SELECT id, v FROM app.t";

        await using (var rig = await Started())
        {
            // Another transaction is open when the run ends.
            var tx = new SaidState { Says = TxState.Open };
            rig.Provider.Transactions = tx;
            Assert.False(rig.Recorded(await Run(rig, "PRINT 'begin'", "PRINT 'made'", select, "PRINT 'fails'", "PRINT 'begin'")).Editable);
        }
        await using (var rig = await Started())
        {
            // Nothing was open: the change was saved by itself.
            Assert.True(rig.Recorded(await Run(rig, "PRINT 'made'", select, "PRINT 'fails'")).Editable);
            // Until a run turned such transactions on, which the connection keeps.
            await rig.RunAsync("PRINT 'implicit'");
            Assert.False(rig.Recorded(await Run(rig, "PRINT 'made'", select, "PRINT 'fails'")).Editable);
        }
    }

    /// <summary>First review: on SQL Server one batch may hold the change, a routine and the ROLLBACK, and a ROLLBACK that did not run.</summary>
    [Theory, MemberData(nameof(AllEngines))]
    public async Task A_rollback_takes_back_what_stood_before_the_result_and_nothing_read_after_it(string engine)
    {
        var made = new TableMoves([("app", "t")]);
        // A routine beside the ROLLBACK: what it did came after the rows and is undone.
        foreach (var (before, taken) in new[] { (TableMoves.None, false), (made, true) })
        {
            await using var rig = new Rig(engine, rows: [[1, 10]]);
            rig.Schema.Current = Snap(Other, TableT(engine));
            var last = (await ThenAsync(rig, new TableMoves([], Any: true, Undone: true), first: before.Moves ? "PRINT 'made'" : null)).Last;
            Assert.Equal(taken || NamesAreIds(engine), !last.Editable);
        }
        // In the batch of the result itself.
        await using (var rig = new Rig(engine, rows: [[1, 10]]))
        {
            rig.Schema.Current = Snap(Other, TableT(engine));
            rig.Provider.Moved = (_, after) => after < 0 ? made with { Undone = true } : new TableMoves([], Undone: true) { Before = made };
            Assert.False(rig.Recorded(await rig.RunAsync()).Editable);
        }
        // A ROLLBACK in a CATCH that did not run: the names of its own batch are still the open transaction's, for the button.
        await using (var rig = new Rig(engine, rows: [[1, 10]]))
        {
            rig.Schema.Current = Snap(Other, TableT(engine));
            rig.Provider.Moved = (sql, after) => after < 0 && sql.Contains("made") ? made with { Undone = true } : TableMoves.None;
            await rig.Sessions.TxAsync(rig.SessionId, "begin", default);
            await rig.RunAsync("PRINT 'made'");
            var id = await rig.RunAsync();
            Assert.True(rig.Recorded(id).Editable);
            await rig.Sessions.TxAsync(rig.SessionId, "rollback", default);
            Assert.False(rig.Recorded(id).Editable);
        }
        // Rows read after a ROLLBACK that settles all of it.
        await using (var rig = new Rig(engine, rows: [[1, 10]]))
        {
            rig.Schema.Current = Snap(Other, TableT(engine));
            rig.Provider.Moved = (sql, after) => after >= 0 ? TableMoves.None : sql.Contains("made") ? made : sql.Contains("undo") ? new TableMoves([], Undone: true, Settled: true) : TableMoves.None;
            await rig.Sessions.TxAsync(rig.SessionId, "begin", default);
            var older = await rig.RunAsync("PRINT 'made'\nGO\nSELECT id, v FROM app.t");
            Assert.True(rig.Recorded(older).Editable);
            var id = await rig.RunAsync("PRINT 'undo'\nGO\nSELECT id, v FROM app.t");
            Assert.Equal((true, false), (rig.Recorded(id).Editable, rig.Recorded(older).Editable));
            await rig.Sessions.TxAsync(rig.SessionId, "rollback", default);
            Assert.True(rig.Recorded(id).Editable);
        }
    }

    /// <summary>
    /// Fourth review: SQL Server's batches as its own reader reads them. A ROLLBACK that surely ran has ended the transaction, so a routine before it
    /// says nothing of what is read outside it; a permission to make a routine hides nothing; and a setting that is turned off opens no transaction.
    /// </summary>
    [Theory]
    [InlineData(true, "BEGIN TRAN; EXEC p; ROLLBACK", Select)]
    [InlineData(true, Select, "BEGIN TRAN; EXEC p; ROLLBACK")]
    [InlineData(true, "BEGIN TRAN; EXEC p; ROLLBACK", Select, "EXEC q")]
    [InlineData(true, "BEGIN TRAN; DROP TABLE app.t; CREATE TABLE app.t (id INT); ROLLBACK", Select, "EXEC q")]
    [InlineData(true, "SET IMPLICIT_TRANSACTIONS OFF", "EXEC p", Select)]
    [InlineData(false, "SET IMPLICIT_TRANSACTIONS ON", "EXEC p", Select)]
    // Read inside a transaction that a routine may have rolled back, a second one after the ROLLBACK among them.
    [InlineData(false, "BEGIN TRAN; EXEC p", Select, "EXEC q")]
    [InlineData(false, "BEGIN TRAN; EXEC p; ROLLBACK", "BEGIN TRAN; EXEC p", Select, "EXEC q")]
    [InlineData(false, "BEGIN TRAN; COMMIT; BEGIN TRAN; ROLLBACK; BEGIN TRAN; EXEC p", Select, "EXEC q")]
    [InlineData(false, "BEGIN TRAN; EXEC p", "BEGIN TRY SELECT 1 AS a END TRY BEGIN CATCH ROLLBACK END CATCH", Select, "EXEC q")]
    [InlineData(false, "BEGIN TRAN; EXEC p", "ROLLBACK TRAN savepoint", Select, "EXEC q")]
    [InlineData(false, "BEGIN TRAN; EXEC p", Select, "ROLLBACK")]
    [InlineData(false, "BEGIN TRAN; GRANT CREATE PROCEDURE TO u; DROP TABLE app.t; CREATE TABLE app.t (id INT)", Select, "ROLLBACK")]
    // Fifth review: a ROLLBACK that the server passed over, and one that is only a word of a text over several lines (QUOTED_IDENTIFIER OFF).
    [InlineData(false, "BEGIN TRAN; EXEC p", "SET NOEXEC ON", "ROLLBACK", "SET NOEXEC OFF", Select, "ROLLBACK")]
    [InlineData(false, "BEGIN TRAN; DROP TABLE app.t; CREATE TABLE app.t (id INT)", "SET SHOWPLAN_TEXT ON", "ROLLBACK", "SET SHOWPLAN_TEXT OFF", Select, "IF @@TRANCOUNT > 0 ROLLBACK")]
    [InlineData(false, "BEGIN TRAN; EXEC p", "ROLLBACK; SET PARSEONLY ON", "SET PARSEONLY OFF", Select, "EXEC q")]
    [InlineData(false, "SET IMPLICIT_TRANSACTIONS ON", "EXEC p", "SET NOCOUNT, NOEXEC ON; ROLLBACK", "SET NOEXEC OFF", Select, "ROLLBACK")]
    [InlineData(false, "BEGIN TRAN; EXEC p", "PRINT \"to undo it:\nROLLBACK;\n\"", Select, "ROLLBACK")]
    [InlineData(false, "BEGIN TRAN; EXEC p", "SELECT 1 AS [a\nb's]; SET NOEXEC ON", "ROLLBACK", "SET NOEXEC OFF", Select, "ROLLBACK")]
    [InlineData(true, "SET NOEXEC OFF", "BEGIN TRAN; EXEC p; ROLLBACK", Select)]
    [InlineData(true, Select, "SELECT TransactionId AS [Txn\nno] FROM app.pay")] // seventh review
    public async Task Sql_server_only_the_transaction_the_rows_were_read_in_takes_their_edit(bool editable, params string[] batches)
    {
        await using var rig = SqlServerReader();
        rig.Provider.Transactions = new SaidState { Says = TxState.None }; // a routine or a ROLLBACK ended what the text began
        var id = await rig.RunAsync(string.Join("\nGO\n", batches));
        Assert.True(editable == rig.Recorded(id).Editable, rig.Recorded(id).Reason);
    }

    const string Select = "SELECT id, v FROM app.t";

    /// <summary>
    /// Open item of 2026-12-25: a procedure begins or ends the transaction, which only the server knows. <paramref name="says"/> is what it answers, O(pen)
    /// or N(one): between two batches, and last at the run's end.
    /// </summary>
    [Theory]
    // The transaction is over before the rows are read.
    [InlineData(true, "NN", "BEGIN TRAN; EXEC p; IF @@TRANCOUNT > 0 ROLLBACK", Select)]
    [InlineData(true, "NN", "BEGIN TRY BEGIN TRAN; EXEC p; ROLLBACK END TRY BEGIN CATCH ROLLBACK END CATCH", Select)]
    [InlineData(true, "NN", "BEGIN TRAN; EXEC p; COMMIT", Select, "BEGIN TRAN; PRINT 1; ROLLBACK")]
    [InlineData(true, "NN", "EXEC p", Select, "EXEC q")]
    [InlineData(true, "OO", "EXEC p", Select)]
    // They are read inside one that a procedure began, and it is over afterwards.
    [InlineData(false, "ON", "EXEC p", Select, "EXEC q")]
    [InlineData(false, "ONO", "EXEC p", Select, "EXEC q", "BEGIN TRAN")]
    [InlineData(false, "ON", "BEGIN TRAN; COMMIT", "BEGIN TRAN; EXEC p", Select, "EXEC q")]
    [InlineData(false, "ON", "BEGIN TRAN; BEGIN TRAN; EXEC p; COMMIT", Select, "EXEC q")]
    // The COMMIT is an earlier transaction's (review of 2026-12-26).
    [InlineData(false, "N", "BEGIN TRAN; COMMIT", "BEGIN TRAN; DROP TABLE app.x; CREATE TABLE app.t (id INT)", Select, "EXEC q")]
    [InlineData(false, "N", "BEGIN TRAN; COMMIT; BEGIN TRAN; CREATE TABLE app.t (id INT)", Select, "EXEC q")]
    [InlineData(false, "OO", "EXEC p", Select, "ROLLBACK", "BEGIN TRAN")]
    // Saved by the script itself: Apply asks the server about the table.
    [InlineData(true, "ON", "EXEC p", Select, "COMMIT")]
    // The server says nothing: as without the question.
    [InlineData(false, "?N", "BEGIN TRAN; EXEC p; IF @@TRANCOUNT > 0 ROLLBACK", Select)]
    public async Task Sql_server_says_what_a_procedure_did_to_the_transaction(bool editable, string says, params string[] batches)
    {
        await using var rig = SqlServerReader();
        var tx = new SayingState(says);
        rig.Provider.Transactions = tx;
        AsksForTheTransaction(rig);
        var id = await rig.RunAsync(string.Join("\nGO\n", batches));
        Assert.True(editable == rig.Recorded(id).Editable, $"{rig.Recorded(id).Reason}, asked {tx.Asked}");
        Assert.Equal(says.Length, tx.Asked);
    }

    /// <summary>A round trip only where a verdict depends on the answer; one more is the run's last, for the tab's state.</summary>
    [Theory]
    [InlineData(1, "EXEC p", "EXEC q", "UPDATE app.t SET v = 1", "PRINT 'x'")] // no rows to edit
    [InlineData(1, Select, "UPDATE app.t SET v = 1", Select)] // nothing that is not in the text
    [InlineData(1, "BEGIN TRAN; ALTER TABLE app.t ADD w INT; COMMIT", Select, Select)]
    [InlineData(1, "EXEC p")]
    [InlineData(2, "EXEC p", "EXEC q", "EXEC r", Select, Select, Select)] // once for all of them
    [InlineData(3, "EXEC p", Select, "EXEC q", "PRINT 'x'")] // the rows of the second are at stake
    [InlineData(1, "EXEC p", "SELECT id, v, @@ROWCOUNT FROM app.t")] // which would be the question's
    public async Task Sql_server_is_asked_for_the_transaction_only_where_a_verdict_depends_on_it(int asked, params string[] batches)
    {
        await using var rig = SqlServerReader();
        var tx = new SayingState("N");
        rig.Provider.Transactions = tx;
        AsksForTheTransaction(rig);
        await rig.RunAsync(string.Join("\nGO\n", batches));
        Assert.Equal(asked, tx.Asked);
        tx.Asked = 0;
        rig.Provider.Traits = rig.Provider.Traits with { RoutinesMoveTransactions = false };
        await rig.RunAsync(string.Join("\nGO\n", batches));
        Assert.Equal(1, tx.Asked);
    }

    /// <summary>The fake's statements as SQL Server's reader counts them; the fake returns fewer sets than that.</summary>
    static void AsksForTheTransaction(Rig rig)
    {
        var reader = new Querithm.Providers.SqlServer.SqlServerProvider();
        rig.Provider.Earlier = reader.ReadsEarlierRun;
        rig.Provider.Sets = (sql, inBatch) => reader.ResultSetsOf(sql, inBatch, rig.Schema.Current) is { } sets ? sets with { Count = null, Firm = true } : null;
        rig.Provider.Traits = rig.Provider.Traits with { RoutinesMoveTransactions = true };
    }

    /// <summary>Answers with one letter after the other, and then with the last: O(pen), N(one), anything else for no answer.</summary>
    sealed class SayingState(string says) : FakeTransactions
    {
        public int Asked { get; set; }
        public override Task<TxState> StateAsync(System.Data.Common.DbConnection connection, CancellationToken ct) =>
            Task.FromResult(says[Math.Min(Asked++, says.Length - 1)] switch { 'O' => TxState.Open, 'N' => TxState.None, _ => TxState.Unknown });
    }

    static Rig SqlServerReader()
    {
        var rig = new Rig("mssql", rows: [[1, 10]]);
        rig.Schema.Current = Snap(Other, TableT("mssql"));
        var reader = new Querithm.Providers.SqlServer.SqlServerProvider();
        rig.Provider.Moved = (sql, after) => reader.MovesTables(sql, after, rig.Schema.Current);
        var select = rig.Provider.Handler;
        rig.Provider.Handler = (cmd, ct) => cmd.CommandText.Contains("SELECT id") ? select(cmd, ct) : Task.FromResult(FakeResult.None);
        return rig;
    }

    /// <summary>
    /// Fourth review: the same over several runs. The ROLLBACK of a later run takes back what was read inside, and nothing read after it. One that
    /// the server did not run (SET NOEXEC ON) leaves the transaction open, and the button still gives its names back.
    /// </summary>
    [Fact]
    public async Task Sql_server_a_rollback_of_a_later_run_ends_what_the_first_one_began()
    {
        await using var rig = SqlServerReader();
        var tx = new SaidState { Says = TxState.Open };
        rig.Provider.Transactions = tx;
        var inside = await rig.RunAsync("BEGIN TRAN; EXEC p\nGO\n" + Select);
        Assert.True(rig.Recorded(inside).Editable);
        tx.Says = TxState.None;
        var after = await rig.RunAsync("ROLLBACK\nGO\n" + Select);
        Assert.Equal((false, true), (rig.Recorded(inside).Editable, rig.Recorded(after).Editable));

        // Not run: the server still has the transaction open, and began no other one.
        tx.Says = TxState.Open;
        await rig.RunAsync("BEGIN TRAN; EXEC p");
        await rig.RunAsync("SET NOEXEC ON\nGO\nROLLBACK\nGO\nBEGIN TRAN\nGO\nSET NOEXEC OFF");
        var still = await rig.RunAsync(Select);
        Assert.True(rig.Recorded(still).Editable);
        tx.Says = null;
        await rig.Sessions.TxAsync(rig.SessionId, "rollback", default);
        Assert.False(rig.Recorded(still).Editable);
    }

    /// <summary>
    /// A read of Querithm's own ended the transaction beside a run of the tab (a deadlock's victim): that run went well, and has no error or
    /// ROLLBACK to tell of it. The name is the old table's again all the same. A COMMIT that the doubt did not touch keeps the names it saved.
    /// </summary>
    [Theory]
    [InlineData("UPDATE app.u SET v = 1", false)]
    [InlineData("COMMIT", true)]
    public async Task Sql_server_a_transaction_lost_to_a_read_gives_its_names_back(string next, bool editable)
    {
        await using var rig = SqlServerReader();
        var tx = new SaidState { Says = TxState.Open };
        rig.Provider.Transactions = tx;
        await rig.RunAsync("BEGIN TRAN; DROP TABLE app.t; CREATE TABLE app.t (id INT PRIMARY KEY, v INT)");
        var inside = await rig.RunAsync(Select);
        Assert.True(rig.Recorded(inside).Editable, rig.Recorded(inside).Reason);
        rig.Sessions.Get(rig.SessionId).DoubtTransaction();
        tx.Says = TxState.None;
        await rig.RunAsync(next);
        Assert.Equal(editable, rig.Recorded(inside).Editable);
    }

    /// <summary>
    /// While the server passes over statements, the tab keeps its connection: a transaction may be open on it. A read of Querithm's own gets no
    /// answer there either: an object that exists read as missing, and one in another database was refused for a transaction nobody had begun.
    /// </summary>
    [Fact]
    public async Task Sql_server_a_read_of_querithms_own_goes_past_a_connection_that_skips_statements()
    {
        await using var rig = SqlServerReader();
        var tx = new SaidState { Says = TxState.Unknown };
        rig.Provider.Transactions = tx;
        var store = new MetadataStore(LocalStore.InMemory());
        var objects = new ObjectService(rig.Sessions, new MetadataService(rig.Sessions, store, new SchemaCache(store), rig.Notifier, Log.Null));
        var s = rig.Sessions.Get(rig.SessionId);

        await rig.RunAsync("SET SHOWPLAN_XML ON");
        var kept = s.Pinned!;
        Assert.Equal((true, TxState.Unknown), (kept.SkipsStatements, s.TxState));
        await using (var lease = await rig.Sessions.LeaseAsync(s, default)) Assert.NotSame(kept, lease.Conn);
        Assert.NotSame(kept.Db, await objects.OnConnectionAsync(s.Id, null, c => Task.FromResult(c), default));
        Assert.NotSame(kept.Db, await objects.OnConnectionAsync(s.Id, "other", c => Task.FromResult(c), default));
        Assert.Same(kept, s.Pinned);
        // The tab's own runs stay on it, and once the server answers again, so do the reads: only there is what the transaction made.
        tx.Says = TxState.Open;
        await rig.RunAsync("SET SHOWPLAN_XML OFF");
        await using (var lease = await rig.Sessions.LeaseAsync(s, default)) Assert.Same(kept, lease.Conn);
        Assert.Equal("txOpen", (await Assert.ThrowsAsync<QuerithmException>(() => objects.OnConnectionAsync(s.Id, "other", c => Task.FromResult(c), default))).Code);
    }

    /// <summary>Where DDL ends the transaction by itself (Oracle, the MySQL family), a rollback gives no name back.</summary>
    [Fact]
    public async Task A_rollback_takes_nothing_back_where_ddl_commits_by_itself()
    {
        await using var rig = new Rig("mysql", rows: [[1, 10]]);
        rig.Schema.Current = Snap(Other, TableT("mysql"));
        rig.Provider.Transactions = new CommittingDdl();
        rig.Provider.Moved = (sql, after) => after < 0 && sql.Contains("PRINT") ? new TableMoves([("app", "t")]) : TableMoves.None;
        await rig.Sessions.TxAsync(rig.SessionId, "begin", default);
        await rig.RunAsync("PRINT 'made'");
        var id = await rig.RunAsync();
        await rig.Sessions.TxAsync(rig.SessionId, "rollback", default);
        Assert.True(rig.Recorded(id).Editable);
    }

    [Theory, MemberData(nameof(AllEngines))]
    public async Task What_the_connection_said_before_the_batch_goes_with_its_result(string engine)
    {
        await using var rig = new Rig(engine, rows: [[1, 10]]);
        rig.Provider.Before = sql => "before " + sql;
        await rig.Notifier.SettledAsync(await rig.RunAsync());
        // Both readings: with the rows, and again after the run.
        Assert.Equal(["before SELECT id, v FROM app.t", "before SELECT id, v FROM app.t"], rig.Provider.Scopes);
        // A question that fails is no failure of the run.
        rig.Provider.Before = _ => throw new InvalidOperationException("no answer");
        await rig.RunAsync();
        Assert.Null(rig.Provider.Scopes.Last());
    }

    [Theory, MemberData(nameof(AllEngines))]
    public async Task An_empty_result_of_a_new_table_becomes_editable_too(string engine)
    {
        // "When the table returns no rows the edit option does not appear": an empty table is usually a new one, which the
        // cached metadata does not hold yet. The verdict never depended on rows; it depended on that cache.
        await using var rig = new Rig(engine);
        var id = await rig.RunAsync();
        Assert.True(rig.First(id).Rechecking);
        var final = await rig.FinalAsync(id);
        Assert.True(final.Editable, final.Reason);
        Assert.Null(final.InsertBlockedReason); // the first row can be added
    }

    [Theory, MemberData(nameof(AllEngines))]
    public async Task An_empty_result_of_a_known_table_is_editable_at_once(string engine)
    {
        await using var rig = new Rig(engine);
        rig.Schema.Current = Snap(Other, TableT(engine));
        var id = await rig.RunAsync();
        var first = rig.First(id);
        Assert.True(first.Editable, first.Reason);
        Assert.False(first.Rechecking);
        Assert.Equal(0, rig.Refreshes);
        Assert.Empty(rig.Notifier.Of<QueryResultEditEvent>());
    }

    [Theory, MemberData(nameof(AllEngines))]
    public async Task A_verdict_that_stays_read_only_against_fresh_metadata_is_final_and_is_not_checked_on_every_run(string engine)
    {
        await using var rig = new Rig(engine, rows: [[1, 10]]);
        rig.OnRefresh = _ => Task.FromResult<string?>(null); // the refresh succeeds, the table is still not listed (a temporary table)
        var id = await rig.RunAsync();
        var final = await rig.FinalAsync(id);
        Assert.Equal((false, false, "Read-only: " + Missing + ExecutionService.CheckedFresh), (final.Editable, final.Rechecking, final.Reason));
        Assert.Equal(final, rig.Recorded(id));

        // The same reason on the same database moments later: no second metadata read, and the answer is final at once.
        var again = await rig.RunAsync();
        var first = rig.First(again);
        Assert.Equal((false, false, "Read-only: " + Missing + ExecutionService.CheckedFresh), (first.Editable, first.Rechecking, first.Reason));
        Assert.Equal(1, rig.Refreshes);
        Assert.DoesNotContain(rig.Notifier.Of<QueryResultEditEvent>(), e => e.ExecutionId == again);

        // A run with DDL makes that finding old: the metadata is read again (Oracle, fourth review: a table renamed moments later
        // was settled by the finding from before, and kept its old name).
        var ddl = rig.Executions.Execute(new QueryExecuteParams { SessionId = rig.SessionId, Sql = "CREATE TABLE app.fresh (id int); SELECT id, v FROM app.t" }).ExecutionId!;
        await rig.Notifier.WaitDone(ddl);
        Assert.Contains(rig.Notifier.Of<QueryResultSetEvent>(), e => e.ExecutionId == ddl && e.Edit is { Rechecking: true });
        for (var i = 0; i < 200 && rig.Refreshes < 2; i++) await Task.Delay(10);
        Assert.Equal(2, rig.Refreshes);

        // Once that window has passed, it is checked again (the table may exist in the catalog by now).
        rig.Executions.RecheckSettle = TimeSpan.Zero;
        rig.OnRefresh = _ => { rig.Schema.Current = Snap(Other, TableT(engine)); return Task.FromResult<string?>(null); };
        var later = await rig.RunAsync();
        Assert.True(rig.First(later).Rechecking);
        Assert.True((await rig.FinalAsync(later)).Editable);
        Assert.Equal(3, rig.Refreshes);
    }

    [Theory, MemberData(nameof(AllEngines))]
    public async Task A_metadata_read_that_fails_leaves_the_result_read_only_with_the_reason_and_is_tried_again_next_run(string engine)
    {
        await using var rig = new Rig(engine, rows: [[1, 10]]);
        rig.OnRefresh = _ => Task.FromResult<string?>("the server was not found");
        var id = await rig.RunAsync();
        var final = await rig.FinalAsync(id);
        Assert.Equal((false, false), (final.Editable, final.Rechecking));
        Assert.Equal("Read-only: " + Missing + " — reading the metadata again failed: the server was not found", final.Reason);
        Assert.False(rig.Recorded(id).Rechecking);

        // A failed read settles nothing: the next run tries again, and succeeds.
        rig.OnRefresh = _ => { rig.Schema.Current = Snap(Other, TableT(engine)); return Task.FromResult<string?>(null); };
        var again = await rig.RunAsync();
        Assert.True(rig.First(again).Rechecking);
        Assert.True((await rig.FinalAsync(again)).Editable);
        Assert.Equal(2, rig.Refreshes);
    }

    [Theory, MemberData(nameof(AllEngines))]
    public async Task A_metadata_read_that_throws_still_answers(string engine)
    {
        await using var rig = new Rig(engine, rows: [[1, 10]]);
        rig.OnRefresh = _ => throw new InvalidOperationException("connection reset; Password=hunter2");
        var id = await rig.RunAsync();
        var final = await rig.FinalAsync(id);
        Assert.Equal((false, false), (final.Editable, final.Rechecking));
        Assert.StartsWith("Read-only: " + Missing + " — reading the metadata again failed: connection reset", final.Reason);
        Assert.DoesNotContain("hunter2", final.Reason); // §13: a driver message is scrubbed before it reaches the webview
    }

    [Theory, MemberData(nameof(AllEngines))]
    public async Task A_metadata_read_that_never_ends_is_given_up_within_its_limit(string engine)
    {
        await using var rig = new Rig(engine, rows: [[1, 10]]);
        rig.Executions.RecheckLimit = TimeSpan.FromMilliseconds(150);
        rig.OnRefresh = async ct => { await Task.Delay(Timeout.Infinite, ct); return null; }; // a server that never answers
        var id = await rig.RunAsync();
        var final = await rig.FinalAsync(id);
        Assert.Equal((false, false), (final.Editable, final.Rechecking));
        Assert.Equal("Read-only: " + Missing + " — reading the metadata again failed: it did not finish within 0 s", final.Reason);
    }

    [Theory, MemberData(nameof(AllEngines))]
    public async Task A_read_only_result_the_query_itself_explains_is_never_rechecked(string engine)
    {
        await using var rig = new Rig(engine, rows: [[1, 10]]);
        rig.Provider.Origins = (_, _, _) => new TracedOrigins(null, "this result comes after EXEC in the same batch");
        var id = await rig.RunAsync();
        var first = rig.First(id);
        Assert.Equal((false, false, "Read-only: this result comes after EXEC in the same batch"), (first.Editable, first.Rechecking, first.Reason));
        await Task.Delay(100);
        Assert.Equal(0, rig.Refreshes);
        Assert.Empty(rig.Notifier.Of<QueryResultEditEvent>());
    }

    [Theory, MemberData(nameof(AllEngines))]
    public async Task A_shape_refusal_is_never_rechecked(string engine)
    {
        await using var rig = new Rig(engine, rows: [[1, 10]]);
        rig.Provider.EditRefusal = (_, _) => "the same table (t) appears more than once in the query";
        var id = await rig.RunAsync();
        var first = rig.First(id);
        Assert.Equal((false, false), (first.Editable, first.Rechecking));
        await Task.Delay(100);
        Assert.Equal(0, rig.Refreshes);
    }

    [Theory, MemberData(nameof(AllEngines))]
    public async Task Without_a_way_to_read_the_metadata_again_the_first_verdict_is_final(string engine)
    {
        await using var rig = new Rig(engine, withRefresh: false, rows: [[1, 10]]);
        var id = await rig.RunAsync();
        var first = rig.First(id);
        Assert.Equal((false, false, "Read-only: " + Missing), (first.Editable, first.Rechecking, first.Reason));
        Assert.False(rig.Recorded(id).Rechecking);
    }

    [Theory, MemberData(nameof(AllEngines))]
    public async Task Every_result_set_of_a_run_is_answered_by_one_metadata_read(string engine)
    {
        await using var rig = new Rig(engine);
        var table = FakeResult.Table([("id", typeof(int)), ("v", typeof(int))], [1, 10]);
        rig.Provider.Handler = (_, _) => Task.FromResult(new FakeResult([table, table, table]));
        var id = await rig.RunAsync("SELECT id, v FROM app.t; SELECT id, v FROM app.t; SELECT id, v FROM app.t");
        for (var i = 0; i < 3; i++)
        {
            Assert.True(rig.First(id, i).Rechecking);
            Assert.True((await rig.FinalAsync(id, i)).Editable);
        }
        Assert.Equal(1, rig.Refreshes);
        Assert.Equal(3, rig.Notifier.Of<QueryResultEditEvent>().Count(e => e.ExecutionId == id));
    }

    [Theory, MemberData(nameof(AllEngines))]
    public async Task The_final_verdict_arrives_after_the_run_ended(string engine)
    {
        // The metadata is read after the run let go of its connection: a session-owned engine reads it on that connection.
        await using var rig = new Rig(engine, rows: [[1, 10]]);
        var id = await rig.RunAsync();
        await rig.FinalAsync(id);
        var order = rig.Notifier.All.Select(x => x.Payload).ToList();
        var done = order.FindIndex(p => p is QueryDoneEvent d && d.ExecutionId == id);
        var edit = order.FindIndex(p => p is QueryResultEditEvent e && e.ExecutionId == id);
        Assert.True(done >= 0 && edit > done, $"query.done at {done}, query.resultEdit at {edit}");
    }

    /// <summary>Another tab of the profile, on an engine whose ids are made of names, whose reader says what the runs move.</summary>
    static (Rig Rig, string Other) TwoTabs(string engine, int? port = null)
    {
        var rig = Known((_, _) => null);
        IDbProvider reader = engine == "mysql" ? new Querithm.Providers.MySql.MySqlProvider() : new Querithm.Providers.DuckDb.DuckDbProvider();
        rig.Provider.Moved = (sql, after) => reader.MovesTables(sql, after, null);
        rig.Provider.Traits = rig.Provider.Traits with { ObjectIdsAreNames = true, Locations = engine == "duckdb" ? [LocationKind.File] : [LocationKind.Server], OneAccessModePerFile = engine == "duckdb", DefaultPort = 3306 };
        var handle = rig.Provider.Handler;
        rig.Provider.Handler = (cmd, ct) =>
        {
            if (cmd.CommandText.Trim() is ['U', 'S', 'E', ' ', .. var name]) ((FakeDbConnection)cmd.Connection!).DatabaseName = name;
            return handle(cmd, ct);
        };
        var profile = rig.Sessions.Get(rig.SessionId).Profile;
        if (port != null) profile = rig.Profiles.Save(profile with { Id = "", Port = port });
        rig.Sessions.RememberSecret(profile.Id, "x");
        return (rig, rig.Sessions.Open(new SessionOpenParams { ProfileId = profile.Id, Secret = "x" }).SessionId);
    }

    static RowsTable Asked(Rig rig, string execution, Func<RecordedResult, RecordedResult>? change = null)
    {
        var recorded = rig.Executions.Recorded(rig.SessionId, execution, 0)!;
        Assert.True(recorded.Edit!.Editable, recorded.Edit.Reason);
        return rig.Executions.RowsTableOf(rig.Sessions.Get(rig.SessionId), change?.Invoke(recorded) ?? recorded, recorded.Edit);
    }

    /// <summary>
    /// Review of 2026-12-26: a name with no database is in the one the connection was in as its batch was sent, not in the one the run began in; and a
    /// profile that names the engine's own port is on the same server as one that names none.
    /// </summary>
    [Theory]
    [InlineData("USE app\nGO\nRENAME TABLE t TO t_old, t_new TO t", true)]
    [InlineData("USE app; RENAME TABLE t TO t_old, t_new TO t", true)] // one batch, under a DELIMITER
    [InlineData("RENAME TABLE app.t TO app.t_old, app.t_new TO app.t", true)]
    [InlineData("USE app\nGO\nUSE elsewhere\nGO\nRENAME TABLE t TO t_old, t_new TO t", false)]
    [InlineData("RENAME TABLE t TO t_old, t_new TO t\nGO\nUSE app", false)]
    public async Task Another_tabs_rename_is_known_in_the_database_it_was_made_in(string script, bool moved)
    {
        foreach (var port in new int?[] { null, 3306 })
        {
            var (rig, other) = TwoTabs("mysql", port);
            await using var _ = rig;
            var id = await rig.RunAsync();
            Asked(rig, id);
            await rig.RunAsync(script, other);
            var refused = Record.Exception(() => Asked(rig, id));
            Assert.Equal(moved, refused is Querithm.Core.QuerithmException { Code: "schemaChanged" });
            Asked(rig, await rig.RunAsync()); // read after it
        }
    }

    /// <summary>
    /// Review of 2026-12-26: DuckDB has nothing to ask, and a COMMIT in the middle of the other tab's run counted only when that run ended.
    /// What it changed outside a transaction did count once more then, against rows that were read after the change.
    /// </summary>
    [Theory]
    [InlineData("BEGIN TRANSACTION\nGO\nCREATE TABLE app.t (id INT)", "COMMIT\nGO\nSELECT 'LONG'", true)]
    [InlineData("SELECT 1", "CREATE OR REPLACE TABLE app.t AS SELECT 1 AS id\nGO\nSELECT 'READ'\nGO\nSELECT 'LONG'", false)]
    [InlineData("SELECT 1", "BEGIN TRANSACTION\nGO\nCOMMIT\nGO\nCREATE OR REPLACE TABLE app.t AS SELECT 1 AS id\nGO\nSELECT 'READ'\nGO\nSELECT 'LONG'", false)]
    public async Task Another_tabs_commit_counts_while_its_run_goes_on(string before, string script, bool moved)
    {
        var (rig, other) = TwoTabs("duckdb");
        await using var _ = rig;
        var (at, go) = (new Dictionary<string, TaskCompletionSource>(), new Dictionary<string, TaskCompletionSource>());
        foreach (var word in new[] { "READ", "LONG" }) (at[word], go[word]) = (new(TaskCreationOptions.RunContinuationsAsynchronously), new(TaskCreationOptions.RunContinuationsAsynchronously));
        var handle = rig.Provider.Handler;
        rig.Provider.Handler = async (cmd, ct) =>
        {
            foreach (var word in at.Keys)
                if (cmd.CommandText.Contains($"'{word}'", StringComparison.Ordinal))
                {
                    at[word].TrySetResult();
                    await go[word].Task.WaitAsync(ct);
                }
            return await handle(cmd, ct);
        };
        var wait = TestTime.Of(TimeSpan.FromSeconds(10));
        await rig.RunAsync(before, other);
        var id = moved ? await rig.RunAsync() : "";
        var running = rig.RunAsync(script, other);
        if (!moved)
        {
            await at["READ"].Task.WaitAsync(wait);
            id = await rig.RunAsync();
        }
        go["READ"].SetResult();
        await at["LONG"].Task.WaitAsync(wait);
        void Check() => Assert.Equal(moved, Record.Exception(() => Asked(rig, id)) is Querithm.Core.QuerithmException { Code: "schemaChanged" });
        Check();
        go["LONG"].SetResult();
        await running;
        Check();
    }

    /// <summary>Second review of 2026-12-26: a tab that is closed while its COMMIT is on the way has a transaction until the COMMIT is answered.</summary>
    [Fact]
    public async Task What_a_closing_tab_commits_counts_when_the_tab_is_closed()
    {
        var (rig, other) = TwoTabs("duckdb");
        await using var _ = rig;
        var (at, go) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        var handle = rig.Provider.Handler;
        rig.Provider.Handler = async (cmd, ct) =>
        {
            if (cmd.CommandText.Trim() == "COMMIT")
            {
                at.TrySetResult();
                await go.Task; // the server has it: no Cancel takes it back
            }
            return await handle(cmd, ct);
        };
        var wait = TestTime.Of(TimeSpan.FromSeconds(10));
        await rig.RunAsync("BEGIN TRANSACTION\nGO\nCREATE TABLE app.t (id INT)", other);
        var committing = rig.RunAsync("COMMIT", other);
        await at.Task.WaitAsync(wait);
        var closing = rig.Sessions.CloseAsync(new SessionCloseParams { SessionId = other, Force = true });
        var id = await rig.RunAsync();
        Asked(rig, id);
        go.SetResult();
        await closing.WaitAsync(wait);
        await committing.WaitAsync(wait);
        Assert.Equal("schemaChanged", Assert.Throws<Querithm.Core.QuerithmException>(() => Asked(rig, id)).Code);
    }

    /// <summary>Second review of 2026-12-26: on Oracle and TiDB a long query keeps nobody from replacing its table before its first row comes.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Rows_that_hold_no_table_are_as_old_as_their_statement(bool holdsNone)
    {
        var (rig, _) = TwoTabs("mysql");
        await using var __ = rig;
        rig.Provider.Traits = rig.Provider.Traits with { ReadsHoldNoTable = holdsNone };
        var (handle, sent, came) = (rig.Provider.Handler, 0L, 0L);
        rig.Provider.Handler = async (cmd, ct) =>
        {
            if (!cmd.CommandText.Contains("FROM app.t")) return await handle(cmd, ct);
            sent = System.Diagnostics.Stopwatch.GetTimestamp();
            await Task.Delay(100, ct);
            var result = await handle(cmd, ct);
            came = System.Diagnostics.Stopwatch.GetTimestamp();
            return result;
        };
        var id = await rig.RunAsync();
        Asked(rig, id);
        var readAt = rig.Executions.Recorded(rig.SessionId, id, 0)!.ReadAt;
        Assert.True(sent > 0 && (holdsNone ? readAt <= sent : readAt >= came), $"{readAt} of {sent} to {came}");
        Assert.True(new Querithm.Providers.MySql.TiDbProvider().Traits.ReadsHoldNoTable);
        Assert.False(new Querithm.Providers.MySql.MySqlProvider().Traits.ReadsHoldNoTable);
    }

    /// <summary>
    /// Third review of 2026-12-26: without its metadata lock TiDB shows an open transaction the table from before another tab's rename (measured on
    /// 8.5.8). With autocommit off every statement is in one, and what is read after a COMMIT is the new table's.
    /// </summary>
    [Theory]
    [InlineData("BEGIN\nGO\nSELECT 1", "COMMIT", true)]
    [InlineData("BEGIN\nGO\nSELECT 1", "COMMIT", false)]
    [InlineData("SET autocommit = 0\nGO\nSELECT 1", "COMMIT", true)]
    [InlineData("SET autocommit = 0\nGO\nSELECT 1", "COMMIT", false)]
    [InlineData("SELECT 1", "", true)] // no transaction: the rows are the new table's
    public async Task Rows_of_an_older_transaction_are_not_edited_as_the_table_another_tab_made_since(string before, string commit, bool keeps)
    {
        var (rig, other) = TwoTabs("mysql");
        await using var _ = rig;
        rig.Provider.Traits = rig.Provider.Traits with { TransactionsKeepOldTables = keeps };
        var (handle, off) = (rig.Provider.Handler, false);
        rig.Provider.Handler = (cmd, ct) =>
        {
            if (cmd.CommandText.Contains("autocommit = 0")) off = true;
            if (cmd.CommandText.Trim() == "BEGIN" || off && (cmd.CommandText == "SELECT 1" || cmd.CommandText.Contains("FROM app.t"))) cmd.Fake.TxDepth = 1; // not the question for the state
            if (cmd.CommandText.Trim() == "COMMIT") cmd.Fake.TxDepth = 0;
            return handle(cmd, ct);
        };
        await rig.RunAsync(before);
        await rig.RunAsync("RENAME TABLE app.t TO app.t_old, app.t_new TO app.t", other);
        var id = await rig.RunAsync();
        var open = commit.Length > 0;
        Assert.Equal(open ? TxState.Open : TxState.None, rig.Sessions.Get(rig.SessionId).TxState);
        for (var i = 0; i < 2; i++)
        {
            var refused = Record.Exception(() => Asked(rig, id));
            Assert.Equal(open && keeps, refused is Querithm.Core.QuerithmException { Code: "schemaChanged" });
            if (refused != null) Assert.EndsWith(i == 0 ? "Commit or roll back, then run the query again." : "Run the query again.", refused.Message);
            if (open && i == 0) await rig.RunAsync(commit);
        }
        Asked(rig, await rig.RunAsync());
        Asked(rig, await rig.RunAsync($"COMMIT\nGO\nSELECT id, v FROM app.t"));
        Assert.All(new IDbProvider[] { new Querithm.Providers.MySql.TiDbProvider(), new Querithm.Providers.Sqlite.SqliteProvider(), new Querithm.Providers.DuckDb.DuckDbProvider() }, p => Assert.True(p.Traits.TransactionsKeepOldTables));
        Assert.False(new Querithm.Providers.MySql.MySqlProvider().Traits.TransactionsKeepOldTables); // measured: it reads the new table, and so does MariaDB
    }

    /// <summary>
    /// Third review of 2026-12-26: while the window takes no rows of a batch's first result, the server has long read a small one behind it. What
    /// was replaced since the first one came counts for a verdict decided after the run, unless the run made tables itself.
    /// </summary>
    [Theory]
    [InlineData("SELECT id, v FROM app.t; SELECT id, v FROM app.t", true)]
    [InlineData("SELECT id, v FROM app.t; CREATE TABLE x (id INT); SELECT id, v FROM app.t", false)]
    public async Task A_later_result_of_a_batch_is_as_old_as_its_first(string batch, bool first)
    {
        await using var rig = new Rig("mssql");
        var reader = new Querithm.Providers.SqlServer.SqlServerProvider();
        rig.Provider.Moved = (sql, after) => reader.MovesTables(sql, after, null);
        var table = FakeResult.Table([("id", typeof(int)), ("v", typeof(int))], [1, 10]);
        rig.Provider.Handler = (_, _) => Task.FromResult(new FakeResult([table, table]));
        var id = await rig.RunAsync(batch);
        for (var i = 0; i < 2; i++) Assert.True((await rig.FinalAsync(id, i)).Editable);
        var (one, two) = (rig.Executions.Recorded(rig.SessionId, id, 0)!, rig.Executions.Recorded(rig.SessionId, id, 1)!);
        Assert.True(one.Late && two.Late);
        Assert.Equal(first, one.ReadAt == two.ReadAt);
        Assert.True(two.ReadAt >= one.ReadAt && two.ReadAtMs >= one.ReadAtMs);
    }

    /// <summary>A stopwatch stands still while a computer with Linux or macOS sleeps, and the table is as old as the server's clock says.</summary>
    [Fact]
    public async Task How_long_ago_the_rows_were_read_counts_the_time_the_computer_slept()
    {
        var (rig, _) = TwoTabs("mysql");
        await using var __ = rig;
        var id = await rig.RunAsync();
        Assert.InRange(Asked(rig, id).ReadAgo!.Value, TimeSpan.Zero, TimeSpan.FromMinutes(5));
        Assert.InRange(Asked(rig, id, r => r with { ReadAtMs = r.ReadAtMs - 3_600_000 }).ReadAgo!.Value, TimeSpan.FromHours(1), TimeSpan.FromHours(2));
        Assert.InRange(Asked(rig, id, r => r with { ReadAtMs = r.ReadAtMs + 3_600_000 }).ReadAgo!.Value, TimeSpan.Zero, TimeSpan.FromMinutes(5)); // the clock was set back
    }

    /// <summary>The window would keep the verdict of a run it closed (its tab was closed, or ran again) until fifty others came.</summary>
    [Theory, MemberData(nameof(AllEngines))]
    public async Task A_run_closed_while_the_metadata_is_read_again_is_told_no_verdict(string engine)
    {
        await using var rig = new Rig(engine);
        var (reading, go) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        var read = rig.OnRefresh;
        rig.OnRefresh = async ct =>
        {
            var second = !reading.TrySetResult();
            await go.Task;
            if (second) await Task.Delay(100, ct); // its verdict comes after the other's would have
            return await read(ct);
        };
        var closed = await rig.RunAsync();
        await reading.Task.WaitAsync(TestTime.Of(TimeSpan.FromSeconds(10)));
        var open = await rig.RunAsync("SELECT id, v FROM app.t WHERE 1 = 1");
        rig.Executions.Close(closed);
        go.SetResult();
        Assert.True((await rig.FinalAsync(open)).Editable);
        Assert.DoesNotContain(rig.Notifier.Of<QueryResultEditEvent>(), e => e.ExecutionId == closed);
    }

    [Theory, MemberData(nameof(AllEngines))]
    public async Task A_finished_run_lets_go_of_its_text_and_rechecks_but_keeps_what_edits_and_cells_read(string engine)
    {
        // Memory audit 2026-11-27 H8: a finished execution stays open until its tab closes (12 h at most), and kept the
        // whole script, its parameters and the edit rechecks (each with the batch text and the reader's column schema).
        await using var rig = new Rig(engine, rows: [[1, 10], [2, 20]]);
        var sql = "SELECT id, v FROM app.t -- " + new string('x', 10_000);
        var id = rig.Executions.Execute(new QueryExecuteParams { SessionId = rig.SessionId, Sql = sql }).ExecutionId!;
        Assert.Null((await rig.Notifier.WaitDone(id)).Error);
        Assert.True((await rig.FinalAsync(id)).Editable); // the recheck still ran on what it was handed
        var exec = rig.Executions.Find(id)!;
        Assert.True(SpinWait.SpinUntil(() => exec.Sql.Length == 0, TestTime.Of(TimeSpan.FromSeconds(5))));
        Assert.Null(exec.Rechecks);
        // Parameters go too (the fake engine takes none, so on a run of its own).
        var withParams = new Execution(Ulid.New(), null, sql, new ExecuteOptions { Parameters = [new QueryParameter { Name = "p", Value = "v" }], MaxRows = 7 });
        withParams.ReleaseRunState();
        Assert.Equal((null, 7, ""), (withParams.Options.Parameters, withParams.Options.MaxRows, withParams.Sql));
        // What later calls read is still there: the recorded result for grid edits, the cell store for query.cell.
        Assert.True(rig.Recorded(id).Editable);
        Assert.Equal([new ColumnOrigin(1, "id"), new ColumnOrigin(1, "v")], rig.Executions.Recorded(rig.SessionId, id, 0)!.Origins);
        Assert.True(rig.Executions.Cell(new CellParams { ExecutionId = id, ResultIndex = 0, Row = 0, Col = 0 }).Unavailable);
        Assert.Contains(rig.Notifier.Of<QueryDoneEvent>(), e => e.ExecutionId == id);
    }

    [Theory, MemberData(nameof(AllEngines))]
    public async Task A_check_that_throws_says_so_instead_of_leaving_no_verdict(string engine)
    {
        await using var rig = new Rig(engine, rows: [[1, 10]]);
        rig.Executions.Editability = (_, _, _, _) => throw new InvalidOperationException("analyzer bug");
        var id = await rig.RunAsync();
        var first = rig.First(id);
        Assert.Equal((false, false), (first.Editable, first.Rechecking));
        Assert.Equal("Read-only: Querithm could not check whether these rows can be edited — run the query again", first.Reason);
    }

    // ------------------------------------------------------------------------------- whose result set it is (third review)

    static FakeResult Rows(int sets) => new([.. Enumerable.Range(0, sets).Select(i => FakeResult.Table([("id", typeof(int)), ("v", typeof(int))], [1, i]))]);

    /// <summary>A rig whose table is known, so that every result set traces to it.</summary>
    static Rig Known(Func<string, int, BatchResults?> sets)
    {
        var rig = new Rig("mssql", rows: [[1, 10]]);
        rig.Schema.Current = Snap(Other, TableT("mssql"));
        rig.Provider.Sets = sets;
        return rig;
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, false)] // a trigger's rows came first: the first set is not the SELECT's
    public async Task A_set_an_earlier_statement_may_have_added_to_waits_for_the_batchs_count(int returned, bool editable)
    {
        await using var rig = Known((_, _) => new BatchResults(1, Firm: false));
        rig.Provider.Handler = (_, _) => Task.FromResult(Rows(returned));
        var id = await rig.RunAsync("UPDATE app.t SET v = 1; SELECT id, v FROM app.t");
        Assert.Equal((false, true), (rig.First(id).Editable, rig.First(id).Rechecking));
        var final = await rig.FinalAsync(id);
        Assert.Equal((editable, false), (final.Editable, final.Rechecking));
        if (!editable) Assert.StartsWith("Read-only: the batch did not return one result set for each of its statements", final.Reason);
        // Apply resolves the same verdict, and the metadata was not read again for it.
        Assert.Equal(editable, rig.Recorded(id).Editable);
        Assert.Equal(editable, rig.Executions.Recorded(rig.SessionId, id, 0)!.Origins != null);
        Assert.Equal(0, rig.Refreshes);
        Assert.Single(rig.Notifier.Of<QueryResultEditEvent>(), e => e.ExecutionId == id && e.ResultIndex == 0);
    }

    [Fact]
    public async Task After_a_statement_that_failed_no_later_set_of_the_batch_is_taken_for_its_statement()
    {
        await using var rig = Known((_, _) => new BatchResults(2, Firm: true));
        rig.Provider.Handler = (_, _) => { rig.Provider.Emit!(new ProviderMessage(Severity.Error, "denied")); return Task.FromResult(Rows(1)); };
        var run = rig.Executions.Execute(new QueryExecuteParams { SessionId = rig.SessionId, Sql = "SELECT * FROM app.other; SELECT id, v FROM app.t" }).ExecutionId!;
        await rig.Notifier.WaitDone(run);
        Assert.Equal((false, false), (rig.First(run).Editable, rig.First(run).Rechecking));
        Assert.StartsWith("Read-only: a statement before it in the same batch failed", rig.First(run).Reason);
        // One statement: whatever it reported, the rows are its own.
        rig.Provider.Sets = (_, _) => new BatchResults(1, Firm: true);
        run = rig.Executions.Execute(new QueryExecuteParams { SessionId = rig.SessionId, Sql = "SELECT id, v FROM app.t" }).ExecutionId!;
        await rig.Notifier.WaitDone(run);
        Assert.True(rig.First(run).Editable, rig.First(run).Reason);
    }

    [Fact]
    public async Task A_batch_that_cannot_be_counted_gives_nothing_after_a_statement_that_may_return_rows_of_its_own()
    {
        await using var rig = Known((_, _) => new BatchResults(null, Firm: false));
        var id = await rig.RunAsync();
        Assert.Equal((false, false), (rig.First(id).Editable, rig.First(id).Rechecking));
        Assert.StartsWith("Read-only: an earlier statement of the batch may have returned rows of its own", rig.First(id).Reason);
    }

    /// <summary>
    /// Last review: a set nothing in the text speaks of (SET STATISTICS PROFILE, on since an earlier run) stands between the
    /// statements' own, and a later one was taken for the statement whose turn it was.
    /// </summary>
    [Fact]
    public async Task After_a_set_that_is_not_its_statements_no_later_set_of_the_batch_is_taken_for_one()
    {
        await using var rig = Known((_, _) => new BatchResults(3, Firm: true));
        rig.Provider.Handler = (_, _) => Task.FromResult(Rows(3));
        var known = rig.Provider.Origins!;
        rig.Provider.Origins = (sql, set, snap) => set == 1 ? new TracedOrigins(null, "other columns") { AnotherSet = true } : known(sql, set, snap);
        var id = await rig.RunAsync();
        Assert.True(rig.First(id, 0).Editable, rig.First(id, 0).Reason);
        Assert.False(rig.First(id, 1).Editable);
        Assert.StartsWith("Read-only: an earlier result of the batch did not have the columns of its statement", rig.First(id, 2).Reason);
        rig.Provider.Origins = known;
        id = await rig.RunAsync();
        Assert.True(rig.First(id, 2).Editable, rig.First(id, 2).Reason);
    }

    // ------------------------------------------------------------------------------- what names mean (third to fifth review)

    static Rig Marked()
    {
        var rig = Known((_, _) => null);
        rig.Provider.Changes = sql => sql.TrimStart().StartsWith("USE", StringComparison.Ordinal);
        rig.Provider.Names = _ => Task.FromResult<string?>("here");
        return rig;
    }

    const string Two = "SELECT id, v FROM app.t\nGO\nSELECT id, v FROM app.t";

    /// <summary>Between two statements of the user's the question answered @@ROWCOUNT, and as a deadlock victim it ended their transaction.</summary>
    [Fact]
    public async Task What_names_mean_is_asked_once_before_the_runs_first_statement_and_only_where_a_run_may_have_changed_it()
    {
        await using var rig = Marked();
        var order = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var handle = rig.Provider.Handler;
        rig.Provider.Handler = (cmd, ct) => { order.Enqueue(cmd.CommandText.Trim()); return handle(cmd, ct); };
        rig.Provider.Asking = _ => { order.Enqueue("asked"); return Task.CompletedTask; };
        await rig.RunAsync();
        Assert.Empty(rig.Provider.Asked);
        await rig.RunAsync("USE x");
        order.Clear();
        var id = await rig.RunAsync(Two);
        Assert.Equal(["SELECT id, v FROM app.t|SELECT id, v FROM app.t"], rig.Provider.Asked);
        Assert.Equal("asked", order.First(o => o == "asked" || o.StartsWith("SELECT id", StringComparison.Ordinal)));
        Assert.Equal("here", rig.Provider.Scopes.Last());
        Assert.True(rig.First(id, 1).Editable, rig.First(id, 1).Reason);
    }

    [Fact]
    public async Task Nothing_is_asked_inside_the_users_transaction_and_its_results_say_so()
    {
        await using var rig = Marked();
        await rig.RunAsync("USE x");
        await rig.Sessions.TxAsync(rig.SessionId, "begin", default);
        var id = await rig.RunAsync(Two);
        Assert.Empty(rig.Provider.Asked);
        Assert.Contains("commit or roll back, then run the SELECT again", rig.First(id).Reason);
        Assert.False(rig.First(id, 1).Editable);
        // A result that is read-only for a reason of its own keeps it.
        rig.Provider.EditRefusal = (_, _) => "it combines several queries";
        Assert.Equal("Read-only: it combines several queries", rig.First(await rig.RunAsync()).Reason);
        rig.Provider.EditRefusal = null;
        await rig.Sessions.TxAsync(rig.SessionId, "rollback", default);
        id = await rig.RunAsync();
        Assert.Single(rig.Provider.Asked);
        Assert.True(rig.First(id).Editable, rig.First(id).Reason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task After_a_statement_that_changes_names_no_result_of_the_run_is_edited(bool markedBefore)
    {
        await using var rig = Marked();
        if (markedBefore) await rig.RunAsync("USE x");
        var id = await rig.RunAsync("SELECT id, v FROM app.t\nGO\nUSE x\nGO\nSELECT id, v FROM app.t");
        Assert.True(rig.First(id, 0).Editable, rig.First(id, 0).Reason);
        Assert.StartsWith("Read-only: an earlier statement of this run may have changed which table its name means", rig.First(id, 2).Reason);
        // Asked of what stands before that statement alone.
        Assert.Equal(markedBefore ? ["SELECT id, v FROM app.t|USE x"] : [], rig.Provider.Asked);
        // Metadata read again after the run does not change it.
        rig.Schema.Current = Snap(Other);
        id = await rig.RunAsync("USE x\nGO\nSELECT id, v FROM app.t");
        Assert.False((await rig.FinalAsync(id, 1)).Editable);
    }

    [Fact]
    public async Task A_question_that_fails_costs_the_edit_alone_and_what_the_server_said_is_shown()
    {
        await using var rig = Marked();
        await rig.RunAsync("USE x");
        rig.Provider.Names = _ => throw new InvalidOperationException("chosen as the deadlock victim");
        var id = await rig.RunAsync();
        Assert.Contains("the server could not say which tables", rig.First(id).Reason);
        Assert.Contains(rig.Notifier.Of<ServerMessage>(), m => m.ExecutionId == id && m.Severity == Severity.Warning && m.Message.EndsWith("chosen as the deadlock victim", StringComparison.Ordinal));
        foreach (var (answer, reason) in new[] { (IDbProvider.NamesUnknown, "the server did not say which tables"), (IDbProvider.NamesNotAsked, "would open a transaction"), (IDbProvider.NamesTooMany, "names more tables than Querithm asks") })
        {
            rig.Provider.Names = _ => Task.FromResult<string?>(answer);
            id = await rig.RunAsync();
            Assert.Contains(reason, rig.First(id).Reason);
            Assert.DoesNotContain(rig.Notifier.Of<ServerMessage>(), m => m.ExecutionId == id);
            Assert.Null(rig.Provider.Scopes.Last()); // no provider takes it for a name
        }
    }

    /// <summary>A renamed table is so on every connection, and a connection keeps its temporary tables for the next tab that gets it.</summary>
    [Fact]
    public async Task The_question_follows_both_the_tab_to_another_connection_and_the_connection_to_another_tab()
    {
        await using var rig = Marked();
        var profile = rig.Sessions.Get(rig.SessionId).Profile.Id;
        var second = rig.Sessions.Open(new SessionOpenParams { ProfileId = profile, Secret = "x" }).SessionId;
        await rig.RunAsync("USE x");
        Assert.Single(rig.Provider.Opened);

        // The other tab gets the connection, and keeps it busy while the first one runs on a new one.
        var on = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handle = rig.Provider.Handler;
        rig.Provider.Handler = async (cmd, ct) =>
        {
            if (cmd.CommandText.Contains("hold", StringComparison.Ordinal)) { on.TrySetResult(); await release.Task.WaitAsync(ct); }
            return await handle(cmd, ct);
        };
        var held = rig.Executions.Execute(new QueryExecuteParams { SessionId = second, Sql = "SELECT id, v FROM app.t /* hold */" }).ExecutionId!;
        await on.Task.WaitAsync(TestTime.Of(TimeSpan.FromSeconds(10)));
        Assert.Equal(["SELECT id, v FROM app.t /* hold */"], rig.Provider.Asked);
        await rig.RunAsync();
        Assert.Equal(2, rig.Provider.Opened.Count);
        Assert.Equal(2, rig.Provider.Asked.Count);
        release.SetResult();
        await rig.Notifier.WaitDone(held);
    }

    [Fact]
    public async Task A_run_that_moved_to_another_database_is_not_read_by_what_was_said_of_the_first()
    {
        await using var rig = Marked();
        await rig.RunAsync("USE x");
        rig.Provider.Changes = _ => false; // the driver follows USE itself (SQL Server, MySQL)
        var handle = rig.Provider.Handler;
        rig.Provider.Handler = (cmd, ct) => { if (cmd.CommandText.Contains("MOVE", StringComparison.Ordinal)) cmd.Fake.ChangeDatabase("elsewhere"); return handle(cmd, ct); };
        var id = await rig.RunAsync("SELECT id, v FROM app.t /* MOVE */\nGO\nSELECT id, v FROM app.t");
        Assert.True(rig.First(id, 0).Editable, rig.First(id, 0).Reason);
        Assert.False(rig.First(id, 1).Editable);
    }

    /// <summary>The driver reads the warnings itself while somebody listens (MySqlConnector), and a statement after it reads another row count.</summary>
    [Fact]
    public async Task Nobody_reads_the_warnings_of_a_statement_before_one_that_reads_its_row_count()
    {
        await using var rig = Known((_, _) => null);
        var read = new List<string>();
        var heard = new List<(string Sql, bool Listening)>();
        rig.Provider.AfterBatchText = sql => { read.Add(sql); return []; };
        var handle = rig.Provider.Handler;
        rig.Provider.Handler = (cmd, ct) => { heard.Add((cmd.CommandText.Trim(), rig.Provider.Emit != null)); return cmd.CommandText.Contains("boom", StringComparison.Ordinal) ? throw new InvalidOperationException("boom") : handle(cmd, ct); };
        await rig.RunAsync("UPDATE app.t SET v = 1\nGO\nINSERT INTO app.t VALUES (ROW_COUNT())\nGO\nUPDATE app.t SET v = 2");
        Assert.Equal(["INSERT INTO app.t VALUES (ROW_COUNT())", "UPDATE app.t SET v = 2"], read.Select(s => s.Trim()));
        Assert.Equal([("UPDATE app.t SET v = 1", false), ("INSERT INTO app.t VALUES (ROW_COUNT())", true), ("UPDATE app.t SET v = 2", true)], heard.Where(h => h.Sql.Contains("app.t", StringComparison.Ordinal)));
        // One that fails is listened to again after it.
        heard.Clear();
        var run = rig.Executions.Execute(new QueryExecuteParams { SessionId = rig.SessionId, Sql = "boom\nGO\nSELECT ROW_COUNT()" }).ExecutionId!;
        await rig.Notifier.WaitDone(run);
        Assert.Equal([("boom", false), ("SELECT ROW_COUNT()", true)], heard.Where(h => h.Sql is "boom" or "SELECT ROW_COUNT()"));
    }

    /// <summary>What would have been asked after such a statement is asked after the one that read its count, or at the run's end.</summary>
    [Fact]
    public async Task What_was_not_asked_after_a_statement_is_asked_once_its_row_count_was_read()
    {
        await using var rig = Known((_, _) => null);
        var sent = new List<string>();
        var handle = rig.Provider.Handler;
        rig.Provider.Handler = (cmd, ct) =>
        {
            sent.Add($"{cmd.CommandText.Trim()} after {rig.Provider.Unasked.Count}");
            return cmd.CommandText.Contains("boom", StringComparison.Ordinal) ? throw new InvalidOperationException("boom") : handle(cmd, ct);
        };
        await rig.RunAsync("USE a\nGO\nSELECT ROW_COUNT()\nGO\nSELECT 3\nGO\nSELECT 4");
        Assert.Equal(["USE a"], rig.Provider.Unasked);
        Assert.Contains("SELECT ROW_COUNT() after 0", sent);
        Assert.Contains("SELECT 3 after 1", sent);
        // The statement that reads the count fails: asked before the tab's state is read.
        await rig.Notifier.WaitDone(rig.Executions.Execute(new QueryExecuteParams { SessionId = rig.SessionId, Sql = "USE b\nGO\nboom ROW_COUNT()" }).ExecutionId!);
        Assert.Equal(["USE a", "USE b"], rig.Provider.Unasked);
    }

    [Fact]
    public async Task A_run_that_opens_by_reading_the_count_of_the_run_before_says_that_it_cannot()
    {
        await using var rig = Known((_, _) => null);
        rig.Provider.Earlier = sql => sql.Contains("@@ROWCOUNT", StringComparison.Ordinal) ? "@@ROWCOUNT" : null;
        var id = await rig.RunAsync("IF @@ROWCOUNT = 0 INSERT INTO app.t VALUES (1)");
        var said = Assert.Single(rig.Notifier.Of<ServerMessage>(), m => m.ExecutionId == id && m.Message == ExecutionService.EarlierRunText("@@ROWCOUNT"));
        Assert.Equal((Severity.Warning, 0), (said.Severity, said.BatchIndex));
        id = await rig.RunAsync("UPDATE app.t SET v = 1\nGO\nIF @@ROWCOUNT = 0 INSERT INTO app.t VALUES (1)");
        Assert.DoesNotContain(rig.Notifier.Of<ServerMessage>(), m => m.ExecutionId == id && m.Message.Contains("previous run", StringComparison.Ordinal));
    }
}
