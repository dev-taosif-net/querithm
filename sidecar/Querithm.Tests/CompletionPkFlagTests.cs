using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.Cassandra;
using Querithm.Intelligence.ClickHouse;
using Querithm.Intelligence.DuckDb;
using Querithm.Intelligence.MySql;
using Querithm.Intelligence.Oracle;
using Querithm.Intelligence.PgSql;
using Querithm.Intelligence.Sqlite;
using Querithm.Intelligence.TSql;

namespace Querithm.Tests;

/// <summary>
/// OPEN-ITEMS 2026-12-14 (4): tier 2's column items say which are primary-key columns (CompletionItem.Pk), so the
/// webview lists them first for a table only tier 2 knows, as tier 1 does for the snapshot's. Every engine's tier 2.
/// </summary>
public class CompletionPkFlagTests
{
    public static TheoryData<string> Engines => ["tsql", "pg", "cockroach", "mysql", "tidb", "oracle", "sqlite", "duckdb", "clickhouse", "cassandra"];

    static (IDialectService Service, Dialect Dialect) Of(string engine) => engine switch
    {
        "tsql" => (new TSqlLanguageService(), Dialect.Tsql),
        "pg" => (new PgLanguageService(), Dialect.Pg),
        "cockroach" => (new CockroachDbLanguageService(), Dialect.CockroachDb),
        "mysql" => (new MySqlLanguageService(), Dialect.MySql),
        "tidb" => (new TiDbLanguageService(), Dialect.MySql),
        "oracle" => (new OracleLanguageService(), Dialect.Oracle),
        "sqlite" => (new SqliteLanguageService(), Dialect.Sqlite),
        "duckdb" => (new DuckDbLanguageService(), Dialect.DuckDb),
        "clickhouse" => (new ClickHouseLanguageService(), Dialect.ClickHouse),
        "cassandra" => (new CassandraLanguageService(), Dialect.Cql),
        _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, "a new engine: add it here"),
    };

    [Theory]
    [MemberData(nameof(Engines))]
    public void A_key_column_is_flagged_and_the_others_are_not(string engine)
    {
        var (service, dialect) = Of(engine);
        // Names as each catalog keeps them: Oracle upper case.
        string N(string s) => engine == "oracle" ? s.ToUpperInvariant() : s;
        var snap = new SchemaSnapshot
        {
            ProfileId = "p", Database = "db", Status = SnapshotStatus.Fresh, Fks = [],
            Objects =
            [
                new SnapObject
                {
                    Id = 1, Schema = engine == "cassandra" ? "db" : N("s"), Name = N("orders"), Kind = ObjectKind.Table,
                    Columns = [new SnapColumn { Name = N("note"), Type = "text" }, new SnapColumn { Name = N("id"), Type = "int", Pk = true }],
                },
            ],
        };
        // CQL: the tab's keyspace, and a column by its own name.
        var (text, at) = engine == "cassandra" ? ("SELECT  FROM orders", 7) : ("SELECT o. FROM s.orders o", 9);
        var items = service.Complete(new CompleteParams
        {
            DocId = $"pk-{engine}-{Guid.NewGuid()}", Text = text, Offset = at, Dialect = dialect,
            ProfileId = "p", Database = "db",
        }, new FakeSchema(snap, "db"), CancellationToken.None);
        var columns = items.Where(i => i.Kind == CompletionKind.Column).ToList();
        var key = Assert.Single(columns, i => string.Equals(i.Label.Trim('[', ']', '"', '`'), N("id"), StringComparison.Ordinal));
        var other = Assert.Single(columns, i => string.Equals(i.Label.Trim('[', ']', '"', '`'), N("note"), StringComparison.Ordinal));
        Assert.True(key.Pk);
        Assert.Null(other.Pk); // left out of the JSON
    }
}
