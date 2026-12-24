using System.Diagnostics;
using Querithm.Contract.Providers;
using Querithm.Intelligence.TSql;
using Xunit.Abstractions;

namespace Querithm.Tests;

/// <summary>
/// OPEN-ITEMS 2026-12-08: find usages / rename on a long JOIN or UNION chain built nested enumerators (a step per level for
/// every table: 50,000 JOINs took 16 s in Release) and looked each qualifier up by a walk over every table, and the walk could
/// not be stopped. The tables are now collected into one list and looked up by name, and the request's token stops the walk.
/// </summary>
public class TSqlReferenceScaleTests(ITestOutputHelper output)
{
    static readonly RefContext Ctx = new() { DefaultSchema = "dbo", Columns = (_, _) => ["a"], SchemasOf = _ => ["dbo"] };

    static string Joins(int n, bool resolveFirst = false) =>
        (resolveFirst ? "SELECT t0.a FROM t t0" : "SELECT t0.a FROM dbo.t t0") + string.Concat(Enumerable.Range(1, n).Select(i => $" JOIN dbo.t t{i} ON t{i - 1}.a = t{i}.a"));

    static string Unions(int n) => string.Join(" UNION ALL ", Enumerable.Range(0, n).Select(i => $"SELECT a FROM dbo.t"));

    [Fact]
    public void Find_usages_over_50000_joins_reads_every_qualified_column_in_time()
    {
        var finder = new TSqlReferenceFinder();
        var target = new RefTarget(RefKind.Column, "dbo", "t", "a");
        double Time(string sql, int hits)
        {
            var sw = Stopwatch.StartNew();
            var scan = finder.Find(sql, target, Ctx);
            sw.Stop();
            Assert.Equal(hits, scan.Hits.Count);
            Assert.All(scan.Hits, h => Assert.Equal(RefConfidence.Exact, h.Confidence));
            return sw.Elapsed.TotalMilliseconds;
        }
        string tenth = Joins(5_000), sql = Joins(50_000);
        Time(Joins(100), 201); // warm-up (JIT)
        // Not a number of seconds: beside other work on the machine the same scan took 3 s, 30 s and 72 s. Ten times the text takes
        // about ten times as long, and up to a hundred times when each JOIN looks through those before it. The short scans before
        // and after a long one meet the same load; one round of three that fits is enough.
        var rounds = new List<string>();
        var fits = false;
        for (var round = 0; round < 3 && !fits; round++)
        {
            double before = Time(tenth, 10_001), large = Time(sql, 100_001), after = Time(tenth, 10_001);
            fits = large <= 25 * Math.Max(before, after);
            rounds.Add($"5,000 JOINs {before:F0} and {after:F0} ms, 50,000 ({sql.Length / 1024} KB) {large:F0} ms");
        }
        output.WriteLine(string.Join("; ", rounds));
        Assert.True(fits, string.Join("; ", rounds));
    }

    [Fact]
    public void A_union_chain_s_output_columns_are_read_in_one_pass()
    {
        var sql = "CREATE VIEW dbo.v AS " + Unions(20_000);
        var finder = new TSqlReferenceFinder();
        var hits = finder.Find(sql, new RefTarget(RefKind.Column, "dbo", "t", "a"), Ctx).Hits;
        Assert.Equal(20_000, hits.Count);
        var sw = Stopwatch.StartNew();
        var bare = finder.UnaliasedSelectItems(sql, hits.Select(h => h.Offset).ToHashSet());
        sw.Stop();
        output.WriteLine($"unaliased select items, 20,000 UNION ALL branches: {sw.Elapsed.TotalMilliseconds:F0} ms");
        Assert.Equal(20_000, bare.Count);
    }

    [Fact]
    public void The_request_s_token_stops_the_walk()
    {
        var sql = Joins(50_000, resolveFirst: true);
        using var cts = new CancellationTokenSource();
        // Cancel inside the walk, when it resolves the first table. A thread-pool
        // timer can fire after the entire walk on a busy runner.
        var ctx = new RefContext
        {
            DefaultSchema = "dbo", Columns = Ctx.Columns, Cancel = cts.Token,
            SchemasOf = name => { cts.Cancel(); return Ctx.SchemasOf(name); },
        };
        Assert.ThrowsAny<OperationCanceledException>(() => new TSqlReferenceFinder().Find(sql, new RefTarget(RefKind.Column, "dbo", "t", "a"), ctx));
    }
}
