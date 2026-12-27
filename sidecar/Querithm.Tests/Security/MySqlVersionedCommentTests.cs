using System.Runtime.CompilerServices;
using Querithm.Contract.Providers;
using Querithm.Intelligence.MySql;

namespace Querithm.Tests.Security;

/// <summary>
/// The text a batch sends for an executable comment (<c>/*!NNNNN … */</c>, <c>/*M! … */</c>, TiDB's <c>/*T! … */</c>)
/// keeps the comment's marks: without them <c>/*!99999 DROP TABLE t */</c> ran as a DROP on servers that skip it, and a
/// mysqldump line of several such comments was sent with half a pair of marks.
/// </summary>
public class MySqlVersionedCommentTests
{
    static readonly MySqlLanguageService My = new();
    static readonly TiDbLanguageService TiDb = new();

    static string[] Sent(IDialectService language, string text) =>
        language.Classify(text).Batches.Select(b => text.Substring(b.StartOffset, b.Length)).ToArray();

    [Fact]
    public void A_reading_can_be_written_into_a_message() => // a property that gives a mode again was printed without end
        Assert.Contains("TiDb = True", new MySqlLexMode(TiDb: true).ToString());

    internal static string Dump(string name, [CallerFilePath] string here = "") =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(here)!, "..", "MySqlDumps", name)).ReplaceLineEndings("\n");

    [Theory]
    [InlineData("/*!99999 DROP TABLE t */;", "/*!99999 DROP TABLE t */")]
    [InlineData("/*!99999 DROP TABLE t */", "/*!99999 DROP TABLE t */")]
    [InlineData("/*M! DROP TABLE t */;", "/*M! DROP TABLE t */")]
    [InlineData("/*M!100616 SET NOTE_VERBOSITY=0 */;", "/*M!100616 SET NOTE_VERBOSITY=0 */")]
    [InlineData("/*! DROP TABLE t */;", "/*! DROP TABLE t */")]
    [InlineData("/*!50001 CREATE ALGORITHM=UNDEFINED */\n/*!50013 SQL SECURITY DEFINER */\n/*!50001 VIEW v AS SELECT 1 */;",
        "/*!50001 CREATE ALGORITHM=UNDEFINED */\n/*!50013 SQL SECURITY DEFINER */\n/*!50001 VIEW v AS SELECT 1 */")]
    [InlineData("DELIMITER ;;\n/*!50003 CREATE*/ /*!50017 DEFINER=`a`@`b`*/ /*!50003 TRIGGER g AFTER INSERT ON t FOR EACH ROW BEGIN /* why; */ SET @a = 1; END */;;\nDELIMITER ;",
        "/*!50003 CREATE*/ /*!50017 DEFINER=`a`@`b`*/ /*!50003 TRIGGER g AFTER INSERT ON t FOR EACH ROW BEGIN /* why; */ SET @a = 1; END */")]
    [InlineData("CREATE DATABASE d /*!40100 DEFAULT CHARACTER SET utf8mb4 */ /*!80016 DEFAULT ENCRYPTION='N' */;",
        "CREATE DATABASE d /*!40100 DEFAULT CHARACTER SET utf8mb4 */ /*!80016 DEFAULT ENCRYPTION='N' */")]
    [InlineData("/*!99999 EXPLAIN */ DELETE FROM t WHERE id = 1;", "/*!99999 EXPLAIN */ DELETE FROM t WHERE id = 1")]
    [InlineData("/*!50000 /*!99999 SELECT */ 1 */;", "/*!50000 /*!99999 SELECT */ 1 */")]
    // Marks with no code between them, plain comments and hints are left out as before.
    [InlineData("-- a\n/* b */ /*!50000 */ SELECT /*!40001 SQL_NO_CACHE */ 1 /* c */ /*!99999 */;", "SELECT /*!40001 SQL_NO_CACHE */ 1")]
    // The next statement's comment is not this one's.
    [InlineData("SELECT 1;\n/*!50001 SELECT 2 */;\nSELECT 3", "SELECT 1", "/*!50001 SELECT 2 */", "SELECT 3")]
    // Runs on every server: the marks change nothing, and each statement is one of its own.
    [InlineData("/*! SELECT 1; SELECT 2 */", "SELECT 1", "SELECT 2")]
    [InlineData("/*!40101 SET @a = 1; SET @b = 2 */;", "SET @a = 1", "SET @b = 2")]
    public void A_batch_keeps_the_marks_around_its_first_and_last_code(string text, params string[] sent)
    {
        Assert.Equal(sent, Sent(My, text));
        Assert.Null(My.Classify(text).Refusal);
    }

    [Theory]
    [InlineData("/*T! DROP TABLE t */;", "/*T! DROP TABLE t */")]
    [InlineData("/*T![placement] ALTER TABLE t PLACEMENT POLICY p */;", "/*T![placement] ALTER TABLE t PLACEMENT POLICY p */")]
    [InlineData("CREATE TABLE t (id INT) /*T! SHARD_ROW_ID_BITS=4 */;", "CREATE TABLE t (id INT) /*T! SHARD_ROW_ID_BITS=4 */")]
    [InlineData("/*M! DROP TABLE t */;", "/*M! DROP TABLE t */")]
    [InlineData("/*!99999 SELECT 1; SELECT 2 */", "SELECT 1", "SELECT 2")] // TiDB runs it whatever the version
    public void On_tidb_too(string text, params string[] sent)
    {
        Assert.Equal(sent, Sent(TiDb, text));
        Assert.Null(TiDb.Classify(text).Refusal);
    }

    /// <summary>The marks cannot go with a part of the comment, so what a server may skip would run everywhere: refused, with what to write instead.</summary>
    [Theory]
    [InlineData("/*!99999 SELECT 1; DROP TABLE t; */")]
    [InlineData("SELECT 1 /*!99999 ; DROP TABLE t */")]
    [InlineData("/*M! SELECT 1; DROP TABLE t */;")]
    [InlineData("/*!99999 DROP TABLE t; */")]
    [InlineData("/*!99999 DROP TABLE t")]
    [InlineData("/*!80000 SELECT 1; */ /*!80000 SELECT 2 */;")]
    public void A_gated_comment_that_a_delimiter_cuts_is_refused(string text)
    {
        var c = My.Classify(text);
        Assert.Contains("Give each statement its own comment", c.Refusal);
        Assert.Contains("Give each statement its own comment", TiDb.Classify(text.Replace("/*!80000", "/*T![x]").Replace("/*!99999", "/*T![x]")).Refusal);
    }

    /// <summary>
    /// In the script the first "*/" ends the comment and the DROP is in a string. Sent on its own the statement holds another
    /// comment, and the DROP runs.
    /// </summary>
    [Theory]
    [InlineData("/*!40101 SELECT 1; SELECT 2*/* ' */ 3; DROP TABLE t; -- '")]
    [InlineData("/*! SELECT 1; SELECT 2*/* ' */ 3; DROP TABLE t; -- '")]
    [InlineData("SELECT 1 /*! , 2; SELECT 3 */")]
    public void One_mark_between_the_code_of_a_statement_is_refused(string text)
    {
        Assert.Contains("Give each statement its own comment", My.Classify(text).Refusal);
        Assert.Contains("Give each statement its own comment", TiDb.Classify(text.Replace("/*!40101", "/*!80000")).Refusal);
    }

    /// <summary>TiDB runs /*!80000 whatever its version, so nothing here is cut off, whatever other comment the script has.</summary>
    [Fact]
    public void A_tidb_comment_elsewhere_refuses_nothing() =>
        Assert.Null(TiDb.Classify("/*!80000 SELECT 1; SELECT 2 */; CREATE TABLE t (id INT) /*T! SHARD_ROW_ID_BITS=4 */").Refusal);

    [Fact]
    public void A_prepared_text_is_sent_whole_and_not_refused() =>
        Assert.Null(My.Classify("PREPARE s FROM '/*!50000 SELECT 1; */';").Refusal);

    /// <summary>The question is still asked, whichever servers skip the comment.</summary>
    [Theory]
    [InlineData("/*!99999 DROP TABLE t */;")]
    [InlineData("/*M! DROP TABLE t */;")]
    [InlineData("/*!99999 SELECT 1; DROP TABLE t; */")]
    public void The_destructive_question_stays(string text)
    {
        Assert.Contains(My.Classify(text).Destructive, f => f.Rule == "drop");
        Assert.Contains(TiDb.Classify(text).Destructive, f => f.Rule == "drop");
    }

    /// <summary>A file of mysqldump 8.4 and one of mariadb-dump 11.8, each with a view, a trigger and a procedure.</summary>
    [Theory]
    [InlineData("mysql84.sql")]
    [InlineData("mariadb118.sql")]
    public void Every_statement_of_a_dump_is_sent_with_whole_pairs_of_marks(string name)
    {
        var dump = Dump(name);
        var c = My.Classify(dump);
        Assert.Null(c.Refusal);
        var sent = Sent(My, dump);
        foreach (var text in sent)
        {
            var state = new MySqlTokenizer.LexState();
            var least = 0;
            foreach (var _ in MySqlTokenizer.Lex(text, 0, 1, MySqlLexMode.Default, state)) least = Math.Min(least, state.InExecutable);
            Assert.True(state.InExecutable == 0 && least == 0 && MySqlSplitter.Split(text, delimiter: ";;").Count == 1, text);
        }
        Assert.Contains(sent, s => s.StartsWith("/*!50003 CREATE*/ /*!50017 DEFINER=", StringComparison.Ordinal) && s.EndsWith("*/", StringComparison.Ordinal));
        Assert.Contains(sent, s => s.StartsWith("/*!50001 CREATE ALGORITHM=UNDEFINED */", StringComparison.Ordinal) && s.EndsWith("*/", StringComparison.Ordinal));
        // Every code character of the file is in a batch: outside them stand comments, delimiters and DELIMITER lines only.
        Assert.Equal(MySqlSplitter.Split(dump).Sum(s => s.Tokens.Count(t => !t.IsTrivia)),
            sent.Sum(s => MySqlTokenizer.Tokenize(s).Count(t => !t.IsTrivia)));
    }
}
