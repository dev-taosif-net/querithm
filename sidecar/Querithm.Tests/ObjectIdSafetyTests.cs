namespace Querithm.Tests;

/// <summary>
/// CI's ClickHouse UI smoke (2026-12-09): a table created in a tab never reached the explorer. The webview reads object ids
/// as JavaScript numbers, exact only up to 2^53 − 1; the engines whose ids are hashes (MySQL / MariaDB / TiDB, SQLite,
/// DuckDB, ClickHouse) made 63-bit ones, so the incremental update asked meta.objects for rounded ids and found nothing. Every
/// such id must survive a round trip through a double.
/// </summary>
public class ObjectIdSafetyTests
{
    static readonly string[] Names = [.. Enumerable.Range(0, 2_000).Select(i => $"t{i}"), "smoke_ch_t", "smoke_tidb_t", "SMOKE", "日本語", ".inner_id.1edefd80-19ab"];

    public static TheoryData<string> Engines => ["mysql", "sqlite", "duckdb", "clickhouse", "cassandra"];

    static long IdOf(string engine, string name) => engine switch
    {
        "mysql" => Querithm.Providers.MySql.MySqlMetadata.IdOf("db", "table", name),
        "sqlite" => Querithm.Providers.Sqlite.SqliteMetadata.IdOf("main", "table", name),
        "duckdb" => Querithm.Providers.DuckDb.DuckDbMetadata.IdOf("main", "table", name),
        "clickhouse" => Querithm.Providers.ClickHouse.ClickHouseMetadata.IdOf("querithm", name),
        "cassandra" => Querithm.Providers.Cassandra.CassandraCatalog.IdOf("querithm", Querithm.Providers.Cassandra.CassandraKind.Table, name),
        _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, "a new engine: add it here"),
    };

    [Theory]
    [MemberData(nameof(Engines))]
    public void Every_hashed_object_id_survives_a_javascript_number(string engine)
    {
        foreach (var name in Names)
        {
            var id = IdOf(engine, name);
            Assert.InRange(id, 0L, Querithm.Contract.Providers.ObjectIds.MaxSafe);
            Assert.Equal(id, (long)(double)id);
        }
        // Still distinct across the 2,005 names (53 bits).
        Assert.Equal(Names.Length, Names.Select(n => IdOf(engine, n)).Distinct().Count());
    }

    static long HashOf(string engine, params string?[] parts) => engine switch
    {
        "mysql" => Querithm.Providers.MySql.MySqlMetadata.Hash(parts),
        "sqlite" => Querithm.Providers.Sqlite.SqliteMetadata.Hash(parts),
        "duckdb" => Querithm.Providers.DuckDb.DuckDbMetadata.Hash(parts),
        "clickhouse" => Querithm.Providers.ClickHouse.ClickHouseMetadata.Hash(parts),
        "cassandra" => Querithm.Contract.Providers.ObjectIds.Hash(parts),
        _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, "a new engine: add it here"),
    };

    /// <summary>
    /// OPEN-ITEMS 2026-12-09: the parts were joined by a 0x1F byte, so a name holding U+001F could take another object's
    /// id. Each part is now length-prefixed; a null part differs from the text "\0null" and from "".
    /// </summary>
    [Theory]
    [MemberData(nameof(Engines))]
    public void Hashed_ids_of_different_parts_never_share_their_bytes(string engine)
    {
        Assert.NotEqual(HashOf(engine, "a\u001F", "b"), HashOf(engine, "a", "\u001Fb"));
        Assert.NotEqual(HashOf(engine, "ab", ""), HashOf(engine, "a", "b"));
        Assert.NotEqual(HashOf(engine, (string?)null), HashOf(engine, "\0null"));
        Assert.NotEqual(HashOf(engine, (string?)null), HashOf(engine, ""));
        Assert.Equal(HashOf(engine, "db", "table", "t"), HashOf(engine, "db", "table", "t"));
        var longName = new string('x', 300) + "日本語"; // past the stack buffer
        Assert.NotEqual(HashOf(engine, longName, "a"), HashOf(engine, longName + "a"));
        Assert.True(HashOf(engine, longName) >= 0);
    }
}
