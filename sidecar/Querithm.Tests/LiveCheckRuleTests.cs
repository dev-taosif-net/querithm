using Querithm.Contract;

namespace Querithm.Tests;

/// <summary>lang.check rule by rule on every engine: what is marked, what its first fix writes, and that the fixed text has nothing to mark.</summary>
public sealed class LiveCheckRuleTests
{
    const string All = "pg cockroachdb mssql mysql tidb oracle sqlite duckdb clickhouse";
    /// <summary>
    /// The tests whose statements read one table by its own name run on Cassandra too. The others give a table an alias, join,
    /// or put a query in brackets, which CQL has not: its own rules, and what is kept of a statement, are in CqlCheckTests.
    /// </summary>
    const string AllAndCassandra = All + " cassandra";

    /// <summary>customers (id, name), orders (id, customer_id → customers, total, status) and order_items (order_id → orders, qty), as each engine names them.</summary>
    internal static SchemaSnapshot Schema(string engine, SnapshotStatus status = SnapshotStatus.Fresh, string[]? notes = null, bool columns = true)
    {
        string N(string n) => engine == "oracle" ? n.ToUpperInvariant() : n;
        var schema = engine switch { "mssql" => "dbo", "mysql" or "tidb" or "clickhouse" or "cassandra" => "shop", "oracle" => "SHOP", "sqlite" or "duckdb" => "main", _ => "public" };
        var type = engine == "oracle" ? "NUMBER" : "int";
        SnapObject Table(long id, string name, params string[] names) => new()
        {
            Id = id, Schema = schema, Name = N(name), Kind = ObjectKind.Table,
            Columns = columns ? [.. names.Select((c, i) => new SnapColumn { Name = N(c), Type = type, Pk = c == "id", Ordinal = i + 1 })] : null,
        };
        SnapFk Fk(string name, long parent, string column, long referenced) =>
            new() { Name = N(name), Parent = parent, Referenced = referenced, Columns = [new FkColumnPair { Parent = N(column), Referenced = N("id") }] };
        return new SchemaSnapshot
        {
            ProfileId = "p", Database = engine is "mysql" or "tidb" or "clickhouse" or "cassandra" ? "shop" : engine == "oracle" ? "SHOP" : "shopdb", Status = status, Notes = notes,
            Objects = [Table(1, "customers", "id", "name"), Table(2, "orders", "id", "customer_id", "total", "status"), Table(3, "order_items", "order_id", "qty")],
            Fks = engine == "cassandra" ? [] : [Fk("fk_c", 2, "customer_id", 1), Fk("fk_o", 3, "order_id", 2)],
            NameRules = engine is "mysql" or "tidb" ? new NameRules { OnlyFullGroupBy = true } : null,
        };
    }

    static Diagnostic[] Check(string engine, string sql, SchemaSnapshot? schema = null, int? offset = null) =>
        LiveCheckTests.Check(engine, sql, schema ?? Schema(engine), offset, loginSchema: engine == "oracle" ? "SHOP" : null).Diagnostics;

    static string Apply(string text, QuickFix fix)
    {
        foreach (var e in fix.Edits.OrderByDescending(e => e.Offset)) text = text[..e.Offset] + e.Text + text[(e.Offset + e.Length)..];
        return text;
    }

    public static TheoryData<string, string, string, string?> Mistakes()
    {
        var data = new TheoryData<string, string, string, string?>();
        // engines, text, code, the text the first fix makes (null: no fix is offered)
        foreach (var (engines, sql, code, after) in new (string, string, string, string?)[]
        {
            (All, "SELECT id FROM ordres", CheckCodes.UnknownTable, "SELECT id FROM orders"),
            (All, "SELECT totl FROM orders", CheckCodes.UnknownColumn, "SELECT total FROM orders"),
            (All, "SELECT o.totl FROM orders o", CheckCodes.UnknownColumn, "SELECT o.total FROM orders o"),
            (All, "SELECT o.xyzzy FROM orders o", CheckCodes.UnknownColumn, null),
            (All, "SELECT o.id FROM orders o WHERE oo.total > 1", CheckCodes.UnknownAlias, "SELECT o.id FROM orders o WHERE o.total > 1"),
            ("pg cockroachdb mssql mysql tidb oracle sqlite duckdb", "SELECT id FROM orders o JOIN customers c ON c.id = o.customer_id", CheckCodes.AmbiguousColumn, "SELECT o.id FROM orders o JOIN customers c ON c.id = o.customer_id"),
            ("pg cockroachdb sqlite duckdb", "UPDATE orders SET orders.total = 1 WHERE id = 2", CheckCodes.QualifiedSetTarget, "UPDATE orders SET total = 1 WHERE id = 2"),
            ("pg cockroachdb mssql mysql tidb oracle duckdb clickhouse", "SELECT status, count(*) FROM orders", CheckCodes.NotGrouped, "SELECT status, count(*) FROM orders GROUP BY status"),
            ("pg cockroachdb mssql mysql tidb oracle duckdb clickhouse", "SELECT status, total, count(*) FROM orders GROUP BY status", CheckCodes.NotGrouped, "SELECT status, total, count(*) FROM orders GROUP BY status, total"),
            // One foreign key away from exactly one source: said so. The JOIN is the webview's (nameChecks.ts), which tells the names apart.
            (All, "SELECT o.id, customers.name FROM orders o", CheckCodes.MissingJoin, null),
        })
            foreach (var engine in engines.Split(' ')) data.Add(engine, sql, code, after);
        return data;
    }

    [Theory]
    [MemberData(nameof(Mistakes))]
    public void A_mistake_is_marked_once_and_its_first_fix_settles_it(string engine, string sql, string code, string? after)
    {
        var d = Assert.Single(Check(engine, sql));
        Assert.Equal((code, Severity.Warning), (d.Code, d.Severity));
        Assert.DoesNotContain("  ", d.Message);
        if (after != null) Assert.Equal(after, Apply(sql, d.Fixes![0]), ignoreCase: engine == "oracle");
        else Assert.Empty(d.Fixes ?? []);
        foreach (var fix in d.Fixes ?? []) Assert.Empty(Check(engine, Apply(sql, fix)));
    }

    public static TheoryData<string, string> Fine()
    {
        var data = new TheoryData<string, string>();
        foreach (var (engines, sql) in new (string, string)[]
        {
            (All, "SELECT o.id, c.name FROM orders o JOIN customers c ON c.id = o.customer_id WHERE o.total > 1 ORDER BY o.id"),
            (All, "SELECT status, count(*) FROM orders GROUP BY status HAVING count(*) > 1 ORDER BY status"),
            // Each engine's own rule for what stands beside an aggregate.
            ("sqlite", "SELECT status, count(*) FROM orders"),
            ("pg cockroachdb mysql tidb", "SELECT o.id, o.total, sum(i.qty) FROM orders o JOIN order_items i ON i.order_id = o.id GROUP BY o.id"),
            ("duckdb clickhouse", "SELECT status, count(*) FROM orders GROUP BY ALL"),
            ("pg cockroachdb mysql tidb sqlite duckdb clickhouse", "SELECT status AS s, count(*) FROM orders GROUP BY s"),
            ("pg cockroachdb mysql tidb sqlite duckdb", "SELECT status, count(*) FROM orders GROUP BY 1"),
            ("clickhouse", "SELECT id FROM orders o JOIN customers c ON c.id = o.customer_id"),
            ("mssql mysql tidb oracle", "UPDATE orders SET orders.total = 1 WHERE id = 2"),
            // MySQL and MariaDB read a bare name in OVER ( … ) from the select list first (measured 2026-12-16).
            ("mysql tidb", "SELECT o.id, first_value(o.id) OVER (PARTITION BY id ORDER BY o.id) AS f FROM orders o, customers c"),
            // TiDB takes one use's key for the other's as well.
            ("mysql tidb", "SELECT a.status, b.status AS s2, count(*) FROM orders a JOIN orders b ON b.id = a.customer_id GROUP BY a.id"),
            // Oracle checks no GROUP BY in a CTE nothing reads, nor one of an inner query it can do without (measured 2026-12-16).
            ("oracle", "WITH x AS (SELECT status, count(*) AS n FROM orders) SELECT id FROM customers"),
            ("oracle", "SELECT a.n, count(*) FROM (SELECT id, count(*) AS n FROM orders GROUP BY id) a"),
            // ClickHouse looks a name up among all CTEs and aliases, later ones too (measured 2026-12-16).
            ("clickhouse", "WITH q AS (SELECT * FROM customers), customers AS (SELECT id, total FROM orders) SELECT q.total FROM q"),
            ("clickhouse", "WITH x AS (SELECT id FROM orders) SELECT b.name FROM x b, customers AS x"),
            // What the snapshot cannot know: names the script makes, temporary names, placeholders, templates.
            (All, "CREATE TABLE fresh (a int);\nSELECT a, b FROM fresh;"),
            (All, "ALTER TABLE orders ADD extra int;\nSELECT extra FROM orders;"),
            (All, "WITH x AS (SELECT id AS k FROM orders) SELECT k FROM x"),
            (All, "SELECT d.n FROM (SELECT count(*) AS n FROM orders) d"),
            (All, "SELECT * FROM {{table}} WHERE totl = 1"),
            ("pg cockroachdb duckdb", "SELECT total FROM orders WHERE id = $1"),
            ("mssql", "SELECT x FROM #t; SELECT y FROM @rows"),
            ("mssql", "SELECT * FROM Other.dbo.ordres; SELECT * FROM srv.db.dbo.ordres"),
            ("mssql", "EXEC('CREATE TABLE late (a int)');\nGO\nSELECT totl FROM orders"),
            ("pg", "SET search_path TO other;\nSELECT totl FROM ordres"),
            ("oracle", "ALTER SESSION SET CURRENT_SCHEMA = other;\nSELECT totl FROM ordres"),
            ("oracle", "BEGIN\n  EXECUTE IMMEDIATE 'CREATE TABLE late (a INT)';\nEND;\n/\nSELECT a FROM late"),
            ("mysql tidb", "USE other;\nSELECT totl FROM ordres"),
            // ---- the review of 2026-12-16: each runs on its engines and was marked ----
            // 1. USING inside a call names a character set.
            ("mysql tidb", "SELECT CONVERT(name USING utf8mb4), CHAR(77, 121 USING latin1) FROM customers"),
            ("oracle", "SELECT TRANSLATE(name USING NCHAR_CS) FROM customers"),
            // 2. ONLY_FULL_GROUP_BY: what brackets, IN and USING say of the rows counts as well.
            ("mysql tidb", "SELECT status, total, COUNT(*) FROM orders WHERE (status = 1 AND total = 2)"),
            ("mysql tidb", "SELECT status, COUNT(*) FROM orders WHERE ((status = 1)) AND (total > 2 AND (customer_id > 1))"),
            ("mysql tidb", "SELECT o.customer_id, c.name, COUNT(*) FROM orders o JOIN customers c ON (c.id = o.customer_id AND o.total > 5) GROUP BY o.customer_id"),
            ("mysql tidb", "SELECT o.customer_id, c.name, COUNT(*) FROM orders o JOIN customers c ON ((c.id = o.customer_id)) GROUP BY o.customer_id"),
            ("mysql tidb", "SELECT o.customer_id, c.name, COUNT(*) FROM orders o JOIN customers c ON (c.id) = (o.customer_id) GROUP BY o.customer_id"),
            ("mysql tidb", "SELECT status, COUNT(*) FROM orders WHERE status IN (1)"),
            ("mysql tidb", "SELECT status, COUNT(*) FROM orders WHERE 1 = status AND total <=> 3"),
            ("mysql tidb", "SELECT c.name, o.status, COUNT(*) FROM orders o JOIN customers c USING (id) GROUP BY o.id"),
            // 3. WITH ROLLUP ends the list; it is no part of its last item.
            ("mysql tidb", "SELECT total + 1 AS y, COUNT(*) FROM orders GROUP BY y WITH ROLLUP"),
            ("mysql tidb", "SELECT status, COUNT(*) FROM orders GROUP BY 1 WITH ROLLUP"),
            ("mysql tidb", "SELECT status, total + 1 AS y, COUNT(*) FROM orders GROUP BY status, y WITH ROLLUP HAVING COUNT(*) > 1"),
            ("clickhouse", "SELECT total + 1 AS y, count() FROM orders GROUP BY y WITH TOTALS"),
            ("pg cockroachdb duckdb oracle", "SELECT status, count(*) FROM orders GROUP BY ROLLUP (status)"),
            ("pg duckdb oracle", "SELECT status, total, count(*) FROM orders GROUP BY GROUPING SETS ((status, total), (status), ())"),
            ("mssql", "SELECT status, count(*) FROM orders GROUP BY ROLLUP (status)"),
            ("duckdb", "SELECT id, total + 1 AS g1, count(*) FROM orders GROUP BY ROLLUP (id, g1)"),
            // CockroachDB knows that two columns of a subquery are one column of its table.
            ("cockroachdb", "SELECT a.x, a.y, count(*) FROM (SELECT id AS x, id AS y FROM orders) a GROUP BY a.x"),
            // 4. The session's own sql_mode, changed in the script.
            ("mysql tidb", "SET SESSION sql_mode = '';\nSELECT status, total, COUNT(*) FROM orders GROUP BY status"),
            // 5. A package's function or constant is written like a column of it.
            ("oracle", "SELECT id FROM orders ORDER BY DBMS_RANDOM.VALUE"),
            ("oracle", "SELECT id, DBMS_UTILITY.GET_TIME, my_pkg.g FROM orders WHERE total > my_pkg.limit_of"),
            // 7. Old scripts ask the system objects of dbo.
            ("mssql", "IF EXISTS (SELECT * FROM dbo.sysobjects WHERE id = OBJECT_ID(N'[dbo].[old]') AND OBJECTPROPERTY(id, N'IsUserTable') = 1) DROP TABLE [dbo].[old]"),
            ("mssql", "SELECT c.name FROM dbo.syscolumns c JOIN dbo.sysindexes i ON i.id = c.id, dbo.sysusers u"),
            ("mssql", "SELECT * FROM dbo.spt_values; SELECT * FROM dbo.MSreplication_options; SELECT * FROM MSpeer_lsns"),
            // 8. ClickHouse writes USING without brackets, and says what it inserts into.
            ("clickhouse", "SELECT o.total, c.name FROM orders o JOIN customers c USING id"),
            ("clickhouse", "SELECT total, name FROM orders ANY LEFT JOIN customers USING id, total WHERE total > 1"),
            ("clickhouse", "INSERT INTO TABLE orders (id, total) SELECT id, total FROM orders"),
            ("clickhouse", "INSERT INTO FUNCTION remote('h', db.t) SELECT id FROM orders"),
            ("oracle", "INSERT INTO TABLE (SELECT o.total FROM orders o) VALUES (1)"),
            // 9. A subquery of RETURNING, ON CONFLICT or ON DUPLICATE KEY sees the row and the table it goes into.
            ("pg cockroachdb sqlite duckdb", "INSERT INTO orders (id, total) VALUES (1, 2) ON CONFLICT (id) DO UPDATE SET total = (SELECT c.id FROM customers c WHERE c.id = orders.customer_id)"),
            ("pg cockroachdb sqlite duckdb", "INSERT INTO orders (id, total) VALUES (1, 2) ON CONFLICT (id) DO UPDATE SET total = 1 WHERE EXISTS (SELECT 1 FROM customers c WHERE c.id = excluded.customer_id AND c.id = orders.id)"),
            ("pg cockroachdb sqlite", "INSERT INTO orders (id) VALUES (1) RETURNING id, (SELECT c.name FROM customers c WHERE c.id = orders.customer_id)"),
            ("mysql tidb", "INSERT INTO orders (id, total) VALUES (1, 2) ON DUPLICATE KEY UPDATE total = (SELECT MAX(c.id) FROM customers c WHERE c.id = orders.customer_id)"),
            // 10. RETURNING of an UPDATE … FROM has the changed table's columns alone there.
            ("sqlite duckdb", "UPDATE orders SET total = 1 FROM customers c WHERE c.id = orders.customer_id RETURNING id, total"),
            // 11. The names before USING are the aliases after it.
            ("mysql tidb", "DELETE FROM c USING customers c JOIN orders o ON o.customer_id = c.id WHERE o.total = 1"),
            ("mysql tidb", "DELETE FROM c, o USING customers AS c INNER JOIN orders AS o WHERE c.id = o.id"),
            ("mysql tidb", "DELETE c FROM customers c JOIN orders o ON o.customer_id = c.id"),
            // Nits: a nested array's fields, a JSON path, keys of a recursive query, an EXPLAIN that makes a table.
            ("clickhouse", "SELECT t.id, s, n.x FROM orders AS t ARRAY JOIN [1, 2] AS s, nested AS n"),
            ("clickhouse", "SELECT id, tag FROM orders ARRAY JOIN splitByChar(',', 'a,b') AS tag WHERE tag != 'a'"),
            ("clickhouse", "SELECT id, total.^a FROM orders"),
            ("duckdb", "WITH RECURSIVE g(id, n) USING KEY (id) AS (SELECT id, 1 FROM orders UNION SELECT id, n + 1 FROM g WHERE n < 3) SELECT * FROM g"),
            ("pg", "EXPLAIN ANALYZE CREATE TABLE made AS SELECT id FROM orders;\nSELECT id FROM made"),
            ("pg cockroachdb mysql tidb", "CREATE FUNCTION mk() RETURNS int LANGUAGE sql AS 'SELECT 1';\nSELECT mk() FROM orders;\nSELECT id FROM made"),
            ("mysql tidb", "SELECT o.id FROM orders o FORCE INDEX FOR JOIN (ix_customer) JOIN customers c ON c.id = o.customer_id WHERE c.name = 'x'"),
            ("mysql tidb", "SELECT o.id FROM orders o USE KEY FOR ORDER BY (ix) IGNORE INDEX FOR GROUP BY (iy) WHERE o.total = 1"),
            // A routine without a DELIMITER: what follows its first ';' is its body, where b is a parameter.
            ("mysql tidb", "CREATE PROCEDURE p(a INT, b INT)\nBEGIN\n  SELECT a;\n  SELECT b FROM orders;\nEND;\nSELECT b FROM orders"),
            // Two statements without a ';' between them are not one.
            ("pg cockroachdb mysql tidb duckdb clickhouse", "SELECT count(*)\nSELECT status FROM orders"),
            ("pg", "SELECT pg_backend_pid(), c.relname FROM pg_class c"),
            ("oracle", "SELECT sysdate FROM dual"),
        })
            foreach (var engine in engines.Split(' ')) data.Add(engine, sql);
        return data;
    }

    [Theory]
    [MemberData(nameof(Fine))]
    public void What_is_right_or_not_known_is_never_marked(string engine, string sql) =>
        Assert.Empty(Check(engine, sql).Select(d => $"{d.Code}: {d.Message}"));

    static SchemaSnapshot With(string engine, params SnapObject[] more) => Schema(engine) is var s ? s with { Objects = [.. s.Objects, .. more] } : s;

    /// <summary>Review finding 6: with a table called nearly so, Oracle's own synonyms were "missing" and the fix was that table.</summary>
    [Theory]
    [InlineData("DUALX", "SELECT SYSDATE FROM dual")]
    [InlineData("TABSX", "SELECT * FROM tabs")]
    [InlineData("TAX", "SELECT * FROM tab")]
    [InlineData("SEC", "SELECT * FROM seq")]
    [InlineData("DICTX", "SELECT * FROM dict")]
    [InlineData("COLSX", "SELECT * FROM cols")]
    [InlineData("RECYCLEBINX", "SELECT * FROM recyclebin")]
    [InlineData("DICTIONARYX", "SELECT * FROM dictionary")]
    [InlineData("GLOBAL_NAMES", "SELECT * FROM global_name")]
    [InlineData("USER_TABLE", "SELECT * FROM user_tables")]
    [InlineData("PLAN_TABLES", "SELECT * FROM plan_table")]
    [InlineData("VSESSION", "SELECT * FROM v$session")]
    public void Oracles_own_names_are_never_missing(string table, string sql)
    {
        var schema = With("oracle", new SnapObject { Id = 9, Schema = "SHOP", Name = table, Kind = ObjectKind.Table, Columns = [new SnapColumn { Name = "A", Type = "NUMBER", Ordinal = 1 }] });
        Assert.Empty(Check("oracle", sql, schema));
        Assert.Equal(CheckCodes.UnknownTable, Assert.Single(Check("oracle", "SELECT id FROM ordres", schema)).Code);
    }

    /// <summary>Review finding 7: a system database's own tables are not in its snapshot.</summary>
    [Theory]
    [InlineData("msdb", "SELECT s.name FROM msdb.dbo.backupset b JOIN dbo.sysjobs s ON 1 = 1 JOIN restorehistory r ON 1 = 1")]
    [InlineData("master", "SELECT number FROM spt_values; SELECT * FROM MSreplication_options")]
    [InlineData("tempdb", "SELECT * FROM anything")]
    public void Sql_server_a_system_databases_tables_are_never_missing(string database, string sql) =>
        Assert.Empty(Check("mssql", sql, Schema("mssql") with { Database = database }));

    /// <summary>Review finding 4: the tab's own sql_mode is not the server's.</summary>
    [Theory]
    [InlineData("mysql")]
    [InlineData("tidb")]
    public void What_the_session_changed_says_nothing_of_group_by(string engine)
    {
        const string sql = "SELECT status, total, COUNT(*) FROM orders GROUP BY status";
        Assert.NotEmpty(Check(engine, sql));
        var r = LiveCheckTests.Services[engine].Service.Check(new CheckParams { DocId = "mode-" + engine, Text = sql, Dialect = LiveCheckTests.Services[engine].Dialect, ProfileId = "p", Database = "shop" },
            new FakeSchema(Schema(engine), "shop") { SessionMayDiffer = true }, CancellationToken.None);
        Assert.True(r.Ready);
        Assert.Empty(r.Diagnostics);
    }

    /// <summary>What a generated column is made from is not in the metadata, so neither is what follows from it.</summary>
    [Theory]
    [InlineData("mysql")]
    [InlineData("tidb")]
    public void A_generated_column_may_follow_from_a_grouped_one(string engine)
    {
        var schema = Schema(engine);
        var orders = schema.Objects[1];
        schema = schema with { Objects = [schema.Objects[0], orders with { Columns = [.. orders.Columns!, new SnapColumn { Name = "twice", Type = "int", Ordinal = 9, Computed = true }] }, schema.Objects[2]] };
        Assert.Empty(Check(engine, "SELECT total, twice, COUNT(*) FROM orders GROUP BY total", schema));
        Assert.NotEmpty(Check(engine, "SELECT total, status, COUNT(*) FROM orders GROUP BY total", schema));
    }

    /// <summary>Review finding 12: a statement that starts with a bracket ended the checks of the whole document.</summary>
    [Theory]
    [MemberData(nameof(Engines))]
    public void A_statement_in_brackets_does_not_end_the_checks(string engine)
    {
        const string sql = "(SELECT id FROM orders) UNION (SELECT id FROM customers);\nSELECT totl FROM orders;";
        var r = LiveCheckTests.Check(engine, sql, Schema(engine), loginSchema: engine == "oracle" ? "SHOP" : null);
        Assert.True(r.Ready);
        Assert.Equal((2, CheckCodes.UnknownColumn), (Assert.Single(r.Diagnostics).Line, r.Diagnostics[0].Code));
    }

    /// <summary>
    /// Review finding 14: nearest names are looked for in the first statements that miss a table, whichever of them are kept from the
    /// request before; and a request that ran out of time leaves what it found.
    /// </summary>
    [Theory]
    [MemberData(nameof(EnginesAndCassandra))]
    public void Many_unknown_tables_are_all_marked_and_the_first_ones_have_a_fix(string engine)
    {
        var login = engine == "oracle" ? "SHOP" : null;
        var text = string.Concat(Enumerable.Range(0, 60).Select(i => $"SELECT {i} FROM ordres;\n"));
        var doc = "many-" + engine;
        foreach (var t in new[] { text, "SELECT 1 FROM orders;\n" + text, "SELECT 99 FROM customrs;\n" + text, text })
        {
            var d = LiveCheckTests.Check(engine, t, Schema(engine), loginSchema: login, docId: doc).Diagnostics;
            Assert.Equal(t.Contains("customrs", StringComparison.Ordinal) ? 61 : 60, d.Length);
            Assert.Equal(Querithm.Intelligence.Checks.NameChecks.MaxNearest, d.Count(x => x.Fixes != null));
            Assert.All(d.Take(Querithm.Intelligence.Checks.NameChecks.MaxNearest), x => Assert.NotNull(x.Fixes));
        }
    }

    [Fact]
    public void The_nearest_names_are_the_ones_of_the_plain_comparison()
    {
        // Against the distance of every pair, over names that share most of their letters (swaps at the ends of what two share too).
        var r = new Random(5);
        string Name() => string.Concat(Enumerable.Range(0, r.Next(2, 9)).Select(_ => (char)('a' + r.Next(3))));
        var names = Enumerable.Range(0, 600).Select(_ => Name()).Distinct().ToList();
        var index = new Querithm.Intelligence.Checks.NearestNames(names);
        for (var i = 0; i < 400; i++)
        {
            var typed = Name();
            var limit = Querithm.Intelligence.Checks.NameChecks.Limit(typed);
            var plain = limit == 0 ? [] : names.Select(n => (n, d: Querithm.Intelligence.Checks.NameChecks.Distance(typed, n, limit))).Where(x => x.d <= limit).OrderBy(x => x.d).ThenBy(x => x.n, StringComparer.Ordinal).Take(3).Select(x => x.n).ToList();
            Assert.Equal(plain, index.To(typed));
            Assert.Equal(plain.Count > 0, index.Any(typed));
        }
    }

    [Theory]
    [MemberData(nameof(EnginesAndCassandra))]
    public void A_request_that_ran_out_of_time_leaves_what_it_found(string engine)
    {
        var login = engine == "oracle" ? "SHOP" : null;
        var doc = "late-" + engine;
        var text = string.Concat(Enumerable.Range(0, 2_000).Select(i => $"SELECT totl, {i} FROM orders;\n"));
        var (service, dialect) = LiveCheckTests.Services[engine];
        var schema = Schema(engine);
        for (var ms = 1; ms < 5_000 && Querithm.Intelligence.Checks.CheckCache.Held(doc) == 0; ms += 5)
        {
            using var late = new CancellationTokenSource(ms);
            try { service.Check(new CheckParams { DocId = doc, Text = text, Dialect = dialect, ProfileId = "p", Database = schema.Database, Schema = login }, new FakeSchema(schema, schema.Database), late.Token); }
            catch (OperationCanceledException) { }
        }
        Assert.True(Querithm.Intelligence.Checks.CheckCache.Held(doc) > 0);
        Assert.Equal(200, LiveCheckTests.Check(engine, text, schema, loginSchema: login, docId: doc).Diagnostics.Length);
        service.Forget(doc);
    }

    public static TheoryData<string> Engines => new(All.Split(' '));
    public static TheoryData<string> EnginesAndCassandra => new(AllAndCassandra.Split(' '));

    [Theory]
    [MemberData(nameof(EnginesAndCassandra))]
    public void Nothing_is_said_without_fresh_metadata(string engine)
    {
        const string sql = "SELECT totl FROM ordres";
        foreach (var status in new[] { SnapshotStatus.Stale, SnapshotStatus.Refreshing, SnapshotStatus.Error })
        {
            var r = LiveCheckTests.Check(engine, sql, Schema(engine, status));
            Assert.False(r.Ready, status.ToString());
            Assert.Empty(r.Diagnostics);
        }
        // A refresh that could not read everything says so in its notes: a table it lacks may be there.
        Assert.Empty(Check(engine, "SELECT id FROM ordres", Schema(engine, notes: ["views could not be read"])));
        // A table whose columns were not read says nothing about its columns.
        Assert.Empty(Check(engine, "SELECT totl FROM orders", Schema(engine, columns: false)));
    }

    [Theory]
    [MemberData(nameof(EnginesAndCassandra))]
    public void The_statement_at_the_cursor_is_told_apart(string engine)
    {
        const string sql = "SELECT totl FROM orders;\nSELECT totl FROM orders;";
        var found = Check(engine, sql, offset: sql.LastIndexOf("totl", StringComparison.Ordinal) + 2);
        Assert.Equal(2, found.Length);
        Assert.Equal([null, true], found.OrderBy(d => d.Line).Select(d => d.AtCursor));
    }

    [Theory]
    [MemberData(nameof(EnginesAndCassandra))]
    public void A_range_is_checked_with_the_text_before_it_known(string engine)
    {
        // A notebook cell: the cells above it come first, and only its own text is marked.
        // The separators are the webview's (nameChecks.ts SEPARATOR); a cell may end with or without its own ';'.
        var separator = engine switch { "mssql" => "\nGO\n", "oracle" => "\n/\n", _ => "\n;\n" };
        const string cell = "SELECT a, b FROM fresh;\nSELECT totl FROM orders;";
        var above = "CREATE TABLE fresh (a int);" + separator + "SELECT totl FROM orders" + separator;
        var r = LiveCheckTests.Check(engine, above + cell, Schema(engine), from: above.Length, loginSchema: engine == "oracle" ? "SHOP" : null);
        Assert.Equal(above.Count(c => c == '\n') + 2, Assert.Single(r.Diagnostics).Line);
        Assert.Equal((above.Length, above.Length + cell.Length), (r.From, r.To));
    }

    [Theory]
    [MemberData(nameof(EnginesAndCassandra))]
    public void A_long_script_is_checked_around_the_text_in_view_and_knows_what_its_top_makes(string engine)
    {
        var line = "SELECT totl FROM orders;\n";
        var text = "CREATE TABLE fresh (a int);\n" + string.Concat(Enumerable.Repeat(line, 20_000)) + "SELECT b FROM fresh;\n";
        var view = text.Length / 2;
        var r = LiveCheckTests.Check(engine, text, Schema(engine), from: view, to: view + 2_000, loginSchema: engine == "oracle" ? "SHOP" : null);
        Assert.True(r.From < view && r.To > view + 2_000 && r.To - r.From == Querithm.Intelligence.Checks.CheckWindow.MaxChecked);
        Assert.Equal(200, r.Diagnostics.Length); // the most one answer holds
        r = LiveCheckTests.Check(engine, text, Schema(engine), from: text.Length - 22, to: text.Length, loginSchema: engine == "oracle" ? "SHOP" : null);
        Assert.DoesNotContain(r.Diagnostics, d => d.Line == 20_002);
    }

    /// <summary>A request takes the statements it finds unchanged from the one before it: every answer is the one a first request gives.</summary>
    [Theory]
    [MemberData(nameof(Engines))]
    public void What_is_kept_of_a_statement_is_what_a_new_check_says(string engine)
    {
        var login = engine == "oracle" ? "SHOP" : null;
        var doc = "kept-" + engine;
        const string one = "SELECT totl FROM orders;\n", two = "SELECT o.id FROM orders o WHERE oo.total > 1;\n", good = "SELECT id FROM customers;\n";
        (string Text, SchemaSnapshot Schema)[] steps =
        [
            (one + two, Schema(engine)), (good + one + two, Schema(engine)), ("\n\n" + two + one + one, Schema(engine)), (one + two.Replace("oo", "o"), Schema(engine)),
            // The script makes the table its own, and then no longer does; the cursor stands in one statement, then in the other.
            ("ALTER TABLE orders ADD totl int;\n" + one + two, Schema(engine)), (one + two, Schema(engine)),
        ];
        var same = steps[0].Schema;
        foreach (var (text, schema) in steps)
            foreach (var snapshot in new[] { same, schema }) // the same schema, then another reading of it
                foreach (var offset in new int?[] { null, text.IndexOf("totl", StringComparison.Ordinal), text.IndexOf(".total", StringComparison.Ordinal) })
                {
                    string Shown(string? id) => string.Join("\n", LiveCheckTests.Check(engine, text, snapshot, offset, loginSchema: login, docId: id).Diagnostics
                        .Select(d => $"{d.Line}:{d.Column}-{d.EndLine}:{d.EndColumn} {d.Message} {d.AtCursor} {string.Join(";", (d.Fixes ?? []).Select(f => Apply(text, f)))}"));
                    Assert.Equal(Shown(null), Shown(doc));
                }
        Assert.Equal(2, Querithm.Intelligence.Checks.CheckCache.Held(doc));
        LiveCheckTests.Services[engine].Service.Forget(doc);
        Assert.Equal(0, Querithm.Intelligence.Checks.CheckCache.Held(doc));
    }

    [Fact]
    public void Sql_server_a_case_with_else_does_not_end_its_statement()
    {
        // Regression: the ELSE of CASE was read as an IF's, so the FROM list belonged to another statement (completion too).
        const string sql = "SELECT CASE WHEN o.total > 1 THEN 'a' ELSE o.status END, o.totl FROM orders o";
        Assert.Equal(CheckCodes.UnknownColumn, Assert.Single(Check("mssql", sql)).Code);
        const string typed = "SELECT CASE WHEN 1 = 1 THEN 'a' ELSE o. END FROM orders o";
        var result = new Querithm.Intelligence.TSql.TSqlLanguageService().Complete(new CompleteParams
        {
            DocId = "case-else", Text = typed, Offset = typed.IndexOf("o. ", StringComparison.Ordinal) + 2, Dialect = Dialect.Tsql, ProfileId = "p", Database = "shopdb",
        }, new FakeSchema(Schema("mssql"), "shopdb"), CancellationToken.None);
        Assert.Contains(result, i => i.Label == "total");
    }
}
