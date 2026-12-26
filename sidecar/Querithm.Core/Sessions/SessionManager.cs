using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core.Logging;
using Querithm.Core.Store;

namespace Querithm.Core.Sessions;

/// <summary>
/// The providers of this build. One per engine (a second for the same engine is a build error). Phase D merge model: a
/// <paramref name="hidden"/> engine's provider is listed (<see cref="Hidden"/>) but not registered — not offered, not used to
/// read connection strings, and its profiles are unsupported — until the dev setting exposes it.
/// </summary>
public sealed class ProviderRegistry(IEnumerable<IDbProvider> providers, IEnumerable<Engine>? hidden = null)
{
    static readonly IReadOnlyList<IDbProvider> NoHidden = [];
    readonly IReadOnlyList<IDbProvider> _all = providers.ToList();
    readonly HashSet<Engine> _hidden = [.. hidden ?? []];
    Dictionary<Engine, IDbProvider>? _byEngineCache;
    Dictionary<Engine, IDbProvider> _byEngine => _byEngineCache ??= _all.Where(p => !_hidden.Contains(p.Engine)).ToDictionary(p => p.Engine);

    /// <summary>Providers present in the build but not exposed.</summary>
    public IReadOnlyList<IDbProvider> Hidden => _hidden.Count == 0 ? NoHidden : _all.Where(p => _hidden.Contains(p.Engine)).ToList();

    /// <summary>
    /// Which engines stay hidden: every one in <paramref name="behindFlag"/> unless the dev setting lists it
    /// (<c>QUERITHM_DEV_ENGINES</c> or the <c>dev.engines</c> setting, comma-separated engine names).
    /// </summary>
    public static Engine[] HiddenEngines(IEnumerable<Engine> behindFlag, string? exposedList)
    {
        var exposed = (exposedList ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(t => Store.EnumText.TryParse<Engine>(t, out var e) ? e : (Engine?)null).OfType<Engine>().ToHashSet();
        return behindFlag.Where(e => !exposed.Contains(e)).ToArray();
    }

    public IDbProvider Get(Engine engine) =>
        _byEngine.TryGetValue(engine, out var p) ? p : throw new QuerithmException("unsupportedProfile", ProfileRules.Unavailable(engine));

    public IDbProvider? TryGet(Engine engine) => _byEngine.GetValueOrDefault(engine);

    /// <summary>
    /// The provider of a dialect, for calls that name no session. Two engines can share one (TiDB reads MySQL's, §16
    /// 2026-12-08): the lowest engine wins, whatever the registration order.
    /// </summary>
    public IDbProvider? ForDialect(Dialect dialect) => _byEngine.Values.Where(p => p.Dialect == dialect).MinBy(p => p.Engine);

    public IEnumerable<IDbProvider> All => _byEngine.Values;
}

/// <summary>Owns profiles' in-memory secrets, pools and sessions (§6).</summary>
public sealed class SessionManager : IAsyncDisposable
{
    readonly ProfileStore _profiles;
    readonly ProviderRegistry _providers;
    readonly INotifier _notifier;
    readonly ILogger _log;
    readonly ConcurrentDictionary<string, Session> _sessions = new();
    readonly ConcurrentDictionary<string, Pool> _pools = new();
    readonly ConcurrentDictionary<string, string?> _secrets = new();
    readonly ConcurrentDictionary<string, string?> _sshSecrets = new();
    readonly ConcurrentDictionary<string, byte> _prodConfirmed = new();
    /// <summary>Orders a first-run confirm against a session learning its database at its first connect (MarkConnected).</summary>
    readonly Lock _prodGate = new();
    readonly Timer _sweeper;

    public int MaxPerProfile { get; set; } = 8;

    /// <summary>Querithm's own server sessions (B1b): filled by every physical open, read by the monitor's kill guard.</summary>
    public Monitoring.ConnectionRegistry Registry { get; } = new();

    /// <summary>SSH tunnels for profiles behind a bastion; null = no tunnelling (tests without a data directory).</summary>
    public Ssh.SshTunnelManager? Tunnels { get; init; }

    public SessionManager(ProfileStore profiles, ProviderRegistry providers, INotifier notifier, ILogger log)
    {
        _profiles = profiles;
        _providers = providers;
        _notifier = notifier;
        _log = log;
        _profiles.Changed += id =>
        {
            Interlocked.Increment(ref _storedEpoch);
            _stored.TryRemove(id, out _);
        };
        // §6: pools live while any session is open + 5 min idle.
        _sweeper = new Timer(_ => _ = SweepAsync(), null, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60));
    }

    public ProviderRegistry Providers => _providers;

    public Profile GetProfile(string profileId) => _profiles.Get(profileId) ?? throw QuerithmException.NotFound("Profile", profileId);

    public Profile? TryGetProfile(string profileId) => _profiles.Get(profileId);

    /// <summary>
    /// A connection can be opened now without asking the user (Phase D0a readiness): background metadata refresh, the
    /// monitor and other unattended work check this, never a bare "a secret is remembered". A secret sign-in needs its
    /// secret; Windows/Kerberos need nothing; a browser or device-code sign-in only after the user signed in once in this
    /// sidecar; a file database needs the grant the shell injected; a memory database is reachable only through the session
    /// that owns it, so nothing unattended may open one (it would be a new, empty database).
    /// </summary>
    public bool CanOpen(Profile profile)
    {
        if (profile.Unsupported != null || _providers.TryGet(profile.Engine) == null) return false;
        switch (ProfileRules.LocationOf(profile))
        {
            case LocationKind.Memory: return false;
            case LocationKind.File when !_fileGrants.ContainsKey(profile.Id): return false;
        }
        if (ProfileRules.NeedsSecret(profile)) return HasCredentials(profile.Id);
        // PT10-1: a sign-in counts only for the settings it was made with (host, user, tenant…): an edit asks again.
        return !ProfileRules.Interactive(profile.Auth) || (_signedIn.TryGetValue(profile.Id, out var by) && SameConnectionSettings(by, profile));
    }

    /// <summary>
    /// Profiles whose browser or device-code sign-in succeeded in this sidecar (the driver caches the token), with the
    /// profile it succeeded for.
    /// </summary>
    readonly ConcurrentDictionary<string, Profile> _signedIn = new();

    /// <summary>File grants the shell injected at session.open / profile.test (Phase D0c); in memory only, never stored.</summary>
    readonly ConcurrentDictionary<string, FileGrant> _fileGrants = new();

    /// <summary>
    /// Remembers the grant the shell injected for a file profile (Phase D0c). The path is checked for shape here (absolute,
    /// normalized, no link) and registered with the log scrubber; a changed grant (another mode, a re-picked file) closes the
    /// connections built under the old one.
    /// </summary>
    public void RememberFileGrant(string profileId, FileGrant grant)
    {
        CheckGrantShape(grant);
        LogScrubber.RegisterPath(grant.Path);
        if (_fileGrants.TryGetValue(profileId, out var previous) && previous != grant) ForgetPools(profileId);
        _fileGrants[profileId] = grant;
    }

    public FileGrant? FileGrantFor(string profileId) => _fileGrants.GetValueOrDefault(profileId);

    /// <summary>Forgets the profile's grant and closes its pooled connections (grant.revoke, after its sessions closed).</summary>
    public void ForgetFileGrant(string profileId)
    {
        _fileGrants.TryRemove(profileId, out _);
        ForgetPools(profileId);
    }

    static QuerithmException GrantRefused(string code, string message) => new(code, message);

    /// <summary>The injected path must be what the shell's canonicalization produces: absolute, normalized, not a link.</summary>
    static void CheckGrantShape(FileGrant g)
    {
        var p = g.Path;
        if (string.IsNullOrEmpty(g.GrantId) || string.IsNullOrEmpty(p) || p.Length > 4096 || p.Contains('\0') || !Path.IsPathFullyQualified(p)
            || !string.Equals(Path.GetFullPath(p), p, StringComparison.Ordinal) || !(g.Identity.StartsWith("u:", StringComparison.Ordinal) || g.Identity.StartsWith("w:", StringComparison.Ordinal)))
            throw GrantRefused("fileGrant", "The database file grant is not valid. Pick the file again (Re-pick file…).");
        if (!Enum.IsDefined(g.Mode)) throw GrantRefused("fileGrant", "The database file grant has an unknown access mode. Pick the file again (Re-pick file…).");
    }

    /// <summary>
    /// The file at the grant's path must be the picked one, before the driver touches it and again after it opened it
    /// (closing the gap between the shell's check and the open). Missing → never created; replaced → never opened.
    /// </summary>
    public static void VerifyFile(FileGrant g)
    {
        string? actual;
        try
        {
            if (new FileInfo(g.Path).LinkTarget != null)
                throw GrantRefused("fileMoved", "The database file is no longer at the path it was picked from. Pick it again (Re-pick file…).");
            actual = FileIdentity.Of(g.Path);
        }
        catch (PlatformNotSupportedException ex) { throw GrantRefused("fileIdentity", ex.Message + " File databases cannot be opened safely."); }
        catch (IOException) { actual = null; }
        catch (UnauthorizedAccessException) { actual = null; }
        if (actual == null) throw GrantRefused("fileMissing", "The database file is gone (deleted, moved or on a drive that is not connected). Pick it again (Re-pick file…).");
        if (actual != g.Identity) throw GrantRefused("fileReplaced", "The file at that path is not the one that was picked (it was replaced). Pick it again (Re-pick file…).");
    }

    /// <summary>Raised when a profile's secrets and pools are dropped (disconnect, delete): its monitors stop.</summary>
    public event Action<string>? ProfileForgotten;

    /// <summary>Remembers the secret Rust injected so pooled connections can be opened later.</summary>
    public void RememberSecret(string profileId, string? secret)
    {
        LogScrubber.RegisterSecret(secret);
        var changed = secret != null && _secrets.TryGetValue(profileId, out var previous) && previous != secret;
        if (secret != null || !_secrets.ContainsKey(profileId)) _secrets[profileId] = secret;
        // A changed password must authenticate instead of reusing an old login. Stored first: whatever sees the new
        // credential epoch (ForgetPools) opens with the new secret.
        if (changed) ForgetPools(profileId);
    }

    /// <summary>The SSH password or key passphrase Rust injected for the profile's tunnel.</summary>
    public void RememberSshSecret(string profileId, string? secret)
    {
        LogScrubber.RegisterSecret(secret);
        if (secret != null && _sshSecrets.TryGetValue(profileId, out var previous) && previous != secret) NextCredentialEpoch(profileId);
        if (secret != null || !_sshSecrets.ContainsKey(profileId)) _sshSecrets[profileId] = secret;
    }

    readonly ConcurrentDictionary<string, long> _credentialEpoch = new();

    /// <summary>
    /// Changes whenever the profile's connections are rebuilt (a new secret, a profile edit, a disconnect): background work
    /// muted after the server rejected its sign-in (the blocking check) may try again — never with the same secret.
    /// </summary>
    public long CredentialEpoch(string profileId) => _credentialEpoch.GetValueOrDefault(profileId);

    void NextCredentialEpoch(string profileId) => _credentialEpoch.AddOrUpdate(profileId, 1, (_, v) => v + 1);

    /// <summary>
    /// Opens a physical connection for the profile: directly, or through its SSH tunnel — the provider's
    /// profile is re-pointed at the local forward while the connect window that admits the driver's socket is held.
    /// </summary>
    public async Task<System.Data.Common.DbConnection> OpenConnectionAsync(Profile profile, IDbProvider provider, string? secret, string? sshSecret, string? database,
        CancellationToken ct, Ssh.SshTunnelManager.Tunnel? tunnel = null, string? kind = Monitoring.ConnectionRegistry.Kinds.Pool, FileGrant? file = null)
    {
        // An engine of this process works on the thread that calls it: the pool keeps one more for as long as the connection is open.
        var thread = provider.Traits.RunsInThisProcess ? PoolThreads.Hold() : null;
        System.Data.Common.DbConnection conn;
        try
        {
            conn = await OpenPhysicalAsync(profile, provider, secret, sshSecret, database, ct, tunnel, file, helper: kind == Monitoring.ConnectionRegistry.Kinds.Dedicated).ConfigureAwait(false);
        }
        catch
        {
            thread?.Dispose();
            throw;
        }
        if (thread != null) OnceClosed(conn, thread.Dispose);
        if (kind == null || provider.Activity is not { } activity) return conn;
        // B1b: identity before anyone gets the connection. A failed connection (e.g. killed during its registration window)
        // is an ordinary open failure (K9).
        try
        {
            var key = await activity.IdentityAsync(conn, ct).ConfigureAwait(false);
            Registry.Register(conn, key, kind, activity.ConnectionToken(conn), activity.ConnectionToken);
            return conn;
        }
        // The server refused the read itself on a working connection (an explicit DENY, a compatible server without the
        // view): the connection still serves queries, and every kill is refused while it is open (§6 rule 7). Not for the
        // monitor's own connections: the monitor must recognise itself (K6), so it reports the failure instead.
        catch (IdentityUnavailableException ex) when (conn.State == System.Data.ConnectionState.Open
            && kind is Monitoring.ConnectionRegistry.Kinds.Pool or Monitoring.ConnectionRegistry.Kinds.Dedicated)
        {
            Registry.RegisterUnidentified(conn, kind, activity.ConnectionToken(conn), ex.Message);
            _log.LogWarning("Connection for profile {Profile} is not identified ({Reason}); the activity monitor refuses kills while it is open", profile.Id, ex.Message);
            return conn;
        }
        catch
        {
            try { await conn.DisposeAsync().ConfigureAwait(false); } catch { /* already broken */ }
            throw;
        }
    }

    async Task<System.Data.Common.DbConnection> OpenPhysicalAsync(Profile profile, IDbProvider provider, string? secret, string? sshSecret, string? database,
        CancellationToken ct, Ssh.SshTunnelManager.Tunnel? tunnel, FileGrant? file, bool helper = false)
    {
        if (ProfileRules.LocationOf(profile) == LocationKind.File)
        {
            // Phase D0c: only the grant the shell injected for this profile, checked around the open.
            file ??= _fileGrants.GetValueOrDefault(profile.Id);
            if (file == null || file.GrantId != profile.File?.GrantId)
                throw GrantRefused("fileGrant", "This connection has no access to its database file. Pick the file again (Re-pick file…).");
            VerifyFile(file);
            HelperFile? held = null;
            var oneMode = provider.Traits.OneAccessModePerFile;
            if (oneMode && helper) held = HoldForHelper(file);
            System.Data.Common.DbConnection opened;
            var waited = Stopwatch.StartNew(); // one limit for every wait of this open
            for (var attempt = 0; ; attempt++)
            {
                var helperStarts = Interlocked.Read(ref _helperStarts);
                var stillHeld = oneMode && !helper && await WaitForHelpersAsync(file, waited, ct).ConfigureAwait(false);
                if (oneMode && !helper && AfterHelperWaitSeam is { } seam) await seam().ConfigureAwait(false);
                try
                {
                    opened = await provider.OpenAsync(profile, null, database, file, ct).ConfigureAwait(false);
                    break;
                }
                catch (Exception) when (held != null)
                {
                    ReleaseHelper(file.Identity, held);
                    throw;
                }
                catch (Exception ex) when (oneMode && !helper && ex is not OperationCanceledException && !ct.IsCancellationRequested)
                {
                    // A helper that started after the wait (or a second one after the first closed) took the file in the
                    // other mode: wait for it and open once more. Past the wait the reason is that read, not other tabs.
                    if (attempt == 0 && !stillHeld && (Interlocked.Read(ref _helperStarts) != helperStarts || OtherModeHelper(file) != null)) continue;
                    if (OtherModeHelper(file) is { } mode) throw HelperHoldsFile(mode);
                    throw;
                }
            }
            if (held != null) OnceClosed(opened, () => ReleaseHelper(file.Identity, held)); // its caller disposes it after the read
            try { VerifyFile(file); }
            catch
            {
                try { await opened.DisposeAsync().ConfigureAwait(false); } catch { /* closing a refused file */ }
                throw;
            }
            return opened;
        }
        var conn = await OpenTransportAsync(profile, provider, secret, sshSecret, database, ct, tunnel).ConfigureAwait(false);
        if (ProfileRules.Interactive(profile.Auth) && !string.IsNullOrEmpty(profile.Id)) _signedIn[profile.Id] = profile;
        return conn;
    }

    /// <summary>
    /// Helper connections (<see cref="Monitoring.ConnectionRegistry.Kinds.Dedicated"/>: the metadata read a closed tab still
    /// asked for) open or opening on one file, by its identity, with the access mode they opened in.
    /// </summary>
    sealed class HelperFile(FileAccessMode mode)
    {
        public FileAccessMode Mode { get; } = mode;
        public int Count;
        public TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    readonly Dictionary<string, HelperFile> _helperFiles = new(StringComparer.Ordinal);

    /// <summary>
    /// How long a tab's connection to a file waits for helper connections that opened it in the other access mode (DuckDB
    /// holds one mode per file in a process). A helper reads and closes; past this the open goes ahead and the provider says
    /// why it cannot. Settable for tests.
    /// </summary>
    internal TimeSpan HelperWaitLimit { get; set; } = TimeSpan.FromSeconds(15);

    HelperFile HoldForHelper(FileGrant file)
    {
        lock (_helperFiles)
        {
            // A second helper in the other mode joins the first: the provider refuses it, as before, and it lets go at once.
            if (!_helperFiles.TryGetValue(file.Identity, out var h)) _helperFiles[file.Identity] = h = new HelperFile(file.Mode);
            h.Count++;
            Interlocked.Increment(ref _helperStarts);
            return h;
        }
    }

    void ReleaseHelper(string identity, HelperFile h)
    {
        lock (_helperFiles)
        {
            if (--h.Count > 0) return;
            if (_helperFiles.TryGetValue(identity, out var current) && current == h) _helperFiles.Remove(identity);
        }
        h.Released.TrySetResult();
    }

    /// <summary>Runs <paramref name="release"/> once, when the connection closes: for what is held as long as it is open.</summary>
    static void OnceClosed(System.Data.Common.DbConnection c, Action release)
    {
        var released = 0;
        void OnState(object? _, System.Data.StateChangeEventArgs e)
        {
            if (e.CurrentState == System.Data.ConnectionState.Open || Interlocked.Exchange(ref released, 1) != 0) return;
            c.StateChange -= OnState;
            release();
        }
        c.StateChange += OnState;
        // Closed before the handler was attached (a broken open): let go now.
        if (c.State != System.Data.ConnectionState.Open && Interlocked.Exchange(ref released, 1) == 0)
        {
            c.StateChange -= OnState;
            release();
        }
    }

    /// <summary>
    /// The 2026-12-06 flake (SignInMatrixFileEnginesTests, DuckDB): a run's metadata read, queued for a tab that then closed,
    /// reads the file on a connection of its own with the grant as it was (writes allowed). A tab opened right after in the
    /// other mode (read-only) collided with it: "already open with writes allowed". The tab now waits for such helpers to
    /// close, bounded by <see cref="HelperWaitLimit"/> and its own token; in the same mode it shares the file at once.
    /// </summary>
    /// <returns>True when a helper still holds the file in the other mode after <see cref="HelperWaitLimit"/>.</returns>
    /// <remarks>
    /// Waits again for a helper that started after the one waited for closed (one limit in all). A helper that starts after
    /// this returns is met by the open's single retry (<see cref="OpenPhysicalAsync"/>, OPEN-ITEMS 2026-12-07).
    /// </remarks>
    async Task<bool> WaitForHelpersAsync(FileGrant file, Stopwatch waited, CancellationToken ct)
    {
        while (true)
        {
            Task released;
            lock (_helperFiles)
            {
                if (!_helperFiles.TryGetValue(file.Identity, out var h) || h.Mode == file.Mode) return false;
                released = h.Released.Task;
            }
            var left = HelperWaitLimit - waited.Elapsed;
            try
            {
                if (left <= TimeSpan.Zero) throw new TimeoutException();
                await released.WaitAsync(left, ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                _log.LogInformation("A metadata read still holds the file in the other access mode after {Seconds:0} s; the tab opens it anyway", HelperWaitLimit.TotalSeconds);
                return true;
            }
        }
    }

    /// <summary>Helpers started (any file): an open that failed sees whether one began meanwhile.</summary>
    long _helperStarts;

    /// <summary>Test seam: runs after the tab's wait for helpers and before its open.</summary>
    internal Func<Task>? AfterHelperWaitSeam { get; set; }

    /// <summary>The access mode a helper holds <paramref name="file"/> in, when it is not the tab's.</summary>
    FileAccessMode? OtherModeHelper(FileGrant file)
    {
        lock (_helperFiles) return _helperFiles.TryGetValue(file.Identity, out var h) && h.Mode != file.Mode ? h.Mode : null;
    }

    /// <summary>After the bounded wait, the tab's open failed because a background metadata read still holds the file.</summary>
    internal static QuerithmException HelperHoldsFile(FileAccessMode helperMode) => new("fileBusy",
        $"A metadata read in the background still holds this database file {(helperMode == FileAccessMode.ReadWrite ? "with writes allowed" : "read-only")}, " +
        "and the file can be open in one access mode at a time. Try again in a moment: the read lets go of the file when it ends.");

    async Task<System.Data.Common.DbConnection> OpenTransportAsync(Profile profile, IDbProvider provider, string? secret, string? sshSecret, string? database,
        CancellationToken ct, Ssh.SshTunnelManager.Tunnel? tunnel)
    {
        if (profile.Ssh == null)
            return await OpenProviderWithTlsGuardAsync(profile, profile, provider, secret, database, ct).ConfigureAwait(false);
        var (host, port, refusal) = provider.TunnelTarget(profile);
        if (refusal != null) throw new QuerithmException("sshTarget", refusal);
        if (tunnel == null)
        {
            if (Tunnels == null) throw new QuerithmException("sshUnavailable", "SSH tunnels are not available in this build.");
            // The sweep may close an unused one between the two: the next one asked for is new.
            do tunnel = await Tunnels.EnsureAsync(profile, sshSecret, host, port, ct).ConfigureAwait(false);
            while (!tunnel.TryUse());
        }
        else tunnel.TryUse();
        System.Data.Common.DbConnection? conn = null;
        try
        {
            var (routed, _) = provider.RouteThrough(profile, tunnel.Local.Address.ToString(), tunnel.Local.Port);
            using (tunnel.Expect(provider.TunnelConnectsPerOpen(routed)))
                conn = await OpenProviderWithTlsGuardAsync(profile, routed, provider, secret, database, ct).ConfigureAwait(false);
            _viaTunnel.AddOrUpdate(conn, tunnel);
            provider.RunsThroughTunnel(conn, () => tunnel.Alive);
            return conn;
        }
        catch (Exception ex) when (conn == null && ex is not (QuerithmException or OperationCanceledException) && !ct.IsCancellationRequested && !provider.ServerAnswered(ex))
        {
            // Each driver words it as a server that hung up. The SSH server is asked, so that the user looks in the right place.
            if (!tunnel.Alive || await tunnel.ReachesTargetAsync(TunnelProbeLimit, ct).ConfigureAwait(false)) throw;
            _log.LogInformation("Profile {Profile}: the SSH server did not reach the target ({Message})", profile.Id, LogScrubber.Scrub(ex.Message));
            throw new QuerithmException("sshNoAnswer", TunnelTexts.NoAnswer(host.Contains(':') ? $"[{host}]:{port}" : $"{host}:{port}"));
        }
        finally { tunnel.Used(conn); }
    }

    /// <summary>How long a failed open waits to learn whether the SSH server reaches the target. Settable for tests.</summary>
    internal TimeSpan TunnelProbeLimit { get; set; } = TimeSpan.FromSeconds(2);

    static async Task<System.Data.Common.DbConnection> OpenProviderWithTlsGuardAsync(Profile originalProfile, Profile targetProfile,
        IDbProvider provider, string? secret, string? database, CancellationToken ct)
    {
        try
        {
            return await provider.OpenAsync(targetProfile, secret, database, null, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not QuerithmException && provider.ClassifyTlsCertificateError(ex, originalProfile) is { } cert)
        {
            var clean = cert with
            {
                Host = LogScrubber.Scrub(cert.Host),
                Message = LogScrubber.Scrub(cert.Message),
                Detail = cert.Detail != null ? LogScrubber.Scrub(cert.Detail) : null,
            };
            throw new QuerithmException("tlsCertificateUntrusted", clean.Message, clean);
        }
    }

    readonly System.Runtime.CompilerServices.ConditionalWeakTable<System.Data.Common.DbConnection, Ssh.SshTunnelManager.Tunnel> _viaTunnel = new();

    /// <summary>False for a connection whose SSH tunnel has closed: the pool drops it instead of failing the next query.</summary>
    public bool TransportAlive(System.Data.Common.DbConnection connection) =>
        !_viaTunnel.TryGetValue(connection, out var t) || t.Alive;

    /// <summary>A connection outside the pools (debugger target/control, monitor) with the remembered secrets.</summary>
    public Task<System.Data.Common.DbConnection> OpenDedicatedAsync(Profile profile, IDbProvider provider, string? database, CancellationToken ct,
        string kind = Monitoring.ConnectionRegistry.Kinds.Dedicated, Func<Profile, Profile>? configure = null) =>
        // Phase D0d: a helper never opens a fresh in-memory database in place of the tab's.
        ProfileRules.LocationOf(profile) == LocationKind.Memory
            ? throw new QuerithmException("memoryDedicated", "An in-memory database is reachable only through the tab that owns it.")
            : OpenRememberedAsync(profile, provider, database, ct, kind, configure);

    Task<System.Data.Common.DbConnection> OpenRememberedAsync(Profile profile, IDbProvider provider, string? database, CancellationToken ct,
        string kind = Monitoring.ConnectionRegistry.Kinds.Pool, Func<Profile, Profile>? configure = null)
    {
        // Capture credentials first, then validate their epoch and endpoint. An edit after this check can only leave
        // us with the old endpoint's old credentials; a queued pool factory can never read a new endpoint's secret.
        var epoch = CredentialEpoch(profile.Id);
        var secret = SecretFor(profile.Id);
        var sshSecret = SshSecretFor(profile.Id);
        profile = Current(profile);
        if (epoch != CredentialEpoch(profile.Id)) throw ProfileChanged();
        if (configure != null) profile = configure(profile);
        return OpenConnectionAsync(profile, provider, secret, sshSecret, database, ct, kind: kind);
    }

    /// <summary>Reads the identity again when the driver reconnected underneath a reused pool connection (O17).</summary>
    /// <summary>
    /// Reads the identity again when the driver reconnected underneath the connection (no I/O otherwise): on reuse (O17)
    /// and right after every execution, the moment a reconnect inside a run can have happened (O2).
    /// </summary>
    public async Task ReidentifyAsync(PhysicalConnection p, CancellationToken ct)
    {
        if (p.Pool.Provider.Activity is not { } activity) return;
        var token = activity.ConnectionToken(p.Db);
        if (Registry.TokenOf(p.Db) == token) return;
        try
        {
            var key = await activity.IdentityAsync(p.Db, ct).ConfigureAwait(false);
            Registry.Register(p.Db, key, Monitoring.ConnectionRegistry.Kinds.Pool, token, activity.ConnectionToken);
        }
        catch (IdentityUnavailableException ex) when (p.Db.State == System.Data.ConnectionState.Open)
        {
            Registry.RegisterUnidentified(p.Db, Monitoring.ConnectionRegistry.Kinds.Pool, token, ex.Message);
        }
        Registry.Attach(p);
    }

    public string? SshSecretFor(string profileId) => _sshSecrets.TryGetValue(profileId, out var s) ? s : null;

    public bool HasCredentials(string profileId) => _secrets.ContainsKey(profileId);

    /// <summary>For dedicated (non-pooled) connections such as the debugger's target/control pair.</summary>
    public string? SecretFor(string profileId) => _secrets.TryGetValue(profileId, out var s) ? s : null;

    public void ForgetProfile(string profileId)
    {
        ForgetCredentials(profileId);
        _fileGrants.TryRemove(profileId, out _);
        ProfileForgotten?.Invoke(profileId);
    }

    /// <summary>Discard credentials bound to a previous endpoint without disturbing pinned transactions or file grants.</summary>
    public void ForgetCredentials(string profileId)
    {
        _secrets.TryRemove(profileId, out _);
        _sshSecrets.TryRemove(profileId, out _);
        _signedIn.TryRemove(profileId, out _);
        ForgetPools(profileId);
    }

    /// <summary>Closes idle pooled connections for a profile; busy ones finish and are dropped on return.</summary>
    /// <param name="keepTunnels">
    /// The connection settings did not change (<see cref="SameConnectionSettings"/>: a rename, the environment, the
    /// timeouts): the profile's SSH tunnels still go where it says, and a pinned connection (an open transaction) runs
    /// through one, so closing them would end that transaction where the same edit without a tunnel keeps it.
    /// </param>
    public void ForgetPools(string profileId, bool keepTunnels = false)
    {
        NextCredentialEpoch(profileId);
        foreach (var (key, pool) in _pools.Where(kv => kv.Value.Profile.Id == profileId).ToList())
        {
            _pools.TryRemove(key, out _);
            _ = pool.CloseAllAsync();
        }
        // Settings may have changed (bastion, key): the next connection opens a new tunnel.
        if (!keepTunnels) Tunnels?.Close(profileId);
        // Driver state built with the old secret or settings goes too (L19). Hidden engines can hold some as well.
        foreach (var provider in _providers.All.Concat(_providers.Hidden)) provider.ForgetConnections(profileId);
    }

    /// <summary>Raised after a session is registered (Phase D0d: session-owned sessions get a metadata scope).</summary>
    public event Action<Session>? SessionOpened;
    /// <summary>Raised when a close is accepted, before the connection closes: the session's executions are cancelled then.</summary>
    public event Action<Session>? SessionClosing;
    /// <summary>Raised after a session closed: its connection is gone and its session-local metadata is dropped.</summary>
    public event Action<Session>? SessionClosed;
    /// <summary>Raised when a session's transaction ended (commit, rollback, implicit end) — deferred metadata refreshes run then.</summary>
    public event Action<Session>? TransactionEnded;

    /// <summary>
    /// How long a close waits for the session's runs and helpers to let go of its connection before closing it anyway:
    /// longer than the cancel escalation (§7: two grace periods). Settable for tests.
    /// </summary>
    internal TimeSpan CloseWaitLimit { get; set; } = TimeSpan.FromSeconds(15);

    public const string MemoryLostMessage =
        "The in-memory database is gone: its connection closed, and its data went with it. Open a new tab on the connection to start an empty one.";

    public SessionOpenResult Open(SessionOpenParams p)
    {
        var profile = GetProfile(p.ProfileId);
        var provider = _providers.TryGet(profile.Engine);
        if (ProfileRules.Validate(profile, provider) is { } invalid)
            throw new QuerithmException(profile.Unsupported != null || provider == null ? "unsupportedProfile" : "invalidProfile", invalid);
        if (profile.PasswordRetention is "once" or "session" or "duration" && ProfileRules.NeedsSecret(profile) && p.Secret == null)
            throw new QuerithmException("needsSecret", "Enter the password again to open a new connection.");
        if (ProfileRules.LocationOf(profile) == LocationKind.File)
        {
            // The shell injects the profile's own grant; anything else (none, another profile's) is refused here too.
            if (p.FileGrant is not { } grant || grant.GrantId != profile.File?.GrantId)
                throw GrantRefused("fileGrant", "This connection has no access to its database file. Pick the file again (Re-pick file…).");
            RememberFileGrant(profile.Id, grant);
        }
        RememberSecret(profile.Id, p.Secret);
        if (profile.Ssh != null) RememberSshSecret(profile.Id, p.SshSecret);
        var database = p.Database ?? profile.DatabaseDefault ?? provider!.Traits.DefaultDatabase;
        var owned = provider!.LifetimeFor(profile) == ConnectionLifetime.SessionOwned;
        var inMemory = ProfileRules.LocationOf(profile) == LocationKind.Memory;
        // A memory database lives on one connection: a pool would hand every execution a new, empty one.
        if (inMemory && !owned) throw new QuerithmException("invalidProfile", "This engine cannot keep an in-memory database for a tab.");
        var session = new Session(Ulid.NewId(), profile, provider, database) { SessionOwned = owned, InMemory = inMemory };
        _sessions[session.Id] = session;
        SessionOpened?.Invoke(session);
        // §6 rule 1: lazy — nothing is dialed here.
        return new SessionOpenResult { SessionId = session.Id, Database = database, ServerVersion = owned ? null : PoolFor(profile, provider, database).ServerVersion };
    }

    public Session Get(string sessionId) =>
        _sessions.TryGetValue(sessionId, out var s) && !s.Closed ? s : throw QuerithmException.NotFound("Session", sessionId);

    public IEnumerable<Session> All => _sessions.Values;

    /// <summary>The refusal for a tab (or a helper working for it) whose profile's connection settings were edited since it opened.</summary>
    public const string ProfileChangedMessage = "The connection settings of this profile changed: reconnect the tab.";

    static QuerithmException ProfileChanged() => new("profileChanged", ProfileChangedMessage);

    /// <summary>
    /// Whether the tab's next run may open a connection (<see cref="AcquireAsync"/>): not once its profile was edited or deleted,
    /// nor without its credentials. An edit drops those first, then closes the tunnels, and is stored last. Never throws: it is
    /// asked while a run ends, and a profile that cannot be read promises nothing.
    /// </summary>
    internal bool MayReconnect(Session s)
    {
        try { return HasCredentials(s.Profile.Id) && Stored(s.Profile.Id) is { } stored && SameConnectionSettings(s.Profile, stored); }
        catch (Exception ex)
        {
            _log.LogWarning("Session {Id}: reading its profile after the tunnel closed failed: {Message}", s.Id, ex.Message);
            return false;
        }
    }

    /// <summary>
    /// The settings a connection is built from — where it goes, as whom and how (engine, location, file, host, port, sign-in,
    /// user, TLS, SSH, options). Not the name, colour, environment, retention, timeouts or default database: those never send
    /// a connection somewhere else.
    /// </summary>
    public static bool SameConnectionSettings(Profile a, Profile b) =>
        a.Id == b.Id && a.Engine == b.Engine && (a.Location ?? LocationKind.Server) == (b.Location ?? LocationKind.Server) && a.File == b.File
        && a.Host == b.Host && a.Port == b.Port && a.Auth == b.Auth && a.Username == b.Username
        && a.TlsMode == b.TlsMode && a.TrustCert == b.TrustCert && a.CaPath == b.CaPath && a.Ssh == b.Ssh
        && (a.Options ?? []).OrderBy(kv => kv.Key, StringComparer.Ordinal).SequenceEqual((b.Options ?? []).OrderBy(kv => kv.Key, StringComparer.Ordinal));

    /// <summary>
    /// PT10-1: the profile a pool is built from is the STORED one, never a caller's copy. A copy whose connection settings
    /// differ from the stored profile (a tab opened before a host edit) is refused: its connections would go to the old
    /// server with the current secret, or serve a new tab from the old server. A profile that is not stored (tests, a
    /// deleted profile whose tabs are closing) is used as given.
    /// </summary>
    Profile Current(Profile snapshot)
    {
        if (string.IsNullOrEmpty(snapshot.Id) || Stored(snapshot.Id) is not { } stored) return snapshot;
        return SameConnectionSettings(snapshot, stored) ? stored : throw ProfileChanged();
    }

    /// <summary>
    /// The pool for the profile's current settings. Keyed by the profile's credential epoch (bumped by every
    /// <see cref="ForgetPools"/>: an edit, a new secret, a changed grant), so a pool built before an edit is never found
    /// again under the current key; one created by a borrow that raced the edit is removed here instead of being shared.
    /// Nothing here waits or does I/O.
    /// </summary>
    public Pool PoolFor(Profile profile, IDbProvider provider, string? database)
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var epoch = CredentialEpoch(profile.Id);
            var current = Current(profile);
            // Phase D0e: exact names — PostgreSQL's "Sales" and "sales" are two databases and never share a pool.
            var key = provider.DatabaseScopedConnections ? $"{profile.Id}#{epoch}|{database}" : $"{profile.Id}#{epoch}";
            var pool = _pools.GetOrAdd(key, k =>
            {
                var created = new Pool(k, current, provider, provider.DatabaseScopedConnections ? database : null,
                    (db, ct) => OpenRememberedAsync(current, provider, db, ct), MaxPerProfile, _log, TransportAlive,
                    ReidentifyAsync);
                created.Opened += Registry.Attach;
                // The profile's other pools (PostgreSQL has one per database) reach the same server.
                created.Lost += () => { foreach (var other in _pools.Values) if (other != created && other.Profile.Id == current.Id) other.Doubt(); };
                return created;
            });
            if (CredentialEpoch(profile.Id) == epoch && SameConnectionSettings(pool.Profile, Current(profile))) return pool;
            // An edit or a new secret landed meanwhile: this pool belongs to the old settings (busy connections finish and
            // are dropped on return).
            if (_pools.TryRemove(new KeyValuePair<string, Pool>(key, pool))) _ = pool.CloseAllAsync();
        }
        throw ProfileChanged();
    }

    /// <summary>The pool for a pooled session; refused once its profile's connection settings changed (PT10-1).</summary>
    public Pool PoolFor(Session s) => PoolFor(s.Profile, s.Provider, s.Database);

    static string SessionPoolKey(Session s) => $"{s.Profile.Id}|session:{s.Id}";
    static bool IsSessionPoolKey(string key) => key.Contains("|session:", StringComparison.Ordinal);

    /// <summary>Tests only: the pools the manager lists.</summary>
    internal int PoolCount => _pools.Count;

    /// <summary>Tests only: runs the idle sweep now.</summary>
    internal Task SweepNowAsync() => SweepAsync();

    /// <summary>
    /// Phase D0d: the one-slot pool behind a session-owned connection, so it goes through the same probing and lifecycle
    /// rules (identity read, no I/O under the lock, discard once) as pooled ones. Removed when the session closes.
    /// </summary>
    Pool PoolForSession(Session s) => _pools.GetOrAdd(SessionPoolKey(s), k =>
    {
        var pool = new Pool(k, s.Profile, s.Provider, s.Database,
            (db, ct) => OpenRememberedAsync(s.Profile, s.Provider, db, ct), 1, _log, TransportAlive, ReidentifyAsync);
        pool.Opened += Registry.Attach;
        return pool;
    });

    /// <summary>
    /// A unit of work on the session's connection (Phase D0d). For a session-owned connection it holds the session's
    /// execution lock, so helpers (definitions, metadata refresh, compare reads) never run a command beside an execution
    /// and wait for it instead; <paramref name="lockHeld"/> = the caller already holds it. Pooled sessions borrow as before.
    /// Closing the session cancels the wait and <see cref="SessionLease.Token"/>.
    /// <para>
    /// So does a read on the pinned connection of a tab with an open transaction where a stop names the connection
    /// (<see cref="EngineTraits.CancelsOnlyThroughProvider"/>: TiDB's KILL QUERY, a side-connection round trip): the lock is
    /// held until the read's stop, its undo and the state read are over, so none of them meets the tab's next run, COMMIT or
    /// database switch (OPEN-ITEMS 2026-12-09).
    /// </para>
    /// </summary>
    public async Task<SessionLease> LeaseAsync(Session s, CancellationToken ct, bool lockHeld = false)
    {
        var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, s.Closing.Token);
        var locked = false;
        try
        {
            async Task LockAsync()
            {
                await s.ExecLock.WaitAsync(linked.Token).ConfigureAwait(false);
                locked = true;
                // Granted as the close began: the close is waiting for this lock to close the connection.
                if (s.Closed) throw QuerithmException.NotFound("Session", s.Id);
            }
            var pinnedNeedsLock = s.Provider.Traits.CancelsOnlyThroughProvider;
            if (!lockHeld && (s.SessionOwned || (pinnedNeedsLock && s.Pinned != null))) await LockAsync().ConfigureAwait(false);
            var (conn, borrowed) = await AcquireAsync(s, null, linked.Token, helper: true).ConfigureAwait(false);
            if (pinnedNeedsLock && !borrowed && !locked && !lockHeld)
            {
                // A BEGIN pinned the connection in between: wait for the tab, then take what it has by then.
                await LockAsync().ConfigureAwait(false);
                (conn, borrowed) = await AcquireAsync(s, null, linked.Token, helper: true).ConfigureAwait(false);
            }
            return new SessionLease(this, s, conn, borrowed, locked, linked);
        }
        catch
        {
            if (locked) s.ExecLock.Release();
            linked.Dispose();
            throw;
        }
    }

    public sealed class SessionLease(SessionManager owner, Session session, PhysicalConnection conn, bool borrowed, bool locked, CancellationTokenSource token) : IAsyncDisposable
    {
        public PhysicalConnection Conn { get; } = conn;

        /// <summary>The caller's token, also cancelled when the session starts closing: use it for the work on <see cref="Conn"/>.</summary>
        public CancellationToken Token { get; } = token.Token;

        public async ValueTask DisposeAsync()
        {
            try { await owner.ReleaseAsync(session, Conn, borrowed).ConfigureAwait(false); }
            finally
            {
                if (locked) session.ExecLock.Release();
                token.Dispose();
            }
        }
    }

    /// <summary>
    /// A pinned connection that closed under its session (Phase D0d): discarded once; an in-memory database is marked lost,
    /// so the next use reports it instead of silently opening an empty one. Returns the message for the tab.
    /// </summary>
    public async Task<string> ConnectionLostAsync(Session s, PhysicalConnection conn)
    {
        if (s.Pinned == conn) s.Pinned = null;
        var ended = s.TxState != TxState.None;
        if (ended && !s.InMemory) s.TransactionLost(); // a lost in-memory database says so itself
        s.TxState = TxState.None;
        s.TxStartedAt = null;
        // Marked lost before anyone hears the transaction ended: a deferred refresh must not start against the lost
        // in-memory database (review 2026-11-26).
        if (s.InMemory) s.MemoryLost = true;
        await conn.Pool.DiscardAsync(conn).ConfigureAwait(false);
        // The transaction went with the connection: a refresh deferred until it ended runs now (A#11). Before, a run that
        // lost its pinned connection ended the transaction without saying so, and every refresh of the database stayed
        // Stale until the tab ran something again.
        if (ended || s.RefreshDeferred) TransactionEnded?.Invoke(s);
        if (s.InMemory) return MemoryLostMessage;
        return TransactionGone;
    }

    /// <summary>
    /// A connection for one execution: the pinned one, or a borrowed one set to the session database. <paramref name="text"/> is
    /// what the caller will run on it for the user: what it leaves there stays with this tab (§6 rule 8). <paramref name="helper"/>:
    /// a read of Querithm's own, which gets no connection with the settings of a run on it, this tab's included.
    /// </summary>
    public async Task<(PhysicalConnection Conn, bool Borrowed)> AcquireAsync(Session s, Action? onQueued, CancellationToken ct, string? text = null, bool helper = false)
    {
        if (s.Pinned != null)
        {
            // A file database's tab keeps its connection for its whole life (Phase D0d), so an edit that re-points the
            // profile (another file, the in-memory database, another engine) never reached it: it went on reading and
            // writing the old file. Like a server tab (below) it is refused once no transaction holds the connection.
            if (s.SessionOwned && s.TxState == TxState.None && Stored(s.Profile.Id) is { } edited && !SameConnectionSettings(s.Profile, edited))
                throw ProfileChanged();
            WillRun(s, s.Pinned, text);
            return (s.Pinned, false);
        }
        if (s.SessionOwned)
        {
            // Phase D0d: opened on first use and pinned for the session's life; never returned to a pool.
            if (s.MemoryLost) throw new QuerithmException("memoryLost", MemoryLostMessage);
            var owned = await PoolForSession(s).BorrowAsync(s.Database, onQueued, ct).ConfigureAwait(false);
            owned.LeasedBy = s.Id;
            MarkConnected(s, owned);
            Pin(s, owned);
            if (s.Closed)
            {
                s.Pinned = null;
                await owned.Pool.DiscardAsync(owned).ConfigureAwait(false);
                throw QuerithmException.NotFound("Session", s.Id);
            }
            return (owned, false);
        }
        CheckMayConnect(s);
        var conn = await PoolFor(s).BorrowForTabAsync(s.Database, onQueued, ct, helper ? null : s.Id).ConfigureAwait(false);
        conn.LeasedBy = s.Id;
        MarkConnected(s, conn);
        WillRun(s, conn, text);
        return (conn, true);
    }

    /// <summary>
    /// PT10-1: a tab opened before its profile's connection settings were edited gets no new connection: neither to the old server
    /// (with the current secret) nor silently to the new one (its transaction and state belong to the old). Its pinned
    /// connection (an open transaction) stays usable, so the user can still commit or roll back.
    /// </summary>
    void CheckMayConnect(Session s)
    {
        if (Stored(s.Profile.Id) is { } stored && !SameConnectionSettings(s.Profile, stored)) throw ProfileChanged();
        if (!HasCredentials(s.Profile.Id) && NeedsSecret(s.Profile))
            throw new QuerithmException("needsSecret", "The connection's credentials are not loaded. Reconnect the profile.");
    }

    /// <summary>A connection of its own, outside the pool, for a read of the session's server; the caller closes it.</summary>
    internal Task<System.Data.Common.DbConnection> OpenForReadAsync(Session s, string? database, CancellationToken ct)
    {
        CheckMayConnect(s);
        return OpenDedicatedAsync(s.Profile, s.Provider, database, ct);
    }

    /// <summary>A longer text is not read for what it leaves: it counts as leaving something (§14 "Session reset").</summary>
    internal const int MaxTraceText = 1 << 16;

    /// <summary>
    /// Notes on the connection what <paramref name="text"/> may leave there, before it is sent: a run that fails or is cancelled may
    /// have come that far. A session-owned connection is its tab's alone, for life.
    /// </summary>
    static void WillRun(Session s, PhysicalConnection conn, string? text)
    {
        if (text == null || s.SessionOwned || (conn.StateOf == s.Id && conn.Left == SessionTrace.Kept)) return;
        SessionTrace trace;
        try { trace = text.Length > MaxTraceText ? SessionTrace.Kept : s.Provider.LeavesOnSession(text); }
        catch (Exception) { trace = SessionTrace.Kept; } // a text its reader cannot take
        conn.WillLeave(s.Id, trace);
    }

    static bool NeedsSecret(Profile p) => ProfileRules.NeedsSecret(p);

    void MarkConnected(Session s, PhysicalConnection conn)
    {
        // Phase D0e: the server switched to the database it calls by this name (SQL Server's default collations ignore
        // case), so the session adopts that spelling and later borrows match the connection exactly.
        if (!s.Provider.DatabaseScopedConnections && s.Provider.CurrentDatabase(conn.Db) is { } current && s.Database is { } wanted
            && current != wanted && string.Equals(current, wanted, StringComparison.OrdinalIgnoreCase))
            s.Database = current;
        s.Connected = true;
        s.ServerVersion ??= s.Provider.ServerVersion(conn.Db);
        s.Product ??= s.Provider.Product(conn.Db);
        if (s.Database == null && s.Provider.CurrentDatabase(conn.Db) is { } learned)
            lock (_prodGate)
            {
                // No database was asked for: the server's default is the target a first-run confirm given before this
                // connect was for (§6). Keyed by the database, that confirm was lost here and the second run on Prod asked
                // again (a profile without a default database on SQL Server, MySQL or Oracle).
                var confirmed = _prodConfirmed.ContainsKey(ProdTarget(s));
                s.Database ??= learned;
                if (confirmed) _prodConfirmed.TryAdd(ProdTarget(s), 0);
            }
    }

    /// <summary>
    /// Gives a borrowed connection back (Phase D0b): with <paramref name="known"/> = None after a state read the caller just
    /// did, straight to the pool; otherwise the pool reads the transaction state first and discards a connection left in an
    /// open or unknown transaction instead of handing it to the next borrower.
    /// </summary>
    public Task ReleaseAsync(Session s, PhysicalConnection conn, bool borrowed, TxState? known = null)
    {
        if (!borrowed || s.Pinned == conn) return Task.CompletedTask;
        if (known == TxState.None)
        {
            conn.Pool.Return(conn);
            return Task.CompletedTask;
        }
        return conn.Pool.ReturnAsync(conn);
    }

    public async Task<SessionState> StateAsync(string sessionId, CancellationToken ct)
    {
        var s = Get(sessionId);
        if (!s.Connected && s.ActiveExecutionId == null)
        {
            await using var lease = await LeaseAsync(s, ct).ConfigureAwait(false);
            s.Spid = await s.Provider.GetSpidAsync(lease.Conn.Db, lease.Token).ConfigureAwait(false);
        }
        return s.State();
    }

    public async Task<ChangeDatabaseResult> ChangeDatabaseAsync(ChangeDatabaseParams p, CancellationToken ct)
    {
        var s = Get(p.SessionId);
        FeatureGuard.Require(s.Provider, Feature.ChangeDatabase);
        if (s.ActiveExecutionId != null) throw new QuerithmException("busy", "The session is executing a query.");
        var sw = Stopwatch.StartNew();
        var switched = false;
        if (s.Pinned != null)
        {
            if (s.Provider.DatabaseScopedConnections)
                throw new QuerithmException("txOpen", "Commit or roll back the open transaction before switching database.");
            // Behind a read on this connection and the stop sent for it (LeaseAsync): that stop must not meet the USE.
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, s.Closing.Token);
            await s.ExecLock.WaitAsync(linked.Token).ConfigureAwait(false);
            try
            {
                if (s.Pinned is { } pinned) // else its transaction ended meanwhile: switched as a tab without one, below
                {
                    try { await s.Provider.ChangeDatabaseAsync(pinned.Db, p.Database, linked.Token).ConfigureAwait(false); }
                    catch (Exception ex) when (!pinned.OpenAfter(ex))
                    {
                        var hadTransaction = s.TxState != TxState.None;
                        await ConnectionLostAsync(s, pinned).ConfigureAwait(false);
                        _notifier.Notify("session.stateChanged", s.State());
                        if (hadTransaction) throw new QuerithmException("txLost", "The connection broke: the transaction that was open on this tab is gone (the server rolled it back).");
                        throw;
                    }
                    s.Database = s.Provider.CurrentDatabase(pinned.Db) ?? p.Database;
                    switched = true;
                }
            }
            finally { s.ExecLock.Release(); }
        }
        if (!switched)
        {
            var old = s.Database;
            s.Database = p.Database;
            try
            {
                // SQL Server: one USE roundtrip on a pooled connection. PostgreSQL: connects to the new database's pool.
                var (conn, borrowed) = await AcquireAsync(s, null, ct).ConfigureAwait(false);
                s.Database = s.Provider.CurrentDatabase(conn.Db) ?? p.Database;
                await ReleaseAsync(s, conn, borrowed).ConfigureAwait(false);
            }
            catch
            {
                s.Database = old;
                throw;
            }
        }
        _notifier.Notify("session.stateChanged", s.State());
        return new ChangeDatabaseResult { Database = s.Database!, ElapsedMs = sw.Elapsed.TotalMilliseconds };
    }

    public Task CloseAsync(SessionCloseParams p) => CloseAsync(p, lockHeld: false);

    /// <param name="lockHeld">The caller holds the session's execution lock (grant.revoke): nothing else uses its connection.</param>
    public async Task CloseAsync(SessionCloseParams p, bool lockHeld)
    {
        if (!_sessions.TryGetValue(p.SessionId, out var s)) return;
        // An unknown state counts as open (M9): the connection may hold uncommitted work, so only a forced close ends it.
        if (s.TxState != TxState.None && !p.Force)
            throw new QuerithmException("txOpen", s.TxState == TxState.Open
                ? "The session has an open transaction. Commit, roll back, or keep it open."
                : "The session may have an open transaction (its state cannot be read). Commit, roll back, or keep it open.");
        s.Closed = true;
        _sessions.TryRemove(p.SessionId, out _);
        // Whoever uses the connection lets go first: helpers' leases and the session's runs are cancelled (the §7 escalation
        // ends a run), and the close takes the execution lock, so the connection never closes under a command still reading
        // on it — DuckDB on Windows keeps the file locked until that reader goes, and the tab could not open it again.
        try
        {
            s.Closing.Cancel();
            SessionClosing?.Invoke(s);
        }
        catch (Exception ex) { _log.LogWarning("Session {Id}: stopping its work before the close failed ({Message}); the close goes ahead", s.Id, ex.Message); }
        var locked = false;
        if (!lockHeld && (s.Pinned != null || s.SessionOwned))
        {
            locked = await s.ExecLock.WaitAsync(CloseWaitLimit).ConfigureAwait(false);
            if (!locked) _log.LogWarning("Session {Id}: its connection was still in use {Seconds:0} s after the close began; it is closed anyway", s.Id, CloseWaitLimit.TotalSeconds);
        }
        try
        {
            if (s.Pinned is { } pinned)
            {
                s.Pinned = null;
                // A forced close of an open transaction discards the connection; the server rolls back. A session-owned
                // connection always closes with its tab (an in-memory database ends here, as the user asked).
                await pinned.Pool.DiscardAsync(pinned).ConfigureAwait(false);
            }
            if (s.SessionOwned && _pools.TryRemove(SessionPoolKey(s), out var own)) await own.CloseAllAsync().ConfigureAwait(false);
        }
        finally
        {
            if (locked) s.ExecLock.Release();
            // Also when the discard or the pool's close threw (review 2026-11-26): the session is gone either way.
            // A forced close ended the transaction (the server rolls back): a refresh it deferred runs now, or the
            // snapshot its DDL marked stale stayed so.
            // Unless this close also forgets the profile's password (temporary retention, last tab): that read could not
            // sign in, would mark the snapshot failed, and a strict server counts the failed sign-in (Gemini review
            // 2026-11-26). The snapshot stays stale for the next tab.
            if (s.RefreshDeferred)
            {
                if (ForgetsCredentials(s)) s.TakeDeferral();
                else TransactionEnded?.Invoke(s);
            }
            SessionClosed?.Invoke(s);
            _ = Task.Run(() => SettleAsync(s.Profile.Id));
        }
        // The shell owns temporary retention; the sidecar needs credentials only while sessions exist.
        if (ForgetsCredentials(s)) ForgetProfile(s.Profile.Id);
    }

    /// <summary>Closing <paramref name="s"/> leaves its profile with temporary retention and no open session: its password goes.</summary>
    bool ForgetsCredentials(Session s) =>
        _profiles.Get(s.Profile.Id)?.PasswordRetention is "once" or "session" or "duration"
        && !_sessions.Values.Any(other => other.Profile.Id == s.Profile.Id && !other.Closed);

    /// <summary>
    /// The bound on a COMMIT / ROLLBACK the user asked for. tx.commit and tx.rollback have no RPC deadline: a large
    /// rollback, or a commit waiting for a synchronous standby, legitimately takes minutes, and a deadline that cut a
    /// COMMIT short left the outcome unknown behind a "try again". Closing the tab (forced), disconnecting, restarting the
    /// engine or quitting ends the wait sooner (<see cref="Session.Closing"/>). Settable for tests.
    /// </summary>
    internal TimeSpan TxEndLimit { get; set; } = TimeSpan.FromMinutes(30);

    static QuerithmException OutcomeUnknown(string what) => new("txOutcomeUnknown", CommitOutcomeUnknownText(what));

    internal const string TransactionGone = "The connection was lost; any open transaction was rolled back by the server.";

    /// <summary>The same where the run's text does not settle whether one was open or was committed: true in either case.</summary>
    internal const string TransactionGoneUnlessCommitted =
        "The connection was lost. The server rolled back any open transaction, unless a statement of this run had committed it: check the data before running the work again.";

    /// <summary>A COMMIT without an answer, whether a button or a typed statement sent it.</summary>
    internal static string CommitOutcomeUnknownText(string what) =>
        $"{what}, so whether the transaction committed is unknown: the server may have rolled it back. Check the data before running the work again.";

    static QuerithmException NoTransaction(bool afterCutShort) => new("txNone", afterCutShort
        ? "No transaction was open on this tab's connection, so nothing was committed now: the COMMIT that was stopped earlier either committed it or the server rolled it back. Check the data before running the work again."
        : "No transaction was open on this tab's connection, so nothing was committed: it had already ended (committed or rolled back by an earlier statement).");

    public async Task<SessionState> TxAsync(string sessionId, string op, CancellationToken ct)
    {
        var s = Get(sessionId);
        FeatureGuard.Require(s.Provider, Feature.Transactions);
        if (s.ActiveExecutionId != null) throw new QuerithmException("busy", "The session is executing a query.");
        var end = op != "begin";
        using var bound = new CancellationTokenSource(end ? TxEndLimit : Timeout.InfiniteTimeSpan);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, s.Closing.Token, bound.Token);
        var token = linked.Token;
        var lostBefore = s.LostTransactions;
        await s.ExecLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            // Not after a COMMIT whose outcome is unknown: the transaction it lost may be committed (NoTransaction below says so).
            if (op == "commit" && s.LostTransactions != lostBefore && !s.CommitOutcomeUnknown)
                throw new QuerithmException("txLost", "The transaction that was open on this tab ended before this COMMIT could run, so nothing was committed now: unless the run before it committed it, the server rolled its changes back.");
            if (!end)
            {
                if (s.TxState == TxState.Open) return s.State();
                var (conn, borrowed) = await AcquireAsync(s, null, token).ConfigureAwait(false);
                try { await s.Provider.Transactions.BeginAsync(conn.Db, token).ConfigureAwait(false); }
                catch (Exception ex)
                {
                    conn.OpenAfter(ex);
                    // A failed BEGIN may still have left something open: the pool reads the state before reusing it.
                    await ReleaseAsync(s, conn, borrowed).ConfigureAwait(false);
                    throw;
                }
                Pin(s, conn);
                // What came before it no rollback undoes, unless a transaction may have been open already (SQL Server counts up).
                if (s.TxState == TxState.None) s.MovedInTransaction = [];
                if (s.Closed)
                {
                    // Closed while BEGIN ran: never pin to a session that no longer exists (the server rolls back).
                    s.Pinned = null;
                    await conn.Pool.DiscardAsync(conn).ConfigureAwait(false);
                    return s.State();
                }
                s.TxState = TxState.Open;
                s.TxStartedAt = Time.NowMs();
                s.CommitOutcomeUnknown = false;
                s.SettleTransactionDoubt();
            }
            else
            {
                var commit = op == "commit";
                if (s.Pinned == null)
                {
                    var ended = s.TxState != TxState.None;
                    s.TxState = TxState.None;
                    if (ended || s.RefreshDeferred) TransactionEnded?.Invoke(s);
                    // After a COMMIT whose connection was lost, a second COMMIT must not read as the one that committed.
                    var earlier = s.CommitOutcomeUnknown;
                    s.CommitOutcomeUnknown = false;
                    if (commit && earlier) throw NoTransaction(afterCutShort: true);
                    return s.State();
                }
                var pinned = s.Pinned;
                var tx = s.Provider.Transactions;
                if (commit && (s.CommitOutcomeUnknown || s.TxState == TxState.Unknown))
                {
                    // A COMMIT that finds no transaction still succeeds on PostgreSQL (a warning) and MySQL (silently), so
                    // after a COMMIT that was stopped (or with the state unknown) the state is read first: "nothing was
                    // open" is never reported as committed.
                    using (var limit = Cleanup.Start())
                        try { await RefreshTxStateAsync(s, pinned, limit.Token).ConfigureAwait(false); }
                        catch (OperationCanceledException) { /* unreadable: the COMMIT goes ahead, as asked */ }
                    if (s.TxState == TxState.None)
                    {
                        var earlier = s.CommitOutcomeUnknown;
                        s.CommitOutcomeUnknown = false;
                        _notifier.Notify("session.stateChanged", s.State());
                        throw NoTransaction(earlier);
                    }
                }
                IReadOnlyList<TableMoves> moved = [];
                try
                {
                    if (commit)
                    {
                        await tx.CommitAsync(pinned.Db, token).ConfigureAwait(false);
                        moved = s.MovedInTransaction;
                        s.MovedInTransaction = []; // before the state is read, which says that the transaction has ended
                    }
                    else await tx.RollbackAsync(pinned.Db, token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    var what = commit ? "COMMIT" : "ROLLBACK";
                    if (!pinned.OpenAfter(ex))
                    {
                        // The connection went with it: nothing is open any more, but a COMMIT may or may not have reached
                        // the server before it did.
                        await ConnectionLostAsync(s, pinned).ConfigureAwait(false);
                        _notifier.Notify("session.stateChanged", s.State());
                        if (commit)
                        {
                            s.CommitOutcomeUnknown = true;
                            throw OutcomeUnknown("The connection was lost during COMMIT");
                        }
                        throw new QuerithmException("connectionLost", "The connection was lost during ROLLBACK: the server rolls back whatever was open, so the transaction is gone.");
                    }
                    var cutShort = ex is OperationCanceledException || token.IsCancellationRequested;
                    // A failed commit (the server had already ended the transaction, a deferred constraint) is reported as
                    // it is; either way the state is read again so the tab shows what the server now holds (§6 rule 5).
                    using (var limit = Cleanup.Start())
                        try { await RefreshTxStateAsync(s, pinned, limit.Token).ConfigureAwait(false); }
                        catch (OperationCanceledException) { if (s.TxState == TxState.Open) s.TxState = TxState.Unknown; }
                    _notifier.Notify("session.stateChanged", s.State());
                    // The server could not tell whether it committed (CockroachDB 40003): unknown, as a COMMIT cut short.
                    if (commit && ex is CommitOutcomeUnknownException unknown)
                    {
                        s.CommitOutcomeUnknown = true;
                        throw new QuerithmException("txOutcomeUnknown", unknown.Message);
                    }
                    if (!cutShort) throw;
                    var why = s.Closing.IsCancellationRequested ? "the tab closed" : bound.IsCancellationRequested ? $"it did not finish within {TxEndLimit.TotalMinutes:0} min" : "it was cancelled";
                    if (s.TxState == TxState.Open)
                        throw new QuerithmException("cancelled", $"{what} was stopped before it ran ({why}): the transaction is still open. Commit or roll back again.");
                    if (!commit && s.TxState == TxState.None) return s.State(); // rolled back: what was asked
                    if (!commit)
                        throw new QuerithmException("txUnknown", $"ROLLBACK was stopped ({why}) and the transaction's state cannot be read. Roll back again, or close the tab: its connection closes and the server rolls back.");
                    s.CommitOutcomeUnknown = true;
                    throw OutcomeUnknown(s.TxState == TxState.None
                        ? $"COMMIT was stopped before it finished ({why}) and the transaction has ended"
                        : $"COMMIT was stopped before it finished ({why}) and the transaction's state cannot be read");
                }
                s.CommitOutcomeUnknown = false;
                // The COMMIT / ROLLBACK succeeded: the state read after it has the cleanup bound, not the request's.
                using (var limit = Cleanup.Start())
                    try { await RefreshTxStateAsync(s, pinned, limit.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { if (s.Pinned == pinned) s.TxState = TxState.Unknown; }
                // SQL Server: a COMMIT inside a nested BEGIN TRANSACTION only counts down, and a rollback still undoes all of it.
                if (s.TxState != TxState.None) s.MovedInTransaction = s.MovedInTransaction.AddRange(moved);
                if (s.TxState == TxState.Unknown && s.Pinned == pinned && !s.SessionOwned && !s.TracePinned)
                {
                    // The COMMIT / ROLLBACK the user asked for succeeded, but the state cannot be read: the connection is
                    // closed (the server ends anything still open on it), so the tab is never stuck showing TX ?.
                    s.Pinned = null;
                    s.Spid = null;
                    s.TxState = TxState.None;
                    s.TxStartedAt = null;
                    await pinned.Pool.DiscardAsync(pinned).ConfigureAwait(false);
                    TransactionEnded?.Invoke(s);
                }
            }
            var st = s.State();
            _notifier.Notify("session.stateChanged", st);
            return st;
        }
        finally { s.ExecLock.Release(); }
    }

    public void Pin(Session s, PhysicalConnection conn)
    {
        s.Pinned = conn;
        s.Spid = null;
    }

    /// <summary>The savepoint a read on the user's pinned connection runs inside (<see cref="PinnedReadAsync{T}"/>).</summary>
    internal const string ReadSavepoint = "querithm_read";

    /// <summary>
    /// A read Querithm runs on the session's pinned connection while a transaction is (or may be) open — a definition,
    /// dependencies, a script, row counts, a compare model, grid row tokens — under its RPC's deadline. Where a failed or
    /// cancelled statement aborts the transaction (PostgreSQL 25P02: <see cref="TransactionTraits.FailedStatementAbortsTransaction"/>
    /// with savepoints) it runs inside SAVEPOINT … RELEASE and is rolled back to on any failure, so the deadline never
    /// leaves the user's transaction unusable; the savepoint commands have the cleanup bound, never the deadline. After a
    /// read that failed, or was cancelled, on any engine (SQL Server with XACT_ABORT ON rolls the transaction back on a
    /// cancel, and a read chosen as the victim of a deadlock ended it too), the state is read again and the tab told; a
    /// transaction that ended is said in the error. A savepoint that cannot be set (the connection is busy, the transaction
    /// already failed) leaves the read as it was: unguarded, and no state read on a connection Querithm may not hold.
    /// Where no transaction is left, that state read gives the connection back to the pool, so it is made only with the tab in hand
    /// (<see cref="Session.ExecLock"/>; <paramref name="lockHeld"/> = the caller has it): a run of the tab that has the connection meanwhile
    /// reads the state itself when it ends, and says what became of the transaction (<see cref="Session.DoubtTransaction"/>).
    /// </summary>
    public async Task<T> PinnedReadAsync<T>(Session s, PhysicalConnection conn, Func<Task<T>> work, CancellationToken ct, bool lockHeld = false)
    {
        if (conn != s.Pinned || s.TxState == TxState.None) return await work().ConfigureAwait(false);
        var tx = s.Provider.Transactions;
        var wasOpen = s.TxState == TxState.Open;
        var guarded = false;
        if (tx.Traits.FailedStatementAbortsTransaction && tx.Traits.Savepoints)
        {
            using var limit = Cleanup.Start();
            try
            {
                await tx.SavepointAsync(conn.Db, ReadSavepoint, limit.Token).ConfigureAwait(false);
                guarded = true;
            }
            catch (Exception ex) { _log.LogDebug("Session {Id}: no savepoint around the read ({Message}); it runs unguarded", s.Id, ex.Message); }
        }
        T result;
        try { result = await work().ConfigureAwait(false); }
        catch (Exception ex)
        {
            // The tab is closing and takes the connection, and what is open on it, with it; or a run of the tab ended the
            // transaction and gave the connection back: nothing to undo or read.
            if (s.Closed || s.Pinned != conn) throw;
            var cancelled = ex is OperationCanceledException || ct.IsCancellationRequested;
            var open = conn.OpenAfter(ex);
            // The server or the driver may have ended the transaction with the read: a deadlock's victim, or SqlClient's own
            // time limit under XACT_ABORT ON. Any other error left it alone, and may mean that the connection is not
            // Querithm's to ask right now. Npgsql gives that one ("a command is already in progress") as a database error too:
            // there, where a savepoint would have guarded the read, only the server's own answer counts.
            var ended = s.Provider.OutcomeKnown(ex) || (ex is System.Data.Common.DbException && !tx.Traits.FailedStatementAbortsTransaction);
            if (open && !guarded && !cancelled && !ended) throw;
            using var limit = Cleanup.Start();
            var undone = !guarded;
            if (open && guarded)
                try
                {
                    await tx.RollbackToSavepointAsync(conn.Db, ReadSavepoint, limit.Token).ConfigureAwait(false);
                    await tx.ReleaseSavepointAsync(conn.Db, ReadSavepoint, limit.Token).ConfigureAwait(false);
                    undone = true;
                }
                catch (Exception undo) { _log.LogWarning("Session {Id}: rolling back to the read's savepoint failed: {Message}", s.Id, undo.Message); }
            var what = cancelled ? "The read on this tab's connection did not finish in time and was stopped" : "The read on this tab's connection failed";
            if (!conn.IsOpen)
            {
                await ConnectionLostAsync(s, conn).ConfigureAwait(false);
                _notifier.Notify("session.stateChanged", s.State());
                throw new QuerithmException("txLost", $"{what}, and its connection broke: the transaction that was open on this tab is gone (the server rolled it back).");
            }
            // Said before the tab is tried for: whoever has it instead finds the word when it ends.
            if (wasOpen && !guarded) s.DoubtTransaction();
            if (lockHeld || s.ExecLock.Wait(0))
                try
                {
                    s.SettleTransactionDoubt(); // asked right here
                    if (s.Pinned != conn) throw; // a run that ended just now has settled it
                    try { await RefreshTxStateAsync(s, conn, limit.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { if (s.TxState == TxState.Open) s.TxState = TxState.Unknown; }
                    _notifier.Notify("session.stateChanged", s.State());
                    if (wasOpen && s.TxState == TxState.None)
                    {
                        s.TransactionLost();
                        throw new QuerithmException("txLost", $"{what}, and the transaction that was open on this tab has ended on the server{(cancelled ? " (a cancel rolls it back with XACT_ABORT ON)" : "")}: its changes were rolled back.{(cancelled ? "" : $" The server said: {LogScrubber.Scrub(ex.Message)}")}");
                    }
                }
                finally { if (!lockHeld) s.ExecLock.Release(); }
            if (!undone)
                throw new QuerithmException("txAborted", $"{what}, and Querithm could not undo it inside your transaction: the transaction may now refuse every statement until it is rolled back.");
            throw;
        }
        if (guarded)
        {
            using var limit = Cleanup.Start();
            try { await tx.ReleaseSavepointAsync(conn.Db, ReadSavepoint, limit.Token).ConfigureAwait(false); }
            catch (Exception ex) { _log.LogWarning("Session {Id}: releasing the read's savepoint failed: {Message}", s.Id, ex.Message); }
        }
        return result;
    }

    /// <summary>Re-reads @@TRANCOUNT / tx status; pins on open, unpins and returns to the pool on none (§7 Transactions).</summary>
    /// <returns>False when the server did not say: what the session's state is then is no answer of its own (None: the connection is gone).</returns>
    public async Task<bool> RefreshTxStateAsync(Session s, PhysicalConnection conn, CancellationToken ct)
    {
        TxState state;
        var said = true;
        try { state = await s.Provider.Transactions.StateAsync(conn.Db, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning("Could not read transaction state: {Message}", ex.Message);
            said = false;
            state = conn.OpenAfter(ex) ? TxState.Unknown : TxState.None;
        }
        if (s.Closed && state != TxState.None)
        {
            // The tab was closed while this ran and the batch left a transaction open. Nobody can end it any more, so the
            // connection is closed (the server rolls back) instead of being pinned to a session that no longer exists.
            _log.LogWarning("Session closed while executing with an open transaction; its connection was closed and the server rolls back.");
            if (s.Pinned == conn) s.Pinned = null;
            s.TxState = TxState.None;
            s.TxStartedAt = null;
            await conn.Pool.DiscardAsync(conn).ConfigureAwait(false);
            if (s.RefreshDeferred) TransactionEnded?.Invoke(s); // the rollback ended what its DDL deferred
            return said;
        }
        if (state == TxState.Open)
        {
            if (s.Pinned != conn) Pin(s, conn);
            if (s.TxState != TxState.Open)
            {
                s.TxStartedAt = Time.NowMs();
                // A transaction is open: one begun in the editor since, or the one whose COMMIT did not go through after all.
                // Either way an earlier COMMIT's unknown outcome says nothing about it.
                s.CommitOutcomeUnknown = false;
            }
            s.TxState = TxState.Open;
            s.SettleTransactionDoubt();
        }
        else if (state == TxState.None)
        {
            var ended = s.TxState != TxState.None;
            if (ended && s.TransactionInDoubt) s.TransactionLost(); // not settled: the run that asked says it
            s.TxState = TxState.None;
            s.TxStartedAt = null;
            // A session-owned connection stays with its session after commit or rollback (Phase D0d).
            if (s.Pinned == conn && !s.TracePinned && !s.SessionOwned)
            {
                s.Pinned = null;
                conn.Pool.Return(conn);
            }
            if (ended || s.RefreshDeferred) TransactionEnded?.Invoke(s);
        }
        else
        {
            s.TxState = TxState.Unknown;
            if (s.Pinned != conn) Pin(s, conn);
        }
        return said;
    }

    /// <summary>
    /// The stored profile as the guards read it (environment, Prod target), kept in memory so query.execute reads no
    /// store.db on the RPC thread (8a review: it read it 1–3 times per run). Every save or delete drops it
    /// (<see cref="ProfileStore.Changed"/>); an entry read under an older epoch than the latest change is read again, so a
    /// save racing a read never leaves a stale copy.
    /// </summary>
    readonly ConcurrentDictionary<string, (long Epoch, Profile? Profile)> _stored = new();
    long _storedEpoch;

    Profile? Stored(string profileId)
    {
        var epoch = Interlocked.Read(ref _storedEpoch);
        if (_stored.TryGetValue(profileId, out var hit) && hit.Epoch == epoch) return hit.Profile;
        var p = _profiles.Get(profileId);
        _stored[profileId] = (epoch, p);
        return p;
    }

    /// <summary>
    /// The environment the guards apply to the session (§13 rule 7): the stricter of the profile as it is stored now and the
    /// snapshot the session opened with — an edit to Prod guards open tabs at once, and a tab opened as Prod keeps its
    /// guards (its connections still go where that profile pointed) until it is opened again.
    /// </summary>
    public EnvironmentKind EnvironmentOf(Session s)
    {
        var stored = Stored(s.Profile.Id)?.Environment ?? s.Profile.Environment;
        return stored == EnvironmentKind.Prod || s.Profile.Environment == EnvironmentKind.Prod ? EnvironmentKind.Prod : stored;
    }

    public bool IsProd(Session s) => EnvironmentOf(s) == EnvironmentKind.Prod;

    /// <summary>
    /// What the first-run confirm on Prod was given for (§6): the profile, its stored environment and target, and the
    /// session's database. A changed environment, engine, host, port, file or default database — or a tab on another
    /// database — needs the confirm again.
    /// </summary>
    string ProdTarget(Session s)
    {
        var p = Stored(s.Profile.Id) ?? s.Profile;
        return string.Join('\u001f', p.Id, p.Environment, p.Engine, p.Location, p.Host, p.Port, p.File?.GrantId, p.DatabaseDefault, s.Database);
    }

    /// <summary>First execution on a Prod target per app launch needs confirmation (§6).</summary>
    public bool IsProdConfirmed(Session s) { lock (_prodGate) return _prodConfirmed.ContainsKey(ProdTarget(s)); }
    public void ConfirmProd(Session s) { lock (_prodGate) _prodConfirmed.TryAdd(ProdTarget(s), 0); }

    /// <summary>A profile edit drops its first-run confirms (the new settings ask again).</summary>
    public void ForgetProdConfirms(string profileId)
    {
        foreach (var key in _prodConfirmed.Keys.Where(k => k.StartsWith(profileId + '\u001f', StringComparison.Ordinal)).ToList()) _prodConfirmed.TryRemove(key, out _);
    }

    /// <summary>
    /// What closed tabs left on idle connections goes now (<see cref="Pool.SettleAsync"/>). Not waited for: it is bounded, and nobody
    /// gets such a connection as it is. A run that ends after its tab closed is settled by the sweep, or by the next borrower.
    /// </summary>
    async Task SettleAsync(string? profileId = null)
    {
        foreach (var pool in _pools.Values.Where(p => profileId == null || p.Profile.Id == profileId))
            try { await pool.SettleAsync(tab => !_sessions.ContainsKey(tab)).ConfigureAwait(false); }
            catch (Exception ex) { _log.LogDebug("Pool {Key}: resetting the connections of closed tabs failed: {Message}", pool.Key, ex.Message); }
    }

    async Task SweepAsync()
    {
        await SettleAsync().ConfigureAwait(false);
        foreach (var (key, pool) in _pools)
        {
            try { await pool.SweepAsync(5 * 60_000).ConfigureAwait(false); }
            catch (Exception ex) { _log.LogDebug("Sweep failed: {Message}", ex.Message); }
            // L5: a pool left with nothing (every connection idled out) leaves the list; the next borrow makes a new one.
            // A session-owned pool stays until its session closes: it is the session's one connection slot.
            if (!IsSessionPoolKey(key) && pool.TryRetireIfEmpty()) _pools.TryRemove(new KeyValuePair<string, Pool>(key, pool));
        }
        Registry.Prune();
        // An open tab keeps its tunnel, so that its next run does not wait for another SSH sign-in.
        Tunnels?.CloseUnused(profileId => _sessions.Values.Any(s => s.Profile.Id == profileId));
    }

    public async ValueTask DisposeAsync()
    {
        await _sweeper.DisposeAsync().ConfigureAwait(false);
        foreach (var s in _sessions.Values)
        {
            // Work still waiting on a session (a COMMIT the user asked for, a helper's lease) stops first.
            try { s.Closing.Cancel(); } catch (Exception ex) { _log.LogDebug("Stopping session {Id}'s work failed: {Message}", s.Id, ex.Message); }
            if (s.Pinned is { } p) await p.Pool.DiscardAsync(p).ConfigureAwait(false);
        }
        foreach (var pool in _pools.Values) await pool.CloseAllAsync().ConfigureAwait(false);
        if (Tunnels != null) await Tunnels.DisposeAsync().ConfigureAwait(false);
    }
}
