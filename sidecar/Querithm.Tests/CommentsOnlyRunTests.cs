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

namespace Querithm.Tests;

/// <summary>
/// S0 of the two-row top bar plan (ARCHITECTURE §7): the webview sends nothing for a text
/// that is only comments. The sidecar is the backstop for any other caller: a comments-only text classifies as no
/// statement on every engine (so no guard finding and nothing sent to the server), and a run of it ends cleanly
/// (FileEngines/CommentsOnlyFileEngineTests.cs).
/// </summary>
public class CommentsOnlyRunTests
{
    public static TheoryData<Engine> Engines => new(Enum.GetValues<Engine>());

    static IDialectService Service(Engine engine) => engine switch
    {
        Engine.Mssql => new TSqlLanguageService(),
        Engine.Pg => new PgLanguageService(),
        Engine.MySql => new MySqlLanguageService(),
        Engine.Oracle => new OracleLanguageService(),
        Engine.Sqlite => new SqliteLanguageService(),
        Engine.DuckDb => new DuckDbLanguageService(),
        Engine.ClickHouse => new ClickHouseLanguageService(),
        Engine.CockroachDb => new CockroachDbLanguageService(),
        Engine.TiDb => new TiDbLanguageService(),
        Engine.Cassandra => new CassandraLanguageService(),
        _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, "a new engine: add its language service here"),
    };

    [Theory, MemberData(nameof(Engines))]
    public void A_comments_only_text_is_no_statement_and_no_guard_finding(Engine engine)
    {
        var c = Service(engine).Classify("-- DELETE FROM t\n/* DROP TABLE t; */\n");
        Assert.Empty(c.Batches);
        Assert.Empty(c.Destructive);
        Assert.False(c.HasDdl);
        Assert.Null(c.Refusal);
    }

    [Theory, MemberData(nameof(Engines))]
    public void A_commented_line_beside_a_statement_leaves_that_one_statement(Engine engine)
    {
        var c = Service(engine).Classify("-- DELETE FROM t\nSELECT 1\n/* DROP TABLE t; */");
        Assert.Single(c.Batches);
        Assert.Empty(c.Destructive);
    }
}
