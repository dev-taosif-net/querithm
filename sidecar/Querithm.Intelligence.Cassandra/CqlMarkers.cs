using Querithm.Intelligence.PgSql;

namespace Querithm.Intelligence.Cassandra;

/// <summary>One bind marker: <c>?</c> (no name), or <c>:name</c> with the name as the server knows it (folded unless quoted).</summary>
/// <param name="Offset">Where the '?' or ':' stands.</param>
/// <param name="Length">Up to the end of the name; blanks and comments between ':' and the name are part of it.</param>
public readonly record struct CqlMarker(string? Name, int Offset, int Length);

/// <summary>
/// The bind markers of a text, in order (plan §10.4). A ':' is a marker's only where a value can start: inside <c>{ … }</c>
/// the first ':' after an entry's key is the separator, so <c>{'k':now()}</c> has no marker, and <c>{'k'::v}</c> and
/// <c>{:k : :v}</c> have theirs. A reserved word or a digit after the ':' names none (<c>:select</c>, <c>:1</c>).
/// </summary>
public static class CqlMarkers
{
    /// <summary>One open bracket. In a map or type literal, whether the entry's ':' was read and whether a value just ended.</summary>
    struct Level(char bracket, int at)
    {
        public readonly char Bracket = bracket;
        /// <summary>The bracket's own place among the code tokens.</summary>
        public readonly int At = at;
        public bool Separated;
        public bool ValueEnded;
        /// <summary>Another '(' was opened inside: the group is no type.</summary>
        public bool HasGroup;
    }

    public static IReadOnlyList<CqlMarker> Find(string text) => Find(CqlTokenizer.Tokenize(text));

    internal static List<CqlMarker> Find(IReadOnlyList<PgToken> tokens)
    {
        var code = tokens.Where(t => !t.IsTrivia).ToList();
        var found = new List<CqlMarker>();
        var levels = new Stack<Level>();
        var top = new Level(' ', -1);
        for (var i = 0; i < code.Count; i++)
        {
            Tier2Cancellation.Check(i);
            var t = code[i];
            var ends = true; // the token ends a value
            if (t.Kind == PgTokenKind.Param) found.Add(new CqlMarker(null, t.Offset, t.Length));
            else if (t.Kind == PgTokenKind.Punct)
            {
                switch (t.Text[0])
                {
                    case '(' or '[' or '{':
                        if (t.Text[0] == '(') top.HasGroup = true;
                        levels.Push(top);
                        top = new Level(t.Text[0], i);
                        continue;
                    case ')' or ']' or '}':
                        if (levels.Count == 0) break;
                        var cast = t.Text[0] == ')' && top.Bracket == '(' && !top.HasGroup && IsCast(code, top.At, i);
                        top = levels.Pop();
                        ends = !cast; // (int) :v — the value the cast is for is still to come
                        break;
                    case ':':
                        if (top is { Bracket: '{', ValueEnded: true, Separated: false }) { top.Separated = true; ends = false; }
                        else if (i + 1 < code.Count && CqlKeywords.IsName(code[i + 1]) && code[i + 1].Text != "\"\"")
                        {
                            var name = code[++i];
                            found.Add(new CqlMarker(CqlTokenizer.NameOf(name), t.Offset, name.Offset + name.Length - t.Offset));
                        }
                        break;
                    case ',':
                        top.Separated = false;
                        ends = false;
                        break;
                    default:
                        ends = false;
                        break;
                }
            }
            else if (t.Kind == PgTokenKind.Operator) ends = false;
            top.ValueEnded = ends;
        }
        return found;
    }

    /// <summary>
    /// <c>(int)</c>, <c>(frozen&lt;list&lt;text&gt;&gt;)</c> before a value: a group that starts with a name, is not a call's and
    /// holds no other group. A constant word starts a tuple instead: <c>(null, 1)</c>.
    /// </summary>
    static bool IsCast(List<PgToken> code, int open, int close) =>
        close > open + 1 && CqlKeywords.IsName(code[open + 1]) && !(open > 0 && (CqlKeywords.IsName(code[open - 1]) || code[open - 1].Is("TOKEN")));
}
