using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Providers.Cassandra;
using Querithm.Providers.ClickHouse;
using Querithm.Providers.DuckDb;
using Querithm.Providers.MySql;
using Querithm.Providers.Oracle;
using Querithm.Providers.Postgres;
using Querithm.Providers.Postgres.CockroachDb;
using Querithm.Providers.Sqlite;
using Querithm.Providers.SqlServer;

namespace Querithm.Tests;

/// <summary>
/// <see cref="IDbProvider.MovesTables"/> on every engine: which table names a later statement of a run takes from a table or gives to another.
/// A name too many costs an edit, a missed one may write to another table than the rows came from.
/// </summary>
public sealed class TableMovesTests
{
    static IDbProvider Provider(string engine) => engine switch
    {
        "mssql" => new SqlServerProvider(), "pg" => new PostgresProvider(), "cockroach" => new CockroachDbProvider(), "mysql" => new MySqlProvider(), "tidb" => new TiDbProvider(),
        "oracle" => new OracleProvider(), "sqlite" => new SqliteProvider(), "duckdb" => new DuckDbProvider(), "clickhouse" => new ClickHouseProvider(), "cassandra" => new CassandraProvider(), _ => throw new ArgumentException(engine),
    };

    /// <summary>"a, s.b" for names, "*" for any, a word for each thing it does to a transaction, "before(…)" for what stands before the result, "since(…)" for what stands behind a ROLLBACK that surely ran, "" for nothing.</summary>
    static string Said(TableMoves m) => string.Join(", ", m.Names.Select(n => n.Schema == null ? n.Name : $"{n.Schema}.{n.Name}").Concat(m.Any ? ["*"] : []).Concat(m.Own ? ["own"] : [])
        .Concat(m.Undone ? ["undone"] : []).Concat(m.Settled ? ["settled"] : []).Concat(m.Begins ? ["begins"] : []).Concat(m.Commits ? ["commits"] : []).Concat(m.Implicit ? ["implicit"] : []).Concat(m.Explicit ? ["explicit"] : []).Concat(m.Skips ? ["skips"] : []).Concat(m.Before is { } b ? [$"before({Said(b)})"] : [])
        .Concat(m.Since is { } s ? [$"since({Said(s)})"] : []));

    static readonly string[] ByName = ["mysql", "tidb", "oracle", "sqlite", "duckdb"];

    public static TheoryData<string, string, string> Statements()
    {
        var data = new TheoryData<string, string, string>();
        void Add(string engines, string sql, string said)
        {
            foreach (var e in engines == "all" ? ByName : engines.Split(' ')) data.Add(e, sql, said);
        }
        // Rows only, or something else than a table.
        foreach (var sql in new[]
        {
            "SELECT * FROM emp", "  -- rename emp\nselect 'DROP TABLE emp' from emp", "(SELECT id FROM emp)", "WITH x AS (SELECT 1 AS a) SELECT * FROM x", "INSERT INTO emp SELECT * FROM emp_old", "UPDATE emp SET name = 'rename'",
            "DELETE FROM emp", "CREATE INDEX i ON emp (id)", "CREATE UNIQUE INDEX i ON emp (id)", "DROP INDEX i", "ALTER TABLE emp ADD c INT", "ALTER TABLE emp ADD COLUMN \"rename\" INT", "", "  ;  ", "-- nothing",
        }) Add("all", sql, "");
        Add("mysql tidb oracle", "ROLLBACK", ""); // DDL is committed there
        Add("sqlite duckdb", "ROLLBACK", "undone, settled");
        Add("sqlite duckdb", "/* x */ rollback transaction;", "undone, settled");
        Add("sqlite duckdb", "ROLLBACK TO SAVEPOINT a", "undone");
        Add("duckdb", "ABORT", "undone, settled");
        Add("all", "COMMIT", "settled, commits");
        Add("mysql tidb sqlite duckdb", "BEGIN", "settled, begins");
        Add("sqlite duckdb", "BEGIN TRANSACTION", "settled, begins");
        Add("mysql tidb", "START TRANSACTION READ ONLY", "settled, begins");
        Add("sqlite", "SAVEPOINT a", "begins"); // outside a transaction it is a BEGIN
        Add("sqlite", "RELEASE a", "");

        // Later runs on the connection begin transactions by themselves then.
        Add("mysql tidb", "SET autocommit = 0", "implicit");
        Add("mysql tidb", "/*!40101 SET @a = 1, @@session.autocommit = OFF */", "*, implicit");
        Add("mysql tidb", "SET autocommit = 1", "explicit");
        Add("mysql tidb", "SELECT 'SET autocommit = 0' AS autocommit", "");

        Add("all", "CREATE TABLE emp (id INT)", "emp");
        Add("all", "CREATE TABLE emp_copy AS SELECT * FROM emp", "emp_copy");
        Add("mysql tidb oracle sqlite", "create /* x */ table \n s2 . Emp (id int);", "s2.Emp");
        Add("duckdb", "create /* x */ table \n s2 . Emp (id int);", "Emp"); // without metadata s2 may be the file
        Add("mysql tidb sqlite duckdb oracle", "CREATE TABLE IF NOT EXISTS emp (id INT)", "emp");
        Add("all", "CREATE VIEW emp AS SELECT * FROM emp_old", "emp");
        Add("sqlite duckdb oracle", "CREATE TABLE \"we.ird \"\"q\" (id INT)", "we.ird \"q");
        Add("mysql tidb sqlite", "CREATE TABLE `db`.`em``p` (id INT)", "db.em`p");
        Add("sqlite", "CREATE TABLE [main].[emp] (id INT)", "main.emp");
        Add("sqlite duckdb", "CREATE TEMP TABLE emp (id INT)", "emp, own");
        Add("duckdb", "CREATE OR REPLACE TEMP TABLE emp AS SELECT 1", "emp, own");
        Add("sqlite", "CREATE TEMP VIEW emp AS SELECT 1", "emp, own");
        Add("mysql", "CREATE TEMPORARY TABLE emp (id INT); DROP TEMPORARY TABLE IF EXISTS b, c", "emp, b, c, own");
        Add("mysql", "CREATE TEMPORARY TABLE emp (id INT); DROP TABLE emp", "emp, emp");
        Add("oracle", "CREATE GLOBAL TEMPORARY TABLE emp (id INT)", "emp");
        Add("oracle duckdb mysql", "CREATE OR REPLACE VIEW emp AS SELECT 1 AS a", "emp");
        Add("oracle", "CREATE OR REPLACE PUBLIC SYNONYM emp FOR hr.emp", "emp");
        Add("oracle", "CREATE SCHEMA AUTHORIZATION me CREATE TABLE emp (id INT)", "*");
        Add("duckdb", "CREATE SCHEMA s2", "");
        Add("mysql", "CREATE ALGORITHM = MERGE DEFINER = CURRENT_USER() SQL SECURITY INVOKER VIEW emp AS SELECT 1", "emp");
        Add("sqlite", "CREATE TABLE 'emp' (id INT)", "emp"); // SQLite takes the string for a name
        Add("sqlite", "ALTER TABLE main.'e''mp' RENAME TO 'emp_old'", "main.e'mp, emp_old");
        Add("sqlite", "DROP TABLE IF EXISTS 'emp'", "emp");
        Add("mysql", "CREATE TABLE \"emp\" (id INT)", "emp"); // under ANSI_QUOTES
        Add("mysql", "RENAME TABLE \"emp\" TO \"emp_old\", \"emp_new\" TO \"emp\"", "emp, emp_old, emp_new, emp");
        Add("sqlite", "CREATE TRIGGER t AFTER INSERT ON emp BEGIN DELETE FROM emp; DROP_NOT; END", "");
        Add("mysql", "CREATE PROCEDURE p() BEGIN DROP TABLE emp; CREATE TABLE emp (id INT); END", "");
        Add("oracle", "CREATE OR REPLACE PROCEDURE p IS BEGIN DELETE FROM emp; COMMIT; END;", "");
        Add("duckdb", "CREATE MACRO m() AS TABLE SELECT * FROM emp", "");

        Add("all", "DROP TABLE emp", "emp");
        Add("mysql tidb sqlite", "DROP TABLE IF EXISTS a.emp", "a.emp");
        Add("mysql tidb", "DROP TABLE IF EXISTS emp, `x`.dept CASCADE", "emp, x.dept");
        Add("oracle", "DROP TABLE emp CASCADE CONSTRAINTS PURGE", "emp");
        Add("all", "DROP VIEW emp", "emp");
        Add("oracle", "DROP PUBLIC SYNONYM emp", "emp");
        Add("all", "ALTER TABLE emp RENAME TO emp_old", "emp, emp_old");
        Add("all", "ALTER TABLE emp RENAME COLUMN a TO b", "emp, a, b"); // the column's name means another one now
        Add("mysql", "ALTER TABLE emp CHANGE a b INT", "emp, a, b, INT");
        Add("mysql oracle", "ALTER TABLE emp EXCHANGE PARTITION p WITH TABLE other", "emp, p, other");
        Add("mysql tidb", "RENAME TABLE emp TO db2.emp_old, emp_new TO emp", "emp, db2.emp_old, emp_new, emp");
        Add("oracle", "RENAME emp TO emp_old", "emp, emp_old");
        // A table named like a word of the grammar, where only a name can stand.
        Add("all", "DROP TABLE exchange", "exchange");
        Add("mysql tidb sqlite duckdb", "DROP TABLE IF EXISTS exchange", "exchange");
        Add("mysql tidb", "DROP TABLE a, validation", "a, validation");
        Add("all", "ALTER TABLE exchange RENAME TO force", "exchange, force");
        Add("mysql tidb", "RENAME TABLE exchange TO x, validation TO exchange", "exchange, x, validation, exchange");
        Add("oracle", "RENAME exchange TO validation", "exchange, validation");

        // What may run anything.
        Add("mysql tidb oracle duckdb", "CALL p()", "*");
        Add("mysql tidb", "EXECUTE s", "*");
        Add("duckdb", "EXECUTE s", "*");
        Add("duckdb", "IMPORT DATABASE 'x'", "*");
        Add("duckdb", "EXPLAIN ANALYZE CREATE TABLE emp AS SELECT 1", "*");
        Add("duckdb", "EXPLAIN ANALYZE SELECT * FROM emp", "");
        Add("mysql", "/*!50001 DROP TABLE emp */", "*");
        Add("mysql", "BEGIN NOT ATOMIC DROP TABLE emp; END", "*");
        Add("mysql", "SET STATEMENT max_statement_time = 1 FOR DROP TABLE emp", "*");
        Add("mysql tidb duckdb", "SET x = 1", "");
        Add("oracle", "BEGIN EXECUTE IMMEDIATE 'DROP TABLE emp'; END;", "*");
        Add("oracle", "DECLARE x INT; BEGIN NULL; END;", "*");
        Add("oracle", "WITH FUNCTION f RETURN INT IS BEGIN RETURN 1; END; SELECT f FROM dual", "*");
        // Several statements in one batch (a DELIMITER was set).
        Add("mysql", "SELECT 1; DROP TABLE emp; CREATE TABLE emp (id INT)", "emp, emp");
        Add("mysql", "SELECT ';' FROM emp", "");
        Add("mysql", "INSERT INTO emp VALUES (1, 'a; b')", "");
        Add("mysql", "INSERT INTO emp VALUES (1, 'a; b'); DROP TABLE emp", "emp");
        Add("mysql", "CREATE INDEX i ON emp (id); DROP TABLE emp", "emp");
        Add("mysql", "CREATE PROCEDURE p() SELECT 1; DROP TABLE emp", "emp");
        Add("mysql", "CREATE PROCEDURE p() lbl: BEGIN DECLARE a INT; CALL q(); END lbl", "");
        Add("oracle", "CREATE PACKAGE p AS PROCEDURE a; END p;", "");

        // A batch of SQL Server is read as a whole.
        Add("mssql", "SELECT * FROM emp", "");
        Add("mssql", "INSERT INTO emp SELECT * FROM x; MERGE INTO emp USING x ON 1 = 1 WHEN MATCHED THEN DELETE; CREATE INDEX i ON emp (id); ALTER TABLE emp ADD c INT", "");
        Add("mssql", "CREATE TABLE dbo.emp (id INT); CREATE TABLE #emp (id INT); SELECT * INTO [s 2].[e]]mp] FROM emp", "dbo.emp, s 2.e]mp");
        Add("mssql", "DROP TABLE IF EXISTS dbo.emp, other..dept, #t; CREATE SYNONYM s FOR x; CREATE OR ALTER VIEW v AS SELECT 1 AS a", "dbo.emp, dept, s, v");
        Add("mssql", "SELECT 1; EXEC sp_rename 'emp', 'old'", "*");
        Add("mssql", "sp_rename 'emp', 'old'", "*");
        Add("mssql", "ALTER SCHEMA b TRANSFER a.emp", "*");
        Add("mssql", "GRANT EXECUTE ON p TO u; EXECUTE AS USER = 'u'", "");
        Add("mssql", "CREATE PROCEDURE p AS DROP TABLE emp; EXEC q", "");
        Add("mssql", "BEGIN TRAN; DROP TABLE emp; ROLLBACK", "emp, undone, begins, since()");
        Add("mssql", "EXEC p; ROLLBACK", "*, undone, since()");
        Add("mssql", "p; DROP TABLE emp; ROLLBACK", "emp, *, undone, since()");
        // Fourth review: which ROLLBACK surely ends all that is open, and what stands behind it.
        Add("mssql", "BEGIN TRAN; EXEC p; ROLLBACK TRANSACTION; BEGIN TRAN; DROP TABLE emp; COMMIT", "emp, *, undone, begins, commits, since(emp, begins, commits)");
        Add("mssql", "DROP TABLE IF EXISTS emp; BEGIN ROLLBACK WORK END SELECT 1 AS a", "emp, undone, since()");
        Add("mssql", "EXEC p; ROLLBACK TRAN SELECT 1 AS a", "*, undone, since()");
        Add("mssql", "BEGIN TRAN\nEXEC p\nROLLBACK\nSET NOCOUNT OFF", "*, undone, begins, since()");
        Add("mssql", "EXEC p ROLLBACK TRANSACTION IF 1 = 1 EXEC q", "*, undone, since(*)");
        Add("mssql", "EXEC p ROLLBACK TRANSACTION first", "*, undone"); // a word of the grammar that may be a name
        Add("mssql", "ROLLBACK; EXEC p; ROLLBACK TRAN a", "*, undone, since(*, undone)"); // a may be a savepoint
        Add("mssql", "EXEC p; ROLLBACK TRAN @a", "*, undone");
        Add("mssql", "EXEC p; ROLLBACK TRAN [a]", "*, undone");
        Add("mssql", "EXEC p; IF @@TRANCOUNT > 0 ROLLBACK", "*, undone");
        Add("mssql", "IF EXISTS (SELECT 1 FROM emp) EXEC p; ROLLBACK", "*, undone");
        Add("mssql", "EXEC p; WHILE 1 = 0 ROLLBACK", "*, undone");
        Add("mssql", "EXEC p; RETURN; ROLLBACK", "*, undone");
        // Fifth review: a ROLLBACK that the server passes over, or that is a word of a text over several lines (QUOTED_IDENTIFIER OFF).
        foreach (var set in new[] { "NOEXEC", "PARSEONLY", "FMTONLY", "SHOWPLAN_ALL", "SHOWPLAN_TEXT", "NOCOUNT, SHOWPLAN_XML" })
        {
            Add("mssql", $"SET {set} ON", "skips");
            Add("mssql", $"SET {set} OFF", "");
        }
        Add("mssql", "ROLLBACK; SET PARSEONLY ON", "undone, skips"); // it acts while the batch is parsed
        Add("mssql", "PRINT \"to undo it:\nROLLBACK;\n\"", "undone");
        Add("mssql", "PRINT \"to undo it\"\"\nROLLBACK;\n\"", "undone");
        // Behind such a text, or a name in brackets that goes over the line's end, nothing is known: only which words are there.
        Add("mssql", "SELECT 1 AS [a\nb's]; SET NOEXEC ON", "skips");
        Add("mssql", "SELECT 1 AS [a\nb]; BEGIN /* x */ TRAN; ALTER SCHEMA b TRANSFER a.emp; COMMIT", "*, begins, commits");
        // A number and a word: 0xINTO is 0x and INTO, but 0xDROP is 0xD and ROP.
        foreach (var number in new[] { "1", "1e", "$1" }) Add("mssql", $"SELECT 1 AS [a\nb], {number}DROP TABLE emp", "*");
        foreach (var number in new[] { "1", "0x", "0xAB" }) Add("mssql", $"SELECT 1 AS [a\nb], {number}INTO emp FROM x", "*");
        Add("mssql", "SELECT 1 AS [a\nb], a1DROP, @1DROP FROM x", "");
        // Tenth review: a number with its point before the exponent, or with none in front of it. a1.eDROP is a column.
        foreach (var number in new[] { "1.", "1.e", "1.e5", "1.E", "1.e+5", ".5e", "12.34e5", "$1.e" }) Add("mssql", $"SELECT 1 AS [a\nb], {number}DROP TABLE emp", "*");
        foreach (var number in new[] { "1.e", "1.e5" }) Add("mssql", $"SELECT 1 AS [a\nb], {number}COMMIT", "commits");
        Add("mssql", "SELECT 1 AS [a\nb], a1.eDROP, t.e5DROP, x..e1COMMIT, a1.1.eDROPS FROM x", "");
        Add("mssql", "SELECT 1 AS [a\nb], 0xDROP, 1_COMMIT -- 2024_commit", "");
        Add("mssql", "sp_rename [a\nb], 'old'; COMMIT", "*, commits");
        // Seventh review: words that only hold one of them, in a column's header over two lines, say nothing.
        Add("mssql", "SELECT TransactionId AS [Txn\nno], drop_date, @into FROM app.pay -- transport", "");
        Add("mssql", "SELECT id AS [Transaction\nno] FROM app.pay", "");
        Add("mssql", "PRINT \"x\nisn't\"; DROP TABLE emp; CREATE TABLE emp (id INT)", "*");
        Add("mssql", "PRINT \"a\nb\"", "");
        Add("mssql", "CREATE PROCEDURE p AS PRINT \"a\nb\"; EXEC q", "");
        Add("mssql", "SELECT \"a\"\"\", [b]\nFROM \"emp\"\nROLLBACK", "undone, since()");
        // The permission to make a routine is no routine, whose body would be the rest of the batch.
        Add("mssql", "GRANT CREATE PROCEDURE TO u; DROP TABLE emp; BEGIN TRAN; COMMIT", "emp, begins, commits");
        Add("mssql", "REVOKE CREATE TABLE, CREATE FUNCTION FROM u; EXEC p", "*");
        Add("mssql", "/* x */ ; CREATE OR ALTER PROC p AS DROP TABLE emp; EXEC q", "");
        // Rows that go into a table that is there already.
        Add("mssql", "INSERT TOP (5) INTO emp SELECT * FROM x; UPDATE emp SET a = 1 OUTPUT inserted.id INTO log_emp; DELETE emp OUTPUT deleted.id INTO log_emp", "");
        Add("mssql", "SELECT id, (SELECT COUNT(*) FROM a INNER MERGE JOIN b ON a.id = b.id) AS n INTO emp FROM x", "emp");
        Add("mssql", "SELECT {fn INSERT('abc', 1, 1, 'x')} AS a INTO emp FROM x", "emp");
        Add("mssql", "MERGE INTO emp USING (SELECT * FROM x) s ON 1 = 0 WHEN NOT MATCHED THEN INSERT (a) VALUES (s.a) OUTPUT inserted.id INTO log_emp;", "");
        // Eighth review: words of the lexer's list that T-SQL lets a schema or a procedure have as its name.
        foreach (var call in new[] { "source.load_emp 1", "target.load_emp", "Type.p", "local.p", "First 1", "..load_emp 1", "; ...p" }) Add("mssql", call, "*");
        Add("mssql", "ENABLE TRIGGER t ON emp", "");
        // Tenth review: statements that begin with no reserved word, and a label. The server takes none of these words for a procedure's name.
        foreach (var statement in new[] { "MOVE CONVERSATION @h TO @g", "GET CONVERSATION GROUP @g FROM q", "SEND ON CONVERSATION @h MESSAGE TYPE m", "RECONFIGURE", "RECONFIGURE WITH OVERRIDE", "RECEIVE TOP (1) * FROM q", "receive a FROM q", "again: SELECT 1 AS a", "; [again] : SELECT 1 AS a" })
            Add("mssql", statement, "");
        foreach (var call in new[] { "again 1", "reconfigure_all", "conversation.p", "[receive] 1", "again" }) Add("mssql", call, "*");
        Add("mssql", "END CONVERSATION @h", "");
        // Ninth review: the rows of OUTPUT go into a table that is there, whatever was selected before it.
        Add("mssql", "UPDATE t SET a = (SELECT MAX(b) FROM x) OUTPUT inserted.id INTO log_emp FROM t", "");
        Add("mssql", "MERGE INTO t USING x ON 1 = 0 WHEN NOT MATCHED THEN INSERT (a) VALUES ((SELECT 1)) OUTPUT $action, inserted.id INTO log_emp;", "");
        Add("mssql", "SELECT * FROM a fn UPDATE emp SET a = 1 OUTPUT 1 INTO log_emp", "");
        // Tenth review: whichever way the clause names its rows. An INTO is a SELECT's where that SELECT is not in parentheses of its own.
        foreach (var output in new[] { "[inserted].id", "GETDATE(), inserted.id", "\"inserted\".id, 1", "(SELECT 1), inserted.id", "@a" })
            Add("mssql", $"UPDATE t SET a = (SELECT MAX(b) FROM x) OUTPUT {output} INTO log_emp FROM t", "");
        Add("mssql", "INSERT INTO t (a) OUTPUT [inserted].id INTO log_emp VALUES ((SELECT 1)); SELECT (SELECT 1) AS a, (b) INTO emp FROM (SELECT 1 AS b) x", "emp");
        Add("mssql", "IF EXISTS (SELECT 1) SELECT id INTO emp FROM x WHERE id IN (SELECT 1)", "emp");
        Add("mssql", "SELECT 1)) SELECT id INTO emp FROM x", "emp"); // not T-SQL: it only must not fail
        Add("mssql", "SELECT output INTO emp FROM x", "emp");
        Add("mssql", "SELECT output inserted INTO emp FROM x", "emp");
        Add("mssql", "WITH c AS (SELECT 1 AS a) SELECT a FROM c", "");
        Add("mssql", "INSERT INTO log_emp OUTPUT inserted.id INTO ids SELECT id FROM x; SELECT id INTO emp FROM x", "emp");
        Add("mssql", "BEGIN DISTRIBUTED TRANSACTION; COMMIT TRANSACTION", "begins, commits");
        Add("mssql", "SET IMPLICIT_TRANSACTIONS ON", "begins, implicit");
        Add("mssql", "SET ANSI_DEFAULTS, XACT_ABORT ON", "begins, implicit");
        Add("mssql", "SET IMPLICIT_TRANSACTIONS OFF", "explicit");
        Add("mssql", "SET XACT_ABORT ON; SET ANSI_DEFAULTS, IMPLICIT_TRANSACTIONS OFF; SET NOCOUNT ON", "explicit");
        Add("mssql", "IF @a = 1 SET IMPLICIT_TRANSACTIONS OFF", "");
        Add("mssql", "SET IMPLICIT_TRANSACTIONS ON; SET IMPLICIT_TRANSACTIONS OFF", "begins, implicit, explicit");
        Add("mysql", "SET SESSION autocommit = ON, @a = 1", "explicit");
        Add("mysql", "SET GLOBAL autocommit = 1", "");
        Add("mysql", "SET autocommit = @old", "implicit");
        // The COMMIT of an earlier transaction says nothing of the one behind it.
        Add("mssql", "BEGIN TRAN; COMMIT; BEGIN TRAN", "begins");
        Add("mssql", "BEGIN TRAN; COMMIT", "begins, commits");
        Add("mysql", "USE shop; RENAME TABLE a TO b, other.c TO d", "shop.a, shop.b, other.c, shop.d");
        Add("mysql", "DROP TABLE a; USE shop; DROP TABLE b; USE `x``y`; DROP TABLE c", "a, shop.b, x`y.c");
        Add("mssql", "SET IMPLICIT_TRANSACTIONS OFF; SET IMPLICIT_TRANSACTIONS ON", "begins, implicit");
        Add("mysql", "SIGNAL SQLSTATE '45000'", "");
        Add("mysql", "GET DIAGNOSTICS @a = ROW_COUNT", "");
        // A body that is made or altered does not run now.
        Add("mssql", "ALTER PROCEDURE p AS BEGIN TRAN; EXEC q; DROP TABLE emp; COMMIT; ROLLBACK", "");
        Add("mssql", "ALTER TRIGGER t ON emp AFTER INSERT AS DROP TABLE emp", "");
        Add("mssql", "SAVE TRAN a; BEGIN SELECT 1 AS a END", "");
        Add("mssql", "BEGIN TRY DROP TABLE emp; END TRY BEGIN CATCH ROLLBACK; END CATCH", "emp, undone");

        // The driver ties a result to its table by the server's own id, or nothing is edited there.
        Add("pg cockroach clickhouse cassandra", "DROP TABLE emp", "");
        return data;
    }

    [Theory, MemberData(nameof(Statements))]
    public void The_names_a_statement_moves(string engine, string sql, string said)
    {
        var provider = Provider(engine);
        Assert.Equal(said, Said(provider.MovesTables(sql, -1, null)));
        // Nothing follows a result where a batch is one statement.
        if (engine != "mssql") Assert.Equal("", Said(provider.MovesTables(sql, 0, null)));
    }

    [Fact]
    public void Ids_made_of_names_are_said_to_be()
    {
        foreach (var engine in new[] { "mysql", "tidb", "sqlite", "duckdb" }) Assert.True(Provider(engine).Traits.ObjectIdsAreNames, engine);
        foreach (var engine in new[] { "mssql", "pg", "cockroach", "oracle" }) Assert.False(Provider(engine).Traits.ObjectIdsAreNames, engine);
    }

    /// <summary>DuckDB: file.t is a table of the file's main, and which names are schemas only the metadata says.</summary>
    [Fact]
    public void Duckdb_a_word_that_is_no_schema_names_none()
    {
        var snapshot = new SchemaSnapshot { ProfileId = "p", Database = "shop", Fks = [], Objects = [new SnapObject { Id = 1, Schema = "main", Name = "emp", Kind = ObjectKind.Table }, new SnapObject { Id = 2, Schema = "s2", Name = "emp", Kind = ObjectKind.Table }] };
        foreach (var (sql, said) in new[] { ("DROP TABLE shop.emp", "emp"), ("DROP TABLE S2.emp", "S2.emp"), ("DROP TABLE shop.s2.emp", "s2.emp"), ("ALTER TABLE shop.emp RENAME TO emp_old", "emp, emp_old") })
            Assert.Equal(said, Said(new DuckDbProvider().MovesTables(sql, -1, snapshot)));
    }

    /// <summary>A batch too long to be read may do anything its words say.</summary>
    [Fact]
    public void Mssql_a_batch_too_long_to_be_read_is_not_known()
    {
        Assert.Equal("*, begins, implicit, skips", Said(new SqlServerProvider().MovesTables(new string(' ', 500_000) + "SET NOEXEC ON; SET IMPLICIT_TRANSACTIONS ON", -1, null)));
        var rows = "INSERT INTO emp VALUES (1);" + new string(' ', 500_000);
        Assert.Equal("*", Said(new SqlServerProvider().MovesTables(rows, -1, null)));
        Assert.Equal("*, undone, begins, commits", Said(new SqlServerProvider().MovesTables(rows + "BEGIN TRAN; COMMIT; ROLLBACK", -1, null)));
    }

    /// <summary>Fourth review: a procedure's name alone may only be a batch's first word, and a long comment before that word is no reason not to look for it.</summary>
    [Theory]
    [InlineData("BEGIN TRAN; UPDATE emp SET a = 1; SELECT id FROM emp; ROLLBACK", "undone, begins, since()")]
    [InlineData("sp_rename 'emp', 'old'", "*")]
    [InlineData("SELECT id FROM emp", "")]
    [InlineData("", "")]
    public void Mssql_a_long_comment_before_a_batch_hides_nothing(string batch, string said) =>
        Assert.Equal(said, Said(new SqlServerProvider().MovesTables($"/* {new string('x', 5_000)} */ {batch}", -1, null)));

    /// <summary>Fifth review: the first look at a batch ends at 4,096 characters, wherever that is.</summary>
    [Fact]
    public void Mssql_the_end_of_the_first_look_cuts_no_word()
    {
        for (var before = 4_080; before < 4_100; before++)
        {
            Assert.Equal("", Said(new SqlServerProvider().MovesTables(new string(' ', before) + "/* c */ CREATE PROCEDURE p AS EXEC q; ROLLBACK", -1, null)));
            Assert.Equal("*", Said(new SqlServerProvider().MovesTables(new string(' ', before) + "/* c */ sp_rename 'emp', 'old'", -1, null)));
            // Eighth review: past the limit it is not looked at again.
            foreach (var call in new[] { "DROP_rows 1", "Update_stats 1", "/* c */ sp_rename 'emp', 'old'", "-- c\nsp_rename 'emp', 'old'" })
                Assert.Equal("*", Said(new SqlServerProvider().MovesTables(new string(' ', before) + call + new string(' ', 500_000), -1, null)));
        }
    }

    /// <summary>MySQL: a ';' in the data of a long INSERT may be the end of a statement under a DELIMITER, and past the limit nobody looks.</summary>
    /// <summary>What counts the version of a SQLite file's schema up, without which another tab's grid took it for another program's work.</summary>
    [Theory]
    [InlineData("create index i on emp(name)", true)]
    [InlineData("/* x */ DROP TRIGGER t", true)]
    [InlineData("ALTER TABLE emp ADD COLUMN x", true)]
    [InlineData("ANALYZE", true)]
    [InlineData("VACUUM", true)]
    [InlineData("whatever", true)]
    [InlineData("INSERT INTO emp SELECT 'create'", false)]
    [InlineData("REINDEX", false)]
    [InlineData("CREATE TEMP TABLE a (b)", false)] // temp's own version (measured)
    [InlineData("CREATE TABLE Temp.a (b)", false)]
    [InlineData("DROP TABLE \"temp\".a", false)]
    [InlineData("CREATE TABLE temp_a (b)", true)]
    [InlineData("CREATE TABLE main.temp (b)", true)]
    [InlineData("EXPLAIN CREATE TABLE a (b)", false)]
    [InlineData("COMMIT", false)]
    public void Sqlite_what_changes_the_structure_is_known(string sql, bool changes) => Assert.Equal(changes, new SqliteProvider().MovesTables(sql, -1, null).Structure);

    [Fact]
    public void Mysql_a_batch_too_long_to_be_read_is_not_known()
    {
        string Insert(string data) => $"INSERT INTO emp VALUES (1, '{data}{new string('x', 500_000)}')";
        Assert.Equal("", Said(new MySqlProvider().MovesTables(Insert("a; b"), -1, null)));
        Assert.Equal("", Said(new MySqlProvider().MovesTables(Insert("create"), -1, null)));
        Assert.Equal("*", Said(new MySqlProvider().MovesTables(Insert("create; b"), -1, null)));
    }

    /// <summary>MySQL: under NO_BACKSLASH_ESCAPES a string ends at \', and what looks like its rest runs. The session's mode is not known here.</summary>
    [Theory]
    [InlineData(@"INSERT INTO log VALUES ('a\'); DROP TABLE emp; CREATE TABLE emp (id INT PRIMARY KEY, v VARCHAR(9) DEFAULT 'x')", "emp")]
    [InlineData(@"INSERT INTO log VALUES ('a\'); INSERT INTO log VALUES ('; DROP TABLE emp; SELECT ')", "emp")] // the other way round: run where \ escapes
    [InlineData(@"INSERT INTO log (""c\"") VALUES ('it\'s'); DROP TABLE emp; CREATE TABLE emp (id INT)", "emp")] // ANSI_QUOTES, and \ escapes in '…' only
    [InlineData(@"INSERT INTO log VALUES ('it\'s a; b\'s created'); CALL p()", "*")]
    [InlineData(@"INSERT INTO log VALUES ('it\'s'), ('that\'s created; fine')", "")] // read both ways, and nothing moves in either
    [InlineData(@"INSERT INTO log VALUES ('C:\dir; created')", "")]
    [InlineData(@"INSERT INTO log VALUES ('it\'s created; fine')", "*")] // prose that reads as a statement: the safe side, it costs an edit
    public void Mysql_a_backslash_before_a_quote_is_read_every_way(string batch, string said)
    {
        foreach (var engine in new[] { "mysql", "tidb" }) Assert.Equal(said, Said(Provider(engine).MovesTables(batch, -1, null)));
    }

    /// <summary>
    /// Second review: each result of a batch asks what stands behind it, and the whole batch was walked for each. It is read once: every
    /// result of a batch with many gets its own answer, and asking again for the same text object reads nothing.
    /// </summary>
    [Fact]
    public void Mssql_every_result_of_a_long_batch_gets_what_stands_behind_it()
    {
        const int sets = 500;
        var batch = string.Concat(Enumerable.Range(0, sets).Select(i => $"SELECT id FROM t{i}; DROP TABLE t{i};\n")) + "ROLLBACK";
        var p = new SqlServerProvider();
        for (var i = 0; i < sets; i += 7)
        {
            var moves = p.MovesTables(batch, i, null);
            Assert.Equal((true, $"t{i}"), (moves.Undone, moves.Names[0].Name));
            Assert.DoesNotContain(moves.Before?.Names ?? [], n => n.Name == $"t{i}");
        }
    }

    /// <summary>Under a DELIMITER a MySQL batch may hold statements after the SELECT: nothing of it is edited, so nothing has to be known of them.</summary>
    [Fact]
    public void Mysql_a_batch_of_several_statements_gives_no_editable_result() =>
        Assert.NotNull(new MySqlProvider().ResultEditRefusal("SELECT id FROM emp; DROP TABLE emp", 0, null));

    /// <summary>SQL Server: only the statements after the result's own one, and only names that one holds.</summary>
    [Theory]
    [InlineData("CREATE TABLE t (id INT); INSERT INTO t VALUES (1); SELECT id FROM t", 0, "")]
    [InlineData("SELECT id FROM t; DROP TABLE t; CREATE TABLE t (id INT)", 0, "t, t")]
    [InlineData("SELECT id FROM t; DROP TABLE other; SELECT id INTO other FROM t", 0, "")]
    [InlineData("SELECT id FROM t; EXEC p", 0, "*")]
    [InlineData("EXEC p; SELECT id FROM t", 0, "")] // after EXEC no result is tied to a statement
    [InlineData("SELECT id FROM t; SELECT id FROM u; DROP TABLE u", 0, "")]
    [InlineData("SELECT id FROM t; SELECT id FROM u; DROP TABLE u", 1, "u")]
    [InlineData("SELECT id FROM t; IF 1 = 1 BEGIN DROP TABLE t; END", 0, "t")]
    [InlineData("a: SELECT id FROM t; GOTO a", 0, "*")]
    [InlineData("BEGIN TRAN; DROP TABLE t; CREATE TABLE t (id INT); SELECT id FROM t; ROLLBACK", 0, "undone, before(t, t)")]
    [InlineData("BEGIN TRAN; DROP TABLE t; SELECT id FROM t; DROP TABLE u; COMMIT", 0, "commits")]
    [InlineData("SELECT id FROM t; DROP TABLE t; EXEC p; ROLLBACK", 0, "t, *, undone")]
    [InlineData("SELECT id FROM t; DROP TABLE t; not sql", 0, "")] // not parsed: no table is known for the result either
    public void Mssql_the_names_moved_after_a_result_of_the_same_batch(string batch, int after, string said) =>
        Assert.Equal(said, Said(new SqlServerProvider().MovesTables(batch, after, null)));
}
