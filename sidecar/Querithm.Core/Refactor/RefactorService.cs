using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core.Compare;
using Querithm.Core.Metadata;
using Querithm.Core.Sessions;

namespace Querithm.Core.Refactor;

/// <summary>
/// refactor.*: what is at the cursor, every reference to a schema object or column in the database's cached
/// definitions and the open tabs, and a previewed rename whose script (M5's guarded wrapper) rewrites what it touches.
/// The target is always resolved against the sidecar's own snapshot.
/// </summary>
public sealed class RefactorService(SessionManager sessions, MetadataService metadata, ObjectService objects, DefinitionFetcher definitions, ProviderRegistry providers)
{
    /// <summary>Name lookups over one snapshot, built once per snapshot instance.</summary>
    sealed class Index
    {
        public required Dictionary<string, List<SnapObject>> ByName { get; init; }
        public required Dictionary<(string, string), SnapObject> ByQualified { get; init; }
    }

    readonly ConditionalWeakTable<SchemaSnapshot, Index> _indexes = new();
    /// <summary>Scans of one definition for one target: a repeated search (Search again, the rename preview) parses nothing.</summary>
    readonly ConcurrentDictionary<string, RefScan> _scans = new(StringComparer.Ordinal);

    static StringComparer NamesFor(IDbProvider p) => p.Traits.NameMatch;

    /// <summary>
    /// How an engine's renames behave (Phase D0e: one exhaustive table instead of SQL Server / else-PostgreSQL branches,
    /// so an engine without its own rules is refused rather than treated like one of them).
    /// </summary>
    /// <param name="RenameRecreates">
    /// Phase D4 S11 (Oracle): views and routines have no RENAME, so the renamed object is created under the new name from
    /// its rewritten definition and the old one dropped after it (the dialect refuses <c>RenameObject</c> for them).
    /// </param>
    /// <param name="OneNamespace">Phase D4 S11 (Oracle): tables, views, sequences, synonyms, routines, packages and types of a schema share one name space.</param>
    /// <param name="CreateOrderFromText">
    /// Phase 2 slice 1b (DuckDB): a view is bound when it is created, so rewritten modules are created in the order their
    /// own text gives (what one reads goes first), as for <paramref name="RenameRecreates"/>.
    /// </param>
    /// <param name="ForeignKeysBlockRename">
    /// Phase 2 slice 1b (DuckDB 1.5.6, measured): a table a foreign key references cannot be renamed, nor a column in a
    /// foreign key ("Dependency Error" / "involved in the foreign key constraint"); an index blocks both too.
    /// </param>
    /// <param name="ViewsRenameOutputColumn">
    /// Phase 2 slice 1b (SQLite 3.53, measured): RENAME COLUMN rewrites a view's select list, so the view's output column
    /// takes the new name as well.
    /// </param>
    /// <param name="TableColumnsOnly">
    /// Review of slice 1b (SQLite, DuckDB): RENAME COLUMN takes a table only; a view's columns come from its definition, so
    /// a rename of one is refused up front instead of a script that always fails. OPEN-ITEMS 2026-12-06: so do MySQL /
    /// MariaDB and TiDB (ALTER TABLE refuses a view, and there is no ALTER VIEW … RENAME COLUMN), Oracle (ALTER TABLE …
    /// RENAME COLUMN refuses a view, ORA-00942 / ORA-01702) and SQL Server, whose sp_rename renames a view's column in the
    /// catalog only: the view's text keeps the old name and gives it back when the view is refreshed or altered (documented:
    /// sp_rename does not change the text of modules, and sp_refreshview reads the view's columns from its text again).
    /// </param>
    /// <param name="RoutinesReadAgain">
    /// DuckDB 1.5.6: a macro's parameter defaults are in no catalog view, so a macro whose default alone changed keeps its marker
    /// and its cached text. The rename reads the macros it may write again, so an old default never comes back with the script. One
    /// whose defaults could not be read (<see cref="IRenameScripts.IsWhole"/>) is left out, and the preview names it.
    /// </param>
    /// <param name="CaseOnlyRename">False where the engine refuses a new name that differs from the old one in case only (SQLite 3.53, measured).</param>
    /// <param name="KeyColumnsBlockRename">
    /// Phase D5 (ClickHouse 26.8, measured): a column of a table's sorting or primary key cannot be renamed
    /// (ALTER_OF_COLUMN_IS_FORBIDDEN); the snapshot lists those keys as the "PRIMARY KEY" / "ORDER BY" indexes that are no row key.
    /// </param>
    /// <param name="DictionariesUnchecked">
    /// Phase D5 (ClickHouse): a dictionary's attribute cannot be renamed in place. Dictionaries that load from the renamed table
    /// are found from their definitions (<see cref="IMetadataProvider.GetDependenciesAsync"/>) and checked with the finder
    /// (lead review 2): a table one loads from, and a column one reads, refuse the rename with what to do instead.
    /// </param>
    /// <param name="MaterializedViewDependents">
    /// Phase D5 (ClickHouse, measured): a materialized view that reads a renamed table or column stops receiving rows without
    /// an error. The catalog lists the materialized views that read a table, in any database
    /// (<see cref="IMetadataProvider.GetDependenciesAsync"/>): one in another database (whose definitions are not scanned) refuses
    /// the rename, and one of this database that a column rename finds no hit in (it may select <c>*</c>) gets a review line.
    /// </param>
    /// <param name="DependentsBlockRename">
    /// Phase D6 (CockroachDB 26.2, measured): the server keeps what views and routines read by id and refuses to rename it
    /// while one of them reads it (2BP01; a routine they call: 0A000), so the rename is refused up front with their names
    /// (<see cref="IReferenceFinder.BlocksRename"/>) and no module is ever rewritten.
    /// </param>
    /// <param name="DependenciesFromText">
    /// CockroachDB (v26.2): <c>pg_depend</c> is empty, so the catalog's dependencies name only triggers; the views and
    /// routines an object is used by, and what a view or routine uses, are read from the cached definitions with the finder
    /// (<see cref="DependenciesAsync"/>, OPEN-ITEMS 2026-12-09).
    /// </param>
    sealed record RenameRules(
        bool ModuleNamesResolveInOwnSchema, bool ServerRenamesOwnHeader, bool SchemaBinding, bool ColumnRenameNeedsModel, bool RoutineOverloads, bool RelationsShareNamespace,
        bool RecreateDropsFirst = false, bool RenameRecreates = false, bool OneNamespace = false, bool CreateOrderFromText = false,
        bool ForeignKeysBlockRename = false, bool ViewsRenameOutputColumn = false, bool TableColumnsOnly = false,
        bool RoutinesReadAgain = false, bool CaseOnlyRename = true, bool KeyColumnsBlockRename = false, bool DictionariesUnchecked = false,
        bool MaterializedViewDependents = false, bool DependentsBlockRename = false, bool DependenciesFromText = false);

    static RenameRules RulesFor(Engine e) => e switch
    {
        // SQL Server: sp_rename leaves module text alone; schema-bound modules block; one name space per schema (types apart).
        Engine.Mssql => new(ModuleNamesResolveInOwnSchema: true, ServerRenamesOwnHeader: false, SchemaBinding: true, ColumnRenameNeedsModel: true,
            RoutineOverloads: false, RelationsShareNamespace: false, TableColumnsOnly: true),
        // PostgreSQL: ALTER … RENAME rewrites the header; routines overload by arguments; relations and types share pg_class / pg_type.
        Engine.Pg => new(ModuleNamesResolveInOwnSchema: false, ServerRenamesOwnHeader: true, SchemaBinding: false, ColumnRenameNeedsModel: false,
            RoutineOverloads: true, RelationsShareNamespace: true),
        // MySQL / MariaDB: a module's bare names resolve in its own database; RENAME TABLE renames tables and views (one name
        // space), leaving every definition that names them alone; routines cannot be renamed (the dialect refuses).
        // TiDB (Phase D7): MySQL's statements and name rules; it has no routines or triggers, only views to recreate.
        Engine.MySql or Engine.TiDb => new(ModuleNamesResolveInOwnSchema: true, ServerRenamesOwnHeader: true, SchemaBinding: false, ColumnRenameNeedsModel: false,
            RoutineOverloads: false, RelationsShareNamespace: true, RecreateDropsFirst: true, TableColumnsOnly: true), // no CREATE OR REPLACE for routines and triggers
        // Oracle (D4 S11): a unit's bare names resolve in its owner's schema; view and PL/SQL text is stored as written and
        // only becomes invalid on a rename; ALTER TABLE … RENAME [COLUMN] exists, views and routines are recreated.
        Engine.Oracle => new(ModuleNamesResolveInOwnSchema: true, ServerRenamesOwnHeader: false, SchemaBinding: false, ColumnRenameNeedsModel: false,
            RoutineOverloads: false, RelationsShareNamespace: true, RenameRecreates: true, OneNamespace: true, TableColumnsOnly: true),
        // SQLite (slice 1b): a view or trigger reads its own schema's objects; ALTER TABLE … RENAME [COLUMN] rewrites every
        // view, trigger and foreign key that names the table or column (the finder reports them as server-updated).
        Engine.Sqlite => new(ModuleNamesResolveInOwnSchema: true, ServerRenamesOwnHeader: true, SchemaBinding: false, ColumnRenameNeedsModel: false,
            RoutineOverloads: false, RelationsShareNamespace: true, RecreateDropsFirst: true, ViewsRenameOutputColumn: true, TableColumnsOnly: true, CaseOnlyRename: false),
        // DuckDB (slice 1b): a view's bare names resolve in its own schema first; views and macros are stored as text and
        // break on a rename, so they are created again (CREATE OR REPLACE) in dependency order; macros overload.
        Engine.DuckDb => new(ModuleNamesResolveInOwnSchema: true, ServerRenamesOwnHeader: true, SchemaBinding: false, ColumnRenameNeedsModel: false,
            RoutineOverloads: true, RelationsShareNamespace: true, CreateOrderFromText: true, ForeignKeysBlockRename: true, TableColumnsOnly: true, RoutinesReadAgain: true),
        // ClickHouse (D5, measured on 26.8): RENAME TABLE renames tables, views, materialized views and dictionaries in one name
        // space per database and rewrites the object's own header; views and materialized views keep the old name in their
        // stored query (the server qualifies bare names with the database when they are created), so views are created again
        // in dependency order and materialized views take ALTER … MODIFY QUERY; a view's columns cannot be renamed.
        Engine.ClickHouse => new(ModuleNamesResolveInOwnSchema: true, ServerRenamesOwnHeader: true, SchemaBinding: false, ColumnRenameNeedsModel: false,
            RoutineOverloads: false, RelationsShareNamespace: true, CreateOrderFromText: true, TableColumnsOnly: true, KeyColumnsBlockRename: true,
            DictionariesUnchecked: true, MaterializedViewDependents: true),
        // CockroachDB (D6): PostgreSQL's names and name spaces; views and routines block a rename of what they read, triggers
        // follow it; a view's columns cannot be renamed (no ALTER VIEW … RENAME COLUMN).
        Engine.CockroachDb => new(ModuleNamesResolveInOwnSchema: false, ServerRenamesOwnHeader: true, SchemaBinding: false, ColumnRenameNeedsModel: false,
            RoutineOverloads: true, RelationsShareNamespace: true, TableColumnsOnly: true, DependentsBlockRename: true, DependenciesFromText: true),
        _ => throw new QuerithmException("refactorUnsupported", $"Rename is not available for {ProfileRules.EngineName(e)} yet."),
    };

    // Triggers, database links and foreign servers are not refactored by object name (and may share a table's name), so name lookups skip them.
    static bool IsRefactorIndexable(ObjectKind k) => k is not (ObjectKind.Trigger or ObjectKind.DbLink or ObjectKind.ForeignServer);

    Index IndexOf(SchemaSnapshot snap, StringComparer names) => _indexes.GetValue(snap, s => new Index
    {
        ByName = s.Objects.Where(o => IsRefactorIndexable(o.Kind)).GroupBy(o => o.Name, names).ToDictionary(g => g.Key, g => g.ToList(), names),
        ByQualified = s.Objects.Where(o => IsRefactorIndexable(o.Kind)).GroupBy(o => (o.Schema, o.Name), new NamePairComparer(names)).ToDictionary(g => g.Key, g => g.First(), new NamePairComparer(names)),
    });

    /// <param name="database">The database the text runs in: a three-part name with another database's name is not its object.</param>
    /// <param name="ct">The request's token: the finders check it while they walk a text.</param>
    RefContext Context(SchemaSnapshot? snap, string defaultSchema, StringComparer names, string? database, CancellationToken ct = default)
    {
        if (snap == null) return new RefContext { DefaultSchema = defaultSchema, Columns = (_, _) => null, SchemasOf = _ => [], Database = database, Cancel = ct };
        var idx = IndexOf(snap, names);
        return new RefContext
        {
            DefaultSchema = defaultSchema, Database = database, Cancel = ct,
            Columns = (s, t) => idx.ByQualified.TryGetValue((s, t), out var o) && o.Columns is { } c ? c.Select(x => x.Name).ToArray() : null,
            SchemasOf = n => idx.ByName.TryGetValue(n, out var list) ? list.Select(o => o.Schema).Distinct(names).ToArray() : [],
        };
    }

    /// <summary>dbo / public; Oracle's login schema; where a database is the schema (MySQL, SQLite's main), the tab's database.</summary>
    static string DefaultSchema(Session? s, IDbProvider p, string? database) =>
        p.Traits.DefaultSchema ?? (s != null ? p.LoginSchema(s.Profile) : null) ?? database ?? "";

    static RefKind Map(RefactorKind k) => (RefKind)(int)k;
    static RefactorKind Map(RefKind k) => (RefactorKind)(int)k;

    static RefactorKind KindOf(ObjectKind k) => k switch
    {
        ObjectKind.View => RefactorKind.View, ObjectKind.Proc => RefactorKind.Procedure, ObjectKind.Func or ObjectKind.Tvf => RefactorKind.Function,
        ObjectKind.Type => RefactorKind.Type, ObjectKind.Sequence => RefactorKind.Sequence, _ => RefactorKind.Table,
    };

    static IReferenceFinder Finder(IDbProvider p)
    {
        FeatureGuard.Require(p, Feature.References); // the provider's own reason first
        return p.References ?? throw new QuerithmException("refactorUnsupported", $"Find usages and rename are not available for {p.Engine} yet.");
    }

    // ---------------------------------------------------------------------------------------------- symbol at cursor

    public SymbolAtResult SymbolAt(SymbolAtParams p)
    {
        Session? s = p.SessionId != null ? sessions.Get(p.SessionId) : null;
        var provider = s?.Provider ?? providers.ForDialect(p.Dialect) ?? throw QuerithmException.Invalid($"No provider for {p.Dialect}.");
        var f = Finder(provider);
        if (p.Offset < 0 || p.Offset > p.Text.Length) throw QuerithmException.Invalid("The offset is outside the text.");
        if (f.LocalOccurrences(p.Text, p.Offset) is { Count: > 0 } local)
            return new SymbolAtResult { Local = local.Select(x => new TextSpan { Offset = x.Offset, Length = x.Length }).ToArray() };
        if (s == null) return new SymbolAtResult();
        var db = p.Database ?? s.Database;
        var snap = db == null ? null : metadata.Cache.Get(s.Profile.Id, db, s.Id);
        if (snap == null) return new SymbolAtResult();
        var names = NamesFor(provider);
        var t = f.TargetAt(p.Text, p.Offset, Context(snap, DefaultSchema(s, provider, db), names, db));
        if (t == null) return new SymbolAtResult();
        var resolved = Resolve(snap, names, new RefactorTarget { Kind = Map(t.Kind), Schema = t.Schema, Name = t.Name, Column = t.Column }, out _);
        return new SymbolAtResult { Target = resolved };
    }

    /// <summary>The target as the snapshot knows it (its real kind and spelling), or null with the reason.</summary>
    RefactorTarget? Resolve(SchemaSnapshot snap, StringComparer names, RefactorTarget t, out string? why)
    {
        why = null;
        var idx = IndexOf(snap, names);
        if (!idx.ByQualified.TryGetValue((t.Schema, t.Name), out var o))
        {
            if (snap.Objects.FirstOrDefault(x => x.Kind is ObjectKind.DbLink or ObjectKind.ForeignServer
                    && names.Equals(x.Schema, t.Schema) && names.Equals(x.Name, t.Name)) is { } ext)
            {
                var label = string.IsNullOrEmpty(ext.Schema) ? ext.Name : $"{ext.Schema}.{ext.Name}";
                why = $"{label} is a {(ext.Kind == ObjectKind.DbLink ? "database link" : "foreign server")}: find usages and rename are not available for it.";
                return null;
            }
            why = $"{(string.IsNullOrEmpty(t.Schema) ? t.Name : $"{t.Schema}.{t.Name}")} is not in the cached metadata.";
            return null;
        }
        if (o.Kind is ObjectKind.Package or ObjectKind.PackageBody)
        {
            why = $"{o.Schema}.{o.Name} is a package: its usages are its members' calls, and finding or renaming package members is not available yet.";
            return null;
        }
        if (o.Kind == ObjectKind.Synonym) { why = $"{o.Schema}.{o.Name} is a synonym: find the usages of the object it points to."; return null; }
        if (t.Kind == RefactorKind.Column)
        {
            var c = o.Columns?.FirstOrDefault(x => names.Equals(x.Name, t.Column));
            if (c == null || o.Kind is not (ObjectKind.Table or ObjectKind.View)) { why = $"{o.Schema}.{o.Name} has no column {t.Column}."; return null; }
            return new RefactorTarget { Kind = RefactorKind.Column, Schema = o.Schema, Name = o.Name, Column = c.Name };
        }
        return new RefactorTarget { Kind = KindOf(o.Kind), Schema = o.Schema, Name = o.Name };
    }

    // ---------------------------------------------------------------------------------------------- find usages

    sealed record Found(SnapObject? Object, string? TabId, string Text, RefHit Hit);

    sealed class ScanResult
    {
        public required Session Session { get; init; }
        public required string Database { get; init; }
        public required SchemaSnapshot Snapshot { get; init; }
        public required IReferenceFinder Finder { get; init; }
        public required RefactorTarget Target { get; init; }
        public required StringComparer Names { get; init; }
        public List<Found> Found { get; } = [];
        public ConcurrentBag<UncheckedObject> Unchecked { get; } = [];
        public ConcurrentBag<SnapObject> ServerUpdated { get; } = [];
        public Dictionary<long, string> Definitions { get; } = [];
        public int Scanned;
    }

    ObjectRef Ref(ScanResult r, SnapObject o) => new()
    {
        ProfileId = r.Session.Profile.Id, Database = r.Database, Schema = o.Schema, Name = o.Name, Kind = o.Kind, ObjectId = o.Id,
    };

    /// <param name="forRename">The definitions found are written back: those a cached text cannot be trusted for are read again (<see cref="RenameRules.RoutinesReadAgain"/>).</param>
    async Task<ScanResult> ScanAsync(string sessionId, string? database, RefactorTarget target, OpenTabText[]? tabs, CancellationToken ct, bool forRename = false)
    {
        var s = sessions.Get(sessionId);
        var f = Finder(s.Provider);
        var db = database ?? s.Database ?? throw QuerithmException.Invalid("Choose a database.");
        await definitions.EnsureAsync(s.Id, db, ct).ConfigureAwait(false);
        var snap = metadata.Cache.Get(s.Profile.Id, db, s.Id);
        if (snap == null || snap.Objects.Length == 0) throw new QuerithmException("refactorMetadata", $"The metadata of {db} is not loaded yet. Open the database in the explorer and try again.");
        var names = NamesFor(s.Provider);
        var resolved = Resolve(snap, names, target, out var why) ?? throw new QuerithmException("refactorTarget", why!);
        var r = new ScanResult { Session = s, Database = db, Snapshot = snap, Finder = f, Target = resolved, Names = names };
        var rt = new RefTarget(Map(resolved.Kind), resolved.Schema, resolved.Name, resolved.Column);
        var needle = resolved.Column ?? resolved.Name;
        // Cheap pre-filter: a module that does not name it as a word cannot reference it — nor a column of a table it
        // never names (the finder resolves a column only through its table in the same statement). M12: applied while the
        // rows are read, so only the definitions that pass stay in memory (not every module of the database at once).
        bool Candidate(string def) => RefText.ContainsWord(def, needle) && (resolved.Column == null || RefText.ContainsWord(def, resolved.Name));
        var defs = metadata.Store.DefinitionsContaining(s.Profile.Id, db, needle, Candidate);
        if (forRename && RulesFor(s.Provider.Engine).RoutinesReadAgain
            && snap.Objects.Where(o => o.Kind is ObjectKind.Func or ObjectKind.Tvf or ObjectKind.Proc && defs.GetValueOrDefault(o.Id) != null).Select(o => o.Id).ToArray() is { Length: > 0 } routines)
        {
            var now = await objects.OnConnectionAsync(s.Id, db, (c, dct) => s.Provider.Metadata.GetDefinitionsAsync(c, routines, dct), ct).ConfigureAwait(false);
            metadata.Store.CacheDefinitions(s.Profile.Id, db, now);
            foreach (var id in routines) defs.Remove(id); // one that is gone is not created again
            foreach (var (id, text) in now) if (text == null || Candidate(text)) defs[id] = text;
        }
        var found = new ConcurrentBag<Found>();
        // Packages too (Oracle, D4 S11): a body that reads the target breaks with it like any routine.
        var modules = snap.Objects.Where(o => o.Kind is ObjectKind.View or ObjectKind.Proc or ObjectKind.Func or ObjectKind.Tvf or ObjectKind.Trigger
            or ObjectKind.Package or ObjectKind.PackageBody).ToList();
        ParallelCancellable(ct, () => Parallel.ForEach(modules, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Environment.ProcessorCount }, o =>
        {
            if (!defs.TryGetValue(o.Id, out var def)) return;
            if (def == null)
            {
                r.Unchecked.Add(new UncheckedObject { Object = Ref(r, o), Reason = "Encrypted, wrapped or not visible to this login (VIEW DEFINITION): its definition is not available, so it cannot be checked." });
                return;
            }
            Interlocked.Increment(ref r.Scanned);
            // Unqualified names in a module resolve against the module's schema (SQL Server) or the default one.
            var ctx = Context(snap, RulesFor(s.Provider.Engine).ModuleNamesResolveInOwnSchema ? o.Schema : DefaultSchema(s, s.Provider, db), names, db, ct);
            // The snapshot's modify marker changes with the object, so a cached scan never outlives its definition.
            var key = $"{s.Profile.Id}|{db}|{o.Id}|{o.ModifyDate}|{def.Length}|{rt}";
            var scan = _scans.GetOrAdd(key, _ => f.Find(def, rt, ctx));
            if (scan.DynamicSql)
                r.Unchecked.Add(new UncheckedObject { Object = Ref(r, o), Reason = "Builds SQL at run time (EXEC / sp_executesql / EXECUTE / EXECUTE IMMEDIATE): it may reference this, but that cannot be checked." });
            if (scan.Hits.Count == 0) return;
            if (f.ServerTracked(def, o.Kind)) r.ServerUpdated.Add(o);
            foreach (var h in scan.Hits) found.Add(new Found(o, null, def, h));
        }));
        // Only the modules with a hit are read again (the rename preview rewrites those, and only those).
        foreach (var hit in found) if (hit.Object is { } o && !r.Definitions.ContainsKey(o.Id)) r.Definitions[o.Id] = hit.Text;
        if (_scans.Count > 20_000) _scans.Clear();
        var mentioned = (tabs ?? []).Where(t => t.Text.Length <= 4_000_000 && RefText.ContainsWord(t.Text, needle) &&
                                                (resolved.Column == null || RefText.ContainsWord(t.Text, resolved.Name)));
        ParallelCancellable(ct, () => Parallel.ForEach(mentioned, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Environment.ProcessorCount }, tab =>
        {
            var scan = f.Find(tab.Text, rt, Context(snap, DefaultSchema(s, s.Provider, db), names, db, ct));
            foreach (var h in scan.Hits) found.Add(new Found(null, tab.TabId, tab.Text, h));
        }));
        r.Found.AddRange(found.OrderBy(x => x.TabId == null ? 1 : 0).ThenBy(x => x.TabId).ThenBy(x => x.Object?.Schema).ThenBy(x => x.Object?.Name).ThenBy(x => x.Hit.Offset));
        return r;
    }

    /// <summary>
    /// A parallel loop whose bodies may stop on the request's token (the finders check it): their cancellations come out as
    /// one <see cref="OperationCanceledException"/>, not an <see cref="AggregateException"/> the caller would report as a failure.
    /// </summary>
    internal static void ParallelCancellable(CancellationToken ct, Action loop)
    {
        try { loop(); }
        catch (AggregateException e) when (e.InnerExceptions.All(x => x is OperationCanceledException))
        {
            throw new OperationCanceledException(e.InnerExceptions[0].Message, e, ct);
        }
    }

    static string HitId(Found f) => f.TabId != null ? $"t:{f.TabId}:{f.Hit.Offset}" : $"o:{f.Object!.Id}:{f.Hit.Offset}";

    UsageHit Hit(ScanResult r, Found f)
    {
        var text = f.Text;
        var lineStart = text.LastIndexOf('\n', Math.Max(0, f.Hit.Offset - 1)) + 1;
        if (f.Hit.Offset == 0) lineStart = 0;
        var lineEnd = text.IndexOf('\n', f.Hit.Offset);
        if (lineEnd < 0) lineEnd = text.Length;
        var line = 1;
        for (var i = 0; i < lineStart; i++) if (text[i] == '\n') line++;
        var snippet = text[lineStart..lineEnd].Trim();
        return new UsageHit
        {
            Id = HitId(f), TabId = f.TabId, Object = f.Object == null ? null : Ref(r, f.Object), Line = line, Column = f.Hit.Offset - lineStart + 1,
            Offset = f.Hit.Offset, Length = f.Hit.Length, Snippet = snippet.Length > 200 ? snippet[..200] + "…" : snippet,
            Confidence = f.Hit.Confidence == RefConfidence.Exact ? UsageConfidence.Exact : UsageConfidence.Possible, Reason = f.Hit.Reason, Definition = f.Hit.Definition,
        };
    }

    public async Task<FindUsagesResult> FindUsagesAsync(FindUsagesParams p, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var r = await ScanAsync(p.SessionId, p.Database, p.Target, p.Tabs, ct).ConfigureAwait(false);
        return new FindUsagesResult
        {
            Target = r.Target, Hits = r.Found.Select(f => Hit(r, f)).ToArray(),
            Unchecked = r.Unchecked.OrderBy(u => u.Object.Schema).ThenBy(u => u.Object.Name).ToArray(),
            ServerUpdated = r.ServerUpdated.Distinct().Select(o => Ref(r, o)).ToArray(), ObjectsScanned = r.Scanned, ElapsedMs = sw.Elapsed.TotalMilliseconds,
        };
    }

    /// <summary>Why a view's column cannot be renamed here (see <see cref="RenameRules.TableColumnsOnly"/>).</summary>
    internal static string ViewColumnRefusal(Engine engine) => engine == Engine.Mssql
        ? "SQL Server cannot rename a column of a view for good: sp_rename changes only the catalog's name, and the view's definition keeps the old one, which comes back when the view is refreshed or altered. Name it with AS in the view's definition (Modify)."
        : $"{ProfileRules.EngineName(engine)} cannot rename a column of a view: name it with AS in the view's definition.";

    // ---------------------------------------------------------------------------------------------- dependencies

    /// <summary>
    /// meta.dependencies: the catalog's list, and where the engine's catalog does not record what views and routines read
    /// (<see cref="RenameRules.DependenciesFromText"/>), the ones read from the cached definitions on tokens: the modules that
    /// use the object, and what the object (a view or routine) uses.
    /// </summary>
    public async Task<Dependency[]> DependenciesAsync(DefinitionParams p, CancellationToken ct)
    {
        var catalog = await objects.DependenciesAsync(p, ct).ConfigureAwait(false);
        var s = sessions.Get(p.SessionId);
        // The finder first: an engine without one (Cassandra) has no rename rules to ask for either, and its catalog's list is the whole answer.
        if (s.Provider.References is not { } finder || !RulesFor(s.Provider.Engine).DependenciesFromText)
            return catalog;
        var db = p.Object.Database ?? s.Database;
        if (db == null) return catalog;
        await definitions.EnsureAsync(s.Id, db, ct).ConfigureAwait(false);
        var snap = metadata.Cache.Get(s.Profile.Id, db, s.Id);
        if (snap == null) return catalog;
        var names = NamesFor(s.Provider);
        // The object of this name; the id picks among several (overloads), and is not trusted alone: it may be another's by
        // now (renamed away). A relation's name is its own, so there a stale id does not matter.
        var named = snap.Objects.Where(o => names.Equals(o.Schema, p.Object.Schema) && names.Equals(o.Name, p.Object.Name) && IsRefactorIndexable(o.Kind)).ToList();
        var self = p.Object.ObjectId is { } id ? named.FirstOrDefault(o => o.Id == id) ?? (Relation(p.Object.Kind) ? named.FirstOrDefault(o => Relation(o.Kind)) : null) : named.FirstOrDefault();
        static bool Relation(ObjectKind k) => k is ObjectKind.Table or ObjectKind.View;
        if (self == null) return catalog;
        var list = new List<Dependency>(catalog);
        var seen = catalog.Select(d => (d.Direction, d.Object.ObjectId)).ToHashSet();
        ObjectRef RefOf(SnapObject o) => new() { ProfileId = s.Profile.Id, Database = db, Schema = o.Schema, Name = o.Name, Kind = o.Kind, ObjectId = o.Id };
        void Add(DependencyDirection d, SnapObject o)
        {
            if (seen.Add((d, o.Id))) list.Add(new Dependency { Direction = d, Object = RefOf(o), Note = o.Note });
        }
        static RefKind? Kind(ObjectKind k) => k switch
        {
            ObjectKind.Table => RefKind.Table, ObjectKind.View => RefKind.View, ObjectKind.Proc => RefKind.Procedure, ObjectKind.Func or ObjectKind.Tvf => RefKind.Function,
            ObjectKind.Sequence => RefKind.Sequence, ObjectKind.Type => RefKind.Type, _ => null,
        };
        static bool Module(ObjectKind k) => k is ObjectKind.View or ObjectKind.Proc or ObjectKind.Func or ObjectKind.Tvf;
        RefContext Ctx() => Context(snap, DefaultSchema(s, s.Provider, db), names, db, ct);
        // Used by: the views and routines whose text reads it.
        if (Kind(self.Kind) is { } selfKind)
        {
            var target = new RefTarget(selfKind, self.Schema, self.Name);
            var defs = metadata.Store.DefinitionsContaining(s.Profile.Id, db, self.Name, d => RefText.ContainsWord(d, self.Name));
            foreach (var o in snap.Objects)
            {
                ct.ThrowIfCancellationRequested();
                if (o.Id == self.Id || !Module(o.Kind) || !defs.TryGetValue(o.Id, out var def) || def == null) continue;
                if (finder.Find(def, target, Ctx()).Hits.Any(h => !h.Definition)) Add(DependencyDirection.UsedBy, o);
            }
        }
        // Uses: what its own text reads.
        if (Module(self.Kind) && metadata.Store.Definition(s.Profile.Id, db, self.Id) is { } own)
        {
            foreach (var o in snap.Objects)
            {
                ct.ThrowIfCancellationRequested();
                if (o.Id == self.Id || Kind(o.Kind) is not { } kind || !RefText.ContainsWord(own, o.Name)) continue;
                if (finder.Find(own, new RefTarget(kind, o.Schema, o.Name), Ctx()).Hits.Any(h => !h.Definition)) Add(DependencyDirection.Uses, o);
            }
        }
        return list.ToArray();
    }

    // ---------------------------------------------------------------------------------------------- rename

    static string CheckedName(string name)
    {
        var n = name.Trim();
        if (n.Length == 0) throw QuerithmException.Invalid("Enter the new name.");
        if (n.Length > 128) throw QuerithmException.Invalid("Names are at most 128 characters.");
        if (n.Any(char.IsControl)) throw QuerithmException.Invalid("A name cannot contain control characters.");
        return n;
    }

    /// <summary>The major version from "SQL Server 16.00.4135" / "PostgreSQL 16.4".</summary>
    public static int Major(string? version) =>
        int.TryParse(new string((version ?? "").SkipWhile(c => !char.IsDigit(c)).TakeWhile(char.IsDigit).ToArray()), NumberStyles.Integer, CultureInfo.InvariantCulture, out var m) ? m : 0;

    static ModuleKind ModuleKindOf(ObjectKind k) => k switch
    {
        ObjectKind.View => ModuleKind.View, ObjectKind.Proc => ModuleKind.Procedure, ObjectKind.Trigger => ModuleKind.Trigger,
        ObjectKind.Package => ModuleKind.Package, ObjectKind.PackageBody => ModuleKind.PackageBody, _ => ModuleKind.Function,
    };

    /// <summary>Why the new name is taken (a sibling column, or an object the engine keeps in the same name space), or null.</summary>
    static string? Conflict(ScanResult r, RefactorTarget t, string oldName, string newName, Engine engine)
    {
        var rules = RulesFor(engine);
        if (r.Names.Equals(oldName, newName)) return null; // a change of case only
        var objects = r.Snapshot.Objects;
        if (t.Kind == RefactorKind.Column)
        {
            var owner = objects.FirstOrDefault(o => o.Kind is ObjectKind.Table or ObjectKind.View && r.Names.Equals(o.Schema, t.Schema) && r.Names.Equals(o.Name, t.Name));
            return owner?.Columns?.Any(c => r.Names.Equals(c.Name, newName)) == true ? $"{t.Schema}.{t.Name} already has a column named {newName}: pick another name." : null;
        }
        var self = objects.FirstOrDefault(o => r.Names.Equals(o.Schema, t.Schema) && r.Names.Equals(o.Name, t.Name) && KindOf(o.Kind) == t.Kind);
        static string Args(SnapObject? o) => string.Join(",", (o?.Params ?? []).Where(x => !x.Output).OrderBy(x => x.Ordinal).Select(x => x.Type.ToLowerInvariant()));
        bool Clashes(SnapObject o)
        {
            // Oracle: every schema object but triggers (and a package's body, which shares its specification's name).
            if (rules.OneNamespace) return o.Kind is not (ObjectKind.Trigger or ObjectKind.PackageBody);
            if (rules.RelationsShareNamespace)
            {
                // Tables, views, sequences and types share pg_class / pg_type; routines clash only on the same arguments.
                if (t.Kind is RefactorKind.Function or RefactorKind.Procedure)
                    return o.Kind is ObjectKind.Func or ObjectKind.Tvf or ObjectKind.Proc && Args(o) == Args(self);
                return o.Kind is ObjectKind.Table or ObjectKind.View or ObjectKind.Sequence or ObjectKind.Type;
            }
            // SQL Server: one name space per schema for objects (sys.objects); types live in sys.types.
            return (o.Kind == ObjectKind.Type) == (t.Kind == RefactorKind.Type);
        }
        var taken = objects.FirstOrDefault(o => o != self && r.Names.Equals(o.Schema, t.Schema) && r.Names.Equals(o.Name, newName) && Clashes(o));
        return taken == null ? null : $"{t.Schema}.{taken.Name} already exists ({taken.Kind.ToString().ToLowerInvariant()}): pick another name.";
    }

    /// <summary>
    /// DuckDB (slice 1b): the foreign keys of the snapshot that make the engine refuse the rename (a table one references,
    /// a column in one), and its indexes, as review lines: the script then stops and changes nothing.
    /// </summary>
    static void ForeignKeyBlocks(ScanResult r, RefactorTarget t, List<string> warnings)
    {
        var table = r.Snapshot.Objects.FirstOrDefault(o => o.Kind == ObjectKind.Table && r.Names.Equals(o.Schema, t.Schema) && r.Names.Equals(o.Name, t.Name));
        if (table == null) return;
        string Label(long id) => r.Snapshot.Objects.FirstOrDefault(o => o.Id == id) is { } o ? $"{o.Schema}.{o.Name}" : "another table";
        foreach (var fk in r.Snapshot.Fks)
        {
            if (t.Kind == RefactorKind.Table && fk.Referenced == table.Id && fk.Parent != table.Id)
                warnings.Add($"The foreign key {fk.Name} of {Label(fk.Parent)} references {t.Schema}.{t.Name}: DuckDB refuses to rename a table a foreign key references, so the script will stop.");
            if (t.Kind == RefactorKind.Column && ((fk.Parent == table.Id && fk.Columns.Any(c => r.Names.Equals(c.Parent, t.Column)))
                                                  || (fk.Referenced == table.Id && fk.Columns.Any(c => r.Names.Equals(c.Referenced, t.Column)))))
                warnings.Add($"{t.Column} is in the foreign key {fk.Name}: DuckDB refuses to rename a column of a foreign key, so the script will stop.");
        }
        // The snapshot lists CREATE INDEX indexes and PRIMARY KEY / UNIQUE constraints alike; only the first block the rename.
        if (table.Columns == null)
            warnings.Add($"DuckDB also refuses the rename while {t.Schema}.{t.Name} has an index (CREATE INDEX): drop it first and create it again after.");
        else if ((table.Indexes ?? []).Where(i => !i.IsPrimary && !i.Constraint).Select(i => i.Name).ToList() is { Count: > 0 } indexes)
            warnings.Add($"{t.Schema}.{t.Name} has {string.Join(", ", indexes)}: DuckDB refuses the rename while the table has an index made with CREATE INDEX, so drop {(indexes.Count == 1 ? "it" : "them")} first and create {(indexes.Count == 1 ? "it" : "them")} again after.");
    }

    /// <summary>
    /// CockroachDB (D6): the views and routines that read the target, which the server keeps by id and will not let it be
    /// renamed under (measured v26.2: 2BP01 for a table, view or column, 0A000 for a routine one calls). A reference the
    /// rename would change refuses it here with their names; one only possible is a review line (the server then refuses
    /// the script, which is one statement, and nothing changes).
    /// </summary>
    static void Blockers(ScanResult r, RefactorTarget t, Engine engine, Func<Found, bool> accepted, HashSet<long> serverUpdated, Func<SnapObject, bool> isSelf, List<string> warnings)
    {
        var blocking = new List<SnapObject>();
        var maybe = new List<SnapObject>();
        foreach (var g in r.Found.Where(f => f.Object != null && !f.Hit.Definition).GroupBy(f => f.Object!.Id))
        {
            var o = g.First().Object!;
            if (serverUpdated.Contains(o.Id) || isSelf(o) || !r.Finder.BlocksRename(r.Definitions[o.Id], o.Kind)) continue;
            if (g.Any(accepted)) blocking.Add(o);
            else maybe.Add(o);
        }
        static string List(IEnumerable<SnapObject> objs) => string.Join(", ", objs.OrderBy(o => o.Schema).ThenBy(o => o.Name).Select(o => $"{o.Schema}.{o.Name}"));
        var what = t.Column != null ? $"{t.Schema}.{t.Name}.{t.Column}" : $"{t.Schema}.{t.Name}";
        var name = ProfileRules.EngineName(engine);
        if (blocking.Count > 0)
            throw new QuerithmException("refactorBlocked",
                $"{name} refuses to rename {what} while {List(blocking)} {(blocking.Count == 1 ? "reads" : "read")} it: it keeps each view's and routine's references and does not change them. Drop {(blocking.Count == 1 ? "it" : "them")}, rename, and create {(blocking.Count == 1 ? "it" : "them")} again with the new name, or keep the name.");
        if (maybe.Count > 0)
            warnings.Add($"{List(maybe)} may read {what} (possible references only): if one does, {name} refuses the rename and nothing changes.");
    }

    /// <summary>Rewritten modules in drop order (dependents first) and create order (dependencies first), from the catalog's references.</summary>
    static (List<(SnapObject Obj, string After, bool SchemaBound)> Drop, List<(SnapObject Obj, string After, bool SchemaBound)> Create) Ordered(
        ScanResult r, List<(SnapObject Obj, string After, bool SchemaBound)> rewritten, SchemaModel model, List<string> warnings)
    {
        var pairs = new NamePairComparer(r.Names);
        var refs = model.Modules.GroupBy(m => (m.Schema, m.Name), pairs).ToDictionary(g => g.Key, g => g.First().References, pairs);
        // Keys sort by name for ties; the graph uses the old names, as the catalog does.
        string Key((SnapObject Obj, string After, bool SchemaBound) x) => $"{x.Obj.Schema}.{x.Obj.Name}\u0001{x.Obj.Id}";
        var byKey = rewritten.ToDictionary(Key);
        var nodes = rewritten.ToDictionary(Key, x => new ModelModule
        {
            Schema = x.Obj.Schema, Name = x.Obj.Name, Kind = ModuleKindOf(x.Obj.Kind), References = refs.GetValueOrDefault((x.Obj.Schema, x.Obj.Name)) ?? [],
        });
        var warned = new HashSet<string>();
        void Warn(string w) { if (warned.Add(w)) warnings.Add(w); }
        return (ModuleOrder.Drop(nodes, r.Names, Warn).Select(k => byKey[k]).ToList(), ModuleOrder.Create(nodes, r.Names, Warn).Select(k => byKey[k]).ToList());
    }

    /// <summary>
    /// Rewritten modules in create order from the references the finder sees in their own text (D4 S11, Oracle): CREATE OR
    /// REPLACE compiles against what exists, and a unit calling one still invalid fails (PLS-00905), so what is called
    /// goes first. A package body comes after its specification.
    /// </summary>
    static List<(SnapObject Obj, string After, bool SchemaBound)> OrderedByText(ScanResult r, List<(SnapObject Obj, string After, bool SchemaBound)> rewritten,
        Func<string, RefContext> context, List<string> warnings)
    {
        string Key((SnapObject Obj, string After, bool SchemaBound) x) => $"{x.Obj.Schema}.{x.Obj.Name}\u0001{x.Obj.Id}";
        static RefKind? KindOfModule(ObjectKind k) => k switch
        {
            ObjectKind.View => RefKind.View, ObjectKind.Proc => RefKind.Procedure, ObjectKind.Func or ObjectKind.Tvf => RefKind.Function, _ => null,
        };
        var byKey = rewritten.ToDictionary(Key);
        var nodes = new Dictionary<string, ModelModule>();
        foreach (var x in rewritten)
        {
            var before = r.Definitions[x.Obj.Id];
            var refs = new List<ModelRef>();
            foreach (var y in rewritten)
            {
                if (y.Obj.Id == x.Obj.Id) continue;
                if (x.Obj.Kind == ObjectKind.PackageBody && y.Obj.Kind == ObjectKind.Package && r.Names.Equals(x.Obj.Schema, y.Obj.Schema) && r.Names.Equals(x.Obj.Name, y.Obj.Name))
                {
                    refs.Add(new ModelRef(y.Obj.Schema, y.Obj.Name));
                    continue;
                }
                if (KindOfModule(y.Obj.Kind) is not { } kind || !RefText.ContainsWord(before, y.Obj.Name)) continue;
                if (r.Finder.Find(before, new RefTarget(kind, y.Obj.Schema, y.Obj.Name), context(x.Obj.Schema)).Hits.Any(h => !h.Definition))
                    refs.Add(new ModelRef(y.Obj.Schema, y.Obj.Name));
            }
            // A specification and its body share a name: the body's node is told apart so neither waits on itself.
            nodes[Key(x)] = new ModelModule
            {
                Schema = x.Obj.Schema, Name = x.Obj.Kind == ObjectKind.PackageBody ? x.Obj.Name + "\u0001body" : x.Obj.Name, Kind = ModuleKindOf(x.Obj.Kind), References = refs.ToArray(),
            };
        }
        var warned = new HashSet<string>();
        return ModuleOrder.Create(nodes, r.Names, w => { if (warned.Add(w)) warnings.Add(w); }).Select(k => byKey[k]).ToList();
    }

    /// <summary>
    /// <paramref name="text"/> with every hit renamed to <paramref name="newName"/> (written the way the hit was). With
    /// <paramref name="keepOutputNames"/> (a column rename in a view the script creates again), a hit that is a whole
    /// select-list item with no alias becomes <c>new AS old</c>, the old name as it was written: its quoting and case read
    /// back to the same column name, so the view's output column keeps it (review of completion Phase 2 slice 1b).
    /// Not where the view's own set operation has an ORDER BY hit: that ORDER BY names output columns, and which of them
    /// keep their names depends on every branch (a <c>*</c>, a derived first branch), so such a view is renamed throughout
    /// as before, consistent, and the preview asks the user to check it (review of 2026-12-07, round 3).
    /// </summary>
    internal static string Rewrite(IReferenceFinder finder, string text, IEnumerable<RefHit> hits, string newName, bool keepOutputNames, out int kept)
    {
        var result = Rewrite(finder, text, hits, newName, keepOutputNames, out var keptAt, out _);
        kept = keptAt.Count;
        return result;
    }

    /// <summary>
    /// <see cref="Rewrite(IReferenceFinder, string, IEnumerable{RefHit}, string, bool, out int)"/>, giving the hits written
    /// <c>new AS old</c> and the text's select-list facts (null when not asked or the finder cannot tell). A set operation's
    /// ORDER BY hit whose name the first branch already gives an output column with AS (MySQL stores every item so) names
    /// that output column, which keeps its name: it is left as written (OPEN-ITEMS 2026-12-07: <c>order by amount</c> named
    /// no output column).
    /// </summary>
    internal static string Rewrite(IReferenceFinder finder, string text, IEnumerable<RefHit> hits, string newName, bool keepOutputNames,
        out IReadOnlySet<int> kept, out SelectListFacts? facts)
    {
        var result = text;
        var keptAt = new HashSet<int>();
        kept = keptAt;
        facts = null;
        var ordered = hits.OrderByDescending(h => h.Offset).ToList();
        // Each question reads the text once for all its hits (a T-SQL view is parsed once per question, not once per hit).
        var offsets = keepOutputNames ? ordered.Select(h => h.Offset).ToHashSet() : null;
        IReadOnlySet<int>? bare = null;
        if (offsets != null)
        {
            facts = finder.SelectList(text, offsets);
            var orderItems = finder.SetOperationOrderItems(text, offsets);
            if (orderItems.Count > 0 && facts != null && orderItems.All(facts.OrderByAlias.Contains))
            {
                var named = orderItems;
                ordered.RemoveAll(h => named.Contains(h.Offset));
                offsets.ExceptWith(named);
                orderItems = new HashSet<int>();
            }
            if (orderItems.Count == 0) bare = finder.UnaliasedSelectItems(text, offsets);
        }
        foreach (var h in ordered)
        {
            // Never rewrite what the finder marks as text, not a name (a defence beside the preview's refusal).
            if (h.NotRenamed) throw QuerithmException.Invalid(h.Reason ?? "This reference is not rewritten by a rename: change it by hand.");
            var original = text.Substring(h.Offset, h.Length);
            var renamed = RenameHit(finder, original, newName);
            if (bare?.Contains(h.Offset) == true)
            {
                renamed += " AS " + original;
                keptAt.Add(h.Offset);
            }
            result = result[..h.Offset] + renamed + result[(h.Offset + h.Length)..];
        }
        return result;
    }

    /// <summary>A hit written with the new name; a name the hit's place cannot hold (ClickHouse: a dot in a dictGet string) is refused with the reason.</summary>
    static string RenameHit(IReferenceFinder finder, string original, string newName)
    {
        try { return finder.Rename(original, newName); }
        catch (ArgumentException ex) { throw QuerithmException.Invalid(ex.Message); }
    }

    /// <summary>The note a provider gives a materialized view dependent (ClickHouse's <c>ClickHouseMetadata.MaterializedViewNote</c>).</summary>
    const string MaterializedViewNote = "materialized view";
    /// <summary>The notes of tables whose engine names one other table (<c>ClickHouseMetadata.DistributedNote</c>, <c>BufferNote</c>).</summary>
    const string DistributedNote = "external table (Distributed)", BufferNote = "buffer table";

    /// <summary>
    /// ClickHouse (D5): the views and dictionaries that use the renamed table (see <see cref="RenameRules.MaterializedViewDependents"/>):
    /// materialized, live and window views in another database, materialized views the snapshot does not hold yet, and
    /// dictionaries that load the table or read the column refuse the rename with what to do; plain views elsewhere get review
    /// lines, as do the ones of this database a column rename finds no hit in.
    /// </summary>
    async Task<List<string>> MaterializedViewDependentsAsync(ScanResult r, RefactorTarget t, string newName, CancellationToken ct)
    {
        var list = new List<string>();
        if (t.Kind is not (RefactorKind.Table or RefactorKind.View or RefactorKind.Column)) return list;
        var target = new ObjectRef { ProfileId = r.Session.Profile.Id, Database = r.Database, Schema = t.Schema, Name = t.Name, Kind = ObjectKind.Table };
        Dependency[] deps;
        try { deps = await objects.OnConnectionAsync(r.Session.Id, r.Database, c => r.Session.Provider.Metadata.GetDependenciesAsync(c, target, ct), ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException and not QuerithmException)
        {
            // Without the list a view elsewhere could stop receiving rows unseen: no script (review round 3).
            throw new QuerithmException("refactorUnsupported", $"The views that read {t.Schema}.{t.Name} could not be read from the server's catalog, so the rename cannot be checked: {Logging.LogScrubber.Scrub(ex.Message)}");
        }
        // The provider notes what each dependent is (review round 2: views and dictionaries found from their definitions are
        // listed beside the catalog's materialized views, and only a materialized view stops receiving rows without an error).
        var users = deps.Where(x => x.Direction == DependencyDirection.UsedBy).ToList();
        var readers = users.Where(x => x.Note == MaterializedViewNote).Select(x => x.Object).ToList();
        // Fed by inserts into the source (materialized, live and window views): one in another database keeps the old name
        // and stops receiving rows without an error, so the rename is refused (review round 3).
        var elsewhere = users.Where(x => x.Note is MaterializedViewNote or "live view" or "window view" && !r.Names.Equals(x.Object.Schema, t.Schema))
            .Select(x => $"{x.Object.Schema}.{x.Object.Name}").Distinct().ToList();
        // Reads it (a materialized, live or window view fed by its inserts) or writes into it (TO): either way the view keeps
        // the old name, and the way to fix it depends on which (verification review: not always MODIFY QUERY).
        if (elsewhere.Count > 0)
        {
            var one = elsewhere.Count == 1;
            throw new QuerithmException("refactorUnsupported",
                $"{string.Join(", ", elsewhere)} in another database {(one ? "uses" : "use")} {t.Schema}.{t.Name}, and the script changes only the definitions of {r.Database}: a materialized, live or window view keeps the old name, so it stops receiving rows without an error, or the inserts it writes fail. Rename by hand: after the rename, change {(one ? "its" : "their")} query (ALTER TABLE … MODIFY QUERY) where {(one ? "it reads" : "one reads")} the table, or create it again where {(one ? "it writes" : "one writes")} into it (TO) or is a live or window view.");
        }
        // Verification review / lead review 2: a materialized view the server lists in this database that the snapshot does not
        // hold (most likely created after the last refresh) cannot be rewritten either.
        var unseen = users.Where(x => x.Note == MaterializedViewNote && r.Names.Equals(x.Object.Schema, t.Schema)
                && !r.Snapshot.Objects.Any(o => r.Names.Equals(o.Schema, x.Object.Schema) && r.Names.Equals(o.Name, x.Object.Name)))
            .Select(x => $"{x.Object.Schema}.{x.Object.Name}").Distinct().ToList();
        if (unseen.Count > 0)
        {
            var one = unseen.Count == 1;
            throw new QuerithmException("refactorUnsupported",
                $"The server lists {string.Join(", ", unseen)} as {(one ? "a materialized view that uses" : "materialized views that use")} {t.Schema}.{t.Name}, but Querithm's copy of {r.Database}'s objects does not hold {(one ? "it" : "them")} yet (created since the last refresh, or not visible to this user), so the script could not change {(one ? "it" : "them")}. Refresh the database in the explorer and preview the rename again.");
        }
        // A Buffer table keeps inserted rows in memory and writes them later, under the names it was created with. The server's
        // documentation: with the table gone the rows are dropped (an error in its log only), and a column that only one of the
        // two has is left out. Nobody who inserts sees either, so it is refused as a materialized view elsewhere is.
        // One the snapshot shows without the renamed column never writes it. (Another database's columns are not known here.)
        bool Concerned(ObjectRef o) => t.Kind != RefactorKind.Column
            || r.Snapshot.Objects.FirstOrDefault(s => s.Kind == ObjectKind.Table && r.Names.Equals(s.Schema, o.Schema) && r.Names.Equals(s.Name, o.Name)) is not { Columns: { Length: > 0 } own }
            || own.Any(c => r.Names.Equals(c.Name, t.Column));
        var buffers = users.Where(x => x.Note == BufferNote && Concerned(x.Object)).Select(x => $"{x.Object.Schema}.{x.Object.Name}").Distinct().ToList();
        if (buffers.Count > 0)
        {
            var one = buffers.Count == 1;
            throw new QuerithmException("refactorUnsupported",
                $"{(one ? "The Buffer table" : "The Buffer tables")} {string.Join(", ", buffers)} {(one ? "writes the rows it holds" : "write the rows they hold")} into {t.Schema}.{t.Name} later and {(one ? "keeps" : "keep")} the old name: after the rename {(t.Kind == RefactorKind.Column ? $"{t.Column} would be left out of those rows" : "those rows would be lost")}, without an error for whoever inserts them. Rename by hand: write out what {(one ? "it holds (OPTIMIZE TABLE on it), drop it, rename, and create it again" : "they hold (OPTIMIZE TABLE on each), drop them, rename, and create them again")} for the new name.");
        }
        // Lead review 2: dictionaries are checked, not only mentioned. A table (or view) a dictionary loads from cannot be
        // renamed (ClickHouse refuses, HAVE_DEPENDENT_OBJECTS); a column a dictionary reads fails its next load, and a dictionary
        // attribute cannot be renamed in place, so both are refused with what to do instead.
        var dictionaries = users.Where(x => x.Note == "dictionary").Select(x => x.Object).ToList();
        if (dictionaries.Count > 0 && t.Kind is RefactorKind.Table or RefactorKind.View)
        {
            var one = dictionaries.Count == 1;
            throw new QuerithmException("refactorUnsupported",
                $"{(one ? "The dictionary" : "The dictionaries")} {string.Join(", ", dictionaries.Select(o => $"{o.Schema}.{o.Name}"))} {(one ? "loads" : "load")} from {t.Schema}.{t.Name}, and {ProfileRules.EngineName(r.Session.Provider.Engine)} refuses to rename a table a dictionary loads from. Point {(one ? "it" : "them")} at the new name first (CREATE OR REPLACE DICTIONARY with SOURCE … TABLE the new name), or drop {(one ? "it" : "them")}, then rename.");
        }
        if (dictionaries.Count > 0 && t.Kind == RefactorKind.Column)
        {
            var reads = new List<string>();
            var rt = new RefTarget(RefKind.Column, t.Schema, t.Name, t.Column);
            foreach (var o in dictionaries)
            {
                string? def;
                try { def = await objects.OnConnectionAsync(r.Session.Id, r.Database, c => r.Session.Provider.Metadata.GetDefinitionAsync(c, o, ct), ct).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OperationCanceledException and not QuerithmException)
                {
                    throw new QuerithmException("refactorUnsupported", $"The definition of the dictionary {o.Schema}.{o.Name}, which loads from {t.Schema}.{t.Name}, could not be read, so the rename cannot be checked: {Logging.LogScrubber.Scrub(ex.Message)}");
                }
                // A definition this user cannot read is taken as one that reads it: refused, never waved on. The finder reads the
                // attributes and a SOURCE(… QUERY '…') string on tokens (review: no raw word match here).
                if (def == null || r.Finder.Find(def, rt, Context(r.Snapshot, o.Schema, r.Names, r.Database)).Hits.Count > 0)
                    reads.Add($"{o.Schema}.{o.Name}");
            }
            if (reads.Count > 0)
            {
                var one = reads.Count == 1;
                throw new QuerithmException("refactorUnsupported",
                    $"{(one ? "The dictionary" : "The dictionaries")} {string.Join(", ", reads)} {(one ? "loads" : "load")} {t.Column} from {t.Schema}.{t.Name}: after the rename {(one ? "its" : "their")} next load fails, and {ProfileRules.EngineName(r.Session.Provider.Engine)} cannot rename a dictionary attribute in place. Rename by hand: rename the column, then create {(one ? "the dictionary" : "each dictionary")} again (CREATE OR REPLACE DICTIONARY) with a source query that reads the new name AS the attribute's name.");
            }
        }
        foreach (var d in users.Where(x => x.Note is null && !r.Names.Equals(x.Object.Schema, t.Schema)))
            list.Add($"The view {d.Object.Schema}.{d.Object.Name} in another database reads {t.Schema}.{t.Name}: the script does not change it (it fails with an unknown {(t.Kind == RefactorKind.Column ? "column" : "table")} until created again), so change it.");
        // What the definitions cannot show (review rounds 2–3): a view this user cannot see, or one whose text names the table
        // in a way the token reader does not follow (a table function, a string).
        list.Add($"Views in other databases are found from their definitions; one this user cannot see, or one that names {t.Schema}.{t.Name} in a way the reader does not follow, keeps the old name, so check them.");
        foreach (var d in users.Where(x => x.Note == DistributedNote && Concerned(x.Object)))
            list.Add(t.Kind == RefactorKind.Column
                ? $"The Distributed table {d.Object.Schema}.{d.Object.Name} reads {t.Schema}.{t.Name} through columns of its own, which the script does not rename: queries that read {t.Column} there fail until it is renamed too, so change it."
                : $"The Distributed table {d.Object.Schema}.{d.Object.Name} sends its queries and inserts to {t.Schema}.{t.Name}, and the script does not change it: they fail until it is created again with the new name, so change it.");
        // A Merge table finds its tables by a pattern over their names (ClickHouseMetadata notes it).
        var engines = r.Snapshot.Objects.Where(o => o.Kind == ObjectKind.Table && o.Note == "external table (Merge)"
            && !(r.Names.Equals(o.Schema, t.Schema) && r.Names.Equals(o.Name, t.Name))).ToList();
        if (engines.Count > 0)
            list.Add($"{string.Join(", ", engines.Take(5).Select(o => $"{o.Schema}.{o.Name}"))}{(engines.Count > 5 ? $" and {engines.Count - 5} more" : "")}: a Merge table reads every table whose name fits its pattern, which is not checked, so check {(engines.Count == 1 ? "it" : "them")}.");
        if (t.Kind != RefactorKind.Column) return list;
        var named = r.Found.Where(f => f.Object != null).Select(f => (f.Object!.Schema, f.Object.Name)).ToHashSet(new NamePairComparer(r.Names));
        foreach (var o in readers.Where(o => r.Names.Equals(o.Schema, t.Schema) && !named.Contains((o.Schema, o.Name))))
            list.Add($"The materialized view {o.Schema}.{o.Name} reads {t.Schema}.{t.Name} but does not name {t.Column}: if it selects *, it writes {newName} instead of {t.Column} after the rename (a column {t.Column} it writes to is then left empty), so check it.");
        foreach (var d in users.Where(x => x.Note is null or "live view" or "window view" && r.Names.Equals(x.Object.Schema, t.Schema) && !named.Contains((x.Object.Schema, x.Object.Name))))
            list.Add($"The {d.Note ?? "view"} {d.Object.Schema}.{d.Object.Name} reads {t.Schema}.{t.Name} but does not name {t.Column}: if it selects *, its column {t.Column} is named {newName} after the rename, so check what reads it.");
        return list;
    }

    public async Task<RenamePreviewResult> PreviewRenameAsync(RenameParams p, CancellationToken ct)
    {
        var typed = CheckedName(p.NewName);
        var r = await ScanAsync(p.SessionId, p.Database, p.Target, p.Tabs, ct, forRename: true).ConfigureAwait(false);
        // The catalog's spelling of what was typed (Oracle folds an unquoted name to upper case).
        var newName = r.Finder.CatalogName(typed);
        if (newName.Length == 0) throw QuerithmException.Invalid("Enter the new name.");
        try { r.Finder.Rename(newName, newName); }
        catch (ArgumentException ex) { throw QuerithmException.Invalid(ex.Message); } // a name the engine cannot hold at all
        var t = r.Target;
        var oldName = t.Column ?? t.Name;
        if (r.Names.Equals(oldName, newName) && oldName == newName) throw QuerithmException.Invalid("The new name is the same as the old one.");
        var engine = r.Session.Provider.Engine;
        var rules = RulesFor(engine);
        if (rules.TableColumnsOnly && t.Kind == RefactorKind.Column
            && r.Snapshot.Objects.Any(o => o.Kind == ObjectKind.View && r.Names.Equals(o.Schema, t.Schema) && r.Names.Equals(o.Name, t.Name)))
            throw new QuerithmException("refactorUnsupported", ViewColumnRefusal(engine));
        if (rules.DictionariesUnchecked && t.Kind == RefactorKind.Column
            && r.Snapshot.Objects.Any(o => o.Note == "dictionary" && r.Names.Equals(o.Schema, t.Schema) && r.Names.Equals(o.Name, t.Name)))
            throw new QuerithmException("refactorUnsupported", $"{ProfileRules.EngineName(engine)} cannot rename an attribute of a dictionary: create the dictionary again with the new name (Script as → Create).");
        if (rules.KeyColumnsBlockRename && t.Kind == RefactorKind.Column
            && r.Snapshot.Objects.FirstOrDefault(o => o.Kind == ObjectKind.Table && r.Names.Equals(o.Schema, t.Schema) && r.Names.Equals(o.Name, t.Name)) is { } keyed
            && (keyed.Indexes ?? []).FirstOrDefault(i => i.NotAKey && i.Name is "PRIMARY KEY" or "ORDER BY" or "PARTITION BY" && i.Columns.Contains(t.Column, r.Names)) is { } key)
            throw new QuerithmException("refactorUnsupported",
                $"{t.Column} is in the {key.Name switch { "ORDER BY" => "sorting", "PARTITION BY" => "partition", _ => "primary" }} key of {t.Schema}.{t.Name}: {ProfileRules.EngineName(engine)} cannot rename a column of a table's sorting, primary or partition key.");
        if (!rules.CaseOnlyRename && t.Kind == RefactorKind.Table && r.Names.Equals(oldName, newName))
            throw new QuerithmException("refactorConflict", $"{ProfileRules.EngineName(engine)} compares names without case, so it refuses a new name that differs only in case: rename to another name and back.");
        if (Conflict(r, t, oldName, newName, engine) is { } clash) throw new QuerithmException("refactorConflict", clash);
        var d = r.Session.Provider.RenameScripts ?? throw new QuerithmException("refactorUnsupported", $"Rename scripts are not available for {engine} yet.");
        var dependentWarnings = rules.MaterializedViewDependents ? await MaterializedViewDependentsAsync(r, t, newName, ct).ConfigureAwait(false) : [];
        var include = new HashSet<string>(p.Include ?? [], StringComparer.Ordinal);
        var exclude = new HashSet<string>(p.Exclude ?? [], StringComparer.Ordinal);
        var warnings = new List<string>();
        bool Accepted(Found f) => f.Hit.Confidence == RefConfidence.Exact ? !exclude.Contains(HitId(f)) : include.Contains(HitId(f));
        var accepted = r.Found.Where(Accepted).ToList();
        // A hit the finder lists but never rewrites (a dictionary's source query): ticking it refuses the rename with why.
        if (accepted.FirstOrDefault(f => f.Hit.NotRenamed) is { } notRenamed)
            throw QuerithmException.Invalid(notRenamed.Hit.Reason ?? "This reference is not rewritten by a rename: change it by hand.");
        // A routine the script leaves out (a DuckDB macro whose defaults could not be read): shown with its rewritten text, its hits not tickable, so its
        // possible hits are not counted as left for the user to tick (review of 2026-12-07).
        var serverUpdated = r.ServerUpdated.Select(o => o.Id).ToHashSet();
        bool LeftOut(SnapObject? o) => o != null && o.Kind is ObjectKind.Func or ObjectKind.Tvf or ObjectKind.Proc && !serverUpdated.Contains(o.Id)
            && r.Definitions.TryGetValue(o.Id, out var text) && !d.IsWhole(text);
        var possibleLeft = r.Found.Count(f => f.Hit.Confidence == RefConfidence.Possible && !f.Hit.NotRenamed && !include.Contains(HitId(f)) && !LeftOut(f.Object));
        if (possibleLeft > 0) warnings.Add($"{possibleLeft} possible reference(s) are left as they are: check them and tick the ones to rename.");
        if (!r.Unchecked.IsEmpty) warnings.Add($"{r.Unchecked.Count} object(s) cannot be checked (dynamic SQL or encrypted): review them by hand.");

        // A view created again from its rewritten text names a bare `col` item by the new name; `new AS old` keeps its
        // output column, so whatever reads `col` from the view keeps working (review of slice 1b). Named only where such an
        // item names the output (the first branch of its own list) and no column list names it (OPEN-ITEMS 2026-12-07).
        var aliased = new HashSet<long>();
        // Views with a select-list item that got no alias (a derived table's, a CTE's, under a `*`), or whose finder cannot
        // tell: such an item may still change an output column's name, so the review line below asks the user to check them.
        // A WHERE, JOIN or GROUP BY hit changes none (OPEN-ITEMS 2026-12-07: the line showed for nearly every view).
        var partly = new HashSet<long>();
        string Apply(string text, List<Found> hits, bool keepOutputNames)
        {
            var result = Rewrite(r.Finder, text, hits.Select(h => h.Hit), newName, keepOutputNames, out var kept, out var facts);
            if (keepOutputNames && hits.Count > 0 && hits[0].Object is { } owner)
            {
                if (facts == null)
                {
                    if (kept.Count > 0) aliased.Add(owner.Id);
                    if (kept.Count < hits.Count) partly.Add(owner.Id);
                }
                else
                {
                    if (!facts.ColumnList && kept.Any(facts.Naming.Contains)) aliased.Add(owner.Id);
                    if (facts.Items.Any(at => !kept.Contains(at))) partly.Add(owner.Id);
                }
            }
            return result;
        }

        // A view, and a DuckDB table macro, which is one with parameters: whatever reads it names its output columns.
        bool HasOutput(SnapObject o) => o.Kind == ObjectKind.View || (rules.RoutinesReadAgain && o.Kind == ObjectKind.Tvf);
        var isSelf = (SnapObject o) => t.Kind != RefactorKind.Column && r.Names.Equals(o.Schema, t.Schema) && r.Names.Equals(o.Name, t.Name);
        if (rules.DependentsBlockRename) Blockers(r, t, engine, Accepted, serverUpdated, isSelf, warnings);
        var previews = new List<RenameObjectPreview>();
        var rewritten = new List<(SnapObject Obj, string After, bool SchemaBound)>();
        var leftAlone = new List<(SnapObject Obj, string After, bool SchemaBound)>();
        var maybeLeftAlone = new List<SnapObject>();
        foreach (var g in r.Found.Where(f => f.Object != null).GroupBy(f => f.Object!.Id))
        {
            var o = g.First().Object!;
            // A dependent the engine cannot carry through a rename (ClickHouse: a materialized view writing into the renamed
            // table, a live view): refused with the reason before any script; find usages still lists it.
            if (r.Finder.RenameRefusal(r.Definitions[o.Id], $"{o.Schema}.{o.Name}", new RefTarget(Map(t.Kind), t.Schema, t.Name, t.Column), g.Select(f => f.Hit).ToList()) is { } refusal)
                throw new QuerithmException("refactorUnsupported", refusal);
            // A left-out routine has no checkboxes: its exact hits are applied to the text shown, whatever include / exclude say.
            var mine = LeftOut(o) ? g.Where(f => f.Hit.Confidence == RefConfidence.Exact).ToList() : g.Where(Accepted).ToList();
            // PostgreSQL renames a routine or view by ALTER … RENAME; its own header needs no rewrite.
            if (rules.ServerRenamesOwnHeader && isSelf(o)) mine.RemoveAll(f => f.Hit.Definition);
            var before = r.Definitions[o.Id];
            var byServer = serverUpdated.Contains(o.Id);
            var after = Apply(before, mine, keepOutputNames: t.Kind == RefactorKind.Column && HasOutput(o) && !byServer);
            // By kind, not by the ticks: a macro with only possible hits is left out too, and ticking one must not hide the box.
            var notInScript = LeftOut(o);
            previews.Add(new RenameObjectPreview
            {
                Key = $"o:{o.Id}", Object = Ref(r, o), Before = before, After = after, Hits = g.Select(f => Hit(r, f)).ToArray(), ServerUpdated = byServer,
                NotInScript = notInScript,
            });
            if (notInScript)
            {
                // Accepted hits: it reads the old name (and a recreated view calling it is refused below). Only possible ones:
                // it may, and nothing can be ticked, so a review line names it.
                if (mine.Count > 0) leftAlone.Add((o, after, false));
                else maybeLeftAlone.Add(o);
            }
            else if (mine.Count > 0 && !byServer) rewritten.Add((o, after, rules.SchemaBinding && d.NormalizeBody(before).Split(' ').Contains("SCHEMABINDING")));
            if (rules.SchemaBinding && mine.Count < g.Count(f => f.Hit.Confidence == RefConfidence.Exact) && d.NormalizeBody(before).Split(' ').Contains("SCHEMABINDING"))
                warnings.Add($"{o.Schema}.{o.Name} is schema-bound and still references the old name: the rename will fail until it is changed too.");
        }

        // DuckDB binds a view when it is created, macros it calls included: a recreated view (or macro) that calls a
        // left-out macro (its parameter defaults could not be read) would fail. Review of slice 1b, rounds 2–3: refuse with the
        // reason before any script.
        foreach (var m in leftAlone)
        {
            var caller = rewritten.FirstOrDefault(x => RefText.ContainsWord(r.Definitions[x.Obj.Id], m.Obj.Name)
                && r.Finder.Find(r.Definitions[x.Obj.Id], new RefTarget(RefKind.Function, m.Obj.Schema, m.Obj.Name), Context(r.Snapshot, x.Obj.Schema, r.Names, r.Database)).Hits.Any(h => !h.Definition));
            if (caller.Obj != null)
                throw new QuerithmException("refactorUnsupported",
                    $"{caller.Obj.Schema}.{caller.Obj.Name} calls the macro {m.Obj.Schema}.{m.Obj.Name}, which reads the old name: DuckDB checks the macro when the view is created again, and DuckDB did not say whether the macro's parameters have defaults, so creating it again could lose them. Rename by hand: create the macro again for the new name, then the rest.");
        }

        // The script: blockers out, the rename, blockers back with the new name, then every rewritten module.
        var steps = new List<MigrationStep>();
        void Step(MigrationPhase phase, string? sql, string comment) { if (!string.IsNullOrWhiteSpace(sql)) steps.Add(new MigrationStep(phase, sql, comment)); }
        var major = Major(r.Snapshot.ServerVersion);
        var table = new ModelTable { Schema = t.Schema, Name = t.Name, Columns = [] };
        // SQL Server: the catalog model gives what blocks a column rename and the references between schema-bound
        // modules (dropped dependents first, recreated dependencies first). PostgreSQL follows renames itself.
        var ordered = rules.SchemaBinding && rewritten.Count > 1 && rewritten.Any(x => x.SchemaBound);
        // The catalog model and the DDL around a column rename come from schema compare (SQL Server only, ColumnRenameNeedsModel).
        var sc = rules.ColumnRenameNeedsModel ? r.Session.Provider.SchemaCompare : null;
        var model = sc != null && (t.Kind == RefactorKind.Column || ordered)
            ? await objects.OnConnectionAsync(r.Session.Id, r.Database, (c, dct) => sc.ReadModelAsync(c, dct), ct).ConfigureAwait(false)
            : null;
        var (dropOrder, createOrder) = ordered ? Ordered(r, rewritten, model!, warnings) : (rewritten, rewritten);
        if ((rules.RenameRecreates || rules.CreateOrderFromText) && rewritten.Count > 1)
            createOrder = OrderedByText(r, rewritten, schema => Context(r.Snapshot, schema, r.Names, r.Database), warnings);
        if (rules.ForeignKeysBlockRename && t.Kind is RefactorKind.Table or RefactorKind.Column) ForeignKeyBlocks(r, t, warnings);
        warnings.AddRange(dependentWarnings);
        foreach (var (o, _, sb) in dropOrder.Where(x => x.SchemaBound))
            Step(MigrationPhase.DropModules, d.DropModule(new ModelModule { Schema = o.Schema, Name = o.Name, Kind = ModuleKindOf(o.Kind) }), $"drop schema-bound {o.Schema}.{o.Name} (recreated below)");
        if (t.Kind == RefactorKind.Column)
        {
            if (model != null && sc != null)
            {
                // SQL Server refuses to rename a column that computed columns, checks or filtered indexes use.
                var mt = model.Tables.FirstOrDefault(x => r.Names.Equals(x.Schema, t.Schema) && r.Names.Equals(x.Name, t.Name));
                if (mt != null)
                {
                    table = mt;
                    string Ren(string e) => sc.RenameIdentifier(e, t.Column!, newName);
                    bool Uses(string e) => Ren(e) != e;
                    var computed = mt.Columns.Where(c => c.Computed != null && Uses(c.Computed)).ToList();
                    var computedNames = computed.Select(c => c.Name).ToHashSet(r.Names);
                    var checks = mt.Checks.Where(c => Uses(c.Expression)).ToList();
                    var indexes = mt.Indexes.Where(i => (i.Filter != null && Uses(i.Filter)) || i.Columns.Concat(i.Include ?? []).Any(computedNames.Contains)).ToList();
                    foreach (var i in indexes) Step(MigrationPhase.Tables, sc.DropIndex(mt, i), $"drop index {i.Name} (it uses {t.Column})");
                    foreach (var c in checks) Step(MigrationPhase.Tables, sc.DropConstraint(mt, c.Name), $"drop check {c.Name} (it uses {t.Column})");
                    foreach (var c in computed) Step(MigrationPhase.Tables, sc.DropColumn(mt, c), $"drop computed column {c.Name} (it uses {t.Column})");
                    Step(MigrationPhase.Tables, d.RenameColumn(mt, t.Column!, newName), $"rename column {t.Schema}.{t.Name}.{t.Column} to {newName}");
                    foreach (var c in computed) Step(MigrationPhase.Tables, sc.AddColumn(mt, c with { Computed = Ren(c.Computed!) }), $"re-add computed column {c.Name}");
                    foreach (var c in checks) Step(MigrationPhase.Keys, sc.AddCheck(mt, c with { Expression = Ren(c.Expression) }), $"re-add check {c.Name}");
                    foreach (var i in indexes)
                        Step(MigrationPhase.Keys, sc.CreateIndex(mt, i with
                        {
                            Filter = i.Filter == null ? null : Ren(i.Filter),
                            Columns = i.Columns.Select(c => r.Names.Equals(c, t.Column) ? newName : c).ToArray(),
                            Include = i.Include?.Select(c => r.Names.Equals(c, t.Column) ? newName : c).ToArray(),
                        }), $"re-create index {i.Name}");
                    if (computed.Count > 0) warnings.Add($"Computed column(s) {string.Join(", ", computed.Select(c => c.Name))} are dropped and re-added at the end of the table.");
                }
                else Step(MigrationPhase.Tables, d.RenameColumn(table, t.Column!, newName), $"rename column {t.Schema}.{t.Name}.{t.Column} to {newName}");
            }
            else Step(MigrationPhase.Tables, d.RenameColumn(table, t.Column!, newName), $"rename column {t.Schema}.{t.Name}.{t.Column} to {newName}");
        }
        else
        {
            if (rules.RoutineOverloads && t.Kind is RefactorKind.Function or RefactorKind.Procedure &&
                r.Snapshot.Objects.Count(o => o.Kind is ObjectKind.Func or ObjectKind.Tvf or ObjectKind.Proc && r.Names.Equals(o.Schema, t.Schema) && r.Names.Equals(o.Name, t.Name)) > 1)
                throw new QuerithmException("refactorOverloaded", $"{t.Schema}.{t.Name} is overloaded: rename the overload you mean with ALTER FUNCTION … RENAME by hand.");
            if (rules.RenameRecreates && t.Kind is RefactorKind.View or RefactorKind.Function or RefactorKind.Procedure)
            {
                // No RENAME for it (Oracle): its rewritten definition, created under the new name first, then the old one dropped.
                var self = rewritten.FindIndex(x => isSelf(x.Obj));
                if (self < 0)
                    throw new QuerithmException("refactorTarget",
                        $"The definition of {t.Schema}.{t.Name} is not available (wrapped, or not readable by this login), so it cannot be created under the new name.");
                var first = rewritten[self];
                createOrder = [first, .. createOrder.Where(x => !isSelf(x.Obj))];
                warnings.Add($"{t.Schema}.{t.Name} is created as {t.Schema}.{newName} and the old one dropped: grants on it are not carried over, grant them again on the new name.");
            }
            else
            {
                // An engine that cannot rename this kind says why (SQLite views, MySQL routines, DuckDB macros).
                string sql;
                // The object's note (CockroachDB: a materialized view takes ALTER MATERIALIZED VIEW).
                var note = r.Snapshot.Objects.FirstOrDefault(o => isSelf(o) && KindOf(o.Kind) == t.Kind)?.Note;
                try { sql = d.RenameObject(Map(t.Kind), t.Schema, t.Name, newName, note); }
                catch (NotSupportedException ex) { throw new QuerithmException("refactorUnsupported", ex.Message); }
                Step(MigrationPhase.Tables, sql, $"rename {t.Kind.ToString().ToLowerInvariant()} {t.Schema}.{t.Name} to {newName}");
            }
            // Synonyms point to the object by name: after the rename they point to nothing.
            var target = r.Snapshot.Objects.FirstOrDefault(o => isSelf(o) && KindOf(o.Kind) == t.Kind);
            if (target != null)
                foreach (var syn in r.Snapshot.Objects.Where(o => o.Kind == ObjectKind.Synonym && o.TargetObjectId == target.Id))
                    warnings.Add($"Synonym {syn.Schema}.{syn.Name} points to {t.Schema}.{t.Name}: after the rename it points to nothing; recreate it for {t.Schema}.{newName}.");
        }
        foreach (var (o, after, _) in createOrder)
        {
            var name = isSelf(o) ? newName : o.Name;
            var wanted = new ModelModule { Schema = o.Schema, Name = name, Kind = ModuleKindOf(o.Kind), Definition = after };
            var existing = new ModelModule { Schema = o.Schema, Name = o.Name, Kind = ModuleKindOf(o.Kind) };
            if (rules.RecreateDropsFirst && d.NeedsDropBeforeCreate(existing, wanted, major))
                Step(MigrationPhase.DropModules, d.DropModule(existing), $"drop {o.Schema}.{o.Name} (recreated below)");
            Step(MigrationPhase.Modules, d.CreateModule(wanted, major),
                $"{(isSelf(o) ? rules.RenameRecreates && t.Kind is RefactorKind.View or RefactorKind.Function or RefactorKind.Procedure ? "create under the new name" : "rewrite the definition of" : "update")} {o.Schema}.{name}");
        }
        if (rules.RenameRecreates && t.Kind is RefactorKind.View or RefactorKind.Function or RefactorKind.Procedure)
        {
            var old = r.Snapshot.Objects.First(o => isSelf(o) && KindOf(o.Kind) == t.Kind);
            Step(MigrationPhase.Modules, d.DropModule(new ModelModule { Schema = old.Schema, Name = old.Name, Kind = ModuleKindOf(old.Kind) }), $"drop the old {old.Schema}.{old.Name}");
        }
        foreach (var x in rewritten.Where(x => x.Obj.Kind is ObjectKind.Func or ObjectKind.Tvf or ObjectKind.Proc))
            if (d.CreateAgainNote(x.After) is { } note) warnings.Add($"{x.Obj.Schema}.{x.Obj.Name} is created again: {note}.");
        if (leftAlone.Count > 0)
        {
            var one = leftAlone.Count == 1;
            warnings.Add($"{string.Join(", ", leftAlone.Select(x => $"{x.Obj.Schema}.{x.Obj.Name}"))} {(one ? "reads" : "read")} the old name but {(one ? "is" : "are")} left out of the script: DuckDB did not say whether {(one ? "its" : "their")} parameters have defaults, so creating {(one ? "it" : "them")} again could lose them. After the rename {(one ? "it fails" : "each fails")} until you create it again; {(one ? "its" : "their")} rewritten text is in the preview.");
        }
        if (maybeLeftAlone.Count > 0)
        {
            var one = maybeLeftAlone.Count == 1;
            warnings.Add($"{string.Join(", ", maybeLeftAlone.Select(x => $"{x.Schema}.{x.Name}"))} may read the old name (possible references only) and {(one ? "is" : "are")} left out of the script: check {(one ? "it" : "them")} by hand. If {(one ? "it does" : "one does")}, a view the script creates again that calls it fails, and DuckDB then rolls the whole script back.");
        }
        var tracked = previews.Where(x => x.ServerUpdated).Select(x => $"{x.Object.Schema}.{x.Object.Name}").ToList();
        // A PostgreSQL view follows the column but keeps its own output column name, so its readers keep working.
        var views = previews.Where(x => x.ServerUpdated && x.Object.Kind == ObjectKind.View).Select(x => $"{x.Object.Schema}.{x.Object.Name}").ToList();
        if (t.Kind == RefactorKind.Column && views.Count > 0)
            warnings.Add(rules.ViewsRenameOutputColumn
                ? $"{string.Join(", ", views)} follow(s) the rename, and the output column {t.Column} of each becomes {newName} too: whatever reads {t.Column} from them must change (the engine refuses the rename if another view does)."
                : $"{string.Join(", ", views)} follow(s) the rename but keep(s) the output column name {t.Column}; rename that by hand if you want it too.");
        // A view rewritten from its text (SQL Server, MySQL, Oracle, DuckDB) would name an unaliased column by the new name:
        // Apply wrote `new AS old` there, so the view keeps its output column.
        string Names(IEnumerable<SnapObject> objs) => string.Join(", ", objs.Select(o => $"{o.Schema}.{o.Name}"));
        var keptViews = rewritten.Select(x => x.Obj).Where(o => aliased.Contains(o.Id)).ToList();
        if (t.Kind == RefactorKind.Column && keptViews.Count > 0)
            warnings.Add($"{Names(keptViews)} {(keptViews.Count == 1 ? "selects" : "select")} {t.Column} without an alias: the script writes {newName} AS {t.Column} there, so the output column keeps the name {t.Column} and whatever reads it from the view keeps working.");
        var checkViews = rewritten.Select(x => x.Obj).Where(o => HasOutput(o) && partly.Contains(o.Id)).ToList();
        if (t.Kind == RefactorKind.Column && checkViews.Count > 0)
            warnings.Add($"{Names(checkViews)} {(checkViews.Count == 1 ? "is" : "are")} created again from the rewritten text: where an output column still comes from {t.Column} under its own name (through * over a subquery, for example), it is now named {newName}, so check what reads {t.Column} from {(checkViews.Count == 1 ? "it" : "them")}.");
        var header = string.Join("\n",
            "-- Querithm rename",
            $"-- {CommentText.Safe($"{t.Schema}.{t.Name}{(t.Column != null ? "." + t.Column : "")} → {newName} in {r.Session.Profile.Name} · {r.Database}")}",
            $"-- {rewritten.Count} object(s) rewritten{(tracked.Count > 0 ? $"; updated by the server itself: {CommentText.Safe(string.Join(", ", tracked))}" : "")}.",
            d.TransactionalDdl ? "-- One transaction: if any statement fails, nothing is changed." : "-- The engine commits each DDL statement: see below.");
        if (warnings.Count > 0) header += "\n-- Review:\n" + string.Join("\n", warnings.Select(w => $"--   {CommentText.Safe(w)}"));

        var tabs = r.Found.Where(f => f.TabId != null && Accepted(f)).GroupBy(f => f.TabId!).Select(g => new TabEdits
        {
            TabId = g.Key,
            Edits = g.OrderBy(f => f.Hit.Offset).Select(f => new TextEdit { Offset = f.Hit.Offset, Length = f.Hit.Length, Text = RenameHit(r.Finder, f.Text.Substring(f.Hit.Offset, f.Hit.Length), newName) }).ToArray(),
        }).ToArray();
        return new RenamePreviewResult
        {
            Objects = previews.OrderBy(x => x.ServerUpdated).ThenBy(x => x.Object.Schema).ThenBy(x => x.Object.Name).ToArray(), Tabs = tabs,
            Sql = d.Wrap(steps, header), Statements = steps.Count, Warnings = warnings.ToArray(),
            Unchecked = r.Unchecked.OrderBy(u => u.Object.Schema).ThenBy(u => u.Object.Name).ToArray(), Transactional = d.TransactionalDdl,
        };
    }
}
