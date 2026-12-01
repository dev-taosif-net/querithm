using System.Runtime.CompilerServices;

namespace Querithm.Contract.Providers;

/// <summary>
/// Performance stress 2026-11-30 P2: what a dialect's <see cref="IDialectService.IsPlainQuery"/> needs from a cached
/// schema — its tables (by name, and by schema and name) and the names of everything that runs code when read (views,
/// functions, synonyms…: every kind but a table). Built once per snapshot (a snapshot is immutable; a refresh makes a new
/// one), so a capped run does not walk a 100,000-object catalog each time. Names compare ignoring case: a superset, which
/// only ever makes a statement less plain.
/// </summary>
public sealed class PlainQueryNames
{
    static readonly ConditionalWeakTable<SchemaSnapshot, PlainQueryNames> Cache = new();

    public required string Database { get; init; }
    readonly HashSet<string> _tables = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<(string Schema, string Name)> _qualified = new(SchemaNameComparer.Instance);
    readonly HashSet<string> _code = new(StringComparer.OrdinalIgnoreCase);

    public static PlainQueryNames For(SchemaSnapshot schema) => Cache.GetValue(schema, Build);

    static PlainQueryNames Build(SchemaSnapshot schema)
    {
        var n = new PlainQueryNames { Database = schema.Database };
        foreach (var o in schema.Objects)
        {
            // A table with a note is a foreign or external one (PostgreSQL "foreign table · srv", MySQL CONNECT / SPIDER /
            // FEDERATED): reading it runs work elsewhere, which a stop would cut — the remote side rolls back what it wrote
            // (round-3 audit 2026-11-30, measured on postgres_fdw). It counts with the code objects, never as proven.
            if (o.Kind == ObjectKind.Table && o.Note == null)
            {
                n._tables.Add(o.Name);
                n._qualified.Add((o.Schema, o.Name));
            }
            else n._code.Add(o.Name);
        }
        return n;
    }

    /// <summary>A table of that name in some schema of the snapshot.</summary>
    public bool IsTable(string name) => _tables.Contains(name);

    /// <summary>A table of that schema and name.</summary>
    public bool IsTable(string schema, string name) => _qualified.Contains((schema, name));

    /// <summary>A view, function, synonym or other object that runs code when read, of that name.</summary>
    public bool IsCode(string name) => _code.Contains(name);

    sealed class SchemaNameComparer : IEqualityComparer<(string Schema, string Name)>
    {
        public static readonly SchemaNameComparer Instance = new();
        public bool Equals((string Schema, string Name) a, (string Schema, string Name) b) =>
            string.Equals(a.Schema, b.Schema, StringComparison.OrdinalIgnoreCase) && string.Equals(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        public int GetHashCode((string Schema, string Name) k) =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(k.Schema), StringComparer.OrdinalIgnoreCase.GetHashCode(k.Name));
    }
}
