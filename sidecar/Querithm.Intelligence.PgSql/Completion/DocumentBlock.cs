using System.Runtime.InteropServices;

namespace Querithm.Intelligence.PgSql.Completion;

/// <summary>
/// A run of a document's statements, about <see cref="MinChars"/> characters long, that can be read on its own
/// (<see cref="PgCompletionRules.StartState"/>): its tokens, its statements and what was read from them (the script's table
/// changes, the schema switches), all at offsets and lines counted from the block's start. It never changes, so the versions
/// of a document share the blocks an edit left alone, and a keystroke moves none of their tokens (§14 #5g: copying them was
/// 87 % of a keystroke at the top of a 2 MB script).
/// </summary>
sealed class DocumentBlock
{
    /// <summary>
    /// A block ends at the first statement this far from its start that can be read from. An edit reads about four blocks again
    /// and lists them all anew, so both stay small: about 1,000 blocks in a 2 MB script.
    /// </summary>
    internal const int MinChars = 2_048;

    readonly PgToken[] _raw;
    readonly Statement[] _statements;

    /// <summary>The texts that would change a token of the block if one followed (<see cref="PgCompletionRules.ClosedBy"/>); null for none.</summary>
    public string[]? ClosedBy { get; }

    /// <summary>A token of the block may start a client's command (<see cref="ClientLines.IsBackslash"/>).</summary>
    public bool HasBackslash { get; }

    /// <summary>
    /// A statement as a dialect's splitter gave it: <see cref="Count"/> tokens of the block from <see cref="First"/> on, then
    /// <see cref="Rest"/>: the ';' a dialect adds, or every token from the first one that is not the block's own.
    /// </summary>
    readonly record struct Statement(int First, int Count, PgToken[]? Rest, int FirstCode, bool StartsUnit, string? State);

    DocumentBlock(PgToken[] raw, Statement[] statements, PgCompletionRules rules)
    {
        _raw = raw;
        _statements = statements;
        if (rules.ClosedBy is { } closedBy && raw.Select((_, i) => closedBy(raw, i)).OfType<string>().Distinct().ToArray() is { Length: > 0 } texts) ClosedBy = texts;
        HasBackslash = rules.Client is ClientSyntax.Psql or ClientSyntax.MySql && Array.Exists(raw, ClientLines.IsBackslash);
    }

    public ReadOnlySpan<PgToken> Raw => _raw;

    public int Statements => _statements.Length;

    public bool StartsUnit(int statement) => _statements[statement].StartsUnit;

    /// <summary>What the splitter knows where the statement starts (<see cref="PgCompletionRules.StartState"/>).</summary>
    public string? State(int statement) => _statements[statement].State;

    /// <summary>Where the statement's first token that is no trivia starts, from the block's start; -1 when it has none.</summary>
    public int FirstCode(int statement) => _statements[statement].FirstCode;

    public int StatementLength(int statement) => _statements[statement].Count + (_statements[statement].Rest?.Length ?? 0);

    public PgToken StatementToken(int statement, int token)
    {
        ref readonly var s = ref _statements[statement];
        return token < s.Count ? _raw[s.First + token] : s.Rest![token - s.Count];
    }

    /// <summary>The statement's tokens, moved by <paramref name="offset"/> and <paramref name="line"/>, in <paramref name="into"/> (cleared first).</summary>
    public void Read(int statement, int offset, int line, List<PgToken> into)
    {
        ref readonly var s = ref _statements[statement];
        into.Clear();
        CollectionsMarshal.SetCount(into, s.Count + (s.Rest?.Length ?? 0));
        var to = CollectionsMarshal.AsSpan(into);
        _raw.AsSpan(s.First, s.Count).CopyTo(to);
        s.Rest?.CopyTo(to[s.Count..]);
        if (offset == 0 && line == 0) return;
        foreach (ref var t in to) t = Moved(t, offset, line);
    }

    /// <summary>
    /// A token moved; one a dialect made up (line 0, MySQL's ';' after a statement) keeps line 0. Completion asks a line only
    /// for that 0: the others are as exact as the dialect's tokenizer and splitter count them, which is not every newline.
    /// </summary>
    internal static PgToken Moved(PgToken t, int offset, int line) => new(t.Kind, t.Offset + offset, t.Length, t.Line == 0 ? 0 : t.Line + line, t.Text);

    // ------------------------------------------------------------------------------------------------------ building

    /// <summary>How a statement starts: a unit of its own (<see cref="PgCompletionRules.StartsUnit"/>), and in which state.</summary>
    internal readonly record struct Start(bool Unit, string? State);

    /// <summary>A document's blocks in text order, with where each starts and the line before it (lines count from 1 in a block too).</summary>
    internal sealed class Layout(int capacity)
    {
        public readonly List<DocumentBlock> Blocks = new(capacity);
        public readonly List<int> Offsets = new(capacity);
        public readonly List<int> Lines = new(capacity);

        public void Add(DocumentBlock block, int offset, int line)
        {
            Blocks.Add(block);
            Offsets.Add(offset);
            Lines.Add(line);
        }
    }

    /// <summary>
    /// Adds the blocks of the text from <paramref name="start"/> to <paramref name="end"/>: the first <paramref name="rawEnd"/>
    /// tokens and <paramref name="statementEnd"/> statements, at their offsets in the whole text. A block starts only with a
    /// statement the text can be read from, where a token starts too.
    /// </summary>
    public static void Cut(List<PgToken> raw, int rawEnd, List<List<PgToken>> statements, int statementEnd, Start[] starts, int start, int end, PgCompletionRules rules, Layout to)
    {
        var texts = new Texts();
        int blockStart = start, firstRaw = 0, first = 0;
        for (var k = 1; k <= statementEnd; k++)
        {
            Tier2Cancellation.Check(k);
            var (at, r) = (end, rawEnd);
            if (k < statementEnd)
            {
                if (starts[k].State == null || statements[k].Count == 0) continue;
                at = statements[k][0].Offset;
                if (at - blockStart < MinChars || end - at < MinChars / 2) continue;
                r = FirstAtOrAfter(raw, at, firstRaw, rawEnd);
                if (r >= rawEnd || raw[r].Offset != at) continue;
            }
            Add(r, k);
            (blockStart, firstRaw, first) = (at, r, k);
        }
        if (statementEnd == 0) Add(rawEnd, 0); // comments only

        void Add(int r, int k)
        {
            var line = firstRaw < r ? raw[firstRaw].Line - 1 : 0;
            to.Add(Make(raw, firstRaw, r, statements, first, k, starts, blockStart, line, rules, texts), blockStart, line);
        }
    }

    static DocumentBlock Make(List<PgToken> raw, int rawFrom, int rawTo, List<List<PgToken>> statements, int from, int to, Start[] starts, int start, int line, PgCompletionRules rules, Texts texts)
    {
        var all = CollectionsMarshal.AsSpan(raw)[rawFrom..rawTo];
        var tokens = new PgToken[all.Length];
        Keep(all, tokens);
        var list = new Statement[to - from];
        for (var k = from; k < to; k++)
        {
            var st = CollectionsMarshal.AsSpan(statements[k]);
            var firstCode = -1;
            foreach (ref readonly var t in st)
                if (!t.IsTrivia) { firstCode = t.Offset - start; break; }
            // The splitters hand out runs of the document's tokens: kept as a range, not twice.
            var at = st.Length > 0 ? FirstAtOrAfter(raw, st[0].Offset, rawFrom, rawTo) - rawFrom : all.Length;
            var n = 0;
            for (; n < st.Length && at + n < all.Length && Equal(all[at + n], st[n]); n++) Tier2Cancellation.Check(n);
            PgToken[]? rest = null;
            if (n < st.Length) Keep(st[n..], rest = new PgToken[st.Length - n]);
            list[k - from] = new Statement(n > 0 ? at : 0, n, rest, firstCode, starts[k].Unit, starts[k].State);
        }
        return new DocumentBlock(tokens, list, rules);

        void Keep(ReadOnlySpan<PgToken> read, PgToken[] kept)
        {
            for (var i = 0; i < kept.Length; i++)
            {
                Tier2Cancellation.Check(i);
                ref readonly var t = ref read[i];
                kept[i] = new PgToken(t.Kind, t.Offset - start, t.Length, t.Line == 0 ? 0 : t.Line - line, texts.One(t.Text));
            }
        }
    }

    /// <summary>The same token; most are, down to their string (a splitter hands on what the tokenizer made).</summary>
    static bool Equal(in PgToken a, in PgToken b) =>
        a.Offset == b.Offset && a.Length == b.Length && a.Kind == b.Kind && a.Line == b.Line && string.Equals(a.Text, b.Text, StringComparison.Ordinal);

    /// <summary>The first index in [lo, hi) whose token starts at or after <paramref name="offset"/>, or hi.</summary>
    static int FirstAtOrAfter(List<PgToken> tokens, int offset, int lo, int hi)
    {
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if (tokens[mid].Offset < offset) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    /// <summary>
    /// One string for the equal token texts of a read: the tokenizers make one per token, and a script repeats its spaces,
    /// punctuation and names. A table of fixed size; a text it has no room for keeps its own string.
    /// </summary>
    sealed class Texts
    {
        readonly string?[] _kept = new string?[1_024];

        public string One(string s)
        {
            if (s.Length is 0 or > 32) return s;
            var hash = (uint)(s[0] + 31 * s[^1] + 961 * s[s.Length / 2] + 29_791 * s.Length);
            ref var slot = ref _kept[(hash * 2_654_435_761u) >> 22];
            if (slot is { } kept && string.Equals(kept, s, StringComparison.Ordinal)) return kept;
            return slot = s;
        }
    }

    // ------------------------------------------------------------------------------------- what is read from the statements

    /// <summary>What one scan found in the block (<see cref="Facts{T}"/>), in a chain: one scan or two read a document.</summary>
    sealed record Found(string Key, object List, Found? Next);

    Found? _found;

    /// <summary>
    /// What <paramref name="read"/> finds in each statement: a value and the offset it stands at, from the block's start. Read
    /// once per <paramref name="key"/> for as long as the block lives.
    /// </summary>
    public List<(int At, T Value)> Facts<T>(string key, Func<List<PgToken>, bool, (int At, T Value)?> read)
    {
        for (var f = Volatile.Read(ref _found); f != null; f = f.Next)
            if (f.Key == key) return (List<(int, T)>)f.List;
        List<(int At, T Value)>? list = null;
        var tokens = new List<PgToken>();
        for (var k = 0; k < _statements.Length; k++)
        {
            Tier2Cancellation.Check(k);
            Read(k, 0, 0, tokens);
            if (read(tokens, _statements[k].StartsUnit) is { } fact) (list ??= []).Add(fact);
        }
        list ??= None<T>.List;
        // Two requests may read a block at the same time: both lists say the same, and either may be the one found later.
        for (var head = Volatile.Read(ref _found); ;)
        {
            var was = Interlocked.CompareExchange(ref _found, new Found(key, list, head), head);
            if (ReferenceEquals(was, head)) return list;
            head = was;
        }
    }

    /// <summary>The list of a block without facts (most have none), never written to.</summary>
    static class None<T>
    {
        public static readonly List<(int At, T Value)> List = [];
    }

    List<ScriptTable>? _tables;

    /// <summary>The table changes written in the block (<see cref="PgDocument.ScriptTables"/>), at offsets from its start.</summary>
    public List<ScriptTable> Tables(PgCompletionRules rules)
    {
        if (Volatile.Read(ref _tables) is { } known) return known;
        var read = PgDocument.ReadTables(this, rules);
        return Interlocked.CompareExchange(ref _tables, read, null) ?? read;
    }
}
