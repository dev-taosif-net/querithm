using Querithm.Contract.Providers;
using Querithm.Providers.MySql;
using Querithm.Providers.Oracle;
using Querithm.Providers.Postgres;
using Querithm.Providers.Postgres.CockroachDb;
using Querithm.Providers.SqlServer;

namespace Querithm.Tests;

/// <summary>
/// Which statements leave something on their connection (<see cref="IDbProvider.LeavesOnSession"/>, ARCHITECTURE §6 rule 8). On SQL Server
/// and Oracle the answer decides what the next tab gets, so every doubt is "kept"; on the others it decides only whether the
/// tab keeps the connection, and a statement that is missed is reset all the same.
/// </summary>
public class SessionTraceTests
{
    static readonly IDbProvider SqlServer = new SqlServerProvider(), Oracle = new OracleProvider(), Postgres = new PostgresProvider(), Cockroach = new CockroachDbProvider(),
        MySql = new MySqlProvider(), TiDb = new TiDbProvider();

    [Theory]
    [InlineData("SELECT * FROM dbo.t WHERE a = 'SET DATEFORMAT dmy; #t'")]
    [InlineData("-- SET LANGUAGE French\nINSERT INTO dbo.t (a) SELECT a FROM dbo.u; UPDATE dbo.t SET a = 1; DELETE dbo.t; MERGE dbo.t AS t USING dbo.u AS u ON t.a = u.a WHEN MATCHED THEN DELETE;")]
    [InlineData("SELECT * INTO dbo.copy FROM dbo.t; SELECT * FROM #mine")]
    [InlineData("BEGIN TRANSACTION; SAVE TRANSACTION s; ROLLBACK TRANSACTION s; COMMIT;")]
    [InlineData("DECLARE @a int = 1; SET @a = 2; SELECT @a = 3; DECLARE @t TABLE (a int); INSERT @t VALUES (@a); PRINT 'x'; RAISERROR('x', 10, 1);")]
    [InlineData("IF 1 = 1 BEGIN PRINT 'x' END ELSE WHILE 1 = 0 BREAK; BEGIN TRY SELECT 1 END TRY BEGIN CATCH THROW; END CATCH; WAITFOR DELAY '00:00:01'; RETURN;")]
    [InlineData("USE sales;\nGO\nCREATE TABLE dbo.t (a int); ALTER TABLE dbo.t ADD b int; DROP TABLE dbo.t; TRUNCATE TABLE dbo.u; CREATE INDEX i ON dbo.u (a); GRANT SELECT ON dbo.u TO x; DENY SELECT ON dbo.u TO y;")]
    [InlineData("SET ANSI_NULLS ON\nGO\nSET QUOTED_IDENTIFIER ON\nGO\nCREATE PROCEDURE dbo.p AS BEGIN SET DATEFORMAT dmy; EXEC sp_executesql N'x'; CREATE TABLE #t (a int); END")]
    [InlineData("ALTER TRIGGER dbo.tr ON dbo.t AFTER INSERT AS SET NOCOUNT ON;")]
    [InlineData("CREATE VIEW dbo.v AS SELECT 1 AS a")]
    [InlineData("SET TRANSACTION ISOLATION LEVEL READ COMMITTED")]
    [InlineData("")]
    public void Sql_server_statements_that_leave_nothing(string sql) => Assert.Equal(SessionTrace.None, SqlServer.LeavesOnSession(sql));

    [Theory]
    [InlineData("SET DATEFORMAT dmy")]
    [InlineData("SET LANGUAGE French")]
    [InlineData("SET ROWCOUNT 10")]
    [InlineData("SET NOCOUNT ON")]
    [InlineData("SET QUOTED_IDENTIFIER OFF")]
    [InlineData("SET ANSI_NULLS, XACT_ABORT ON")]
    [InlineData("SET LOCK_TIMEOUT 100")]
    [InlineData("SET IDENTITY_INSERT dbo.t ON")]
    [InlineData("SET TRANSACTION ISOLATION LEVEL SERIALIZABLE")]
    [InlineData("SET STATISTICS IO ON")]
    [InlineData("SET IMPLICIT_TRANSACTIONS ON")]
    [InlineData("SET CONTEXT_INFO 0x01")]
    [InlineData("SET FMTONLY ON")]
    [InlineData("SET DEADLOCK_PRIORITY LOW")]
    [InlineData("EXEC sp_set_session_context 'a', 1")]
    [InlineData("dbo.p")] // EXECUTE left out
    [InlineData("INSERT INTO dbo.t EXEC dbo.p")]
    [InlineData("EXECUTE AS USER = 'x'")]
    [InlineData("REVERT")]
    [InlineData("SELECT 1 AS a INTO #t")]
    [InlineData("CREATE TABLE #t (a int)")]
    [InlineData("CREATE TABLE ##t (a int)")]
    [InlineData("CREATE PROCEDURE #p AS SELECT 1")]
    [InlineData("DECLARE c CURSOR GLOBAL FOR SELECT 1")]
    [InlineData("DBCC TRACEON (3604)")]
    [InlineData("OPEN SYMMETRIC KEY k DECRYPTION BY CERTIFICATE c")]
    [InlineData("SETUSER 'x'")]
    [InlineData("IF 1 = 1 BEGIN BEGIN TRY SET ROWCOUNT 1 END TRY BEGIN CATCH END CATCH END")]
    [InlineData("BEGIN TRY SELECT 1 END TRY BEGIN CATCH WHILE 1 = 1 EXEC p END CATCH")]
    [InlineData("SELECT 1;\nGO\nSET ROWCOUNT 5")]
    [InlineData("SELECT 1 FRM t WHERE (")] // no T-SQL this parser knows
    public void Sql_server_statements_that_leave_something(string sql) => Assert.Equal(SessionTrace.Kept, SqlServer.LeavesOnSession(sql));

    [Theory]
    [InlineData("SELECT a, COUNT(*), NVL(MAX(b), 0) FROM t WHERE a IN (1, 2) AND t.id(+) = u.id GROUP BY a -- ALTER SESSION")]
    [InlineData("WITH x (a, b) AS (SELECT 1, TO_CHAR(SYSDATE, 'YYYY') FROM dual) SELECT * FROM x")]
    [InlineData("UPDATE t SET a = 'ALTER SESSION SET x = 1' WHERE EXISTS (SELECT 1 FROM u)")]
    [InlineData("DELETE FROM t WHERE a = ANY (1, 2)")]
    [InlineData("SELECT CAST(a AS NUMBER(10, 2)), ROW_NUMBER() OVER (PARTITION BY b ORDER BY c) FROM t")]
    [InlineData("SAVEPOINT s; ROLLBACK TO s; COMMIT; LOCK TABLE t IN EXCLUSIVE MODE; SET TRANSACTION READ ONLY; SET CONSTRAINTS ALL DEFERRED")]
    [InlineData("CREATE TABLE t (a NUMBER(10)); ALTER TABLE t ADD (b DATE); DROP TABLE t; TRUNCATE TABLE u; GRANT SELECT ON u TO x; COMMENT ON TABLE u IS 'x'; ALTER SYSTEM FLUSH SHARED_POOL")]
    [InlineData("CREATE GLOBAL TEMPORARY TABLE g (a NUMBER)")]
    [InlineData("CREATE OR REPLACE PROCEDURE p AS BEGIN pkg.x := 1; EXECUTE IMMEDIATE 'ALTER SESSION SET x = 1'; END;")]
    [InlineData("SET SERVEROUTPUT ON\nSELECT 1 FROM dual")]
    [InlineData("")]
    public void Oracle_statements_that_leave_nothing(string sql) => Assert.Equal(SessionTrace.None, Oracle.LeavesOnSession(sql));

    [Theory]
    [InlineData("ALTER SESSION SET CURRENT_SCHEMA = other")]
    [InlineData("ALTER SESSION SET NLS_DATE_FORMAT = 'YYYY'")]
    [InlineData("SET ROLE dba")]
    [InlineData("BEGIN pkg.x := 1; END;")]
    [InlineData("DECLARE a NUMBER; BEGIN NULL; END;")]
    [InlineData("CALL pkg.p()")]
    [InlineData("SELECT pkg.next_id() FROM dual")]
    [InlineData("SELECT next_id(1) FROM dual")]
    [InlineData("SELECT \"Next\"(1) FROM dual")]
    [InlineData("SELECT sys.dbms_random.value(1, 2) FROM dual")]
    [InlineData("INSERT INTO g VALUES (1)")] // a temporary table's rows stay with the session
    [InlineData("MERGE INTO g USING t ON (g.a = t.a) WHEN MATCHED THEN UPDATE SET b = 1")]
    [InlineData("CREATE PRIVATE TEMPORARY TABLE ora$ptt_t (a NUMBER)")]
    [InlineData("SELECT 1 FROM dual;\nALTER SESSION ENABLE PARALLEL DML")]
    [InlineData("NONSENSE x")]
    public void Oracle_statements_that_leave_something(string sql) => Assert.Equal(SessionTrace.Kept, Oracle.LeavesOnSession(sql));

    [Theory]
    [InlineData("SELECT a, count(*), pg_catalog.now() FROM app.t WHERE a = 'SET x = 1' -- SET x = 1")]
    [InlineData("INSERT INTO app.t (a) VALUES (1); UPDATE app.t SET a = 1; DELETE FROM app.t")]
    [InlineData("WITH n AS (INSERT INTO app.t (a) VALUES (1) RETURNING a) SELECT * FROM n")]
    [InlineData("BEGIN; SET LOCAL search_path = other; SET TRANSACTION ISOLATION LEVEL SERIALIZABLE; SET CONSTRAINTS ALL DEFERRED; COMMIT")]
    [InlineData("CREATE TABLE app.t (a int); CREATE OR REPLACE VIEW v AS SELECT 1")]
    [InlineData("CREATE FUNCTION f() RETURNS int LANGUAGE sql AS $$ SELECT set_config('a', 'b', false) $$")]
    public void PostgreSQL_and_CockroachDB_statements_a_tab_need_not_count_on(string sql)
    {
        Assert.Equal(SessionTrace.Perhaps, Postgres.LeavesOnSession(sql));
        Assert.Equal(SessionTrace.Perhaps, Cockroach.LeavesOnSession(sql));
    }

    [Theory]
    [InlineData("SET search_path = other")]
    [InlineData("SELECT 1; set session role x")]
    [InlineData("SET SESSION CHARACTERISTICS AS TRANSACTION READ ONLY")]
    [InlineData("PREPARE p AS SELECT 1")]
    [InlineData("LISTEN x")]
    [InlineData("DO $$ BEGIN PERFORM 1; END $$")]
    [InlineData("CALL p()")]
    [InlineData("DECLARE c CURSOR WITH HOLD FOR SELECT 1")]
    [InlineData("CREATE TEMP TABLE t (a int)")]
    [InlineData("CREATE LOCAL TEMPORARY TABLE t (a int)")]
    [InlineData("CREATE OR REPLACE TEMP VIEW v AS SELECT 1")]
    [InlineData("SELECT 1 AS a INTO TEMP t")]
    [InlineData("SELECT set_config('search_path', 'other', false)")]
    [InlineData("SELECT pg_catalog.pg_advisory_lock(1)")]
    [InlineData("SELECT app.set_tenant(5)")]
    public void PostgreSQL_and_CockroachDB_statements_a_tab_counts_on(string sql)
    {
        Assert.Equal(SessionTrace.Kept, Postgres.LeavesOnSession(sql));
        Assert.Equal(SessionTrace.Kept, Cockroach.LeavesOnSession(sql));
    }

    [Theory]
    [InlineData("SELECT a, COUNT(*), @@sql_mode FROM t WHERE a = 'SET @x = 1' -- SET @x = 1")]
    [InlineData("INSERT INTO t (a) VALUES (1); UPDATE t SET a = 1; DELETE FROM t")]
    [InlineData("START TRANSACTION; COMMIT; USE shop")]
    [InlineData("CREATE TABLE t (a int); CREATE PROCEDURE p() SET @x = 1")]
    [InlineData("SET GLOBAL max_connections = 100")]
    public void MySQL_MariaDB_and_TiDB_statements_a_tab_need_not_count_on(string sql)
    {
        Assert.Equal(SessionTrace.Perhaps, MySql.LeavesOnSession(sql));
        Assert.Equal(SessionTrace.Perhaps, TiDb.LeavesOnSession(sql));
    }

    [Theory]
    [InlineData("SET sql_mode = ''")]
    [InlineData("SET NAMES latin1")]
    [InlineData("SET ROLE admin")]
    [InlineData("SET GLOBAL max_connections = 100, sql_mode = ''")]
    [InlineData("SELECT 1; SET @x = 1")]
    [InlineData("SELECT @x := 1")]
    [InlineData("SELECT a INTO @x FROM t")]
    [InlineData("LOCK TABLES t WRITE")]
    [InlineData("SELECT GET_LOCK('x', 1)")]
    [InlineData("FLUSH TABLES WITH READ LOCK")]
    [InlineData("PREPARE p FROM 'SELECT 1'")]
    [InlineData("CALL p()")]
    [InlineData("CREATE TEMPORARY TABLE t (a int)")]
    [InlineData("/*!40101 SET sql_mode = '' */")]
    public void MySQL_MariaDB_and_TiDB_statements_a_tab_counts_on(string sql)
    {
        Assert.Equal(SessionTrace.Kept, MySql.LeavesOnSession(sql));
        Assert.Equal(SessionTrace.Kept, TiDb.LeavesOnSession(sql));
    }

    /// <summary>A long script is read once per run: no reader may take longer for each statement the more there are.</summary>
    [Fact]
    public void A_long_script_is_read_in_one_pass()
    {
        var sql = string.Concat(Enumerable.Repeat("UPDATE t SET a = 1 WHERE b = 2;\n", 20_000));
        foreach (var (provider, expected) in new[] { (SqlServer, SessionTrace.None), (Oracle, SessionTrace.None), (Postgres, SessionTrace.Perhaps), (Cockroach, SessionTrace.Perhaps), (MySql, SessionTrace.Perhaps), (TiDb, SessionTrace.Perhaps) })
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            Assert.Equal(expected, provider.LeavesOnSession(sql));
            Assert.True(clock.Elapsed < TestTime.Of(TimeSpan.FromSeconds(5)), $"{provider.Engine}: {clock.ElapsedMilliseconds} ms");
        }
    }
}
