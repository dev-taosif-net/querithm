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
