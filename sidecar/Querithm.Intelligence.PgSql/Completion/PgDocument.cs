using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Querithm.Contract;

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
/// One document's tokens, cached per docId while the text is unchanged: the outer statements, each dollar-quoted body
/// (tokenized on first use), and the temp tables the script creates. Nothing here ever throws on malformed text.
/// </summary>
sealed class PgDocument
{
    static readonly ConcurrentDictionary<string, PgDocument> Cache = new(StringComparer.Ordinal);

    public PgCompletionRules Rules { get; }

    public string Text { get; }
    public List<PgToken> Raw { get; }
    readonly ConcurrentDictionary<int, List<PgToken>> _bodies = new();
    List<ScriptTable>? _tables;
    List<List<PgToken>>? _statements;

    /// <summary>
    /// The outer statements, split once per document: re-splitting a 10,000-statement script on every completion call cost
    /// 162 ms of a 182 ms median (Stopwatch profile, bench #5.sqlite, 2026-10-31).
    /// </summary>
    // Published with a barrier (fourth round, M7): completion and signature share a document across threads.
    public List<List<PgToken>> Statements => Volatile.Read(ref _statements) ?? Publish(ref _statements, Rules.Statements(Text, Raw));

    static T Publish<T>(ref T? field, T value) where T : class => Interlocked.CompareExchange(ref field, value, null) ?? value;

    PgDocument(string text, PgCompletionRules rules)
    {
        Text = text;
        Rules = rules;
        Raw = rules.Tokenize(text);
    }

    /// <summary>A document read in part (<see cref="Incremental"/>): its tokens and statements are already known.</summary>
    PgDocument(string text, PgCompletionRules rules, List<PgToken> raw, List<List<PgToken>> statements, bool[] units, int[] starts, bool carriesState)
    {
        Text = text;
        Rules = rules;
        Raw = raw;
        _statements = statements;
        _units = units;
        _starts = starts;
        _carriesState = carriesState ? 2 : 1;
    }

    public static PgDocument Get(string text, string docId)
    {
        var rules = PgCompletionRules.Current;
        var key = (rules.DocumentKey ?? rules.Id) + "|" + docId;
        if (Cache.TryGetValue(key, out var d))
        {
            if (string.Equals(d.Text, text, StringComparison.Ordinal)) return d;
            // §14 #5f: a keystroke in a long script changes one statement; reading all of it again cost 150–650 ms a key on
            // a 1 MB script (most of it tokenizing, splitting and the collections they allocate).
            if (text.Length >= IncrementalMinChars && Incremental(d, text, rules) is { } changed)
            {
                BackgroundBuild.Supersede("doc:" + key);
                Store(key, changed);
                return changed;
            }
        }
        if (text.Length >= BackgroundBuild.MinChars)
            return BackgroundBuild.Run("doc:" + key, text, () =>
            {
                using var scope = PgCompletionRules.Use(rules);
                var doc = new PgDocument(text, rules);
                _ = doc.Statements; // split here too, not on the next request
                // And the script's table changes: a scan of the whole document, which a request on a long one could never
                // finish within its deadline — cancelled before it was kept, it began again on every request and none ever
                // answered (dev CI run 48219890129). Read here once; an edit then keeps them (Incremental).
                // A scan that fails (never seen: the code is written not to throw on any text) must not cost the document,
                // as it did not before: it is kept, and a request that asks for the table changes meets the error then.
                try { _ = doc.ScriptTablesNamed(""); }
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

    internal const int MaxDocuments = 64;

    /// <summary>A text this long is read again in part when it changes; a shorter one is read whole (a few milliseconds).</summary>
    internal const int IncrementalMinChars = 32_768;

    /// <summary>
    /// Characters kept between a change and the statements read again around it: a token's kind or end may depend on a
    /// few characters after it (<c>--</c>, <c>$tag$</c>, <c>/*!</c>), so one ending this close to the change is read again.
    /// </summary>
    const int Margin = 16;

    /// <summary>Times a re-read region grows (four times as many statements after the change each time) before the whole text is read.</summary>
    const int MaxWidenings = 4;

    /// <summary>Documents built in part since the start (tests).</summary>
    internal static int IncrementalBuilds => Volatile.Read(ref _incrementalBuilds);
    static int _incrementalBuilds;

    bool[]? _units;
    int[]? _starts;
    /// <summary>0 not read yet, 1 false, 2 true: one int, read and written whole by threads that share the document.</summary>
    int _carriesState;

    /// <summary>Whether statement <paramref name="i"/> starts where the dialect reads afresh (<see cref="PgCompletionRules.StartsUnit"/>).</summary>
    public bool StartsUnit(int i) => Units[i];

    bool[] Units => Volatile.Read(ref _units) ?? Publish(ref _units, Statements.Select(s => Rules.StartsUnit?.Invoke(s) ?? true).ToArray());

    /// <summary>Each statement's first token offset; -1 for an empty one.</summary>
    int[] Starts => Volatile.Read(ref _starts) ?? Publish(ref _starts, Statements.Select(s => s.Count > 0 ? s[0].Offset : -1).ToArray());

    bool CarriesState
    {
        get
        {
            var s = Volatile.Read(ref _carriesState);
            if (s == 0) Volatile.Write(ref _carriesState, s = Rules.CarriesState?.Invoke(Raw) == true ? 2 : 1);
            return s == 2;
        }
    }

    /// <summary>
    /// <paramref name="text"/> read as <paramref name="old"/> changed: the old tokens and statements before the change and
    /// after it are kept (those after it moved by the change's length), and only the statements around the change are read
    /// again — from a unit start before it to the end of a unit after it, which must come out as it was. Null when that
    /// cannot be shown (the change opened a string or comment that runs on, a dialect whose state crosses statements, a
    /// change in the first or last statements of a short script): the caller reads the whole text.
    /// </summary>
    static PgDocument? Incremental(PgDocument old, string text, PgCompletionRules rules)
    {
        if (old.Text.Length < IncrementalMinChars || old.CarriesState) return null;
        var o = old.Text;
        var sts = old.Statements;
        var starts = old.Starts;
        if (sts.Count < 4 || starts.Contains(-1)) return null;
        var p = o.AsSpan().CommonPrefixLength(text);
        var room = Math.Min(o.Length, text.Length) - p;
        var s = 0;
        while (s < room && o[o.Length - 1 - s] == text[text.Length - 1 - s]) s++;
        var delta = text.Length - o.Length;
        var oldEditEnd = o.Length - s;

        // Left: the last unit start at least Margin before the change, then one unit start further back.
        var a = LastAtOrBefore(starts, p - Margin);
        while (a >= 0 && !old.StartsUnit(a)) a--;
        if (a >= 0) a--;
        while (a >= 0 && !old.StartsUnit(a)) a--;
        var from = a < 0 ? 0 : starts[a];
        var leftStatements = a < 0 ? 0 : a;
        var raw = old.Raw;
        var leftRaw = a < 0 ? 0 : FirstAtOrAfter(raw, from);
        if (a >= 0 && (leftRaw >= raw.Count || raw[leftRaw].Offset != from)) return null;

        // Right: the first unit start at least Margin after the change; the statements up to the next unit start must be read
        // again exactly as they were.
        var b = FirstAtOrAfter(starts, oldEditEnd + Margin);
        for (var widen = 0; widen <= MaxWidenings; widen++)
        {
            while (b < sts.Count && !old.StartsUnit(b)) b++;
            var c = b + 1;
            while (c < sts.Count && !old.StartsUnit(c)) c++;
            if (b >= sts.Count) c = sts.Count;
            var to = c < sts.Count ? starts[c] + delta : text.Length; // exclusive, in the new text
            if (to - from > text.Length / 2) return null; // as much as reading it whole
            // A pass over the whole text before tokenizing (DuckDB's Unicode spaces) must see the region and the text after it
            // as it did; checked first, as it is cheaper than the region's read (external review 2026-12-03 item 2).
            if (rules.SameInPart?.Invoke(o, text, from, to) == false) return null;
            var middle = Read(text, from, to, a < 0 ? 0 : raw[leftRaw].Line, rules);
            if (middle == null) return null;
            var (midRaw, midStatements, midUnits) = middle.Value;
            if (rules.CarriesState?.Invoke(midRaw) == true) return null;
            // The first unit read again must come out as it was (review 2026-12-02: read on its own, a region starting at an
            // Oracle statement that began mid-line made a client command of `SET …`, which a whole read keeps as SQL).
            if (a >= 0)
            {
                var aEnd = a + 1;
                while (aEnd < sts.Count && !old.StartsUnit(aEnd)) aEnd++;
                if (!SameRegion(old, a, aEnd, 0, midRaw, midStatements, midUnits, 0, toEnd: false)) return null;
            }
            if (b < sts.Count && !SameRegion(old, b, c, delta, midRaw, midStatements, midUnits, midStatements.Count - (c - b), toEnd: true))
            {
                b = Math.Min(sts.Count, c + (4 << (2 * widen)));
                continue;
            }

            // The statements of the new text: before, read again, after (moved).
            var oldRightRaw = c < sts.Count ? FirstAtOrAfter(raw, starts[c]) : raw.Count;
            if (c < sts.Count && (oldRightRaw >= raw.Count || raw[oldRightRaw].Offset != starts[c])) return null;
            // The tokenizer's own count (DuckDB's does not count every newline), from the first statement read again unchanged.
            var lineDelta = b < sts.Count ? midStatements[midStatements.Count - (c - b)][0].Line - sts[b][0].Line : 0;
            var newRaw = new List<PgToken>(leftRaw + midRaw.Count + raw.Count - oldRightRaw);
            newRaw.AddRange(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(raw)[..leftRaw]);
            newRaw.AddRange(midRaw);
            for (var i = oldRightRaw; i < raw.Count; i++)
            {
                Tier2Cancellation.Check(i);
                newRaw.Add(Moved(raw[i], delta, lineDelta));
            }
            var keepFrom = b < sts.Count ? midStatements.Count - (c - b) : midStatements.Count; // the re-read copies of b..c-1 are dropped for the moved old ones
            var newStatements = new List<List<PgToken>>(leftStatements + keepFrom + sts.Count - b);
            var units = new List<bool>(newStatements.Capacity);
            var newStarts = new List<int>(newStatements.Capacity);
            for (var i = 0; i < leftStatements; i++) { newStatements.Add(sts[i]); units.Add(old.StartsUnit(i)); newStarts.Add(starts[i]); }
            for (var i = 0; i < keepFrom; i++)
            {
                var st = midStatements[i];
                if (st.Count == 0) return null;
                newStatements.Add(st);
                units.Add(midUnits[i]);
                newStarts.Add(st[0].Offset);
            }
            for (var i = b; i < sts.Count; i++)
            {
                Tier2Cancellation.Check(i);
                var moved = new List<PgToken>(sts[i].Count);
                foreach (var t in sts[i]) moved.Add(Moved(t, delta, lineDelta));
                newStatements.Add(moved);
                units.Add(old.StartsUnit(i));
                newStarts.Add(starts[i] + delta);
            }
            Interlocked.Increment(ref _incrementalBuilds);
            var doc = new PgDocument(text, rules, newRaw, newStatements, units.ToArray(), newStarts.ToArray(), carriesState: false);
            // The script's table changes outside the region read again are kept too (review 2026-12-02: scanning them again
            // walked every token and tokenized every dollar-quoted body of the script on each keystroke).
            // Only when the old document has them: else they stay lazy, never a scan of the whole old text on a keystroke
            // whose requests do not ask for them (review 2026-12-03).
            if (Volatile.Read(ref old._tables) is { } oldTables)
                doc._tables = TablesAround(oldTables, from, c < sts.Count ? starts[c] : int.MaxValue, delta, doc.ScanTables(from, to));
            return doc;
        }
        return null;
    }

    /// <summary>Tokens and statements of text[from..to), at their offsets in the whole text; null when it cannot be read.</summary>
    /// <param name="line">The line of the old token at <paramref name="from"/> (the text before it is unchanged).</param>
    static (List<PgToken> Raw, List<List<PgToken>> Statements, bool[] Units)? Read(string text, int from, int to, int line, PgCompletionRules rules)
    {
        var part = text[from..to];
        var raw = rules.Tokenize(part);
        var statements = rules.Statements(part, raw);
        // Asked of the lists the dialect made (Oracle marks them), before they are replaced by moved copies.
        var units = statements.Select(st => rules.StartsUnit?.Invoke(st) ?? true).ToArray();
        if (from == 0) return (raw, statements, units);
        if (raw.Count == 0 || raw[0].Offset != 0) return null; // the part must start with the token the old text had there
        // Lines count from the part's first line: the whole text's line there is the old token's.
        var lineShift = line - raw[0].Line;
        for (var i = 0; i < raw.Count; i++) raw[i] = Moved(raw[i], from, lineShift);
        for (var k = 0; k < statements.Count; k++)
        {
            var st = statements[k];
            // A statement may share the token list with raw (GetRange copies, but a dialect may hand back its own lists).
            var moved = new List<PgToken>(st.Count);
            foreach (var t in st) moved.Add(Moved(t, from, lineShift));
            statements[k] = moved;
        }
        return (raw, statements, units);
    }

    /// <summary>
    /// Statements b..c-1 of the old document, moved by delta, are the ones read again from <paramref name="at"/> on — token
    /// for token, each starting a unit where it did — and so are the tokens from statement b up to statement c (to the end
    /// of the region when c is past the last statement); with <paramref name="toEnd"/>, the region ends there.
    /// </summary>
    static bool SameRegion(PgDocument old, int b, int c, int delta, List<PgToken> midRaw, List<List<PgToken>> midStatements, bool[] midUnits, int at, bool toEnd)
    {
        var n = c - b;
        if (at < 0 || at + n > midStatements.Count) return false;
        for (var k = 0; k < n; k++)
        {
            var was = old.Statements[b + k];
            var now = midStatements[at + k];
            if (was.Count != now.Count || old.StartsUnit(b + k) != midUnits[at + k]) return false;
            for (var i = 0; i < was.Count; i++)
                if (!Same(was[i], now[i], delta)) return false;
        }
        var from = old.Starts[b];
        var oldRaw = old.Raw;
        var oi = FirstAtOrAfter(oldRaw, from);
        var mi = FirstAtOrAfter(midRaw, from + delta);
        var end = c < old.Statements.Count ? old.Starts[c] : int.MaxValue;
        for (; oi < oldRaw.Count && oldRaw[oi].Offset < end; oi++, mi++)
            if (mi >= midRaw.Count || !Same(oldRaw[oi], midRaw[mi], delta)) return false;
        // The region ends here: the tokenizer stands where it stood when statement c starts.
        return !toEnd || mi == midRaw.Count;
    }

    static bool Same(PgToken was, PgToken now, int delta) =>
        was.Kind == now.Kind && was.Offset + delta == now.Offset && was.Length == now.Length && string.Equals(was.Text, now.Text, StringComparison.Ordinal);

    /// <summary>A token moved by the change; a token a dialect made up (line 0, MySQL's ';' after a statement) keeps line 0.</summary>
    static PgToken Moved(PgToken t, int delta, int lineDelta) => t with { Offset = t.Offset + delta, Line = t.Line == 0 ? 0 : t.Line + lineDelta };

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

    static int FirstAtOrAfter(List<PgToken> tokens, int offset)
    {
        int lo = 0, hi = tokens.Count;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if (tokens[mid].Offset < offset) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    readonly ConcurrentDictionary<string, object?> _memo = new(StringComparer.Ordinal);

    /// <summary>A fact a dialect reads from the whole document's statements (its USE / schema switches), once per text.</summary>
    internal T Memo<T>(string key, Func<PgDocument, T> scan) => (T)_memo.GetOrAdd(key, (_, d) => scan(d), this)!;

    internal static long CachedChars => Cache.Values.Sum(doc => (long)doc.Text.Length);

    /// <summary>M12: drops the document under every dialect's key (rules.Id|docId).</summary>
    internal static void Forget(string docId)
    {
        var suffix = "|" + docId;
        foreach (var key in Cache.Keys)
            if (key.EndsWith(suffix, StringComparison.Ordinal)) Cache.TryRemove(key, out _);
    }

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

    /// <summary>The raw tokens of a dollar-quoted body, with absolute offsets.</summary>
    public List<PgToken> Body(PgToken dollar) => _bodies.GetOrAdd(dollar.Offset, _ =>
    {
        var tag = TagLength(dollar);
        var inner = Terminated(dollar) ? dollar.Text[tag..^tag] : dollar.Text[tag..];
        var shift = dollar.Offset + tag;
        var list = Rules.Tokenize(inner);
        for (var i = 0; i < list.Count; i++) list[i] = list[i] with { Offset = list[i].Offset + shift };
        return list;
    });

    readonly ConcurrentDictionary<List<PgToken>, List<Tok>> _code = new(ReferenceEqualityComparer.Instance);

    /// <summary>The code tokens of the document or of one of its bodies (raw lists from <see cref="Raw"/> / <see cref="Body"/>), converted once.</summary>
    public List<Tok> CodeOf(List<PgToken> raw) => _code.GetOrAdd(raw, Code);

    /// <summary>A dollar string that holds code: after AS (a routine) or DO (an anonymous block), where the dialect has such bodies.</summary>
    public static bool IsBody(List<PgToken> raw, int index)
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
    public List<ScriptTable> ScriptTables => Volatile.Read(ref _tables) ?? Publish(ref _tables, ScanTables(0, int.MaxValue));

    /// <summary>
    /// This document's table changes before <paramref name="from"/> and from <paramref name="rightFrom"/> on (moved by
    /// <paramref name="delta"/>), with <paramref name="middle"/> (those of the region read again) between them.
    /// </summary>
    static List<ScriptTable> TablesAround(List<ScriptTable> all, int from, int rightFrom, int delta, List<ScriptTable> middle)
    {
        var list = new List<ScriptTable>(all.Count + middle.Count);
        foreach (var t in all) if (t.Offset < from) list.Add(t);
        list.AddRange(middle);
        foreach (var t in all) if (t.Offset >= rightFrom) list.Add(t.Moved(delta));
        return list;
    }

    Dictionary<string, List<ScriptTable>>? _tablesByName;

    /// <summary>The script's changes to tables of this name, in text order (names compare by the dialect's rules).</summary>
    public List<ScriptTable> ScriptTablesNamed(string name)
    {
        var byName = Volatile.Read(ref _tablesByName) ?? Publish(ref _tablesByName, ScriptTables.GroupBy(t => t.Name, Rules.Names).ToDictionary(g => g.Key, g => g.ToList(), Rules.Names));
        return byName.TryGetValue(name, out var list) ? list : [];
    }

    /// <summary>The table changes of the outer text in [<paramref name="from"/>, <paramref name="to"/>) and of the bodies there, in text order.</summary>
    List<ScriptTable> ScanTables(int from, int to)
    {
        // Names fold by this document's dialect, whoever asks first: the list is cached with the document.
        using var rules = PgCompletionRules.Use(Rules);
        var list = new List<ScriptTable>();
        // Fourth round (H5): bodies inside bodies are read at most 8 deep (DO $a0$ DO $a1$ … 5,000 deep recursed once per
        // level and re-tokenized each inner text); a table created deeper is not offered.
        void Scan(List<PgToken> raw, int level, int start, int end, (int Start, int End) body)
        {
            // Code tokens are made only from a CREATE / ALTER / DROP … TABLE on: converting a 1 MB script's tokens on every
            // keystroke to find a few cost about 4–8 % of each request (§14 #5f).
            for (var r = start; r < end; r++)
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
            for (var i = start; i < end; i++)
                if (level < 8 && raw[i].Kind == PgTokenKind.DollarString && IsBody(raw, i))
                {
                    var inner = Body(raw[i]);
                    Scan(inner, level + 1, 0, inner.Count, level == 0 ? (raw[i].Offset, raw[i].Offset + raw[i].Length) : body);
                }
        }
        // Statement by statement: a change never reads past its statement's end (an unclosed '(' made a CREATE swallow the
        // statements after it, which a document read in part could not reproduce — review 2026-12-02).
        var sts = Statements;
        var starts = Starts;
        for (var k = from <= 0 ? 0 : FirstAtOrAfter(starts, from); k < sts.Count && starts[k] < to; k++)
        {
            Tier2Cancellation.Check(k);
            // A routine written as one statement (MySQL / MariaDB stored programs, SQLite triggers) is a body of its own:
            // its DDL runs with the routine (review 2026-12-02), as a PL/pgSQL body's does.
            // Only a statement that starts with CREATE can be one (IsRoutine): its leading tokens are built only then. Built
            // for every statement, the scan of a 1.9 MB script took 171–434 ms (MySQL, SQLite; local Debug runs, 2026-12-09),
            // now 30–56 ms; PostgreSQL skips the check (DollarBodiesAreCode).
            var routine = !Rules.DollarBodiesAreCode && FirstCode(sts[k]) is { } first && first.Is("CREATE")
                          && PgCompletionContext.IsRoutine(Code(sts[k].Where(t => !t.IsTrivia).Take(16)));
            if (starts[k] >= 0) Scan(sts[k], 0, 0, sts[k].Count, routine ? (sts[k][0].Offset, sts[k][^1].Offset + sts[k][^1].Length) : (-1, -1));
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
sealed record ScriptTable(string Name, int Offset, List<Tok> Definition)
{
    public string? Schema { get; init; }
    public bool Temporary { get; init; }
    public TableChange Change { get; init; } = TableChange.Create;
    /// <summary>ADD: each column definition; DROP COLUMN: each column name (its first token).</summary>
    public List<List<Tok>> Columns { get; init; } = [];
    /// <summary>The routine body (its dollar-quoted text) the change is written in; (-1, -1) in the outer script.</summary>
    public (int Start, int End) Body { get; init; } = (-1, -1);

    /// <summary>The same change after the text before it grew by <paramref name="delta"/>.</summary>
    public ScriptTable Moved(int delta) => this with
    {
        Offset = Offset + delta,
        Definition = Definition.Select(t => t with { Offset = t.Offset + delta }).ToList(),
        Columns = Columns.Select(c => c.Select(t => t with { Offset = t.Offset + delta }).ToList()).ToList(),
        Body = Body.Start < 0 ? Body : (Body.Start + delta, Body.End + delta),
    };
}

/// <summary>A column as completion shows it.</summary>
/// <param name="Pk">A primary-key column of a snapshot table (the webview lists key columns first, CompletionItem.Pk).</param>
sealed record Col(string Name, string? Type, bool Pk = false);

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
        bool SameSchema(SnapObject o, string s) => IsRelation(o) ? rules.SchemaNames(o.Schema).Equals(o.Schema, s) : Names.Equals(o.Schema, s);
        if (schema != null) return hits.FirstOrDefault(o => SameSchema(o, schema));
        if (hits.Count > 1 && hits.Any(o => !IsSystem(o))) hits = hits.Where(o => !IsSystem(o)).ToList();
        return hits.FirstOrDefault(o => SameSchema(o, DefaultSchema))
               ?? SearchPath.Select(p => hits.FirstOrDefault(o => SameSchema(o, p))).FirstOrDefault(o => o != null)
               ?? (hits.Count == 1 ? hits[0] : hits.FirstOrDefault(o => o.Schema != "pg_catalog"));
    }

    /// <summary>Routines by name (a synonym of one included: the routine it stands for), in <paramref name="schema"/> when given.</summary>
    public IEnumerable<SnapObject> Routines(string? schema, string name) =>
        ByName.TryGetValue(name, out var list)
            ? list.Where(o => schema == null || Names.Equals(o.Schema, schema)).Select(o => o.Kind == ObjectKind.Synonym ? Resolve(o) : o)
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
    /// <paramref name="scan"/> over the statements of <paramref name="text"/> as <paramref name="rules"/> read it, once per
    /// text and <paramref name="key"/>; the scan gets each statement and whether it starts a unit
    /// (<see cref="PgCompletionRules.StartsUnit"/>).
    /// </summary>
    public static T Scan<T>(PgCompletionRules rules, string text, string? docId, string key, Func<IReadOnlyList<List<PgToken>>, Func<int, bool>, T> scan)
    {
        using var _ = PgCompletionRules.Use(rules);
        try
        {
            var doc = PgDocument.Get(text, docId ?? "");
            return doc.Memo(key, d => scan(d.Statements, d.StartsUnit));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // Read outside completion's own catch: a fault here answers as if the document switched nothing (no schema
            // change), and completion goes on — never a failed request instead of a list (review 2026-12-02).
            PgTier2Completion.OnError?.Invoke(e);
            return scan([], _ => true);
        }
    }
}
