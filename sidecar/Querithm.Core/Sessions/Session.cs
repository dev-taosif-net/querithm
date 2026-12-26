using System.Collections.Immutable;
using Querithm.Contract;
using Querithm.Contract.Providers;

namespace Querithm.Core.Sessions;

/// <summary>One query tab's session: bound to (profile, database), borrows connections per execution (§6).</summary>
public sealed class Session(string id, Profile profile, IDbProvider provider, string? database)
{
    public string Id { get; } = id;
    public Profile Profile { get; } = profile;
    public IDbProvider Provider { get; } = provider;
    public string? Database { get; set; } = database;

    /// <summary>
    /// A run of this tab may have changed what table names mean (<see cref="IDbProvider.ChangesNames"/>). Beside the mark on the
    /// connection it ran on: a table that gave its name to a view has done so on every connection, and the tab's next run may
    /// get another one before the metadata is read again.
    /// </summary>
    internal bool NamesChanged { get; set; }

    /// <summary>
    /// The table names that statements of the open transaction moved from one table to another (<see cref="IDbProvider.MovesTables"/>):
    /// a ROLLBACK moves them back. Written by a run and by the transaction buttons under <see cref="ExecLock"/>, and set to none by whoever finds
    /// the transaction ended (<see cref="SessionManager.TransactionEnded"/>), which may hold no lock: a list is never changed, only replaced.
    /// </summary>
    internal ImmutableList<TableMoves> MovedInTransaction { get => _movedInTransaction; set => _movedInTransaction = value; }
    volatile ImmutableList<TableMoves> _movedInTransaction = [];

    /// <summary>
    /// Read and written under the same lock as the deferred refresh (<see cref="DeferIfInTransaction"/>): a transaction
    /// that ends while DDL defers its read either sees the deferral or is seen by it (G#5, completion audit follow-up).
    /// </summary>
    public TxState TxState
    {
        get { lock (_deferredDatabases) return _txState; }
        set { lock (_deferredDatabases) _txState = value; }
    }

    TxState _txState = TxState.None;
    public long? TxStartedAt { get; set; }
    /// <summary>Held while a transaction is open or a Trace is running. Never shared.</summary>
    public PhysicalConnection? Pinned { get; set; }

    /// <summary>
    /// The pinned connection for a read of Querithm's own; null where there is none, or where a setting of the tab makes the server pass over
    /// statements there (SQL Server: SET NOEXEC, SHOWPLAN_XML …). The question about the transaction got no answer on that one
    /// (<see cref="TxState.Unknown"/>), and a read would get none either: an object that exists would read as missing. A connection of the pool has the answer,
    /// or waits for the lock of a transaction that is open here after all, until the read's deadline. A session-owned connection is the only one there is.
    /// </summary>
    internal PhysicalConnection? PinnedForReads => !SessionOwned && Pinned is { SkipsStatements: true } && TxState == TxState.Unknown ? null : Pinned;
    public bool TracePinned { get; set; }
    public bool Connected { get; set; }
    public string? ServerVersion { get; set; }
    public ProductInfo? Product { get; set; }
    public int? Spid { get; set; }
    public string? ActiveExecutionId { get; set; }
    /// <summary>Under the deferral lock like <see cref="TxState"/>: <see cref="DeferIfInTransaction"/> reads it there (Gemini review 2026-11-26).</summary>
    public bool Closed
    {
        get { lock (_deferredDatabases) return _closed; }
        set { lock (_deferredDatabases) _closed = value; }
    }

    bool _closed;
    /// <summary>
    /// Phase D4: server output (Oracle DBMS_OUTPUT) is read back after each batch. Set by the run option or a script's
    /// <c>SET SERVEROUTPUT</c>; applied to whichever connection the next run borrows.
    /// </summary>
    public bool ServerOutput { get; set; }

    /// <summary>
    /// Phase D0d: the session opens one connection of its own on first use and keeps it (pinned) until it closes — file
    /// and memory databases. Nothing else borrows it; helpers take <see cref="ExecLock"/> to use it.
    /// </summary>
    public bool SessionOwned { get; init; }
    /// <summary>An in-memory database: its data and objects exist only on this session's connection.</summary>
    public bool InMemory { get; init; }
    /// <summary>The in-memory database went with its connection; a fresh, empty one is never opened in its place.</summary>
    public bool MemoryLost { get; set; }
    /// <summary>
    /// A COMMIT on this session was stopped or lost its connection, so whether it committed is unknown: the next COMMIT that
    /// finds no transaction says so instead of reporting success. Cleared by BEGIN and by a COMMIT / ROLLBACK that ran.
    /// </summary>
    public bool CommitOutcomeUnknown { get; set; }
    /// <summary>A metadata refresh was asked for while this session's transaction was open: it runs once the transaction ends.</summary>
    public bool RefreshDeferred
    {
        get { lock (_deferredDatabases) return _refreshDeferred; }
    }

    bool _refreshDeferred;

    /// <summary>Also the lock of <see cref="TxState"/> and <see cref="RefreshDeferred"/>; nothing else is taken inside it.</summary>
    readonly HashSet<string> _deferredDatabases = new(StringComparer.Ordinal);

    /// <summary>
    /// Defers a metadata refresh of <paramref name="databases"/> (besides <see cref="Database"/>, read when the transaction
    /// ends) while a transaction is open, in one step with the transaction-state check: false when none is open (or the
    /// session closed) — the caller reads now. Before (G#5), the check, the deferral and the end's look at the flag were
    /// separate unlocked reads and writes: a COMMIT landing between them could leave the refresh deferred for good.
    /// </summary>
    public bool DeferIfInTransaction(IEnumerable<string> databases)
    {
        lock (_deferredDatabases)
        {
            if (_txState == TxState.None || _closed) return false;
            foreach (var db in databases) _deferredDatabases.Add(db);
            _refreshDeferred = true;
            return true;
        }
    }

    /// <summary>
    /// The deferred refresh, taken at once (the transaction ended): the databases it covers besides <see cref="Database"/>,
    /// or null when nothing was deferred.
    /// </summary>
    public string[]? TakeDeferral()
    {
        lock (_deferredDatabases)
        {
            if (!_refreshDeferred) return null;
            _refreshDeferred = false;
            var list = _deferredDatabases.ToArray();
            _deferredDatabases.Clear();
            return list;
        }
    }

    /// <summary>A refresh of <paramref name="database"/> is deferred until this session's transaction ends (G#6: after a USE, not only its current database).</summary>
    public bool DefersRefreshOf(string database)
    {
        lock (_deferredDatabases) return _refreshDeferred && (_deferredDatabases.Contains(database) || string.Equals(Database, database, StringComparison.Ordinal));
    }

    int _lostTransactions;
    /// <summary>
    /// How many open transactions of this tab ended without being asked to (its connection broke, the server rolled it back
    /// on a cancel or an error). A run that had to wait for the tab compares it with the count when it was sent: what was
    /// meant for that transaction must not run, and commit on its own, after it is gone. A run sent later is not concerned.
    /// </summary>
    internal int LostTransactions => Volatile.Read(ref _lostTransactions);
    internal void TransactionLost() => Interlocked.Increment(ref _lostTransactions);

    int _transactionInDoubt;
    /// <summary>
    /// A read of Querithm's own on the pinned connection ended in a way that may have ended the open transaction, and a run of the tab
    /// may have the tab by then, so that the read cannot ask. The next run to end says what became of it (<see cref="LostToRead"/>), and a
    /// COMMIT with the button asks the server first.
    /// </summary>
    internal void DoubtTransaction() => Volatile.Write(ref _transactionInDoubt, 1);
    internal bool TransactionInDoubt => Volatile.Read(ref _transactionInDoubt) == 1;
    /// <summary>A transaction was found open, or begins: the doubt is not, or no longer, about that one.</summary>
    internal bool SettleTransactionDoubt() => Interlocked.Exchange(ref _transactionInDoubt, 0) == 1;
    /// <summary>
    /// For a run that went well, after the state was read at its end: the transaction it was sent into is gone, and such a read may have
    /// taken it. Counts as lost, so that the runs behind it are refused. Not where the run's own text ends a transaction.
    /// </summary>
    internal bool LostToRead(bool endedByRun)
    {
        if (TxState != TxState.None || !SettleTransactionDoubt() || endedByRun) return false;
        TransactionLost();
        return true;
    }

    /// <summary>One execution at a time per session; later ones queue (§7).</summary>
    public SemaphoreSlim ExecLock { get; } = new(1, 1);
    /// <summary>Cancelled when the session starts closing: helpers waiting for or holding its lease stop (Phase D0d).</summary>
    internal CancellationTokenSource Closing { get; } = new();

    public SessionState State() => new()
    {
        SessionId = Id,
        ProfileId = Profile.Id,
        Database = Database,
        TxState = TxState,
        TxStartedAt = TxStartedAt,
        Busy = ActiveExecutionId != null,
        Spid = Spid,
        Connected = Connected,
        Pinned = Pinned != null,
        ServerVersion = ServerVersion,
        Product = Product,
        ActiveExecutionId = ActiveExecutionId,
    };
}
