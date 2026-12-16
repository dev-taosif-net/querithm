using Querithm.Contract;
using Querithm.Contract.Providers;

namespace Querithm.Core.Metadata;

/// <summary>
/// Tier 2's answer as sent to the webview (§9): only items whose name matches the word being typed, at most
/// <see cref="MaxItems"/> in rank order. The dialect services list every object a context allows; on a 10,000-table schema
/// that was every table on every request. Matching is tier 1's (<see cref="CompletionMatch"/>). Snippets (few, labelled by
/// what they insert) pass. When no name matches a word of four letters or more, the names one typo
/// away are sent instead (<see cref="CompletionTypo"/>).
/// </summary>
public static class CompletionFilter
{
    /// <summary>Tier 1's cap (complete.ts MAX_ITEMS): the editor shows no more, and asks again as the word grows.</summary>
    public const int MaxItems = 500;

    /// <param name="ct">The request's token (a newer request, the tier-2 deadline): checked every 256 items.</param>
    public static CompletionItem[] Apply(CompletionItem[] items, string text, int offset, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var prefix = CompletionMatch.WordBefore(text, offset);
        var seen = 0;
        bool Keep(CompletionItem i)
        {
            if ((++seen & 255) == 0) ct.ThrowIfCancellationRequested();
            return i.Kind == CompletionKind.Snippet || CompletionMatch.Matches(prefix, i.Label);
        }
        bool Typo(CompletionItem i)
        {
            if ((++seen & 255) == 0) ct.ThrowIfCancellationRequested();
            if (i.Kind == CompletionKind.Snippet) return false;
            var bare = CompletionMatch.Unquote(i.Label);
            return CompletionTypo.Matches(prefix, bare) && (i.Kind is not (CompletionKind.Keyword or CompletionKind.Func) || CompletionTypo.OfWord(prefix, bare));
        }
        IEnumerable<CompletionItem> kept = prefix.Length == 0 ? items : items.Where(Keep);
        if (prefix.Length == 0 && items.Length <= MaxItems) return Documented(items);
        var list = kept as CompletionItem[] ?? kept.ToArray();
        // Nothing matches the word as it stands: the names one typo away, as tier 1 offers them (CompletionTypo).
        if (prefix.Length >= CompletionTypo.MinWord && !list.Any(i => i.Kind != CompletionKind.Snippet)) list = [.. list, .. items.Where(Typo)];
        if (list.Length <= MaxItems) return Documented(list);
        // The cut keeps the best matches first, as tier 1 ranks them (prefix > camel hump > substring), then sort order:
        // by sort text alone, 500 substring matches could push out the one name that starts with the word (audit M3).
        // Each item's tier once, checking the token as for the match (Gemini review 2026-12-08: the sort was not cancellable).
        var tiers = new int[list.Length];
        for (var i = 0; i < list.Length; i++)
        {
            if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
            tiers[i] = CompletionMatch.Tier(prefix, list[i].Label);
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
}
