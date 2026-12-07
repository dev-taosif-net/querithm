using System.Diagnostics;
using System.Text;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.DuckDb;
using Querithm.Intelligence.MySql;
using Querithm.Intelligence.Oracle;
using Querithm.Intelligence.PgSql;
using Querithm.Intelligence.PgSql.Completion;
using Querithm.Intelligence.Sqlite;

namespace Querithm.Tests;

/// <summary>
/// §14 #5f: a changed long document is read again only around the change (PgDocument.Incremental). Whatever the edit,
/// the document read in part must be the one a whole read gives — every token and statement, on every PostgreSQL-family
/// engine — and a dialect whose state crosses statements (MySQL DELIMITER, executable comments) is always read whole.
/// </summary>
[Collection("timing")]
public class IncrementalDocumentTests(Xunit.Abstractions.ITestOutputHelper output)
{
    static PgCompletionRules Rules(string engine) => engine switch
    {
        "pg" => PgCompletionRules.Postgres,
        "duckdb" => DuckDbLanguageService.RulesFor("main"),
        "sqlite" => SqliteCompletion.Rules,
        "mysql" => MySqlCompletion.RulesFor(MySqlLexMode.Default, "shop"),
        _ => OracleCompletion.RulesFor("APP"),
    };

    static string Unit(string engine, int i) => engine switch
    {
        "pg" => $"""
            SELECT o.id, 'a;b' AS s, o.total FROM orders o WHERE o.id > {i}; -- note; here
            /* block ; comment */ UPDATE orders SET status = 'x' WHERE id = {i};
            CREATE FUNCTION f{i}(a int) RETURNS int AS $$ BEGIN RETURN a + {i}; END $$ LANGUAGE plpgsql;
            DO $b$ BEGIN PERFORM 1; END $b$;
            CREATE TEMP TABLE t{i} AS SELECT 1 AS a;
            INSERT INTO orders (id) VALUES ({i}) ON CONFLICT (id) DO UPDATE SET total = excluded.total;

            """,
        "duckdb" => $"""
            USE shop.main;
            SELECT * FROM orders QUALIFY row_number() OVER (PARTITION BY id) = {i};
            SET schema = 'sales'; SELECT 'x;y', $$dollar; string$$ FROM t{i};
            CREATE TEMP TABLE t{i} AS SELECT {i} AS a; -- c
            INSERT OR REPLACE INTO orders VALUES ({i});

            """,
        "sqlite" => $"""
            SELECT id, "q;x" FROM orders WHERE id = {i};
            CREATE TRIGGER tr{i} AFTER INSERT ON orders BEGIN UPDATE orders SET total = 0 WHERE id = new.id; DELETE FROM t WHERE 1; END;
            INSERT OR IGNORE INTO orders (id) VALUES ({i}); /* c; */
            CREATE TEMP TABLE t{i} (a INT);

            """,
        "mysql" => $"""
            USE shop;
            SELECT `id`, 'a\';b' FROM orders WHERE id = {i}; # hash comment;
            INSERT IGNORE INTO orders (id) VALUES ({i}) ON DUPLICATE KEY UPDATE total = VALUES(total);
            UPDATE orders o JOIN customers c ON c.id = o.customer_id SET o.total = {i};
            CREATE TEMPORARY TABLE t{i} AS SELECT 1 AS a;

            """,
        _ => $"""
            ALTER SESSION SET CURRENT_SCHEMA = HR;
            SELECT q'[a;b]' AS s, e.ename FROM emp e START WITH e.mgr IS NULL CONNECT BY PRIOR e.empno = e.mgr;
            BEGIN
              UPDATE emp SET sal = sal + {i} WHERE empno = {i};
              IF 1 = 1 THEN NULL; END IF;
            END;
            /
            CREATE OR REPLACE PROCEDURE p{i} IS
              v NUMBER := {i};
            BEGIN
              SELECT COUNT(*) INTO v FROM emp;
            END;
            /
            SET SERVEROUTPUT ON
            PROMPT done {i}
            SELECT * FROM dept MINUS SELECT * FROM dept2;
            COMMIT; SET SERVEROUTPUT ON
            SELECT 1 FROM dual;SELECT 2 FROM dual;
            CREATE TABLE t{i} (a NUMBER); ALTER TABLE t{i} ADD (b NUMBER);

            """,
    };

    static string Script(string engine, int chars)
    {
        var sb = new StringBuilder();
        for (var i = 0; sb.Length < chars; i++) sb.Append(Unit(engine, i));
        return sb.ToString();
    }

    static readonly string[] Inserts =
    [
        "'", "\"", ";", "\n", "$$", "$b$", "/*", "*/", "--", "#", " BEGIN ", " END;", "x", " ", "(", ")", "`", "\n/\n", "q'[", "]'",
        "DELIMITER $$\n", "/*!50000 ", "CREATE TEMP TABLE z (a int);", "\nSET schema = 's';\n", "SELECT ", "ALTER SESSION SET CURRENT_SCHEMA = X;\n",
    ];

    /// <summary>A document read whole, outside the cache (a docId nobody else uses).</summary>
    static PgDocument Whole(PgCompletionRules rules, string text)
    {
        using var scope = PgCompletionRules.Use(rules);
        var d = PgDocument.Get(text, "whole-" + Guid.NewGuid());
        _ = d.Statements;
        return d;
    }

    static void AssertSame(PgDocument expected, PgDocument actual, string what)
    {
        Assert.True(expected.Raw.Count == actual.Raw.Count, $"{what}: {expected.Raw.Count} tokens read whole, {actual.Raw.Count} in part");
        for (var i = 0; i < expected.Raw.Count; i++)
            Assert.True(expected.Raw[i] == actual.Raw[i], $"{what}: token {i}: {expected.Raw[i]} whole, {actual.Raw[i]} in part");
        var es = expected.Statements;
        var acts = actual.Statements;
        Assert.True(es.Count == acts.Count, $"{what}: {es.Count} statements read whole, {acts.Count} in part");
        for (var k = 0; k < es.Count; k++)
        {
            Assert.True(es[k].SequenceEqual(acts[k]), $"{what}: statement {k} differs ({es[k].FirstOrDefault()} … whole, {acts[k].FirstOrDefault()} … in part)");
            Assert.True(expected.StartsUnit(k) == actual.StartsUnit(k), $"{what}: statement {k} starts a unit: {expected.StartsUnit(k)} whole, {actual.StartsUnit(k)} in part");
        }
        // The script's table changes, kept around the region read again (review 2026-12-02).
        static string Table(ScriptTable x) =>
            $"{x.Change} {x.Schema}.{x.Name}@{x.Offset} body {x.Body} temp {x.Temporary} [{string.Join(" ", x.Definition.Select(d => $"{d.Text}@{d.Offset}"))}] "
            + $"[{string.Join(" | ", x.Columns.Select(c => string.Join(" ", c.Select(d => $"{d.Text}@{d.Offset}"))))}]";
        var et = expected.ScriptTables.Select(Table).ToList();
        var at = actual.ScriptTables.Select(Table).ToList();
        Assert.True(et.SequenceEqual(at), $"{what}: script tables differ:\n whole:   {string.Join("\n          ", et.Take(8))}\n in part: {string.Join("\n          ", at.Take(8))}");
    }

    [Theory]
    [InlineData("pg", 1)]
    [InlineData("pg", 2)]
    [InlineData("duckdb", 3)]
    [InlineData("sqlite", 4)]
    [InlineData("mysql", 5)]
    [InlineData("oracle", 6)]
    [InlineData("oracle", 7)]
    [InlineData("oracle", 8)]
    [InlineData("pg", 9)]
    public void Any_edit_reads_in_part_exactly_what_a_whole_read_gives(string engine, int seed)
    {
        var rules = Rules(engine);
        var random = new Random(seed);
        var text = Script(engine, 48_000);
        var docId = $"incremental-{engine}-{seed}-{Guid.NewGuid()}";
        using (PgCompletionRules.Use(rules)) _ = PgDocument.Get(text, docId).Statements;
        var before = PgDocument.IncrementalBuilds;
        for (var step = 0; step < 120; step++)
        {
            var at = random.Next(text.Length + 1);
            switch (random.Next(4))
            {
                case 0 or 1: text = text.Insert(at, Inserts[random.Next(Inserts.Length)]); break;
                case 2: text = text.Remove(Math.Min(at, text.Length - 1), Math.Min(1 + random.Next(6), text.Length - Math.Min(at, text.Length - 1))); break;
                default:
                    // Typing a word, as a keystroke at a time.
                    foreach (var ch in "orders")
                    {
                        text = text.Insert(at++, ch.ToString());
                        PgDocument partial;
                        using (PgCompletionRules.Use(rules)) partial = PgDocument.Get(text, docId);
                        AssertSame(Whole(rules, text), partial, $"{engine} seed {seed} step {step} (typing at {at})");
                    }
                    continue;
            }
            PgDocument doc;
            using (PgCompletionRules.Use(rules)) doc = PgDocument.Get(text, docId);
            AssertSame(Whole(rules, text), doc, $"{engine} seed {seed} step {step} (edit at {at})");
        }
        // Most edits were read in part (a DELIMITER or an executable comment typed into a MySQL script ends that).
        Assert.True(PgDocument.IncrementalBuilds - before >= 20, $"{engine}: only {PgDocument.IncrementalBuilds - before} documents read in part");
    }

    [Theory]
    [InlineData("DELIMITER $$\nCREATE PROCEDURE p() BEGIN SELECT 1; END$$\nDELIMITER ;\n")]
    [InlineData("/*!50000 SELECT 1; SELECT 2; */;\n")]
    public void A_mysql_script_whose_state_crosses_statements_is_always_read_whole(string head)
    {
        var rules = Rules("mysql");
        var text = head + Script("mysql", 48_000);
        var docId = "mysql-state-" + Guid.NewGuid();
        using (PgCompletionRules.Use(rules)) _ = PgDocument.Get(text, docId).Statements;
        var before = PgDocument.IncrementalBuilds;
        text = text.Insert(text.Length - 100, "x");
        PgDocument doc;
        using (PgCompletionRules.Use(rules)) doc = PgDocument.Get(text, docId);
        Assert.Equal(before, PgDocument.IncrementalBuilds);
        AssertSame(Whole(rules, text), doc, "mysql");
    }

    // External review 2026-12-03 item 2 (M13 g): DuckDB maps U+00A0 and similar characters to spaces by a state machine that
    // does not know block comments, so the quote in `/* don't */` changes the mapping of every later one. A region read on
    // its own starts that machine afresh.

    const string Nbsp = " ";

    static void TypeAndCompare(PgCompletionRules rules, ref string text, string docId, int at, string typed, string what)
    {
        foreach (var ch in typed)
        {
            text = text.Insert(at++, ch.ToString());
            PgDocument partial;
            using (PgCompletionRules.Use(rules)) partial = PgDocument.Get(text, docId);
            AssertSame(Whole(rules, text), partial, $"{what} (typed up to '{ch}' at {at})");
        }
    }

    [Fact]
    public void A_duckdb_unicode_space_typed_after_a_quote_in_a_block_comment_reads_as_a_whole_read()
    {
        var rules = Rules("duckdb");
        var text = "/* don't */\n" + Script("duckdb", 40_000);
        var docId = "duckdb-nbsp-" + Guid.NewGuid();
        using (PgCompletionRules.Use(rules)) _ = PgDocument.Get(text, docId).Statements;
        TypeAndCompare(rules, ref text, docId, text.LastIndexOf("USE shop.main;", StringComparison.Ordinal), "SELECT a" + Nbsp + "b FROM t;\n", "duckdb, U+00A0 after /* don't */");
    }

    [Fact]
    public void A_duckdb_quote_typed_into_a_block_comment_changes_later_unicode_spaces_as_a_whole_read()
    {
        // The edit is at the top; the U+00A0 it changes is in a statement kept from the old document.
        var rules = Rules("duckdb");
        var text = "/* dont */\n" + Script("duckdb", 40_000) + "SELECT a" + Nbsp + "b FROM t;\n" + Script("duckdb", 2_000);
        var docId = "duckdb-nbsp-suffix-" + Guid.NewGuid();
        using (PgCompletionRules.Use(rules)) _ = PgDocument.Get(text, docId).Statements;
        TypeAndCompare(rules, ref text, docId, "/* don".Length, "'", "duckdb, quote typed into a comment");
        TypeAndCompare(rules, ref text, docId, "/* don't".Length, "'", "duckdb, second quote");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_duckdb_script_with_a_quote_in_a_block_comment_is_still_read_in_part(bool unicodeSpaceFarAway)
    {
        // The reverted fix read such a script whole on every keystroke (§14 #5f). Only an edit whose region or later text
        // DuckDB would map differently is read whole now.
        var rules = Rules("duckdb");
        var text = "/* don't */\nSELECT 1" + (unicodeSpaceFarAway ? Nbsp : " ") + "AS x;\n" + Script("duckdb", 48_000);
        var docId = "duckdb-dont-" + Guid.NewGuid();
        using (PgCompletionRules.Use(rules)) _ = PgDocument.Get(text, docId).Statements;
        var before = PgDocument.IncrementalBuilds;
        TypeAndCompare(rules, ref text, docId, text.LastIndexOf("USE shop.main;", StringComparison.Ordinal), "SELECT orders;", "duckdb, /* don't */");
        Assert.True(PgDocument.IncrementalBuilds - before >= 10, $"only {PgDocument.IncrementalBuilds - before} of 14 keystrokes read in part");
    }

    [Fact]
    public void A_short_document_is_read_whole()
    {
        var rules = Rules("pg");
        var text = Script("pg", 4_000);
        var docId = "short-" + Guid.NewGuid();
        using (PgCompletionRules.Use(rules)) _ = PgDocument.Get(text, docId).Statements;
        var before = PgDocument.IncrementalBuilds;
        using (PgCompletionRules.Use(rules)) _ = PgDocument.Get(text.Insert(100, "x"), docId);
        Assert.Equal(before, PgDocument.IncrementalBuilds);
    }

    // ---------------------------------------------------------------------------------------------- the §14 #5f target

    static IDialectService Service(string engine) => engine switch
    {
        "pg" => new PgLanguageService(), "mysql" => new MySqlLanguageService(), "oracle" => new OracleLanguageService(),
        "sqlite" => new SqliteLanguageService(), _ => new DuckDbLanguageService(),
    };

    static Dialect DialectOf(string engine) => engine switch
    {
        "pg" => Dialect.Pg, "mysql" => Dialect.MySql, "oracle" => Dialect.Oracle, "sqlite" => Dialect.Sqlite, _ => Dialect.DuckDb,
    };

    /// <summary>
    /// §14 #5f: keystrokes in the last statement of a ~1 MB script (the Tier2CancellationTests document), each a new text
    /// for the same docId. Measured 2026-12-02 before this change (Release, dev machine): median 308–653 ms a key.
    /// </summary>
    [Theory]
    [InlineData("pg")]
    [InlineData("mysql")]
    [InlineData("oracle")]
    [InlineData("sqlite")]
    [InlineData("duckdb")]
    [InlineData("duckdb-dont")] // external review 2026-12-03 item 2: `/* don't */` and a U+00A0 at the top
    public void A_keystroke_in_a_1_mb_document_is_answered_within_the_budget(string engine)
    {
        var sb = new StringBuilder();
        if (engine == "duckdb-dont") sb.Append("/* don't */\nSELECT 1").Append(Nbsp).Append("AS x;\n");
        for (var i = 0; sb.Length < 1_000_000; i++)
            sb.Append("SELECT o.id, o.status, c.full_name FROM orders o JOIN customers c ON c.customer_id = o.customer_id WHERE o.total > ")
              .Append(i).Append(" AND o.status = 'open';\n");
        sb.Append("SELECT o.");
        var offset = sb.Length;
        sb.Append(" FROM orders o");
        var text = sb.ToString();
        var svc = Service(engine);
        string N(string s) => engine == "oracle" ? s.ToUpperInvariant() : s;
        var snap = new SchemaSnapshot
        {
            ProfileId = "p", Database = "shop", Status = SnapshotStatus.Fresh, Fks = [],
            Objects = [new SnapObject { Id = 1, Schema = engine switch { "pg" => "public", "mysql" => "shop", "oracle" => "APP", _ => "main" }, Name = N("orders"), Kind = ObjectKind.Table,
                Columns = [new SnapColumn { Name = N("id"), Type = "integer" }, new SnapColumn { Name = N("status"), Type = "text" }] }],
        };
        var schema = new FakeSchema(snap, "shop");
        var docId = "keys-" + Guid.NewGuid();
        CompleteParams At(string t, int o) => new()
        {
            DocId = docId, Text = t, Offset = o, Dialect = DialectOf(engine), ProfileId = "p", Database = "shop", Schema = engine == "oracle" ? "APP" : null,
        };
        svc.Complete(At(text, offset), schema, CancellationToken.None); // the document's first read (cold: not this target)
        var times = new List<double>();
        for (var k = 0; k < 12; k++)
        {
            text = text.Insert(offset, k % 2 == 0 ? "i" : "");
            if (k % 2 == 1) text = text.Remove(offset, 1);
            // Garbage collected first, as in the other §14 timing tests: a collection the test host owes measured the host.
            GC.Collect();
            GC.WaitForPendingFinalizers();
            var sw = Stopwatch.StartNew();
            var items = svc.Complete(At(text, offset + (k % 2 == 0 ? 1 : 0)), schema, CancellationToken.None);
            times.Add(sw.Elapsed.TotalMilliseconds);
            if (k % 2 == 0) Assert.Contains(items, i => i.Label.Equals("id", StringComparison.OrdinalIgnoreCase));
        }
        times.Sort();
        var p95 = times[(int)Math.Ceiling(times.Count * 0.95) - 1];
        output.WriteLine($"{engine}: median {times[times.Count / 2]:F1} ms, p95 {p95:F1} ms");
        Assert.True(p95 <= 150, $"{engine}: a keystroke in a 1 MB document took p95 {p95:F1} ms (median {times[times.Count / 2]:F1} ms)");
    }
}
