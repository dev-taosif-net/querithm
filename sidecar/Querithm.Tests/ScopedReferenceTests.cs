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

    // ------------------------------------------------------------- OPEN-ITEMS 2026-12-06: misses the slice 1a review left open

    /// <summary>Engines with EXTRACT(… FROM …) and TRIM(… FROM …) (SQLite has neither).</summary>
    public static TheoryData<Engine> ExtractEngines => new() { Postgres, MySql, Oracle, DuckDb };

    [Theory, MemberData(nameof(ExtractEngines))]
    public void Extract_and_trim_read_a_column_after_from_not_a_from_item(Engine e)
    {
        const string sql = "SELECT EXTRACT(YEAR FROM order_date), TRIM(BOTH ' ' FROM customer_id) FROM orders WHERE id = 1";
        // Before: order_date and customer_id were FROM items (tables), so neither got a hit and id only a possible one.
        Assert.Equal([(At(sql, "order_date"), RefConfidence.Exact)], Hits(e, sql, e.Column("orders", "order_date")));
        Assert.Equal([(At(sql, "customer_id"), RefConfidence.Exact)], Hits(e, sql, e.Column("orders", "customer_id")));
        Assert.Equal([(At(sql, "WHERE id", 0, 6), RefConfidence.Exact)], Hits(e, sql, e.Column("orders", "id")));
        Assert.Equal([(At(sql, "FROM orders", 0, 5), RefConfidence.Exact)], Hits(e, sql, e.Table("orders")));
        Assert.Equal(e.Column("orders", "order_date"), e.Finder.TargetAt(sql, At(sql, "order_date", 0, 1), e.Ctx));
    }

    /// <summary>Engines whose optimizer hints stand between the verb and its target.</summary>
    public static TheoryData<Engine, string> Hinted => new()
    {
        { MySql, "INSERT /*+ SET_VAR(sort_buffer_size = 16M) */ INTO orders (id) SELECT id FROM customers" },
        { Oracle, "INSERT /*+ APPEND */ INTO orders (id) SELECT id FROM customers" },
        { MySql, "UPDATE /*+ NO_MERGE(o) */ orders o SET order_date = NULL WHERE o.id = 1" },
        { Oracle, "UPDATE /*+ INDEX(o) */ orders o SET order_date = NULL WHERE o.id = 1" },
        { Oracle, "MERGE /*+ LEADING(o) */ INTO orders o USING customers c ON (c.id = o.customer_id) WHEN MATCHED THEN UPDATE SET order_date = NULL" },
        { Oracle, "DELETE /*+ FULL(o) */ FROM orders o WHERE o.id = 1" },
    };

    [Theory, MemberData(nameof(Hinted))]
    public void A_hint_before_a_target_keeps_the_target(Engine e, string sql)
    {
        Assert.Equal([(At(sql, "orders"), RefConfidence.Exact)], Hits(e, sql, e.Table("orders")));
        if (sql.Contains("(id)"))
        {
            Assert.Equal([(At(sql, "(id", 0, 1), RefConfidence.Exact)], Hits(e, sql, e.Column("orders", "id")));
            Assert.Equal([(At(sql, "SELECT id", 0, 7), RefConfidence.Exact)], Hits(e, sql, e.Column("customers", "id")));
        }
        if (sql.Contains("order_date")) Assert.Equal([(At(sql, "order_date"), RefConfidence.Exact)], Hits(e, sql, e.Column("orders", "order_date")));
        if (sql.Contains("o.id")) Assert.Equal([(At(sql, "o.id", 0, 2), RefConfidence.Exact)], Hits(e, sql, e.Column("orders", "id")));
    }

    [Fact]
    public void Mysql_on_duplicate_key_update_reads_the_insert_target_and_the_select_tables()
    {
        var e = MySql;
        const string sql = "INSERT INTO orders (id, order_date) SELECT id, name FROM customers ON DUPLICATE KEY UPDATE order_date = VALUES(order_date), customer_id = name";
        // Before: the UPDATE list saw only the SELECT's customers, so the target's columns there got no hit.
        Assert.Equal([(At(sql, "order_date"), RefConfidence.Exact), (At(sql, "UPDATE order_date", 0, 7), RefConfidence.Exact), (At(sql, "(order_date)", 0, 1), RefConfidence.Exact)],
            Hits(e, sql, e.Column("orders", "order_date")));
        Assert.Equal([(At(sql, "customer_id"), RefConfidence.Exact)], Hits(e, sql, e.Column("orders", "customer_id")));
        // MySQL lets the UPDATE list read the SELECT's columns too.
        Assert.Equal([(At(sql, "name"), RefConfidence.Exact), (At(sql, "= name", 0, 2), RefConfidence.Exact)], Hits(e, sql, e.Column("customers", "name")));
        Assert.Equal(e.Column("orders", "customer_id"), e.Finder.TargetAt(sql, At(sql, "customer_id", 0, 1), e.Ctx));
        // Review 2026-12-07: the name before '=' is the target's alone; a value both tables have is possible.
        const string both = "INSERT INTO orders (id) SELECT id FROM customers ON DUPLICATE KEY UPDATE id = id + 1";
        Assert.Equal([(At(both, "(id", 0, 1), RefConfidence.Exact), (At(both, "UPDATE id", 0, 7), RefConfidence.Exact), (At(both, "= id", 0, 2), RefConfidence.Possible)],
            Hits(e, both, e.Column("orders", "id")));
    }

    /// <summary>Engines with <c>INSERT … ON CONFLICT … DO UPDATE SET</c> and <c>excluded</c>.</summary>
    public static TheoryData<Engine> OnConflictEngines => new() { Postgres, Sqlite, DuckDb };

    [Theory, MemberData(nameof(OnConflictEngines))]
    public void On_conflict_do_update_belongs_to_the_insert_target(Engine e)
    {
        const string sql = "INSERT INTO orders (id, order_date) VALUES (1, NULL) ON CONFLICT (id) DO UPDATE SET order_date = (SELECT max(name) FROM customers WHERE id = excluded.id) WHERE order_date IS NULL";
        // Before: no level owned these names (an INSERT target owns only its column list), so none got a hit.
        Assert.Equal([(At(sql, "order_date"), RefConfidence.Exact), (At(sql, "SET order_date", 0, 4), RefConfidence.Exact), (At(sql, "WHERE order_date", 0, 6), RefConfidence.Exact)],
            Hits(e, sql, e.Column("orders", "order_date")));
        Assert.Equal([(At(sql, "(id", 0, 1), RefConfidence.Exact), (At(sql, "(id", 1, 1), RefConfidence.Exact), (At(sql, "excluded.id", 0, 9), RefConfidence.Exact)],
            Hits(e, sql, e.Column("orders", "id")));
        // The subquery in the SET list is a level of its own.
        Assert.Equal([(At(sql, "WHERE id", 0, 6), RefConfidence.Exact)], Hits(e, sql, e.Column("customers", "id")));
        Assert.Equal(e.Column("orders", "id"), e.Finder.TargetAt(sql, At(sql, "excluded.id", 0, 10), e.Ctx));
        // excluded is the proposed row, not the table's name: no Rename of orders starts there (review 2026-12-07).
        Assert.Null(e.Finder.TargetAt(sql, At(sql, "excluded.id", 0, 1), e.Ctx));
        Assert.Equal(e.Column("orders", "order_date"), e.Finder.TargetAt(sql, At(sql, "SET order_date", 0, 5), e.Ctx));
    }

    [Fact]
    public void Mysql_multi_table_delete_names_its_targets_by_alias()
    {
        var e = MySql;
        const string sql = "DELETE a FROM orders a JOIN customers c ON c.id = a.customer_id WHERE c.name = 'x'";
        // Before: the bare a after DELETE was no use of the alias (and read as a column).
        Assert.Equal([(At(sql, "a "), 1), (At(sql, "orders a", 0, 7), 1), (At(sql, "a.customer_id"), 1)], e.Finder.LocalOccurrences(sql, At(sql, "orders a", 0, 7))!.OrderBy(x => x.Offset));
        Assert.Equal([(At(sql, "a "), 1), (At(sql, "orders a", 0, 7), 1), (At(sql, "a.customer_id"), 1)], e.Finder.LocalOccurrences(sql, At(sql, "a "))!.OrderBy(x => x.Offset));
        const string bare = "DELETE orders, c FROM orders JOIN customers c ON c.id = orders.customer_id";
        // An unaliased target is the table itself: Rename must change it too.
        Assert.Equal([(At(bare, "orders"), RefConfidence.Exact), (At(bare, "FROM orders", 0, 5), RefConfidence.Exact), (At(bare, "orders.customer_id"), RefConfidence.Exact)],
            Hits(e, bare, e.Table("orders")));
        Assert.Equal(e.Table("orders"), e.Finder.TargetAt(bare, 8, e.Ctx));
        Assert.Empty(Hits(e, sql, new RefTarget(RefKind.Column, e.Schema, "orders", "a")));
        // Review 2026-12-07: a.* (one token) and bare names alike.
        const string star = "DELETE o.*, c.* FROM orders o JOIN customers c ON c.id = o.customer_id";
        Assert.Equal([(At(star, "c.*"), 1), (At(star, "customers c", 0, 10), 1), (At(star, "c.id"), 1)], e.Finder.LocalOccurrences(star, At(star, "customers c", 0, 10))!.OrderBy(x => x.Offset));
        const string tables = "DELETE customers.*, orders.* FROM orders JOIN customers ON customers.id = orders.customer_id";
        Assert.Contains((At(tables, "orders.*"), RefConfidence.Exact), Hits(e, tables, e.Table("orders")));
        // Review 2026-12-07: also after a WITH list.
        const string with = "WITH w AS (SELECT id FROM customers) DELETE a FROM orders a JOIN w ON w.id = a.customer_id";
        Assert.Equal([(At(with, "a "), 1), (At(with, "orders a", 0, 7), 1), (At(with, "a.customer_id"), 1)], e.Finder.LocalOccurrences(with, At(with, "a "))!.OrderBy(x => x.Offset));
        // OPEN-ITEMS 2026-12-07: also a stored program's first statement (after BEGIN) and one after THEN.
        foreach (var body in new[]
                 {
                     "CREATE PROCEDURE p() BEGIN DELETE a FROM orders a JOIN customers c ON c.id = a.customer_id; END",
                     "CREATE PROCEDURE p() BEGIN IF 1 THEN DELETE a FROM orders a JOIN customers c ON c.id = a.customer_id; END IF; END",
                 })
        {
            Assert.Empty(Hits(e, body, e.Table("a")));
            Assert.Contains((At(body, "orders a"), RefConfidence.Exact), Hits(e, body, e.Table("orders")));
            Assert.Contains((At(body, "DELETE a", 0, 7), 1), e.Finder.LocalOccurrences(body, At(body, "orders a", 0, 7))!);
        }
    }

    [Theory, MemberData(nameof(Engines))]
    public void References_in_create_table_owns_only_its_column_list(Engine e)
    {
        const string sql = "CREATE TABLE payments (id INT, order_ref INT REFERENCES orders (id))";
        // Before (PostgreSQL, MySQL, Oracle): REFERENCES orders was no target, so (id) went to the created table and
        // orders had no hit; Oracle gave the created table's own id to orders.
        Assert.Equal([(At(sql, "(id", 1, 1), RefConfidence.Exact)], Hits(e, sql, e.Column("orders", "id")));
        Assert.Equal([(At(sql, "orders"), RefConfidence.Exact)], Hits(e, sql, e.Table("orders")));
        Assert.Equal(e.Column("orders", "id"), e.Finder.TargetAt(sql, At(sql, "(id", 1, 2), e.Ctx));
        const string alter = "ALTER TABLE payments ADD CONSTRAINT fk FOREIGN KEY (order_ref) REFERENCES orders (id)";
        Assert.Equal([(At(alter, "(id", 0, 1), RefConfidence.Exact)], Hits(e, alter, e.Column("orders", "id")));
    }

    [Fact]
    public void Postgres_with_recursive_sees_a_cte_defined_later_in_the_list()
    {
        var e = Postgres;
        const string sql = "WITH RECURSIVE a AS (SELECT id FROM customers), customers AS (SELECT id FROM orders) SELECT id FROM a";
        // PostgreSQL: under RECURSIVE a WITH query may name a later one. Before: FROM customers was the table.
        Assert.Empty(Hits(e, sql, e.Table("customers")));
        Assert.Equal([(At(sql, "customers"), 9), (At(sql, "customers AS", 0, 0), 9)], e.Finder.LocalOccurrences(sql, At(sql, "customers AS"))!.OrderBy(x => x.Offset));
        // Without RECURSIVE only an earlier one: the table.
        const string plain = "WITH a AS (SELECT id FROM customers), customers AS (SELECT id FROM orders) SELECT id FROM a";
        Assert.Equal([(At(plain, "customers"), RefConfidence.Exact)], Hits(e, plain, e.Table("customers")));
    }

    public static TheoryData<Engine, string> LaterCteIsTheTable => new()
    {
        // MySQL: "a CTE can refer only to CTEs defined earlier", RECURSIVE or not. Oracle: no forward reference either.
        // DuckDB: refuses it (measured on the bundled engine, A_recursive_list_s_later_cte_is_read_as_the_bundled_engines_read_it);
        // SQLite runs it, so there the later CTE is the CTE (OPEN-ITEMS 2026-12-07).
        { MySql, "WITH RECURSIVE a AS (SELECT id FROM customers), customers AS (SELECT id FROM orders) SELECT id FROM a" },
        { Oracle, "WITH a AS (SELECT id FROM customers), customers AS (SELECT id FROM orders) SELECT id FROM a" },
        { DuckDb, "WITH RECURSIVE a AS (SELECT id FROM customers), customers AS (SELECT id FROM orders) SELECT id FROM a" },
    };

    [Theory, MemberData(nameof(LaterCteIsTheTable))]
    public void Elsewhere_a_later_cte_name_stays_the_table(Engine e, string sql) =>
        Assert.Equal([(At(sql, "customers"), RefConfidence.Exact)], Hits(e, sql, e.Table("customers")));

    /// <summary>Engines with <c>INSERT INTO t (SELECT …)</c>.</summary>
    public static TheoryData<Engine> ParenthesizedInsertQuery => new() { Postgres, MySql, DuckDb };

    [Theory, MemberData(nameof(ParenthesizedInsertQuery))]
    public void A_parenthesized_query_after_the_insert_target_is_no_column_list(Engine e)
    {
        const string sql = "INSERT INTO orders (SELECT id FROM customers c WHERE c.name IN (SELECT name FROM customers))";
        // Review 2026-12-07: the query's names were read as orders' columns (exact: Rename would change customers' id).
        Assert.Empty(Hits(e, sql, e.Column("orders", "id")));
        Assert.Equal([(At(sql, "id"), RefConfidence.Exact)], Hits(e, sql, e.Column("customers", "id")));
        // Review 2026-12-07: also when the table is named like a function whose arguments take FROM (TRIM, EXTRACT …).
        const string trim = "INSERT INTO trim (SELECT id FROM customers)";
        Assert.Equal([(At(trim, "customers"), RefConfidence.Exact)], Hits(e, trim, e.Table("customers")));
    }

    /// <summary>Engines with a column alias list after a derived table's alias (Oracle and SQLite have none).</summary>
    public static TheoryData<Engine> ColumnAliasListEngines => new() { Postgres, MySql, DuckDb };

    [Theory, MemberData(nameof(ColumnAliasListEngines))]
    public void A_column_alias_list_declares_names_it_does_not_read(Engine e)
    {
        const string sql = "SELECT 1 FROM orders o JOIN (SELECT id, name FROM customers) x (cid, order_date) ON x.cid = o.id";
        // Before: order_date in the list was a possible reference to orders.order_date.
        Assert.Empty(Hits(e, sql, e.Column("orders", "order_date")));
        Assert.Null(e.Finder.TargetAt(sql, At(sql, "order_date", 0, 1), e.Ctx));
    }

    [Theory, MemberData(nameof(Engines))]
    public void A_cte_column_list_declares_names_it_does_not_read(Engine e)
    {
        const string sql = "WITH w (order_date) AS (SELECT name FROM customers) SELECT 1 FROM orders o, w";
        // Before: the list's order_date went to the column resolver: an exact hit for orders.order_date.
        Assert.Empty(Hits(e, sql, e.Column("orders", "order_date")));
        Assert.Equal([(At(sql, "name"), RefConfidence.Exact)], Hits(e, sql, e.Column("customers", "name")));
    }

    /// <summary>Engines with IS [NOT] DISTINCT FROM.</summary>
    public static TheoryData<Engine> DistinctFromEngines => new() { Postgres, Sqlite, DuckDb };

    [Theory, MemberData(nameof(DistinctFromEngines))]
    public void Is_distinct_from_does_not_end_a_derived_tables_select_list(Engine e)
    {
        const string sql = "SELECT order_date FROM orders o JOIN (SELECT id IS DISTINCT FROM 1 AS flag, name AS order_date FROM customers) d ON d.flag";
        // Before: the list ended at DISTINCT FROM, so d had no order_date and the outer one was exact.
        Assert.Equal([(At(sql, "order_date"), RefConfidence.Possible)], Hits(e, sql, e.Column("orders", "order_date")));
    }

    public static TheoryData<Engine, string> StringAliases => new()
    {
        { MySql, "name AS 'order_date'" },
        { MySql, "name AS \"order_date\"" },
        { MySql, "name 'order_date'" },
        { Sqlite, "name AS 'order_date'" },
        { Sqlite, "name 'order_date'" },
    };

    [Theory, MemberData(nameof(StringAliases))]
    public void A_string_alias_names_a_derived_tables_column(Engine e, string item)
    {
        var sql = $"SELECT order_date FROM orders o JOIN (SELECT id, {item} FROM customers) d ON d.id = o.customer_id";
        // Before: a string was no name, so d had no order_date and the outer one was exact.
        Assert.Equal([(At(sql, "order_date"), RefConfidence.Possible)], Hits(e, sql, e.Column("orders", "order_date")));
        // A string that is a value, not an alias, names no order_date (MySQL names a lone 'x' x; SQLite by the literal).
        const string value = "SELECT order_date FROM orders o JOIN (SELECT id, 'x' FROM customers) d ON d.id = o.customer_id";
        Assert.Equal([(At(value, "order_date"), RefConfidence.Exact)], Hits(e, value, e.Column("orders", "order_date")));
        // Review 2026-12-07: a string after LIKE (or another operator word) is its operand, not the item's name.
        foreach (var op in new[] { "name LIKE 'order_date'", "name BETWEEN 'a' AND 'order_date'", "CASE WHEN id > 0 THEN 'order_date' END" })
        {
            var operand = $"SELECT order_date FROM orders o JOIN (SELECT id, {op} FROM customers) d ON d.id = o.customer_id";
            Assert.Equal([(At(operand, "order_date"), RefConfidence.Exact)], Hits(e, operand, e.Column("orders", "order_date")));
        }
    }

    [Theory, MemberData(nameof(Engines))]
    public void A_set_operator_word_after_a_dot_is_a_column_name(Engine e)
    {
        const string sql = "SELECT x.id, x.union, x.minus FROM orders x";
        // Before: x.union split the statement into two operands, and x.id saw no x.
        Assert.Equal([(At(sql, "x.id", 0, 2), RefConfidence.Exact)], Hits(e, sql, e.Column("orders", "id")));
    }

    // OPEN-ITEMS 2026-12-07 (review round 3): FROM / JOIN / UPDATE after a dot is a column name, as the set-operator words are.
    // Not Oracle: FROM, INTO, UPDATE … are reserved there, also after a dot (ORA-01747).
    public static TheoryData<Engine> EnginesButOracle => new() { Postgres, MySql, Sqlite, DuckDb };

    [Theory, MemberData(nameof(EnginesButOracle))]
    public void A_clause_word_after_a_dot_is_a_column_name(Engine e)
    {
        foreach (var word in new[] { "from", "join", "update", "using", "into" })
        {
            var sql = $"SELECT o.{word}, order_date FROM orders o";
            // Before: o.from opened a FROM clause, so order_date read as a table and orders.order_date had no hit.
            Assert.Equal([(At(sql, "order_date"), RefConfidence.Exact)], Hits(e, sql, e.Column("orders", "order_date")));
        }
    }

    /// <summary>
    /// OPEN-ITEMS 2026-12-07: TablesThrough walked one recursion per nested derived table; it is iterative now. 3,000 nested
    /// levels are read on a thread with a 128 KiB stack (the recursion needs more, and an overflow ends the process).
    /// </summary>
    [Fact]
    public void Deeply_nested_derived_tables_are_read_without_a_deep_stack()
    {
        const int levels = 3_000;
        var sql = string.Concat(Enumerable.Repeat("SELECT * FROM (", levels)) + "SELECT order_date FROM orders" + string.Concat(Enumerable.Repeat(") d", levels));
        var toks = PgTokenizer.Tokenize(sql).Where(t => !t.IsTrivia).ToList();
        var scope = Querithm.Intelligence.PgSql.Structure.StatementScope.Read(toks, 0, toks.Count, Querithm.Intelligence.PgSql.Completion.PgCompletionRules.Postgres,
            i => toks[i].Text, StringComparer.Ordinal, StringComparer.Ordinal);
        var outer = scope.Items.Where(x => x.Kind == Querithm.Intelligence.PgSql.Structure.ScopeItemKind.Derived).MinBy(x => x.AliasIndex == -1 ? int.MaxValue : -x.AliasIndex)!;
        IReadOnlyList<Querithm.Intelligence.PgSql.Structure.ScopeItem>? tables = null;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { tables = scope.TablesThrough(outer); }
            catch (Exception ex) { failure = ex; }
        }, 128 * 1024);
        thread.Start();
        thread.Join();
        Assert.Null(failure);
        Assert.Equal("orders", Assert.Single(tables!).Name);
    }

    // Review of the iterative TablesThrough: after a CTE reference's body (elsewhere in the text) the range goes on right
    // after the reference, never into another CTE's body.
    [Theory, MemberData(nameof(Engines))]
    public void A_cte_read_through_another_cte_sees_only_its_own_tables(Engine e)
    {
        const string sql = "WITH a AS (SELECT id FROM customers), b AS (SELECT id FROM orders), c AS (SELECT id FROM a) SELECT c.id FROM c";
        Assert.Equal([(At(sql, "id", 1), RefConfidence.Exact)], Hits(e, sql, e.Column("orders", "id")));
    }

    // OPEN-ITEMS 2026-12-07: under #variable_conflict use_variable a bare name in ON CONFLICT … DO UPDATE's expression is
    // the variable; only the column list, the conflict target and the SET target are surely the column.
    [Fact]
    public void A_plpgsql_upsert_s_expression_names_are_only_possible()
    {
        const string sql = """
            CREATE FUNCTION f(order_date date) RETURNS void LANGUAGE plpgsql AS $$
            #variable_conflict use_variable
            BEGIN
              INSERT INTO orders (id, order_date) VALUES (1, order_date) ON CONFLICT (id) DO UPDATE SET order_date = coalesce(order_date, now());
            END $$
            """;
        var hits = Hits(Postgres, sql, Postgres.Column("orders", "order_date"));
        Assert.Contains((At(sql, "order_date", 1), RefConfidence.Exact), hits); // INSERT INTO orders (id, order_date)
        Assert.Contains((At(sql, "order_date = "), RefConfidence.Exact), hits); // SET order_date =
        Assert.Contains((At(sql, "coalesce(order_date", 0, "coalesce(".Length), RefConfidence.Possible), hits);
        Assert.DoesNotContain(hits, h => h.Offset == At(sql, "coalesce(order_date", 0, "coalesce(".Length) && h.Confidence == RefConfidence.Exact);
    }

    // OPEN-ITEMS 2026-12-07: a function's column definition list declares its names; its types are type references.
    [Fact]
    public void A_column_definition_list_s_types_are_types()
    {
        const string sql = "SELECT x.a FROM f() AS x (a app_money, b numeric(10, 2))";
        var money = new RefTarget(RefKind.Type, "public", "app_money");
        Assert.Equal([(At(sql, "app_money"), RefConfidence.Exact)], Hits(Postgres, sql, money));
        Assert.Equal(money, Postgres.Finder.TargetAt(sql, At(sql, "app_money", 0, 2), Postgres.Ctx));
        Assert.Null(Postgres.Finder.TargetAt(sql, At(sql, "a app_money"), Postgres.Ctx)); // the declared name
    }

    /// <summary>
    /// OPEN-ITEMS 2026-12-07: under WITH RECURSIVE a CTE may name one defined later in the list on some engines. The query
    /// runs on the bundled DuckDB and SQLite here, and each finder reads it as its engine does: where it runs, b in a's body
    /// is the CTE (no table hit); where the engine refuses it, b is a table.
    /// </summary>
    [Fact]
    public void A_recursive_list_s_later_cte_is_read_as_the_bundled_engines_read_it()
    {
        const string sql = "WITH RECURSIVE a AS (SELECT * FROM b), b AS (SELECT 1 AS x) SELECT * FROM a";
        static bool Runs(System.Data.Common.DbConnection c)
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            try { using var r = cmd.ExecuteReader(); while (r.Read()) { } return true; }
            catch (System.Data.Common.DbException) { return false; }
        }
        using var duck = new DuckDB.NET.Data.DuckDBConnection("Data Source=:memory:");
        using var lite = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        foreach (var (e, runs) in new[] { (DuckDb, Runs(duck)), (Sqlite, Runs(lite)) })
            Assert.True(runs == (Hits(e, sql, e.Table("b")).Count == 0), $"{e.Name}: the engine {(runs ? "runs" : "refuses")} the forward reference");
    }

    [Theory, MemberData(nameof(Engines))]
    public void A_cte_body_does_not_see_the_main_querys_from_items(Engine e)
    {
        const string sql = "WITH w AS (SELECT order_date FROM customers) SELECT 1 FROM orders o JOIN w ON 1 = 1";
        // Before: the body saw orders o (its level spans the whole statement): an exact hit for orders.order_date.
        Assert.Empty(Hits(e, sql, e.Column("orders", "order_date")));
        // A correlated WITH inside a subquery still sees the levels around it.
        const string inner = "SELECT 1 FROM orders o WHERE EXISTS (WITH w AS (SELECT c.id FROM customers c WHERE c.id = o.id) SELECT 1 FROM w)";
        Assert.Equal([(At(inner, "o.id", 0, 2), RefConfidence.Exact)], Hits(e, inner, e.Column("orders", "id")));
    }

    [Theory, MemberData(nameof(Engines))]
    public void An_item_after_a_joins_condition_is_a_source_too(Engine e)
    {
        // Review 2026-12-16: the comma after ON … / USING (…) was not read, so the table after it was no table.
        const string sql = "SELECT o.id, customer_id FROM customers c JOIN customers d ON d.id = c.id AND (d.id, 1) = (c.id, 1), orders o";
        Assert.Equal([At(sql, "orders o")], Hits(e, sql, e.Table("orders")).Select(h => h.Offset));
        Assert.Contains((At(sql, "o.id", 0, 2), RefConfidence.Exact), Hits(e, sql, e.Column("orders", "id")));
        const string two = "SELECT b.id FROM customers a JOIN customers c USING (id), orders b JOIN customers d ON d.id = b.id, orders z WHERE z.id = 1";
        Assert.Equal(2, Hits(e, two, e.Table("orders")).Count);
        Assert.Equal(3, Hits(e, two, e.Column("orders", "id")).Count(h => h.Confidence == RefConfidence.Exact));
    }

    [Fact]
    public void Sqlite_sees_a_later_cte_without_recursive()
    {
        // Measured: SQLite reads b as the CTE defined after it, with or without the keyword; DuckDB, Oracle and MySQL read the table.
        const string sql = "WITH a AS (SELECT id FROM orders), orders AS (SELECT id FROM customers) SELECT a.id FROM a";
        Assert.Empty(Hits(Sqlite, sql, Sqlite.Table("orders")));
        foreach (var e in new[] { Postgres, MySql, Oracle, DuckDb }) Assert.Single(Hits(e, sql, e.Table("orders")));
    }
}
