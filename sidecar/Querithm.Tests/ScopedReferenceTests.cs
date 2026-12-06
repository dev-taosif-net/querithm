using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.MySql;
using Querithm.Intelligence.Oracle;
using Querithm.Intelligence.DuckDb;
using Querithm.Intelligence.PgSql;
using Querithm.Intelligence.Sqlite;

namespace Querithm.Tests;

/// <summary>
/// Completion Phase 2 slice 1a: Find usages, Rename and the name under the cursor resolve a name by query level on every
/// engine that reads references from tokens (PostgreSQL, MySQL / MariaDB, Oracle; SQLite and DuckDB since slice 1b). Before, each statement was one flat
/// list of tables: an inner alias resolved to the outer table, a CTE named like a table was the table, and an unqualified
/// column in a subquery belonged to every table of the statement.
/// </summary>
public class ScopedReferenceTests
{
    public sealed record Engine(string Name, IReferenceFinder Finder, RefContext Ctx, string Schema, Func<string, string> Id)
    {
        public override string ToString() => Name;
        public RefTarget Column(string table, string column) => new(RefKind.Column, Schema, Id(table), Id(column));
        public RefTarget Table(string table) => new(RefKind.Table, Schema, Id(table));
    }

    static RefContext Ctx(string schema, Func<string, string> id, StringComparer names)
    {
        var tables = new Dictionary<(string, string), string[]>
        {
            [(id(schema), id("orders"))] = [id("id"), id("customer_id"), id("order_date")],
            [(id(schema), id("customers"))] = [id("id"), id("name")],
        };
        return new RefContext
        {
            DefaultSchema = id(schema),
            Columns = (s, t) => tables.FirstOrDefault(kv => names.Equals(kv.Key.Item1, s) && names.Equals(kv.Key.Item2, t)).Value,
            SchemasOf = n => tables.Keys.Where(k => names.Equals(k.Item2, n)).Select(k => k.Item1).Distinct().ToArray(),
        };
    }

    static readonly Func<string, string> Same = s => s;
    static readonly Func<string, string> Upper = s => s.ToUpperInvariant();

    static readonly Engine Postgres = new("postgres", new PgReferenceFinder(), Ctx("public", Same, StringComparer.Ordinal), "public", Same);
    static readonly Engine MySql = new("mysql", new MySqlReferenceFinder(), Ctx("app", Same, StringComparer.OrdinalIgnoreCase), "app", Same);
    static readonly Engine Oracle = new("oracle", new OracleReferenceFinder(), Ctx("APP", Upper, StringComparer.Ordinal), "APP", Upper);
    // Slice 1b: both compare every name case-insensitively, quoted or not.
    static readonly Engine Sqlite = new("sqlite", SqliteCompletion.References, Ctx("main", Same, StringComparer.OrdinalIgnoreCase), "main", Same);
    static readonly Engine DuckDb = new("duckdb", DuckDbLanguageService.References, Ctx("main", Same, StringComparer.OrdinalIgnoreCase), "main", Same);

    public static TheoryData<Engine> Engines => new() { Postgres, MySql, Oracle, Sqlite, DuckDb };

    static List<(int Offset, RefConfidence Confidence)> Hits(Engine e, string sql, RefTarget target) =>
        e.Finder.Find(sql, target, e.Ctx).Hits.Select(h => (h.Offset, h.Confidence)).ToList();

    /// <summary>The offset of the <paramref name="nth"/> (0-based) occurrence of <paramref name="part"/> plus <paramref name="add"/>.</summary>
    static int At(string sql, string part, int nth = 0, int add = 0)
    {
        var at = -1;
        for (var k = 0; k <= nth; k++) at = sql.IndexOf(part, at + 1, StringComparison.Ordinal);
        Assert.True(at >= 0, $"'{part}' #{nth} not in the text");
        return at + add;
    }

    const string Shadow = "SELECT a.id FROM orders a WHERE EXISTS (SELECT 1 FROM customers a WHERE a.id = 1)";

    [Theory, MemberData(nameof(Engines))]
    public void An_inner_alias_hides_the_outer_one(Engine e)
    {
        var outer = At(Shadow, "a.id", 0, 2);
        var inner = At(Shadow, "a.id", 1, 2);
        // Before: both a.id were orders' (exact), and customers.id had no hit.
        Assert.Equal([(outer, RefConfidence.Exact)], Hits(e, Shadow, e.Column("orders", "id")));
        Assert.Equal([(inner, RefConfidence.Exact)], Hits(e, Shadow, e.Column("customers", "id")));
        Assert.Equal(e.Column("customers", "id"), e.Finder.TargetAt(Shadow, inner + 1, e.Ctx));
        Assert.Equal(e.Column("orders", "id"), e.Finder.TargetAt(Shadow, outer + 1, e.Ctx));
    }

    [Theory, MemberData(nameof(Engines))]
    public void An_alias_highlights_only_its_own_query_level(Engine e)
    {
        var outerAlias = At(Shadow, "orders a", 0, 7);
        var outerUse = At(Shadow, "a.id", 0);
        var innerAlias = At(Shadow, "customers a", 0, 10);
        var innerUse = At(Shadow, "a.id", 1);
        Assert.Equal([(outerUse, 1), (outerAlias, 1)], e.Finder.LocalOccurrences(Shadow, outerUse)!.OrderBy(x => x.Offset));
        Assert.Equal([(innerAlias, 1), (innerUse, 1)], e.Finder.LocalOccurrences(Shadow, innerAlias)!.OrderBy(x => x.Offset));
    }

    const string CteShadow = "WITH orders AS (SELECT id FROM customers) SELECT id FROM orders";

    [Theory, MemberData(nameof(Engines))]
    public void A_cte_named_like_a_table_is_not_the_table(Engine e)
    {
        // Before: FROM orders (the CTE) was an exact hit of the table, and both id were possible orders.id.
        Assert.Empty(Hits(e, CteShadow, e.Table("orders")));
        Assert.Empty(Hits(e, CteShadow, e.Column("orders", "id")));
        // customers.id: exact in the CTE's body, possible where the CTE passes it on.
        Assert.Equal([(At(CteShadow, "id"), RefConfidence.Exact), (At(CteShadow, "SELECT id", 1, 7), RefConfidence.Possible)],
            Hits(e, CteShadow, e.Column("customers", "id")));
        Assert.Null(e.Finder.TargetAt(CteShadow, At(CteShadow, "FROM orders", 0, 6), e.Ctx));
        // The CTE's name and its use highlight together.
        Assert.Equal([(At(CteShadow, "orders"), 6), (At(CteShadow, "FROM orders", 0, 5), 6)],
            e.Finder.LocalOccurrences(CteShadow, At(CteShadow, "FROM orders", 0, 6))!.OrderBy(x => x.Offset));
    }

    /// <summary>PostgreSQL and MySQL: a CTE's own name in its body is the table unless WITH RECURSIVE (Oracle: <see cref="Oracle_recursive_subquery_factoring_needs_no_keyword"/>).</summary>
    public static TheoryData<Engine> KeywordRecursion => new() { Postgres, MySql, DuckDb };

    [Theory, MemberData(nameof(KeywordRecursion))]
    public void A_cte_body_reads_the_table_of_the_same_name(Engine e)
    {
        // Without RECURSIVE a CTE is not visible in its own body: the orders there is the table.
        const string sql = "WITH orders AS (SELECT id FROM orders WHERE id > 0) SELECT id FROM orders";
        Assert.Equal([At(sql, "FROM orders", 0, 5)], Hits(e, sql, e.Table("orders")).Select(h => h.Offset));
        var columnHits = Hits(e, sql, e.Column("orders", "id"));
        Assert.Contains((At(sql, "SELECT id", 0, 7), RefConfidence.Exact), columnHits);
        Assert.Contains((At(sql, "WHERE id", 0, 6), RefConfidence.Exact), columnHits);
        // The outer id comes through the CTE: possible, never exact.
        Assert.Contains((At(sql, "SELECT id", 1, 7), RefConfidence.Possible), columnHits);
    }

    [Theory, MemberData(nameof(KeywordRecursion))]
    public void A_recursive_cte_names_itself_in_its_body(Engine e)
    {
        const string sql = "WITH RECURSIVE orders (n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM orders WHERE n < 3) SELECT n FROM orders";
        Assert.Empty(Hits(e, sql, e.Table("orders")));
        // The CTE's name and both uses highlight together.
        Assert.Equal(3, e.Finder.LocalOccurrences(sql, At(sql, "FROM orders", 0, 6))!.Count);
    }

    [Fact]
    public void Oracle_recursive_subquery_factoring_needs_no_keyword()
    {
        // Oracle reads a query name inside its own subquery as the query itself (recursive), never the table.
        const string sql = "WITH orders (n) AS (SELECT 1 FROM dual UNION ALL SELECT n + 1 FROM orders WHERE n < 3) SELECT n FROM orders";
        Assert.Empty(Hits(Oracle, sql, Oracle.Table("orders")));
        Assert.Equal(3, Oracle.Finder.LocalOccurrences(sql, At(sql, "FROM orders", 1, 6))!.Count);
    }

    const string Nested = "SELECT id FROM orders WHERE customer_id IN (SELECT id FROM customers)";

    [Theory, MemberData(nameof(Engines))]
    public void An_unqualified_column_belongs_to_the_innermost_level_that_has_it(Engine e)
    {
        var outer = At(Nested, "id");
        var inner = At(Nested, "SELECT id", 1, 7);
        // Before: both possible orders.id ("2 tables in scope").
        Assert.Equal([(outer, RefConfidence.Exact)], Hits(e, Nested, e.Column("orders", "id")));
        Assert.Equal([(inner, RefConfidence.Exact)], Hits(e, Nested, e.Column("customers", "id")));
        Assert.Equal(e.Column("customers", "id"), e.Finder.TargetAt(Nested, inner + 1, e.Ctx));
    }

    [Theory, MemberData(nameof(Engines))]
    public void A_correlated_column_reaches_the_outer_level(Engine e)
    {
        const string sql = "SELECT 1 FROM orders o WHERE EXISTS (SELECT 1 FROM customers c WHERE c.id = customer_id)";
        // customers has no customer_id: the name is the outer orders'.
        Assert.Equal([(At(sql, "= customer_id", 0, 2), RefConfidence.Exact)], Hits(e, sql, e.Column("orders", "customer_id")));
    }

    [Theory, MemberData(nameof(Engines))]
    public void A_derived_table_passes_its_columns_through_as_possible(Engine e)
    {
        const string sql = "SELECT d.id FROM (SELECT id FROM orders) d";
        Assert.Equal([(At(sql, "d.id", 0, 2), RefConfidence.Possible), (At(sql, "SELECT id", 0, 7), RefConfidence.Exact)],
            Hits(e, sql, e.Column("orders", "id")));
        // A derived table over another table passes nothing of orders.
        Assert.Empty(Hits(e, "SELECT d.id FROM (SELECT id FROM customers) d", e.Column("orders", "id")));
    }

    [Theory, MemberData(nameof(Engines))]
    public void An_insert_column_list_belongs_to_its_target_not_to_the_query_feeding_it(Engine e)
    {
        const string sql = "INSERT INTO orders (id, customer_id) SELECT id, id FROM customers";
        Assert.Equal([(At(sql, "(id", 0, 1), RefConfidence.Exact)], Hits(e, sql, e.Column("orders", "id")));
        Assert.Equal(e.Column("orders", "id"), e.Finder.TargetAt(sql, At(sql, "(id", 0, 2), e.Ctx));
        Assert.Equal(2, Hits(e, sql, e.Column("customers", "id")).Count);
    }

    [Fact]
    public void Oracle_delete_without_from_keeps_its_alias_and_a_remote_table_is_never_local()
    {
        var e = Oracle;
        const string delete = "DELETE orders o WHERE o.id = 1 AND EXISTS (SELECT 1 FROM customers o WHERE o.id = 2)";
        Assert.Equal([(At(delete, "o.id", 0, 2), RefConfidence.Exact)], Hits(e, delete, e.Column("orders", "id")));
        Assert.Equal([(At(delete, "o.id", 1, 2), RefConfidence.Exact)], Hits(e, delete, e.Column("customers", "id")));
        // orders@lnk is another database's table: neither its name nor its columns are APP.ORDERS'.
        const string remote = "SELECT id FROM orders@lnk";
        Assert.Empty(Hits(e, remote, e.Table("orders")));
        Assert.Empty(Hits(e, remote, e.Column("orders", "id")));
    }

    [Fact]
    public void Mysql_insert_without_into_owns_its_column_list()
    {
        var e = MySql;
        const string sql = "INSERT orders (id) SELECT id FROM customers";
        Assert.Equal([(At(sql, "(id", 0, 1), RefConfidence.Exact)], Hits(e, sql, e.Column("orders", "id")));
        Assert.Equal([(At(sql, "orders"), RefConfidence.Exact)], Hits(e, sql, e.Table("orders")));
    }

    [Theory, MemberData(nameof(Engines))]
    public void Set_operands_are_levels_of_their_own(Engine e)
    {
        const string sql = "SELECT id FROM orders UNION ALL SELECT id FROM customers";
        Assert.Equal([(At(sql, "id"), RefConfidence.Exact)], Hits(e, sql, e.Column("orders", "id")));
        Assert.Equal([(At(sql, "SELECT id", 1, 7), RefConfidence.Exact)], Hits(e, sql, e.Column("customers", "id")));
    }

    // ---------------------------------------------------------------------------------------- review 2026-12-06 (round 1)

    public static TheoryData<Engine, string> ThenUpdate => new()
    {
        { Postgres, "CREATE FUNCTION f(v int) RETURNS void LANGUAGE plpgsql AS $$ BEGIN IF v > 0 THEN UPDATE orders o SET order_date = now() WHERE o.id = v; END IF; END $$;" },
        { MySql, "CREATE PROCEDURE p(v INT) BEGIN IF v > 0 THEN UPDATE orders o SET order_date = NOW() WHERE o.id = v; END IF; END" },
        { Oracle, "CREATE OR REPLACE PROCEDURE p(v NUMBER) IS BEGIN IF v > 0 THEN UPDATE orders o SET order_date = SYSDATE WHERE o.id = v; END IF; END;" },
    };

    [Theory, MemberData(nameof(ThenUpdate))]
    public void A_procedural_then_update_is_a_target(Engine e, string sql)
    {
        // Before the fix the reader skipped every THEN UPDATE (meant for MERGE's THEN UPDATE SET): Rename missed both names.
        Assert.Contains((At(sql, "orders"), RefConfidence.Exact), Hits(e, sql, e.Table("orders")));
        // An unqualified name in a stored program may be a variable (possible there by design): only that it is found.
        Assert.Equal([At(sql, "order_date")], Hits(e, sql, e.Column("orders", "order_date")).Select(h => h.Offset));
        Assert.Contains((At(sql, "o.id", 0, 2), RefConfidence.Exact), Hits(e, sql, e.Column("orders", "id")));
        Assert.Equal(e.Column("orders", "order_date"), e.Finder.TargetAt(sql, At(sql, "order_date", 0, 1), e.Ctx));
        Assert.Equal([(At(sql, "orders o", 0, 7), 1), (At(sql, "o.id"), 1)], e.Finder.LocalOccurrences(sql, At(sql, "o.id")));
    }

    [Theory, MemberData(nameof(Engines))]
    public void A_merge_update_action_is_still_no_new_target(Engine e)
    {
        var sql = e == MySql
            ? "UPDATE orders o JOIN customers c ON c.id = o.customer_id SET order_date = NULL"
            : "MERGE INTO orders o USING customers c ON (c.id = o.customer_id) WHEN MATCHED THEN UPDATE SET order_date = NULL";
        Assert.Equal([(At(sql, "order_date"), RefConfidence.Exact)], Hits(e, sql, e.Column("orders", "order_date")));
    }

    [Theory, MemberData(nameof(Engines))]
    public void An_inner_level_of_unknown_items_does_not_hide_the_outer_target(Engine e)
    {
        // audit_log is not in the snapshot: it may have order_date too, so the hit is possible, not lost.
        const string sql = "SELECT 1 FROM orders o WHERE EXISTS (SELECT 1 FROM audit_log a WHERE a.x = 1 AND order_date = 2)";
        Assert.Equal([(At(sql, "order_date"), RefConfidence.Possible)], Hits(e, sql, e.Column("orders", "order_date")));
        // A known inner table that has the column still takes it.
        const string known = "SELECT 1 FROM orders o WHERE EXISTS (SELECT 1 FROM customers c WHERE c.name = 'x' AND id = 2)";
        Assert.Empty(Hits(e, known, e.Column("orders", "id")));
    }

    [Theory, MemberData(nameof(Engines))]
    public void A_derived_table_at_the_same_level_is_read_by_its_select_list(Engine e)
    {
        const string sql = "SELECT order_date FROM orders o JOIN (SELECT id FROM customers) d ON d.id = o.customer_id";
        // Before: every derived table counted as unknown, so the hit was possible and Rename left it unticked.
        Assert.Equal([(At(sql, "order_date"), RefConfidence.Exact)], Hits(e, sql, e.Column("orders", "order_date")));
        const string star = "SELECT order_date FROM orders o JOIN (SELECT * FROM customers) d ON d.id = o.customer_id";
        Assert.Equal([(At(star, "order_date"), RefConfidence.Possible)], Hits(e, star, e.Column("orders", "order_date")));
        const string named = "SELECT order_date FROM orders o JOIN (SELECT id, name AS order_date FROM customers) d ON d.id = o.customer_id";
        Assert.Equal([(At(named, "order_date"), RefConfidence.Possible)], Hits(e, named, e.Column("orders", "order_date")));
        const string cte = "WITH d AS (SELECT id FROM customers) SELECT order_date FROM orders o JOIN d ON d.id = o.customer_id";
        Assert.Equal([(At(cte, "order_date"), RefConfidence.Exact)], Hits(e, cte, e.Column("orders", "order_date")));
    }

    [Fact]
    public void Postgres_a_scalar_function_in_from_is_no_owner_of_other_names()
    {
        var e = Postgres;
        const string sql = "SELECT order_date, g FROM orders o, generate_series(1, 3) g";
        Assert.Equal([(At(sql, "order_date"), RefConfidence.Exact)], Hits(e, sql, e.Column("orders", "order_date")));
    }

    [Theory, MemberData(nameof(Engines))]
    public void An_inner_unaliased_table_hides_an_outer_alias_of_the_same_name(Engine e)
    {
        const string sql = "SELECT 1 FROM orders customers WHERE EXISTS (SELECT 1 FROM customers WHERE customers.id = 1)";
        // Before: the inner customers.id resolved to the outer alias, an exact hit for orders.id.
        Assert.Empty(Hits(e, sql, e.Column("orders", "id")));
        Assert.Equal([(At(sql, "customers.id", 0, 10), RefConfidence.Exact)], Hits(e, sql, e.Column("customers", "id")));
    }

    // ---------------------------------------------------------------------------------------- review 2026-12-06 (round 2)

    public static TheoryData<string> LevelShapes => new()
    {
        Shadow,
        "SELECT d.id FROM orders o JOIN (SELECT c.id FROM customers c WHERE EXISTS (SELECT 1 FROM orders x WHERE x.id = c.id)) d ON d.id = o.id",
        "SELECT * FROM orders o, LATERAL (SELECT c.id FROM customers c WHERE c.id = o.customer_id) l JOIN (SELECT 1 AS k) z ON true",
        "WITH a AS (SELECT id FROM orders), b AS (SELECT a.id FROM a JOIN customers c ON c.id = a.id) SELECT b.id FROM b",
        "(SELECT o.id FROM orders o) UNION ALL (SELECT c.id FROM customers c) EXCEPT SELECT x.id FROM orders x",
        "SELECT o.id FROM orders o WHERE o.id IN (SELECT c.id FROM customers c UNION SELECT x.id FROM orders x WHERE x.id = o.id)",
        "INSERT INTO orders (id) SELECT c.id FROM customers c JOIN (orders o JOIN customers k ON k.id = o.id) ON c.id = o.id",
        "MERGE INTO orders o USING (SELECT c.id FROM customers c) s ON (s.id = o.id) WHEN MATCHED THEN UPDATE SET customer_id = s.id",
        "SELECT o.id FROM orders o WHERE EXISTS (SELECT 1 FROM customers c WHERE c.id = o.id AND (SELECT k.id FROM orders k",
        "SELECT a.x FROM (SELECT b.x FROM (SELECT c.x FROM (SELECT 1 AS x) c) b) a, customers z WHERE z.id = a.x",
    };

    [Theory, MemberData(nameof(LevelShapes))]
    public void The_level_tree_sees_what_a_scan_of_every_source_sees(string sql)
    {
        var toks = Querithm.Intelligence.PgSql.PgTokenizer.Tokenize(sql).Where(t => t.Kind is not (Querithm.Intelligence.PgSql.PgTokenKind.Whitespace or Querithm.Intelligence.PgSql.PgTokenKind.Comment)).ToList();
        var scope = Querithm.Intelligence.PgSql.Structure.StatementScope.Read(toks, 0, toks.Count, Querithm.Intelligence.PgSql.Completion.PgCompletionRules.Postgres,
            i => toks[i].Text.ToLowerInvariant(), StringComparer.Ordinal, StringComparer.Ordinal);
        scope.ForceLevelTree = true; // these statements are below the size where the tree is used
        Assert.True(scope.UsesLevelTree);
        for (var i = 0; i < toks.Count; i++)
            // Set operators are level boundaries (two operands touch there); no name stands on one.
            if (toks[i].Kind == Querithm.Intelligence.PgSql.PgTokenKind.Word && toks[i].Text.ToUpperInvariant() is not ("UNION" or "EXCEPT" or "INTERSECT"))
                Assert.Equal(scope.VisibleAtByScan(i), scope.VisibleAt(i));
    }

    [Theory, MemberData(nameof(Engines))]
    public void A_parenthesized_first_operand_names_a_ctes_columns(Engine e)
    {
        const string sql = "WITH c AS ((SELECT name FROM customers) UNION SELECT order_date FROM orders) SELECT 1 FROM customers x WHERE x.id IN (SELECT name FROM c)";
        // Before: the CTE was read by its second operand (no name), so the inner name went to the outer customers x: exact.
        Assert.Contains((At(sql, "SELECT name FROM c)", 0, 7), RefConfidence.Possible), Hits(e, sql, e.Column("customers", "name")));
    }

    [Theory, MemberData(nameof(Engines))]
    public void A_lone_derived_table_without_the_column_gives_no_hit(Engine e)
    {
        const string sql = "SELECT order_date FROM (SELECT id FROM orders) d";
        Assert.Empty(Hits(e, sql, e.Column("orders", "order_date")));
    }

    [Theory, MemberData(nameof(Engines))]
    public void Thousands_of_union_branches_keep_each_alias_to_its_own_branch(Engine e)
    {
        var sql = string.Join(" UNION ALL ", Enumerable.Range(0, 4000).Select(_ => "SELECT x.id FROM orders x WHERE x.customer_id = 1"));
        Assert.Equal(8000, Hits(e, sql, e.Column("orders", "id")).Count + Hits(e, sql, e.Column("orders", "customer_id")).Count);
        var last = sql.LastIndexOf("x.id", StringComparison.Ordinal);
        Assert.Equal(3, e.Finder.LocalOccurrences(sql, last)!.Count);
    }
}
