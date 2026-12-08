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
        /// producer still writing would hold the data plane, H3) and the sidecar shutting down.
        /// </summary>
        public CancellationTokenSource Cts { get; } = CancellationTokenSource.CreateLinkedTokenSource(exec.Cts.Token);
        public CompareCounts Counts { get; } = new();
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
        /// after it finds nothing left to stop.
        /// </summary>
        public void Stop()
        {
            try { Cts.Cancel(); }
            catch (ObjectDisposedException) { /* the run already ended */ }
        }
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
            return new Resolved(s, db, compare, s.Provider.DataEdit, obj.Schema, obj.Name, null, cols);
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

    async Task<T> ReadAsync<T>(Session s, string db, IDataCompareDialect d, string sql, Func<DbDataReader, CancellationToken, Task<T>> read, CancellationToken ct,
        Func<DbConnection, CancellationToken, Task>? prove = null, Action<PhysicalConnection>? opened = null)
    {
        var (conn, release) = await BorrowForReadAsync(s, db, ct).ConfigureAwait(false);
        opened?.Invoke(conn);
        var tx = new ReadTransaction();
        try
        {
            await using var cmd = conn.Db.CreateCommand();
            cmd.CommandText = sql;
            // A file engine's driver retries a locked database for the whole timeout, and forever at 0 (SQLite): its fixed
            // lock budget bounds that wait; the server engines read with none.
            cmd.CommandTimeout = s.Provider.Traits.FixedCommandTimeoutS ?? 0;
            // Cancel reaches the driver the way a query's does (SQLite ignores the token inside a statement: sqlite3_interrupt
            // stops the key proof's scan or the ORDER BY's sort, connection-wide).
            await using var stop = ct.Register(() => { try { s.Provider.Cancel(cmd); } catch { /* best effort: the token stops the read too */ } });
            await using var r = await ExecuteSnapshotReadAsync(s.Provider, conn.Db, d, cmd, tx, ct, prove).ConfigureAwait(false);
            return await read(r, ct).ConfigureAwait(false);
        }
        finally
        {
            await EndReadAsync(s.Provider, conn.Db, tx).ConfigureAwait(false);
            // The pool reads the state: a read transaction that did not end is never handed to the next borrower.
            await release().ConfigureAwait(false);
        }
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

        // Column pairs: given (each name must exist on its side), else same names (case-insensitive across engines).
        static int Find(Resolved r, string name) => r.Columns.ToList().FindIndex(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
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
            pairs = src.Columns.Where(c => Find(tgt, c.Name) >= 0).Select(c => new ColumnPair { Source = c.Name, Target = tgt.Columns[Find(tgt, c.Name)].Name }).ToArray();
            var onlySource = src.Columns.Where(c => Find(tgt, c.Name) < 0).Select(c => c.Name).ToList();
            var onlyTarget = tgt.Columns.Where(c => Find(src, c.Name) < 0).Select(c => c.Name).ToList();
            if (onlySource.Count > 0) notes.Add($"Only in the source, not compared: {string.Join(", ", onlySource)}.");
            if (onlyTarget.Count > 0) notes.Add($"Only in the target, not compared: {string.Join(", ", onlyTarget)}.");
        }
        if (pairs.Length == 0) throw new QuerithmException("compareColumns", "The two sides have no column in common to compare.");

        // Key: given, else the source's primary key, else the target's.
        string[] keySource;
        if (p.Key is { Length: > 0 } k) keySource = k;
        else if (src.Columns.Where(c => c.Pk).Select(c => c.Name).ToArray() is { Length: > 0 } spk) keySource = spk;
        else if (tgt.Columns.Where(c => c.Pk).Select(c => pairs.FirstOrDefault(x => string.Equals(x.Target, c.Name, StringComparison.OrdinalIgnoreCase))?.Source).ToArray() is { Length: > 0 } tpk && tpk.All(x => x != null))
            keySource = tpk!;
        else throw new QuerithmException("compareKey", "Choose the key columns: neither side has a primary key to match rows by.");
        var keyPairs = keySource.Select(name => pairs.FirstOrDefault(x => string.Equals(x.Source, name, StringComparison.OrdinalIgnoreCase))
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
            src.Compare.PadsTrailingSpaces || tgt.Compare.PadsTrailingSpaces, options, src.Compare.EmptyTextIsNull || tgt.Compare.EmptyTextIsNull);
        if (plan.EmptyIsNull) notes.Add("An empty string and NULL count as one value: Oracle stores '' as NULL.");
        var exec = executions.OpenStream("-- data compare");
        var state = new State(Ulid.New().ToString(), src, tgt, keyPairs, valuePairs, plan, exec);
        Hook();
        _compares[state.Id] = state;
        foreach (var old in _compares.Values.OrderByDescending(x => x.At).Skip(Keep).ToList()) Evict(old);
        // A side's tab closed while the compare was being set up: its close found nothing to stop.
        if (src.Session.Closed || tgt.Session.Closed) Evict(state);
        _ = Task.Run(() => RunAsync(state));
        return new DataCompareStart { CompareId = state.Id, ExecutionId = exec.IdText, Key = keyPairs, Columns = valuePairs, Notes = notes.ToArray() };
    }

    /// <summary>SELECT of one side: every column as the grid's text form, ordered by the key in the compare's order.</summary>
    static string SelectSql(Resolved r, ColumnPair[] key, ColumnPair[] values, bool source)
    {
        var q = r.Edit;
        string Expr(string col) => r.Table != null ? q.Quote(col) : $"q.{q.Quote(col)}";
        string Name(ColumnPair c) => source ? c.Source : c.Target;
        string Type(string col) => r.Columns.First(c => string.Equals(c.Name, col, StringComparison.OrdinalIgnoreCase)).Type;
        // Phase D1: a dynamic column (SQLite) is read with its storage class, so the merge and the sync script keep it.
        string Value(string col) => r.Compare.KindOf(Type(col)) == ValueKind.Dynamic ? r.Compare.TaggedValueText(Expr(col)) : q.ValueText(Expr(col), Type(col));
        var list = key.Concat(values).Select((c, i) => $"{Value(Name(c))} AS {q.Quote($"c{i}")}");
        var order = key.Select(c => r.Compare.OrderExpression(Expr(Name(c)), r.Compare.KindOf(Type(Name(c)))));
        var (prefix, body) = r.Table != null ? ("", "") : r.Compare.DerivedQuery(r.Query!);
        var from = r.Table != null ? $"{q.Quote(r.Schema!)}.{q.Quote(r.Table)}" : $"(\n{body}\n) q";
        return $"{prefix}SELECT {string.Join(", ", list)} FROM {from} ORDER BY {string.Join(", ", order)}";
    }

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
        try
        {
            await executions.StreamFrameAsync(st.Exec, FrameKind.Schema, ResultSetEncoder.ToIpc(schema, null), ct).ConfigureAwait(false);
            var srcSql = SelectSql(st.Source, st.Key, st.Columns, true);
            var tgtSql = SelectSql(st.Target, st.Key, st.Columns, false);
            // Both readers stay open while the merge pulls from them: two connections, each streaming in key order. Each side
            // proves its key in its own read's snapshot before its first row (Phase D1), so a refused key ends the compare
            // before any difference is shown.
            PhysicalConnection? sourceConn = null;
            var oneTab = st.Source.Session == st.Target.Session && st.Source.Session.SessionOwned;
            var targetRows = Channel(st.Target, tgtSql, ct, (c, t) => ProveAsync(st, false, c, t), oneTab ? () => sourceConn : null);
            await ReadAsync(st.Source.Session, st.Source.Database, st.Source.Compare, srcSql, async (r, c) =>
            {
                await using var tgt = targetRows.GetAsyncEnumerator(c);
                await using var src = Rows(r, c).GetAsyncEnumerator(c);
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
            }, ct, (c, t) => ProveAsync(st, true, c, t), c => sourceConn = c).ConfigureAwait(false);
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
            log.LogInformation("Data compare {Id} failed: {Message}", st.Id, st.Error);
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
        var mine = source ? st.Plan.SourceKeyKinds : st.Plan.TargetKeyKinds;
        var partner = source ? st.Plan.TargetKeyKinds : st.Plan.SourceKeyKinds;
        var columns = st.Key.Select(k => source ? k.Source : k.Target).ToArray();
        var wantClasses = mine.Where((k, i) => k == ValueKind.Dynamic && partner[i] != ValueKind.Dynamic).Any();
        var (prefix, body) = r.Table != null ? ((string?)null, (string?)null) : r.Compare.DerivedQuery(r.Query!);
        var proof = await r.Compare.ProveKeyAsync(c, new KeyProofRequest(r.Schema, r.Table, prefix, body, columns, wantClasses), ct).ConfigureAwait(false);
        if (proof == null) return;
        var role = source ? "source" : "target";
        if (proof.Refusal != null) throw new QuerithmException("compareKey", $"The {role}'s key cannot match rows exactly: {proof.Refusal}");
        if (!wantClasses) return;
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
    async IAsyncEnumerable<string?[]> Channel(Resolved r, string sql, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct,
        Func<DbConnection, CancellationToken, Task>? prove = null, Func<PhysicalConnection?>? shared = null)
    {
        // Phase D1: the source's connection when both sides are one tab's (it stays the source's to release).
        var (conn, release) = shared?.Invoke() is { } one
            ? (one, () => Task.CompletedTask)
            : await BorrowForReadAsync(r.Session, r.Database, ct, target: true).ConfigureAwait(false);
        var tx = new ReadTransaction();
        try
        {
            await using var cmd = conn.Db.CreateCommand();
            cmd.CommandText = sql;
            cmd.CommandTimeout = r.Session.Provider.Traits.FixedCommandTimeoutS ?? 0;
            await using var stop = ct.Register(() => { try { r.Session.Provider.Cancel(cmd); } catch { /* best effort: the token stops the read too */ } });
            await using var reader = await ExecuteSnapshotReadAsync(r.Session.Provider, conn.Db, r.Compare, cmd, tx, ct, prove).ConfigureAwait(false);
            await foreach (var row in Rows(reader, ct).ConfigureAwait(false)) yield return row;
        }
        finally
        {
            await EndReadAsync(r.Session.Provider, conn.Db, tx).ConfigureAwait(false);
            await release().ConfigureAwait(false);
        }
    }

    static async IAsyncEnumerable<string?[]> Rows(DbDataReader r, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var n = r.FieldCount;
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            var row = new string?[n];
            for (var i = 0; i < n; i++) row[i] = await r.IsDBNullAsync(i, ct).ConfigureAwait(false) ? null : r.GetString(i);
            yield return row;
        }
    }

    // ---------------------------------------------------------------------------------------------- diff frames

    static Dictionary<string, string> Meta(params (string Key, string Value)[] items) => items.ToDictionary(x => x.Key, x => x.Value);

    /// <summary>diff (≠ + −), hidden _diff_kind (u8) and _diff_mask (bitmap over compared columns), keys, then each column as source / target.</summary>
    static Schema DiffSchema(State st)
    {
        string TypeOf(Resolved r, string name) => r.Columns.First(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)).Type;
        var fields = new List<Field>
        {
            new("diff", StringType.Default, false, Meta(("q:typeName", "diff"), ("q:ordinal", "0"))),
            new("_diff_kind", UInt8Type.Default, false, Meta(("q:hidden", "1"))),
            new("_diff_mask", BinaryType.Default, false, Meta(("q:hidden", "1"))),
        };
        var ordinal = 1;
        foreach (var k in st.Key)
            fields.Add(new Field(k.Source, StringType.Default, true, Meta(("q:typeName", TypeOf(st.Source, k.Source)), ("q:ordinal", (ordinal++).ToString()), ("q:pk", "1"), ("q:diffKey", "1"))));
        for (var i = 0; i < st.Columns.Length; i++)
        {
            var c = st.Columns[i];
            fields.Add(new Field(c.Source, StringType.Default, true, Meta(("q:typeName", TypeOf(st.Source, c.Source)), ("q:ordinal", (ordinal++).ToString()), ("q:diffBit", i.ToString()), ("q:diffSide", "source"))));
            fields.Add(new Field($"{c.Source}__target", StringType.Default, true, Meta(("q:typeName", TypeOf(st.Target, c.Target)), ("q:ordinal", (ordinal++).ToString()), ("q:diffBit", i.ToString()), ("q:diffSide", "target"))));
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
        void Add(StringArray.Builder b, string? v) { if (v == null) b.AppendNull(); else b.Append(v); }
        // A dynamic (SQLite) value is shown without its storage-class tag, as the grid shows it.
        static string? Shown(string? v, ValueKind kind) => kind == ValueKind.Dynamic ? StorageValue.Display(v) : v;
        var p = st.Plan;
        foreach (var d in rows)
        {
            kindText.Append(d.Kind switch { DiffKind.Different => "≠", DiffKind.SourceOnly => "+ source", _ => "− target" });
            kind.Append((byte)d.Kind);
            mask.Append(d.Mask.AsSpan());
            var keyRow = d.Source ?? d.Target!;
            var keyKinds = d.Source != null ? p.SourceKeyKinds : p.TargetKeyKinds;
            for (var i = 0; i < keys.Length; i++) Add(keys[i], Shown(keyRow[i], keyKinds[i]));
            for (var i = 0; i < values.Length; i++)
            {
                Add(values[i].Item1, Shown(d.Source?[st.Key.Length + i], p.SourceKinds[i]));
                Add(values[i].Item2, Shown(d.Target?[st.Key.Length + i], p.TargetKinds[i]));
            }
        }
        var arrays = new List<IArrowArray> { kindText.Build(), kind.Build(), mask.Build() };
        arrays.AddRange(keys.Select(k => (IArrowArray)k.Build()));
        foreach (var (s, t) in values) { arrays.Add(s.Build()); arrays.Add(t.Build()); }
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
        st.Stop();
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
        st.Stop();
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
        var col = t.Columns.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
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
            var skipped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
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
        header.Append("-- One transaction: if any statement fails, nothing is changed.\n\n");
        CheckSize(header.Length + (statements == 0 ? "-- Nothing to change.\n".Length : begin.Length + commit.Length + 2));
        var sql = statements == 0 ? header + "-- Nothing to change.\n" : $"{header}{begin}\n{body}{commit}\n";
        return new DataSyncSqlResult { Sql = sql, Statements = statements, Rows = rows, Notes = notes.ToArray() };
    }
}
