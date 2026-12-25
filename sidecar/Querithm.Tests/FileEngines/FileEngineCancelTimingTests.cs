using Apache.Arrow;
using Querithm.Contract;

namespace Querithm.Tests.FileEngines;

/// <summary>
/// How long Cancel takes on the file engines. Alone (the "timing" collection): their statements run on the thread pool, and beside
/// other test classes that keep it busy the wait for a free thread was measured, not Cancel (CI, 2026-12-25: 585 ms of 500; alone 0 to 2 ms).
/// </summary>
[Collection("timing")]
public sealed class FileEngineCancelTimingTests
{
    [Fact]
    public async Task Sqlite_cancel_interrupts_a_long_query_and_the_connection_is_reused()
    {
        await using var h = new SqliteHost();
        var (_, sid) = await h.OpenMemoryAsync();
        var r = await h.Rpc.QueryExecute(new QueryExecuteParams { SessionId = sid, Sql = "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n) SELECT count(*) FROM n" });
        await Task.Delay(200);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await h.Rpc.QueryCancel(new ExecutionRef { ExecutionId = r.ExecutionId! });
        var done = await h.Notifier.WaitDone(r.ExecutionId!);
        Assert.Equal(ExecState.Cancelled, done.State);
        Assert.True(sw.ElapsedMilliseconds < TestTime.Budget(500), $"cancel took {sw.ElapsedMilliseconds} ms");
        var (again, b, _) = await h.RunAsync(sid, "SELECT 41 + 1 AS x");
        Assert.Null(again.Error);
        Assert.Equal((1, "42"), (b.Single().Length, ((StringArray)b.Single().Column("x")).GetString(0)));
    }

    [Fact]
    public async Task Duckdb_cancel_interrupts_a_long_query_and_the_connection_is_reused()
    {
        await using var h = new DuckDbHost();
        var (_, sid) = await h.OpenMemoryAsync();
        var r = await h.Rpc.QueryExecute(new QueryExecuteParams { SessionId = sid, Sql = "SELECT count(*) FROM range(100000000000) a" });
        await Task.Delay(300);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await h.Rpc.QueryCancel(new ExecutionRef { ExecutionId = r.ExecutionId! });
        var done = await h.Notifier.WaitDone(r.ExecutionId!);
        Assert.Equal(ExecState.Cancelled, done.State);
        Assert.True(sw.ElapsedMilliseconds < TestTime.Budget(1000), $"cancel took {sw.ElapsedMilliseconds} ms");
        var (again, b, _) = await h.RunAsync(sid, "SELECT 41 + 1 AS x");
        Assert.Null(again.Error);
        Assert.Equal((1, 42), (b.Single().Length, ((Int32Array)b.Single().Column("x")).GetValue(0)));
    }
}
