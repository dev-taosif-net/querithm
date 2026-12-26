using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core.Sessions;

namespace Querithm.Core.Execution;

/// <summary>How far the server's answers go in a run's text, kept while it runs.</summary>
sealed class RunProgress
{
    BatchInfo? _sent;
    int _answered, _unsettledFrom = int.MaxValue;

    public void Sent(BatchInfo batch)
    {
        _sent = batch;
        if (batch.RepeatCount > 1) Unsettled(batch); // GO n
    }

    /// <param name="failed">With an error, and the run may go on: XACT_ABORT or a deadlock may have ended the transaction, a COMMIT may have been skipped.</param>
    public void Answered(BatchInfo batch, bool failed)
    {
        _sent = null;
        _answered = batch.StartOffset + batch.Length;
        if (failed) Unsettled(batch);
    }

    /// <summary>Where the run stands. Asked again later (its connection may still go), a batch without an answer was sent, and how far it came is not known.</summary>
    public RunCut Cut()
    {
        var cut = new RunCut(_sent, _answered, _unsettledFrom);
        if (_sent is { } batch) Answered(batch, failed: true);
        return cut;
    }

    void Unsettled(BatchInfo batch) => _unsettledFrom = Math.Min(_unsettledFrom, batch.StartOffset);
}

/// <param name="Batch">The batch that was sent and got no answer; null when every batch sent was answered.</param>
/// <param name="Answered">Up to here in the run's text every batch had its answer.</param>
/// <param name="UnsettledFrom">From here on the text does not say what ran: a batch that failed, or one that runs more than once.</param>
readonly record struct RunCut(BatchInfo? Batch, int Answered, int UnsettledFrom);

/// <summary>
/// What the user is told of a run that was cut short (§7): read from its text once the connection is gone, a write was left
/// in doubt or its rows could not be shown. Kept apart from the run itself so that it can be asked about any script.
/// </summary>
static class CutRun
{
    /// <param name="before">The tab's transaction when the run began.</param>
    public static BatchEffect Read(IDialectService language, string sql, RunCut at, TxState before) => new Reading(language, sql, before).Up(to: at);

    /// <summary>
    /// One run's text, read as far as its batches were answered and kept there: a run may be asked about after each of
    /// thousands of batches (rows too large for the window), and read from its start each time the work grew with their square.
    /// </summary>
    /// <param name="before">The tab's transaction when the run began.</param>
    /// <param name="beginsItself">Autocommit may be off since an earlier run on the connection.</param>
    /// <param name="catalog">What the cached catalog knows of the names in it; null: nothing.</param>
    public sealed class Reading(IDialectService language, string sql, TxState before, bool beginsItself = false, CatalogNames? catalog = null)
    {
        readonly BatchEffect _answered = new(before == TxState.Open, orNot: before == TxState.Unknown, beginsItself) { Catalog = catalog };
        int _read;

        public BatchEffect Up(RunCut to)
        {
            var (cut, answered, unsettledFrom) = to;
            var settled = Math.Min(answered, unsettledFrom);
            // In as few pieces as there are questions: a parse for each of 10,000 batches would take a second.
            if (settled > _read)
            {
                language.ReadEffect(sql[_read..settled], _answered);
                _read = settled;
            }
            if (settled < answered)
            {
                _answered.NextBatch(); // what those wrote outside a transaction is in none that comes later
                _answered.NotCertain();
            }
            if (_read < answered)
            {
                language.ReadEffect(sql[_read..answered], _answered);
                _read = answered;
            }
            _answered.NextBatch();
            var effect = _answered.Copy();
            if (cut == null) return effect;
            if (unsettledFrom <= cut.StartOffset) effect.NotCertain();
            language.ReadEffect(sql.Substring(cut.StartOffset, cut.Length), effect);
            return effect;
        }
    }

    /// <summary>For a text that could not be read: it may have done anything.</summary>
    public static BatchEffect Unreadable()
    {
        var effect = new BatchEffect(inTransaction: true, orNot: true);
        effect.Call();
        return effect;
    }

    /// <summary>
    /// Nothing when nothing the run did is in doubt. "Rolled back by the server" is said plainly only where the text settles
    /// it: it would send the user to run work again that a COMMIT has kept.
    /// </summary>
    /// <param name="unknown">What became of the cut batch is not known; else the server's own answer settled it before the connection went.</param>
    /// <param name="lost">The connection is gone, and an open transaction with it.</param>
    /// <returns>What is said of the batch, and what of the transaction (null: nothing).</returns>
    public static (IReadOnlyList<string> Batch, string? Transaction) Tell(BatchEffect effect, bool unknown, bool lost)
    {
        var batch = new List<string>();
        var also = effect.AlsoCommitsEarlierWork && !effect.CommitsEarlierWork;
        // Where nothing is certain, "unless …" below says the same, if it is said.
        var alone = also && (effect.Certain || !lost || !effect.HoldsEarlierWork);
        if (unknown)
        {
            if (effect.CommitsEarlierWork)
                batch.Add(SessionManager.CommitOutcomeUnknownText(lost ? "The connection was lost during COMMIT" : "The server could not tell whether the COMMIT took effect"));
            if (effect.Lasting != WriteEffect.None)
                batch.Add(effect.Lasting == WriteEffect.Write ? ExecutionService.WriteOutcomeUnknown : ExecutionService.MayWriteOutcomeUnknown);
            if (alone) batch.Add(ExecutionService.AlsoCommitsOutcomeUnknown);
            if (effect.CommitsEarlierWork || alone) return (batch, null); // that sentence speaks of the transaction
        }
        // The server's own error speaks of one statement: not of what stands before it in the batch, or in a procedure.
        else if (lost && effect.Partly != WriteEffect.None) batch.Add(ExecutionService.BatchEndedPartway);
        if (!lost) return (batch, null);
        if (effect.Certain && !effect.KeptWork) return (batch, effect.HeldWork ? SessionManager.TransactionGone : null);
        // The server's answer (a killed session) does not say which statement of the batch it ended.
        var inDoubt = effect.HoldsEarlierWork || (!unknown && (effect.CommitsEarlierWork || also || effect.HeldWork));
        return (batch, inDoubt ? SessionManager.TransactionGoneUnlessCommitted : null);
    }
}
