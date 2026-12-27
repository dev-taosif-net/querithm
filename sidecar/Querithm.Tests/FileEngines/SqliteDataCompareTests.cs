using Apache.Arrow;
using Microsoft.Data.Sqlite;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core;
using Querithm.Core.Compare;
using Querithm.Core.Metadata;
using Querithm.Providers.Sqlite;
using Querithm.Providers.SqlServer;

namespace Querithm.Tests.FileEngines;

/// <summary>
/// Phase D1 data compare on SQLite files (temp-dir fixtures, plain <c>pnpm test</c>): keys are proven in each read's
/// snapshot before the first difference — unique, never NULL, not folded by a collation — values keep their storage
/// class through the compare and the sync script, and a SQLite side meets a typed engine only where its classes fit.
/// </summary>
public sealed class SqliteDataCompareTests
{
    sealed class Pair : IAsyncDisposable
    {
        public required SqliteHost H { get; init; }
        public required string SourcePath { get; init; }
        public required string TargetPath { get; init; }
        public required string Source { get; init; }
        public required string Target { get; init; }
        public ValueTask DisposeAsync() => H.DisposeAsync();
    }

    static async Task<Pair> OpenAsync(string source, string target, SqliteHost? host = null)
    {
        var h = host ?? new SqliteHost();
        var sp = h.NewDatabase("source.db", source);
        var tp = h.NewDatabase("target.db", target);
        var (spf, s) = await h.OpenFileAsync(sp, FileAccessMode.ReadOnly, grantId: "gs");
        var (tpf, t) = await h.OpenFileAsync(tp, FileAccessMode.ReadWrite, grantId: "gt");
        await RefreshAsync(h, spf.Id, s);
        await RefreshAsync(h, tpf.Id, t);
        return new Pair { H = h, SourcePath = sp, TargetPath = tp, Source = s, Target = t };
    }

    static async Task RefreshAsync(SqliteHost h, string profileId, string sid)
    {
        await h.Rpc.MetaRefresh(new RefreshParams { ProfileId = profileId, Database = "main", SessionId = sid, Full = true });
        await h.Services.Metadata.WaitAsync(profileId, "main", sid).WaitAsync(TestTime.Of(TimeSpan.FromSeconds(10)));
    }

    static async Task<(DataCompareStart Start, DataCompareProgressEvent Done)> CompareAsync(SqliteHost h, DataCompareParams p)
    {
        var start = await h.Rpc.DataCompareStart(p);
        var end = DateTime.UtcNow + TestTime.Of(TimeSpan.FromSeconds(30));
        DataCompareProgressEvent? done;
        while ((done = h.Notifier.Of<DataCompareProgressEvent>().FirstOrDefault(e => e.CompareId == start.CompareId && e.Done)) == null)
        {
            Assert.True(DateTime.UtcNow < end, "the compare did not finish");
            await Task.Delay(10);
        }
        return (start, done);
    }

    static Task<(DataCompareStart Start, DataCompareProgressEvent Done)> CompareAsync(Pair p, string table = "t", string[]? key = null, string? sourceQuery = null) =>
        CompareAsync(p.H, new DataCompareParams
        {
            Source = sourceQuery != null ? new DataCompareSide { SessionId = p.Source, Database = "main", Query = sourceQuery }
                                         : new DataCompareSide { SessionId = p.Source, Database = "main", Schema = "main", Table = table },
            Target = new DataCompareSide { SessionId = p.Target, Database = "main", Schema = "main", Table = table },
            Key = key,
        });

    /// <summary>The differences as the grid gets them: column name → values, one row per difference.</summary>
    static List<Dictionary<string, string?>> Diffs(SqliteHost h, string executionId)
    {
        var rows = new List<Dictionary<string, string?>>();
        foreach (var b in h.Frames.For(executionId).Where(f => f.Kind == 0x02).Select(f => TestHost.ReadBatch(f.Payload)))
            for (var r = 0; r < b.Length; r++)
                rows.Add(b.Schema.FieldsList.Select((f, i) => (f.Name, Value: (b.Column(i) as StringArray)?.GetString(r))).Where(x => !x.Name.StartsWith('_')).ToDictionary(x => x.Name, x => x.Value));
        return rows;
    }

    static object? Scalar(string path, string sql)
    {
        using var c = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    static async Task SyncAsync(Pair p, string compareId, bool delete = true)
    {
        var sync = await p.H.Rpc.DataCompareSyncSql(new DataSyncSqlParams { CompareId = compareId, Delete = delete });
        var done = (await p.H.RunAsync(p.Target, sync.Sql)).Done;
        Assert.True(done.Error == null, $"{done.Error?.Message}\n{sync.Sql}");
    }

    static async Task AssertIdenticalAsync(Pair p, string table = "t", string[]? key = null)
    {
        var (_, done) = await CompareAsync(p, table, key);
        Assert.Null(done.Error);
        Assert.Equal((0L, 0L, 0L), (done.Different, done.SourceOnly, done.TargetOnly));
    }

    /// <summary>
    /// OPEN-ITEMS 2026-12-09: a table that has columns named as the compare names its own (a class sibling, a target column, the
    /// kind) gave two fields one name, and the grid could take one for the other. The table's columns keep their names.
    /// </summary>
    [Fact]
    public async Task Columns_named_like_the_compares_own_keep_their_names_and_values()
    {
        const string table = "CREATE TABLE t (k, k__class TEXT, v, v__target TEXT, diff TEXT, _diff_kind TEXT, PRIMARY KEY (k)) WITHOUT ROWID;";
        await using var p = await OpenAsync(table + "INSERT INTO t VALUES (1, 'own', 7, 'mine', 'd', 'x');", table + "INSERT INTO t VALUES (1, 'other', '7', 'theirs', 'd', 'x');");
        var (start, done) = await CompareAsync(p);
        Assert.Null(done.Error);
        Assert.Equal(1L, done.Different);
        var batch = p.H.Frames.For(start.ExecutionId).Where(f => f.Kind == 0x02).Select(f => TestHost.ReadBatch(f.Payload)).First();
        var fields = batch.Schema.FieldsList;
        Assert.Equal(fields.Count, fields.Select(f => f.Name).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(["diff", "_diff_kind", "_diff_mask"], fields.Take(3).Select(f => f.Name));
        string? Text(Field f) => ((StringArray)batch.Column(fields.ToList().IndexOf(f))).GetString(0);
        Field Side(string name, string side) => fields.Single(f => f.Name == name && f.Metadata.GetValueOrDefault("q:diffSide") == side);
        Assert.Equal(("own", "mine"), (Text(Side("k__class", "source")), Text(Side("v__target", "source"))));
        // Every hidden class names its column, and that column is there once.
        foreach (var c in fields.Where(f => f.Metadata.GetValueOrDefault("q:hidden") == "class"))
            Assert.Equal("1", fields.Single(f => f.Name == c.Metadata["q:of"]).Metadata["q:dynamic"]);
        Assert.Equal("k__class_1", fields.Single(f => f.Metadata.GetValueOrDefault("q:of") == "k").Name);
    }

    [Fact]
    public async Task Rowid_alias_keys_compare_by_storage_class_and_the_sync_makes_the_target_equal()
    {
        await using var p = await OpenAsync(
            """
            CREATE TABLE t (id INTEGER PRIMARY KEY, v, b BLOB, r REAL);
            INSERT INTO t VALUES (1, 'a', x'00', 1.5), (2, 7, x'0102', 0.1), (3, '7', NULL, 1e300), (5, 'only source', x'', -0.0);
            """,
            """
            CREATE TABLE t (id INTEGER PRIMARY KEY, v, b BLOB, r REAL);
            INSERT INTO t VALUES (1, 'a', x'00', 1.5), (2, '7', x'0102', 0.1), (3, '7', x'FF', 1e300), (4, 'only target', NULL, NULL);
            """);
        var (start, done) = await CompareAsync(p);
        Assert.Null(done.Error);
        Assert.Equal((1L, 2L, 1L, 1L), (done.Identical, done.Different, done.SourceOnly, done.TargetOnly));
        Assert.Contains(start.Notes, n => n.Contains("one SQLite transaction", StringComparison.Ordinal));
        Assert.Contains(start.Notes, n => n.StartsWith("SQLite real values are equal within a relative", StringComparison.Ordinal));
        var diffs = Diffs(p.H, start.ExecutionId);
        // The grid shows each value as SQLite prints it, without the class it carries in the compare.
        var two = diffs.Single(d => d["id"] == "2");
        Assert.Equal(("7", "7"), (two["v"], two["v__target"]));
        // Each dynamic column carries the cells' storage classes in a hidden sibling, as a query result does (D0f):
        // the grid tells the integer 7 from the text '7'.
        var batch = p.H.Frames.For(start.ExecutionId).Where(f => f.Kind == 0x02).Select(f => TestHost.ReadBatch(f.Payload)).First();
        var row = Enumerable.Range(0, batch.Length).Single(r => (batch.Column(batch.Schema.GetFieldIndex("id")) as StringArray)!.GetString(r) == "2");
        byte ClassOf(string field) => (batch.Column(batch.Schema.GetFieldIndex(field)) as UInt8Array)!.GetValue(row)!.Value;
        Assert.Equal(((byte)StorageClass.Integer, (byte)StorageClass.Text), (ClassOf("v__class"), ClassOf("v__target__class")));
        Assert.Equal("class", batch.Schema.GetFieldByName("v__class").Metadata["q:hidden"]);
        Assert.Equal("1", batch.Schema.GetFieldByName("v").Metadata["q:dynamic"]);
        Assert.Equal("0xFF", diffs.Single(d => d["id"] == "3")["b__target"]);

        await SyncAsync(p, start.CompareId);
        Assert.Equal("integer", Scalar(p.TargetPath, "SELECT typeof(v) FROM t WHERE id = 2"));
        Assert.Equal("blob", Scalar(p.TargetPath, "SELECT typeof(b) FROM t WHERE id = 5"));
        Assert.Equal(0L, Scalar(p.TargetPath, "SELECT length(b) FROM t WHERE id = 5"));
        Assert.Equal("real", Scalar(p.TargetPath, "SELECT typeof(r) FROM t WHERE id = 5"));
        Assert.Equal(1e300, Scalar(p.TargetPath, "SELECT r FROM t WHERE id = 3"));
        await AssertIdenticalAsync(p);
        // The reads left no transaction open in either tab.
        foreach (var sid in new[] { p.Source, p.Target })
            Assert.Equal(TxState.None, (await p.H.Rpc.SessionStateGet(new SessionRef { SessionId = sid })).TxState);
    }

    [Fact]
    public async Task Composite_text_and_blob_keys_arrive_in_the_order_the_compare_reproduces()
    {
        // Code points above U+FFFF, upper before lower case, blobs of different lengths: SQLite's BINARY order is the merge's.
        const string Table = "CREATE TABLE t (k1 TEXT, k2 BLOB, v, PRIMARY KEY (k1, k2)) WITHOUT ROWID;";
        await using var p = await OpenAsync(
            Table + "INSERT INTO t VALUES ('B', x'01', 1), ('a', x'01', 2), ('a', x'0100', 3), ('😀', x'', 4), ('ﬀ', x'ff', 5);",
            Table + "INSERT INTO t VALUES ('B', x'01', 1), ('a', x'01', 20), ('a', x'0100', 3), ('😀', x'', 4), ('z', x'00', 6);");
        var (start, done) = await CompareAsync(p);
        Assert.Null(done.Error);
        Assert.Equal((3L, 1L, 1L, 1L), (done.Identical, done.Different, done.SourceOnly, done.TargetOnly));
        Assert.Equal(["k1", "k2"], start.Key.Select(k => k.Source));
        await SyncAsync(p, start.CompareId);
        await AssertIdenticalAsync(p);
    }

    [Fact]
    public async Task A_key_column_holding_null_is_refused_before_any_difference_and_one_without_is_proven()
    {
        // A nullable UNIQUE column, and INT PRIMARY KEY (not a rowid alias: SQLite lets it hold NULL).
        const string Table = "CREATE TABLE t (id INT PRIMARY KEY, u TEXT UNIQUE, v);";
        await using var p = await OpenAsync(Table + "INSERT INTO t VALUES (1, 'a', 1), (NULL, 'b', 2), (3, NULL, 3);", Table + "INSERT INTO t VALUES (1, 'a', 9);");
        foreach (var key in new[] { "id", "u" })
        {
            var (start, done) = await CompareAsync(p, key: [key]);
            Assert.Equal($"The source's key cannot match rows exactly: {key} is NULL in some rows, and a row with a NULL key cannot be matched. Choose key columns that are never NULL.", done.Error);
            Assert.Equal(0L, done.SourceRows); // refused before the first row
            Assert.Empty(Diffs(p.H, start.ExecutionId));
            await Assert.ThrowsAsync<QuerithmException>(() => p.H.Rpc.DataCompareSyncSql(new DataSyncSqlParams { CompareId = start.CompareId }));
        }
        // The same key on rows without NULLs is proven.
        await using var q = await OpenAsync(Table + "INSERT INTO t VALUES (1, 'a', 1), (2, 'b', 2);", Table + "INSERT INTO t VALUES (1, 'a', 9);");
        var (_, ok) = await CompareAsync(q, key: ["u"]);
        Assert.Null(ok.Error);
        Assert.Equal((1L, 1L), (ok.Different, ok.SourceOnly));
    }

    [Fact]
    public async Task A_key_no_constraint_proves_is_proven_by_its_rows_or_refused_when_they_repeat()
    {
        const string Table = "CREATE TABLE t (code TEXT NOT NULL, v);";
        await using var p = await OpenAsync(Table + "INSERT INTO t VALUES ('a', 1), ('b', 2);", Table + "INSERT INTO t VALUES ('a', 1), ('a', 2);");
        var (_, done) = await CompareAsync(p, key: ["code"]);
        Assert.Equal("The target's key cannot match rows exactly: (code) repeats in some rows, so it does not identify one row. Choose a primary key, a unique index, or columns whose values never repeat.", done.Error);
        // Text '1' and integer 1 are two keys (SQLite tells them apart); integer 1 and real 1.0 are one.
        await using var q = await OpenAsync("CREATE TABLE t (k NOT NULL, v); INSERT INTO t VALUES (1, 'int'), ('1', 'text');",
            "CREATE TABLE t (k NOT NULL, v); INSERT INTO t VALUES (1, 'int'), (1.0, 'real');");
        var (_, mixed) = await CompareAsync(q, key: ["k"]);
        Assert.Contains("(k) repeats in some rows", mixed.Error);
    }

    [Fact]
    public async Task A_text_key_under_a_folding_collation_is_refused_and_binary_or_numeric_ones_are_not()
    {
        await using var p = await OpenAsync(
            "CREATE TABLE t (k TEXT PRIMARY KEY COLLATE NOCASE, v) WITHOUT ROWID; INSERT INTO t VALUES ('a', 1);" +
            "CREATE TABLE n (k INTEGER NOT NULL UNIQUE COLLATE NOCASE, v); INSERT INTO n VALUES (1, 1);" +
            "CREATE TABLE b (k TEXT NOT NULL COLLATE BINARY, v); CREATE UNIQUE INDEX ub ON b (k COLLATE NOCASE); INSERT INTO b VALUES ('a', 1);",
            "CREATE TABLE t (k TEXT PRIMARY KEY COLLATE NOCASE, v) WITHOUT ROWID; INSERT INTO t VALUES ('A', 1);" +
            "CREATE TABLE n (k INTEGER NOT NULL UNIQUE COLLATE NOCASE, v); INSERT INTO n VALUES (1, 2);" +
            "CREATE TABLE b (k TEXT NOT NULL COLLATE BINARY, v); CREATE UNIQUE INDEX ub ON b (k COLLATE NOCASE); INSERT INTO b VALUES ('A', 1);");
        var (_, folded) = await CompareAsync(p, "t");
        Assert.Equal("The source's key cannot match rows exactly: k compares text with the NOCASE collation, under which different text can be one key; the compare matches keys by their exact text.", folded.Error);
        var (_, numbers) = await CompareAsync(p, "n", ["k"]);
        Assert.Null(numbers.Error);
        Assert.Equal(1L, numbers.Different);
        // A NOCASE unique index proves BINARY uniqueness, and the column itself matches by exact text.
        var (_, binary) = await CompareAsync(p, "b", ["k"]);
        Assert.Null(binary.Error);
        Assert.Equal((1L, 1L), (binary.SourceOnly, binary.TargetOnly));
    }

    [Fact]
    public async Task Mixed_storage_class_keys_order_as_sqlite_does_and_the_sync_keeps_each_class()
    {
        // An untyped key holding integers, reals, text and blobs: numbers by value, then text, then blobs.
        const string Table = "CREATE TABLE t (k PRIMARY KEY NOT NULL, v) WITHOUT ROWID;";
        await using var p = await OpenAsync(
            Table + "INSERT INTO t VALUES (-3, 'a'), (2.5, 'b'), (10, 'c'), ('1', 'd'), ('10', 'e'), (x'01', 'f'), (9223372036854775807, 'g'), (0.1, 'h');",
            Table + "INSERT INTO t VALUES (-3, 'a'), (2.5, 'B'), (1, 'not text'), ('10', 'e'), (x'0100', 'x');");
        var (start, done) = await CompareAsync(p);
        Assert.Null(done.Error);
        Assert.Equal((2L, 1L, 5L, 2L), (done.Identical, done.Different, done.SourceOnly, done.TargetOnly));
        await SyncAsync(p, start.CompareId);
        Assert.Equal("text", Scalar(p.TargetPath, "SELECT typeof(k) FROM t WHERE v = 'd'"));
        Assert.Equal("real", Scalar(p.TargetPath, "SELECT typeof(k) FROM t WHERE v = 'h'"));
        Assert.Equal(0.1, Scalar(p.TargetPath, "SELECT k FROM t WHERE v = 'h'"));
        Assert.Equal(9223372036854775807L, Scalar(p.TargetPath, "SELECT k FROM t WHERE v = 'g'"));
        Assert.Equal("blob", Scalar(p.TargetPath, "SELECT typeof(k) FROM t WHERE v = 'f'"));
        await AssertIdenticalAsync(p);
    }

    [Fact]
    public async Task A_real_key_beyond_2_to_the_53_beside_integers_is_refused_and_smaller_reals_are_not()
    {
        // 1234567890123456768.0 (a real) and 1234567890123456800 (an integer) are two keys to SQLite, one in round-trip text.
        const string Table = "CREATE TABLE t (k PRIMARY KEY NOT NULL, v) WITHOUT ROWID;";
        await using var p = await OpenAsync(Table + "INSERT INTO t VALUES (1234567890123456768.0, 'real'), (1, 'int');",
            Table + "INSERT INTO t VALUES (1234567890123456800, 'int'), (1, 'int');");
        var (start, done) = await CompareAsync(p);
        Assert.Equal("The source's key cannot match rows exactly: k holds reals of 2^53 (9,007,199,254,740,992) or more beside integers: their order against them cannot be read exactly. Choose another key.", done.Error);
        Assert.Empty(Diffs(p.H, start.ExecutionId));
        await using var q = await OpenAsync(Table + "INSERT INTO t VALUES (9007199254740991.0, 'real'), (1, 'int');", Table + "INSERT INTO t VALUES (1, 'int');");
        var (_, ok) = await CompareAsync(q);
        Assert.Null(ok.Error);
        Assert.Equal((1L, 1L), (ok.Identical, ok.SourceOnly));
    }

    [Fact]
    public async Task Integers_on_one_side_and_reals_beyond_2_to_the_53_on_the_other_are_refused()
    {
        // Each side alone is one class (no mix to refuse), but the merge would order the source's reals against the
        // target's integers: the second proof checks the pair before any row is compared.
        const string Table = "CREATE TABLE t (k PRIMARY KEY NOT NULL, v) WITHOUT ROWID;";
        await using var p = await OpenAsync(Table + "INSERT INTO t VALUES (1234567890123456768.0, 'real');",
            Table + "INSERT INTO t VALUES (1234567890123456800, 'int');");
        var (start, done) = await CompareAsync(p);
        Assert.Equal("The key cannot match rows exactly: key column k holds reals of 2^53 (9,007,199,254,740,992) or more on one side and integers on the other: their order against them cannot be read exactly. Choose another key.", done.Error);
        Assert.Empty(Diffs(p.H, start.ExecutionId));
        // A rowid alias holds integers without a scan: against big reals it is refused the same way.
        await using var q = await OpenAsync("CREATE TABLE t (k INTEGER PRIMARY KEY, v);INSERT INTO t VALUES (5, 'int');",
            Table + "INSERT INTO t VALUES (1234567890123456768.0, 'real');");
        var (_, alias) = await CompareAsync(q);
        Assert.Contains("on one side and integers on the other", alias.Error);
        // Reals on both sides order exactly against each other.
        await using var r = await OpenAsync(Table + "INSERT INTO t VALUES (1234567890123456768.0, 'a');", Table + "INSERT INTO t VALUES (1234567890123456768.0, 'b');");
        var (_, reals) = await CompareAsync(r);
        Assert.Null(reals.Error);
        Assert.Equal(1L, reals.Different);
    }

    [Fact]
    public async Task Columns_that_differ_only_in_case_pair_with_their_own_name()
    {
        // SQLite folds ASCII only: "été" and "Été" are two columns, and each compares with its namesake.
        const string Table = "CREATE TABLE t (id INTEGER PRIMARY KEY, \"été\" TEXT, \"Été\" TEXT);";
        await using var p = await OpenAsync(Table + "INSERT INTO t VALUES (1, 'a', 'B');", Table + "INSERT INTO t VALUES (1, 'a', 'b');");
        var (start, done) = await CompareAsync(p);
        Assert.Null(done.Error);
        Assert.Equal(["été", "Été"], start.Columns.Select(c => c.Target));
        Assert.Equal(1L, done.Different);
        var sync = await p.H.Rpc.DataCompareSyncSql(new DataSyncSqlParams { CompareId = start.CompareId });
        Assert.Contains("SET \"Été\" = 'B'", sync.Sql);
        Assert.Null((await p.H.RunAsync(p.Target, sync.Sql)).Done.Error);
        Assert.Equal(("a", "B"), ((string)Scalar(p.TargetPath, "SELECT \"été\" FROM t")!, (string)Scalar(p.TargetPath, "SELECT \"Été\" FROM t")!));
    }

    [Fact]
    public async Task A_query_side_proves_its_key_on_its_rows()
    {
        const string Table = "CREATE TABLE t (id INTEGER PRIMARY KEY, grp INTEGER NOT NULL, v);";
        await using var p = await OpenAsync(Table + "INSERT INTO t VALUES (1, 1, 'a'), (2, 1, 'b'), (3, 2, 'c');", Table + "INSERT INTO t VALUES (1, 1, 'a'), (2, 1, 'x');");
        var (_, ok) = await CompareAsync(p, key: ["id"], sourceQuery: "SELECT id, grp, v FROM t WHERE id < 3 ORDER BY v DESC; -- trailing");
        Assert.Null(ok.Error);
        Assert.Equal((1L, 1L, 0L), (ok.Identical, ok.Different, ok.SourceOnly));
        var (_, repeats) = await CompareAsync(p, key: ["grp"], sourceQuery: "SELECT grp, v FROM t");
        Assert.Equal("The source's key cannot match rows exactly: (grp) repeats in some rows, so it does not identify one row. Choose a primary key, a unique index, or columns whose values never repeat.", repeats.Error);
        var write = await Assert.ThrowsAsync<QuerithmException>(() => p.H.Rpc.DataCompareStart(new DataCompareParams
        {
            Source = new DataCompareSide { SessionId = p.Source, Database = "main", Query = "WITH x AS (SELECT 1) DELETE FROM t" },
            Target = new DataCompareSide { SessionId = p.Target, Database = "main", Schema = "main", Table = "t" }, Key = ["id"],
        }));
        Assert.Equal("The source query: A compared query must only read: it cannot insert, update or delete.", write.Message);
    }

    [Fact]
    public async Task Two_tables_of_one_file_compare_on_the_tabs_one_connection_in_one_snapshot()
    {
        await using var p = await OpenAsync("CREATE TABLE unused (x);",
            "CREATE TABLE orders (id INTEGER PRIMARY KEY, v); CREATE TABLE orders_archive (id INTEGER PRIMARY KEY, v);" +
            "INSERT INTO orders VALUES (1, 'a'), (2, 'b'), (3, 'c'); INSERT INTO orders_archive VALUES (1, 'a'), (2, 'B'), (4, 'd');");
        var (start, done) = await CompareAsync(p.H, new DataCompareParams
        {
            Source = new DataCompareSide { SessionId = p.Target, Database = "main", Schema = "main", Table = "orders" },
            Target = new DataCompareSide { SessionId = p.Target, Database = "main", Schema = "main", Table = "orders_archive" },
        });
        Assert.Null(done.Error);
        Assert.Equal((1L, 1L, 1L, 1L), (done.Identical, done.Different, done.SourceOnly, done.TargetOnly));
        Assert.Equal(TxState.None, (await p.H.Rpc.SessionStateGet(new SessionRef { SessionId = p.Target })).TxState);
        var sync = await p.H.Rpc.DataCompareSyncSql(new DataSyncSqlParams { CompareId = start.CompareId, Delete = true });
        Assert.Null((await p.H.RunAsync(p.Target, sync.Sql)).Done.Error);
        var (_, again) = await CompareAsync(p.H, new DataCompareParams
        {
            Source = new DataCompareSide { SessionId = p.Target, Database = "main", Schema = "main", Table = "orders" },
            Target = new DataCompareSide { SessionId = p.Target, Database = "main", Schema = "main", Table = "orders_archive" },
        });
        Assert.Equal((3L, 0L, 0L, 0L), (again.Identical, again.Different, again.SourceOnly, again.TargetOnly));
    }

    static DataCompareParams OneTab(string sid, string target, string? sourceQuery = null, string[]? key = null) => new()
    {
        Source = sourceQuery != null ? new DataCompareSide { SessionId = sid, Database = "main", Query = sourceQuery }
                                     : new DataCompareSide { SessionId = sid, Database = "main", Schema = "main", Table = "orders" },
        Target = new DataCompareSide { SessionId = sid, Database = "main", Schema = "main", Table = target }, Key = key,
    };

    const string OneFile = "CREATE TABLE orders (id INTEGER PRIMARY KEY, v); CREATE TABLE orders_copy (id INTEGER NOT NULL, v);" +
                           "INSERT INTO orders VALUES (1, 'a'), (2, 'b'); INSERT INTO orders_copy VALUES (1, 'a'), (1, 'again');";

    [Fact]
    public async Task On_one_tab_a_target_key_refused_ends_the_read_once_and_the_tab_is_usable()
    {
        await using var p = await OpenAsync("CREATE TABLE unused (x);", OneFile);
        var (_, done) = await CompareAsync(p.H, OneTab(p.Target, "orders_copy", key: ["id"]));
        Assert.StartsWith("The target's key cannot match rows exactly: (id) repeats in some rows", done.Error);
        Assert.Equal(TxState.None, (await p.H.Rpc.SessionStateGet(new SessionRef { SessionId = p.Target })).TxState);
        Assert.Null((await p.H.RunAsync(p.Target, "SELECT 1")).Done.Error);
    }

    [Fact]
    public async Task On_one_tab_cancel_stops_both_statements_and_the_tab_is_usable()
    {
        await using var p = await OpenAsync("CREATE TABLE unused (x);", OneFile);
        var start = await p.H.Rpc.DataCompareStart(OneTab(p.Target, "orders",
            "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 50000000) SELECT i AS id, 'a' AS v FROM n", ["id"]));
        await Task.Delay(300);
        await p.H.Rpc.DataCompareCancel(new DataCompareRef { CompareId = start.CompareId });
        var end = DateTime.UtcNow + TestTime.Of(TimeSpan.FromSeconds(10));
        DataCompareProgressEvent? done;
        while ((done = p.H.Notifier.Of<DataCompareProgressEvent>().FirstOrDefault(e => e.CompareId == start.CompareId && e.Done)) == null)
        {
            Assert.True(DateTime.UtcNow < end, "the cancel did not stop the one-tab compare");
            await Task.Delay(10);
        }
        Assert.True(done.Cancelled);
        Assert.Null(done.Error);
        Assert.Equal(TxState.None, (await p.H.Rpc.SessionStateGet(new SessionRef { SessionId = p.Target })).TxState);
        Assert.Null((await p.H.RunAsync(p.Target, "SELECT 1")).Done.Error);
    }

    [Fact]
    public async Task On_one_tab_the_users_open_transaction_is_the_snapshot_of_both_sides_and_stays_open()
    {
        await using var p = await OpenAsync("CREATE TABLE unused (x);", OneFile);
        Assert.Null((await p.H.RunAsync(p.Target, "BEGIN; DELETE FROM orders_copy WHERE v = 'again';")).Done.Error);
        var (_, done) = await CompareAsync(p.H, OneTab(p.Target, "orders_copy", key: ["id"]));
        Assert.Null(done.Error); // the uncommitted delete made the key unique in this transaction
        Assert.Equal((1L, 1L), (done.Identical, done.SourceOnly));
        Assert.Equal(TxState.Open, (await p.H.Rpc.SessionStateGet(new SessionRef { SessionId = p.Target })).TxState);
        await p.H.Rpc.TxRollback(new SessionRef { SessionId = p.Target });
        Assert.Equal(2L, Scalar(p.TargetPath, "SELECT count(*) FROM orders_copy"));
    }

    [Fact]
    public async Task An_open_transaction_in_the_tab_is_the_snapshot_and_stays_open()
    {
        await using var p = await OpenAsync("CREATE TABLE t (id INTEGER PRIMARY KEY, v); INSERT INTO t VALUES (1, 'a');", "CREATE TABLE t (id INTEGER PRIMARY KEY, v);");
        Assert.Null((await p.H.RunAsync(p.Target, "BEGIN; INSERT INTO t VALUES (1, 'a');")).Done.Error);
        var (_, done) = await CompareAsync(p);
        Assert.Null(done.Error);
        Assert.Equal(1L, done.Identical); // the tab's own uncommitted row
        Assert.Equal(TxState.Open, (await p.H.Rpc.SessionStateGet(new SessionRef { SessionId = p.Target })).TxState);
        await p.H.Rpc.TxRollback(new SessionRef { SessionId = p.Target });
    }

    [Fact]
    public async Task Cancel_stops_a_long_key_proof_inside_its_statement_and_the_tab_is_usable_after()
    {
        // A query side whose key only its rows can prove: the GROUP BY over 50 million generated rows runs for tens of
        // seconds inside one statement, where SQLite ignores the token — the cancel interrupts it.
        await using var p = await OpenAsync("CREATE TABLE t (id INTEGER PRIMARY KEY);", "CREATE TABLE t (id INTEGER PRIMARY KEY); INSERT INTO t VALUES (1);");
        var start = await p.H.Rpc.DataCompareStart(new DataCompareParams
        {
            Source = new DataCompareSide { SessionId = p.Source, Database = "main", Query = "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 50000000) SELECT i AS id FROM n" },
            Target = new DataCompareSide { SessionId = p.Target, Database = "main", Schema = "main", Table = "t" }, Key = ["id"],
        });
        await Task.Delay(300);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Assert.True((await p.H.Rpc.DataCompareCancel(new DataCompareRef { CompareId = start.CompareId })).Cancelled);
        var end = DateTime.UtcNow + TestTime.Of(TimeSpan.FromSeconds(10));
        DataCompareProgressEvent? done;
        while ((done = p.H.Notifier.Of<DataCompareProgressEvent>().FirstOrDefault(e => e.CompareId == start.CompareId && e.Done)) == null)
        {
            Assert.True(DateTime.UtcNow < end, "the cancel did not stop the key proof");
            await Task.Delay(10);
        }
        Assert.True(done.Cancelled);
        Assert.Null(done.Error);
        Assert.True(sw.Elapsed < TestTime.Of(TimeSpan.FromSeconds(5)), $"stopped after {sw.ElapsedMilliseconds} ms");
        // The source tab's connection is free and out of the compare's transaction.
        Assert.Null((await p.H.RunAsync(p.Source, "SELECT 1")).Done.Error);
        Assert.Equal(TxState.None, (await p.H.Rpc.SessionStateGet(new SessionRef { SessionId = p.Source })).TxState);
    }

    [Fact]
    public async Task Text_keys_of_a_utf16_file_are_refused_and_numeric_ones_compare()
    {
        const string Utf16 = "PRAGMA encoding = 'UTF-16le'; CREATE TABLE t (k TEXT PRIMARY KEY, v) WITHOUT ROWID; CREATE TABLE n (id INTEGER PRIMARY KEY, v);" +
                             "INSERT INTO t VALUES ('a', 1); INSERT INTO n VALUES (1, 'x');";
        await using var p = await OpenAsync(Utf16, Utf16);
        var (_, text) = await CompareAsync(p);
        Assert.Contains("this file stores text as UTF-16le", text.Error);
        var (_, numbers) = await CompareAsync(p, "n");
        Assert.Null(numbers.Error);
        Assert.Equal(1L, numbers.Identical);
    }

    [Fact]
    public async Task A_file_locked_by_another_writer_fails_the_read_within_the_lock_budget()
    {
        await using var p = await OpenAsync("CREATE TABLE t (id INTEGER PRIMARY KEY, v);", "CREATE TABLE t (id INTEGER PRIMARY KEY, v);");
        using var other = new SqliteConnection($"Data Source={p.SourcePath};Pooling=False");
        other.Open();
        using (var lockCmd = other.CreateCommand()) { lockCmd.CommandText = "BEGIN EXCLUSIVE"; lockCmd.ExecuteNonQuery(); }
        var sw = System.Diagnostics.Stopwatch.StartNew();
        // A query side is described before the compare starts: that read waits for the lock at most the busy budget.
        await Assert.ThrowsAnyAsync<Exception>(() => p.H.Rpc.DataCompareStart(new DataCompareParams
        {
            Source = new DataCompareSide { SessionId = p.Source, Database = "main", Query = "SELECT id, v FROM t" },
            Target = new DataCompareSide { SessionId = p.Target, Database = "main", Schema = "main", Table = "t" }, Key = ["id"],
        }).WaitAsync(TestTime.Of(TimeSpan.FromSeconds(30))));
        Assert.True(sw.Elapsed < TestTime.Of(TimeSpan.FromSeconds(20)), $"waited {sw.ElapsedMilliseconds} ms");
        using (var end = other.CreateCommand()) { end.CommandText = "ROLLBACK"; end.ExecuteNonQuery(); }
        Assert.Null((await p.H.RunAsync(p.Source, "SELECT 1")).Done.Error);
    }

    [Fact]
    public async Task A_data_compare_on_a_tab_leaves_the_users_own_foreign_keys_off()
    {
        await using var p = await OpenAsync("CREATE TABLE t (id INTEGER PRIMARY KEY, v);",
            "CREATE TABLE t (id INTEGER PRIMARY KEY, v); CREATE TABLE c (id INTEGER PRIMARY KEY, pid REFERENCES t(id));");
        Assert.Null((await p.H.RunAsync(p.Target, "PRAGMA foreign_keys = OFF;")).Done.Error);
        var (_, done) = await CompareAsync(p);
        Assert.Null(done.Error);
        Assert.Null((await p.H.RunAsync(p.Target, "INSERT INTO c VALUES (1, 99)")).Done.Error);
    }

    [Fact]
    public async Task Two_compares_in_opposite_directions_do_not_wait_on_each_other_for_good()
    {
        const string Table = "CREATE TABLE t (id INTEGER PRIMARY KEY, v); INSERT INTO t VALUES (1, 'a');";
        await using var p = await OpenAsync(Table, Table);
        p.H.Services.DataCompare.TargetTabWait = TimeSpan.FromSeconds(1);
        // A → B holds A's tab through a long key proof; B → A holds B's tab and then needs A's.
        var first = await p.H.Rpc.DataCompareStart(new DataCompareParams
        {
            Source = new DataCompareSide { SessionId = p.Source, Database = "main", Query = "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 50000000) SELECT i AS id FROM n" },
            Target = new DataCompareSide { SessionId = p.Target, Database = "main", Schema = "main", Table = "t" }, Key = ["id"],
        });
        await Task.Delay(300);
        var (_, second) = await CompareAsync(p.H, new DataCompareParams
        {
            Source = new DataCompareSide { SessionId = p.Target, Database = "main", Schema = "main", Table = "t" },
            Target = new DataCompareSide { SessionId = p.Source, Database = "main", Schema = "main", Table = "t" },
        });
        Assert.StartsWith("The target's tab was busy for 1 s", second.Error);
        await p.H.Rpc.DataCompareCancel(new DataCompareRef { CompareId = first.CompareId });
        var end = DateTime.UtcNow + TestTime.Of(TimeSpan.FromSeconds(10));
        while (!p.H.Notifier.Of<DataCompareProgressEvent>().Any(e => e.CompareId == first.CompareId && e.Done))
        {
            Assert.True(DateTime.UtcNow < end, "the first compare did not end");
            await Task.Delay(10);
        }
        Assert.Null((await p.H.RunAsync(p.Target, "SELECT 1")).Done.Error);
    }

    // ------------------------------------------------------------------ SQLite ↔ a typed engine

    /// <summary>A fake SQL Server whose table dbo.t (id int, v nvarchar) reads the rows given, beside the real SQLite provider.</summary>
    static async Task<(Pair P, string FakeSid)> CrossAsync(object?[][] fakeRows, string sqlite, string keyType = "int")
    {
        var fake = new Fakes.FakeDbProvider { DataCompareImpl = new SqlServerDataCompare(), DataEditImpl = new SqlServerDataEdit() };
        fake.Handler = (cmd, _) => Task.FromResult(!cmd.CommandText.Contains("ORDER BY") ? Fakes.FakeResult.None
            : new Fakes.FakeResult([Fakes.FakeResult.Table([("c0", typeof(string)), ("c1", typeof(string))], fakeRows)]));
        var h = new SqliteHost(fake);
        var profile = h.Services.Profiles.Save(new Profile { Id = "", Name = "fake", Engine = Engine.Mssql, Host = "h", Auth = AuthKind.Sql, Username = "u" });
        h.Services.Metadata.Store.ApplyRefresh(profile.Id, "db", true, [new ObjectStamp(1, "dbo", "t", ObjectKind.Table, 1, null)], [],
            new MetadataBundle([new ColumnRow(1, 1, "id", keyType, null, null, null, false, false, false, null), new ColumnRow(1, 2, "v", "nvarchar", -1, null, null, true, false, false, null)], [], [], []), "16");
        h.Services.Metadata.Cache.Invalidate(profile.Id, "db");
        var fakeSid = h.Services.Sessions.Open(new SessionOpenParams { ProfileId = profile.Id, Secret = "x", Database = "db" }).SessionId;
        var p = await OpenAsync("CREATE TABLE unused (x);", sqlite, h);
        return (p, fakeSid);
    }

    static Task<(DataCompareStart Start, DataCompareProgressEvent Done)> CrossCompareAsync(Pair p, string fakeSid) => CompareAsync(p.H, new DataCompareParams
    {
        Source = new DataCompareSide { SessionId = fakeSid, Database = "db", Schema = "dbo", Table = "t" },
        Target = new DataCompareSide { SessionId = p.Target, Database = "main", Schema = "main", Table = "t" }, Key = ["id"],
    });

    [Fact]
    public async Task A_typed_engine_compares_with_sqlite_where_the_key_classes_fit_and_the_sync_writes_typed_classes()
    {
        var (p, fakeSid) = await CrossAsync([["1", "a"], ["2", "b"], ["10", "c"]],
            "CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT); INSERT INTO t VALUES (1, 'a'), (2, 'B'), (3, 'gone');");
        await using var _ = p;
        var (start, done) = await CrossCompareAsync(p, fakeSid);
        Assert.Null(done.Error);
        Assert.Equal((1L, 1L, 1L, 1L), (done.Identical, done.Different, done.SourceOnly, done.TargetOnly));
        var sync = await p.H.Rpc.DataCompareSyncSql(new DataSyncSqlParams { CompareId = start.CompareId, Delete = true });
        Assert.Contains("(10, 'c')", sync.Sql); // an int key is an integer in SQLite, nvarchar text
        Assert.Contains("WHERE \"id\" = 3;", sync.Sql);
        Assert.Null((await p.H.RunAsync(p.Target, sync.Sql)).Done.Error);
        Assert.Equal("integer", Scalar(p.TargetPath, "SELECT typeof(id) FROM t WHERE v = 'c'"));
    }

    [Fact]
    public async Task The_sync_finds_a_sqlite_row_by_its_own_key_text_when_the_typed_side_wrote_it_another_way()
    {
        // SQL Server prints GUIDs upper-case; the SQLite file keeps them lower-case. They match as keys (canonical GUID),
        // and the UPDATE must name the SQLite row as SQLite stores it, or it changes nothing.
        var (p, fakeSid) = await CrossAsync([["ABCDEF00-0000-0000-0000-000000000001", "new"]],
            "CREATE TABLE t (id TEXT PRIMARY KEY, v TEXT) WITHOUT ROWID; INSERT INTO t VALUES ('abcdef00-0000-0000-0000-000000000001', 'old');", "uniqueidentifier");
        await using var _ = p;
        var (start, done) = await CrossCompareAsync(p, fakeSid);
        Assert.Null(done.Error);
        Assert.Equal(1L, done.Different);
        var sync = await p.H.Rpc.DataCompareSyncSql(new DataSyncSqlParams { CompareId = start.CompareId });
        Assert.Contains("WHERE \"id\" = 'abcdef00-0000-0000-0000-000000000001';", sync.Sql);
        Assert.Null((await p.H.RunAsync(p.Target, sync.Sql)).Done.Error);
        Assert.Equal("new", Scalar(p.TargetPath, "SELECT v FROM t"));
    }

    [Fact]
    public async Task A_sqlite_key_holding_a_class_the_typed_key_cannot_match_is_refused_before_any_difference()
    {
        var (p, fakeSid) = await CrossAsync([["1", "a"]], "CREATE TABLE t (id NOT NULL UNIQUE, v TEXT); INSERT INTO t VALUES (1, 'a'), ('x', 'b');");
        await using var _ = p;
        var (start, done) = await CrossCompareAsync(p, fakeSid);
        Assert.Equal("Key column id holds text values in the target (SQLite), which the other side's integer key cannot match.", done.Error);
        Assert.Empty(Diffs(p.H, start.ExecutionId));
    }

    /// <summary>
    /// OPEN-ITEMS 2026-12-09 (compare minor 7): against SQL Server (which pads) the merge trims a text key's trailing spaces
    /// while SQLite orders it with them, so 'ab ' and 'ab' || char(9) arrive in an order the merge cannot reproduce. Such a
    /// SQLite key is refused up front with the reason; keys without trailing spaces (a tab inside is fine) still compare.
    /// </summary>
    [Fact]
    public async Task A_sqlite_text_key_ending_in_a_space_against_a_padding_engine_is_refused_up_front()
    {
        var (p, fakeSid) = await CrossAsync([["a", "1"], ["ab\t", "2"]],
            "CREATE TABLE t (id TEXT PRIMARY KEY, v TEXT) WITHOUT ROWID; INSERT INTO t VALUES ('ab ', '1'), ('ab' || char(9), '2');", "nvarchar(10)");
        await using var _ = p;
        var (start, done) = await CrossCompareAsync(p, fakeSid);
        Assert.Equal("The target's key cannot match rows exactly: id holds text ending in a space, which the other side ignores at the end of a key while SQLite orders by it, so the two cannot line such keys up. Trim the key values, or choose another key.", done.Error);
        Assert.Empty(Diffs(p.H, start.ExecutionId));

        var (q, fakeSid2) = await CrossAsync([["a", "1"], ["ab\t", "2"]],
            "CREATE TABLE t (id TEXT PRIMARY KEY, v TEXT) WITHOUT ROWID; INSERT INTO t VALUES ('a', '1'), ('ab' || char(9), '2');", "nvarchar(10)");
        await using var __ = q;
        var (_, ok) = await CrossCompareAsync(q, fakeSid2);
        Assert.Null(ok.Error);
        Assert.Equal(2L, ok.Identical);
    }

    // ------------------------------------------------------------------ units

    [Fact]
    public void Storage_values_order_and_compare_as_sqlite_does()
    {
        IComparable K(string v) => KeyComparers.Normalize(ValueKind.Dynamic, v, false, "k");
        var ordered = new[] { "r-Inf", "i-5", "r0.5", "i1", "r1.5", "i9223372036854775807", "rInf", "t", "tA", "ta", "t😀", "tﬀ", "b0x", "b0x00", "b0x0100", "b0xFF" };
        var shuffled = ordered.Reverse().OrderBy(K, Comparer<IComparable>.Create((a, b) => a.CompareTo(b))).ToArray();
        Assert.Equal(["r-Inf", "i-5", "r0.5", "i1", "r1.5", "i9223372036854775807", "rInf", "t", "tA", "ta", "tﬀ", "t😀", "b0x", "b0x00", "b0x0100", "b0xFF"], shuffled);
        Assert.Equal(0, K("i1").CompareTo(K("r1.0"))); // one key in SQLite too
        var o = new DataCompareOptions();
        Assert.True(KeyComparers.ValuesEqual(ValueKind.Dynamic, ValueKind.Dynamic, "i2", "r2.0", o));
        Assert.False(KeyComparers.ValuesEqual(ValueKind.Dynamic, ValueKind.Dynamic, "i7", "t7", o));
        Assert.False(KeyComparers.ValuesEqual(ValueKind.Dynamic, ValueKind.Dynamic, "tab", "b0xAB", o));
        Assert.True(KeyComparers.ValuesEqual(ValueKind.Dynamic, ValueKind.Dynamic, "b0xab", "b0xAB", o));
        Assert.True(KeyComparers.ValuesEqual(ValueKind.Dynamic, ValueKind.Float, "rInf", "Infinity", o));
        Assert.True(KeyComparers.ValuesEqual(ValueKind.Integer, ValueKind.Dynamic, "5", "i5", o));
        Assert.False(KeyComparers.ValuesEqual(ValueKind.Binary, ValueKind.Dynamic, "\\x05", "t05", o));
        // QA 2026-12-09: ISO text with Z or an offset against a typed date/time column is its UTC time on every computer.
        Assert.True(KeyComparers.ValuesEqual(ValueKind.Dynamic, ValueKind.DateTime, "t2024-01-05T10:00:00Z", "2024-01-05 10:00:00", o));
        Assert.True(KeyComparers.ValuesEqual(ValueKind.Dynamic, ValueKind.DateTime, "t2024-01-05T10:00:00+06:00", "2024-01-05 04:00:00", o));
        Assert.True(KeyComparers.TryDateTime("2024-01-05T10:00:00+06:00", out var utc) && utc == new DateTime(2024, 1, 5, 4, 0, 0));
        // The class tag is part of the value: a typed text that happens to read like a tagged one is another value.
        Assert.False(KeyComparers.ValuesEqual(ValueKind.Dynamic, ValueKind.Text, "the", "the", o));
        Assert.False(KeyComparers.ValuesEqual(ValueKind.Text, ValueKind.Dynamic, "i5", "i5", o));
        Assert.True(KeyComparers.ValuesEqual(ValueKind.Dynamic, ValueKind.Text, "tthe", "the", o));
        Assert.True(KeyComparers.ValuesEqual(ValueKind.Dynamic, ValueKind.Dynamic, "tthe", "tthe", o));
        // SQLite keeps dates and times as text: against a typed date / time column it is that column's value.
        Assert.True(KeyComparers.ValuesEqual(ValueKind.Dynamic, ValueKind.DateTime, "t2024-01-05 10:00:00", "2024-01-05 10:00:00.000", o));
        Assert.True(KeyComparers.ValuesEqual(ValueKind.Date, ValueKind.Dynamic, "2024-01-05", "t2024-01-05", o));
        Assert.True(KeyComparers.ValuesEqual(ValueKind.Dynamic, ValueKind.Time, "t10:00:00", "10:00:00.0000000", o));
        Assert.False(KeyComparers.ValuesEqual(ValueKind.Dynamic, ValueKind.DateTime, "t2024-01-05 10:00:01", "2024-01-05 10:00:00.000", o));
        Assert.Equal(0, KeyComparers.Normalize(ValueKind.Dynamic, "rInf", false, "k", ValueKind.Float).CompareTo(double.PositiveInfinity));
        // Against a typed key a value must be of a class that type fits.
        Assert.Equal(0, KeyComparers.Normalize(ValueKind.Dynamic, "i5", false, "k", ValueKind.Integer).CompareTo(KeyComparers.Normalize(ValueKind.Integer, "5", false, "k")));
        Assert.Equal("compareKey", Assert.Throws<QuerithmException>(() => KeyComparers.Normalize(ValueKind.Dynamic, "t5", false, "k", ValueKind.Integer)).Code);
        Assert.True(KeyComparers.KeyKindsMatch(ValueKind.Dynamic, ValueKind.Guid));
        Assert.False(KeyComparers.KeyKindsMatch(ValueKind.Dynamic, ValueKind.Unordered));
    }

    [Fact]
    public async Task Against_oracle_a_sqlite_empty_text_and_null_are_one_value()
    {
        static async IAsyncEnumerator<string?[]> Rows(params string?[][] rows)
        {
            foreach (var r in rows) { await Task.Yield(); yield return r; }
        }
        var plan = new ComparePlan(["k"], [ValueKind.Dynamic], [ValueKind.Integer], ["v"], [ValueKind.Dynamic], [ValueKind.Text], false, new DataCompareOptions(), EmptyIsNull: true);
        var counts = new CompareCounts();
        await DataComparer.MergeAsync(Rows(["i1", "t"]), Rows(["1", null]), plan, counts, _ => ValueTask.CompletedTask, CancellationToken.None);
        Assert.Equal((1L, 0L), (counts.Identical, counts.Different));
    }

    [Theory]
    [InlineData(StorageClass.Integer, "-42", "-42")]
    [InlineData(StorageClass.Integer, "1; DROP TABLE t", null)]
    [InlineData(StorageClass.Real, "5", "5.0")]
    [InlineData(StorageClass.Real, "1.0e+20", "1.0e+20")]
    [InlineData(StorageClass.Real, "Inf", "9e999")]
    [InlineData(StorageClass.Real, "1) OR (1", null)]
    [InlineData(StorageClass.Text, "it's", "'it''s'")]
    [InlineData(StorageClass.Blob, "0x0aFF", "X'0AFF'")]
    [InlineData(StorageClass.Blob, "0x", "X''")]
    [InlineData(StorageClass.Blob, "0x0g", null)]
    public void Sync_literals_keep_the_class_and_refuse_text_that_is_not_of_it(StorageClass c, string text, string? literal) =>
        Assert.Equal(literal, new SqliteDataCompare().StorageLiteral(c, text));

    [Theory]
    [InlineData(ValueKind.Integer, "12", StorageClass.Integer, "12")]
    [InlineData(ValueKind.Decimal, "1.50", StorageClass.Real, "1.5")]
    [InlineData(ValueKind.Decimal, "12345678901234567890.5", StorageClass.Text, "12345678901234567890.5")]
    [InlineData(ValueKind.Float, "Infinity", StorageClass.Real, "Inf")]
    [InlineData(ValueKind.Bool, "true", StorageClass.Integer, "1")]
    [InlineData(ValueKind.Binary, "\\xAB", StorageClass.Blob, "0xab")]
    [InlineData(ValueKind.Guid, "6f9619ff-8b86-d011-b42d-00c04fc964ff", StorageClass.Text, "6f9619ff-8b86-d011-b42d-00c04fc964ff")]
    public void A_typed_value_takes_the_class_its_type_implies(ValueKind kind, string text, StorageClass c, string expected) =>
        Assert.Equal((c, expected), KeyComparers.StorageClassFor(kind, text));

    [Theory]
    [InlineData("SELECT 1", null)]
    [InlineData("  WITH x AS (SELECT 1 AS a) SELECT a FROM x ; -- c", null)]
    [InlineData("VALUES (1)", null)]
    [InlineData("SELECT replace(v, 'a', 'b') FROM t", null)]
    [InlineData("", "The query is empty.")]
    [InlineData("SELECT 1; SELECT 2", "A compared query must be exactly one statement.")]
    [InlineData("PRAGMA table_info(t)", "A compared query must be a SELECT (or VALUES).")]
    [InlineData("WITH x AS (SELECT 1) UPDATE t SET v = 1", "A compared query must only read: it cannot insert, update or delete.")]
    public void Queries_must_be_one_reading_statement(string sql, string? refusal) => Assert.Equal(refusal, new SqliteDataCompare().QueryRefusal(sql));
}
