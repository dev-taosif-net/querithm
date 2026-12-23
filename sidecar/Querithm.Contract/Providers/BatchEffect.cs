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
public sealed class BatchEffect(bool inTransaction, bool orNot = false)
{
    /// <summary>Certain: a transaction is open. Not: one may have been, at some point.</summary>
    bool _open = inTransaction || orNot;
    /// <summary>It may hold work of an earlier batch, or from before the run.</summary>
    bool _earlier = inTransaction || orNot;
    /// <summary>The open one is still the one from before the run.</summary>
    bool _fromBefore = inTransaction || orNot;
    /// <summary>Autocommit may be off since before the run: any statement outside a transaction may begin one.</summary>
    bool _mayBeginItself;
    /// <summary>What this batch wrote: all of it, in the open transaction, and what stands without one or by a COMMIT.</summary>
    WriteEffect _wrote, _pending, _applied;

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

    public void Statement(WriteEffect effect)
    {
        if (!_open && _mayBeginItself) NotCertain(mayBegin: true);
        _wrote = Max(_wrote, effect);
        if (!_open)
        {
            _applied = Max(_applied, effect);
            return;
        }
        _pending = Max(_pending, effect);
        HeldWork |= effect != WriteEffect.None;
    }

    /// <summary>Code whose text does not show what it does, on a server where it may also begin or end the caller's transaction.</summary>
    /// <param name="effect">More than <see cref="WriteEffect.Possible"/> where the statement itself writes (INSERT … EXEC).</param>
    public void Call(WriteEffect effect = WriteEffect.Possible)
    {
        Statement(effect);
        NotCertain(mayBegin: true);
    }

    /// <summary>The text does not settle what the transaction is from here on (a branch, a loop, a jump, a failed batch, a changed autocommit).</summary>
    /// <param name="mayBegin">What it was may also have left a transaction open.</param>
    public void NotCertain(bool mayBegin = false)
    {
        Certain = false;
        _open |= mayBegin;
    }

    /// <summary>A statement that ends the open transaction on some servers, settings or names only.</summary>
    public void MayEnd()
    {
        if (_open) NotCertain();
    }

    /// <summary>For a dialect whose sessions can turn autocommit off: a transaction open before the run may come from that.</summary>
    public void AutocommitMayBeOff() => _mayBeginItself = BeganInTransaction;

    /// <param name="counts">T-SQL: BEGIN TRANSACTION in an open transaction only counts up; elsewhere it changes nothing.</param>
    public void Begin(bool counts = false)
    {
        if (counts && (_open || _mayBeginItself)) NotCertain();
        _open = true;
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
        if (chain && !_open) NotCertain(mayBegin: true); // an error on PostgreSQL; MySQL begins one
        if (Certain) End(chain);
    }

    /// <summary>The batches reported so far had their answers: only what a transaction holds, or may hold, is carried on.</summary>
    public void NextBatch()
    {
        _earlier |= (Certain ? _pending : _wrote) != WriteEffect.None;
        _wrote = _pending = _applied = WriteEffect.None;
        CommitsEarlierWork = AlsoCommitsEarlierWork = KeptWork = false;
        HeldWork = HoldsEarlierWork;
    }

    /// <summary>Commits what is open; whether that may hold work from before the batch.</summary>
    bool Keep(bool chain)
    {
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
    }

    static WriteEffect Max(WriteEffect a, WriteEffect b) => a > b ? a : b;
}
