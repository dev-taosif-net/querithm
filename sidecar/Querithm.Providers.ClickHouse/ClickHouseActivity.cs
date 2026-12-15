using System.Buffers.Binary;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using ClickHouse.Driver;
using ClickHouse.Driver.ADO;
using ClickHouse.Driver.ADO.Parameters;
using Querithm.Contract;
using Querithm.Contract.Providers;

namespace Querithm.Providers.ClickHouse;

/// <summary>
/// The activity monitor for ClickHouse (Phase D5). HTTP keeps no server session, so a monitor row is one running query of
/// <c>system.processes</c>, named by its query id: <see cref="SessionKey.Id"/> is a stable 31-bit number derived from the
/// query id (what the grid and the production confirm show), <see cref="SessionKey.Instance"/> is
/// <c>"&lt;start ms&gt;:&lt;query id&gt;"</c>. system.processes reports no start time, only <c>elapsed</c>: the start is
/// derived on the server as <c>now64(3) − elapsed</c> and kept from the first read of the query, so the key stays the same
/// tick after tick and a later query that reuses the id gets a new one. Cancel is one <c>KILL QUERY … ASYNC</c> whose WHERE
/// re-checks that identity on the server (query id, user, client address and port, start within
/// <see cref="StartToleranceMs"/>), every value bound as a typed <c>{name:Type}</c> parameter. There is no session to
/// terminate, no lock, wait, deadlock or transaction: those panes are degraded with the reason, never filled in. Running
/// queries, metrics and top queries need SELECT on system.processes, system.metrics / system.events and system.query_log; a
/// pane this user may not read says which grant it needs. Nothing here sends a setting, so a <c>readonly = 1</c> user can
/// run every read.
/// </summary>
public sealed class ClickHouseActivity : IActivityProvider
{
    /// <summary>The monitor's own statements run under query ids with this prefix (shown as such in other tools).</summary>
    internal const string MonitorQueryPrefix = "querithm-monitor-";

    internal static string NewQueryId() => MonitorQueryPrefix + Guid.NewGuid().ToString("N");

    /// <summary>
    /// How far the start derived now (<c>now64(3) − elapsed</c>) may lie from the start the monitor recorded for the same
    /// query: both come from the server clock read twice, measured 1 ms apart on the 26.8 fixture. A later query that reuses
    /// the id starts after the first one ended, so beyond this it reads as another query.
    /// </summary>
    public const long StartToleranceMs = 500;

    /// <summary>The longest query id a key can name: the instance is at most 64 characters with a 13-digit start and a colon.</summary>
    public const int MaxQueryIdLength = 64 - 14;

    // ---- identity ----

    /// <summary>
    /// The connection's identity as the server reports it: the query id this request runs under (<c>queryID()</c>, which a
    /// proxy that drops Querithm's id replaces) and the server's clock. HTTP keeps no session, so the key names this one
    /// statement: it never matches a later row, and Querithm's own statements show as ordinary rows (ARCHITECTURE §16).
    /// Needs no grant, so a connection is never left unidentified. A server that refuses the read itself (a release or proxy
    /// without <c>queryID()</c>) gets the key of the query id Querithm sent and this machine's clock: the key matches no row
    /// either way, and a query tab must not fail to connect over it. A refused sign-in or a broken connection throws as usual.
    /// </summary>
    public async Task<SessionKey> IdentityAsync(DbConnection connection, CancellationToken ct)
    {
        var sent = ClickHouseProvider.NewQueryId();
        // Review rounds 2–3: a limit of its own (it runs on every physical open, after the open's own bounded read), the same
        // as the open's read: max(5 s, twice the profile's connect timeout).
        var limitS = connection is ClickHouseHttpConnection ch ? Math.Max(5, ch.ProfileTimeoutS * 2) : (int)IdentityLimit.TotalSeconds;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(limitS));
        try
        {
            var (queryId, startMs) = await ReadAsync(connection, IdentitySql, null, async (r, t) =>
            {
                if (!await r.ReadAsync(t).ConfigureAwait(false)) throw new InvalidOperationException("The server did not answer the identity read.");
                return (r.GetString(0), Convert.ToInt64(r.GetValue(1), CultureInfo.InvariantCulture));
            }, limit.Token, sent).ConfigureAwait(false);
            return KeyOf(queryId, startMs);
        }
        catch (ClickHouseServerException ex) when (!SignInRejected(ex))
        {
            return KeyOf(sent, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }
        catch (Exception ex) when (limit.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new TimeoutException($"The server did not answer the identity read within {limitS} s.", ex);
        }
    }

    /// <summary>The limit for a connection that is not Querithm's own (a test's): the default connect timeout's open limit.</summary>
    internal static readonly TimeSpan IdentityLimit = TimeSpan.FromSeconds(30);

    internal const string IdentitySql = "SELECT queryID(), toUnixTimestamp64Milli(now64(3))";

    static readonly ConditionalWeakTable<DbConnection, string> Tokens = new();

    /// <summary>The driver never reconnects a session underneath (there is none): the token is the connection object's own.</summary>
    public string ConnectionToken(DbConnection connection) => Tokens.GetValue(connection, _ => Guid.NewGuid().ToString("N"));

    /// <summary>
    /// HTTP keeps no session to set anything on, and a readonly = 1 user may change no setting: the statement only checks
    /// the connection. Monitor reads take no locks.
    /// </summary>
    public string MonitorSessionSetupSql => "SELECT 1";

    public void PrepareMonitorConnection(DbConnection connection) { } // the driver always throws ClickHouseServerException

    /// <summary>192 UNKNOWN_USER, 193 WRONG_PASSWORD, 194 REQUIRED_PASSWORD, 516 AUTHENTICATION_FAILED (what 26.x sends for each).</summary>
    public bool CredentialsRejected(Exception ex) => SignInRejected(ex);

    public bool ConnectionNeverCloses => true;

    /// <summary>A request that got no HTTP answer at all (refused, reset, no route, TLS). An answer with an error is the server's own.</summary>
    public bool ServerUnreachable(Exception ex)
    {
        if (ex is OperationCanceledException) return false; // our own limit ended it, whatever the socket said meanwhile
        for (var e = ex; e != null; e = e.InnerException)
            if (e is ClickHouseServerException) return false;
            else if (e is HttpRequestException { StatusCode: null }) return true;
        return false;
    }

    /// <summary>
    /// Over HTTP every request signs in again: a password changed while the monitor runs fails each read with one of these.
    /// The monitor's reads rethrow them, so the monitor stops instead of failing sign-ins every tick.
    /// </summary>
    internal static bool SignInRejected(Exception ex)
    {
        for (var e = ex; e != null; e = e.InnerException)
            if (e is ClickHouseServerException { ErrorCode: 192 or 193 or 194 or 516 }) return true;
        return false;
    }

    /// <summary>ClickHouse reports no wait types; nothing is ever categorised.</summary>
    public string WaitCategory(string waitType) => "Other";

    public bool IsBenignWait(string waitType) => false;

    /// <summary>"&lt;start ms&gt;:&lt;query id&gt;": 1–15 digits, a colon, a query id of printable ASCII without spaces; at most 64 characters.</summary>
    public bool IsValidInstance(string instance) => ParseInstance(instance) != null;

    /// <summary>A ClickHouse row carries no statement start (the query is the row): any value is refused at the boundary.</summary>
    public bool IsValidStatementStart(string statementStart) => false;

    /// <summary>The start and query id of a valid instance, else null.</summary>
    internal static (long StartMs, string QueryId)? ParseInstance(string? instance)
    {
        if (instance is null || instance.Length is < 3 or > 64) return null;
        var colon = instance.IndexOf(':');
        if (colon is < 1 or > 15 || instance.AsSpan(0, colon).ContainsAnyExceptInRange('0', '9')) return null;
        var queryId = instance[(colon + 1)..];
        if (!IsNameableQueryId(queryId)) return null;
        return long.TryParse(instance.AsSpan(0, colon), NumberStyles.None, CultureInfo.InvariantCulture, out var start) ? (start, queryId) : null;
    }

    /// <summary>A query id a key can carry: 1–<see cref="MaxQueryIdLength"/> characters of printable ASCII without spaces.</summary>
    internal static bool IsNameableQueryId(string queryId)
    {
        if (queryId.Length is 0 or > MaxQueryIdLength) return false;
        foreach (var c in queryId)
            if (c is < '!' or > '~') return false;
        return true;
    }

    /// <summary>
    /// The number users see for a query: the first 31 bits of SHA-256 over its id (never 0). The same id always gives the
    /// same number; two running queries share one only by chance (about 1 in 10⁷ for 20 queries), and the instance tells them apart.
    /// </summary>
    internal static long IdOf(string queryId)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(queryId), hash);
        var id = BinaryPrimitives.ReadUInt32BigEndian(hash) & 0x7FFF_FFFF;
        return id == 0 ? 1 : id;
    }

    /// <summary>The key of a query; the instance is empty (and the row not killable) when its id cannot be named in one.</summary>
    internal static SessionKey KeyOf(string queryId, long startMs) => new()
    {
        Id = IdOf(queryId),
        Instance = startMs >= 0 && IsNameableQueryId(queryId) ? $"{startMs.ToString(CultureInfo.InvariantCulture)}:{queryId}" : "",
    };

    // ---- probe ----

    /// <summary>Whether this user may read a system table: yes, refused (no grant), or the table does not exist.</summary>
    public enum Access { Yes, Denied, Missing }

    /// <summary>
    /// Raw probe values; <see cref="Capabilities"/> turns them into panes and reasons (pure, unit-tested).
    /// <paramref name="Unsupported"/> is set when the server lacks a function the monitor's reads use: the monitor then refuses to start.
    /// </summary>
    public sealed record Probe(string Version, string? Login, Access Processes, Access Metrics, Access Events, Access QueryLog, bool LogQueries, long ServerNowS,
        string? Unsupported = null);

    public async Task<IActivitySession> ProbeAsync(DbConnection connection, CancellationToken ct)
    {
        // The monitor's own identity comes from this same read (the query id it ran under, as the server reports it).
        (string, string?, bool, long, string, long) probe;
        try
        {
            probe = await ReadAsync(connection, ProbeServerSql, null, async (r, t) =>
            {
                if (!await r.ReadAsync(t).ConfigureAwait(false)) throw new InvalidOperationException("The server did not answer the monitor's probe.");
                return (r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), Convert.ToInt64(r.GetValue(2), CultureInfo.InvariantCulture) != 0,
                    Convert.ToInt64(r.GetValue(3), CultureInfo.InvariantCulture), r.GetString(4), Convert.ToInt64(r.GetValue(5), CultureInfo.InvariantCulture));
            }, ct).ConfigureAwait(false);
        }
        catch (ClickHouseServerException ex) when (ex.ErrorCode == UnknownFunction)
        {
            // A read that names a function the server does not have fails the same way on every retry: refuse instead.
            return await UnsupportedAsync(connection, ex, ct).ConfigureAwait(false);
        }
        var (version, login, logQueries, now, selfId, selfMs) = probe;
        var p = new Probe(ClickHouseProvider.CleanVersion(version), login,
            await AccessAsync(connection, "processes", ct).ConfigureAwait(false),
            await AccessAsync(connection, "metrics", ct).ConfigureAwait(false),
            await AccessAsync(connection, "events", ct).ConfigureAwait(false),
            await AccessAsync(connection, "query_log", ct).ConfigureAwait(false),
            logQueries, now);
        return new ClickHouseActivitySession(p, Capabilities(p), KeyOf(selfId, selfMs));
    }

    internal const string ProbeServerSql =
        "SELECT version(), currentUser(), toUInt8(getSetting('log_queries')), toInt64(toUnixTimestamp(now())), queryID(), toUnixTimestamp64Milli(now64(3))";

    /// <summary>UNKNOWN_FUNCTION: the server has no function of that name (an older release, or one a proxy refuses).</summary>
    internal const int UnknownFunction = 46;

    internal const string VersionSql = "SELECT version()";
    internal const string QueryIdSql = "SELECT queryID()";

    /// <summary>
    /// The probe named a function this server does not have. Two short reads say which release it is and whether
    /// <c>queryID()</c> is the one missing (the function an older server lacks); the session they return refuses to start,
    /// so the monitor stops with the reason instead of retrying a read that cannot succeed. Nothing else is read.
    /// </summary>
    async Task<IActivitySession> UnsupportedAsync(DbConnection connection, ClickHouseServerException probeError, CancellationToken ct)
    {
        // The release only names the server in the reason: a read the server refuses must not turn the refusal into a retry.
        var version = "";
        try
        {
            version = await ReadAsync(connection, VersionSql, null, async (r, t) =>
                await r.ReadAsync(t).ConfigureAwait(false) && !r.IsDBNull(0) ? r.GetString(0) : "", ct).ConfigureAwait(false);
        }
        catch (ClickHouseServerException ex) when (!SignInRejected(ex)) { }
        var hasQueryId = true;
        try { await ReadAsync(connection, QueryIdSql, null, async (r, t) => await r.ReadAsync(t).ConfigureAwait(false), ct).ConfigureAwait(false); }
        catch (ClickHouseServerException ex) when (ex.ErrorCode == UnknownFunction) { hasQueryId = false; }
        // Any other refusal leaves it unknown: the reason then quotes the probe's own error, which names the missing function.
        catch (ClickHouseServerException ex) when (!SignInRejected(ex)) { }
        var clean = ClickHouseProvider.CleanVersion(version);
        var p = new Probe(clean, null, Access.Missing, Access.Missing, Access.Missing, Access.Missing, false, DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            hasQueryId ? MissingFunctionReason(Named(version), ServerText(probeError)) : NoQueryIdReason(Named(version)));
        return new ClickHouseActivitySession(p, Capabilities(p), KeyOf(NewQueryId(), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
    }

    internal static string NoQueryIdReason(string version) =>
        $"The activity monitor needs the queryID() function to leave its own reads out of the list, and this ClickHouse server{Release(version)} does not have it " +
        "(an older release, or a proxy in front of the server refuses it). Query tabs still work.";

    internal static string MissingFunctionReason(string version, string serverText) =>
        $"The activity monitor cannot run on this ClickHouse server{Release(version)}: it lacks a function the monitor's reads use ({serverText}). Query tabs still work.";

    static string Release(string version) => string.IsNullOrEmpty(version) ? "" : $" ({version})";

    /// <summary>The release as the reason names it: none when the server did not say (never "unknown" in a sentence).</summary>
    static string Named(string rawVersion) => ClickHouseProvider.CleanVersion(rawVersion) is var v && v != "unknown" ? v : "";

    /// <summary>The system tables the monitor reads: constants of this class, never text from outside.</summary>
    static readonly Dictionary<string, string> ProbeSql = new(StringComparer.Ordinal)
    {
        ["processes"] = "SELECT 1 FROM system.processes LIMIT 0",
        ["metrics"] = "SELECT 1 FROM system.metrics LIMIT 0",
        ["events"] = "SELECT 1 FROM system.events LIMIT 0",
        ["query_log"] = "SELECT 1 FROM system.query_log LIMIT 0",
    };

    static async Task<Access> AccessAsync(DbConnection connection, string table, CancellationToken ct)
    {
        try
        {
            await ReadAsync(connection, ProbeSql[table], null, async (r, t) => await r.ReadAsync(t).ConfigureAwait(false), ct).ConfigureAwait(false);
            return Access.Yes;
        }
        catch (ClickHouseServerException ex) when (ex.ErrorCode == AccessDenied) { return Access.Denied; }
        catch (ClickHouseServerException ex) when (ex.ErrorCode == UnknownTable) { return Access.Missing; }
    }

    internal const int AccessDenied = 497, UnknownTable = 60, Readonly = 164;

    static string Grant(string table) => $"SELECT ON system.{table}";

    public const string TerminateReason =
        "ClickHouse over HTTP keeps no session to end: each query stands alone and nothing is left to roll back. Cancel the query instead.";

    public const string LocksReason = "ClickHouse has no row or transaction locks that queries wait on, so there is nothing to list.";
    public const string WaitsReason = "ClickHouse does not record time per wait type, so there are no wait counters to show.";
    public const string IoReason = "File I/O per file is not read for ClickHouse; the overview shows rows and bytes read per second.";
    public const string DeadlocksReason = "ClickHouse has no transactions that can deadlock.";

    public static MonitorCapabilities Capabilities(Probe p)
    {
        PaneCapability Pane(MonitorPane pane, bool ok, string? reason) => new() { Pane = pane, Available = ok, Reason = reason };
        var sessions = p.Processes == Access.Yes;
        var noProcesses = $"Running queries need {Grant("processes")} for this user.";
        return new MonitorCapabilities
        {
            ServerVersion = "ClickHouse " + p.Version,
            // system.processes lists every user's queries to a user granted SELECT on it (measured on 26.8).
            AllSessionsVisible = sessions,
            SessionsReason = sessions ? null : noProcesses,
            CanTerminate = false,
            TerminateReason = TerminateReason,
            // KILL QUERY reads system.processes itself: without the grant the server refuses it (497).
            CanCancelRequest = sessions,
            CancelReason = sessions ? null : $"Cancelling a query needs {Grant("processes")} for this user.",
            LivePlans = false,
            LivePlanReason = "The plan of a running query is not read here: open its text in a new tab and EXPLAIN it there.",
            QueryHashReason = null,
            Panes =
            [
                Pane(MonitorPane.Sessions, sessions, sessions ? "One row per running query (system.processes); HTTP keeps no session." : noProcesses),
                Pane(MonitorPane.Locks, false, LocksReason),
                Pane(MonitorPane.Waits, false, WaitsReason),
                Pane(MonitorPane.Metrics, p.Metrics == Access.Yes || p.Events == Access.Yes, MetricsReason(p)),
                Pane(MonitorPane.Io, false, IoReason),
                Pane(MonitorPane.TopQueries, p.QueryLog == Access.Yes, TopQueriesReason(p)),
                Pane(MonitorPane.Deadlocks, false, DeadlocksReason),
                Pane(MonitorPane.QueryStore, false, "Query Store is a SQL Server feature; on ClickHouse, system.query_log feeds Top queries."),
                Pane(MonitorPane.Health, false, "Querithm reads server health on SQL Server and PostgreSQL only."),
            ],
            Login = p.Login,
            // Who may cancel another user's query is the server's decision (KILL QUERY privilege): a refusal is reported as such.
            OtherLoginsReason = null,
        };
    }

    static string? MetricsReason(Probe p) => (p.Metrics, p.Events) switch
    {
        (Access.Yes, Access.Yes) => "ClickHouse does not report server CPU in these tables.",
        (Access.Yes, _) => $"Rates (queries, rows and bytes per second) need {Grant("events")}; only point values are shown.",
        (_, Access.Yes) => $"Point values (running queries, connections, memory, merges) need {Grant("metrics")}; only rates are shown.",
        _ => $"The overview needs {Grant("metrics")} and {Grant("events")} for this user.",
    };

    /// <summary>
    /// The log is read unless the grant is missing: a log missing at the probe may exist now (the server creates it at its
    /// first flush). <c>log_queries</c> is the monitor user's own setting and says nothing about other users' queries, so
    /// it only adds a note.
    /// </summary>
    internal static bool TopQueriesReady(Probe p) => p.QueryLog != Access.Denied;

    internal const string QueryLogMissing = "system.query_log does not exist on this server: query logging is off in its configuration (or nothing has been logged yet).";
    internal const string LogQueriesOff =
        "log_queries is off for this monitor's user: its own reads are not logged, and only the queries of users whose log_queries is on are listed.";
    const string TopQueriesSource = "Queries finished since the monitor started, from system.query_log (the server writes it every few seconds), grouped by normalized query hash.";

    static string TopQueriesReason(Probe p) => p.QueryLog switch
    {
        Access.Denied => $"Top queries need {Grant("query_log")} for this user.",
        Access.Missing => QueryLogMissing,
        _ when !p.LogQueries => LogQueriesOff,
        _ => TopQueriesSource,
    };

    /// <summary>The monitor does not start on a server without a function its reads use, or when this user may read none of the tables it uses.</summary>
    public static string? StartRefusal(Probe p) =>
        p.Unsupported ?? (p is { Processes: not Access.Yes, Metrics: not Access.Yes, Events: not Access.Yes, QueryLog: not Access.Yes }
            ? $"This ClickHouse user may read none of the system tables the activity monitor uses: grant it {Grant("processes")}, {Grant("metrics")}, {Grant("events")} and {Grant("query_log")}."
            : null);

    // ---- own-tab blocking banner ----

    /// <summary>ClickHouse has no transactions and no locks a query waits on: nothing can be blocked by a tab (no I/O).</summary>
    public Task<(BlockedBySummary[]? Rows, string? Unavailable)> BlockedByAsync(DbConnection connection, long[] ids, CancellationToken ct) =>
        Task.FromResult<(BlockedBySummary[]?, string?)>(([], null));

    // ---- reading ----

    /// <summary>
    /// One statement under a query id of its own, its parameters bound by <paramref name="bind"/>. The token ends the request
    /// and also cuts the connection's sockets: the driver reads rows with a synchronous Read() no token reaches. A read cut that
    /// way surfaces as the cancel it is.
    /// </summary>
    internal static async Task<T> ReadAsync<T>(DbConnection connection, string sql, Action<ClickHouseCommand>? bind,
        Func<DbDataReader, CancellationToken, Task<T>> read, CancellationToken ct, string? queryId = null)
    {
        ct.ThrowIfCancellationRequested();
        await using var cut = ClickHouseHttpConnection.CutOnCancel(connection, ct);
        await using var cmd = connection.CreateCommand() as ClickHouseCommand
            ?? throw new InvalidOperationException("The activity monitor for ClickHouse needs a ClickHouse connection.");
        cmd.CommandText = sql;
        cmd.QueryId = queryId ?? NewQueryId();
        bind?.Invoke(cmd);
        try
        {
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            return await read(r, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not ClickHouseServerException && ct.IsCancellationRequested)
        {
            throw new OperationCanceledException("The monitor's read was cancelled.", ex, ct);
        }
    }

    internal static void Bind(ClickHouseCommand cmd, string name, object value, string type) =>
        cmd.Parameters.Add(new ClickHouseDbParameter { ParameterName = name, Value = value, ClickHouseType = type });

    /// <summary>The server's message without its framing ("Code: 497. DB::Exception: … (version …)").</summary>
    internal static string ServerText(ClickHouseServerException ex) => ClickHouseProvider.ServerMessage(ex.Message).Text;
}

/// <summary>What the monitor saw of a running query: the identity a cancel re-checks on the server.</summary>
internal sealed record SeenQuery(string QueryId, long StartMs, string User, string Address, int Port);

/// <summary>One row of system.processes as read (before it becomes an <see cref="ActivityRow"/>).</summary>
internal sealed record ProcessRow(string QueryId, long DerivedStartMs, string User, string Address, int Port, string? Database, long ElapsedMs,
    long MemoryBytes, long ReadRows, long WrittenRows, long TotalRowsApprox, bool Initial, bool Internal, string? Kind, string? ClientName,
    string? UserAgent, int Interface, bool Cancelled, ulong NormalizedHash, string? Text, long TextLength, long? CpuUs);

/// <summary>Per-monitor-connection state: the probe, the start the monitor recorded for each running query, and the latest rows' identities.</summary>
sealed class ClickHouseActivitySession(ClickHouseActivity.Probe probe, MonitorCapabilities caps, SessionKey self) : IActivitySession
{
    public MonitorCapabilities Capabilities => caps;
    public string? StartRefusal => ClickHouseActivity.StartRefusal(probe);
    public SessionKey Self => self;
    public bool WaitsFromSessions => false;

    /// <summary>The latest read: query id → recorded start, and key → identity. Replaced whole (a kill can run on another connection meanwhile).</summary>
    sealed record Observed(IReadOnlyDictionary<string, long> Starts, IReadOnlyDictionary<SessionKey, SeenQuery> Seen);

    Observed _observed = new(new Dictionary<string, long>(), new Dictionary<SessionKey, SeenQuery>());

    internal SeenQuery? SeenOf(SessionKey key) => Volatile.Read(ref _observed).Seen.GetValueOrDefault(key);

    const int TextPreview = 4096;

    /// <summary>The running queries, the tick's own read left out (its query id is the server's <c>queryID()</c>).</summary>
    internal static string SessionsSql(bool databaseFilter) => $"""
        SELECT query_id, toUnixTimestamp64Milli(now64(3)) - toInt64(elapsed * 1000), user, toString(address), port, current_database,
               toInt64(elapsed * 1000), memory_usage, read_rows, written_rows, total_rows_approx, is_initial_query, is_internal, query_kind,
               client_name, http_user_agent, interface, is_cancelled, normalized_query_hash, substringUTF8(query, 1, {TextPreview}), lengthUTF8(query),
               if(mapContains(ProfileEvents, 'OSCPUVirtualTimeMicroseconds'), ProfileEvents['OSCPUVirtualTimeMicroseconds'], NULL),
               count() OVER ()
        FROM system.processes
        WHERE query_id != queryID(){(databaseFilter ? " AND current_database = {db:String}" : "")}
        ORDER BY elapsed DESC
        LIMIT {"{max:UInt32}"}
        """;

    public async Task<TickResult> TickAsync(DbConnection connection, TickRequest request, CancellationToken ct)
    {
        PaneResult<ActivityRow[]>? sessions = null;
        Dictionary<string, string?>? texts = null;
        PaneResult<MetricCounter[]>? metrics = null;
        string? reset = null;
        if (request.Sessions)
        {
            if (probe.Processes != ClickHouseActivity.Access.Yes) sessions = PaneResult<ActivityRow[]>.Degraded(Reason(MonitorPane.Sessions));
            else
                try { (sessions, texts) = await SessionsAsync(connection, request, ct).ConfigureAwait(false); }
                catch (ClickHouseServerException ex) when (!ClickHouseActivity.SignInRejected(ex)) { sessions = Failed<ActivityRow[]>(ex, "processes"); }
        }
        if (request.Metrics)
        {
            if (probe is { Metrics: not ClickHouseActivity.Access.Yes, Events: not ClickHouseActivity.Access.Yes })
                metrics = PaneResult<MetricCounter[]>.Degraded(Reason(MonitorPane.Metrics));
            else
                try { (metrics, reset) = await MetricsAsync(connection, ct).ConfigureAwait(false); }
                catch (ClickHouseServerException ex) when (!ClickHouseActivity.SignInRejected(ex)) { metrics = Failed<MetricCounter[]>(ex, "metrics / system.events"); }
        }
        var waits = request.Waits ? PaneResult<WaitCounter[]>.Degraded(ClickHouseActivity.WaitsReason) : null;
        var io = request.Io ? PaneResult<IoCounter[]>.Degraded(ClickHouseActivity.IoReason) : null;
        return new TickResult(sessions, texts, waits, metrics, io, reset);
    }

    string Reason(MonitorPane pane) => caps.Panes.First(p => p.Pane == pane).Reason ?? "Not available.";

    /// <summary>
    /// A refused read (a grant revoked since the probe) degrades with the grant it needs; any other server error is the pane's
    /// error. A rejected sign-in is not caught: it reaches the monitor, which stops rather than sign in again every tick.
    /// </summary>
    static PaneResult<T> Failed<T>(ClickHouseServerException ex, string table) => ex.ErrorCode == ClickHouseActivity.AccessDenied
        ? PaneResult<T>.Degraded($"This user may no longer read system.{table} ({ClickHouseActivity.ServerText(ex)}).")
        : PaneResult<T>.Error(ClickHouseActivity.ServerText(ex));

    async Task<(PaneResult<ActivityRow[]>, Dictionary<string, string?>)> SessionsAsync(DbConnection connection, TickRequest request, CancellationToken ct)
    {
        var (rows, total) = await ClickHouseActivity.ReadAsync(connection, SessionsSql(request.DatabaseFilter != null), cmd =>
        {
            if (request.DatabaseFilter != null) ClickHouseActivity.Bind(cmd, "db", request.DatabaseFilter, "String");
            ClickHouseActivity.Bind(cmd, "max", (uint)Math.Max(1, request.MaxSessions), "UInt32");
        }, async (r, t) =>
        {
            var list = new List<ProcessRow>();
            long total = 0;
            while (await r.ReadAsync(t).ConfigureAwait(false))
            {
                string? S(int i) => r.IsDBNull(i) ? null : Convert.ToString(r.GetValue(i), CultureInfo.InvariantCulture);
                long L(int i) => r.IsDBNull(i) ? 0 : Convert.ToInt64(r.GetValue(i), CultureInfo.InvariantCulture);
                list.Add(new ProcessRow(S(0) ?? "", L(1), S(2) ?? "", S(3) ?? "", (int)L(4), S(5), L(6), L(7), L(8), L(9), L(10), L(11) != 0, L(12) != 0, S(13),
                    S(14), S(15), (int)L(16), L(17) != 0, r.IsDBNull(18) ? 0 : Convert.ToUInt64(r.GetValue(18), CultureInfo.InvariantCulture), S(19), L(20),
                    r.IsDBNull(21) ? null : L(21)));
                total = L(22);
            }
            return (list, total);
        }, ct).ConfigureAwait(false);
        // A read cut at the cap keeps the starts of queries it did not reach: they keep their keys when they come back.
        var (result, texts, observed) = Map(rows, Volatile.Read(ref _observed).Starts, keepUnseen: total > rows.Count);
        Volatile.Write(ref _observed, new Observed(observed.Starts, observed.Seen));
        var pane = total > result.Length ? PaneResult<ActivityRow[]>.Truncated(result, (int)Math.Min(total, int.MaxValue)) : PaneResult<ActivityRow[]>.Ok(result);
        return (pane, texts);
    }

    /// <summary>
    /// Rows → monitor rows (pure, unit-tested). A query keeps the start recorded at its first read while the start derived
    /// now stays within the tolerance; beyond it, it is another query under the same id and gets a new key. With
    /// <paramref name="keepUnseen"/> (a truncated read) the starts of queries not in this read are kept, at most
    /// <see cref="MaxKeptStarts"/> of them.
    /// </summary>
    internal static (ActivityRow[] Rows, Dictionary<string, string?> Texts, (Dictionary<string, long> Starts, Dictionary<SessionKey, SeenQuery> Seen) Observed)
        Map(IReadOnlyList<ProcessRow> rows, IReadOnlyDictionary<string, long> previousStarts, bool keepUnseen = false)
    {
        var observed = Build(rows, previousStarts);
        if (keepUnseen)
            foreach (var (qid, start) in previousStarts)
            {
                if (observed.Observed.Starts.Count >= MaxKeptStarts) break;
                observed.Observed.Starts.TryAdd(qid, start);
            }
        return observed;
    }

    /// <summary>The recorded starts a truncated read keeps (the session cap is 1,000 rows).</summary>
    internal const int MaxKeptStarts = 10_000;

    static (ActivityRow[] Rows, Dictionary<string, string?> Texts, (Dictionary<string, long> Starts, Dictionary<SessionKey, SeenQuery> Seen) Observed)
        Build(IReadOnlyList<ProcessRow> rows, IReadOnlyDictionary<string, long> previousStarts)
    {
        var texts = new Dictionary<string, string?>();
        var starts = new Dictionary<string, long>(StringComparer.Ordinal);
        var seen = new Dictionary<SessionKey, SeenQuery>();
        var result = new ActivityRow[rows.Count];
        for (var i = 0; i < rows.Count; i++)
        {
            var x = rows[i];
            // A query id is unique per user only: two users (or clients) may run one under the same id at once.
            var startKey = StartKey(x);
            var start = previousStarts.TryGetValue(startKey, out var kept) && Math.Abs(kept - x.DerivedStartMs) <= ClickHouseActivity.StartToleranceMs ? kept : x.DerivedStartMs;
            starts[startKey] = start;
            var key = ClickHouseActivity.KeyOf(x.QueryId, start);
            if (key.Instance.Length > 0) seen[key] = new SeenQuery(x.QueryId, start, x.User, x.Address, x.Port);
            string? textId = null;
            if (!string.IsNullOrEmpty(x.Text))
            {
                textId = "q" + i.ToString(CultureInfo.InvariantCulture);
                texts[textId] = x.Text;
            }
            result[i] = new ActivityRow
            {
                Key = key,
                Login = x.User,
                Host = Host(x.Address),
                Program = !string.IsNullOrEmpty(x.ClientName) ? x.ClientName : !string.IsNullOrEmpty(x.UserAgent) ? Cut(x.UserAgent, 128) : InterfaceName(x.Interface),
                Database = string.IsNullOrEmpty(x.Database) ? null : x.Database,
                Status = x.Cancelled ? "cancelling" : "running",
                Command = string.IsNullOrEmpty(x.Kind) ? null : x.Kind,
                BackendType = x.Initial ? null : "secondary query (part of a distributed query)",
                IsUserSession = !x.Internal,
                BlockedBy = [],
                TextId = textId,
                TextNote = x.TextLength > TextPreview ? $"First {TextPreview:N0} of {x.TextLength:N0} characters." : null,
                QueryHash = x.NormalizedHash == 0 ? null : x.NormalizedHash.ToString(CultureInfo.InvariantCulture),
                ElapsedMs = x.ElapsedMs,
                CpuMs = x.CpuUs is { } us ? us / 1000 : null,
                Reads = x.ReadRows,
                Writes = x.WrittenRows,
                // The server's own estimate of the rows the query will read; a read past the estimate shows as done.
                PercentComplete = x.TotalRowsApprox > 0 ? Math.Min(100.0, x.ReadRows * 100.0 / x.TotalRowsApprox) : null,
                // The tracker can report a little below zero (memory freed by another thread): unknown rather than negative.
                GrantedMemoryKb = x.MemoryBytes >= 0 ? x.MemoryBytes / 1024 : null,
                IdentityHidden = key.Instance.Length > 0 ? null
                    : $"its query id ({x.QueryId.Length:N0} characters) is longer than {ClickHouseActivity.MaxQueryIdLength} or holds characters a cancel cannot name",
            };
        }
        // Two running queries with the same id that started in the same millisecond would share a key: neither can be named
        // safely in a cancel, so both are shown without an identity.
        foreach (var dup in result.GroupBy(r => r.Key).Where(g => g.Key.Instance.Length > 0 && g.Count() > 1).Select(g => g.Key).ToList())
        {
            seen.Remove(dup);
            for (var i = 0; i < result.Length; i++)
                if (result[i].Key == dup)
                    result[i] = result[i] with
                    {
                        Key = dup with { Instance = "" },
                        IdentityHidden = "another running query has the same query id and start, so a cancel could not tell them apart",
                    };
        }
        return (result, texts, (starts, seen));
    }

    /// <summary>What a recorded start belongs to: the query id with the user and client that run it.</summary>
    internal static string StartKey(ProcessRow x) => string.Join('\u0001', x.QueryId, x.User, x.Address, x.Port.ToString(CultureInfo.InvariantCulture));

    /// <summary>An IPv4 client as its IPv4 address (the server reports every address as IPv6).</summary>
    internal static string? Host(string address)
    {
        if (string.IsNullOrEmpty(address)) return null;
        const string mapped = "::ffff:";
        return address.StartsWith(mapped, StringComparison.OrdinalIgnoreCase) && System.Net.IPAddress.TryParse(address[mapped.Length..], out var v4)
            && v4.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? address[mapped.Length..] : address;
    }

    static string Cut(string s, int max) => s.Length <= max ? s : s[..max];

    /// <summary>system.processes' interface numbers (ClientInfo::Interface).</summary>
    internal static string? InterfaceName(int value) => value switch
    {
        1 => "TCP", 2 => "HTTP", 3 => "gRPC", 4 => "MySQL", 5 => "PostgreSQL", 6 => "local", 7 => "TCP (inter-server)",
        _ => null,
    };

    // ---- metrics ----

    static readonly string[] PointMetrics = ["Query", "Merge", "MemoryTracking", "TCPConnection", "HTTPConnection", "MySQLConnection", "PostgreSQLConnection"];
    static readonly string[] Events = ["Query", "FailedQuery", "SelectedRows", "SelectedBytes", "InsertedRows"];

    /// <summary>One request: the readable parts, each a constant SELECT over a constant name list, and the uptime (the reset marker).</summary>
    internal static string MetricsSql(bool metrics, bool events)
    {
        static string List(string[] names) => string.Join(", ", names.Select(n => $"'{n}'"));
        var parts = new List<string>();
        if (metrics) parts.Add($"SELECT 'm' AS src, metric AS name, toFloat64(value) AS v FROM system.metrics WHERE metric IN ({List(PointMetrics)})");
        if (events) parts.Add($"SELECT 'e' AS src, event AS name, toFloat64(value) AS v FROM system.events WHERE event IN ({List(Events)})");
        parts.Add("SELECT 'u' AS src, 'start' AS name, toFloat64(toUnixTimestamp(now()) - uptime()) AS v");
        return string.Join("\nUNION ALL\n", parts);
    }

    async Task<(PaneResult<MetricCounter[]>, string?)> MetricsAsync(DbConnection connection, CancellationToken ct)
    {
        var hasMetrics = probe.Metrics == ClickHouseActivity.Access.Yes;
        var hasEvents = probe.Events == ClickHouseActivity.Access.Yes;
        var values = await ClickHouseActivity.ReadAsync(connection, MetricsSql(hasMetrics, hasEvents), null, async (r, t) =>
        {
            var d = new Dictionary<string, double>(StringComparer.Ordinal);
            while (await r.ReadAsync(t).ConfigureAwait(false))
                d[r.GetString(0) + ":" + r.GetString(1)] = Convert.ToDouble(r.GetValue(2), CultureInfo.InvariantCulture);
            return d;
        }, ct).ConfigureAwait(false);
        var (counters, start) = Metrics(values, hasMetrics, hasEvents);
        _serverStart = StableStart(_serverStart, start);
        return (PaneResult<MetricCounter[]>.Ok(counters, Reason(MonitorPane.Metrics)), _serverStart?.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>The server start the reset marker carries (only the metrics job writes it).</summary>
    long? _serverStart;

    /// <summary>
    /// Counters restart with the server: its start (server clock now − uptime, whole seconds) is the reset marker. The two
    /// clocks can tick a second apart between reads, so a start within a few seconds of the one recorded is the same start
    /// (pure, unit-tested); a restart moves it by far more.
    /// </summary>
    internal static long? StableStart(long? recorded, double? read) =>
        read is not { } r ? recorded : recorded is { } k && Math.Abs(k - r) <= 5 ? k : (long)r;

    /// <summary>
    /// The overview counters (pure, unit-tested). Keys follow the other engines' (queries, activeConnections,
    /// userConnections); a value this user may not read is null with the grant it needs, never 0.
    /// </summary>
    internal static (MetricCounter[] Counters, double? ServerStartS) Metrics(IReadOnlyDictionary<string, double> values, bool metrics, bool events)
    {
        const string noEvents = "needs SELECT ON system.events", noMetrics = "needs SELECT ON system.metrics";
        double? E(string name) => events && values.TryGetValue("e:" + name, out var v) ? v : null;
        double? M(string name) => metrics && values.TryGetValue("m:" + name, out var v) ? v : null;
        string? Ne(double? v) => v != null ? null : events ? "not reported by this server" : noEvents;
        string? Nm(double? v) => v != null ? null : metrics ? "not reported by this server" : noMetrics;
        double? connections = null;
        foreach (var n in new[] { "TCPConnection", "HTTPConnection", "MySQLConnection", "PostgreSQLConnection" })
            if (M(n) is { } c) connections = (connections ?? 0) + c;
        var queries = E("Query");
        var failed = E("FailedQuery");
        var rows = E("SelectedRows");
        var bytes = E("SelectedBytes");
        var inserted = E("InsertedRows");
        var running = M("Query");
        var memory = M("MemoryTracking");
        var merges = M("Merge");
        MetricCounter[] list =
        [
            new("queries", queries, true, "perSec", Ne(queries)),
            new("failedQueries", failed, true, "perSec", Ne(failed)),
            new("activeConnections", running, false, "count", running != null ? "queries running now (this monitor's read included)" : Nm(running)),
            new("userConnections", connections, false, "count", connections != null ? "TCP, HTTP, MySQL and PostgreSQL connections (HTTP keep-alive included)" : Nm(connections)),
            new("memory", memory, false, "bytes", memory != null ? "memory tracked by the server" : Nm(memory)),
            new("merges", merges, false, "count", merges != null ? "background merges running now" : Nm(merges)),
            new("selectedRows", rows, true, "perSec", Ne(rows)),
            new("selectedBytes", bytes, true, "bytesPerSec", Ne(bytes)),
            new("insertedRows", inserted, true, "perSec", Ne(inserted)),
        ];
        return (list, values.TryGetValue("u:start", out var up) ? up : null);
    }

    // ---- panes ClickHouse has no data for ----

    public Task<PaneResult<LockRow[]>> LocksAsync(DbConnection connection, int max, CancellationToken ct) =>
        Task.FromResult(PaneResult<LockRow[]>.Degraded(ClickHouseActivity.LocksReason));

    public Task<IReadOnlyDictionary<(string Database, long ObjectId), string?>> ResolveObjectNamesAsync(DbConnection connection,
        IReadOnlyList<(string Database, long ObjectId)> ids, CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<(string Database, long ObjectId), string?>>(new Dictionary<(string, long), string?>());

    public Task<PaneResult<DeadlockEvent[]>> DeadlocksAsync(DbConnection connection, long fromMs, long toMs, int max, CancellationToken ct, bool recentOnly = false) =>
        Task.FromResult(PaneResult<DeadlockEvent[]>.Degraded(ClickHouseActivity.DeadlocksReason));

    public Task<string?> DeadlockXmlAsync(DbConnection connection, string eventId, long fromMs, long toMs, CancellationToken ct) => Task.FromResult<string?>(null);

    public Task<RollbackStatus?> RollbackStatusAsync(DbConnection connection, SessionKey key, CancellationToken ct) => Task.FromResult<RollbackStatus?>(null);

    // ---- top queries ----

    /// <summary>
    /// The server writes system.query_log every few seconds (flush_interval_milliseconds, 7.5 s by default): a minute that
    /// ended this long ago is complete, is added to the settled totals once and never read again. A row the server flushes
    /// later than this is not counted (ARCHITECTURE §16).
    /// </summary>
    internal const long SettleLagS = 120;

    /// <summary>A read of the unsettled minutes past this many groups stops the pane instead of holding them all.</summary>
    internal const int MaxTopRows = 400_000;

    const string QueryLogFilter = "type IN ('QueryFinish', 'ExceptionWhileProcessing') AND is_initial_query";

    /// <summary>
    /// Totals per normalized query, database and minute from <c>from</c> on: only the minutes not settled yet, so each read
    /// scans a few minutes of the log however long the monitor runs.
    /// </summary>
    internal const string TopQueriesSql = $"""
        SELECT normalized_query_hash, current_database, toInt64(toUnixTimestamp(toStartOfMinute(event_time))) AS minute, count(), sum(query_duration_ms),
               sumIf(ProfileEvents['OSCPUVirtualTimeMicroseconds'], mapContains(ProfileEvents, 'OSCPUVirtualTimeMicroseconds')),
               countIf(mapContains(ProfileEvents, 'OSCPUVirtualTimeMicroseconds')), sum(read_rows), sum(result_rows)
        FROM system.query_log
        WHERE event_date >= toDate(toDateTime({"{from:Int64}"})) AND event_time >= toDateTime({"{from:Int64}"}) AND {QueryLogFilter}
        GROUP BY normalized_query_hash, current_database, minute
        LIMIT {"{cap:UInt32}"}
        """;

    /// <summary>One group's counters: the sum of its minutes, and the latest minute it ran in.</summary>
    internal record struct TopAgg(long Execs, double DurationMs, double CpuUs, long CpuRows, long ReadRows, long ResultRows, long LastMinuteS = 0)
    {
        public static TopAgg operator +(TopAgg a, TopAgg b) =>
            new(a.Execs + b.Execs, a.DurationMs + b.DurationMs, a.CpuUs + b.CpuUs, a.CpuRows + b.CpuRows, a.ReadRows + b.ReadRows, a.ResultRows + b.ResultRows,
                Math.Max(a.LastMinuteS, b.LastMinuteS));
    }

    /// <summary>One row of the read: a group's counters in one minute.</summary>
    internal sealed record TopMinute(ulong Hash, string Database, long MinuteS, TopAgg Agg);

    /// <summary>
    /// After a pause or failing reads the next read starts at most this far back: the minutes before are not counted (the
    /// pane says so), and no read scans more of the log than this, however long the gap.
    /// </summary>
    internal const long MaxCatchUpS = 600;

    /// <summary>
    /// A group that has not run for this long leaves the settled totals (it counts from zero if it runs again, which Core's
    /// tracker reads as a new entry: its delta stays right). Keeps the totals bounded on a server with many distinct queries.
    /// </summary>
    internal const long RetainS = 3600;

    /// <summary>At most this many settled groups; past it the least recently run go first.</summary>
    internal const int MaxSettledGroups = 100_000;

    /// <summary>
    /// Totals of the minutes that ended at least <see cref="SettleLagS"/> before now, per group, and where the next read
    /// starts. Only the top-queries job touches them (one job at a time on the monitor connection).
    /// </summary>
    readonly Dictionary<(ulong Hash, string Database), TopAgg> _settled = [];
    long _settledUntilS = probe.ServerNowS;
    readonly Stopwatch _sinceProbe = Stopwatch.StartNew();

    /// <summary>The server clock now, from the probe's reading and this machine's monotonic clock since.</summary>
    long ServerNowS => probe.ServerNowS + (long)_sinceProbe.Elapsed.TotalSeconds;

    static long MinuteFloor(long s) => s - ((s % 60) + 60) % 60;

    public async Task<PaneResult<TopQueryRead>> TopQueriesAsync(DbConnection connection, CancellationToken ct)
    {
        // A log that did not exist at the probe may exist now (the server creates it at its first flush): it is read again.
        if (!ClickHouseActivity.TopQueriesReady(probe)) return PaneResult<TopQueryRead>.Degraded(Reason(MonitorPane.TopQueries));
        try
        {
            string? gap = null;
            var from = _settledUntilS;
            var floor = MinuteFloor(ServerNowS - MaxCatchUpS);
            if (from < floor)
            {
                from = floor;
                gap = "Queries that finished while top queries were not read (the monitor was paused, or its reads failed) are not counted.";
            }
            var rows = await ClickHouseActivity.ReadAsync(connection, TopQueriesSql, cmd =>
            {
                ClickHouseActivity.Bind(cmd, "from", from, "Int64");
                ClickHouseActivity.Bind(cmd, "cap", (uint)MaxTopRows + 1, "UInt32");
            }, async (r, t) =>
            {
                var list = new List<TopMinute>();
                while (await r.ReadAsync(t).ConfigureAwait(false))
                {
                    long L(int i) => Convert.ToInt64(r.GetValue(i), CultureInfo.InvariantCulture);
                    double D(int i) => Convert.ToDouble(r.GetValue(i), CultureInfo.InvariantCulture);
                    list.Add(new TopMinute(Convert.ToUInt64(r.GetValue(0), CultureInfo.InvariantCulture), r.IsDBNull(1) ? "" : r.GetString(1), L(2),
                        new TopAgg(L(3), D(4), D(5), L(6), L(7), L(8), L(2))));
                }
                return list;
            }, ct).ConfigureAwait(false);
            if (rows.Count > MaxTopRows)
                return PaneResult<TopQueryRead>.Degraded($"More than {MaxTopRows:N0} query groups finished in the last minutes; top queries are not read on a server this busy.");
            _settledUntilS = Settle(_settled, rows, from, ServerNowS - SettleLagS, out var entries);
            // A full read every time: settled totals plus the minutes still open, so every group's totals only grow.
            var note = "Logical reads are rows read." + (probe.LogQueries ? "" : " " + ClickHouseActivity.LogQueriesOff) + (gap == null ? "" : " " + gap);
            return PaneResult<TopQueryRead>.Ok(new TopQueryRead(entries, true, null), note);
        }
        catch (ClickHouseServerException ex) when (ex.ErrorCode == ClickHouseActivity.UnknownTable)
        {
            return PaneResult<TopQueryRead>.Degraded(ClickHouseActivity.QueryLogMissing);
        }
        catch (ClickHouseServerException ex) when (!ClickHouseActivity.SignInRejected(ex)) { return Failed<TopQueryRead>(ex, "query_log"); }
    }

    /// <summary>
    /// Adds the minutes that ended by <paramref name="boundaryS"/> to <paramref name="settled"/>, drops groups idle for
    /// <see cref="RetainS"/> (and the least recent past <see cref="MaxSettledGroups"/>), and returns where the next read
    /// starts (a whole minute); <paramref name="entries"/> are the cumulative totals of every group, settled and open
    /// (pure, unit-tested).
    /// </summary>
    internal static long Settle(Dictionary<(ulong Hash, string Database), TopAgg> settled, IReadOnlyList<TopMinute> rows, long fromS, long boundaryS, out TopQueryCounter[] entries)
    {
        var next = Math.Max(fromS, MinuteFloor(boundaryS));
        var open = new Dictionary<(ulong, string), TopAgg>();
        foreach (var m in rows)
        {
            var key = (m.Hash, m.Database);
            var agg = m.Agg with { LastMinuteS = m.MinuteS };
            if (m.MinuteS + 60 <= next) settled[key] = settled.GetValueOrDefault(key) + agg;
            else open[key] = open.GetValueOrDefault(key) + agg;
        }
        // At most a quarter of the groups leave in one read: Core's tracker reads 90 % of its entries vanishing at once as a
        // counter reset, which a burst of queries going idle together (or a pause longer than RetainS) must not look like.
        var budget = (settled.Count + open.Count) / 4;
        var idle = settled.Where(kv => kv.Value.LastMinuteS < next - RetainS && !open.ContainsKey(kv.Key))
            .OrderBy(kv => kv.Value.LastMinuteS).Take(budget).Select(kv => kv.Key).ToList();
        foreach (var k in idle) settled.Remove(k);
        if (settled.Count > MaxSettledGroups)
            foreach (var k in settled.Where(kv => !open.ContainsKey(kv.Key)).OrderBy(kv => kv.Value.LastMinuteS)
                         .Take(settled.Count - MaxSettledGroups * 9 / 10).Select(kv => kv.Key).ToList())
                settled.Remove(k);
        var totals = new Dictionary<(ulong Hash, string Database), TopAgg>(settled);
        foreach (var (key, agg) in open) totals[key] = totals.GetValueOrDefault(key) + agg;
        entries = [.. totals.Select(kv => TopEntry(kv.Key.Hash, kv.Key.Database, kv.Value.Execs, kv.Value.DurationMs,
            kv.Value.CpuRows > 0 ? kv.Value.CpuUs / 1000.0 : null, kv.Value.ReadRows, kv.Value.ResultRows))];
        return next;
    }
    /// <summary>One group's totals: keyed (and its text found again) by normalized hash and database.</summary>
    internal static TopQueryCounter TopEntry(ulong hash, string database, long execs, double durationMs, double? cpuMs, long readRows, long resultRows)
    {
        var key = TextKey(hash, database);
        return new TopQueryCounter(TopQueryKey.Of(key), hash.ToString(CultureInfo.InvariantCulture), database.Length == 0 ? null : database, key,
            execs, cpuMs, durationMs, readRows, null, resultRows);
    }

    internal static string TextKey(ulong hash, string database) => hash.ToString(CultureInfo.InvariantCulture) + "|" + database;

    internal static (ulong Hash, string Database)? ParseTextKey(string key)
    {
        var bar = key.IndexOf('|');
        return bar > 0 && ulong.TryParse(key.AsSpan(0, bar), NumberStyles.None, CultureInfo.InvariantCulture, out var h) ? (h, key[(bar + 1)..]) : null;
    }

    /// <summary>A text this long is cut: the pane opens it in a tab, the text store keeps it.</summary>
    const int TopTextMax = 100_000;

    internal static readonly string TopTextsSql = $"""
        SELECT normalized_query_hash, current_database, substringUTF8(any(query), 1, {TopTextMax})
        FROM system.query_log
        WHERE event_date >= toDate(toDateTime({"{from:Int64}"})) AND event_time >= toDateTime({"{from:Int64}"}) AND {QueryLogFilter}
          AND normalized_query_hash IN {"{hashes:Array(UInt64)}"}
        GROUP BY normalized_query_hash, current_database
        """;

    /// <summary>How far back a text is looked for: a group that last ran before this shows "text no longer available".</summary>
    internal const long TextWindowS = 3600;

    /// <summary>
    /// Samples already read, by text key: a normalized query's sample does not go stale the way a plan handle's text can,
    /// so the log is searched only for groups new to the top list. Bounded; cleared whole when full.
    /// </summary>
    readonly Dictionary<string, TopQueryText> _textCache = new(StringComparer.Ordinal);

    internal const int MaxCachedTexts = 2_000;

    /// <summary>A real sample of each group (literals included, as the query was sent), read in one request from the last hour.</summary>
    public async Task<IReadOnlyDictionary<string, TopQueryText>> TopQueryTextsAsync(DbConnection connection, IReadOnlyList<string> textKeys, CancellationToken ct)
    {
        var result = new Dictionary<string, TopQueryText>(StringComparer.Ordinal);
        foreach (var k in textKeys)
            if (_textCache.TryGetValue(k, out var cached)) result[k] = cached;
        var missing = textKeys.Where(k => !result.ContainsKey(k)).ToHashSet(StringComparer.Ordinal);
        var wanted = missing.Select(ParseTextKey).OfType<(ulong Hash, string Database)>().ToList();
        if (wanted.Count == 0) return result;
        var read = await ClickHouseActivity.ReadAsync(connection, TopTextsSql, cmd =>
        {
            ClickHouseActivity.Bind(cmd, "from", Math.Max(probe.ServerNowS, ServerNowS - TextWindowS), "Int64");
            ClickHouseActivity.Bind(cmd, "hashes", wanted.Select(w => w.Hash).Distinct().ToArray(), "Array(UInt64)");
        }, async (r, t) =>
        {
            var found = new Dictionary<string, TopQueryText>(StringComparer.Ordinal);
            while (await r.ReadAsync(t).ConfigureAwait(false))
            {
                var db = r.IsDBNull(1) ? "" : r.GetString(1);
                var key = TextKey(Convert.ToUInt64(r.GetValue(0), CultureInfo.InvariantCulture), db);
                if (missing.Contains(key)) found[key] = new TopQueryText(r.IsDBNull(2) ? null : r.GetString(2), db.Length == 0 ? null : db);
            }
            return found;
        }, ct).ConfigureAwait(false);
        // A group not found in the last hour is cached as having no text: the log is not searched for it again every run.
        foreach (var (hash, db) in wanted)
            read.TryAdd(TextKey(hash, db), new TopQueryText(null, db.Length == 0 ? null : db));
        if (_textCache.Count + read.Count > MaxCachedTexts) _textCache.Clear();
        foreach (var (k, v) in read)
        {
            result[k] = v;
            _textCache[k] = v;
        }
        return result;
    }

    // ---- cancel ----

    static KillResult Refused(string code, string why) => new() { Outcome = KillOutcome.Refused, Code = code, Message = why };

    /// <summary>
    /// One statement: the query is stopped only while it still has the identity the monitor saw — the same query id, user,
    /// client address and port, and a start within the tolerance of the recorded one. Every value is a bound parameter.
    /// </summary>
    internal const string KillSql = """
        KILL QUERY WHERE query_id = {qid:String} AND user = {user:String} AND address = toIPv6({address:String}) AND port = {port:UInt16}
          AND abs(toUnixTimestamp64Milli(now64(3)) - toInt64(elapsed * 1000) - {start:Int64}) <= {tolerance:Int64}
        ASYNC
        """;

    internal static void BindKill(ClickHouseCommand cmd, SeenQuery q)
    {
        ClickHouseActivity.Bind(cmd, "qid", q.QueryId, "String");
        ClickHouseActivity.Bind(cmd, "user", q.User, "String");
        ClickHouseActivity.Bind(cmd, "address", q.Address, "String");
        ClickHouseActivity.Bind(cmd, "port", (ushort)q.Port, "UInt16");
        ClickHouseActivity.Bind(cmd, "start", q.StartMs, "Int64");
        ClickHouseActivity.Bind(cmd, "tolerance", ClickHouseActivity.StartToleranceMs, "Int64");
    }

    /// <summary>The identity a key names, checked against the latest read; null with the refusal when it cannot be used.</summary>
    (SeenQuery? Seen, KillResult? Refusal) Target(SessionKey key)
    {
        if (ClickHouseActivity.ParseInstance(key.Instance) is not { } parsed || ClickHouseActivity.IdOf(parsed.QueryId) != key.Id)
            return (null, Refused("invalid", "The query's identity is not valid."));
        if (SeenOf(key) is not { } seen)
            return (null, new KillResult { Outcome = KillOutcome.Gone, Code = "gone", Message = "The query is no longer in the monitor's latest read; nothing was cancelled." });
        return (seen, null);
    }

    public async Task<KillResult> CancelRequestAsync(DbConnection connection, SessionKey key, string? statementStart, CancellationToken ct)
    {
        if (!caps.CanCancelRequest) return Refused("unsupported", caps.CancelReason ?? "Cancelling is not available here.");
        if (statementStart != null) return Refused("invalid", "A ClickHouse query has no statement start: the query itself is cancelled.");
        var (seen, refusal) = Target(key);
        if (refusal != null) return refusal;
        List<string> statuses;
        try
        {
            statuses = await ClickHouseActivity.ReadAsync(connection, KillSql, cmd => BindKill(cmd, seen!), async (r, t) =>
            {
                // A KILL that matched nothing answers with no columns at all (measured on 26.8).
                var list = new List<string>();
                var at = -1;
                for (var i = 0; i < r.FieldCount; i++)
                    if (r.GetName(i) == "kill_status") at = i;
                while (await r.ReadAsync(t).ConfigureAwait(false))
                    list.Add(at < 0 ? "an answer without a kill status" : Convert.ToString(r.GetValue(at), CultureInfo.InvariantCulture) ?? "");
                return list;
            }, ct).ConfigureAwait(false);
        }
        // 497: another user's query without the KILL QUERY privilege (or no SELECT on system.processes); 164: a readonly user.
        catch (ClickHouseServerException ex) when (ex.ErrorCode is ClickHouseActivity.AccessDenied or ClickHouseActivity.Readonly)
        {
            return Refused("denied", ex.ErrorCode == ClickHouseActivity.Readonly
                ? $"The server refused the cancel: {ClickHouseActivity.ServerText(ex)} This user's readonly setting does not allow it."
                : $"The server refused the cancel: {ClickHouseActivity.ServerText(ex)} Cancelling another user's query needs the KILL QUERY privilege.");
        }
        return statuses.Count == 0 ? await WhyNotAsync(connection, seen!, ct).ConfigureAwait(false) : Outcome(seen!.QueryId, statuses);
    }

    /// <summary>What KILL QUERY reported for the query (pure, unit-tested): waiting = asked to stop; finished = stopped.</summary>
    internal static KillResult Outcome(string queryId, IReadOnlyList<string> statuses) => statuses[0] switch
    {
        "waiting" => new KillResult { Outcome = KillOutcome.Done, Message = $"Cancel sent to query {queryId}: the server stops it at its next check." },
        "finished" => new KillResult { Outcome = KillOutcome.Done, Message = $"Query {queryId} was stopped." },
        var other => new KillResult { Outcome = KillOutcome.Failed, Code = "serverRefused", Message = $"The server did not stop query {queryId}: it reported {other}." },
    };

    async Task<KillResult> WhyNotAsync(DbConnection connection, SeenQuery seen, CancellationToken ct)
    {
        var running = await ClickHouseActivity.ReadAsync(connection, "SELECT count() FROM system.processes WHERE query_id = {qid:String}",
            cmd => ClickHouseActivity.Bind(cmd, "qid", seen.QueryId, "String"), async (r, t) =>
            {
                await r.ReadAsync(t).ConfigureAwait(false);
                return Convert.ToInt64(r.GetValue(0), CultureInfo.InvariantCulture);
            }, ct).ConfigureAwait(false);
        return running > 0
            ? new KillResult { Outcome = KillOutcome.Gone, Code = "gone", Message = $"Query id {seen.QueryId} now belongs to another query (a later start, another user or client); nothing was cancelled." }
            : new KillResult { Outcome = KillOutcome.Gone, Code = "gone", Message = "The query is no longer running on the server this request reached (it finished, or it runs on another replica behind the same address); nothing was cancelled." };
    }

    /// <summary>HTTP keeps no session: there is nothing to terminate (the capabilities say so; nothing is sent).</summary>
    public Task<KillResult> TerminateSessionAsync(DbConnection connection, SessionKey key, CancellationToken ct) =>
        Task.FromResult(Refused("unsupported", ClickHouseActivity.TerminateReason));

    /// <summary>Whether the query still runs with that identity; ClickHouse has no transaction to roll back.</summary>
    public async Task<KillPreview> KillPreviewAsync(DbConnection connection, SessionKey key, CancellationToken ct)
    {
        var (seen, refusal) = Target(key);
        if (refusal != null) return new KillPreview { Key = key, SessionEnded = true, Risk = RollbackRisk.None, Reason = refusal.Message };
        var detail = await ReadRunningAsync(connection, seen!, 1, ct).ConfigureAwait(false);
        return new KillPreview
        {
            Key = key, SessionEnded = detail == null, Risk = RollbackRisk.None, TxCount = 0,
            Reason = "ClickHouse has no transactions: a cancelled query stops, and blocks an INSERT already wrote stay written.",
        };
    }

    const int DetailText = 1024 * 1024;

    /// <summary>The query's text (up to 1 MB) while it still runs with the identity the monitor saw; null when it ended.</summary>
    async Task<(string? Text, long Length)?> ReadRunningAsync(DbConnection connection, SeenQuery seen, int textChars, CancellationToken ct) =>
        await ClickHouseActivity.ReadAsync(connection, """
            SELECT substringUTF8(query, 1, {chars:UInt32}), lengthUTF8(query) FROM system.processes
            WHERE query_id = {qid:String} AND user = {user:String} AND address = toIPv6({address:String}) AND port = {port:UInt16}
              AND abs(toUnixTimestamp64Milli(now64(3)) - toInt64(elapsed * 1000) - {start:Int64}) <= {tolerance:Int64}
            """, cmd =>
            {
                BindKill(cmd, seen);
                ClickHouseActivity.Bind(cmd, "chars", (uint)textChars, "UInt32");
            }, async (r, t) =>
            {
                if (!await r.ReadAsync(t).ConfigureAwait(false)) return ((string?, long)?)null;
                return (r.IsDBNull(0) ? null : r.GetString(0), Convert.ToInt64(r.GetValue(1), CultureInfo.InvariantCulture));
            }, ct).ConfigureAwait(false);

    public async Task<RequestDetail> RequestDetailAsync(DbConnection connection, SessionKey key, CancellationToken ct)
    {
        var (seen, refusal) = Target(key);
        if (refusal != null) return new RequestDetail { Key = key, TextNote = refusal.Message, PlanReason = caps.LivePlanReason };
        var detail = await ReadRunningAsync(connection, seen!, DetailText, ct).ConfigureAwait(false);
        if (detail is not { } d) return new RequestDetail { Key = key, TextNote = "The query finished.", PlanReason = caps.LivePlanReason };
        return new RequestDetail
        {
            Key = key, Text = d.Text, TextTruncated = d.Length > DetailText, TextNote = d.Text == null ? "The server shows no text for this query." : null,
            PlanReason = caps.LivePlanReason, OpenTx = 0,
        };
    }
}
