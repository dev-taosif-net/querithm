using Apache.Arrow;
using Querithm.Contract;
using Querithm.Core;

namespace Querithm.Tests.FileEngines;

/// <summary>
/// Completion Phase 2 slice 1b: Find usages and Rename on SQLite and DuckDB files over the real RPC surface. SQLite rewrites
/// its views and triggers on ALTER TABLE … RENAME itself, so the script is the ALTER alone; DuckDB leaves them broken, so
/// the script creates them again from their rewritten text. Each script runs, and what read the old name works after it.
/// </summary>
public class FileEngineRefactorTests
{
    const string SqliteSetup = """
        CREATE TABLE orders (id INTEGER PRIMARY KEY, customer_id INTEGER, amount REAL);
        CREATE TABLE customers (id INTEGER PRIMARY KEY, name TEXT);
        CREATE VIEW v_big AS SELECT id, amount FROM orders WHERE amount > 10;
        CREATE VIEW v_names AS SELECT name FROM customers;
        CREATE TRIGGER trg_amount AFTER UPDATE OF amount ON orders BEGIN UPDATE customers SET name = name || '!' WHERE id = NEW.customer_id; END;
        INSERT INTO orders VALUES (1, 1, 20), (2, 1, 5);
        INSERT INTO customers VALUES (1, 'a');
        """;

    const string DuckDbSetup = """
        CREATE TABLE orders (id INTEGER PRIMARY KEY, customer_id INTEGER, amount DOUBLE);
        CREATE TABLE customers (id INTEGER PRIMARY KEY, name VARCHAR);
        CREATE VIEW v_big AS SELECT id, amount AS amount FROM orders WHERE amount > 10;
        CREATE VIEW v_top AS SELECT max(amount) AS m FROM v_big;
        CREATE VIEW v_names AS SELECT name FROM customers;
        CREATE MACRO big_count(lim) AS (SELECT count(*) FROM orders WHERE amount > lim);
        INSERT INTO orders VALUES (1, 1, 20), (2, 1, 5);
        INSERT INTO customers VALUES (1, 'a');
        """;

    static long Long(RecordBatch b, int column = 0) => b.Column(column) switch
    {
        Int64Array i => i.GetValue(0)!.Value,
        Int32Array i => i.GetValue(0)!.Value,
        DoubleArray d => (long)d.GetValue(0)!.Value,
        StringArray t => long.Parse(t.GetString(0), System.Globalization.CultureInfo.InvariantCulture), // SQLite's dynamic values
        var a => throw new InvalidOperationException(a.GetType().Name),
    };

    // ---------------------------------------------------------------------------------------------- SQLite

    static async Task<(SqliteHost H, string Sid)> SqliteAsync()
    {
        var h = new SqliteHost();
        var path = h.NewDatabase(setup: SqliteSetup);
        var (p, sid) = await h.OpenFileAsync(path, FileAccessMode.ReadWrite);
        await h.Rpc.MetaRefresh(new RefreshParams { ProfileId = p.Id, Database = "main", SessionId = sid, Full = true });
        await h.Services.Metadata.WaitAsync(p.Id, "main", sid).WaitAsync(TestTime.Of(TimeSpan.FromSeconds(10)));
        var snap = await h.Rpc.MetaSnapshot(new SnapshotParams { ProfileId = p.Id, Database = "main", SessionId = sid });
        Assert.Contains(snap.Objects, o => o.Name == "trg_amount");
        return (h, sid);
    }

    [Fact]
    public async Task Sqlite_finds_a_column_in_views_triggers_and_tabs()
    {
        var (h, sid) = await SqliteAsync();
        await using var _ = h;
        Assert.True((await h.Rpc.SessionCapabilities(new SessionRef { SessionId = sid })).References.Available);
        var r = await h.Rpc.RefactorFindUsages(new FindUsagesParams
        {
            SessionId = sid, Target = new RefactorTarget { Kind = RefactorKind.Column, Schema = "main", Name = "orders", Column = "amount" },
            Tabs = [new OpenTabText { TabId = "t1", Title = "Query 1", Text = "SELECT AMOUNT FROM Orders; SELECT 'amount'" }],
        });
        var where = r.Hits.Select(x => x.Object?.Name ?? x.TabId).ToHashSet();
        Assert.Equal(["t1", "trg_amount", "v_big"], where.Order());
        Assert.Single(r.Hits, x => x.TabId == "t1");
        Assert.Single(r.Hits, x => x.Object?.Name == "trg_amount"); // UPDATE OF amount … ON orders
        Assert.All(r.Hits, x => Assert.Equal(UsageConfidence.Exact, x.Confidence));
        // SQLite rewrites both itself.
        Assert.Equal(["trg_amount", "v_big"], r.ServerUpdated.Select(o => o.Name).Order());
        // What is under the cursor in a tab.
        var at = await h.Rpc.RefactorSymbolAt(new SymbolAtParams { SessionId = sid, Dialect = Dialect.Sqlite, Text = "SELECT o.amount FROM orders o", Offset = 10 });
        Assert.Equal(("orders", "amount"), (at.Target!.Name, at.Target.Column));
    }

    [Fact]
    public async Task Sqlite_renames_a_column_and_its_views_and_triggers_follow()
    {
        var (h, sid) = await SqliteAsync();
        await using var _ = h;
        var preview = await h.Rpc.RefactorPreviewRename(new RenameParams
        {
            SessionId = sid, Target = new RefactorTarget { Kind = RefactorKind.Column, Schema = "main", Name = "orders", Column = "amount" }, NewName = "total",
        });
        Assert.Contains("ALTER TABLE \"main\".\"orders\" RENAME COLUMN \"amount\" TO \"total\";", preview.Sql);
        Assert.DoesNotContain("CREATE VIEW", preview.Sql); // SQLite rewrites v_big and trg_amount itself
        Assert.All(preview.Objects, o => Assert.True(o.ServerUpdated));
        Assert.True(preview.Transactional);
        Assert.Contains(preview.Warnings, w => w.Contains("output column amount of each becomes total"));
        var (done, _, id) = await h.RunAsync(sid, preview.Sql);
        Assert.True(done.Error == null, $"{done.Error?.Message}\n{string.Join("\n", h.Messages(id))}\n{preview.Sql}");
        var (check, batches, _) = await h.RunAsync(sid, "UPDATE orders SET total = 30 WHERE id = 2; SELECT count(*) FROM v_big WHERE total > 10; SELECT name FROM customers");
        Assert.Null(check.Error);
        Assert.Equal(2, Long(batches[0]));
        Assert.Equal("a!", ((StringArray)batches[1].Column(0)).GetString(0)); // the trigger ran on the renamed column
    }

    [Fact]
    public async Task Sqlite_renames_a_table_and_a_tab_follows()
    {
        var (h, sid) = await SqliteAsync();
        await using var _ = h;
        const string tab = "SELECT o.id FROM orders o JOIN customers c ON c.id = o.customer_id";
        var preview = await h.Rpc.RefactorPreviewRename(new RenameParams
        {
            SessionId = sid, Target = new RefactorTarget { Kind = RefactorKind.Table, Schema = "main", Name = "orders" }, NewName = "sales",
            Tabs = [new OpenTabText { TabId = "t1", Title = "Query 1", Text = tab }],
        });
        Assert.Contains("ALTER TABLE \"main\".\"orders\" RENAME TO \"sales\";", preview.Sql);
        var edit = Assert.Single(Assert.Single(preview.Tabs).Edits);
        Assert.Equal((tab.IndexOf("orders", StringComparison.Ordinal), "sales"), (edit.Offset, edit.Text));
        var (done, _, id) = await h.RunAsync(sid, preview.Sql);
        Assert.True(done.Error == null, $"{done.Error?.Message}\n{string.Join("\n", h.Messages(id))}");
        var (check, batches, _) = await h.RunAsync(sid, "SELECT count(*) FROM v_big; SELECT sql FROM sqlite_schema WHERE name = 'trg_amount'");
        Assert.Null(check.Error);
        Assert.Equal(1, Long(batches[0]));
        Assert.Contains("\"sales\"", ((StringArray)batches[1].Column(0)).GetString(0));
    }

    [Fact]
    public async Task Sqlite_refuses_a_table_rename_that_changes_only_case()
    {
        // Review of slice 1b: SQLite 3.53 says "there is already another table … with this name"; the preview says why first.
        var (h, sid) = await SqliteAsync();
        await using var _ = h;
        var ex = await Assert.ThrowsAsync<QuerithmException>(() => h.Rpc.RefactorPreviewRename(new RenameParams
        {
            SessionId = sid, Target = new RefactorTarget { Kind = RefactorKind.Table, Schema = "main", Name = "orders" }, NewName = "Orders",
        }));
        Assert.Equal("refactorConflict", ex.Code);
        Assert.Contains("differs only in case", ex.Message);
        // A column may change case: SQLite accepts it.
        var preview = await h.Rpc.RefactorPreviewRename(new RenameParams
        {
            SessionId = sid, Target = new RefactorTarget { Kind = RefactorKind.Column, Schema = "main", Name = "orders", Column = "amount" }, NewName = "Amount",
        });
        var (done, _, _) = await h.RunAsync(sid, preview.Sql);
        Assert.True(done.Error == null, done.Error?.Message);
    }

    [Fact]
    public async Task Sqlite_cannot_rename_a_view_and_says_so()
    {
        var (h, sid) = await SqliteAsync();
        await using var _ = h;
        var ex = await Assert.ThrowsAsync<QuerithmException>(() => h.Rpc.RefactorPreviewRename(new RenameParams
        {
            SessionId = sid, Target = new RefactorTarget { Kind = RefactorKind.View, Schema = "main", Name = "v_big" }, NewName = "v_large",
        }));
        Assert.Equal("refactorUnsupported", ex.Code);
        Assert.Contains("SQLite cannot rename a view", ex.Message);
        // Find usages of the view still works.
        var r = await h.Rpc.RefactorFindUsages(new FindUsagesParams
        {
            SessionId = sid, Target = new RefactorTarget { Kind = RefactorKind.View, Schema = "main", Name = "v_big" },
            Tabs = [new OpenTabText { TabId = "t1", Title = "Query 1", Text = "SELECT * FROM v_big" }],
        });
        Assert.Contains(r.Hits, x => x.TabId == "t1");
    }

    // ---------------------------------------------------------------------------------------------- DuckDB

    static async Task<(DuckDbHost H, string Sid)> DuckDbAsync(string extra = "")
    {
        var h = new DuckDbHost();
        var path = h.NewDatabase("shop.duckdb", DuckDbSetup + extra);
        var (p, sid) = await h.OpenFileAsync(path, FileAccessMode.ReadWrite);
        await h.Rpc.MetaRefresh(new RefreshParams { ProfileId = p.Id, Database = "shop", SessionId = sid, Full = true });
        await h.Services.Metadata.WaitAsync(p.Id, "shop", sid).WaitAsync(TestTime.Of(TimeSpan.FromSeconds(10)));
        var snap = await h.Rpc.MetaSnapshot(new SnapshotParams { ProfileId = p.Id, Database = "shop", SessionId = sid });
        Assert.Contains(snap.Objects, o => o.Name == "big_count");
        return (h, sid);
    }

    [Fact]
    public async Task Duckdb_finds_a_column_in_views_macros_and_tabs()
    {
        var (h, sid) = await DuckDbAsync();
        await using var _ = h;
        Assert.True((await h.Rpc.SessionCapabilities(new SessionRef { SessionId = sid })).References.Available);
        var r = await h.Rpc.RefactorFindUsages(new FindUsagesParams
        {
            SessionId = sid, Target = new RefactorTarget { Kind = RefactorKind.Column, Schema = "main", Name = "orders", Column = "amount" },
            Tabs = [new OpenTabText { TabId = "t1", Title = "Query 1", Text = "SELECT \"Amount\" FROM orders" }],
        });
        // v_top reads v_big's amount, not the table's.
        Assert.Equal(["big_count", "t1", "v_big"], r.Hits.Select(x => x.Object?.Name ?? x.TabId).ToHashSet().Order());
        Assert.Empty(r.ServerUpdated);
    }

    [Fact]
    public async Task Duckdb_renames_a_table_recreates_its_views_and_leaves_its_macros_with_a_warning()
    {
        var (h, sid) = await DuckDbAsync();
        await using var _ = h;
        var preview = await h.Rpc.RefactorPreviewRename(new RenameParams
        {
            SessionId = sid, Target = new RefactorTarget { Kind = RefactorKind.Table, Schema = "main", Name = "orders" }, NewName = "sales",
        });
        Assert.Contains("ALTER TABLE \"main\".\"orders\" RENAME TO \"sales\";", preview.Sql);
        Assert.Contains("CREATE OR REPLACE VIEW", preview.Sql);
        // Review of slice 1b: DuckDB gives no parameter defaults back, so a macro is not rebuilt; the preview names it.
        Assert.DoesNotContain("MACRO", preview.Sql);
        Assert.Contains(preview.Warnings, w => w.Contains("main.big_count reads the old name") && w.Contains("parameter defaults"));
        var macro = Assert.Single(preview.Objects, o => o.Object.Name == "big_count");
        Assert.Contains("FROM sales", macro.After);
        // Review of slice 1b: the dialog shows a left-out macro without hit checkboxes (they would change nothing).
        Assert.True(macro.NotInScript);
        Assert.All(preview.Objects.Where(o => o.Object.Kind == ObjectKind.View), o => Assert.False(o.NotInScript));
        // A primary key alone does not block the rename: no index line (review of slice 1b).
        Assert.DoesNotContain(preview.Warnings, w => w.Contains("index"));
        var (done, _, id) = await h.RunAsync(sid, preview.Sql);
        Assert.True(done.Error == null, $"{done.Error?.Message}\n{string.Join("\n", h.Messages(id))}\n{preview.Sql}");
        var (check, batches, _) = await h.RunAsync(sid, "SELECT count(*) FROM v_big; SELECT m FROM v_top");
        Assert.True(check.Error == null, check.Error?.Message);
        Assert.Equal(1, Long(batches[0]));
        Assert.Equal(20, Long(batches[1]));
        // As the warning says, the macro fails until the user creates it again.
        Assert.NotNull((await h.RunAsync(sid, "SELECT big_count(1)")).Item1.Error);
    }

    [Fact]
    public async Task Duckdb_refuses_a_rename_where_a_recreated_view_calls_a_left_out_macro()
    {
        // Review 1b rounds 2–3: DuckDB checks the macros a view calls when the view is created again, so the view would
        // fail; rebuilding the macro could drop its defaults or other overloads. The preview refuses with the reason.
        var (h, sid) = await DuckDbAsync("CREATE VIEW v_calls AS SELECT big_count(1) AS n, id FROM orders;");
        await using var _ = h;
        var ex = await Assert.ThrowsAsync<QuerithmException>(() => h.Rpc.RefactorPreviewRename(new RenameParams
        {
            SessionId = sid, Target = new RefactorTarget { Kind = RefactorKind.Table, Schema = "main", Name = "orders" }, NewName = "sales",
        }));
        Assert.Equal("refactorUnsupported", ex.Code);
        Assert.Contains("main.v_calls calls the macro main.big_count", ex.Message);
        // Nothing changed.
        var (check, batches, _) = await h.RunAsync(sid, "SELECT max(n) FROM v_calls");
        Assert.True(check.Error == null, check.Error?.Message);
        Assert.Equal(2, Long(batches[0]));
    }

    [Fact]
    public async Task Duckdb_renames_a_view_and_recreates_the_view_that_reads_it()
    {
        var (h, sid) = await DuckDbAsync();
        await using var _ = h;
        var preview = await h.Rpc.RefactorPreviewRename(new RenameParams
        {
            SessionId = sid, Target = new RefactorTarget { Kind = RefactorKind.View, Schema = "main", Name = "v_big" }, NewName = "v_large",
        });
        Assert.Contains("ALTER VIEW \"main\".\"v_big\" RENAME TO \"v_large\";", preview.Sql);
        Assert.Contains(preview.Objects, o => o.Object.Name == "v_top" && !o.ServerUpdated);
        var (done, _, id) = await h.RunAsync(sid, preview.Sql);
        Assert.True(done.Error == null, $"{done.Error?.Message}\n{string.Join("\n", h.Messages(id))}\n{preview.Sql}");
        var (check, batches, _) = await h.RunAsync(sid, "SELECT m FROM v_top; SELECT count(*) FROM v_large");
        Assert.True(check.Error == null, check.Error?.Message);
        Assert.Equal(20, Long(batches[0]));
    }

    [Fact]
    public async Task Duckdb_renames_a_column_and_the_view_keeps_working()
    {
        var (h, sid) = await DuckDbAsync();
        await using var _ = h;
        var preview = await h.Rpc.RefactorPreviewRename(new RenameParams
        {
            SessionId = sid, Target = new RefactorTarget { Kind = RefactorKind.Column, Schema = "main", Name = "orders", Column = "amount" }, NewName = "total",
        });
        Assert.Contains("RENAME COLUMN \"amount\" TO \"total\"", preview.Sql);
        // v_big names its item (amount AS amount): nothing to keep, so no line about output columns.
        Assert.DoesNotContain(preview.Warnings, w => w.Contains("without an alias"));
        var (done, _, id) = await h.RunAsync(sid, preview.Sql);
        Assert.True(done.Error == null, $"{done.Error?.Message}\n{string.Join("\n", h.Messages(id))}\n{preview.Sql}");
        // v_big names its output column (AS amount), so v_top, which reads it, still works.
        var (check, batches, _) = await h.RunAsync(sid, "SELECT m FROM v_top");
        Assert.True(check.Error == null, check.Error?.Message);
        Assert.Equal(20, Long(batches[0]));
    }

    [Fact]
    public async Task Duckdb_a_column_rename_keeps_the_output_column_another_view_reads()
    {
        // Review of slice 1b: v_plain selects amount without an alias; created again as SELECT total, its output column
        // would be total and v_sum, which reads amount from it, would break. The script writes total AS amount there.
        var (h, sid) = await DuckDbAsync("CREATE VIEW v_plain AS SELECT id, amount FROM orders; CREATE VIEW v_sum AS SELECT sum(amount) AS s FROM v_plain;");
        await using var _ = h;
        var preview = await h.Rpc.RefactorPreviewRename(new RenameParams
        {
            SessionId = sid, Target = new RefactorTarget { Kind = RefactorKind.Column, Schema = "main", Name = "orders", Column = "amount" }, NewName = "total",
        });
        Assert.Contains("SELECT id, total AS amount FROM orders", Assert.Single(preview.Objects, o => o.Object.Name == "v_plain").After);
        // v_big names its item already (amount AS amount): renamed alone, and its WHERE is no select item.
        Assert.Contains("SELECT id, total AS amount FROM orders WHERE", Assert.Single(preview.Objects, o => o.Object.Name == "v_big").After);
        Assert.Contains(preview.Warnings, w => w.StartsWith("main.v_plain selects amount without an alias") && w.Contains("total AS amount"));
        var (done, _, id) = await h.RunAsync(sid, preview.Sql);
        Assert.True(done.Error == null, $"{done.Error?.Message}\n{string.Join("\n", h.Messages(id))}\n{preview.Sql}");
        var (check, batches, _) = await h.RunAsync(sid, "SELECT s FROM v_sum; SELECT max(total) FROM orders");
        Assert.True(check.Error == null, check.Error?.Message);
        Assert.Equal(25, Long(batches[0]));
        Assert.Equal(20, Long(batches[1]));
    }

    /// <summary>
    /// OPEN-ITEMS 2026-12-07: the review lines name only the views they are about. "Check what reads it" names a view with a
    /// select-list item left without an alias (a derived table under *), not one whose hit is only in WHERE (v_big) or that
    /// got its aliases; "keeps the name" skips a view whose column list names its output and a union whose bare item is in a
    /// later branch. The script still runs.
    /// </summary>
    [Fact]
    public async Task Duckdb_the_rename_review_lines_name_only_the_views_they_are_about()
    {
        var (h, sid) = await DuckDbAsync("""
            CREATE VIEW v_cols (i, a) AS SELECT id, amount FROM orders;
            CREATE VIEW v_star AS SELECT * FROM (SELECT id, amount FROM orders) d;
            CREATE VIEW v_later AS SELECT id AS x FROM orders UNION ALL SELECT amount FROM orders;
            CREATE VIEW v_own AS SELECT id, amount FROM orders;
            """);
        await using var _ = h;
        var preview = await h.Rpc.RefactorPreviewRename(new RenameParams
        {
            SessionId = sid, Target = new RefactorTarget { Kind = RefactorKind.Column, Schema = "main", Name = "orders", Column = "amount" }, NewName = "total",
        });
        var check = preview.Warnings.Where(w => w.Contains("created again from the rewritten text", StringComparison.Ordinal)).ToList();
        Assert.Contains(check, w => w.Contains("main.v_star", StringComparison.Ordinal));
        foreach (var name in new[] { "main.v_big", "main.v_cols", "main.v_later", "main.v_own" })
            Assert.DoesNotContain(check, w => w.Contains(name, StringComparison.Ordinal));
        var kept = preview.Warnings.Where(w => w.Contains("without an alias", StringComparison.Ordinal)).ToList();
        Assert.Contains(kept, w => w.Contains("main.v_own", StringComparison.Ordinal));
        Assert.DoesNotContain(kept, w => w.Contains("main.v_cols", StringComparison.Ordinal) || w.Contains("main.v_later", StringComparison.Ordinal));
        var (done, _, id) = await h.RunAsync(sid, preview.Sql);
        Assert.True(done.Error == null, $"{done.Error?.Message}\n{string.Join("\n", h.Messages(id))}\n{preview.Sql}");
    }

    [Fact]
    public async Task Duckdb_a_preview_shows_every_overload_of_a_left_out_macro()
    {
        // Review of slice 1b: the definition held one overload only (GetDefinitionsAsync's DistinctBy).
        var (h, sid) = await DuckDbAsync("""
            CREATE MACRO order_sum(lim) AS (SELECT sum(amount) FROM orders WHERE amount > lim),
                                  (lim, cap) AS (SELECT sum(amount) FROM orders WHERE amount BETWEEN lim AND cap);
            """);
        await using var _ = h;
        var preview = await h.Rpc.RefactorPreviewRename(new RenameParams
        {
            SessionId = sid, Target = new RefactorTarget { Kind = RefactorKind.Table, Schema = "main", Name = "orders" }, NewName = "sales",
        });
        var macro = Assert.Single(preview.Objects, o => o.Object.Name == "order_sum");
        Assert.True(macro.NotInScript);
        Assert.Contains("(lim) AS ((SELECT sum(amount) FROM sales", macro.After);
        Assert.Contains("(lim, cap) AS ((SELECT sum(amount) FROM sales", macro.After);
        Assert.Equal(2, macro.Hits.Length);
    }

    [Fact]
    public async Task Duckdb_a_macro_with_only_possible_hits_is_left_out_and_not_counted_for_ticking()
    {
        // Review of 2026-12-07: "not in the script" follows the kind, not the ticks; its possible hits have no checkbox, so
        // the line that asks to tick possible references does not count them.
        var (h, sid) = await DuckDbAsync("CREATE MACRO poss() AS TABLE (WITH c AS (SELECT * FROM range(3)) SELECT amount FROM orders, c);"); // c's columns are unknown: possible
        await using var _ = h;
        var preview = await h.Rpc.RefactorPreviewRename(new RenameParams
        {
            SessionId = sid, Target = new RefactorTarget { Kind = RefactorKind.Column, Schema = "main", Name = "orders", Column = "amount" }, NewName = "total",
        });
        var macro = Assert.Single(preview.Objects, o => o.Object.Name == "poss");
        Assert.All(macro.Hits, x => Assert.Equal(UsageConfidence.Possible, x.Confidence));
        Assert.True(macro.NotInScript);
        Assert.DoesNotContain(preview.Warnings, w => w.Contains("possible reference(s) are left"));
        Assert.Contains(preview.Warnings, w => w.StartsWith("main.poss may read the old name"));
    }

    [Fact]
    public async Task Duckdb_a_union_view_ordered_by_the_column_is_created_again_and_works()
    {
        // Review of 2026-12-07: a set operation's ORDER BY names output columns; the script that recreates such a view must
        // run and the view keep working (DuckDB's finder does not report that ORDER BY; MySQL's and Oracle's do, and there
        // the view is renamed throughout: RenameOutputColumnTests).
        var (h, sid) = await DuckDbAsync("CREATE VIEW v_u AS SELECT amount FROM orders UNION ALL SELECT amount FROM orders ORDER BY amount;");
        await using var _ = h;
        var preview = await h.Rpc.RefactorPreviewRename(new RenameParams
        {
            SessionId = sid, Target = new RefactorTarget { Kind = RefactorKind.Column, Schema = "main", Name = "orders", Column = "amount" }, NewName = "total",
        });
        var (done, _, id) = await h.RunAsync(sid, preview.Sql);
        Assert.True(done.Error == null, $"{done.Error?.Message}\n{string.Join("\n", h.Messages(id))}\n{preview.Sql}");
        var (check, batches, _) = await h.RunAsync(sid, "SELECT max(amount) FROM v_u");
        Assert.True(check.Error == null, check.Error?.Message);
        Assert.Equal(20, Long(batches[0]));
    }

    [Fact]
    public async Task Duckdb_a_union_by_name_view_keeps_one_column()
    {
        // Review of 2026-12-07: BY NAME matches the branches by name; `total AS amount` on one branch and `*` (now total) on
        // the other gave two half-empty columns. Such a view is renamed throughout instead: one column, total.
        var (h, sid) = await DuckDbAsync("CREATE VIEW v_bn AS SELECT id, amount FROM orders WHERE id < 2 UNION ALL BY NAME SELECT * EXCLUDE (customer_id) FROM orders WHERE id >= 2;");
        await using var _ = h;
        var preview = await h.Rpc.RefactorPreviewRename(new RenameParams
        {
            SessionId = sid, Target = new RefactorTarget { Kind = RefactorKind.Column, Schema = "main", Name = "orders", Column = "amount" }, NewName = "total",
        });
        Assert.DoesNotContain(" AS amount", Assert.Single(preview.Objects, o => o.Object.Name == "v_bn").After);
        var (done, _, id) = await h.RunAsync(sid, preview.Sql);
        Assert.True(done.Error == null, $"{done.Error?.Message}\n{string.Join("\n", h.Messages(id))}\n{preview.Sql}");
        var (check, batches, _) = await h.RunAsync(sid, "SELECT count(*) FROM v_bn WHERE total IS NOT NULL");
        Assert.True(check.Error == null, check.Error?.Message);
        Assert.Equal(2, Long(batches[0]));
    }

    [Fact]
    public async Task Duckdb_a_view_that_passes_the_column_on_through_star_gets_a_review_line()
    {
        // Review of 2026-12-07: an item inside a derived table gets no alias (the rename follows such columns outward), so
        // a SELECT * over it names its output column by the new name: the preview says to check that view.
        var (h, sid) = await DuckDbAsync("CREATE VIEW v_star AS SELECT * FROM (SELECT id, amount FROM orders) d;");
        await using var _ = h;
        var preview = await h.Rpc.RefactorPreviewRename(new RenameParams
        {
            SessionId = sid, Target = new RefactorTarget { Kind = RefactorKind.Column, Schema = "main", Name = "orders", Column = "amount" }, NewName = "total",
        });
        Assert.Contains(preview.Warnings, w => w.Contains("main.v_star") && w.Contains("created again from the rewritten text") && w.Contains("now named total"));
    }

    [Fact]
    public async Task Duckdb_a_unique_constraint_gets_no_index_line_and_the_rename_runs()
    {
        // Review of slice 1b: the snapshot lists UNIQUE constraints with the indexes; only CREATE INDEX blocks the rename.
        var (h, sid) = await DuckDbAsync("CREATE TABLE coupons (id INTEGER, code VARCHAR, UNIQUE (code)); INSERT INTO coupons VALUES (1, 'a');");
        await using var _ = h;
        var preview = await h.Rpc.RefactorPreviewRename(new RenameParams
        {
            SessionId = sid, Target = new RefactorTarget { Kind = RefactorKind.Table, Schema = "main", Name = "coupons" }, NewName = "vouchers",
        });
        Assert.DoesNotContain(preview.Warnings, w => w.Contains("index", StringComparison.OrdinalIgnoreCase));
        var (done, _, id) = await h.RunAsync(sid, preview.Sql);
        Assert.True(done.Error == null, $"{done.Error?.Message}\n{string.Join("\n", h.Messages(id))}\n{preview.Sql}");
        var (check, batches, _) = await h.RunAsync(sid, "SELECT count(*) FROM vouchers");
        Assert.True(check.Error == null, check.Error?.Message);
        Assert.Equal(1, Long(batches[0]));
    }

    [Fact]
    public async Task Duckdb_warns_that_a_foreign_key_blocks_the_rename_and_the_failed_script_changes_nothing()
    {
        var (h, sid) = await DuckDbAsync("CREATE TABLE refunds (id INTEGER, order_id INTEGER REFERENCES orders (id));");
        await using var _ = h;
        var preview = await h.Rpc.RefactorPreviewRename(new RenameParams
        {
            SessionId = sid, Target = new RefactorTarget { Kind = RefactorKind.Table, Schema = "main", Name = "orders" }, NewName = "sales",
        });
        Assert.Contains(preview.Warnings, w => w.Contains("refunds") && w.Contains("foreign key"));
        var (done, _, _) = await h.RunAsync(sid, preview.Sql);
        Assert.NotNull(done.Error);
        await h.RunAsync(sid, "ROLLBACK");
        var (check, batches, _) = await h.RunAsync(sid, "SELECT count(*) FROM orders; SELECT count(*) FROM v_big");
        Assert.True(check.Error == null, check.Error?.Message);
        Assert.Equal(2, Long(batches[0]));
    }

    [Fact]
    public async Task Duckdb_names_the_index_that_blocks_a_table_rename()
    {
        var (h, sid) = await DuckDbAsync("CREATE INDEX ix_orders_customer ON orders (customer_id);");
        await using var _ = h;
        var preview = await h.Rpc.RefactorPreviewRename(new RenameParams
        {
            SessionId = sid, Target = new RefactorTarget { Kind = RefactorKind.Table, Schema = "main", Name = "orders" }, NewName = "sales",
        });
        Assert.Contains(preview.Warnings, w => w.Contains("ix_orders_customer") && w.Contains("CREATE INDEX"));
        var (done, _, _) = await h.RunAsync(sid, preview.Sql);
        Assert.NotNull(done.Error); // as the line says: DuckDB refuses
        await h.RunAsync(sid, "ROLLBACK");
    }

    [Theory]
    [InlineData("sqlite")]
    [InlineData("duckdb")]
    public async Task A_column_of_a_view_cannot_be_renamed_and_the_preview_says_why(string engine)
    {
        // Review of slice 1b: RENAME COLUMN takes a table only on both engines; the preview refuses before any script.
        var target = new RefactorTarget { Kind = RefactorKind.Column, Schema = "main", Name = "v_big", Column = "amount" };
        QuerithmException ex;
        if (engine == "sqlite")
        {
            var (h, sid) = await SqliteAsync();
            await using var _ = h;
            ex = await Assert.ThrowsAsync<QuerithmException>(() => h.Rpc.RefactorPreviewRename(new RenameParams { SessionId = sid, Target = target, NewName = "total" }));
        }
        else
        {
            var (h, sid) = await DuckDbAsync();
            await using var _ = h;
            ex = await Assert.ThrowsAsync<QuerithmException>(() => h.Rpc.RefactorPreviewRename(new RenameParams { SessionId = sid, Target = target, NewName = "total" }));
        }
        Assert.Equal("refactorUnsupported", ex.Code);
        Assert.Contains("cannot rename a column of a view", ex.Message);
    }

    [Fact]
    public async Task Duckdb_cannot_rename_a_macro_and_says_so()
    {
        var (h, sid) = await DuckDbAsync();
        await using var _ = h;
        var ex = await Assert.ThrowsAsync<QuerithmException>(() => h.Rpc.RefactorPreviewRename(new RenameParams
        {
            SessionId = sid, Target = new RefactorTarget { Kind = RefactorKind.Function, Schema = "main", Name = "big_count" }, NewName = "count_big",
        }));
        Assert.Equal("refactorUnsupported", ex.Code);
        Assert.Contains("DuckDB cannot rename a macro", ex.Message);
    }
}
