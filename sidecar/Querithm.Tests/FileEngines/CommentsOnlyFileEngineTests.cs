using Querithm.Contract;

namespace Querithm.Tests.FileEngines;

/// <summary>
/// S0 of the two-row top bar plan: a comments-only text that reaches the sidecar anyway (another caller than the webview's
/// Run) runs no statement, ends Done without an error or a result set, and leaves the session ready for the next run.
/// </summary>
public class CommentsOnlyFileEngineTests
{
    [Fact]
    public async Task Sqlite_a_comments_only_run_ends_done_without_an_error_and_the_next_run_works()
    {
        await using var h = new SqliteHost();
        var (_, sid) = await h.OpenMemoryAsync();
        var (done, batches, _) = await h.RunAsync(sid, "-- SELECT 1;\n/* SELECT 2; */");
        Assert.Equal(ExecState.Done, done.State);
        Assert.Null(done.Error);
        Assert.Equal(0, done.ResultSetCount);
        Assert.Empty(batches);
        var (next, rows, _) = await h.RunAsync(sid, "SELECT 1 AS one");
        Assert.Null(next.Error);
        Assert.Single(rows);
    }

    [Fact]
    public async Task DuckDb_a_comments_only_run_ends_done_without_an_error_and_the_next_run_works()
    {
        await using var h = new DuckDbHost();
        var (_, sid) = await h.OpenMemoryAsync();
        var (done, batches, _) = await h.RunAsync(sid, "-- SELECT 1;\n/* SELECT 2; */");
        Assert.Equal(ExecState.Done, done.State);
        Assert.Null(done.Error);
        Assert.Equal(0, done.ResultSetCount);
        Assert.Empty(batches);
        var (next, rows, _) = await h.RunAsync(sid, "SELECT 1 AS one");
        Assert.Null(next.Error);
        Assert.Single(rows);
    }
}
