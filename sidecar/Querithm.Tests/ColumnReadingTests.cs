using Microsoft.Data.Sqlite;
using Querithm.Contract.Providers;
using Querithm.Core.Compare;
using Querithm.Providers.MySql;
using Querithm.Providers.Oracle;
using Querithm.Providers.Postgres;
using Querithm.Providers.Sqlite;
using Querithm.Providers.SqlServer;

namespace Querithm.Tests;

/// <summary>
/// Which column a view reads decides whether a migration script leaves the view alone (surely reads one that is not there), writes it with
/// a warning (may read it) or says nothing. Views over a(id, amount) and t(id, total), asked about t.total.
/// </summary>
public class ColumnReadingTests
{
    static bool? Reads(ISchemaCompareDialect d, string definition, ModuleKind kind = ModuleKind.View, string column = "total") =>
        ColumnReading.Reads(d, new ModelModule { Schema = "s", Name = "v", Kind = kind, Definition = definition },
            d is OracleSchemaCompare ? "T" : "t", d is OracleSchemaCompare ? column.ToUpperInvariant() : column, d.Names); // as each catalog has it

    [Theory]
    // A select list does not see the names it gives.
    [InlineData("SELECT sum(total) AS total FROM t", true)]
    [InlineData("SELECT coalesce(total, 0) total FROM t", true)]
    [InlineData("SELECT total AS total FROM t ORDER BY total", true)]
    [InlineData("SELECT sum(total) AS total FROM t UNION ALL SELECT total AS total FROM t", true)]
    [InlineData("SELECT CASE WHEN total > 0 THEN 1 END AS total FROM t", true)]
    [InlineData("SELECT (SELECT max(total) FROM t) AS total FROM a", true)]
    [InlineData("SELECT CAST(total AS total) FROM t", true)]
    [InlineData("SELECT (total) AS total FROM t", true)]
    [InlineData("SELECT (1) FROM (SELECT total AS total FROM t) s JOIN a", true)]
    // Behind the list and around it the name may be the one that was given.
    [InlineData("SELECT amount AS total FROM a JOIN t ORDER BY total", false)]
    [InlineData("SELECT amount total FROM a JOIN t ORDER BY total", false)]
    [InlineData("SELECT max(amount) total FROM a JOIN t", false)]
    [InlineData("SELECT CASE WHEN amount > 0 THEN 1 END total FROM a JOIN t", false)]
    [InlineData("SELECT total FROM (SELECT amount AS total FROM a) s JOIN t", false)]
    [InlineData("SELECT s.total FROM (SELECT a.amount total FROM a) s JOIN t", false)]
    [InlineData("WITH c(total) AS (SELECT amount FROM a) SELECT total FROM c JOIN t", false)]
    [InlineData("WITH c AS (SELECT 1), e(id, total) AS (SELECT id, amount FROM a) SELECT e.total FROM e JOIN t", false)]
    // A name that is given and not read again, a function, a type.
    [InlineData("SELECT a.amount AS total FROM a JOIN t", null)]
    [InlineData("SELECT a.amount total FROM a JOIN t", null)]
    [InlineData("SELECT total(amount) FROM a JOIN t", null)]
    [InlineData("SELECT CAST(amount AS total) FROM a JOIN t", null)]
    [InlineData("SELECT total.id FROM a AS total JOIN t", null)]
    // By the table's name or alias it is the column, whatever else has the name.
    [InlineData("SELECT a.amount AS total FROM a JOIN t ORDER BY t.total", true)]
    [InlineData("SELECT a.amount AS total FROM a JOIN t AS u ORDER BY u.total", true)]
    [InlineData("SELECT a.amount AS total FROM a JOIN main.t u ORDER BY u.total", true)]
    public void A_name_the_view_gives_itself_is_told_from_a_column(string body, bool? reads)
    {
        Assert.Equal(reads, Reads(new SqliteSchemaCompare(), "CREATE VIEW v AS " + body));
        Assert.Equal(reads, Reads(new SqliteSchemaCompare(), "CREATE VIEW total(id, total) AS " + body)); // its own names say nothing
        Assert.Equal(reads, Reads(new PostgresSchemaCompare(), "CREATE OR REPLACE VIEW s.v AS " + body));
        Assert.Equal(reads, Reads(new SqlServerSchemaCompare(), "CREATE VIEW s.v WITH SCHEMABINDING AS " + body.Replace("total", "[total]", StringComparison.Ordinal)));
        Assert.Equal(reads, Reads(new MySqlSchemaCompare(), "CREATE VIEW `v` AS " + body.Replace("total", "`total`", StringComparison.Ordinal)));
        Assert.Equal(reads, Reads(new OracleSchemaCompare(), "CREATE VIEW V AS " + body.ToUpperInvariant()));
    }

    /// <summary>The unit or type in a function is no column, and is not taken for one because the view names its result so.</summary>
    [Theory]
    [InlineData("mssql", "year", "SELECT DATEPART(year, a.made) AS year FROM s.a JOIN s.t ON t.id = a.id", null)]
    [InlineData("mssql", "day", "SELECT DATEDIFF(day, a.made, a.sent) AS day FROM s.a JOIN s.t ON t.id = a.id", null)]
    [InlineData("mssql", "date", "SELECT CONVERT(date, a.made) AS date FROM s.a JOIN s.t ON t.id = a.id", null)]
    [InlineData("mssql", "date", "SELECT TRY_CONVERT([date], a.made) AS [date] FROM s.a JOIN s.t ON t.id = a.id", null)]
    [InlineData("mssql", "date", "SELECT CONVERT(varchar(10), date, 120) AS date FROM s.a JOIN s.t ON t.id = a.id", true)]
    [InlineData("mssql", "date", "SELECT TRY_PARSE(a.made AS date) AS date FROM s.a JOIN s.t ON t.id = a.id", null)]
    [InlineData("pg", "year", "SELECT EXTRACT(year FROM a.made) AS year FROM a JOIN t ON t.id = a.id GROUP BY (EXTRACT(year FROM a.made))", null)]
    [InlineData("pg", "made", "SELECT EXTRACT(year FROM made) AS made FROM t", true)]
    [InlineData("pg", "made", "SELECT EXTRACT(year FROM t.made) AS k FROM a JOIN t ON t.id = a.id", true)]
    [InlineData("pg", "status", "SELECT a.id FROM a JOIN t ON t.id = a.id WHERE a.k = 'new'::s.status", null)]
    [InlineData("mysql", "year", "SELECT EXTRACT(YEAR FROM `s`.`a`.`made`) AS `year` FROM `s`.`a` JOIN `s`.`t`", null)]
    [InlineData("mysql", "day", "SELECT TIMESTAMPDIFF(DAY, `s`.`a`.`made`, NOW()) AS `day` FROM `s`.`a` JOIN `s`.`t`", null)]
    [InlineData("mysql", "day", "SELECT DATE_ADD(`s`.`a`.`made`, INTERVAL 1 DAY) AS `day` FROM `s`.`a` JOIN `s`.`t`", null)]
    [InlineData("mysql", "date", "SELECT CONVERT(`s`.`a`.`made`, DATE) AS `date` FROM `s`.`a` JOIN `s`.`t`", null)]
    [InlineData("mysql", "total", "SELECT CONVERT(`total`, CHAR) AS `total` FROM `s`.`a` JOIN `s`.`t`", true)]
    [InlineData("mysql", "total", "SELECT DATEDIFF(`total`, NOW()) AS `total` FROM `s`.`a` JOIN `s`.`t`", true)]
    public void A_unit_or_a_type_is_no_column(string engine, string column, string body, bool? reads) => Assert.Equal(reads, Reads(Dialect(engine), "CREATE VIEW v AS " + body, column: column));

    /// <summary>A column whose method or part is called is read, and one that stands first behind TOP or DISTINCT ON is no name for the number.</summary>
    [Theory]
    [InlineData("mssql", "SELECT t.id, t.total.value('(/r/x)[1]', 'int') AS x FROM s.a JOIN s.t ON t.id = a.id", true)]
    [InlineData("mssql", "SELECT id, total.value('(/r/x)[1]', 'int') AS x FROM s.t", true)]
    [InlineData("mssql", "SELECT id, total.GetLevel() AS total FROM s.t", true)]
    [InlineData("mssql", "SELECT p.id, p.[total].Lat AS x FROM [s].[t] p", true)]
    [InlineData("mssql", "SELECT p.id, r.ref.value('x', 'int') AS x FROM s.t p CROSS APPLY p.[total].nodes('/r') AS r(ref)", true)]
    [InlineData("mssql", "SELECT TOP 10 total FROM s.t", true)]
    [InlineData("mssql", "SELECT TOP 100 PERCENT total, id FROM s.t ORDER BY total", true)]
    [InlineData("mssql", "SELECT TOP (100) PERCENT [total], [id] FROM [s].[t] ORDER BY [total]", true)]
    [InlineData("mssql", "SELECT TOP (10) WITH TIES total, id FROM s.t ORDER BY total", true)]
    [InlineData("mssql", "SELECT TOP (10) a.amount total FROM s.a JOIN s.t ON t.id = a.id ORDER BY total", false)]
    [InlineData("mssql", "SELECT STRING_AGG(id, ',') WITHIN GROUP (ORDER BY total) AS total FROM s.t", true)]
    [InlineData("pg", " SELECT DISTINCT ON (id) total,\n    id\n   FROM t\n  ORDER BY id, total DESC;", true)]
    [InlineData("pg", " SELECT ARRAY[total, id] AS k\n   FROM t;", true)]
    [InlineData("pg", " SELECT id, names[total] AS n\n   FROM t\n  WHERE total > 0;", true)]
    [InlineData("pg", " SELECT a.names[1] total\n   FROM a, t ORDER BY total;", false)]
    [InlineData("sqlite", "SELECT id FROM t WHERE x MATCH total", true)]
    public void A_column_is_read_where_it_stands_first_or_a_part_of_it_is_used(string engine, string body, bool? reads) => Assert.Equal(reads, Reads(Dialect(engine), "CREATE VIEW v AS " + body));

    /// <summary>A table, a schema or a list of names that has the column's name: no read of it, though a later read of the name may be of the list's.</summary>
    [Theory]
    [InlineData("mssql", "SELECT t.id, c.name FROM s.t JOIN s.total AS c ON c.id = t.cid", null)]
    [InlineData("mssql", "SELECT t.id, total.name FROM s.t, s.total WHERE total.id = t.cid", null)]
    [InlineData("mssql", "SELECT t.id, s.total.name FROM s.t JOIN s.total ON s.total.id = t.cid", null)]
    [InlineData("mssql", "SELECT t.id, t.total FROM s.t JOIN s.total AS c ON c.id = t.cid", true)]
    [InlineData("mysql", "SELECT `c`.`name` AS `name` FROM ((`s`.`t` JOIN `s`.`total` `c` ON((`c`.`id` = `s`.`t`.`cid`))) JOIN `s`.`a`)", null)]
    [InlineData("mysql", "SELECT `s`.`total`.`name` AS `total` FROM (`s`.`total` JOIN `s`.`t`)", null)]
    [InlineData("sqlite", "WITH total AS (SELECT 1 AS id) SELECT total.id FROM total JOIN t", null)]
    [InlineData("pg", " SELECT v.total\n   FROM ( VALUES (1,2)) v(id, total)\n     JOIN t ON t.id = v.id;", false)]
    [InlineData("pg", " SELECT x.total\n   FROM t,\n    LATERAL jsonb_to_recordset(t.doc) x(id integer, total numeric);", false)]
    [InlineData("pg", " SELECT a.id\n   FROM (a\n     JOIN ( SELECT t.id FROM t WHERE total > 0) x USING (id));", true)]
    [InlineData("pg", " SELECT a.id\n   FROM a\n     JOIN ( SELECT 1 AS id) b USING (id)\n     JOIN t USING (total);", true)]
    [InlineData("mssql", "SELECT v.total FROM s.a JOIN s.t ON t.id = a.id CROSS APPLY (VALUES (a.x + a.y)) v(total)", false)]
    [InlineData("mssql", "SELECT j.total FROM s.t CROSS APPLY OPENJSON(t.doc) WITH (total int '$.total') AS j", false)]
    [InlineData("mssql", "SELECT total = a.amount FROM s.a JOIN s.t ON t.id = a.id ORDER BY total", false)]
    [InlineData("mssql", "SELECT id, total FROM (SELECT t.id, a.kind, a.amount FROM s.a JOIN s.t ON t.id = a.id) x PIVOT (SUM(amount) FOR kind IN ([total], [y])) p", false)]
    [InlineData("mysql", "SELECT `j`.`total` AS `x` FROM (`s`.`t` JOIN JSON_TABLE(`s`.`t`.`doc`, '$[*]' COLUMNS (`total` int PATH '$.total')) `j`)", false)]
    [InlineData("sqlite", "SELECT a.amount AS 'total' FROM a JOIN t ORDER BY total", false)]
    public void A_table_or_a_list_of_that_name_is_no_column(string engine, string body, bool? reads) => Assert.Equal(reads, Reads(Dialect(engine), "CREATE VIEW v AS " + body));

    static ISchemaCompareDialect Dialect(string engine) => engine switch
    {
        "mssql" => new SqlServerSchemaCompare(), "pg" => new PostgresSchemaCompare(), "mysql" => new MySqlSchemaCompare(), _ => new SqliteSchemaCompare(),
    };

    [Fact]
    public void What_only_one_engine_writes()
    {
        Assert.Null(Reads(new PostgresSchemaCompare(), "CREATE VIEW v AS SELECT a.amount::total FROM a JOIN t ON true"));
        Assert.True(Reads(new PostgresSchemaCompare(), "CREATE VIEW v AS SELECT a.id, t.total#>>'{k}' AS k FROM a JOIN t ON true"));
        Assert.True(Reads(new OracleSchemaCompare(), "CREATE VIEW v AS SELECT a.id FROM a, t WHERE a.id = total(+)"));
        Assert.True(Reads(new SqlServerSchemaCompare(), "CREATE TRIGGER s.v ON s.t AFTER INSERT AS UPDATE t SET total = 1", ModuleKind.Trigger));
        Assert.Null(Reads(new SqlServerSchemaCompare(), "CREATE VIEW s.v AS SELECT id FROM s.t"));
        Assert.True(Reads(new OracleSchemaCompare(), "CREATE VIEW V AS SELECT ID FROM T START WITH TOTAL IS NULL CONNECT BY PRIOR ID = PARENT"));
        // MySQL: a SELECT in the list sees the names in front of it, not those behind it.
        Assert.False(Reads(new MySqlSchemaCompare(), "CREATE VIEW v AS SELECT a.amount AS total, (SELECT max(b.x) FROM b WHERE b.y = total) AS k FROM a JOIN t"));
        Assert.True(Reads(new MySqlSchemaCompare(), "CREATE VIEW v AS SELECT (SELECT max(b.x) FROM b WHERE b.y = total) AS k, a.amount AS total FROM a JOIN t"));
        // A variable or a parameter is seen everywhere.
        Assert.False(Reads(new MySqlSchemaCompare(), "CREATE PROCEDURE v() BEGIN DECLARE total INT DEFAULT 0; SELECT total AS total; END", ModuleKind.Procedure));
        Assert.False(Reads(new PostgresSchemaCompare(), "CREATE FUNCTION s.v(total integer) RETURNS integer LANGUAGE sql BEGIN ATOMIC SELECT total AS total FROM t; END", ModuleKind.Function));
        Assert.False(Reads(new SqlServerSchemaCompare(), "CREATE FUNCTION s.v() RETURNS @r TABLE (id int, total int) AS BEGIN INSERT @r SELECT id, 1 FROM s.t; RETURN; END", ModuleKind.Function));
        Assert.True(Reads(new SqlServerSchemaCompare(), "CREATE FUNCTION s.v(@k int) RETURNS TABLE WITH SCHEMABINDING AS RETURN (SELECT id FROM s.t WHERE total = @k)", ModuleKind.Function));
        Assert.Null(Reads(new SqliteSchemaCompare(), "CREATE VIEW v AS SELECT id FROM t -- total"));
    }

    /// <summary>
    /// SQLite is the judge: a view that surely reads the column is refused once the column is gone, and one that does not still runs.
    /// </summary>
    [Fact]
    public void Sqlite_agrees_on_random_views()
    {
        using var with = Open("CREATE TABLE a (id INTEGER, amount INTEGER); CREATE TABLE total (id INTEGER, name TEXT); CREATE TABLE t (id INTEGER, total INTEGER)");
        using var without = Open("CREATE TABLE a (id INTEGER, amount INTEGER); CREATE TABLE total (id INTEGER, name TEXT); CREATE TABLE t (id INTEGER)");
        var (r, d) = (new Random(20261227), new SqliteSchemaCompare());
        var (valid, sure, doubt, wrong) = (0, 0, 0, new List<string>());
        for (var i = 0; i < 6000; i++)
        {
            var body = Select(r, 2, top: true);
            if (Refusal(with, body) != null) continue;
            valid++;
            var fails = Refusal(without, body) != null;
            var reads = Reads(d, "CREATE VIEW v AS " + body);
            if (reads == false) doubt++;
            else
            {
                if (reads == true) sure++;
                if (reads == true != fails) wrong.Add($"{(fails ? "is refused" : "runs")} without the column, said {(reads == true ? "it reads it" : "it does not")}: {body}");
            }
        }
        Assert.True(wrong.Count == 0, $"{wrong.Count} of {valid}:\n{string.Join("\n", wrong.OrderBy(w => w.Length).Take(12))}");
        // The answer "may be" is always right, so it must stay the exception among them.
        Assert.True(valid > 1500 && sure > valid / 4 && doubt < valid / 2, $"{valid} valid, {sure} sure, {doubt} in doubt");
    }

    static SqliteConnection Open(string sql)
    {
        var c = new SqliteConnection("Data Source=:memory:;Pooling=False");
        c.Open();
        using var k = c.CreateCommand();
        k.CommandText = sql;
        k.ExecuteNonQuery();
        return c;
    }

    static string? Refusal(SqliteConnection c, string sql)
    {
        try
        {
            using var k = c.CreateCommand();
            k.CommandText = "EXPLAIN " + sql;
            using var _ = k.ExecuteReader();
            return null;
        }
        catch (SqliteException e) { return e.Message; }
    }

    static string Select(Random r, int depth, bool top = false)
    {
        var alias = r.Next(3) switch { 0 => "", 1 => " u", _ => " AS u" };
        var (with, from) = (depth > 0 ? r.Next(12) : 11) switch
        {
            0 => ($"WITH c AS ({Select(r, depth - 1)}) ", "c JOIN t" + alias),
            1 => ("WITH c(id, total) AS (SELECT id, amount FROM a) ", "c JOIN t" + alias),
            2 => ("", $"({Select(r, depth - 1)}) s JOIN t{alias}"),
            3 => ("", "t" + alias),
            4 => ("", $"main.a JOIN main.t{alias} JOIN main.total"),
            5 => ("", $"(a JOIN t{alias}), total AS n"),
            6 => ("", $"total JOIN t{alias} ON total.id IS NOT DISTINCT FROM {(alias == "" ? "t" : "u")}.id, a"),
            7 => ($"WITH total AS (SELECT id, amount FROM a) ", $"total, t{alias}"),
            _ => ("", r.Next(2) == 0 ? $"a JOIN t{alias}" : $"t{alias}, a"),
        };
        string Expr(int d) => (d > 0 ? r.Next(18) : r.Next(10)) switch
        {
            0 or 1 or 2 => "total", 3 => alias == "" ? "t.total" : "u.total", 4 => "a.amount", 5 => "amount", 6 => from[0] is 'c' or '(' ? (from[0] == 'c' ? "c.total" : "s.total") : "a.id", 7 => "1", 8 => "'x'", 9 => from.Contains("total", StringComparison.Ordinal) ? "total.id" : "a.id",
            16 => $"{Expr(d - 1)} IS DISTINCT FROM {Expr(d - 1)}", 17 => $"count(*) FILTER (WHERE {Expr(d - 1)} > 0)",
            10 => $"coalesce({Expr(d - 1)}, {Expr(d - 1)})", 11 => $"CASE WHEN {Expr(d - 1)} > 0 THEN {Expr(d - 1)} ELSE {Expr(d - 1)} END", 12 => $"CAST({Expr(d - 1)} AS total)", 13 => $"{Expr(d - 1)} + {Expr(d - 1)}",
            14 => $"({Expr(d - 1)})", 15 => $"(SELECT max({Expr(0)}) FROM {(r.Next(2) == 0 ? "t" : "a")})", _ => $"abs({Expr(d - 1)})",
        };
        string Item() => Expr(2) + r.Next(7) switch { 0 or 1 => " AS total", 2 => " total", 3 => " AS k", 4 => " k", 5 => " AS 'total'", _ => "" };
        var sql = $"{with}SELECT {(r.Next(9) == 0 ? "DISTINCT " : "")}{string.Join(", ", Enumerable.Range(0, r.Next(1, 3)).Select(_ => Item()))} FROM {from}";
        if (r.Next(4) == 0) sql += $" WHERE {Expr(1)} > 0";
        if (r.Next(6) == 0) sql += $" GROUP BY {Expr(0)}";
        if (top && r.Next(5) == 0) return $"{sql} UNION ALL {Select(r, 0)}";
        if (r.Next(4) == 0) sql += $" ORDER BY {(r.Next(2) == 0 ? "total" : Expr(1))}";
        return sql;
    }
}
