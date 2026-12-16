using DuckDB.NET.Data;
using Microsoft.Data.Sqlite;
using Querithm.Contract;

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

    sealed class Tab(IAsyncDisposable host, Func<string, Task<(QueryDoneEvent Done, string Id)>> run, Func<string, ResultEditInfo> edit,
        Func<GridPatchParams, Task<GridApplyResult>> apply, Func<string, object?> scalar, string sid) : IAsyncDisposable
    {
        public async Task<(string Id, ResultEditInfo Edit)> Run(string sql)
        {
            var (done, id) = await run(sql);
            Assert.Null(done.Error);
            return (id, edit(id));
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
        public ValueTask DisposeAsync() => host.DisposeAsync();
    }

    static async Task<Tab> Open(string engine)
    {
        if (engine == "sqlite")
        {
            var h = new SqliteHost();
            var path = h.NewDatabase(setup: Setup);
            var (p, sid) = await h.OpenFileAsync(path, FileAccessMode.ReadWrite);
            await h.Rpc.MetaRefresh(new RefreshParams { ProfileId = p.Id, Database = "main", SessionId = sid, Full = true });
            await h.Services.Metadata.WaitAsync(p.Id, "main", sid).WaitAsync(TestTime.Of(TimeSpan.FromSeconds(10)));
            return new Tab(h, async sql => { var r = await h.RunAsync(sid, sql); return (r.Item1, r.Item3); },
                id => h.Notifier.Of<QueryResultSetEvent>().Single(e => e.ExecutionId == id).Edit!, x => h.Rpc.DataApplyPatch(x),
                sql =>
                {
                    using var c = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
                    c.Open();
                    using var cmd = c.CreateCommand();
                    cmd.CommandText = sql;
                    return cmd.ExecuteScalar();
                }, sid);
        }
        else
        {
            var h = new DuckDbHost();
            var path = h.NewDatabase("staff.duckdb", Setup);
            var (p, sid) = await h.OpenFileAsync(path, FileAccessMode.ReadWrite);
            await h.Rpc.MetaRefresh(new RefreshParams { ProfileId = p.Id, Database = "staff", SessionId = sid, Full = true });
            await h.Services.Metadata.WaitAsync(p.Id, "staff", sid).WaitAsync(TestTime.Of(TimeSpan.FromSeconds(10)));
            return new Tab(h, async sql => { var r = await h.RunAsync(sid, sql); return (r.Item1, r.Item3); },
                id => h.Notifier.Of<QueryResultSetEvent>().Single(e => e.ExecutionId == id).Edit!, x => h.Rpc.DataApplyPatch(x),
                sql =>
                {
                    using var c = new DuckDBConnection($"Data Source={path}");
                    c.Open();
                    using var cmd = c.CreateCommand();
                    cmd.CommandText = sql;
                    return cmd.ExecuteScalar();
                }, sid);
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
        foreach (var sql in new[] { "SELECT e.id, m.name FROM emp e JOIN emp m ON m.id = e.mgr ORDER BY e.id", "SELECT e.id, (m.name) AS name FROM emp e JOIN emp m ON m.id = e.mgr ORDER BY e.id", "SELECT * FROM emp e JOIN emp m ON m.id = e.mgr ORDER BY e.id" })
        {
            var (other, refused) = await tab.Run(sql);
            Assert.Equal("Read-only: the same table (emp) appears more than once in the query", refused.Reason);
            await Assert.ThrowsAsync<Querithm.Core.QuerithmException>(() => tab.Update(other, 0, "2", "name", "boss", "x"));
        }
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
    public async Task A_cte_of_a_tables_name_is_no_second_use_of_the_table(string engine)
    {
        await using var tab = await Open(engine);
        var (id, edit) = await tab.Run("WITH emp AS (SELECT id, name FROM main.emp WHERE id > 1) SELECT id, name FROM emp ORDER BY id");
        // SQLite names the table through the CTE; on DuckDB a CTE's columns are not traced, with that reason.
        if (engine == "duckdb")
        {
            Assert.Equal("Read-only: the query reads a CTE, a subquery or a function, whose rows are not a table's rows", edit.Reason);
            return;
        }
        Assert.True(edit.Editable, edit.Reason);
        Assert.True((await tab.Update(id, 0, "2", "name", "ann", "anna")).Ok);
        Assert.Equal("1:boss,2:anna,3:bob", tab.Employees());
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
            // DuckDB traces e.id to emp and nothing to the view: the name beside it stays locked.
            Assert.True(!edit.Editable || (engine == "duckdb" && edit.Columns[1] is { Locked: true, Column: null }), sql);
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
        var (id, edit) = await tab.Run("SELECT id, name FROM emp");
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
}
