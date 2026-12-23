using System.Collections.Concurrent;
using Querithm.Contract;
using Querithm.Intelligence.Catalog;

namespace Querithm.Intelligence.Cassandra;

/// <summary>
/// CQL's native functions for one server version (plan §6). The server lists only user functions, so they come from the
/// bundled file (Data/cassandra.json), whose functions carry the first version that has them: 5.0 added <c>to_date</c> and
/// deprecated <c>toDate</c>, and removed <c>dateOf</c> and <c>unixTimestampOf</c>.
/// </summary>
public static class CqlBuiltins
{
    /// <summary>The release lines the file covers. An unknown version is read as the newest, a later one too.</summary>
    static readonly (int Major, int Minor) Oldest = (4, 0), Newest = (5, 0);

    static readonly ConcurrentDictionary<(int Major, int Minor), Lazy<IReadOnlyList<SnapObject>>> ByVersion = new();

    /// <summary>
    /// One object per overload, in the shape of <see cref="SystemCatalog.Routines"/>. A function that still works but has a
    /// newer name says so in <see cref="SnapObject.Comment"/>. <paramref name="serverVersion"/> as the server gives it
    /// (<c>5.0.9</c>, <c>4.1.12</c>, <c>6.0-alpha2</c>), also after the product's name, or null.
    /// </summary>
    public static IReadOnlyList<SnapObject> For(string? serverVersion) =>
        ByVersion.GetOrAdd(Covered(Line(serverVersion) ?? Newest), static v => new Lazy<IReadOnlyList<SnapObject>>(() => Build(v))).Value;

    static (int, int) Covered((int, int) line) => line.CompareTo(Newest) > 0 ? Newest : line.CompareTo(Oldest) < 0 ? Oldest : line;

    /// <summary>A deprecated name: known (signatures, hover), but not offered beside the name that replaced it.</summary>
    public static bool IsDeprecated(SnapObject builtin) => builtin.Comment != null;

    /// <summary>The type <c>vector</c> came with 5.0.</summary>
    public static bool HasVectors(string? serverVersion) => Covered(Line(serverVersion) ?? Newest).CompareTo((5, 0)) >= 0;

    static IReadOnlyList<SnapObject> Build((int Major, int Minor) server)
    {
        if (SystemCatalog.For("cassandra") is not { Versions: { } versions } catalog) return [];
        var list = new List<SnapObject>(catalog.Routines.Count);
        for (var i = 0; i < catalog.Routines.Count; i++)
        {
            var v = versions[i];
            if (Line(v.Since) is { } since && server.CompareTo(since) < 0) continue;
            if (Line(v.Removed) is { } removed && server.CompareTo(removed) >= 0) continue;
            var deprecated = Line(v.Deprecated) is { } from && server.CompareTo(from) >= 0;
            list.Add(deprecated ? catalog.Routines[i] with { Comment = $"Deprecated since Cassandra {v.Deprecated}: use {v.Instead}." } : catalog.Routines[i]);
        }
        return list;
    }

    /// <summary>The release line a version belongs to, or null when the text is no version.</summary>
    static (int Major, int Minor)? Line(string? version)
    {
        if (version == null) return null;
        version = version[(version.LastIndexOf(' ') + 1)..]; // a snapshot's version starts with the product: "Apache Cassandra 5.0.9"
        var dot = version.IndexOf('.');
        if (dot <= 0 || !Number(version.AsSpan(0, dot), out var major)) return null;
        var end = dot + 1;
        while (end < version.Length && char.IsAsciiDigit(version[end])) end++;
        return Number(version.AsSpan(dot + 1, end - dot - 1), out var minor) ? (major, minor) : null;
    }

    // At most three digits: a server's own text is untrusted, and a list is kept for each line.
    static bool Number(ReadOnlySpan<char> digits, out int value)
    {
        value = 0;
        return digits.Length <= 3 && int.TryParse(digits, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out value);
    }
}
