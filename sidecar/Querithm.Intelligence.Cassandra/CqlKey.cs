using System.Runtime.CompilerServices;
using Querithm.Contract;
using Querithm.Intelligence.PgSql;

namespace Querithm.Intelligence.Cassandra;

/// <summary>
/// What the cached schema says about a table's key: which columns find a partition, which order the rows inside it, and what an
/// index covers. Completion orders its columns by it and the live checks judge by it. A snapshot read before the store kept
/// key roles knows none of this (<see cref="Known"/> is false): then nothing may be concluded from it.
/// </summary>
internal sealed class CqlKey
{
    /// <summary>The table's partition key columns are known; false for a snapshot from before key roles were kept.</summary>
    public bool Known => Partition.Count > 0;
    /// <summary>In the order of the key.</summary>
    public IReadOnlyList<SnapColumn> Partition { get; }
    public IReadOnlyList<SnapColumn> Clustering { get; }
    /// <summary>The columns an index other than the key covers, also those of which only the keys or values are indexed.</summary>
    public IReadOnlySet<string> Indexed { get; }
    /// <summary>It has an index beside its key, whatever that covers.</summary>
    public bool HasIndex { get; }
    /// <summary>All of its columns by name, as the server keeps it.</summary>
    public IReadOnlyDictionary<string, SnapColumn> Columns { get; }
    public IReadOnlySet<string> Names { get; }

    CqlKey(SnapObject table)
    {
        var columns = table.Columns ?? [];
        var byName = new Dictionary<string, SnapColumn>(columns.Length, StringComparer.Ordinal);
        foreach (var c in columns) byName.TryAdd(c.Name, c);
        (Columns, Names) = (byName, byName.Keys.ToHashSet(StringComparer.Ordinal));
        Partition = [.. columns.Where(c => c.KeyRole == KeyRole.Partition).OrderBy(c => c.KeyPosition ?? c.Ordinal)];
        Clustering = [.. columns.Where(c => c.KeyRole == KeyRole.Clustering).OrderBy(c => c.KeyPosition ?? c.Ordinal)];
        var targets = (table.Indexes ?? []).Where(i => !i.IsPrimary).SelectMany(i => i.Columns).ToList();
        HasIndex = (table.Indexes ?? []).Any(i => !i.IsPrimary);
        Indexed = targets.Select(t => byName.ContainsKey(t) ? t : InnerName(t)).OfType<string>().ToHashSet(StringComparer.Ordinal);
    }

    static readonly ConditionalWeakTable<SnapObject, CqlKey> Kept = new();

    /// <summary>Read once per table of a snapshot, which never changes: the checks ask for every statement of a script.</summary>
    public static CqlKey Of(SnapObject table) => Kept.GetValue(table, static t => new CqlKey(t));

    /// <summary>The column in <c>keys(m)</c>, <c>values(tags)</c>, <c>entries(m)</c> or <c>full(l)</c>.</summary>
    static string? InnerName(string target) =>
        CqlTokenizer.Tokenize(target).FindAll(t => !t.IsTrivia) is [{ Kind: PgTokenKind.Word }, { Text: "(" }, var name, { Text: ")" }] && name.Kind is PgTokenKind.Word or PgTokenKind.QuotedIdent
            ? CqlTokenizer.NameOf(name) : null;

    /// <summary>The words the explorer has for it (<c>src/explorer/keyRole.ts</c>); null for a column with no part in the key.</summary>
    public static string? RoleText(SnapColumn c) => c.KeyRole switch
    {
        KeyRole.Partition => c.KeyPosition is { } place ? $"partition key {place}" : "partition key",
        KeyRole.Clustering => c.KeyDescending == true ? "clustering ↓" : "clustering ↑",
        KeyRole.Static => "static",
        _ => null,
    };

    /// <summary>What a type is at its core: <c>frozen&lt;list&lt;int&gt;&gt;</c> is a <c>list</c>. Lower case; "" for a type that starts with no word.</summary>
    public static string TypeWord(string type)
    {
        foreach (var t in CqlTokenizer.Tokenize(type))
            if (t.Kind == PgTokenKind.Word && !t.Is("frozen")) return t.Text.ToLowerInvariant();
        return "";
    }
}
