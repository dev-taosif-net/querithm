namespace Querithm.Contract.Providers;

/// <summary>What a statement does to data or schema, as far as its text says.</summary>
public enum WriteEffect
{
    /// <summary>It reads, or changes only what goes with its own connection (a setting, a temporary table).</summary>
    None,
    /// <summary>It runs code its text does not show (EXEC, CALL, DO, an anonymous block), or is one the dialect does not know.</summary>
    Possible,
    /// <summary>It changes rows, schema or permissions.</summary>
    Write,
}

/// <summary>
/// What the cached catalog knows of a run's names that its text does not show (§7). Both are asked with the schema (or
/// database) as written, null where it is not; a name the cache does not have is "no".
/// </summary>
/// <param name="IsFunction">A function of the user's: a query that calls it may write.</param>
/// <param name="KeepsRows">The storage engine of a table whose rows no rollback takes back (MySQL's MyISAM, MEMORY, …), with the table's name; null for any other.</param>
public sealed record CatalogNames(Func<string?, string, bool> IsFunction, Func<string?, string, string?> KeepsRows);

/// <summary>
/// What a batch may have left on the server when its answer never came (§7). The dialect reports the run's statements in
/// order (<see cref="IDialectService.ReadEffect"/>), and the burden of proof is on the text. While it settles which
/// transaction is open (plain statements, BEGIN, COMMIT, ROLLBACK, the commits a statement implies), the reading is
/// <see cref="Certain"/>: a write in a transaction stands only once a COMMIT of the batch may have run, because the server
/// rolls an open transaction back when its connection goes. The first thing that leaves it open (<see cref="NotCertain"/>)
/// ends that for the rest of the run: from there every write of the cut batch may stand, every COMMIT may have kept what was
/// written before it, and no rollback is certain. Nothing makes the reading certain again; no engine has a statement that
/// both ends whatever is open and settles whether the next one begins a transaction.
/// </summary>
/// <param name="inTransaction">Whether a transaction was open before the run (what it did is not known here).</param>
/// <param name="orNot">The server could not say whether one was.</param>
/// <param name="beginsItself">A setting of an earlier run may have turned autocommit off, though no transaction is open.</param>
public sealed class BatchEffect(bool inTransaction, bool orNot = false, bool beginsItself = false)
{
    /// <summary>What the cached catalog knows; null: nothing (the text alone is read).</summary>
    public CatalogNames? Catalog { get; init; }

    /// <summary>Certain: a transaction is open. Not: one may have been, at some point.</summary>
    bool _open = inTransaction || orNot;
    /// <summary>It may hold work of an earlier batch, or from before the run.</summary>
    bool _earlier = inTransaction || orNot;
    /// <summary>The open one is still the one from before the run.</summary>
    bool _fromBefore = inTransaction || orNot;
    /// <summary>Autocommit may be off since before the run: any statement outside a transaction may begin one.</summary>
    bool _mayBeginItself = beginsItself;
    /// <summary>What this batch wrote: all of it, in the open transaction, and what stands without one or by a COMMIT.</summary>
    WriteEffect _wrote, _pending, _applied;
    /// <summary>Tables without transactions this batch wrote to, and those written to in a transaction that is, or may be, open. Never changed in place (<see cref="Copy"/>).</summary>
    string[] _here = [], _kept = [];

    /// <summary>A transaction was open, or may have been, when the run began.</summary>
    public bool BeganInTransaction { get; } = inTransaction || orNot;

    /// <summary>The text settles which transaction each statement is in.</summary>
    public bool Certain { get; private set; } = !orNot;

    /// <summary>The strongest effect of the current batch's own statements that may stand whatever became of the connection.</summary>
    public WriteEffect Lasting => Certain ? _applied : _wrote;

    /// <summary>The current batch has a COMMIT that may have kept what an earlier batch or run did.</summary>
    public bool CommitsEarlierWork { get; private set; }

    /// <summary>The same through a statement that commits on its own account: DDL and BEGIN on MySQL, DDL on Oracle.</summary>
    public bool AlsoCommitsEarlierWork { get; private set; }

    /// <summary>A transaction open during the batch held work, its own or from before.</summary>
    public bool HeldWork { get; private set; } = inTransaction || orNot;

    /// <summary>A certain COMMIT of the batch ended a transaction that held work.</summary>
    public bool KeptWork { get; private set; }

    /// <summary>Work from before the batch is, or may be, in a transaction no COMMIT of the text is known to have ended.</summary>
    public bool HoldsEarlierWork => _open && _earlier;

    /// <summary>A transaction is open at this point of the text, or may be.</summary>
    public bool MayBeOpen => _open;

    /// <summary>
    /// By its words alone the text ends in a transaction: no COMMIT and no ROLLBACK stands behind the last statement that begins one, or may:
    /// a script with a ROLLBACK in its CATCH leaves nothing open for the next one. Whether each of them ran is <see cref="MayBeOpen"/>'s to say.
    /// </summary>
    public bool EndsInTransaction { get; private set; }

    /// <summary>What the current batch's own statements did, wherever it went.</summary>
    public WriteEffect Wrote => _wrote;

    /// <summary>What may stand although the server ended the batch in one of its statements: an earlier one of the batch had finished outside a transaction.</summary>
    public WriteEffect Partly { get; private set; }

    /// <summary>Tables whose rows stay although the transaction they were written in is rolled back, each with its storage engine.</summary>
    public IReadOnlyList<string> KeptRows => _kept;

    /// <summary>The same of the current batch's own statements, in a transaction or not: a stopped statement keeps the rows it had written.</summary>
    public IReadOnlyList<string> KeptRowsHere => _here;

    /// <summary>The same reading, to go on with on its own.</summary>
    public BatchEffect Copy() => (BatchEffect)MemberwiseClone();

    /// <summary>
    /// The server may have read the last batch in another way, in which it did what <paramref name="other"/> says: a <see cref="Copy"/> from before
    /// the batch, taken on. Where the two do not come to the same, nothing is certain from here on, and what only the other one did is possible.
    /// </summary>
    /// <param name="refused">Read so, the server refuses the batch at some point: that it did less by then than this reading says nothing.</param>
    public void Or(BatchEffect other, bool refused = false)
    {
        var same = !Adds(this, other)
            && (Certain, _open, _earlier, _fromBefore, _pending, EndsInTransaction) == (other.Certain, other._open, other._earlier, other._fromBefore, other._pending, other.EndsInTransaction);
        if (!Adds(other, this) && (refused || same)) return;
        Certain = false;
        _open |= other._open;
        _earlier |= other._earlier;
        _fromBefore |= other._fromBefore;
        _wrote = Possibly(_wrote, other._wrote);
        _pending = Possibly(_pending, other._pending);
        _applied = Possibly(_applied, other._applied);
        Partly = Possibly(Partly, other.Partly);
        _here = [.. _here.Union(other._here)];
        _kept = [.. _kept.Union(other._kept)];
        CommitsEarlierWork |= other.CommitsEarlierWork;
        AlsoCommitsEarlierWork |= other.AlsoCommitsEarlierWork;
        HeldWork |= other.HeldWork;
        KeptWork |= other.KeptWork;
        EndsInTransaction |= other.EndsInTransaction;

        static WriteEffect Possibly(WriteEffect mine, WriteEffect its) => its > mine ? Max(mine, WriteEffect.Possible) : mine;

        // The one did something that the other did not. (What is open or pending says nothing of that: a COMMIT ends both.)
        static bool Adds(BatchEffect one, BatchEffect to) =>
            one._wrote > to._wrote || one._applied > to._applied || one.Partly > to.Partly
            || (one.CommitsEarlierWork && !to.CommitsEarlierWork) || (one.AlsoCommitsEarlierWork && !to.AlsoCommitsEarlierWork)
            || one._here.Except(to._here).Any() || one._kept.Except(to._kept).Any();
    }

    public void Statement(WriteEffect effect)
    {
        if (!_open && _mayBeginItself) NotCertain(mayBegin: true);
        EndsInTransaction |= _mayBeginItself;
        _wrote = Max(_wrote, effect);
        if (!_open)
        {
            _applied = Max(_applied, effect);
            return;
        }
        _pending = Max(_pending, effect);
        HeldWork |= effect != WriteEffect.None;
    }

    /// <summary>
    /// The batch goes on: another statement of it begins, or the last one again (a loop), or is itself many (a procedure). What was done
    /// outside a transaction by now stands, whatever ends the batch. Called by a dialect whose batches hold several statements.
    /// </summary>
    public void GoesOn() => Partly = Max(Partly, Lasting);

    /// <summary>The last statement reported writes rows into this table.</summary>
    public void WritesTo(string? schema, string table)
    {
        if (Catalog?.KeepsRows(schema, table) is not { } named) return;
        if (!_here.Contains(named)) _here = [.. _here, named];
        if (_open && !_kept.Contains(named)) _kept = [.. _kept, named];
    }

    /// <summary>Code whose text does not show what it does, on a server where it may also begin or end the caller's transaction.</summary>
    /// <param name="effect">More than <see cref="WriteEffect.Possible"/> where the statement itself writes (INSERT … EXEC).</param>
    public void Call(WriteEffect effect = WriteEffect.Possible)
    {
        Statement(effect);
        // It may be many statements, each saved by itself.
        if (!_open || !Certain) GoesOn();
        NotCertain(mayBegin: true);
    }

    /// <summary>The text does not settle what the transaction is from here on (a branch, a loop, a jump, a failed batch, a changed autocommit).</summary>
    /// <param name="mayBegin">What it was may also have left a transaction open.</param>
    public void NotCertain(bool mayBegin = false)
    {
        Certain = false;
        _open |= mayBegin;
        EndsInTransaction |= mayBegin;
    }

    /// <summary>A statement that ends the open transaction on some servers, settings or names only.</summary>
    public void MayEnd()
    {
        if (_open) NotCertain();
    }

    /// <summary>For a dialect whose sessions can turn autocommit off: a transaction open before the run may come from that.</summary>
    public void AutocommitMayBeOff() => _mayBeginItself |= BeganInTransaction;

    /// <param name="counts">T-SQL: BEGIN TRANSACTION in an open transaction only counts up; elsewhere it changes nothing.</param>
    public void Begin(bool counts = false)
    {
        if (counts && (_open || _mayBeginItself)) NotCertain();
        _open = EndsInTransaction = true;
    }

    /// <param name="chain">COMMIT AND CHAIN, or an engine that begins the next transaction itself.</param>
    /// <param name="counts">T-SQL: COMMIT only counts down, and how often a transaction from before the run was begun is not known.</param>
    public void Commit(bool chain = false, bool counts = false)
    {
        if (counts && _fromBefore) NotCertain();
        CommitsEarlierWork |= Keep(chain);
    }

    /// <summary>A statement that is no COMMIT but commits the open transaction.</summary>
    public void ImpliedCommit(bool chain = false) => AlsoCommitsEarlierWork |= Keep(chain);

    /// <summary>A write that commits the open transaction before it runs, and itself after (DDL on MySQL and Oracle).</summary>
    public void CommittingWrite(bool chain = false)
    {
        ImpliedCommit(chain);
        _wrote = _applied = WriteEffect.Write;
    }

    public void Rollback(bool chain = false)
    {
        EndsInTransaction = chain;
        if (chain && !_open) NotCertain(mayBegin: true); // an error on PostgreSQL; MySQL begins one
        if (Certain) End(chain);
    }

    /// <summary>The batches reported so far had their answers: only what a transaction holds, or may hold, is carried on.</summary>
    public void NextBatch()
    {
        _earlier |= (Certain ? _pending : _wrote) != WriteEffect.None;
        _wrote = _pending = _applied = Partly = WriteEffect.None;
        _here = [];
        CommitsEarlierWork = AlsoCommitsEarlierWork = KeptWork = false;
        HeldWork = HoldsEarlierWork;
    }

    /// <summary>Commits what is open; whether that may hold work from before the batch.</summary>
    bool Keep(bool chain)
    {
        EndsInTransaction = chain;
        if (chain && !_open) NotCertain(mayBegin: true);
        var earlier = HoldsEarlierWork;
        if (!Certain || !_open) return earlier;
        KeptWork |= earlier || _pending != WriteEffect.None;
        _applied = Max(_applied, _pending);
        End(chain);
        return earlier;
    }

    void End(bool chain)
    {
        _open = chain;
        _earlier = _fromBefore = false;
        _pending = WriteEffect.None;
        _kept = [];
    }

    static WriteEffect Max(WriteEffect a, WriteEffect b) => a > b ? a : b;
}
