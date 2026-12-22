namespace Querithm.Tests;

/// <summary><see cref="Work.Least"/> leaves out what one call pays for all of them, and nothing every call does.</summary>
public class WorkTests
{
    static byte[]? _kept; // a field, so the allocation is not optimized away

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void The_least_leaves_out_a_table_one_call_grows(int grows)
    {
        var call = 0;
        var least = Work.Least(() => _kept = new byte[++call == grows ? 5 * 1024 * 1024 : 1_000]);
        Assert.Equal(3, call);
        Assert.InRange(least, 1_000, 100_000);
    }

    [Fact]
    public void The_least_keeps_what_every_call_allocates() =>
        Assert.True(Work.Least(() => _kept = new byte[5 * 1024 * 1024]) >= 5 * 1024 * 1024);
}
