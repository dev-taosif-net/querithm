namespace Querithm.Contract.Providers;

/// <summary>
/// How tier 2 matches a name with the word being typed: as tier 1 does (rank.ts), by prefix, camel hump or substring,
/// ignoring case, on the label with its delimiters removed and on its last dotted part. The answer's filter
/// (<c>CompletionFilter</c>) and a service that lists only a large schema's best names (<see cref="CompletionNames{T}"/>)
/// read it alike.
/// </summary>
public static class CompletionMatch
{
    /// <summary>0: the label or its last dotted part starts with the word; 1: camel hump; 2: substring; 3: no match (a snippet).</summary>
    public static int Tier(string prefix, string label)
    {
        if (prefix.Length == 0) return 0;
        var bare = Unquote(label);
        var dot = bare.LastIndexOf('.');
        var last = bare.AsSpan(dot + 1);
        if (last.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || bare.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return 0;
        if (Hump(prefix, last) || (dot >= 0 && Hump(prefix, bare))) return 1;
        return bare.Contains(prefix, StringComparison.OrdinalIgnoreCase) ? 2 : 3;
    }

    /// <summary>The name being typed before <paramref name="offset"/>: letters, digits, _ $ # @ (an opening quote ends it).</summary>
    public static string WordBefore(string text, int offset)
    {
        var start = Math.Clamp(offset, 0, text.Length);
        var end = start;
        while (start > 0 && IsWordChar(text[start - 1])) start--;
        return text[start..end];
    }

    static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c is '_' or '$' or '#' or '@';

    public static bool Matches(string prefix, string label)
    {
        var bare = Unquote(label);
        if (bare.Contains(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        var dot = bare.LastIndexOf('.');
        var last = bare.AsSpan(dot + 1);
        return Hump(prefix, last) || (dot >= 0 && Hump(prefix, bare)); // without a dot, last is bare
    }

    /// <summary>The label without its delimiters; itself when it has none.</summary>
    public static string Unquote(string label)
    {
        if (label.AsSpan().IndexOfAny("[]\"`") < 0) return label;
        Span<char> buf = label.Length <= 256 ? stackalloc char[label.Length] : new char[label.Length];
        var n = 0;
        foreach (var c in label) if (c is not ('[' or ']' or '"' or '`')) buf[n++] = c;
        return new string(buf[..n]);
    }

    /// <summary>
    /// Camel / underscore hump match (`oi` → OrderItems, `cId` → CustomerId, `oid` → OrderItemId); the first character
    /// must match. Tier 1's matcher (rank.ts humpMatch): each typed character continues the run just matched or starts at
    /// a later hump, trying every choice. The audit's greedy version took `i` at Item and then missed `d`. Solved bottom-up
    /// in O(word × name) with two rows and no recursion (review 2026-12-08: the recursive port was O(word × name²) and
    /// recursed per character; names come from the server, untrusted). A word past 256 characters or a name past 1,024
    /// is matched by substring only.
    /// </summary>
    static bool Hump(ReadOnlySpan<char> prefix, ReadOnlySpan<char> cand)
    {
        var p = prefix.Length;
        var c = cand.Length;
        if (p == 0) return true;
        if (p > 256 || c > 1024 || c < p || Lower(prefix[0]) != Lower(cand[0])) return false;
        if (p == 1) return true;
        // next[ci]: the word from position pi + 1 matches the name from ci; cur the same for pi.
        Span<bool> next = c + 2 <= 512 ? stackalloc bool[c + 2] : new bool[c + 2];
        Span<bool> cur = c + 2 <= 512 ? stackalloc bool[c + 2] : new bool[c + 2];
        Span<bool> hump = c <= 512 ? stackalloc bool[c] : new bool[c];
        for (var k = 0; k < c; k++) hump[k] = IsHumpStart(cand, k);
        next.Fill(true); // pi == p: the whole word matched
        for (var pi = p - 1; pi >= 1; pi--)
        {
            var pc = Lower(prefix[pi]);
            var literal = !IsAlnum(pc);
            cur[c] = false;
            cur[c + 1] = false;
            // any: some h after ci starts a hump (or is the separator typed) and the rest of the word matches after it.
            var any = false;
            for (var ci = c - 1; ci >= 0; ci--)
            {
                cur[ci] = (Lower(cand[ci]) == pc && next[ci + 1]) || any;
                if (((hump[ci] && Lower(cand[ci]) == pc) || (literal && cand[ci] == pc)) && next[ci + 1]) any = true;
            }
            var t = next;
            next = cur;
            cur = t;
        }
        return next[1];
    }

    // Character classes as rank.ts reads them (ASCII case; any character past 127 counts as a letter), except that a
    // non-ASCII letter still matches its other case, as the filter did before (review 2026-12-08: `äk` → ÄpfelKiste).
    static bool IsUpperAscii(char c) => c is >= 'A' and <= 'Z';
    static bool IsLowerAscii(char c) => c is >= 'a' and <= 'z';
    static bool IsDigitAscii(char c) => c is >= '0' and <= '9';
    static bool IsAlnum(char c) => IsUpperAscii(c) || IsLowerAscii(c) || IsDigitAscii(c) || c > 127;
    static char Lower(char c) => IsUpperAscii(c) ? (char)(c + 32) : c > 127 ? char.ToLowerInvariant(c) : c;

    /// <summary>rank.ts humpStarts: an upper-case letter after a lower-case letter or digit, the last capital of an
    /// acronym before lower case (XMLParser → P), a letter / digit after a separator, the start of a digit run.</summary>
    static bool IsHumpStart(ReadOnlySpan<char> s, int i)
    {
        if (i == 0) return true;
        var c = s[i];
        var p = s[i - 1];
        if (!IsAlnum(c)) return false;
        if (!IsAlnum(p)) return true;
        if (IsUpperAscii(c) && (IsLowerAscii(p) || IsDigitAscii(p))) return true;
        if (IsUpperAscii(c) && IsUpperAscii(p) && i + 1 < s.Length && IsLowerAscii(s[i + 1])) return true;
        return IsDigitAscii(c) && !IsDigitAscii(p);
    }
}
