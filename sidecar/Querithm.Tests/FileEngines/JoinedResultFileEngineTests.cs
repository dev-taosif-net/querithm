using DuckDB.NET.Data;
using Microsoft.Data.Sqlite;
using System.Data.Common;
using Querithm.Contract;
using Querithm.Contract.Providers;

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
        Func<GridPatchParams, Task<GridApplyResult>> apply, Func<string, object?> scalar, Func<Task> readMetadata, string sid, string path) : IAsyncDisposable
    {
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
        /// <summary>Another program's statement on the SQLite file.</summary>
        public void Execute(string sql)
        {
            using var c = new SqliteConnection($"Data Source={path};Pooling=False");
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }
        public ValueTask DisposeAsync() => host.DisposeAsync();
    }

    static async Task<Tab> Open(string engine)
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
                }, ReadMetadata, sid, path);
        }
        else
        {
            var h = new DuckDbHost();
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
                }, ReadMetadata, sid, path);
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

    /// <summary>
    /// The one exception to "nothing is asked inside the user's transaction" (ARCHITECTURE §7): DuckDB and SQLite run in our process, and what
    /// hides a table there is read from the connection as a result starts. The same script with and without that read: what
    /// the open transaction wrote, sees of another connection's commit, and leaves after its end is the same, and an aborted one
    /// (DuckDB) stays aborted until it is rolled back.
    /// </summary>
    [Theory]
    [InlineData("duckdb", "COMMIT")]
    [InlineData("duckdb", "ROLLBACK")]
    [InlineData("sqlite", "COMMIT")]
    [InlineData("sqlite", "ROLLBACK")]
    public void Reading_the_connections_own_state_leaves_a_transaction_as_it_was(string engine, string end)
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
                    using var cmd = c.CreateCommand();
                    cmd.CommandText = sql;
                    try
                    {
                        using var r = cmd.ExecuteReader();
                        if (r.FieldCount == 0) return;
                        var columns = provider.ColumnSchema(r);
                        if (reads && c == mine)
                            try { provider.OriginScope(c, columns, sql, null); }
                            catch (DbException) { /* the result is refused */ }
                        var rows = new List<string>();
                        while (r.Read()) rows.Add(string.Join(",", Enumerable.Range(0, r.FieldCount).Select(r.GetValue)));
                        log.Add(string.Join(" / ", rows));
                    }
                    catch (DbException e) { log.Add(e.Message.Split('\n')[0]); }
                }
                foreach (var sql in new[] { "CREATE TABLE t (id INTEGER PRIMARY KEY, a INTEGER)", "CREATE TABLE u (id INTEGER PRIMARY KEY)", "INSERT INTO t VALUES (1, 1)" }.Concat(duck ? [] : new[] { "PRAGMA journal_mode = WAL" })) Run(mine, sql);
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

    [Fact]
    public void Sqlite_a_result_without_a_table_asks_the_file_nothing()
    {
        // A closed connection: anything it asked would throw. (On a locked file each question waits its whole busy time.)
        using var closed = new SqliteConnection("Data Source=:memory:");
        Assert.Null(new Querithm.Providers.Sqlite.SqliteProvider().OriginScope(closed, [], "SELECT 1", null));
    }
}
