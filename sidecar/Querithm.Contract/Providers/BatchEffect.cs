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
/// What a batch may have left on the server when its answer never came (§7). The dialect reports the batch's statements in
/// order (<see cref="IDialectService.ReadEffect"/>); a write inside a transaction lasts only once a COMMIT in the text may
/// have run, because the server rolls an open transaction back when its connection goes.
/// </summary>
/// <param name="inTransaction">Whether a transaction was open before the run (what it did is not known here).</param>
/// <param name="orNot">The server could not say: a write may stand on its own, and a COMMIT may have ended a transaction.</param>
public sealed class BatchEffect(bool inTransaction, bool orNot = false)
{
    bool _open = inTransaction || orNot;
    bool _orNot = orNot;
    /// <summary>Null: a branch that may not have run changed it.</summary>
    bool? _autocommit = true;
    /// <summary>The batches so far were in a transaction at some point, by their text or from before.</summary>
    bool _began = inTransaction || orNot;
    /// <summary>The open transaction ran code of this batch that may have committed it (a procedure, a block).</summary>
    bool _hidden;
    int _nested;
    /// <summary>What the open transaction holds: this batch's part, and whether earlier batches or runs may have written in it.</summary>
    WriteEffect _pending;
    bool _earlier = inTransaction || orNot;

    /// <summary>A transaction was open, or may have been, when the run began.</summary>
    public bool BeganInTransaction { get; } = inTransaction || orNot;

    /// <summary>What the current batch did in a transaction that is still open, so that it went with the connection; null when none is.</summary>
    public WriteEffect? InOpenTransaction => _open ? _pending : null;

    /// <summary>That transaction may have been committed by code the batch called.</summary>
    public bool MayHaveCommittedItself => _open && _hidden;

    /// <summary>Whether a transaction is open after the batch depends on what the text does not show (a branch, an earlier failure).</summary>
    public bool Unsure => _orNot;

    /// <summary>The strongest effect of the current batch's own statements that may stand whatever became of the connection.</summary>
    public WriteEffect Lasting { get; private set; }

    /// <summary>The current batch has a COMMIT for what an earlier batch or run did.</summary>
    public bool CommitsEarlierWork { get; private set; }

    /// <summary>The same through a statement that commits on its own account: DDL and BEGIN on MySQL, DDL on Oracle, a block with a COMMIT.</summary>
    public bool AlsoCommitsEarlierWork { get; private set; }

    public void Statement(WriteEffect effect)
    {
        if (!_open && _autocommit != true)
        {
            _open = _began = true;
            _orNot = _autocommit == null;
        }
        if (_open)
        {
            _pending = Max(_pending, effect);
            _hidden |= effect == WriteEffect.Possible;
        }
        if (!_open || _orNot) Lasting = Max(Lasting, effect);
    }

    /// <summary>
    /// From here on, off: every statement begins a transaction that only a COMMIT ends (SET autocommit = 0, IMPLICIT_TRANSACTIONS,
    /// Oracle under the Tx button).
    /// </summary>
    public void Autocommit(bool on) => _autocommit = on;

    /// <summary>MySQL: turning autocommit on again commits. In a transaction from before the run, that is what it is typed for.</summary>
    public void AutocommitAgain()
    {
        if (_autocommit != true || BeganInTransaction) ImpliedCommit();
        _autocommit = true;
    }

    /// <summary>A write that commits the open transaction before it runs, and itself after (DDL on MySQL and Oracle).</summary>
    public void CommittingWrite()
    {
        ImpliedCommit();
        Lasting = WriteEffect.Write;
    }

    /// <param name="nests">T-SQL: a second BEGIN TRANSACTION only counts up; elsewhere it changes nothing.</param>
    public void Begin(bool nests = false)
    {
        // With IMPLICIT_TRANSACTIONS on, a first BEGIN TRANSACTION counts twice. Where one may be open already, the next COMMIT may be the last.
        if (nests && !_orNot && (_open || _autocommit == false)) _nested++;
        _open = _began = true;
        _orNot = false;
    }

    /// <param name="chain">COMMIT AND CHAIN: the next transaction is open at once.</param>
    public void Commit(bool chain = false)
    {
        if (!_open) return;
        if (_nested > 0) { _nested--; return; }
        CommitsEarlierWork |= _earlier;
        Lasting = Max(Lasting, _pending);
        End();
        _open = chain;
    }

    /// <summary>A statement that is no COMMIT but commits the open transaction.</summary>
    public void ImpliedCommit()
    {
        if (!_open) return;
        AlsoCommitsEarlierWork |= _earlier;
        Lasting = Max(Lasting, _pending);
        End();
    }

    public void Rollback(bool chain = false)
    {
        End();
        _open = chain;
    }

    /// <summary>A rollback that may be to a savepoint only: the transaction may have ended, and what it held may still be there.</summary>
    public void RollbackOrNot() => _orNot = _open;

    /// <summary>CockroachDB's RELEASE SAVEPOINT cockroach_restart: it commits, and the transaction still waits for its COMMIT.</summary>
    public void CommitAhead()
    {
        ImpliedCommit();
        _open = _orNot = _earlier = true;
    }

    /// <summary>The state before code that may not run (IF, WHILE, CATCH), for <see cref="EndBranch"/>.</summary>
    public readonly record struct Before(bool Open, bool OrNot, bool? Autocommit, bool Hidden, int Nested, WriteEffect Pending, bool Earlier);

    public Before StartBranch() => new(_open, _orNot, _autocommit, _hidden, _nested, _pending, _earlier);

    /// <summary>
    /// The branch ran or did not: where the two leave different transactions, a write or COMMIT after it counts for both,
    /// so that it is never taken for one a rollback has settled.
    /// </summary>
    public void EndBranch(Before before)
    {
        _orNot = _orNot || before.OrNot || _open != before.Open;
        _open |= before.Open;
        _hidden |= before.Hidden;
        _earlier |= before.Earlier;
        _nested = Math.Min(_nested, before.Nested);
        _pending = Max(_pending, before.Pending);
        if (_autocommit != before.Autocommit) _autocommit = null;
    }

    /// <summary>The batch reported so far had its answer: only what its transaction still holds is carried on.</summary>
    /// <param name="failed">
    /// The answer, or an earlier one, was an error and the run went on (SQL Server): the BEGIN, COMMIT or ROLLBACK after the
    /// failed statement may not have run, and XACT_ABORT or a deadlock ends the transaction.
    /// </param>
    public void NextBatch(bool failed = false)
    {
        _earlier |= _pending != WriteEffect.None;
        _pending = Lasting = WriteEffect.None;
        CommitsEarlierWork = AlsoCommitsEarlierWork = _hidden = false;
        if (!failed || !_began) return;
        _open = _orNot = _earlier = true;
        _nested = 0;
    }

    void End()
    {
        _open = _earlier = _orNot = _hidden = false;
        _nested = 0;
        _pending = WriteEffect.None;
    }

    static WriteEffect Max(WriteEffect a, WriteEffect b) => a > b ? a : b;
}
