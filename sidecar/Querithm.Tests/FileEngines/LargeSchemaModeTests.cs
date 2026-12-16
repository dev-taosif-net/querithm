using System.Diagnostics;
using System.Text.Json;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core;
using Querithm.Core.Metadata;
using Querithm.Core.Store;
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
        [new SqlServerProvider(), new PostgresProvider(), new CockroachDbProvider(), new MySqlProvider(), new TiDbProvider(), new OracleProvider(), new SqliteProvider(), new DuckDbProvider(), new ClickHouseProvider()];

    public static TheoryData<Engine> Engines => new(Every().Select(p => p.Engine));

    /// <summary>One of each shape of details: columns, columns and parameters, parameters, indexes alone, a comment alone, members, nothing.</summary>
    static (List<ObjectStamp> Stamps, MetadataBundle Details) Shapes()
    {
        List<ObjectStamp> stamps =
        [
            new(1, "s", "orders", ObjectKind.Table, 7, null), new(2, "s", "top_orders", ObjectKind.Tvf, 7, null), new(3, "s", "pay", ObjectKind.Proc, 7, null),
            new(4, "s", "bare", ObjectKind.Table, 7, null), new(5, "s", "seq", ObjectKind.Sequence, 7, null), new(6, "s", "pkg", ObjectKind.Package, 7, null),
            new(7, "s", "total", ObjectKind.Func, 7, "int"), new(8, "s", "tr", ObjectKind.Trigger, 7, null, ParentObjectId: 1), new(9, "s", "syn", ObjectKind.Synonym, 7, null, TargetObjectId: 1),
            new(10, "s", "old", ObjectKind.View, 7, null, Note: "invalid"),
        ];
        ColumnRow C(long id, int n, string name) => new(id, n, name, "int", null, null, null, n > 1, n == 1, false, null, "what it is");
        return (stamps, new MetadataBundle(
            [C(1, 1, "id"), C(1, 2, "customer_id"), C(2, 1, "id")], [new ParamRow(2, 1, "n", "int", null, false, false), new ParamRow(3, 1, "a", "int", null, false, false), new ParamRow(3, 2, "b", "int", null, true, false)],
            [new IndexRow(1, "pk", true, true, ["id"]), new IndexRow(4, "ix", false, false, ["x"])], [new FkRow("fk", 1, 1, [new FkColumnPair { Parent = "customer_id", Referenced = "id" }])],
            Members: [new MemberRow(6, 1, "P(A IN NUMBER)")], Comments: [new ObjectNote(5, "numbers the orders"), new ObjectNote(1, "every order")]));
    }

    [Theory, MemberData(nameof(Engines))]
    public async Task A_schema_past_the_limit_is_sent_by_name_and_its_details_by_id(Engine engine)
    {
        await using var h = new TestHost(Every());
        var (stamps, details) = Shapes();
        h.Services.Metadata.Store.ApplyRefresh("big", "db", true, stamps, [], details, "16", ["a note"], ["s"]);
        Task<SchemaSnapshot> Ask() => h.Rpc.MetaSnapshot(new SnapshotParams { ProfileId = "big", Database = "db" });

        // Under the limit nothing changed: whole, and no flag.
        var whole = await Ask();
        Assert.Null(whole.NamesOnly);
        Assert.All(whole.Objects, o => Assert.Null(o.DetailCount));
        Assert.Equal(2, whole.Objects.Single(o => o.Name == "orders").Columns!.Length);

        h.Services.Metadata.SentDetails = 4; // eight columns, parameters and indexes are stored
        var names = await Ask();
        Assert.True(names.NamesOnly);
        Assert.Equal(whole.Objects.Select(o => (o.Id, o.Schema, o.Name, o.Kind, o.ReturnType, o.ParentObjectId, o.TargetObjectId, o.Note)), names.Objects.Select(o => (o.Id, o.Schema, o.Name, o.Kind, o.ReturnType, o.ParentObjectId, o.TargetObjectId, o.Note)));
        Assert.All(names.Objects, o => Assert.True(o is { Columns: null, Params: null, Indexes: null, Members: null, Comment: null }));
        var counts = names.Objects.ToDictionary(o => o.Name, o => o.DetailCount);
        Assert.Equal((2, 1, 2, 0, 0, 0), (counts["orders"], counts["top_orders"], counts["pay"], counts["bare"], counts["seq"], counts["pkg"]));
        Assert.All(new[] { "total", "tr", "syn", "old" }, n => Assert.Null(counts[n])); // nothing was left out
        Assert.Equal((whole.Fks.Length, "a note", "s", whole.Status, whole.ServerVersion), (names.Fks.Length, names.Notes![0], names.SearchPath![0], names.Status, names.ServerVersion));

        // The details of the ones asked for are the whole snapshot's, an id nobody has is left out, and too many are refused.
        var asked = await h.Rpc.MetaObjects(new ObjectsParams { ProfileId = "big", Database = "db", Ids = [1, 3, 6, 99] });
        string Text(IEnumerable<SnapObject> objects) => JsonSerializer.Serialize(objects.OrderBy(o => o.Id), Json.CreateRpc());
        Assert.Equal(Text(whole.Objects.Where(o => o.Id is 1 or 3 or 6)), Text(asked));
        var refused = await Assert.ThrowsAsync<QuerithmException>(() => h.Rpc.MetaObjects(new ObjectsParams { ProfileId = "big", Database = "db", Ids = new long[MetadataService.MaxDetailIds + 1] }));
        Assert.Equal("invalid", refused.Code);
        Assert.Equal("invalid", (await Assert.ThrowsAsync<QuerithmException>(() => h.Rpc.MetaForeignKeys(new ForeignKeysParams { ProfileId = "big", Database = "db", Ids = new long[MetadataService.MaxDetailIds + 1] }))).Code);

        // Tier 2 keeps full knowledge: the sidecar's own snapshot has the columns.
        var items = await h.Rpc.LangComplete(new CompleteParams { DocId = "t", Text = engine == Engine.Oracle ? "SELECT o. FROM \"s\".\"orders\" o" : "SELECT o. FROM s.orders o", Offset = 9, Dialect = Every().Single(p => p.Engine == engine).Dialect, ProfileId = "big", Database = "db" });
        Assert.Contains(items, i => i.Label == "customer_id");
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
        await Run("CREATE TEMP TABLE scratch (x INTEGER)");
        await rpc.MetaRefresh(new RefreshParams { ProfileId = p.Id, Database = database, SessionId = sid, Full = true });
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
        GC.Collect();
        var before = GC.GetTotalMemory(true);
        sw.Restart();
        var held = h.Services.Metadata.Store.Load("big", "shop");
        var load = sw.Elapsed.TotalMilliseconds;
        var kept = GC.GetTotalMemory(true) - before;
        GC.KeepAlive(held);
        sw.Restart();
        var details = await h.Rpc.MetaObjects(new ObjectsParams { ProfileId = "big", Database = "shop", Ids = Enumerable.Range(500, 200).Select(i => (long)i).ToArray() });
        var asked = sw.Elapsed.TotalMilliseconds;
        output.WriteLine($"{objects} objects: names {bytes / 1e6:F1} MB, read {read.Min():F0} ms, written {write.Min():F0} ms; whole: loaded in {load:F0} ms, {kept / 1e6:F0} MB kept; details of {details.Length} tables {asked:F1} ms");
        Assert.True((await h.Rpc.MetaSnapshot(new SnapshotParams { ProfileId = "big", Database = "shop" })).NamesOnly);
        Assert.True(bytes <= 20_000_000, $"{bytes} bytes");
        Assert.True(kept <= 250_000_000, $"{kept} bytes kept");
        Assert.True(read.Min() + write.Min() <= 3_000, $"read {read.Min():F0} ms, written {write.Min():F0} ms");
        Assert.Equal(200, details.Length);
    }
}
