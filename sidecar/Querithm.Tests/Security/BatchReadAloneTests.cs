using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.MySql;
using Querithm.Intelligence.PgSql;
using Querithm.Providers.MySql;

namespace Querithm.Tests.Security;

/// <summary>
/// The server gets one batch at a time, so what stands before a batch in the editor is not there when the server reads it. In
/// the whole text a comment or a string that only some servers see can take in the next batch and hide it from the guard
/// (review 2026-12-26). Every batch is therefore read as it is sent too, in each reading a server can have.
/// </summary>
public class BatchReadAloneTests
{
    static readonly MySqlLanguageService My = new();
    static readonly TiDbLanguageService TiDb = new();

    // A server that skips 99999 ends the first statement's comment behind the second one's "*/" when it reads the whole text.
    const string GateBefore = "SELECT 1 /*!99999 -- /*\n */;";
    // With NO_BACKSLASH_ESCAPES the first statement ends in a line comment.
    const string ModeBefore = "SELECT '\\' -- ' ;";

    [Theory]
    [InlineData(GateBefore + " /*!99999 SELECT '*/ DROP TABLE t -- ' */", 2)]
    [InlineData(GateBefore + " SELECT 1 /*!99999 + '*/ ; DROP TABLE t -- ' */", 2)]
    [InlineData(GateBefore + "\n\nSELECT 2;\n/*!99999 SELECT '*/ DROP TABLE t -- ' */;", 5)]
    [InlineData("/*!99999 -- /*\n */ /*!99999 SELECT '*/ DROP TABLE t -- ' */", 2)] // one batch, behind a comment that is not sent
    [InlineData(ModeBefore + " SELECT 'x\\'; DROP TABLE t; -- '", 1)]
    [InlineData("SELECT 1;\n" + ModeBefore + " SELECT /*!80000 'x\\'; DROP TABLE t; -- ' */", 2)]
    // The server knows no DELIMITER: one that is a word of the statement hides nothing.
    [InlineData("DELIMITER DROP\nSELECT 'x\\'; DROP TABLE t; -- '", 2)]
    [InlineData("SELECT '\\';\nDELIMITER DROP\n-- ' ;\nSELECT 'x\\'; DROP TABLE t; -- '", 4)]
    // It knows no \! line either, which ends a string with itself only in the script.
    [InlineData("SELECT '\\' -- ' ; SELECT 'q\n \\! ' /* ' */ ; SELECT 'x\\'; /*! DROP TABLE t */ ; -- '", 2)]
    // The first "*/" ends both comments.
    [InlineData("/*! /*! SELECT */ 2*/* ' */ 3; DROP TABLE t; -- '", 1)]
    [InlineData("/*!40101 /*!40101 SELECT */ 2*/* ' */ 3; DROP TABLE t; -- '", 1)]
    // MariaDB's comment is a plain one to MySQL and TiDB, and a plain one ends at the first "*/", whatever stands in it.
    [InlineData("SELECT 1 /*M! + ' /* */ ; DROP TABLE t; -- ' */", 1)]
    [InlineData("SELECT 1 /*M!100100 + ' /* */ ; DROP TABLE t; -- ' */", 1)]
    [InlineData("SELECT 1;\nSELECT 1 /*M! + ' /* */ ; DROP TABLE t; -- ' */", 2)]
    // A delimiter that is also a command of the client ends the statement and makes the rest of its line the client's.
    [InlineData("DELIMITER \\!\nSELECT 1 \\! SELECT 'x\n' ; DROP TABLE t; -- '", 3)]
    [InlineData("DELIMITER prompt\nprompt SELECT 'x\n' ; DROP TABLE t; -- '", 3)]
    [InlineData("DELIMITER source\nSELECT 1\nsource SELECT /* \n */ 2; DROP TABLE t; /* */", 4)]
    public void A_drop_that_the_text_before_it_hides_is_asked_about_on_mysql(string text, int line)
    {
        Assert.Equal(line, Assert.Single(My.Classify(text).Destructive, f => f.Rule == "drop").Line);
        Assert.Contains(TiDb.Classify(text).Destructive, f => f.Rule == "drop");
    }

    const string TiDbBefore = "SELECT 1 /*T![x] -- */ '\n */;";

    [Theory]
    [InlineData(TiDbBefore + " /*T![x] SELECT '*/ DROP TABLE t -- ' */", "drop", 2)]
    [InlineData(TiDbBefore + " /*T![x] SELECT '*/ SHUTDOWN -- ' */", "shutdown", 2)]
    [InlineData(ModeBefore + " SELECT 'x\\'; SHUTDOWN; -- '", "shutdown", 1)]
    [InlineData(GateBefore + " /*!99999 SELECT '*/ SHUTDOWN -- ' */", "shutdown", 2)]
    [InlineData("SELECT 'x\\' /*T![x] -- */ ; DROP TABLE t; -- '", "drop", 1)] // a string to a server with backslash escapes
    [InlineData("DELIMITER SHUTDOWN\nSELECT 'x\\'; SHUTDOWN; -- '", "shutdown", 2)]
    [InlineData("/*M! EXPLAIN */ /*!50000 SHUTDOWN */", "shutdown", 1)] // TiDB runs the second and never the first
    [InlineData("/*M! SELECT ' /* */ SHUTDOWN -- ' */", "shutdown", 1)]
    [InlineData("SELECT 1 /*M! + ' /* */ ; /*!100000 DROP /*!50000 TABLE t */ -- ' */", "drop", 1)]
    [InlineData("/*M! EXPLAIN */ /*!100000 DROP */ /*!50000 TABLE t */", "drop", 1)]
    [InlineData("DELIMITER prompt\nprompt SELECT 'x\n' ; SHUTDOWN; -- '", "shutdown", 3)]
    public void And_on_tidb(string text, string rule, int line) =>
        Assert.Equal(line, Assert.Single(TiDb.Classify(text).Destructive, f => f.Rule == rule).Line);

    /// <summary>With standard_conforming_strings off the first statement ends in a line comment.</summary>
    [Theory]
    [InlineData("SELECT ' \\'' -- '; SELECT 'y\\'' ; DROP TABLE t; -- '", 1)]
    [InlineData("SELECT 1;\n\nSELECT ' \\'' -- '; SELECT 'y\\'' ; DROP TABLE t; -- '", 3)]
    [InlineData("SELECT ' \\'' -- '; SELECT 'q\n \\! ' /* ' */ ; SELECT 'x\\'\n' ; DROP TABLE t; -- '", 3)] // a psql line is one only in the script
    public void And_on_postgres_and_cockroachdb(string text, int line)
    {
        Assert.Equal(line, Assert.Single(new PgLanguageService().Classify(text).Destructive, f => f.Rule == "drop").Line);
        Assert.Equal(line, Assert.Single(new CockroachDbLanguageService().Classify(text).Destructive, f => f.Rule == "drop").Line);
    }

    /// <summary>A routine is one statement to the server, whatever its script's DELIMITER: what its body does is asked about when it is called.</summary>
    [Theory]
    [InlineData("INSERT INTO msg VALUES ('it\\'s');\nDELIMITER $$\nCREATE PROCEDURE p() BEGIN SET @a = \"x\"; DROP TEMPORARY TABLE IF EXISTS tmp; DELETE FROM work; COMMIT; END$$\nDELIMITER ;")]
    [InlineData("DELIMITER $$\nCREATE PROCEDURE p() BEGIN SELECT /*!40001 SQL_NO_CACHE */ 1; DELETE FROM work; END$$")]
    public void A_routine_of_a_script_with_its_own_delimiter_is_read_whole(string script)
    {
        var c = My.Classify(script);
        Assert.Empty(c.Destructive);
        Assert.False(c.EndsTransaction);
    }

    /// <summary>Its lexer may forget the comment at the ';': the DROP is then no string, and what the batch does is not known.</summary>
    [Theory]
    [InlineData("DELIMITER $$\n/*!40101 SELECT 1;\nSELECT 2*/* ' */ 3; DROP TABLE t; -- ' $$", 3)]
    [InlineData("SELECT 'x\\'; /*! SELECT 1; SELECT 2*/* \" */ 3; DROP TABLE t; -- \" '", 1)] // under NO_BACKSLASH_ESCAPES
    public void A_semicolon_inside_an_open_comment_is_asked_about(string text, int line) =>
        Assert.Contains(My.Classify(text).Destructive, f => f.Rule == "unparsed" && f.Line == line);

    [Theory]
    [InlineData("DELIMITER $$\n/*!40101 SELECT 1 */; SELECT /*!40101 2 */; SELECT 3 $$")]
    [InlineData("DELIMITER ;;\n/*!50003 CREATE*/ /*!50017 DEFINER=`a`@`b`*/ /*!50003 TRIGGER g BEFORE INSERT ON t FOR EACH ROW BEGIN SET NEW.a = 1; DELETE FROM u; END */;;")]
    public void But_not_one_behind_it_or_in_a_routine(string text) => Assert.Empty(My.Classify(text).Destructive);

    /// <summary>A plan sends each statement by itself too, behind an EXPLAIN.</summary>
    [Theory]
    [InlineData("DELIMITER \\!\nSELECT 1 \\! SELECT 'x\n' ; DROP TABLE t; -- '", MySqlPlans.DelimiterRefusal)]
    [InlineData("DELIMITER prompt\nprompt SELECT 'x\n' ; DROP TABLE t; -- '", MySqlPlans.DelimiterRefusal)]
    [InlineData("SELECT 1 /*M! + ' /* */ ; DROP TABLE t; -- ' */", MySqlPlans.ReadingRefusal)]
    [InlineData("DELIMITER $$\nSELECT 1$$\nSELECT 2$$", null)]
    [InlineData("SELECT 1;\nSELECT 2 /* ; */;", null)]
    public void A_plan_reads_each_statement_as_it_is_sent(string text, string? refusal)
    {
        Assert.Equal(refusal, new MySqlPlans().Refusal(text, PlanMode.Estimated));
        Assert.Equal(refusal, new MySqlPlans().Refusal(text, PlanMode.Actual));
    }

    /// <summary>What every server reads as plain queries asks nothing, and nothing is asked twice.</summary>
    [Fact]
    public void Plain_scripts_get_no_new_question()
    {
        const string script = "SELECT 'it\\'s';\nINSERT INTO t VALUES ('a\\\\', \"b\");\n/*!80000 SET @a = 1 */;\nSELECT /*!40001 SQL_NO_CACHE */ 1;";
        Assert.Empty(My.Classify(script).Destructive);
        Assert.Empty(TiDb.Classify(script).Destructive);
        Assert.Empty(new PgLanguageService().Classify("SELECT 'C:\\dir';\nSELECT E'it\\'s';\nSELECT 2").Destructive);
        Assert.Single(My.Classify("SELECT '\\\\';\nDROP TABLE t;\nSELECT 'a\\'b'").Destructive);
        const string lines = "\\! echo don't\nsource it's.sql\nSELECT 1;\nDELIMITER $$\nDROP TABLE t$$\n";
        Assert.Single(My.Classify(lines).Destructive);
        Assert.Single(TiDb.Classify(lines).Destructive);
    }
}
