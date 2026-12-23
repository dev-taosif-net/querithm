using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.ClickHouse;
using Querithm.Intelligence.DuckDb;
using Querithm.Intelligence.MySql;
using Querithm.Intelligence.Oracle;
using Querithm.Intelligence.PgSql;
using Querithm.Intelligence.Sqlite;
using Querithm.Intelligence.TSql;

namespace Querithm.Tests;

/// <summary>
/// What a place in a query can see (tier 2), from the completion benchmark of 2026-12-16 (ARCHITECTURE §14 #43): a CTE in its
/// own body, a read of the past after a table, a function's own arguments, an INSERT's target in its SELECT, ClickHouse ARRAY
/// JOIN and DuckDB's PIVOT. The webview's tier 1 has the same cases in src/editor/completion/__tests__/follow.test.ts.
/// </summary>
public class Tier2ScopeTests
{
    /// <summary>Cassandra is left out by name: these cases stand on joins, aliases, CTEs and subqueries, and CQL has none (its own are in CqlCompletionTests).</summary>
    public static TheoryData<Engine> Engines => new(Enum.GetValues<Engine>().Where(e => e != Engine.Cassandra));

    static string[] Labels(Engine engine, string marked)
    {
        var upper = engine == Engine.Oracle;
        string N(string s) => upper ? s.ToUpperInvariant() : s;
        var schema = engine switch
        {
            Engine.Mssql => "dbo", Engine.Pg or Engine.CockroachDb => "public", Engine.Oracle => "APP", Engine.Sqlite or Engine.DuckDb => "main",
            Engine.MySql or Engine.TiDb or Engine.ClickHouse => "shop", _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, "a new engine: add it here"),
        };
        SnapObject T(long id, string name, params string[] cols) =>
            new() { Id = id, Schema = schema, Name = N(name), Kind = ObjectKind.Table, Columns = [.. cols.Select(c => new SnapColumn { Name = N(c), Type = "int" })] };
        var snapshot = new SchemaSnapshot
        {
            ProfileId = "p", Database = "shop", Status = SnapshotStatus.Fresh, Fks = [],
            Objects = [T(1, "orders", "id", "status", "total"), T(2, "customers", "id", "email"), T(3, "tags", "id", "label")],
        };
        (IDialectService service, Dialect dialect) = engine switch
        {
            Engine.Mssql => ((IDialectService)new TSqlLanguageService(), Dialect.Tsql), Engine.Pg => (new PgLanguageService(), Dialect.Pg), Engine.MySql => (new MySqlLanguageService(), Dialect.MySql),
            Engine.Oracle => (new OracleLanguageService(), Dialect.Oracle), Engine.Sqlite => (new SqliteLanguageService(), Dialect.Sqlite), Engine.DuckDb => (new DuckDbLanguageService(), Dialect.DuckDb),
            Engine.ClickHouse => (new ClickHouseLanguageService(), Dialect.ClickHouse), Engine.CockroachDb => (new CockroachDbLanguageService(), Dialect.CockroachDb), Engine.TiDb => (new TiDbLanguageService(), Dialect.MySql),
            _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, "a new engine: add it here"),
        };
        var at = marked.IndexOf('|');
        return [.. service.Complete(new CompleteParams
        {
            DocId = $"scope-{Guid.NewGuid()}", Text = marked.Remove(at, 1), Offset = at, Dialect = dialect, ProfileId = "p", Database = "shop", Schema = upper ? "APP" : null,
        }, new FakeSchema(snapshot, "shop"), CancellationToken.None).Select(i => i.Label)];
    }

    static bool Has(string[] labels, string label) => labels.Contains(label, StringComparer.OrdinalIgnoreCase);

    [Theory, MemberData(nameof(Engines))]
    public void A_cte_is_named_in_its_own_body_only_where_it_is_recursive(Engine engine)
    {
        // SQL Server, Oracle and SQLite read it as recursive without the word.
        var always = engine is Engine.Mssql or Engine.Oracle or Engine.Sqlite;
        Assert.Equal(always, Has(Labels(engine, "WITH recent AS (SELECT id FROM |) SELECT 1 FROM recent"), "recent"));
        Assert.Equal(always, Has(Labels(engine, "WITH recent AS (SELECT id FROM |"), "recent"));
        Assert.True(Has(Labels(engine, "WITH recent AS (SELECT id FROM orders) SELECT 1 FROM |"), "recent"));
        Assert.True(Has(Labels(engine, "WITH recent AS (SELECT id FROM orders), old AS (SELECT id FROM |) SELECT 1 FROM old"), "recent"));
        if (engine is not (Engine.Mssql or Engine.Oracle))
            Assert.True(Has(Labels(engine, "WITH RECURSIVE recent AS (SELECT id FROM orders UNION ALL SELECT id FROM |) SELECT 1 FROM recent"), "recent"));
    }

    [Theory, MemberData(nameof(Engines))]
    public void A_cte_named_as_a_table_is_that_table_in_its_own_body(Engine engine)
    {
        var labels = Labels(engine, "WITH orders AS (SELECT o.| FROM orders o) SELECT 1 FROM orders");
        if (engine is Engine.Mssql or Engine.Oracle or Engine.Sqlite) return; // the CTE itself there
        Assert.True(Has(labels, "total"), string.Join(", ", labels));
    }

    [Theory, MemberData(nameof(Engines))]
    public void A_ctes_body_does_not_see_the_query_it_belongs_to(Engine engine)
    {
        foreach (var sql in new[]
                 {
                     "WITH recent AS (SELECT id, | FROM orders) SELECT c.email FROM customers c JOIN recent r ON r.id = c.id",
                     "WITH a AS (SELECT id FROM orders), recent AS (SELECT id, | FROM orders) SELECT c.email FROM customers c, recent",
                 })
        {
            var labels = Labels(engine, sql);
            Assert.True(Has(labels, "total"), string.Join(", ", labels));
            Assert.DoesNotContain(labels, l => l.Contains("email", StringComparison.OrdinalIgnoreCase) || l.StartsWith("recent.", StringComparison.OrdinalIgnoreCase) || l.StartsWith("r.", StringComparison.OrdinalIgnoreCase));
        }
        // A CTE inside a subquery still sees the query around that one (correlation).
        if (engine is Engine.Pg or Engine.CockroachDb or Engine.DuckDb or Engine.Sqlite)
            Assert.True(Has(Labels(engine, "SELECT * FROM customers c WHERE EXISTS (WITH x AS (SELECT 1 FROM orders o WHERE o.id = |) SELECT 1 FROM x)"), "c.email"));
    }

    [Theory]
    [InlineData(Engine.CockroachDb, "SYSTEM TIME '-10s'")]
    [InlineData(Engine.CockroachDb, "SYSTEM TIME follower_read_timestamp()")]
    [InlineData(Engine.CockroachDb, "SYSTEM TIME now() - INTERVAL '1 minute'")]
    [InlineData(Engine.TiDb, "TIMESTAMP '2026-01-01 00:00:00'")]
    [InlineData(Engine.TiDb, "TIMESTAMP NOW() - INTERVAL 5 SECOND")]
    [InlineData(Engine.Oracle, "TIMESTAMP SYSTIMESTAMP - 1")]
    [InlineData(Engine.Oracle, "SCN 123456")]
    public void A_read_of_the_past_is_no_alias(Engine engine, string when)
    {
        var bare = Labels(engine, $"SELECT * FROM orders AS OF {when} WHERE |");
        Assert.True(Has(bare, "status"), string.Join(", ", bare));
        Assert.DoesNotContain(bare, l => l.Contains("OF", StringComparison.Ordinal) && l.Contains('.'));
        Assert.True(Has(Labels(engine, $"SELECT o.| FROM orders AS OF {when} o"), "status"));
        Assert.True(Has(Labels(engine, $"SELECT c.| FROM orders AS OF {when} o JOIN customers c ON c.id = o.id"), "email"));
    }

    [Theory]
    [InlineData(Engine.CockroachDb, "SYSTEM TIME")]
    [InlineData(Engine.TiDb, "TIMESTAMP")]
    [InlineData(Engine.TiDb, "TIMESTAMP NOW() - INTERVAL")]
    [InlineData(Engine.Oracle, "TIMESTAMP")]
    [InlineData(Engine.Oracle, "SCN")]
    public void A_read_of_the_past_without_its_value_yet_takes_no_clause_for_it(Engine engine, string when)
    {
        // WHERE was read as the value and id as the table's alias.
        var labels = Labels(engine, $"SELECT | FROM orders AS OF {when}  WHERE id = 1");
        Assert.True(Has(labels, "status"), string.Join(", ", labels));
        Assert.DoesNotContain(labels, l => l.StartsWith("id.", StringComparison.OrdinalIgnoreCase));
        Assert.True(Has(Labels(engine, $"SELECT c.| FROM orders AS OF {when} JOIN customers c ON c.id = 1"), "email"));
    }

    [Fact]
    public void Of_stays_an_alias_on_postgres() => Assert.True(Has(Labels(Engine.Pg, "SELECT of.| FROM orders AS of"), "status"));

    [Theory]
    [InlineData(Engine.Pg), InlineData(Engine.CockroachDb), InlineData(Engine.DuckDb)]
    public void A_functions_arguments_do_not_see_its_rows(Engine engine)
    {
        Assert.DoesNotContain(Labels(engine, "SELECT * FROM generate_series(1, |"), l => l.Contains("generate_series", StringComparison.Ordinal));
        Assert.DoesNotContain(Labels(engine, "SELECT * FROM orders o, generate_series(1, |) g"), l => l.StartsWith("g.", StringComparison.Ordinal));
        Assert.True(Has(Labels(engine, "SELECT * FROM orders o, generate_series(1, |) g"), "o.id"));
    }

    [Theory, MemberData(nameof(Engines))]
    public void An_inserts_select_does_not_see_the_written_table(Engine engine)
    {
        foreach (var sql in new[] { "INSERT INTO orders (id) SELECT |", "INSERT INTO orders (id) SELECT c.id, upper(|", "INSERT INTO orders (id) SELECT c.id, CAST(|", "INSERT INTO orders (id, status) SELECT c.id, | FROM customers c", "INSERT INTO orders (id) VALUES (|" })
            Assert.DoesNotContain(Labels(engine, sql), l => l.EndsWith("total", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(Engine.MySql, "total = VALUES(|"), InlineData(Engine.MySql, "id = 1, total = total + VALUES(|"), InlineData(Engine.MySql, "total = IF(id > 1, VALUES(|")]
    [InlineData(Engine.TiDb, "total = VALUES(|"), InlineData(Engine.TiDb, "id = 1, total = total + VALUES(|")]
    public void Values_of_an_upsert_takes_a_column_of_the_written_table(Engine engine, string set)
    {
        var labels = Labels(engine, "INSERT INTO orders (id, total) SELECT c.id, 1 FROM customers c ON DUPLICATE KEY UPDATE " + set);
        Assert.True(Has(labels, "status"), string.Join(", ", labels));
        Assert.DoesNotContain(labels, l => l.Contains("email", StringComparison.Ordinal) || l == "c");
    }

    [Fact]
    public void Clickhouse_array_join_takes_an_array_of_the_tables_before_it()
    {
        Assert.False(Has(Labels(Engine.ClickHouse, "SELECT 1 FROM orders ARRAY JOIN |"), "customers"));
        Assert.True(Has(Labels(Engine.ClickHouse, "SELECT 1 FROM orders ARRAY JOIN |"), "status"));
        var labels = Labels(Engine.ClickHouse, "SELECT | FROM orders LEFT ARRAY JOIN tags AS label WHERE 1");
        Assert.True(Has(labels, "status"), string.Join(", ", labels));
        Assert.DoesNotContain(labels, l => l.StartsWith("label.", StringComparison.Ordinal));
        Assert.True(Has(Labels(Engine.ClickHouse, "SELECT 1 FROM orders JOIN |"), "customers"));
    }

    [Theory]
    [InlineData("PIVOT orders ON |")]
    [InlineData("PIVOT orders ON status USING sum(|")]
    [InlineData("PIVOT orders ON status USING |")]
    [InlineData("PIVOT orders ON status USING sum(total) GROUP BY |")]
    public void DuckDb_pivot_reads_its_table(string sql)
    {
        var labels = Labels(Engine.DuckDb, sql);
        Assert.True(Has(labels, "total"), string.Join(", ", labels));
        Assert.DoesNotContain(labels, l => l is "customers" or "sum");
        Assert.True(Has(Labels(Engine.DuckDb, "PIVOT |"), "orders"));
    }
}
