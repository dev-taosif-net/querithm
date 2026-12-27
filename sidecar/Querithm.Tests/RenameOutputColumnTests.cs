using Querithm.Contract.Providers;
using Querithm.Core.Refactor;
using Querithm.Intelligence.MySql;
using Querithm.Intelligence.Oracle;
using Querithm.Intelligence.TSql;

namespace Querithm.Tests;

/// <summary>
/// Review of completion Phase 2 slice 1b: a column rename creates a view again from its rewritten text (SQL Server, MySQL /
/// MariaDB, Oracle, DuckDB), and a select-list item that was the bare column would then name its output column by the new
/// name. <see cref="RefactorService.Rewrite"/> writes <c>new AS old</c> there, on each engine's own finder: the finder's hits,
/// then the rewrite, as the rename preview does. An item with an alias, an expression, or a column outside a select list
/// is renamed alone.
/// </summary>
public sealed class RenameOutputColumnTests
{
    static RefContext Ctx(string schema, string table, string[] columns, StringComparer names) => new()
    {
        DefaultSchema = schema,
        Columns = (s, t) => names.Equals(s, schema) && names.Equals(t, table) ? columns : null,
        SchemasOf = n => names.Equals(n, table) ? [schema] : [],
    };

    static string Renamed(IReferenceFinder f, string sql, RefTarget target, RefContext ctx, string newName, bool keep = true)
    {
        var hits = f.Find(sql, target, ctx).Hits;
        Assert.NotEmpty(hits);
        return RefactorService.Rewrite(f, sql, hits, newName, keep, out _);
    }

    // ---------------------------------------------------------------------------------------------- MySQL / MariaDB

    static readonly MySqlReferenceFinder My = new();
    static readonly RefContext MyCtx = Ctx("shop", "orders", ["id", "total", "note"], StringComparer.OrdinalIgnoreCase);
    static readonly RefTarget MyTotal = new(RefKind.Column, "shop", "orders", "total");

    [Theory]
    [InlineData("CREATE VIEW v AS SELECT id, total FROM orders", "CREATE VIEW v AS SELECT id, amount AS total FROM orders")]
    [InlineData("CREATE VIEW v AS SELECT o.total, o.id FROM orders o", "CREATE VIEW v AS SELECT o.amount AS total, o.id FROM orders o")]
    [InlineData("CREATE VIEW v AS SELECT DISTINCT `total` FROM orders", "CREATE VIEW v AS SELECT DISTINCT `amount` AS `total` FROM orders")]
    [InlineData("CREATE VIEW v AS SELECT SQL_NO_CACHE /*+ NO_ICP(orders) */ total FROM orders", "CREATE VIEW v AS SELECT SQL_NO_CACHE /*+ NO_ICP(orders) */ amount AS total FROM orders")]
    [InlineData("CREATE VIEW v AS SELECT id FROM orders UNION SELECT total FROM orders", "CREATE VIEW v AS SELECT id FROM orders UNION SELECT amount AS total FROM orders")]
    // MySQL keeps a view's text with an alias on every item: nothing to add.
    [InlineData("select `shop`.`orders`.`total` AS `total` from `shop`.`orders`", "select `shop`.`orders`.`amount` AS `total` from `shop`.`orders`")]
    // An alias, an expression, a call, GROUP BY / ORDER BY and WHERE: renamed alone.
    [InlineData("CREATE VIEW v AS SELECT total AS t, total t2, total + 1 AS x, max(total) AS m FROM orders WHERE total > 0 GROUP BY id, total ORDER BY id, total",
        "CREATE VIEW v AS SELECT amount AS t, amount t2, amount + 1 AS x, max(amount) AS m FROM orders WHERE amount > 0 GROUP BY id, amount ORDER BY id, amount")]
    public void Mysql_keeps_a_bare_items_output_name(string sql, string expected) => Assert.Equal(expected, Renamed(My, sql, MyTotal, MyCtx, "amount"));

    [Theory]
    // The rename follows a derived table's or a CTE's column into the query that reads it: only the view's own list gets AS.
    [InlineData("CREATE VIEW v AS SELECT d.total FROM (SELECT total FROM orders) d", "CREATE VIEW v AS SELECT d.amount AS total FROM (SELECT amount FROM orders) d")]
    [InlineData("CREATE VIEW v AS WITH c AS (SELECT total FROM orders) SELECT c.total FROM c", "CREATE VIEW v AS WITH c AS (SELECT amount FROM orders) SELECT c.amount AS total FROM c")]
    [InlineData("CREATE VIEW v AS SELECT id, (SELECT max(total) FROM orders) AS m FROM orders WHERE id IN (SELECT total FROM orders)",
        "CREATE VIEW v AS SELECT id, (SELECT max(amount) FROM orders) AS m FROM orders WHERE id IN (SELECT amount FROM orders)")]
    [InlineData("CREATE VIEW v (a, b) AS (SELECT id, total FROM orders) UNION ALL (SELECT id, total FROM orders)",
        "CREATE VIEW v (a, b) AS (SELECT id, amount AS total FROM orders) UNION ALL (SELECT id, amount AS total FROM orders)")]
    // A set operation's ORDER BY names output columns, and which keep their names would depend on every branch (a *, a
    // derived first branch): such a view gets no alias and is renamed throughout, as before (review of 2026-12-07, round 3).
    // The plain ORDER BY of one SELECT reads the table column and is renamed with the alias written.
    [InlineData("CREATE VIEW v AS SELECT total FROM orders UNION ALL SELECT total FROM orders ORDER BY total",
        "CREATE VIEW v AS SELECT amount FROM orders UNION ALL SELECT amount FROM orders ORDER BY amount")]
    [InlineData("CREATE VIEW v AS SELECT * FROM orders UNION ALL SELECT * FROM orders ORDER BY total",
        "CREATE VIEW v AS SELECT * FROM orders UNION ALL SELECT * FROM orders ORDER BY amount")]
    // MySQL's finder does not take the ORDER BY after a parenthesised union for the column: the aliases keep it valid.
    [InlineData("CREATE VIEW v AS (SELECT total FROM orders UNION ALL SELECT total FROM orders) ORDER BY total",
        "CREATE VIEW v AS (SELECT amount AS total FROM orders UNION ALL SELECT amount AS total FROM orders) ORDER BY total")]
    [InlineData("CREATE VIEW v AS SELECT total FROM orders ORDER BY total", "CREATE VIEW v AS SELECT amount AS total FROM orders ORDER BY amount")]
    public void Mysql_only_the_views_own_select_list_gets_an_alias(string sql, string expected) => Assert.Equal(expected, Renamed(My, sql, MyTotal, MyCtx, "amount"));

    // OPEN-ITEMS 2026-12-07: MySQL stores a view with an alias on every item, so a union's ORDER BY names that alias, an
    // output column the rename leaves as it is: the ORDER BY stays as written (it named no output column as `amount`).
    [Theory]
    [InlineData("select `t`.`total` AS `total` from `shop`.`orders` `t` union select `t`.`total` AS `total` from `shop`.`orders` `t` order by `total`",
        "select `t`.`amount` AS `total` from `shop`.`orders` `t` union select `t`.`amount` AS `total` from `shop`.`orders` `t` order by `total`")]
    [InlineData("select `t`.`id` AS `id`,`t`.`total` AS `total` from `shop`.`orders` `t` union all select `t`.`id` AS `id`,`t`.`total` AS `total` from `shop`.`orders` `t` order by `total` desc limit 5",
        "select `t`.`id` AS `id`,`t`.`amount` AS `total` from `shop`.`orders` `t` union all select `t`.`id` AS `id`,`t`.`amount` AS `total` from `shop`.`orders` `t` order by `total` desc limit 5")]
    // A call in the set operation's ORDER BY is told apart too: no alias, renamed throughout, as for a bare column.
    [InlineData("CREATE VIEW v AS SELECT total FROM orders UNION ALL SELECT total FROM orders ORDER BY lower(total)",
        "CREATE VIEW v AS SELECT amount FROM orders UNION ALL SELECT amount FROM orders ORDER BY lower(amount)")]
    public void Mysql_a_union_view_ordered_by_its_own_alias_keeps_the_order(string sql, string expected) => Assert.Equal(expected, Renamed(My, sql, MyTotal, MyCtx, "amount"));

    /// <summary>OPEN-ITEMS 2026-12-07: what the rename's review lines read (only select-list items, the first branch, a column list).</summary>
    [Theory]
    [InlineData("CREATE VIEW v AS SELECT id, total FROM orders WHERE total > 0 GROUP BY total", "total", "total", false)]
    [InlineData("CREATE VIEW v (a, b) AS SELECT id, total FROM orders", "total", "total", true)]
    [InlineData("CREATE VIEW v AS SELECT id FROM orders UNION SELECT total FROM orders", "total", "", false)]
    [InlineData("CREATE VIEW v AS SELECT * FROM (SELECT total FROM orders) d", "total", "", false)]
    [InlineData("CREATE VIEW v AS SELECT total + 1 AS x, total AS y FROM orders WHERE total > 0", "", "", false)]
    // A query used as a value names no output column (OPEN-ITEMS 2026-12-15).
    [InlineData("CREATE VIEW v AS SELECT id, (SELECT total FROM orders LIMIT 1) AS m FROM orders WHERE id IN (SELECT total FROM orders) AND EXISTS (SELECT total FROM orders)", "", "", false)]
    [InlineData("CREATE VIEW v AS SELECT (SELECT total FROM orders LIMIT 1) AS m, 1 + (SELECT total FROM orders LIMIT 1) AS n FROM orders WHERE id = (SELECT total FROM (SELECT total FROM orders) d LIMIT 1)", "", "", false)]
    [InlineData("CREATE VIEW v AS SELECT * FROM (SELECT total, id FROM orders WHERE id > (SELECT total FROM orders LIMIT 1)) d", "total", "", false)]
    [InlineData("CREATE VIEW v AS SELECT * FROM orders o JOIN (SELECT total FROM orders) d", "total", "", false)]
    public void Mysql_select_list_facts(string sql, string items, string naming, bool columnList)
    {
        var hits = My.Find(sql, MyTotal, MyCtx).Hits.Select(h => h.Offset).ToHashSet();
        var facts = My.SelectList(sql, hits)!;
        Assert.Equal(items.Length == 0 ? 0 : 1, facts.Items.Count);
        Assert.Equal(naming.Length == 0 ? 0 : 1, facts.Naming.Count);
        Assert.Equal(columnList, facts.ColumnList);
    }

    [Theory]
    [InlineData("CREATE VIEW dbo.v AS SELECT Id, Total FROM dbo.Orders WHERE Total > 0", 1, 1, false)]
    [InlineData("CREATE VIEW dbo.v (a, b) AS SELECT Id, Total FROM dbo.Orders", 1, 1, true)]
    [InlineData("CREATE VIEW dbo.v AS SELECT Id FROM dbo.Orders UNION SELECT Total FROM dbo.Orders", 1, 0, false)]
    [InlineData("CREATE VIEW dbo.v AS SELECT * FROM (SELECT Total FROM dbo.Orders) d", 1, 0, false)]
    [InlineData("CREATE VIEW dbo.v AS SELECT Total + 1 AS x, y = Total FROM dbo.Orders", 0, 0, false)]
    [InlineData("CREATE VIEW dbo.v AS SELECT Id, (SELECT TOP 1 Total FROM dbo.Orders) AS m FROM dbo.Orders WHERE Id IN (SELECT Total FROM dbo.Orders) AND EXISTS (SELECT Total FROM dbo.Orders) OR Id > ALL (SELECT Total FROM dbo.Orders)", 0, 0, false)]
    [InlineData("CREATE VIEW dbo.v AS SELECT * FROM (SELECT Total, Id FROM dbo.Orders WHERE Id > (SELECT TOP 1 Total FROM dbo.Orders)) d", 1, 0, false)]
    [InlineData("CREATE VIEW dbo.v AS WITH c AS (SELECT Total FROM dbo.Orders) SELECT * FROM c", 1, 0, false)]
    public void Sql_server_select_list_facts(string sql, int items, int naming, bool columnList)
    {
        var hits = Ts.Find(sql, TsTotal, TsCtx).Hits.Select(h => h.Offset).ToHashSet();
        var facts = Ts.SelectList(sql, hits)!;
        Assert.Equal(items, facts.Items.Count);
        Assert.Equal(naming, facts.Naming.Count);
        Assert.Equal(columnList, facts.ColumnList);
    }

    [Fact]
    public void Sql_server_a_set_operations_order_by_inside_a_call_is_told_apart()
    {
        const string sql = "CREATE VIEW dbo.v AS SELECT o.Total FROM dbo.Orders o UNION SELECT o.Total FROM dbo.Orders o ORDER BY lower(o.Total) OFFSET 0 ROWS";
        var at = sql.LastIndexOf("Total", StringComparison.Ordinal);
        Assert.Contains(at, Ts.SetOperationOrderItems(sql, new HashSet<int> { at, sql.IndexOf("Total", StringComparison.Ordinal) }));
    }

    [Fact]
    public void Without_keep_output_names_nothing_is_added()
    {
        // A routine, a tab: the rename preview asks for aliases only in a view it creates again.
        Assert.Equal("CREATE VIEW v AS SELECT id, amount FROM orders", Renamed(My, "CREATE VIEW v AS SELECT id, total FROM orders", MyTotal, MyCtx, "amount", keep: false));
    }

    // ---------------------------------------------------------------------------------------------- Oracle

    static readonly OracleReferenceFinder Ora = new();
    static readonly RefContext OraCtx = Ctx("APP", "ORDERS", ["ID", "TOTAL"], StringComparer.Ordinal);
    static readonly RefTarget OraTotal = new(RefKind.Column, "APP", "ORDERS", "TOTAL");

    [Theory]
    [InlineData("CREATE OR REPLACE VIEW v AS SELECT id, total FROM orders", "CREATE OR REPLACE VIEW v AS SELECT id, AMOUNT AS total FROM orders")]
    [InlineData("CREATE OR REPLACE VIEW v AS SELECT /*+ FIRST_ROWS(1) */ UNIQUE o.\"TOTAL\" FROM orders o", "CREATE OR REPLACE VIEW v AS SELECT /*+ FIRST_ROWS(1) */ UNIQUE o.\"AMOUNT\" AS \"TOTAL\" FROM orders o")]
    [InlineData("CREATE OR REPLACE VIEW v AS SELECT id FROM orders MINUS SELECT total FROM orders", "CREATE OR REPLACE VIEW v AS SELECT id FROM orders MINUS SELECT AMOUNT AS total FROM orders")]
    [InlineData("CREATE OR REPLACE FORCE VIEW \"APP\".\"V\" (\"ID\", \"T\") AS SELECT o.id, o.total FROM orders o", "CREATE OR REPLACE FORCE VIEW \"APP\".\"V\" (\"ID\", \"T\") AS SELECT o.id, o.AMOUNT AS total FROM orders o")]
    // An alias (with or without AS), an expression, NVL(…), ORDER BY: renamed alone.
    [InlineData("CREATE OR REPLACE VIEW v AS SELECT total t, nvl(total, 0) AS n, total * 2 AS d FROM orders ORDER BY id, total",
        "CREATE OR REPLACE VIEW v AS SELECT AMOUNT t, nvl(AMOUNT, 0) AS n, AMOUNT * 2 AS d FROM orders ORDER BY id, AMOUNT")]
    [InlineData("CREATE OR REPLACE VIEW v AS SELECT total FROM orders UNION ALL SELECT total FROM orders ORDER BY total",
        "CREATE OR REPLACE VIEW v AS SELECT AMOUNT FROM orders UNION ALL SELECT AMOUNT FROM orders ORDER BY AMOUNT")]
    public void Oracle_keeps_a_bare_items_output_name(string sql, string expected) => Assert.Equal(expected, Renamed(Ora, sql, OraTotal, OraCtx, "AMOUNT"));

    // ---------------------------------------------------------------------------------------------- DuckDB

    static readonly IReferenceFinder Duck = Querithm.Intelligence.DuckDb.DuckDbLanguageService.References;
    static readonly RefContext DuckCtx = Ctx("main", "orders", ["id", "total"], StringComparer.OrdinalIgnoreCase);
    static readonly RefTarget DuckTotal = new(RefKind.Column, "main", "orders", "total");

    [Theory]
    [InlineData("CREATE VIEW v AS SELECT id, total FROM orders", "CREATE VIEW v AS SELECT id, amount AS total FROM orders")]
    [InlineData("CREATE VIEW v AS SELECT DISTINCT ON (id) \"Total\" FROM orders", "CREATE VIEW v AS SELECT DISTINCT ON (id) \"amount\" AS \"Total\" FROM orders")]
    // An alias, a cast, a prefix alias (t: total), a list's item: renamed alone.
    [InlineData("CREATE VIEW v AS SELECT total AS a, total::INT AS b, c: total, [total, id] AS l FROM orders",
        "CREATE VIEW v AS SELECT amount AS a, amount::INT AS b, c: amount, [amount, id] AS l FROM orders")]
    [InlineData("CREATE VIEW v AS (SELECT total FROM orders) UNION ALL (SELECT total FROM orders) ORDER BY total",
        "CREATE VIEW v AS (SELECT amount AS total FROM orders) UNION ALL (SELECT amount AS total FROM orders) ORDER BY total")]
    // UNION BY NAME matches branches by name: an alias on one branch only would split the column, so none is written.
    [InlineData("CREATE VIEW v AS SELECT total FROM orders UNION BY NAME (SELECT total FROM orders WHERE id > 1)",
        "CREATE VIEW v AS SELECT amount FROM orders UNION BY NAME (SELECT amount FROM orders WHERE id > 1)")]
    public void Duckdb_keeps_a_bare_items_output_name(string sql, string expected) => Assert.Equal(expected, Renamed(Duck, sql, DuckTotal, DuckCtx, "amount"));

    [Fact]
    public void Duckdb_a_derived_tables_item_gets_no_alias()
    {
        const string sql = "CREATE VIEW v AS SELECT d.total FROM (SELECT total FROM orders) d";
        Assert.Equal("CREATE VIEW v AS SELECT d.amount AS total FROM (SELECT amount FROM orders) d", Renamed(Duck, sql, DuckTotal, DuckCtx, "amount"));
    }

    [Theory]
    [InlineData("CREATE VIEW v AS SELECT a FROM t UNION ALL SELECT a FROM t ORDER BY a", true)]
    [InlineData("CREATE VIEW v AS (SELECT a FROM t UNION ALL SELECT a FROM t) ORDER BY a", true)]
    [InlineData("CREATE VIEW v AS (SELECT a FROM t) UNION ALL (SELECT a FROM t) ORDER BY a", true)]
    [InlineData("CREATE VIEW v AS SELECT a FROM t ORDER BY a", false)]
    [InlineData("CREATE VIEW v AS SELECT a FROM (SELECT a FROM t UNION SELECT a FROM t) d ORDER BY a", false)]
    [InlineData("CREATE VIEW v AS SELECT a FROM t WHERE a IN (SELECT a FROM t UNION SELECT a FROM t ORDER BY a)", false)]
    public void A_set_operations_order_by_is_told_apart_on_tokens(string sql, bool expected)
    {
        // Review of 2026-12-07 (round 3): where it is one, the view gets no alias (its ORDER BY names output columns).
        var toks = Querithm.Intelligence.DuckDb.DuckDbTokenizer.Tokenize(sql).Where(t => !t.IsTrivia).ToList();
        var last = sql.LastIndexOf(" a", StringComparison.Ordinal) + 1;
        var found = Querithm.Intelligence.PgSql.Structure.SelectItems.SetOperationOrderItems(toks, new HashSet<int> { last });
        Assert.Equal(expected, found.Contains(last));
    }

    // ---------------------------------------------------------------------------------------------- SQL Server

    static readonly TSqlReferenceFinder Ts = new();
    static readonly RefContext TsCtx = Ctx("dbo", "Orders", ["Id", "Total"], StringComparer.OrdinalIgnoreCase);
    static readonly RefTarget TsTotal = new(RefKind.Column, "dbo", "Orders", "Total");

    [Theory]
    [InlineData("CREATE VIEW dbo.v AS SELECT TOP 10 Id, [Total] FROM dbo.Orders", "CREATE VIEW dbo.v AS SELECT TOP 10 Id, [Amount] AS [Total] FROM dbo.Orders")]
    [InlineData("CREATE VIEW dbo.v AS SELECT o.Total FROM dbo.Orders o", "CREATE VIEW dbo.v AS SELECT o.Amount AS Total FROM dbo.Orders o")]
    [InlineData("CREATE VIEW dbo.v AS SELECT Total FROM dbo.Orders UNION SELECT Total FROM dbo.Orders", "CREATE VIEW dbo.v AS SELECT Amount AS Total FROM dbo.Orders UNION SELECT Amount AS Total FROM dbo.Orders")]
    // t = col and col AS t name the output already; an expression is renamed alone.
    [InlineData("CREATE VIEW dbo.v AS SELECT t = Total, Total AS u, Total + 1 AS x FROM dbo.Orders", "CREATE VIEW dbo.v AS SELECT t = Amount, Amount AS u, Amount + 1 AS x FROM dbo.Orders")]
    [InlineData("CREATE VIEW dbo.v AS SELECT o.Total FROM dbo.Orders o UNION SELECT o.Total FROM dbo.Orders o ORDER BY o.Total OFFSET 0 ROWS",
        "CREATE VIEW dbo.v AS SELECT o.Amount FROM dbo.Orders o UNION SELECT o.Amount FROM dbo.Orders o ORDER BY o.Amount OFFSET 0 ROWS")]
    public void Sql_server_keeps_a_bare_items_output_name(string sql, string expected) => Assert.Equal(expected, Renamed(Ts, sql, TsTotal, TsCtx, "Amount"));

    // OPEN-ITEMS 2026-12-07: the rename follows a derived table's column into the query that reads it (the recreated view
    // failed with an unknown d.Total); a derived table that names its columns, or an aliased inner item, keeps the name.
    [Theory]
    [InlineData("CREATE VIEW dbo.v AS SELECT d.Total FROM (SELECT Total FROM dbo.Orders) d", "CREATE VIEW dbo.v AS SELECT d.Amount AS Total FROM (SELECT Amount FROM dbo.Orders) d")]
    [InlineData("CREATE VIEW dbo.v AS SELECT Total FROM (SELECT o.Total FROM dbo.Orders o) AS d", "CREATE VIEW dbo.v AS SELECT Amount AS Total FROM (SELECT o.Amount FROM dbo.Orders o) AS d")]
    [InlineData("CREATE VIEW dbo.v AS SELECT d.Total FROM (SELECT e.Total FROM (SELECT Total FROM dbo.Orders) e) d",
        "CREATE VIEW dbo.v AS SELECT d.Amount AS Total FROM (SELECT e.Amount FROM (SELECT Amount FROM dbo.Orders) e) d")]
    [InlineData("CREATE VIEW dbo.v AS SELECT d.Total, d.Id FROM (SELECT Total, Id FROM dbo.Orders UNION ALL SELECT Total, Id FROM dbo.Orders) d",
        "CREATE VIEW dbo.v AS SELECT d.Amount AS Total, d.Id FROM (SELECT Amount, Id FROM dbo.Orders UNION ALL SELECT Amount, Id FROM dbo.Orders) d")]
    [InlineData("CREATE VIEW dbo.v AS SELECT d.Total FROM (SELECT Total AS Total FROM dbo.Orders) d", "CREATE VIEW dbo.v AS SELECT d.Total FROM (SELECT Amount AS Total FROM dbo.Orders) d")]
    [InlineData("CREATE VIEW dbo.v AS SELECT d.Total FROM (SELECT Id FROM dbo.Orders) d (Total)", "CREATE VIEW dbo.v AS SELECT d.Total FROM (SELECT Id FROM dbo.Orders) d (Total)")]
    public void Sql_server_follows_a_derived_tables_column(string sql, string expected)
    {
        var hits = Ts.Find(sql, TsTotal, TsCtx).Hits;
        Assert.Equal(expected, RefactorService.Rewrite(Ts, sql, hits, "Amount", true, out _));
    }
}
