using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Querithm.Contract;
using Querithm.Core;
using Querithm.Core.Diagnostics;
using Querithm.Core.Execution;
using Querithm.Core.Metadata;
using Querithm.Core.Sessions;
using Querithm.Core.Store;

namespace Querithm.Host;

/// <summary>All sidecar services, composed once. Tests build this without a process or socket.</summary>
public sealed class Services : IAsyncDisposable
{
    public required LocalStore Store { get; init; }
    public required ProfileStore Profiles { get; init; }
    public required GroupStore Groups { get; init; }
    public required SettingsStore Settings { get; init; }
    public required HistoryStore History { get; init; }
    public required SnippetStore Snippets { get; init; }
    public required CompletionUsageStore Usage { get; init; }
    public required UserJoinStore Joins { get; init; }
    public required SessionManager Sessions { get; init; }
    public required ExecutionService Executions { get; init; }
    public required MetadataService Metadata { get; init; }
    public required ObjectService Objects { get; init; }
    public required LanguageService Language { get; init; }
    public required TraceService Trace { get; init; }
    public required DebugService Debug { get; init; }
    public required DataEditorService DataEditor { get; init; }
    public required Core.Import.ImportService Imports { get; init; }
    public required Core.Compare.SchemaCompareService SchemaCompare { get; init; }
    public required Core.Compare.DataCompareService DataCompare { get; init; }
    public required Core.Refactor.RefactorService Refactor { get; init; }
    public required Core.Metadata.DefinitionFetcher Definitions { get; init; }
    public required Core.Monitoring.MonitorService Monitors { get; init; }
    public required Core.Monitoring.BlockingBannerService Banner { get; init; }
    /// <summary>Startup notices, webview error reports and the log tail (M17, M21, M22).</summary>
    public required SidecarDiagnostics Diagnostics { get; init; }
    /// <summary>P4: memory back to the OS once the engine is quiet after work.</summary>
    public required IdleMemoryTrim MemoryTrim { get; init; }
    /// <summary>The metadata calls <c>meta.cancel</c> can stop (Script as, Modify, Count rows).</summary>
    public CallCancellation Calls { get; } = new();

    public static Services Create(LocalStore store, IFrameSink frames, INotifier notifier, ILoggerFactory logs, ProviderRegistry providers, string? dataDir = null)
    {
        var profiles = new ProfileStore(store);
        var history = new HistoryStore(store, logs.CreateLogger("history"));
        var metaStore = new MetadataStore(store);
        var dir = dataDir ?? Path.Combine(Path.GetTempPath(), "querithm");
        var sessions = new SessionManager(profiles, providers, notifier, logs.CreateLogger("sessions"))
        {
            Tunnels = new Core.Ssh.SshTunnelManager(new Core.Ssh.KnownHosts(Path.Combine(dir, "known_hosts")), logs.CreateLogger("ssh")),
        };
        var cache = new SchemaCache(metaStore);
        var metadata = new MetadataService(sessions, metaStore, cache, notifier, logs.CreateLogger("metadata"));
        var executions = new ExecutionService(sessions, frames, notifier, history, logs.CreateLogger("execution"), cache);
        var settings = new SettingsStore(store);
        // §13 rule 7: the Prod confirmations setting as stored; an unreadable store fails closed to Strict.
        try { executions.Guard.ProdMode = QueryGuard.ParseSetting(settings.Get([QueryGuard.SettingKey]).FirstOrDefault()?.ValueJson); }
        catch (Exception e) when (e is not OutOfMemoryException) { executions.Guard.ProdMode = ProdGuardMode.Strict; }
        var dataEditor = new DataEditorService(sessions, executions, metaStore, cache, logs.CreateLogger("dataedit"));
        executions.Editability = dataEditor.Decide;
        // A read-only verdict that out-of-date metadata may explain is decided again once the metadata was read again.
        executions.RefreshMetadata = metadata.RefreshedAsync;
        executions.DdlExecuted += metadata.OnDdlExecuted;
        executions.Ran += (s, sql) => cache.NoteRun(s.Id, sql, useIsSchema: s.Provider.Engine is Engine.DuckDb);
        sessions.SessionOpened += s => { if (s.SessionOwned) cache.AddScope(s.Id, s.Profile.Id, s.InMemory); };
        sessions.SessionClosed += metadata.ForgetSession;
        sessions.TransactionEnded += metadata.OnTransactionEnded;
        // JIT warm-up of the parser and completion paths, off the RPC thread, once the user opens a tab of an engine:
        // that engine only, once (memory audit 2026-11-27 H3: the first session warmed all of them).
        var warmup = new LanguageWarmup(cache);
        sessions.SessionOpened += s => warmup.Request(s.Provider);
        // The PostgreSQL family's tier 2 answers nothing when its own analysis fails (tier 1 fills in): logged, never its
        // message, which may quote the document (review 2026-11-25, C#7: it was swallowed without a trace).
        var tier2Log = logs.CreateLogger("tier2");
        Querithm.Intelligence.PgSql.Completion.PgTier2Completion.OnError = e =>
            tier2Log.LogDebug("Tier-2 completion answered nothing ({Type}) {Stack}", e.GetType().Name, e.StackTrace);
        var monitors = new Core.Monitoring.MonitorService(sessions, notifier, logs.CreateLogger("monitor"), dir, cache, alertRules: new Core.Monitoring.AlertRuleStore(store));
        var banner = new Core.Monitoring.BlockingBannerService(sessions, notifier, logs.CreateLogger("banner"), monitors.AnswersBannerFor);
        monitors.MonitorStarted += m => m.Snapshot += banner.OnSnapshot;
        var objects = new ObjectService(sessions, metadata);
        var definitions = new Core.Metadata.DefinitionFetcher(sessions, objects, metadata, logs.CreateLogger("definitions"));
        var diagnostics = new SidecarDiagnostics(Path.Combine(dir, "logs"), logs.CreateLogger("webview"));
        // A notice met after start waits in system.notices like the startup ones; the webview is told to take it.
        history.Notice += n =>
        {
            diagnostics.AddNotice(n);
            notifier.Notify("system.noticeAdded", n);
        };
        return new Services
        {
            Store = store, Profiles = profiles, Groups = new GroupStore(store, profiles), Settings = settings, History = history, Snippets = new SnippetStore(store), Usage = new CompletionUsageStore(store), Joins = new UserJoinStore(store), Sessions = sessions,
            Executions = executions, Metadata = metadata, Objects = objects,
            Language = new LanguageService(providers, cache),
            Trace = new TraceService(sessions, notifier, logs.CreateLogger("trace")),
            Debug = new DebugService(sessions, notifier, logs.CreateLogger("debug"), executions.Guard),
            DataEditor = dataEditor,
            Imports = new Core.Import.ImportService(sessions, executions, metadata, notifier, dir, logs.CreateLogger("import")),
            SchemaCompare = new Core.Compare.SchemaCompareService(sessions, objects, providers, definitions, logs.CreateLogger("compare"), monitors.Exporter),
            Definitions = definitions,
            DataCompare = new Core.Compare.DataCompareService(sessions, metadata, executions, notifier, logs.CreateLogger("datacompare")),
            Refactor = new Core.Refactor.RefactorService(sessions, metadata, objects, definitions, providers),
            Monitors = monitors,
            Banner = banner,
            Diagnostics = diagnostics,
            MemoryTrim = new IdleMemoryTrim(logs.CreateLogger("memory"), () => executions.AnyActive, () => TruncatedCellBudget.Shared.ReleasedBytes),
        };
    }

    public async ValueTask DisposeAsync()
    {
        await MemoryTrim.DisposeAsync().ConfigureAwait(false);
        // Monitors first: their connections close before the pools and tunnels they were opened through (L9).
        await Monitors.DisposeAsync().ConfigureAwait(false);
        await Banner.DisposeAsync().ConfigureAwait(false);
        await Trace.DisposeAsync().ConfigureAwait(false);
        await Debug.DisposeAsync().ConfigureAwait(false);
        await Executions.DisposeAsync().ConfigureAwait(false);
        await Sessions.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>JSON-RPC surface (§5). Each method maps 1:1 to IQuerithmRpc; logic lives in Core services.</summary>
public sealed class RpcServer(Services s, Action shutdown) : IQuerithmRpc
{
    static readonly long StartedAt = Stopwatch.GetTimestamp();

    /// <summary>
    /// How long an interactive RPC that waits on a server may take (catalog reads, scripting, row counts, state reads,
    /// switching database, BEGIN, starting a trace or a debug session) before it ends with
    /// <c>timeout</c>. These answer in milliseconds to a few seconds on a server that is working (SMO scripting of a table
    /// with many indexes and partitions is the slowest); waiting longer means a lock or a server that stopped answering,
    /// and the webview sends no $/cancelRequest, so without a deadline the call — and the pooled connection under it —
    /// would wait for good (the drivers' command timeout defaults to none, §13 rule 8). Settable for tests.
    /// </summary>
    public TimeSpan InteractiveDeadline { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Shorter deadline for remote linked-server probes (sp_catalogs, sp_tables_ex, sp_testlinkedserver) so an unreachable host fails promptly without pinning a pooled connection.</summary>
    public TimeSpan LinkedServerDeadline { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// The deadline of long reads the user waits for with a progress view but that have no cancel RPC: schema compare (and
    /// its model export), find usages and the rename preview, which may first fetch every definition of a large database.
    /// Each catalog read of a schema compare already has a 300 s command timeout; this bounds the whole call, far above
    /// what the §14 fixture needs (metrics #21, #24: seconds), so only a server that stopped answering reaches it.
    /// </summary>
    public TimeSpan LongDeadline { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Handlers whose wait is bounded by something other than a deadline — each listed with that bound in
    /// <c>ArchitectureRulesTests.RpcOwnBounds</c>: work with its own cancel RPC, or a debugger step that ends when the user
    /// stops the session.
    /// </summary>
    static CancellationToken OwnBound => CancellationToken.None;

    /// <summary>After the deadline, how long the call may take to stop before the RPC answers anyway (its connection is closed or broken by then).</summary>
    static readonly TimeSpan StopGrace = TimeSpan.FromSeconds(10);

    /// <param name="on">The session the call works on: its engine words a driver's error (<see cref="Worded{T}"/>).</param>
    Task<T> Interactive<T>(string what, Func<CancellationToken, Task<T>> work, string? on = null) => Worded(on, () => Bounded(what, InteractiveDeadline, work));
    Task Interactive(string what, Func<CancellationToken, Task> work) => Bounded(what, InteractiveDeadline, async ct => { await work(ct).ConfigureAwait(false); return true; });

    /// <summary>
    /// A driver's error of a call on the session <paramref name="on"/> reaches the user in the words a run shows for it
    /// (<see cref="Core.Sessions.DriverText"/>), as does what Test connection reports.
    /// </summary>
    async Task<T> Worded<T>(string? on, Func<Task<T>> call)
    {
        var provider = on == null ? null : s.Sessions.All.FirstOrDefault(x => x.Id == on)?.Provider; // before the call: the tab may close under it
        try { return await call().ConfigureAwait(false); }
        catch (Exception ex) when (provider != null)
        {
            Core.Sessions.DriverText.Keep(provider, ex);
            throw;
        }
    }

    /// <summary>
    /// An interactive call (the <see cref="InteractiveDeadline"/>) that <c>meta.cancel</c> with
    /// <paramref name="cancelId"/> also stops (the status bar's Cancel): the RPC then answers <c>cancelled</c> at most
    /// <see cref="StopGrace"/> later. A null id: the deadline alone.
    /// </summary>
    async Task<T> Interactive<T>(string what, string? cancelId, Func<CancellationToken, Task<T>> work, string? on = null)
    {
        using var call = s.Calls.Begin(cancelId);
        return await Worded(on, () => Bounded(what, InteractiveDeadline, work, call)).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs <paramref name="work"/> with a token that fires at <paramref name="deadline"/> (or when <paramref name="call"/>
    /// is cancelled). The driver then cancels its command (Npgsql and MySqlConnector break the connection after their
    /// cancellation timeout; on SQL Server the metadata path closes a connection whose cancel is not acknowledged,
    /// ObjectService; SMO's synchronous reads run on a connection of their own); the RPC answers with <c>timeout</c> (or <c>cancelled</c>) at most <see cref="StopGrace"/> later even
    /// if the call has not stopped.
    /// </summary>
    static async Task<T> Bounded<T>(string what, TimeSpan deadline, Func<CancellationToken, Task<T>> work, CallCancellation.Call? call = null)
    {
        using var cts = new CancellationTokenSource(deadline);
        // The answer comes at the latest StopGrace after the deadline (fixed: a driver's slow cancel never moves it), or
        // StopGrace after the user's Cancel when that is sooner.
        using var giveUp = new CancellationTokenSource(deadline + StopGrace);
        var latest = Stopwatch.GetTimestamp() + (long)((deadline + StopGrace).TotalSeconds * Stopwatch.Frequency);
        // Not a linked source: disposing one waits for its callbacks, and cancelling cts runs the drivers' cancel (some
        // open a connection to send it), so the answer would wait for them. The Cancel sets the grace first, then cancels
        // cts off this callback.
        using var cancelling = call?.Source is { } user
            ? user.Token.Register(() =>
            {
                if (Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), latest) > StopGrace)
                    try { giveUp.CancelAfter(StopGrace); }
                    catch (ObjectDisposedException) { /* the call already answered */ }
                _ = Task.Run(() =>
                {
                    try { cts.Cancel(); }
                    catch (ObjectDisposedException) { /* the call already answered */ }
                    catch (AggregateException) { /* a driver's cancel callback failed: the grace still ends the wait */ }
                });
            })
            : default;
        // A cancel that overtook its call: the call starts cancelled, here, before any driver callback is registered.
        if (call is { IsCancellationRequested: true }) cts.Cancel();
        try
        {
            return await work(cts.Token).WaitAsync(giveUp.Token).ConfigureAwait(false);
        }
        // Whatever the driver throws once its command was cancelled (an OperationCanceledException, a server error for the
        // cancelled statement, a broken connection) is the deadline's (or the Cancel's) doing; Querithm's own refusals pass through.
        catch (Exception ex) when ((cts.IsCancellationRequested || call is { IsCancellationRequested: true }) && ex is not Core.QuerithmException)
        {
            throw call is { IsCancellationRequested: true } ? Cancelled(what) : TimedOut(what, deadline);
        }
    }

    internal static Core.QuerithmException Cancelled(string what) => new("cancelled", $"{what} was cancelled.");

    internal static Core.QuerithmException TimedOut(string what, TimeSpan deadline) => new("timeout",
        $"{what} did not finish within {Describe(deadline)}: the server did not answer (a lock held by another session or by this tab's own transaction, a server that stopped responding, or this tab's connection busy with a long query). Try again, or check the server.");

    static string Describe(TimeSpan t) => t.TotalMinutes >= 1 && t.Seconds == 0 ? $"{t.TotalMinutes:0} min" : $"{t.TotalSeconds:0} s";

    public Task<PingResult> Ping() => Task.FromResult(new PingResult
    {
        Version = ContractInfo.Version,
        Pid = Environment.ProcessId,
        UptimeMs = (long)Stopwatch.GetElapsedTime(StartedAt).TotalMilliseconds,
        WorkingSetBytes = Environment.WorkingSet,
    });

    public Task<EngineInfo[]> Engines() => Task.FromResult(
        s.Sessions.Providers.All.Select(p => Info(p, true)).Concat(s.Sessions.Providers.Hidden.Select(p => Info(p, false))).ToArray());

    static EngineInfo Info(Contract.Providers.IDbProvider p, bool exposed) => new()
    {
        Engine = p.Engine, Dialect = p.Dialect, Name = p.Traits.Name, Exposed = exposed, DefaultPort = p.Traits.DefaultPort,
        DefaultDatabase = p.Traits.DefaultDatabase, DefaultSchema = p.Traits.DefaultSchema, DefaultAuth = p.Traits.DefaultAuth,
        AuthKinds = p.Traits.AuthKinds, Locations = p.Traits.Locations, Unavailable = p.Traits.Unavailable,
    };

    public Task<SystemNotice[]> Notices() => Task.FromResult(s.Diagnostics.TakeNotices());

    public Task ReportError(ErrorReport p)
    {
        s.Diagnostics.Report(p);
        return Task.CompletedTask;
    }

    public Task<LogTailResult> LogTail(LogTailParams p) => Task.FromResult(s.Diagnostics.Read(p));

    public Task Shutdown()
    {
        _ = Task.Run(async () => { await Task.Delay(50); shutdown(); });
        return Task.CompletedTask;
    }

    // ---- profiles ----
    /// <summary>Every stored profile; one for an engine this build does not offer is listed as unsupported, never as another engine (Phase D0a).</summary>
    public Task<Profile[]> ProfileList() => Task.FromResult(s.Profiles.List().Select(Describe).Select(Listable).ToArray());

    Profile Describe(Profile p) =>
        p.Unsupported == null && s.Sessions.Providers.TryGet(p.Engine) == null ? p with { Unsupported = Core.Sessions.ProfileRules.Unavailable(p.Engine) } : p;

    static readonly System.Text.Json.JsonSerializerOptions WireJson = Json.CreateRpc();

    internal const string UnlistableProfile =
        "This profile holds a setting this version of Querithm cannot show (it may have been saved by a newer version, or edited outside Querithm). Delete it and create it again.";

    /// <summary>
    /// PT8-6: one stored row the reply cannot carry (an undefined enum value, say) must not fail the whole list, which the
    /// connection dialog then never shows again: that profile is listed as unsupported with only its id and name (it can be
    /// deleted), and the sidecar log says so.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Reflection JSON over the contract DTOs, which the Host roots whole (TrimmerRootAssembly Querithm.Contract), as StreamJsonRpc does.")]
    static Profile Listable(Profile p)
    {
        try
        {
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(p, WireJson);
            return p;
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or NotSupportedException or ArgumentException)
        {
            var name = Core.Sessions.ProfileRules.Text(p.Name, "name", "name", Core.Sessions.ProfileRules.MaxNameLength, required: true) == null ? p.Name : "(unreadable profile)";
            Console.Error.WriteLine($"[warn] profile {(Core.Sessions.ProfileRules.ValidId(p.Id) ? p.Id : "(bad id)")} cannot be listed as stored ({ex.GetType().Name}); it is shown as unsupported");
            return new Profile
            {
                Id = p.Id, Name = name, Engine = Enum.IsDefined(p.Engine) ? p.Engine : Engine.Mssql, Auth = Enum.IsDefined(p.Auth) ? p.Auth : AuthKind.Sql,
                Location = p.Location is { } l && Enum.IsDefined(l) ? l : null, Unsupported = UnlistableProfile, CreatedAt = p.CreatedAt, UpdatedAt = p.UpdatedAt,
                // G10: the stub stays in its group, so the group manager counts the members group.delete counts.
                GroupName = Core.Store.GroupNames.CleanOrNull(p.GroupName),
            };
        }
    }

    /// <summary>
    /// A new profile has an empty id (the sidecar assigns a ULID); any other id must name a stored profile, in the shape the
    /// sidecar assigns (PT8-4). A caller-chosen id could look like a path, outgrow the shell's keyring accounts, or alias
    /// another profile's keyring entry ("&lt;id&gt;:ssh").
    /// </summary>
    Profile? Existing(string? id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        if (!Core.Sessions.ProfileRules.ValidId(id))
            throw new QuerithmException("invalidProfile", "This profile id was not assigned by Querithm. Save the profile as a new one.", new Dictionary<string, string> { ["field"] = "id" });
        return s.Profiles.Get(id) ?? throw new QuerithmException("notFound", "This connection profile no longer exists (it may have been deleted). Save it as a new one.");
    }

    public async Task<Profile> ProfileSave(Profile profile)
    {
        if (profile == null) throw QuerithmException.Invalid("profile.save needs a profile.");
        if (string.IsNullOrWhiteSpace(profile.Name)) throw new QuerithmException("invalid", "A profile needs a name.", new Dictionary<string, string> { ["field"] = "name" });
        var before = Existing(profile.Id);
        // A stored profile this build cannot read keeps what a newer build wrote: it is never overwritten from here.
        if (before?.Unsupported is { } unreadable) throw new QuerithmException("unsupportedProfile", unreadable);
        // A refusal about one field (host, port, file, SSH host or port) names it, so the editor shows it there (L25).
        if (Core.Sessions.ProfileRules.Check(profile with { Unsupported = null }, s.Sessions.Providers.TryGet(profile.Engine)) is { } invalid)
            throw new QuerithmException("invalidProfile", invalid.Message, invalid.Field is { } field ? new Dictionary<string, string> { ["field"] = field } : null);
        // Retire credentials before publishing the new endpoint to background work. Pinned transactions keep their
        // already authenticated connection, and a failed save may ask for credentials again but never misroute them.
        var credentialsChanged = before != null && !Core.Sessions.SessionManager.SameConnectionSettings(before, profile);
        if (credentialsChanged) s.Sessions.ForgetCredentials(before!.Id);
        var saved = s.Profiles.Save(profile);
        // The schema read through the old connection is not the new one's: the edited profile shows what a new profile
        // would (nothing until it refreshes), never the old server's objects in its explorer and completion. Only when the
        // connection goes elsewhere: a TLS or certificate setting changes how it connects, not to what, and dropping every
        // loaded database's schema for it cost minutes of catalog reads on a large server.
        if (credentialsChanged && Repointed(before!, saved)) s.Metadata.ForgetConnection(saved.Id);
        // A running monitor keeps the profile it started with (host, options) while kills read the environment fresh: when
        // the connection would now be built differently it stops first (not for a rename or a password-retention change).
        if (before != null && ConnectionChanged(before, saved))
            await s.Monitors.StopForProfileAsync(saved.Id, "The connection profile was changed; start the monitor again to use the new settings.");
        // A first-run confirm on Prod was given for the old target or environment: the edited profile asks again (L1).
        if (before != null && (ConnectionChanged(before, saved) || before.Environment != saved.Environment)) s.Sessions.ForgetProdConfirms(saved.Id);
        // Settings outside SameConnectionSettings (timeouts, default database) may have changed: drop pooled connections
        // built from them. Its SSH tunnels still go where the profile says, and an open transaction may run through one.
        if (!credentialsChanged) s.Sessions.ForgetPools(saved.Id, keepTunnels: true);
        s.Objects.InvalidateCapabilities();
        return saved;
    }

    /// <summary>
    /// The edit may point the connection at other objects: another engine, server, file, login (what it may see), tunnel,
    /// or driver option (an Oracle SID, a read-only intent). TLS mode, trust and the CA file are left out.
    /// </summary>
    static bool Repointed(Profile a, Profile b) =>
        a.Engine != b.Engine || (a.Location ?? LocationKind.Server) != (b.Location ?? LocationKind.Server) || a.File != b.File || a.Host != b.Host
        || a.Port != b.Port || a.Auth != b.Auth || a.Username != b.Username || a.Ssh != b.Ssh
        || !(a.Options ?? []).OrderBy(kv => kv.Key, StringComparer.Ordinal).SequenceEqual((b.Options ?? []).OrderBy(kv => kv.Key, StringComparer.Ordinal));

    /// <summary>The settings a connection is built from (the environment is read fresh wherever it matters).</summary>
    static bool ConnectionChanged(Profile a, Profile b) =>
        a.Engine != b.Engine || a.Location != b.Location || a.File != b.File || a.Host != b.Host || a.Port != b.Port || a.Auth != b.Auth || a.Username != b.Username
        || a.DatabaseDefault != b.DatabaseDefault || a.TlsMode != b.TlsMode || a.TrustCert != b.TrustCert || a.CaPath != b.CaPath
        || a.TimeoutS != b.TimeoutS || a.Ssh != b.Ssh
        || !(a.Options ?? []).OrderBy(kv => kv.Key, StringComparer.Ordinal).SequenceEqual((b.Options ?? []).OrderBy(kv => kv.Key, StringComparer.Ordinal));

    /// <summary>
    /// Deleting a profile (L2) first closes every session on it, refused like <see cref="GrantRevoke"/> (code
    /// <c>profileBusy</c>) while one has an open or unknown transaction or a running query, so the UI settles those tabs
    /// first; then its monitors, secrets, pools, driver state, grant, metadata and history go. The shell deletes its
    /// keyring entries only after this succeeds.
    /// </summary>
    public async Task ProfileDelete(ProfileRef p)
    {
        if (string.IsNullOrEmpty(p?.ProfileId)) throw QuerithmException.Invalid("profile.delete needs a profileId.");
        await CloseProfileSessionsAsync(p.ProfileId, "profileBusy",
            "A tab on this connection has an open transaction or a running query. Commit or roll back (or cancel the query) first, then delete the profile.",
            "Querithm is still reading from a tab on this connection (a metadata refresh or a data compare). Wait until that is done, or close the tab, then delete the profile.");
        await s.Monitors.StopForProfileAsync(p.ProfileId);
        s.Sessions.ForgetProfile(p.ProfileId);
        s.Sessions.ForgetProdConfirms(p.ProfileId);
        await s.Metadata.ForgetProfileAsync(p.ProfileId);
        s.Profiles.Delete(p.ProfileId);
        s.Monitors.ForgetAlerts(p.ProfileId);
        s.Objects.InvalidateCapabilities();
    }

    public async Task<ProfileTestResult> ProfileTest(ProfileTestParams p)
    {
        if (p == null) throw QuerithmException.Invalid("profile.test needs a profileId or a profile.");
        var profile = p.Profile ?? (p.ProfileId != null ? s.Sessions.GetProfile(p.ProfileId) : throw QuerithmException.Invalid("profile.test needs a profileId or a profile."));
        // PT3-1: with a profileId the shell fills a missing secret from that profile's keyring entry, so the edited copy
        // may be tested with it only while it still points where the stored profile does (the webview sends no profileId
        // once the endpoint changed, and the user types the secret).
        if (p.Profile != null && p.ProfileId != null && (p.Secret != null || p.SshSecret != null) && EndpointRefusal(p.ProfileId, p.Profile) is { } moved)
            return new ProfileTestResult { Ok = false, Error = moved };
        // An unsaved profile from the editor carries no Unsupported of its own; a stored one may (Phase D0a). The editor's
        // copy also meets the input rules profile.save applies.
        if (Core.Sessions.ProfileRules.Check(profile, s.Sessions.Providers.TryGet(profile.Engine), input: p.Profile != null) is { } invalid)
            return new ProfileTestResult { Ok = false, Error = invalid.Message };
        var provider = s.Sessions.Providers.Get(profile.Engine);
        Core.Logging.LogScrubber.RegisterSecret(p.Secret);
        Core.Logging.LogScrubber.RegisterSecret(p.SshSecret);
        var sw = Stopwatch.StartNew();
        var notes = new List<string>();
        Core.Ssh.SshTunnelManager.Tunnel? tunnel = null;
        try
        {
            using var cts = new CancellationTokenSource(TestDeadline(profile));
            if (profile.Ssh != null)
            {
                // A tunnel of its own: an unsaved profile must not reuse (or leave behind) a shared one.
                var (host, port, refusal) = provider.TunnelTarget(profile);
                if (refusal != null) return new ProfileTestResult { Ok = false, Error = refusal, ElapsedMs = sw.Elapsed.TotalMilliseconds };
                tunnel = await s.Sessions.Tunnels!.OpenTemporaryAsync(profile, p.SshSecret, host, port, cts.Token);
                if (provider.RouteThrough(profile, "127.0.0.1", 1).Note is { } note) notes.Add(note);
            }
            // A file profile opens only the grant the shell injected for it (Phase D0c).
            if (Core.Sessions.ProfileRules.LocationOf(profile) == LocationKind.File && (p.FileGrant is not { } g || g.GrantId != profile.File?.GrantId))
                return new ProfileTestResult { Ok = false, Error = "Pick the database file first (no access to it was granted).", ElapsedMs = sw.Elapsed.TotalMilliseconds };
            if (p.FileGrant != null) Core.Logging.LogScrubber.RegisterPath(p.FileGrant.Path);
            Task<System.Data.Common.DbConnection> Open(string? database) => s.Sessions.OpenConnectionAsync(profile, provider, p.Secret, p.SshSecret, database, cts.Token, tunnel, file: p.FileGrant);
            System.Data.Common.DbConnection opened;
            try { opened = await Open(profile.DatabaseDefault); }
            catch (Exception ex) when (p.ListDatabases && provider.ListingDatabaseAfter(ex) is { } other)
            {
                // The list is for the user who does not know the name: it comes with the refusal, read from a database this login may enter.
                var elsewhere = await ListFromAsync(provider, () => Open(other), cts.Token);
                return new ProfileTestResult
                {
                    Ok = false, Error = Core.Logging.LogScrubber.Scrub(Core.Sessions.DriverText.Of(provider, ex)), ElapsedMs = sw.Elapsed.TotalMilliseconds, Notes = notes.ToArray(),
                    Databases = elsewhere?.Databases,
                    DatabasesNote = elsewhere?.Databases == null ? null : string.Join(" ", new[] { $"The list of databases was read from {other}: choose one this login may open.", elsewhere.Note }.OfType<string>()),
                };
            }
            await using var conn = opened;
            var version = provider.ServerVersion(conn);
            var elapsed = sw.Elapsed.TotalMilliseconds;
            // The editor's Database list: read after the connect was timed, and never a reason for the test to fail.
            var listed = p.ListDatabases ? await Core.Sessions.TestDatabaseList.ReadAsync(provider, conn, cts.Token) : null;
            return new ProfileTestResult
            {
                Ok = true, ServerVersion = version, ElapsedMs = elapsed, Notes = notes.ToArray(), Databases = listed?.Databases, DatabasesNote = listed?.Note,
            };
        }
        catch (Core.QuerithmException q) when (q.DataPayload is SshHostKey key)
        {
            return new ProfileTestResult { Ok = false, Error = q.Message, UntrustedHostKey = key, ElapsedMs = sw.Elapsed.TotalMilliseconds };
        }
        catch (Core.QuerithmException q) when (q.DataPayload is TlsCertError cert)
        {
            return new ProfileTestResult { Ok = false, Error = q.Message, UntrustedCertificate = cert, ElapsedMs = sw.Elapsed.TotalMilliseconds, Notes = notes.ToArray() };
        }
        catch (Exception ex)
        {
            var msg = Core.Sessions.DriverText.Of(provider, ex);
            return new ProfileTestResult { Ok = false, Error = QuerithmJsonRpc.Describe(ex, Core.Logging.LogScrubber.Scrub(msg)), ElapsedMs = sw.Elapsed.TotalMilliseconds, Notes = notes.ToArray() };
        }
        finally { tunnel?.Dispose(); }
    }

    /// <summary>The list through another database, or null: whatever goes wrong here, the test's own error is what the user needs.</summary>
    static async Task<Core.Sessions.TestDatabaseList.Result?> ListFromAsync(Contract.Providers.IDbProvider provider, Func<Task<System.Data.Common.DbConnection>> open, CancellationToken ct)
    {
        try
        {
            await using var conn = await open();
            return await Core.Sessions.TestDatabaseList.ReadAsync(provider, conn, ct);
        }
        catch (Exception) { return null; }
    }

    internal const string EndpointChangedMessage = "The connection settings changed: type the password again to test them.";

    /// <summary>
    /// PT3-1 (defence in depth for the shell's keyring injection): null while <paramref name="edited"/> still names the
    /// stored profile's endpoint, else the reason. The endpoint is what a saved secret is bound to, as the editor's
    /// endpointKey (ProfileEditor.tsx) has it: engine, host (trimmed, any case; none for a file or memory database), port,
    /// user, sign-in, TLS mode, trustCert, CA file, hostNameInCertificate, and the SSH host, port, user, sign-in and key
    /// file. Name, group, environment, color, timeouts and the other options may differ.
    /// </summary>
    string? EndpointRefusal(string profileId, Profile edited)
    {
        var stored = Core.Sessions.ProfileRules.ValidId(profileId) ? s.Profiles.Get(profileId) : null;
        if (stored == null) return "This connection profile no longer exists (it may have been deleted). Type the password to test the settings.";
        return EndpointKey(stored) == EndpointKey(edited) ? null : EndpointChangedMessage;
    }

    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Reflection JSON over the contract DTOs, which the Host roots whole (TrimmerRootAssembly Querithm.Contract), as StreamJsonRpc does.")]
    static string EndpointKey(Profile p)
    {
        var local = Core.Sessions.ProfileRules.LocationOf(p) != LocationKind.Server;
        var host = local || string.IsNullOrWhiteSpace(p.Host) ? null : p.Host.Trim();
        // DNS names ignore case; PostgreSQL's (and CockroachDB's, through the same driver) filesystem and abstract socket
        // names do not (OPEN-ITEMS 2026-12-08: a CockroachDB socket path differing in case shared a saved secret).
        var socket = p.Engine is Engine.Pg or Engine.CockroachDb && host != null && host.Split(',').Any(h => h.TrimStart().StartsWith('/') || h.TrimStart().StartsWith('@'));
        if (!socket) host = host?.ToLowerInvariant();
        var ssh = p.Ssh is { } t ? new object?[] { t.Host?.Trim().ToLowerInvariant(), t.Port ?? 22, t.Username, t.Auth, t.KeyPath } : null;
        return System.Text.Json.JsonSerializer.Serialize(new object?[]
        {
            p.Engine, host, p.Port, p.Username, p.Auth, p.TlsMode, p.TrustCert, p.CaPath, p.Options?.GetValueOrDefault("hostNameInCertificate"), ssh,
        }, WireJson);
    }

    /// <summary>
    /// PT8-2 / PT1-3: how long profile.test may take, computed in long seconds so no timeoutS overflows it: the profile's
    /// connect timeout capped at <see cref="Core.Sessions.ProfileRules.MaxTestTimeoutS"/> (0, the drivers' "no limit", and
    /// anything negative add nothing, as before), twice through an SSH tunnel, plus 5 s. Never unbounded.
    /// </summary>
    internal static TimeSpan TestDeadline(Profile profile)
    {
        long connect = profile.TimeoutS switch
        {
            null => 15,
            <= 0 => 0, // as before: SqlClient reads 0 as "retry until the deadline", so 0 gets only the 5 s below
            { } t => Math.Min(t, Core.Sessions.ProfileRules.MaxTestTimeoutS),
        };
        return TimeSpan.FromSeconds(connect * (profile.Ssh != null ? 2L : 1L) + 5L);
    }

    /// <summary>
    /// Only after the user compared and confirmed the fingerprint in the UI (never automatic), and only a key a bastion
    /// presented to this sidecar in the last <see cref="Core.Ssh.PresentedHostKeys.Lifetime"/>, each presentation used once (M2).
    /// </summary>
    public Task SshTrustHostKey(SshHostKey p)
    {
        if (p == null || string.IsNullOrEmpty(p.Host) || string.IsNullOrEmpty(p.Algorithm) || string.IsNullOrEmpty(p.Fingerprint))
            throw QuerithmException.Invalid("ssh.trustHostKey needs the host, port, algorithm and fingerprint the SSH server presented.");
        if (p.Host.Length > Core.Sessions.ProfileRules.MaxHostLength || p.Algorithm.Length > 64 || p.Fingerprint.Length > 128 || p.Port is < 1 or > 65535)
            throw QuerithmException.Invalid("This is not a host key an SSH server presented to Querithm.");
        s.Sessions.Tunnels!.Trust(p);
        return Task.CompletedTask;
    }

    /// <summary>A pasted connection string is a few hundred characters; anything past this is refused unread.</summary>
    internal const int MaxConnectionStringChars = 8 * 1024;

    /// <summary>
    /// Reads a pasted connection string with each driver's own rules and ranks the drivers that read it, in order:
    /// fewest keywords the driver does not know; most signals only that engine's strings carry (its own keyword spelling,
    /// its default port, SQL Server's "host,port"); fewest keywords Querithm does not apply; the editor's engine (a new
    /// profile sends a placeholder, so it decides only between equals); most spellings conventional for the engine;
    /// registration order. "Server=h;Port=3306;User ID=u" is thus MySQL even though Npgsql reads every keyword of it.
    /// The text may hold a secret: no error repeats any of it.
    /// </summary>
    public Task<ParseConnectionStringResult> ProfileParseConnectionString(ParseConnectionStringParams p)
    {
        if (p?.Profile is not { } basis) throw QuerithmException.Invalid("profile.parseConnectionString needs the editor's profile.");
        var text = p.ConnectionString;
        if (string.IsNullOrWhiteSpace(text)) throw QuerithmException.Invalid("Paste a connection string first.");
        if (text.Length > MaxConnectionStringChars)
            throw QuerithmException.Invalid($"This connection string could not be read: it is longer than {MaxConnectionStringChars / 1024} KB.");

        var keywords = Contract.Providers.ConnectionStringKeywords.Tokenize(text);
        var ranked = new List<(ParseConnectionStringResult Result, Contract.Providers.ConnectionStringAffinity Affinity, int Order, bool Basis)>();
        var order = 0;
        foreach (var provider in s.Sessions.Providers.All)
        {
            var isBasis = provider.Engine == basis.Engine;
            try
            {
                var r = provider.ParseConnectionString(text, isBasis ? basis : Rebase(basis, provider));
                ranked.Add((r, provider.ConnectionStringAffinity(keywords), order, isBasis));
            }
            catch (ArgumentException) { /* this driver cannot read it; the reason given below never quotes the text */ }
            order++;
        }
        if (ranked.Count == 0)
        {
            // Only file engines here (§13 rule 6: their files are picked, never named by a string).
            var fileOnly = s.Sessions.Providers.All.All(x => !x.Traits.Locations.Contains(LocationKind.Server));
            var reason = fileOnly ? "databases on this computer are picked with the file dialog, not read from a connection string." : UnreadableReason(text, keywords);
            throw QuerithmException.Invalid($"This connection string could not be read: {reason}");
        }
        var best = ranked
            .OrderBy(x => x.Result.Unknown.Length)
            .ThenByDescending(x => x.Affinity.Distinctive)
            .ThenBy(x => x.Result.NotApplied.Length)
            .ThenByDescending(x => x.Basis)
            .ThenByDescending(x => x.Affinity.Conventional)
            .ThenBy(x => x.Order)
            .First().Result;
        Core.Logging.LogScrubber.RegisterSecret(best.Secret);
        return Task.FromResult(best);
    }

    static string UnreadableReason(string text, IReadOnlyDictionary<string, string> keywords)
    {
        var t = text.TrimStart();
        if (t.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase) || t.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase))
            return "it is not a valid postgres:// URI (multi-host URIs are not supported).";
        if (t.Contains("://", StringComparison.Ordinal)) return "only postgres:// URIs are read; paste a keyword string (Key=value;…) for other engines.";
        return keywords.Count == 0
            ? "it is not a list of Key=value settings (a setting without \"=\", or a quote that is not closed)."
            : "none of its keywords is a connection setting Querithm knows.";
    }

    /// <summary>Engine-specific fields reset as the editor does when the server type changes.</summary>
    static Profile Rebase(Profile p, Contract.Providers.IDbProvider provider) => p with
    {
        Engine = provider.Engine, Port = null, Auth = provider.Traits.DefaultAuth,
        TlsMode = TlsMode.Default, TrustCert = false, CaPath = null, Options = null,
    };

    /// <summary>
    /// The groups of builds before v12, a JSON list in the setting table. No longer read, and refused by settings.set, so
    /// nothing new lands where an older build's strict reader would trip on it.
    /// </summary>
    internal const string LegacyGroupsKey = "profile.groups";

    // ---- connection groups (§6): GroupStore validates every name (PT8-3) and runs each write in one transaction ----
    public Task<ProfileGroup[]> GroupList() => Task.Run(() => StoreWrite(s.Groups.List));

    public Task<ProfileGroup[]> GroupCreate(GroupCreateParams p) =>
        Task.Run(() => StoreWrite(() => s.Groups.Create(p?.Name ?? throw QuerithmException.Invalid("group.create needs a name."))));

    public Task<GroupChangeResult> GroupRename(GroupRenameParams p) =>
        Task.Run(() => Changed(StoreWrite(() => s.Groups.Rename(p?.From ?? throw QuerithmException.Invalid("group.rename needs from and to."), p.To))));

    public Task<GroupChangeResult> GroupDelete(GroupDeleteParams p) =>
        Task.Run(() => Changed(StoreWrite(() => s.Groups.Delete(p?.Name ?? throw QuerithmException.Invalid("group.delete needs a name."), p.ExpectedMembers))));

    public Task<GroupChangeResult> GroupAssign(GroupAssignParams p) =>
        Task.Run(() => Changed(StoreWrite(() => s.Groups.Assign(p?.ProfileIds ?? throw QuerithmException.Invalid("group.assign needs profileIds."), p.Name))));

    /// <summary>The reply of a group write: the changed profiles as profile.list shows them, so the UI applies both in one step.</summary>
    GroupChangeResult Changed(Core.Store.GroupChange change)
    {
        var ids = change.Changed.ToHashSet(StringComparer.Ordinal);
        return new GroupChangeResult
        {
            Groups = change.Groups,
            Profiles = ids.Count == 0 ? [] : s.Profiles.List().Where(p => ids.Contains(p.Id)).Select(Describe).Select(Listable).ToArray(),
            Renamed = change.Renamed,
            Missing = change.Missing,
        };
    }

    /// <summary>Another Querithm instance holding the store's write lock past the busy timeout: nothing was written, try again.</summary>
    static T StoreWrite<T>(Func<T> write)
    {
        try
        {
            return write();
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex) when (ex.SqliteErrorCode is 5 or 6) // SQLITE_BUSY, SQLITE_LOCKED
        {
            throw new QuerithmException("storeBusy", "Querithm's store is busy (another Querithm window is writing to it). Nothing was changed; try again.");
        }
    }

    // ---- sessions ----
    public Task<SessionOpenResult> SessionOpen(SessionOpenParams p) => Task.FromResult(s.Sessions.Open(p));

    /// <summary>
    /// Phase D0c: revoking a file grant closes every session on it, but never one with an open or unknown transaction or a
    /// running query (the tab-close Commit / Roll back / Cancel prompt handles those first, §6 rule 5). Each session's
    /// execution lock is taken before anything closes, so no query starts in between.
    /// </summary>
    public async Task<GrantRevokeResult> GrantRevoke(GrantRevokeParams p)
    {
        if (string.IsNullOrEmpty(p?.ProfileId)) throw QuerithmException.Invalid("grant.revoke needs a profileId.");
        var closed = await CloseProfileSessionsAsync(p.ProfileId, "grantBusy",
            "A tab on this file has an open transaction or a running query. Commit or roll back (or cancel the query) and close the tab first.",
            "Querithm is still reading from a tab on this file (a metadata refresh or a data compare). Wait until that is done, or close the tab, then try again.");
        s.Sessions.ForgetFileGrant(p.ProfileId);
        s.Objects.InvalidateCapabilities();
        return new GrantRevokeResult { ClosedSessions = closed };
    }

    /// <summary>
    /// Closes every session of the profile, or none: refused with <paramref name="code"/> and <paramref name="users"/> while any
    /// has an open or unknown transaction or a running query (the tab-close Commit / Roll back / Cancel prompt handles those
    /// first, §6 rule 5), and with <paramref name="own"/> while Querithm's own work on one does not end.
    /// Each session's execution lock is taken before anything closes, so no query starts in between.
    /// </summary>
    async Task<int> CloseProfileSessionsAsync(string profileId, string code, string users, string own)
    {
        var locked = new List<Core.Sessions.Session>();
        var waited = System.Diagnostics.Stopwatch.StartNew();
        // Looked up again after each wait: a tab opened meanwhile uses the profile too.
        IEnumerable<Core.Sessions.Session> Open() => s.Sessions.All.Where(t => t.Profile.Id == profileId && !t.Closed);
        bool InUse() => Open().Any(t => t.ActiveExecutionId != null || t.TxState != TxState.None);
        try
        {
            // Every tab is asked before any is waited for: a query in the last one is said now, not after the first one's catalog read.
            while (InUse())
            {
                if (waited.Elapsed >= BusyGrace) throw new QuerithmException(code, users);
                await Task.Delay(20);
            }
            while (Open().FirstOrDefault(t => !locked.Contains(t)) is { } x)
            {
                while (!await x.ExecLock.WaitAsync(BusyGrace))
                {
                    if (InUse()) throw new QuerithmException(code, users);
                    if (waited.Elapsed >= OwnWorkLimit) throw new QuerithmException(code, own);
                }
                locked.Add(x);
                if (x.ActiveExecutionId != null || x.TxState != TxState.None) throw new QuerithmException(code, users);
            }
            foreach (var x in locked)
            {
                await s.Trace.StopForSessionAsync(x.Id);
                await s.Sessions.CloseAsync(new SessionCloseParams { SessionId = x.Id, Force = true }, lockHeld: true);
                s.Executions.CloseForSession(x.Id);
            }
        }
        finally
        {
            foreach (var x in locked) x.ExecLock.Release();
        }
        return locked.Count;
    }

    /// <summary>What a run that just reported done may need to let go of its tab; a query or a transaction still there then is refused.</summary>
    static readonly TimeSpan BusyGrace = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// How long closing a profile's tabs waits in all for Querithm's own work on them: its read of the catalog holds the lock of
    /// a tab with one connection (SQLite, DuckDB), and the user sees nothing running then. Settable for tests.
    /// </summary>
    internal TimeSpan OwnWorkLimit { get; set; } = TimeSpan.FromSeconds(10);

    public async Task SessionClose(SessionCloseParams p)
    {
        await s.Trace.StopForSessionAsync(p.SessionId);
        await s.Sessions.CloseAsync(p);
        s.Executions.CloseForSession(p.SessionId);
    }

    public Task<ChangeDatabaseResult> SessionChangeDatabase(ChangeDatabaseParams p) => Interactive("Switching the database", ct => s.Sessions.ChangeDatabaseAsync(p, ct), p?.SessionId);
    public Task<SessionState> SessionStateGet(SessionRef p) => Interactive("Reading the session state", ct => s.Sessions.StateAsync(p.SessionId, ct), p?.SessionId);
    public Task<Capabilities> SessionCapabilities(SessionRef p) => Interactive("Reading what the server supports", ct => s.Objects.CapabilitiesAsync(p, ct, fresh: true), p?.SessionId);

    // ---- queries ----
    public Task<QueryExecuteResult> QueryExecute(QueryExecuteParams p) => Task.FromResult(s.Executions.Execute(p));
    public Task<CancelResult> QueryCancel(ExecutionRef p) => Task.FromResult(s.Executions.Cancel(p.ExecutionId));
    public Task<CellResult> QueryCell(CellParams p) => Task.FromResult(s.Executions.Cell(p));

    public Task QueryClose(ExecutionRef p)
    {
        s.Executions.Close(p.ExecutionId);
        return Task.CompletedTask;
    }

    // ---- grid editing ----
    public Task<RowTokensResult> DataRowTokens(RowTokensParams p) => Interactive("Reading the edited rows' versions", ct => s.DataEditor.RowTokensAsync(p, ct), p?.SessionId);
    public Task<GridPreviewResult> DataPreviewPatch(GridPatchParams p) => Task.Run(() => s.DataEditor.Preview(p));
    public Task<GridApplyResult> DataApplyPatch(GridPatchParams p) => s.DataEditor.ApplyAsync(p);

    // ---- import ----
    public Task<ImportInspectResult> ImportInspect(ImportInspectParams p) => s.Imports.InspectAsync(p, OwnBound);
    public Task<ImportTargetResult> ImportCheckTarget(ImportTargetParams p) => Task.Run(() => s.Imports.CheckTarget(p));
    public Task<ImportRunResult> ImportRun(ImportRunParams p) => s.Imports.RunAsync(p);
    public Task<ImportCancelResult> ImportCancel(ImportJobRef p) => Task.FromResult(s.Imports.Cancel(p));

    // ---- schema compare ----
    public Task<SchemaCompareResult> SchemaCompareRun(SchemaCompareParams p) => Worded(p?.Source?.SessionId ?? p?.Target?.SessionId, () => Bounded("The schema compare", LongDeadline, ct => s.SchemaCompare.RunAsync(p!, ct)));
    public Task<CompareObjectSql> SchemaCompareObjectSql(CompareObjectParams p) => Task.Run(() => s.SchemaCompare.ObjectSql(p));
    public Task<SchemaMigrationResult> SchemaCompareMigrationSql(SchemaMigrationParams p) => Task.Run(() => s.SchemaCompare.MigrationSql(p));
    public Task<SchemaModelFile> SchemaCompareExportModel(SchemaExportParams p) => Worded(p?.SessionId, () => Bounded("Exporting the schema model", LongDeadline, ct => s.SchemaCompare.ExportAsync(p!, ct)));

    // ---- data compare ----
    public Task<DataCompareStart> DataCompareStart(DataCompareParams p) => Interactive("Starting the data compare", ct => s.DataCompare.StartAsync(p, ct), p?.Source?.SessionId);
    public Task<CancelResult> DataCompareCancel(DataCompareRef p) => Task.FromResult(s.DataCompare.Cancel(p));
    public Task<DataSyncSqlResult> DataCompareSyncSql(DataSyncSqlParams p) => Task.Run(() => s.DataCompare.SyncSql(p));

    // ---- find usages / rename ----
    public Task<SymbolAtResult> RefactorSymbolAt(SymbolAtParams p) => Task.Run(() => s.Refactor.SymbolAt(p));
    public Task<FindUsagesResult> RefactorFindUsages(FindUsagesParams p) => Worded(p?.SessionId, () => Bounded("Find usages", LongDeadline, ct => s.Refactor.FindUsagesAsync(p!, ct)));
    public Task<RenamePreviewResult> RefactorPreviewRename(RenameParams p) => Worded(p?.SessionId, () => Bounded("The rename preview", LongDeadline, ct => s.Refactor.PreviewRenameAsync(p!, ct)));

    public Task<SessionState> TxBegin(SessionRef p) => Interactive("BEGIN", ct => s.Sessions.TxAsync(p.SessionId, "begin", ct), p?.SessionId);
    // No deadline: a COMMIT cut short by one has an unknown outcome (SessionManager.TxEndLimit and the session's close bound them).
    public Task<SessionState> TxCommit(SessionRef p) => Worded(p?.SessionId, () => s.Sessions.TxAsync(p!.SessionId, "commit", OwnBound));
    public Task<SessionState> TxRollback(SessionRef p) => Worded(p?.SessionId, () => s.Sessions.TxAsync(p!.SessionId, "rollback", OwnBound));

    // ---- metadata ----
    public Task<DatabaseInfo[]> MetaDatabases(SessionRef p) => Interactive("Listing the databases", ct => s.Objects.DatabasesAsync(p, ct), p?.SessionId);
    public Task<SchemaSnapshot> MetaSnapshot(SnapshotParams p) => Task.Run(() => s.Metadata.Snapshot(p));
    public Task<SnapObject[]> MetaObjects(ObjectsParams p) => Task.Run(() => s.Metadata.Objects(p));
    public Task<ColumnMatch[]> MetaColumns(ColumnsParams p) => Task.Run(() => s.Metadata.Columns(p));
    public Task<SnapFk[]> MetaForeignKeys(ForeignKeysParams p) => Task.Run(() => s.Metadata.ForeignKeys(p));
    public Task<JobRef> MetaRefresh(RefreshParams p) => Task.FromResult(s.Metadata.Refresh(p));
    public Task<ObjectDetails> MetaObjectDetails(ObjectDetailsParams p) => Task.Run(() => s.Metadata.Details(p));
    public Task<DefinitionResult> MetaDefinition(DefinitionParams p) => Interactive("Reading the definition", p?.CancelId, ct => s.Objects.EditableDefinitionAsync(p!, ct), p?.SessionId);
    public Task<Dependency[]> MetaDependencies(DefinitionParams p) => Interactive("Reading the dependencies", p?.CancelId, ct => s.Refactor.DependenciesAsync(p!, ct), p?.SessionId);
    public Task<ObjectRef[]> MetaSearch(SearchParams p) => Task.Run(() => s.Metadata.Search(p));
    public Task<SqlText> MetaScript(ScriptParams p) => Interactive("Scripting the object", p?.CancelId, ct => s.Objects.ScriptAsync(p!, ct), p?.SessionId);
    public Task<RowCount[]> MetaRowCounts(RowCountsParams p) => Interactive("Loading row counts", p?.CancelId, ct => s.Objects.RowCountsAsync(p!, ct), p?.SessionId);
    public Task<CancelResult> MetaCancel(CallCancelParams p) =>
        Task.FromResult(new CancelResult { Cancelled = s.Calls.Cancel(p?.CancelId ?? throw QuerithmException.Invalid("meta.cancel needs a cancelId.")) });
    public Task<LinkedServersResult> MetaLinkedServers(SessionRef p) => Interactive("Listing linked servers", ct => s.Objects.LinkedServersAsync(Required(p, "meta.linkedServers"), ct), p?.SessionId);
    public Task<LinkedCatalogInfo[]> MetaLinkedCatalogs(LinkedServerRef p) => Worded(p?.SessionId, () => Bounded("Listing linked server catalogs", LinkedServerDeadline, ct => s.Objects.LinkedCatalogsAsync(Required(p, "meta.linkedCatalogs"), ct)));
    public Task<LinkedTablesResult> MetaLinkedTables(LinkedTablesParams p) => Worded(p?.SessionId, () => Bounded("Listing linked server tables", LinkedServerDeadline, ct => s.Objects.LinkedTablesAsync(Required(p, "meta.linkedTables"), ct)));
    public Task<LinkedTestResult> MetaTestLinkedServer(LinkedServerRef p) => Worded(p?.SessionId, () => Bounded("Testing the linked server", LinkedServerDeadline, ct => s.Objects.TestLinkedServerAsync(Required(p, "meta.testLinkedServer"), ct)));

    // ---- language ----
    public Task<CompletionItem[]> LangComplete(CompleteParams p) => s.Language.CompleteAsync(Required(p, "lang.complete"));
    public Task<Diagnostic[]> LangDiagnostics(DiagnosticsParams p) => s.Language.DiagnosticsAsync(Required(p, "lang.diagnostics"));
    public Task<CheckResult> LangCheck(CheckParams p) => s.Language.CheckAsync(Required(p, "lang.check"));
    public Task<FormatResult> LangFormat(FormatParams p) => s.Language.FormatAsync(Required(p, "lang.format"));
    public Task<SignatureHelp> LangSignature(SignatureParams p) => s.Language.SignatureAsync(Required(p, "lang.signature"));
    public Task<FoldingRange[]> LangFolding(FoldingParams p) => s.Language.FoldingAsync(Required(p, "lang.folding"));
    public Task<Classification> LangClassify(ClassifyParams p) => s.Language.ClassifyAsync(Required(p, "lang.classify"));

    /// <summary>A null params arrives as null: an invalid request (code invalid), not an internal error (Gemini review 2026-11-26).</summary>
    static T Required<T>(T? p, string method) where T : class => p ?? throw QuerithmException.Invalid($"{method} needs its params.");
    /// <summary>RPC boundary (§13): a known profile, bounded names; the names are user data and never logged.</summary>
    public Task LangUsageRecord(UsageRecordParams p)
    {
        ValidateUsageScope(p.ProfileId, p.Database);
        if (p.Items is null || p.Items.Length > CompletionUsageStore.MaxItemsPerCall || p.Items.Any(i => string.IsNullOrEmpty(i) || i.Length > CompletionUsageStore.MaxItemLength))
            throw QuerithmException.Invalid($"Up to {CompletionUsageStore.MaxItemsPerCall} items of 1–{CompletionUsageStore.MaxItemLength} characters.");
        return Task.Run(() => s.Usage.Record(p.ProfileId, p.Database, p.Items));
    }

    public Task<CompletionUsage[]> LangUsageList(UsageListParams p)
    {
        ValidateUsageScope(p.ProfileId, p.Database);
        return Task.Run(() => s.Usage.List(p.ProfileId, p.Database));
    }

    void ValidateUsageScope(string profileId, string database)
    {
        if (string.IsNullOrEmpty(profileId) || s.Profiles.Get(profileId) is null) throw QuerithmException.Invalid("Unknown profile.");
        if (string.IsNullOrEmpty(database) || database.Length > CompletionUsageStore.MaxItemLength) throw QuerithmException.Invalid("database must be 1–512 characters.");
    }

    public Task LangForget(LangForgetParams p)
    {
        s.Language.Forget(Required(p, "lang.forget").DocId);
        return Task.CompletedTask;
    }

    // ---- plans / trace / debug ----
    /// <summary>Returns at once: the plan runs as an execution (query.plan, query.done; query.cancel ends it, §11).</summary>
    public Task<QueryExecuteResult> PlanGet(PlanParams p) => Task.FromResult(s.Executions.Plan(p));
    // CPU-bound (up to 10 MB of text): off the RPC dispatcher thread.
    public Task<PlanParseResult> PlanParse(PlanParseParams p) => Task.Run(() => Core.Metadata.PlanParsing.Parse(s.Sessions.Providers, p));
    public Task<TraceRef> TraceStart(TraceStartParams p) => Interactive("Starting the trace", ct => s.Trace.StartAsync(p, ct), p?.SessionId);
    public Task TraceStop(TraceRef p) => s.Trace.StopAsync(p);
    public Task<DebugAttachResult> DebugAttach(DebugAttachParams p) => Interactive("Starting the debugger (the call did not reach the function)", ct => s.Debug.AttachAsync(p, ct), p?.SessionId);
    public Task DebugSetBreakpoint(DebugBreakpointParams p) => Interactive("Setting the breakpoint", ct => s.Debug.SetBreakpointAsync(p, ct));
    public Task DebugDropBreakpoint(DebugBreakpointParams p) => Interactive("Removing the breakpoint", ct => s.Debug.DropBreakpointAsync(p, ct));
    public Task DebugStep(DebugStepParams p) => s.Debug.StepAsync(p, OwnBound);
    public Task<DebugSource> DebugSourceGet(DebugSourceParams p) => Interactive("Reading the function source", ct => s.Debug.SourceAsync(p, ct));
    public Task DebugDetach(DebugRef p) => s.Debug.DetachAsync(p);

    // ---- history / settings ----
    public Task<HistoryEntry[]> HistoryList(HistoryListParams p) => Task.Run(() => s.History.List(p));
    public Task<HistoryEntry[]> HistorySearch(HistorySearchParams p) => Task.Run(() => s.History.Search(p));
    public Task<HistoryEntry> HistoryGet(HistoryGetParams p) => Task.Run(() => s.History.Get(p.Id));
    public Task<HistoryRetention> HistoryRetentionGet() => Task.Run(s.History.Retention);
    public Task<HistoryRetention> HistorySetRetention(HistoryRetention p) => Task.Run(() => s.History.SetRetention(p));
    public Task<SettingEntry[]> SettingsGet(SettingsGetParams p) => Task.FromResult(s.Settings.Get(p.Keys));

    readonly Lock _guardSettingGate = new();

    public Task SettingsSet(SettingEntry p)
    {
        if (p == null || string.IsNullOrEmpty(p.Key) || p.Key.Length > SettingsPatchLimits.MaxNameLength)
            throw QuerithmException.Invalid($"settings.set needs a key of 1–{SettingsPatchLimits.MaxNameLength} characters.");
        if (p.Key == QueryGuard.SettingKey)
        {
            // §13 rule 7: the Prod confirmations mode takes strict / risky / off (or legacy true / false); stored and applied atomically.
            if (QueryGuard.TryParseInput(p.ValueJson) is not var (mode, canonical))
                throw QuerithmException.Invalid("The production confirmation setting must be \"strict\", \"risky\" or \"off\".");
            return Task.Run(() => StoreWrite(() =>
            {
                lock (_guardSettingGate)
                {
                    s.Settings.Set(p.Key, canonical);
                    s.Executions.Guard.ProdMode = mode;
                }
                return true;
            }));
        }
        // Groups live in the profile_group table; the old key stays as stored and is never written again.
        if (p.Key == LegacyGroupsKey) throw QuerithmException.Invalid("Connection groups are not a setting; use the group methods.");
        if (p.ValueJson == null) throw QuerithmException.Invalid("settings.set needs a valid JSON value.");
        try { using var _ = System.Text.Json.JsonDocument.Parse(p.ValueJson); }
        catch (System.Text.Json.JsonException) { throw QuerithmException.Invalid("settings.set needs a valid JSON value."); }
        return Task.Run(() => StoreWrite(() =>
        {
            s.Settings.Set(p.Key, p.ValueJson);
            return true;
        }));
    }

    /// <summary>
    /// Members of an object setting, merged under the store's write lock (SettingsStore.Patch). Checked here first: a key
    /// and every member name 1–<see cref="SettingsPatchLimits.MaxNameLength"/> characters, at most
    /// <see cref="SettingsPatchLimits.MaxMembers"/> names in all, and never a key settings.set handles itself.
    /// </summary>
    public Task SettingsPatch(SettingsPatchParams p)
    {
        if (p == null || string.IsNullOrEmpty(p.Key) || p.Key.Length > SettingsPatchLimits.MaxNameLength)
            throw QuerithmException.Invalid($"settings.patch needs a key of 1–{SettingsPatchLimits.MaxNameLength} characters.");
        // §13 rule 7: the Prod confirmations mode takes "strict", "risky" or "off", through settings.set, never a merged object.
        if (p.Key == QueryGuard.SettingKey) throw QuerithmException.Invalid("The production confirmation setting is changed with settings.set.");
        if (p.Key == LegacyGroupsKey) throw QuerithmException.Invalid("Connection groups are not a setting; use the group methods.");
        var names = new List<string>();
        if (p.Set != null) names.AddRange(p.Set.Keys);
        if (p.SetWhenNew != null) names.AddRange(p.SetWhenNew.Keys);
        if (p.Remove != null) names.AddRange(p.Remove);
        if (names.Count > SettingsPatchLimits.MaxMembers)
            throw QuerithmException.Invalid($"settings.patch names at most {SettingsPatchLimits.MaxMembers} members.");
        foreach (var name in names)
            if (string.IsNullOrEmpty(name) || name.Length > SettingsPatchLimits.MaxNameLength)
                throw QuerithmException.Invalid($"A setting member name is 1–{SettingsPatchLimits.MaxNameLength} characters.");
        return Task.Run(() => StoreWrite(() =>
        {
            s.Settings.Patch(p.Key, p.Set, p.SetWhenNew, p.Remove);
            return true;
        }));
    }

    // ---- snippets (user data in store.db, never logged) ----
    public Task<Snippet[]> SnippetList() => Task.Run(s.Snippets.List);

    public Task<Snippet> SnippetSave(SnippetSaveParams p)
    {
        if (p?.Snippet == null) throw QuerithmException.Invalid("snippet.save needs a snippet.");
        return Task.Run(() => s.Snippets.Save(p.Snippet));
    }

    public Task SnippetDelete(SnippetRef p)
    {
        if (string.IsNullOrEmpty(p?.Id)) throw QuerithmException.Invalid("snippet.delete needs an id.");
        return Task.Run(() => s.Snippets.Delete(p.Id));
    }

    // ---- joins the user declared (user data in store.db, never logged) ----
    public Task<UserJoin[]> JoinList(UserJoinListParams p)
    {
        Required(p, "join.list");
        ValidateUsageScope(p.ProfileId, p.Database);
        return Task.Run(() => s.Joins.List(p.ProfileId, p.Database));
    }

    public Task<UserJoin> JoinSave(UserJoinSaveParams p)
    {
        if (p?.Join == null) throw QuerithmException.Invalid("join.save needs a join.");
        ValidateUsageScope(p.Join.ProfileId, p.Join.Database);
        UserJoinStore.Validate(p.Join);
        return Task.Run(() => s.Joins.Add(p.Join));
    }

    public Task JoinDelete(UserJoinRef p)
    {
        if (string.IsNullOrEmpty(p?.Id)) throw QuerithmException.Invalid("join.delete needs an id.");
        return Task.Run(() => s.Joins.Delete(p.Id));
    }

    // ---- activity monitor (Phase B) ----
    public Task<MonitorStartResult> MonitorStart(MonitorStartParams p) => Task.FromResult(s.Monitors.Start(p));
    public Task MonitorStop(MonitorRef p) => s.Monitors.StopAsync(p.MonitorId);
    public Task MonitorSetPanes(MonitorSetPanesParams p) { s.Monitors.SetPanes(p); return Task.CompletedTask; }
    public Task MonitorSetInterval(MonitorSetIntervalParams p) { s.Monitors.SetInterval(p); return Task.CompletedTask; }
    public Task MonitorSetTopQueries(MonitorTopQueriesParams p) { s.Monitors.SetTopQueries(p); return Task.CompletedTask; }
    public Task MonitorPause(MonitorRef p) { s.Monitors.Get(p.MonitorId).Pause(); return Task.CompletedTask; }
    public Task MonitorResume(MonitorRef p) { s.Monitors.Get(p.MonitorId).Resume(); return Task.CompletedTask; }
    public Task<MonitorTextsResult> MonitorTexts(MonitorTextsParams p) => Task.FromResult(s.Monitors.Texts(p));
    public Task<KillResult> MonitorKill(MonitorKillParams p) => s.Monitors.KillAsync(p);
    public Task<KillPreview> MonitorKillPreview(MonitorSessionParams p) => s.Monitors.KillPreviewAsync(p);
    public Task<Diagnosis> MonitorDiagnose(MonitorSessionParams p) => s.Monitors.DiagnoseAsync(p);
    public Task<WaitInfo> MonitorWaitInfo(WaitInfoParams p) => Task.FromResult(s.Monitors.WaitInfo(p));
    public Task<DeadlocksResult> MonitorDeadlocks(DeadlocksParams p) => s.Monitors.DeadlocksAsync(p);
    public Task<MonitorFileResult> MonitorDeadlockXml(DeadlockXmlParams p) => s.Monitors.DeadlockXmlAsync(p);
    public Task<RequestDetail> MonitorRequestDetail(MonitorSessionParams p) => s.Monitors.RequestDetailAsync(p);
    public Task<HistoryResult> MonitorHistory(HistoryParams p) => Task.FromResult(s.Monitors.History(p));
    public Task MonitorHistorySettings(HistorySettingsParams p) { s.Monitors.HistorySettings(p); return Task.CompletedTask; }
    public Task<MonitorFileResult> MonitorExport(MonitorExportParams p) => Task.Run(() => s.Monitors.Export(p));
    public Task<QueryStoreDatabasesResult> MonitorQueryStoreDatabases(QueryStoreDatabasesParams p) => s.Monitors.QueryStoreDatabasesAsync(p);
    public Task<QueryStoreResult> MonitorQueryStore(QueryStoreParams p) => s.Monitors.QueryStoreAsync(p);
    public Task<QueryStorePlan> MonitorQueryStorePlan(QueryStorePlanParams p) => s.Monitors.QueryStorePlanAsync(p);
    public Task<MonitorAlertsResult> MonitorAlerts(MonitorRef p) => Task.FromResult(s.Monitors.Alerts(p?.MonitorId));
    public Task<MonitorAlertsResult> MonitorSetAlertRules(MonitorAlertRulesParams p) => Task.Run(() => s.Monitors.SetAlertRules(p));
    public Task<MonitorAlertsResult> MonitorSnoozeAlert(MonitorAlertSnoozeParams p) => Task.FromResult(s.Monitors.SnoozeAlert(p));
    public Task<ExportChunk> ExportReadChunk(ExportChunkParams p)
    {
        var req = Required(p, "export.readChunk");
        return Task.Run(() => s.Monitors.Exporter.ReadChunk(req.Path, req.Offset));
    }

    public Task<QueryExecuteResult> BenchSynthetic(SyntheticParams p) => Task.FromResult(s.Executions.Synthetic(p));
}
