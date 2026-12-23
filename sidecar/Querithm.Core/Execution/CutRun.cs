using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core.Sessions;

namespace Querithm.Core.Execution;

/// <summary>
/// What the user is told of a run that was cut short (§7): read from its text once the connection is gone, a write was left
/// in doubt or its rows could not be shown. Kept apart from the run itself so that it can be asked about any script.
/// </summary>
static class CutRun
{
    /// <param name="cut">The batch that was sent and got no answer; null when every batch sent was answered.</param>
    /// <param name="answered">Up to here in <paramref name="sql"/> every batch had its answer.</param>
    /// <param name="unsettledFrom">
    /// From here on the text does not say what ran: a batch that failed while the run went on (XACT_ABORT or a deadlock may
    /// have ended the transaction, a COMMIT may have been skipped), or one that runs more than once (GO n).
    /// </param>
    /// <param name="before">The tab's transaction when the run began.</param>
    public static BatchEffect Read(IDialectService language, string sql, BatchInfo? cut, int answered, int unsettledFrom, TxState before)
    {
        var effect = new BatchEffect(before == TxState.Open, orNot: before == TxState.Unknown);
        var settled = Math.Min(answered, unsettledFrom);
        if (settled > 0) language.ReadEffect(sql[..settled], effect); // in one piece: a parse for each of 10,000 batches would take a second
        if (settled < answered)
        {
            effect.NotCertain();
            language.ReadEffect(sql[settled..answered], effect);
        }
        effect.NextBatch();
        if (cut == null) return effect;
        if (unsettledFrom <= cut.StartOffset) effect.NotCertain();
        language.ReadEffect(sql.Substring(cut.StartOffset, cut.Length), effect);
        return effect;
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
        if (unknown)
        {
            if (effect.CommitsEarlierWork)
                batch.Add(SessionManager.CommitOutcomeUnknownText(lost ? "The connection was lost during COMMIT" : "The server could not tell whether the COMMIT took effect"));
            if (effect.Lasting != WriteEffect.None)
                batch.Add(effect.Lasting == WriteEffect.Write ? ExecutionService.WriteOutcomeUnknown : ExecutionService.MayWriteOutcomeUnknown);
            if (also && effect.Certain) batch.Add(ExecutionService.AlsoCommitsOutcomeUnknown);
            if (effect.CommitsEarlierWork || (also && effect.Certain)) return (batch, null); // that sentence speaks of the transaction
        }
        if (!lost) return (batch, null);
        if (effect.Certain && !effect.KeptWork) return (batch, effect.HeldWork ? SessionManager.TransactionGone : null);
        // The server's answer (a killed session) does not say which statement of the batch it ended.
        var inDoubt = effect.HoldsEarlierWork || (!unknown && (effect.CommitsEarlierWork || also || effect.Lasting != WriteEffect.None));
        return (batch, inDoubt ? SessionManager.TransactionGoneUnlessCommitted : null);
    }
}
