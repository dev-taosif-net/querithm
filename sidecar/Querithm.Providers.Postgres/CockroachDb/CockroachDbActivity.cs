using System.Buffers.Binary;
using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Npgsql;
using Querithm.Contract;
using Querithm.Contract.Providers;

namespace Querithm.Providers.Postgres.CockroachDb;

/// <summary>
/// The activity monitor for CockroachDB (Phase D6). It reads CockroachDB's own cluster-wide views, which an ordinary
/// session may read without <c>allow_unsafe_internals</c> (measured on v26.2): <c>crdb_internal.cluster_sessions</c>,
/// <c>cluster_queries</c>, <c>cluster_transactions</c>, <c>cluster_locks</c> and <c>statement_statistics</c>. PostgreSQL's
/// <c>pg_stat_activity</c> / <c>pg_locks</c> are empty there and are never read. A user without VIEWACTIVITY sees only its
/// own sessions, and the transaction and lock views refuse it (42501): those parts are left out with the reason.
/// <para>
/// Session identity: CockroachDB names a session by a 128-bit cluster-wide id (32 hex characters: the HLC time it started
/// and the node), unique and never reused. It is the key's <see cref="SessionKey.Instance"/>; <see cref="SessionKey.Id"/>,
/// the number the grid shows and the blocking graph keys on, is a 31-bit value derived from it (<see cref="IdOf"/>), stable
/// for the session's life. Two sessions can share an Id by chance (about 1 in 4,300 for 1,000 sessions at once); a kill
/// names the full session id, so it can never reach the other one.
/// </para>
/// <para>
/// Cancel and terminate are CockroachDB's <c>CANCEL QUERIES IF EXISTS</c> / <c>CANCEL SESSIONS IF EXISTS</c> over a
/// select that re-checks the identity on the server: the query id the dialog showed and its session (or the session id),
/// never the connection that runs the kill, never CockroachDB's internal sessions. Values are parameters.
/// Waits, metrics, I/O and deadlocks have no source CockroachDB opens to SQL sessions: those panes say why.
/// </para>
/// </summary>
public sealed class CockroachDbActivity : IActivityProvider
{
    /// <summary>The connection's own session id: a session variable every user may read, no crdb_internal view involved.</summary>
    internal const string IdentitySql = "SELECT current_setting('session_id')";

    public async Task<SessionKey> IdentityAsync(DbConnection connection, CancellationToken ct)
    {
        try
        {
            var id = await CockroachDbErrors.ReadAsync(async t =>
            {
                await using var cmd = connection.CreateCommand();
                cmd.CommandText = IdentitySql;
                return await cmd.ExecuteScalarAsync(t).ConfigureAwait(false) as string;
            }, ct).ConfigureAwait(false);
            if (id == null || !IsSessionId(id)) throw new IdentityUnavailableException("The server did not return this connection's session id in CockroachDB's format.");
            return KeyOf(id);
        }
        // 42704 unknown setting, 42883 unknown function, 42501 refused: a server that is not the CockroachDB this was built for. A lost connection is neither.
        catch (PostgresException ex) when (ex.SqlState is "42704" or "42501" or "42883")
        {
            throw new IdentityUnavailableException($"The server refused this connection's read of its own session id ({ex.SqlState}).", ex);
        }
    }

    /// <summary>
    /// Npgsql's process id: CockroachDB's per-connection cancel key (<c>pg_backend_pid</c> in cluster_sessions), new for every
    /// connection the driver makes. No I/O.
    /// </summary>
    public string ConnectionToken(DbConnection connection) =>
        connection is NpgsqlConnection n ? n.ProcessID.ToString(CultureInfo.InvariantCulture) : connection.GetHashCode().ToString(CultureInfo.InvariantCulture);

    /// <summary>The monitor never opens a transaction; each read is bounded on the server.</summary>
    public string MonitorSessionSetupSql => "SET statement_timeout = '5s'; SET lock_timeout = '2s'; SET application_name = 'Querithm Monitor';";

    public void PrepareMonitorConnection(DbConnection connection) { } // Npgsql always throws PostgresException

    // 28P01 password authentication failed, 28000 invalid authorization (unknown user). Not 57P01 (node draining).
    public bool CredentialsRejected(Exception ex) => ex is PostgresException { SqlState: "28P01" or "28000" };

    /// <summary>The only wait the monitor names: a statement waiting for another transaction's lock ("lock: Exclusive").</summary>
    public const string LockWaitPrefix = "lock: ";

    public string WaitCategory(string waitType) => waitType.StartsWith(LockWaitPrefix, StringComparison.Ordinal) ? "Lock" : "Other";

    public bool IsBenignWait(string waitType) => false;

    /// <summary>A CockroachDB session id: 32 lowercase hex characters.</summary>
    public bool IsValidInstance(string instance) => IsSessionId(instance);

    /// <summary>The running query's id (cluster_queries.query_id): 32 lowercase hex characters.</summary>
    public bool IsValidStatementStart(string statementStart) => IsSessionId(statementStart);

    public static bool IsSessionId(string? s) => s is { Length: 32 } && s.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    /// <summary>
    /// The 31-bit id shown for a session: the first four bytes of SHA-256 over its id, never 0. Stable for the session's
    /// life and the same on every node; not a server value (CockroachDB's <c>pg_backend_pid</c> repeats far more often: 20
    /// random bits per node).
    /// </summary>
    public static long IdOf(string sessionId)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.ASCII.GetBytes(sessionId), hash);
        var v = (long)(BinaryPrimitives.ReadUInt32BigEndian(hash) & 0x7FFF_FFFF);
        return v == 0 ? 1 : v;
    }

    public static SessionKey KeyOf(string sessionId) => new() { Id = IdOf(sessionId), Instance = sessionId };

    /// <summary>The key is what the monitor sent for this session: a CockroachDB session id and the Id derived from it.</summary>
    public static bool IsConsistent(SessionKey key) => IsSessionId(key.Instance) && key.Id == IdOf(key.Instance);

    /// <summary>
    /// CockroachDB's internal executor sessions (jobs, statistics): never a user's, never killable. Measured on v26.2: user
    /// <c>node</c>, client address <c>&lt;admin&gt;</c>, application "$ internal-…". The application name alone does not
    /// count: any client may set "$ internal-…" (measured), which must not make its session unkillable.
    /// </summary>
    public static bool IsInternal(string? user, string? client) => user == "node" || string.IsNullOrEmpty(client) || client == AdminClient;

    /// <summary>The client address CockroachDB shows for its internal sessions.</summary>
    public const string AdminClient = "<admin>";

    // ---- probe ----

    /// <summary>The crdb_internal columns the monitor reads, checked by the probe (never a version string).</summary>
    public static readonly string[] RequiredColumns =
    [
        "cluster_sessions.session_id", "cluster_sessions.node_id", "cluster_sessions.user_name", "cluster_sessions.client_address",
        "cluster_sessions.application_name", "cluster_sessions.status", "cluster_sessions.kv_txn", "cluster_sessions.session_end",
        "cluster_sessions.session_start", "cluster_sessions.isolation_level",
        "cluster_queries.session_id", "cluster_queries.query_id", "cluster_queries.query", "cluster_queries.phase", "cluster_queries.database",
        "cluster_queries.start", "cluster_queries.client_address", "cluster_queries.user_name",
        "cluster_transactions.id", "cluster_transactions.session_id", "cluster_transactions.start",
        "cluster_locks.lock_key", "cluster_locks.txn_id", "cluster_locks.granted", "cluster_locks.contended", "cluster_locks.duration",
        "cluster_locks.database_name", "cluster_locks.schema_name", "cluster_locks.table_name", "cluster_locks.index_name",
        "cluster_locks.lock_strength", "cluster_locks.durability",
        "statement_statistics.aggregated_ts", "statement_statistics.fingerprint_id", "statement_statistics.transaction_fingerprint_id",
        "statement_statistics.plan_hash", "statement_statistics.app_name", "statement_statistics.metadata", "statement_statistics.statistics",
    ];

    /// <summary>Raw probe values; <see cref="Capabilities"/> turns them into panes and reasons (pure, unit-tested).</summary>
    /// <param name="ViewActivity">cluster_transactions answered (VIEWACTIVITY, or admin): other users' sessions are visible.</param>
    /// <param name="Locks">cluster_locks answered.</param>
    /// <param name="StatementStats">statement_statistics answered.</param>
    /// <param name="CancelQuery">admin, or the CANCELQUERY system privilege granted to this user or one of its roles.</param>
    public sealed record Probe(string? Version, string? Login, bool Admin, bool CancelQuery, bool ViewActivity, bool Locks, bool StatementStats, string[] MissingColumns);

    internal const string ProbeSql = """
        SELECT version(), current_user, pg_has_role(current_user, 'admin', 'MEMBER'),
               EXISTS (SELECT 1 FROM [SHOW SYSTEM GRANTS] WHERE privilege_type = 'CANCELQUERY' AND pg_has_role(current_user, grantee, 'MEMBER'))
        """;

    internal const string ColumnsSql = """
        SELECT table_name || '.' || column_name FROM information_schema.columns
        WHERE table_schema = 'crdb_internal' AND table_name IN ('cluster_sessions', 'cluster_queries', 'cluster_transactions', 'cluster_locks', 'statement_statistics')
        """;

    public async Task<IActivitySession> ProbeAsync(DbConnection connection, CancellationToken ct)
    {
        var p = await CockroachDbErrors.ReadAsync(async t =>
        {
            string? version, login;
            bool admin, cancel;
            await using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = ProbeSql;
                await using var r = await cmd.ExecuteReaderAsync(t).ConfigureAwait(false);
                await r.ReadAsync(t).ConfigureAwait(false);
                version = r.IsDBNull(0) ? null : r.GetString(0);
                login = r.IsDBNull(1) ? null : r.GetString(1);
                admin = !r.IsDBNull(2) && r.GetBoolean(2);
                cancel = !r.IsDBNull(3) && r.GetBoolean(3);
            }
            var columns = new HashSet<string>(StringComparer.Ordinal);
            await using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = ColumnsSql;
                await using var r = await cmd.ExecuteReaderAsync(t).ConfigureAwait(false);
                while (await r.ReadAsync(t).ConfigureAwait(false)) columns.Add(r.GetString(0));
            }
            var missing = RequiredColumns.Where(c => !columns.Contains(c)).ToArray();
            var view = await CanReadAsync(connection, "SELECT 1 FROM crdb_internal.cluster_transactions LIMIT 1", t).ConfigureAwait(false);
            var locks = await CanReadAsync(connection, "SELECT 1 FROM crdb_internal.cluster_locks LIMIT 1", t).ConfigureAwait(false);
            var stats = await CanReadAsync(connection, "SELECT 1 FROM crdb_internal.statement_statistics LIMIT 1", t).ConfigureAwait(false);
            return new Probe(CockroachDbProvider.ParseVersion(version).Version, login, admin, admin || cancel, view, locks, stats, missing);
        }, ct).ConfigureAwait(false);
        var self = await IdentityAsync(connection, ct).ConfigureAwait(false);
        return new CockroachDbActivitySession(p, Capabilities(p), self);
    }

    /// <summary>True when the read works; false when the server refused it (42501) or lacks it (42P01 / 42703).</summary>
    static async Task<bool> CanReadAsync(DbConnection c, string sql, CancellationToken ct)
    {
        try
        {
            await using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false)) { }
            return true;
        }
        catch (PostgresException ex) when (ex.SqlState is "42501" or "42P01" or "42703") { return false; }
    }

    public const string NoViewActivity = "needs the VIEWACTIVITY system privilege (or the admin role)";

    public const string WaitsReason =
        "CockroachDB has no wait-event statistics. Statements waiting for another transaction's lock show as blocked sessions in the session list, and their locks in the Locks pane.";

    public const string MetricsReason =
        "The overview's counters are not read for CockroachDB: its node metrics (crdb_internal.node_metrics) are closed to SQL sessions from v26. The cluster's DB Console shows CPU, SQL rates and storage.";

    public const string IoReason = "CockroachDB does not report file I/O to SQL sessions; the cluster's DB Console shows storage I/O per node.";

    public const string DeadlocksReason =
        "CockroachDB finds deadlocks itself and aborts one of the transactions (it gets a retry error, 40001); it keeps no deadlock history to read.";

    public const string TopQueriesNote =
        "CockroachDB's statement statistics: totals per statement fingerprint and hour, for the last two hours, all nodes together; a run counts once it has finished. " +
        "CPU time is sampled by CockroachDB rather than kept for every run, so it is not shown; logical reads are rows read. CockroachDB's internal jobs, and the statements it runs internally for a client (application '$$ …'), are left out.";

    public const string LivePlanReason = "CockroachDB does not show the plan of a running statement here; EXPLAIN the text in a new tab (it is never run automatically).";

    public static MonitorCapabilities Capabilities(Probe p)
    {
        PaneCapability Pane(MonitorPane pane, bool ok, string? reason) => new() { Pane = pane, Available = ok, Reason = reason };
        var others = p.ViewActivity;
        return new MonitorCapabilities
        {
            ServerVersion = p.Version is { } v ? $"CockroachDB {v}" : "CockroachDB",
            AllSessionsVisible = others,
            SessionsReason = others ? null : $"Only this user's sessions are visible: other users' sessions, and transaction ages and blocking, {NoViewActivity}.",
            CanTerminate = true,
            CanCancelRequest = true,
            TerminateReason = p.Admin ? null : p.CancelQuery
                ? "Sessions of admin users can only be cancelled or terminated by an admin."
                : "Only this user's own sessions can be cancelled or terminated (other users' need the CANCELQUERY system privilege).",
            CancelReason = null,
            LivePlans = false,
            LivePlanReason = LivePlanReason,
            QueryHashReason = "CockroachDB does not report the statement fingerprint of a running query (top queries are grouped by it).",
            Panes =
            [
                Pane(MonitorPane.Sessions, true, others
                    ? "CockroachDB reports a session's database only while it runs a statement, so the database filter keeps idle sessions."
                    : $"Other users' sessions are hidden: seeing them {NoViewActivity}."),
                Pane(MonitorPane.Locks, p.Locks && others, p.Locks && others ? "Locks of transactions with a live session, grouped per table and index." : $"CockroachDB's lock view (crdb_internal.cluster_locks) {NoViewActivity}."),
                Pane(MonitorPane.Waits, false, WaitsReason),
                Pane(MonitorPane.Metrics, false, MetricsReason),
                Pane(MonitorPane.Io, false, IoReason),
                Pane(MonitorPane.TopQueries, p.StatementStats, p.StatementStats ? TopQueriesNote : "CockroachDB's statement statistics (crdb_internal.statement_statistics) cannot be read by this user."),
                Pane(MonitorPane.Deadlocks, false, DeadlocksReason),
                Pane(MonitorPane.QueryStore, false, "Query Store is a SQL Server feature; on CockroachDB, the statement statistics feed Top queries."),
                Pane(MonitorPane.Health, false, "Querithm reads server health on SQL Server and PostgreSQL only."),
            ],
            Login = p.Login,
            OtherLoginsReason = p.Admin || p.CancelQuery ? null : "Cancelling or terminating another user's session needs the CANCELQUERY system privilege (or the admin role).",
        };
    }

    /// <summary>The monitor does not start when a view or column it reads is missing (a server older or newer than this build knows).</summary>
    public static string? StartRefusal(Probe p) => p.MissingColumns.Length == 0 ? null
        : $"The activity monitor cannot run on this CockroachDB server: crdb_internal lacks {string.Join(", ", p.MissingColumns.Take(5))}{(p.MissingColumns.Length > 5 ? ", …" : "")}.";

    // ---- the session list, built from the views' raw rows (pure, unit-tested) ----

    public sealed record SessionRaw(string SessionId, long? NodeId, string? User, string? Client, string? App, string? Status, bool InTxn);
    public sealed record QueryRaw(string SessionId, string QueryId, string? Text, long? TextLength, string? Phase, string? Database, long? ElapsedMs);
    public sealed record TxnRaw(string SessionId, string TxnId, long? AgeMs);
    public sealed record LockRaw(string Key, string TxnId, bool Granted, long? WaitMs, string? Database, string? Schema, string? Table, string? Index, string? Strength);

    public const int TextPreviewChars = 4096;

    /// <summary>"db.schema.table" or "…@index", as the lock view names it.</summary>
    public static string? ObjectOf(string? db, string? schema, string? table, string? index)
    {
        if (string.IsNullOrEmpty(table)) return null;
        var name = string.Join('.', new[] { db, schema, table }.Where(x => !string.IsNullOrEmpty(x)));
        return string.IsNullOrEmpty(index) ? name : $"{name}@{index}";
    }

    /// <summary>
    /// Who waits for whom: a transaction waiting for a key (an ungranted row of cluster_locks) is blocked by the
    /// transactions holding that key. Transactions are mapped to their sessions; a transaction without a live session is
    /// left out. Returns waiter session → (holder sessions, longest wait, what it waits for).
    /// </summary>
    public static Dictionary<string, (SortedSet<string> Holders, long? WaitMs, string? Strength, string? Object)> Blocking(
        IReadOnlyList<LockRaw> locks, IReadOnlyDictionary<string, string> txnToSession)
    {
        var result = new Dictionary<string, (SortedSet<string>, long?, string?, string?)>(StringComparer.Ordinal);
        foreach (var key in locks.GroupBy(l => l.Key, StringComparer.Ordinal))
        {
            var holders = key.Where(l => l.Granted).Select(l => txnToSession.GetValueOrDefault(l.TxnId)).OfType<string>().ToHashSet(StringComparer.Ordinal);
            if (holders.Count == 0) continue;
            foreach (var w in key.Where(l => !l.Granted))
            {
                if (txnToSession.GetValueOrDefault(w.TxnId) is not { } waiter) continue;
                var others = holders.Where(h => h != waiter).ToList();
                if (others.Count == 0) continue;
                if (!result.TryGetValue(waiter, out var entry))
                    entry = (new SortedSet<string>(StringComparer.Ordinal), null, w.Strength, ObjectOf(w.Database, w.Schema, w.Table, w.Index));
                foreach (var h in others) entry.Item1.Add(h);
                if (w.WaitMs is { } ms && (entry.Item2 == null || ms > entry.Item2)) entry = (entry.Item1, ms, w.Strength, ObjectOf(w.Database, w.Schema, w.Table, w.Index));
                result[waiter] = entry;
            }
        }
        return result;
    }

    /// <summary>
    /// The session list: one row per live session with its running statement (the earliest-started one, should a session
    /// report more), its transaction's age and the sessions blocking it. Order: blocked, blocking, running, idle. A database
    /// filter drops sessions running a statement in another database; idle sessions, whose database CockroachDB does not
    /// report, stay.
    /// </summary>
    public static (ActivityRow[] Rows, Dictionary<string, string?> Texts, int Total) BuildSessions(IReadOnlyList<SessionRaw> sessions, IReadOnlyList<QueryRaw> queries,
        IReadOnlyList<TxnRaw>? txns, IReadOnlyList<LockRaw>? locks, int max, string? databaseFilter, int serverTotal = 0)
    {
        var query = new Dictionary<string, QueryRaw>(StringComparer.Ordinal);
        foreach (var q in queries)
            if (!query.TryGetValue(q.SessionId, out var had) || (q.ElapsedMs ?? 0) > (had.ElapsedMs ?? 0)) query[q.SessionId] = q;
        var txnAge = new Dictionary<string, long?>(StringComparer.Ordinal);
        var txnToSession = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var t in txns ?? [])
        {
            txnToSession[t.TxnId] = t.SessionId;
            if (!txnAge.TryGetValue(t.SessionId, out var a) || (t.AgeMs ?? 0) > (a ?? 0)) txnAge[t.SessionId] = t.AgeMs;
        }
        var blocking = locks == null ? [] : Blocking(locks, txnToSession);
        var blockers = blocking.Values.SelectMany(b => b.Holders).ToHashSet(StringComparer.Ordinal);
        var texts = new Dictionary<string, string?>(StringComparer.Ordinal);
        var rows = new List<(int Rank, string Sid, ActivityRow Row)>();
        foreach (var s in sessions)
        {
            if (!IsSessionId(s.SessionId)) continue;
            var q = query.GetValueOrDefault(s.SessionId);
            if (databaseFilter != null && q?.Database is { } db && db != databaseFilter) continue;
            var internalSession = IsInternal(s.User, s.Client);
            var inTx = s.InTxn || txnAge.ContainsKey(s.SessionId);
            string? textId = null;
            if (!string.IsNullOrEmpty(q?.Text))
            {
                textId = "c" + s.SessionId;
                texts[textId] = q.Text;
            }
            var blocked = blocking.TryGetValue(s.SessionId, out var b);
            var row = new ActivityRow
            {
                Key = KeyOf(s.SessionId),
                Login = s.User,
                Host = s.Client,
                Program = string.IsNullOrEmpty(s.App) ? null : s.App,
                Database = q?.Database is { Length: > 0 } d ? d : null,
                Status = q != null ? "active" : inTx ? "idle in transaction" : "idle",
                Command = q?.Phase,
                BackendType = (internalSession ? "internal, node " : "node ") + (s.NodeId?.ToString(CultureInfo.InvariantCulture) ?? "?"),
                IsUserSession = !internalSession,
                WaitType = blocked ? LockWaitPrefix + (b.Strength ?? "lock") : null,
                WaitResource = blocked ? b.Object : null,
                WaitMs = blocked ? b.WaitMs : null,
                BlockedBy = blocked ? [.. b.Holders.Select(IdOf).Distinct().Order()] : [],
                TextId = textId,
                TextNote = q?.TextLength is { } len && len > TextPreviewChars ? $"First {TextPreviewChars:N0} of {len:N0} characters." : null,
                ElapsedMs = q?.ElapsedMs,
                TxElapsedMs = txnAge.GetValueOrDefault(s.SessionId),
                StatementStart = q?.QueryId,
                OpenTx = inTx ? 1 : 0,
            };
            var rank = blocked ? 0 : blockers.Contains(s.SessionId) ? 1 : q != null ? 2 : 3;
            rows.Add((rank, s.SessionId, row));
        }
        var total = Math.Max(rows.Count, serverTotal);
        var ordered = rows.OrderBy(r => r.Rank).ThenBy(r => r.Sid, StringComparer.Ordinal).Take(max).Select(r => r.Row).ToArray();
        var shown = ordered.Select(r => r.TextId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        foreach (var gone in texts.Keys.Where(k => !shown.Contains(k)).ToList()) texts.Remove(gone);
        return (ordered, texts, total);
    }

    // ---- own-tab blocking banner ----

    internal const string BannerLocksSql = "SELECT encode(lock_key, 'hex'), txn_id::STRING, granted, (extract(epoch FROM duration) * 1000)::INT8 FROM crdb_internal.cluster_locks WHERE contended AND txn_id IS NOT NULL AND lock_key IS NOT NULL LIMIT 10000";
    internal const string BannerTxnsSql = "SELECT session_id, id::STRING FROM crdb_internal.cluster_transactions WHERE session_id IS NOT NULL LIMIT 10000";

    public async Task<(BlockedBySummary[]? Rows, string? Unavailable)> BlockedByAsync(DbConnection connection, long[] ids, CancellationToken ct)
    {
        if (ids.Length == 0) return ([], null);
        try
        {
            return await CockroachDbErrors.ReadAsync(async t =>
            {
                var locks = new List<LockRaw>();
                var txns = new Dictionary<string, string>(StringComparer.Ordinal);
                await using (var cmd = connection.CreateCommand())
                {
                    cmd.CommandTimeout = 5; // a pool connection has none
                    cmd.CommandText = BannerLocksSql;
                    await using var r = await cmd.ExecuteReaderAsync(t).ConfigureAwait(false);
                    while (await r.ReadAsync(t).ConfigureAwait(false))
                        locks.Add(new LockRaw(r.GetString(0), r.GetString(1), r.GetBoolean(2), r.IsDBNull(3) ? null : Convert.ToInt64(r.GetValue(3), CultureInfo.InvariantCulture), null, null, null, null, null));
                }
                if (locks.Count > 0)
                    await using (var cmd = connection.CreateCommand())
                    {
                        cmd.CommandTimeout = 5;
                        cmd.CommandText = BannerTxnsSql;
                        await using var r = await cmd.ExecuteReaderAsync(t).ConfigureAwait(false);
                        while (await r.ReadAsync(t).ConfigureAwait(false)) txns[r.GetString(1)] = r.GetString(0);
                    }
                return (Summaries(Blocking(locks, txns), ids), (string?)null);
            }, ct).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (ex.SqlState == "42501")
        {
            return (null, $"Seeing other users' sessions and locks on CockroachDB {NoViewActivity}.");
        }
    }

    /// <summary>Per blocker among <paramref name="ids"/>: its distinct victims and their longest wait.</summary>
    public static BlockedBySummary[] Summaries(Dictionary<string, (SortedSet<string> Holders, long? WaitMs, string? Strength, string? Object)> blocking, long[] ids)
    {
        var wanted = ids.ToHashSet();
        var per = new Dictionary<long, (HashSet<string> Victims, long Max)>();
        foreach (var (waiter, b) in blocking)
            foreach (var holder in b.Holders)
            {
                var id = IdOf(holder);
                if (!wanted.Contains(id)) continue;
                if (!per.TryGetValue(id, out var e)) e = ([], 0);
                e.Victims.Add(waiter);
                per[id] = (e.Victims, Math.Max(e.Max, b.WaitMs ?? 0));
            }
        return [.. per.OrderBy(kv => kv.Key).Select(kv => new BlockedBySummary(kv.Key, kv.Value.Victims.Count, kv.Value.Max))];
    }
}
