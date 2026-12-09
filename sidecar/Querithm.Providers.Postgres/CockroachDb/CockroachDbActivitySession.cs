using System.Data.Common;
using System.Globalization;
using Npgsql;
using Querithm.Contract;
using Querithm.Contract.Providers;

namespace Querithm.Providers.Postgres.CockroachDb;

/// <summary>
/// Per-monitor-connection state for CockroachDB: the probe and the reads it allows. Every read is Querithm's own and
/// read-only, so a 40001 retry error runs it again (<see cref="CockroachDbErrors.ReadAsync{T}"/>); a kill is never run again.
/// </summary>
sealed class CockroachDbActivitySession(CockroachDbActivity.Probe probe, MonitorCapabilities caps, SessionKey self) : IActivitySession
{
    public MonitorCapabilities Capabilities => caps;
    public string? StartRefusal => CockroachDbActivity.StartRefusal(probe);
    public SessionKey Self => self;
    public bool WaitsFromSessions => false;

    /// <summary>Sessions read per tick at most (running ones first); the pane shows the monitor's cap of them.</summary>
    internal const int SessionReadCap = 5_000;

    /// <summary>
    /// A node the gateway cannot reach adds one row with no session_id (its node_id set) to the fan-out view: that row is read
    /// to name the node, never as a session, and the total counts sessions only.
    /// </summary>
    internal static readonly string SessionsSql = $"""
        SELECT session_id, node_id, user_name, client_address, application_name, status, kv_txn IS NOT NULL, count(session_id) OVER ()
        FROM crdb_internal.cluster_sessions WHERE session_end IS NULL
        ORDER BY session_id IS NULL DESC, status = 'ACTIVE' DESC, session_start LIMIT {SessionReadCap}
        """;

    internal static readonly string QueriesSql = $"""
        SELECT session_id, query_id, left(query, {CockroachDbActivity.TextPreviewChars}), length(query), phase, database, (extract(epoch FROM clock_timestamp() - start) * 1000)::INT8
        FROM crdb_internal.cluster_queries WHERE session_id IS NOT NULL AND query_id IS NOT NULL ORDER BY start LIMIT 10000
        """;

    /// <summary>cluster_transactions.start is a UTC timestamp without time zone.</summary>
    internal const string TxnsSql = """
        SELECT session_id, id::STRING, (extract(epoch FROM (clock_timestamp() AT TIME ZONE 'UTC') - start) * 1000)::INT8
        FROM crdb_internal.cluster_transactions WHERE session_id IS NOT NULL LIMIT 10000
        """;

    internal const string ContendedLocksSql = """
        SELECT encode(lock_key, 'hex'), txn_id::STRING, granted, (extract(epoch FROM duration) * 1000)::INT8, database_name, schema_name, table_name, index_name, lock_strength
        FROM crdb_internal.cluster_locks WHERE contended AND txn_id IS NOT NULL AND lock_key IS NOT NULL LIMIT 10000
        """;

    PaneResult<T> Degraded<T>(MonitorPane pane) => PaneResult<T>.Degraded(caps.Panes.FirstOrDefault(p => p.Pane == pane)?.Reason ?? "Not available for CockroachDB.");

    public async Task<TickResult> TickAsync(DbConnection connection, TickRequest request, CancellationToken ct)
    {
        PaneResult<ActivityRow[]>? sessions = null;
        Dictionary<string, string?>? texts = null;
        if (request.Sessions)
        {
            try { (sessions, texts) = await SessionsAsync(connection, request, ct).ConfigureAwait(false); }
            catch (PostgresException ex) when (connection.State == System.Data.ConnectionState.Open) { sessions = PaneResult<ActivityRow[]>.Error(Describe(ex)); }
        }
        return new TickResult(sessions, texts,
            request.Waits ? Degraded<WaitCounter[]>(MonitorPane.Waits) : null,
            request.Metrics ? Degraded<MetricCounter[]>(MonitorPane.Metrics) : null,
            request.Io ? Degraded<IoCounter[]>(MonitorPane.Io) : null,
            null);
    }

    static string Describe(PostgresException ex) => ex.SqlState switch
    {
        "57014" => "The read was cancelled by statement_timeout (the cluster is busy).",
        "42501" => $"Permission denied ({ex.MessageText}).",
        _ => ex.MessageText,
    };

    static long? L(DbDataReader r, int i) => r.IsDBNull(i) ? null : Convert.ToInt64(r.GetValue(i), CultureInfo.InvariantCulture);
    static string? S(DbDataReader r, int i) => r.IsDBNull(i) ? null : Convert.ToString(r.GetValue(i), CultureInfo.InvariantCulture);
    static double? D(DbDataReader r, int i) => r.IsDBNull(i) ? null : Convert.ToDouble(r.GetValue(i), CultureInfo.InvariantCulture);

    static async Task<List<T>> ReadAllAsync<T>(DbConnection connection, string sql, Func<DbDataReader, T> row, CancellationToken ct, Action<DbCommand>? bind = null) =>
        await CockroachDbErrors.ReadAsync(async t =>
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = sql;
            bind?.Invoke(cmd);
            await using var r = await cmd.ExecuteReaderAsync(t).ConfigureAwait(false);
            var list = new List<T>();
            while (await r.ReadAsync(t).ConfigureAwait(false)) list.Add(row(r));
            return list;
        }, ct).ConfigureAwait(false);

    static void Add(DbCommand cmd, object value)
    {
        var p = cmd.CreateParameter();
        p.Value = value; // unnamed: Npgsql binds it positionally ($1, $2, …) and leaves the text as it is
        cmd.Parameters.Add(p);
    }

    async Task<(PaneResult<ActivityRow[]>, Dictionary<string, string?>)> SessionsAsync(DbConnection connection, TickRequest request, CancellationToken ct)
    {
        // Each row as read (a 40001 retry reads a fresh list): a session, or an unreachable node's error row (no session_id).
        var read = await ReadAllAsync(connection, SessionsSql, r => (
            Session: r.IsDBNull(0) ? null : new CockroachDbActivity.SessionRaw(r.GetString(0), L(r, 1), S(r, 2), S(r, 3), S(r, 4), S(r, 5), !r.IsDBNull(6) && r.GetBoolean(6)),
            Node: L(r, 1), Total: (int)(L(r, 7) ?? 0)), ct).ConfigureAwait(false);
        var sessions = read.Where(x => x.Session != null).Select(x => x.Session!).ToList();
        var unreachable = new SortedSet<long>(read.Where(x => x.Session == null && x.Node != null).Select(x => x.Node!.Value));
        var serverTotal = read.Count > 0 ? read[^1].Total : 0;
        var queries = await ReadAllAsync(connection, QueriesSql,
            r => new CockroachDbActivity.QueryRaw(r.GetString(0), r.GetString(1), S(r, 2), L(r, 3), S(r, 4), S(r, 5), L(r, 6)), ct).ConfigureAwait(false);
        List<CockroachDbActivity.TxnRaw>? txns = null;
        List<CockroachDbActivity.LockRaw>? locks = null;
        if (probe.ViewActivity)
        {
            txns = await ReadAllAsync(connection, TxnsSql, r => new CockroachDbActivity.TxnRaw(r.GetString(0), r.GetString(1), L(r, 2)), ct).ConfigureAwait(false);
            if (probe.Locks)
                locks = await ReadAllAsync(connection, ContendedLocksSql, r => new CockroachDbActivity.LockRaw(r.GetString(0), r.GetString(1), r.GetBoolean(2), L(r, 3),
                    S(r, 4), S(r, 5), S(r, 6), S(r, 7), S(r, 8)), ct).ConfigureAwait(false);
        }
        var (rows, texts, total) = CockroachDbActivity.BuildSessions(sessions, queries, txns, locks, Math.Max(1, request.MaxSessions), request.DatabaseFilter,
            serverTotal > sessions.Count ? serverTotal : 0);
        // A node that did not answer: its sessions are missing, said so, and the list is never taken for every session.
        var pane = unreachable.Count > 0 ? PaneResult<ActivityRow[]>.Truncated(rows, total, UnreachableNote(unreachable))
            : total > rows.Length ? PaneResult<ActivityRow[]>.Truncated(rows, total) : PaneResult<ActivityRow[]>.Ok(rows);
        return (pane, texts);
    }

    internal static string UnreachableNote(IReadOnlyCollection<long> nodes) =>
        $"CockroachDB node{(nodes.Count == 1 ? "" : "s")} {string.Join(", ", nodes)} did not answer: {(nodes.Count == 1 ? "its" : "their")} sessions are not shown.";

    // ---- locks ----

    internal const string LocksSql = """
        SELECT t.session_id, l.database_name, l.schema_name, l.table_name, l.index_name, l.lock_strength, l.durability, l.granted, count(*), count(*) OVER ()
        FROM crdb_internal.cluster_locks l JOIN crdb_internal.cluster_transactions t ON t.id = l.txn_id
        WHERE t.session_id IS NOT NULL
        GROUP BY t.session_id, l.database_name, l.schema_name, l.table_name, l.index_name, l.lock_strength, l.durability, l.granted
        ORDER BY l.granted, t.session_id LIMIT $1
        """;

    public async Task<PaneResult<LockRow[]>> LocksAsync(DbConnection connection, int max, CancellationToken ct)
    {
        if (caps.Panes.FirstOrDefault(p => p.Pane == MonitorPane.Locks)?.Available != true) return Degraded<LockRow[]>(MonitorPane.Locks);
        var total = 0;
        try
        {
            var rows = await ReadAllAsync(connection, LocksSql, r =>
            {
                total = (int)(L(r, 9) ?? 0);
                var sid = r.GetString(0);
                var durability = S(r, 6);
                return new LockRow
                {
                    Key = CockroachDbActivity.KeyOf(sid),
                    ResourceType = durability is { Length: > 0 } d ? $"key ({d.ToLowerInvariant()})" : "key",
                    Database = S(r, 1) is { Length: > 0 } db ? db : null,
                    Object = CockroachDbActivity.ObjectOf(null, S(r, 2), S(r, 3), S(r, 4)),
                    Mode = S(r, 5) ?? "?",
                    Status = r.GetBoolean(7) ? "granted" : "waiting",
                    Count = L(r, 8) ?? 0,
                };
            }, ct, cmd => Add(cmd, Math.Max(1, max))).ConfigureAwait(false);
            var valid = rows.Where(x => CockroachDbActivity.IsSessionId(x.Key.Instance)).ToArray();
            return total > valid.Length ? PaneResult<LockRow[]>.Truncated(valid, total) : PaneResult<LockRow[]>.Ok(valid);
        }
        catch (PostgresException ex) when (connection.State == System.Data.ConnectionState.Open) { return PaneResult<LockRow[]>.Error(Describe(ex)); }
    }

    public Task<IReadOnlyDictionary<(string Database, long ObjectId), string?>> ResolveObjectNamesAsync(DbConnection connection,
        IReadOnlyList<(string Database, long ObjectId)> ids, CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<(string Database, long ObjectId), string?>>(new Dictionary<(string, long), string?>());

    // ---- top queries: statement statistics of the last two hours ----

    /// <summary>
    /// One row per (hour, statement fingerprint, transaction fingerprint, plan, application): totals as of now for the
    /// current hour, final ones for the hour before. Only the scalar fields are read (the JSON is about 2 KB a row).
    /// </summary>
    internal const string TopQueriesSql = """
        SELECT encode(fingerprint_id, 'hex'), encode(transaction_fingerprint_id, 'hex'), encode(plan_hash, 'hex'), app_name, aggregated_ts::STRING,
               metadata->>'db', (statistics->'statistics'->>'cnt')::INT8, (statistics->'statistics'->'svcLat'->>'mean')::FLOAT8,
               (statistics->'statistics'->'numRows'->>'mean')::FLOAT8, (statistics->'statistics'->'rowsRead'->>'mean')::FLOAT8
        FROM crdb_internal.statement_statistics
        WHERE aggregated_ts > $1 AND app_name NOT LIKE '$ internal%' AND app_name NOT LIKE '$$ %'
        LIMIT 200001
        """;

    internal const string TopQueryTextsSql = """
        SELECT DISTINCT ON (fp) fp, query, db FROM (
          SELECT encode(fingerprint_id, 'hex') AS fp, metadata->>'query' AS query, metadata->>'db' AS db, aggregated_ts
          FROM crdb_internal.statement_statistics WHERE aggregated_ts > $2
        ) s WHERE fp = ANY($1) ORDER BY fp, aggregated_ts DESC
        """;

    /// <summary>One statement-statistics row as a top-queries counter: totals are mean × count, as CockroachDB keeps them.</summary>
    public static TopQueryCounter Counter(string fingerprint, string txnFingerprint, string plan, string? app, string bucket, string? db, long count,
        double? meanLatencySeconds, double? meanRows, double? meanRowsRead)
    {
        var entry = string.Join('\u0001', bucket, fingerprint, txnFingerprint, plan, app ?? "");
        return new TopQueryCounter(TopQueryKey.Of(entry), fingerprint, string.IsNullOrEmpty(db) ? null : db, fingerprint, count, null,
            (meanLatencySeconds ?? 0) * 1000 * count, meanRowsRead is { } rr ? (long)Math.Round(rr * count) : null, null,
            meanRows is { } rows ? (long)Math.Round(rows * count) : null);
    }

    public async Task<PaneResult<TopQueryRead>> TopQueriesAsync(DbConnection connection, CancellationToken ct)
    {
        if (!probe.StatementStats) return Degraded<TopQueryRead>(MonitorPane.TopQueries);
        try
        {
            // The window's start as a bound timestamp, not now() - INTERVAL: a constant the view's aggregated_ts filter can use.
            var start = await WindowStartAsync(connection, ct).ConfigureAwait(false);
            var list = await ReadAllAsync(connection, TopQueriesSql, r => Counter(r.GetString(0), r.GetString(1), r.GetString(2), S(r, 3), r.GetString(4), S(r, 5),
                L(r, 6) ?? 0, D(r, 7), D(r, 8), D(r, 9)), ct, cmd => Add(cmd, start)).ConfigureAwait(false);
            // A full read every time: an hour that left the two-hour window is dropped (its counters no longer change).
            return PaneResult<TopQueryRead>.Ok(new TopQueryRead([.. list], true, null), CockroachDbActivity.TopQueriesNote);
        }
        // A busy cluster's statement statistics can take longer than the monitor's 5 s statement_timeout: the pane says so
        // and tries again on the next read, never a raw error (lead review of D6).
        catch (PostgresException ex) when (ex.SqlState == "57014" && connection.State == System.Data.ConnectionState.Open) { return PaneResult<TopQueryRead>.Degraded(TopQueriesTimeoutReason); }
        catch (PostgresException ex) when (connection.State == System.Data.ConnectionState.Open) { return PaneResult<TopQueryRead>.Error(Describe(ex)); }
    }

    internal const string TopQueriesTimeoutReason =
        "CockroachDB's statement statistics took longer than 5 s to read (the cluster is busy or keeps many statements): top queries are not shown this time; the next read tries again.";

    internal const string WindowStartSql = "SELECT now() - INTERVAL '2 hours'";

    /// <summary>The two-hour window's start by the server's clock (the client's may be skewed), read first and then bound.</summary>
    static async Task<DateTime> WindowStartAsync(DbConnection connection, CancellationToken ct) =>
        (await ReadAllAsync(connection, WindowStartSql, r => r.GetFieldValue<DateTime>(0), ct).ConfigureAwait(false)).Single();

    public async Task<IReadOnlyDictionary<string, TopQueryText>> TopQueryTextsAsync(DbConnection connection, IReadOnlyList<string> textKeys, CancellationToken ct)
    {
        var keys = textKeys.Where(k => k.Length == 16 && k.All(char.IsAsciiHexDigitLower)).Distinct().ToArray();
        var result = new Dictionary<string, TopQueryText>(StringComparer.Ordinal);
        if (keys.Length == 0) return result;
        var start = await WindowStartAsync(connection, ct).ConfigureAwait(false);
        var rows = await ReadAllAsync(connection, TopQueryTextsSql, r => (Key: r.GetString(0), Text: S(r, 1), Db: S(r, 2)), ct, cmd => { Add(cmd, keys); Add(cmd, start); }).ConfigureAwait(false);
        foreach (var (key, text, db) in rows) result[key] = new TopQueryText(text, string.IsNullOrEmpty(db) ? null : db);
        return result;
    }

    public Task<PaneResult<DeadlockEvent[]>> DeadlocksAsync(DbConnection connection, long fromMs, long toMs, int max, CancellationToken ct, bool recentOnly = false) =>
        Task.FromResult(Degraded<DeadlockEvent[]>(MonitorPane.Deadlocks));

    public Task<string?> DeadlockXmlAsync(DbConnection connection, string eventId, long fromMs, long toMs, CancellationToken ct) => Task.FromResult<string?>(null);

    // ---- cancel / terminate: the identity re-checked on the server in the statement that cancels ----

    /// <summary>
    /// The query to cancel: still the one the dialog showed, of the session it showed; never the connection that runs this,
    /// nor an internal session. $1 = query id, $2 = session id.
    /// </summary>
    const string CancelTarget = """
        FROM crdb_internal.cluster_queries
        WHERE query_id = $1 AND session_id = $2 AND session_id <> current_setting('session_id') AND user_name <> 'node' AND client_address NOT IN ('', '<admin>')
        """;

    /// <summary>The session to end: still live; never the connection that runs this, nor an internal session. $1 = session id.</summary>
    const string TerminateTarget = """
        FROM crdb_internal.cluster_sessions
        WHERE session_id = $1 AND session_end IS NULL AND session_id <> current_setting('session_id') AND user_name <> 'node' AND client_address NOT IN ('', '<admin>')
        """;

    /// <summary>
    /// Whether the target exists right now. CockroachDB reports how many it cancelled only in the command tag
    /// ("CANCEL QUERIES 1"), which Npgsql does not count (measured: 0 either way), so the outcome comes from this read; the
    /// cancel after it re-checks the same conditions on the server, so a target that ended in between is not touched.
    /// </summary>
    internal const string CancelCheckSql = "SELECT count(*) " + CancelTarget;
    internal const string CancelSql = "CANCEL QUERIES IF EXISTS SELECT query_id " + CancelTarget;
    internal const string TerminateCheckSql = "SELECT count(*) " + TerminateTarget;
    internal const string TerminateSql = "CANCEL SESSIONS IF EXISTS SELECT session_id " + TerminateTarget;

    static KillResult Invalid() => new() { Outcome = KillOutcome.Refused, Code = "invalid", Message = "The session identity is not valid." };

    /// <summary>The check (a read, retried on 40001), then the cancel itself (never retried). False: nothing matched, nothing was sent.</summary>
    static async Task<bool> CancelIfPresentAsync(DbConnection connection, string checkSql, string cancelSql, string[] args, CancellationToken ct)
    {
        var present = await ReadAllAsync(connection, checkSql, r => L(r, 0) ?? 0, ct, cmd => { foreach (var a in args) Add(cmd, a); }).ConfigureAwait(false);
        if (present.FirstOrDefault() == 0) return false;
        await using var cancel = connection.CreateCommand();
        cancel.CommandText = cancelSql;
        foreach (var a in args) Add(cancel, a);
        await cancel.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return true;
    }

    public async Task<KillResult> CancelRequestAsync(DbConnection connection, SessionKey key, string? statementStart, CancellationToken ct)
    {
        if (statementStart == null || !CockroachDbActivity.IsSessionId(statementStart))
            return new KillResult { Outcome = KillOutcome.Refused, Code = "invalid", Message = "Cancelling needs the running query shown in the dialog." };
        if (!CockroachDbActivity.IsConsistent(key)) return Invalid();
        try
        {
            if (await CancelIfPresentAsync(connection, CancelCheckSql, CancelSql, [statementStart, key.Instance], ct).ConfigureAwait(false))
                return new KillResult { Outcome = KillOutcome.Done, Message = $"Cancel sent to session {key.Id}; it stays connected." };
        }
        catch (PostgresException ex) when (ex.SqlState == "42501") { return Denied(ex); }
        return await WhyNotAsync(connection, key, ct).ConfigureAwait(false);
    }

    public async Task<KillResult> TerminateSessionAsync(DbConnection connection, SessionKey key, CancellationToken ct)
    {
        if (!CockroachDbActivity.IsConsistent(key)) return Invalid();
        try
        {
            return await CancelIfPresentAsync(connection, TerminateCheckSql, TerminateSql, [key.Instance], ct).ConfigureAwait(false)
                ? new KillResult { Outcome = KillOutcome.Done, Message = $"Session {key.Id} was ended; CockroachDB rolls back its open transaction." }
                : new KillResult { Outcome = KillOutcome.Gone, Code = "gone", Message = "The session ended; nothing was sent." };
        }
        catch (PostgresException ex) when (ex.SqlState == "42501") { return Denied(ex); }
    }

    KillResult Denied(PostgresException ex) => new()
    {
        Outcome = KillOutcome.Failed, Code = "permission",
        Message = $"CockroachDB refused: {ex.MessageText}. " + (caps.OtherLoginsReason ?? caps.TerminateReason ?? ""),
    };

    internal const string WhyNotSql = """
        SELECT (SELECT count(*) FROM crdb_internal.cluster_sessions WHERE session_id = $1 AND session_end IS NULL),
               (SELECT count(*) FROM crdb_internal.cluster_queries WHERE session_id = $1)
        """;

    async Task<KillResult> WhyNotAsync(DbConnection connection, SessionKey key, CancellationToken ct)
    {
        // Nothing was cancelled; say why (a read only).
        var rows = await ReadAllAsync(connection, WhyNotSql, r => (Live: L(r, 0) ?? 0, Running: L(r, 1) ?? 0), ct, cmd => Add(cmd, key.Instance)).ConfigureAwait(false);
        var (live, running) = rows.Count > 0 ? rows[0] : (0, 0);
        if (live == 0) return new KillResult { Outcome = KillOutcome.Gone, Code = "gone", Message = "The session ended; nothing was sent." };
        return running > 0
            ? new KillResult { Outcome = KillOutcome.StatementFinished, Code = "statementFinished", Message = "That query finished; the session is running another one. Nothing was sent." }
            : new KillResult { Outcome = KillOutcome.NoRunningQuery, Code = "noRunningQuery", Message = "The session is not running a query; nothing was sent." };
    }

    public Task<RollbackStatus?> RollbackStatusAsync(DbConnection connection, SessionKey key, CancellationToken ct) => Task.FromResult<RollbackStatus?>(null);

    internal const string SessionTxnSql = "SELECT kv_txn IS NOT NULL, isolation_level FROM crdb_internal.cluster_sessions WHERE session_id = $1 AND session_end IS NULL";

    internal const string TxnAgeSql = """
        SELECT (extract(epoch FROM (clock_timestamp() AT TIME ZONE 'UTC') - start) * 1000)::INT8
        FROM crdb_internal.cluster_transactions WHERE session_id = $1 ORDER BY start LIMIT 1
        """;

    async Task<(bool Live, bool InTx, string? Isolation, long? TxMs)> SessionTxnAsync(DbConnection connection, SessionKey key, CancellationToken ct)
    {
        var rows = await ReadAllAsync(connection, SessionTxnSql, r => (InTx: !r.IsDBNull(0) && r.GetBoolean(0), Isolation: S(r, 1)), ct, cmd => Add(cmd, key.Instance)).ConfigureAwait(false);
        if (rows.Count == 0) return (false, false, null, null);
        long? txMs = null;
        if (probe.ViewActivity)
        {
            var ages = await ReadAllAsync(connection, TxnAgeSql, r => L(r, 0), ct, cmd => Add(cmd, key.Instance)).ConfigureAwait(false);
            txMs = ages.FirstOrDefault();
        }
        return (true, rows[0].InTx || txMs != null, rows[0].Isolation, txMs);
    }

    /// <summary>What a terminate would undo: the session's open transaction (its age), read now on the server.</summary>
    public async Task<KillPreview> KillPreviewAsync(DbConnection connection, SessionKey key, CancellationToken ct)
    {
        if (!CockroachDbActivity.IsConsistent(key)) return new KillPreview { Key = key, SessionEnded = true, Reason = "The session identity is not valid." };
        var (live, inTx, _, txMs) = await SessionTxnAsync(connection, key, ct).ConfigureAwait(false);
        if (!live) return new KillPreview { Key = key, SessionEnded = true, Reason = "The session ended." };
        if (!inTx) return new KillPreview { Key = key, TxCount = 0, Reason = "No open transaction." };
        // Age unknown (no VIEWACTIVITY): the rollback cost cannot be judged, so it is confirmed as a possibly long one.
        return new KillPreview
        {
            Key = key, TxCount = 1, TxElapsedMs = txMs, HasWrites = null,
            Risk = txMs == null ? RollbackRisk.Unknown : RollbackRisk.None,
            Reason = txMs == null
                ? $"The session has an open transaction whose age cannot be read (it {CockroachDbActivity.NoViewActivity})"
                : "An open transaction; CockroachDB does not report how much it wrote. Terminating rolls back all of it.",
        };
    }

    public async Task<RequestDetail> RequestDetailAsync(DbConnection connection, SessionKey key, CancellationToken ct)
    {
        if (!CockroachDbActivity.IsConsistent(key)) return new RequestDetail { Key = key, TextNote = "The session identity is not valid.", PlanReason = CockroachDbActivity.LivePlanReason };
        var (live, inTx, isolation, txMs) = await SessionTxnAsync(connection, key, ct).ConfigureAwait(false);
        if (!live) return new RequestDetail { Key = key, TextNote = "The session ended.", PlanReason = CockroachDbActivity.LivePlanReason };
        const int maxText = 1 << 20;
        var q = await ReadAllAsync(connection, $"SELECT left(query, {maxText}), length(query) FROM crdb_internal.cluster_queries WHERE session_id = $1 ORDER BY start LIMIT 1",
            r => (Text: S(r, 0), Length: L(r, 1)), ct, cmd => Add(cmd, key.Instance)).ConfigureAwait(false);
        var text = q.Count > 0 ? q[0].Text : null;
        var truncated = q.Count > 0 && q[0].Length > maxText;
        return new RequestDetail
        {
            Key = key, Text = text, TextTruncated = truncated,
            TextNote = text == null ? "The session is not running a query." : truncated ? $"First {maxText:N0} characters." : null,
            PlanReason = CockroachDbActivity.LivePlanReason,
            TxElapsedMs = txMs, OpenTx = inTx ? 1 : 0, IsolationLevel = isolation,
        };
    }
}
