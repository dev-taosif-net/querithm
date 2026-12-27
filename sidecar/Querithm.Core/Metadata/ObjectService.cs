using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core.Sessions;

namespace Querithm.Core.Metadata;

/// <summary>Server-side object operations on a session: definitions, dependencies, scripting, capabilities (§10). Plans run as executions (§11).</summary>
public sealed class ObjectService(SessionManager sessions, MetadataService metadata)
{
    readonly ConcurrentDictionary<string, Capabilities> _caps = new();

    /// <summary>
    /// Runs <paramref name="work"/> on a connection of the session. The work gets the token for its driver calls
    /// (<see cref="DriverToken"/>): on TiDB a cancel or deadline stops its statement through the provider first, so the
    /// tab's pinned connection — and the transaction open on it — is kept (Phase D7).
    /// </summary>
    async Task<T> WithConnectionAsync<T>(Session s, Func<PhysicalConnection, CancellationToken, Task<T>> work, CancellationToken ct, string? database = null, bool lockHeld = false)
    {
        if (s.SessionOwned)
        {
            // Phase D0d: the session's own connection only — never a pool connection, and after its execution.
            if (database != null && !string.Equals(database, s.Database, StringComparison.Ordinal))
                throw new QuerithmException("unsupported", "This connection reaches one database; open the other one in a tab of its own.");
            await using var lease = await sessions.LeaseAsync(s, ct, lockHeld).ConfigureAwait(false);
            // The lease's token: closing the tab stops the read too, or the close waited for it (up to CloseWaitLimit).
            await using var leased = DriverToken.For(s.Provider, lease.Conn.Db, lease.Token);
            // Ended before PinnedReadAsync reads the state again after a stopped read: no stop meets that read.
            return await sessions.PinnedReadAsync(s, lease.Conn, () => leased.RunAndEnd(dct => work(lease.Conn, dct)), lease.Token, lockHeld: true).ConfigureAwait(false);
        }
        if (database != null && !string.Equals(database, s.Database, StringComparison.Ordinal) && s.PinnedForReads == null)
        {
            // Object in another database of the same server: use a pool connection for that database.
            var pool = sessions.PoolFor(s.Profile, s.Provider, database);
            var c = await pool.BorrowAsync(database, null, ct).ConfigureAwait(false);
            try
            {
                await using var stuck = StuckReadClose.Arm(s.Provider, c.Db, StopGrace, ct);
                await using var other = DriverToken.For(s.Provider, c.Db, ct);
                return await other.Run(work(c, other.Token)).ConfigureAwait(false);
            }
            finally { await pool.ReturnAsync(c).ConfigureAwait(false); }
        }
        if (s.Provider.Traits.CancelsOnlyThroughProvider)
        {
            // TiDB: a read on the tab's pinned connection holds the tab until its stop and what follows it are over (LeaseAsync).
            await using var lease = await sessions.LeaseAsync(s, ct, lockHeld).ConfigureAwait(false);
            // The lease's token: closing the tab stops the read too, or the close waited for it (up to CloseWaitLimit).
            await using var leased = DriverToken.For(s.Provider, lease.Conn.Db, lease.Token);
            return await sessions.PinnedReadAsync(s, lease.Conn, () => leased.RunAndEnd(dct => work(lease.Conn, dct)), lease.Token, lockHeld: true).ConfigureAwait(false);
        }
        var (conn, borrowed) = await sessions.AcquireAsync(s, null, ct, helper: true).ConfigureAwait(false);
        try
        {
            await using var driver = DriverToken.For(s.Provider, conn.Db, ct);
            // On the pinned connection the token ends before PinnedReadAsync's state read after a stopped read.
            if (!borrowed) return await sessions.PinnedReadAsync(s, conn, () => driver.RunAndEnd(dct => work(conn, dct)), ct, lockHeld).ConfigureAwait(false); // the user's transaction lives there
            await using var stuck = StuckReadClose.Arm(s.Provider, conn.Db, StopGrace, ct);
            return await driver.Run(work(conn, driver.Token)).ConfigureAwait(false);
        }
        finally { await sessions.ReleaseAsync(s, conn, borrowed).ConfigureAwait(false); }
    }

    /// <summary>
    /// How long a cancelled catalog read may take to stop before its borrowed connection is closed under it (<see cref="StuckReadClose"/>), so the
    /// read fails and the pool discards the connection instead of the slot staying taken. Never a pinned or session-owned
    /// connection: the user's transaction or database lives there (the RPC still answers at its deadline). Settable for tests.
    /// </summary>
    internal TimeSpan StopGrace { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// A script read by a library that takes no token (SMO), on a connection of its own (<see cref="IObjectScripter.NeedsOwnConnection"/>): a
    /// cancel is answered at once, and what the library still does goes on behind it until its scripter stopped it or the
    /// server answered. It holds no connection of the pool and none of the tab's meanwhile, and nobody closes the
    /// connection under it: SqlClient's Close would wait for the same answer.
    /// </summary>
    async Task<T> OnOwnConnectionAsync<T>(Session s, string? database, Func<System.Data.Common.DbConnection, CancellationToken, Task<T>> work, CancellationToken ct)
    {
        var c = await sessions.OpenForReadAsync(s, database, ct).ConfigureAwait(false);
        var running = Task.Run(() => work(c, ct));
        // Its end is what the connection waits for; the wait of the caller below has the caller's token.
        _ = running.ContinueWith(async t =>
        {
            _ = t.Exception; // the caller saw it, or was cancelled and is gone
            try { await c.DisposeAsync().ConfigureAwait(false); }
            catch { /* already broken */ }
        }, TaskScheduler.Default);
        return await running.WaitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Runs <paramref name="work"/> on a connection of the session, on <paramref name="database"/> when it is another one.</summary>
    public Task<T> OnConnectionAsync<T>(string sessionId, string? database, Func<System.Data.Common.DbConnection, Task<T>> work, CancellationToken ct) =>
        OnConnectionAsync(sessionId, database, (c, _) => work(c), ct);

    /// <summary>The same, with the token for the work's driver calls (see <see cref="WithConnectionAsync{T}"/>).</summary>
    public Task<T> OnConnectionAsync<T>(string sessionId, string? database, Func<System.Data.Common.DbConnection, CancellationToken, Task<T>> work, CancellationToken ct)
    {
        var s = sessions.Get(sessionId);
        if (database != null && s.PinnedForReads != null && !s.SessionOwned && !string.Equals(database, s.Database, StringComparison.Ordinal))
            throw new QuerithmException("txOpen", "The session has an open transaction on another database. Commit or roll it back first.");
        return WithConnectionAsync(s, (c, dct) => work(c.Db, dct), ct, database);
    }

    public static string Hash(string definition)
    {
        // Line endings and trailing whitespace differ between catalog output and editors; hash the normalized text.
        var normalized = string.Join("\n", definition.Replace("\r\n", "\n").Split('\n').Select(l => l.TrimEnd())).Trim();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..32].ToLowerInvariant();
    }

    public async Task<DefinitionResult> DefinitionAsync(DefinitionParams p, CancellationToken ct)
    {
        var s = sessions.Get(p.SessionId);
        var def = await WithConnectionAsync(s, (c, dct) => s.Provider.Metadata.GetDefinitionAsync(c.Db, p.Object, dct), ct, p.Object.Database).ConfigureAwait(false)
                  ?? throw new QuerithmException("noDefinition", $"No definition is available for {p.Object.Schema}.{p.Object.Name}: it may be encrypted, not visible to this login (VIEW DEFINITION), or not a module.");
        if (p.Object.ObjectId is { } oid && (p.Object.Database ?? s.Database) is { } db)
            metadata.Store.CacheDefinition(s.Profile.Id, db, oid, p.Object.Schema, p.Object.Name, def);
        return new DefinitionResult { Sql = def, DefinitionHash = Hash(def), ObjectId = p.Object.ObjectId };
    }

    /// <summary>Definition rewritten for editing: CREATE OR ALTER / CREATE OR REPLACE (§10 Open for edit).</summary>
    public async Task<DefinitionResult> EditableDefinitionAsync(DefinitionParams p, CancellationToken ct)
    {
        var s = sessions.Get(p.SessionId);
        var def = await DefinitionAsync(p, ct).ConfigureAwait(false);
        var caps = await CapabilitiesAsync(new SessionRef { SessionId = s.Id }, ct).ConfigureAwait(false);
        return def with { Sql = s.Provider.Metadata.ToEditableScript(def.Sql, caps) };
    }

    public async Task<Dependency[]> DependenciesAsync(DefinitionParams p, CancellationToken ct)
    {
        var s = sessions.Get(p.SessionId);
        return await WithConnectionAsync(s, (c, dct) => s.Provider.Metadata.GetDependenciesAsync(c.Db, p.Object, dct), ct, p.Object.Database).ConfigureAwait(false);
    }

    public async Task<SqlText> ScriptAsync(ScriptParams p, CancellationToken ct)
    {
        var s = sessions.Get(p.SessionId);
        if (p.Arguments is { } args)
        {
            if (p.Kind != ScriptKind.Execute) throw QuerithmException.Invalid("Values are only taken for EXECUTE.");
            if (args.Length > 1000 || args.Any(a => a.Name.Length is 0 or > 256 || (a.Value.Text?.Length ?? 0) > 1_000_000))
                throw QuerithmException.Invalid("Too many or too long Execute values.");
        }
        string sql;
        try
        {
            // A tab with an open transaction reads on its own connection: only there is a table that the transaction made.
            sql = p.Arguments == null && s.PinnedForReads == null && !s.SessionOwned && s.Provider.Scripter.NeedsOwnConnection(p.Object, p.Kind)
                ? await OnOwnConnectionAsync(s, p.Object.Database ?? s.Database, (c, dct) => s.Provider.Scripter.ScriptAsync(c, p.Object, p.Kind, p.WithBody, dct), ct).ConfigureAwait(false)
                : await WithConnectionAsync(s, (c, dct) => p.Arguments is { } a
                    ? s.Provider.Scripter.ScriptExecuteAsync(c.Db, p.Object, a, dct)
                    : s.Provider.Scripter.ScriptAsync(c.Db, p.Object, p.Kind, p.WithBody, dct), ct, p.Object.Database).ConfigureAwait(false);
        }
        catch (ArgumentException ex) when (p.Arguments != null)
        {
            // A value the parameter's type cannot take: said as invalid input, before any tab opens.
            throw QuerithmException.Invalid(ex.Message);
        }
        return new SqlText { Sql = sql };
    }

    public async Task<RowCount[]> RowCountsAsync(RowCountsParams p, CancellationToken ct)
    {
        if (p is null || string.IsNullOrEmpty(p.SessionId)) throw QuerithmException.Invalid("meta.rowCounts needs its params and a sessionId.");
        MetadataService.CheckIds(p.ObjectIds, p.SessionId, p.Database);
        var s = sessions.Get(p.SessionId);
        if (p.ObjectIds.Length == 0) return [];
        return await WithConnectionAsync(s, (c, dct) => s.Provider.Metadata.GetRowCountsAsync(c.Db, p.ObjectIds, dct), ct, p.Database).ConfigureAwait(false);
    }

    public async Task<DatabaseInfo[]> DatabasesAsync(SessionRef p, CancellationToken ct)
    {
        var s = sessions.Get(p.SessionId);
        return await WithConnectionAsync(s, (c, dct) => s.Provider.ListDatabasesAsync(c.Db, dct), ct).ConfigureAwait(false);
    }

    public const int MaxLinkedNameLength = 256;
    public const int MaxLinkedTables = 5_000;

    static string CheckSessionId(string? sessionId, string method)
    {
        if (string.IsNullOrEmpty(sessionId) || sessionId.Length > LanguageService.MaxNameLength || sessionId.Contains('\0'))
            throw QuerithmException.Invalid($"{method} needs a valid sessionId (1–{LanguageService.MaxNameLength} characters).");
        return sessionId;
    }

    static string ValidLinkedName(string? value, string field)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaxLinkedNameLength || value.Contains('\0'))
            throw QuerithmException.Invalid($"{field} must be 1–{MaxLinkedNameLength} non-empty characters.");
        return value;
    }

    static string? ValidOptionalLinkedName(string? value, string field)
    {
        if (value is null) return null;
        if (value.Length > MaxLinkedNameLength || value.Contains('\0'))
            throw QuerithmException.Invalid($"{field} must be at most {MaxLinkedNameLength} characters.");
        return value;
    }

    static string? Scrub(string? text) => text is null ? null : Logging.LogScrubber.Scrub(text);

    static ILinkedServerProvider RequireLinkedServers(Session s) =>
        s.Provider.LinkedServers ?? throw new QuerithmException("unsupported", $"{s.Provider.Traits.Name} does not list linked or external servers.");

    async Task<T> RunLinkedAsync<T>(Session s, Func<ILinkedServerProvider, System.Data.Common.DbConnection, Task<T>> work, CancellationToken ct)
    {
        var provider = RequireLinkedServers(s);
        try
        {
            return await WithConnectionAsync(s, (c, _) => work(provider, c.Db), ct).ConfigureAwait(false);
        }
        catch (NotSupportedException ex)
        {
            throw new QuerithmException("unsupported", ex.Message);
        }
    }

    public async Task<LinkedServersResult> LinkedServersAsync(SessionRef p, CancellationToken ct)
    {
        var sessionId = CheckSessionId(p?.SessionId, "meta.linkedServers");
        var s = sessions.Get(sessionId);
        var res = await RunLinkedAsync(s, (lp, db) => lp.ListServersAsync(db, ct), ct).ConfigureAwait(false);
        return new LinkedServersResult
        {
            Servers = (res.Servers ?? []).Select(x => x with
            {
                Product = Scrub(x.Product), Provider = Scrub(x.Provider),
                DataSource = Scrub(x.DataSource), Catalog = Scrub(x.Catalog), Note = Scrub(x.Note),
            }).ToArray(),
            Note = Scrub(res.Note),
        };
    }

    public async Task<LinkedCatalogInfo[]> LinkedCatalogsAsync(LinkedServerRef p, CancellationToken ct)
    {
        var sessionId = CheckSessionId(p?.SessionId, "meta.linkedCatalogs");
        var serverName = ValidLinkedName(p!.ServerName, "serverName");
        var s = sessions.Get(sessionId);
        var res = await RunLinkedAsync(s, (lp, db) => lp.ListCatalogsAsync(db, serverName, ct), ct).ConfigureAwait(false);
        return (res ?? []).Select(x => x with { Description = Scrub(x.Description) }).ToArray();
    }

    public async Task<LinkedTablesResult> LinkedTablesAsync(LinkedTablesParams p, CancellationToken ct)
    {
        var sessionId = CheckSessionId(p?.SessionId, "meta.linkedTables");
        var serverName = ValidLinkedName(p!.ServerName, "serverName");
        var catalog = ValidOptionalLinkedName(p.Catalog, "catalog");
        var limit = p.Limit is null ? MaxLinkedTables : p.Limit.Value is > 0 and <= MaxLinkedTables ? p.Limit.Value
            : throw QuerithmException.Invalid($"limit must be between 1 and {MaxLinkedTables:N0}.");
        var s = sessions.Get(sessionId);
        var res = await RunLinkedAsync(s, (lp, db) => lp.ListTablesAsync(db, serverName, catalog, limit, ct), ct).ConfigureAwait(false);
        var rawTables = res.Tables ?? [];
        var truncated = res.Truncated || rawTables.Length > limit;
        var tables = rawTables.Length > limit ? rawTables[..limit] : rawTables;
        return new LinkedTablesResult { Tables = tables, Truncated = truncated, Note = Scrub(res.Note) };
    }

    public async Task<LinkedTestResult> TestLinkedServerAsync(LinkedServerRef p, CancellationToken ct)
    {
        var sessionId = CheckSessionId(p?.SessionId, "meta.testLinkedServer");
        var serverName = ValidLinkedName(p!.ServerName, "serverName");
        var s = sessions.Get(sessionId);
        var res = await RunLinkedAsync(s, (lp, db) => lp.TestAsync(db, serverName, ct), ct).ConfigureAwait(false);
        return res with { Error = Scrub(res.Error) };
    }

    /// <summary>
    /// What the session's server supports. <paramref name="fresh"/> reads it from the server also when it is known: the
    /// window asks when it connects and when the user refreshes the server, after a GRANT for example.
    /// </summary>
    public async Task<Capabilities> CapabilitiesAsync(SessionRef p, CancellationToken ct, bool fresh = false)
    {
        var s = sessions.Get(p.SessionId);
        // Capabilities depend on the product, version, permissions and access mode: a new credential epoch (secret, profile
        // edit, disconnect, a changed file grant) reads them again (Phase D0a).
        var key = $"{s.Profile.Id}|{s.Database}|{sessions.CredentialEpoch(s.Profile.Id)}";
        if (!fresh && _caps.TryGetValue(key, out var cached)) return cached;
        var caps = await WithConnectionAsync(s, async (c, dct) =>
        {
            var basic = await s.Provider.GetCapabilitiesAsync(c.Db, dct).ConfigureAwait(false);
            if (s.Provider.Trace is { } trace) basic = basic with { Trace = await trace.CheckAsync(c.Db, dct).ConfigureAwait(false) };
            if (s.Provider.Debugger is { } dbg) basic = basic with { Debugger = await dbg.CheckAsync(c.Db, dct).ConfigureAwait(false) };
            return FeatureGuard.Apply(s.Provider, basic with { Product = basic.Product ?? s.Provider.Product(c.Db) });
        }, ct).ConfigureAwait(false);
        _caps[key] = caps;
        return caps;
    }

    public void InvalidateCapabilities() => _caps.Clear();
}

/// <summary>
/// lang.*: routes to the dialect service; CPU-bound work runs off the RPC reader thread. <paramref name="tier2Deadline"/>
/// overrides <see cref="Tier2Deadline"/> (tests).
/// </summary>
public sealed class LanguageService(ProviderRegistry providers, ISchemaSource schema, TimeSpan? tier2Deadline = null)
{
    IDialectService For(Dialect d) =>
        providers.ForDialect(d)?.Language ?? throw QuerithmException.Invalid($"No language service for dialect '{d}'.");

    /// <summary>Phase D0d: completion sees the tab's own view (an in-memory database, temporary tables).</summary>
    ISchemaSource For(string? sessionId) => sessionId != null && schema is SchemaCache cache ? new ScopedSchemaSource(cache, sessionId) : schema;

    readonly ConcurrentDictionary<string, CancellationTokenSource> _completing = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<string, CancellationTokenSource> _signing = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<string, CancellationTokenSource> _checking = new(StringComparer.Ordinal);

    /// <summary>
    /// The longest a tier-2 answer may take (§9). Tier 1 answered within milliseconds; an answer this late is for a word
    /// typed long ago, so the work is ended instead of holding a pool thread.
    /// </summary>
    public static readonly TimeSpan Tier2Deadline = TimeSpan.FromSeconds(3);

    public Task<CompletionItem[]> CompleteAsync(CompleteParams p)
    {
        // RPC boundary (§13 rule 7): the document id keys the parse caches and the text is parsed on every request.
        CheckDocument(p.DocId, p.Text, p.Offset);
        CheckNames(p.ProfileId, p.Database, p.SessionId, p.Schema);
        return Latest(_completing, p.DocId, ct => CompletionFilter.Apply(For(p.Dialect).Complete(p, For(p.SessionId), ct), p.Text, p.Offset, ct));
    }

    /// <summary>The largest document completion parses (16 million UTF-16 characters, beyond any script an editor tab holds).</summary>
    public const int MaxCompletionText = 16_000_000;

    /// <summary>The longest profile id, database, session id or schema name lang.* accepts: they key caches; real ones are far shorter.</summary>
    public const int MaxNameLength = 1024;

    public Task<Diagnostic[]> DiagnosticsAsync(DiagnosticsParams p)
    {
        CheckDocument(p.DocId, p.Text, null);
        return Tracked(p.DocId, () => For(p.Dialect).Diagnostics(p));
    }

    /// <summary>
    /// lang.check (completion Phase 2 slice 5): the newest request of a document cancels the one before it and ends at the
    /// deadline, as completion's. It reads the snapshots in memory alone: it never starts a load, nor waits for one.
    /// </summary>
    public Task<CheckResult> CheckAsync(CheckParams p)
    {
        CheckDocument(p.DocId, p.Text, p.Offset);
        CheckNames(p.ProfileId, p.Database, p.SessionId, p.Schema);
        if (p.From is { } from && (from < 0 || from > p.Text.Length) || p.To is { } to && (to < (p.From ?? 0) || to > p.Text.Length))
            throw QuerithmException.Invalid("The range in view is outside the document.");
        return Latest(_checking, p.DocId, ct => For(p.Dialect).Check(p, schema is SchemaCache cache ? new HeldSchemaSource(cache, p.SessionId) : schema, ct));
    }

    public Task<FormatResult> FormatAsync(FormatParams p)
    {
        CheckText(p.Text); // §13 rule 13 (A#9): before, lang.format took text of any length
        return Task.Run(() => For(p.Dialect).Format(p));
    }

    public Task<SignatureHelp> SignatureAsync(SignatureParams p)
    {
        CheckDocument(p.DocId, p.Text, p.Offset);
        CheckNames(p.ProfileId, p.Database, p.SessionId, p.Schema);
        return Latest(_signing, p.DocId, ct => For(p.Dialect).Signature(p, For(p.SessionId), ct));
    }

    public Task<FoldingRange[]> FoldingAsync(FoldingParams p)
    {
        CheckDocument(p.DocId, p.Text, null);
        return Tracked(p.DocId, () => For(p.Dialect).Folding(p));
    }

    /// <summary>
    /// Runs <paramref name="work"/> as the document's newest request of its kind: one already running for the document
    /// is cancelled (the webview asks again on every word typed after its debounce, and only the newest answer is shown),
    /// and this one ends at <see cref="Tier2Deadline"/>. A cancelled request fails with code "cancelled", which the
    /// webview ignores without caching anything for the word.
    /// </summary>
    async Task<T> Latest<T>(ConcurrentDictionary<string, CancellationTokenSource> running, string docId, Func<CancellationToken, T> work)
    {
        var cts = new CancellationTokenSource(tier2Deadline ?? Tier2Deadline);
        running.AddOrUpdate(docId, cts, (_, older) =>
        {
            try { older.Cancel(); } catch (ObjectDisposedException) { /* it finished meanwhile */ }
            return cts;
        });
        try
        {
            return await Task.Run(() =>
            {
                SchemaCache.Request.Value = cts.Token; // ends the wait for a schema still loading, with the request
                return work(cts.Token);
            }, cts.Token).ConfigureAwait(false);
        }
        finally
        {
            running.TryRemove(new KeyValuePair<string, CancellationTokenSource>(docId, cts));
            cts.Dispose();
            // Forgotten while this ran: whatever it cached for the document after the forget goes now (Gemini review
            // 2026-11-26: a cancel is only a request, and the work could store the closed tab's text after it).
            ForgetIfForgotten(docId);
        }
    }

    /// <summary>
    /// Diagnostics and folding of a document, counted while they run so a lang.forget meanwhile is honoured (memory audit
    /// 2026-11-27 N-S3: a diagnostics parse still running when the tab closed cached the closed tab's tree after the
    /// forget). Not cancelled by a newer request: the dialect services take no token for them (CPU work only, bounded by
    /// the document size limit), and the webview shows every answer it asked for.
    /// </summary>
    async Task<T> Tracked<T>(string docId, Func<T> work)
    {
        _plain.AddOrUpdate(docId, 1, (_, n) => n + 1);
        try { return await Task.Run(work).ConfigureAwait(false); }
        finally
        {
            while (true)
            {
                if (!_plain.TryGetValue(docId, out var n)) break;
                if (n <= 1 ? _plain.TryRemove(new KeyValuePair<string, int>(docId, n)) : _plain.TryUpdate(docId, n - 1, n)) break;
            }
            ForgetIfForgotten(docId);
        }
    }

    /// <summary>Diagnostics and folding requests running per document (see <see cref="Tracked{T}"/>).</summary>
    readonly ConcurrentDictionary<string, int> _plain = new(StringComparer.Ordinal);

    bool Running(string docId) => _completing.ContainsKey(docId) || _signing.ContainsKey(docId) || _checking.ContainsKey(docId) || _plain.ContainsKey(docId);

    /// <summary>The last request of a document forgotten while it ran forgets the document again once it is done.</summary>
    void ForgetIfForgotten(string docId)
    {
        if (_forgotten.ContainsKey(docId) && !Running(docId) && _forgotten.TryRemove(docId, out _))
            ForgetEngines(docId);
    }

    readonly ConcurrentDictionary<string, byte> _forgotten = new(StringComparer.Ordinal);

    void ForgetEngines(string docId)
    {
        foreach (var language in providers.All.Select(p => p.Language).Distinct()) language.Forget(docId);
    }

    static void CheckDocument(string? docId, string? text, int? offset)
    {
        if (string.IsNullOrEmpty(docId) || docId.Length > MaxDocIdLength) throw QuerithmException.Invalid($"docId must be 1–{MaxDocIdLength} characters.");
        if (text is null || text.Length > MaxCompletionText) throw QuerithmException.Invalid($"The editor services read documents of up to {MaxCompletionText:N0} characters.");
        if (offset is { } o && (o < 0 || o > text.Length)) throw QuerithmException.Invalid("The cursor offset is outside the document.");
    }

    internal static void CheckNames(params string?[] names)
    {
        foreach (var n in names)
            if (n is { Length: > MaxNameLength }) throw QuerithmException.Invalid($"Names are at most {MaxNameLength} characters.");
    }

    /// <summary>Text-only calls (lang.format, lang.classify): no document id, the same size bound as the others.</summary>
    static void CheckText(string? text)
    {
        if (text is null || text.Length > MaxCompletionText) throw QuerithmException.Invalid($"The editor services read documents of up to {MaxCompletionText:N0} characters.");
    }

    public Task<Classification> ClassifyAsync(ClassifyParams p)
    {
        CheckText(p.Text); // §13 rule 13 (A#9)
        return Task.Run(() => For(p.Dialect).Classify(p.Text));
    }

    /// <summary>M12, lang.forget: every engine's caches for the document, since a tab's dialect follows its connection.</summary>
    public void Forget(string docId)
    {
        if (string.IsNullOrEmpty(docId) || docId.Length > MaxDocIdLength) throw QuerithmException.Invalid($"docId must be 1–{MaxDocIdLength} characters.");
        // A request still running for the closed document stops first: it ran on to its deadline, then cached the document
        // again after the forget (review 2026-11-26).
        foreach (var running in new[] { _completing, _signing, _checking })
            if (running.TryGetValue(docId, out var cts))
            {
                _forgotten[docId] = 0; // the request's own end forgets the document again
                try { cts.Cancel(); } catch (ObjectDisposedException) { /* it finished meanwhile */ }
            }
        if (_plain.ContainsKey(docId)) _forgotten[docId] = 0; // diagnostics or folding: not cancellable, forgotten at its end
        ForgetEngines(docId);
        // Every request ended meanwhile (before it saw the mark): nothing is left to forget the document later.
        if (!Running(docId)) _forgotten.TryRemove(docId, out _);
    }

    /// <summary>A webview model key (a tab id, or a notebook id and cell id); far longer is not a document id.</summary>
    public const int MaxDocIdLength = 512;
}
