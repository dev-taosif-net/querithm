using Querithm.Contract;

namespace Querithm.Tests;

/// <summary>
/// lang.check, what the second review (2026-12-16) found: wrong marks on statements the engines ran, and quick fixes that ran and gave
/// other rows or values than the query meant. Each text was run on its engines.
/// </summary>
public sealed class LiveCheckSecondReviewTests
{
    static Diagnostic[] Check(string engine, string sql)
    {
        var s = LiveCheckRuleTests.Schema(engine);
        string N(string n) => engine == "oracle" ? n.ToUpperInvariant() : n;
        // A table of settings: its column "value" is a package's function name as well.
        s = s with { Objects = [.. s.Objects, new SnapObject { Id = 9, Schema = s.Objects[0].Schema, Name = N("params"), Kind = ObjectKind.Table,
            Columns = [new SnapColumn { Name = N("name"), Type = "int", Pk = true, Ordinal = 1 }, new SnapColumn { Name = N("value"), Type = "int", Ordinal = 2 }] }] };
        return LiveCheckTests.Check(engine, sql, s, loginSchema: engine == "oracle" ? "SHOP" : null).Diagnostics;
    }

    static string Apply(string text, QuickFix fix)
    {
        foreach (var e in fix.Edits.OrderByDescending(e => e.Offset)) text = text[..e.Offset] + e.Text + text[(e.Offset + e.Length)..];
        return text;
    }

    public static TheoryData<string, string> Fine()
    {
        var data = new TheoryData<string, string>();
        foreach (var (engines, sql) in new (string, string)[]
        {
            // A. A package's function beside a table that has a column of that name.
            ("oracle", "SELECT name, DBMS_RANDOM.VALUE FROM params"),
            ("oracle", "SELECT p.name FROM params p WHERE p.value > my_pkg.value"),
            ("oracle", "UPDATE params SET value = DBMS_RANDOM.VALUE WHERE name = 'x'"),
            ("oracle", "INSERT INTO params (name, value) SELECT p.name, DBMS_RANDOM.VALUE FROM params p"),
            ("oracle", "MERGE INTO params p USING (SELECT 1 n FROM dual) s ON (p.name = s.n) WHEN NOT MATCHED THEN INSERT (name, value) VALUES (s.n, DBMS_RANDOM.VALUE)"),
            // B. An aggregate with parameters, whether the reader knows it or not.
            ("clickhouse", "SELECT status, uniqUpTo(5)(customer_id) AS q FROM orders GROUP BY status"),
            ("clickhouse", "SELECT quantilesTDigest(0.5, 0.9)(total)[1] AS p50, count() FROM orders"),
            ("clickhouse", "SELECT status, lttb(10)(id, total), count() FROM orders GROUP BY status HAVING someNew(1)(total) > 1"),
            // C. sql_mode as a system variable, beside SET NAMES, and in a hint.
            ("mysql tidb", "SET @@sql_mode = '';\nSELECT status, total, COUNT(*) FROM orders GROUP BY status;"),
            ("mysql tidb", "SET @@SESSION.sql_mode = (SELECT REPLACE(@@sql_mode, 'ONLY_FULL_GROUP_BY', ''));\nSELECT status, total, COUNT(*) FROM orders GROUP BY status;"),
            ("mysql tidb", "SET NAMES utf8mb4, @@sql_mode := '';\nSELECT status, total, COUNT(*) FROM orders GROUP BY status;"),
            ("mysql tidb", "SET @old = @@sql_mode, @@session.`sql_mode` = '';\nSELECT status, total, COUNT(*) FROM orders GROUP BY status;"),
            ("mysql tidb", "SELECT /*+ SET_VAR(sql_mode = '') */ status, total, COUNT(*) FROM orders GROUP BY status"),
            ("mysql tidb", "SELECT /*+ MAX_EXECUTION_TIME(9) set_var( SQL_MODE='') */ status, total, COUNT(*) FROM orders GROUP BY status"),
            // D. GROUP BY 1 of a column whose name is an output's alias too.
            ("duckdb", "SELECT total AS g0, sum(a.total + id) AS total FROM orders a GROUP BY 1 HAVING a.total IS NOT NULL"),
            ("duckdb clickhouse", "SELECT total AS g0, sum(id) AS total FROM orders a GROUP BY g0"),
            // Third review (2026-12-17). What follows a table's star names that table's columns.
            ("duckdb", "SELECT c.*, o.* EXCLUDE (customer_id, id) FROM customers c LEFT JOIN orders o ON o.customer_id = c.id"),
            ("duckdb", "SELECT c.*, o.* RENAME (id AS order_id) FROM customers c JOIN orders o ON o.customer_id = c.id"),
            ("duckdb", "SELECT c.*, o.* EXCLUDE (customer_id) RENAME (id AS order_id), o.total FROM customers c JOIN orders o ON o.customer_id = c.id"),
            ("duckdb", "SELECT COLUMNS(c.* EXCLUDE (id)), o.id FROM customers c JOIN orders o ON o.customer_id = c.id"),
            ("duckdb", "SELECT * EXCLUDE (id) FROM customers c JOIN orders o ON o.customer_id = c.id"),
            ("duckdb", "SELECT o.* EXCLUDE id, c.id FROM customers c JOIN orders o ON o.customer_id = c.id"),
            ("clickhouse", "SELECT c.*, o.* EXCEPT (id) FROM customers c JOIN orders o ON o.customer_id = c.id"),
            // MariaDB's sequence engine makes these tables up.
            ("mysql", "SELECT seq FROM seq_1_to_10"),
            ("mysql", "SELECT s.seq, o.id FROM seq_0_to_30_step_5 s LEFT JOIN orders o ON o.id = s.seq"),
            ("duckdb", "SELECT * EXCLUDE (id) REPLACE (c.name AS name) RENAME (total AS t) FROM customers c JOIN orders o ON o.customer_id = c.id"),
            // An aggregate known by WITHIN GROUP alone.
            ("pg cockroachdb oracle", "SELECT RANK(5) WITHIN GROUP (ORDER BY total) FROM orders"),
            ("pg cockroachdb oracle", "SELECT status, DENSE_RANK(5) WITHIN GROUP (ORDER BY total DESC) FROM orders GROUP BY status"),
            // A string with Unicode escapes.
            ("pg", "SELECT * FROM U&\"customers\""),
            ("pg", "SELECT U&\"n\\0061me\" FROM customers"),
            ("pg", "SELECT U&'d\\0061t' AS x, u&'\\' AS y FROM customers"),
        })
            foreach (var engine in engines.Split(' ')) data.Add(engine, sql);
        return data;
    }

    [Theory]
    [MemberData(nameof(Fine))]
    public void What_the_engine_runs_is_not_marked(string engine, string sql) => Assert.Empty(Check(engine, sql).Select(d => $"{d.Code}: {d.Message}"));

    public static TheoryData<string, string, string, string?> Marked()
    {
        const string strict = "pg cockroachdb mssql mysql tidb oracle duckdb clickhouse";
        var data = new TheoryData<string, string, string, string?>();
        // engines, text, the code of the first mark, the texts its fixes make, joined by " / " (null: none is offered)
        foreach (var (engines, sql, code, after) in new (string, string, string, string?)[]
        {
            // Third review: still marked beside a star's list, and a name that only looks like a sequence table.
            ("duckdb", "SELECT c.*, o.* EXCLUDE (total), id FROM customers c JOIN orders o ON o.customer_id = c.id", CheckCodes.AmbiguousColumn,
                "SELECT c.*, o.* EXCLUDE (total), c.id FROM customers c JOIN orders o ON o.customer_id = c.id / SELECT c.*, o.* EXCLUDE (total), o.id FROM customers c JOIN orders o ON o.customer_id = c.id"),
            ("mysql", "SELECT id FROM seq_1_to_ten", CheckCodes.UnknownTable, null),
            // A. Still marked where the alias is a slip of one that has the column.
            ("oracle", "SELECT pa.value FROM params par", CheckCodes.UnknownAlias, "SELECT par.value FROM params par"),
            ("oracle", "SELECT x.value FROM params p", CheckCodes.UnknownAlias, "SELECT p.value FROM params p"),
            // C. The variable read, not set, changes nothing.
            ("mysql tidb", "SET @old = @@sql_mode;\nSELECT status, total, COUNT(*) FROM orders GROUP BY status;", CheckCodes.NotGrouped, "SET @old = @@sql_mode;\nSELECT status, total, COUNT(*) FROM orders GROUP BY status, total;"),
            ("mysql tidb", "SELECT /*+ SET_VAR(sort_buffer_size = 1) */ status, total, COUNT(*) FROM orders GROUP BY status", CheckCodes.NotGrouped, "SELECT /*+ SET_VAR(sort_buffer_size = 1) */ status, total, COUNT(*) FROM orders GROUP BY status, total"),
            // E. What is selected is grouped: by the column alone there would be more groups than the list shows.
            (strict, "SELECT abs(status) AS l, count(*) FROM orders", CheckCodes.NotGrouped, "SELECT abs(status) AS l, count(*) FROM orders GROUP BY abs(status)"),
            (strict, "SELECT total, abs(status) + 1, count(*) FROM orders GROUP BY total", CheckCodes.NotGrouped, "SELECT total, abs(status) + 1, count(*) FROM orders GROUP BY total, abs(status) + 1"),
            (strict, "SELECT CASE WHEN total > 5 THEN 1 ELSE 0 END AS big, count(*) FROM orders", CheckCodes.NotGrouped, "SELECT CASE WHEN total > 5 THEN 1 ELSE 0 END AS big, count(*) FROM orders GROUP BY CASE WHEN total > 5 THEN 1 ELSE 0 END"),
            (strict, "SELECT status, abs(total) AS t, count(*) FROM orders", CheckCodes.NotGrouped, "SELECT status, abs(total) AS t, count(*) FROM orders GROUP BY status, abs(total)"),
            // Beside an aggregate in one item only the column can be grouped.
            (strict, "SELECT status + count(*) FROM orders", CheckCodes.NotGrouped, "SELECT status + count(*) FROM orders GROUP BY status"),
            // Sorting or filtering groups by a column that is not in them: more groups, or an aggregate of it? Not for a fix to say.
            (strict, "SELECT status, count(*) FROM orders GROUP BY status ORDER BY total", CheckCodes.NotGrouped, null),
            (strict, "SELECT status, count(*) FROM orders GROUP BY status HAVING total > 1", CheckCodes.NotGrouped, null),
            // Several tables have the column: each fix says which table it takes, and where rows are changed none is offered.
            ("pg cockroachdb mssql mysql tidb sqlite duckdb clickhouse", "SELECT zz.id FROM orders o JOIN customers cus ON cus.id = o.customer_id", CheckCodes.UnknownAlias,
                "SELECT o.id FROM orders o JOIN customers cus ON cus.id = o.customer_id / SELECT cus.id FROM orders o JOIN customers cus ON cus.id = o.customer_id"),
            // c is what cus begins with, and no slip of o.
            ("pg cockroachdb mssql mysql tidb sqlite duckdb clickhouse", "SELECT c.id FROM orders o JOIN customers cus ON cus.id = o.customer_id", CheckCodes.UnknownAlias,
                "SELECT cus.id FROM orders o JOIN customers cus ON cus.id = o.customer_id / SELECT o.id FROM orders o JOIN customers cus ON cus.id = o.customer_id"),
            ("mysql tidb mssql", "DELETE o FROM orders o JOIN customers cus ON cus.id = o.customer_id WHERE c.id = 5", CheckCodes.UnknownAlias, null),
            ("mysql tidb mssql", "DELETE o FROM orders o JOIN customers cus ON cus.id = o.customer_id WHERE c.name = 5", CheckCodes.UnknownAlias, "DELETE o FROM orders o JOIN customers cus ON cus.id = o.customer_id WHERE cus.name = 5"),
            // A column that a join would bring in beside an aggregate would not be grouped: the mark alone.
            (strict, "SELECT status, sum(total), customers.name FROM orders GROUP BY status", CheckCodes.UnknownAlias, null),
            // The table exists and has the column: it is the one that is meant, and no other table's id is offered for its.
            ("pg cockroachdb mssql mysql tidb sqlite duckdb clickhouse oracle", "SELECT orders.id FROM customers c", CheckCodes.MissingJoin, null),
            ("pg cockroachdb mssql mysql tidb sqlite duckdb clickhouse oracle", "SELECT c.name FROM customers c WHERE orders.id = 5", CheckCodes.MissingJoin, null),
            // More silent than needed before: a call of one's own function says nothing of the same statement's table.
            (strict, "INSERT INTO customers (id, name) SELECT o.id, o.status FROM orders o WHERE NOT EXISTS (SELECT 1 FROM customers c WHERE cq.id = o.id)", CheckCodes.UnknownAlias, "*"),
        })
            foreach (var engine in engines.Split(' ')) data.Add(engine, sql, code, after);
        return data;
    }

    [Theory]
    [MemberData(nameof(Marked))]
    public void What_is_wrong_is_marked_and_a_fix_keeps_what_the_query_means(string engine, string sql, string code, string? after)
    {
        var found = Check(engine, sql);
        var d = found.OrderBy(d => d.Line).ThenBy(d => d.Column).FirstOrDefault();
        Assert.Equal(code, d?.Code);
        if (after == "*") return;
        Assert.Equal(after ?? "", string.Join(" / ", (d!.Fixes ?? []).Select(f => Apply(sql, f)).Distinct()).Replace("\"", "").Replace("`", ""), ignoreCase: engine == "oracle");
        // What a fix writes, its title says: the expression, or the alias with its table.
        foreach (var f in d.Fixes ?? []) Assert.All(f.Edits.Where(e => e.Text.Length > 0), e => Assert.Contains(e.Text.Split("GROUP BY ")[^1].TrimStart(',', ' '), f.Title.Replace(" and ", ", ")));
    }

    [Theory]
    [InlineData("pg")]
    [InlineData("cockroachdb")]
    public void An_alias_after_with_ordinality_is_not_marked_while_it_is_typed(string engine)
    {
        const string typed = "SELECT t.ord FROM orders o, unnest(o.tags) WITH ORDINALITY AS";
        Assert.All(LiveCheckTests.Check(engine, typed, LiveCheckRuleTests.Schema(engine), offset: typed.Length).Diagnostics, d => Assert.True(d.AtCursor, d.Message));
    }

    [Fact]
    public void A_long_expression_is_one_line_of_the_menu_and_goes_in_whole()
    {
        const string sql = "SELECT CASE WHEN total > 100\n    THEN 'a rather long text that goes on'\n    ELSE 'another one' END AS band,\n  count(*)\nFROM orders";
        var fix = Assert.Single(Assert.Single(Check("pg", sql)).Fixes!);
        Assert.DoesNotContain('\n', fix.Title);
        Assert.True(fix.Title.Length < 90, fix.Title);
        Assert.EndsWith("\nGROUP BY CASE WHEN total > 100\n    THEN 'a rather long text that goes on'\n    ELSE 'another one' END", Apply(sql, fix));
    }

    /// <summary>A routine called in the same SELECT cannot have made the table that SELECT reads.</summary>
    [Theory]
    [InlineData("pg")]
    [InlineData("cockroachdb")]
    public void A_missing_table_is_marked_where_the_same_statement_calls_a_routine(string engine)
    {
        var s = LiveCheckRuleTests.Schema(engine);
        s = s with { Objects = [.. s.Objects, new SnapObject { Id = 10, Schema = "public", Name = "mk", Kind = ObjectKind.Func }] };
        var r = LiveCheckTests.Check(engine, "SELECT mk(id) FROM ordres;\nSELECT id FROM made;", s);
        Assert.Equal((1, CheckCodes.UnknownTable), (Assert.Single(r.Diagnostics).Line, r.Diagnostics[0].Code));
    }
}
