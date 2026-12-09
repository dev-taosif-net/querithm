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

    public static TheoryData<string> Engines => ["mysql", "sqlite", "duckdb", "clickhouse"];

    static long IdOf(string engine, string name) => engine switch
    {
        "mysql" => Querithm.Providers.MySql.MySqlMetadata.IdOf("db", "table", name),
        "sqlite" => Querithm.Providers.Sqlite.SqliteMetadata.IdOf("main", "table", name),
        "duckdb" => Querithm.Providers.DuckDb.DuckDbMetadata.IdOf("main", "table", name),
        _ => Querithm.Providers.ClickHouse.ClickHouseMetadata.IdOf("querithm", name),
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
}
