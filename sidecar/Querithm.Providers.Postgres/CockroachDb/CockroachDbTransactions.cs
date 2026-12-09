using System.Data.Common;
using Npgsql;
using Querithm.Contract;
using Querithm.Contract.Providers;

namespace Querithm.Providers.Postgres.CockroachDb;

/// <summary>
/// CockroachDB transactions by SQL (Phase D6). Like PostgreSQL in syntax, with two measured differences (v26.2):
/// <list type="bullet">
/// <item>DDL in an open transaction commits it first (<c>autocommit_before_ddl</c>, on by default), so DDL counts as
/// ending a transaction, as on MySQL.</item>
/// <item>A SAVEPOINT outside a transaction succeeds (the statement runs in an implicit transaction of its own), so
/// PostgreSQL's savepoint probe would always say "open". So would <c>SHOW TRANSACTION STATUS</c> over Npgsql's extended
/// protocol: the statement runs in an implicit transaction of its own and reports "Open" (measured; the CLI's simple
/// protocol says "NoTxn"). <c>current_setting('transaction_status')</c> reports the session's own state (NoTxn / Open /
/// Aborted / CommitWait) either way. A wrong "open" sent actual plans down the savepoint path, where a SAVEPOINT outside
/// a transaction is a no-op and the plan's write committed (found by CockroachDbIntegrationTests).</item>
/// </list>
/// </summary>
public sealed class CockroachDbTransactions : SqlTransactionControl
{
    public static CockroachDbTransactions Instance { get; } = new();

    public override TransactionTraits Traits { get; } = new()
    {
        AutocommitDefault = true, DdlCommitsImplicitly = true, Savepoints = true, ReleaseSavepoint = true, ReadOnlyTransactions = true,
        FailedStatementAbortsTransaction = true,
        UserStatements = ["BEGIN", "START TRANSACTION", "COMMIT", "END", "ROLLBACK", "ABORT", "SAVEPOINT", "RELEASE", "ROLLBACK TO"],
    };

    protected override string BeginSql => "BEGIN";
    protected override string? BeginReadOnlySql => "BEGIN TRANSACTION READ ONLY";
    protected override string CommitSql => "COMMIT";
    protected override string RollbackSql => "ROLLBACK";
    protected override string SavepointSql(string name) => $"SAVEPOINT {name}";
    protected override string RollbackToSavepointSql(string name) => $"ROLLBACK TO SAVEPOINT {name}";
    protected override string? ReleaseSavepointSql(string name) => $"RELEASE SAVEPOINT {name}";

    /// <summary>
    /// A COMMIT answered with 40003 (result is ambiguous) may or may not have committed: it becomes
    /// <see cref="CommitOutcomeUnknownException"/>, so a grid apply or an import reports the outcome as unknown rather than
    /// "nothing was written" (which a refused COMMIT means). Nothing is sent again.
    /// </summary>
    public override async Task CommitAsync(DbConnection connection, CancellationToken ct)
    {
        try
        {
            await base.CommitAsync(connection, ct).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (ex.SqlState == CockroachDbErrors.AmbiguousResult)
        {
            throw new CommitOutcomeUnknownException($"{CockroachDbErrors.AmbiguousExplanation} ({ex.MessageText})", ex);
        }
    }

    public override async Task<TxState> StateAsync(DbConnection connection, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT current_setting('transaction_status')";
        try
        {
            return Parse(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.InFailedSqlTransaction)
        {
            return TxState.Open; // an aborted transaction that refuses even this: still open until rolled back
        }
    }

    /// <summary>NoTxn → none; Open, Aborted (a failed statement, rolled back only by ROLLBACK) and CommitWait → open; anything else unknown.</summary>
    internal static TxState Parse(string? status) => status switch
    {
        "NoTxn" => TxState.None,
        "Open" or "Aborted" or "CommitWait" => TxState.Open,
        _ => TxState.Unknown,
    };
}
