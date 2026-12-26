using Microsoft.Data.Sqlite;
using Querithm.Contract.Providers;
using Querithm.Intelligence.Cassandra;
using Querithm.Intelligence.ClickHouse;
using Querithm.Intelligence.DuckDb;
using Querithm.Intelligence.MySql;
using Querithm.Intelligence.Oracle;
using Querithm.Intelligence.PgSql;
using Querithm.Intelligence.Sqlite;
using Querithm.Intelligence.TSql;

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
            foreach (var number in new[] { "0x1e", "0X1E", "2 AS 1e", "x.1e", "1.5e", "1e+", "1e-5" })
                d.Add(engine, number);
        return d;
    }

    /// <summary>Measured: MySQL 8.4 and 9.7, MariaDB 11.8, TiDB 8.5 and SQLite 3.49 run the statement behind the comment.</summary>
    [Theory]
    [MemberData(nameof(Texts))]
    public void A_comment_right_behind_a_number_is_a_comment(string engine, string number)
    {
        var c = Engines[engine].Classify($"SELECT {number}-- '\n; DROP TABLE t; -- '");
        Assert.Contains(c.Destructive, f => f.Rule == "drop");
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
