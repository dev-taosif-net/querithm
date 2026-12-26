using System.Data;
using System.Data.Common;
using Microsoft.Extensions.Logging;
using Querithm.Contract;
using Querithm.Contract.Providers;

namespace Querithm.Core.Sessions;

/// <summary>
/// Where a pooled connection is in its life (ARCHITECTURE §6 "Physical connection lifecycle"). Exactly one owner at a
/// time: the pool (Idle), one borrower (Probing, Leased — a pinned connection is Leased by its session), or nobody
/// (Discarded, terminal). Transitions are compare-and-swap, so a second Return or Discard of the same lease is a no-op.
/// </summary>
public enum ConnLifecycle { Probing, Leased, Idle, Discarded }

public sealed class PhysicalConnection(DbConnection db, Pool pool)
{
    int _state = (int)ConnLifecycle.Probing;

    public DbConnection Db { get; } = db;
    public Pool Pool { get; } = pool;
    public long LastUsedMs { get; set; } = Time.NowMs();
    public bool IsOpen => !_gone && Db.State == ConnectionState.Open;

    volatile bool _gone;
    /// <summary>
    /// Whether it is still open after an error on it. When the error says that it is gone, it counts as closed from here on, although the
    /// driver closes it a moment later (<see cref="IDbProvider.ConnectionGone"/>). Every error of a connection somebody keeps goes through here.
    /// </summary>
    internal bool OpenAfter(Exception ex)
    {
        if (Pool.Provider.ConnectionGone(ex)) _gone = true;
        return IsOpen;
    }
    public ConnLifecycle State => (ConnLifecycle)Volatile.Read(ref _state);

    /// <summary>The session leasing (or pinning) this connection; display only (monitor badges), never used for ownership.</summary>
    public string? LeasedBy { get; set; }

    /// <summary>What a borrower without a session uses it for (metadata, data compare, trace control); display only.</summary>
    public string? Purpose { get; set; }

    /// <summary>A run on it may have changed what table names mean there (<see cref="Contract.Providers.IDbProvider.ChangesNames"/>); it stays set, as the state does, until the connection is closed or reset.</summary>
    internal bool NamesChanged { get; set; }

    /// <summary>A run on it may have turned on transactions that open by themselves (<see cref="Contract.Providers.TableMoves.Implicit"/>); it stays set, as the setting does, until the connection is closed or reset.</summary>
    internal bool OpensTransactions { get; set; }

    /// <summary>A run on it may have told the server to pass over statements (<see cref="Contract.Providers.TableMoves.Skips"/>); it stays set until the connection is closed or reset.</summary>
    internal bool SkipsStatements { get; set; }

    /// <summary>
    /// The tab whose runs may have left settings, temporary tables or locks on it (ARCHITECTURE §6 rule 8); null = it is as it was
    /// opened. Only that tab gets it as it is: anybody else after a reset, or a new one in its place.
    /// </summary>
    internal string? StateOf { get; private set; }

    /// <summary>What <see cref="StateOf"/>'s runs left: <see cref="SessionTrace.None"/> exactly while that is null.</summary>
    internal SessionTrace Left { get; private set; }

    /// <summary>A run of <paramref name="tab"/> is about to be sent that leaves <paramref name="trace"/>. Called by whoever holds the lease.</summary>
    internal void WillLeave(string tab, SessionTrace trace)
    {
        if (trace == SessionTrace.None) return;
        if (StateOf == tab && Left >= trace) return;
        StateOf = tab;
        Left = trace;
    }

    /// <summary>
    /// Querithm sets options on it around a run of <paramref name="tab"/>: it counts as changed until they are off again and <see cref="TookOff"/>
    /// gets what this returns. A run cut short in between leaves it so.
    /// </summary>
    internal (string? Tab, SessionTrace Left) PutsOn(string tab)
    {
        var was = (StateOf, Left);
        WillLeave(tab, SessionTrace.Perhaps);
        return was;
    }

    /// <summary>The options of <see cref="PutsOn"/> are off again: what earlier runs left still counts, as before.</summary>
    internal void TookOff((string? Tab, SessionTrace Left) was) => (StateOf, Left) = was;

    /// <summary>It is as it was opened again (<see cref="IDbProvider.ResetAsync"/>), so what earlier runs may have changed is no more.</summary>
    internal void WasReset()
    {
        StateOf = null;
        Left = SessionTrace.None;
        NamesChanged = OpensTransactions = SkipsStatements = false;
    }

    /// <summary>The database this connection was asked to open in; null = none was named, so the server chose (<see cref="OpenedIn"/>).</summary>
    internal string? OpenedFor { get; init; }

    /// <summary>Where the server put it right after opening, when none was named; null = in no database (MySQL without a default).</summary>
    internal string? OpenedIn { get; init; }

    internal bool Move(ConnLifecycle from, ConnLifecycle to) =>
        Interlocked.CompareExchange(ref _state, (int)to, (int)from) == (int)from;

    /// <summary>Any live state → Discarded; true only for the caller that made the move.</summary>
    internal bool MoveToDiscarded()
    {
        while (true)
        {
            var s = Volatile.Read(ref _state);
            if (s == (int)ConnLifecycle.Discarded) return false;
            if (Interlocked.CompareExchange(ref _state, (int)ConnLifecycle.Discarded, s) == s) return true;
        }
    }
}

/// <summary>
/// Physical connections for one profile (or profile+database on PostgreSQL), max 8 (§6).
/// Driver pooling is off; this pool keeps connections open so database context and spid are stable.
/// The lock guards bookkeeping only (idle list, waiters, slot count); no database I/O ever runs under it.
/// </summary>
public sealed class Pool(string key, Profile profile, IDbProvider provider, string? database, Func<string?, CancellationToken, Task<DbConnection>> open, int max, ILogger log,
    Func<DbConnection, bool>? transportAlive = null, Func<PhysicalConnection, CancellationToken, Task>? onReuse = null)
{
    readonly object _gate = new();
    readonly List<PhysicalConnection> _idle = [];
    readonly LinkedList<TaskCompletionSource<Grant>> _waiters = new();
    /// <summary>Slots in use: every connection that is Probing, Leased or Idle, plus opens in flight and slots granted to waiters.</summary>
    int _total;
    bool _closed;

    /// <summary>What a queued borrower receives: a connection handed over by Return, or a freed slot (Conn null) to open into.</summary>
    readonly record struct Grant(PhysicalConnection? Conn);

    public string Key { get; } = key;

    /// <summary>Test seam: runs right after a queued borrower wakes up, before it looks at its token.</summary>
    internal Action? AfterWaiterWoken { get; set; }

    /// <summary>Test seam: makes the source that ends a queued wait after maxQueueWait (a timer outside tests).</summary>
    internal Func<TimeSpan, CancellationTokenSource> QueueLimit { get; set; } = q => new CancellationTokenSource(q);

    /// <summary>Test seam: true while the current thread holds the bookkeeping lock.</summary>
    internal bool LockHeldByCurrentThread => System.Threading.Monitor.IsEntered(_gate);

    public Profile Profile { get; } = profile;
    public IDbProvider Provider { get; } = provider;
    public string? Database { get; } = database;
    public string? ServerVersion { get; private set; }
    public int Total { get { lock (_gate) return _total; } }
    public int IdleCount { get { lock (_gate) return _idle.Count; } }
    public int WaiterCount { get { lock (_gate) return _waiters.Count; } }

    /// <summary>Raised (outside the lock) after a physical connection was opened, before anyone borrows it.</summary>
    public event Action<PhysicalConnection>? Opened;

    /// <summary>
    /// Borrow a connection set to <paramref name="db"/> (SQL Server switches with ChangeDatabase). <paramref name="maxQueueWait"/>
    /// bounds only the wait for a full pool (then "poolBusy" and the waiter is removed); opening a connection keeps its own timeout.
    /// </summary>
    public Task<PhysicalConnection> BorrowAsync(string? db, Action? onQueued, CancellationToken ct, string? purpose = null, TimeSpan? maxQueueWait = null) =>
        BorrowAsync(db, asOpened: false, tab: null, onQueued, ct, purpose, maxQueueWait);

    /// <summary>
    /// A tab's borrow. A tab that names no database (and whose pool and profile name none) runs where the server puts a new
    /// connection, so it only gets one that was opened with none and is still there (<see cref="AsOpened"/>): any other idle
    /// connection may stand in the database another tab switched it to, and an unqualified write would go there
    /// (docs/plans/cassandra.md D4). A helper that names none (the blocking check) does not care and uses
    /// <see cref="BorrowAsync(string?, Action?, CancellationToken, string?, TimeSpan?)"/>. <paramref name="tab"/>: the session that
    /// may have the connection its own runs left something on (<see cref="PhysicalConnection.StateOf"/>); null for a helper's read.
    /// </summary>
    internal Task<PhysicalConnection> BorrowForTabAsync(string? db, Action? onQueued, CancellationToken ct, string? tab = null)
    {
        db ??= Database ?? Profile.DatabaseDefault;
        return BorrowAsync(db, asOpened: db == null, tab, onQueued, ct, null, null);
    }

    /// <summary>
    /// True for a connection a tab without a database may run on: opened with none, and still where it was right after that.
    /// Where the server does not report a USE (TiDB) the driver cannot tell the second: the server is asked before the tab gets
    /// it (<see cref="ProbeAsync"/>). Reads no more than the driver's own memory, so it may run under the lock.
    /// </summary>
    bool AsOpened(PhysicalConnection c) =>
        c.OpenedFor == null && (Provider.Traits.DatabaseNotReported || StandsWhereOpened(c, Provider.CurrentDatabase(c.Db)));

    static bool StandsWhereOpened(PhysicalConnection c, string? database) => string.Equals(database, c.OpenedIn, StringComparison.Ordinal);

    /// <summary>
    /// Takes the idle connection that suits the borrow best, and says whether it must be replaced first. Null with room in the
    /// pool for one more, or with nothing idle. Runs under the lock. In this order (§6 rule 8): the one that holds what this tab's
    /// own runs left; one that is as it was opened; one a reset is likely to cost nobody anything; then a new one, so that an
    /// open tab keeps its settings; and in a full pool the one unused longest.
    /// </summary>
    PhysicalConnection? TakeIdle(string? db, bool asOpened, string? tab, out bool replace)
    {
        replace = false;
        if (_idle.Count == 0) return null;
        var i = tab == null ? -1 : _idle.FindLastIndex(c => c.StateOf == tab && (!asOpened || AsOpened(c)));
        if (i < 0) i = Suiting(db, asOpened, SessionTrace.None);
        if (i < 0) i = Suiting(db, asOpened, SessionTrace.Perhaps);
        if (i < 0)
        {
            if (_total < max) return null; // room for a new one: the others keep theirs
            i = 0;
            replace = asOpened && !AsOpened(_idle[0]);
        }
        var conn = _idle[i];
        _idle.RemoveAt(i);
        conn.Move(ConnLifecycle.Idle, ConnLifecycle.Probing);
        return conn;
    }

    /// <summary>The idle connection, among those with <paramref name="left"/> on them, whose database suits the borrow best; -1 = none does.</summary>
    int Suiting(string? db, bool asOpened, SessionTrace left)
    {
        if (asOpened) return _idle.FindLastIndex(c => c.Left == left && AsOpened(c));
        var i = db == null ? -1 : _idle.FindIndex(c => c.Left == left && string.Equals(Provider.CurrentDatabase(c.Db), db, StringComparison.Ordinal));
        // One that has to be switched: rather not one a tab without a database could still use, which would then sign in again.
        if (i < 0 && db != null) i = _idle.FindLastIndex(c => c.Left == left && !AsOpened(c));
        return i >= 0 ? i : _idle.FindLastIndex(c => c.Left == left);
    }

    async Task<PhysicalConnection> BorrowAsync(string? db, bool asOpened, string? tab, Action? onQueued, CancellationToken ct, string? purpose, TimeSpan? maxQueueWait)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            PhysicalConnection? conn;
            var replace = false;
            TaskCompletionSource<Grant>? waiter = null;
            var create = false;
            lock (_gate)
            {
                if (_closed) throw Closed();
                conn = TakeIdle(db, asOpened, tab, out replace);
                if (conn == null)
                {
                    if (_total < max)
                    {
                        _total++;
                        create = true;
                    }
                    else
                    {
                        waiter = new TaskCompletionSource<Grant>(TaskCreationOptions.RunContinuationsAsynchronously);
                        _waiters.AddLast(waiter);
                    }
                }
            }

            if (waiter != null)
            {
                onQueued?.Invoke();
                Grant grant;
                using var queueLimit = maxQueueWait is { } q ? QueueLimit(q) : null;
                using var linked = queueLimit != null ? CancellationTokenSource.CreateLinkedTokenSource(ct, queueLimit.Token) : null;
                var wct = linked?.Token ?? ct;
                try
                {
                    await using (wct.Register(() => { lock (_gate) _waiters.Remove(waiter); waiter.TrySetCanceled(wct); }))
                        grant = await waiter.Task.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (queueLimit?.IsCancellationRequested == true && !ct.IsCancellationRequested)
                {
                    throw new QuerithmException("poolBusy", "Every connection of this server is in use.");
                }
                AfterWaiterWoken?.Invoke();
                if (wct.IsCancellationRequested)
                {
                    // Granted, then cancelled before resuming: pass the connection or the slot on, never drop it.
                    if (grant.Conn != null) Return(grant.Conn);
                    else ReleaseSlot();
                    if (!ct.IsCancellationRequested) throw new QuerithmException("poolBusy", "Every connection of this server is in use.");
                    ct.ThrowIfCancellationRequested();
                }
                if (grant.Conn == null) create = true; // a freed slot is now ours: open into it
                else
                {
                    conn = grant.Conn;
                    conn.Move(ConnLifecycle.Leased, ConnLifecycle.Probing);
                    replace = asOpened && !AsOpened(conn); // Return hands over what came back, whatever database it is in
                }
            }

            // What another tab's runs left goes before anybody else gets the connection; where it cannot be undone, the connection does.
            var reset = false;
            if (conn is { StateOf: { } left } && left != tab && !replace)
            {
                reset = await TryResetAsync(conn, ct).ConfigureAwait(false);
                replace = !reset;
            }

            if (replace)
            {
                if (!conn!.MoveToDiscarded()) continue; // somebody else closed it, and its slot is free again
                var closing = CloseAsync(conn);
                try { await closing.WaitAsync(ct).ConfigureAwait(false); }
                catch
                {
                    // Cancelled while the old one closes: the borrower goes now, the slot follows once the close has ended.
                    _ = ReleaseSlotAfterAsync(closing);
                    throw;
                }
                create = true; // its slot is ours: open into it
            }

            if (create)
            {
                try
                {
                    var openFor = db ?? Database ?? Profile.DatabaseDefault;
                    var c = await open(openFor, ct).ConfigureAwait(false);
                    ServerVersion ??= Provider.ServerVersion(c);
                    conn = new PhysicalConnection(c, this) { OpenedFor = openFor, OpenedIn = openFor == null ? Provider.CurrentDatabase(c) : null };
                }
                catch
                {
                    ReleaseSlot();
                    throw;
                }
                Opened?.Invoke(conn);
            }

            if (await ProbeAsync(conn!, db, asOpened, create, reset, ct).ConfigureAwait(false) is { } ready)
            {
                ready.Purpose = purpose;
                return ready;
            }
        }
    }

    /// <summary>A connection whose SSH tunnel closed is dead even if the driver has not noticed yet.</summary>
    bool Alive(PhysicalConnection conn) => conn.IsOpen && transportAlive?.Invoke(conn.Db) != false;

    /// <summary>
    /// How long the server may take to answer a reset (<see cref="TryResetAsync"/>) or the question whether it is still there
    /// (<see cref="ProbeAsync"/>) before the connection is closed instead. Settable for tests.
    /// </summary>
    internal TimeSpan AnswerLimit { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// When a connection of this pool was last found lost: what took it (the network, a restart) may have taken the others, so one that has
    /// not been used since is asked before anybody gets it. Otherwise only one idle for 30 s is (§6 rule 6).
    /// </summary>
    long _lostAtMs = long.MinValue;

    internal void Doubt() => Volatile.Write(ref _lostAtMs, Time.NowMs());

    /// <summary>A connection of this pool was found lost, or closed under a run that did not stop, or its server did not answer in time.</summary>
    internal event Action? Lost;

    void FoundLost()
    {
        Doubt();
        Lost?.Invoke();
    }

    /// <summary>Asks the server whether the connection still stands, for at most <see cref="AnswerLimit"/>, whatever the driver makes of its token.</summary>
    async Task ValidateAsync(PhysicalConnection conn, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(AnswerLimit);
        var asked = Provider.ValidateAsync(conn.Db, limit.Token);
        try { await asked.WaitAsync(limit.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            _ = asked.ContinueWith(t => _ = t.Exception, TaskScheduler.Default); // observed, never awaited past the limit
            if (!ct.IsCancellationRequested)
            {
                FoundLost();
                throw new TimeoutException($"no answer in {AnswerLimit.TotalSeconds:0} s");
            }
            // The borrower goes at once. While the question is still on the connection nobody else may have it: it is closed behind them.
            if (!asked.IsCompleted) _ = DiscardAsync(conn);
            throw;
        }
        catch (Exception ex)
        {
            // The simplest question there is was refused: SqlClient says why at once and closes the connection a moment later.
            // Not where a Cancel stopped it, which SqlClient reports as an error too. A closed one is noticed where it is discarded.
            if (conn.OpenAfter(ex) && !ct.IsCancellationRequested) FoundLost();
            throw;
        }
    }

    /// <summary>
    /// Undoes what earlier runs left on a connection only the caller sees (<see cref="IDbProvider.ResetAsync"/>). False = it still
    /// holds that, or nobody knows: it must be closed. It never carries an open transaction here: such a connection is pinned to
    /// its tab, or was closed when it came back (<see cref="ReturnAsync"/>).
    /// </summary>
    async Task<bool> TryResetAsync(PhysicalConnection conn, CancellationToken ct = default)
    {
        if (!Alive(conn))
        {
            FoundLost();
            return false;
        }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(AnswerLimit);
        // Awaited no longer than the limit, whatever the driver makes of the token.
        Task<bool>? reset = null;
        try
        {
            reset = Provider.ResetAsync(conn.Db, limit.Token);
            var undone = await reset.WaitAsync(limit.Token).ConfigureAwait(false);
            if (!conn.IsOpen) FoundLost();
            else if (undone) conn.WasReset();
            return undone && conn.IsOpen;
        }
        catch (Exception ex)
        {
            _ = reset?.ContinueWith(t => _ = t.Exception, TaskScheduler.Default); // observed, never awaited past the limit
            if (ct.IsCancellationRequested)
            {
                // The borrower goes at once; the connection, with nobody knowing how far the reset came, is closed behind it.
                _ = DiscardAsync(conn);
                throw;
            }
            log.LogInformation("Pool {Key}: a used connection could not be reset and is closed ({Message})", Key, ex.Message);
            if (!conn.IsOpen || limit.IsCancellationRequested) FoundLost();
            return false;
        }
    }

    /// <summary>
    /// Resets, or closes, the idle connections that hold what a tab's runs surely left, where <paramref name="closed"/> says that the tab
    /// is gone: a table it locked must not wait for the next borrower, who resets whatever else there is. Each is bounded by <see cref="AnswerLimit"/> and
    /// <see cref="CloseLimit"/>; a borrower meanwhile finds the connection back in the pool, or its slot.
    /// </summary>
    internal async Task SettleAsync(Func<string, bool> closed)
    {
        List<PhysicalConnection> left;
        lock (_gate)
        {
            left = _idle.FindAll(c => c is { Left: SessionTrace.Kept, StateOf: { } tab } && closed(tab));
            foreach (var c in left)
            {
                _idle.Remove(c);
                c.Move(ConnLifecycle.Idle, ConnLifecycle.Probing);
            }
        }
        await Task.WhenAll(left.Select(async c =>
        {
            if (!await TryResetAsync(c).ConfigureAwait(false)) await DiscardAsync(c).ConfigureAwait(false);
            else if (c.Move(ConnLifecycle.Probing, ConnLifecycle.Leased)) Return(c);
        })).ConfigureAwait(false);
    }

    /// <summary>
    /// The Probing step: transport check, staleness validation (§6 rule 6) and database switch, on a connection no other
    /// borrower can see. Returns it Leased, or null after discarding it (the caller loops for another). <paramref name="reset"/>:
    /// the server just answered a reset on it, which also read where it stands.
    /// </summary>
    async Task<PhysicalConnection?> ProbeAsync(PhysicalConnection conn, string? db, bool asOpened, bool fresh, bool reset, CancellationToken ct)
    {
        // A Cancel does not wait for a close (<see cref="CloseLimit"/>): that goes on, and frees the slot when it ends.
        if (!Alive(conn))
        {
            await DiscardAsync(conn).WaitAsync(ct).ConfigureAwait(false);
            return null;
        }
        try
        {
            if (!fresh)
            {
                try
                {
                    if (!reset && (Time.NowMs() - conn.LastUsedMs > 30_000 || conn.LastUsedMs <= Volatile.Read(ref _lostAtMs))) await ValidateAsync(conn, ct).ConfigureAwait(false);
                    // The driver may have reconnected underneath (SqlClient resiliency): the identity is read again then.
                    if (onReuse != null) await onReuse(conn, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.LogInformation("Pool {Key}: stale connection dropped ({Message})", Key, ex.Message);
                    conn.OpenAfter(ex);
                    await DiscardAsync(conn).WaitAsync(ct).ConfigureAwait(false);
                    return null;
                }
            }
            // Where the server does not report a USE, the driver's word is worth nothing on a connection somebody had before: a tab ran in
            // the database another one had switched to (TiDB, 2026-12-16). So it is asked, or told, unless a reset just did.
            var unsure = !fresh && !reset && Provider.Traits.DatabaseNotReported;
            if (asOpened && !fresh && !StandsWhereOpened(conn, unsure ? await Provider.ReadDatabaseAsync(conn.Db, ct).ConfigureAwait(false) : Provider.CurrentDatabase(conn.Db)))
            {
                await DiscardAsync(conn).WaitAsync(ct).ConfigureAwait(false);
                return null;
            }
            if (db != null && !Provider.DatabaseScopedConnections && (unsure ||
                !string.Equals(Provider.CurrentDatabase(conn.Db), db, StringComparison.Ordinal)))
                await Provider.ChangeDatabaseAsync(conn.Db, db, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Cancelled or failed while probing: an open connection goes back for the next borrower, a broken one is dropped.
            conn.OpenAfter(ex);
            if (conn.Move(ConnLifecycle.Probing, ConnLifecycle.Leased)) Return(conn);
            throw;
        }
        conn.LastUsedMs = Time.NowMs();
        return conn.Move(ConnLifecycle.Probing, ConnLifecycle.Leased) ? conn : null;
    }

    volatile bool _retired;

    /// <summary>Set when the profile changed or was deleted, or the empty pool was pruned: returned connections are closed, not reused.</summary>
    public bool Retired { get => _retired; private set => _retired = value; }

    /// <summary>
    /// L5: retires the pool when it holds nothing — no connection (idle, leased or opening) and no waiter — so the sweep
    /// can drop it from the manager's list. A borrower that took the pool just before still gets a connection; that
    /// connection is closed when returned (it counts in the slots, so the pool cannot be retired while it is out, and
    /// <see cref="Return"/> sees the flag) instead of idling in a pool nobody sweeps.
    /// </summary>
    internal bool TryRetireIfEmpty()
    {
        lock (_gate)
        {
            if (_retired || _total != 0 || _waiters.Count != 0) return false;
            _retired = true;
            return true;
        }
    }

    /// <summary>Leased → Idle (or straight to the next waiter). Anything else — a second return, a discarded connection — is ignored.</summary>
    public void Return(PhysicalConnection conn)
    {
        if (conn.State != ConnLifecycle.Leased) { log.LogDebug("Pool {Key}: ignored return of a {State} connection", Key, conn.State); return; }
        conn.LeasedBy = null;
        conn.Purpose = null;
        if (!conn.IsOpen || Retired) { _ = DiscardAsync(conn); return; }
        conn.LastUsedMs = Time.NowMs();
        lock (_gate)
        {
            if (conn.State != ConnLifecycle.Leased) return;
            if (!_closed)
            {
                while (_waiters.First is { } node)
                {
                    _waiters.RemoveFirst();
                    if (node.Value.TrySetResult(new Grant(conn))) return; // stays Leased: the waiter owns it now
                }
                conn.Move(ConnLifecycle.Leased, ConnLifecycle.Idle);
                _idle.Add(conn);
                return;
            }
        }
        _ = DiscardAsync(conn); // CloseAllAsync came between: nobody looks at this pool's idle connections any more
    }

    /// <summary>
    /// Leased → Idle after reading the connection's transaction state (Phase D0b): a connection a helper (metadata, compare,
    /// scripting) leaves in an open or unknown transaction — or whose state cannot be read — is discarded, never pooled, so
    /// the next borrower never runs inside someone else's transaction. The read runs outside the lock.
    /// </summary>
    public async Task ReturnAsync(PhysicalConnection conn, CancellationToken ct = default)
    {
        if (conn.State != ConnLifecycle.Leased) { log.LogDebug("Pool {Key}: ignored return of a {State} connection", Key, conn.State); return; }
        if (!conn.IsOpen || Retired) { await DiscardAsync(conn).ConfigureAwait(false); return; }
        TxState state;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(5));
            state = await Provider.Transactions.StateAsync(conn.Db, limit.Token).ConfigureAwait(false);
            // The driver may have reconnected under the helper: until its new identity is known, nobody may kill anything (§6 rule 7).
            if (state == TxState.None && onReuse != null) await onReuse(conn, limit.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            log.LogInformation("Pool {Key}: transaction state or identity unreadable on return, connection dropped ({Message})", Key, ex.Message);
            conn.OpenAfter(ex);
            state = TxState.Unknown;
        }
        if (state != TxState.None)
        {
            if (state == TxState.Open) log.LogWarning("Pool {Key}: a connection came back inside an open transaction; it was closed (the server rolls back)", Key);
            await DiscardAsync(conn).ConfigureAwait(false);
            return;
        }
        Return(conn);
    }

    /// <summary>
    /// How long <see cref="DiscardAsync"/> waits for a connection's close (No unbounded waits, CLAUDE.md §4). A close is
    /// normally milliseconds; Npgsql's close of a connection whose COPY never answered can block (the bounded abort of
    /// <c>PostgresImport</c> ends in a discard), and the run awaiting it holds the tab's ExecLock. Settable for tests.
    /// </summary>
    internal TimeSpan CloseLimit { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Closes the connection and frees its slot, exactly once however often it is called. The close is awaited at most
    /// <see cref="CloseLimit"/>: past that it goes on by itself (its error observed), and the slot is freed anyway.
    /// </summary>
    public async Task DiscardAsync(PhysicalConnection conn)
    {
        if (!conn.MoveToDiscarded()) return;
        lock (_gate) _idle.Remove(conn);
        conn.LeasedBy = null;
        if (!conn.IsOpen) FoundLost();
        await CloseAsync(conn).ConfigureAwait(false);
        ReleaseSlot();
    }

    /// <summary>Closes a connection the caller moved to Discarded, waiting at most <see cref="CloseLimit"/>; never throws. The slot stays the caller's.</summary>
    async Task CloseAsync(PhysicalConnection conn)
    {
        // On a task of its own: SqlClient, Oracle and DuckDB close synchronously inside DisposeAsync, so the wait below could
        // not start before such a close returned.
        var closing = Task.Run(async () => await conn.Db.DisposeAsync().ConfigureAwait(false));
        try { await closing.WaitAsync(CloseLimit).ConfigureAwait(false); }
        catch (TimeoutException)
        {
            log.LogWarning("Pool {Key}: closing a discarded connection did not finish in {Seconds:0} s; it goes on in the background", Key, CloseLimit.TotalSeconds);
            _ = closing.ContinueWith(t => _ = t.Exception, TaskScheduler.Default); // observed, never awaited past the limit
        }
        catch { /* already broken */ }
    }

    /// <summary>Frees the slot of a connection once its close has ended (bounded by <see cref="CloseLimit"/>), so the pool never holds more than its limit.</summary>
    async Task ReleaseSlotAfterAsync(Task closing)
    {
        await closing.ConfigureAwait(false);
        ReleaseSlot();
    }

    /// <summary>Hands a freed slot to the first live waiter (which opens into it), else gives it back to the pool.</summary>
    void ReleaseSlot()
    {
        lock (_gate)
        {
            while (_waiters.First is { } node)
            {
                _waiters.RemoveFirst();
                if (node.Value.TrySetResult(new Grant(null))) return; // the slot stays counted: it is the waiter's now
            }
            _total--;
        }
    }

    /// <summary>Closes connections idle longer than <paramref name="idleMs"/>.</summary>
    public async Task SweepAsync(long idleMs)
    {
        List<PhysicalConnection> stale;
        lock (_gate)
        {
            var now = Time.NowMs();
            stale = _idle.Where(c => now - c.LastUsedMs > idleMs).ToList();
            foreach (var c in stale) _idle.Remove(c);
        }
        foreach (var c in stale) await DiscardAsync(c).ConfigureAwait(false);
    }

    /// <summary>Shutdown / retirement: idle connections close now, queued borrowers fail, leased ones close when returned.</summary>
    public async Task CloseAllAsync()
    {
        Retired = true;
        List<PhysicalConnection> all;
        List<TaskCompletionSource<Grant>> waiters;
        lock (_gate)
        {
            _closed = true;
            all = [.. _idle];
            waiters = [.. _waiters];
            _waiters.Clear();
        }
        foreach (var w in waiters) w.TrySetException(Closed());
        foreach (var c in all) await DiscardAsync(c).ConfigureAwait(false);
    }

    static QuerithmException Closed() => new("poolClosed", "The connection settings changed or the app is shutting down; run the query again.");
}
