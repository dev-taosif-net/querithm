using System.Runtime.CompilerServices;
using Querithm.Contract;

namespace Querithm.Intelligence.Cassandra;

/// <summary>The tables and views of a snapshot by keyspace and name, read once per snapshot: a view and a table of one keyspace never share a name.</summary>
public sealed class CqlTables
{
    /// <summary>The note of a virtual table: the explorer shows it, and the live checks go by it.</summary>
    public const string VirtualNote = "this node only";

    static readonly ConditionalWeakTable<SchemaSnapshot, CqlTables> Cache = new();

    readonly Dictionary<(string Keyspace, string Name), SnapObject> _byName = [];

    CqlTables(SchemaSnapshot snapshot)
    {
        foreach (var o in snapshot.Objects)
            if (o.Kind is ObjectKind.Table or ObjectKind.View) _byName.TryAdd((o.Schema, o.Name), o);
        Names = [.. _byName.Keys.Where(k => k.Keyspace == snapshot.Database).Select(k => k.Name)];
    }

    internal static CqlTables Of(SchemaSnapshot snapshot) => Cache.GetValue(snapshot, static s => new CqlTables(s));

    internal SnapObject? Find(string keyspace, string name) => _byName.GetValueOrDefault((keyspace, name));

    /// <summary>Those of the snapshot's own keyspace.</summary>
    internal IReadOnlyList<string> Names { get; }

    /// <summary>The virtual keyspaces every server since 4.0 has; a snapshot from before the note was kept says nothing of them.</summary>
    internal static bool IsVirtualKeyspace(string keyspace) => keyspace is "system_views" or "system_virtual_schema";
}
