using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace Querithm.Intelligence.TSql;

/// <summary>
/// Completion audit Phase 1 item 7: the defaults of a T-SQL procedure's or function's parameters as written in its
/// definition. SQL Server's catalog has no default for a T-SQL parameter (<c>sys.parameters.default_value</c> is set for
/// CLR modules only, and <c>has_default_value</c> is always 0 for T-SQL ones), so the header is read from the module's
/// own text. Token based (ScriptDom's lexer, §15 rule 6), and only the header: the walk stops at the <c>AS</c> /
/// <c>RETURNS</c> / <c>WITH</c> that ends the parameter list, so a body that does not parse costs nothing.
/// </summary>
public static class ModuleParameterDefaults
{
    /// <summary>At most this much of a definition is lexed: a parameter list longer than this is not read past it.</summary>
    public const int MaxHeaderChars = 64 * 1024;

    /// <summary>
    /// Parameter name (with its <c>@</c>, as the catalog spells it) → the default as written (<c>NULL</c>, <c>10</c>,
    /// <c>N'x'</c>, <c>-1</c>); only parameters that have one. Empty for a definition that is not a CREATE / ALTER of a
    /// procedure or function, or that does not lex.
    /// </summary>
    public static IReadOnlyDictionary<string, string> Read(string? definition)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(definition)) return result;
        var text = definition.Length > MaxHeaderChars ? definition[..MaxHeaderChars] : definition;
        var tokens = TSqlParsing.Lex(TSqlParsing.NewParser(), text, out _);
        if (tokens == null) return result;
        var code = tokens.Where(t => t.TokenType is not (TSqlTokenType.WhiteSpace or TSqlTokenType.SingleLineComment or TSqlTokenType.MultilineComment or TSqlTokenType.EndOfFile))
            .ToList();
        static string Up(TSqlParserToken t) => t.Text.ToUpperInvariant();

        var i = 0;
        if (i >= code.Count || Up(code[i]) is not ("CREATE" or "ALTER")) return result;
        i++;
        if (i + 1 < code.Count && Up(code[i]) == "OR" && Up(code[i + 1]) == "ALTER") i += 2;
        if (i >= code.Count) return result;
        var isFunction = Up(code[i]) == "FUNCTION";
        if (!isFunction && Up(code[i]) is not ("PROC" or "PROCEDURE")) return result;
        i++;
        // The (possibly qualified) name.
        while (i < code.Count && code[i].TokenType != TSqlTokenType.Variable && code[i].TokenType != TSqlTokenType.LeftParenthesis
               && Up(code[i]) is not ("AS" or "WITH" or "RETURNS" or "FOR"))
            i++;
        if (i >= code.Count || code[i].TokenType is not (TSqlTokenType.Variable or TSqlTokenType.LeftParenthesis)) return result; // no parameters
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
                if (depth < listDepth) break; // the list's closing parenthesis
                if (inDefault) defaultEnd = i;
                continue;
            }
            if (depth > listDepth) { if (inDefault) defaultEnd = i; continue; }
            var up = Up(t);
            if (t.TokenType == TSqlTokenType.Comma) { Close(); inDefault = false; typed = false; continue; }
            if (up == "AS" && current != null && !typed && !inDefault) continue; // @p AS int
            if (listDepth == 0 && up is "AS" or "WITH" or "FOR") break; // a procedure without parentheses: the list ends here
            if (up == "RETURNS") break;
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
