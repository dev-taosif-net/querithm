using Microsoft.SqlServer.TransactSql.ScriptDom;
using Querithm.Contract;
using Querithm.Contract.Providers;

namespace Querithm.Intelligence.TSql;

/// <summary>A parsed document: AST, tokens and errors, cached per text (§9: reused across lang.* calls).</summary>
public sealed class ParsedScript
{
    public required string Text { get; init; }
    public required TSqlScript? Script { get; init; }
    public required IList<TSqlParserToken> Tokens { get; init; }
    public required IList<ParseError> Errors { get; init; }
    public required BatchInfo[] Batches { get; init; }
}

public static class TSqlParsing
{
    /// <param name="Owner">For a loose parse made for a document (<see cref="ParseTransient"/>): that document, so lang.forget reaches it.</param>
    sealed record CacheEntry(string Text, ParsedScript Parsed, string? Owner = null);

    /// <summary>
    /// M12: how many documents keep their last parse. Each entry holds a full ScriptDom AST and token stream, the heaviest
    /// per-document state in the sidecar (a 10,000-line procedure retains 24 MiB, GC.GetTotalMemory, 2026-11-03), and it only
    /// pays off while lang.* calls for the same text arrive: diagnostics and folding of the version being edited, folding
    /// again when a tab is shown. 16 covers the visible editors and the tabs switched between; lang.forget drops a closed
    /// tab's or deleted cell's entry at once. Before, every document ever opened kept its parse.
    /// </summary>
    public const int MaxDocuments = 16;

    /// <summary>
    /// Parses by text alone (lang.classify, the run's classification right after the editor parsed the same text): at least
    /// <see cref="MaxDocuments"/> (8a review), so every document still cached keeps its text reachable for the run that
    /// follows its edit. Mostly the same entries as <see cref="ByDoc"/>; dynamic SQL literals are never cached.
    /// </summary>
    public const int MaxTexts = MaxDocuments;

    /// <summary>
    /// Parses by text alone that no document holds (a run, lang.classify, lang.format of text the editor did not parse):
    /// the newest few only, so a run that parses the same text again right after (classification, then the plan) still
    /// hits. Memory audit 2026-11-27 N-S2: before, each one took a <see cref="ByHash"/> slot that no lang.forget could reach,
    /// up to 16 full trees of scripts already run.
    /// </summary>
    public const int MaxLooseTexts = 2;

    static readonly LruCache<string, CacheEntry> ByDoc = new(MaxDocuments);
    // The parses documents hold, by text (the run right after the editor parsed the same text reuses the tree).
    static readonly LruCache<int, CacheEntry> ByHash = new(MaxTexts);
    static readonly LruCache<int, CacheEntry> Loose = new(MaxLooseTexts);

    /// <summary>Documents holding a parse (tests).</summary>
    internal static int CachedDocuments => ByDoc.Count;
    internal static int CachedTexts => ByHash.Count;
    internal static int CachedLooseTexts => Loose.Count;
    internal static bool IsCached(string docId) => ByDoc.Contains(docId);
    internal static bool IsCachedText(string text) => Peek(ByHash, text) != null || Peek(Loose, text) != null;

    static CacheEntry? Peek(LruCache<int, CacheEntry> cache, string text) =>
        cache.TryGet(text.GetHashCode(), out var e) && e.Text == text ? e : null;

    public static TSqlParser NewParser() => new TSql160Parser(initialQuotedIdentifiers: true);

    /// <summary>
    /// Frames open at once past which text is not parsed: parentheses, CASE … END and BEGIN … END blocks, and a run of
    /// NOT / ~ (each nests one level). <see cref="DeepStack"/> holds 64,000 parentheses and 250,000 nested BEGINs or CASEs.
    /// </summary>
    public const int MaxNesting = 10_000;

    /// <summary>
    /// Chain operators (OR, AND, arithmetic, NOT, JOIN, UNION / EXCEPT / INTERSECT) in one statement, plus
    /// <see cref="ControlFlowWeight"/> per IF / WHILE in the batch, past which text is not parsed. A single chain of
    /// 1,000,000 terms parses on <see cref="DeepStack"/> (a parse measured on Windows; walking the tree, below, sets the
    /// limit now), and 250,000 nested IFs do: one IF level costs about as much
    /// stack as four chain terms (on a pool thread 1,000 nested IFs parsed against 8,000 chain terms), so a chain inside
    /// nested IFs stays within the stack too. A statement's chain ends at its <c>;</c> or at the next statement verb outside
    /// parentheses (INSERT, UPDATE, DECLARE, EXEC …; not SELECT, which UNION chains), a batch's IFs at GO: a script of
    /// many short statements is not refused for its total size (completion audit 2026-11-25 review).
    /// A JOIN, APPLY, PIVOT or set operator counts <see cref="FromItemWeight"/>. 2026-12-08: lowered from 750,000. Walking a parsed chain (a TSqlFragmentVisitor) takes more stack than parsing it,
    /// and on Linux (CI's ubuntu-24.04) the walk overflowed the deep stack after about 668,000 chained ORs inside 9,990
    /// parentheses, which ended the test host; 400,000 leaves about 40 % below that.
    /// </summary>
    public const int MaxChainOperators = 400_000;

    /// <summary>Chain terms one IF or WHILE counts for (see <see cref="MaxChainOperators"/>).</summary>
    public const int ControlFlowWeight = 4;

    /// <summary>
    /// Chain terms one JOIN, CROSS / OUTER (APPLY), PIVOT / UNPIVOT or set operator (UNION, EXCEPT, INTERSECT) counts for
    /// in the parse's limit (2026-12-08). Querithm's own walks over a FROM clause or a set operation recurse once per
    /// item (`ResultSources.Flatten`, completion's `Scope.Flatten`, the reference finder's `Collect`, `SelectItems`), at
    /// about 600 B a level in Release and 930 B in Debug on Windows against ScriptDom's 160 B per OR; 390,000 JOINs
    /// overflowed the deep stack in a Debug build. Weighted 6, a statement holds at most about 66,000 of them.
    /// </summary>
    public const int FromItemWeight = 6;

    /// <summary>
    /// The ScriptDom parse every caller uses: lexes once, refuses text nested or chained beyond what <see cref="DeepStack"/>
    /// holds (it then reports one parse error saying so — the classifier counts unparsed text as destructive on
    /// production, §6), and parses the tokens on a deep stack. Errors are what <c>Parse(TextReader)</c> reports: the
    /// lexer's when it has any (an unclosed string, bracket or comment), else the parser's.
    /// </summary>
    public static TSqlFragment? ParseText(TSqlParser parser, string text, out IList<ParseError> errors) =>
        ParseText(parser, text, out errors, out _, out _);

    /// <summary><see cref="ParseText(TSqlParser, string, out IList{ParseError})"/>, also giving the tokens it lexed and whether it refused them.</summary>
    static TSqlFragment? ParseText(TSqlParser parser, string text, out IList<ParseError> errors, out IList<TSqlParserToken> tokens, out bool refused) =>
        ParseText(parser, text, out errors, out tokens, out refused, MaxNesting, MaxChainOperators);

    /// <param name="maxNesting">The nesting limit (<see cref="MaxNesting"/>, less for dynamic SQL inside an open walk).</param>
    /// <param name="maxChain">The chain limit (<see cref="MaxChainOperators"/>, less for dynamic SQL inside an open walk).</param>
    static TSqlFragment? ParseText(TSqlParser parser, string text, out IList<ParseError> errors, out IList<TSqlParserToken> tokens, out bool refused, int maxNesting, long maxChain)
    {
        if (Lex(parser, text, out var lexErrors) is not { } lexed)
        {
            errors = lexErrors;
            tokens = [];
            refused = true;
            return null;
        }
        tokens = lexed;
        if (TooDeep(lexed, maxNesting, maxChain) is { } why)
        {
            errors = [new ParseError(0, 0, 1, 1, why)];
            refused = true;
            return null;
        }
        refused = false;
        var (fragment, parseErrors) = DeepStack.Run(() => (parser.Parse(lexed, out var e), e));
        errors = lexErrors.Count > 0 ? lexErrors : parseErrors;
        return fragment;
    }

    /// <summary>
    /// Comment openers (<c>/*</c>) past which <see cref="Lex"/> lexes on <see cref="DeepStack"/>. ScriptDom's lexer recurses
    /// once per nested comment, and one comment is one token, so <see cref="TooDeep(IList{TSqlParserToken})"/> never sees
    /// the depth. Measured 2026-11-26, ScriptDom 180.140.0, Windows: on a 1 MB stack 2,000 nested comments lex and 5,000
    /// overflow (ending the process); on DeepStack 10,000 lex in 84 ms and 1,000,000 in 14.5 s. Text with fewer openers
    /// cannot nest deeper than this, so it lexes inline with no thread start.
    /// </summary>
    public const int SmallStackComments = 200;

    /// <summary>
    /// The one way to lex T-SQL text: ScriptDom's token stream, lexed on <see cref="DeepStack"/> when the text holds more
    /// than <see cref="SmallStackComments"/> comment openers, or null (with one error saying why) when its comments nest
    /// more than <see cref="MaxNesting"/> levels deep. Every caller that lexes text it did not write goes through here.
    /// </summary>
    public static IList<TSqlParserToken>? Lex(TSqlParser parser, string text, out IList<ParseError> errors)
    {
        if (!MoreCommentOpeners(text, SmallStackComments)) return parser.GetTokenStream(new StringReader(text), out errors);
        if (CommentNesting(text) > MaxNesting)
        {
            errors = [new ParseError(0, 0, 1, 1, $"This script nests comments (/* inside /* … */) more than {MaxNesting:N0} levels deep, too deep to analyse.")];
            return null;
        }
        var (tokens, lexErrors) = DeepStack.Run(() => (parser.GetTokenStream(new StringReader(text), out var e), e));
        errors = lexErrors;
        return tokens;
    }

    /// <summary>Whether <paramref name="text"/> holds more than <paramref name="limit"/> <c>/*</c> (stops counting there).</summary>
    static bool MoreCommentOpeners(string text, int limit)
    {
        var count = 0;
        for (var i = text.IndexOf("/*", StringComparison.Ordinal); i >= 0; i = text.IndexOf("/*", i + 2, StringComparison.Ordinal))
            if (++count > limit) return true;
        return false;
    }

    /// <summary>
    /// How deep the text's block comments nest, by the lexer's own rules on characters: outside a comment a <c>--</c>
    /// comment, a <c>'…'</c> string, a <c>"…"</c> or <c>[…]</c> name (doubled closers escape) hide <c>/*</c>; inside one
    /// only <c>/*</c> and <c>*/</c> count. An unclosed string or name runs to the end, as ScriptDom reads it.
    /// </summary>
    internal static int CommentNesting(string text)
    {
        int depth = 0, max = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            var next = i + 1 < text.Length ? text[i + 1] : '\0';
            if (depth > 0)
            {
                if (c == '/' && next == '*') { if (++depth > max) max = depth; i++; }
                else if (c == '*' && next == '/') { depth--; i++; }
                continue;
            }
            switch (c)
            {
                case '/' when next == '*':
                    depth = 1;
                    if (max == 0) max = 1;
                    i++;
                    break;
                case '-' when next == '-':
                    // ScriptDom ends a line comment at a lone \r too (measured 2026-11-26): `--x\r/* …` opens a comment.
                    i = text.IndexOfAny(['\r', '\n'], i + 2);
                    if (i < 0) return max;
                    break;
                case '\'' or '"' or '[':
                    var close = c == '[' ? ']' : c;
                    for (i++; ; i += 2)
                    {
                        i = text.IndexOf(close, i);
                        if (i < 0) return max;
                        if (i + 1 >= text.Length || text[i + 1] != close) break; // a doubled closer escapes
                    }
                    break;
            }
        }
        return max;
    }

    /// <summary>Why <paramref name="tokens"/> are too deep to parse safely, or null.</summary>
    public static string? TooDeep(IList<TSqlParserToken> tokens) => TooDeep(tokens, MaxNesting, MaxChainOperators);

    /// <summary><see cref="TooDeep(IList{TSqlParserToken})"/> with other limits (tests use small ones).</summary>
    /// <param name="controlWeight">
    /// Chain terms one IF / WHILE counts for: <see cref="ControlFlowWeight"/> for the parse (nested IFs cost stack); 0 for
    /// format, whose cost is a chain's length, not how many IFs a batch has (review 2026-11-26: a 5,001-line seed script
    /// of IF NOT EXISTS … INSERT was refused).
    /// </param>
    /// <param name="fromItemWeight">Chain terms a JOIN / APPLY / PIVOT / set operator counts for: <see cref="FromItemWeight"/> for
    /// the parse, 1 for format (its cost is the chain's length).</param>
    internal static string? TooDeep(IList<TSqlParserToken> tokens, int maxNesting, long maxChain, int controlWeight = ControlFlowWeight, int fromItemWeight = FromItemWeight) =>
        Measure(tokens, maxNesting, maxChain, controlWeight, fromItemWeight, out _, out _);

    /// <summary>
    /// The most chain terms (IFs weighed in) and nesting levels the parse's limits count anywhere in
    /// <paramref name="tokens"/> (OPEN-ITEMS 2026-12-08): a dynamic SQL literal is parsed and walked while the walk of
    /// the text holding it is still open on the same stack, so the literal gets only what that text leaves of each limit.
    /// </summary>
    public static (long Chain, int Nesting) Peak(IList<TSqlParserToken> tokens)
    {
        Measure(tokens, int.MaxValue, long.MaxValue, ControlFlowWeight, FromItemWeight, out var chain, out var nesting);
        return (chain, nesting);
    }

    static string? Measure(IList<TSqlParserToken> tokens, int maxNesting, long maxChain, int controlWeight, int fromItemWeight, out long peakChain, out int peakNesting)
    {
        peakChain = 0;
        peakNesting = 0;
        // Open frames: parentheses, CASE and BEGIN blocks (both closed by END), and the current run of NOT / ~.
        int parens = 0, blocks = 0, unary = 0;
        // The current statement's chain terms, and the batch's IF / WHILE count.
        long chain = 0, control = 0;
        for (var i = 0; i < tokens.Count; i++)
        {
            var type = tokens[i].TokenType;
            if (type is TSqlTokenType.WhiteSpace or TSqlTokenType.SingleLineComment or TSqlTokenType.MultilineComment) continue;
            // A run of prefix operators nests one level each. Unary + / - measured cheap (740,000 parse and walk on the deep
            // stack, 2026-11-26), but no real script holds 10,000 in a row, so they count too; a binary minus has an
            // operand before it, which ends the run.
            unary = type is TSqlTokenType.Not or TSqlTokenType.Tilde or TSqlTokenType.Plus or TSqlTokenType.Minus ? unary + 1 : 0;
            switch (type)
            {
                case TSqlTokenType.LeftParenthesis: parens++; break;
                case TSqlTokenType.RightParenthesis: if (parens > 0) parens--; break;
                case TSqlTokenType.Case: blocks++; break;
                case TSqlTokenType.Begin when OpensBlock(tokens, i): blocks++; break;
                case TSqlTokenType.End when !EndsConversation(tokens, i): if (blocks > 0) blocks--; break;
                case TSqlTokenType.If or TSqlTokenType.While: control++; break;
                // A statement's chain ends at its ';' (none inside parentheses), the batch's IFs at GO (batches parse apart).
                case TSqlTokenType.Semicolon when parens == 0: chain = 0; break;
                // T-SQL statements rarely end in ';': a verb that cannot sit between two operands of one chain starts a
                // new count too (a 10 MB generated INSERT batch without ';' was refused whole — review 2026-11-26). Not
                // SELECT: UNION / EXCEPT / INTERSECT chain SELECTs into one left-deep tree.
                // UPDATE( is a trigger's UPDATE(column) test inside an expression: `IF UPDATE(a) OR UPDATE(b) OR …` is one chain.
                case TSqlTokenType.Update when parens == 0 && NextCode(tokens, i)?.TokenType == TSqlTokenType.LeftParenthesis:
                    break;
                // MERGE JOIN is a join hint (`a INNER MERGE JOIN b`), not a MERGE statement: it must not end the chain
                // (2026-12-08 review: 500,000 `INNER MERGE JOIN`s passed the limit and overflowed ResultSources.Flatten).
                case TSqlTokenType.Merge when NextCode(tokens, i)?.TokenType == TSqlTokenType.Join:
                    break;
                case TSqlTokenType.Insert or TSqlTokenType.Delete or TSqlTokenType.Update or TSqlTokenType.Merge or TSqlTokenType.Declare
                    or TSqlTokenType.Set or TSqlTokenType.Exec or TSqlTokenType.Execute or TSqlTokenType.Print or TSqlTokenType.Raiserror
                    or TSqlTokenType.Create or TSqlTokenType.Alter or TSqlTokenType.Drop or TSqlTokenType.Truncate or TSqlTokenType.Return
                    or TSqlTokenType.Use when parens == 0:
                    chain = 0;
                    break;
                case TSqlTokenType.Go: chain = 0; control = 0; break;
                case TSqlTokenType.Or or TSqlTokenType.And or TSqlTokenType.Not or TSqlTokenType.Tilde
                    or TSqlTokenType.Plus or TSqlTokenType.Minus or TSqlTokenType.Star or TSqlTokenType.Divide or TSqlTokenType.PercentSign
                    or TSqlTokenType.Ampersand or TSqlTokenType.VerticalLine or TSqlTokenType.Circumflex:
                    chain++;
                    break;
                // CROSS / OUTER APPLY and PIVOT / UNPIVOT nest left-deep like JOIN (round-3 review 2026-11-26: 200,000
                // APPLYs ended a 16 MiB stack); CROSS JOIN and LEFT / RIGHT / FULL OUTER JOIN count twice, which only
                // refuses earlier. Each weighs FromItemWeight: Querithm's own recursive walks over these cost more stack
                // than ScriptDom's.
                case TSqlTokenType.Join or TSqlTokenType.Union or TSqlTokenType.Except or TSqlTokenType.Intersect
                    or TSqlTokenType.Cross or TSqlTokenType.Outer or TSqlTokenType.Pivot or TSqlTokenType.Unpivot:
                    chain += fromItemWeight;
                    break;
            }
            if (parens + blocks + unary > peakNesting) peakNesting = parens + blocks + unary;
            if (chain + controlWeight * control > peakChain) peakChain = chain + controlWeight * control;
            if (parens + blocks + unary > maxNesting)
                return $"This script nests parentheses, CASE, BEGIN … END and NOT more than {maxNesting:N0} levels deep, too deep to analyse.";
            if (chain + controlWeight * control > maxChain)
                return fromItemWeight > 1
                    ? $"This script has a statement with too many operators to analyse: more than {maxChain:N0}, where OR, AND and + count 1, an IF {controlWeight}, a JOIN, APPLY or UNION {fromItemWeight} and an OUTER or CROSS JOIN {2 * fromItemWeight} (about {maxChain / fromItemWeight:N0} JOINs or UNION ALL rows)."
                    : $"This script has a statement with more than {maxChain:N0} operators (OR, AND, +, UNION, JOIN, IF and similar), too many to analyse.";
        }
        return null;
    }

    /// <summary>
    /// Whether the BEGIN at <paramref name="i"/> opens a block that an END closes: not BEGIN TRAN / TRANSACTION,
    /// BEGIN DISTRIBUTED TRAN, BEGIN DIALOG [CONVERSATION] or BEGIN CONVERSATION TIMER, which are statements.
    /// </summary>
    static bool OpensBlock(IList<TSqlParserToken> tokens, int i)
    {
        var next = NextCode(tokens, i);
        if (next == null) return true;
        if (next.TokenType is TSqlTokenType.Tran or TSqlTokenType.Transaction or TSqlTokenType.Distributed) return false;
        return !(next.TokenType == TSqlTokenType.Identifier
                 && (next.Text.Equals("DIALOG", StringComparison.OrdinalIgnoreCase) || next.Text.Equals("CONVERSATION", StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>Whether the END at <paramref name="i"/> is the statement END CONVERSATION, which closes no block.</summary>
    static bool EndsConversation(IList<TSqlParserToken> tokens, int i) =>
        NextCode(tokens, i) is { TokenType: TSqlTokenType.Identifier } next && next.Text.Equals("CONVERSATION", StringComparison.OrdinalIgnoreCase);

    static TSqlParserToken? NextCode(IList<TSqlParserToken> tokens, int i)
    {
        for (var j = i + 1; j < tokens.Count; j++)
            if (tokens[j].TokenType is not (TSqlTokenType.WhiteSpace or TSqlTokenType.SingleLineComment or TSqlTokenType.MultilineComment))
                return tokens[j];
        return null;
    }

    /// <summary>Parses, reusing the last parse of the same docId when the text is unchanged.</summary>
    public static ParsedScript Parse(string text, string? docId = null)
    {
        CacheEntry? previous = null;
        if (docId != null && ByDoc.TryGet(docId, out previous) && previous.Text == text) return previous.Parsed;
        var h = text.GetHashCode();
        if (Peek(ByHash, text) is { } held)
        {
            if (docId != null) Hold(docId, held, previous);
            return held.Parsed;
        }
        if (Peek(Loose, text) is { } loose)
        {
            // A document now holds what a run parsed: it moves to the documents' cache, where lang.forget reaches it.
            if (docId != null)
            {
                Loose.Remove(h);
                ByHash.Set(h, loose);
                Hold(docId, loose, previous);
            }
            return loose.Parsed;
        }
        var parsed = ParseUncached(text);
        var entry = new CacheEntry(text, parsed);
        if (docId == null) Loose.Set(h, entry);
        else
        {
            ByHash.Set(h, entry);
            Hold(docId, entry, previous);
        }
        return parsed;
    }

    /// <summary>
    /// A parse no document holds: kept with the docId-less parses (the <see cref="MaxLooseTexts"/> newest), so a run or
    /// classification of the same text right after still reuses the tree (§14 execute → first batch) while at most that
    /// many such trees stay. Reuses the document's own parse of this text or one by the text; the document's parse of an
    /// older version goes (it is out of date and would stay until the LRU reached it).
    /// </summary>
    public static ParsedScript ParseTransient(string text, string? docId)
    {
        if (docId != null && ByDoc.TryGet(docId, out var own) && own.Text == text) return own.Parsed;
        if ((Peek(ByHash, text) ?? Peek(Loose, text)) is { } held) return held.Parsed;
        if (docId != null) Forget(docId);
        var parsed = ParseUncached(text);
        Loose.Set(text.GetHashCode(), new CacheEntry(text, parsed, docId));
        return parsed;
    }

    /// <summary>
    /// The document's parse is now <paramref name="entry"/>. Its previous one (an edit) leaves the text cache too unless
    /// another document still holds it (two tabs with the same text): memory audit 2026-11-27 C2, editing one tab 16 times
    /// filled every text slot with trees of versions no tab showed any more, and lang.forget dropped only the last one.
    /// </summary>
    static void Hold(string docId, CacheEntry entry, CacheEntry? previous)
    {
        ByDoc.Set(docId, entry);
        if (previous != null && !ReferenceEquals(previous, entry)) Release(previous);
    }

    /// <summary>Drops <paramref name="entry"/> from the text cache when no document holds it any more.</summary>
    static void Release(CacheEntry entry)
    {
        if (ByDoc.Any((_, e) => ReferenceEquals(e, entry))) return;
        ByHash.RemoveWhere((_, e) => ReferenceEquals(e, entry));
    }

    /// <summary>
    /// A parse no cache keeps: the literal text of dynamic SQL inside a script (8a review: each one took a cache slot, so a
    /// script with many EXEC('…') pushed every editor's parse out).
    /// </summary>
    public static ParsedScript ParseUncached(string text) => ParseUncached(text, MaxNesting, MaxChainOperators);

    /// <summary>
    /// <see cref="ParseUncached(string)"/> under smaller limits: dynamic SQL parsed while the walk of the text holding it is
    /// open (<see cref="Peak"/>).
    /// </summary>
    public static ParsedScript ParseUncached(string text, int maxNesting, long maxChain)
    {
        var parser = NewParser();
        // One tokenization: the parse's own token stream also drives batch splitting (also when the parse failed or was
        // refused: before 2026-11-25 the text was lexed a second time then).
        var script = ParseText(parser, text, out var errors, out var tokens, out var refused, maxNesting, maxChain) as TSqlScript;
        if (script?.ScriptTokenStream is { } stream) tokens = stream;
        // Text the lexer refused (comments nested too deep) has no tokens: it runs as one batch, unsplit.
        var batches = refused && tokens.Count == 0 ? WholeBatch(text) : SplitBatches(text, tokens);
        // A refused text stays refused with its GO counts blanked: the limits count the same tokens.
        if (errors.Count > 0 && !refused && batches.Any(b => b.RepeatCount > 1))
        {
            // ScriptDom does not accept "GO n": blank the count (same length, so offsets and lines stay valid) and reparse.
            var chars = text.ToCharArray();
            for (var i = 0; i < tokens.Count; i++)
            {
                if (tokens[i].TokenType != TSqlTokenType.Go) continue;
                for (var j = i + 1; j < tokens.Count; j++)
                {
                    var n = tokens[j];
                    if (n.TokenType == TSqlTokenType.WhiteSpace && !n.Text.Contains('\n')) continue;
                    if (n.TokenType == TSqlTokenType.Integer) for (var k = 0; k < n.Text.Length; k++) chars[n.Offset + k] = ' ';
                    break;
                }
            }
            script = ParseText(parser, new string(chars), out errors, out _, out _, maxNesting, maxChain) as TSqlScript;
            tokens = script?.ScriptTokenStream ?? tokens;
        }
        return new ParsedScript { Text = text, Script = script, Tokens = tokens, Errors = errors, Batches = batches };
    }

    /// <summary>A closed tab or deleted notebook cell (lang.forget): its parse goes now, not when the LRU reaches it.</summary>
    public static void Forget(string docId)
    {
        // Performance stress 2026-11-30 P4: a large document's folding parses (ParseTransient) wait here, not in ByDoc —
        // before, a closed 12,000-line tab left its last two whole trees (~60 MB, 1.3 million objects) until other
        // parses pushed them out.
        Loose.RemoveWhere((_, e) => e.Owner == docId);
        if (!ByDoc.TryGet(docId, out var entry)) return;
        ByDoc.Remove(docId);
        // The same parse is also reachable by its text: drop it there too, unless another document holds the same parse.
        Release(entry);
    }

    /// <summary>
    /// When no document holds a parse any more (none in <see cref="ByDoc"/>, no large document's folding tree in
    /// <see cref="Loose"/>), the parses by text alone go too (a run's, lang.classify's): nothing an editor shows needs
    /// them, and a run right after would only parse its text once more. A document's own folding tree goes with its
    /// lang.forget (<see cref="Forget"/>), never here.
    /// </summary>
    public static void ReleaseUnheld()
    {
        if (ByDoc.Count > 0 || Loose.Any((_, e) => e.Owner != null)) return;
        Loose.RemoveWhere((_, e) => e.Owner == null);
    }

    /// <summary>Tests that need no other document's parse around (the lang-caches collection runs alone).</summary>
    internal static void ClearCache()
    {
        ByDoc.RemoveWhere((_, _) => true);
        ByHash.RemoveWhere((_, _) => true);
        Loose.RemoveWhere((_, _) => true);
    }

    /// <summary>
    /// Splits on GO batch-separator tokens (§7 step 2) — never a regex, so GO inside strings or comments is ignored.
    /// "GO n" repeats the batch n times.
    /// </summary>
    public static BatchInfo[] SplitBatches(string text, IList<TSqlParserToken> tokens)
    {
        var batches = new List<BatchInfo>();
        var start = 0;
        var lineAt = LineIndex(text);
        // Batches are added in text order, so the scan resumes where the last one stopped: before 2026-11-25 every batch
        // scanned from the first token, quadratic in the number of GOs.
        var scan = 0;
        bool HasCode(int from, int to)
        {
            while (scan < tokens.Count && tokens[scan].Offset < from) scan++;
            for (var i = scan; i < tokens.Count; i++)
            {
                var t = tokens[i];
                if (t.Offset >= to) break;
                if (t.TokenType is not (TSqlTokenType.WhiteSpace or TSqlTokenType.SingleLineComment or TSqlTokenType.MultilineComment or TSqlTokenType.EndOfFile))
                    return true;
            }
            return false;
        }
        void Add(int from, int to, int repeat)
        {
            if (to <= from || !HasCode(from, to)) return;
            // Trim leading/trailing whitespace so reported lines match the editor.
            while (from < to && char.IsWhiteSpace(text[from])) from++;
            while (to > from && char.IsWhiteSpace(text[to - 1])) to--;
            batches.Add(new BatchInfo
            {
                Index = batches.Count, StartOffset = from, Length = to - from, StartLine = lineAt(from), EndLine = lineAt(Math.Max(from, to - 1)),
                RepeatCount = repeat,
            });
        }
        for (var i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            if (t.TokenType != TSqlTokenType.Go) continue;
            var repeat = 1;
            var end = t.Offset + t.Text.Length;
            // Optional count on the same line: GO 5
            for (var j = i + 1; j < tokens.Count; j++)
            {
                var n = tokens[j];
                if (n.TokenType == TSqlTokenType.WhiteSpace && !n.Text.Contains('\n')) continue;
                if (n.TokenType == TSqlTokenType.Integer && int.TryParse(n.Text, out var count) && count > 0)
                {
                    repeat = count;
                    end = n.Offset + n.Text.Length;
                    i = j;
                }
                break;
            }
            Add(start, t.Offset, repeat);
            start = end;
        }
        Add(start, text.Length, 1);
        return batches.ToArray();
    }

    static BatchInfo[] WholeBatch(string text)
    {
        int from = 0, to = text.Length;
        while (from < to && char.IsWhiteSpace(text[from])) from++;
        while (to > from && char.IsWhiteSpace(text[to - 1])) to--;
        if (from == to) return [];
        var lineAt = LineIndex(text);
        return [new BatchInfo { Index = 0, StartOffset = from, Length = to - from, StartLine = lineAt(from), EndLine = lineAt(to - 1), RepeatCount = 1 }];
    }

    /// <summary>offset → 1-based line, by binary search over line starts.</summary>
    public static Func<int, int> LineIndex(string text)
    {
        var starts = new List<int> { 0 };
        for (var i = 0; i < text.Length; i++) if (text[i] == '\n') starts.Add(i + 1);
        return offset =>
        {
            var idx = starts.BinarySearch(offset);
            return (idx >= 0 ? idx : ~idx - 1) + 1;
        };
    }

    public static int EndLine(TSqlFragment f)
    {
        if (f.ScriptTokenStream != null && f.LastTokenIndex >= 0 && f.LastTokenIndex < f.ScriptTokenStream.Count)
        {
            var t = f.ScriptTokenStream[f.LastTokenIndex];
            return t.Line + t.Text.Count(c => c == '\n');
        }
        return f.StartLine;
    }

    public static string Snippet(string text, TSqlFragment f, int max = 200)
    {
        if (f.StartOffset < 0 || f.StartOffset >= text.Length) return "";
        var len = Math.Min(f.FragmentLength, text.Length - f.StartOffset);
        var s = text.Substring(f.StartOffset, len).Trim();
        s = string.Join(" ", s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return s.Length > max ? s[..max] + "…" : s;
    }
}
