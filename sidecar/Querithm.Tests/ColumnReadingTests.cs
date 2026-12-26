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
    static bool? Reads(ISchemaCompareDialect d, string definition, ModuleKind kind = ModuleKind.View) =>
        ColumnReading.Reads(d, new ModelModule { Schema = "s", Name = "v", Kind = kind, Definition = definition },
            d is OracleSchemaCompare ? "T" : "t", d is OracleSchemaCompare ? "TOTAL" : "total", StringComparer.OrdinalIgnoreCase); // as each catalog has it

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
        Assert.Equal(reads, Reads(new OracleSchemaCompare(), "CREATE VIEW v AS " + body));
    }

    [Fact]
    public void What_only_one_engine_writes()
    {
        Assert.Null(Reads(new PostgresSchemaCompare(), "CREATE VIEW v AS SELECT a.amount::total FROM a JOIN t ON true"));
        Assert.True(Reads(new PostgresSchemaCompare(), "CREATE VIEW v AS SELECT a.id, t.total#>>'{k}' AS k FROM a JOIN t ON true"));
        Assert.True(Reads(new OracleSchemaCompare(), "CREATE VIEW v AS SELECT a.id FROM a, t WHERE a.id = total(+)"));
        Assert.True(Reads(new SqlServerSchemaCompare(), "CREATE TRIGGER s.v ON s.t AFTER INSERT AS UPDATE t SET total = 1", ModuleKind.Trigger));
        Assert.Null(Reads(new SqlServerSchemaCompare(), "CREATE VIEW s.v AS SELECT id FROM s.t"));
        Assert.Null(Reads(new SqliteSchemaCompare(), "CREATE VIEW v AS SELECT id FROM t -- total"));
    }

    /// <summary>
    /// SQLite is the judge: a view that surely reads the column is refused once the column is gone, and one that does not still runs.
    /// </summary>
    [Fact]
    public void Sqlite_agrees_on_random_views()
    {
        using var with = Open("CREATE TABLE a (id INTEGER, amount INTEGER); CREATE TABLE t (id INTEGER, total INTEGER)");
        using var without = Open("CREATE TABLE a (id INTEGER, amount INTEGER); CREATE TABLE t (id INTEGER)");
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
        var (with, from) = (depth > 0 ? r.Next(7) : 9) switch
        {
            0 => ($"WITH c AS ({Select(r, depth - 1)}) ", "c JOIN t" + alias),
            1 => ("WITH c(id, total) AS (SELECT id, amount FROM a) ", "c JOIN t" + alias),
            2 => ("", $"({Select(r, depth - 1)}) s JOIN t{alias}"),
            3 => ("", "t" + alias),
            _ => ("", r.Next(2) == 0 ? $"a JOIN t{alias}" : $"t{alias}, a"),
        };
        string Expr(int d) => (d > 0 ? r.Next(16) : r.Next(9)) switch
        {
            0 or 1 or 2 => "total", 3 => alias == "" ? "t.total" : "u.total", 4 => "a.amount", 5 => "amount", 6 => from[0] is 'c' or '(' ? (from[0] == 'c' ? "c.total" : "s.total") : "a.id", 7 => "1", 8 => "'x'",
            9 => $"coalesce({Expr(d - 1)}, {Expr(d - 1)})", 10 => $"CASE WHEN {Expr(d - 1)} > 0 THEN {Expr(d - 1)} ELSE {Expr(d - 1)} END", 11 => $"CAST({Expr(d - 1)} AS total)", 12 => $"{Expr(d - 1)} + {Expr(d - 1)}",
            13 => $"({Expr(d - 1)})", 14 => $"(SELECT max({Expr(0)}) FROM {(r.Next(2) == 0 ? "t" : "a")})", _ => $"abs({Expr(d - 1)})",
        };
        string Item() => Expr(2) + r.Next(6) switch { 0 or 1 => " AS total", 2 => " total", 3 => " AS k", 4 => " k", _ => "" };
        var sql = $"{with}SELECT {(r.Next(9) == 0 ? "DISTINCT " : "")}{string.Join(", ", Enumerable.Range(0, r.Next(1, 3)).Select(_ => Item()))} FROM {from}";
        if (r.Next(4) == 0) sql += $" WHERE {Expr(1)} > 0";
        if (r.Next(6) == 0) sql += $" GROUP BY {Expr(0)}";
        if (top && r.Next(5) == 0) return $"{sql} UNION ALL {Select(r, 0)}";
        if (r.Next(4) == 0) sql += $" ORDER BY {(r.Next(2) == 0 ? "total" : Expr(1))}";
        return sql;
    }
}
