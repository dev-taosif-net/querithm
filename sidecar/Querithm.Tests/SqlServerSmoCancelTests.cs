using Querithm.Providers.SqlServer;

namespace Querithm.Tests;

/// <summary>
/// A cancel reaches SMO's synchronous reads (2026-12-22): it is sent again until SMO stops, and the call never returns while
/// SMO still uses the connection. Against a real lock: MetaCancelIntegrationTests.
/// </summary>
public class SqlServerSmoCancelTests
{
    static readonly TimeSpan Wait = TestTime.Of(TimeSpan.FromSeconds(10));

    [Fact]
    public async Task A_cancel_is_sent_again_until_the_work_ends_and_only_then_does_the_call_return()
    {
        var work = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource();
        var sent = 0;
        var sw = new System.Diagnostics.Stopwatch();
        var firstAfter = TimeSpan.Zero;
        var call = SqlServerScripter.StoppedByAsync(work.Task, () =>
        {
            if (sent == 0) firstAfter = sw.Elapsed;
            // The first finds no command (SMO is between two), the second meets one that just ended; the third stops it.
            if (++sent == 2) throw new InvalidOperationException("the command ended");
            if (sent == 3) work.SetException(new IOException("cancelled by the user"));
        }, TimeSpan.FromMilliseconds(200), cts.Token);
        await Task.Delay(50);
        Assert.Equal(0, sent);
        Assert.False(call.IsCompleted);

        sw.Start();
        cts.Cancel();

        await Assert.ThrowsAsync<IOException>(() => call.WaitAsync(Wait));
        Assert.Equal(3, sent);
        Assert.True(firstAfter.TotalMilliseconds >= 180, $"first cancel after {firstAfter.TotalMilliseconds} ms, before the 200 ms grace was over");
    }

    [Fact]
    public async Task Work_that_ends_within_the_grace_is_not_cancelled()
    {
        // A read stopped half way leaves SMO's reader open on the connection, so SMO is left to finish when it can.
        var work = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource();
        var sent = 0;
        var call = SqlServerScripter.StoppedByAsync(work.Task, () => sent++, TimeSpan.FromMinutes(5), cts.Token);
        cts.Cancel();
        await Task.Delay(50);
        Assert.False(call.IsCompleted); // the connection is still in use
        work.SetResult("done");
        Assert.Equal("done", await call.WaitAsync(Wait));
        Assert.Equal(0, sent);
    }

    [Fact]
    public async Task Work_that_ends_by_itself_is_never_cancelled()
    {
        using var cts = new CancellationTokenSource();
        var sent = 0;
        Assert.Equal("done", await SqlServerScripter.StoppedByAsync(Task.FromResult("done"), () => sent++, TimeSpan.Zero, cts.Token).WaitAsync(Wait));
        cts.Cancel();
        Assert.Equal("done", await SqlServerScripter.StoppedByAsync(Task.FromResult("done"), () => sent++, TimeSpan.Zero, cts.Token).WaitAsync(Wait));
        Assert.Equal(0, sent);
    }

    /// <summary>A table has no ALTER script: that is said before SMO reads the table, which nothing stops on a server that hangs.</summary>
    [Fact]
    public async Task An_alter_script_of_a_table_is_refused_before_anything_is_read()
    {
        await using var c = new Microsoft.Data.SqlClient.SqlConnection(); // never opened: a read would fail on that
        var table = new Querithm.Contract.ObjectRef { Schema = "dbo", Name = "orders", Kind = Querithm.Contract.ObjectKind.Table };
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => new SqlServerScripter().ScriptAsync(c, table, Querithm.Contract.ScriptKind.Alter, CancellationToken.None));
        Assert.Equal("Tables cannot be scripted as ALTER; use DROP and CREATE.", ex.Message);
    }
}
