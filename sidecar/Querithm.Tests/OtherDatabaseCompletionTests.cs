using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core;
using Querithm.Intelligence.ClickHouse;
using Querithm.Intelligence.DuckDb;
using Querithm.Intelligence.MySql;
using Querithm.Intelligence.Oracle;
using Querithm.Intelligence.PgSql;
using Querithm.Intelligence.Sqlite;
using Querithm.Intelligence.TSql;

namespace Querithm.Tests;

/// <summary>
/// Completion Phase 2 slice C6, tier 2: the columns of a table in another database of the connection, from that database's
/// cached snapshot — and never this database's table of the same name, also where the engine has no such names. Tier 1:
/// <c>otherDatabase.test.ts</c>, the same cases.
/// </summary>
public class OtherDatabaseCompletionTests
{
    /// <summary>The snapshots of a connection, and which databases were asked for.</summary>
    sealed class Snapshots(params SchemaSnapshot[] snapshots) : ISchemaSource
    {
        public List<string> Asked { get; } = [];
        public SchemaSnapshot? Get(string? profileId, string? database)
        {
            Asked.Add(database ?? "");
            return snapshots.FirstOrDefault(s => s.Database == database);
        }
        public IReadOnlyList<string> Databases(string? profileId) => [.. snapshots.Select(s => s.Database)];
    }

    static (IDialectService Service, Dialect Dialect) Of(string engine) => engine switch
    {
        "tsql" => (new TSqlLanguageService(), Dialect.Tsql),
        "mysql" => (new MySqlLanguageService(), Dialect.MySql),
        "tidb" => (new TiDbLanguageService(), Dialect.MySql),
        "clickhouse" => (new ClickHouseLanguageService(), Dialect.ClickHouse),
        "cockroach" => (new CockroachDbLanguageService(), Dialect.CockroachDb),
        "pg" => (new PgLanguageService(), Dialect.Pg),
        "oracle" => (new OracleLanguageService(), Dialect.Oracle),
        "sqlite" => (new SqliteLanguageService(), Dialect.Sqlite),
        "duckdb" => (new DuckDbLanguageService(), Dialect.DuckDb),
        _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, "a new engine: add it here"),
    };

    static string N(string engine, string s) => engine == "oracle" ? s.ToUpperInvariant() : s;

    /// <summary>shop.orders (id, total) and crm.orders (id, region), crm.leads (lead_id, score), crm.audit.log (at) where databases hold schemas.</summary>
    static Snapshots Both(string engine)
    {
        string Schema(string db) => engine switch { "tsql" => "dbo", "mysql" or "tidb" or "clickhouse" => db, "cockroach" or "pg" => "public", "oracle" => "APP", _ => "main" };
        SnapObject T(long id, string schema, string name, params string[] cols) =>
            new() { Id = id, Schema = schema, Name = N(engine, name), Kind = ObjectKind.Table, Columns = [.. cols.Select((c, i) => new SnapColumn { Name = N(engine, c), Type = "int", Pk = i == 0 })] };
        SchemaSnapshot Snap(string db, params SnapObject[] objects) => new() { ProfileId = "p", Database = db, Status = SnapshotStatus.Fresh, Fks = [], Objects = objects };
        var crm = new List<SnapObject> { T(1, Schema("crm"), "orders", "id", "region"), T(2, Schema("crm"), "leads", "lead_id", "score") };
        if (engine is "tsql" or "cockroach" or "pg") crm.Add(T(3, "audit", "log", "at"));
        return new Snapshots(Snap("shop", T(1, Schema("shop"), "orders", "id", "total")), Snap("crm", [.. crm]));
    }

    static CompletionItem[] Items(string engine, string marked, ISchemaSource source)
    {
        var (service, dialect) = Of(engine);
        var at = marked.IndexOf('|');
        return service.Complete(new CompleteParams
        {
            DocId = $"other-{engine}-{Guid.NewGuid()}", Text = marked.Remove(at, 1), Offset = at, Dialect = dialect, ProfileId = "p", Database = "shop",
            Schema = engine == "oracle" ? "APP" : null,
        }, source, CancellationToken.None);
    }

    static string[] Columns(string engine, string marked, ISchemaSource? source = null) =>
        [.. Items(engine, marked, source ?? Both(engine)).Where(i => i.Kind == CompletionKind.Column).Select(i => i.Label).Order(StringComparer.Ordinal)];

    /// <summary>crm's table as each engine writes it from shop.</summary>
    public static TheoryData<string, string> Written => new()
    {
        { "tsql", "crm.dbo." }, { "tsql", "crm.." }, { "tsql", "CRM.dbo." }, { "mysql", "crm." }, { "mysql", "`crm`." }, { "tidb", "crm." }, { "clickhouse", "crm." },
        { "cockroach", "crm.public." }, { "cockroach", "crm." }, { "cockroach", "CRM." },
    };

    [Theory, MemberData(nameof(Written))]
    public void Offers_the_other_databases_columns_in_every_slot(string engine, string q)
    {
        string[] leads = ["lead_id", "score"];
        Assert.Equal(leads, Columns(engine, $"SELECT a.| FROM {q}leads a"));
        Assert.Equal(["a.lead_id", "a.score"], Columns(engine, $"SELECT * FROM {q}leads a WHERE |"));
        Assert.Equal(leads, Columns(engine, $"SELECT * FROM {q}leads WHERE |"));
        Assert.Equal(leads, Columns(engine, $"SELECT {q}leads.| FROM {q}leads"));
        Assert.Equal(["a.lead_id", "a.score", "o.id", "o.total"], Columns(engine, $"SELECT * FROM orders o JOIN {q}leads a ON |"));
        Assert.Equal(leads, Columns(engine, $"INSERT INTO {q}leads (|"));
        if (engine != "clickhouse") Assert.Equal(leads, Columns(engine, $"UPDATE {q}leads SET |")); // ClickHouse: ALTER TABLE … UPDATE
        // The table this database has too: the other one's columns, not this one's.
        Assert.Equal(["id", "region"], Columns(engine, $"SELECT a.| FROM {q}orders a"));
        // Its primary key is still flagged.
        Assert.True(Items(engine, $"SELECT a.| FROM {q}leads a", Both(engine)).Single(i => i.Label == "lead_id").Pk);
    }

    [Theory]
    [InlineData("tsql", "crm.dbo.orders", "shop.dbo.orders", "crm.dbo.orders")]
    [InlineData("mysql", "crm.orders", "shop.orders", "crm.orders")]
    [InlineData("tidb", "crm.orders", "shop.orders", "crm.orders")]
    [InlineData("clickhouse", "crm.orders", "shop.orders", "crm.orders")]
    [InlineData("cockroach", "crm.orders", "shop.public.orders", "crm.public.orders")]
    public void Two_tables_of_one_name_never_mix(string engine, string other, string mine, string theirs)
    {
        // `orders.id` is ambiguous there (measured on MySQL, MariaDB and CockroachDB): each column by its table's full name.
        string[] all = [$"{mine}.id", $"{mine}.total", $"{theirs}.id", $"{theirs}.region"];
        // CockroachDB: the longer name is the first table's where that one is written with fewer names before it.
        string Both(string between) => engine == "cockroach" ? $"{other}{between}orders" : $"orders{between}{other}";
        Assert.Equal(all.Order(StringComparer.Ordinal), Columns(engine, $"SELECT * FROM {Both(" JOIN ")} ON |"));
        Assert.Equal(["id", "region"], Columns(engine, $"SELECT {other}.| FROM {Both(", ")}"));
    }

    /// <summary>CockroachDB 26.2, run there: in <c>FROM orders, crm.orders</c> the text crm.public.orders.id gives the first table's id.</summary>
    [Fact]
    public void Cockroachdb_a_table_written_longer_than_one_of_its_name_before_it_is_offered_no_columns()
    {
        Assert.Equal(["shop.public.orders.id", "shop.public.orders.total"], Columns("cockroach", "SELECT * FROM orders JOIN crm.orders ON |"));
        Assert.Equal(4, Columns("cockroach", "SELECT * FROM shop.public.orders JOIN crm.public.orders ON |").Length);
        Assert.Equal(["o.id", "o.total", "orders.id", "orders.region"], Columns("cockroach", "SELECT * FROM orders o JOIN crm.orders ON |"));
    }

    /// <summary>MySQL 8.4, run there: a CTE or a derived table answers to its name under every database.</summary>
    [Theory, InlineData("WITH orders AS (SELECT 1 AS n) SELECT 1 FROM crm.orders WHERE EXISTS (SELECT 1 FROM orders WHERE |)"), InlineData("SELECT 1 FROM crm.orders WHERE EXISTS (SELECT 1 FROM (SELECT 1 AS n) orders WHERE |)")]
    public void MySql_a_full_name_past_a_cte_or_a_derived_table_of_its_name_is_not_offered(string marked) =>
        Assert.DoesNotContain(Columns("mysql", marked), c => c.Contains("id", StringComparison.Ordinal) || c.Contains("region", StringComparison.Ordinal));

    [Fact]
    public void Sql_server_a_schema_of_the_other_database_and_cockroachdbs_schema_first_rule()
    {
        Assert.Equal(["at"], Columns("tsql", "SELECT l.| FROM crm.audit.log l"));
        Assert.Equal(["at"], Columns("cockroach", "SELECT l.| FROM crm.audit.log l"));
        Assert.Empty(Columns("cockroach", "SELECT l.| FROM crm.log l")); // crm.public has no log
        // A schema named like the database comes first; what it lacks is then looked up in the database (measured).
        var both = Both("cockroach");
        var shop = both.Get("p", "shop")!;
        var withSchema = new Snapshots(shop with { Objects = [.. shop.Objects, new SnapObject { Id = 9, Schema = "crm", Name = "orders", Kind = ObjectKind.Table, Columns = [new SnapColumn { Name = "here", Type = "int" }] }] }, both.Get("p", "crm")!);
        Assert.Equal(["here"], Columns("cockroach", "SELECT a.| FROM crm.orders a", withSchema));
        Assert.Equal(["lead_id", "score"], Columns("cockroach", "SELECT a.| FROM crm.leads a", withSchema));
        Assert.Equal(["id", "region"], Columns("cockroach", "SELECT a.| FROM crm.public.orders a", withSchema));
        // This database's own name.
        Assert.Equal(["id", "total"], Columns("cockroach", "SELECT a.| FROM shop.orders a"));
        Assert.Equal(["id", "total"], Columns("tsql", "SELECT a.| FROM shop.dbo.orders a"));
    }

    /// <summary>
    /// No other database: PostgreSQL refuses the name ("cross-database references are not implemented"), Oracle has schemas and
    /// database links (SERVICE.SCHEMA.T is no name), and what SQLite and DuckDB attach is in no snapshot. Nothing is offered,
    /// above all not this database's table of the same name (PostgreSQL and DuckDB did before).
    /// </summary>
    [Theory]
    [InlineData("pg", "crm.public.orders")]
    [InlineData("pg", "crm.orders")]
    [InlineData("oracle", "crm.app.orders")]
    [InlineData("sqlite", "crm.orders")]
    [InlineData("duckdb", "crm.main.orders")]
    [InlineData("duckdb", "crm.orders")]
    public void An_engine_without_cross_database_names_offers_nothing(string engine, string name)
    {
        var source = Both(engine);
        foreach (var sql in (string[])[$"SELECT a.| FROM {name} a", $"SELECT * FROM {name} a WHERE |", $"INSERT INTO {name} (|"])
            Assert.Empty(Columns(engine, sql, source));
        Assert.DoesNotContain("crm", source.Asked);
    }

    [Theory]
    [InlineData("pg", "shop.public.orders", "id", "total")]
    [InlineData("duckdb", "shop.main.orders", "id", "total")]
    public void A_three_part_name_in_this_database_still_resolves(string engine, string name, params string[] columns) =>
        Assert.Equal(columns, Columns(engine, $"SELECT a.| FROM {name} a"));

    [Theory]
    [InlineData("tsql", "nowhere.dbo.orders")]
    [InlineData("mysql", "nowhere.orders")]
    [InlineData("tidb", "nowhere.orders")]
    [InlineData("clickhouse", "nowhere.orders")]
    [InlineData("cockroach", "nowhere.public.orders")]
    [InlineData("cockroach", "nowhere.orders")]
    public void A_name_that_is_no_known_database_asks_for_no_snapshot(string engine, string name)
    {
        // The cache would keep an empty snapshot under it and push a real one out (SchemaCache.MaxSnapshots).
        var source = Both(engine);
        Assert.Empty(Columns(engine, $"SELECT a.| FROM {name} a", source));
        Assert.DoesNotContain("nowhere", source.Asked);
    }

    [Fact]
    public async Task Meta_snapshot_bounds_its_names_at_the_rpc_boundary()
    {
        // §13 rule 7: the names key caches, as lang.complete's do.
        await using var h = new TestHost();
        var tooLong = new string('x', 1025);
        foreach (var p in (SnapshotParams[])[new() { ProfileId = "p", Database = tooLong }, new() { ProfileId = tooLong, Database = "d" }])
            Assert.Contains("at most 1024 characters", (await Assert.ThrowsAsync<QuerithmException>(() => h.Rpc.MetaSnapshot(p))).Message);
    }

    [Theory, InlineData("tsql", "crm.dbo.leads"), InlineData("mysql", "crm.leads"), InlineData("cockroach", "crm.leads"), InlineData("clickhouse", "crm.leads")]
    public void A_database_being_read_for_the_first_time_offers_nothing_and_fails_nothing(string engine, string name)
    {
        var both = Both(engine);
        var source = new Snapshots(both.Get("p", "shop")!, new SchemaSnapshot { ProfileId = "p", Database = "crm", Status = SnapshotStatus.Refreshing, Objects = [], Fks = [] });
        Assert.Empty(Columns(engine, $"SELECT a.| FROM {name} a", source));
        Assert.Equal(["o.id", "o.total"], Columns(engine, $"SELECT * FROM orders o JOIN {name} a ON |", source));
    }

    // ------------------------------------------------------------------------------------------- review of 2026-12-16

    [Theory]
    [InlineData("tsql", "crm.dbo.orders", "crm.dbo.orders")]
    [InlineData("mysql", "crm.orders", "crm.orders")]
    [InlineData("tidb", "crm.orders", "crm.orders")]
    [InlineData("clickhouse", "crm.orders", "crm.orders")]
    [InlineData("cockroach", "crm.orders", "crm.public.orders")]
    [InlineData("pg", null, null)]
    [InlineData("oracle", null, null)]
    [InlineData("sqlite", null, null)]
    [InlineData("duckdb", null, null)]
    public void The_same_table_in_a_subquery_and_around_it_keeps_its_short_names(string engine, string? other, string? theirs)
    {
        foreach (var sql in (string[])["SELECT * FROM orders WHERE id IN (SELECT | FROM orders)", "UPDATE orders SET total = (SELECT | FROM orders)", "SELECT * FROM orders WHERE EXISTS (SELECT 1 FROM orders WHERE |)"])
        {
            var got = Columns(engine, sql);
            Assert.DoesNotContain(got, c => c.Count(x => x == '.') > 1);
            Assert.Contains(got, c => c.Equals("id", StringComparison.OrdinalIgnoreCase) || c.Equals("orders.id", StringComparison.OrdinalIgnoreCase));
        }
        // Each column once: the outer table's are the inner one's, under one name (review of 2808006).
        var schema = engine switch { "tsql" => "dbo.", "mysql" or "tidb" or "clickhouse" => "shop.", "oracle" => "app.", "sqlite" or "duckdb" => "main.", _ => "public." };
        foreach (var sql in (string[])[
            "SELECT * FROM orders WHERE id IN (SELECT | FROM orders)", $"SELECT * FROM {schema}orders WHERE id IN (SELECT | FROM orders)", "SELECT * FROM orders WHERE id = (SELECT MIN(|) FROM orders)",
            "DELETE FROM orders WHERE id IN (SELECT | FROM orders)", $"UPDATE orders SET total = (SELECT MAX(|) FROM {schema}orders)", "SELECT * FROM orders WHERE id IN (SELECT id FROM orders WHERE total > (SELECT | FROM orders))"])
            Assert.True(new[] { "id", "total" }.SequenceEqual(Columns(engine, sql).Select(c => c.ToLowerInvariant())), $"{sql}: {string.Join(", ", Columns(engine, sql))}");
        Assert.Equal(["a", "b"], Columns(engine, "WITH c AS (SELECT 1 AS a, 2 AS b" + (engine == "oracle" ? " FROM dual" : "") + ") SELECT * FROM c WHERE a IN (SELECT | FROM c)").Select(c => c.ToLowerInvariant()));
        if (other == null) return;
        // Another database's table of the name around it: the short name means the inner one, the outer one needs its full one.
        Assert.Equal(new[] { $"{theirs}.id", $"{theirs}.region", "orders.id", "orders.total" }.Order(StringComparer.Ordinal), Columns(engine, $"SELECT * FROM {other} WHERE id IN (SELECT | FROM orders)"));
    }

    // Review round 2 (2026-12-16); tier 1's cases of otherDatabase.test.ts. NestedNameTests has the nested ones.
    const string Both2 = "crm.dbo.orders.id crm.dbo.orders.region shop.dbo.orders.id shop.dbo.orders.total";

    [Theory]
    [InlineData("UPDATE orders SET | FROM crm.dbo.orders", "id total")]
    [InlineData("UPDATE orders SET total = | FROM crm.dbo.orders", Both2)]
    [InlineData("DELETE orders FROM crm.dbo.orders WHERE |", Both2)]
    [InlineData("UPDATE o SET | FROM crm.dbo.orders o", "id region")]
    [InlineData("UPDATE orders SET | FROM dbo.orders", "id total")]
    [InlineData("UPDATE orders SET | FROM LINK.shop.dbo.orders", "id total")]
    [InlineData("UPDATE orders SET total = | FROM LINK.shop.dbo.orders", "dbo.orders.id dbo.orders.total")]
    [InlineData("SELECT * FROM orders JOIN LINK.shop.dbo.orders ON |", "dbo.orders.id dbo.orders.total")]
    [InlineData("SELECT * FROM LINK.shop.dbo.orders WHERE EXISTS (SELECT 1 FROM orders WHERE |)", "orders.id orders.total")]
    [InlineData("SELECT * FROM orders WHERE EXISTS (SELECT 1 FROM LINK.shop.dbo.orders WHERE |)", "dbo.orders.id dbo.orders.total")]
    [InlineData("SELECT shop.dbo.orders.| FROM orders, LINK.shop.dbo.orders", "id total")]
    [InlineData("SELECT LINK.shop.dbo.orders.| FROM orders, LINK.shop.dbo.orders", "")]
    [InlineData("SELECT LINK.shop.dbo.orders.| FROM orders", "")]
    public void Targets_and_linked_servers(string sql, string columns) =>
        Assert.Equal(columns, string.Join(' ', Columns("tsql", sql)));

    [Theory]
    [InlineData("LINK.crm.dbo.leads")]
    [InlineData("LINK.shop.dbo.orders")]
    [InlineData("LINK.crm..leads")]
    [InlineData("LINK...orders")]
    [InlineData("[LINK].[crm].[dbo].[leads]")]
    public void A_linked_servers_table_is_never_this_servers(string name)
    {
        var source = Both("tsql");
        foreach (var sql in (string[])[$"SELECT a.| FROM {name} a", $"SELECT * FROM {name} a WHERE |", $"SELECT * FROM {name} WHERE |", $"INSERT INTO {name} (|", $"UPDATE {name} SET |", $"SELECT {name}.| FROM {name}", $"SELECT {name}.|"])
            Assert.True(Columns("tsql", sql, source).Length == 0, $"{sql}: {string.Join(", ", Columns("tsql", sql, source))}");
        Assert.DoesNotContain("crm", source.Asked);
        Assert.Equal(["o.id", "o.total"], Columns("tsql", $"SELECT * FROM orders o JOIN {name} a ON |", source));
    }

    [Theory, InlineData("tsql", "crm.dbo."), InlineData("mysql", "crm."), InlineData("tidb", "crm."), InlineData("clickhouse", "crm."), InlineData("cockroach", "crm.")]
    public void A_star_over_a_union_reads_its_first_branch_alone(string engine, string q)
    {
        var source = Both(engine);
        Assert.Equal(["id", "total"], Columns(engine, $"SELECT d.| FROM (SELECT * FROM orders UNION ALL SELECT * FROM {q}leads) d", source));
        Assert.DoesNotContain("crm", source.Asked);
    }
}
