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
    // A delimiter that is also a command of the client only ends the statement: the rest of its line is SQL.
    [InlineData("DELIMITER prompt\nSELECT 1 prompt SELECT 'x\n' ; DROP TABLE t; -- '", 3)]
    [InlineData("DELIMITER prompt\nprompt SELECT 'x\n' ; DROP TABLE t; -- '", 3)]
    [InlineData("DELIMITER source\nSELECT 1\nsource SELECT /* \n */ 2; DROP TABLE t; /* */", 4)]
    public void A_drop_that_the_text_before_it_hides_is_asked_about_on_mysql(string text, int line)
    {
        Assert.Equal(line, Assert.Single(My.Classify(text).Destructive, f => f.Rule == "drop").Line);
        Assert.Contains(TiDb.Classify(text).Destructive, f => f.Rule == "drop");
    }

    /// <summary>
    /// mysql refuses a delimiter that holds a backslash and keeps the one it has. So the <c>\!</c> below stands in the text that is sent, where
    /// no server has a token for it: it refuses the text there, and the DROP behind it does not run. One behind a delimiter that counts is asked about.
    /// </summary>
    [Theory]
    [InlineData("DELIMITER \\!\n")]
    [InlineData("\\d \\!\n")]
    [InlineData("")]
    public void A_delimiter_with_a_backslash_is_none(string line)
    {
        const string sent = "SELECT 1 \\! SELECT 'x\n' ; DROP TABLE t; -- '";
        foreach (IDialectService language in new IDialectService[] { My, TiDb })
        {
            var batch = Assert.Single(language.Classify(line + sent).Batches);
            Assert.Equal(sent, (line + sent).Substring(batch.StartOffset, batch.Length));
            var c = language.Classify(line + "SELECT 1 \\! it's\n; DROP TABLE t \\!");
            Assert.Equal(2, c.Batches.Length);
            Assert.Single(c.Destructive, f => f.Rule == "drop");
        }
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
    // A TiDB without the feature runs neither of the first two.
    [InlineData("/*T![x] EXPLAIN */ /*M! EXPLAIN */ /*!50000 SHUTDOWN */", "shutdown", 1)]
    [InlineData("/*T![x] EXPLAIN */ /*M! EXPLAIN */ /*!100000 DROP TABLE t */", "drop", 1)]
    // It runs a comment that names no feature all the same.
    [InlineData("/*T![x] EXPLAIN */ /*T! DROP TABLE t */", "drop", 1)]
    [InlineData("/*T![x] EXPLAIN */ /*T! SHUTDOWN */", "shutdown", 1)]
    [InlineData("SELECT 1 /*T![a$b,\u00e9] + ' */ ; DROP TABLE t; -- '", "drop", 1)]
    // The text that a PREPARE literal holds is read for both kinds of server too, also where only its unescaped form names the feature.
    [InlineData("PREPARE s FROM '/*T![x] EXPLAIN */ DROP TABLE t'; EXECUTE s", "drop", 1)]
    [InlineData("PREPARE s FROM '/*T!\\[x] EXPLAIN */ DROP TABLE t'; EXECUTE s", "drop", 1)]
    [InlineData("PREPARE s FROM '/\\*T![x] EXPLAIN */ DROP TABLE t'; EXECUTE s", "drop", 1)]
    [InlineData("DELIMITER prompt\nprompt SELECT 'x\n' ; SHUTDOWN; -- '", "shutdown", 3)]
    public void And_on_tidb(string text, string rule, int line) =>
        Assert.Equal(line, Assert.Single(TiDb.Classify(text).Destructive, f => f.Rule == rule).Line);

    /// <summary>What a history entry keeps is masked with TiDB's comments as code and as comments, also in a text that no server runs.</summary>
    [Theory]
    [InlineData("/*T! don't run twice */ BACKUP DATABASE d TO 's3://b/k?access-key=AK&secret-access-key=made-up-key'")]
    [InlineData("/*T! 'x */ SET GLOBAL tidb_cloud_storage_uri = 's3://b/k?access-key=AK&secret-access-key=made-up-key'")]
    [InlineData("/*T![x] ' */ CREATE USER u IDENTIFIED /*T! BY 'made-up-key' */")]
    [InlineData("/*T! don't */ CREATE USER u IDENTIFIED BY 'made-up-key'")]
    public void A_secret_behind_a_tidb_comment_is_masked(string text)
    {
        var r = TiDb.RedactSecrets(text);
        Assert.DoesNotContain("made-up-key", r.Text);
        Assert.Contains(r.Secrets, s => s.Contains("made-up-key", StringComparison.Ordinal));
    }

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

    /// <summary>A plan sends each statement by itself too, behind an EXPLAIN.</summary>
    [Theory]
    [InlineData("DELIMITER prompt\nSELECT 1 prompt SELECT 'x\n' ; DROP TABLE t; -- '", MySqlPlans.DelimiterRefusal)]
    [InlineData("DELIMITER prompt\nprompt SELECT 'x\n' ; DROP TABLE t; -- '", MySqlPlans.DelimiterRefusal)]
    [InlineData("SELECT 1 /*M! + ' /* */ ; DROP TABLE t; -- ' */", MySqlPlans.ReadingRefusal)]
    [InlineData("DELIMITER $$\nSELECT 1$$\nSELECT 2$$", null)]
    [InlineData("SELECT 1;\nSELECT 2 /* ; */;", null)]
    public void A_plan_reads_each_statement_as_it_is_sent(string text, string? refusal)
    {
        Assert.Equal(refusal, new MySqlPlans().Refusal(text, PlanMode.Estimated));
        Assert.Equal(refusal, new MySqlPlans().Refusal(text, PlanMode.Actual));
        Assert.Equal(refusal, new TiDbPlans().Refusal(text, PlanMode.Estimated));
    }

    /// <summary>TiDB runs what is in its comment, so a text gets no plan when any reading of a statement as it is sent shows one.</summary>
    [Theory]
    [InlineData("DELIMITER prompt\nSELECT 1 prompt SELECT 'x\n' /*T! ; UPDATE t SET a = 1 WHERE id = 1; SELECT 1 */ , 'y'")]
    [InlineData("SELECT 'x\\' /*T! ; UPDATE t SET a = 1 WHERE id = 1; SELECT 1 */ , 'y\\', 'z'")]
    [InlineData("SELECT \"'\" /*T! ; UPDATE t SET a = 1 WHERE id = 1; SELECT 1 */ , '\"'")]
    public void A_plan_on_tidb_sees_every_executable_comment(string text)
    {
        Assert.Equal(TiDbPlans.CommentRefusal, new TiDbPlans().Refusal(text, PlanMode.Estimated));
        Assert.Equal(TiDbPlans.CommentRefusal, new TiDbPlans().Refusal(text, PlanMode.Actual));
    }

    /// <summary>A compared query runs inside "SELECT … FROM (…)": one statement to the server, not only to the script.</summary>
    [Theory]
    [InlineData("DELIMITER prompt\nprompt SELECT 'x\n' ) x; DROP TABLE t; -- '")]
    [InlineData("DELIMITER $$\nSELECT 1) x; DROP TABLE t; -- $$")]
    public void A_compared_query_is_one_statement_to_the_server(string text) =>
        Assert.Equal("A compared query must be exactly one statement.", new MySqlDataCompare().QueryRefusal(text));

    [Fact]
    public void A_compared_query_may_end_with_semicolons()
    {
        Assert.Null(new MySqlDataCompare().QueryRefusal("DELIMITER $$\nSELECT 1; $$"));
        Assert.Equal("The query is empty.", new MySqlDataCompare().QueryRefusal("DELIMITER $$\n; ; $$"));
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
        const string trigger = "DELIMITER ;;\n/*!50003 CREATE*/ /*!50017 DEFINER=`a`@`b`*/ /*!50003 TRIGGER g BEFORE INSERT ON t FOR EACH ROW BEGIN SET NEW.end = 1; SET NEW.x = 1; END */;;";
        Assert.Empty(My.Classify(trigger).Destructive);
    }
}
