using System.Diagnostics;
using System.Text;
using Querithm.Contract;
using Querithm.Intelligence.Checks;
using Xunit.Abstractions;

namespace Querithm.Tests;

/// <summary>
/// §14 #44: one lang.check request in process, after each of 20 keystrokes at the start, in the middle and at the end of a
/// script (the same document), the completion benchmark's queries over its 78-table schema repeated to 12,000
/// lines and to 1 MB. The times are written out, and asserted with QUERITHM_PERF_STRICT=1; the suite asserts the work a
/// keystroke does beside the first request's (<see cref="Work"/>).
/// </summary>
[Collection("timing")]
public sealed class LiveCheckTimingTests(ITestOutputHelper output)
{
    public static TheoryData<string, int, int> Scripts()
    {
        var data = new TheoryData<string, int, int>();
        foreach (var engine in LiveCheckTests.Services.Keys)
        {
            data.Add(engine, 12_000, 0);
            data.Add(engine, 0, 1_000_000);
        }
        return data;
    }

    [Theory]
    [Trait("Category", "Measure")]
    [MemberData(nameof(Scripts))]
    public void A_check_after_a_keystroke_reads_one_statement_again(string engine, int lines, int chars)
    {
        var queries = File.ReadAllText(Path.Combine(BenchSchema.Folder, "queries", engine + ".sql")).ReplaceLineEndings("\n").TrimEnd() + "\n";
        if (engine == "oracle") queries += "/\n"; // it ends in a PL/SQL block: without its / the next copy belongs to it, and the script is one unit (OPEN-ITEMS, §14 #5g)
        var sb = new StringBuilder();
        for (var n = 0; lines > 0 ? n < lines : sb.Length < chars; n += queries.Count(c => c == '\n')) sb.Append(queries);
        var text = sb.ToString();
        var (snapshot, login) = LiveCheckTests.SchemaOf(engine);
        var source = new FakeSchema(snapshot, snapshot.Database);
        var doc = "timing-" + Guid.NewGuid();
        CheckResult Check(string s, int at) => LiveCheckTests.Services[engine].Service.Check(new CheckParams
        {
            DocId = doc, Text = s, Dialect = LiveCheckTests.Services[engine].Dialect, ProfileId = snapshot.ProfileId, Database = snapshot.Database, Schema = login, Offset = at, From = Math.Max(0, at - 2_000), To = Math.Min(s.Length, at + 2_000),
        }, source, CancellationToken.None);
        var watch = Stopwatch.StartNew();
        Assert.True(Check(text, 0).Ready);
        var first = watch.Elapsed.TotalMilliseconds;
        int[] places = [text.IndexOf('\n') + 1, text.IndexOf('\n', text.Length / 2) + 1, text.Length];
        var times = new List<double>();
        var found = 0;
        foreach (var at in places)
            for (var i = 0; i < 24; i++)
            {
                // A word typed in a comment line, so that every text is another one and the script stays right.
                var typed = text[..at] + "-- " + new string('x', i + 1) + "\n" + text[at..];
                watch.Restart();
                var r = Check(typed, at + 4 + i);
                // The first ones read the text anew from the place before.
                if (i >= 4) times.Add(watch.Elapsed.TotalMilliseconds);
                found += r.Diagnostics.Length;
            }
        times.Sort();
        output.WriteLine($"{engine}, {text.Count(c => c == '\n'):N0} lines, {text.Length / 1024:N0} KB (checked {Math.Min(text.Length, CheckWindow.MaxChecked) / 1024} KB): first {first:F0} ms, then median {times[30]:F1} ms, p95 {times[57]:F1} ms");
        Assert.Equal(0, found);
        if (Work.Strict) Assert.True(times[57] < TestTime.Budget(150), $"p95 {times[57]:F1} ms");

        // Without what is kept of each statement, a keystroke did the work of the 200,000 characters around it.
        var middle = places[1];
        string Typed(int n) => text[..middle] + "-- " + new string('y', n) + "\n" + text[middle..];
        var all = Work.Bytes(() => { LiveCheckTests.Services[engine].Service.Forget(doc); Check(Typed(1), middle); });
        for (var i = 2; i < 6; i++) Check(Typed(i), middle);
        var one = Work.Bytes(() => Check(Typed(7), middle));
        output.WriteLine($"   work: the first request {all / 1024:N0} KB, a keystroke {one / 1024:N0} KB");
        // SQL Server's parses are kept by text for every document, so the first request beside it is none from nothing.
        Assert.True(one * (engine == "mssql" ? 1 : 3) < all, $"a keystroke allocates {one:N0} bytes, the whole check {all:N0}");
    }

    /// <summary>
    /// Review of 2026-12-16: a script opened against another database, on a schema of 20,000 tables with like names. 200 unknown
    /// tables took 14 to 21 s there, past the 3 s a request has, so every pause began again and none was answered.
    /// </summary>
    [Theory]
    [Trait("Category", "Measure")]
    [MemberData(nameof(LiveCheckRuleTests.EnginesAndCassandra), MemberType = typeof(LiveCheckRuleTests))]
    public void Many_unknown_tables_in_a_large_schema_are_all_answered(string engine)
    {
        string N(string n) => engine == "oracle" ? n.ToUpperInvariant() : n;
        var small = LiveCheckRuleTests.Schema(engine);
        var schema = small with
        {
            Objects = [.. Enumerable.Range(0, 20_000).Select(i => new SnapObject
            {
                Id = i + 1, Schema = small.Objects[0].Schema, Name = N($"customer_table_number_{i}"), Kind = ObjectKind.Table, Columns = [new SnapColumn { Name = N("id"), Type = "int", Ordinal = 1 }],
            })],
            Fks = [],
        };
        string Text(int n) => string.Concat(Enumerable.Range(0, n).Select(i => $"SELECT id FROM customer_table_nmber_{i}x;\n"));
        int Check(int n) => LiveCheckTests.Check(engine, Text(n), schema, loginSchema: engine == "oracle" ? "SHOP" : null).Diagnostics.Length;
        Check(1); // the schema's own indexes
        var watch = Stopwatch.StartNew();
        Assert.Equal(200, Check(200));
        var ms = watch.Elapsed.TotalMilliseconds;
        output.WriteLine($"{engine}: 200 unknown tables of like names among 20,000: {ms:F0} ms");
        if (Work.Strict) Assert.True(ms < TestTime.Budget(1_000), $"{ms:F0} ms");
    }
}
