using System.Data.Common;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.Oracle;
using Querithm.Intelligence.PgSql;
using Querithm.Intelligence.PgSql.Structure;
using Querithm.Intelligence.Sqlite;
using Querithm.Providers.DuckDb;
using Querithm.Providers.MySql;
using Querithm.Providers.Oracle;
using Querithm.Providers.Postgres;
using Querithm.Providers.Postgres.CockroachDb;
using Querithm.Providers.Sqlite;

namespace Querithm.Tests;

/// <summary>
/// <see cref="ResultProof"/>: which columns of a result the statement's text proves to be one row of one table. The engines
/// themselves judge the same in <see cref="RightRow"/> (random statements, and the ones that once wrote a wrong row).
/// </summary>
public sealed class ResultProofTests
{
    const string Twice = "the same table (emp) appears more than once in the query",
        Subquery = "some of its columns come through a subquery or CTE in FROM, and the server does not say which table they are from",
        Beside = "the query reads a LATERAL subquery, whose columns may be those of a table beside it",
        Changes = "the statement also changes rows, so the ones shown may be as they were before it",
        Rollup = "ROLLUP, CUBE and GROUPING SETS show NULL where the row has a value";

    static SnapObject Table(long id, string name, params string[] columns) => new()
    {
        Id = id, Schema = "main", Name = name, Kind = ObjectKind.Table,
        Columns = [.. columns.Select((c, i) => new SnapColumn { Name = c, Type = "int", Pk = i == 0, Ordinal = i + 1 })],
    };

    static readonly SchemaSnapshot Snap = new()
    {
        ProfileId = "p", Database = "main", Status = SnapshotStatus.Fresh, Fks = [],
        Objects = [Table(1, "emp", "id", "name", "mgr"), Table(2, "dept", "id", "title", "head"), new SnapObject { Id = 3, Schema = "main", Name = "v_emp", Kind = ObjectKind.View }],
    };

    /// <summary>What each engine whose driver names a table through a subquery takes from it (<see cref="ResultProof.Describe"/>).</summary>
    static IEnumerable<(string Engine, string Proof)> Proofs(string sql)
    {
        yield return ("postgres", PgResultShape.Read(sql).Describe());
        yield return ("cockroachdb", PgResultShape.ReadCockroach(sql, null).Describe());
        yield return ("sqlite", SqliteResultShape.Read(sql).Describe());
    }

    static ResultProof MySql(string sql) =>
        ResultProof.Read([.. Querithm.Intelligence.MySql.MySqlTokenizer.Tokenize(sql).Select(Querithm.Intelligence.MySql.MySqlCompletion.ToPg).Where(t => !t.IsTrivia)], StatementStructureTests.Rules["mysql"], ResultProof.Tracing.ByAlias);

    static readonly Dictionary<string, IDbProvider> Drivers = new()
    {
        ["postgres"] = new PostgresProvider(), ["cockroachdb"] = new CockroachDbProvider(), ["mysql"] = new MySqlProvider(), ["tidb"] = new TiDbProvider(), ["sqlite"] = new SqliteProvider(),
    };

    static void Refused(string sql, string reason, params string[] engines)
    {
        foreach (var engine in engines.Length > 0 ? engines : [.. Drivers.Keys]) Assert.Equal((engine, reason), (engine, Drivers[engine].ResultEditRefusal(sql, 0, null)));
    }

    /// <summary>
    /// A computed column is locked whatever the driver says: PostgreSQL and SQLite trace <c>(m.name)</c>, and PostgreSQL
    /// <c>name::varchar(50)</c>, to the column itself.
    /// </summary>
    [Theory]
    [InlineData("SELECT e.id, (m.name) FROM emp e JOIN emp m ON m.id = e.mgr", "emp, -")]
    [InlineData("SELECT e.id, upper(m.name) AS boss FROM emp e JOIN emp m ON m.id = e.mgr", "emp, -")]
    [InlineData("SELECT e.id, (name) FROM emp e JOIN emp m ON m.id = e.mgr", "emp, -")]
    [InlineData("SELECT e.*, m.name || '!' AS x, current_timestamp FROM emp e JOIN emp m ON m.id = e.mgr", "emp*, -, -")]
    [InlineData("SELECT e.id, e.mgr IS DISTINCT FROM m.mgr AS moved, e.name FROM emp e JOIN emp m ON m.id = e.mgr", "emp, -, emp")]
    [InlineData("SELECT e.id, lag(e.name) OVER (ORDER BY e.id) AS b, first_value(m.name) OVER (PARTITION BY m.id) FROM emp e JOIN emp m ON m.id = e.mgr", "emp, -, -")]
    [InlineData("SELECT q.id FROM emp e JOIN emp m ON m.id = e.mgr", ResultProof.NotRead)] // a qualifier that names nothing here
    [InlineData("SELECT d.id, d.name FROM (SELECT a.id, b.name FROM emp a JOIN emp b ON b.id = a.mgr) d", Twice)]
    [InlineData("SELECT d.id FROM (SELECT id FROM emp) d JOIN emp e ON e.id = d.id", "emp")]
    [InlineData("SELECT d.id, e.name FROM (SELECT id FROM emp) d JOIN emp e ON e.id = d.id", Twice)]
    [InlineData("WITH x AS (SELECT id FROM emp) SELECT x.id, e.name FROM emp e JOIN x ON x.id = e.id", Twice)]
    [InlineData("WITH x AS (SELECT id, name FROM emp) SELECT a.id, b.name FROM x a JOIN x b ON b.id > a.id", Twice)]
    [InlineData("WITH x AS (SELECT id, name FROM emp), y AS (SELECT * FROM x) SELECT y.* FROM y", "emp*")]
    [InlineData("WITH x (a, b) AS (SELECT id, name FROM emp) SELECT a, b FROM x", "emp, emp")]
    [InlineData("WITH x AS (SELECT id FROM emp) SELECT e.* FROM emp e WHERE e.id IN (SELECT id FROM x)", "emp*")]
    [InlineData("SELECT e.id FROM emp e NATURAL JOIN emp m", "emp")]
    [InlineData("SELECT e.id, d.name FROM emp e LEFT JOIN emp m ON m.id = e.mgr LEFT JOIN LATERAL (SELECT m.name) d ON true", "emp, -")]
    [InlineData("SELECT e.id, d.boss FROM emp e JOIN emp m ON m.id = e.mgr CROSS JOIN LATERAL (SELECT m.name AS boss) d", "emp, -")]
    [InlineData("SELECT d.name FROM emp e LEFT JOIN LATERAL (SELECT e.name) d ON e.id > 2", Beside)] // NULL by e.name's origin where the join found nothing
    [InlineData("SELECT e.id, e.name FROM emp e LEFT JOIN LATERAL (SELECT title FROM dept) d ON true", "emp, emp")]
    [InlineData("SELECT e.id, (last) FROM emp e JOIN (SELECT id AS k, name AS last FROM emp) m ON m.k = e.mgr", "emp, -")]
    [InlineData("SELECT e.id, first::varchar(50) FROM emp e JOIN (SELECT id AS k, name AS first FROM emp) m ON m.k = e.mgr", "emp, -", "postgres cockroachdb")]
    [InlineData("SELECT e.id, CASE WHEN true THEN last END AS n FROM emp e JOIN (SELECT id AS k, name AS last FROM emp) m ON m.k = e.mgr", "emp, -")]
    [InlineData("SELECT m.name AS select, e.id FROM emp e JOIN emp m ON m.id = e.mgr", Twice, "postgres cockroachdb")]
    [InlineData("SELECT a.id, b.name FROM emp a JOIN (TABLE emp) b ON b.id = a.mgr", "emp, -", "postgres cockroachdb")]
    [InlineData("WITH u AS (UPDATE emp SET mgr = mgr RETURNING id AS k, name) SELECT e.id, u.name FROM emp e JOIN u ON u.k = e.mgr", Changes, "postgres cockroachdb")]
    [InlineData("SELECT e.id, e.name FROM emp e JOIN emp e ON true", ResultProof.NotRead)] // two items of one alias
    [InlineData("SELECT e.id FROM emp e FROB x JOIN emp m ON m.id = e.mgr", ResultProof.NotRead)] // not read to the end
    [InlineData("SELECT e.* FROM emp e JOIN (SELECT head, count(*) AS n FROM dept GROUP BY head) x ON x.head = e.id", "emp*")]
    [InlineData("SELECT e.*, x.n FROM emp e JOIN (SELECT mgr, count(*) AS n FROM emp GROUP BY mgr) x ON x.mgr = e.id", "emp*, -", "postgres cockroachdb")]
    [InlineData("SELECT id, name FROM emp GROUP BY ROLLUP (id, name)", Rollup, "postgres cockroachdb")]
    [InlineData("SELECT d.id, d.name FROM (SELECT id, name FROM emp GROUP BY GROUPING SETS ((id, name), (id))) d", Rollup, "postgres cockroachdb")]
    [InlineData("WITH a AS (SELECT * FROM emp), b AS (SELECT x.* FROM a x, a y), c AS (SELECT x.* FROM b x, b y) SELECT * FROM c", "emp*")]
    [InlineData("(SELECT e.id FROM emp e)", "emp")]
    public void Each_column_is_the_table_use_it_is_proven_to_be(string sql, string proof, string engines = "postgres cockroachdb sqlite")
    {
        foreach (var (engine, shown) in Proofs(sql)) if (engines.Split(' ').Contains(engine)) Assert.Equal((engine, proof), (engine, shown));
    }

    /// <summary>
    /// A comma after a join's condition starts another table, whatever the columns before it are called (review of b789da7: the
    /// FROM list was taken to end at the column, and the second table's status was written into the first's row).
    /// </summary>
    [Theory]
    [InlineData("group")]
    [InlineData("order")]
    [InlineData("limit")]
    [InlineData("offset")]
    [InlineData("window")]
    [InlineData("from")]
    public void A_column_named_like_a_clause_ends_no_from_list(string column)
    {
        const string twice = "the same table (task) appears more than once in the query";
        Refused($"SELECT a.id, b.status FROM task a JOIN kw k ON k.{column} = 1, task b WHERE b.id = a.parent", twice);
        Refused($"SELECT a.id, b.status, k.{column} FROM task a JOIN kw k USING (id), task b WHERE b.id = a.parent", twice);
        Assert.Equal("task, kw", PgResultShape.Read($"SELECT a.id, k.{column} FROM task a JOIN kw k ON k.{column} = 1, task b").Describe());
    }

    [Theory]
    [InlineData("FETCH 1 FROM c")]
    [InlineData("EXECUTE q")]
    [InlineData("EXECUTE IMMEDIATE 'SELECT a.id, b.name FROM emp a, emp b'")]
    [InlineData("CALL p()")]
    [InlineData("EXPLAIN SELECT * FROM emp")]
    [InlineData("SHOW TABLES")]
    [InlineData("DO $$ BEGIN END $$")]
    [InlineData("PRAGMA table_info(emp)")]
    [InlineData("VALUES (1, 'x')")]
    [InlineData("MERGE INTO emp USING emp m ON m.id = emp.mgr WHEN MATCHED THEN DO NOTHING RETURNING emp.id, m.name")]
    public void Rows_of_a_statement_whose_query_is_not_the_text_are_refused(string sql)
    {
        Refused(sql, ResultProof.NotASelect);
        // DuckDB and Oracle predict from the text: nothing is, so nothing is editable.
        Assert.Null(DuckDbTrace(sql).Columns);
        Assert.Null(OracleResultSources.Trace(sql, Snap, "MAIN", ["ID", "NAME"]).Columns);
    }

    static TracedOrigins DuckDbTrace(string sql, params string[] names) => Querithm.Intelligence.DuckDb.DuckDbResultSources.Trace(sql, Snap, "main", names.Length > 0 ? names : ["id", "name"]);

    [Fact]
    public void What_is_not_the_tables_current_row_is_refused()
    {
        Refused("SELECT id FROM emp; SELECT id, name FROM emp", "the text holds several statements, and which of them returned these rows is not known");
        Refused("SELECT e. id, m.title FROM emp e, dept m", ResultProof.NotRead);
        Refused("SELECT \"t\".id, b.name FROM U&\"t\\0061sk\" t, emp b", ResultProof.NotRead, "postgres");
        // Old versions of rows stand under the keys of the current ones.
        Refused("SELECT * FROM emp AS OF SYSTEM TIME '-10s'", ResultProof.AnotherTime, "cockroachdb");
        Refused("SELECT * FROM emp AS OF TIMESTAMP '2026-01-01' e", ResultProof.AnotherTime, "tidb");
        Refused("SELECT * FROM emp FOR SYSTEM_TIME ALL", ResultProof.AnotherTime, "mysql");
        Refused("SELECT e.id, e.name FROM dept d JOIN emp FOR SYSTEM_TIME AS OF '2026-01-01' e ON e.id = d.head", ResultProof.AnotherTime, "mysql");
        Refused("SELECT * FROM emp PARTITION (p_hist)", "the query reads a partition by name, and a partition may hold old versions of rows (MariaDB) — leave PARTITION out to edit the rows", "mysql");
        Assert.Null(DuckDbTrace("SELECT id, name FROM emp AT (VERSION => 1)").Columns);
        Assert.Null(OracleResultSources.Trace("SELECT id, name FROM emp AS OF TIMESTAMP SYSDATE - 1", Snap, "MAIN", ["ID", "NAME"]).Columns);
        Refused("SELECT id, name FROM emp GROUP BY id, name WITH ROLLUP", Rollup, "mysql", "tidb");
        Refused("SELECT e.id, e.name FROM emp e /*! JOIN emp m ON m.id = e.mgr */", "the statement holds an executable comment (/*! … */), which Querithm does not read", "mysql", "tidb");
        Refused("SELECT id, name, max(mgr) FROM emp", "an aggregate makes one row of many, and its other columns may be any of theirs", "mysql", "tidb", "sqlite");
        foreach (var engine in new[] { "mysql", "tidb", "sqlite" })
            Assert.Equal("GROUP BY does not name the table's primary key, so a row may show the values of several", Drivers[engine].ResultEditRefusal("SELECT id, name FROM emp GROUP BY mgr", 0, Snap));
        Refused("SELECT e.* FROM emp e RIGHT JOIN emp m USING (mgr)", "a RIGHT or FULL JOIN with USING may show the other table's value in a column of this one", "sqlite");
    }

    [Fact]
    public void A_group_of_one_row_is_that_row()
    {
        string Lite(string sql) => SqliteResultShape.Read(sql, Snap).Describe();
        Assert.Equal("emp, emp, -", Lite("SELECT id, name, count(*) FROM emp GROUP BY id"));
        Assert.Equal("emp, -", Lite("SELECT e.id, count(*) FROM emp e LEFT JOIN dept d ON d.head = e.id GROUP BY e.id, d.id"));
        // Only the shown table's key is asked for: the other's columns may be any of the group's, and are locked.
        Assert.Equal("emp, emp, -", Lite("SELECT e.id, e.name, count(d.id) FROM emp e LEFT JOIN dept d ON d.head = e.id GROUP BY e.id, e.name"));
        Assert.Equal("emp, -", Lite("SELECT e.id, d.title FROM emp e LEFT JOIN dept d ON d.head = e.id GROUP BY e.id"));
        Assert.StartsWith("GROUP BY does not name", Lite("SELECT e.name, d.title FROM emp e LEFT JOIN dept d ON d.head = e.id GROUP BY e.name"));
        Assert.Null(Drivers["mysql"].ResultEditRefusal("SELECT id, name, count(*) FROM emp GROUP BY id", 0, Snap));
    }

    [Theory]
    [InlineData("UPDATE emp SET name = m.name FROM emp m WHERE m.id = emp.mgr RETURNING emp.id, m.name", Twice)]
    [InlineData("UPDATE emp SET name = m.name FROM emp m WHERE m.id = emp.mgr RETURNING emp.id, emp.name", "emp, emp")]
    [InlineData("UPDATE emp SET name = 'x' WHERE id IN (SELECT mgr FROM emp) RETURNING *", "emp*")]
    [InlineData("UPDATE emp SET name = d.title FROM dept d WHERE d.head = emp.id RETURNING emp.*", "emp*")]
    [InlineData("UPDATE emp SET name = 'x' RETURNING id, old.name, new.name", "emp, -, -")]
    [InlineData("DELETE FROM emp USING emp m WHERE m.id = emp.mgr RETURNING emp.id, m.name", ResultProof.Deleted)]
    [InlineData("INSERT INTO emp (id, name) VALUES (9, 'x') ON CONFLICT (id) DO UPDATE SET name = excluded.name RETURNING *", "emp*")]
    // The target with a column list was taken for a function, and the subquery's table for the only one (review of b789da7).
    [InlineData("INSERT INTO emp (id, name, mgr) VALUES (9, 'x', 1) RETURNING id, (SELECT name FROM emp WHERE id = 1)", "emp, -")]
    [InlineData("INSERT INTO emp (id, name) SELECT e.id, e.name FROM emp e RETURNING id, name", "emp, emp")]
    [InlineData("WITH n AS (SELECT 9 AS id) INSERT INTO emp (id, name) SELECT id, 'x' FROM n RETURNING emp.id, upper(name)", "emp, -")]
    public void A_returning_list_gives_the_targets_row(string sql, string proof) => Assert.Equal(proof, PgResultShape.Read(sql).Describe());

    [Fact]
    public void Replace_and_sqlites_update_returning_read_the_target_alone()
    {
        const string sql = "REPLACE INTO emp (id, name) VALUES (1, 'x') RETURNING id, name, (SELECT name FROM emp WHERE id = 2)";
        Assert.Equal("emp, emp, -", SqliteResultShape.Read(sql).Describe());
        Assert.Equal("emp, emp, -", MySql(sql).Describe()); // MariaDB
        Assert.Equal("emp, -", SqliteResultShape.Read("UPDATE emp SET name = d.title FROM dept d WHERE d.head = emp.id RETURNING id, d.title").Describe());
    }

    [Fact]
    public void A_cte_that_reads_a_later_one_is_not_followed()
    {
        // SQLite's a reads the CTE b; CockroachDB's reads a table b.
        foreach (var with in new[] { "WITH", "WITH RECURSIVE" })
            foreach (var (engine, proof) in Proofs($"{with} a AS (SELECT * FROM b), b AS (SELECT * FROM emp) SELECT a.id, b.name FROM a JOIN b ON b.id = a.mgr"))
                Assert.True(proof is "-, emp" or "the same table (b) appears more than once in the query", $"{engine}: {proof}");
    }

    [Fact]
    public void Mysql_takes_nothing_from_the_server_through_a_subquery()
    {
        foreach (var sql in new[]
        {
            "SELECT d.id, d.name FROM (SELECT a.id, b.name FROM emp a JOIN emp b ON b.id = a.mgr) d", "WITH d AS (SELECT a.id, b.name FROM emp a JOIN emp b ON b.id = a.mgr) SELECT d.id, d.name FROM d",
            "SELECT dept.id FROM (SELECT id FROM emp) dept", "SELECT * FROM emp e JOIN (SELECT id FROM dept) d ON d.id = e.id",
        })
            Refused(sql, Subquery, "mysql", "tidb");
        Assert.Equal("emp*", MySql("SELECT e.* FROM emp e JOIN (SELECT head, count(*) n FROM dept GROUP BY head) x ON x.head = e.id").Describe());
        Assert.Equal("emp, emp, -", MySql("SELECT e.id, e.name, d.n FROM emp e JOIN (SELECT mgr, count(*) AS n FROM emp GROUP BY mgr) d ON d.mgr = e.id").Describe());
        // A bare name the subquery certainly does not have is the table's.
        Assert.Equal("-, emp", MySql("SELECT mgr, name FROM emp e JOIN (SELECT mgr AS mgr, count(*) AS n FROM emp GROUP BY mgr) d ON d.mgr = e.id").Describe());
        Assert.Equal("emp*", MySql("SELECT e.* FROM emp e JOIN emp m USING (id)").Describe());
        Assert.Equal("emp*", MySql("WITH x AS (SELECT mgr FROM emp) SELECT e.* FROM emp e WHERE e.id IN (SELECT mgr FROM x)").Describe());
        // The driver's alias must be the statement's.
        var proof = MySql("SELECT e.id, e.name FROM emp e, dept d");
        var origins = new TracedOrigins([new ColumnOrigin(1, "id"), new ColumnOrigin(1, "name")]);
        Assert.Equal(2, proof.Keep(origins, [new DriverColumn("db", "emp", "e", "id", "id"), new DriverColumn("db", "emp", "e", "name", "name")]).Columns!.Count(c => c != null));
        Assert.Null(proof.Keep(origins, [new DriverColumn("db", "emp", "e", "id", "id"), new DriverColumn("db", "emp", "m", "name", "name")]).Columns);
    }

    [Fact]
    public void Mysql_text_is_read_in_every_mode_the_session_may_be_in()
    {
        // Under ANSI_QUOTES "v_emp" is a name; under NO_BACKSLASH_ESCAPES the string ends before the UNION.
        Assert.NotNull(Drivers["mysql"].ResultEditRefusal("SELECT * FROM \"v_emp\"", 0, Snap));
        Assert.Equal("the query combines several queries (UNION)", Drivers["mysql"].ResultEditRefusal("SELECT id, name FROM emp WHERE name = 'a\\' UNION SELECT id, name FROM dept -- '", 0, null));
        Assert.Null(Drivers["mysql"].ResultEditRefusal("SELECT id, name FROM emp WHERE name = 'a\\\\b'", 0, null));
    }

    [Fact]
    public void The_drivers_answer_is_held_against_the_text()
    {
        var origins = new TracedOrigins([new ColumnOrigin(1, "id"), new ColumnOrigin(1, "name"), new ColumnOrigin(1, "name")]);
        DriverColumn Emp(string column) => new("public", "emp", null, column, column);
        TracedOrigins Keep(string sql) => PgResultShape.Read(sql).Keep(origins, [Emp("id"), Emp("name"), Emp("name")]);
        string Kept(string sql) => string.Join(',', Keep(sql).Columns!.Select(c => c?.Column ?? "-"));
        // A column the text computes is dropped, the others stay.
        Assert.Equal("id,-,name", Kept("SELECT id, (name), name FROM emp"));
        Assert.Equal("id,name,-", Kept("SELECT emp.*, (name) FROM emp"));
        Assert.Equal("id,name,name", Kept("TABLE public.emp ORDER BY id LIMIT 5"));
        // Another number of columns, a table the text does not name (a view made a moment ago), or the name in another schema than written.
        Assert.Equal(ResultProof.NotRead, Keep("SELECT id, name FROM emp").Why);
        Assert.Equal((null, "the rows of emp come through a view", true), Keep("SELECT * FROM v") is var v ? (v.Columns, v.Why, v.Stale) : default);
        Assert.Null(Keep("SELECT * FROM s1.emp").Columns);
        Assert.Equal(ResultProof.NotRead, PgResultShape.Read("TABLE emp UNION TABLE emp").Refusal);
    }

    /// <summary>
    /// The third review's shapes: a name the subquery gives and the reader misses is the outer table's for the text, and another
    /// column of the same table for the driver. <c>boss</c> stands for emp.name of another row in each.
    /// </summary>
    [Fact]
    public void A_column_is_the_tables_only_where_text_and_driver_name_the_same_one()
    {
        var origins = new TracedOrigins([new ColumnOrigin(1, "id"), new ColumnOrigin(1, "name")]);
        DriverColumn[] Driver(string shown) => [new("main", "emp", null, "id", "id"), new("main", "emp", null, "name", shown)];
        string Kept(ResultProof proof, string shown) => proof.Keep(origins, Driver(shown)) is { Columns: { } c } ? string.Join(',', c.Select(x => x?.Column ?? "-")) : "refused";
        var longName = new string('a', 66);
        foreach (var (sql, shown) in new[]
        {
            ("WITH d(k, x) AS (SELECT id, name FROM emp) SELECT e.id, x FROM emp e JOIN d AS z(p) ON p = e.mgr", "x"),
            ("SELECT x.id, x.boss FROM (SELECT id AS k, name AS boss FROM emp) m CROSS JOIN LATERAL (SELECT q.id, q.boss FROM (SELECT z.id, boss FROM emp z WHERE z.id = m.k + 1) q) x", "boss"),
            ("SELECT x.id, x.boss FROM (SELECT id AS k, name AS boss FROM emp) m CROSS JOIN LATERAL (WITH q AS (SELECT z.id, boss FROM emp z WHERE z.id = m.k + 1) SELECT q.id, q.boss FROM q) x", "boss"),
            ($"SELECT e.id, {longName}_2 FROM emp e JOIN (SELECT id AS k, name AS {longName}_1 FROM emp) m ON m.k = e.mgr", longName[..63]),
        })
            Assert.True(Kept(PgResultShape.Read(sql), shown) is "id,-" or "refused", sql);
        foreach (var (sql, shown) in new[]
        {
            ("SELECT e.id, \"a'b\" FROM emp e JOIN (SELECT id AS k, name AS 'a''b' FROM emp) m ON m.k = e.mgr", "a'b"),
            ("SELECT e.id, \"name:1\" FROM emp e JOIN (SELECT id AS k, name, name FROM emp) m ON m.k = e.mgr", "name:1"),
            ("SELECT x.id, [name:2] FROM emp x JOIN (SELECT id AS k, name, name, name FROM emp) y ON y.k = x.mgr", "name:2"),
            ("WITH m(k, 'x''y') AS (SELECT id, name FROM emp) SELECT e.id, \"x'y\" FROM emp e JOIN m ON m.k = e.mgr", "x'y"),
        })
            foreach (var snapshot in new[] { null, Snap })
                Assert.True(Kept(SqliteResultShape.Read(sql, snapshot), shown) is "id,-" or "refused", sql);
        // The same column under another name in the result, and SQLite's other name of its key.
        Assert.Equal("id,name", Kept(PgResultShape.Read("SELECT e.id, e.name AS boss FROM emp e JOIN emp m ON m.id = e.mgr"), "boss"));
        Assert.Equal("id,name", Kept(PgResultShape.Read("SELECT q.k, q.boss FROM (SELECT id AS k, name AS boss FROM emp) q"), "boss"));
        Assert.Equal("id,name", Kept(SqliteResultShape.Read("SELECT rowid, name FROM emp", Snap), "name"));
        // A star shows the table's own names: another one is a column renamed since the metadata was read.
        var renamed = PgResultShape.Read("SELECT * FROM emp").Keep(origins, Driver("title"));
        Assert.Equal(("id,-", true), (string.Join(',', renamed.Columns!.Select(x => x?.Column ?? "-")), renamed.Stale));
        // emp e (a, b): the names are the statement's.
        Assert.Equal("the query gives the table's columns other names in FROM", PgResultShape.Read("SELECT a, b FROM emp AS e (a, b)").Refusal);
    }

    [Fact]
    public void What_a_name_reaches_on_the_connection_is_the_providers_word()
    {
        var origins = new TracedOrigins([new ColumnOrigin(1, "id"), new ColumnOrigin(1, "name")]);
        DriverColumn[] driver = [new("main", "emp", null, "id", "id"), new("main", "emp", null, "name", "name")];
        var asked = new List<string>();
        var proof = PgResultShape.ReadCockroach("SELECT id, name FROM emp", null);
        Assert.Equal("no", proof.Keep(origins, driver, (schema, name, _) => { asked.Add($"{schema}.{name}"); return "no"; }).Why);
        Assert.Equal([".emp"], asked);
        Assert.Equal(2, proof.Keep(origins, driver, (_, _, _) => null).Columns!.Count(c => c != null));
    }

    static readonly SchemaSnapshot NoObjects = new() { ProfileId = "p", Database = "", Fks = [], Objects = [] };

    /// <summary>
    /// Oracle reads a bare name the current schema does not have from a PUBLIC synonym. A table made (or dropped) under such a name in the same
    /// run changes that before the metadata knows, and its rows were editable as those of the synonym's table (2026-12-25).
    /// </summary>
    [Fact]
    public void Oracle_a_table_made_under_a_public_synonyms_name_is_never_taken_for_the_synonyms()
    {
        var driver = new OracleProvider(Path.GetTempPath());
        SnapObject Emp(int id, string schema) => new() { Id = id, Schema = schema, Name = "EMP", Kind = ObjectKind.Table, Columns = [new SnapColumn { Name = "ID", Type = "NUMBER", Pk = true, Ordinal = 1 }, new SnapColumn { Name = "NAME", Type = "VARCHAR2(20)", Ordinal = 2 }] };
        var synonym = new SnapObject { Id = 3, Schema = "PUBLIC", Name = "EMP", Kind = ObjectKind.Synonym, TargetObjectId = 2 };
        var onlyHr = NoObjects with { Objects = [Emp(2, "HR"), synonym] };
        var both = NoObjects with { Objects = [Emp(1, "ME"), Emp(2, "HR"), synonym] };

        foreach (var may in new[] { "CREATE TABLE emp (id NUMBER, name VARCHAR2(20))", "CREATE TABLE me.\"EMP\" AS SELECT * FROM hr.emp", "DROP TABLE emp PURGE", "BEGIN EXECUTE IMMEDIATE 'CREATE TABLE ' || n || ' (id NUMBER)'; END;" })
        {
            Assert.True(driver.ChangesNames(may, onlyHr), may);
            Assert.True(driver.ChangesNames(may, null), may); // which names are synonyms' is not known
            Assert.False(driver.ChangesNames(may, NoObjects), may);
        }
        foreach (var known in new[] { "CREATE TABLE other (id NUMBER)", "CREATE INDEX emp ON other (id)", "INSERT INTO emp SELECT * FROM hr.emp", "BEGIN UPDATE emp SET name = 'x'; END;", "TRUNCATE TABLE emp" })
            Assert.False(driver.ChangesNames(known, onlyHr), known);

        // What the server said right before the run: EMP is the current schema's own table, or it is not.
        var notOwn = $"{OracleResultSources.OwnMark}";
        var own = $"{notOwn}\0{OracleResultSources.OwnMark}EMP";
        // Every answer that is none, whatever it is called: a new one had this mark, and Oracle's rows were "of an earlier time" (2026-12-26).
        var none = typeof(IDbProvider).GetFields().Where(f => f.IsLiteral && f.Name.StartsWith("Names", StringComparison.Ordinal)).Select(f => (string)f.GetRawConstantValue()!).ToList();
        Assert.Contains(IDbProvider.NamesPast, none);
        Assert.Equal(none.Count, none.Distinct().Count());
        Assert.DoesNotContain(notOwn, none);
        DbColumn[] columns = [new NamedColumn("ID"), new NamedColumn("NAME")];
        TracedOrigins Origins(SchemaSnapshot snapshot, string? names, string sql = "SELECT id, name FROM emp") => driver.ResultOrigins(columns, sql, 0, snapshot, names == null ? "ME" : "ME\0" + names);
        long? Reached(TracedOrigins o) => o.Columns?[0]?.ObjectId;
        Assert.Equal((2L, 1L), (Reached(Origins(onlyHr, null)), Reached(Origins(both, null)))); // nothing changed: the metadata's word
        Assert.Equal((2L, 1L), (Reached(Origins(onlyHr, notOwn)), Reached(Origins(both, own))));
        foreach (var o in new[] { Origins(onlyHr, own), Origins(both, notOwn) })
        {
            Assert.Null(Reached(o));
            Assert.True(o.Stale, o.Why); // read again after the run, the metadata has it
        }
        // With its schema a name is what it says.
        Assert.Equal(2, Reached(Origins(onlyHr, notOwn, "SELECT id, name FROM hr.emp")));
    }

    sealed class NamedColumn : DbColumn { public NamedColumn(string name) => ColumnName = name; }

    [Fact]
    public void A_statement_that_may_change_what_names_mean_is_known_by_what_it_is_not()
    {
        foreach (var harmless in new[] { "SELECT 1", "BEGIN", "START TRANSACTION", "SELECT system_time, tidb_snapshot FROM t", "  -- x\n/* y */ (SELECT 1)", "INSERT INTO t VALUES (1)", "with x as (select 1) select * from x", "COMMIT", "UPDATE t SET a = 1", "SHOW TABLES", "SELECT * FROM page_views", "INSERT INTO renames SELECT * FROM reviews" })
        {
            Assert.False(Drivers["mysql"].ChangesNames(harmless, null), harmless);
            Assert.False(Drivers["cockroachdb"].ChangesNames(harmless, null), harmless);
        }
        foreach (var may in new[] { "SET search_path = a, b", "CALL p()", "EXECUTE s", "DROP VIEW v", "SELECT set_config('search_path', 'a', false)", "RESET ALL", "-- " + new string('x', 5_000) + "\nSET search_path = a",
            "SET TRANSACTION AS OF SYSTEM TIME '-1h'", "BEGIN AS OF SYSTEM TIME '-1h'", "start transaction as of system /* */ time '-1h'", "SET default_transaction_use_follower_reads = on" })
            Assert.True(Drivers["cockroachdb"].ChangesNames(may, null), may);
        // The MySQL family: a temporary table, a name given away, or text that is run from elsewhere. The driver itself follows USE.
        // MariaDB runs a statement inside SET STATEMENT … FOR and a block without a procedure (fourth review).
        foreach (var may in new[]
        {
            "CREATE TEMPORARY TABLE t (a int)", "call p()", "EXECUTE s", "EXECUTE IMMEDIATE @s", "/*!50000 CREATE TEMPORARY */ TABLE t (a int)", "/*! USE other */ SELECT 1", "ALTER TABLE t RENAME TO u", "CREATE VIEW v AS SELECT 1",
            "SET STATEMENT max_statement_time=5 FOR CALL mk()", "set /* x */ statement a=1 for select 1", "BEGIN NOT ATOMIC CALL mk(); END", "IF 1 THEN CALL mk(); END IF", "DO f()", "WHILE 0 DO CALL mk(); END WHILE",
            "SET tidb_snapshot = '2026-01-01'", "SET @@session.TIDB_READ_STALENESS = '-5'", "SET autocommit = 1, system_versioning_asof = '2026-01-01'",
            "START TRANSACTION READ ONLY AS OF TIMESTAMP NOW() - INTERVAL 1 HOUR", "SET TRANSACTION READ ONLY AS /* x */ OF TIMESTAMP '2026-01-01'", "SELECT 1; START TRANSACTION READ ONLY AS OF TIMESTAMP '2026-01-01'",
        })
            Assert.True(Drivers["mysql"].ChangesNames(may, null), may);
        foreach (var known in new[] { "USE other", "SET sql_mode = 'ANSI_QUOTES'", "SET statement_x = 1", "CREATE TABLE t (a int)", "BEGIN", "begin work", "BEGIN;", "LOCK TABLES t READ", "-- only a comment", "START TRANSACTION READ ONLY", "SET TRANSACTION READ ONLY", "SET @note = 'as of now'" })
            Assert.False(Drivers["mysql"].ChangesNames(known, null), known);
        // Under a DELIMITER the batch has several statements; under NO_BACKSLASH_ESCAPES the string ends at its first quote.
        foreach (var may in new[]
        {
            "INSERT INTO t VALUES (1); CREATE TEMPORARY TABLE emp (id int)", "INSERT INTO t VALUES (1); RENAME TABLE emp TO e2; CREATE VIEW emp AS SELECT * FROM e2", "SELECT 1; CALL p()", "COMMIT; EXECUTE s;", "SELECT ';'; DO f()",
            "UPDATE t SET a = 'C:\\'; CREATE TEMPORARY TABLE emp (id int); -- '", "UPDATE t SET a = 'C:\\'; CALL mk(1); -- '", "UPDATE t SET a = 'C:\\'; CALL mk; -- '", "UPDATE t SET a = 'C:\\'; BEGIN NOT ATOMIC CALL mk(); END; -- '",
            "UPDATE t SET a = \"C:\\\"; DROP TEMPORARY TABLE emp; -- \"", "UPDATE t SET a = 'C:\\'; ALTER TABLE emp RENAME TO e2; -- '",
        })
            Assert.True(Drivers["mysql"].ChangesNames(may, null), may);
        foreach (var known in new[]
        {
            "INSERT INTO t VALUES (1); SELECT * FROM t;", "INSERT INTO t VALUES ('a; call me')", "UPDATE t SET note = 'don\\'t drop; ask first'", "UPDATE t SET note = 'don\\'t; call me later'", "UPDATE t SET note = 'don\\'t; if you do, set it'",
            "CREATE PROCEDURE p() BEGIN INSERT INTO t VALUES (1); SELECT * FROM t; END", "CREATE TRIGGER g BEFORE INSERT ON t FOR EACH ROW BEGIN SET NEW.a = 1; SET NEW.b = 2; END",
        })
            Assert.False(Drivers["mysql"].ChangesNames(known, null), known);
        // CockroachDB names the table itself, and a view stands before one only by a path, a name given away or the view itself.
        foreach (var known in new[] { "SET application_name = 'x'", "SET TIME ZONE 'UTC'", "CREATE TABLE t (a int)", "CREATE TEMP TABLE t (a int)", "CREATE UNIQUE INDEX i ON t (a)", "ALTER TABLE t ADD COLUMN b int" })
            Assert.False(Drivers["cockroachdb"].ChangesNames(known, null), known);
        foreach (var may in new[] { "SET \"search_path\" = a", "SET ROLE u", "ALTER TABLE t RENAME TO u", "ALTER TABLE t SET SCHEMA s", "CREATE VIEW v AS SELECT 1", "CREATE FUNCTION f() RETURNS int LANGUAGE SQL AS 'SELECT 1'" })
            Assert.True(Drivers["cockroachdb"].ChangesNames(may, null), may);
        // Oracle and DuckDB: a name given to another object. A table whose name holds the word is none.
        foreach (var (engine, driver) in new (string, IDbProvider)[] { ("oracle", new OracleProvider(Path.GetTempPath())), ("duckdb", new DuckDbProvider()) })
        {
            foreach (var may in new[] { "ALTER TABLE t RENAME TO u", "CREATE OR REPLACE VIEW v AS SELECT 1 AS a FROM t", "BEGIN EXECUTE IMMEDIATE 'CREATE VIEW v AS SELECT 1 FROM t'; END;", "CALL make_view()" })
                Assert.True(driver.ChangesNames(may, null), $"{engine}: {may}");
            foreach (var known in new[] { "SELECT * FROM page_views", "UPDATE reviews SET a = 'rename'", "CREATE TABLE reviews (a int)", "WITH v AS (SELECT * FROM page_views) SELECT * FROM v", "SELECT \"view\" FROM t" })
                Assert.False(driver.ChangesNames(known, NoObjects), $"{engine}: {known}");
        }
        // PostgreSQL and SQLite name the table themselves.
        Assert.False(Drivers["postgres"].ChangesNames("SET search_path = a", null));
        Assert.False(Drivers["sqlite"].ChangesNames("CREATE TEMP VIEW v AS SELECT 1", null));
    }

    /// <summary>TiDB is asked which database the connection is in after these alone: the question resets what the next statement reads of the last.</summary>
    [Theory]
    [InlineData("USE other", true)]
    [InlineData("/* a */ use `other`", true)]
    [InlineData("-- a\nUSE other", true)]
    [InlineData("/*! USE other */", true)]
    [InlineData("/*T! use other */", true)]
    [InlineData("SELECT 1; USE other", true)]
    [InlineData("EXECUTE s", true)] // PREPARE s FROM 'USE other'
    [InlineData("SELECT 1; EXECUTE s", true)]
    [InlineData("SELECT * FROM t WHERE a = 'execute'", false)]
    [InlineData("SELECT 1; SELECT * FROM t USE INDEX (a)", false)]
    [InlineData("UPDATE users SET user_id = 1", false)]
    [InlineData("SELECT * FROM t USE INDEX (a) WHERE b = 'use other'", false)]
    [InlineData("SELECT 1 /* use other */", false)]
    [InlineData("", false)]
    public void A_statement_that_may_switch_the_database_is_known(string sql, bool may) => Assert.Equal(may, Querithm.Intelligence.MySql.MySqlResultShape.MaySwitchDatabase(sql));

    [Theory]
    [InlineData("INSERT INTO lg VALUES (ROW_COUNT())", true)]
    [InlineData("SET @n = row_count ()", true)]
    [InlineData("GET DIAGNOSTICS @n = ROW_COUNT", true)]
    [InlineData("CALL p()", true)]
    [InlineData("/* x */ EXECUTE s", true)]
    [InlineData("BEGIN NOT ATOMIC SELECT * FROM t; END", true)]
    [InlineData("SELECT * FROM t", false)]
    [InlineData("INSERT INTO lg SELECT FOUND_ROWS()", false)]
    [InlineData("UPDATE t SET a = 1", false)]
    public void A_statement_that_reads_the_row_count_before_it_or_runs_one_that_may_is_known(string sql, bool reads)
    {
        Assert.Equal(reads, Drivers["mysql"].ReadsRowCount(sql));
        Assert.Equal(reads, Drivers["tidb"].ReadsRowCount(sql));
        foreach (var engine in new[] { "postgres", "cockroachdb", "sqlite" }) Assert.False(Drivers[engine].ReadsRowCount(sql));
    }

    [Theory]
    [InlineData("5.5.5-10.2.44-MariaDB-log", false)]
    [InlineData("10.3.3-MariaDB", false)]
    [InlineData("10.3.4-MariaDB", true)]
    [InlineData("5.5.5-10.11.6-MariaDB-0+deb12u1", true)]
    [InlineData("11.8.2-MariaDB-ubu2404", true)]
    [InlineData("next-MariaDB", true)]
    public void MariaDB_is_asked_for_the_time_it_reads_only_where_it_has_the_setting(string version, bool asked) =>
        Assert.Equal(asked, Querithm.Providers.MySql.MySqlProvider.HasSystemVersioning(version));

    [Theory]
    [InlineData("SELECT ROW_COUNT()", "ROW_COUNT()")]
    [InlineData("/* x */ INSERT INTO lg SELECT found_rows ()", "FOUND_ROWS()")]
    [InlineData("IF ROW_COUNT() = 0 THEN INSERT INTO t VALUES (1); END IF", "ROW_COUNT()")]
    [InlineData("show warnings limit 5", "SHOW WARNINGS")]
    [InlineData("SHOW COUNT(*) ERRORS", "SHOW ERRORS")]
    [InlineData("GET CURRENT DIAGNOSTICS @n = NUMBER", "GET DIAGNOSTICS")]
    [InlineData("SHOW ERRORS", "SHOW ERRORS")]
    [InlineData("SHOW TABLES LIKE 'warnings'", null)]
    [InlineData("SHOW COLUMNS FROM errors", null)]
    [InlineData("SHOW CREATE TABLE warnings", null)]
    [InlineData("SHOW INDEX FROM shop.errors", null)]
    [InlineData("SELECT 'ROW_COUNT()', row_count FROM t -- ROW_COUNT()", null)]
    [InlineData("SELECT 1; SELECT ROW_COUNT()", null)]
    [InlineData("CREATE PROCEDURE p() SELECT ROW_COUNT()", null)]
    [InlineData("SELECT * FROM warnings", null)]
    [InlineData("", null)]
    public void What_a_run_reads_of_the_run_before_it_is_known_on_the_MySQL_family(string sql, string? reads)
    {
        Assert.Equal(reads, Drivers["mysql"].ReadsEarlierRun(sql));
        Assert.Equal(reads, Drivers["tidb"].ReadsEarlierRun(sql));
        foreach (var engine in new[] { "postgres", "cockroachdb", "sqlite" }) Assert.Null(Drivers[engine].ReadsEarlierRun(sql));
    }

    [Theory]
    [InlineData("IF @@ROWCOUNT = 0 INSERT INTO t VALUES (1)", "@@ROWCOUNT")]
    [InlineData("DECLARE @n int;\nSELECT @n = @@rowcount", "@@ROWCOUNT")]
    [InlineData("DECLARE @n bigint = ROWCOUNT_BIG()", "ROWCOUNT_BIG()")]
    [InlineData("BEGIN TRY IF @@ERROR <> 0 ROLLBACK END TRY BEGIN CATCH THROW END CATCH", "@@ERROR")]
    [InlineData("WHILE @@ROWCOUNT > 0 DELETE TOP (10) FROM t", "@@ROWCOUNT")]
    [InlineData("UPDATE t SET a = 1; IF @@ROWCOUNT = 0 INSERT INTO t VALUES (1)", null)]
    [InlineData("IF EXISTS (SELECT 1 FROM t) SELECT @@ROWCOUNT", null)]
    [InlineData("CREATE PROCEDURE p AS SELECT @@ROWCOUNT", null)]
    [InlineData("CREATE TRIGGER g ON t AFTER INSERT AS IF @@ROWCOUNT = 0 RETURN", null)]
    [InlineData("SELECT '@@ROWCOUNT', [@@ERROR] FROM t", null)]
    [InlineData("SELECT @@ROWCOUNT FROM WHERE", null)] // does not parse: the server says so
    [InlineData("SELECT 1", null)]
    public void What_a_run_reads_of_the_run_before_it_is_known_on_SQL_Server(string sql, string? reads) =>
        Assert.Equal(reads, Querithm.Intelligence.TSql.StatementBefore.Read(sql));

    /// <summary>CockroachDB reads shop.orders as shop.public.orders where the database has no schema shop (fourth review: refused as "a view").</summary>
    [Fact]
    public void Cockroach_a_database_before_the_table_is_its_public_schema()
    {
        static SnapObject In(string schema, SnapObject o) => o with { Schema = schema };
        var snapshot = Snap with { Database = "shop", Objects = [In("public", Snap.Objects[0]), In("public", Snap.Objects[2])] };
        var origins = new TracedOrigins([new ColumnOrigin(1, "id"), new ColumnOrigin(1, "name")]);
        DriverColumn[] Driver(string schema) => [new(schema, "emp", null, "id", "id"), new(schema, "emp", null, "name", "name")];
        int Kept(string sql, string schema, SchemaSnapshot s) => PgResultShape.ReadCockroach(sql, s).Keep(origins, Driver(schema)).Columns?.Count(c => c != null) ?? 0;
        Assert.Equal(2, Kept("SELECT id, name FROM shop.emp", "public", snapshot));
        Assert.Equal(2, Kept("SELECT id, name FROM shop.public.emp", "public", snapshot));
        Assert.Equal(0, Kept("SELECT id, name FROM other.emp", "public", snapshot));
        Assert.Equal("public.v_emp is a view", PgResultShape.ReadCockroach("SELECT * FROM shop.v_emp", snapshot).Refusal);
        // A schema of the database's name is the one meant.
        var both = snapshot with { Objects = [.. snapshot.Objects, In("shop", Snap.Objects[1])] };
        Assert.Equal(0, Kept("SELECT id, name FROM shop.emp", "public", both));
        // PostgreSQL has no such rule.
        Assert.Null(PgResultShape.Read("SELECT id, name FROM shop.emp").Keep(origins, Driver("public")).Columns);
    }

    /// <summary>Tables and views share their names: a metadata read between RENAME and CREATE VIEW has both, and the old table was edited through the view.</summary>
    [Fact]
    public void A_name_that_is_a_table_and_a_view_in_the_metadata_is_neither()
    {
        var emp = Snap.Objects[0];
        var both = Snap with { Objects = [emp, emp with { Id = 9, Kind = ObjectKind.View }] };
        var duck = Querithm.Intelligence.DuckDb.DuckDbResultSources.Trace("SELECT id, name, mgr FROM emp", both, "main", ["id", "name", "mgr"]);
        Assert.Equal((null, "main.emp is both a table and a view in this database's cached metadata", true), (duck.Columns, duck.Why, duck.Stale));
        var upper = both with { Objects = [.. both.Objects.Select(o => o with { Schema = "APP", Name = "EMP", Columns = [.. o.Columns!.Select(c => c with { Name = c.Name.ToUpperInvariant() })] })] };
        var oracle = Querithm.Intelligence.Oracle.OracleResultSources.Trace("SELECT id, name, mgr FROM emp", upper, "APP", ["ID", "NAME", "MGR"]);
        Assert.Equal((null, "APP.EMP is both a table and another object in this schema's cached metadata", true), (oracle.Columns, oracle.Why, oracle.Stale));
        IDbProvider provider = TestOracle.Supported();
        Assert.True(provider.ResultOrigins([], "SELECT id FROM emp", 0, upper, "APP\0EMP") is { Columns: null, Stale: true });
    }

    [Fact]
    public void A_star_over_a_computed_column_has_no_place_for_the_lock()
    {
        Assert.Equal("* covers a column that a subquery computes: name the columns instead of * to edit the others",
            PgResultShape.Read("SELECT * FROM (SELECT id, (SELECT name FROM emp p WHERE p.id = emp.id + 1) AS n FROM emp) d").Refusal);
        Assert.Equal("emp*, -", PgResultShape.Read("SELECT d.*, upper(d.name) FROM (SELECT id, name, count(*) AS n FROM emp GROUP BY id) d").Describe());
        Assert.Equal("a computed column stands between two *: write it after them, or name the columns", PgResultShape.Read("SELECT emp.*, (name), dept.* FROM emp, dept").Refusal);
    }

    [Fact]
    public void A_refusal_says_what_to_write_instead()
    {
        Refused("(SELECT id, name FROM emp) LIMIT 2", "the query stands in brackets — leave them out to edit its rows", "postgres", "mysql", "tidb");
        Refused("(SELECT id, name FROM emp) UNION (SELECT id, title FROM dept)", "the query combines several queries (UNION)", "postgres", "cockroachdb", "mysql");
        Assert.Equal("a subquery in FROM groups its rows — write the columns of the table instead of * to edit them",
            SqliteResultShape.Read("SELECT * FROM emp e LEFT JOIN (SELECT head, count(*) AS n FROM dept GROUP BY head) d ON d.head = e.id", Snap).Refusal);
        // CockroachDB names no table for a materialized CTE's columns.
        var kept = PgResultShape.ReadCockroach("WITH x AS (SELECT * FROM emp) SELECT id, name FROM x", Snap).Keep(new TracedOrigins([null, null]), [default, default]);
        Assert.Equal("the server does not say which table the columns of a subquery or CTE in FROM come from — query the table itself to edit its rows", kept.Why);
        Assert.Null(PgResultShape.ReadCockroach("SELECT 1, 2", Snap).Keep(new TracedOrigins([null, null]), [default, default]).Why);
    }

    [Fact]
    public void Sqlite_temporary_views_hide_a_table_and_a_scope_that_was_not_read_refuses()
    {
        IReadOnlySet<string> hiding = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "EMP" };
        Assert.Equal("temp.emp is a view", SqliteResultShape.Read("SELECT * FROM emp", Snap, hiding).Refusal);
        Assert.Equal("emp*", SqliteResultShape.Read("SELECT * FROM main.emp", Snap, hiding).Describe());
    }

    [Fact]
    public void Deep_nesting_is_read_in_a_loop_and_wide_paths_are_bounded()
    {
        // One call per nested CAST overflowed the stack and ended the process (review of b789da7).
        static string Casts(int n) => $"SELECT e.id, {string.Concat(Enumerable.Repeat("CAST(", n))}e.mgr{string.Concat(Enumerable.Repeat(" AS int)", n))} AS x FROM emp e JOIN emp m ON m.id = e.mgr";
        Assert.Equal("emp, -", PgResultShape.Read(Casts(150)).Describe());
        Assert.Equal(ResultProof.TooLong, PgResultShape.Read(Casts(5_000)).Refusal);
        Assert.Equal(ResultProof.TooLong, PgResultShape.Read(Casts(100_000)).Refusal);
        // 3,000 nested subqueries took 2 s, a 1 MB IN list 470 ms (third review); 40,000 keys in an IN list are read (fourth review).
        Assert.Equal(ResultProof.TooLong, PgResultShape.Read($"SELECT id FROM emp WHERE id IN ({string.Join(", ", Enumerable.Range(0, 150_000))})").Refusal);
        Assert.Equal("emp", PgResultShape.Read($"SELECT id FROM emp WHERE id IN ({string.Join(", ", Enumerable.Range(0, 40_000))})").Describe());
        // A CTE read three times by the next, forty deep: 3^40 paths, so the reader stops counting.
        var chain = string.Join(", ", Enumerable.Range(1, 40).Select(i => $"c{i} AS (SELECT x.id, y.id AS b, z.id AS c FROM c{i - 1} x, c{i - 1} y, c{i - 1} z)"));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.NotNull(PgResultShape.Read($"WITH c0 AS (SELECT id FROM emp), {chain} SELECT * FROM c40").Refusal);
        Assert.True(watch.Elapsed < TestTime.Of(TimeSpan.FromSeconds(2)), $"{watch.Elapsed}");
    }
}
