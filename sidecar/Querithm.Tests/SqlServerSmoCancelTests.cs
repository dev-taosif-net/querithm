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
        var call = SqlServerScripter.StoppedByAsync(work.Task, () =>
        {
            // The first finds no command (SMO is between two), the second meets one that just ended; the third stops it.
            if (++sent == 2) throw new InvalidOperationException("the command ended");
            if (sent == 3) work.SetException(new IOException("cancelled by the user"));
        }, cts.Token);
        await Task.Delay(50);
        Assert.Equal(0, sent);
        Assert.False(call.IsCompleted);

        cts.Cancel();

        await Assert.ThrowsAsync<IOException>(() => call.WaitAsync(Wait));
        Assert.Equal(3, sent);
    }

    [Fact]
    public async Task Work_that_ends_by_itself_is_never_cancelled()
    {
        using var cts = new CancellationTokenSource();
        var sent = 0;
        Assert.Equal("done", await SqlServerScripter.StoppedByAsync(Task.FromResult("done"), () => sent++, cts.Token).WaitAsync(Wait));
        cts.Cancel();
        Assert.Equal("done", await SqlServerScripter.StoppedByAsync(Task.FromResult("done"), () => sent++, cts.Token).WaitAsync(Wait));
        Assert.Equal(0, sent);
    }
}
