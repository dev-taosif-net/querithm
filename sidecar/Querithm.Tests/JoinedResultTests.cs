using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core.Execution;
using Querithm.Intelligence.DuckDb;
using Querithm.Intelligence.Oracle;
using Querithm.Intelligence.PgSql;
using Querithm.Intelligence.Sqlite;
using Querithm.Providers.DuckDb;
using Querithm.Providers.MySql;
using Querithm.Providers.Postgres;
using Querithm.Providers.Postgres.CockroachDb;
using Querithm.Providers.Sqlite;
using Querithm.Providers.SqlServer;

namespace Querithm.Tests;

/// <summary>
/// Completion Phase 2 slice 1c: a joined result is traced on Oracle and DuckDB (the shared <c>ResultTracer</c>) as SQL Server
/// traces it from the AST, and one table read twice costs the edit only when the key could name another row than the one
/// shown (<c>ResultShape</c> on tokens, <c>ResultSources</c> on SQL Server).
/// </summary>
public class JoinedResultTests
{
    static SnapObject Table(long id, string schema, string name, params string[] columns) => new()
    {
        Id = id, Schema = schema, Name = name, Kind = ObjectKind.Table, RowAddress = "heap",
        Columns = columns.Select((c, i) => new SnapColumn { Name = c, Type = "INTEGER", Pk = i == 0, Nullable = i > 0, Ordinal = i + 1 }).ToArray(),
    };

    /// <summary>emp (id, name, mgr), dept (id, title, head), s2.site (id, x), a view v_emp (id, name); names through <paramref name="id"/>.</summary>
    static SchemaSnapshot Snap(string main, Func<string, string> id) => new()
    {
        ProfileId = "p", Database = "db", Status = SnapshotStatus.Fresh, Fks = [],
        Objects =
        [
            Table(1, main, id("emp"), id("id"), id("name"), id("mgr")), Table(2, main, id("dept"), id("id"), id("title"), id("head")),
            Table(3, id("s2"), id("site"), id("id"), id("x")),
            Table(4, main, id("v_emp"), id("id"), id("name")) with { Kind = ObjectKind.View },
            new SnapObject { Id = 5, Schema = main, Name = id("emp_syn"), Kind = ObjectKind.Synonym, TargetObjectId = 1 },
        ],
    };

    static readonly SchemaSnapshot Duck = Snap("main", s => s);
    static readonly SchemaSnapshot Ora = Snap("APP", s => s.ToUpperInvariant());

    static TracedOrigins Trace(string engine, string sql, string[] names) => engine == "duckdb"
        ? DuckDbResultSources.Trace(sql, Duck, "main", names)
        : OracleResultSources.Trace(sql, Ora, "APP", names.Select(n => n.ToUpperInvariant()).ToArray());

    /// <summary>"1.id,2.title,-": the table id and column of each origin.</summary>
    static string Show(TracedOrigins t) => t.Columns == null ? $"none: {t.Why}" : string.Join(",", t.Columns.Select(o => o == null ? "-" : $"{o.ObjectId}.{o.Column.ToLowerInvariant()}"));

    public static TheoryData<string, string, string> Traced
    {
        get
        {
            var data = new TheoryData<string, string, string>();
            foreach (var engine in new[] { "duckdb", "oracle" })
                foreach (var (sql, names, expected) in new[]
                {
                    // The plan's case: columns of one table of a join, aliases included.
                    ("SELECT e.id, e.name FROM emp e JOIN dept d ON d.head = e.id", "id,name", "1.id,1.name"),
                    ("SELECT e.id AS no, e.name who, title FROM emp e JOIN dept d ON d.head = e.id", "no,who,title", "1.id,1.name,2.title"),
                    // Every kind of join, nested and grouped ones, comma lists.
                    ("SELECT e.id FROM emp e INNER JOIN dept d ON d.head = e.id", "id", "1.id"),
                    ("SELECT d.id, d.title FROM emp e LEFT OUTER JOIN dept d ON d.head = e.id WHERE e.id > 1 ORDER BY e.id", "id,title", "2.id,2.title"),
                    ("SELECT e.id FROM emp e RIGHT JOIN dept d ON d.head = e.id", "id", "1.id"),
                    ("SELECT e.id FROM emp e FULL OUTER JOIN dept d ON d.head = e.id", "id", "1.id"),
                    ("SELECT e.id FROM emp e CROSS JOIN dept d", "id", "1.id"),
                    ("SELECT e.id, d.id FROM emp e, dept d WHERE d.head = e.id", "id,id", "1.id,2.id"),
                    ("SELECT e.id FROM emp e JOIN (dept d JOIN s2.site x ON x.id = d.id) ON d.head = e.id", "id", "1.id"),
                    ("SELECT d.title FROM emp e JOIN dept d JOIN s2.site x ON x.id = d.id ON d.head = e.id", "title", "2.title"),
                    ("SELECT emp.name FROM emp JOIN dept ON dept.head = emp.id", "name", "1.name"),
                    // Stars: each source's columns in the order the FROM list has them.
                    ("SELECT * FROM emp e JOIN dept d ON d.head = e.id", "id,name,mgr,id,title,head", "1.id,1.name,1.mgr,2.id,2.title,2.head"),
                    ("SELECT d.*, e.name FROM emp e JOIN dept d ON d.head = e.id", "id,title,head,name", "2.id,2.title,2.head,1.name"),
                    // An unqualified name: only when one source holds it.
                    ("SELECT name, title, id, x FROM emp JOIN dept ON head = mgr CROSS JOIN s2.site o", "name,title,id,x", "1.name,2.title,-,3.x"),
                    // USING and NATURAL merge columns: the merged one has no origin, the others do.
                    ("SELECT id, name, title FROM emp JOIN dept USING (id)", "id,name,title", "-,1.name,2.title"),
                    ("SELECT id, name, title FROM emp NATURAL JOIN dept", "id,name,title", "-,1.name,2.title"),
                    // A CTE, a derived table or a function beside it: opaque, and it may hold any unqualified name.
                    ("SELECT e.id, d.n, name FROM emp e JOIN (SELECT count(*) AS n, head FROM dept GROUP BY head) d ON d.head = e.id", "id,n,name", "1.id,-,-"),
                    ("WITH x AS (SELECT head FROM dept) SELECT e.id, x.head FROM emp e JOIN x ON x.head = e.id", "id,head", "1.id,-"),
                    ("WITH emp AS (SELECT 1 AS id FROM dept) SELECT emp.id, d.id FROM emp JOIN dept d ON d.id = emp.id", "id,id", "-,2.id"),
                    ("SELECT e.id, g.n FROM emp e CROSS JOIN nums(3) g", "id,n", "1.id,-"),
                    // A condition's subquery, an expression, a constant.
                    ("SELECT e.id, e.id + d.id, 'x', (SELECT max(id) FROM dept) AS m FROM emp e JOIN dept d ON d.id IN (SELECT id FROM s2.site) WHERE e.name LIKE 'a%'", "id,c1,c2,m", "1.id,-,-,-"),
                    // One table twice, one alias shown (the shape check agrees: One_alias_of_a_self_join_is_exact).
                    ("SELECT e.* FROM emp e JOIN emp m ON m.id = e.mgr", "id,name,mgr", "1.id,1.name,1.mgr"),
                    ("SELECT m.name, m.id, e.id + 1 FROM emp e JOIN emp m ON m.id = e.mgr", "name,id,c", "1.name,1.id,-"),
                })
                    data.Add(engine, $"{sql}|{names}", expected);
            return data;
        }
    }

    [Theory, MemberData(nameof(Traced))]
    public void A_join_is_traced_to_the_column_of_the_source_that_holds_it(string engine, string query, string expected)
    {
        var (sql, names) = (query[..query.LastIndexOf('|')], query[(query.LastIndexOf('|') + 1)..].Split(','));
        var traced = Trace(engine, sql, names);
        Assert.Equal(expected, Show(traced));
        Assert.False(traced.Stale);
    }

    [Theory]
    // * over merged columns: which ones it gives is not predicted.
    [InlineData("duckdb", "SELECT * FROM emp JOIN dept USING (id)", "id,name,mgr,title,head", "name the columns instead of *")]
    [InlineData("oracle", "SELECT * FROM emp JOIN dept USING (id)", "id,name,mgr,title,head", "name the columns instead of *")]
    [InlineData("duckdb", "SELECT * FROM emp NATURAL JOIN dept", "id,name,mgr,title,head", "name the columns instead of *")]
    [InlineData("duckdb", "SELECT * FROM emp SEMI JOIN dept USING (id)", "id,name,mgr", "name the columns instead of *")]
    [InlineData("duckdb", "FROM emp JOIN dept USING (id)", "id,name,mgr,title,head", "name the columns instead of *")]
    // A star over a source whose columns are unknown moves everything after it.
    [InlineData("duckdb", "SELECT *, e.id FROM emp e JOIN (SELECT 1 AS n) d ON true", "id,name,mgr,n,id", "not traced to a table")]
    [InlineData("oracle", "SELECT d.*, e.id FROM emp e CROSS JOIN (SELECT 1 AS n FROM dual) d", "n,id", "not traced to a table")]
    [InlineData("duckdb", "SELECT * EXCLUDE (name) FROM emp e JOIN dept d ON true", "id,mgr,id,title,head", "EXCLUDE")]
    [InlineData("duckdb", "SELECT COLUMNS('id') FROM emp e JOIN dept d ON true", "id,id", "COLUMNS")]
    // What was refused for a good reason stays refused inside a join.
    [InlineData("oracle", "SELECT DISTINCT e.id FROM emp e JOIN dept d ON d.head = e.id", "id", "only a plain SELECT")]
    [InlineData("oracle", "SELECT e.id FROM emp e JOIN dept d ON d.head = e.id GROUP BY e.id", "id", "only a plain SELECT")]
    [InlineData("oracle", "SELECT e.id FROM emp e JOIN dept d ON d.head = e.id START WITH e.id = 1 CONNECT BY PRIOR e.id = e.mgr", "id", "only a plain SELECT")]
    [InlineData("oracle", "SELECT e.id FROM emp e JOIN dept d ON d.head = e.id CONNECT BY PRIOR e.id = e.mgr", "id", "only a plain SELECT")]
    [InlineData("oracle", "SELECT e.id FROM emp AS OF TIMESTAMP SYSDATE - 1 e JOIN dept d ON d.head = e.id", "id", "only a plain SELECT")]
    [InlineData("oracle", "SELECT d.id FROM emp e JOIN dept VERSIONS BETWEEN SCN MINVALUE AND MAXVALUE d ON d.head = e.id", "id", "only a plain SELECT")]
    [InlineData("oracle", "SELECT e.id FROM emp PARTITION (p1) e JOIN dept d ON d.head = e.id", "id", "only a plain SELECT")]
    [InlineData("oracle", "SELECT e.id FROM emp SAMPLE (10) e JOIN dept d ON d.head = e.id", "id", "only a plain SELECT")]
    // A partitioned outer join fills t's partition columns in rows no t row stands behind.
    [InlineData("oracle", "SELECT e.id FROM emp e PARTITION BY (e.id) RIGHT OUTER JOIN dept d ON d.head = e.id", "id", "only a plain SELECT")]
    [InlineData("oracle", "SELECT e.id FROM emp e JOIN dept PIVOT (max(id) FOR title IN ('a')) d ON d.head = e.id", "id", "only a plain SELECT")]
    [InlineData("oracle", "SELECT e.id FROM emp e JOIN ONLY (v_emp) v ON v.id = e.id", "id", "only a plain SELECT")]
    [InlineData("duckdb", "SELECT DISTINCT e.id FROM emp e JOIN dept d ON d.head = e.id", "id", "only a plain SELECT")]
    [InlineData("duckdb", "SELECT DISTINCT ON (e.id) e.id FROM emp e JOIN dept d ON d.head = e.id", "id", "only a plain SELECT")]
    [InlineData("duckdb", "SELECT e.id FROM emp e JOIN dept d ON d.head = e.id GROUP BY ALL", "id", "only a plain SELECT")]
    [InlineData("duckdb", "SELECT e.id FROM emp e JOIN dept d ON d.head = e.id QUALIFY row_number() OVER () = 1", "id", "only a plain SELECT")]
    [InlineData("duckdb", "SELECT e.id FROM emp e JOIN dept d ON d.head = e.id USING SAMPLE 10%", "id", "only a plain SELECT")]
    [InlineData("duckdb", "SELECT e.id FROM emp e TABLESAMPLE 10% JOIN dept d ON d.head = e.id", "id", "only a plain SELECT")]
    [InlineData("duckdb", "SELECT e.id FROM emp AT (VERSION => 1) e JOIN dept d ON d.head = e.id", "id", "only a plain SELECT")]
    [InlineData("duckdb", "FROM emp e JOIN dept d ON d.head = e.id SELECT e.id", "id", "only a plain SELECT")]
    [InlineData("duckdb", "SELECT e.id FROM e: emp JOIN dept d ON d.head = e.id", "id", "only a plain SELECT")]
    [InlineData("duckdb", "SELECT x.id FROM (emp e JOIN dept d ON d.head = e.id) x", "id", "only a plain SELECT")]
    public void What_is_not_exact_predicts_nothing_and_says_why(string engine, string sql, string names, string says)
    {
        var traced = Trace(engine, sql, names.Split(','));
        Assert.Null(traced.Columns);
        Assert.False(traced.Stale);
        Assert.Contains(says, traced.Why);
    }

    [Theory]
    [InlineData("duckdb")]
    [InlineData("oracle")]
    public void Another_count_or_another_name_than_predicted_is_out_of_date_metadata(string engine)
    {
        var main = engine == "duckdb" ? "main" : "APP";
        string Id(string s) => engine == "duckdb" ? s : s.ToUpperInvariant();
        var why = $"the columns this query returned are not the ones cached for {main}.{Id("emp")}, {main}.{Id("dept")}";
        foreach (var names in new[] { "id,name,mgr,id,title", "id,name,mgr,id,title,head,added", "id,name,boss,id,title,head" })
        {
            var traced = Trace(engine, "SELECT * FROM emp e JOIN dept d ON d.head = e.id", names.Split(','));
            Assert.Equal((null, true, why), (traced.Columns, traced.Stale, traced.Why));
        }
        // An unaliased column must come back under its own name too; an alias is the query's word for it.
        Assert.True(Trace(engine, "SELECT e.id, e.name FROM emp e JOIN dept d ON d.head = e.id", ["id", "name_1"]).Stale);
        Assert.Equal("1.id,1.name", Show(Trace(engine, "SELECT e.id, e.name AS name_1 FROM emp e JOIN dept d ON d.head = e.id", ["id", "name_1"])));
    }

    [Theory]
    [InlineData("duckdb", "main.fresh is not in this database's cached metadata")]
    [InlineData("oracle", "APP.FRESH is not in this schema's cached metadata")]
    public void A_table_the_snapshot_lacks_costs_its_own_columns_and_asks_for_newer_metadata(string engine, string why)
    {
        var traced = Trace(engine, "SELECT e.id, f.n, name FROM emp e JOIN fresh f ON f.id = e.id", ["id", "n", "name"]);
        Assert.Equal("1.id,-,-", Show(traced)); // name may be fresh's
        Assert.Equal((true, why), (traced.Stale, traced.Why));
        Assert.Equal((null, true, why), Trace(engine, "SELECT * FROM emp e JOIN fresh f ON f.id = e.id", ["id"]) is var star ? (star.Columns, star.Stale, star.Why) : default);
    }

    [Fact]
    public void Oracle_reads_synonyms_rowid_and_apply_in_a_join()
    {
        Assert.Equal("1.id,2.title", Show(Trace("oracle", "SELECT e.id, d.title FROM emp_syn e JOIN dept d ON d.head = e.id", ["ID", "TITLE"])));
        Assert.Equal("1.rowid,2.id", Show(Trace("oracle", "SELECT e.ROWID, d.id FROM emp e JOIN dept d ON d.head = e.id", ["ROWID", "ID"])));
        Assert.Equal("-,2.id", Show(Trace("oracle", "SELECT ROWID, d.id FROM emp e JOIN dept d ON d.head = e.id", ["ROWID", "ID"]))); // whose row
        Assert.Equal("1.id,-", Show(Trace("oracle", "SELECT e.id, x.n FROM emp e CROSS APPLY (SELECT count(*) n FROM dept d WHERE d.head = e.id) x", ["ID", "N"])));
        Assert.Equal("1.id,2.id", Show(Trace("oracle", "SELECT e.id, d.id FROM emp e, dept d WHERE d.head (+) = e.id FOR UPDATE OF e.name", ["ID", "ID"])));
        Assert.Equal("1.id", Show(Trace("oracle", "SELECT app.emp.id FROM app.emp JOIN dept d ON d.head = app.emp.id", ["ID"])));
        Assert.Equal("1.id,-", Show(Trace("oracle", "SELECT e.id, p.column_value FROM emp e, TABLE(e.phones) p", ["ID", "COLUMN_VALUE"])));
        // Two names of one table: the text shows no table twice, the snapshot does.
        var twice = Trace("oracle", "SELECT e.id, s.name FROM emp e JOIN emp_syn s ON s.id = e.mgr", ["ID", "NAME"]);
        Assert.Equal((null, false, "the same table (APP.EMP) appears more than once in the query"), (twice.Columns, twice.Stale, twice.Why));
        Assert.Equal("1.id", Show(Trace("oracle", "SELECT e.id FROM emp e JOIN emp_syn s ON s.id = e.mgr", ["ID"])));
    }

    [Fact]
    public void Duckdb_reads_its_own_joins_and_a_struct_field_is_computed()
    {
        Assert.Equal("1.id,2.id", Show(Trace("duckdb", "SELECT e.id, d.id FROM emp e ASOF JOIN dept d ON d.id <= e.id", ["id", "id"])));
        Assert.Equal("1.id,2.id", Show(Trace("duckdb", "SELECT e.id, d.id FROM emp e POSITIONAL JOIN dept d", ["id", "id"])));
        Assert.Equal("1.id", Show(Trace("duckdb", "SELECT emp.id FROM emp ANTI JOIN dept ON dept.head = emp.id", ["id"])));
        Assert.Equal("1.id,1.name,1.mgr,2.id,2.title,2.head", Show(Trace("duckdb", "FROM emp e JOIN dept d ON d.head = e.id LIMIT 5", ["id", "name", "mgr", "id", "title", "head"])));
        Assert.Equal("1.id,-", Show(Trace("duckdb", "SELECT e.id, name.part FROM emp e JOIN dept d ON d.head = e.id", ["id", "part"])));
        Assert.Equal("1.id,-", Show(Trace("duckdb", "SELECT e.id, e.name.part FROM emp e JOIN dept d ON d.head = e.id", ["id", "part"])));
        Assert.Equal("1.id,3.x", Show(Trace("duckdb", "SELECT main.emp.id, s2.site.x FROM main.emp JOIN s2.site ON true", ["id", "x"])));
        Assert.Equal("1.id", Show(Trace("duckdb", "SELECT n: e.id FROM emp e JOIN dept d ON d.head = e.id", ["n"])));
        // temp.emp hides main.emp, and after USE s2 a bare emp is s2's: the session's state, so a name in two schemas is not resolved.
        foreach (var schema in new[] { "temp", "s2" })
        {
            var two = Duck with { Objects = [.. Duck.Objects, Table(9, schema, "emp", "id", "name", "mgr")] };
            Assert.Equal((null, "table emp exists in more than one schema — write it with its schema (main.emp)"),
                DuckDbResultSources.Trace("SELECT * FROM emp", two, "main", ["id", "name", "mgr"]) is var t ? (t.Columns, t.Why) : default);
            Assert.Equal("1.id", Show(DuckDbResultSources.Trace("SELECT e.id FROM main.emp e JOIN s2.site x ON x.id = e.id", two, "main", ["id"])));
            // Two tables of one name, each with its schema: each column is its own table's.
            Assert.Equal("1.id,9.name", Show(DuckDbResultSources.Trace($"SELECT a.id, b.name FROM main.emp a JOIN {schema}.emp b ON b.id = a.id", two, "main", ["id", "name"])));
        }
    }

    [Fact]
    public void Oracle_tells_two_tables_of_one_name_apart_by_their_schema()
    {
        var two = Ora with { Objects = [.. Ora.Objects, Table(9, "S2", "EMP", "ID", "X")] };
        Assert.Equal("1.id,9.x", Show(OracleResultSources.Trace("SELECT a.id, b.x FROM emp a JOIN s2.emp b ON b.id = a.id", two, "APP", ["ID", "X"])));
        Assert.Equal("9.id,9.x,1.id", Show(OracleResultSources.Trace("SELECT s2.emp.*, app.emp.id FROM app.emp JOIN s2.emp ON s2.emp.id = app.emp.id", two, "APP", ["ID", "X", "ID"])));
    }

    [Theory]
    [InlineData("duckdb")]
    [InlineData("oracle")]
    public void A_joined_result_of_one_tables_columns_is_editable_and_of_two_is_not(string engine)
    {
        IDataEditDialect dialect = engine == "duckdb" ? ((IDbProvider)new DuckDbProvider()).DataEdit! : ((IDbProvider)TestOracle.Supported()).DataEdit!;
        ResultEditInfo Analyze(string sql, params string[] names)
        {
            var traced = Trace(engine, sql, names);
            var columns = names.Select((n, i) => new ResultColumn { Name = n, TypeName = "x", ArrowType = "utf8", Ordinal = i }).ToArray();
            return EditabilityAnalyzer.Analyze(dialect, columns, traced.Columns, engine == "duckdb" ? Duck : Ora, _ => [], traced.Why, traced.Stale);
        }
        var one = Analyze("SELECT e.id, e.name, upper(d.title) AS t FROM emp e JOIN dept d ON d.head = e.id", "id", "name", "t");
        Assert.True(one.Editable, one.Reason);
        Assert.Equal([0], one.KeyOrdinals);
        Assert.True(one.Columns[2].Locked);
        var two = Analyze("SELECT e.id, e.name, d.title FROM emp e JOIN dept d ON d.head = e.id", "id", "name", "title");
        Assert.False(two.Editable);
        Assert.StartsWith("Read-only: query reads more than one table", two.Reason);
    }

    // ------------------------------------------------------------------------------- one table read twice

    /// <summary>Why each engine refuses the statement's shape (null: it does not), by engine name.</summary>
    static IEnumerable<(string Engine, string? Refusal)> Shapes(string sql)
    {
        yield return ("postgres", new PostgresProvider().ResultEditRefusal(sql, 0, null));
        yield return ("cockroachdb", ((IDbProvider)new CockroachDbProvider()).ResultEditRefusal(sql, 0, null));
        yield return ("sqlite", new SqliteProvider().ResultEditRefusal(sql, 0, null));
        yield return ("duckdb", new DuckDbProvider().ResultEditRefusal(sql, 0, null));
        yield return ("oracle", OracleResultSources.EditRefusal(sql, null));
        yield return ("sqlserver", ResultSources(sql));
    }

    static string? ResultSources(string sql)
    {
        var snap = Snap("dbo", s => s);
        var p = new SqlServerProvider();
        return p.ResultEditRefusal(sql, 0, snap);
    }

    const string Twice = "the same table (emp) appears more than once in the query";

    [Theory]
    [InlineData("SELECT e.* FROM emp e JOIN emp m ON m.id = e.mgr")]
    [InlineData("SELECT m.id, m.name FROM emp e JOIN emp m ON m.id = e.mgr WHERE e.name = 'x' ORDER BY m.id")]
    [InlineData("SELECT e.id, e.name AS n, e.mgr + 1 AS next, upper(e.name) AS u, count(*) OVER (PARTITION BY e.mgr ORDER BY e.id) AS c FROM emp e JOIN emp m ON m.id = e.mgr")]
    // Outer joins: the shown side's row, or no row (all NULL, a key that matches nothing).
    [InlineData("SELECT m.id, m.name FROM emp e LEFT JOIN emp m ON m.id = e.mgr")]
    [InlineData("SELECT e.id, e.name FROM emp e FULL JOIN emp m ON m.id = e.mgr")]
    [InlineData("SELECT emp.id, emp.name FROM emp JOIN emp m ON m.id = emp.mgr")]
    [InlineData("SELECT e.id, CASE WHEN e.mgr IS NULL THEN 'top' ELSE 'x' END AS k, CAST(e.id AS varchar) AS t FROM emp e JOIN emp m ON m.id = e.mgr")]
    [InlineData("SELECT d.id, d.title FROM dept d JOIN emp e ON e.id = d.head JOIN emp m ON m.id = e.mgr")] // no column of the repeated table at all
    public void One_alias_of_a_self_join_is_exact(string sql)
    {
        foreach (var (engine, refusal) in Shapes(sql)) Assert.True(refusal == null, $"{engine}: {refusal}");
    }

    [Theory]
    // A subquery, a CTE or a lateral query beside the table: its rows only choose which rows of e are shown.
    [InlineData("SELECT e.* FROM emp e JOIN (SELECT mgr FROM emp GROUP BY mgr) m ON m.mgr = e.id")]
    [InlineData("WITH m AS (SELECT max(id) AS id FROM emp) SELECT e.id, e.name FROM emp e JOIN m ON m.id = e.id")]
    [InlineData("SELECT a.id FROM emp a JOIN dept b ON b.id IN (SELECT id FROM emp)")]
    [InlineData("SELECT a.id FROM emp a, LATERAL (SELECT id FROM emp WHERE id > a.id) b")]
    public void The_tables_own_row_is_exact_beside_a_query_that_reads_it(string sql)
    {
        foreach (var (engine, refusal) in Shapes(sql).Where(s => s.Engine != "sqlserver")) Assert.True(refusal == null, $"{engine}: {refusal}");
    }

    [Theory]
    [InlineData("SELECT e.id, m.name FROM emp e JOIN emp m ON m.id = e.mgr")]
    [InlineData("SELECT e.id, (m.name) FROM emp e JOIN emp m ON m.id = e.mgr")] // PostgreSQL and SQLite trace it as m.name
    [InlineData("SELECT e.id, upper(m.name) AS boss FROM emp e JOIN emp m ON m.id = e.mgr")]
    [InlineData("SELECT * FROM emp e JOIN emp m ON m.id = e.mgr")]
    [InlineData("SELECT e.id, name FROM emp e JOIN emp m ON m.id = e.mgr")]
    [InlineData("SELECT e.id, (name) FROM emp e JOIN emp m ON m.id = e.mgr")]
    [InlineData("SELECT e.*, m.* FROM emp e JOIN emp m ON m.id = e.mgr")]
    [InlineData("SELECT e.id, x.id FROM emp e JOIN emp m ON m.id = e.mgr JOIN emp x ON x.id = m.mgr")]
    [InlineData("SELECT q.id FROM emp e JOIN emp m ON m.id = e.mgr")] // a qualifier that names nothing here
    public void Anything_of_another_alias_a_star_or_an_unqualified_column_is_still_refused(string sql)
    {
        foreach (var (engine, refusal) in Shapes(sql))
            Assert.Equal((engine, engine == "sqlserver" ? Twice.Replace("emp", "dbo.emp") : Twice), (engine, refusal));
    }

    [Theory]
    [InlineData("SELECT d.id, d.name FROM (SELECT a.id, b.name FROM emp a JOIN emp b ON b.id = a.mgr) d")]
    [InlineData("SELECT d.id FROM (SELECT id FROM emp) d JOIN emp e ON e.id = d.id")] // through a derived table: not looked into
    [InlineData("WITH x AS (SELECT id FROM emp) SELECT x.id, e.name FROM emp e JOIN x ON x.id = e.id")]
    [InlineData("(SELECT e.id FROM emp e JOIN emp m ON m.id = e.mgr)")]
    [InlineData("SELECT e.id FROM emp e NATURAL JOIN emp m")]
    [InlineData("SELECT e.* FROM emp e RIGHT JOIN emp m USING (mgr)")] // SQLite gives e.mgr the other side's value there
    public void What_the_scope_does_not_prove_stays_refused(string sql)
    {
        foreach (var (engine, refusal) in Shapes(sql).Where(s => s.Engine != "sqlserver"))
            Assert.Equal((engine, Twice), (engine, refusal));
    }

    [Theory]
    // RETURNING may show either side's columns as the target's (PostgreSQL gives both the table's OID). Before: not refused,
    // because the target of UPDATE and what follows USING stand outside a FROM list. Only a SELECT is proven (OneTable), so a
    // target read again in a condition is refused as well, as DELETE's always was.
    [InlineData("UPDATE emp SET name = m.name FROM emp m WHERE m.id = emp.mgr RETURNING emp.id, m.name", true)]
    [InlineData("DELETE FROM emp USING emp m WHERE m.id = emp.mgr RETURNING emp.id, m.name", true)]
    [InlineData("MERGE INTO emp USING emp m ON m.id = emp.mgr WHEN MATCHED THEN DELETE RETURNING emp.id, m.name", true)]
    [InlineData("DELETE FROM emp USING (SELECT * FROM emp) m WHERE m.id = emp.mgr RETURNING m.*", true)]
    [InlineData("UPDATE emp SET name = 'x' WHERE id IN (SELECT mgr FROM emp) RETURNING *", true)]
    [InlineData("UPDATE emp SET name = d.title FROM dept d WHERE d.head = emp.id RETURNING emp.*", false)]
    [InlineData("INSERT INTO emp (id, name) VALUES (9, 'x') ON CONFLICT (id) DO UPDATE SET name = excluded.name RETURNING *", false)]
    public void A_returning_list_over_the_target_twice_is_refused(string sql, bool refused) => Assert.Equal(refused ? Twice : null, PgResultShape.EditRefusal(sql));

    /// <summary>
    /// The review of 2026-12-16: each was editable, and a run against the engine showed another row's value under the key
    /// (<c>RightRow</c> runs them). Every engine refuses the shape, whichever of them reads the syntax.
    /// </summary>
    [Theory]
    [InlineData("SELECT e.id, d.name FROM emp e LEFT JOIN emp m ON m.id = e.mgr LEFT JOIN LATERAL (SELECT m.name) d ON true")]
    [InlineData("SELECT e.id, d.boss FROM emp e JOIN emp m ON m.id = e.mgr CROSS JOIN LATERAL (SELECT m.name AS boss) d")]
    [InlineData("SELECT e.id, 'm'.'name' FROM emp e JOIN emp m ON m.id = e.mgr")]
    [InlineData("SELECT e.id, 'm'.* FROM emp e JOIN emp m ON m.id = e.mgr")]
    [InlineData("WITH a AS (SELECT * FROM b), b AS (SELECT * FROM emp) SELECT a.id, b.name FROM a JOIN b ON b.id = a.mgr", "b")]
    [InlineData("SELECT e.id, (last) FROM emp e JOIN (SELECT id AS k, name AS last FROM emp) m ON m.k = e.mgr")]
    [InlineData("SELECT e.id, first::varchar(50) FROM emp e JOIN (SELECT id AS k, name AS first FROM emp) m ON m.k = e.mgr")]
    [InlineData("SELECT e.id, CASE WHEN true THEN last END AS n FROM emp e JOIN (SELECT id AS k, name AS last FROM emp) m ON m.k = e.mgr")]
    [InlineData("SELECT a.id, b.name FROM emp a JOIN (TABLE emp) b ON b.id = a.mgr")]
    [InlineData("WITH u AS (UPDATE emp SET mgr = mgr RETURNING id AS k, name) SELECT e.id, u.name FROM emp e JOIN u ON u.k = e.mgr")]
    [InlineData("SELECT m.name AS select, e.id FROM emp e JOIN emp m ON m.id = e.mgr")]
    [InlineData("SELECT e.id, e.name FROM emp e JOIN emp e ON true")] // two items of one alias
    [InlineData("SELECT e.id FROM emp e FROB x JOIN emp m ON m.id = e.mgr")] // not read to the end
    public void A_shape_that_is_not_proven_is_refused(string sql, string table = "emp")
    {
        foreach (var (engine, refusal) in Shapes(sql).Where(s => s.Engine != "sqlserver")) Assert.Equal((engine, $"the same table ({table}) appears more than once in the query"), (engine, refusal));
    }

    [Fact]
    public void Sqlite_takes_a_string_for_a_table_name()
    {
        Assert.Equal(Twice, SqliteResultShape.EditRefusal("SELECT a.id, b.name FROM 'emp' a JOIN emp b ON b.id = a.mgr"));
        Assert.Equal(Twice, SqliteResultShape.EditRefusal("SELECT a.id, b.name FROM emp a, 'emp' AS b"));
    }

    [Fact]
    public void A_name_repeated_in_another_schema_or_as_a_cte_is_held_to_the_same_proof()
    {
        // One alias of a table that is written as a table: exact, whatever the other use is.
        foreach (var sql in new[]
        {
            "SELECT a.id, a.name FROM s1.emp a JOIN s2.emp b ON b.id = a.id",
            "WITH x AS (SELECT id FROM s1.emp) SELECT e.id, e.name FROM emp e JOIN x ON x.id = e.id",
        })
            foreach (var (engine, refusal) in Shapes(sql).Where(s => s.Engine != "sqlserver")) Assert.True(refusal == null, $"{engine}: {refusal}");
        // Both, *, or a CTE that has the table's name (which of the two a name means is the dialect's rule): refused.
        foreach (var sql in new[]
        {
            "SELECT a.id, b.x FROM s1.emp a JOIN s2.emp b ON b.id = a.id",
            "SELECT * FROM s1.emp a JOIN s2.emp b ON b.id = a.id",
            "WITH emp AS (SELECT id, name FROM s1.emp WHERE id > 1) SELECT id, name FROM emp",
            "WITH emp AS (SELECT id, name FROM s1.emp) SELECT a.id, a.name FROM emp a JOIN emp b ON b.id = a.id",
            "WITH emp AS (SELECT id, name FROM s1.emp) SELECT e.id, e.name FROM emp JOIN s1.emp e ON e.id = emp.id",
        })
            foreach (var (engine, refusal) in Shapes(sql).Where(s => s.Engine != "sqlserver")) Assert.Equal((engine, Twice), (engine, refusal));
    }

    [Fact]
    public void A_subquery_in_the_select_list_is_no_proof()
    {
        const string sql = "SELECT e.id, (SELECT p.title FROM dept p WHERE p.id = e.id) AS t FROM emp e JOIN emp m ON m.id = e.mgr";
        Assert.Equal(Twice, SqliteResultShape.EditRefusal(sql));
        Assert.Equal(Twice, PgResultShape.EditRefusal(sql));
        // Without a repeated table it costs no edit but on SQLite, where it reads the table again.
        Assert.Null(PgResultShape.EditRefusal("SELECT e.id, (SELECT name FROM emp p WHERE p.id = e.id + 1) AS t FROM emp e"));
        Assert.Equal(Twice, SqliteResultShape.EditRefusal("SELECT e.id, (SELECT name FROM emp p WHERE p.id = e.id + 1) AS t FROM emp e"));
    }

    [Fact]
    public void A_lateral_subquery_is_refused_where_the_driver_traces_through_it()
    {
        // LEFT JOIN LATERAL: NULL by e.name's origin where the join found nothing.
        const string sql = "SELECT e.id, d.name FROM emp e LEFT JOIN LATERAL (SELECT e.name) d ON e.id > 2";
        Assert.StartsWith("the query reads a LATERAL subquery", PgResultShape.EditRefusal(sql));
        Assert.Null(PgResultShape.EditRefusal("SELECT e.id, e.name FROM emp e LEFT JOIN LATERAL (SELECT title FROM dept) d ON true"));
        Assert.Null(OracleResultSources.EditRefusal(sql, null)); // traced from the text: d's columns have no origin
    }

    [Fact]
    public void Mysql_is_checked_where_a_subquery_or_a_cte_hides_the_alias()
    {
        IDbProvider[] family = [new MySqlProvider(), new TiDbProvider()];
        foreach (var p in family)
        {
            string? Refusal(string sql) => p.ResultEditRefusal(sql, 0, null);
            Assert.Equal(Twice, Refusal("SELECT d.id, d.name FROM (SELECT a.id, b.name FROM emp a JOIN emp b ON b.id = a.mgr) d"));
            Assert.Equal(Twice, Refusal("WITH d AS (SELECT a.id, b.name FROM emp a JOIN emp b ON b.id = a.mgr) SELECT d.id, d.name FROM d"));
            Assert.StartsWith("its columns come through a subquery or CTE", Refusal("SELECT d.id, d.name FROM (SELECT id, mgr AS name FROM emp) d"));
            Assert.StartsWith("its columns come through a subquery or CTE", Refusal("SELECT dept.id FROM (SELECT id FROM emp) dept"));
            // The protocol names each column's own alias: told apart there (MySqlProvider.ResultOrigins).
            Assert.Null(Refusal("SELECT a.id, b.name FROM emp a JOIN emp b ON b.id = a.mgr"));
            Assert.Null(Refusal("SELECT e.id, e.name FROM emp e JOIN (SELECT mgr FROM emp) d ON d.mgr = e.id"));
            Assert.Null(Refusal("SELECT id, name FROM emp WHERE id IN (SELECT mgr FROM emp)"));
        }
    }

    [Fact]
    public void Thousands_of_repeated_names_are_decided_in_proportion()
    {
        // Before: 3.5 s at 4,000 CTEs (each repeated name read the whole select list, each reference every CTE).
        const int n = 4_000;
        foreach (var sql in new[]
        {
            $"WITH {string.Join(", ", Enumerable.Range(0, n).Select(i => $"c{i} AS (SELECT id FROM emp{(i > 0 ? $" JOIN c{i - 1} USING (id)" : "")})"))} SELECT e.id FROM emp e JOIN c{n - 1} x ON x.id = e.id",
            $"SELECT a0.id FROM {string.Join(" JOIN ", Enumerable.Range(0, n).Select(i => $"emp a{i} ON a{i}.id = {i}"))}",
            $"SELECT {string.Join(", ", Enumerable.Range(0, n).Select(i => $"a.c{i}"))} FROM {string.Join(", ", Enumerable.Range(0, n).Select(i => $"t{i}, t{i} x{i}"))}, emp a",
        })
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            PgResultShape.EditRefusal(sql);
            Assert.True(watch.Elapsed < TestTime.Of(TimeSpan.FromSeconds(3)), $"{sql[..60]}…: {watch.Elapsed}");
        }
    }

    // ------------------------------------------------------------------------------- views the driver sees through

    [Fact]
    public void A_view_is_read_only_where_the_driver_names_the_tables_under_it()
    {
        // SQLite (measured) names emp for both columns of `CREATE VIEW v_emp AS SELECT a.id, b.name FROM emp a JOIN emp b …`.
        var snap = Snap("main", s => s);
        string? Sqlite(string sql) => new SqliteProvider().ResultEditRefusal(sql, 0, snap);
        foreach (var sql in new[]
        {
            "SELECT * FROM v_emp", "SELECT e.id, v.name FROM emp e JOIN v_emp v ON v.id = e.id", "SELECT e.id, (v.name) FROM emp e JOIN v_emp v ON v.id = e.id",
            "SELECT e.id, name FROM emp e JOIN v_emp v ON v.id = e.id", "SELECT id, (SELECT name FROM v_emp LIMIT 1) FROM emp", "SELECT d.* FROM (SELECT * FROM v_emp) d",
            "WITH x AS (SELECT * FROM v_emp) SELECT * FROM x", "SELECT v.id, v.name FROM 'v_emp' v", "SELECT 'v'.id, 'v'.name FROM v_emp v, dept e",
            // A comma after a join's condition.
            "SELECT v.id, v.name FROM emp e JOIN dept d ON d.id <> e.id, v_emp v", "SELECT v.id, v.name FROM emp e JOIN dept d USING (id), v_emp v",
            // Not read to the end, and the text names the view.
            "SELECT e.id FROM emp e PIVOT (v_emp)",
        })
            Assert.Equal((sql, "main.v_emp is a view"), (sql, Sqlite(sql)));
        // The view only chooses the rows: the columns shown are the table's.
        Assert.Null(Sqlite("SELECT e.* FROM emp e JOIN v_emp v ON v.id = e.id"));
        Assert.Null(Sqlite("SELECT e.id, upper(e.name) FROM emp e JOIN v_emp v ON v.id = e.id"));
        Assert.Null(Sqlite("SELECT * FROM emp WHERE id IN (SELECT id FROM v_emp)"));
        Assert.Null(Sqlite("SELECT * FROM emp"));
        IDbProvider[] through = [new MySqlProvider(), new TiDbProvider(), new CockroachDbProvider()];
        foreach (var p in through)
        {
            Assert.Equal("main.v_emp is a view", p.ResultEditRefusal("SELECT e.id, v.name FROM emp e JOIN v_emp v ON v.id = e.id", 0, snap));
            Assert.Null(p.ResultEditRefusal("SELECT e.* FROM emp e JOIN v_emp v ON v.id = e.id", 0, snap));
        }
        // Under ANSI_QUOTES "v_emp" is a name; the session's mode is not known, so the text is read both ways.
        Assert.Equal("main.v_emp is a view", new MySqlProvider().ResultEditRefusal("SELECT * FROM \"v_emp\"", 0, snap));
        // A view in an earlier schema of the search path, or SQLite's temp: an unqualified name may be it.
        var early = Snap("public", s => s);
        early = early with { Objects = [.. early.Objects, new SnapObject { Id = 9, Schema = "early", Name = "dept", Kind = ObjectKind.View }] };
        Assert.Equal("early.dept is a view with a table's name — write the table with its schema to edit it", new CockroachDbProvider().ResultEditRefusal("SELECT id FROM dept", 0, early));
        Assert.Null(new CockroachDbProvider().ResultEditRefusal("SELECT id FROM public.dept", 0, early));
    }
}
