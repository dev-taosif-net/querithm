using System.Diagnostics;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.Cassandra;

namespace Querithm.Tests;

/// <summary>Phase D8: what reading CQL costs on a long script, and on one written to be slow. Alone, as every wall-clock test.</summary>
[Collection("timing")]
public class CqlTimingTests(Xunit.Abstractions.ITestOutputHelper output)
{
    /// <summary>Medians of ten on a script of 20,000 statements (about 1.3 MB); the strict run asserts them.</summary>
    [Fact]
    [Trait("Category", "Measure")]
    public void A_long_script_is_classified_and_completed()
    {
        var script = string.Concat(Enumerable.Range(0, 20_000).Select(i => $"INSERT INTO shop.orders (customer_id, status) VALUES ({i}, 'open');\n"));
        var service = new CassandraLanguageService();
        var schema = new FakeSchema(CqlCompletionTests.Shop(), "shop");
        var text = script + "SELECT * FROM shop.orders WHERE ";
        var p = new CompleteParams { DocId = "d", ProfileId = "p1", Database = "shop", Text = text, Offset = text.Length };
        Assert.Equal(20_000, service.Classify(script).Batches.Length);
        Assert.Contains(service.Complete(p, schema, default), i => i.Label == "status");
        Measure("classify", 500, () => service.Classify(script));
        Measure("redact", 500, () => service.RedactSecrets(script + "-- password"));
        Measure("complete at the end", 500, () => service.Complete(p, schema, default));
    }

    /// <summary>
    /// #5.cassandra in process: 60 places over a 10,000-line script on 600 tables of 15 columns, the cursor each time in a
    /// statement being typed there and the text a new one, as the webview sends it. The bench asks the same through the
    /// host with a real snapshot.
    /// </summary>
    [Fact]
    [Trait("Category", "Measure")]
    public void A_10_000_line_script_on_600_tables_is_completed_within_the_target()
    {
        var snapshot = new SchemaSnapshot
        {
            ProfileId = "p1", Database = "shop", Status = SnapshotStatus.Fresh, Fks = [], ServerVersion = "5.0.9",
            Objects = [.. Enumerable.Range(0, 600).Select(t => new SnapObject
            {
                Id = t + 1, Schema = "shop", Name = $"qb_t{t + 1}", Kind = ObjectKind.Table,
                Columns = [.. Enumerable.Range(0, 15).Select(c => new SnapColumn { Name = c == 0 ? "id" : $"c{c}", Type = c % 3 == 0 ? "int" : "text", Ordinal = c + 1, Pk = c == 0, KeyRole = c == 0 ? KeyRole.Partition : null, KeyPosition = c == 0 ? 1 : null })],
            })],
        };
        var lines = Enumerable.Range(0, 10_000).Select(i => i % 3 == 0 ? $"SELECT id, c1, c2 FROM qb_t{i % 600 + 1} WHERE id = {i};\n" : i % 3 == 1 ? $"UPDATE qb_t{i % 600 + 1} SET c1 = 'a line of text', c2 = 'x' WHERE id = {i};\n" : $"INSERT INTO qb_t{i % 600 + 1} (id, c1, c2) VALUES ({i}, 'it''s one', 'more');\n").ToArray();
        var (service, schema, times) = (new CassandraLanguageService(), new FakeSchema(snapshot, "shop"), new List<double>());
        for (var i = 0; i < 60; i++)
        {
            var line = i * 9_999 / 59;
            var head = string.Concat(lines.Take(line)) + (i % 2 == 0 ? $"SELECT * FROM qb_t{i + 1} WHERE " : "SELECT * FROM ");
            var text = head + "\n" + string.Concat(lines.Skip(line));
            var watch = Stopwatch.StartNew();
            var items = service.Complete(new CompleteParams { DocId = "5.cassandra", ProfileId = "p1", Database = "shop", Text = text, Offset = head.Length }, schema, default);
            if (i >= 5) times.Add(watch.Elapsed.TotalMilliseconds);
            Assert.Contains(items, x => x.Label == (i % 2 == 0 ? "c14" : "qb_t600"));
        }
        times.Sort();
        var p95 = times[(int)Math.Ceiling(times.Count * 0.95) - 1];
        output.WriteLine($"10,000 lines ({lines.Sum(l => l.Length) / 1024} KB), 600 tables: median {times[times.Count / 2]:F1} ms, p95 {p95:F1} ms, max {times[^1]:F1} ms");
        if (Work.Strict) Assert.True(p95 < TestTime.Budget(150), $"p95 {p95:F1} ms");
        service.Forget("5.cassandra");
    }

    /// <summary>
    /// #44 where it does the most: the name of a table the script makes is typed at its end, and a <c>USE</c> before that. What
    /// the script makes and uses counts for every statement, so none of the kept answers holds for the next letter.
    /// </summary>
    [Fact]
    [Trait("Category", "Measure")]
    public void The_name_of_a_table_a_long_script_makes_is_typed_within_the_target()
    {
        var (snapshot, _) = LiveCheckTests.SchemaOf("cassandra");
        var queries = File.ReadAllText(Path.Combine(BenchSchema.Folder, "queries", "cassandra.sql")).ReplaceLineEndings("\n").TrimEnd() + "\n";
        var script = string.Concat(Enumerable.Repeat(queries, 12_000 / queries.Count(c => c == '\n') + 1));
        var (service, schema, times) = (new CassandraLanguageService(), new FakeSchema(snapshot, snapshot.Database), new List<double>());
        foreach (var typed in new[] { "CREATE TABLE a_new_table_of_mine", "USE another_keyspace_of_mine" })
            for (var n = typed.IndexOf(' ') + 1; n <= typed.Length; n++)
            {
                var text = script + typed[..n];
                var watch = Stopwatch.StartNew();
                var r = service.Check(new CheckParams { DocId = "44.name", Text = text, Dialect = Dialect.Cql, ProfileId = "p1", Database = snapshot.Database, Offset = text.Length, From = text.Length - 2_000, To = text.Length }, schema, CancellationToken.None);
                times.Add(watch.Elapsed.TotalMilliseconds);
                Assert.True(r.Ready);
            }
        times.RemoveAt(0); // the first reads the whole script
        times.Sort();
        var p95 = times[(int)Math.Ceiling(times.Count * 0.95) - 1];
        output.WriteLine($"a name typed below {script.Length / 1024} KB: median {times[times.Count / 2]:F1} ms, p95 {p95:F1} ms, max {times[^1]:F1} ms");
        if (Work.Strict) Assert.True(p95 < TestTime.Budget(150), $"p95 {p95:F1} ms");
        service.Forget("44.name");
    }

    void Measure(string what, double budget, Action action)
    {
        var ms = new List<double>();
        for (var i = 0; i < 10; i++)
        {
            var watch = Stopwatch.StartNew();
            action();
            ms.Add(watch.Elapsed.TotalMilliseconds);
        }
        ms.Sort();
        output.WriteLine($"{what}: median {ms[4]:F1} ms, max {ms[^1]:F1} ms");
        if (Work.Strict) Assert.True(ms[4] < TestTime.Budget(budget), $"{what}: median {ms[4]:F1} ms");
    }

    /// <summary>The classifier reads each part of a hostile script once: no nesting, repetition or length makes it run on.</summary>
    [Fact]
    public void A_hostile_script_is_read_in_bounded_time()
    {
        string[] scripts =
        [
            string.Concat(Enumerable.Repeat("/* ", 200_000)), new string('(', 500_000), string.Concat(Enumerable.Repeat("BEGIN BATCH ", 50_000)), new string('\'', 500_001),
            string.Concat(Enumerable.Repeat("$$ ", 200_001)), "DELETE FROM t WHERE " + string.Concat(Enumerable.Repeat("a = 1 AND ", 60_000)), new string('#', 500_000), new string('1', 500_000),
            string.Concat(Enumerable.Repeat("1h", 250_000)), string.Concat(Enumerable.Repeat("DELETE ", 60_000)), "SELECT " + new string('-', 500_000), string.Concat(Enumerable.Repeat("LOGIN a b\n", 100_000)),
            // One line of many short statements: the work per statement must not grow with what stands before it.
            string.Concat(Enumerable.Repeat("x;", 500_000)), string.Concat(Enumerable.Repeat("DROP;", 100_000)), string.Concat(Enumerable.Repeat("SELECT 1;", 100_000)), string.Concat(Enumerable.Repeat("DELETE FROM t WHERE a IN (1);", 30_000)),
            string.Concat(Enumerable.Repeat("LOGIN a b;", 60_000)), string.Concat(Enumerable.Repeat("CREATE ROLE a WITH PASSWORD = b AND PASSWORD = c ", 20_000)), "{" + string.Concat(Enumerable.Repeat("'token':1x", 60_000)) + "(", string.Concat(Enumerable.Repeat("\nLOGIN", 60_000)), "LOGIN " + string.Concat(Enumerable.Repeat("a ", 200_000)),
            "BEGIN BATCH " + string.Concat(Enumerable.Repeat("DELETE FROM t WHERE a = 1 ", 30_000)), string.Concat(Enumerable.Repeat("{:", 200_000)), "CREATE MATERIALIZED VIEW v AS " + string.Concat(Enumerable.Repeat("SELECT CREATE VIEW ", 40_000)),
        ];
        var service = new CassandraLanguageService();
        foreach (var s in scripts)
        {
            Bounded("classify", s, () => service.Classify(s));
            Bounded("redact", s, () => service.RedactSecrets(s + " password token"));
            Bounded("effect", s, () => service.ReadEffect(s, new BatchEffect(inTransaction: false)));
            Bounded("markers", s, () => CqlMarkers.Find(s));
            Bounded("complete", s, () => CqlCompletion.Items(new CompleteParams { DocId = "d", Text = s, Offset = s.Length }, new FakeSchema(null), default));
            Bounded("check", s, () => CqlChecks.Run(new CheckParams { DocId = "d", ProfileId = "p1", Database = "shop", Text = s, Dialect = Dialect.Cql, Offset = s.Length }, CqlCheckTests.Source(), default));
            Bounded("check after an edit", s, () => CqlChecks.Run(new CheckParams { DocId = "d", ProfileId = "p1", Database = "shop", Text = "x " + s, Dialect = Dialect.Cql, Offset = 1 }, CqlCheckTests.Source(), default));
            CqlOutline.Forget("d");
            Bounded("signature", s, () => CqlCompletion.Call(new SignatureParams { DocId = "d", Text = s, Offset = s.Length }, new FakeSchema(null), default));
        }
    }

    /// <summary>Five seconds would mean a path that grows with the square of the text, not a slow machine.</summary>
    void Bounded(string what, string script, Action action)
    {
        var watch = Stopwatch.StartNew();
        action();
        var name = script[..Math.Min(24, script.Length)].ReplaceLineEndings(" ");
        if (watch.Elapsed > TimeSpan.FromMilliseconds(300)) output.WriteLine($"{what} of {name} … ({script.Length:N0}): {watch.ElapsedMilliseconds} ms");
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"{what} of {name} … ({script.Length:N0} characters): {watch.Elapsed}");
    }
}
