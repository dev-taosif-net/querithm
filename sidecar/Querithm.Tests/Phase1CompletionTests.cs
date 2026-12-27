using System.Diagnostics;
using System.Text;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.DuckDb;
using Querithm.Intelligence.MySql;
using Querithm.Intelligence.Oracle;
using Querithm.Intelligence.PgSql;
using Querithm.Intelligence.Sqlite;
using Querithm.Intelligence.TSql;

namespace Querithm.Tests;

/// <summary>
/// Completion audit Phase 1 (items 1–4) beyond the corpus: half-typed DDL, triggers and routines never throw and never
/// offer a wrong table's columns, a routine of many statements stays within budget, and the script's view of a table
/// follows the order of its statements.
/// </summary>
public class Phase1CompletionTests
{
    static readonly string[] Engines = ["tsql", "pg", "mysql", "oracle", "sqlite", "duckdb"];

    static IDialectService Service(string engine) => engine switch
    {
        "tsql" => new TSqlLanguageService(), "pg" => new PgLanguageService(), "mysql" => new MySqlLanguageService(),
        "oracle" => new OracleLanguageService(), "sqlite" => new SqliteLanguageService(), _ => new DuckDbLanguageService(),
    };

    static Dialect DialectOf(string engine) => engine switch
    {
        "tsql" => Dialect.Tsql, "pg" => Dialect.Pg, "mysql" => Dialect.MySql, "oracle" => Dialect.Oracle, "sqlite" => Dialect.Sqlite, _ => Dialect.DuckDb,
    };

    static SchemaSnapshot Shop(string engine)
    {
        string N(string s) => engine == "oracle" ? s.ToUpperInvariant() : s;
        var main = engine switch { "tsql" => "dbo", "pg" => "public", "mysql" => "shop", "oracle" => "APP", _ => "main" };
        return new SchemaSnapshot
        {
            ProfileId = "p", Database = "shop", Status = SnapshotStatus.Fresh, Fks = [],
            Objects =
            [
                new SnapObject { Id = 1, Schema = main, Name = N("orders"), Kind = ObjectKind.Table, Columns = [new() { Name = N("id"), Type = "int" }, new() { Name = N("status"), Type = "text" }] },
                new SnapObject { Id = 2, Schema = main, Name = N("customers"), Kind = ObjectKind.Table, Columns = [new() { Name = N("customer_id"), Type = "int" }, new() { Name = N("full_name"), Type = "text" }] },
            ],
        };
    }

    internal static HashSet<string> Labels(string engine, string sql)
    {
        var at = sql.IndexOf('|');
        var items = Service(engine).Complete(new CompleteParams
        {
            DocId = $"phase1-{engine}-{Guid.NewGuid()}", Text = sql.Remove(at, 1), Offset = at, Dialect = DialectOf(engine), ProfileId = "p", Database = "shop",
            Schema = engine == "oracle" ? "APP" : null,
        }, new FakeSchema(Shop(engine), "shop"), CancellationToken.None);
        return items.Select(i => i.Label).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public static TheoryData<string, string> HalfTyped()
    {
        string[] texts =
        [
            "CREATE TABLE |",
            "CREATE TABLE audit_log (|",
            "CREATE TABLE audit_log (a int,\nSELECT x.| FROM audit_log x",
            "ALTER TABLE |",
            "ALTER TABLE orders ADD |",
            "ALTER TABLE orders ADD COLUMN\nSELECT o.| FROM orders o",
            "ALTER TABLE orders DROP COLUMN\nSELECT o.| FROM orders o",
            "DROP TABLE\nSELECT o.| FROM orders o",
            "DROP TABLE IF EXISTS , ;\nSELECT o.| FROM orders o",
            "CREATE TRIGGER t AFTER INSERT ON\nSELECT NEW.| FROM orders",
            "CREATE TRIGGER t BEFORE UPDATE ON orders FOR EACH ROW BEGIN SET NEW.|",
            "INSERT INTO orders (id) VALUES (1) ON CONFLICT (|",
            "INSERT INTO orders (id) VALUES (1) AS\nSELECT 1 FROM orders WHERE |",
            "MERGE INTO orders o USING (SELECT |",
            "MERGE INTO orders o USING (|",
            "SELECT * FROM orders o JOIN customers c USING (|",
            "SET search_path = ;\nSELECT * FROM |",
            "SET search_path TO '$user', \"Sales\", public;\nSELECT * FROM |",
            "CREATE PROCEDURE p(IN |",
            "CREATE OR REPLACE PROCEDURE p(a NUMBER) IS\n  v |",
            "DECLARE\n  v_count |",
            "SELECT excluded.| FROM orders",
        ];
        var data = new TheoryData<string, string>();
        foreach (var e in Engines)
            foreach (var t in texts) data.Add(e, t);
        return data;
    }

    /// <summary>Whatever is half-typed, completion answers (possibly nothing) and never throws or hangs.</summary>
    [Theory, MemberData(nameof(HalfTyped))]
    public void Half_typed_ddl_triggers_and_routines_never_fail(string engine, string sql)
    {
        _ = Labels(engine, "SELECT | FROM orders"); // JIT and the parser's first use (ScriptDom: about 2–3 s cold)
        var sw = Stopwatch.StartNew();
        var labels = Labels(engine, sql);
        Assert.True(sw.Elapsed < TestTime.Of(TimeSpan.FromSeconds(10)), $"{engine}: {sw.Elapsed.TotalMilliseconds:F0} ms"); // it hung, or is only slow on a busy machine
        // NEW outside a finished trigger header is no row of any table.
        if (sql.Contains("NEW.|", StringComparison.Ordinal) && sql.Contains("ON\n", StringComparison.Ordinal)) Assert.DoesNotContain("full_name", labels);
    }

    [Theory]
    [InlineData("pg")]
    [InlineData("mysql")]
    [InlineData("oracle")]
    [InlineData("sqlite")]
    [InlineData("duckdb")]
    [InlineData("tsql")]
    public void The_script_view_of_a_table_follows_its_statements_in_order(string engine)
    {
        var add = engine switch { "oracle" => "ADD (b int)", "tsql" => "ADD b int", _ => "ADD COLUMN b int" };
        var drop = engine switch { "oracle" => "DROP (a)", _ => "DROP COLUMN a" };
        // Created, a column added, one dropped: the cursor sees b only.
        var labels = Labels(engine, $"CREATE TABLE t1 (a int);\nALTER TABLE t1 {add};\nALTER TABLE t1 {drop};\nSELECT x.| FROM t1 x");
        Assert.Contains("b", labels);
        Assert.DoesNotContain("a", labels);
        // Between the CREATE and the ALTER the cursor sees a only.
        labels = Labels(engine, $"CREATE TABLE t1 (a int);\nSELECT x.| FROM t1 x;\nALTER TABLE t1 {add};");
        Assert.Contains("a", labels);
        Assert.DoesNotContain("b", labels);
        // A snapshot table the script drops is gone after the DROP.
        labels = Labels(engine, "DROP TABLE orders;\nSELECT o.| FROM orders o");
        Assert.DoesNotContain("status", labels);
    }

    public static TheoryData<string, string, string[], string[]> ReviewCases() => new()
    {
        // USING ( of MERGE / DELETE holds a derived table, not a join's column list (review 2026-12-02).
        { "pg", "MERGE INTO orders o USING (SELECT | FROM customers c) s ON s.customer_id = o.id WHEN MATCHED THEN DELETE", ["c.full_name"], ["status"] },
        { "oracle", "MERGE INTO orders o USING (SELECT | FROM customers c) s ON (s.customer_id = o.id) WHEN MATCHED THEN UPDATE SET status = 'x'", ["C.FULL_NAME"], ["STATUS"] },
        { "duckdb", "MERGE INTO orders o USING (SELECT | FROM customers c) s ON s.customer_id = o.id WHEN MATCHED THEN DELETE", ["c.full_name"], ["status"] },
        { "pg", "DELETE FROM orders o USING (SELECT | FROM customers c) s WHERE s.customer_id = o.id", ["c.full_name"], ["status"] },
        // A quoted temp name: a temp table, and the tables below it are still offered (review 2026-12-02: listing threw).
        { "tsql", "CREATE TABLE [#t] (a int);\nSELECT * FROM |", ["orders", "#t"], [] },
        // A routine body's DDL runs with the routine, not where it is written.
        { "tsql", "CREATE PROCEDURE dbo.ResetAll AS DROP TABLE orders;\nGO\nSELECT o.| FROM orders o", ["status"], [] },
        { "pg", "CREATE FUNCTION f() RETURNS void AS $$ BEGIN DROP TABLE orders; END $$ LANGUAGE plpgsql;\nSELECT o.| FROM orders o", ["status"], [] },
        { "pg", "CREATE FUNCTION f() RETURNS void AS $$ BEGIN DROP TABLE orders; SELECT o.| FROM orders o; END $$ LANGUAGE plpgsql;", [], ["status"] },
        // Text order: the outer DROP after a body's CREATE TEMP wins.
        { "pg", "CREATE FUNCTION f() RETURNS void AS $$ BEGIN CREATE TEMP TABLE tmp (x int); END $$ LANGUAGE plpgsql;\nDROP TABLE tmp;\nSELECT t.| FROM tmp t", [], ["x"] },
        // A definition the reader cannot follow keeps the snapshot's columns.
        { "pg", "CREATE TABLE IF NOT EXISTS orders PARTITION OF orders_all FOR VALUES IN (1);\nSELECT o.| FROM orders o", ["status"], [] },
        // A stray ')' does not hide the next statement's table.
        { "pg", "DROP TABLE IF EXISTS a);\nCREATE TABLE b (id int);\nSELECT x.| FROM b x", ["id"], [] },
        { "mysql", "DROP TABLE IF EXISTS a);\nCREATE TABLE b (id int);\nSELECT x.| FROM b x", ["id"], [] },
        // RESET search_path and SET … TO DEFAULT go back to the default path.
        { "pg", "SET search_path = sales;\nRESET search_path;\nSELECT * FROM |", ["orders"], ["public.orders"] },
        { "pg", "SET search_path = sales;\nSET search_path TO DEFAULT;\nSELECT * FROM |", ["orders"], ["public.orders"] },
        { "pg", "SET search_path = sales;\nSET search_path = \"$user\";\nSELECT * FROM |", ["orders"], ["public.orders"] },
        // Review round 2: a routine written as one statement keeps its ';' — each DECLARE is its own, and the statement at
        // the cursor is the one inside BEGIN … END, not the statements before it run together.
        { "mysql", "DELIMITER $$\nCREATE PROCEDURE p(IN p_id INT)\nBEGIN\n  DECLARE v_a INT;\n  DECLARE v_b INT;\n  SELECT * FROM orders WHERE id = |;\nEND$$\nDELIMITER ;", ["p_id", "v_a", "v_b"], [] },
        { "mysql", "DELIMITER $$\nCREATE PROCEDURE p()\nBEGIN\n  UPDATE orders SET status = 'x' WHERE id = 1;\n  SELECT | FROM customers;\nEND$$\nDELIMITER ;", ["full_name"], ["status"] },
        { "sqlite", "CREATE TRIGGER tr AFTER INSERT ON orders BEGIN UPDATE orders SET status = 'x'; SELECT | FROM customers; END;", ["full_name"], ["status"] },
        // A stored program's DDL runs with it, not where it is written.
        { "mysql", "DELIMITER $$\nCREATE PROCEDURE cleanup() BEGIN DROP TABLE orders; END$$\nDELIMITER ;\nSELECT o.| FROM orders o", ["status"], [] },
        { "sqlite", "CREATE TRIGGER tr AFTER INSERT ON customers BEGIN DROP TABLE orders; END;\nSELECT o.| FROM orders o", ["status"], [] },
        // A snapshot table the script dropped is no longer listed (as on SQL Server).
        { "pg", "DROP TABLE customers;\nSELECT * FROM |", ["orders"], ["customers"] },
        { "duckdb", "DROP TABLE customers;\nSELECT * FROM |", ["orders"], ["customers"] },
        { "tsql", "DROP TABLE customers;\nSELECT * FROM |", ["orders"], ["customers"] },
        // Review round 3: a temp table does not stand for a schema's table of the same name.
        { "pg", "CREATE TEMP TABLE orders AS SELECT id FROM public.orders;\nSELECT * FROM public.orders o WHERE o.|", ["status", "id"], [] },
        { "duckdb", "CREATE TEMP TABLE orders AS SELECT id FROM main.orders;\nSELECT * FROM main.orders o WHERE o.|", ["status", "id"], [] },
        // KEY / INDEX / PERIOD are column names where the dialect does not reserve them; after ADD COLUMN always.
        { "pg", "CREATE TEMP TABLE kv (key text, value text, period date);\nSELECT kv.| FROM kv", ["key", "value", "period"], [] },
        { "sqlite", "CREATE TEMP TABLE kv (key text, value text);\nSELECT kv.| FROM kv", ["key", "value"], [] },
        { "duckdb", "CREATE TEMP TABLE kv (key text, value text);\nSELECT kv.| FROM kv", ["key", "value"], [] },
        { "pg", "ALTER TABLE orders ADD COLUMN key text;\nSELECT o.| FROM orders o", ["key", "status"], [] },
        { "mysql", "CREATE TEMPORARY TABLE kv (id int, KEY ix_id (id), value text);\nSELECT kv.| FROM kv", ["id", "value"], ["KEY", "ix_id"] },
        // A table created in another schema is offered qualified, and its columns resolve.
        { "pg", "CREATE TABLE audit.log (msg text);\nSELECT * FROM |", ["audit.log"], ["log"] },
        { "pg", "CREATE TABLE audit.log (msg text);\nSELECT l.| FROM audit.log l", ["msg"], [] },
        // Review round 4: MySQL and Oracle create temp tables in the current schema, so a qualified name reaches them.
        { "mysql", "CREATE TEMPORARY TABLE tmp (a int);\nSELECT x.| FROM shop.tmp x", ["a"], [] },
        { "oracle", "CREATE GLOBAL TEMPORARY TABLE tmp (a NUMBER);\nSELECT x.| FROM APP.tmp x", ["A"], [] },
        // ADD PARTITION is a partition clause, not a column (Oracle, MySQL).
        { "oracle", "ALTER TABLE orders ADD PARTITION q4 VALUES LESS THAN (10);\nSELECT o.| FROM orders o", ["STATUS"], ["PARTITION"] },
        { "mysql", "ALTER TABLE orders ADD PARTITION (PARTITION p9 VALUES LESS THAN (10));\nSELECT o.| FROM orders o", ["status"], ["PARTITION", "p9"] },
        // pg_temp.t reaches only a temp table, never the snapshot's.
        { "pg", "SELECT o.| FROM pg_temp.orders o", [], ["status"] },
        { "pg", "CREATE TEMP TABLE orders (tmp_col int);\nSELECT o.| FROM pg_temp.orders o", ["tmp_col"], ["status"] },
        // A permanent table of the same name, created or dropped after the temp one, leaves pg_temp.t alone.
        { "pg", "CREATE TEMP TABLE t (tmp_col int);\nCREATE TABLE t (perm_col int);\nSELECT x.| FROM pg_temp.t x", ["tmp_col"], ["perm_col"] },
        { "pg", "CREATE TEMP TABLE t (tmp_col int);\nDROP TABLE public.t;\nSELECT x.| FROM pg_temp.t x", ["tmp_col"], [] },
        { "pg", "CREATE TABLE pg_temp.t2 (tmp_col int);\nSELECT x.| FROM pg_temp.t2 x", ["tmp_col"], [] },
        { "oracle", "CREATE TABLE p_list (id NUMBER, partition NUMBER);\nSELECT x.| FROM p_list x", ["ID", "PARTITION"], [] },
    };

    /// <summary>A document read that faults (outside completion's own catch) answers as if nothing switched, never with an error.</summary>
    [Fact]
    public void A_faulting_document_scan_answers_as_if_nothing_switched()
    {
        var faulty = new Querithm.Intelligence.PgSql.Completion.PgCompletionRules
        {
            Id = "faulty", Names = StringComparer.Ordinal, FoldsUnquoted = false, DefaultSchema = "x", IsReserved = _ => false, IsPlain = _ => true,
            DollarBodiesAreCode = false, BuiltinTypes = [],
            Tokenize = _ => throw new InvalidOperationException("tokenizer bug"), Statements = (_, _) => [],
        };
        var seen = Querithm.Intelligence.PgSql.Completion.DocumentStatements.Scan<string>(faulty, "USE x;", "faulty-" + Guid.NewGuid(), 6, "k", (_, _) => (0, "x"));
        Assert.Empty(seen);
    }

    [Theory, MemberData(nameof(ReviewCases))]
    public void Review_findings_stay_fixed(string engine, string sql, string[] must, string[] mustNot)
    {
        var labels = Labels(engine, sql);
        Assert.True(must.All(labels.Contains) && !mustNot.Any(labels.Contains), $"{engine} `{sql}`: got [{string.Join(", ", labels.Take(30))}]");
    }
}

/// <summary>Wall-clock: alone in the timing collection.</summary>
[Collection("timing")]
public class Phase1CompletionTimingTests
{
    /// <summary>
    /// A long routine with many select-list aliases: finding the IS / AS that ends a header walked back from every AS, so
    /// a routine of n aliases cost about n² steps (found in review, 2026-12-02).
    /// </summary>
    [Theory]
    [InlineData("oracle")]
    [InlineData("mysql")]
    public void A_long_routine_stays_within_budget(string engine)
    {
        var sb = new StringBuilder();
        sb.Append(engine == "oracle" ? "CREATE OR REPLACE PROCEDURE p(p_id NUMBER) IS\n  v_total NUMBER;\nBEGIN\n" : "DELIMITER $$\nCREATE PROCEDURE p(IN p_id INT)\nBEGIN\n  DECLARE v_total INT;\n");
        sb.Append("  SELECT ");
        for (var i = 0; i < 20_000; i++) sb.Append(i == 0 ? "" : ", ").Append($"id AS a{i}");
        sb.Append(" FROM orders;\n  SELECT * FROM orders WHERE id = |;\nEND");
        sb.Append(engine == "oracle" ? ";" : "$$\nDELIMITER ;");
        _ = Phase1CompletionTests.Labels(engine, "SELECT 1 FROM orders WHERE id = |"); // JIT
        // The best of three: what another program takes from one of them is not the routine's.
        var best = double.MaxValue;
        for (var run = 0; run < 3 && best >= 2_000; run++)
        {
            var sw = Stopwatch.StartNew();
            var labels = Phase1CompletionTests.Labels(engine, sb.ToString() + new string('\n', run)); // another text, so nothing of the run before is found again
            best = Math.Min(best, sw.Elapsed.TotalMilliseconds);
            Assert.Contains(engine == "oracle" ? "V_TOTAL" : "v_total", labels);
        }
        Assert.True(best < TestTime.Budget(2_000), $"{engine}: {best:F0} ms");
    }
}
