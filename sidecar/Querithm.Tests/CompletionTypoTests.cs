using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core.Metadata;

namespace Querithm.Tests;

/// <summary>Names one typo away in tier 2's answer (completion Phase 2 slice 2); tier 1's twin: typo.test.ts.</summary>
public class CompletionTypoTests
{
    [Theory]
    [InlineData("custmers"), InlineData("cuustomers"), InlineData("custimers"), InlineData("cutsomers"), InlineData("custmer"), InlineData("ustomers"), InlineData("ucstomers"), InlineData("CUSTMERS"), InlineData("custq")]
    public void One_letter_left_out_added_wrong_or_swapped(string word) => Assert.True(CompletionTypo.Matches(word, "Customers"));

    [Theory]
    [InlineData("customers"), InlineData("custom"), InlineData("cstmers"), InlineData("orders"), InlineData("cus"), InlineData("customersss")]
    public void Not_the_name_itself_two_typos_or_a_short_word(string word) => Assert.False(CompletionTypo.Matches(word, "Customers"));

    static string[] Filter(string word, params string[] labels) => [.. CompletionFilter.Apply(
        [.. labels.Select(l => new CompletionItem { Label = l, Kind = CompletionKind.Table }), new CompletionItem { Label = "SELECT …", Kind = CompletionKind.Snippet }],
        "SELECT * FROM " + word, 14 + word.Length, CancellationToken.None).Where(i => i.Kind != CompletionKind.Snippet).Select(i => i.Label)];

    [Fact]
    public void The_filter_sends_them_only_when_no_name_matches_the_word()
    {
        Assert.Equal(["customers", "sales.customers", "[customers]"], Filter("custmers", "customers", "sales.customers", "orders", "[customers]"));
        Assert.Equal(["custmers_old"], Filter("custmers", "customers", "custmers_old"));
        Assert.Empty(Filter("cux", "customers"));
        Assert.Empty(Filter("qqqqqqq", "customers"));
    }

    [Theory]
    [InlineData("cust", "CAST", false), InlineData("slect", "SELECT", false), InlineData("coalsce", "coalesce", false), InlineData("coalecse", "coalesce", true), InlineData("SELCET", "SELECT", true)]
    public void A_keyword_or_a_function_only_whole_and_from_six_letters(string word, string label, bool listed)
    {
        foreach (var kind in (CompletionKind[])[CompletionKind.Keyword, CompletionKind.Func])
            Assert.Equal(listed ? [label] : [], CompletionFilter.Apply([new CompletionItem { Label = label, Kind = kind }], "SELECT " + word, 7 + word.Length, CancellationToken.None).Select(i => i.Label));
    }

    [Fact]
    public void A_cancelled_request_stops_in_the_second_pass_too()
    {
        using var cts = new CancellationTokenSource();
        var items = Enumerable.Range(0, 5000).Select(i => new CompletionItem { Label = "table" + i, Kind = CompletionKind.Table }).ToArray();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => CompletionFilter.Apply(items, "SELECT * FROM tbale", 19, cts.Token));
    }

    [Fact]
    public void A_large_schemas_sorted_names_give_them_too()
    {
        var names = new CompletionNames<string>([.. Enumerable.Range(0, 3000).Select(i => "dbo.archive_" + i), "dbo.customers", "sales.[customers]", "dbo.orders"], _ => "1", s => s, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(["dbo.customers", "sales.[customers]"], names.Best("custmers", 500, _ => true, CancellationToken.None));
        Assert.Equal(["sales.[customers]"], names.Best("custmers", 500, s => !s.StartsWith("dbo", StringComparison.Ordinal), CancellationToken.None));
        Assert.Equal(["dbo.orders"], names.Best("orders", 500, _ => true, CancellationToken.None));
        Assert.Equal(2, names.Best("archvie", 2, _ => true, CancellationToken.None).Count);
        Assert.Empty(names.Best("cux", 500, _ => true, CancellationToken.None));
    }
}
