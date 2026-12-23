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
/// What a column's row says and where it stands, tier 2 on every engine (completion Phase 2 C5). Tier 1 says the same:
/// src/editor/completion/__tests__/columnRows.test.ts.
/// </summary>
public class Tier2ColumnRowTests
{
    /// <summary>Cassandra is left out by name: these cases stand on joins, aliases, CTEs and subqueries, and CQL has none (its own are in CqlCompletionTests).</summary>
    public static TheoryData<Engine> Engines => new(Enum.GetValues<Engine>().Where(e => e != Engine.Cassandra));

    static string SchemaName(Engine e) => e switch
    {
        Engine.Mssql => "dbo", Engine.Pg or Engine.CockroachDb => "public", Engine.Oracle => "APP", Engine.Sqlite or Engine.DuckDb => "main",
        Engine.MySql or Engine.TiDb or Engine.ClickHouse => "shop", _ => throw new ArgumentOutOfRangeException(nameof(e), e, "a new engine: add it here"),
    };

    static CompletionItem[] Complete(Engine engine, string marked)
    {
        var upper = engine == Engine.Oracle;
        string N(string s) => upper ? s.ToUpperInvariant() : s;
        SnapObject T(long id, string name, params (string Name, string Type, bool Nullable)[] cols) => new()
        {
            Id = id, Schema = SchemaName(engine), Name = N(name), Kind = ObjectKind.Table,
            Columns = [.. cols.Select((c, i) => new SnapColumn { Name = N(c.Name), Type = c.Type, Nullable = c.Nullable, Pk = i == 0 })],
        };
        var snapshot = new SchemaSnapshot
        {
            ProfileId = "p", Database = "shop", Status = SnapshotStatus.Fresh, Fks = [],
            Objects = [T(3, "recent_orders", ("id", "int", true)) with { Kind = ObjectKind.View }, T(1, "orders", ("id", "int", false), ("status", "text", true)), T(2, "customers", ("id", "int", false), ("email", "text", true))],
        };
        (IDialectService service, Dialect dialect) = engine switch
        {
            Engine.Mssql => ((IDialectService)new TSqlLanguageService(), Dialect.Tsql), Engine.Pg => (new PgLanguageService(), Dialect.Pg), Engine.MySql => (new MySqlLanguageService(), Dialect.MySql),
            Engine.Oracle => (new OracleLanguageService(), Dialect.Oracle), Engine.Sqlite => (new SqliteLanguageService(), Dialect.Sqlite), Engine.DuckDb => (new DuckDbLanguageService(), Dialect.DuckDb),
            Engine.ClickHouse => (new ClickHouseLanguageService(), Dialect.ClickHouse), Engine.CockroachDb => (new CockroachDbLanguageService(), Dialect.CockroachDb), Engine.TiDb => (new TiDbLanguageService(), Dialect.MySql),
            _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, "a new engine: add it here"),
        };
        var at = marked.IndexOf('|');
        return service.Complete(new CompleteParams
        {
            DocId = $"rows-{Guid.NewGuid()}", Text = marked.Remove(at, 1), Offset = at, Dialect = dialect, ProfileId = "p", Database = "shop", Schema = upper ? "APP" : null,
        }, new FakeSchema(snapshot, "shop"), CancellationToken.None);
    }

    static string? Detail(Engine engine, string marked, string label) =>
        Complete(engine, marked).FirstOrDefault(i => i.Kind == CompletionKind.Column && i.Label.Equals(label, StringComparison.OrdinalIgnoreCase))?.Detail;

    // Oracle's aliases and names as the server folds them (O, CTE RECENT).
    [Theory, MemberData(nameof(Engines))]
    public void A_column_says_type_null_key_and_source(Engine engine)
    {
        var orders = engine == Engine.Oracle ? "APP.ORDERS" : SchemaName(engine) + ".orders";
        Assert.Equal($"int NOT NULL PK · o: {orders}", Detail(engine, "SELECT | FROM orders o", "o.id"), ignoreCase: engine == Engine.Oracle);
        Assert.Equal($"text NULL · o: {orders}", Detail(engine, "SELECT | FROM orders o", "o.status"), ignoreCase: engine == Engine.Oracle);
        Assert.Equal($"text NULL · {orders}", Detail(engine, "SELECT | FROM orders", "status"), ignoreCase: engine == Engine.Oracle);
        Assert.Equal($"text NULL · o: {orders}", Detail(engine, "SELECT o.| FROM orders o", "status"), ignoreCase: engine == Engine.Oracle);
    }

    /// <summary>PostgreSQL and CockroachDB keep no NOT NULL for a view's columns: it is not known, so it is not said.</summary>
    [Theory, MemberData(nameof(Engines))]
    public void A_views_column_says_null_only_where_the_catalog_knows(Engine engine)
    {
        var view = engine == Engine.Oracle ? "APP.RECENT_ORDERS" : SchemaName(engine) + ".recent_orders";
        var type = engine is Engine.Pg or Engine.CockroachDb ? "int" : "int NULL PK";
        Assert.Equal($"{type} · v: {view}", Detail(engine, "SELECT | FROM recent_orders v", "v.id"), ignoreCase: engine == Engine.Oracle);
    }

    [Theory, MemberData(nameof(Engines))]
    public void A_column_of_a_cte_or_a_derived_table_says_its_type_and_no_null(Engine engine)
    {
        Assert.Equal("text · r: CTE recent", Detail(engine, "WITH recent AS (SELECT id, status FROM orders) SELECT | FROM recent r", "r.status"), ignoreCase: engine == Engine.Oracle);
        // `*` of an outer join: customers.email may be null whatever the table says, and so may its id.
        Assert.Equal("int · CTE recent", Detail(engine, "WITH recent AS (SELECT c.* FROM orders o LEFT JOIN customers c ON c.id = o.id) SELECT | FROM recent", "id"), ignoreCase: engine == Engine.Oracle);
        Assert.Equal("int · d: derived table", Detail(engine, "SELECT | FROM (SELECT * FROM orders) d", "d.id"), ignoreCase: engine == Engine.Oracle);
    }

    [Theory, MemberData(nameof(Engines))]
    public void A_subquerys_own_columns_rank_above_the_outer_querys(Engine engine)
    {
        foreach (var sql in new[]
                 {
                     "SELECT * FROM orders o WHERE o.id IN (SELECT | FROM customers c)", "SELECT * FROM orders o WHERE EXISTS (SELECT 1 FROM customers c WHERE c.id = 1 AND |)",
                     "SELECT * FROM orders a WHERE EXISTS (SELECT 1 FROM orders o WHERE o.id IN (SELECT | FROM customers c))",
                 })
        {
            var columns = Complete(engine, sql).Where(i => i.Kind == CompletionKind.Column).OrderBy(i => i.SortText, StringComparer.Ordinal).ToArray();
            string[] own = [.. columns.TakeWhile(i => i.Outer != true).Select(i => i.Label.ToLowerInvariant()).Order()];
            Assert.Equal(["c.email", "c.id"], own);
            Assert.All(columns.Skip(2), i => Assert.True(i.Outer, i.Label));
            Assert.Contains(columns, i => i.Label.Equals("o.status", StringComparison.OrdinalIgnoreCase));
        }
        Assert.All(Complete(engine, "SELECT * FROM orders o JOIN customers c ON |"), i => Assert.Null(i.Outer));
    }

    [Fact]
    public void A_system_views_column_claims_no_null() =>
        Assert.DoesNotContain("NULL", Detail(Engine.Pg, "SELECT c.| FROM pg_catalog.pg_class c", "relname") ?? "", StringComparison.Ordinal);
}
