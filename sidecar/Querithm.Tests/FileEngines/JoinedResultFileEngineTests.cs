using DuckDB.NET.Data;
using Microsoft.Data.Sqlite;
using System.Data.Common;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Tests.Fakes;

namespace Querithm.Tests.FileEngines;

/// <summary>
/// Completion Phase 2 slice 1c, end to end on real SQLite and DuckDB files: a joined result whose table columns are one
/// table's is editable and Apply changes exactly the row shown, a self-join too when one alias gives the columns; what a
/// key could name wrongly stays read-only.
/// </summary>
public sealed class JoinedResultFileEngineTests
{
    static GridValue V(string? text) => text == null ? new GridValue { IsNull = true } : new GridValue { Text = text };

    // ann (2) works for boss (1), bob (3) for ann; dept 7 is led by bob.
    const string Setup = """
        CREATE TABLE emp (id INTEGER PRIMARY KEY, name VARCHAR(20) NOT NULL, mgr INTEGER);
        INSERT INTO emp VALUES (1, 'boss', NULL), (2, 'ann', 1), (3, 'bob', 2);
        CREATE TABLE dept (id INTEGER PRIMARY KEY, title VARCHAR(20), head INTEGER);
        INSERT INTO dept VALUES (7, 'lab', 3), (8, 'attic', 99);
        CREATE VIEW next_names AS SELECT a.id, b.name FROM emp a JOIN emp b ON b.id = a.id + 1;
        """;

    sealed class Tab(IAsyncDisposable host, Func<string, Task<(QueryDoneEvent Done, string Id)>> run, CapturingNotifier notifier,
        Func<GridPatchParams, Task<GridApplyResult>> apply, Func<string, object?> scalar, Func<Task> readMetadata, string sid, Func<DbConnection> connect, Func<SessionRef, Task<SessionState>> rollback, Func<SessionRef, Task<SessionState>> begin) : IAsyncDisposable
    {
        /// <summary>The Rollback button.</summary>
        public Task Rollback() => rollback(new SessionRef { SessionId = sid });
        /// <summary>The Begin button.</summary>
        public Task Begin() => begin(new SessionRef { SessionId = sid });

        /// <summary>Reads the metadata again and waits for it: a read that began before is not taken for it.</summary>
        public Task ReadMetadata() => readMetadata();

        /// <summary>
        /// The run's final edit verdict: after a CREATE the first one may say "checking", until the metadata was read again.
        /// With <paramref name="first"/>, the one that came with the rows.
        /// </summary>
        public async Task<(string Id, ResultEditInfo Edit)> Run(string sql, bool first = false)
        {
            var (done, id) = await run(sql);
            Assert.Null(done.Error);
            var edit = notifier.Of<QueryResultSetEvent>().Single(e => e.ExecutionId == id).Edit!;
            if (!first && edit.Rechecking) edit = await notifier.WaitEdit(id);
            return (id, edit);
        }

        public async Task Do(string sql) => Assert.Null((await run(sql)).Done.Error);

        public Task<GridApplyResult> Update(string execution, int row, string? key, string column, string from, string to) => apply(new GridPatchParams
        {
            SessionId = sid, ExecutionId = execution,
            Updates = [new GridRowUpdate { RowIndex = row, Key = [V(key)], Changes = new() { [column] = V(to) }, Original = new() { [column] = V(from) } }],
        });

        /// <summary>emp as "1:boss,2:ann,3:bob".</summary>
        public string Employees() => scalar("SELECT group_concat(id || ':' || name, ',') FROM (SELECT * FROM emp ORDER BY id) e") as string ?? "";
        public object? Scalar(string sql) => scalar(sql);
        /// <summary>Another program's statements on the file (DuckDB: another tab's), which this tab's metadata does not have.</summary>
        public void Execute(params string[] statements)
        {
            using var c = connect();
            c.Open();
            foreach (var sql in statements)
            {
                using var cmd = c.CreateCommand();
                cmd.CommandText = sql;
                cmd.ExecuteNonQuery();
            }
        }

        /// <summary>Opens another tab on the file; what it returns runs a script there.</summary>
        public required Func<Task<Func<string, Task>>> OpenAnother { get; init; }

        /// <summary>The run whose rows came last, which may still go on.</summary>
        public string Showing => notifier.Of<QueryResultSetEvent>().Last().ExecutionId;

        /// <summary>The first edit verdict of the run's first result set, and the last one, once no metadata is read for it any more.</summary>
        public async Task<(string Id, ResultEditInfo First, ResultEditInfo Last)> Verdicts(string sql, bool fails = false)
        {
            var (done, id) = await run(sql);
            Assert.True(fails == (done.Error != null), done.Error?.Message ?? "the run was to fail");
            await notifier.SettledAsync(id);
            var first = notifier.Of<QueryResultSetEvent>().First(e => e.ExecutionId == id).Edit!;
            return (id, first, notifier.Of<QueryResultEditEvent>().LastOrDefault(e => e.ExecutionId == id && e.ResultIndex == 0)?.Edit ?? first);
        }
        public ValueTask DisposeAsync() => host.DisposeAsync();
    }

    /// <param name="before">Called before each call of the engine's provider with the method's name (DuckDB): a test acts at an exact point of a run.</param>
    static async Task<Tab> Open(string engine, Action<string, object?[]>? before = null)
    {
        if (engine == "sqlite")
        {
            var h = new SqliteHost();
            var path = h.NewDatabase(setup: Setup);
            var (p, sid) = await h.OpenFileAsync(path, FileAccessMode.ReadWrite);
            async Task ReadMetadata()
            {
                await h.Rpc.MetaRefresh(new RefreshParams { ProfileId = p.Id, Database = "main", SessionId = sid, Full = true });
                await h.Services.Metadata.WaitAsync(p.Id, "main", sid).WaitAsync(TestTime.Of(TimeSpan.FromSeconds(10)));
            }
            await ReadMetadata();
            return new Tab(h, async sql => { var r = await h.RunAsync(sid, sql); return (r.Item1, r.Item3); },
                h.Notifier, x => h.Rpc.DataApplyPatch(x),
                sql =>
                {
                    using var c = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
                    c.Open();
                    using var cmd = c.CreateCommand();
                    cmd.CommandText = sql;
                    return cmd.ExecuteScalar();
                }, ReadMetadata, sid, () => new SqliteConnection($"Data Source={path};Pooling=False"), h.Rpc.TxRollback, h.Rpc.TxBegin)
            {
                OpenAnother = async () =>
                {
                    var other = (await h.Rpc.SessionOpen(new SessionOpenParams { ProfileId = p.Id, FileGrant = SqliteHost.Grant(path, FileAccessMode.ReadWrite) })).SessionId;
                    return async sql => Assert.Null((await h.RunAsync(other, sql)).Done.Error);
                },
            };
        }
        else
        {
            var h = new DuckDbHost(before == null ? null : p => ProviderProbe.Over(p, before));
            var path = h.NewDatabase("staff.duckdb", Setup);
            var (p, sid) = await h.OpenFileAsync(path, FileAccessMode.ReadWrite);
            async Task ReadMetadata()
            {
                await h.Rpc.MetaRefresh(new RefreshParams { ProfileId = p.Id, Database = "staff", SessionId = sid, Full = true });
                await h.Services.Metadata.WaitAsync(p.Id, "staff", sid).WaitAsync(TestTime.Of(TimeSpan.FromSeconds(10)));
            }
            await ReadMetadata();
            return new Tab(h, async sql => { var r = await h.RunAsync(sid, sql); return (r.Item1, r.Item3); },
                h.Notifier, x => h.Rpc.DataApplyPatch(x),
                sql =>
                {
                    using var c = new DuckDBConnection($"Data Source={path}");
                    c.Open();
                    using var cmd = c.CreateCommand();
                    cmd.CommandText = sql;
                    return cmd.ExecuteScalar();
                }, ReadMetadata, sid, () => new DuckDBConnection($"Data Source={path}"), h.Rpc.TxRollback, h.Rpc.TxBegin)
            {
                OpenAnother = async () =>
                {
                    var other = (await h.Rpc.SessionOpen(new SessionOpenParams { ProfileId = p.Id, FileGrant = DuckDbHost.Grant(path, FileAccessMode.ReadWrite) })).SessionId;
                    return async sql => Assert.Null((await h.RunAsync(other, sql)).Done.Error);
                },
            };
        }
    }

    public static TheoryData<string> Engines => new() { "sqlite", "duckdb" };

    [Theory, MemberData(nameof(Engines))]
    public async Task A_joined_result_of_one_tables_columns_is_editable_and_apply_writes_the_row_shown(string engine)
    {
        await using var tab = await Open(engine);
        foreach (var sql in new[]
        {
            "SELECT e.id, e.name, upper(d.title) AS dept FROM emp e JOIN dept d ON d.head = e.id",
            "SELECT e.id, e.name FROM emp e, dept d WHERE d.head = e.id",
            "WITH led AS (SELECT head FROM dept) SELECT e.id, e.name FROM emp e JOIN led ON led.head = e.id",
        })
        {
            var (id, edit) = await tab.Run(sql);
            Assert.True(edit.Editable, $"{sql}: {edit.Reason}");
            Assert.Equal(["id"], edit.KeyColumns);
            var r = await tab.Update(id, 0, "3", "name", "bob", "rob");
            Assert.True(r.Ok, r.Error);
            Assert.Equal("1:boss,2:ann,3:rob", tab.Employees());
            Assert.Equal("lab", tab.Scalar("SELECT title FROM dept WHERE id = 7")); // dept untouched
            Assert.True((await tab.Update((await tab.Run("SELECT id, name FROM emp WHERE id = 3")).Id, 0, "3", "name", "rob", "bob")).Ok);
        }
        // Columns of two tables: whose row an edit changes would be a guess.
        var (_, two) = await tab.Run("SELECT e.id, e.name, d.title FROM emp e JOIN dept d ON d.head = e.id");
        Assert.Equal("Read-only: query reads more than one table (main.dept, main.emp)", two.Reason);
    }

    [Theory, MemberData(nameof(Engines))]
    public async Task A_self_join_shown_by_one_alias_is_editable_and_changes_only_that_aliases_row(string engine)
    {
        await using var tab = await Open(engine);
        // Row by row: ann's manager is boss, bob's is ann. m is the row shown, e only picks it.
        var (id, edit) = await tab.Run("SELECT m.id, m.name FROM emp e JOIN emp m ON m.id = e.mgr ORDER BY m.id");
        Assert.True(edit.Editable, edit.Reason);
        var r = await tab.Update(id, 1, "2", "name", "ann", "anna");
        Assert.True(r.Ok, r.Error);
        Assert.Equal((1, "1:boss,2:anna,3:bob"), (r.AppliedUpdates, tab.Employees()));

        // The other alias's columns, * and an unqualified name keep the refusal, and the sidecar refuses the write.
        foreach (var sql in new[] { "SELECT e.id, m.name FROM emp e JOIN emp m ON m.id = e.mgr ORDER BY e.id", "SELECT * FROM emp e JOIN emp m ON m.id = e.mgr ORDER BY e.id" })
        {
            var (other, refused) = await tab.Run(sql);
            Assert.Equal("Read-only: the same table (emp) appears more than once in the query", refused.Reason);
            await Assert.ThrowsAsync<Querithm.Core.QuerithmException>(() => tab.Update(other, 0, "2", "name", "boss", "x"));
        }
        // An expression over the other alias is locked, beside the row it stands in (PostgreSQL and SQLite name emp.name for it).
        var (beside, locked) = await tab.Run("SELECT e.id, e.name, (m.name) AS boss FROM emp e JOIN emp m ON m.id = e.mgr ORDER BY e.id");
        Assert.True(locked.Editable, locked.Reason);
        Assert.Equal((false, true, null), (locked.Columns[1].Locked, locked.Columns[2].Locked, locked.Columns[2].Column));
        await Assert.ThrowsAsync<Querithm.Core.QuerithmException>(() => tab.Update(beside, 0, "2", "boss", "boss", "x"));
        Assert.Equal("1:boss,2:anna,3:bob", tab.Employees());
    }

    [Theory, MemberData(nameof(Engines))]
    public async Task A_row_an_outer_join_filled_with_nulls_names_no_row(string engine)
    {
        await using var tab = await Open(engine);
        // dept 8's head does not exist: the second row has no employee behind it.
        var (id, edit) = await tab.Run("SELECT e.id, e.name FROM dept d LEFT JOIN emp e ON e.id = d.head ORDER BY d.id");
        Assert.True(edit.Editable, edit.Reason);
        var none = await Assert.ThrowsAsync<Querithm.Core.QuerithmException>(() => tab.Update(id, 1, null, "name", "", "ghost"));
        Assert.Equal("Key column id has no value.", none.Message);
        Assert.Equal("1:boss,2:ann,3:bob", tab.Employees());
        Assert.True((await tab.Update(id, 0, "3", "name", "bob", "rob")).Ok);
        Assert.Equal("1:boss,2:ann,3:rob", tab.Employees());
    }

    [Theory, MemberData(nameof(Engines))]
    public async Task A_view_over_a_self_join_is_never_edited_as_the_table_under_it(string engine)
    {
        // Regression (SQLite): the driver names emp for both columns, so `SELECT * FROM next_names` was editable with row
        // 1's key beside row 2's name, and an edit renamed boss.
        await using var tab = await Open(engine);
        foreach (var sql in new[] { "SELECT * FROM next_names ORDER BY id", "SELECT e.id, v.name FROM emp e JOIN next_names v ON v.id = e.id ORDER BY e.id" })
        {
            var (id, edit) = await tab.Run(sql);
            // e.id is emp's, and the view's name beside it is locked.
            Assert.True(!edit.Editable || edit.Columns[1] is { Locked: true, Column: null }, sql);
            await Assert.ThrowsAsync<Querithm.Core.QuerithmException>(() => tab.Update(id, 0, "1", "name", "ann", "x"));
        }
        if (engine == "sqlite") Assert.Equal("Read-only: main.next_names is a view", (await tab.Run("SELECT * FROM next_names")).Edit.Reason);
        Assert.Equal("1:boss,2:ann,3:bob", tab.Employees());
        // Beside the view, the table's own columns are exact.
        Assert.True((await tab.Run("SELECT e.* FROM emp e JOIN next_names v ON v.id = e.id")).Edit.Editable);
    }

    [Fact]
    public async Task Sqlite_never_edits_a_table_as_the_temporary_one_that_hides_it_nor_through_a_view_it_does_not_know()
    {
        await using var tab = await Open("sqlite");
        // Regression: temp.emp's rows traced to main.emp by the name alone.
        await tab.Do("CREATE TEMP TABLE emp (id INTEGER PRIMARY KEY, name TEXT NOT NULL, mgr INTEGER); INSERT INTO temp.emp VALUES (1, 'shadow', 2)");
        // The first verdict may still be checking. Apply uses the final one after temp.emp is discovered.
        var (id, edit) = await tab.Run("SELECT id, name FROM emp");
        Assert.False(edit.Rechecking);
        if (edit.Editable) Assert.Equal("temp", edit.Schema); // the tab's own metadata may list it: then Apply writes temp.emp
        else await Assert.ThrowsAsync<Querithm.Core.QuerithmException>(() => tab.Update(id, 0, "1", "name", "shadow", "x"));
        var (own, main) = await tab.Run("SELECT id, name FROM main.emp WHERE id = 1");
        Assert.True(main.Editable, main.Reason);
        Assert.Equal("main", main.Schema);
        Assert.True((await tab.Update(own, 0, "1", "name", "boss", "chief")).Ok);
        Assert.Equal("1:chief,2:ann,3:bob", tab.Employees());

        // A view made after the metadata was read: its text is not known, only that the query never names dept.
        await tab.Do("DROP TABLE temp.emp");
        await tab.Do("CREATE VIEW fresh AS SELECT a.id, b.title FROM dept a JOIN dept b ON b.id = a.id + 1");
        Assert.False((await tab.Run("SELECT * FROM fresh")).Edit.Editable);
    }

    [Fact]
    public async Task Duckdb_reads_and_writes_a_bare_name_where_the_session_does()
    {
        await using var tab = await Open("duckdb");
        await tab.Do("CREATE SCHEMA s2; CREATE TABLE s2.emp (id INTEGER PRIMARY KEY, name VARCHAR NOT NULL); INSERT INTO s2.emp VALUES (1, 'second')");
        // Until the metadata has s2's new table, its rows are read-only after USE s2 (CI, 2026-12-25, on the slowest runner; docs/OPEN-ITEMS.md).
        await tab.ReadMetadata();
        // The name in two schemas means the current one (it was refused until 2026-12-16: which one was not known).
        var (id, edit) = await tab.Run("SELECT id, name FROM emp WHERE id = 1");
        Assert.Equal((true, "main", null), (edit.Editable, edit.Schema, edit.Reason));
        Assert.True((await tab.Update(id, 0, "1", "name", "boss", "chief")).Ok);
        await tab.Do("USE s2");
        (id, edit) = await tab.Run("SELECT id, name FROM emp WHERE id = 1");
        Assert.Equal((true, "s2", null), (edit.Editable, edit.Schema, edit.Reason));
        Assert.True((await tab.Update(id, 0, "1", "name", "second", "2nd")).Ok);
        Assert.Equal("1:chief,2:ann,3:bob", tab.Employees());
        Assert.Equal("2nd", tab.Scalar("SELECT name FROM s2.emp"));
        // s2 has no dept, so main's is read — or one made in s2 a moment ago.
        Assert.StartsWith("Read-only: which schema's dept the search path reaches is not known", (await tab.Run("SELECT id, title FROM dept")).Edit.Reason);
        await tab.Do("SET search_path = 's2,main'");
        Assert.StartsWith("Read-only: which schema's emp", (await tab.Run("SELECT id, name FROM emp")).Edit.Reason);
        Assert.True((await tab.Run("SELECT id, title FROM main.dept")).Edit.Editable);
    }

    /// <summary>
    /// Rows of main.emp stay main's when the same run makes an emp in s2 after them, which the metadata read after the run has.
    /// Guards the rule that a name only main has is refused for good: decided again, these rows were editable as s2.emp's.
    /// </summary>
    [Fact]
    public async Task Duckdb_rows_of_main_are_not_edited_as_a_table_the_current_schema_got_after_them()
    {
        await using var tab = await Open("duckdb");
        await tab.Do("CREATE SCHEMA s2; USE s2");
        var (id, edit) = await tab.Run("SELECT id, name FROM emp ORDER BY id; CREATE TABLE s2.emp (id INTEGER PRIMARY KEY, name VARCHAR NOT NULL); INSERT INTO s2.emp SELECT id, name FROM main.emp");
        Assert.False(edit.Editable, edit.Schema);
        Assert.StartsWith("Read-only: which schema's emp the search path reaches is not known", edit.Reason);
        await Assert.ThrowsAsync<Querithm.Core.QuerithmException>(() => tab.Update(id, 0, "1", "name", "boss", "x"));
        Assert.Equal("boss", tab.Scalar("SELECT name FROM s2.emp WHERE id = 1"));
        Assert.Equal("1:boss,2:ann,3:bob", tab.Employees());
    }

    const string MakeOwnEmp = "CREATE TABLE s2.emp (id INTEGER PRIMARY KEY, name VARCHAR NOT NULL)", FillOwnEmp = "INSERT INTO s2.emp SELECT id, name FROM main.emp";

    /// <summary>s2.late, made by another tab: this one's metadata does not have it, so a result that reads it is decided again after the run.</summary>
    static readonly string[] Late = ["CREATE SCHEMA s2", "CREATE TABLE s2.late (id INTEGER PRIMARY KEY, note VARCHAR)", "INSERT INTO s2.late VALUES (1, 'x'), (2, 'y'), (3, 'z')"];

    static async Task ReadOnlyForMain(Tab tab, string id, ResultEditInfo edit, string because)
    {
        Assert.False(edit.Editable, $"{edit.Schema}.{edit.Table}");
        Assert.False(edit.Rechecking);
        Assert.Contains(because, edit.Reason);
        await Assert.ThrowsAsync<Querithm.Core.QuerithmException>(() => tab.Update(id, 0, "1", "name", "boss", "x"));
        Assert.Equal("1:boss,2:ann,3:bob", tab.Employees());
    }

    /// <summary>
    /// Regression (2026-12-25): the verdict is decided again after the run, against metadata that has an emp in s2 by then, and the
    /// rows read from main.emp were editable as s2.emp's.
    /// </summary>
    [Fact]
    public async Task Duckdb_rows_of_main_decided_again_after_the_run_are_not_edited_as_a_table_made_after_them()
    {
        await using var tab = await Open("duckdb");
        tab.Execute(Late);
        await tab.Do("USE s2");
        var (id, first, last) = await tab.Verdicts($"SELECT e.id, e.name FROM emp e JOIN late l ON l.id = e.id ORDER BY e.id; {MakeOwnEmp}; {FillOwnEmp}");
        Assert.True(first.Rechecking, first.Reason); // or it is not the case at hand
        await ReadOnlyForMain(tab, id, last, "which schema's emp the search path reaches is not known");
        Assert.Equal("boss", tab.Scalar("SELECT name FROM s2.emp WHERE id = 1"));
        // What the current schema had when the rows were read is its own, metadata or not.
        (id, first, last) = await tab.Verdicts("SELECT id, note FROM late ORDER BY id");
        Assert.True(last.Editable, last.Reason);
        Assert.Equal(("s2", "late"), (last.Schema, last.Table));
        Assert.True((await tab.Update(id, 0, "1", "note", "x", "first")).Ok);
        Assert.Equal("first", tab.Scalar("SELECT note FROM s2.late WHERE id = 1"));
    }

    /// <summary>
    /// Another tab makes, drops or replaces the current schema's table while the SELECT runs: before it looked its names up
    /// (PrepareCommand is the last call before it is sent) or while it read (ColumnSchema is the first one after it). No timing: DuckDB's
    /// results are whole when the reader is there, so what is done at these points is what a slow SELECT would meet.
    /// </summary>
    [Theory]
    [InlineData("", "ColumnSchema:make")]
    [InlineData("", "PrepareCommand:make")]
    [InlineData("make", "PrepareCommand:drop")]
    [InlineData("make", "PrepareCommand:drop,ColumnSchema:make")]
    [InlineData("make", "PrepareCommand:away,ColumnSchema:back")]
    [InlineData("make", "ColumnSchema:drop")]
    public async Task Duckdb_a_table_another_tab_makes_or_drops_while_the_select_runs_is_never_taken_for_the_one_it_read(string start, string during)
    {
        Tab? tab = null;
        var armed = false;
        void Do(string what)
        {
            if (what == "make") tab!.Execute(MakeOwnEmp, "INSERT INTO s2.emp SELECT id, 'own ' || name FROM main.emp");
            else if (what == "drop") tab!.Execute("DROP TABLE s2.emp");
            else if (what == "away") tab!.Execute("ALTER TABLE s2.emp RENAME TO emp_away");
            else if (what == "back") tab!.Execute("ALTER TABLE s2.emp_away RENAME TO emp");
        }
        await using (tab = await Open("duckdb", (method, args) =>
        {
            if (!armed || method != "PrepareCommand" && method != "ColumnSchema") return;
            foreach (var step in during.Split(',')) if (step.Split(':') is [var at, var what] && at == method) Do(what);
            if (method == "ColumnSchema") armed = false;
        }))
        {
            tab.Execute(Late);
            Do(start);
            await tab.ReadMetadata(); // it has s2.emp where the test starts with one
            tab.Execute("CREATE TABLE s2.later AS SELECT id FROM s2.late"); // and never this one: decided again
            await tab.Do("USE s2");
            foreach (var sql in new[] { "SELECT id, name FROM emp ORDER BY id", "SELECT e.id, e.name FROM emp e JOIN later l ON l.id = e.id ORDER BY e.id" })
            {
                armed = true;
                var (id, _, last) = await tab.Verdicts(sql);
                await ReadOnlyForMain(tab, id, last, "write it with its schema");
                // The next case begins where this one did.
                tab.Execute("DROP TABLE IF EXISTS s2.emp", "DROP TABLE IF EXISTS s2.emp_away");
                Do(start);
            }
            // Nobody else uses the file now: the same SELECT is edited where the current schema has the table.
            if (start == "make")
            {
                await tab.ReadMetadata();
                var (id, edit) = await tab.Run("SELECT id, name FROM emp ORDER BY id");
                Assert.True(edit.Editable, edit.Reason);
                Assert.Equal("s2", edit.Schema);
                Assert.True((await tab.Update(id, 0, "1", "name", "own boss", "chief")).Ok);
                Assert.Equal(("chief", "1:boss,2:ann,3:bob"), (tab.Scalar("SELECT name FROM s2.emp WHERE id = 1"), tab.Employees()));
            }
        }
    }

    /// <summary>The cached metadata still lists s2.emp, which another tab dropped: the rows are main's.</summary>
    [Fact]
    public async Task Duckdb_a_table_the_metadata_still_has_in_the_current_schema_is_not_edited_for_mains_rows()
    {
        await using var tab = await Open("duckdb");
        tab.Execute("CREATE SCHEMA s2", MakeOwnEmp, FillOwnEmp);
        await tab.ReadMetadata();
        tab.Execute("DROP TABLE s2.emp");
        await tab.Do("USE s2");
        var (id, _, last) = await tab.Verdicts("SELECT id, name FROM emp ORDER BY id");
        await ReadOnlyForMain(tab, id, last, "which schema's emp the search path reaches is not known");
    }

    /// <summary>A result written main.t is main's, whatever the current schema has under that name: here a view that cannot be read.</summary>
    [Fact]
    public async Task Duckdb_a_view_of_the_current_schema_that_cannot_be_read_takes_no_edit_from_a_table_written_with_main()
    {
        await using var tab = await Open("duckdb");
        tab.Execute([.. Late, "CREATE TABLE s2.gone (id INTEGER, name VARCHAR)", "CREATE VIEW s2.emp AS SELECT * FROM s2.gone", "DROP TABLE s2.gone"]);
        await tab.Do("USE s2");
        foreach (var sql in new[] { "SELECT id, name FROM main.emp ORDER BY id", "SELECT e.id, e.name FROM main.emp e JOIN late l ON l.id = e.id ORDER BY e.id" })
        {
            var (id, _, last) = await tab.Verdicts(sql);
            Assert.True(last.Editable, $"{sql}: {last.Reason}");
            Assert.Equal("main", last.Schema);
            Assert.True((await tab.Update(id, 0, "1", "name", "boss", "chief")).Ok);
            Assert.Equal("1:chief,2:ann,3:bob", tab.Employees());
            tab.Execute("UPDATE main.emp SET name = 'boss' WHERE id = 1");
        }
    }

    /// <summary>
    /// A later statement of the run gives the table's name to another one. The verdict that came with the rows is taken back, and
    /// one decided again after the run does not name the new table.
    /// </summary>
    [Theory, MemberData(nameof(Engines))]
    public async Task A_table_replaced_later_in_the_same_run_is_not_edited_for_the_rows_of_the_first(string engine)
    {
        const string columns = "(id INTEGER PRIMARY KEY, name VARCHAR(20) NOT NULL)", replaced = "a later statement of this run may have renamed or replaced";
        foreach (var (known, replace) in new[]
        {
            (true, $"ALTER TABLE staff RENAME TO staff_old; CREATE TABLE staff {columns}; INSERT INTO staff SELECT id, name FROM staff_old"),
            (false, $"ALTER TABLE staff RENAME TO staff_old; CREATE TABLE staff {columns}; INSERT INTO staff SELECT id, name FROM staff_old"),
            (true, $"CREATE TABLE staff_new {columns}; INSERT INTO staff_new SELECT id, name FROM staff; DROP TABLE staff; ALTER TABLE staff_new RENAME TO staff"),
            (false, $"DROP TABLE staff; CREATE TABLE staff {columns}; INSERT INTO staff VALUES (1, 'boss')"),
        })
        {
            await using var tab = await Open(engine);
            tab.Execute($"CREATE TABLE staff {columns}", "INSERT INTO staff VALUES (1, 'boss')");
            if (known) await tab.ReadMetadata();
            var (id, first, last) = await tab.Verdicts($"SELECT id, name FROM staff; {replace}");
            Assert.Equal((known, !known), (first.Editable, first.Rechecking));
            Assert.False(last.Editable, replace);
            Assert.Contains(replaced, last.Reason);
            await Assert.ThrowsAsync<Querithm.Core.QuerithmException>(() => tab.Update(id, 0, "1", "name", "boss", "x"));
            Assert.Equal("boss", tab.Scalar("SELECT name FROM staff WHERE id = 1"));
            // Run again on its own, the rows are the new table's.
            Assert.True((await tab.Verdicts("SELECT id, name FROM staff")).Last.Editable);
        }
        // What a later statement does to other tables, and to this one without giving its name away, takes no edit.
        await using var same = await Open(engine);
        foreach (var later in new[] { "CREATE TABLE emp_copy AS SELECT * FROM emp", "CREATE INDEX by_name ON emp (name)", "UPDATE emp SET mgr = 1 WHERE id = 3", "CREATE VIEW emp_names AS SELECT name FROM emp", "DROP TABLE emp_copy" })
            Assert.True((await same.Verdicts($"SELECT id, name FROM emp; {later}")).Last.Editable, later);
    }

    const string StaffColumns = "(id INTEGER PRIMARY KEY, name VARCHAR(20) NOT NULL)";

    /// <summary>A copy of emp's names under the name staff, and the same with another row's data: what the edited row shows is in both.</summary>
    const string MakeStaff = $"CREATE TABLE staff {StaffColumns}; INSERT INTO staff SELECT id, name FROM emp";

    /// <summary>
    /// Ids are made of names here, and the check of the original values finds nothing wrong in a copy: another tab that puts a copy in the
    /// place of the table was written to by a grid from before it (open item of 2026-12-25).
    /// </summary>
    [Theory]
    [InlineData("sqlite", "DROP TABLE staff; " + MakeStaff)]
    [InlineData("duckdb", "DROP TABLE staff; " + MakeStaff)]
    [InlineData("sqlite", "ALTER TABLE staff RENAME TO staff_old; " + MakeStaff)]
    [InlineData("duckdb", "ALTER TABLE staff RENAME TO staff_old; " + MakeStaff)]
    [InlineData("sqlite", "BEGIN; DROP TABLE staff; " + MakeStaff + "; COMMIT")]
    [InlineData("duckdb", "BEGIN; DROP TABLE staff; " + MakeStaff + "; COMMIT")]
    [InlineData("duckdb", "CREATE OR REPLACE TABLE staff AS SELECT id, name FROM emp")]
    public async Task A_table_that_another_tab_replaced_after_the_run_is_not_edited_for_the_rows_of_the_first(string engine, string replace)
    {
        await using var tab = await Open(engine);
        await tab.Do(MakeStaff);
        await tab.ReadMetadata();
        var other = await tab.OpenAnother();
        var (id, edit) = await tab.Run("SELECT id, name FROM staff ORDER BY id");
        Assert.True(edit.Editable, edit.Reason);
        await other(replace);
        var refused = await Assert.ThrowsAsync<Querithm.Core.QuerithmException>(() => tab.Update(id, 0, "1", "name", "boss", "x"));
        Assert.Equal("schemaChanged", refused.Code);
        Assert.Equal("Another tab may have renamed or replaced main.staff since these rows were read, so nothing was written. Run the query again.", refused.Message);
        Assert.Equal("boss", tab.Scalar("SELECT name FROM staff WHERE id = 1"));
        (id, edit) = await tab.Run("SELECT id, name FROM staff ORDER BY id");
        Assert.True(edit.Editable, edit.Reason);
        Assert.True((await tab.Update(id, 0, "1", "name", "boss", "x")).Ok);
        Assert.Equal("x", tab.Scalar("SELECT name FROM staff WHERE id = 1"));
    }

    /// <summary>
    /// The metadata was read between the other tab's two renames, so it has no such table (or one without columns): the edit was refused with
    /// what the metadata lacks, not with what the other tab did (MySQL in CI, 2026-12-27).
    /// </summary>
    [Theory]
    [InlineData("sqlite")]
    [InlineData("duckdb")]
    public async Task A_table_that_another_tab_took_away_is_named_as_such_also_after_the_metadata_was_read_again(string engine)
    {
        await using var tab = await Open(engine);
        await tab.Do(MakeStaff);
        await tab.ReadMetadata();
        var other = await tab.OpenAnother();
        var (id, edit) = await tab.Run("SELECT id, name FROM staff ORDER BY id");
        Assert.True(edit.Editable, edit.Reason);
        await other("ALTER TABLE staff RENAME TO staff_old");
        await tab.ReadMetadata();
        var refused = await Assert.ThrowsAsync<Querithm.Core.QuerithmException>(() => tab.Update(id, 0, "1", "name", "boss", "x"));
        Assert.Equal("schemaChanged", refused.Code);
        Assert.Equal("Another tab may have renamed or replaced main.staff since these rows were read, so nothing was written. Run the query again.", refused.Message);
        Assert.Equal("boss", tab.Scalar("SELECT name FROM staff_old WHERE id = 1"));
    }

    /// <summary>
    /// The other tab's transaction is open while the rows are read, so they are of the table from before it, which goes with its COMMIT. That
    /// the other tab moved the name was noted before the rows came.
    /// </summary>
    [Fact]
    public async Task Duckdb_rows_read_while_another_tab_replaces_the_table_in_a_transaction_are_not_edited_after_its_commit()
    {
        await using var tab = await Open("duckdb");
        await tab.Do(MakeStaff);
        await tab.ReadMetadata();
        var other = await tab.OpenAnother();
        await other("BEGIN; DROP TABLE staff; " + MakeStaff);
        var (id, edit) = await tab.Run("SELECT id, name FROM staff ORDER BY id");
        Assert.True(edit.Editable, edit.Reason);
        await other("COMMIT");
        Assert.Contains("Another tab may have renamed or replaced", (await Assert.ThrowsAsync<Querithm.Core.QuerithmException>(() => tab.Update(id, 0, "1", "name", "boss", "x"))).Message);
        Assert.Equal("boss", tab.Scalar("SELECT name FROM staff WHERE id = 1"));
    }

    /// <summary>
    /// Second review of 2026-12-26: in a transaction DuckDB shows the tables as they were when it first read the file, so rows that come after another
    /// tab's rename are still of the table from before it. A transaction that begins after the rename shows the new one.
    /// </summary>
    [Theory]
    [InlineData("BEGIN; SELECT count(*) FROM emp", false)]
    [InlineData("BEGIN", false)] // nothing says when a statement of Querithm's own read the file first
    [InlineData(null, true)]
    public async Task Duckdb_rows_of_an_older_transaction_are_not_edited_as_the_table_another_tab_made_since(string? begin, bool after)
    {
        const string Replace = "ALTER TABLE staff RENAME TO staff_old; CREATE TABLE staff (id INTEGER PRIMARY KEY, name TEXT); INSERT INTO staff SELECT id, name FROM staff_old";
        await using var tab = await Open("duckdb");
        await tab.Do(MakeStaff);
        await tab.ReadMetadata();
        var other = await tab.OpenAnother();
        if (after) await other(Replace);
        if (begin == null) await tab.Begin();
        else await tab.Do(begin);
        if (!after) await other(Replace);
        var (id, edit) = await tab.Run("SELECT id, name FROM staff ORDER BY id");
        Assert.True(edit.Editable, edit.Reason);
        await tab.Do("COMMIT"); // inside a transaction no grid change is applied on DuckDB
        if (after)
        {
            Assert.True((await tab.Update(id, 0, "1", "name", "boss", "x")).Ok);
            return;
        }
        Assert.Contains("Another tab may have renamed or replaced", (await Assert.ThrowsAsync<Querithm.Core.QuerithmException>(() => tab.Update(id, 0, "1", "name", "boss", "x"))).Message);
        Assert.Equal("boss", tab.Scalar("SELECT name FROM staff WHERE id = 1"));
        (id, edit) = await tab.Run("SELECT id, name FROM staff ORDER BY id");
        Assert.True(edit.Editable, edit.Reason);
        Assert.True((await tab.Update(id, 0, "1", "name", "boss", "x")).Ok);
        Assert.Equal("x", tab.Scalar("SELECT name FROM staff WHERE id = 1"));
    }

    /// <summary>
    /// Third review of 2026-12-26: a transaction on a SQLite file in WAL mode shows the tables as they were at its first read too. The new table has the
    /// same text and may be on the page the old one left free, so all that tells them apart is what the other tab was seen to do.
    /// </summary>
    [Fact]
    public async Task Sqlite_rows_of_an_older_wal_transaction_are_not_edited_as_the_table_another_tab_made_since()
    {
        await using var tab = await Open("sqlite");
        tab.Execute("PRAGMA journal_mode = WAL");
        await tab.Do(MakeStaff);
        await tab.ReadMetadata();
        long Page() => Convert.ToInt64(tab.Scalar("SELECT rootpage FROM sqlite_schema WHERE name = 'staff'"));
        var page = Page();
        var other = await tab.OpenAnother();
        await tab.Do("BEGIN; SELECT count(*) FROM emp");
        await other($"DROP TABLE staff; CREATE TABLE staff {StaffColumns}; INSERT INTO staff VALUES (1, 'boss')");
        Assert.Equal(page, Page());
        var (id, edit) = await tab.Run("SELECT id, name FROM staff ORDER BY id");
        Assert.True(edit.Editable, edit.Reason);
        await tab.Do("COMMIT");
        await other("CREATE INDEX by_mgr ON emp (mgr)"); // from here on the file's structure has another version anyway
        Assert.Contains("Another tab may have renamed or replaced", (await Assert.ThrowsAsync<Querithm.Core.QuerithmException>(() => tab.Update(id, 0, "1", "name", "boss", "x"))).Message);
        Assert.Equal("boss", tab.Scalar("SELECT name FROM staff WHERE id = 1"));
        (id, edit) = await tab.Run("SELECT id, name FROM staff ORDER BY id");
        Assert.True((await tab.Update(id, 0, "1", "name", "boss", "x")).Ok);
    }

    /// <summary>What other tabs do to the database without moving the table's name, and what they did before the rows were read, takes no edit.</summary>
    [Theory, MemberData(nameof(Engines))]
    public async Task What_another_tab_does_to_other_tables_takes_no_edit(string engine)
    {
        await using var tab = await Open(engine);
        var other = await tab.OpenAnother();
        await other("CREATE TABLE before_it (id INTEGER); DROP TABLE before_it");
        var (id, edit) = await tab.Run("SELECT id, name FROM emp ORDER BY id");
        Assert.True(edit.Editable, edit.Reason);
        var name = "boss";
        foreach (var script in new[] { "CREATE TABLE another (id INTEGER PRIMARY KEY)", "DROP TABLE another", "CREATE INDEX by_title ON dept (title)", "CREATE VIEW titles AS SELECT title FROM dept", "ANALYZE", "UPDATE emp SET mgr = 1 WHERE id = 3", "CREATE TEMP TABLE emp (id INTEGER)" })
        {
            await other(script);
            // And the tab itself, between the run and the Apply.
            await tab.Do($"CREATE TABLE mine{name} (id INTEGER)");
            var r = await tab.Update(id, 0, "1", "name", name, name += "x");
            Assert.True(r.Ok, $"{script}: {r.Error}");
        }
        Assert.Equal($"1:{name},2:ann,3:bob", tab.Employees());
    }

    /// <summary>Second review of 2026-12-26: the mark is read with a time limit, and a lock may keep it from being read.</summary>
    [Fact]
    public async Task Sqlite_rows_whose_table_could_not_be_marked_are_not_edited()
    {
        await using var c = new SqliteConnection("Data Source=:memory:");
        c.Open();
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "CREATE TABLE t (id INTEGER PRIMARY KEY, \"a\u0001b\" TEXT)";
        cmd.ExecuteNonQuery();
        var provider = new Querithm.Providers.Sqlite.SqliteProvider();
        cmd.CommandText = "SELECT * FROM t";
        string? mark;
        await using (var r = cmd.ExecuteReader()) mark = provider.TableMark(c, r.GetColumnSchema());
        var rows = new RowsTable("main", "t", 1) { ReadAgo = TimeSpan.Zero, Mark = mark };
        Assert.Null(await provider.AnotherTableAsync(cmd, rows, CancellationToken.None));
        Assert.Contains("could not be read", await provider.AnotherTableAsync(cmd, rows with { Mark = null }, CancellationToken.None));
        Assert.Contains("could not be read", await provider.AnotherTableAsync(cmd, rows with { Table = "other" }, CancellationToken.None));
        Assert.Null(await provider.AnotherTableAsync(cmd, new RowsTable("main", "t", 1), CancellationToken.None)); // no result to ask about
    }

    /// <summary>
    /// Another program's change is not known to Querithm; SQLite's file says so: the table's text, the page it begins on, and the version
    /// that every DDL counts up (a table dropped and made again just so may begin where the first did).
    /// </summary>
    [Theory]
    [InlineData("DROP TABLE staff; " + MakeStaff, "may have been replaced")]
    [InlineData("DROP TABLE staff; " + MakeStaff + "; CREATE TABLE more (id INTEGER)", "may have been replaced")]
    [InlineData("ALTER TABLE staff RENAME TO staff_old; " + MakeStaff, "may have been replaced")]
    [InlineData("ALTER TABLE staff ADD COLUMN note TEXT", "The table main.staff was made, replaced or altered after these rows were read")]
    [InlineData("DROP TABLE staff", "The table main.staff was replaced or renamed since its metadata was read")]
    [InlineData("DROP TABLE staff; CREATE VIEW staff AS SELECT id, name FROM emp", "The table main.staff was replaced or renamed since its metadata was read")]
    [InlineData("UPDATE staff SET name = 'other' WHERE id = 2", null)]
    public async Task Sqlite_a_table_that_another_program_replaced_after_the_run_is_not_edited_for_the_rows_of_the_first(string change, string? why)
    {
        await using var tab = await Open("sqlite");
        await tab.Do(MakeStaff);
        await tab.ReadMetadata();
        var (id, edit) = await tab.Run("SELECT id, name FROM staff ORDER BY id");
        Assert.True(edit.Editable, edit.Reason);
        tab.Execute([.. change.Split("; ")]);
        if (why == null)
        {
            Assert.True((await tab.Update(id, 0, "1", "name", "boss", "x")).Ok);
            return;
        }
        var refused = await Assert.ThrowsAsync<Querithm.Core.QuerithmException>(() => tab.Update(id, 0, "1", "name", "boss", "x"));
        Assert.Contains(why, refused.Message);
        Assert.Contains("nothing was written", refused.Message);
        if (tab.Scalar("SELECT COUNT(*) FROM sqlite_schema WHERE name = 'staff'") is 1L) Assert.Equal("boss", tab.Scalar("SELECT name FROM staff WHERE id = 1"));
    }

    /// <summary>In a transaction the tab itself opened: the question fails nothing of it, and what the tab wrote stays.</summary>
    [Fact]
    public async Task Sqlite_the_question_before_a_grid_write_leaves_the_users_transaction_open()
    {
        await using var tab = await Open("sqlite");
        await tab.Do("BEGIN; UPDATE emp SET mgr = 1 WHERE id = 3");
        var (id, edit) = await tab.Run("SELECT id, name FROM emp ORDER BY id");
        Assert.True(edit.Editable, edit.Reason);
        Assert.True((await tab.Update(id, 0, "1", "name", "boss", "x")).Ok);
        Assert.Equal("1:boss,2:ann,3:bob", tab.Employees()); // not committed yet
        await tab.Do("COMMIT");
        Assert.Equal("1:x,2:ann,3:bob", tab.Employees());
        Assert.Equal(1L, tab.Scalar("SELECT mgr FROM emp WHERE id = 3"));
    }

    /// <summary>
    /// The changes are applied while the run goes on: Apply waits for the tab, and what the run did meanwhile counts. The verdict it was sent
    /// with was still an editable one.
    /// </summary>
    [Fact]
    public async Task Duckdb_an_apply_that_waited_for_a_run_that_replaced_the_table_is_refused()
    {
        Tab tab = null!;
        Task<GridApplyResult>? apply = null;
        await using var opened = tab = await Open("duckdb", (method, args) =>
        {
            if (method == nameof(IDbProvider.PrepareCommand) && args[0] is DbCommand { CommandText: var text } && text.Contains("RENAME TO dept_old", StringComparison.Ordinal))
                apply = tab.Update(tab.Showing, 0, "7", "title", "lab", "x");
        });
        Assert.Equal("lab", tab.Scalar("SELECT title FROM dept WHERE id = 7"));
        var (_, first, last) = await tab.Verdicts("SELECT id, title FROM dept; ALTER TABLE dept RENAME TO dept_old; CREATE TABLE dept (id INTEGER PRIMARY KEY, title VARCHAR(20), head INTEGER); INSERT INTO dept SELECT id, title, head FROM dept_old");
        Assert.Equal((true, false), (first.Editable, last.Editable));
        var refused = await Assert.ThrowsAsync<Querithm.Core.QuerithmException>(() => apply!);
        Assert.Contains("may have renamed or replaced", refused.Message);
        Assert.Equal("lab", tab.Scalar("SELECT title FROM dept WHERE id = 7"));
    }

    /// <summary>The rows of a table made in a transaction are not the ones of the table that is back after its ROLLBACK.</summary>
    [Theory, MemberData(nameof(Engines))]
    public async Task A_table_made_in_a_transaction_that_the_run_rolls_back_is_not_edited_as_the_one_before_it(string engine)
    {
        await using var tab = await Open(engine);
        var (id, first, last) = await tab.Verdicts("BEGIN; DROP TABLE dept; CREATE TABLE dept (id INTEGER PRIMARY KEY, title VARCHAR(20), head INTEGER); INSERT INTO dept VALUES (7, 'lab', 1); SELECT id, title FROM dept; ROLLBACK");
        Assert.False(last.Editable, $"{first.Reason}");
        await Assert.ThrowsAsync<Querithm.Core.QuerithmException>(() => tab.Update(id, 0, "7", "title", "lab", "x"));
        Assert.Equal("lab", tab.Scalar("SELECT title FROM dept WHERE id = 7"));
        // The same with the Rollback button.
        (id, first, last) = await tab.Verdicts("BEGIN; DROP TABLE dept; CREATE TABLE dept (id INTEGER PRIMARY KEY, title VARCHAR(20), head INTEGER); INSERT INTO dept VALUES (7, 'lab', 1); SELECT id, title FROM dept");
        Assert.True(last.Editable, last.Reason); // in the transaction the rows are its table's
        await tab.Rollback();
        await Assert.ThrowsAsync<Querithm.Core.QuerithmException>(() => tab.Update(id, 0, "7", "title", "lab", "x"));
        Assert.Equal("lab", tab.Scalar("SELECT title FROM dept WHERE id = 7"));
        // Nothing made before it: a ROLLBACK takes no edit.
        Assert.True((await tab.Verdicts("BEGIN; SELECT id, title FROM dept; ROLLBACK")).Last.Editable);
    }

    /// <summary>
    /// Second review: a table of the same name in another schema is another table. The statement that makes it returns no rows, so nothing had read the
    /// metadata that tells a schema from the file's name, and every such table took the edit of main's.
    /// </summary>
    [Theory]
    [InlineData("CREATE OR REPLACE TABLE staging.dept AS SELECT * FROM main.dept", true)]
    [InlineData("DROP TABLE staging.dept", true)]
    [InlineData("CREATE OR REPLACE TABLE main.dept AS SELECT * FROM staging.dept", false)]
    public async Task Duckdb_a_table_of_another_schema_takes_no_edit_from_mains(string after, bool stays)
    {
        await using var tab = await Open("duckdb");
        await tab.Do("CREATE SCHEMA staging; CREATE TABLE staging.dept AS SELECT * FROM main.dept");
        await tab.ReadMetadata();
        var (id, _, last) = await tab.Verdicts($"SELECT id, title FROM dept ORDER BY id; {after}");
        Assert.True(stays == last.Editable, last.Reason);
        if (stays) Assert.True((await tab.Update(id, 0, "7", "title", "lab", "x")).Ok);
    }

    const string NewDept = "CREATE TABLE dept (id INTEGER PRIMARY KEY, title VARCHAR(20), head INTEGER); INSERT INTO dept VALUES (7, 'lab', 1)";

    /// <summary>First review: an error that ends the transaction the run itself began gives the names back as a ROLLBACK does.</summary>
    [Theory, MemberData(nameof(Engines))]
    public async Task A_table_made_in_a_transaction_that_an_error_ends_is_not_edited_as_the_one_before_it(string engine)
    {
        await using var tab = await Open(engine);
        var fails = engine == "sqlite" ? "INSERT OR ROLLBACK INTO dept VALUES (7, 'again', 1)" : "INSERT INTO dept VALUES (7, 'again', 1)";
        var (id, _, last) = await tab.Verdicts($"BEGIN; DROP TABLE dept; {NewDept}; SELECT id, title FROM dept; {fails}", fails: true);
        if (engine == "duckdb") await tab.Rollback(); // a failed transaction stays open there until it is rolled back
        else Assert.False(last.Editable, $"{last.Schema}.{last.Table}");
        await Assert.ThrowsAsync<Querithm.Core.QuerithmException>(() => tab.Update(id, 0, "7", "title", "lab", "x"));
        Assert.Equal("lab", tab.Scalar("SELECT title FROM dept WHERE id = 7"));
        // Without a transaction every statement was saved by itself: the error after it takes nothing.
        (_, _, last) = await tab.Verdicts($"DROP TABLE dept; {NewDept}; SELECT id, title FROM dept; {fails}", fails: true);
        Assert.True(last.Editable, last.Reason);
    }

    /// <summary>First review: "undo it and look again" in one run. What is read after a typed ROLLBACK is the old table's, and stays editable as it.</summary>
    [Theory, MemberData(nameof(Engines))]
    public async Task Rows_read_after_a_typed_rollback_are_edited_as_the_table_that_is_back(string engine)
    {
        await using var tab = await Open(engine);
        await tab.Do($"BEGIN; DROP TABLE dept; {NewDept}");
        var (id, _, last) = await tab.Verdicts("ROLLBACK; SELECT id, title FROM dept WHERE id = 8");
        Assert.True(last.Editable, last.Reason);
        Assert.True((await tab.Update(id, 0, "8", "title", "attic", "loft")).Ok);
        Assert.Equal("loft", tab.Scalar("SELECT title FROM dept WHERE id = 8"));
    }

    /// <summary>First review: SQLite's savepoint outside a transaction begins one. Its RELEASE saves, ROLLBACK TO gives the names back.</summary>
    [Fact]
    public async Task Sqlite_a_savepoint_is_a_transaction_too()
    {
        await using var tab = await Open("sqlite");
        var (_, _, last) = await tab.Verdicts($"SAVEPOINT a; DROP TABLE dept; {NewDept}; SELECT id, title FROM dept; ROLLBACK TO a; RELEASE a");
        Assert.False(last.Editable);
        (_, _, last) = await tab.Verdicts($"SAVEPOINT a; DROP TABLE dept; {NewDept}; SELECT id, title FROM dept; RELEASE a");
        Assert.True(last.Editable, last.Reason);
    }

    /// <summary>First review: SQLite takes a string for a table's name, and a table may be named like a word of the grammar.</summary>
    [Theory]
    [InlineData("sqlite", "dept", "ALTER TABLE 'dept' RENAME TO 'dept_old'; ALTER TABLE 'exchange_new' RENAME TO 'dept'")]
    [InlineData("sqlite", "exchange", "DROP TABLE exchange; ALTER TABLE exchange_new RENAME TO exchange")]
    [InlineData("duckdb", "exchange", "DROP TABLE exchange; ALTER TABLE exchange_new RENAME TO exchange")]
    [InlineData("duckdb", "dept", "DROP TABLE {db}.dept; CREATE TABLE {db}.dept (id INTEGER PRIMARY KEY, title VARCHAR(20)); INSERT INTO dept VALUES (7, 'lab')")] // the file's name, not a schema's
    [InlineData("duckdb", "dept", "DROP TABLE {db}.main.dept; CREATE TABLE {db}.main.dept (id INTEGER PRIMARY KEY, title VARCHAR(20)); INSERT INTO dept VALUES (7, 'lab')")]
    public async Task A_replaced_table_is_seen_however_its_name_is_written(string engine, string table, string moves)
    {
        await using var tab = await Open(engine);
        await tab.Do("CREATE TABLE exchange (id INTEGER PRIMARY KEY, title VARCHAR(20)); INSERT INTO exchange VALUES (7, 'lab'); CREATE TABLE exchange_new (id INTEGER PRIMARY KEY, title VARCHAR(20)); INSERT INTO exchange_new VALUES (7, 'lab')");
        await tab.ReadMetadata();
        if (engine == "duckdb") moves = moves.Replace("{db}", $"\"{tab.Scalar("SELECT current_database()")}\"");
        var (id, first, last) = await tab.Verdicts($"SELECT id, title FROM {table} WHERE id = 7; {moves}");
        Assert.True(first.Editable, first.Reason);
        Assert.False(last.Editable);
        await Assert.ThrowsAsync<Querithm.Core.QuerithmException>(() => tab.Update(id, 0, "7", "title", "lab", "x"));
        Assert.Equal("lab", tab.Scalar($"SELECT title FROM {table} WHERE id = 7"));
    }

    [Fact]
    public void Duckdb_after_use_of_an_attached_database_nothing_is_taken_for_the_tabs_table_nor_written_to_the_other()
    {
        // ATTACH is refused in a tab, and USE temp by DuckDB, so no tab reaches this today; the check does not rest on that.
        using var c = new DuckDBConnection("Data Source=:memory:");
        c.Open();
        foreach (var sql in new[] { "CREATE TABLE emp (id INTEGER PRIMARY KEY, name VARCHAR)", "INSERT INTO emp VALUES (2, 'ann')", "ATTACH ':memory:' AS m", "CREATE TABLE m.main.emp (id INTEGER PRIMARY KEY, name VARCHAR)", "INSERT INTO m.main.emp VALUES (2, 'other')", "USE m" })
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }
        var provider = new Querithm.Providers.DuckDb.DuckDbProvider();
        var snapshot = new SchemaSnapshot
        {
            ProfileId = "p", Database = "memory", Fks = [],
            Objects = [new SnapObject { Id = 1, Schema = "main", Name = "emp", Kind = ObjectKind.Table, Columns = [new SnapColumn { Name = "id", Type = "INTEGER", Pk = true, Ordinal = 1 }, new SnapColumn { Name = "name", Type = "VARCHAR", Ordinal = 2 }] }],
        };
        Querithm.Contract.Providers.TracedOrigins Origins(string sql)
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            using var r = cmd.ExecuteReader();
            var columns = r.GetColumnSchema();
            return provider.ResultOrigins(columns, sql, 0, snapshot, provider.OriginScope(c, columns, sql, null));
        }
        // Regression: main.emp is m's now, and its rows were editable as the tab's.
        foreach (var sql in new[] { "SELECT id, name FROM emp", "SELECT id, name FROM main.emp" })
        {
            var traced = Origins(sql);
            Assert.True(traced.Columns == null || traced.Columns.All(o => o == null), sql);
            Assert.StartsWith("the session uses database m (USE), not this tab's", traced.Why);
        }
        Assert.Equal(2, Origins("SELECT id, name FROM memory.main.emp").Columns!.Count(o => o != null));
        // And a write names the tab's database, whatever the session uses by then.
        Assert.Equal("\"memory\".\"main\".\"emp\"", provider.DataEdit!.TableName("memory", "main", "emp"));
        Assert.Equal("temp.main.\"emp\"", provider.DataEdit.TableName("memory", "temp", "emp"));
    }

    [Fact]
    public async Task Duckdb_a_temporary_table_made_in_the_same_run_hides_the_files()
    {
        await using var tab = await Open("duckdb");
        // One run: the metadata cannot know the temporary table yet.
        await tab.Do("CREATE TEMP TABLE emp AS SELECT 1 AS id, 'shadow' AS name; SELECT id, name FROM emp");
        var (id, edit) = await tab.Run("SELECT id, name FROM emp");
        Assert.True(!edit.Editable, edit.Schema);
        Assert.Contains("temporary table or view hides emp", edit.Reason);
        await Assert.ThrowsAsync<Querithm.Core.QuerithmException>(() => tab.Update(id, 0, "1", "name", "shadow", "x"));
        // Regression (third review): main.emp is looked up in temp.main first too, and was edited as the file's.
        var two = (await tab.Run("SELECT id, name FROM main.emp")).Edit;
        Assert.Equal("Read-only: a temporary table or view hides emp — write staff.main.emp to edit the saved table of that name", two.Reason);
        // In any case of its letters (fourth review).
        foreach (var name in new[] { "mAiN.emp", "\"mAin\".emp", "MAIN.EMP" }) Assert.False((await tab.Run($"SELECT id, name FROM {name}")).Edit.Editable, name);
        Assert.True((await tab.Run("SELECT id, name FROM staff.main.emp")).Edit.Editable);
        await tab.Do("CREATE TEMP TABLE scratch (id INTEGER PRIMARY KEY, name VARCHAR)");
        Assert.Equal("Read-only: scratch is a temporary table or view — save its rows in a table to edit them in the grid", (await tab.Run("SELECT * FROM main.scratch")).Edit.Reason);
        // Looking for a temporary table that is not there leaves an open transaction as it was.
        await tab.Do("BEGIN");
        await tab.Do("UPDATE dept SET title = 'loft' WHERE id = 8");
        Assert.True((await tab.Run("SELECT id, title FROM dept")).Edit.Editable);
        await tab.Do("COMMIT");
        Assert.Equal("loft", tab.Scalar("SELECT title FROM dept WHERE id = 8"));
    }

    [Fact]
    public async Task Duckdb_a_view_given_the_name_of_a_renamed_table_is_not_edited_as_it()
    {
        // Regression (third review): the metadata still has the table under that name.
        await using var tab = await Open("duckdb");
        var (_, edit) = await tab.Run("BEGIN; ALTER TABLE dept RENAME TO dept_old; CREATE VIEW dept AS SELECT a.id, b.title, a.head FROM dept_old a JOIN dept_old b ON b.id = a.id + 1; SELECT id, title FROM dept");
        Assert.StartsWith("Read-only: an earlier statement of this run may have changed which table its name means", edit.Reason);
        Assert.Contains("commit or roll back", (await tab.Run("SELECT id, title FROM dept")).Edit.Reason);
        await tab.Do("ROLLBACK");
        Assert.True((await tab.Run("SELECT id, title FROM dept")).Edit.Editable);
        // Committed: the metadata read meanwhile settles it, and says what it is.
        (_, edit) = await tab.Run("ALTER TABLE dept RENAME TO dept_old; CREATE VIEW dept AS SELECT a.id, b.title, a.head FROM dept_old a JOIN dept_old b ON b.id = a.id + 1; SELECT id, title FROM dept");
        Assert.False(edit.Editable, edit.Schema);
        Assert.False((await tab.Run("SELECT id, title FROM dept")).Edit.Editable);
    }

    [Fact]
    public async Task Sqlite_a_recursive_query_runs()
    {
        // Regression: "no such table: t". The driver looks up the table SQLite names for each column.
        await using var tab = await Open("sqlite");
        var (_, edit) = await tab.Run("WITH RECURSIVE t AS (SELECT id, name, mgr FROM emp WHERE mgr IS NULL UNION ALL SELECT e.id, t.name, e.mgr FROM emp e JOIN t ON t.id = e.mgr) SELECT * FROM t");
        Assert.False(edit.Editable);
        (_, edit) = await tab.Run("WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 3) SELECT e.id, e.name, i FROM emp e JOIN n ON n.i = e.id");
        Assert.True(edit.Editable, edit.Reason);
    }

    [Fact]
    public async Task Sqlite_a_result_begins_no_read_the_statement_had_not()
    {
        // Regression: the schema tables were read for every result. In a transaction the user had only begun that opened a read
        // snapshot, and an INSERT after another program's write failed with "database is locked".
        await using var tab = await Open("sqlite");
        tab.Execute("PRAGMA journal_mode = WAL");
        await tab.Do("BEGIN");
        await tab.Run("SELECT 1 AS one");
        tab.Execute("INSERT INTO emp VALUES (9, 'other', NULL)");
        await tab.Do("INSERT INTO emp VALUES (10, 'mine', NULL)");
        await tab.Do("COMMIT");
        Assert.Equal("1:boss,2:ann,3:bob,9:other,10:mine", tab.Employees());
    }

    [Fact]
    public async Task Sqlite_a_view_made_in_the_same_run_is_not_taken_for_the_table_beside_it()
    {
        // One run, so the metadata cannot know the view; the driver names emp for its columns.
        foreach (var sql in new[] { "SELECT e.id, boss FROM emp e JOIN made v ON v.emp_id = e.id", "SELECT * FROM emp e JOIN made v ON v.emp_id = e.id", "SELECT e.id, v.boss FROM emp e JOIN made v ON v.emp_id = e.id" })
        {
            await using var tab = await Open("sqlite");
            var (id, edit) = await tab.Run($"CREATE VIEW made AS SELECT a.id AS emp_id, b.name AS boss FROM emp a JOIN emp b ON b.id = a.mgr; {sql}", first: true);
            Assert.False(edit.Editable, sql);
            await Assert.ThrowsAsync<Querithm.Core.QuerithmException>(() => tab.Update(id, 0, "2", "name", "boss", "x"));
            Assert.Equal("1:boss,2:ann,3:bob", tab.Employees());
        }
    }

    /// <summary>Both engines fold A to Z only, so "émp" and "ÉMP" are two tables. Taken for one name (open item of 2026-12-25), neither could be edited, and a temporary one hid the other.</summary>
    [Theory]
    [InlineData("sqlite")]
    [InlineData("duckdb")]
    public async Task Names_that_differ_in_the_case_of_a_letter_beyond_a_to_z_are_two_tables(string engine)
    {
        await using var tab = await Open(engine);
        foreach (var name in new[] { "émp", "ÉMP" }) await tab.Do($"CREATE TABLE \"{name}\" (id INTEGER PRIMARY KEY, name VARCHAR NOT NULL); INSERT INTO \"{name}\" VALUES (1, 'first')");
        await tab.Do("CREATE TABLE \"été\" (id INTEGER PRIMARY KEY, name VARCHAR NOT NULL); INSERT INTO \"été\" VALUES (1, 'first')");
        await tab.Do("CREATE TEMP TABLE \"ÉTÉ\" (id INTEGER PRIMARY KEY, name VARCHAR NOT NULL)");
        await tab.ReadMetadata();
        foreach (var (written, to) in new[] { ("émP", "small"), ("ÉMp", "big"), ("éTé", "summer") })
        {
            var (id, edit) = await tab.Run($"SELECT id, name FROM \"{written}\"");
            Assert.True(edit.Editable, $"{written}: {edit.Reason}");
            Assert.True((await tab.Update(id, 0, "1", "name", "first", to)).Ok);
        }
        Assert.Equal(("small", "big", "summer"), (tab.Scalar("SELECT name FROM \"émp\""), tab.Scalar("SELECT name FROM \"ÉMP\""), tab.Scalar("SELECT name FROM \"été\"")));
    }

    /// <summary>
    /// The one exception to "nothing is asked inside the user's transaction" (ARCHITECTURE §7): DuckDB and SQLite run in our process, and what
    /// hides a table there is read from the connection as a result starts. The same script with and without that read: what
    /// the open transaction wrote, sees of another connection's commit, and leaves after its end is the same, and an aborted one
    /// (DuckDB) stays aborted until it is rolled back.
    /// </summary>
    [Theory]
    [InlineData("duckdb", "COMMIT")]
    [InlineData("duckdb", "ROLLBACK")]
    [InlineData("duckdb", "COMMIT", true)]
    [InlineData("duckdb", "ROLLBACK", true)]
    [InlineData("sqlite", "COMMIT")]
    [InlineData("sqlite", "ROLLBACK")]
    public void Reading_the_connections_own_state_leaves_a_transaction_as_it_was(string engine, string end, bool inSchema = false)
    {
        string Script(bool reads)
        {
            var dir = Directory.CreateTempSubdirectory("qstate-").FullName;
            var log = new List<string>();
            bool deleted;
            try
            {
                var duck = engine == "duckdb";
                DbConnection Connect()
                {
                    DbConnection c = duck ? new DuckDB.NET.Data.DuckDBConnection($"Data Source={Path.Combine(dir, "s.duckdb")}") : new SqliteConnection($"Data Source={Path.Combine(dir, "s.db")};Pooling=False");
                    c.Open();
                    return c;
                }
                IDbProvider provider = duck ? new Querithm.Providers.DuckDb.DuckDbProvider() : new Querithm.Providers.Sqlite.SqliteProvider();
                using var mine = Connect();
                using var other = Connect();
                // As a run does it: the statement, and the read while its result set is open.
                void Run(DbConnection c, string sql)
                {
                    string? before = null;
                    if (reads && c == mine)
                        try { before = provider.ScopeBefore(c, sql); }
                        catch (DbException) { /* nothing is known */ }
                    using var cmd = c.CreateCommand();
                    cmd.CommandText = sql;
                    try
                    {
                        using var r = cmd.ExecuteReader();
                        if (r.FieldCount == 0) return;
                        var columns = provider.ColumnSchema(r);
                        if (reads && c == mine)
                            try { provider.OriginScope(c, columns, sql, null, before); }
                            catch (DbException) { /* the result is refused */ }
                        var rows = new List<string>();
                        while (r.Read()) rows.Add(string.Join(",", Enumerable.Range(0, r.FieldCount).Select(r.GetValue)));
                        log.Add(string.Join(" / ", rows));
                    }
                    catch (DbException e) { log.Add(e.Message.Split('\n')[0]); }
                }
                // In a schema of its own more is asked, before the statement too (DuckDbProvider.ScopeBefore).
                if (inSchema)
                {
                    Run(mine, "CREATE SCHEMA s2");
                    foreach (var c in new[] { mine, other }) Run(c, "USE s2");
                }
                foreach (var sql in new[] { "CREATE TABLE t (id INTEGER PRIMARY KEY, a INTEGER)", "CREATE TABLE u (id INTEGER PRIMARY KEY)", "INSERT INTO t VALUES (1, 1)" }.Concat(duck ? [] : new[] { "PRAGMA journal_mode = WAL" })) Run(mine, sql);
                // Nor for one that has read only temporary tables: DuckDB alone would show it what is committed until it reads the file.
                if (duck)
                {
                    Run(mine, "CREATE TEMP TABLE tmp AS SELECT 7 AS id");
                    var n = 100;
                    foreach (var only in new[] { "SELECT id FROM tmp", "SELECT x.id FROM main.tmp x JOIN temp.tmp y ON x.id = y.id", "SELECT id FROM temp.main.tmp", "SELECT id FROM TMP WHERE id IN (SELECT id FROM tmp)" })
                    {
                        Run(mine, "BEGIN");
                        Run(mine, only);
                        Run(other, $"INSERT INTO t VALUES ({n}, {n++})");
                        Run(mine, "SELECT count(*) FROM t");
                        Run(mine, "ROLLBACK");
                    }
                    // DuckDB looks into the file itself for main.tmp.
                    Assert.Equal(["7", "2", "7", "2", "7", "4", "7", "5"], log.TakeLast(8));
                }
                // After USE s2 it is asked what a name reaches: one that reaches nothing any more is an error of ours, and the transaction goes on.
                if (inSchema)
                {
                    foreach (var sql in new[] { "BEGIN", "CREATE TABLE gone (id INTEGER)", "CREATE VIEW over_gone AS SELECT * FROM gone", "DROP TABLE gone" }) Run(mine, sql);
                    if (reads)
                        foreach (var sql in new[] { "SELECT id FROM over_gone", "SELECT id FROM gone" })
                        {
                            var before = provider.ScopeBefore(mine, sql);
                            Assert.NotNull(before);
                            try { provider.OriginScope(mine, [], sql, null, before); } catch (DbException) { /* refused */ }
                        }
                    foreach (var sql in new[] { "INSERT INTO t VALUES (200, 200)", "COMMIT", "SELECT id FROM t WHERE id = 200" }) Run(mine, sql);
                    Assert.Equal("200", log[^1]);
                }
                // A transaction only begun has no snapshot yet: the read must not take one for it.
                Run(mine, "BEGIN");
                Run(mine, "SELECT 1 AS one");
                Run(other, "INSERT INTO t VALUES (2, 2)");
                Run(mine, "SELECT id, a FROM t ORDER BY id");
                Run(mine, "INSERT INTO t VALUES (3, 3)");
                Run(mine, "SELECT t.id FROM t JOIN t x ON x.id = t.id ORDER BY t.id");
                if (duck)
                {
                    Run(mine, "COMMIT");
                    Run(mine, "BEGIN");
                    Run(mine, "INSERT INTO t VALUES (4, 4)");
                    Run(mine, "INSERT INTO t VALUES (1, 1)"); // a duplicate key ends every later statement of it
                    using (var cmd = mine.CreateCommand())
                        if (reads)
                            try { provider.OriginScope(mine, [], "SELECT id FROM t", null); } catch (DbException) { /* refused */ }
                    Run(mine, "SELECT id FROM t ORDER BY id");
                }
                Run(mine, end);
                Run(mine, "SELECT id, a FROM t ORDER BY id");
                Run(other, "SELECT id, a FROM t ORDER BY id");
            }
            finally { deleted = TestFolder.Delete(dir); }
            Assert.True(deleted, "the read left the database open");
            return string.Join("\n", log);
        }
        var plain = Script(reads: false);
        Assert.Equal(plain, Script(reads: true));
        Assert.Contains("1,1 / 2,2", plain); // the other connection's row was seen, so there was something to lose
        if (engine == "duckdb") Assert.Contains("aborted", plain);
    }

    /// <summary>
    /// What the proof of <c>ScopeBefore</c> rests on, on every kind of database a tab opens: the file's transaction counter moves by our own
    /// statements alone when nobody else is there, and stands still in a transaction. A DuckDB that counts another way fails here,
    /// and until this is looked at again every such result is read-only.
    /// </summary>
    [Theory]
    [InlineData("file")]
    [InlineData("read-only file")]
    [InlineData("memory")]
    public void Duckdb_a_bare_name_after_use_is_the_current_schemas_table_when_nobody_else_used_the_file(string kind)
    {
        var dir = Directory.CreateTempSubdirectory("qproof-").FullName;
        try
        {
            var file = Path.Combine(dir, "s.duckdb");
            IDbProvider provider = new Querithm.Providers.DuckDb.DuckDbProvider();
            void Do(DbConnection c, string sql)
            {
                provider.ScopeBefore(c, sql);
                using var cmd = c.CreateCommand();
                cmd.CommandText = sql;
                cmd.ExecuteNonQuery();
            }
            void Fill(DbConnection c)
            {
                foreach (var sql in new[] { "CREATE TABLE emp (id INTEGER, name VARCHAR)", "INSERT INTO emp VALUES (1, 'main')", "CREATE TABLE only_main (id INTEGER)", "CREATE SCHEMA s2", "CREATE TABLE s2.emp (id INTEGER, name VARCHAR)",
                    "INSERT INTO s2.emp VALUES (1, 's2')", "CREATE TABLE s2.\"we.ird \"\"q\" (id INTEGER)", "CREATE TABLE s2.nothing (id INTEGER)", "CREATE VIEW s2.seen AS SELECT * FROM main.emp", "CREATE VIEW s2.one AS SELECT 1 AS id" }) Do(c, sql);
            }
            if (kind == "read-only file")
                using (var c = new DuckDBConnection($"Data Source={file}")) { c.Open(); Fill(c); }
            using var mine = new DuckDBConnection(kind == "memory" ? "Data Source=:memory:" : $"Data Source={file}" + (kind == "file" ? "" : ";ACCESS_MODE=READ_ONLY"));
            mine.Open();
            if (kind != "read-only file") Fill(mine);

            // The names of the statement that were s2's own tables: null when that is not known.
            string? Own(string sql, Action? during = null)
            {
                var before = provider.ScopeBefore(mine, sql);
                using var cmd = mine.CreateCommand();
                cmd.CommandText = sql;
                using var r = cmd.ExecuteReader();
                during?.Invoke();
                var session = Querithm.Intelligence.DuckDb.DuckDbResultSources.Session.Parse(provider.OriginScope(mine, provider.ColumnSchema(r), sql, null, before))!;
                return session.Own == null ? null : string.Join(",", session.Own.Order(StringComparer.Ordinal));
            }
            Assert.Null(provider.ScopeBefore(mine, "SELECT id FROM emp")); // in main nothing is in doubt
            Do(mine, "USE s2");
            void All()
            {
                foreach (var (sql, own) in new[]
                {
                    ("SELECT id, name FROM emp", "emp"), ("FROM EMP", "EMP"), ("SELECT e.id FROM emp e JOIN nothing n ON n.id = e.id", "emp,nothing"), ("SELECT id FROM \"we.ird \"\"q\"", "we.ird \"q"),
                    ("SELECT id FROM only_main", ""), ("SELECT e.id FROM emp e, only_main m", "emp"), ("SELECT id FROM nothing WHERE false", "nothing"), ("SELECT id FROM emp LIMIT 0", "emp"),
                    // A view has the table under it, and one of no table says nothing of the statement.
                    ("SELECT id FROM seen", ""), ("SELECT e.id FROM emp e, seen s", "emp"), ("SELECT e.id FROM emp e, one o", null),
                    ("SELECT e.id FROM main.emp e, nothing n", "nothing"), ("WITH x AS (SELECT id FROM emp) SELECT n.id FROM nothing n, x", "nothing"),
                }) Assert.Equal((sql, own), (sql, Own(sql)));
            }
            All();
            Do(mine, "CREATE TEMP TABLE scratch AS SELECT 1 AS id");
            Assert.Equal("emp", Own("SELECT e.id FROM emp e JOIN scratch s ON s.id = e.id")); // the temporary one is asked for elsewhere
            Do(mine, "BEGIN");
            All();
            Do(mine, "COMMIT");
            All();
            if (kind == "file")
            {
                using var other = new DuckDBConnection($"Data Source={file}");
                other.Open();
                // Whatever another tab does meanwhile, reading included: nothing is proven.
                foreach (var sql in new[] { "SELECT count(*) FROM main.emp", "INSERT INTO main.emp VALUES (9, 'x')", "CREATE TABLE s2.new_one (id INTEGER)", "ALTER TABLE s2.new_one RENAME TO new_two" })
                    Assert.Null(Own("SELECT id, name FROM emp", () => Do(other, sql)));
                // In a transaction what it sees stands, whatever others commit.
                Do(mine, "BEGIN");
                Assert.Equal("emp", Own("SELECT id, name FROM emp"));
                Assert.Equal("", Own("SELECT id FROM only_main", () => Do(other, "CREATE TABLE s2.only_main (id INTEGER)")));
                Do(mine, "ROLLBACK");
                Assert.Equal("only_main", Own("SELECT id FROM only_main"));
            }
            // Back in main nothing is asked again, once that is known.
            Do(mine, "USE main");
            Own("SELECT id FROM emp");
            Assert.Null(provider.ScopeBefore(mine, "SELECT id FROM emp"));
        }
        finally { Assert.True(TestFolder.Delete(dir), "the questions left the database open"); }
    }

    [Fact]
    public void Sqlite_a_result_without_a_table_asks_the_file_nothing()
    {
        // A closed connection: anything it asked would throw. (On a locked file each question waits its whole busy time.)
        using var closed = new SqliteConnection("Data Source=:memory:");
        Assert.Null(new Querithm.Providers.Sqlite.SqliteProvider().OriginScope(closed, [], "SELECT 1", null));
    }
}
