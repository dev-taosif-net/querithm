using Querithm.Core.Diagnostics;

namespace Querithm.Tests;

/// <summary>
/// Performance stress 2026-11-30 P4: an engine that went quiet after work still held 173 MB a minute later (the GC never
/// collected an idle process; with the trim, 26.5 MB). The trim collects once per quiet spell that follows activity, only when the GC grew enough since the last trim, and never
/// while work allocates.
/// </summary>
public class IdleMemoryTrimTests
{
    const long MB = 1024 * 1024;

    sealed class Rig
    {
        public long Allocated;
        public long Committed = 20 * MB;
        public long Live = 10 * MB;
        public int Collections;
        public IdleMemoryTrim Trim { get; }

        public Rig(Action? collect = null) => Trim = new IdleMemoryTrim(Log.Null, () => Allocated, () => Committed, collect ?? (() =>
        {
            Collections++;
            Committed = Live + 4 * MB;
        }), start: false);

        /// <summary>Work allocates, and the GC grows with it.</summary>
        public void Work()
        {
            Allocated += 50 * MB;
            Committed += 50 * MB;
        }
    }

    [Fact]
    public void After_work_two_quiet_ticks_trim_once_and_the_next_quiet_spell_needs_new_work()
    {
        var r = new Rig();
        r.Work();
        Assert.False(r.Trim.Tick()); // busy
        Assert.False(r.Trim.Tick()); // first quiet tick
        Assert.True(r.Trim.Tick());  // second: trims
        Assert.Equal(1, r.Collections);
        for (var i = 0; i < 10; i++) Assert.False(r.Trim.Tick()); // still quiet: nothing more to do
        r.Committed += 100 * MB; // grown again, but no new work: an idle engine is not collected over and over
        Assert.False(r.Trim.Tick());
        r.Work();
        r.Trim.Tick();
        r.Trim.Tick();
        Assert.True(r.Trim.Tick());
        Assert.Equal(2, r.Collections);
    }

    [Fact]
    public void Never_while_work_goes_on()
    {
        var r = new Rig();
        for (var i = 0; i < 20; i++)
        {
            r.Work(); // a streaming result, completion, a monitor: allocating every tick
            Assert.False(r.Trim.Tick());
        }
        Assert.Equal(0, r.Collections);
    }

    [Fact]
    public void Not_when_the_gc_grew_little_since_the_last_trim()
    {
        var r = new Rig();
        r.Allocated += 50 * MB; // work that left the GC about where it was
        r.Committed += IdleMemoryTrim.MinGrowthBytes - MB;
        for (var i = 0; i < 5; i++) Assert.False(r.Trim.Tick());
        Assert.Equal(0, r.Collections);
    }

    [Fact]
    public void Not_while_a_run_waits_on_the_server_and_once_it_ended()
    {
        var running = true;
        var r = new Rig();
        var trim = new IdleMemoryTrim(Log.Null, () => r.Allocated, () => r.Committed, () => { r.Collections++; r.Committed = r.Live; }, start: false, busy: () => running);
        r.Work();
        trim.Tick();
        for (var i = 0; i < 5; i++) Assert.False(trim.Tick()); // a query on the server allocates nothing, but it is work
        running = false;
        Assert.True(trim.Tick());
        Assert.Equal(1, r.Collections);
    }

    [Fact]
    public void Kept_values_let_go_while_idle_are_given_back_too()
    {
        // The full cells of a large result (query.cell): alive through the trim after the run, dead once its tab closes.
        var r = new Rig { Live = 300 * MB };
        long released = 0;
        var trim = new IdleMemoryTrim(Log.Null, () => r.Allocated, () => r.Committed, () => { r.Collections++; r.Committed = r.Live; }, start: false, released: () => released);
        r.Allocated += 400 * MB;
        r.Committed = 430 * MB;
        for (var i = 0; i < 5; i++) trim.Tick();
        Assert.Equal((1, 300 * MB), (r.Collections, r.Committed));
        // Closing the tab allocates nothing.
        r.Live = 35 * MB;
        released += 256 * MB;
        Assert.False(trim.Tick()); // the user may be closing more of them
        Assert.True(trim.Tick());
        Assert.Equal((2, 35 * MB), (r.Collections, r.Committed));
        for (var i = 0; i < 5; i++) Assert.False(trim.Tick()); // once
        released += 5 * MB; // little: not worth a collection
        for (var i = 0; i < 5; i++) Assert.False(trim.Tick());
        Assert.Equal(2, r.Collections);
    }

    [Fact]
    public void The_budget_of_kept_cells_says_what_it_let_go()
    {
        var budget = new Querithm.Core.Execution.TruncatedCellBudget(100);
        Querithm.Core.Execution.TruncatedCellStore a = new(budget), b = new(budget);
        Assert.True(a.TryAdd(0, 0, 0, "a", 60));
        Assert.Equal((60, 0), (budget.Bytes, budget.ReleasedBytes));
        Assert.True(b.TryAdd(0, 0, 0, "b", 50)); // a gives way
        Assert.Equal((50, 60), (budget.Bytes, budget.ReleasedBytes));
        b.Close();
        b.Close();
        Assert.Equal((0, 110), (budget.Bytes, budget.ReleasedBytes));
    }

    [Fact]
    public void Small_allocations_between_ticks_count_as_quiet()
    {
        var r = new Rig();
        r.Work();
        r.Trim.Tick();
        r.Allocated += IdleMemoryTrim.QuietBytes - 1; // a ping, the timer itself
        r.Trim.Tick();
        r.Allocated += 1024;
        Assert.True(r.Trim.Tick());
    }

    [Fact]
    public void A_failing_collection_is_logged_and_the_engine_goes_on()
    {
        var r = new Rig(() => throw new InvalidOperationException("boom"));
        r.Work();
        r.Trim.Tick();
        r.Trim.Tick();
        Assert.False(r.Trim.Tick());
        Assert.Equal(0, r.Trim.Trims);
    }

    [Fact]
    public async Task The_real_timer_stops_when_disposed()
    {
        var trim = new IdleMemoryTrim(Log.Null, () => false, () => 0);
        await trim.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    }
}
