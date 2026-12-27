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
/// §13 rule 7: a number that ends in <c>e</c> takes a sign only when a digit follows. Read as part of the number, the first <c>-</c>
/// of <c>--</c> hid the comment, the apostrophe in it opened a string, and the statement behind it ran without a question.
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
            foreach (var number in new[] { "0x1e", "0X1E", "2 AS 1e", "x.1e", "1.5", "1e+", "1e-5" })
                d.Add(engine, number);
        return d;
    }

    /// <summary>
    /// Measured: MySQL 8.4 and 9.7, MariaDB 11.8, TiDB 8.5 and SQLite 3.49 run the statement behind <c>0x1e-- '</c>, the first four
    /// also behind the names <c>1e</c> and <c>x.1e</c>. The other engines refuse such a text or read the comment.
    /// </summary>
    [Theory]
    [MemberData(nameof(Texts))]
    public void A_comment_right_behind_a_number_is_a_comment(string engine, string number)
    {
        var c = Engines[engine].Classify($"SELECT {number}-- '\n; DROP TABLE t; -- '");
        Assert.Contains(c.Destructive, f => f.Rule == "drop");
    }

    /// <summary>
    /// MySQL alone reads on into the dashes behind a number with a decimal point, so the comment is a minus and the next statement
    /// runs. The text is asked about, whatever it holds, and gets no plan and no compare. In every row but the last three, MySQL 8.4 and
    /// 9.7 ran a SELECT put in the DROP's place.
    /// </summary>
    [Theory]
    [InlineData("SELECT 1.5e-- 7; DROP TABLE t; SELECT 1\n, 2")]
    [InlineData("SELECT 1.5e--\t7; DROP TABLE t; SELECT 1\n, 2")]
    [InlineData("SELECT .5E-- 7; DROP TABLE t; SELECT 1\n, 2")]
    [InlineData("SELECT 1.e-- 7; DROP TABLE t; SELECT 1\n, 2")]
    [InlineData("SELECT 1.e5.5e-- 7; DROP TABLE t; SELECT 1\n, 2")]
    [InlineData("SELECT 2.E0.0e-- 7; DROP TABLE t; SELECT 1\n, 2")]
    [InlineData("SELECT +.5e-- 7; DROP TABLE t; SELECT 1\n, 2")]
    [InlineData("SELECT 0x1e-5.5e-- 7; DROP TABLE t; SELECT 1\n, 2")]
    [InlineData("SELECT 1.5e5e-- '\n, 1.5e-- 7; DROP TABLE t; -- '")]
    [InlineData("SELECT /*!0x1e.5e-- 7 */; DROP TABLE t; SELECT 1\n */")]
    [InlineData("SELECT q 1.5e.5e-- '\n FROM (SELECT 1 AS `5e`) q; DROP TABLE t; -- '")]
    [InlineData("SELECT q 1.5e-.5e-- '\n FROM (SELECT 1 AS `5e`) q; DROP TABLE t; -- '")]
    [InlineData("SET NAMES latin1; SELECT à1.5e-- 7 FROM (SELECT 1 AS à) z; DROP TABLE t; SELECT 1\n, 2")]
    [InlineData("SELECT \\N1.e-- 7; DROP TABLE t; SELECT 1\n, 2")]
    [InlineData("SELECT `q`.5e-- 7; DROP TABLE t; SELECT 1\n, 2")]
    [InlineData("PREPARE s FROM 'SELECT 1\\.5e-- 7\n'; EXECUTE s")]
    public void Mysql_reads_on_into_the_dashes_behind_a_number_with_a_point(string text)
    {
        Assert.Contains(new MySqlLanguageService().Classify(text).Destructive, f => f.Rule == "unparsed");
        Assert.False(MySqlLanguageService.ReadsTheSameInEveryMode(text)); // so a row limit never stops it early
        if (text.StartsWith("PREPARE", StringComparison.Ordinal)) return;
        Assert.NotNull(new MySqlPlans().Refusal(text, PlanMode.Estimated));
        Assert.NotNull(new MySqlPlans().Refusal(text, PlanMode.Actual));
        Assert.NotNull(new MySqlDataCompare().QueryRefusal(text));
        Assert.NotNull(new TiDbPlans().Refusal(text, PlanMode.Actual));
        Assert.NotNull(new TiDbDataCompare().QueryRefusal(text));
    }

    [Fact]
    public void The_question_names_the_line_of_the_number() =>
        Assert.Equal(2, Assert.Single(new MySqlLanguageService().Classify("SELECT 1.5e5e-- a\n, 1.5e-- 7\n, 2").Destructive).Line);

    /// <summary>What every server reads as a comment is one: nothing is asked, and nothing of it is sent as a statement.</summary>
    [Theory]
    [InlineData("SELECT 0x0E-- don't touch\n; INSERT INTO log VALUES ('x; drop table old')", 2)]
    [InlineData("SELECT 0x1e-- 7; DROP TABLE t\n AS x", 1)]
    [InlineData("SELECT 1.5e5e-- 7; DROP TABLE t\n, 2", 1)]
    [InlineData("SELECT 1.5-- 7; DROP TABLE t\n AS x", 1)]
    [InlineData("SELECT 1.5e-5-- 7; DROP TABLE t\n AS x", 1)]
    [InlineData("SELECT name-- 7; DROP TABLE t\nFROM t", 1)]
    [InlineData("SELECT t1.e-- 7; DROP TABLE t\nFROM t1", 1)]
    [InlineData("SELECT t1.5e-- 7; DROP TABLE t\nFROM t1", 1)]
    [InlineData("SELECT `t1`.e-- 7; DROP TABLE t\nFROM t1", 1)]
    [InlineData("SELECT db.t1.e-- 7; DROP TABLE t\nFROM db.t1", 1)]
    public void A_comment_behind_a_number_or_a_name_asks_nothing(string text, int batches)
    {
        foreach (var service in new IDialectService[] { new MySqlLanguageService(), new TiDbLanguageService() })
        {
            var c = service.Classify(text);
            Assert.Empty(c.Destructive);
            Assert.Equal(batches, c.Batches.Length);
        }
    }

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
