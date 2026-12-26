using System.Collections.Concurrent;
using Querithm.Contract.Providers;
using Querithm.Intelligence.PgSql;

namespace Querithm.Intelligence.Cassandra;

/// <summary>
/// Where a script's statements stand, and what they do to names: all a check needs of the statements it does not check again.
/// Kept per document, request by request, at places relative to the request; after an edit only the requests it touched are
/// read, the ones before and behind it stay (CQL's lexer never looks at what stands before a token, and a request leaves
/// nothing open for the next one).
/// </summary>
internal sealed class CqlOutline
{
    /// <summary>One statement, a batch's included, at offsets from its request's start.</summary>
    /// <param name="Reach">The last place where a cursor still types it: its end when a ';' closes it, else what stands before the next statement or the end of the batch.</param>
    /// <param name="Rows">A statement about the rows of one table, with no other statement run into it: one that is checked.</param>
    /// <param name="Refused">The server's lexer takes offence in it, or behind it before what ends it.</param>
    /// <param name="Closed">Its ';' is there.</param>
    /// <param name="Uses">The keyspace a USE names, for what follows.</param>
    internal readonly record struct Piece(int Start, int End, int Reach, bool Rows, bool Refused, bool Closed, string? Uses);

    /// <summary>One request and the blanks before it. Its ';' begins the next one: a request ends where its last word does.</summary>
    /// <param name="ClosedAt">Behind what closes it (<see cref="CqlPart.ClosedAt"/>): while the text before this is the same, the request is.</param>
    /// <param name="Made">The names its DDL mentions, a keyspace's too.</param>
    /// <param name="Keyspaces">Those its other statements name before a '.'.</param>
    internal sealed record Request(int Length, int ClosedAt, Piece[] Pieces, string[] Made, string[] Keyspaces);

    static readonly ConcurrentDictionary<string, CqlOutline> Cache = new(StringComparer.Ordinal);

    readonly string _text;
    readonly bool _whole;

    /// <summary>Every one but the last has ended; the last is what follows them, and may be empty.</summary>
    public IReadOnlyList<Request> Requests { get; }

    /// <param name="whole">False when the time ran out: the last request is all that was not read, and says nothing.</param>
    CqlOutline(string text, List<Request> requests, bool whole) => (_text, Requests, _whole) = (text, requests, whole);

    public static CqlOutline Of(string docId, string text, int piece = CqlScript.Piece)
    {
        Cache.TryGetValue(docId, out var known);
        if (known is { _whole: true } && string.Equals(known._text, text, StringComparison.Ordinal)) return known;
        var requests = new List<Request>();
        if (known == null) ReadOn(docId, text, 0, requests, piece);
        else Edited(docId, known, text, requests, piece);
        var outline = new CqlOutline(text, requests, true);
        if (text.Length < CqlHead.Apart)
        {
            if (known != null) Forget(docId); // so short a text is read whole each time
            return outline;
        }
        Keep(docId, outline);
        return outline;
    }

    static void Keep(string docId, CqlOutline outline)
    {
        if (Cache.Count > 64) Cache.Clear();
        Cache[docId] = outline;
        CacheBudget.Trim(Cache, docId, o => o._text.Length);
    }

    public static void Forget(string docId) => Cache.TryRemove(docId, out _);

    internal static bool Holds(string docId) => Cache.ContainsKey(docId);

    /// <summary>Adds the requests from <paramref name="from"/> to the end, piece by piece. When the time runs out, what was read is kept for the next request.</summary>
    static void ReadOn(string docId, string text, int from, List<Request> into, int piece)
    {
        try
        {
            var size = piece;
            while (text.Length - from > size)
            {
                var n = into.Count;
                if (!Read(text, from, from + size, into, piece: true)) size *= 2; // one request, longer than that
                else size = piece;
                for (; n < into.Count; n++) from += into[n].Length;
            }
            Read(text, from, text.Length, into);
        }
        catch (OperationCanceledException) when (into.Count > 0)
        {
            var read = into.Sum(r => r.Length);
            Keep(docId, new CqlOutline(text, [.. into, new Request(text.Length - read, text.Length - read + 1, [], [], [])], false));
            throw;
        }
    }

    static void Edited(string docId, CqlOutline known, string text, List<Request> requests, int piece)
    {
        var (old, before) = (known.Requests, known._text);
        // The requests that were closed before the edit: what is typed between a last word and its ';' belongs to that request.
        var same = before.AsSpan().CommonPrefixLength(text);
        var (at, k) = (0, 0);
        for (; k < old.Count - 1 && at + old[k].ClosedAt <= same; k++)
        {
            requests.Add(old[k]);
            at += old[k].Length;
        }
        var tail = SameEnd(before, text, Math.Min(before.Length, text.Length) - same);
        // Then the first request that starts behind the edit stays, and all after it, when nothing is left open before it: a
        // quote typed takes the next requests in, so the end is looked for further down, twice as far each time.
        var start = at;
        var close = 1;
        void Skip()
        {
            close = old[k].ClosedAt - old[k].Length;
            start += old[k++].Length;
        }
        do Skip(); while (k < old.Count && start < before.Length - tail);
        for (var by = 1; k < old.Count; by *= 2)
        {
            if (Read(text, at, start + text.Length - before.Length, requests, close))
            {
                requests.AddRange(old.Skip(k));
                if (known._whole) return;
                var unread = requests[^1].Length;
                requests.RemoveAt(requests.Count - 1);
                ReadOn(docId, text, text.Length - unread, requests, piece);
                return;
            }
            for (var n = 0; n < by && k < old.Count; n++) Skip();
        }
        ReadOn(docId, text, at, requests, piece);
    }

    static int SameEnd(string a, string b, int most)
    {
        var n = 0;
        while (n < most && a[a.Length - 1 - n] == b[b.Length - 1 - n]) n++;
        return n;
    }

    /// <summary>Whether a request may be cut here: a ';' or a blank begins a token of its own and never goes on with the one before.</summary>
    static bool IsCut(string text, int at) => text[at] == ';' || CqlTokenizer.IsSpace(text[at]);

    /// <summary>
    /// Adds the requests of the text from <paramref name="from"/> to <paramref name="to"/>. With <paramref name="close"/> the
    /// next one starts at <paramref name="to"/>: nothing is added, and false returned, when something is still open there.
    /// </summary>
    /// <param name="close">
    /// How far behind <paramref name="to"/> what closed the request before it ended. When that was a ';', only blanks and
    /// comments stand before it, and it closes the last statement read here as well.
    /// </param>
    /// <param name="piece">The text goes on behind <paramref name="to"/>, which may be anywhere: only the requests that have ended before it are added, and false is returned when there is none.</param>
    static bool Read(string text, int from, int to, List<Request> into, int close = 0, bool piece = false)
    {
        var more = close > 0;
        var errors = new List<CqlLexError>();
        var tokens = CqlTokenizer.Tokenize(text[from..to], errors);
        var parts = piece ? CqlScript.Whole(tokens) : CqlScript.Split(tokens);
        if (more)
        {
            if (tokens.Count > 0 && (CqlTokenizer.IsUnclosed(tokens[^1]) || tokens[^1] is { Kind: PgTokenKind.Comment } t && t.Text[1] != '*')) return false;
            if (parts.Count > 0 && !parts[^1].Closed && (parts[^1].Batch || text[to + close - 1] != ';')) return false;
        }
        var (start, error) = (0, 0);
        var (pieces, made, keyspaces) = (new List<Piece>(), new List<string>(), new List<string>());
        void Finish(int end, int closedAt)
        {
            into.Add(new Request(end - start, closedAt - start, [.. pieces], [.. made], [.. keyspaces]));
            start = end;
            pieces.Clear(); made.Clear(); keyspaces.Clear();
        }
        for (var i = 0; i < parts.Count; i++)
        {
            Tier2Cancellation.Check(i);
            var (part, k) = (parts[i], 0);
            // With `more`, the ';' of a last one without its own stands behind `to`.
            var closedAt = part.Closed ? part.ClosedAt : more ? to - from + close : 0;
            foreach (var code in CqlScript.Statements(part).SelectMany(CqlScript.AtLineStarts))
            {
                var (offset, end) = (code[0].Offset, code[^1].Offset + code[^1].Length);
                while (k < part.Code.Count && part.Code[k].Offset < end) k++;
                // What stands behind it: a batch keeps the ';' between its statements, any other request has it at its close.
                var next = k < part.Code.Count ? part.Code[k] : default(PgToken?);
                var closed = next == null ? closedAt > 0 && !part.Batch : next.Value is { Kind: PgTokenKind.Punct, Text: ";" };
                var until = next?.Offset ?? (closed ? closedAt - 1 : to - from);
                while (error < errors.Count && errors[error].Offset < offset) error++;
                // Behind the last error the list has room for, only the statement's own text can tell.
                var refused = error < errors.Count ? errors[error].Offset < until : errors.Count >= CqlTokenizer.MaxErrors && IsRefused(text[(from + offset)..(from + until)]);
                pieces.Add(new Piece(offset - start, end - start, (closed ? end : next != null ? until - 1 : until) - start, IsRows(code), refused, closed, Names(code, made, keyspaces)));
            }
            if (closedAt > 0 && from + part.End < text.Length && IsCut(text, from + part.End)) Finish(part.End, closedAt);
        }
        if (piece) return start > 0;
        if (!more || start < to - from) Finish(to - from, to - from + Math.Max(close, 1));
        return true;
    }

    static bool IsRefused(string statement)
    {
        var errors = new List<CqlLexError>();
        CqlTokenizer.Tokenize(statement, errors);
        return errors.Count > 0;
    }

    /// <summary>What a statement makes, changes or drops, and the keyspaces it reads from; the keyspace a USE names is returned.</summary>
    static string? Names(IReadOnlyList<PgToken> code, List<string> made, List<string> keyspaces)
    {
        if (code[0].Is("USE")) return CqlStatement.Read(code).Object?.Name.Name;
        if (code[0].Is("CREATE") || code[0].Is("ALTER") || code[0].Is("DROP"))
        {
            var s = CqlStatement.Read(code);
            foreach (var name in new[] { s.Object?.Name, s.Table?.Name })
                if (name is { } n) made.Add(n.Name);
            return null;
        }
        for (var k = 1; k + 1 < code.Count; k++)
            if (code[k + 1].Text == "." && CqlKeywords.IsName(code[k]) && (code[k - 1].Is("FROM") || code[k - 1].Is("INTO") || code[k - 1].Is("UPDATE") || code[k - 1].Is("TRUNCATE") || code[k - 1].Is("TABLE")))
                keyspaces.Add(CqlTokenizer.NameOf(code[k]));
        return null;
    }

    static bool IsRows(IReadOnlyList<PgToken> code)
    {
        if (!(code[0].Is("SELECT") || code[0].Is("INSERT") || code[0].Is("UPDATE") || code[0].Is("DELETE") || code[0].Is("TRUNCATE"))) return false;
        for (var i = 1; i < code.Count; i++)
            if (CqlScript.StartsStatement(code[i])) return false;
        return true;
    }
}
