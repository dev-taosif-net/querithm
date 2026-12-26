using Querithm.Core.Execution;

namespace Querithm.Tests;

/// <summary>The name each column of a result gets, where the server gives one name to several.</summary>
public sealed class ColumnNamesTests
{
    /// <summary>Cassandra's client accepts 32,768 columns, and nothing stops equal names: the search for a free one began at 1 for each.</summary>
    [Fact]
    public void Each_of_32768_columns_of_one_name_gets_a_name_of_its_own_in_one_step()
    {
        var names = new ResultSetEncoder.UniqueNames();
        var given = Enumerable.Range(0, 32_768).Select(_ => names.Take("v")).ToList();
        Assert.Equal(["v", "v_1", "v_2"], given.Take(3));
        Assert.Equal("v_32767", given[^1]);
        Assert.Equal(32_768, given.Distinct(StringComparer.Ordinal).Count());
        Assert.InRange(names.Tried, 32_768, 2 * 32_768);
    }

    [Fact]
    public void A_name_that_another_column_has_already_is_passed_over()
    {
        var names = new ResultSetEncoder.UniqueNames();
        Assert.Equal(["a_1", "a", "a_2", "a_1_1", "A", "a_3"], new[] { "a_1", "a", "a", "a_1", "A", "a" }.Select(names.Take));
    }
}
