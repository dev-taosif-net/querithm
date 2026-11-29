using System.Collections.Concurrent;

namespace Querithm.Contract.Providers;

/// <summary>
/// A character budget for a per-document language cache, beside its entry count (memory audit 2026-11-27 C2/M6: a count
/// alone let 64 or 256 cached documents of a few MB each add up to hundreds of MB).
/// </summary>
public static class CacheBudget
{
    /// <summary>
    /// The characters of document text one cache keeps in all (16 MiB of UTF-16). What each entry holds besides its
    /// text (tokens, segments) grows with it, so this bounds that too. One document larger than this still keeps its
    /// own entry: the tab being edited is never refused its cache.
    /// </summary>
    public const long MaxChars = 8 * 1024 * 1024;

    /// <summary>
    /// Drops entries other than <paramref name="keep"/>, largest first, until the cache holds at most
    /// <paramref name="maxChars"/> characters. O(n) over the cache; the caches using it hold at most a few hundred entries.
    /// </summary>
    public static void Trim<TKey, TValue>(ConcurrentDictionary<TKey, TValue> cache, TKey keep, Func<TValue, long> chars, long maxChars = MaxChars)
        where TKey : notnull
    {
        long total = 0;
        foreach (var kv in cache) total += chars(kv.Value);
        if (total <= maxChars) return;
        foreach (var kv in cache.Where(kv => !cache.Comparer.Equals(kv.Key, keep)).OrderByDescending(kv => chars(kv.Value)).ToList())
        {
            if (total <= maxChars) break;
            if (cache.TryRemove(kv)) total -= chars(kv.Value);
        }
    }
}
