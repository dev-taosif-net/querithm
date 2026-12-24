using System.Collections.Concurrent;
using Querithm.Contract.Providers;

namespace Querithm.Intelligence.Cassandra;

/// <summary>
/// From where the statement at the cursor can be read, without the whole script before it. Completion runs while the user
/// types, and all it takes from the script above is that no string, comment or batch is open and which keyspace the last
/// <c>USE</c> named. Both are remembered per document at places where a request of the script had ended, and the next
/// completion reads on from the last of them that the edit left alone.
/// <para>
/// CQL's lexer never looks at what stands before a token, so a text read from such a place gives the tokens it gives as part
/// of the whole. A place counts only while the text up to what closed its request is the same, and for a cursor behind that:
/// between a last word and its ';' the statement can still go on, and <c>APPLY BATCH</c> with an x typed after it ends no batch.
/// </para>
/// </summary>
internal sealed class CqlHead
{
    /// <summary>The end of a request, from where the text is read on.</summary>
    /// <param name="ClosedAt">Behind what closes it (<see cref="CqlPart.ClosedAt"/>).</param>
    /// <param name="Keyspace">The one in force after it; null: the tab's.</param>
    internal readonly record struct Place(int Offset, int ClosedAt, string? Keyspace);

    /// <summary>How far two places lie apart at least; a completion reads about this much text and its own statement.</summary>
    internal const int Apart = 4_000;

    static readonly ConcurrentDictionary<string, (string Text, Place[] Places)> Cache = new(StringComparer.Ordinal);

    readonly string _docId, _text;
    readonly Place[] _places;
    readonly bool _known;

    /// <summary>Where to read from; the start of the text when nothing is known.</summary>
    public Place From { get; }

    public CqlHead(string docId, string text, int offset)
    {
        (_docId, _text, _places) = (docId, text, []);
        if (Cache.TryGetValue(docId, out var last))
        {
            _known = ReferenceEquals(last.Text, text);
            var same = _known ? text.Length : last.Text.AsSpan().CommonPrefixLength(text);
            _places = [.. last.Places.TakeWhile(p => p.ClosedAt <= same)];
        }
        From = _places.LastOrDefault(p => p.ClosedAt <= offset);
    }

    /// <summary>Remembers the requests that ended in the text read from <see cref="From"/> on, in their order.</summary>
    public void Keep(IEnumerable<Place> ended)
    {
        var at = _places.Length > 0 ? _places[^1].Offset : 0;
        var more = new List<Place>();
        foreach (var p in ended)
        {
            // Behind it a ';' or a blank, which begins a token of its own and is never the end of the one before.
            if (p.Offset - at < Apart || p.ClosedAt > _text.Length || _text[p.Offset] != ';' && !CqlTokenizer.IsSpace(_text[p.Offset])) continue;
            more.Add(p);
            at = p.Offset;
        }
        if (more.Count == 0 && _known) return;
        if (more.Count + _places.Length == 0)
        {
            Forget(_docId); // nothing of the text it was kept for is left
            return;
        }
        if (Cache.Count > 64) Cache.Clear();
        Cache[_docId] = (_text, [.. _places, .. more]);
        CacheBudget.Trim(Cache, _docId, e => e.Text.Length);
    }

    public static void Forget(string docId) => Cache.TryRemove(docId, out _);

    internal static bool Holds(string docId) => Cache.ContainsKey(docId);
}
