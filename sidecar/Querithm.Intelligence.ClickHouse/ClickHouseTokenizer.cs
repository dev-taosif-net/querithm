using Querithm.Intelligence.PgSql;

namespace Querithm.Intelligence.ClickHouse;

/// <summary>
/// ClickHouse tokens (Phase D5), in the shared <see cref="PgToken"/> shape so the PostgreSQL-family completion engine can
/// read them. A port of the server's lexer rules (src/Parsers/Lexer.cpp), each one checked against the pinned 26.8 fixture
/// (<c>ClickHouseTokenizerServerParityTests</c>): never regex, never throws, unterminated constructs run to the end.
/// <list type="bullet">
/// <item>Whitespace: ASCII space, \t, \n, \v, \f, \r and the Unicode spaces the server skips (U+0085, U+00A0, U+180E,
/// U+2000–U+200D, U+2028, U+2029, U+202F, U+205F, U+2060, U+3000, U+FEFF) — <c>a&lt;U+00A0&gt;WHERE</c> is an alias and a
/// WHERE to the server, so it is to the classifier too. Other characters from U+0080 up are not identifier characters
/// (the server rejects them): each is a one-character operator token.</item>
/// <item>Comments: <c>--</c> and <c>#</c> followed by a space or <c>!</c> run to LF or CR; <c>/* */</c> nests.</item>
/// <item>'…' is a string, "…" and `…` are identifiers; all three take backslash escapes and a doubled quote.</item>
/// <item><c>$tag$ … $tag$</c> (tag of ASCII letters, digits and '_', possibly empty) is a heredoc string when its closing
/// tag follows; otherwise <c>$</c> starts a name (<c>$1</c> and <c>a$b</c> are names to the server).</item>
/// <item><c>{name:Type}</c> is one query-parameter token.</item>
/// </list>
/// </summary>
public static class ClickHouseTokenizer
{
    /// <summary>The Unicode characters the server reads as whitespace (measured one by one on the fixture).</summary>
    public static bool IsUnicodeSpace(char c) => (int)c is 0x0085 or 0x00A0 or 0x180E or (>= 0x2000 and <= 0x200D) or 0x2028 or 0x2029
        or 0x202F or 0x205F or 0x2060 or 0x3000 or 0xFEFF;

    public static bool IsSpace(char c) => SqlChars.IsSpace(c) || IsUnicodeSpace(c);

    static bool IsWordStart(char c) => SqlChars.IsAsciiLetter(c) || c == '_';
    static bool IsWordPart(char c) => SqlChars.IsAsciiLetter(c) || SqlChars.IsDigit(c) || c is '_' or '$';

    const string OperatorChars = "+-*/%<>=!?:.@^&|~";

    public static List<PgToken> Tokenize(string s)
    {
        var list = new List<PgToken>(Math.Max(16, s.Length / 5));
        var i = 0;
        var line = 1;
        while (i < s.Length)
        {
            var start = i;
            var startLine = line;
            var c = s[i];
            PgTokenKind kind;
            Tier2Cancellation.Check(list.Count);
            if (IsSpace(c))
            {
                while (i < s.Length && IsSpace(s[i])) { if (s[i] == '\n') line++; i++; }
                kind = PgTokenKind.Whitespace;
            }
            else if ((c == '-' && At(s, i + 1) == '-') || (c == '#' && At(s, i + 1) is ' ' or '!'))
            {
                while (i < s.Length && s[i] is not ('\n' or '\r')) i++;
                kind = PgTokenKind.Comment;
            }
            else if (c == '/' && At(s, i + 1) == '*')
            {
                var depth = 0;
                do
                {
                    if (s[i] == '/' && At(s, i + 1) == '*') { depth++; i += 2; }
                    else if (s[i] == '*' && At(s, i + 1) == '/') { depth--; i += 2; }
                    else { if (s[i] == '\n') line++; i++; }
                } while (i < s.Length && depth > 0);
                kind = PgTokenKind.Comment;
            }
            else if (c is '\'' or '"' or '`')
            {
                i = Quoted(s, i, c, ref line);
                kind = c == '\'' ? PgTokenKind.String : PgTokenKind.QuotedIdent;
            }
            else if (c == '$' && HeredocEnd(s, i) is { } end)
            {
                for (var k = i; k < end; k++) if (s[k] == '\n') line++;
                i = end;
                kind = PgTokenKind.DollarString;
            }
            else if (IsWordStart(c) || c == '$')
            {
                i++;
                while (i < s.Length && IsWordPart(s[i])) i++;
                kind = PgTokenKind.Word;
            }
            else if (SqlChars.IsDigit(c) || (c == '.' && SqlChars.IsDigit(At(s, i + 1))))
            {
                // Glued on as the server reads it (0x1F, 0b101, 1e3, 1_000); a sign after an exponent ends the token here, which
                // changes nothing the classifier or completion read.
                while (i < s.Length && (SqlChars.IsAsciiLetter(s[i]) || SqlChars.IsDigit(s[i]) || s[i] is '_' or '.')) i++;
                kind = PgTokenKind.Number;
            }
            else if (c == '{' && ParameterEnd(s, i) is { } paramEnd)
            {
                i = paramEnd;
                kind = PgTokenKind.Param;
            }
            else if (c is '(' or ')' or ',' or ';' or '[' or ']' or '{' or '}')
            {
                i++;
                kind = PgTokenKind.Punct;
            }
            else if (OperatorChars.Contains(c))
            {
                while (i < s.Length && OperatorChars.Contains(s[i]))
                {
                    if (s[i] == '-' && At(s, i + 1) == '-') break;
                    if (s[i] == '/' && At(s, i + 1) == '*') break;
                    i++;
                }
                if (i == start) i++;
                kind = PgTokenKind.Operator;
            }
            else
            {
                // Any other character (non-ASCII letters included) is one the server refuses as a token of its own.
                i += char.IsHighSurrogate(c) && char.IsLowSurrogate(At(s, i + 1)) ? 2 : 1;
                kind = PgTokenKind.Operator;
            }
            list.Add(new PgToken(kind, start, i - start, startLine, s.Substring(start, i - start)));
        }
        return list;
    }

    static char At(string s, int i) => i < s.Length ? s[i] : '\0';

    /// <summary>The end of a quoted token opening at <paramref name="i"/>: a backslash escapes the next character, a doubled quote is one.</summary>
    static int Quoted(string s, int i, char quote, ref int line)
    {
        i++;
        while (i < s.Length)
        {
            var c = s[i];
            if (c == '\\')
            {
                i++;
                if (i < s.Length) { if (s[i] == '\n') line++; i++; }
                continue;
            }
            if (c == quote)
            {
                if (At(s, i + 1) == quote) { i += 2; continue; }
                return i + 1;
            }
            if (c == '\n') line++;
            i++;
        }
        return i;
    }

    /// <summary>Where a heredoc that opens at <paramref name="i"/> ends (after its closing tag), or null when it is none.</summary>
    static int? HeredocEnd(string s, int i)
    {
        if (HeredocTag(s, i) is not { } tag) return null;
        var close = s.IndexOf(tag, i + tag.Length, StringComparison.Ordinal);
        return close < 0 ? null : close + tag.Length;
    }

    static string? HeredocTag(string s, int i)
    {
        var j = i + 1;
        while (j < s.Length && (SqlChars.IsAsciiLetter(s[j]) || SqlChars.IsDigit(s[j]) || s[j] == '_')) j++;
        return j < s.Length && s[j] == '$' ? s.Substring(i, j - i + 1) : null;
    }

    /// <summary>The closing tag whose absence made a name of a token that could open a heredoc (<c>$tag$</c>); null for any other token.</summary>
    internal static string? OpenHeredoc(PgToken t) => t.Kind == PgTokenKind.Word && t.Text[0] == '$' ? HeredocTag(t.Text, 0) : null;

    /// <summary>
    /// The end of a <c>{name:Type}</c> query parameter opening at <paramref name="i"/>, or null: a name, ':' and a type up to the
    /// '}' that closes it (types nest parentheses and may hold quoted strings, <c>DateTime64(3, 'UTC')</c>).
    /// </summary>
    static int? ParameterEnd(string s, int i)
    {
        var j = i + 1;
        while (j < s.Length && SqlChars.IsSpace(s[j])) j++;
        if (j >= s.Length || !IsWordStart(s[j])) return null;
        while (j < s.Length && IsWordPart(s[j])) j++;
        while (j < s.Length && SqlChars.IsSpace(s[j])) j++;
        if (j >= s.Length || s[j] != ':') return null;
        var depth = 0;
        for (j++; j < s.Length; j++)
        {
            var c = s[j];
            if (c is '\'' or '"' or '`') { var unused = 0; j = Quoted(s, j, c, ref unused) - 1; continue; }
            if (c == '(') depth++;
            else if (c == ')') depth--;
            else if (c == '}' && depth == 0) return j + 1;
            else if (c is '\n' or ';' or '{') return null;
        }
        return null;
    }

    /// <summary>
    /// Statements split on ';' outside parentheses, brackets, strings and heredocs. The HTTP interface takes one statement per
    /// request ("Multi-statements are not allowed"), so every statement runs as a batch of its own; two statements without a ';'
    /// between them stay one, and the server reports the syntax error.
    /// </summary>
    public static List<List<PgToken>> Split(List<PgToken> tokens)
    {
        var result = new List<List<PgToken>>();
        var cur = new List<PgToken>();
        var depth = 0;
        var seen = 0;
        foreach (var t in tokens)
        {
            Tier2Cancellation.Check(seen++);
            if (t is { Kind: PgTokenKind.Punct, Text: "(" or "[" }) depth++;
            else if (t is { Kind: PgTokenKind.Punct, Text: ")" or "]" }) depth = Math.Max(0, depth - 1);
            cur.Add(t);
            if (t is { Kind: PgTokenKind.Punct, Text: ";" } && depth == 0)
            {
                result.Add(cur);
                cur = [];
            }
        }
        if (cur.Count > 0) result.Add(cur);
        return result;
    }

    /// <summary>
    /// A name as Script as and generated SQL write it: backticks, with a backslash before every backslash and backtick, so any
    /// name (spaces, quotes, keywords, non-ASCII) reads back exactly.
    /// </summary>
    public static string Quote(string identifier) => "`" + identifier.Replace("\\", "\\\\").Replace("`", "\\`") + "`";

    /// <summary>A string literal: single quotes, backslash before every backslash and quote.</summary>
    public static string Literal(string value) => "'" + value.Replace("\\", "\\\\").Replace("'", "\\'") + "'";

    /// <summary>The name a word or quoted identifier token stands for (backslash escapes and doubled quotes undone).</summary>
    public static string Unquote(PgToken t) => t.Kind == PgTokenKind.QuotedIdent ? UnquoteText(t.Text) : t.Text;

    /// <summary>The value of a quoted token's text, also while it is still being typed (no closing quote yet).</summary>
    public static string UnquoteText(string text)
    {
        if (text.Length == 0 || text[0] is not ('\'' or '"' or '`')) return text;
        var q = text[0];
        var end = text.Length >= 2 && text[^1] == q && !EscapedAt(text, text.Length - 1) ? text.Length - 1 : text.Length;
        var sb = new System.Text.StringBuilder(end);
        for (var i = 1; i < end; i++)
        {
            var c = text[i];
            if (c == '\\' && i + 1 < end) { sb.Append(Unescape(text[++i])); continue; }
            if (c == q && i + 1 < end && text[i + 1] == q) { sb.Append(q); i++; continue; }
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>Whether the quote at <paramref name="at"/> is escaped (an odd run of backslashes before it).</summary>
    static bool EscapedAt(string text, int at)
    {
        var n = 0;
        for (var k = at - 1; k >= 1 && text[k] == '\\'; k--) n++;
        return n % 2 == 1;
    }

    static char Unescape(char c) => c switch
    {
        'n' => '\n', 't' => '\t', 'r' => '\r', '0' => '\0', 'b' => '\b', 'f' => '\f', 'a' => '\a', 'v' => '\v', 'e' => '\u001B',
        _ => c,
    };

    /// <summary>A string literal token's value, or null for any other token.</summary>
    public static string? StringValue(PgToken t) => t.Kind == PgTokenKind.String ? UnquoteText(t.Text) : null;
}
