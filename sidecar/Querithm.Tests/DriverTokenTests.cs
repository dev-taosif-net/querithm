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
    public async Task A_provider_whose_driver_cancels_cleanly_gets_the_callers_token()
    {
        using var cts = new CancellationTokenSource();
        await using var t = DriverToken.For(Provider(false), Conn(), cts.Token);
        Assert.Equal(cts.Token, t.Token);
        await using var none = DriverToken.For(Provider(true), Conn(), CancellationToken.None);
        Assert.Equal(CancellationToken.None, none.Token);
    }

    [Fact]
    public async Task A_cancel_stops_the_connection_through_the_provider_first_and_reaches_the_driver_only_after_the_delay()
    {
        var p = Provider(true);
        var conn = Conn();
        using var cts = new CancellationTokenSource();
        await using var t = DriverToken.For(p, conn, cts.Token, TimeSpan.FromMilliseconds(300));
        Assert.False(t.Token.IsCancellationRequested);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await cts.CancelAsync();
        await Until(() => p.CancelCount == 1); // sent off the cancelling thread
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
        await using var t = DriverToken.For(p, Conn(), cts.Token, TimeSpan.FromMilliseconds(50));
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
        await using var t = DriverToken.For(p, Conn(), cts.Token);
        Assert.True(t.Token.IsCancellationRequested); // the driver refuses to start: nothing reaches the server
        Assert.Equal(0, p.CancelCount);
    }

    [Fact]
    public async Task Cancel_returns_at_once_and_disposing_waits_for_the_stop_in_flight_so_none_reaches_the_undo_after_it()
    {
        // TiDB's stop is a side-connection round trip (up to 3 s + 3 s): Cancel() must not wait for it (it runs on the
        // canceller's thread: the RPC reader, a timer, a tab closing), and an import's or a plan's undo, right after the
        // dispose, must not meet it.
        var p = Provider(true);
        using var release = new ManualResetEventSlim();
        using var stopping = new ManualResetEventSlim();
        p.OnCancel = _ => { stopping.Set(); release.Wait(TimeSpan.FromSeconds(10)); };
        using var cts = new CancellationTokenSource();
        var t = DriverToken.For(p, Conn(), cts.Token, TimeSpan.FromSeconds(30));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        cts.Cancel();
        Assert.True(sw.ElapsedMilliseconds < 1000, $"Cancel() waited {sw.ElapsedMilliseconds} ms for the stop");
        Assert.True(stopping.Wait(TimeSpan.FromSeconds(5)));
        var dispose = t.DisposeAsync().AsTask();
        await Task.Delay(100);
        Assert.False(dispose.IsCompleted); // still waiting for the stop's round trip
        release.Set();
        await dispose.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task A_stop_asked_for_after_the_run_fenced_its_stops_is_dropped()
    {
        // The run's Cancel reads the running command, then queues its stop; the grid save may end that statement and go to its
        // undo in between. Once the run waited for its stops (its undo or commit is next), a late stop is not sent.
        var exec = new Querithm.Core.Execution.Execution(Querithm.Core.Ulid.New(), null, "", new Querithm.Contract.ExecuteOptions());
        var ran = 0;
        exec.QueueStop(() => { Thread.Sleep(100); Interlocked.Increment(ref ran); });
        await exec.StopsSettledAsync(TimeSpan.FromSeconds(5)); // waits for the one queued before
        Assert.Equal(1, ran);
        exec.QueueStop(() => Interlocked.Increment(ref ran)); // asked for after the fence
        await exec.StopsSettledAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(100);
        Assert.Equal(1, ran);
    }

    [Fact]
    public async Task Once_a_wait_for_the_runs_stops_timed_out_the_later_waits_do_not_wait_again()
    {
        // A grid save or import waits for stops up to three times (its driver token, the tool's settle, the run's cleanup): a
        // stop past its own timeouts costs the limit once, so the run's "at most" stays true (OPEN-ITEMS 2026-12-09 (b)).
        var exec = new Querithm.Core.Execution.Execution(Querithm.Core.Ulid.New(), null, "", new Querithm.Contract.ExecuteOptions());
        using var release = new ManualResetEventSlim();
        exec.QueueStop(() => release.Wait(TimeSpan.FromSeconds(10)));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await exec.StopsSettledAsync(TimeSpan.FromMilliseconds(300));
        Assert.True(sw.ElapsedMilliseconds >= 250, $"{sw.ElapsedMilliseconds} ms");
        sw.Restart();
        await exec.StopsSettledAsync(TimeSpan.FromSeconds(5));
        await exec.StopsSettledAsync(TimeSpan.FromSeconds(5));
        Assert.True(sw.ElapsedMilliseconds < 1_000, $"waited again: {sw.ElapsedMilliseconds} ms");
        release.Set();
    }

    static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition()) { Assert.True(DateTime.UtcNow < deadline, "timed out"); await Task.Delay(5); }
    }

    [Fact]
    public async Task Provider_code_sees_the_callers_cancel_between_its_statements()
    {
        // A stop that finds nothing running does nothing on TiDB: provider code checks CallerCancel before each statement.
        using var cts = new CancellationTokenSource();
        await using var t = DriverToken.For(Provider(true), Conn(), cts.Token, TimeSpan.FromSeconds(30));
        Querithm.Contract.Providers.CallerCancel.ThrowIfRequested();
        await cts.CancelAsync();
        Assert.False(t.Token.IsCancellationRequested); // the driver's token is still waiting out its delay
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SecondStatementAsync());

        static async Task SecondStatementAsync()
        {
            await Task.Yield(); // as provider code awaited by the caller: the caller's cancel flows in
            Querithm.Contract.Providers.CallerCancel.ThrowIfRequested();
        }
    }

    [Fact]
    public async Task Work_the_provider_stopped_is_reported_cancelled_even_when_it_returned_a_result()
    {
        // TiDB: an interrupted SLEEP returns 1 rather than failing, where the driver's own cancel would have thrown.
        using var cts = new CancellationTokenSource();
        await using var t = DriverToken.For(Provider(true), Conn(), cts.Token, TimeSpan.FromSeconds(30));
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => t.Run(Task.FromResult(1L)));
        // Elsewhere a result that came back is the result.
        using var other = new CancellationTokenSource();
        await using var plain = DriverToken.For(Provider(false), Conn(), other.Token);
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
        // 1 s, not 100 ms: under the full suite's load the check below came more than 100 ms after the cancel (2026-12-22).
        await using var t = DriverToken.For(p, Conn(), cts.Token, TimeSpan.FromSeconds(1), stopThroughProvider: false);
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
        await t.DisposeAsync(); // the work's statements ended; its COMMIT runs next
        await cts.CancelAsync();
        await t.DisposeAsync();
        Assert.Equal(0, p.CancelCount);
    }

    [Fact]
    public async Task After_the_work_ended_a_cancel_reaches_nothing()
    {
        var p = Provider(true);
        using var cts = new CancellationTokenSource();
        var t = DriverToken.For(p, Conn(), cts.Token, TimeSpan.FromMilliseconds(10));
        await t.DisposeAsync();
        await cts.CancelAsync();
        Assert.Equal(0, p.CancelCount); // the connection may already belong to the tab's next statement
    }
}
