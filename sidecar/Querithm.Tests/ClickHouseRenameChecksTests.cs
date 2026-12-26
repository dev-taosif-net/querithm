using Querithm.Contract;
using Querithm.Core;
using Querithm.Tests.Fakes;
using Querithm.Tests.Integration;

namespace Querithm.Tests;

/// <summary>
/// OPEN-ITEMS 2026-12-09, "rename checks left for later": what a ClickHouse rename says about a partition key's column and about
/// the tables whose engine names the renamed one. Through the RPC surface against the fake server, whose catalog holds
/// <c>db.t (d Date, a UInt64) PARTITION BY toYYYYMM(d) ORDER BY tuple()</c> and the tables a test adds.
/// </summary>
public class ClickHouseRenameChecksTests
{
    static byte[] S(string v) => FakeClickHouseServer.Str(v);

    static async Task<(FakeClickHouseServer Server, TestClickHouse.Host H, string Sid)> OpenAsync(params (string Db, string Name, string Engine, string Definition)[] users)
    {
        var server = new FakeClickHouseServer();
        server.Respond = async (req, s, ct) =>
        {
            var sql = req.Sql;
            Task Rows((string, string)[] columns, byte[][][] rows) => FakeClickHouseServer.WriteRowsAsync(s, columns, rows, ct: ct);
            if (sql.StartsWith("SELECT currentDatabase()", StringComparison.Ordinal)) await Rows([("db", "String")], [[S("db")]]);
            else if (sql.Contains("cityHash64(create_table_query", StringComparison.Ordinal))
                await Rows([("database", "String"), ("name", "String"), ("engine", "String"), ("marker", "Int64")],
                    [[S("db"), S("t"), S("MergeTree"), FakeClickHouseServer.I64(7)], .. users.Where(u => u.Db == "db").Select(u => new[] { S("db"), S(u.Name), S(u.Engine), FakeClickHouseServer.I64(8) })]);
            else if (sql.Contains("FROM system.columns", StringComparison.Ordinal))
                await Rows([("table", "String"), ("position", "UInt64"), ("name", "String"), ("type", "String"), ("default_kind", "String"), ("default_expression", "String"),
                        ("comment", "String"), ("is_in_sorting_key", "UInt8"), ("is_in_primary_key", "UInt8"), ("is_in_partition_key", "UInt8")],
                    [Column("t", 1, "d", "Date", 1), Column("t", 2, "a", "UInt64", 0),
                        // The columns of the tables without "a" (their definitions show the same).
                        .. users.Where(u => u.Db == "db" && u.Name.EndsWith("_without", StringComparison.Ordinal)).Select(u => Column(u.Name, 1, "d", "Date", 0))]);
            else if (sql.Contains("engine, create_table_query FROM system.tables", StringComparison.Ordinal))
                // As the server filters them: by engine first.
                await Rows([("database", "String"), ("name", "String"), ("engine", "String"), ("create_table_query", "String")],
                    [.. users.Where(u => sql.Contains($"'{u.Engine}'", StringComparison.Ordinal)).Select(u => new[] { S(u.Db), S(u.Name), S(u.Engine), S(u.Definition) })]);
            else await Rows([("x", "String")], []);
        };
        static byte[][] Column(string table, ulong position, string name, string type, byte partition) =>
            [S(table), FakeClickHouseServer.U64(position), S(name), S(type), S(""), S(""), S(""), [0], [0], [partition]];
        var h = new TestClickHouse.Host();
        var sid = await h.OpenAsync(new Profile
        {
            Id = "", Name = "ch-fake", Engine = Engine.ClickHouse, Host = "127.0.0.1", Port = server.Port, Auth = AuthKind.Password, Username = "u",
            DatabaseDefault = "db", TlsMode = TlsMode.Disable, TimeoutS = 5,
        }, "pw");
        var profileId = h.Services.Sessions.All.Single().Profile.Id;
        await h.Rpc.MetaRefresh(new RefreshParams { ProfileId = profileId, Database = "db", SessionId = sid, Full = true });
        await h.Services.Metadata.WaitAsync(profileId, "db");
        return (server, h, sid);
    }

    static Task<RenamePreviewResult> Preview(TestClickHouse.Host h, string sid, string? column, string newName) => h.Rpc.RefactorPreviewRename(new RenameParams
    {
        SessionId = sid, Database = "db", NewName = newName,
        Target = new RefactorTarget { Kind = column == null ? RefactorKind.Table : RefactorKind.Column, Schema = "db", Name = "t", Column = column },
    });

    [Fact]
    public async Task A_partition_keys_column_is_refused_before_the_script()
    {
        var (server, h, sid) = await OpenAsync();
        await using var _ = server;
        await using var __ = h;
        var ex = await Assert.ThrowsAsync<QuerithmException>(() => Preview(h, sid, "d", "d2"));
        Assert.Equal("refactorUnsupported", ex.Code);
        Assert.Contains("d is in the partition key of db.t", ex.Message);
        Assert.Contains("RENAME COLUMN a TO a2", (await Preview(h, sid, "a", "a2")).Sql);
    }

    [Theory]
    [InlineData(null, "those rows would be lost")]
    [InlineData("a", "a would be left out of those rows")]
    public async Task A_table_a_Buffer_table_writes_into_is_refused(string? column, string why)
    {
        // In another database too: the catalog is read for the whole server.
        var (server, h, sid) = await OpenAsync(("other", "buf", "Buffer", "CREATE TABLE other.buf (`d` Date, `a` UInt64) ENGINE = Buffer('db', 't', 16, 10, 100, 10000, 1000000, 10000000, 100000000)"));
        await using var _ = server;
        await using var __ = h;
        var ex = await Assert.ThrowsAsync<QuerithmException>(() => Preview(h, sid, column, "n2"));
        Assert.Equal("refactorUnsupported", ex.Code);
        Assert.Contains("The Buffer table other.buf writes the rows it holds into db.t", ex.Message);
        Assert.Contains(why, ex.Message);
        Assert.Contains("OPTIMIZE TABLE", ex.Message);
    }

    [Fact]
    public async Task A_Buffer_table_without_the_column_does_not_stop_its_rename()
    {
        var (server, h, sid) = await OpenAsync(("db", "buf_without", "Buffer", "CREATE TABLE db.buf_without (`d` Date) ENGINE = Buffer('db', 't', 16, 10, 100, 10000, 1000000, 10000000, 100000000)"));
        await using var _ = server;
        await using var __ = h;
        Assert.Contains("RENAME COLUMN a TO a2", (await Preview(h, sid, "a", "a2")).Sql);
        Assert.Contains("db.buf_without", (await Assert.ThrowsAsync<QuerithmException>(() => Preview(h, sid, null, "t2"))).Message);
    }

    [Fact]
    public async Task Distributed_tables_on_it_are_named_and_others_are_not()
    {
        var (server, h, sid) = await OpenAsync(
            ("db", "dist", "Distributed", "CREATE TABLE db.dist (`d` Date, `a` UInt64) ENGINE = Distributed('c', 'db', 't', rand())"),
            ("db", "dist_other", "Distributed", "CREATE TABLE db.dist_other (`t` UInt64) ENGINE = Distributed('c', 'db', 'u', cityHash64(t))"),
            ("db", "buf_other", "Buffer", "CREATE TABLE db.buf_other (`t` UInt64) ENGINE = Buffer('db', 'u', 16, 10, 100, 10000, 1000000, 10000000, 100000000)"),
            ("db", "dist_without", "Distributed", "CREATE TABLE db.dist_without (`d` Date) ENGINE = Distributed('c', 'db', 't', rand())"),
            ("db", "every", "Merge", "CREATE TABLE db.every (`a` UInt64) ENGINE = Merge('db', '^t')"));
        await using var _ = server;
        await using var __ = h;
        var table = await Preview(h, sid, null, "t2");
        Assert.Contains(table.Warnings, w => w.StartsWith("The Distributed table db.dist sends its queries and inserts to db.t", StringComparison.Ordinal));
        Assert.Contains(table.Warnings, w => w.StartsWith("db.every: a Merge table", StringComparison.Ordinal));
        Assert.Contains(table.Warnings, w => w.StartsWith("The Distributed table db.dist_without sends", StringComparison.Ordinal));
        Assert.DoesNotContain(table.Warnings, w => w.Contains("_other", StringComparison.Ordinal));
        var column = await Preview(h, sid, "a", "a2");
        Assert.DoesNotContain(column.Warnings, w => w.Contains("dist_without", StringComparison.Ordinal));
        Assert.Contains(column.Warnings, w => w.StartsWith("The Distributed table db.dist reads db.t through columns of its own", StringComparison.Ordinal));
    }
}
