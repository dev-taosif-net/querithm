namespace Querithm.Contract.Providers;

/// <summary>
/// Names as SQLite and DuckDB compare them: A to Z match a to z, and every other letter is only itself (measured: <c>"ÉMP"</c> and
/// <c>"émp"</c> are two tables of one file). <see cref="StringComparer.OrdinalIgnoreCase"/> takes such a pair for one name.
/// </summary>
public sealed class AsciiNames : StringComparer
{
    public static readonly AsciiNames Comparer = new();

    AsciiNames() { }

    /// <summary>The name with A to Z in lower case: equal for names the engine takes for one.</summary>
    public static string Lower(string name) => string.Create(name.Length, name, static (to, from) => { for (var i = 0; i < to.Length; i++) to[i] = Fold(from[i]); });

    static char Fold(char c) => c is >= 'A' and <= 'Z' ? (char)(c + 32) : c;

    public override bool Equals(string? x, string? y)
    {
        if (ReferenceEquals(x, y)) return true;
        if (x == null || y == null || x.Length != y.Length) return false;
        for (var i = 0; i < x.Length; i++)
            if (Fold(x[i]) != Fold(y[i])) return false;
        return true;
    }

    public override int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y)) return 0;
        if (x == null || y == null) return x == null ? -1 : 1;
        for (var i = 0; i < Math.Min(x.Length, y.Length); i++)
            if (Fold(x[i]).CompareTo(Fold(y[i])) is not 0 and var order) return order;
        return x.Length.CompareTo(y.Length);
    }

    public override int GetHashCode(string obj)
    {
        var hash = new HashCode();
        foreach (var c in obj) hash.Add(Fold(c));
        return hash.ToHashCode();
    }
}
