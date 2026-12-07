using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace Querithm.Intelligence.TSql;

/// <summary>
/// Completion audit Phase 1 item 7: the defaults of a T-SQL procedure's or function's parameters as written in its
/// definition. SQL Server's catalog has no default for a T-SQL parameter (<c>sys.parameters.default_value</c> is set for
/// CLR modules only, and <c>has_default_value</c> is always 0 for T-SQL ones), so the header is read from the module's
/// own text. Token based (ScriptDom's lexer, §15 rule 6), and only the header: the walk stops at the <c>AS</c> /
/// <c>RETURNS</c> / <c>WITH</c> that ends the parameter list, so a body that does not parse changes nothing.
/// <para>
/// Lexing is the whole cost (external review 2026-12-03 item 1: a profile of 500 modules of 64 KB put 96 % of the time in
/// ScriptDom's <c>GetTokenStream</c>, building a parser about 0), so the text is lexed in a growing prefix
/// (<see cref="FirstPrefixChars"/>, then ×4 up to <see cref="MaxHeaderChars"/>): a prefix is enough once the walk ends at
/// a token the prefix holds whole, and a token that ends before the prefix does lexes the same as in the whole text (the
/// lexer reads left to right). A header longer than a prefix is lexed again in the next one, so the worst case lexes about
/// 1.7 × <see cref="MaxHeaderChars"/>. §14 #10e.
/// </para>
/// </summary>
public static class ModuleParameterDefaults
{
    /// <summary>At most this much of a definition is lexed: a parameter list longer than this is not read past it.</summary>
    public const int MaxHeaderChars = 64 * 1024;

    /// <summary>The first prefix lexed; each next one is 4 times longer, the last <see cref="MaxHeaderChars"/>.</summary>
    public const int FirstPrefixChars = 2 * 1024;

    /// <summary>
    /// Characters a token must end before a prefix's end for its lexing to be the whole text's: ScriptDom's lexer looks
    /// ahead a few characters at most (an identifier's <c>;1</c> procedure number is the longest), so this is a wide margin.
    /// </summary>
    const int LexerLookahead = 16;

    /// <summary>
    /// Parameter name (with its <c>@</c>, as the catalog spells it) → the default as written (<c>NULL</c>, <c>10</c>,
    /// <c>N'x'</c>, <c>-1</c>); only parameters that have one. Empty for a definition that is not a CREATE / ALTER of a
    /// procedure or function, or that does not lex.
    /// </summary>
    /// <param name="definition">The module's definition (or its first <see cref="MaxHeaderChars"/>).</param>
    /// <param name="parser">A parser to lex with, shared by the caller's loop over many modules; null makes one.</param>
    public static IReadOnlyDictionary<string, string> Read(string? definition, TSqlParser? parser = null)
    {
        if (string.IsNullOrEmpty(definition)) return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        parser ??= TSqlParsing.NewParser();
        var limit = Math.Min(definition.Length, MaxHeaderChars);
        for (var length = Math.Min(FirstPrefixChars, limit); ; length = Math.Min(length * 4, limit))
        {
            var result = ReadPrefix(parser, definition[..length], out var ended);
            if (ended || length == limit) return result;
        }
    }

    /// <summary>
    /// The walk over one prefix. <paramref name="ended"/> says the walk ended at a token that ends before the prefix does
    /// (the list's own end, or text that is no header): the answer is then the whole text's. Otherwise the prefix ran out
    /// first, or the last token may go on past it, and only a longer prefix tells.
    /// </summary>
    static Dictionary<string, string> ReadPrefix(TSqlParser parser, string text, out bool ended)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        ended = false;
        var tokens = TSqlParsing.Lex(parser, text, out _);
        if (tokens == null) { ended = true; return result; } // comments nested too deep: a longer prefix nests no less
        var code = tokens.Where(t => t.TokenType is not (TSqlTokenType.WhiteSpace or TSqlTokenType.SingleLineComment or TSqlTokenType.MultilineComment or TSqlTokenType.EndOfFile))
            .ToList();
        static string Up(TSqlParserToken t) => t.Text.ToUpperInvariant();
        // The walk decided at code[k] and on nothing after it: the answer holds for the whole text when that token ends
        // far enough before the prefix does that no lexer lookahead reached past the cut.
        bool Whole(int k) => code[k].Offset + code[k].Text.Length + LexerLookahead <= text.Length;

        var i = 0;
        if (i >= code.Count) return result; // only blanks or comments so far
        if (Up(code[i]) is not ("CREATE" or "ALTER")) { ended = Whole(i); return result; }
        i++;
        if (i < code.Count && Up(code[i]) == "OR")
        {
            if (i + 1 >= code.Count) return result; // OR ALTER may go on past the prefix
            if (Up(code[i + 1]) == "ALTER") i += 2;
        }
        if (i >= code.Count) return result;
        var isFunction = Up(code[i]) == "FUNCTION";
        if (!isFunction && Up(code[i]) is not ("PROC" or "PROCEDURE")) { ended = Whole(i); return result; }
        i++;
        // The (possibly qualified) name.
        while (i < code.Count && code[i].TokenType != TSqlTokenType.Variable && code[i].TokenType != TSqlTokenType.LeftParenthesis
               && Up(code[i]) is not ("AS" or "WITH" or "RETURNS" or "FOR"))
            i++;
        if (i >= code.Count) return result;
        if (code[i].TokenType is not (TSqlTokenType.Variable or TSqlTokenType.LeftParenthesis)) { ended = Whole(i); return result; } // no parameters
        var listDepth = 0;
        if (i < code.Count && code[i].TokenType == TSqlTokenType.LeftParenthesis) { listDepth = 1; i++; }

        var depth = listDepth;
        string? current = null; // the parameter whose part we are in
        int defaultStart = -1, defaultEnd = -1;
        void Close()
        {
            if (current != null && defaultStart >= 0 && defaultEnd >= defaultStart)
                result[current] = text.Substring(code[defaultStart].Offset, code[defaultEnd].Offset + code[defaultEnd].Text.Length - code[defaultStart].Offset);
            current = null; defaultStart = defaultEnd = -1;
        }
        var inDefault = false;
        var typed = false; // the open parameter's type was seen (`@p AS int`: AS before the type is the parameter's own)
        for (; i < code.Count; i++)
        {
            var t = code[i];
            if (t.TokenType == TSqlTokenType.LeftParenthesis)
            {
                depth++;
                if (inDefault) { if (defaultStart < 0) defaultStart = i; defaultEnd = i; } // a default that starts with "("
                continue;
            }
            if (t.TokenType == TSqlTokenType.RightParenthesis)
            {
                depth--;
                if (depth < listDepth) { ended = Whole(i); break; } // the list's closing parenthesis
                if (inDefault) defaultEnd = i;
                continue;
            }
            if (depth > listDepth) { if (inDefault) defaultEnd = i; continue; }
            var up = Up(t);
            if (t.TokenType == TSqlTokenType.Comma) { Close(); inDefault = false; typed = false; continue; }
            if (up == "AS" && current != null && !typed && !inDefault) continue; // @p AS int
            if (listDepth == 0 && up is "AS" or "WITH" or "FOR") { ended = Whole(i); break; } // a procedure without parentheses: the list ends here
            if (up == "RETURNS") { ended = Whole(i); break; }
            if (t.TokenType == TSqlTokenType.Variable && current == null && !inDefault) { current = t.Text; typed = false; continue; }
            if (t.TokenType == TSqlTokenType.EqualsSign && current != null && !inDefault) { inDefault = true; continue; }
            if (current != null && !inDefault) typed = true;
            if (inDefault)
            {
                if (up is "OUT" or "OUTPUT" or "READONLY") { inDefault = false; continue; }
                if (defaultStart < 0) defaultStart = i;
                defaultEnd = i;
            }
        }
        Close();
        return result;
    }
}
