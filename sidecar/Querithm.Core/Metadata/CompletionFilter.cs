using Querithm.Contract;
using Querithm.Contract.Providers;

namespace Querithm.Core.Metadata;

/// <summary>
/// Tier 2's answer as sent to the webview (§9): only items whose name matches the word being typed, at most
/// <see cref="MaxItems"/> in rank order. The dialect services list every object a context allows; on a 10,000-table schema
/// that was every table on every request. Matching is tier 1's (rank.ts): prefix, camel hump or substring, ignoring case,
/// on the label with its delimiters removed and on its last dotted part. Snippets (few, labelled by what they insert) pass.
/// </summary>
public static class CompletionFilter
{
    /// <summary>Tier 1's cap (complete.ts MAX_ITEMS): the editor shows no more, and asks again as the word grows.</summary>
    public const int MaxItems = 500;

    /// <param name="ct">The request's token (a newer request, the tier-2 deadline): checked every 256 items.</param>
    public static CompletionItem[] Apply(CompletionItem[] items, string text, int offset, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var prefix = WordBefore(text, offset);
        var seen = 0;
        bool Keep(CompletionItem i)
        {
            if ((++seen & 255) == 0) ct.ThrowIfCancellationRequested();
            return i.Kind == CompletionKind.Snippet || Matches(prefix, i.Label);
        }
        IEnumerable<CompletionItem> kept = prefix.Length == 0 ? items : items.Where(Keep);
        if (prefix.Length == 0 && items.Length <= MaxItems) return Documented(items);
        var list = kept as CompletionItem[] ?? kept.ToArray();
        if (list.Length <= MaxItems) return Documented(list);
        // The cut keeps the best matches first, as tier 1 ranks them (prefix > camel hump > substring), then sort order:
        // by sort text alone, 500 substring matches could push out the one name that starts with the word (audit M3).
        // Each item's tier once, checking the token as for the match (Gemini review 2026-12-08: the sort was not cancellable).
        var tiers = new int[list.Length];
        for (var i = 0; i < list.Length; i++)
        {
            if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
            tiers[i] = Tier(prefix, list[i]);
        }
        return Documented(Enumerable.Range(0, list.Length).OrderBy(i => tiers[i]).ThenBy(i => list[i].SortText ?? "￿", StringComparer.Ordinal)
            .ThenBy(i => list[i].Label, StringComparer.OrdinalIgnoreCase).Take(MaxItems).Select(i => list[i]).ToArray());
    }

    /// <summary>The kept items with the documentation their service deferred (<see cref="DeferredDocs"/>, audit M4) built.</summary>
    static CompletionItem[] Documented(CompletionItem[] items)
    {
        // Copy on write: the array may be the dialect's own (a cached answer), never changed in place (Gemini review 2026-11-26).
        CompletionItem[]? copy = null;
        for (var i = 0; i < items.Length; i++)
        {
            var resolved = DeferredDocs.Resolve(items[i]);
            if (ReferenceEquals(resolved, items[i])) continue;
            copy ??= (CompletionItem[])items.Clone();
            copy[i] = resolved;
        }
        return copy ?? items;
    }

    /// <summary>0: the label or its last dotted part starts with the word; 1: camel hump; 2: substring; 3: no match (a snippet).</summary>
    static int Tier(string prefix, CompletionItem item)
    {
        if (prefix.Length == 0) return 0;
        var bare = Unquote(item.Label);
        var dot = bare.LastIndexOf('.');
        var last = dot >= 0 ? bare[(dot + 1)..] : bare;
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

    static bool Matches(string prefix, string label)
    {
        var bare = Unquote(label);
        if (bare.Contains(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        var dot = bare.LastIndexOf('.');
        var last = dot >= 0 ? bare[(dot + 1)..] : bare;
        return Hump(prefix, last) || (dot >= 0 && Hump(prefix, bare)); // without a dot, last is bare
    }

    static string Unquote(string label)
    {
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
    static bool Hump(string prefix, string cand)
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
    static bool IsHumpStart(string s, int i)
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
