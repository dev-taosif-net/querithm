using System.Diagnostics;
using System.Text.Json;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core;
using Querithm.Core.Metadata;
using Querithm.Core.Store;
using Querithm.Providers.Cassandra;
using Querithm.Providers.ClickHouse;
using Querithm.Providers.DuckDb;
using Querithm.Providers.MySql;
using Querithm.Providers.Oracle;
using Querithm.Providers.Postgres;
using Querithm.Providers.Postgres.CockroachDb;
using Querithm.Providers.SqlServer;
using Querithm.Providers.Sqlite;
using Xunit.Abstractions;

namespace Querithm.Tests.FileEngines;

/// <summary>
/// Completion Phase 2 slice 7: a schema with too many details for one message reaches the webview by name
/// (<see cref="SchemaSnapshot.NamesOnly"/>), and meta.objects gives the details of the objects in use.
/// </summary>
[Collection("timing")]
public class LargeSchemaModeTests(ITestOutputHelper output)
{
    static IDbProvider[] Every() =>
        [new SqlServerProvider(), new PostgresProvider(), new CockroachDbProvider(), new MySqlProvider(), new TiDbProvider(), new OracleProvider(), new SqliteProvider(), new DuckDbProvider(), new ClickHouseProvider(), new CassandraProvider()];

    public static TheoryData<Engine> Engines => new(Every().Select(p => p.Engine));

    /// <summary>
    /// One of each shape of details: columns, columns and parameters, parameters, indexes alone, a comment alone, members, nothing.
    /// Cassandra's tables also say what each column is in the key, and have a static one.
    /// </summary>
    static (List<ObjectStamp> Stamps, MetadataBundle Details) Shapes(bool keyRoles)
    {
        List<ObjectStamp> stamps =
        [
            new(1, "s", "orders", ObjectKind.Table, 7, null), new(2, "s", "top_orders", ObjectKind.Tvf, 7, null), new(3, "s", "pay", ObjectKind.Proc, 7, null),
            new(4, "s", "bare", ObjectKind.Table, 7, null), new(5, "s", "seq", ObjectKind.Sequence, 7, null), new(6, "s", "pkg", ObjectKind.Package, 7, null),
            new(7, "s", "total", ObjectKind.Func, 7, "int"), new(8, "s", "tr", ObjectKind.Trigger, 7, null, ParentObjectId: 1), new(9, "s", "syn", ObjectKind.Synonym, 7, null, TargetObjectId: 1),
            new(10, "s", "old", ObjectKind.View, 7, null, Note: "invalid"),
        ];
        ColumnRow C(long id, int n, string name) => new(id, n, name, "int", null, null, null, n > 1, n == 1, false, null, "what it is");
        ColumnRow[] orders = keyRoles
            ? [C(1, 1, "id") with { KeyRole = KeyRole.Partition, KeyPosition = 1 }, C(1, 2, "customer_id") with { KeyRole = KeyRole.Clustering, KeyPosition = 1, KeyDescending = true }, C(1, 3, "region") with { KeyRole = KeyRole.Static }]
            : [C(1, 1, "id"), C(1, 2, "customer_id")];
        return (stamps, new MetadataBundle(
            [.. orders, C(2, 1, "id")], [new ParamRow(2, 1, "n", "int", null, false, false), new ParamRow(3, 1, "a", "int", null, false, false), new ParamRow(3, 2, "b", "int", null, true, false)],
            [new IndexRow(1, "pk", true, true, ["id"]), new IndexRow(4, "ix", false, false, ["x"])], [new FkRow("fk", 1, 1, [new FkColumnPair { Parent = "customer_id", Referenced = "id" }])],
            Members: [new MemberRow(6, 1, "P(A IN NUMBER)")], Comments: [new ObjectNote(5, "numbers the orders"), new ObjectNote(1, "every order")]));
    }

    [Theory, MemberData(nameof(Engines))]
    public async Task A_schema_past_the_limit_is_sent_by_name_and_its_details_by_id(Engine engine)
    {
        await using var h = new TestHost(Every());
        var cassandra = engine == Engine.Cassandra;
        var (stamps, details) = Shapes(cassandra);
        var columns = cassandra ? 3 : 2;
        var database = cassandra ? "s" : "db"; // a keyspace is the database and the schema in one
        h.Services.Metadata.Store.ApplyRefresh("big", database, true, stamps, [], details, "16", ["a note"], ["s"]);
        Task<SchemaSnapshot> Ask() => h.Rpc.MetaSnapshot(new SnapshotParams { ProfileId = "big", Database = database });

        // Under the limit nothing changed: whole, and no flag.
        var whole = await Ask();
        Assert.Null(whole.NamesOnly);
        Assert.All(whole.Objects, o => Assert.Null(o.DetailCount));
        Assert.Equal(columns, whole.Objects.Single(o => o.Name == "orders").Columns!.Length);

        h.Services.Metadata.SentDetails = 4; // eight columns, parameters and indexes are stored
        var names = await Ask();
        Assert.True(names.NamesOnly);
        Assert.Equal(whole.Objects.Select(o => (o.Id, o.Schema, o.Name, o.Kind, o.ReturnType, o.ParentObjectId, o.TargetObjectId, o.Note)), names.Objects.Select(o => (o.Id, o.Schema, o.Name, o.Kind, o.ReturnType, o.ParentObjectId, o.TargetObjectId, o.Note)));
        Assert.All(names.Objects, o => Assert.True(o is { Columns: null, Params: null, Indexes: null, Members: null, Comment: null }));
        var counts = names.Objects.ToDictionary(o => o.Name, o => o.DetailCount);
        Assert.Equal((columns, 1, 2, 0, 0, 0), (counts["orders"], counts["top_orders"], counts["pay"], counts["bare"], counts["seq"], counts["pkg"]));
        Assert.All(new[] { "total", "tr", "syn", "old" }, n => Assert.Null(counts[n])); // nothing was left out
        Assert.Equal((whole.Fks.Length, "a note", "s", whole.Status, whole.ServerVersion), (names.Fks.Length, names.Notes![0], names.SearchPath![0], names.Status, names.ServerVersion));

        // The details of the ones asked for are the whole snapshot's, an id nobody has is left out, and too many are refused.
        var asked = await h.Rpc.MetaObjects(new ObjectsParams { ProfileId = "big", Database = database, Ids = [1, 3, 6, 99] });
        string Text(IEnumerable<SnapObject> objects) => JsonSerializer.Serialize(objects.OrderBy(o => o.Id), Json.CreateRpc());
        Assert.Equal(Text(whole.Objects.Where(o => o.Id is 1 or 3 or 6)), Text(asked));
        (string, bool, KeyRole?, int?, bool?)[] roles = cassandra
            ? [("id", true, KeyRole.Partition, 1, null), ("customer_id", true, KeyRole.Clustering, 1, true), ("region", false, KeyRole.Static, null, null)]
            : [("id", true, null, null, null), ("customer_id", false, null, null, null)];
        Assert.Equal(roles, asked.Single(o => o.Id == 1).Columns!.Select(c => (c.Name, c.Pk, c.KeyRole, c.KeyPosition, c.KeyDescending)));
        var refused = await Assert.ThrowsAsync<QuerithmException>(() => h.Rpc.MetaObjects(new ObjectsParams { ProfileId = "big", Database = database, Ids = new long[MetadataService.MaxDetailIds + 1] }));
        Assert.Equal("invalid", refused.Code);
        Assert.Equal("invalid", (await Assert.ThrowsAsync<QuerithmException>(() => h.Rpc.MetaForeignKeys(new ForeignKeysParams { ProfileId = "big", Database = database, Ids = new long[MetadataService.MaxDetailIds + 1] }))).Code);

        // Tier 2 keeps full knowledge: the sidecar's own snapshot has the columns. CQL has no aliases, so its columns stand alone.
        var (text, offset) = engine switch { Engine.Oracle => ("SELECT o. FROM \"s\".\"orders\" o", 9), Engine.Cassandra => ("SELECT  FROM s.orders", 7), _ => ("SELECT o. FROM s.orders o", 9) };
        var items = await h.Rpc.LangComplete(new CompleteParams { DocId = "t", Text = text, Offset = offset, Dialect = Every().Single(p => p.Engine == engine).Dialect, ProfileId = "big", Database = database });
        Assert.Contains(items, i => i.Label == "customer_id");
    }

    /// <summary>meta.columns: the columns a schema sent by name leaves out, found by their first letters (completion Phase 2 slice 4).</summary>
    [Theory, MemberData(nameof(Engines))]
    public async Task Columns_are_found_by_their_first_letters_over_every_table(Engine engine)
    {
        await using var h = new TestHost(Every());
        string N(string s) => engine == Engine.Oracle ? s.ToUpperInvariant() : s;
        List<ObjectStamp> stamps =
        [
            new(1, "s", N("orders"), ObjectKind.Table, 7, null), new(2, "s", N("customers"), ObjectKind.Table, 7, null), new(3, "s", N("order_totals"), ObjectKind.View, 7, null),
            new(4, "s", N("pay"), ObjectKind.Proc, 7, null), new(5, "s", N("shipments"), ObjectKind.Table, 7, null),
        ];
        (long Table, int N, string Name)[] columns =
        [
            (1, 1, "id"), (1, 2, "order_no"), (1, 3, "customer_id"), (2, 1, "id"), (2, 2, "full_name"), (2, 3, "customer_no"),
            (3, 1, "order_no"), (3, 2, "total"), (5, 1, "id"), (5, 2, "order_no"), (5, 3, "tracking_no"),
        ];
        h.Services.Metadata.Store.ApplyRefresh("big", "db", true, stamps, [], new MetadataBundle(columns.Select(c => new ColumnRow(c.Table, c.N, N(c.Name), "int", null, null, null, true, c.N == 1, false, null, null, KeyRole: engine == Engine.Cassandra && c.N == 1 ? KeyRole.Partition : null, KeyPosition: engine == Engine.Cassandra && c.N == 1 ? 1 : null)).ToList(), [new ParamRow(4, 1, N("order_id"), "int", null, false, false)], [], []), "16", [], ["s"]);
        Task<ColumnMatch[]> Ask(string prefix, string? alias = null, long[]? ids = null, string[]? having = null, int? limit = null) =>
            h.Rpc.MetaColumns(new ColumnsParams { ProfileId = "big", Database = "db", Prefix = prefix, Alias = alias, Ids = ids, Having = having, Limit = limit });
        static IEnumerable<(long, string, int)> Rows(ColumnMatch[] m) => m.Select(x => (x.ObjectId, x.Column.Name.ToLowerInvariant(), x.Tables));

        Assert.Equal([(2, "full_name", 1)], Rows(await Ask("fu")));
        Assert.Equal([(2, "full_name", 1)], Rows(await Ask("FULL_N")));
        // Whose name it carries first, a table before a view; never a routine's parameter.
        Assert.Equal([(1, "order_no", 3), (5, "order_no", 3), (3, "order_no", 3)], Rows(await Ask("ord")));
        Assert.Equal([(1, "order_no", 3)], Rows(await Ask("ord", limit: 1)));
        Assert.Equal([(5, "order_no", 3)], Rows(await Ask("ord", alias: "s")));
        Assert.Equal([(3, "order_no", 3)], Rows(await Ask("ord", alias: "t")));
        Assert.Equal([(5, "order_no", 3)], Rows(await Ask("ord", ids: [5, 2])));
        var with = await Ask("ord", having: [N("tracking_no"), "nobody"]);
        Assert.Equal((5, 1), (with[0].ObjectId, with[0].Having));
        Assert.Equal([(5, "id", 3), (5, "order_no", 3), (5, "tracking_no", 1)], Rows(await Ask("", alias: "sh")).Order());
        // A column found by its letters says what it is in the key, where the engine has such parts.
        Assert.Equal(engine == Engine.Cassandra ? [(KeyRole.Partition, 1), (null, null), (null, null)] : new (KeyRole?, int?)[] { (null, null), (null, null), (null, null) },
            (await Ask("", alias: "sh")).OrderBy(m => m.Column.Ordinal).Select(m => (m.Column.KeyRole, m.Column.KeyPosition)));
        Assert.Empty(await Ask("zz"));
        Assert.Empty(await h.Rpc.MetaColumns(new ColumnsParams { ProfileId = "other", Database = "db", Prefix = "fu" }));
    }

    [Fact]
    public async Task Columns_refuses_what_it_cannot_bound()
    {
        await using var h = new TestHost(Every());
        async Task Refused(ColumnsParams? p) => Assert.Equal("invalid", (await Assert.ThrowsAsync<QuerithmException>(() => h.Rpc.MetaColumns(p!))).Code);
        var ok = new ColumnsParams { ProfileId = "big", Database = "db", Prefix = "ab" };
        await Refused(null);
        foreach (var prefix in new[] { null, "", new string('a', 257) }) await Refused(ok with { Prefix = prefix! });
        await Refused(ok with { Alias = "" });
        await Refused(ok with { Alias = new string('a', 257) });
        await Refused(ok with { Ids = new long[MetadataService.MaxDetailIds + 1] });
        await Refused(ok with { Having = [.. Enumerable.Repeat("a", MetadataService.MaxHaving + 1)] });
        // A name no table can have is passed over: the rest of the question is answered.
        Assert.Empty(await h.Rpc.MetaColumns(ok with { Having = [null!, "", new string('a', 300), "b"] }));
        await Refused(ok with { ProfileId = new string('p', 10_000) });
    }

    /// <summary>A real file: the shared objects by name, the session's temporary table whole, details by id, and a change after it.</summary>
    [Theory]
    [InlineData("sqlite")]
    [InlineData("duckdb")]
    public async Task A_file_databases_large_schema_is_sent_by_name_with_the_sessions_own_objects_whole(string engine)
    {
        const string setup = "CREATE TABLE customers (id INTEGER PRIMARY KEY, name VARCHAR(20)); CREATE TABLE orders (id INTEGER PRIMARY KEY, customer_id INTEGER REFERENCES customers(id), total DOUBLE); CREATE VIEW big AS SELECT * FROM orders;";
        await using var sqlite = new SqliteHost();
        await using var duck = new DuckDbHost();
        var (services, rpc) = engine == "sqlite" ? (sqlite.Services, sqlite.Rpc) : (duck.Services, duck.Rpc);
        var path = engine == "sqlite" ? sqlite.NewDatabase(setup: setup) : duck.NewDatabase(setup: setup);
        var database = engine == "sqlite" ? "main" : Path.GetFileNameWithoutExtension(path);
        var (p, sid) = engine == "sqlite" ? await sqlite.OpenFileAsync(path, FileAccessMode.ReadWrite) : await duck.OpenFileAsync(path, FileAccessMode.ReadWrite);
        async Task Run(string sql)
        {
            var error = engine == "sqlite" ? (await sqlite.RunAsync(sid, sql)).Item1.Error : (await duck.RunAsync(sid, sql)).Item1.Error;
            Assert.Null(error);
        }
        async Task<SchemaSnapshot> Ready(Func<SchemaSnapshot, bool> ready)
        {
            for (var until = DateTime.UtcNow + TestTime.Of(TimeSpan.FromSeconds(20)); ;)
            {
                var snap = await rpc.MetaSnapshot(new SnapshotParams { ProfileId = p.Id, Database = database, SessionId = sid });
                if (snap.Status is SnapshotStatus.Fresh or SnapshotStatus.Stale && ready(snap)) return snap;
                Assert.True(DateTime.UtcNow < until, $"the snapshot holds {string.Join(", ", snap.Objects.Select(o => $"{o.Name} {o.DetailCount}"))} ({snap.Status})");
                await Task.Delay(50);
            }
        }
        services.Metadata.SentDetails = 3;
        // query.done precedes the DDL callback. Let it schedule the automatic read first.
        var scheduled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        services.Executions.DdlExecuted += (_, _, _) => scheduled.TrySetResult();
        await Run("CREATE TEMP TABLE scratch (x INTEGER)");
        await scheduled.Task.WaitAsync(TestTime.Of(TimeSpan.FromSeconds(20)));
        await rpc.MetaRefresh(new RefreshParams { ProfileId = p.Id, Database = database, SessionId = sid, Full = true });
        // CREATE and the explicit refresh can queue two reads. Compare the two projections after both finish.
        await services.Metadata.WaitAsync(p.Id, database, sid).WaitAsync(TestTime.Of(TimeSpan.FromSeconds(20)));
        var snap = await Ready(s => s.Objects.Any(o => o.Name == "scratch") && s.Objects.Any(o => o.Name == "orders"));
        Assert.True(snap.NamesOnly);
        var orders = snap.Objects.Single(o => o.Name == "orders");
        Assert.Equal((null, 3), (orders.Columns, orders.DetailCount));
        Assert.Equal("x", Assert.Single(snap.Objects.Single(o => o.Name == "scratch").Columns!).Name);
        Assert.Contains(snap.Fks, f => f.Parent == orders.Id);
        // Only the session's own objects, for a caller that holds the shared ones; another tab's session has none.
        var own = await rpc.MetaSnapshot(new SnapshotParams { ProfileId = p.Id, Database = database, SessionId = sid, Own = true });
        Assert.Equal(["scratch"], own.Objects.Select(o => o.Name));
        Assert.Equal((snap.Status, snap.ServerVersion, database, sid, null), (own.Status, own.ServerVersion, own.Database, own.SessionId, own.NamesOnly));
        Assert.Contains((await rpc.MetaSnapshot(new SnapshotParams { ProfileId = p.Id, Database = database, Own = true })).Objects, o => o.Name == "orders"); // no session: the shared one
        var details = Assert.Single(await rpc.MetaObjects(new ObjectsParams { ProfileId = p.Id, Database = database, SessionId = sid, Ids = [orders.Id] }));
        Assert.Equal(["id", "customer_id", "total"], details.Columns!.Select(c => c.Name));

        // A change while the schema is in this form: the next snapshot and the details follow it.
        await Run("ALTER TABLE orders ADD COLUMN note VARCHAR(20)");
        await rpc.MetaRefresh(new RefreshParams { ProfileId = p.Id, Database = database, SessionId = sid });
        var after = await Ready(s => s.Objects.Single(o => o.Name == "orders").DetailCount == 4);
        details = Assert.Single(await rpc.MetaObjects(new ObjectsParams { ProfileId = p.Id, Database = database, SessionId = sid, Ids = [after.Objects.Single(o => o.Name == "orders").Id] }));
        Assert.Equal("note", details.Columns![^1].Name);
    }

    /// <summary>
    /// §14 #9c / #9d: what a schema of 100,000 objects (90,000 tables × 20 columns, 30,000 foreign keys) costs to send and to
    /// keep. Before: 244 MB of JSON, 2.5 GB of working set while it was written, 363 MB kept.
    /// </summary>
    [Fact]
    public async Task A_schema_of_100_000_objects_is_sent_in_a_bounded_size_and_time()
    {
        await using var h = new TestHost(Every());
        var schema = LargeSchemaTests.Schema("pg", 100_000, 20);
        var sw = Stopwatch.StartNew();
        h.Services.Metadata.Store.ApplyRefresh("big", "shop", true, schema.Objects.Select(o => new ObjectStamp(o.Id, o.Schema, o.Name, o.Kind, 1, o.ReturnType, o.ParentObjectId)).ToList(), [], new MetadataBundle(
            schema.Objects.SelectMany(o => (o.Columns ?? []).Select(c => new ColumnRow(o.Id, c.Ordinal, c.Name, c.Type, null, null, null, c.Nullable, false, false, null))).ToList(),
            schema.Objects.SelectMany(o => (o.Params ?? []).Select(x => new ParamRow(o.Id, x.Ordinal, x.Name, x.Type, null, false, false))).ToList(),
            schema.Objects.Where(o => o.Kind == ObjectKind.Table).Select(o => new IndexRow(o.Id, $"pk_{o.Id}", true, true, ["id"])).ToList(),
            schema.Fks.Select(f => new FkRow(f.Name, f.Parent, f.Referenced, f.Columns)).ToList()), "16");
        output.WriteLine($"stored in {sw.ElapsedMilliseconds} ms");
        schema = null;
        var read = new List<double>();
        var write = new List<double>();
        var bytes = 0;
        var objects = 0;
        for (var i = 0; i < 3; i++)
        {
            sw.Restart();
            var snap = h.Services.Metadata.Store.LoadNames("big", "shop");
            read.Add(sw.Elapsed.TotalMilliseconds);
            sw.Restart();
            bytes = JsonSerializer.SerializeToUtf8Bytes(snap, Json.CreateRpc()).Length;
            write.Add(sw.Elapsed.TotalMilliseconds);
            objects = snap.Objects.Length;
        }
        var before = Heap.LiveBytes(); // GC.GetTotalMemory counts free space too on macOS: 268 MB there on 2026-12-25 for the same schema
        sw.Restart();
        var held = h.Services.Metadata.Store.Load("big", "shop");
        var load = sw.Elapsed.TotalMilliseconds;
        var kept = Heap.LiveBytes() - before;
        GC.KeepAlive(held);
        sw.Restart();
        var details = await h.Rpc.MetaObjects(new ObjectsParams { ProfileId = "big", Database = "shop", Ids = Enumerable.Range(500, 200).Select(i => (long)i).ToArray() });
        var asked = sw.Elapsed.TotalMilliseconds;
        output.WriteLine($"{objects} objects: names {bytes / 1e6:F1} MB, read {read.Min():F0} ms, written {write.Min():F0} ms; whole: loaded in {load:F0} ms, {kept / 1e6:F0} MB kept; details of {details.Length} tables {asked:F1} ms");
        Assert.True((await h.Rpc.MetaSnapshot(new SnapshotParams { ProfileId = "big", Database = "shop" })).NamesOnly);
        Assert.True(bytes <= 20_000_000, $"{bytes} bytes");
        Assert.True(kept <= 250_000_000, $"{kept} bytes kept");
        // The names alone, and not everything read and most of it thrown away, as before: a share of the whole load, on whatever machine.
        Assert.True(read.Min() <= load / 2, $"the names took {read.Min():F0} ms, the whole schema {load:F0} ms");
        // The target (§14 #9e) on a quiet machine; else only that it is no whole order slower (4,022 ms beside other work on 2026-12-27, 1,391 ms alone).
        Assert.True(read.Min() + write.Min() <= (Work.Strict ? 3_000 : TestTime.Budget(12_000)), $"read {read.Min():F0} ms, written {write.Min():F0} ms");
        Assert.Equal(200, details.Length);

        // meta.columns (slice 4) over every column, a name that each table has included.
        var name = h.Services.Metadata.Cache.Get("big", "shop")!.Objects.First(o => o.Kind == ObjectKind.Table).Columns![^1].Name;
        foreach (var (what, p) in new[] { ("in every table", name[..2]), ("in none", "zz"), ("after an alias", "") })
        {
            var search = new List<double>();
            for (var i = 0; i < 5; i++)
            {
                sw.Restart();
                _ = await h.Rpc.MetaColumns(new ColumnsParams { ProfileId = "big", Database = "shop", Prefix = p, Alias = p == "" ? "cu" : null });
                search.Add(sw.Elapsed.TotalMilliseconds);
            }
            output.WriteLine($"columns by their first letters, {what}: {search.Min():F0} ms at best, {search.Max():F0} ms at most");
            // The target is 400 ms (§14 #4g) on a quiet machine; a Debug build on a loaded one gets five times that.
            Assert.True(search.Min() <= TestTime.Budget(2_000), $"{what}: {search.Min():F0} ms");
        }
    }
}
