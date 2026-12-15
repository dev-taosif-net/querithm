using System.Collections.Concurrent;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace Querithm.Intelligence.TSql.Completion;

/// <summary>
/// ScriptDom parses of single statements. Declarations above the cursor (DECLARE, CREATE TABLE #t, the module header)
/// are parsed again on every keystroke, so their parses are cached by exact text. The statement at the cursor is parsed
/// with a placeholder and a different repair each time — its text never comes back — so it is not cached
/// (<c>cache: false</c>): before 2026-11-25 every repair attempt was kept, up to 4,096 ASTs of the statement being edited.
/// </summary>
static class StatementParser
{
    public sealed record Parsed(TSqlScript? Script, int ErrorCount, int FirstErrorOffset)
    {
        public bool Ok => Script != null && ErrorCount == 0;
        public TSqlStatement? First => Script?.Batches.Count > 0 && Script.Batches[0].Statements.Count > 0 ? Script.Batches[0].Statements[0] : null;
    }

    /// <summary>A text this long is parsed but not kept: an AST holds tens of times its text.</summary>
    internal const int MaxCachedText = 32 * 1024;

    /// <summary>All cached texts together (see <see cref="ParseCache"/> for what happens when it is reached).</summary>
    internal const long MaxCachedChars = 512 * 1024;

    const int MaxCachedEntries = 4096;

    /// <summary>An entry unused this long may make room for a new text (an edited-away declaration).</summary>
    internal static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(10);

    static readonly ParseCache Cache = new(MaxCachedEntries, MaxCachedChars, MaxCachedText, StaleAfter, () => Environment.TickCount64);
    [ThreadStatic] static TSqlParser? parser;

    internal static IEnumerable<string> CachedTexts => Cache.Texts;
    internal static long CachedChars => Cache.Chars;

    /// <summary>Empties the shared cache (tests that measure it: other tests' declarations, still in use, fill it).</summary>
    internal static void ClearCache() => Cache.Clear();

    /// <summary>
    /// lang.forget of a T-SQL document (memory audit 2026-11-27 N-S1): the cached declarations' trees were dropped only to
    /// make room for a newcomer, so they stayed after every tab closed. When no document is left
    /// (<paramref name="lastDocument"/>) the cache empties; otherwise entries unused for <see cref="StaleAfter"/> go.
    /// </summary>
    internal static void Release(bool lastDocument)
    {
        if (lastDocument) Cache.Clear();
        else Cache.SweepStale();
    }

    /// <summary>
    /// lang.forget of one document while others stay open (completion audit, low item: the closed document's
    /// declarations stayed until a later sweep or eviction). Drops the cached parses <paramref name="gone"/> asked for
    /// (<see cref="DocModel.ParsedTexts"/>) unless an open document's model asked for the same text. Reference lookups only:
    /// it runs on the RPC dispatcher when a tab closes (review 2026-12-08: searching every open document's text for each
    /// key could scan gigabytes). A text another tab holds but has not asked for since its last edit may go: that tab
    /// parses it again on its next request, a miss and never a wrong answer.
    /// </summary>
    internal static int ReleaseDocument(DocModel gone, IEnumerable<DocModel> open)
    {
        if (gone.ParsedTexts is not { IsEmpty: false } mine) return 0;
        var others = open.Where(m => !ReferenceEquals(m, gone) && m.ParsedTexts is { IsEmpty: false }).Select(m => m.ParsedTexts!).ToList();
        var drop = mine.Keys.Where(k => !others.Any(o => o.ContainsKey(k))).ToList();
        return Cache.Remove(drop);
    }

    /// <summary>
    /// Parses through the shared cache on behalf of <paramref name="owner"/>, which records the cache's own instance of
    /// the text when the cache holds it (review 2026-12-08: never a copy, nor a text the cache refused, so the record costs
    /// no text memory and is compared by reference).
    /// </summary>
    public static Parsed Parse(string text, DocModel owner)
    {
        // A request still running on a closed tab (Gemini review 2026-12-08): its parses would enter the cache after
        // lang.forget released the tab's, and nothing would release them before a sweep.
        if (owner.IsForgotten) return Parse(text, cache: null);
        var parsed = Parse(text, Cache);
        if (text.Length <= MaxCachedText && Cache.Stored(text) is { } key) owner.RecordParse(key);
        return parsed;
    }

    public static Parsed Parse(string text, bool cache = true) => Parse(text, cache ? Cache : null);

    internal static Parsed Parse(string text, ParseCache? cache)
    {
        if (cache != null && cache.TryGet(text, out var hit)) return hit;
        parser ??= TSqlParsing.NewParser();
        Parsed result;
        try
        {
            var script = TSqlParsing.ParseText(parser, text, out var errors) as TSqlScript;
            result = new Parsed(script, errors.Count, errors.Count > 0 ? errors[0].Offset : -1);
        }
        catch
        {
            // Not the text's answer (the deep-stack thread could not start, say): never cached, so the next keystroke tries again.
            return new Parsed(null, 1, 0);
        }
        cache?.Add(text, result);
        return result;
    }
}

/// <summary>
/// Parses by exact text, bounded by entry count and characters. When full, entries unused for <c>staleAfter</c> make
/// room; entries in use are never dropped for a newcomer, which is then not kept. Before 2026-11-25 a full cache was
/// cleared mid-request: when one keystroke's declarations add up to more than the budget, every keystroke cleared it
/// partway and the next started from the top again, so not one of them hit (review B#3). Now the ones admitted first
/// keep hitting. Mutations run under one lock so the character count stays exact.
/// </summary>
sealed class ParseCache(int maxEntries, long maxChars, int maxText, TimeSpan staleAfter, Func<long> clockMs)
{
    sealed class Entry(StatementParser.Parsed parsed, int chars, long now, string key)
    {
        public readonly StatementParser.Parsed Parsed = parsed;
        /// <summary>The text as stored: documents record this instance, so lang.forget compares references (O(1)).</summary>
        public readonly string Key = key;
        public readonly int Chars = chars;
        public long LastUsed = now;
    }

    readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    readonly object _gate = new();
    long _chars;
    // The earliest time an entry can have gone stale (under _gate): a full cache of entries in use is not walked again on
    // every miss before then — each miss scanned all 4,096 under the lock (review 2026-11-26). Uses only push it later.
    long _nextSweep = long.MinValue;
    int _sweeps;

    /// <summary>Walks of a full cache looking for stale entries (tests).</summary>
    public int Sweeps => Volatile.Read(ref _sweeps);

    public IEnumerable<string> Texts => _entries.Keys;
    public long Chars => Interlocked.Read(ref _chars);
    public int Count => _entries.Count;

    /// <summary>The stored instance of <paramref name="text"/>, or null when the cache does not hold it.</summary>
    public string? Stored(string text) => _entries.TryGetValue(text, out var e) ? e.Key : null;

    public bool TryGet(string text, out StatementParser.Parsed parsed)
    {
        if (_entries.TryGetValue(text, out var e))
        {
            Volatile.Write(ref e.LastUsed, clockMs());
            parsed = e.Parsed;
            return true;
        }
        parsed = null!;
        return false;
    }

    public void Add(string text, StatementParser.Parsed parsed)
    {
        if (text.Length > maxText) return;
        var now = clockMs();
        lock (_gate)
        {
            if (_entries.ContainsKey(text)) return;
            if (!Fits(text.Length))
            {
                if (now < _nextSweep) return;
                _sweeps++;
                var stale = (long)staleAfter.TotalMilliseconds;
                var cutoff = now - stale;
                var oldest = long.MaxValue;
                foreach (var (key, e) in _entries)
                {
                    var used = Volatile.Read(ref e.LastUsed);
                    if (used < cutoff && _entries.TryRemove(key, out _)) Interlocked.Add(ref _chars, -e.Chars);
                    else if (used < oldest) oldest = used;
                }
                // Dropped once unused for longer than staleAfter: the oldest kept one goes 1 ms past its mark.
                _nextSweep = oldest == long.MaxValue ? long.MinValue : oldest + stale + 1;
                if (!Fits(text.Length)) return;
            }
            if (_entries.TryAdd(text, new Entry(parsed, text.Length, now, text))) Interlocked.Add(ref _chars, text.Length);
        }
    }

    /// <summary>Drops every entry unused for longer than <c>staleAfter</c>; returns how many went.</summary>
    public int SweepStale()
    {
        var cutoff = clockMs() - (long)staleAfter.TotalMilliseconds;
        var removed = 0;
        lock (_gate)
        {
            foreach (var (key, e) in _entries)
                if (Volatile.Read(ref e.LastUsed) < cutoff && _entries.TryRemove(key, out _))
                {
                    Interlocked.Add(ref _chars, -e.Chars);
                    removed++;
                }
            _nextSweep = long.MinValue;
        }
        return removed;
    }

    /// <summary>
    /// Drops the entries stored under these instances (<see cref="Stored"/>); returns how many went. An entry for an equal
    /// text stored as another instance stays (OPEN-ITEMS 2026-12-08: a closed tab whose recorded instance was swept and
    /// parsed again by another tab dropped that tab's entry).
    /// </summary>
    public int Remove(IEnumerable<string> texts)
    {
        var removed = 0;
        lock (_gate)
        {
            foreach (var key in texts)
                if (_entries.TryGetValue(key, out var e) && ReferenceEquals(e.Key, key) && _entries.TryRemove(new KeyValuePair<string, Entry>(key, e)))
                {
                    Interlocked.Add(ref _chars, -e.Chars);
                    removed++;
                }
            _nextSweep = long.MinValue;
        }
        return removed;
    }

    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
            Interlocked.Exchange(ref _chars, 0);
            _nextSweep = long.MinValue;
        }
    }

    bool Fits(int length) => _entries.Count < maxEntries && Interlocked.Read(ref _chars) + length <= maxChars;
}
