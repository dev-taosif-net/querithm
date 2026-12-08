using System.Diagnostics;
using System.Text;
using Querithm.Intelligence.TSql;
using Querithm.Intelligence.TSql.Completion;

namespace Querithm.Tests;

/// <summary>
/// Completion audit M7: splitting a script into GO batches scanned from the first token for every batch, quadratic in
/// the number of GOs, and it runs on every classify and diagnostics. The scan now resumes where the last batch stopped
/// (TSqlParsing.SplitBatches); completion's own segmenter (DocModel) is linear too. Four times the GOs must cost under
/// 10 times the time (linear: about 4; quadratic: about 16). Sub-millisecond runs of 2,000 GOs against 16,000 read 22.7x
/// on a busy machine with the linear scan (cache misses on the larger token list), so the sizes are closer and the
/// fastest of 11 runs counts. Wall-clock: in the timing collection.
/// </summary>
[Collection("timing")]
public class GoBatchScaleTests
{
    static string Script(int batches)
    {
        var sb = new StringBuilder(batches * 24);
        for (var i = 0; i < batches; i++) sb.Append("SELECT ").Append(i).Append(" AS c\nGO\n");
        return sb.ToString();
    }

    /// <summary>The fastest of a few runs: the least disturbed by other work on the machine.</summary>
    static double Ms(Action work)
    {
        work(); // warm-up (JIT)
        var best = double.MaxValue;
        for (var i = 0; i < 11; i++)
        {
            var sw = Stopwatch.StartNew();
            work();
            best = Math.Min(best, sw.Elapsed.TotalMilliseconds);
        }
        return best;
    }

    [Fact]
    public void Splitting_on_go_grows_linearly_with_the_number_of_batches()
    {
        var small = Script(4_000);
        var large = Script(16_000);
        var smallTokens = TSqlParsing.Lex(TSqlParsing.NewParser(), small, out _)!;
        var largeTokens = TSqlParsing.Lex(TSqlParsing.NewParser(), large, out _)!;
        Assert.Equal(4_000, TSqlParsing.SplitBatches(small, smallTokens).Length);
        Assert.Equal(16_000, TSqlParsing.SplitBatches(large, largeTokens).Length);

        var a = Ms(() => TSqlParsing.SplitBatches(small, smallTokens));
        var b = Ms(() => TSqlParsing.SplitBatches(large, largeTokens));
        Assert.True(b < 10 * Math.Max(a, 0.05), $"4,000 GOs {a:F2} ms, 16,000 GOs {b:F2} ms ({b / Math.Max(a, 0.05):F1}x)");
    }

    [Fact]
    public void Completions_document_model_grows_linearly_with_the_number_of_batches()
    {
        var small = Script(4_000);
        var large = Script(16_000);
        Assert.InRange(DocModel.Build(small).Batches.Count, 4_000, 4_001); // the empty text after the last GO may be one

        var a = Ms(() => DocModel.Build(small));
        var b = Ms(() => DocModel.Build(large));
        Assert.True(b < 10 * Math.Max(a, 0.05), $"4,000 GOs {a:F2} ms, 16,000 GOs {b:F2} ms ({b / Math.Max(a, 0.05):F1}x)");
    }
}
