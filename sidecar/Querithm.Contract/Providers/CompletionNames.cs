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

    /// <param name="items">The slot's objects, in the order the service lists them.</param>
    /// <param name="sort">The sort text the service gives the object's item.</param>
    /// <param name="label">The label it gives it.</param>
    public CompletionNames(IEnumerable<T> items, Func<T, string> sort, Func<T, string> label)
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
            // Two objects of one name (a table and a function) make one item: they count once.
            if (tiers[tier] is not [.., var last] || _labels[last] != _labels[i])
            {
                if (names[tier] >= limit) { more = true; continue; }
                names[tier]++;
            }
            tiers[tier].Add(i);
        }
        if (!more && names.Sum() <= limit)
        {
            var all = tiers.SelectMany(t => t).ToList();
            all.Sort((a, b) => _at[a] - _at[b]);
            return all.ConvertAll(i => _items[i]);
        }
        var best = new List<int>();
        var counted = 0;
        string? before = null;
        foreach (var i in tiers.SelectMany(t => t))
        {
            if (_labels[i] != before && ++counted > limit) break;
            before = _labels[i];
            best.Add(i);
        }
        return best.ConvertAll(i => _items[i]);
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
