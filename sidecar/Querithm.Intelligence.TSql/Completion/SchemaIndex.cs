using System.Runtime.CompilerServices;
using Querithm.Contract;
using Querithm.Contract.Providers;

namespace Querithm.Intelligence.TSql.Completion;

/// <summary>Case-insensitive lookups over one snapshot, built once per snapshot instance.</summary>
sealed class SchemaIndex
{
    static readonly ConditionalWeakTable<SchemaSnapshot, SchemaIndex> Cache = new();

    public required SchemaSnapshot Snapshot { get; init; }
    public required Dictionary<string, List<SnapObject>> ByName { get; init; }
    public required string[] Schemas { get; init; }
    /// <summary>Objects by id, for a synonym's target (<see cref="SnapObject.TargetObjectId"/>).</summary>
    public required Dictionary<long, SnapObject> ById { get; init; }

    /// <summary>
    /// The object a synonym stands for, through synonym chains (at most 8 hops); the object itself when it is none or its
    /// target is not in this snapshot (completion audit M5: a synonym's columns were never shown).
    /// </summary>
    public SnapObject Resolve(SnapObject o)
    {
        for (var hops = 0; hops < 8 && o.Kind == ObjectKind.Synonym && o.TargetObjectId is { } t && ById.TryGetValue(t, out var next); hops++) o = next;
        return o;
    }

    /// <summary>
    /// Completion audit Phase 1 item 6: SQL Server's catalog views, DMVs / DMFs and INFORMATION_SCHEMA views from the bundled
    /// catalog. Resolved and listed only with their schema (<c>sys.objects</c>): the server never finds them unqualified.
    /// </summary>
    public static readonly IReadOnlyList<SnapObject> SystemObjects = Querithm.Intelligence.Catalog.CatalogList.Relations("mssql");

    /// <summary>An object of the bundled system catalog (item 6), not of the snapshot.</summary>
    public static bool IsSystem(SnapObject o) => o.Id < 0 && o.Note == Querithm.Intelligence.Catalog.SystemCatalog.SystemNote;

    public static SchemaIndex? For(SchemaSnapshot? snap)
    {
        if (snap == null) return null;
        return Cache.GetValue(snap, s =>
        {
            var byName = new Dictionary<string, List<SnapObject>>(StringComparer.OrdinalIgnoreCase);
            foreach (var o in s.Objects.Concat(SystemObjects))
            {
                if (o.Kind is ObjectKind.Trigger or ObjectKind.DbLink or ObjectKind.ForeignServer) continue; // never named as schema objects in queries
                if (!byName.TryGetValue(o.Name, out var list)) byName[o.Name] = list = [];
                list.Add(o);
            }
            var schemas = s.Objects.Concat(SystemObjects).Where(o => o.Kind is not (ObjectKind.DbLink or ObjectKind.ForeignServer) && !string.IsNullOrEmpty(o.Schema))
                .Select(o => o.Schema).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
            var byId = new Dictionary<long, SnapObject>();
            foreach (var o in s.Objects) byId.TryAdd(o.Id, o);
            return new SchemaIndex { Snapshot = s, ByName = byName, Schemas = schemas, ById = byId };
        });
    }

    /// <summary>
    /// The login's default schema in this database (<see cref="SchemaSnapshot.SearchPath"/>, completion audit M6), dbo when
    /// the refresh did not read one.
    /// </summary>
    public string DefaultSchema => Snapshot.SearchPath is [{ Length: > 0 } s, ..] ? s : "dbo";

    /// <summary>Unqualified names resolve as the server resolves them: the login's default schema, then dbo, then (for completion) any schema.</summary>
    public SnapObject? Find(string? schema, string name, Func<SnapObject, bool>? filter = null)
    {
        if (!ByName.TryGetValue(name, out var list)) return null;
        if (schema is { Length: 0 }) schema = null; // Db..t: the login's default schema there
        IEnumerable<SnapObject> candidates = filter == null ? list : list.Where(filter);
        if (schema != null) return candidates.FirstOrDefault(o => string.Equals(o.Schema, schema, StringComparison.OrdinalIgnoreCase));
        SnapObject? dbo = null, any = null;
        foreach (var o in candidates)
        {
            if (IsSystem(o)) continue; // sys.* only with its schema
            if (string.Equals(o.Schema, DefaultSchema, StringComparison.OrdinalIgnoreCase)) return o;
            if (string.Equals(o.Schema, "dbo", StringComparison.OrdinalIgnoreCase)) dbo ??= o;
            any ??= o;
        }
        return dbo ?? any;
    }

    /// <summary>
    /// Whether <paramref name="o"/> is reached by its bare name (M6): it is in the login's default schema, or in dbo with no
    /// object of that name in the default schema before it. Such an object is offered without its schema.
    /// </summary>
    public bool ReachedUnqualified(SnapObject o) =>
        string.Equals(o.Schema, DefaultSchema, StringComparison.OrdinalIgnoreCase)
        || (string.Equals(o.Schema, "dbo", StringComparison.OrdinalIgnoreCase)
            && !(ByName.TryGetValue(o.Name, out var same) && same.Any(x => string.Equals(x.Schema, DefaultSchema, StringComparison.OrdinalIgnoreCase))));

    /// <summary>Too many objects to make an item of each on every request: the slots list their best names (<see cref="CompletionNames{T}"/>).</summary>
    public bool IsLarge => Snapshot.Objects.Length >= CompletionNames.MinObjects;

    readonly System.Collections.Concurrent.ConcurrentDictionary<string, CompletionNames<SnapObject>> _names = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The names of a slot's objects, sorted once per snapshot and <paramref name="slot"/> (the slots, and each schema asked
    /// for: at most 64 kept). <paramref name="sort"/> and <paramref name="label"/> are those of the items made of them.
    /// </summary>
    public CompletionNames<SnapObject> Names(string slot, Func<SnapObject, bool> of, Func<SnapObject, string> sort, Func<SnapObject, string> label)
    {
        if (_names.TryGetValue(slot, out var hit)) return hit;
        ItemBuilder.ReadReserved(Snapshot.Objects.Where(of).SelectMany(static o => new[] { o.Schema, o.Name }));
        var names = new CompletionNames<SnapObject>(Snapshot.Objects.Where(of), o => sort(o) + label(o).ToLowerInvariant(), label, StringComparer.OrdinalIgnoreCase);
        if (_names.Count < 64) _names.TryAdd(slot, names);
        return names;
    }

    public bool HasSchema(string name) => Schemas.Any(s => string.Equals(s, name, StringComparison.OrdinalIgnoreCase));

    public static bool IsRowset(SnapObject o) => o.Kind is ObjectKind.Table or ObjectKind.View or ObjectKind.Tvf or ObjectKind.Synonym;
}

/// <summary>The snapshots reachable from one request: the current database plus other databases on demand.</summary>
/// <param name="noCurrent">
/// The database a script's USE names has no snapshot here yet (review 2026-12-02): no objects of its own, while the
/// server's other databases (USE |, Other.dbo.|) stay reachable.
/// </param>
sealed class SchemaScope(ISchemaSource source, string? profileId, string? database, bool noCurrent = false, IReadOnlyList<string>? knownDatabases = null)
{
    readonly Dictionary<string, SchemaIndex?> others = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A snapshot without objects, for a USE'd database not read yet (one instance: its index is built once).</summary>
    static readonly SchemaSnapshot NoObjects = new() { ProfileId = "", Database = "", Status = SnapshotStatus.Empty, Objects = [], Fks = [] };
    SchemaIndex? current;
    bool loaded;

    public SchemaIndex? Current
    {
        get
        {
            if (!loaded)
            {
                loaded = true;
                // No snapshot of its own yet: an empty one, which still carries the bundled sys.* / INFORMATION_SCHEMA views.
                if (noCurrent) current = SchemaIndex.For(NoObjects);
                else
                    try { current = SchemaIndex.For(source.Get(profileId, database)); } catch { current = null; }
            }
            return current;
        }
    }

    public string? Database => database ?? Current?.Snapshot.Database;

    /// <summary>
    /// Completion audit M6: the scope a request reads — <paramref name="fallback"/>'s, or the database a <c>USE</c> above the
    /// cursor names, spelled as the cache knows it. A name the cache holds no snapshot of (one never read, or a typo) gets
    /// a scope without a snapshot: the tab's objects would be wrong there (tier 1 lists nothing either until the editor has
    /// loaded it), and asking for the name would cache an empty snapshot that pushes real ones out.
    /// </summary>
    public static SchemaScope For(ISchemaSource source, string? profileId, string? used, string? fallback)
    {
        if (used == null || profileId == null) return new SchemaScope(source, profileId, fallback);
        IReadOnlyList<string> list;
        try { list = source.Databases(profileId); }
        catch (Exception e) when (e is not OperationCanceledException) { list = []; }
        var known = list.FirstOrDefault(d => string.Equals(d, used, StringComparison.OrdinalIgnoreCase));
        // The list read here is the scope's too: one read of the database list per request.
        return known != null ? new SchemaScope(source, profileId, known, knownDatabases: list) : new SchemaScope(source, profileId, used, noCurrent: true, knownDatabases: list);
    }

    public SchemaIndex? ForDatabase(string? db)
    {
        if (db == null || (Database != null && string.Equals(db, Database, StringComparison.OrdinalIgnoreCase))) return Current;
        if (profileId == null) return null;
        if (others.TryGetValue(db, out var hit)) return hit;
        SchemaIndex? idx = null;
        try
        {
            // By the cache's own spelling: `archive.dbo.t` asked for a database "archive" it holds nothing of (Phase 2 C6).
            if (Databases().FirstOrDefault(d => string.Equals(d, db, StringComparison.OrdinalIgnoreCase)) is { } known) idx = SchemaIndex.For(source.Get(profileId, known));
        }
        catch { idx = null; }
        others[db] = idx;
        return idx;
    }

    IReadOnlyList<string>? databases = knownDatabases;
    public IReadOnlyList<string> Databases()
    {
        if (databases != null) return databases;
        try { databases = source.Databases(profileId); } catch { databases = []; }
        return databases;
    }

    public bool IsDatabase(string name) => Databases().Any(d => string.Equals(d, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Resolves [db.][schema.]name against the right snapshot.</summary>
    public SnapObject? Find(string? db, string? schema, string name, Func<SnapObject, bool>? filter = null) =>
        ForDatabase(db)?.Find(schema, name, filter);
}
