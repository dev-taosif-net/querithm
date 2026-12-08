namespace Querithm.Providers.Sqlite;

/// <summary>
/// How SQLite compares identifiers: case-insensitive for ASCII letters only ("Été" and "été" are two tables), unlike
/// <see cref="StringComparer.OrdinalIgnoreCase"/>, which folds every letter and would merge them (Phase D1 compare).
/// </summary>
public sealed class SqliteNames : StringComparer
{
    public static readonly SqliteNames Comparer = new();

    static char Fold(char c) => c is >= 'A' and <= 'Z' ? (char)(c + 32) : c;

    public override int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y)) return 0;
        if (x == null) return -1;
        if (y == null) return 1;
        var n = Math.Min(x.Length, y.Length);
        for (var i = 0; i < n; i++)
        {
            var d = Fold(x[i]).CompareTo(Fold(y[i]));
            if (d != 0) return d;
        }
        return x.Length.CompareTo(y.Length);
    }

    public override bool Equals(string? x, string? y) => Compare(x, y) == 0;

    public override int GetHashCode(string obj)
    {
        var h = new HashCode();
        foreach (var c in obj) h.Add(Fold(c));
        return h.ToHashCode();
    }
}
