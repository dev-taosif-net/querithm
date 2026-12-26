using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core.Execution;

namespace Querithm.Tests;

/// <summary>What a run keeps of the names its batches moved, found by name instead of by going through all of them.</summary>
public sealed class RunMovesTests
{
    static TableMoves Named(params string[] names) => new([.. names.Select(n => ((string?)null, n))]);

    /// <summary>The rule as it reads, batch by batch; <see cref="RunMoves.First"/> must say the same.</summary>
    static TableMoves? ByHand(List<TableMoves> all, int from, TableMoves last, string table, string text)
    {
        static bool Part(char c) => char.IsLetterOrDigit(c) || c is '_' or '$' or '#';
        bool Holds(string name)
        {
            for (var at = 0; name.Length > 0 && (at = text.IndexOf(name, at, StringComparison.OrdinalIgnoreCase)) >= 0; at++)
                if ((at == 0 || !Part(text[at - 1])) && (at + name.Length == text.Length || !Part(text[at + name.Length]))) return true;
            return false;
        }
        return all.Skip(from).Append(last).FirstOrDefault(m => m.Any || m.Names.Any(n =>
            string.Equals(n.Name, table, StringComparison.OrdinalIgnoreCase) || n.Name.AsSpan().ContainsAny("\"`[]") || Holds(n.Name)));
    }

    [Fact]
    public void The_first_batch_that_moved_a_name_of_the_query_is_the_one_found_by_going_through_them_all()
    {
        var random = new Random(149);
        string[] names = ["emp", "EMP", "emp_old", "e", "my table", "a-b", "Straße", "x$1", "#t", "\"q\"", "", "ı", "İ", "log lines"];
        string[] texts = ["SELECT * FROM emp", "select * from Emp_Old e", "SELECT 'emp' FROM [my table]", "SELECT * FROM a-b", "SELECT * FROM straße, #T", "SELECT x$1 FROM y", "SELECT 1", "SELECT * FROM İ, log lines"];
        var found = 0;
        for (var n = 0; n < 4_000; n++)
        {
            var (all, moves) = (new List<TableMoves>(), new RunMoves());
            for (var i = random.Next(12); i > 0; i--)
            {
                var m = Named([.. Enumerable.Range(0, random.Next(3)).Select(_ => names[random.Next(names.Length)])]) with { Any = random.Next(25) == 0 };
                all.Add(m);
                moves.Add(m);
            }
            Assert.Equal(all.Count, moves.Count);
            var last = random.Next(3) == 0 ? Named(names[random.Next(names.Length)]) : TableMoves.None;
            var (from, table, text) = (random.Next(all.Count + 1), names[random.Next(names.Length)], texts[random.Next(texts.Length)]);
            var expected = ByHand(all, from, last, table, text);
            Assert.Same(expected, moves.First(from, last, table, text));
            if (expected != null) found++;
        }
        Assert.InRange(found, 500, 3_800);
    }

    [Fact]
    public void An_editable_result_is_found_by_its_tables_name_until_its_verdict_is_taken_back()
    {
        var results = new EditableResults();
        ResultEditInfo On(string table) => new() { Editable = true, Schema = "s", Table = table };
        Assert.Empty(results.Of(TableMoves.Unknown));
        results.Add(On("emp"), 3);
        results.Add(On("EMP"), 1);
        results.Add(On("dept"), 2);
        results.Add(new ResultEditInfo { Editable = false, Table = "emp" }, 4);
        results.Add(null, 5);
        Assert.Equal([1, 3], results.Of(Named("Emp", "emp", "other")));
        Assert.Equal([1, 2, 3], results.Of(TableMoves.Unknown));
        Assert.Empty(results.Of(TableMoves.None));
        results.Remove("emp", 3);
        results.Remove("nothing", 9);
        Assert.Equal([1], results.Of(Named("emp")));
        results.Remove("emp", 1);
        Assert.Equal([2], results.Of(TableMoves.Unknown));
    }
}
