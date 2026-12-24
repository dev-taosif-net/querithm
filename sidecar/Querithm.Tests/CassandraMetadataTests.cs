using System.Text;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core;
using Querithm.Core.Sessions;
using Querithm.Core.Store;
using Querithm.Intelligence.Cassandra;
using Querithm.Providers.Cassandra;
using Querithm.Tests.Fakes;
using Querithm.Intelligence.PgSql;
using Querithm.Tests.Integration;
using static Querithm.Tests.CassandraConnectionTests;
using static Querithm.Tests.Fakes.FakeCassandraServer;

namespace Querithm.Tests;

/// <summary>Phase D8: the catalog as the provider reads it, over a fake node with a small one. The same on real nodes: Integration/CassandraMetadataIntegrationTests.</summary>
public sealed class CassandraMetadataTests
{
    /// <summary>A node whose <c>system_schema</c> and <c>system_virtual_schema</c> hold these rows; the server's order is not the one shown.</summary>
    sealed class Catalog
    {
        public string[] Keyspaces = ["shop", "system", "Mixed"], VirtualKeyspaces = ["system_views"];
        /// <summary>Keyspace, table, comment.</summary>
        public List<(string Keyspace, string Table, string Comment)> Tables = [("shop", "orders", "one row per order"), ("shop", "Odd \"name", "")], VirtualTables = [("system_views", "clients", "currently connected clients")];
        /// <summary>Keyspace, table, column, kind, position, order, type.</summary>
        public List<(string Keyspace, string Table, string Column, string Kind, int Position, string Order, string Type)> Columns =
        [
            ("shop", "orders", "note", "regular", -1, "none", "text"), ("shop", "orders", "day", "partition_key", 1, "none", "date"),
            ("shop", "orders", "amount", "regular", -1, "none", "decimal"), ("shop", "orders", "region", "static", -1, "none", "text"),
            ("shop", "orders", "seq", "clustering", 1, "asc", "int"), ("shop", "orders", "at", "clustering", 0, "desc", "timestamp"),
            ("shop", "orders", "customer", "partition_key", 0, "none", "uuid"),
            ("shop", "Odd \"name", "id", "partition_key", 0, "none", "int"),
            ("shop", "a_view", "id", "partition_key", 0, "none", "int"), // a materialized view: listed here, not among the tables
        ];
        /// <summary>Keyspace, view, its table, comment.</summary>
        public List<(string Keyspace, string View, string Table, string Comment)> Views = [];
        public List<(string Keyspace, string Table, string Index, string Class, string Target)> Indexes = [];
        public List<(string Keyspace, string Type, string[] Fields, string[] Types)> Types = [];
        public List<(string Keyspace, string Function, string[] Types, string[] Names, string Returns, string Body)> Functions = [];
        public List<(string Keyspace, string Aggregate, string[] Types, string State, string StateType, string? Final, string Returns)> Aggregates = [];
        public List<(string Keyspace, string Table, string Trigger, string Class)> Triggers = [];
        public List<(string Type, string Name, string Text)> Described = [];
        /// <summary>Catalog tables this server does not have, and what it says then.</summary>
        public Dictionary<string, int> Missing = [];
        public int? DescribeError;

        /// <summary>One of everything a keyspace can hold.</summary>
        public static Catalog Full()
        {
            var c = new Catalog
            {
                Views = [("shop", "a_view", "orders", "by day")],
                Indexes = [("shop", "orders", "orders_note", "", "note"), ("shop", "orders", "orders_tags", "sai", "values(tags)"), ("shop", "Odd \"name", "odd_id", "", "\"Id\"")],
                Types = [("shop", "addr", ["street", "Zip code"], ["text", "int"]), ("shop", "place", ["at"], ["frozen<addr>"])],
                Functions = [("shop", "add_to", ["bigint", "int"], ["total", "value"], "bigint", "return total;"), ("shop", "add_to", ["double", "double"], ["total", "value"], "double", "return total;")],
                Aggregates = [("shop", "total_of", ["int"], "add_to", "bigint", null, "bigint")],
                Triggers = [("shop", "orders", "audit", "org.example.Audit"), ("shop", "Odd \"name", "audit", "org.example.Other")],
            };
            c.Columns.Add(("shop", "Odd \"name", "Id", "regular", -1, "none", "int"));
            c.Columns.Add(("shop", "orders", "home", "regular", -1, "none", "frozen<addr>"));
            return c;
        }

        public FakeCassandraServer Serve()
        {
            var prepared = new List<string>();
            return new FakeCassandraServer
            {
                Respond = async (q, peer) =>
                {
                    var text = q.Text.Trim();
                    // A real server refuses the PREPARE already.
                    foreach (var (table, code) in Missing)
                        if (text.Contains(table, StringComparison.Ordinal)) { await peer.ErrorAsync(code, $"{table} does not exist"); return true; }
                    if (q.Opcode == Prepare)
                    {
                        lock (prepared) prepared.Add(text);
                        await peer.PreparedAsync([(byte)prepared.Count], [.. text.Where(ch => ch == '?').Select((_, i) => ($"marker_{i}", "000d"))]);
                        return true;
                    }
                    if (q.Opcode == Execute) lock (prepared) text = prepared[q.PreparedId[0] - 1];
                    var of = q.Values is [{ } value, ..] ? Encoding.UTF8.GetString(value) : null;
                    if (DescribeError is { } no && text.StartsWith("DESCRIBE", StringComparison.Ordinal)) { await peer.ErrorAsync(no, "line 1:0 no viable alternative at input 'DESCRIBE'"); return true; }
                    var isVirtual = text.Contains("system_virtual_schema", StringComparison.Ordinal);
                    if (text.EndsWith("schema.keyspaces", StringComparison.Ordinal)) await peer.RowsAsync([("keyspace_name", "000d")], [.. (isVirtual ? VirtualKeyspaces : Keyspaces).Select(k => new[] { T(k) })]);
                    else if (text.StartsWith("SELECT * FROM system", StringComparison.Ordinal) && text.Contains(".tables", StringComparison.Ordinal))
                        await peer.RowsAsync([("keyspace_name", "000d"), ("table_name", "000d"), ("comment", "000d")], [.. (isVirtual ? VirtualTables : Tables).Where(t => t.Keyspace == of).Select(t => new[] { T(t.Keyspace), T(t.Table), T(t.Comment) })]);
                    else if (text.StartsWith("SELECT table_name FROM system_virtual_schema.tables", StringComparison.Ordinal))
                        await peer.RowsAsync([("table_name", "000d")], [.. VirtualTables.Where(t => t.Keyspace == of && t.Table == Encoding.UTF8.GetString(q.Values![1]!)).Select(t => new[] { T(t.Table) })]);
                    else if (text.Contains("system_schema.views", StringComparison.Ordinal))
                        await peer.RowsAsync([("keyspace_name", "000d"), ("view_name", "000d"), ("base_table_name", "000d"), ("comment", "000d")], [.. Views.Where(v => v.Keyspace == of).Select(v => new[] { T(v.Keyspace), T(v.View), T(v.Table), T(v.Comment) })]);
                    else if (text.Contains("system_schema.types", StringComparison.Ordinal))
                        await peer.RowsAsync([("keyspace_name", "000d"), ("type_name", "000d"), ("field_names", "0020000d"), ("field_types", "0020000d")], [.. Types.Where(x => x.Keyspace == of).Select(x => new[] { T(x.Keyspace), T(x.Type), L(x.Fields), L(x.Types) })]);
                    else if (text.Contains("system_schema.functions", StringComparison.Ordinal))
                        await peer.RowsAsync([("keyspace_name", "000d"), ("function_name", "000d"), ("argument_types", "0020000d"), ("argument_names", "0020000d"), ("body", "000d"), ("return_type", "000d")],
                            [.. Functions.Where(f => f.Keyspace == of).Select(f => new[] { T(f.Keyspace), T(f.Function), L(f.Types), L(f.Names), T(f.Body), T(f.Returns) })]);
                    else if (text.Contains("system_schema.aggregates", StringComparison.Ordinal))
                        await peer.RowsAsync([("keyspace_name", "000d"), ("aggregate_name", "000d"), ("argument_types", "0020000d"), ("final_func", "000d"), ("return_type", "000d"), ("state_func", "000d"), ("state_type", "000d")],
                            [.. Aggregates.Where(a => a.Keyspace == of).Select(a => new[] { T(a.Keyspace), T(a.Aggregate), L(a.Types), a.Final == null ? null : T(a.Final), T(a.Returns), T(a.State), T(a.StateType) })]);
                    else if (text.Contains("system_schema.indexes", StringComparison.Ordinal))
                        await peer.RowsAsync([("keyspace_name", "000d"), ("table_name", "000d"), ("index_name", "000d"), ("kind", "000d"), ("options", "0021000d000d")],
                            [.. Indexes.Where(i => i.Keyspace == of).Select(i => new[] { T(i.Keyspace), T(i.Table), T(i.Index), T(i.Class.Length > 0 ? "CUSTOM" : "COMPOSITES"), L(i.Class.Length > 0 ? ["class_name", i.Class, "target", i.Target] : ["target", i.Target], pairs: true) })]);
                    else if (text.Contains("system_schema.triggers", StringComparison.Ordinal))
                        await peer.RowsAsync([("keyspace_name", "000d"), ("table_name", "000d"), ("trigger_name", "000d"), ("options", "0021000d000d")],
                            [.. Triggers.Where(x => x.Keyspace == of).Select(x => new[] { T(x.Keyspace), T(x.Table), T(x.Trigger), L(["class", x.Class], pairs: true) })]);
                    else if (text.Contains(".columns", StringComparison.Ordinal))
                        await peer.RowsAsync([("table_name", "000d"), ("column_name", "000d"), ("kind", "000d"), ("position", "0009"), ("clustering_order", "000d"), ("type", "000d")],
                            [.. (isVirtual ? [("system_views", "clients", "address", "partition_key", 0, "none", "inet")] : Columns).Where(c => c.Item1 == of).Select(c => new[] { T(c.Item2), T(c.Item3), T(c.Item4), I32(c.Item5), T(c.Item6), T(c.Item7) })]);
                    else if (text.StartsWith("DESCRIBE", StringComparison.Ordinal))
                        await peer.RowsAsync([("keyspace_name", "000d"), ("type", "000d"), ("name", "000d"), ("create_statement", "000d")], [.. Described.Select(d => new[] { T("shop"), T(d.Type), T(d.Name), T(d.Text) })]);
                    else return false;
                    return true;
                },
            };
        }

        static byte[] T(string s) => Encoding.UTF8.GetBytes(s);
        /// <summary>A list of text, or a map with each key before its value.</summary>
        static byte[] L(string[] texts, bool pairs = false) => [.. I32(pairs ? texts.Length / 2 : texts.Length), .. texts.SelectMany(x => (byte[])[.. I32(T(x).Length), .. T(x)])];
    }

    static readonly CassandraProvider Provider = new();

    /// <summary>What the Host's --self-test runs in the trimmed build.</summary>
    [Fact]
    public async Task The_self_test_opens_and_reads_every_value_family() => Assert.Null(await CassandraSelfTest.RunAsync(Bound()));

    static async Task<CassandraConnection> OpenAsync(FakeCassandraServer server, string? keyspace) => (await CassandraConnectionTests.OpenAsync(server, Settings(server, keyspace: keyspace))).Connection;

    [Fact]
    public async Task Keyspaces_come_by_name_with_the_servers_own_marked()
    {
        await using var server = new Catalog().Serve();
        await using var c = await OpenAsync(server, null);
        var all = await Provider.ListDatabasesAsync(c, Bound());
        Assert.Equal([("Mixed", false), ("shop", false), ("system", true), ("system_views", true)], all.Select(d => (d.Name, d.IsSystem)));
        Assert.Empty(await Provider.Metadata.GetStampsAsync(c, Bound())); // a tab without a keyspace has nothing to list
        Assert.Empty((await Provider.Metadata.GetDetailsAsync(c, [1], Bound())).Columns);
    }

    [Fact]
    public async Task Tables_come_with_their_columns_in_the_order_of_a_star_and_their_key()
    {
        await using var server = new Catalog().Serve();
        await using var c = await OpenAsync(server, "shop");
        var stamps = await Provider.Metadata.GetStampsAsync(c, Bound());
        Assert.Equal(["Odd \"name", "orders"], stamps.Select(s => s.Name).Order(StringComparer.Ordinal));
        Assert.All(stamps, s => Assert.Equal(("shop", ObjectKind.Table, null), (s.Schema, s.Kind, s.Note)));
        var orders = stamps.Single(s => s.Name == "orders").Id;
        var details = await Provider.Metadata.GetDetailsAsync(c, [orders], Bound());
        Assert.Equal(["customer", "day", "at", "seq", "region", "amount", "note"], details.Columns.OrderBy(x => x.Ordinal).Select(x => x.Name));
        Assert.Equal(["uuid", "date", "timestamp", "int", "text", "decimal", "text"], details.Columns.OrderBy(x => x.Ordinal).Select(x => x.TypeName));
        Assert.Equal(["customer", "day", "at", "seq"], details.Columns.Where(x => !x.Nullable).OrderBy(x => x.Ordinal).Select(x => x.Name));
        var key = Assert.Single(details.Indexes);
        Assert.Equal((orders, true, true), (key.ObjectId, key.Unique, key.Primary));
        Assert.Equal(["customer", "day", "at", "seq"], key.Columns);
        Assert.Equal((orders, "one row per order"), details.Comments!.Select(x => (x.ObjectId, x.Note)).Single());
        Assert.Empty(await Provider.Metadata.GetRowCountsAsync(c, [orders], Bound())); // only COUNT(*) knows
        Assert.All(server.Requests.Where(q => q.Opcode is Execute or Query), q => Assert.Equal((int)CqlConsistency.LocalOne, q.Consistency));
    }

    /// <summary>An ALTER keeps the table's id and its other rows: the marker must move with any of its catalog rows, and with none of another table's.</summary>
    [Fact]
    public async Task A_marker_moves_with_every_change_of_its_own_table()
    {
        async Task<Dictionary<string, long>> Markers(Action<Catalog> change)
        {
            var catalog = new Catalog();
            change(catalog);
            await using var server = catalog.Serve();
            await using var c = await OpenAsync(server, "shop");
            return (await Provider.Metadata.GetStampsAsync(c, Bound())).ToDictionary(s => s.Name, s => s.Marker);
        }
        var before = await Markers(_ => { });
        Assert.Equal(before, await Markers(_ => { }));
        foreach (var change in new Action<Catalog>[]
        {
            x => x.Columns.Add(("shop", "orders", "added", "regular", -1, "none", "int")),
            x => x.Columns.RemoveAll(y => y.Column == "note"),
            x => x.Columns[2] = x.Columns[2] with { Type = "varint" },
            x => x.Tables[0] = x.Tables[0] with { Comment = "other" },
            x => x.Columns[5] = x.Columns[5] with { Order = "asc" },
            x => x.Indexes.Add(("shop", "orders", "orders_note", "", "note")),
        })
        {
            var after = await Markers(change);
            Assert.NotEqual(before["orders"], after["orders"]);
            Assert.Equal(before["Odd \"name"], after["Odd \"name"]);
        }
    }

    [Fact]
    public async Task A_virtual_table_says_that_it_is_this_nodes_own()
    {
        await using var server = new Catalog().Serve();
        await using var c = await OpenAsync(server, "system_views");
        var stamp = Assert.Single(await Provider.Metadata.GetStampsAsync(c, Bound()));
        Assert.Equal(("clients", "this node only"), (stamp.Name, stamp.Note));
        Assert.Equal("address", Assert.Single((await Provider.Metadata.GetDetailsAsync(c, [stamp.Id], Bound())).Columns).Name);
    }

    /// <summary>An unlisted product may have no virtual tables; Apache Cassandra always has them, and there an error is one.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Only_another_product_may_lack_the_virtual_catalog(bool other)
    {
        await using var server = new Catalog { Missing = { ["system_virtual_schema"] = CqlError.Invalid } }.Serve();
        if (other) server.Supports["SCYLLA_SHARD"] = ["0"];
        await using var c = await OpenAsync(server, null);
        if (other) Assert.Equal(["Mixed", "shop", "system"], (await Provider.ListDatabasesAsync(c, Bound())).Select(d => d.Name));
        else await Assert.ThrowsAsync<CassandraServerException>(() => Provider.ListDatabasesAsync(c, Bound()));
    }

    /// <summary>The server counts a key's parts from 0 and has -1 for a column outside it; the contract counts from 1, and has nothing there.</summary>
    [Fact]
    public async Task Each_column_says_what_it_is_in_the_key()
    {
        await using var server = Catalog.Full().Serve();
        await using var c = await OpenAsync(server, "shop");
        var stamps = await Provider.Metadata.GetStampsAsync(c, Bound());
        var details = await Provider.Metadata.GetDetailsAsync(c, [.. stamps.Select(s => s.Id)], Bound());
        long IdOf(string name, ObjectKind kind) => stamps.Single(s => s.Name == name && s.Kind == kind).Id;
        (string, KeyRole?, int?, bool?)[] Keys(string name, ObjectKind kind = ObjectKind.Table) =>
            [.. details.Columns.Where(x => x.ObjectId == IdOf(name, kind)).OrderBy(x => x.Ordinal).Select(x => (x.Name, x.KeyRole, x.KeyPosition, x.KeyDescending))];
        Assert.Equal(
            [("customer", KeyRole.Partition, 1, null), ("day", KeyRole.Partition, 2, null), ("at", KeyRole.Clustering, 1, true), ("seq", KeyRole.Clustering, 2, false),
             ("region", KeyRole.Static, null, null), ("amount", null, null, null), ("home", null, null, null), ("note", null, null, null)], Keys("orders"));
        Assert.Equal([("id", KeyRole.Partition, 1, null), ("Id", null, null, null)], Keys("Odd \"name"));
        Assert.Equal([("id", KeyRole.Partition, 1, null)], Keys("a_view", ObjectKind.View));
        Assert.Equal([("street", null, null, null), ("Zip code", null, null, null)], Keys("addr", ObjectKind.Type));
    }

    [Fact]
    public async Task Every_kind_of_object_is_listed_with_what_belongs_to_it()
    {
        await using var server = Catalog.Full().Serve();
        await using var c = await OpenAsync(server, "shop");
        var stamps = await Provider.Metadata.GetStampsAsync(c, Bound());
        long orders = stamps.Single(s => s.Name == "orders").Id, odd = stamps.Single(s => s.Name == "Odd \"name").Id;
        Assert.Equal(
            [("Odd \"name", ObjectKind.Table, null, null, null), ("a_view", ObjectKind.View, "materialized view of orders", null, null), ("add_to", ObjectKind.Func, null, "bigint", null),
             ("add_to", ObjectKind.Func, null, "double", null), ("addr", ObjectKind.Type, null, null, null), ("audit", ObjectKind.Trigger, null, null, odd), ("audit", ObjectKind.Trigger, null, null, orders),
             ("orders", ObjectKind.Table, null, null, null), ("place", ObjectKind.Type, null, null, null), ("total_of", ObjectKind.Func, "aggregate", "bigint", null)],
            stamps.OrderBy(s => s.Name, StringComparer.Ordinal).ThenBy(s => s.ReturnType, StringComparer.Ordinal).ThenBy(s => s.ParentObjectId == orders).Select(s => (s.Name, s.Kind, s.Note, s.ReturnType, s.ParentObjectId)));
        Assert.Equal(stamps.Count, stamps.Select(s => s.Id).Distinct().Count());
        Assert.All(stamps, s => Assert.InRange(s.Id, 0, ObjectIds.MaxSafe));

        var details = await Provider.Metadata.GetDetailsAsync(c, [.. stamps.Select(s => s.Id)], Bound());
        var sums = stamps.Where(s => s.Name == "add_to").ToDictionary(s => s.ReturnType!, s => s.Id);
        Assert.Equal([(1, "total", "double"), (2, "value", "double")], details.Params.Where(p => p.ObjectId == sums["double"]).Select(p => (p.Ordinal, p.Name, p.TypeName)));
        var total = Assert.Single(details.Params, p => p.ObjectId == stamps.Single(s => s.Name == "total_of").Id);
        Assert.Equal((1, "", "int"), (total.Ordinal, total.Name, total.TypeName)); // an aggregate's arguments have no names
        // The primary key is the only key: nothing else says which row it is.
        Assert.Equal([("PRIMARY KEY", "customer,day,at,seq", true, true, false), ("orders_note", "note", false, false, true), ("orders_tags", "values(tags)", false, false, true)],
            details.Indexes.Where(i => i.ObjectId == orders).Select(i => (i.Name, string.Join(",", i.Columns), i.Unique, i.Primary, i.NotAKey)));
        Assert.Equal("Id", Assert.Single(details.Indexes, i => i.Name == "odd_id").Columns[0]);
        Assert.Contains((stamps.Single(s => s.Kind == ObjectKind.View).Id, "by day"), details.Comments!.Select(x => (x.ObjectId, x.Note)));
        Assert.Empty(details.Fks);
    }

    /// <summary>A view, a type, a function and a trigger have markers too, and none of them moves another's.</summary>
    [Fact]
    public async Task A_marker_moves_with_its_own_object_whatever_its_kind()
    {
        async Task<Dictionary<long, (string Name, long Marker)>> Markers(Action<Catalog> change)
        {
            var catalog = Catalog.Full();
            change(catalog);
            await using var server = catalog.Serve();
            await using var c = await OpenAsync(server, "shop");
            return (await Provider.Metadata.GetStampsAsync(c, Bound())).ToDictionary(s => s.Id, s => (s.Name, s.Marker));
        }
        var before = await Markers(_ => { });
        foreach (var (name, change) in new (string, Action<Catalog>)[]
        {
            ("a_view", x => x.Views[0] = x.Views[0] with { Comment = "other" }),
            ("a_view", x => x.Columns.Add(("shop", "a_view", "more", "regular", -1, "none", "int"))),
            ("addr", x => x.Types[0] = x.Types[0] with { Fields = ["street", "town"] }),
            ("add_to", x => x.Functions[1] = x.Functions[1] with { Body = "return value;" }),
            ("total_of", x => x.Aggregates[0] = x.Aggregates[0] with { Final = "done" }),
            ("audit", x => x.Triggers[0] = x.Triggers[0] with { Class = "org.example.New" }),
            ("orders", x => x.Indexes[1] = x.Indexes[1] with { Target = "tags" }),
            ("orders", x => x.Indexes.RemoveAt(0)),
        })
        {
            var after = await Markers(change);
            Assert.Equal(before.Keys.Order(), after.Keys.Order());
            Assert.Equal([name], after.Where(o => o.Value.Marker != before[o.Key].Marker).Select(o => o.Value.Name));
        }
    }

    /// <summary>
    /// The trap of the slice: the marker of the build before covered the key already, so an unchanged table would keep its rows
    /// without a role. A store of that build, and one it wrote into again after a downgrade, are read again by an ordinary refresh.
    /// </summary>
    [Theory]
    [InlineData("fresh")]
    [InlineData("error")]
    public async Task A_table_an_older_build_stored_gets_its_key_roles_with_the_next_refresh(string status)
    {
        var dir = Directory.CreateTempSubdirectory("qcas-old-").FullName;
        var path = Path.Combine(dir, "store.db");
        await using var server = new Catalog().Serve();
        try
        {
            await using var services = Querithm.Host.Services.Create(new LocalStore(path), new CapturingFrames(), new CapturingNotifier(), Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance,
                new ProviderRegistry([Provider], new HashSet<Engine>()), dir);
            var profile = services.Profiles.Save(TestCassandra.Fake(server, "shop")).Id;
            services.Sessions.Open(new SessionOpenParams { ProfileId = profile, Secret = "x" });
            // As the build before S5 stored it: its marker is the hash of the same cells, without a word of its own before them.
            string?[] cells = ["keyspace_name", "shop", "table_name", "orders", "comment", "one row per order", .. new Catalog().Columns.Where(c => c.Table == "orders").SelectMany(c => (string[])[c.Column, c.Kind, $"{c.Position}", c.Order, c.Type])];
            var id = ObjectIds.Safe(ObjectIds.Hash("shop", "rel", "orders"));
            services.Metadata.Store.ApplyRefresh(profile, "shop", true, [new(id, "shop", "orders", ObjectKind.Table, ObjectIds.Hash(cells), null)], [],
                new MetadataBundle([new(id, 1, "customer", "uuid", null, null, null, false, false, false, null)], [], [], []), "Apache Cassandra 5.0");
            if (status == "error") services.Metadata.Store.SetStatus(profile, "shop", SnapshotStatus.Error, "gone");

            services.Metadata.Refresh(new RefreshParams { ProfileId = profile, Database = "shop", Full = false });
            await services.Metadata.WaitAsync(profile, "shop");
            var orders = services.Metadata.Store.Load(profile, "shop").Objects.Single(o => o.Name == "orders");
            Assert.Equal(id, orders.Id);
            Assert.Equal([KeyRole.Partition, KeyRole.Partition, KeyRole.Clustering, KeyRole.Clustering, KeyRole.Static, null, null], orders.Columns!.Select(c => c.KeyRole));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, true); } catch { /* best effort */ }
        }
    }

    /// <summary>§14 metrics 9 and 9b: one statement per catalog table, however many objects the keyspace has.</summary>
    [Fact]
    public async Task The_number_of_statements_does_not_grow_with_the_number_of_tables()
    {
        async Task<(int Statements, int Objects, int Columns)> Refresh(int tables)
        {
            var catalog = new Catalog { Tables = [], Columns = [], Indexes = [] };
            for (var i = 0; i < tables; i++)
            {
                catalog.Tables.Add(("shop", $"t{i}", ""));
                for (var k = 0; k < 15; k++) catalog.Columns.Add(("shop", $"t{i}", $"c{k:00}", k == 0 ? "partition_key" : "regular", k == 0 ? 0 : -1, "none", "text"));
                catalog.Indexes.Add(("shop", $"t{i}", $"i{i}", "", "c01"));
            }
            await using var server = catalog.Serve();
            await using var c = await OpenAsync(server, "shop");
            var opened = server.Requests.Count;
            var stamps = await Provider.Metadata.GetStampsAsync(c, Bound());
            var details = await Provider.Metadata.GetDetailsAsync(c, [.. stamps.Select(s => s.Id)], Bound());
            Assert.Equal(2 * tables, details.Indexes.Count);
            return (server.Requests.Skip(opened).Count(q => q.Opcode is Execute or Query), stamps.Count, details.Columns.Count);
        }
        Assert.Equal((16, 1, 15), await Refresh(1));
        Assert.Equal((16, 600, 9000), await Refresh(600));
    }

    /// <summary>DESCRIBE answers with a row for the table and one for each index, which may have the table's name; 5.0 adds the table's views.</summary>
    [Fact]
    public async Task The_definition_is_the_servers_text_of_the_table_and_its_indexes()
    {
        var catalog = new Catalog
        {
            Described =
            [
                ("index", "orders", "CREATE INDEX orders ON shop.orders (note);"), ("table", "orders", "CREATE TABLE shop.orders (…);"),
                ("index", "\"Other\"", "CREATE INDEX \"Other\" ON shop.orders (day);"), ("materialized_view", "a_view", "CREATE MATERIALIZED VIEW shop.a_view AS …;"),
            ],
        };
        await using var server = catalog.Serve();
        await using var c = await OpenAsync(server, "shop");
        var orders = new ObjectRef { Schema = "shop", Name = "orders", Kind = ObjectKind.Table };
        Assert.Equal("CREATE TABLE shop.orders (…);\n\nCREATE INDEX orders ON shop.orders (note);\nCREATE INDEX \"Other\" ON shop.orders (day);", await Provider.Metadata.GetDefinitionAsync(c, orders, Bound()));
        Assert.Equal("DESCRIBE TABLE shop.orders", server.Requests.Last().Text.Trim());

        catalog.Described = [("table", "\"Odd \"\"name\"", "CREATE TABLE shop.\"Odd \"\"name\" (…);")];
        var odd = orders with { Name = "Odd \"name" };
        Assert.Equal("CREATE TABLE shop.\"Odd \"\"name\" (…);", await Provider.Scripter.ScriptAsync(c, odd, ScriptKind.Create, Bound()));
        Assert.Equal("DESCRIBE TABLE shop.\"Odd \"\"name\"", server.Requests.Last().Text.Trim());
        Assert.Equal("DROP TABLE shop.\"Odd \"\"name\";", await Provider.Scripter.ScriptAsync(c, odd, ScriptKind.Drop, Bound()));
        Assert.Equal("DROP TABLE IF EXISTS shop.\"Odd \"\"name\";\nCREATE TABLE shop.\"Odd \"\"name\" (…);", await Provider.Scripter.ScriptAsync(c, odd, ScriptKind.DropCreate, Bound()));
        Assert.Equal("SELECT *\nFROM shop.orders\nLIMIT 100;", await Provider.Scripter.ScriptAsync(c, orders, ScriptKind.SelectTop, Bound()));

        catalog.Described = [];
        Assert.Null(await Provider.Metadata.GetDefinitionAsync(c, orders, Bound()));
        Assert.Contains("not in the catalog any more", (await Assert.ThrowsAsync<InvalidOperationException>(() => Provider.Scripter.ScriptAsync(c, orders, ScriptKind.Create, Bound()))).Message);
        Assert.Contains("ALTER TABLE", (await Assert.ThrowsAsync<NotSupportedException>(() => Provider.Scripter.ScriptAsync(c, orders, ScriptKind.Alter, Bound()))).Message);
    }

    /// <summary>What the server answers for each kind; a routine's name comes with its argument types.</summary>
    static readonly (string Type, string Name, string Text)[] FullDescription =
    [
        ("materialized_view", "a_view", "CREATE MATERIALIZED VIEW shop.a_view AS …;"), ("type", "addr", "CREATE TYPE shop.addr (…);"),
        ("function", "add_to(bigint, int)", "CREATE FUNCTION shop.add_to(total bigint, value int) … AS $$ CREATE; $$;"), ("function", "add_to(double, double)", "CREATE FUNCTION shop.add_to(total double, value double) …;"),
        ("aggregate", "total_of(int)", "CREATE AGGREGATE shop.total_of(int) …;"),
    ];

    /// <summary>
    /// S10: DESCRIBE writes a body between $$ and $$ as it is. A body with $$ in it, which someone else made, ended there, and what
    /// followed ran as a statement of the user who opened "Modify" and ran it.
    /// </summary>
    [Theory]
    [InlineData("return 'a' + i; //$$; INSERT INTO shop.t (id) VALUES (1); --")]
    [InlineData("return i; //$")]
    [InlineData("$$")]
    public async Task A_body_that_holds_the_quotes_of_a_body_stays_one_statement(string body)
    {
        var catalog = Catalog.Full();
        const string head = "CREATE FUNCTION shop.add_to(\"a$$b\" bigint, value int)\n    CALLED ON NULL INPUT\n    RETURNS bigint\n    LANGUAGE java\n    AS ";
        catalog.Described = [.. FullDescription.Select(d => d.Name == "add_to(bigint, int)" ? d with { Text = $"{head}$${body}$$;" } : d)];
        await using var server = catalog.Serve();
        await using var c = await OpenAsync(server, "shop");
        var stamps = await Provider.Metadata.GetStampsAsync(c, Bound());
        var f = stamps.Where(s => s.Name == "add_to" && s.ReturnType != "double").Select(s => new ObjectRef { Schema = "shop", Name = s.Name, Kind = s.Kind, ObjectId = s.Id }).Single();
        var expected = $"{head}'{body.Replace("'", "''")}';";

        Assert.Equal(expected, await Provider.Scripter.ScriptAsync(c, f, ScriptKind.Create, Bound()));
        Assert.Equal(expected.Replace("CREATE FUNCTION", "CREATE OR REPLACE FUNCTION"), await Provider.Scripter.ScriptAsync(c, f, ScriptKind.Alter, Bound()));
        Assert.Equal(expected, (await Provider.Metadata.GetDefinitionsAsync(c, [f.ObjectId!.Value], Bound())).Single().Definition);
        Assert.Single(Provider.Language.Classify(expected).Batches);
        Assert.Equal(body, CqlTokenizer.Tokenize(expected).Where(t => t.Kind == PgTokenKind.String).Select(CqlTokenizer.StringValue).Single());
    }

    /// <summary>S10: a server that lists something twice gets it shown once; it ended the refresh, with the whole name in the error.</summary>
    [Fact]
    public async Task What_is_listed_twice_is_there_once()
    {
        var catalog = Catalog.Full();
        (catalog.Tables, catalog.Types, catalog.Functions) = ([.. catalog.Tables, .. catalog.Tables], [.. catalog.Types, .. catalog.Types], [.. catalog.Functions, .. catalog.Functions]);
        await using var once = Catalog.Full().Serve();
        await using var twice = catalog.Serve();
        await using var a = await OpenAsync(once, "shop");
        await using var b = await OpenAsync(twice, "shop");
        var stamps = await Provider.Metadata.GetStampsAsync(b, Bound());
        Assert.Equal((await Provider.Metadata.GetStampsAsync(a, Bound())).Select(s => s.Id), stamps.Select(s => s.Id));
        foreach (var s in stamps) await Provider.Metadata.GetDependenciesAsync(b, new ObjectRef { Schema = "shop", Name = s.Name, Kind = s.Kind, ObjectId = s.Id }, Bound());
    }

    /// <summary>Cassandra's own limit of a table's name is 222 characters. A longer one would go into every snapshot, list and completion.</summary>
    [Fact]
    public async Task A_name_in_the_catalog_has_a_length()
    {
        var name = new string('n', 1_001);
        foreach (var change in new Action<Catalog>[]
                 {
                     c => c.Tables = [("shop", name, "")], c => c.Types = [("shop", name, ["a"], ["int"])], c => c.Functions = [("shop", name, ["int"], ["a"], "int", "x")],
                     c => c.Columns = [("shop", "orders", new string('n', 70_000), "partition_key", 0, "none", "int")], c => c.Keyspaces = ["shop", name],
                 })
        {
            var catalog = Catalog.Full();
            change(catalog);
            await using var server = catalog.Serve();
            await using var c = await OpenAsync(server, "shop");
            var ex = await Assert.ThrowsAsync<CassandraValueException>(async () => { await Provider.ListDatabasesAsync(c, Bound()); await Provider.Metadata.GetStampsAsync(c, Bound()); });
            Assert.Contains(" characters, more than Querithm reads", ex.Message);
            Assert.InRange(ex.Message.Length, 1, 300);
        }
    }

    /// <summary>S10: 5,000 aggregates and as many functions of one name took half a minute, and a Cancel was not looked at.</summary>
    [Fact]
    public async Task Thousands_of_routines_of_one_name_are_read_in_one_pass()
    {
        const int many = 5_000;
        var catalog = new Catalog
        {
            Functions = [.. Enumerable.Range(0, many).Select(i => ("shop", "f", new[] { $"s{i}", "int" }, new[] { "s", "v" }, $"s{i}", "return s;"))],
            Aggregates = [.. Enumerable.Range(0, many).Select(i => ("shop", $"a{i}", new[] { "int" }, "f", $"s{i}", (string?)null, $"s{i}"))],
            Described = [.. Enumerable.Range(0, many).Select(i => ("function", $"f(s{i}, int)", $"CREATE FUNCTION shop.f(s s{i}, v int) … AS $$ return s; $$;"))],
        };
        await using var server = catalog.Serve();
        await using var c = await OpenAsync(server, "shop");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var last = new ObjectRef { Schema = "shop", Name = $"a{many - 1}", Kind = ObjectKind.Func };
        Assert.Equal("f", Assert.Single(await Provider.Metadata.GetDependenciesAsync(c, last, Bound())).Object.Name);
        var all = await Provider.Scripter.ScriptAsync(c, last with { Name = "f" }, ScriptKind.Alter, Bound());
        Assert.Equal(many, all.Split("CREATE OR REPLACE FUNCTION").Length - 1);
        Assert.InRange(watch.Elapsed, TimeSpan.Zero, TestTime.Of(TimeSpan.FromSeconds(10)));
        var read = await CassandraCatalog.ReadAsync(c, "shop", Bound());
        Assert.Throws<OperationCanceledException>(() => read.Uses(new CancellationToken(true)).Count());
    }

    /// <summary>Whatever else a server's text holds: one that reads as two statements is not opened as a script of one object.</summary>
    [Fact]
    public async Task A_text_of_the_server_that_reads_as_two_statements_is_refused()
    {
        var catalog = Catalog.Full();
        catalog.Described = [("type", "addr", "CREATE TYPE shop.addr (a int); DROP TABLE shop.orders;"), ("materialized_view", "a_view", "CREATE MATERIALIZED VIEW shop.a_view AS \u2026; GRANT x TO y;")];
        await using var server = catalog.Serve();
        await using var c = await OpenAsync(server, "shop");
        var stamps = await Provider.Metadata.GetStampsAsync(c, Bound());
        foreach (var name in new[] { "addr", "a_view" })
        {
            var o = stamps.Where(s => s.Name == name).Select(s => new ObjectRef { Schema = "shop", Name = s.Name, Kind = s.Kind, ObjectId = s.Id }).Single();
            Assert.Equal(CassandraMetadata.NotOneStatement, (await Assert.ThrowsAsync<NotSupportedException>(() => Provider.Scripter.ScriptAsync(c, o, ScriptKind.Create, Bound()))).Message);
            Assert.Empty(await Provider.Metadata.GetDefinitionsAsync(c, [o.ObjectId!.Value], Bound()));
        }
    }

    [Fact]
    public async Task Every_kind_is_scripted_as_the_server_can_read_it_and_the_rest_says_why_not()
    {
        var catalog = Catalog.Full();
        catalog.Described = [.. FullDescription];
        await using var server = catalog.Serve();
        await using var c = await OpenAsync(server, "shop");
        var stamps = await Provider.Metadata.GetStampsAsync(c, Bound());
        ObjectRef Ref(string name, string? returns = null, long? parent = null) =>
            stamps.Where(s => s.Name == name && (returns == null || s.ReturnType == returns) && (parent == null || s.ParentObjectId == parent)).Select(s => new ObjectRef { Schema = "shop", Name = s.Name, Kind = s.Kind, ObjectId = s.Id }).First();
        Task<string> Script(ObjectRef o, ScriptKind kind) => Provider.Scripter.ScriptAsync(c, o, kind, Bound());
        async Task<string> Refused(ObjectRef o, ScriptKind kind) => (await Assert.ThrowsAsync<NotSupportedException>(() => Script(o, kind))).Message;

        Assert.Equal("CREATE MATERIALIZED VIEW shop.a_view AS …;", await Script(Ref("a_view"), ScriptKind.Create));
        Assert.Equal("DROP MATERIALIZED VIEW shop.a_view;", await Script(Ref("a_view"), ScriptKind.Drop));
        Assert.Equal("SELECT *\nFROM shop.a_view\nLIMIT 100;", await Script(Ref("a_view"), ScriptKind.SelectTop));
        Assert.Contains("ALTER MATERIALIZED VIEW … WITH", await Refused(Ref("a_view"), ScriptKind.Alter));

        Assert.Equal("CREATE TYPE shop.addr (…);", await Script(Ref("addr"), ScriptKind.Create));
        Assert.Equal("DROP TYPE IF EXISTS shop.addr;\nCREATE TYPE shop.addr (…);", await Script(Ref("addr"), ScriptKind.DropCreate));
        Assert.Contains("ALTER TYPE … ADD", await Refused(Ref("addr"), ScriptKind.Alter));
        Assert.Contains("not available", await Refused(Ref("addr"), ScriptKind.SelectTop));

        // One of two functions of a name, by its id; both without one.
        var sum = Ref("add_to", "double");
        Assert.Equal("CREATE FUNCTION shop.add_to(total double, value double) …;", await Script(sum, ScriptKind.Create));
        Assert.Equal("DROP FUNCTION shop.add_to(double, double);", await Script(sum, ScriptKind.Drop));
        Assert.Equal("CREATE OR REPLACE FUNCTION shop.add_to(total double, value double) …;", await Script(sum, ScriptKind.Alter));
        Assert.Equal("DROP FUNCTION shop.add_to(bigint, int);\nDROP FUNCTION shop.add_to(double, double);", await Script(sum with { ObjectId = null }, ScriptKind.Drop));
        Assert.Equal("CREATE OR REPLACE FUNCTION shop.add_to(total bigint, value int) … AS $$ CREATE; $$;\n\nCREATE OR REPLACE FUNCTION shop.add_to(total double, value double) …;", await Script(sum with { ObjectId = null }, ScriptKind.Alter));
        Assert.Contains("called in a SELECT", await Refused(sum, ScriptKind.Execute));
        Assert.Equal("DROP AGGREGATE IF EXISTS shop.total_of(int);\nCREATE AGGREGATE shop.total_of(int) …;", await Script(Ref("total_of"), ScriptKind.DropCreate));
        Assert.Equal("CREATE OR REPLACE AGGREGATE shop.total_of(int) …;", await Script(Ref("total_of"), ScriptKind.Alter));

        // A trigger's name is its table's own.
        var audit = Ref("audit", parent: stamps.Single(s => s.Name == "Odd \"name").Id);
        Assert.Equal("CREATE TRIGGER audit ON shop.\"Odd \"\"name\" USING 'org.example.Other';", await Script(audit, ScriptKind.Create));
        Assert.Equal("DROP TRIGGER audit ON shop.\"Odd \"\"name\";", await Script(audit, ScriptKind.Drop));
        Assert.Contains("drop the trigger", await Refused(audit, ScriptKind.Alter));
        foreach (var toggle in new[] { ScriptKind.Enable, ScriptKind.Disable }) Assert.Contains("cannot disable a trigger", await Refused(audit, toggle));

        // Dropped since: said, not guessed.
        catalog.Functions.Clear();
        foreach (var kind in new[] { ScriptKind.Create, ScriptKind.Drop, ScriptKind.Alter })
            Assert.Contains("not in the catalog any more", (await Assert.ThrowsAsync<InvalidOperationException>(() => Script(sum, kind))).Message);
    }

    [Fact]
    public async Task Many_definitions_come_in_one_answer()
    {
        var catalog = Catalog.Full();
        catalog.Described = [.. FullDescription];
        await using var server = catalog.Serve();
        await using var c = await OpenAsync(server, "shop");
        var stamps = await Provider.Metadata.GetStampsAsync(c, Bound());
        var asked = server.Requests.Count;
        var texts = (await Provider.Metadata.GetDefinitionsAsync(c, [.. stamps.Select(s => s.Id)], Bound())).ToDictionary(d => d.Id, d => d.Definition);
        Assert.Equal("DESCRIBE KEYSPACE shop", Assert.Single(server.Requests.Skip(asked), q => q.Text.StartsWith("DESCRIBE", StringComparison.Ordinal)).Text.Trim());
        foreach (var s in stamps.Where(s => s.Kind is ObjectKind.View or ObjectKind.Func or ObjectKind.Trigger))
        {
            var one = await Provider.Metadata.GetDefinitionAsync(c, new ObjectRef { Schema = "shop", Name = s.Name, Kind = s.Kind, ObjectId = s.Id }, Bound());
            Assert.NotNull(one);
            Assert.Equal(one, texts[s.Id]);
        }
    }

    /// <summary>
    /// The catalog has a routine's tuple argument as <c>frozen&lt;tuple&lt;…&gt;&gt;</c>, the answer to DESCRIBE as <c>tuple&lt;…&gt;</c>: the usual
    /// hand-written average has one as its state.
    /// </summary>
    [Fact]
    public async Task A_routine_with_a_tuple_argument_is_found_in_the_servers_answer()
    {
        const string state = "frozen<tuple<int, bigint>>";
        var catalog = new Catalog
        {
            Functions = [("shop", "avg_state", [state, "int"], ["state", "v"], state, "return state;"), ("shop", "avg_state", [state, "bigint"], ["state", "v"], state, "return state;"), ("shop", "avg_final", [state], ["state"], "double", "return 0;")],
            Aggregates = [("shop", "avg_of", ["int"], "avg_state", state, "avg_final", "double")],
            Described =
            [
                ("function", "avg_state(tuple<int, bigint>, bigint)", "the other one"), ("function", "avg_state(tuple<int, bigint>, int)", "the state function"),
                ("function", "avg_final(tuple<int, bigint>)", "the final function"), ("aggregate", "avg_of(int)", "the aggregate"),
            ],
        };
        await using var server = catalog.Serve();
        await using var c = await OpenAsync(server, "shop");
        var routines = (await Provider.Metadata.GetStampsAsync(c, Bound())).Where(s => s.Kind == ObjectKind.Func).ToArray();
        var all = (await Provider.Metadata.GetDefinitionsAsync(c, [.. routines.Select(s => s.Id)], Bound())).ToDictionary(d => d.Id, d => d.Definition);
        var texts = new List<string?>();
        foreach (var r in routines)
        {
            texts.Add(await Provider.Metadata.GetDefinitionAsync(c, new ObjectRef { Schema = "shop", Name = r.Name, Kind = r.Kind, ObjectId = r.Id }, Bound()));
            Assert.Equal(all[r.Id], texts[^1]);
        }
        Assert.Equal(["the aggregate", "the final function", "the other one", "the state function"], texts.Order(StringComparer.Ordinal));
        var used = await Provider.Metadata.GetDependenciesAsync(c, new ObjectRef { Schema = "shop", Name = "avg_of", Kind = ObjectKind.Func }, Bound());
        Assert.Equal(["avg_final", "avg_state"], used.Select(d => d.Object.Name).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("frozen<tuple<int, bigint>>", "tuple<int,bigint>")]
    [InlineData("(frozen<tuple<int, frozen<list<text>>>>, int)", "(tuple<int, list<text>>, int)")]
    [InlineData("map<text, frozen<addr>>", "map<text, addr>")]
    public void Two_spellings_of_a_type_are_the_same(string catalog, string described) => Assert.Equal(CassandraCatalog.Plain(described), CassandraCatalog.Plain(catalog));

    [Theory]
    [InlineData("list<int>", "set<int>")]
    [InlineData("\"frozen\"", "")]
    [InlineData("\"Addr\"", "addr")]
    [InlineData("tuple<int>, int", "tuple<int, int>")]
    public void Two_types_stay_two(string one, string other) => Assert.NotEqual(CassandraCatalog.Plain(one), CassandraCatalog.Plain(other));

    /// <summary>The server writes a type's name bare unless the word is reserved, so it can be one that generated CQL has to quote.</summary>
    [Fact]
    public async Task A_type_or_function_with_a_word_for_a_name_is_quoted_and_still_found_where_it_is_used()
    {
        var catalog = new Catalog
        {
            Types = [("shop", "complex", ["re"], ["double"]), ("shop", "json", ["raw"], ["text"])],
            Functions = [("shop", "json", ["complex"], ["c"], "text", "return null;")],
            Described = [("type", "complex", "CREATE TYPE shop.complex (re double);"), ("function", "json(complex)", "CREATE FUNCTION shop.json(c complex) …;")],
        };
        catalog.Columns.Add(("shop", "orders", "z", "regular", -1, "none", "frozen<complex>"));
        catalog.Columns.Add(("shop", "orders", "raw", "regular", -1, "none", "frozen<json>"));
        await using var server = catalog.Serve();
        await using var c = await OpenAsync(server, "shop");
        ObjectRef type = new() { Schema = "shop", Name = "complex", Kind = ObjectKind.Type }, function = new() { Schema = "shop", Name = "json", Kind = ObjectKind.Func };
        Assert.Equal("DROP TYPE shop.\"complex\";", await Provider.Scripter.ScriptAsync(c, type, ScriptKind.Drop, Bound()));
        Assert.Equal("CREATE TYPE shop.complex (re double);", await Provider.Scripter.ScriptAsync(c, type, ScriptKind.Create, Bound()));
        Assert.Equal("DESCRIBE TYPE shop.\"complex\"", server.Requests.Last().Text.Trim());
        Assert.Equal("DROP FUNCTION shop.\"json\"(complex);", await Provider.Scripter.ScriptAsync(c, function, ScriptKind.Drop, Bound()));
        Assert.Equal("CREATE FUNCTION shop.json(c complex) …;", await Provider.Scripter.ScriptAsync(c, function, ScriptKind.Create, Bound()));
        Assert.Equal("DESCRIBE FUNCTION shop.\"json\"", server.Requests.Last().Text.Trim());
        var used = await Provider.Metadata.GetDependenciesAsync(c, new ObjectRef { Schema = "shop", Name = "orders", Kind = ObjectKind.Table }, Bound());
        Assert.Equal(["complex", "json"], used.Select(d => d.Object.Name).Order(StringComparer.Ordinal));
    }

    /// <summary>Tables and views are read one after the other: a table dropped and a view of its name made in between must not end the refresh.</summary>
    [Fact]
    public async Task A_view_made_with_the_name_of_a_table_read_before_does_not_end_the_refresh()
    {
        await using var server = new Catalog { Views = [("shop", "orders", "Odd \"name", ""), ("shop", "a_view", "orders", "")] }.Serve();
        await using var c = await OpenAsync(server, "shop");
        Assert.Equal([("Odd \"name", ObjectKind.Table), ("a_view", ObjectKind.View), ("orders", ObjectKind.Table)],
            (await Provider.Metadata.GetStampsAsync(c, Bound())).Select(s => (s.Name, s.Kind)).OrderBy(s => s.Name, StringComparer.Ordinal));
    }

    /// <summary>The dialog's request goes through the refactoring service, which has no rename rules for Cassandra: the catalog's list is the answer.</summary>
    [Fact]
    public async Task The_dependencies_dialog_gets_the_catalogs_list()
    {
        var dir = Directory.CreateTempSubdirectory("qcas-deps-").FullName;
        await using var server = Catalog.Full().Serve();
        try
        {
            await using var services = Querithm.Host.Services.Create(new LocalStore(Path.Combine(dir, "store.db")), new CapturingFrames(), new CapturingNotifier(), Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance,
                new ProviderRegistry([Provider], new HashSet<Engine>()), dir);
            var profile = services.Profiles.Save(TestCassandra.Fake(server, "shop")).Id;
            var session = services.Sessions.Open(new SessionOpenParams { ProfileId = profile, Secret = "x" });
            var found = await services.Refactor.DependenciesAsync(new DefinitionParams { SessionId = session.SessionId, Object = new ObjectRef { Schema = "shop", Name = "orders", Kind = ObjectKind.Table } }, Bound());
            Assert.Equal(["UsedBy a_view", "UsedBy audit", "Uses addr"], found.Select(d => $"{d.Direction} {d.Object.Name}").Order(StringComparer.Ordinal));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, true); } catch { /* best effort */ }
        }
    }

    /// <summary>Opened for editing: what CQL can replace is a statement that replaces it, the rest says how it is changed.</summary>
    [Theory]
    [InlineData("CREATE FUNCTION f() … AS $$ CREATE AGGREGATE $$;", "CREATE OR REPLACE FUNCTION f() … AS $$ CREATE AGGREGATE $$;")]
    [InlineData("CREATE AGGREGATE a(int) SFUNC f;", "CREATE OR REPLACE AGGREGATE a(int) SFUNC f;")]
    [InlineData("CREATE TABLE t (id int PRIMARY KEY);", "CREATE TABLE t (id int PRIMARY KEY);")]
    [InlineData("CREATE MATERIALIZED VIEW v AS …;", "-- A materialized view cannot be replaced: drop it first, or change its options with ALTER MATERIALIZED VIEW … WITH.\nCREATE MATERIALIZED VIEW v AS …;")]
    [InlineData("CREATE TYPE t (a int);", "-- A type cannot be replaced: change it with ALTER TYPE … ADD or ALTER TYPE … RENAME.\nCREATE TYPE t (a int);")]
    [InlineData("CREATE TRIGGER t ON u USING 'c';", "-- A trigger cannot be replaced: drop it first.\nCREATE TRIGGER t ON u USING 'c';")]
    [InlineData("/* Warning */", "/* Warning */")]
    [InlineData("", "")]
    public void The_script_to_edit(string definition, string script) => Assert.Equal(script, Provider.Metadata.ToEditableScript(definition, null!));

    [Fact]
    public async Task A_virtual_table_can_be_neither_dropped_nor_made()
    {
        var catalog = new Catalog { Described = [("table", "clients", "/*\nWarning: … cannot be recreated with CQL.\n*/")] };
        await using var server = catalog.Serve();
        await using var c = await OpenAsync(server, "system_views");
        var clients = new ObjectRef { Schema = "system_views", Name = "clients", Kind = ObjectKind.Table };
        Assert.StartsWith("/*\nWarning", await Provider.Scripter.ScriptAsync(c, clients, ScriptKind.Create, Bound()));
        foreach (var kind in new[] { ScriptKind.Drop, ScriptKind.DropCreate })
            Assert.Equal("A virtual table belongs to the node itself: no statement can drop or create it.", (await Assert.ThrowsAsync<NotSupportedException>(() => Provider.Scripter.ScriptAsync(c, clients, kind, Bound()))).Message);
    }

    [Fact]
    public async Task A_server_without_DESCRIBE_says_so()
    {
        await using var server = new Catalog { DescribeError = CqlError.Syntax }.Serve();
        await using var c = await OpenAsync(server, "shop");
        var orders = new ObjectRef { Schema = "shop", Name = "orders", Kind = ObjectKind.Table };
        Assert.Equal("This server has no DESCRIBE statement, which Apache Cassandra has since 4.0, so it cannot say how the object was made.", (await Assert.ThrowsAsync<NotSupportedException>(() => Provider.Scripter.ScriptAsync(c, orders, ScriptKind.Create, Bound()))).Message);
        Assert.Equal("DROP TABLE shop.orders;", await Provider.Scripter.ScriptAsync(c, orders, ScriptKind.Drop, Bound()));
    }

    [Fact]
    public async Task Dependencies_are_what_the_catalog_names()
    {
        await using var server = Catalog.Full().Serve();
        await using var c = await OpenAsync(server, "shop");
        async Task<string[]> Of(string name, ObjectKind kind, long? id = null) =>
            [.. (await Provider.Metadata.GetDependenciesAsync(c, new ObjectRef { Schema = "shop", Name = name, Kind = kind, ObjectId = id }, Bound())).Select(d => $"{d.Direction} {d.Object.Kind} {d.Object.Name}{(d.Note is { } n ? $" ({n})" : "")}").Order(StringComparer.Ordinal)];
        Assert.Equal(["UsedBy Trigger audit", "UsedBy View a_view (materialized view of orders)", "Uses Type addr"], await Of("orders", ObjectKind.Table));
        Assert.Equal(["Uses Table orders"], await Of("a_view", ObjectKind.View));
        Assert.Equal(["UsedBy Table orders", "UsedBy Type place"], await Of("addr", ObjectKind.Type));
        Assert.Equal(["Uses Func add_to"], await Of("total_of", ObjectKind.Func));
        // The function with the state's type first, and not the other one of its name.
        var stamps = await Provider.Metadata.GetStampsAsync(c, Bound());
        Assert.Equal(["UsedBy Func total_of (aggregate)"], await Of("add_to", ObjectKind.Func, stamps.Single(s => s.Name == "add_to" && s.ReturnType == "bigint").Id));
        Assert.Empty(await Of("add_to", ObjectKind.Func, stamps.Single(s => s.Name == "add_to" && s.ReturnType == "double").Id));
    }

    /// <summary>Another product may lack a kind of object, but a server that is only too busy to say has not lost its functions.</summary>
    [Theory]
    [InlineData(true, CqlError.Invalid, true)]
    [InlineData(true, CqlError.Unauthorized, true)]
    [InlineData(true, CqlError.ReadTimeout, false)]
    [InlineData(true, CqlError.Overloaded, false)]
    [InlineData(false, CqlError.Invalid, false)]
    public async Task Only_another_product_may_lack_a_kind_of_object(bool other, int code, bool listed)
    {
        var catalog = Catalog.Full();
        catalog.Missing["system_schema.functions"] = code;
        await using var server = catalog.Serve();
        if (other) server.Supports["SCYLLA_SHARD"] = ["0"];
        await using var c = await OpenAsync(server, "shop");
        if (!listed) await Assert.ThrowsAnyAsync<CassandraException>(() => Provider.Metadata.GetStampsAsync(c, Bound()));
        else Assert.Equal(["Odd \"name", "a_view", "addr", "audit", "audit", "orders", "place", "total_of"], (await Provider.Metadata.GetStampsAsync(c, Bound())).Select(s => s.Name).Order(StringComparer.Ordinal));
    }

    /// <summary>What a run is told of an aggregate a user made comes from the last read of the catalog; no request is sent for it.</summary>
    [Fact]
    public async Task An_aggregate_is_known_once_its_keyspace_was_read()
    {
        await using var server = Catalog.Full().Serve();
        await using var c = await OpenAsync(server, "shop");
        var metadata = new CassandraMetadata();
        Assert.False(metadata.IsAggregate(c, "shop", "total_of"));
        await metadata.GetStampsAsync(c, Bound());
        var asked = server.Requests.Count;
        Assert.True(metadata.IsAggregate(c, "shop", "total_of"));
        Assert.True(metadata.IsAggregate(c, null, "total_of")); // the connection's keyspace
        Assert.False(metadata.IsAggregate(c, "Mixed", "total_of"));
        Assert.False(metadata.IsAggregate(c, null, "add_to"));
        Assert.Equal(asked, server.Requests.Count);
        Assert.Equal((null, "orders"), CqlRequest.Read("SELECT total_of(seq) FROM orders", (keyspace, name) => metadata.IsAggregate(c, keyspace, name)).Aggregate);
    }

    /// <summary>Two profiles, each through its own bastion to a server of its own at the same private address: one's aggregates say nothing about the other's names.</summary>
    [Fact]
    public async Task An_aggregate_behind_one_bastion_is_not_one_behind_another()
    {
        async Task<CassandraConnection> Through(FakeCassandraServer server, string profile)
        {
            var p = new Profile { Id = profile, Name = profile, Engine = Engine.Cassandra, Host = "10.0.0.5", Port = 9042, Auth = AuthKind.None, TlsMode = TlsMode.Disable };
            var c = CassandraConnections.Create(CassandraConnections.RouteThrough(p, "127.0.0.1", server.Port), null, "shop");
            await c.OpenAsync(Bound());
            return c;
        }
        await using var one = Catalog.Full().Serve();
        await using var other = new Catalog().Serve();
        await using var a = await Through(one, "a");
        await using var b = await Through(other, "b");
        Assert.Equal(a.DataSource, b.DataSource);
        var metadata = new CassandraMetadata();
        await metadata.GetStampsAsync(a, Bound());
        Assert.True(metadata.IsAggregate(a, null, "total_of"));
        Assert.False(metadata.IsAggregate(b, null, "total_of"));
        await metadata.GetStampsAsync(b, Bound());
        Assert.True(metadata.IsAggregate(a, null, "total_of")); // and reading the other's does not take it away
    }

    /// <summary>
    /// The server reads all of an aggregate's input in steps of the page size, so a user's own needs the size its table asks for, as
    /// count(*) does. The provider hands the run what the last read of the catalog found.
    /// </summary>
    [Fact]
    public async Task A_users_own_aggregate_gets_an_aggregates_page_size_through_the_provider()
    {
        static byte[] Bigint(long v) => [.. I32((int)(v >> 32)), .. I32((int)v)];
        await using var server = Catalog.Full().Serve();
        var catalog = server.Respond;
        server.Respond = async (q, peer) =>
        {
            if (q.Text.Contains("size_estimates", StringComparison.Ordinal)) await peer.RowsAsync([("mean_partition_size", "0002"), ("partitions_count", "0002")], [[Bigint(8_192), Bigint(1_000)]]);
            else if (q.Text.StartsWith("SELECT", StringComparison.Ordinal) && q.Text.TrimEnd().EndsWith("orders", StringComparison.Ordinal)) await peer.RowsAsync([("n", "0009")], [[I32(5)]]);
            else return await catalog!(q, peer);
            return true;
        };
        var provider = new CassandraProvider();
        await using var c = await OpenAsync(server, "shop");
        async Task<(int Page, int Estimates)> Run(string cql)
        {
            var before = server.Requests.Count;
            await using var command = c.CreateCommand();
            command.CommandText = cql;
            provider.PrepareCommand(command, new ExecuteOptions(), 0);
            await using (var reader = await command.ExecuteReaderAsync(Bound())) while (await reader.ReadAsync(Bound())) { }
            var sent = server.Requests.Skip(before).ToArray();
            return (sent.Single(q => q.Text.TrimEnd() == cql).PageSize, sent.Count(q => q.Text.Contains("size_estimates", StringComparison.Ordinal)));
        }
        const string total = "SELECT total_of(seq) FROM orders", plain = "SELECT add_to(seq, seq) FROM orders";
        Assert.Equal(0, (await Run(total)).Estimates); // its keyspace was not read yet: it runs as a function does
        await provider.Metadata.GetStampsAsync(c, Bound());
        Assert.Equal((4_096, 1), await Run(total));
        Assert.Equal((4_096, 1), await Run("SELECT total_of(seq) FROM shop.orders"));
        Assert.Equal(0, (await Run(plain)).Estimates);
    }
}
