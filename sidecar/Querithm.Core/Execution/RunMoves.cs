using Querithm.Contract;
using Querithm.Contract.Providers;

namespace Querithm.Core.Execution;

/// <summary>
/// What each batch of a run did to the names of tables, in the run's order, found by name: a run of thousands of
/// <c>CREATE TABLE x …; SELECT * FROM x</c> asks after it, for each of its results, whether a later batch moved a name of the query.
/// Guarded by <see cref="Execution.EditGate"/> once the run has ended; the run alone uses it before.
/// </summary>
sealed class RunMoves
{
    readonly List<TableMoves> _all = [];
    /// <summary>The batches that moved a name, each name made of the characters of a bare word.</summary>
    readonly Dictionary<string, List<int>> _byName = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The batches that may have moved any name, or moved one that is no bare word: asked one by one.</summary>
    readonly List<int> _others = [];
    /// <summary>The words of the text that was asked about last: the results of one batch share it.</summary>
    (string Text, HashSet<string> Words)? _read;

    public int Count => _all.Count;

    public void Add(TableMoves moves)
    {
        var other = moves.Any;
        foreach (var (_, name) in moves.Names)
        {
            if (name.Length == 0 || !name.All(Part)) { other = true; continue; }
            if (!_byName.TryGetValue(name, out var at)) _byName[name] = at = [];
            if (at.Count == 0 || at[^1] != _all.Count) at.Add(_all.Count);
        }
        if (other) _others.Add(_all.Count);
        _all.Add(moves);
    }

    /// <summary>
    /// The first batch from <paramref name="from"/> on, <paramref name="last"/> after them all, that may have moved <paramref name="table"/> or a
    /// name in <paramref name="text"/>, which is searched for the name as such: a name in a string costs an edit, never a row.
    /// </summary>
    public TableMoves? First(int from, TableMoves last, string table, string text)
    {
        var first = _all.Count;
        void Next(List<int> at)
        {
            var i = at.BinarySearch(from);
            if (i < 0) i = ~i;
            if (i < at.Count) first = Math.Min(first, at[i]);
        }
        if (_byName.Count > 0)
        {
            if (_byName.TryGetValue(table, out var its)) Next(its);
            if (!ReferenceEquals(_read?.Text, text)) _read = (text, Words(text));
            foreach (var word in _read!.Value.Words)
                if (_byName.TryGetValue(word, out var at)) Next(at);
        }
        for (var i = _others.BinarySearch(from) is var o && o < 0 ? ~o : o; i < _others.Count && _others[i] < first; i++)
            if (Moves(_all[_others[i]], table, text)) first = _others[i];
        return first < _all.Count ? _all[first] : Moves(last, table, text) ? last : null;
    }

    static bool Moves(TableMoves m, string table, string text) => m.Any || m.Names.Any(n =>
        string.Equals(n.Name, table, StringComparison.OrdinalIgnoreCase) || n.Name.AsSpan().ContainsAny("\"`[]") || Holds(text, n.Name));

    static bool Part(char c) => char.IsLetterOrDigit(c) || c is '_' or '$' or '#';

    static bool Holds(string text, string name)
    {
        for (var at = 0; name.Length > 0 && (at = text.IndexOf(name, at, StringComparison.OrdinalIgnoreCase)) >= 0; at++)
            if ((at == 0 || !Part(text[at - 1])) && (at + name.Length == text.Length || !Part(text[at + name.Length]))) return true;
        return false;
    }

    static HashSet<string> Words(string text)
    {
        var words = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < text.Length; i++)
        {
            if (!Part(text[i])) continue;
            var from = i;
            while (i < text.Length && Part(text[i])) i++;
            words.Add(text[from..i]);
        }
        return words;
    }
}

/// <summary>
/// The results of a run that were given an edit verdict, by the name of their table, so that a batch that moves a name finds those
/// it concerns without going through all results of the run.
/// </summary>
sealed class EditableResults
{
    readonly Lock _gate = new();
    readonly Dictionary<string, HashSet<int>> _byTable = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Called before the verdict is recorded, so that whoever sees it there finds it here.</summary>
    public void Add(ResultEditInfo? edit, int resultIndex)
    {
        if (edit is not { Editable: true, Table: { } table }) return;
        lock (_gate)
        {
            if (!_byTable.TryGetValue(table, out var of)) _byTable[table] = of = [];
            of.Add(resultIndex);
        }
    }

    /// <summary>The results <paramref name="moves"/> may concern, in the run's order.</summary>
    public int[] Of(TableMoves moves)
    {
        lock (_gate)
        {
            if (_byTable.Count == 0) return [];
            var found = moves.Any ? _byTable.Values : moves.Names.Select(n => n.Name).Distinct(StringComparer.OrdinalIgnoreCase).Select(n => _byTable.GetValueOrDefault(n)).OfType<HashSet<int>>();
            return [.. found.SelectMany(i => i).Order()];
        }
    }

    public bool Any { get { lock (_gate) return _byTable.Count > 0; } }

    /// <summary>The verdict was taken back.</summary>
    public void Remove(string table, int resultIndex)
    {
        lock (_gate)
            if (_byTable.TryGetValue(table, out var of) && of.Remove(resultIndex) && of.Count == 0) _byTable.Remove(table);
    }
}
