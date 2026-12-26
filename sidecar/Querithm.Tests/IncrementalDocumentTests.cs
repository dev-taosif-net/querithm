using System.Diagnostics;
using System.Text;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.Cassandra;
using Querithm.Intelligence.ClickHouse;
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
/// engine — also where state crosses statements (MySQL DELIMITER lines, executable comments).
/// </summary>
[Collection("timing")]
public class IncrementalDocumentTests
{
    readonly Xunit.Abstractions.ITestOutputHelper output;

    /// <summary>The documents other tests left count to the 64 the cache holds before it starts over, the one under test with them.</summary>
    public IncrementalDocumentTests(Xunit.Abstractions.ITestOutputHelper output)
    {
        this.output = output;
        PgDocument.ClearCache();
    }

    static PgCompletionRules Rules(string engine) => engine switch
    {
        "pg" => PgCompletionRules.Postgres, "cockroach" => PgCompletionRules.Cockroach, "clickhouse" => ClickHouseLanguageService.RulesFor("shop"),
        "duckdb" => DuckDbLanguageService.RulesFor("main"),
        "sqlite" => SqliteCompletion.Rules,
        "mysql" or "mysqldump" => MySqlCompletion.RulesFor(MySqlLexMode.Default, "shop"), "tidb" => MySqlCompletion.RulesFor(TiDbLanguageService.TiDbMode, "shop"),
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
        "cockroach" => $"""
            SELECT o.id, 'a;b' AS s FROM [SHOW TABLES] o WHERE o.id > {i}; -- note; here
            UPSERT INTO orders (id, note) VALUES ({i}, e'it\'s; {i}');
            SET search_path = sales, public; CREATE TABLE t{i} (id INT8, b{i} STRING) LOCALITY GLOBAL;
            CREATE FUNCTION f{i}(a int) RETURNS int AS $$ BEGIN RETURN a; END $$ LANGUAGE plpgsql;
            ALTER TABLE t{i} ADD COLUMN c INT8; SHOW JOBS
            SELECT 1;

            """,
        "clickhouse" => $"""
            SELECT id, 'a\'b;c' AS s FROM orders FINAL PREWHERE id = {i} SETTINGS max_threads = 1;
            INSERT INTO orders (id) VALUES ({i}); /* block; /* nested */ comment */
            CREATE TABLE t{i} (id UInt64, s String) ENGINE = MergeTree ORDER BY id; # hash; comment
            ALTER TABLE t{i} ADD COLUMN c UInt8; SELECT $$here;doc$$, `q;x` FROM t{i};

            """,
        // What mysqldump and procedure scripts hold: executable comments (one with a ';' inside), DELIMITER lines.
        "mysqldump" => $"""
            /*!40101 SET @saved_cs_client = @@character_set_client */;
            CREATE TABLE `t{i}` (`id` int NOT NULL, `note` varchar(20)) ENGINE=InnoDB;
            INSERT INTO `t{i}` VALUES ({i},'it\'s; x'),({i},'y');
            DELIMITER ;;
            /*!50003 CREATE*/ /*!50017 DEFINER=`root`@`%`*/ /*!50003 TRIGGER tr{i} BEFORE INSERT ON t{i} FOR EACH ROW BEGIN
              SET NEW.id = {i}; CREATE TEMPORARY TABLE x{i} (a int);
            END */;;
            DELIMITER ;
            /*!50000 SELECT {i}; SELECT 2; */;
            DELIMITER $$
            CREATE PROCEDURE p{i}(IN a INT) BEGIN UPDATE t SET b = a WHERE c = {i}; END$$
            SELECT {i} $$
            CREATE PROCEDURE q{i}() SELECT 1; $$
            DELIMITER ;
            USE shop;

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
        "mysql" or "tidb" => $"""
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
        var docId = "whole-" + Guid.NewGuid();
        var d = PgDocument.Get(text, docId);
        PgDocument.Forget(docId); // the cache starts over at 64 documents, and the one under test would be read whole
        return d;
    }

    static void AssertSame(PgDocument expected, PgDocument actual, string what)
    {
        Assert.True(expected.Raw.Count == actual.Raw.Count, $"{what}: {expected.Raw.Count} tokens read whole, {actual.Raw.Count} in part");
        // As one sequence (SequenceEqual), and each on its own only to name the first that differs.
        if (!expected.Raw.SequenceEqual(actual.Raw))
            for (var i = 0; i < expected.Raw.Count; i++)
                Assert.True(expected.Raw[i] == actual.Raw[i], $"{what}: token {i}: {expected.Raw[i]} whole, {actual.Raw[i]} in part");
        for (var i = 0; i < expected.Raw.Count; i += 97) Assert.Equal(expected.Raw[i], actual.Raw[i]);
        var es = expected.Statements.ToList();
        var acts = actual.Statements.ToList();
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
        static bool Same(ScriptTable a, ScriptTable b) =>
            (a.Change, a.Schema, a.Name, a.Offset, a.Body, a.Temporary) == (b.Change, b.Schema, b.Name, b.Offset, b.Body, b.Temporary)
            && a.Definition.SequenceEqual(b.Definition) && a.Columns.Count == b.Columns.Count && a.Columns.Zip(b.Columns).All(c => c.First.SequenceEqual(c.Second));
        static bool SameTables(IReadOnlyList<ScriptTable> a, IReadOnlyList<ScriptTable> b) => a.Count == b.Count && a.Zip(b).All(t => Same(t.First, t.Second));
        var et = expected.ScriptTables;
        if (!SameTables(et, actual.ScriptTables))
            Assert.Fail($"{what}: script tables differ:\n whole:   {string.Join("\n          ", et.Select(Table).Take(8))}\n in part: {string.Join("\n          ", actual.ScriptTables.Select(Table).Take(8))}");
        if (et.Count > 0)
        {
            var name = et[et.Count / 2].Name;
            Assert.True(SameTables(et.Where(t => expected.Rules.Names.Equals(t.Name, name)).ToList(), actual.ScriptTablesNamed(name)), $"{what}: the changes to {name} differ");
        }
        // What is read from the statements block by block (the schema switches), and the statement around a cursor.
        static (int, string)? Lead(List<PgToken> st, bool unit) =>
            st.FindIndex(t => !t.IsTrivia) is >= 0 and var f && (st[f].Is("USE") || st[f].Is("SET") || st[f].Is("ALTER")) ? (st[f].Offset, $"{unit} {st[^1].Text}@{st.Count}") : null;
        Assert.Equal(es.Select((st, k) => Lead(st, expected.StartsUnit(k))).OfType<(int, string)>(), actual.Facts("lead", Lead));
        var firsts = es.Select(st => st.FindIndex(t => !t.IsTrivia) is >= 0 and var f ? st[f].Offset : -1).ToList();
        for (var offset = 0; offset <= actual.Text.Length; offset += 1 + actual.Text.Length / 10)
        {
            var pick = firsts.FindIndex(f => f >= 0);
            for (var k = 0; k < firsts.Count && (firsts[k] < 0 || firsts[k] < offset); k++) if (firsts[k] >= 0) pick = k;
            Assert.True(pick == actual.StatementAt(offset), $"{what}: the statement at {offset} is {pick}, read as {actual.StatementAt(offset)}");
        }
    }

    /// <summary>A request with its cursor there: the document as a whole read gives it, or none where a whole read has no answer either.</summary>
    static void AssertSameAt(PgCompletionRules rules, string text, string docId, int cursor, string what)
    {
        var whole = Whole(rules, text);
        using var scope = PgCompletionRules.Use(rules);
        var doc = PgDocument.At(text, docId, cursor);
        if (doc == null) Assert.True(PgCompletionContext.At(whole, cursor) == null, $"{what}: no document for a cursor outside a string or comment");
        AssertSame(whole, doc ?? PgDocument.Get(text, docId), what);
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
    [InlineData("cockroach", 10)]
    [InlineData("clickhouse", 11)]
    [InlineData("tidb", 12)]
    [InlineData("mysqldump", 13)]
    [InlineData("mysqldump", 18)]
    [InlineData("mysqldump", 15)]
    [InlineData("duckdb", 16)]
    [InlineData("sqlite", 17)]
    public void Any_edit_reads_in_part_exactly_what_a_whole_read_gives(string engine, int seed) => EditAtRandom(engine, seed, Script(engine, 48_000), Inserts);

    /// <summary>
    /// A client's lines and ClickHouse's rows (ClientLinesTests): a string or comment ends with them, which a part of the script
    /// read on its own has to see as the whole does, also when the edit is far above on the same line.
    /// </summary>
    [Theory]
    [InlineData("pg", 21)]
    [InlineData("cockroach", 22)]
    [InlineData("mysql", 23)]
    [InlineData("tidb", 24)]
    [InlineData("oracle", 25)]
    [InlineData("sqlite", 26)]
    [InlineData("duckdb", 27)]
    [InlineData("clickhouse", 28)]
    public void Any_edit_around_lines_that_are_no_sql_reads_in_part_as_a_whole_read(string engine, int seed)
    {
        var line = engine switch
        {
            "pg" or "cockroach" => "\\echo it's {0}; don't\nSELECT {0} \\gset it's\n",
            "mysql" or "tidb" => "\\! echo it's {0}; don't\nsource it's.sql\nSELECT {0}\\G SELECT 'a\nb';\n",
            "oracle" => "REM it's {0}; don't\nPROMPT it's -\n one's /* line\n",
            "clickhouse" => "INSERT INTO t FORMAT TSV\n{0}\tit's\n;\nINSERT INTO t FORMAT CSV {0},it's;\n",
            _ => ".print it's {0}; don't\n",
        };
        var script = new StringBuilder();
        for (var i = 0; script.Length < 48_000; i++) script.Append(Unit(engine, i)).Append(string.Format(System.Globalization.CultureInfo.InvariantCulture, line, i));
        EditAtRandom(engine, seed, script.ToString(), [.. Inserts, "\\", "\n\\echo it's", "\n.", "\n.x ", "\nsystem ", "\nREM ", "\nSET ", " -\n", " format TSV\n", "INSERT INTO t FORMAT x ", "\n;\n", ";", ";", "'", "'"]);
    }

    /// <summary>
    /// The same in lines of about 5,000 characters, longer than what is read again: a client's command may stand anywhere on one, and so may a
    /// <c>\</c> that is none. (On one line for the whole script a <c>--</c> typed anywhere leaves no statement behind it.)
    /// </summary>
    [Theory]
    [InlineData("pg", 41)]
    [InlineData("cockroach", 42)]
    [InlineData("mysql", 43)]
    [InlineData("tidb", 44)]
    [InlineData("clickhouse", 45)]
    public void Any_edit_in_a_script_of_long_lines_reads_in_part_as_a_whole_read(string engine, int seed)
    {
        var script = new StringBuilder();
        for (var i = 0; script.Length < 48_000; i++)
            script.Append(System.Globalization.CultureInfo.InvariantCulture, $"SELECT {i}, {(engine is "pg" or "cockroach" ? "E" : "")}'a\\'b' FROM orders; ").Append(i % 40 != 39 ? "" : engine switch
            {
                "pg" or "cockroach" => "SELECT 1 \\gset it's \\\\ ",
                "clickhouse" => "INSERT INTO t FORMAT TSV it's; ",
                _ => "SELECT 1\\G ",
            }).Append(i % 100 == 99 ? "\n" : "");
        EditAtRandom(engine, seed, script.ToString(), [.. Inserts, "\\", "\\\\", "\\echo it's", "\\G", ";", ";", "'", "'"], least: 10);
    }

    /// <summary>
    /// ClickHouse: a <c>"</c> that opens a value of a row has its end anywhere below, or none, and then it opens nothing. Typed far above the
    /// next one, and typed far below one that is open.
    /// </summary>
    [Theory]
    [InlineData("CSV", "1,@b\n2,c\n")]
    [InlineData("CSV", "'x',@b\n")]
    [InlineData("CSV", "[1],5\" pipe,@b\n")] // no JSON, though it begins as JSON does
    [InlineData("CSV", "'x,@b'")] // no SQL string, though it looks like one
    [InlineData("JSONEachRow", "{@a: 1}\n")]
    [InlineData("JSONEachRow", "x@a: 1}\n")]
    [InlineData("JSONEachRow", "\"a\": @x\\\"}\n")]
    [InlineData("TSV", "1\t@b\n")] // here it is a character like any other
    public void A_quote_typed_in_rows_reads_as_a_whole_read(string format, string rows)
    {
        var rules = Rules("clickhouse");
        var (above, below) = (Script("clickhouse", 24_000), Script("clickhouse", 24_000).Replace('"', '`'));
        var head = $"{above}INSERT INTO t FORMAT {format}\n{rows[..rows.IndexOf('@')]}";
        var text = $"{head}{rows[(rows.IndexOf('@') + 1)..]};\n{below}SELECT \"x\", 2 FROM orders;\n{below}";
        var docId = $"rows-{format}-{Guid.NewGuid()}";
        using (PgCompletionRules.Use(rules)) _ = PgDocument.Get(text, docId).Statements;
        TypeAndCompare(rules, ref text, docId, head.Length, "\"", $"{format}, above another");
        text = text.Replace("\"x\"", "x", StringComparison.Ordinal);
        using (PgCompletionRules.Use(rules)) _ = PgDocument.Get(text, docId).Statements;
        TypeAndCompare(rules, ref text, docId, text.LastIndexOf("SELECT x", StringComparison.Ordinal) + 7, "\"", $"{format}, below an open one");
    }

    /// <summary>A <c>\</c> in a string is no client's command: with one anywhere before the edit, a script on one line was read whole on every key.</summary>
    [Theory]
    [InlineData("pg", "E'it\\'s'")]
    [InlineData("cockroach", "E'it\\'s'")]
    [InlineData("mysql", "'it\\'s'")]
    [InlineData("tidb", "'it\\'s' /* \\ */")]
    public void A_backslash_in_a_string_of_a_script_on_one_line_leaves_it_read_in_part(string engine, string value)
    {
        var rules = Rules(engine);
        var text = string.Concat(Enumerable.Range(0, 1_500).Select(i => $"SELECT {i}, {value} FROM orders; "));
        var docId = $"one-line-{engine}-{Guid.NewGuid()}";
        using (PgCompletionRules.Use(rules)) _ = PgDocument.Get(text, docId).Statements;
        var before = PgDocument.IncrementalBuilds;
        TypeAndCompare(rules, ref text, docId, text.Length / 2, " orders o", engine);
        Assert.Equal(before + 9, PgDocument.IncrementalBuilds);
    }

    /// <param name="least">So many documents must be read in part: most edits are.</param>
    static void EditAtRandom(string engine, int seed, string text, string[] inserts, int least = 20)
    {
        var rules = Rules(engine);
        var random = new Random(seed);
        var docId = $"incremental-{engine}-{seed}-{Guid.NewGuid()}";
        using (PgCompletionRules.Use(rules)) _ = PgDocument.Get(text, docId).Statements;
        var before = PgDocument.IncrementalBuilds;
        for (var step = 0; step < 120; step++)
        {
            var at = random.Next(text.Length + 1);
            switch (random.Next(5))
            {
                case 4: // a piece of the script moved: cut, then pasted
                    var length = Math.Min(text.Length - at, 1 + random.Next(6_000));
                    var piece = text.Substring(at, length);
                    text = text.Remove(at, length);
                    AssertSameAt(rules, text, docId, at, $"{engine} seed {seed} step {step} (cut {length} at {at})");
                    at = random.Next(text.Length + 1);
                    text = text.Insert(at, piece);
                    break;
                case 0 or 1: text = text.Insert(at, inserts[random.Next(inserts.Length)]); break;
                case 2: text = text.Remove(Math.Min(at, text.Length - 1), Math.Min(1 + random.Next(6), text.Length - Math.Min(at, text.Length - 1))); break;
                default:
                    // Typing a word, as a keystroke at a time.
                    foreach (var ch in "orders")
                    {
                        text = text.Insert(at++, ch.ToString());
                        AssertSameAt(rules, text, docId, at, $"{engine} seed {seed} step {step} (typing at {at})");
                    }
                    continue;
            }
            AssertSameAt(rules, text, docId, at, $"{engine} seed {seed} step {step} (edit at {at})");
        }
        // Most edits were read in part (a DELIMITER line or an opened executable comment typed into a script that has its own soon leaves
        // nothing to start reading from).
        Assert.True(PgDocument.IncrementalBuilds - before >= (engine == "mysqldump" ? 10 : least), $"{engine}: only {PgDocument.IncrementalBuilds - before} documents read in part");
    }

    /// <summary>
    /// Each kind of edit into an unchanged script, then taken back: the edits that open something running on (a string, a
    /// comment, a parenthesis, a delimiter) are read from the script as it was, not from what the last one left.
    /// </summary>
    [Theory]
    [InlineData("pg")]
    [InlineData("cockroach")]
    [InlineData("mysql")]
    [InlineData("tidb")]
    [InlineData("mysqldump")]
    [InlineData("oracle")]
    [InlineData("sqlite")]
    [InlineData("duckdb")]
    [InlineData("clickhouse")]
    public void An_edit_and_its_undo_read_in_part_exactly_what_a_whole_read_gives(string engine)
    {
        var rules = Rules(engine);
        var random = new Random(42);
        var text = Script(engine, 48_000);
        var docId = $"undo-{engine}-{Guid.NewGuid()}";
        using (PgCompletionRules.Use(rules)) _ = PgDocument.Get(text, docId);
        foreach (var insert in Inserts)
            for (var round = 0; round < 2; round++)
            {
                var at = random.Next(text.Length + 1);
                var edited = text.Insert(at, insert);
                using (PgCompletionRules.Use(rules))
                    foreach (var cursor in new[] { at, Math.Min(edited.Length, at + insert.Length + 40) })
                        if (PgDocument.At(edited, docId, cursor) == null)
                            Assert.True(PgCompletionContext.At(Whole(rules, edited), cursor) == null, $"{engine}: {insert} typed at {at}: no document for the cursor at {cursor}");
                AssertSameAt(rules, edited, docId, at + insert.Length, $"{engine}: {insert.ReplaceLineEndings("\\n")} typed at {at}");
                AssertSameAt(rules, text, docId, at, $"{engine}: {insert.ReplaceLineEndings("\\n")} at {at} taken back");
            }
    }

    /// <summary>
    /// What an opened string, comment or heredoc becomes may depend on its closing text far away, past anything read again
    /// around the edit: ClickHouse reads <c>$$</c> as a name unless another <c>$$</c> follows anywhere (2026-12-16: a `$$`
    /// typed at the top of such a script was read as a name, the text up to the far one as code). Each text is typed at the
    /// top of a plain script with one of it at the end, then at the end of one with it at the top.
    /// </summary>
    [Theory]
    [InlineData("pg")]
    [InlineData("cockroach")]
    [InlineData("mysql")]
    [InlineData("tidb")]
    [InlineData("oracle")]
    [InlineData("sqlite")]
    [InlineData("duckdb")]
    [InlineData("clickhouse")]
    public void A_closing_text_far_from_the_edit_reads_as_a_whole_read(string engine)
    {
        var rules = Rules(engine);
        var plain = string.Concat(Enumerable.Range(0, 1_000).Select(i => $"SELECT id FROM orders WHERE id = {i};\n"));
        foreach (var typed in Inserts.Append("$tag$").Append("{a: '").Append("[").Append("q'{"))
        {
            var what = $"{engine}: {typed.ReplaceLineEndings("\\n")}";
            foreach (var (text, at) in new[] { (plain + "SELECT " + typed + "x;\n" + plain[..200], 40), ("SELECT " + typed + "x;\n" + plain, plain.Length - 100) })
            {
                var docId = $"far-{engine}-{Guid.NewGuid()}";
                using (PgCompletionRules.Use(rules)) _ = PgDocument.Get(text, docId);
                AssertSameAt(rules, text.Insert(at, typed), docId, at + typed.Length, $"{what} typed at {at}");
                using (PgCompletionRules.Use(rules)) _ = PgDocument.Get(text, docId);
                AssertSameAt(rules, text.Insert(at, " " + typed + " "), docId, at + 60, $"{what} typed as a word at {at}, the cursor after it");
                AssertSameAt(rules, text, docId, at, $"{what} at {at} taken back");
                PgDocument.Forget(docId);
            }
        }
    }

    /// <summary>
    /// An unclosed string typed near the top of a long script turns every later string inside out. The request at the cursor
    /// has no answer in a string, so the rest of the script is not read for it, and the document stays the one the closing
    /// quote returns to (before: read whole on the opening quote and again on the closing one).
    /// </summary>
    [Theory]
    [InlineData("pg")]
    [InlineData("cockroach")]
    [InlineData("mysql")]
    [InlineData("tidb")]
    [InlineData("mysqldump")]
    [InlineData("oracle")]
    [InlineData("sqlite")]
    [InlineData("duckdb")]
    [InlineData("clickhouse")]
    public void A_string_typed_into_a_long_script_never_reads_the_rest_of_it(string engine)
    {
        var rules = Rules(engine);
        const string head = "SELECT  FROM orders;\n";
        // Strings that stay inside out to the end of the script: no comment or name with a quote of its own puts them right.
        var text = head + string.Concat(Enumerable.Range(0, 1_500).Select(i => $"SELECT id FROM orders WHERE status = 'open' AND id = {i};\n"));
        if (engine == "mysqldump") text = head + "DELIMITER $$\n" + text[head.Length..].Replace(";", " $$");
        var docId = $"string-{engine}-{Guid.NewGuid()}";
        using var scope = PgCompletionRules.Use(rules);
        var before = PgDocument.Get(text, docId);
        var at = "SELECT ".Length;
        foreach (var ch in "'ope")
        {
            text = text.Insert(at++, ch.ToString());
            Assert.Null(PgDocument.At(text, docId, at));
            Assert.Null(PgCompletionContext.At(Whole(rules, text), at)); // as a whole read: the cursor is in a string
        }
        text = text.Insert(at++, "'");
        var builds = PgDocument.IncrementalBuilds;
        var closed = PgDocument.At(text, docId, at);
        Assert.Equal(builds + 1, PgDocument.IncrementalBuilds);
        Assert.NotNull(closed);
        AssertSame(Whole(rules, text), closed, engine);
        // Outside the string the open quote does change the rest, which is read then.
        text = text.Remove(at - 1, 1);
        AssertSame(Whole(rules, text), PgDocument.At(text, docId, 3)!, engine);
        Assert.Same(before.Rules, closed.Rules);
    }

    /// <summary>A keystroke keeps the blocks around it: what the new version shares with the old is what it does not read, copy or keep twice.</summary>
    [Theory]
    [InlineData("pg")]
    [InlineData("cockroach")]
    [InlineData("mysql")]
    [InlineData("tidb")]
    [InlineData("mysqldump")]
    [InlineData("oracle")]
    [InlineData("sqlite")]
    [InlineData("duckdb")]
    [InlineData("clickhouse")]
    public void A_keystroke_shares_all_but_a_few_blocks_with_the_version_before(string engine)
    {
        var rules = Rules(engine);
        using var scope = PgCompletionRules.Use(rules);
        var text = Script(engine, 200_000);
        var docId = $"blocks-{engine}-{Guid.NewGuid()}";
        var old = PgDocument.Get(text, docId);
        foreach (var at in new[] { 60, text.Length / 2, text.Length - 60 })
        {
            var now = PgDocument.Get(text = text.Insert(at, "x"), docId);
            var (count, shared) = now.BlocksSharedWith(old);
            Assert.True(count >= 40 && count - shared <= 5, $"{engine}: an edit at {at} of {text.Length} kept {shared} of {count} blocks");
            old = now;
        }
    }

    [Theory]
    [InlineData("DELIMITER $$\nCREATE PROCEDURE p() BEGIN SELECT 1; END$$\nDELIMITER ;\n")]
    [InlineData("/*!50000 SELECT 1; SELECT 2; */;\n")]
    [InlineData("DELIMITER $$\n")] // to the end: every ';' below is inside one statement, which is read whole
    public void A_mysql_script_whose_state_crosses_statements_reads_as_a_whole_read(string head)
    {
        var rules = Rules("mysql");
        var text = head + Script("mysql", 48_000);
        var docId = "mysql-state-" + Guid.NewGuid();
        using (PgCompletionRules.Use(rules)) _ = PgDocument.Get(text, docId).Statements;
        TypeAndCompare(rules, ref text, docId, text.Length - 100, "x;'a'", "mysql, at the end");
        TypeAndCompare(rules, ref text, docId, head.Length, "SELECT 1;\n", "mysql, after the head");
        TypeAndCompare(rules, ref text, docId, 3, "x/* */", "mysql, in the head");
    }

    /// <summary>Which lines are the mysql client's depends on the delimiter above them: a region read again is read with it.</summary>
    [Fact]
    public void A_mysql_script_under_a_delimiter_with_the_clients_lines_reads_as_a_whole_read()
    {
        var rules = Rules("mysql");
        var text = "DELIMITER //\n" + string.Concat(Enumerable.Range(0, 900).Select(i => $"SELECT {i}, 'a' //\nsource it's.sql\n//\nUPDATE orders SET total = {i} //\n"));
        var docId = "mysql-lines-" + Guid.NewGuid();
        using (PgCompletionRules.Use(rules)) _ = PgDocument.Get(text, docId).Statements;
        var before = PgDocument.IncrementalBuilds;
        TypeAndCompare(rules, ref text, docId, text.IndexOf("SELECT 450,", StringComparison.Ordinal), "SELECT 'x' //\n", "mysql, in the middle");
        Assert.True(PgDocument.IncrementalBuilds > before, "no edit was read in part");
        TypeAndCompare(rules, ref text, docId, text.IndexOf("source", StringComparison.Ordinal), "-", "mysql, a line that is no more the client's");
        TypeAndCompare(rules, ref text, docId, 0, "-", "mysql, no DELIMITER line any more");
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

    /// <summary>
    /// A document's tokens are kept for the lexer that read them: a tab moved from MySQL to TiDB (or to another server version)
    /// kept MySQL's reading, in which TiDB's executable comment is a comment.
    /// </summary>
    [Fact]
    public void A_tab_moved_to_a_server_that_lexes_otherwise_is_read_again()
    {
        const string text = "SELECT 1 /*T! , o.id */ FROM orders o;";
        var docId = "moved-" + Guid.NewGuid();
        List<string> Words(MySqlLexMode mode)
        {
            using var scope = PgCompletionRules.Use(MySqlCompletion.RulesFor(mode, "shop"));
            return PgDocument.Get(text, docId).Raw.Where(t => t.Kind == PgTokenKind.Word).Select(t => t.Text).ToList();
        }
        Assert.DoesNotContain("id", Words(MySqlLexMode.Default));
        Assert.Contains("id", Words(TiDbLanguageService.TiDbMode));
        MySqlLexMode[] modes = [MySqlLexMode.Default, new(AnsiQuotes: true), new(NoBackslashEscapes: true), new(TiDb: true), new(MariaDb: true), new(CodeUpTo: 80000), new(CodeUpTo: 50700)];
        Assert.Equal(modes.Length, modes.Select(m => MySqlCompletion.RulesFor(m, "shop").DocumentKey).Distinct().Count());
    }

    /// <summary>The text of a request answered from its open string is not kept: the cache counts one text a document.</summary>
    [Fact]
    public void The_text_of_a_request_in_an_open_string_is_not_kept()
    {
        var rules = Rules("pg");
        var text = "SELECT  FROM orders;\n" + string.Concat(Enumerable.Range(0, 1_000).Select(i => $"SELECT id FROM orders WHERE status = 'open' AND id = {i};\n"));
        var docId = "opaque-" + Guid.NewGuid();
        using (PgCompletionRules.Use(rules)) _ = PgDocument.Get(text, docId);
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        WeakReference Ask()
        {
            using var scope = PgCompletionRules.Use(rules);
            var typed = text.Insert(7, "'");
            Assert.Null(PgDocument.At(typed, docId, 8));
            Assert.Null(PgDocument.At(typed, docId, 8));
            return new WeakReference(typed);
        }
        var asked = Ask();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.False(asked.IsAlive);
        PgDocument.Forget(docId);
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
        "sqlite" => new SqliteLanguageService(), "cockroach" => new CockroachDbLanguageService(), "clickhouse" => new ClickHouseLanguageService(),
        "tidb" => new TiDbLanguageService(), "duckdb" or "duckdb-dont" => new DuckDbLanguageService(), "cassandra" => new CassandraLanguageService(),
        _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, "a new engine: add it here"),
    };

    static Dialect DialectOf(string engine) => engine switch
    {
        "pg" => Dialect.Pg, "mysql" or "tidb" => Dialect.MySql, "oracle" => Dialect.Oracle, "sqlite" => Dialect.Sqlite, "cockroach" => Dialect.CockroachDb,
        "clickhouse" => Dialect.ClickHouse, "duckdb" or "duckdb-dont" => Dialect.DuckDb, "cassandra" => Dialect.Cql,
        _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, "a new engine: add it here"),
    };

    /// <summary>A statement of the script up to its number, and the one typed in around the cursor. CQL: one table, no alias.</summary>
    static (string Line, string Start, string Behind) Lines(string engine) => engine == "cassandra"
        ? ("SELECT id, status, full_name, customer_id FROM orders WHERE customer_id = 8a3c2f10-5f0e-11ee-8c99-0242ac120002 AND order_date = '2026-01-01' AND total > ", "SELECT ", " FROM orders")
        : ("SELECT o.id, o.status, c.full_name FROM orders o JOIN customers c ON c.customer_id = o.customer_id WHERE o.total > ", "SELECT o.", " FROM orders o");

    static SchemaSnapshot Orders(string engine)
    {
        string N(string s) => engine == "oracle" ? s.ToUpperInvariant() : s;
        var schema = engine switch { "pg" or "cockroach" => "public", "mysql" or "tidb" or "clickhouse" or "cassandra" => "shop", "oracle" => "APP", _ => "main" };
        return new SchemaSnapshot
        {
            ProfileId = "p", Database = "shop", Status = SnapshotStatus.Fresh, Fks = [],
            Objects = [new SnapObject { Id = 1, Schema = schema, Name = N("orders"), Kind = ObjectKind.Table,
                Columns = [new SnapColumn { Name = N("id"), Type = "integer" }, new SnapColumn { Name = N("status"), Type = "text" }] }],
        };
    }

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
    [InlineData("cassandra")]
    public void A_keystroke_in_a_1_mb_document_is_answered_within_the_budget(string engine)
    {
        var (line, start, rest) = Lines(engine);
        var sb = new StringBuilder();
        if (engine == "duckdb-dont") sb.Append("/* don't */\nSELECT 1").Append(Nbsp).Append("AS x;\n");
        for (var i = 0; sb.Length < 1_000_000; i++)
            sb.Append(line).Append(i).Append(" AND o.status = 'open';\n".Replace("o.", engine == "cassandra" ? "" : "o."));
        sb.Append(start);
        var offset = sb.Length;
        sb.Append(rest);
        var text = sb.ToString();
        var svc = Service(engine);
        var schema = new FakeSchema(Orders(engine), "shop");
        var docId = "keys-" + Guid.NewGuid();
        CompleteParams At(string t, int o) => new()
        {
            DocId = docId, Text = t, Offset = o, Dialect = DialectOf(engine), ProfileId = "p", Database = "shop", Schema = engine == "oracle" ? "APP" : null,
        };
        var whole = Work.OfProcess(() => svc.Complete(At(text, offset), schema, CancellationToken.None)); // the document's first read (cold: not this target)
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
        // The work too: the time depends on the process's garbage collector, which is not the product's here (Querithm.Tests.csproj).
        var key = Enumerable.Range(0, 4).Max(k =>
        {
            text = k % 2 == 0 ? text.Insert(offset, "i") : text.Remove(offset, 1);
            var at = At(text, offset + (k % 2 == 0 ? 1 : 0));
            return Work.OfProcess(() => svc.Complete(at, schema, CancellationToken.None));
        });
        output.WriteLine($"{engine}: median {times[times.Count / 2]:F1} ms, p95 {p95:F1} ms; a key allocates {key >> 10} KiB, reading the document {whole >> 10} KiB");
        Assert.True(key < whole / 20, $"{engine}: a keystroke allocates {key >> 10} KiB, reading the whole document {whole >> 10} KiB"); // 1/64 to 1/251 on 2026-12-25
        // The median, as in OpenItemsMeasurementTests: the p95 of 12 is the slowest one, which one stall of a shared CI runner makes.
        var time = Work.Strict ? p95 : times[times.Count / 2];
        Assert.True(time <= 150, $"{engine}: a keystroke in a 1 MB document took p95 {p95:F1} ms (median {times[times.Count / 2]:F1} ms)");
    }

    /// <summary>
    /// §14 #5g: keystrokes in a 2 MB script, near its start, in its middle and at its end: a letter, a quote that opens a
    /// string (every later string of the script turns inside out), a ';' and Enter, each taken back by the next one. Before
    /// the blocks (2026-12-16, Release, dev machine) a letter at the start took p95 166–279 ms and the quote 507–2,257 ms.
    /// </summary>
    [Theory]
    [InlineData("pg")]
    [InlineData("cockroach")]
    [InlineData("mysql")]
    [InlineData("tidb")]
    [InlineData("oracle")]
    [InlineData("sqlite")]
    [InlineData("duckdb")]
    [InlineData("clickhouse")]
    [InlineData("cassandra")]
    public void A_keystroke_anywhere_in_a_2_mb_document_is_answered_within_the_budget(string engine)
    {
        var (line, start, rest) = Lines(engine);
        var typedIn = start + rest + ";\n";
        var sb = new StringBuilder(2_100_000);
        var cursors = new List<int>();
        void Cursor()
        {
            cursors.Add(sb.Length + start.Length);
            sb.Append(typedIn);
        }
        Cursor();
        for (var i = 0; sb.Length < 2_000_000; i++)
        {
            if (cursors.Count == 1 && sb.Length >= 1_000_000) Cursor();
            sb.Append(line).Append(i).Append(" AND o.status = 'open';\n".Replace("o.", engine == "cassandra" ? "" : "o."));
        }
        Cursor();
        var text = sb.ToString();
        var svc = Service(engine);
        var schema = new FakeSchema(Orders(engine), "shop");
        var docId = "keys-2mb-" + Guid.NewGuid();
        CompletionItem[] Ask(string t, int o) => svc.Complete(new CompleteParams
        {
            DocId = docId, Text = t, Offset = o, Dialect = DialectOf(engine), ProfileId = "p", Database = "shop", Schema = engine == "oracle" ? "APP" : null,
        }, schema, CancellationToken.None);
        Ask(text, cursors[0]); // the document's first read (cold: not this target)
        var times = new List<double>();
        foreach (var cursor in cursors)
            foreach (var typed in new[] { "i", "'", ";", "\n" })
                for (var k = 0; k < 2; k++)
                {
                    var edited = text.Insert(cursor, typed);
                    var back = new string(text.AsSpan()); // the webview sends a new text each time
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    var sw = Stopwatch.StartNew();
                    var items = Ask(edited, cursor + typed.Length);
                    times.Add(sw.Elapsed.TotalMilliseconds);
                    if (typed == "'") Assert.Empty(items);
                    if (typed is "i" or "\n") Assert.Contains(items, i => i.Label.Equals("id", StringComparison.OrdinalIgnoreCase));
                    sw.Restart();
                    items = Ask(back, cursor);
                    times.Add(sw.Elapsed.TotalMilliseconds);
                    Assert.Contains(items, i => i.Label.Equals("id", StringComparison.OrdinalIgnoreCase));
                }
        // The work too, as in the test above. The first key after a jump is left out: CQL is read as far as the cursor stands.
        var most = (Bytes: 0L, Key: "");
        foreach (var cursor in cursors)
        {
            Ask(new string(text.AsSpan()), cursor);
            foreach (var typed in new[] { "i", "'", ";", "\n" })
                foreach (var (now, at, what) in new[] { (text.Insert(cursor, typed), cursor + typed.Length, "typing"), (new string(text.AsSpan()), cursor, "taking back") })
                {
                    var bytes = Work.OfProcess(() => Ask(now, at));
                    if (bytes > most.Bytes) most = (bytes, $"{what} {(typed == "\n" ? "Enter" : typed)} at {cursor}");
                }
        }
        svc.Forget(docId);
        docId = "keys-2mb-" + Guid.NewGuid();
        var whole = Work.OfProcess(() => Ask(new string(text.AsSpan()), cursors[^1]));
        svc.Forget(docId);
        times.Sort();
        var p95 = times[(int)Math.Ceiling(times.Count * 0.95) - 1];
        output.WriteLine($"{engine}: median {times[times.Count / 2]:F1} ms, p95 {p95:F1} ms, max {times[^1]:F1} ms ({times.Count} keystrokes); {most.Key} allocates {most.Bytes >> 10} KiB, reading the document {whole >> 10} KiB");
        Assert.True(most.Bytes < whole / 20, $"{engine}: {most.Key} allocates {most.Bytes >> 10} KiB, reading the whole document {whole >> 10} KiB");
        Assert.True(p95 <= 150, $"{engine}: a keystroke in a 2 MB document took p95 {p95:F1} ms (median {times[times.Count / 2]:F1} ms)");
    }
}
