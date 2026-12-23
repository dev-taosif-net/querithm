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
/// have run, because the server rolls an open transaction back when its connection goes. Where the text cannot tell whether
/// a transaction is open, both answers count: a write may stand, and a COMMIT may have ended one.
/// </summary>
/// <param name="inTransaction">Whether a transaction was open before the run (what it did is not known here).</param>
/// <param name="orNot">The server could not say whether one was.</param>
public sealed class BatchEffect(bool inTransaction, bool orNot = false)
{
    /// <summary>A transaction as the text shows it: open for certain, open or not, or none.</summary>
    bool _open = inTransaction || orNot, _orNot = orNot;
    /// <summary>Null: not known (it was changed before the run, or by code that may not have run).</summary>
    bool? _autocommit = true;
    bool _autocommitRead;
    /// <summary>By the text or from before, a transaction was open at some point: not only one that called code may have left.</summary>
    bool _began = inTransaction || orNot;
    /// <summary>Code of this batch that the open transaction ran may have committed it; the statement before may have begun or ended one.</summary>
    bool _hidden, _called;
    int _nested;
    /// <summary>What the open transaction holds: this batch's part, and whether earlier batches or runs may have written in it.</summary>
    WriteEffect _pending;
    bool _earlier = inTransaction || orNot;

    /// <summary>A transaction was open, or may have been, when the run began.</summary>
    public bool BeganInTransaction { get; } = inTransaction || orNot;

    /// <summary>The text begins a transaction that is still open after the batch, so that it went with the connection.</summary>
    public bool EndsInTransaction => _open && _began;

    /// <summary>The batch was in a transaction that held work, its own or from before.</summary>
    public bool HadWorkInTransaction { get; private set; } = inTransaction || orNot;

    /// <summary>That transaction may have been committed by code the batch called.</summary>
    public bool MayHaveCommittedItself => _open && _hidden;

    /// <summary>Whether a transaction is open after the batch depends on what the text does not show (a branch, an earlier failure).</summary>
    public bool Unsure => _orNot;

    /// <summary>The text turned autocommit off.</summary>
    public bool AutocommitOff => _autocommit == false;

    /// <summary>The strongest effect of the current batch's own statements that may stand whatever became of the connection.</summary>
    public WriteEffect Lasting { get; private set; }

    /// <summary>The current batch has a COMMIT for what an earlier batch or run did.</summary>
    public bool CommitsEarlierWork { get; private set; }

    /// <summary>The same through a statement that commits on its own account: DDL and BEGIN on MySQL, DDL on Oracle, a block with a COMMIT.</summary>
    public bool AlsoCommitsEarlierWork { get; private set; }

    public void Statement(WriteEffect effect)
    {
        Settle();
        if (_autocommit != true && (!_open || _orNot))
        {
            _open = _began = true;
            _orNot = _autocommit == null || effect == WriteEffect.None; // not every statement that reads begins one
        }
        if (_open)
        {
            _pending = Max(_pending, effect);
            _hidden |= effect == WriteEffect.Possible;
            HadWorkInTransaction |= effect != WriteEffect.None;
        }
        if (!_open || _orNot) Lasting = Max(Lasting, effect);
    }

    /// <summary>Code whose text does not show what it does, on a server where it may also begin or end the caller's transaction (T-SQL, MySQL).</summary>
    public void Call()
    {
        Statement(WriteEffect.Possible);
        _called = true;
    }

    /// <summary>A write that no transaction holds and that ends none (Oracle's ALTER SYSTEM).</summary>
    public void WriteOutside() => Lasting = WriteEffect.Write;

    /// <summary>
    /// From here on, off: every statement begins a transaction that only a COMMIT ends (SET autocommit = 0, IMPLICIT_TRANSACTIONS,
    /// Oracle under the Tx button). Null: a value the text does not show.
    /// </summary>
    public void Autocommit(bool? on)
    {
        _autocommit = on;
        _autocommitRead = true;
    }

    /// <summary>For a dialect whose sessions can turn autocommit off: a transaction open before the run may come from that.</summary>
    public void AutocommitMayBeOff()
    {
        if (BeganInTransaction && !_autocommitRead) Autocommit(null);
    }

    /// <summary>MySQL: turning autocommit on again commits; nothing happens where it was on.</summary>
    public void AutocommitAgain()
    {
        if (_autocommit != true) ImpliedCommit();
        Autocommit(true);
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
        Settle();
        // With IMPLICIT_TRANSACTIONS on, a first BEGIN TRANSACTION counts twice. Where one may be open already, the next COMMIT may be the last.
        if (nests && !_orNot && (_open || _autocommit == false)) _nested++;
        _open = _began = true;
        _orNot = false;
    }

    /// <param name="chain">COMMIT AND CHAIN: the next transaction is open at once.</param>
    public void Commit(bool chain = false)
    {
        Settle();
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
        Settle();
        if (!_open) return;
        AlsoCommitsEarlierWork |= _earlier && _began;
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

    /// <summary>The state before code that may not run (IF, WHILE, CATCH, what a GOTO passes over), for <see cref="EndBranch"/>.</summary>
    public readonly record struct Before(bool Open, bool OrNot, bool? Autocommit, bool Hidden, bool Called, int Nested, WriteEffect Pending, bool Earlier);

    public Before StartBranch() => new(_open, _orNot, _autocommit, _hidden, _called, _nested, _pending, _earlier);

    /// <summary>
    /// The branch ran or did not: where the two leave different transactions, a write or COMMIT after it counts for both,
    /// so that it is never taken for one a rollback has settled.
    /// </summary>
    public void EndBranch(Before before)
    {
        _orNot = _orNot || before.OrNot || _open != before.Open;
        _open |= before.Open;
        _hidden |= before.Hidden;
        _called |= before.Called;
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
        Settle();
        if (failed && _autocommitRead) _autocommit = null;
        if (failed && (_began || _open))
        {
            _open = _orNot = _earlier = true;
            _nested = 0;
        }
        _earlier |= _pending != WriteEffect.None;
        _pending = Lasting = WriteEffect.None;
        CommitsEarlierWork = AlsoCommitsEarlierWork = _hidden = false;
        HadWorkInTransaction = _open && _earlier && _began;
    }

    /// <summary>The code called before this statement may have ended the open transaction, or left one open.</summary>
    void Settle()
    {
        if (!_called) return;
        _called = false;
        _open = _orNot = true;
        _nested = 0;
        _pending = Max(_pending, WriteEffect.Possible);
    }

    void End()
    {
        _open = _orNot = _earlier = _hidden = _called = false;
        _nested = 0;
        _pending = WriteEffect.None;
    }

    static WriteEffect Max(WriteEffect a, WriteEffect b) => a > b ? a : b;
}
