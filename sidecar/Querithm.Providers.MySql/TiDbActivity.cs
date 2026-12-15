using System.Data;
using System.Data.Common;
using System.Globalization;
using MySqlConnector;
using Querithm.Contract;
using Querithm.Contract.Providers;

namespace Querithm.Providers.MySql;

/// <summary>
/// Activity monitor for TiDB (Phase D7). TiDB has no performance_schema threads; it reports sessions in
/// <c>information_schema.CLUSTER_PROCESSLIST</c> (every TiDB server of the cluster, with the server's INSTANCE address),
/// open transactions in <c>CLUSTER_TIDB_TRX</c>, pessimistic lock waits in <c>DATA_LOCK_WAITS</c> and statement statistics
/// in <c>CLUSTER_STATEMENTS_SUMMARY</c>. Measured on 8.5.8 (single server and the PD / TiKV cluster):
/// <list type="bullet">
/// <item>Session identity = (connection id, INSTANCE). With global kill (on by default since 6.1) an id is unique across
/// the cluster while its session lives; TiDB shows no session start time, so a 32-bit id freed and handed to a new session
/// on the same server between the read and a kill is not told apart (the window is one round trip; the KILL is prepared
/// on the server from the row that still matches, never from text the webview sent).</item>
/// <item>A cancel names the running statement by its DIGEST: the KILL is sent only while the session still runs a
/// statement with that digest (the same statement shape run again would be stopped too).</item>
/// <item>KILL of an id that does not exist does nothing on TiDB (no 1094), so "gone" comes from the check before it.</item>
/// <item>No wait counters, no file I/O, no live plans; CPU and query rates are in TiDB's Prometheus metrics, which Querithm
/// does not read. Each is degraded with its reason.</item>
/// </list>
/// </summary>
public sealed class TiDbActivity : IActivityProvider
{
    public async Task<SessionKey> IdentityAsync(DbConnection connection, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT p.ID, p.INSTANCE FROM information_schema.CLUSTER_PROCESSLIST p WHERE p.ID = CONNECTION_ID()";
        try
        {
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await r.ReadAsync(ct).ConfigureAwait(false) || r.IsDBNull(1))
                throw new IdentityUnavailableException("CLUSTER_PROCESSLIST does not show this connection, so its identity cannot be verified.");
            return new SessionKey { Id = Convert.ToInt64(r.GetValue(0), CultureInfo.InvariantCulture), Instance = r.GetString(1) };
        }
        // 1227 / 1142: the account may not read the cluster tables.
        catch (MySqlException ex) when (ex.Number is 1142 or 1227 or 1146)
        {
            throw new IdentityUnavailableException($"The server refused this connection's read of its own session in CLUSTER_PROCESSLIST ({ex.Number}).", ex);
        }
    }

    public string ConnectionToken(DbConnection connection) =>
        connection is MySqlConnection m ? TiDbProvider.ConnectionIdOf(m).ToString(CultureInfo.InvariantCulture) : connection.GetHashCode().ToString(CultureInfo.InvariantCulture);

    /// <summary>Autocommit; short lock waits; every monitor read stops itself after 10 s (TiDB's max_execution_time, reads only).</summary>
    public string MonitorSessionSetupSql => "SET SESSION innodb_lock_wait_timeout = 2; SET SESSION max_execution_time = 10000;";

    public void PrepareMonitorConnection(DbConnection connection) { }

    public bool CredentialsRejected(Exception ex) => ex is MySqlException { Number: 1045 or 1862 or 1820 };

    public const string Lock = "Lock", Other = "Other";
    /// <summary>The one wait TiDB reports per session: a pessimistic transaction waiting for a row lock (TIDB_TRX.STATE).</summary>
    public const string LockWait = "lock:LockWaiting";

    public string WaitCategory(string waitType) => waitType.StartsWith("lock:", StringComparison.Ordinal) ? Lock : Other;

    public bool IsBenignWait(string waitType) => waitType == "idle";

    /// <summary>A TiDB server's status address as CLUSTER_PROCESSLIST reports it: host (name, IPv4 or [IPv6]) and port.</summary>
    public bool IsValidInstance(string instance) =>
        instance.Length is > 0 and <= 64 && instance.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or ':' or '-' or '_' or '[' or ']');

    /// <summary>The running statement's DIGEST (64 hex characters).</summary>
    public bool IsValidStatementStart(string statementStart) => statementStart.Length == 64 && statementStart.All(char.IsAsciiHexDigit);

    // ---- probe ----

    /// <summary>Raw probe values; <see cref="Capabilities"/> turns them into panes and reasons (pure, unit-tested).</summary>
    public sealed record Probe(string Version, bool Process, bool KillOthers, string? Login, bool StatementSummary);

    public async Task<IActivitySession> ProbeAsync(DbConnection connection, CancellationToken ct)
    {
        Probe p;
        await using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = """
                SELECT VERSION(), CURRENT_USER(),
                  EXISTS (SELECT 1 FROM information_schema.USER_PRIVILEGES p WHERE p.GRANTEE = CONCAT('''', SUBSTRING_INDEX(CURRENT_USER(), '@', 1), '''@''', SUBSTRING_INDEX(CURRENT_USER(), '@', -1), '''') AND p.PRIVILEGE_TYPE = 'PROCESS'),
                  EXISTS (SELECT 1 FROM information_schema.USER_PRIVILEGES p WHERE p.GRANTEE = CONCAT('''', SUBSTRING_INDEX(CURRENT_USER(), '@', 1), '''@''', SUBSTRING_INDEX(CURRENT_USER(), '@', -1), '''') AND p.PRIVILEGE_TYPE IN ('SUPER', 'CONNECTION_ADMIN')),
                  @@tidb_enable_stmt_summary
                """;
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            await r.ReadAsync(ct).ConfigureAwait(false);
            p = new Probe(TiDbProvider.TiDbVersion(r.GetString(0)), Convert.ToInt64(r.GetValue(2), CultureInfo.InvariantCulture) == 1,
                Convert.ToInt64(r.GetValue(3), CultureInfo.InvariantCulture) == 1, r.IsDBNull(1) ? null : r.GetString(1),
                !r.IsDBNull(4) && Convert.ToString(r.GetValue(4), CultureInfo.InvariantCulture) is "1" or "ON");
        }
        // USER_PRIVILEGES lists the account's own grants only: PROCESS granted through a (default) role is found by reading.
        if (!p.Process && await ReadsLockWaitsAsync(connection, ct).ConfigureAwait(false)) p = p with { Process = true };
        var self = await IdentityAsync(connection, ct).ConfigureAwait(false);
        return new TiDbActivitySession(p, Capabilities(p), self);
    }

    /// <summary>
    /// Whether this account may read DATA_LOCK_WAITS, which TiDB allows with PROCESS however it was granted (directly or
    /// through an active role). LIMIT 1, not 0: TiDB plans LIMIT 0 as an empty result without reading the table, so the
    /// privilege check would not run. Bounded on the server (the driver's timeout cancel breaks a TiDB connection).
    /// </summary>
    internal static async Task<bool> ReadsLockWaitsAsync(DbConnection connection, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandTimeout = 0;
        cmd.CommandText = ReadsLockWaitsSql;
        try
        {
            await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
            return true;
        }
        // The server's time limit (TiDB's memory tables may say 1105 "context canceled" instead): the check had passed.
        catch (MySqlException ex) when (ex.Number == 3024 || TiDbErrors.ExplainText(ex.Number, ex.Message) != null) { return true; }
        // No PROCESS (1227 / 1142), or another refusal: the lock panes say what they need, and the monitor runs without them.
        catch (MySqlException) when (!ct.IsCancellationRequested && connection.State == ConnectionState.Open) { return false; }
    }

    internal static readonly string ReadsLockWaitsSql = $"SELECT /*+ MAX_EXECUTION_TIME({BannerReadLimitMs}) */ 1 FROM information_schema.DATA_LOCK_WAITS LIMIT 1";

    public const string NoCpu = "TiDB reports CPU and query rates through its Prometheus metrics, which Querithm does not read.";

    public static MonitorCapabilities Capabilities(Probe p)
    {
        PaneCapability Pane(MonitorPane pane, bool ok, string? reason) => new() { Pane = pane, Available = ok, Reason = reason };
        return new MonitorCapabilities
        {
            ServerVersion = "TiDB " + p.Version,
            AllSessionsVisible = p.Process,
            SessionsReason = p.Process ? null : "Only this account's sessions are visible (other accounts need the PROCESS privilege).",
            CanTerminate = true,
            TerminateReason = p.KillOthers ? null : "Only this account's own sessions can be cancelled or terminated (others need SUPER or CONNECTION_ADMIN).",
            CanCancelRequest = true,
            LivePlans = false,
            LivePlanReason = "The plan of a running statement is not read here (TiDB keeps it in CLUSTER_PROCESSLIST only as an encoded plan); EXPLAIN the text in a new tab.",
            QueryHashReason = null,
            Panes =
            [
                Pane(MonitorPane.Sessions, true, p.Process ? "Every TiDB server of the cluster (CLUSTER_PROCESSLIST)." : "Other accounts' sessions are hidden (requires the PROCESS privilege)."),
                Pane(MonitorPane.Locks, p.Process, p.Process
                    ? "TiDB lists the row locks transactions wait for and who holds them (DATA_LOCK_WAITS), not every lock held."
                    : "TiDB's lock waits (DATA_LOCK_WAITS) need the PROCESS privilege."),
                Pane(MonitorPane.Waits, false, "TiDB has no wait counters; a session waiting for a row lock shows in the session list."),
                Pane(MonitorPane.Metrics, true, NoCpu),
                Pane(MonitorPane.Io, false, "TiDB does not report file I/O from SQL (TiKV's I/O is in its Prometheus metrics)."),
                Pane(MonitorPane.TopQueries, p.StatementSummary, p.StatementSummary
                    ? "From TiDB's statement summary (CLUSTER_STATEMENTS_SUMMARY): it starts again every tidb_stmt_summary_refresh_interval (30 minutes by default)."
                    : "TiDB's statement summary is off (tidb_enable_stmt_summary = OFF)."),
                Pane(MonitorPane.Deadlocks, p.Process, p.Process
                    ? "TiDB keeps the last deadlocks of each server (CLUSTER_DEADLOCKS; 10 by default, its pessimistic-txn.deadlock-history-capacity). It does not record which transaction it rolled back, nor the sessions."
                    : "TiDB's deadlock history (CLUSTER_DEADLOCKS) needs the PROCESS privilege."),
                Pane(MonitorPane.QueryStore, false, "Query Store is a SQL Server feature; on TiDB, the statement summary feeds Top queries."),
                Pane(MonitorPane.Health, false, "Querithm reads server health on SQL Server and PostgreSQL only."),
            ],
            Login = p.Login,
            OtherLoginsReason = p.KillOthers ? null : "Cancelling or terminating another account's session requires SUPER or CONNECTION_ADMIN.",
        };
    }

    // ---- own-tab blocking banner ----

    /// <summary>
    /// The row-lock waits as (waiting session, holding session) pairs: DATA_LOCK_WAITS keys by transaction start ts. Each
    /// side carries its TiDB server (INSTANCE): without global kill two servers can hand out the same connection id, so the
    /// waiting row is found by (instance, id). A blocker is still named by its id alone: ActivityRow.BlockedBy, and with it
    /// the blocking tree and the banner, carry no server.
    /// </summary>
    internal const string WaitPairs = """
        SELECT wx.SESSION_ID AS waiter, hx.SESSION_ID AS blocker, wx.WAITING_START_TIME AS since, wx.INSTANCE AS waiter_instance
        FROM information_schema.DATA_LOCK_WAITS w
        JOIN information_schema.CLUSTER_TIDB_TRX wx ON wx.ID = w.TRX_ID
        JOIN information_schema.CLUSTER_TIDB_TRX hx ON hx.ID = w.CURRENT_HOLDING_TRX_ID
        """;

    /// <summary>
    /// The own-tab banner's lock-wait read stops itself on the server after this (TiDB reads hints on SELECT): under Core's
    /// own 5 s bound for the check (BlockingBannerService.CheckTimeoutMs), so the server stops it first and the driver's
    /// cancel — which would close the connection — is not reached.
    /// </summary>
    internal const int BannerReadLimitMs = 3000;

    public async Task<(BlockedBySummary[]? Rows, string? Unavailable)> BlockedByAsync(DbConnection connection, long[] ids, CancellationToken ct)
    {
        if (ids.Length == 0) return ([], null);
        await using var cmd = connection.CreateCommand();
        // Bounded on the server (MAX_EXECUTION_TIME below), not by the driver: its timeout cancel breaks a TiDB connection.
        cmd.CommandTimeout = 0;
        var names = new List<string>();
        for (var i = 0; i < ids.Length; i++)
        {
            names.Add("@b" + i.ToString(CultureInfo.InvariantCulture));
            cmd.Parameters.Add(new MySqlParameter(names[^1], ids[i]));
        }
        // No check of USER_PRIVILEGES first: it lists the account's own grants only, not PROCESS through a role. Reading
        // DATA_LOCK_WAITS without PROCESS is refused (1227), which says the same.
        cmd.CommandText = $"""
            SELECT /*+ MAX_EXECUTION_TIME({BannerReadLimitMs}) */ x.blocker, COUNT(DISTINCT x.waiter_instance, x.waiter), MAX(TIMESTAMPDIFF(MICROSECOND, x.since, NOW(6)) DIV 1000)
            FROM ({WaitPairs}) x WHERE x.blocker IN ({string.Join(", ", names)}) GROUP BY x.blocker
            """;
        try
        {
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            var rows = new List<BlockedBySummary>();
            while (await r.ReadAsync(ct).ConfigureAwait(false))
                rows.Add(new BlockedBySummary(Convert.ToInt64(r.GetValue(0), CultureInfo.InvariantCulture), Convert.ToInt32(r.GetValue(1), CultureInfo.InvariantCulture),
                    r.IsDBNull(2) ? 0 : Convert.ToInt64(r.GetValue(2), CultureInfo.InvariantCulture)));
            return (rows.ToArray(), null);
        }
        catch (MySqlException ex) when (ex.Number is 1227 or 1142)
        {
            return (null, "Seeing other accounts' sessions requires the PROCESS privilege.");
        }
        catch (MySqlException ex) when (ex.Number == 1146)
        {
            return (null, $"TiDB's lock-wait tables cannot be read by this account ({ex.Number}).");
        }
        // Its server-side limit (3024, or 1105 "context canceled" inside TiDB's memory tables) is thrown as it is: the banner
        // retries silently next cycle on the same, still healthy connection, without hiding a banner it shows.
    }
}

/// <summary>Per-monitor-connection state: the probe and its capabilities.</summary>
sealed class TiDbActivitySession(TiDbActivity.Probe probe, MonitorCapabilities caps, SessionKey self) : IActivitySession
{
    public MonitorCapabilities Capabilities => caps;
    public string? StartRefusal => null; // TiDbProvider opens 8.5 and later only
    public SessionKey Self => self;
    public bool WaitsFromSessions => false;

    string Reason(MonitorPane pane) => caps.Panes.First(p => p.Pane == pane).Reason ?? "not available";

    /// <summary>Sessions of every TiDB server, with the open transaction; then the lock-wait pairs.</summary>
    const string SessionsSql = $"""
        SELECT p.INSTANCE, p.ID, p.USER, p.HOST, p.DB, p.COMMAND, p.STATE, p.TIME, LEFT(p.INFO, 4096), CHAR_LENGTH(p.INFO), p.DIGEST, p.ROWS_AFFECTED,
               x.STATE, TIMESTAMPDIFF(MICROSECOND, x.START_TIME, NOW(6)) DIV 1000, TIMESTAMPDIFF(MICROSECOND, x.WAITING_START_TIME, NOW(6)) DIV 1000, x.MEM_BUFFER_KEYS,
               COUNT(*) OVER ()
        FROM information_schema.CLUSTER_PROCESSLIST p
        LEFT JOIN information_schema.CLUSTER_TIDB_TRX x ON x.INSTANCE = p.INSTANCE AND x.SESSION_ID = p.ID
        WHERE (@db IS NULL OR p.DB = @db)
        ORDER BY CASE WHEN x.STATE = 'LockWaiting' THEN 0 WHEN p.COMMAND <> 'Sleep' THEN 1 ELSE 2 END, p.ID
        LIMIT @max;
        {TiDbActivity.WaitPairs};
        """;

    /// <summary>Cheap counts for the overview: sessions, running ones, and idle ones holding a transaction open.</summary>
    const string MetricsSql = """
        SELECT COUNT(*), SUM(p.COMMAND <> 'Sleep'), SUM(p.COMMAND = 'Sleep' AND x.SESSION_ID IS NOT NULL)
        FROM information_schema.CLUSTER_PROCESSLIST p LEFT JOIN information_schema.CLUSTER_TIDB_TRX x ON x.INSTANCE = p.INSTANCE AND x.SESSION_ID = p.ID;
        SHOW GLOBAL STATUS LIKE 'Uptime';
        """;

    public async Task<TickResult> TickAsync(DbConnection connection, TickRequest request, CancellationToken ct)
    {
        PaneResult<ActivityRow[]>? sessions = null;
        Dictionary<string, string?>? texts = null;
        PaneResult<MetricCounter[]>? metrics = null;
        string? reset = null;
        if (request.Sessions)
        {
            try { (sessions, texts) = await SessionsAsync(connection, request, ct).ConfigureAwait(false); }
            catch (MySqlException ex) { sessions = PaneResult<ActivityRow[]>.Error(ex.Message); }
        }
        var waits = request.Waits ? PaneResult<WaitCounter[]>.Degraded(Reason(MonitorPane.Waits)) : null;
        if (request.Metrics)
        {
            try { (metrics, reset) = await MetricsAsync(connection, ct).ConfigureAwait(false); }
            catch (MySqlException ex) { metrics = PaneResult<MetricCounter[]>.Error(ex.Message); }
        }
        var io = request.Io ? PaneResult<IoCounter[]>.Degraded(Reason(MonitorPane.Io)) : null;
        return new TickResult(sessions, texts, waits, metrics, io, reset);
    }

    async Task<(PaneResult<ActivityRow[]>, Dictionary<string, string?>)> SessionsAsync(DbConnection connection, TickRequest request, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = SessionsSql;
        cmd.Parameters.Add(new MySqlParameter("@db", (object?)request.DatabaseFilter ?? DBNull.Value));
        cmd.Parameters.Add(new MySqlParameter("@max", Math.Max(1, request.MaxSessions)));
        var rows = new List<Raw>();
        var total = 0;
        var blockers = new Dictionary<(string Instance, long Id), HashSet<long>>();
        await using (var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                long? L(int i) => r.IsDBNull(i) ? null : Convert.ToInt64(r.GetValue(i), CultureInfo.InvariantCulture);
                string? S(int i) => r.IsDBNull(i) ? null : Convert.ToString(r.GetValue(i), CultureInfo.InvariantCulture);
                rows.Add(new Raw(S(0) ?? "", L(1)!.Value, S(2), S(3), S(4), S(5), S(6), L(7), S(8), L(9), S(10), L(11), S(12), L(13), L(14), L(15)));
                total = (int)(L(16) ?? 0);
            }
            if (await r.NextResultAsync(ct).ConfigureAwait(false))
                while (await r.ReadAsync(ct).ConfigureAwait(false))
                {
                    if (r.IsDBNull(0) || r.IsDBNull(1)) continue;
                    var waiter = (Convert.ToString(r.GetValue(3), CultureInfo.InvariantCulture) ?? "", Convert.ToInt64(r.GetValue(0), CultureInfo.InvariantCulture));
                    var blocker = Convert.ToInt64(r.GetValue(1), CultureInfo.InvariantCulture);
                    (blockers.TryGetValue(waiter, out var b) ? b : blockers[waiter] = []).Add(blocker);
                }
        }
        var texts = new Dictionary<string, string?>();
        var result = rows.Select(x =>
        {
            string? textId = null;
            if (x.Info != null)
            {
                textId = "s" + x.Id.ToString(CultureInfo.InvariantCulture) + "@" + x.Instance;
                texts[textId] = x.Info;
            }
            var sleeping = x.Command == "Sleep";
            var lockWait = x.TrxState == "LockWaiting";
            var digest = !sleeping && x.Digest is { Length: 64 } d ? d : null;
            return new ActivityRow
            {
                Key = new SessionKey { Id = x.Id, Instance = x.Instance },
                Login = x.User, Host = x.Host, Database = x.Db,
                Status = sleeping ? (x.TrxState != null ? "idle in transaction" : "sleeping") : "running",
                Command = x.Command, BackendType = "foreground", IsUserSession = x.User is not null,
                WaitType = lockWait ? TiDbActivity.LockWait : null, WaitResource = lockWait ? "row lock (pessimistic transaction)" : null, WaitMs = lockWait ? x.WaitMs : null,
                // The lock waits are read after the sessions: a session read asleep is not blocked in this tick, unless its
                // transaction already shows LockWaiting (see MySqlActivity).
                BlockedBy = (!sleeping || lockWait) && blockers.TryGetValue((x.Instance, x.Id), out var b) ? [.. b.Order()] : [],
                TextId = textId, TextNote = x.InfoLength > 4096 ? $"First 4,096 of {x.InfoLength:N0} characters." : null,
                QueryHash = digest, ElapsedMs = sleeping ? null : x.Seconds * 1000, TxElapsedMs = x.TxMs,
                StateChangeMs = x.Seconds * 1000, StatementStart = digest, RowCount = x.RowsAffected,
                OpenTx = x.TrxState != null ? 1 : 0,
            };
        }).ToArray();
        var pane = total > result.Length ? PaneResult<ActivityRow[]>.Truncated(result, total) : PaneResult<ActivityRow[]>.Ok(result);
        return (pane, texts);
    }

    sealed record Raw(string Instance, long Id, string? User, string? Host, string? Db, string? Command, string? State, long? Seconds, string? Info, long? InfoLength,
        string? Digest, long? RowsAffected, string? TrxState, long? TxMs, long? WaitMs, long? BufferKeys);

    async Task<(PaneResult<MetricCounter[]>, string?)> MetricsAsync(DbConnection connection, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = MetricsSql;
        long? all, running, idleInTx;
        double? uptime = null;
        await using (var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            await r.ReadAsync(ct).ConfigureAwait(false);
            long? L(int i) => r.IsDBNull(i) ? null : Convert.ToInt64(r.GetValue(i), CultureInfo.InvariantCulture);
            (all, running, idleInTx) = (L(0), L(1) ?? 0, L(2) ?? 0);
            await r.NextResultAsync(ct).ConfigureAwait(false);
            if (await r.ReadAsync(ct).ConfigureAwait(false)
                && double.TryParse(Convert.ToString(r.GetValue(1), CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out var u)) uptime = u;
        }
        var list = new List<MetricCounter>
        {
            new("queries", null, true, "perSec", TiDbActivity.NoCpu),
            new("activeConnections", running, false, "count"),
            new("userConnections", all, false, "count"),
            new("idleInTx", idleInTx, false, "count"),
            new("deadlocks", null, true, "count", "TiDB keeps no deadlock counter; recent deadlocks are in CLUSTER_DEADLOCKS."),
            new("cpu", null, false, "percent", TiDbActivity.NoCpu),
        };
        var marker = uptime is { } up ? DateTimeOffset.UtcNow.AddSeconds(-up).ToUnixTimeSeconds() / 60 : (long?)null;
        return (PaneResult<MetricCounter[]>.Ok(list.ToArray()), marker?.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>DATA_LOCK_WAITS: each wait as the waiter's "waiting" row and the holder's "granted" row on the same key.</summary>
    public async Task<PaneResult<LockRow[]>> LocksAsync(DbConnection connection, int max, CancellationToken ct)
    {
        if (!probe.Process) return PaneResult<LockRow[]>.Degraded(Reason(MonitorPane.Locks));
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT wx.SESSION_ID, wx.INSTANCE, hx.SESSION_ID, hx.INSTANCE, w.KEY_INFO, w.KEY
            FROM information_schema.DATA_LOCK_WAITS w
            JOIN information_schema.CLUSTER_TIDB_TRX wx ON wx.ID = w.TRX_ID
            LEFT JOIN information_schema.CLUSTER_TIDB_TRX hx ON hx.ID = w.CURRENT_HOLDING_TRX_ID
            """;
        try
        {
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            var list = new List<LockRow>();
            var total = 0;
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                // KEY_INFO is TiDB's decoded key ({"db_name", "table_name", "handle_type", …}); the raw key otherwise.
                var what = r.IsDBNull(4) ? (r.IsDBNull(5) ? null : r.GetString(5)) : r.GetString(4);
                var (db, obj) = KeyObject(what);
                void Add(long id, string instance, string status)
                {
                    total++;
                    if (list.Count < max)
                        list.Add(new LockRow { Key = new SessionKey { Id = id, Instance = instance }, ResourceType = "ROW", Database = db, Object = obj ?? what, Mode = "pessimistic", Status = status, Count = 1 });
                }
                Add(Convert.ToInt64(r.GetValue(0), CultureInfo.InvariantCulture), r.GetString(1), "waiting");
                if (!r.IsDBNull(2) && !r.IsDBNull(3)) Add(Convert.ToInt64(r.GetValue(2), CultureInfo.InvariantCulture), r.GetString(3), "granted");
            }
            return total > list.Count ? PaneResult<LockRow[]>.Truncated(list.ToArray(), total) : PaneResult<LockRow[]>.Ok(list.ToArray(), Reason(MonitorPane.Locks));
        }
        catch (MySqlException ex) { return PaneResult<LockRow[]>.Error(ex.Message); }
    }

    /// <summary>The database and table KEY_INFO names (a JSON object TiDB writes), or (null, null).</summary>
    internal static (string? Database, string? Object) KeyObject(string? keyInfo)
    {
        if (keyInfo is not { Length: > 1 } || keyInfo[0] != '{') return (null, null);
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(keyInfo);
            string? S(string name) => doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() : null;
            var table = S("table_name");
            var index = S("index_name");
            return (S("db_name"), table == null ? null : index == null ? table : $"{table}.{index}");
        }
        catch (System.Text.Json.JsonException) { return (null, null); }
    }

    public Task<IReadOnlyDictionary<(string Database, long ObjectId), string?>> ResolveObjectNamesAsync(DbConnection connection,
        IReadOnlyList<(string Database, long ObjectId)> ids, CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<(string Database, long ObjectId), string?>>(new Dictionary<(string, long), string?>());

    /// <summary>
    /// The statement summary's current window, per server: an entry is (instance, window start, schema, digest, plan digest),
    /// so a new window (every tidb_stmt_summary_refresh_interval) is a set of new entries, never a counter that went down.
    /// </summary>
    public async Task<PaneResult<TopQueryRead>> TopQueriesAsync(DbConnection connection, CancellationToken ct)
    {
        if (!probe.StatementSummary) return PaneResult<TopQueryRead>.Degraded(Reason(MonitorPane.TopQueries));
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT INSTANCE, CAST(SUMMARY_BEGIN_TIME AS CHAR), SCHEMA_NAME, DIGEST, PLAN_DIGEST, EXEC_COUNT, SUM_LATENCY / 1000000,
                   (AVG_TIDB_CPU_TIME + AVG_TIKV_CPU_TIME) * EXEC_COUNT / 1000000, AVG_TOTAL_KEYS * EXEC_COUNT, AVG_RESULT_ROWS * EXEC_COUNT
            FROM information_schema.CLUSTER_STATEMENTS_SUMMARY WHERE DIGEST IS NOT NULL AND DIGEST <> ''
            """;
        try
        {
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            var list = new List<TopQueryCounter>();
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                string? S(int i) => r.IsDBNull(i) ? null : Convert.ToString(r.GetValue(i), CultureInfo.InvariantCulture);
                double? D(int i) => r.IsDBNull(i) ? null : Convert.ToDouble(r.GetValue(i), CultureInfo.InvariantCulture);
                var schema = S(2) is { Length: > 0 } sc ? sc : null;
                var digest = S(3)!;
                var entry = string.Join('\u0001', S(0), S(1), schema, digest, S(4));
                var textKey = (schema ?? "") + "\u0001" + digest;
                var cpu = D(7);
                list.Add(new TopQueryCounter(TopQueryKey.Of(entry), digest, schema, textKey, Convert.ToInt64(r.GetValue(5), CultureInfo.InvariantCulture), cpu is > 0 ? cpu : null,
                    D(6) ?? 0, D(8) is { } keys ? (long)Math.Round(keys) : null, null, D(9) is { } rows ? (long)Math.Round(rows) : null));
            }
            return PaneResult<TopQueryRead>.Ok(new TopQueryRead(list.ToArray(), true, null), "Logical reads are keys TiKV scanned; CPU shows only where TiDB's Top SQL records it.");
        }
        catch (MySqlException ex) { return PaneResult<TopQueryRead>.Error(ex.Message); }
    }

    public async Task<IReadOnlyDictionary<string, TopQueryText>> TopQueryTextsAsync(DbConnection connection, IReadOnlyList<string> textKeys, CancellationToken ct)
    {
        var result = new Dictionary<string, TopQueryText>();
        foreach (var key in textKeys)
        {
            var cut = key.IndexOf('\u0001');
            if (cut < 0) continue;
            await using var cmd = connection.CreateCommand();
            // A real execution's text where the server kept one, else the normalized digest text.
            cmd.CommandText = "SELECT COALESCE(NULLIF(QUERY_SAMPLE_TEXT, ''), DIGEST_TEXT), SCHEMA_NAME FROM information_schema.CLUSTER_STATEMENTS_SUMMARY WHERE (SCHEMA_NAME <=> @s OR (@s IS NULL AND SCHEMA_NAME = '')) AND DIGEST = @d LIMIT 1";
            cmd.Parameters.Add(new MySqlParameter("@s", cut == 0 ? DBNull.Value : key[..cut]));
            cmd.Parameters.Add(new MySqlParameter("@d", key[(cut + 1)..]));
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await r.ReadAsync(ct).ConfigureAwait(false)) result[key] = new TopQueryText(r.IsDBNull(0) ? null : r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1));
        }
        return result;
    }

    /// <summary>
    /// CLUSTER_DEADLOCKS: one row per transaction of a deadlock, with the key it tried to lock, the statement it ran and the
    /// transaction holding that key. One event per (server, DEADLOCK_ID); retryable ones (resolved inside a statement, never
    /// reported to the client) are left out. TiDB records neither the transaction it rolled back nor session ids.
    /// </summary>
    public async Task<PaneResult<DeadlockEvent[]>> DeadlocksAsync(DbConnection connection, long fromMs, long toMs, int max, CancellationToken ct, bool recentOnly = false)
    {
        if (!probe.Process) return PaneResult<DeadlockEvent[]>.Degraded(Reason(MonitorPane.Deadlocks));
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT INSTANCE, DEADLOCK_ID, UNIX_TIMESTAMP(OCCUR_TIME) * 1000, CAST(TRY_LOCK_TRX_ID AS CHAR), CAST(TRX_HOLDING_LOCK AS CHAR),
                   CURRENT_SQL_DIGEST_TEXT, KEY_INFO, `KEY`
            FROM information_schema.CLUSTER_DEADLOCKS
            WHERE RETRYABLE = 0 AND UNIX_TIMESTAMP(OCCUR_TIME) * 1000 BETWEEN @from AND @to
            ORDER BY OCCUR_TIME DESC, INSTANCE, DEADLOCK_ID
            """;
        cmd.Parameters.Add(new MySqlParameter("@from", fromMs));
        cmd.Parameters.Add(new MySqlParameter("@to", toMs));
        var rows = new List<(string Instance, long Id, long At, string Waiter, string? Holder, string? Text, string? KeyInfo, string? Key)>();
        try
        {
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                string? S(int i) => r.IsDBNull(i) ? null : Convert.ToString(r.GetValue(i), CultureInfo.InvariantCulture);
                rows.Add((S(0) ?? "", Convert.ToInt64(r.GetValue(1), CultureInfo.InvariantCulture), (long)Convert.ToDecimal(r.GetValue(2), CultureInfo.InvariantCulture),
                    S(3) ?? "", S(4), S(5), S(6), S(7)));
            }
        }
        catch (MySqlException ex) { return PaneResult<DeadlockEvent[]>.Error(ex.Message); }
        var events = rows.GroupBy(x => (x.Instance, x.Id)).Select(g => Event(g.Key.Instance, g.Key.Id, g.ToList())).ToList();
        var kept = events.Take(Math.Max(1, max)).ToArray();
        return events.Count > kept.Length ? PaneResult<DeadlockEvent[]>.Truncated(kept, events.Count, Reason(MonitorPane.Deadlocks)) : PaneResult<DeadlockEvent[]>.Ok(kept, Reason(MonitorPane.Deadlocks));
    }

    internal static DeadlockEvent Event(string instance, long deadlockId, IReadOnlyList<(string Instance, long Id, long At, string Waiter, string? Holder, string? Text, string? KeyInfo, string? Key)> rows)
    {
        // The id the monitor dedupes and exports by: 32 hex characters over the server, its deadlock number and the time.
        var at = rows[0].At;
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{instance}\u0001{deadlockId}\u0001{at}")));
        var processes = new Dictionary<string, DeadlockProcess>(StringComparer.Ordinal);
        var resources = new List<DeadlockResource>();
        string? database = null;
        for (var i = 0; i < rows.Count; i++)
        {
            var x = rows[i];
            var (db, obj) = KeyObject(x.KeyInfo);
            database ??= db;
            var what = obj != null ? $"{(db != null ? db + "." : "")}{obj} row {Handle(x.KeyInfo) ?? "?"}" : x.Key;
            processes[x.Waiter] = new DeadlockProcess
            {
                Id = x.Waiter, Database = db, LockMode = "pessimistic", WaitResource = what,
                Text = x.Text is { Length: > 4096 } t ? t[..4096] : x.Text,
            };
            var owners = new List<DeadlockResourceOwner> { new() { ProcessId = x.Waiter, Mode = "pessimistic", Role = "waiter" } };
            if (x.Holder is { Length: > 0 } holder) owners.Insert(0, new() { ProcessId = holder, Mode = "pessimistic", Role = "owner" });
            resources.Add(new DeadlockResource
            {
                Id = string.Create(CultureInfo.InvariantCulture, $"key{i}"), Kind = "keylock", Database = db, Object = obj, Owners = [.. owners],
            });
        }
        // A holder that is not itself listed as waiting (a cut-off record) still appears as a process.
        foreach (var holder in rows.Select(x => x.Holder).OfType<string>().Where(h => h.Length > 0 && !processes.ContainsKey(h)))
            processes[holder] = new DeadlockProcess { Id = holder };
        return new DeadlockEvent
        {
            Id = Convert.ToHexString(hash, 0, 16).ToLowerInvariant(), At = at, Victims = [], Processes = [.. processes.Values], Resources = [.. resources],
            Database = database, Source = "CLUSTER_DEADLOCKS",
        };
    }

    /// <summary>The row's handle in KEY_INFO ("handle_value", or the index values), for the resource's label.</summary>
    static string? Handle(string? keyInfo)
    {
        if (keyInfo is not { Length: > 1 } || keyInfo[0] != '{') return null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(keyInfo);
            if (doc.RootElement.TryGetProperty("handle_value", out var h) && h.ValueKind == System.Text.Json.JsonValueKind.String) return h.GetString();
            if (doc.RootElement.TryGetProperty("index_values", out var v) && v.ValueKind == System.Text.Json.JsonValueKind.Array)
                return string.Join(", ", v.EnumerateArray().Select(e => e.ToString()));
            return null;
        }
        catch (System.Text.Json.JsonException) { return null; }
    }

    public Task<string?> DeadlockXmlAsync(DbConnection connection, string eventId, long fromMs, long toMs, CancellationToken ct) => Task.FromResult<string?>(null);

    /// <summary>
    /// The KILL is prepared on the server from the CLUSTER_PROCESSLIST row that still matches the identity (and, for a cancel,
    /// the running statement's digest): nothing from the request is spliced into it, and a session that ended or moved on
    /// gets "DO 0". <c>KILL TIDB</c> reaches the session on whichever server it is (global kill).
    /// </summary>
    internal static string GuardedKill(string kind, bool statement) => $"""
        SET @q_kill = (SELECT CONCAT('KILL TIDB {kind} ', p.ID) FROM information_schema.CLUSTER_PROCESSLIST p
          WHERE p.ID = @id AND p.INSTANCE = @inst{(statement ? " AND p.COMMAND <> 'Sleep' AND p.DIGEST = @dg" : "")} LIMIT 1);
        SET @q_run = IFNULL(@q_kill, 'DO 0');
        PREPARE q_kill_stmt FROM @q_run;
        EXECUTE q_kill_stmt;
        DEALLOCATE PREPARE q_kill_stmt;
        SELECT @q_kill IS NOT NULL;
        """;

    static KillResult Refused(string why) => new() { Outcome = KillOutcome.Refused, Code = "unsupported", Message = why };

    public async Task<KillResult> CancelRequestAsync(DbConnection connection, SessionKey key, string? statementStart, CancellationToken ct)
    {
        if (statementStart == null || !new TiDbActivity().IsValidStatementStart(statementStart))
            return new KillResult { Outcome = KillOutcome.Refused, Code = "invalid", Message = "Cancelling needs the running statement shown in the dialog." };
        return await KillAsync(connection, key, statementStart, "QUERY", ct).ConfigureAwait(false);
    }

    public async Task<KillResult> TerminateSessionAsync(DbConnection connection, SessionKey key, CancellationToken ct)
    {
        if (!caps.CanTerminate) return Refused(caps.TerminateReason ?? "Terminating is not available here.");
        return await KillAsync(connection, key, null, "CONNECTION", ct).ConfigureAwait(false);
    }

    async Task<KillResult> KillAsync(DbConnection connection, SessionKey key, string? digest, string kind, CancellationToken ct)
    {
        if (key.Id <= 0 || !new TiDbActivity().IsValidInstance(key.Instance))
            return new KillResult { Outcome = KillOutcome.Refused, Code = "invalid", Message = "The session identity is not valid." };
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = GuardedKill(kind, digest != null);
        cmd.Parameters.Add(new MySqlParameter("@id", key.Id));
        cmd.Parameters.Add(new MySqlParameter("@inst", key.Instance));
        if (digest != null) cmd.Parameters.Add(new MySqlParameter("@dg", digest));
        try
        {
            if (Convert.ToInt64(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture) == 1)
                return kind == "QUERY"
                    ? new KillResult { Outcome = KillOutcome.Done, Message = $"Cancel sent to connection {key.Id} on {key.Instance}; its session stays connected." }
                    : new KillResult { Outcome = KillOutcome.Done, Message = $"Connection {key.Id} on {key.Instance} was terminated; TiDB rolls back its open transaction. Sessions waiting on its row locks may wait up to about 20 s more, until TiDB expires them." };
        }
        // 1095: not the owner of the session (SUPER / CONNECTION_ADMIN needed); 1227: the KILL itself was denied.
        catch (MySqlException ex) when (ex.Number is 1095 or 1227)
        {
            return new KillResult { Outcome = KillOutcome.Refused, Code = "denied", Message = "This account may only cancel or terminate its own sessions (others need SUPER or CONNECTION_ADMIN)." };
        }
        return await WhyNotAsync(connection, key, ct).ConfigureAwait(false);
    }

    async Task<KillResult> WhyNotAsync(DbConnection connection, SessionKey key, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT p.COMMAND FROM information_schema.CLUSTER_PROCESSLIST p WHERE p.ID = @id AND p.INSTANCE = @inst";
        cmd.Parameters.Add(new MySqlParameter("@id", key.Id));
        cmd.Parameters.Add(new MySqlParameter("@inst", key.Instance));
        var command = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        if (command is null or DBNull)
            return new KillResult { Outcome = KillOutcome.Gone, Code = "gone", Message = "The session ended or its connection id now belongs to another server's session; nothing was sent." };
        return Convert.ToString(command, CultureInfo.InvariantCulture) != "Sleep"
            ? new KillResult { Outcome = KillOutcome.StatementFinished, Code = "statementFinished", Message = "That statement finished; the session is running another one. Nothing was sent." }
            : new KillResult { Outcome = KillOutcome.NoRunningQuery, Code = "noRunningQuery", Message = "The session is not running a statement; nothing was sent." };
    }

    public Task<RollbackStatus?> RollbackStatusAsync(DbConnection connection, SessionKey key, CancellationToken ct) => Task.FromResult<RollbackStatus?>(null);

    /// <summary>One session's statement (whole, or its first 4,096 characters) and open transaction.</summary>
    static string SessionDetailSql(bool wholeText) => $"""
        SELECT {(wholeText ? "p.INFO" : "LEFT(p.INFO, 4096)")}, TIMESTAMPDIFF(MICROSECOND, x.START_TIME, NOW(6)) DIV 1000, x.MEM_BUFFER_KEYS, x.SESSION_ID IS NOT NULL
        FROM information_schema.CLUSTER_PROCESSLIST p
        LEFT JOIN information_schema.CLUSTER_TIDB_TRX x ON x.INSTANCE = p.INSTANCE AND x.SESSION_ID = p.ID
        WHERE p.ID = @id AND p.INSTANCE = @inst
        """;

    /// <summary>
    /// What a kill would undo: the session's open transaction. TiDB keeps uncommitted writes in the session's memory buffer
    /// (MEM_BUFFER_KEYS: rows and index entries), so a rollback discards them at once; nothing is undone on the storage.
    /// </summary>
    public async Task<KillPreview> KillPreviewAsync(DbConnection connection, SessionKey key, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = SessionDetailSql(false);
        cmd.Parameters.Add(new MySqlParameter("@id", key.Id));
        cmd.Parameters.Add(new MySqlParameter("@inst", key.Instance));
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await r.ReadAsync(ct).ConfigureAwait(false)) return new KillPreview { Key = key, SessionEnded = true, Risk = RollbackRisk.None };
        var text = r.IsDBNull(0) ? null : r.GetString(0);
        long? txMs = r.IsDBNull(1) ? null : Convert.ToInt64(r.GetValue(1), CultureInfo.InvariantCulture);
        long? keys = r.IsDBNull(2) ? null : Convert.ToInt64(r.GetValue(2), CultureInfo.InvariantCulture);
        var inTx = Convert.ToInt64(r.GetValue(3), CultureInfo.InvariantCulture) == 1;
        var risk = !inTx ? RollbackRisk.None : keys is null ? RollbackRisk.Unknown : keys > 10_000 ? RollbackRisk.High : RollbackRisk.Low;
        return new KillPreview
        {
            Key = key, Risk = risk, TxElapsedMs = txMs, TxCount = inTx ? 1 : 0, HasWrites = inTx ? keys > 0 : false, Text = text,
            Reason = !inTx ? "No open transaction." : $"An open transaction holding {keys:N0} uncommitted key(s) (rows and index entries); terminating discards them.",
        };
    }

    public async Task<RequestDetail> RequestDetailAsync(DbConnection connection, SessionKey key, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = SessionDetailSql(true);
        cmd.Parameters.Add(new MySqlParameter("@id", key.Id));
        cmd.Parameters.Add(new MySqlParameter("@inst", key.Instance));
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await r.ReadAsync(ct).ConfigureAwait(false)) return new RequestDetail { Key = key, TextNote = "The session ended." };
        var text = r.IsDBNull(0) ? null : r.GetString(0);
        var inTx = Convert.ToInt64(r.GetValue(3), CultureInfo.InvariantCulture) == 1;
        return new RequestDetail
        {
            Key = key, Text = text, TextNote = text == null ? "The session is not running a statement." : null,
            TxElapsedMs = r.IsDBNull(1) ? null : Convert.ToInt64(r.GetValue(1), CultureInfo.InvariantCulture), OpenTx = inTx ? 1 : 0,
            // The session's own isolation level is not in CLUSTER_PROCESSLIST: none is said rather than the monitor's.
            IsolationLevel = null, PlanReason = caps.LivePlanReason,
        };
    }
}
