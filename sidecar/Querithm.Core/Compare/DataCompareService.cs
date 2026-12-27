using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Text;
using Apache.Arrow;
using Apache.Arrow.Types;
using Microsoft.Extensions.Logging;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core.Execution;
using Querithm.Core.Metadata;
using Querithm.Core.Sessions;

namespace Querithm.Core.Compare;

/// <summary>
/// dataCompare.*: resolves both sides against the sidecar's own metadata, reads them ordered by key on two
/// pool connections at once, streams the differences to the data plane, and writes the sync script from what it kept.
/// </summary>
public sealed class DataCompareService(SessionManager sessions, MetadataService metadata, ExecutionService executions, INotifier notifier, ILogger log)
{
    /// <summary>A side once resolved: its columns (names and types the sidecar read itself) and how to read it.</summary>
    sealed record Resolved(Session Session, string Database, IDataCompareDialect Compare, IDataEditDialect Edit, string? Schema, string? Table, string? Query,
        IReadOnlyList<(string Name, string Type, bool Pk, bool Identity, bool Computed)> Columns)
    {
        /// <summary>The metadata has a view under the name.</summary>
        public bool IsView { get; init; }

        /// <summary>
        /// A temporary table, or a view made since the metadata was read, may stand under the name: its rows are not the ones to compare. A file
        /// database's tab reads on its own connection, with what its runs made there; one of the pool comes without what earlier runs left.
        /// </summary>
        public Task RequireTheTableAsync(PhysicalConnection conn, CancellationToken ct) => Table == null ? Task.CompletedTask
            : DataEditorService.EnsureTheTableAsync(Session, conn, Schema!, Table, "Nothing was compared", inTransaction: false, ct, IsView);

        public string Label => Table != null ? $"{Session.Profile.Name} · {Database}.{Schema}.{Table}" : $"{Session.Profile.Name} · {Database} (query)";
    }

    sealed class State(string id, Resolved source, Resolved target, ColumnPair[] key, ColumnPair[] columns, ComparePlan plan, Execution.Execution exec)
    {
        public string Id { get; } = id;
        public Resolved Source { get; } = source;
        public Resolved Target { get; } = target;
        public ColumnPair[] Key { get; } = key;
        public ColumnPair[] Columns { get; } = columns;
        public ComparePlan Plan { get; } = plan;
        public Execution.Execution Exec { get; } = exec;
        /// <summary>
        /// dataCompare.cancel, or the stream's execution cancelled: query.close when the tab goes (its reader stopped, so a
        /// producer still writing would hold the data plane, H3) and the sidecar shutting down. Not linked to the
        /// execution's token: a link would run the drivers' cancels on the thread that cancels the execution (query.close's
        /// RPC thread), which SqlClient can hold until the server answers; <see cref="OnExecCancel"/> stops it off-thread.
        /// </summary>
        public CancellationTokenSource Cts { get; } = new();
        public CompareCounts Counts { get; } = new();
        /// <summary>Each side's key proof (source, target): the second to arrive checks the pair (SQLite ↔ SQLite numbers).</summary>
        public readonly KeyProof?[] Proofs = new KeyProof?[2];
        /// <summary>The target's columns no INSERT can write (<see cref="IDataCompareDialect.NeverInsertableAsync"/>), read before its first row.</summary>
        public volatile IReadOnlyList<string> NeverInsertable = [];
        /// <summary>The pool connections this compare's reads hold right now (the stop's escalation closes them).</summary>
        public ConcurrentDictionary<PhysicalConnection, ReadEntry> Reads { get; } = new();
        /// <summary>Starts the escalation when the compare's execution is cancelled (query.close); disposed when the run ends.</summary>
        public CancellationTokenRegistration OnExecCancel;
        public List<DiffRow> Diffs { get; } = [];
        /// <summary>Estimated managed bytes of <see cref="Diffs"/> (L21).</summary>
        public long KeptBytes;
        public bool Truncated;
        public string? TruncatedNote;
        public volatile bool Done;
        public string? Error;
        public DateTime At { get; } = DateTime.UtcNow;
        /// <summary>When it last finished or was read (UTC ticks): a finished compare idle past <see cref="IdleLimit"/> goes.</summary>
        public long LastUsed = DateTime.UtcNow.Ticks;

        /// <summary>
        /// Cancel that never throws: the run disposes <see cref="Cts"/> when it ends, so a cancel or an eviction that comes
        /// after it finds nothing left to stop. The token's callbacks are the drivers' cancels, and a driver may block in its
        /// cancel until the server answers (SqlClient held the dataCompare.cancel RPC 73 s on the fixture, Phase D1 review):
        /// they run on a pool thread, so the RPC and a closing tab never wait for the server.
        /// </summary>
        public void Stop() => _ = Task.Run(() =>
        {
            try { Cts.Cancel(); }
            catch (ObjectDisposedException) { /* the run already ended */ }
        });
    }

    readonly ConcurrentDictionary<string, State> _compares = new();
    const int Keep = 4;

    /// <summary>
    /// H11: a finished comparison nobody read for this long is dropped with its kept differences (there is no close RPC).
    /// A running one stays: query.close on its execution or a cancel ends it. A closed session's comparisons go at once.
    /// </summary>
    public static readonly TimeSpan IdleLimit = TimeSpan.FromMinutes(15);

    /// <summary>Test seam: the clock the idle limit reads.</summary>
    internal Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

    internal const string Gone =
        "This comparison is no longer available: comparisons are let go after 15 minutes without use, when a newer one replaces them, or when a tab they read closes. Compare again.";

    readonly object _idleGate = new();
    Timer? _sweeper;
    int _hooked;

    /// <summary>
    /// N-S6: the longest sync script returned (characters). The script is one RPC string, built, copied to JSON and opened
    /// in the editor; past this it is refused with the reason instead of being built in full.
    /// </summary>
    public const int DefaultMaxSyncScriptChars = 32_000_000;

    /// <summary>Test seam: <see cref="DefaultMaxSyncScriptChars"/> unless a test lowers it.</summary>
    internal int MaxSyncScriptChars { get; set; } = DefaultMaxSyncScriptChars;
    /// <summary>How long a compare waits for the target tab's single connection (Phase D1, session-owned engines). Settable for tests.</summary>
    internal TimeSpan TargetTabWait { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>A diff batch flushes at this many rows or at <see cref="ResultSetEncoder.MaxBatchBytes"/>, as a query batch does.</summary>
    const int BatchRows = 1000;

    /// <summary>
    /// L21: the estimated managed bytes the kept differences of one comparison may hold — with <see cref="Keep"/> kept,
    /// 256 MB in all. Past it (or past <see cref="DataCompareOptions.MaxDiffRows"/>) the rest are counted, not kept or streamed.
    /// </summary>
    public const long DefaultKeptBytes = 64L << 20;

    /// <summary>Test seam: <see cref="DefaultKeptBytes"/> unless a test lowers it.</summary>
    internal long KeptBytesLimit { get; set; } = DefaultKeptBytes;

    /// <summary>What a kept difference holds in memory, estimated: the row object, its arrays and their UTF-16 strings.</summary>
    internal static long KeptFootprint(DiffRow d)
    {
        static long Row(string?[]? r)
        {
            if (r == null) return 0;
            var n = 24 + 8L * r.Length;
            foreach (var v in r) if (v != null) n += 24 + 2L * v.Length;
            return n;
        }
        return 64 + d.Mask.Length + Row(d.Source) + Row(d.Target);
    }

    /// <summary>A difference's share of a diff batch, estimated as the query encoder does text (2 bytes per character + 4).</summary>
    static long WireBytes(DiffRow d)
    {
        static long Row(string?[]? r)
        {
            if (r == null) return 0;
            long n = 0;
            foreach (var v in r) n += (v?.Length ?? 0) * 2L + 4;
            return n;
        }
        return 8 + d.Mask.Length + Row(d.Source) + Row(d.Target);
    }

    static StringComparer NamesOf(Session s) => s.Provider.Traits.NameMatch;

    async Task<Resolved> ResolveAsync(DataCompareSide side, string role, CancellationToken ct)
    {
        var s = sessions.Get(side.SessionId);
        FeatureGuard.Require(s.Provider, Feature.DataCompare); // the provider's own reason first
        var compare = s.Provider.DataCompare ?? throw new QuerithmException("compareUnsupported", $"Data compare is not available for {s.Provider.Engine} yet.");
        var db = side.Database ?? s.Database ?? throw QuerithmException.Invalid($"Choose the {role} database.");
        if (side.Table != null == (side.Query != null)) throw QuerithmException.Invalid($"The {role} needs a table or a query (one of them).");
        if (side.Table != null)
        {
            var snap = metadata.Cache.Get(s.Profile.Id, db, s.Id);
            var names = NamesOf(s);
            var obj = snap?.Objects.FirstOrDefault(o => o.Kind is ObjectKind.Table or ObjectKind.View && names.Equals(o.Name, side.Table) &&
                                                        (side.Schema == null || names.Equals(o.Schema, side.Schema)))
                      ?? throw new QuerithmException("compareTable", $"{side.Schema}.{side.Table} is not in the cached metadata of {db}. Refresh the database in the explorer and try again.");
            var cols = (obj.Columns ?? []).Select(c => (c.Name, c.Type, c.Pk, c.Identity, c.Computed)).ToList();
            if (cols.Count == 0) throw new QuerithmException("compareTable", $"No columns are cached for {obj.Schema}.{obj.Name}. Refresh the database and try again.");
            return new Resolved(s, db, compare, s.Provider.DataEdit, obj.Schema, obj.Name, null, cols) { IsView = obj.Kind == ObjectKind.View };
        }
        var sql = side.Query!.Trim();
        if (compare.QueryRefusal(sql) is { } why) throw new QuerithmException("compareQuery", $"The {role} query: {why}");
        var (prefix, body) = compare.DerivedQuery(sql);
        // No AS before a derived table's alias: Oracle refuses it (D4 S11), every other engine takes it either way.
        var columns = await ReadAsync(s, db, compare, $"{prefix}SELECT * FROM (\n{body}\n) q WHERE 1 = 0", async (r, _) =>
        {
            var schema = await r.GetColumnSchemaAsync(ct).ConfigureAwait(false);
            // The provider's own type names where the dialect reads those (Oracle: NUMBER(10,2), not the driver's Decimal).
            var shapes = compare.QueryTypesFromProvider ? s.Provider.DescribeColumns(r) : null;
            return schema.Select((c, i) => (c.ColumnName, (shapes != null && i < shapes.Count ? shapes[i]?.TypeName : null) ?? c.DataTypeName ?? "", false, false, false)).ToList();
        }, ct).ConfigureAwait(false);
        var dup = columns.GroupBy(c => c.ColumnName, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1 || string.IsNullOrEmpty(g.Key));
        if (dup != null) throw new QuerithmException("compareQuery", $"The {role} query's columns need distinct names ({(string.IsNullOrEmpty(dup.Key) ? "a column has no name" : dup.Key)}).");
        return new Resolved(s, db, compare, s.Provider.DataEdit, null, null, sql, columns);
    }

    /// <summary>One read on a pool connection of the side's database; read-only where the engine can enforce it.</summary>
    /// <summary>
    /// A connection for one side's read: a pool connection of that database, or — for a session-owned session — the
    /// session's own connection after its execution (Phase D0d).
    /// </summary>
    async Task<(PhysicalConnection Conn, Func<Task> Release)> BorrowForReadAsync(Session s, string db, CancellationToken ct, bool target = false)
    {
        if (s.SessionOwned)
        {
            if (!target)
            {
                var lease = await sessions.LeaseAsync(s, ct).ConfigureAwait(false);
                return (lease.Conn, async () => await lease.DisposeAsync().ConfigureAwait(false));
            }
            // Phase D1: the target's tab is taken while the source's is held, so two compares in opposite directions
            // (A → B and B → A) would each wait for the other's tab for good: the target waits a bounded time and says why.
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(TargetTabWait);
            try
            {
                var lease = await sessions.LeaseAsync(s, wait.Token).ConfigureAwait(false);
                return (lease.Conn, async () => await lease.DisposeAsync().ConfigureAwait(false));
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && !s.Closed && !s.Closing.IsCancellationRequested)
            {
                throw new QuerithmException("compareBusy",
                    $"The target's tab was busy for {TargetTabWait.TotalSeconds:0} s (a query or another compare is using its connection). Compare again when it is free.");
            }
        }
        var pool = sessions.PoolFor(s.Profile, s.Provider, db);
        var conn = await pool.BorrowAsync(db, null, ct).ConfigureAwait(false);
        return (conn, () => pool.ReturnAsync(conn));
    }

    Task<T> ReadAsync<T>(Session s, string db, IDataCompareDialect d, string sql, Func<DbDataReader, CancellationToken, Task<T>> read, CancellationToken ct) =>
        ReadAsync(s, db, d, _ => sql, read, ct);

    /// <param name="sqlFor">The SELECT for the connection the read borrowed (a dialect may order keys by what that server is).</param>
    async Task<T> ReadAsync<T>(Session s, string db, IDataCompareDialect d, Func<DbConnection, string> sqlFor, Func<DbDataReader, CancellationToken, Task<T>> read,
        CancellationToken ct, Func<DbConnection, CancellationToken, Task>? prove = null, Action<PhysicalConnection>? opened = null,
        ConcurrentDictionary<PhysicalConnection, ReadEntry>? reads = null, Resolved? of = null)
    {
        var (conn, release) = await BorrowForReadAsync(s, db, ct).ConfigureAwait(false);
        opened?.Invoke(conn);
        var entry = new ReadEntry(s);
        reads?.TryAdd(conn, entry);
        var tx = new ReadTransaction();
        try
        {
            if (of != null) await of.RequireTheTableAsync(conn, ct).ConfigureAwait(false);
            await using var cmd = conn.Db.CreateCommand();
            cmd.CommandText = sqlFor(conn.Db);
            // A file engine's driver retries a locked database for the whole timeout, and forever at 0 (SQLite): its fixed
            // lock budget bounds that wait; the server engines read with none.
            cmd.CommandTimeout = s.Provider.Traits.FixedCommandTimeoutS ?? 0;
            // Cancel reaches the driver the way a query's does (SQLite ignores the token inside a statement: sqlite3_interrupt
            // stops the key proof's scan or the ORDER BY's sort, connection-wide).
            // Only on a tab's own connection: the server drivers cancel on the token passed to the read themselves, and a
            // second cancel of theirs sent alongside it slowed SQL Server's stop (Phase D1 review).
            await using var stop = s.SessionOwned ? ct.Register(() => { try { s.Provider.Cancel(cmd); } catch { /* best effort: the token stops the read too */ } }) : default;
            await using var r = await ExecuteSnapshotReadAsync(s.Provider, conn.Db, d, cmd, tx, ct, prove).ConfigureAwait(false);
            try
            {
                return await read(r, ct).ConfigureAwait(false);
            }
            catch (Exception) when (!s.SessionOwned)
            {
                CancelUnread(s.Provider, cmd);
                throw;
            }
        }
        finally
        {
            // The rollback stays in the escalation's reach (on SQL Server it waits on a cancel the server has not answered);
            // the connection leaves it only right before it goes back (if the escalation closed it, the pool discards it).
            if (!entry.Taken) await EndReadAsync(s.Provider, conn.Db, tx).ConfigureAwait(false);
            var mine = entry.End();
            reads?.TryRemove(conn, out _);
            // The pool reads the state: a read transaction that did not end is never handed to the next borrower. A
            // connection the escalation took is its to discard (its Close may still be running).
            if (mine) await release().ConfigureAwait(false);
        }
    }

    /// <summary>How long a cancelled read may take to stop before its pool connection is closed under it. Settable for tests.</summary>
    internal TimeSpan StopGrace { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>A read's connection while it reads: 0 reading, 1 released by the read, 2 closed by the escalation.</summary>
    internal sealed class ReadEntry(Session session)
    {
        public Session Session { get; } = session;
        public int State;
        /// <summary>The merge has this side's row and waits for the other side: nothing of this read is in the driver.</summary>
        public volatile bool Waiting;

        /// <summary>
        /// The read's end: true when the read may release its connection (state 1); false when the escalation took it
        /// (state 2), which then discards it once its Close returns: the read never returns it to the pool and never waits
        /// for it (SqlClient's Close drains the rows the server already sent; a read that waited for it held a cancelled SQL
        /// Server compare past 90 s on the fixture). What the read still does to it beside that Close (its reader's
        /// dispose; a rollback that started before the escalation took it) fails harmlessly and is caught.
        /// </summary>
        public bool End() => Interlocked.CompareExchange(ref State, 1, 0) != 2;

        /// <summary>The escalation took the connection: its rollback would only run beside the Close, so it is skipped.</summary>
        public bool Taken => Volatile.Read(ref State) == 2;
    }

    /// <summary>
    /// The escalation a query's cancel has (§7 step 4): a stopped compare whose read is still on its pool connection
    /// <see cref="StopGrace"/> later has that connection closed where closing aborts the driver's command, so the read fails
    /// and the pool discards the connection. It runs on its own timer, not on the read's token: SqlClient's cancel, which
    /// runs first on that token, blocked for over a minute on a sorting read on the fixture (Phase D1 review). Never a
    /// tab's own connection (session-owned: SQLite stops by sqlite3_interrupt). A read that only waits for the stuck other
    /// side is not stuck itself: closing that one ends it too, so its connection is closed only if it is still held a
    /// second <see cref="StopGrace"/> later (its rollback may wait on the server as well).
    /// </summary>
    void Escalate(State st)
    {
        var grace = StopGrace;
        _ = Task.Run(async () =>
        {
            for (var pass = 1; pass <= 2; pass++)
            {
                await Task.Delay(grace).ConfigureAwait(false);
                foreach (var (conn, e) in st.Reads)
                {
                    if (e.Session.SessionOwned || !e.Session.Provider.CloseAbortsCommand) continue;
                    if (pass == 1 && e.Waiting) continue;
                    if (Interlocked.CompareExchange(ref e.State, 2, 0) != 0) continue; // released meanwhile: it may be someone else's now
                    log.LogInformation("Data compare {Id}: a read did not stop within {Seconds:0} s of the cancel; its connection is closed", st.Id, grace.TotalSeconds * pass);
                    // Each on its own task: one Close that blocks (SqlClient drains) does not hold the others. The escalation
                    // owns the connection now: it discards it (frees its pool slot) once the Close has returned.
                    _ = Task.Run(async () =>
                    {
                        try { conn.Db.Close(); } catch { /* the read fails either way */ }
                        await conn.Pool.DiscardAsync(conn).ConfigureAwait(false);
                    });
                }
            }
        });
    }

    /// <summary>Stops a compare's run and starts its escalation.</summary>
    void StopRun(State st)
    {
        st.Stop();
        Escalate(st);
    }

    /// <summary>Whether a side's read has its read-only transaction open (its cleanup rolls it back).</summary>
    sealed class ReadTransaction { public bool Open; }

    /// <summary>
    /// A side's SELECT: read-only where the engine enforces it, through the provider's transaction control
    /// (Phase D0b), run again in a new snapshot when refused for its snapshot (<see cref="ExecuteWithSnapshotRetryAsync"/>).
    /// Both sides read this way: the target read had no retry, so a target table created seconds before failed the compare
    /// with ORA-01466 at once (CI run 44501859448; on the local fixture 2 of 9 runs of OracleCompareTests failed so).
    /// </summary>
    static async Task<DbDataReader> ExecuteSnapshotReadAsync(IDbProvider provider, DbConnection db, IDataCompareDialect d, DbCommand cmd,
        ReadTransaction tx, CancellationToken ct, Func<DbConnection, CancellationToken, Task>? prove = null)
    {
        tx.Open = await provider.Transactions.BeginReadOnlyAsync(db, ct).ConfigureAwait(false);
        // Phase D1: an engine without read-only transactions (SQLite) opens the snapshot itself, so the key proof below and
        // the SELECT read the same state of the file.
        if (!tx.Open) tx.Open = await d.BeginSnapshotAsync(db, ct).ConfigureAwait(false);
        if (prove != null) await prove(db, ct).ConfigureAwait(false);
        return await ExecuteWithSnapshotRetryAsync(
            c => cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess, c), d.SnapshotTooOld, d.SnapshotRetryDelay,
            async c =>
            {
                // A new snapshot needs a new transaction: SET TRANSACTION READ ONLY fixes it at its start.
                if (tx.Open) await provider.Transactions.RollbackAsync(db, c).ConfigureAwait(false);
                tx.Open = await provider.Transactions.BeginReadOnlyAsync(db, c).ConfigureAwait(false);
                if (!tx.Open) tx.Open = await d.BeginSnapshotAsync(db, c).ConfigureAwait(false);
                // The key is proven again in the new snapshot: the SELECT must read the one it was proven in.
                if (prove != null) await prove(db, c).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// A server read that ends before its last row (cancelled, failed, or left by the merge): the reader's Dispose would
    /// read and drop every row the server still sends — SqlClient drained a 50M-row result for minutes when the run was
    /// cancelled while the source's reader sat idle (the merge waiting on the target), so no cancel on the token reached a
    /// command in progress, and the escalation's Close waited behind that drain. The command is cancelled first, on the
    /// reading thread, so the Dispose ends at the server's acknowledgement.
    /// </summary>
    static void CancelUnread(IDbProvider provider, DbCommand cmd)
    {
        try { provider.Cancel(cmd); } catch { /* best effort: the Dispose (and the escalation) still end the read */ }
    }

    static async Task EndReadAsync(IDbProvider provider, DbConnection db, ReadTransaction tx)
    {
        if (!tx.Open) return;
        try { using var cleanup = Cleanup.Start(); await provider.Transactions.RollbackAsync(db, cleanup.Token).ConfigureAwait(false); }
        catch { /* connection gone */ }
    }

    /// <summary>
    /// Runs the SELECT; when it fails because the read's snapshot predates the table's last DDL (<see
    /// cref="IDataCompareDialect.SnapshotTooOld"/>), starts a new snapshot after the dialect's delay and runs it once more.
    /// No row has been read then, so nothing is counted twice; a second failure is the compare's error.
    /// </summary>
    internal static async Task<DbDataReader> ExecuteWithSnapshotRetryAsync(
        Func<CancellationToken, Task<DbDataReader>> execute, Func<Exception, bool> snapshotTooOld, TimeSpan delay, Func<CancellationToken, Task> newSnapshot,
        CancellationToken ct)
    {
        try
        {
            return await execute(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (snapshotTooOld(ex) && !ct.IsCancellationRequested)
        {
            await Task.Delay(delay, ct).ConfigureAwait(false);
            await newSnapshot(ct).ConfigureAwait(false);
            return await execute(ct).ConfigureAwait(false);
        }
    }

    // ---------------------------------------------------------------------------------------------- start

    public async Task<DataCompareStart> StartAsync(DataCompareParams p, CancellationToken ct)
    {
        var src = await ResolveAsync(p.Source, "source", ct).ConfigureAwait(false);
        var tgt = await ResolveAsync(p.Target, "target", ct).ConfigureAwait(false);
        // Both sides stream at once; a session-owned session has one connection (Phase D0d), which reads both only where the
        // engine runs two reading statements on it (SQLite, Phase D1: two tables of one file).
        if (src.Session == tgt.Session && src.Session.SessionOwned && !src.Compare.ReadsBothSidesOnOneConnection)
            throw new QuerithmException("unsupported", "Both sides would need this tab's single connection at once: open the target in another tab and compare across the two.");
        var options = p.Options ?? new DataCompareOptions();
        if (options.MaxDiffRows is < 1 or > 1_000_000) throw QuerithmException.Invalid("Keep between 1 and 1,000,000 differences.");
        var notes = new List<string>();

        // Column pairs: given (each name must exist on its side), else same names. A name matches its column exactly; a
        // different case matches only when one column has it (across engines that fold differently), never the wrong one
        // of two ("Name" and "name" on PostgreSQL, "été" and "Été" on SQLite).
        static int Find(Resolved r, string name)
        {
            var exact = r.Columns.ToList().FindIndex(c => string.Equals(c.Name, name, StringComparison.Ordinal));
            if (exact >= 0) return exact;
            var folded = r.Columns.Select((c, i) => (c, i)).Where(x => string.Equals(x.c.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
            return folded.Count == 1 ? folded[0].i : -1;
        }
        ColumnPair[] pairs;
        if (p.Columns is { Length: > 0 } given)
        {
            foreach (var c in given)
            {
                if (Find(src, c.Source) < 0) throw QuerithmException.Invalid($"The source has no column {c.Source}.");
                if (Find(tgt, c.Target) < 0) throw QuerithmException.Invalid($"The target has no column {c.Target}.");
            }
            pairs = given.Select(c => new ColumnPair { Source = src.Columns[Find(src, c.Source)].Name, Target = tgt.Columns[Find(tgt, c.Target)].Name }).ToArray();
        }
        else
        {
            // Exact names first; then a name that differs only in case, where exactly one unpaired column on each side has it.
            var auto = new List<ColumnPair>();
            var freeTarget = tgt.Columns.Select(c => c.Name).ToList();
            var freeSource = new List<string>();
            foreach (var c in src.Columns)
                if (freeTarget.FirstOrDefault(t => string.Equals(t, c.Name, StringComparison.Ordinal)) is { } same) { auto.Add(new ColumnPair { Source = c.Name, Target = same }); freeTarget.Remove(same); }
                else freeSource.Add(c.Name);
            foreach (var name in freeSource.ToList())
            {
                var t = freeTarget.Where(x => string.Equals(x, name, StringComparison.OrdinalIgnoreCase)).ToList();
                if (t.Count != 1 || freeSource.Count(x => string.Equals(x, name, StringComparison.OrdinalIgnoreCase)) != 1) continue;
                auto.Add(new ColumnPair { Source = name, Target = t[0] });
                freeTarget.Remove(t[0]);
                freeSource.Remove(name);
            }
            pairs = src.Columns.Select(c => auto.FirstOrDefault(x => x.Source == c.Name)).Where(x => x != null).Select(x => x!).ToArray();
            var onlySource = freeSource;
            var onlyTarget = freeTarget;
            if (onlySource.Count > 0) notes.Add($"Only in the source, not compared: {string.Join(", ", onlySource)}.");
            if (onlyTarget.Count > 0) notes.Add($"Only in the target, not compared: {string.Join(", ", onlyTarget)}.");
        }
        if (pairs.Length == 0) throw new QuerithmException("compareColumns", "The two sides have no column in common to compare.");

        // Key: given, else the source's primary key, else the target's.
        string[] keySource;
        if (p.Key is { Length: > 0 } k) keySource = k;
        else if (src.Columns.Where(c => c.Pk).Select(c => c.Name).ToArray() is { Length: > 0 } spk) keySource = spk;
        else if (tgt.Columns.Where(c => c.Pk).Select(c => pairs.FirstOrDefault(x => string.Equals(x.Target, c.Name, StringComparison.Ordinal))?.Source).ToArray() is { Length: > 0 } tpk && tpk.All(x => x != null))
            keySource = tpk!;
        else throw new QuerithmException("compareKey", "Choose the key columns: neither side has a primary key to match rows by.");
        var keyPairs = keySource.Select(name => (Find(src, name) is var at && at >= 0 ? pairs.FirstOrDefault(x => x.Source == src.Columns[at].Name) : null)
                                                ?? throw QuerithmException.Invalid($"Key column {name} is not compared on both sides.")).ToArray();
        string TypeOf(Resolved r, string name) => r.Columns[Find(r, name)].Type;
        // Values a side's engine cannot compare (Oracle LOBs, XMLTYPE, objects): never a key, left out with the reason.
        string? Refused(ColumnPair x) => src.Compare.ValueRefusal(TypeOf(src, x.Source)) ?? tgt.Compare.ValueRefusal(TypeOf(tgt, x.Target));
        foreach (var kp in keyPairs)
            if (Refused(kp) is { } keyWhy) throw new QuerithmException("compareKey", $"{kp.Source} cannot be a key: {keyWhy}.");
        var refused = pairs.Where(x => !keyPairs.Contains(x) && Refused(x) != null).ToList();
        if (refused.Count > 0) notes.Add($"Not compared: {string.Join("; ", refused.Select(x => $"{x.Source} ({Refused(x)})"))}.");
        var valuePairs = pairs.Where(x => !keyPairs.Contains(x) && !refused.Contains(x)).ToArray();
        var sk = keyPairs.Select(x => src.Compare.KindOf(TypeOf(src, x.Source))).ToArray();
        var tk = keyPairs.Select(x => tgt.Compare.KindOf(TypeOf(tgt, x.Target))).ToArray();
        for (var i = 0; i < keyPairs.Length; i++)
        {
            if (sk[i] == ValueKind.Unordered || tk[i] == ValueKind.Unordered)
                throw new QuerithmException("compareKey", $"{keyPairs[i].Source} cannot be a key: its type has no order both sides agree on.");
            if (!KeyComparers.KeyKindsMatch(sk[i], tk[i]))
                throw new QuerithmException("compareKey", sk[i] == ValueKind.Dynamic || tk[i] == ValueKind.Dynamic
                    ? $"Key column {keyPairs[i].Source} is {TypeOf(src, keyPairs[i].Source)} in the source and {TypeOf(tgt, keyPairs[i].Target)} in the target: no SQLite value can match the other side's type."
                    : $"Key column {keyPairs[i].Source} is {TypeOf(src, keyPairs[i].Source)} in the source and {TypeOf(tgt, keyPairs[i].Target)} in the target: they sort differently.");
        }
        var sv = valuePairs.Select(x => src.Compare.KindOf(TypeOf(src, x.Source))).ToArray();
        var tv = valuePairs.Select(x => tgt.Compare.KindOf(TypeOf(tgt, x.Target))).ToArray();
        if (sv.Concat(tv).Contains(ValueKind.Float)) notes.Add($"Floating-point values are equal within a relative {options.FloatEpsilon:g3}.");
        // Phase D1: SQLite reals (and an integer against a real) compare the same way, whatever the column's declared type.
        else if (sv.Concat(tv).Contains(ValueKind.Dynamic)) notes.Add($"SQLite real values are equal within a relative {options.FloatEpsilon:g3}.");
        var loose = valuePairs.Where((_, i) => sv[i] == ValueKind.Unordered || tv[i] == ValueKind.Unordered).Select(x => x.Source).ToList();
        if (loose.Count > 0) notes.Add($"Compared as text (formatting differences count): {string.Join(", ", loose)}.");
        notes.Add(src.Compare.IsolationHint);

        var plan = new ComparePlan(keyPairs.Select(x => x.Source).ToArray(), sk, tk, valuePairs.Select(x => x.Source).ToArray(), sv, tv,
            src.Compare.PadsTrailingSpaces || tgt.Compare.PadsTrailingSpaces, options, src.Compare.EmptyTextIsNull || tgt.Compare.EmptyTextIsNull,
            // Only where both servers count days so: against another engine a key near the switch has no order both give.
            src.Compare.JulianBefore1582 && tgt.Compare.JulianBefore1582);
        if (plan.EmptyIsNull) notes.Add("An empty string and NULL count as one value: Oracle stores '' as NULL.");
        var exec = executions.OpenStream("-- data compare");
        var state = new State(Ulid.New().ToString(), src, tgt, keyPairs, valuePairs, plan, exec);
        // A closed result stream (query.close) or the sidecar's shutdown cancels the execution's token: the run stops the
        // way dataCompare.cancel stops it (off the canceller's thread) and its escalation starts.
        state.OnExecCancel = exec.Cts.Token.Register(() => StopRun(state));
        Hook();
        _compares[state.Id] = state;
        foreach (var old in _compares.Values.OrderByDescending(x => x.At).Skip(Keep).ToList()) Evict(old);
        // A side's tab closed while the compare was being set up: its close found nothing to stop.
        if (src.Session.Closed || tgt.Session.Closed) Evict(state);
        _ = Task.Run(() => RunAsync(state));
        return new DataCompareStart { CompareId = state.Id, ExecutionId = exec.IdText, Key = keyPairs, Columns = valuePairs, Notes = notes.ToArray() };
    }

    /// <summary>
    /// SELECT of one side: every column as the grid's text form, ordered by the key in the compare's order. Where the plan
    /// pads (<paramref name="paddedKeys"/>: either side is SQL Server or TiDB), the merge trims every text key, so a side
    /// that orders a text key untrimmed is asked for its padded order (<see cref="OrderKind"/>).
    /// </summary>
    static string SelectSql(Resolved r, ColumnPair[] key, ColumnPair[] values, bool source, DbConnection connection, bool paddedKeys)
    {
        var q = r.Edit;
        string Expr(string col) => r.Table != null ? q.Quote(col) : $"q.{q.Quote(col)}";
        string Name(ColumnPair c) => source ? c.Source : c.Target;
        string Type(string col) => r.Columns.First(c => string.Equals(c.Name, col, StringComparison.Ordinal)).Type;
        // Phase D1: a dynamic column (SQLite) is read with its storage class, so the merge and the sync script keep it.
        string Value(string col) => r.Compare.KindOf(Type(col)) == ValueKind.Dynamic ? r.Compare.TaggedValueText(Expr(col)) : q.ValueText(Expr(col), Type(col));
        var list = key.Concat(values).Select((c, i) => $"{Value(Name(c))} AS {q.Quote($"c{i}")}");
        var order = key.Select(c => r.Compare.OrderExpression(Expr(Name(c)), OrderKind(r.Compare.KindOf(Type(Name(c))), paddedKeys), Type(Name(c)), connection));
        var (prefix, body) = r.Table != null ? ("", "") : r.Compare.DerivedQuery(r.Query!);
        var from = r.Table != null ? $"{q.Quote(r.Schema!)}.{q.Quote(r.Table)}" : $"(\n{body}\n) q";
        return $"{prefix}SELECT {string.Join(", ", list)} FROM {from} ORDER BY {string.Join(", ", order)}";
    }

    /// <summary>
    /// The kind a key column is ordered as: a text key is ordered as padded text when the plan pads, so the server trims its
    /// trailing blanks as the merge does (Oracle's VARCHAR2 under RTRIM(col, ' '); OPEN-ITEMS 2026-12-09). Every other
    /// dialect orders text and padded text alike.
    /// </summary>
    internal static ValueKind OrderKind(ValueKind kind, bool paddedKeys) => paddedKeys && kind == ValueKind.Text ? ValueKind.PaddedText : kind;

    async Task RunAsync(State st)
    {
        var sw = Stopwatch.StartNew();
        var ct = st.Cts.Token;
        var schema = DiffSchema(st);
        var pending = new List<DiffRow>();
        long pendingBytes = 0;
        var lastProgress = 0L;
        void Progress(bool done) => notifier.Notify("dataCompare.progress", new DataCompareProgressEvent
        {
            CompareId = st.Id, SourceRows = st.Counts.SourceRows, TargetRows = st.Counts.TargetRows, Identical = st.Counts.Identical,
            Different = st.Counts.Different, SourceOnly = st.Counts.SourceOnly, TargetOnly = st.Counts.TargetOnly, Done = done,
            Cancelled = done && ct.IsCancellationRequested, Truncated = st.Truncated, Kept = st.Diffs.Count, TruncatedNote = st.TruncatedNote,
            Error = st.Error, ElapsedMs = sw.Elapsed.TotalMilliseconds,
        });
        async ValueTask Flush()
        {
            if (pending.Count == 0) return;
            using var batch = DiffBatch(schema, st, pending);
            await executions.StreamFrameAsync(st.Exec, FrameKind.Batch, ResultSetEncoder.ToIpc(schema, batch), ct).ConfigureAwait(false);
            pending.Clear();
            pendingBytes = 0;
        }
        var state = ExecState.Done;
        var caveats = new System.Collections.Concurrent.ConcurrentQueue<(string Role, string Text)>();
        // A side's SELECT for the connection it borrowed, noting what that server may sort differently from the merge.
        Func<DbConnection, string> Select(Resolved r, bool source) => db =>
        {
            foreach (var c in KeyOrderCaveats(r, st.Key, source, db)) caveats.Enqueue((source ? "source" : "target", c));
            return SelectSql(r, st.Key, st.Columns, source, db, st.Plan.PaddedKeys);
        };
        try
        {
            await executions.StreamFrameAsync(st.Exec, FrameKind.Schema, ResultSetEncoder.ToIpc(schema, null), ct).ConfigureAwait(false);
            // Both readers stay open while the merge pulls from them: two connections, each streaming in key order. Each side
            // proves its key in its own read's snapshot before its first row (Phase D1), so a refused key ends the compare
            // before any difference is shown.
            PhysicalConnection? sourceConn = null;
            var oneTab = st.Source.Session == st.Target.Session && st.Source.Session.SessionOwned;
            var targetRows = Channel(st.Target, Select(st.Target, false), ct, (c, t) => ProveAsync(st, false, c, t), oneTab ? () => sourceConn : null, st.Reads);
            // Two connections read at once; one tab's single connection is never used from two threads (it reads in turn).
            if (!oneTab) targetRows = ReadAhead(targetRows, ct);
            await ReadAsync(st.Source.Session, st.Source.Database, st.Source.Compare, Select(st.Source, true), async (r, c) =>
            {
                await using var tgt = targetRows.GetAsyncEnumerator(c);
                var entry = sourceConn != null && st.Reads.TryGetValue(sourceConn, out var e) ? e : null;
                await using var src = Rows(r, st.Source.Session.SessionOwned, c, entry).GetAsyncEnumerator(c);
                await DataComparer.MergeAsync(src, tgt, st.Plan, st.Counts, async d =>
                {
                    var size = KeptFootprint(d);
                    if (!st.Truncated && st.Diffs.Count < st.Plan.Options.MaxDiffRows && st.KeptBytes + size <= KeptBytesLimit)
                    {
                        st.Diffs.Add(d);
                        st.KeptBytes += size;
                        pending.Add(d);
                        pendingBytes += WireBytes(d);
                        if (pending.Count >= BatchRows || pendingBytes >= ResultSetEncoder.MaxBatchBytes) await Flush().ConfigureAwait(false);
                    }
                    else if (!st.Truncated)
                    {
                        st.Truncated = true;
                        st.TruncatedNote = st.Diffs.Count >= st.Plan.Options.MaxDiffRows
                            ? $"Showing the first {st.Diffs.Count:N0} differences (Keep): raise Keep to see more."
                            : $"Showing the first {st.Diffs.Count:N0} differences: they fill the {KeptBytesLimit / (1024 * 1024.0):0.#} MB one comparison may keep. " +
                              "Compare fewer or shorter columns, or fewer rows, to see the rest.";
                        log.LogInformation("Data compare {Id}: kept {Kept} differences ({Bytes} bytes), the rest are counted only", st.Id, st.Diffs.Count, st.KeptBytes);
                    }
                    var now = sw.ElapsedMilliseconds;
                    if (now - lastProgress >= 250) { lastProgress = now; Progress(false); }
                }, c).ConfigureAwait(false);
                return true;
            }, ct, (c, t) => ProveAsync(st, true, c, t), c => sourceConn = c, st.Reads, st.Source).ConfigureAwait(false);
            await Flush().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            state = ExecState.Cancelled;
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // The driver's own report of the stop (SQLite: "interrupted"), not a failure of the compare.
            state = ExecState.Cancelled;
        }
        catch (Exception ex)
        {
            state = ExecState.Failed;
            st.Error = ex is QuerithmException ? ex.Message : $"{(ex is DbException ? "The server said: " : "")}{Logging.LogScrubber.Scrub(ex.Message)}";
            // Keys out of order where a side's server is known to sort some text differently: say why.
            // Only the side the merge named ("The source returned keys …"): the other side's server is not the cause.
            if (ex is QuerithmException { Code: "compareOrder" } && caveats.Where(c => ex.Message.StartsWith($"The {c.Role} ", StringComparison.Ordinal)).Select(c => c.Text).Distinct().ToList() is { Count: > 0 } why)
                st.Error += " " + string.Join(" ", why);
            // The tab's message may name a key's values (a repeated or out-of-order key); user data stays out of the log
            // (CLAUDE.md §3): only why, as a code, and the key's column names.
            log.LogInformation("Data compare {Id} failed: {Reason}, key {Key}", st.Id, ex is QuerithmException q ? q.Code : ex.GetType().Name,
                string.Join(", ", st.Key.Select(k => k.Source)));
        }
        finally
        {
            Interlocked.Exchange(ref st.LastUsed, UtcNow().Ticks); // the idle limit counts from the end of the run
            st.Done = true;
            try
            {
                await executions.EndStreamAsync(st.Exec, st.Truncated, state).ConfigureAwait(false);
                Progress(true);
            }
            finally
            {
                st.OnExecCancel.Dispose();
                // H11: the linked source is registered on the execution's token until disposed; nothing reads it after the run.
                st.Cts.Dispose();
            }
            log.LogInformation("Data compare {Id}: {Rows} source rows, {Diff} different, {S} source only, {T} target only in {Ms} ms",
                st.Id, st.Counts.SourceRows, st.Counts.Different, st.Counts.SourceOnly, st.Counts.TargetOnly, sw.ElapsedMilliseconds);
        }
    }

    /// <summary>
    /// Phase D1: one side's key, proven by its dialect on the read's connection inside the read's snapshot (null proof: the
    /// engine needs none). A dynamic key column against a typed one must hold only classes that type fits.
    /// </summary>
    static async Task ProveAsync(State st, bool source, DbConnection c, CancellationToken ct)
    {
        var r = source ? st.Source : st.Target;
        if (!source && r.Table != null) st.NeverInsertable = await r.Compare.NeverInsertableAsync(c, r.Schema!, r.Table, ct).ConfigureAwait(false);
        var mine = source ? st.Plan.SourceKeyKinds : st.Plan.TargetKeyKinds;
        var partner = source ? st.Plan.TargetKeyKinds : st.Plan.SourceKeyKinds;
        var columns = st.Key.Select(k => source ? k.Source : k.Target).ToArray();
        var wantClasses = mine.Select((k, i) => k == ValueKind.Dynamic && partner[i] != ValueKind.Dynamic).ToArray();
        // A dynamic (SQLite) text key the merge trims: against a padding engine, or fixed-length text (KeyComparers.Normalize).
        var trimmed = mine.Select((k, i) => k == ValueKind.Dynamic && (partner[i] == ValueKind.PaddedText || partner[i] == ValueKind.Text && st.Plan.PaddedKeys)).ToArray();
        var (prefix, body) = r.Table != null ? ((string?)null, (string?)null) : r.Compare.DerivedQuery(r.Query!);
        var proof = await r.Compare.ProveKeyAsync(c, new KeyProofRequest(r.Schema, r.Table, prefix, body, columns, wantClasses, trimmed), ct).ConfigureAwait(false);
        if (proof == null) return;
        var role = source ? "source" : "target";
        if (proof.Refusal != null) throw new QuerithmException("compareKey", $"The {role}'s key cannot match rows exactly: {proof.Refusal}");
        // Two dynamic columns: integers on one side and reals of 2^53 or more on the other order inexactly against each
        // other, as they would on one side. The proofs run in each side's own read; the second one checks the pair.
        KeyProof? other;
        lock (st.Proofs)
        {
            st.Proofs[source ? 0 : 1] = proof;
            other = st.Proofs[source ? 1 : 0];
        }
        if (other?.Numbers is { } theirs && proof.Numbers is { } ours)
            for (var i = 0; i < columns.Length; i++)
                if (mine[i] == ValueKind.Dynamic && partner[i] == ValueKind.Dynamic && i < theirs.Count && i < ours.Count
                    && (ours[i].BigReals && theirs[i].Integers || ours[i].Integers && theirs[i].BigReals))
                    throw new QuerithmException("compareKey",
                        $"The key cannot match rows exactly: key column {columns[i]} holds reals of 2^53 (9,007,199,254,740,992) or more on one side and integers on the other: their order against them cannot be read exactly. Choose another key.");
        if (!wantClasses.Any(w => w)) return;
        var classes = proof.Classes ?? throw new InvalidOperationException("The key proof did not report the storage classes it was asked for.");
        for (var i = 0; i < columns.Length; i++)
        {
            if (mine[i] != ValueKind.Dynamic || partner[i] == ValueKind.Dynamic) continue;
            var misfit = classes[i].Except(StorageValue.Fits(partner[i])).ToList();
            if (misfit.Count > 0)
                throw new QuerithmException("compareKey",
                    $"Key column {columns[i]} holds {string.Join(" and ", misfit.Select(x => x.ToString().ToLowerInvariant()))} values in the {role} (SQLite), which the other side's {KeyComparers.KindName(partner[i])} key cannot match.");
        }
    }

    /// <summary>The target side as a lazily started stream (it opens its reader when the merge first asks for a row).</summary>
    async IAsyncEnumerable<string?[]> Channel(Resolved r, Func<DbConnection, string> sqlFor, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct,
        Func<DbConnection, CancellationToken, Task>? prove = null, Func<PhysicalConnection?>? shared = null, ConcurrentDictionary<PhysicalConnection, ReadEntry>? reads = null)
    {
        // Phase D1: the source's connection when both sides are one tab's (it stays the source's to release).
        var one = shared?.Invoke();
        var (conn, release) = one != null
            ? (one, () => Task.CompletedTask)
            : await BorrowForReadAsync(r.Session, r.Database, ct, target: true).ConfigureAwait(false);
        var entry = new ReadEntry(r.Session);
        if (one == null) reads?.TryAdd(conn, entry);
        var tx = new ReadTransaction();
        try
        {
            await r.RequireTheTableAsync(conn, ct).ConfigureAwait(false);
            await using var cmd = conn.Db.CreateCommand();
            cmd.CommandText = sqlFor(conn.Db);
            cmd.CommandTimeout = r.Session.Provider.Traits.FixedCommandTimeoutS ?? 0;
            await using var stop = r.Session.SessionOwned ? ct.Register(() => { try { r.Session.Provider.Cancel(cmd); } catch { /* best effort: the token stops the read too */ } }) : default;
            await using var reader = await ExecuteSnapshotReadAsync(r.Session.Provider, conn.Db, r.Compare, cmd, tx, ct, prove).ConfigureAwait(false);
            var read = false;
            try
            {
                await foreach (var row in Rows(reader, r.Session.SessionOwned, ct).ConfigureAwait(false)) yield return row;
                read = true;
            }
            finally
            {
                // The merge ended before this side's last row (done with the other side, failed or cancelled).
                if (!read && !r.Session.SessionOwned) CancelUnread(r.Session.Provider, cmd);
            }
        }
        finally
        {
            if (!entry.Taken) await EndReadAsync(r.Session.Provider, conn.Db, tx).ConfigureAwait(false);
            var mine = entry.End();
            if (one == null) reads?.TryRemove(conn, out _);
            if (mine) await release().ConfigureAwait(false); // else the escalation discards it
        }
    }

    /// <summary>
    /// What a key column's server may sort differently from the compare's order on this connection
    /// (<see cref="IDataCompareDialect.KeyOrderCaveat"/>), named with the column and side; null when nothing is known.
    /// </summary>
    static IEnumerable<string> KeyOrderCaveats(Resolved r, ColumnPair[] key, bool source, DbConnection db)
    {
        foreach (var k in key)
        {
            var name = source ? k.Source : k.Target;
            var type = r.Columns.First(c => string.Equals(c.Name, name, StringComparison.Ordinal)).Type;
            if (r.Compare.KeyOrderCaveat(db, type) is { } why) yield return $"{name} in the {(source ? "source" : "target")}: {why}";
        }
    }

    /// <param name="inProcess">
    /// The reader is a file engine's (session-owned: SQLite), whose values are in memory once the row is read: NULL is
    /// checked synchronously (IsDBNullAsync per value was a fifth of the read's CPU in the #22.sqlite profile). A server's
    /// reader is asked asynchronously: with SequentialAccess a value may still be on the network.
    /// </param>
    static async IAsyncEnumerable<string?[]> Rows(DbDataReader r, bool inProcess, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct, ReadEntry? entry = null)
    {
        var n = r.FieldCount;
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            var row = new string?[n];
            if (inProcess)
                for (var i = 0; i < n; i++) row[i] = r.IsDBNull(i) ? null : r.GetString(i);
            else
                for (var i = 0; i < n; i++) row[i] = await r.IsDBNullAsync(i, ct).ConfigureAwait(false) ? null : r.GetString(i);
            if (entry != null) entry.Waiting = true;
            yield return row;
            if (entry != null) entry.Waiting = false; // not in a finally: after a failed read, what is left is this side's own end
        }
        if (entry != null) entry.Waiting = true; // read to its end, or empty: the merge asks the other side now
    }

    /// <summary>
    /// The target's rows read ahead on a task of their own into a bounded queue, so the two sides' reads run at once while
    /// the merge consumes them (the merge pulled both through one flow: the two reads never overlapped). A read error or
    /// the key proof's refusal reaches the merge at its next row; ending the merge early stops and awaits the reader, so
    /// its connection is released before the source's read ends.
    /// </summary>
    static async IAsyncEnumerable<string?[]> ReadAhead(IAsyncEnumerable<string?[]> rows, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var queue = System.Threading.Channels.Channel.CreateBounded<string?[]>(new System.Threading.Channels.BoundedChannelOptions(BatchRows)
        {
            SingleReader = true, SingleWriter = true, FullMode = System.Threading.Channels.BoundedChannelFullMode.Wait,
        });
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var producer = Task.Run(async () =>
        {
            try
            {
                await foreach (var row in rows.WithCancellation(stop.Token).ConfigureAwait(false))
                    await queue.Writer.WriteAsync(row, stop.Token).ConfigureAwait(false);
                queue.Writer.TryComplete();
            }
            catch (Exception ex) { queue.Writer.TryComplete(ex); }
        });
        try
        {
            while (await queue.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
                while (queue.Reader.TryRead(out var row)) yield return row;
        }
        finally
        {
            // The merge ended (done, failed or cancelled): the reader stops, and its cleanup (rollback, release) finishes here.
            await stop.CancelAsync().ConfigureAwait(false);
            await producer.ConfigureAwait(false);
        }
    }

    // ---------------------------------------------------------------------------------------------- diff frames

    static Dictionary<string, string> Meta(params (string Key, string Value)[] items) => items.ToDictionary(x => x.Key, x => x.Value);

    /// <summary>
    /// diff (≠ + −), hidden _diff_kind (u8) and _diff_mask (bitmap over compared columns), keys, then each column as source / target.
    /// Every name is given once: the tables' own columns keep theirs, and a name made here (a target column, a hidden class
    /// sibling) gets a number when a table has a column of that name ("k" and "k__class").
    /// </summary>
    static Schema DiffSchema(State st)
    {
        var names = new ResultSetEncoder.UniqueNames();
        foreach (var fixedName in (string[])["diff", "_diff_kind", "_diff_mask"]) names.Take(fixedName); // the grid finds these by name
        var keyNames = st.Key.Select(k => names.Take(k.Source)).ToArray();
        var sourceNames = st.Columns.Select(c => names.Take(c.Source)).ToArray();
        var targetNames = st.Columns.Select(c => names.Take($"{c.Source}__target")).ToArray();
        string TypeOf(Resolved r, string name) => r.Columns.First(c => string.Equals(c.Name, name, StringComparison.Ordinal)).Type;
        var fields = new List<Field>
        {
            new("diff", StringType.Default, false, Meta(("q:typeName", "diff"), ("q:ordinal", "0"))),
            new("_diff_kind", UInt8Type.Default, false, Meta(("q:hidden", "1"))),
            new("_diff_mask", BinaryType.Default, false, Meta(("q:hidden", "1"))),
        };
        var ordinal = 1;
        // Phase D1: a dynamic (SQLite) column carries each cell's storage class in a hidden "<name>__class" sibling, as a
        // query result's does (D0f), so the grid tells 7 from '7'.
        void Add(string name, bool dynamic, params (string Key, string Value)[] meta)
        {
            fields.Add(new Field(name, StringType.Default, true, Meta(dynamic ? [.. meta, ("q:dynamic", "1")] : meta)));
            if (dynamic) fields.Add(new Field(names.Take($"{name}__class"), UInt8Type.Default, false, Meta(("q:hidden", "class"), ("q:of", name))));
        }
        var p = st.Plan;
        for (var k = 0; k < st.Key.Length; k++)
            Add(keyNames[k], p.SourceKeyKinds[k] == ValueKind.Dynamic || p.TargetKeyKinds[k] == ValueKind.Dynamic,
                ("q:typeName", TypeOf(st.Source, st.Key[k].Source)), ("q:ordinal", (ordinal++).ToString()), ("q:pk", "1"), ("q:diffKey", "1"));
        for (var i = 0; i < st.Columns.Length; i++)
        {
            var c = st.Columns[i];
            Add(sourceNames[i], p.SourceKinds[i] == ValueKind.Dynamic, ("q:typeName", TypeOf(st.Source, c.Source)), ("q:ordinal", (ordinal++).ToString()), ("q:diffBit", i.ToString()), ("q:diffSide", "source"));
            Add(targetNames[i], p.TargetKinds[i] == ValueKind.Dynamic, ("q:typeName", TypeOf(st.Target, c.Target)), ("q:ordinal", (ordinal++).ToString()), ("q:diffBit", i.ToString()), ("q:diffSide", "target"));
        }
        return new Schema(fields, null);
    }

    static RecordBatch DiffBatch(Schema schema, State st, List<DiffRow> rows)
    {
        var kindText = new StringArray.Builder();
        var kind = new UInt8Array.Builder();
        var mask = new BinaryArray.Builder();
        var keys = st.Key.Select(_ => new StringArray.Builder()).ToArray();
        var values = st.Columns.Select(_ => (new StringArray.Builder(), new StringArray.Builder())).ToArray();
        var p = st.Plan;
        // The class siblings of dynamic columns (DiffSchema): keys, then each value column's source and target.
        var keyClass = st.Key.Select((_, k) => p.SourceKeyKinds[k] == ValueKind.Dynamic || p.TargetKeyKinds[k] == ValueKind.Dynamic ? new UInt8Array.Builder() : null).ToArray();
        var valueClass = st.Columns.Select((_, i) => (p.SourceKinds[i] == ValueKind.Dynamic ? new UInt8Array.Builder() : null, p.TargetKinds[i] == ValueKind.Dynamic ? new UInt8Array.Builder() : null)).ToArray();
        // A typed side's value (the other side of a SQLite key) gets the class its kind gives it, as the merge compares it.
        static byte Class(string? v, ValueKind kind) => v == null ? (byte)StorageClass.Null
            : kind == ValueKind.Dynamic ? (StorageValue.TryDecode(v, out var c, out _) ? (byte)c : (byte)StorageClass.Text)
            : (byte)KeyComparers.StorageClassFor(kind, v).Class;
        void Add(StringArray.Builder b, string? v) { if (v == null) b.AppendNull(); else b.Append(v); }
        // A dynamic (SQLite) value is shown without its storage-class tag, as the grid shows it.
        static string? Shown(string? v, ValueKind kind) => kind == ValueKind.Dynamic ? StorageValue.Display(v) : v;
        foreach (var d in rows)
        {
            kindText.Append(d.Kind switch { DiffKind.Different => "≠", DiffKind.SourceOnly => "+ source", _ => "− target" });
            kind.Append((byte)d.Kind);
            mask.Append(d.Mask.AsSpan());
            var keyRow = d.Source ?? d.Target!;
            var keyKinds = d.Source != null ? p.SourceKeyKinds : p.TargetKeyKinds;
            for (var i = 0; i < keys.Length; i++)
            {
                Add(keys[i], Shown(keyRow[i], keyKinds[i]));
                keyClass[i]?.Append(Class(keyRow[i], keyKinds[i]));
            }
            for (var i = 0; i < values.Length; i++)
            {
                Add(values[i].Item1, Shown(d.Source?[st.Key.Length + i], p.SourceKinds[i]));
                Add(values[i].Item2, Shown(d.Target?[st.Key.Length + i], p.TargetKinds[i]));
                valueClass[i].Item1?.Append(Class(d.Source?[st.Key.Length + i], p.SourceKinds[i]));
                valueClass[i].Item2?.Append(Class(d.Target?[st.Key.Length + i], p.TargetKinds[i]));
            }
        }
        var arrays = new List<IArrowArray> { kindText.Build(), kind.Build(), mask.Build() };
        for (var i = 0; i < keys.Length; i++)
        {
            arrays.Add(keys[i].Build());
            if (keyClass[i] is { } kc) arrays.Add(kc.Build());
        }
        for (var i = 0; i < values.Length; i++)
        {
            arrays.Add(values[i].Item1.Build());
            if (valueClass[i].Item1 is { } sc) arrays.Add(sc.Build());
            arrays.Add(values[i].Item2.Build());
            if (valueClass[i].Item2 is { } tc) arrays.Add(tc.Build());
        }
        return new RecordBatch(schema, arrays, rows.Count);
    }

    // ---------------------------------------------------------------------------------------------- cancel / sync

    State Get(string id)
    {
        lock (_idleGate)
        {
            if (!_compares.TryGetValue(id, out var s)) throw new QuerithmException("compareGone", Gone);
            Interlocked.Exchange(ref s.LastUsed, UtcNow().Ticks);
            return s;
        }
    }

    /// <summary>
    /// The sweeper and the session-close eviction, set up by the first compare (startup stays lazy). A closing tab's
    /// compares are cancelled before its connection closes, as its own runs are: a running read lets go of the pool.
    /// </summary>
    void Hook()
    {
        if (Interlocked.Exchange(ref _hooked, 1) != 0) return;
        sessions.SessionClosing += OnSessionClosing;
        _sweeper = IdleSweep.Start(this, static s => s.Sweep());
    }

    void OnSessionClosing(Session s)
    {
        foreach (var st in _compares.Values.Where(x => x.Source.Session == s || x.Target.Session == s).ToList())
        {
            log.LogInformation("Data compare {Id}: dropped, a tab it reads closed", st.Id);
            Evict(st);
        }
    }

    /// <summary>Forgets a compare and stops its run; the run disposes the token source when it ends.</summary>
    void Evict(State st)
    {
        _compares.TryRemove(st.Id, out _);
        StopRun(st);
    }

    /// <summary>Drops the finished compares idle past <see cref="IdleLimit"/> (the sweeper's tick; tests call it).</summary>
    internal int Sweep()
    {
        var cutoff = (UtcNow() - IdleLimit).Ticks;
        var dropped = 0;
        foreach (var st in _compares.Values.ToList())
        {
            lock (_idleGate)
                if (!st.Done || st.LastUsed >= cutoff || !_compares.TryRemove(st.Id, out _)) continue;
            st.Stop();
            dropped++;
        }
        if (dropped > 0) log.LogInformation("Data compare: dropped {Count} comparison(s) unused for {Minutes:0} min", dropped, IdleLimit.TotalMinutes);
        return dropped;
    }

    /// <summary>Test hook: the compares kept.</summary>
    internal int Count => _compares.Count;

    public CancelResult Cancel(DataCompareRef p)
    {
        var st = Get(p.CompareId);
        if (st.Done) return new CancelResult { Cancelled = false };
        StopRun(st);
        return new CancelResult { Cancelled = true };
    }

    /// <summary>INSERT / UPDATE / DELETE for the kept differences, with literals, in one transaction; never executed here.</summary>
    public DataSyncSqlResult SyncSql(DataSyncSqlParams p)
    {
        var st = Get(p.CompareId);
        if (!st.Done) throw new QuerithmException("compareRunning", "The compare is still running: wait for it to finish.");
        if (st.Error != null) throw new QuerithmException("compareFailed", "The compare failed, so there is nothing to sync.");
        var t = st.Target;
        FeatureGuard.Require(t.Session.Provider, Feature.DataCompareApply);
        if (t.Table == null) throw new QuerithmException("compareTarget", "The target is a query: a sync script needs a table to write to.");
        var e = t.Edit;
        var table = $"{e.Quote(t.Schema!)}.{e.Quote(t.Table)}";
        // Pairs hold each column's own name: looked up exactly (two columns can differ only in case).
        var col = t.Columns.ToDictionary(c => c.Name, StringComparer.Ordinal);
        var notes = new List<string>();
        bool Writable(string name, bool insert)
        {
            var c = col[name];
            if (c.Computed) return false;
            if (c.Identity && !insert) return false;
            // Phase D1: a dynamic (SQLite) column takes a literal of the value's own class, blobs included (the grid
            // locks blob columns only because it shows them as hex).
            return t.Compare.KindOf(c.Type) == ValueKind.Dynamic || e.LockReason(new SnapColumn { Name = c.Name, Type = c.Type }) == null;
        }
        // A literal for a value read from a side whose kind for that column is `from`. Phase D1: a dynamic value keeps its
        // storage class where the target writes classes (SQLite: 5, 5.0, '5', X'05'), else it is its text; a typed value
        // written to a dynamic column gets the class its type implies.
        string Lit(string name, string? text, ValueKind from)
        {
            var type = col[name].Type;
            if (text == null) return e.PreviewLiteral(type, new GridValue { IsNull = true });
            if (from == ValueKind.Dynamic && StorageValue.TryDecode(text, out var c, out var v))
                return t.Compare.StorageLiteral(c, v) ?? e.PreviewLiteral(type, new GridValue { Text = v });
            if (t.Compare.KindOf(type) == ValueKind.Dynamic)
            {
                var (cls, txt) = KeyComparers.StorageClassFor(from, text);
                if (t.Compare.StorageLiteral(cls, txt) is { } lit) return lit;
            }
            return e.PreviewLiteral(type, new GridValue { Text = text });
        }
        var sourceKinds = st.Plan.SourceKeyKinds.Concat(st.Plan.SourceKinds).ToArray();
        var term = e.PreviewTerminator;
        var body = new StringBuilder();
        var statements = 0;
        long rows = 0;
        var kept = st.Diffs;
        // N-S6: refused as it grows, so a script too large to open is never built in full (graceful degradation).
        void CheckSize(int additional = 0)
        {
            if (additional <= MaxSyncScriptChars - body.Length) return;
            log.LogInformation("Data compare {Id}: sync script refused past {Limit} characters", st.Id, MaxSyncScriptChars);
            throw new QuerithmException("compareSyncTooLarge",
                $"The sync script would be longer than {MaxSyncScriptChars:N0} characters, too large to open in the editor. " +
                "Script one kind of change at a time (inserts, updates or deletes), or compare fewer rows or columns.");
        }

        void Append(string value)
        {
            CheckSize(value.Length);
            body.Append(value);
        }

        void AppendLiteral(string name, string? value, ValueKind from)
        {
            // Refuse a very large value before asking a provider to escape it.
            if (value != null) CheckSize(value.Length);
            Append(Lit(name, value, from));
        }

        void AppendWhere(string?[] row, ValueKind[] kinds)
        {
            for (var i = 0; i < st.Key.Length; i++)
            {
                if (i > 0) Append(" AND ");
                var name = st.Key[i].Target;
                Append(e.Quote(name));
                Append(" = ");
                AppendLiteral(name, row[i], kinds[i]);
            }
        }

        if (p.Delete)
            foreach (var d in kept.Where(d => d.Kind == DiffKind.TargetOnly))
            {
                Append($"DELETE FROM {table} WHERE ");
                AppendWhere(d.Target!, st.Plan.TargetKeyKinds);
                Append(term + "\n");
                statements++;
                rows++;
            }
        if (p.Update)
        {
            var skipped = new HashSet<string>(StringComparer.Ordinal);
            foreach (var d in kept.Where(d => d.Kind == DiffKind.Different))
            {
                var hasSet = false;
                for (var i = 0; i < st.Columns.Length; i++)
                {
                    if (!d.Differs(i)) continue;
                    var target = st.Columns[i].Target;
                    if (!Writable(target, false)) { skipped.Add(target); continue; }
                    Append(hasSet ? ", " : $"UPDATE {table} SET ");
                    Append(e.Quote(target));
                    Append(" = ");
                    AppendLiteral(target, d.Source![st.Key.Length + i], st.Plan.SourceKinds[i]);
                    hasSet = true;
                }
                if (!hasSet) continue;
                Append(" WHERE ");
                // The target row's own key: the source's text was matched after normalising (GUID case, date formats,
                // padding), and a SQLite target compares the literal byte for byte.
                AppendWhere(d.Target!, st.Plan.TargetKeyKinds);
                Append(term + "\n");
                statements++;
                rows++;
            }
            if (skipped.Count > 0) notes.Add($"Not written (computed, identity or set by the server): {string.Join(", ", skipped)}.");
        }
        if (p.Insert)
        {
            var inserts = kept.Where(d => d.Kind == DiffKind.SourceOnly).ToList();
            var cols = st.Key.Concat(st.Columns).Select((c, i) => (c.Target, Index: i)).Where(c => Writable(c.Target, true)).ToList();
            if (inserts.Count > 0 && cols.Count > 0)
            {
                var identity = cols.Any(c => col[c.Target].Identity);
                // Refused here, before the script runs: the server would refuse its INSERT and roll the whole sync back.
                var never = cols.Select(c => c.Target).Where(st.NeverInsertable.Contains).ToList();
                if (never.Count > 0)
                    throw new QuerithmException("compareIdentity",
                        $"The sync cannot insert rows: {string.Join(", ", never)} in {t.Schema}.{t.Table} is GENERATED ALWAYS AS IDENTITY, and {t.Session.Provider.Traits.Name} accepts no value for such a column. Script the updates and deletes only, or make the column GENERATED BY DEFAULT first.");
                var wrap = identity ? t.Compare.IdentityInsert(table) : null;
                if (wrap is { } w1) { Append(w1.On); Append("\n"); }
                var overriding = identity && t.Compare.InsertOverriding is { } o ? $" {o}" : "";
                foreach (var chunk in inserts.Chunk(t.Compare.InsertBatch))
                {
                    Append($"INSERT INTO {table} ({string.Join(", ", cols.Select(c => e.Quote(c.Target)))}){overriding} VALUES\n");
                    for (var row = 0; row < chunk.Length; row++)
                    {
                        Append(row == 0 ? "  (" : ",\n  (");
                        for (var i = 0; i < cols.Count; i++)
                        {
                            if (i > 0) Append(", ");
                            AppendLiteral(cols[i].Target, chunk[row].Source![cols[i].Index], sourceKinds[cols[i].Index]);
                        }
                        Append(")");
                    }
                    Append(term + "\n");
                    statements++;
                }
                rows += inserts.Count;
                if (wrap is { } w2) { Append(w2.Off); Append("\n"); }
                if (identity) notes.Add("Identity values are copied from the source.");
            }
        }

        var (begin, commit) = t.Compare.SyncTransaction;
        var header = new StringBuilder()
            .Append("-- Querithm data sync\n")
            .Append($"-- Source: {CommentText.Safe(st.Source.Label)}\n")
            .Append($"-- Target: {CommentText.Safe(t.Label)}\n")
            .Append($"-- {st.Counts.Different} different, {st.Counts.SourceOnly} only in the source, {st.Counts.TargetOnly} only in the target.\n");
        if (st.Truncated)
        {
            var msg = $"Covers the first {kept.Count:N0} differences only (the compare kept that many): run the compare again after applying it.";
            header.Append($"-- {msg}\n");
            notes.Add(msg);
        }
        header.Append("-- One transaction: if any statement fails, nothing is changed.\n");
        if (t.Compare.SyncNote is { } syncNote) header.Append($"-- {CommentText.Safe(syncNote)}\n");
        header.Append('\n');
        CheckSize(header.Length + (statements == 0 ? "-- Nothing to change.\n".Length : begin.Length + commit.Length + 2));
        var sql = statements == 0 ? header + "-- Nothing to change.\n" : $"{header}{begin}\n{body}{commit}\n";
        return new DataSyncSqlResult { Sql = sql, Statements = statements, Rows = rows, Notes = notes.ToArray() };
    }
}
