using System.Runtime.CompilerServices;
using Querithm.Contract;

namespace Querithm.Intelligence.Checks;

/// <summary>
/// The names of a schema nearest to a misspelt one. Made ready once per snapshot: a name is compared only with those of about its
/// length that share most of its letters, and only where the two differ. (Review of 2026-12-16: 200 unknown names against 19,800
/// tables of like names took 14 to 21 s, past the deadline, and were begun again at every pause.)
/// </summary>
public sealed class NearestNames
{
    static readonly ConditionalWeakTable<SchemaSnapshot, NearestNames> Cache = new();

    /// <param name="names">The names a bare one can reach; read once per snapshot.</param>
    public static NearestNames Of(SchemaSnapshot snapshot, Func<IEnumerable<string>> names) => Cache.GetValue(snapshot, _ => new NearestNames(names()));

    readonly Dictionary<int, List<(string Name, string Low, ulong Letters)>> _byLength = [];

    internal NearestNames(IEnumerable<string> names)
    {
        foreach (var n in names.Distinct(StringComparer.Ordinal))
        {
            if (!_byLength.TryGetValue(n.Length, out var list)) _byLength[n.Length] = list = [];
            var low = n.ToLowerInvariant();
            list.Add((n, low, Letters(low)));
        }
    }

    static ulong Letters(ReadOnlySpan<char> low)
    {
        var set = 0UL;
        foreach (var c in low) set |= 1UL << (c & 63);
        return set;
    }

    IEnumerable<(string Name, int Distance)> Near(string name)
    {
        var limit = NameChecks.Limit(name);
        if (limit == 0) yield break;
        var low = name.ToLowerInvariant();
        var letters = Letters(low);
        for (var length = name.Length - limit; length <= name.Length + limit; length++)
        {
            if (!_byLength.TryGetValue(length, out var list)) continue;
            foreach (var (other, otherLow, theirs) in list)
            {
                // Each change adds or takes at most one letter of each set.
                if (System.Numerics.BitOperations.PopCount(letters & ~theirs) > limit || System.Numerics.BitOperations.PopCount(theirs & ~letters) > limit) continue;
                if (Distance(low, otherLow, limit) is var d && d <= limit) yield return (other, d);
            }
        }
    }

    /// <summary>Only what stands between the ends they share is compared.</summary>
    static int Distance(string a, string b, int limit)
    {
        var start = a.AsSpan().CommonPrefixLength(b);
        // A swap may straddle the end of what they share.
        if (start > 0) start--;
        var end = 0;
        while (end < a.Length - start && end < b.Length - start && a[^(end + 1)] == b[^(end + 1)]) end++;
        if (end > 0) end--;
        return NameChecks.Distance(a.AsSpan(start, a.Length - start - end), b.AsSpan(start, b.Length - start - end), limit);
    }

    /// <summary>At most three, the nearest first.</summary>
    public IReadOnlyList<string> To(string name) => [.. Near(name).OrderBy(x => x.Distance).ThenBy(x => x.Name, StringComparer.Ordinal).Take(3).Select(x => x.Name)];

    public bool Any(string name) => Near(name).Any();
}
