using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Querithm.Contract;
using Querithm.Contract.Providers;

namespace Querithm.Intelligence.Cassandra;

/// <summary>
/// The tables and views of a snapshot by keyspace and name, read once per snapshot: a view and a table of one keyspace never
/// share a name. And, for a snapshot too large to make an item of every object, the names each place lists, sorted.
/// </summary>
public sealed class CqlTables
{
    /// <summary>The note of a virtual table: the explorer shows it, and the live checks go by it.</summary>
    public const string VirtualNote = "this node only";

    static readonly ConditionalWeakTable<SchemaSnapshot, CqlTables> Cache = new();

    readonly Dictionary<(string Keyspace, string Name), SnapObject> _byName = [];

    CqlTables(SchemaSnapshot snapshot)
    {
        _snapshot = snapshot;
        foreach (var o in snapshot.Objects)
            if (o.Kind is ObjectKind.Table or ObjectKind.View) _byName.TryAdd((o.Schema, o.Name), o);
        Names = [.. _byName.Keys.Where(k => k.Keyspace == snapshot.Database).Select(k => k.Name)];
    }

    internal static CqlTables Of(SchemaSnapshot snapshot) => Cache.GetValue(snapshot, static s => new CqlTables(s));

    internal SnapObject? Find(string keyspace, string name) => _byName.GetValueOrDefault((keyspace, name));

    readonly SchemaSnapshot _snapshot;
    readonly ConcurrentDictionary<(string Keyspace, string Kinds), CompletionNames<SnapObject>> _slots = new();
    readonly ConcurrentDictionary<string, CompletionNames<(string Name, string Table)>> _indexes = new(StringComparer.Ordinal);

    /// <summary>Too many objects to make an item of each on every request: a place lists its best names.</summary>
    internal static bool IsLarge(SchemaSnapshot snapshot) => snapshot.Objects.Length >= CompletionNames.MinObjects;

    internal static IEnumerable<SnapObject> Listed(SchemaSnapshot snapshot, string keyspace, ObjectKind[] kinds) =>
        snapshot.Objects.Where(o => o.Schema == keyspace && Array.IndexOf(kinds, o.Kind) >= 0);

    /// <summary>The indexes of a keyspace, but for the primary keys, each with its table.</summary>
    internal static IEnumerable<(string Name, string Table)> IndexesOf(SchemaSnapshot snapshot, string keyspace) =>
        snapshot.Objects.Where(o => o.Schema == keyspace && o.Indexes != null).SelectMany(o => o.Indexes!.Where(i => !i.IsPrimary).Select(i => (i.Name, o.Name)));

    /// <summary>What a place lists of a keyspace, sorted once per snapshot.</summary>
    internal CompletionNames<SnapObject> Slot(string keyspace, ObjectKind[] kinds) => _slots.GetOrAdd((keyspace, string.Join(' ', kinds)),
        _ => new CompletionNames<SnapObject>(Listed(_snapshot, keyspace, kinds), static o => o.Name, static o => o.Name, StringComparer.Ordinal));

    internal CompletionNames<(string Name, string Table)> Indexes(string keyspace) => _indexes.GetOrAdd(keyspace,
        k => new CompletionNames<(string Name, string Table)>(IndexesOf(_snapshot, k), static i => i.Name, static i => i.Name, StringComparer.Ordinal));

    /// <summary>Those of the snapshot's own keyspace.</summary>
    internal IReadOnlyList<string> Names { get; }

    /// <summary>The virtual keyspaces every server since 4.0 has; a snapshot from before the note was kept says nothing of them.</summary>
    internal static bool IsVirtualKeyspace(string keyspace) => keyspace is "system_views" or "system_virtual_schema";
}
