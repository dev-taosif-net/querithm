using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core;
using Querithm.Core.Execution;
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
            var profiles = new ProfileStore(store);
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

        public async Task<string> RunAsync(string sql = "SELECT id, v FROM app.t")
        {
            var id = Executions.Execute(new QueryExecuteParams { SessionId = SessionId, Sql = sql }).ExecutionId!;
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
}
