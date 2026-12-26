using Querithm.Contract.Providers;
using Querithm.Core;
using Querithm.Core.Execution;

namespace Querithm.Tests;

/// <summary>What one tab tells the others' grids where ids are made of names (<see cref="MovedNames"/>).</summary>
public sealed class MovedNamesTests
{
    static TableMoves Of(params string[] names) => new([.. names.Select(n => ((string?)null, n))]);
    static readonly TableMoves Restructured = TableMoves.None with { Structure = true };

    [Fact]
    public void Another_tabs_move_counts_from_when_it_was_made_and_ones_own_never()
    {
        var moved = new MovedNames();
        moved.Add("file", "a", Of("emp"), inTransaction: true);
        var seen = moved.Now;
        Assert.False(moved.ByAnother("file", "emp", "b", seen, any: true)); // before the rows were read
        moved.Add("file", "a", Of("Emp"), inTransaction: true);
        Assert.True(moved.ByAnother("file", "EMP", "b", seen, any: false));
        Assert.False(moved.ByAnother("file", "emp", "a", seen, any: true)); // the tab's own runs take their verdicts back themselves
        Assert.False(moved.ByAnother("file", "dept", "b", seen, any: true));
        Assert.False(moved.ByAnother("other", "emp", "b", seen, any: true));
    }

    /// <summary>A name that both moved: the later one's own move must not hide the earlier one's from it.</summary>
    [Fact]
    public void Ones_own_later_move_hides_nobody_elses()
    {
        var moved = new MovedNames();
        var seen = moved.Now;
        moved.Add("file", "a", Of("emp"), inTransaction: true);
        moved.Add("file", "b", Of("emp"), inTransaction: true);
        moved.Add("file", "b", Of("emp"), inTransaction: true);
        Assert.True(moved.ByAnother("file", "emp", "a", seen, any: false));
        Assert.True(moved.ByAnother("file", "emp", "b", seen, any: false));
    }

    [Fact]
    public void What_cannot_be_told_counts_for_every_name_where_that_is_asked()
    {
        var moved = new MovedNames();
        var seen = moved.Now;
        moved.Add("file", "a", TableMoves.Unknown, inTransaction: true);
        Assert.True(moved.ByAnother("file", "emp", "b", seen, any: true));
        Assert.False(moved.ByAnother("file", "emp", "b", seen, any: false));
        Assert.False(moved.ByAnother("file", "emp", "a", seen, any: true));
    }

    /// <summary>Rows read while the other tab's transaction was open are of the table from before it, which goes when that commits.</summary>
    [Fact]
    public void What_a_transaction_moved_counts_again_when_it_ends()
    {
        var moved = new MovedNames();
        moved.Add("file", "a", Of("emp"), inTransaction: true);
        moved.Add("file", "a", Restructured, inTransaction: true);
        var seen = moved.Now;
        Assert.False(moved.ByAnother("file", "emp", "b", seen, any: true) || moved.StructureChanged("file", seen));
        moved.Ended("b");
        Assert.False(moved.ByAnother("file", "emp", "b", seen, any: true));
        moved.Ended("a");
        Assert.True(moved.ByAnother("file", "emp", "b", seen, any: false));
        Assert.True(moved.StructureChanged("file", seen));
        seen = moved.Now;
        moved.Ended("a"); // once
        Assert.False(moved.ByAnother("file", "emp", "b", seen, any: false));
    }

    /// <summary>In a transaction DuckDB shows the tables as they were when it began.</summary>
    [Fact]
    public async Task What_a_tab_reads_in_its_transaction_is_from_before_it()
    {
        var moved = new MovedNames();
        moved.Add("file", "a", Of("early"), inTransaction: false);
        var outside = moved.SeenBy("b", inTransaction: false, null);
        Assert.Equal(moved.Now, outside);
        moved.Add("file", "a", Of("emp"), inTransaction: false);
        var inside = moved.SeenBy("b", inTransaction: true, null);
        Assert.True(moved.ByAnother("file", "emp", "b", inside, any: true));
        Assert.False(moved.ByAnother("file", "early", "b", inside, any: true));
        moved.Outside("b");
        // A button begins the next one: by the clock.
        await Task.Delay(20);
        var began = Time.NowMs();
        await Task.Delay(20);
        inside = moved.SeenBy("b", inTransaction: true, began);
        Assert.False(moved.ByAnother("file", "emp", "b", inside, any: true));
        moved.Add("file", "a", Of("dept"), inTransaction: false);
        inside = moved.SeenBy("b", inTransaction: true, began);
        Assert.True(moved.ByAnother("file", "dept", "b", inside, any: true));
        Assert.False(moved.ByAnother("file", "emp", "b", inside, any: true));
        Assert.True(moved.ByAnother("file", "early", "b", moved.SeenBy("b", inTransaction: true, null), any: true)); // when it began is not known
    }

    /// <summary>The oldest notes' times are not kept for ever: what came before a transaction that is older than all of them is not known.</summary>
    [Fact]
    public void A_transaction_older_than_the_kept_times_has_seen_nothing()
    {
        var moved = new MovedNames();
        moved.Add("file", "a", Of("emp"), inTransaction: false);
        for (var i = 0; i < 1_500; i++) moved.Add("file", "a", Of("t"), inTransaction: false);
        Assert.True(moved.ByAnother("file", "emp", "b", moved.SeenBy("b", inTransaction: true, Time.NowMs() - 60_000), any: true));
    }

    /// <summary>Saved at once: rows read after it are the new table's, whatever that run does until it ends.</summary>
    [Fact]
    public void What_no_transaction_held_counts_once()
    {
        var moved = new MovedNames();
        var before = moved.Now;
        moved.Add("file", "a", Of("emp") with { Structure = true }, inTransaction: false);
        var seen = moved.Now;
        moved.Ended("a");
        Assert.True(moved.ByAnother("file", "emp", "b", before, any: false));
        Assert.False(moved.ByAnother("file", "emp", "b", seen, any: true) || moved.StructureChanged("file", seen));
    }

    [Fact]
    public void A_change_of_the_structure_moves_no_name_and_what_moves_none_is_not_noted()
    {
        var moved = new MovedNames();
        var seen = moved.Now;
        moved.Add("file", "a", TableMoves.None, inTransaction: true);
        Assert.Equal(seen, moved.Now);
        moved.Add("file", "a", Restructured, inTransaction: true);
        Assert.True(moved.StructureChanged("file", seen));
        Assert.False(moved.StructureChanged("other", seen));
        Assert.False(moved.ByAnother("file", "emp", "b", seen, any: true));
        Assert.False(moved.ByAnother("file", "", "b", seen, any: false));
    }

    /// <summary>A process that runs for weeks keeps a bounded list. What was forgotten may have moved anything, so older rows are read again; newer ones are not concerned.</summary>
    [Fact]
    public void What_was_forgotten_may_have_moved_any_name()
    {
        var moved = new MovedNames();
        var seen = moved.Now;
        for (var i = 0; i <= MovedNames.MostNames; i++)
        {
            moved.Add("file", "a", Of($"t{i}"), inTransaction: true);
            if (i % 500 == 0) moved.Ended("a");
        }
        Assert.True(moved.ByAnother("file", "emp", "b", seen, any: false));
        seen = moved.Now;
        moved.Ended("a");
        Assert.False(moved.ByAnother("file", "emp", "b", seen, any: false));
        moved.Add("file", "a", Of("emp"), inTransaction: true);
        Assert.True(moved.ByAnother("file", "emp", "b", seen, any: false));
    }

    /// <summary>However many names one transaction moves, each of them counts again at its end.</summary>
    [Fact]
    public void A_transaction_of_many_moves_still_counts_when_it_ends()
    {
        var moved = new MovedNames();
        for (var i = 0; i < 2_500; i++) moved.Add("file", "a", Of($"t{i}"), inTransaction: true);
        var seen = moved.Now;
        moved.Ended("a");
        Assert.True(moved.ByAnother("file", "t0", "b", seen, any: true));
        Assert.True(moved.ByAnother("file", "t0", "b", seen, any: false));
        Assert.True(moved.ByAnother("file", "t2499", "b", seen, any: false));
    }
}
