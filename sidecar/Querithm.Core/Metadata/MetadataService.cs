using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core.Sessions;
using Querithm.Core.Store;

namespace Querithm.Core.Metadata;

/// <summary>
/// In-memory snapshots for tier-2 intelligence; reloaded from SQLite after each refresh. Phase D0d: a session-owned
/// session also has a view of its own in <see cref="Ephemeral"/> (an in-memory SQLite store, never on disk): the whole
/// database for an in-memory one, its temporary objects otherwise, laid over the shared snapshot.
/// </summary>
public sealed class SchemaCache(MetadataStore store, MetadataStore? ephemeral = null) : ISchemaSource
{
    readonly ConcurrentDictionary<string, SchemaSnapshot> _snapshots = new();
    readonly ConcurrentDictionary<string, SchemaSnapshot> _session = new();

    /// <summary>
    /// Bumped by every invalidation. A fill loads outside any lock, so a refresh can apply and invalidate between its
    /// load and its store; the fill then caches nothing (its snapshot may predate the refresh, and the status is already
    /// Fresh, so nothing would read it again) and the next read loads again.
    /// </summary>
    long _epoch;
    readonly object _fillGate = new();

    /// <summary>Tests only: runs after a snapshot was loaded from SQLite and before it is cached.</summary>
    internal Action<string>? AfterLoad { get; set; }

    /// <summary>
    /// H9 (memory audit 2026-11-27): the most shared snapshots kept in memory. Every database a tab ever looked at stayed
    /// here until its connection was forgotten; past the limit the least recently read one is dropped. That only costs a
    /// reload from SQLite (store.db) the next time it is read: the cache is never the only copy, so freshness is unchanged.
    /// </summary>
    internal int MaxSnapshots { get; set; } = 16;

    readonly ConcurrentDictionary<(bool Shared, string Key, long Epoch), Task<SchemaSnapshot>> _loading = new();

    /// <summary>When each shared snapshot was last read (Stopwatch ticks), for <see cref="MaxSnapshots"/>.</summary>
    readonly ConcurrentDictionary<string, long> _used = new();

    /// <summary>Tests only: the number of shared snapshots held.</summary>
    internal int SnapshotCount => _snapshots.Count;

    SchemaSnapshot Fill(ConcurrentDictionary<string, SchemaSnapshot> map, string key, Func<SchemaSnapshot> load)
    {
        var shared = ReferenceEquals(map, _snapshots);
        if (map.TryGetValue(key, out var hit))
        {
            if (shared)
                lock (_fillGate)
                    if (map.TryGetValue(key, out var current) && ReferenceEquals(hit, current))
                        _used[key] = Stopwatch.GetTimestamp();
            return hit;
        }
        var loading = Load(map, key, load);
        // A request does not wait past its own end (a newer keystroke, the deadline): the load goes on without it, and the
        // next one finds what it stored.
        return loading.IsCompleted ? loading.GetAwaiter().GetResult() : loading.WaitAsync(Request.Value).GetAwaiter().GetResult();
    }

    /// <summary>
    /// The token of the request that asks (<see cref="LanguageService"/>; none elsewhere): <see cref="ISchemaSource"/> takes
    /// none, and a schema of 100,000 objects takes seconds to load the first time.
    /// </summary>
    internal static readonly AsyncLocal<CancellationToken> Request = new();

    /// <summary>
    /// One load for everyone who asks while it runs: in the seconds a large schema takes, each keystroke's request started a
    /// read of its own. A load from before an invalidation is another one, whose answer is not the next reader's.
    /// </summary>
    Task<SchemaSnapshot> Load(ConcurrentDictionary<string, SchemaSnapshot> map, string key, Func<SchemaSnapshot> load)
    {
        var shared = ReferenceEquals(map, _snapshots);
        var epoch = Volatile.Read(ref _epoch);
        var flight = (shared, key, epoch);
        var mine = new TaskCompletionSource<SchemaSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = _loading.GetOrAdd(flight, mine.Task);
        if (!ReferenceEquals(running, mine.Task)) return running;
        void Run()
        {
            try { mine.SetResult(Stored(load())); }
            catch (Exception e)
            {
                mine.SetException(e);
                _ = mine.Task.Exception; // observed: the one who asked may be gone
            }
            finally { _loading.TryRemove(flight, out _); }
        }
        SchemaSnapshot Stored(SchemaSnapshot loaded)
        {
            AfterLoad?.Invoke(key);
            lock (_fillGate)
            {
                if (_epoch != epoch) return loaded;
                var cached = map.GetOrAdd(key, loaded);
                if (shared)
                {
                    _used[key] = Stopwatch.GetTimestamp();
                    if (_snapshots.Count > MaxSnapshots) EvictLocked(key);
                }
                return cached;
            }
        }
        // On the caller's thread when it waits for nothing else; on one of its own when the caller may leave.
        if (Request.Value.CanBeCanceled) _ = Task.Factory.StartNew(Run, TaskCreationOptions.LongRunning);
        else Run();
        return mine.Task;
    }

    /// <summary>Starts loading a database's snapshot, when it is not held, for the requests that will ask for it.</summary>
    public void Warm(string profileId, string database)
    {
        if (_snapshots.ContainsKey(Key(profileId, database))) return;
        _ = Task.Run(() =>
        {
            try { _ = Get(profileId, database); }
            catch (Exception) { /* the request that needs it meets the error */ }
        });
    }

    /// <summary>Under the fill gate: drops the least recently read shared snapshots (never <paramref name="keep"/>) down to the limit.</summary>
    void EvictLocked(string keep)
    {
        var over = _snapshots.Count - MaxSnapshots;
        if (over <= 0) return;
        var oldest = _snapshots.Keys.Where(k => k != keep)
            .Select(k => (Key: k, Used: _used.TryGetValue(k, out var t) ? t : long.MinValue))
            .OrderBy(x => x.Used).Take(over).ToList();
        foreach (var (k, _) in oldest)
        {
            if (_snapshots.TryRemove(k, out var removed))
                foreach (var pair in _merged)
                    if (ReferenceEquals(pair.Value.Shared, removed)) _merged.TryRemove(pair);
            _used.TryRemove(k, out _);
        }
    }

    void Drop(Action remove)
    {
        lock (_fillGate)
        {
            _epoch++;
            remove();
        }
    }
    readonly ConcurrentDictionary<string, (string ProfileId, bool InMemory)> _scopes = new();

    /// <summary>Session views (in-memory SQLite, dropped when the session closes).</summary>
    public MetadataStore Ephemeral { get; } = ephemeral ?? new MetadataStore(LocalStore.InMemory());

    static string Key(string p, string d) => $"{p}|{d}"; // Phase D0e: exact names, never merged

    /// <summary>The storage key of a session's own view of a database (only ever in <see cref="Ephemeral"/>).</summary>
    public static string SessionDatabase(string database, string sessionId) => $"{database}\u001fsession:{sessionId}";

    public SchemaSnapshot? Get(string? profileId, string? database)
    {
        if (profileId == null || database == null) return null;
        return Fill(_snapshots, Key(profileId, database), () => store.Load(profileId, database));
    }

    /// <summary>
    /// The session's view: an in-memory database's own snapshot, or the shared one with the session's temporary objects
    /// added. A session that is not registered, or belongs to another profile, sees the shared snapshot only.
    /// </summary>
    public SchemaSnapshot? Get(string? profileId, string? database, string? sessionId)
    {
        if (profileId == null || database == null) return null;
        if (sessionId == null || !_scopes.TryGetValue(sessionId, out var scope) || scope.ProfileId != profileId) return Get(profileId, database);
        var own = SessionView(profileId, database, sessionId);
        var shared = scope.InMemory ? null : Get(profileId, database)!;
        if (shared != null && own.Objects.Length == 0) return shared;
        // The same instance while neither input changed: tier 2 caches its schema index per snapshot instance
        // (PgSchema.For), so a new record per request rebuilt the index on every keystroke for SQLite / DuckDB tabs.
        var key = Key(profileId, SessionDatabase(database, sessionId));
        if (_merged.TryGetValue(key, out var m) && ReferenceEquals(m.Own, own) && ReferenceEquals(m.Shared, shared)) return m.Merged;
        var merged = shared == null
            ? own with { Database = database, SessionId = sessionId }
            : shared with { Objects = [.. shared.Objects, .. own.Objects], Fks = [.. shared.Fks, .. own.Fks], SessionId = sessionId };
        lock (_fillGate)
        {
            if (_scopes.ContainsKey(sessionId) &&
                _session.TryGetValue(key, out var currentOwn) && ReferenceEquals(currentOwn, own) &&
                (shared == null || (_snapshots.TryGetValue(Key(profileId, database), out var currentShared) &&
                    ReferenceEquals(currentShared, shared))))
                _merged[key] = (shared, own, merged);
        }
        return merged;
    }

    /// <summary>A session's merged view, kept while the shared snapshot and the session's own are the same instances.</summary>
    readonly ConcurrentDictionary<string, (SchemaSnapshot? Shared, SchemaSnapshot Own, SchemaSnapshot Merged)> _merged = new();
    /// <summary>Tests only: merged session views held.</summary>
    internal int MergedCount => _merged.Count;

    public SchemaSnapshot SessionView(string profileId, string database, string sessionId)
    {
        var db = SessionDatabase(database, sessionId);
        return Fill(_session, Key(profileId, db), () => Ephemeral.Load(profileId, db));
    }

    public bool IsScoped(string? sessionId, out bool inMemory)
    {
        inMemory = false;
        if (sessionId == null || !_scopes.TryGetValue(sessionId, out var s)) return false;
        inMemory = s.InMemory;
        return true;
    }

    /// <summary>Sessions that ran something a snapshot cannot show (<see cref="ISchemaSource.SessionMayDiffer"/>).</summary>
    readonly ConcurrentDictionary<string, byte> _differing = new(StringComparer.Ordinal);

    /// <summary>
    /// Words of a run that may give its session names of its own: a temporary table, an attached file, another search path,
    /// another role, a routine or a block that can do any of them; and MySQL's sql_mode, which decides what GROUP BY must name. Looked for as plain text, comments and strings included: a false find
    /// only makes lang.check say less.
    /// </summary>
    static readonly System.Buffers.SearchValues<string> SessionWords = System.Buffers.SearchValues.Create(
        ["temporary", "temp ", "temp\t", "temp\n", "temp\r", "pg_temp", "attach", "search_path", "current_schema", "set schema", "set role", "local role", "session role", "authorization", "sql_mode", "call ", "call\t", "call\n", "call\r", "exec", "do $", "do language"],
        StringComparison.OrdinalIgnoreCase);

    /// <summary>A run of the session ended, whatever its outcome.</summary>
    /// <param name="useIsSchema">USE does not change the tab's database: it chooses a schema (DuckDB).</param>
    public void NoteRun(string sessionId, string sql, bool useIsSchema = false)
    {
        if (!_differing.ContainsKey(sessionId) && (sql.AsSpan().ContainsAny(SessionWords) || useIsSchema && sql.Contains("use ", StringComparison.OrdinalIgnoreCase))) _differing[sessionId] = 0;
    }

    /// <summary>The snapshot a <see cref="Get(string?, string?, string?)"/> would answer with, when it is in memory; null instead of loading it.</summary>
    public SchemaSnapshot? Held(string? profileId, string? database, string? sessionId)
    {
        if (profileId == null || database == null) return null;
        var scoped = sessionId != null && _scopes.TryGetValue(sessionId, out var scope) && scope.ProfileId == profileId ? scope : default((string ProfileId, bool InMemory)?);
        if (scoped != null && !_session.ContainsKey(Key(profileId, SessionDatabase(database, sessionId!)))) return null;
        if (scoped is not { InMemory: true } && !_snapshots.ContainsKey(Key(profileId, database))) return null;
        return Get(profileId, database, sessionId); // dropped this very moment: one load, as any reader's
    }

    public bool MayDiffer(string? sessionId) => sessionId != null && _differing.ContainsKey(sessionId);

    public void AddScope(string sessionId, string profileId, bool inMemory) => _scopes[sessionId] = (profileId, inMemory);

    /// <summary>Drops a closed session's views (memory and disk caches).</summary>
    public void RemoveScope(string sessionId, string profileId)
    {
        _scopes.TryRemove(sessionId, out _);
        _differing.TryRemove(sessionId, out _);
        var marker = $"\u001fsession:{sessionId}";
        Drop(() =>
        {
            foreach (var key in _session.Keys.Where(k => k.StartsWith(profileId + "|", StringComparison.Ordinal) && k.EndsWith(marker, StringComparison.Ordinal)).ToList())
                _session.TryRemove(key, out _);
            foreach (var key in _merged.Keys.Where(k => k.StartsWith(profileId + "|", StringComparison.Ordinal) && k.EndsWith(marker, StringComparison.Ordinal)).ToList())
                _merged.TryRemove(key, out _);
        });
        foreach (var db in Ephemeral.KnownDatabases(profileId).Where(d => d.EndsWith(marker, StringComparison.Ordinal))) Ephemeral.Forget(profileId, db);
    }

    public IReadOnlyList<string> Databases(string? profileId) => profileId == null ? [] : store.KnownDatabases(profileId);

    /// <summary>
    /// Drops the shared snapshot and every session view merged over it (H9: a merged view kept the old snapshot alive until
    /// that session's next read, although it could never be served again).
    /// </summary>
    public void Invalidate(string profileId, string database) => Drop(() =>
    {
        var key = Key(profileId, database);
        _snapshots.TryRemove(key, out _);
        _used.TryRemove(key, out _);
        var merged = Key(profileId, SessionDatabase(database, ""));
        foreach (var k in _merged.Keys.Where(k => k.StartsWith(merged, StringComparison.Ordinal)).ToList()) _merged.TryRemove(k, out _);
    });

    /// <summary>The most objects a refresh changes in the snapshot held; past it the next read loads it whole.</summary>
    internal const int MaxPatched = 2_000;

    /// <summary>
    /// An incremental refresh was stored (under the caller's lock, so none is stored meanwhile): the snapshot held takes the
    /// changed objects instead of being dropped and read again whole — seconds for a schema of 100,000 objects, after every
    /// freshness check, changed or not. One nothing changed in stays the same instance, with what was indexed for it.
    /// </summary>
    public void Refreshed(string profileId, string database, IReadOnlyCollection<long> changed, IReadOnlyCollection<long> removed)
    {
        if (!_snapshots.TryGetValue(Key(profileId, database), out var held) || changed.Count + removed.Count > MaxPatched)
        {
            Invalidate(profileId, database);
            return;
        }
        var part = store.Load(profileId, database, [.. changed]); // with the snapshot's own row: its search path, name rules, …
        var next = held;
        if (changed.Count + removed.Count > 0)
        {
            var gone = removed.ToHashSet();
            var drop = new HashSet<long>(changed.Concat(removed));
            // An FK belongs to the table it is declared on, as ApplyRefresh stores it; one that points at a removed table stays
            // until that table is read again, as in the store.
            var fks = held.Fks.Where(f => !drop.Contains(f.Parent)).Concat(store.ForeignKeysOf(profileId, database, [.. changed])).ToArray();
            next = held with { Objects = Merged([.. held.Objects.Where(o => !drop.Contains(o.Id))], part.Objects), Fks = fks };
        }
        static bool Same(string[]? a, string[]? b) => (a ?? []).SequenceEqual(b ?? []);
        if (!ReferenceEquals(next, held) || !Same(held.SearchPath, part.SearchPath) || held.NameRules != part.NameRules || held.ServerVersion != part.ServerVersion)
            next = next with { Status = part.Status, RefreshedAt = part.RefreshedAt, ServerVersion = part.ServerVersion, Error = part.Error, Notes = part.Notes, SearchPath = part.SearchPath, NameRules = part.NameRules };
        if (ReferenceEquals(next, held))
        {
            Drop(static () => { }); // a load still running read the store before this refresh
            return;
        }
        Invalidate(profileId, database);
        lock (_fillGate)
        {
            _snapshots[Key(profileId, database)] = next;
            _used[Key(profileId, database)] = Stopwatch.GetTimestamp();
        }
    }

    /// <summary>Two lists in the store's order (schema, name) as one.</summary>
    static SnapObject[] Merged(SnapObject[] a, SnapObject[] b)
    {
        static int Order(SnapObject x, SnapObject y) => string.CompareOrdinal(x.Schema, y.Schema) is not 0 and var c ? c : string.CompareOrdinal(x.Name, y.Name);
        var all = new SnapObject[a.Length + b.Length];
        for (int i = 0, j = 0, k = 0; k < all.Length; k++) all[k] = j >= b.Length || (i < a.Length && Order(a[i], b[j]) <= 0) ? a[i++] : b[j++];
        return all;
    }

    public void InvalidateSession(string profileId, string database, string sessionId) => Drop(() =>
    {
        var key = Key(profileId, SessionDatabase(database, sessionId));
        _session.TryRemove(key, out _);
        _merged.TryRemove(key, out _);
    });

    public void InvalidateProfile(string profileId) => Drop(() =>
    {
        foreach (var key in _snapshots.Keys.Where(k => k.StartsWith(profileId + "|", StringComparison.Ordinal)).ToList()) { _snapshots.TryRemove(key, out _); _used.TryRemove(key, out _); }
        foreach (var key in _session.Keys.Where(k => k.StartsWith(profileId + "|", StringComparison.Ordinal)).ToList()) _session.TryRemove(key, out _);
        foreach (var key in _merged.Keys.Where(k => k.StartsWith(profileId + "|", StringComparison.Ordinal)).ToList()) _merged.TryRemove(key, out _);
    });
}

/// <summary>A schema source fixed to one session's view (Phase D0d), for the dialect services.</summary>
public sealed class ScopedSchemaSource(SchemaCache cache, string? sessionId) : ISchemaSource
{
    public SchemaSnapshot? Get(string? profileId, string? database) => cache.Get(profileId, database, sessionId);
    public IReadOnlyList<string> Databases(string? profileId) => cache.Databases(profileId);
    public bool SessionMayDiffer => cache.MayDiffer(sessionId);
}

/// <summary>The schemas in memory, for lang.check: it answers "not ready" rather than start or wait for a load.</summary>
public sealed class HeldSchemaSource(SchemaCache cache, string? sessionId) : ISchemaSource
{
    public SchemaSnapshot? Get(string? profileId, string? database) => cache.Held(profileId, database, sessionId);
    public IReadOnlyList<string> Databases(string? profileId) => cache.Databases(profileId);
    public bool SessionMayDiffer => cache.MayDiffer(sessionId);
}

/// <summary>MetadataRefresher (§8): stamps diff, chunked detail fetch, one SQLite transaction, meta.updated.</summary>
public sealed class MetadataService
{
    static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(10);

    readonly SessionManager _sessions;
    readonly MetadataStore _store;
    readonly SchemaCache _cache;
    readonly INotifier _notifier;
    readonly ILogger _log;
    readonly ConcurrentDictionary<string, (string JobId, Task Task)> _running = new();
    /// <summary>Tests only: refresh chains listed as running.</summary>
    internal int RunningCount => _running.Count;
    readonly ConcurrentDictionary<string, byte> _refreshedThisLaunch = new();
    /// <summary>Per profile, bumped by <see cref="ForgetConnection"/>: a refresh begun under an older value writes nothing.</summary>
    readonly ConcurrentDictionary<string, long> _generation = new();
    /// <summary>Held while a refresh publishes into the shared store and while <see cref="ForgetConnection"/> clears it.</summary>
    readonly object _publish = new();

    long GenerationOf(string profileId) => _generation.TryGetValue(profileId, out var g) ? g : 0;

    public MetadataService(SessionManager sessions, MetadataStore store, SchemaCache cache, INotifier notifier, ILogger log)
    {
        _sessions = sessions;
        _store = store;
        _cache = cache;
        _notifier = notifier;
        _log = log;
        // No refresh of this process can be running yet: a row still 'refreshing' was left by one that never finished.
        try
        {
            if (_store.ResetInterruptedRefreshes() is > 0 and var n) _log.LogInformation("Metadata: {Count} interrupted refresh(es) from the last run marked stale", n);
        }
        catch (Exception ex) { _log.LogWarning("Metadata: could not reset interrupted refreshes: {Message}", ex.Message); }
    }

    public SchemaCache Cache => _cache;
    public MetadataStore Store => _store;

    static string Key(string p, string d) => $"{p}|{d}"; // Phase D0e: exact names, never merged

    /// <summary>
    /// Phase D0d: the session a scoped request names must exist and belong to the profile; null = no session view (a
    /// pooled session needs none: its objects are all in the shared snapshot).
    /// </summary>
    Session? ScopeOf(string profileId, string? sessionId)
    {
        if (sessionId == null) return null;
        var s = _sessions.All.FirstOrDefault(x => x.Id == sessionId && !x.Closed)
                ?? throw QuerithmException.NotFound("Session", sessionId.Length > 64 ? sessionId[..64] : sessionId);
        if (s.Profile.Id != profileId) throw QuerithmException.Invalid("The session belongs to another connection.");
        return s.SessionOwned ? s : null;
    }

    /// <summary>
    /// A stored refresh error as the webview may see it: scrubbed again on the way out, since a row an older build wrote
    /// kept the driver's message as it was (audit S3).
    /// </summary>
    static string? Scrubbed(string? error) => error == null ? null : Logging.LogScrubber.Scrub(error);

    /// <summary>
    /// The most object ids one meta.rowCounts call takes (§13 rule 7). The webview asks for the row counts of one schema's
    /// tables (up to 5,000); an ER diagram sends its tables.
    /// </summary>
    public const int MaxObjectIds = 50_000;

    /// <summary>
    /// The most objects one meta.objects or meta.foreignKeys call reads, whole: the webview asks for at most 300 changed
    /// ones, and for the details of a large schema's tables 200 at a time.
    /// </summary>
    public const int MaxDetailIds = 1_000;

    /// <summary>
    /// A snapshot with more columns, parameters and indexes than this is sent by name (<see cref="SchemaSnapshot.NamesOnly"/>):
    /// about 18 MB of JSON. 100,000 tables of 20 columns were 244 MB, 2.5 GB of memory here while they were written, and
    /// 290 MB in the webview (§14 #9c, #9d).
    /// </summary>
    public const int MaxSentDetails = 150_000;

    /// <summary><see cref="MaxSentDetails"/>; tests lower it.</summary>
    internal int SentDetails { get; set; } = MaxSentDetails;

    /// <summary>The RPC boundary of the id-array reads: a bounded array, bounded names.</summary>
    public static void CheckIds(long[]? ids, params string?[] names) => CheckIds(ids, MaxObjectIds, names);

    static void CheckIds(long[]? ids, int most, params string?[] names)
    {
        if (ids is null || ids.Length > most) throw QuerithmException.Invalid($"Up to {most:N0} object ids per call.");
        foreach (var n in names)
            if (n is { Length: > LanguageService.MaxNameLength }) throw QuerithmException.Invalid($"Names are at most {LanguageService.MaxNameLength} characters.");
    }

    /// <summary>Cached rows immediately; stale (older than 10 min or not refreshed since launch) triggers a background refresh.</summary>
    public SchemaSnapshot Snapshot(SnapshotParams p)
    {
        LanguageService.CheckNames(p.ProfileId, p.Database, p.SessionId); // §13 rule 7: they key caches
        var scope = ScopeOf(p.ProfileId, p.SessionId);
        if (scope is { InMemory: true }) return SessionSnapshot(scope, p.Database);
        // An in-memory profile has no shared snapshot: only a session holds its database.
        if (scope == null && _sessions.TryGetProfile(p.ProfileId) is { } mem && ProfileRules.LocationOf(mem) == LocationKind.Memory)
            return new SchemaSnapshot { ProfileId = p.ProfileId, Database = p.Database, Status = SnapshotStatus.Empty, Objects = [], Fks = [] };
        // Objects come from the in-memory copy of the SQLite cache (reloaded after each refresh); status is read fresh.
        var row = _store.GetSnapshotRow(p.ProfileId, p.Database);
        var cached = p.Own == true && scope != null
            ? _cache.SessionView(p.ProfileId, p.Database, scope.Id) with { Database = p.Database, SessionId = scope.Id }
            : Sent(p.ProfileId, p.Database, scope);
        var snap = cached with
        {
            Status = row?.Status ?? SnapshotStatus.Empty, RefreshedAt = row?.RefreshedAt, ServerVersion = row?.ServerVersion, Error = Scrubbed(row?.Error), Notes = row?.Notes,
            SearchPath = row?.SearchPath ?? cached.SearchPath, NameRules = row?.NameRules ?? cached.NameRules,
        };
        var stale = snap.Status == SnapshotStatus.Empty
                    || !_refreshedThisLaunch.ContainsKey(Key(p.ProfileId, p.Database))
                    || snap.RefreshedAt is null
                    || Time.NowMs() - snap.RefreshedAt > StaleAfter.TotalMilliseconds;
        // Readiness is auth-aware (Phase D0a): a Windows or Kerberos profile refreshes before its first open and after a
        // sidecar restart; a memory database is never refreshed by a helper that would open a new, empty one.
        if (stale && snap.Status != SnapshotStatus.Refreshing && _sessions.TryGetProfile(p.ProfileId) is { } profile && (scope != null || _sessions.CanOpen(profile)))
        {
            Refresh(new RefreshParams { ProfileId = p.ProfileId, Database = p.Database, Full = snap.Status == SnapshotStatus.Empty, SessionId = scope?.Id });
            if (snap.Status == SnapshotStatus.Fresh) snap = snap with { Status = SnapshotStatus.Stale };
        }
        return snap;
    }

    /// <summary>
    /// The snapshot as the webview gets it: whole, or by name past <see cref="MaxSentDetails"/> — a session's own objects, few,
    /// always whole. The whole one is then read in the background for tier 2, which keeps full knowledge.
    /// </summary>
    SchemaSnapshot Sent(string profileId, string database, Session? scope)
    {
        if (!_store.HasMoreDetailsThan(profileId, database, SentDetails))
            return (scope != null ? _cache.Get(profileId, database, scope.Id) : _cache.Get(profileId, database)) ?? _store.Load(profileId, database);
        var names = _store.LoadNames(profileId, database);
        _cache.Warm(profileId, database);
        if (scope == null) return names;
        var own = _cache.SessionView(profileId, database, scope.Id);
        return names with { Objects = [.. names.Objects, .. own.Objects], Fks = [.. names.Fks, .. own.Fks], SessionId = scope.Id };
    }

    /// <summary>An in-memory database's snapshot: the session's alone, refreshed through its own connection.</summary>
    SchemaSnapshot SessionSnapshot(Session s, string database)
    {
        var db = SchemaCache.SessionDatabase(database, s.Id);
        var row = _cache.Ephemeral.GetSnapshotRow(s.Profile.Id, db);
        var view = _cache.Ephemeral.HasMoreDetailsThan(s.Profile.Id, db, SentDetails) ? _cache.Ephemeral.LoadNames(s.Profile.Id, db) : _cache.SessionView(s.Profile.Id, database, s.Id);
        var snap = view with
        {
            Database = database, SessionId = s.Id,
            Status = row?.Status ?? SnapshotStatus.Empty, RefreshedAt = row?.RefreshedAt, ServerVersion = row?.ServerVersion, Error = Scrubbed(row?.Error), Notes = row?.Notes,
        };
        // Nothing to read before the tab's first execution: refreshing would open the database just to find it empty.
        if (snap.Status is SnapshotStatus.Empty or SnapshotStatus.Stale && s.Connected && !s.MemoryLost)
            Refresh(new RefreshParams { ProfileId = s.Profile.Id, Database = database, Full = snap.Status == SnapshotStatus.Empty, SessionId = s.Id });
        return snap;
    }

    readonly ConcurrentDictionary<string, RefreshParams> _again = new();
    /// <summary>Keys with a refresh chain running; changed only under the _again lock, together with the queue.</summary>
    readonly HashSet<string> _active = [];
    /// <summary>When each key's current read began (Stopwatch timestamp); changed only under the _again lock.</summary>
    readonly Dictionary<string, long> _readStarted = [];

    /// <summary>Keys whose current read is a full one (a request for a full read is not covered by an incremental one).</summary>
    readonly HashSet<string> _lastFull = [];

    /// <summary>Records the start of a key's next read. Called under the _again lock.</summary>
    void Began(string key, RefreshParams p)
    {
        _readStarted[key] = Stopwatch.GetTimestamp();
        if (p.Full) _lastFull.Add(key); else _lastFull.Remove(key);
    }

    static string JobKey(RefreshParams p) => p.SessionId == null ? Key(p.ProfileId, p.Database) : $"{Key(p.ProfileId, p.Database)}|s:{p.SessionId}";

    /// <summary>
    /// Starts a refresh, or — while one runs — queues exactly one more after it: the running one may have read the
    /// catalog before the change that asked for this one (DDL right after DDL), so it cannot stand in for it.
    /// </summary>
    public JobRef Refresh(RefreshParams p) => Refresh(p, null);

    /// <param name="changedAt">
    /// When the change that asks for this read happened (Stopwatch timestamp): a read that began after it already sees it,
    /// so none is queued behind it. After a run with DDL both its own refresh and its edit recheck asked, and the second
    /// was a whole catalog read more for nothing.
    /// </param>
    internal JobRef Refresh(RefreshParams p, long? changedAt)
    {
        if (p.SessionId != null && ScopeOf(p.ProfileId, p.SessionId) == null) p = p with { SessionId = null }; // a pooled session has no view of its own
        var key = JobKey(p);
        lock (_again)
        {
            if (_active.Contains(key) && _running.TryGetValue(key, out var existing))
            {
                var current = _readStarted.TryGetValue(key, out var began) && changedAt is { } at && began > at && !(p.Full && !_lastFull.Contains(key));
                if (!current) _again.AddOrUpdate(key, p, (_, q) => q with { Full = q.Full || p.Full });
                return new JobRef { JobId = existing.JobId };
            }
            _active.Add(key);
            Began(key, p);
            var jobId = Ulid.NewId();
            var task = Task.Run(() => RunChainAsync(p, key));
            _running[key] = (jobId, task);
            return new JobRef { JobId = jobId };
        }
    }

    async Task RunChainAsync(RefreshParams p, string key)
    {
        var next = p;
        while (true)
        {
            try { await RunAsync(next, key).ConfigureAwait(false); }
            catch (Exception ex) { _log.LogWarning("Metadata refresh failed for {Key}: {Message}", key, Logging.LogScrubber.Scrub(ex.Message)); }
            lock (_again)
            {
                if (_again.TryRemove(key, out next!)) { Began(key, next); continue; }
                _active.Remove(key);
                _readStarted.Remove(key);
                _lastFull.Remove(key);
                // L5: the finished chain's entry goes (WaitAsync then answers at once, as it did with the completed task).
                _running.TryRemove(key, out _);
                return;
            }
        }
    }

    /// <summary>
    /// §8 step 5: a run with DDL ended. Its database is read again — and the one it started in, when a USE moved it (audit
    /// M22). A session-owned session reads on its own connection after the execution (Phase D0d). A pooled session whose
    /// transaction is open (PostgreSQL, SQL Server: DDL is transactional) defers the read until the transaction ends: a
    /// pool connection does not see the uncommitted DDL, so the read found the catalog as before and called it fresh, and
    /// the COMMIT then read nothing again (audit H11). Meanwhile the snapshot is marked stale.
    /// <paramref name="endedIn"/> is the database the run ended in, read before it let go of the tab: by the time this
    /// runs, a queued run (USE other) may already have moved <see cref="Session.Database"/> (G#5).
    /// </summary>
    public void OnDdlExecuted(Session s, string? startedIn, string? endedIn)
    {
        // Raised from the run's finally: a store that cannot be read or written (busy, locked by another instance) must not
        // fault the run — the edit recheck after this still has to start (A#7). The next meta.snapshot finds it stale.
        try { DdlRan(s, startedIn, endedIn); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _log.LogWarning("Metadata after DDL: {Message}", Logging.LogScrubber.Scrub(ex.Message));
        }
    }

    void DdlRan(Session s, string? startedIn, string? endedIn)
    {
        var databases = new List<string>(2);
        if (endedIn != null) databases.Add(endedIn);
        // A session-owned session reaches one database (a file): nothing else to read.
        if (!s.SessionOwned && startedIn != null && !databases.Contains(startedIn, StringComparer.Ordinal)) databases.Add(startedIn);
        // The handoff first, then Stale (review 2026-11-26): a refresh publishing from the handoff on sees the deferral and
        // keeps the snapshot Stale — with Stale written first, one publishing in between called it Fresh until the COMMIT —
        // and a store that cannot be written (busy, locked) no longer loses the deferral with it.
        // Only where DDL is transactional (PostgreSQL, SQL Server): MySQL and Oracle commit it at once, and every connection
        // sees it — deferring kept every tab's snapshot without the new table until the user committed (review 2026-11-26).
        if (!s.SessionOwned && !s.Provider.Transactions.Traits.DdlCommitsImplicitly && s.TxState != TxState.None && !s.Closed
            && s.DeferIfInTransaction(databases))
        {
            foreach (var db in databases)
            {
                try
                {
                    if (_store.GetSnapshotRow(s.Profile.Id, db)?.Status is SnapshotStatus.Fresh or SnapshotStatus.Refreshing)
                        _store.SetStatus(s.Profile.Id, db, SnapshotStatus.Stale);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    _log.LogWarning("Metadata after DDL: could not mark {Db} stale: {Message}", db, Logging.LogScrubber.Scrub(ex.Message));
                }
                _notifier.Notify("meta.updated", new MetaUpdatedEvent { ProfileId = s.Profile.Id, Database = db, Status = SnapshotStatus.Stale });
            }
            // Still deferred: the transaction's end reads it. Taken meanwhile (a COMMIT landed): that read may have
            // published before the Stale above, so one more follows it (Refresh queues behind one still running).
            if (s.RefreshDeferred) return;
        }
        foreach (var db in databases) RefreshAfter(s, db);
    }

    /// <summary>
    /// A refresh a run or a transaction's end asks for: the session's own view while it is open, the shared one once it
    /// closed — a close landing between the check and the request makes <see cref="ScopeOf"/> throw, and the read is
    /// asked again without the session (review 2026-11-26: the DDL of a tab closed mid-run was never read).
    /// </summary>
    void RefreshAfter(Session s, string db)
    {
        var own = s.SessionOwned && !s.Closed;
        try { Refresh(new RefreshParams { ProfileId = s.Profile.Id, Database = db, SessionId = own ? s.Id : null }); }
        catch (QuerithmException e) when (own && e.Code == "notFound")
        {
            Refresh(new RefreshParams { ProfileId = s.Profile.Id, Database = db });
        }
    }

    /// <summary>A refresh deferred while its session's transaction was open runs now (the transaction ended: commit, rollback or a lost connection).</summary>
    /// <remarks>
    /// Raised from a run's finally and from commit, rollback and close: it never throws (a failure must not leave the run's
    /// lock held). A closed tab's deferral still reads — the server rolled its DDL back, and the snapshot it marked stale
    /// would stay so — as the shared view (its own view went with it). A lost in-memory database has nothing to read.
    /// </remarks>
    public void OnTransactionEnded(Session s)
    {
        try
        {
            if (s.TakeDeferral() is not { } deferred || s.MemoryLost) return;
            var databases = deferred.ToList();
            if (s.Database != null && !databases.Contains(s.Database, StringComparer.Ordinal)) databases.Insert(0, s.Database);
            foreach (var db in databases) RefreshAfter(s, db);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _log.LogWarning("Metadata after the transaction ended: {Message}", Logging.LogScrubber.Scrub(ex.Message));
        }
    }

    /// <summary>Phase D0d: a closed session's own view goes with it; a refresh still running for it writes nothing.</summary>
    public void ForgetSession(Session s) => _cache.RemoveScope(s.Id, s.Profile.Id);

    async Task RunAsync(RefreshParams p, string key)
    {
        var sw = Stopwatch.StartNew();
        // Taken before the profile is read: a forget from here on makes what this reads the old connection's.
        var generation = GenerationOf(p.ProfileId);
        var profile = _sessions.GetProfile(p.ProfileId);
        var provider = _sessions.Providers.Get(profile.Engine);
        var session = p.SessionId != null ? _sessions.All.FirstOrDefault(x => x.Id == p.SessionId) : null;
        if (p.SessionId != null && session is not { Closed: false })
        {
            // Closed since: its own view went with it, but a file database's shared snapshot still needs the read — the
            // DDL a closing tab ran was never read (review 2026-11-26). An in-memory database went with its tab.
            if (ProfileRules.LocationOf(profile) == LocationKind.Memory) return;
            session = null;
        }
        if (session is { MemoryLost: true }) return; // nothing left to read: its tab reports the loss (SessionSnapshot)
        var owned = provider.LifetimeFor(profile) == ConnectionLifetime.SessionOwned;
        var inMemory = session?.InMemory == true;
        if (owned && session == null && ProfileRules.LocationOf(profile) == LocationKind.Memory) return; // only its tab can read it
        // The store that takes the objects every tab sees: the shared one, or an in-memory database's own view.
        var mainStore = inMemory ? _cache.Ephemeral : _store;
        var mainDb = inMemory ? SchemaCache.SessionDatabase(p.Database, session!.Id) : p.Database;
        // Metadata read inside the owner's transaction is that transaction's: never published (Phase D0d). Marked stale,
        // and read again once the transaction ends.
        // The deferral is decided with the transaction state in one step (G#5): a COMMIT landing at this moment either finds
        // it (and reads again) or ends the transaction first (and this reads now).
        if (session is { SessionOwned: true } && session.DeferIfInTransaction([]))
        {
            // Refreshing too: a refresh still running would otherwise end Fresh over this transaction's pending DDL.
            if (mainStore.GetSnapshotRow(p.ProfileId, mainDb)?.Status is SnapshotStatus.Fresh or SnapshotStatus.Refreshing)
                mainStore.SetStatus(p.ProfileId, mainDb, SnapshotStatus.Stale);
            _notifier.Notify("meta.updated", new MetaUpdatedEvent { ProfileId = p.ProfileId, Database = p.Database, Status = SnapshotStatus.Stale, SessionId = inMemory ? session.Id : null });
            return;
        }
        mainStore.SetStatus(p.ProfileId, mainDb, SnapshotStatus.Refreshing);
        _notifier.Notify("meta.updated", new MetaUpdatedEvent { ProfileId = p.ProfileId, Database = p.Database, Status = SnapshotStatus.Refreshing, SessionId = inMemory ? session!.Id : null });
        PhysicalConnection? conn = null;
        SessionManager.SessionLease? lease = null;
        System.Data.Common.DbConnection? dedicated = null;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            var ct = cts.Token;
            System.Data.Common.DbConnection db;
            if (session is { SessionOwned: true })
            {
                // The session's own connection, after its execution (Phase D0d: helpers wait for the execution lock).
                // Closing the tab cancels the reads, so the close is never left waiting on them.
                lease = await _sessions.LeaseAsync(session, cts.Token).ConfigureAwait(false);
                // Decided again under the lease (review 2026-11-26): a run queued ahead of this read may have left a
                // transaction open (BEGIN; CREATE TABLE …), and what this connection reads now is that transaction's.
                if (session.DeferIfInTransaction([]))
                {
                    // Stale before the lease goes: while it is held the transaction cannot end, so no read the COMMIT
                    // starts can publish Fresh before this write (Gemini review 2026-11-26).
                    mainStore.SetStatus(p.ProfileId, mainDb, SnapshotStatus.Stale);
                    await lease.DisposeAsync().ConfigureAwait(false);
                    lease = null;
                    _notifier.Notify("meta.updated", new MetaUpdatedEvent { ProfileId = p.ProfileId, Database = p.Database, Status = SnapshotStatus.Stale, SessionId = inMemory ? session.Id : null });
                    return;
                }
                db = lease.Conn.Db;
                ct = lease.Token;
            }
            else if (owned)
            {
                // A file database without a tab: one short connection of its own, never a pooled one.
                dedicated = await _sessions.OpenDedicatedAsync(profile, provider, p.Database, cts.Token, Monitoring.ConnectionRegistry.Kinds.Dedicated).ConfigureAwait(false);
                db = dedicated;
            }
            else
            {
                conn = await _sessions.PoolFor(profile, provider, p.Database).BorrowAsync(p.Database, null, cts.Token).ConfigureAwait(false);
                db = conn.Db;
            }
            var stamps = await provider.Metadata.GetStampsAsync(db, ct).ConfigureAwait(false);
            // A connection's temporary objects belong to its session's view only; without a session there is nobody to show them to.
            var local = !inMemory && session != null ? stamps.Where(x => x.SessionLocal).ToList() : [];
            var main = inMemory ? stamps.ToList() : stamps.Where(x => !x.SessionLocal).ToList();
            var mainMarkers = mainStore.GetMarkers(p.ProfileId, mainDb);
            var (mainChanged, mainRemoved) = Diff(mainMarkers, main, p.Full);
            var localDb = session != null ? SchemaCache.SessionDatabase(p.Database, session.Id) : null;
            var localMarkers = localDb != null && !inMemory ? _cache.Ephemeral.GetMarkers(p.ProfileId, localDb) : [];
            var (localChanged, localRemoved) = localDb != null && !inMemory ? Diff(localMarkers, local, p.Full) : ([], []);
            var wanted = mainChanged.Concat(localChanged).Select(c => c.Id).ToList();
            var details = wanted.Count == 0 ? new MetadataBundle([], [], [], []) : await provider.Metadata.GetDetailsAsync(db, wanted, ct).ConfigureAwait(false);
            (mainChanged, localChanged) = (Reread(mainChanged, details, mainMarkers), Reread(localChanged, details, localMarkers));
            // What the login could not read (Phase D4, Oracle): kept with the snapshot and shown, instead of failing the refresh.
            var notes = provider.Metadata.Notes(db).ToArray();
            // M6: where unqualified names resolve for this login. Only for the shared snapshot (a session's own view has
            // the same login); a failure keeps the engine's default instead of failing the refresh.
            string[]? searchPath = null;
            try { searchPath = await provider.Metadata.SearchPathAsync(db, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The last one read stays: one failed read must not move every unqualified name back to dbo / public.
                searchPath = mainStore.GetSnapshotRow(p.ProfileId, mainDb)?.SearchPath;
                _log.LogInformation("Metadata refresh {Profile}/{Db}: the search path could not be read: {Message}", p.ProfileId, p.Database, Logging.LogScrubber.Scrub(ex.Message));
            }
            // How the server reads names (MySQL / MariaDB: ANSI_QUOTES, lower_case_table_names): the same failure rule.
            NameRules? nameRules = null;
            try { nameRules = await provider.Metadata.NameRulesAsync(db, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                nameRules = mainStore.GetSnapshotRow(p.ProfileId, mainDb)?.NameRules;
                _log.LogInformation("Metadata refresh {Profile}/{Db}: how the server reads names could not be read: {Message}", p.ProfileId, p.Database, Logging.LogScrubber.Scrub(ex.Message));
            }
            var version = provider.ServerVersion(db);
            // Phase D5: what completion reads from the server itself (ClickHouse's functions), once per server version; the
            // provider bounds it, and a failure leaves completion without it instead of failing the refresh.
            try { await provider.Metadata.PrepareCompletionAsync(db, version, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogInformation("Metadata refresh {Profile}/{Db}: completion's server data could not be read: {Message}", p.ProfileId, p.Database, Logging.LogScrubber.Scrub(ex.Message));
            }
            if (lease != null) { await lease.DisposeAsync().ConfigureAwait(false); lease = null; }
            if (dedicated != null) { await dedicated.DisposeAsync().ConfigureAwait(false); dedicated = null; }
            if (conn != null) { var done = conn; conn = null; await done.Pool.ReturnAsync(done).ConfigureAwait(false); }

            // A session closed while this ran keeps nothing in memory (its view was dropped with it).
            if (session is { Closed: true }) { Interrupted(p, mainStore, mainDb, inMemory); return; }
            var status = SnapshotStatus.Fresh;
            lock (_publish)
            {
                // The profile's connection was re-pointed while this read the old one: nothing it read is kept.
                if (!inMemory && GenerationOf(p.ProfileId) != generation) { Superseded(p); return; }
                mainStore.ApplyRefresh(p.ProfileId, mainDb, p.Full, mainChanged, mainRemoved, Only(details, mainChanged), version, notes, searchPath, nameRules);
                // A tab of this file deferred its refresh while this one ran (DDL inside its transaction): the snapshot stays
                // Stale until that refresh runs, instead of this one calling it Fresh.
                // A pooled tab's transaction holds DDL of this database (H11): the same, until its COMMIT or ROLLBACK reads it.
                // Its current database, or one it left after the DDL (USE other inside the transaction, G#6): before, only
                // the current one counted, and a refresh of the database the DDL ran in called it Fresh.
                if (!inMemory && _sessions.All.Any(x => x.Profile.Id == p.ProfileId && !x.Closed && x.RefreshDeferred
                                                        && (owned || x.DefersRefreshOf(p.Database))))
                {
                    mainStore.SetStatus(p.ProfileId, mainDb, SnapshotStatus.Stale);
                    status = SnapshotStatus.Stale;
                }
                if (inMemory) _cache.InvalidateSession(p.ProfileId, p.Database, session!.Id);
                else if (p.Full) _cache.Invalidate(p.ProfileId, p.Database);
                else _cache.Refreshed(p.ProfileId, p.Database, mainChanged.Select(c => c.Id).ToArray(), mainRemoved);
                if (localDb != null && !inMemory)
                {
                    _cache.Ephemeral.ApplyRefresh(p.ProfileId, localDb, p.Full, localChanged, localRemoved, Only(details, localChanged), version);
                    _cache.InvalidateSession(p.ProfileId, p.Database, session!.Id);
                }
                if (!inMemory) _refreshedThisLaunch[Key(p.ProfileId, p.Database)] = 0;
            }
            _notifier.Notify("meta.updated", new MetaUpdatedEvent
            {
                ProfileId = p.ProfileId, Database = p.Database, Status = status, Changed = mainChanged.Count + mainRemoved.Count,
                ChangedIds = p.Full ? null : mainChanged.Select(c => c.Id).ToArray(), RemovedIds = p.Full ? null : mainRemoved.ToArray(), Full = p.Full,
                ElapsedMs = sw.Elapsed.TotalMilliseconds, SessionId = inMemory ? session!.Id : null, Notes = notes.Length > 0 ? notes : null,
                SearchPath = MetadataStore.BoundSearchPath(searchPath),
            });
            if (localChanged.Count + localRemoved.Count > 0)
                _notifier.Notify("meta.updated", new MetaUpdatedEvent
                {
                    ProfileId = p.ProfileId, Database = p.Database, Status = SnapshotStatus.Fresh, Changed = localChanged.Count + localRemoved.Count,
                    ChangedIds = localChanged.Select(c => c.Id).ToArray(), RemovedIds = localRemoved.ToArray(), ElapsedMs = sw.Elapsed.TotalMilliseconds, SessionId = session!.Id,
                    // The session's view resolves names on the same login's path (review-fix 2026-12-03: it was cleared).
                    SearchPath = MetadataStore.BoundSearchPath(searchPath),
                });
            _log.LogInformation("Metadata refresh {Profile}/{Db}: {Changed} changed, {Removed} removed in {Ms} ms", p.ProfileId, p.Database, mainChanged.Count, mainRemoved.Count, (int)sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            if (lease != null) await lease.DisposeAsync().ConfigureAwait(false);
            if (dedicated != null) await dedicated.DisposeAsync().ConfigureAwait(false);
            if (conn != null) await conn.Pool.ReturnAsync(conn).ConfigureAwait(false);
            _log.LogWarning("Metadata refresh failed for {Profile}/{Db}: {Message}", p.ProfileId, p.Database, Logging.LogScrubber.Scrub(ex.Message));
            if (session is { Closed: true }) { Interrupted(p, mainStore, mainDb, inMemory); return; }
            // As a run words it (DriverText). Scrubbed before it is stored (audit S3): the row outlives the log line and is sent with every snapshot.
            var why = Logging.LogScrubber.Scrub(DriverText.Of(provider, ex));
            lock (_publish)
            {
                // The old connection's failure is not the re-pointed profile's.
                if (!inMemory && GenerationOf(p.ProfileId) != generation) { Superseded(p); return; }
                mainStore.SetStatus(p.ProfileId, mainDb, SnapshotStatus.Error, why);
            }
            _notifier.Notify("meta.updated", new MetaUpdatedEvent
            {
                ProfileId = p.ProfileId, Database = p.Database, Status = SnapshotStatus.Error, Error = why, ElapsedMs = sw.Elapsed.TotalMilliseconds,
                SessionId = inMemory ? session!.Id : null,
            });
        }
    }

    /// <summary>
    /// A refresh that ends without a result because its session closed: a file database's shared row must not stay
    /// 'refreshing' — nothing would refresh that database again, on its own or when asked, until the engine restarts.
    /// An in-memory database's row went with its session.
    /// </summary>
    void Interrupted(RefreshParams p, MetadataStore mainStore, string mainDb, bool inMemory)
    {
        if (inMemory) return;
        try
        {
            if (mainStore.GetSnapshotRow(p.ProfileId, mainDb)?.Status != SnapshotStatus.Refreshing) return;
            mainStore.SetStatus(p.ProfileId, mainDb, SnapshotStatus.Stale);
            _notifier.Notify("meta.updated", new MetaUpdatedEvent { ProfileId = p.ProfileId, Database = p.Database, Status = SnapshotStatus.Stale });
        }
        catch (Exception ex) { _log.LogWarning("Metadata refresh of {Profile}/{Db}: could not clear its status: {Message}", p.ProfileId, p.Database, ex.Message); }
    }

    /// <summary>
    /// Reads <paramref name="database"/>'s metadata again for <paramref name="session"/> — its own view where it has one —
    /// and completes when that read (queued behind a running one) is done: null, or why the metadata is still not current.
    /// Grid editing decides a result set again after it (ExecutionService.RefreshMetadata).
    /// </summary>
    public Task<string?> RefreshedAsync(Session session, string database, CancellationToken ct) => RefreshedAsync(session, database, null, ct);

    /// <param name="changedAt">When the change to cover happened (see <see cref="Refresh(RefreshParams, long?)"/>).</param>
    public async Task<string?> RefreshedAsync(Session session, string database, long? changedAt, CancellationToken ct)
    {
        var sessionId = session.SessionOwned ? session.Id : null;
        Refresh(new RefreshParams { ProfileId = session.Profile.Id, Database = database, SessionId = sessionId }, changedAt);
        await WaitAsync(session.Profile.Id, database, sessionId).WaitAsync(ct).ConfigureAwait(false);
        var row = session.InMemory
            ? _cache.Ephemeral.GetSnapshotRow(session.Profile.Id, SchemaCache.SessionDatabase(database, session.Id))
            : _store.GetSnapshotRow(session.Profile.Id, database);
        return row?.Status switch
        {
            SnapshotStatus.Error => Logging.LogScrubber.Scrub(row.Error ?? "the metadata could not be read"),
            SnapshotStatus.Stale when session.RefreshDeferred => "it is read when the open transaction ends (commit or roll back, then run the query again)",
            // A pooled tab's open transaction: the read ran on another connection, which does not see that transaction's
            // uncommitted DDL (PostgreSQL, SQL Server). Not a final answer — so not settled, and the run after the commit
            // checks again — instead of "checked against freshly read metadata".
            _ when !session.SessionOwned && session.TxState != TxState.None =>
                "this tab's transaction is open and another connection does not see its uncommitted changes (commit or roll back, then run the query again)",
            _ => null,
        };
    }

    /// <summary>
    /// The markers and the columns are read by two statements: a table renamed or dropped between them has a marker and no
    /// columns, or parts that do not fit together (<see cref="MetadataBundle.ReadAgain"/>). That marker is not kept, so that the next
    /// refresh finds the table changed and reads it. It is asked once more only: parts that never fit are what this login may
    /// see of the table (MariaDB lists no index where one column is granted), and would be read at every refresh.
    /// </summary>
    /// <param name="before">The markers kept by the last refresh.</param>
    static List<ObjectStamp> Reread(List<ObjectStamp> changed, MetadataBundle details, Dictionary<long, long> before)
    {
        var read = details.Columns.Select(c => c.ObjectId).ToHashSet();
        bool Torn(ObjectStamp s) => details.ReadAgain?.Contains(s.Id) == true && !(before.TryGetValue(s.Id, out var kept) && kept == ~s.Marker);
        return [.. changed.Select(s => s.Kind == ObjectKind.Table && (!read.Contains(s.Id) || Torn(s)) ? s with { Marker = ~s.Marker } : s)];
    }

    static (List<ObjectStamp> Changed, List<long> Removed) Diff(Dictionary<long, long> markers, List<ObjectStamp> stamps, bool full)
    {
        if (full) markers = [];
        var seen = new HashSet<long>(stamps.Count);
        var changed = new List<ObjectStamp>();
        foreach (var s in stamps)
        {
            seen.Add(s.Id);
            if (!markers.TryGetValue(s.Id, out var m) || m != s.Marker) changed.Add(s);
        }
        return (changed, markers.Keys.Where(id => !seen.Contains(id)).ToList());
    }

    static MetadataBundle Only(MetadataBundle b, List<ObjectStamp> objects)
    {
        var ids = objects.Select(o => o.Id).ToHashSet();
        return new MetadataBundle(b.Columns.Where(c => ids.Contains(c.ObjectId)).ToList(), b.Params.Where(x => ids.Contains(x.ObjectId)).ToList(),
            b.Indexes.Where(i => ids.Contains(i.ObjectId)).ToList(), b.Fks.Where(f => ids.Contains(f.Parent)).ToList(),
            b.Members?.Where(m => ids.Contains(m.ObjectId)).ToList(), b.Notes?.Where(n => ids.Contains(n.ObjectId)).ToList(),
            b.Comments?.Where(n => ids.Contains(n.ObjectId)).ToList());
    }

    // ---- scoped reads for meta.objects / meta.objectDetails / meta.search (Phase D0d) ----

    public SnapObject[] Objects(ObjectsParams p)
    {
        // `"params": null` reaches here as null: an invalid request, not an internal error (review 2026-11-26).
        if (p is null) throw QuerithmException.Invalid("meta.objects needs its params.");
        CheckIds(p.Ids, MaxDetailIds, p.ProfileId, p.Database, p.SessionId);
        var scope = ScopeOf(p.ProfileId, p.SessionId);
        if (scope == null) return _store.Load(p.ProfileId, p.Database, p.Ids).Objects;
        var own = _cache.Ephemeral.Load(p.ProfileId, SchemaCache.SessionDatabase(p.Database, scope.Id), p.Ids).Objects;
        return scope.InMemory ? own : [.. _store.Load(p.ProfileId, p.Database, p.Ids).Objects, .. own];
    }

    /// <summary>meta.foreignKeys: the cached foreign keys declared on <see cref="ForeignKeysParams.Ids"/> (H12), with a session's own view's.</summary>
    public SnapFk[] ForeignKeys(ForeignKeysParams p)
    {
        if (p is null) throw QuerithmException.Invalid("meta.foreignKeys needs its params.");
        CheckIds(p.Ids, MaxDetailIds, p.ProfileId, p.Database, p.SessionId);
        var scope = ScopeOf(p.ProfileId, p.SessionId);
        if (scope == null) return _store.ForeignKeysOf(p.ProfileId, p.Database, p.Ids);
        var own = _cache.Ephemeral.ForeignKeysOf(p.ProfileId, SchemaCache.SessionDatabase(p.Database, scope.Id), p.Ids);
        return scope.InMemory ? own : [.. _store.ForeignKeysOf(p.ProfileId, p.Database, p.Ids), .. own];
    }

    /// <summary>meta.columns: the other columns asked for with it, at most.</summary>
    public const int MaxHaving = 100;
    const int MaxColumnMatches = 200, MaxPerName = 60;

    /// <summary>
    /// meta.columns: the columns whose names start with the letters typed, best first: of a table that has the others asked
    /// for, the name itself, a name that says whose it is (<c>order_no</c> of orders), then the one the fewest tables have.
    /// Read from the snapshot in memory, which is loaded first when it is not held.
    /// </summary>
    public ColumnMatch[] Columns(ColumnsParams p)
    {
        if (p is null) throw QuerithmException.Invalid("meta.columns needs its params.");
        CheckIds(p.Ids ?? [], MaxDetailIds, p.ProfileId, p.Database, p.SessionId);
        // One letter over every table is most of the schema: with an alias, or the tables named, none is needed.
        if (p.Prefix is not { Length: <= 256 } || (p.Prefix.Length == 0 && p.Alias == null && p.Ids is not { Length: > 0 }))
            throw QuerithmException.Invalid("meta.columns needs the first letters of a name (at most 256), an alias or the tables.");
        if (p.Alias is { Length: 0 or > 256 }) throw QuerithmException.Invalid("The alias must have 1 to 256 characters.");
        if (p.Having is { Length: > MaxHaving }) throw QuerithmException.Invalid($"At most {MaxHaving} other columns.");
        var limit = Math.Clamp(p.Limit ?? MaxColumnMatches, 1, MaxColumnMatches);
        if (_cache.Get(p.ProfileId, p.Database, p.SessionId) is not { } snap) return [];
        var ids = p.Ids is { Length: > 0 } ? p.Ids.ToHashSet() : null;
        var having = p.Having is { Length: > 0 } ? new HashSet<string>(p.Having.Where(n => n is { Length: > 0 and <= 256 }), StringComparer.OrdinalIgnoreCase) : null;
        // Every name once, with how many tables have it and the best of them only: a name may be in every table of the schema.
        var names = new Dictionary<string, SameName>(StringComparer.OrdinalIgnoreCase);
        foreach (var o in snap.Objects)
        {
            if (o.Kind is not (ObjectKind.Table or ObjectKind.View) || o.Columns is not { } columns) continue;
            bool? asked = null;
            var has = -1;
            foreach (var c in columns)
            {
                if (!c.Name.StartsWith(p.Prefix, StringComparison.OrdinalIgnoreCase)) continue;
                if (!names.TryGetValue(c.Name, out var same)) names.Add(c.Name, same = new SameName());
                same.Tables++;
                if (!(asked ??= (ids == null || ids.Contains(o.Id)) && (p.Alias == null || HasWordWith(o.Name, p.Alias[0])))) continue;
                if (has < 0) has = having == null ? 0 : columns.Count(x => having.Contains(x.Name));
                same.Add(o, c, new MatchRank(-has, SaysWhose(c.Name, o.Name) ? 0 : 1, o.Kind == ObjectKind.Table ? 0 : 1, o.Name));
            }
        }
        return names.SelectMany(n => n.Value.Best.UnorderedItems.Select(m => (m.Element.Table, m.Element.Column, Rank: m.Priority, n.Value.Tables)))
            .OrderBy(m => m.Rank.Having).ThenBy(m => m.Column.Name.Length == p.Prefix.Length ? 0 : 1).ThenBy(m => m.Rank.Own).ThenBy(m => m.Tables)
            .ThenBy(m => m.Column.Name.Length).ThenBy(m => m.Rank)
            .Take(limit).Select(m => new ColumnMatch { ObjectId = m.Table.Id, Column = m.Column, Tables = m.Tables, Having = -m.Rank.Having }).ToArray();
    }

    /// <summary>The tables with a column of one name: how many, and the best <see cref="MaxPerName"/>.</summary>
    sealed class SameName
    {
        public int Tables;
        /// <summary>The worst one first, to make room.</summary>
        public readonly PriorityQueue<(SnapObject Table, SnapColumn Column), MatchRank> Best = new(Comparer<MatchRank>.Create((a, b) => b.CompareTo(a)));

        public void Add(SnapObject table, SnapColumn column, MatchRank rank)
        {
            if (Best.Count < MaxPerName) Best.Enqueue((table, column), rank);
            else if (Best.TryPeek(out _, out var worst) && rank.CompareTo(worst) < 0) Best.DequeueEnqueue((table, column), rank);
        }
    }

    /// <summary>Which of two tables with a column of one name is meant, the lower one first.</summary>
    readonly record struct MatchRank(int Having, int Own, int Kind, string Table) : IComparable<MatchRank>
    {
        public int CompareTo(MatchRank o) =>
            Having != o.Having ? Having.CompareTo(o.Having) : Own != o.Own ? Own.CompareTo(o.Own) : Kind != o.Kind ? Kind.CompareTo(o.Kind)
            : Table.Length != o.Table.Length ? Table.Length.CompareTo(o.Table.Length) : string.CompareOrdinal(Table, o.Table);
    }

    /// <summary>A word of the name (<c>order_items</c>, <c>OrderItems</c>) starts with the letter.</summary>
    static bool HasWordWith(string name, char letter)
    {
        for (var i = 0; i < name.Length; i++)
            if (char.ToLowerInvariant(name[i]) == char.ToLowerInvariant(letter) && (i == 0 || !char.IsLetterOrDigit(name[i - 1]) || (char.IsUpper(name[i]) && !char.IsUpper(name[i - 1])))) return true;
        return false;
    }

    /// <summary>The column's first word is the table's name or its last word, singular or plural: <c>order_no</c>, <c>OrderNo</c>.</summary>
    static bool SaysWhose(string column, string table)
    {
        var end = 1;
        while (end < column.Length && char.IsLetterOrDigit(column[end]) && (!char.IsUpper(column[end]) || char.IsUpper(column[end - 1]))) end++;
        if (end < 3 || end >= column.Length) return false;
        bool Is(int from) => string.Compare(table, from, column, 0, end, StringComparison.OrdinalIgnoreCase) == 0 && table.Length - from - end is >= 0 and <= 2;
        return Is(0) || Is(table.LastIndexOf('_') + 1);
    }

    public ObjectDetails Details(ObjectDetailsParams p)
    {
        var scope = ScopeOf(p.ProfileId, p.SessionId);
        if (scope == null) return _store.Details(p.ProfileId, p.Database, p.ObjectId);
        var ownDb = SchemaCache.SessionDatabase(p.Database, scope.Id);
        if (scope.InMemory || _cache.Ephemeral.GetMarkers(p.ProfileId, ownDb).ContainsKey(p.ObjectId)) return _cache.Ephemeral.Details(p.ProfileId, ownDb, p.ObjectId);
        return _store.Details(p.ProfileId, p.Database, p.ObjectId);
    }

    public ObjectRef[] Search(SearchParams p)
    {
        var limit = p.Limit ?? 200;
        var scope = ScopeOf(p.ProfileId, p.SessionId);
        if (scope == null) return _store.Search(p.ProfileId, p.Database, p.Text, p.Kinds, limit);
        var own = _cache.Ephemeral.Search(p.ProfileId, SchemaCache.SessionDatabase(p.Database, scope.Id), p.Text, p.Kinds, limit)
            .Select(o => o with { Database = p.Database }).ToArray();
        return scope.InMemory ? own : [.. own, .. _store.Search(p.ProfileId, p.Database, p.Text, p.Kinds, limit).Take(Math.Max(0, limit - own.Length))];
    }

    /// <summary>
    /// The profile's connection now goes elsewhere (another server, file, engine, login or tunnel): everything read
    /// through the old one goes, so the profile shows what a new one would (nothing until it refreshes), never the old
    /// server's objects. A refresh still reading the old connection writes nothing (no wait here: it ends by itself).
    /// Open explorers read the empty snapshot again.
    /// </summary>
    public void ForgetConnection(string profileId)
    {
        string[] databases;
        lock (_publish)
        {
            _generation.AddOrUpdate(profileId, 1, (_, g) => g + 1);
            databases = _store.KnownDatabases(profileId);
            _store.ForgetProfile(profileId);
            foreach (var key in _refreshedThisLaunch.Keys.Where(k => k.StartsWith(profileId + "|", StringComparison.Ordinal)).ToList()) _refreshedThisLaunch.TryRemove(key, out _);
            _cache.InvalidateProfile(profileId);
        }
        foreach (var db in databases)
            _notifier.Notify("meta.updated", new MetaUpdatedEvent { ProfileId = profileId, Database = db, Status = SnapshotStatus.Empty, Full = true });
    }

    /// <summary>
    /// A refresh begun before <see cref="ForgetConnection"/> read the old connection: it keeps nothing, and the row it
    /// marked refreshing goes (its database shows empty, as the forget left it). Called under <see cref="_publish"/>.
    /// </summary>
    void Superseded(RefreshParams p)
    {
        if (_store.GetSnapshotRow(p.ProfileId, p.Database)?.Status == SnapshotStatus.Refreshing) _store.Forget(p.ProfileId, p.Database);
        _notifier.Notify("meta.updated", new MetaUpdatedEvent { ProfileId = p.ProfileId, Database = p.Database, Status = SnapshotStatus.Empty, Full = true });
    }

    /// <summary>
    /// Before a profile is deleted: lets running refreshes finish (so none writes rows after the delete) and drops the
    /// in-memory snapshots and per-launch markers.
    /// </summary>
    public async Task ForgetProfileAsync(string profileId)
    {
        var prefix = profileId + "|";
        foreach (var (key, job) in _running.Where(kv => kv.Key.StartsWith(prefix, StringComparison.Ordinal)).ToList())
        {
            try { await job.Task.ConfigureAwait(false); } catch { /* RunAsync reports its own failures */ }
            _running.TryRemove(key, out _);
        }
        foreach (var key in _refreshedThisLaunch.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList()) _refreshedThisLaunch.TryRemove(key, out _);
        _cache.InvalidateProfile(profileId);
    }

    /// <summary>
    /// The running refresh of the database — of a session-owned session's own view when <paramref name="sessionId"/> has
    /// one (an in-memory database, temporary tables), as <see cref="Refresh"/> scopes it.
    /// </summary>
    public Task WaitAsync(string profileId, string database, string? sessionId = null)
    {
        var p = new RefreshParams { ProfileId = profileId, Database = database, SessionId = sessionId != null && ScopeOf(profileId, sessionId) != null ? sessionId : null };
        return _running.TryGetValue(JobKey(p), out var j) ? j.Task : Task.CompletedTask;
    }
}
