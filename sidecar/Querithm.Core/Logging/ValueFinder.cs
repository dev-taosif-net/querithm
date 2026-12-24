namespace Querithm.Core.Logging;

/// <summary>
/// Finds many values in a text in one pass, in any case (Aho–Corasick): the time grows with the length of the text and of the values,
/// not with their product. A letter outside the basic plane is found in its own case only.
/// </summary>
internal sealed class ValueFinder
{
    /// <summary>The trie of the values: (node, next character) → node. Node 0 is its root.</summary>
    readonly Dictionary<long, int> _next = [];
    /// <summary>Per node, the node of the longest end of its text that another value begins with.</summary>
    readonly List<int> _fallback = [0];
    /// <summary>Per node, the length of the longest value that its text ends with; 0 when there is none.</summary>
    readonly List<int> _longest = [0];

    public ValueFinder(IEnumerable<string> values)
    {
        // One character of every value, then the next one: a node's fallback is shorter than the node, so it is there already.
        var open = values.Where(v => v.Length > 0).Select(v => (Text: v, Node: 0)).ToList();
        for (var depth = 0; open.Count > 0; depth++)
        {
            var longer = 0;
            for (var i = 0; i < open.Count; i++)
            {
                var (text, parent) = open[i];
                var c = char.ToUpperInvariant(text[depth]);
                if (!_next.TryGetValue(Key(parent, c), out var node))
                {
                    node = _longest.Count;
                    var fallback = parent == 0 ? 0 : Step(_fallback[parent], c);
                    _next.Add(Key(parent, c), node);
                    _fallback.Add(fallback);
                    _longest.Add(_longest[fallback]);
                }
                if (text.Length == depth + 1) _longest[node] = depth + 1;
                else open[longer++] = (text, node);
            }
            open.RemoveRange(longer, open.Count - longer);
        }
    }

    /// <summary>Where the values stand, from the first to the last; those that overlap are one place.</summary>
    public List<(int From, int To)> Places(string text)
    {
        var places = new List<(int From, int To)>();
        var node = 0;
        for (var i = 0; i < text.Length; i++)
        {
            node = Step(node, char.ToUpperInvariant(text[i]));
            if (_longest[node] == 0) continue;
            var from = i + 1 - _longest[node];
            for (; places.Count > 0 && places[^1].To > from; places.RemoveAt(places.Count - 1)) from = Math.Min(from, places[^1].From);
            places.Add((from, i + 1));
        }
        return places;
    }

    int Step(int node, char c)
    {
        int next;
        while (!_next.TryGetValue(Key(node, c), out next) && node != 0) node = _fallback[node];
        return next;
    }

    static long Key(int node, char c) => ((long)node << 16) | c;
}
