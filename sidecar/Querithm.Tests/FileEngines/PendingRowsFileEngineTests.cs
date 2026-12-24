using Apache.Arrow;
using Querithm.Contract;

namespace Querithm.Tests.FileEngines;

/// <summary>
/// §7: a result set that fails part-way keeps the rows read before the error (see <see cref="PendingRowsTests"/>), with the
/// real drivers of the file engines.
/// </summary>
public sealed class PendingRowsFileEngineTests
{
    /// <summary>The first column as numbers. SQLite's computed columns have no declared type, so they travel as text.</summary>
    static long[] Numbers(IEnumerable<RecordBatch> batches) =>
        [.. batches.SelectMany(b => Enumerable.Range(0, b.Length).Select(i => b.Column(0) switch
        {
            StringArray text => long.Parse(text.GetString(i), System.Globalization.CultureInfo.InvariantCulture),
            var numbers => ((Int64Array)numbers).GetValue(i)!.Value,
        }))];

    [Theory]
    [InlineData(6)]
    [InlineData(10_008)]
    public async Task Sqlite_keeps_the_rows_before_the_error(int bad)
    {
        await using var h = new SqliteHost();
        var (_, sid) = await h.OpenMemoryAsync();
        // SQLite computes a row when it is asked for, and abs() of the smallest integer is its documented "integer overflow".
        var (done, batches, id) = await h.RunAsync(sid,
            $"WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 20000) SELECT i, CASE WHEN i = {bad} THEN abs(-9223372036854775807 - 1) END AS v FROM n");

        Assert.Equal(ExecState.Failed, done.State);
        Assert.Contains("integer overflow", done.Error!.Message);
        Assert.Single(h.Messages(id), m => m.Contains("integer overflow", StringComparison.Ordinal));
        Assert.Equal(Enumerable.Range(1, bad - 1).Select(i => (long)i), Numbers(batches));

        var (again, rows, _) = await h.RunAsync(sid, "SELECT 1 AS ok");
        Assert.Null(again.Error);
        Assert.Equal([1], Numbers(rows));
    }

    [Fact]
    public async Task DuckDb_fails_before_the_first_row_so_there_is_none_to_keep()
    {
        // DuckDB.NET runs a statement to its end before the first row can be read, so the error comes in place of the result.
        await using var h = new DuckDbHost();
        var (_, sid) = await h.OpenMemoryAsync();
        var (done, batches, id) = await h.RunAsync(sid, "SELECT i, CASE WHEN i = 15000 THEN error('stop here') END AS v FROM range(1, 20001) t(i)");

        Assert.Equal(ExecState.Failed, done.State);
        Assert.Contains("stop here", done.Error!.Message);
        Assert.Single(h.Messages(id), m => m.Contains("stop here", StringComparison.Ordinal));
        Assert.Empty(batches);
        Assert.Equal(0, done.ResultSetCount);

        var (again, rows, _) = await h.RunAsync(sid, "SELECT 1::BIGINT AS ok");
        Assert.Null(again.Error);
        Assert.Equal([1], Numbers(rows));
    }
}
