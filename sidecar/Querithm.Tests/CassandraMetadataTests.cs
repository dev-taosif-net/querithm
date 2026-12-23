using System.Text;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Providers.Cassandra;
using Querithm.Tests.Fakes;
using static Querithm.Tests.CassandraConnectionTests;
using static Querithm.Tests.Fakes.FakeCassandraServer;

namespace Querithm.Tests;

/// <summary>Phase D8: the catalog as the provider reads it, over a fake node with a small one. The same on real nodes: Integration/CassandraIntegrationTests.</summary>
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
        public List<(string Type, string Name, string Text)> Described = [];
        public bool NoVirtualSchema;

        public FakeCassandraServer Serve()
        {
            var prepared = new List<string>();
            return new FakeCassandraServer
            {
                Respond = async (q, peer) =>
                {
                    var text = q.Text.Trim();
                    if (q.Opcode == Prepare)
                    {
                        lock (prepared) prepared.Add(text);
                        await peer.PreparedAsync([(byte)prepared.Count], ("keyspace_name", "000d"));
                        return true;
                    }
                    if (q.Opcode == Execute) lock (prepared) text = prepared[q.PreparedId[0] - 1];
                    var of = q.Values is [{ } value, ..] ? Encoding.UTF8.GetString(value) : null;
                    if (NoVirtualSchema && text.Contains("system_virtual_schema", StringComparison.Ordinal)) { await peer.ErrorAsync(CqlError.Invalid, "keyspace system_virtual_schema does not exist"); return true; }
                    var isVirtual = text.Contains("system_virtual_schema", StringComparison.Ordinal);
                    if (text.EndsWith("schema.keyspaces", StringComparison.Ordinal)) await peer.RowsAsync([("keyspace_name", "000d")], [.. (isVirtual ? VirtualKeyspaces : Keyspaces).Select(k => new[] { T(k) })]);
                    else if (text.StartsWith("SELECT * FROM system", StringComparison.Ordinal) && text.Contains(".tables", StringComparison.Ordinal))
                        await peer.RowsAsync([("keyspace_name", "000d"), ("table_name", "000d"), ("comment", "000d")], [.. (isVirtual ? VirtualTables : Tables).Where(t => t.Keyspace == of).Select(t => new[] { T(t.Keyspace), T(t.Table), T(t.Comment) })]);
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
        await using var server = new Catalog { NoVirtualSchema = true }.Serve();
        if (other) server.Supports["SCYLLA_SHARD"] = ["0"];
        await using var c = await OpenAsync(server, null);
        if (other) Assert.Equal(["Mixed", "shop", "system"], (await Provider.ListDatabasesAsync(c, Bound())).Select(d => d.Name));
        else await Assert.ThrowsAsync<CassandraServerException>(() => Provider.ListDatabasesAsync(c, Bound()));
    }

    /// <summary>DESCRIBE answers with a row for the table and one for each index, which may have the table's name.</summary>
    [Fact]
    public async Task The_definition_is_the_servers_text_of_the_table_itself()
    {
        var catalog = new Catalog { Described = [("index", "orders", "CREATE INDEX orders ON shop.orders (note);"), ("table", "orders", "CREATE TABLE shop.orders (…);")] };
        await using var server = catalog.Serve();
        await using var c = await OpenAsync(server, "shop");
        var orders = new ObjectRef { Schema = "shop", Name = "orders", Kind = ObjectKind.Table };
        Assert.Equal("CREATE TABLE shop.orders (…);", await Provider.Metadata.GetDefinitionAsync(c, orders, Bound()));
        Assert.Equal("DESCRIBE TABLE shop.orders", server.Requests.Last().Text.Trim());

        catalog.Described = [("table", "\"Odd \"\"name\"", "CREATE TABLE shop.\"Odd \"\"name\" (…);")];
        var odd = orders with { Name = "Odd \"name" };
        Assert.Equal("CREATE TABLE shop.\"Odd \"\"name\" (…);", await Provider.Scripter.ScriptAsync(c, odd, ScriptKind.Create, Bound()));
        Assert.Equal("DESCRIBE TABLE shop.\"Odd \"\"name\"", server.Requests.Last().Text.Trim());
        Assert.Equal("DROP TABLE shop.\"Odd \"\"name\";", await Provider.Scripter.ScriptAsync(c, odd, ScriptKind.Drop, Bound()));
        Assert.Equal("SELECT *\nFROM shop.orders\nLIMIT 100;", await Provider.Scripter.ScriptAsync(c, orders, ScriptKind.SelectTop, Bound()));

        catalog.Described = [];
        Assert.Null(await Provider.Metadata.GetDefinitionAsync(c, orders, Bound()));
        Assert.Contains("not in the catalog any more", (await Assert.ThrowsAsync<InvalidOperationException>(() => Provider.Scripter.ScriptAsync(c, orders, ScriptKind.Create, Bound()))).Message);
        Assert.Contains("ALTER TABLE", (await Assert.ThrowsAsync<NotSupportedException>(() => Provider.Scripter.ScriptAsync(c, orders, ScriptKind.Alter, Bound()))).Message);
    }
}
