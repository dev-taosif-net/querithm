using System.Data.Common;
using Querithm.Contract;
using Querithm.Contract.Providers;

namespace Querithm.Providers.SqlServer;

/// <summary>
/// SQL Server transactions by T-SQL (Phase D0b): SqlClient follows a transaction begun in SQL, so the user's statements on
/// the pinned connection need no SqlTransaction. Autocommit by default; DDL is transactional; savepoints (SAVE TRANSACTION)
/// have no release; no read-only transactions. Nested BEGIN TRAN only raises @@TRANCOUNT: any count above 0 is open.
/// With XACT_ABORT ON an error or a cancel rolls the whole transaction back on the server, which the state read reports.
/// </summary>
public sealed class SqlServerTransactions : SqlTransactionControl
{
    public override TransactionTraits Traits { get; } = new()
    {
        AutocommitDefault = true, DdlCommitsImplicitly = false, Savepoints = true, ReleaseSavepoint = false, ReadOnlyTransactions = false,
        FailedStatementAbortsTransaction = false,
        UserStatements = ["BEGIN TRAN[SACTION]", "BEGIN DISTRIBUTED TRAN[SACTION]", "COMMIT [TRAN[SACTION] | WORK]", "ROLLBACK [TRAN[SACTION] | WORK]", "SAVE TRAN[SACTION]"],
    };

    protected override string BeginSql => "BEGIN TRANSACTION";
    protected override string? BeginReadOnlySql => null;
    /// <summary>Strict: error 3902 when the server already ended the transaction, so that is never reported as a commit.</summary>
    protected override string CommitSql => "COMMIT TRANSACTION";
    protected override string RollbackSql => "IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION";
    protected override string SavepointSql(string name) => $"SAVE TRANSACTION {name}";
    protected override string RollbackToSavepointSql(string name) => $"ROLLBACK TRANSACTION {name}";
    protected override string? ReleaseSavepointSql(string name) => null;

    /// <summary>
    /// A connection under SET NOEXEC, PARSEONLY or FMTONLY (or SHOWPLAN_…) passes over Querithm's own statements as well: a
    /// question then has no answer, or a plan for one. That says nothing about the transaction (it was read as none, and the
    /// connection went back to the pool with one open).
    /// </summary>
    public override async Task<TxState> StateAsync(DbConnection connection, CancellationToken ct) =>
        await AnswerAsync(connection, "SELECT @@TRANCOUNT", ct).ConfigureAwait(false) switch { > 0 => TxState.Open, 0 => TxState.None, _ => TxState.Unknown };

    internal const string CommitSkipped =
        "The server passed over the COMMIT, so nothing was committed and the transaction is still as it was: SET NOEXEC, PARSEONLY, FMTONLY or a SHOWPLAN option is ON on this tab. Turn it OFF (for example SET NOEXEC OFF), then commit again.";

    /// <summary>The COMMIT answers behind itself in its own round trip: passed over, it gives no error (measured), and no answer either.</summary>
    public override async Task CommitAsync(DbConnection connection, CancellationToken ct)
    {
        if (await AnswerAsync(connection, $"{CommitSql}; SELECT 1", ct).ConfigureAwait(false) != 1) throw new InvalidOperationException(CommitSkipped);
    }

    /// <summary>The number the server answered; null when it did not run the statement.</summary>
    static async Task<int?> AnswerAsync(DbConnection connection, string sql, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as int?;
    }
}
