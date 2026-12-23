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
public sealed class BatchEffect(bool inTransaction)
{
    bool _open = inTransaction;
    int _nested;
    /// <summary>What the open transaction holds: this batch's part, and whether earlier batches or runs may have written in it.</summary>
    WriteEffect _pending;
    bool _earlier = inTransaction;

    /// <summary>The strongest effect of the current batch's own statements that may stand whatever became of the connection.</summary>
    public WriteEffect Lasting { get; private set; }

    /// <summary>The current batch has a COMMIT for what an earlier batch or run did.</summary>
    public bool CommitsEarlierWork { get; private set; }

    /// <summary>The same through a statement that commits on its own account: DDL and BEGIN on MySQL, DDL on Oracle, a block with a COMMIT.</summary>
    public bool AlsoCommitsEarlierWork { get; private set; }

    public void Statement(WriteEffect effect)
    {
        if (_open) _pending = Max(_pending, effect);
        else Lasting = Max(Lasting, effect);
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
        if (_open && nests) _nested++;
        _open = true;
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

    /// <summary>Taken before code that may not run (IF, WHILE, CATCH), for <see cref="EndBranch"/>.</summary>
    public (bool Open, int Nested) StartBranch() => (_open, _nested);

    /// <summary>
    /// A transaction begun in the branch and still open at its end may never have been begun: what follows counts as
    /// outside one, so that a write or COMMIT after it is never taken for one a rollback has settled.
    /// </summary>
    public void EndBranch((bool Open, int Nested) before)
    {
        if (_open && !before.Open) End();
        else _nested = Math.Min(_nested, before.Nested);
    }

    /// <summary>The batch reported so far had its answer: only what its transaction still holds is carried on.</summary>
    public void NextBatch()
    {
        _earlier |= _pending != WriteEffect.None;
        _pending = Lasting = WriteEffect.None;
        CommitsEarlierWork = AlsoCommitsEarlierWork = false;
    }

    void End()
    {
        _open = _earlier = false;
        _nested = 0;
        _pending = WriteEffect.None;
    }

    static WriteEffect Max(WriteEffect a, WriteEffect b) => a > b ? a : b;
}
