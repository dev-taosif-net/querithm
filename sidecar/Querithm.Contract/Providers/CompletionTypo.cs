namespace Querithm.Contract.Providers;

/// <summary>
/// Names one typo away from the word typed (one letter left out, added, wrong, or swapped with the next): tier 1's
/// typo.ts oneTypo. The word may be the start of the name.
/// </summary>
public static class CompletionTypo
{
    /// <summary>Shorter words are another word's start as often as a typo.</summary>
    public const int MinWord = 4;
    const int MaxWord = 128;

    /// <summary>Whether a keyword or a built-in may stand in for the word: only whole, and from six letters (typo.ts typoOfWord).</summary>
    public static bool OfWord(string word, string label) => word.Length >= 6 && label.Length - label.LastIndexOf('.') - 1 == word.Length;

    /// <summary>The label (without its delimiters) or its last dotted part is one typo away from the word.</summary>
    public static bool Matches(ReadOnlySpan<char> word, string label) =>
        OneTypo(word, label) || (label.LastIndexOf('.') is var dot and >= 0 && OneTypo(word, label.AsSpan(dot + 1)));

    /// <summary>One edit makes <paramref name="word"/> a prefix of <paramref name="name"/>, ignoring case, and nothing less does.</summary>
    static bool OneTypo(ReadOnlySpan<char> word, ReadOnlySpan<char> name)
    {
        if (word.Length is < MinWord or > MaxWord || name.Length < word.Length - 1) return false;
        var i = 0;
        while (i < word.Length && i < name.Length && Same(word[i], name[i])) i++;
        if (i == word.Length) return false; // a prefix as it is
        return Rest(word, i + 1, name, i + 1) // a wrong letter
            || Rest(word, i, name, i + 1) // one left out
            || Rest(word, i + 1, name, i) // one too many
            || (i + 1 < word.Length && i + 1 < name.Length && Same(word[i], name[i + 1]) && Same(word[i + 1], name[i]) && Rest(word, i + 2, name, i + 2)); // two swapped
    }

    static bool Rest(ReadOnlySpan<char> word, int i, ReadOnlySpan<char> name, int j)
    {
        if (j > name.Length || name.Length - j < word.Length - i) return false;
        for (; i < word.Length; i++, j++) if (!Same(word[i], name[j])) return false;
        return true;
    }

    static bool Same(char a, char b) => a == b || char.ToLowerInvariant(a) == char.ToLowerInvariant(b);
}
