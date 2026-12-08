using Querithm.Core.Sessions;
using Querithm.Tests.Fakes;

namespace Querithm.Tests;

/// <summary>
/// Phase D7 (§16 "TiDB cancel"): the token Core gives driver calls outside a user batch — plans, grid saves, imports, a
/// tab's object reads, schema-model reads. Where the driver's own cancel breaks the connection (TiDB) the provider's stop
/// goes first and the driver's only after a delay; everywhere else the caller's token is passed on unchanged.
/// </summary>
public sealed class DriverTokenTests
{
    static FakeDbConnection Conn() => new((_, _) => Task.FromResult(FakeResult.None));

    static FakeDbProvider Provider(bool onlyThroughProvider)
    {
        var p = new FakeDbProvider();
        p.Traits = p.Traits with { CancelsOnlyThroughProvider = onlyThroughProvider, FixedCommandTimeoutS = 0 };
        return p;
    }

    [Fact]
    public void A_provider_whose_driver_cancels_cleanly_gets_the_callers_token()
    {
        using var cts = new CancellationTokenSource();
        using var t = DriverToken.For(Provider(false), Conn(), cts.Token);
        Assert.Equal(cts.Token, t.Token);
        using var none = DriverToken.For(Provider(true), Conn(), CancellationToken.None);
        Assert.Equal(CancellationToken.None, none.Token);
    }

    [Fact]
    public async Task A_cancel_stops_the_connection_through_the_provider_first_and_reaches_the_driver_only_after_the_delay()
    {
        var p = Provider(true);
        var conn = Conn();
        using var cts = new CancellationTokenSource();
        using var t = DriverToken.For(p, conn, cts.Token, TimeSpan.FromMilliseconds(300));
        Assert.False(t.Token.IsCancellationRequested);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await cts.CancelAsync();
        Assert.Equal(1, p.CancelCount);
        Assert.Same(conn, Assert.Single(p.CancelledOn)); // a stop of that connection, whatever it runs
        Assert.False(t.Token.IsCancellationRequested);
        await Task.Delay(Timeout.Infinite, t.Token).ContinueWith(_ => { });
        Assert.True(sw.ElapsedMilliseconds >= 250, $"the driver's cancel came after {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task A_stop_that_fails_still_ends_the_call_through_the_delayed_driver_cancel()
    {
        var p = Provider(true);
        p.CancelFails = new TimeoutException("the side connection did not open");
        using var cts = new CancellationTokenSource();
        using var t = DriverToken.For(p, Conn(), cts.Token, TimeSpan.FromMilliseconds(50));
        await cts.CancelAsync(); // the provider's failure is not the canceller's
        await Task.Delay(Timeout.Infinite, t.Token).ContinueWith(_ => { }).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(t.Token.IsCancellationRequested);
    }

    [Fact]
    public async Task A_token_cancelled_before_the_work_is_passed_on_cancelled_and_nothing_is_stopped()
    {
        var p = Provider(true);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        using var t = DriverToken.For(p, Conn(), cts.Token);
        Assert.True(t.Token.IsCancellationRequested); // the driver refuses to start: nothing reaches the server
        Assert.Equal(0, p.CancelCount);
    }

    [Fact]
    public async Task Disposing_waits_for_a_stop_in_flight_so_none_reaches_the_undo_after_it()
    {
        // An import's or a plan's undo runs right after the dispose: a KILL still on its way would stop the ROLLBACK.
        var p = Provider(true);
        var release = new ManualResetEventSlim();
        var stopping = new ManualResetEventSlim();
        p.CancelFails = null;
        var conn = Conn();
        using var cts = new CancellationTokenSource();
        p.OnCancel = _ => { stopping.Set(); release.Wait(TimeSpan.FromSeconds(10)); };
        var t = DriverToken.For(p, conn, cts.Token, TimeSpan.FromSeconds(30));
        var cancel = Task.Run(() => cts.Cancel());
        Assert.True(stopping.Wait(TimeSpan.FromSeconds(5)));
        var dispose = Task.Run(t.Dispose);
        await Task.Delay(100);
        Assert.False(dispose.IsCompleted); // still waiting for the stop's round trip
        release.Set();
        await dispose.WaitAsync(TimeSpan.FromSeconds(5));
        await cancel.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Work_the_provider_stopped_is_reported_cancelled_even_when_it_returned_a_result()
    {
        // TiDB: an interrupted SLEEP returns 1 rather than failing, where the driver's own cancel would have thrown.
        using var cts = new CancellationTokenSource();
        using var t = DriverToken.For(Provider(true), Conn(), cts.Token, TimeSpan.FromSeconds(30));
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => t.Run(Task.FromResult(1L)));
        // Elsewhere a result that came back is the result.
        using var other = new CancellationTokenSource();
        using var plain = DriverToken.For(Provider(false), Conn(), other.Token);
        await other.CancelAsync();
        Assert.Equal(1L, await plain.Run(Task.FromResult(1L)));
    }

    [Fact]
    public async Task Work_that_stops_its_own_command_gets_the_delayed_token_and_no_second_stop()
    {
        // A grid save: the run's Cancel stops Execution.CurrentCommand itself; a connection-wide stop as well would be a
        // second KILL a handshake later, which could reach the undo that follows (review 2026-12-09).
        var p = Provider(true);
        using var cts = new CancellationTokenSource();
        using var t = DriverToken.For(p, Conn(), cts.Token, TimeSpan.FromMilliseconds(100), stopThroughProvider: false);
        await cts.CancelAsync();
        Assert.Equal(0, p.CancelCount);
        Assert.False(t.Token.IsCancellationRequested);
        await Task.Delay(Timeout.Infinite, t.Token).ContinueWith(_ => { }).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Disposed_before_a_commit_no_stop_reaches_it_and_a_second_dispose_is_harmless()
    {
        var p = Provider(true);
        using var cts = new CancellationTokenSource();
        var t = DriverToken.For(p, Conn(), cts.Token);
        t.Dispose(); // the work's statements ended; its COMMIT runs next
        await cts.CancelAsync();
        t.Dispose();
        Assert.Equal(0, p.CancelCount);
    }

    [Fact]
    public async Task After_the_work_ended_a_cancel_reaches_nothing()
    {
        var p = Provider(true);
        using var cts = new CancellationTokenSource();
        var t = DriverToken.For(p, Conn(), cts.Token, TimeSpan.FromMilliseconds(10));
        t.Dispose();
        await cts.CancelAsync();
        Assert.Equal(0, p.CancelCount); // the connection may already belong to the tab's next statement
    }
}
