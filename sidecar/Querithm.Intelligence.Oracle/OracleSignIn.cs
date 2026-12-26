namespace Querithm.Intelligence.Oracle;

/// <summary>
/// The passwords of SQL*Plus sign-in lines, <c>CONN[ECT] user[proxied]/password[@database]</c>. Querithm refuses the command
/// where it starts a statement, and then nothing is kept. Below a statement that has no ';' or '/' it is no command: it is sent
/// as a part of that statement, and the history has it.
/// </summary>
internal static class OracleSignIn
{
    /// <summary>
    /// The tokens of the text with each password as one word, and where each password starts and ends. A quote or a <c>/*</c> in a
    /// password hides what follows it from the lexer, so the text is read again without it.
    /// </summary>
    public static (List<OracleToken> Tokens, Dictionary<int, int> Passwords) Read(string text)
    {
        var tokens = OracleSplitter.Read(text).Tokens;
        var all = new Dictionary<int, int>();
        // Each round finds what the one before uncovered. The limit is for a text made to uncover one line at a time.
        for (var round = 0; round < 32; round++)
        {
            var before = all.Count;
            foreach (var (start, end) in Passwords(text, tokens)) all.TryAdd(start, end);
            if (all.Count == before) break;
            var plain = text.ToCharArray();
            foreach (var (start, end) in all) plain.AsSpan(start, end - start).Fill('x');
            text = new string(plain);
            tokens = OracleSplitter.Read(text).Tokens;
        }
        return (tokens, all);
    }

    /// <summary>The passwords that the lexer lets see. A hierarchical query's <c>CONNECT BY</c> has none.</summary>
    static List<(int Start, int End)> Passwords(string text, List<OracleToken> tokens)
    {
        var found = new List<(int, int)>();
        for (var i = 0; i + 2 < tokens.Count; i++)
        {
            if (!IsConnect(tokens[i]) || !StartsLine(tokens, i) || !IsBlank(tokens[i + 1]) || tokens[i + 2].Is("BY")) continue;
            // The user is written without a blank up to its '/': conn WHERE a/b is none. At the top of the text it can only be a
            // sign-in, and SQL*Plus takes scott / tiger.
            var first = tokens.FindIndex(t => !t.IsTrivia) == i;
            if (!first && tokens[i + 2] is { Kind: OracleTokenKind.Operator or OracleTokenKind.Punct } p && "*+-<>=|!^,.();".Contains(p.Text[0])) continue; // conn *b/c
            var slash = i + 2;
            while (slash < tokens.Count && (!tokens[slash].IsTrivia || first && IsBlank(tokens[slash])) && !tokens[slash].IsP("/")) slash++;
            if (slash == i + 2 || slash == tokens.Count) continue;
            var start = tokens[slash].Offset + 1;
            // scott/*x: a comment to the lexer, a password to SQL*Plus.
            if (!tokens[slash].IsP("/") && !tokens[slash].Text.StartsWith("/*", StringComparison.Ordinal)) continue;
            while (start < text.Length && text[start] is ' ' or '\t') start++;
            var end = End(text, start);
            if (end > start) found.Add((start, end));
        }
        return found;
    }

    /// <summary>CONNECT in every length SQL*Plus takes, from CONN on.</summary>
    static bool IsConnect(OracleToken t) =>
        t.Kind == OracleTokenKind.Word && t.Length >= 4 && "CONNECT".StartsWith(t.Text, StringComparison.OrdinalIgnoreCase);

    static bool IsBlank(OracleToken t) => t.Kind == OracleTokenKind.Whitespace && !t.Text.Contains('\n');

    static bool StartsLine(List<OracleToken> tokens, int i)
    {
        for (i--; i >= 0 && tokens[i].IsTrivia; i--)
            if (tokens[i].Text.Contains('\n')) return true;
        return i < 0;
    }

    /// <summary>A quoted password ends with its quote; another one at the last '@' before the next blank, or at that blank.</summary>
    static int End(string text, int start)
    {
        if (start < text.Length && text[start] == '"')
        {
            var close = text.AsSpan(start + 1).IndexOfAny('"', '\n');
            return close < 0 ? text.Length : start + 1 + close + (text[start + 1 + close] == '"' ? 1 : 0);
        }
        var end = start;
        while (end < text.Length && !char.IsWhiteSpace(text[end])) end++;
        if (text.AsSpan(start, end - start).LastIndexOf('@') is >= 0 and var at) return start + at;
        return end > start && text[end - 1] == ';' ? end - 1 : end;
    }
}
