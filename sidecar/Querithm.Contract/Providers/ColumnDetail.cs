namespace Querithm.Contract.Providers;

/// <summary>
/// What a completion list says beside a column, the same on every engine and in both tiers (completion Phase 2 C5; tier 1:
/// complete.ts columnDetail and sourceText): <c>int NOT NULL PK · ebi: saas.empEmployeeBasicInfo</c>.
/// </summary>
public static class ColumnDetail
{
    /// <param name="nullable">
    /// A table's own column: whether it takes NULL. Null where that is not known: a column of a CTE or a derived table, which
    /// an outer join or a UNION may make nullable, a system view's. The key is said only beside it.
    /// </param>
    /// <param name="source">Where the column comes from (<see cref="Source"/>), or null.</param>
    public static string? Text(string? type, bool? nullable, bool pk, string? source)
    {
        var own = nullable is { } n ? $"{type} {(n ? "NULL" : "NOT NULL")}{(pk ? " PK" : "")}".TrimStart() : type;
        return string.IsNullOrEmpty(own) ? source : string.IsNullOrEmpty(source) ? own : $"{own} · {source}";
    }

    /// <summary><c>ebi: saas.empEmployeeBasicInfo</c>: the alias the statement gives the table, and the table.</summary>
    public static string Source(string? alias, string name) => alias == null ? name : $"{alias}: {name}";
}
