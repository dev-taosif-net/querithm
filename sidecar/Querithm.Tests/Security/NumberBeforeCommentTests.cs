using Microsoft.Data.Sqlite;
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
using Querithm.Providers.MySql;

namespace Querithm.Tests.Security;

/// <summary>
/// §13 rule 7: whether the first <c>-</c> of <c>--</c> belongs to a number that ends in <c>e</c> decides if a comment starts there.
/// Taken into the number, it hid the comment, the apostrophe in it opened a string, and the statement behind it ran without a
/// question; left out, a comment hid the statement that MySQL runs behind <c>1.5e-- 7;</c>.
/// </summary>
public class NumberBeforeCommentTests
{
    static readonly Dictionary<string, IDialectService> Engines = new()
    {
        ["MySql"] = new MySqlLanguageService(),
        ["TiDb"] = new TiDbLanguageService(),
        ["Sqlite"] = new SqliteLanguageService(),
        ["DuckDb"] = new DuckDbLanguageService(),
        ["Postgres"] = new PgLanguageService(),
        ["CockroachDb"] = new CockroachDbLanguageService(),
        ["Oracle"] = new OracleLanguageService(),
        ["ClickHouse"] = new ClickHouseLanguageService(),
        ["Cassandra"] = new CassandraLanguageService(),
    };

    public static TheoryData<string, string> Texts()
    {
        var d = new TheoryData<string, string>();
        foreach (var engine in Engines.Keys)
            foreach (var number in new[] { "0x1e", "0X1E", "2 AS 1e", "x.1e", "1.5e", "1e+", "1e-5" })
                d.Add(engine, number);
        return d;
    }

    /// <summary>
    /// Measured: MySQL 8.4 and 9.7, MariaDB 11.8, TiDB 8.5 and SQLite 3.49 run the statement behind <c>0x1e-- '</c>, the first four
    /// also behind the names <c>1e</c> and <c>x.1e</c>. Where a server refuses the text or reads one string, the question is needless.
    /// </summary>
    [Theory]
    [MemberData(nameof(Texts))]
    public void A_comment_right_behind_a_number_is_a_comment(string engine, string number)
    {
        var c = Engines[engine].Classify($"SELECT {number}-- '\n; DROP TABLE t; -- '");
        Assert.Contains(c.Destructive, f => f.Rule == "drop");
    }

    /// <summary>MySQL takes the first sign into a number with a decimal point: a minus, a 7, and the next statement runs.</summary>
    [Theory]
    [InlineData("1.5e")]
    [InlineData(".5E")]
    [InlineData("1.e")]
    [InlineData("0x1e-5.5e")]
    [InlineData("1e5.5e")]
    public void Mysql_reads_a_minus_behind_a_number_with_a_point(string number)
    {
        var text = $"SELECT {number}-- 7; DROP TABLE t; SELECT 1\n, 2";
        var c = new MySqlLanguageService().Classify(text);
        Assert.Equal(3, c.Batches.Length); // what is sent is cut as MySQL reads it
        Assert.Contains(c.Destructive, f => f.Rule == "drop");
        Assert.NotNull(new MySqlPlans().Refusal(text, PlanMode.Actual));
        Assert.NotNull(new MySqlDataCompare().QueryRefusal(text));
        var secret = new MySqlLanguageService().RedactSecrets($"SELECT {number}-- 7; CREATE USER u IDENTIFIED BY 'made-up-key'; SELECT 1\n, 2");
        Assert.DoesNotContain("made-up-key", secret.Text);
        // TiDB starts the comment there in every case: the whole text is one SELECT.
        Assert.Empty(new TiDbLanguageService().Classify(text).Destructive);
    }

    /// <summary>The decimal point alone does not settle it (<c>1.5e5</c> and the name <c>e</c>), so such a text is read both ways.</summary>
    [Theory]
    [InlineData("SELECT 1.5e5e-- '\n; DROP TABLE t; -- '")]
    [InlineData("SELECT q.5e-- '\n; DROP TABLE t; -- '")]
    [InlineData("SELECT 1a.5e-- '\n; DROP TABLE t; -- '")]
    [InlineData("SELECT q .5e-- 7; DROP TABLE t; SELECT 1\n, 2")]
    [InlineData("SELECT `q`.5e-- 7; DROP TABLE t; SELECT 1\n, 2")]
    public void A_number_before_dashes_is_read_both_ways(string text) =>
        Assert.Contains(new MySqlLanguageService().Classify(text).Destructive, f => f.Rule == "drop");

    /// <summary>An ordinary comment behind a word or a number adds no reading, so no time and no question.</summary>
    [Theory]
    [InlineData("SELECT name-- the name\nFROM t")]
    [InlineData("SELECT col1_size-- c\nFROM t")]
    [InlineData("SELECT 1.5-- c\nFROM t")]
    [InlineData("SELECT 1e-5-- c\nFROM t")]
    [InlineData("-- 1 table---------\nSELECT 1")]
    public void An_ordinary_comment_is_read_once(string text) =>
        Assert.Single(MySqlLanguageService.ModesToRead(text, MySqlLexMode.Default));

    /// <summary>SQL Server is the other way round: it takes the <c>-</c> into the number and reads the string (measured on 2022).</summary>
    [Fact]
    public void Sql_server_reads_the_sign_as_part_of_the_number()
    {
        Assert.Empty(new TSqlLanguageService().Classify("SELECT 1e-- '\n; DROP TABLE t; -- '").Destructive);
        Assert.Contains(new TSqlLanguageService().Classify("SELECT 0x1e-- '\n; DROP TABLE t; -- '").Destructive, f => f.Rule == "drop");
    }

    /// <summary>What SQLite itself does with the text the guard has to ask about.</summary>
    [Fact]
    public void Sqlite_runs_the_statement_behind_the_comment()
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "CREATE TABLE t(a); SELECT 0x1e-- '\n; DROP TABLE t; -- '";
        cmd.ExecuteNonQuery();
        cmd.CommandText = "SELECT count(*) FROM sqlite_master";
        Assert.Equal(0L, cmd.ExecuteScalar());
    }

    [Theory]
    [InlineData("1e-5")]
    [InlineData("1.5E+10")]
    [InlineData(".5e-1")]
    public void An_exponent_with_a_sign_stays_one_number(string number)
    {
        Assert.Equal([number], MySqlTokenizer.Tokenize(number).ConvertAll(t => t.Text));
        Assert.Equal([number], SqliteTokenizer.Tokenize(number).ConvertAll(t => t.Text));
    }
}
