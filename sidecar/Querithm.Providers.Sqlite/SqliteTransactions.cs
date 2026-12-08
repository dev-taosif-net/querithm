using System.Data.Common;
using Microsoft.Data.Sqlite;
using Querithm.Contract;
using Querithm.Contract.Providers;

namespace Querithm.Providers.Sqlite;

/// <summary>
/// SQLite transactions (Phase D1, through the D0b API). Autocommit by default; DDL is transactional; savepoints with
/// RELEASE; no read-only transactions (the read-only open mode is the protection); a failed statement keeps the
/// transaction. The state is the engine's own flag (sqlite3_get_autocommit), so it is exact. An interrupted (cancelled)
/// DML statement inside an explicit transaction rolls the whole transaction back — the post-execution state read reports
/// it, and (Phase D1) turns foreign keys back on where a migration's guard had turned them off.
/// </summary>
public sealed class SqliteTransactions : ITransactionControl
{
    public TransactionTraits Traits { get; } = new()
    {
        AutocommitDefault = true, DdlCommitsImplicitly = false, Savepoints = true, ReleaseSavepoint = true, ReadOnlyTransactions = false,
        FailedStatementAbortsTransaction = false,
        UserStatements = ["BEGIN [DEFERRED|IMMEDIATE|EXCLUSIVE] [TRANSACTION]", "COMMIT", "END", "ROLLBACK", "SAVEPOINT", "RELEASE", "ROLLBACK TO"],
    };

    static SqliteConnection S(DbConnection c) => (SqliteConnection)c;

    public Task BeginAsync(DbConnection connection, CancellationToken ct) => Run(connection, "BEGIN", ct);
    public Task<bool> BeginReadOnlyAsync(DbConnection connection, CancellationToken ct) => Task.FromResult(false);

    public async Task CommitAsync(DbConnection connection, CancellationToken ct)
    {
        if (!SqliteHardening.InTransaction(S(connection)))
            throw new NoTransactionOpenException("No transaction is open: it had already ended (rolled back by an interrupted statement, or committed by the script).");
        await Run(connection, "COMMIT", ct).ConfigureAwait(false);
        AfterGuard(connection);
    }

    public async Task RollbackAsync(DbConnection connection, CancellationToken ct)
    {
        if (!SqliteHardening.InTransaction(S(connection))) return;
        await Run(connection, "ROLLBACK", ct).ConfigureAwait(false);
        AfterGuard(connection);
    }

    /// <summary>
    /// Phase D1: a schema migration that rebuilds or drops tables marks the connection (<see cref="SqliteSchemaCompare.GuardTable"/>,
    /// a temporary table) and turns foreign keys off before its transaction (they cannot change inside one); its own end
    /// turns them on and removes the mark. A script that never got there — a failed statement then a rollback, a cancel
    /// or an error that rolled the transaction back by itself, a typed ROLLBACK — leaves the mark: once no transaction is
    /// open, it is found here and the hardening's setting comes back. Without the mark nothing is touched, so a user's own
    /// PRAGMA foreign_keys = OFF stays. Reads the in-memory temp schema; a prepare after a rolled-back schema change may
    /// reload the main schema and wait for a lock, bounded by the connection's busy budget (5 s), so it runs without a
    /// token; it cannot fail the commit, rollback or state read that called it.
    /// </summary>
    static void AfterGuard(DbConnection c)
    {
        if (SqliteHardening.InTransaction(S(c))) return;
        try
        {
            using var cmd = c.CreateCommand();
            // The mark with foreign keys still on is a script run line by line that has not reached its PRAGMA yet: kept, so
            // the run that turns them off is the one whose end turns them back on.
            cmd.CommandText = $"SELECT 1 FROM temp.sqlite_schema WHERE type = 'table' AND name = '{SqliteSchemaCompare.GuardTable}' AND (SELECT foreign_keys FROM pragma_foreign_keys) = 0";
            if (cmd.ExecuteScalar() == null) return;
            cmd.CommandText = $"PRAGMA foreign_keys = ON; DROP TABLE IF EXISTS temp.\"{SqliteSchemaCompare.GuardTable}\"";
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex) when (ex is SqliteException or InvalidOperationException or ObjectDisposedException)
        {
            /* the connection is closing or gone; a new one is hardened when opened */
        }
    }

    public Task SavepointAsync(DbConnection connection, string name, CancellationToken ct) => Run(connection, $"SAVEPOINT {Checked(name)}", ct);
    public Task RollbackToSavepointAsync(DbConnection connection, string name, CancellationToken ct) => Run(connection, $"ROLLBACK TO SAVEPOINT {Checked(name)}", ct);
    public Task ReleaseSavepointAsync(DbConnection connection, string name, CancellationToken ct) => Run(connection, $"RELEASE SAVEPOINT {Checked(name)}", ct);

    public Task<TxState> StateAsync(DbConnection connection, CancellationToken ct)
    {
        if (connection.State != System.Data.ConnectionState.Open) throw new InvalidOperationException("The connection is closed.");
        if (SqliteHardening.InTransaction(S(connection))) return Task.FromResult(TxState.Open);
        AfterGuard(connection);
        return Task.FromResult(TxState.None);
    }

    static string Checked(string name) =>
        name.Length is > 0 and <= 64 && char.IsAsciiLetter(name[0]) && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')
            ? name : throw new ArgumentException("Invalid savepoint name.", nameof(name));

    static async Task Run(DbConnection c, string sql, CancellationToken ct)
    {
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
