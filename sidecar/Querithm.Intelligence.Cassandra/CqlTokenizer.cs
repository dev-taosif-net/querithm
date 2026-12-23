using System.Text;
using Querithm.Intelligence.PgSql;

namespace Querithm.Intelligence.Cassandra;

/// <summary>A place the server's lexer refuses (the whole request then fails before anything runs), or one it may read differently.</summary>
/// <param name="Line">1-based, counted on '\n' as the tokens' lines are.</param>
/// <param name="Column">1-based.</param>
internal readonly record struct CqlLexError(int Offset, int Line, int Column, string Message);

/// <summary>
/// CQL tokens (Phase D8), in the shared <see cref="PgToken"/> shape. A port of the server's lexer (Lexer.g, the same rules on
/// 4.0, 4.1 and 5.0), each rule checked against the 177 texts spike S0 sent to 4.1 and 5.0 (<c>CqlTokenizerTests</c>). No
/// other engine's tokenizer will do: PostgreSQL's and ClickHouse's nest comments and CQL does not, so
/// <c>/* /* */ DROP TABLE t</c> would hide the DROP from the guard. Never regex, never throws.
/// <list type="bullet">
/// <item>Whitespace: space, \t, \n, \r and nothing else, and a U+FEFF at the very start of a text (a file's byte order mark:
/// it starts no statement, so it is never sent).</item>
/// <item>Comments: <c>--</c> and <c>//</c> up to \n or \r; <c>/* */</c> does not nest.</item>
/// <item>Strings: '…' with '' for a quote and no backslash escape; <c>$$ … $$</c>, closed by the first <c>$$</c>, no tags.</item>
/// <item>Names: an ASCII letter, then letters, digits and '_'; "…" with "" for a quote.</item>
/// <item>Constants: a minus belongs to the digits after it; uuids, <c>0x…</c>, and durations (<c>1h30m</c>, ISO
/// <c>P1Y2M</c>) are one token each. <c>?</c> is a <see cref="PgTokenKind.Param"/>; a ':' stays a token of its own, because
/// only the text around it says whether it names a marker (<see cref="CqlMarkers"/>).</item>
/// <item>A character the server's lexer refuses is a token of its own, so no word beside it is ever swallowed.</item>
/// </list>
/// What the server's lexer refuses, and an unclosed string, name or comment, is also reported as a
/// <see cref="CqlLexError"/>: the classifier then says the text could not be checked, and Production asks.
/// </summary>
public static class CqlTokenizer
{
    /// <summary>A text of nothing but refused characters reports this many and no more.</summary>
    internal const int MaxErrors = 100;

    /// <summary>What the server skips between tokens. Form feed, vertical tab, U+00A0 and every other blank are errors to it.</summary>
    public static bool IsSpace(char c) => c is ' ' or '\t' or '\n' or '\r';

    static bool IsLetter(char c) => SqlChars.IsAsciiLetter(c);
    static bool IsDigit(char c) => SqlChars.IsDigit(c);
    static bool IsHex(char c) => IsDigit(c) || c is (>= 'a' and <= 'f') or (>= 'A' and <= 'F');
    static bool IsNamePart(char c) => IsLetter(c) || IsDigit(c) || c == '_';
    static char At(string s, int i) => i < s.Length ? s[i] : '\0';

    public static List<PgToken> Tokenize(string s) => Tokenize(s, null);

    internal static List<PgToken> Tokenize(string s, List<CqlLexError>? errors)
    {
        var list = new List<PgToken>(Math.Max(16, s.Length / 5));
        var i = 0;
        var line = 1;
        var lineStart = 0;
        void Error(int at, string message)
        {
            if (errors is { Count: < MaxErrors }) errors.Add(new CqlLexError(at, line, at - lineStart + 1, message));
        }
        while (i < s.Length)
        {
            Tier2Cancellation.Check(list.Count);
            var start = i;
            var startLine = line;
            var c = s[i];
            PgTokenKind kind;
            if (IsSpace(c) || (c == '\uFEFF' && i == 0))
            {
                i++;
                while (i < s.Length && IsSpace(s[i])) i++;
                kind = PgTokenKind.Whitespace;
            }
            else if ((c == '-' && At(s, i + 1) == '-') || (c == '/' && At(s, i + 1) == '/'))
            {
                while (i < s.Length && s[i] is not ('\n' or '\r')) i++;
                kind = PgTokenKind.Comment;
            }
            else if (c == '/' && At(s, i + 1) == '*')
            {
                var close = s.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (close < 0) Error(i, "The comment that starts here has no closing */.");
                i = close < 0 ? s.Length : close + 2;
                kind = PgTokenKind.Comment;
            }
            else if (c is '\'' or '"')
            {
                i = QuotedEnd(s, i, c);
                if (!IsClosed(s.AsSpan(start, i - start))) Error(start, c == '\'' ? "The string that starts here has no closing quote." : "The quoted name that starts here has no closing quote.");
                kind = c == '\'' ? PgTokenKind.String : PgTokenKind.QuotedIdent;
            }
            else if (c == '$' && At(s, i + 1) == '$')
            {
                var close = s.IndexOf("$$", i + 2, StringComparison.Ordinal);
                if (close < 0) Error(i, "The $$ string that starts here has no closing $$.");
                i = close < 0 ? s.Length : close + 2;
                kind = PgTokenKind.DollarString;
            }
            else if (ConstantEnd(s, i) is var end and > 0)
            {
                i = end;
                kind = PgTokenKind.Number;
                // `1f`, `1e)`, `1h2`: the server's lexer goes down one path and fails, or cuts the text at another place
                // (`1DROP` is the duration 1d and the name ROP). `1AND` may be fine; the text is then asked about, not refused.
                if (i < s.Length && (IsNamePart(s[i]) || s[i] == '\u00B5')) Error(start, "A number is written together with the word after it. Put a space between them.");
            }
            else if (IsLetter(c))
            {
                while (i < s.Length && IsNamePart(s[i])) i++;
                kind = PgTokenKind.Word;
            }
            else if (c == '?')
            {
                i++;
                kind = PgTokenKind.Param;
            }
            else if (c is '(' or ')' or ',' or ';' or '[' or ']' or '{' or '}' or ':')
            {
                i++;
                kind = PgTokenKind.Punct;
            }
            else if (c == '.')
            {
                i += At(s, i + 1) == '.' ? 2 : 1;
                kind = PgTokenKind.Punct;
            }
            else if (c is '=' or '*' or '/' or '%')
            {
                i++;
                kind = PgTokenKind.Operator;
            }
            else if (c is '<' or '>' or '+' or '-')
            {
                i += At(s, i + 1) == '=' ? 2 : 1;
                kind = PgTokenKind.Operator;
            }
            else if (c == '!' && At(s, i + 1) == '=')
            {
                i += 2;
                kind = PgTokenKind.Operator;
            }
            else
            {
                i += char.IsHighSurrogate(c) && char.IsLowSurrogate(At(s, i + 1)) ? 2 : 1;
                kind = PgTokenKind.Operator;
                Error(start, $"CQL does not allow {CharName(s, start, i)} here.");
            }
            for (var k = start; k < i; k++)
                if (s[k] == '\n') { line++; lineStart = k + 1; }
            list.Add(new PgToken(kind, start, i - start, startLine, s.Substring(start, i - start)));
        }
        return list;
    }

    /// <summary>The refused character as a message can show it: a control, blank or invisible one by its code point.</summary>
    static string CharName(string s, int start, int end)
    {
        var c = s[start];
        return end - start == 1 && c is > ' ' and < '\u007F' ? $"the character {c}" : $"the character U+{(end - start == 2 ? char.ConvertToUtf32(c, s[start + 1]) : c):X4}";
    }

    /// <summary>The end of '…' or "…" opening at <paramref name="i"/> (a doubled quote is one), or of the text.</summary>
    static int QuotedEnd(string s, int i, char quote)
    {
        for (i++; i < s.Length; i++)
        {
            if (s[i] != quote) continue;
            if (At(s, i + 1) != quote) return i + 1;
            i++;
        }
        return s.Length;
    }

    /// <summary>Whether a '…' or "…" token's text has its closing quote ('it'' has not: its last two are one quote).</summary>
    static bool IsClosed(ReadOnlySpan<char> token)
    {
        var quote = token[0];
        var run = 0;
        for (var k = token.Length - 1; k >= 1 && token[k] == quote; k--) run++;
        return run % 2 == 1;
    }

    /// <summary>A string, quoted name or comment that runs to the end of the text because nothing closes it.</summary>
    internal static bool IsUnclosed(PgToken t) => t.Kind switch
    {
        PgTokenKind.String or PgTokenKind.QuotedIdent => !IsClosed(t.Text),
        PgTokenKind.DollarString => t.Length < 4 || !t.Text.EndsWith("$$", StringComparison.Ordinal),
        PgTokenKind.Comment => t.Text[1] == '*' && (t.Length < 4 || !t.Text.EndsWith("*/", StringComparison.Ordinal)),
        _ => false,
    };

    /// <summary>A character the server's lexer refuses, as this tokenizer reports it.</summary>
    internal static bool IsRefused(PgToken t) =>
        t.Kind == PgTokenKind.Operator && t.Text[0] is not ('=' or '*' or '/' or '%' or '<' or '>' or '+' or '-') && t.Text != "!=";

    // ---- constants: numbers, 0x…, uuids, durations ----

    /// <summary>The end of the constant that starts at <paramref name="i"/>, or -1 when none does (a name, an operator).</summary>
    static int ConstantEnd(string s, int i)
    {
        if (UuidEnd(s, i) is var uuid and > 0) return uuid;
        var digits = s[i] == '-' ? i + 1 : i;
        if (At(s, digits) == 'P')
        {
            // P1Y2M is a duration, P1 and P1Yx are names: the longer reading wins, the constant when they are as long.
            var iso = IsoDurationEnd(s, digits);
            var name = digits;
            while (name < s.Length && IsNamePart(s[name])) name++;
            return iso >= name ? iso : -1;
        }
        if (!IsDigit(At(s, digits))) return -1;
        if (digits == i && s[i] == '0' && At(s, i + 1) is 'x' or 'X')
        {
            i += 2;
            while (i < s.Length && IsHex(s[i])) i++;
            return i;
        }
        if (DurationEnd(s, digits) is var duration and > 0) return duration;
        i = Digits(s, digits);
        // 1..2 is the range from 1 to 2, never "1." and ".2".
        if (At(s, i) == '.' && !(At(s, i + 1) == '.' && At(s, i + 2) != '.')) i = Digits(s, i + 1);
        if (At(s, i) is 'e' or 'E')
        {
            var exponent = At(s, i + 1) is '+' or '-' ? i + 2 : i + 1;
            if (IsDigit(At(s, exponent))) i = Digits(s, exponent);
        }
        return i;
    }

    static int Digits(string s, int i)
    {
        while (i < s.Length && IsDigit(s[i])) i++;
        return i;
    }

    static int UuidEnd(string s, int i)
    {
        if (!IsHex(s[i]) || i + 36 > s.Length) return -1;
        for (var k = 0; k < 36; k++)
            if (k is 8 or 13 or 18 or 23 ? s[i + k] != '-' : !IsHex(s[i + k])) return -1;
        return i + 36;
    }

    /// <summary><c>1h30m</c>: digits and a unit, as often as they come (y mo w d h m s ms us µs ns, any case).</summary>
    static int DurationEnd(string s, int i)
    {
        var end = -1;
        while (true)
        {
            var unit = Digits(s, i);
            if (unit == i) return end;
            var after = UnitEnd(s, unit);
            if (after < 0) return end;
            end = i = after;
        }
    }

    static int UnitEnd(string s, int i)
    {
        var next = char.ToLowerInvariant(At(s, i + 1));
        return char.ToLowerInvariant(At(s, i)) switch
        {
            'm' => next is 'o' or 's' ? i + 2 : i + 1,
            'y' or 'w' or 'd' or 'h' or 's' => i + 1,
            'u' or 'n' or '\u00B5' => next == 's' ? i + 2 : -1,
            _ => -1,
        };
    }

    /// <summary>
    /// ISO 8601, capitals only, from the P: <c>P1Y2M10DT2H30M</c>, <c>PT1H</c>, <c>P1W</c>, <c>P0001-02-03T04:05:06</c>; -1 when
    /// it is none (<c>P</c>, <c>PT</c> and <c>P1</c> are names).
    /// </summary>
    static int IsoDurationEnd(string s, int i)
    {
        const string dated = "P0000-00-00T00:00:00";
        if (i + dated.Length <= s.Length)
        {
            var k = 0;
            while (k < dated.Length && (dated[k] == '0' ? IsDigit(s[i + k]) : s[i + k] == dated[k])) k++;
            if (k == dated.Length) return i + k;
        }
        i++;
        var weeks = Digits(s, i);
        if (weeks > i && At(s, weeks) == 'W') return weeks + 1;
        var end = Parts(s, i, "YMD");
        var from = end < 0 ? i : end;
        return At(s, from) == 'T' && Parts(s, from + 1, "HMS") is var time and > 0 ? time : end;
    }

    /// <summary>Digits and one of <paramref name="designators"/>, each at most once and in their order; -1 without any.</summary>
    static int Parts(string s, int i, string designators)
    {
        var end = -1;
        foreach (var d in designators)
        {
            var at = Digits(s, i);
            if (at == i || At(s, at) != d) continue;
            end = i = at + 1;
        }
        return end;
    }

    // ---- names and values ----

    /// <summary>A name in double quotes, a quote in it doubled: any name reads back exactly.</summary>
    public static string Quote(string name) => "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    /// <summary>A string literal in single quotes, a quote in it doubled (CQL has no other escape).</summary>
    public static string Literal(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

    /// <summary>The name a token stands for: folded to lower case unless it is quoted.</summary>
    public static string NameOf(PgToken t) => t.Kind == PgTokenKind.QuotedIdent ? Inner(t.Text) : t.Text.ToLowerInvariant();

    /// <summary>A string token's value ('…' or $$…$$), or null for any other token.</summary>
    public static string? StringValue(PgToken t) => t.Kind switch
    {
        PgTokenKind.String => Inner(t.Text),
        PgTokenKind.DollarString => t.Text[2..(IsUnclosed(t) ? t.Length : t.Length - 2)],
        _ => null,
    };

    /// <summary>The text between the quotes, also while the closing one is still missing.</summary>
    static string Inner(string token)
    {
        var quote = token[0];
        var end = IsClosed(token) ? token.Length - 1 : token.Length;
        if (token.IndexOf(quote, 1, end - 1) < 0) return token[1..end];
        var sb = new StringBuilder(end);
        for (var i = 1; i < end; i++)
        {
            sb.Append(token[i]);
            if (token[i] == quote) i++;
        }
        return sb.ToString();
    }
}
