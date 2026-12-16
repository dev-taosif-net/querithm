namespace Querithm.Contract.Providers;

/// <summary>
/// The names a completion slot lists, sorted once per snapshot, for a schema too large to make an item of every object on
/// every request (completion Phase 2 slice 7: 100,000 items took 150–470 ms of which the answer keeps 500). It finds the
/// ones the answer's filter (<c>CompletionFilter</c>) would keep: by how they match (<see cref="CompletionMatch.Tier"/>),
/// then by their sort text.
/// </summary>
public sealed class CompletionNames<T>
{
    readonly T[] _items;
    readonly string[] _labels;
    readonly int[] _at;
    /// <summary>For an object that shares its label: all of that label, in the service's order.</summary>
    readonly Dictionary<int, int[]> _sharing = [];

    /// <param name="items">The slot's objects, in the order the service lists them.</param>
    /// <param name="sort">The sort text the service gives the object's item.</param>
    /// <param name="label">The label it gives it.</param>
    /// <param name="same">The labels that make one item in the service: the first object of them gives it.</param>
    public CompletionNames(IEnumerable<T> items, Func<T, string> sort, Func<T, string> label, StringComparer same)
    {
        var rows = items.Select((item, at) => (Item: item, At: at, Sort: sort(item), Label: label(item))).ToArray();
        Array.Sort(rows, (a, b) =>
        {
            var c = string.CompareOrdinal(a.Sort, b.Sort);
            if (c == 0) c = StringComparer.OrdinalIgnoreCase.Compare(a.Label, b.Label);
            return c != 0 ? c : a.At - b.At;
        });
        _items = new T[rows.Length];
        _labels = new string[rows.Length];
        _at = new int[rows.Length];
        for (var i = 0; i < rows.Length; i++) (_items[i], _at[i], _labels[i]) = (rows[i].Item, rows[i].At, CompletionMatch.Unquote(rows[i].Label));
        foreach (var sharing in Enumerable.Range(0, rows.Length).GroupBy(i => rows[i].Label, same))
        {
            if (!sharing.Skip(1).Any()) continue;
            var ordered = sharing.OrderBy(i => _at[i]).ToArray();
            foreach (var i in ordered) _sharing[i] = ordered;
        }
    }

    /// <summary>
    /// The objects to make items of for <paramref name="word"/>: every one that matches, in the service's own order, when
    /// they have at most <paramref name="limit"/> names; else those of the <paramref name="limit"/> best names.
    /// </summary>
    /// <param name="keep">False for an object the script or the slot leaves out; asked of matching ones only.</param>
    public List<T> Best(string word, int limit, Func<T, bool> keep, CancellationToken ct)
    {
        // By tier: a prefix match goes before a hump, a hump before a substring, and the names are in sort order already.
        var tiers = new[] { new List<int>(), new List<int>(), new List<int>() };
        var names = new int[3];
        var more = false; // a name past the limit matches too
        for (var i = 0; i < _items.Length && !(more && names[0] >= limit); i++)
        {
            if ((i & 1023) == 0) ct.ThrowIfCancellationRequested();
            var tier = CompletionMatch.Tier(word, _labels[i]);
            if (tier > 2 || !keep(_items[i])) continue;
            // Two objects of one label (a table and a view) make one item, the first one's, whichever sorts first.
            if (_sharing.Count > 0 && _sharing.TryGetValue(i, out var sharing) && Array.Find(sharing, o => o == i || keep(_items[o])) != i) continue;
            if (names[tier] >= limit) { more = true; continue; }
            names[tier]++;
            tiers[tier].Add(i);
        }
        if (!more && names.Sum() == 0) return Typos(word, limit, keep, ct);
        if (!more && names.Sum() <= limit)
        {
            var all = tiers.SelectMany(t => t).ToList();
            all.Sort((a, b) => _at[a] - _at[b]);
            return all.ConvertAll(i => _items[i]);
        }
        return tiers.SelectMany(t => t).Take(limit).Select(i => _items[i]).ToList();
    }

    /// <summary>Nothing matches the word as it stands: the names one typo away, which the filter keeps when no other slot matches either.</summary>
    List<T> Typos(string word, int limit, Func<T, bool> keep, CancellationToken ct)
    {
        var found = new List<int>();
        if (word.Length < CompletionTypo.MinWord) return [];
        for (var i = 0; i < _items.Length && found.Count < limit; i++)
        {
            if ((i & 1023) == 0) ct.ThrowIfCancellationRequested();
            if (CompletionTypo.Matches(word, _labels[i]) && keep(_items[i])) found.Add(i);
        }
        found.Sort((a, b) => _at[a] - _at[b]);
        return found.ConvertAll(i => _items[i]);
    }
}

/// <summary>When a service uses <see cref="CompletionNames{T}"/>.</summary>
public static class CompletionNames
{
    /// <summary>A schema of fewer objects is listed whole, as before: 10,000 items cost about 20 ms of the 150.</summary>
    public const int MinObjects = 20_000;

    /// <summary>The items the answer keeps (<c>CompletionFilter.MaxItems</c>).</summary>
    public const int Limit = 500;
}
