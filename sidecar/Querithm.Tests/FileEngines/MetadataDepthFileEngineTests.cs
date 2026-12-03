using DuckDB.NET.Data;
using Microsoft.Data.Sqlite;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Providers.DuckDb;
using Querithm.Providers.Sqlite;

namespace Querithm.Tests.FileEngines;

/// <summary>
/// Completion audit Phase 1 item 7 (metadata depth) on the file engines: DuckDB descriptions (COMMENT ON tables, views,
/// columns and macros) reach the details and move the marker; SQLite has no descriptions, so none are ever reported, and
/// its indexes still are (the degradation is the engine's, ARCHITECTURE §16).
/// </summary>
public sealed class MetadataDepthFileEngineTests : IDisposable
{
    readonly string _dir = Directory.CreateTempSubdirectory("querithm-depth-").FullName;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { /* a handle the OS still closes */ }
    }

    static void Exec(System.Data.Common.DbConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public async Task DuckDB_descriptions_are_read_and_COMMENT_ON_moves_the_marker()
    {
        using var c = new DuckDBConnection("Data Source=:memory:");
        c.Open();
        Exec(c, """
            CREATE TABLE orders (id INTEGER PRIMARY KEY, amount DECIMAL(12,2));
            CREATE VIEW v AS SELECT id FROM orders;
            CREATE MACRO twice(x) AS x * 2;
            """);
        var meta = new DuckDbMetadata();
        async Task<IReadOnlyList<ObjectStamp>> Stamps() => await meta.GetStampsAsync(c, CancellationToken.None);
        long Marker(IReadOnlyList<ObjectStamp> s, string name) => s.Single(x => x.Name == name).Marker;

        var before = await Stamps();
        Exec(c, "COMMENT ON TABLE orders IS 'One row per order'");
        var table = await Stamps();
        Assert.NotEqual(Marker(before, "orders"), Marker(table, "orders"));
        Exec(c, "COMMENT ON COLUMN orders.amount IS 'Gross'");
        var column = await Stamps();
        Assert.NotEqual(Marker(table, "orders"), Marker(column, "orders"));
        Exec(c, "COMMENT ON VIEW v IS 'Ids only'; COMMENT ON MACRO twice IS 'Doubles'");
        var after = await Stamps();
        Assert.NotEqual(Marker(column, "v"), Marker(after, "v"));
        Assert.NotEqual(Marker(column, "twice"), Marker(after, "twice"));

        var details = await meta.GetDetailsAsync(c, after.Select(s => s.Id).ToList(), CancellationToken.None);
        string? CommentOf(string name) => details.Comments!.SingleOrDefault(x => x.ObjectId == after.Single(s => s.Name == name).Id)?.Note;
        Assert.Equal("One row per order", CommentOf("orders"));
        Assert.Equal("Ids only", CommentOf("v"));
        Assert.Equal("Doubles", CommentOf("twice"));
        var ordersId = after.Single(s => s.Name == "orders").Id;
        Assert.Equal("Gross", details.Columns.Single(x => x.ObjectId == ordersId && x.Name == "amount").Comment);
        Assert.Null(details.Columns.Single(x => x.ObjectId == ordersId && x.Name == "id").Comment);
    }

    [Fact]
    public async Task SQLite_reports_no_descriptions_and_still_reports_its_indexes()
    {
        await using var c = new SqliteConnection($"Data Source={Path.Combine(_dir, "t.db")};Pooling=False");
        await c.OpenAsync();
        Exec(c, """
            CREATE TABLE orders (id INTEGER PRIMARY KEY, code TEXT NOT NULL); -- a trailing comment is not a description
            CREATE UNIQUE INDEX orders_code ON orders (code);
            """);
        var meta = new SqliteMetadata();
        var stamps = await meta.GetStampsAsync(c, CancellationToken.None);
        var details = await meta.GetDetailsAsync(c, stamps.Select(s => s.Id).ToList(), CancellationToken.None);
        Assert.True(details.Comments is null or { Count: 0 });
        Assert.All(details.Columns, x => Assert.Null(x.Comment));
        Assert.Contains(details.Indexes, i => i.Name == "orders_code" && i.Unique && i.Columns.SequenceEqual(["code"]));
    }
}
