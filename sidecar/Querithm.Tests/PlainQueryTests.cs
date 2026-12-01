using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.MySql;
using Querithm.Intelligence.PgSql;
using Querithm.Intelligence.TSql;

namespace Querithm.Tests;

/// <summary>
/// Performance stress 2026-11-30 P2: which statements a row limit may stop on the server (<see cref="IDialectService.IsPlainQuery"/>).
/// A false "plain" would cancel a statement that writes (and roll its writes back), so every case that runs other code,
/// changes data or reads a relation the schema does not prove a table must answer false; a missed plain query only
/// reads its remaining rows as before.
/// </summary>
public class PlainQueryTests
{
    static SchemaSnapshot Schema(string database, string schema) => new()
    {
        ProfileId = "p", Database = database, Status = SnapshotStatus.Fresh, RefreshedAt = 1, Fks = [],
        Objects =
        [
            new SnapObject { Schema = schema, Name = "big", Kind = ObjectKind.Table },
            new SnapObject { Schema = schema, Name = "orders", Kind = ObjectKind.Table },
            new SnapObject { Schema = schema, Name = "active_orders", Kind = ObjectKind.View },
            new SnapObject { Schema = schema, Name = "do_work", Kind = ObjectKind.Func },
            // A foreign / external table (postgres_fdw, MySQL CONNECT): reading it runs work elsewhere.
            new SnapObject { Schema = schema, Name = "ft", Kind = ObjectKind.Table, Note = "foreign table · srv" },
        ],
    };

    static readonly SchemaSnapshot Pg = Schema("postgres", "public");
    static readonly SchemaSnapshot My = Schema("shop", "shop");

    [Theory]
    [InlineData("SELECT * FROM dbo.Big", true)]
    [InlineData("SELECT TOP 10 a, b FROM t WHERE a IN (1, 2) ORDER BY a;", true)]
    [InlineData("WITH c AS (SELECT a FROM t) SELECT a, dbo.fmt(a) FROM c", true)] // a T-SQL function cannot write
    [InlineData("SELECT a FROM t UNION ALL SELECT b FROM u", true)]
    [InlineData("SELECT a INTO #copy FROM t", false)]
    [InlineData("SELECT a FROM t; SELECT b FROM u", false)]
    [InlineData("SELECT * FROM OPENQUERY(srv, 'SELECT 1')", false)]
    [InlineData("SELECT * FROM OPENROWSET('SQLNCLI', 'Server=x;', 'SELECT 1')", false)]
    [InlineData("SELECT * FROM OPENROWSET(BULK 'C:\\f.txt', SINGLE_CLOB) AS x", false)]
    [InlineData("SELECT * FROM OPENDATASOURCE('SQLNCLI', 'Data Source=x').db.dbo.t", false)]
    [InlineData("SELECT * FROM remote_srv.db.dbo.t", false)] // a linked server: work elsewhere
    [InlineData("EXEC dbo.list", false)]
    [InlineData("UPDATE t SET a = 1", false)]
    [InlineData("SELECT a FROM", false)] // a parse error: not proven
    public void TSql(string sql, bool plain) => Assert.Equal(plain, new TSqlLanguageService().IsPlainQuery(sql, null));

    [Fact]
    public void A_tsql_batch_past_the_size_limit_is_not_parsed_for_the_check()
    {
        var big = "SELECT a FROM t WHERE a IN (" + string.Join(", ", Enumerable.Range(0, 20_000)) + ")";
        Assert.True(big.Length > PlainQuery.MaxText);
        Assert.False(new TSqlLanguageService().IsPlainQuery(big, null));
    }

    /// <summary>
    /// Decision 2026-12-01: a PostgreSQL statement is never stopped at the row limit. Four review rounds each found hidden
    /// code no text shows — row-level security policies, inheritance and foreign partitions, domain CHECKs, user aggregates
    /// and casts, temporary views — and a stop rolls back what it wrote. Even the plainest query reads on.
    /// </summary>
    [Theory]
    [InlineData("SELECT * FROM public.big")]
    [InlineData("SELECT id FROM big WHERE id < 10 ORDER BY id LIMIT 5")]
    [InlineData("TABLE big")]
    public void Postgres_never_answers_plain(string sql) => Assert.False(((IDialectService)new PgLanguageService()).IsPlainQuery(sql, Pg));

    [Theory]
    [InlineData("SELECT * FROM big", true)]
    [InlineData("SELECT * FROM shop.big b JOIN orders o ON o.id = b.id", true)]
    [InlineData("SELECT id, CONCAT(b, 'x'), IFNULL(c, 0), CAST(c AS DECIMAL(10, 2)) FROM big WHERE id IN (1, 2) LIMIT 10;", true)]
    [InlineData("WITH c AS (SELECT id FROM big) SELECT REPLACE(id, 1, 2) FROM c", true)]
    [InlineData("WITH RECURSIVE s(n) AS (SELECT 0 UNION ALL SELECT n + 1 FROM s WHERE n < 9) SELECT n FROM s", true)]
    [InlineData("SELECT EXTRACT(YEAR FROM d), TRIM(LEADING 'x' FROM b) FROM big", true)]
    [InlineData("SELECT 1 FROM DUAL", true)]
    [InlineData("SELECT * FROM big FORCE INDEX (PRIMARY)", true)]
    [InlineData("TABLE big", true)]
    [InlineData("SELECT do_work(id) FROM big", false)]
    [InlineData("SELECT do_work(id) AS r FROM big", false)]
    [InlineData("SELECT db.f(id) FROM big", false)]
    [InlineData("SELECT `f`(id) FROM big", false)]
    [InlineData("SELECT SLEEP(1)", false)]
    [InlineData("SELECT GET_LOCK('x', 1)", false)]
    [InlineData("SELECT @n := @n + 1 FROM big", false)] // assigns a user variable per row
    [InlineData("SELECT * FROM big FOR UPDATE", false)]
    [InlineData("SELECT * FROM big FOR SHARE", false)]
    [InlineData("SELECT * FROM big LOCK IN SHARE MODE", false)]
    [InlineData("SELECT * FROM big INTO OUTFILE '/tmp/x'", false)]
    [InlineData("SELECT id INTO @x FROM big", false)]
    [InlineData("SELECT 1; SELECT 2", false)]
    [InlineData("SELECT * FROM active_orders", false)]
    [InlineData("SELECT * FROM otherdb.v_writer", false)] // another database's view: not in the schema
    [InlineData("SELECT * FROM otherdb.big", false)] // the same name in another database is another object
    [InlineData("SELECT * FROM big, unknown_rel", false)]
    [InlineData("SELECT \"a\" FROM big", false)] // ANSI_QUOTES decides whether that is a name or a string
    [InlineData("SELECT /*!80000 SLEEP(1) */ 1", false)] // a version-gated comment runs on some servers
    [InlineData("SELECT a, COUNT(*) FROM big GROUP BY a WITH ROLLUP", true)]
    [InlineData("SELECT a, COUNT(*) FROM big GROUP BY a WITH ROLLUP ORDER BY a, do_work(a)", false)]
    [InlineData("SELECT * FROM big USE INDEX FOR ORDER BY (PRIMARY)", true)]
    [InlineData("SELECT * FROM big USE INDEX FOR ORDER BY (PRIMARY), otherdb.v_writer", false)] // the FROM list goes on after the hint
    [InlineData("SELECT * FROM ft", false)] // CONNECT / SPIDER / FEDERATED: work on another server
    [InlineData("WITH tmp_view AS (SELECT * FROM tmp_view) SELECT * FROM tmp_view", false)]
    [InlineData("WITH a AS (SELECT 1), b AS (SELECT * FROM a) SELECT * FROM b", true)]
    public void MySql(string sql, bool plain) => Assert.Equal(plain, new MySqlLanguageService().IsPlainQuery(sql, My));

    [Fact]
    public void MySql_without_a_cached_schema_is_never_plain() => Assert.False(new MySqlLanguageService().IsPlainQuery("SELECT 1", null));

    [Fact]
    public void Engines_that_stop_by_themselves_never_answer_plain()
    {
        // Oracle, SQLite and DuckDB keep the interface's default: their drivers stop the server's work when the reader closes.
        foreach (IDialectService d in new IDialectService[]
                 {
                     new Querithm.Intelligence.Oracle.OracleLanguageService(), new Querithm.Intelligence.Sqlite.SqliteLanguageService(),
                     new Querithm.Intelligence.DuckDb.DuckDbLanguageService(),
                 })
            Assert.False(d.IsPlainQuery("SELECT 1", Pg));
    }

    [Fact]
    public void A_schemas_names_are_built_once_per_snapshot() => Assert.Same(PlainQueryNames.For(Pg), PlainQueryNames.For(Pg));
}
