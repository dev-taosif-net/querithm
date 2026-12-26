using Querithm.Contract;
using Querithm.Contract.Providers;

namespace Querithm.Core.Execution;

/// <summary>
/// What the cached metadata knows of the names in a run that was cut short (§7): the user's functions, which a query may
/// write through, and the tables without transactions. Cached metadata only: the connection is gone by then, and the names
/// are read only when such a run is asked about. A name counts whatever its case: what is told of it says "may".
/// </summary>
/// <param name="snapshot">The cached schema of a database, or null.</param>
/// <param name="databases">The databases a bare name may be in: the run's first one and its last (a USE in between).</param>
sealed class RunCatalog(Func<string?, SchemaSnapshot?> snapshot, params string?[] databases)
{
    ILookup<string, SnapObject>? _functions, _tables;

    ILookup<string, SnapObject> Functions => _functions ??= Of(Objects(databases), IsFunction);
    ILookup<string, SnapObject> Tables => _tables ??= Of(Objects(databases), KeepsRows);

    static bool IsFunction(SnapObject o) => o.Kind is ObjectKind.Func or ObjectKind.Tvf;
    static bool KeepsRows(SnapObject o) => o.NoRollbackEngine != null;

    static ILookup<string, SnapObject> Of(IEnumerable<SnapObject> objects, Func<SnapObject, bool> of) => objects.Where(of).ToLookup(o => o.Name, StringComparer.OrdinalIgnoreCase);

    IEnumerable<SnapObject> Objects(IEnumerable<string?> of) => of.Distinct().SelectMany(d => snapshot(d)?.Objects ?? []);

    /// <summary>One of the run's databases has a table without transactions: else no statement need be read for one.</summary>
    public bool AnyKeepsRows => Tables.Count > 0;

    public CatalogNames Names => new(
        (schema, name) => Find(Functions, IsFunction, schema, name) != null,
        (schema, name) => Find(Tables, KeepsRows, schema, name) is { } t ? $"{t.Name} ({t.NoRollbackEngine})" : null);

    SnapObject? Find(ILookup<string, SnapObject> held, Func<SnapObject, bool> of, string? schema, string name)
    {
        bool In(SnapObject o) => schema == null || string.Equals(o.Schema, schema, StringComparison.OrdinalIgnoreCase);
        // The one spelled so first: on a server that tells case apart there may be two.
        if (held[name].Where(In).OrderByDescending(o => o.Name == name).FirstOrDefault() is { } found) return found;
        // MySQL's schemas are databases, each with a snapshot of its own.
        return schema == null || databases.Contains(schema) ? null
            : Objects([schema]).FirstOrDefault(o => of(o) && In(o) && string.Equals(o.Name, name, StringComparison.OrdinalIgnoreCase));
    }
}
