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
/// <item>The rows behind <c>INSERT … FORMAT name</c> are one string token, up to the ';' that ends them (<see cref="Rows"/>).</item>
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

    public static List<PgToken> Tokenize(string s) => Tokenize(s, new InsertHead());

    /// <summary>
    /// The tokens with those inside the rows in place of the rows, for finding secrets: without the ';' behind the rows, the
    /// statement below them is a part of them, and a password in it is one all the same. Each line is read on its own: a quote in
    /// a row, which opens nothing, ends with it.
    /// </summary>
    public static List<PgToken> TokenizeRowsToo(string s)
    {
        var list = new List<PgToken>(Math.Max(16, s.Length / 5));
        var insert = new InsertHead();
        foreach (var t in Tokenize(s, insert))
        {
            if (!insert.IsRows(t.Offset)) { list.Add(t); continue; }
            for (int from = 0, line = t.Line, to; from < t.Text.Length; from = to, line++)
            {
                to = t.Text.IndexOf('\n', from) + 1;
                if (to == 0) to = t.Text.Length;
                foreach (var own in Tokenize(t.Text[from..to], null)) list.Add(own with { Offset = t.Offset + from + own.Offset, Line = line });
            }
        }
        return list;
    }

    /// <param name="insert">Finds the rows; null reads them as code.</param>
    static List<PgToken> Tokenize(string s, InsertHead? insert)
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
            var rows = insert?.RowsStart ?? -1;
            if (i == rows)
            {
                i = insert!.RowsEnd;
                for (var k = start; k < i; k++) if (s[k] == '\n') line++;
                kind = PgTokenKind.String;
            }
            else if (IsSpace(c))
            {
                while (i < s.Length && i != rows && IsSpace(s[i])) { if (s[i] == '\n') line++; i++; }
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
            if (kind is not (PgTokenKind.Whitespace or PgTokenKind.Comment)) insert?.Pass(s, list[^1]);
        }
        return list;
    }

    /// <summary>Finds the rows of <c>INSERT … FORMAT name</c> as the tokens go by.</summary>
    sealed class InsertHead
    {
        enum At { Start, Insert, FormatName, Other }

        At _at = At.Start;
        int _depth;
        /// <summary>Behind INSERT's SELECT: the rows come from there, not from the text, unless it reads them through <c>input('…')</c>.</summary>
        bool _select, _input;
        PgToken _before;
        readonly HashSet<int> _starts = [];
        /// <summary>The line break found last: a text on one line may hold thousands of INSERTs.</summary>
        int _break = -1;

        /// <summary>The token that starts there is an INSERT's rows.</summary>
        public bool IsRows(int offset) => _starts.Contains(offset);

        /// <summary>Where the rows of the INSERT read last start and end; -1 when it has none.</summary>
        public int RowsStart { get; private set; } = -1;
        public int RowsEnd { get; private set; } = -1;

        /// <summary>Takes the next token that is neither blank nor comment.</summary>
        public void Pass(string s, PgToken t)
        {
            var before = _before;
            _before = t;
            if (t is { Kind: PgTokenKind.Punct, Text: ";" }) { _at = At.Start; _depth = 0; _select = _input = false; }
            else if (_at == At.Start) _at = t.Is("INSERT") ? At.Insert : At.Other;
            else if (_at == At.FormatName && (t.Kind is PgTokenKind.Word or PgTokenKind.QuotedIdent || !_select))
            {
                _at = At.Other;
                // The server takes FORMAT "CSV" too.
                if (!(t.Kind == PgTokenKind.Word && !StatementWords.Contains(t.Text) || t.Kind == PgTokenKind.QuotedIdent) || FormatOf(t).Equals("VALUES", StringComparison.OrdinalIgnoreCase)) return;
                if (_break < t.Offset + t.Length) _break = s.IndexOf('\n', t.Offset + t.Length) is >= 0 and var nl ? nl : s.Length;
                (RowsStart, RowsEnd) = Rows(s, t, _break);
                if (RowsStart >= 0) _starts.Add(RowsStart);
            }
            else if (_at == At.Other) return;
            else
            {
                _at = At.Insert; // format(…) and format = 1 in a SELECT name no format
                if (t.Kind == PgTokenKind.Punct)
                {
                    _depth = t.Text == "(" ? _depth + 1 : t.Text == ")" ? Math.Max(0, _depth - 1) : _depth;
                    if (_select && t.Text == "(" && before.Is("INPUT")) _input = true;
                }
                else if (t.Kind != PgTokenKind.Word || _depth > 0) return;
                else if (t.Is("SELECT") || t.Is("WITH")) _select = true;
                else if (!_select && (t.Is("VALUES") || t.Is("WATCH"))) _at = At.Other;
                else if (t.Is("FORMAT") && (!_select || _input) && !(before.Is("INTO") || before.Is("TABLE") || before.Text is "." or ",")) _at = At.FormatName;
            }
        }
    }

    /// <summary>Never a format's name: the statement that stands below an <c>INSERT … FORMAT</c> whose name is still to be typed.</summary>
    static readonly HashSet<string> StatementWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "WITH", "INSERT", "CREATE", "ALTER", "DROP", "DELETE", "UPDATE", "TRUNCATE", "SET", "USE", "SHOW", "EXPLAIN", "SYSTEM", "OPTIMIZE", "SETTINGS",
    };

    /// <summary>
    /// The rows behind the format's <paramref name="name"/>; -1 when there are none. To the server everything behind the name is
    /// data, so what this leaves in the INSERT never runs. Here the rows end at the first ';' that ends its line (a <c>--</c>
    /// comment may follow) or starts it, and rows on FORMAT's own line at the first one. In CSV and JSON a ';' in "…" is a
    /// value's, on whichever line. Read as code, an apostrophe in a row began a string that ended in a comment below. The
    /// webview's <c>formatRows</c> is the same rule. <c>Values</c> has SQL literals and is left to the tokenizer.
    /// </summary>
    /// <param name="nl">The end of FORMAT's line.</param>
    static (int Start, int End) Rows(string s, PgToken name, int nl)
    {
        var start = name.Offset + name.Length;
        while (IsBlank(At(s, start))) start++;
        var own = start < nl ? nl : -1;
        while (IsBlank(At(s, start)) || At(s, start) == '\n') start++;
        if (start >= s.Length || s[start] == ';') return (-1, -1);
        var (quotes, json) = ValuesOf(FormatOf(name));
        var end = s.Length;
        for (var p = start; p < s.Length; p++)
        {
            if (quotes && s[p] is '\\' or '"')
            {
                var close = ValueEnd(s, p, start, json);
                if (close < 0) quotes = false; // a '"' that opens nothing
                else p = close;
            }
            else if (s[p] == ';')
            {
                var after = p + 1;
                while (IsBlank(At(s, after))) after++;
                if (p < own || after >= s.Length || s[after] == '\n' || s[after] == '-' && At(s, after + 1) == '-' || ClientLines.StartsLine(s, p)) { end = p; break; }
            }
        }
        while (IsBlank(s[end - 1]) || s[end - 1] == '\n') end--;
        return (start, end);
    }

    static string FormatOf(PgToken name) => name.Kind == PgTokenKind.QuotedIdent ? UnquoteText(name.Text) : name.Text;

    /// <summary>Whether the format's values stand in "…", and whether they are JSON's.</summary>
    static (bool Quotes, bool Json) ValuesOf(string format)
    {
        var json = format.Contains("JSON", StringComparison.OrdinalIgnoreCase);
        return (json || format.StartsWith("CSV", StringComparison.OrdinalIgnoreCase), json);
    }

    /// <summary>
    /// Where the value that the <c>"</c> at <paramref name="p"/> opens in the rows ends, -1 when nothing closes it; <paramref name="p"/> when
    /// it opens none, and behind a JSON <c>\"</c>: taken for one, it would be read to the text's end by each statement.
    /// </summary>
    static int ValueEnd(string s, int p, int start, bool json) =>
        s[p] == '\\' ? json && At(s, p + 1) is '"' or '\\' ? p + 1 : p
        : json || StartsField(s, p, start) ? ClosingQuote(s, p, json) : p;

    static bool IsBlank(char c) => c != '\n' && SqlChars.IsSpace(c);

    /// <summary>CSV: a '"' opens a value only at a field's start; <c>5" pipe</c> holds one.</summary>
    static bool StartsField(string s, int p, int start)
    {
        var i = p - 1;
        while (i >= start && IsBlank(s[i])) i--;
        return i < start || s[i] is '\n' or ',' or ';' or '|' or ':';
    }

    /// <summary>The '"' that closes the one at <paramref name="open"/>, or -1: JSON escapes one with a <c>\</c>, CSV doubles it.</summary>
    static int ClosingQuote(string s, int open, bool json)
    {
        for (var i = open + 1; i < s.Length; i++)
        {
            if (json && s[i] == '\\') i++;
            else if (s[i] == '"')
            {
                if (json || At(s, i + 1) != '"') return i;
                i++;
            }
        }
        return -1;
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

    /// <summary>
    /// The text that would make another token of token <paramref name="i"/> if it followed: the closing tag of what could open a heredoc
    /// (<c>$tag$</c>), and a <c>"</c> behind rows with one that opens a value nothing closes. Null for any other token.
    /// </summary>
    internal static string? ClosedBy(IReadOnlyList<PgToken> tokens, int i) => tokens[i].Kind switch
    {
        PgTokenKind.Word => tokens[i].Text[0] == '$' ? HeredocTag(tokens[i].Text, 0) : null,
        PgTokenKind.String => LeavesValueOpen(tokens, i) ? "\"" : null,
        _ => null,
    };

    /// <summary>String <paramref name="i"/> is rows (<see cref="Rows"/>), as only they stand behind FORMAT and a name, with a <c>"</c> that nothing closes.</summary>
    static bool LeavesValueOpen(IReadOnlyList<PgToken> tokens, int i)
    {
        var text = tokens[i].Text;
        if (!text.Contains('"')) return false;
        PgToken Before()
        {
            while (--i >= 0 && tokens[i].IsTrivia) { }
            return i >= 0 ? tokens[i] : default;
        }
        var name = Before();
        if (name.Kind != PgTokenKind.Word || !Before().Is("FORMAT") || ValuesOf(name.Text) is not (true, var json)) return false;
        for (var p = 0; p < text.Length; p++)
        {
            if (text[p] is not ('\\' or '"')) continue;
            p = ValueEnd(text, p, 0, json);
            if (p < 0) return true;
        }
        return false;
    }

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
