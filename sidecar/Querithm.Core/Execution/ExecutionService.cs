using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Querithm.Contract;
using Querithm.Core.Sessions;
using Querithm.Core.Store;

namespace Querithm.Core.Execution;

public sealed class Execution(Ulid id, Session? session, string sql, ExecuteOptions options)
{
    public Ulid Id { get; } = id;
    public string IdText { get; } = id.ToString();
    public Session? Session { get; } = session;
    /// <summary>The run's text; empty once the run ended (<see cref="ReleaseRunState"/>).</summary>
    public string Sql { get; private set; } = sql;
    public ExecuteOptions Options { get; private set; } = options;
    public CancellationTokenSource Cts { get; } = new();
    public volatile DbCommand? CurrentCommand;
    /// <summary>
    /// <see cref="Session.LostTransactions"/> as the run was asked for, before its text was classified or its task started: a
    /// transaction lost since then is the one it was meant for.
    /// </summary>
    internal int LostTransactionsBefore { get; init; } = session?.LostTransactions ?? 0;

    /// <summary>
    /// The provider's stops of this run's statements (TiDB: KILL QUERY on a side connection, up to 3 s + 3 s; elsewhere the
    /// driver's cancel), sent one after the other off the cancelling thread, so Cancel never waits for a round trip
    /// (Phase D7). The run waits for them (<see cref="StopsSettledAsync"/>) before its undo, commit or cleanup uses the
    /// connection, so a stop sent for a statement never reaches the next one.
    /// </summary>
    Task _stops = Task.CompletedTask;
    readonly Lock _stopGate = new();
    /// <summary>Set by <see cref="StopsSettledAsync"/>: the run's statements are over, so a stop asked for later is dropped.</summary>
    bool _stopsFenced;

    /// <summary>
    /// Queues <paramref name="stop"/> after any stop already queued; its failure is the run's to notice, not the canceller's.
    /// A stop asked for after the run fenced its stops (its undo or commit is next) is dropped: it was read for a statement
    /// that has ended, and a connection-wide stop (TiDB's KILL, SQLite's interrupt) would reach the undo or commit instead.
    /// </summary>
    internal void QueueStop(Action stop)
    {
        lock (_stopGate)
        {
            if (_stopsFenced) return;
            _stops = _stops.ContinueWith(static (_, s) => { try { ((Action)s!)(); } catch { /* best effort: the run's own token also ends it */ } },
                stop, TaskScheduler.Default);
        }
    }

    /// <summary>
    /// Fences the run's stops (none is queued after this) and waits for those queued, at most <paramref name="limit"/>; a stop
    /// past its own timeouts is not waited for longer. Called when the run's statements are over: before its undo, commit
    /// or cleanup.
    /// </summary>
    internal async Task StopsSettledAsync(TimeSpan limit)
    {
        Task stops;
        lock (_stopGate)
        {
            _stopsFenced = true;
            stops = _stops;
        }
        // A wait that timed out once is not repeated: a grid save or import settles up to three times (its driver token, the
        // tool's settle, the run's cleanup), and the stops are fenced, so nothing new can come; the run's bound stays one limit.
        if (stops.IsCompleted || Volatile.Read(ref _stopsTimedOut)) return;
        try { await stops.WaitAsync(limit).ConfigureAwait(false); }
        catch (TimeoutException) { Volatile.Write(ref _stopsTimedOut, true); /* bounded */ }
    }

    bool _stopsTimedOut;
    public ExecState State { get; set; } = ExecState.Queued;
    public TruncatedCellStore Cells { get; } = new(TruncatedCellBudget.Shared);
    public long LastTouchedMs { get; set; } = Time.NowMs();
    public long LastProgressMs { get; set; } = Time.NowMs();
    /// <summary>The run ended; its truncated values then give way first on the shared budget.</summary>
    public bool Finished
    {
        get => _finished;
        set { _finished = value; if (value) Cells.MarkEnded(); }
    }
    volatile bool _finished;
    /// <summary>What each data result set read: kept until the tab closes or re-runs, so grid edits resolve the table here.</summary>
    public ConcurrentDictionary<int, RecordedResult> Results { get; } = new();
    /// <summary>M13: the run's messages, coalesced (created on the first one; see <see cref="ExecutionService"/>.Message).</summary>
    internal MessageBatcher? Batcher;
    /// <summary>L13: the run told the user it passed <see cref="ExecutionService.MaxResultSets"/>.</summary>
    internal bool ResultSetLimitNoted;
    /// <summary>
    /// The index the next data result set gets. Kept on the run, not in a batch's locals, so a set that a failing batch
    /// started still uses up its index: the next batch (SQL Server runs on after an error) never reuses it, so two
    /// result sets never share <see cref="Results"/> or the grid's edits.
    /// </summary>
    internal int NextResultIndex;
    /// <summary>
    /// Result sets whose read-only verdict out-of-date metadata may explain (<see cref="ResultEditInfo.Rechecking"/>): decided
    /// again once the run has ended and the metadata was read again. Written by the run only.
    /// </summary>
    internal Dictionary<int, ResultTrace>? Rechecks;
    /// <summary>
    /// The database whose cached metadata an editable result set showed to be out of date in part (a column the cache does
    /// not list yet, locked as if computed): read again after the run, so the next run of the query has it right.
    /// </summary>
    internal string? StaleDatabase;
    /// <summary>What each batch of the run so far may have done to the names of tables (<see cref="Contract.Providers.IDbProvider.MovesTables"/>), those that did something.</summary>
    internal readonly RunMoves Moves = new();
    /// <summary>The results with an edit verdict, by their table's name.</summary>
    internal readonly EditableResults Editable = new();
    /// <summary>
    /// Guards <see cref="Moves"/> and the edit verdicts once the run has ended: a verdict decided again and one taken back by the end of the
    /// transaction reach the window in the order they were recorded. Nothing waits for a server under it.
    /// </summary>
    internal readonly Lock EditGate = new();
    /// <summary>The run may have a transaction open: one was before it, or its text may have begun one, and no ROLLBACK that surely ran came after that.</summary>
    internal bool MayBeInTransaction;
    /// <summary>The text of the run has a COMMIT, since such a ROLLBACK or the server's last word on the transaction.</summary>
    internal bool Commits;
    /// <summary>A batch since then may have begun or ended a transaction in a way its text does not show.</summary>
    internal bool TransactionUnsure;
    /// <summary>A run of the user's statements, which says itself what the end of the transaction does to its results.</summary>
    internal bool SettlesMoves;
    /// <summary>Errors the server reported as messages so far: SQL Server runs on after one, with one result set less.</summary>
    internal int ServerErrors;
    /// <summary>The server has begun to answer the batch that was sent: an error that is not its own came while its rows were read.</summary>
    internal bool Answering;
    /// <summary>The rows of a result set are being read.</summary>
    internal bool InRows;
    /// <summary>What <see cref="MovedNames"/> had noted before the batch was sent.</summary>
    internal long MovedSeen;
    /// <summary>When the batch was sent: by <see cref="Stopwatch"/> and by <see cref="Time.NowMs"/>.</summary>
    internal (long At, long Ms) SentAt;
    /// <summary>When the first result of the batch came: the server may have read all the others at any time since.</summary>
    internal (long At, long Ms) FirstAt;
    /// <summary>The database a name with none before it is in, as the batch was sent; asked where <see cref="MovedNames"/> needs it.</summary>
    internal string? BatchDatabase;
    /// <summary>
    /// What the server said before the run of the table names in it, the database it was asked in, and why no result of the run
    /// (from here on) is tied to a table, where that is not known. All null: no name is in doubt.
    /// </summary>
    internal string? Names, NamesDatabase, NamesRefusal;

    /// <summary>
    /// The connection the run holds, from the moment it has one until it hands it back (pool or pin); guarded by
    /// <see cref="Gate"/> so the cancel escalation never closes a connection another borrower already owns.
    /// </summary>
    internal PhysicalConnection? Connection;
    internal readonly object Gate = new();
    internal int CancelRequested;
    /// <summary>The escalation claimed the connection to close it: the run discards it, never pools it.</summary>
    bool _aborting;

    /// <summary>
    /// H8 (memory audit 2026-11-27): once the run has ended and written its history, it lets go of what only the run itself
    /// reads — the script text, its parameters and the pending edit rechecks (handed to the recheck task already). What later
    /// RPCs read stays: <see cref="Results"/> (grid edits), <see cref="Cells"/> (query.cell) and <see cref="Session"/>.
    /// </summary>
    internal void ReleaseRunState()
    {
        Sql = string.Empty;
        if (Options.Parameters != null) Options = Options with { Parameters = null };
        Rechecks = null;
        StaleDatabase = null;
    }

    internal void Hold(PhysicalConnection conn) { lock (Gate) Connection = conn; }

    /// <summary>The run hands its connection on; true when the escalation claimed it (it must be discarded, not reused).</summary>
    internal bool LetGo() { lock (Gate) { Connection = null; return _aborting; } }

    internal bool Aborting { get { lock (Gate) return _aborting; } }
    Task? _abortClose;

    /// <summary>
    /// Claims the connection the run still holds and starts <paramref name="close"/> on it (false once the run let it go).
    /// The close runs on its own task, never under the gate: a driver's Close may block, and <see cref="LetGo"/> must not.
    /// </summary>
    internal bool TryStartAbort(Func<PhysicalConnection, Task> close)
    {
        lock (Gate)
        {
            if (Connection is null) return false;
            _aborting = true;
            _abortClose = close(Connection);
            return true;
        }
    }

    /// <summary>Waits (bounded) for the escalation's close, so the run never disposes the connection while it is closing.</summary>
    internal async Task WaitAbortCloseAsync()
    {
        Task? close;
        lock (Gate) close = _abortClose;
        if (close is null) return;
        try { await close.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { /* logged by the closer; the discard goes ahead */ }
    }
}

/// <summary>
/// A result set's columns, their table origins and the edit decision made when it started streaming — replaced by the
/// decision made again on newer metadata when the first one was <see cref="ResultEditInfo.Rechecking"/>.
/// </summary>
public sealed record RecordedResult(ResultColumn[] Columns, Contract.Providers.ColumnOrigin?[]? Origins, string? ProfileId, string? Database, ResultEditInfo? Edit)
{
    /// <summary>When its rows began to come, or its batch was sent (<see cref="Contract.Providers.EngineTraits.ReadsHoldNoTable"/>), by <see cref="Stopwatch"/>, and what <see cref="MovedNames"/> had noted before its batch was sent.</summary>
    internal long ReadAt { get; init; }
    /// <summary>The same by the clock on the wall (<see cref="Time.NowMs"/>): on Linux and macOS a <see cref="Stopwatch"/> stands still while the computer sleeps.</summary>
    internal long ReadAtMs { get; init; }
    internal (long At, long Ms) FirstAt { get; init; }
    internal long Seen { get; init; }
    /// <summary>The verdict is of metadata read after the rows.</summary>
    internal bool Late { get; init; }
    /// <summary><see cref="Contract.Providers.TracedOrigins.Bare"/> and <see cref="Contract.Providers.IDbProvider.TableMark"/>.</summary>
    internal IReadOnlyDictionary<long, (string? Schema, string Name)>? Bare { get; init; }
    internal string? Mark { get; init; }
}

/// <summary>
/// How one result set's shape refusal and column origins are read from a snapshot: when it starts streaming, and once
/// more after the reader is gone when newer metadata arrived. It keeps what the provider needs for that — the reader's
/// column schema, the batch text, the connection's scope — so the second reading touches neither reader nor connection.
/// </summary>
/// <param name="scopeOf">Reads the connection's scope (<see cref="Contract.Providers.IDbProvider.OriginScope(System.Data.Common.DbConnection, IReadOnlyList{DbColumn}, string, string?, string?)"/>), once, while the reader is open.</param>
/// <param name="inDoubt">Why the names of the run are not known to be the metadata's: an editable result is refused with it.</param>
/// <param name="moves">What the run's batches do to the names of tables, which later ones still add to.</param>
/// <param name="markOf">Reads <see cref="Contract.Providers.IDbProvider.TableMark"/>, once, while the reader is open, where the rows may be a table's.</param>
internal sealed class ResultTrace(Contract.Providers.IDbProvider provider, string text, int inBatch, Func<IReadOnlyList<DbColumn>, string?> scopeOf, string? database, string? inDoubt,
    RunMoves moves, Func<IReadOnlyList<DbColumn>, string?> markOf, ILogger log)
{
    int _from = moves.Count;
    Contract.Providers.TableMoves _inBatch = Contract.Providers.TableMoves.None;

    /// <summary>Its batch has ended: <paramref name="after"/> is what the statements after this one in it did, and of the run's moves only those of later batches count.</summary>
    public void BatchEnded(Contract.Providers.TableMoves after) => (_inBatch, _from) = (after, moves.Count);

    /// <summary>
    /// The table that metadata read after the run has under <paramref name="edit"/>'s name may not be the one the rows were read
    /// from: a later statement of the run took or gave that name, or one the query uses (a synonym's, or a bare one that is found in
    /// another schema now).
    /// </summary>
    /// <returns>What moved it, or null.</returns>
    public Contract.Providers.TableMoves? MayBeAnother(ResultEditInfo edit) => moves.First(_from, _inBatch, edit.Table ?? "", text);

    IReadOnlyList<DbColumn>? _columns;
    string? _scope;
    /// <summary>What tells its tables from others of their names.</summary>
    public string? Mark { get; private set; }
    string? _blocked;

    /// <summary>The result set is not known to be the statement's whose table the trace names: refused from now on, whatever newer metadata says.</summary>
    public void Block(string why) => (_blocked, Refusal, Origins) = (why, why, Contract.Providers.TracedOrigins.None);

    /// <summary>The database whose snapshot the result set is read against (the tab's when the batch started).</summary>
    public string? Database => database;
    /// <summary>Why the statement's shape rules editing out whatever its origins say; null = no objection.</summary>
    public string? Refusal { get; private set; }
    public Contract.Providers.TracedOrigins Origins { get; private set; } = Contract.Providers.TracedOrigins.None;

    /// <summary>A statement shape whose origins cannot name the row shown (self-join, UNION): the reason, and no origins.</summary>
    public void ReadShape(SchemaSnapshot? snapshot)
    {
        Origins = Contract.Providers.TracedOrigins.None;
        if (_blocked != null) return;
        try { Refusal = provider.ResultEditRefusal(text, inBatch, snapshot); }
        catch (Exception ex) { log.LogDebug("Result shape check skipped: {Message}", ex.Message); Refusal = "the query's shape could not be checked"; }
    }

    public Contract.Providers.ColumnOrigin?[]? ReadOrigins(IReadOnlyList<DbColumn> columns, SchemaSnapshot? snapshot)
    {
        var first = _columns == null;
        if (first)
        {
            // Also for a refused shape: newer metadata may read it otherwise, when the connection is gone.
            try { _scope = scopeOf(columns); }
            catch (Exception ex) { log.LogDebug("Origin scope skipped: {Message}", ex.Message); }
        }
        _columns = columns;
        if (Refusal != null) return null;
        try { Origins = provider.ResultOrigins(columns, text, inBatch, snapshot, _scope); }
        catch (Exception ex) { log.LogDebug("Result origins skipped: {Message}", ex.Message); Origins = Contract.Providers.TracedOrigins.None; }
        if (first && (Origins.Stale || Origins.Columns?.Any(c => c != null) == true))
            try { Mark = markOf(columns); }
            catch (Exception ex) { log.LogDebug("Table mark skipped: {Error}", ex.GetType().Name); }
        // Last: a result that is not edited anyway keeps its own reason.
        if (inDoubt != null && Origins.Columns?.Any(c => c != null) == true) (Refusal, Origins) = (inDoubt, Contract.Providers.TracedOrigins.None);
        return Origins.Columns;
    }

    /// <summary>Both again, against <paramref name="snapshot"/>, for a result set whose reader is closed.</summary>
    public void ReadAgain(SchemaSnapshot? snapshot)
    {
        ReadShape(snapshot);
        if (_columns != null) ReadOrigins(_columns, snapshot);
    }
}

/// <summary>A Querithm-generated write running inside an execution (grid patch, import, sync): its connection and message sink.</summary>
public sealed class ToolContext(Execution exec, Session session, PhysicalConnection conn, Action<Severity, string> message, ILogger? log = null,
    TimeSpan? driverCancelDelay = null, TimeSpan? stopSettleLimit = null)
{
    public Execution Execution { get; } = exec;
    public Session Session { get; } = session;
    public PhysicalConnection Connection { get; } = conn;
    /// <summary>The run's cancel: check this one to tell a cancel from a failure.</summary>
    public CancellationToken Ct => Execution.Cts.Token;
    /// <summary>
    /// The token for the tool's driver calls on <see cref="Connection"/> while its statements run (Phase D7,
    /// <see cref="DriverToken"/>): the run's own, except where the driver's cancel breaks the connection (TiDB), where a
    /// cancel stops the statement through the provider first. Dispose it before the commit or undo that follows.
    /// </summary>
    public DriverToken DriverScope(bool stopThroughProvider = true) =>
        DriverToken.For(Session.Provider, Connection.Db, Ct, driverCancelDelay, stopThroughProvider);

    /// <summary>
    /// Before an undo or commit on <see cref="Connection"/>: waits for the run's stops still on their way (Cancel stops the
    /// running statement off its own thread, <see cref="Execution.QueueStop"/>), at most <see cref="DriverToken.StopWaitLimit"/>,
    /// so a stop meant for the statement never stops the undo or the commit instead.
    /// </summary>
    public Task StopsSettledAsync() => Execution.StopsSettledAsync(stopSettleLimit ?? DriverToken.StopWaitLimit);
    public void Message(Severity severity, string text) => message(severity, text);

    /// <summary>What the server said when <see cref="InTransactionAsync"/> asked it, for a tab that did not know: the write went into the user's transaction, or into one of its own.</summary>
    public TxState? TxFound { get; private set; }

    /// <summary>
    /// Whether a write runs inside the user's open transaction (under a savepoint) or in one of its own. A tab whose state
    /// is unknown is read on the connection: a BEGIN inside an open transaction would end or nest into the user's work,
    /// and a savepoint outside one protects nothing. When the server cannot tell either, nothing is written.
    /// </summary>
    public async Task<bool> InTransactionAsync(string what)
    {
        if (Session.Pinned != Connection || Session.TxState == TxState.None) return false;
        if (Session.TxState == TxState.Open) return true;
        TxState state;
        try
        {
            await using var driver = DriverScope();
            state = await driver.Run(Session.Provider.Transactions.StateAsync(Connection.Db, driver.Token)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !Ct.IsCancellationRequested) { state = TxState.Unknown; }
        if (state != TxState.Unknown) TxFound = state;
        return state switch
        {
            TxState.Open => true,
            TxState.None => false,
            _ => throw new QuerithmException("txUnknown",
                $"Querithm cannot tell whether a transaction is open on this tab's connection, so it cannot {what} safely: a transaction of its own would end or nest into yours. Commit or roll back first."),
        };
    }

    /// <summary>
    /// Closes the connection when Querithm could not undo its own uncommitted changes on it (the rollback failed or ran out
    /// of time): the server then rolls them back, so they never stay in a pooled connection or in the user's transaction.
    /// The run treats the connection as lost (an open transaction of the user's is gone with it, and the tab is told).
    /// </summary>
    public void AbandonConnection(string text)
    {
        if (!Connection.IsOpen) return; // gone already: the server rolled back, and the run reports the lost connection
        Message(Severity.Warning, text);
        Execution.TryStartAbort(c => Task.Run(() =>
        {
            try { c.Db.Close(); }
            catch (Exception ex) { log?.LogWarning("Execution {Id}: closing its connection failed: {Message}", Execution.IdText, ex.Message); }
        }));
    }
}

/// <summary>Runs executions as state machines on the thread pool (§7). The UI sends execute/cancel and reads frames.</summary>
public sealed class ExecutionService : IAsyncDisposable
{
    public const int DefaultMaxRows = 50_000;
    /// <summary>L13: result sets one run streams; a frame's result index is a u16 (§5), and 0xFFFF stays unused.</summary>
    public const int MaxResultSets = ushort.MaxValue;
    static readonly TimeSpan IdleLimit = TimeSpan.FromMinutes(10);
    static readonly TimeSpan ForgetLimit = TimeSpan.FromHours(12);

    readonly SessionManager _sessions;
    readonly IFrameSink _frames;
    readonly INotifier _notifier;
    readonly HistoryStore _history;
    readonly ILogger _log;
    readonly Contract.Providers.ISchemaSource? _schema;
    readonly ConcurrentDictionary<string, Execution> _executions = new();
    readonly Timer _watchdog;

    /// <summary>
    /// Bound on a best-effort frame write (the end of a run): the run must still end, release its session and send
    /// query.done when nobody drains the data plane. Settable for tests.
    /// </summary>
    internal TimeSpan FrameDrainLimit { get; set; } = DefaultFrameDrainLimit;

    /// <summary>
    /// 35 s: with the data plane's FrameGrace (3 s) past the shell's STALE_CONSUMER (30 s) plus a 5 s margin (§5): a run's
    /// end frame that waits behind the shell's reader, paused on another run's full queue, outlasts that pause instead of
    /// dropping the client every tab shares (it was 10 s). A shell with no reader at all still fails at once (5 s client wait).
    /// </summary>
    internal static readonly TimeSpan DefaultFrameDrainLimit = TimeSpan.FromSeconds(35);

    /// <summary>
    /// How long a cancelled run may take to stop before its connection is closed (a server that never acknowledges the
    /// driver's cancel holds the run forever at the default command timeout of 0, §16), and again before the run is
    /// reported as stuck. Settable for tests.
    /// </summary>
    internal TimeSpan CancelGrace { get; set; } = DefaultCancelGrace;

    internal static readonly TimeSpan DefaultCancelGrace = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Phase D7: how long after the user's Cancel a provider that cancels only through <see cref="Contract.Providers.IDbProvider.Cancel"/>
    /// (<see cref="Contract.Providers.EngineTraits.CancelsOnlyThroughProvider"/>) lets the driver cancel the run itself, which
    /// may cost the connection. Below <see cref="DefaultCancelGrace"/>, so the escalation's message stays the one shown last. Settable for tests.
    /// </summary>
    internal TimeSpan DriverCancelDelay { get; set; } = TimeSpan.FromSeconds(4);

    /// <summary>
    /// Raised after an execution containing DDL completes (§8 step 5), with the database the run started in (a USE in the
    /// run may have left it after DDL there, completion audit 2026-11-25, M22) and the one it ended in, read before the
    /// run let go of the tab: a queued run may move the session elsewhere before the handler runs (G#5).
    /// </summary>
    public event Action<Session, string?, string?>? DdlExecuted;

    /// <summary>A run that got a connection is ending, whatever its outcome: the text it ran (lang.check, <see cref="Metadata.SchemaCache.NoteRun"/>).</summary>
    public event Action<Session, string>? Ran;

    /// <summary>Decides whether the grid may edit a result set (set by the composition root; null = never editable).</summary>
    public Func<Session, ResultColumn[], Contract.Providers.TracedOrigins, SchemaSnapshot?, ResultEditInfo?>? Editability { get; set; }

    /// <summary>
    /// Reads a database's metadata again and completes once that is done: null, or why it could not be read (set by the
    /// composition root; null = verdicts are never decided again). A read-only verdict that out-of-date metadata may
    /// explain (<see cref="ResultEditInfo.Rechecking"/>) is decided again after it, so a table created or altered since
    /// the snapshot was read becomes editable without the user refreshing anything. The third argument is when the run
    /// ended (Stopwatch timestamp): a read that began after it covers the run, so none is queued behind it.
    /// </summary>
    public Func<Session, string, long?, CancellationToken, Task<string?>>? RefreshMetadata { get; set; }

    /// <summary>The limit on that read (§4 No Unbounded Waits); past it the first verdict stands, with the reason. Settable for tests.</summary>
    internal TimeSpan RecheckLimit { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long a verdict that stayed read-only against freshly read metadata is taken as final for the same reason on
    /// the same database, so a result no refresh can make editable (a temporary table, a table with hidden columns) does
    /// not start a metadata read on every run.
    /// </summary>
    internal TimeSpan RecheckSettle { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>Said after a reason that was checked against metadata read moments ago: refreshing again will not change it.</summary>
    internal const string CheckedFresh = " (checked against freshly read metadata)";

    readonly ConcurrentDictionary<string, long> _settled = new();
    readonly CancellationTokenSource _stopping = new();

    public ExecutionService(SessionManager sessions, IFrameSink frames, INotifier notifier, HistoryStore history, ILogger log, Contract.Providers.ISchemaSource? schema = null)
    {
        _schema = schema;
        _sessions = sessions;
        _frames = frames;
        _notifier = notifier;
        _history = history;
        _log = log;
        Guard = new QueryGuard(sessions);
        _watchdog = new Timer(_ => Watchdog(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
        // A closing tab's runs are cancelled before its connection closes: the close waits for them to let go of it.
        _sessions.SessionClosing += OnSessionClosing;
        _sessions.SessionClosed += OnSessionClosed;
        _sessions.TransactionEnded += OnTransactionEnded;
    }

    void OnSessionClosing(Session s) => CloseForSession(s.Id);

    /// <summary>Only now: a COMMIT that was on its way may still have been answered.</summary>
    void OnSessionClosed(Session s) => _movedNames.Outside(s.Id);

    public QueryExecuteResult Execute(QueryExecuteParams p)
    {
        var options = p.Options ?? new ExecuteOptions();
        // RPC input is untrusted: a negative row limit used to mean "unlimited" by accident (§7 Row fetch limits).
        if (options.MaxRows is < 0) throw QuerithmException.Invalid("The row limit must be 0 (no limit) or a positive number of rows.");
        var session = _sessions.Get(p.SessionId);
        RunOptionRules.Check(options, session.Provider.Traits);
        var lostBefore = session.LostTransactions; // before the classification: a large script takes a moment
        var classification = session.Provider.Language.Classify(p.Sql);
        // §13 rule 7: the sidecar enforces the guards, not only the UI (the same check as plan.get and debug.attach).
        if (Guard.Check(session, classification, options.ConfirmedProd, options.ConfirmedDestructive) is { } block)
            return new QueryExecuteResult { Blocked = block };

        var exec = new Execution(Ulid.New(), session, p.Sql, options) { LostTransactionsBefore = lostBefore };
        _executions[exec.IdText] = exec;
        _ = Task.Run(() => RunAsync(exec, classification));
        return new QueryExecuteResult { ExecutionId = exec.IdText };
    }

    /// <summary>The guards on caller SQL and on Querithm-generated writes (§13 rule 7).</summary>
    public QueryGuard Guard { get; }

    /// <summary>§13 rule 7 for Querithm-generated writes (see <see cref="QueryGuard.Tool"/>).</summary>
    public GuardBlock? ToolGuard(Session session, bool confirmedProd, bool confirmedDestructive, DestructiveFinding[] findings, DestructiveFinding[] destructive) =>
        Guard.Tool(session, confirmedProd, confirmedDestructive, findings, destructive);

    /// <summary>The savepoint an actual plan sets inside the user's open transaction (rolled back to and released after it).</summary>
    internal const string PlanSavepoint = "querithm_plan";

    /// <summary>
    /// plan.get (§11): the text is guarded like query.execute (refusals, Prod first run, destructive confirm), then planned
    /// as one execution on the session — queued behind a running query, ended by query.cancel and the §7 escalation, closed
    /// with query.done; the plan arrives as query.plan. An actual plan runs the statement inside a transaction that is
    /// always rolled back, or a savepoint inside the user's open transaction; an engine without savepoints refuses it there.
    /// </summary>
    public QueryExecuteResult Plan(PlanParams p)
    {
        var session = _sessions.Get(p.SessionId);
        var lostBefore = session.LostTransactions;
        var actual = p.Mode == PlanMode.Actual;
        if (actual && !p.ConfirmedRun) throw new QuerithmException("confirmRun", "An actual plan executes the query. Confirm to continue.");
        var plans = session.Provider.Plans;
        if (plans.Refusal(p.Sql, p.Mode) is { } refusal) throw new QuerithmException("unsupported", refusal);
        var classification = session.Provider.Language.Classify(p.Sql);
        if (actual)
        {
            if (classification.BeginsTransaction || classification.EndsTransaction)
                throw new QuerithmException("unsupported",
                    "An actual plan runs inside a transaction that Querithm rolls back, and this text begins or ends a transaction itself, so it would step outside it. Plan the statements without BEGIN, COMMIT or ROLLBACK.");
            if (session.TxState != TxState.None && !session.Provider.Transactions.Traits.Savepoints)
                throw new QuerithmException("unsupported", NoSavepoints(session));
        }
        if (Guard.Check(session, classification, p.ConfirmedProd, p.ConfirmedDestructive) is { } block) return new QueryExecuteResult { Blocked = block };

        var history = actual ? $"-- actual plan (the statements ran, then were rolled back)\n{p.Sql}" : p.Sql;
        var exec = new Execution(Ulid.New(), session, history, new ExecuteOptions { NoHistory = !actual }) { LostTransactionsBefore = lostBefore };
        _executions[exec.IdText] = exec;
        _ = Task.Run(async () =>
        {
            try { await RunToolCoreAsync(exec, session, ctx => PlanBodyAsync(ctx, plans, p), e => (null, e), endFrame: true).ConfigureAwait(false); }
            catch (Exception ex) { _log.LogDebug("Plan {Id} ended: {Message}", exec.IdText, ex.Message); }
        });
        return new QueryExecuteResult { ExecutionId = exec.IdText };
    }

    static string NoSavepoints(Session s) =>
        $"{s.Provider.Traits.Name} has no savepoints, so an actual plan inside your open transaction could only be undone by rolling back your own changes too. Commit or roll back first, or use the estimated plan.";

    /// <summary>The plan on the run's connection; the error text (also sent to Messages) or null.</summary>
    async Task<string?> PlanBodyAsync(ToolContext ctx, Contract.Providers.IPlanProvider plans, PlanParams p)
    {
        var db = ctx.Connection.Db;
        var tx = ctx.Session.Provider.Transactions;
        var actual = p.Mode == PlanMode.Actual;
        var savepoint = actual && ctx.Session.TxState != TxState.None;
        // Driver calls until the undo below (TiDB: a cancel stops them through the provider); disposed before the undo, which
        // a cancel must not reach. Each step checks the run's own cancel first: a stop that finds nothing running is lost.
        await using var driver = ctx.DriverScope();
        var dct = driver.Token;
        if (actual && ctx.Session.TxState == TxState.Unknown)
        {
            // Read it on the connection: a BEGIN inside an open transaction would end the user's, a savepoint outside one fails.
            try { savepoint = await tx.StateAsync(db, dct).ConfigureAwait(false) != TxState.None; }
            catch (Exception ex) when (ex is not OperationCanceledException) { savepoint = true; }
        }
        string Fail(string text)
        {
            ctx.Message(Severity.Error, text);
            return text;
        }
        string Reason(Exception ex) => ctx.Session.Provider.TranslateException(ex).FirstOrDefault()?.Message ?? ex.Message;
        PlanResult result;
        // While true the plan's transaction or savepoint may be open: whatever ends the plan from here undoes it — a cancel
        // during BEGIN or SAVEPOINT included (8a review: it skipped the undo and left the run's connection in a transaction).
        var undo = false;
        try
        {
            if (actual)
            {
                // The transaction opened while the run waited in the queue: the same refusal as at the request.
                if (savepoint && !tx.Traits.Savepoints) return Fail(NoSavepoints(ctx.Session));
                ctx.Ct.ThrowIfCancellationRequested();
                try
                {
                    if (savepoint)
                    {
                        // Set only once it exists: a rollback to a savepoint that was never made fails (on PostgreSQL it
                        // would abort the user's transaction); one cut short and left behind holds nothing.
                        await tx.SavepointAsync(db, PlanSavepoint, dct).ConfigureAwait(false);
                        undo = true;
                    }
                    else
                    {
                        undo = true; // a BEGIN cut short may still have opened one; the rollback is a no-op when it did not
                        await tx.BeginAsync(db, dct).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (!ctx.Ct.IsCancellationRequested && ex is not OperationCanceledException)
                {
                    return Fail(savepoint && tx.Traits.FailedStatementAbortsTransaction
                        ? $"Your open transaction has failed (an earlier statement raised an error) and accepts no savepoint, so nothing ran. Roll it back, then ask for the actual plan again. ({Reason(ex)})"
                        : $"Querithm could not start the {(savepoint ? "savepoint" : "transaction")} the actual plan runs in, so nothing ran. ({Reason(ex)})");
                }
            }
            try
            {
                ctx.Ct.ThrowIfCancellationRequested();
                // A cancel the provider's KILL carried out may end the analysed statement as a result, not an error (TiDB):
                // still cancelled (Run), and rolled back below.
                result = await driver.Run(plans.GetPlanAsync(db, p.Sql, p.Mode, dct)).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ctx.Ct.IsCancellationRequested && ex is not OperationCanceledException)
            {
                IReadOnlyList<Contract.Providers.ProviderMessage> messages = ex is NotSupportedException
                    ? [new Contract.Providers.ProviderMessage(Severity.Error, ex.Message)]
                    : ctx.Session.Provider.TranslateException(ex);
                foreach (var m in messages.Skip(1)) ctx.Message(Severity.Error, m.Message);
                return Fail(messages.FirstOrDefault()?.Message ?? ex.Message);
            }
        }
        finally
        {
            await driver.DisposeAsync().ConfigureAwait(false);
            if (undo)
            {
                await ctx.StopsSettledAsync().ConfigureAwait(false);
                await UndoPlanAsync(ctx, savepoint).ConfigureAwait(false);
            }
        }
        FlushMessages(ctx.Execution);
        _notifier.Notify("query.plan", new QueryPlanEvent { ExecutionId = ctx.Execution.IdText, BatchIndex = 0, Plan = result.Plan, Raw = result.Raw });
        return null;
    }

    /// <summary>The query timeout by name when the driver's own text does not give a reason (D4 S07).</summary>
    internal static string TimeoutText(Session session, Exception ex)
    {
        var timeout = session.Provider.Traits.FixedCommandTimeoutS ?? session.Profile.CommandTimeoutS ?? 0;
        return ex is OperationCanceledException && timeout > 0
            ? $"The statement ran longer than the query timeout ({timeout} s) and was stopped. Raise the timeout in the connection's settings, or set it to 0 for none."
            : ex.Message;
    }

    /// <summary>
    /// Rolls an actual plan back (to its savepoint inside the user's transaction) within <see cref="Contract.Providers.Cleanup.Limit"/>.
    /// When that fails the connection is closed instead — the server then rolls back — so the plan's changes never stay
    /// in a pooled connection or in the user's transaction; the tab is told through the lost-connection path.
    /// </summary>
    async Task UndoPlanAsync(ToolContext ctx, bool savepoint)
    {
        var db = ctx.Connection.Db;
        var tx = ctx.Session.Provider.Transactions;
        using var limit = Contract.Providers.Cleanup.Start();
        try
        {
            if (savepoint)
            {
                await tx.RollbackToSavepointAsync(db, PlanSavepoint, limit.Token).ConfigureAwait(false);
                await tx.ReleaseSavepointAsync(db, PlanSavepoint, limit.Token).ConfigureAwait(false);
            }
            else await tx.RollbackAsync(db, limit.Token).ConfigureAwait(false);
            return;
        }
        catch (Exception ex) { _log.LogWarning("Execution {Id}: rolling back the actual plan failed: {Message}", ctx.Execution.IdText, ex.Message); }
        ctx.AbandonConnection("Querithm could not roll back the actual plan, so it closed the connection: the server rolls its changes back.");
    }

    /// <summary>§7: a write whose answer never came, in the user's words. Exact text (tests, docs).</summary>
    public const string WriteOutcomeUnknown = "The write may or may not have been applied. Check before running it again.";

    /// <summary>The same for a statement whose text does not show whether it writes (EXEC, CALL, DO, a block).</summary>
    public const string MayWriteOutcomeUnknown = "If this statement writes, its changes may or may not have been applied. Check before running it again.";

    /// <summary>§7: the server answered the statement and never said that the cancel stopped it: "Cancelled" alone would read as "nothing was done".</summary>
    public const string WriteAnsweredCancel = "The cancel may have come after this statement was done, so its changes may have been made. Check before running it again.";

    /// <summary>The same for a statement whose text does not show whether it writes.</summary>
    public const string MayWriteAnsweredCancel = "The cancel may have come after this statement was done: if it writes, its changes may have been made. Check before running it again.";

    /// <summary>§7: the server ended the session in one statement of a batch, and its error says nothing of those before it.</summary>
    public const string BatchEndedPartway =
        "The server ended this batch part-way: what it had committed by then stays (outside a transaction, each statement that had finished). Check before running it again.";

    /// <summary>§7: rows no rollback takes back (MySQL's MyISAM, MEMORY and other tables without transactions).</summary>
    public static string NotRolledBack(IEnumerable<string> tables) =>
        $"What this run wrote to {string.Join(", ", tables)} was not rolled back: a table with that storage engine has no transactions. Check it before running this again.";

    /// <summary>§7: nothing was open and no statement failed, but the tab's own connection is gone, and what it held with it.</summary>
    public const string KeptConnectionLost =
        "This tab's connection was lost after the last statement had ended. Temporary tables and settings made on it are gone; the next run opens a new one.";

    /// <summary>§7: the connection went because its SSH tunnel did. Exact text (tests, docs).</summary>
    public const string TunnelClosed = "The SSH tunnel closed. The next run opens it again.";
    /// <summary>The same where the next run is refused: the profile was edited (which closes its tunnels) or its credentials are gone.</summary>
    public const string TunnelClosedReconnect = "The SSH tunnel closed. Reconnect the tab to open it again.";

    /// <summary>What to say of the SSH tunnel under a connection: null while it is up, or there is none.</summary>
    internal string? TunnelLost(Session session, DbConnection db) =>
        _sessions.TransportAlive(db) ? null : _sessions.MayReconnect(session) ? TunnelClosed : TunnelClosedReconnect;

    /// <summary>Added when the statement would also have committed the transaction that was open (DDL on MySQL and Oracle).</summary>
    public const string AlsoCommitsOutcomeUnknown =
        "This statement also commits the open transaction, so whether the work done in it before was committed is unknown: the server may have rolled it back. Check the data before running that work again.";

    async Task RunAsync(Execution exec, Classification classification)
    {
        var session = exec.Session!;
        var ct = exec.Cts.Token;
        var sw = Stopwatch.StartNew();
        var statistics = new StatisticsCollector();
        long? affected = null;
        var truncatedAny = false;
        var hadError = false;
        ErrorInfo? firstError = null;
        Exception? told = null; // the failure whose messages the run has already sent
        var batchIndex = 0;
        var unasked = new List<string>(); // batches after which nothing was asked, for the statement that read their row count
        var batches = classification.Batches;
        var lineOffset = (exec.Options.LineOffset ?? 1) - 1;
        var maxRows = exec.Options.MaxRows ?? DefaultMaxRows;
        PhysicalConnection? conn = null;
        var borrowed = false;
        var lockTaken = false;
        string? startDatabase = null;
        var txWasOpen = false;
        var stopSafe = false;
        // M10: the run is Cancelled only when the cancel stopped work still to do — requested while a statement was still
        // running (even one the driver then returns normally) or before a later one. Once the last statement completed (or
        // the run stopped at an error), a cancel that lands in the remaining steps changes nothing the server did.
        var workDone = false;
        var cancelled = false;
        var txBefore = TxState.None;
        var progress = new RunProgress();
        // The connection's loss was told of, and what it means for the tab's own transaction (null: nothing to say).
        var lossTold = false;
        // The engine itself told what became of the statement that ran last; and that message, where it came after all that a run shows of a flood.
        var outcomeSaid = false;
        ServerMessage? outcomeUntold = null;
        var tunnelTold = false;
        string? transactionGone = null, rowsKept = null;
        var beginsItself = false; // autocommit may be off since an earlier run on the connection
        RunCatalog? catalog = null;
        CutRun.Reading? reading = null;

        // What the run's text says of what it did up to there; read on from the last time it was asked.
        Contract.Providers.BatchEffect ReadRun(RunCut at)
        {
            try { return (reading ??= new CutRun.Reading(session.Provider.Language, exec.Sql, txBefore, beginsItself, (catalog ??= NamesOf(conn)).Names)).Up(at); }
            catch (Exception readEx)
            {
                _log.LogWarning("Execution {Id}: reading what the run may have written failed: {Error}", exec.IdText, readEx.GetType().Name); // its text may quote the statement
                reading = null;
                return CutRun.Unreadable();
            }
        }

        // A run that waits was sent into the transaction this run's text leaves open, if it does.
        bool LeavesOpen(bool beginsItself)
        {
            var whole = new Contract.Providers.BatchEffect(inTransaction: false, beginsItself: beginsItself);
            try { session.Provider.Language.ReadEffect(exec.Sql, whole); }
            catch (Exception readEx)
            {
                _log.LogWarning("Execution {Id}: reading whether the run leaves a transaction open failed: {Error}", exec.IdText, readEx.GetType().Name);
                return true;
            }
            return whole.EndsInTransaction;
        }

        RunCatalog NamesOf(PhysicalConnection? c)
        {
            string? now = null;
            try { now = c == null ? null : session.Provider.CurrentDatabase(c.Db); } catch { /* a dead connection may not say */ }
            return new RunCatalog(d => SafeSnapshot(session, d), startDatabase, now ?? session.Database ?? session.Profile.DatabaseDefault);
        }

        // One batch on its own, whatever transaction it was in; null when it cannot be read.
        Contract.Providers.BatchEffect? ReadBatch(string text)
        {
            var effect = new Contract.Providers.BatchEffect(inTransaction: true, orNot: true) { Catalog = (catalog ??= NamesOf(conn)).Names };
            try { session.Provider.Language.ReadEffect(text, effect); }
            catch (Exception readEx)
            {
                _log.LogWarning("Execution {Id}: reading what a batch may have written failed: {Error}", exec.IdText, readEx.GetType().Name);
                return null;
            }
            return effect;
        }

        void Tell(string text) =>
            Message(exec, new ServerMessage { ExecutionId = exec.IdText, Severity = Severity.Warning, Message = text, BatchIndex = Math.Clamp(batchIndex, 0, Math.Max(0, batches.Length - 1)), Ts = Time.NowMs() }, server: false);

        // Cancelled, and the statement had its answer: it may be done.
        void TellAnswered(string text)
        {
            if (outcomeSaid) return;
            var wrote = ReadBatch(text)?.Wrote;
            if (wrote == Contract.Providers.WriteEffect.Write) Tell(WriteAnsweredCancel);
            else if (wrote == Contract.Providers.WriteEffect.Possible && !exec.InRows) Tell(MayWriteAnsweredCancel); // a query stopped among its rows is not done
        }

        // After the error itself is reported: what of the run may stand although it failed, or its connection went (§7).
        void TellOutcome(Exception? ex, bool closed = false)
        {
            if (conn == null) return;
            if (ex != null) conn.OpenAfter(ex); // a dead connection is lost now, not when its state says so
            if (outcomeUntold is { } untold) BatcherOf(exec).AddDropped(untold);
            outcomeUntold = null;
            if (lossTold) return;
            var at = progress.Cut();
            var cut = at.Batch;
            var lost = closed || !conn.IsOpen || exec.Aborting;
            lossTold = lost;
            if (lost && session.InMemory) return; // the database is gone with its connection, and the run says so
            // Asked apart from `lost`: an HTTP connection (ClickHouse) stays open when its socket goes.
            if (!tunnelTold && TunnelLost(session, conn.Db) is { } closed_)
            {
                tunnelTold = true;
                Tell(closed_);
            }
            // The rows a write returned could not be sent to the window, or the driver could not read them: that says nothing
            // about the write (and the error asks for the query to be run again).
            var undelivered = cut != null && (ex is DataPlaneUnavailableException or DataPlaneBrokenException or FrameTooLargeException
                || (exec.Answering && !lost && ex is not (null or DbException or OperationCanceledException or QuerithmException) && !session.Provider.OutcomeKnown(ex)));
            var unknown = cut != null && (undelivered || (ex != null && session.Provider.OutcomeUnknown(ex)) || (lost && (ex == null || !session.Provider.OutcomeKnown(ex))));
            if (!unknown && !lost)
            {
                if (cut == null || !ct.IsCancellationRequested) return;
                var stopped = exec.Sql.Substring(cut.StartOffset, cut.Length);
                if (exec.Answering && !SaidByServer(ex)) TellAnswered(stopped); // the driver gave up by itself, with the answer there
                // The server stopped the statement and took its rows back, except where its table has no transactions.
                else if ((catalog ??= NamesOf(conn)).AnyKeepsRows && ReadBatch(stopped) is { KeptRowsHere: { Count: > 0 } kept }) Tell(NotRolledBack(kept));
                return;
            }
            var effect = ReadRun(at);
            var commits = effect.CommitsEarlierWork || effect.AlsoCommitsEarlierWork;
            if (undelivered && !lost)
            {
                // The server is there and the tab reads its transaction state next: only the write itself is in doubt here.
                if (commits || effect.Lasting != Contract.Providers.WriteEffect.None)
                    Tell(commits || effect.Lasting == Contract.Providers.WriteEffect.Write ? WriteOutcomeUnknown : MayWriteOutcomeUnknown);
                return;
            }
            if (unknown && commits) session.CommitOutcomeUnknown = true; // as after the Commit button: a second COMMIT never reads as this one
            (var said, transactionGone) = CutRun.Tell(effect, unknown, lost);
            foreach (var text in said) Tell(text);
            if (lost && effect.KeptRows.Count > 0) rowsKept = NotRolledBack(effect.KeptRows);
            // A transaction this run began is not the tab's pinned one yet: its end is told here, the other's below.
            if (session.Pinned == conn) return;
            if (transactionGone != null) Tell(transactionGone);
            if (rowsKept != null) Tell(rowsKept);
        }

        try
        {
            if (!session.ExecLock.Wait(0))
            {
                _notifier.Notify("query.queued", new QueryQueuedEvent { ExecutionId = exec.IdText, SessionId = session.Id });
                await session.ExecLock.WaitAsync(ct).ConfigureAwait(false);
            }
            lockTaken = true;
            if (session.LostTransactions != exec.LostTransactionsBefore) throw TransactionLostWhileQueued();
            session.ActiveExecutionId = exec.IdText;
            exec.State = ExecState.Running;
            if (classification.HasDdl) Unsettle(session);
            _notifier.Notify("query.started", new QueryStartedEvent { ExecutionId = exec.IdText, SessionId = session.Id, BatchCount = batches.Length, StartedAt = Time.NowMs() });
            _notifier.Notify("session.stateChanged", session.State());
            _log.LogInformation("Execution {Id} started on session {Session} ({Batches} batch(es))", exec.IdText, session.Id, batches.Length);

            (conn, borrowed) = await _sessions.AcquireAsync(session, () =>
                _notifier.Notify("query.queued", new QueryQueuedEvent { ExecutionId = exec.IdText, SessionId = session.Id }), ct, exec.Sql).ConfigureAwait(false);
            // After the connection: the first one learns the database (none configured) or the server's spelling of it, and
            // a refresh of the name before that missed it or kept a second snapshot under the other case (review 2026-11-26).
            startDatabase = session.Database;
            exec.Hold(conn);
            txBefore = session.TxState;
            txWasOpen = session.TxState == TxState.Open;
            beginsItself = conn.OpensTransactions;
            // P2: only a session known to hold no transaction (Unknown may be one: a cancelled commit, a failed state read)
            // and no pinned connection.
            stopSafe = session.TxState == TxState.None && session.Pinned == null;
            if (session.TxState == TxState.None) session.MovedInTransaction = [];
            exec.MayBeInTransaction = session.TxState != TxState.None || conn.OpensTransactions;
            if (session.TxState == TxState.None) _movedNames.SeenBy(session.Id, inTransaction: false, began: null); // with autocommit off its first statement begins one
            exec.SettlesMoves = true;
            session.Spid = await session.Provider.GetSpidAsync(conn.Db, ct).ConfigureAwait(false);

            await AskNamesAsync(exec, session, conn, batches, ct).ConfigureAwait(false);
            if (batches.Length > 0 && session.Provider.ReadsEarlierRun(exec.Sql.Substring(batches[0].StartOffset, batches[0].Length)) is { } earlier)
                Message(exec, new ServerMessage { ExecutionId = exec.IdText, Severity = Severity.Warning, BatchIndex = 0, Ts = Time.NowMs(), Message = EarlierRunText(earlier) }, server: false);

            using var messages = new Listening(() => session.Provider.SubscribeMessages(conn.Db, m =>
            {
                var b = batches.Length > 0 ? batches[Math.Min(batchIndex, batches.Length - 1)] : null;
                int? editorLine = m.Line is > 0 && b != null ? b.StartLine + m.Line.Value - 1 + lineOffset : null;
                var editorColumn = editorLine != null ? EditorColumn(exec.Sql, b, m.Line, m.Column) : null;
                var first = m.Severity == Severity.Error && firstError == null;
                if (m.Severity == Severity.Error)
                {
                    hadError = true;
                    exec.ServerErrors++;
                    firstError ??= new ErrorInfo { Message = m.Message, Number = m.Number, Line = m.Line, EditorLine = editorLine, EditorColumn = editorColumn, Procedure = m.Procedure, BatchIndex = batchIndex };
                }
                if (StatisticsParser.Parse(m.Message, batchIndex) is { } stat) statistics.Add(stat);
                var message = new ServerMessage
                {
                    ExecutionId = exec.IdText, Severity = m.Severity, Message = m.Message, Line = m.Line, EditorLine = editorLine, EditorColumn = editorColumn,
                    Procedure = m.Procedure, Number = m.Number, State = m.State, Class = m.Class, BatchIndex = batchIndex, Ts = Time.NowMs(),
                };
                var taken = Message(exec, message, server: !first); // the run's first error is told also after a flood of the server's messages
                if (m.SaysOutcome) (outcomeSaid, outcomeUntold) = (true, taken ? null : message);
            }));

            var (before, after) = session.Provider.SessionOptionsSql(exec.Options);
            var asItWas = before == null ? default : conn.PutsOn(session.Id); // a run cut short may leave them on (§6 rule 8)
            if (before != null) await ExecuteNonQueryAsync(conn.Db, before, ct).ConfigureAwait(false);
            // Phase D4: server output follows the session (the run option sets it), whichever connection this run borrowed.
            if (exec.Options.ServerOutput is { } so) session.ServerOutput = so;
            var toggles = classification.ServerOutput ?? [];
            await session.Provider.SetServerOutputAsync(conn.Db, session.ServerOutput, ct).ConfigureAwait(false);
            async Task ToggleAsync(int beforeBatch)
            {
                foreach (var t in toggles)
                    if (t.BeforeBatch == beforeBatch && t.On != session.ServerOutput)
                    {
                        session.ServerOutput = t.On;
                        await session.Provider.SetServerOutputAsync(conn.Db, t.On, ct).ConfigureAwait(false);
                    }
            }
            var stopped = false;
            try
            {
                for (batchIndex = 0; batchIndex < batches.Length; batchIndex++)
                {
                    await ToggleAsync(batchIndex).ConfigureAwait(false);
                    var batch = batches[batchIndex];
                    var text = exec.Sql.Substring(batch.StartOffset, batch.Length);
                    var reps = Math.Max(1, batch.RepeatCount);
                    // P2 (performance stress 2026-11-30): a run of one batch, run once, outside any transaction, without an
                    // actual plan (it arrives as a result set after the rows) may stop a statement the row limit cut short.
                    // One batch: no earlier batch changed the session (SET IMPLICIT_TRANSACTIONS, a BEGIN) and no later one
                    // can meet a cancel that landed late. No transaction: a cancel aborts one on PostgreSQL and rolls one
                    // back on SQL Server with XACT_ABORT ON.
                    var mayStopAtLimit = batches.Length == 1 && reps == 1 && stopSafe && !classification.BeginsTransaction && !exec.Options.ActualPlan;
                    for (var rep = 0; rep < reps; rep++)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (exec.TransactionUnsure) await AskTransactionAsync(exec, session, conn, text, messages, inherited: txWasOpen, ct).ConfigureAwait(false);
                        // Reading the warnings is a statement too, and the driver does it by itself while somebody listens: not
                        // before a statement that reads this one's row count (MySQL's ROW_COUNT() was -1 there). The warnings of
                        // this one are lost then.
                        var next = rep < reps - 1 ? text : batchIndex < batches.Length - 1 ? exec.Sql.Substring(batches[batchIndex + 1].StartOffset, batches[batchIndex + 1].Length) : null;
                        var counted = next != null && session.Provider.ReadsRowCount(next);
                        try
                        {
                            if (counted) messages.Stop();
                            (outcomeSaid, outcomeUntold) = (false, null);
                            progress.Sent(batch);
                            var (rows, trunc, stoppedAtLimit, returnedRows) = await RunBatchAsync(exec, session, conn.Db, text, batchIndex, maxRows, mayStopAtLimit,
                                session.Provider.Traits.AnswerSettlesStatement ? () => progress.Answered(batch, failed: false) : null, ct).ConfigureAwait(false);
                            progress.Answered(batch, hadError || ct.IsCancellationRequested); // a stopped one may return normally, below
                            truncatedAny |= trunc;
                            if (rows >= 0) affected = (affected ?? 0) + rows;
                            // A cancel requested before the driver came back stopped the statement even when the driver
                            // returns normally (MySQL's KILL QUERY makes SELECT SLEEP(n) return 1): Cancelled, not Done. The
                            // same looks like this when the answer was faster than the cancel, so a write is named.
                            if (ct.IsCancellationRequested) TellAnswered(text);
                            ct.ThrowIfCancellationRequested();
                            if (batchIndex == batches.Length - 1 && rep == reps - 1) workDone = true;
                            if (counted) { unasked.Add(text); continue; }
                            foreach (var m in await AfterBatchAsync(session, conn.Db, text, returnedRows, ct).ConfigureAwait(false))
                            {
                                // P2: the server's own record of the stop the row limit asked for (MariaDB lists 1317 "Query
                                // execution was interrupted" in SHOW WARNINGS) is not an error of the run.
                                if (stoppedAtLimit && m.Severity == Severity.Error && !m.FailsRun) continue;
                                int? editorLine = m.Line is > 0 ? batch.StartLine + m.Line.Value - 1 + lineOffset : null;
                                var editorColumn = editorLine != null ? EditorColumn(exec.Sql, batch, m.Line, m.Column) : null;
                                var first = m.Severity == Severity.Error && m.FailsRun && firstError == null;
                                if (m.Severity == Severity.Error && m.FailsRun) // the batch's own failure only (D4 S13: not a stale SHOW WARNINGS row)
                                {
                                    hadError = true;
                                    firstError ??= new ErrorInfo { Message = m.Message, Number = m.Number, Line = m.Line, EditorLine = editorLine, EditorColumn = editorColumn, Procedure = m.Procedure, BatchIndex = batchIndex };
                                }
                                Message(exec, new ServerMessage
                                {
                                    ExecutionId = exec.IdText, Severity = m.Severity, Message = m.Message, Line = m.Line, EditorLine = editorLine, EditorColumn = editorColumn, Procedure = m.Procedure,
                                    Number = m.Number, BatchIndex = batchIndex, Ts = Time.NowMs(),
                                }, server: !first);
                            }
                            await AskAfterAsync(session, conn.Db, unasked, ct).ConfigureAwait(false);
                            progress.Answered(batch, hadError); // with the errors just read
                        }
                        // No data plane reader, or a frame it broke off: every later batch would fail the same way (or run
                        // after results the user never saw complete), so the run ends here.
                        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OperationCanceledException and not DataPlaneUnavailableException and not DataPlaneBrokenException)
                        {
                            hadError = true;
                            // Read once: a driver may close the connection a moment after it threw, and an error that was cut as one of
                            // too many server messages must not count as told then.
                            var lost = !conn.OpenAfter(ex);
                            foreach (var m in session.Provider.TranslateException(ex, text))
                            {
                                int? editorLine = m.Line is > 0 ? batch.StartLine + m.Line.Value - 1 + lineOffset : null;
                                var editorColumn = editorLine != null ? EditorColumn(exec.Sql, batch, m.Line, m.Column) : null;
                                var first = firstError == null;
                                firstError ??= new ErrorInfo { Message = m.Message, Number = m.Number, Line = m.Line, EditorLine = editorLine, EditorColumn = editorColumn, Procedure = m.Procedure, BatchIndex = batchIndex };
                                Message(exec, new ServerMessage
                                {
                                    ExecutionId = exec.IdText, Severity = Severity.Error, Message = m.Message, Line = m.Line, EditorLine = editorLine, EditorColumn = editorColumn,
                                    Procedure = m.Procedure, Number = m.Number, State = m.State, Class = m.Class, BatchIndex = batchIndex, Ts = Time.NowMs(),
                                }, server: !lost && !first); // a lost connection, and the run's first error, are told also after a flood of the server's messages
                                if (lost) told = ex;
                            }
                            TellOutcome(ex);
                            if (lost || !conn.IsOpen) throw; // connection-level failure: stop
                            // Phase D4: what the failed batch printed before it raised (Oracle DBMS_OUTPUT), shown with its error.
                            try
                            {
                                foreach (var m in await session.Provider.FailedBatchMessagesAsync(conn.Db, ct).ConfigureAwait(false))
                                    Message(exec, new ServerMessage
                                    {
                                        ExecutionId = exec.IdText, Severity = m.Severity == Severity.Error ? Severity.Warning : m.Severity, Message = m.Message,
                                        Number = m.Number, BatchIndex = batchIndex, Ts = Time.NowMs(),
                                    });
                            }
                            catch (Exception readEx) when (readEx is not OperationCanceledException)
                            {
                                _log.LogWarning("Execution {Id}: reading the failed batch's messages failed: {Message}", exec.IdText, readEx.Message);
                            }
                            stopped = session.Provider.StopOnBatchError;
                            break; // like SSMS: an error ends this batch, the next batch still runs
                        }
                        finally { messages.Start(); }
                    }
                    if (stopped)
                    {
                        if (batchIndex < batches.Length - 1)
                            Message(exec, new ServerMessage
                            {
                                ExecutionId = exec.IdText, Severity = Severity.Info, BatchIndex = batchIndex, Ts = Time.NowMs(),
                                Message = $"Execution stopped at the first error; {batches.Length - batchIndex - 1} later statement(s) were not run.",
                            }, server: false);
                        break;
                    }
                }
                if (!stopped) await ToggleAsync(batches.Length).ConfigureAwait(false); // a trailing SET SERVEROUTPUT: for the next run
                workDone = true; // every batch ran, or the run stopped at an error
            }
            finally
            {
                if (after != null && conn.IsOpen)
                    try
                    {
                        using var cleanup = Contract.Providers.Cleanup.Start();
                        await ExecuteNonQueryAsync(conn.Db, after, cleanup.Token).ConfigureAwait(false);
                        conn.TookOff(asItWas);
                    }
                    catch (Exception ex) { conn.OpenAfter(ex); /* best effort; a connection it says is gone is not kept */ }
            }
            sw.Stop(); // the statements' time, without what is read about them now
            if (conn.IsOpen) await AfterRunAsync(exec, session, conn.Db, Math.Clamp(batchIndex, 0, Math.Max(0, batches.Length - 1)), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException || ct.IsCancellationRequested)
        {
            if (workDone) { /* the cancel came after the last statement completed: the run ended as it ran (M10) */ }
            else if (ct.IsCancellationRequested) cancelled = true;
            else
            {
                // Stopped by a timeout that is not the user's cancel: work was left undone, so the run failed. A driver that
                // ends its command timeout with a bare OperationCanceledException (ODP.NET: "A task was canceled.") says
                // nothing about why, so the query timeout is named.
                hadError = true;
                var text = TimeoutText(session, ex);
                firstError ??= new ErrorInfo { Message = text, BatchIndex = batchIndex };
                Message(exec, new ServerMessage { ExecutionId = exec.IdText, Severity = Severity.Error, Message = text, BatchIndex = batchIndex, Ts = Time.NowMs() }, server: false);
            }
            TellOutcome(ex);
        }
        catch (Exception ex)
        {
            hadError = true;
            IReadOnlyList<Contract.Providers.ProviderMessage> msgs = ex is DataPlaneUnavailableException or DataPlaneBrokenException ? [] : session.Provider.TranslateException(ex);
            var first = msgs.FirstOrDefault() ?? new Contract.Providers.ProviderMessage(Severity.Error, ex.Message);
            firstError ??= new ErrorInfo { Message = first.Message, Number = first.Number, Line = first.Line, Procedure = first.Procedure, BatchIndex = batchIndex };
            if (!ReferenceEquals(ex, told)) // a lost connection's was sent with its batch: a second one stood after what TellOutcome added
                Message(exec, new ServerMessage { ExecutionId = exec.IdText, Severity = Severity.Error, Message = first.Message, Number = first.Number, BatchIndex = batchIndex, Ts = Time.NowMs() }, server: false);
            TellOutcome(ex);
        }
        finally
        {
            sw.Stop();
            var stateRead = false;
            var nothingOpen = false; // the server said so: the connection may be closed from then on (its pool retired), and nothing goes with it
            var lostToRead = false; // a read of Querithm's own ended the transaction this run was sent into: it was rolled back, by nothing in the text
            var lost = false;
            exec.State = cancelled ? ExecState.Cancelled : hadError ? ExecState.Failed : ExecState.Done;
            if (conn != null)
            {
                // A connection the cancel escalation is closing gets no more commands: it is treated as lost below.
                if (!exec.Aborting)
                try
                {
                    // The run's token may have fired: these reads have the cleanup bound instead (and the escalation still
                    // holds the connection until LetGo below). A stop still on its way is waited for first (bounded), so it
                    // never meets these reads.
                    using var cleanup = Contract.Providers.Cleanup.Start();
                    await exec.StopsSettledAsync(StopSettleLimit).ConfigureAwait(false);
                    if (conn.IsOpen)
                        try { await AskAfterAsync(session, conn.Db, unasked, cleanup.Token).ConfigureAwait(false); }
                        catch (Exception ex) { conn.OpenAfter(ex); _log.LogWarning("Asking after the run's last statements failed: {Message}", ex.Message); }
                    session.Database = session.Provider.CurrentDatabase(conn.Db) ?? session.Database;
                    // The driver may have reconnected during the run (connection resiliency): record the new identity now,
                    // so the monitor never shows this tab's connection as a foreign session (O2) — and the tab's SPID, read
                    // before the command ran, i.e. before the reconnect. If this fails, kills stay refused (HasReconnected).
                    // It runs before the transaction-state refresh, which may hand the connection back to the pool.
                    try
                    {
                        if (conn.IsOpen) await _sessions.ReidentifyAsync(conn, cleanup.Token).ConfigureAwait(false);
                        if (conn.IsOpen) session.Spid = await session.Provider.GetSpidAsync(conn.Db, cleanup.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex) { _log.LogWarning("Identifying the connection again after the run failed: {Message}", ex.Message); }
                    // Always, even when the identity read failed: a transaction the run opened must be pinned, never
                    // returned to the pool for the next borrower.
                    if (conn.IsOpen) nothingOpen = await _sessions.RefreshTxStateAsync(session, conn, cleanup.Token).ConfigureAwait(false) && session.TxState == TxState.None;
                    stateRead = conn.IsOpen;
                    // A transaction the text did not begin: the server has autocommit off by itself. The next run on the connection knows.
                    if (session.TxState == TxState.Open && txBefore == TxState.None && !classification.BeginsTransaction && !conn.OpensTransactions)
                        conn.OpensTransactions = ReadRun(progress.Cut()) is { Certain: true, MayBeOpen: false };
                    if (TransactionEndedUnder(txWasOpen, cancelled || hadError, session, conn)) session.TransactionLost();
                    // SQL Server with XACT_ABORT ON rolls the transaction back on a cancel or an error (B0 row 3). Querithm
                    // never does, but the user is told that the transaction they had open is gone.
                    if (txWasOpen && (cancelled || hadError) && (nothingOpen || conn.IsOpen) && session.TxState == TxState.None)
                        Message(exec, new ServerMessage { ExecutionId = exec.IdText, Severity = Severity.Warning, Ts = Time.NowMs(),
                            Message = "The transaction that was open before this run has ended on the server: unless this run committed it, its changes were rolled back (a cancel or an error with XACT_ABORT ON does that)." }, server: false);
                    else if (txWasOpen && nothingOpen && session.LostToRead(classification.EndsTransaction || (classification.HasDdl && session.Provider.Transactions.Traits.DdlCommitsImplicitly)))
                    {
                        lostToRead = true;
                        Message(exec, LostToRead(exec), server: false);
                    }
                }
                catch (Exception ex) { _log.LogWarning("Post-execution state check failed: {Message}", ex.Message); }
                // From here on the connection is the pool's or the session's pin — unless the escalation closed it.
                var aborted = exec.LetGo();
                if (aborted) await exec.WaitAbortCloseAsync().ConfigureAwait(false);
                var gone = aborted || !conn.IsOpen; // once, for both: what is told of a loss is told with the pin's end
                lost = gone && !nothingOpen;
                if (lost) TellOutcome(null, closed: true); // lost after the last answer, or while the state was read
                // A transaction the run began itself and lost by stopping early, or stopped before it began: a run that waits was sent into that one.
                if (!txWasOpen && (cancelled || hadError || lost) && session.TxState == TxState.None && !(lost && session.InMemory)
                    && (classification.BeginsTransaction || beginsItself || conn.OpensTransactions) && LeavesOpen(beginsItself || conn.OpensTransactions)) session.TransactionLost();
                if (gone && session.Pinned == conn)
                {
                    // Lost the pinned connection: its transaction is gone (and an in-memory database with it); tell the user.
                    var traced = session.TracePinned;
                    var said = await _sessions.ConnectionLostAsync(session, conn).ConfigureAwait(false);
                    // Kept for a live trace, with nothing open: the run ended as it should, and only this says what is gone.
                    var quiet = lost && traced && !session.InMemory && !hadError && !cancelled && transactionGone == null;
                    foreach (var text in new[] { session.InMemory ? said : quiet ? KeptConnectionLost : transactionGone, session.InMemory ? null : rowsKept })
                        if (text != null) Message(exec, new ServerMessage { ExecutionId = exec.IdText, Severity = Severity.Warning, Message = text, Ts = Time.NowMs() }, server: false);
                }
                else if (aborted) await conn.Pool.DiscardAsync(conn).ConfigureAwait(false);
                // Not pinned after a successful state read = no transaction: straight back to the pool; otherwise the pool
                // reads the state itself before reusing the connection (Phase D0b).
                else if (session.Pinned != conn) await _sessions.ReleaseAsync(session, conn, borrowed, stateRead ? TxState.None : null).ConfigureAwait(false);
                SettleMoves(exec, session, clean: !cancelled && !hadError && !lost && !lostToRead);
            }
            await WriteFrameSafe(FrameKind.EndOfExecution, exec, 0, ReadOnlyMemory<byte>.Empty).ConfigureAwait(false);

            var stats = statistics.Snapshot();
            exec.Finished = true;
            exec.LastTouchedMs = Time.NowMs();
            if (conn != null) Ran?.Invoke(session, exec.Sql);
            if (lockTaken) session.ActiveExecutionId = null; // a queued run that never ran must not clear the running one's id
            exec.Batcher?.Complete();
            _notifier.Notify("query.done", new QueryDoneEvent
            {
                ExecutionId = exec.IdText, SessionId = session.Id, State = exec.State, AffectedRows = affected, ElapsedMs = sw.Elapsed.TotalMilliseconds,
                ServerElapsedMs = stats.ServerElapsedMs, ServerCpuMs = stats.ServerCpuMs,
                Error = cancelled ? null : firstError, Truncated = truncatedAny, ResultSetCount = exec.NextResultIndex,
                Statistics = stats.Kept, StatisticsOmitted = stats.Omitted, StatisticsTotals = stats.Totals,
                StartDatabase = startDatabase, Database = session.Database, HadDdl = classification.HasDdl,
            });
            _notifier.Notify("session.stateChanged", session.State());
            var endDatabase = session.Database; // before the lock goes: the next queued run may USE another database
            if (lockTaken) session.ExecLock.Release();
            _log.LogInformation("Execution {Id} ended {State} after {Ms:0} ms", exec.IdText, exec.State, sw.Elapsed.TotalMilliseconds);

            if (!exec.Options.NoHistory)
                try
                {
                    AddHistory(session, exec.Sql, sw.Elapsed.TotalMilliseconds, affected, EnumText.Of(exec.State), firstError?.Message, exec.Options.Parameters);
                }
                catch (Exception ex) { _log.LogWarning("History write failed: {Message}", ex.Message); }
            // After the run let go of its connection and the tab's lock: a session-owned session reads its catalog on that
            // connection, and DDL of this same run is in the catalog by now.
            var ended = Stopwatch.GetTimestamp();
            // A run that started may have committed DDL before a cancel (auto-commit engines, earlier batches), so the
            // schema is read again then too; only a run that never ran (still queued when cancelled) changed nothing.
            // First, so the edit recheck below finds that read begun after the run and waits for it instead of queuing
            // a second catalog read of the same database.
            // Only a run that got a connection ran anything (review 2026-11-26: a run refused at AcquireAsync — a lost
            // in-memory database, a cancel while queued — asked for a refresh that could only fail).
            if (classification.HasDdl && lockTaken) Unsettle(session);
            if (classification.HasDdl && lockTaken && conn != null) DdlExecuted?.Invoke(session, startDatabase, endDatabase);
            if (exec.Rechecks is { Count: > 0 } || exec.StaleDatabase != null)
            {
                (int ResultIndex, ResultTrace Trace)[] pending = exec.Rechecks == null ? [] : [.. exec.Rechecks.OrderBy(r => r.Key).Select(r => (r.Key, r.Value))];
                var database = pending.Length > 0 ? pending[0].Trace.Database! : exec.StaleDatabase!;
                _ = Task.Run(() => RecheckAsync(exec, session, pending, database, ended));
            }
            exec.ReleaseRunState();
        }
    }

    /// <summary>
    /// What the provider has to say of the whole run (Cassandra's trace). The statements have ended: whatever goes wrong here is
    /// said and changes nothing else. The log gets no text of it, which may hold parts of the statement.
    /// </summary>
    async Task AfterRunAsync(Execution exec, Session session, DbConnection db, int batchIndex, CancellationToken ct)
    {
        var ended = Time.NowMs(); // the messages are about statements that end here, so the end the run shows does not come before them
        IReadOnlyList<Contract.Providers.ProviderMessage> messages;
        try { messages = await session.Provider.AfterRunMessagesAsync(db, ct).ConfigureAwait(false); }
        catch (Exception ex)
        {
            _log.LogWarning("Execution {Id}: reading the messages about the run failed ({Kind})", exec.IdText, ex.GetType().Name);
            messages = [new(Severity.Warning, "What the server recorded about this run could not be read.")];
        }
        // Asked for and bounded by the provider: a run that already sent all the messages it may still shows them.
        foreach (var m in messages)
            Message(exec, new ServerMessage
            {
                ExecutionId = exec.IdText, Severity = m.Severity == Severity.Error ? Severity.Warning : m.Severity, Message = m.Message, Number = m.Number, BatchIndex = batchIndex, Ts = ended,
            }, server: false);
    }

    /// <param name="answered">Called once the server answered the batch, where that settles it (<see cref="Contract.Providers.EngineTraits.AnswerSettlesStatement"/>).</param>
    async Task<(long Rows, bool Truncated, bool Stopped, bool ReturnedRows)> RunBatchAsync(Execution exec, Session session, DbConnection db, string text, int batchIndex,
        int maxRows, bool mayStopAtLimit, Action? answered, CancellationToken ct)
    {
        // Before the command is there: a Cancel meant for the user's statement never finds this question instead.
        string? before = null;
        try { before = session.Provider.ScopeBefore(db, text); }
        catch (Exception ex) { _log.LogDebug("Scope before the batch skipped: {Message}", Logging.LogScrubber.Scrub(ex.Message)); }
        await using var cmd = db.CreateCommand();
        cmd.CommandText = text;
        cmd.CommandTimeout = session.Provider.Traits.FixedCommandTimeoutS ?? session.Profile.CommandTimeoutS ?? 0;
        if (exec.Options.Parameters is { Length: > 0 } ps)
            foreach (var prm in ps) session.Provider.AddParameter(cmd, prm);
        session.Provider.PrepareCommand(cmd, exec.Options, maxRows);
        exec.CurrentCommand = cmd;
        exec.Answering = exec.InRows = false;
        exec.MovedSeen = session.Provider.Traits.TransactionsKeepOldTables ? _movedNames.SeenBy(session.Id, exec.MayBeInTransaction, session.TxStartedAt) : _movedNames.Now;
        exec.SentAt = (Stopwatch.GetTimestamp(), Time.NowMs());
        exec.FirstAt = default;
        if (session.Provider.Traits is { ObjectIdsAreNames: true, RunsInThisProcess: false }) exec.BatchDatabase = session.Provider.CurrentDatabase(db) ?? session.Database;
        var truncatedAny = false;
        var dataResult = 0;
        SchemaSnapshot? snapshot = null;
        string? database = null;
        // A result set of this batch that was not its statement's: no later one is known to be.
        var anotherSet = false;
        if (exec.NamesDatabase != null && exec.NamesDatabase != db.Database) exec.NamesRefusal ??= NamesMovedOn;
        // Result sets whose statement is proven by the batch's whole count (BatchResults.Firm), with their own verdicts.
        List<(int ResultIndex, ResultTrace Trace, ResultEditInfo Edit)>? counted = null;
        // The data result sets of this batch: what its later statements do to a table's name counts for them as well.
        List<(int ResultIndex, int InBatch)> read = [];
        int? expected = null;
        var errorsBefore = exec.ServerErrors;
        var ended = false;
        // Phase D7: where the driver's own cancel breaks the connection (CancelsOnlyThroughProvider, TiDB), the driver calls get
        // a token that fires only DriverCancelDelay after the user's: Cancel goes through the provider alone, and the driver's
        // cancel is the last resort for a statement that did not stop by then (the connection is then lost, as reported).
        using var late = session.Provider.Traits.CancelsOnlyThroughProvider ? new CancellationTokenSource() : null;
        var driverCt = late?.Token ?? ct;
        try
        {
            // Cancelled before anything runs: no KILL to send (it would reach an idle connection or the run's cleanup). Defensive:
            // the batch loop already stops between batches, so only a cancel in the last few instructions reaches here.
            if (late != null) ct.ThrowIfCancellationRequested();
            // Queued off the cancelling thread (Execution.QueueStop): Cancel() never waits for the provider's round trip.
            await using var reg = ct.Register(() => exec.QueueStop(() => session.Provider.Cancel(cmd)));
            // Registered after reg: a token runs its callbacks last-registered first, so the driver's delay starts at the
            // user's Cancel, not after the provider's (blocking) cancel returned.
            await using var lateReg = late != null ? ct.Register(() => { try { late.CancelAfter(DriverCancelDelay); } catch (ObjectDisposedException) { } }) : default;
            // A Cancel that came before reg existed found no command to stop: with a driver token that fires late, the
            // statement must not start at all (review 2026-12-08).
            if (late != null) ct.ThrowIfCancellationRequested();
            await using var reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess, driverCt).ConfigureAwait(false);
            answered?.Invoke();
            exec.Answering = true;
            exec.State = ExecState.Streaming;
            do
            {
                if (reader.FieldCount == 0) continue;
                if (session.Provider.IsPlanResultSet(reader))
                {
                    while (await reader.ReadAsync(driverCt).ConfigureAwait(false))
                    {
                        var xml = reader.GetString(0);
                        try
                        {
                            var plan = session.Provider.Plans.Parse(xml);
                            FlushMessages(exec);
                            _notifier.Notify("query.plan", new QueryPlanEvent { ExecutionId = exec.IdText, BatchIndex = batchIndex, Plan = plan, Raw = xml });
                        }
                        catch (Exception ex) { _log.LogWarning("Plan parse failed: {Message}", ex.Message); }
                    }
                    continue;
                }
                // L13: the data plane numbers result sets with a u16; past the limit the batch still runs (and Cancel still
                // ends it), but its further result sets are skipped, said once.
                var resultIndex = exec.NextResultIndex;
                if (resultIndex >= MaxResultSets)
                {
                    if (!exec.ResultSetLimitNoted)
                    {
                        exec.ResultSetLimitNoted = true;
                        Message(exec, new ServerMessage
                        {
                            ExecutionId = exec.IdText, Severity = Severity.Warning, BatchIndex = batchIndex, Ts = Time.NowMs(),
                            Message = $"This run returned more than {MaxResultSets:N0} result sets; the later ones were not shown (their statements still ran).",
                        }, server: false);
                    }
                    continue;
                }
                // Key markers come from cached metadata only; a missing snapshot just means no markers.
                database ??= session.Database ?? session.Profile.DatabaseDefault;
                snapshot ??= SafeSnapshot(session, database);
                var inBatch = dataResult++;
                var snap = snapshot;
                // A statement shape whose origins cannot name the row shown (self-join, UNION): no origins, and the reason.
                var trace = new ResultTrace(session.Provider, text, inBatch, columns => session.Provider.OriginScope(db, columns, text, exec.Names, before), database, exec.NamesRefusal, exec.Moves,
                    columns => session.Provider.TableMark(db, columns), _log);
                read.Add((resultIndex, inBatch));
                trace.ReadShape(snap);
                var match = SetsOf(session, text, inBatch, snap);
                if (match != null && exec.ServerErrors > errorsBefore && match.Count != 1)
                    trace.Block("a statement before it in the same batch failed, so Querithm cannot tell which statement returned these rows — run the SELECT on its own to edit them");
                else if (anotherSet)
                    trace.Block("an earlier result of the batch did not have the columns of its statement, so Querithm cannot tell which statement returned these rows — run the SELECT on its own to edit them");
                else if (match is { Firm: false, Count: null })
                    trace.Block("an earlier statement of the batch may have returned rows of its own (a trigger), and the batch's result sets cannot be counted — run the SELECT on its own to edit its rows");
                var waits = match is { Firm: false, Count: not null } ? counted ??= [] : null;
                expected = match?.Count;
                bool truncated;
                // The index is spent once the set started, even when it fails part-way: the UI may already hold its schema.
                try { truncated = await StreamResultSetAsync(exec, reader, session.Provider, resultIndex, batchIndex, maxRows, ct, trace, snap, driverCt, waits).ConfigureAwait(false); }
                finally { exec.NextResultIndex = resultIndex + 1; }
                anotherSet |= trace.Origins.AnotherSet;
                truncatedAny |= truncated;
                if (!truncated) continue;
                var stop = session.Provider.Traits.ReadsRemainingRows && mayStopAtLimit
                    ? await StopAtLimitAsync(exec, session, cmd, reader, text, snapshot, ct, driverCt).ConfigureAwait(false)
                    : LimitStop.NotTried;
                RowLimitMessage(exec, session, resultIndex, batchIndex, maxRows, stop);
                if (stop != LimitStop.NotTried) return (-1, true, stop == LimitStop.Stopped, true);
            } while (await reader.NextResultAsync(driverCt).ConfigureAwait(false));
            ended = true;
            return (reader.RecordsAffected, truncatedAny, false, dataResult > 0);
        }
        finally
        {
            exec.CurrentCommand = null;
            // A batch without rows has read none so far.
            snapshot ??= SafeSnapshot(session, session.Database ?? session.Profile.DatabaseDefault);
            if (exec.Connection is { } conn && ChangesNames(session, conn, text, snapshot))
            {
                conn.NamesChanged = session.NamesChanged = true;
                exec.NamesRefusal ??= NamesMovedOn;
            }
            if (counted != null) SettleCounted(exec, session, counted, ended && exec.ServerErrors == errorsBefore && dataResult == expected);
            TakeBack(exec, session, text, read, snapshot, ended, failed: !ended || exec.ServerErrors > errorsBefore);
        }
    }

    /// <summary>
    /// The batch has run: what it did to the names of tables. A result read before that is not edited under such a name. Where the
    /// metadata's ids are made of names, an editable verdict is taken back (<c>query.resultEdit</c>); elsewhere Apply asks the server
    /// whether the name is still the same table (<see cref="Contract.Providers.IDbProvider.AnotherTableAsync"/>), and only a verdict still to be decided (<see cref="RecheckAsync"/>) has to know. A ROLLBACK is another matter on every engine: a
    /// verdict may name the table by metadata older than the transaction, which is right again after it, and wrong for rows read inside.
    /// </summary>
    /// <param name="read">The batch's own result sets, each with its position in the batch.</param>
    /// <param name="ended">The batch was read to its end.</param>
    /// <param name="failed">It was not, or the server reported an error in it.</param>
    void TakeBack(Execution exec, Session session, string text, List<(int ResultIndex, int InBatch)> read, SchemaSnapshot? snapshot, bool ended, bool failed)
    {
        Contract.Providers.TableMoves Moves(int after)
        {
            try { return session.Provider.MovesTables(text, after, snapshot); }
            catch (Exception ex) { _log.LogDebug("Moved table names not read: {Error}", ex.GetType().Name); return Contract.Providers.TableMoves.Unknown; }
        }

        var byName = session.Provider.Traits.ObjectIdsAreNames;
        var all = Moves(-1);
        // Nothing was open before it: every statement so far was saved by itself.
        if (all.Begins && !exec.MayBeInTransaction) session.MovedInTransaction = [];
        exec.MayBeInTransaction |= all.Begins;
        exec.Commits = all.Commits || exec.Commits && !all.Begins; // the COMMIT of an earlier transaction keeps nothing of this one
        if (byName)
        {
            NoteMoved(exec, session, all);
            if (all.Settled && ended && !failed) // a COMMIT, and the run goes on
            {
                _movedNames.Ended(session.Id);
                if (!all.Begins) _movedNames.SeenBy(session.Id, inTransaction: false, began: null);
                exec.MayBeInTransaction &= all.Begins || !session.Provider.Traits.RunsInThisProcess;
            }
        }
        if (exec.Connection is { } conn)
        {
            conn.SkipsStatements |= all.Skips;
            conn.OpensTransactions = (conn.OpensTransactions || all.Implicit) && !(all.Explicit && ended && !failed && !conn.SkipsStatements);
        }
        // The error may have ended the transaction, and where the run goes on after it, the next batch may open another one: the state
        // at the end of the run then says nothing of the first.
        var broken = failed && exec.MayBeInTransaction && !session.Provider.StopOnBatchError;
        exec.TransactionUnsure |= all.Any || broken || all.Undone && all.Since == null;
        if (broken) all = all with { Undone = true };
        var back = Union(all.Undone ? session.MovedInTransaction : [], all.Undone);
        if (all.Moves || all.Undone)
        {
            var every = Union([all, back], all.Undone);
            var pending = exec.Rechecks is { Count: > 0 } rechecks ? rechecks : null;
            if (pending != null) exec.Moves.Add(every);
            var own = read.Select(r => r.ResultIndex).ToHashSet();
            var taken = byName ? every : back;
            foreach (var index in exec.Editable.Of(taken))
                if (!own.Contains(index)) TakeBack(exec, index, taken);
            if (back.Moves) GiveBack(session, back, except: exec);
            // Of its own results only those that are still to be decided, or that a ROLLBACK after them may change.
            foreach (var (index, inBatch) in read)
                if (pending?.GetValueOrDefault(index) is var trace && trace != null || all.Undone && exec.Results.TryGetValue(index, out var rec) && rec.Edit is { Editable: true })
                {
                    var after = Moves(inBatch);
                    var undone = broken ? every : !after.Undone ? Contract.Providers.TableMoves.None : after.Before is { } before ? Union([back, before], true) : back;
                    var both = Union([after, undone], undone.Undone);
                    trace?.BatchEnded(both);
                    TakeBack(exec, index, byName ? both : undone);
                }
        }
        if (all.Settled && ended) session.MovedInTransaction = [];
        // What was read before that ROLLBACK is told by now; what is read from here on is in no transaction, or in another one.
        if (all.Since is { } since && ended && !failed && exec.Connection is { SkipsStatements: false } ran)
        {
            session.MovedInTransaction = [];
            exec.MayBeInTransaction = since.Begins || ran.OpensTransactions;
            exec.Commits = since.Commits;
            all = since;
        }
        if (!all.Moves) return;
        // A script of any length: past this it is only known that names moved.
        session.MovedInTransaction = session.MovedInTransaction.Count >= MostMoves ? [Contract.Providers.TableMoves.Unknown] : session.MovedInTransaction.Add(all);
    }

    const int MostMoves = 1_000;

    static Contract.Providers.TableMoves Union(IReadOnlyCollection<Contract.Providers.TableMoves> of, bool undone) =>
        new([.. of.SelectMany(m => m.Names)], of.Any(m => m.Any), Undone: undone);

    /// <summary>
    /// The run has ended and the server has said whether a transaction is open. Where one was and none is now, the run saved it, or it was
    /// rolled back with no ROLLBACK in the text: by an error (XACT_ABORT, SQLite's OR ROLLBACK), a cancel, a lost connection, or in a
    /// procedure of SQL Server, which only a missing COMMIT gives away.
    /// </summary>
    /// <param name="clean">It ended without an error, on a connection that is still there.</param>
    void SettleMoves(Execution exec, Session session, bool clean)
    {
        if (session.TxState == TxState.None) _movedNames.Outside(session.Id);
        if (session.TxState != TxState.None || session.MovedInTransaction.Count == 0) return;
        var moved = Union(session.MovedInTransaction, undone: true);
        session.MovedInTransaction = [];
        if (exec.MayBeInTransaction && (!clean || moved.Any && !exec.Commits)) GiveBack(session, moved);
    }

    /// <summary>
    /// The tab's transaction has ended outside a run of its statements: by the Rollback button, or by an error or a lost connection of a grid
    /// write (a COMMIT clears the list first). A run tells for itself (<see cref="SettleMoves"/>).
    /// </summary>
    void OnTransactionEnded(Session session)
    {
        if (session.TxState == TxState.None) _movedNames.Outside(session.Id); // committed or not: the names are to be read again
        if (session.MovedInTransaction.Count == 0 || session.ActiveExecutionId is { } id && _executions.TryGetValue(id, out var running) && running.SettlesMoves) return;
        var moved = Union(session.MovedInTransaction, undone: true);
        session.MovedInTransaction = [];
        GiveBack(session, moved);
    }

    /// <summary>The names moved in a transaction mean again what they did before it: rows of the tab read meanwhile are not those tables'.</summary>
    void GiveBack(Session session, Contract.Providers.TableMoves moved, Execution? except = null)
    {
        if (session.Provider.Transactions.Traits.DdlCommitsImplicitly) return;
        foreach (var exec in _executions.Values)
            if (exec.Session == session && exec != except)
                lock (exec.EditGate)
                {
                    exec.Moves.Add(moved); // for the verdicts still to be decided again
                    foreach (var index in exec.Editable.Of(moved)) TakeBack(exec, index, moved);
                }
    }

    /// <summary>Takes the result's edit verdict back, where it is one and <paramref name="moves"/> has its table's name.</summary>
    void TakeBack(Execution exec, int index, Contract.Providers.TableMoves moves)
    {
        if (!moves.Moves || !exec.Results.TryGetValue(index, out var rec) || rec.Edit is not { Editable: true } edit) return;
        if (!moves.Any && !moves.Names.Any(n => string.Equals(n.Name, edit.Table, StringComparison.OrdinalIgnoreCase) && (n.Schema == null || string.Equals(n.Schema, edit.Schema, StringComparison.OrdinalIgnoreCase)))) return;
        var final = new ResultEditInfo { Editable = false, Reason = "Read-only: " + Moved(edit, moves) };
        exec.Results.TryUpdate(index, rec with { Edit = final, Origins = null }, rec);
        exec.Editable.Remove(edit.Table!, index);
        _notifier.Notify("query.resultEdit", new QueryResultEditEvent { ExecutionId = exec.IdText, ResultIndex = index, Edit = final });
    }

    readonly MovedNames _movedNames = new();

    /// <summary>Where the session's tables are: the file, or the server as the profile spells it, and the database; an in-memory database is the tab's own.</summary>
    string? PlaceOf(Session session, string? database) => ProfileRules.LocationOf(session.Profile) switch
    {
        LocationKind.Memory => session.Id,
        LocationKind.File => _sessions.FileGrantFor(session.Profile.Id)?.Identity,
        _ => $"{session.Profile.Host}:{session.Profile.Port ?? session.Provider.Traits.DefaultPort}/{database}".ToUpperInvariant(),
    };

    /// <summary>For the other tabs: which names the batch moved. On a server (the MySQL family) the schema that stands before a name is its database.</summary>
    void NoteMoved(Execution exec, Session session, Contract.Providers.TableMoves moves)
    {
        if (moves.Own) return;
        var open = exec.MayBeInTransaction && !session.Provider.Transactions.Traits.DdlCommitsImplicitly;
        if (session.Provider.Traits.RunsInThisProcess)
        {
            if (PlaceOf(session, null) is { } file) _movedNames.Add(file, session.Id, moves, open);
            return;
        }
        foreach (var of in moves.Names.GroupBy(n => n.Schema ?? exec.BatchDatabase))
            if (PlaceOf(session, of.Key) is { } place) _movedNames.Add(place, session.Id, new Contract.Providers.TableMoves([.. of]), open);
    }

    /// <summary>
    /// What Apply asks the server about the table of <paramref name="rec"/>'s rows. Throws where another tab moved its name since they were
    /// read: with ids made of names the server may have nothing to tell the tables apart by (DuckDB never has).
    /// </summary>
    internal Contract.Providers.RowsTable RowsTableOf(Session session, RecordedResult rec, ResultEditInfo edit)
    {
        var byName = session.Provider.Traits.ObjectIdsAreNames;
        var rows = new Contract.Providers.RowsTable(edit.Schema!, edit.Table!, edit.ObjectId!.Value)
        {
            Bare = rec.Bare?.TryGetValue(edit.ObjectId.Value, out var bare) == true ? bare : null, Mark = rec.Mark,
            ReadAgo = rec.Late || byName ? TimeSpan.FromMilliseconds(Math.Max(Stopwatch.GetElapsedTime(rec.ReadAt).TotalMilliseconds, Time.NowMs() - rec.ReadAtMs)) : null,
        };
        if (!byName || PlaceOf(session, session.Provider.Traits.RunsInThisProcess ? null : edit.Schema) is not { } place) return rows;
        if (_movedNames.ByAnother(place, edit.Table!, session.Id, rec.Seen, any: session.Provider.Traits.OneAccessModePerFile))
            throw new QuerithmException("schemaChanged", $"Another tab may have renamed or replaced {edit.Schema}.{edit.Table} since these rows were read, so nothing was written. "
                + (session.TxState != TxState.None && session.Provider.Traits.TransactionsKeepOldTables ? "Commit or roll back, then run the query again." : "Run the query again."));
        return rows with { StructureChanged = _movedNames.StructureChanged(place, rec.Seen) };
    }

    static string Moved(ResultEditInfo edit, Contract.Providers.TableMoves by) => by.Undone
        ? $"the transaction these rows were read in may have made or replaced {edit.Schema}.{edit.Table}, and may have been rolled back, so they may be another table's — run the SELECT again to edit its rows"
        : $"a later statement of this run may have renamed or replaced {edit.Schema}.{edit.Table}, so these rows may be another table's — run the SELECT again on its own to edit its rows";

    /// <summary>
    /// The messages the provider reads once a batch ended. On TiDB this is a statement of its own (SHOW WARNINGS), and a Cancel
    /// that reached the driver in it left the connection, and the transaction pinned to it, refusing every later statement
    /// ("ClearingPendingCancellation"): the driver gets a token that fires late, as for the batch itself.
    /// </summary>
    async Task<IReadOnlyList<Contract.Providers.ProviderMessage>> AfterBatchAsync(Session session, DbConnection db, string text, bool returnedRows, CancellationToken ct)
    {
        await using var driver = DriverToken.For(session.Provider, db, ct, DriverCancelDelay);
        return await driver.Run(session.Provider.AfterBatchMessagesAsync(db, text, returnedRows, driver.Token)).ConfigureAwait(false);
    }

    /// <summary>The questions that <see cref="IDbProvider.ReadsRowCount"/> put off; none is left in <paramref name="unasked"/>.</summary>
    async Task AskAfterAsync(Session session, DbConnection db, List<string> unasked, CancellationToken ct)
    {
        if (unasked.Count == 0) return;
        string[] texts = [.. unasked];
        unasked.Clear();
        await using var driver = DriverToken.For(session.Provider, db, ct, DriverCancelDelay);
        await driver.Run(Asked()).ConfigureAwait(false);

        async Task<bool> Asked()
        {
            await session.Provider.AfterUnaskedAsync(db, texts, driver.Token).ConfigureAwait(false);
            return true;
        }
    }

    internal static string EarlierRunText(string what) =>
        $"{what} says nothing about your previous run here: Querithm asks the server a question of its own after every run. Run it together with the statement it is about.";

    const string NamesMovedOn = "an earlier statement of this run may have changed which table its name means, or to which time its rows belong — run the SELECT again on its own to edit its rows";

    /// <summary>
    /// The one question Querithm asks beside the user's statements: which tables the names of the run mean, where an earlier run
    /// of the tab or the connection may have changed that. Asked before the run's first statement and only with no
    /// transaction open, so that whatever becomes of it (a deadlock, a lost connection) costs the user nothing of theirs (§16, 2026-12-16).
    /// </summary>
    async Task AskNamesAsync(Execution exec, Session session, PhysicalConnection conn, BatchInfo[] batches, CancellationToken ct)
    {
        if (!conn.NamesChanged && !session.NamesChanged) return;
        if (session.TxState != TxState.None)
        {
            exec.NamesRefusal = "this tab has run statements that can change which table a name means, and Querithm does not ask the server inside your transaction — commit or roll back, then run the SELECT again to edit its rows";
            return;
        }
        // What follows a statement that changes names is refused anyway.
        var texts = new List<string>();
        foreach (var b in batches)
        {
            var text = exec.Sql.Substring(b.StartOffset, b.Length);
            texts.Add(text);
            if (ChangesNames(session, conn, text, null)) break;
        }
        try
        {
            // Not the user's token where the driver's own cancel breaks the connection (TiDB): the stop goes through the provider.
            await using var driver = DriverToken.For(session.Provider, conn.Db, ct, DriverCancelDelay);
            exec.NamesDatabase = conn.Db.Database;
            var names = await session.Provider.ReadNamesAsync(conn.Db, texts, driver.Token).ConfigureAwait(false);
            driver.ThrowIfStopped();
            exec.NamesRefusal = names switch
            {
                Contract.Providers.IDbProvider.NamesUnknown => "the server did not say which tables the names of this run mean now, and an earlier statement may have changed that",
                Contract.Providers.IDbProvider.NamesNotAsked => "this tab has run statements that can change which table a name means, and asking the server would open a transaction here (autocommit is off, or IMPLICIT_TRANSACTIONS is on) — change that, then run the SELECT again to edit its rows",
                Contract.Providers.IDbProvider.NamesPast => "this tab is set to show the data of an earlier time, so these rows may not be the table's rows of now — turn that setting off, then run the SELECT again to edit its rows",
                Contract.Providers.IDbProvider.NamesTooMany => "an earlier statement of this tab may have changed which tables its names mean, and this run names more tables than Querithm asks the server about — run the SELECT on its own to edit its rows",
                _ => null,
            };
            if (exec.NamesRefusal == null) exec.Names = names;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // The run goes on as if nothing had been asked, and what the server said is said.
            var why = session.Provider.TranslateException(ex).FirstOrDefault()?.Message ?? ex.Message;
            exec.NamesRefusal = "the server could not say which tables the names of this run mean now (see Messages) — run the SELECT again to edit its rows";
            Message(exec, new ServerMessage { ExecutionId = exec.IdText, Severity = Severity.Warning, Ts = Time.NowMs(), Message = $"Before this run Querithm asked the server which tables its names mean, and the server answered: {why}" }, server: false);
        }
    }

    /// <summary>
    /// A procedure of an earlier batch may have begun a transaction or ended one, or a ROLLBACK may have run or not: the server says whether one is
    /// open now, where a verdict depends on it: rows of the run or the tab are edited by the names of now, or <paramref name="text"/>, which is sent
    /// next, may return such rows. Where the engine's procedures do that (<see cref="Contract.Providers.EngineTraits.RoutinesMoveTransactions"/>) the
    /// question reads no table; still a batch that reads the row count or the error of the one before it is not asked in front of.
    /// </summary>
    /// <param name="inherited">The run began inside a transaction, so rows of earlier runs were read in it.</param>
    async Task AskTransactionAsync(Execution exec, Session session, PhysicalConnection conn, string text, Listening messages, bool inherited, CancellationToken ct)
    {
        if (!session.Provider.Traits.RoutinesMoveTransactions || conn.SkipsStatements || session.Provider.ReadsEarlierRun(text) != null) return;
        if (!exec.Editable.Any && exec.Rechecks is not { Count: > 0 } && !(inherited && session.MovedInTransaction.Count > 0)
            && SetsOf(session, text, 0, SafeSnapshot(session, session.Database ?? session.Profile.DatabaseDefault)) is { Known: 0 }) return;
        TxState state;
        messages.Stop(); // SET STATISTICS TIME says how long this took as well
        try { state = await session.Provider.Transactions.StateAsync(conn.Db, ct).ConfigureAwait(false); }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _log.LogDebug("Execution {Id}: the transaction between two batches was not read: {Error}", exec.IdText, ex.GetType().Name);
            return; // a lost connection is the next batch's to tell
        }
        finally { messages.Start(); }
        if (state == TxState.Unknown) return;
        exec.TransactionUnsure = false;
        var committed = exec.Commits;
        exec.Commits = false; // a COMMIT so far ended another one, or only counted down
        if (state == TxState.Open)
        {
            exec.MayBeInTransaction = true;
            return;
        }
        var undone = exec.MayBeInTransaction && !committed;
        exec.MayBeInTransaction = conn.OpensTransactions;
        var moved = Union(session.MovedInTransaction, undone: true);
        session.MovedInTransaction = [];
        if (undone && moved.Moves) GiveBack(session, moved);
    }

    /// <param name="snapshot">The metadata the names are read against, or null: they are in doubt already.</param>
    bool ChangesNames(Session session, PhysicalConnection conn, string text, SchemaSnapshot? snapshot)
    {
        try { return session.Provider.ChangesNames(text, conn.NamesChanged || session.NamesChanged ? null : snapshot); }
        catch (Exception ex) { _log.LogDebug("Name changes not read: {Message}", ex.Message); return true; }
    }

    /// <summary>The run's subscription to the server's messages, which a batch may go without.</summary>
    sealed class Listening(Func<IDisposable> listen) : IDisposable
    {
        IDisposable? _on = listen();
        public void Stop() { _on?.Dispose(); _on = null; }
        public void Start() => _on ??= listen();
        public void Dispose() => Stop();
    }

    Contract.Providers.BatchResults? SetsOf(Session session, string text, int inBatch, SchemaSnapshot? snapshot)
    {
        try { return session.Provider.ResultSetsOf(text, inBatch, snapshot); }
        catch (Exception ex) { _log.LogDebug("Result sets not counted: {Message}", ex.Message); return new(null, false); }
    }

    /// <summary>
    /// The batch ended: its result sets are its statements' when each statement returned what it does and none failed. A
    /// trigger's SELECT makes one more, and then no later set is the one its place says. Every set that waited gets its
    /// final verdict (<c>query.resultEdit</c>), unless the metadata is still to be read again for it.
    /// </summary>
    void SettleCounted(Execution exec, Session session, List<(int ResultIndex, ResultTrace Trace, ResultEditInfo Edit)> counted, bool asExpected)
    {
        foreach (var (index, trace, edit) in counted)
        {
            if (!exec.Results.TryGetValue(index, out var rec)) continue; // dropped meanwhile
            var final = edit;
            if (!asExpected)
            {
                trace.Block("the batch did not return one result set for each of its statements (a trigger returned rows, or a statement failed or was stopped) — run the SELECT on its own to edit its rows");
                final = new ResultEditInfo { Editable = false, Reason = "Read-only: " + trace.Refusal };
            }
            if (!asExpected) exec.Rechecks?.Remove(index);
            else if (exec.Rechecks?.ContainsKey(index) == true) continue; // RecheckAsync says the last word
            exec.Editable.Add(final, index);
            exec.Results.TryUpdate(index, rec with { Edit = final, Origins = asExpected ? rec.Origins : null }, rec);
            _notifier.Notify("query.resultEdit", new QueryResultEditEvent { ExecutionId = exec.IdText, ResultIndex = index, Edit = final });
        }
    }

    /// <summary>The error, or one inside it, came from the database's driver, as the server's word on a cancelled statement does.</summary>
    static bool SaidByServer(Exception? ex)
    {
        for (; ex != null; ex = ex.InnerException)
            if (ex is DbException) return true;
        return false;
    }

    /// <summary>What the row limit did to a statement it cut short (P2).</summary>
    enum LimitStop
    {
        /// <summary>The statement may not be stopped (or the cancel could not be sent): the driver reads on.</summary>
        NotTried,
        /// <summary>Cancelled on the server: it ended with the engine's cancel error.</summary>
        Stopped,
        /// <summary>The cancel came too late (the server had sent everything) or had no effect: the rest was read.</summary>
        ReadToEnd,
    }

    /// <summary>
    /// Performance stress 2026-11-30 P2: the row limit cut a result set of a statement that only reads
    /// (<see cref="Contract.Providers.IDialectService.IsPlainQuery"/>), so the statement is cancelled on the server instead
    /// of the driver reading every remaining row (a 1M-row table capped at 50,000: SQL Server 3.0 → 0.4 s). The driver
    /// then ends the statement: with the engine's cancel error (<see cref="Contract.Providers.IDbProvider.IsCancelError"/>,
    /// the stop itself, not the run's error), or plainly when the server had already sent everything. Any other error — a
    /// dropped connection, the statement's own error — is the run's, as it was before. The user's Cancel still ends the
    /// wait (<paramref name="ct"/>, and the command stays the one the escalation stops).
    /// </summary>
    async Task<LimitStop> StopAtLimitAsync(Execution exec, Session session, DbCommand cmd, DbDataReader reader, string text, SchemaSnapshot? snapshot, CancellationToken ct,
        CancellationToken driverCt)
    {
        try
        {
            // A database never read is an empty snapshot, and a failed first read too: they prove nothing. A snapshot read
            // at least once proves its objects also while a refresh runs (Refreshing) or after one failed (Error): it keeps
            // the last complete read, as a Stale one does (measured 2026-12-01: a background refresh after the first runs
            // kept MariaDB snapshots Refreshing for several runs, and each of them read on).
            var schema = snapshot is { RefreshedAt: not null, Status: not SnapshotStatus.Empty } ? snapshot : null;
            if (!session.Provider.Language.IsPlainQuery(text, schema)) return LimitStop.NotTried;
        }
        catch (Exception ex)
        {
            _log.LogDebug("Execution {Id}: could not tell whether the statement only reads, so its remaining rows are read: {Message}", exec.IdText, Logging.LogScrubber.Scrub(ex.Message));
            return LimitStop.NotTried;
        }
        try { session.Provider.Cancel(cmd); }
        catch (Exception ex)
        {
            _log.LogInformation("Execution {Id}: stopping the statement at the row limit failed, so its remaining rows are read: {Message}", exec.IdText, Logging.LogScrubber.Scrub(ex.Message));
            return LimitStop.NotTried;
        }
        try
        {
            while (await reader.NextResultAsync(driverCt).ConfigureAwait(false)) { /* one statement: nothing follows but the stop */ }
            await reader.DisposeAsync().ConfigureAwait(false);
            return LimitStop.ReadToEnd;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && session.Provider.IsCancelError(ex) && cmd.Connection?.State == ConnectionState.Open)
        {
            _log.LogDebug("Execution {Id}: the statement stopped at the row limit: {Message}", exec.IdText, Logging.LogScrubber.Scrub(ex.Message));
            try { await reader.DisposeAsync().ConfigureAwait(false); }
            catch (Exception again) when (session.Provider.IsCancelError(again)) { /* the same stop, reported again */ }
            return LimitStop.Stopped;
        }
    }

    /// <summary>What happened to the rows past the limit, as it is: stopped, read and dropped, or never fetched.</summary>
    void RowLimitMessage(Execution exec, Session session, int resultIndex, int batchIndex, int maxRows, LimitStop stop)
    {
        var rest = stop switch
        {
            LimitStop.Stopped => "the statement was stopped on the server, so the remaining rows were not fetched.",
            LimitStop.ReadToEnd => "stopping the statement had no effect (it had already sent everything, or the server did not take the cancel), so the remaining rows were read and dropped.",
            _ when session.Provider.Traits.ReadsRemainingRows => "the remaining rows the server sends are read and dropped until it ends — Cancel stops that and keeps the rows shown.",
            _ => "the remaining rows were not fetched.",
        };
        // A server line in the run's count (M13): a loop of capped SELECTs is capped like any flood of messages.
        Message(exec, new ServerMessage
        {
            ExecutionId = exec.IdText, Severity = Severity.Info, BatchIndex = batchIndex, Ts = Time.NowMs(),
            Message = $"Result set {resultIndex + 1}: row limit of {maxRows:N0} reached; {rest}",
        });
    }

    SchemaSnapshot? SafeSnapshot(Session session, string? database)
    {
        // Phase D0d: the session's own view (an in-memory database, temporary tables) where it has one.
        try { return _schema is Metadata.SchemaCache scoped ? scoped.Get(session.Profile.Id, database, session.Id) : _schema?.Get(session.Profile.Id, database); }
        catch (Exception ex) { _log.LogDebug("No snapshot for key markers: {Message}", ex.Message); return null; }
    }

    /// <summary>
    /// Whether the grid may edit a result set, from what <paramref name="trace"/> last read. A check that throws leaves the
    /// set read-only and says so, rather than no verdict at all (the webview would then show a reason that is not true).
    /// </summary>
    ResultEditInfo? Verdict(Session session, ResultColumn[] columns, ResultTrace trace, SchemaSnapshot? snapshot)
    {
        if (Editability is not { } decide) return null;
        ResultEditInfo? edit;
        try { edit = decide(session, columns, trace.Origins, snapshot); }
        catch (Exception ex)
        {
            _log.LogWarning("Editability check failed: {Message}", Logging.LogScrubber.Scrub(ex.Message));
            edit = new ResultEditInfo { Editable = false, Reason = "Read-only: Querithm could not check whether these rows can be edited — run the query again" };
        }
        // The statement shape outranks the analyzer (which sees no origins), unless the engine refuses grid edits outright.
        if (trace.Refusal != null && session.Provider.FeatureRefusal(Contract.Providers.Feature.DataEdit) == null)
            edit = new ResultEditInfo { Editable = false, Reason = "Read-only: " + trace.Refusal };
        return edit;
    }

    static string SettleKey(Session session, string database, string? reason) => $"{session.Profile.Id}|{database}|{reason}";

    /// <summary>Forgets what was found against metadata that DDL of this profile has made old: a run with DDL calls it as it starts and as it ends.</summary>
    void Unsettle(Session session)
    {
        foreach (var key in _settled.Keys)
            if (key.StartsWith(session.Profile.Id + "|", StringComparison.Ordinal)) _settled.TryRemove(key, out _);
    }

    /// <summary>Remembers a finding for <see cref="RecheckSettle"/>; the few entries that outlive it are dropped as new ones arrive.</summary>
    void Settle(string key)
    {
        var now = Time.NowMs();
        if (_settled.Count >= 256)
            foreach (var (k, at) in _settled)
                if (now - at >= RecheckSettle.TotalMilliseconds) _settled.TryRemove(k, out _);
        _settled[key] = now;
    }

    /// <summary>
    /// After the run: reads the database's metadata again (bounded by <see cref="RecheckLimit"/>) and decides each pending
    /// result set once more. Every one of them gets a <c>query.resultEdit</c>, whatever happens — the webview shows
    /// "checking" until it arrives — and none is left <see cref="ResultEditInfo.Rechecking"/>. A run closed meanwhile is told nothing.
    /// </summary>
    async Task RecheckAsync(Execution exec, Session session, IReadOnlyList<(int ResultIndex, ResultTrace Trace)> pending, string database, long ended)
    {
        string? failed = null;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
            limit.CancelAfter(RecheckLimit);
            failed = await RefreshMetadata!(session, database, ended, limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { failed = $"it did not finish within {RecheckLimit.TotalSeconds:0} s"; }
        catch (Exception ex)
        {
            failed = Logging.LogScrubber.Scrub(ex.Message);
            _log.LogWarning("Execution {Id}: reading the metadata again for its edit verdicts failed: {Message}", exec.IdText, failed);
        }
        foreach (var (index, trace) in pending)
        {
            if (!_executions.ContainsKey(exec.IdText)) return; // its tab was closed, or ran again: the window would keep verdicts nobody reads
            if (!exec.Results.TryGetValue(index, out var rec) || rec.Edit is not { } first) continue; // the result set was dropped meanwhile
            var final = first with { Rechecking = false };
            // The Rollback button may end the run's transaction meanwhile.
            lock (exec.EditGate)
            try
            {
                var snapshot = SafeSnapshot(session, trace.Database);
                trace.ReadAgain(snapshot);
                var again = Verdict(session, rec.Columns, trace, snapshot);
                if (again is { Editable: true } && trace.MayBeAnother(again) is { } moved)
                {
                    trace.Block(Moved(again, moved));
                    again = Verdict(session, rec.Columns, trace, snapshot);
                }
                if (again != null)
                {
                    final = again with { Rechecking = false };
                    if (again is { Editable: false, Rechecking: true })
                    {
                        // Still what out-of-date metadata would explain, against metadata read a moment ago: final.
                        if (failed == null) Settle(SettleKey(session, trace.Database!, again.Reason));
                        final = final with { Reason = failed == null ? again.Reason + CheckedFresh : $"{again.Reason} — reading the metadata again failed: {failed}" };
                    }
                    exec.Editable.Add(final, index);
                    // While the window took no rows the server may have read this result long before it was reached here. A run that makes tables may have made this one in between.
                    var (at, ms) = exec.Moves.Count == 0 ? rec.FirstAt : (rec.ReadAt, rec.ReadAtMs);
                    exec.Results.TryUpdate(index, rec with { Origins = trace.Origins.Columns, ProfileId = snapshot?.ProfileId, Database = snapshot?.Database, Edit = final, Late = true, ReadAt = at, ReadAtMs = ms, Bare = trace.Origins.Bare }, rec);
                }
            }
            catch (Exception ex) { _log.LogWarning("Execution {Id}: deciding result set {Index} again failed: {Message}", exec.IdText, index, Logging.LogScrubber.Scrub(ex.Message)); }
            finally
            {
                // Leave no recorded verdict "checking", even when the update above lost to a dropped result set.
                if (exec.Results.TryGetValue(index, out var now) && now.Edit is { Rechecking: true } stuck) exec.Results.TryUpdate(index, now with { Edit = stuck with { Rechecking = false } }, now);
                _notifier.Notify("query.resultEdit", new QueryResultEditEvent { ExecutionId = exec.IdText, ResultIndex = index, Edit = final });
            }
        }
    }

    async Task<bool> StreamResultSetAsync(Execution exec, DbDataReader reader, Contract.Providers.IDbProvider provider, int resultIndex, int batchIndex,
        int maxRows, CancellationToken ct, ResultTrace? trace = null, SchemaSnapshot? snapshot = null, CancellationToken? driverToken = null,
        List<(int ResultIndex, ResultTrace Trace, ResultEditInfo Edit)>? counted = null)
    {
        // The driver's reads take driverToken where the run has one (see RunBatchAsync); frames always take the run's own.
        var driverCt = driverToken ?? ct;
        var (readAt, readAtMs) = provider.Traits.ReadsHoldNoTable && exec.SentAt.At != 0 ? exec.SentAt : (Stopwatch.GetTimestamp(), Time.NowMs());
        if (exec.FirstAt.At == 0) exec.FirstAt = (readAt, readAtMs);
        var enc = new ResultSetEncoder(reader, provider, exec.Cells, resultIndex, trace != null ? cols => trace.ReadOrigins(cols, snapshot) : null, snapshot, driverCt);
        var ri = checked((ushort)resultIndex); // below MaxResultSets (L13), never wrapped
        ResultEditInfo? edit = null;
        if (exec.Session is { } session && trace != null)
        {
            edit = Verdict(session, enc.Columns, trace, snapshot);
            if (edit is { Rechecking: true })
            {
                // Out-of-date metadata may explain the verdict: decided again after the run, unless nothing can read the
                // metadata again, or the same reason held against freshly read metadata moments ago.
                var settled = trace.Database != null && _settled.TryGetValue(SettleKey(session, trace.Database, edit.Reason), out var at) && Time.NowMs() - at < RecheckSettle.TotalMilliseconds;
                if (edit.Editable || RefreshMetadata == null || trace.Database == null) edit = edit with { Rechecking = false };
                else if (settled) edit = edit with { Rechecking = false, Reason = edit.Reason + CheckedFresh };
                else (exec.Rechecks ??= [])[resultIndex] = trace;
            }
            else if (edit is { Editable: true } && trace.Origins.Stale && RefreshMetadata != null && trace.Database != null)
            {
                // Editable, but a column of it is not in the cached metadata yet (added since it was read): it is locked like
                // an expression for now. The verdict stands (newer metadata never changes it under an edit in progress), and the
                // metadata is read again after the run, at most once per settle window for the same finding.
                var key = SettleKey(session, trace.Database, "stale:" + trace.Origins.Why);
                if (!(_settled.TryGetValue(key, out var at) && Time.NowMs() - at < RecheckSettle.TotalMilliseconds))
                {
                    Settle(key);
                    exec.StaleDatabase = trace.Database;
                }
            }
        }
        if (counted != null && trace != null && edit is { Editable: true } or { Rechecking: true })
        {
            // Shown as being checked until the batch has ended (SettleCounted): its place among the batch's result sets is the only proof.
            counted!.Add((resultIndex, trace!, edit));
            edit = new ResultEditInfo { Editable = false, Rechecking = true, Reason = "Read-only: checked when the batch has ended" };
        }
        exec.Editable.Add(edit, resultIndex);
        exec.Results[resultIndex] = new RecordedResult(enc.Columns, enc.Origins, snapshot?.ProfileId, snapshot?.Database, edit) { ReadAt = readAt, ReadAtMs = readAtMs, FirstAt = exec.FirstAt, Seen = exec.MovedSeen, Bare = trace?.Origins.Bare, Mark = trace?.Mark };
        await WriteFrame(FrameKind.Schema, exec, ri, enc.ToIpc(null), ct).ConfigureAwait(false);
        FlushMessages(exec);
        _notifier.Notify("query.resultSet", new QueryResultSetEvent { ExecutionId = exec.IdText, ResultIndex = resultIndex, Schema = enc.Columns, BatchIndex = batchIndex, Edit = edit });
        exec.InRows = true;
        long row = 0, sent = 0; // rows begun, rows taken for a frame
        var (truncated, large) = (false, false);
        try
        {
            while (await reader.ReadAsync(driverCt).ConfigureAwait(false))
            {
                if (maxRows > 0 && row >= maxRows) { truncated = true; break; }
                enc.AppendRow(reader, row++, ct);
                if (enc.RowTooLarge && !large)
                {
                    large = true;
                    Message(exec, new ServerMessage { ExecutionId = exec.IdText, Severity = Severity.Warning, BatchIndex = batchIndex, Ts = Time.NowMs(), Message = LargeRowMessage(row) }, server: false);
                }
                if (enc.ShouldFlush)
                {
                    sent += enc.PendingRows;
                    using var batch = enc.Flush();
                    await WriteFrame(FrameKind.Batch, exec, ri, enc.ToIpc(batch), ct).ConfigureAwait(false);
                }
            }
            if (enc.PendingRows > 0)
            {
                sent += enc.PendingRows;
                using var batch = enc.Flush();
                await WriteFrame(FrameKind.Batch, exec, ri, enc.ToIpc(batch), ct).ConfigureAwait(false);
            }
            // Row limit hit (§7): reading stops here; RunBatchAsync stops the statement or lets the driver read on, and says
            // which (RowLimitMessage).
            await WriteFrame(FrameKind.EndOfResultSet, exec, ri, new[] { truncated ? (byte)1 : (byte)0 }, ct).ConfigureAwait(false);
            exec.InRows = false;
            return truncated;
        }
        catch
        {
            // The sums agree only when the read itself failed: every row begun is whole, and waits here or has gone out. After
            // a row that broke off half-way (columns of unequal length), or a frame that did not go out, nothing more is sent.
            if (enc.PendingRows > 0 && sent + enc.PendingRows == row && !ct.IsCancellationRequested) await SendPending(exec, enc, ri, ct).ConfigureAwait(false);
            exec.Results.TryRemove(resultIndex, out _);
            exec.Rechecks?.Remove(resultIndex);
            throw;
        }
    }

    /// <summary>
    /// The rows that came before a read failed, still waiting for a full batch. The caller's error is the one the user must
    /// see, so nothing here replaces it, and it waits no longer than <see cref="FrameDrainLimit"/>, or until Cancel.
    /// </summary>
    async Task SendPending(Execution exec, ResultSetEncoder enc, ushort resultIndex, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(FrameDrainLimit);
        try
        {
            using var batch = enc.Flush();
            await WriteFrame(FrameKind.Batch, exec, resultIndex, enc.ToIpc(batch), limit.Token).ConfigureAwait(false);
        }
        catch (Exception ex) { _log.LogWarning("Execution {Id}: the last rows before an error could not be sent: {Error}", exec.IdText, ex.GetType().Name); }
    }

    async ValueTask WriteFrame(byte kind, Execution exec, ushort resultIndex, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        await _frames.WriteFrameAsync(kind, exec.Id, resultIndex, payload, ct).ConfigureAwait(false);
        exec.LastProgressMs = Time.NowMs();
    }

    async ValueTask WriteFrameSafe(byte kind, Execution exec, ushort resultIndex, ReadOnlyMemory<byte> payload)
    {
        // A cancelled run's end frame waits the cancel grace, not the drain limit: query.done stays within 10 s of Cancel
        // whatever the data plane does (§14 #15b).
        using var limit = new CancellationTokenSource(exec.Cts.IsCancellationRequested && CancelGrace < FrameDrainLimit ? CancelGrace : FrameDrainLimit);
        try { await _frames.WriteFrameAsync(kind, exec.Id, resultIndex, payload, limit.Token).ConfigureAwait(false); }
        catch (Exception ex) { _log.LogWarning("Frame write failed: {Message}", ex.Message); }
    }

    /// <summary>
    /// M13: every message of a run goes through its batcher. <paramref name="server"/>: a line that scales with the work
    /// (the server's messages, row-limit notes, a tool's lines) counts toward the run's cap; Querithm's own few never do.
    /// </summary>
    /// <returns>False: it is past the server messages a run shows.</returns>
    bool Message(Execution exec, ServerMessage message, bool server = true) => BatcherOf(exec).Add(message, server);

    MessageBatcher BatcherOf(Execution exec) =>
        LazyInitializer.EnsureInitialized(ref exec.Batcher, () => new MessageBatcher(_notifier, exec.IdText));

    /// <summary>The run's messages so far go out first, so the webview sees them before the result set, plan or end.</summary>
    static void FlushMessages(Execution exec) => exec.Batcher?.Flush();

    /// <summary>
    /// Phase D4: a message's column in the editor. The server counts columns in the batch's text, so only the batch's first
    /// line shifts — by where the batch starts on its line in the run's text (a statement after another on the same line).
    /// A selection run that starts mid-line is not shifted by the selection's own column (the run's text starts there).
    /// </summary>
    internal static int? EditorColumn(string sql, BatchInfo? batch, int? line, int? column)
    {
        if (column is not > 0 || line is not > 0) return null;
        if (line != 1 || batch == null) return column;
        var start = Math.Clamp(batch.StartOffset, 0, sql.Length);
        var lineStart = start;
        while (lineStart > 0 && sql[lineStart - 1] != '\n') lineStart--;
        return start - lineStart + column;
    }

    static async Task ExecuteNonQueryAsync(DbConnection db, string sql, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public CancelResult Cancel(string executionId)
    {
        if (!_executions.TryGetValue(executionId, out var exec) || exec.Finished) return new CancelResult { Cancelled = false };
        RequestCancel(exec);
        return new CancelResult { Cancelled = true };
    }

    /// <summary>The one cancel path (Cancel, closing the tab, the idle watchdog): token, driver cancel, then the escalation.</summary>
    void RequestCancel(Execution exec)
    {
        exec.Cts.Cancel();
        if (exec.CurrentCommand is { } cmd && exec.Session is { } s)
            exec.QueueStop(() => s.Provider.Cancel(cmd)); // off this thread; the token registration also cancels
        if (Interlocked.Exchange(ref exec.CancelRequested, 1) == 1) return;
        _log.LogInformation("Execution {Id}: cancel requested ({State})", exec.IdText, exec.State);
        _ = EscalateCancelAsync(exec);
    }

    /// <summary>
    /// How long after the second grace a run still going is reported as stuck for good (the cleanup a cancelled run may still
    /// do — a rollback, restoring session options, the state read — has <see cref="Contract.Providers.Cleanup.Limit"/>, and
    /// PostgreSQL / MySQL drivers break a connection whose cancel is not answered within that too). Settable for tests.
    /// </summary>
    internal TimeSpan StuckLimit { get; set; } = Contract.Providers.Cleanup.Limit;

    /// <summary>How long a run's undo, commit or cleanup waits for a stop still on its way (TiDB's KILL: 3 s + 3 s). Settable for tests.</summary>
    internal TimeSpan StopSettleLimit { get; set; } = DriverToken.StopWaitLimit;

    /// <summary>
    /// A cancelled run that has not stopped after <see cref="CancelGrace"/> has its connection closed: the driver call
    /// parked on it fails, and the run ends through the lost-connection path, which tells the user an open transaction
    /// is gone. A run still going after a second grace is told as it is (8a review: "Restart the engine" there was wrong for
    /// a run that ends by itself): one finishing its cleanup frees the tab within <see cref="Contract.Providers.Cleanup.Limit"/>,
    /// one still in its driver call may end when the driver gives up on the cancel; only a run still going after
    /// <see cref="StuckLimit"/> more is reported as stuck, with the way out (restart the engine).
    /// </summary>
    async Task EscalateCancelAsync(Execution exec)
    {
        try
        {
            await Task.Delay(CancelGrace).ConfigureAwait(false);
            if (exec.Finished) return;
            if (CloseConnectionOf(exec))
            {
                _log.LogWarning("Execution {Id} did not stop {Seconds:0} s after cancel ({State}); its connection was closed", exec.IdText, CancelGrace.TotalSeconds, exec.State);
                Message(exec, new ServerMessage
                {
                    ExecutionId = exec.IdText, Severity = Severity.Warning, Ts = Time.NowMs(),
                    Message = $"The query did not stop within {CancelGrace.TotalSeconds:0} s of Cancel, so Querithm closed this tab's connection to end it.",
                }, server: false);
            }
            await Task.Delay(CancelGrace).ConfigureAwait(false);
            if (exec.Finished) return;
            var since = 2 * CancelGrace.TotalSeconds;
            // The final state is set before the run's cleanup starts: a run past that is finishing up, not stuck.
            var cleaning = exec.State is ExecState.Cancelled or ExecState.Failed or ExecState.Done;
            _log.LogWarning("Execution {Id} is still running {Seconds:0} s after cancel ({State})", exec.IdText, since, exec.State);
            Message(exec, new ServerMessage
            {
                ExecutionId = exec.IdText, Severity = cleaning ? Severity.Info : Severity.Warning, Ts = Time.NowMs(),
                Message = cleaning
                    ? $"Cancel stopped the query; Querithm is still finishing up on this tab's connection (a rollback or the transaction-state read, at most {Contract.Providers.Cleanup.Limit.TotalSeconds:0} s). The tab frees itself when that ends."
                    : $"The query has not stopped {since:0} s after Cancel. It may still end by itself within {StuckLimit.TotalSeconds:0} s (the driver gives up on a cancel the server does not answer); if this tab is still busy then, restart the engine to free it.",
            }, server: false);
            await Task.Delay(StuckLimit).ConfigureAwait(false);
            if (exec.Finished) return;
            _log.LogError("Execution {Id} is still running {Seconds:0} s after cancel ({State})", exec.IdText, since + StuckLimit.TotalSeconds, exec.State);
            Message(exec, new ServerMessage
            {
                ExecutionId = exec.IdText, Severity = Severity.Error, Ts = Time.NowMs(),
                Message = $"This run has still not stopped {since + StuckLimit.TotalSeconds:0} s after Cancel. Restart the engine to free the tab (every tab reconnects; open transactions are rolled back).",
            }, server: false);
        }
        catch (Exception ex) { _log.LogWarning("Execution {Id}: cancel escalation failed: {Message}", exec.IdText, ex.Message); }
    }

    /// <summary>
    /// Step one of the escalation: closes the connection the run still holds, so the driver call parked on it fails.
    /// Never on an engine where that is unsafe (<see cref="Contract.Providers.IDbProvider.CloseAbortsCommand"/>).
    /// </summary>
    internal bool CloseConnectionOf(Execution exec)
    {
        if (exec.Session?.Provider.CloseAbortsCommand != true) return false;
        // Claimed: the run discards this connection instead of passing it to another borrower, so closing it here can
        // only end this run.
        return exec.TryStartAbort(c => Task.Run(() =>
        {
            try { c.Db.Close(); }
            catch (Exception ex) { _log.LogWarning("Execution {Id}: closing its connection failed: {Message}", exec.IdText, ex.Message); }
        }));
    }

    /// <summary>Test seam: the execution behind an id, while it is open.</summary>
    internal Execution? Find(string executionId) => _executions.GetValueOrDefault(executionId);

    /// <summary>Test seam for the real drivers (a real server always acknowledges a cancel, so the escalation never fires there).</summary>
    internal bool CloseConnectionOf(string executionId) => _executions.TryGetValue(executionId, out var exec) && CloseConnectionOf(exec);

    /// <summary>The recorded result set of an execution on <paramref name="sessionId"/>; null when closed or not that session's.</summary>
    public RecordedResult? Recorded(string sessionId, string executionId, int resultIndex)
    {
        if (!_executions.TryGetValue(executionId, out var exec) || exec.Session?.Id != sessionId) return null;
        exec.LastTouchedMs = Time.NowMs();
        return exec.Results.GetValueOrDefault(resultIndex);
    }

    public CellResult Cell(CellParams p)
    {
        if (!_executions.TryGetValue(p.ExecutionId, out var exec)) return new CellResult { Unavailable = true };
        exec.LastTouchedMs = Time.NowMs();
        return exec.Cells.Get(p.ResultIndex, p.Row, p.Col) switch
        {
            string s => new CellResult { Value = s },
            byte[] b => new CellResult { Value = Convert.ToBase64String(b), IsBinary = true },
            _ => new CellResult { Unavailable = true },
        };
    }

    public void Close(string executionId)
    {
        if (_executions.TryRemove(executionId, out var exec))
        {
            if (!exec.Finished) RequestCancel(exec);
            exec.Cells.Close();
        }
    }

    public void CloseForSession(string sessionId)
    {
        foreach (var e in _executions.Values.Where(e => e.Session?.Id == sessionId).ToList()) Close(e.IdText);
    }

    /// <summary>§13 rule 9: executions idle for 10 minutes are closed and the tab is told.</summary>
    void Watchdog()
    {
        var now = Time.NowMs();
        foreach (var exec in _executions.Values)
        {
            // Idle results give back their cell buffer; the small record stays so the grid can still be edited.
            if (exec.Finished && now - exec.LastTouchedMs > ForgetLimit.TotalMilliseconds) Close(exec.IdText);
            else if (exec.Finished && now - exec.LastTouchedMs > IdleLimit.TotalMilliseconds) exec.Cells.Clear();
            else if (!exec.Finished && exec.State == ExecState.Streaming && now - exec.LastProgressMs > IdleLimit.TotalMilliseconds)
            {
                Message(exec, new ServerMessage
                {
                    ExecutionId = exec.IdText, Severity = Severity.Warning, Ts = now,
                    Message = "No rows were consumed for 10 minutes; the execution was cancelled to free resources.",
                }, server: false);
                RequestCancel(exec);
            }
        }
    }

    /// <summary>
    /// Runs a Querithm-generated write (grid patch, import, sync) as one execution on the session: the same queueing,
    /// pinned-connection reuse, transaction-state refresh, notifications and history as query.execute.
    /// The caller checks <see cref="ToolGuard"/> first. <paramref name="outcome"/> turns the body's result into the
    /// execution's affected rows and error. <paramref name="lostBefore"/>: <see cref="Session.LostTransactions"/> when the user
    /// asked for it, where the write was prepared for a while before this call.
    /// </summary>
    public async Task<(T Result, string ExecutionId)> RunToolAsync<T>(Session session, string historySql, Func<ToolContext, Task<T>> body,
        Func<T, (long? Affected, string? Error)> outcome, Action<string>? started = null, int? lostBefore = null)
    {
        var exec = new Execution(Ulid.New(), session, historySql, new ExecuteOptions()) { LostTransactionsBefore = lostBefore ?? session.LostTransactions };
        _executions[exec.IdText] = exec;
        started?.Invoke(exec.IdText);
        return (await RunToolCoreAsync(exec, session, body, outcome).ConfigureAwait(false), exec.IdText);
    }

    /// <summary>
    /// After the state read that follows a run: the transaction open before it is gone although the run stopped early — the
    /// server rolled it back (a deadlock, XACT_ABORT ON) or the connection broke during that read. A run that ended it
    /// itself and then failed counts as well: the runs already waiting (no others, see <see cref="Session.LostTransactions"/>)
    /// were sent into that transaction all the same.
    /// </summary>
    static bool TransactionEndedUnder(bool wasOpen, bool stoppedEarly, Session session, PhysicalConnection conn) =>
        wasOpen && session.TxState == TxState.None && (stoppedEarly || !conn.IsOpen);

    /// <summary>The run itself went well, but outside the transaction it was sent into (<see cref="Session.LostToRead"/>).</summary>
    static ServerMessage LostToRead(Execution exec) => new()
    {
        ExecutionId = exec.IdText, Severity = Severity.Warning, Ts = Time.NowMs(),
        Message = "The transaction that was open on this tab has ended on the server: a read of Querithm's own on the tab's connection failed just before this run, and the server can roll the transaction back with it (a deadlock or a time limit does that). Unless this run ended it, the changes made before this run were rolled back, and what this run changed was saved on its own.",
    };

    /// <summary>A write of Querithm's own went into the open transaction, and the connection broke before its state was read. Exact text (tests).</summary>
    public const string WrittenAndLost = "The connection was lost right after this write: the server rolled back the open transaction, and this write with it.";

    /// <summary>A write of Querithm's own (or a plan) failed, and the transaction it was sent into is gone with it. Exact text (tests).</summary>
    public const string EndedMeanwhile = "The transaction that was open on this tab ended on the server meanwhile: the changes made in it were rolled back.";

    /// <summary>
    /// The run waited for the tab, and the open transaction it was sent into was lost meanwhile: on a fresh connection its
    /// statements would commit one by one.
    /// </summary>
    static QuerithmException TransactionLostWhileQueued() => new("txLost",
        "The transaction that was open on this tab ended while this run waited (its connection was lost, the server ended it, or the run before this one stopped early and left no transaction open), so nothing was run: its statements would have been saved on their own, outside that transaction. Run it again if that is what you want.");

    /// <summary>
    /// The tool execution's lifecycle for an <paramref name="exec"/> already registered. <paramref name="endFrame"/>: the
    /// webview reads the run like a query's (a plan), so the data plane gets its end-of-execution frame.
    /// </summary>
    async Task<T> RunToolCoreAsync<T>(Execution exec, Session session, Func<ToolContext, Task<T>> body,
        Func<T, (long? Affected, string? Error)> outcome, bool endFrame = false)
    {
        var historySql = exec.Sql;
        var ct = exec.Cts.Token;
        var sw = Stopwatch.StartNew();
        PhysicalConnection? conn = null;
        var borrowed = false;
        var lockTaken = false;
        string? error = null;
        long? affected = null;
        var txBefore = TxState.None;
        ToolContext? ctx = null;
        var tunnelTold = false;
        // No window shows the messages of such a run but a plan's: what it warns of goes with its end too.
        var notices = new List<string>();
        void Say(string text)
        {
            Message(exec, new ServerMessage { ExecutionId = exec.IdText, Severity = Severity.Warning, Message = text, Ts = Time.NowMs() }, server: false);
            notices.Add(text);
        }
        try
        {
            if (!session.ExecLock.Wait(0))
            {
                _notifier.Notify("query.queued", new QueryQueuedEvent { ExecutionId = exec.IdText, SessionId = session.Id });
                await session.ExecLock.WaitAsync(ct).ConfigureAwait(false);
            }
            lockTaken = true;
            if (session.LostTransactions != exec.LostTransactionsBefore) throw TransactionLostWhileQueued();
            session.ActiveExecutionId = exec.IdText;
            exec.State = ExecState.Running;
            _notifier.Notify("query.started", new QueryStartedEvent { ExecutionId = exec.IdText, SessionId = session.Id, BatchCount = 1, StartedAt = Time.NowMs() });
            _notifier.Notify("session.stateChanged", session.State());
            (conn, borrowed) = await _sessions.AcquireAsync(session, null, ct, exec.Sql).ConfigureAwait(false);
            exec.Hold(conn);
            txBefore = session.TxState;
            ctx = new ToolContext(exec, session, conn, (sev, text) =>
            {
                Message(exec, new ServerMessage { ExecutionId = exec.IdText, Severity = sev, Message = text, Ts = Time.NowMs() });
                if (sev == Severity.Warning) notices.Add(text);
            }, _log, DriverCancelDelay, StopSettleLimit);
            var result = await body(ctx).ConfigureAwait(false);
            (affected, error) = outcome(result);
            exec.State = error == null ? ExecState.Done : ExecState.Failed;
            return result;
        }
        catch (Exception ex)
        {
            exec.State = ct.IsCancellationRequested ? ExecState.Cancelled : ExecState.Failed;
            error = session.Provider.TranslateException(ex).FirstOrDefault()?.Message ?? ex.Message;
            conn?.OpenAfter(ex);
            // Whoever asked reads this error, not the Messages pane.
            if (ex is not (QuerithmException or OperationCanceledException) && conn != null && TunnelLost(session, conn.Db) is { } why)
            {
                tunnelTold = true;
                throw new QuerithmException("tunnelClosed", $"{error} {why}");
            }
            throw;
        }
        finally
        {
            sw.Stop();
            var toolStateRead = false;
            var undoTold = notices.Count > 0; // the body has said that its undo took the transaction with it
            txBefore = ctx?.TxFound ?? txBefore;
            var txWasOpen = txBefore == TxState.Open;
            var wroteAndLost = error == null && !endFrame ? WrittenAndLost : SessionManager.TransactionGone; // a plan writes nothing that stays
            if (conn != null)
            {
                if (!exec.Aborting)
                try
                {
                    // As after a query run: a reconnect inside the tool is identified again at once (O2), SPID included,
                    // and the transaction state is refreshed even when that fails — within the cleanup bound, after a stop
                    // still on its way.
                    using var cleanup = Contract.Providers.Cleanup.Start();
                    await exec.StopsSettledAsync(StopSettleLimit).ConfigureAwait(false);
                    try
                    {
                        if (conn.IsOpen) await _sessions.ReidentifyAsync(conn, cleanup.Token).ConfigureAwait(false);
                        if (conn.IsOpen) session.Spid = await session.Provider.GetSpidAsync(conn.Db, cleanup.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex) { _log.LogWarning("Identifying the connection again after the write failed: {Message}", ex.Message); }
                    if (conn.IsOpen) await _sessions.RefreshTxStateAsync(session, conn, cleanup.Token).ConfigureAwait(false);
                    toolStateRead = conn.IsOpen;
                    if (TransactionEndedUnder(txWasOpen, error != null, session, conn))
                    {
                        session.TransactionLost();
                        // Nothing below speaks of it: the connection works (a trace may keep it), or the state read has let go of it. The undo may have said it.
                        if (!undoTold && (conn.IsOpen || session.Pinned != conn)) Say(conn.IsOpen ? EndedMeanwhile : wroteAndLost);
                    }
                    else if (txWasOpen && session.LostToRead(endedByRun: false)) Say(LostToRead(exec).Message);
                }
                catch (Exception ex) { _log.LogWarning("Post-write state check failed: {Message}", ex.Message); }
                if (TunnelLost(session, conn.Db) is { } closed)
                {
                    Say(closed);
                    if (tunnelTold || error?.Contains(closed, StringComparison.Ordinal) == true) notices.Remove(closed); // whoever asked reads it in the error
                }
                var aborted = exec.LetGo();
                if (aborted) await exec.WaitAbortCloseAsync().ConfigureAwait(false);
                if ((aborted || !conn.IsOpen) && session.Pinned == conn)
                {
                    string? gone = await _sessions.ConnectionLostAsync(session, conn).ConfigureAwait(false);
                    if (!session.InMemory)
                    {
                        if (txWasOpen) gone = wroteAndLost;
                        // Kept for a trace or a file's tab, with nothing open: a write that went well has its own COMMIT behind it, and
                        // what became of one that failed is in its error ("whether they were written is unknown"), which no word of a rollback may deny.
                        else if (txBefore == TxState.None) gone = error == null ? KeptConnectionLost : null;
                    }
                    if (gone != null) Say(gone);
                    if (gone != null && undoTold && !session.InMemory) notices.Remove(gone);
                }
                else if (aborted) await conn.Pool.DiscardAsync(conn).ConfigureAwait(false);
                else if (session.Pinned != conn) await _sessions.ReleaseAsync(session, conn, borrowed, toolStateRead ? TxState.None : null).ConfigureAwait(false);
            }
            if (endFrame) await WriteFrameSafe(FrameKind.EndOfExecution, exec, 0, ReadOnlyMemory<byte>.Empty).ConfigureAwait(false);
            exec.Finished = true;
            exec.LastTouchedMs = Time.NowMs();
            if (lockTaken) session.ActiveExecutionId = null;
            exec.Batcher?.Complete();
            _notifier.Notify("query.done", new QueryDoneEvent
            {
                ExecutionId = exec.IdText, SessionId = session.Id, State = exec.State, AffectedRows = affected, ElapsedMs = sw.Elapsed.TotalMilliseconds,
                Error = error == null ? null : new ErrorInfo { Message = error }, Database = session.Database,
                Notices = endFrame || notices.Count == 0 ? null : [.. notices],
            });
            _notifier.Notify("session.stateChanged", session.State());
            if (lockTaken) session.ExecLock.Release();
            if (!exec.Options.NoHistory)
                try
                {
                    AddHistory(session, historySql, sw.Elapsed.TotalMilliseconds, affected, EnumText.Of(exec.State), error);
                }
                catch (Exception ex) { _log.LogWarning("History write failed: {Message}", ex.Message); }
            exec.ReleaseRunState();
        }
    }

    static string LargeRowMessage(long row) => string.Create(System.Globalization.CultureInfo.InvariantCulture,
        $"Row {row:N0} of this result holds more than 64 MB. Behind that, each further text is cut at 1,000 characters and each binary value at 1,000 bytes. Select fewer columns to see them whole.");

    /// <summary>
    /// L4: history keeps the statement with its secret literals masked on the engine's tokens (a password typed in ALTER
    /// LOGIN, IDENTIFIED BY, CREATE SECRET …), and the error without those literals (a syntax error may quote them). An error
    /// also goes without the bound values, which the history does not keep either, and without the secrets Querithm itself
    /// holds: a server can send back the password it was given (Phase D8 S10).
    /// </summary>
    void AddHistory(Session session, string sql, double elapsedMs, long? rows, string status, string? error, IReadOnlyList<QueryParameter>? parameters = null)
    {
        var redacted = session.Provider.Language.RedactSecrets(sql);
        if (error != null)
        {
            // All in one pass: masked one kind after the other, a bound value that is the start of a password would leave its rest.
            var bound = parameters?.Where(p => !p.IsNull && p.Value is { Length: >= Logging.LogScrubber.MinRegisteredLength }).Select(p => p.Value!) ?? [];
            error = new Contract.Providers.Redaction("", [.. bound.Concat(redacted.Secrets).Concat(Logging.LogScrubber.Registered).Distinct()]).Mask(error);
        }
        _history.Add(session.Profile.Id, session.Database, redacted.Text, elapsedMs, rows, status, error);
    }

    /// <summary>
    /// Rows that are not a query result (an import preview) as one text result set on the data plane, so they cross
    /// IPC as Arrow frames like every other row (§15 rule 4). The webview reads them with the execution id returned.
    /// </summary>
    public async Task<string> StaticResultAsync(IReadOnlyList<string> columns, IReadOnlyList<string?[]> rows)
    {
        var exec = new Execution(Ulid.New(), null, "-- preview", new ExecuteOptions()) { Finished = true, State = ExecState.Done };
        _executions[exec.IdText] = exec;
        var fields = columns.Select((c, i) => new Apache.Arrow.Field(c, Apache.Arrow.Types.StringType.Default, true,
            new Dictionary<string, string> { ["q:typeName"] = "text", ["q:ordinal"] = i.ToString(System.Globalization.CultureInfo.InvariantCulture), ["q:nullable"] = "1" })).ToList();
        var schema = new Apache.Arrow.Schema(fields, null);
        var arrays = new List<Apache.Arrow.IArrowArray>();
        for (var c = 0; c < columns.Count; c++)
        {
            var b = new Apache.Arrow.StringArray.Builder();
            foreach (var r in rows) { if (c < r.Length && r[c] is { } v) b.Append(v); else b.AppendNull(); }
            arrays.Add(b.Build());
        }
        using var batch = new Apache.Arrow.RecordBatch(schema, arrays, rows.Count);
        await WriteFrameSafe(FrameKind.Schema, exec, 0, ResultSetEncoder.ToIpc(schema, null)).ConfigureAwait(false);
        await WriteFrameSafe(FrameKind.Batch, exec, 0, ResultSetEncoder.ToIpc(schema, batch)).ConfigureAwait(false);
        await WriteFrameSafe(FrameKind.EndOfResultSet, exec, 0, new byte[] { 0 }).ConfigureAwait(false);
        await WriteFrameSafe(FrameKind.EndOfExecution, exec, 0, ReadOnlyMemory<byte>.Empty).ConfigureAwait(false);
        return exec.IdText;
    }

    /// <summary>A tool's own result stream (data compare diffs): frames under an execution closed by query.close.</summary>
    public Execution OpenStream(string label)
    {
        var exec = new Execution(Ulid.New(), null, label, new ExecuteOptions()) { State = ExecState.Running };
        _executions[exec.IdText] = exec;
        return exec;
    }

    public ValueTask StreamFrameAsync(Execution exec, byte kind, ReadOnlyMemory<byte> payload, CancellationToken ct) => WriteFrame(kind, exec, 0, payload, ct);

    /// <summary>Ends the stream's one result set and the execution; never throws (the webview may be gone).</summary>
    public async ValueTask EndStreamAsync(Execution exec, bool truncated, ExecState state)
    {
        await WriteFrameSafe(FrameKind.EndOfResultSet, exec, 0, new[] { truncated ? (byte)1 : (byte)0 }).ConfigureAwait(false);
        await WriteFrameSafe(FrameKind.EndOfExecution, exec, 0, ReadOnlyMemory<byte>.Empty).ConfigureAwait(false);
        exec.State = state;
        exec.Finished = true;
    }

    /// <summary>A run that has not ended (queued, running, streaming): the idle memory trim waits for it (P4).</summary>
    public bool AnyActive => _executions.Values.Any(e => !e.Finished);

    /// <summary>Milestone-1 synthetic result: hard-coded rows straight to the data plane (bench metrics 11–13).</summary>
    public QueryExecuteResult Synthetic(SyntheticParams p)
    {
        var exec = new Execution(Ulid.New(), null, "-- synthetic", new ExecuteOptions());
        _executions[exec.IdText] = exec;
        _ = Task.Run(async () =>
        {
            var sw = Stopwatch.StartNew();
            try
            {
                await foreach (var (kind, payload) in SyntheticResult.Generate(p.Rows ?? 1_000_000, p.Columns ?? 40, exec.Cts.Token))
                    await WriteFrame(kind, exec, 0, payload, exec.Cts.Token).ConfigureAwait(false);
                exec.State = ExecState.Done;
            }
            catch (OperationCanceledException) { exec.State = ExecState.Cancelled; }
            catch (Exception ex) { exec.State = ExecState.Failed; _log.LogError(ex, "Synthetic stream failed"); }
            finally
            {
                await WriteFrameSafe(FrameKind.EndOfExecution, exec, 0, ReadOnlyMemory<byte>.Empty).ConfigureAwait(false);
                exec.Finished = true;
                _notifier.Notify("query.done", new QueryDoneEvent
                {
                    ExecutionId = exec.IdText, SessionId = "", State = exec.State, ElapsedMs = sw.Elapsed.TotalMilliseconds, ResultSetCount = 1,
                    AffectedRows = p.Rows ?? 1_000_000,
                });
            }
        });
        return new QueryExecuteResult { ExecutionId = exec.IdText };
    }

    public async ValueTask DisposeAsync()
    {
        _sessions.SessionClosing -= OnSessionClosing;
        _sessions.SessionClosed -= OnSessionClosed;
        _sessions.TransactionEnded -= OnTransactionEnded;
        _stopping.Cancel(); // a metadata read a recheck waits on
        await _watchdog.DisposeAsync().ConfigureAwait(false);
        foreach (var e in _executions.Values)
        {
            e.Cts.Cancel();
            e.Cells.Close(); // the shared budget is static: a disposed service's values must not stay on it
        }
    }
}
