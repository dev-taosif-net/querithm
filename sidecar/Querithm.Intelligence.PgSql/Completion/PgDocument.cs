using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Querithm.Contract;
using Querithm.Contract.Providers;

namespace Querithm.Intelligence.PgSql.Completion;

/// <summary>A non-trivia token with its offset in the whole document (dollar-quoted bodies are tokenized in place).</summary>
readonly record struct Tok(PgTokenKind Kind, int Offset, int Length, string Text)
{
    public int End => Offset + Length;
    public bool IsIdent => Kind is PgTokenKind.Word or PgTokenKind.QuotedIdent;
    /// <summary>The identifier as the dialect resolves it: quoted is exact; unquoted folds to lower case on PostgreSQL.</summary>
    public string Name => Kind == PgTokenKind.QuotedIdent ? PgIdent.Unquote(Text) : PgCompletionRules.Current.FoldsUnquoted ? PgCompletionRules.Current.Fold(Text) : Text;
    public bool Is(string word) => Kind == PgTokenKind.Word && string.Equals(Text, word, StringComparison.OrdinalIgnoreCase);
    public bool IsP(string p) => Kind is PgTokenKind.Punct or PgTokenKind.Operator && Text == p;
    /// <summary>Oracle's database link after an object name (`emp@remote`), as OracleCompletion.ToPg passes it on.</summary>
    public bool IsDbLink => Kind == PgTokenKind.Operator && Text.Length > 1 && Text[0] == '@' && (char.IsLetter(Text[1]) || Text[1] is '"' or '_');
}

/// <summary>Identifier quoting the way the dialect reads names back (PostgreSQL: reserved words and anything not lower case get quotes).</summary>
static class PgIdent
{
    public static string Unquote(string t) => PgCompletionRules.Current.Unquote(t);

    public static string UnquoteDoubleQuoted(string t) =>
        t.Length >= 2 && t[^1] == '"' ? t[1..^1].Replace("\"\"", "\"") : t.TrimStart('"').Replace("\"\"", "\"");

    public static string Quote(string s) => PgCompletionRules.Current.Quote(s);
}

/// <summary>
/// One document's tokens and statements, cached per docId while the text is unchanged, in blocks at offsets of their own
/// (<see cref="DocumentBlock"/>) that the document's next version shares. Nothing here ever throws on malformed text.
/// </summary>
sealed class PgDocument
{
    static readonly ConcurrentDictionary<string, PgDocument> Cache = new(StringComparer.Ordinal);

    public PgCompletionRules Rules { get; }

    public string Text { get; }

    /// <summary>The blocks in text order (never none); for each, where it starts, the line before it, and the tokens and statements before it.</summary>
    readonly DocumentBlock[] _blocks;
    readonly int[] _offsets;
    readonly int[] _lines;
    readonly int[] _firstRaw;
    readonly int[] _firstStatement;

    /// <summary>The document's tokens, at their offsets in the whole text.</summary>
    public IReadOnlyList<PgToken> Raw { get; }

    /// <summary>
    /// The outer statements, split once per document: re-splitting a 10,000-statement script on every completion call cost
    /// 162 ms of a 182 ms median (Stopwatch profile, bench #5.sqlite, 2026-10-31). Each is a list made when it is asked
    /// for: what reads them all keeps its answers with the blocks (<see cref="Facts{T}"/>).
    /// </summary>
    public IReadOnlyList<List<PgToken>> Statements { get; }

    static T Publish<T>(ref T? field, T value) where T : class => Interlocked.CompareExchange(ref field, value, null) ?? value;

    PgDocument(string text, PgCompletionRules rules) : this(text, rules, ReadWhole(text, rules)) { }

    PgDocument(string text, PgCompletionRules rules, DocumentBlock.Layout layout)
    {
        Text = text;
        Rules = rules;
        _blocks = [.. layout.Blocks];
        _offsets = [.. layout.Offsets];
        _lines = [.. layout.Lines];
        _firstRaw = new int[_blocks.Length];
        _firstStatement = new int[_blocks.Length];
        int raw = 0, statements = 0;
        for (var b = 0; b < _blocks.Length; b++)
        {
            (_firstRaw[b], _firstStatement[b]) = (raw, statements);
            raw += _blocks[b].Raw.Length;
            statements += _blocks[b].Statements;
        }
        Raw = new RawView(this, raw);
        Statements = new StatementView(this, statements);
    }

    static DocumentBlock.Layout ReadWhole(string text, PgCompletionRules rules)
    {
        var raw = rules.Tokenize(text);
        var statements = rules.Statements(text, raw);
        var layout = new DocumentBlock.Layout(text.Length / DocumentBlock.MinChars + 1);
        DocumentBlock.Cut(raw, raw.Count, statements, statements.Count, Starts(statements, rules), 0, text.Length, rules, layout);
        return layout;
    }

    /// <summary>Asked of the lists the dialect made (Oracle marks them), never of copies.</summary>
    static DocumentBlock.Start[] Starts(List<List<PgToken>> statements, PgCompletionRules rules) => statements.Select(st =>
    {
        var unit = rules.StartsUnit?.Invoke(st) ?? true;
        return new DocumentBlock.Start(unit, rules.StartState is { } state ? state(st) : unit ? "" : null);
    }).ToArray();

    public static PgDocument Get(string text, string docId) => At(text, docId, -1)!;

    /// <summary>
    /// The document a request with its cursor at <paramref name="cursor"/> reads, or null when the cursor is in a string or
    /// comment an edit has just opened and that runs on into the text after it: the request has no answer there, so the rest
    /// of the script, every token of which now reads otherwise, is not read for it. The cached document stays the one before
    /// that edit, and the edit that closes the string is again a small change of it.
    /// </summary>
    public static PgDocument? At(string text, string docId, int cursor)
    {
        var rules = PgCompletionRules.Current;
        var key = (rules.DocumentKey ?? rules.Id) + "|" + docId;
        if (Cache.TryGetValue(key, out var d))
        {
            if (string.Equals(d.Text, text, StringComparison.Ordinal)) return d;
            // §14 #5f: a keystroke in a long script changes one statement; reading all of it again cost 150–650 ms a key on
            // a 1 MB script (most of it tokenizing, splitting and the collections they allocate).
            if (text.Length >= IncrementalMinChars)
            {
                if (cursor >= 0 && d._opaque is { } known && known.Cursor == cursor && known.Text.TryGetTarget(out var asked) && ReferenceEquals(asked, text)) return null;
                if (Incremental(d, text, rules, cursor, out var opaque) is { } changed)
                {
                    BackgroundBuild.Supersede("doc:" + key);
                    Store(key, changed);
                    return changed;
                }
                if (opaque)
                {
                    d._opaque = new Opaque(new WeakReference<string>(text), cursor);
                    return null;
                }
            }
        }
        if (text.Length >= BackgroundBuild.MinChars)
            return BackgroundBuild.Run("doc:" + key, text, () =>
            {
                using var scope = PgCompletionRules.Use(rules);
                var doc = new PgDocument(text, rules);
                // And the script's table changes: a scan of the whole document, which a request on a long one could never
                // finish within its deadline — cancelled before it was kept, it began again on every request and none ever
                // answered (dev CI run 48219890129). Read here once; an edit then keeps them with their blocks.
                // A scan that fails (never seen: the code is written not to throw on any text) must not cost the document,
                // as it did not before: it is kept, and a request that asks for the table changes meets the error then.
                try { foreach (var block in doc._blocks) _ = block.Tables(rules); }
                catch (Exception e) when (e is not OperationCanceledException and not OutOfMemoryException) { PgTier2Completion.Report(e); }
                return doc;
            }, doc => Store(key, doc), doc => Cache.TryRemove(new KeyValuePair<string, PgDocument>(key, doc)), rules.ReleaseThread);
        d = new PgDocument(text, rules);
        Store(key, d);
        return d;
    }

    static void Store(string key, PgDocument d)
    {
        if (Cache.Count > MaxDocuments) Cache.Clear();
        Cache[key] = d;
        // Memory audit 2026-11-27 C2: 64 large documents' tokens and statements stayed cached together (276.8 MiB measured).
        Querithm.Contract.Providers.CacheBudget.Trim(Cache, key, doc => doc.Text.Length);
    }

    /// <summary>
    /// The last changed text whose cursor was in a string or comment that runs on (<see cref="At"/>): one request asks twice,
    /// with the same text. Held weakly: the request keeps it alive as long as it is asked about, and the cache keeps (and
    /// counts) one text a document.
    /// </summary>
    sealed record Opaque(WeakReference<string> Text, int Cursor);

    volatile Opaque? _opaque;

    internal const int MaxDocuments = 64;

    /// <summary>A text this long is read again in part when it changes; a shorter one is read whole (a few milliseconds).</summary>
    internal const int IncrementalMinChars = 32_768;

    /// <summary>
    /// Characters kept between a change and the text read again around it: a token's kind or end may depend on a few
    /// characters after it (<c>--</c>, <c>$tag$</c>, <c>/*!</c>), so one ending this close to the change is read again.
    /// </summary>
    const int Margin = 16;

    /// <summary>Times a re-read region grows (by 1, 4, then 16 blocks more after the change) before the whole text is read.</summary>
    const int MaxWidenings = 3;

    /// <summary>Documents built in part since the start (tests).</summary>
    internal static int IncrementalBuilds => Volatile.Read(ref _incrementalBuilds);
    static int _incrementalBuilds;

    /// <summary>How many blocks the document is kept in, and how many of them <paramref name="other"/> shares (tests).</summary>
    internal (int Count, int Shared) BlocksSharedWith(PgDocument other) => (_blocks.Length, _blocks.Intersect(other._blocks).Count());

    /// <summary>
    /// <paramref name="text"/> read as <paramref name="old"/> changed: the old blocks before the change and after it are kept
    /// (those after it at their new offsets), and only the text around the change is read again — from the start of a block
    /// before it to the end of one after it, which must come out as it was. Null when that cannot be shown (the change
    /// opened a string, a comment or a parenthesis that runs on, or one statement holds most of the script): the caller reads
    /// the whole text — or nothing, when the request's <paramref name="cursor"/> is in that string or comment
    /// (<paramref name="opaque"/>).
    /// </summary>
    static PgDocument? Incremental(PgDocument old, string text, PgCompletionRules rules, int cursor, out bool opaque)
    {
        opaque = false;
        if (old.Text.Length < IncrementalMinChars) return null;
        var o = old.Text;
        var blocks = old._blocks;
        var offsets = old._offsets;
        var p = o.AsSpan().CommonPrefixLength(text);
        var s = CommonSuffixLength(o.AsSpan(p), text.AsSpan(p));
        var delta = text.Length - o.Length;

        // Left: the last block start at least Margin before the change, then one block further back.
        var a = Math.Max(0, LastAtOrBefore(offsets, p - Margin) - 1);
        var from = offsets[a];
        if (ClientLines.MayRunOver(text, from, rules.Client, old.HasBackslash)) return null; // the same text up to there

        // Right: the first block start at least Margin after the change; that block must be read again exactly as it was.
        var b = Math.Max(a + 1, FirstAtOrAfter(offsets, o.Length - s + Margin));
        for (var widen = 0; widen <= MaxWidenings; widen++)
        {
            var to = b + 1 < blocks.Length ? offsets[b + 1] + delta : text.Length; // exclusive, in the new text
            if (to - from > text.Length / 2) return null; // as much as reading it whole
            // A pass over the whole text before tokenizing (DuckDB's Unicode spaces) must see the region and the text after it
            // as it did; checked first, as it is cheaper than the region's read (external review 2026-12-03 item 2).
            if (rules.SameInPart?.Invoke(o, text, from, to) == false) return null;
            if (ClientLines.MayRunOver(o, to - delta, rules.Client, old.HasBackslash)) return null;
            var middle = Read(text, from, to, old._lines[a] + 1, a == 0 ? "" : blocks[a].State(0)!, rules);
            if (middle == null) return null;
            var (raw, statements, starts) = middle.Value;
            if (ClientLines.MayRunOver(text, to, rules.Client, (line, end) => old.HasBackslash(line, from) || raw.Exists(t => t.Offset >= line && t.Offset < end && ClientLines.IsBackslash(t)))) return null;
            if (rules.ClosedBy is { } closedBy && Closes(text, from, to, blocks.AsSpan(0, a), raw, closedBy)) return null;
            // The first statements read again must come out as they were (review 2026-12-02: read on its own, a region starting at an
            // Oracle statement that began mid-line made a client command of `SET …`, which a whole read keeps as SQL).
            if (a > 0 && !SameStart(blocks[a], from, raw, statements, starts)) return null;
            int keepRaw = raw.Count, keepStatements = statements.Count;
            if (b < blocks.Length)
            {
                keepRaw -= blocks[b].Raw.Length;
                keepStatements -= blocks[b].Statements;
                if (!SameEnd(blocks[b], offsets[b] + delta, raw, keepRaw, statements, keepStatements, starts))
                {
                    // Tokens are read left to right, so whatever follows the region, the cursor is in the string or comment it
                    // is in here: the request has its answer (nothing) without the rest of the script.
                    if (cursor >= 0 && cursor + Margin < to && InOpaque(raw, cursor))
                    {
                        opaque = true;
                        return null;
                    }
                    b = Math.Min(blocks.Length, b + 1 + (1 << (2 * widen)));
                    continue;
                }
            }

            // The blocks of the new text: before, read again, after (the block read again as it was is kept too).
            var layout = new DocumentBlock.Layout(blocks.Length + 4);
            for (var i = 0; i < a; i++) layout.Add(blocks[i], offsets[i], old._lines[i]);
            if (b == blocks.Length) DocumentBlock.Cut(raw, keepRaw, statements, keepStatements, starts, from, text.Length, rules, layout);
            else
            {
                if (keepRaw > 0) DocumentBlock.Cut(raw, keepRaw, statements, keepStatements, starts, from, offsets[b] + delta, rules, layout);
                // The tokenizer's own count (DuckDB's does not count every newline), from the block read again unchanged.
                var lineDelta = raw[keepRaw].Line - 1 - old._lines[b];
                for (var i = b; i < blocks.Length; i++) layout.Add(blocks[i], offsets[i] + delta, old._lines[i] + lineDelta);
            }
            Interlocked.Increment(ref _incrementalBuilds);
            return new PgDocument(text, rules, layout);
        }
        return null;
    }

    /// <summary>A token from <paramref name="from"/> up to <paramref name="to"/> may start a client's command (<see cref="ClientLines.IsBackslash"/>).</summary>
    bool HasBackslash(int from, int to)
    {
        for (var i = Math.Max(0, LastAtOrBefore(_offsets, from)); i < _blocks.Length && _offsets[i] < to; i++)
        {
            if (!_blocks[i].HasBackslash) continue;
            foreach (ref readonly var t in _blocks[i].Raw)
                if (ClientLines.IsBackslash(t) && t.Offset + _offsets[i] >= from && t.Offset + _offsets[i] < to) return true;
        }
        return false;
    }

    /// <summary>
    /// A token kept before the region, or read in it, is another one in the whole text: what would close it
    /// (<see cref="PgCompletionRules.ClosedBy"/>) stands in the region, or after it. (A token kept after the region was read
    /// with the same text behind it.)
    /// </summary>
    static bool Closes(string text, int from, int to, ReadOnlySpan<DocumentBlock> before, List<PgToken> raw, Func<IReadOnlyList<PgToken>, int, string?> closedBy)
    {
        foreach (var block in before)
            foreach (var close in block.ClosedBy ?? [])
                if (text.AsSpan(0, to)[Math.Max(0, from - close.Length)..].Contains(close, StringComparison.Ordinal)) return true;
        var seen = 0;
        for (var i = 0; i < raw.Count; i++)
        {
            if (closedBy(raw, i) is not { } close) continue;
            // Each looks through the rest of the text: a region with many reads the text whole, which looks no less.
            if (++seen > 16 || text.AsSpan(Math.Max(raw[i].Offset + close.Length, to - close.Length)).Contains(close, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    /// <summary>The characters two texts share at their ends (compared in runs: the texts of a keystroke share megabytes).</summary>
    static int CommonSuffixLength(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
    {
        const int Run = 4_096;
        var max = Math.Min(a.Length, b.Length);
        var n = 0;
        while (n + Run <= max && a.Slice(a.Length - n - Run, Run).SequenceEqual(b.Slice(b.Length - n - Run, Run))) n += Run;
        while (n < max && a[a.Length - 1 - n] == b[b.Length - 1 - n]) n++;
        return n;
    }

    /// <summary>The offset is in a string or comment as written (not in a client command's line, which Oracle's rules read as a comment).</summary>
    static bool InOpaque(List<PgToken> raw, int offset)
    {
        var i = PgCompletionContext.Containing(raw, offset);
        return i >= 0 && PgCompletionContext.Inside(raw[i], offset)
               && (raw[i].Kind == PgTokenKind.String || raw[i].Kind == PgTokenKind.Comment && raw[i].Text[0] is '-' or '/' or '#');
    }

    /// <summary>Tokens and statements of text[from..to), at their offsets in the whole text; null when it cannot be read.</summary>
    /// <param name="line">The line of the old token at <paramref name="from"/> (the text before it is unchanged).</param>
    /// <param name="state">What the splitter knew there (<see cref="PgCompletionRules.StartState"/>).</param>
    static (List<PgToken> Raw, List<List<PgToken>> Statements, DocumentBlock.Start[] Starts)? Read(string text, int from, int to, int line, string state, PgCompletionRules rules)
    {
        var part = text[from..to];
        var raw = state.Length > 0 && rules.TokenizeFrom is { } tokenize ? tokenize(part, state) : rules.Tokenize(part);
        var statements = rules.StatementsFrom?.Invoke(part, raw, state) ?? rules.Statements(part, raw);
        var starts = Starts(statements, rules);
        if (from == 0) return (raw, statements, starts);
        if (raw.Count == 0 || raw[0].Offset != 0) return null; // the part must start with the token the old text had there
        // Lines count from the part's first line: the whole text's line there is the old token's.
        var lineShift = line - raw[0].Line;
        for (var i = 0; i < raw.Count; i++) raw[i] = DocumentBlock.Moved(raw[i], from, lineShift);
        for (var k = 0; k < statements.Count; k++)
        {
            var st = statements[k];
            // A statement may share the token list with raw (GetRange copies, but a dialect may hand back its own lists).
            var moved = new List<PgToken>(st.Count);
            foreach (var t in st) moved.Add(DocumentBlock.Moved(t, from, lineShift));
            statements[k] = moved;
        }
        return (raw, statements, starts);
    }

    /// <summary>What was read again starts with <paramref name="block"/>'s statements up to the next one that can be read from, as they were, at <paramref name="at"/>.</summary>
    static bool SameStart(DocumentBlock block, int at, List<PgToken> raw, List<List<PgToken>> statements, DocumentBlock.Start[] starts)
    {
        var n = 1;
        while (n < block.Statements && block.State(n) == null) n++;
        if (n > statements.Count) return false;
        for (var k = 0; k < n; k++)
            if (!SameStatement(block, k, at, statements[k], starts[k])) return false;
        var end = n < block.Statements && block.StatementLength(n) > 0 ? block.StatementToken(n, 0).Offset : int.MaxValue;
        var was = block.Raw;
        for (var i = 0; i < was.Length && was[i].Offset < end; i++)
            if (i >= raw.Count || !Same(was[i], raw[i], at)) return false;
        return true;
    }

    /// <summary>
    /// What was read again ends with <paramref name="block"/>, as it was, at <paramref name="at"/> — token for token, each
    /// statement starting a unit where it did — and where it ends: the tokenizer and the splitter stand where they stood
    /// when the next block starts. Its tokens and statements would be those from <paramref name="firstRaw"/> and <paramref
    /// name="firstStatement"/> on.
    /// </summary>
    static bool SameEnd(DocumentBlock block, int at, List<PgToken> raw, int firstRaw, List<List<PgToken>> statements, int firstStatement, DocumentBlock.Start[] starts)
    {
        if (firstRaw < 0 || firstStatement < 0) return false;
        var was = block.Raw;
        for (var i = 0; i < was.Length; i++)
            if (!Same(was[i], raw[firstRaw + i], at)) return false;
        for (var k = 0; k < block.Statements; k++)
            if (!SameStatement(block, k, at, statements[firstStatement + k], starts[firstStatement + k])) return false;
        return true;
    }

    static bool SameStatement(DocumentBlock block, int k, int at, List<PgToken> now, DocumentBlock.Start start)
    {
        if (block.StatementLength(k) != now.Count || block.StartsUnit(k) != start.Unit || block.State(k) != start.State) return false;
        for (var i = 0; i < now.Count; i++)
            if (!Same(block.StatementToken(k, i), now[i], at)) return false;
        return true;
    }

    static bool Same(PgToken was, PgToken now, int at) =>
        was.Kind == now.Kind && was.Offset + at == now.Offset && was.Length == now.Length && string.Equals(was.Text, now.Text, StringComparison.Ordinal);

    /// <summary>The last index whose value is at or before <paramref name="offset"/> (values ascending), or -1.</summary>
    static int LastAtOrBefore(int[] values, int offset)
    {
        int lo = 0, hi = values.Length - 1, found = -1;
        while (lo <= hi)
        {
            var mid = (lo + hi) / 2;
            if (values[mid] <= offset) { found = mid; lo = mid + 1; }
            else hi = mid - 1;
        }
        return found;
    }

    /// <summary>The first index whose value is at or after <paramref name="offset"/>, or the length.</summary>
    static int FirstAtOrAfter(int[] values, int offset)
    {
        int lo = 0, hi = values.Length;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if (values[mid] < offset) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    // ------------------------------------------------------------------------------------------ the blocks as one document

    sealed class RawView(PgDocument doc, int count) : IReadOnlyList<PgToken>
    {
        public int Count => count;

        public PgToken this[int index]
        {
            get
            {
                ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)count, nameof(index));
                var b = LastAtOrBefore(doc._firstRaw, index);
                return DocumentBlock.Moved(doc._blocks[b].Raw[index - doc._firstRaw[b]], doc._offsets[b], doc._lines[b]);
            }
        }

        public IEnumerator<PgToken> GetEnumerator()
        {
            for (var b = 0; b < doc._blocks.Length; b++)
                for (var i = 0; i < doc._blocks[b].Raw.Length; i++)
                    yield return DocumentBlock.Moved(doc._blocks[b].Raw[i], doc._offsets[b], doc._lines[b]);
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    sealed class StatementView(PgDocument doc, int count) : IReadOnlyList<List<PgToken>>
    {
        public int Count => count;

        public List<PgToken> this[int index]
        {
            get
            {
                var (b, k) = doc.Place(index);
                var list = new List<PgToken>();
                doc._blocks[b].Read(k, doc._offsets[b], doc._lines[b], list);
                return list;
            }
        }

        public IEnumerator<List<PgToken>> GetEnumerator()
        {
            for (var i = 0; i < count; i++) yield return this[i];
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>Where a statement's first and last tokens stand in the text, without listing them; (0, 0) for one without tokens.</summary>
    public (int Start, int End) SpanOf(int statement)
    {
        var (b, k) = Place(statement);
        var n = _blocks[b].StatementLength(k);
        if (n == 0) return (0, 0);
        var last = _blocks[b].StatementToken(k, n - 1);
        return (_offsets[b] + _blocks[b].StatementToken(k, 0).Offset, _offsets[b] + last.Offset + last.Length);
    }

    /// <summary>The block that holds a statement, and its index there.</summary>
    (int Block, int Index) Place(int statement)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)statement, (uint)Statements.Count, nameof(statement));
        // A block without statements has the first index of the one after it: the last block with that index is the one.
        var b = LastAtOrBefore(_firstStatement, statement);
        return (b, statement - _firstStatement[b]);
    }

    /// <summary>Whether statement <paramref name="i"/> starts where the dialect reads afresh (<see cref="PgCompletionRules.StartsUnit"/>).</summary>
    public bool StartsUnit(int i)
    {
        var (b, k) = Place(i);
        return _blocks[b].StartsUnit(k);
    }

    /// <summary>
    /// The last statement whose first token that is no trivia starts before <paramref name="offset"/>; the first statement
    /// with one when none does, -1 when no statement has one.
    /// </summary>
    public int StatementAt(int offset)
    {
        // Statements come in text order: it is in the last block that starts before the offset, or in one before that.
        for (var b = LastAtOrBefore(_offsets, offset - 1); b >= 0; b--)
            for (var k = _blocks[b].Statements - 1; k >= 0; k--)
                if (_blocks[b].FirstCode(k) is >= 0 and var at && _offsets[b] + at < offset) return _firstStatement[b] + k;
        for (var b = 0; b < _blocks.Length; b++)
            for (var k = 0; k < _blocks[b].Statements; k++)
                if (_blocks[b].FirstCode(k) >= 0) return _firstStatement[b] + k;
        return -1;
    }

    /// <summary>
    /// What <paramref name="read"/> finds in each statement — a value and the offset it stands at — in text order. Read once
    /// per block and <paramref name="key"/>: after a keystroke only the statements read again are asked.
    /// </summary>
    internal List<(int At, T Value)> Facts<T>(string key, Func<List<PgToken>, bool, (int At, T Value)?> read)
    {
        var list = new List<(int At, T Value)>();
        for (var b = 0; b < _blocks.Length; b++)
        {
            Tier2Cancellation.Check(b);
            foreach (var (at, value) in _blocks[b].Facts(key, read)) list.Add((at + _offsets[b], value));
        }
        return list;
    }

    internal static long CachedChars => Cache.Values.Sum(doc => (long)doc.Text.Length);

    /// <summary>M12: drops the document under every dialect's key (rules.Id|docId).</summary>
    internal static void Forget(string docId)
    {
        var suffix = "|" + docId;
        foreach (var key in Cache.Keys)
            if (key.EndsWith(suffix, StringComparison.Ordinal)) Cache.TryRemove(key, out _);
    }

    /// <summary>Drops every document (tests that need theirs to stay: the cache starts over past <see cref="MaxDocuments"/>).</summary>
    internal static void ClearCache() => Cache.Clear();

    internal static bool IsCached(string docId) => Cache.Keys.Any(k => k.EndsWith("|" + docId, StringComparison.Ordinal));

    /// <summary>How many cached documents hold this docId (one per tokenization).</summary>
    internal static int CachedCopies(string docId) => Cache.Keys.Count(k => k.EndsWith("|" + docId, StringComparison.Ordinal));

    /// <summary>Length of the opening $tag$ of a dollar-quoted token.</summary>
    public static int TagLength(PgToken t) => t.Text.IndexOf('$', 1) + 1;

    /// <summary>A body still being typed has no closing tag: it runs to the end of the document.</summary>
    public static bool Terminated(PgToken t)
    {
        var tag = TagLength(t);
        return t.Text.Length >= 2 * tag && t.Text.EndsWith(t.Text[..tag], StringComparison.Ordinal);
    }

    readonly ConcurrentDictionary<int, List<PgToken>> _bodies = new();

    /// <summary>The raw tokens of a dollar-quoted body, with absolute offsets.</summary>
    public List<PgToken> Body(PgToken dollar) => _bodies.GetOrAdd(dollar.Offset, _ => ReadBody(Rules, dollar));

    static List<PgToken> ReadBody(PgCompletionRules rules, PgToken dollar)
    {
        var tag = TagLength(dollar);
        var inner = Terminated(dollar) ? dollar.Text[tag..^tag] : dollar.Text[tag..];
        var shift = dollar.Offset + tag;
        var list = rules.Tokenize(inner);
        for (var i = 0; i < list.Count; i++) list[i] = list[i] with { Offset = list[i].Offset + shift };
        return list;
    }

    readonly ConcurrentDictionary<IReadOnlyList<PgToken>, List<Tok>> _code = new(ReferenceEqualityComparer.Instance);

    /// <summary>The code tokens of the document or of one of its bodies (raw lists from <see cref="Raw"/> / <see cref="Body"/>), converted once.</summary>
    public List<Tok> CodeOf(IReadOnlyList<PgToken> raw) => _code.GetOrAdd(raw, Code);

    /// <summary>A dollar string that holds code: after AS (a routine) or DO (an anonymous block), where the dialect has such bodies.</summary>
    public static bool IsBody(IReadOnlyList<PgToken> raw, int index)
    {
        if (!PgCompletionRules.Current.DollarBodiesAreCode) return false;
        var seen = 0;
        for (var i = index - 1; i >= 0 && seen < 3; i--)
        {
            if (raw[i].IsTrivia) continue;
            seen++;
            if (raw[i].Is("AS") && seen == 1) return true;
            if (raw[i].Is("DO")) return true; // DO $$ / DO LANGUAGE plpgsql $$
        }
        return false;
    }

    public static List<Tok> Code(IEnumerable<PgToken> raw) =>
        raw.Where(t => !t.IsTrivia).Select(t => new Tok(t.Kind, t.Offset, t.Length, t.Text)).ToList();

    /// <summary>
    /// The table changes the script makes, anywhere (outer text and routine bodies), in text order: CREATE TABLE (temporary
    /// or not), ALTER TABLE … ADD / DROP COLUMN and DROP TABLE. Completion audit M6 (Phase 1): before, only temporary
    /// tables counted, so a table the script had just created, or a column it had just added, was never offered.
    /// </summary>
    public List<ScriptTable> ScriptTables => Volatile.Read(ref _tables) ?? Publish(ref _tables, AllTables());

    List<ScriptTable>? _tables;
    Dictionary<string, List<ScriptTable>>? _tablesByName;

    /// <summary>
    /// The script's changes to tables of this name, in text order (names compare by the dialect's rules). Grouped once: FROM
    /// asks it for every table of the schema.
    /// </summary>
    public List<ScriptTable> ScriptTablesNamed(string name)
    {
        var byName = Volatile.Read(ref _tablesByName)
                     ?? Publish(ref _tablesByName, ScriptTables.GroupBy(t => t.Name, Rules.Names).ToDictionary(g => g.Key, g => g.ToList(), Rules.Names));
        return byName.TryGetValue(name, out var list) ? list : [];
    }

    List<ScriptTable> AllTables()
    {
        var list = new List<ScriptTable>();
        // No check of the request here: what is already read is answered (ReadTables checks while it reads a block).
        for (var b = 0; b < _blocks.Length; b++)
            foreach (var t in _blocks[b].Tables(Rules)) list.Add(t.MovedTo(_offsets[b]));
        return list;
    }

    /// <summary>The table changes of a block's statements and of the bodies in them, in text order, at offsets from the block's start.</summary>
    internal static List<ScriptTable> ReadTables(DocumentBlock block, PgCompletionRules documentRules)
    {
        // Names fold by the document's dialect, whoever asks first: the list is cached with the block.
        using var rules = PgCompletionRules.Use(documentRules);
        var list = new List<ScriptTable>();
        // Fourth round (H5): bodies inside bodies are read at most 8 deep (DO $a0$ DO $a1$ … 5,000 deep recursed once per
        // level and re-tokenized each inner text); a table created deeper is not offered.
        void Scan(List<PgToken> raw, int level, (int Start, int End) body)
        {
            // Code tokens are made only from a CREATE / ALTER / DROP … TABLE on: converting a 1 MB script's tokens on every
            // keystroke to find a few cost about 4–8 % of each request (§14 #5f).
            for (var r = 0; r < raw.Count; r++)
            {
                Tier2Cancellation.Check(r);
                var t0 = raw[r];
                if (t0.Kind != PgTokenKind.Word) continue;
                var create = t0.Is("CREATE") && TableHeader(raw, r);
                if (!create && !((t0.Is("ALTER") || t0.Is("DROP")) && NextWord(raw, r) is { } w && w.Is("TABLE"))) continue;
                var code = new List<Tok>();
                var depth = 0;
                var k = r;
                for (; k < raw.Count; k++)
                {
                    var t = raw[k];
                    if (t.IsTrivia) continue;
                    var p = t.Kind is PgTokenKind.Punct or PgTokenKind.Operator;
                    if (p && t.Text == ";" && depth == 0) break;
                    if (p && t.Text == "(") depth++;
                    else if (p && t.Text == ")") depth = Math.Max(0, depth - 1); // a stray ')' must not hide the ';'
                    code.Add(new Tok(t.Kind, t.Offset, t.Length, t.Text));
                }
                var before = list.Count;
                if (create) { if (Created(code) is { } table) list.Add(table); }
                else if (t0.Is("ALTER")) Altered(code, list);
                else Dropped(code, list);
                for (var n = before; n < list.Count; n++) list[n] = list[n] with { Body = body };
                if (list.Count > before) r = k;
            }
            for (var i = 0; i < raw.Count; i++)
                if (level < 8 && raw[i].Kind == PgTokenKind.DollarString && IsBody(raw, i))
                    Scan(ReadBody(documentRules, raw[i]), level + 1, level == 0 ? (raw[i].Offset, raw[i].Offset + raw[i].Length) : body);
        }
        // Statement by statement: a change never reads past its statement's end (an unclosed '(' made a CREATE swallow the
        // statements after it, which a document read in part could not reproduce — review 2026-12-02).
        var st = new List<PgToken>();
        for (var k = 0; k < block.Statements; k++)
        {
            Tier2Cancellation.Check(k);
            block.Read(k, 0, 0, st);
            // A routine written as one statement (MySQL / MariaDB stored programs, SQLite triggers) is a body of its own:
            // its DDL runs with the routine (review 2026-12-02), as a PL/pgSQL body's does.
            // Only a statement that starts with CREATE can be one (IsRoutine): its leading tokens are built only then. Built
            // for every statement, the scan of a 1.9 MB script took 171–434 ms (MySQL, SQLite; local Debug runs, 2026-12-09),
            // now 30–56 ms; PostgreSQL skips the check (DollarBodiesAreCode).
            var routine = !documentRules.DollarBodiesAreCode && FirstCode(st) is { } first && first.Is("CREATE")
                          && PgCompletionContext.IsRoutine(Code(st.Where(t => !t.IsTrivia).Take(16)));
            Scan(st, 0, routine ? (st[0].Offset, st[^1].Offset + st[^1].Length) : (-1, -1));
        }
        // Text order: a body's changes were read after the outer text's (review 2026-12-02: DROP TABLE t after a function
        // whose body creates t still found the body's CREATE last).
        // Stable: ALTER TABLE t DROP COLUMN a, ADD COLUMN a … gives two changes at one offset, in that order.
        return list.OrderBy(t => t.Offset).ToList();
    }

    static PgToken? FirstCode(List<PgToken> statement)
    {
        foreach (var t in statement)
            if (!t.IsTrivia) return t;
        return null;
    }

    static PgToken? NextWord(List<PgToken> raw, int at)
    {
        for (var k = at + 1; k < raw.Count; k++)
            if (!raw[k].IsTrivia) return raw[k];
        return null;
    }

    /// <summary>Words between CREATE and TABLE: OR REPLACE, GLOBAL / LOCAL / PRIVATE (Oracle), TEMP / TEMPORARY, UNLOGGED.</summary>
    static readonly HashSet<string> CreateTableWords = new(["OR", "REPLACE", "GLOBAL", "LOCAL", "PRIVATE", "TEMP", "TEMPORARY", "UNLOGGED"], StringComparer.OrdinalIgnoreCase);

    /// <summary>CREATE [OR REPLACE] [GLOBAL | LOCAL | PRIVATE] [TEMP | TEMPORARY] [UNLOGGED] TABLE at <paramref name="at"/>.</summary>
    static bool TableHeader(List<PgToken> raw, int at)
    {
        var seen = 0;
        for (var k = at + 1; k < raw.Count && seen < 6; k++)
        {
            if (raw[k].IsTrivia) continue;
            seen++;
            if (raw[k].Is("TABLE")) return true;
            if (raw[k].Kind != PgTokenKind.Word || !CreateTableWords.Contains(raw[k].Text)) return false;
        }
        return false;
    }

    /// <summary>[schema.]name at <paramref name="j"/> (pg_temp.name and catalog.schema.name too); the index after it.</summary>
    static (string? Schema, Tok Name, int After, bool PgTemp)? TableName(List<Tok> code, int j)
    {
        if (j >= code.Count || !code[j].IsIdent) return null;
        var chain = PgScopeBuilder.Chain(code, j);
        var schema = chain.Count >= 2 ? code[chain[^2]].Name : null;
        // pg_temp.t / "pg_temp".t: the session's temp schema (a table named pg_temp is no temp table, review 2026-12-03).
        var pgTemp = schema != null && string.Equals(schema, "pg_temp", StringComparison.OrdinalIgnoreCase);
        return (pgTemp ? null : schema, code[chain[^1]], chain[^1] + 1, pgTemp);
    }

    /// <summary>
    /// The table a CREATE TABLE statement makes: <paramref name="code"/> runs from CREATE to the ';' that ends it (not
    /// included). Null when it has no name yet.
    /// </summary>
    static ScriptTable? Created(List<Tok> code)
    {
        var j = 1;
        var temporary = false;
        while (j < code.Count && !code[j].Is("TABLE"))
        {
            temporary |= code[j].Is("TEMP") || code[j].Is("TEMPORARY");
            j++;
        }
        j++;
        if (j + 2 < code.Count && code[j].Is("IF") && code[j + 1].Is("NOT") && code[j + 2].Is("EXISTS")) j += 3;
        if (TableName(code, j) is not { } name) return null;
        // CREATE TABLE pg_temp.t is a temp table too.
        temporary |= name.PgTemp;
        return new ScriptTable(name.Name.Name, code[0].Offset, code.GetRange(name.After, code.Count - name.After))
        {
            Schema = name.Schema, Temporary = temporary,
        };
    }

    static readonly HashSet<string> ConstraintWords = new(["CONSTRAINT", "PRIMARY", "UNIQUE", "FOREIGN", "CHECK", "EXCLUDE"], StringComparer.OrdinalIgnoreCase);

    /// <summary>MySQL's index elements (INDEX / KEY / FULLTEXT / SPATIAL), only where the dialect has them (<see cref="PgCompletionRules.InlineIndexes"/>).</summary>
    static readonly HashSet<string> IndexWords = new(["INDEX", "KEY", "FULLTEXT", "SPATIAL"], StringComparer.OrdinalIgnoreCase);
    static readonly HashSet<string> PartitionWords = new(["PARTITION", "SUBPARTITION"], StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// A table element that is a constraint or an index, not a column. KEY, INDEX, … count only where the dialect reserves
    /// inline index elements (MySQL), and PERIOD only before FOR: elsewhere they are ordinary column names — <c>(key text, value text)</c> lost
    /// its key column (review 2026-12-02).
    /// </summary>
    /// <param name="alter">An ALTER TABLE clause: ADD / DROP PARTITION is one there (<see cref="PgCompletionRules.PartitionClauses"/>); a column list never holds one.</param>
    internal static bool StartsConstraint(List<Tok> item, bool alter)
    {
        if (item.Count == 0 || item[0].Kind != PgTokenKind.Word) return false;
        var w = item[0].Text;
        return ConstraintWords.Contains(w)
            || IndexWords.Contains(w) && PgCompletionRules.Current.InlineIndexes
            || alter && PartitionWords.Contains(w) && PgCompletionRules.Current.PartitionClauses
            || w.Equals("PERIOD", StringComparison.OrdinalIgnoreCase) && item.Count > 1 && item[1].Is("FOR");
    }

    /// <summary>
    /// ALTER TABLE [IF EXISTS] [ONLY] t ADD [COLUMN] [IF NOT EXISTS] c type, … / ADD (c type, …) (Oracle) / DROP [COLUMN]
    /// [IF EXISTS] c / DROP (c, …): the columns it adds and drops, in that order.
    /// </summary>
    static void Altered(List<Tok> code, List<ScriptTable> list)
    {
        var j = 2;
        if (j + 1 < code.Count && code[j].Is("IF") && code[j + 1].Is("EXISTS")) j += 2;
        if (j < code.Count && code[j].Is("ONLY")) j++;
        if (TableName(code, j) is not { } name) return;
        // One change per run of ADD or DROP clauses, in written order: DROP COLUMN a, ADD COLUMN a … ends with a (review
        // 2026-12-03: every ADD was applied before every DROP, so the re-added column was removed).
        var batch = new List<List<Tok>>();
        bool? batchAdd = null;
        void Flush()
        {
            if (batch.Count > 0 && batchAdd is { } isAdd)
                list.Add(new ScriptTable(name.Name.Name, code[0].Offset, []) { Schema = name.Schema, Change = isAdd ? TableChange.AddColumns : TableChange.DropColumns, Columns = [.. batch] });
            batch.Clear();
        }
        foreach (var clause in PgScopeBuilder.Split(code, name.After, code.Count))
        {
            if (clause.Count < 2) continue;
            var k = 1;
            var add = clause[0].Is("ADD");
            if (!add && !clause[0].Is("DROP")) continue;
            var explicitColumn = clause[k].Is("COLUMN");
            if (explicitColumn) k++;
            if (add && k + 2 < clause.Count && clause[k].Is("IF") && clause[k + 1].Is("NOT") && clause[k + 2].Is("EXISTS")) k += 3;
            if (!add && k + 1 < clause.Count && clause[k].Is("IF") && clause[k + 1].Is("EXISTS")) k += 2;
            // After an explicit COLUMN the next word is always a column's name.
            if (k >= clause.Count || !explicitColumn && StartsConstraint(clause.GetRange(k, clause.Count - k), alter: true)) continue;
            if (batchAdd != add) { Flush(); batchAdd = add; }
            var target = batch;
            if (clause[k].IsP("("))
                target.AddRange(PgScopeBuilder.Split(clause, k + 1, PgScopeBuilder.Matches(clause)[k]).Where(c => c.Count > 0 && !StartsConstraint(c, alter: true)));
            else target.Add(clause.GetRange(k, clause.Count - k));
        }
        Flush();
    }

    /// <summary>DROP TABLE [IF EXISTS] a [, b …]: each table it drops.</summary>
    static void Dropped(List<Tok> code, List<ScriptTable> list)
    {
        var j = 2;
        if (j + 1 < code.Count && code[j].Is("IF") && code[j + 1].Is("EXISTS")) j += 2;
        foreach (var item in PgScopeBuilder.Split(code, j, code.Count))
            if (TableName(item, 0) is { } name)
                list.Add(new ScriptTable(name.Name.Name, code[0].Offset, []) { Schema = name.Schema, Change = TableChange.Drop });
    }
}

/// <summary>What a statement of the script does to a table (<see cref="ScriptTable"/>).</summary>
enum TableChange { Create, AddColumns, DropColumns, Drop }

/// <summary>
/// A table change the script makes: CREATE TABLE with its definition tokens after the name (column list, LIKE, or AS
/// query), ALTER TABLE … ADD / DROP COLUMN with the column definitions (or names), or DROP TABLE.
/// </summary>
sealed record ScriptTable
{
    public ScriptTable(string name, int offset, List<Tok> definition) => (Name, Offset, _definition) = (name, offset, definition);

    public string Name { get; }
    public int Offset { get; private init; }
    public string? Schema { get; init; }
    public bool Temporary { get; init; }
    public TableChange Change { get; init; } = TableChange.Create;
    /// <summary>The routine body (its dollar-quoted text) the change is written in; (-1, -1) in the outer script.</summary>
    public (int Start, int End) Body { get; init; } = (-1, -1);

    public List<Tok> Definition => Volatile.Read(ref _definition) ?? Publish(ref _definition, Move(_inBlock!.Definition));
    List<Tok>? _definition;

    /// <summary>ADD: each column definition; DROP COLUMN: each column name (its first token).</summary>
    public List<List<Tok>> Columns
    {
        get => Volatile.Read(ref _columns) ?? Publish(ref _columns, _inBlock!.Columns.Select(Move).ToList());
        init => _columns = value;
    }
    List<List<Tok>>? _columns = [];

    /// <summary>The change as its block holds it, at offsets from the block's start (<see cref="MovedTo"/>); null for that one itself.</summary>
    ScriptTable? _inBlock;

    /// <summary>
    /// The change a block holds, at its offsets in a document where the block stands at <paramref name="offset"/>. Its tokens
    /// are moved when they are asked for: a request reads the columns of a few of a script's tables.
    /// </summary>
    public ScriptTable MovedTo(int offset) => this with
    {
        Offset = Offset + offset, Body = Body.Start < 0 ? Body : (Body.Start + offset, Body.End + offset),
        _inBlock = this, _definition = null, _columns = null,
    };

    List<Tok> Move(List<Tok> tokens)
    {
        var by = Offset - _inBlock!.Offset;
        return tokens.Select(t => t with { Offset = t.Offset + by }).ToList();
    }

    static T Publish<T>(ref T? field, T value) where T : class => Interlocked.CompareExchange(ref field, value, null) ?? value;

    /// <summary>The same change at the same place: the resolver keeps a table's columns under it, and no token has to be moved to compare.</summary>
    public bool Equals(ScriptTable? other) => other != null && Offset == other.Offset && ReferenceEquals(_inBlock ?? this, other._inBlock ?? other);

    public override int GetHashCode() => HashCode.Combine(Offset, Name);
}

/// <summary>A column as completion shows it.</summary>
/// <param name="Pk">A primary-key column of a snapshot table (the webview lists key columns first, CompletionItem.Pk).</param>
/// <param name="Nullable">Whether a table's own column takes NULL; null for any other (<see cref="ColumnDetail.Text"/>).</param>
sealed record Col(string Name, string? Type, bool Pk = false, bool? Nullable = null);

/// <summary>Name lookups over one snapshot (PostgreSQL names are exact), built once per snapshot instance.</summary>
sealed class PgSchema
{
    public required SchemaSnapshot Snapshot { get; init; }
    public required Dictionary<string, List<SnapObject>> ByName { get; init; }
    /// <summary>Objects by id, for a synonym's target (<see cref="SnapObject.TargetObjectId"/>).</summary>
    public required Dictionary<long, SnapObject> ById { get; init; }
    public required IReadOnlyList<string> SearchPath { get; init; }
    public required HashSet<string> Schemas { get; init; }
    public required StringComparer Names { get; init; }
    public required string DefaultSchema { get; init; }

    public static PgSchema? For(SchemaSnapshot? snap) => snap == null ? null : PgCompletionRules.Current.Schemas.GetValue(snap, s =>
    {
        var names = PgCompletionRules.Current.Names;
        var byName = new Dictionary<string, List<SnapObject>>(names);
        foreach (var o in s.Objects.Concat(PgCompletionRules.Current.BuiltinRoutines).Concat(PgCompletionRules.Current.SystemRelations))
        {
            if (o.Kind is ObjectKind.Trigger or ObjectKind.DbLink or ObjectKind.ForeignServer) continue; // never named as schema objects in queries
            if (!byName.TryGetValue(o.Name, out var list)) byName[o.Name] = list = [];
            list.Add(o);
        }
        var byId = new Dictionary<long, SnapObject>();
        foreach (var o in s.Objects) byId.TryAdd(o.Id, o);
        return new PgSchema
        {
            Snapshot = s, ByName = byName, ById = byId,
            Schemas = s.Objects.Concat(PgCompletionRules.Current.SystemRelations)
                .Where(o => o.Kind is not (ObjectKind.DbLink or ObjectKind.ForeignServer) && !string.IsNullOrEmpty(o.Schema)).Select(o => o.Schema)
                .ToHashSet(PgCompletionRules.Current.RelationNames),
            Names = names, DefaultSchema = PgCompletionRules.Current.DefaultSchema, SearchPath = PgCompletionRules.Current.SearchPath,
        };
    });

    /// <summary>The object a synonym stands for, through synonym chains (at most 8 hops); the object itself when it is none or its target is not listed.</summary>
    public SnapObject Resolve(SnapObject o)
    {
        for (var hops = 0; hops < 8 && o.Kind == ObjectKind.Synonym && o.TargetObjectId is { } t && ById.TryGetValue(t, out var next); hops++) o = next;
        return o;
    }

    /// <summary>Too many objects to make an item of each on every request: the slots list their best names (<see cref="CompletionNames{T}"/>).</summary>
    public bool IsLarge => Snapshot.Objects.Length >= CompletionNames.MinObjects;

    /// <summary>What FROM lists of the snapshot: rowsets and table functions.</summary>
    public bool IsFromItem(SnapObject o) => IsRowset(o) || o.Kind == ObjectKind.Tvf;

    /// <summary>How FROM names an object: without a schema that needs none (<see cref="PgCompletionRules.Unqualified"/>).</summary>
    public static string Label(SnapObject o) => PgCompletionRules.Current.Unqualified(o.Schema) ? o.Name : $"{o.Schema}.{o.Name}";

    /// <summary>The default schema's objects first.</summary>
    public static string SortGroup(SnapObject o) => PgCompletionRules.Current.RelationNames.Equals(o.Schema, PgCompletionRules.Current.DefaultSchema) ? "2" : "3";

    /// <summary>An object `schema.|` lists (as the server compares the schema's name); never a trigger or a link.</summary>
    public static bool IsNamedIn(SnapObject o, string schema) =>
        PgCompletionRules.Current.SchemaNames(o.Schema).Equals(o.Schema, schema) && o.Kind is not (ObjectKind.Trigger or ObjectKind.DbLink or ObjectKind.ForeignServer);

    CompletionNames<SnapObject>? _rowsets;

    /// <summary>What FROM lists, sorted once for this snapshot under these rules.</summary>
    public CompletionNames<SnapObject> Rowsets
    {
        get
        {
            if (Volatile.Read(ref _rowsets) is { } known) return known;
            var made = new CompletionNames<SnapObject>(Snapshot.Objects.Where(IsFromItem), static o => SortGroup(o) + Label(o), Label, StringComparer.Ordinal);
            return Interlocked.CompareExchange(ref _rowsets, made, null) ?? made;
        }
    }

    readonly ConcurrentDictionary<string, CompletionNames<SnapObject>> _inSchema = new(StringComparer.Ordinal);

    /// <summary>What <c>schema.|</c> lists, sorted once per schema asked for (a name the script spells its own way is sorted again: at most 64).</summary>
    public CompletionNames<SnapObject> InSchema(string schema)
    {
        if (_inSchema.TryGetValue(schema, out var hit)) return hit;
        var names = new CompletionNames<SnapObject>(Snapshot.Objects.Where(o => IsNamedIn(o, schema)), o => (IsFromItem(o) ? "1" : "3") + o.Name, static o => o.Name, StringComparer.Ordinal);
        if (_inSchema.Count < 64) _inSchema.TryAdd(schema, names);
        return names;
    }

    /// <summary>A table or view, or a synonym of one (or of an object not listed, which may be one).</summary>
    public bool IsRowset(SnapObject o) => IsRelation(o) || o.Kind == ObjectKind.Synonym && Resolve(o) is var t && (t.Kind == ObjectKind.Synonym || IsRelation(t));

    /// <summary>schema.name, or name resolved on the default search path (public first, else the only schema that has it).</summary>
    public SnapObject? Find(string? schema, string name, Func<SnapObject, bool> kind)
    {
        if (!ByName.TryGetValue(name, out var list)) return null;
        // A system relation (item 6) is reached unqualified only from a schema on every search path (pg_catalog, Oracle's
        // public synonyms); a user object of the name comes first.
        // So is one in the default schema itself (MySQL USE information_schema; … FROM TABLES, review 2026-12-03).
        var hits = list.Where(kind).Where(o => schema != null || !IsSystem(o) || PgCompletionRules.Current.UnqualifiedSystemSchemas.Contains(o.Schema)
                                               || PgCompletionRules.Current.Unqualified(o.Schema)).ToList();
        // lower_case_table_names = 0 (MySQL): `Sales` and `sales` are two tables, in two databases if their names differ by
        // case (completion audit, low item). The server's own exceptions hold (information_schema in any case, review 2026-12-08).
        var rules = PgCompletionRules.Current;
        if (rules.ExactRelationNames) hits = hits.Where(o => !IsRelation(o) || rules.SchemaNames(o.Schema).Equals(o.Name, name)).ToList();
        bool SameSchema(SnapObject o, string s) => rules.SchemaNames(o.Schema).Equals(o.Schema, s);
        if (schema != null) return hits.FirstOrDefault(o => SameSchema(o, schema));
        if (hits.Count > 1 && hits.Any(o => !IsSystem(o))) hits = hits.Where(o => !IsSystem(o)).ToList();
        return hits.FirstOrDefault(o => SameSchema(o, DefaultSchema))
               ?? SearchPath.Select(p => hits.FirstOrDefault(o => SameSchema(o, p))).FirstOrDefault(o => o != null)
               ?? (hits.Count == 1 ? hits[0] : hits.FirstOrDefault(o => o.Schema != "pg_catalog"));
    }

    /// <summary>Routines by name (a synonym of one included: the routine it stands for), in <paramref name="schema"/> when given.</summary>
    public IEnumerable<SnapObject> Routines(string? schema, string name) =>
        ByName.TryGetValue(name, out var list)
            ? list.Where(o => schema == null || PgCompletionRules.Current.SchemaNames(o.Schema).Equals(o.Schema, schema)).Select(o => o.Kind == ObjectKind.Synonym ? Resolve(o) : o)
                .Where(o => o.Kind is ObjectKind.Func or ObjectKind.Tvf or ObjectKind.Proc).Distinct()
            : [];

    public static bool IsRelation(SnapObject o) => o.Kind is ObjectKind.Table or ObjectKind.View;

    /// <summary>A relation of the engine's bundled system catalog (item 6), not of the snapshot.</summary>
    public static bool IsSystem(SnapObject o) => o.Id < 0 && o.Note == Querithm.Intelligence.Catalog.SystemCatalog.SystemNote;
}

/// <summary>
/// A fact a dialect reads from a document's statements (DuckDB's USE / SET schema, MySQL's USE, Oracle's ALTER SESSION
/// SET CURRENT_SCHEMA), on the same cached document completion reads next — read in part as it changes (§14 #5f). Each of
/// these scans used to lex and split the whole text again on every keystroke.
/// </summary>
public static class DocumentStatements
{
    /// <summary>
    /// What <paramref name="read"/> finds in the statements of <paramref name="text"/> as <paramref name="rules"/> read it, in
    /// text order: a value and the offset it stands at, taken from the tokens it is given. It gets each statement's tokens
    /// (in a list that is used again for the next one) and whether it starts a unit
    /// (<see cref="PgCompletionRules.StartsUnit"/>), and its answer must depend on these and <paramref name="key"/> alone: it
    /// is kept with the statement through every edit elsewhere. Nothing for a <paramref name="cursor"/> in a string or
    /// comment that runs on (<see cref="PgDocument.At"/>), where completion answers with nothing.
    /// </summary>
    public static IReadOnlyList<(int At, T Value)> Scan<T>(PgCompletionRules rules, string text, string? docId, int cursor, string key, Func<List<PgToken>, bool, (int At, T Value)?> read)
    {
        using var _ = PgCompletionRules.Use(rules);
        try
        {
            return PgDocument.At(text, docId ?? "", Math.Clamp(cursor, 0, text.Length))?.Facts(key, read) ?? [];
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // Read outside completion's own catch: a fault here answers as if the document switched nothing (no schema
            // change), and completion goes on — never a failed request instead of a list (review 2026-12-02).
            PgTier2Completion.Report(e);
            return [];
        }
    }
}
