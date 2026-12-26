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

    /// <summary>MySQL takes the first sign into a number with a decimal point: a minus, a 7, and the next statement runs.</summary>
    [Theory]
    [InlineData("1.5e")]
    [InlineData(".5E")]
    [InlineData("1.e")]
    [InlineData("0x1e-5.5e")]
    [InlineData("1e5.5e")]
    [InlineData("+.5e")]
    [InlineData("2-.5e")]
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

    /// <summary>
    /// Behind a whole number and behind a name the comment starts at once, also with a decimal point before it. Each kind can stand
    /// in one text (all measured on MySQL 8.4 and 9.7).
    /// </summary>
    [Theory]
    [InlineData("SELECT 1.5e5e-- '\n; DROP TABLE t; -- '")]
    [InlineData("SELECT 1.5a5e-- '\n; DROP TABLE t; -- '")]
    [InlineData("SELECT q.5e-- '\n; DROP TABLE t; -- '")]
    [InlineData("SELECT 1a.5e-- '\n; DROP TABLE t; -- '")]
    [InlineData("SELECT q .5e-- 7; DROP TABLE t; SELECT 1\n, 2")]
    [InlineData("SELECT `q`.5e-- 7; DROP TABLE t; SELECT 1\n, 2")]
    [InlineData("SELECT 1.5e5e-- '\n, 0x1e-- `\n; DROP TABLE t; -- '`")]
    [InlineData("SELECT 1.5e5e-- '\n, 1.5e-- 7; DROP TABLE t; -- '")]
    [InlineData("SELECT 1 /*!50000.5e-- 7; DROP TABLE t; SELECT 1\n, 2 */")]
    public void Each_number_is_read_as_mysql_reads_it(string text) =>
        Assert.Contains(new MySqlLanguageService().Classify(text).Destructive, f => f.Rule == "drop");

    /// <summary>What every server reads as a comment is one: nothing is asked, and nothing of it is sent as a statement.</summary>
    [Theory]
    [InlineData("SELECT 0x0E-- don't touch\n; INSERT INTO log VALUES ('x; drop table old')", 2)]
    [InlineData("SELECT 0x1e-- 7; DROP TABLE t\n AS x", 1)]
    [InlineData("SELECT 1.5e5e-- 7; DROP TABLE t\n, 2", 1)]
    [InlineData("SELECT 1.5-- 7; DROP TABLE t\n AS x", 1)]
    [InlineData("SELECT name-- 7; DROP TABLE t\nFROM t", 1)]
    public void A_comment_behind_a_number_asks_nothing(string text, int batches)
    {
        foreach (var service in new IDialectService[] { new MySqlLanguageService(), new TiDbLanguageService() })
        {
            var c = service.Classify(text);
            Assert.Empty(c.Destructive);
            Assert.Equal(batches, c.Batches.Length);
        }
    }

    /// <summary>A compared query is read as its own engine reads it: TiDB starts the comment, MySQL does not.</summary>
    [Fact]
    public void A_compared_query_is_read_as_its_engine_reads_it()
    {
        const string onTiDb = "SELECT 1.5e-- '\n FROM (SELECT 2 AS 5e) AS `1`) q; DROP TABLE t; -- '";
        Assert.NotNull(new TiDbDataCompare().QueryRefusal(onTiDb));
        const string onAll = "SELECT 1.5e5e-- '\n) q; DROP TABLE t; -- '";
        Assert.NotNull(new TiDbDataCompare().QueryRefusal(onAll));
        Assert.NotNull(new MySqlDataCompare().QueryRefusal(onAll));
        // Code in TiDB's own comment goes with its marks, and is checked.
        Assert.Null(new TiDbDataCompare().QueryRefusal("SELECT 1 /*T! + 1 */;"));
        Assert.Equal("SELECT 1 /*T! + 1 */", new TiDbDataCompare().DerivedQuery("SELECT 1 /*T! + 1 */;").Body);
        Assert.NotNull(new TiDbDataCompare().QueryRefusal("SELECT 1 /*T! INTO OUTFILE 'x' */"));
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
