using Querithm.Core;

namespace Querithm.Tests;

/// <summary>The registry behind meta.cancel (Script as / Modify / Count rows Cancel): ids, early cancels and limits.</summary>
public class CallCancellationTests
{
    sealed class ManualTime : TimeProvider
    {
        long _now;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _now;
        public void Advance(TimeSpan by) => _now += by.Ticks;
    }

    [Theory]
    [InlineData("")]
    [InlineData("a b")]
    [InlineData("x;DROP")]
    [InlineData("é")]
    public void A_malformed_id_is_refused(string id)
    {
        var calls = new CallCancellation();
        Assert.Equal("invalid", Assert.Throws<QuerithmException>(() => calls.Begin(id)).Code);
        Assert.Equal("invalid", Assert.Throws<QuerithmException>(() => calls.Cancel(id)).Code);
    }

    [Fact]
    public void An_id_longer_than_the_limit_is_refused_and_the_limit_itself_is_taken()
    {
        var calls = new CallCancellation();
        Assert.Throws<QuerithmException>(() => calls.Begin(new string('a', CallCancellation.MaxIdLength + 1)));
        using var ok = calls.Begin(new string('a', CallCancellation.MaxIdLength));
        Assert.Equal(1, calls.Running);
    }

    [Fact]
    public void No_id_registers_nothing()
    {
        var calls = new CallCancellation();
        using var c = calls.Begin(null);
        Assert.Same(CallCancellation.Call.None, c);
        Assert.Null(c.Source);
        Assert.Equal(0, calls.Running);
    }

    [Fact]
    public async Task Cancel_fires_the_running_calls_token_and_the_id_is_free_again_once_it_ends()
    {
        var calls = new CallCancellation();
        var c = calls.Begin("a1");
        Assert.Equal("invalid", Assert.Throws<QuerithmException>(() => calls.Begin("a1")).Code); // one call per id
        Assert.True(calls.Cancel("a1"));
        await Task.Delay(Timeout.Infinite, c.Source!.Token).ContinueWith(_ => { }, TaskScheduler.Default).WaitAsync(TestTime.Of(TimeSpan.FromSeconds(5)));
        Assert.True(c.IsCancellationRequested);
        c.Dispose();
        Assert.Equal(0, calls.Running);
        using var again = calls.Begin("a1");
        Assert.False(again.IsCancellationRequested);
    }

    [Fact]
    public void An_early_cancel_starts_its_call_cancelled_only_within_the_limit()
    {
        var time = new ManualTime();
        var calls = new CallCancellation(time);
        Assert.False(calls.Cancel("soon"));
        Assert.False(calls.Cancel("late"));
        using (var soon = calls.Begin("soon")) Assert.True(soon.IsCancellationRequested);
        time.Advance(CallCancellation.EarlyLimit + TimeSpan.FromSeconds(1));
        using (var late = calls.Begin("late")) Assert.False(late.IsCancellationRequested);
    }

    [Fact]
    public void Early_cancels_are_bounded_oldest_first()
    {
        var calls = new CallCancellation();
        for (var i = 0; i <= CallCancellation.MaxEarly; i++) calls.Cancel("e" + i);
        using (var first = calls.Begin("e0")) Assert.False(first.IsCancellationRequested); // forgotten
        using (var last = calls.Begin("e" + CallCancellation.MaxEarly)) Assert.True(last.IsCancellationRequested);
    }

    [Fact]
    public void A_used_up_early_cancel_left_in_the_queue_never_evicts_a_newer_one_for_the_same_id()
    {
        var calls = new CallCancellation();
        calls.Cancel("x");
        calls.Begin("x").Dispose(); // used up: its queue slot is stale now
        calls.Cancel("x"); // remembered again
        for (var i = 0; i < CallCancellation.MaxEarly - 2; i++) calls.Cancel("f" + i);
        calls.Cancel("y"); // the queue is full: the stale slot goes, never the newer "x"
        using var x = calls.Begin("x");
        Assert.True(x.IsCancellationRequested);
    }

    [Fact]
    public void Running_calls_are_bounded()
    {
        var calls = new CallCancellation();
        var all = Enumerable.Range(0, CallCancellation.MaxRunning).Select(i => calls.Begin("r" + i)).ToList();
        Assert.Equal("busy", Assert.Throws<QuerithmException>(() => calls.Begin("one-more")).Code);
        all.ForEach(c => c.Dispose());
        Assert.Equal(0, calls.Running);
    }
}
